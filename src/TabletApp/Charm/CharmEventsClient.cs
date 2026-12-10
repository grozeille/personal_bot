using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace TabletApp.Charm;

/// <summary>
/// Client WebSocket (/charm/events) + REST (/charm/*) vers LocalVoiceServer :
/// reçoit les pings proactifs, demandes d'approbation ✗ / ✓ et mises à jour de tâches,
/// renvoie ping_ack, approval_response et context_update.
/// </summary>
internal sealed class CharmEventsClient : IDisposable
{
    private readonly CharmOptions _options;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(5) };
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly CancellationTokenSource _cts = new();

    private ClientWebSocket? _socket;
    private Task? _worker;
    private volatile bool _connected;
    private bool _disposed;

    public bool IsConnected => _connected;

    public event Action<bool>? ConnectionChanged;
    public event Action<CharmProactivePing>? ProactivePingReceived;
    public event Action<CharmApprovalRequest>? ApprovalRequestReceived;
    public event Action<string, bool, double>? AvatarStateReceived;
    public event Action<IReadOnlyList<CharmTaskCard>>? TasksUpdated;

    public CharmEventsClient(CharmOptions options)
    {
        _options = options;
    }

    public void Start()
    {
        if (_worker is not null || _disposed || string.IsNullOrWhiteSpace(_options.EventsUrl))
        {
            return;
        }
        _worker = Task.Run(() => RunLoopAsync(_cts.Token));
    }

    public Task SendPingAckAsync(string id, string action = "opened") =>
        SendJsonAsync(JsonSerializer.Serialize(new { type = "ping_ack", id, action }));

    public Task SendApprovalResponseAsync(string id, bool approved) =>
        SendJsonAsync(JsonSerializer.Serialize(new { type = "approval_response", id, approved }));

    public Task SendContextUpdateAsync(int batteryPct, bool plugged, string ambientState) =>
        SendJsonAsync(JsonSerializer.Serialize(new
        {
            type = "context_update",
            battery_pct = Math.Clamp(batteryPct, 0, 100),
            plugged,
            ambient_state = ambientState,
        }));

    public async Task<IReadOnlyList<CharmTaskCard>> FetchTasksAsync(CancellationToken ct = default)
    {
        try
        {
            string json = await _http.GetStringAsync($"{_options.RestBaseUrl}/charm/tasks?activeOnly=true", ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("tasks", out JsonElement arr) || arr.ValueKind != JsonValueKind.Array)
            {
                return Array.Empty<CharmTaskCard>();
            }
            return ParseTaskCards(arr);
        }
        catch
        {
            return Array.Empty<CharmTaskCard>();
        }
    }

    public async Task<bool> CancelTaskAsync(string id, CancellationToken ct = default)
    {
        try
        {
            using HttpResponseMessage resp = await _http.DeleteAsync(
                $"{_options.RestBaseUrl}/charm/tasks/{Uri.EscapeDataString(id)}", ct).ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    public async Task UpdateProfileAsync(string? avatar = null, string? outfit = null, string? theme = null, CancellationToken ct = default)
    {
        try
        {
            string body = JsonSerializer.Serialize(new { avatar, outfit, theme });
            using var content = new StringContent(body, Encoding.UTF8, "application/json");
            using var _ = await _http.PostAsync($"{_options.RestBaseUrl}/charm/profile", content, ct).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    public async Task<bool> TriggerTestPingAsync(CancellationToken ct = default)
    {
        try
        {
            using var content = new StringContent("{}", Encoding.UTF8, "application/json");
            using HttpResponseMessage resp = await _http.PostAsync($"{_options.RestBaseUrl}/charm/ping/test", content, ct).ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    private async Task SendJsonAsync(string json)
    {
        ClientWebSocket? ws = _socket;
        if (ws is null || ws.State != WebSocketState.Open || _disposed)
        {
            return;
        }
        byte[] bytes = Encoding.UTF8.GetBytes(json);
        try
        {
            await _sendLock.WaitAsync(_cts.Token).ConfigureAwait(false);
            try
            {
                if (ws.State == WebSocketState.Open)
                {
                    await ws.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, _cts.Token).ConfigureAwait(false);
                }
            }
            finally
            {
                _sendLock.Release();
            }
        }
        catch
        {
        }
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        var buffer = new byte[8192];
        while (!ct.IsCancellationRequested)
        {
            using var ws = new ClientWebSocket();
            try
            {
                using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                connectCts.CancelAfter(TimeSpan.FromSeconds(3));
                await ws.ConnectAsync(new Uri(_options.EventsUrl), connectCts.Token).ConfigureAwait(false);
                _socket = ws;
                SetConnected(true);

                // Synchronise immédiatement les tâches actives dès connexion.
                IReadOnlyList<CharmTaskCard> initial = await FetchTasksAsync(ct).ConfigureAwait(false);
                TasksUpdated?.Invoke(initial);

                using var ms = new MemoryStream();
                while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
                {
                    ms.SetLength(0);
                    WebSocketReceiveResult res;
                    do
                    {
                        res = await ws.ReceiveAsync(buffer, ct).ConfigureAwait(false);
                        if (res.MessageType == WebSocketMessageType.Close)
                        {
                            break;
                        }
                        ms.Write(buffer, 0, res.Count);
                    }
                    while (!res.EndOfMessage);

                    if (res.MessageType == WebSocketMessageType.Close)
                    {
                        break;
                    }
                    if (res.MessageType == WebSocketMessageType.Text)
                    {
                        HandleInboundJson(Encoding.UTF8.GetString(ms.ToArray()));
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch
            {
            }
            finally
            {
                _socket = null;
                SetConnected(false);
            }

            try
            {
                await Task.Delay(2500, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    internal void HandleInboundJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            string type = root.TryGetProperty("type", out JsonElement tEl) ? (tEl.GetString() ?? "").Trim().ToLowerInvariant() : "";
            switch (type)
            {
                case "proactive_ping":
                {
                    var ping = new CharmProactivePing(
                        Id: ReadStr(root, "id", $"evt_{Guid.NewGuid():N}"[..10]),
                        Kind: ReadStr(root, "kind", "reminder"),
                        Title: ReadStr(root, "title", "Rappel"),
                        SpokenSummary: ReadStr(root, "spoken_summary", ""),
                        Emotion: ReadStr(root, "emotion", "happy"),
                        Sound: root.TryGetProperty("sound", out JsonElement sEl) && sEl.ValueKind == JsonValueKind.String ? sEl.GetString() : null,
                        AutoSpeak: root.TryGetProperty("auto_speak", out JsonElement aEl) && aEl.ValueKind == JsonValueKind.True,
                        ReceivedAtUtc: DateTime.UtcNow);
                    ProactivePingReceived?.Invoke(ping);
                    break;
                }
                case "approval_request":
                {
                    int timeout = root.TryGetProperty("timeout_sec", out JsonElement toEl) && toEl.TryGetInt32(out int sec)
                        ? Math.Clamp(sec, 5, 120)
                        : 30;
                    var req = new CharmApprovalRequest(
                        Id: ReadStr(root, "id", $"apr_{Guid.NewGuid():N}"[..10]),
                        Title: ReadStr(root, "title", "Confirmation demandée"),
                        Summary: ReadStr(root, "summary", ""),
                        TimeoutSeconds: timeout,
                        ReceivedAtUtc: DateTime.UtcNow);
                    ApprovalRequestReceived?.Invoke(req);
                    break;
                }
                case "avatar_state":
                {
                    string emotion = ReadStr(root, "emotion", "neutral");
                    bool speaking = root.TryGetProperty("speaking", out JsonElement spEl) && spEl.ValueKind == JsonValueKind.True;
                    double rms = root.TryGetProperty("rms", out JsonElement rEl) && rEl.TryGetDouble(out double v) ? v : 0.0;
                    AvatarStateReceived?.Invoke(emotion, speaking, rms);
                    break;
                }
                case "tasks_updated":
                {
                    if (root.TryGetProperty("tasks", out JsonElement arr) && arr.ValueKind == JsonValueKind.Array)
                    {
                        TasksUpdated?.Invoke(ParseTaskCards(arr));
                    }
                    break;
                }
            }
        }
        catch (JsonException)
        {
        }
    }

    private static IReadOnlyList<CharmTaskCard> ParseTaskCards(JsonElement array)
    {
        var list = new List<CharmTaskCard>();
        foreach (JsonElement el in array.EnumerateArray())
        {
            string id = ReadStr(el, "id", "");
            string kind = ReadStr(el, "kind", "reminder");
            string title = ReadStr(el, "title", "Tâche");
            string status = ReadStr(el, "status", "pending");
            string? dueIso = el.TryGetProperty("due_at_utc", out JsonElement d1) ? d1.GetString()
                : (el.TryGetProperty("dueAtUtc", out JsonElement d2) ? d2.GetString() : null);
            string? dueLabel = null;
            if (!string.IsNullOrWhiteSpace(dueIso) && DateTimeOffset.TryParse(dueIso, out DateTimeOffset dto))
            {
                dueLabel = dto.ToLocalTime().ToString("HH'h'mm");
            }
            list.Add(new CharmTaskCard(id, kind, title, status, dueLabel));
        }
        return list;
    }

    private static string ReadStr(JsonElement obj, string key, string fallback) =>
        obj.TryGetProperty(key, out JsonElement el) && el.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(el.GetString())
            ? el.GetString()!.Trim()
            : fallback;

    private void SetConnected(bool value)
    {
        if (_connected != value)
        {
            _connected = value;
            ConnectionChanged?.Invoke(value);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        try { _cts.Cancel(); } catch { }
        try { _worker?.Wait(800); } catch { }
        _http.Dispose();
        _sendLock.Dispose();
        _cts.Dispose();
    }
}
