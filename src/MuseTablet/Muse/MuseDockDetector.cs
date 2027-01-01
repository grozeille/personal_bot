using System.Diagnostics;
using System.Text.Json;

namespace MuseTablet.Muse;

internal enum MuseDockState
{
    Unknown = 0,
    Detached = 1,
    DockedUnknown = 2,
    DockedMapped = 3,
}

internal readonly record struct MuseMotionSample(
    double TimeSeconds,
    int Phase,
    double Gx,
    double Gy,
    double Gz,
    double Ax,
    double Ay,
    double Az);

internal sealed record MuseDockProbeResult(
    bool Docked,
    MuseDockState State,
    string Reason,
    double BaseDeg = 0.0,
    double PlusDeg = 0.0,
    double MinusDeg = 0.0,
    double ReturnDeg = 0.0,
    double BasePeakDegPerSec = 0.0,
    int SampleCount = 0,
    bool UnstableBaseline = false);

/// <summary>
/// Détecte si la tablette est réellement fixée sur son bras motorisé via un
/// micro-pan (±4° autour du yaw courant, sans toucher au pitch) corrélé avec
/// la vitesse angulaire du gyroscope projetée sur l'axe vertical (gravité).
/// L'intégration trapézoïdale ∫(ω·ĝ)dt annule les rebonds d'inertie et rend
/// la détection indépendante de l'inclinaison pitch de la tablette.
/// </summary>
internal sealed class MuseDockDetector
{
    public const double MicroPanDeg = 4.0;
    public const double MinPlusAbsDeg = 1.0;
    public const double MinMinusAbsDeg = 3.0;
    public const double MinReturnAbsDeg = 1.0;
    public const double MaxBaselinePeakDegPerSec = 6.0;
    public static readonly TimeSpan AutoProbeCalmDelay = TimeSpan.FromSeconds(45);
    public static readonly TimeSpan UnstableRetryDelay = TimeSpan.FromSeconds(15);
    public const int MaxUnstableRetries = 2;

    private readonly object _lock = new();
    private MuseDockState _state = MuseDockState.Unknown;
    private bool? _lastPluggedIn;
    private bool _pendingAutoProbe;
    private int _unstableRetryCount;
    private DateTime _pendingSinceUtc = DateTime.MinValue;
    private DateTime _lastProbeUtc = DateTime.MinValue;
    private int _probeInProgress;

    public MuseDockState State
    {
        get { lock (_lock) return _state; }
    }

    public bool IsDocked
    {
        get { lock (_lock) return _state is MuseDockState.DockedUnknown or MuseDockState.DockedMapped; }
    }

    public bool HasPendingAutoProbe
    {
        get { lock (_lock) return _pendingAutoProbe; }
    }

    public string StateLabel => State switch
    {
        MuseDockState.Detached => "detached",
        MuseDockState.DockedUnknown => "docked_unknown",
        MuseDockState.DockedMapped => "docked_mapped",
        _ => "unknown",
    };

    public void NotifyPowerState(bool pluggedIn, DateTime utcNow)
    {
        lock (_lock)
        {
            bool? prevPluggedIn = _lastPluggedIn;
            _lastPluggedIn = pluggedIn;

            if (!pluggedIn)
            {
                _state = MuseDockState.Detached;
                _pendingAutoProbe = false;
                _unstableRetryCount = 0;
                _pendingSinceUtc = DateTime.MinValue;
                return;
            }

            bool justPluggedIn = prevPluggedIn == false;
            bool initialUnknown = prevPluggedIn is null
                && _state == MuseDockState.Unknown
                && !_pendingAutoProbe
                && _lastProbeUtc == DateTime.MinValue;

            if (justPluggedIn || initialUnknown)
            {
                _pendingAutoProbe = true;
                _unstableRetryCount = 0;
                _pendingSinceUtc = utcNow;
            }
        }
    }

    public void MarkDetached(string? _ = null)
    {
        lock (_lock)
        {
            _state = MuseDockState.Detached;
            _pendingAutoProbe = false;
            _pendingSinceUtc = DateTime.MinValue;
        }
    }

    public void MarkMapped()
    {
        lock (_lock)
        {
            if (_state is MuseDockState.DockedUnknown or MuseDockState.DockedMapped)
            {
                _state = MuseDockState.DockedMapped;
                _pendingAutoProbe = false;
            }
        }
    }

    public void ArmReverify(DateTime utcNow)
    {
        lock (_lock)
        {
            _pendingAutoProbe = true;
            _pendingSinceUtc = utcNow;
        }
    }

    public bool ShouldRunAutoProbe(
        bool pluggedIn,
        bool isAmbientDark,
        bool faceDown,
        bool isSleeping,
        bool isBusy,
        bool overlayOpen,
        DateTime utcNow,
        DateTime lastActivityUtc)
    {
        if (!pluggedIn || isAmbientDark || faceDown || isSleeping || isBusy || overlayOpen) return false;
        if (Volatile.Read(ref _probeInProgress) != 0) return false;

        lock (_lock)
        {
            if (!_pendingAutoProbe) return false;
            if ((utcNow - _pendingSinceUtc) < AutoProbeCalmDelay) return false;
            if (lastActivityUtc != DateTime.MinValue && (utcNow - lastActivityUtc) < AutoProbeCalmDelay) return false;
            return true;
        }
    }

    public async Task<MuseDockProbeResult> ProbeAsync(
        MuseHeadController head,
        Func<bool> isPluggedIn,
        Func<(double Gx, double Gy, double Gz, double Ax, double Ay, double Az)?> readMotion,
        CancellationToken ct,
        Func<int, CancellationToken, Task>? delayMs = null,
        bool updateState = true,
        Func<double>? elapsedSeconds = null)
    {
        if (Interlocked.CompareExchange(ref _probeInProgress, 1, 0) != 0)
        {
            return new MuseDockProbeResult(IsDocked, State, "Vérification du support déjà en cours.");
        }

        try
        {
            if (!isPluggedIn())
            {
                if (updateState) MarkDetached("battery");
                return new MuseDockProbeResult(false, MuseDockState.Detached, "Tablette sur batterie (détachée).");
            }

            MuseHeadCommandResult ping = await head.PingAsync(ct).ConfigureAwait(false);
            if (!ping.Connected)
            {
                if (updateState)
                {
                    lock (_lock)
                    {
                        _pendingAutoProbe = false;
                        _lastProbeUtc = DateTime.UtcNow;
                    }
                }
                return new MuseDockProbeResult(false, State, $"Contrôleur de tête injoignable ({ping.ReplyOrReason}).");
            }

            double baseYaw = 0.0;
            try
            {
                using JsonDocument doc = JsonDocument.Parse(ping.ReplyOrReason);
                if (doc.RootElement.TryGetProperty("state", out JsonElement st)
                    && st.ValueKind == JsonValueKind.Object
                    && st.TryGetProperty("yaw", out JsonElement y)
                    && y.TryGetDouble(out double yd)
                    && double.IsFinite(yd))
                {
                    baseYaw = yd;
                }
            }
            catch
            {
            }

            double yPlus = Math.Round(Math.Clamp(baseYaw + MicroPanDeg, -85.0, 85.0), 1);
            double yMinus = Math.Round(Math.Clamp(baseYaw - MicroPanDeg, -85.0, 85.0), 1);
            if (Math.Abs(yPlus - baseYaw) < 2.0)
            {
                yPlus = Math.Round(baseYaw - MicroPanDeg, 1);
                yMinus = Math.Round(baseYaw - 2.0 * MicroPanDeg, 1);
            }

            Func<int, CancellationToken, Task> wait = delayMs ?? Task.Delay;
            var sw = Stopwatch.StartNew();
            Func<double> nowSec = elapsedSeconds ?? (() => sw.Elapsed.TotalSeconds);
            var samples = new List<MuseMotionSample>(128);

            async Task SamplePhaseAsync(int phase, int durationMs)
            {
                int stepMs = 20;
                int steps = Math.Max(1, durationMs / stepMs);
                for (int i = 0; i < steps; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var m = readMotion();
                    if (m.HasValue)
                    {
                        var v = m.Value;
                        samples.Add(new MuseMotionSample(nowSec(), phase, v.Gx, v.Gy, v.Gz, v.Ax, v.Ay, v.Az));
                    }
                    await wait(stepMs, ct).ConfigureAwait(false);
                }
            }

            await SamplePhaseAsync(0, 300).ConfigureAwait(false);
            await head.SendPoseAsync(yPlus, null, null, ct).ConfigureAwait(false);
            await SamplePhaseAsync(1, 500).ConfigureAwait(false);
            await head.SendPoseAsync(yMinus, null, null, ct).ConfigureAwait(false);
            await SamplePhaseAsync(2, 600).ConfigureAwait(false);
            await head.SendPoseAsync(Math.Round(baseYaw, 1), null, null, ct).ConfigureAwait(false);
            await SamplePhaseAsync(3, 500).ConfigureAwait(false);

            MuseDockProbeResult eval = EvaluatePanCorrelation(samples);
            if (updateState)
            {
                lock (_lock)
                {
                    DateTime nowUtc = DateTime.UtcNow;
                    _lastProbeUtc = nowUtc;
                    if (eval.Docked)
                    {
                        _pendingAutoProbe = false;
                        _unstableRetryCount = 0;
                        _state = _state == MuseDockState.DockedMapped
                            ? MuseDockState.DockedMapped
                            : MuseDockState.DockedUnknown;
                    }
                    else if (eval.UnstableBaseline && _unstableRetryCount < MaxUnstableRetries)
                    {
                        // Micro-choc / vibration pendant la référence : garde en attente et retente dans 15 s (max 2 fois).
                        _unstableRetryCount++;
                        _pendingAutoProbe = true;
                        _pendingSinceUtc = nowUtc - AutoProbeCalmDelay + UnstableRetryDelay;
                    }
                    else
                    {
                        _pendingAutoProbe = false;
                        _unstableRetryCount = 0;
                        _state = MuseDockState.Detached;
                    }
                }
                eval = eval with { State = State };
            }
            return eval;
        }
        finally
        {
            Interlocked.Exchange(ref _probeInProgress, 0);
        }
    }

    internal static MuseDockProbeResult EvaluatePanCorrelation(IReadOnlyList<MuseMotionSample> samples)
    {
        if (samples.Count < 8)
        {
            return new MuseDockProbeResult(false, MuseDockState.Detached, "Données gyroscope insuffisantes.", SampleCount: samples.Count);
        }

        List<MuseMotionSample> baseSamples = samples.Where(s => s.Phase == 0).ToList();
        IReadOnlyList<MuseMotionSample> gravSource = baseSamples.Count > 0 ? baseSamples : samples;
        double ax = gravSource.Average(s => s.Ax);
        double ay = gravSource.Average(s => s.Ay);
        double az = gravSource.Average(s => s.Az);
        double gNorm = Math.Sqrt(ax * ax + ay * ay + az * az);
        if (!double.IsFinite(gNorm) || gNorm < 0.2)
        {
            return new MuseDockProbeResult(false, MuseDockState.Detached, "Vecteur gravité invalide.", SampleCount: samples.Count);
        }
        double gxHat = ax / gNorm;
        double gyHat = ay / gNorm;
        double gzHat = az / gNorm;

        double Proj(MuseMotionSample s) => s.Gx * gxHat + s.Gy * gyHat + s.Gz * gzHat;

        double bias = baseSamples.Count > 0 ? baseSamples.Average(Proj) : 0.0;
        double basePeak = baseSamples.Count > 0 ? baseSamples.Max(s => Math.Abs(Proj(s) - bias)) : 0.0;
        if (basePeak > MaxBaselinePeakDegPerSec)
        {
            return new MuseDockProbeResult(
                false,
                MuseDockState.Detached,
                $"Tablette instable pendant la référence (pic {basePeak:F1}°/s > {MaxBaselinePeakDegPerSec:F1}°/s).",
                BasePeakDegPerSec: Math.Round(basePeak, 2),
                SampleCount: samples.Count,
                UnstableBaseline: true);
        }

        double IntegratePhase(int phase)
        {
            List<MuseMotionSample> ph = samples.Where(s => s.Phase == phase).OrderBy(s => s.TimeSeconds).ToList();
            if (ph.Count < 2) return 0.0;
            double sum = 0.0;
            for (int i = 1; i < ph.Count; i++)
            {
                double dt = ph[i].TimeSeconds - ph[i - 1].TimeSeconds;
                if (dt <= 0.0 || dt > 0.25) continue;
                double w0 = Proj(ph[i - 1]) - bias;
                double w1 = Proj(ph[i]) - bias;
                sum += 0.5 * (w0 + w1) * dt;
            }
            return sum;
        }

        double baseDeg = IntegratePhase(0);
        double plusDeg = IntegratePhase(1);
        double minusDeg = IntegratePhase(2);
        double returnDeg = IntegratePhase(3);

        bool enoughAmp = Math.Abs(plusDeg) >= MinPlusAbsDeg
            && Math.Abs(minusDeg) >= MinMinusAbsDeg
            && Math.Abs(returnDeg) >= MinReturnAbsDeg;
        bool alternating = (plusDeg > 0 && minusDeg < 0 && returnDeg > 0)
            || (plusDeg < 0 && minusDeg > 0 && returnDeg < 0);

        bool docked = enoughAmp && alternating;
        string reason = docked
            ? $"Support confirmé (pan synchrone : {plusDeg:+0.0;-0.0;0.0}° / {minusDeg:+0.0;-0.0;0.0}° / {returnDeg:+0.0;-0.0;0.0}°)."
            : $"Tablette détachée (réponse gyro insuffisante ou non synchrone : {plusDeg:+0.0;-0.0;0.0}° / {minusDeg:+0.0;-0.0;0.0}° / {returnDeg:+0.0;-0.0;0.0}°).";

        return new MuseDockProbeResult(
            docked,
            docked ? MuseDockState.DockedUnknown : MuseDockState.Detached,
            reason,
            Math.Round(baseDeg, 2),
            Math.Round(plusDeg, 2),
            Math.Round(minusDeg, 2),
            Math.Round(returnDeg, 2),
            Math.Round(basePeak, 2),
            samples.Count);
    }
}
