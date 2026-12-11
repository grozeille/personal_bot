using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace MuseTablet.Muse;

/// <summary>
/// Réinitialisation audio 100 % pure .NET pour la Dell Venue 8 Pro (Intel SST / Realtek I2S) :
/// - Niveau 1 (sans droits admin, &lt; 0,4 s) : CoreAudio unmute + vérification volume + réouverture WinMM.
/// - Niveau 2 (si le DSP noyau Intel SST reste figé à 0) : tâche sans UAC `MuseTabletResetAudio`
///   exécutant `MuseTablet.exe --reset-audio` (P/Invoke cfgmgr32.dll + Audiosrv, ~3 s, zéro PowerShell/.ps1).
/// </summary>
internal static class MuseAudioRecovery
{
    public const string ScheduledTaskName = "MuseTabletResetAudio";
    private static int _inProgress;

    public static bool IsRecoveryInProgress => Volatile.Read(ref _inProgress) != 0;

    /// <summary>
    /// Sélectionne le micro intégré de la tablette (Intel SST / non-Bluetooth Hands-Free)
    /// pour éviter qu'un haut-parleur Bluetooth (ex. Bose SoundLink) ne bascule en mode
    /// casque HFP basse qualité dès qu'on ouvre le micro.
    /// </summary>
    public static int SelectPreferredMicDeviceNumber(Action<string>? log = null, IReadOnlyList<string>? names = null)
    {
        try
        {
            names ??= EnumerateMicNames();
            int count = names.Count;
            if (count <= 1) return 0;

            int fallbackNonBt = -1;
            for (int i = 0; i < count; i++)
            {
                string name = names[i] ?? "";
                if (name.Contains("Intel SST", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("Realtek", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("Array", StringComparison.OrdinalIgnoreCase))
                {
                    log?.Invoke($"AudioDevice: selected built-in mic [{i}] '{name}'");
                    return i;
                }
                if (fallbackNonBt < 0 && !IsBluetoothHandsFreeName(name) && !name.Contains("Bose", StringComparison.OrdinalIgnoreCase))
                {
                    fallbackNonBt = i;
                }
            }
            if (fallbackNonBt >= 0)
            {
                log?.Invoke($"AudioDevice: selected non-HFP mic [{fallbackNonBt}] '{names[fallbackNonBt]}'");
                return fallbackNonBt;
            }
        }
        catch
        {
        }
        return 0;
    }

    /// <summary>
    /// Sélectionne la sortie haute qualité (Bluetooth Stereo A2DP en priorité, jamais Hands-Free/Headset).
    /// </summary>
    public static int SelectPreferredSpeakerDeviceNumber(Action<string>? log = null, IReadOnlyList<string>? names = null)
    {
        try
        {
            names ??= EnumerateSpeakerNames();
            int count = names.Count;
            if (count <= 0) return -1;

            int fallbackGood = -1;
            for (int i = 0; i < count; i++)
            {
                string name = names[i] ?? "";
                if (IsBluetoothHandsFreeName(name)) continue;
                if (name.Contains("Stereo", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("Bose", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("JBL", StringComparison.OrdinalIgnoreCase))
                {
                    log?.Invoke($"AudioDevice: selected stereo speaker [{i}] '{name}'");
                    return i;
                }
                if (fallbackGood < 0)
                {
                    fallbackGood = i;
                }
            }
            if (fallbackGood >= 0)
            {
                return fallbackGood;
            }
        }
        catch
        {
        }
        return -1;
    }

    internal static bool IsBluetoothHandsFreeName(string name) =>
        name.Contains("Hands-Free", StringComparison.OrdinalIgnoreCase)
        || name.Contains("Headset", StringComparison.OrdinalIgnoreCase)
        || name.Contains("AG Audio", StringComparison.OrdinalIgnoreCase)
        || name.Contains("HFP", StringComparison.OrdinalIgnoreCase);

    internal static List<string> EnumerateSpeakerNames(Action<string>? log = null)
    {
        var names = new List<string>();
        try
        {
            int count = WaveOut.DeviceCount;
            for (int i = 0; i < count; i++)
            {
                try { names.Add(WaveOut.GetCapabilities(i).ProductName ?? $"Speaker {i}"); }
                catch { names.Add($"Speaker {i}"); }
            }
        }
        catch (Exception ex)
        {
            log?.Invoke($"AudioDevice: speaker enum failed: {ex.Message}");
        }
        return names;
    }

    internal static List<string> EnumerateMicNames(Action<string>? log = null)
    {
        var names = new List<string>();
        try
        {
            int count = WaveInEvent.DeviceCount;
            for (int i = 0; i < count; i++)
            {
                try { names.Add(WaveInEvent.GetCapabilities(i).ProductName ?? $"Mic {i}"); }
                catch { names.Add($"Mic {i}"); }
            }
        }
        catch (Exception ex)
        {
            log?.Invoke($"AudioDevice: mic enum failed: {ex.Message}");
        }
        return names;
    }

    /// <summary>Niveau 1 pur .NET (sans admin) : vérifie que le micro par défaut n'est pas muté ni à volume nul.</summary>
    public static void EnsureMicUnmutedAndReady(Action<string>? log = null)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using MMDevice mic = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications);
            AudioEndpointVolume vol = mic.AudioEndpointVolume;
            if (vol.Mute)
            {
                vol.Mute = false;
                log?.Invoke($"AudioRecovery(CoreAudio): unmuted default mic '{mic.FriendlyName}'.");
            }
            if (vol.MasterVolumeLevelScalar < 0.25f)
            {
                vol.MasterVolumeLevelScalar = 0.85f;
                log?.Invoke($"AudioRecovery(CoreAudio): boosted default mic volume to 85% ('{mic.FriendlyName}').");
            }
        }
        catch (Exception ex)
        {
            log?.Invoke($"AudioRecovery(CoreAudio) skipped: {ex.Message}");
        }
    }

    public static bool TryResetBeforeAudioInit(Action<string>? log = null)
    {
        if (Interlocked.CompareExchange(ref _inProgress, 1, 0) != 0)
        {
            log?.Invoke("AudioRecovery: already running, waiting...");
            var waitSw = Stopwatch.StartNew();
            while (IsRecoveryInProgress && waitSw.ElapsedMilliseconds < 30000)
            {
                Thread.Sleep(250);
            }
            return true;
        }

        try
        {
            // NE PAS ouvrir CoreAudio/MMDeviceEnumerator avant le reset matériel Intel SST
            // (un handle COM encore ouvert dans Audiosrv peut provoquer CR_REMOVE_VETOED sur CM_Disable_DevNode).
            string taskFile = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                "System32", "Tasks", ScheduledTaskName);
            if (!File.Exists(taskFile))
            {
                EnsureMicUnmutedAndReady(log);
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

            // Attendre la fin réelle du cycle Intel SST + Audiosrv
            var sw = Stopwatch.StartNew();
            Thread.Sleep(1200);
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
                Thread.Sleep(350);
            }

            var enumSw = Stopwatch.StartNew();
            while (enumSw.ElapsedMilliseconds < 8000 && WaveInEvent.DeviceCount <= 0)
            {
                Thread.Sleep(300);
            }
            Thread.Sleep(1200);
            EnsureMicUnmutedAndReady(log);
            log?.Invoke($"AudioRecovery: completed in {sw.ElapsedMilliseconds} ms (waveInDevs={WaveInEvent.DeviceCount}).");
            return true;
        }
        catch (Exception ex)
        {
            log?.Invoke($"AudioRecovery skipped: {ex.Message}");
            return false;
        }
        finally
        {
            Interlocked.Exchange(ref _inProgress, 0);
        }
    }

    /// <summary>
    /// Exécuté par `MuseTablet.exe --reset-audio` (via tâche planifiée élevée sans UAC, zéro .ps1) :
    /// 1. Désactive la mise en veille D3 (30 s) du pilote Intel SST dans PowerSettings (qui fige l'ADC Realtek à ±1).
    /// 2. Arrête proprement Audiosrv, cycle Intel SST + Realtek I2S en pur Win32 (cfgmgr32.dll), puis redémarre Audiosrv.
    /// </summary>
    public static int RunElevatedAudioResetCommand()
    {
        try
        {
            DisableIntelSstIdlePowerDown();

            RunSc("stop Audiosrv");
            WaitForServiceState("Audiosrv", "STOPPED", timeoutMs: 4500);
            Thread.Sleep(400);

            CyclePnpDeviceByFriendlyName("Intel SST Audio Device (WDM)");
            CyclePnpDeviceByFriendlyName("Realtek I2S Audio Codec");

            RunSc("start Audiosrv");
            WaitForServiceState("Audiosrv", "RUNNING", timeoutMs: 5000);
            Thread.Sleep(1200);
            return 0;
        }
        catch
        {
            return 1;
        }
    }

    private static void DisableIntelSstIdlePowerDown()
    {
        try
        {
            const string audioClassPath = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e96c-e325-11ce-bfc1-08002be10318}";
            using RegistryKey? classKey = Registry.LocalMachine.OpenSubKey(audioClassPath, writable: false);
            if (classKey is null) return;
            foreach (string subName in classKey.GetSubKeyNames())
            {
                using RegistryKey? devKey = classKey.OpenSubKey(subName, writable: false);
                string desc = devKey?.GetValue("DriverDesc")?.ToString() ?? "";
                if (!desc.Contains("Intel SST", StringComparison.OrdinalIgnoreCase)) continue;

                using RegistryKey? psKey = Registry.LocalMachine.OpenSubKey($@"{audioClassPath}\{subName}\PowerSettings", writable: true);
                if (psKey is null) continue;
                psKey.SetValue("ConservationIdleTime", 0, RegistryValueKind.DWord);
                psKey.SetValue("PerformanceIdleTime", 0, RegistryValueKind.DWord);
                psKey.SetValue("IdlePowerState", 0, RegistryValueKind.DWord);
            }
        }
        catch
        {
        }
    }

    private static void WaitForServiceState(string serviceName, string desiredState, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            try
            {
                using var p = Process.Start(new ProcessStartInfo
                {
                    FileName = "sc.exe",
                    Arguments = $"query {serviceName}",
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                });
                string outText = p?.StandardOutput.ReadToEnd() ?? "";
                p?.WaitForExit(2000);
                if (outText.Contains(desiredState, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
            }
            catch
            {
                return;
            }
            Thread.Sleep(250);
        }
    }

    private static void RunSc(string args)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = "sc.exe",
                Arguments = args,
                CreateNoWindow = true,
                UseShellExecute = false,
            });
            p?.WaitForExit(6000);
        }
        catch
        {
        }
    }

    private const uint CrSuccess = 0;
    private const uint CmGetIdListFilterPresent = 0x00000100;
    private const uint CmLocateDevNodeNormal = 0x00000000;
    private const uint CmDrpFriendlyName = 0x0000000D;
    private const uint CmDrpDeviceDesc = 0x00000001;
    private const uint CmDisableStandard = 0x00000000;
    private const uint CmDisableHardware = 0x00000002;

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Get_Device_ID_List_SizeW(out uint pulLen, string? pszFilter, uint ulFlags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Get_Device_ID_ListW(string? pszFilter, char[] buffer, uint bufferLen, uint ulFlags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Locate_DevNodeW(out uint pdnDevInst, string pDeviceID, uint ulFlags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Get_DevNode_Registry_PropertyW(
        uint dnDevInst, uint ulProperty, out uint pulRegDataType, byte[] buffer, ref uint pulLength, uint ulFlags);

    [DllImport("cfgmgr32.dll")]
    private static extern uint CM_Disable_DevNode(uint dnDevInst, uint ulFlags);

    [DllImport("cfgmgr32.dll")]
    private static extern uint CM_Enable_DevNode(uint dnDevInst, uint ulFlags);

    private static void CyclePnpDeviceByFriendlyName(string targetName)
    {
        if (CM_Get_Device_ID_List_SizeW(out uint len, null, CmGetIdListFilterPresent) != CrSuccess || len == 0)
        {
            return;
        }
        char[] buf = new char[len];
        if (CM_Get_Device_ID_ListW(null, buf, len, CmGetIdListFilterPresent) != CrSuccess)
        {
            return;
        }
        string[] ids = new string(buf).Split('\0', StringSplitOptions.RemoveEmptyEntries);
        foreach (string id in ids)
        {
            if (CM_Locate_DevNodeW(out uint devInst, id, CmLocateDevNodeNormal) != CrSuccess) continue;
            string name = ReadDevNodeString(devInst, CmDrpFriendlyName);
            if (string.IsNullOrEmpty(name)) name = ReadDevNodeString(devInst, CmDrpDeviceDesc);
            if (!string.Equals(name, targetName, StringComparison.OrdinalIgnoreCase)) continue;

            if (CM_Disable_DevNode(devInst, CmDisableHardware) != CrSuccess)
            {
                CM_Disable_DevNode(devInst, CmDisableStandard);
            }
            Thread.Sleep(600);
            CM_Enable_DevNode(devInst, 0);
            Thread.Sleep(900);
        }
    }

    private static string ReadDevNodeString(uint devInst, uint property)
    {
        uint size = 512;
        byte[] raw = new byte[size];
        if (CM_Get_DevNode_Registry_PropertyW(devInst, property, out _, raw, ref size, 0) != CrSuccess || size < 2)
        {
            return "";
        }
        return Encoding.Unicode.GetString(raw, 0, (int)size).TrimEnd('\0');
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
        int devNum = MuseAudioSelection.ResolveSpeakerDeviceNumber();
        var waveOut = new WaveOutEvent { DeviceNumber = devNum, DesiredLatency = 160, NumberOfBuffers = 3 };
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

    /// <summary>Ferme complètement le périphérique WinMM WaveOut (indispensable avant un reset matériel Intel SST).</summary>
    public void ReleaseDevice()
    {
        lock (_lock)
        {
            DisposeOutputLocked();
            _buffer.ClearBuffer();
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
                    DeviceNumber = MuseAudioSelection.ResolveMicDeviceNumber(),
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
