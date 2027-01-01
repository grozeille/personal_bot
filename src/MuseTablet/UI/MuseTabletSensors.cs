using System.Diagnostics;
using Windows.Devices.Sensors;

namespace MuseTablet.UI;

/// <summary>
/// Capteurs WinRT natifs (accéléromètre secousse + orientation face contre table).
/// Renvoie silencieusement null sur PC fixe sans capteur matériel.
/// </summary>
internal sealed class MuseTabletSensors : IDisposable
{
    public const float DarkThresholdLux = 5.0f;
    public const float BrightThresholdLux = 15.0f;
    public const double DarkHoldSeconds = 12.0;

    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Queue<TimeSpan> _shakeHits = new();
    private Accelerometer? _accel;
    private Gyrometer? _gyro;
    private SimpleOrientationSensor? _orient;
    private LightSensor? _light;
    private readonly object _motionLock = new();
    private double _lastGx, _lastGy, _lastGz;
    private double _lastAx, _lastAy, _lastAz;
    private bool _hasAccelSample;
    private bool _gInit;
    private double _gx, _gy, _gz;
    private TimeSpan _lastShake = TimeSpan.MinValue;
    private bool _faceDown;
    private bool _ambientDark;
    private TimeSpan? _darkSince;

    public bool HasHardware => _accel is not null || _orient is not null || _light is not null;
    public bool IsAmbientDark => _ambientDark;

    public event Action? Shaken;
    public event Action<bool>? FlipChanged;
    public event Action<bool, float>? AmbientDarkChanged;

    public void Start()
    {
        try
        {
            _accel = Accelerometer.GetDefault();
            if (_accel is not null)
            {
                _accel.ReportInterval = Math.Max(_accel.MinimumReportInterval, 50u);
                _accel.ReadingChanged += OnAccelReading;
            }
        }
        catch { _accel = null; }

        try
        {
            _gyro = Gyrometer.GetDefault();
        }
        catch { _gyro = null; }

        try
        {
            _orient = SimpleOrientationSensor.GetDefault();
            if (_orient is not null)
            {
                _orient.OrientationChanged += OnOrientationChanged;
            }
        }
        catch { _orient = null; }

        try
        {
            _light = LightSensor.GetDefault();
            if (_light is not null)
            {
                _light.ReportInterval = Math.Max(_light.MinimumReportInterval, 1000u);
                _light.ReadingChanged += OnLightReading;
                LightSensorReading? initial = _light.GetCurrentReading();
                if (initial is not null)
                {
                    FeedLightLux(initial.IlluminanceInLux, _clock.Elapsed);
                }
            }
        }
        catch { _light = null; }
    }

    public void SimulateShake() => Shaken?.Invoke();

    public void SimulateFlipToggle()
    {
        _faceDown = !_faceDown;
        FlipChanged?.Invoke(_faceDown);
    }

    public void SimulateDarkToggle()
    {
        _ambientDark = !_ambientDark;
        _darkSince = null;
        AmbientDarkChanged?.Invoke(_ambientDark, _ambientDark ? 1.0f : 60.0f);
    }

    internal bool FeedLightLux(float lux, TimeSpan now)
    {
        if (!float.IsFinite(lux) || lux < 0f) return false;

        if (!_ambientDark)
        {
            if (lux < DarkThresholdLux)
            {
                _darkSince ??= now;
                if ((now - _darkSince.Value).TotalSeconds >= DarkHoldSeconds)
                {
                    _ambientDark = true;
                    _darkSince = null;
                    AmbientDarkChanged?.Invoke(true, lux);
                    return true;
                }
            }
            else
            {
                _darkSince = null;
            }
        }
        else
        {
            if (lux >= BrightThresholdLux)
            {
                _ambientDark = false;
                _darkSince = null;
                AmbientDarkChanged?.Invoke(false, lux);
                return true;
            }
        }
        return false;
    }

    private void OnLightReading(LightSensor sender, LightSensorReadingChangedEventArgs args)
    {
        FeedLightLux(args.Reading.IlluminanceInLux, _clock.Elapsed);
    }

    public (double Gx, double Gy, double Gz, double Ax, double Ay, double Az)? ReadMotionSnapshot()
    {
        if (_gyro is null || _accel is null) return null;
        try
        {
            GyrometerReading? g = _gyro.GetCurrentReading();
            AccelerometerReading? a = _accel.GetCurrentReading();
            if (g is not null)
            {
                lock (_motionLock)
                {
                    _lastGx = g.AngularVelocityX;
                    _lastGy = g.AngularVelocityY;
                    _lastGz = g.AngularVelocityZ;
                }
            }
            if (a is not null)
            {
                lock (_motionLock)
                {
                    _lastAx = a.AccelerationX;
                    _lastAy = a.AccelerationY;
                    _lastAz = a.AccelerationZ;
                    _hasAccelSample = true;
                }
            }
            lock (_motionLock)
            {
                if (!_hasAccelSample || g is null) return null;
                return (_lastGx, _lastGy, _lastGz, _lastAx, _lastAy, _lastAz);
            }
        }
        catch
        {
            return null;
        }
    }

    private void OnAccelReading(Accelerometer sender, AccelerometerReadingChangedEventArgs args)
    {
        var r = args.Reading;
        lock (_motionLock)
        {
            _lastAx = r.AccelerationX;
            _lastAy = r.AccelerationY;
            _lastAz = r.AccelerationZ;
            _hasAccelSample = true;
        }
        TimeSpan now = _clock.Elapsed;
        if (!_gInit)
        {
            _gx = r.AccelerationX; _gy = r.AccelerationY; _gz = r.AccelerationZ;
            _gInit = true;
            return;
        }
        _gx = 0.8 * _gx + 0.2 * r.AccelerationX;
        _gy = 0.8 * _gy + 0.2 * r.AccelerationY;
        _gz = 0.8 * _gz + 0.2 * r.AccelerationZ;

        double lin = Math.Sqrt(
            Math.Pow(r.AccelerationX - _gx, 2) +
            Math.Pow(r.AccelerationY - _gy, 2) +
            Math.Pow(r.AccelerationZ - _gz, 2));

        while (_shakeHits.Count > 0 && (now - _shakeHits.Peek()).TotalMilliseconds > 450)
        {
            _shakeHits.Dequeue();
        }
        if (lin > 0.95)
        {
            _shakeHits.Enqueue(now);
            if (_shakeHits.Count >= 3 && (_lastShake == TimeSpan.MinValue || (now - _lastShake).TotalSeconds >= 2.0))
            {
                _shakeHits.Clear();
                _lastShake = now;
                Shaken?.Invoke();
            }
        }
    }

    private void OnOrientationChanged(SimpleOrientationSensor sender, SimpleOrientationSensorOrientationChangedEventArgs args)
    {
        bool down = args.Orientation == SimpleOrientation.Facedown;
        if (down != _faceDown)
        {
            _faceDown = down;
            FlipChanged?.Invoke(down);
        }
    }

    public void Dispose()
    {
        if (_accel is not null)
        {
            _accel.ReadingChanged -= OnAccelReading;
            _accel = null;
        }
        _gyro = null;
        if (_orient is not null)
        {
            _orient.OrientationChanged -= OnOrientationChanged;
            _orient = null;
        }
        if (_light is not null)
        {
            _light.ReadingChanged -= OnLightReading;
            _light = null;
        }
    }
}
