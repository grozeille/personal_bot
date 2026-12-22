using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace MuseTablet.Muse;

internal sealed record MuseSamsungSwitchResult(
    bool Ok,
    string Message,
    string? DeviceIp = null,
    int? Input = null);

/// <summary>
/// Client télécommande IP des TV Samsung (Tizen), API WebSocket
/// `samsung.remote.control` (wss://tv:8002). Premier usage = pairing :
/// la TV affiche un popup d'autorisation, l'utilisateur accepte avec sa
/// télécommande, le token reçu est stocké dans <c>samsung-frame-token.txt</c>
/// (dossier d'état MuseTablet) et réutilisé ensuite silencieusement.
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
    private readonly string _stateDirectory;
    private readonly Func<string, int, CancellationToken, Task<MuseSamsungSwitchResult>>? _switchOverride;

    public MuseSamsungTvClient(
        string? stateDirectory = null,
        Func<string, int, CancellationToken, Task<MuseSamsungSwitchResult>>? switchOverride = null)
    {
        _stateDirectory = string.IsNullOrWhiteSpace(stateDirectory)
            ? MuseCredentialStore.DefaultStateDirectory
            : stateDirectory.Trim();
        _switchOverride = switchOverride;
    }

    public string TokenPath => Path.Combine(_stateDirectory, "samsung-frame-token.txt");

    public async Task<MuseSamsungSwitchResult> SwitchInputAsync(string ipAddress, int hdmi, CancellationToken ct = default)
    {
        if (hdmi is < 1 or > 4)
        {
            return new MuseSamsungSwitchResult(false, $"Entrée HDMI invalide : {hdmi} (attendu 1 à 4).", ipAddress, hdmi);
        }
        if (_switchOverride is not null)
        {
            return await _switchOverride(ipAddress, hdmi, ct).ConfigureAwait(false);
        }

        // Voie locale Frame (launch.extsource) : vérifiée sur la TV du salon,
        // là où KEY_HDMIn ne produit aucun effet visible.
        try
        {
            MuseSamsungSwitchResult local = await SwitchViaMobileBffAsync(ipAddress, hdmi, ct).ConfigureAwait(false);
            if (local.Ok) return local;
        }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or WebSocketException or IOException or OperationCanceledException)
        {
            // Repli ci-dessous sur l'ancien canal télécommande.
            DebugLog($"MobileBFF echoue ({ex.GetType().Name}: {ex.Message}), repli telecommande.");
        }

        string? token = LoadToken();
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
                SaveToken(token);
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
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or WebSocketException or IOException or OperationCanceledException)
        {
            string hint = pairing
                ? "Vérifie que la TV est allumée et que « IP Remote » / la télécommande réseau est activée dans ses réglages, puis réessaie et accepte le popup sur la TV."
                : "Vérifie que la TV est allumée (API télécommande injoignable).";
            return new MuseSamsungSwitchResult(false, $"Basculement HDMI impossible sur {ipAddress} : {ex.Message}. {hint}", ipAddress, hdmi);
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

    private string? LoadToken()
    {
        try
        {
            return File.Exists(TokenPath) ? File.ReadAllText(TokenPath).Trim() : null;
        }
        catch
        {
            return null;
        }
    }

    private void SaveToken(string token)
    {
        try
        {
            Directory.CreateDirectory(_stateDirectory);
            File.WriteAllText(TokenPath, token.Trim());
        }
        catch
        {
        }
    }
}
