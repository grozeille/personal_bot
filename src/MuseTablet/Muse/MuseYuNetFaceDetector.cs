using System.Runtime.InteropServices;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using SkiaSharp;

namespace MuseTablet.Muse;

/// <summary>
/// Visage détecté par YuNet dans les coordonnées pixel de l'image source.
/// </summary>
internal sealed record DetectedFace(
    float X,
    float Y,
    float Width,
    float Height,
    float Score,
    float RightEyeX,
    float RightEyeY,
    float LeftEyeX,
    float LeftEyeY,
    float NoseX,
    float NoseY)
{
    public float Area => Math.Max(0f, Width) * Math.Max(0f, Height);

    public float TargetX =>
        RightEyeX > 0f && LeftEyeX > 0f
            ? (RightEyeX + LeftEyeX) * 0.5f
            : X + Width * 0.5f;

    public float TargetY =>
        RightEyeY > 0f && LeftEyeY > 0f
            ? (RightEyeY + LeftEyeY) * 0.5f
            : Y + Height * 0.42f;
}

/// <summary>
/// Détecteur de visages local 100 % C# / ONNX Runtime utilisant le modèle officiel OpenCV Zoo
/// `face_detection_yunet_2023mar.onnx` (~230 Ko embarqué en ressource).
/// Entrée : BGR [0..255] NCHW avec letterbox haut-gauche sans déformation.
/// </summary>
internal sealed class MuseYuNetFaceDetector : IDisposable
{
    public const string DefaultResourceName = "MuseTablet.Models.Vision.face_detection_yunet_2023mar.onnx";
    public const string DynamicResourceName = "MuseTablet.Models.Vision.face_detection_yunet_2026may.onnx";
    private static readonly int[] Strides = { 8, 16, 32 };

    private readonly InferenceSession _session;
    private readonly string _inputName;
    private readonly int _inputWidth;
    private readonly int _inputHeight;
    private readonly bool _isDynamicInput;
    private readonly float _scoreThreshold;
    private readonly float _nmsThreshold;
    private readonly float[] _inputBuffer;
    private readonly DenseTensor<float> _inputTensor;
    private readonly List<NamedOnnxValue> _inputs;
    private readonly Dictionary<string, DenseTensor<float>> _outputTensors = new(12, StringComparer.Ordinal);
    private readonly object _inferLock = new();
    private bool _disposed;

    public int InputWidth => _inputWidth;
    public int InputHeight => _inputHeight;
    public bool IsDynamicInput => _isDynamicInput;
    public string InputName => _inputName;
    public float LastMaxScore { get; private set; }

    public MuseYuNetFaceDetector(
        byte[] onnxBytes,
        int inputWidth = 320,
        int inputHeight = 256,
        float scoreThreshold = 0.60f,
        float nmsThreshold = 0.30f,
        int intraOpNumThreads = 2)
    {
        if (onnxBytes is not { Length: > 0 })
        {
            throw new ArgumentException("Le modèle ONNX YuNet est vide.", nameof(onnxBytes));
        }

        _scoreThreshold = Math.Clamp(scoreThreshold, 0.05f, 0.99f);
        _nmsThreshold = Math.Clamp(nmsThreshold, 0.05f, 0.95f);

        using var opts = new SessionOptions
        {
            IntraOpNumThreads = Math.Clamp(intraOpNumThreads, 1, 4),
            InterOpNumThreads = 1,
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
        };

        _session = new InferenceSession(onnxBytes, opts);
        _inputName = _session.InputNames[0];

        int[] dims = _session.InputMetadata[_inputName].Dimensions;
        if (dims.Length >= 4 && dims[2] > 0 && dims[3] > 0)
        {
            _isDynamicInput = false;
            _inputHeight = dims[2];
            _inputWidth = dims[3];
        }
        else
        {
            _isDynamicInput = true;
            _inputWidth = RoundUpToMultiple(Math.Max(64, inputWidth), 32);
            _inputHeight = RoundUpToMultiple(Math.Max(64, inputHeight), 32);
        }

        _inputBuffer = new float[3 * _inputHeight * _inputWidth];
        _inputTensor = new DenseTensor<float>(_inputBuffer, new[] { 1, 3, _inputHeight, _inputWidth });
        _inputs = new List<NamedOnnxValue>(1)
        {
            NamedOnnxValue.CreateFromTensor(_inputName, _inputTensor),
        };
    }

    public static MuseYuNetFaceDetector CreateDefault(
        int inputWidth = 320,
        int inputHeight = 256,
        float scoreThreshold = 0.60f,
        float nmsThreshold = 0.30f,
        int intraOpNumThreads = 2,
        bool preferDynamicModel = true)
    {
        var asm = typeof(MuseYuNetFaceDetector).Assembly;
        Stream? stream = preferDynamicModel ? asm.GetManifestResourceStream(DynamicResourceName) : null;
        stream ??= asm.GetManifestResourceStream(DefaultResourceName);
        if (stream is null)
        {
            throw new FileNotFoundException($"Ressource ONNX YuNet introuvable : {DynamicResourceName} / {DefaultResourceName}");
        }
        using (stream)
        using (var ms = new MemoryStream())
        {
            stream.CopyTo(ms);
            return new MuseYuNetFaceDetector(ms.ToArray(), inputWidth, inputHeight, scoreThreshold, nmsThreshold, intraOpNumThreads);
        }
    }

    public IReadOnlyList<DetectedFace> DetectFromJpeg(byte[] jpegBytes)
    {
        if (jpegBytes is not { Length: > 0 }) return Array.Empty<DetectedFace>();
        using SKBitmap? bmp = SKBitmap.Decode(jpegBytes);
        return bmp is null ? Array.Empty<DetectedFace>() : DetectFromBitmap(bmp);
    }

    /// <summary>
    /// Détection directe depuis un tampon BGRA8888 sans allocation SkiaSharp ni copie intermédiaire.
    /// </summary>
    public IReadOnlyList<DetectedFace> DetectFromBgra(byte[] bgraPixels, int width, int height) =>
        DetectFromBgraRoi(bgraPixels, width, height, 0, 0, width, height);

    /// <summary>
    /// Détection directe sur une sous-région (ROI) d'un tampon BGRA8888 sans copie ni allocation bitmap.
    /// Les coordonnées retournées sont toujours ramenées dans le repère de l'image source complète.
    /// </summary>
    public IReadOnlyList<DetectedFace> DetectFromBgraRoi(
        byte[] bgraPixels,
        int width,
        int height,
        int roiX,
        int roiY,
        int roiW,
        int roiH)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (bgraPixels is not { Length: > 0 } || width <= 0 || height <= 0)
        {
            return Array.Empty<DetectedFace>();
        }
        int expected = width * height * 4;
        if (bgraPixels.Length < expected)
        {
            return Array.Empty<DetectedFace>();
        }

        int rx = Math.Clamp(roiX, 0, width - 1);
        int ry = Math.Clamp(roiY, 0, height - 1);
        int rw = Math.Clamp(roiW, 1, width - rx);
        int rh = Math.Clamp(roiH, 1, height - ry);

        float scale = Math.Min((float)_inputWidth / rw, (float)_inputHeight / rh);
        int scaledW = Math.Clamp((int)Math.Round(rw * scale), 1, _inputWidth);
        int scaledH = Math.Clamp((int)Math.Round(rh * scale), 1, _inputHeight);

        lock (_inferLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (scaledW != _inputWidth || scaledH != _inputHeight)
            {
                Array.Clear(_inputBuffer, 0, _inputBuffer.Length);
            }

            FillBgrNchwFromBgraRoi(
                bgraPixels, width, rx, ry, rw, rh, scaledW, scaledH, _inputWidth, _inputHeight, _inputBuffer);

            return RunSessionAndDecode(scale, width, height, rx, ry);
        }
    }

    public IReadOnlyList<DetectedFace> DetectFromBitmap(SKBitmap bitmap)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (bitmap is null || bitmap.Width <= 0 || bitmap.Height <= 0)
        {
            return Array.Empty<DetectedFace>();
        }

        int srcW = bitmap.Width;
        int srcH = bitmap.Height;
        float scale = Math.Min((float)_inputWidth / srcW, (float)_inputHeight / srcH);
        int scaledW = Math.Clamp((int)Math.Round(srcW * scale), 1, _inputWidth);
        int scaledH = Math.Clamp((int)Math.Round(srcH * scale), 1, _inputHeight);

        lock (_inferLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (scaledW != _inputWidth || scaledH != _inputHeight)
            {
                Array.Clear(_inputBuffer, 0, _inputBuffer.Length);
            }

            SKBitmap? converted = null;
            SKBitmap? resized = null;
            try
            {
                SKBitmap bgra = bitmap;
                if (bitmap.ColorType != SKColorType.Bgra8888)
                {
                    converted = bitmap.Copy(SKColorType.Bgra8888);
                    if (converted is null) return Array.Empty<DetectedFace>();
                    bgra = converted;
                }

                SKBitmap target = bgra;
                if (bgra.Width != scaledW || bgra.Height != scaledH)
                {
                    resized = bgra.Resize(new SKImageInfo(scaledW, scaledH, SKColorType.Bgra8888, SKAlphaType.Premul), SKSamplingOptions.Default);
                    if (resized is null) return Array.Empty<DetectedFace>();
                    target = resized;
                }

                FillBgrNchwBuffer(target, scaledW, scaledH, _inputWidth, _inputHeight, _inputBuffer);
            }
            finally
            {
                resized?.Dispose();
                converted?.Dispose();
            }

            return RunSessionAndDecode(scale, srcW, srcH, 0f, 0f);
        }
    }

    private IReadOnlyList<DetectedFace> RunSessionAndDecode(float scale, int srcW, int srcH, float offsetX, float offsetY)
    {
        using IDisposableReadOnlyCollection<DisposableNamedOnnxValue> results = _session.Run(_inputs);
        _outputTensors.Clear();
        foreach (DisposableNamedOnnxValue item in results)
        {
            if (item.Value is DenseTensor<float> dt)
            {
                _outputTensors[item.Name] = dt;
            }
        }

        IReadOnlyList<DetectedFace> faces = DecodeAndNmsFromTensors(
            _inputWidth, _inputHeight, scale, srcW, srcH, offsetX, offsetY,
            _outputTensors, _scoreThreshold, _nmsThreshold, out float maxScore);
        LastMaxScore = maxScore;
        return faces;
    }

    /// <summary>
    /// Post-traitement exact OpenCV `FaceDetectorYNImpl::postProcess` (strides 8/16/32) :
    /// score = sqrt(clamp(cls, 0, 1) * clamp(obj, 0, 1)) sans seconde sigmoïde,
    /// décodage boîte/landmarks puis NMS glouton et tri par surface décroissante.
    /// </summary>
    internal static IReadOnlyList<DetectedFace> DecodeAndNms(
        int inputWidth,
        int inputHeight,
        float scale,
        int srcWidth,
        int srcHeight,
        IReadOnlyDictionary<string, float[]> outputs,
        float scoreThreshold = 0.60f,
        float nmsThreshold = 0.30f) =>
        DecodeAndNmsCore(inputWidth, inputHeight, scale, srcWidth, srcHeight, 0f, 0f, outputs, scoreThreshold, nmsThreshold, out _);

    private static IReadOnlyList<DetectedFace> DecodeAndNmsFromTensors(
        int inputWidth,
        int inputHeight,
        float scale,
        int srcWidth,
        int srcHeight,
        float offsetX,
        float offsetY,
        IReadOnlyDictionary<string, DenseTensor<float>> outputs,
        float scoreThreshold,
        float nmsThreshold,
        out float maxScore)
    {
        maxScore = 0f;
        if (scale <= 0f || srcWidth <= 0 || srcHeight <= 0)
        {
            return Array.Empty<DetectedFace>();
        }

        List<DetectedFace>? candidates = null;

        foreach (int stride in Strides)
        {
            if (!outputs.TryGetValue($"cls_{stride}", out DenseTensor<float>? clsT)
                || !outputs.TryGetValue($"obj_{stride}", out DenseTensor<float>? objT)
                || !outputs.TryGetValue($"bbox_{stride}", out DenseTensor<float>? bboxT)
                || !outputs.TryGetValue($"kps_{stride}", out DenseTensor<float>? kpsT))
            {
                continue;
            }

            ReadOnlySpan<float> cls = clsT.Buffer.Span;
            ReadOnlySpan<float> obj = objT.Buffer.Span;
            ReadOnlySpan<float> bbox = bboxT.Buffer.Span;
            ReadOnlySpan<float> kps = kpsT.Buffer.Span;

            DecodeStride(
                stride, inputWidth, inputHeight, scale, srcWidth, srcHeight, offsetX, offsetY,
                cls, obj, bbox, kps, scoreThreshold, ref maxScore, ref candidates);
        }

        return FinalizeNms(candidates, nmsThreshold);
    }

    private static IReadOnlyList<DetectedFace> DecodeAndNmsCore(
        int inputWidth,
        int inputHeight,
        float scale,
        int srcWidth,
        int srcHeight,
        float offsetX,
        float offsetY,
        IReadOnlyDictionary<string, float[]> outputs,
        float scoreThreshold,
        float nmsThreshold,
        out float maxScore)
    {
        maxScore = 0f;
        if (scale <= 0f || srcWidth <= 0 || srcHeight <= 0)
        {
            return Array.Empty<DetectedFace>();
        }

        List<DetectedFace>? candidates = null;

        foreach (int stride in Strides)
        {
            if (!outputs.TryGetValue($"cls_{stride}", out float[]? cls)
                || !outputs.TryGetValue($"obj_{stride}", out float[]? obj)
                || !outputs.TryGetValue($"bbox_{stride}", out float[]? bbox)
                || !outputs.TryGetValue($"kps_{stride}", out float[]? kps))
            {
                continue;
            }

            DecodeStride(
                stride, inputWidth, inputHeight, scale, srcWidth, srcHeight, offsetX, offsetY,
                cls, obj, bbox, kps, scoreThreshold, ref maxScore, ref candidates);
        }

        return FinalizeNms(candidates, nmsThreshold);
    }

    private static void DecodeStride(
        int stride,
        int inputWidth,
        int inputHeight,
        float scale,
        int srcWidth,
        int srcHeight,
        float offsetX,
        float offsetY,
        ReadOnlySpan<float> cls,
        ReadOnlySpan<float> obj,
        ReadOnlySpan<float> bbox,
        ReadOnlySpan<float> kps,
        float scoreThreshold,
        ref float maxScore,
        ref List<DetectedFace>? candidates)
    {
        int cols = inputWidth / stride;
        int rows = inputHeight / stride;
        if (cols <= 0 || rows <= 0) return;
        float invScale = 1f / scale;

        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                int idx = r * cols + c;
                if (idx >= cls.Length || idx >= obj.Length
                    || idx * 4 + 3 >= bbox.Length
                    || idx * 10 + 9 >= kps.Length)
                {
                    return;
                }

                float clsScore = Math.Clamp(cls[idx], 0f, 1f);
                float objScore = Math.Clamp(obj[idx], 0f, 1f);
                float score = MathF.Sqrt(clsScore * objScore);
                if (score > maxScore) maxScore = score;
                if (score < scoreThreshold) continue;

                float cx = (c + bbox[idx * 4 + 0]) * stride;
                float cy = (r + bbox[idx * 4 + 1]) * stride;
                float w = MathF.Exp(bbox[idx * 4 + 2]) * stride;
                float h = MathF.Exp(bbox[idx * 4 + 3]) * stride;

                float x1 = Math.Clamp(offsetX + (cx - w * 0.5f) * invScale, 0f, srcWidth);
                float y1 = Math.Clamp(offsetY + (cy - h * 0.5f) * invScale, 0f, srcHeight);
                float x2 = Math.Clamp(offsetX + (cx + w * 0.5f) * invScale, 0f, srcWidth);
                float y2 = Math.Clamp(offsetY + (cy + h * 0.5f) * invScale, 0f, srcHeight);
                float bw = x2 - x1;
                float bh = y2 - y1;
                if (bw <= 1f || bh <= 1f) continue;

                float rightEyeX = Math.Clamp(offsetX + ((c + kps[idx * 10 + 0]) * stride) * invScale, 0f, srcWidth);
                float rightEyeY = Math.Clamp(offsetY + ((r + kps[idx * 10 + 1]) * stride) * invScale, 0f, srcHeight);
                float leftEyeX = Math.Clamp(offsetX + ((c + kps[idx * 10 + 2]) * stride) * invScale, 0f, srcWidth);
                float leftEyeY = Math.Clamp(offsetY + ((r + kps[idx * 10 + 3]) * stride) * invScale, 0f, srcHeight);
                float noseX = Math.Clamp(offsetX + ((c + kps[idx * 10 + 4]) * stride) * invScale, 0f, srcWidth);
                float noseY = Math.Clamp(offsetY + ((r + kps[idx * 10 + 5]) * stride) * invScale, 0f, srcHeight);

                candidates ??= new List<DetectedFace>(8);
                candidates.Add(new DetectedFace(
                    x1, y1, bw, bh, score,
                    rightEyeX, rightEyeY, leftEyeX, leftEyeY, noseX, noseY));
            }
        }
    }

    private static IReadOnlyList<DetectedFace> FinalizeNms(List<DetectedFace>? candidates, float nmsThreshold)
    {
        if (candidates is null || candidates.Count == 0)
        {
            return Array.Empty<DetectedFace>();
        }

        if (candidates.Count == 1)
        {
            return candidates;
        }

        candidates.Sort((a, b) => b.Score.CompareTo(a.Score));
        var kept = new List<DetectedFace>(candidates.Count);
        var suppressed = new bool[candidates.Count];
        for (int i = 0; i < candidates.Count; i++)
        {
            if (suppressed[i]) continue;
            DetectedFace best = candidates[i];
            kept.Add(best);
            for (int j = i + 1; j < candidates.Count; j++)
            {
                if (!suppressed[j] && ComputeIoU(best, candidates[j]) > nmsThreshold)
                {
                    suppressed[j] = true;
                }
            }
        }

        kept.Sort((a, b) => b.Area.CompareTo(a.Area));
        return kept;
    }

    /// <summary>
    /// Redimensionne directement une ROI BGRA8888 en BGR NCHW float[0..255] via interpolation bilinéaire
    /// virgule fixe (0 allocation, 0 copie intermédiaire SkiaSharp).
    /// </summary>
    internal static void FillBgrNchwFromBgraRoi(
        byte[] srcBgra,
        int srcWidth,
        int roiX,
        int roiY,
        int roiW,
        int roiH,
        int scaledW,
        int scaledH,
        int dstW,
        int dstH,
        float[] dstBuffer)
    {
        int planeSize = dstW * dstH;
        int maxX = roiX + roiW - 1;
        int maxY = roiY + roiH - 1;

        if (roiW == scaledW && roiH == scaledH)
        {
            for (int y = 0; y < scaledH; y++)
            {
                int srcRowOffset = ((roiY + y) * srcWidth + roiX) * 4;
                int dstRowOffset = y * dstW;
                for (int x = 0; x < scaledW; x++)
                {
                    int p = srcRowOffset + (x << 2);
                    int dstIdx = dstRowOffset + x;
                    dstBuffer[dstIdx] = srcBgra[p];
                    dstBuffer[planeSize + dstIdx] = srcBgra[p + 1];
                    dstBuffer[(planeSize << 1) + dstIdx] = srcBgra[p + 2];
                }
            }
            return;
        }

        // Facteurs en virgule fixe 16.16 centrés sur les pixels.
        int stepX = (roiW << 16) / scaledW;
        int stepY = (roiH << 16) / scaledH;
        int startX = (roiX << 16) + Math.Max(0, (stepX - 65536) >> 1);
        int startY = (roiY << 16) + Math.Max(0, (stepY - 65536) >> 1);
        int plane2 = planeSize << 1;

        for (int y = 0; y < scaledH; y++)
        {
            int fy = startY + y * stepY;
            int y0 = fy >> 16;
            int wy = (fy & 0xFFFF) >> 8; // 0..255
            if (y0 < roiY) { y0 = roiY; wy = 0; }
            else if (y0 >= maxY) { y0 = maxY; wy = 0; }
            int y1 = y0 < maxY ? y0 + 1 : maxY;
            int iwy = 256 - wy;

            int row0 = y0 * srcWidth;
            int row1 = y1 * srcWidth;
            int dstRowOffset = y * dstW;

            int fx = startX;
            for (int x = 0; x < scaledW; x++, fx += stepX)
            {
                int x0 = fx >> 16;
                int wx = (fx & 0xFFFF) >> 8; // 0..255
                if (x0 < roiX) { x0 = roiX; wx = 0; }
                else if (x0 >= maxX) { x0 = maxX; wx = 0; }
                int x1 = x0 < maxX ? x0 + 1 : maxX;
                int iwx = 256 - wx;

                int p00 = (row0 + x0) << 2;
                int p01 = (row0 + x1) << 2;
                int p10 = (row1 + x0) << 2;
                int p11 = (row1 + x1) << 2;

                int w00 = iwx * iwy;
                int w01 = wx * iwy;
                int w10 = iwx * wy;
                int w11 = wx * wy;

                int b = (srcBgra[p00] * w00 + srcBgra[p01] * w01 + srcBgra[p10] * w10 + srcBgra[p11] * w11) >> 16;
                int g = (srcBgra[p00 + 1] * w00 + srcBgra[p01 + 1] * w01 + srcBgra[p10 + 1] * w10 + srcBgra[p11 + 1] * w11) >> 16;
                int r = (srcBgra[p00 + 2] * w00 + srcBgra[p01 + 2] * w01 + srcBgra[p10 + 2] * w10 + srcBgra[p11 + 2] * w11) >> 16;

                int dstIdx = dstRowOffset + x;
                dstBuffer[dstIdx] = b;
                dstBuffer[planeSize + dstIdx] = g;
                dstBuffer[plane2 + dstIdx] = r;
            }
        }
    }

    private static float ComputeIoU(DetectedFace a, DetectedFace b)
    {
        float x1 = Math.Max(a.X, b.X);
        float y1 = Math.Max(a.Y, b.Y);
        float x2 = Math.Min(a.X + a.Width, b.X + b.Width);
        float y2 = Math.Min(a.Y + a.Height, b.Y + b.Height);
        float iw = Math.Max(0f, x2 - x1);
        float ih = Math.Max(0f, y2 - y1);
        float inter = iw * ih;
        if (inter <= 0f) return 0f;
        float union = a.Area + b.Area - inter;
        return union > 0f ? inter / union : 0f;
    }

    private static void FillBgrNchwBuffer(
        SKBitmap bgraBitmap,
        int scaledW,
        int scaledH,
        int dstW,
        int dstH,
        float[] dstBuffer)
    {
        int planeSize = dstW * dstH;
        int rowBytes = bgraBitmap.RowBytes;
        IntPtr ptr = bgraBitmap.GetPixels();
        byte[] row = new byte[scaledW * 4];

        for (int y = 0; y < scaledH; y++)
        {
            Marshal.Copy(IntPtr.Add(ptr, y * rowBytes), row, 0, scaledW * 4);
            int dstRowOffset = y * dstW;
            for (int x = 0; x < scaledW; x++)
            {
                int p = x * 4;
                // Bgra8888 => B=p+0, G=p+1, R=p+2 ; YuNet attend BGR [0..255] non normalisé.
                dstBuffer[dstRowOffset + x] = row[p + 0];
                dstBuffer[planeSize + dstRowOffset + x] = row[p + 1];
                dstBuffer[planeSize * 2 + dstRowOffset + x] = row[p + 2];
            }
        }
    }

    private static int RoundUpToMultiple(int value, int multiple) =>
        ((value + multiple - 1) / multiple) * multiple;

    public void Dispose()
    {
        if (_disposed) return;
        lock (_inferLock)
        {
            if (_disposed) return;
            _disposed = true;
            _session.Dispose();
        }
    }
}
