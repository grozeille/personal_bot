using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using SkiaSharp;
using TabletApp.Vision;
using Windows.Graphics.Imaging;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.MediaProperties;

namespace MuseTablet.Muse;

internal sealed record MuseSpeakerLookResult(
    bool FoundFace,
    bool HeadConnected,
    double Yaw,
    double Pitch,
    byte[]? FaceJpegBytes = null);

internal sealed record MuseFaceFramingStep(
    bool ShouldCapture,
    bool FaceFramed,
    double? MoveYaw,
    double? MovePitch,
    bool HasFace,
    double SettleDelayMs = 0.0);

/// <summary>
/// Contrôleur pur et déterministe de cadrage de visage pour le bras Pan/Tilt :
/// - Centre le visage principal horizontalement et le place dans le tiers supérieur avec marge au-dessus des cheveux
/// - Anticipe l'angle exact via le FOV caméra et attend la stabilisation réelle du servo avant la mesure suivante
/// - Balaie en yaw si aucun visage n'est visible au départ
/// - Déclenche la capture après stabilité (~300 ms) ou expiration du timeout de sécurité.
/// </summary>
internal sealed class MuseFaceFramingController
{
    public const double HorizontalFovDeg = 60.0;
    public const double VerticalFovDeg = 45.0;
    public const double Gain = 0.85;
    public const double MaxStepDeg = 35.0;
    public const double MoveDeadbandDeg = 1.8;
    public const double TargetXNorm = 0.50;
    public const double TargetYNorm = 0.28;
    public const double HeadroomMarginNorm = 0.12;
    public const double CenterToleranceX = 0.06;
    public const double CenterToleranceY = 0.07;
    public const double StableHoldMs = 300.0;
    public const int MinCenteredFrames = 2;
    public const double CommandCooldownMs = 220.0;
    public const double NoFaceSweepDelayMs = 250.0;
    public const double SweepStopHoldMs = 950.0;
    public const double MaxFramingMs = 11000.0;
    public const double MaxNoHeadWaitMs = 1200.0;
    public const double MinYawDeg = -90.0;
    public const double MaxYawDeg = 90.0;
    public const double MinPitchDeg = MuseHeadController.MinGesturePitchDeg;
    public const double MaxPitchDeg = MuseHeadController.MaxPitchDeg;
    public const double SearchLowPitchDeg = MuseHeadController.ActiveRestPitchDeg; // +45° : enfant / adulte assis
    public const double SearchHighPitchDeg = 68.0;                                 // +68° : adulte debout (sous le plafond +90°)

    private static readonly double[] SweepWaypoints = { -35.0, 35.0, -65.0, 65.0, 0.0 };

    private readonly bool _headConnected;
    private readonly double _yawSign;
    private readonly double _pitchSign;
    private readonly bool _adjustPitch;
    private readonly (double Yaw, double? Pitch)[] _sweepPoses;
    private readonly double _centerToleranceX;
    private readonly double _centerToleranceY;
    private readonly int _minCenteredFrames;
    private readonly double _stableHoldMs;
    private readonly double _maxFramingMs;
    private readonly bool _stopAfterSweepExhausted;
    private readonly int _minNoFaceFramesBeforeSweep;
    private readonly DateTime _startedUtc;
    private DateTime _lastCmdUtc = DateTime.MinValue;
    private DateTime _nextTrackCmdUtc = DateTime.MinValue;
    private DateTime _nextSweepCmdUtc = DateTime.MinValue;
    private DateTime? _centeredSinceUtc;
    private int _centeredCount;
    private int _noFaceCount;
    private int _sweepIdx;

    public double CurrentYaw { get; private set; }
    public double CurrentPitch { get; private set; }
    public bool HeadConnected => _headConnected;
    public double YawSign => _yawSign;
    public double PitchSign => _pitchSign;

    public MuseFaceFramingController(
        bool headConnected,
        double initialYaw,
        double initialPitch,
        DateTime startedUtc,
        double? yawSignOverride = null,
        double? pitchSignOverride = null,
        bool adjustPitch = true,
        double[]? sweepWaypoints = null,
        double? centerToleranceX = null,
        double? centerToleranceY = null,
        int? minCenteredFrames = null,
        double? stableHoldMs = null,
        double? maxFramingMs = null,
        bool stopAfterSweepExhausted = false,
        int minNoFaceFramesBeforeSweep = 1,
        (double Yaw, double? Pitch)[]? sweepPoses = null)
    {
        _headConnected = headConnected;
        CurrentYaw = Math.Clamp(initialYaw, MinYawDeg, MaxYawDeg);
        CurrentPitch = Math.Clamp(initialPitch, MinPitchDeg, MaxPitchDeg);
        _startedUtc = startedUtc;
        _yawSign = yawSignOverride ?? ReadSignEnv("MUSE_FACE_FRAME_YAW_SIGN", -1.0);
        _pitchSign = pitchSignOverride ?? ReadSignEnv("MUSE_FACE_FRAME_PITCH_SIGN", -1.0);
        _adjustPitch = adjustPitch;
        if (sweepPoses is { Length: > 0 })
        {
            _sweepPoses = sweepPoses;
        }
        else
        {
            double[] yaws = sweepWaypoints is { Length: > 0 } ? sweepWaypoints : SweepWaypoints;
            _sweepPoses = yaws
                .Select(y => (y, _adjustPitch ? (double?)SearchLowPitchDeg : null))
                .ToArray();
        }
        _centerToleranceX = centerToleranceX ?? CenterToleranceX;
        _centerToleranceY = centerToleranceY ?? CenterToleranceY;
        _minCenteredFrames = minCenteredFrames ?? MinCenteredFrames;
        _stableHoldMs = stableHoldMs ?? StableHoldMs;
        _maxFramingMs = maxFramingMs ?? MaxFramingMs;
        _stopAfterSweepExhausted = stopAfterSweepExhausted;
        _minNoFaceFramesBeforeSweep = Math.Max(1, minNoFaceFramesBeforeSweep);
    }

    internal static double[] BuildReducedSweepWaypoints(double initialYaw)
    {
        double returnYaw = Math.Clamp(initialYaw, MinYawDeg, MaxYawDeg);
        return initialYaw <= -15.0
            ? new[] { 0.0, 40.0, returnYaw }
            : initialYaw >= 15.0
                ? new[] { 0.0, -40.0, returnYaw }
                : new[] { -40.0, 40.0, returnYaw };
    }

    internal static double[] BuildWideSweepWaypoints(double initialYaw)
    {
        double returnYaw = Math.Clamp(initialYaw, MinYawDeg, MaxYawDeg);
        return initialYaw <= -15.0
            ? new[] { 0.0, 35.0, -65.0, 65.0, returnYaw }
            : initialYaw >= 15.0
                ? new[] { 0.0, -35.0, 65.0, -65.0, returnYaw }
                : new[] { -35.0, 35.0, -65.0, 65.0, returnYaw };
    }

    internal static double ComputeTargetYNorm(DetectedFace face, int frameHeight)
    {
        if (frameHeight <= 0 || face.Height <= 0f) return TargetYNorm;
        // YuNet bbox.Y démarre vers le haut du front ; le sommet du crâne/cheveux est ~0.22 * bbox.Height au-dessus
        double hairTopPx = face.Y - 0.22 * face.Height;
        double eyeBelowHairNorm = Math.Clamp((face.TargetY - hairTopPx) / frameHeight, 0.08, 0.25);
        return Math.Clamp(HeadroomMarginNorm + eyeBelowHairNorm, 0.24, 0.36);
    }

    /// <summary>
    /// Balayage serpentin sur 2 hauteurs : bas gauche → bas droite → haut droite → haut gauche,
    /// puis retour propre au repos actif (yaw 0°, pitch +45°). Évite de regarder la table ou le plafond.
    /// </summary>
    internal static (double Yaw, double? Pitch)[] BuildTwoRowSweepWaypoints(double yawSpan = 40.0)
    {
        double span = Math.Clamp(Math.Abs(yawSpan), 15.0, 75.0);
        return new (double Yaw, double? Pitch)[]
        {
            ( span, SearchLowPitchDeg),
            (-span, SearchLowPitchDeg),
            (-span, SearchHighPitchDeg),
            ( span, SearchHighPitchDeg),
            ( 0.0,  SearchLowPitchDeg),
        };
    }

    internal static double EstimateServoSettleMs(double deltaYawDeg, double deltaPitchDeg)
    {
        double absDelta = Math.Max(Math.Abs(deltaYawDeg), Math.Abs(deltaPitchDeg));
        if (absDelta < 0.5) return 280.0;
        // PiServoServer stepAxis freine en exponentielle vLin = 4.2 * dist jusqu'à 0.25°
        // (+ rampe/croisière + stabilisation pince Ulanzi & purge des frames floues ~400 ms).
        double tailMs = Math.Log(Math.Max(absDelta, 0.5) / 0.25) / 4.2 * 1000.0;
        double cruiseMs = Math.Max(Math.Abs(deltaYawDeg) / 110.0, Math.Abs(deltaPitchDeg) / 90.0) * 1000.0;
        return Math.Clamp(400.0 + tailMs + cruiseMs * 0.5, 650.0, 2200.0);
    }

    public MuseFaceFramingStep Update(
        DateTime nowUtc,
        int frameWidth,
        int frameHeight,
        IReadOnlyList<DetectedFace> faces)
    {
        double elapsedMs = (nowUtc - _startedUtc).TotalMilliseconds;
        double maxMs = _headConnected ? _maxFramingMs : MaxNoHeadWaitMs;
        bool hasFace = faces is { Count: > 0 } && frameWidth > 0 && frameHeight > 0;
        bool isCentered = false;
        double? moveYaw = null;
        double? movePitch = null;
        double settleDelayMs = 0.0;

        if (hasFace)
        {
            _noFaceCount = 0;
            DetectedFace face = faces[0];
            double targetYNorm = ComputeTargetYNorm(face, frameHeight);
            double errX = (face.TargetX / frameWidth) - TargetXNorm;
            double errY = (face.TargetY / frameHeight) - targetYNorm;
            isCentered = _adjustPitch
                ? Math.Abs(errX) <= _centerToleranceX && Math.Abs(errY) <= _centerToleranceY
                : Math.Abs(errX) <= _centerToleranceX;

            if (!_headConnected)
            {
                _centeredCount++;
                _centeredSinceUtc ??= nowUtc;
                if ((nowUtc - _centeredSinceUtc.Value).TotalMilliseconds >= 200.0)
                {
                    return new MuseFaceFramingStep(true, isCentered, null, null, true);
                }
            }
            else if (isCentered)
            {
                _centeredCount++;
                _centeredSinceUtc ??= nowUtc;
                if (_centeredCount >= _minCenteredFrames
                    && (nowUtc - _centeredSinceUtc.Value).TotalMilliseconds >= _stableHoldMs)
                {
                    return new MuseFaceFramingStep(true, true, null, null, true);
                }
            }
            else
            {
                _centeredCount = 0;
                _centeredSinceUtc = null;
                if (nowUtc >= _nextTrackCmdUtc)
                {
                    double prevYaw = CurrentYaw;
                    double prevPitch = CurrentPitch;
                    double dYaw = Math.Clamp(_yawSign * errX * HorizontalFovDeg * Gain, -MaxStepDeg, MaxStepDeg);
                    double dPitch = _adjustPitch
                        ? Math.Clamp(_pitchSign * errY * VerticalFovDeg * Gain, -MaxStepDeg, MaxStepDeg)
                        : 0.0;
                    if (Math.Abs(dYaw) >= MoveDeadbandDeg || (_adjustPitch && Math.Abs(dPitch) >= MoveDeadbandDeg))
                    {
                        double nextYaw = Math.Clamp(CurrentYaw + dYaw, MinYawDeg, MaxYawDeg);
                        double nextPitch = _adjustPitch
                            ? Math.Clamp(CurrentPitch + dPitch, MinPitchDeg, MaxPitchDeg)
                            : CurrentPitch;
                        if (Math.Abs(nextYaw - CurrentYaw) >= 0.5 || (_adjustPitch && Math.Abs(nextPitch - CurrentPitch) >= 0.5))
                        {
                            settleDelayMs = EstimateServoSettleMs(nextYaw - prevYaw, _adjustPitch ? nextPitch - prevPitch : 0.0);
                            CurrentYaw = nextYaw;
                            CurrentPitch = nextPitch;
                            moveYaw = nextYaw;
                            movePitch = _adjustPitch ? nextPitch : null;
                            _lastCmdUtc = nowUtc;
                            _nextTrackCmdUtc = nowUtc.AddMilliseconds(settleDelayMs);
                            _nextSweepCmdUtc = nowUtc.AddMilliseconds(Math.Max(SweepStopHoldMs, settleDelayMs + 250.0));
                            _noFaceCount = 0;
                        }
                    }
                }
            }
        }
        else
        {
            _centeredCount = 0;
            _centeredSinceUtc = null;
            _noFaceCount++;
            if (_headConnected
                && elapsedMs >= NoFaceSweepDelayMs
                && _noFaceCount >= _minNoFaceFramesBeforeSweep
                && _sweepIdx < _sweepPoses.Length)
            {
                bool readyToSweep = _sweepIdx == 0
                    ? (_lastCmdUtc == DateTime.MinValue || nowUtc >= _lastCmdUtc.AddMilliseconds(CommandCooldownMs))
                    : nowUtc >= _nextSweepCmdUtc;
                if (readyToSweep)
                {
                    double prevYaw = CurrentYaw;
                    double prevPitch = CurrentPitch;
                    (double targetYaw, double? targetPitch) = _sweepPoses[_sweepIdx++];
                    double nextYaw = Math.Clamp(targetYaw, MinYawDeg, MaxYawDeg);
                    double nextPitch = _adjustPitch && targetPitch.HasValue
                        ? Math.Clamp(targetPitch.Value, MinPitchDeg, MaxPitchDeg)
                        : CurrentPitch;
                    double deltaYaw = Math.Abs(nextYaw - prevYaw);
                    settleDelayMs = EstimateServoSettleMs(deltaYaw, _adjustPitch ? nextPitch - prevPitch : 0.0);
                    CurrentYaw = nextYaw;
                    CurrentPitch = nextPitch;
                    moveYaw = nextYaw;
                    movePitch = _adjustPitch ? nextPitch : null;
                    _lastCmdUtc = nowUtc;
                    _nextTrackCmdUtc = nowUtc.AddMilliseconds(CommandCooldownMs);
                    _nextSweepCmdUtc = nowUtc.AddMilliseconds(Math.Max(SweepStopHoldMs, settleDelayMs + 400.0));
                    _noFaceCount = 0;
                    if (_stopAfterSweepExhausted && _sweepIdx >= _sweepPoses.Length)
                    {
                        return new MuseFaceFramingStep(true, false, moveYaw, movePitch, false, settleDelayMs);
                    }
                }
            }
        }

        if (elapsedMs >= maxMs)
        {
            return new MuseFaceFramingStep(true, isCentered, null, null, hasFace, settleDelayMs);
        }

        return new MuseFaceFramingStep(false, isCentered, moveYaw, movePitch, hasFace, settleDelayMs);
    }

    private static double ReadSignEnv(string name, double fallback)
    {
        string? raw = Environment.GetEnvironmentVariable(name)?.Trim();
        return raw switch
        {
            "+1" or "1" => 1.0,
            "-1" => -1.0,
            _ => fallback,
        };
    }
}

/// <summary>
/// Exécute la boucle locale temps réel webcam (MediaFrameReader Bgra8) + ONNX YuNet + pilotage TCP Pi.
/// La caméra et la session ONNX ne vivent que pendant la séquence de cadrage puis sont libérées aussitôt.
/// </summary>
internal static class MuseFaceFramer
{
    private sealed record FramedRaw(byte[] Pixels, int Width, int Height, double Luma, int FacesCount, bool FaceFramed);

    private static readonly object ActiveLookLock = new();
    private static CancellationTokenSource? _activeLookCts;

    internal static bool IsCameraFramingActive => MuseDeviceTools.HighResCameraGate.CurrentCount == 0;

    /// <summary>True pendant un `LookAtSpeakerAsync` en cours (garde-fou des réflexes de geste).</summary>
    internal static bool IsSpeakerLookActive
    {
        get { lock (ActiveLookLock) return _activeLookCts is not null; }
    }

    internal static byte[]? EncodeSpeakerFaceCropJpeg(
        byte[] bgraPixels,
        int width,
        int height,
        double avgLuma,
        DetectedFace face,
        int maxDim = 384,
        int jpegQuality = 82)
    {
        if (bgraPixels is null || width <= 0 || height <= 0 || bgraPixels.Length < width * height * 4)
        {
            return null;
        }
        if (face.Width <= 0f || face.Height <= 0f || maxDim <= 0)
        {
            return null;
        }

        byte[] work = new byte[width * height * 4];
        Buffer.BlockCopy(bgraPixels, 0, work, 0, work.Length);
        CameraCapture.ApplyAutoGammaIfDark(work, avgLuma);

        var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var src = new SKBitmap(info);
        Marshal.Copy(work, 0, src.GetPixels(), work.Length);

        double cx = face.X + face.Width * 0.5;
        double halfW = Math.Max(face.Width * 1.4, 110.0);
        int x0 = Math.Clamp((int)Math.Floor(cx - halfW), 0, width - 1);
        int x1 = Math.Clamp((int)Math.Ceiling(cx + halfW), x0 + 1, width);
        int y0 = Math.Clamp((int)Math.Floor(face.Y - face.Height * 0.75), 0, height - 1);
        int y1 = Math.Clamp((int)Math.Ceiling(face.Y + face.Height * 1.85), y0 + 1, height);

        int cropW = Math.Max(1, x1 - x0);
        int cropH = Math.Max(1, y1 - y0);
        double scale = Math.Min(1.0, (double)maxDim / Math.Max(cropW, cropH));
        int outW = Math.Max(1, (int)Math.Round(cropW * scale));
        int outH = Math.Max(1, (int)Math.Round(cropH * scale));

        using var dst = new SKBitmap(new SKImageInfo(outW, outH, SKColorType.Bgra8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(dst))
        {
            var srcRect = new SKRect(x0, y0, x1, y1);
            var dstRect = new SKRect(0, 0, outW, outH);
            using var paint = new SKPaint { IsAntialias = true };
            canvas.DrawBitmap(src, srcRect, dstRect, paint);
        }
        using SKData? data = dst.Encode(SKEncodedImageFormat.Jpeg, Math.Clamp(jpegQuality, 40, 95));
        return data?.ToArray();
    }

    public static void CancelActiveSpeakerLook()
    {
        CancellationTokenSource? toCancel;
        lock (ActiveLookLock)
        {
            toCancel = _activeLookCts;
            _activeLookCts = null;
        }
        if (toCancel is not null)
        {
            try { toCancel.Cancel(); } catch { }
        }
    }

    /// <summary>
    /// Recherche rapide (1 fois en début de conversation, pendant que Muse réfléchit) :
    /// utilise 640×480 Realtime, ajuste uniquement le pan (yaw) sur un balayage réduit ±40°,
    /// verrouille l'ancre de gestes puis referme caméra et ONNX aussitôt (zéro JPEG encodé).
    /// </summary>
    public static async Task<MuseSpeakerLookResult?> LookAtSpeakerAsync(
        MuseHeadController head,
        CancellationToken ct = default,
        Action<string>? log = null,
        bool adjustPitch = false,
        bool wideSweep = false)
    {
        CancellationTokenSource? prev;
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lock (ActiveLookLock)
        {
            prev = _activeLookCts;
            _activeLookCts = linkedCts;
        }
        if (prev is not null)
        {
            try { prev.Cancel(); } catch { }
        }

        CancellationToken linkedCt = linkedCts.Token;
        bool gateAcquired = false;
        DateTime callStartedUtc = DateTime.UtcNow;
        try
        {
            await MuseDeviceTools.HighResCameraGate.WaitAsync(linkedCt).ConfigureAwait(false);
            gateAcquired = true;

            MuseHeadPoseState initialPose = await head.TryPingPoseAsync(linkedCt).ConfigureAwait(false);
            if (!initialPose.Connected)
            {
                log?.Invoke("SpeakerLook skipped: tête non connectée");
                return new MuseSpeakerLookResult(false, false, initialPose.Yaw, initialPose.Pitch);
            }

            IReadOnlyList<CameraDeviceInfo> devices = await CameraCapture.ListCamerasAsync(linkedCt).ConfigureAwait(false);
            string? preferred = CameraCapture.ResolvePreferredName(CameraFacing.Front);
            CameraDeviceInfo? selected = CameraCapture.SelectDevice(devices, CameraFacing.Front, preferred);
            if (selected is null)
            {
                log?.Invoke("SpeakerLook: aucune caméra frontale trouvée");
                return new MuseSpeakerLookResult(false, true, initialPose.Yaw, initialPose.Pitch);
            }

            // Seuil légèrement plus souple (0.50) pour le suivi de regard local (contre-jour, lunettes, visage légèrement tourné).
            using MuseYuNetFaceDetector detector = MuseYuNetFaceDetector.CreateDefault(scoreThreshold: 0.50f);
            using var capture = new MediaCapture();
            var settings = new MediaCaptureInitializationSettings
            {
                VideoDeviceId = selected.Id,
                StreamingCaptureMode = StreamingCaptureMode.Video,
                MemoryPreference = MediaCaptureMemoryPreference.Cpu,
            };
            await capture.InitializeAsync(settings).AsTask(linkedCt).ConfigureAwait(false);
            try { capture.VideoDeviceController?.Exposure?.TrySetAuto(true); } catch { }
            try { capture.VideoDeviceController?.WhiteBalance?.TrySetAuto(true); } catch { }

            MediaFrameSource? source = capture.FrameSources.Values
                .FirstOrDefault(s => s.Info.SourceKind == MediaFrameSourceKind.Color);
            if (source is null)
            {
                log?.Invoke("SpeakerLook: aucune source couleur trouvée");
                return new MuseSpeakerLookResult(false, true, initialPose.Yaw, initialPose.Pitch);
            }

            // Préfère <= 640×480 >= 10 fps (ultra-léger sur Atom Z3740D), sinon <= 1280×960 >= 10 fps / >= 5 fps
            MediaFrameFormat? bestFormat = source.SupportedFormats
                .Where(f => f.VideoFormat is not null && f.VideoFormat.Width > 0 && f.VideoFormat.Height > 0
                    && f.VideoFormat.Width <= 1280 && f.VideoFormat.Height <= 960)
                .OrderByDescending(f =>
                {
                    double fps = f.FrameRate is { Denominator: > 0 } ? (double)f.FrameRate.Numerator / f.FrameRate.Denominator : 0.0;
                    if (fps >= 10.0 && f.VideoFormat.Width <= 640 && f.VideoFormat.Height <= 480) return 3;
                    if (fps >= 10.0) return 2;
                    return fps >= 5.0 ? 1 : 0;
                })
                .ThenByDescending(f => (long)f.VideoFormat.Width * f.VideoFormat.Height)
                .ThenByDescending(f => f.FrameRate is { Denominator: > 0 } ? (double)f.FrameRate.Numerator / f.FrameRate.Denominator : 0.0)
                .FirstOrDefault();

            if (bestFormat is not null)
            {
                try { await source.SetFormatAsync(bestFormat).AsTask(linkedCt).ConfigureAwait(false); } catch { }
            }

            (double Yaw, double? Pitch)[]? sweepPoses = adjustPitch
                ? MuseFaceFramingController.BuildTwoRowSweepWaypoints(wideSweep ? 55.0 : 40.0)
                : null;
            double[] sweep = wideSweep
                ? MuseFaceFramingController.BuildWideSweepWaypoints(initialPose.Yaw)
                : MuseFaceFramingController.BuildReducedSweepWaypoints(initialPose.Yaw);
            string sweepDesc = sweepPoses is not null
                ? string.Join(",", sweepPoses.Select(p => $"({p.Yaw:F0},{p.Pitch:F0})"))
                : string.Join(",", sweep.Select(v => v.ToString("F0", CultureInfo.InvariantCulture)));
            MediaFrameFormat? activeFmt = source.CurrentFormat ?? bestFormat;
            double activeFps = activeFmt?.FrameRate is { Denominator: > 0 }
                ? (double)activeFmt.FrameRate.Numerator / activeFmt.FrameRate.Denominator
                : 0.0;
            log?.Invoke(string.Format(
                CultureInfo.InvariantCulture,
                "SpeakerLook start: cam='{0}' fmt={1}x{2}@{3:F1}fps initPose=(yaw={4:F1}, pitch={5:F1}) sweep=[{6}]",
                selected.Name,
                activeFmt?.VideoFormat?.Width ?? 0,
                activeFmt?.VideoFormat?.Height ?? 0,
                activeFps,
                initialPose.Yaw,
                initialPose.Pitch,
                sweepDesc));

            using MediaFrameReader reader = await capture.CreateFrameReaderAsync(source, MediaEncodingSubtypes.Bgra8)
                .AsTask(linkedCt).ConfigureAwait(false);
            reader.AcquisitionMode = MediaFrameReaderAcquisitionMode.Realtime;

            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            DateTime startedUtc = DateTime.UtcNow;
            MuseFaceFramingController? controller = null;
            int framesSeen = 0;
            int processing = 0;
            long ignoreFramesUntilTicks = 0;
            bool sawAnyFace = false;
            byte[]? bestFacePixels = null;
            int bestFaceW = 0;
            int bestFaceH = 0;
            double bestFaceLuma = 0.0;
            DetectedFace? bestFace = null;
            bool bestFaceCentered = false;
            float bestFaceScore = -1f;
            Task lastMoveTask = Task.CompletedTask;

            reader.FrameArrived += (sender, _) =>
            {
                if (tcs.Task.IsCompleted || linkedCt.IsCancellationRequested) return;
                if (controller is not null && DateTime.UtcNow.Ticks < Volatile.Read(ref ignoreFramesUntilTicks)) return;
                if (Interlocked.CompareExchange(ref processing, 1, 0) != 0) return;

                try
                {
                    byte[] pixels;
                    int w;
                    int h;
                    using (MediaFrameReference? frame = sender.TryAcquireLatestFrame())
                    {
                        using SoftwareBitmap? sb = frame?.VideoMediaFrame?.SoftwareBitmap;
                        if (sb is null) return;

                        bool needsConvert = sb.BitmapPixelFormat != BitmapPixelFormat.Bgra8;
                        SoftwareBitmap? converted = needsConvert
                            ? SoftwareBitmap.Convert(sb, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied)
                            : null;
                        try
                        {
                            SoftwareBitmap bgra = converted ?? sb;
                            w = bgra.PixelWidth;
                            h = bgra.PixelHeight;
                            pixels = new byte[w * h * 4];
                            bgra.CopyToBuffer(System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsBuffer(pixels));
                        }
                        finally
                        {
                            converted?.Dispose();
                        }
                    }

                    framesSeen++;
                    DateTime nowUtc = DateTime.UtcNow;
                    double elapsedMs = (nowUtc - startedUtc).TotalMilliseconds;
                    double avgLuma = CameraCapture.MeasureAverageLuma(pixels);

                    bool warmedUp = (framesSeen >= 4 && elapsedMs >= 350.0 && avgLuma >= 12.0) || elapsedMs >= 1100.0;
                    if (!warmedUp) return;

                    controller ??= new MuseFaceFramingController(
                        headConnected: true,
                        initialYaw: initialPose.Yaw,
                        initialPitch: initialPose.Pitch,
                        startedUtc: nowUtc,
                        adjustPitch: adjustPitch,
                        sweepWaypoints: sweep,
                        centerToleranceX: adjustPitch ? 0.09 : 0.10,
                        centerToleranceY: adjustPitch ? 0.10 : null,
                        minCenteredFrames: 1,
                        stableHoldMs: 0.0,
                        maxFramingMs: wideSweep ? 16000.0 : 14500.0,
                        stopAfterSweepExhausted: true,
                        minNoFaceFramesBeforeSweep: 2,
                        sweepPoses: sweepPoses);

                    var sw = Stopwatch.StartNew();
                    IReadOnlyList<DetectedFace> faces = detector.DetectFromBgra(pixels, w, h);
                    sw.Stop();
                    DateTime postInferUtc = DateTime.UtcNow;
                    MuseFaceFramingStep step = controller.Update(postInferUtc, w, h, faces);
                    if (faces.Count > 0)
                    {
                        sawAnyFace = true;
                        DetectedFace f0 = faces[0];
                        if (bestFace is null || step.FaceFramed || (!bestFaceCentered && f0.Score > bestFaceScore))
                        {
                            bestFacePixels = pixels;
                            bestFaceW = w;
                            bestFaceH = h;
                            bestFaceLuma = avgLuma;
                            bestFace = f0;
                            bestFaceCentered = step.FaceFramed;
                            bestFaceScore = f0.Score;
                        }
                    }

                    bool hasMove = step.MoveYaw.HasValue || step.MovePitch.HasValue;
                    string faceInfo = faces.Count > 0
                        ? string.Format(
                            CultureInfo.InvariantCulture,
                            " x={0:F2} score={1:F2} errX={2:+0.00;-0.00;0.00}",
                            faces[0].TargetX / w,
                            faces[0].Score,
                            faces[0].TargetX / w - MuseFaceFramingController.TargetXNorm)
                        : "";
                    string moveInfo = hasMove
                        ? string.Format(
                            CultureInfo.InvariantCulture,
                            " -> move yaw={0:F1} settle={1:F0}ms",
                            step.MoveYaw ?? controller.CurrentYaw,
                            step.SettleDelayMs)
                        : "";
                    log?.Invoke(string.Format(
                        CultureInfo.InvariantCulture,
                        "SpeakerLook t={0:F0}ms infer={1}ms luma={2:F0} pitch={3:F1} maxScore={4:F2} faces={5}{6}{7} centered={8} done={9}",
                        (postInferUtc - startedUtc).TotalMilliseconds, sw.ElapsedMilliseconds, avgLuma, controller.CurrentPitch, detector.LastMaxScore, faces.Count, faceInfo, moveInfo, step.FaceFramed, step.ShouldCapture));

                    if (hasMove && !linkedCt.IsCancellationRequested)
                    {
                        double? my = step.MoveYaw;
                        double? mp = step.MovePitch;
                        double settleMs = step.SettleDelayMs > 0.0 ? step.SettleDelayMs : 350.0;
                        Volatile.Write(ref ignoreFramesUntilTicks, DateTime.UtcNow.AddMilliseconds(settleMs).Ticks);
                        lastMoveTask = Task.Run(async () =>
                        {
                            try
                            {
                                await head.SendPoseAsync(my, mp, null, CancellationToken.None).ConfigureAwait(false);
                                long newUntil = DateTime.UtcNow.AddMilliseconds(settleMs).Ticks;
                                if (newUntil > Volatile.Read(ref ignoreFramesUntilTicks))
                                {
                                    Volatile.Write(ref ignoreFramesUntilTicks, newUntil);
                                }
                            }
                            catch (Exception ex) { log?.Invoke($"SpeakerLook move error: {ex.GetType().Name}: {ex.Message}"); }
                        }, CancellationToken.None);
                    }

                    if (step.ShouldCapture)
                    {
                        tcs.TrySetResult(step.HasFace || sawAnyFace);
                    }
                }
                catch (Exception ex)
                {
                    log?.Invoke($"SpeakerLook error: {ex.GetType().Name}: {ex.Message}");
                }
                finally
                {
                    Volatile.Write(ref processing, 0);
                }
            };

            MediaFrameReaderStartStatus status = await reader.StartAsync().AsTask(linkedCt).ConfigureAwait(false);
            if (status != MediaFrameReaderStartStatus.Success)
            {
                log?.Invoke($"SpeakerLook: reader.StartAsync status={status}");
                return new MuseSpeakerLookResult(false, true, initialPose.Yaw, initialPose.Pitch);
            }

            bool foundFace;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(linkedCt);
                timeout.CancelAfter(TimeSpan.FromMilliseconds(wideSweep ? 19000.0 : 17500.0));
                using var reg = timeout.Token.Register(() => tcs.TrySetCanceled(timeout.Token));
                foundFace = await tcs.Task.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!linkedCt.IsCancellationRequested)
            {
                foundFace = sawAnyFace;
            }
            finally
            {
                try { await reader.StopAsync().AsTask(CancellationToken.None).ConfigureAwait(false); } catch { }
            }

            try { await lastMoveTask.ConfigureAwait(false); } catch { }

            double finalYaw = controller?.CurrentYaw ?? initialPose.Yaw;
            double finalPitch = controller?.CurrentPitch ?? initialPose.Pitch;
            head.GestureAnchorYawDeg = finalYaw;
            head.GestureAnchorPitchDeg = finalPitch;

            byte[]? faceJpeg = null;
            if (bestFacePixels is not null && bestFace is not null)
            {
                try
                {
                    faceJpeg = EncodeSpeakerFaceCropJpeg(bestFacePixels, bestFaceW, bestFaceH, bestFaceLuma, bestFace);
                }
                catch (Exception ex)
                {
                    log?.Invoke($"SpeakerLook face crop error: {ex.GetType().Name}: {ex.Message}");
                }
            }

            log?.Invoke(string.Format(
                CultureInfo.InvariantCulture,
                "SpeakerLook done: found={0} yaw={1:F1} pitch={2:F1} anchor=(yaw={3:F1}, pitch={4:F1}) faceJpegBytes={5} elapsedMs={6:F0}",
                foundFace, finalYaw, finalPitch, head.GestureAnchorYawDeg, head.GestureAnchorPitchDeg, faceJpeg?.Length ?? 0, (DateTime.UtcNow - callStartedUtc).TotalMilliseconds));
            return new MuseSpeakerLookResult(foundFace, true, finalYaw, finalPitch, faceJpeg);
        }
        catch (OperationCanceledException)
        {
            log?.Invoke("SpeakerLook cancelled");
            return null;
        }
        catch (Exception ex)
        {
            log?.Invoke($"SpeakerLook error: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
        finally
        {
            lock (ActiveLookLock)
            {
                if (ReferenceEquals(_activeLookCts, linkedCts))
                {
                    _activeLookCts = null;
                }
            }
            if (gateAcquired)
            {
                MuseDeviceTools.HighResCameraGate.Release();
            }
        }
    }

    public static async Task<MuseCameraCaptureResult?> CaptureWithFaceFramingAsync(
        CameraFacing facing,
        MuseHeadController head,
        bool allowHeadMove,
        CancellationToken ct = default,
        Action<string>? log = null)
    {
        await MuseDeviceTools.HighResCameraGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            IReadOnlyList<CameraDeviceInfo> devices = await CameraCapture.ListCamerasAsync(ct).ConfigureAwait(false);
            string? preferred = CameraCapture.ResolvePreferredName(facing);
            CameraDeviceInfo? selected = CameraCapture.SelectDevice(devices, facing, preferred);
            if (selected is null)
            {
                log?.Invoke($"FaceFrame: aucune caméra trouvée (facing={facing})");
                return null;
            }

            MuseHeadPoseState initialPose = allowHeadMove
                ? await head.TryPingPoseAsync(ct).ConfigureAwait(false)
                : new MuseHeadPoseState(false, 0.0, MuseHeadController.ActiveRestPitchDeg, 0.0);

            // Seuil légèrement plus souple (0.50) pour le suivi de regard local (contre-jour, lunettes, visage légèrement tourné).
            using MuseYuNetFaceDetector detector = MuseYuNetFaceDetector.CreateDefault(scoreThreshold: 0.50f);
            using var capture = new MediaCapture();
            var settings = new MediaCaptureInitializationSettings
            {
                VideoDeviceId = selected.Id,
                StreamingCaptureMode = StreamingCaptureMode.Video,
                MemoryPreference = MediaCaptureMemoryPreference.Cpu,
            };
            await capture.InitializeAsync(settings).AsTask(ct).ConfigureAwait(false);
            try { capture.VideoDeviceController?.Exposure?.TrySetAuto(true); } catch { }
            try { capture.VideoDeviceController?.WhiteBalance?.TrySetAuto(true); } catch { }

            MediaFrameSource? source = capture.FrameSources.Values
                .FirstOrDefault(s => s.Info.SourceKind == MediaFrameSourceKind.Color);
            if (source is null)
            {
                log?.Invoke("FaceFrame: aucune source couleur trouvée");
                return null;
            }

            // Préfère <= 1280×960 à >= 10 fps (léger pour Atom Z3740D), sinon <= 2592×1944 >= 10 fps / >= 5 fps
            MediaFrameFormat? bestFormat = source.SupportedFormats
                .Where(f => f.VideoFormat is not null && f.VideoFormat.Width > 0 && f.VideoFormat.Height > 0
                    && f.VideoFormat.Width <= 2592 && f.VideoFormat.Height <= 1944)
                .OrderByDescending(f =>
                {
                    double fps = f.FrameRate is { Denominator: > 0 } ? (double)f.FrameRate.Numerator / f.FrameRate.Denominator : 0.0;
                    if (fps >= 10.0 && f.VideoFormat.Width <= 1280 && f.VideoFormat.Height <= 960) return 3;
                    if (fps >= 10.0) return 2;
                    return fps >= 5.0 ? 1 : 0;
                })
                .ThenByDescending(f => (long)f.VideoFormat.Width * f.VideoFormat.Height)
                .ThenByDescending(f => f.FrameRate is { Denominator: > 0 } ? (double)f.FrameRate.Numerator / f.FrameRate.Denominator : 0.0)
                .FirstOrDefault();

            if (bestFormat is not null)
            {
                try { await source.SetFormatAsync(bestFormat).AsTask(ct).ConfigureAwait(false); } catch { }
            }

            MediaFrameFormat? activeFmt = source.CurrentFormat ?? bestFormat;
            double activeFps = activeFmt?.FrameRate is { Denominator: > 0 }
                ? (double)activeFmt.FrameRate.Numerator / activeFmt.FrameRate.Denominator
                : 0.0;
            log?.Invoke(string.Format(
                CultureInfo.InvariantCulture,
                "FaceFrame start: cam='{0}' fmt={1}x{2}@{3:F1}fps headConnected={4} initPose=(yaw={5:F1}, pitch={6:F1}, roll={7:F1}) allowHeadMove={8}",
                selected.Name,
                activeFmt?.VideoFormat?.Width ?? 0,
                activeFmt?.VideoFormat?.Height ?? 0,
                activeFps,
                initialPose.Connected,
                initialPose.Yaw,
                initialPose.Pitch,
                initialPose.Roll,
                allowHeadMove));

            using MediaFrameReader reader = await capture.CreateFrameReaderAsync(source, MediaEncodingSubtypes.Bgra8)
                .AsTask(ct).ConfigureAwait(false);
            reader.AcquisitionMode = MediaFrameReaderAcquisitionMode.Realtime;

            var tcs = new TaskCompletionSource<FramedRaw>(TaskCreationOptions.RunContinuationsAsynchronously);
            DateTime startedUtc = DateTime.UtcNow;
            MuseFaceFramingController? controller = null;

            int framesSeen = 0;
            int processing = 0;
            long ignoreFramesUntilTicks = 0;
            bool loggedFirstFace = false;
            DateTime lastLogUtc = DateTime.MinValue;
            FramedRaw? latestFrame = null;
            FramedRaw? bestFaceFrame = null;

            reader.FrameArrived += (sender, _) =>
            {
                if (tcs.Task.IsCompleted) return;
                if (controller is not null && DateTime.UtcNow.Ticks < Volatile.Read(ref ignoreFramesUntilTicks)) return;
                if (Interlocked.CompareExchange(ref processing, 1, 0) != 0) return;

                try
                {
                    byte[] pixels;
                    int w;
                    int h;
                    using (MediaFrameReference? frame = sender.TryAcquireLatestFrame())
                    {
                        using SoftwareBitmap? sb = frame?.VideoMediaFrame?.SoftwareBitmap;
                        if (sb is null) return;

                        bool needsConvert = sb.BitmapPixelFormat != BitmapPixelFormat.Bgra8;
                        SoftwareBitmap? converted = needsConvert
                            ? SoftwareBitmap.Convert(sb, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied)
                            : null;
                        try
                        {
                            SoftwareBitmap bgra = converted ?? sb;
                            w = bgra.PixelWidth;
                            h = bgra.PixelHeight;
                            pixels = new byte[w * h * 4];
                            bgra.CopyToBuffer(System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsBuffer(pixels));
                        }
                        finally
                        {
                            converted?.Dispose();
                        }
                    }

                    framesSeen++;
                    DateTime nowUtc = DateTime.UtcNow;
                    double elapsedMs = (nowUtc - startedUtc).TotalMilliseconds;
                    double avgLuma = CameraCapture.MeasureAverageLuma(pixels);

                    var rawNoFace = new FramedRaw(pixels, w, h, avgLuma, 0, false);
                    latestFrame = rawNoFace;

                    bool warmedUp = (framesSeen >= 6 && elapsedMs >= 500.0 && avgLuma >= 12.0) || elapsedMs >= 1300.0;
                    if (!warmedUp) return;

                    if (controller is null)
                    {
                        controller = new MuseFaceFramingController(initialPose.Connected, initialPose.Yaw, initialPose.Pitch, nowUtc);
                        log?.Invoke(string.Format(
                            CultureInfo.InvariantCulture,
                            "FaceFrame warmup done: frames={0} warmupMs={1:F0} luma={2:F1} size={3}x{4} yawSign={5:F0} pitchSign={6:F0}",
                            framesSeen, elapsedMs, avgLuma, w, h, controller.YawSign, controller.PitchSign));
                    }

                    var sw = Stopwatch.StartNew();
                    IReadOnlyList<DetectedFace> faces = detector.DetectFromBgra(pixels, w, h);
                    sw.Stop();
                    DateTime postInferUtc = DateTime.UtcNow;
                    MuseFaceFramingStep step = controller.Update(postInferUtc, w, h, faces);

                    var currentFramed = new FramedRaw(pixels, w, h, avgLuma, faces.Count, step.FaceFramed);
                    latestFrame = currentFramed;
                    if (faces.Count > 0)
                    {
                        bestFaceFrame = currentFramed;
                    }

                    bool hasMove = step.MoveYaw.HasValue || step.MovePitch.HasValue;
                    bool firstFaceNow = faces.Count > 0 && !loggedFirstFace;
                    if (firstFaceNow) loggedFirstFace = true;
                    bool periodic = (postInferUtc - lastLogUtc).TotalMilliseconds >= 500.0;

                    if (hasMove || firstFaceNow || step.ShouldCapture || periodic)
                    {
                        lastLogUtc = postInferUtc;
                        string faceInfo = "";
                        if (faces.Count > 0)
                        {
                            DetectedFace f0 = faces[0];
                            double fx = f0.TargetX / w;
                            double fy = f0.TargetY / h;
                            double targetY = MuseFaceFramingController.ComputeTargetYNorm(f0, h);
                            double errX = fx - MuseFaceFramingController.TargetXNorm;
                            double errY = fy - targetY;
                            faceInfo = string.Format(
                                CultureInfo.InvariantCulture,
                                " x={0:F2} y={1:F2} targetY={2:F2} score={3:F2} errX={4:+0.00;-0.00;0.00} errY={5:+0.00;-0.00;0.00}",
                                fx, fy, targetY, f0.Score, errX, errY);
                        }
                        string moveInfo = hasMove
                            ? string.Format(
                                CultureInfo.InvariantCulture,
                                " -> move yaw={0:F1} pitch={1:F1} settle={2:F0}ms",
                                step.MoveYaw ?? controller.CurrentYaw,
                                step.MovePitch ?? controller.CurrentPitch,
                                step.SettleDelayMs)
                            : "";
                        log?.Invoke(string.Format(
                            CultureInfo.InvariantCulture,
                            "FaceFrame t={0:F0}ms infer={1}ms faces={2}{3}{4} centered={5} capture={6}",
                            (postInferUtc - startedUtc).TotalMilliseconds, sw.ElapsedMilliseconds, faces.Count, faceInfo, moveInfo, step.FaceFramed, step.ShouldCapture));
                    }

                    if (hasMove)
                    {
                        double? my = step.MoveYaw;
                        double? mp = step.MovePitch;
                        double settleMs = step.SettleDelayMs > 0.0 ? step.SettleDelayMs : 350.0;
                        Volatile.Write(ref ignoreFramesUntilTicks, DateTime.UtcNow.AddMilliseconds(settleMs).Ticks);
                        Task.Run(async () =>
                        {
                            try
                            {
                                await head.SendPoseAsync(my, mp, null, ct).ConfigureAwait(false);
                                long newUntil = DateTime.UtcNow.AddMilliseconds(settleMs).Ticks;
                                if (newUntil > Volatile.Read(ref ignoreFramesUntilTicks))
                                {
                                    Volatile.Write(ref ignoreFramesUntilTicks, newUntil);
                                }
                            }
                            catch (Exception ex) { log?.Invoke($"FaceFrame move error: {ex.GetType().Name}: {ex.Message}"); }
                        }, CancellationToken.None);
                    }

                    if (step.ShouldCapture)
                    {
                        FramedRaw winner = faces.Count > 0 ? currentFramed : (bestFaceFrame ?? currentFramed);
                        tcs.TrySetResult(winner);
                    }
                }
                catch (Exception ex)
                {
                    log?.Invoke($"FaceFrame error: {ex.GetType().Name}: {ex.Message}");
                }
                finally
                {
                    Volatile.Write(ref processing, 0);
                }
            };

            MediaFrameReaderStartStatus status = await reader.StartAsync().AsTask(ct).ConfigureAwait(false);
            if (status != MediaFrameReaderStartStatus.Success)
            {
                log?.Invoke($"FaceFrame: reader.StartAsync status={status}");
                return null;
            }

            FramedRaw? chosen = null;
            try
            {
                double maxWaitMs = (initialPose.Connected ? MuseFaceFramingController.MaxFramingMs : MuseFaceFramingController.MaxNoHeadWaitMs) + 3500.0;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromMilliseconds(maxWaitMs));
                using var reg = timeout.Token.Register(() =>
                {
                    FramedRaw? fallback = bestFaceFrame ?? latestFrame;
                    if (fallback is not null) tcs.TrySetResult(fallback);
                    else tcs.TrySetCanceled(timeout.Token);
                });
                chosen = await tcs.Task.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                chosen = bestFaceFrame ?? latestFrame;
            }
            finally
            {
                try { await reader.StopAsync().AsTask(CancellationToken.None).ConfigureAwait(false); } catch { }
            }

            if (chosen is not { } c)
            {
                log?.Invoke("FaceFrame: aucune frame capturée");
                return null;
            }

            CameraCapture.ApplyAutoGammaIfDark(c.Pixels, c.Luma);
            var info = new SKImageInfo(c.Width, c.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var bitmap = new SKBitmap(info);
            Marshal.Copy(c.Pixels, 0, bitmap.GetPixels(), c.Pixels.Length);

            byte[]? jpeg = MuseDeviceTools.EncodeBitmapUnderBudget(bitmap, MuseDeviceTools.MaxCameraJpegBytes);
            if (jpeg is not { Length: > 0 })
            {
                log?.Invoke("FaceFrame: encodage JPEG vide");
                return null;
            }

            double finalYaw = controller?.CurrentYaw ?? initialPose.Yaw;
            double finalPitch = controller?.CurrentPitch ?? initialPose.Pitch;
            log?.Invoke(string.Format(
                CultureInfo.InvariantCulture,
                "FaceFrame done: framed={0} faces={1} headConnected={2} yaw={3:F1} pitch={4:F1} jpegBytes={5}",
                c.FaceFramed, c.FacesCount, initialPose.Connected, finalYaw, finalPitch, jpeg.Length));

            return new MuseCameraCaptureResult(
                jpeg,
                facing == CameraFacing.Back ? "back" : "front",
                selected.Name,
                FaceFramed: c.FaceFramed,
                FacesCount: c.FacesCount,
                HeadConnected: initialPose.Connected,
                FinalYaw: initialPose.Connected ? finalYaw : null,
                FinalPitch: initialPose.Connected ? finalPitch : null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            log?.Invoke($"FaceFrame error: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
        finally
        {
            MuseDeviceTools.HighResCameraGate.Release();
        }
    }
}
