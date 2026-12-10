using NAudio.Wave;

namespace MuseTablet.Muse;

/// <summary>Haut-parleur streaming PCM16LE mono 24 kHz (format natif de Muse /voice/realtime).</summary>
internal sealed class MuseSpeaker : IMuseAudioSink, IDisposable
{
    private readonly WaveOutEvent _output = new() { DesiredLatency = 160, NumberOfBuffers = 3 };
    private readonly BufferedWaveProvider _buffer;
    private bool _disposed;

    public int BufferedBytes => _buffer.BufferedBytes;

    public MuseSpeaker()
    {
        _buffer = new BufferedWaveProvider(new WaveFormat(MuseVoiceCall.SampleRate, 16, 1))
        {
            BufferDuration = TimeSpan.FromSeconds(90),
            DiscardOnBufferOverflow = true,
        };
        _output.Init(_buffer);
    }

    public void Start()
    {
        if (!_disposed && _output.PlaybackState != PlaybackState.Playing)
        {
            _output.Play();
        }
    }

    public void Stop()
    {
        if (_output.PlaybackState != PlaybackState.Stopped)
        {
            _output.Stop();
        }
    }

    public void WritePcm24k(byte[] pcm24k)
    {
        if (_disposed || pcm24k.Length == 0) return;
        _buffer.AddSamples(pcm24k, 0, pcm24k.Length);
    }

    public void Flush() => _buffer.ClearBuffer();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
        _output.Dispose();
    }
}

/// <summary>Capture micro native PCM16LE mono 24 kHz en trames de 40 ms (960 échantillons).</summary>
internal sealed class MuseMic24k : IDisposable
{
    private WaveInEvent? _waveIn;
    private bool _disposed;

    public event Action<byte[]>? FrameCaptured;

    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_waveIn is not null) return;

        var mic = new WaveInEvent
        {
            DeviceNumber = 0,
            WaveFormat = new WaveFormat(MuseVoiceCall.SampleRate, 16, 1),
            BufferMilliseconds = 40,
        };
        mic.DataAvailable += (_, e) =>
        {
            if (e.BytesRecorded <= 0) return;
            byte[] copy = new byte[e.BytesRecorded];
            Buffer.BlockCopy(e.Buffer, 0, copy, 0, e.BytesRecorded);
            FrameCaptured?.Invoke(copy);
        };
        _waveIn = mic;
        mic.StartRecording();
    }

    public void Stop()
    {
        _waveIn?.StopRecording();
        _waveIn?.Dispose();
        _waveIn = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }
}
