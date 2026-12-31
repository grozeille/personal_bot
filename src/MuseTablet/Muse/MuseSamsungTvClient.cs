using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;

namespace MuseTablet.Muse;

internal enum MuseSamsungPowerState
{
    Unknown = 0,
    On = 1,
    Standby = 2,
    Unreachable = 3,
}

internal sealed record MuseSamsungSwitchResult(
    bool Ok,
    string Message,
    string? DeviceIp = null,
    int? Input = null);

internal sealed record MuseSamsungPowerOnResult(
    bool Attempted,
    bool Ready,
    string? Method = null,
    string? Message = null,
    bool MacConfigRecommended = false);

internal sealed record MuseSamsungDeviceInfo(
    string? Name,
    string? ModelName,
    MuseSamsungPowerState PowerState,
    string? WifiMac);

/// <summary>
/// Configuration locale optionnelle de la TV Samsung Frame (fichier
/// <c>samsung-frame.json</c> dans le dossier d'état MuseTablet) pour l'allumage
/// automatique avant la bascule HDMI :
/// <list type="bullet">
/// <item><c>ip</c> : IP de repli si la TV en veille profonde ne répond plus à la découverte Cast/mDNS (défaut : vide).</item>
/// <item><c>mac</c> : adresse MAC Ethernet/Wi-Fi (<c>AA:BB:CC:DD:EE:FF</c> ou <c>AA-BB-...</c>) utilisée pour le Wake-on-LAN (défaut : vide = WoL désactivé).</item>
/// <item><c>autoPowerOn</c> : active la vérification d'alimentation et la tentative d'allumage avant la bascule HDMI (défaut : <c>true</c>).</item>
/// <item><c>wolPort</c> : port UDP du paquet magique Wake-on-LAN (défaut : <c>9</c>).</item>
/// <item><c>wakeTimeoutSeconds</c> : délai maximal d'attente après réveil, borné entre 2 et 60 s (défaut : <c>15</c>).</item>
/// </list>
/// </summary>
internal sealed class MuseSamsungFrameConfig
{
    [JsonPropertyName("ip")] public string? Ip { get; set; }
    [JsonPropertyName("mac")] public string? Mac { get; set; }
    [JsonPropertyName("autoPowerOn")] public bool AutoPowerOn { get; set; } = true;
    [JsonPropertyName("wolPort")] public int WolPort { get; set; } = 9;
    [JsonPropertyName("wakeTimeoutSeconds")] public int WakeTimeoutSeconds { get; set; } = 15;
}

/// <summary>
/// Client télécommande IP des TV Samsung (Tizen), API WebSocket
/// `samsung.remote.control` (wss://tv:8002). Premier usage = pairing :
/// la TV affiche un popup d'autorisation, l'utilisateur accepte avec sa
/// télécommande, le token reçu est stocké dans <c>samsung-frame-token.txt</c>
/// (dossier d'état MuseTablet) et réutilisé ensuite silencieusement.
/// Avant de basculer l'entrée HDMI, interroge <c>http://tv:8001/api/v2/</c>
/// (<c>PowerState</c>) : si la TV est déjà allumée (<c>on</c>), aucun paquet
/// d'allumage n'est envoyé. Si elle est en veille (<c>standby</c> / mode Art)
/// ou injoignable, tente un Wake-on-LAN (si <c>mac</c> est renseignée dans
/// <c>samsung-frame.json</c>), puis <c>KEY_POWER</c> uniquement si la TV est
/// confirmée en veille et qu'un token est déjà enregistré (jamais de bascule
/// aveugle qui risquerait d'éteindre une TV allumée, ni de popup de pairing).
/// Sur les Frame récentes, KEY_HDMI1/2… sont ignorés par ce canal : la
/// sélection d'entrée passe donc d'abord par le canal local
/// `com.samsung.tv.mobilebff` (`launch.extsource`, sans token, réponse
/// `status: ok` vérifiée), avec repli historique sur la touche KEY_HDMIn.
/// </summary>
internal sealed class MuseSamsungTvClient
{
    private const string AppName = "MuseTablet";
    private const string MobileBffChannel = "com.samsung.tv.mobilebff";
    private const string MobileBffEvent = "/sec/tv/appdata/mobilebff";
    private static readonly TimeSpan PowerProbeTimeout = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan WakePollInterval = TimeSpan.FromMilliseconds(1500);
    private static readonly HttpClient DeviceInfoHttp = new() { Timeout = Timeout.InfiniteTimeSpan };

    private readonly string _stateDirectory;
    private readonly Func<string, int, CancellationToken, Task<MuseSamsungSwitchResult>>? _switchOverride;
    private readonly Func<string, CancellationToken, Task<MuseSamsungPowerState>> _probePowerStateAsync;
    private readonly Func<byte[], string, int, CancellationToken, Task> _sendWolAsync;
    private readonly Func<string, CancellationToken, Task<bool>> _sendPowerKeyAsync;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private readonly Func<string, int, CancellationToken, Task<MuseSamsungSwitchResult>>? _mobileBffOverride;
    private readonly Func<string, int, CancellationToken, Task<MuseSamsungSwitchResult>>? _remoteSwitchOverride;

    public MuseSamsungTvClient(
        string? stateDirectory = null,
        Func<string, int, CancellationToken, Task<MuseSamsungSwitchResult>>? switchOverride = null,
        Func<string, CancellationToken, Task<MuseSamsungPowerState>>? probePowerStateOverride = null,
        Func<byte[], string, int, CancellationToken, Task>? sendWolOverride = null,
        Func<string, CancellationToken, Task<bool>>? sendPowerKeyOverride = null,
        Func<TimeSpan, CancellationToken, Task>? delayOverride = null,
        Func<string, int, CancellationToken, Task<MuseSamsungSwitchResult>>? mobileBffOverride = null,
        Func<string, int, CancellationToken, Task<MuseSamsungSwitchResult>>? remoteSwitchOverride = null)
    {
        _stateDirectory = string.IsNullOrWhiteSpace(stateDirectory)
            ? MuseCredentialStore.DefaultStateDirectory
            : stateDirectory.Trim();
        _switchOverride = switchOverride;
        _probePowerStateAsync = probePowerStateOverride ?? ProbePowerStateDefaultAsync;
        _sendWolAsync = sendWolOverride ?? SendWakeOnLanDefaultAsync;
        _sendPowerKeyAsync = sendPowerKeyOverride ?? SendPowerKeyDefaultAsync;
        _delayAsync = delayOverride ?? Task.Delay;
        _mobileBffOverride = mobileBffOverride;
        _remoteSwitchOverride = remoteSwitchOverride;
    }

    public string TokenPath => Path.Combine(_stateDirectory, "samsung-frame-token.txt");
    public string ConfigPath => Path.Combine(_stateDirectory, "samsung-frame.json");

    public string ResolveTokenPath(string? tokenFileName)
    {
        if (string.IsNullOrWhiteSpace(tokenFileName)) return TokenPath;
        string clean = Path.GetFileName(tokenFileName.Trim());
        return string.IsNullOrWhiteSpace(clean) ? TokenPath : Path.Combine(_stateDirectory, clean);
    }

    public bool HasSavedToken(string? tokenFileName = null) =>
        !string.IsNullOrWhiteSpace(LoadToken(tokenFileName));

    public async Task<(bool Ok, string Message, string? TokenFile)> PairAsync(
        string ipAddress,
        string? tokenFileName = null,
        CancellationToken ct = default)
    {
        string tokenPath = ResolveTokenPath(tokenFileName);
        string savedName = Path.GetFileName(tokenPath);
        try
        {
            using var ws = new ClientWebSocket();
            ws.Options.RemoteCertificateValidationCallback = (_, _, _, _) => true;
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(TimeSpan.FromSeconds(60));
            await ws.ConnectAsync(BuildConnectUri(ipAddress, token: null), connectCts.Token).ConfigureAwait(false);
            string? paired = await WaitForTokenAsync(ws, connectCts.Token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(paired))
            {
                return (false, "Autorisation TV refusée ou expirée. Accepte le popup « Autoriser » sur la TV.", null);
            }
            SaveToken(paired, tokenFileName);
            return (true, $"TV Samsung associée ({ipAddress}).", savedName);
        }
        catch (Exception ex) when (ex is SocketException or WebSocketException or IOException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            return (false, $"Association impossible avec {ipAddress} : {ex.Message}", null);
        }
    }

    public async Task<MuseSamsungDeviceInfo?> ProbeDeviceInfoAsync(string ipAddress, CancellationToken ct = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromMilliseconds(950));
        try
        {
            using HttpResponseMessage resp = await DeviceInfoHttp.GetAsync(BuildDeviceInfoUri(ipAddress), cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;
            string body = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            return ParseDeviceInfo(body);
        }
        catch
        {
            return null;
        }
    }

    internal static MuseSamsungDeviceInfo? ParseDeviceInfo(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            if (!TryGetPropertyIgnoreCase(doc.RootElement, "device", out JsonElement device) || device.ValueKind != JsonValueKind.Object)
            {
                return null;
            }
            string? name = TryGetPropertyIgnoreCase(doc.RootElement, "name", out JsonElement rootName) && rootName.ValueKind == JsonValueKind.String
                ? rootName.GetString()
                : (TryGetPropertyIgnoreCase(device, "name", out JsonElement devName) && devName.ValueKind == JsonValueKind.String ? devName.GetString() : null);
            string? model = TryGetPropertyIgnoreCase(device, "modelName", out JsonElement modelEl) && modelEl.ValueKind == JsonValueKind.String
                ? modelEl.GetString()
                : null;
            string? wifiMac = TryGetPropertyIgnoreCase(device, "wifiMac", out JsonElement macEl) && macEl.ValueKind == JsonValueKind.String
                ? macEl.GetString()
                : null;
            MuseSamsungPowerState power = ParsePowerStateFromDeviceInfo(json);
            return new MuseSamsungDeviceInfo(name?.Trim(), model?.Trim(), power, wifiMac?.Trim());
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public MuseSamsungFrameConfig LoadConfig()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                return JsonSerializer.Deserialize<MuseSamsungFrameConfig>(File.ReadAllText(ConfigPath)) ?? new MuseSamsungFrameConfig();
            }
        }
        catch
        {
        }
        return new MuseSamsungFrameConfig();
    }

    public Task<MuseSamsungPowerOnResult> EnsurePoweredOnAsync(string ipAddress, CancellationToken ct = default) =>
        EnsurePoweredOnAsync(ipAddress, configOverride: null, tokenFileName: null, ct);

    public async Task<MuseSamsungPowerOnResult> EnsurePoweredOnAsync(
        string ipAddress,
        MuseSamsungFrameConfig? configOverride,
        string? tokenFileName,
        CancellationToken ct = default)
    {
        MuseSamsungFrameConfig cfg = configOverride ?? LoadConfig();
        if (!cfg.AutoPowerOn)
        {
            return new MuseSamsungPowerOnResult(Attempted: false, Ready: true);
        }

        MuseSamsungPowerState state = await _probePowerStateAsync(ipAddress, ct).ConfigureAwait(false);
        DebugLog($"Etat alimentation Frame ({ipAddress}) : {state}.");

        // Déjà allumée ou état inconnu (HTTP 8001 a répondu sans PowerState) :
        // ne jamais envoyer KEY_POWER ni retarder la bascule HDMI.
        if (state is MuseSamsungPowerState.On or MuseSamsungPowerState.Unknown)
        {
            return new MuseSamsungPowerOnResult(Attempted: false, Ready: true);
        }

        bool hasValidMac = TryParseMacAddress(cfg.Mac, out byte[] macBytes);
        bool hasSavedToken = !string.IsNullOrWhiteSpace(LoadToken(tokenFileName));
        int wolPort = cfg.WolPort is > 0 and <= 65535 ? cfg.WolPort : 9;
        TimeSpan wakeTimeout = TimeSpan.FromSeconds(Math.Clamp(cfg.WakeTimeoutSeconds, 2, 60));

        if (state == MuseSamsungPowerState.Standby)
        {
            if (hasValidMac)
            {
                await _sendWolAsync(macBytes, ipAddress, wolPort, ct).ConfigureAwait(false);
                TimeSpan wolWait = TimeSpan.FromSeconds(Math.Min(wakeTimeout.TotalSeconds, 6));
                MuseSamsungPowerState afterWol = await PollUntilStateAsync(
                    ipAddress,
                    wolWait,
                    WakePollInterval,
                    s => s is MuseSamsungPowerState.On or MuseSamsungPowerState.Unknown,
                    ct).ConfigureAwait(false);
                if (afterWol is MuseSamsungPowerState.On or MuseSamsungPowerState.Unknown)
                {
                    return new MuseSamsungPowerOnResult(true, true, "wol", "TV allumée via Wake-on-LAN.");
                }
                if (afterWol == MuseSamsungPowerState.Standby && hasSavedToken)
                {
                    bool sent = await SendPowerKeyInternalAsync(ipAddress, tokenFileName, ct).ConfigureAwait(false);
                    if (sent)
                    {
                        await PollUntilStateAsync(
                            ipAddress,
                            wakeTimeout,
                            WakePollInterval,
                            s => s == MuseSamsungPowerState.On,
                            ct).ConfigureAwait(false);
                        return new MuseSamsungPowerOnResult(true, true, "wol+key_power", "TV sortie de veille via Wake-on-LAN et KEY_POWER.");
                    }
                }
                return new MuseSamsungPowerOnResult(true, true, "wol", "TV réveillée via Wake-on-LAN (veille/mode Art).");
            }

            if (hasSavedToken)
            {
                bool sent = await SendPowerKeyInternalAsync(ipAddress, tokenFileName, ct).ConfigureAwait(false);
                if (sent)
                {
                    MuseSamsungPowerState afterKey = await PollUntilStateAsync(
                        ipAddress,
                        wakeTimeout,
                        WakePollInterval,
                        s => s == MuseSamsungPowerState.On,
                        ct).ConfigureAwait(false);
                    string msg = afterKey == MuseSamsungPowerState.On
                        ? "TV allumée via KEY_POWER."
                        : "Commande d'allumage KEY_POWER envoyée.";
                    return new MuseSamsungPowerOnResult(true, true, "key_power", msg);
                }
                return new MuseSamsungPowerOnResult(true, false, "key_power", $"Impossible d'envoyer KEY_POWER à la Frame ({ipAddress}).");
            }

            return new MuseSamsungPowerOnResult(Attempted: false, Ready: false, MacConfigRecommended: true);
        }

        // Veille profonde / TV injoignable.
        if (!hasValidMac)
        {
            return new MuseSamsungPowerOnResult(Attempted: false, Ready: false, MacConfigRecommended: true);
        }

        await _sendWolAsync(macBytes, ipAddress, wolPort, ct).ConfigureAwait(false);
        MuseSamsungPowerState wokeState = await PollUntilStateAsync(
            ipAddress,
            wakeTimeout,
            WakePollInterval,
            s => s != MuseSamsungPowerState.Unreachable,
            ct).ConfigureAwait(false);

        if (wokeState is MuseSamsungPowerState.On or MuseSamsungPowerState.Unknown)
        {
            return new MuseSamsungPowerOnResult(true, true, "wol", "TV allumée via Wake-on-LAN.");
        }
        if (wokeState == MuseSamsungPowerState.Standby)
        {
            if (hasSavedToken)
            {
                bool sent = await SendPowerKeyInternalAsync(ipAddress, tokenFileName, ct).ConfigureAwait(false);
                if (sent)
                {
                    TimeSpan postKeyWait = TimeSpan.FromSeconds(Math.Min(wakeTimeout.TotalSeconds, 9));
                    await PollUntilStateAsync(
                        ipAddress,
                        postKeyWait,
                        WakePollInterval,
                        s => s == MuseSamsungPowerState.On,
                        ct).ConfigureAwait(false);
                    return new MuseSamsungPowerOnResult(true, true, "wol+key_power", "TV sortie de veille via Wake-on-LAN et KEY_POWER.");
                }
            }
            return new MuseSamsungPowerOnResult(true, true, "wol", "TV réveillée via Wake-on-LAN (veille/mode Art).");
        }

        return new MuseSamsungPowerOnResult(
            Attempted: true,
            Ready: false,
            Method: "wol",
            Message: $"Paquet Wake-on-LAN envoyé, mais la Frame ({ipAddress}) ne répond toujours pas après {(int)wakeTimeout.TotalSeconds}s.");
    }

    public Task<MuseSamsungSwitchResult> SwitchInputAsync(string ipAddress, int hdmi, CancellationToken ct = default) =>
        SwitchInputAsync(ipAddress, hdmi, configOverride: null, tokenFileName: null, ct);

    public async Task<MuseSamsungSwitchResult> SwitchInputAsync(
        string ipAddress,
        int hdmi,
        MuseSamsungFrameConfig? configOverride,
        string? tokenFileName,
        CancellationToken ct = default)
    {
        if (hdmi is < 1 or > 4)
        {
            return new MuseSamsungSwitchResult(false, $"Entrée HDMI invalide : {hdmi} (attendu 1 à 4).", ipAddress, hdmi);
        }
        if (_switchOverride is not null)
        {
            return await _switchOverride(ipAddress, hdmi, ct).ConfigureAwait(false);
        }

        MuseSamsungPowerOnResult power = await EnsurePoweredOnAsync(ipAddress, configOverride, tokenFileName, ct).ConfigureAwait(false);
        string powerPrefix = power.Attempted && !string.IsNullOrWhiteSpace(power.Message)
            ? power.Message + " "
            : "";

        // Voie locale Frame (launch.extsource) : vérifiée sur la TV du salon,
        // là où KEY_HDMIn ne produit aucun effet visible.
        try
        {
            MuseSamsungSwitchResult local = _mobileBffOverride is not null
                ? await _mobileBffOverride(ipAddress, hdmi, ct).ConfigureAwait(false)
                : await SwitchViaMobileBffAsync(ipAddress, hdmi, ct).ConfigureAwait(false);
            if (local.Ok)
            {
                return powerPrefix.Length > 0
                    ? local with { Message = powerPrefix + local.Message }
                    : local;
            }
        }
        catch (Exception ex) when (ex is SocketException or WebSocketException or IOException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            // Repli ci-dessous sur l'ancien canal télécommande.
            DebugLog($"MobileBFF echoue ({ex.GetType().Name}: {ex.Message}), repli telecommande.");
        }

        MuseSamsungSwitchResult remote = _remoteSwitchOverride is not null
            ? await _remoteSwitchOverride(ipAddress, hdmi, ct).ConfigureAwait(false)
            : await SwitchViaRemoteAsync(ipAddress, hdmi, tokenFileName, ct).ConfigureAwait(false);

        if (remote.Ok)
        {
            return powerPrefix.Length > 0
                ? remote with { Message = powerPrefix + remote.Message }
                : remote;
        }

        string macHint = power.MacConfigRecommended
            ? $" Pour allumer une Frame éteinte (Wake-on-LAN), ajoute la TV dans Paramètres → TV (ou renseigne \"mac\" dans {ConfigPath})."
            : "";
        string message = powerPrefix + remote.Message + macHint;
        return message == remote.Message ? remote : remote with { Message = message };
    }

    private async Task<MuseSamsungSwitchResult> SwitchViaRemoteAsync(string ipAddress, int hdmi, string? tokenFileName, CancellationToken ct)
    {
        string? token = LoadToken(tokenFileName);
        bool pairing = string.IsNullOrWhiteSpace(token);
        try
        {
            using var ws = new ClientWebSocket();
            ws.Options.RemoteCertificateValidationCallback = (_, _, _, _) => true; // certificat auto-signé de la TV (LAN domestique)
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(pairing ? TimeSpan.FromSeconds(60) : TimeSpan.FromSeconds(15));
            await ws.ConnectAsync(BuildConnectUri(ipAddress, token), connectCts.Token).ConfigureAwait(false);

            if (pairing)
            {
                string? paired = await WaitForTokenAsync(ws, connectCts.Token).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(paired))
                {
                    return new MuseSamsungSwitchResult(false,
                        "Autorisation TV refusée ou expirée. Réessaie en acceptant le popup « Autoriser » sur la TV avec sa télécommande.",
                        ipAddress, hdmi);
                }
                token = paired;
                SaveToken(token, tokenFileName);
            }
            else
            {
                // Lire l'événement de connexion (borné) avant d'envoyer la touche.
                try
                {
                    using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    readCts.CancelAfter(TimeSpan.FromSeconds(3));
                    await ReceiveTextAsync(ws, readCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                }
            }

            string payload = BuildRemoteKeyPayload($"KEY_HDMI{hdmi}");
            await ws.SendAsync(Encoding.UTF8.GetBytes(payload), WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
            return new MuseSamsungSwitchResult(true, $"Entrée HDMI{hdmi} sélectionnée sur la Frame ({ipAddress}).", ipAddress, hdmi);
        }
        catch (Exception ex) when (ex is SocketException or WebSocketException or IOException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            string hint = pairing
                ? "Vérifie que la TV est allumée et que « IP Remote » / la télécommande réseau est activée dans ses réglages, puis réessaie et accepte le popup sur la TV."
                : "Vérifie que la TV est allumée (API télécommande injoignable).";
            return new MuseSamsungSwitchResult(false, $"Basculement HDMI impossible sur {ipAddress} : {ex.Message}. {hint}", ipAddress, hdmi);
        }
    }

    internal static Uri BuildDeviceInfoUri(string ipAddress) =>
        new($"http://{ipAddress}:8001/api/v2/");

    internal static MuseSamsungPowerState ParsePowerStateFromDeviceInfo(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return MuseSamsungPowerState.Unknown;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return MuseSamsungPowerState.Unknown;
            if (!TryGetPropertyIgnoreCase(doc.RootElement, "device", out JsonElement device) || device.ValueKind != JsonValueKind.Object)
            {
                return MuseSamsungPowerState.Unknown;
            }
            if (!TryGetPropertyIgnoreCase(device, "PowerState", out JsonElement powerEl) || powerEl.ValueKind != JsonValueKind.String)
            {
                return MuseSamsungPowerState.Unknown;
            }
            string raw = (powerEl.GetString() ?? "").Trim().ToLowerInvariant();
            return raw switch
            {
                "on" => MuseSamsungPowerState.On,
                "standby" or "off" => MuseSamsungPowerState.Standby,
                _ => MuseSamsungPowerState.Unknown,
            };
        }
        catch (JsonException)
        {
            return MuseSamsungPowerState.Unknown;
        }
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    internal static bool TryParseMacAddress(string? raw, out byte[] macBytes)
    {
        macBytes = Array.Empty<byte>();
        if (string.IsNullOrWhiteSpace(raw)) return false;

        var hex = new StringBuilder(12);
        foreach (char c in raw)
        {
            if (c is ':' or '-' or '.' || char.IsWhiteSpace(c)) continue;
            if (!Uri.IsHexDigit(c)) return false;
            hex.Append(c);
        }
        if (hex.Length != 12) return false;

        byte[] parsed = new byte[6];
        bool allZero = true;
        bool allFf = true;
        for (int i = 0; i < 6; i++)
        {
            byte b = Convert.ToByte(hex.ToString(i * 2, 2), 16);
            parsed[i] = b;
            if (b != 0x00) allZero = false;
            if (b != 0xFF) allFf = false;
        }
        if (allZero || allFf) return false;

        macBytes = parsed;
        return true;
    }

    internal static byte[] BuildMagicPacket(byte[] macBytes)
    {
        if (macBytes.Length != 6) throw new ArgumentException("L'adresse MAC doit faire exactement 6 octets.", nameof(macBytes));
        byte[] packet = new byte[6 + (16 * 6)];
        for (int i = 0; i < 6; i++) packet[i] = 0xFF;
        for (int rep = 0; rep < 16; rep++)
        {
            Buffer.BlockCopy(macBytes, 0, packet, 6 + (rep * 6), 6);
        }
        return packet;
    }

    internal static IReadOnlyList<IPAddress> BuildWolBroadcastAddresses(string? ipAddress)
    {
        var targets = new List<IPAddress> { IPAddress.Broadcast };
        if (!string.IsNullOrWhiteSpace(ipAddress)
            && IPAddress.TryParse(ipAddress.Trim(), out IPAddress? parsed)
            && parsed.AddressFamily == AddressFamily.InterNetwork)
        {
            byte[] octets = parsed.GetAddressBytes();
            octets[3] = 255;
            var subnetBroadcast = new IPAddress(octets);
            if (!subnetBroadcast.Equals(IPAddress.Broadcast))
            {
                targets.Add(subnetBroadcast);
            }
        }
        return targets;
    }

    private async Task<MuseSamsungPowerState> PollUntilStateAsync(
        string ipAddress,
        TimeSpan timeout,
        TimeSpan interval,
        Func<MuseSamsungPowerState, bool> stopWhen,
        CancellationToken ct)
    {
        int maxAttempts = Math.Max(1, (int)Math.Ceiling(timeout.TotalMilliseconds / Math.Max(1, interval.TotalMilliseconds)));
        MuseSamsungPowerState lastState = MuseSamsungPowerState.Unreachable;
        for (int i = 0; i < maxAttempts; i++)
        {
            await _delayAsync(interval, ct).ConfigureAwait(false);
            lastState = await _probePowerStateAsync(ipAddress, ct).ConfigureAwait(false);
            if (stopWhen(lastState)) return lastState;
        }
        return lastState;
    }

    private static async Task<MuseSamsungPowerState> ProbePowerStateDefaultAsync(string ipAddress, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(PowerProbeTimeout);
        try
        {
            using HttpResponseMessage resp = await DeviceInfoHttp.GetAsync(BuildDeviceInfoUri(ipAddress), cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return MuseSamsungPowerState.Unknown;
            string body = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            return ParsePowerStateFromDeviceInfo(body);
        }
        catch (Exception ex) when (ex is HttpRequestException or SocketException or IOException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            return MuseSamsungPowerState.Unreachable;
        }
    }

    private async Task SendWakeOnLanDefaultAsync(byte[] macBytes, string ipAddress, int port, CancellationToken ct)
    {
        byte[] packet = BuildMagicPacket(macBytes);
        IReadOnlyList<IPAddress> targets = BuildWolBroadcastAddresses(ipAddress);
        using var udp = new UdpClient();
        udp.EnableBroadcast = true;
        foreach (IPAddress target in targets)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await udp.SendAsync(packet, packet.Length, new IPEndPoint(target, port)).ConfigureAwait(false);
                DebugLog($"WoL envoye vers {target}:{port} ({BitConverter.ToString(macBytes)}).");
            }
            catch (Exception ex) when (ex is SocketException or IOException)
            {
                DebugLog($"WoL echoue vers {target}:{port} ({ex.GetType().Name}: {ex.Message}).");
            }
        }
    }

    private Task<bool> SendPowerKeyInternalAsync(string ipAddress, string? tokenFileName, CancellationToken ct) =>
        _sendPowerKeyAsync == SendPowerKeyDefaultAsync
            ? SendPowerKeyForTokenFileAsync(ipAddress, tokenFileName, ct)
            : _sendPowerKeyAsync(ipAddress, ct);

    private Task<bool> SendPowerKeyDefaultAsync(string ipAddress, CancellationToken ct) =>
        SendPowerKeyForTokenFileAsync(ipAddress, tokenFileName: null, ct);

    private async Task<bool> SendPowerKeyForTokenFileAsync(string ipAddress, string? tokenFileName, CancellationToken ct)
    {
        string? token = LoadToken(tokenFileName);
        if (string.IsNullOrWhiteSpace(token)) return false;
        try
        {
            using var ws = new ClientWebSocket();
            ws.Options.RemoteCertificateValidationCallback = (_, _, _, _) => true; // certificat auto-signé TV (LAN domestique)
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(TimeSpan.FromSeconds(5));
            await ws.ConnectAsync(BuildConnectUri(ipAddress, token), connectCts.Token).ConfigureAwait(false);
            try
            {
                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                readCts.CancelAfter(TimeSpan.FromSeconds(2));
                await ReceiveTextAsync(ws, readCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
            }

            string payload = BuildRemoteKeyPayload("KEY_POWER");
            await ws.SendAsync(Encoding.UTF8.GetBytes(payload), WebSocketMessageType.Text, true, connectCts.Token).ConfigureAwait(false);
            DebugLog($"KEY_POWER envoye a {ipAddress}.");
            return true;
        }
        catch (Exception ex) when (ex is SocketException or WebSocketException or IOException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            DebugLog($"KEY_POWER echoue sur {ipAddress} ({ex.GetType().Name}: {ex.Message}).");
            return false;
        }
    }

    internal static Uri BuildConnectUri(string ipAddress, string? token)
    {
        string name = Convert.ToBase64String(Encoding.UTF8.GetBytes(AppName));
        string url = $"wss://{ipAddress}:8002/api/v2/channels/samsung.remote.control?name={Uri.EscapeDataString(name)}";
        if (!string.IsNullOrWhiteSpace(token))
        {
            url += $"&token={Uri.EscapeDataString(token.Trim())}";
        }
        return new Uri(url);
    }

    internal static string BuildRemoteKeyPayload(string key)
    {
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartObject();
            writer.WriteString("method", "ms.remote.control");
            writer.WriteStartObject("params");
            writer.WriteString("Cmd", "Click");
            writer.WriteString("DataOfCmd", key);
            writer.WriteBoolean("Option", false);
            writer.WriteString("TypeOfRemote", "SendRemoteKey");
            writer.WriteEndObject();
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    internal static Uri BuildMobileBffConnectUri(string ipAddress)
    {
        string name = Convert.ToBase64String(Encoding.UTF8.GetBytes(AppName));
        return new Uri($"wss://{ipAddress}:8002/api/v2/channels/{MobileBffChannel}?name={Uri.EscapeDataString(name)}");
    }

    internal static string BuildMobileBffEmitPayload(string requestId, string seqId, string? requestIdParam = null)
    {
        using var innerMs = new MemoryStream();
        using (var innerWriter = new Utf8JsonWriter(innerMs))
        {
            innerWriter.WriteStartObject();
            innerWriter.WriteString("version", "0.2");
            innerWriter.WriteString("id", requestId);
            innerWriter.WriteString("seqId", seqId);
            innerWriter.WriteStartObject("params");
            if (!string.IsNullOrWhiteSpace(requestIdParam))
            {
                innerWriter.WriteString("requestId", requestIdParam);
            }
            innerWriter.WriteEndObject();
            innerWriter.WriteEndObject();
        }
        string innerJson = Encoding.UTF8.GetString(innerMs.ToArray());
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartObject();
            writer.WriteString("method", "ms.channel.emit");
            writer.WriteStartObject("params");
            writer.WriteString("event", MobileBffEvent);
            writer.WriteString("to", "host");
            writer.WriteString("data", innerJson);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    internal static bool TryParseMobileBffMessage(string? raw, out string? outerEvent, out JsonElement inner)
    {
        outerEvent = null;
        inner = default;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(raw);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            if (root.TryGetProperty("event", out JsonElement ev) && ev.ValueKind == JsonValueKind.String)
            {
                outerEvent = ev.GetString();
            }
            if (!root.TryGetProperty("data", out JsonElement data)) return false;
            if (data.ValueKind == JsonValueKind.String)
            {
                using JsonDocument innerDoc = JsonDocument.Parse(data.GetString() ?? "");
                if (innerDoc.RootElement.ValueKind != JsonValueKind.Object) return false;
                inner = innerDoc.RootElement.Clone();
                return true;
            }
            if (data.ValueKind != JsonValueKind.Object) return false;
            inner = data.Clone();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Retrouve l'id complet (`s/source.layer.hdmi@HDMI2`) d'une entrée dans la réponse d'une liste MobileBFF.</summary>
    internal static string? FindMobileBffInputId(JsonElement? response, int hdmi, bool tiles)
    {
        if (response is not { } value || value.ValueKind != JsonValueKind.Array) return null;
        string target = $"HDMI{hdmi}";
        string property = tiles ? "appId" : "sourceId";
        foreach (JsonElement item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            if (!item.TryGetProperty(property, out JsonElement idEl) || idEl.ValueKind != JsonValueKind.String) continue;
            string? fullId = idEl.GetString();
            if (string.IsNullOrWhiteSpace(fullId)) continue;
            int at = fullId.LastIndexOf('@');
            if (at < 0 || at + 1 >= fullId.Length) continue;
            string shortId = fullId[(at + 1)..].Split('/')[0];
            if (string.Equals(shortId, target, StringComparison.OrdinalIgnoreCase)) return fullId;
        }
        return null;
    }

    internal static bool IsMobileBffOk(JsonElement? inner)
    {
        if (inner is not { } value || value.ValueKind != JsonValueKind.Object) return false;
        if (value.TryGetProperty("statusCode", out JsonElement code))
        {
            if (code.ValueKind == JsonValueKind.String && code.GetString() == "100") return true;
            if (code.ValueKind == JsonValueKind.Number && code.TryGetInt32(out int n) && n == 100) return true;
        }
        return value.TryGetProperty("response", out JsonElement response)
            && response.ValueKind == JsonValueKind.Object
            && response.TryGetProperty("status", out JsonElement status)
            && status.ValueKind == JsonValueKind.String
            && string.Equals(status.GetString(), "ok", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Connexion MobileBFF avec lecteur en arrière-plan : les trames sont
    /// mises en file, donc les délais d'attente n'annulent jamais le socket
    /// (une annulation .NET de ReceiveAsync passe le WebSocket en Aborted).
    /// </summary>
    private sealed class MobileBffConnection : IDisposable
    {
        private readonly ClientWebSocket _ws = new();
        private readonly Channel<(string? Event, JsonElement Inner)> _messages = Channel.CreateUnbounded<(string?, JsonElement)>();
        private CancellationTokenSource? _readerCts;

        public string State => _ws.State.ToString();

        public async Task ConnectAsync(Uri uri, CancellationToken ct)
        {
            _ws.Options.RemoteCertificateValidationCallback = (_, _, _, _) => true; // certificat auto-signé TV (LAN domestique)
            await _ws.ConnectAsync(uri, ct).ConfigureAwait(false);
            _readerCts = new CancellationTokenSource();
            _ = Task.Run(() => ReaderLoopAsync(_readerCts.Token));
        }

        private async Task ReaderLoopAsync(CancellationToken ct)
        {
            try
            {
                while (_ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
                {
                    string? raw = await ReceiveTextAsync(_ws, ct).ConfigureAwait(false);
                    if (raw is null) break;
                    if (TryParseMobileBffMessage(raw, out string? outerEvent, out JsonElement inner))
                    {
                        await _messages.Writer.WriteAsync((outerEvent, inner), ct).ConfigureAwait(false);
                    }
                }
            }
            catch
            {
                // Fermeture normale ou annulation Dispose : on termine la file.
            }
            finally
            {
                _messages.Writer.TryComplete();
            }
        }

        public async Task SendAsync(string payload, CancellationToken ct) =>
            await _ws.SendAsync(Encoding.UTF8.GetBytes(payload), WebSocketMessageType.Text, true, ct).ConfigureAwait(false);

        public async Task<(string? Event, JsonElement Inner)?> ReadNextAsync(TimeSpan timeout, CancellationToken ct)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            try
            {
                return await _messages.Reader.ReadAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return null;
            }
        }

        public void Dispose()
        {
            try { _readerCts?.Cancel(); } catch { }
            try { _ws.Dispose(); } catch { }
        }
    }

    private async Task<MuseSamsungSwitchResult> SwitchViaMobileBffAsync(string ipAddress, int hdmi, CancellationToken ct)
    {
        using var conn = new MobileBffConnection();
        using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        connectCts.CancelAfter(TimeSpan.FromSeconds(15));
        await conn.ConnectAsync(BuildMobileBffConnectUri(ipAddress), connectCts.Token).ConfigureAwait(false);
        DebugLog($"MobileBFF connecte a {ipAddress}, etat={conn.State}.");

        int seq = 0;
        bool ready = await WaitForMobileBffEventAsync(conn, "ms.channel.ready", TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
        if (!ready)
        {
            // Tablette : la trame de connexion non sollicitée peut se perdre
            // (veille Wi-Fi). Un premier envoi « réveil » la provoque ; la TV
            // répond alors No Authorized puis connect/ready dans la foulée.
            seq++;
            await conn.SendAsync(BuildMobileBffEmitPayload("get.extsources", seq.ToString(System.Globalization.CultureInfo.InvariantCulture)), ct).ConfigureAwait(false);
            DebugLog("MobileBFF envoi reveil envoye, attente ready.");
            ready = await WaitForMobileBffEventAsync(conn, "ms.channel.ready", TimeSpan.FromSeconds(6), ct).ConfigureAwait(false);
        }
        if (!ready)
        {
            return new MuseSamsungSwitchResult(false, $"Canal local Frame non pret sur {ipAddress}.", ipAddress, hdmi);
        }

        JsonElement? sourcesInner = await MobileBffRequestAsync(conn, "get.extsources", null, ++seq, ct).ConfigureAwait(false);
        string? sourceId = null;
        if (sourcesInner is { } s && s.TryGetProperty("response", out JsonElement sResponse))
        {
            sourceId = FindMobileBffInputId(sResponse, hdmi, tiles: false);
        }
        DebugLog($"MobileBFF get.extsources -> sourceId={sourceId ?? "<absente>"}");
        if (!string.IsNullOrWhiteSpace(sourceId))
        {
            JsonElement? launch = await MobileBffRequestAsync(conn, "launch.extsource", sourceId, ++seq, ct).ConfigureAwait(false);
            DebugLog($"MobileBFF launch.extsource ok={IsMobileBffOk(launch)}");
            if (IsMobileBffOk(launch))
            {
                return new MuseSamsungSwitchResult(true, $"Entrée HDMI{hdmi} sélectionnée sur la Frame ({ipAddress}) via le canal local.", ipAddress, hdmi);
            }
        }

        // Repli Frame 2023 : get.extsources vide, mais la tuile d'accueil bascule.
        JsonElement? tilesInner = await MobileBffRequestAsync(conn, "get.apptiles", null, ++seq, ct).ConfigureAwait(false);
        string? tileId = null;
        if (tilesInner is { } t && t.TryGetProperty("response", out JsonElement tResponse))
        {
            tileId = FindMobileBffInputId(tResponse, hdmi, tiles: true);
        }
        DebugLog($"MobileBFF get.apptiles -> tileId={tileId ?? "<absente>"}");
        if (!string.IsNullOrWhiteSpace(tileId))
        {
            JsonElement? launch = await MobileBffRequestAsync(conn, "launch.app", tileId, ++seq, ct).ConfigureAwait(false);
            DebugLog($"MobileBFF launch.app ok={IsMobileBffOk(launch)}");
            if (IsMobileBffOk(launch))
            {
                return new MuseSamsungSwitchResult(true, $"Entrée HDMI{hdmi} sélectionnée sur la Frame ({ipAddress}) via sa tuile d'accueil.", ipAddress, hdmi);
            }
        }

        return new MuseSamsungSwitchResult(false, $"Entrée HDMI{hdmi} introuvable/refusée sur le canal local de la Frame ({ipAddress}).", ipAddress, hdmi);
    }

    private async Task<bool> WaitForMobileBffEventAsync(MobileBffConnection conn, string eventName, TimeSpan timeout, CancellationToken ct)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            TimeSpan left = deadline - DateTime.UtcNow;
            if (left <= TimeSpan.Zero) break;
            var msg = await conn.ReadNextAsync(left, ct).ConfigureAwait(false);
            if (msg is null) return false;
            var (outerEvent, _) = msg.Value;
            DebugLog($"MobileBFF attente {eventName}: recu event={outerEvent ?? "?"} etat={conn.State}");
            if (outerEvent == eventName) return true;
            if (outerEvent == "ms.channel.unauthorized") return false;
        }
        return false;
    }

    private async Task<JsonElement?> MobileBffRequestAsync(
        MobileBffConnection conn,
        string requestId,
        string? requestIdParam,
        int seq,
        CancellationToken ct)
    {
        string seqText = seq.ToString(System.Globalization.CultureInfo.InvariantCulture);
        string payload = BuildMobileBffEmitPayload(requestId, seqText, requestIdParam);
        await conn.SendAsync(payload, ct).ConfigureAwait(false);
        DebugLog($"MobileBFF envoye {requestId} seq={seqText} etat={conn.State}");

        DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(8);
        while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            TimeSpan left = deadline - DateTime.UtcNow;
            if (left <= TimeSpan.Zero) break;
            var msg = await conn.ReadNextAsync(left, ct).ConfigureAwait(false);
            if (msg is null) return null;
            var (outerEvent, inner) = msg.Value;
            string innerId = inner.TryGetProperty("id", out JsonElement dbgId) && dbgId.ValueKind == JsonValueKind.String ? dbgId.GetString() ?? "" : "?";
            string innerSeq = inner.TryGetProperty("seqId", out JsonElement dbgSeq) ? dbgSeq.GetRawText() : "?";
            DebugLog($"MobileBFF reponse {requestId}: event={outerEvent ?? "?"} id={innerId} seqId={innerSeq} etat={conn.State}");
            if (outerEvent is not null && outerEvent != MobileBffEvent) continue;
            if (!inner.TryGetProperty("id", out JsonElement idEl) || idEl.ValueKind != JsonValueKind.String) continue;
            if (!string.Equals(idEl.GetString(), requestId, StringComparison.Ordinal)) continue;
            if (inner.TryGetProperty("seqId", out JsonElement seqEl)
                && seqEl.ValueKind != JsonValueKind.Undefined
                && seqEl.GetRawText().Trim('"') != seqText)
            {
                continue;
            }
            return inner.Clone();
        }
        return null;
    }

    private static async Task<string?> WaitForTokenAsync(ClientWebSocket ws, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            string? raw;
            try
            {
                raw = await ReceiveTextAsync(ws, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            if (string.IsNullOrWhiteSpace(raw)) continue;
            try
            {
                using JsonDocument doc = JsonDocument.Parse(raw);
                if (doc.RootElement.TryGetProperty("data", out JsonElement data)
                    && data.ValueKind == JsonValueKind.Object
                    && data.TryGetProperty("token", out JsonElement tokenEl)
                    && tokenEl.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(tokenEl.GetString()))
                {
                    return tokenEl.GetString();
                }
            }
            catch (JsonException)
            {
            }
        }
        return null;
    }

    private static async Task<string?> ReceiveTextAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[8192];
        using var ms = new MemoryStream();
        WebSocketReceiveResult result;
        do
        {
            result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close) return null;
            ms.Write(buffer, 0, result.Count);
        } while (!result.EndOfMessage);
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private void DebugLog(string message)
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("MUSE_SAMSUNG_DEBUG"), "1", StringComparison.Ordinal)) return;
        try
        {
            Directory.CreateDirectory(_stateDirectory);
            File.AppendAllText(
                Path.Combine(_stateDirectory, "samsung-mobilebff-debug.log"),
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}\n");
        }
        catch
        {
        }
    }

    private static string Trunc(string s) => s.Length <= 300 ? s : s[..300] + "...";

    private string? LoadToken(string? tokenFileName = null)
    {
        try
        {
            string path = ResolveTokenPath(tokenFileName);
            return File.Exists(path) ? File.ReadAllText(path).Trim() : null;
        }
        catch
        {
            return null;
        }
    }

    private void SaveToken(string token, string? tokenFileName = null)
    {
        try
        {
            Directory.CreateDirectory(_stateDirectory);
            File.WriteAllText(ResolveTokenPath(tokenFileName), token.Trim());
        }
        catch
        {
        }
    }
}
