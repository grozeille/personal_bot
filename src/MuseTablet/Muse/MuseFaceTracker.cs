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
    string? Status = null,
    bool Tracked = false)
{
    public static FaceSample ForStatus(string status, long tms = 0) =>
        new(Found: false, Cx: 0, Cy: 0, W: 0, H: 0, Score: 0, Faces: 0, Tms: tms, InferMs: 0, Status: status);
}

/// <summary>
/// Suivi léger inter-frames par corrélation de patch (SAD) en niveaux de gris 16×16 sous-échantillonné :
/// zéro allocation par image, &lt; 0,3 ms sur Atom Z3740D, permet de pousser des positions fluides à 20 Hz
/// entre deux détections YuNet.
/// </summary>
internal sealed class FacePatchTracker
{
    public const int PatchSize = 16;
    public const int PatchLen = PatchSize * PatchSize;
    public const double MaxAllowedMad = 28.0;
    public const double MinTemplateContrast = 6.0;

    private readonly byte[] _template = new byte[PatchLen];
    private bool _hasTemplate;
    private double _centerX;
    private double _centerY;
    private double _sampleHalfW;
    private double _sampleHalfH;
    private double _stepX;
    private double _stepY;

    public bool HasTemplate => _hasTemplate;

    public void Reset() => _hasTemplate = false;

    public bool CaptureFromBgra(byte[] bgra, int imgW, int imgH, double faceX, double faceY, double faceW, double faceH)
    {
        if (bgra is null || imgW <= 0 || imgH <= 0 || faceW < 12.0 || faceH < 12.0
            || bgra.Length < imgW * imgH * 4)
        {
            _hasTemplate = false;
            return false;
        }

        // Zone interne du visage (évite l'arrière-plan qui dérive quand la tête penche).
        _centerX = faceX + faceW * 0.5;
        _centerY = faceY + faceH * 0.45;
        _sampleHalfW = Math.Max(8.0, faceW * 0.36);
        _sampleHalfH = Math.Max(8.0, faceH * 0.36);
        _stepX = (_sampleHalfW * 2.0) / (PatchSize - 1);
        _stepY = (_sampleHalfH * 2.0) / (PatchSize - 1);

        int minLuma = 255;
        int maxLuma = 0;
        long sum = 0;

        for (int py = 0; py < PatchSize; py++)
        {
            int sy = Math.Clamp((int)Math.Round(_centerY - _sampleHalfH + py * _stepY), 0, imgH - 1);
            int rowBase = sy * imgW;
            int tRow = py * PatchSize;
            for (int px = 0; px < PatchSize; px++)
            {
                int sx = Math.Clamp((int)Math.Round(_centerX - _sampleHalfW + px * _stepX), 0, imgW - 1);
                int p = (rowBase + sx) << 2;
                int luma = (bgra[p] + (bgra[p + 1] << 1) + bgra[p + 2]) >> 2;
                _template[tRow + px] = (byte)luma;
                sum += luma;
                if (luma < minLuma) minLuma = luma;
                if (luma > maxLuma) maxLuma = luma;
            }
        }

        double mean = (double)sum / PatchLen;
        double absDev = 0.0;
        for (int i = 0; i < PatchLen; i++) absDev += Math.Abs(_template[i] - mean);
        absDev /= PatchLen;

        _hasTemplate = (maxLuma - minLuma) >= 24 && absDev >= MinTemplateContrast;
        return _hasTemplate;
    }

    /// <summary>
    /// Recherche le décalage (dx, dy) en pixels autour du dernier centre (grossier ±24 px puis fin ±4 px).
    /// Retourne true si un décalage fiable a été trouvé (MAD &lt;= <see cref="MaxAllowedMad"/>).
    /// </summary>
    public bool TryTrackShift(
        byte[] bgra,
        int imgW,
        int imgH,
        out double shiftX,
        out double shiftY,
        out double bestMad,
        int searchRadiusPx = 24)
    {
        shiftX = 0;
        shiftY = 0;
        bestMad = double.MaxValue;
        if (!_hasTemplate || bgra is null || imgW <= 0 || imgH <= 0 || bgra.Length < imgW * imgH * 4)
        {
            return false;
        }

        int bestDx = 0;
        int bestDy = 0;
        double bestCost = double.MaxValue;
        int rad = Math.Clamp(searchRadiusPx, 8, 40);

        // Passe grossière : pas de 4 px
        for (int dy = -rad; dy <= rad; dy += 4)
        {
            for (int dx = -rad; dx <= rad; dx += 4)
            {
                double cx = _centerX + dx;
                double cy = _centerY + dy;
                if (cx - _sampleHalfW < 0 || cx + _sampleHalfW >= imgW
                    || cy - _sampleHalfH < 0 || cy + _sampleHalfH >= imgH)
                {
                    continue;
                }
                double mad = ComputeMad(bgra, imgW, imgH, cx, cy);
                if (mad < bestCost)
                {
                    bestCost = mad;
                    bestDx = dx;
                    bestDy = dy;
                }
            }
        }

        if (bestCost > MaxAllowedMad * 1.45)
        {
            bestMad = bestCost;
            return false;
        }

        // Passe fine : pas de 2 px autour du meilleur candidat grossier
        int fineBaseX = bestDx;
        int fineBaseY = bestDy;
        for (int dy = fineBaseY - 3; dy <= fineBaseY + 3; dy += 2)
        {
            for (int dx = fineBaseX - 3; dx <= fineBaseX + 3; dx += 2)
            {
                double cx = _centerX + dx;
                double cy = _centerY + dy;
                if (cx - _sampleHalfW < 0 || cx + _sampleHalfW >= imgW
                    || cy - _sampleHalfH < 0 || cy + _sampleHalfH >= imgH)
                {
                    continue;
                }
                double mad = ComputeMad(bgra, imgW, imgH, cx, cy);
                if (mad < bestCost)
                {
                    bestCost = mad;
                    bestDx = dx;
                    bestDy = dy;
                }
            }
        }

        bestMad = bestCost;
        if (bestCost > MaxAllowedMad)
        {
            return false;
        }

        shiftX = bestDx;
        shiftY = bestDy;
        _centerX += bestDx;
        _centerY += bestDy;
        return true;
    }

    private double ComputeMad(byte[] bgra, int imgW, int imgH, double cx, double cy)
    {
        int sum = 0;
        // Sous-échantillonnage 1/2 en passe rapide (8×8 = 64 points au lieu de 256) pour <0,2 ms sur Atom.
        for (int py = 0; py < PatchSize; py += 2)
        {
            int sy = Math.Clamp((int)Math.Round(cy - _sampleHalfH + py * _stepY), 0, imgH - 1);
            int rowBase = sy * imgW;
            int tRow = py * PatchSize;
            for (int px = 0; px < PatchSize; px += 2)
            {
                int sx = Math.Clamp((int)Math.Round(cx - _sampleHalfW + px * _stepX), 0, imgW - 1);
                int p = (rowBase + sx) << 2;
                int luma = (bgra[p] + (bgra[p + 1] << 1) + bgra[p + 2]) >> 2;
                sum += Math.Abs(luma - _template[tRow + px]);
            }
        }
        return sum / 64.0;
    }
}

/// <summary>
/// Service de suivi de visage 100 % local pour les jeux interactifs (ex. « Esquive les murs ») :
/// - Caméra avant ≤ 640×480 ≥ 10 fps (<see cref="MediaFrameReaderAcquisitionMode.Realtime"/>)
/// - YuNet dynamique (défaut 256×192, configurable via env <c>MUSE_FACE_TRACK_SIZE</c> / <c>MUSE_FACE_TRACK_THREADS</c>)
/// - Hystérésis de score : acquisition ≥ 0,60 / suivi ≥ 0,45 proche de l'ancre
/// - ROI adaptative élargie en mode suivi (repli immédiat pleine image si raté)
/// - Suivi léger inter-frames (SAD 16×16) marqué <c>tracked:true</c> pour lisser jusqu'à 20 Hz
/// - Heartbeat <c>found:false</c> régulier au rythme cible
/// - Miroir horizontal X activé par défaut (<c>MUSE_FACE_TRACK_MIRROR_X=0</c> pour inverser)
/// - Verrou global <see cref="MuseDeviceTools.HighResCameraGate"/>, zéro image persistée, zéro mouvement servo.
/// </summary>
internal sealed class MuseFaceTracker : IAsyncDisposable
{
    public const int MinTargetHz = 5;
    public const int MaxTargetHz = 20;
    public const int DefaultTargetHz = 12;
    public const int DefaultIntraOpNumThreads = 2;
    public const int DefaultInputWidth = 256;
    public const int DefaultInputHeight = 192;
    public const float DefaultAcquireScoreThreshold = 0.60f;
    public const float DefaultTrackScoreThreshold = 0.45f;
    public const double TrackMaxJumpNorm = 0.38;
    public const double RoiScaleFactor = 3.5;
    public const double RoiMinFraction = 0.55;
    public const double MaxPatchTrackAgeMs = 350.0;
    public const int DefaultCameraLockTimeoutMs = 2000;
    public const int WarmupMinFrames = 4;
    public const double WarmupMinMs = 350.0;
    public const double WarmupMinLuma = 12.0;
    public const double WarmupMaxMs = 1100.0;
    public const double StatsLogIntervalSec = 10.0;

    private readonly Action<string>? _log;
    private readonly bool _mirrorX;
    private readonly int _cameraLockTimeoutMs;
    private readonly float _acquireScoreThreshold;
    private readonly float _trackScoreThreshold;
    private readonly int _defaultInputWidth;
    private readonly int _defaultInputHeight;
    private readonly int _defaultThreads;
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
        public long TotalFound;
        public long TotalYunetRuns;
        public long TotalTracked;
        public double TotalInferMsSum;
        public double TotalScoreSum;
        public long TotalScoreCount;
        public long TotalMaxGapMs;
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
        float scoreThreshold = DefaultAcquireScoreThreshold,
        float trackScoreThreshold = DefaultTrackScoreThreshold,
        int inputWidth = DefaultInputWidth,
        int inputHeight = DefaultInputHeight)
    {
        _log = log;
        _targetHz = ClampTargetHz(targetHz);
        int envThreads = ReadIntEnv("MUSE_FACE_TRACK_THREADS", intraOpNumThreads, 1, 4);
        _defaultThreads = envThreads;
        _intraOpNumThreads = envThreads;
        _mirrorX = mirrorXOverride ?? ReadBoolEnv("MUSE_FACE_TRACK_MIRROR_X", fallback: true);
        _cameraLockTimeoutMs = Math.Max(0, cameraLockTimeoutMs);
        _acquireScoreThreshold = Math.Clamp(scoreThreshold, 0.05f, 0.99f);
        _trackScoreThreshold = Math.Clamp(trackScoreThreshold, 0.05f, _acquireScoreThreshold);
        (int envW, int envH) = ReadSizeEnv("MUSE_FACE_TRACK_SIZE", inputWidth, inputHeight);
        _defaultInputWidth = envW;
        _defaultInputHeight = envH;
    }

    internal static int ClampTargetHz(int? targetHz) =>
        Math.Clamp(targetHz ?? DefaultTargetHz, MinTargetHz, MaxTargetHz);

    internal static double ComputeMinIntervalMs(int targetHz) =>
        1000.0 / ClampTargetHz(targetHz);

    internal static double ComputePercentile(List<double> values, double percentile)
    {
        if (values.Count == 0) return 0.0;
        var sorted = values.ToArray();
        Array.Sort(sorted);
        double rank = Math.Clamp(percentile, 0.0, 1.0) * (sorted.Length - 1);
        int lo = (int)Math.Floor(rank);
        int hi = Math.Min(sorted.Length - 1, lo + 1);
        double frac = rank - lo;
        return sorted[lo] + (sorted[hi] - sorted[lo]) * frac;
    }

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
    /// Calcule une ROI agrandie autour de la dernière boîte connue (au moins <see cref="RoiMinFraction"/> de l'image),
    /// bornée dans le cadre source. Retourne null si la boîte est absente ou couvre déjà quasi tout le cadre.
    /// </summary>
    internal static (int X, int Y, int W, int H)? ComputeTrackingRoi(
        DetectedFace? lastFace,
        int imgWidth,
        int imgHeight,
        double scaleFactor = RoiScaleFactor,
        double minFraction = RoiMinFraction)
    {
        if (lastFace is null || imgWidth <= 0 || imgHeight <= 0 || lastFace.Width <= 1f || lastFace.Height <= 1f)
        {
            return null;
        }

        double rw = Math.Max(lastFace.Width * scaleFactor, imgWidth * minFraction);
        double rh = Math.Max(lastFace.Height * scaleFactor, imgHeight * minFraction);
        if (rw >= imgWidth * 0.94 && rh >= imgHeight * 0.94)
        {
            return null;
        }

        int roiW = Math.Clamp((int)Math.Round(rw), 64, imgWidth);
        int roiH = Math.Clamp((int)Math.Round(rh), 64, imgHeight);
        double fcx = lastFace.X + lastFace.Width * 0.5;
        double fcy = lastFace.Y + lastFace.Height * 0.5;
        int roiX = Math.Clamp((int)Math.Round(fcx - roiW * 0.5), 0, imgWidth - roiW);
        int roiY = Math.Clamp((int)Math.Round(fcy - roiH * 0.5), 0, imgHeight - roiH);
        return (roiX, roiY, roiW, roiH);
    }

    /// <summary>
    /// Sélectionne le visage suivi avec hystérésis de score :
    /// - À froid (<paramref name="lastCenter"/> null) : score ≥ <paramref name="acquireScoreThreshold"/>, plus grande aire.
    /// - En suivi (<paramref name="lastCenter"/> non null) : score ≥ <paramref name="trackScoreThreshold"/> si proche
    ///   (≤ <paramref name="maxTrackJumpNorm"/>), sinon score ≥ <paramref name="acquireScoreThreshold"/>.
    /// </summary>
    internal static DetectedFace? SelectTrackedFace(
        IReadOnlyList<DetectedFace> faces,
        int imgWidth,
        int imgHeight,
        (double Cx, double Cy)? lastCenter,
        bool mirrorX = true,
        float acquireScoreThreshold = DefaultAcquireScoreThreshold,
        float trackScoreThreshold = DefaultTrackScoreThreshold,
        double maxTrackJumpNorm = TrackMaxJumpNorm)
    {
        if (faces is not { Count: > 0 } || imgWidth <= 0 || imgHeight <= 0)
        {
            return null;
        }

        if (lastCenter is not { } prev)
        {
            DetectedFace? best = null;
            float bestArea = -1f;
            for (int i = 0; i < faces.Count; i++)
            {
                DetectedFace f = faces[i];
                if (f.Score < acquireScoreThreshold) continue;
                float area = f.Area;
                if (area > bestArea)
                {
                    bestArea = area;
                    best = f;
                }
            }
            return best;
        }

        DetectedFace? closest = null;
        double bestDistSq = double.MaxValue;
        double maxJumpSq = maxTrackJumpNorm * maxTrackJumpNorm;
        for (int i = 0; i < faces.Count; i++)
        {
            DetectedFace f = faces[i];
            var norm = NormalizeFace(f, imgWidth, imgHeight, mirrorX);
            double dx = norm.Cx - prev.Cx;
            double dy = norm.Cy - prev.Cy;
            double distSq = dx * dx + dy * dy;

            float minScore = distSq <= maxJumpSq ? trackScoreThreshold : acquireScoreThreshold;
            if (f.Score < minScore) continue;

            if (distSq < bestDistSq)
            {
                bestDistSq = distSq;
                closest = f;
            }
        }
        return closest;
    }

    internal static FaceSample BuildSampleFromFaces(
        IReadOnlyList<DetectedFace> faces,
        int imgWidth,
        int imgHeight,
        ref (double Cx, double Cy)? lastCenter,
        long tms,
        double inferMs,
        bool mirrorX = true,
        float acquireScoreThreshold = DefaultAcquireScoreThreshold,
        float trackScoreThreshold = DefaultTrackScoreThreshold) =>
        BuildSampleFromFaces(
            faces, imgWidth, imgHeight, ref lastCenter, out _, tms, inferMs, mirrorX,
            acquireScoreThreshold, trackScoreThreshold);

    /// <summary>
    /// Construit l'échantillon normalisé à partir des détections YuNet d'une image et met à jour <paramref name="lastCenter"/>.
    /// Réinitialise <paramref name="lastCenter"/> à null si aucun visage n'est retenu afin d'éviter un saut silencieux.
    /// </summary>
    internal static FaceSample BuildSampleFromFaces(
        IReadOnlyList<DetectedFace> faces,
        int imgWidth,
        int imgHeight,
        ref (double Cx, double Cy)? lastCenter,
        out DetectedFace? selectedFace,
        long tms,
        double inferMs,
        bool mirrorX = true,
        float acquireScoreThreshold = DefaultAcquireScoreThreshold,
        float trackScoreThreshold = DefaultTrackScoreThreshold)
    {
        double roundedInfer = Math.Round(Math.Max(0.0, inferMs), 1);
        selectedFace = SelectTrackedFace(
            faces, imgWidth, imgHeight, lastCenter, mirrorX, acquireScoreThreshold, trackScoreThreshold);
        if (selectedFace is null)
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

        var (cx, cy, w, h) = NormalizeFace(selectedFace, imgWidth, imgHeight, mirrorX);
        lastCenter = (cx, cy);
        return new FaceSample(
            Found: true,
            Cx: Math.Round(cx, 4),
            Cy: Math.Round(cy, 4),
            W: Math.Round(w, 4),
            H: Math.Round(h, 4),
            Score: Math.Round(Math.Clamp((double)selectedFace.Score, 0.0, 1.0), 4),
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

        if (sample.Tracked)
        {
            return JsonSerializer.Serialize(new
            {
                found = true,
                tracked = true,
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
        StartAsync(targetHz: null, intraOpNumThreads: null, inputWidth: null, inputHeight: null, ct: ct);

    public Task StartAsync(int? targetHz, int? intraOpNumThreads = null, CancellationToken ct = default) =>
        StartAsync(targetHz, intraOpNumThreads, inputWidth: null, inputHeight: null, ct: ct);

    public async Task StartAsync(
        int? targetHz,
        int? intraOpNumThreads,
        int? inputWidth,
        int? inputHeight,
        CancellationToken ct = default)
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
            int threads = Math.Clamp(intraOpNumThreads ?? _defaultThreads, 1, 4);
            int reqW = inputWidth.HasValue ? Math.Clamp(inputWidth.Value, 128, 640) : _defaultInputWidth;
            int reqH = inputHeight.HasValue ? Math.Clamp(inputHeight.Value, 128, 640) : _defaultInputHeight;
            Volatile.Write(ref _targetHz, hz);
            Volatile.Write(ref _intraOpNumThreads, threads);

            double targetIntervalMs = ComputeMinIntervalMs(hz);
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

                // Décode jusqu'à trackScoreThreshold (0,45) ; l'hystérésis 0,60 / 0,45 est appliquée dans SelectTrackedFace.
                detector = MuseYuNetFaceDetector.CreateDefault(
                    inputWidth: reqW,
                    inputHeight: reqH,
                    scoreThreshold: _trackScoreThreshold,
                    nmsThreshold: 0.30f,
                    intraOpNumThreads: threads,
                    preferDynamicModel: true);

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
                double lastCycleStartMs = -1000.0;
                double lastYunetStartMs = -1000.0;
                double lastYunetHitMs = -1000.0;
                double lastFoundEmitMs = -1000.0;
                double lastInferMs = 0.0;
                int lastFacesCount = 0;
                double lastScore = 0.0;
                bool roiActive = false;
                (double Cx, double Cy)? lastCenter = null;
                DetectedFace? lastFace = null;
                byte[]? reusableBuffer = null;
                var patchTracker = new FacePatchTracker();

                double windowStartMs = 0.0;
                int windowEmitted = 0;
                int windowFound = 0;
                int windowYunet = 0;
                int windowYunetMiss = 0;
                int windowTracked = 0;
                int windowLastFaces = 0;
                double windowInferMsSum = 0.0;
                double windowScoreSum = 0.0;
                int windowScoreCount = 0;
                double windowMaxGapMs = 0.0;
                var windowInferList = new List<double>(256);

                // Cadence minimale entre 2 inférences YuNet (mesurée au départ du cycle, pas à la fin,
                // pour éviter d'additionner inferMs + attente).
                double yunetMinIntervalMs = Math.Max(targetIntervalMs, 55.0);

                reader.FrameArrived += (sender, _) =>
                {
                    if (session.Stopped || stopCt.IsCancellationRequested) return;
                    if (Interlocked.CompareExchange(ref session.Processing, 1, 0) != 0) return;

                    try
                    {
                        double nowMs = session.SessionSw.Elapsed.TotalMilliseconds;
                        if (warmedUp && (nowMs - lastCycleStartMs) < targetIntervalMs)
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
                        if (warmedUp)
                        {
                            lastCycleStartMs = nowMs;
                        }

                        if (!warmedUp)
                        {
                            double avgLuma = CameraCapture.MeasureAverageLuma(reusableBuffer);
                            warmedUp = (framesSeen >= WarmupMinFrames && nowMs >= WarmupMinMs && avgLuma >= WarmupMinLuma)
                                || nowMs >= WarmupMaxMs;
                            if (!warmedUp)
                            {
                                if ((nowMs - lastWarmupPushMs) >= targetIntervalMs)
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

                        FaceSample? sample = null;
                        bool ranYunet = false;
                        bool yunetDue = (nowMs - lastYunetStartMs) >= yunetMinIntervalMs || !patchTracker.HasTemplate;

                        if (yunetDue)
                        {
                            ranYunet = true;
                            lastYunetStartMs = nowMs;

                            (int X, int Y, int W, int H)? roi = roiActive
                                ? ComputeTrackingRoi(lastFace, w, h)
                                : null;

                            var inferSw = Stopwatch.StartNew();
                            IReadOnlyList<DetectedFace> faces = roi is { } r
                                ? session.Detector.DetectFromBgraRoi(reusableBuffer, w, h, r.X, r.Y, r.W, r.H)
                                : session.Detector.DetectFromBgra(reusableBuffer, w, h);

                            // Si la ROI n'a rien trouvé, repli immédiat pleine image sur la même frame.
                            if (faces.Count == 0 && roi.HasValue)
                            {
                                roiActive = false;
                                faces = session.Detector.DetectFromBgra(reusableBuffer, w, h);
                            }
                            inferSw.Stop();

                            double inferMs = inferSw.Elapsed.TotalMilliseconds;
                            lastInferMs = inferMs;
                            long sampleTms = session.SessionSw.ElapsedMilliseconds;
                            sample = BuildSampleFromFaces(
                                faces, w, h, ref lastCenter, out DetectedFace? selectedFace,
                                sampleTms, inferMs, _mirrorX,
                                _acquireScoreThreshold, _trackScoreThreshold);

                            session.TotalYunetRuns++;
                            session.TotalInferMsSum += inferMs;
                            windowYunet++;
                            windowInferMsSum += inferMs;
                            windowInferList.Add(inferMs);

                            if (sample.Found && selectedFace is not null)
                            {
                                lastFace = selectedFace;
                                lastFacesCount = sample.Faces;
                                lastScore = sample.Score;
                                lastYunetHitMs = sampleTms;
                                roiActive = true;
                                patchTracker.CaptureFromBgra(
                                    reusableBuffer, w, h,
                                    selectedFace.X, selectedFace.Y, selectedFace.Width, selectedFace.Height);

                                session.TotalScoreSum += sample.Score;
                                session.TotalScoreCount++;
                                windowScoreSum += sample.Score;
                                windowScoreCount++;
                            }
                            else
                            {
                                roiActive = false;
                                lastFace = null;
                                lastFacesCount = 0;
                                patchTracker.Reset();
                                windowYunetMiss++;
                            }
                        }
                        else if (lastFace is { } lf
                            && patchTracker.HasTemplate
                            && (nowMs - lastYunetHitMs) <= MaxPatchTrackAgeMs)
                        {
                            if (patchTracker.TryTrackShift(reusableBuffer, w, h, out double dx, out double dy, out double _))
                            {
                                float nx = Math.Clamp(lf.X + (float)dx, 0f, Math.Max(0, w - lf.Width));
                                float ny = Math.Clamp(lf.Y + (float)dy, 0f, Math.Max(0, h - lf.Height));
                                float nReX = lf.RightEyeX > 0f ? Math.Clamp(lf.RightEyeX + (float)dx, 0f, w) : 0f;
                                float nReY = lf.RightEyeY > 0f ? Math.Clamp(lf.RightEyeY + (float)dy, 0f, h) : 0f;
                                float nLeX = lf.LeftEyeX > 0f ? Math.Clamp(lf.LeftEyeX + (float)dx, 0f, w) : 0f;
                                float nLeY = lf.LeftEyeY > 0f ? Math.Clamp(lf.LeftEyeY + (float)dy, 0f, h) : 0f;
                                float nNoX = lf.NoseX > 0f ? Math.Clamp(lf.NoseX + (float)dx, 0f, w) : 0f;
                                float nNoY = lf.NoseY > 0f ? Math.Clamp(lf.NoseY + (float)dy, 0f, h) : 0f;

                                var shifted = new DetectedFace(
                                    nx, ny, lf.Width, lf.Height, lf.Score,
                                    nReX, nReY, nLeX, nLeY, nNoX, nNoY);
                                lastFace = shifted;
                                var (cx, cy, nw, nh) = NormalizeFace(shifted, w, h, _mirrorX);
                                lastCenter = (cx, cy);
                                long sampleTms = session.SessionSw.ElapsedMilliseconds;
                                sample = new FaceSample(
                                    Found: true,
                                    Cx: Math.Round(cx, 4),
                                    Cy: Math.Round(cy, 4),
                                    W: Math.Round(nw, 4),
                                    H: Math.Round(nh, 4),
                                    Score: Math.Round(lastScore, 4),
                                    Faces: Math.Max(1, lastFacesCount),
                                    Tms: sampleTms,
                                    InferMs: Math.Round(lastInferMs, 1),
                                    Tracked: true);
                                session.TotalTracked++;
                                windowTracked++;
                            }
                            else
                            {
                                // Perte de patch : laisse la prochaine frame relancer YuNet en pleine image.
                                patchTracker.Reset();
                                roiActive = false;
                                lastYunetStartMs = -1000.0;
                            }
                        }
                        else
                        {
                            // Heartbeat régulier found:false au rythme cible quand aucun visage n'est suivi.
                            long sampleTms = session.SessionSw.ElapsedMilliseconds;
                            sample = new FaceSample(
                                Found: false, Cx: 0, Cy: 0, W: 0, H: 0, Score: 0,
                                Faces: 0, Tms: sampleTms, InferMs: Math.Round(lastInferMs, 1));
                        }

                        if (sample is not null)
                        {
                            double emitNowMs = session.SessionSw.Elapsed.TotalMilliseconds;
                            session.TotalSamples++;
                            windowEmitted++;
                            windowLastFaces = sample.Faces;

                            if (sample.Found)
                            {
                                if (lastFoundEmitMs >= 0.0)
                                {
                                    double gap = emitNowMs - lastFoundEmitMs;
                                    if (gap > windowMaxGapMs) windowMaxGapMs = gap;
                                    if ((long)gap > session.TotalMaxGapMs) session.TotalMaxGapMs = (long)gap;
                                }
                                lastFoundEmitMs = emitNowMs;
                                session.TotalFound++;
                                windowFound++;
                            }

                            if (!session.Stopped && !stopCt.IsCancellationRequested)
                            {
                                SampleReady?.Invoke(sample);
                            }
                        }

                        double windowSec = (session.SessionSw.Elapsed.TotalMilliseconds - windowStartMs) / 1000.0;
                        if (ranYunet && windowSec >= StatsLogIntervalSec && windowEmitted > 0)
                        {
                            double avgHz = windowEmitted / windowSec;
                            double foundHz = windowFound / windowSec;
                            double avgInfer = windowYunet > 0 ? windowInferMsSum / windowYunet : 0.0;
                            double p95Infer = ComputePercentile(windowInferList, 0.95);
                            double avgScore = windowScoreCount > 0 ? windowScoreSum / windowScoreCount : 0.0;
                            double missPct = windowYunet > 0 ? 100.0 * windowYunetMiss / windowYunet : 0.0;
                            _log?.Invoke(string.Format(
                                CultureInfo.InvariantCulture,
                                "FaceTracker stats: hz={0:F1} foundHz={1:F1} yunet={2} tracked={3} avgInfer={4:F1}ms p95Infer={5:F1}ms avgScore={6:F2} miss={7:F0}% maxGap={8:F0}ms faces={9}",
                                avgHz, foundHz, windowYunet, windowTracked, avgInfer, p95Infer,
                                avgScore, missPct, windowMaxGapMs, windowLastFaces));

                            windowStartMs = session.SessionSw.Elapsed.TotalMilliseconds;
                            windowEmitted = 0;
                            windowFound = 0;
                            windowYunet = 0;
                            windowYunetMiss = 0;
                            windowTracked = 0;
                            windowInferMsSum = 0.0;
                            windowScoreSum = 0.0;
                            windowScoreCount = 0;
                            windowMaxGapMs = 0.0;
                            windowInferList.Clear();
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
                    "FaceTracker start: cam='{0}' fmt={1} targetHz={2} threads={3} mirrorX={4} input={5}x{6} dynamic={7} acquire={8:F2} track={9:F2}",
                    session.CameraName, session.FormatDesc, hz, threads, _mirrorX,
                    session.Detector.InputWidth, session.Detector.InputHeight,
                    session.Detector.IsDynamicInput, _acquireScoreThreshold, _trackScoreThreshold));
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
            double foundHz = session.TotalFound / totalSec;
            double avgInfer = session.TotalYunetRuns > 0 ? session.TotalInferMsSum / session.TotalYunetRuns : 0.0;
            double avgScore = session.TotalScoreCount > 0 ? session.TotalScoreSum / session.TotalScoreCount : 0.0;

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
                "FaceTracker stop: cam='{0}' fmt={1} duration={2:F1}s samples={3} yunet={4} tracked={5} avgHz={6:F1} foundHz={7:F1} avgInfer={8:F1}ms avgScore={9:F2} maxGap={10}ms",
                session.CameraName, session.FormatDesc, totalSec, totalSamples,
                session.TotalYunetRuns, session.TotalTracked, avgHz, foundHz, avgInfer, avgScore, session.TotalMaxGapMs));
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

    private void SetStatusOnly(string status) =>
        Volatile.Write(ref _currentStatus, status);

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

    private static int ReadIntEnv(string name, int fallback, int min, int max)
    {
        string? raw = Environment.GetEnvironmentVariable(name)?.Trim();
        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v)
            ? Math.Clamp(v, min, max)
            : Math.Clamp(fallback, min, max);
    }

    private static (int W, int H) ReadSizeEnv(string name, int fallbackW, int fallbackH)
    {
        string? raw = Environment.GetEnvironmentVariable(name)?.Trim();
        if (string.IsNullOrEmpty(raw)) return (fallbackW, fallbackH);
        string[] parts = raw.Split('x', 'X');
        if (parts.Length == 2
            && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int w)
            && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int h))
        {
            return (Math.Clamp(w, 128, 640), Math.Clamp(h, 128, 640));
        }
        return (fallbackW, fallbackH);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await StopAsync().ConfigureAwait(false);
        _lifecycleLock.Dispose();
    }
}
