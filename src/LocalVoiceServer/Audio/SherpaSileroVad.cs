using LocalVoiceServer.Tts;
using SherpaOnnx;

namespace LocalVoiceServer.Audio;

/// <summary>
/// VAD neuronal local Silero VAD via sherpa-onnx (~0,6 Mo, CPU &lt;1 ms, 0 VRAM).
/// Filtre beaucoup mieux les bruits de fond / TV que le seul seuil RMS+ZCR.
/// </summary>
public sealed class SherpaSileroVad : IVad, IDisposable
{
    public const string DefaultFileName = "silero_vad.onnx";
    private const int WindowSize = 512; // 32 ms @ 16 kHz
    private const int HistoryCapacity = PcmAudio.InputSampleRate * 2; // 2 s d'historique glissant pour le pre-roll exact

    private readonly VoiceActivityDetector _vad;
    private readonly SoftAutoGain _agc;
    private readonly int _preRollSamples;
    private readonly List<float> _pending = new(WindowSize * 4);
    private readonly float[] _historyRing = new float[HistoryCapacity];
    private long _totalSamplesFed;
    private float[]? _capturedHistory;
    private long _capturedHistoryStart;
    private bool _wasSpeech;
    private bool _disposed;

    public SherpaSileroVad(string modelPath, VadOptions options)
    {
        _agc = new SoftAutoGain(options.AutoGain, options.MaxAutoGain);
        _preRollSamples = Math.Clamp(options.PreRollMs, 0, 1000) * (PcmAudio.InputSampleRate / 1000);
        var config = new VadModelConfig
        {
            SampleRate = PcmAudio.InputSampleRate,
            NumThreads = 1,
            Provider = "cpu",
            Debug = 0,
            SileroVad = new SileroVadModelConfig
            {
                Model = modelPath,
                Threshold = Math.Clamp(options.SileroThreshold, 0.1f, 0.95f),
                MinSilenceDuration = Math.Clamp(options.SilenceTimeoutMs / 1000f, 0.2f, 5.0f),
                MinSpeechDuration = Math.Clamp(options.MinSpeechDurationSec, 0.05f, 2.0f),
                MaxSpeechDuration = Math.Clamp(options.MaxTurnMs / 1000f, 3.0f, 60.0f),
                WindowSize = WindowSize,
            },
        };
        _vad = new VoiceActivityDetector(config, bufferSizeInSeconds: 30f);
    }

    public string Name => "silero-vad";

    public bool InSpeech => !_disposed && _vad.IsSpeechDetected();

    public static string DefaultModelPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LocalVoiceServer", "models", DefaultFileName);

    public static string ResolveModelPath(string? configuredPath) =>
        string.IsNullOrWhiteSpace(configuredPath) ? DefaultModelPath : configuredPath.Trim();

    public static bool IsModelAvailable(string? configuredPath) =>
        File.Exists(ResolveModelPath(configuredPath));

    public VadResult Feed(ReadOnlySpan<byte> pcm16k)
    {
        if (_disposed || pcm16k.Length < 2)
        {
            return default;
        }
        int count = pcm16k.Length / 2;
        for (int i = 0; i < count; i++)
        {
            short s = (short)(pcm16k[i * 2] | (pcm16k[i * 2 + 1] << 8));
            _pending.Add(s / 32768f);
        }

        bool startedNow = false;
        while (_pending.Count >= WindowSize)
        {
            float[] window = new float[WindowSize];
            _pending.CopyTo(0, window, 0, WindowSize);
            _pending.RemoveRange(0, WindowSize);
            _agc.ProcessWindow(window);
            AppendToHistory(window);
            _vad.AcceptWaveform(window);
            bool nowSpeech = _vad.IsSpeechDetected();
            if (!_wasSpeech && nowSpeech)
            {
                startedNow = true;
                CapturePreRollHistory();
            }
            _wasSpeech = nowSpeech;
        }

        byte[]? completed = DrainSegments();
        if (completed is not null)
        {
            _wasSpeech = false;
        }
        return new VadResult(startedNow, completed);
    }

    public byte[]? Flush()
    {
        if (_disposed)
        {
            return null;
        }
        if (_pending.Count > 0)
        {
            // Complète la dernière fenêtre avec des zéros avant Flush.
            while (_pending.Count < WindowSize)
            {
                _pending.Add(0f);
            }
            float[] tail = _pending.ToArray();
            _agc.ProcessWindow(tail);
            AppendToHistory(tail);
            _vad.AcceptWaveform(tail);
            _pending.Clear();
        }
        _vad.Flush();
        byte[]? drained = DrainSegments();
        // sherpa-onnx exige un Reset() après Flush(), sinon le circular-buffer interne
        // corrompt ses indices (Invalid n < 0) sur les chunks suivants.
        _vad.Reset();
        ResetHistory();
        _wasSpeech = false;
        return drained;
    }

    public void Reset()
    {
        if (_disposed)
        {
            return;
        }
        _pending.Clear();
        _wasSpeech = false;
        _agc.Reset();
        _vad.Reset();
        ResetHistory();
    }

    private byte[]? DrainSegments()
    {
        if (_vad.IsEmpty())
        {
            return null;
        }
        var all = new List<float>();
        bool firstSegment = true;
        while (!_vad.IsEmpty())
        {
            SpeechSegment seg = _vad.Front();
            if (seg.Samples is { Length: > 0 })
            {
                if (firstSegment && _preRollSamples > 0)
                {
                    float[] pre = SlicePreRollBefore(seg.Start);
                    if (pre.Length > 0)
                    {
                        all.AddRange(pre);
                    }
                    firstSegment = false;
                }
                all.AddRange(seg.Samples);
            }
            _vad.Pop();
        }
        _capturedHistory = null;
        return all.Count > 0 ? SherpaTtsEngine.FloatToPcm16(all.ToArray()) : null;
    }

    private void AppendToHistory(float[] window)
    {
        for (int i = 0; i < window.Length; i++)
        {
            _historyRing[_totalSamplesFed % HistoryCapacity] = window[i];
            _totalSamplesFed++;
        }
    }

    private void CapturePreRollHistory()
    {
        if (_preRollSamples <= 0 || _totalSamplesFed == 0)
        {
            return;
        }
        int count = (int)Math.Min(_totalSamplesFed, HistoryCapacity);
        long startIdx = _totalSamplesFed - count;
        float[] snap = new float[count];
        for (int i = 0; i < count; i++)
        {
            snap[i] = _historyRing[(startIdx + i) % HistoryCapacity];
        }
        _capturedHistory = snap;
        _capturedHistoryStart = startIdx;
    }

    internal float[] SlicePreRollBefore(long segmentStartSample) =>
        SlicePreRoll(_capturedHistory, _capturedHistoryStart, segmentStartSample, _preRollSamples);

    internal static float[] SlicePreRoll(float[]? history, long historyStart, long segmentStart, int preRollSamples)
    {
        if (history is null || history.Length == 0 || preRollSamples <= 0 || segmentStart <= 0)
        {
            return Array.Empty<float>();
        }
        long historyEnd = historyStart + history.Length;
        long wantStart = Math.Max(historyStart, segmentStart - preRollSamples);
        long wantEnd = Math.Min(historyEnd, segmentStart);
        int len = (int)(wantEnd - wantStart);
        if (len <= 0)
        {
            return Array.Empty<float>();
        }
        float[] slice = new float[len];
        Array.Copy(history, (int)(wantStart - historyStart), slice, 0, len);
        return slice;
    }

    private void ResetHistory()
    {
        _totalSamplesFed = 0;
        _capturedHistory = null;
        _capturedHistoryStart = 0;
        Array.Clear(_historyRing);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _vad.Dispose();
    }
}

public static class VadFactory
{
    public static IVad Create(
        VadOptions options,
        SmartTurnOptions? smartTurn = null,
        ITurnCompletionDetector? turnDetector = null,
        ILogger? logger = null)
    {
        bool useSmartTurn = smartTurn is { Enabled: true } && turnDetector is not null;
        VadOptions effectiveOptions = useSmartTurn
            ? new VadOptions
            {
                Provider = options.Provider,
                ModelPath = options.ModelPath,
                SileroThreshold = options.SileroThreshold,
                MinSpeechDurationSec = options.MinSpeechDurationSec,
                AutoGain = options.AutoGain,
                MaxAutoGain = options.MaxAutoGain,
                MinSpeechRms = options.MinSpeechRms,
                AllowBargeIn = options.AllowBargeIn,
                BargeInMinRms = options.BargeInMinRms,
                SpeechRmsThreshold = options.SpeechRmsThreshold,
                VoiceZcrThreshold = options.VoiceZcrThreshold,
                MinSpeechChunks = options.MinSpeechChunks,
                SilenceTimeoutMs = Math.Clamp(smartTurn!.ShortSilenceMs, 200, 1500),
                MaxTurnMs = options.MaxTurnMs,
                PreRollMs = options.PreRollMs,
            }
            : options;

        string provider = (effectiveOptions.Provider ?? "auto").Trim().ToLowerInvariant();
        IVad inner = (provider == "silero" || provider == "auto") && SherpaSileroVad.IsModelAvailable(effectiveOptions.ModelPath)
            ? new SherpaSileroVad(SherpaSileroVad.ResolveModelPath(effectiveOptions.ModelPath), effectiveOptions)
            : new EnergyVad(effectiveOptions);

        return useSmartTurn
            ? new SmartTurnVad(inner, turnDetector!, smartTurn!, options.MaxTurnMs, logger)
            : inner;
    }
}
