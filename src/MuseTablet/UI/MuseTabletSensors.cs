using System.Diagnostics;
using Windows.Devices.Sensors;

namespace MuseTablet.UI;

/// <summary>
/// Capteurs WinRT natifs (accéléromètre secousse + orientation face contre table).
/// Renvoie silencieusement null sur PC fixe sans capteur matériel.
/// </summary>
internal sealed class MuseTabletSensors : IDisposable
{
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Queue<TimeSpan> _shakeHits = new();
    private Accelerometer? _accel;
    private SimpleOrientationSensor? _orient;
    private bool _gInit;
    private double _gx, _gy, _gz;
    private TimeSpan _lastShake = TimeSpan.MinValue;
    private bool _faceDown;

    public bool HasHardware => _accel is not null || _orient is not null;

    public event Action? Shaken;
    public event Action<bool>? FlipChanged;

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
            _orient = SimpleOrientationSensor.GetDefault();
            if (_orient is not null)
            {
                _orient.OrientationChanged += OnOrientationChanged;
            }
        }
        catch { _orient = null; }
    }

    public void SimulateShake() => Shaken?.Invoke();

    public void SimulateFlipToggle()
    {
        _faceDown = !_faceDown;
        FlipChanged?.Invoke(_faceDown);
    }

    private void OnAccelReading(Accelerometer sender, AccelerometerReadingChangedEventArgs args)
    {
        var r = args.Reading;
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

        while (_shakeHits.Count > 0 && (now - _shakeHits.Peek()).TotalMilliseconds > 400)
        {
            _shakeHits.Dequeue();
        }
        if (lin > 1.35)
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
        if (_orient is not null)
        {
            _orient.OrientationChanged -= OnOrientationChanged;
            _orient = null;
        }
    }
}
