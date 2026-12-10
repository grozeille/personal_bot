using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using SkiaSharp;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace TabletApp.Charm;

/// <summary>
/// Contrôle WinForms Direct3D 11 (Vortice) cadencé à 60 Hz (VSync) affichant le flux 3D plein cadre
/// NV12 zero-copy (2-device D3D11VA + DXGI Shared Resource) + composition GPU de l'overlay SkiaSharp.
/// </summary>
internal sealed class CharmD3DControl : Control
{
    [StructLayout(LayoutKind.Sequential)]
    private struct CharmDisplayParams
    {
        public float HasFrame;
        public float HasOverlay;
        public float VideoAspect;
        public float ScreenAspect;
    }

    private readonly CharmOptions _options;
    private readonly Action<SKCanvas, int, int>? _paintOverlay;
    private readonly object _gpuLock = new();

    private ID3D11Device? _device;
    private ID3D11DeviceContext? _context;
    private IDXGISwapChain1? _swapChain;
    private ID3D11RenderTargetView? _rtv;
    private ID3D11VertexShader? _vertexShader;
    private ID3D11PixelShader? _pixelShader;
    private ID3D11Buffer? _constantBuffer;
    private ID3D11SamplerState? _linearSampler;
    private ID3D11ShaderResourceView? _srvY;
    private ID3D11ShaderResourceView? _srvUV;
    private ID3D11Texture2D? _sharedNv12Texture;
    private ID3D11Texture2D? _overlayTexture;
    private ID3D11ShaderResourceView? _srvOverlay;
    private SKBitmap? _overlayBitmap;
    private int _overlayW;
    private int _overlayH;
    private CharmVideoReceiver? _receiver;

    private Thread? _renderThread;
    private volatile bool _running;
    private volatile bool _resizePending;
    private volatile bool _overlayDirty = true;
    private int _pendingWidth;
    private int _pendingHeight;
    private double _renderFps;
    private double _shaderMs;
    private string? _initError;

    public double RenderFps => _renderFps;
    public double ShaderMs => _shaderMs;
    public CharmVideoReceiver? Receiver => _receiver;
    public string? InitError => _initError;
    public bool OverlayActive { get; set; }

    public CharmD3DControl(CharmOptions options, Action<SKCanvas, int, int>? paintOverlay = null)
    {
        _options = options;
        _paintOverlay = paintOverlay;

        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.Opaque, true);
        BackColor = System.Drawing.Color.Black;
    }

    public void RequestOverlayRefresh() => _overlayDirty = true;

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        StartRendering();
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (ClientSize.Width > 0 && ClientSize.Height > 0)
        {
            _pendingWidth = ClientSize.Width;
            _pendingHeight = ClientSize.Height;
            _resizePending = true;
            _overlayDirty = true;
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (_initError is not null)
        {
            e.Graphics.Clear(System.Drawing.Color.Black);
            using var brush = new System.Drawing.SolidBrush(System.Drawing.Color.OrangeRed);
            e.Graphics.DrawString($"Erreur Direct3D 11 Charm : {_initError}", Font, brush, 20, 20);
        }
    }

    private void StartRendering()
    {
        if (_running || IsDisposed)
        {
            return;
        }

        try
        {
            InitializeD3D11();

            // 2-device D3D11VA + DXGI Shared Resource (Format.NV12) : zéro contention avec SwapChain.Present(1).
            try
            {
                _receiver = CharmVideoReceiver.CreateWithDedicatedDevice(
                    _options.AvatarVideoPort, _options.StreamWidth, _options.StreamHeight);
                _sharedNv12Texture = _device!.OpenSharedResource<ID3D11Texture2D>(_receiver.SharedNv12Handle);
                CreateNv12ShaderResourceViews(_sharedNv12Texture);
            }
            catch
            {
                _sharedNv12Texture?.Dispose();
                _sharedNv12Texture = null;
                _receiver?.Dispose();
                _receiver = new CharmVideoReceiver(
                    _device!, _context!, _gpuLock,
                    _options.AvatarVideoPort, _options.StreamWidth, _options.StreamHeight);
                CreateNv12ShaderResourceViews(_receiver.OutputNv12Texture);
            }

            _receiver.Start();

            _running = true;
            _renderThread = new Thread(RenderLoop)
            {
                IsBackground = true,
                Name = "Charm-D3D11-60Hz",
                Priority = ThreadPriority.AboveNormal,
            };
            _renderThread.Start();
        }
        catch (Exception ex)
        {
            _initError = ex.Message;
            Invalidate();
        }
    }

    private void InitializeD3D11()
    {
        FeatureLevel[] levels = { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0, FeatureLevel.Level_10_1 };
        var hr = D3D11.D3D11CreateDevice(
            null,
            DriverType.Hardware,
            DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport,
            levels,
            out _device,
            out _context);

        if (hr.Failure || _device is null || _context is null)
        {
            D3D11.D3D11CreateDevice(
                null,
                DriverType.Hardware,
                DeviceCreationFlags.BgraSupport,
                levels,
                out _device,
                out _context).CheckError();
        }

        using (var mt = _context!.QueryInterfaceOrNull<ID3D11Multithread>())
        {
            mt?.SetMultithreadProtected(true);
        }

        using IDXGIDevice dxgiDevice = _device!.QueryInterface<IDXGIDevice>();
        using IDXGIAdapter adapter = dxgiDevice.GetAdapter();
        using IDXGIFactory2 factory = adapter.GetParent<IDXGIFactory2>();

        int w = Math.Max(1, ClientSize.Width);
        int h = Math.Max(1, ClientSize.Height);
        var scDesc = new SwapChainDescription1
        {
            Width = (uint)w,
            Height = (uint)h,
            Format = Format.B8G8R8A8_UNorm,
            Stereo = false,
            SampleDescription = new SampleDescription(1, 0),
            BufferUsage = Usage.RenderTargetOutput,
            BufferCount = 2,
            Scaling = Scaling.Stretch,
            SwapEffect = SwapEffect.FlipDiscard,
            AlphaMode = AlphaMode.Ignore,
            Flags = SwapChainFlags.None,
        };

        _swapChain = factory.CreateSwapChainForHwnd(_device, Handle, scDesc);
        factory.MakeWindowAssociation(Handle, WindowAssociationFlags.IgnoreAltEnter);

        CreateBackBufferRtv();
        CompileAndCreatePipeline();
        EnsureOverlayResources(w, h);
    }

    private void CreateBackBufferRtv()
    {
        _rtv?.Dispose();
        using ID3D11Texture2D backBuffer = _swapChain!.GetBuffer<ID3D11Texture2D>(0);
        _rtv = _device!.CreateRenderTargetView(backBuffer);
    }

    private void EnsureOverlayResources(int width, int height)
    {
        int w = Math.Clamp(width, 64, 1920);
        int h = Math.Clamp(height, 64, 1200);
        if (_overlayTexture is not null && _overlayW == w && _overlayH == h)
        {
            return;
        }

        _srvOverlay?.Dispose();
        _overlayTexture?.Dispose();
        _overlayBitmap?.Dispose();

        _overlayW = w;
        _overlayH = h;
        _overlayBitmap = new SKBitmap(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);

        var desc = new Texture2DDescription
        {
            Width = (uint)w,
            Height = (uint)h,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.ShaderResource,
            CPUAccessFlags = CpuAccessFlags.None,
        };
        _overlayTexture = _device!.CreateTexture2D(desc);
        _srvOverlay = _device.CreateShaderResourceView(_overlayTexture);
        _overlayDirty = true;
    }

    private void CompileAndCreatePipeline()
    {
        string hlsl = LoadEmbeddedShaderSource();
        ReadOnlyMemory<byte> vsBytecode = CompileShader(hlsl, "VSMain", "vs_5_0");
        ReadOnlyMemory<byte> psBytecode = CompileShader(hlsl, "PSMain", "ps_5_0");

        _vertexShader = _device!.CreateVertexShader(vsBytecode.Span);
        _pixelShader = _device.CreatePixelShader(psBytecode.Span);

        var cbDesc = new BufferDescription
        {
            ByteWidth = (uint)Marshal.SizeOf<CharmDisplayParams>(),
            Usage = ResourceUsage.Dynamic,
            BindFlags = BindFlags.ConstantBuffer,
            CPUAccessFlags = CpuAccessFlags.Write,
        };
        _constantBuffer = _device.CreateBuffer(cbDesc);

        var samplerDesc = new SamplerDescription
        {
            Filter = Filter.MinMagMipLinear,
            AddressU = TextureAddressMode.Clamp,
            AddressV = TextureAddressMode.Clamp,
            AddressW = TextureAddressMode.Clamp,
            MaxAnisotropy = 1,
            ComparisonFunc = ComparisonFunction.Never,
            MinLOD = 0,
            MaxLOD = float.MaxValue,
        };
        _linearSampler = _device.CreateSamplerState(samplerDesc);
    }

    private void CreateNv12ShaderResourceViews(ID3D11Texture2D nv12Texture)
    {
        var yDesc = new ShaderResourceViewDescription
        {
            Format = Format.R8_UNorm,
            ViewDimension = ShaderResourceViewDimension.Texture2D,
            Texture2D = new Texture2DShaderResourceView { MostDetailedMip = 0, MipLevels = 1 },
        };
        _srvY = _device!.CreateShaderResourceView(nv12Texture, yDesc);

        var uvDesc = new ShaderResourceViewDescription
        {
            Format = Format.R8G8_UNorm,
            ViewDimension = ShaderResourceViewDimension.Texture2D,
            Texture2D = new Texture2DShaderResourceView { MostDetailedMip = 0, MipLevels = 1 },
        };
        _srvUV = _device.CreateShaderResourceView(nv12Texture, uvDesc);
    }

    private void RenderLoop()
    {
        long fpsWindowStart = Stopwatch.GetTimestamp();
        long lastOverlayPaint = 0;
        int fpsFrames = 0;

        while (_running)
        {
            try
            {
                var (hasFrame, _) = _receiver is not null
                    ? _receiver.GetLatestFrameInfo()
                    : (false, null);

                long drawT0 = Stopwatch.GetTimestamp();
                lock (_gpuLock)
                {
                    if (!_running || _context is null || _swapChain is null || _rtv is null)
                    {
                        break;
                    }

                    if (_resizePending)
                    {
                        _resizePending = false;
                        int nw = Math.Max(1, _pendingWidth);
                        int nh = Math.Max(1, _pendingHeight);
                        _context.OMSetRenderTargets(Array.Empty<ID3D11RenderTargetView>());
                        _rtv.Dispose();
                        _swapChain.ResizeBuffers(2, (uint)nw, (uint)nh, Format.B8G8R8A8_UNorm, SwapChainFlags.None);
                        CreateBackBufferRtv();
                        EnsureOverlayResources(nw, nh);
                    }

                    int vpWidth = Math.Max(1, _pendingWidth > 0 ? _pendingWidth : ClientSize.Width);
                    int vpHeight = Math.Max(1, _pendingHeight > 0 ? _pendingHeight : ClientSize.Height);

                    bool drawOverlay = OverlayActive && _paintOverlay is not null && _overlayBitmap is not null && _overlayTexture is not null;
                    if (drawOverlay)
                    {
                        long nowTicks = Environment.TickCount64;
                        // Rafraîchit l'overlay à 15 Hz max (ou immédiatement si dirty) pour garder < 0,2 ms GPU.
                        if (_overlayDirty || nowTicks - lastOverlayPaint >= 66)
                        {
                            _overlayDirty = false;
                            lastOverlayPaint = nowTicks;
                            using var canvas = new SKCanvas(_overlayBitmap!);
                            canvas.Clear(SKColors.Transparent);
                            _paintOverlay!(canvas, _overlayW, _overlayH);
                            canvas.Flush();
                            _context.UpdateSubresource(
                                _overlayTexture!, 0, null,
                                _overlayBitmap!.GetPixels(),
                                (uint)(_overlayW * 4),
                                (uint)(_overlayW * _overlayH * 4));
                        }
                    }

                    var cbParams = new CharmDisplayParams
                    {
                        HasFrame = hasFrame ? 1.0f : 0.0f,
                        HasOverlay = drawOverlay ? 1.0f : 0.0f,
                        VideoAspect = _receiver is not null
                            ? (float)_receiver.StreamWidth / Math.Max(1, _receiver.StreamHeight)
                            : 1.6f,
                        ScreenAspect = (float)vpWidth / Math.Max(1, vpHeight),
                    };

                    MappedSubresource mapped = _context.Map(_constantBuffer!, 0, MapMode.WriteDiscard, Vortice.Direct3D11.MapFlags.None);
                    try
                    {
                        Marshal.StructureToPtr(cbParams, mapped.DataPointer, false);
                    }
                    finally
                    {
                        _context.Unmap(_constantBuffer!, 0);
                    }

                    _context.OMSetRenderTargets(_rtv);
                    _context.RSSetViewport(new Viewport(0, 0, vpWidth, vpHeight));
                    _context.ClearRenderTargetView(_rtv, new Color4(0f, 0f, 0f, 1f));

                    _context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
                    _context.IASetInputLayout(null);
                    _context.VSSetShader(_vertexShader);
                    _context.PSSetShader(_pixelShader);
                    _context.PSSetConstantBuffer(0, _constantBuffer);
                    _context.PSSetSampler(0, _linearSampler);
                    _context.PSSetShaderResources(0, new[] { _srvY!, _srvUV!, _srvOverlay! });

                    _context.Draw(3, 0);

                    _context.PSSetShaderResources(0, new ID3D11ShaderResourceView[] { null!, null!, null! });
                }

                double drawMs = (Stopwatch.GetTimestamp() - drawT0) * 1000.0 / Stopwatch.Frequency;
                _shaderMs = _shaderMs <= 0.0 ? drawMs : (_shaderMs * 0.85 + drawMs * 0.15);

                // Present(1) hors _gpuLock : VSync 60 Hz sans bloquer le décodeur D3D11VA !
                _swapChain!.Present(1, PresentFlags.None);

                fpsFrames++;
                long now = Stopwatch.GetTimestamp();
                double elapsed = (now - fpsWindowStart) / (double)Stopwatch.Frequency;
                if (elapsed >= 1.0)
                {
                    _renderFps = fpsFrames / elapsed;
                    fpsFrames = 0;
                    fpsWindowStart = now;
                }
            }
            catch
            {
                if (!_running)
                {
                    break;
                }
                Thread.Sleep(16);
            }
        }
    }

    private static string LoadEmbeddedShaderSource()
    {
        Assembly asm = typeof(CharmD3DControl).Assembly;
        using Stream? stream = asm.GetManifestResourceStream("TabletApp.Charm.Shaders.CharmDisplay.hlsl");
        if (stream is null)
        {
            throw new InvalidOperationException("Ressource shader CharmDisplay.hlsl introuvable.");
        }
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static ReadOnlyMemory<byte> CompileShader(string hlsl, string entryPoint, string profile)
    {
        byte[] src = Encoding.UTF8.GetBytes(hlsl);
        var hr = Compiler.Compile(
            src,
            Array.Empty<ShaderMacro>(),
            null!,
            entryPoint,
            "CharmDisplay.hlsl",
            profile,
            ShaderFlags.OptimizationLevel3,
            out Blob bytecode,
            out Blob errorBlob);

        if (hr.Failure)
        {
            string err = errorBlob is not null ? errorBlob.AsString() : hr.ToString();
            errorBlob?.Dispose();
            bytecode?.Dispose();
            throw new InvalidOperationException($"Erreur compilation HLSL ({entryPoint}/{profile}) : {err}");
        }

        errorBlob?.Dispose();
        try
        {
            return bytecode.AsBytes().ToArray();
        }
        finally
        {
            bytecode.Dispose();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _running = false;
            _renderThread?.Join(1000);
            _renderThread = null;

            _receiver?.Dispose();
            _receiver = null;

            lock (_gpuLock)
            {
                _srvOverlay?.Dispose();
                _overlayTexture?.Dispose();
                _overlayBitmap?.Dispose();
                _srvY?.Dispose();
                _srvUV?.Dispose();
                _sharedNv12Texture?.Dispose();
                _linearSampler?.Dispose();
                _constantBuffer?.Dispose();
                _pixelShader?.Dispose();
                _vertexShader?.Dispose();
                _rtv?.Dispose();
                _swapChain?.Dispose();
                _context?.Dispose();
                _device?.Dispose();

                _srvOverlay = null;
                _overlayTexture = null;
                _overlayBitmap = null;
                _srvY = null;
                _srvUV = null;
                _sharedNv12Texture = null;
                _linearSampler = null;
                _constantBuffer = null;
                _pixelShader = null;
                _vertexShader = null;
                _rtv = null;
                _swapChain = null;
                _context = null;
                _device = null;
            }
        }
        base.Dispose(disposing);
    }
}
