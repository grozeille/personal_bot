using System.Text.Json;
using MuseTablet.Muse;
using Xunit;

namespace MuseTablet.Tests;

public class MuseFaceTrackerTests
{
    [Theory]
    [InlineData(null, 12)]
    [InlineData(-5, 5)]
    [InlineData(0, 5)]
    [InlineData(4, 5)]
    [InlineData(5, 5)]
    [InlineData(12, 12)]
    [InlineData(15, 15)]
    [InlineData(20, 20)]
    [InlineData(60, 20)]
    public void ClampTargetHz_RespectsBounds(int? input, int expected)
    {
        Assert.Equal(expected, MuseFaceTracker.ClampTargetHz(input));
    }

    [Fact]
    public void ComputeMinIntervalMs_MatchesTargetHz()
    {
        Assert.InRange(MuseFaceTracker.ComputeMinIntervalMs(12), 83.2, 83.5);
        Assert.InRange(MuseFaceTracker.ComputeMinIntervalMs(15), 66.5, 66.8);
        Assert.InRange(MuseFaceTracker.ComputeMinIntervalMs(10), 99.9, 100.1);
        Assert.InRange(MuseFaceTracker.ComputeMinIntervalMs(100), 49.9, 50.1); // clamped to 20 Hz
    }

    [Fact]
    public void BuildSampleFromFaces_ColdStartPicksLargest_WarmTracksClosest_ResetsOnLost()
    {
        const int w = 640;
        const int h = 480;

        // Deux visages non triés : small à gauche (x=100), big à droite (x=420)
        var smallLeft = new DetectedFace(70, 140, 60, 80, 0.95f, 88, 170, 112, 170, 100, 190);
        var bigRight = new DetectedFace(360, 120, 120, 150, 0.88f, 400, 175, 440, 175, 420, 210);

        (double Cx, double Cy)? lastCenter = null;

        // Démarrage à froid : choisit bigRight (plus grande aire) même s'il est 2e dans la liste
        FaceSample s1 = MuseFaceTracker.BuildSampleFromFaces(
            new[] { smallLeft, bigRight }, w, h, ref lastCenter, tms: 100, inferMs: 36.44, mirrorX: true);

        Assert.True(s1.Found);
        Assert.Equal(2, s1.Faces);
        Assert.Equal(100, s1.Tms);
        Assert.Equal(36.4, s1.InferMs);
        // rawCx = 420 / 640 = 0.65625 => mirrorX => 1 - 0.65625 = 0.34375 -> 0.3438
        Assert.InRange(s1.Cx, 0.343, 0.344);
        Assert.InRange(s1.Cy, 0.364, 0.365); // 175 / 480
        Assert.InRange(s1.W, 0.187, 0.188);  // 120 / 640
        Assert.InRange(s1.H, 0.312, 0.313);  // 150 / 480
        Assert.Equal(0.88, s1.Score);
        Assert.NotNull(lastCenter);

        // Un visage ENORME apparaît à gauche : le suivi doit rester collé sur le visage proche à droite
        var hugeLeft = new DetectedFace(20, 80, 220, 260, 0.99f, 90, 170, 170, 170, 130, 210);
        var movedRight = new DetectedFace(370, 125, 118, 148, 0.87f, 409, 179, 449, 179, 429, 214);
        FaceSample s2 = MuseFaceTracker.BuildSampleFromFaces(
            new[] { hugeLeft, movedRight }, w, h, ref lastCenter, tms: 183, inferMs: 38.0, mirrorX: true);

        Assert.True(s2.Found);
        Assert.Equal(2, s2.Faces);
        Assert.InRange(s2.Cx, 0.329, 0.331); // 1 - 429/640

        // Passage par 0 visage : réinitialise l'ancre de suivi
        FaceSample lost = MuseFaceTracker.BuildSampleFromFaces(
            Array.Empty<DetectedFace>(), w, h, ref lastCenter, tms: 266, inferMs: 32.1, mirrorX: true);
        Assert.False(lost.Found);
        Assert.Equal(0, lost.Faces);
        Assert.Null(lastCenter);

        // Retour avec les deux visages : à froid à nouveau, doit maintenant sélectionner hugeLeft
        FaceSample s3 = MuseFaceTracker.BuildSampleFromFaces(
            new[] { hugeLeft, movedRight }, w, h, ref lastCenter, tms: 350, inferMs: 35.0, mirrorX: true);
        Assert.True(s3.Found);
        Assert.InRange(s3.Cx, 0.796, 0.798); // 1 - 130/640
    }

    [Fact]
    public void NormalizeFace_UsesEyeMidpointWhenPresent_FallsBackToBoxCenter_AndHonorsMirrorFlag()
    {
        var withEyes = new DetectedFace(100, 100, 100, 100, 0.9f, 120, 130, 160, 130, 140, 155);
        var mTrue = MuseFaceTracker.NormalizeFace(withEyes, 1000, 500, mirrorX: true);
        var mFalse = MuseFaceTracker.NormalizeFace(withEyes, 1000, 500, mirrorX: false);
        Assert.InRange(mFalse.Cx, 0.1399, 0.1401); // (120+160)/2 = 140
        Assert.InRange(mTrue.Cx, 0.8599, 0.8601);
        Assert.InRange(mTrue.Cy, 0.2599, 0.2601);  // 130/500

        var noEyes = new DetectedFace(100, 100, 100, 100, 0.9f, 0f, 0f, 0f, 0f, 0f, 0f);
        var fallback = MuseFaceTracker.NormalizeFace(noEyes, 1000, 500, mirrorX: false);
        Assert.InRange(fallback.Cx, 0.1499, 0.1501); // 100 + 50
        Assert.InRange(fallback.Cy, 0.2839, 0.2841); // (100 + 42) / 500
    }

    [Fact]
    public void SerializeSampleJson_And_BuildPushScript_MatchContract()
    {
        var found = new FaceSample(true, 0.52314, 0.44123, 0.24101, 0.31802, 0.91234, 1, 123456, 38.54);
        using (JsonDocument doc = JsonDocument.Parse(MuseFaceTracker.SerializeSampleJson(found)))
        {
            JsonElement root = doc.RootElement;
            Assert.True(root.GetProperty("found").GetBoolean());
            Assert.Equal(0.5231, root.GetProperty("cx").GetDouble());
            Assert.Equal(0.4412, root.GetProperty("cy").GetDouble());
            Assert.Equal(0.241, root.GetProperty("w").GetDouble());
            Assert.Equal(0.318, root.GetProperty("h").GetDouble());
            Assert.Equal(0.9123, root.GetProperty("score").GetDouble());
            Assert.Equal(1, root.GetProperty("faces").GetInt32());
            Assert.Equal(123456, root.GetProperty("tms").GetInt64());
            Assert.Equal(38.5, root.GetProperty("inferMs").GetDouble());
            Assert.False(root.TryGetProperty("status", out _));
        }

        var missing = new FaceSample(false, 0, 0, 0, 0, 0, 0, 123540, 35.24);
        using (JsonDocument doc = JsonDocument.Parse(MuseFaceTracker.SerializeSampleJson(missing)))
        {
            JsonElement root = doc.RootElement;
            Assert.False(root.GetProperty("found").GetBoolean());
            Assert.Equal(0, root.GetProperty("faces").GetInt32());
            Assert.Equal(123540, root.GetProperty("tms").GetInt64());
            Assert.Equal(35.2, root.GetProperty("inferMs").GetDouble());
            Assert.False(root.TryGetProperty("cx", out _));
            Assert.False(root.TryGetProperty("status", out _));
        }

        var err = FaceSample.ForStatus("error:camera_busy", 0);
        using (JsonDocument doc = JsonDocument.Parse(MuseFaceTracker.SerializeSampleJson(err)))
        {
            JsonElement root = doc.RootElement;
            Assert.False(root.GetProperty("found").GetBoolean());
            Assert.Equal("error:camera_busy", root.GetProperty("status").GetString());
            Assert.Equal(0, root.GetProperty("tms").GetInt64());
        }

        string script = MuseFaceTracker.BuildPushScript(found);
        Assert.Contains("window.__patateFace", script, StringComparison.Ordinal);
        Assert.Contains("document.querySelectorAll('iframe')", script, StringComparison.Ordinal);
        Assert.Contains("try{", script, StringComparison.Ordinal);
        Assert.Contains("catch(e){}", script, StringComparison.Ordinal);
        Assert.Contains("\"cx\":0.5231", script, StringComparison.Ordinal);

        // Vérifie l'échappement JSON sur une erreur contenant des guillemets
        var weirdErr = FaceSample.ForStatus("error:\"bad\"\\quote\nline2", 0);
        string weirdJson = MuseFaceTracker.SerializeSampleJson(weirdErr);
        using JsonDocument parsed = JsonDocument.Parse(weirdJson);
        Assert.Equal("error:\"bad\"\\quote\nline2", parsed.RootElement.GetProperty("status").GetString());
    }

    [Fact]
    public void YuNet_CreateDefault_SupportsSingleThreadOption()
    {
        using MuseYuNetFaceDetector detector = MuseYuNetFaceDetector.CreateDefault(intraOpNumThreads: 1);
        byte[] blank = new byte[320 * 240 * 4];
        IReadOnlyList<DetectedFace> faces = detector.DetectFromBgra(blank, 320, 240);
        Assert.Empty(faces);
    }

    [Theory]
    [InlineData(256, 192)]
    [InlineData(320, 256)]
    [InlineData(192, 160)]
    public void YuNet_DynamicModel_HonorsRequestedResolution(int reqW, int reqH)
    {
        using MuseYuNetFaceDetector detector = MuseYuNetFaceDetector.CreateDefault(
            inputWidth: reqW,
            inputHeight: reqH,
            scoreThreshold: 0.45f,
            intraOpNumThreads: 2,
            preferDynamicModel: true);
        Assert.True(detector.IsDynamicInput);
        Assert.Equal(reqW, detector.InputWidth);
        Assert.Equal(reqH, detector.InputHeight);

        byte[] blank = new byte[640 * 480 * 4];
        IReadOnlyList<DetectedFace> faces = detector.DetectFromBgra(blank, 640, 480);
        Assert.Empty(faces);
    }

    [Fact]
    public void YuNet_FillBgrNchwFromBgraRoi_MapsChannelsAndRoiCorrectly()
    {
        // Image 4x4 BGRA : moitié gauche bleue (B=200,G=10,R=20), moitié droite rouge (B=5,G=15,R=220)
        byte[] bgra = new byte[4 * 4 * 4];
        for (int y = 0; y < 4; y++)
        {
            for (int x = 0; x < 4; x++)
            {
                int p = (y * 4 + x) * 4;
                if (x < 2) { bgra[p] = 200; bgra[p + 1] = 10; bgra[p + 2] = 20; bgra[p + 3] = 255; }
                else       { bgra[p] = 5;   bgra[p + 1] = 15; bgra[p + 2] = 220; bgra[p + 3] = 255; }
            }
        }

        // Copie 1:1 de la ROI droite (x=2, y=0, w=2, h=2) dans un buffer 2x2
        float[] dst1 = new float[3 * 2 * 2];
        MuseYuNetFaceDetector.FillBgrNchwFromBgraRoi(bgra, 4, 2, 0, 2, 2, 2, 2, 2, 2, dst1);
        Assert.Equal(5f, dst1[0]);     // B
        Assert.Equal(15f, dst1[4]);    // G
        Assert.Equal(220f, dst1[8]);   // R

        // Downsample 4x4 -> 2x2 (1 pixel par quadrant) : gauche bleue, droite rouge
        float[] dst2 = new float[3 * 2 * 2];
        MuseYuNetFaceDetector.FillBgrNchwFromBgraRoi(bgra, 4, 0, 0, 4, 4, 2, 2, 2, 2, dst2);
        Assert.InRange(dst2[0], 190f, 200f);   // B gauche
        Assert.InRange(dst2[8], 15f, 25f);     // R gauche
        Assert.InRange(dst2[1], 5f, 15f);      // B droite
        Assert.InRange(dst2[9], 210f, 220f);   // R droite
    }

    [Fact]
    public void SelectTrackedFace_AppliesScoreHysteresisAndJumpLimit()
    {
        const int w = 640;
        const int h = 480;
        var midLeft = new DetectedFace(100, 140, 100, 120, 0.50f, 130, 185, 170, 185, 150, 210);
        var midRight = new DetectedFace(440, 140, 100, 120, 0.50f, 470, 185, 510, 185, 490, 210);

        // À froid : score 0.50 < 0.60 => rejeté
        (double Cx, double Cy)? cold = null;
        FaceSample sCold = MuseFaceTracker.BuildSampleFromFaces(
            new[] { midLeft }, w, h, ref cold, tms: 100, inferMs: 50, mirrorX: false);
        Assert.False(sCold.Found);
        Assert.Null(cold);

        // En suivi proche de midLeft : score 0.50 >= 0.45 => conservé !
        (double Cx, double Cy)? warm = (150.0 / w, 185.0 / h);
        FaceSample sWarmClose = MuseFaceTracker.BuildSampleFromFaces(
            new[] { midLeft }, w, h, ref warm, tms: 150, inferMs: 50, mirrorX: false);
        Assert.True(sWarmClose.Found);
        Assert.Equal(0.5, sWarmClose.Score);

        // En suivi proche de midLeft, un visage 0.50 loin à droite (> maxJump) => rejeté
        (double Cx, double Cy)? warmFar = (150.0 / w, 185.0 / h);
        FaceSample sWarmFar = MuseFaceTracker.BuildSampleFromFaces(
            new[] { midRight }, w, h, ref warmFar, tms: 200, inferMs: 50, mirrorX: false);
        Assert.False(sWarmFar.Found);
        Assert.Null(warmFar);
    }

    [Fact]
    public void SerializeSampleJson_IncludesTrackedFlagOnlyWhenTrue()
    {
        var yunet = new FaceSample(true, 0.5, 0.4, 0.2, 0.3, 0.9, 1, 100, 62.5, Tracked: false);
        using (JsonDocument doc = JsonDocument.Parse(MuseFaceTracker.SerializeSampleJson(yunet)))
        {
            Assert.False(doc.RootElement.TryGetProperty("tracked", out _));
        }

        var tracked = yunet with { Tracked = true, Tms = 150 };
        using (JsonDocument doc = JsonDocument.Parse(MuseFaceTracker.SerializeSampleJson(tracked)))
        {
            Assert.True(doc.RootElement.GetProperty("tracked").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("found").GetBoolean());
            Assert.Equal(150, doc.RootElement.GetProperty("tms").GetInt64());
        }
    }

    [Fact]
    public void ComputeTrackingRoi_ClampsInsideFrame_AndReturnsNullWhenFullFrame()
    {
        var smallFace = new DetectedFace(20, 40, 80, 100, 0.9f, 40, 80, 80, 80, 60, 105);
        var roi = MuseFaceTracker.ComputeTrackingRoi(smallFace, 640, 480);
        Assert.NotNull(roi);
        Assert.Equal(0, roi!.Value.X);
        Assert.Equal(0, roi.Value.Y);
        Assert.InRange(roi.Value.W, 350, 640);
        Assert.InRange(roi.Value.H, 260, 480);

        var hugeFace = new DetectedFace(10, 10, 600, 450, 0.9f, 200, 200, 400, 200, 300, 280);
        Assert.Null(MuseFaceTracker.ComputeTrackingRoi(hugeFace, 640, 480));
    }

    [Fact]
    public void FacePatchTracker_FollowsShiftedPattern_AndRejectsFlatImage()
    {
        const int w = 320;
        const int h = 240;

        byte[] MakeFrame(int cx, int cy)
        {
            byte[] buf = new byte[w * h * 4];
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int dx = x - cx;
                    int dy = y - cy;
                    int val = 40;
                    if (Math.Abs(dx) < 30 && Math.Abs(dy) < 35) val = 190;
                    if (Math.Abs(dx + 12) < 6 && Math.Abs(dy + 8) < 5) val = 20;
                    if (Math.Abs(dx - 12) < 6 && Math.Abs(dy + 8) < 5) val = 20;
                    if (Math.Abs(dx) < 12 && Math.Abs(dy - 14) < 4) val = 55;
                    int p = (y * w + x) * 4;
                    buf[p] = (byte)val;
                    buf[p + 1] = (byte)val;
                    buf[p + 2] = (byte)val;
                    buf[p + 3] = 255;
                }
            }
            return buf;
        }

        var tracker = new FacePatchTracker();
        byte[] f0 = MakeFrame(160, 120);
        Assert.True(tracker.CaptureFromBgra(f0, w, h, 120, 80, 80, 85));

        byte[] f1 = MakeFrame(172, 114);
        Assert.True(tracker.TryTrackShift(f1, w, h, out double dx, out double dy, out double mad));
        Assert.InRange(dx, 9.0, 15.0);
        Assert.InRange(dy, -9.0, -3.0);
        Assert.True(mad <= FacePatchTracker.MaxAllowedMad);

        byte[] flat = new byte[w * h * 4];
        var flatTracker = new FacePatchTracker();
        Assert.False(flatTracker.CaptureFromBgra(flat, w, h, 120, 80, 80, 85));
    }

    [Fact]
    public void ComputePercentile_ComputesP95()
    {
        var vals = Enumerable.Range(1, 100).Select(x => (double)x).ToList();
        Assert.InRange(MuseFaceTracker.ComputePercentile(vals, 0.95), 94.9, 95.2);
        Assert.Equal(0.0, MuseFaceTracker.ComputePercentile(new List<double>(), 0.95));
    }

    [Fact]
    public async Task MuseFaceTracker_StopWhenStoppedIsNoOp_AndReturnsCameraBusyWhenGateHeld()
    {
        var statuses = new List<string>();
        var samples = new List<FaceSample>();
        await using var tracker = new MuseFaceTracker(cameraLockTimeoutMs: 120);
        tracker.StatusChanged += s => statuses.Add(s);
        tracker.SampleReady += s => samples.Add(s);

        // Double stop à froid = no-op sans exception
        await tracker.StopAsync();
        await tracker.StopAsync();
        Assert.False(tracker.IsRunning);

        // Verrou caméra déjà pris => error:camera_busy sans blocage ni crash
        await MuseDeviceTools.HighResCameraGate.WaitAsync();
        try
        {
            await tracker.StartAsync(targetHz: 12, intraOpNumThreads: 2);
            Assert.False(tracker.IsRunning);
            Assert.Equal("error:camera_busy", tracker.CurrentStatus);
            Assert.Contains("error:camera_busy", statuses);
            Assert.Contains(samples, s => !s.Found && s.Status == "error:camera_busy");
        }
        finally
        {
            MuseDeviceTools.HighResCameraGate.Release();
        }
    }

    [Fact]
    public void BridgeScript_SupportsSrcdocIframes_AndDoesNotContainClosingScriptTag()
    {
        string bridge = MuseTablet.UI.MuseWebAppOverlay.BridgeScriptForTests;
        Assert.Contains("__patateBridgeLoaded", bridge, StringComparison.Ordinal);
        Assert.Contains("window.top.chrome.webview", bridge, StringComparison.Ordinal);
        Assert.Contains("HTMLIFrameElement.prototype", bridge, StringComparison.Ordinal);
        Assert.Contains("'srcdoc'", bridge, StringComparison.Ordinal);
        Assert.DoesNotContain("</script>", bridge, StringComparison.OrdinalIgnoreCase);
    }
}
