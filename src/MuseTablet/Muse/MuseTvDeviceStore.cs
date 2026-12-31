using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MuseTablet.Muse;

internal sealed class MuseTvDevice
{
    public const string TypeSamsung = "samsung";
    public const string TypeGoogleTv = "google_tv";

    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("type")] public string Type { get; set; } = TypeSamsung;
    [JsonPropertyName("ip")] public string Ip { get; set; } = "";
    [JsonPropertyName("mac")] public string? Mac { get; set; }
    [JsonPropertyName("autoPowerOn")] public bool AutoPowerOn { get; set; } = true;
    [JsonPropertyName("wolPort")] public int WolPort { get; set; } = 9;
    [JsonPropertyName("wakeTimeoutSeconds")] public int WakeTimeoutSeconds { get; set; } = 15;
    [JsonPropertyName("tokenFile")] public string? TokenFile { get; set; }
    [JsonPropertyName("paired")] public bool Paired { get; set; }

    public bool IsSamsung => string.Equals(Type, TypeSamsung, StringComparison.OrdinalIgnoreCase);
    public bool IsGoogleTv => string.Equals(Type, TypeGoogleTv, StringComparison.OrdinalIgnoreCase);

    public MuseTvDevice Clone() => new()
    {
        Id = Id,
        Name = Name,
        Type = Type,
        Ip = Ip,
        Mac = Mac,
        AutoPowerOn = AutoPowerOn,
        WolPort = WolPort,
        WakeTimeoutSeconds = WakeTimeoutSeconds,
        TokenFile = TokenFile,
        Paired = Paired,
    };

    public MuseSamsungFrameConfig ToSamsungConfig() => new()
    {
        Ip = Ip,
        Mac = Mac,
        AutoPowerOn = AutoPowerOn,
        WolPort = WolPort,
        WakeTimeoutSeconds = WakeTimeoutSeconds,
    };
}

internal sealed class MuseTvDeviceFile
{
    [JsonPropertyName("defaultSamsungId")] public string? DefaultSamsungId { get; set; }
    [JsonPropertyName("tvs")] public List<MuseTvDevice> Tvs { get; set; } = new();
}

internal sealed record MuseTvDiscoveryEntry(
    string Name,
    string Type,
    string IpAddress,
    string? MacAddress,
    string? Model,
    MuseSamsungPowerState PowerState,
    string? AlreadySavedId = null);

/// <summary>
/// Registre local persistant des TV connues (`%LOCALAPPDATA%\MuseTablet\tv-devices.json`),
/// géré depuis l'onglet « TV » des Paramètres. Permet d'éviter de coder en dur
/// l'IP/MAC des TV Samsung et Google TV : détection LAN, récupération MAC via
/// ARP/`wifiMac`, pairing token par TV et migration transparente depuis l'ancien
/// `samsung-frame.json`.
/// </summary>
internal sealed class MuseTvDeviceStore
{
    public const string FileName = "tv-devices.json";
    public const string LegacySamsungFileName = "samsung-frame.json";
    public const string LegacySamsungTokenFileName = "samsung-frame-token.txt";

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    private readonly object _lock = new();
    private readonly string _stateDirectory;
    private readonly string _filePath;
    private readonly string _legacyPath;
    private readonly Func<CancellationToken, Task<IReadOnlyList<MuseTvDiscoveryEntry>>>? _discoverOverride;
    private List<MuseTvDevice> _devices = new();
    private string? _defaultSamsungId;
    private bool _loaded;

    public string StateDirectory => _stateDirectory;
    public string FilePath => _filePath;

    public MuseTvDeviceStore(
        string? stateDirectory = null,
        Func<CancellationToken, Task<IReadOnlyList<MuseTvDiscoveryEntry>>>? discoverOverride = null)
    {
        _stateDirectory = string.IsNullOrWhiteSpace(stateDirectory)
            ? MuseCredentialStore.DefaultStateDirectory
            : stateDirectory.Trim();
        _filePath = Path.Combine(_stateDirectory, FileName);
        _legacyPath = Path.Combine(_stateDirectory, LegacySamsungFileName);
        _discoverOverride = discoverOverride;
    }

    public IReadOnlyList<MuseTvDevice> List()
    {
        lock (_lock)
        {
            EnsureLoadedLocked();
            return _devices.Select(d => d.Clone()).ToList();
        }
    }

    public string? GetDefaultSamsungId()
    {
        lock (_lock)
        {
            EnsureLoadedLocked();
            return _defaultSamsungId;
        }
    }

    public MuseTvDevice? GetById(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        string clean = id.Trim();
        lock (_lock)
        {
            EnsureLoadedLocked();
            return _devices.FirstOrDefault(d => string.Equals(d.Id, clean, StringComparison.OrdinalIgnoreCase))?.Clone();
        }
    }

    public MuseTvDevice? Resolve(string? query, string? preferredType = null)
    {
        lock (_lock)
        {
            EnsureLoadedLocked();
            IEnumerable<MuseTvDevice> pool = string.IsNullOrWhiteSpace(preferredType)
                ? _devices
                : _devices.Where(d => string.Equals(d.Type, preferredType, StringComparison.OrdinalIgnoreCase));
            List<MuseTvDevice> candidates = pool.ToList();
            if (candidates.Count == 0) return null;

            if (string.IsNullOrWhiteSpace(query))
            {
                if (string.Equals(preferredType, MuseTvDevice.TypeSamsung, StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(_defaultSamsungId))
                {
                    MuseTvDevice? def = candidates.FirstOrDefault(d => string.Equals(d.Id, _defaultSamsungId, StringComparison.OrdinalIgnoreCase));
                    if (def is not null) return def.Clone();
                }
                return candidates.Count == 1
                    ? candidates[0].Clone()
                    : (string.Equals(preferredType, MuseTvDevice.TypeSamsung, StringComparison.OrdinalIgnoreCase) ? candidates[0].Clone() : null);
            }

            string qRaw = query.Trim();
            string qNorm = NormalizeLookup(qRaw);
            // 1. Correspondance exacte (id, nom, IP)
            foreach (MuseTvDevice d in candidates)
            {
                if (string.Equals(d.Id, qRaw, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(d.Ip, qRaw, StringComparison.OrdinalIgnoreCase)
                    || NormalizeLookup(d.Name) == qNorm)
                {
                    return d.Clone();
                }
            }

            // 2. Correspondance par inclusion / mots-clés
            MuseTvDevice? best = null;
            int bestScore = 0;
            string[] qTokens = qNorm.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Where(t => t is not ("la" or "le" or "du" or "de" or "sur" or "tv" or "tele" or "television" or "chromecast" or "google"))
                .ToArray();

            foreach (MuseTvDevice d in candidates)
            {
                string dNorm = NormalizeLookup(d.Name);
                int score = 0;
                if (qNorm.Length > 0 && (dNorm.Contains(qNorm, StringComparison.Ordinal) || qNorm.Contains(dNorm, StringComparison.Ordinal)))
                {
                    score += 100;
                }
                foreach (string tok in qTokens)
                {
                    if (dNorm.Contains(tok, StringComparison.Ordinal)) score += 30;
                }
                if (score > bestScore)
                {
                    bestScore = score;
                    best = d;
                }
            }

            return best?.Clone();
        }
    }

    public MuseTvDevice Upsert(MuseTvDevice incoming, bool setAsDefaultIfSamsung = false)
    {
        if (incoming is null) throw new ArgumentNullException(nameof(incoming));
        string type = NormalizeType(incoming.Type);
        string name = string.IsNullOrWhiteSpace(incoming.Name)
            ? (type == MuseTvDevice.TypeSamsung ? "TV Samsung" : "Google TV")
            : incoming.Name.Trim();
        string ip = (incoming.Ip ?? "").Trim();
        if (ip.Length > 0 && (!IPAddress.TryParse(ip, out IPAddress? parsedIp) || parsedIp.AddressFamily != AddressFamily.InterNetwork))
        {
            throw new ArgumentException($"Adresse IPv4 invalide : '{ip}'.", nameof(incoming));
        }

        string? mac = null;
        if (!string.IsNullOrWhiteSpace(incoming.Mac))
        {
            if (!MuseSamsungTvClient.TryParseMacAddress(incoming.Mac, out byte[] macBytes))
            {
                throw new ArgumentException($"Adresse MAC invalide : '{incoming.Mac}'.", nameof(incoming));
            }
            mac = FormatMac(macBytes);
        }

        string cleanId = SanitizeId(string.IsNullOrWhiteSpace(incoming.Id) ? name : incoming.Id);
        if (string.IsNullOrEmpty(cleanId)) cleanId = type == MuseTvDevice.TypeSamsung ? "samsung-tv" : "google-tv";

        lock (_lock)
        {
            EnsureLoadedLocked();
            MuseTvDevice? existing = _devices.FirstOrDefault(d => string.Equals(d.Id, cleanId, StringComparison.OrdinalIgnoreCase));
            if (existing is null && mac is not null)
            {
                existing = _devices.FirstOrDefault(d =>
                    string.Equals(d.Type, type, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(d.Mac, mac, StringComparison.OrdinalIgnoreCase));
            }
            if (existing is null && ip.Length > 0)
            {
                existing = _devices.FirstOrDefault(d =>
                    string.Equals(d.Type, type, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(d.Ip, ip, StringComparison.OrdinalIgnoreCase));
            }

            if (existing is null)
            {
                // Garantir un id unique
                string uniqueId = cleanId;
                int suffix = 2;
                while (_devices.Any(d => string.Equals(d.Id, uniqueId, StringComparison.OrdinalIgnoreCase)))
                {
                    uniqueId = $"{cleanId}-{suffix++}";
                }
                existing = new MuseTvDevice { Id = uniqueId };
                _devices.Add(existing);
            }

            existing.Name = name;
            existing.Type = type;
            existing.Ip = ip;
            if (mac is not null || incoming.Mac is not null)
            {
                existing.Mac = mac;
            }
            existing.AutoPowerOn = incoming.AutoPowerOn;
            existing.WolPort = incoming.WolPort is > 0 and <= 65535 ? incoming.WolPort : 9;
            existing.WakeTimeoutSeconds = Math.Clamp(incoming.WakeTimeoutSeconds, 2, 60);
            existing.Paired = incoming.Paired || existing.Paired;
            if (type == MuseTvDevice.TypeSamsung)
            {
                if (!string.IsNullOrWhiteSpace(incoming.TokenFile))
                {
                    existing.TokenFile = incoming.TokenFile.Trim();
                }
                else if (string.IsNullOrWhiteSpace(existing.TokenFile))
                {
                    existing.TokenFile = $"samsung-{existing.Id}-token.txt";
                }
                if (setAsDefaultIfSamsung || string.IsNullOrWhiteSpace(_defaultSamsungId))
                {
                    _defaultSamsungId = existing.Id;
                }
            }

            SaveLocked();
            return existing.Clone();
        }
    }

    public MuseTvDevice? Rename(string id, string newName)
    {
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(newName)) return null;
        lock (_lock)
        {
            EnsureLoadedLocked();
            MuseTvDevice? existing = _devices.FirstOrDefault(d => string.Equals(d.Id, id.Trim(), StringComparison.OrdinalIgnoreCase));
            if (existing is null) return null;
            existing.Name = newName.Trim();
            SaveLocked();
            return existing.Clone();
        }
    }

    public void SetPaired(string id, bool paired)
    {
        lock (_lock)
        {
            EnsureLoadedLocked();
            MuseTvDevice? existing = _devices.FirstOrDefault(d => string.Equals(d.Id, id.Trim(), StringComparison.OrdinalIgnoreCase));
            if (existing is null) return;
            existing.Paired = paired;
            SaveLocked();
        }
    }

    public bool Delete(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        lock (_lock)
        {
            EnsureLoadedLocked();
            int removed = _devices.RemoveAll(d => string.Equals(d.Id, id.Trim(), StringComparison.OrdinalIgnoreCase));
            if (removed == 0) return false;
            if (string.Equals(_defaultSamsungId, id.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                _defaultSamsungId = _devices.FirstOrDefault(d => d.IsSamsung)?.Id;
            }
            SaveLocked();
            return true;
        }
    }

    /// <summary>Résumé compact des TV enregistrées pour injection dans le contexte Muse.</summary>
    public string? BuildContextSummary()
    {
        IReadOnlyList<MuseTvDevice> list = List();
        if (list.Count == 0) return null;
        var items = list.Select(d =>
            $"{d.Name} ({(d.IsSamsung ? "samsung" : "google_tv")})");
        return "TV enregistrées : " + string.Join(", ", items);
    }

    /// <summary>
    /// Détecte les TV allumées sur le réseau local (Samsung via HTTP :8001/api/v2/
    /// + Google TV via mDNS/eureka :8008) et récupère leur MAC via ARP (ou wifiMac).
    /// </summary>
    public async Task<IReadOnlyList<MuseTvDiscoveryEntry>> DiscoverLanTvsAsync(
        MuseChromecastClient? castClient = null,
        MuseSamsungTvClient? samsungClient = null,
        CancellationToken ct = default)
    {
        IReadOnlyList<MuseTvDiscoveryEntry> raw;
        if (_discoverOverride is not null)
        {
            raw = await _discoverOverride(ct).ConfigureAwait(false);
        }
        else
        {
            raw = await DiscoverLanTvsDefaultAsync(castClient, samsungClient, ct).ConfigureAwait(false);
        }

        IReadOnlyList<MuseTvDevice> saved = List();
        return raw.Select(entry =>
        {
            MuseTvDevice? match = null;
            if (!string.IsNullOrWhiteSpace(entry.MacAddress))
            {
                match = saved.FirstOrDefault(s =>
                    string.Equals(s.Type, entry.Type, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(s.Mac, entry.MacAddress, StringComparison.OrdinalIgnoreCase));
            }
            match ??= saved.FirstOrDefault(s =>
                string.Equals(s.Type, entry.Type, StringComparison.OrdinalIgnoreCase)
                && string.Equals(s.Ip, entry.IpAddress, StringComparison.OrdinalIgnoreCase));
            return entry with { AlreadySavedId = match?.Id };
        }).OrderBy(e => e.AlreadySavedId is not null).ThenBy(e => e.Type).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static async Task<IReadOnlyList<MuseTvDiscoveryEntry>> DiscoverLanTvsDefaultAsync(
        MuseChromecastClient? castClient,
        MuseSamsungTvClient? samsungClient,
        CancellationToken ct)
    {
        var results = new List<MuseTvDiscoveryEntry>();
        var samsungIps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. Lancer la découverte Google TV / Cast en parallèle avec le scan Samsung :8001.
        Task<IReadOnlyList<MuseCastDevice>> castTask = castClient is not null
            ? castClient.DiscoverDevicesAsync(forceRefresh: true, ct)
            : Task.FromResult<IReadOnlyList<MuseCastDevice>>(Array.Empty<MuseCastDevice>());

        var candidateIps = new HashSet<string>(MuseChromecastClient.SubnetCandidates(GetLocalIpv4()), StringComparer.Ordinal);
        string arpOutput = await ReadArpTableAsync(ct).ConfigureAwait(false);
        foreach (string ip in ExtractIpsFromArpOutput(arpOutput))
        {
            candidateIps.Add(ip);
        }

        var foundSamsung = new System.Collections.Concurrent.ConcurrentBag<MuseTvDiscoveryEntry>();
        MuseSamsungTvClient samsung = samsungClient ?? new MuseSamsungTvClient();
        using (var gate = new SemaphoreSlim(32))
        {
            var tasks = candidateIps.Select(async ip =>
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    MuseSamsungDeviceInfo? info = await samsung.ProbeDeviceInfoAsync(ip, ct).ConfigureAwait(false);
                    if (info is null) return;
                    string name = !string.IsNullOrWhiteSpace(info.Name) ? info.Name! : (!string.IsNullOrWhiteSpace(info.ModelName) ? info.ModelName! : $"Samsung ({ip})");
                    string? mac = ParseMacFromArpOutput(arpOutput, ip);
                    if (mac is null && !string.IsNullOrWhiteSpace(info.WifiMac) && MuseSamsungTvClient.TryParseMacAddress(info.WifiMac, out byte[] wifiBytes))
                    {
                        mac = FormatMac(wifiBytes);
                    }
                    foundSamsung.Add(new MuseTvDiscoveryEntry(
                        Name: name,
                        Type: MuseTvDevice.TypeSamsung,
                        IpAddress: ip,
                        MacAddress: mac,
                        Model: info.ModelName,
                        PowerState: info.PowerState));
                }
                catch
                {
                }
                finally
                {
                    gate.Release();
                }
            });
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }

        // Rafraîchir ARP après le scan :8001 pour récupérer la MAC des Samsung contactées pour la 1re fois.
        string arpAfter = await ReadArpTableAsync(ct).ConfigureAwait(false);
        foreach (MuseTvDiscoveryEntry s in foundSamsung)
        {
            samsungIps.Add(s.IpAddress);
            string? mac = s.MacAddress ?? ParseMacFromArpOutput(arpAfter, s.IpAddress);
            results.Add(s with { MacAddress = mac });
        }

        // 2. Google TV / Cast (en excluant les IP déjà classées Samsung).
        IReadOnlyList<MuseCastDevice> castDevices = await castTask.ConfigureAwait(false);
        foreach (MuseCastDevice d in castDevices)
        {
            if (samsungIps.Contains(d.IpAddress)) continue;
            string? mac = ParseMacFromArpOutput(arpAfter, d.IpAddress);
            results.Add(new MuseTvDiscoveryEntry(
                Name: d.Name,
                Type: MuseTvDevice.TypeGoogleTv,
                IpAddress: d.IpAddress,
                MacAddress: mac,
                Model: d.Model,
                PowerState: MuseSamsungPowerState.On));
        }

        return results;
    }

    internal static string NormalizeType(string? raw)
    {
        string s = (raw ?? "").Trim().ToLowerInvariant();
        return s switch
        {
            "google_tv" or "googletv" or "android_tv" or "androidtv" or "chromecast" or "cast" => MuseTvDevice.TypeGoogleTv,
            _ => MuseTvDevice.TypeSamsung,
        };
    }

    internal static string FormatMac(byte[] macBytes) =>
        string.Join(":", macBytes.Select(b => b.ToString("X2", CultureInfo.InvariantCulture)));

    internal static string? ParseMacFromArpOutput(string? arpOutput, string ipAddress)
    {
        if (string.IsNullOrWhiteSpace(arpOutput) || string.IsNullOrWhiteSpace(ipAddress)) return null;
        string target = ipAddress.Trim();
        foreach (string rawLine in arpOutput.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.Length == 0) continue;
            string[] parts = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) continue;
            if (!string.Equals(parts[0], target, StringComparison.OrdinalIgnoreCase)) continue;
            if (MuseSamsungTvClient.TryParseMacAddress(parts[1], out byte[] macBytes))
            {
                return FormatMac(macBytes);
            }
        }
        return null;
    }

    internal static IReadOnlyList<string> ExtractIpsFromArpOutput(string? arpOutput)
    {
        var ips = new List<string>();
        if (string.IsNullOrWhiteSpace(arpOutput)) return ips;
        foreach (string rawLine in arpOutput.Split('\n'))
        {
            foreach (string part in rawLine.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (IPAddress.TryParse(part, out IPAddress? ip)
                    && ip.AddressFamily == AddressFamily.InterNetwork
                    && !part.EndsWith(".255", StringComparison.Ordinal)
                    && (part.StartsWith("192.168.", StringComparison.Ordinal) || part.StartsWith("10.", StringComparison.Ordinal)))
                {
                    ips.Add(part);
                    break;
                }
            }
        }
        return ips;
    }

    private static async Task<string> ReadArpTableAsync(CancellationToken ct)
    {
        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = "arp",
                Arguments = "-a",
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
            });
            if (proc is null) return "";
            string output = await proc.StandardOutput.ReadToEndAsync(ct).ConfigureAwait(false);
            proc.WaitForExit(1500);
            return output;
        }
        catch
        {
            return "";
        }
    }

    private static string? GetLocalIpv4()
    {
        try
        {
            using var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            s.Connect("192.168.0.1", 65530);
            return (s.LocalEndPoint as IPEndPoint)?.Address.ToString();
        }
        catch
        {
            try
            {
                return NetworkInterface.GetAllNetworkInterfaces()
                    .Where(ni => ni.OperationalStatus == OperationalStatus.Up && ni.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                    .SelectMany(ni => ni.GetIPProperties().UnicastAddresses)
                    .FirstOrDefault(u => u.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(u.Address))
                    ?.Address.ToString();
            }
            catch
            {
                return null;
            }
        }
    }

    internal static string SanitizeId(string raw)
    {
        string norm = NormalizeLookup(raw);
        var sb = new StringBuilder(norm.Length);
        bool prevDash = false;
        foreach (char c in norm)
        {
            if (char.IsAsciiLetterOrDigit(c))
            {
                sb.Append(c);
                prevDash = false;
            }
            else if (!prevDash && sb.Length > 0)
            {
                sb.Append('-');
                prevDash = true;
            }
        }
        return sb.ToString().Trim('-');
    }

    internal static string NormalizeLookup(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        string formD = text.Trim().Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(formD.Length);
        foreach (char c in formD)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
            {
                sb.Append(char.ToLowerInvariant(c));
            }
        }
        return sb.ToString().Normalize(NormalizationForm.FormC);
    }

    private void EnsureLoadedLocked()
    {
        if (_loaded) return;
        _loaded = true;
        try
        {
            if (File.Exists(_filePath))
            {
                MuseTvDeviceFile? file = JsonSerializer.Deserialize<MuseTvDeviceFile>(File.ReadAllText(_filePath));
                if (file is not null)
                {
                    _devices = file.Tvs ?? new List<MuseTvDevice>();
                    _defaultSamsungId = file.DefaultSamsungId;
                }
                return;
            }

            // Migration transparente depuis l'ancien samsung-frame.json (si présent).
            if (File.Exists(_legacyPath))
            {
                MuseSamsungFrameConfig? legacy = JsonSerializer.Deserialize<MuseSamsungFrameConfig>(File.ReadAllText(_legacyPath));
                if (legacy is not null && (!string.IsNullOrWhiteSpace(legacy.Ip) || !string.IsNullOrWhiteSpace(legacy.Mac)))
                {
                    string? mac = null;
                    if (!string.IsNullOrWhiteSpace(legacy.Mac) && MuseSamsungTvClient.TryParseMacAddress(legacy.Mac, out byte[] macBytes))
                    {
                        mac = FormatMac(macBytes);
                    }
                    bool hasToken = File.Exists(Path.Combine(_stateDirectory, LegacySamsungTokenFileName));
                    _devices.Add(new MuseTvDevice
                    {
                        Id = "samsung-frame",
                        Name = "Samsung Frame",
                        Type = MuseTvDevice.TypeSamsung,
                        Ip = (legacy.Ip ?? "").Trim(),
                        Mac = mac,
                        AutoPowerOn = legacy.AutoPowerOn,
                        WolPort = legacy.WolPort is > 0 and <= 65535 ? legacy.WolPort : 9,
                        WakeTimeoutSeconds = Math.Clamp(legacy.WakeTimeoutSeconds, 2, 60),
                        TokenFile = LegacySamsungTokenFileName,
                        Paired = hasToken,
                    });
                    _defaultSamsungId = "samsung-frame";
                }
            }
        }
        catch
        {
            _devices = new List<MuseTvDevice>();
            _defaultSamsungId = null;
        }
    }

    private void SaveLocked()
    {
        Directory.CreateDirectory(_stateDirectory);
        var payload = new MuseTvDeviceFile
        {
            DefaultSamsungId = _defaultSamsungId,
            Tvs = _devices,
        };
        string json = JsonSerializer.Serialize(payload, JsonOpts);
        string tmp = _filePath + ".tmp";
        File.WriteAllText(tmp, json, Encoding.UTF8);
        File.Move(tmp, _filePath, overwrite: true);
    }
}
