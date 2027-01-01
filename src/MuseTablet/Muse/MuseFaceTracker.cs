using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json;
using TabletApp.Vision;
using Windows.Graphics.Imaging;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.MediaProperties;

namespace MuseTablet.Muse;

/// <summary>
/// Échantillon de visage normalisé (coordonnées [0..1]) poussé vers une webapp via <c>window.__patateFace</c>.
/// </summary>
internal sealed record FaceSample(
    bool Found,
    double Cx,
    double Cy,
    double W,
    double H,
    double Score,
    int Faces,
    long Tms,
    double InferMs,
    string? Status = null)
{
    public static FaceSample ForStatus(string status, long tms = 0) =>
        new(Found: false, Cx: 0, Cy: 0, W: 0, H: 0, Score: 0, Faces: 0, Tms: tms, InferMs: 0, Status: status);
}

/// <summary>
/// Service de suivi de visage 100 % local pour les jeux interactifs (ex. « Esquive les murs ») :
/// - Caméra avant ≤ 640×480 ≥ 10 fps (<see cref="MediaFrameReaderAcquisitionMode.Realtime"/>)
/// - Throttle d'inférence YuNet 320×256 configurable [5..20] Hz (défaut 12 Hz)
/// - Sélection stable du visage suivi (plus proche du dernier centre, sinon plus grande aire à froid)
/// - Miroir horizontal X activé par défaut (<c>MUSE_FACE_TRACK_MIRROR_X=0</c> pour inverser si nécessaire)
/// - Verrou global <see cref="MuseDeviceTools.HighResCameraGate"/>, zéro image persistée, zéro mouvement servo.
/// </summary>
internal sealed class MuseFaceTracker : IAsyncDisposable
{
    public const int MinTargetHz = 5;
    public const int MaxTargetHz = 20;
    public const int DefaultTargetHz = 12;
    public const int DefaultIntraOpNumThreads = 2;
    public const int DefaultCameraLockTimeoutMs = 2000;
    public const int WarmupMinFrames = 4;
    public const double WarmupMinMs = 350.0;
    public const double WarmupMinLuma = 12.0;
    public const double WarmupMaxMs = 1100.0;
    public const double StatsLogIntervalSec = 10.0;

    private readonly Action<string>? _log;
    private readonly bool _mirrorX;
    private readonly int _cameraLockTimeoutMs;
    private readonly float _scoreThreshold;
    private readonly int _inputWidth;
    private readonly int _inputHeight;
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);

    private ActiveSession? _session;
    private int _isRunning;
    private int _targetHz;
    private int _intraOpNumThreads;
    private string _currentStatus = "stopped";
    private bool _disposed;

    public event Action<FaceSample>? SampleReady;
    public event Action<string>? StatusChanged;

    public bool IsRunning => Volatile.Read(ref _isRunning) != 0;
    public string CurrentStatus => Volatile.Read(ref _currentStatus);
    public int TargetHz => Volatile.Read(ref _targetHz);
    public int IntraOpNumThreads => Volatile.Read(ref _intraOpNumThreads);
    public bool MirrorX => _mirrorX;

    private sealed class ActiveSession
    {
        public required MediaCapture Capture { get; init; }
        public required MediaFrameSource Source { get; init; }
        public required MediaFrameReader Reader { get; init; }
        public required MuseYuNetFaceDetector Detector { get; init; }
        public required CancellationTokenSource Cts { get; init; }
        public required Stopwatch SessionSw { get; init; }
        public int Processing;
        public long TotalSamples;
        public double TotalInferMsSum;
        public string FormatDesc = "";
        public string CameraName = "";
        public bool GateReleased;
        public bool Stopped;
    }

    public MuseFaceTracker(
        Action<string>? log = null,
        int targetHz = DefaultTargetHz,
        int intraOpNumThreads = DefaultIntraOpNumThreads,
        bool? mirrorXOverride = null,
        int cameraLockTimeoutMs = DefaultCameraLockTimeoutMs,
        float scoreThreshold = 0.60f,
        int inputWidth = 320,
        int inputHeight = 256)
    {
        _log = log;
        _targetHz = ClampTargetHz(targetHz);
        _intraOpNumThreads = Math.Clamp(intraOpNumThreads, 1, 4);
        _mirrorX = mirrorXOverride ?? ReadBoolEnv("MUSE_FACE_TRACK_MIRROR_X", fallback: true);
        _cameraLockTimeoutMs = Math.Max(0, cameraLockTimeoutMs);
        _scoreThreshold = Math.Clamp(scoreThreshold, 0.05f, 0.99f);
        _inputWidth = inputWidth;
        _inputHeight = inputHeight;
    }

    internal static int ClampTargetHz(int? targetHz) =>
        Math.Clamp(targetHz ?? DefaultTargetHz, MinTargetHz, MaxTargetHz);

    internal static double ComputeMinIntervalMs(int targetHz) =>
        1000.0 / ClampTargetHz(targetHz);

    internal static (double Cx, double Cy, double W, double H) NormalizeFace(
        DetectedFace face, int imgWidth, int imgHeight, bool mirrorX = true)
    {
        double rawCx = Math.Clamp((double)face.TargetX / imgWidth, 0.0, 1.0);
        double cx = mirrorX ? (1.0 - rawCx) : rawCx;
        double cy = Math.Clamp((double)face.TargetY / imgHeight, 0.0, 1.0);
        double w = Math.Clamp((double)face.Width / imgWidth, 0.0, 1.0);
        double h = Math.Clamp((double)face.Height / imgHeight, 0.0, 1.0);
        return (cx, cy, w, h);
    }

    /// <summary>
    /// Sélectionne le visage suivi : à froid (<paramref name="lastCenter"/> null), le plus grand par aire ;
    /// sinon le plus proche (distance euclidienne des centres normalisés) du dernier centre suivi.
    /// </summary>
    internal static DetectedFace? SelectTrackedFace(
        IReadOnlyList<DetectedFace> faces,
        int imgWidth,
        int imgHeight,
        (double Cx, double Cy)? lastCenter,
        bool mirrorX = true)
    {
        if (faces is not { Count: > 0 } || imgWidth <= 0 || imgHeight <= 0)
        {
            return null;
        }

        if (lastCenter is not { } prev)
        {
            DetectedFace best = faces[0];
            float bestArea = best.Area;
            for (int i = 1; i < faces.Count; i++)
            {
                float area = faces[i].Area;
                if (area > bestArea)
                {
                    bestArea = area;
                    best = faces[i];
                }
            }
            return best;
        }

        DetectedFace closest = faces[0];
        double bestDistSq = double.MaxValue;
        for (int i = 0; i < faces.Count; i++)
        {
            var norm = NormalizeFace(faces[i], imgWidth, imgHeight, mirrorX);
            double dx = norm.Cx - prev.Cx;
            double dy = norm.Cy - prev.Cy;
            double distSq = dx * dx + dy * dy;
            if (distSq < bestDistSq)
            {
                bestDistSq = distSq;
                closest = faces[i];
            }
        }
        return closest;
    }

    /// <summary>
    /// Construit l'échantillon normalisé à partir des détections YuNet d'une image et met à jour <paramref name="lastCenter"/>.
    /// Réinitialise <paramref name="lastCenter"/> à null si aucun visage n'est présent afin d'éviter un saut silencieux.
    /// </summary>
    internal static FaceSample BuildSampleFromFaces(
        IReadOnlyList<DetectedFace> faces,
        int imgWidth,
        int imgHeight,
        ref (double Cx, double Cy)? lastCenter,
        long tms,
        double inferMs,
        bool mirrorX = true)
    {
        double roundedInfer = Math.Round(Math.Max(0.0, inferMs), 1);
        DetectedFace? selected = SelectTrackedFace(faces, imgWidth, imgHeight, lastCenter, mirrorX);
        if (selected is null)
        {
            lastCenter = null;
            return new FaceSample(
                Found: false,
                Cx: 0,
                Cy: 0,
                W: 0,
                H: 0,
                Score: 0,
                Faces: 0,
                Tms: Math.Max(0L, tms),
                InferMs: roundedInfer);
        }

        var (cx, cy, w, h) = NormalizeFace(selected, imgWidth, imgHeight, mirrorX);
        lastCenter = (cx, cy);
        return new FaceSample(
            Found: true,
            Cx: Math.Round(cx, 4),
            Cy: Math.Round(cy, 4),
            W: Math.Round(w, 4),
            H: Math.Round(h, 4),
            Score: Math.Round(Math.Clamp((double)selected.Score, 0.0, 1.0), 4),
            Faces: faces.Count,
            Tms: Math.Max(0L, tms),
            InferMs: roundedInfer);
    }

    internal static string SerializeSampleJson(FaceSample sample)
    {
        if (!string.IsNullOrEmpty(sample.Status))
        {
            return JsonSerializer.Serialize(new
            {
                found = sample.Found,
                status = sample.Status,
                tms = sample.Tms,
            });
        }

        if (!sample.Found)
        {
            return JsonSerializer.Serialize(new
            {
                found = false,
                faces = sample.Faces,
                tms = sample.Tms,
                inferMs = Math.Round(sample.InferMs, 1),
            });
        }

        return JsonSerializer.Serialize(new
        {
            found = true,
            cx = Math.Round(sample.Cx, 4),
            cy = Math.Round(sample.Cy, 4),
            w = Math.Round(sample.W, 4),
            h = Math.Round(sample.H, 4),
            score = Math.Round(sample.Score, 4),
            faces = sample.Faces,
            tms = sample.Tms,
            inferMs = Math.Round(sample.InferMs, 1),
        });
    }

    /// <summary>
    /// Construit le script JS défensif appelant <c>window.__patateFace(sample)</c>
    /// dans le document externe ET dans chaque iframe accessible (sur le modèle de <c>__patateDispatchAction</c>).
    /// </summary>
    internal static string BuildPushScript(FaceSample sample)
    {
        string json = SerializeSampleJson(sample);
        return $"(function(s){{try{{if(typeof window.__patateFace==='function')window.__patateFace(s);}}catch(e){{}}try{{var fs=document.querySelectorAll('iframe');for(var i=0;i<fs.length;i++){{try{{var fw=fs[i].contentWindow;if(fw&&typeof fw.__patateFace==='function')fw.__patateFace(s);}}catch(e){{}}}}}}catch(e){{}}}})({json});";
    }

    internal static string FormatShortError(Exception ex)
    {
        string msg = (ex.Message ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (msg.Length == 0) return $"error:{ex.GetType().Name}";
        if (msg.Length > 60) msg = msg[..60].TrimEnd();
        return $"error:{msg}";
    }

    public Task StartAsync(CancellationToken ct = default) =>
        StartAsync(targetHz: null, intraOpNumThreads: null, ct: ct);

    public async Task StartAsync(int? targetHz, int? intraOpNumThreads = null, CancellationToken ct = default)
    {
        if (_disposed) return;

        await _lifecycleLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_disposed) return;

            if (_session is not null && !_session.Stopped)
            {
                string status = CurrentStatus;
                long tms = _session.SessionSw.ElapsedMilliseconds;
                _log?.Invoke($"FaceTracker start ignored (already running, status={status})");
                EmitStatus(status, tms);
                return;
            }

            int hz = ClampTargetHz(targetHz ?? _targetHz);
            int threads = Math.Clamp(intraOpNumThreads ?? _intraOpNumThreads, 1, 4);
            Volatile.Write(ref _targetHz, hz);
            Volatile.Write(ref _intraOpNumThreads, threads);

            double minIntervalMs = ComputeMinIntervalMs(hz);
            var sessionSw = Stopwatch.StartNew();
            EmitStatus("starting", 0);

            bool gateAcquired = false;
            MediaCapture? capture = null;
            MediaFrameReader? reader = null;
            MuseYuNetFaceDetector? detector = null;
            CancellationTokenSource? sessionCts = null;

            try
            {
                try
                {
                    gateAcquired = await MuseDeviceTools.HighResCameraGate
                        .WaitAsync(TimeSpan.FromMilliseconds(_cameraLockTimeoutMs), ct)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    EmitStatus("stopped", 0);
                    return;
                }

                if (!gateAcquired)
                {
                    _log?.Invoke($"FaceTracker start failed: camera_busy (lock timeout {_cameraLockTimeoutMs} ms)");
                    EmitStatus("error:camera_busy", 0);
                    return;
                }

                IReadOnlyList<CameraDeviceInfo> devices = await CameraCapture.ListCamerasAsync(ct).ConfigureAwait(false);
                string? preferred = CameraCapture.ResolvePreferredName(CameraFacing.Front);
                CameraDeviceInfo? selected = CameraCapture.SelectDevice(devices, CameraFacing.Front, preferred);
                if (selected is null)
                {
                    _log?.Invoke("FaceTracker start failed: no front camera found");
                    EmitStatus("error:no_camera", 0);
                    ReleaseGateSafe(ref gateAcquired);
                    return;
                }

                detector = MuseYuNetFaceDetector.CreateDefault(
                    inputWidth: _inputWidth,
                    inputHeight: _inputHeight,
                    scoreThreshold: _scoreThreshold,
                    nmsThreshold: 0.30f,
                    intraOpNumThreads: threads);

                capture = new MediaCapture();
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
                    _log?.Invoke($"FaceTracker start failed: no color MediaFrameSource on '{selected.Name}'");
                    EmitStatus("error:no_camera", 0);
                    DisposePartial(ref reader, ref capture, ref detector, ref gateAcquired);
                    return;
                }

                MediaFrameFormat? bestFormat = SelectPreferredFormat(source.SupportedFormats);
                if (bestFormat is not null)
                {
                    try { await source.SetFormatAsync(bestFormat).AsTask(ct).ConfigureAwait(false); } catch { }
                }

                MediaFrameFormat? activeFmt = source.CurrentFormat ?? bestFormat;
                double activeFps = activeFmt?.FrameRate is { Denominator: > 0 }
                    ? (double)activeFmt.FrameRate.Numerator / activeFmt.FrameRate.Denominator
                    : 0.0;
                string formatDesc = string.Format(
                    CultureInfo.InvariantCulture,
                    "{0}x{1}@{2:F1}fps",
                    activeFmt?.VideoFormat?.Width ?? 0,
                    activeFmt?.VideoFormat?.Height ?? 0,
                    activeFps);

                reader = await capture.CreateFrameReaderAsync(source, MediaEncodingSubtypes.Bgra8)
                    .AsTask(ct).ConfigureAwait(false);
                reader.AcquisitionMode = MediaFrameReaderAcquisitionMode.Realtime;

                sessionCts = new CancellationTokenSource();
                var session = new ActiveSession
                {
                    Capture = capture,
                    Source = source,
                    Reader = reader,
                    Detector = detector,
                    Cts = sessionCts,
                    SessionSw = sessionSw,
                    FormatDesc = formatDesc,
                    CameraName = selected.Name,
                };

                CancellationToken stopCt = sessionCts.Token;
                int framesSeen = 0;
                bool warmedUp = false;
                double lastWarmupPushMs = -1000.0;
                double lastInferStartMs = -1000.0;
                (double Cx, double Cy)? lastCenter = null;
                byte[]? reusableBuffer = null;

                double windowStartMs = 0.0;
                int windowSamples = 0;
                int windowFound = 0;
                double windowInferMsSum = 0.0;
                int windowLastFaces = 0;

                reader.FrameArrived += (sender, _) =>
                {
                    if (session.Stopped || stopCt.IsCancellationRequested) return;
                    if (Interlocked.CompareExchange(ref session.Processing, 1, 0) != 0) return;

                    try
                    {
                        double nowMs = session.SessionSw.Elapsed.TotalMilliseconds;
                        if (warmedUp && (nowMs - lastInferStartMs) < minIntervalMs)
                        {
                            return;
                        }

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
                                int byteCount = w * h * 4;
                                if (byteCount <= 0) return;
                                if (reusableBuffer is null || reusableBuffer.Length != byteCount)
                                {
                                    reusableBuffer = new byte[byteCount];
                                }
                                bgra.CopyToBuffer(reusableBuffer.AsBuffer());
                            }
                            finally
                            {
                                converted?.Dispose();
                            }
                        }

                        framesSeen++;
                        nowMs = session.SessionSw.Elapsed.TotalMilliseconds;

                        if (!warmedUp)
                        {
                            double avgLuma = CameraCapture.MeasureAverageLuma(reusableBuffer);
                            warmedUp = (framesSeen >= WarmupMinFrames && nowMs >= WarmupMinMs && avgLuma >= WarmupMinLuma)
                                || nowMs >= WarmupMaxMs;
                            if (!warmedUp)
                            {
                                if ((nowMs - lastWarmupPushMs) >= minIntervalMs)
                                {
                                    lastWarmupPushMs = nowMs;
                                    SampleReady?.Invoke(FaceSample.ForStatus("starting", (long)nowMs));
                                }
                                return;
                            }

                            windowStartMs = nowMs;
                            SetStatusOnly("running");
                            StatusChanged?.Invoke("running");
                            _log?.Invoke(string.Format(
                                CultureInfo.InvariantCulture,
                                "FaceTracker running (warmup={0:F0}ms frames={1} luma={2:F0})",
                                nowMs, framesSeen, avgLuma));
                        }

                        if (session.Stopped || stopCt.IsCancellationRequested) return;

                        lastInferStartMs = nowMs;
                        var inferSw = Stopwatch.StartNew();
                        IReadOnlyList<DetectedFace> faces = session.Detector.DetectFromBgra(reusableBuffer, w, h);
                        inferSw.Stop();

                        double inferMs = inferSw.Elapsed.TotalMilliseconds;
                        long sampleTms = session.SessionSw.ElapsedMilliseconds;
                        FaceSample sample = BuildSampleFromFaces(
                            faces, w, h, ref lastCenter, sampleTms, inferMs, _mirrorX);

                        session.TotalSamples++;
                        session.TotalInferMsSum += inferMs;
                        windowSamples++;
                        if (sample.Found) windowFound++;
                        windowInferMsSum += inferMs;
                        windowLastFaces = sample.Faces;

                        if (!session.Stopped && !stopCt.IsCancellationRequested)
                        {
                            SampleReady?.Invoke(sample);
                        }

                        double windowSec = (session.SessionSw.Elapsed.TotalMilliseconds - windowStartMs) / 1000.0;
                        if (windowSec >= StatsLogIntervalSec && windowSamples > 0)
                        {
                            double avgHz = windowSamples / windowSec;
                            double avgInfer = windowInferMsSum / windowSamples;
                            double foundPct = 100.0 * windowFound / windowSamples;
                            _log?.Invoke(string.Format(
                                CultureInfo.InvariantCulture,
                                "FaceTracker stats: samples={0} hz={1:F1} avgInfer={2:F1}ms found={3:F0}% faces={4}",
                                windowSamples, avgHz, avgInfer, foundPct, windowLastFaces));
                            windowStartMs = session.SessionSw.Elapsed.TotalMilliseconds;
                            windowSamples = 0;
                            windowFound = 0;
                            windowInferMsSum = 0.0;
                        }
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                    catch (Exception ex)
                    {
                        _log?.Invoke($"FaceTracker frame error: {ex.GetType().Name}: {ex.Message}");
                    }
                    finally
                    {
                        Volatile.Write(ref session.Processing, 0);
                    }
                };

                MediaFrameReaderStartStatus startStatus = await reader.StartAsync().AsTask(ct).ConfigureAwait(false);
                if (startStatus != MediaFrameReaderStartStatus.Success)
                {
                    string err = $"error:reader_{startStatus}";
                    _log?.Invoke($"FaceTracker start failed: {err}");
                    EmitStatus(err, 0);
                    sessionCts.Dispose();
                    DisposePartial(ref reader, ref capture, ref detector, ref gateAcquired);
                    return;
                }

                // Ownership transferred to session
                _session = session;
                Volatile.Write(ref _isRunning, 1);
                capture = null;
                reader = null;
                detector = null;
                sessionCts = null;
                gateAcquired = false;

                _log?.Invoke(string.Format(
                    CultureInfo.InvariantCulture,
                    "FaceTracker start: cam='{0}' fmt={1} targetHz={2} threads={3} mirrorX={4} input={5}x{6} score={7:F2}",
                    session.CameraName, session.FormatDesc, hz, threads, _mirrorX,
                    session.Detector.InputWidth, session.Detector.InputHeight, _scoreThreshold));
            }
            catch (OperationCanceledException)
            {
                _log?.Invoke("FaceTracker start cancelled");
                sessionCts?.Dispose();
                DisposePartial(ref reader, ref capture, ref detector, ref gateAcquired);
                EmitStatus("stopped", 0);
            }
            catch (Exception ex)
            {
                string err = FormatShortError(ex);
                _log?.Invoke($"FaceTracker start error: {ex.GetType().Name}: {ex.Message}");
                sessionCts?.Dispose();
                DisposePartial(ref reader, ref capture, ref detector, ref gateAcquired);
                EmitStatus(err, 0);
            }
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task StopAsync()
    {
        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            ActiveSession? session = _session;
            if (session is null)
            {
                Volatile.Write(ref _isRunning, 0);
                SetStatusOnly("stopped");
                return;
            }

            _session = null;
            session.Stopped = true;
            Volatile.Write(ref _isRunning, 0);

            try { session.Cts.Cancel(); } catch { }

            try
            {
                await session.Reader.StopAsync().AsTask(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log?.Invoke($"FaceTracker reader.StopAsync warning: {ex.Message}");
            }

            // Attend la fin d'une éventuelle inférence ONNX en cours avant de disposer les ressources.
            var waitSw = Stopwatch.StartNew();
            while (Volatile.Read(ref session.Processing) != 0 && waitSw.ElapsedMilliseconds < 1500)
            {
                await Task.Delay(5).ConfigureAwait(false);
            }

            double totalSec = Math.Max(0.001, session.SessionSw.Elapsed.TotalSeconds);
            long totalSamples = session.TotalSamples;
            double avgHz = totalSamples / totalSec;
            double avgInfer = totalSamples > 0 ? session.TotalInferMsSum / totalSamples : 0.0;

            try { session.Reader.Dispose(); } catch { }
            try { session.Capture.Dispose(); } catch { }
            try { session.Detector.Dispose(); } catch { }
            try { session.Cts.Dispose(); } catch { }

            if (!session.GateReleased)
            {
                session.GateReleased = true;
                try { MuseDeviceTools.HighResCameraGate.Release(); } catch { }
            }

            SetStatusOnly("stopped");
            StatusChanged?.Invoke("stopped");
            _log?.Invoke(string.Format(
                CultureInfo.InvariantCulture,
                "FaceTracker stop: cam='{0}' fmt={1} duration={2:F1}s samples={3} avgHz={4:F1} avgInfer={5:F1}ms",
                session.CameraName, session.FormatDesc, totalSec, totalSamples, avgHz, avgInfer));
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private static MediaFrameFormat? SelectPreferredFormat(IReadOnlyList<MediaFrameFormat> formats) =>
        formats
            .Where(f => f.VideoFormat is not null
                && f.VideoFormat.Width > 0 && f.VideoFormat.Height > 0
                && f.VideoFormat.Width <= 1280 && f.VideoFormat.Height <= 960)
            .OrderByDescending(f =>
            {
                double fps = f.FrameRate is { Denominator: > 0 }
                    ? (double)f.FrameRate.Numerator / f.FrameRate.Denominator
                    : 0.0;
                if (fps >= 10.0 && f.VideoFormat.Width <= 640 && f.VideoFormat.Height <= 480) return 3;
                if (fps >= 10.0) return 2;
                return fps >= 5.0 ? 1 : 0;
            })
            .ThenByDescending(f => (long)f.VideoFormat.Width * f.VideoFormat.Height)
            .ThenByDescending(f => f.FrameRate is { Denominator: > 0 }
                ? (double)f.FrameRate.Numerator / f.FrameRate.Denominator
                : 0.0)
            .FirstOrDefault();

    private void SetStatusOnly(string status)
    {
        Volatile.Write(ref _currentStatus, status);
    }

    private void EmitStatus(string status, long tms)
    {
        SetStatusOnly(status);
        StatusChanged?.Invoke(status);
        SampleReady?.Invoke(FaceSample.ForStatus(status, tms));
    }

    private static void DisposePartial(
        ref MediaFrameReader? reader,
        ref MediaCapture? capture,
        ref MuseYuNetFaceDetector? detector,
        ref bool gateAcquired)
    {
        try { reader?.Dispose(); } catch { }
        reader = null;
        try { capture?.Dispose(); } catch { }
        capture = null;
        try { detector?.Dispose(); } catch { }
        detector = null;
        ReleaseGateSafe(ref gateAcquired);
    }

    private static void ReleaseGateSafe(ref bool gateAcquired)
    {
        if (!gateAcquired) return;
        gateAcquired = false;
        try { MuseDeviceTools.HighResCameraGate.Release(); } catch { }
    }

    private static bool ReadBoolEnv(string name, bool fallback)
    {
        string? raw = Environment.GetEnvironmentVariable(name)?.Trim();
        return raw switch
        {
            "1" or "true" or "TRUE" or "True" => true,
            "0" or "false" or "FALSE" or "False" => false,
            _ => fallback,
        };
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await StopAsync().ConfigureAwait(false);
        _lifecycleLock.Dispose();
    }
}
