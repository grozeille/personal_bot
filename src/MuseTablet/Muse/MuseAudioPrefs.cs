using System.Text.Json;
using System.Text.Json.Serialization;

namespace MuseTablet.Muse;

/// <summary>Choix speaker/micro et STT PC persistés dans `%LOCALAPPDATA%\MuseTablet\audio-prefs.json`.</summary>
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
}

internal sealed record MuseAudioDeviceInfo(int DeviceNumber, string Name, bool IsActive);

/// <summary>
/// Sélection speaker/micro avec préférence utilisateur persistée et repli automatique :
/// si le périphérique choisi (ex. enceinte Bluetooth débranchée) est absent,
/// on retombe sur la sélection auto (<see cref="MuseAudioRecovery"/>) sans rien casser.
/// </summary>
internal static class MuseAudioSelection
{
    public const string PrefsFileName = "audio-prefs.json";
    public const string DefaultPcSttUrl = "ws://192.168.0.42:8766/stt";

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    private static readonly object _lock = new();
    private static string? _stateDirectory;
    private static string? _speakerName;
    private static string? _micName;
    private static bool _pcSttEnabled = true;
    private static string? _pcSttUrl;
    private static string? _cliSttUrlOverride;

    public static string? PreferredSpeakerName { get { lock (_lock) return _speakerName; } }
    public static string? PreferredMicName { get { lock (_lock) return _micName; } }
    public static bool PcSttEnabled { get { lock (_lock) return _pcSttEnabled; } }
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

    public static void Load(string stateDirectory, string? cliSttUrlOverride = null)
    {
        lock (_lock)
        {
            _stateDirectory = stateDirectory;
            _speakerName = null;
            _micName = null;
            _pcSttEnabled = true;
            _pcSttUrl = null;
            _cliSttUrlOverride = Normalize(cliSttUrlOverride);
            try
            {
                string path = Path.Combine(stateDirectory, PrefsFileName);
                if (!File.Exists(path)) return;
                MuseAudioPrefs? prefs = JsonSerializer.Deserialize<MuseAudioPrefs>(File.ReadAllText(path), JsonOpts);
                _speakerName = Normalize(prefs?.SpeakerName);
                _micName = Normalize(prefs?.MicName);
                _pcSttEnabled = prefs?.PcSttEnabled ?? true;
                _pcSttUrl = Normalize(prefs?.PcSttUrl);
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

    public static void SetPcSttUrl(string? url)
    {
        lock (_lock)
        {
            _pcSttUrl = Normalize(url);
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
        }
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
