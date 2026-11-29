using System.Text.RegularExpressions;
using LocalVoiceServer.Audio;
using SherpaOnnx;

namespace LocalVoiceServer.Stt;

/// <summary>
/// STT 100 % local haute précision via sherpa-onnx (NVIDIA Parakeet TDT 0.6B v3 int8,
/// 25 langues européennes dont le français natif, CPU int8 → 0 VRAM prise à Ollama).
/// Intègre les réglages éprouvés pour Parakeet TDT (padding min 1,5 s, BlankPenalty=-2,
/// normalisation bornée et rejet des rires/onomatopées parasites sur bruits secs).
/// </summary>
public sealed class SherpaParakeetSttEngine : ISttEngine, IDisposable
{
    public const string DefaultFolderName = "sherpa-onnx-nemo-parakeet-tdt-0.6b-v3-int8";
    private const int MinAudioSamples = PcmAudio.InputSampleRate * 1500 / 1000; // 1,5 s (24 000 échantillons)

    // Rires / toux que Parakeet produit sur un bruit sec ("ha ha ha", "hahaha", "hehe").
    private static readonly Regex LaughterRegex = new(@"^(?:h[aeu]h?){2,}$", RegexOptions.Compiled);
    private static readonly Regex NonLetterRegex = new(@"[^\p{L}]+", RegexOptions.Compiled);

    // Parasites courts isolés générés par Parakeet sur un bruit / souffle / clic micro.
    private static readonly HashSet<string> StandaloneNoiseFillers = new(StringComparer.OrdinalIgnoreCase)
    {
        "mm-hmm", "mmhmm", "mhm", "uh", "um", "hmm", "hm", "huh", "yeah", "and",
    };

    private static readonly string[] TrashPrefixes = { "mm-hmm", "mhm", "uh", "um", "hmm" };

    private readonly OfflineRecognizer _recognizer;
    private readonly object _sync = new();
    private readonly string _modelDir;
    private bool _disposed;

    public SherpaParakeetSttEngine(string modelDir, int numThreads = 4)
    {
        _modelDir = modelDir;
        string encoder = PickFile(modelDir, "encoder.int8.onnx", "encoder.onnx");
        string decoder = PickFile(modelDir, "decoder.int8.onnx", "decoder.onnx");
        string joiner = PickFile(modelDir, "joiner.int8.onnx", "joiner.onnx");
        string tokens = PickFile(modelDir, "tokens.txt");

        var config = new OfflineRecognizerConfig
        {
            DecodingMethod = "greedy_search",
            // Favorise légèrement le token blank sur le silence/bruit court (réduit les hallucinations Parakeet).
            BlankPenalty = -2.0f,
            FeatConfig = new FeatureConfig
            {
                SampleRate = PcmAudio.InputSampleRate,
                FeatureDim = 80,
            },
            ModelConfig = new OfflineModelConfig
            {
                Transducer = new OfflineTransducerModelConfig
                {
                    Encoder = encoder,
                    Decoder = decoder,
                    Joiner = joiner,
                },
                Tokens = tokens,
                ModelType = "nemo_transducer",
                NumThreads = Math.Clamp(numThreads, 1, Environment.ProcessorCount),
                Provider = "cpu",
                Debug = 0,
            },
        };
        _recognizer = new OfflineRecognizer(config);
    }

    public string Name => $"sherpa-parakeet ({Path.GetFileName(_modelDir)})";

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
        return File.Exists(Path.Combine(dir, "tokens.txt"))
            && (File.Exists(Path.Combine(dir, "encoder.int8.onnx")) || File.Exists(Path.Combine(dir, "encoder.onnx")))
            && (File.Exists(Path.Combine(dir, "decoder.int8.onnx")) || File.Exists(Path.Combine(dir, "decoder.onnx")))
            && (File.Exists(Path.Combine(dir, "joiner.int8.onnx")) || File.Exists(Path.Combine(dir, "joiner.onnx")));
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
        float[] raw = new float[count];
        for (int i = 0; i < count; i++)
        {
            short v = (short)(pcm16k[i * 2] | (pcm16k[i * 2 + 1] << 8));
            raw[i] = v / 32768f;
        }
        // Normalisation à -3 dBFS (~0,71) uniquement si le signal est clairement au-dessus du bruit de fond.
        PcmAudio.NormalizeSpeech(raw, targetPeak: 0.71f, maxGain: 6.0f, minRms: 0.005f);

        // Padding silence en fin jusqu'à 1,5 s min : fiabilise Parakeet TDT sur les mots courts ("Oui", "Calibration").
        float[] samples = raw.Length >= MinAudioSamples ? raw : PadTrailingSilence(raw, MinAudioSamples);

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using OfflineStream stream = _recognizer.CreateStream();
            stream.AcceptWaveform(PcmAudio.InputSampleRate, samples);
            _recognizer.Decode(stream);
            return CleanTranscript(stream.Result.Text);
        }
    }

    internal static float[] PadTrailingSilence(float[] samples, int minLength)
    {
        if (samples.Length >= minLength)
        {
            return samples;
        }
        float[] padded = new float[minLength];
        Array.Copy(samples, padded, samples.Length);
        return padded;
    }

    /// <summary>
    /// Filtre les rires/bruits secs ("ha ha ha") et parasites courts ("mm-hmm.", "uh", "yeah.")
    /// générés par Parakeet sur des bruits non vocaux.
    /// </summary>
    public static string? CleanTranscript(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }
        string text = raw.Trim();
        string letters = NonLetterRegex.Replace(text, "").ToLowerInvariant();
        if (letters.Length == 0 || LaughterRegex.IsMatch(letters))
        {
            return null;
        }

        string trimmedWord = text.Trim('.', ',', '!', '?', ';', ':', ' ');
        if (StandaloneNoiseFillers.Contains(trimmedWord))
        {
            return null;
        }

        // Retire un éventuel préfixe parasite en tête ("mm-hmm. Comment ça va ?" -> "Comment ça va ?").
        string[] parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        int start = 0;
        while (start < parts.Length)
        {
            string tok = parts[start].TrimEnd('.', ',', '!', '?', ';', ':');
            if (Array.Exists(TrashPrefixes, p => string.Equals(p, tok, StringComparison.OrdinalIgnoreCase)))
            {
                start++;
            }
            else
            {
                break;
            }
        }
        if (start >= parts.Length)
        {
            return null;
        }
        string cleaned = start == 0 ? text : string.Join(' ', parts, start, parts.Length - start);
        string cleanedLetters = NonLetterRegex.Replace(cleaned, "").ToLowerInvariant();
        return cleanedLetters.Length == 0 || LaughterRegex.IsMatch(cleanedLetters) ? null : cleaned;
    }

    private static string PickFile(string dir, params string[] names)
    {
        foreach (string name in names)
        {
            string full = Path.Combine(dir, name);
            if (File.Exists(full))
            {
                return full;
            }
        }
        throw new FileNotFoundException($"Fichier modèle Parakeet introuvable dans {dir} ({string.Join(" / ", names)}).");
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
