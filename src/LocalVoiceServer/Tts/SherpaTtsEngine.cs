using System.Collections;
using LocalVoiceServer.Audio;
using SherpaOnnx;

namespace LocalVoiceServer.Tts;

public enum SherpaTtsKind
{
    Supertonic,
    Kokoro,
    Vits,
}

/// <summary>
/// TTS 100 % local en C# natif via sherpa-onnx (Supertonic 3, Kokoro multi-lang ou Piper VITS).
/// CPU int8 rapide (0 VRAM prise à Ollama), sortie rééchantillonnée en PCM 24 kHz mono 16 bits.
/// </summary>
public sealed class SherpaTtsEngine : ITtsEngine, IDisposable
{
    public const string DefaultSupertonicFolder = "sherpa-onnx-supertonic-3-tts-int8-2026-05-11";
    public const string DefaultKokoroFolder = "kokoro-int8-multi-lang-v1_0";

    private readonly OfflineTts _tts;
    private readonly SherpaTtsKind _kind;
    private readonly string _modelDir;
    private readonly string _lang;
    private readonly int _speakerId;
    private readonly float _speed;
    private readonly int _numSteps;
    private readonly object _sync = new();
    private bool _disposed;

    public SherpaTtsEngine(
        SherpaTtsKind kind,
        string modelDir,
        string lang = "fr",
        int speakerId = 0,
        float speed = 1.0f,
        int numSteps = 5,
        int numThreads = 4)
    {
        _kind = kind;
        _modelDir = modelDir;
        _lang = string.IsNullOrWhiteSpace(lang) ? "fr" : lang.Split('-')[0].ToLowerInvariant();
        _speakerId = Math.Max(0, speakerId);
        _speed = speed > 0.2f ? speed : 1.0f;
        _numSteps = Math.Clamp(numSteps, 2, 20);

        var modelConfig = new OfflineTtsModelConfig
        {
            NumThreads = Math.Clamp(numThreads, 1, Environment.ProcessorCount),
            Provider = "cpu",
            Debug = 0,
        };

        switch (kind)
        {
            case SherpaTtsKind.Supertonic:
                modelConfig.Supertonic = new OfflineTtsSupertonicModelConfig
                {
                    DurationPredictor = PickFile(modelDir, "duration_predictor.int8.onnx", "duration_predictor.onnx"),
                    TextEncoder = PickFile(modelDir, "text_encoder.int8.onnx", "text_encoder.onnx"),
                    VectorEstimator = PickFile(modelDir, "vector_estimator.int8.onnx", "vector_estimator.onnx"),
                    Vocoder = PickFile(modelDir, "vocoder.int8.onnx", "vocoder.onnx"),
                    TtsJson = PickFile(modelDir, "tts.json"),
                    UnicodeIndexer = PickFile(modelDir, "unicode_indexer.bin"),
                    VoiceStyle = PickFile(modelDir, "voice.bin", "voice_style.bin"),
                };
                break;

            case SherpaTtsKind.Kokoro:
                string kokoroDataDir = Path.Combine(modelDir, "espeak-ng-data");
                modelConfig.Kokoro = new OfflineTtsKokoroModelConfig
                {
                    Model = PickFile(modelDir, "model.int8.onnx", "model.onnx"),
                    Voices = PickFile(modelDir, "voices.bin"),
                    Tokens = PickFile(modelDir, "tokens.txt"),
                    DataDir = Directory.Exists(kokoroDataDir) ? kokoroDataDir : "",
                    Lang = _lang,
                };
                break;

            case SherpaTtsKind.Vits:
                string vitsDataDir = Path.Combine(modelDir, "espeak-ng-data");
                string onnx = Directory.GetFiles(modelDir, "*.onnx").FirstOrDefault()
                    ?? throw new FileNotFoundException($"Aucun fichier .onnx trouvé dans {modelDir}.");
                modelConfig.Vits = new OfflineTtsVitsModelConfig
                {
                    Model = onnx,
                    Tokens = PickFile(modelDir, "tokens.txt"),
                    DataDir = Directory.Exists(vitsDataDir) ? vitsDataDir : "",
                };
                break;
        }

        var ttsConfig = new OfflineTtsConfig
        {
            Model = modelConfig,
            MaxNumSentences = 2,
        };
        _tts = new OfflineTts(ttsConfig);
    }

    public string Name => $"sherpa-{_kind.ToString().ToLowerInvariant()} ({Path.GetFileName(_modelDir)}, sid={_speakerId}, lang={_lang})";

    public static string ModelsRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LocalVoiceServer", "models");

    public static string ResolveModelDir(SherpaTtsKind kind, string? configuredDir)
    {
        if (!string.IsNullOrWhiteSpace(configuredDir))
        {
            return configuredDir.Trim();
        }
        return kind switch
        {
            SherpaTtsKind.Supertonic => Path.Combine(ModelsRoot, DefaultSupertonicFolder),
            SherpaTtsKind.Kokoro => Path.Combine(ModelsRoot, DefaultKokoroFolder),
            _ => ModelsRoot,
        };
    }

    public static bool IsModelAvailable(SherpaTtsKind kind, string? configuredDir)
    {
        string dir = ResolveModelDir(kind, configuredDir);
        if (!Directory.Exists(dir))
        {
            return false;
        }
        return kind switch
        {
            SherpaTtsKind.Supertonic =>
                File.Exists(Path.Combine(dir, "tts.json"))
                && File.Exists(Path.Combine(dir, "unicode_indexer.bin"))
                && (File.Exists(Path.Combine(dir, "voice.bin")) || File.Exists(Path.Combine(dir, "voice_style.bin")))
                && (File.Exists(Path.Combine(dir, "vocoder.int8.onnx")) || File.Exists(Path.Combine(dir, "vocoder.onnx"))),
            SherpaTtsKind.Kokoro =>
                File.Exists(Path.Combine(dir, "voices.bin"))
                && File.Exists(Path.Combine(dir, "tokens.txt"))
                && (File.Exists(Path.Combine(dir, "model.int8.onnx")) || File.Exists(Path.Combine(dir, "model.onnx"))),
            SherpaTtsKind.Vits =>
                File.Exists(Path.Combine(dir, "tokens.txt"))
                && Directory.GetFiles(dir, "*.onnx").Length > 0,
            _ => false,
        };
    }

    public Task<byte[]> SynthesizePcm24kAsync(string text, string? voiceHint, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return Task.FromResult(Array.Empty<byte>());
        }
        return Task.Run(() => SynthesizeSync(text, ct), ct);
    }

    private byte[] SynthesizeSync(string text, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        float[] samples;
        int sampleRate;

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            OfflineTtsGeneratedAudio audio = _kind == SherpaTtsKind.Supertonic
                ? _tts.GenerateWithConfig(text, new OfflineTtsGenerationConfig
                {
                    Sid = _speakerId,
                    Speed = _speed,
                    NumSteps = _numSteps,
                    Extra = new Hashtable { ["lang"] = _lang },
                }, null)
                : _tts.Generate(text, _speed, _speakerId);

            try
            {
                samples = audio.Samples;
                sampleRate = audio.SampleRate;
            }
            finally
            {
                audio.Dispose();
            }
        }

        if (samples is null || samples.Length == 0)
        {
            return Array.Empty<byte>();
        }

        byte[] rawPcm = FloatToPcm16(samples);
        return PcmAudio.ResampleMono16Bit(rawPcm, sampleRate, PcmAudio.OutputSampleRate);
    }

    internal static byte[] FloatToPcm16(ReadOnlySpan<float> samples)
    {
        byte[] pcm = new byte[samples.Length * 2];
        for (int i = 0; i < samples.Length; i++)
        {
            float clamped = Math.Clamp(samples[i], -1f, 1f);
            short v = (short)Math.Round(clamped * 32767f);
            pcm[i * 2] = (byte)(v & 0xFF);
            pcm[i * 2 + 1] = (byte)((v >> 8) & 0xFF);
        }
        return pcm;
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
        throw new FileNotFoundException($"Fichier modèle Sherpa TTS introuvable dans {dir} ({string.Join(" / ", names)}).");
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
            _tts.Dispose();
        }
    }
}
