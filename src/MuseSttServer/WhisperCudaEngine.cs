using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Whisper.net;
using Whisper.net.Ggml;
using Whisper.net.LibraryLoader;

namespace MuseSttServer;

public sealed record SttTranscriptionResult(string Text, long ElapsedMs, double DurationSec);

/// <summary>
/// Moteur Whisper.net (whisper.cpp) 100 % .NET 8 avec accélération CUDA 12
/// (repli automatique CPU si aucun GPU NVIDIA). Réutilise un pool de processeurs
/// protégés par sémaphore pour transcrire en ~80-160 ms sur RTX 4070 Ti SUPER.
/// </summary>
public sealed class WhisperCudaEngine : IDisposable
{
    // Prompt vide par défaut : évite tout écho du prompt sur les clips bruités.
    public const string DefaultPrompt = "";

    private static readonly Regex BracketArtifactRegex = new(
        @"(\[[^\]]*\]|\([^\)]*\)|\*[^\*]*\*|♪[^♪]*♪)",
        RegexOptions.Compiled);

    private static readonly HashSet<string> KnownHallucinations = new(StringComparer.OrdinalIgnoreCase)
    {
        "merci.",
        "merci",
        "merci beaucoup.",
        "merci beaucoup",
        "merci d'avoir regardé.",
        "merci d'avoir regardé",
        "merci d'avoir regardé cette vidéo.",
        "sous-titres réalisés par la communauté d'amara.org",
        "sous-titres par la communauté d'amara.org",
        "sous-titrage société radio-canada",
        "sous-titrage st' 501",
        "thank you.",
        "thank you",
        "thanks.",
        "thanks for watching.",
        "you",
        "...",
    };

    private readonly WhisperFactory _factory;
    private readonly WhisperProcessor _partialProcessor;
    private readonly WhisperProcessor _finalProcessor;
    private readonly SemaphoreSlim _gpuGate = new(1, 1);

    public string ModelName { get; }
    public string ModelPath { get; }
    public string LoadedRuntime { get; }

    private WhisperCudaEngine(
        WhisperFactory factory,
        WhisperProcessor partialProcessor,
        WhisperProcessor finalProcessor,
        string modelName,
        string modelPath,
        string loadedRuntime)
    {
        _factory = factory;
        _partialProcessor = partialProcessor;
        _finalProcessor = finalProcessor;
        ModelName = modelName;
        ModelPath = modelPath;
        LoadedRuntime = loadedRuntime;
    }

    public static async Task<WhisperCudaEngine> CreateAsync(
        string? modelsDirectory,
        GgmlType ggmlType = GgmlType.LargeV3Turbo,
        QuantizationType quantization = QuantizationType.Q8_0,
        string language = "fr",
        string? initialPrompt = null,
        ILogger? logger = null,
        CancellationToken ct = default)
    {
        EnsureCudaBinInPath(logger);
        RuntimeOptions.RuntimeLibraryOrder = new List<RuntimeLibrary>
        {
            RuntimeLibrary.Cuda,
            RuntimeLibrary.Cpu,
        };

        string dir = string.IsNullOrWhiteSpace(modelsDirectory)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "MuseSttServer",
                "models")
            : modelsDirectory;
        Directory.CreateDirectory(dir);

        string qTag = quantization == QuantizationType.NoQuantization ? "" : $"-{quantization.ToString().ToLowerInvariant()}";
        string modelName = $"ggml-{ggmlType.ToString().ToLowerInvariant()}{qTag}.bin";
        string modelPath = Path.Combine(dir, modelName);

        if (!File.Exists(modelPath) || new FileInfo(modelPath).Length < 50_000_000)
        {
            logger?.LogInformation("Téléchargement du modèle Whisper {Model} dans {Path}...", modelName, modelPath);
            string tmpPath = modelPath + ".part";
            await using Stream remote = await WhisperGgmlDownloader.Default
                .GetGgmlModelAsync(ggmlType, quantization, ct)
                .ConfigureAwait(false);
            await using (FileStream fs = File.Create(tmpPath))
            {
                await remote.CopyToAsync(fs, ct).ConfigureAwait(false);
            }
            File.Move(tmpPath, modelPath, overwrite: true);
            logger?.LogInformation("Modèle Whisper téléchargé ({Mb:F1} Mo).", new FileInfo(modelPath).Length / (1024.0 * 1024.0));
        }

        string prompt = string.IsNullOrWhiteSpace(initialPrompt) ? DefaultPrompt : initialPrompt;
        var sw = Stopwatch.StartNew();
        WhisperFactory factory = WhisperFactory.FromPath(modelPath, new WhisperFactoryOptions
        {
            UseGpu = true,
        });

        WhisperProcessorBuilder partialBuilder = factory.CreateBuilder()
            .WithLanguage(language)
            .WithNoContext()
            .WithSingleSegment()
            .WithTemperature(0.0f)
            .WithTemperatureInc(0.0f)
            .WithNoSpeechThreshold(0.55f)
            .WithThreads(Math.Clamp(Environment.ProcessorCount / 2, 2, 8));
        if (!string.IsNullOrWhiteSpace(prompt)) partialBuilder.WithPrompt(prompt);
        WhisperProcessor partial = partialBuilder.Build();

        WhisperProcessorBuilder finalBuilder = factory.CreateBuilder()
            .WithLanguage(language)
            .WithNoContext()
            .WithTemperature(0.0f)
            .WithTemperatureInc(0.0f)
            .WithNoSpeechThreshold(0.55f)
            .WithThreads(Math.Clamp(Environment.ProcessorCount / 2, 2, 8));
        if (!string.IsNullOrWhiteSpace(prompt)) finalBuilder.WithPrompt(prompt);
        WhisperProcessor final = finalBuilder.Build();

        string runtime = RuntimeOptions.LoadedLibrary?.ToString() ?? "unknown";
        logger?.LogInformation("Whisper.net prêt en {Ms} ms (model={Model}, runtime={Runtime}).", sw.ElapsedMilliseconds, modelName, runtime);

        var engine = new WhisperCudaEngine(factory, partial, final, modelName, modelPath, runtime);
        // Warmup CUDA (1 s de silence) pour éliminer la latence de 1re inférence
        await engine.TranscribePcm16Async(new byte[32000], isFinal: false, ct).ConfigureAwait(false);
        return engine;
    }

    public Task<SttTranscriptionResult> TranscribePcm16Async(byte[] pcm16k, bool isFinal, CancellationToken ct) =>
        TranscribeCoreAsync(pcm16k, isFinal, normalizeQuiet: false, ct);

    /// <summary>
    /// Passe dédiée à la vérification wake word : applique une normalisation douce (max x6)
    /// pour que les voix douces/éloignées sur le micro Dell soient bien audibles par Whisper
    /// sans amplifier le silence pur.
    /// </summary>
    public Task<SttTranscriptionResult> TranscribeWakePcm16Async(byte[] pcm16k, CancellationToken ct) =>
        TranscribeCoreAsync(pcm16k, isFinal: false, normalizeQuiet: true, ct);

    private async Task<SttTranscriptionResult> TranscribeCoreAsync(byte[] pcm16k, bool isFinal, bool normalizeQuiet, CancellationToken ct)
    {
        double durationSec = pcm16k.Length / 32000.0;
        if (pcm16k.Length < 3200) // < 100 ms
        {
            return new SttTranscriptionResult("", 0, durationSec);
        }

        float[] samples = ConvertAndNormalizePcm16ToFloat(pcm16k, normalizeQuiet);
        var sw = Stopwatch.StartNew();
        await _gpuGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            WhisperProcessor proc = isFinal ? _finalProcessor : _partialProcessor;
            var sb = new StringBuilder();
            await foreach (SegmentData seg in proc.ProcessAsync(samples, ct).ConfigureAwait(false))
            {
                if (seg.NoSpeechProbability > 0.72f) continue;
                string part = seg.Text.Trim();
                if (part.Length == 0) continue;
                if (sb.Length > 0) sb.Append(' ');
                sb.Append(part);
            }
            string cleaned = CleanTranscript(sb.ToString());
            return new SttTranscriptionResult(cleaned, sw.ElapsedMilliseconds, durationSec);
        }
        finally
        {
            _gpuGate.Release();
        }
    }

    public static string CleanTranscript(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string s = BracketArtifactRegex.Replace(raw, " ");
        s = Regex.Replace(s, @"\s+", " ").Trim();
        s = s.TrimStart('-', '–', '—', ' ').Trim();
        if (s.Length == 0) return "";
        if (KnownHallucinations.Contains(s)) return "";
        if (!s.Any(char.IsLetterOrDigit)) return "";
        return s;
    }

    /// <summary>
    /// Convertit PCM16LE mono 16 kHz en float[-1..1] avec normalisation douce
    /// (compense le niveau modéré du micro Dell sans amplifier le silence pur).
    /// </summary>
    public static float[] ConvertAndNormalizePcm16ToFloat(byte[] pcm16, bool normalizeQuiet = false)
    {
        int n = pcm16.Length / 2;
        float[] dst = new float[n];
        float peak = 0f;
        for (int i = 0; i < n; i++)
        {
            short s = (short)(pcm16[i * 2] | (pcm16[i * 2 + 1] << 8));
            float f = s / 32768f;
            dst[i] = f;
            float a = MathF.Abs(f);
            if (a > peak) peak = a;
        }
        // Pour la vérif wake word sur micro Dell (voix à distance), normalisation douce vers pic 0,55
        // uniquement si le signal dépasse le bruit de fond pur (peak >= 0,012 ≈ maxAbs 400).
        if (normalizeQuiet && peak >= 0.012f && peak < 0.45f)
        {
            float gain = Math.Min(6.0f, 0.55f / peak);
            for (int i = 0; i < n; i++)
            {
                dst[i] = Math.Clamp(dst[i] * gain, -0.98f, 0.98f);
            }
        }
        return dst;
    }

    public static double ComputeRms(byte[] pcm16)
    {
        int n = pcm16.Length / 2;
        if (n == 0) return 0;
        double sumSq = 0;
        for (int i = 0; i < n; i++)
        {
            short s = (short)(pcm16[i * 2] | (pcm16[i * 2 + 1] << 8));
            sumSq += (double)s * s;
        }
        return Math.Sqrt(sumSq / n);
    }

    private static void EnsureCudaBinInPath(ILogger? logger)
    {
        var candidates = new List<string>();
        string? cudaEnv = Environment.GetEnvironmentVariable("CUDA_PATH");
        if (!string.IsNullOrWhiteSpace(cudaEnv))
        {
            candidates.Add(Path.Combine(cudaEnv, "bin"));
        }
        string cudaRoot = @"C:\Program Files\NVIDIA GPU Computing Toolkit\CUDA";
        if (Directory.Exists(cudaRoot))
        {
            foreach (string ver in Directory.GetDirectories(cudaRoot, "v12.*").OrderByDescending(d => d))
            {
                candidates.Add(Path.Combine(ver, "bin"));
            }
        }

        string currentPath = Environment.GetEnvironmentVariable("PATH") ?? "";
        var toPrepend = candidates
            .Where(Directory.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(d => !currentPath.Contains(d, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (toPrepend.Count > 0)
        {
            Environment.SetEnvironmentVariable("PATH", string.Join(Path.PathSeparator, toPrepend) + Path.PathSeparator + currentPath);
            logger?.LogInformation("CUDA bin ajouté au PATH : {Dirs}", string.Join(", ", toPrepend));
        }
    }

    public void Dispose()
    {
        _partialProcessor.Dispose();
        _finalProcessor.Dispose();
        _factory.Dispose();
        _gpuGate.Dispose();
    }
}
