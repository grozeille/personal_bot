using LocalVoiceServer.Tts;
using SherpaOnnx;

namespace LocalVoiceServer.Audio;

/// <summary>
/// Pré-traitement audio temps réel par session :
/// 1) Débruitage continu (GTCRN / DPDFNet) pour éliminer TV, vaisselle et brouhaha ambiant.
/// 2) Bascule dynamique vers VoxLock (Target-Speaker Extraction) dès la 1ère phrase validée,
///    pour effacer physiquement les autres voix de la pièce en streaming (~24 ms, CPU int8).
/// </summary>
public interface ISessionAudioEnhancer : IDisposable
{
    string ActiveMode { get; }
    bool IsVoxLockActive { get; }
    byte[] ProcessChunk(ReadOnlySpan<byte> pcm16k);
    bool TryActivateVoxLock(byte[] referenceUtterancePcm16k);
    void Reset();
}

public sealed class SherpaSpeechEnhancer : ISessionAudioEnhancer
{
    public const string DefaultGtcrnFileName = "gtcrn_simple.onnx";
    public const string DefaultVoxLockFolderName = "sherpa-onnx-voxlock-int8";

    private readonly EnhancementOptions _options;
    private readonly ILogger? _logger;
    private readonly object _sync = new();
    private OnlineSpeechDenoiser? _denoiser;
    private string? _tempVoiceSamplePath;
    private string _activeMode = "off";
    private bool _voxLockActive;
    private int _consecutiveSilenceChunks;
    private bool _disposed;

    public SherpaSpeechEnhancer(EnhancementOptions options, ILogger? logger = null)
    {
        _options = options;
        _logger = logger;
        TryInitBaseDenoiser();
    }

    public string ActiveMode
    {
        get
        {
            lock (_sync)
            {
                return _activeMode;
            }
        }
    }

    public bool IsVoxLockActive
    {
        get
        {
            lock (_sync)
            {
                return _voxLockActive;
            }
        }
    }

    public static string ModelsRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LocalVoiceServer", "models");

    public static string ResolveGtcrnPath(string? configured) =>
        string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(ModelsRoot, DefaultGtcrnFileName)
            : configured.Trim();

    public static string ResolveVoxLockDir(string? configured) =>
        string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(ModelsRoot, DefaultVoxLockFolderName)
            : configured.Trim();

    public static bool IsGtcrnAvailable(string? configured) =>
        File.Exists(ResolveGtcrnPath(configured));

    public static bool IsVoxLockAvailable(string? configuredDir)
    {
        string dir = ResolveVoxLockDir(configuredDir);
        if (!Directory.Exists(dir))
        {
            return false;
        }
        return File.Exists(Path.Combine(dir, "enroll.onnx"))
            && (File.Exists(Path.Combine(dir, "chunk_int8.onnx")) || File.Exists(Path.Combine(dir, "chunk.onnx")));
    }

    public static string DescribeCapabilities(EnhancementOptions options)
    {
        var parts = new List<string>();
        string denoiser = (options.Denoiser ?? "off").Trim().ToLowerInvariant();
        if (denoiser == "gtcrn" && IsGtcrnAvailable(options.DenoiserModelPath))
        {
            parts.Add("gtcrn");
        }
        else if (denoiser == "dpdfnet" && !string.IsNullOrWhiteSpace(options.DenoiserModelPath) && File.Exists(options.DenoiserModelPath))
        {
            parts.Add("dpdfnet");
        }
        if (options.VoxLockEnabled && IsVoxLockAvailable(options.VoxLockModelDir))
        {
            parts.Add("voxlock");
        }
        return parts.Count > 0 ? string.Join(" + ", parts) : "off";
    }

    private void TryInitBaseDenoiser()
    {
        string kind = (_options.Denoiser ?? "off").Trim().ToLowerInvariant();
        if (kind == "off" || kind.Length == 0)
        {
            return;
        }
        try
        {
            var modelCfg = new OfflineSpeechDenoiserModelConfig
            {
                NumThreads = Math.Clamp(_options.NumThreads, 1, Environment.ProcessorCount),
                Provider = "cpu",
                Debug = 0,
            };

            if (kind == "gtcrn")
            {
                string path = ResolveGtcrnPath(_options.DenoiserModelPath);
                if (!File.Exists(path))
                {
                    return;
                }
                modelCfg.Gtcrn = new OfflineSpeechDenoiserGtcrnModelConfig { Model = path };
            }
            else if (kind == "dpdfnet")
            {
                string path = _options.DenoiserModelPath?.Trim() ?? "";
                if (!File.Exists(path))
                {
                    return;
                }
                modelCfg.Dpdfnet = new OfflineSpeechDenoiserDpdfNetModelConfig
                {
                    Model = path,
                    AttenuationLimitDb = 0f,
                };
            }
            else
            {
                return;
            }

            _denoiser = new OnlineSpeechDenoiser(new OnlineSpeechDenoiserConfig { Model = modelCfg });
            _activeMode = kind;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning("Initialisation débruiteur ({Kind}) échouée : {Msg}", kind, ex.Message);
            _denoiser = null;
            _activeMode = "off";
        }
    }

    public byte[] ProcessChunk(ReadOnlySpan<byte> pcm16k)
    {
        if (pcm16k.Length < 2)
        {
            return pcm16k.ToArray();
        }

        int count = pcm16k.Length / 2;
        int peak = 0;
        for (int i = 0; i < count; i++)
        {
            short s = (short)(pcm16k[i * 2] | (pcm16k[i * 2 + 1] << 8));
            int abs = s == short.MinValue ? 32767 : Math.Abs(s);
            if (abs > peak)
            {
                peak = abs;
            }
        }

        lock (_sync)
        {
            if (_disposed || _denoiser is null)
            {
                return pcm16k.ToArray();
            }

            // Court-circuite VoxLock/GTCRN sur silence numérique pur (ex. micro tablette en sourdine)
            // après 5 chunks (~500 ms) pour laisser la queue STFT se vider proprement.
            if (peak <= 25)
            {
                _consecutiveSilenceChunks++;
                if (_consecutiveSilenceChunks > 5)
                {
                    return new byte[count * 2];
                }
            }
            else
            {
                _consecutiveSilenceChunks = 0;
            }

            float[] samples = new float[count];
            for (int i = 0; i < count; i++)
            {
                short s = (short)(pcm16k[i * 2] | (pcm16k[i * 2 + 1] << 8));
                samples[i] = s / 32768f;
            }

            DenoisedAudio output = _denoiser.Run(samples, PcmAudio.InputSampleRate);
            float[] outSamples = output.Samples;
            if (outSamples is null || outSamples.Length == 0)
            {
                return Array.Empty<byte>();
            }
            byte[] pcm = SherpaTtsEngine.FloatToPcm16(outSamples);
            if (output.SampleRate > 0 && output.SampleRate != PcmAudio.InputSampleRate)
            {
                pcm = PcmAudio.ResampleMono16Bit(pcm, output.SampleRate, PcmAudio.InputSampleRate);
            }
            return pcm;
        }
    }

    public bool TryActivateVoxLock(byte[] referenceUtterancePcm16k)
    {
        if (!_options.VoxLockEnabled || !IsVoxLockAvailable(_options.VoxLockModelDir))
        {
            return false;
        }
        double durSec = referenceUtterancePcm16k.Length / 32000.0;
        if (durSec < _options.VoxLockMinEnrollSeconds)
        {
            return false;
        }

        lock (_sync)
        {
            if (_disposed || _voxLockActive)
            {
                return false;
            }
        }

        string dir = ResolveVoxLockDir(_options.VoxLockModelDir);
        string enroll = Path.Combine(dir, "enroll.onnx");
        string chunk = File.Exists(Path.Combine(dir, "chunk_int8.onnx"))
            ? Path.Combine(dir, "chunk_int8.onnx")
            : Path.Combine(dir, "chunk.onnx");

        string tmpWav = Path.Combine(Path.GetTempPath(), $"patate-voxlock-{Guid.NewGuid():N}.wav");
        OnlineSpeechDenoiser? newDenoiser = null;
        try
        {
            // Normalise doucement la prise de référence avant enrôlement VoxLock.
            byte[] normalizedRef = NormalizePcmForEnroll(referenceUtterancePcm16k);
            File.WriteAllBytes(tmpWav, PcmAudio.WrapWav(normalizedRef, PcmAudio.InputSampleRate));

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var cfg = new OnlineSpeechDenoiserConfig
            {
                Model = new OfflineSpeechDenoiserModelConfig
                {
                    Voxlock = new OfflineSpeechDenoiserVoxLockModelConfig
                    {
                        EnrollModel = enroll,
                        ChunkModel = chunk,
                        VoiceSample = tmpWav,
                    },
                    NumThreads = Math.Clamp(_options.NumThreads, 1, Environment.ProcessorCount),
                    Provider = "cpu",
                    Debug = 0,
                },
            };
            newDenoiser = new OnlineSpeechDenoiser(cfg);
            sw.Stop();

            lock (_sync)
            {
                if (_disposed)
                {
                    newDenoiser.Dispose();
                    TryDeleteFile(tmpWav);
                    return false;
                }
                OnlineSpeechDenoiser? old = _denoiser;
                string? oldTmp = _tempVoiceSamplePath;
                _denoiser = newDenoiser;
                _tempVoiceSamplePath = tmpWav;
                _activeMode = "voxlock";
                _voxLockActive = true;
                _consecutiveSilenceChunks = 0;
                newDenoiser = null;

                old?.Dispose();
                TryDeleteFile(oldTmp);
            }

            _logger?.LogInformation("VoxLock activé sur la voix du locuteur ({Dur:F1} s réf., init {Ms} ms).",
                durSec, sw.ElapsedMilliseconds);
            return true;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning("Échec activation VoxLock ({Msg}), maintien du mode {Mode}.", ex.Message, ActiveMode);
            newDenoiser?.Dispose();
            TryDeleteFile(tmpWav);
            return false;
        }
    }

    public void Reset()
    {
        lock (_sync)
        {
            if (!_disposed)
            {
                _consecutiveSilenceChunks = 0;
                _denoiser?.Reset();
            }
        }
    }

    private static byte[] NormalizePcmForEnroll(byte[] pcm16k)
    {
        int count = pcm16k.Length / 2;
        float[] samples = new float[count];
        for (int i = 0; i < count; i++)
        {
            short s = (short)(pcm16k[i * 2] | (pcm16k[i * 2 + 1] << 8));
            samples[i] = s / 32768f;
        }
        PcmAudio.NormalizeSpeech(samples);
        byte[] normalized = SherpaTtsEngine.FloatToPcm16(samples);

        // sherpa-onnx VoxLock exige un extrait >= 3,0 s (sinon PrepareVoxLockVoiceSample l'ignore).
        // Si la 1ère phrase est plus courte (ex. 1,0 s "calibration"), on la répète proprement
        // avec 100 ms de silence jusqu'à >= 3,2 s pour verrouiller VoxLock dès le 1er tour.
        const int minVoxLockBytes = (int)(3.2 * PcmAudio.InputSampleRate * PcmAudio.BytesPerSample); // 102 400 o
        if (normalized.Length >= minVoxLockBytes || normalized.Length == 0)
        {
            return normalized;
        }
        byte[] gap = new byte[3200]; // 100 ms de silence
        using var ms = new MemoryStream(minVoxLockBytes + normalized.Length);
        while (ms.Length < minVoxLockBytes)
        {
            if (ms.Length > 0)
            {
                ms.Write(gap, 0, gap.Length);
            }
            ms.Write(normalized, 0, normalized.Length);
        }
        return ms.ToArray();
    }

    private static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            _denoiser?.Dispose();
            _denoiser = null;
            TryDeleteFile(_tempVoiceSamplePath);
            _tempVoiceSamplePath = null;
        }
    }
}
