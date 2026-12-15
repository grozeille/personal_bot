using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MuseTablet.Muse;

internal sealed class MuseRoutine
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("label")]
    public string Label { get; set; } = "";

    [JsonPropertyName("time")]
    public string Time { get; set; } = "08:30";

    [JsonPropertyName("days")]
    public List<string> Days { get; set; } = new();

    [JsonPropertyName("window_minutes")]
    public int WindowMinutes { get; set; } = 20;

    /// <summary>
    /// Heure locale d'expiration au format HH:mm (ex. "09:00" pour le briefing matinal).
    /// Passé cette heure, la routine n'est plus déclenchée et un message en attente expire.
    /// </summary>
    [JsonPropertyName("expires_at")]
    public string? ExpiresAt { get; set; }

    /// <summary>
    /// Durée de validité en minutes si <see cref="ExpiresAt"/> n'est pas défini (défaut 120 min).
    /// </summary>
    [JsonPropertyName("expires_after_minutes")]
    public int? ExpiresAfterMinutes { get; set; }

    [JsonPropertyName("require_light")]
    public bool RequireLight { get; set; } = true;

    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    [JsonPropertyName("prompt")]
    public string Prompt { get; set; } = "";

    [JsonPropertyName("last_fired_date")]
    public string? LastFiredDate { get; set; }

    public MuseRoutine Clone() => new()
    {
        Id = Id,
        Label = Label,
        Time = Time,
        Days = new List<string>(Days),
        WindowMinutes = WindowMinutes,
        ExpiresAt = ExpiresAt,
        ExpiresAfterMinutes = ExpiresAfterMinutes,
        RequireLight = RequireLight,
        Enabled = Enabled,
        Prompt = Prompt,
        LastFiredDate = LastFiredDate,
    };
}

internal sealed class MusePendingRoutine
{
    [JsonPropertyName("routine_id")]
    public string RoutineId { get; set; } = "";

    [JsonPropertyName("label")]
    public string Label { get; set; } = "";

    [JsonPropertyName("prompt")]
    public string Prompt { get; set; } = "";

    [JsonPropertyName("queued_at")]
    public DateTime QueuedAtLocal { get; set; }

    [JsonPropertyName("expires_at")]
    public DateTime ExpiresAtLocal { get; set; }

    public MusePendingRoutine Clone() => new()
    {
        RoutineId = RoutineId,
        Label = Label,
        Prompt = Prompt,
        QueuedAtLocal = QueuedAtLocal,
        ExpiresAtLocal = ExpiresAtLocal,
    };

    public MuseRoutine ToRoutine() => new()
    {
        Id = RoutineId,
        Label = Label,
        Prompt = Prompt,
    };
}

internal sealed class MuseRoutineFile
{
    [JsonPropertyName("routines")]
    public List<MuseRoutine> Routines { get; set; } = new();

    [JsonPropertyName("seeded_defaults")]
    public List<string> SeededDefaults { get; set; } = new();

    [JsonPropertyName("pending")]
    public MusePendingRoutine? Pending { get; set; }
}

/// <summary>
/// Persistance locale atomique (`%LOCALAPPDATA%\MuseTablet\routines.json`), évaluation
/// horaire, expiration et file d'attente ("j'ai quelque chose à dire") des routines proactives.
/// Zéro couplage TabletApp.
/// </summary>
internal sealed class MuseRoutineStore
{
    public const string FileName = "routines.json";
    public const string MorningBriefingId = "briefing-matin";
    public const string AnimeVfRoutineId = "dessins-animes-vf";
    public const int DefaultExpiresAfterMinutes = 120;

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    private static readonly string[] Weekdays = { "mon", "tue", "wed", "thu", "fri" };
    private static readonly string[] Weekend = { "sat", "sun" };
    private static readonly string[] Daily = { "mon", "tue", "wed", "thu", "fri", "sat", "sun" };
    private static readonly string[] AnimeDays = { "wed", "sat", "sun" };

    private readonly object _lock = new();
    private readonly string _filePath;
    private List<MuseRoutine> _routines = new();
    private List<string> _seededDefaults = new();
    private MusePendingRoutine? _pending;
    private bool _loaded;

    public string FilePath => _filePath;

    public MuseRoutineStore(string stateDirectory)
    {
        string dir = string.IsNullOrWhiteSpace(stateDirectory)
            ? MuseCredentialStore.DefaultStateDirectory
            : stateDirectory.Trim();
        _filePath = Path.Combine(dir, FileName);
    }

    public IReadOnlyList<MuseRoutine> List()
    {
        lock (_lock)
        {
            EnsureLoadedLocked();
            return _routines.Select(r => r.Clone()).ToList();
        }
    }

    public MuseRoutine Upsert(
        string id,
        string time,
        IReadOnlyList<string> days,
        string prompt,
        string? label = null,
        bool? enabled = null,
        bool? requireLight = null,
        int? windowMinutes = null,
        string? expiresAt = null,
        int? expiresAfterMinutes = null)
    {
        string cleanId = SanitizeId(id);
        if (string.IsNullOrEmpty(cleanId)) throw new ArgumentException("Identifiant de routine invalide.", nameof(id));
        if (!TryNormalizeTime(time, out string normTime, out _))
        {
            throw new ArgumentException($"Heure invalide '{time}' (format attendu HH:mm, ex. 08:30).", nameof(time));
        }
        if (string.IsNullOrWhiteSpace(prompt))
        {
            throw new ArgumentException("Le prompt de la routine ne peut pas être vide.", nameof(prompt));
        }

        string? normExpiresAt = null;
        if (expiresAt is not null)
        {
            if (string.IsNullOrWhiteSpace(expiresAt))
            {
                normExpiresAt = "";
            }
            else if (!TryNormalizeTime(expiresAt, out normExpiresAt, out _))
            {
                throw new ArgumentException($"Heure d'expiration invalide '{expiresAt}' (format attendu HH:mm, ex. 09:00).", nameof(expiresAt));
            }
        }

        List<string> normDays = NormalizeDays(days);
        lock (_lock)
        {
            EnsureLoadedLocked();
            MuseRoutine? existing = _routines.FirstOrDefault(r => string.Equals(r.Id, cleanId, StringComparison.OrdinalIgnoreCase));
            if (existing is null)
            {
                existing = new MuseRoutine { Id = cleanId };
                _routines.Add(existing);
            }

            existing.Label = string.IsNullOrWhiteSpace(label)
                ? (string.IsNullOrWhiteSpace(existing.Label) ? cleanId : existing.Label)
                : label.Trim();
            // Si l'heure change, on autorise la routine à sonner de nouveau aujourd'hui si la nouvelle heure est à venir
            if (!string.Equals(existing.Time, normTime, StringComparison.Ordinal))
            {
                existing.LastFiredDate = null;
            }
            existing.Time = normTime;
            existing.Days = normDays;
            existing.Prompt = prompt.Trim();
            if (enabled.HasValue) existing.Enabled = enabled.Value;
            if (requireLight.HasValue) existing.RequireLight = requireLight.Value;
            if (windowMinutes.HasValue) existing.WindowMinutes = Math.Clamp(windowMinutes.Value, 1, 180);
            if (normExpiresAt is not null) existing.ExpiresAt = normExpiresAt.Length == 0 ? null : normExpiresAt;
            if (expiresAfterMinutes.HasValue) existing.ExpiresAfterMinutes = Math.Clamp(expiresAfterMinutes.Value, 5, 1440);

            SaveLocked();
            return existing.Clone();
        }
    }

    public bool Delete(string id)
    {
        string cleanId = SanitizeId(id);
        if (string.IsNullOrEmpty(cleanId)) return false;
        lock (_lock)
        {
            EnsureLoadedLocked();
            int removed = _routines.RemoveAll(r => string.Equals(r.Id, cleanId, StringComparison.OrdinalIgnoreCase));
            if (_pending is not null && string.Equals(_pending.RoutineId, cleanId, StringComparison.OrdinalIgnoreCase))
            {
                _pending = null;
            }
            if (removed > 0)
            {
                SaveLocked();
                return true;
            }
            return false;
        }
    }

    public bool SetEnabled(string id, bool enabled)
    {
        string cleanId = SanitizeId(id);
        if (string.IsNullOrEmpty(cleanId)) return false;
        lock (_lock)
        {
            EnsureLoadedLocked();
            MuseRoutine? r = _routines.FirstOrDefault(x => string.Equals(x.Id, cleanId, StringComparison.OrdinalIgnoreCase));
            if (r is null) return false;
            r.Enabled = enabled;
            if (!enabled && _pending is not null && string.Equals(_pending.RoutineId, cleanId, StringComparison.OrdinalIgnoreCase))
            {
                _pending = null;
            }
            SaveLocked();
            return true;
        }
    }

    public bool ClearPending()
    {
        lock (_lock)
        {
            EnsureLoadedLocked();
            if (_pending is null) return false;
            _pending = null;
            SaveLocked();
            return true;
        }
    }

    /// <summary>
    /// Calcule la date/heure locale d'expiration d'une routine déclenchée à <paramref name="triggerLocal"/>.
    /// Si <see cref="MuseRoutine.ExpiresAt"/> est renseigné (ex. "09:00"), la routine expire à cette heure
    /// le jour même (ou le lendemain si l'heure d'expiration est inférieure à l'heure programmée, ex. 23:30 → 01:00).
    /// </summary>
    public static DateTime ComputeExpiration(MuseRoutine routine, DateTime triggerLocal)
    {
        if (TryNormalizeTime(routine.ExpiresAt, out _, out TimeSpan expTime))
        {
            DateTime candidate = triggerLocal.Date + expTime;
            if (TryNormalizeTime(routine.Time, out _, out TimeSpan schedTime) && expTime <= schedTime)
            {
                // Passage minuit (ex. 23:30 → 01:00)
                if (triggerLocal.TimeOfDay >= schedTime)
                {
                    candidate = candidate.AddDays(1);
                }
            }
            return candidate;
        }

        int mins = routine.ExpiresAfterMinutes.HasValue
            ? Math.Clamp(routine.ExpiresAfterMinutes.Value, 5, 1440)
            : Math.Max(DefaultExpiresAfterMinutes, Math.Clamp(routine.WindowMinutes, 1, 180));
        return triggerLocal + TimeSpan.FromMinutes(mins);
    }

    /// <summary>
    /// Retourne la première routine due à l'instant local `localNow` (dans sa fenêtre de rattrapage,
    /// non expirée, non encore déclenchée aujourd'hui, et compatible avec la luminosité ambiante).
    /// </summary>
    public MuseRoutine? FindNextDue(DateTime localNow, bool isAmbientDark)
    {
        string today = localNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        string dayCode = DayOfWeekToCode(localNow.DayOfWeek);
        TimeSpan nowTime = localNow.TimeOfDay;

        lock (_lock)
        {
            EnsureLoadedLocked();
            foreach (MuseRoutine r in _routines)
            {
                if (!r.Enabled) continue;
                if (string.Equals(r.LastFiredDate, today, StringComparison.Ordinal)) continue;
                if (r.RequireLight && isAmbientDark) continue;
                if (!TryNormalizeTime(r.Time, out _, out TimeSpan schedTime)) continue;

                bool dayMatches = r.Days.Count == 0
                    || r.Days.Contains("once", StringComparer.OrdinalIgnoreCase)
                    || r.Days.Contains(dayCode, StringComparer.OrdinalIgnoreCase);
                if (!dayMatches) continue;

                DateTime expiresAt = ComputeExpiration(r, localNow);
                if (localNow >= expiresAt) continue;

                // Si expires_at est explicitement défini (ex. 07:15 -> 08:00), la routine reste rattrapable
                // jusqu'à son heure d'expiration (ex. dès qu'un jeu/conversation en cours se termine).
                if (TryNormalizeTime(r.ExpiresAt, out _, out _))
                {
                    if (nowTime >= schedTime)
                    {
                        return r.Clone();
                    }
                    continue;
                }

                TimeSpan window = TimeSpan.FromMinutes(Math.Clamp(r.WindowMinutes, 1, 180));
                if (nowTime >= schedTime && nowTime <= schedTime + window)
                {
                    return r.Clone();
                }
            }
            return null;
        }
    }

    public void MarkFired(string id, DateTime localNow)
    {
        string today = localNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        lock (_lock)
        {
            EnsureLoadedLocked();
            MuseRoutine? r = _routines.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));
            if (r is null) return;
            r.LastFiredDate = today;
            if (r.Days.Contains("once", StringComparer.OrdinalIgnoreCase))
            {
                r.Enabled = false;
            }
            SaveLocked();
        }
    }

    /// <summary>
    /// Met en attente une routine (quand personne n'est détecté dans la pièce) jusqu'à son heure d'expiration.
    /// Retourne null si la routine est déjà expirée à <paramref name="localNow"/>.
    /// </summary>
    public MusePendingRoutine? SetPending(MuseRoutine routine, DateTime localNow)
    {
        DateTime expiresAt = ComputeExpiration(routine, localNow);
        if (localNow >= expiresAt)
        {
            return null;
        }

        lock (_lock)
        {
            EnsureLoadedLocked();
            _pending = new MusePendingRoutine
            {
                RoutineId = routine.Id,
                Label = string.IsNullOrWhiteSpace(routine.Label) ? routine.Id : routine.Label,
                Prompt = routine.Prompt,
                QueuedAtLocal = localNow,
                ExpiresAtLocal = expiresAt,
            };
            SaveLocked();
            return _pending.Clone();
        }
    }

    /// <summary>
    /// Retourne le message en attente s'il est encore valide à <paramref name="localNow"/>.
    /// S'il est expiré, le nettoie automatiquement et retourne null.
    /// </summary>
    public MusePendingRoutine? GetActivePending(DateTime localNow)
    {
        lock (_lock)
        {
            EnsureLoadedLocked();
            if (_pending is null) return null;
            if (localNow >= _pending.ExpiresAtLocal)
            {
                _pending = null;
                SaveLocked();
                return null;
            }
            return _pending.Clone();
        }
    }

    /// <summary>
    /// Consomme et supprime atomiquement le message en attente s'il est encore valide.
    /// Retourne null s'il n'y a rien en attente ou s'il vient d'expirer.
    /// </summary>
    public MusePendingRoutine? ConsumePending(DateTime localNow)
    {
        lock (_lock)
        {
            EnsureLoadedLocked();
            if (_pending is null) return null;
            MusePendingRoutine current = _pending;
            _pending = null;
            SaveLocked();
            return localNow < current.ExpiresAtLocal ? current.Clone() : null;
        }
    }

    /// <summary>
    /// Nettoie un éventuel message en attente expiré. Retourne true si un message vient d'expirer.
    /// </summary>
    public bool ClearExpiredPending(DateTime localNow)
    {
        lock (_lock)
        {
            EnsureLoadedLocked();
            if (_pending is null || localNow < _pending.ExpiresAtLocal) return false;
            _pending = null;
            SaveLocked();
            return true;
        }
    }

    private void EnsureLoadedLocked()
    {
        if (_loaded) return;
        _loaded = true;

        bool loadedFromDisk = false;
        try
        {
            if (File.Exists(_filePath))
            {
                MuseRoutineFile? file = JsonSerializer.Deserialize<MuseRoutineFile>(File.ReadAllText(_filePath, Encoding.UTF8), JsonOpts);
                if (file?.Routines is not null)
                {
                    _routines = file.Routines;
                    _seededDefaults = file.SeededDefaults ?? new List<string>();
                    _pending = file.Pending;
                    loadedFromDisk = true;
                }
            }
        }
        catch
        {
        }

        bool dirty = !loadedFromDisk;
        if (!loadedFromDisk)
        {
            _routines = new List<MuseRoutine>
            {
                CreateDefaultMorningBriefing(),
                CreateDefaultAnimeVfRoutine(),
            };
            _seededDefaults = new List<string> { MorningBriefingId, AnimeVfRoutineId };
            _pending = null;
        }
        else
        {
            // Migration douce : renseigne expires_at=09:00 sur briefing-matin s'il n'en a pas encore
            MuseRoutine? morning = _routines.FirstOrDefault(r => string.Equals(r.Id, MorningBriefingId, StringComparison.OrdinalIgnoreCase));
            if (morning is not null && string.IsNullOrWhiteSpace(morning.ExpiresAt) && !morning.ExpiresAfterMinutes.HasValue)
            {
                morning.ExpiresAt = "09:00";
                dirty = true;
            }
            if (!_seededDefaults.Contains(MorningBriefingId, StringComparer.OrdinalIgnoreCase))
            {
                _seededDefaults.Add(MorningBriefingId);
                dirty = true;
            }

            // Migration unique : ajoute la routine dessins animés VF sans la recréer si l'utilisateur l'a supprimée
            if (!_seededDefaults.Contains(AnimeVfRoutineId, StringComparer.OrdinalIgnoreCase))
            {
                if (!_routines.Any(r => string.Equals(r.Id, AnimeVfRoutineId, StringComparison.OrdinalIgnoreCase)))
                {
                    _routines.Add(CreateDefaultAnimeVfRoutine());
                }
                _seededDefaults.Add(AnimeVfRoutineId);
                dirty = true;
            }
        }

        if (dirty)
        {
            SaveLocked();
        }
    }

    private void SaveLocked()
    {
        try
        {
            string? dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            string tmp = _filePath + ".tmp";
            var payload = new MuseRoutineFile
            {
                Routines = _routines,
                SeededDefaults = _seededDefaults,
                Pending = _pending,
            };
            File.WriteAllText(tmp, JsonSerializer.Serialize(payload, JsonOpts), new UTF8Encoding(false));
            File.Move(tmp, _filePath, overwrite: true);
        }
        catch
        {
        }
    }

    public static MuseRoutine CreateDefaultMorningBriefing() => new()
    {
        Id = MorningBriefingId,
        Label = "Briefing du matin",
        Time = "07:15",
        Days = new List<string>(Weekdays),
        WindowMinutes = 45,
        ExpiresAt = "08:00",
        RequireLight = true,
        Enabled = true,
        Prompt = "Appelle device.weather pour aujourd'hui et vérifie s'il y a un événement ou mail d'école ou service de garde aujourd'hui. Fais un bonjour joyeux en 2 phrases courtes avec la météo/habillage et l'info école s'il y en a une.",
    };

    public static MuseRoutine CreateDefaultAnimeVfRoutine() => new()
    {
        Id = AnimeVfRoutineId,
        Label = "Dessins animés VF",
        Time = "17:00",
        Days = new List<string>(AnimeDays),
        WindowMinutes = 30,
        ExpiresAt = "20:00",
        RequireLight = true,
        Enabled = false,
        Prompt = "Cherche sur le web s'il y a de nouveaux dessins animés, animés ou nouveaux épisodes disponibles EN FRANÇAIS (audio VF obligatoire, JAMAIS uniquement en anglais ni en VOSTFR) sur Netflix ou Crunchyroll, adaptés pour une enfant de 7 ans (elle adore déjà Demon Slayer et The Apothecary Diaries / Les Carnets de l'apothicaire). Vérifie d'abord ta mémoire/tes notes sur ses préférences de dessins animés et exclus tout titre qu'elle a dit ne pas aimer ou déjà vu. Annonce-lui en 2 phrases joyeuses 1 ou 2 pépites en VF et demande si ça lui plaît ; dès qu'elle dit qu'elle aime ou n'aime pas un titre, note-le durablement dans ta mémoire pour les prochaines fois.",
    };

    internal static string SanitizeId(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw.Trim().ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(c) || c is '-' or '_') sb.Append(c);
            else if (char.IsWhiteSpace(c)) sb.Append('-');
        }
        string slug = sb.ToString().Trim('-');
        return slug.Length > 48 ? slug[..48] : slug;
    }

    internal static bool TryNormalizeTime(string? raw, out string normalized, out TimeSpan timeOfDay)
    {
        normalized = "";
        timeOfDay = TimeSpan.Zero;
        if (string.IsNullOrWhiteSpace(raw)) return false;

        string s = raw.Trim().ToLowerInvariant().Replace('h', ':');
        if (s.EndsWith(':')) s += "00";
        string[] parts = s.Split(':', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length is < 1 or > 2) return false;
        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int hh)) return false;
        int mm = 0;
        if (parts.Length == 2 && !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out mm)) return false;
        if (hh is < 0 or > 23 || mm is < 0 or > 59) return false;

        normalized = $"{hh:D2}:{mm:D2}";
        timeOfDay = new TimeSpan(hh, mm, 0);
        return true;
    }

    internal static List<string> NormalizeDays(IReadOnlyList<string>? rawDays)
    {
        var result = new List<string>();
        if (rawDays is null || rawDays.Count == 0)
        {
            return new List<string>(Daily);
        }

        foreach (string entry in rawDays)
        {
            if (string.IsNullOrWhiteSpace(entry)) continue;
            foreach (string token in entry.Split(',', ';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                string t = token.ToLowerInvariant();
                switch (t)
                {
                    case "weekdays" or "semaine" or "lundi-vendredi" or "mon-fri" or "1-5":
                        foreach (string d in Weekdays) if (!result.Contains(d)) result.Add(d);
                        break;
                    case "weekend" or "week-end" or "samedi-dimanche" or "sat-sun":
                        foreach (string d in Weekend) if (!result.Contains(d)) result.Add(d);
                        break;
                    case "daily" or "everyday" or "all" or "tous" or "tous les jours" or "chaque jour" or "*":
                        foreach (string d in Daily) if (!result.Contains(d)) result.Add(d);
                        break;
                    case "once" or "une fois" or "unique":
                        return new List<string> { "once" };
                    default:
                        string? code = MapSingleDay(t);
                        if (code is not null && !result.Contains(code)) result.Add(code);
                        break;
                }
            }
        }

        return result.Count > 0 ? result : new List<string>(Daily);
    }

    private static string? MapSingleDay(string token) => token switch
    {
        "mon" or "monday" or "lun" or "lundi" or "1" => "mon",
        "tue" or "tuesday" or "mar" or "mardi" or "2" => "tue",
        "wed" or "wednesday" or "mer" or "mercredi" or "3" => "wed",
        "thu" or "thursday" or "jeu" or "jeudi" or "4" => "thu",
        "fri" or "friday" or "ven" or "vendredi" or "5" => "fri",
        "sat" or "saturday" or "sam" or "samedi" or "6" => "sat",
        "sun" or "sunday" or "dim" or "dimanche" or "0" or "7" => "sun",
        _ => null,
    };

    private static string DayOfWeekToCode(DayOfWeek dow) => dow switch
    {
        DayOfWeek.Monday => "mon",
        DayOfWeek.Tuesday => "tue",
        DayOfWeek.Wednesday => "wed",
        DayOfWeek.Thursday => "thu",
        DayOfWeek.Friday => "fri",
        DayOfWeek.Saturday => "sat",
        _ => "sun",
    };
}
