using System.Text.Json;
using MuseTablet.Muse;
using MuseTablet.UI;
using SkiaSharp;
using Xunit;

namespace MuseTablet.Tests;

public class MuseFaceFramingTests
{
    [Fact]
    public void YuNet_EmbeddedModel_LoadsAndRunsInference_WithoutErrors()
    {
        using MuseYuNetFaceDetector detector = MuseYuNetFaceDetector.CreateDefault();
        Assert.Equal("input", detector.InputName);
        Assert.True(detector.InputWidth >= 64 && detector.InputWidth % 32 == 0);
        Assert.True(detector.InputHeight >= 64 && detector.InputHeight % 32 == 0);

        byte[] blankBgra = new byte[320 * 240 * 4];
        IReadOnlyList<DetectedFace> faces = detector.DetectFromBgra(blankBgra, 320, 240);
        Assert.Empty(faces);
    }

    [Fact]
    public void YuNet_DecodeAndNms_DecodesBoxesLandmarksAndAppliesNms()
    {
        const int inputW = 320;
        const int inputH = 256;
        const float scale = 0.5f; // source = 640x512
        const int srcW = 640;
        const int srcH = 512;

        // Stride 16 => 20 cols x 16 rows = 320 cellules
        const int cols16 = inputW / 16;
        const int rows16 = inputH / 16;
        const int count16 = cols16 * rows16;

        float[] cls16 = new float[count16];
        float[] obj16 = new float[count16];
        float[] bbox16 = new float[count16 * 4];
        float[] kps16 = new float[count16 * 10];

        // Visage principal à (c=10, r=7) -> cx=160, cy=112 dans l'entrée -> (320, 224) dans la source
        int idxMain = 7 * cols16 + 10;
        cls16[idxMain] = 0.81f;
        obj16[idxMain] = 1.00f; // sqrt(0.81 * 1.00) = 0.90
        bbox16[idxMain * 4 + 0] = 0.0f;
        bbox16[idxMain * 4 + 1] = 0.0f;
        bbox16[idxMain * 4 + 2] = MathF.Log(4.0f); // w = 4 * 16 = 64 -> 128 source
        bbox16[idxMain * 4 + 3] = MathF.Log(5.0f); // h = 5 * 16 = 80 -> 160 source
        // Yeux : (-1, -0.5) et (+1, -0.5) autour du centre (10, 7)
        kps16[idxMain * 10 + 0] = -1.0f;
        kps16[idxMain * 10 + 1] = -0.5f;
        kps16[idxMain * 10 + 2] = 1.0f;
        kps16[idxMain * 10 + 3] = -0.5f;
        kps16[idxMain * 10 + 4] = 0.0f;
        kps16[idxMain * 10 + 5] = 0.2f;

        // Doublon voisin quasi identique mais score plus faible -> doit être supprimé par NMS
        int idxDup = 7 * cols16 + 11;
        cls16[idxDup] = 0.49f;
        obj16[idxDup] = 1.00f; // sqrt = 0.70
        bbox16[idxDup * 4 + 0] = -0.9f;
        bbox16[idxDup * 4 + 1] = 0.0f;
        bbox16[idxDup * 4 + 2] = MathF.Log(4.0f);
        bbox16[idxDup * 4 + 3] = MathF.Log(5.0f);

        // Deuxième visage plus petit et éloigné (doit être conservé après le visage principal)
        int idxSmall = 2 * cols16 + 2;
        cls16[idxSmall] = 0.64f;
        obj16[idxSmall] = 1.00f; // sqrt = 0.80
        bbox16[idxSmall * 4 + 0] = 0.0f;
        bbox16[idxSmall * 4 + 1] = 0.0f;
        bbox16[idxSmall * 4 + 2] = MathF.Log(2.0f); // 64 source
        bbox16[idxSmall * 4 + 3] = MathF.Log(2.0f); // 64 source

        var outputs = new Dictionary<string, float[]>
        {
            ["cls_16"] = cls16,
            ["obj_16"] = obj16,
            ["bbox_16"] = bbox16,
            ["kps_16"] = kps16,
        };

        IReadOnlyList<DetectedFace> faces = MuseYuNetFaceDetector.DecodeAndNms(
            inputW, inputH, scale, srcW, srcH, outputs, scoreThreshold: 0.60f, nmsThreshold: 0.30f);

        Assert.Equal(2, faces.Count);
        DetectedFace main = faces[0];
        Assert.InRange(main.Score, 0.899f, 0.901f);
        Assert.InRange(main.Width, 127.5f, 128.5f);
        Assert.InRange(main.Height, 159.5f, 160.5f);
        Assert.InRange(main.TargetX, 319.5f, 320.5f);
        Assert.InRange(main.TargetY, 207.5f, 208.5f); // (7 - 0.5) * 16 / 0.5 = 208
        Assert.True(faces[0].Area > faces[1].Area);
    }

    [Fact]
    public void FaceFramingController_CentersOffsetFace_AndWaitsForStableHold()
    {
        DateTime t0 = new(2026, 12, 22, 10, 0, 0, DateTimeKind.Utc);
        var ctrl = new MuseFaceFramingController(headConnected: true, initialYaw: 0.0, initialPitch: 60.0, startedUtc: t0, yawSignOverride: -1.0, pitchSignOverride: -1.0);

        // Visage à droite (errX > 0 => -yaw) et trop haut (errY < 0 => +pitch)
        var offsetFace = new[] { new DetectedFace(700, 100, 120, 140, 0.95f, 740, 160, 780, 160, 760, 190) };
        MuseFaceFramingStep step1 = ctrl.Update(t0.AddMilliseconds(100), 1000, 1000, offsetFace);
        Assert.False(step1.ShouldCapture);
        Assert.True(step1.HasFace);
        Assert.NotNull(step1.MoveYaw);
        Assert.NotNull(step1.MovePitch);
        Assert.True(step1.MoveYaw!.Value < 0.0);
        Assert.True(step1.MovePitch!.Value > 60.0);
        Assert.True(step1.SettleDelayMs >= 260.0);
        Assert.InRange(step1.MoveYaw.Value, MuseFaceFramingController.MinYawDeg, MuseFaceFramingController.MaxYawDeg);
        Assert.InRange(step1.MovePitch.Value, MuseFaceFramingController.MinPitchDeg, MuseFaceFramingController.MaxPitchDeg);

        // Visage centré horizontalement et placé dans le tiers supérieur (yeux ~0.25, targetY=0.24) :
        // doit attendre au moins 2 trames ET >= 300 ms stables
        var centered = new[] { new DetectedFace(440, 190, 120, 140, 0.95f, 480, 250, 520, 250, 500, 280) };
        MuseFaceFramingStep c1 = ctrl.Update(t0.AddMilliseconds(550), 1000, 1000, centered);
        Assert.False(c1.ShouldCapture);
        Assert.True(c1.FaceFramed);

        MuseFaceFramingStep c2 = ctrl.Update(t0.AddMilliseconds(700), 1000, 1000, centered);
        Assert.False(c2.ShouldCapture);

        MuseFaceFramingStep c3 = ctrl.Update(t0.AddMilliseconds(870), 1000, 1000, centered);
        Assert.True(c3.ShouldCapture);
        Assert.True(c3.FaceFramed);
    }

    [Fact]
    public void FaceFramingController_AdaptiveHeadroom_TargetsUpperThird_AndComputesPredictiveStep()
    {
        var smallFace = new DetectedFace(580, 200, 100, 120, 0.92f, 610, 250, 650, 250, 630, 275);
        var mediumFace = new DetectedFace(540, 320, 210, 260, 0.92f, 610, 428, 680, 428, 645, 480);
        var largeFace = new DetectedFace(480, 200, 340, 420, 0.92f, 590, 376, 710, 376, 650, 460);

        double tySmall = MuseFaceFramingController.ComputeTargetYNorm(smallFace, 960);
        double tyMed = MuseFaceFramingController.ComputeTargetYNorm(mediumFace, 960);
        double tyLarge = MuseFaceFramingController.ComputeTargetYNorm(largeFace, 960);
        Assert.InRange(tySmall, 0.24, 0.36);
        Assert.InRange(tyMed, 0.24, 0.36);
        Assert.InRange(tyLarge, 0.24, 0.36);
        Assert.True(tyLarge > tyMed && tyMed > tySmall);

        // Visage vu à (x=0.89, y=0.54) depuis (yaw=-35, pitch=+70) : doit produire un grand saut prédictif
        // puis bloquer les nouvelles commandes pendant SettleDelayMs
        DateTime t0 = new(2026, 12, 22, 10, 0, 0, DateTimeKind.Utc);
        var ctrl = new MuseFaceFramingController(headConnected: true, initialYaw: -35.0, initialPitch: 70.0, startedUtc: t0, yawSignOverride: -1.0, pitchSignOverride: -1.0);
        var offRightLow = new[] { new DetectedFace(1040, 417.6f, 200, 240, 0.92f, 1110, 518.4f, 1168.4f, 518.4f, 1139.2f, 566.4f) };

        MuseFaceFramingStep jump = ctrl.Update(t0.AddMilliseconds(100), 1280, 960, offRightLow);
        Assert.NotNull(jump.MoveYaw);
        Assert.NotNull(jump.MovePitch);
        Assert.InRange(jump.MoveYaw!.Value - (-35.0), -22.0, -18.0);
        Assert.InRange(jump.MovePitch!.Value - 70.0, -12.0, -8.0);
        Assert.InRange(jump.SettleDelayMs, 900.0, 2200.0);

        // Pendant que le servo freine en courbe exponentielle (500 ms plus tard), aucune seconde commande ne doit s'empiler
        MuseFaceFramingStep midMotion = ctrl.Update(t0.AddMilliseconds(600), 1280, 960, offRightLow);
        Assert.Null(midMotion.MoveYaw);
        Assert.Null(midMotion.MovePitch);

        // Une fois SettleDelayMs écoulé, une nouvelle correction est autorisée si besoin
        MuseFaceFramingStep afterSettle = ctrl.Update(t0.AddMilliseconds(100 + jump.SettleDelayMs + 20.0), 1280, 960, offRightLow);
        Assert.NotNull(afterSettle.MoveYaw);
    }

    [Fact]
    public void FaceFramingController_SweepsWhenNoFace_AndLocksImmediatelyOnDetection()
    {
        DateTime t0 = new(2026, 12, 22, 10, 0, 0, DateTimeKind.Utc);
        var ctrl = new MuseFaceFramingController(headConnected: true, initialYaw: 0.0, initialPitch: 20.0, startedUtc: t0, yawSignOverride: -1.0, pitchSignOverride: -1.0);
        var noFaces = Array.Empty<DetectedFace>();

        // Trop tôt avant le délai de balayage
        MuseFaceFramingStep early = ctrl.Update(t0.AddMilliseconds(200), 640, 480, noFaces);
        Assert.Null(early.MoveYaw);

        // Déclenche le 1er waypoint (-35°)
        MuseFaceFramingStep sweep1 = ctrl.Update(t0.AddMilliseconds(500), 640, 480, noFaces);
        Assert.Equal(-35.0, sweep1.MoveYaw);

        // Visage trouvé aussitôt après : arrête immédiatement le balayage et centre
        var foundFace = new[] { new DetectedFace(100, 180, 80, 100, 0.90f, 120, 210, 160, 210, 140, 235) };
        MuseFaceFramingStep locked = ctrl.Update(t0.AddMilliseconds(800), 640, 480, foundFace);
        Assert.True(locked.HasFace);
        Assert.NotNull(locked.MoveYaw);
        Assert.True(locked.MoveYaw!.Value > -35.0);
    }

    [Fact]
    public void FaceFramingController_RespectsTimeout_AndSkipsHeadWhenDisconnected()
    {
        DateTime t0 = new(2026, 12, 22, 10, 0, 0, DateTimeKind.Utc);
        var noHead = new MuseFaceFramingController(headConnected: false, initialYaw: 0.0, initialPitch: 20.0, startedUtc: t0);
        var noFaces = Array.Empty<DetectedFace>();

        MuseFaceFramingStep wait = noHead.Update(t0.AddMilliseconds(600), 640, 480, noFaces);
        Assert.False(wait.ShouldCapture);
        Assert.Null(wait.MoveYaw);
        Assert.Null(wait.MovePitch);

        MuseFaceFramingStep timedOut = noHead.Update(t0.AddMilliseconds(1300), 640, 480, noFaces);
        Assert.True(timedOut.ShouldCapture);
        Assert.False(timedOut.FaceFramed);
        Assert.Null(timedOut.MoveYaw);
    }

    [Fact]
    public async Task MuseHeadController_TryPingPoseAsync_ParsesStateJson()
    {
        var head = new MuseHeadController(
            tcpSender: (_, _, line, _) =>
            {
                Assert.Contains("\"ping\"", line, StringComparison.Ordinal);
                return Task.FromResult("{\"ok\": true, \"pong\": true, \"state\": {\"yaw\": -12.5, \"pitch\": 24.0, \"roll\": 3.0}}");
            },
            endpointResolver: () => ("127.0.0.1", 9080));

        MuseHeadPoseState state = await head.TryPingPoseAsync();
        Assert.True(state.Connected);
        Assert.Equal(-12.5, state.Yaw);
        Assert.Equal(24.0, state.Pitch);
        Assert.Equal(3.0, state.Roll);
    }

    [Fact]
    public async Task MuseDeviceTools_CameraCapture_FrameFace_WiresFramingAndReturnsMetadata()
    {
        byte[] dummyJpeg;
        using (var bmp = new SKBitmap(32, 32))
        {
            using (var c = new SKCanvas(bmp)) c.Clear(SKColors.SkyBlue);
            using SKData d = bmp.Encode(SKEncodedImageFormat.Jpeg, 90);
            dummyJpeg = d.ToArray();
        }

        int framedCalls = 0;
        int plainCalls = 0;
        string tmpDir = Path.Combine(Path.GetTempPath(), "musetablet-frame-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            var tools = new MuseDeviceTools(
                appsDirectory: Path.Combine(tmpDir, "apps"),
                cameraCapturer: (facing, _) =>
                {
                    plainCalls++;
                    return Task.FromResult(new MuseCameraCaptureResult(dummyJpeg, facing, "PlainCam"));
                },
                framedCameraCapturer: (facing, allowHeadMove, _) =>
                {
                    framedCalls++;
                    Assert.True(allowHeadMove);
                    return Task.FromResult<MuseCameraCaptureResult?>(new MuseCameraCaptureResult(
                        dummyJpeg, facing, "FramedCam", FaceFramed: true, FacesCount: 1, HeadConnected: true, FinalYaw: -8.25, FinalPitch: 21.5));
                });

            using JsonDocument pFalse = JsonDocument.Parse("{\"facing\":\"front\",\"frame_face\":false,\"show_preview\":false}");
            Dictionary<string, object?>? rFalse = await tools.TryExecuteAsync("camera.capture", pFalse.RootElement, CancellationToken.None);
            Assert.NotNull(rFalse);
            Assert.True(rFalse.TryGetValue("ok", out object? ok1) && ok1 is true);
            Assert.Equal(1, plainCalls);
            Assert.Equal(0, framedCalls);

            using JsonDocument pTrue = JsonDocument.Parse("{\"facing\":\"front\",\"frame_face\":true,\"show_preview\":false}");
            Dictionary<string, object?>? rTrue = await tools.TryExecuteAsync("camera.capture", pTrue.RootElement, CancellationToken.None);
            Assert.NotNull(rTrue);
            Assert.True(rTrue.TryGetValue("ok", out object? ok2) && ok2 is true);
            Assert.Equal(1, plainCalls);
            Assert.Equal(1, framedCalls);

            var payload = Assert.IsType<Dictionary<string, object?>>(rTrue["payload"]);
            Assert.Equal(true, payload["face_framed"]);
            Assert.Equal(1, payload["faces_count"]);
            Assert.Equal(true, payload["head_connected"]);
            Assert.Equal(-8.2, payload["final_yaw"]);
            Assert.Equal(21.5, payload["final_pitch"]);
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void MuseLiveLink_MatchDomainHints_SuggestsFrameFaceForPhotos()
    {
        IReadOnlyList<string> hints = MuseLiveLink.MatchDomainHints("Prends-moi en photo !");
        string joined = string.Join(" ", hints);
        Assert.Contains("frame_face=true", joined, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MuseHeadController_GestureAnchorYaw_OffsetsExpressiveGestures_AndResetsOnSleep()
    {
        var sentLines = new List<string>();
        var head = new MuseHeadController(
            tcpSender: (_, _, line, _) => { sentLines.Add(line); return Task.FromResult("{\"ok\":true}"); },
            endpointResolver: () => ("127.0.0.1", 9080));
        var tools = new MuseDeviceTools(headController: head);

        static double[] ReadAxis(string line, string axis)
        {
            using JsonDocument doc = JsonDocument.Parse(line);
            return doc.RootElement.GetProperty("moves").EnumerateArray()
                .Select(k => k.GetProperty(axis).GetDouble()).ToArray();
        }

        head.GestureAnchorYawDeg = -35.0;
        Assert.True(MuseHeadController.TryGetGesture("nod_yes", out MuseHeadGesture nod));
        await head.SendMovesAsync(nod.MovesJson, gestureName: nod.Name);
        Assert.Equal(new[] { -35.0, -35.0, -35.0, -35.0, -35.0 }, ReadAxis(sentLines[^1], "yaw"));
        // Depuis +45°, nod_yes inverse automatiquement son sens vertical pour lever la tête en premier (marge table).
        Assert.Equal(new[] { 45.0, 54.0, 45.0, 54.0, 45.0 }, ReadAxis(sentLines[^1], "pitch"));

        // Depuis une posture basse (+40°), nod_yes reste >= +40° et lève doucement de 9°.
        head.GestureAnchorPitchDeg = 40.0;
        await head.SendMovesAsync(nod.MovesJson, gestureName: nod.Name);
        Assert.Equal(new[] { 40.0, 49.0, 40.0, 49.0, 40.0 }, ReadAxis(sentLines[^1], "pitch"));

        // Depuis une posture haute (+70°), nod_yes hoche normalement vers le bas (+70° -> +61°).
        head.GestureAnchorPitchDeg = 70.0;
        await head.SendMovesAsync(nod.MovesJson, gestureName: nod.Name);
        Assert.Equal(new[] { 70.0, 61.0, 70.0, 61.0, 70.0 }, ReadAxis(sentLines[^1], "pitch"));
        head.GestureAnchorPitchDeg = MuseHeadController.ActiveRestPitchDeg;

        Assert.True(MuseHeadController.TryGetGesture("shake_no", out MuseHeadGesture shake));
        await head.SendMovesAsync(shake.MovesJson);
        Assert.Equal(new[] { -35.0, -44.0, -26.0, -44.0, -26.0, -35.0 }, ReadAxis(sentLines[^1], "yaw"));

        head.GestureAnchorYawDeg = 80.0;
        head.GestureAnchorPitchDeg = 68.0;
        Assert.True(MuseHeadController.TryGetGesture("look_away_shy", out MuseHeadGesture shy));
        await head.SendMovesAsync(shy.MovesJson);
        Assert.Equal(new[] { 80.0, 90.0, 90.0, 80.0 }, ReadAxis(sentLines[^1], "yaw"));
        Assert.Equal(new[] { 68.0, 78.0, 78.0, 68.0 }, ReadAxis(sentLines[^1], "pitch"));

        using JsonDocument sleepParams = JsonDocument.Parse("{\"gesture\":\"sleep\"}");
        Dictionary<string, object?>? res = await tools.TryExecuteAsync("head.gesture", sleepParams.RootElement, CancellationToken.None);
        Assert.NotNull(res);
        Assert.Equal(true, res["ok"]);
        Assert.Equal(0.0, head.GestureAnchorYawDeg);
        Assert.Equal(MuseHeadController.ActiveRestPitchDeg, head.GestureAnchorPitchDeg);
        Assert.Equal("{\"sleep\":true}\n", sentLines[^1]);

        head.GestureAnchorYawDeg = -25.0;
        head.GestureAnchorPitchDeg = 8.0;
        await head.SendSleepModeAsync(true);
        Assert.Equal(0.0, head.GestureAnchorYawDeg);
        Assert.Equal(MuseHeadController.ActiveRestPitchDeg, head.GestureAnchorPitchDeg);

        // Anti-rebond head.gesture : 2 appels nod_yes identiques immédiats ne doivent envoyer la piste qu'une seule fois.
        int beforeDedup = sentLines.Count;
        using JsonDocument nodParams = JsonDocument.Parse("{\"gesture\":\"nod_yes\"}");
        Dictionary<string, object?>? n1 = await tools.TryExecuteAsync("head.gesture", nodParams.RootElement, CancellationToken.None);
        Dictionary<string, object?>? n2 = await tools.TryExecuteAsync("head.gesture", nodParams.RootElement, CancellationToken.None);
        Assert.Equal(true, n1?["ok"]);
        Assert.Equal(true, n2?["ok"]);
        var n2Payload = Assert.IsType<Dictionary<string, object?>>(n2?["payload"]);
        Assert.Equal(true, n2Payload["deduplicated"]);
        Assert.Equal(beforeDedup + 1, sentLines.Count);
    }

    [Fact]
    public void FaceFramingController_SpeakerLookMode_AdjustsPanOnly_AndUsesReduced40DegSweep()
    {
        Assert.Equal(new[] { -40.0, 40.0, 0.0 }, MuseFaceFramingController.BuildReducedSweepWaypoints(0.0));
        Assert.Equal(new[] { 0.0, 40.0, -35.0 }, MuseFaceFramingController.BuildReducedSweepWaypoints(-35.0));
        Assert.Equal(new[] { 0.0, -40.0, 30.0 }, MuseFaceFramingController.BuildReducedSweepWaypoints(30.0));

        DateTime t0 = new(2026, 12, 22, 10, 0, 0, DateTimeKind.Utc);
        var lookCtrl = new MuseFaceFramingController(
            headConnected: true,
            initialYaw: 0.0,
            initialPitch: 20.0,
            startedUtc: t0,
            yawSignOverride: -1.0,
            pitchSignOverride: -1.0,
            adjustPitch: false,
            sweepWaypoints: MuseFaceFramingController.BuildReducedSweepWaypoints(0.0),
            centerToleranceX: 0.10,
            minCenteredFrames: 1,
            stableHoldMs: 0.0,
            maxFramingMs: 6500.0,
            stopAfterSweepExhausted: true);

        // Visage décalé à droite (x=0.78) et bas (y=0.60) : seul le yaw doit bouger
        var offsetFace = new[] { new DetectedFace(700, 500, 140, 160, 0.92f, 750, 600, 810, 600, 780, 630) };
        MuseFaceFramingStep step = lookCtrl.Update(t0.AddMilliseconds(100), 1000, 1000, offsetFace);
        Assert.False(step.ShouldCapture);
        Assert.NotNull(step.MoveYaw);
        Assert.True(step.MoveYaw!.Value < 0.0);
        Assert.Null(step.MovePitch);

        // X centré (0.52) même avec Y très bas (0.62) : verrouillage immédiat sur la 1re trame
        var centeredX = new[] { new DetectedFace(450, 520, 140, 160, 0.92f, 490, 620, 550, 620, 520, 650) };
        MuseFaceFramingStep locked = lookCtrl.Update(t0.AddMilliseconds(100 + step.SettleDelayMs + 20.0), 1000, 1000, centeredX);
        Assert.True(locked.ShouldCapture);
        Assert.True(locked.FaceFramed);

        // Balayage réduit épuisé sans visage : retour à 0° et arrêt immédiat
        var sweepCtrl = new MuseFaceFramingController(
            headConnected: true,
            initialYaw: 0.0,
            initialPitch: 20.0,
            startedUtc: t0,
            adjustPitch: false,
            sweepWaypoints: MuseFaceFramingController.BuildReducedSweepWaypoints(0.0),
            centerToleranceX: 0.10,
            minCenteredFrames: 1,
            stableHoldMs: 0.0,
            maxFramingMs: 6500.0,
            stopAfterSweepExhausted: true);
        var noFaces = Array.Empty<DetectedFace>();

        MuseFaceFramingStep s1 = sweepCtrl.Update(t0.AddMilliseconds(300), 640, 480, noFaces);
        Assert.Equal(-40.0, s1.MoveYaw);
        Assert.False(s1.ShouldCapture);

        MuseFaceFramingStep s2 = sweepCtrl.Update(t0.AddMilliseconds(3000), 640, 480, noFaces);
        Assert.Equal(40.0, s2.MoveYaw);
        Assert.False(s2.ShouldCapture);

        MuseFaceFramingStep s3 = sweepCtrl.Update(t0.AddMilliseconds(5700), 640, 480, noFaces);
        Assert.Equal(0.0, s3.MoveYaw);
        Assert.True(s3.ShouldCapture);
        Assert.False(s3.FaceFramed);

        // Départ décalé (yaw=-35, pitch=70) : le balayage préserve le pitch et revient à -35°
        var offsetSweepCtrl = new MuseFaceFramingController(
            headConnected: true,
            initialYaw: -35.0,
            initialPitch: 70.0,
            startedUtc: t0,
            adjustPitch: false,
            sweepWaypoints: MuseFaceFramingController.BuildReducedSweepWaypoints(-35.0),
            centerToleranceX: 0.10,
            minCenteredFrames: 1,
            stableHoldMs: 0.0,
            maxFramingMs: 6500.0,
            stopAfterSweepExhausted: true);
        MuseFaceFramingStep os1 = offsetSweepCtrl.Update(t0.AddMilliseconds(300), 640, 480, noFaces);
        Assert.Equal(0.0, os1.MoveYaw);
        Assert.Null(os1.MovePitch);
        Assert.Equal(70.0, offsetSweepCtrl.CurrentPitch);
        MuseFaceFramingStep os2 = offsetSweepCtrl.Update(t0.AddMilliseconds(3000), 640, 480, noFaces);
        Assert.Equal(40.0, os2.MoveYaw);
        Assert.Null(os2.MovePitch);
        MuseFaceFramingStep os3 = offsetSweepCtrl.Update(t0.AddMilliseconds(5700), 640, 480, noFaces);
        Assert.Equal(-35.0, os3.MoveYaw);
        Assert.Null(os3.MovePitch);
        Assert.Equal(70.0, offsetSweepCtrl.CurrentPitch);
        Assert.True(os3.ShouldCapture);

        // minNoFaceFramesBeforeSweep=2 : une seule frame sans visage ne déclenche PAS encore le balayage.
        var retryCtrl = new MuseFaceFramingController(
            headConnected: true,
            initialYaw: -40.0,
            initialPitch: 45.0,
            startedUtc: t0,
            adjustPitch: false,
            sweepWaypoints: MuseFaceFramingController.BuildReducedSweepWaypoints(-40.0),
            maxFramingMs: 8500.0,
            stopAfterSweepExhausted: true,
            minNoFaceFramesBeforeSweep: 2);
        MuseFaceFramingStep r1 = retryCtrl.Update(t0.AddMilliseconds(600), 640, 480, noFaces);
        Assert.Null(r1.MoveYaw);
        MuseFaceFramingStep r2 = retryCtrl.Update(t0.AddMilliseconds(1000), 640, 480, noFaces);
        Assert.Equal(0.0, r2.MoveYaw);

        // Balayage serpentin 2 lignes : bas gauche -> bas droite -> haut droite -> haut gauche -> retour repos actif.
        var twoRow = MuseFaceFramingController.BuildTwoRowSweepWaypoints(40.0);
        Assert.Equal(new (double, double?)[]
        {
            ( 40.0, 45.0),
            (-40.0, 45.0),
            (-40.0, 68.0),
            ( 40.0, 68.0),
            (  0.0, 45.0),
        }, twoRow);
    }

    [Fact]
    public async Task MuseDeviceTools_HeadMoveAndFramedCapture_UpdateGestureAnchorYaw()
    {
        byte[] dummyJpeg;
        using (var bmp = new SKBitmap(32, 32))
        {
            using (var c = new SKCanvas(bmp)) c.Clear(SKColors.SkyBlue);
            using SKData d = bmp.Encode(SKEncodedImageFormat.Jpeg, 90);
            dummyJpeg = d.ToArray();
        }

        var head = new MuseHeadController(
            tcpSender: (_, _, _, _) => Task.FromResult("{\"ok\":true}"),
            endpointResolver: () => ("127.0.0.1", 9080));
        var tools = new MuseDeviceTools(
            headController: head,
            framedCameraCapturer: (facing, _, _) => Task.FromResult<MuseCameraCaptureResult?>(new MuseCameraCaptureResult(
                dummyJpeg, facing, "FramedCam", FaceFramed: true, FacesCount: 1, HeadConnected: true, FinalYaw: -42.5, FinalPitch: 72.0)));

        using JsonDocument moveParams = JsonDocument.Parse("{\"yaw\":-28}");
        Dictionary<string, object?>? moveRes = await tools.TryExecuteAsync("head.move", moveParams.RootElement, CancellationToken.None);
        Assert.NotNull(moveRes);
        Assert.Equal(true, moveRes["ok"]);
        Assert.Equal(-28.0, tools.Head.GestureAnchorYawDeg);
        Assert.Equal(MuseHeadController.ActiveRestPitchDeg, tools.Head.GestureAnchorPitchDeg);

        using JsonDocument capParams = JsonDocument.Parse("{\"facing\":\"front\",\"frame_face\":true,\"show_preview\":false}");
        Dictionary<string, object?>? capRes = await tools.TryExecuteAsync("camera.capture", capParams.RootElement, CancellationToken.None);
        Assert.NotNull(capRes);
        Assert.Equal(true, capRes["ok"]);
        Assert.Equal(-42.5, tools.Head.GestureAnchorYawDeg);
        Assert.Equal(72.0, tools.Head.GestureAnchorPitchDeg);
    }

    [Fact]
    public void PhotoEnhancementAnnouncement_HandoffDetection_ActivityFormatting_AndHints()
    {
        Assert.True(MuseTabletForm.LooksLikeWorkingHandoff("Attends, je te prépare la photo améliorée !"));
        Assert.True(MuseTabletForm.LooksLikeWorkingHandoff("Oui, je reprends une photo !"));
        Assert.True(MuseTabletForm.LooksLikeWorkingHandoff("Je te prends en photo et je te prépare la version améliorée !"));
        Assert.False(MuseTabletForm.LooksLikeWorkingHandoff("Tu veux que je te prépare la photo améliorée ?"));

        Assert.Equal("Patate prépare la photo améliorée…", MuseTabletForm.FormatAgentActivityStatus("Patate", "Improving photo", true));
        Assert.Equal("Patate prépare la photo améliorée…", MuseTabletForm.FormatAgentActivityStatus("Patate", "is working", true));
        Assert.Equal("Patate affiche la photo améliorée…", MuseTabletForm.FormatAgentActivityStatus("Patate", "Displaying photo", true));
        Assert.Equal("Patate réfléchit…", MuseTabletForm.FormatAgentActivityStatus("Patate", "is working", false));

        string joined = string.Join(" ", MuseLiveLink.MatchDomainHints("Prends-moi en photo"));
        Assert.Contains("photo améliorée", joined, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UiShowImage_DefaultsToTimer_AndOnlyPinsWhenExplicitlyRequested()
    {
        byte[] dummyPng;
        using (var bmp = new SKBitmap(16, 16))
        {
            using (var c = new SKCanvas(bmp)) c.Clear(SKColors.Orange);
            using SKData d = bmp.Encode(SKEncodedImageFormat.Png, 100);
            dummyPng = d.ToArray();
        }
        string b64 = Convert.ToBase64String(dummyPng);
        var tools = new MuseDeviceTools();

        using JsonDocument pDefault = JsonDocument.Parse(JsonSerializer.Serialize(new { image_base64 = b64, caption = "Test" }));
        Dictionary<string, object?>? rDefault = await tools.TryExecuteAsync("ui.show_image", pDefault.RootElement, CancellationToken.None);
        Assert.NotNull(rDefault);
        var payloadDefault = Assert.IsType<Dictionary<string, object?>>(rDefault["payload"]);
        Assert.Equal(false, payloadDefault["keep_open"]);
        Assert.Equal(15.0, payloadDefault["duration_seconds"]);

        using JsonDocument pPinned = JsonDocument.Parse(JsonSerializer.Serialize(new { image_base64 = b64, caption = "Test", keep_open = true }));
        Dictionary<string, object?>? rPinned = await tools.TryExecuteAsync("ui.show_image", pPinned.RootElement, CancellationToken.None);
        Assert.NotNull(rPinned);
        var payloadPinned = Assert.IsType<Dictionary<string, object?>>(rPinned["payload"]);
        Assert.Equal(true, payloadPinned["keep_open"]);
        Assert.Equal(0.0, payloadPinned["duration_seconds"]);

        string photoHints = string.Join(" ", MuseLiveLink.MatchDomainHints("Prends-moi en photo"));
        Assert.DoesNotContain("ui.show_image(keep_open=true)", photoHints, StringComparison.Ordinal);
        Assert.Contains("explicitement", photoHints, StringComparison.OrdinalIgnoreCase);

        string imageHints = string.Join(" ", MuseLiveLink.MatchDomainHints("affiche une image"));
        Assert.DoesNotContain("ui.show_image(url?, caption?, keep_open=true)", imageHints, StringComparison.Ordinal);
        Assert.Contains("UNIQUEMENT", imageHints, StringComparison.Ordinal);
    }

    [Fact]
    public void OverlayRenderer_CachesScaledImage_HandlesResize_Expiry_AndPinnedMode()
    {
        byte[] imgBytes;
        using (var bmp = new SKBitmap(200, 120))
        {
            using (var c = new SKCanvas(bmp)) c.Clear(SKColors.MediumPurple);
            using SKData d = bmp.Encode(SKEncodedImageFormat.Png, 100);
            imgBytes = d.ToArray();
        }

        using var renderer = new MuseCanvasRenderer
        {
            IsPaired = true,
            IsOnline = true,
            CallState = MuseCallState.Listening,
        };
        Assert.True(renderer.SetOverlayImage(imgBytes, "Planète imaginaire", TimeSpan.FromSeconds(1), durationSeconds: 15.0, keepOpen: false));
        using (var surf1 = SKSurface.Create(new SKImageInfo(800, 600)))
        {
            renderer.Draw(surf1.Canvas, 800, 600, timeSec: 2.0, dtSec: 0.033);
            renderer.Draw(surf1.Canvas, 800, 600, timeSec: 2.033, dtSec: 0.033);
            Assert.True(renderer.HasOverlayImage);
        }
        using (var surf2 = SKSurface.Create(new SKImageInfo(640, 480)))
        {
            renderer.Draw(surf2.Canvas, 640, 480, timeSec: 2.1, dtSec: 0.033);
            Assert.True(renderer.HasOverlayImage);
            renderer.Draw(surf2.Canvas, 640, 480, timeSec: 20.0, dtSec: 0.033);
            Assert.False(renderer.HasOverlayImage);
        }

        Assert.True(renderer.SetOverlayImage(imgBytes, "Garder", TimeSpan.FromSeconds(30), durationSeconds: 0.0, keepOpen: true));
        Assert.True(renderer.IsOverlayPinned);
        using (var surf3 = SKSurface.Create(new SKImageInfo(800, 600)))
        {
            renderer.Draw(surf3.Canvas, 800, 600, timeSec: 120.0, dtSec: 0.033);
            Assert.True(renderer.HasOverlayImage);
        }
        renderer.ClearOverlayImage();
        Assert.False(renderer.HasOverlayImage);
    }

    [Fact]
    public void WakeWordAndMetaAsr_Thresholds_And_EmptyCloseFallback()
    {
        using var engine = OpenWakeWordEngine.CreateDefault(Path.GetTempPath(), threshold: 0.52f, patience: 2);
        using var listener = new MuseWakeWordListener(engine);
        Assert.Equal(MuseWakeWordListener.HighConfidenceInstantThreshold, listener.InstantTriggerThreshold);
        listener.InstantTriggerThreshold = 0.60f;
        Assert.Equal(0.60f, listener.InstantTriggerThreshold);

        Assert.True(MuseTabletForm.ShouldFallbackToWavOnEmptyStt(
            new MusePcSttFinalResult("", 3372, 2.5, "server_close"), heardSpeech: true, peakRms: 4233.1, speechRmsThreshold: 320.0));
        Assert.True(MuseTabletForm.ShouldFallbackToWavOnEmptyStt(
            new MusePcSttFinalResult("", 1500, 1.8, "eof"), heardSpeech: true, peakRms: 900.0, speechRmsThreshold: 320.0));
        Assert.False(MuseTabletForm.ShouldFallbackToWavOnEmptyStt(
            new MusePcSttFinalResult("", 1200, 1.5, "meta_endpointing"), heardSpeech: true, peakRms: 4233.1, speechRmsThreshold: 320.0));
        Assert.False(MuseTabletForm.ShouldFallbackToWavOnEmptyStt(
            new MusePcSttFinalResult("", 1200, 1.5, "server_close"), heardSpeech: true, peakRms: 10.0, speechRmsThreshold: 320.0));
        Assert.False(MuseTabletForm.ShouldFallbackToWavOnEmptyStt(
            new MusePcSttFinalResult("", 7139, 7.0, "clean_empty"), heardSpeech: true, peakRms: 10923.9, speechRmsThreshold: 320.0));
    }

    [Fact]
    public void HiddenControlCaption_And_ThinkingHaloStates_WorkProperly()
    {
        Assert.True(MuseTabletForm.IsHiddenControlCaption("[SILENCE]"));
        Assert.True(MuseTabletForm.IsHiddenControlCaption("[SLIENCE]"));
        Assert.True(MuseTabletForm.IsHiddenControlCaption("[SIL"));
        Assert.True(MuseTabletForm.IsHiddenControlCaption("["));
        Assert.True(MuseTabletForm.IsHiddenControlCaption("..."));
        Assert.False(MuseTabletForm.IsHiddenControlCaption("Bonjour Mayssam !"));
        Assert.False(MuseTabletForm.IsHiddenControlCaption("Il fait silence dehors."));

        using var renderer = new MuseCanvasRenderer
        {
            IsPaired = true,
            IsOnline = true,
            CallState = MuseCallState.Working,
            IsListeningActive = false,
        };
        using var surf = SKSurface.Create(new SKImageInfo(640, 480));
        renderer.Draw(surf.Canvas, 640, 480, timeSec: 1.0, dtSec: 0.033);
        renderer.IsListeningActive = true;
        renderer.Draw(surf.Canvas, 640, 480, timeSec: 1.033, dtSec: 0.033);
        renderer.CallState = MuseCallState.Speaking;
        renderer.IsListeningActive = false;
        renderer.Draw(surf.Canvas, 640, 480, timeSec: 1.066, dtSec: 0.033);
    }

    [Fact]
    public void SpeakerFaceIdentification_CropsPortraitJpeg_AndFormatsSilentContextHint()
    {
        const int srcW = 640;
        const int srcH = 480;
        byte[] pixels = new byte[srcW * srcH * 4];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i + 0] = 90;  // B
            pixels[i + 1] = 140; // G
            pixels[i + 2] = 200; // R
            pixels[i + 3] = 255; // A
        }
        var face = new DetectedFace(240, 140, 100, 120, 0.92f, 270, 185, 310, 185, 290, 215);

        byte[]? jpeg = MuseFaceFramer.EncodeSpeakerFaceCropJpeg(pixels, srcW, srcH, avgLuma: 140.0, face);
        Assert.NotNull(jpeg);
        Assert.NotEmpty(jpeg!);

        using SKBitmap? decoded = SKBitmap.Decode(jpeg);
        Assert.NotNull(decoded);
        Assert.InRange(decoded!.Width, 101, 384);
        Assert.InRange(decoded.Height, 101, 384);
        Assert.True(decoded.Width < srcW && decoded.Height < srcH);

        string withoutFace = MuseLiveLink.BuildSttTranscriptMessage("ctx", "Bonjour", hasSpeakerFace: false);
        Assert.DoesNotContain("speaker_face.jpg", withoutFace, StringComparison.Ordinal);

        string withFace = MuseLiveLink.BuildSttTranscriptMessage("ctx", "Bonjour", hasSpeakerFace: true);
        Assert.Contains("speaker_face.jpg", withFace, StringComparison.Ordinal);
        Assert.Contains("ne mentionne JAMAIS", withFace, StringComparison.Ordinal);
        Assert.Contains("ui.show_image", withFace, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HeadLookAtFace_TurnsHeadWithoutTakingPhoto_AndRoutesRegardeMoiHints()
    {
        Assert.Equal(new[] { -35.0, 35.0, -65.0, 65.0, 0.0 }, MuseFaceFramingController.BuildWideSweepWaypoints(0.0));
        Assert.Equal(new[] { 0.0, 35.0, -65.0, 65.0, -35.0 }, MuseFaceFramingController.BuildWideSweepWaypoints(-35.0));
        Assert.Equal(new[] { 0.0, -35.0, 65.0, -65.0, 30.0 }, MuseFaceFramingController.BuildWideSweepWaypoints(30.0));

        byte[]? capturedFace = null;
        bool photoCaptured = false;
        bool imageShown = false;
        bool soundPlayed = false;
        int lookCalls = 0;
        bool settingsOpen = false;

        var tools = new MuseDeviceTools(
            speakerLookRunner: _ =>
            {
                lookCalls++;
                return Task.FromResult<MuseSpeakerLookResult?>(new MuseSpeakerLookResult(
                    FoundFace: true,
                    HeadConnected: true,
                    Yaw: -24.5,
                    Pitch: 17.0,
                    FaceJpegBytes: new byte[] { 1, 2, 3 }));
            });
        tools.SpeakerFaceCaptured += bytes => capturedFace = bytes;
        tools.CameraPhotoCaptured += _ => photoCaptured = true;
        tools.ImageRequested += _ => imageShown = true;
        tools.SoundRequested += _ => soundPlayed = true;
        tools.SettingsOpenProvider = () => settingsOpen;

        using JsonDocument emptyParams = JsonDocument.Parse("{}");
        Dictionary<string, object?>? okRes = await tools.TryExecuteAsync("head.look_at_face", emptyParams.RootElement, CancellationToken.None);
        Assert.NotNull(okRes);
        Assert.Equal(true, okRes!["ok"]);
        var payload = Assert.IsType<Dictionary<string, object?>>(okRes["payload"]);
        Assert.Equal(true, payload["found_face"]);
        Assert.Equal(true, payload["head_connected"]);
        Assert.Equal(-24.5, payload["yaw"]);
        Assert.Equal(17.0, payload["pitch"]);
        Assert.Equal(1, lookCalls);
        Assert.Equal(new byte[] { 1, 2, 3 }, capturedFace);
        Assert.False(photoCaptured);
        Assert.False(imageShown);
        Assert.False(soundPlayed);

        settingsOpen = true;
        Dictionary<string, object?>? blockedRes = await tools.TryExecuteAsync("head.look_at_face", emptyParams.RootElement, CancellationToken.None);
        Assert.NotNull(blockedRes);
        Assert.Equal(false, blockedRes!["ok"]);
        Assert.Equal(1, lookCalls);

        foreach (string phrase in new[] { "Regarde moi", "Regarde-moi !" })
        {
            string joined = string.Join(" ", MuseLiveLink.MatchDomainHints(phrase));
            Assert.Contains("head.look_at_face", joined, StringComparison.Ordinal);
            Assert.DoesNotContain("camera.capture(facing=", joined, StringComparison.Ordinal);
        }

        foreach (string phrase in new[] { "Prends-moi en photo", "Regarde le dessin que je tiens" })
        {
            string joined = string.Join(" ", MuseLiveLink.MatchDomainHints(phrase));
            Assert.Contains("camera.capture", joined, StringComparison.Ordinal);
        }
    }
}
