using System.Text.Json;
using MuseTablet.Muse;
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
        var ctrl = new MuseFaceFramingController(headConnected: true, initialYaw: 0.0, initialPitch: 20.0, startedUtc: t0, yawSignOverride: -1.0, pitchSignOverride: -1.0);

        // Visage à droite (errX > 0 => -yaw) et trop haut (errY < 0 => +pitch)
        var offsetFace = new[] { new DetectedFace(700, 100, 120, 140, 0.95f, 740, 160, 780, 160, 760, 190) };
        MuseFaceFramingStep step1 = ctrl.Update(t0.AddMilliseconds(100), 1000, 1000, offsetFace);
        Assert.False(step1.ShouldCapture);
        Assert.True(step1.HasFace);
        Assert.NotNull(step1.MoveYaw);
        Assert.NotNull(step1.MovePitch);
        Assert.True(step1.MoveYaw!.Value < 0.0);
        Assert.True(step1.MovePitch!.Value > 20.0);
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

        // Visage vu à (x=0.89, y=0.54) depuis (yaw=-35, pitch=20) : doit produire un grand saut prédictif
        // puis bloquer les nouvelles commandes pendant SettleDelayMs
        DateTime t0 = new(2026, 12, 22, 10, 0, 0, DateTimeKind.Utc);
        var ctrl = new MuseFaceFramingController(headConnected: true, initialYaw: -35.0, initialPitch: 20.0, startedUtc: t0, yawSignOverride: -1.0, pitchSignOverride: -1.0);
        var offRightLow = new[] { new DetectedFace(1040, 417.6f, 200, 240, 0.92f, 1110, 518.4f, 1168.4f, 518.4f, 1139.2f, 566.4f) };

        MuseFaceFramingStep jump = ctrl.Update(t0.AddMilliseconds(100), 1280, 960, offRightLow);
        Assert.NotNull(jump.MoveYaw);
        Assert.NotNull(jump.MovePitch);
        Assert.InRange(jump.MoveYaw!.Value - (-35.0), -22.0, -18.0);
        Assert.InRange(jump.MovePitch!.Value - 20.0, -12.0, -8.0);
        Assert.InRange(jump.SettleDelayMs, 900.0, 1650.0);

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
}
