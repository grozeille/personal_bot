using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MuseTablet.Muse;

internal enum SttProviderKind
{
    Local = 0,
    Meta = 1,
}

/// <summary>Choix speaker/micro, STT local, Meta Voice Transcribe et budget mensuel persistés dans `%LOCALAPPDATA%\MuseTablet\audio-prefs.json`.</summary>
internal sealed class MuseAudioPrefs
{
    [JsonPropertyName("speaker")]
    public string? SpeakerName { get; set; }

    [JsonPropertyName("mic")]
    public string? MicName { get; set; }

    [JsonPropertyName("pcSttEnabled")]
    public bool? PcSttEnabled { get; set; }

    [JsonPropertyName("pcSttUrl")]
    public string? PcSttUrl { get; set; }

    [JsonPropertyName("metaAsrEnabled")]
    public bool? MetaAsrEnabled { get; set; }

    [JsonPropertyName("metaAsrApiKey")]
    public string? MetaAsrApiKey { get; set; }

    [JsonPropertyName("metaAsrMonthlyBudgetUsd")]
    public double? MetaAsrMonthlyBudgetUsd { get; set; }

    [JsonPropertyName("metaAsrUsageMonth")]
    public string? MetaAsrUsageMonth { get; set; }

    [JsonPropertyName("metaAsrUsageSeconds")]
    public double? MetaAsrUsageSeconds { get; set; }

    [JsonPropertyName("sttPrimary")]
    public string? SttPrimary { get; set; }
}

internal sealed record MuseAudioDeviceInfo(int DeviceNumber, string Name, bool IsActive);

/// <summary>
/// Sélection speaker/micro et configuration STT hybride persistée :
/// - Local (`MuseSttServer` LAN) + Meta Voice Transcribe (`muse-voice-transcribe-1.0`)
/// - Choix du provider principal : si les 2 sont actifs, le second devient automatiquement le fallback du premier
/// - Fallback ultime garanti : envoi WAV direct à Muse
/// - Suivi de consommation mensuelle Meta ASR avec plafond configurable (défaut 5 $/mois à 0,003 $/min).
/// </summary>
internal static class MuseAudioSelection
{
    public const string PrefsFileName = "audio-prefs.json";
    public const string DefaultPcSttUrl = "ws://192.168.0.42:8766/stt";
    public const double DefaultMetaMonthlyBudgetUsd = 5.0;
    public const double MetaCostPerMinuteUsd = 0.003;

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    private static readonly object _lock = new();
    private static string? _stateDirectory;
    private static string? _speakerName;
    private static string? _micName;
    private static bool _pcSttEnabled = true;
    private static string? _pcSttUrl;
    private static string? _cliSttUrlOverride;
    private static bool _metaAsrEnabled;
    private static string? _metaAsrApiKey;
    private static double _metaAsrMonthlyBudgetUsd = DefaultMetaMonthlyBudgetUsd;
    private static string _metaAsrUsageMonth = "";
    private static double _metaAsrUsageSeconds;
    private static SttProviderKind _sttPrimary = SttProviderKind.Local;

    public static string? PreferredSpeakerName { get { lock (_lock) return _speakerName; } }
    public static string? PreferredMicName { get { lock (_lock) return _micName; } }
    public static bool PcSttEnabled { get { lock (_lock) return _pcSttEnabled; } }
    public static bool MetaAsrEnabled { get { lock (_lock) return _metaAsrEnabled; } }
    public static string? MetaAsrApiKey { get { lock (_lock) return _metaAsrApiKey; } }
    public static bool HasMetaAsrApiKey { get { lock (_lock) return !string.IsNullOrWhiteSpace(_metaAsrApiKey); } }
    public static double MetaAsrMonthlyBudgetUsd { get { lock (_lock) return _metaAsrMonthlyBudgetUsd; } }
    public static SttProviderKind SttPrimary { get { lock (_lock) return _sttPrimary; } }

    public static bool AnyExternalSttEnabled
    {
        get
        {
            lock (_lock)
            {
                return _pcSttEnabled || (_metaAsrEnabled && !string.IsNullOrWhiteSpace(_metaAsrApiKey) && IsMetaBudgetAvailableLocked(DateTime.Now));
            }
        }
    }

    public static double MetaAsrCurrentMonthSeconds
    {
        get
        {
            lock (_lock)
            {
                EnsureUsageMonthLocked(DateTime.Now);
                return _metaAsrUsageSeconds;
            }
        }
    }

    public static double MetaAsrCurrentMonthUsd => (MetaAsrCurrentMonthSeconds / 60.0) * MetaCostPerMinuteUsd;

    public static bool IsMetaAsrBudgetAvailable
    {
        get
        {
            lock (_lock) return IsMetaBudgetAvailableLocked(DateTime.Now);
        }
    }

    public static string PcSttUrl
    {
        get
        {
            lock (_lock)
            {
                return _cliSttUrlOverride ?? _pcSttUrl ?? DefaultPcSttUrl;
            }
        }
    }

    public static string PcSttHostLabel
    {
        get
        {
            string url = PcSttUrl;
            return Uri.TryCreate(url, UriKind.Absolute, out Uri? u) ? $"{u.Host}:{u.Port}" : url;
        }
    }

    public static string PcSttHealthUrl
    {
        get
        {
            string url = PcSttUrl;
            if (Uri.TryCreate(url, UriKind.Absolute, out Uri? u))
            {
                string scheme = string.Equals(u.Scheme, "wss", StringComparison.OrdinalIgnoreCase) ? "https" : "http";
                int port = u.Port > 0 ? u.Port : 8766;
                return $"{scheme}://{u.Host}:{port}/health";
            }
            return "http://192.168.0.42:8766/health";
        }
    }

    /// <summary>
    /// Normalise une saisie utilisateur (ex. "192.168.0.42", "192.168.0.42:8766", "http://192.168.0.42:8766", "ws://...")
    /// en URL WebSocket `/stt` valide. Retourne null si la saisie est invalide.
    /// </summary>
    public static string? NormalizePcSttUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string s = raw.Trim();
        if (!s.Contains("://", StringComparison.Ordinal))
        {
            s = "ws://" + s;
        }
        else if (s.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            s = "ws://" + s[7..];
        }
        else if (s.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            s = "wss://" + s[8..];
        }

        if (!Uri.TryCreate(s, UriKind.Absolute, out Uri? uri) || string.IsNullOrWhiteSpace(uri.Host))
        {
            return null;
        }
        int port = uri.IsDefaultPort && !s.Contains($":{uri.Port}", StringComparison.Ordinal) ? 8766 : uri.Port;
        string path = string.IsNullOrWhiteSpace(uri.AbsolutePath) || uri.AbsolutePath == "/" ? "/stt" : uri.AbsolutePath;
        return $"{uri.Scheme.ToLowerInvariant()}://{uri.Host}:{port}{path}";
    }

    /// <summary>Masque une clé API (ex. "••••••••12ab") pour affichage sécurisé.</summary>
    public static string MaskApiKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return "(aucune clé)";
        string k = key.Trim();
        if (k.Length <= 6) return new string('*', k.Length);
        return new string('*', Math.Min(16, k.Length - 4)) + k[^4..];
    }

    /// <summary>
    /// Retourne l'ordre effectif des moteurs STT externes à tenter avant le fallback final Muse WAV :
    /// si les 2 sont actifs (et utilisables), le second sert automatiquement de fallback au premier.
    /// </summary>
    public static IReadOnlyList<SttProviderKind> GetOrderedSttProviders(DateTime? nowLocal = null)
    {
        DateTime now = nowLocal ?? DateTime.Now;
        lock (_lock)
        {
            EnsureUsageMonthLocked(now);
            bool localReady = _pcSttEnabled;
            bool metaReady = _metaAsrEnabled && !string.IsNullOrWhiteSpace(_metaAsrApiKey) && IsMetaBudgetAvailableLocked(now);
            var list = new List<SttProviderKind>(2);
            if (_sttPrimary == SttProviderKind.Meta)
            {
                if (metaReady) list.Add(SttProviderKind.Meta);
                if (localReady) list.Add(SttProviderKind.Local);
            }
            else
            {
                if (localReady) list.Add(SttProviderKind.Local);
                if (metaReady) list.Add(SttProviderKind.Meta);
            }
            return list;
        }
    }

    public static string DescribeFallbackChain()
    {
        IReadOnlyList<SttProviderKind> chain = GetOrderedSttProviders();
        var parts = new List<string>(3);
        foreach (SttProviderKind p in chain)
        {
            parts.Add(p == SttProviderKind.Local ? "PC Local" : "Meta Voice");
        }
        parts.Add("Muse WAV");
        return string.Join(" → ", parts);
    }

    public static void Load(string stateDirectory, string? cliSttUrlOverride = null)
    {
        lock (_lock)
        {
            _stateDirectory = stateDirectory;
            _speakerName = null;
            _micName = null;
            _pcSttEnabled = true;
            _pcSttUrl = null;
            _cliSttUrlOverride = NormalizePcSttUrl(cliSttUrlOverride) ?? Normalize(cliSttUrlOverride);
            _metaAsrEnabled = false;
            _metaAsrApiKey = null;
            _metaAsrMonthlyBudgetUsd = DefaultMetaMonthlyBudgetUsd;
            _metaAsrUsageMonth = DateTime.Now.ToString("yyyy-MM", CultureInfo.InvariantCulture);
            _metaAsrUsageSeconds = 0.0;
            _sttPrimary = SttProviderKind.Local;

            try
            {
                string path = Path.Combine(stateDirectory, PrefsFileName);
                if (!File.Exists(path)) return;
                MuseAudioPrefs? prefs = JsonSerializer.Deserialize<MuseAudioPrefs>(File.ReadAllText(path), JsonOpts);
                if (prefs is null) return;
                _speakerName = Normalize(prefs.SpeakerName);
                _micName = Normalize(prefs.MicName);
                _pcSttEnabled = prefs.PcSttEnabled ?? true;
                _pcSttUrl = NormalizePcSttUrl(prefs.PcSttUrl) ?? Normalize(prefs.PcSttUrl);
                _metaAsrEnabled = prefs.MetaAsrEnabled ?? false;
                _metaAsrApiKey = Normalize(prefs.MetaAsrApiKey);
                _metaAsrMonthlyBudgetUsd = prefs.MetaAsrMonthlyBudgetUsd is > 0 and <= 500
                    ? prefs.MetaAsrMonthlyBudgetUsd.Value
                    : DefaultMetaMonthlyBudgetUsd;
                _metaAsrUsageMonth = Normalize(prefs.MetaAsrUsageMonth) ?? _metaAsrUsageMonth;
                _metaAsrUsageSeconds = prefs.MetaAsrUsageSeconds is >= 0 ? prefs.MetaAsrUsageSeconds.Value : 0.0;
                _sttPrimary = string.Equals(prefs.SttPrimary, "meta", StringComparison.OrdinalIgnoreCase)
                    ? SttProviderKind.Meta
                    : SttProviderKind.Local;
                EnsureUsageMonthLocked(DateTime.Now);
            }
            catch
            {
            }
        }
    }

    public static void SetPcSttEnabled(bool enabled)
    {
        lock (_lock)
        {
            _pcSttEnabled = enabled;
            SaveLocked();
        }
    }

    public static bool SetPcSttUrl(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            lock (_lock)
            {
                _pcSttUrl = null;
                _cliSttUrlOverride = null;
                SaveLocked();
            }
            return true;
        }
        string? normalized = NormalizePcSttUrl(rawUrl);
        if (normalized is null) return false;
        lock (_lock)
        {
            _pcSttUrl = normalized;
            _cliSttUrlOverride = null;
            SaveLocked();
        }
        return true;
    }

    public static void SetMetaAsrEnabled(bool enabled)
    {
        lock (_lock)
        {
            _metaAsrEnabled = enabled;
            SaveLocked();
        }
    }

    public static void SetMetaAsrApiKey(string? apiKey, bool autoEnableIfPresent = false)
    {
        lock (_lock)
        {
            _metaAsrApiKey = Normalize(apiKey);
            if (autoEnableIfPresent && !string.IsNullOrWhiteSpace(_metaAsrApiKey))
            {
                _metaAsrEnabled = true;
            }
            SaveLocked();
        }
    }

    public static void SetMetaAsrMonthlyBudgetUsd(double budgetUsd)
    {
        lock (_lock)
        {
            _metaAsrMonthlyBudgetUsd = Math.Clamp(Math.Round(budgetUsd, 2), 1.0, 100.0);
            SaveLocked();
        }
    }

    public static void SetSttPrimary(SttProviderKind primary)
    {
        lock (_lock)
        {
            _sttPrimary = primary;
            SaveLocked();
        }
    }

    public static void RecordMetaAsrUsage(double audioSeconds, DateTime? nowLocal = null)
    {
        if (audioSeconds <= 0 || !double.IsFinite(audioSeconds)) return;
        DateTime now = nowLocal ?? DateTime.Now;
        lock (_lock)
        {
            EnsureUsageMonthLocked(now);
            _metaAsrUsageSeconds += Math.Min(audioSeconds, 120.0);
            SaveLocked();
        }
    }

    public static void SetSpeaker(string? name)
    {
        lock (_lock)
        {
            _speakerName = Normalize(name);
            SaveLocked();
        }
    }

    public static void SetMic(string? name)
    {
        lock (_lock)
        {
            _micName = Normalize(name);
            SaveLocked();
        }
    }

    internal static void ResetForTests()
    {
        lock (_lock)
        {
            _stateDirectory = null;
            _speakerName = null;
            _micName = null;
            _pcSttEnabled = true;
            _pcSttUrl = null;
            _cliSttUrlOverride = null;
            _metaAsrEnabled = false;
            _metaAsrApiKey = null;
            _metaAsrMonthlyBudgetUsd = DefaultMetaMonthlyBudgetUsd;
            _metaAsrUsageMonth = DateTime.Now.ToString("yyyy-MM", CultureInfo.InvariantCulture);
            _metaAsrUsageSeconds = 0.0;
            _sttPrimary = SttProviderKind.Local;
        }
    }

    private static void EnsureUsageMonthLocked(DateTime nowLocal)
    {
        string month = nowLocal.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        if (!string.Equals(_metaAsrUsageMonth, month, StringComparison.Ordinal))
        {
            _metaAsrUsageMonth = month;
            _metaAsrUsageSeconds = 0.0;
        }
    }

    private static bool IsMetaBudgetAvailableLocked(DateTime nowLocal)
    {
        EnsureUsageMonthLocked(nowLocal);
        double spent = (_metaAsrUsageSeconds / 60.0) * MetaCostPerMinuteUsd;
        return spent < _metaAsrMonthlyBudgetUsd;
    }

    private static void SaveLocked()
    {
        if (string.IsNullOrWhiteSpace(_stateDirectory)) return;
        try
        {
            Directory.CreateDirectory(_stateDirectory);
            string tmp = Path.Combine(_stateDirectory, PrefsFileName + ".tmp");
            File.WriteAllText(tmp, JsonSerializer.Serialize(new MuseAudioPrefs
            {
                SpeakerName = _speakerName,
                MicName = _micName,
                PcSttEnabled = _pcSttEnabled,
                PcSttUrl = _pcSttUrl,
                MetaAsrEnabled = _metaAsrEnabled,
                MetaAsrApiKey = _metaAsrApiKey,
                MetaAsrMonthlyBudgetUsd = _metaAsrMonthlyBudgetUsd,
                MetaAsrUsageMonth = _metaAsrUsageMonth,
                MetaAsrUsageSeconds = Math.Round(_metaAsrUsageSeconds, 2),
                SttPrimary = _sttPrimary == SttProviderKind.Meta ? "meta" : "local",
            }, JsonOpts));
            File.Move(tmp, Path.Combine(_stateDirectory, PrefsFileName), overwrite: true);
        }
        catch
        {
        }
    }

    private static string? Normalize(string? name) =>
        string.IsNullOrWhiteSpace(name) ? null : name.Trim();

    public static List<MuseAudioDeviceInfo> ListSpeakers(Action<string>? log = null)
    {
        List<string> names = MuseAudioRecovery.EnumerateSpeakerNames(log);
        int active = ResolveSpeakerDeviceNumber(log, names);
        return names.Select((n, i) => new MuseAudioDeviceInfo(i, n, i == active)).ToList();
    }

    public static List<MuseAudioDeviceInfo> ListMics(Action<string>? log = null)
    {
        List<string> names = MuseAudioRecovery.EnumerateMicNames(log);
        int active = ResolveMicDeviceNumber(log, names);
        return names.Select((n, i) => new MuseAudioDeviceInfo(i, n, i == active)).ToList();
    }

    /// <summary>True quand la préférence existe mais que le périphérique est absent (repli auto actif).</summary>
    public static bool IsSpeakerFallbackActive()
    {
        string? pref;
        lock (_lock) pref = _speakerName;
        return pref is not null && FindDeviceIndex(MuseAudioRecovery.EnumerateSpeakerNames(), pref) < 0;
    }

    public static bool IsMicFallbackActive()
    {
        string? pref;
        lock (_lock) pref = _micName;
        return pref is not null && FindDeviceIndex(MuseAudioRecovery.EnumerateMicNames(), pref) < 0;
    }

    public static int ResolveSpeakerDeviceNumber(Action<string>? log = null) =>
        ResolveSpeakerDeviceNumber(log, names: null);

    public static int ResolveMicDeviceNumber(Action<string>? log = null) =>
        ResolveMicDeviceNumber(log, names: null);

    internal static int ResolveSpeakerDeviceNumber(Action<string>? log, IReadOnlyList<string>? names)
    {
        string? pref;
        lock (_lock) pref = _speakerName;
        List<string> all = names is List<string> l ? l : (names?.ToList() ?? MuseAudioRecovery.EnumerateSpeakerNames(log));
        int match = FindDeviceIndex(all, pref);
        if (match >= 0)
        {
            log?.Invoke($"AudioDevice: using preferred speaker [{match}] '{all[match]}'");
            return match;
        }
        if (pref is not null)
        {
            log?.Invoke($"AudioDevice: preferred speaker '{pref}' missing -> auto fallback");
        }
        return MuseAudioRecovery.SelectPreferredSpeakerDeviceNumber(log, all);
    }

    internal static int ResolveMicDeviceNumber(Action<string>? log, IReadOnlyList<string>? names)
    {
        string? pref;
        lock (_lock) pref = _micName;
        List<string> all = names is List<string> l ? l : (names?.ToList() ?? MuseAudioRecovery.EnumerateMicNames(log));
        int match = FindDeviceIndex(all, pref);
        if (match >= 0)
        {
            log?.Invoke($"AudioDevice: using preferred mic [{match}] '{all[match]}'");
            return match;
        }
        if (pref is not null)
        {
            log?.Invoke($"AudioDevice: preferred mic '{pref}' missing -> auto fallback");
        }
        return MuseAudioRecovery.SelectPreferredMicDeviceNumber(log, all);
    }

    /// <summary>
    /// Apparie une préférence à une liste de noms : exact (insensible à la casse) puis
    /// inclusion (le nom énuméré contient la préférence, ex. suffixe « (2- ...) » ajouté par Windows).
    /// </summary>
    internal static int FindDeviceIndex(IReadOnlyList<string> names, string? preferred)
    {
        if (string.IsNullOrWhiteSpace(preferred)) return -1;
        string want = preferred.Trim();
        for (int i = 0; i < names.Count; i++)
        {
            if (string.Equals(names[i]?.Trim(), want, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }
        for (int i = 0; i < names.Count; i++)
        {
            if ((names[i] ?? "").Contains(want, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }
        return -1;
    }
}
