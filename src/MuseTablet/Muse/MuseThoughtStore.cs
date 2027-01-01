using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MuseTablet.Muse;

/// <summary>Pensée en attente (spec §5) : un texte court prêt à dire, jamais dit spontanément.</summary>
internal sealed class MusePendingThought
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("type")] public string Type { get; set; } = "general";
    [JsonPropertyName("text")] public string Text { get; set; } = "";
    [JsonPropertyName("created_at")] public DateTime CreatedUtc { get; set; }
    [JsonPropertyName("expires_at")] public DateTime ExpiresUtc { get; set; }
    [JsonPropertyName("source_event")] public string? SourceEvent { get; set; }

    public MusePendingThought Clone() => new()
    {
        Id = Id,
        Type = Type,
        Text = Text,
        CreatedUtc = CreatedUtc,
        ExpiresUtc = ExpiresUtc,
        SourceEvent = SourceEvent,
    };
}

/// <summary>
/// Pensée en attente unique persistée (`thought.json`) : set remplace, expiration silencieuse
/// journalisée, consommation armant le cooldown du type. Le natif ne rédige rien : c'est
/// l'agent (ou le moteur d'événements natif) qui fournit le texte via `thought.set`.
/// Temps injecté par paramètre (tests déterministes).
/// </summary>
internal sealed class MuseThoughtStore
{
    public const string FileName = "thought.json";
    public static readonly TimeSpan DefaultExpiresAfter = TimeSpan.FromHours(2);
    public static readonly TimeSpan ThoughtTypeCooldown = TimeSpan.FromHours(12);
    public const int MaxTextLength = 280;

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    private readonly object _lock = new();
    private readonly string _filePath;
    private readonly MuseInteractionJournal? _journal;
    private MusePendingThought? _pending;
    private bool _loaded;

    /// <summary>Levé (hors verrou) à chaque changement d'état : set, consommation, expiration.</summary>
    public event Action? Changed;

    public MuseThoughtStore(string? stateDirectory = null, MuseInteractionJournal? journal = null)
    {
        string dir = string.IsNullOrWhiteSpace(stateDirectory)
            ? MuseCredentialStore.DefaultStateDirectory
            : stateDirectory.Trim();
        _filePath = Path.Combine(dir, FileName);
        _journal = journal;
    }

    public string FilePath => _filePath;

    /// <summary>Crée/remplace la pensée en attente. Refus si le même type vient d'être la pensée précédente (variété, §6).</summary>
    public (bool Ok, string Reason, MusePendingThought? Thought) Set(
        string? text,
        string? type,
        double? expiresHours,
        string? sourceEvent,
        DateTime utcNow)
    {
        string cleanText = (text ?? "").Trim();
        if (cleanText.Length == 0) return (false, "empty_text", null);
        if (cleanText.Length > MaxTextLength) cleanText = cleanText[..MaxTextLength].Trim();
        string cleanType = string.IsNullOrWhiteSpace(type) ? "general" : type.Trim().ToLowerInvariant();
        TimeSpan ttl = expiresHours is { } h && double.IsFinite(h)
            ? TimeSpan.FromHours(Math.Clamp(h, 0.1, 48.0))
            : DefaultExpiresAfter;

        bool changed = false;
        (bool, string, MusePendingThought?) result;
        lock (_lock)
        {
            EnsureLoadedLocked();
            ExpireIfNeededLocked(utcNow);

            if (_journal is not null && _journal.WouldRepeatThoughtType(cleanType, utcNow))
            {
                return (false, "same_type_as_last_thought", null);
            }

            // Remplacement : l'ancienne pensée non dite est journalisée comme ignorée.
            if (_pending is not null)
            {
                _journal?.Record("thought." + _pending.Type, "ignored", utcNow);
            }

            _pending = new MusePendingThought
            {
                Id = Guid.NewGuid().ToString("N"),
                Type = cleanType,
                Text = cleanText,
                CreatedUtc = utcNow,
                ExpiresUtc = utcNow + ttl,
                SourceEvent = string.IsNullOrWhiteSpace(sourceEvent) ? null : sourceEvent.Trim(),
            };
            SaveLocked();
            _journal?.Record("thought." + cleanType, "shown", utcNow);
            changed = true;
            result = (true, "ok", _pending.Clone());
        }
        if (changed) Changed?.Invoke();
        return result;
    }

    /// <summary>Pensée active (expire paresseusement si nécessaire), ou null.</summary>
    public MusePendingThought? GetActive(DateTime utcNow)
    {
        MusePendingThought? result;
        bool changed = false;
        lock (_lock)
        {
            EnsureLoadedLocked();
            changed = ExpireIfNeededLocked(utcNow);
            result = _pending?.Clone();
        }
        if (changed) Changed?.Invoke();
        return result;
    }

    public bool HasActiveThought(DateTime utcNow) => GetActive(utcNow) is not null;

    /// <summary>Consomme la pensée (dite à voix haute) : icône éteinte, cooldown du type armé dans le journal.</summary>
    public bool Consume(DateTime utcNow, string outcome = "said")
    {
        bool changed = false;
        bool consumed = false;
        lock (_lock)
        {
            EnsureLoadedLocked();
            ExpireIfNeededLocked(utcNow);
            if (_pending is not null)
            {
                string type = _pending.Type;
                _pending = null;
                SaveLocked();
                string o = string.IsNullOrWhiteSpace(outcome) ? "said" : outcome.Trim();
                _journal?.Record("thought." + type, o, utcNow,
                    o == "said" ? utcNow + ThoughtTypeCooldown : null);
                changed = true;
                consumed = true;
            }
        }
        if (changed) Changed?.Invoke();
        return consumed;
    }

    /// <summary>Annule la pensée en attente sans la dire (journalisée ignorée).</summary>
    public bool Clear(DateTime utcNow, string? reason = null)
    {
        bool changed = false;
        bool cleared = false;
        lock (_lock)
        {
            EnsureLoadedLocked();
            ExpireIfNeededLocked(utcNow);
            if (_pending is not null)
            {
                string type = _pending.Type;
                _pending = null;
                SaveLocked();
                _journal?.Record("thought." + type, "ignored", utcNow);
                changed = true;
                cleared = true;
            }
        }
        if (changed) Changed?.Invoke();
        _ = reason;
        return cleared;
    }

    /// <summary>Expiration périodique appelée par la boucle de la tablette. Retourne vrai si la pensée a expiré.</summary>
    public bool SweepExpired(DateTime utcNow)
    {
        bool changed;
        lock (_lock)
        {
            EnsureLoadedLocked();
            changed = ExpireIfNeededLocked(utcNow);
        }
        if (changed) Changed?.Invoke();
        return changed;
    }

    private bool ExpireIfNeededLocked(DateTime utcNow)
    {
        if (_pending is null || _pending.ExpiresUtc > utcNow) return false;
        string type = _pending.Type;
        _pending = null;
        SaveLocked();
        _journal?.Record("thought." + type, "expired", utcNow);
        return true;
    }

    private void EnsureLoadedLocked()
    {
        if (_loaded) return;
        _loaded = true;
        try
        {
            if (!File.Exists(_filePath)) return;
            var data = JsonSerializer.Deserialize<MusePendingThought>(File.ReadAllText(_filePath));
            if (data is not null && !string.IsNullOrWhiteSpace(data.Text)) _pending = data;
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
            string payload = _pending is null
                ? "{}"
                : JsonSerializer.Serialize(_pending, JsonOpts);
            File.WriteAllText(tmp, payload, new UTF8Encoding(false));
            File.Move(tmp, _filePath, overwrite: true);
        }
        catch { }
    }
}
