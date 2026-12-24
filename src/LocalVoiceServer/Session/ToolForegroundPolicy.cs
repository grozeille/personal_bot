using System.Collections.Concurrent;
using LocalVoiceServer.Llm;
using LocalVoiceServer.Tts;

namespace LocalVoiceServer.Session;

/// <summary>
/// Mode d'exécution d'un appel d'outil côté serveur (pattern Foreground / Background léger).
/// </summary>
public enum ToolExecutionMode
{
    /// <summary>Outil rapide : exécution synchrone sans accusé vocal préalable.</summary>
    ForegroundImmediate,

    /// <summary>Outil lent : accusé vocal court en parallèle de l'exécution client.</summary>
    ForegroundWithAck,

    /// <summary>Réservé pour de futures tâches de fond asynchrones libérant le micro.</summary>
    BackgroundAsync,
}

/// <summary>Décision de planification pour un lot d'appels d'outils.</summary>
public sealed record ToolExecutionPlan(
    ToolExecutionMode Mode,
    string? PrimaryToolName,
    string? AckPhrase)
{
    public static ToolExecutionPlan Immediate { get; } = new(ToolExecutionMode.ForegroundImmediate, null, null);
}

/// <summary>
/// Politique légère Foreground / Background : associe aux outils clients lents
/// une très courte phrase d'attente (filler) afin de supprimer les silences gênants.
/// Extensible vers <see cref="ToolExecutionMode.BackgroundAsync"/> sans alourdir la pipeline.
/// </summary>
public static class ToolForegroundPolicy
{
    private static readonly Dictionary<string, string> SlowToolAckPhrases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["take_photo"] = "Attends, je regarde !",
        ["search_wikipedia"] = "Je regarde ça !",
        ["get_weather"] = "Je regarde la météo !",
        ["get_location"] = "Je regarde où on est !",
    };

    /// <summary>Phrases d'attente par défaut candidates au préchauffage en mémoire.</summary>
    public static IReadOnlyCollection<string> DefaultAckPhrases => SlowToolAckPhrases.Values;

    /// <summary>Détermine le mode d'exécution et l'éventuel accusé vocal pour un lot d'outils.</summary>
    public static ToolExecutionPlan Plan(IReadOnlyList<LlmToolCall> calls)
    {
        if (calls.Count == 0)
        {
            return ToolExecutionPlan.Immediate;
        }
        foreach (LlmToolCall call in calls)
        {
            if (SlowToolAckPhrases.TryGetValue(call.Name, out string? phrase))
            {
                return new ToolExecutionPlan(ToolExecutionMode.ForegroundWithAck, call.Name, phrase);
            }
        }
        return ToolExecutionPlan.Immediate;
    }
}

/// <summary>
/// Cache mémoire PCM 24 kHz pour les très courtes phrases d'accusé vocal des outils lents.
/// Évite de relancer le TTS à chaque appel et permet un départ quasi instantané (&lt; 5 ms).
/// </summary>
public sealed class ToolAckAudioCache
{
    private const int MaxEntries = 32;

    private readonly ConcurrentDictionary<string, byte[]> _pcmByKey = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _keyLocks = new(StringComparer.Ordinal);

    public int CachedCount => _pcmByKey.Count;

    /// <summary>Renvoie immédiatement le PCM 24 kHz s'il est déjà en cache mémoire.</summary>
    public bool TryGetCached(ITtsEngine tts, string phrase, string? voiceHint, out byte[] pcm24k)
    {
        string key = BuildKey(tts, phrase, voiceHint);
        if (_pcmByKey.TryGetValue(key, out byte[]? hit) && hit.Length > 0)
        {
            pcm24k = hit;
            return true;
        }
        // Fallback sur la clé préchauffée sans voiceHint (moteurs locaux à voix fixe).
        string defaultKey = BuildKey(tts, phrase, voiceHint: null);
        if (!string.Equals(defaultKey, key, StringComparison.Ordinal)
            && _pcmByKey.TryGetValue(defaultKey, out byte[]? defaultHit)
            && defaultHit.Length > 0)
        {
            pcm24k = defaultHit;
            return true;
        }
        pcm24k = Array.Empty<byte>();
        return false;
    }

    /// <summary>
    /// Retourne le PCM 24 kHz depuis le cache mémoire, ou le synthétise une fois via
    /// <paramref name="tts"/> puis le met en cache.
    /// </summary>
    public async Task<byte[]> GetOrSynthesizeAsync(
        ITtsEngine tts,
        string phrase,
        string? voiceHint,
        CancellationToken ct)
    {
        if (TryGetCached(tts, phrase, voiceHint, out byte[] cached))
        {
            return cached;
        }

        string cleaned = VoiceSessionHandler.CleanForTts(phrase);
        if (cleaned.Length == 0)
        {
            return Array.Empty<byte>();
        }

        string key = BuildKey(tts, phrase, voiceHint);
        SemaphoreSlim gate = _keyLocks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (TryGetCached(tts, phrase, voiceHint, out byte[] afterLock))
            {
                return afterLock;
            }

            byte[] pcm24k = await SynthesizeBufferedAsync(tts, cleaned, voiceHint, ct).ConfigureAwait(false);
            if (pcm24k.Length > 0)
            {
                if (_pcmByKey.Count >= MaxEntries)
                {
                    _pcmByKey.Clear();
                }
                _pcmByKey[key] = pcm24k;
            }
            return pcm24k;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Pré-synthétise en arrière-plan les phrases d'attente par défaut au démarrage.</summary>
    public async Task PrewarmDefaultPhrasesAsync(
        ITtsEngine tts,
        string? voiceHint,
        ILogger? logger,
        CancellationToken ct)
    {
        int warmed = 0;
        foreach (string phrase in ToolForegroundPolicy.DefaultAckPhrases.Distinct(StringComparer.Ordinal))
        {
            if (ct.IsCancellationRequested)
            {
                break;
            }
            try
            {
                byte[] pcm = await GetOrSynthesizeAsync(tts, phrase, voiceHint, ct).ConfigureAwait(false);
                if (pcm.Length > 0)
                {
                    warmed++;
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                logger?.LogWarning(ex, "Préchauffage filler TTS échoué pour '{Phrase}'.", phrase);
                break;
            }
        }
        if (warmed > 0)
        {
            logger?.LogInformation("Cache audio des fillers outils lents prêt ({Count} phrases en mémoire).", warmed);
        }
    }

    private static async Task<byte[]> SynthesizeBufferedAsync(
        ITtsEngine tts,
        string cleanedText,
        string? voiceHint,
        CancellationToken ct)
    {
        if (tts is IStreamingTtsEngine streaming)
        {
            using var ms = new MemoryStream();
            await streaming.SynthesizeStreamingPcm24kAsync(
                cleanedText,
                voiceHint,
                (chunk, _) =>
                {
                    if (chunk.Length > 0)
                    {
                        ms.Write(chunk, 0, chunk.Length);
                    }
                    return Task.CompletedTask;
                },
                ct).ConfigureAwait(false);
            if (ms.Length > 0)
            {
                return ms.ToArray();
            }
        }
        return await tts.SynthesizePcm24kAsync(cleanedText, voiceHint, ct).ConfigureAwait(false);
    }

    private static string BuildKey(ITtsEngine tts, string phrase, string? voiceHint)
    {
        // Les moteurs locaux utilisent une voix fixe côté serveur ; seul Gemini varie selon voiceHint.
        bool varyByVoice = tts is GeminiTtsEngine;
        string voicePart = varyByVoice ? (voiceHint ?? "").Trim().ToLowerInvariant() : "";
        return $"{tts.Name}|{voicePart}|{phrase.Trim()}";
    }
}
