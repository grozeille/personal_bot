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
    private readonly ManualResetEventSlim _stoppedEvent = new(true);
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
    private int _retryLoopActive;
    private bool _disposed;

    public string ModelName => _engine.ModelName;
    public bool IsListening => !_paused && _waveIn is not null;

    public event Action<float>? WakeDetected;
    public event Action<string>? LogMessage;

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

    private void ScheduleRetryLoop()
    {
        if (_paused || _disposed || Interlocked.CompareExchange(ref _retryLoopActive, 1, 0) != 0) return;
        _ = Task.Run(async () =>
        {
            try
            {
                for (int i = 0; i < 15 && !_cts.IsCancellationRequested && !_disposed; i++)
                {
                    await Task.Delay(2000, _cts.Token).ConfigureAwait(false);
                    if (_paused || _disposed || _waveIn is not null) return;
                    if (TryOpenMicOnce(logOnError: i == 14))
                    {
                        LogMessage?.Invoke($"WakeWord mic recovered on retry #{i + 1} (listening=True).");
                        return;
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                Interlocked.Exchange(ref _retryLoopActive, 0);
            }
        });
    }

    private bool TryOpenMicOnce(bool logOnError)
    {
        lock (_micLock)
        {
            if (_waveIn is not null) return true;
            if (_paused || _disposed) return false;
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
                mic.RecordingStopped += (_, _) => _stoppedEvent.Set();
                _stoppedEvent.Reset();
                _waveIn = mic;
                mic.StartRecording();
                return true;
            }
            catch (Exception ex)
            {
                if (logOnError)
                {
                    LogMessage?.Invoke($"WakeWord mic open failed: {ex.GetType().Name}: {ex.Message}");
                }
                StopMicLocked();
                return false;
            }
        }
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
        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (_paused || _disposed) return;
            if (TryOpenMicOnce(logOnError: attempt == 2))
            {
                return;
            }
            if (attempt < 2)
            {
                Thread.Sleep(200);
            }
        }
        ScheduleRetryLoop();
    }

    private void StopMicLocked()
    {
        if (_waveIn is null) return;
        WaveInEvent mic = _waveIn;
        _waveIn = null;
        try { mic.StopRecording(); } catch { }
        // Attendre que le thread WinMM termine waveInReset/waveInClose (indispensable sur Intel SST Bay Trail)
        try { _stoppedEvent.Wait(450); } catch { }
        try { mic.Dispose(); } catch { }
        _stoppedEvent.Set();
        Thread.Sleep(40);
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
        _stoppedEvent.Dispose();
        _cts.Dispose();
    }
}
