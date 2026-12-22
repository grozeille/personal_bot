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
    public const double MinPitchDeg = -45.0;
    public const double MaxPitchDeg = 45.0;

    private static readonly double[] SweepWaypoints = { -35.0, 35.0, -65.0, 65.0, 0.0 };

    private readonly bool _headConnected;
    private readonly double _yawSign;
    private readonly double _pitchSign;
    private readonly DateTime _startedUtc;
    private DateTime _lastCmdUtc = DateTime.MinValue;
    private DateTime _nextTrackCmdUtc = DateTime.MinValue;
    private DateTime _nextSweepCmdUtc = DateTime.MinValue;
    private DateTime? _centeredSinceUtc;
    private int _centeredCount;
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
        double? pitchSignOverride = null)
    {
        _headConnected = headConnected;
        CurrentYaw = Math.Clamp(initialYaw, MinYawDeg, MaxYawDeg);
        CurrentPitch = Math.Clamp(initialPitch, MinPitchDeg, MaxPitchDeg);
        _startedUtc = startedUtc;
        _yawSign = yawSignOverride ?? ReadSignEnv("MUSE_FACE_FRAME_YAW_SIGN", -1.0);
        _pitchSign = pitchSignOverride ?? ReadSignEnv("MUSE_FACE_FRAME_PITCH_SIGN", -1.0);
    }

    internal static double ComputeTargetYNorm(DetectedFace face, int frameHeight)
    {
        if (frameHeight <= 0 || face.Height <= 0f) return TargetYNorm;
        // YuNet bbox.Y démarre vers le haut du front ; le sommet du crâne/cheveux est ~0.22 * bbox.Height au-dessus
        double hairTopPx = face.Y - 0.22 * face.Height;
        double eyeBelowHairNorm = Math.Clamp((face.TargetY - hairTopPx) / frameHeight, 0.08, 0.25);
        return Math.Clamp(HeadroomMarginNorm + eyeBelowHairNorm, 0.24, 0.36);
    }

    internal static double EstimateServoSettleMs(double deltaYawDeg, double deltaPitchDeg)
    {
        double absDelta = Math.Max(Math.Abs(deltaYawDeg), Math.Abs(deltaPitchDeg));
        if (absDelta < 0.5) return 260.0;
        // PiServoServer stepAxis freine en exponentielle vLin = 4.2 * dist jusqu'à 0.25°
        // (+ rampe/croisière + latence pipeline caméra ~220 ms)
        double tailMs = Math.Log(Math.Max(absDelta, 0.5) / 0.25) / 4.2 * 1000.0;
        double cruiseMs = Math.Max(Math.Abs(deltaYawDeg) / 110.0, Math.Abs(deltaPitchDeg) / 90.0) * 1000.0;
        return Math.Clamp(220.0 + tailMs + cruiseMs * 0.5, 550.0, 1650.0);
    }

    public MuseFaceFramingStep Update(
        DateTime nowUtc,
        int frameWidth,
        int frameHeight,
        IReadOnlyList<DetectedFace> faces)
    {
        double elapsedMs = (nowUtc - _startedUtc).TotalMilliseconds;
        double maxMs = _headConnected ? MaxFramingMs : MaxNoHeadWaitMs;
        bool hasFace = faces is { Count: > 0 } && frameWidth > 0 && frameHeight > 0;
        bool isCentered = false;
        double? moveYaw = null;
        double? movePitch = null;
        double settleDelayMs = 0.0;

        if (hasFace)
        {
            DetectedFace face = faces[0];
            double targetYNorm = ComputeTargetYNorm(face, frameHeight);
            double errX = (face.TargetX / frameWidth) - TargetXNorm;
            double errY = (face.TargetY / frameHeight) - targetYNorm;
            isCentered = Math.Abs(errX) <= CenterToleranceX && Math.Abs(errY) <= CenterToleranceY;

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
                if (_centeredCount >= MinCenteredFrames
                    && (nowUtc - _centeredSinceUtc.Value).TotalMilliseconds >= StableHoldMs)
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
                    double dPitch = Math.Clamp(_pitchSign * errY * VerticalFovDeg * Gain, -MaxStepDeg, MaxStepDeg);
                    if (Math.Abs(dYaw) >= MoveDeadbandDeg || Math.Abs(dPitch) >= MoveDeadbandDeg)
                    {
                        double nextYaw = Math.Clamp(CurrentYaw + dYaw, MinYawDeg, MaxYawDeg);
                        double nextPitch = Math.Clamp(CurrentPitch + dPitch, MinPitchDeg, MaxPitchDeg);
                        if (Math.Abs(nextYaw - CurrentYaw) >= 0.5 || Math.Abs(nextPitch - CurrentPitch) >= 0.5)
                        {
                            settleDelayMs = EstimateServoSettleMs(nextYaw - prevYaw, nextPitch - prevPitch);
                            CurrentYaw = nextYaw;
                            CurrentPitch = nextPitch;
                            moveYaw = nextYaw;
                            movePitch = nextPitch;
                            _lastCmdUtc = nowUtc;
                            _nextTrackCmdUtc = nowUtc.AddMilliseconds(settleDelayMs);
                            _nextSweepCmdUtc = nowUtc.AddMilliseconds(Math.Max(SweepStopHoldMs, settleDelayMs + 250.0));
                        }
                    }
                }
            }
        }
        else
        {
            _centeredCount = 0;
            _centeredSinceUtc = null;
            if (_headConnected
                && elapsedMs >= NoFaceSweepDelayMs
                && _sweepIdx < SweepWaypoints.Length)
            {
                bool readyToSweep = _sweepIdx == 0
                    ? (_lastCmdUtc == DateTime.MinValue || nowUtc >= _lastCmdUtc.AddMilliseconds(CommandCooldownMs))
                    : nowUtc >= _nextSweepCmdUtc;
                if (readyToSweep)
                {
                    double prevYaw = CurrentYaw;
                    double prevPitch = CurrentPitch;
                    double nextYaw = Math.Clamp(SweepWaypoints[_sweepIdx++], MinYawDeg, MaxYawDeg);
                    double nextPitch = Math.Clamp(MuseHeadController.ActiveRestPitchDeg, MinPitchDeg, MaxPitchDeg);
                    double deltaYaw = Math.Abs(nextYaw - prevYaw);
                    settleDelayMs = EstimateServoSettleMs(deltaYaw, nextPitch - prevPitch);
                    CurrentYaw = nextYaw;
                    CurrentPitch = nextPitch;
                    moveYaw = nextYaw;
                    movePitch = nextPitch;
                    _lastCmdUtc = nowUtc;
                    _nextTrackCmdUtc = nowUtc.AddMilliseconds(CommandCooldownMs);
                    _nextSweepCmdUtc = nowUtc.AddMilliseconds(Math.Max(SweepStopHoldMs, settleDelayMs + 350.0));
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

            using MuseYuNetFaceDetector detector = MuseYuNetFaceDetector.CreateDefault();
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
