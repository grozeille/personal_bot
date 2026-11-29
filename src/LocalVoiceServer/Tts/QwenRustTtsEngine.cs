using System.Diagnostics;
using System.Text;
using System.Text.Json;
using LocalVoiceServer.Audio;

namespace LocalVoiceServer.Tts;

/// <summary>
/// Client TTS 100 % local GPU (0 Python) pilotant le binaire natif Rust CUDA
/// qwen3-tts-candle (tts-server.exe) via son protocole binaire streaming (/tts-stream).
/// Démarre et arrête automatiquement tts-server.exe si AutoStart=true.
/// </summary>
public sealed class QwenRustTtsEngine : IStreamingTtsEngine, IWarmupTtsEngine, IDisposable
{
    public const uint FrameMarkerAudio = 0xFFFFFFFEu;
    public const uint FrameMarkerEnd = 0xFFFFFFFDu;
    public const uint FrameMarkerError = 0xFFFFFFFFu;

    private readonly HttpClient _http;
    private readonly QwenRustTtsOptions _options;
    private readonly string _baseUrl;
    private readonly string _exePath;
    private readonly string _modelPath;
    private readonly string _cudaBinDir;
    private readonly ILogger<QwenRustTtsEngine>? _logger;
    private readonly SemaphoreSlim _startLock = new(1, 1);
    private Process? _managedProcess;
    private bool _disposed;

    public QwenRustTtsEngine(
        HttpClient http,
        QwenRustTtsOptions options,
        ILogger<QwenRustTtsEngine>? logger = null)
    {
        _http = http;
        _options = options;
        _baseUrl = (string.IsNullOrWhiteSpace(options.Url) ? "http://127.0.0.1:5051" : options.Url).TrimEnd('/');
        _exePath = ResolveExePath(options.ExePath);
        _modelPath = ResolveModelPath(options.ModelPath);
        _cudaBinDir = ResolveCudaBinDir(options.CudaBinDir);
        _logger = logger;
    }

    public string Name => $"qwen3-tts-rust ({_options.Voice}, {_options.Device})";

    public static string ResolveExePath(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured.Trim();
        }
        string root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "LocalVoiceServer", "qwen3-tts-rust");
        if (!Directory.Exists(root))
        {
            return "";
        }
        return Directory.GetFiles(root, "tts-server.exe", SearchOption.AllDirectories)
            .FirstOrDefault() ?? "";
    }

    public static string ResolveModelPath(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured.Trim();
        }
        string snapshots = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".cache", "huggingface", "hub",
            "models--Qwen--Qwen3-TTS-12Hz-0.6B-CustomVoice", "snapshots");
        if (Directory.Exists(snapshots))
        {
            foreach (string dir in Directory.GetDirectories(snapshots))
            {
                if (File.Exists(Path.Combine(dir, "model.safetensors"))
                    && File.Exists(Path.Combine(dir, "vocab.json")))
                {
                    return dir;
                }
            }
        }
        return "Qwen/Qwen3-TTS-12Hz-0.6B-CustomVoice";
    }

    public static string ResolveCudaBinDir(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured.Trim();
        }
        string cudaRoot = @"C:\Program Files\NVIDIA GPU Computing Toolkit\CUDA";
        if (!Directory.Exists(cudaRoot))
        {
            return "";
        }
        foreach (string verDir in Directory.GetDirectories(cudaRoot, "v13*").OrderByDescending(d => d))
        {
            string binX64 = Path.Combine(verDir, "bin", "x64");
            if (Directory.Exists(binX64) && Directory.GetFiles(binX64, "cublas64*.dll").Length > 0)
            {
                return binX64;
            }
            string bin = Path.Combine(verDir, "bin");
            if (Directory.Exists(bin) && Directory.GetFiles(bin, "cublas64*.dll").Length > 0)
            {
                return bin;
            }
        }
        return "";
    }

    public static bool IsAvailable(QwenRustTtsOptions options)
    {
        if (!options.AutoStart)
        {
            return !string.IsNullOrWhiteSpace(options.Url);
        }
        string exe = ResolveExePath(options.ExePath);
        return !string.IsNullOrWhiteSpace(exe) && File.Exists(exe);
    }

    public void StartWarmupInBackground()
    {
        if (!_options.AutoStart || _disposed)
        {
            return;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                await EnsureServerReadyAsync(CancellationToken.None).ConfigureAwait(false);
                // Préchauffe les noyaux CUDA avec une micro-synthèse jetée afin que le 1er "Salut !" sorte en < 1 s.
                var sw = Stopwatch.StartNew();
                await SynthesizeStreamingPcm24kAsync(
                    "ok",
                    null,
                    (_, _) => Task.CompletedTask,
                    CancellationToken.None).ConfigureAwait(false);
                _logger?.LogInformation("Préchauffage CUDA QwenRust TTS terminé en {Ms} ms.", sw.ElapsedMilliseconds);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning("Préchauffage QwenRust TTS échoué : {Msg}", ex.Message);
            }
        });
    }

    public async Task<byte[]> SynthesizePcm24kAsync(string text, string? voiceHint, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return Array.Empty<byte>();
        }
        using var ms = new MemoryStream();
        await SynthesizeStreamingPcm24kAsync(
            text,
            voiceHint,
            (chunk, _) =>
            {
                ms.Write(chunk, 0, chunk.Length);
                return Task.CompletedTask;
            },
            ct).ConfigureAwait(false);
        return ms.ToArray();
    }

    public async Task<int> SynthesizeStreamingPcm24kAsync(
        string text,
        string? voiceHint,
        Func<byte[], CancellationToken, Task> onChunk,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return 0;
        }
        await EnsureServerReadyAsync(ct).ConfigureAwait(false);

        string voice = string.IsNullOrWhiteSpace(_options.Voice) ? "aiden" : _options.Voice.Trim();
        string language = string.IsNullOrWhiteSpace(_options.Language) ? "french" : _options.Language.Trim();
        string payload = JsonSerializer.Serialize(new
        {
            voice,
            text,
            language,
        });

        using var req = new HttpRequestMessage(HttpMethod.Post, $"{_baseUrl}/tts-stream")
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json"),
        };
        using HttpResponseMessage resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            string err = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            throw new HttpRequestException($"QwenRust TTS a répondu {(int)resp.StatusCode} : {err}");
        }

        await using Stream stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await ReadBinaryStreamFramesAsync(stream, onChunk, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Décode le protocole binaire de qwen3-tts-candle :
    /// [chunkIndex: u32 BE][marker: u32 BE][sampleRate: u32 BE][dataLen: u32 BE][payload].
    /// </summary>
    public static async Task<int> ReadBinaryStreamFramesAsync(
        Stream stream,
        Func<byte[], CancellationToken, Task> onChunk,
        CancellationToken ct)
    {
        byte[] header = new byte[16];
        int totalBytes = 0;

        while (true)
        {
            int got = await ReadExactAsync(stream, header, 16, ct).ConfigureAwait(false);
            if (got == 0)
            {
                break;
            }
            if (got < 16)
            {
                throw new EndOfStreamException("En-tête de trame QwenRust incomplet.");
            }

            uint marker = ReadBeUInt32(header, 4);
            int sampleRate = (int)ReadBeUInt32(header, 8);
            int dataLen = (int)ReadBeUInt32(header, 12);

            byte[] payload = dataLen > 0 ? new byte[dataLen] : Array.Empty<byte>();
            if (dataLen > 0)
            {
                int read = await ReadExactAsync(stream, payload, dataLen, ct).ConfigureAwait(false);
                if (read < dataLen)
                {
                    throw new EndOfStreamException($"Trame audio QwenRust tronquée ({read}/{dataLen} o).");
                }
            }

            if (marker == FrameMarkerAudio)
            {
                if (payload.Length > 0)
                {
                    byte[] pcm24k = sampleRate > 0 && sampleRate != PcmAudio.OutputSampleRate
                        ? PcmAudio.ResampleMono16Bit(payload, sampleRate, PcmAudio.OutputSampleRate)
                        : payload;
                    totalBytes += pcm24k.Length;
                    await onChunk(pcm24k, ct).ConfigureAwait(false);
                }
            }
            else if (marker == FrameMarkerEnd)
            {
                break;
            }
            else if (marker == FrameMarkerError)
            {
                string msg = payload.Length > 0 ? Encoding.UTF8.GetString(payload) : "Erreur inconnue";
                throw new InvalidOperationException($"QwenRust TTS : {msg}");
            }
        }

        return totalBytes;
    }

    private async Task EnsureServerReadyAsync(CancellationToken ct)
    {
        if (await IsHealthyAsync(ct).ConfigureAwait(false))
        {
            return;
        }
        if (!_options.AutoStart)
        {
            throw new InvalidOperationException($"QwenRust TTS indisponible sur {_baseUrl} (AutoStart=false).");
        }

        await _startLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (await IsHealthyAsync(ct).ConfigureAwait(false))
            {
                return;
            }
            if (string.IsNullOrWhiteSpace(_exePath) || !File.Exists(_exePath))
            {
                throw new FileNotFoundException($"Binaire tts-server.exe introuvable : '{_exePath}'.");
            }

            KillManagedProcess();
            int port = Uri.TryCreate(_baseUrl, UriKind.Absolute, out Uri? uri) && uri.Port > 0
                ? uri.Port
                : 5051;
            string device = string.IsNullOrWhiteSpace(_options.Device) ? "cuda" : _options.Device.Trim();
            string logDir = Path.Combine(Path.GetTempPath(), "localvoiceserver-qwen-rust-logs");

            var psi = new ProcessStartInfo
            {
                FileName = _exePath,
                Arguments = $"--port {port} --model-path \"{_modelPath}\" --custom-voice-model \"{_modelPath}\" --device {device} --log-dir \"{logDir}\"",
                WorkingDirectory = Path.GetDirectoryName(_exePath) ?? "",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            if (!string.IsNullOrWhiteSpace(_cudaBinDir) && Directory.Exists(_cudaBinDir))
            {
                string existingPath = Environment.GetEnvironmentVariable("PATH") ?? "";
                psi.Environment["PATH"] = _cudaBinDir + Path.PathSeparator + existingPath;
            }

            _logger?.LogInformation("Démarrage automatique de QwenRust TTS ({Exe}, port={Port}, device={Device})...",
                Path.GetFileName(_exePath), port, device);
            Process proc = Process.Start(psi)
                ?? throw new InvalidOperationException($"Impossible de lancer {_exePath}.");
            _managedProcess = proc;

            string? lastError = null;
            proc.OutputDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data)
                    && (e.Data.Contains("listening on", StringComparison.OrdinalIgnoreCase)
                        || e.Data.Contains("ready", StringComparison.OrdinalIgnoreCase)
                        || e.Data.Contains("ERROR", StringComparison.OrdinalIgnoreCase)))
                {
                    _logger?.LogInformation("[qwen-rust] {Line}", e.Data);
                }
            };
            proc.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data))
                {
                    lastError = e.Data;
                    _logger?.LogWarning("[qwen-rust] {Line}", e.Data);
                }
            };
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            int timeoutSec = Math.Clamp(_options.StartupTimeoutSeconds, 10, 180);
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed.TotalSeconds < timeoutSec)
            {
                ct.ThrowIfCancellationRequested();
                if (proc.HasExited)
                {
                    throw new InvalidOperationException(
                        $"tts-server.exe s'est arrêté (code {proc.ExitCode}) : {lastError ?? "sans détail"}");
                }
                if (await IsHealthyAsync(ct).ConfigureAwait(false))
                {
                    _logger?.LogInformation("QwenRust TTS prêt sur {Url} en {Sec:F1} s.", _baseUrl, sw.Elapsed.TotalSeconds);
                    return;
                }
                await Task.Delay(400, ct).ConfigureAwait(false);
            }

            KillManagedProcess();
            throw new TimeoutException($"QwenRust TTS non prêt après {timeoutSec} s sur {_baseUrl}.");
        }
        finally
        {
            _startLock.Release();
        }
    }

    private async Task<bool> IsHealthyAsync(CancellationToken ct)
    {
        try
        {
            using var pingCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            pingCts.CancelAfter(TimeSpan.FromSeconds(2));
            using HttpResponseMessage resp = await _http.GetAsync($"{_baseUrl}/health", pingCts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return false;
            }
            string json = await resp.Content.ReadAsStringAsync(pingCts.Token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty("model_loaded", out JsonElement loaded)
                && loaded.ValueKind == JsonValueKind.True;
        }
        catch
        {
            return false;
        }
    }

    private void KillManagedProcess()
    {
        Process? proc = Interlocked.Exchange(ref _managedProcess, null);
        if (proc is null)
        {
            return;
        }
        try
        {
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
            }
        }
        catch
        {
        }
        finally
        {
            proc.Dispose();
        }
    }

    private static async Task<int> ReadExactAsync(Stream stream, byte[] buffer, int count, CancellationToken ct)
    {
        int offset = 0;
        while (offset < count)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(offset, count - offset), ct).ConfigureAwait(false);
            if (n == 0)
            {
                return offset;
            }
            offset += n;
        }
        return offset;
    }

    private static uint ReadBeUInt32(byte[] buf, int offset) =>
        ((uint)buf[offset] << 24)
        | ((uint)buf[offset + 1] << 16)
        | ((uint)buf[offset + 2] << 8)
        | buf[offset + 3];

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        KillManagedProcess();
        _startLock.Dispose();
    }
}
