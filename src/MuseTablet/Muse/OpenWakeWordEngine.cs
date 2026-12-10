using System.Reflection;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace MuseTablet.Muse;

/// <summary>
/// Moteur openWakeWord 100 % natif C# / ONNX Runtime (compatible win-x86 32 bits, zéro Python) :
/// Implémente fidèlement le pipeline streaming dscripka/openWakeWord :
///   1. PCM16 16 kHz mono (trames de 80 ms / 1280 échantillons, valeurs brutes int16 en float32)
///   2. melspectrogram.onnx -> spectres mel 32 bandes transformés par (x / 10 + 2)
///   3. embedding_model.onnx -> fenêtres de 76 trames mel (1, 76, 32, 1) -> vecteurs 96-D
///   4. hey_patate.onnx (ou tout modèle .onnx déposé dans %LOCALAPPDATA%\MuseTablet\wakeword\)
///      -> fenêtre de 16 embeddings (1, 16, 96) -> probabilité [0..1]
/// </summary>
internal sealed class OpenWakeWordEngine : IDisposable
{
    public const int SampleRate = 16000;
    public const int ChunkSamples = 1280;          // 80 ms @ 16 kHz
    private const int MelOverlapSamples = 480;     // 3 * 160 = 30 ms de contexte gauche
    private const int RawBufferMaxSamples = 160000;
    private const int MelWindowFrames = 76;
    private const int MelBins = 32;
    private const int MelBufferMaxFrames = 970;
    private const int EmbeddingDim = 96;
    private const int ClassifierWindowFrames = 16;
    private const int FeatureBufferMaxFrames = 120;

    private readonly InferenceSession _melSession;
    private readonly InferenceSession _embSession;
    private readonly InferenceSession _clsSession;
    private readonly string _melInputName;
    private readonly string _embInputName;
    private readonly string _clsInputName;

    private readonly List<float> _rawRing = new(4096);
    private readonly List<short> _pending = new(ChunkSamples * 2);
    private readonly List<float[]> _melFrames = new(MelBufferMaxFrames + 16);
    private readonly List<float[]> _featureFrames = new(FeatureBufferMaxFrames + 8);
    private readonly float[] _embInputScratch = new float[MelWindowFrames * MelBins];
    private readonly float[] _clsInputScratch = new float[ClassifierWindowFrames * EmbeddingDim];

    private int _consecutiveHits;
    private bool _disposed;

    public string ModelName { get; }
    public float Threshold { get; set; }
    public int Patience { get; set; }
    public float LastScore { get; private set; }

    public OpenWakeWordEngine(
        byte[] melOnnxBytes,
        byte[] embeddingOnnxBytes,
        byte[] classifierOnnxBytes,
        string modelName = "hey_patate",
        float threshold = 0.60f,
        int patience = 2)
    {
        ModelName = modelName;
        Threshold = Math.Clamp(threshold, 0.05f, 0.99f);
        Patience = Math.Max(1, patience);

        using var opts = new SessionOptions
        {
            IntraOpNumThreads = 1,
            InterOpNumThreads = 1,
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
        };

        _melSession = new InferenceSession(melOnnxBytes, opts);
        _embSession = new InferenceSession(embeddingOnnxBytes, opts);
        _clsSession = new InferenceSession(classifierOnnxBytes, opts);

        _melInputName = _melSession.InputNames[0];
        _embInputName = _embSession.InputNames[0];
        _clsInputName = _clsSession.InputNames[0];

        Reset();
    }

    public static OpenWakeWordEngine CreateDefault(string stateDirectory, float threshold = 0.60f, int patience = 2)
    {
        byte[] melBytes = LoadResourceOrFile(stateDirectory, "melspectrogram.onnx", "MuseTablet.Models.WakeWord.melspectrogram.onnx");
        byte[] embBytes = LoadResourceOrFile(stateDirectory, "embedding_model.onnx", "MuseTablet.Models.WakeWord.embedding_model.onnx");

        // Cherche d'abord un modèle custom dans %LOCALAPPDATA%\MuseTablet\wakeword\*.onnx (hors extracteurs)
        string wakeDir = Path.Combine(stateDirectory, "wakeword");
        byte[]? clsBytes = null;
        string modelName = "hey_patate";
        if (Directory.Exists(wakeDir))
        {
            string? custom = Directory.GetFiles(wakeDir, "*.onnx")
                .FirstOrDefault(f =>
                {
                    string fn = Path.GetFileName(f);
                    return !fn.Equals("melspectrogram.onnx", StringComparison.OrdinalIgnoreCase)
                        && !fn.Equals("embedding_model.onnx", StringComparison.OrdinalIgnoreCase);
                });
            if (custom is not null)
            {
                clsBytes = File.ReadAllBytes(custom);
                modelName = Path.GetFileNameWithoutExtension(custom);
            }
        }

        clsBytes ??= LoadEmbedded("MuseTablet.Models.WakeWord.hey_patate.onnx");
        return new OpenWakeWordEngine(melBytes, embBytes, clsBytes, modelName, threshold, patience);
    }

    public void Reset()
    {
        _rawRing.Clear();
        _pending.Clear();
        _melFrames.Clear();
        for (int i = 0; i < MelWindowFrames; i++)
        {
            float[] ones = new float[MelBins];
            Array.Fill(ones, 1.0f);
            _melFrames.Add(ones);
        }
        _featureFrames.Clear();
        _consecutiveHits = 0;
        LastScore = 0f;
    }

    /// <summary>
    /// Alimente le détecteur avec du PCM16LE mono 16 kHz.
    /// Retourne (Detected, MaxScoreSurCeBloc).
    /// </summary>
    public (bool Detected, float MaxScore) FeedPcm16Bytes(ReadOnlySpan<byte> pcm16Le)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int samples = pcm16Le.Length / 2;
        for (int i = 0; i < samples; i++)
        {
            short s = (short)(pcm16Le[i * 2] | (pcm16Le[i * 2 + 1] << 8));
            _pending.Add(s);
        }
        return DrainPending();
    }

    public (bool Detected, float MaxScore) FeedPcm16(ReadOnlySpan<short> pcm16)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        for (int i = 0; i < pcm16.Length; i++)
        {
            _pending.Add(pcm16[i]);
        }
        return DrainPending();
    }

    private (bool Detected, float MaxScore) DrainPending()
    {
        bool detected = false;
        float maxScore = 0f;

        while (_pending.Count >= ChunkSamples)
        {
            for (int i = 0; i < ChunkSamples; i++)
            {
                // openWakeWord passe les entiers int16 directement castés en float32 (sans /32768) !
                _rawRing.Add(_pending[i]);
            }
            _pending.RemoveRange(0, ChunkSamples);

            if (_rawRing.Count > RawBufferMaxSamples)
            {
                _rawRing.RemoveRange(0, _rawRing.Count - RawBufferMaxSamples);
            }

            float score = StepOneChunk();
            LastScore = score;
            if (score > maxScore) maxScore = score;

            if (score >= Threshold)
            {
                _consecutiveHits++;
                if (_consecutiveHits >= Patience)
                {
                    detected = true;
                    _consecutiveHits = 0;
                    // Vide les embeddings pour éviter un double déclenchement immédiat
                    _featureFrames.Clear();
                }
            }
            else
            {
                _consecutiveHits = 0;
            }
        }

        return (detected, maxScore);
    }

    private float StepOneChunk()
    {
        // 1. melspectrogram.onnx sur les derniers (1280 + 480) échantillons
        int sliceLen = Math.Min(_rawRing.Count, ChunkSamples + MelOverlapSamples);
        int start = _rawRing.Count - sliceLen;
        float[] audioSlice = new float[sliceLen];
        _rawRing.CopyTo(start, audioSlice, 0, sliceLen);

        var melTensor = new DenseTensor<float>(audioSlice, new[] { 1, sliceLen });
        using (IDisposableReadOnlyCollection<DisposableNamedOnnxValue> melOut =
            _melSession.Run(new[] { NamedOnnxValue.CreateFromTensor(_melInputName, melTensor) }))
        {
            Tensor<float> spec = melOut[0].AsTensor<float>();
            int totalElems = (int)spec.Length;
            int nFrames = totalElems / MelBins;
            int flatIdx = 0;
            for (int f = 0; f < nFrames; f++)
            {
                float[] row = new float[MelBins];
                for (int b = 0; b < MelBins; b++)
                {
                    row[b] = spec.GetValue(flatIdx++) / 10.0f + 2.0f;
                }
                _melFrames.Add(row);
            }
        }

        if (_melFrames.Count > MelBufferMaxFrames)
        {
            _melFrames.RemoveRange(0, _melFrames.Count - MelBufferMaxFrames);
        }

        if (_melFrames.Count < MelWindowFrames)
        {
            return 0f;
        }

        // 2. embedding_model.onnx sur les 76 dernières trames mel -> vecteur 96-D
        int melStart = _melFrames.Count - MelWindowFrames;
        int dst = 0;
        for (int f = 0; f < MelWindowFrames; f++)
        {
            float[] row = _melFrames[melStart + f];
            Buffer.BlockCopy(row, 0, _embInputScratch, dst * sizeof(float), MelBins * sizeof(float));
            dst += MelBins;
        }

        var embTensor = new DenseTensor<float>(_embInputScratch, new[] { 1, MelWindowFrames, MelBins, 1 });
        float[] embedding = new float[EmbeddingDim];
        using (IDisposableReadOnlyCollection<DisposableNamedOnnxValue> embOut =
            _embSession.Run(new[] { NamedOnnxValue.CreateFromTensor(_embInputName, embTensor) }))
        {
            Tensor<float> vec = embOut[0].AsTensor<float>();
            for (int i = 0; i < EmbeddingDim; i++)
            {
                embedding[i] = vec.GetValue(i);
            }
        }

        _featureFrames.Add(embedding);
        if (_featureFrames.Count > FeatureBufferMaxFrames)
        {
            _featureFrames.RemoveRange(0, _featureFrames.Count - FeatureBufferMaxFrames);
        }

        if (_featureFrames.Count < ClassifierWindowFrames)
        {
            return 0f;
        }

        // 3. Classifieur wake word (hey_patate.onnx) sur les 16 derniers embeddings (1, 16, 96)
        int featStart = _featureFrames.Count - ClassifierWindowFrames;
        int cDst = 0;
        for (int f = 0; f < ClassifierWindowFrames; f++)
        {
            float[] vec = _featureFrames[featStart + f];
            Buffer.BlockCopy(vec, 0, _clsInputScratch, cDst * sizeof(float), EmbeddingDim * sizeof(float));
            cDst += EmbeddingDim;
        }

        var clsTensor = new DenseTensor<float>(_clsInputScratch, new[] { 1, ClassifierWindowFrames, EmbeddingDim });
        using IDisposableReadOnlyCollection<DisposableNamedOnnxValue> clsOut =
            _clsSession.Run(new[] { NamedOnnxValue.CreateFromTensor(_clsInputName, clsTensor) });
        return clsOut[0].AsTensor<float>().GetValue(0);
    }

    private static byte[] LoadResourceOrFile(string stateDir, string fileName, string resourceName)
    {
        string overridePath = Path.Combine(stateDir, "wakeword", fileName);
        if (File.Exists(overridePath))
        {
            return File.ReadAllBytes(overridePath);
        }
        return LoadEmbedded(resourceName);
    }

    private static byte[] LoadEmbedded(string resourceName)
    {
        using Stream? s = Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName)
            ?? throw new FileNotFoundException($"Modèle openWakeWord embarqué introuvable : {resourceName}");
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _clsSession.Dispose();
        _embSession.Dispose();
        _melSession.Dispose();
    }
}
