using System.Text.Json;
using TabletApp.AI;
using TabletApp.Charm;
using Xunit;

namespace TabletApp.Tests;

public sealed class CharmTests
{
    [Fact]
    public void CharmProtocol_BuildsValidJsonMessages_AndParsesAck()
    {
        using var hello = JsonDocument.Parse(CharmProtocol.BuildHello("tablet", "192.168.0.34", 9061, 960, 600, 60));
        Assert.Equal("hello", hello.RootElement.GetProperty("type").GetString());
        Assert.Equal("192.168.0.34", hello.RootElement.GetProperty("video_ip").GetString());
        Assert.Equal(9061, hello.RootElement.GetProperty("video_port").GetInt32());
        Assert.Equal(960, hello.RootElement.GetProperty("width").GetInt32());

        using var speech = JsonDocument.Parse(CharmProtocol.BuildSpeech(true, 1.75));
        Assert.Equal("speech", speech.RootElement.GetProperty("type").GetString());
        Assert.True(speech.RootElement.GetProperty("speaking").GetBoolean());
        Assert.Equal(1.0, speech.RootElement.GetProperty("rms").GetDouble(), 3);

        using var touch = JsonDocument.Parse(CharmProtocol.BuildTouch("pet", 0.52, 0.38));
        Assert.Equal("touch", touch.RootElement.GetProperty("type").GetString());
        Assert.Equal("pet", touch.RootElement.GetProperty("gesture").GetString());

        using var shake = JsonDocument.Parse(CharmProtocol.BuildShake(1.85));
        Assert.Equal("sensor", shake.RootElement.GetProperty("type").GetString());
        Assert.Equal("shake", shake.RootElement.GetProperty("event").GetString());

        using var custom = JsonDocument.Parse(CharmProtocol.BuildCustomize("robot", "cap_red", "night"));
        Assert.Equal("customize", custom.RootElement.GetProperty("type").GetString());
        Assert.Equal("robot", custom.RootElement.GetProperty("avatar").GetString());
        Assert.Equal("cap_red", custom.RootElement.GetProperty("outfit").GetString());
        Assert.Equal("night", custom.RootElement.GetProperty("theme").GetString());

        using var sleep = JsonDocument.Parse(CharmProtocol.BuildSleepMode(true));
        Assert.Equal("sleep_mode", sleep.RootElement.GetProperty("type").GetString());
        Assert.True(sleep.RootElement.GetProperty("sleeping").GetBoolean());

        string ackJson = """{"type":"ack","ok":true,"streaming":true,"fps":60,"avatar":"squirtle","outfit":"crown","theme":"day","emotion":"happy","sleeping":false}""";
        Assert.True(CharmProtocol.TryParseAck(ackJson, out CharmAck ack));
        Assert.True(ack.Ok);
        Assert.True(ack.Streaming);
        Assert.Equal(60, ack.Fps);
        Assert.Equal("squirtle", ack.Avatar);
        Assert.Equal("crown", ack.Outfit);
        Assert.False(ack.Sleeping);

        Assert.False(CharmProtocol.TryParseAck("not-json", out _));
        Assert.False(CharmProtocol.TryParseAck("""{"type":"other"}""", out _));
    }

    [Fact]
    public void FallbackWatchdog_SwitchesBetween3DAnd2D_On3SecondTimeout()
    {
        var watchdog = new CharmFallbackWatchdog(TimeSpan.FromSeconds(3));
        var transitions = new List<CharmRenderMode>();
        watchdog.ModeChanged += m => transitions.Add(m);

        // Démarre en repli 2D tant qu'aucune frame n'est reçue.
        Assert.Equal(CharmRenderMode.Fallback2D, watchdog.Mode);
        Assert.Equal(CharmRenderMode.Fallback2D, watchdog.Update(TimeSpan.FromSeconds(1), false, null, false));

        // Frame fraîche reçue -> bascule en 3D.
        Assert.Equal(CharmRenderMode.Stream3D, watchdog.Update(TimeSpan.FromSeconds(2), true, TimeSpan.FromMilliseconds(16), true));

        // Frame vieille de 2.5 s (< 3 s) -> reste en 3D.
        Assert.Equal(CharmRenderMode.Stream3D, watchdog.Update(TimeSpan.FromSeconds(4.5), true, TimeSpan.FromSeconds(2.5), true));

        // Frame vieille de 3.2 s (> 3 s) -> bascule silencieuse en 2D SkiaSharp.
        Assert.Equal(CharmRenderMode.Fallback2D, watchdog.Update(TimeSpan.FromSeconds(5.2), true, TimeSpan.FromSeconds(3.2), false));

        // Serveur relancé et nouvelle frame fraîche -> reprend en 3D immédiatement.
        Assert.Equal(CharmRenderMode.Stream3D, watchdog.Update(TimeSpan.FromSeconds(10), true, TimeSpan.FromMilliseconds(10), true));

        Assert.Equal(new[] { CharmRenderMode.Stream3D, CharmRenderMode.Fallback2D, CharmRenderMode.Stream3D }, transitions);
    }

    [Fact]
    public void TouchGestureClassifier_DetectsTapPetTickleAndSwipes()
    {
        var clf = new TouchGestureClassifier();
        const int w = 1280;
        const int h = 800;

        // 1. Tap court (< 250 ms, < 25 px)
        clf.OnPointerDown(640, 400, TimeSpan.FromMilliseconds(100));
        TouchGestureResult tap = clf.OnPointerUp(645, 404, w, h, TimeSpan.FromMilliseconds(210));
        Assert.Equal(TouchGestureKind.Tap, tap.Kind);
        Assert.InRange(tap.NormX, 0.45, 0.55);

        // 2. Tapotage rapide (3 taps en < 900 ms) -> Tickle au 3e tap
        clf.Reset();
        clf.OnPointerDown(600, 400, TimeSpan.FromMilliseconds(1000));
        Assert.Equal(TouchGestureKind.Tap, clf.OnPointerUp(602, 401, w, h, TimeSpan.FromMilliseconds(1080)).Kind);
        clf.OnPointerDown(610, 405, TimeSpan.FromMilliseconds(1220));
        Assert.Equal(TouchGestureKind.Tap, clf.OnPointerUp(612, 406, w, h, TimeSpan.FromMilliseconds(1300)).Kind);
        clf.OnPointerDown(605, 402, TimeSpan.FromMilliseconds(1450));
        Assert.Equal(TouchGestureKind.Tickle, clf.OnPointerUp(607, 403, w, h, TimeSpan.FromMilliseconds(1520)).Kind);

        // 3. Caresse (Pet) : glissement doux > 80 px à vitesse modérée
        clf.Reset();
        clf.OnPointerDown(500, 350, TimeSpan.FromMilliseconds(2000));
        clf.OnPointerMove(560, 355, w, h, TimeSpan.FromMilliseconds(2150));
        clf.OnPointerMove(620, 360, w, h, TimeSpan.FromMilliseconds(2300));
        TouchGestureResult pet = clf.OnPointerUp(650, 360, w, h, TimeSpan.FromMilliseconds(2450));
        Assert.Equal(TouchGestureKind.Pet, pet.Kind);

        // 4. Swipe depuis le bord droit
        clf.Reset();
        clf.OnPointerDown(1265, 400, TimeSpan.FromMilliseconds(3000));
        TouchGestureResult rightSwipe = clf.OnPointerMove(1150, 405, w, h, TimeSpan.FromMilliseconds(3120));
        Assert.Equal(TouchGestureKind.SwipeFromRightEdge, rightSwipe.Kind);

        // 5. Swipe vers le bas (photo rapide)
        clf.Reset();
        clf.OnPointerDown(640, 200, TimeSpan.FromMilliseconds(4000));
        TouchGestureResult downSwipe = clf.OnPointerMove(645, 360, w, h, TimeSpan.FromMilliseconds(4150));
        Assert.Equal(TouchGestureKind.SwipeDown, downSwipe.Kind);
    }

    [Fact]
    public void ShakeDetector_TriggersAfter3HighGSamplesAndHonorsCooldown()
    {
        var detector = new ShakeDetector(thresholdG: 1.35, requiredSamples: 3,
            window: TimeSpan.FromMilliseconds(400), cooldown: TimeSpan.FromSeconds(2));

        // Initialisation gravité au repos (0, 0, -1 G)
        Assert.False(detector.Feed(0.0, 0.0, -1.0, TimeSpan.FromMilliseconds(0), out _));
        Assert.False(detector.Feed(0.02, -0.01, -0.99, TimeSpan.FromMilliseconds(50), out _));

        // 3 pics de secousse en < 400 ms -> déclenche au 3e
        Assert.False(detector.Feed(2.2, 0.3, -1.0, TimeSpan.FromMilliseconds(100), out _));
        Assert.False(detector.Feed(-2.4, -0.2, -1.0, TimeSpan.FromMilliseconds(150), out _));
        Assert.True(detector.Feed(2.5, 0.4, -1.0, TimeSpan.FromMilliseconds(200), out double intensity));
        Assert.True(intensity > 1.35);

        // Pendant le cooldown de 2 s -> ne re-déclenche pas
        Assert.False(detector.Feed(-2.5, 0.0, -1.0, TimeSpan.FromMilliseconds(300), out _));
        Assert.False(detector.Feed(2.5, 0.0, -1.0, TimeSpan.FromMilliseconds(350), out _));
        Assert.False(detector.Feed(-2.5, 0.0, -1.0, TimeSpan.FromMilliseconds(400), out _));

        // Après 2 s de cooldown -> peut re-déclencher
        Assert.False(detector.Feed(2.5, 0.0, -1.0, TimeSpan.FromMilliseconds(2300), out _));
        Assert.False(detector.Feed(-2.5, 0.0, -1.0, TimeSpan.FromMilliseconds(2350), out _));
        Assert.True(detector.Feed(2.6, 0.0, -1.0, TimeSpan.FromMilliseconds(2400), out _));
    }

    [Fact]
    public void CharmOverlayPainter_HitTestsApprovalBellAndDrawer()
    {
        var state = new CharmOverlayState();
        const int w = 1280;
        const int h = 800;

        // 1. Approbation active -> ✗ gauche / ✓ droite
        state.SetActiveApproval(new CharmApprovalRequest("apr_1", "Confirmer ?", "Envoyer le mail ?", 30, DateTime.UtcNow));
        (var rej, var ok) = CharmOverlayPainter.ApprovalButtonRects(w, h);
        Assert.Equal(CharmOverlayHitKind.ApprovalReject, CharmOverlayPainter.HitTest(state, rej.MidX, rej.MidY, w, h).Kind);
        Assert.Equal(CharmOverlayHitKind.ApprovalConfirm, CharmOverlayPainter.HitTest(state, ok.MidX, ok.MidY, w, h).Kind);
        Assert.Equal(CharmOverlayHitKind.None, CharmOverlayPainter.HitTest(state, 10, 10, w, h).Kind);

        // 2. Cloche proactive
        state.SetActiveApproval(null);
        state.SetPendingPing(new CharmProactivePing("evt_1", "reminder", "Goûter", "C'est l'heure", "happy", "giggle", false, DateTime.UtcNow));
        var bell = CharmOverlayPainter.BellRect(w, hasUpdateIcon: false);
        Assert.Equal(CharmOverlayHitKind.BellBadge, CharmOverlayPainter.HitTest(state, bell.MidX, bell.MidY, w, h).Kind);

        // 3. Bouton caméra en conversation
        state.SetPendingPing(null);
        state.SetInConversation(true);
        var cam = CharmOverlayPainter.CameraButtonRect(w, h);
        Assert.Equal(CharmOverlayHitKind.QuickPhotoButton, CharmOverlayPainter.HitTest(state, cam.MidX, cam.MidY, w, h).Kind);
    }

    [Fact]
    public void CharmOptions_LoadsFromJson_AndSupportsCliOverrides()
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"charm-opts-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(tmp, """
            {
              "Charm": {
                "Enabled": true,
                "ServerHost": "192.168.0.42",
                "AvatarControlPort": 9060,
                "AvatarVideoPort": 9061,
                "StreamWidth": 960,
                "StreamHeight": 600,
                "FallbackTimeoutSeconds": 4,
                "ShakeThresholdG": 1.4
              }
            }
            """);

            CharmOptions loaded = CharmOptions.Load(tmp);
            Assert.True(loaded.Enabled);
            Assert.Equal("192.168.0.42", loaded.ServerHost);
            Assert.Equal(4, loaded.FallbackTimeoutSeconds);
            Assert.Equal(1.4, loaded.ShakeThresholdG, 2);

            CharmOptions loopback = CharmOptions.Load(tmp, cliHostOverride: "127.0.0.1");
            Assert.Equal("127.0.0.1", loopback.ServerHost);
            Assert.Equal("ws://127.0.0.1:8765/charm/events", loopback.EventsUrl);

            CharmOptions disabled = CharmOptions.Load(tmp, cliDisabled: true);
            Assert.False(disabled.Enabled);
        }
        finally
        {
            File.Delete(tmp);
        }
    }

    [Fact]
    public void MpegTsDemuxer_ReassemblesPesAccessUnit()
    {
        var demuxer = new MpegTsDemuxer();
        byte[]? emitted = null;
        demuxer.AccessUnitReady += au => emitted = au.ToArray();

        // Construit 1 paquet TS de 188 octets avec payloadStart=1, PID=0x100, en-tête PES vidéo 0xE0 + NAL Annex-B
        byte[] pkt = new byte[MpegTsDemuxer.PacketSize];
        pkt[0] = 0x47;
        pkt[1] = 0x41; // payloadStart=1, PID high = 0x01
        pkt[2] = 0x00; // PID = 0x0100
        pkt[3] = 0x10; // payload only, cc=0
        // PES header (9 bytes)
        pkt[4] = 0x00; pkt[5] = 0x00; pkt[6] = 0x01; pkt[7] = 0xE0;
        pkt[8] = 0x00; pkt[9] = 0x00; pkt[10] = 0x80; pkt[11] = 0x00; pkt[12] = 0x00;
        // H.264 Annex-B start code + SPS
        pkt[13] = 0x00; pkt[14] = 0x00; pkt[15] = 0x00; pkt[16] = 0x01; pkt[17] = 0x67;

        demuxer.Feed(pkt);
        demuxer.Flush();

        Assert.Equal(0x0100, demuxer.VideoPid);
        Assert.Equal(1, demuxer.AccessUnitsEmitted);
        Assert.NotNull(emitted);
        Assert.Equal(0x67, emitted![4]);
    }

    [Fact]
    public void LiveSession_ComputeNormalizedRms_ReturnsExpectedRange()
    {
        byte[] silence = new byte[480];
        Assert.Equal(0.0, LiveSession.ComputeNormalizedRms(silence));

        byte[] loud = new byte[480];
        for (int i = 0; i < loud.Length; i += 2)
        {
            short sample = 8000;
            loud[i] = (byte)(sample & 0xFF);
            loud[i + 1] = (byte)((sample >> 8) & 0xFF);
        }
        double rms = LiveSession.ComputeNormalizedRms(loud);
        Assert.InRange(rms, 0.5, 1.0);
    }

    [Fact]
    public void CharmEventsClient_ParsesInboundServerEvents()
    {
        using var client = new CharmEventsClient(CharmOptions.Default);
        CharmProactivePing? receivedPing = null;
        CharmApprovalRequest? receivedApproval = null;
        IReadOnlyList<CharmTaskCard>? receivedTasks = null;

        client.ProactivePingReceived += p => receivedPing = p;
        client.ApprovalRequestReceived += a => receivedApproval = a;
        client.TasksUpdated += t => receivedTasks = t;

        client.HandleInboundJson("""{"type":"proactive_ping","id":"evt_01","kind":"reminder","title":"Goûter","spoken_summary":"Il est l'heure !","emotion":"happy","sound":"giggle","auto_speak":false}""");
        client.HandleInboundJson("""{"type":"approval_request","id":"apr_42","title":"Envoyer ?","summary":"Confirmer l'envoi ?","timeout_sec":30}""");
        client.HandleInboundJson("""{"type":"tasks_updated","tasks":[{"id":"t1","kind":"reminder","title":"Gâteau","status":"pending","due_at_utc":"2026-12-10T15:00:00Z"}]}""");

        Assert.NotNull(receivedPing);
        Assert.Equal("evt_01", receivedPing!.Id);
        Assert.Equal("Goûter", receivedPing.Title);

        Assert.NotNull(receivedApproval);
        Assert.Equal("apr_42", receivedApproval!.Id);
        Assert.Equal(30, receivedApproval.TimeoutSeconds);

        Assert.NotNull(receivedTasks);
        Assert.Single(receivedTasks!);
        Assert.Equal("Gâteau", receivedTasks![0].Title);
    }
}
