using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace MuseTablet.Muse;

/// <summary>
/// Moniteur léger d'énergie audio sortante (WASAPI loopback) utilisé uniquement pendant la chanson
/// pour moduler légèrement l'ouverture de bouche de Patate sans toucher au micro.
/// Silencieux et tolérant à toute erreur matérielle (repli automatique sur l'enveloppe LRC pure).
/// </summary>
internal sealed class MuseLoopbackEnergyMonitor : IDisposable
{
    private readonly object _lock = new();
    private WasapiLoopbackCapture? _capture;
    private double _smoothRms;
    private DateTime _lastSignalUtc = DateTime.MinValue;
    private bool _disposed;

    public double CurrentRms
    {
        get
        {
            lock (_lock)
            {
                if ((DateTime.UtcNow - _lastSignalUtc).TotalMilliseconds > 450)
                {
                    return 0.0;
                }
                return _smoothRms;
            }
        }
    }

    public bool HasLiveSignal
    {
        get
        {
            lock (_lock)
            {
                return (DateTime.UtcNow - _lastSignalUtc).TotalMilliseconds <= 600 && _smoothRms > 0.015;
            }
        }
    }

    public void Start()
    {
        lock (_lock)
        {
            if (_disposed || _capture is not null) return;
            try
            {
                var cap = new WasapiLoopbackCapture();
                cap.DataAvailable += OnDataAvailable;
                cap.RecordingStopped += (_, _) =>
                {
                    lock (_lock)
                    {
                        if (ReferenceEquals(_capture, cap))
                        {
                            _capture = null;
                            _smoothRms = 0.0;
                        }
                    }
                    try { cap.Dispose(); } catch { }
                };
                cap.StartRecording();
                _capture = cap;
            }
            catch
            {
                _capture = null;
                _smoothRms = 0.0;
            }
        }
    }

    public void Stop()
    {
        WasapiLoopbackCapture? cap;
        lock (_lock)
        {
            cap = _capture;
            _capture = null;
            _smoothRms = 0.0;
            _lastSignalUtc = DateTime.MinValue;
        }
        if (cap is null) return;
        try
        {
            cap.DataAvailable -= OnDataAvailable;
            cap.StopRecording();
        }
        catch
        {
        }
        try { cap.Dispose(); } catch { }
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded <= 0 || sender is not WasapiLoopbackCapture cap) return;
        WaveFormat fmt = cap.WaveFormat;
        double rms = ComputeNormalizedRms(e.Buffer, e.BytesRecorded, fmt.Encoding, fmt.BitsPerSample);
        lock (_lock)
        {
            double alpha = rms > _smoothRms ? 0.35 : 0.14;
            _smoothRms += (rms - _smoothRms) * alpha;
            if (rms > 0.008)
            {
                _lastSignalUtc = DateTime.UtcNow;
            }
        }
    }

    internal static double ComputeNormalizedRms(byte[] buffer, int bytesRecorded, WaveFormatEncoding encoding, int bitsPerSample)
    {
        if (buffer is null || bytesRecorded <= 0) return 0.0;
        double sumSq = 0.0;
        int count = 0;

        if (encoding == WaveFormatEncoding.IeeeFloat && bitsPerSample == 32)
        {
            int samples = bytesRecorded / 4;
            for (int i = 0; i < samples; i += 2) // sous-échantillonnage léger x2 pour l'Atom
            {
                float s = BitConverter.ToSingle(buffer, i * 4);
                if (float.IsFinite(s))
                {
                    sumSq += s * s;
                    count++;
                }
            }
        }
        else if (encoding == WaveFormatEncoding.Pcm && bitsPerSample == 16)
        {
            int samples = bytesRecorded / 2;
            for (int i = 0; i < samples; i += 2)
            {
                float s = BitConverter.ToInt16(buffer, i * 2) / 32768f;
                sumSq += s * s;
                count++;
            }
        }

        if (count == 0) return 0.0;
        return Math.Clamp(Math.Sqrt(sumSq / count) * 3.4, 0.0, 1.0);
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
        }
        Stop();
    }
}
