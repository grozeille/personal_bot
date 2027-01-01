using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MuseTablet.Muse;

/// <summary>
/// Classifieur local conservateur des réflexes de geste synchronisés avec la synthèse vocale
/// (spec `docs/spec-reflexes-pensee-en-attente-patate.md` §3) : déterministe, sans LLM.
/// Ne décide un geste qu'en début de réponse sur des marqueurs français évidents ;
/// en cas de doute (réponse ambiguë, double négation, question générique) → aucun geste.
/// Retourne au plus UN nom de geste de la bibliothèque (`MuseHeadController`).
/// </summary>
internal static class MuseReflexClassifier
{
    public const string NodYes = "nod_yes";
    public const string ShakeNo = "shake_no";
    public const string TiltCurious = "tilt_curious";
    public const string ExcitedWiggle = "excited_wiggle";
    public const string Listening = "listening";

    private static readonly string[] YesPrefixes =
    {
        "oui", "ouais", "bien sur", "exactement", "tout a fait", "c est ca", "c est cela",
        "d accord", "avec plaisir", "volontiers", "bravo", "super", "genial", "incroyable", "youpi",
    };

    private static readonly string[] NoPrefixes =
    {
        "non", "pas du tout", "jamais", "pas vraiment", "absolument pas", "certainement pas", "surtout pas",
    };

    private static readonly string[] TiltPrefixes =
    {
        "je ne sais pas", "je sais pas", "hmm", "je me demande", "bonne question", "et toi",
    };

    private static readonly string[] ExcitedMarkers =
    {
        "tu as gagne", "tu as gagné", "championne", "champion", "victoire", "youpi",
    };

    /// <summary>Classe le texte d'une réponse déjà synthétisée ; null = aucun geste.</summary>
    public static string? Classify(string? replyText)
    {
        if (string.IsNullOrWhiteSpace(replyText)) return null;
        string norm = Normalize(replyText);
        if (norm.Length == 0 || norm.StartsWith("[silence]", StringComparison.Ordinal)) return null;

        // Premier segment (avant ponctuation forte) : les marqueurs ne valent qu'en ouverture.
        string head = norm;
        int cut = head.IndexOfAny(new[] { '!', '?', '.', ';' });
        string firstSegment = cut >= 0 ? head[..cut].Trim() : head;

        bool hasYesWord = ContainsWord(firstSegment, "oui") || ContainsWord(firstSegment, "ouais");
        bool hasNoWord = ContainsWord(firstSegment, "non");

        // Ambiguïté franche : oui ET non dans le même segment (« Non mais oui… ») → rien.
        if (hasYesWord && hasNoWord) return null;
        // Double négation collée au marqueur (« pas non plus », « non… enfin si ») → rien.
        if (firstSegment.StartsWith("pas non", StringComparison.Ordinal)
            || firstSegment.StartsWith("non pas oui", StringComparison.Ordinal)) return null;

        // Incertitude explicite d'abord : « Je ne sais pas » contient une négation.
        if (StartsWithAny(firstSegment, TiltPrefixes)) return TiltCurious;

        // Victoire explicite (rare, cooldown long côté gate) — avant le oui générique.
        foreach (string marker in ExcitedMarkers)
        {
            if (norm.Contains(marker, StringComparison.Ordinal)
                && (firstSegment.StartsWith("bravo", StringComparison.Ordinal)
                    || firstSegment.Contains(marker, StringComparison.Ordinal)))
            {
                return ExcitedWiggle;
            }
        }

        if (StartsWithAny(firstSegment, NoPrefixes))
        {
            // « Non » suivi d'une question en retour (« Non, tu veux… ? ») reste un non franc.
            return ShakeNo;
        }
        if (StartsWithAny(firstSegment, YesPrefixes)) return NodYes;

        // Question générique ou réponse quelconque → aucun geste (mieux vaut rater que hocher à contresens).
        return null;
    }

    internal static bool StartsWithAny(string text, IEnumerable<string> prefixes)
    {
        foreach (string p in prefixes)
        {
            if (text.Equals(p, StringComparison.Ordinal)) return true;
            if (text.Length > p.Length && text.StartsWith(p, StringComparison.Ordinal)
                && !char.IsLetter(text[p.Length]))
            {
                return true;
            }
        }
        return false;
    }

    internal static bool ContainsWord(string text, string word)
    {
        int idx = 0;
        while (idx < text.Length)
        {
            int found = text.IndexOf(word, idx, StringComparison.Ordinal);
            if (found < 0) return false;
            bool beforeOk = found == 0 || !char.IsLetter(text[found - 1]);
            int after = found + word.Length;
            bool afterOk = after >= text.Length || !char.IsLetter(text[after]);
            if (beforeOk && afterOk) return true;
            idx = found + 1;
        }
        return false;
    }

    /// <summary>Minuscules, sans accents, markdown retiré, espaces compactés.</summary>
    internal static string Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        string cleaned = text.Replace("**", "", StringComparison.Ordinal)
            .Replace('\'', ' ').Replace('\'', ' ')
            .Trim().TrimStart('"');
        string decomposed = cleaned.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (char c in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
            sb.Append(char.ToLowerInvariant(c));
        }
        string lowered = sb.ToString().Normalize(NormalizationForm.FormC);
        var outSb = new StringBuilder(lowered.Length);
        bool lastSpace = false;
        foreach (char c in lowered)
        {
            if (char.IsWhiteSpace(c)) { if (!lastSpace) outSb.Append(' '); lastSpace = true; }
            else { outSb.Append(c); lastSpace = false; }
        }
        return outSb.ToString().Trim();
    }
}

/// <summary>
/// Porte de décision des réflexes (temps injecté par l'appelant) : cooldown par geste,
/// anti-double si l'agent a joué un geste récemment, un seul réflexe par réponse,
/// plafond journalier pour `excited_wiggle`, espacement des micro-hochements `listening`.
/// </summary>
internal sealed class MuseReflexGate
{
    public static readonly TimeSpan SameGestureCooldown = TimeSpan.FromSeconds(20);
    public static readonly TimeSpan AgentGestureBlock = TimeSpan.FromSeconds(8);
    public static readonly TimeSpan ListeningSpacing = TimeSpan.FromSeconds(12);
    public static readonly TimeSpan ExcitedSpacing = TimeSpan.FromHours(1);
    public const int MaxExcitedPerDay = 3;

    private readonly object _lock = new();
    private readonly Dictionary<string, DateTime> _lastByGesture = new(StringComparer.OrdinalIgnoreCase);
    private string? _lastResponseId;
    private bool _responseDecided;
    private DateTime _excitedDayUtc = DateTime.MinValue;
    private int _excitedToday;

    /// <summary>Tente d'autoriser un réflexe. <paramref name="utcNow"/> est injecté (tests à temps simulé).</summary>
    public bool TryDecide(
        string gestureName,
        string? responseId,
        DateTime? lastAgentGestureUtc,
        DateTime utcNow,
        out string reason)
    {
        string g = (gestureName ?? "").Trim().ToLowerInvariant();
        lock (_lock)
        {
            if (g.Length == 0) { reason = "empty_gesture"; return false; }

            // Un seul réflexe par réponse.
            if (!string.IsNullOrEmpty(responseId))
            {
                if (string.Equals(_lastResponseId, responseId, StringComparison.Ordinal) && _responseDecided)
                {
                    reason = "already_decided_for_response";
                    return false;
                }
            }

            // Anti-double : l'agent a joué un geste juste avant (il a la priorité dans son tour).
            if (lastAgentGestureUtc is { } agentAt && utcNow - agentAt < AgentGestureBlock)
            {
                reason = "agent_gesture_recent";
                return false;
            }

            if (string.Equals(g, MuseReflexClassifier.Listening, StringComparison.OrdinalIgnoreCase))
            {
                if (_lastByGesture.TryGetValue(g, out DateTime lastL) && utcNow - lastL < ListeningSpacing)
                {
                    reason = "listening_spacing";
                    return false;
                }
            }
            else if (string.Equals(g, MuseReflexClassifier.ExcitedWiggle, StringComparison.OrdinalIgnoreCase))
            {
                DateTime day = utcNow.Date;
                if (day != _excitedDayUtc) { _excitedDayUtc = day; _excitedToday = 0; }
                if (_lastByGesture.TryGetValue(g, out DateTime lastE) && utcNow - lastE < ExcitedSpacing)
                {
                    reason = "excited_spacing";
                    return false;
                }
                if (_excitedToday >= MaxExcitedPerDay)
                {
                    reason = "excited_daily_cap";
                    return false;
                }
                _excitedToday++;
            }
            else if (_lastByGesture.TryGetValue(g, out DateTime lastG) && utcNow - lastG < SameGestureCooldown)
            {
                reason = "cooldown_same_gesture";
                return false;
            }

            _lastByGesture[g] = utcNow;
            if (!string.IsNullOrEmpty(responseId))
            {
                _lastResponseId = responseId;
                _responseDecided = true;
            }
            reason = "ok";
            return true;
        }
    }

    /// <summary>Nouvelle réponse : réarme la règle « un seul réflexe par réponse ».</summary>
    public void BeginResponse(string? responseId)
    {
        lock (_lock)
        {
            _lastResponseId = responseId;
            _responseDecided = false;
        }
    }
}

internal sealed class MuseReflexSettingsFile
{
    [JsonPropertyName("enabled")] public bool Enabled { get; set; } = true;
}

/// <summary>Interrupteur `head.reflexes(enabled?)` persisté dans `reflexes.json` (même style que `head.idle_scan`).</summary>
internal sealed class MuseReflexSettingsStore
{
    public const string FileName = "reflexes.json";
    private readonly object _lock = new();
    private readonly string _filePath;
    private bool _enabled = true;
    private bool _loaded;

    public MuseReflexSettingsStore(string? stateDirectory = null)
    {
        string dir = string.IsNullOrWhiteSpace(stateDirectory)
            ? MuseCredentialStore.DefaultStateDirectory
            : stateDirectory.Trim();
        _filePath = Path.Combine(dir, FileName);
    }

    public string FilePath => _filePath;

    public bool Enabled
    {
        get { lock (_lock) { EnsureLoadedLocked(); return _enabled; } }
    }

    public bool SetEnabled(bool enabled)
    {
        lock (_lock)
        {
            EnsureLoadedLocked();
            _enabled = enabled;
            SaveLocked();
            return _enabled;
        }
    }

    private void EnsureLoadedLocked()
    {
        if (_loaded) return;
        _loaded = true;
        try
        {
            if (!File.Exists(_filePath)) return;
            var data = JsonSerializer.Deserialize<MuseReflexSettingsFile>(File.ReadAllText(_filePath));
            if (data is not null) _enabled = data.Enabled;
        }
        catch { }
    }

    private void SaveLocked()
    {
        try
        {
            string? dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string tmp = _filePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(new MuseReflexSettingsFile { Enabled = _enabled }, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
            File.Move(tmp, _filePath, overwrite: true);
        }
        catch { }
    }
}
