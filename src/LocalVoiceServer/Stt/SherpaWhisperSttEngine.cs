using System.Text.RegularExpressions;
using LocalVoiceServer.Audio;
using SherpaOnnx;

namespace LocalVoiceServer.Stt;

/// <summary>
/// STT 100 % local via sherpa-onnx Whisper (ex. whisper-turbo int8) avec langue FORCÉE (ex. "fr"),
/// ce qui supprime les bascules aléatoires en anglais sur les voix lointaines ou le brouhaha.
/// </summary>
public sealed class SherpaWhisperSttEngine : ISttEngine, IDisposable
{
    public const string DefaultFolderName = "sherpa-onnx-whisper-small";

    private static readonly Regex BracketTagRegex = new(@"(\[[^\]]*\]|\([^)]*\)|♪[^♪]*♪)", RegexOptions.Compiled);

    private static readonly string[] KnownHallucinationSubstrings =
    {
        "sous-titrage",
        "sous-titres",
        "merci d'avoir regardé",
        "merci d'avoir écouté",
        "merci de votre attention",
        "amara.org",
        "st' 501",
        "st'501",
        "abonne-toi",
        "abonnez-vous",
        "radio-canada",
    };

    private readonly OfflineRecognizer _recognizer;
    private readonly object _sync = new();
    private readonly string _modelDir;
    private readonly string _language;
    private bool _disposed;

    public SherpaWhisperSttEngine(string modelDir, string language = "fr", int numThreads = 4)
    {
        _modelDir = modelDir;
        _language = NormalizeLanguage(language);
        string encoder = PickMatchingFile(modelDir, "*encoder*.int8.onnx", "*encoder*.onnx");
        string decoder = PickMatchingFile(modelDir, "*decoder*.int8.onnx", "*decoder*.onnx");
        string tokens = PickMatchingFile(modelDir, "*tokens.txt");

        var config = new OfflineRecognizerConfig
        {
            DecodingMethod = "greedy_search",
            FeatConfig = new FeatureConfig
            {
                SampleRate = PcmAudio.InputSampleRate,
                FeatureDim = 80,
            },
            ModelConfig = new OfflineModelConfig
            {
                Whisper = new OfflineWhisperModelConfig
                {
                    Encoder = encoder,
                    Decoder = decoder,
                    Language = _language,
                    Task = "transcribe",
                    TailPaddings = -1,
                },
                Tokens = tokens,
                NumThreads = Math.Clamp(numThreads, 1, Environment.ProcessorCount),
                Provider = "cpu",
                Debug = 0,
            },
        };
        _recognizer = new OfflineRecognizer(config);
    }

    public string Name => $"sherpa-whisper ({Path.GetFileName(_modelDir)}, lang={_language})";

    public static string DefaultModelDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LocalVoiceServer", "models", DefaultFolderName);

    public static string ResolveModelDir(string? configuredDir) =>
        string.IsNullOrWhiteSpace(configuredDir) ? DefaultModelDir : configuredDir.Trim();

    public static bool IsModelAvailable(string? configuredDir)
    {
        string dir = ResolveModelDir(configuredDir);
        if (!Directory.Exists(dir))
        {
            return false;
        }
        return Directory.GetFiles(dir, "*tokens.txt").Length > 0
            && Directory.GetFiles(dir, "*encoder*.onnx").Length > 0
            && Directory.GetFiles(dir, "*decoder*.onnx").Length > 0;
    }

    public static string NormalizeLanguage(string? language)
    {
        if (string.IsNullOrWhiteSpace(language))
        {
            return "fr";
        }
        string clean = language.Trim().ToLowerInvariant();
        int sep = clean.IndexOfAny(new[] { '-', '_' });
        return sep > 0 ? clean[..sep] : clean;
    }

    /// <summary>
    /// Filtre les hallucinations classiques de Whisper sur du bruit / silence
    /// (sous-titres YouTube/TV, balises [musique], ponctuation seule).
    /// </summary>
    public static string? FilterHallucinations(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }
        string cleaned = BracketTagRegex.Replace(raw, " ").Trim();
        cleaned = Regex.Replace(cleaned, @"\s+", " ").Trim();
        if (cleaned.Length == 0)
        {
            return null;
        }

        // Ignore si ne contient aucune lettre ni chiffre (ex. "...", "?!").
        bool hasAlphaNum = false;
        foreach (char c in cleaned)
        {
            if (char.IsLetterOrDigit(c))
            {
                hasAlphaNum = true;
                break;
            }
        }
        if (!hasAlphaNum)
        {
            return null;
        }

        string lower = cleaned.ToLowerInvariant();
        foreach (string phantom in KnownHallucinationSubstrings)
        {
            if (lower.Contains(phantom, StringComparison.Ordinal))
            {
                return null;
            }
        }
        return cleaned;
    }

    public Task<string?> TranscribeAsync(byte[] pcm16k, CancellationToken ct)
    {
        if (pcm16k.Length < 640)
        {
            return Task.FromResult<string?>(null);
        }
        return Task.Run(() => DecodeSync(pcm16k, ct), ct);
    }

    private string? DecodeSync(byte[] pcm16k, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        int count = pcm16k.Length / 2;
        float[] samples = new float[count];
        for (int i = 0; i < count; i++)
        {
            short v = (short)(pcm16k[i * 2] | (pcm16k[i * 2 + 1] << 8));
            samples[i] = v / 32768f;
        }
        PcmAudio.NormalizeSpeech(samples);

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using OfflineStream stream = _recognizer.CreateStream();
            // En français (BPE Whisper), la parole rapide dépasse facilement 6 tokens/s (défaut sherpa-onnx 2.0.2).
            stream.SetOption("max_tokens_per_second", "16");
            stream.AcceptWaveform(PcmAudio.InputSampleRate, samples);
            _recognizer.Decode(stream);
            return FilterHallucinations(stream.Result.Text);
        }
    }

    private static string PickMatchingFile(string dir, params string[] patterns)
    {
        foreach (string pattern in patterns)
        {
            string? found = Directory.GetFiles(dir, pattern).FirstOrDefault();
            if (found is not null)
            {
                return found;
            }
        }
        throw new FileNotFoundException($"Fichier modèle Whisper introuvable dans {dir} ({string.Join(" / ", patterns)}).");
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
            _recognizer.Dispose();
        }
    }
}
