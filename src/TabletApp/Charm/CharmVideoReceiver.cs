using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using SharpGen.Runtime;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using Vortice.MediaFoundation;

namespace TabletApp.Charm;

/// <summary>
/// Reçoit le flux MPEG-TS H.264 plein cadre sur UDP (:9061) et le décode matériellement en NV12 (D3D11VA)
/// via Windows Media Foundation (CLSID_CMSH264DecoderMFT + IMFDXGIDeviceManager), zéro DLL externe,
/// architecture 2-device + DXGI Shared Resource (Format.NV12) pour éviter toute contention avec SwapChain.Present(1).
/// Compatible win-x86 (Dell Venue 8 Pro Intel QuickSync) et PC RTX.
/// </summary>
internal sealed class CharmVideoReceiver : IDisposable
{
    private static readonly Guid ClsidMsH264DecoderMft = new("62CE7E72-4C71-4D20-B15D-452831A87D9D");
    private static readonly Guid GuidH264 = new("34363248-0000-0010-8000-00AA00389B71");
    private static readonly Guid GuidNv12 = new("3231564E-0000-0010-8000-00AA00389B71");
    private static readonly Guid CodecApiAvLowLatencyMode = new("9C27891A-ED7A-40E1-88E8-B22727A024EE");
    private static readonly Guid MfSaD3D11Aware = new("206B4FC8-FCF9-4C51-AFE3-9764369E33A0");
    private static readonly Guid IidImfTransform = typeof(IMFTransform).GUID;
    private static readonly Guid IidId3d11Texture2D = typeof(ID3D11Texture2D).GUID;

    private const uint ClsctxInprocServer = 1;

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(
        ref Guid rclsid,
        IntPtr pUnkOuter,
        uint dwClsContext,
        ref Guid riid,
        out IntPtr ppv);

    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _context;
    private readonly bool _ownsDevice;
    private readonly object _gpuLock;
    private readonly int _port;
    private readonly MpegTsDemuxer _demuxer = new();

    private readonly ID3D11Texture2D _outputTexture;
    private readonly IntPtr _sharedHandle;
    private byte[]? _cpuNv12Staging;

    private IMFDXGIDeviceManager? _dxgiManager;
    private IMFTransform? _decoder;
    private bool _mfStarted;
    private bool _d3d11vaActive;
    private bool _outputTypeConfigured;
    private long _samplePts;

    private Socket? _socket;
    private Thread? _rxThread;
    private Thread? _decodeThread;
    private readonly BlockingCollection<byte[]> _udpQueue = new(new ConcurrentQueue<byte[]>(), 512);
    private volatile bool _running;
    private bool _disposed;

    private readonly object _stateLock = new();
    private long _lastFrameTimestamp;
    private long _framesDecoded;
    private double _videoFps;
    private long _fpsWindowStart = Stopwatch.GetTimestamp();
    private int _fpsWindowFrames;
    private double _decodeMs;
    private long _auDecodeStartTicks;

    public int StreamWidth { get; }
    public int StreamHeight { get; }
    public ID3D11Texture2D OutputNv12Texture => _outputTexture;
    public IntPtr SharedNv12Handle => _sharedHandle;
    public bool IsD3D11VaActive => _d3d11vaActive;
    public long FramesDecoded => Interlocked.Read(ref _framesDecoded);
    public long Discontinuities => _demuxer.Discontinuities;
    public double VideoFps => _videoFps;
    public double DecodeMs => _decodeMs;
    public string DecoderStatus { get; private set; } = "Inactif";

    public (bool HasFrame, TimeSpan? Age) GetLatestFrameInfo()
    {
        lock (_stateLock)
        {
            if (_lastFrameTimestamp == 0)
            {
                return (false, null);
            }
            double seconds = (Stopwatch.GetTimestamp() - _lastFrameTimestamp) / (double)Stopwatch.Frequency;
            return (true, TimeSpan.FromSeconds(Math.Max(0.0, seconds)));
        }
    }

    /// <summary>
    /// Crée un récepteur avec son propre ID3D11Device dédié au décodage D3D11VA (zéro contention avec SwapChain.Present)
    /// et expose un handle DXGI partagé (zero-copy VRAM) ouvrable sur le device de rendu via OpenSharedResource.
    /// </summary>
    public static CharmVideoReceiver CreateWithDedicatedDevice(int port, int width, int height)
    {
        FeatureLevel[] levels = { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0, FeatureLevel.Level_10_1 };
        D3D11.D3D11CreateDevice(
            null,
            DriverType.Hardware,
            DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport,
            levels,
            out ID3D11Device? dev,
            out ID3D11DeviceContext? ctx).CheckError();

        using (var mt = ctx!.QueryInterfaceOrNull<ID3D11Multithread>())
        {
            mt?.SetMultithreadProtected(true);
        }

        return new CharmVideoReceiver(dev!, ctx!, new object(), port, width, height, ownsDevice: true, enableSharedHandle: true);
    }

    public CharmVideoReceiver(
        ID3D11Device device,
        ID3D11DeviceContext context,
        object gpuLock,
        int port,
        int width,
        int height,
        bool ownsDevice = false,
        bool enableSharedHandle = false)
    {
        _device = device;
        _context = context;
        _ownsDevice = ownsDevice;
        _gpuLock = gpuLock;
        _port = port;
        StreamWidth = Math.Max(320, width) & ~1;
        StreamHeight = Math.Max(200, height) & ~1;

        var texDesc = new Texture2DDescription
        {
            Width = (uint)StreamWidth,
            Height = (uint)StreamHeight,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.NV12,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.ShaderResource,
            CPUAccessFlags = CpuAccessFlags.None,
            MiscFlags = enableSharedHandle ? ResourceOptionFlags.Shared : ResourceOptionFlags.None,
        };
        _outputTexture = _device.CreateTexture2D(texDesc);
        if (enableSharedHandle)
        {
            using IDXGIResource dxgiRes = _outputTexture.QueryInterface<IDXGIResource>();
            _sharedHandle = dxgiRes.SharedHandle;
        }

        _demuxer.AccessUnitReady += OnAccessUnitReady;
    }

    public void Start()
    {
        if (_running)
        {
            return;
        }

        _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        _socket.ReceiveBufferSize = 4 * 1024 * 1024;
        _socket.ReceiveTimeout = 250;
        _socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _socket.Bind(new IPEndPoint(IPAddress.Any, _port));

        _running = true;
        var initReady = new ManualResetEventSlim(false);
        Exception? initError = null;
        _decodeThread = new Thread(() =>
        {
            try
            {
                InitializeDecoder();
            }
            catch (Exception ex)
            {
                initError = ex;
            }
            finally
            {
                initReady.Set();
            }

            if (initError is null)
            {
                DecodeLoop();
            }
        })
        {
            IsBackground = true,
            Name = "Charm-H264-Decode",
            Priority = ThreadPriority.AboveNormal,
        };
        _decodeThread.SetApartmentState(ApartmentState.MTA);
        _decodeThread.Start();
        initReady.Wait(5000);
        initReady.Dispose();
        if (initError is not null)
        {
            throw new InvalidOperationException($"Échec init décodeur H.264 Charm : {initError.Message}", initError);
        }

        _rxThread = new Thread(ReceiveLoop)
        {
            IsBackground = true,
            Name = "Charm-UDP-Rx",
            Priority = ThreadPriority.Highest,
        };
        _rxThread.Start();
    }

    private void InitializeDecoder()
    {
        MediaFactory.MFStartup(false).CheckError();
        _mfStarted = true;

        Guid clsid = ClsidMsH264DecoderMft;
        Guid iid = IidImfTransform;
        int hr = CoCreateInstance(ref clsid, IntPtr.Zero, ClsctxInprocServer, ref iid, out IntPtr mftPtr);
        if (hr < 0 || mftPtr == IntPtr.Zero)
        {
            Marshal.ThrowExceptionForHR(hr);
        }
        _decoder = new IMFTransform(mftPtr);

        try
        {
            using IMFAttributes attrs = _decoder.Attributes;
            attrs.Set(CodecApiAvLowLatencyMode, 1u);
            if (attrs.GetUInt32(MfSaD3D11Aware) != 0)
            {
                IMFDXGIDeviceManager manager = MediaFactory.MFCreateDXGIDeviceManager();
                manager.ResetDevice(_device).CheckError();
                _dxgiManager = manager;
                _decoder.ProcessMessage(TMessageType.MessageSetD3DManager, (nuint)_dxgiManager.NativePointer);
                _d3d11vaActive = true;
            }
        }
        catch
        {
            _d3d11vaActive = false;
        }

        using IMFMediaType inputType = MediaFactory.MFCreateMediaType();
        inputType.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
        inputType.Set(MediaTypeAttributeKeys.Subtype, GuidH264);
        inputType.Set(MediaTypeAttributeKeys.FrameSize, PackSize(StreamWidth, StreamHeight));
        _decoder.SetInputType(0, inputType, 0);

        ConfigureOutputNv12();

        _decoder.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, 0);
        _decoder.ProcessMessage(TMessageType.MessageNotifyStartOfStream, 0);
        DecoderStatus = _d3d11vaActive ? "D3D11VA (Matériel)" : "MFT (Logiciel)";
    }

    private void ConfigureOutputNv12()
    {
        if (_decoder is null)
        {
            return;
        }

        for (int i = 0; i < 32; i++)
        {
            IMFMediaType? candidate = null;
            try
            {
                candidate = _decoder.GetOutputAvailableType(0, i);
                Guid sub = candidate.GetGUID(MediaTypeAttributeKeys.Subtype);
                if (sub == GuidNv12)
                {
                    _decoder.SetOutputType(0, candidate, 0);
                    _outputTypeConfigured = true;
                    return;
                }
            }
            catch (SharpGenException)
            {
                break;
            }
            finally
            {
                candidate?.Dispose();
            }
        }
    }

    private void ReceiveLoop()
    {
        byte[] rxBuf = new byte[65536];
        while (_running && _socket is not null)
        {
            try
            {
                int n = _socket.Receive(rxBuf);
                if (n > 0)
                {
                    byte[] copy = new byte[n];
                    Buffer.BlockCopy(rxBuf, 0, copy, 0, n);
                    _udpQueue.TryAdd(copy);
                }
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.TimedOut)
            {
            }
            catch (SocketException)
            {
                if (!_running)
                {
                    break;
                }
            }
            catch (ObjectDisposedException)
            {
                break;
            }
        }
    }

    private void DecodeLoop()
    {
        while (_running)
        {
            try
            {
                if (_udpQueue.TryTake(out byte[]? datagram, 100) && datagram is not null)
                {
                    _demuxer.Feed(datagram);
                }
            }
            catch (InvalidOperationException)
            {
                break;
            }
            catch
            {
            }
        }
    }

    private void OnAccessUnitReady(ReadOnlyMemory<byte> annexB)
    {
        if (!_running || _decoder is null || annexB.Length < 4)
        {
            return;
        }

        try
        {
            _auDecodeStartTicks = Stopwatch.GetTimestamp();
            using IMFSample inputSample = MediaFactory.MFCreateSample();
            using IMFMediaBuffer inputBuffer = MediaFactory.MFCreateMemoryBuffer(annexB.Length);
            inputBuffer.Lock(out IntPtr dstPtr, out _, out _);
            try
            {
                Marshal.Copy(annexB.ToArray(), 0, dstPtr, annexB.Length);
            }
            finally
            {
                inputBuffer.Unlock();
            }
            inputBuffer.CurrentLength = annexB.Length;
            inputSample.AddBuffer(inputBuffer);
            inputSample.SampleTime = _samplePts;
            inputSample.SampleDuration = 166_667;
            _samplePts += 166_667;

            try
            {
                _decoder.ProcessInput(0, inputSample, 0);
            }
            catch (SharpGenException)
            {
                DrainDecoderOutput();
                _decoder.ProcessInput(0, inputSample, 0);
            }

            DrainDecoderOutput();
        }
        catch
        {
        }
    }

    private void DrainDecoderOutput()
    {
        if (_decoder is null)
        {
            return;
        }

        for (int iter = 0; iter < 8; iter++)
        {
            if (!_outputTypeConfigured)
            {
                ConfigureOutputNv12();
            }

            var outBuf = new OutputDataBuffer
            {
                StreamID = 0,
                Sample = null,
                Status = (int)OutputDataBufferFlags.None,
                Events = null,
            };

            IMFSample? allocatedSample = null;
            if (!_d3d11vaActive)
            {
                OutputStreamInfo streamInfo = _decoder.GetOutputStreamInfo(0);
                int bufSize = Math.Max(streamInfo.Size, StreamWidth * StreamHeight * 3 / 2);
                allocatedSample = MediaFactory.MFCreateSample();
                using IMFMediaBuffer memBuf = MediaFactory.MFCreateMemoryBuffer(bufSize);
                allocatedSample.AddBuffer(memBuf);
                outBuf.Sample = allocatedSample;
            }

            Result hr = _decoder.ProcessOutput(ProcessOutputFlags.None, 1, ref outBuf, out _);
            if (hr == Vortice.MediaFoundation.ResultCode.TransformNeedMoreInput)
            {
                allocatedSample?.Dispose();
                outBuf.Events?.Dispose();
                return;
            }

            if (hr == Vortice.MediaFoundation.ResultCode.TransformStreamChange)
            {
                allocatedSample?.Dispose();
                outBuf.Events?.Dispose();
                ConfigureOutputNv12();
                continue;
            }

            if (hr.Failure || outBuf.Sample is null)
            {
                allocatedSample?.Dispose();
                outBuf.Events?.Dispose();
                return;
            }

            using IMFSample decodedSample = outBuf.Sample;
            outBuf.Events?.Dispose();
            HandleDecodedSample(decodedSample);
        }
    }

    private void HandleDecodedSample(IMFSample sample)
    {
        using IMFMediaBuffer buffer = sample.ConvertToContiguousBuffer();
        using IMFDXGIBuffer? dxgiBuf = buffer.QueryInterfaceOrNull<IMFDXGIBuffer>();

        if (dxgiBuf is not null)
        {
            HandleDxgiGpuBuffer(dxgiBuf);
        }
        else
        {
            HandleCpuNv12Buffer(buffer);
        }

        long now = Stopwatch.GetTimestamp();
        if (_auDecodeStartTicks > 0)
        {
            double decMs = (now - _auDecodeStartTicks) * 1000.0 / Stopwatch.Frequency;
            _decodeMs = _decodeMs <= 0.0 ? decMs : (_decodeMs * 0.85 + decMs * 0.15);
        }

        lock (_stateLock)
        {
            _lastFrameTimestamp = now;
        }

        Interlocked.Increment(ref _framesDecoded);
        _fpsWindowFrames++;
        double elapsed = (now - _fpsWindowStart) / (double)Stopwatch.Frequency;
        if (elapsed >= 1.0)
        {
            _videoFps = _fpsWindowFrames / elapsed;
            _fpsWindowFrames = 0;
            _fpsWindowStart = now;
        }
    }

    private void HandleDxgiGpuBuffer(IMFDXGIBuffer dxgiBuf)
    {
        IntPtr texPtr = dxgiBuf.GetResource(IidId3d11Texture2D);
        uint subresource = dxgiBuf.SubresourceIndex;
        using var srcTexture = new ID3D11Texture2D(texPtr);
        Texture2DDescription srcDesc = srcTexture.Description;

        int copyW = Math.Min(StreamWidth, (int)srcDesc.Width);
        int copyH = Math.Min(StreamHeight, (int)srcDesc.Height);
        if (copyW <= 0 || copyH <= 0)
        {
            return;
        }

        lock (_gpuLock)
        {
            var box = new Box(0, 0, 0, copyW, copyH, 1);
            _context.CopySubresourceRegion(_outputTexture, 0, 0, 0, 0, srcTexture, subresource, box);
            if (_sharedHandle != IntPtr.Zero)
            {
                _context.Flush();
            }
        }
    }

    private void HandleCpuNv12Buffer(IMFMediaBuffer buffer)
    {
        int expectedSize = StreamWidth * StreamHeight * 3 / 2;
        if (_cpuNv12Staging is null || _cpuNv12Staging.Length != expectedSize)
        {
            _cpuNv12Staging = new byte[expectedSize];
        }

        using IMF2DBuffer? buf2d = buffer.QueryInterfaceOrNull<IMF2DBuffer>();
        if (buf2d is not null)
        {
            buf2d.Lock2D(out IntPtr scan0, out int srcPitch);
            try
            {
                int totalRows = StreamHeight + StreamHeight / 2;
                int absPitch = Math.Abs(srcPitch);
                for (int row = 0; row < totalRows; row++)
                {
                    IntPtr srcRow = IntPtr.Add(scan0, row * srcPitch);
                    Marshal.Copy(srcRow, _cpuNv12Staging, row * StreamWidth, Math.Min(StreamWidth, absPitch));
                }
            }
            finally
            {
                buf2d.Unlock2D();
            }
        }
        else
        {
            buffer.Lock(out IntPtr ptr, out _, out int curLen);
            try
            {
                Marshal.Copy(ptr, _cpuNv12Staging, 0, Math.Min(curLen, expectedSize));
            }
            finally
            {
                buffer.Unlock();
            }
        }

        lock (_gpuLock)
        {
            GCHandle handle = GCHandle.Alloc(_cpuNv12Staging, GCHandleType.Pinned);
            try
            {
                _context.UpdateSubresource(_outputTexture, 0u, null, handle.AddrOfPinnedObject(), (uint)StreamWidth, (uint)(StreamWidth * StreamHeight));
            }
            finally
            {
                handle.Free();
            }
        }
    }

    private static ulong PackSize(int width, int height)
        => ((ulong)(uint)width << 32) | (uint)height;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _running = false;
        _udpQueue.CompleteAdding();

        try
        {
            _socket?.Close();
            _socket?.Dispose();
        }
        catch
        {
        }
        _rxThread?.Join(500);
        _decodeThread?.Join(500);
        _udpQueue.Dispose();

        _demuxer.AccessUnitReady -= OnAccessUnitReady;

        try
        {
            _decoder?.ProcessMessage(TMessageType.MessageNotifyEndOfStream, 0);
            _decoder?.Dispose();
        }
        catch
        {
        }
        _dxgiManager?.Dispose();

        lock (_gpuLock)
        {
            _outputTexture.Dispose();
            if (_ownsDevice)
            {
                _context.Dispose();
                _device.Dispose();
            }
        }

        if (_mfStarted)
        {
            try
            {
                MediaFactory.MFShutdown();
            }
            catch
            {
            }
            _mfStarted = false;
        }
    }
}
