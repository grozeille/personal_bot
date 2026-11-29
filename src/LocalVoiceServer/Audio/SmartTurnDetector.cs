using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace LocalVoiceServer.Audio;

public interface ITurnCompletionDetector
{
    string Name { get; }
    float PredictCompletionProbability(ReadOnlySpan<byte> pcm16k);
}

/// <summary>
/// Détecteur sémantique/prosodique de fin de tour Pipecat Smart Turn v3 (ONNX int8, 8 Mo, multilingue FR) :
/// analyse les 8 dernières secondes d'audio (log-Mel spectrogramme Whisper 80×800) en ~20-35 ms CPU
/// pour distinguer une phrase terminée d'une simple pause d'hésitation ("euh...").
/// Thread-safe : une seule instance singleton partagée entre sessions.
/// </summary>
public sealed class SmartTurnOnnxDetector : ITurnCompletionDetector, IDisposable
{
    public const string DefaultFileName = "smart-turn-v3.2-cpu.onnx";
    private const int SampleRate = 16000;
    private const int ChunkSeconds = 8;
    private const int MaxSamples = SampleRate * ChunkSeconds; // 128 000
    private const int NFft = 400;
    private const int HopLength = 160;
    private const int NumBins = NFft / 2 + 1; // 201
    private const int NumMels = 80;
    private const int NumFrames = MaxSamples / HopLength; // 800

    private static readonly float[] HannWindow = BuildPeriodicHannWindow(NFft);
    private static readonly float[,] MelFilters = BuildSlaneyMelFilterbank(SampleRate, NFft, NumMels);
    private static readonly (float[] Cos, float[] Sin) W20 = BuildRoots(20);
    private static readonly (float[] Cos, float[] Sin) W400 = BuildRoots(NFft);

    private readonly InferenceSession _session;
    private readonly string _inputName;
    private readonly string _modelPath;
    private readonly object _sync = new();
    private bool _disposed;

    public SmartTurnOnnxDetector(string modelPath)
    {
        _modelPath = modelPath;
        using var opts = new Microsoft.ML.OnnxRuntime.SessionOptions
        {
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            InterOpNumThreads = 1,
            IntraOpNumThreads = 2,
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
        };
        _session = new InferenceSession(modelPath, opts);
        _inputName = _session.InputMetadata.Keys.First();
    }

    public string Name => $"smart-turn ({Path.GetFileName(_modelPath)})";

    public static string DefaultModelPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LocalVoiceServer", "models", DefaultFileName);

    public static string ResolveModelPath(string? configured) =>
        string.IsNullOrWhiteSpace(configured) ? DefaultModelPath : configured.Trim();

    public static bool IsModelAvailable(string? configured) =>
        File.Exists(ResolveModelPath(configured));

    public float PredictCompletionProbability(ReadOnlySpan<byte> pcm16k)
    {
        if (pcm16k.Length < 640)
        {
            return 1.0f;
        }
        float[] features = ExtractWhisperLogMelFeatures(pcm16k);
        var tensor = new DenseTensor<float>(features, new[] { 1, NumMels, NumFrames });
        var inputs = new[] { NamedOnnxValue.CreateFromTensor(_inputName, tensor) };

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using IDisposableReadOnlyCollection<DisposableNamedOnnxValue> outputs = _session.Run(inputs);
            float prob = outputs.First().AsEnumerable<float>().First();
            return Math.Clamp(prob, 0f, 1f);
        }
    }

    /// <summary>
    /// Reproduit WhisperFeatureExtractor(chunk_length=8, do_normalize=True) :
    /// 8 dernières secondes 16 kHz (padding à gauche), normalisation moyenne nulle / variance unité,
    /// STFT (n_fft=400, hop=160, fenêtre Hann, padding miroir), banc Mel Slaney 80 bandes, log10 Whisper.
    /// </summary>
    internal static float[] ExtractWhisperLogMelFeatures(ReadOnlySpan<byte> pcm16k)
    {
        float[] audio = new float[MaxSamples];
        int totalSamples = pcm16k.Length / 2;
        if (totalSamples >= MaxSamples)
        {
            int startSample = totalSamples - MaxSamples;
            for (int i = 0; i < MaxSamples; i++)
            {
                int off = (startSample + i) * 2;
                short s = (short)(pcm16k[off] | (pcm16k[off + 1] << 8));
                audio[i] = s / 32768f;
            }
        }
        else
        {
            int padLeft = MaxSamples - totalSamples;
            for (int i = 0; i < totalSamples; i++)
            {
                short s = (short)(pcm16k[i * 2] | (pcm16k[i * 2 + 1] << 8));
                audio[padLeft + i] = s / 32768f;
            }
        }

        // Normalisation zero-mean / unit-variance (do_normalize=True de HuggingFace WhisperFeatureExtractor)
        double mean = 0;
        for (int i = 0; i < MaxSamples; i++)
        {
            mean += audio[i];
        }
        mean /= MaxSamples;
        double varSum = 0;
        for (int i = 0; i < MaxSamples; i++)
        {
            double d = audio[i] - mean;
            varSum += d * d;
        }
        float invStd = (float)(1.0 / Math.Sqrt(varSum / MaxSamples + 1e-7));
        float meanF = (float)mean;
        for (int i = 0; i < MaxSamples; i++)
        {
            audio[i] = (audio[i] - meanF) * invStd;
        }

        // STFT 400 points par décomposition Cooley-Tukey 20×20 + projection Mel Slaney 80 bandes
        const int halfFft = NFft / 2; // 200
        float[] features = new float[NumMels * NumFrames]; // layout [mel, frame]
        float[] frameBuf = new float[NFft];
        float[] gRe = new float[20 * 20];
        float[] gIm = new float[20 * 20];
        float[] magSq = new float[NumBins];
        float maxLog = float.NegativeInfinity;

        for (int frame = 0; frame < NumFrames; frame++)
        {
            int center = frame * HopLength;
            int start = center - halfFft;
            for (int n = 0; n < NFft; n++)
            {
                int idx = start + n;
                if (idx < 0)
                {
                    idx = -idx;
                }
                else if (idx >= MaxSamples)
                {
                    idx = 2 * (MaxSamples - 1) - idx;
                }
                frameBuf[n] = audio[idx] * HannWindow[n];
            }

            Compute400PointPowerSpectrum(frameBuf, gRe, gIm, magSq);

            for (int m = 0; m < NumMels; m++)
            {
                double energy = 0;
                for (int b = 0; b < NumBins; b++)
                {
                    float w = MelFilters[m, b];
                    if (w > 0f)
                    {
                        energy += w * magSq[b];
                    }
                }
                float logVal = (float)Math.Log10(Math.Max(energy, 1e-10));
                if (logVal > maxLog)
                {
                    maxLog = logVal;
                }
                features[m * NumFrames + frame] = logVal;
            }
        }

        // Compression dynamique Whisper : clamp à max - 8.0 puis (x + 4) / 4
        float floorLog = maxLog - 8.0f;
        for (int i = 0; i < features.Length; i++)
        {
            float v = features[i] < floorLog ? floorLog : features[i];
            features[i] = (v + 4.0f) * 0.25f;
        }
        return features;
    }

    private static void Compute400PointPowerSpectrum(float[] x, float[] gRe, float[] gIm, float[] magSq)
    {
        float[] c20 = W20.Cos;
        float[] s20 = W20.Sin;
        float[] c400 = W400.Cos;
        float[] s400 = W400.Sin;

        // Étape 1 : 20 DFT de longueur 20 sur l'indice n2 (n = n1 + 20*n2)
        for (int n1 = 0; n1 < 20; n1++)
        {
            int row = n1 * 20;
            for (int k2 = 0; k2 < 20; k2++)
            {
                float re = 0f;
                float im = 0f;
                for (int n2 = 0; n2 < 20; n2++)
                {
                    float v = x[n1 + 20 * n2];
                    int idx = (n2 * k2) % 20;
                    re += v * c20[idx];
                    im -= v * s20[idx];
                }
                // Multiplication par le twiddle W400^(n1 * k2)
                int tw = (n1 * k2) % NFft;
                float ct = c400[tw];
                float st = s400[tw];
                gRe[row + k2] = re * ct + im * st;
                gIm[row + k2] = im * ct - re * st;
            }
        }

        // Étape 2 : DFT de longueur 20 sur n1 pour chaque k = k2 + 20*k1 <= 200
        for (int k = 0; k < NumBins; k++)
        {
            int k2 = k % 20;
            int k1 = k / 20;
            float re = 0f;
            float im = 0f;
            for (int n1 = 0; n1 < 20; n1++)
            {
                int row = n1 * 20 + k2;
                float gr = gRe[row];
                float gi = gIm[row];
                int idx = (n1 * k1) % 20;
                float c = c20[idx];
                float s = s20[idx];
                re += gr * c + gi * s;
                im += gi * c - gr * s;
            }
            magSq[k] = re * re + im * im;
        }
    }

    private static (float[] Cos, float[] Sin) BuildRoots(int n)
    {
        float[] cos = new float[n];
        float[] sin = new float[n];
        for (int i = 0; i < n; i++)
        {
            double a = 2.0 * Math.PI * i / n;
            cos[i] = (float)Math.Cos(a);
            sin[i] = (float)Math.Sin(a);
        }
        return (cos, sin);
    }

    private static float[] BuildPeriodicHannWindow(int n)
    {
        float[] w = new float[n];
        for (int i = 0; i < n; i++)
        {
            w[i] = (float)(0.5 * (1.0 - Math.Cos(2.0 * Math.PI * i / n)));
        }
        return w;
    }

    private static float[,] BuildSlaneyMelFilterbank(int sampleRate, int nFft, int nMels)
    {
        int nBins = nFft / 2 + 1;
        double fMax = sampleRate / 2.0;
        double melMin = HzToMelSlaney(0.0);
        double melMax = HzToMelSlaney(fMax);

        double[] melPoints = new double[nMels + 2];
        double[] hzPoints = new double[nMels + 2];
        for (int i = 0; i < nMels + 2; i++)
        {
            melPoints[i] = melMin + (melMax - melMin) * i / (nMels + 1);
            hzPoints[i] = MelToHzSlaney(melPoints[i]);
        }

        double[] fftFreqs = new double[nBins];
        for (int b = 0; b < nBins; b++)
        {
            fftFreqs[b] = (double)b * sampleRate / nFft;
        }

        float[,] filters = new float[nMels, nBins];
        for (int m = 0; m < nMels; m++)
        {
            double fLeft = hzPoints[m];
            double fCenter = hzPoints[m + 1];
            double fRight = hzPoints[m + 2];
            double enorm = 2.0 / Math.Max(1e-9, fRight - fLeft);

            for (int b = 0; b < nBins; b++)
            {
                double f = fftFreqs[b];
                double weight = 0.0;
                if (f >= fLeft && f <= fCenter)
                {
                    weight = (f - fLeft) / Math.Max(1e-9, fCenter - fLeft);
                }
                else if (f > fCenter && f <= fRight)
                {
                    weight = (fRight - f) / Math.Max(1e-9, fRight - fCenter);
                }
                filters[m, b] = (float)(weight * enorm);
            }
        }
        return filters;
    }

    private static double HzToMelSlaney(double hz)
    {
        const double fSp = 200.0 / 3.0;
        const double minLogHz = 1000.0;
        const double minLogMel = minLogHz / fSp;
        double logStep = Math.Log(6.4) / 27.0;
        return hz >= minLogHz
            ? minLogMel + Math.Log(hz / minLogHz) / logStep
            : hz / fSp;
    }

    private static double MelToHzSlaney(double mel)
    {
        const double fSp = 200.0 / 3.0;
        const double minLogHz = 1000.0;
        const double minLogMel = minLogHz / fSp;
        double logStep = Math.Log(6.4) / 27.0;
        return mel >= minLogMel
            ? minLogHz * Math.Exp(logStep * (mel - minLogMel))
            : mel * fSp;
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            _session.Dispose();
        }
    }
}

/// <summary>
/// Décorateur IVad combinant un VAD à silence court (ex. Silero 400 ms) et Pipecat Smart Turn v3 :
/// - Phrase complète (prob >= seuil) -> émission immédiate (~400 ms au lieu de 1100 ms !).
/// - Pause d'hésitation (prob &lt; seuil) -> attend la suite jusqu'à MaxIncompleteSilenceMs (1800 ms).
/// </summary>
public sealed class SmartTurnVad : IVad, IDisposable
{
    private readonly IVad _inner;
    private readonly ITurnCompletionDetector _detector;
    private readonly SmartTurnOptions _options;
    private readonly int _maxTurnBytes;
    private readonly ILogger? _logger;
    private readonly List<byte> _pendingTurn = new();
    private double _silenceSincePauseMs;

    public SmartTurnVad(
        IVad inner,
        ITurnCompletionDetector detector,
        SmartTurnOptions options,
        int maxTurnMs = 15000,
        ILogger? logger = null)
    {
        _inner = inner;
        _detector = detector;
        _options = options;
        _maxTurnBytes = Math.Max(32000, maxTurnMs * 32);
        _logger = logger;
    }

    public string Name => $"{_inner.Name}+{_detector.Name}";

    public bool InSpeech => _inner.InSpeech || _pendingTurn.Count > 0;

    public VadResult Feed(ReadOnlySpan<byte> pcm16k)
    {
        bool hadPending = _pendingTurn.Count > 0;
        VadResult inner = _inner.Feed(pcm16k);
        bool speechStarted = !hadPending && inner.SpeechStarted;

        if (inner.CompletedUtterance is { Length: > 0 } segment)
        {
            if (_pendingTurn.Count > 0)
            {
                // Ajoute un court espace de silence (150 ms) entre deux fragments d'une même phrase.
                _pendingTurn.AddRange(new byte[4800]);
            }
            _pendingTurn.AddRange(segment);
            _silenceSincePauseMs = Math.Clamp(_options.ShortSilenceMs, 200, 1500);

            byte[] snapshot = _pendingTurn.ToArray();
            if (snapshot.Length >= _maxTurnBytes)
            {
                _pendingTurn.Clear();
                _silenceSincePauseMs = 0;
                return new VadResult(speechStarted, snapshot);
            }

            var sw = System.Diagnostics.Stopwatch.StartNew();
            float prob = _detector.PredictCompletionProbability(snapshot);
            sw.Stop();
            float threshold = Math.Clamp(_options.CompleteThreshold, 0.1f, 0.95f);

            if (prob >= threshold)
            {
                _logger?.LogInformation("SmartTurn : fin de phrase confirmée (p={Prob:F2} >= {Thr:F2}, {Ms} ms).",
                    prob, threshold, sw.ElapsedMilliseconds);
                _pendingTurn.Clear();
                _silenceSincePauseMs = 0;
                return new VadResult(speechStarted, snapshot);
            }

            _logger?.LogInformation("SmartTurn : pause d'hésitation détectée (p={Prob:F2} < {Thr:F2}, {Ms} ms), attente de la suite...",
                prob, threshold, sw.ElapsedMilliseconds);
            return new VadResult(speechStarted, null);
        }

        if (_pendingTurn.Count > 0)
        {
            if (_inner.InSpeech)
            {
                _silenceSincePauseMs = 0;
            }
            else
            {
                _silenceSincePauseMs += pcm16k.Length / 32.0; // 32 octets = 1 ms @ 16 kHz mono 16 bits
                int maxWait = Math.Max(_options.ShortSilenceMs + 300, _options.MaxIncompleteSilenceMs);
                if (_silenceSincePauseMs >= maxWait)
                {
                    _logger?.LogInformation("SmartTurn : délai max de pause ({Ms} ms) atteint, envoi de la phrase.", maxWait);
                    byte[] done = _pendingTurn.ToArray();
                    _pendingTurn.Clear();
                    _silenceSincePauseMs = 0;
                    return new VadResult(speechStarted, done);
                }
            }
        }

        return new VadResult(speechStarted, null);
    }

    public byte[]? Flush()
    {
        byte[]? tail = _inner.Flush();
        if (tail is { Length: > 0 })
        {
            _pendingTurn.AddRange(tail);
        }
        if (_pendingTurn.Count == 0)
        {
            return null;
        }
        byte[] all = _pendingTurn.ToArray();
        _pendingTurn.Clear();
        _silenceSincePauseMs = 0;
        return all;
    }

    public void Reset()
    {
        _inner.Reset();
        _pendingTurn.Clear();
        _silenceSincePauseMs = 0;
    }

    public void Dispose()
    {
        if (_inner is IDisposable d)
        {
            d.Dispose();
        }
    }
}
