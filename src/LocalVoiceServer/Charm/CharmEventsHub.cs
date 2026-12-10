using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace LocalVoiceServer.Charm;

/// <summary>
/// Bus WebSocket bidirectionnel /charm/events :
/// - Serveur -> Tablette : proactive_ping, approval_request, avatar_state, tasks_updated
/// - Tablette -> Serveur : ping_ack, approval_response, context_update.
/// </summary>
public sealed class CharmEventsHub
{
    private readonly ConcurrentDictionary<string, (WebSocket Socket, SemaphoreSlim SendLock)> _clients = new();
    private readonly ICharmAvatarBridge _avatarBridge;
    private readonly ILogger<CharmEventsHub>? _logger;
    private CharmTabletContext? _lastContext;

    public int ConnectedClients => _clients.Count;
    public CharmTabletContext? LastTabletContext => _lastContext;

    public event Action<string, string>? PingAcknowledged;       // (id, action)
    public event Action<string, bool>? ApprovalResponded;        // (id, approved)
    public event Action<CharmTabletContext>? ContextUpdated;
    public event Action<string>? EventBroadcasted;               // pour tests sans WebSocket réel

    public CharmEventsHub(ICharmAvatarBridge avatarBridge, ILogger<CharmEventsHub>? logger = null)
    {
        _avatarBridge = avatarBridge;
        _logger = logger;
    }

    public async Task HandleConnectionAsync(WebSocket socket, CancellationToken ct)
    {
        string id = Guid.NewGuid().ToString("N")[..8];
        var sendLock = new SemaphoreSlim(1, 1);
        _clients[id] = (socket, sendLock);
        _logger?.LogInformation("CharmEvents : client {Id} connecté (total={Count}).", id, _clients.Count);

        try
        {
            var buffer = new byte[4096];
            using var ms = new MemoryStream();
            while (socket.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                ms.SetLength(0);
                WebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(buffer, ct).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        return;
                    }
                    ms.Write(buffer, 0, result.Count);
                }
                while (!result.EndOfMessage);

                if (result.MessageType == WebSocketMessageType.Text)
                {
                    string json = Encoding.UTF8.GetString(ms.ToArray());
                    await HandleInboundMessageAsync(json, ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (WebSocketException ex)
        {
            _logger?.LogInformation("CharmEvents : client {Id} déconnecté ({Msg}).", id, ex.Message);
        }
        finally
        {
            _clients.TryRemove(id, out _);
            sendLock.Dispose();
            if (socket.State == WebSocketState.Open)
            {
                try
                {
                    await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                }
            }
            _logger?.LogInformation("CharmEvents : client {Id} retiré (reste={Count}).", id, _clients.Count);
        }
    }

    public Task BroadcastProactivePingAsync(
        string id,
        string kind,
        string title,
        string spokenSummary,
        string emotion,
        string? sound,
        bool autoSpeak,
        CancellationToken ct = default)
    {
        string json = JsonSerializer.Serialize(new
        {
            type = "proactive_ping",
            id,
            kind,
            title,
            spoken_summary = spokenSummary,
            emotion,
            sound,
            auto_speak = autoSpeak,
        });
        return BroadcastJsonAsync(json, ct);
    }

    public Task BroadcastApprovalRequestAsync(
        string id,
        string title,
        string summary,
        int timeoutSec,
        CancellationToken ct = default)
    {
        string json = JsonSerializer.Serialize(new
        {
            type = "approval_request",
            id,
            title,
            summary,
            timeout_sec = timeoutSec,
        });
        return BroadcastJsonAsync(json, ct);
    }

    public Task BroadcastAvatarStateAsync(string emotion, bool speaking, double rms, CancellationToken ct = default)
    {
        string json = JsonSerializer.Serialize(new
        {
            type = "avatar_state",
            emotion,
            speaking,
            rms = Math.Round(Math.Clamp(rms, 0.0, 1.0), 3),
        });
        return BroadcastJsonAsync(json, ct);
    }

    public Task BroadcastTasksUpdatedAsync(IReadOnlyList<CharmTask> tasks, CancellationToken ct = default)
    {
        string json = JsonSerializer.Serialize(new
        {
            type = "tasks_updated",
            tasks = tasks.Select(t => new
            {
                id = t.Id,
                kind = t.Kind,
                title = t.Title,
                status = t.Status,
                due_at_utc = t.DueAtUtc.ToString("O"),
            }).ToArray(),
        });
        return BroadcastJsonAsync(json, ct);
    }

    public async Task BroadcastJsonAsync(string json, CancellationToken ct = default)
    {
        EventBroadcasted?.Invoke(json);
        byte[] bytes = Encoding.UTF8.GetBytes(json);
        foreach (KeyValuePair<string, (WebSocket Socket, SemaphoreSlim SendLock)> kv in _clients.ToArray())
        {
            if (kv.Value.Socket.State != WebSocketState.Open)
            {
                continue;
            }
            try
            {
                await kv.Value.SendLock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    await kv.Value.Socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, ct).ConfigureAwait(false);
                }
                finally
                {
                    kv.Value.SendLock.Release();
                }
            }
            catch
            {
            }
        }
    }

    internal async Task HandleInboundMessageAsync(string json, CancellationToken ct)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            string type = root.TryGetProperty("type", out JsonElement t) ? (t.GetString() ?? "").Trim().ToLowerInvariant() : "";
            switch (type)
            {
                case "ping_ack":
                {
                    string id = root.TryGetProperty("id", out JsonElement idEl) ? idEl.GetString() ?? "" : "";
                    string action = root.TryGetProperty("action", out JsonElement acEl) ? acEl.GetString() ?? "opened" : "opened";
                    _logger?.LogInformation("CharmEvents : ping_ack id={Id} action={Action}", id, action);
                    PingAcknowledged?.Invoke(id, action);
                    await _avatarBridge.SendAlertAsync(active: false, ct: ct).ConfigureAwait(false);
                    break;
                }
                case "approval_response":
                {
                    string id = root.TryGetProperty("id", out JsonElement idEl) ? idEl.GetString() ?? "" : "";
                    bool approved = root.TryGetProperty("approved", out JsonElement apEl) && apEl.ValueKind == JsonValueKind.True;
                    _logger?.LogInformation("CharmEvents : approval_response id={Id} approved={Approved}", id, approved);
                    ApprovalResponded?.Invoke(id, approved);
                    break;
                }
                case "context_update":
                {
                    int pct = root.TryGetProperty("battery_pct", out JsonElement bEl) && bEl.TryGetInt32(out int v) ? Math.Clamp(v, 0, 100) : 100;
                    bool plugged = root.TryGetProperty("plugged", out JsonElement pEl) && pEl.ValueKind == JsonValueKind.True;
                    string state = root.TryGetProperty("ambient_state", out JsonElement sEl) ? sEl.GetString() ?? "awake" : "awake";
                    var ctx = new CharmTabletContext(pct, plugged, state, DateTime.UtcNow);
                    _lastContext = ctx;
                    ContextUpdated?.Invoke(ctx);
                    break;
                }
            }
        }
        catch (JsonException)
        {
        }
    }
}
