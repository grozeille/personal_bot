using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MuseTablet.Muse;

/// <summary>Une entrée du journal d'interactions (spec §6) : types et dates seulement, jamais de contenu.</summary>
internal sealed class MuseJournalEntry
{
    [JsonPropertyName("type")] public string Type { get; set; } = "";
    [JsonPropertyName("at")] public DateTime AtUtc { get; set; }
    [JsonPropertyName("outcome")] public string Outcome { get; set; } = "";
    [JsonPropertyName("cooldown_until")] public DateTime? CooldownUntilUtc { get; set; }
    [JsonPropertyName("count")] public int Count { get; set; } = 1;

    public MuseJournalEntry Clone() => new()
    {
        Type = Type,
        AtUtc = AtUtc,
        Outcome = Outcome,
        CooldownUntilUtc = CooldownUntilUtc,
        Count = Count,
    };
}

internal sealed class MuseJournalFile
{
    [JsonPropertyName("entries")] public List<MuseJournalEntry> Entries { get; set; } = new();
}

/// <summary>
/// Journal d'interactions persisté (`interaction-journal.json`, JSON simple et lisible) :
/// anti-répétition par cooldowns par type, variété des pensées, réglage de fréquence.
/// Rétention glissante ~30 jours. Temps injecté par paramètre (tests déterministes).
/// Outcomes : shown | said | ignored | expired | gesture | look.
/// Les réflexes de geste y sont comptés en agrégat quotidien (un compteur par type/jour),
/// pas une entrée par geste.
/// </summary>
internal sealed class MuseInteractionJournal
{
    public const string FileName = "interaction-journal.json";
    public static readonly TimeSpan Retention = TimeSpan.FromDays(30);

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    private readonly object _lock = new();
    private readonly string _filePath;
    private readonly List<MuseJournalEntry> _entries = new();
    private bool _loaded;

    public MuseInteractionJournal(string? stateDirectory = null)
    {
        string dir = string.IsNullOrWhiteSpace(stateDirectory)
            ? MuseCredentialStore.DefaultStateDirectory
            : stateDirectory.Trim();
        _filePath = Path.Combine(dir, FileName);
    }

    public string FilePath => _filePath;

    public void Record(string type, string outcome, DateTime utcNow, DateTime? cooldownUntilUtc = null)
    {
        string t = (type ?? "").Trim();
        string o = (outcome ?? "").Trim();
        if (t.Length == 0 || o.Length == 0) return;
        lock (_lock)
        {
            EnsureLoadedLocked();
            PruneLocked(utcNow);
            _entries.Add(new MuseJournalEntry
            {
                Type = t,
                AtUtc = utcNow,
                Outcome = o,
                CooldownUntilUtc = cooldownUntilUtc,
                Count = 1,
            });
            SaveLocked();
        }
    }

    /// <summary>Agrégat quotidien des réflexes de geste : incrémente le compteur du jour au lieu d'empiler.</summary>
    public void RecordGestureAggregate(string type, DateTime utcNow)
    {
        string t = (type ?? "").Trim();
        if (t.Length == 0) return;
        lock (_lock)
        {
            EnsureLoadedLocked();
            PruneLocked(utcNow);
            var existing = _entries.LastOrDefault(e =>
                string.Equals(e.Type, t, StringComparison.Ordinal)
                && string.Equals(e.Outcome, "gesture", StringComparison.Ordinal)
                && e.AtUtc.Date == utcNow.Date);
            if (existing is not null)
            {
                existing.Count++;
                existing.AtUtc = utcNow;
            }
            else
            {
                _entries.Add(new MuseJournalEntry { Type = t, AtUtc = utcNow, Outcome = "gesture", Count = 1 });
            }
            SaveLocked();
        }
    }

    /// <summary>Vrai si une entrée du type porte un cooldown encore actif à <paramref name="utcNow"/>.</summary>
    public bool IsCoolingDown(string type, DateTime utcNow)
    {
        lock (_lock)
        {
            EnsureLoadedLocked();
            return _entries.Any(e =>
                string.Equals(e.Type, type, StringComparison.Ordinal)
                && e.CooldownUntilUtc is { } cu && cu > utcNow);
        }
    }

    public DateTime? CooldownUntil(string type)
    {
        lock (_lock)
        {
            EnsureLoadedLocked();
            DateTime? best = null;
            foreach (var e in _entries)
            {
                if (string.Equals(e.Type, type, StringComparison.Ordinal) && e.CooldownUntilUtc is { } cu
                    && (best is null || cu > best.Value))
                {
                    best = cu;
                }
            }
            return best;
        }
    }

    /// <summary>
    /// Variété des pensées : vrai si la pensée journalisée la plus récente a le même type
    /// et date de moins de <paramref name="window"/> (défaut 24 h).
    /// </summary>
    public bool WouldRepeatThoughtType(string thoughtType, DateTime utcNow, TimeSpan? window = null)
    {
        TimeSpan w = window ?? TimeSpan.FromHours(24);
        lock (_lock)
        {
            EnsureLoadedLocked();
            var last = _entries
                .Where(e => e.Type.StartsWith("thought.", StringComparison.Ordinal)
                    && e.Outcome is "shown" or "said" or "ignored" or "expired")
                .OrderByDescending(e => e.AtUtc)
                .FirstOrDefault();
            return last is not null
                && string.Equals(last.Type, "thought." + thoughtType, StringComparison.Ordinal)
                && utcNow - last.AtUtc < w;
        }
    }

    /// <summary>Type de la pensée journalisée la plus récente (ou null).</summary>
    public string? LastThoughtType(DateTime utcNow)
    {
        lock (_lock)
        {
            EnsureLoadedLocked();
            var last = _entries
                .Where(e => e.Type.StartsWith("thought.", StringComparison.Ordinal)
                    && e.Outcome is "shown" or "said" or "ignored" or "expired")
                .OrderByDescending(e => e.AtUtc)
                .FirstOrDefault();
            return last?.Type["thought.".Length..];
        }
    }

    public IReadOnlyList<MuseJournalEntry> Recent(int days, DateTime utcNow, int max = 30)
    {
        lock (_lock)
        {
            EnsureLoadedLocked();
            DateTime from = utcNow.AddDays(-Math.Clamp(days, 1, 30));
            return _entries.Where(e => e.AtUtc >= from)
                .OrderByDescending(e => e.AtUtc)
                .Take(max)
                .Select(e => e.Clone())
                .ToList();
        }
    }

    /// <summary>Résumé agrégé sur les N derniers jours : compteurs par type+outcome (lecture agent via `thought.journal`).</summary>
    public Dictionary<string, object?> Summary(int days, DateTime utcNow)
    {
        lock (_lock)
        {
            EnsureLoadedLocked();
            DateTime from = utcNow.AddDays(-Math.Clamp(days, 1, 30));
            var counts = _entries
                .Where(e => e.AtUtc >= from)
                .GroupBy(e => e.Type + "|" + e.Outcome)
                .ToDictionary(g => g.Key, g => g.Sum(e => Math.Max(1, e.Count)), StringComparer.Ordinal);
            var cooldowns = _entries
                .Where(e => e.CooldownUntilUtc is { } cu && cu > utcNow)
                .GroupBy(e => e.Type, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Max(e => e.CooldownUntilUtc!.Value), StringComparer.Ordinal);
            return new Dictionary<string, object?>
            {
                ["days"] = Math.Clamp(days, 1, 30),
                ["counts"] = counts,
                ["active_cooldowns"] = cooldowns,
                ["entries"] = _entries.Count(e => e.AtUtc >= from),
            };
        }
    }

    /// <summary>Purge les entrées de plus de ~30 jours. Retourne le nombre supprimé.</summary>
    public int Prune(DateTime utcNow)
    {
        lock (_lock)
        {
            EnsureLoadedLocked();
            int n = PruneLocked(utcNow);
            if (n > 0) SaveLocked();
            return n;
        }
    }

    private int PruneLocked(DateTime utcNow)
    {
        DateTime cutoff = utcNow - Retention;
        return _entries.RemoveAll(e => e.AtUtc < cutoff);
    }

    private void EnsureLoadedLocked()
    {
        if (_loaded) return;
        _loaded = true;
        try
        {
            if (!File.Exists(_filePath)) return;
            var data = JsonSerializer.Deserialize<MuseJournalFile>(File.ReadAllText(_filePath));
            if (data?.Entries is not null) _entries.AddRange(data.Entries);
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
            File.WriteAllText(tmp, JsonSerializer.Serialize(new MuseJournalFile { Entries = _entries }, JsonOpts), new UTF8Encoding(false));
            File.Move(tmp, _filePath, overwrite: true);
        }
        catch { }
    }
}
