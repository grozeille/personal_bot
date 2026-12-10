using System.Windows.Forms;
using Microsoft.Win32;
using Windows.Devices.Sensors;

namespace TabletApp.Charm;

/// <summary>
/// Détecteur de secousse (Shake) pur et testable : filtre passe-haut |a - g| > thresholdG
/// sur 3 échantillons en &lt; 400 ms avec période réfractaire (cooldown) de 2 s.
/// </summary>
internal sealed class ShakeDetector
{
    private readonly double _thresholdG;
    private readonly TimeSpan _window;
    private readonly TimeSpan _cooldown;
    private readonly int _requiredSamples;
    private readonly Queue<TimeSpan> _hits = new();

    private bool _gravityInit;
    private double _gx;
    private double _gy;
    private double _gz;
    private TimeSpan _lastTriggeredAt = TimeSpan.MinValue;

    public ShakeDetector(
        double thresholdG = 1.35,
        int requiredSamples = 3,
        TimeSpan? window = null,
        TimeSpan? cooldown = null)
    {
        _thresholdG = Math.Clamp(thresholdG, 0.4, 5.0);
        _requiredSamples = Math.Max(1, requiredSamples);
        _window = window ?? TimeSpan.FromMilliseconds(400);
        _cooldown = cooldown ?? TimeSpan.FromSeconds(2);
    }

    public void Reset()
    {
        _hits.Clear();
        _gravityInit = false;
        _lastTriggeredAt = TimeSpan.MinValue;
    }

    /// <summary>
    /// Ingère un échantillon accéléromètre en unités G (x, y, z) à l'instant <paramref name="now"/>.
    /// Retourne true + intensité linéaire si une secousse est détectée.
    /// </summary>
    public bool Feed(double ax, double ay, double az, TimeSpan now, out double intensity)
    {
        if (!_gravityInit)
        {
            _gx = ax;
            _gy = ay;
            _gz = az;
            _gravityInit = true;
            intensity = 0.0;
            return false;
        }

        // Filtre passe-bas pour isoler la gravité g (~50 ms par échantillon, alpha = 0.8).
        const double alpha = 0.8;
        _gx = alpha * _gx + (1.0 - alpha) * ax;
        _gy = alpha * _gy + (1.0 - alpha) * ay;
        _gz = alpha * _gz + (1.0 - alpha) * az;

        double dx = ax - _gx;
        double dy = ay - _gy;
        double dz = az - _gz;
        intensity = Math.Sqrt(dx * dx + dy * dy + dz * dz);

        while (_hits.Count > 0 && (now - _hits.Peek()) > _window)
        {
            _hits.Dequeue();
        }

        if (intensity > _thresholdG)
        {
            _hits.Enqueue(now);
            bool cooldownOk = _lastTriggeredAt == TimeSpan.MinValue || (now - _lastTriggeredAt) >= _cooldown;
            if (_hits.Count >= _requiredSamples && cooldownOk)
            {
                _hits.Clear();
                _lastTriggeredAt = now;
                return true;
            }
        }

        return false;
    }
}

/// <summary>
/// Capteurs physiques Windows 100 % natifs WinRT/.NET (zéro dépendance externe, compatible win-x86) :
/// - Accéléromètre (secousse / shake)
/// - Orientation simple (face contre table / flip + rotation 90°/180°/270°)
/// - Alimentation / batterie (branchement chargeur + batterie faible &lt; 15 %)
/// - Mode simulation clavier dev sur PC fixe (F6 shake, F7 flip, F8 chargeur).
/// </summary>
internal sealed class DeviceSensors : IDisposable
{
    private readonly ShakeDetector _shake;
    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
    private readonly System.Windows.Forms.Timer _batteryPollTimer;

    private Accelerometer? _accelerometer;
    private SimpleOrientationSensor? _orientationSensor;
    private bool _started;
    private bool _disposed;

    private bool _lastPlugged;
    private int _lastBatteryPct = 100;
    private bool _lowBatteryNotified;
    private bool _faceDown;
    private int _orientationAngle;

    public bool HasHardwareAccelerometer => _accelerometer is not null;
    public bool HasHardwareOrientation => _orientationSensor is not null;
    public bool IsPlugged => _lastPlugged;
    public int BatteryPercent => _lastBatteryPct;
    public bool IsFaceDown => _faceDown;
    public int OrientationAngle => _orientationAngle;

    public event Action<double>? Shaken;
    public event Action<bool>? FlipChanged;
    public event Action<int>? OrientationChanged;
    public event Action<bool, int, bool>? PowerChanged; // (plugged, batteryPct, isLowBatteryAlert)

    public DeviceSensors(double shakeThresholdG = 1.35)
    {
        _shake = new ShakeDetector(shakeThresholdG);
        _batteryPollTimer = new System.Windows.Forms.Timer { Interval = 30_000 };
        _batteryPollTimer.Tick += (_, _) => PollPowerStatus(emitUnchanged: false);
    }

    public string BuildHudSummary()
    {
        string hw = HasHardwareAccelerometer ? "HW" : "Sim(F6-F8)";
        string pwr = _lastPlugged ? $"CHG {_lastBatteryPct}%" : $"BAT {_lastBatteryPct}%";
        string flip = _faceDown ? " FACE_DOWN" : "";
        return $"Capteurs[{hw}] {pwr}{flip}";
    }

    public void Start()
    {
        if (_started || _disposed)
        {
            return;
        }
        _started = true;

        ReadInitialPowerStatus();
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        _batteryPollTimer.Start();

        try
        {
            _accelerometer = Accelerometer.GetDefault();
            if (_accelerometer is not null)
            {
                _accelerometer.ReportInterval = Math.Max(_accelerometer.MinimumReportInterval, 50u);
                _accelerometer.ReadingChanged += OnAccelerometerReading;
            }
        }
        catch
        {
            _accelerometer = null;
        }

        try
        {
            _orientationSensor = SimpleOrientationSensor.GetDefault();
            if (_orientationSensor is not null)
            {
                _orientationSensor.OrientationChanged += OnSimpleOrientationChanged;
            }
        }
        catch
        {
            _orientationSensor = null;
        }
    }

    /// <summary>Simulation dev (F6) : déclenche une secousse.</summary>
    public void SimulateShake(double intensity = 1.8) =>
        Shaken?.Invoke(Math.Max(1.0, intensity));

    /// <summary>Simulation dev (F7) : bascule posé face contre table / relevé.</summary>
    public void SimulateFlipToggle()
    {
        _faceDown = !_faceDown;
        FlipChanged?.Invoke(_faceDown);
    }

    /// <summary>Simulation dev (F8) : bascule branchement / débranchement chargeur.</summary>
    public void SimulatePowerToggle()
    {
        _lastPlugged = !_lastPlugged;
        int pct = _lastPlugged ? Math.Min(100, Math.Max(20, _lastBatteryPct)) : 12;
        _lastBatteryPct = pct;
        bool lowAlert = !_lastPlugged && pct < 15;
        PowerChanged?.Invoke(_lastPlugged, _lastBatteryPct, lowAlert);
    }

    private void ReadInitialPowerStatus()
    {
        try
        {
            PowerStatus ps = SystemInformation.PowerStatus;
            _lastPlugged = ps.PowerLineStatus == PowerLineStatus.Online;
            _lastBatteryPct = ps.BatteryLifePercent is >= 0f and <= 1f
                ? (int)Math.Round(ps.BatteryLifePercent * 100f)
                : 100;
        }
        catch
        {
            _lastPlugged = true;
            _lastBatteryPct = 100;
        }
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.StatusChange)
        {
            PollPowerStatus(emitUnchanged: false);
        }
    }

    private void PollPowerStatus(bool emitUnchanged)
    {
        try
        {
            PowerStatus ps = SystemInformation.PowerStatus;
            bool plugged = ps.PowerLineStatus == PowerLineStatus.Online;
            int pct = ps.BatteryLifePercent is >= 0f and <= 1f
                ? (int)Math.Round(ps.BatteryLifePercent * 100f)
                : _lastBatteryPct;

            bool pluggedChanged = plugged != _lastPlugged;
            bool lowNow = !plugged && pct < 15 && !_lowBatteryNotified;
            if (plugged || pct >= 20)
            {
                _lowBatteryNotified = false;
            }

            _lastPlugged = plugged;
            _lastBatteryPct = pct;

            if (pluggedChanged || lowNow || emitUnchanged)
            {
                if (lowNow)
                {
                    _lowBatteryNotified = true;
                }
                PowerChanged?.Invoke(plugged, pct, lowNow);
            }
        }
        catch
        {
        }
    }

    private void OnAccelerometerReading(Accelerometer sender, AccelerometerReadingChangedEventArgs args)
    {
        AccelerometerReading r = args.Reading;
        if (_shake.Feed(r.AccelerationX, r.AccelerationY, r.AccelerationZ, _clock.Elapsed, out double intensity))
        {
            Shaken?.Invoke(intensity);
        }
    }

    private void OnSimpleOrientationChanged(SimpleOrientationSensor sender, SimpleOrientationSensorOrientationChangedEventArgs args)
    {
        SimpleOrientation o = args.Orientation;
        if (o == SimpleOrientation.Facedown)
        {
            if (!_faceDown)
            {
                _faceDown = true;
                FlipChanged?.Invoke(true);
            }
            return;
        }

        if (_faceDown)
        {
            _faceDown = false;
            FlipChanged?.Invoke(false);
        }

        int angle = o switch
        {
            SimpleOrientation.Rotated90DegreesCounterclockwise => 90,
            SimpleOrientation.Rotated180DegreesCounterclockwise => 180,
            SimpleOrientation.Rotated270DegreesCounterclockwise => 270,
            _ => 0,
        };
        if (angle != _orientationAngle)
        {
            _orientationAngle = angle;
            OrientationChanged?.Invoke(angle);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _batteryPollTimer.Stop();
        _batteryPollTimer.Dispose();
        if (_started)
        {
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        }
        if (_accelerometer is not null)
        {
            _accelerometer.ReadingChanged -= OnAccelerometerReading;
            _accelerometer = null;
        }
        if (_orientationSensor is not null)
        {
            _orientationSensor.OrientationChanged -= OnSimpleOrientationChanged;
            _orientationSensor = null;
        }
    }
}
