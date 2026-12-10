using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using LocalVoiceServer;
using LocalVoiceServer.Charm;
using LocalVoiceServer.Llm;
using LocalVoiceServer.Protocol;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LocalVoiceServer.Tests;

public sealed class CharmTests
{
    private sealed class RecordingAvatarBridge : ICharmAvatarBridge
    {
        public List<(bool Active, string Kind, string Priority)> Alerts { get; } = new();
        public List<(string? Avatar, string? Outfit, string? Theme)> Customizations { get; } = new();
        public List<(string Emotion, int DurationMs)> Emotions { get; } = new();

        public Task SendAlertAsync(bool active, string kind = "reminder", string priority = "normal", CancellationToken ct = default)
        {
            Alerts.Add((active, kind, priority));
            return Task.CompletedTask;
        }

        public Task SendCustomizeAsync(string? avatar, string? outfit, string? theme, CancellationToken ct = default)
        {
            Customizations.Add((avatar, outfit, theme));
            return Task.CompletedTask;
        }

        public Task SendEmotionAsync(string emotion, int durationMs = 0, CancellationToken ct = default)
        {
            Emotions.Add((emotion, durationMs));
            return Task.CompletedTask;
        }
    }

    private sealed class StubLlmClient : ILlmClient
    {
        private readonly string _reply;
        public StubLlmClient(string reply) => _reply = reply;
        public string Name => "stub";
        public Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken ct) =>
            Task.FromResult(new LlmResponse(_reply, Array.Empty<LlmToolCall>(), "stub"));
    }

    private static string CreateTempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"charm-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Theory]
    [InlineData(22, 30, "21:00", "07:30", true)]
    [InlineData(3, 15, "21:00", "07:30", true)]
    [InlineData(7, 29, "21:00", "07:30", true)]
    [InlineData(7, 30, "21:00", "07:30", false)]
    [InlineData(14, 0, "21:00", "07:30", false)]
    [InlineData(20, 59, "21:00", "07:30", false)]
    [InlineData(13, 30, "13:00", "15:00", true)]
    [InlineData(16, 0, "13:00", "15:00", false)]
    public void QuietHoursEvaluator_HandlesOvernightAndDaytimeWindows(int h, int m, string start, string end, bool expected)
    {
        Assert.Equal(expected, QuietHoursEvaluator.IsQuietTime(new TimeOnly(h, m), start, end));
    }

    [Fact]
    public void CharmTaskStore_PersistsAtomically_AndEnforcesMaxActiveTasks()
    {
        string dir = CreateTempDir();
        try
        {
            var opts = new CharmServerOptions { DataDirectory = dir, MaxActiveTasks = 2 };
            var store = new CharmTaskStore(opts);

            CharmTask t1 = store.AddTask(new CharmTask { Kind = "reminder", Title = "Sortir le gâteau", DueAtUtc = DateTime.UtcNow.AddMinutes(5) });
            CharmTask t2 = store.AddTask(new CharmTask { Kind = "web_research", Title = "Volcans", Query = "Volcan", DueAtUtc = DateTime.UtcNow });
            Assert.Throws<InvalidOperationException>(() =>
                store.AddTask(new CharmTask { Kind = "reminder", Title = "Trop de tâches" }));

            store.UpdateProfile(avatar: "robot", outfit: "crown", theme: "night");

            // Recharge depuis le disque pour valider la persistance atomique.
            var reloaded = new CharmTaskStore(opts);
            Assert.Equal(2, reloaded.ListTasks(activeOnly: true).Count);
            Assert.Equal("robot", reloaded.GetProfile().Avatar);
            Assert.Equal("crown", reloaded.GetProfile().Outfit);
            Assert.Equal("night", reloaded.GetProfile().Theme);

            CharmTask? cancelled = reloaded.CancelTask("gâteau");
            Assert.NotNull(cancelled);
            Assert.Equal(t1.Id, cancelled!.Id);
            Assert.Single(reloaded.ListTasks(activeOnly: true));
            Assert.Equal(t2.Id, reloaded.ListTasks(activeOnly: true)[0].Id);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task ApprovalManager_HandlesApproveRejectAndFailSafeTimeout()
    {
        var opts = new CharmServerOptions { ApprovalTimeoutSeconds = 30 };
        var bridge = new RecordingAvatarBridge();
        var hub = new CharmEventsHub(bridge);
        var manager = new ApprovalManager(opts, hub, bridge);

        string? lastApprovalId = null;
        hub.EventBroadcasted += json =>
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.GetProperty("type").GetString() == "approval_request")
            {
                lastApprovalId = doc.RootElement.GetProperty("id").GetString();
            }
        };

        // 1. Fail-safe timeout : sans réponse, expire et renvoie Expired (jamais Approved).
        ApprovalResult expired = await manager.RequestApprovalAsync(
            "Action sensible", "Confirmer ?", timeoutOverride: TimeSpan.FromMilliseconds(80));
        Assert.Equal(ApprovalOutcome.Expired, expired.Outcome);

        // 2. Approbation explicite via événement entrant /charm/events
        Task<ApprovalResult> pendingApprove = manager.RequestApprovalAsync(
            "Envoyer email", "Tu confirmes ?", timeoutOverride: TimeSpan.FromSeconds(5));
        await Task.Delay(30);
        Assert.NotNull(lastApprovalId);
        await hub.HandleInboundMessageAsync(
            $$"""{"type":"approval_response","id":"{{lastApprovalId}}","approved":true}""",
            CancellationToken.None);
        ApprovalResult approved = await pendingApprove;
        Assert.Equal(ApprovalOutcome.Approved, approved.Outcome);

        // 3. Refus explicite
        Task<ApprovalResult> pendingReject = manager.RequestApprovalAsync(
            "Supprimer tout", "Tu confirmes ?", timeoutOverride: TimeSpan.FromSeconds(5));
        await Task.Delay(30);
        Assert.True(manager.TryResolve(lastApprovalId!, approved: false));
        ApprovalResult rejected = await pendingReject;
        Assert.Equal(ApprovalOutcome.Rejected, rejected.Outcome);

        Assert.True(manager.RequiresApproval("webhook"));
        Assert.False(manager.RequiresApproval("safe_action"));
    }

    [Fact]
    public async Task ProactiveTaskRunner_RunsReminderResearchWeather_AndRespectsQuietHours()
    {
        string dir = CreateTempDir();
        try
        {
            var config = new VoiceServerConfig
            {
                Charm = new CharmServerOptions
                {
                    DataDirectory = dir,
                    QuietHoursStart = "21:00",
                    QuietHoursEnd = "07:30",
                },
            };
            var store = new CharmTaskStore(config.Charm);
            var bridge = new RecordingAvatarBridge();
            var hub = new CharmEventsHub(bridge);
            var broadcasted = new List<string>();
            hub.EventBroadcasted += json => broadcasted.Add(json);

            // Heure diurne (15:00) -> son actif
            var daytimeRunner = new ProactiveTaskRunner(
                store, hub, bridge, config,
                llm: new StubLlmClient("Les volcans sont des montagnes qui crachent de la lave brûlante !"),
                httpGetOverride: (url, _) =>
                {
                    if (url.Contains("geocoding-api.open-meteo.com"))
                        return Task.FromResult("""{"results":[{"name":"Lyon","latitude":45.76,"longitude":4.83}]}""");
                    if (url.Contains("api.open-meteo.com"))
                        return Task.FromResult("""{"current":{"temperature_2m":18.4,"apparent_temperature":17.9,"precipitation":0.0,"weather_code":1}}""");
                    if (url.Contains("wikipedia.org"))
                        return Task.FromResult("""{"query":{"pages":{"1":{"extract":"Un volcan est un relief terrestre ou sous-marin."}}}}""");
                    return Task.FromResult("{}");
                },
                localNowProvider: () => new DateTime(2026, 12, 10, 15, 0, 0));

            store.AddTask(new CharmTask
            {
                Kind = "reminder",
                Title = "Goûter",
                SpokenMessage = "Coucou ! Il est l'heure du goûter.",
                DueAtUtc = DateTime.UtcNow.AddSeconds(-5),
                Sound = "giggle",
            });
            store.AddTask(new CharmTask
            {
                Kind = "weather_watch",
                Title = "Météo Lyon",
                City = "Lyon",
                DueAtUtc = DateTime.UtcNow.AddSeconds(-5),
            });
            store.AddTask(new CharmTask
            {
                Kind = "web_research",
                Title = "Infos volcans",
                Query = "Volcan",
                DueAtUtc = DateTime.UtcNow.AddSeconds(-5),
            });

            int count = await daytimeRunner.ProcessDueTasksOnceAsync(DateTime.UtcNow);
            Assert.Equal(3, count);
            Assert.Equal(3, bridge.Alerts.Count(a => a.Active));

            var pings = broadcasted
                .Select(j => JsonDocument.Parse(j).RootElement)
                .Where(e => e.GetProperty("type").GetString() == "proactive_ping")
                .ToList();
            Assert.Equal(3, pings.Count);
            Assert.Contains(pings, p => p.GetProperty("kind").GetString() == "reminder" && p.GetProperty("sound").GetString() == "giggle");
            Assert.Contains(pings, p => p.GetProperty("kind").GetString() == "weather_watch" && p.GetProperty("spoken_summary").GetString()!.Contains("Lyon"));
            Assert.Contains(pings, p => p.GetProperty("kind").GetString() == "web_research" && p.GetProperty("spoken_summary").GetString()!.Contains("volcans"));

            // Heure calme (22:30) -> sound == null et auto_speak == false
            broadcasted.Clear();
            var quietRunner = new ProactiveTaskRunner(
                store, hub, bridge, config,
                localNowProvider: () => new DateTime(2026, 12, 10, 22, 30, 0));
            store.AddTask(new CharmTask
            {
                Kind = "reminder",
                Title = "Rappel nocturne",
                DueAtUtc = DateTime.UtcNow.AddSeconds(-1),
                AutoSpeak = true,
                Sound = "giggle",
            });

            int quietCount = await quietRunner.ProcessDueTasksOnceAsync(DateTime.UtcNow);
            Assert.Equal(1, quietCount);
            JsonElement quietPing = broadcasted
                .Select(j => JsonDocument.Parse(j).RootElement)
                .Single(e => e.GetProperty("type").GetString() == "proactive_ping");
            Assert.False(quietPing.GetProperty("auto_speak").GetBoolean());
            Assert.Equal(JsonValueKind.Null, quietPing.GetProperty("sound").ValueKind);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task CharmToolExecutor_ExecutesReminderResearchListCancelAndCustomize()
    {
        string dir = CreateTempDir();
        try
        {
            var opts = new CharmServerOptions { DataDirectory = dir };
            var store = new CharmTaskStore(opts);
            var bridge = new RecordingAvatarBridge();
            var hub = new CharmEventsHub(bridge);
            var approvals = new ApprovalManager(opts, hub, bridge);
            var exec = new CharmToolExecutor(store, approvals, hub, bridge);

            Assert.True(exec.IsServerTool("schedule_reminder"));
            Assert.True(exec.IsServerTool("customize_avatar"));
            Assert.False(exec.IsServerTool("set_emotion"));

            ClientToolResponse r1 = await exec.ExecuteAsync(new LlmToolCall("c1", "schedule_reminder",
                new Dictionary<string, object?> { ["title"] = "Sortir le gâteau", ["delay_minutes"] = 15 }), CancellationToken.None);
            Assert.Contains("Sortir le gâteau", r1.ResultText);

            ClientToolResponse r2 = await exec.ExecuteAsync(new LlmToolCall("c2", "list_tasks",
                new Dictionary<string, object?>()), CancellationToken.None);
            Assert.Contains("Sortir le gâteau", r2.ResultText);

            ClientToolResponse r3 = await exec.ExecuteAsync(new LlmToolCall("c3", "customize_avatar",
                new Dictionary<string, object?> { ["avatar"] = "robot", ["outfit"] = "cap_red" }), CancellationToken.None);
            Assert.Contains("robot", r3.ResultText);
            Assert.Contains("cap_red", r3.ResultText);
            Assert.Single(bridge.Customizations);

            ClientToolResponse r4 = await exec.ExecuteAsync(new LlmToolCall("c4", "cancel_task",
                new Dictionary<string, object?> { ["id_or_title"] = "gâteau" }), CancellationToken.None);
            Assert.Contains("annulée", r4.ResultText);
            Assert.Empty(store.ListTasks(activeOnly: true));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task CharmEndpoints_RestAndWebSocketEvents_WorkEndToEnd()
    {
        string dir = CreateTempDir();
        int port = FindFreeTcpPort();
        var config = new VoiceServerConfig
        {
            Server = new ServerOptions { Host = "127.0.0.1", Port = port },
            Vad = new VadOptions { Provider = "energy" },
            Stt = new SttOptions { Provider = "windows" },
            Tts = new TtsOptions { Provider = "windows" },
            Charm = new CharmServerOptions
            {
                DataDirectory = dir,
                AvatarControlHost = "",
                AvatarControlPort = 0,
                ApprovalTimeoutSeconds = 5,
            },
        };

        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
        VoiceServerHost.ConfigureServices(builder.Services, config);
        await using WebApplication app = builder.Build();
        VoiceServerHost.ConfigurePipeline(app, config);
        await app.StartAsync();

        try
        {
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

            // 1. REST /charm/tasks (POST -> GET -> DELETE)
            HttpResponseMessage createResp = await http.PostAsJsonAsync("/charm/tasks", new
            {
                kind = "reminder",
                title = "Prendre le cartable",
                delay_minutes = 10,
                spoken_message = "N'oublie pas ton cartable !",
            });
            Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
            using JsonDocument createdDoc = JsonDocument.Parse(await createResp.Content.ReadAsStringAsync());
            string taskId = createdDoc.RootElement.GetProperty("id").GetString()!;

            string listJson = await http.GetStringAsync("/charm/tasks?activeOnly=true");
            Assert.Contains(taskId, listJson);

            // 2. WebSocket /charm/events : réception ping proactif + ping_ack
            using var ws = new ClientWebSocket();
            await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/charm/events"), CancellationToken.None);

            HttpResponseMessage pingResp = await http.PostAsJsonAsync("/charm/ping/test", new
            {
                title = "Test Ping",
                spoken_summary = "Bonjour de Muse Charm !",
            });
            Assert.Equal(HttpStatusCode.OK, pingResp.StatusCode);

            string wsMessage = await ReceiveTextMessageAsync(ws, TimeSpan.FromSeconds(3));
            using JsonDocument wsDoc = JsonDocument.Parse(wsMessage);
            Assert.Equal("proactive_ping", wsDoc.RootElement.GetProperty("type").GetString());
            Assert.Equal("Test Ping", wsDoc.RootElement.GetProperty("title").GetString());

            // 3. Approbation temps réel via /charm/events
            ApprovalManager approvalMgr = app.Services.GetRequiredService<ApprovalManager>();
            Task<ApprovalResult> approvalTask = approvalMgr.RequestApprovalAsync(
                "Confirmation test", "Valider l'action ?", timeoutOverride: TimeSpan.FromSeconds(5));

            string aprMsg = await ReceiveTextMessageAsync(ws, TimeSpan.FromSeconds(3));
            using JsonDocument aprDoc = JsonDocument.Parse(aprMsg);
            Assert.Equal("approval_request", aprDoc.RootElement.GetProperty("type").GetString());
            string aprId = aprDoc.RootElement.GetProperty("id").GetString()!;

            byte[] replyBytes = Encoding.UTF8.GetBytes($$"""{"type":"approval_response","id":"{{aprId}}","approved":true}""");
            await ws.SendAsync(replyBytes, WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None);

            ApprovalResult aprRes = await approvalTask;
            Assert.Equal(ApprovalOutcome.Approved, aprRes.Outcome);

            // 4. Nettoyage DELETE /charm/tasks/{id}
            HttpResponseMessage delResp = await http.DeleteAsync($"/charm/tasks/{taskId}");
            Assert.Equal(HttpStatusCode.OK, delResp.StatusCode);
        }
        finally
        {
            await app.StopAsync();
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private static int FindFreeTcpPort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private static async Task<string> ReceiveTextMessageAsync(ClientWebSocket ws, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        var buf = new byte[4096];
        using var ms = new MemoryStream();
        WebSocketReceiveResult res;
        do
        {
            res = await ws.ReceiveAsync(buf, cts.Token);
            ms.Write(buf, 0, res.Count);
        }
        while (!res.EndOfMessage);
        return Encoding.UTF8.GetString(ms.ToArray());
    }
}
