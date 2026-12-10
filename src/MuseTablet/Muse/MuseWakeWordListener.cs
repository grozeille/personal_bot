using System.Threading.Channels;
using NAudio.Wave;

namespace MuseTablet.Muse;

/// <summary>
/// Écoute mains libres always-on "Hey Patate" (openWakeWord ONNX 16 kHz, ~3 % CPU sur Atom Z3745D).
/// - Stoppe proprement le micro 16 kHz pendant l'enregistrement 24 kHz, la lecture TTS ou le mode face contre table.
/// - Anti-rebond 3 s pour éviter tout double déclenchement.
/// </summary>
internal sealed class MuseWakeWordListener : IDisposable
{
    private static readonly TimeSpan Cooldown = TimeSpan.FromSeconds(3);

    private readonly OpenWakeWordEngine _engine;
    private readonly object _micLock = new();
    private readonly Channel<byte[]> _chunks = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(24)
    {
        SingleReader = true,
        SingleWriter = false,
        FullMode = BoundedChannelFullMode.DropOldest,
    });
    private readonly CancellationTokenSource _cts = new();

    private WaveInEvent? _waveIn;
    private Task? _worker;
    private DateTime _lastTriggerUtc = DateTime.MinValue;
    private volatile bool _paused;
    private bool _disposed;

    public string ModelName => _engine.ModelName;
    public bool IsListening => !_paused && _waveIn is not null;

    public event Action<float>? WakeDetected;

    public MuseWakeWordListener(OpenWakeWordEngine engine)
    {
        _engine = engine;
    }

    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_worker is null)
        {
            _worker = Task.Run(() => WorkerLoopAsync(_cts.Token));
        }
        Resume();
    }

    public void Pause()
    {
        _paused = true;
        lock (_micLock)
        {
            StopMicLocked();
        }
    }

    public void Resume()
    {
        if (_disposed) return;
        _paused = false;
        lock (_micLock)
        {
            if (_waveIn is not null) return;
            try
            {
                var mic = new WaveInEvent
                {
                    DeviceNumber = 0,
                    WaveFormat = new WaveFormat(OpenWakeWordEngine.SampleRate, 16, 1),
                    BufferMilliseconds = 80, // exactement 1280 échantillons par callback
                };
                mic.DataAvailable += (_, e) =>
                {
                    if (_paused || e.BytesRecorded <= 0) return;
                    byte[] copy = new byte[e.BytesRecorded];
                    Buffer.BlockCopy(e.Buffer, 0, copy, 0, e.BytesRecorded);
                    _chunks.Writer.TryWrite(copy);
                };
                _waveIn = mic;
                mic.StartRecording();
            }
            catch
            {
                StopMicLocked();
            }
        }
    }

    private void StopMicLocked()
    {
        if (_waveIn is null) return;
        try { _waveIn.StopRecording(); } catch { }
        try { _waveIn.Dispose(); } catch { }
        _waveIn = null;
    }

    private async Task WorkerLoopAsync(CancellationToken ct)
    {
        try
        {
            await foreach (byte[] chunk in _chunks.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                if (_paused) continue;
                var (detected, score) = _engine.FeedPcm16Bytes(chunk);
                if (!detected) continue;

                DateTime now = DateTime.UtcNow;
                if (now - _lastTriggerUtc < Cooldown) continue;
                _lastTriggerUtc = now;

                // Pause immédiate du micro 16 kHz avant de notifier l'UI (qui va ouvrir le micro 24 kHz)
                Pause();
                _engine.Reset();
                WakeDetected?.Invoke(score);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
        }
    }

    /// <summary>Génère un petit bip montant doux (PCM16 24 kHz, 120 ms) pour confirmer le réveil "Hey Patate".</summary>
    public static byte[] BuildWakeChimePcm24k()
    {
        const int sr = MuseVoiceCall.SampleRate;
        int totalSamples = (int)(sr * 0.13);
        byte[] pcm = new byte[totalSamples * 2];
        for (int i = 0; i < totalSamples; i++)
        {
            double t = (double)i / sr;
            double freq = t < 0.065 ? 587.33 : 880.0; // Ré5 -> La5 (doux et clair)
            double env = Math.Sin(Math.PI * i / totalSamples);
            short sample = (short)(Math.Sin(2.0 * Math.PI * freq * t) * env * 6500.0);
            pcm[i * 2] = (byte)(sample & 0xFF);
            pcm[i * 2 + 1] = (byte)((sample >> 8) & 0xFF);
        }
        return pcm;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _paused = true;
        try { _cts.Cancel(); } catch { }
        lock (_micLock) { StopMicLocked(); }
        _chunks.Writer.TryComplete();
        if (_worker is not null)
        {
            try { _worker.Wait(1000); } catch { }
        }
        _engine.Dispose();
        _cts.Dispose();
    }
}
