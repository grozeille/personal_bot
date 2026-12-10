using System.Diagnostics;
using NAudio.Wave;

namespace MuseTablet.Muse;

/// <summary>
/// Réinitialisation matérielle Intel SST / Audiosrv au démarrage sur Dell Venue 8 Pro
/// via la tâche planifiée sans UAC `MuseTabletResetAudio` (no-op instantané sur tout autre PC).
/// </summary>
internal static class MuseAudioRecovery
{
    public const string ScheduledTaskName = "MuseTabletResetAudio";

    public static bool TryResetBeforeAudioInit(Action<string>? log = null)
    {
        try
        {
            string taskFile = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                "System32", "Tasks", ScheduledTaskName);
            if (!File.Exists(taskFile))
            {
                return false;
            }

            log?.Invoke($"AudioRecovery: running scheduled task '{ScheduledTaskName}'...");
            using var run = Process.Start(new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = $"/run /tn \"{ScheduledTaskName}\"",
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
            if (run is null) return false;
            run.WaitForExit(3000);
            if (run.ExitCode != 0)
            {
                log?.Invoke($"AudioRecovery: schtasks /run exit={run.ExitCode}");
                return false;
            }

            // Attendre la fin réelle du cycle Intel SST + Audiosrv (peut prendre 10..25 s en sortie de veille prolongée)
            // NE JAMAIS ouvrir waveIn/waveOut pendant que Disable-PnpDevice/Restart-Service tourne encore !
            var sw = Stopwatch.StartNew();
            Thread.Sleep(2000);
            while (sw.ElapsedMilliseconds < 35000)
            {
                using var q = Process.Start(new ProcessStartInfo
                {
                    FileName = "schtasks.exe",
                    Arguments = $"/query /tn \"{ScheduledTaskName}\" /fo CSV /nh",
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                });
                string output = q?.StandardOutput.ReadToEnd() ?? "";
                q?.WaitForExit(3000);
                if (!output.Contains("Running", StringComparison.OrdinalIgnoreCase)
                    && !output.Contains("En cours", StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }
                Thread.Sleep(500);
            }

            // Attendre que audiodg ait réénuméré au moins 1 périphérique d'entrée WinMM (max 8 s)
            var enumSw = Stopwatch.StartNew();
            while (enumSw.ElapsedMilliseconds < 8000 && WaveInEvent.DeviceCount <= 0)
            {
                Thread.Sleep(400);
            }
            Thread.Sleep(800);
            log?.Invoke($"AudioRecovery: completed in {sw.ElapsedMilliseconds} ms (waveInDevs={WaveInEvent.DeviceCount}).");
            return true;
        }
        catch (Exception ex)
        {
            log?.Invoke($"AudioRecovery skipped: {ex.Message}");
            return false;
        }
    }
}

/// <summary>Haut-parleur streaming PCM16LE mono 24 kHz (format natif de Muse /voice/realtime).</summary>
internal sealed class MuseSpeaker : IMuseAudioSink, IDisposable
{
    private readonly object _lock = new();
    private WaveOutEvent? _output;
    private BufferedWaveProvider _buffer;
    private bool _disposed;

    public int BufferedBytes
    {
        get { lock (_lock) return _buffer.BufferedBytes; }
    }

    public MuseSpeaker()
    {
        _buffer = CreateBuffer();
    }

    private static BufferedWaveProvider CreateBuffer() => new(new WaveFormat(MuseVoiceCall.SampleRate, 16, 1))
    {
        BufferDuration = TimeSpan.FromSeconds(90),
        DiscardOnBufferOverflow = true,
    };

    private void EnsureOutputLocked()
    {
        if (_output is not null || _disposed) return;
        var waveOut = new WaveOutEvent { DesiredLatency = 160, NumberOfBuffers = 3 };
        waveOut.Init(_buffer);
        _output = waveOut;
    }

    public void Start()
    {
        lock (_lock)
        {
            if (_disposed) return;
            try
            {
                EnsureOutputLocked();
                if (_output is not null && _output.PlaybackState != PlaybackState.Playing)
                {
                    _output.Play();
                }
            }
            catch
            {
                DisposeOutputLocked();
            }
        }
    }

    public void Reinitialize()
    {
        lock (_lock)
        {
            if (_disposed) return;
            DisposeOutputLocked();
            _buffer = CreateBuffer();
            try
            {
                EnsureOutputLocked();
                _output?.Play();
            }
            catch
            {
                DisposeOutputLocked();
            }
        }
    }

    public void Stop()
    {
        lock (_lock)
        {
            if (_output is not null && _output.PlaybackState != PlaybackState.Stopped)
            {
                try { _output.Stop(); } catch { }
            }
        }
    }

    public void WritePcm24k(byte[] pcm24k)
    {
        if (pcm24k.Length == 0) return;
        lock (_lock)
        {
            if (_disposed) return;
            if (_output is null || _output.PlaybackState != PlaybackState.Playing)
            {
                try
                {
                    EnsureOutputLocked();
                    _output?.Play();
                }
                catch
                {
                    DisposeOutputLocked();
                    return;
                }
            }
            _buffer.AddSamples(pcm24k, 0, pcm24k.Length);
        }
    }

    public void Flush()
    {
        lock (_lock) _buffer.ClearBuffer();
    }

    private void DisposeOutputLocked()
    {
        if (_output is null) return;
        try { _output.Stop(); } catch { }
        try { _output.Dispose(); } catch { }
        _output = null;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            DisposeOutputLocked();
        }
    }
}

/// <summary>Capture micro native PCM16LE mono 24 kHz en trames de 40 ms (960 échantillons).</summary>
internal sealed class MuseMic24k : IDisposable
{
    private static readonly int[] RetryDelaysMs = { 80, 150, 250, 350, 500 };

    private readonly ManualResetEventSlim _stoppedEvent = new(true);
    private WaveInEvent? _waveIn;
    private bool _disposed;

    public event Action<byte[]>? FrameCaptured;

    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_waveIn is not null) return;

        Exception? lastErr = null;
        for (int attempt = 0; attempt <= RetryDelaysMs.Length; attempt++)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            WaveInEvent? mic = null;
            try
            {
                mic = new WaveInEvent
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
                mic.RecordingStopped += (_, _) => _stoppedEvent.Set();
                _stoppedEvent.Reset();
                _waveIn = mic;
                mic.StartRecording();
                return;
            }
            catch (NAudio.MmException ex) when (ex.Result == NAudio.MmResult.AlreadyAllocated && attempt < RetryDelaysMs.Length)
            {
                lastErr = ex;
                _waveIn = null;
                _stoppedEvent.Set();
                try { mic?.Dispose(); } catch { }
                Thread.Sleep(RetryDelaysMs[attempt]);
            }
            catch
            {
                _waveIn = null;
                _stoppedEvent.Set();
                try { mic?.Dispose(); } catch { }
                throw;
            }
        }

        if (lastErr is not null) throw lastErr;
    }

    public void Stop()
    {
        WaveInEvent? mic = _waveIn;
        _waveIn = null;
        if (mic is null) return;
        try { mic.StopRecording(); } catch { }
        // Garantit que waveInClose est terminé avant que le wake word 16 kHz ne rouvre le micro Intel SST
        try { _stoppedEvent.Wait(400); } catch { }
        try { mic.Dispose(); } catch { }
        _stoppedEvent.Set();
        Thread.Sleep(30);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
        _stoppedEvent.Dispose();
    }
}
