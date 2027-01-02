using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DirectComposition;
using Vortice.DXGI;
using Vortice.Mathematics;
using WideWindow.Core;
using WideWindow.Diagnostics;
using WideWindow.Interop;
using D3D11Usage = Vortice.Direct3D11.ResourceUsage;
using DxgiUsage = Vortice.DXGI.Usage;

namespace WideWindow.Desktop;

/// <summary>
/// Route A Interactive 320Hz Direct3D 11 + DXGI Flip-Model + DirectComposition Desktop Canvas.
/// - Pure WS_EX_NOREDIRECTIONBITMAP | WS_EX_TOOLWINDOW (no WS_EX_LAYERED quirks!).
/// - Clamps its own Z-order in WM_WINDOWPOSCHANGING strictly above Progman (Wallpaper Engine)
///   and strictly below all visible non-minimized app windows and taskbar.
/// - Renders crisp 100% native pixel sprites + Win11 Fluent hover/selection/marquee/drag-ghost visuals at 320Hz.
/// - Consumes 0% CPU and 0% GPU when idle (renders strictly on demand / scroll frames).
/// </summary>
public sealed class DesktopGpuRenderer : IDisposable
{
    private const int MaxBatchQuads = 1024;
    private const int MaxUiQuads = 512;
    private const int VertsPerQuad = 6;

    [StructLayout(LayoutKind.Sequential)]
    private struct SpriteVertex
    {
        public Vector2 PosNdc;
        public Vector2 Uv;
        public float Alpha;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ColorVertex
    {
        public Vector2 PosNdc;
        public Vector4 Color;
    }

    public sealed class CachedSprite
    {
        public string Key { get; set; } = string.Empty;
        public int AtlasPage { get; set; } = -1;
        public int AtlasX { get; set; }
        public int AtlasY { get; set; }
        public float U0 { get; set; }
        public float V0 { get; set; }
        public float U1 { get; set; }
        public float V1 { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public int OffsetFromItemLeft { get; set; }
        public int OffsetFromItemTop { get; set; }
        public int ItemBoundsWidth { get; set; }
        public int ItemBoundsHeight { get; set; }
        public bool WasFullyInsideOnCapture { get; set; }
    }

    private sealed class AtlasPage : IDisposable
    {
        public const int Size = 2048;
        public const int Pad = 2;
        public ID3D11Texture2D Texture { get; }
        public ID3D11ShaderResourceView Srv { get; }
        public int CursorX { get; set; } = Pad;
        public int CursorY { get; set; } = Pad;
        public int ShelfHeight { get; set; }

        public AtlasPage(ID3D11Device device)
        {
            var desc = new Texture2DDescription
            {
                Width = Size,
                Height = Size,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = D3D11Usage.Default,
                BindFlags = BindFlags.ShaderResource
            };
            Texture = device.CreateTexture2D(desc);
            Srv = device.CreateShaderResourceView(Texture);
        }

        public bool TryAllocate(int w, int h, out int x, out int y)
        {
            if (w + Pad * 2 > Size || h + Pad * 2 > Size)
            {
                x = y = 0;
                return false;
            }
            if (CursorX + w + Pad > Size)
            {
                CursorX = Pad;
                CursorY += ShelfHeight + Pad;
                ShelfHeight = 0;
            }
            if (CursorY + h + Pad > Size)
            {
                x = y = 0;
                return false;
            }
            x = CursorX;
            y = CursorY;
            CursorX += w + Pad;
            if (h > ShelfHeight) ShelfHeight = h;
            return true;
        }

        public void ResetCursor()
        {
            CursorX = Pad;
            CursorY = Pad;
            ShelfHeight = 0;
        }

        public void Dispose()
        {
            Srv.Dispose();
            Texture.Dispose();
        }
    }

    public readonly record struct SpriteDrawItem(
        CachedSprite Sprite,
        double VirtualLeft,
        int ScreenY,
        float Alpha = 1.0f,
        bool IsScreenSpace = false);

    public readonly record struct UiBoxItem(
        float X,
        float Y,
        float W,
        float H,
        Vector4 FillPremult,
        Vector4 BorderPremult,
        float BorderThickness = 1f);

    private readonly record struct BatchedDraw(int AtlasPage, int StartVertex);

    public readonly record struct IconCaptureItem(
        string Key,
        int BoundsLeft,
        int BoundsTop,
        int BoundsRight,
        int BoundsBottom);

    private sealed class InteractiveCanvasWindow : NativeWindow, IDisposable
    {
        private readonly Func<IntPtr> _progmanProvider;
        private readonly IntPtr _arrowCursor;
        private Func<int, IntPtr, IntPtr, (bool Handled, IntPtr Result)>? _menuMsgHook;

        public event Action<Point, bool>? MouseDown;     // (pt, isRight)
        public event Action<Point>? MouseMove;
        public event Action<Point, bool>? MouseUp;       // (pt, isRight)
        public event Action<Point>? MouseDoubleClick;
        public event Action<int>? MouseWheel;
        public event Action<Keys>? KeyDown;
        public event Action<char>? CharInput;
        public event Action? CaptureLost;
        public event Action<string[], Point>? FilesDropped;

        public string LastZOrderInfo { get; private set; } = "-";

        public InteractiveCanvasWindow(int left, int top, int width, int height, Func<IntPtr> progmanProvider)
        {
            _progmanProvider = progmanProvider;
            _arrowCursor = Win32.LoadCursor(IntPtr.Zero, (IntPtr)Win32.IDC_ARROW);
            var cp = new CreateParams
            {
                Caption = "LooongWindow.DesktopCanvas",
                Style = unchecked((int)Win32.WS_POPUP),
                ExStyle = unchecked((int)(
                    Win32.WS_EX_NOREDIRECTIONBITMAP |
                    Win32.WS_EX_TOOLWINDOW)),
                ClassStyle = Win32.CS_DBLCLKS,
                X = left,
                Y = top,
                Width = width,
                Height = height
            };
            CreateHandle(cp);
            if (Handle != IntPtr.Zero)
            {
                Win32.DragAcceptFiles(Handle, true);
            }
        }

        public IDisposable InstallMenuMessageHook(Func<int, IntPtr, IntPtr, (bool Handled, IntPtr Result)> hook)
        {
            _menuMsgHook = hook;
            return new HookScope(() => _menuMsgHook = null);
        }

        private sealed class HookScope(Action onDispose) : IDisposable
        {
            public void Dispose() => onDispose();
        }

        public IntPtr ComputeDesktopInsertAfter()
        {
            IntPtr progman = _progmanProvider();
            if (progman == IntPtr.Zero || !Win32.IsWindow(progman)) return Win32.HWND_BOTTOM;

            IntPtr insertAfter = IntPtr.Zero;
            IntPtr cursor = Win32.GetWindow(progman, Win32.GW_HWNDPREV);
            while (cursor != IntPtr.Zero)
            {
                if (cursor != Handle && Win32.IsWindowVisible(cursor) && !Win32.IsIconic(cursor))
                {
                    uint ex = Win32.GetWindowLong(cursor, Win32.GWL_EXSTYLE);
                    if ((ex & Win32.WS_EX_TOPMOST) == 0 &&
                        Win32.GetWindowRect(cursor, out var rc) && rc.Width > 0 && rc.Height > 0)
                    {
                        insertAfter = cursor;
                        break;
                    }
                }
                cursor = Win32.GetWindow(cursor, Win32.GW_HWNDPREV);
            }

            if (insertAfter == IntPtr.Zero)
            {
                IntPtr wpEngine = Win32.FindWindow("WPEDesktopDX11Window", null);
                if (wpEngine != IntPtr.Zero && Win32.IsWindowVisible(wpEngine))
                {
                    IntPtr aboveWpe = Win32.GetWindow(wpEngine, Win32.GW_HWNDPREV);
                    if (aboveWpe != IntPtr.Zero && aboveWpe != Handle &&
                        (Win32.GetWindowLong(aboveWpe, Win32.GWL_EXSTYLE) & Win32.WS_EX_TOPMOST) == 0)
                    {
                        insertAfter = aboveWpe;
                    }
                }
            }

            if (insertAfter == IntPtr.Zero)
            {
                // Never pass Shell_TrayWnd (WS_EX_TOPMOST) as hwndInsertAfter for a non-topmost window,
                // otherwise Windows promotes/fights Z-order with the taskbar. HWND_NOTOPMOST keeps us
                // strictly below all topmost windows (including taskbar) and above Progman.
                insertAfter = Win32.HWND_NOTOPMOST;
            }

            LastZOrderInfo = insertAfter == Win32.HWND_BOTTOM
                ? "HWND_BOTTOM"
                : insertAfter == Win32.HWND_NOTOPMOST
                    ? "HWND_NOTOPMOST"
                    : $"below 0x{insertAfter.ToInt64():X}[{Win32.GetClassNameString(insertAfter)}]";
            return insertAfter;
        }

        protected override void WndProc(ref Message m)
        {
            var hook = _menuMsgHook;
            if (hook != null)
            {
                var (handled, res) = hook(m.Msg, m.WParam, m.LParam);
                if (handled)
                {
                    m.Result = res;
                    return;
                }
            }

            switch ((uint)m.Msg)
            {
                case Win32.WM_SETCURSOR:
                    {
                        // WinForms NativeWindow class leaves hCursor unset, causing stale wait/I-beam/resize cursors!
                        int hitTest = unchecked((short)(m.LParam.ToInt64() & 0xFFFF));
                        if (hitTest == Win32.HTCLIENT && _arrowCursor != IntPtr.Zero)
                        {
                            Win32.SetCursor(_arrowCursor);
                            m.Result = (IntPtr)1;
                            return;
                        }
                        break;
                    }
                case Win32.WM_WINDOWPOSCHANGING:
                    {
                        // Lock canvas strictly above Progman/Wallpaper Engine and strictly below all normal app windows!
                        var wp = Marshal.PtrToStructure<Win32.WINDOWPOS>(m.LParam);
                        wp.hwndInsertAfter = ComputeDesktopInsertAfter();
                        wp.flags &= ~Win32.SWP_NOZORDER;
                        Marshal.StructureToPtr(wp, m.LParam, false);
                        break;
                    }
                case Win32.WM_LBUTTONDOWN:
                    MouseDown?.Invoke(DecodeClientPoint(m.LParam), false);
                    return;
                case Win32.WM_RBUTTONDOWN:
                    MouseDown?.Invoke(DecodeClientPoint(m.LParam), true);
                    return;
                case Win32.WM_MOUSEMOVE:
                    MouseMove?.Invoke(DecodeClientPoint(m.LParam));
                    return;
                case Win32.WM_LBUTTONUP:
                    MouseUp?.Invoke(DecodeClientPoint(m.LParam), false);
                    return;
                case Win32.WM_RBUTTONUP:
                    MouseUp?.Invoke(DecodeClientPoint(m.LParam), true);
                    return;
                case Win32.WM_LBUTTONDBLCLK:
                    MouseDoubleClick?.Invoke(DecodeClientPoint(m.LParam));
                    return;
                case Win32.WM_MOUSEWHEEL:
                    {
                        short delta = unchecked((short)((m.WParam.ToInt64() >> 16) & 0xFFFF));
                        MouseWheel?.Invoke(delta);
                        return;
                    }
                case Win32.WM_KEYDOWN:
                    KeyDown?.Invoke((Keys)m.WParam.ToInt32());
                    return;
                case Win32.WM_SYSKEYDOWN:
                    {
                        Keys vk = (Keys)m.WParam.ToInt32();
                        if (vk != Keys.F4 && vk != Keys.Tab && vk != Keys.Escape)
                        {
                            KeyDown?.Invoke(vk | Keys.Alt);
                            return;
                        }
                        break;
                    }
                case Win32.WM_CHAR:
                    {
                        char ch = (char)m.WParam.ToInt32();
                        if (!char.IsControl(ch))
                        {
                            CharInput?.Invoke(ch);
                        }
                        return;
                    }
                case Win32.WM_CAPTURECHANGED:
                    CaptureLost?.Invoke();
                    break;
                case Win32.WM_DROPFILES:
                    HandleDropFiles(m.WParam);
                    return;
            }

            base.WndProc(ref m);
        }

        private void HandleDropFiles(IntPtr hDrop)
        {
            try
            {
                uint count = Win32.DragQueryFile(hDrop, 0xFFFFFFFF, null, 0);
                Win32.DragQueryPoint(hDrop, out var pt);
                var files = new List<string>((int)count);
                var sb = new StringBuilder(1024);
                for (uint i = 0; i < count; i++)
                {
                    sb.Clear();
                    uint len = Win32.DragQueryFile(hDrop, i, sb, (uint)sb.Capacity);
                    if (len > 0) files.Add(sb.ToString(0, (int)len));
                }
                if (files.Count > 0)
                {
                    FilesDropped?.Invoke([.. files], new Point(pt.X, pt.Y));
                }
            }
            finally
            {
                Win32.DragFinish(hDrop);
            }
        }

        private static Point DecodeClientPoint(IntPtr lParam)
        {
            long lp = lParam.ToInt64();
            int x = unchecked((short)(lp & 0xFFFF));
            int y = unchecked((short)((lp >> 16) & 0xFFFF));
            return new Point(x, y);
        }

        public void Dispose()
        {
            if (Handle != IntPtr.Zero)
            {
                DestroyHandle();
            }
        }
    }

    private const string SpriteHlsl = @"
struct VSIn {
    float2 pos : POSITION;
    float2 uv  : TEXCOORD0;
    float  a   : TEXCOORD1;
};
struct PSIn {
    float4 pos : SV_POSITION;
    float2 uv  : TEXCOORD0;
    float  a   : TEXCOORD1;
};
Texture2D tex0 : register(t0);
SamplerState samp0 : register(s0);

PSIn VSMain(VSIn input) {
    PSIn o;
    o.pos = float4(input.pos, 0.0, 1.0);
    o.uv = input.uv;
    o.a = input.a;
    return o;
}

float4 PSMain(PSIn input) : SV_TARGET {
    return tex0.Sample(samp0, input.uv) * input.a;
}
";

    private const string ColorHlsl = @"
struct VSIn {
    float2 pos : POSITION;
    float4 col : COLOR0;
};
struct PSIn {
    float4 pos : SV_POSITION;
    float4 col : COLOR0;
};

PSIn VSMain(VSIn input) {
    PSIn o;
    o.pos = float4(input.pos, 0.0, 1.0);
    o.col = input.col;
    return o;
}

float4 PSMain(PSIn input) : SV_TARGET {
    return input.col;
}
";

    private readonly object _gpuLock = new();
    private readonly InteractiveCanvasWindow _canvasWindow;
    private readonly IntPtr _overlayHwnd;
    private IntPtr _progmanHwnd;
    private int _width;
    private int _height;

    private ID3D11Device _device = null!;
    private ID3D11DeviceContext _context = null!;
    private IDXGIFactory2 _dxgiFactory = null!;
    private IDXGISwapChain1 _swapChain = null!;
    private ID3D11RenderTargetView _rtv = null!;
    private IDCompositionDevice _dcompDevice = null!;
    private IDCompositionTarget _dcompTarget = null!;
    private IDCompositionVisual _dcompVisual = null!;

    private ID3D11VertexShader _spriteVs = null!;
    private ID3D11PixelShader _spritePs = null!;
    private ID3D11InputLayout _spriteLayout = null!;
    private ID3D11Buffer _spriteVb = null!;

    private ID3D11VertexShader _colorVs = null!;
    private ID3D11PixelShader _colorPs = null!;
    private ID3D11InputLayout _colorLayout = null!;
    private ID3D11Buffer _colorVb = null!;

    private ID3D11BlendState _premultBlend = null!;
    private ID3D11RasterizerState _rasterState = null!;
    private ID3D11SamplerState _pointSampler = null!;
    private ID3D11SamplerState _linearSampler = null!;

    // Reusable GDI capture DIB
    private IntPtr _captureDc;
    private readonly object _captureLock = new();
    private IntPtr _captureDib;
    private IntPtr _captureOldObj;
    private IntPtr _captureBits;
    private int _captureW;
    private int _captureH;

    // Per-icon cached native GPU sprites
    private readonly List<AtlasPage> _atlasPages = new();
    private readonly Dictionary<string, CachedSprite> _sprites = new(StringComparer.OrdinalIgnoreCase);

    // Pre-allocated CPU scratch buffers for zero-GC batched rendering
    private readonly SpriteVertex[] _cpuVerts = new SpriteVertex[MaxBatchQuads * VertsPerQuad];
    private readonly BatchedDraw[] _cpuDraws = new BatchedDraw[MaxBatchQuads];
    private readonly ColorVertex[] _cpuColorVerts = new ColorVertex[MaxUiQuads * 5 * VertsPerQuad];
    private readonly UiBoxItem[] _singleBoxScratch = new UiBoxItem[1];

    private int _originLeft;
    private int _originTop;
    private long _lastRecoveryAttemptTick;
    private volatile bool _deviceLost;
    private volatile bool _overlayVisible;
    private bool _disposed;

    public bool PixelSnapPointSample { get; set; } = true;
    public event Action? DeviceRecovered;

    public IntPtr OverlayHandle => _overlayHwnd;
    public bool IsOverlayVisible => _overlayVisible;
    public bool HasCapture { get { lock (_gpuLock) return _sprites.Count > 0; } }
    public int CachedSpriteCount { get { lock (_gpuLock) return _sprites.Count; } }
    public string LastZOrderInfo => _canvasWindow.LastZOrderInfo;
    public int LastDrawQuadCount { get; private set; }
    public double LastGpuDrawMs { get; private set; }

    public event Action<Point, bool>? CanvasMouseDown
    {
        add => _canvasWindow.MouseDown += value;
        remove => _canvasWindow.MouseDown -= value;
    }
    public event Action<Point>? CanvasMouseMove
    {
        add => _canvasWindow.MouseMove += value;
        remove => _canvasWindow.MouseMove -= value;
    }
    public event Action<Point, bool>? CanvasMouseUp
    {
        add => _canvasWindow.MouseUp += value;
        remove => _canvasWindow.MouseUp -= value;
    }
    public event Action<Point>? CanvasMouseDoubleClick
    {
        add => _canvasWindow.MouseDoubleClick += value;
        remove => _canvasWindow.MouseDoubleClick -= value;
    }
    public event Action<int>? CanvasMouseWheel
    {
        add => _canvasWindow.MouseWheel += value;
        remove => _canvasWindow.MouseWheel -= value;
    }
    public event Action<Keys>? CanvasKeyDown
    {
        add => _canvasWindow.KeyDown += value;
        remove => _canvasWindow.KeyDown -= value;
    }
    public event Action<char>? CanvasCharInput
    {
        add => _canvasWindow.CharInput += value;
        remove => _canvasWindow.CharInput -= value;
    }
    public event Action? CanvasCaptureLost
    {
        add => _canvasWindow.CaptureLost += value;
        remove => _canvasWindow.CaptureLost -= value;
    }
    public event Action<string[], Point>? CanvasFilesDropped
    {
        add => _canvasWindow.FilesDropped += value;
        remove => _canvasWindow.FilesDropped -= value;
    }

    public DesktopGpuRenderer(int width, int height, IntPtr progmanHwnd = default, int originLeft = 0, int originTop = 0)
    {
        _width = Math.Max(320, width);
        _height = Math.Max(240, height);
        _originLeft = originLeft;
        _originTop = originTop;
        _progmanHwnd = progmanHwnd;

        _canvasWindow = new InteractiveCanvasWindow(_originLeft, _originTop, _width, _height, () => _progmanHwnd);
        _overlayHwnd = _canvasWindow.Handle;

        InitializeD3DAndDComp();

        DebugLogger.Log("GPU", $"Interactive D3D11+DComp Canvas initialized: {_width}x{_height} @ ({_originLeft},{_originTop}), hwnd=0x{_overlayHwnd.ToInt64():X}");
    }

    public IDisposable InstallMenuMessageHook(Func<int, IntPtr, IntPtr, (bool Handled, IntPtr Result)> hook) =>
        _canvasWindow.InstallMenuMessageHook(hook);

    public void UpdateProgmanHandle(IntPtr progmanHwnd) => _progmanHwnd = progmanHwnd;

    private void InitializeD3DAndDComp()
    {
        FeatureLevel[] levels =
        [
            FeatureLevel.Level_11_1,
            FeatureLevel.Level_11_0,
            FeatureLevel.Level_10_1,
            FeatureLevel.Level_10_0
        ];

        var hr = D3D11.D3D11CreateDevice(
            null,
            DriverType.Hardware,
            DeviceCreationFlags.BgraSupport,
            levels,
            out ID3D11Device? device,
            out FeatureLevel chosenLevel,
            out ID3D11DeviceContext? context);

        if (hr.Failure || device == null || context == null)
        {
            DebugLogger.Log("GPU", $"Hardware D3D11 failed (0x{hr.Code:X}), falling back to WARP...");
            D3D11.D3D11CreateDevice(
                null,
                DriverType.Warp,
                DeviceCreationFlags.BgraSupport,
                levels,
                out device,
                out chosenLevel,
                out context).CheckError();
        }

        _device = device!;
        _context = context!;

        using var dxgiDevice = _device.QueryInterface<IDXGIDevice>();
        using var adapter = dxgiDevice.GetAdapter();
        var adapterDesc = adapter.Description;
        string vendor = adapterDesc.VendorId switch
        {
            0x1002 => "AMD",
            0x10DE => "NVIDIA",
            0x8086 => "Intel",
            0x1414 => "Microsoft/WARP",
            _ => $"0x{adapterDesc.VendorId:X4}"
        };
        DebugLogger.Telemetry.GpuVendor = vendor;
        DebugLogger.Telemetry.GpuAdapterName = adapterDesc.Description;
        DebugLogger.Telemetry.GpuFeatureLevel = chosenLevel.ToString();
        _dxgiFactory = adapter.GetParent<IDXGIFactory2>();

        var swapDesc = new SwapChainDescription1
        {
            Width = (uint)_width,
            Height = (uint)_height,
            Format = Format.B8G8R8A8_UNorm,
            Stereo = false,
            SampleDescription = new SampleDescription(1, 0),
            BufferUsage = DxgiUsage.RenderTargetOutput,
            BufferCount = 2,
            Scaling = Scaling.Stretch,
            SwapEffect = SwapEffect.FlipSequential,
            AlphaMode = AlphaMode.Premultiplied
        };

        _swapChain = _dxgiFactory.CreateSwapChainForComposition(_device, swapDesc);
        RecreateBackBufferRtv();

        _dcompDevice = DComp.DCompositionCreateDevice<IDCompositionDevice>(dxgiDevice);
        _dcompDevice.CreateTargetForHwnd(_overlayHwnd, false, out _dcompTarget).CheckError();
        _dcompVisual = _dcompDevice.CreateVisual();
        _dcompVisual.SetContent(_swapChain);
        _dcompTarget.SetRoot(_dcompVisual);
        _dcompDevice.Commit();

        // Sprite shader
        var svs = Compiler.Compile(SpriteHlsl, "VSMain", "Sprite.hlsl", "vs_4_0");
        var sps = Compiler.Compile(SpriteHlsl, "PSMain", "Sprite.hlsl", "ps_4_0");
        _spriteVs = _device.CreateVertexShader(svs.Span);
        _spritePs = _device.CreatePixelShader(sps.Span);
        _spriteLayout = _device.CreateInputLayout(
        [
            new InputElementDescription("POSITION", 0, Format.R32G32_Float, 0, 0, InputClassification.PerVertexData, 0),
            new InputElementDescription("TEXCOORD", 0, Format.R32G32_Float, 8, 0, InputClassification.PerVertexData, 0),
            new InputElementDescription("TEXCOORD", 1, Format.R32_Float, 16, 0, InputClassification.PerVertexData, 0)
        ], svs.Span);

        _spriteVb = _device.CreateBuffer(new BufferDescription
        {
            ByteWidth = (uint)(MaxBatchQuads * VertsPerQuad * Marshal.SizeOf<SpriteVertex>()),
            Usage = D3D11Usage.Dynamic,
            BindFlags = BindFlags.VertexBuffer,
            CPUAccessFlags = CpuAccessFlags.Write
        });

        // Color UI quad shader (hover, selection, marquee)
        var cvs = Compiler.Compile(ColorHlsl, "VSMain", "Color.hlsl", "vs_4_0");
        var cps = Compiler.Compile(ColorHlsl, "PSMain", "Color.hlsl", "ps_4_0");
        _colorVs = _device.CreateVertexShader(cvs.Span);
        _colorPs = _device.CreatePixelShader(cps.Span);
        _colorLayout = _device.CreateInputLayout(
        [
            new InputElementDescription("POSITION", 0, Format.R32G32_Float, 0, 0, InputClassification.PerVertexData, 0),
            new InputElementDescription("COLOR", 0, Format.R32G32B32A32_Float, 8, 0, InputClassification.PerVertexData, 0)
        ], cvs.Span);

        _colorVb = _device.CreateBuffer(new BufferDescription
        {
            ByteWidth = (uint)(MaxUiQuads * 5 * VertsPerQuad * Marshal.SizeOf<ColorVertex>()),
            Usage = D3D11Usage.Dynamic,
            BindFlags = BindFlags.VertexBuffer,
            CPUAccessFlags = CpuAccessFlags.Write
        });

        var blendDesc = new BlendDescription { AlphaToCoverageEnable = false, IndependentBlendEnable = false };
        blendDesc.RenderTarget[0] = new RenderTargetBlendDescription
        {
            BlendEnable = true,
            SourceBlend = Blend.One,
            DestinationBlend = Blend.InverseSourceAlpha,
            BlendOperation = BlendOperation.Add,
            SourceBlendAlpha = Blend.One,
            DestinationBlendAlpha = Blend.InverseSourceAlpha,
            BlendOperationAlpha = BlendOperation.Add,
            RenderTargetWriteMask = ColorWriteEnable.All
        };
        _premultBlend = _device.CreateBlendState(blendDesc);

        _rasterState = _device.CreateRasterizerState(new RasterizerDescription
        {
            FillMode = FillMode.Solid,
            CullMode = CullMode.None,
            DepthClipEnable = false,
            ScissorEnable = false
        });

        _pointSampler = _device.CreateSamplerState(new SamplerDescription
        {
            Filter = Filter.MinMagMipPoint,
            AddressU = TextureAddressMode.Clamp,
            AddressV = TextureAddressMode.Clamp,
            AddressW = TextureAddressMode.Clamp
        });

        _linearSampler = _device.CreateSamplerState(new SamplerDescription
        {
            Filter = Filter.MinMagMipLinear,
            AddressU = TextureAddressMode.Clamp,
            AddressV = TextureAddressMode.Clamp,
            AddressW = TextureAddressMode.Clamp
        });

        _context.ClearRenderTargetView(_rtv, new Color4(0, 0, 0, 0));
        _swapChain.Present(0, PresentFlags.None);
        _dcompDevice.Commit();

        DebugLogger.Log("GPU", $"Adapter='{adapterDesc.Description}' [{vendor}], FeatureLevel={chosenLevel}");
    }

    private void RecreateBackBufferRtv()
    {
        _rtv?.Dispose();
        using var backBuffer = _swapChain.GetBuffer<ID3D11Texture2D>(0);
        _rtv = _device.CreateRenderTargetView(backBuffer);
    }

    private void DisposeD3DObjectsLocked()
    {
        foreach (var page in _atlasPages) page.Dispose();
        _atlasPages.Clear();
        _sprites.Clear();

        _linearSampler?.Dispose(); _linearSampler = null!;
        _pointSampler?.Dispose(); _pointSampler = null!;
        _rasterState?.Dispose(); _rasterState = null!;
        _premultBlend?.Dispose(); _premultBlend = null!;
        _colorVb?.Dispose(); _colorVb = null!;
        _colorLayout?.Dispose(); _colorLayout = null!;
        _colorPs?.Dispose(); _colorPs = null!;
        _colorVs?.Dispose(); _colorVs = null!;
        _spriteVb?.Dispose(); _spriteVb = null!;
        _spriteLayout?.Dispose(); _spriteLayout = null!;
        _spritePs?.Dispose(); _spritePs = null!;
        _spriteVs?.Dispose(); _spriteVs = null!;
        _dcompVisual?.Dispose(); _dcompVisual = null!;
        _dcompTarget?.Dispose(); _dcompTarget = null!;
        _dcompDevice?.Dispose(); _dcompDevice = null!;
        _rtv?.Dispose(); _rtv = null!;
        _swapChain?.Dispose(); _swapChain = null!;
        _dxgiFactory?.Dispose(); _dxgiFactory = null!;
        _context?.Dispose(); _context = null!;
        _device?.Dispose(); _device = null!;
    }

    private bool TryRecoverDeviceLocked()
    {
        long now = Environment.TickCount64;
        if (now - _lastRecoveryAttemptTick < 300) return false;
        _lastRecoveryAttemptTick = now;

        try
        {
            DebugLogger.Log("GPU", "Attempting D3D11 + DirectComposition recovery after device loss...");
            DisposeD3DObjectsLocked();
            InitializeD3DAndDComp();
            _deviceLost = false;
            DebugLogger.Log("GPU", "D3D11 + DirectComposition recovered successfully!");
            ThreadPool.QueueUserWorkItem(_ => DeviceRecovered?.Invoke());
            return true;
        }
        catch (Exception ex)
        {
            DebugLogger.Log("GPU", $"Device recovery failed: {ex.Message}");
            _deviceLost = true;
            return false;
        }
    }

    /// <summary>
    /// Computes canvas bounds that NEVER cover the taskbar and NEVER equal the full monitor rect.
    /// A borderless WS_POPUP matching the full monitor rect triggers Windows DWM's fullscreen heuristic,
    /// which demotes Shell_TrayWnd behind the canvas when the desktop is clicked (making taskbar unclickable!).
    /// </summary>
    public static (int Left, int Top, int Width, int Height) ComputeSafeCanvasBounds(DesktopHandles h)
    {
        int left = h.MonitorLeft;
        int top = h.MonitorTop;
        int w = h.ScreenWidth;
        int height = h.ScreenHeight;

        // Exclude taskbar area (and reserve 2px if taskbar is auto-hidden so rect != full monitor)
        if (h.TaskbarEdge == Win32.ABE_BOTTOM)
        {
            height = Math.Max(240, Math.Min(h.WorkBottom - h.MonitorTop, h.ScreenHeight - 2));
        }
        else if (h.TaskbarEdge == Win32.ABE_RIGHT)
        {
            w = Math.Max(320, Math.Min(h.WorkRight - h.MonitorLeft, h.ScreenWidth - 2));
        }
        else if (h.TaskbarEdge == Win32.ABE_TOP)
        {
            int cutTop = Math.Max(h.WorkTop, h.MonitorTop + 2);
            top = cutTop;
            height = Math.Max(240, (h.MonitorTop + h.ScreenHeight) - cutTop);
        }
        else if (h.TaskbarEdge == Win32.ABE_LEFT)
        {
            int cutLeft = Math.Max(h.WorkLeft, h.MonitorLeft + 2);
            left = cutLeft;
            w = Math.Max(320, (h.MonitorLeft + h.ScreenWidth) - cutLeft);
        }
        else
        {
            height = Math.Max(240, Math.Min(h.WorkHeight, h.ScreenHeight - 2));
        }

        return (left, top, w, height);
    }

    public void Resize(int width, int height, int originLeft = 0, int originTop = 0)
    {
        width = Math.Max(320, width);
        height = Math.Max(240, height);

        lock (_gpuLock)
        {
            if (_disposed) return;
            bool sizeChanged = width != _width || height != _height;
            bool posChanged = originLeft != _originLeft || originTop != _originTop;
            if (!sizeChanged && !posChanged) return;

            _width = width;
            _height = height;
            _originLeft = originLeft;
            _originTop = originTop;

            if (sizeChanged && !_deviceLost)
            {
                _context.ClearState();
                _rtv?.Dispose();
                _rtv = null!;
                _context.Flush();
                var res = _swapChain.ResizeBuffers(2, (uint)_width, (uint)_height, Format.B8G8R8A8_UNorm, SwapChainFlags.None);
                if (res.Failure)
                {
                    DebugLogger.Log("GPU", $"ResizeBuffers failed (0x{res.Code:X}), attempting device recovery...");
                    _deviceLost = true;
                    TryRecoverDeviceLocked();
                }
                else
                {
                    RecreateBackBufferRtv();
                }
            }

            Win32.SetWindowPos(_overlayHwnd, IntPtr.Zero, _originLeft, _originTop, _width, _height,
                Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE | Win32.SWP_ASYNCWINDOWPOS);

            DebugLogger.Log("GPU", $"Resized canvas swapchain to {_width}x{_height} @ ({_originLeft},{_originTop})");
        }
    }

    private void EnsureCaptureDib(int width, int height)
    {
        if (_captureDc != IntPtr.Zero && _captureDib != IntPtr.Zero && _captureBits != IntPtr.Zero &&
            _captureW == width && _captureH == height)
        {
            return; // Reuse existing DIB section (avoids 14MB VirtualAlloc each recapture)
        }

        ReleaseCaptureDib();

        var bmi = new Win32.BITMAPINFO();
        bmi.bmiHeader.biSize = (uint)Marshal.SizeOf<Win32.BITMAPINFOHEADER>();
        bmi.bmiHeader.biWidth = width;
        bmi.bmiHeader.biHeight = -height;
        bmi.bmiHeader.biPlanes = 1;
        bmi.bmiHeader.biBitCount = 32;

        _captureDc = Win32.CreateCompatibleDC(IntPtr.Zero);
        _captureDib = Win32.CreateDIBSection(_captureDc, ref bmi, 0, out _captureBits, IntPtr.Zero, 0);
        if (_captureDc == IntPtr.Zero || _captureDib == IntPtr.Zero || _captureBits == IntPtr.Zero)
        {
            ReleaseCaptureDib();
            _captureW = 0;
            _captureH = 0;
            return;
        }
        _captureOldObj = Win32.SelectObject(_captureDc, _captureDib);
        _captureW = width;
        _captureH = height;
    }

    public unsafe bool CaptureNativeDesktopLayer(
        IntPtr defViewHwnd,
        double viewportX,
        IReadOnlyList<IconCaptureItem> visibleIcons,
        bool isNativeDesktopVisible,
        int defViewWidth = 0,
        int defViewHeight = 0,
        int cropOffsetX = 0,
        int cropOffsetY = 0)
    {
        if (!isNativeDesktopVisible || !Win32.IsWindow(defViewHwnd)) return false;

        // _captureLock serializes GDI PrintWindow so render loop's _gpuLock is NEVER held during the slow PrintWindow call.
        lock (_captureLock)
        {
            int capBufW = defViewWidth > 0 ? defViewWidth : _width;
            int capBufH = defViewHeight > 0 ? defViewHeight : _height;
            capBufW = Math.Clamp(capBufW, _width, 8192);
            capBufH = Math.Clamp(capBufH, _height, 4096);

            var sw = Stopwatch.StartNew();
            EnsureCaptureDib(capBufW, capBufH);
            if (_captureBits == IntPtr.Zero) return false;

            // DefView alpha-blends antialiased text & drop shadows onto the DIB; clear previous pixels to prevent ghosting/doubled shadows.
            NativeMemory.Clear((void*)_captureBits, (nuint)capBufW * (nuint)capBufH * 4u);
            bool ok = Win32.PrintWindow(defViewHwnd, _captureDc, 0);
            Win32.GdiFlush();
            if (!ok)
            {
                DebugLogger.Log("GPU", "PrintWindow(SHELLDLL_DefView, 0) returned false.");
                return false;
            }

            uint rowPitch = (uint)(capBufW * 4);
            int updatedSprites = 0;
            int blankSkipped = 0;
            int maxPageUsed = 0;
            int totalSpritesAfter = 0;
            int atlasPagesAfter = 0;

            // Short _gpuLock section: GPU atlas upload only (~few ms). Clear stale sprite entries before resetting cursors
            // so overwritten atlas memory can never alias onto uncaptured/fallback sprites.
            lock (_gpuLock)
            {
                if (_disposed || _deviceLost) return false;
                _sprites.Clear();
                foreach (var page in _atlasPages) page.ResetCursor();

                foreach (var item in visibleIcons)
                {
                    int itemW = item.BoundsRight - item.BoundsLeft;
                    int itemH = item.BoundsBottom - item.BoundsTop;
                    if (itemW <= 0 || itemH <= 0) continue;

                    int bufL = item.BoundsLeft + cropOffsetX;
                    int bufT = item.BoundsTop + cropOffsetY;
                    int bufR = item.BoundsRight + cropOffsetX;
                    int bufB = item.BoundsBottom + cropOffsetY;

                    bool fullyInside =
                        item.BoundsLeft >= 0 &&
                        item.BoundsTop >= 0 &&
                        item.BoundsRight <= _width &&
                        item.BoundsBottom <= _height &&
                        bufL >= 0 && bufT >= 0 && bufR <= capBufW && bufB <= capBufH;

                    int capL = Math.Clamp(bufL, 0, capBufW);
                    int capT = Math.Clamp(bufT, 0, capBufH);
                    int capR = Math.Clamp(bufR, 0, capBufW);
                    int capB = Math.Clamp(bufB, 0, capBufH);

                    int capW = capR - capL;
                    int capH = capB - capT;
                    if (capW <= 4 || capH <= 4) continue;

                    if (!HasNonZeroAlpha(_captureBits, capBufW, capL, capT, capW, capH))
                    {
                        blankSkipped++;
                        continue;
                    }

                    IntPtr srcPtr = IntPtr.Add(_captureBits, (capT * capBufW + capL) * 4);
                    var sprite = AllocateOrReuseAtlasSpriteLocked(item.Key, capW, capH, forceNewSlot: true);
                    if (sprite.AtlasPage < 0) continue;
                    var dstBox = new Box(sprite.AtlasX, sprite.AtlasY, 0, sprite.AtlasX + capW, sprite.AtlasY + capH, 1);
                    _context.UpdateSubresource(_atlasPages[sprite.AtlasPage].Texture, 0, dstBox, srcPtr, rowPitch, rowPitch * (uint)capH);

                    if (sprite.AtlasPage > maxPageUsed) maxPageUsed = sprite.AtlasPage;
                    sprite.OffsetFromItemLeft = capL - bufL;
                    sprite.OffsetFromItemTop = capT - bufT;
                    sprite.ItemBoundsWidth = itemW;
                    sprite.ItemBoundsHeight = itemH;
                    sprite.WasFullyInsideOnCapture = fullyInside;
                    updatedSprites++;
                }

                // Trim unused trailing atlas textures so memory returns after bulk icon removals.
                while (_atlasPages.Count > Math.Max(1, maxPageUsed + 1))
                {
                    int lastIdx = _atlasPages.Count - 1;
                    _atlasPages[lastIdx].Dispose();
                    _atlasPages.RemoveAt(lastIdx);
                }
                totalSpritesAfter = _sprites.Count;
                atlasPagesAfter = _atlasPages.Count;
            }

            sw.Stop();
            DebugLogger.Log("GPU",
                $"Captured native layer @ vp={viewportX:F0} in {sw.Elapsed.TotalMilliseconds:F1}ms (sprites={updatedSprites}/{totalSpritesAfter}, atlasPages={atlasPagesAfter}{(blankSkipped > 0 ? $", blankSkipped={blankSkipped}" : "")})");
            return true;
        }
    }

    private CachedSprite AllocateOrReuseAtlasSpriteLocked(string key, int width, int height, bool forceNewSlot = false)
    {
        if (!_sprites.TryGetValue(key, out var sprite))
        {
            sprite = new CachedSprite { Key = key };
            _sprites[key] = sprite;
        }

        // Fast-path: reuse exact existing atlas slot when dimensions fit
        if (!forceNewSlot && sprite.AtlasPage >= 0 && sprite.AtlasPage < _atlasPages.Count &&
            width <= sprite.Width && height <= sprite.Height)
        {
            sprite.Width = width;
            sprite.Height = height;
            float inv = 1f / AtlasPage.Size;
            sprite.U0 = sprite.AtlasX * inv;
            sprite.V0 = sprite.AtlasY * inv;
            sprite.U1 = (sprite.AtlasX + width) * inv;
            sprite.V1 = (sprite.AtlasY + height) * inv;
            return sprite;
        }

        // Pack into first atlas page with space, or create a new overflow page
        int chosenPage = -1;
        int ax = 0, ay = 0;
        for (int p = 0; p < _atlasPages.Count; p++)
        {
            if (_atlasPages[p].TryAllocate(width, height, out ax, out ay))
            {
                chosenPage = p;
                break;
            }
        }

        if (chosenPage < 0)
        {
            // Never allocate a 16MB AtlasPage for an oversized sprite that cannot fit even an empty page.
            if (width + AtlasPage.Pad * 2 > AtlasPage.Size || height + AtlasPage.Pad * 2 > AtlasPage.Size)
            {
                sprite.AtlasPage = -1;
                return sprite;
            }
            var newPage = new AtlasPage(_device);
            _atlasPages.Add(newPage);
            chosenPage = _atlasPages.Count - 1;
            if (!newPage.TryAllocate(width, height, out ax, out ay))
            {
                sprite.AtlasPage = -1;
                return sprite;
            }
        }

        float invSize = 1f / AtlasPage.Size;
        sprite.AtlasPage = chosenPage;
        sprite.AtlasX = ax;
        sprite.AtlasY = ay;
        sprite.Width = width;
        sprite.Height = height;
        sprite.U0 = ax * invSize;
        sprite.V0 = ay * invSize;
        sprite.U1 = (ax + width) * invSize;
        sprite.V1 = (ay + height) * invSize;
        return sprite;
    }

    public unsafe void UploadSpriteBgra(string key, byte[] bgra, int width, int height)
    {
        if (bgra == null || bgra.Length < width * height * 4 || width <= 0 || height <= 0) return;

        lock (_gpuLock)
        {
            if (_disposed || _deviceLost) return;

            var sprite = AllocateOrReuseAtlasSpriteLocked(key, width, height);
            if (sprite.AtlasPage < 0) return;
            uint rowPitch = (uint)(width * 4);
            var dstBox = new Box(sprite.AtlasX, sprite.AtlasY, 0, sprite.AtlasX + width, sprite.AtlasY + height, 1);
            fixed (byte* p = bgra)
            {
                _context.UpdateSubresource(_atlasPages[sprite.AtlasPage].Texture, 0, dstBox, (IntPtr)p, rowPitch, rowPitch * (uint)height);
            }

            sprite.OffsetFromItemLeft = 0;
            sprite.OffsetFromItemTop = 0;
            sprite.ItemBoundsWidth = width;
            sprite.ItemBoundsHeight = height;
            sprite.WasFullyInsideOnCapture = true;
        }
    }

    public void RenameSpriteKey(string oldKey, string newKey)
    {
        if (string.IsNullOrEmpty(oldKey) || string.IsNullOrEmpty(newKey) ||
            string.Equals(oldKey, newKey, StringComparison.OrdinalIgnoreCase)) return;

        lock (_gpuLock)
        {
            if (_sprites.Remove(oldKey, out var sprite))
            {
                sprite.Key = newKey;
                _sprites[newKey] = sprite;
            }
        }
    }

    private static unsafe bool HasNonZeroAlpha(IntPtr bits, int stridePx, int left, int top, int width, int height)
    {
        byte* basePtr = (byte*)bits.ToPointer();
        for (int y = 0; y < height; y += 2)
        {
            byte* row = basePtr + ((top + y) * stridePx + left) * 4;
            for (int x = 0; x < width; x += 2)
            {
                if (row[x * 4 + 3] != 0) return true;
            }
        }
        return false;
    }

    public bool TryGetSprite(string key, out CachedSprite? sprite)
    {
        lock (_gpuLock)
        {
            return _sprites.TryGetValue(key, out sprite);
        }
    }

    public void ClearAllSprites()
    {
        lock (_gpuLock)
        {
            _sprites.Clear();
            foreach (var page in _atlasPages) page.ResetCursor();
            while (_atlasPages.Count > 1)
            {
                int lastIdx = _atlasPages.Count - 1;
                _atlasPages[lastIdx].Dispose();
                _atlasPages.RemoveAt(lastIdx);
            }
        }
    }

    public void PruneDeletedSprites(HashSet<string> liveKeys)
    {
        lock (_gpuLock)
        {
            List<string>? toRemove = null;
            foreach (var key in _sprites.Keys)
            {
                if (!liveKeys.Contains(key))
                {
                    toRemove ??= new List<string>();
                    toRemove.Add(key);
                }
            }
            if (toRemove == null) return;
            foreach (var key in toRemove)
            {
                _sprites.Remove(key);
            }
        }
    }

    public void ShowOverlay(IntPtr progmanHwnd)
    {
        if (!Win32.IsWindow(_overlayHwnd) || !Win32.IsWindow(progmanHwnd)) return;
        _progmanHwnd = progmanHwnd;

        IntPtr insertAfter = _canvasWindow.ComputeDesktopInsertAfter();
        Win32.SetWindowPos(
            _overlayHwnd,
            insertAfter,
            _originLeft, _originTop, _width, _height,
            Win32.SWP_NOACTIVATE | Win32.SWP_SHOWWINDOW);

        _overlayVisible = true;
    }

    public void HideOverlay()
    {
        if (!_overlayVisible && !Win32.IsWindowVisible(_overlayHwnd)) return;
        lock (_gpuLock)
        {
            if (!_disposed && !_deviceLost && _rtv != null)
            {
                _context.OMSetRenderTargets(_rtv);
                _context.ClearRenderTargetView(_rtv, new Color4(0, 0, 0, 0));
                _swapChain.Present(0, PresentFlags.None);
                _dcompDevice.Commit();
            }
        }
        Win32.ShowWindow(_overlayHwnd, Win32.SW_HIDE);
        _overlayVisible = false;
    }

    /// <summary>
    /// Renders one complete 320Hz GPU frame:
    /// 1) Selection / hover translucent boxes
    /// 2) All visible native icon sprites (integer-snapped viewport)
    /// 3) Optional floating drag-ghost sprites
    /// 4) Optional marquee selection rectangle
    /// </summary>
    private static bool IsDeviceLostHr(int hr) =>
        hr == unchecked((int)0x887A0005) || // DXGI_ERROR_DEVICE_REMOVED
        hr == unchecked((int)0x887A0006) || // DXGI_ERROR_DEVICE_HUNG
        hr == unchecked((int)0x887A0007) || // DXGI_ERROR_DEVICE_RESET
        hr == unchecked((int)0x887A0020);   // DXGI_ERROR_DRIVER_INTERNAL_ERROR

    public void RenderInteractiveFrame(
        double viewportX,
        VirtualSpaceEngine engine,
        IReadOnlyList<SpriteDrawItem> spriteItems,
        IReadOnlyList<UiBoxItem>? backdropBoxes = null,
        IReadOnlyList<SpriteDrawItem>? dragGhostItems = null,
        UiBoxItem? marqueeBox = null)
    {
        lock (_gpuLock)
        {
            if (_disposed) return;
            if (_deviceLost)
            {
                TryRecoverDeviceLocked();
                return;
            }

            try
            {
                long t0 = Stopwatch.GetTimestamp();
                double renderVp = PixelSnapPointSample ? Math.Round(viewportX) : viewportX;

                // Pipeline common state
                _context.OMSetRenderTargets(_rtv);
                _context.ClearRenderTargetView(_rtv, new Color4(0, 0, 0, 0));
                _context.RSSetViewport(new Viewport(0, 0, _width, _height, 0, 1));
                _context.RSSetState(_rasterState);
                _context.OMSetBlendState(_premultBlend);
                _context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);

                // Pass 1: Hover & Selection backdrop boxes
                if (backdropBoxes != null && backdropBoxes.Count > 0)
                {
                    DrawColorBoxes(backdropBoxes);
                }

                // Pass 2: Native icon sprites grouped by AtlasPage (true 1 DrawCall per atlas page) + floating drag ghosts on top
                int quadCount = 0;
                int pageCount = _atlasPages.Count;
                if (pageCount <= 1)
                {
                    for (int i = 0; i < spriteItems.Count && quadCount < MaxBatchQuads; i++)
                    {
                        var item = spriteItems[i];
                        var spr = item.Sprite;
                        if (spr.AtlasPage < 0 || spr.AtlasPage >= pageCount || spr.Width <= 0 || spr.Height <= 0) continue;

                        double sx = item.IsScreenSpace
                            ? item.VirtualLeft
                            : engine.VirtualToScreenX(item.VirtualLeft + spr.Width * 0.5, renderVp) - spr.Width * 0.5;

                        if (sx + spr.Width <= 0 || sx >= _width) continue;
                        PushSpriteQuad(spr, (float)sx, item.ScreenY, spr.Width, spr.Height, item.Alpha, ref quadCount);
                    }
                }
                else
                {
                    for (int p = 0; p < pageCount && quadCount < MaxBatchQuads; p++)
                    {
                        for (int i = 0; i < spriteItems.Count && quadCount < MaxBatchQuads; i++)
                        {
                            var item = spriteItems[i];
                            var spr = item.Sprite;
                            if (spr.AtlasPage != p || spr.Width <= 0 || spr.Height <= 0) continue;

                            double sx = item.IsScreenSpace
                                ? item.VirtualLeft
                                : engine.VirtualToScreenX(item.VirtualLeft + spr.Width * 0.5, renderVp) - spr.Width * 0.5;

                            if (sx + spr.Width <= 0 || sx >= _width) continue;
                            PushSpriteQuad(spr, (float)sx, item.ScreenY, spr.Width, spr.Height, item.Alpha, ref quadCount);
                        }
                    }
                }

                if (dragGhostItems != null)
                {
                    for (int i = 0; i < dragGhostItems.Count && quadCount < MaxBatchQuads; i++)
                    {
                        var item = dragGhostItems[i];
                        var spr = item.Sprite;
                        if (spr.AtlasPage < 0 || spr.AtlasPage >= pageCount || spr.Width <= 0 || spr.Height <= 0) continue;

                        float sx = (float)item.VirtualLeft;
                        if (sx + spr.Width <= 0 || sx >= _width) continue;
                        PushSpriteQuad(spr, sx, item.ScreenY, spr.Width, spr.Height, item.Alpha, ref quadCount);
                    }
                }

                if (quadCount > 0)
                {
                    _context.IASetInputLayout(_spriteLayout);
                    _context.VSSetShader(_spriteVs);
                    _context.PSSetShader(_spritePs);
                    _context.PSSetSampler(0, PixelSnapPointSample ? _pointSampler : _linearSampler);

                    int vertCount = quadCount * VertsPerQuad;
                    var mapped = _context.Map(_spriteVb, 0, MapMode.WriteDiscard, Vortice.Direct3D11.MapFlags.None);
                    unsafe
                    {
                        fixed (SpriteVertex* src = _cpuVerts)
                        {
                            Buffer.MemoryCopy(
                                src,
                                mapped.DataPointer.ToPointer(),
                                vertCount * sizeof(SpriteVertex),
                                vertCount * sizeof(SpriteVertex));
                        }
                    }
                    _context.Unmap(_spriteVb, 0);

                    uint stride = (uint)Marshal.SizeOf<SpriteVertex>();
                    _context.IASetVertexBuffer(0, _spriteVb, stride);

                    // Coalesce contiguous quads on the same atlas page into a single DrawCall!
                    int runStart = 0;
                    int runPage = _cpuDraws[0].AtlasPage;
                    int runCount = 1;
                    for (int i = 1; i < quadCount; i++)
                    {
                        int page = _cpuDraws[i].AtlasPage;
                        if (page == runPage)
                        {
                            runCount++;
                        }
                        else
                        {
                            _context.PSSetShaderResource(0, _atlasPages[runPage].Srv);
                            _context.Draw((uint)(runCount * VertsPerQuad), (uint)_cpuDraws[runStart].StartVertex);
                            runStart = i;
                            runPage = page;
                            runCount = 1;
                        }
                    }
                    _context.PSSetShaderResource(0, _atlasPages[runPage].Srv);
                    _context.Draw((uint)(runCount * VertsPerQuad), (uint)_cpuDraws[runStart].StartVertex);
                }

                // Pass 3: Marquee selection box on top of icons (zero-alloc scratch array)
                if (marqueeBox.HasValue)
                {
                    _singleBoxScratch[0] = marqueeBox.Value;
                    DrawColorBoxes(_singleBoxScratch);
                }

                var presentResult = _swapChain.Present(0, PresentFlags.None);
                if (presentResult.Failure)
                {
                    DebugLogger.Log("GPU", $"Present returned 0x{presentResult.Code:X} (vendor={DebugLogger.Telemetry.GpuVendor})");
                    if (IsDeviceLostHr(presentResult.Code))
                    {
                        _deviceLost = true;
                        TryRecoverDeviceLocked();
                    }
                    return;
                }
                _dcompDevice.Commit();

                LastDrawQuadCount = quadCount;
                LastGpuDrawMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            }
            catch (SharpGen.Runtime.SharpGenException ex) when (IsDeviceLostHr(ex.HResult))
            {
                DebugLogger.Log("GPU", $"D3D device lost during render (0x{ex.HResult:X}); scheduling recovery.");
                _deviceLost = true;
                TryRecoverDeviceLocked();
            }
            catch (Exception ex)
            {
                DebugLogger.Log("GPU", $"RenderInteractiveFrame error: {ex.Message}");
            }
        }
    }

    private void DrawColorBoxes(IReadOnlyList<UiBoxItem> boxes)
    {
        int vertCount = 0;
        int maxVerts = _cpuColorVerts.Length;

        for (int i = 0; i < boxes.Count && vertCount + 30 <= maxVerts; i++)
        {
            var b = boxes[i];
            if (b.W <= 0 || b.H <= 0) continue;

            if (b.FillPremult.W > 0.001f)
            {
                PushColorQuad(b.X, b.Y, b.W, b.H, b.FillPremult, ref vertCount);
            }

            if (b.BorderPremult.W > 0.001f && b.BorderThickness > 0f)
            {
                float t = b.BorderThickness;
                PushColorQuad(b.X, b.Y, b.W, t, b.BorderPremult, ref vertCount);                       // Top
                PushColorQuad(b.X, b.Y + b.H - t, b.W, t, b.BorderPremult, ref vertCount);             // Bottom
                PushColorQuad(b.X, b.Y + t, t, Math.Max(0, b.H - 2 * t), b.BorderPremult, ref vertCount);           // Left
                PushColorQuad(b.X + b.W - t, b.Y + t, t, Math.Max(0, b.H - 2 * t), b.BorderPremult, ref vertCount); // Right
            }
        }

        if (vertCount == 0) return;

        _context.IASetInputLayout(_colorLayout);
        _context.VSSetShader(_colorVs);
        _context.PSSetShader(_colorPs);

        var mapped = _context.Map(_colorVb, 0, MapMode.WriteDiscard, Vortice.Direct3D11.MapFlags.None);
        unsafe
        {
            fixed (ColorVertex* src = _cpuColorVerts)
            {
                Buffer.MemoryCopy(
                    src,
                    mapped.DataPointer.ToPointer(),
                    vertCount * sizeof(ColorVertex),
                    vertCount * sizeof(ColorVertex));
            }
        }
        _context.Unmap(_colorVb, 0);

        uint stride = (uint)Marshal.SizeOf<ColorVertex>();
        _context.IASetVertexBuffer(0, _colorVb, stride);
        _context.Draw((uint)vertCount, 0);
    }

    private void PushColorQuad(float x, float y, float w, float h, Vector4 col, ref int vertCount)
    {
        if (w <= 0 || h <= 0) return;
        float invW = 2f / _width;
        float invH = 2f / _height;
        float x0 = x * invW - 1f;
        float x1 = (x + w) * invW - 1f;
        float y0 = 1f - y * invH;
        float y1 = 1f - (y + h) * invH;

        _cpuColorVerts[vertCount++] = new ColorVertex { PosNdc = new Vector2(x0, y0), Color = col };
        _cpuColorVerts[vertCount++] = new ColorVertex { PosNdc = new Vector2(x1, y0), Color = col };
        _cpuColorVerts[vertCount++] = new ColorVertex { PosNdc = new Vector2(x0, y1), Color = col };
        _cpuColorVerts[vertCount++] = new ColorVertex { PosNdc = new Vector2(x1, y0), Color = col };
        _cpuColorVerts[vertCount++] = new ColorVertex { PosNdc = new Vector2(x1, y1), Color = col };
        _cpuColorVerts[vertCount++] = new ColorVertex { PosNdc = new Vector2(x0, y1), Color = col };
    }

    private void PushSpriteQuad(
        CachedSprite spr,
        float x, float y, float w, float h,
        float alpha,
        ref int quadCount)
    {
        float invW = 2f / _width;
        float invH = 2f / _height;

        float x0 = x * invW - 1f;
        float x1 = (x + w) * invW - 1f;
        float y0 = 1f - y * invH;
        float y1 = 1f - (y + h) * invH;

        int vBase = quadCount * VertsPerQuad;
        _cpuVerts[vBase + 0] = new SpriteVertex { PosNdc = new Vector2(x0, y0), Uv = new Vector2(spr.U0, spr.V0), Alpha = alpha };
        _cpuVerts[vBase + 1] = new SpriteVertex { PosNdc = new Vector2(x1, y0), Uv = new Vector2(spr.U1, spr.V0), Alpha = alpha };
        _cpuVerts[vBase + 2] = new SpriteVertex { PosNdc = new Vector2(x0, y1), Uv = new Vector2(spr.U0, spr.V1), Alpha = alpha };
        _cpuVerts[vBase + 3] = new SpriteVertex { PosNdc = new Vector2(x1, y0), Uv = new Vector2(spr.U1, spr.V0), Alpha = alpha };
        _cpuVerts[vBase + 4] = new SpriteVertex { PosNdc = new Vector2(x1, y1), Uv = new Vector2(spr.U1, spr.V1), Alpha = alpha };
        _cpuVerts[vBase + 5] = new SpriteVertex { PosNdc = new Vector2(x0, y1), Uv = new Vector2(spr.U0, spr.V1), Alpha = alpha };

        _cpuDraws[quadCount] = new BatchedDraw(spr.AtlasPage, vBase);
        quadCount++;
    }

    private void ReleaseCaptureDib()
    {
        if (_captureDc != IntPtr.Zero)
        {
            if (_captureOldObj != IntPtr.Zero)
            {
                Win32.SelectObject(_captureDc, _captureOldObj);
                _captureOldObj = IntPtr.Zero;
            }
            if (_captureDib != IntPtr.Zero)
            {
                Win32.DeleteObject(_captureDib);
                _captureDib = IntPtr.Zero;
            }
            Win32.DeleteDC(_captureDc);
            _captureDc = IntPtr.Zero;
            _captureBits = IntPtr.Zero;
        }
    }

    public void Dispose()
    {
        // Clear & hide overlay BEFORE marking _disposed and outside locks to avoid cross-thread ShowWindow deadlocks.
        try { HideOverlay(); } catch { }

        lock (_captureLock)
        {
            lock (_gpuLock)
            {
                if (_disposed) return;
                _disposed = true;
                DisposeD3DObjectsLocked();
                ReleaseCaptureDib();
            }
        }

        try { _canvasWindow.Dispose(); } catch { }
    }
}
