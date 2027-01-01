using System.Globalization;
using System.Threading.Channels;
using NAudio.Wave;

namespace MuseTablet.Muse;

internal sealed record WakeMissDumpResult(
    string? WavPath,
    double DurationSeconds,
    float MaxScore,
    int PeakAbs,
    double PeakRms,
    string TopPeaksSummary);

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
    internal const float MaxAdaptiveWakeGain = 2.4f;
    internal const float HighConfidenceInstantThreshold = 0.85f;
    private const int AdaptiveTargetPeak = 6000;
    private const int AdaptiveMinSpeechPeak = 150;
    private const int DebugRingChunkCapacity = 32; // 32 * 80 ms = 2,56 s d'audio pré-déclenchement en RAM
    private const int MaxDebugWavFiles = 10;
    internal const int HistoryRingSeconds = 60;
    internal const int HistoryRingBytes = OpenWakeWordEngine.SampleRate * 2 * HistoryRingSeconds;
    internal const int HistoryScoreCapacity = 750;
    private const int MaxMissWavFiles = 5;
    private static readonly TimeSpan Cooldown = TimeSpan.FromSeconds(3);

    private readonly record struct WakeScoreSample(long UtcTicks, float Score, int MaxAbs, double Rms);

    private readonly OpenWakeWordEngine _engine;
    private readonly string? _debugWavDir;
    private readonly Queue<byte[]> _debugRing = new(DebugRingChunkCapacity + 1);
    private readonly Queue<byte[]> _rawWakeRing = new(DebugRingChunkCapacity + 1);
    private readonly object _historyLock = new();
    private readonly byte[]? _historyPcm;
    private int _historyWritePos;
    private int _historyFilledBytes;
    private readonly WakeScoreSample[]? _scoreRing;
    private int _scoreWriteIdx;
    private int _scoreCount;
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
    private int _healthFrames;
    private int _healthMaxAbs;
    private double _healthSumSq;
    private long _healthSamples;
    private double _healthInferMsSum;
    private int _healthInferCount;
    private bool _healthLoggedSinceOpen;
    private double _ambientFloorRms;
    private bool _ambientFloorInitialized;
    private readonly object _probeLock = new();
    private bool _probeActive;
    private int _probeHits;
    private int _spikeHits;
    private long _lastSpikeUtcTicks;
    private double _probeThreshold;
    private double _probePeakRms;
    private TaskCompletionSource<bool>? _probeTcs;
    private Action<byte[]>? _recordingCallback;
    private volatile int _mode = ModeMuted;
    private int _retryLoopActive;
    private bool _disposed;

    public string ModelName => _engine.ModelName;
    public float InstantTriggerThreshold { get; set; } = HighConfidenceInstantThreshold;
    public bool IsMicOpen => _waveIn is not null;
    public bool IsListening => _mode == ModeWakeWord && _waveIn is not null;
    public bool HasLiveSignal => HasRecentFrames(2.0) && Volatile.Read(ref _consecutiveZeroFrames) < 18;

    public event Action<float, byte[]>? WakeDetected;
    public event Action<double, double>? AmbientSpikeDetected; // (rms, threshold) sur pic sonore net (~240 ms)
    public event Action<string>? MicDeadDetected;
    public event Action<string>? LogMessage;

    public MuseWakeWordListener(OpenWakeWordEngine engine, string? debugWavDirectory = null)
    {
        _engine = engine;
        _debugWavDir = string.IsNullOrWhiteSpace(debugWavDirectory) ? null : debugWavDirectory;
        if (_debugWavDir is not null)
        {
            _historyPcm = new byte[HistoryRingBytes];
            _scoreRing = new WakeScoreSample[HistoryScoreCapacity];
        }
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

    internal const short LiveSignalMinAbsAmplitude = 4;

    /// <summary>
    /// Retourne true si au moins un échantillon dépasse le bruit numérique 1-2 bits (±1..±2)
    /// émis par le codec Realtek/Intel SST lorsqu'il est figé en mode muet.
    /// </summary>
    internal static bool HasLiveAnalogSample(byte[] buffer, int count, short minAbsAmplitude = LiveSignalMinAbsAmplitude)
    {
        int len = Math.Min(buffer.Length, count) & ~1;
        for (int i = 0; i < len; i += 2)
        {
            short s = (short)(buffer[i] | (buffer[i + 1] << 8));
            int abs = s == short.MinValue ? 32768 : Math.Abs((int)s);
            if (abs >= minAbsAmplitude)
            {
                return true;
            }
        }
        return false;
    }

    internal static bool HasNonZeroSample(byte[] buffer, int count) => HasLiveAnalogSample(buffer, count);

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
                int micDev = MuseAudioSelection.ResolveMicDeviceNumber(LogMessage);
                var mic = new WaveInEvent
                {
                    DeviceNumber = micDev,
                    WaveFormat = new WaveFormat(OpenWakeWordEngine.SampleRate, 16, 1),
                    BufferMilliseconds = 80, // exactement 1280 échantillons par callback
                };
                mic.DataAvailable += (_, e) =>
                {
                    if (e.BytesRecorded <= 0) return;
                    Interlocked.Exchange(ref _lastFrameTicks, DateTime.UtcNow.Ticks);
                    int mode = _mode;
                    if (mode == ModeMuted) return;

                    if (HasLiveAnalogSample(e.Buffer, e.BytesRecorded))
                    {
                        Interlocked.Exchange(ref _consecutiveZeroFrames, 0);
                    }
                    else
                    {
                        int zeros = Interlocked.Increment(ref _consecutiveZeroFrames);
                        // 75 trames x 80 ms = 6 s de signal nul ou bruit 1-bit (±1..±3) -> codec Intel SST/Realtek figé !
                        if (mode == ModeWakeWord && zeros >= 75)
                        {
                            DateTime now = DateTime.UtcNow;
                            if ((now - _lastDeadAlertUtc).TotalSeconds >= 45.0)
                            {
                                _lastDeadAlertUtc = now;
                                Interlocked.Exchange(ref _consecutiveZeroFrames, 0);
                                MicDeadDetected?.Invoke($"6s de signal micro plat (|s|<{LiveSignalMinAbsAmplitude} sur {zeros} trames, Intel SST figé)");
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
                _healthFrames = 0;
                _healthMaxAbs = 0;
                _healthSumSq = 0;
                _healthSamples = 0;
                _healthInferMsSum = 0;
                _healthInferCount = 0;
                _healthLoggedSinceOpen = false;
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
                if (!_healthLoggedSinceOpen)
                {
                    AccumulateRawHealth(chunk);
                }
                UpdateAmbientPresence(chunk);
                var (rawRms, rawMaxAbs) = ComputePcm16Stats(chunk);
                AppendHistoryPcm(chunk);
                AppendRawWakeRing(chunk);
                ApplyAdaptiveWakeGainInPlace(chunk);
                AppendDebugRing(chunk);
                long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                var (detected, score) = _engine.FeedPcm16Bytes(chunk);
                RecordHistoryScore(DateTime.UtcNow.Ticks, score, rawMaxAbs, rawRms);
                if (!_healthLoggedSinceOpen)
                {
                    _healthInferMsSum += (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                    _healthInferCount++;
                    if (_healthFrames >= 60) // ~4,8 s après ouverture du micro
                    {
                        _healthLoggedSinceOpen = true;
                        double rms = _healthSamples > 0 ? Math.Sqrt(_healthSumSq / _healthSamples) : 0.0;
                        double avgMs = _healthInferCount > 0 ? _healthInferMsSum / _healthInferCount : 0.0;
                        LogMessage?.Invoke($"WakeWord health (5s): frames={_healthFrames} maxAbs={_healthMaxAbs} rms={rms:F2} avgInferMs={avgMs:F1}");
                    }
                }
                // Déclenche dès 1 frame si score >= InstantTriggerThreshold (0,85 seul / 0,60 avec validation STT),
                // tout en gardant patience=2 pour les scores moyens sous ce seuil.
                bool triggered = detected || score >= InstantTriggerThreshold;
                if (!triggered)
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

                // Snapshot du pré-buffer brut (~2,56 s contenant « Hey Patate ») avant nettoyage
                byte[] wakePcmSnapshot = SnapshotRawWakeRing();

                // Coupe immédiatement le wake word en logiciel avant de notifier l'UI
                _mode = ModeMuted;
                _engine.Reset();
                _debugRing.Clear();
                _rawWakeRing.Clear();
                lock (_historyLock)
                {
                    ClearHistoryLocked();
                }
                WakeDetected?.Invoke(score, wakePcmSnapshot);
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

    private void AccumulateRawHealth(byte[] pcm16)
    {
        _healthFrames++;
        int samples = pcm16.Length / 2;
        for (int i = 0; i < samples; i++)
        {
            short s = (short)(pcm16[i * 2] | (pcm16[i * 2 + 1] << 8));
            int abs = s == short.MinValue ? 32768 : Math.Abs((int)s);
            if (abs > _healthMaxAbs) _healthMaxAbs = abs;
            _healthSumSq += (double)s * s;
        }
        _healthSamples += samples;
    }

    internal static (double Rms, int MaxAbs) ComputePcm16Stats(byte[] pcm16)
    {
        int samples = pcm16.Length / 2;
        if (samples <= 0) return (0.0, 0);
        double sumSq = 0.0;
        int maxAbs = 0;
        for (int i = 0; i < samples; i++)
        {
            short s = (short)(pcm16[i * 2] | (pcm16[i * 2 + 1] << 8));
            int abs = s == short.MinValue ? 32768 : Math.Abs((int)s);
            if (abs > maxAbs) maxAbs = abs;
            sumSq += (double)s * s;
        }
        return (Math.Sqrt(sumSq / samples), maxAbs);
    }

    internal static double ComputePresenceThreshold(double noiseFloorRms)
    {
        double floor = Math.Clamp(noiseFloorRms, 12.0, 250.0);
        return Math.Max(65.0, Math.Max(floor * 2.1, floor + 32.0));
    }

    internal static double ComputeAmbientSpikeThreshold(double noiseFloorRms)
    {
        double floor = Math.Clamp(noiseFloorRms, 12.0, 250.0);
        return Math.Max(650.0, Math.Max(floor * 4.5, floor + 400.0));
    }

    private void UpdateAmbientPresence(byte[] rawChunk)
    {
        var (rms, _) = ComputePcm16Stats(rawChunk);
        if (rms < 4.0) return; // ignore trame muette/figée

        double floor;
        if (!_ambientFloorInitialized)
        {
            _ambientFloorInitialized = true;
            _ambientFloorRms = Math.Clamp(rms, 12.0, 120.0);
            floor = _ambientFloorRms;
        }
        else
        {
            floor = _ambientFloorRms;
            // Adaptation lente du plancher ambiant (descente un peu plus rapide que la montée)
            if (rms < floor)
            {
                _ambientFloorRms = Math.Clamp(floor * 0.96 + rms * 0.04, 12.0, 250.0);
            }
            else if (rms < floor * 1.6)
            {
                _ambientFloorRms = Math.Clamp(floor * 0.992 + rms * 0.008, 12.0, 250.0);
            }
            floor = _ambientFloorRms;
        }

        TaskCompletionSource<bool>? toComplete = null;
        double spikeToFireRms = 0.0;
        double spikeToFireThr = 0.0;
        lock (_probeLock)
        {
            double spikeThr = ComputeAmbientSpikeThreshold(floor);
            if (rms >= spikeThr)
            {
                _spikeHits++;
                if (_spikeHits >= 5) // ~400 ms de son fort au-dessus du bruit ambiant
                {
                    _spikeHits = 0;
                    long nowTicks = DateTime.UtcNow.Ticks;
                    long prevTicks = Interlocked.Read(ref _lastSpikeUtcTicks);
                    if (nowTicks - prevTicks >= TimeSpan.TicksPerSecond * 15)
                    {
                        Interlocked.Exchange(ref _lastSpikeUtcTicks, nowTicks);
                        spikeToFireRms = rms;
                        spikeToFireThr = spikeThr;
                    }
                }
            }
            else if (_spikeHits > 0)
            {
                _spikeHits--;
            }

            if (_probeActive)
            {
                if (rms > _probePeakRms) _probePeakRms = rms;
                double threshold = _probeThreshold > 0 ? _probeThreshold : ComputePresenceThreshold(floor);
                if (rms >= threshold)
                {
                    _probeHits++;
                    if (_probeHits >= 3) // ~240 ms de son au-dessus du bruit ambiant
                    {
                        _probeActive = false;
                        toComplete = _probeTcs;
                        _probeTcs = null;
                    }
                }
            }
        }
        if (spikeToFireRms > 0.0)
        {
            AmbientSpikeDetected?.Invoke(spikeToFireRms, spikeToFireThr);
        }
        toComplete?.TrySetResult(true);
    }

    /// <summary>
    /// Observe discrètement le micro continu pendant <paramref name="duration"/> (sans couper le wake word)
    /// pour savoir si quelqu'un est présent dans la pièce avant de déclencher une routine proactive.
    /// Retourne dès que ~240 ms de bruit au-dessus du plancher ambiant sont captés, ou false après timeout.
    /// </summary>
    public async Task<(bool Detected, double PeakRms, double ThresholdRms, double FloorRms)> ObserveAmbientPresenceAsync(
        TimeSpan duration,
        CancellationToken ct = default)
    {
        if (_disposed || !IsListening || !HasLiveSignal)
        {
            return (false, 0.0, 0.0, _ambientFloorRms);
        }

        double floor = _ambientFloorInitialized ? _ambientFloorRms : 35.0;
        double threshold = ComputePresenceThreshold(floor);
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        lock (_probeLock)
        {
            _probeActive = true;
            _probeHits = 0;
            _probePeakRms = 0.0;
            _probeThreshold = threshold;
            _probeTcs = tcs;
        }

        try
        {
            Task delayTask = Task.Delay(duration, ct);
            Task finished = await Task.WhenAny(tcs.Task, delayTask).ConfigureAwait(false);
            bool detected = finished == tcs.Task && tcs.Task.IsCompletedSuccessfully && tcs.Task.Result;
            double peak;
            lock (_probeLock)
            {
                peak = _probePeakRms;
            }
            return (detected, peak, threshold, floor);
        }
        catch (OperationCanceledException)
        {
            return (false, 0.0, threshold, floor);
        }
        finally
        {
            lock (_probeLock)
            {
                if (ReferenceEquals(_probeTcs, tcs))
                {
                    _probeActive = false;
                    _probeTcs = null;
                }
            }
        }
    }

    private void AppendRawWakeRing(byte[] rawChunk)
    {
        byte[] copy = new byte[rawChunk.Length];
        Buffer.BlockCopy(rawChunk, 0, copy, 0, rawChunk.Length);
        _rawWakeRing.Enqueue(copy);
        while (_rawWakeRing.Count > DebugRingChunkCapacity)
        {
            _rawWakeRing.Dequeue();
        }
    }

    private byte[] SnapshotRawWakeRing()
    {
        if (_rawWakeRing.Count == 0) return Array.Empty<byte>();
        int totalBytes = 0;
        foreach (byte[] c in _rawWakeRing) totalBytes += c.Length;
        byte[] pcm = new byte[totalBytes];
        int offset = 0;
        foreach (byte[] c in _rawWakeRing)
        {
            Buffer.BlockCopy(c, 0, pcm, offset, c.Length);
            offset += c.Length;
        }
        return pcm;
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

    internal void AppendHistoryPcm(byte[] rawChunk)
    {
        if (_historyPcm is null || rawChunk is not { Length: > 0 }) return;
        lock (_historyLock)
        {
            int cap = _historyPcm.Length;
            int srcOffset = 0;
            int remaining = rawChunk.Length;
            if (remaining >= cap)
            {
                srcOffset = remaining - cap;
                remaining = cap;
                _historyWritePos = 0;
                _historyFilledBytes = 0;
            }
            int first = Math.Min(remaining, cap - _historyWritePos);
            Buffer.BlockCopy(rawChunk, srcOffset, _historyPcm, _historyWritePos, first);
            int second = remaining - first;
            if (second > 0)
            {
                Buffer.BlockCopy(rawChunk, srcOffset + first, _historyPcm, 0, second);
            }
            _historyWritePos = (_historyWritePos + remaining) % cap;
            _historyFilledBytes = Math.Min(cap, _historyFilledBytes + remaining);
        }
    }

    internal void RecordHistoryScore(long utcTicks, float score, int maxAbs, double rms)
    {
        if (_scoreRing is null) return;
        lock (_historyLock)
        {
            _scoreRing[_scoreWriteIdx] = new WakeScoreSample(utcTicks, score, maxAbs, rms);
            _scoreWriteIdx = (_scoreWriteIdx + 1) % _scoreRing.Length;
            _scoreCount = Math.Min(_scoreRing.Length, _scoreCount + 1);
        }
    }

    private void ClearHistoryLocked()
    {
        _historyWritePos = 0;
        _historyFilledBytes = 0;
        _scoreWriteIdx = 0;
        _scoreCount = 0;
    }

    public WakeMissDumpResult? TrySaveManualTapMissWav(string? reason = null)
    {
        if (_debugWavDir is null || _historyPcm is null || _scoreRing is null) return null;

        byte[] pcm;
        WakeScoreSample[] samples;
        long nowTicks;
        lock (_historyLock)
        {
            if (_historyFilledBytes < OpenWakeWordEngine.SampleRate * 2) return null;

            pcm = new byte[_historyFilledBytes];
            if (_historyFilledBytes < _historyPcm.Length)
            {
                Buffer.BlockCopy(_historyPcm, 0, pcm, 0, _historyFilledBytes);
            }
            else
            {
                int tail = _historyPcm.Length - _historyWritePos;
                Buffer.BlockCopy(_historyPcm, _historyWritePos, pcm, 0, tail);
                if (_historyWritePos > 0)
                {
                    Buffer.BlockCopy(_historyPcm, 0, pcm, tail, _historyWritePos);
                }
            }

            samples = new WakeScoreSample[_scoreCount];
            int startIdx = _scoreCount < _scoreRing.Length ? 0 : _scoreWriteIdx;
            for (int i = 0; i < _scoreCount; i++)
            {
                samples[i] = _scoreRing[(startIdx + i) % _scoreRing.Length];
            }
            nowTicks = samples.Length > 0 ? samples[^1].UtcTicks : DateTime.UtcNow.Ticks;
            ClearHistoryLocked();
        }

        try
        {
            float maxScore = 0f;
            int peakAbs = 0;
            double peakRms = 0.0;
            if (samples.Length > 0)
            {
                foreach (WakeScoreSample s in samples)
                {
                    if (s.Score > maxScore) maxScore = s.Score;
                    if (s.MaxAbs > peakAbs) peakAbs = s.MaxAbs;
                    if (s.Rms > peakRms) peakRms = s.Rms;
                }
            }
            else
            {
                (peakRms, peakAbs) = ComputePcm16Stats(pcm);
            }

            // Regroupe les pics >= 0.08 séparés d'au moins 1.2 s pour résumer les tentatives sur la minute
            var clusters = new List<WakeScoreSample>();
            const float peakFloor = 0.08f;
            long clusterGapTicks = TimeSpan.FromSeconds(1.2).Ticks;
            foreach (WakeScoreSample s in samples)
            {
                if (s.Score < peakFloor) continue;
                if (clusters.Count == 0 || s.UtcTicks - clusters[^1].UtcTicks >= clusterGapTicks)
                {
                    clusters.Add(s);
                }
                else if (s.Score > clusters[^1].Score)
                {
                    clusters[^1] = s;
                }
            }

            string peaksSummary;
            if (clusters.Count == 0)
            {
                peaksSummary = "aucun pic >=0.08";
            }
            else
            {
                var top5 = clusters
                    .OrderByDescending(c => c.Score)
                    .Take(5)
                    .OrderBy(c => c.UtcTicks)
                    .Select(c =>
                    {
                        double ageSec = Math.Max(0.0, (nowTicks - c.UtcTicks) / (double)TimeSpan.TicksPerSecond);
                        return string.Format(CultureInfo.InvariantCulture, "t-{0:F1}s={1:F2}", ageSec, c.Score);
                    });
                peaksSummary = string.Join(", ", top5);
            }

            Directory.CreateDirectory(_debugWavDir);
            byte[] wav = MuseVoiceNoteClient.BuildWavPcm16Mono(pcm, OpenWakeWordEngine.SampleRate);
            string scoreTag = ((int)Math.Round(maxScore * 1000)).ToString("D3");
            string file = Path.Combine(_debugWavDir, $"miss_{DateTime.Now:yyyyMMdd_HHmmss_fff}_{scoreTag}.wav");
            File.WriteAllBytes(file, wav);

            // Garde au maximum les 5 derniers ratés sans toucher aux wake_*.wav
            string[] existing = Directory.GetFiles(_debugWavDir, "miss_*.wav")
                .OrderByDescending(f => f, StringComparer.Ordinal)
                .ToArray();
            for (int i = MaxMissWavFiles; i < existing.Length; i++)
            {
                try { File.Delete(existing[i]); } catch { }
            }

            double durationSec = pcm.Length / (OpenWakeWordEngine.SampleRate * 2.0);
            return new WakeMissDumpResult(file, durationSec, maxScore, peakAbs, peakRms, peaksSummary);
        }
        catch
        {
            return null;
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

    /// <summary>
    /// Gain adaptatif doux sans saturation pour openWakeWord :
    /// - Voix proche/normale (peak >= 6000) -> 1.0x (zéro saturation tanh qui dégradait le score)
    /// - Voix douce/lointaine (150..6000) -> boost linéaire doux jusqu'à x2,4 vers peak ~6000
    /// - Silence / bruit de fond pur (peak &lt; 150) -> 1.0x (n'amplifie pas le bruit ambiant).
    /// </summary>
    internal static float ApplyAdaptiveWakeGainInPlace(byte[] pcm16)
    {
        int samples = pcm16.Length / 2;
        if (samples == 0) return 1.0f;
        int maxAbs = 0;
        for (int i = 0; i < samples; i++)
        {
            short raw = (short)(pcm16[i * 2] | (pcm16[i * 2 + 1] << 8));
            int abs = raw == short.MinValue ? 32768 : Math.Abs((int)raw);
            if (abs > maxAbs) maxAbs = abs;
        }
        if (maxAbs < AdaptiveMinSpeechPeak || maxAbs >= AdaptiveTargetPeak)
        {
            return 1.0f;
        }
        float gain = Math.Clamp((float)AdaptiveTargetPeak / maxAbs, 1.0f, MaxAdaptiveWakeGain);
        if (gain <= 1.02f) return 1.0f;
        for (int i = 0; i < samples; i++)
        {
            short raw = (short)(pcm16[i * 2] | (pcm16[i * 2 + 1] << 8));
            int clamped = Math.Clamp((int)MathF.Round(raw * gain), -32768, 32767);
            pcm16[i * 2] = (byte)(clamped & 0xFF);
            pcm16[i * 2 + 1] = (byte)((clamped >> 8) & 0xFF);
        }
        return gain;
    }

    /// <summary>Amplification douce avec limiteur tanh (conservée pour compatibilité tests).</summary>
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
