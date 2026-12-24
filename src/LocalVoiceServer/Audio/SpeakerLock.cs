using SherpaOnnx;

namespace LocalVoiceServer.Audio;

public interface ISpeakerEmbeddingExtractor
{
    string Name { get; }
    float[]? ExtractEmbedding(byte[] pcm16k);
}

/// <summary>
/// Extracteur d'empreinte vocale 100 % local CPU via sherpa-onnx (ex. CAM++ 28 Mo, ~20 ms/énoncé).
/// Thread-safe : une seule instance partagée entre toutes les sessions.
/// </summary>
public sealed class SherpaSpeakerEmbeddingExtractor : ISpeakerEmbeddingExtractor, IDisposable
{
    public const string DefaultFileName = "3dspeaker_speech_campplus_sv_en_voxceleb_16k.onnx";

    private readonly SpeakerEmbeddingExtractor _extractor;
    private readonly object _sync = new();
    private readonly string _modelPath;
    private bool _disposed;

    public SherpaSpeakerEmbeddingExtractor(string modelPath, int numThreads = 2)
    {
        _modelPath = modelPath;
        var config = new SpeakerEmbeddingExtractorConfig
        {
            Model = modelPath,
            NumThreads = Math.Clamp(numThreads, 1, Environment.ProcessorCount),
            Debug = 0,
            Provider = "cpu",
        };
        _extractor = new SpeakerEmbeddingExtractor(config);
    }

    public string Name => $"sherpa-speaker ({Path.GetFileName(_modelPath)})";

    public static string DefaultModelPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LocalVoiceServer", "models", DefaultFileName);

    public static string ResolveModelPath(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured.Trim();
        }
        if (File.Exists(DefaultModelPath))
        {
            return DefaultModelPath;
        }
        string modelsDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "LocalVoiceServer", "models");
        if (Directory.Exists(modelsDir))
        {
            string? any = Directory.GetFiles(modelsDir, "*speaker*.onnx").FirstOrDefault()
                ?? Directory.GetFiles(modelsDir, "*titanet*.onnx").FirstOrDefault()
                ?? Directory.GetFiles(modelsDir, "*voxceleb*.onnx").FirstOrDefault();
            if (any is not null)
            {
                return any;
            }
        }
        return DefaultModelPath;
    }

    public static bool IsModelAvailable(string? configured) =>
        File.Exists(ResolveModelPath(configured));

    public float[]? ExtractEmbedding(byte[] pcm16k)
    {
        if (pcm16k.Length < 6400) // < 0,2 s
        {
            return null;
        }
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
            if (_disposed)
            {
                return null;
            }
            using OnlineStream stream = _extractor.CreateStream();
            stream.AcceptWaveform(PcmAudio.InputSampleRate, samples);
            stream.InputFinished();
            if (!_extractor.IsReady(stream))
            {
                return null;
            }
            float[] raw = _extractor.Compute(stream);
            return NormalizeL2(raw);
        }
    }

    public static float[]? NormalizeL2(float[]? v)
    {
        if (v is null || v.Length == 0)
        {
            return null;
        }
        double normSq = 0;
        for (int i = 0; i < v.Length; i++)
        {
            normSq += (double)v[i] * v[i];
        }
        double norm = Math.Sqrt(normSq);
        if (norm <= 1e-8)
        {
            return null;
        }
        float[] unit = new float[v.Length];
        for (int i = 0; i < v.Length; i++)
        {
            unit[i] = (float)(v[i] / norm);
        }
        return unit;
    }

    public static float CosineSimilarity(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        if (a.Length == 0 || a.Length != b.Length)
        {
            return 0f;
        }
        double dot = 0;
        double na = 0;
        double nb = 0;
        for (int i = 0; i < a.Length; i++)
        {
            dot += (double)a[i] * b[i];
            na += (double)a[i] * a[i];
            nb += (double)b[i] * b[i];
        }
        double denom = Math.Sqrt(na) * Math.Sqrt(nb);
        return denom <= 1e-8 ? 0f : (float)(dot / denom);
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
            _extractor.Dispose();
        }
    }
}

public enum SpeakerDecisionKind
{
    /// <summary>Pass-through (verrouillage désactivé ou en attente d'enrôlement initial).</summary>
    Accept,
    /// <summary>Voix reconnue comme celle du locuteur verrouillé.</summary>
    Matched,
    /// <summary>Rejeté car trop lointain par rapport au volume de référence du locuteur.</summary>
    RejectedTooFar,
    /// <summary>Rejeté car voix différente (pas de reprise de main possible).</summary>
    RejectedDifferentSpeaker,
    /// <summary>Voix différente mais proche : autorisé au STT uniquement pour vérifier le mot-clé de reprise ("Patate").</summary>
    CheckHandoffOnly,
}

public sealed record SpeakerDecision(
    SpeakerDecisionKind Kind,
    float? Similarity,
    double? MinProximityRms,
    float[]? Embedding)
{
    public bool ShouldRunStt =>
        Kind is SpeakerDecisionKind.Accept
            or SpeakerDecisionKind.Matched
            or SpeakerDecisionKind.CheckHandoffOnly;
}

/// <summary>
/// Garde par session : verrouille l'empreinte vocale + le volume de proximité du 1er interlocuteur
/// et filtre les autres voix de la pièce (avec reprise de main si quelqu'un dit "Patate").
/// </summary>
public sealed class SessionSpeakerGuard
{
    private readonly ISpeakerEmbeddingExtractor? _extractor;
    private readonly SpeakerLockOptions _options;
    private readonly object _sync = new();
    private float[]? _lockedEmbedding;
    private double _referenceRms;
    private int _enrollCount;

    public SessionSpeakerGuard(ISpeakerEmbeddingExtractor? extractor, SpeakerLockOptions options)
    {
        _extractor = extractor;
        _options = options;
    }

    public bool IsEnabled => _options.Enabled && _extractor is not null;

    public bool IsLocked
    {
        get
        {
            lock (_sync)
            {
                return _lockedEmbedding is not null;
            }
        }
    }

    public double ReferenceRms
    {
        get
        {
            lock (_sync)
            {
                return _referenceRms;
            }
        }
    }

    public SpeakerDecision Evaluate(byte[] pcm16k, double utteranceRms, bool voxLockActive = false)
    {
        if (!IsEnabled)
        {
            return new SpeakerDecision(SpeakerDecisionKind.Accept, null, null, null);
        }

        double durationSec = pcm16k.Length / 32000.0;
        float[]? locked;
        double refRms;
        lock (_sync)
        {
            locked = _lockedEmbedding;
            refRms = _referenceRms;
        }

        // 1. Pas encore verrouillé -> on extrait l'empreinte si la durée suffit,
        // le verrouillage effectif se fera après validation STT (CommitSpeaker).
        if (locked is null)
        {
            float[]? candidate = durationSec >= _options.MinEnrollDurationSec
                ? _extractor!.ExtractEmbedding(pcm16k)
                : null;
            return new SpeakerDecision(SpeakerDecisionKind.Accept, null, null, candidate);
        }

        // 2. Filtre de proximité relatif par rapport au volume de référence du locuteur.
        double minProx = 0;
        if (_options.RelativeProximityRatio > 0 && refRms > 0)
        {
            minProx = Math.Min(
                refRms * Math.Clamp(_options.RelativeProximityRatio, 0.05, 0.9),
                Math.Max(200.0, _options.MaxRelativeProximityFloorRms));
            if (utteranceRms < minProx)
            {
                return new SpeakerDecision(SpeakerDecisionKind.RejectedTooFar, null, minProx, null);
            }
        }

        // 3. Comparaison d'empreinte vocale.
        float[]? emb = _extractor!.ExtractEmbedding(pcm16k);
        if (emb is null)
        {
            // Énoncé trop court pour un embedding fiable mais proche en volume -> on laisse passer.
            return new SpeakerDecision(SpeakerDecisionKind.Accept, null, minProx > 0 ? minProx : null, null);
        }

        float sim = SherpaSpeakerEmbeddingExtractor.CosineSimilarity(emb, locked);
        // Un énoncé court (< 1,8 s pré-roll inclus, soit ~1 s de parole utile) a un embedding
        // CAM++ plus bruité : on applique le seuil court. De plus, lorsque VoxLock est déjà actif
        // en amont, le spectre est modifié (baisse typique de 0,03-0,06 sur la même voix) alors que
        // VoxLock atténue déjà les autres locuteurs : on applique une tolérance de 0,06.
        float threshold = durationSec < 1.8
            ? Math.Clamp(_options.ShortUtteranceThreshold, 0.1f, _options.SimilarityThreshold)
            : Math.Clamp(_options.SimilarityThreshold, 0.1f, 0.95f);
        if (voxLockActive)
        {
            threshold = Math.Max(0.14f, threshold - 0.06f);
        }

        if (sim >= threshold)
        {
            return new SpeakerDecision(SpeakerDecisionKind.Matched, sim, minProx > 0 ? minProx : null, emb);
        }

        if (_options.AllowWakeWordHandoff
            && !string.IsNullOrWhiteSpace(_options.HandoffKeyword)
            && utteranceRms >= _options.HandoffMinRms)
        {
            return new SpeakerDecision(SpeakerDecisionKind.CheckHandoffOnly, sim, minProx > 0 ? minProx : null, emb);
        }

        return new SpeakerDecision(SpeakerDecisionKind.RejectedDifferentSpeaker, sim, minProx > 0 ? minProx : null, emb);
    }

    /// <summary>
    /// Valide et verrouille (ou met doucement à jour) l'empreinte + le RMS de référence
    /// après qu'un énoncé a produit une vraie transcription non vide.
    /// </summary>
    public bool CommitSpeaker(float[]? embedding, double utteranceRms, bool forceReplace = false)
    {
        if (!IsEnabled)
        {
            return false;
        }
        lock (_sync)
        {
            if (forceReplace || _lockedEmbedding is null)
            {
                if (embedding is null)
                {
                    return false;
                }
                _lockedEmbedding = embedding;
                _referenceRms = utteranceRms;
                _enrollCount = 1;
                return true;
            }

            // Mise à jour douce (EMA) pour stabiliser le centroïde du locuteur :
            // plus réactive sur les 3 premiers tours (pour consolider un 1er énoncé court
            // et s'adapter au domaine VoxLock), puis très douce ensuite.
            if (embedding is not null && embedding.Length == _lockedEmbedding.Length)
            {
                float sim = SherpaSpeakerEmbeddingExtractor.CosineSimilarity(embedding, _lockedEmbedding);
                float minBlendSim = _enrollCount < 3
                    ? Math.Max(0.14f, _options.ShortUtteranceThreshold - 0.06f)
                    : _options.SimilarityThreshold;
                if (sim >= minBlendSim)
                {
                    float alpha = _enrollCount < 3 ? 0.35f : 0.15f;
                    float keep = 1f - alpha;
                    float[] blended = new float[_lockedEmbedding.Length];
                    for (int i = 0; i < blended.Length; i++)
                    {
                        blended[i] = _lockedEmbedding[i] * keep + embedding[i] * alpha;
                    }
                    float[]? norm = SherpaSpeakerEmbeddingExtractor.NormalizeL2(blended);
                    if (norm is not null)
                    {
                        _lockedEmbedding = norm;
                        _enrollCount++;
                    }
                }
            }
            if (utteranceRms > 0)
            {
                _referenceRms = _referenceRms * 0.8 + utteranceRms * 0.2;
            }
            return false;
        }
    }

    public bool MatchesHandoffKeyword(string? transcript)
    {
        if (string.IsNullOrWhiteSpace(transcript) || string.IsNullOrWhiteSpace(_options.HandoffKeyword))
        {
            return false;
        }
        return transcript.Contains(_options.HandoffKeyword.Trim(), StringComparison.OrdinalIgnoreCase);
    }
}
