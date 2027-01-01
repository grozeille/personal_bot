using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json;
using System.Text.Json.Serialization;
using TabletApp.Vision;
using Windows.Graphics.Imaging;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.MediaProperties;

namespace MuseTablet.Muse;

internal enum IdlePresenceState
{
    Disabled = 0,
    Idle = 1,
    Scanning = 2,
    Watching = 3,
    Resting = 4,
    Blocked = 5,
}

internal enum IdlePresenceAction
{
    None = 0,
    StartScan = 1,
    CheckWatch = 2,
    Blocked = 3,
}

internal sealed record IdlePresenceConfig(
    bool Enabled = false,
    double AfterMinutes = 3.0,
    double IntervalMinutes = 5.0,
    string QuietHours = "21:00-07:00",
    double ReunionHours = 12.0)
{
    public const double MinAfterMinutes = 0.1;
    public const double MaxAfterMinutes = 120.0;
    public const double MinIntervalMinutes = 0.2;
    public const double MaxIntervalMinutes = 240.0;
    public const double MinReunionHours = 0.1;
    public const double MaxReunionHours = 168.0;

    public static IdlePresenceConfig Default { get; } = new();
}

internal sealed record IdlePresenceGuardInput(
    bool IsDocked,
    bool IsSleeping,
    bool HeadReachable,
    bool OverlayOpen,
    bool MediaPlaying,
    bool IsBusy,
    bool IsAmbientDark,
    bool FaceDown,
    bool CameraBusy,
    bool OnLowBattery,
    bool QuietHoursActive,
    bool ProbeActive = false);

internal sealed record IdlePresenceReunionEvent(
    double LastSeenHoursAgo,
    double Yaw,
    double Pitch);

internal sealed record IdlePresenceStatusSnapshot(
    bool Enabled,
    double AfterMinutes,
    double IntervalMinutes,
    string QuietHours,
    string State,
    DateTime? LastCycleAtUtc,
    DateTime? LastFaceAtUtc,
    double? LastFaceYaw,
    DateTime? LastReunionAtUtc);

/// <summary>
/// Persistance JSON de la config et de l'horodatage minimal de présence (zéro image).
/// </summary>
internal sealed class IdlePresencePersistedData
{
    [JsonPropertyName("enabled")] public bool Enabled { get; set; }
    [JsonPropertyName("after_minutes")] public double AfterMinutes { get; set; } = 3.0;
    [JsonPropertyName("interval_minutes")] public double IntervalMinutes { get; set; } = 5.0;
    [JsonPropertyName("quiet_hours")] public string QuietHours { get; set; } = "21:00-07:00";
    [JsonPropertyName("reunion_hours")] public double ReunionHours { get; set; } = 12.0;
    [JsonPropertyName("last_cycle_at")] public DateTime? LastCycleAtUtc { get; set; }
    [JsonPropertyName("last_face_at")] public DateTime? LastFaceAtUtc { get; set; }
    [JsonPropertyName("last_face_yaw")] public double? LastFaceYaw { get; set; }
    [JsonPropertyName("last_reunion_at")] public DateTime? LastReunionAtUtc { get; set; }
    [JsonPropertyName("last_seen_at")] public DateTime? LastSeenAtUtc { get; set; }
}

/// <summary>
/// Machine à états pure (temps injecté, zéro I/O) pour la présence en inactivité de Patate.
/// </summary>
internal sealed class IdlePresenceMachine
{
    public const double JitterFraction = 0.30;
    public static readonly TimeSpan WatchRecheckInterval = TimeSpan.FromSeconds(20);
    public static readonly TimeSpan SoundTriggerCooldown = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan SoundTriggerQuietAfterActivity = TimeSpan.FromSeconds(30);
    public const int MaxWatchMisses = 2;
    public const double MinFaceWidthNorm = 0.08;
    public const double MaxFaceWidthNorm = 0.45;
    public const float MinConfirmScore = MuseFaceTracker.DefaultTrackScoreThreshold;
    public const double LowSearchPitchDeg = MuseHeadController.ActiveRestPitchDeg;
    public const double HighSearchPitchDeg = 54.0; // valeur par défaut du balayage haut si ceiling_pitch absent
    public const double HighSearchPitchMinDeg = 48.0;
    public const double HighSearchPitchMaxDeg = 68.0;
    public const double CeilingSweepMarginDeg = 8.0; // marge sous le plafond pour le balayage à l'aveugle (ne limite PAS le suivi visage)
    public const double IdleCenterDeadbandDeg = 6.0; // pas de micro-mouvement en veille/présence si déjà cadré
    public const double ComfortMinXNorm = 0.22;
    public const double ComfortMaxXNorm = 0.78;
    public const double ComfortMinYNorm = 0.18;
    public const double ComfortMaxYNorm = 0.76;
    public const double ComfortEdgeMarginNorm = 0.04;

    private static readonly double[] LowYawBaseOrder = { 0.0, -35.0, 35.0, -65.0, 65.0 };
    private static readonly double[] HighYawCentralOrder = { 0.0, -35.0, 35.0 };

    private IdlePresenceConfig _config;
    private IdlePresenceState _state;
    private string? _blockReason;
    private DateTime _lastActivityUtc;
    private DateTime? _lastCycleUtc;
    private DateTime? _lastFaceUtc;
    private double? _lastFaceYaw;
    private double? _lastFacePitch;
    private DateTime? _lastReunionAtUtc;
    private DateTime _lastSeenUtc;
    private DateTime? _nextScanUtc;
    private DateTime? _nextWatchCheckUtc;
    private DateTime _lastSoundTriggerUtc = DateTime.MinValue;
    private int _consecutiveWatchMisses;

    public IdlePresenceMachine(IdlePresenceConfig? initialConfig = null, DateTime? utcNow = null)
    {
        DateTime now = utcNow ?? DateTime.UtcNow;
        _config = SanitizeConfig(initialConfig ?? IdlePresenceConfig.Default);
        _state = _config.Enabled ? IdlePresenceState.Idle : IdlePresenceState.Disabled;
        _lastActivityUtc = now;
        _lastSeenUtc = now;
        if (_config.Enabled)
        {
            _nextScanUtc = now + TimeSpan.FromMinutes(_config.AfterMinutes);
        }
    }

    public IdlePresenceConfig Config => _config;
    public IdlePresenceState State => _state;
    public string? BlockReason => _blockReason;
    public DateTime LastActivityUtc => _lastActivityUtc;
    public DateTime? LastCycleUtc => _lastCycleUtc;
    public DateTime? LastFaceUtc => _lastFaceUtc;
    public double? LastFaceYaw => _lastFaceYaw;
    public double? LastFacePitch => _lastFacePitch;
    public DateTime? LastReunionAtUtc => _lastReunionAtUtc;
    public DateTime LastSeenUtc => _lastSeenUtc;
    public DateTime? NextScanUtc => _nextScanUtc;
    public DateTime? NextWatchCheckUtc => _nextWatchCheckUtc;
    public int ConsecutiveWatchMisses => _consecutiveWatchMisses;
    public bool IsPresenceHeld => _state == IdlePresenceState.Watching;

    public string StateLabel => _state switch
    {
        IdlePresenceState.Disabled => "disabled",
        IdlePresenceState.Scanning => "scanning",
        IdlePresenceState.Watching => "watching",
        IdlePresenceState.Resting => "resting",
        IdlePresenceState.Blocked => string.IsNullOrEmpty(_blockReason) ? "blocked" : $"blocked:{_blockReason}",
        _ => "idle",
    };

    public void HydratePersistedTimestamps(
        DateTime? lastCycleAtUtc,
        DateTime? lastFaceAtUtc,
        double? lastFaceYaw,
        DateTime? lastReunionAtUtc,
        DateTime? lastSeenAtUtc)
    {
        _lastCycleUtc = lastCycleAtUtc;
        _lastFaceUtc = lastFaceAtUtc;
        _lastFaceYaw = lastFaceYaw;
        _lastReunionAtUtc = lastReunionAtUtc;
        if (lastSeenAtUtc.HasValue)
        {
            _lastSeenUtc = lastSeenAtUtc.Value;
        }
    }

    public IdlePresenceStatusSnapshot Snapshot() => new(
        Enabled: _config.Enabled,
        AfterMinutes: _config.AfterMinutes,
        IntervalMinutes: _config.IntervalMinutes,
        QuietHours: _config.QuietHours,
        State: StateLabel,
        LastCycleAtUtc: _lastCycleUtc,
        LastFaceAtUtc: _lastFaceUtc,
        LastFaceYaw: _lastFaceYaw.HasValue ? Math.Round(_lastFaceYaw.Value, 1) : null,
        LastReunionAtUtc: _lastReunionAtUtc);

    public static bool TryParseQuietHours(string? raw, out TimeSpan start, out TimeSpan end)
    {
        start = TimeSpan.Zero;
        end = TimeSpan.Zero;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }
        string trimmed = raw.Trim();
        string[] parts = trimmed.Split('-', 2, StringSplitOptions.TrimEntries);
        if (parts.Length != 2) return false;
        if (!TimeSpan.TryParseExact(parts[0], new[] { @"hh\:mm", @"h\:mm" }, CultureInfo.InvariantCulture, out start)) return false;
        if (!TimeSpan.TryParseExact(parts[1], new[] { @"hh\:mm", @"h\:mm" }, CultureInfo.InvariantCulture, out end)) return false;
        if (start < TimeSpan.Zero || start >= TimeSpan.FromHours(24)) return false;
        if (end < TimeSpan.Zero || end >= TimeSpan.FromHours(24)) return false;
        return true;
    }

    public static bool IsWithinQuietHours(DateTime localNow, string? quietHours)
    {
        if (string.IsNullOrWhiteSpace(quietHours)) return false;
        if (!TryParseQuietHours(quietHours, out TimeSpan start, out TimeSpan end)) return false;
        if (start == end) return false;
        TimeSpan t = localNow.TimeOfDay;
        return start < end
            ? t >= start && t < end
            : t >= start || t < end;
    }

    public static IdlePresenceConfig SanitizeConfig(IdlePresenceConfig cfg)
    {
        string qh = cfg.QuietHours?.Trim() ?? "";
        if (!TryParseQuietHours(qh, out _, out _))
        {
            qh = IdlePresenceConfig.Default.QuietHours;
        }
        return new IdlePresenceConfig(
            Enabled: cfg.Enabled,
            AfterMinutes: Math.Clamp(double.IsFinite(cfg.AfterMinutes) ? cfg.AfterMinutes : 3.0, IdlePresenceConfig.MinAfterMinutes, IdlePresenceConfig.MaxAfterMinutes),
            IntervalMinutes: Math.Clamp(double.IsFinite(cfg.IntervalMinutes) ? cfg.IntervalMinutes : 5.0, IdlePresenceConfig.MinIntervalMinutes, IdlePresenceConfig.MaxIntervalMinutes),
            QuietHours: qh,
            ReunionHours: Math.Clamp(double.IsFinite(cfg.ReunionHours) ? cfg.ReunionHours : 12.0, IdlePresenceConfig.MinReunionHours, IdlePresenceConfig.MaxReunionHours));
    }

    public static string? EvaluateGuard(IdlePresenceConfig cfg, IdlePresenceGuardInput g)
    {
        if (!cfg.Enabled) return "disabled";
        if (g.QuietHoursActive) return "quiet_hours";
        if (g.IsSleeping) return "sleeping";
        if (g.FaceDown) return "face_down";
        if (g.IsAmbientDark) return "ambient_dark";
        if (g.OnLowBattery) return "low_battery";
        if (!g.IsDocked) return "detached";
        if (g.ProbeActive) return "dock_probe";
        if (!g.HeadReachable) return "head_unreachable";
        if (g.OverlayOpen) return "overlay_open";
        if (g.MediaPlaying) return "media_playing";
        if (g.IsBusy) return "busy";
        if (g.CameraBusy) return "camera_busy";
        return null;
    }

    public static TimeSpan ComputeJitteredInterval(double intervalMinutes, double unitRandomMinus1To1)
    {
        double clampedR = Math.Clamp(unitRandomMinus1To1, -1.0, 1.0);
        double factor = 1.0 + clampedR * JitterFraction;
        double mins = Math.Max(IdlePresenceConfig.MinIntervalMinutes * 0.5, intervalMinutes * factor);
        return TimeSpan.FromMinutes(mins);
    }

    public static double ResolveHighSearchPitchDeg(double? ceilingPitchDeg)
    {
        if (!ceilingPitchDeg.HasValue || !double.IsFinite(ceilingPitchDeg.Value))
        {
            return HighSearchPitchDeg;
        }
        return Math.Round(
            Math.Clamp(ceilingPitchDeg.Value - CeilingSweepMarginDeg, HighSearchPitchMinDeg, HighSearchPitchMaxDeg),
            1);
    }

    public static (double Yaw, double Pitch)[] BuildSweepPoses(double? lastFaceYaw, double? ceilingPitchDeg = null)
    {
        var poses = new List<(double Yaw, double Pitch)>(LowYawBaseOrder.Length + HighYawCentralOrder.Length + 1);
        double highPitch = ResolveHighSearchPitchDeg(ceilingPitchDeg);
        void AddUniqueLow(double yaw)
        {
            double clamped = Math.Clamp(yaw, -90.0, 90.0);
            if (!poses.Any(p => Math.Abs(p.Pitch - LowSearchPitchDeg) < 0.1 && Math.Abs(p.Yaw - clamped) < 10.0))
            {
                poses.Add((clamped, LowSearchPitchDeg));
            }
        }

        if (lastFaceYaw.HasValue && double.IsFinite(lastFaceYaw.Value))
        {
            AddUniqueLow(lastFaceYaw.Value);
        }
        foreach (double y in LowYawBaseOrder)
        {
            AddUniqueLow(y);
        }
        foreach (double y in HighYawCentralOrder)
        {
            poses.Add((y, highPitch));
        }
        return poses.ToArray();
    }

    public static bool IsValidPresenceFace(DetectedFace face, int imgWidth, int imgHeight, float minScore = MinConfirmScore)
    {
        if (face is null || imgWidth <= 0 || imgHeight <= 0) return false;
        if (face.Score < minScore) return false;
        double wNorm = (double)face.Width / imgWidth;
        return wNorm >= MinFaceWidthNorm && wNorm <= MaxFaceWidthNorm;
    }

    /// <summary>
    /// True si le visage est déjà confortablement visible dans le cadre : inutile de faire un micro-ajustement moteur.
    /// </summary>
    public static bool IsFaceComfortablyVisible(DetectedFace face, int imgWidth, int imgHeight)
    {
        if (face is null || imgWidth <= 0 || imgHeight <= 0) return false;
        double cx = face.TargetX / imgWidth;
        double cy = face.TargetY / imgHeight;
        if (cx < ComfortMinXNorm || cx > ComfortMaxXNorm) return false;
        if (cy < ComfortMinYNorm || cy > ComfortMaxYNorm) return false;

        double left = face.X / imgWidth;
        double right = (face.X + face.Width) / imgWidth;
        double top = face.Y / imgHeight;
        double bottom = (face.Y + face.Height) / imgHeight;
        return left >= ComfortEdgeMarginNorm
            && right <= (1.0 - ComfortEdgeMarginNorm)
            && top >= ComfortEdgeMarginNorm
            && bottom <= (1.0 - ComfortEdgeMarginNorm);
    }

    public void Configure(IdlePresenceConfig newConfig, DateTime utcNow)
    {
        bool wasEnabled = _config.Enabled;
        _config = SanitizeConfig(newConfig);
        if (!_config.Enabled)
        {
            _state = IdlePresenceState.Disabled;
            _blockReason = null;
            _consecutiveWatchMisses = 0;
            _nextScanUtc = null;
            _nextWatchCheckUtc = null;
            return;
        }

        if (!wasEnabled || _state == IdlePresenceState.Disabled)
        {
            _state = IdlePresenceState.Idle;
            _blockReason = null;
            _consecutiveWatchMisses = 0;
            _nextScanUtc = _lastActivityUtc + TimeSpan.FromMinutes(_config.AfterMinutes);
            if (_nextScanUtc < utcNow) _nextScanUtc = utcNow;
        }
        else if (_state is IdlePresenceState.Idle or IdlePresenceState.Resting)
        {
            _nextScanUtc = _lastActivityUtc + TimeSpan.FromMinutes(_config.AfterMinutes);
        }
    }

    public void NotifyActivity(DateTime utcNow)
    {
        _lastActivityUtc = utcNow;
        _lastSeenUtc = utcNow;
        _consecutiveWatchMisses = 0;
        _nextWatchCheckUtc = null;
        if (!_config.Enabled)
        {
            _state = IdlePresenceState.Disabled;
            _blockReason = null;
            _nextScanUtc = null;
            return;
        }

        _blockReason = null;
        _state = IdlePresenceState.Idle;
        _nextScanUtc = utcNow + TimeSpan.FromMinutes(_config.AfterMinutes);
    }

    public (IdlePresenceAction Action, string? Reason) PollDue(
        DateTime utcNow,
        IdlePresenceGuardInput guards)
    {
        if (!_config.Enabled)
        {
            _state = IdlePresenceState.Disabled;
            _blockReason = null;
            return (IdlePresenceAction.None, "disabled");
        }

        string? guardReason = EvaluateGuard(_config, guards);
        if (guardReason is not null)
        {
            _blockReason = guardReason;
            if (_state != IdlePresenceState.Scanning)
            {
                _state = IdlePresenceState.Blocked;
            }
            return (IdlePresenceAction.Blocked, guardReason);
        }

        _blockReason = null;
        if (_state == IdlePresenceState.Blocked)
        {
            _state = _nextWatchCheckUtc.HasValue ? IdlePresenceState.Watching : IdlePresenceState.Idle;
        }

        if (_state == IdlePresenceState.Scanning)
        {
            return (IdlePresenceAction.None, null);
        }

        if (_state == IdlePresenceState.Watching)
        {
            if (_nextWatchCheckUtc.HasValue && utcNow >= _nextWatchCheckUtc.Value)
            {
                return (IdlePresenceAction.CheckWatch, null);
            }
            return (IdlePresenceAction.None, null);
        }

        DateTime dueAt = _nextScanUtc ?? (_lastActivityUtc + TimeSpan.FromMinutes(_config.AfterMinutes));
        if (utcNow >= dueAt)
        {
            return (IdlePresenceAction.StartScan, null);
        }
        return (IdlePresenceAction.None, null);
    }

    /// <summary>
    /// Point d'entrée prêt pour un futur capteur matériel (ex. LD2410C) : réutilise les mêmes garde-fous et le même cycle.
    /// </summary>
    public (IdlePresenceAction Action, string? Reason) TriggerExternalScan(IdlePresenceGuardInput guards)
    {
        if (!_config.Enabled) return (IdlePresenceAction.None, "disabled");
        string? guardReason = EvaluateGuard(_config, guards);
        if (guardReason is not null)
        {
            _blockReason = guardReason;
            if (_state != IdlePresenceState.Scanning) _state = IdlePresenceState.Blocked;
            return (IdlePresenceAction.Blocked, guardReason);
        }
        if (_state == IdlePresenceState.Scanning) return (IdlePresenceAction.None, null);
        _blockReason = null;
        return (IdlePresenceAction.StartScan, null);
    }

    /// <summary>
    /// Déclenchement curieux sur pic sonore net (hors heures calmes, hors sommeil profond, cooldown anti-spam).
    /// Ne réveille jamais le LLM ; lance uniquement un cycle silencieux de recherche de visage.
    /// </summary>
    public (IdlePresenceAction Action, string? Reason) TryTriggerFromSound(DateTime utcNow, IdlePresenceGuardInput guards)
    {
        if (!_config.Enabled) return (IdlePresenceAction.None, "disabled");
        if (guards.QuietHoursActive) return (IdlePresenceAction.Blocked, "quiet_hours");
        if (guards.IsSleeping) return (IdlePresenceAction.Blocked, "sleeping");
        if (_state is IdlePresenceState.Scanning or IdlePresenceState.Watching) return (IdlePresenceAction.None, "active");

        string? guardReason = EvaluateGuard(_config, guards);
        if (guardReason is not null)
        {
            return (IdlePresenceAction.Blocked, guardReason);
        }

        if ((utcNow - _lastActivityUtc) < SoundTriggerQuietAfterActivity)
        {
            return (IdlePresenceAction.None, "recent_activity");
        }

        if (_lastSoundTriggerUtc != DateTime.MinValue && (utcNow - _lastSoundTriggerUtc) < SoundTriggerCooldown)
        {
            return (IdlePresenceAction.None, "cooldown");
        }

        if (_lastCycleUtc.HasValue && (utcNow - _lastCycleUtc.Value) < SoundTriggerCooldown)
        {
            return (IdlePresenceAction.None, "recent_cycle");
        }

        _lastSoundTriggerUtc = utcNow;
        _blockReason = null;
        return (IdlePresenceAction.StartScan, null);
    }

    public void BeginScan()
    {
        if (!_config.Enabled) return;
        _state = IdlePresenceState.Scanning;
        _blockReason = null;
    }

    public IdlePresenceReunionEvent? RecordScanResult(
        DateTime utcNow,
        DateTime localNow,
        bool found,
        double yaw,
        double pitch,
        double jitterUnitRandom = 0.0)
    {
        _lastCycleUtc = utcNow;
        if (!_config.Enabled)
        {
            _state = IdlePresenceState.Disabled;
            return null;
        }

        if (!found)
        {
            _state = IdlePresenceState.Resting;
            _consecutiveWatchMisses = 0;
            _nextWatchCheckUtc = null;
            _nextScanUtc = utcNow + ComputeJitteredInterval(_config.IntervalMinutes, jitterUnitRandom);
            return null;
        }

        IdlePresenceReunionEvent? reunion = null;
        TimeSpan sinceLastSeen = utcNow - _lastSeenUtc;
        TimeSpan reunionThreshold = TimeSpan.FromHours(_config.ReunionHours);
        bool quietNow = IsWithinQuietHours(localNow, _config.QuietHours);
        bool antiSpamOk = !_lastReunionAtUtc.HasValue || (utcNow - _lastReunionAtUtc.Value) >= reunionThreshold;

        if (!quietNow && sinceLastSeen >= reunionThreshold && antiSpamOk)
        {
            _lastReunionAtUtc = utcNow;
            reunion = new IdlePresenceReunionEvent(
                LastSeenHoursAgo: Math.Round(sinceLastSeen.TotalHours, 1),
                Yaw: Math.Round(yaw, 1),
                Pitch: Math.Round(pitch, 1));
        }

        _lastFaceUtc = utcNow;
        _lastSeenUtc = utcNow;
        _lastFaceYaw = Math.Clamp(yaw, -90.0, 90.0);
        _lastFacePitch = Math.Clamp(pitch, MuseHeadController.MinGesturePitchDeg, MuseHeadController.MaxPitchDeg);
        _consecutiveWatchMisses = 0;
        _state = IdlePresenceState.Watching;
        _nextWatchCheckUtc = utcNow + WatchRecheckInterval;
        return reunion;
    }

    /// <summary>
    /// Enregistre une re-vérification en état <c>watching</c>. Retourne true si la personne est confirmée partie (2 échecs → repos).
    /// </summary>
    public bool RecordWatchCheck(
        DateTime utcNow,
        bool found,
        double yaw,
        double pitch,
        double jitterUnitRandom = 0.0)
    {
        _lastCycleUtc = utcNow;
        if (!_config.Enabled)
        {
            _state = IdlePresenceState.Disabled;
            return false;
        }

        if (found)
        {
            _lastFaceUtc = utcNow;
            _lastSeenUtc = utcNow;
            _lastFaceYaw = Math.Clamp(yaw, -90.0, 90.0);
            _lastFacePitch = Math.Clamp(pitch, MuseHeadController.MinGesturePitchDeg, MuseHeadController.MaxPitchDeg);
            _consecutiveWatchMisses = 0;
            _state = IdlePresenceState.Watching;
            _nextWatchCheckUtc = utcNow + WatchRecheckInterval;
            return false;
        }

        _consecutiveWatchMisses++;
        if (_consecutiveWatchMisses >= MaxWatchMisses)
        {
            _consecutiveWatchMisses = 0;
            _nextWatchCheckUtc = null;
            _state = IdlePresenceState.Resting;
            _nextScanUtc = utcNow + ComputeJitteredInterval(_config.IntervalMinutes, jitterUnitRandom);
            return true;
        }

        _state = IdlePresenceState.Watching;
        _nextWatchCheckUtc = utcNow + WatchRecheckInterval;
        return false;
    }

    public void AbortScan(DateTime utcNow, double jitterUnitRandom = 0.0)
    {
        _lastCycleUtc = utcNow;
        if (!_config.Enabled)
        {
            _state = IdlePresenceState.Disabled;
            return;
        }
        if (_state == IdlePresenceState.Scanning)
        {
            _state = IdlePresenceState.Idle;
            _nextScanUtc = utcNow + ComputeJitteredInterval(_config.IntervalMinutes, jitterUnitRandom);
        }
    }
}

/// <summary>
/// Service natif de présence en inactivité :
/// - Persiste la config (`idle_presence.json`, désactivé par défaut)
/// - Réutilise `HighResCameraGate`, `CameraCapture`, `MuseYuNetFaceDetector` et les constantes de `MuseFaceFramingController`
/// - Aucune image stockée/transmise, aucun son/parole sur détection ordinaire, interruption immédiate sur activité.
/// </summary>
internal sealed class MuseIdlePresenceService : IDisposable
{
    public const int StepSettleMs = 700;
    public const int SamplesPerPosition = 3;
    public const int MaxCycleMs = 45000;
    public const double SlowMoveDegPerSec = 28.0;

    private readonly string _configPath;
    private readonly Action<string>? _log;
    private readonly Func<double?>? _roomCeilingPitchProvider;
    private readonly object _lock = new();
    private readonly Random _rng = new();
    private readonly IdlePresenceMachine _machine;
    private CancellationTokenSource? _activeCycleCts;
    private int _cycleInProgress;
    private bool _returnToRestOnCancel;
    private bool _disposed;

    public event Action<double, double>? FaceConfirmed;
    public event Action<IdlePresenceReunionEvent>? ReunionDetected;

    public bool IsCycleActive => Volatile.Read(ref _cycleInProgress) != 0;

    public bool IsPresenceHeld
    {
        get { lock (_lock) return _machine.IsPresenceHeld; }
    }

    public MuseIdlePresenceService(
        string stateDirectory,
        Action<string>? log = null,
        DateTime? utcNow = null,
        Func<double?>? roomCeilingPitchProvider = null)
    {
        _configPath = Path.Combine(stateDirectory, "idle_presence.json");
        _log = log;
        _roomCeilingPitchProvider = roomCeilingPitchProvider;
        _machine = new IdlePresenceMachine(IdlePresenceConfig.Default, utcNow);
        LoadFromDisk();
    }

    public IdlePresenceStatusSnapshot GetSnapshot()
    {
        lock (_lock) return _machine.Snapshot();
    }

    public IdlePresenceStatusSnapshot UpdateConfig(
        bool? enabled,
        double? afterMinutes,
        double? intervalMinutes,
        string? quietHours,
        double? reunionHours = null,
        DateTime? utcNow = null)
    {
        DateTime now = utcNow ?? DateTime.UtcNow;
        bool cancelDisabled = false;
        IdlePresenceStatusSnapshot snap;
        lock (_lock)
        {
            IdlePresenceConfig cur = _machine.Config;
            var next = new IdlePresenceConfig(
                Enabled: enabled ?? cur.Enabled,
                AfterMinutes: afterMinutes ?? cur.AfterMinutes,
                IntervalMinutes: intervalMinutes ?? cur.IntervalMinutes,
                QuietHours: quietHours ?? cur.QuietHours,
                ReunionHours: reunionHours ?? cur.ReunionHours);
            _machine.Configure(next, now);
            SaveToDiskLocked();
            snap = _machine.Snapshot();
            cancelDisabled = !next.Enabled;
        }
        if (cancelDisabled)
        {
            CancelActiveCycle("disabled", returnToRestIfDisabled: true);
        }
        return snap;
    }

    public void NotifyActivity(DateTime? utcNow = null)
    {
        CancelActiveCycle("activity", returnToRestIfDisabled: false);
        lock (_lock)
        {
            _machine.NotifyActivity(utcNow ?? DateTime.UtcNow);
        }
    }

    public void CancelActiveCycle(string reason, bool returnToRestIfDisabled = false)
    {
        CancellationTokenSource? toCancel;
        lock (_lock)
        {
            toCancel = _activeCycleCts;
            if (toCancel is not null && returnToRestIfDisabled)
            {
                _returnToRestOnCancel = true;
            }
        }
        if (toCancel is not null)
        {
            try { toCancel.Cancel(); } catch { }
            _log?.Invoke($"IdlePresence cycle cancel requested ({reason})");
        }
    }

    public (IdlePresenceAction Action, string? Reason) PollDue(IdlePresenceGuardInput guards, DateTime? utcNow = null)
    {
        lock (_lock)
        {
            if (IsCycleActive) return (IdlePresenceAction.None, null);
            return _machine.PollDue(utcNow ?? DateTime.UtcNow, guards);
        }
    }

    public (IdlePresenceAction Action, string? Reason) TryTriggerFromSound(IdlePresenceGuardInput guards, DateTime? utcNow = null)
    {
        lock (_lock)
        {
            if (IsCycleActive) return (IdlePresenceAction.None, "active");
            return _machine.TryTriggerFromSound(utcNow ?? DateTime.UtcNow, guards);
        }
    }

    public async Task RunCycleAsync(
        MuseHeadController head,
        bool isWatchCheck,
        CancellationToken outerCt = default)
    {
        if (_disposed) return;
        if (Interlocked.CompareExchange(ref _cycleInProgress, 1, 0) != 0) return;

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
        linkedCts.CancelAfter(MaxCycleMs);
        lock (_lock)
        {
            _activeCycleCts = linkedCts;
            _returnToRestOnCancel = false;
            _machine.BeginScan();
        }

        CancellationToken ct = linkedCts.Token;
        bool gateAcquired = false;
        var sw = Stopwatch.StartNew();
        int totalSamples = 0;
        double lastLuma = 0.0;
        float bestScoreSeen = 0.0f;
        float bestFaceScoreSeen = 0.0f;
        double bestWidthSeen = 0.0;
        double currentYaw = 0.0;
        double currentPitch = IdlePresenceMachine.LowSearchPitchDeg;
        bool foundFace = false;
        IdlePresenceReunionEvent? reunionEvent = null;

        try
        {
            // Sans file d'attente : si la caméra est déjà prise (jeu, photo, scan), on saute le cycle en silence.
            gateAcquired = await MuseDeviceTools.HighResCameraGate.WaitAsync(0, ct).ConfigureAwait(false);
            if (!gateAcquired)
            {
                lock (_lock) _machine.AbortScan(DateTime.UtcNow, NextJitter());
                return;
            }

            MuseHeadPoseState initialPose = await head.TryPingPoseAsync(ct).ConfigureAwait(false);
            if (!initialPose.Connected)
            {
                lock (_lock) _machine.AbortScan(DateTime.UtcNow, NextJitter());
                return;
            }
            currentYaw = initialPose.Yaw;
            currentPitch = initialPose.Pitch;

            IReadOnlyList<CameraDeviceInfo> devices = await CameraCapture.ListCamerasAsync(ct).ConfigureAwait(false);
            string? preferred = CameraCapture.ResolvePreferredName(CameraFacing.Front);
            CameraDeviceInfo? selected = CameraCapture.SelectDevice(devices, CameraFacing.Front, preferred);
            if (selected is null)
            {
                lock (_lock) _machine.AbortScan(DateTime.UtcNow, NextJitter());
                return;
            }

            using MuseYuNetFaceDetector detector = MuseYuNetFaceDetector.CreateDefault(
                inputWidth: MuseFaceTracker.DefaultInputWidth,
                inputHeight: MuseFaceTracker.DefaultInputHeight,
                scoreThreshold: IdlePresenceMachine.MinConfirmScore,
                nmsThreshold: 0.30f,
                intraOpNumThreads: 2,
                preferDynamicModel: true);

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
                lock (_lock) _machine.AbortScan(DateTime.UtcNow, NextJitter());
                return;
            }

            MediaFrameFormat? fmt = source.SupportedFormats
                .Where(f => f.VideoFormat is not null && f.VideoFormat.Width > 0 && f.VideoFormat.Height > 0
                    && f.VideoFormat.Width <= 640 && f.VideoFormat.Height <= 480)
                .OrderByDescending(f => f.FrameRate is { Denominator: > 0 } ? (double)f.FrameRate.Numerator / f.FrameRate.Denominator : 0.0)
                .FirstOrDefault();
            if (fmt is not null)
            {
                try { await source.SetFormatAsync(fmt).AsTask(ct).ConfigureAwait(false); } catch { }
            }

            using MediaFrameReader reader = await capture.CreateFrameReaderAsync(source, MediaEncodingSubtypes.Bgra8)
                .AsTask(ct).ConfigureAwait(false);
            reader.AcquisitionMode = MediaFrameReaderAcquisitionMode.Realtime;
            MediaFrameReaderStartStatus startStatus = await reader.StartAsync().AsTask(ct).ConfigureAwait(false);
            if (startStatus != MediaFrameReaderStartStatus.Success)
            {
                lock (_lock) _machine.AbortScan(DateTime.UtcNow, NextJitter());
                return;
            }

            byte[]? frameBuf = null;

            async Task<(DetectedFace? Face, int W, int H)> SamplePositionAsync(int maxSamples, bool warmup, int interSampleDelayMs = 80)
            {
                int taken = 0;
                int warmFrames = 0;
                int w = 0;
                int h = 0;
                int attempts = 0;
                int maxAttempts = warmup ? 28 : 12;
                var posSw = Stopwatch.StartNew();

                while (attempts < maxAttempts && taken < maxSamples && !ct.IsCancellationRequested)
                {
                    attempts++;
                    bool gotFrame = false;
                    using (MediaFrameReference? frame = reader.TryAcquireLatestFrame())
                    {
                        using SoftwareBitmap? sb = frame?.VideoMediaFrame?.SoftwareBitmap;
                        if (sb is not null)
                        {
                            SoftwareBitmap? converted = sb.BitmapPixelFormat != BitmapPixelFormat.Bgra8
                                ? SoftwareBitmap.Convert(sb, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied)
                                : null;
                            try
                            {
                                SoftwareBitmap bgra = converted ?? sb;
                                w = bgra.PixelWidth;
                                h = bgra.PixelHeight;
                                int bytes = w * h * 4;
                                if (bytes > 0)
                                {
                                    if (frameBuf is null || frameBuf.Length != bytes) frameBuf = new byte[bytes];
                                    bgra.CopyToBuffer(frameBuf.AsBuffer());
                                    gotFrame = true;
                                }
                            }
                            finally
                            {
                                converted?.Dispose();
                            }
                        }
                    }

                    if (!gotFrame)
                    {
                        await Task.Delay(50, ct).ConfigureAwait(false);
                        continue;
                    }

                    double luma = CameraCapture.MeasureAverageLuma(frameBuf!);
                    lastLuma = luma;
                    if (warmup)
                    {
                        warmFrames++;
                        bool aeReady = (warmFrames >= 3 && posSw.ElapsedMilliseconds >= 350 && luma >= 28.0)
                            || posSw.ElapsedMilliseconds >= 1500;
                        if (!aeReady)
                        {
                            await Task.Delay(80, ct).ConfigureAwait(false);
                            continue;
                        }
                        warmup = false;
                    }

                    taken++;
                    totalSamples++;
                    IReadOnlyList<DetectedFace> faces = detector.DetectFromBgra(frameBuf!, w, h);
                    if (detector.LastMaxScore > bestScoreSeen) bestScoreSeen = detector.LastMaxScore;
                    if (faces.Count > 0)
                    {
                        double fwNorm = (double)faces[0].Width / w;
                        if (faces[0].Score >= bestFaceScoreSeen)
                        {
                            bestFaceScoreSeen = faces[0].Score;
                            bestWidthSeen = fwNorm;
                        }
                    }
                    DetectedFace? valid = faces.FirstOrDefault(f => IdlePresenceMachine.IsValidPresenceFace(f, w, h));
                    if (valid is not null)
                    {
                        return (valid, w, h);
                    }
                    await Task.Delay(interSampleDelayMs, ct).ConfigureAwait(false);
                }

                return (null, w, h);
            }

            async Task MoveSlowlyToAsync(double targetYaw, double targetPitch, double? maxSpeedDegPerSec = null)
            {
                double clampedYaw = Math.Clamp(targetYaw, MuseFaceFramingController.MinYawDeg, MuseFaceFramingController.MaxYawDeg);
                double clampedPitch = Math.Clamp(targetPitch, MuseHeadController.MinGesturePitchDeg, MuseFaceFramingController.MaxPitchDeg);
                double dist = Math.Max(Math.Abs(clampedYaw - currentYaw), Math.Abs(clampedPitch - currentPitch));
                if (dist < 1.5) return;

                double speed = maxSpeedDegPerSec ?? SlowMoveDegPerSec;
                double durationSec = Math.Clamp(dist / speed, 0.45, 3.2);
                string movesJson = string.Format(
                    CultureInfo.InvariantCulture,
                    "[{{\"t\":0.0,\"yaw\":{0:F1},\"pitch\":{1:F1},\"roll\":0.0}},{{\"t\":{2:F2},\"yaw\":{3:F1},\"pitch\":{4:F1},\"roll\":0.0}}]",
                    currentYaw, currentPitch, durationSec, clampedYaw, clampedPitch);
                await head.SendAbsoluteMovesJsonAsync(movesJson, ct).ConfigureAwait(false);
                currentYaw = clampedYaw;
                currentPitch = clampedPitch;
                await Task.Delay((int)Math.Round(durationSec * 1000.0) + StepSettleMs, ct).ConfigureAwait(false);
            }

            async Task CenterOnFaceAsync(DetectedFace initialFace, int fw, int fh)
            {
                DetectedFace f = initialFace;
                if (IdlePresenceMachine.IsFaceComfortablyVisible(f, fw, fh))
                {
                    return;
                }
                for (int step = 0; step < 2 && !ct.IsCancellationRequested; step++)
                {
                    if (IdlePresenceMachine.IsFaceComfortablyVisible(f, fw, fh))
                    {
                        break;
                    }
                    double errX = (f.TargetX / fw) - MuseFaceFramingController.TargetXNorm;
                    double targetY = MuseFaceFramingController.ComputeTargetYNorm(f, fh);
                    double errY = (f.TargetY / fh) - targetY;
                    double dYaw = Math.Clamp(-errX * MuseFaceFramingController.HorizontalFovDeg * MuseFaceFramingController.Gain, -MuseFaceFramingController.MaxStepDeg, MuseFaceFramingController.MaxStepDeg);
                    double dPitch = Math.Clamp(-errY * MuseFaceFramingController.VerticalFovDeg * MuseFaceFramingController.Gain, -MuseFaceFramingController.MaxStepDeg, MuseFaceFramingController.MaxStepDeg);
                    if (Math.Abs(dYaw) < IdlePresenceMachine.IdleCenterDeadbandDeg && Math.Abs(dPitch) < IdlePresenceMachine.IdleCenterDeadbandDeg)
                    {
                        break;
                    }
                    double nextYaw = Math.Clamp(currentYaw + dYaw, MuseFaceFramingController.MinYawDeg, MuseFaceFramingController.MaxYawDeg);
                    // Le plafond mémorisé n'est jamais une limite pour suivre quelqu'un debout : autoriser jusqu'à MaxPitchDeg.
                    double nextPitch = Math.Clamp(currentPitch + dPitch, MuseFaceFramingController.MinPitchDeg, MuseFaceFramingController.MaxPitchDeg);
                    await MoveSlowlyToAsync(nextYaw, nextPitch, maxSpeedDegPerSec: 36.0).ConfigureAwait(false);
                    head.GestureAnchorYawDeg = currentYaw;
                    head.GestureAnchorPitchDeg = currentPitch;
                    var (nextF, nw, nh) = await SamplePositionAsync(1, warmup: false).ConfigureAwait(false);
                    if (nextF is null) break;
                    f = nextF;
                    fw = nw;
                    fh = nh;
                }
            }

            try
            {
                if (isWatchCheck)
                {
                    var (hit, w, h) = await SamplePositionAsync(4, warmup: true, interSampleDelayMs: 160).ConfigureAwait(false);
                    if (hit is not null)
                    {
                        foundFace = true;
                        await CenterOnFaceAsync(hit, w, h).ConfigureAwait(false);
                        head.GestureAnchorYawDeg = currentYaw;
                        head.GestureAnchorPitchDeg = currentPitch;
                    }
                }
                else
                {
                    double startYaw = currentYaw;
                    double startPitch = currentPitch;
                    // Vérifier d'abord la pose courante SANS bouger la tête (évite de partir sur last_face_yaw si quelqu'un est déjà devant).
                    var (initialHit, iw, ih) = await SamplePositionAsync(SamplesPerPosition, warmup: true).ConfigureAwait(false);
                    if (initialHit is not null)
                    {
                        foundFace = true;
                        await CenterOnFaceAsync(initialHit, iw, ih).ConfigureAwait(false);
                        head.GestureAnchorYawDeg = currentYaw;
                        head.GestureAnchorPitchDeg = currentPitch;
                    }
                    else
                    {
                        double? lastYaw;
                        lock (_lock) lastYaw = _machine.LastFaceYaw;
                        double? ceilingPitch = _roomCeilingPitchProvider?.Invoke();
                        double highPitch = IdlePresenceMachine.ResolveHighSearchPitchDeg(ceilingPitch);
                        (double Yaw, double Pitch)[] poses = IdlePresenceMachine.BuildSweepPoses(lastYaw, ceilingPitch);
                        _log?.Invoke(string.Create(
                            CultureInfo.InvariantCulture,
                            $"IdlePresence sweep: poses={poses.Length} highPitch={highPitch:0.#}° ceilingRef={(ceilingPitch.HasValue ? ceilingPitch.Value.ToString("0.#", CultureInfo.InvariantCulture) + "°" : "none")}"));
                        foreach (var (yaw, pitch) in poses)
                        {
                            ct.ThrowIfCancellationRequested();
                            if (sw.ElapsedMilliseconds >= MaxCycleMs - 1500) break;

                            // Pose initiale déjà inspectée avant de bouger.
                            if (Math.Abs(yaw - startYaw) < 10.0 && Math.Abs(pitch - startPitch) < 6.0)
                            {
                                continue;
                            }

                            if (Math.Abs(yaw - currentYaw) >= 1.5 || Math.Abs(pitch - currentPitch) >= 1.5)
                            {
                                await MoveSlowlyToAsync(yaw, pitch).ConfigureAwait(false);
                            }

                            var (hit, w, h) = await SamplePositionAsync(SamplesPerPosition, warmup: false).ConfigureAwait(false);
                            if (hit is not null)
                            {
                                foundFace = true;
                                await CenterOnFaceAsync(hit, w, h).ConfigureAwait(false);
                                head.GestureAnchorYawDeg = currentYaw;
                                head.GestureAnchorPitchDeg = currentPitch;
                                break;
                            }
                        }

                        if (!foundFace)
                        {
                            await MoveSlowlyToAsync(0.0, MuseHeadController.ActiveRestPitchDeg).ConfigureAwait(false);
                            head.ResetGestureAnchor();
                        }
                    }
                }
            }
            finally
            {
                try { await reader.StopAsync().AsTask(CancellationToken.None).ConfigureAwait(false); } catch { }
            }

            if (isWatchCheck)
            {
                bool lostConfirmed;
                lock (_lock)
                {
                    lostConfirmed = _machine.RecordWatchCheck(DateTime.UtcNow, foundFace, currentYaw, currentPitch, NextJitter());
                    SaveToDiskLocked();
                }
                if (lostConfirmed)
                {
                    await head.SendPoseAsync(0.0, MuseHeadController.ActiveRestPitchDeg, null, CancellationToken.None).ConfigureAwait(false);
                    currentYaw = 0.0;
                    currentPitch = MuseHeadController.ActiveRestPitchDeg;
                    head.ResetGestureAnchor();
                }
            }
            else
            {
                lock (_lock)
                {
                    reunionEvent = _machine.RecordScanResult(
                        DateTime.UtcNow, DateTime.Now, foundFace, currentYaw, currentPitch, NextJitter());
                    SaveToDiskLocked();
                }
            }

            _log?.Invoke(string.Format(
                CultureInfo.InvariantCulture,
                "IdlePresence cycle mode={0} result={1} yaw={2:F1} pitch={3:F1} samples={4} luma={5:F0} maxScore={6:F2} bestW={7:F2} ms={8}",
                isWatchCheck ? "watch" : "scan",
                foundFace ? "face" : "none",
                currentYaw, currentPitch, totalSamples, lastLuma, bestScoreSeen, bestWidthSeen, sw.ElapsedMilliseconds));

            if (foundFace && !isWatchCheck)
            {
                FaceConfirmed?.Invoke(currentYaw, currentPitch);
            }
            if (reunionEvent is not null)
            {
                _log?.Invoke(string.Format(
                    CultureInfo.InvariantCulture,
                    "IdlePresence reunion event: last_seen_hours_ago={0:F1} yaw={1:F1} pitch={2:F1}",
                    reunionEvent.LastSeenHoursAgo, reunionEvent.Yaw, reunionEvent.Pitch));
                ReunionDetected?.Invoke(reunionEvent);
            }
        }
        catch (OperationCanceledException)
        {
            bool returnRest;
            lock (_lock)
            {
                returnRest = _returnToRestOnCancel;
                _machine.AbortScan(DateTime.UtcNow, NextJitter());
            }
            if (returnRest)
            {
                try
                {
                    await head.SendPoseAsync(0.0, MuseHeadController.ActiveRestPitchDeg, null, CancellationToken.None).ConfigureAwait(false);
                    head.ResetGestureAnchor();
                }
                catch { }
            }
            _log?.Invoke($"IdlePresence cycle result=cancelled samples={totalSamples} ms={sw.ElapsedMilliseconds}");
        }
        catch (Exception ex)
        {
            lock (_lock) _machine.AbortScan(DateTime.UtcNow, NextJitter());
            _log?.Invoke($"IdlePresence cycle error: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            lock (_lock)
            {
                if (ReferenceEquals(_activeCycleCts, linkedCts))
                {
                    _activeCycleCts = null;
                }
                _returnToRestOnCancel = false;
            }
            if (gateAcquired)
            {
                try { MuseDeviceTools.HighResCameraGate.Release(); } catch { }
            }
            Interlocked.Exchange(ref _cycleInProgress, 0);
        }
    }

    private double NextJitter()
    {
        lock (_lock) return _rng.NextDouble() * 2.0 - 1.0;
    }

    private void LoadFromDisk()
    {
        try
        {
            if (!File.Exists(_configPath)) return;
            string json = File.ReadAllText(_configPath);
            IdlePresencePersistedData? data = JsonSerializer.Deserialize<IdlePresencePersistedData>(json);
            if (data is null) return;
            var cfg = IdlePresenceMachine.SanitizeConfig(new IdlePresenceConfig(
                Enabled: data.Enabled,
                AfterMinutes: data.AfterMinutes,
                IntervalMinutes: data.IntervalMinutes,
                QuietHours: data.QuietHours,
                ReunionHours: data.ReunionHours));
            lock (_lock)
            {
                _machine.Configure(cfg, DateTime.UtcNow);
                _machine.HydratePersistedTimestamps(
                    data.LastCycleAtUtc, data.LastFaceAtUtc, data.LastFaceYaw,
                    data.LastReunionAtUtc, data.LastSeenAtUtc);
            }
        }
        catch (Exception ex)
        {
            _log?.Invoke($"IdlePresence load warning: {ex.Message}");
        }
    }

    private void SaveToDiskLocked()
    {
        try
        {
            string? dir = Path.GetDirectoryName(_configPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var data = new IdlePresencePersistedData
            {
                Enabled = _machine.Config.Enabled,
                AfterMinutes = _machine.Config.AfterMinutes,
                IntervalMinutes = _machine.Config.IntervalMinutes,
                QuietHours = _machine.Config.QuietHours,
                ReunionHours = _machine.Config.ReunionHours,
                LastCycleAtUtc = _machine.LastCycleUtc,
                LastFaceAtUtc = _machine.LastFaceUtc,
                LastFaceYaw = _machine.LastFaceYaw,
                LastReunionAtUtc = _machine.LastReunionAtUtc,
                LastSeenAtUtc = _machine.LastSeenUtc,
            };
            string tmp = _configPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, _configPath, overwrite: true);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"IdlePresence save warning: {ex.Message}");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelActiveCycle("dispose", returnToRestIfDisabled: false);
    }
}
