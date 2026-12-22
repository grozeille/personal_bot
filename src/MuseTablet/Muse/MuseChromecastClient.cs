using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MuseTablet.Muse;

internal sealed record MuseCastDevice(string Name, string IpAddress, int Port = 8009, string? Model = null);

internal sealed record MuseCastResult(
    bool Ok,
    string Message,
    string? DeviceName = null,
    string? DeviceIp = null);

/// <summary>
/// Client Google Cast v2 100 % natif .NET 8 (zéro NuGet externe, compatible win-x86) :
/// - Découverte automatique sur le LAN via mDNS (`_googlecast._tcp.local`, UDP 5353) + fallback ARP / `:8008/setup/eureka_info`
/// - Mini-serveur HTTP éphémère en pur `TcpListener` (port 8769, zéro UAC/URLACL) pour servir l'image à la TV
/// - Framing Protobuf CastMessage + TLS port 8009 (`CC1AD845` Default Media Receiver : `LAUNCH` + `LOAD` image / `STOP`).
/// </summary>
internal sealed class MuseChromecastClient : IDisposable
{
    public const int DefaultMediaServerPort = 8769;
    private const string DefaultMediaReceiverAppId = "CC1AD845";
    private const string NsConnection = "urn:x-cast:com.google.cast.tp.connection";
    private const string NsHeartbeat = "urn:x-cast:com.google.cast.tp.heartbeat";
    private const string NsReceiver = "urn:x-cast:com.google.cast.receiver";
    private const string NsMedia = "urn:x-cast:com.google.cast.media";

    private static readonly TimeSpan DiscoveryCacheTtl = TimeSpan.FromMinutes(2);
    private static readonly HttpClient EurekaHttp = new() { Timeout = TimeSpan.FromMilliseconds(900) };

    private readonly Func<CancellationToken, Task<IReadOnlyList<MuseCastDevice>>>? _discoverOverride;
    private readonly Func<MuseCastDevice, byte[], string, string?, CancellationToken, Task<MuseCastResult>>? _castImageOverride;
    private readonly Func<MuseCastDevice, CancellationToken, Task<MuseCastResult>>? _stopCastOverride;
    private readonly object _cacheLock = new();
    private readonly MuseCastMediaServer _mediaServer;

    private List<MuseCastDevice> _cachedDevices = new();
    private DateTime _cacheUtc = DateTime.MinValue;
    private bool _disposed;

    public MuseChromecastClient(
        Func<CancellationToken, Task<IReadOnlyList<MuseCastDevice>>>? discoverOverride = null,
        Func<MuseCastDevice, byte[], string, string?, CancellationToken, Task<MuseCastResult>>? castImageOverride = null,
        Func<MuseCastDevice, CancellationToken, Task<MuseCastResult>>? stopCastOverride = null,
        int mediaServerPort = DefaultMediaServerPort)
    {
        _discoverOverride = discoverOverride;
        _castImageOverride = castImageOverride;
        _stopCastOverride = stopCastOverride;
        _mediaServer = new MuseCastMediaServer(mediaServerPort);
    }

    public async Task<IReadOnlyList<MuseCastDevice>> DiscoverDevicesAsync(bool forceRefresh = false, CancellationToken ct = default)
    {
        if (!forceRefresh)
        {
            lock (_cacheLock)
            {
                if (_cachedDevices.Count > 0 && (DateTime.UtcNow - _cacheUtc) < DiscoveryCacheTtl)
                {
                    return _cachedDevices.ToList();
                }
            }
        }

        IReadOnlyList<MuseCastDevice> found;
        if (_discoverOverride is not null)
        {
            found = await _discoverOverride(ct).ConfigureAwait(false);
        }
        else
        {
            found = await DiscoverLanCastDevicesAsync(ct).ConfigureAwait(false);
        }

        lock (_cacheLock)
        {
            if (found.Count > 0 || forceRefresh)
            {
                _cachedDevices = found.ToList();
                _cacheUtc = DateTime.UtcNow;
            }
            return _cachedDevices.ToList();
        }
    }

    public static MuseCastDevice? ResolveDevice(IReadOnlyList<MuseCastDevice> devices, string? query)
    {
        if (devices.Count == 0) return null;
        if (string.IsNullOrWhiteSpace(query))
        {
            return devices.Count == 1 ? devices[0] : null;
        }

        string qNorm = NormalizeLookup(query);
        if (qNorm.Length == 0) return devices.Count == 1 ? devices[0] : null;

        // 1. Correspondance exacte (sans accents)
        foreach (MuseCastDevice d in devices)
        {
            if (NormalizeLookup(d.Name) == qNorm || string.Equals(d.IpAddress, query.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return d;
            }
        }

        // 2. Correspondance par inclusion ("haut" -> "Télé du haut", "bas" -> "Télé du bas", "grande" -> "Grande Télé")
        MuseCastDevice? best = null;
        int bestScore = 0;
        string[] qTokens = qNorm.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(t => t is not ("la" or "le" or "du" or "de" or "sur" or "tv" or "tele" or "television" or "chromecast" or "google"))
            .ToArray();

        foreach (MuseCastDevice d in devices)
        {
            string dNorm = NormalizeLookup(d.Name);
            int score = 0;
            if (dNorm.Contains(qNorm, StringComparison.Ordinal) || qNorm.Contains(dNorm, StringComparison.Ordinal))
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

        return bestScore > 0 ? best : null;
    }

    public async Task<MuseCastResult> CastImageAsync(
        byte[] imageBytes,
        string? deviceQuery,
        string? title = null,
        CancellationToken ct = default)
    {
        if (imageBytes is not { Length: > 0 })
        {
            return new MuseCastResult(false, "Aucune image disponible à envoyer sur la TV.");
        }

        IReadOnlyList<MuseCastDevice> devices = await DiscoverDevicesAsync(forceRefresh: false, ct).ConfigureAwait(false);
        MuseCastDevice? target = ResolveDevice(devices, deviceQuery);
        if (target is null && !string.IsNullOrWhiteSpace(deviceQuery))
        {
            devices = await DiscoverDevicesAsync(forceRefresh: true, ct).ConfigureAwait(false);
            target = ResolveDevice(devices, deviceQuery);
        }

        if (target is null)
        {
            if (devices.Count == 0)
            {
                return new MuseCastResult(false, "Aucune Google TV / Chromecast trouvée sur le Wi-Fi.");
            }
            string names = string.Join(", ", devices.Select(d => d.Name));
            return new MuseCastResult(false,
                string.IsNullOrWhiteSpace(deviceQuery)
                    ? $"Plusieurs TV sont disponibles ({names}). Précise laquelle utiliser (ex. « Télé du haut » ou « Télé du bas »)."
                    : $"TV « {deviceQuery} » introuvable. Appareils disponibles : {names}.");
        }

        (string mime, string ext) = DetectImageMimeAndExt(imageBytes);
        if (_castImageOverride is not null)
        {
            return await _castImageOverride(target, imageBytes, mime, title, ct).ConfigureAwait(false);
        }

        try
        {
            string localIp = GetLocalIpv4ForTarget(target.IpAddress);
            string mediaUrl = _mediaServer.HostImage(imageBytes, mime, ext, localIp);
            await SendCastLoadImageAsync(target, mediaUrl, mime, title ?? "Image Patate", ct).ConfigureAwait(false);
            return new MuseCastResult(
                Ok: true,
                Message: $"Image affichée sur « {target.Name} » !",
                DeviceName: target.Name,
                DeviceIp: target.IpAddress);
        }
        catch (Exception ex)
        {
            return new MuseCastResult(false, $"Impossible d'envoyer l'image sur « {target.Name} » : {ex.Message}", target.Name, target.IpAddress);
        }
    }

    public async Task<MuseCastResult> StopCastAsync(string? deviceQuery, CancellationToken ct = default)
    {
        IReadOnlyList<MuseCastDevice> devices = await DiscoverDevicesAsync(forceRefresh: false, ct).ConfigureAwait(false);
        MuseCastDevice? target = ResolveDevice(devices, deviceQuery);
        if (target is null)
        {
            if (devices.Count == 0) return new MuseCastResult(false, "Aucune Google TV / Chromecast trouvée sur le Wi-Fi.");
            string names = string.Join(", ", devices.Select(d => d.Name));
            return new MuseCastResult(false, $"Précise la TV à arrêter parmi : {names}.");
        }

        if (_stopCastOverride is not null)
        {
            return await _stopCastOverride(target, ct).ConfigureAwait(false);
        }

        try
        {
            await SendCastStopAsync(target, ct).ConfigureAwait(false);
            return new MuseCastResult(true, $"Affichage Cast arrêté sur « {target.Name} ».", target.Name, target.IpAddress);
        }
        catch (Exception ex)
        {
            return new MuseCastResult(false, $"Impossible d'arrêter le Cast sur « {target.Name} » : {ex.Message}", target.Name, target.IpAddress);
        }
    }

    // -------------------------------------------------------------------------
    // Protocole Google Cast v2 (TLS port 8009 + Protobuf CastMessage)
    // -------------------------------------------------------------------------

    private static async Task SendCastLoadImageAsync(
        MuseCastDevice device,
        string mediaUrl,
        string contentType,
        string title,
        CancellationToken ct)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(device.IpAddress, device.Port, ct).ConfigureAwait(false);
        using var ssl = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false, (_, _, _, _) => true);
        await ssl.AuthenticateAsClientAsync(device.IpAddress).ConfigureAwait(false);

        const string senderId = "sender-0";
        await WriteCastMessageAsync(ssl, senderId, "receiver-0", NsConnection, """{"type":"CONNECT"}""", ct).ConfigureAwait(false);

        string launchJson = JsonSerializer.Serialize(new
        {
            type = "LAUNCH",
            appId = DefaultMediaReceiverAppId,
            requestId = 1,
        });
        await WriteCastMessageAsync(ssl, senderId, "receiver-0", NsReceiver, launchJson, ct).ConfigureAwait(false);

        string? transportId = null;
        using (var launchCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            launchCts.CancelAfter(TimeSpan.FromSeconds(10));
            while (!launchCts.IsCancellationRequested)
            {
                CastMessageFrame? frame = await ReadCastMessageAsync(ssl, launchCts.Token).ConfigureAwait(false);
                if (frame is null) break;
                if (frame.Namespace == NsHeartbeat && frame.PayloadUtf8.Contains("\"PING\"", StringComparison.Ordinal))
                {
                    await WriteCastMessageAsync(ssl, senderId, frame.SourceId, NsHeartbeat, """{"type":"PONG"}""", launchCts.Token).ConfigureAwait(false);
                    continue;
                }
                if (frame.Namespace == NsReceiver)
                {
                    if (frame.PayloadUtf8.Contains("\"LAUNCH_ERROR\"", StringComparison.Ordinal))
                    {
                        throw new IOException($"La TV a refusé le lancement Cast ({frame.PayloadUtf8}).");
                    }
                    if (TryExtractAppTransportId(frame.PayloadUtf8, DefaultMediaReceiverAppId, out transportId))
                    {
                        break;
                    }
                }
            }
        }

        if (string.IsNullOrWhiteSpace(transportId))
        {
            throw new IOException("Le récepteur Google Cast n'a pas répondu au lancement.");
        }

        await WriteCastMessageAsync(ssl, senderId, transportId, NsConnection, """{"type":"CONNECT"}""", ct).ConfigureAwait(false);

        string loadJson = JsonSerializer.Serialize(new
        {
            type = "LOAD",
            requestId = 2,
            autoplay = true,
            currentTime = 0,
            media = new
            {
                contentId = mediaUrl,
                streamType = "BUFFERED",
                contentType,
                metadata = new
                {
                    metadataType = 4, // PhotoMediaMetadata
                    title,
                },
            },
        });
        await WriteCastMessageAsync(ssl, senderId, transportId, NsMedia, loadJson, ct).ConfigureAwait(false);

        using var loadCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        loadCts.CancelAfter(TimeSpan.FromSeconds(6));
        while (!loadCts.IsCancellationRequested)
        {
            CastMessageFrame? frame = await ReadCastMessageAsync(ssl, loadCts.Token).ConfigureAwait(false);
            if (frame is null) break;
            if (frame.Namespace == NsHeartbeat && frame.PayloadUtf8.Contains("\"PING\"", StringComparison.Ordinal))
            {
                await WriteCastMessageAsync(ssl, senderId, frame.SourceId, NsHeartbeat, """{"type":"PONG"}""", loadCts.Token).ConfigureAwait(false);
                continue;
            }
            if (frame.Namespace == NsMedia)
            {
                if (frame.PayloadUtf8.Contains("\"LOAD_FAILED\"", StringComparison.Ordinal)
                    || frame.PayloadUtf8.Contains("\"INVALID_REQUEST\"", StringComparison.Ordinal))
                {
                    throw new IOException($"La TV n'a pas pu charger l'image ({mediaUrl}). Vérifie le pare-feu réseau local.");
                }
                if (frame.PayloadUtf8.Contains("\"MEDIA_STATUS\"", StringComparison.Ordinal))
                {
                    return;
                }
            }
        }
    }

    private static async Task SendCastStopAsync(MuseCastDevice device, CancellationToken ct)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(device.IpAddress, device.Port, ct).ConfigureAwait(false);
        using var ssl = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false, (_, _, _, _) => true);
        await ssl.AuthenticateAsClientAsync(device.IpAddress).ConfigureAwait(false);

        const string senderId = "sender-0";
        await WriteCastMessageAsync(ssl, senderId, "receiver-0", NsConnection, """{"type":"CONNECT"}""", ct).ConfigureAwait(false);
        await WriteCastMessageAsync(ssl, senderId, "receiver-0", NsReceiver, """{"type":"GET_STATUS","requestId":1}""", ct).ConfigureAwait(false);

        string? sessionId = null;
        using var statusCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        statusCts.CancelAfter(TimeSpan.FromSeconds(4));
        while (!statusCts.IsCancellationRequested)
        {
            CastMessageFrame? frame = await ReadCastMessageAsync(ssl, statusCts.Token).ConfigureAwait(false);
            if (frame is null) break;
            if (frame.Namespace == NsReceiver && TryExtractAnySessionId(frame.PayloadUtf8, out sessionId))
            {
                break;
            }
        }

        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            string stopJson = JsonSerializer.Serialize(new { type = "STOP", sessionId, requestId = 2 });
            await WriteCastMessageAsync(ssl, senderId, "receiver-0", NsReceiver, stopJson, ct).ConfigureAwait(false);
        }
    }

    internal sealed record CastMessageFrame(string SourceId, string DestinationId, string Namespace, string PayloadUtf8);

    internal static byte[] EncodeCastMessage(string sourceId, string destinationId, string ns, string payloadUtf8)
    {
        using var ms = new MemoryStream(payloadUtf8.Length + 96);
        WriteVarintField(ms, 1, 0);          // protocol_version = CASTV2_1_0 (0)
        WriteStringField(ms, 2, sourceId);   // source_id
        WriteStringField(ms, 3, destinationId); // destination_id
        WriteStringField(ms, 4, ns);         // namespace
        WriteVarintField(ms, 5, 0);          // payload_type = STRING (0)
        WriteStringField(ms, 6, payloadUtf8);// payload_utf8
        return ms.ToArray();
    }

    internal static CastMessageFrame? DecodeCastMessage(byte[] data)
    {
        string src = "", dst = "", ns = "", payload = "";
        int pos = 0;
        while (pos < data.Length)
        {
            if (!TryReadVarint(data, ref pos, out ulong tag)) break;
            int fieldNumber = (int)(tag >> 3);
            int wireType = (int)(tag & 0x7);
            if (wireType == 0)
            {
                if (!TryReadVarint(data, ref pos, out _)) break;
            }
            else if (wireType == 2)
            {
                if (!TryReadVarint(data, ref pos, out ulong lenU) || pos + (int)lenU > data.Length) break;
                int len = (int)lenU;
                if (fieldNumber is 2 or 3 or 4 or 6)
                {
                    string s = Encoding.UTF8.GetString(data, pos, len);
                    if (fieldNumber == 2) src = s;
                    else if (fieldNumber == 3) dst = s;
                    else if (fieldNumber == 4) ns = s;
                    else if (fieldNumber == 6) payload = s;
                }
                pos += len;
            }
            else
            {
                break;
            }
        }
        return string.IsNullOrEmpty(ns) ? null : new CastMessageFrame(src, dst, ns, payload);
    }

    private static async Task WriteCastMessageAsync(Stream stream, string src, string dst, string ns, string payloadUtf8, CancellationToken ct)
    {
        byte[] proto = EncodeCastMessage(src, dst, ns, payloadUtf8);
        byte[] framed = new byte[4 + proto.Length];
        BinaryPrimitives.WriteUInt32BigEndian(framed.AsSpan(0, 4), (uint)proto.Length);
        Buffer.BlockCopy(proto, 0, framed, 4, proto.Length);
        await stream.WriteAsync(framed, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task<CastMessageFrame?> ReadCastMessageAsync(Stream stream, CancellationToken ct)
    {
        byte[] header = new byte[4];
        if (!await ReadExactAsync(stream, header, ct).ConfigureAwait(false)) return null;
        uint len = BinaryPrimitives.ReadUInt32BigEndian(header);
        if (len == 0 || len > 2 * 1024 * 1024) return null;
        byte[] body = new byte[len];
        if (!await ReadExactAsync(stream, body, ct).ConfigureAwait(false)) return null;
        return DecodeCastMessage(body);
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int read = 0;
        while (read < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(read, buffer.Length - read), ct).ConfigureAwait(false);
            if (n <= 0) return false;
            read += n;
        }
        return true;
    }

    private static void WriteVarintField(MemoryStream ms, int fieldNumber, ulong value)
    {
        WriteRawVarint(ms, (ulong)((fieldNumber << 3) | 0));
        WriteRawVarint(ms, value);
    }

    private static void WriteStringField(MemoryStream ms, int fieldNumber, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        WriteRawVarint(ms, (ulong)((fieldNumber << 3) | 2));
        WriteRawVarint(ms, (ulong)bytes.Length);
        ms.Write(bytes, 0, bytes.Length);
    }

    private static void WriteRawVarint(MemoryStream ms, ulong value)
    {
        while (value >= 0x80)
        {
            ms.WriteByte((byte)((value & 0x7F) | 0x80));
            value >>= 7;
        }
        ms.WriteByte((byte)value);
    }

    private static bool TryReadVarint(byte[] data, ref int pos, out ulong value)
    {
        value = 0;
        int shift = 0;
        while (pos < data.Length && shift < 64)
        {
            byte b = data[pos++];
            value |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) return true;
            shift += 7;
        }
        return false;
    }

    internal static bool TryExtractAppTransportId(string receiverStatusJson, string appId, out string? transportId)
    {
        transportId = null;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(receiverStatusJson);
            JsonElement root = doc.RootElement;
            if (!root.TryGetProperty("status", out JsonElement st) || st.ValueKind != JsonValueKind.Object) return false;
            if (!st.TryGetProperty("applications", out JsonElement apps) || apps.ValueKind != JsonValueKind.Array) return false;
            foreach (JsonElement app in apps.EnumerateArray())
            {
                if (app.ValueKind != JsonValueKind.Object) continue;
                if (app.TryGetProperty("appId", out JsonElement idEl)
                    && string.Equals(idEl.GetString(), appId, StringComparison.OrdinalIgnoreCase)
                    && app.TryGetProperty("transportId", out JsonElement trEl)
                    && trEl.ValueKind == JsonValueKind.String)
                {
                    transportId = trEl.GetString();
                    return !string.IsNullOrWhiteSpace(transportId);
                }
            }
        }
        catch
        {
        }
        return false;
    }

    private static bool TryExtractAnySessionId(string receiverStatusJson, out string? sessionId)
    {
        sessionId = null;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(receiverStatusJson);
            JsonElement root = doc.RootElement;
            if (!root.TryGetProperty("status", out JsonElement st) || st.ValueKind != JsonValueKind.Object) return false;
            if (!st.TryGetProperty("applications", out JsonElement apps) || apps.ValueKind != JsonValueKind.Array) return false;
            foreach (JsonElement app in apps.EnumerateArray())
            {
                if (app.ValueKind != JsonValueKind.Object) continue;
                if (app.TryGetProperty("sessionId", out JsonElement sidEl) && sidEl.ValueKind == JsonValueKind.String)
                {
                    sessionId = sidEl.GetString();
                    if (!string.IsNullOrWhiteSpace(sessionId)) return true;
                }
            }
        }
        catch
        {
        }
        return false;
    }

    // -------------------------------------------------------------------------
    // Découverte LAN (mDNS `_googlecast._tcp.local` + repli ARP/eureka_info)
    // -------------------------------------------------------------------------

    private static async Task<IReadOnlyList<MuseCastDevice>> DiscoverLanCastDevicesAsync(CancellationToken ct)
    {
        var byIp = new ConcurrentDictionary<string, MuseCastDevice>(StringComparer.OrdinalIgnoreCase);

        // 1 & 2 en parallèle : mDNS multicast (`_googlecast._tcp.local`, ~1,2 s) + ARP/`:8008/setup/eureka_info` (~0,9 s)
        // Garantit la découverte même si un paquet mDNS se perd ou si une TV héberge aussi un Google Cast Group audio.
        Task mdnsTask = Task.Run(async () =>
        {
            try { await DiscoverViaMdnsAsync(byIp, ct).ConfigureAwait(false); }
            catch { }
        }, ct);
        Task arpTask = Task.Run(async () =>
        {
            try { await DiscoverViaArpEurekaAsync(byIp, ct).ConfigureAwait(false); }
            catch { }
        }, ct);

        await Task.WhenAll(mdnsTask, arpTask).ConfigureAwait(false);
        return byIp.Values.OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    internal static bool IsAudioOnlyCastTarget(string? model, int port, int? capabilitiesMask = null)
    {
        if (!string.IsNullOrWhiteSpace(model)
            && model.Contains("Cast Group", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        // Bit 0 du champ TXT `ca=` = VIDEO_OUT (0 sur les groupes audio Cast et enceintes sans écran)
        if (capabilitiesMask is int ca && (ca & 1) == 0)
        {
            return true;
        }
        return false;
    }

    internal static void MergeDiscoveredDevice(ConcurrentDictionary<string, MuseCastDevice> byIp, MuseCastDevice incoming)
    {
        if (IsAudioOnlyCastTarget(incoming.Model, incoming.Port))
        {
            return;
        }

        byIp.AddOrUpdate(
            incoming.IpAddress,
            incoming,
            (_, existing) =>
            {
                // Ne jamais laisser un port dynamique (ex. groupe Cast 32xxx) écraser le récepteur principal port 8009
                if (existing.Port == 8009 && incoming.Port != 8009)
                {
                    return existing;
                }
                if (incoming.Port == 8009 && existing.Port != 8009)
                {
                    return incoming;
                }
                // Garder le nom mDNS/eureka le plus riche (avec Model renseigné en priorité)
                if (!string.IsNullOrWhiteSpace(existing.Model) && string.IsNullOrWhiteSpace(incoming.Model))
                {
                    return existing;
                }
                return incoming;
            });
    }

    private static async Task DiscoverViaMdnsAsync(ConcurrentDictionary<string, MuseCastDevice> byIp, CancellationToken ct)
    {
        byte[] query = BuildMdnsPtrQuery("_googlecast._tcp.local");
        using var udp = new UdpClient();
        udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        udp.Client.Bind(new IPEndPoint(IPAddress.Any, 0));

        var multicastEp = new IPEndPoint(IPAddress.Parse("224.0.0.251"), 5353);
        await udp.SendAsync(query, query.Length, multicastEp).ConfigureAwait(false);
        // Deuxième envoi : le multicast wifi -> segment filaire (TV sur Ethernet)
        // perd facilement le premier paquet sur ce réseau domestique.
        try { await Task.Delay(300, ct).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
        try { await udp.SendAsync(query, query.Length, multicastEp).ConfigureAwait(false); } catch { }

        using var listenCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        listenCts.CancelAfter(TimeSpan.FromMilliseconds(2000));

        while (!listenCts.IsCancellationRequested)
        {
            UdpReceiveResult rx;
            try
            {
                rx = await udp.ReceiveAsync(listenCts.Token).ConfigureAwait(false);
            }
            catch
            {
                break;
            }

            if (TryParseMdnsCastPacket(rx.Buffer, rx.RemoteEndPoint.Address.ToString(), out MuseCastDevice? dev) && dev is not null)
            {
                MergeDiscoveredDevice(byIp, dev);
            }
        }
    }

    private static byte[] BuildMdnsPtrQuery(string serviceName)
    {
        using var ms = new MemoryStream(64);
        // DNS header: ID=0, Flags=0, QDCOUNT=1, ANCOUNT=0, NSCOUNT=0, ARCOUNT=0
        ms.Write(new byte[] { 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0 });
        foreach (string label in serviceName.Split('.'))
        {
            byte[] b = Encoding.ASCII.GetBytes(label);
            ms.WriteByte((byte)b.Length);
            ms.Write(b, 0, b.Length);
        }
        ms.WriteByte(0); // fin du nom
        ms.Write(new byte[] { 0, 12 }); // QTYPE = PTR (12)
        ms.Write(new byte[] { 0x80, 0x01 }); // QCLASS = IN + unicast response bit (QU)
        return ms.ToArray();
    }

    internal static bool TryParseMdnsCastPacket(byte[] packet, string fallbackIp, out MuseCastDevice? device)
    {
        device = null;
        if (packet.Length < 12) return false;
        int qdCount = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(4, 2));
        int anCount = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(6, 2));
        int nsCount = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(8, 2));
        int arCount = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(10, 2));
        int pos = 12;

        for (int i = 0; i < qdCount; i++)
        {
            if (!SkipDnsName(packet, ref pos) || pos + 4 > packet.Length) return false;
            pos += 4;
        }

        string? friendlyName = null;
        string? model = null;
        string? ipv4 = null;
        int? capabilitiesMask = null;
        int port = 8009;
        int totalRecords = anCount + nsCount + arCount;

        for (int i = 0; i < totalRecords; i++)
        {
            if (!SkipDnsName(packet, ref pos) || pos + 10 > packet.Length) break;
            ushort type = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(pos, 2));
            ushort rdLen = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(pos + 8, 2));
            pos += 10;
            if (pos + rdLen > packet.Length) break;

            if (type == 1 && rdLen == 4) // A record
            {
                ipv4 = new IPAddress(packet.AsSpan(pos, 4)).ToString();
            }
            else if (type == 33 && rdLen >= 6) // SRV record
            {
                port = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(pos + 4, 2));
            }
            else if (type == 16) // TXT record
            {
                int tPos = pos;
                int tEnd = pos + rdLen;
                while (tPos < tEnd)
                {
                    int len = packet[tPos++];
                    if (len <= 0 || tPos + len > tEnd) break;
                    string kv = Encoding.UTF8.GetString(packet, tPos, len);
                    tPos += len;
                    if (kv.StartsWith("fn=", StringComparison.OrdinalIgnoreCase)) friendlyName = kv[3..].Trim();
                    else if (kv.StartsWith("md=", StringComparison.OrdinalIgnoreCase)) model = kv[3..].Trim();
                    else if (kv.StartsWith("ca=", StringComparison.OrdinalIgnoreCase)
                             && int.TryParse(kv[3..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int caVal))
                    {
                        capabilitiesMask = caVal;
                    }
                }
            }
            pos += rdLen;
        }

        if (string.IsNullOrWhiteSpace(friendlyName)) return false;
        int resolvedPort = port is > 0 and <= 65535 ? port : 8009;
        if (IsAudioOnlyCastTarget(model, resolvedPort, capabilitiesMask)) return false;
        device = new MuseCastDevice(friendlyName, ipv4 ?? fallbackIp, resolvedPort, model);
        return true;
    }

    private static bool SkipDnsName(byte[] packet, ref int pos)
    {
        int guard = 0;
        while (pos < packet.Length && guard++ < 64)
        {
            byte len = packet[pos];
            if (len == 0)
            {
                pos++;
                return true;
            }
            if ((len & 0xC0) == 0xC0)
            {
                pos += 2;
                return pos <= packet.Length;
            }
            pos += 1 + len;
        }
        return false;
    }

    private static async Task DiscoverViaArpEurekaAsync(ConcurrentDictionary<string, MuseCastDevice> byIp, CancellationToken ct)
    {
        var candidateIps = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            using var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "arp",
                Arguments = "-a",
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
            });
            string output = proc is not null ? await proc.StandardOutput.ReadToEndAsync(ct).ConfigureAwait(false) : "";
            proc?.WaitForExit(1500);
            foreach (string line in output.Split('\n'))
            {
                foreach (string part in line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (IPAddress.TryParse(part, out IPAddress? ip)
                        && ip.AddressFamily == AddressFamily.InterNetwork
                        && !part.EndsWith(".255", StringComparison.Ordinal)
                        && (part.StartsWith("192.168.", StringComparison.Ordinal) || part.StartsWith("10.", StringComparison.Ordinal)))
                    {
                        candidateIps.Add(part);
                        break;
                    }
                }
            }
        }
        catch
        {
        }

        // Repli balayage du sous-réseau local : une TV sur Ethernet jamais
        // contactée par la tablette n'est pas dans son cache ARP, et sa réponse
        // mDNS peut se perdre entre le Wi-Fi et le segment filaire (cas réel :
        // « Télé du bas » (.22, Ethernet) invisible le 21/12 alors qu'elle répond
        // en unicast). On sonde donc toutes les IP du /24 de l'interface locale.
        foreach (string ip in SubnetCandidates(GetLocalIpv4ForTarget("192.168.0.1")))
        {
            candidateIps.Add(ip);
        }

        using var gate = new SemaphoreSlim(48);
        var tasks = candidateIps.Select(async ip =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                probeCts.CancelAfter(TimeSpan.FromMilliseconds(900));
                string json = await EurekaHttp.GetStringAsync($"http://{ip}:8008/setup/eureka_info?options=detail", probeCts.Token).ConfigureAwait(false);
                using JsonDocument doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("name", out JsonElement nameEl) && nameEl.ValueKind == JsonValueKind.String)
                {
                    string name = (nameEl.GetString() ?? "").Trim();
                    if (name.Length > 0)
                    {
                        MergeDiscoveredDevice(byIp, new MuseCastDevice(name, ip, 8009));
                    }
                }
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

    /// <summary>Toutes les IP du /24 d'une IPv4 locale (hors elle-même), pour le balayage eureka.</summary>
    internal static IReadOnlyList<string> SubnetCandidates(string? localIpv4)
    {
        var result = new List<string>();
        if (!IPAddress.TryParse(localIpv4, out IPAddress? ip) || ip.AddressFamily != AddressFamily.InterNetwork)
        {
            return result;
        }
        byte[] b = ip.GetAddressBytes();
        if (b[0] == 127) return result; // pas d'interface LAN réelle
        for (int i = 1; i <= 254; i++)
        {
            if (i != b[3]) result.Add($"{b[0]}.{b[1]}.{b[2]}.{i}");
        }
        return result;
    }

    internal static string GetLocalIpv4ForTarget(string targetIp)
    {
        try
        {
            using var sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            sock.Connect(targetIp, 8009);
            if (sock.LocalEndPoint is IPEndPoint ep)
            {
                return ep.Address.ToString();
            }
        }
        catch
        {
        }
        return "127.0.0.1";
    }

    private static (string Mime, string Ext) DetectImageMimeAndExt(byte[] bytes)
    {
        if (bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
            return ("image/png", "png");
        if (bytes.Length >= 12 && bytes[0] == 0x52 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x46
            && bytes[8] == 0x57 && bytes[9] == 0x45 && bytes[10] == 0x42 && bytes[11] == 0x50)
            return ("image/webp", "webp");
        return ("image/jpeg", "jpg");
    }

    internal static string NormalizeLookup(string raw)
    {
        string formD = raw.Trim().Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(formD.Length);
        bool prevSpace = true;
        foreach (char c in formD)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
            if (char.IsLetterOrDigit(c))
            {
                sb.Append(char.ToLowerInvariant(c));
                prevSpace = false;
            }
            else if (!prevSpace)
            {
                sb.Append(' ');
                prevSpace = true;
            }
        }
        return sb.ToString().Trim();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _mediaServer.Dispose();
    }

    /// <summary>
    /// Micro-serveur HTTP LAN pur `TcpListener` (port 8769, zéro UAC) qui sert temporairement les images
    /// castées aux Google TV / Chromecast sur le réseau local.
    /// </summary>
    private sealed class MuseCastMediaServer : IDisposable
    {
        private readonly int _preferredPort;
        private readonly object _lock = new();
        private readonly ConcurrentDictionary<string, (byte[] Data, string Mime, DateTime ExpiresUtc)> _items = new(StringComparer.Ordinal);
        private readonly CancellationTokenSource _cts = new();
        private TcpListener? _listener;
        private int _boundPort;
        private bool _disposed;

        public MuseCastMediaServer(int preferredPort)
        {
            _preferredPort = preferredPort;
        }

        public string HostImage(byte[] bytes, string mime, string ext, string localIp)
        {
            EnsureStarted();
            PruneExpired();
            string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
            string path = $"/cast/{token}.{ext}";
            _items[path] = (bytes, mime, DateTime.UtcNow.AddMinutes(15));
            return $"http://{localIp}:{_boundPort}{path}";
        }

        private void EnsureStarted()
        {
            lock (_lock)
            {
                if (_listener is not null || _disposed) return;
                TcpListener? l = null;
                try
                {
                    l = new TcpListener(IPAddress.Any, _preferredPort);
                    l.Start();
                }
                catch
                {
                    l = new TcpListener(IPAddress.Any, 0);
                    l.Start();
                }
                _listener = l;
                _boundPort = ((IPEndPoint)l.LocalEndpoint).Port;
                _ = Task.Run(() => AcceptLoopAsync(l, _cts.Token));
            }
        }

        private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                }
                catch
                {
                    break;
                }
                _ = Task.Run(() => HandleClientAsync(client, ct));
            }
        }

        private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
        {
            using (client)
            {
                try
                {
                    client.ReceiveTimeout = 3000;
                    client.SendTimeout = 8000;
                    await using NetworkStream ns = client.GetStream();
                    byte[] reqBuf = new byte[2048];
                    int n = await ns.ReadAsync(reqBuf, ct).ConfigureAwait(false);
                    if (n <= 0) return;

                    string reqText = Encoding.ASCII.GetString(reqBuf, 0, n);
                    string firstLine = reqText.Split('\n')[0].Trim();
                    string[] parts = firstLine.Split(' ');
                    string method = parts.Length > 0 ? parts[0].ToUpperInvariant() : "GET";
                    string rawPath = parts.Length > 1 ? parts[1].Split('?')[0] : "/";

                    if (_items.TryGetValue(rawPath, out var entry) && entry.ExpiresUtc > DateTime.UtcNow)
                    {
                        string headers =
                            $"HTTP/1.1 200 OK\r\n" +
                            $"Content-Type: {entry.Mime}\r\n" +
                            $"Content-Length: {entry.Data.Length}\r\n" +
                            $"Access-Control-Allow-Origin: *\r\n" +
                            $"Cache-Control: no-store\r\n" +
                            $"Connection: close\r\n\r\n";
                        byte[] hdrBytes = Encoding.ASCII.GetBytes(headers);
                        await ns.WriteAsync(hdrBytes, ct).ConfigureAwait(false);
                        if (method != "HEAD")
                        {
                            await ns.WriteAsync(entry.Data, ct).ConfigureAwait(false);
                        }
                    }
                    else
                    {
                        byte[] nf = Encoding.ASCII.GetBytes("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                        await ns.WriteAsync(nf, ct).ConfigureAwait(false);
                    }
                    await ns.FlushAsync(ct).ConfigureAwait(false);
                }
                catch
                {
                }
            }
        }

        private void PruneExpired()
        {
            DateTime now = DateTime.UtcNow;
            foreach (var kv in _items)
            {
                if (kv.Value.ExpiresUtc <= now) _items.TryRemove(kv.Key, out _);
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { _cts.Cancel(); } catch { }
            try { _listener?.Stop(); } catch { }
            _cts.Dispose();
        }
    }
}
