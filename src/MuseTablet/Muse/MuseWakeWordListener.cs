using System.Threading.Channels;
using NAudio.Wave;

namespace MuseTablet.Muse;

/// <summary>
/// Capture micro unique et continue à 16 kHz mono (Intel SST friendly : zéro fermeture/réouverture
/// ni changement de fréquence d'échantillonnage entre le wake word "Hey Patate" et l'enregistrement vocal).
/// Modes logiciels instantanés :
/// - WakeWord : applique un léger gain adaptatif (micro Dell calme) puis nourrit openWakeWord ONNX
/// - Recording : transmet directement les trames PCM16 16 kHz au callback d'enregistrement
/// - Muted : ignore les trames en logiciel (pendant TTS, vidéo ou face contre table) sans fermer WinMM.
/// </summary>
internal sealed class MuseWakeWordListener : IDisposable
{
    private const int ModeWakeWord = 0;
    private const int ModeRecording = 1;
    private const int ModeMuted = 2;
    private const float WakeInputGain = 2.4f;
    private const int DebugRingChunkCapacity = 32; // 32 * 80 ms = 2,56 s d'audio pré-déclenchement en RAM
    private const int MaxDebugWavFiles = 10;
    private static readonly TimeSpan Cooldown = TimeSpan.FromSeconds(3);

    private readonly OpenWakeWordEngine _engine;
    private readonly string? _debugWavDir;
    private readonly Queue<byte[]> _debugRing = new(DebugRingChunkCapacity + 1);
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
    private DateTime _lastNearMissLogUtc = DateTime.MinValue;
    private DateTime _lastDeadAlertUtc = DateTime.MinValue;
    private long _lastFrameTicks;
    private int _consecutiveZeroFrames;
    private Action<byte[]>? _recordingCallback;
    private volatile int _mode = ModeMuted;
    private int _retryLoopActive;
    private bool _disposed;

    public string ModelName => _engine.ModelName;
    public bool IsMicOpen => _waveIn is not null;
    public bool IsListening => _mode == ModeWakeWord && _waveIn is not null;
    public bool HasLiveSignal => HasRecentFrames(2.0) && Volatile.Read(ref _consecutiveZeroFrames) < 18;

    public event Action<float>? WakeDetected;
    public event Action<string>? MicDeadDetected;
    public event Action<string>? LogMessage;

    public MuseWakeWordListener(OpenWakeWordEngine engine, string? debugWavDirectory = null)
    {
        _engine = engine;
        _debugWavDir = string.IsNullOrWhiteSpace(debugWavDirectory) ? null : debugWavDirectory;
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

    /// <summary>Coupe l'écoute wake word en logiciel sans fermer le périphérique WinMM (zéro AlreadyAllocated).</summary>
    public void Pause()
    {
        if (_mode == ModeWakeWord)
        {
            _mode = ModeMuted;
        }
    }

    /// <summary>Ferme réellement le périphérique WinMM (uniquement avant AudioRecovery ou fermeture app).</summary>
    public void HardStop()
    {
        _mode = ModeMuted;
        _recordingCallback = null;
        Interlocked.Exchange(ref _consecutiveZeroFrames, 0);
        lock (_micLock)
        {
            StopMicLocked();
        }
    }

    /// <summary>Niveau 1 pur .NET (&lt; 0,4 s, sans admin) : dé-mute CoreAudio + ferme et rouvre WinMM proprement.</summary>
    public bool TryFastDotNetReopen(Action<string>? log = null)
    {
        if (_disposed) return false;
        int prevMode = _mode;
        Action<byte[]>? prevCb = _recordingCallback;
        HardStop();
        MuseAudioRecovery.EnsureMicUnmutedAndReady(log ?? LogMessage);
        Thread.Sleep(250);
        if (!EnsureMicOpen())
        {
            return false;
        }
        _recordingCallback = prevCb;
        _mode = prevMode == ModeMuted ? ModeWakeWord : prevMode;
        return true;
    }

    internal static bool HasNonZeroSample(byte[] buffer, int count)
    {
        int len = Math.Min(buffer.Length, count) & ~1;
        for (int i = 0; i < len; i += 2)
        {
            if (buffer[i] != 0 || buffer[i + 1] != 0)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Bascule instantanément le flux 16 kHz continu vers l'enregistrement de note vocale.</summary>
    public bool BeginRecording(Action<byte[]> onFrame)
    {
        if (_disposed) return false;
        _recordingCallback = onFrame;
        _mode = ModeRecording;
        if (_waveIn is not null) return true;
        return EnsureMicOpen();
    }

    /// <summary>Termine la capture vocale et repasse en mode silencieux (sans fermer WinMM).</summary>
    public void EndRecording()
    {
        _recordingCallback = null;
        if (_mode == ModeRecording)
        {
            _mode = ModeMuted;
        }
    }

    public bool HasRecentFrames(double maxAgeSeconds = 1.5)
    {
        long ticks = Interlocked.Read(ref _lastFrameTicks);
        return ticks > 0 && (DateTime.UtcNow - new DateTime(ticks, DateTimeKind.Utc)).TotalSeconds <= maxAgeSeconds;
    }

    public void Resume()
    {
        if (_disposed) return;
        _recordingCallback = null;
        _engine.Reset();
        _mode = ModeWakeWord;
        if (_waveIn is not null) return;
        if (!EnsureMicOpen())
        {
            ScheduleRetryLoop();
        }
    }

    private bool EnsureMicOpen()
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (_disposed) return false;
            if (TryOpenMicOnce(logOnError: attempt == 2))
            {
                return true;
            }
            if (attempt < 2)
            {
                Thread.Sleep(200);
            }
        }
        return false;
    }

    private void ScheduleRetryLoop()
    {
        if (_mode == ModeMuted || _disposed || Interlocked.CompareExchange(ref _retryLoopActive, 1, 0) != 0) return;
        _ = Task.Run(async () =>
        {
            try
            {
                for (int i = 0; i < 15 && !_cts.IsCancellationRequested && !_disposed; i++)
                {
                    await Task.Delay(2000, _cts.Token).ConfigureAwait(false);
                    if (_disposed || _waveIn is not null) return;
                    if (_mode == ModeMuted) continue;
                    if (TryOpenMicOnce(logOnError: i == 14))
                    {
                        LogMessage?.Invoke($"WakeWord mic recovered on retry #{i + 1} (listening={IsListening}).");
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
            if (_disposed) return false;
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
                    if (e.BytesRecorded <= 0) return;
                    Interlocked.Exchange(ref _lastFrameTicks, DateTime.UtcNow.Ticks);
                    int mode = _mode;
                    if (mode == ModeMuted) return;

                    if (HasNonZeroSample(e.Buffer, e.BytesRecorded))
                    {
                        Interlocked.Exchange(ref _consecutiveZeroFrames, 0);
                    }
                    else
                    {
                        int zeros = Interlocked.Increment(ref _consecutiveZeroFrames);
                        // 75 trames x 80 ms = 6 s de zéros numériques purs -> DSP Intel SST coincé !
                        if (mode == ModeWakeWord && zeros >= 75)
                        {
                            DateTime now = DateTime.UtcNow;
                            if ((now - _lastDeadAlertUtc).TotalSeconds >= 45.0)
                            {
                                _lastDeadAlertUtc = now;
                                Interlocked.Exchange(ref _consecutiveZeroFrames, 0);
                                MicDeadDetected?.Invoke($"6s de zéros numériques purs ({zeros} trames, Intel SST muet)");
                            }
                        }
                    }

                    byte[] copy = new byte[e.BytesRecorded];
                    Buffer.BlockCopy(e.Buffer, 0, copy, 0, e.BytesRecorded);
                    if (mode == ModeRecording)
                    {
                        _recordingCallback?.Invoke(copy);
                    }
                    else if (mode == ModeWakeWord)
                    {
                        _chunks.Writer.TryWrite(copy);
                    }
                };
                mic.RecordingStopped += (_, _) => _stoppedEvent.Set();
                _stoppedEvent.Reset();
                Interlocked.Exchange(ref _lastFrameTicks, DateTime.UtcNow.Ticks);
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
                if (_mode != ModeWakeWord) continue;
                ApplySoftGainInPlace(chunk, WakeInputGain);
                AppendDebugRing(chunk);
                var (detected, score) = _engine.FeedPcm16Bytes(chunk);
                if (!detected)
                {
                    if (score >= 0.25f && (DateTime.UtcNow - _lastNearMissLogUtc).TotalSeconds >= 2.0)
                    {
                        _lastNearMissLogUtc = DateTime.UtcNow;
                        LogMessage?.Invoke($"WakeWord near-miss score={score:F3}");
                    }
                    continue;
                }

                DateTime now = DateTime.UtcNow;
                if (now - _lastTriggerUtc < Cooldown) continue;
                _lastTriggerUtc = now;

                string? savedWav = TrySaveDebugWakeWav(score);
                if (savedWav is not null)
                {
                    LogMessage?.Invoke($"WakeWord debug wav saved: {Path.GetFileName(savedWav)}");
                }

                // Coupe immédiatement le wake word en logiciel avant de notifier l'UI
                _mode = ModeMuted;
                _engine.Reset();
                _debugRing.Clear();
                WakeDetected?.Invoke(score);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            LogMessage?.Invoke($"WakeWord worker error: {ex.GetType().Name}: {ex.Message}");
        }
    }

    internal void AppendDebugRing(byte[] chunk)
    {
        if (_debugWavDir is null) return;
        _debugRing.Enqueue(chunk);
        while (_debugRing.Count > DebugRingChunkCapacity)
        {
            _debugRing.Dequeue();
        }
    }

    internal string? TrySaveDebugWakeWav(float score)
    {
        if (_debugWavDir is null || _debugRing.Count == 0) return null;
        try
        {
            Directory.CreateDirectory(_debugWavDir);
            int totalBytes = 0;
            foreach (byte[] c in _debugRing) totalBytes += c.Length;
            byte[] pcm = new byte[totalBytes];
            int offset = 0;
            foreach (byte[] c in _debugRing)
            {
                Buffer.BlockCopy(c, 0, pcm, offset, c.Length);
                offset += c.Length;
            }
            byte[] wav = MuseVoiceNoteClient.BuildWavPcm16Mono(pcm, OpenWakeWordEngine.SampleRate);
            string scoreTag = ((int)Math.Round(score * 1000)).ToString("D3");
            string file = Path.Combine(_debugWavDir, $"wake_{DateTime.Now:yyyyMMdd_HHmmss}_{scoreTag}.wav");
            File.WriteAllBytes(file, wav);

            // Garde au maximum les 10 derniers déclencheurs
            string[] existing = Directory.GetFiles(_debugWavDir, "wake_*.wav")
                .OrderByDescending(f => f, StringComparer.Ordinal)
                .ToArray();
            for (int i = MaxDebugWavFiles; i < existing.Length; i++)
            {
                try { File.Delete(existing[i]); } catch { }
            }
            return file;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Amplification douce avec limiteur tanh pour compenser le gain faible du micro Dell.</summary>
    internal static void ApplySoftGainInPlace(byte[] pcm16, float gain)
    {
        if (gain <= 1.01f) return;
        int samples = pcm16.Length / 2;
        for (int i = 0; i < samples; i++)
        {
            short raw = (short)(pcm16[i * 2] | (pcm16[i * 2 + 1] << 8));
            float scaled = (raw / 32768f) * gain;
            if (scaled > 0.85f || scaled < -0.85f)
            {
                scaled = MathF.Tanh(scaled);
            }
            int clamped = Math.Clamp((int)MathF.Round(scaled * 32767f), -32768, 32767);
            pcm16[i * 2] = (byte)(clamped & 0xFF);
            pcm16[i * 2 + 1] = (byte)((clamped >> 8) & 0xFF);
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
        _mode = ModeMuted;
        _recordingCallback = null;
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
