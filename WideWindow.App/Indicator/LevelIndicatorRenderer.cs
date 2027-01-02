using System.Numerics;
using System.Runtime.InteropServices;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DirectComposition;
using Vortice.DXGI;
using Vortice.Mathematics;
using WideWindow.Diagnostics;
using DxgiUsage = Vortice.DXGI.Usage;

namespace WideWindow.Indicator;

public readonly record struct IndicatorVisualStyle(
    Vector3 BeamColor,
    Vector3 CenterColor,
    float BeamWidthNorm,
    float Intensity,
    float Softness,
    float GrainAmount,
    bool ShowHairline,
    bool ShowCenterNotch,
    bool EnableHoverReveal,
    int Orientation = 0,   // 0 = horizontal bottom bar, 1 = vertical left edge, 2 = vertical right edge
    float VeilBoost = 1f,      // scales the full-length glass veil + hairline (1 = bottom bar default)
    bool UniformAlongTrack = false, // true = even light along the whole track (no spotlight bead)
    bool ShowRulerTicks = false,    // true = decorative per-screen ruler ticks tallest at center, tapering outward
    int RulerScreenCount = 4);

/// <summary>
/// Full-width Apple/Fluent-inspired "under-glass flashlight" horizon light renderer
/// (D3D11 + DXGI FlipSequential + DirectComposition).
/// Supports live real-time customization of beam color, center pearl tint, beam length,
/// upward glow height, brightness intensity, Gaussian softness, frosted grain, hairline,
/// center notch, and Fluent cursor Reveal sheen.
/// </summary>
public sealed class LevelIndicatorRenderer : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct IndicatorConstants
    {
        public Vector2 Resolution;
        public float DpiScale;
        public float Opacity;

        public Vector4 BarRect;       // x=trackLeft, y=seamYPx, z=trackWidth, w=beamMaxHeightPx

        public float BeadCenterU;
        public float BeadWidthU;
        public float CenterGlow;
        public float WrapAround;

        public float HoverBoost;
        public float HoverU;
        public float Intensity;
        public float Softness;

        public Vector3 BeamColor;
        public float GrainAmount;

        public Vector3 CenterColor;
        public float Flags;           // bit0=hairline, bit1=centerNotch, bit2=hoverReveal
        public Vector4 OrientPad;     // x = orientation (0 bottom, 1 left edge, 2 right edge), y = veil boost
    }

    private const string IndicatorHlsl = @"
cbuffer Params : register(b0) {
    float2 uRes;
    float  uDpi;
    float  uOpacity;

    float4 uBarRect;

    float  uBeadCenterU;
    float  uBeadWidthU;
    float  uCenterGlow;
    float  uWrapAround;

    float  uHoverBoost;
    float  uHoverU;
    float  uIntensity;
    float  uSoftness;

    float3 uBeamColor;
    float  uGrainAmount;

    float3 uCenterColor;
    float  uFlags;
    float4 uOrientPad;   // x = orientation: 0 bottom bar, 1 left edge, 2 right edge; y = veil boost
};

struct PSIn {
    float4 pos : SV_POSITION;
};

PSIn VSMain(uint vid : SV_VertexID) {
    // Clockwise fullscreen triangle: (-1,-1) -> (-1,3) -> (3,-1)
    float2 pos = float2((vid == 2) ? 3.0 : -1.0, (vid == 1) ? 3.0 : -1.0);
    PSIn o;
    o.pos = float4(pos, 0.0, 1.0);
    return o;
}

float glassGrain(float2 p) {
    float3 p3 = frac(float3(p.xyx) * 0.1031);
    p3 += dot(p3, p3.yzx + 33.33);
    return frac((p3.x + p3.y) * p3.z) - 0.5;
}

float wrapAbsDist(float u, float center, float wrap) {
    float d = abs(u - center);
    if (wrap > 0.5) {
        d = min(d, 1.0 - d);
    }
    return d;
}

float4 PSMain(PSIn input) : SV_TARGET {
    if (uOpacity <= 0.001) return float4(0.0, 0.0, 0.0, 0.0);

    int flags = (int)round(uFlags);
    bool showHairline = (flags & 1) != 0;
    bool showNotch    = (flags & 2) != 0;
    bool showReveal   = (flags & 4) != 0;
    bool showRuler    = (flags & 8) != 0;

    float2 px = input.pos.xy;
    float barLeft = uBarRect.x;
    float barW = max(1.0, uBarRect.z);
    float seamY = uBarRect.y;
    float beamMaxH = max(16.0, uBarRect.w);

    // Orientation-aware axes:
    //   horizontal (bottom bar): track runs along +x, light shines upward (-y) from the seam
    //   vertical   (edge strips): track runs along +y, light shines inward from the screen border seam
    int orient = (int)round(uOrientPad.x);
    float along = (orient == 0) ? px.x : px.y;
    float u = (along - barLeft) / barW;
    if (u < 0.0 || u > 1.0) return float4(0.0, 0.0, 0.0, 0.0);

    float up;
    if (orient == 0)      up = seamY - px.y;   // bottom bar: upward
    else if (orient == 1) up = px.x - seamY;   // left edge: rightward (inward)
    else                  up = seamY - px.x;   // right edge: leftward (inward)
    if (up < -4.0 * uDpi) return float4(0.0, 0.0, 0.0, 0.0);
    float upClamped = max(0.0, up);
    float upNorm = saturate(upClamped / beamMaxH);

    float bottomEdgeFade = smoothstep(-3.8 * uDpi, 0.8 * uDpi, up);
    float topZeroFade = pow(saturate(1.0 - upNorm), 1.65);

    // Subtle full-width horizon glass veil (airy, slightly more tactile on hover)
    float veilHeight = min(beamMaxH * 0.45, (18.0 + 10.0 * uHoverBoost) * uDpi);
    float veilFalloff = exp(-upClamped / max(1.0, veilHeight * 0.45)) * topZeroFade * bottomEdgeFade;
    float veilAlpha = showHairline ? (veilFalloff * (0.042 + 0.052 * uHoverBoost) * uOrientPad.y) : 0.0;
    float3 veilCol = lerp(float3(0.86, 0.92, 1.0), uCenterColor, 0.35);

    // Whisper-thin frosted hairline right at the seam across the whole track width
    float hairlineA = 0.0;
    if (showHairline) {
        float hairlineDist = abs(up - 0.5 * uDpi);
        float hairline = exp(-(hairlineDist * hairlineDist) / (0.85 * uDpi * uDpi));
        hairlineA = hairline * (0.14 + 0.16 * uHoverBoost) * uOrientPad.y;
    }

    // Uniform-along-track blend (0 = normal spotlight bead, 1 = even light along the whole track)
    float uniformK = saturate(uOrientPad.z);

    // Customizable compact flashlight beam profile
    float halfSpan = clamp(uBeadWidthU * 0.5, 0.008, 0.16);
    float soft = clamp(uSoftness, 0.45, 2.0);
    float du = wrapAbsDist(u, uBeadCenterU, uWrapAround);

    // Focused core spotlight with customizable Gaussian feather
    float coreDist = max(0.0, du - halfSpan * 0.45);
    float coreSigma = max(0.004, halfSpan * 0.68 * soft);
    float beamCoreX = exp(-(coreDist * coreDist) / (2.0 * coreSigma * coreSigma));
    beamCoreX = lerp(beamCoreX, 1.0, uniformK);

    // Compact diffused halo inside frosted glass
    float wideSigma = max(0.008, halfSpan * 1.25 * soft);
    float beamWideX = exp(-(du * du) / (2.0 * wideSigma * wideSigma));
    beamWideX = lerp(beamWideX, 1.0, uniformK);

    // Crisp bright inner pearl filament right on the glass seam
    float rimDist = max(0.0, du - halfSpan * 0.58);
    float rimSigma = max(0.003, halfSpan * 0.42 * soft);
    float rimX = exp(-(rimDist * rimDist) / (2.0 * rimSigma * rimSigma));
    rimX = lerp(rimX, 1.0, uniformK);

    // Subtle conic light fan (grows proportionally with glow height & softness).
    // Widening is tied to the glow depth / track length ratio so a shallow bottom bar and a deep vertical
    // edge strip both open up at the same visual cone angle (for the bottom bar this equals the old 0.016).
    float fanSigma = coreSigma + upNorm * (0.34 * (beamMaxH / barW) * soft);
    float fanDist = max(0.0, du - halfSpan * 0.35);
    float beamFanX = exp(-(fanDist * fanDist) / (2.0 * fanSigma * fanSigma));
    beamFanX = lerp(beamFanX, 1.0, uniformK);

    // Upward volumetric decay scales naturally with user's configured GlowHeight!
    float boost = uIntensity * (1.0 + 0.30 * uCenterGlow + 0.16 * uHoverBoost);
    float hScaleCore = beamMaxH * (0.30 + 0.12 * uCenterGlow + 0.06 * uHoverBoost);
    float hScaleWide = beamMaxH * (0.52 + 0.18 * uCenterGlow + 0.08 * uHoverBoost);

    float upCore = exp(-upClamped / max(1.0, hScaleCore)) * topZeroFade * bottomEdgeFade;
    float upWide = exp(-upClamped / max(1.0, hScaleWide)) * topZeroFade * bottomEdgeFade;

    float edgeLine = exp(-(abs(up - 0.6 * uDpi) * abs(up - 0.6 * uDpi)) / (1.35 * uDpi * uDpi)) * bottomEdgeFade;
    float edgeTight = exp(-(abs(up - 0.4 * uDpi) * abs(up - 0.4 * uDpi)) / (0.48 * uDpi * uDpi)) * bottomEdgeFade;

    // Color ramp: deep user tint -> bright user tint -> pearl center color
    float3 pearlWhite = uCenterColor;
    float3 iceCyan    = lerp(uBeamColor, uCenterColor, 0.25 + 0.35 * uCenterGlow);
    float3 mistBlue   = uBeamColor * lerp(0.82, 1.05, uCenterGlow);

    float lightWide = beamWideX * upWide * 0.28 * boost;
    float lightFan  = beamFanX  * upCore * 0.36 * boost;
    float lightCore = beamCoreX * edgeLine * 0.54 * boost;
    float lightRim  = rimX      * edgeTight * 0.90 * boost;

    // Center origin indicator notch
    float notchA = 0.0;
    if (showNotch) {
        float centerPxDist = abs(along - (barLeft + barW * 0.5));
        float notchX = exp(-(centerPxDist * centerPxDist) / (1.5 * uDpi * uDpi));
        float notchY = exp(-upClamped / ((6.5 + 8.0 * uCenterGlow) * uDpi)) * bottomEdgeFade * topZeroFade;
        notchA = notchX * notchY * (0.28 + 0.62 * uCenterGlow);
    }

    // Optional decorative ruler ticks (one major tick per screen, tallest at center, tapering toward both sides)
    float rulerA = 0.0;
    if (showRuler && orient == 0 && uOrientPad.w >= 2.0) {
        float segs = max(2.0, round(uOrientPad.w));
        // Place symmetric ticks at offsets k / segs around u = 0.5 (plus subtle half-step ticks)
        float relU = (u - 0.5) * segs;
        float majorFrac = abs(relU - round(relU));
        float majorPx = (majorFrac / segs) * barW;
        float distFromCenter = saturate(abs(u - 0.5) * 2.0); // 0 at center, 1 at far edges
        float taper = lerp(1.0, 0.24, pow(distFromCenter, 0.85));
        float tickH = (11.5 * taper + 4.0 * uHoverBoost * taper) * uDpi;
        float majorX = exp(-(majorPx * majorPx) / (1.35 * uDpi * uDpi));
        float majorY = exp(-upClamped / max(1.0, tickH)) * bottomEdgeFade * topZeroFade;
        // Slightly boost tick nearest the moving light bead
        float nearBead = exp(-(du * du) / (2.0 * 0.07 * 0.07));
        rulerA = majorX * majorY * (0.16 + 0.34 * taper + 0.28 * nearBead + 0.14 * uHoverBoost);
    }

    // Optional Fluent cursor Reveal light kiss while hovering
    float hoverLight = 0.0;
    if (showReveal && uHoverBoost > 0.01) {
        float hu = abs(u - uHoverU);
        float hX = exp(-(hu * hu) / (2.0 * 0.042 * 0.042));
        float hY = exp(-upClamped / (18.0 * uDpi)) * bottomEdgeFade * topZeroFade;
        hoverLight = hX * hY * uHoverBoost * 0.22;
    }

    // Etched frosted glass micro-grain (user tunable 0..0.25)
    float grain = glassGrain(px);
    float lightStrength = saturate(lightWide + lightFan + lightCore + veilAlpha);
    float grainMod = 1.0 + grain * (uGrainAmount * saturate(lightStrength * 2.2));

    float3 rgb = veilCol * veilAlpha + pearlWhite * hairlineA;
    float a = veilAlpha + hairlineA * (1.0 - veilAlpha);

    float3 scatterRgb = (mistBlue * lightWide + iceCyan * lightFan) * grainMod;
    float scatterA = saturate((lightWide * 0.72 + lightFan * 0.78) * grainMod);
    rgb = rgb * (1.0 - scatterA * 0.35) + scatterRgb;
    a = saturate(a + scatterA * (1.0 - a));

    float3 seamRgb = lerp(iceCyan, pearlWhite, 0.55) * lightCore + pearlWhite * lightRim;
    float seamA = saturate(lightCore * 0.75 + lightRim * 0.95);
    rgb = rgb * (1.0 - seamA * 0.35) + seamRgb;
    a = saturate(a + seamA * (1.0 - a));

    if (notchA > 0.001) {
        rgb += pearlWhite * notchA * 0.85;
        a = saturate(a + notchA * 0.65 * (1.0 - a));
    }

    if (rulerA > 0.001) {
        float3 rulerCol = lerp(uBeamColor, pearlWhite, 0.62);
        rgb += rulerCol * rulerA * 0.90;
        a = saturate(a + rulerA * 0.72 * (1.0 - a));
    }
    if (hoverLight > 0.001) {
        rgb += pearlWhite * hoverLight;
        a = saturate(a + hoverLight * 0.55 * (1.0 - a));
    }

    rgb = saturate(rgb * uOpacity);
    a = saturate(a * uOpacity);
    return float4(rgb, a);
}
";

    private readonly object _lock = new();
    private readonly IntPtr _hwnd;
    private int _width;
    private int _height;

    private ID3D11Device _device = null!;
    private ID3D11DeviceContext _context = null!;
    private IDXGISwapChain1 _swapChain = null!;
    private ID3D11RenderTargetView _rtv = null!;
    private IDCompositionDevice _dcompDevice = null!;
    private IDCompositionTarget _dcompTarget = null!;
    private IDCompositionVisual _dcompVisual = null!;

    private ID3D11VertexShader _vs = null!;
    private ID3D11PixelShader _ps = null!;
    private ID3D11Buffer _cb = null!;
    private ID3D11BlendState _blend = null!;
    private ID3D11RasterizerState _rasterState = null!;
    private bool _deviceLost;
    private bool _disposed;

    private static readonly Lazy<ReadOnlyMemory<byte>> CachedVsBytecode =
        new(() => Compiler.Compile(IndicatorHlsl, "VSMain", "Indicator.hlsl", "vs_4_0"));
    private static readonly Lazy<ReadOnlyMemory<byte>> CachedPsBytecode =
        new(() => Compiler.Compile(IndicatorHlsl, "PSMain", "Indicator.hlsl", "ps_4_0"));

    public static float SmoothOpacity(float t)
    {
        float c = Math.Clamp(t, 0f, 1f);
        return c * c * (3f - 2f * c);
    }

    public static Vector3 ParseHexColor(string? hex, Vector3 fallback)
    {
        if (string.IsNullOrWhiteSpace(hex)) return fallback;
        ReadOnlySpan<char> span = hex.AsSpan().Trim();
        if (span.Length > 0 && span[0] == '#') span = span[1..];
        if (span.Length == 6 &&
            int.TryParse(span[..2], System.Globalization.NumberStyles.HexNumber, null, out int r) &&
            int.TryParse(span.Slice(2, 2), System.Globalization.NumberStyles.HexNumber, null, out int g) &&
            int.TryParse(span.Slice(4, 2), System.Globalization.NumberStyles.HexNumber, null, out int b))
        {
            return new Vector3(r / 255f, g / 255f, b / 255f);
        }
        return fallback;
    }

    private static bool IsDeviceLostHr(int hr) =>
        hr == unchecked((int)0x887A0005) || // DXGI_ERROR_DEVICE_REMOVED
        hr == unchecked((int)0x887A0006) || // DXGI_ERROR_DEVICE_HUNG
        hr == unchecked((int)0x887A0007) || // DXGI_ERROR_DEVICE_RESET
        hr == unchecked((int)0x887A0020);   // DXGI_ERROR_DRIVER_INTERNAL_ERROR

    public LevelIndicatorRenderer(IntPtr hwnd, int width, int height)
    {
        _hwnd = hwnd;
        _width = Math.Max(64, width);
        _height = Math.Max(16, height);
        try
        {
            InitD3D();
        }
        catch
        {
            DisposeD3DObjectsLocked();
            throw;
        }
    }

    private void InitD3D()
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
            out _,
            out ID3D11DeviceContext? context);

        if (hr.Failure || device == null || context == null)
        {
            D3D11.D3D11CreateDevice(
                null,
                DriverType.Warp,
                DeviceCreationFlags.BgraSupport,
                levels,
                out device,
                out _,
                out context).CheckError();
        }

        _device = device!;
        _context = context!;

        using var dxgiDevice = _device.QueryInterface<IDXGIDevice>();
        using var adapter = dxgiDevice.GetAdapter();
        using var factory = adapter.GetParent<IDXGIFactory2>();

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

        _swapChain = factory.CreateSwapChainForComposition(_device, swapDesc);
        RecreateRtv();

        _dcompDevice = DComp.DCompositionCreateDevice<IDCompositionDevice>(dxgiDevice);
        _dcompDevice.CreateTargetForHwnd(_hwnd, true, out _dcompTarget).CheckError();
        _dcompVisual = _dcompDevice.CreateVisual();
        _dcompVisual.SetContent(_swapChain);
        _dcompTarget.SetRoot(_dcompVisual);
        _dcompDevice.Commit();

        _vs = _device.CreateVertexShader(CachedVsBytecode.Value.Span);
        _ps = _device.CreatePixelShader(CachedPsBytecode.Value.Span);

        _cb = _device.CreateBuffer(new BufferDescription
        {
            ByteWidth = (uint)Marshal.SizeOf<IndicatorConstants>(),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.ConstantBuffer
        });

        var blendDesc = new BlendDescription
        {
            AlphaToCoverageEnable = false,
            IndependentBlendEnable = false
        };
        blendDesc.RenderTarget[0] = new RenderTargetBlendDescription
        {
            BlendEnable = false,
            RenderTargetWriteMask = ColorWriteEnable.All
        };
        _blend = _device.CreateBlendState(blendDesc);

        _rasterState = _device.CreateRasterizerState(new RasterizerDescription
        {
            FillMode = FillMode.Solid,
            CullMode = CullMode.None,
            DepthClipEnable = false
        });
    }

    private void RecreateRtv()
    {
        _rtv?.Dispose();
        using var backBuffer = _swapChain.GetBuffer<ID3D11Texture2D>(0);
        _rtv = _device.CreateRenderTargetView(backBuffer);
    }

    private long _lastRecoveryTick;

    private void DisposeD3DObjectsLocked()
    {
        _rasterState?.Dispose(); _rasterState = null!;
        _blend?.Dispose(); _blend = null!;
        _cb?.Dispose(); _cb = null!;
        _ps?.Dispose(); _ps = null!;
        _vs?.Dispose(); _vs = null!;
        _dcompVisual?.Dispose(); _dcompVisual = null!;
        _dcompTarget?.Dispose(); _dcompTarget = null!;
        _dcompDevice?.Dispose(); _dcompDevice = null!;
        _rtv?.Dispose(); _rtv = null!;
        _swapChain?.Dispose(); _swapChain = null!;
        _context?.Dispose(); _context = null!;
        _device?.Dispose(); _device = null!;
    }

    private bool TryRecoverDeviceLocked()
    {
        long now = Environment.TickCount64;
        if (now - _lastRecoveryTick < 400) return false;
        _lastRecoveryTick = now;
        try
        {
            DisposeD3DObjectsLocked();
            InitD3D();
            _deviceLost = false;
            DebugLogger.Log("Indicator", "Recovered indicator D3D11+DComp device after GPU reset.");
            return true;
        }
        catch (Exception ex)
        {
            DebugLogger.Log("Indicator", $"Indicator recovery failed: {ex.Message}");
            _deviceLost = true;
            return false;
        }
    }

    public void Resize(int width, int height)
    {
        lock (_lock)
        {
            if (_disposed) return;
            width = Math.Max(64, width);
            height = Math.Max(16, height);
            if (width == _width && height == _height) return;

            _width = width;
            _height = height;
            if (_deviceLost)
            {
                TryRecoverDeviceLocked();
                return;
            }
            try
            {
                _context.ClearState();
                _rtv?.Dispose();
                _rtv = null!;
                var hr = _swapChain.ResizeBuffers(2, (uint)_width, (uint)_height, Format.B8G8R8A8_UNorm, SwapChainFlags.None);
                if (hr.Failure)
                {
                    _deviceLost = true;
                    TryRecoverDeviceLocked();
                    return;
                }
                RecreateRtv();
                _dcompDevice.Commit();
            }
            catch (Exception ex)
            {
                DebugLogger.Log("Indicator", $"Resize error: {ex.Message}");
                _deviceLost = true;
                TryRecoverDeviceLocked();
            }
        }
    }

    public void Render(
        float trackLeftPx,
        float seamYPx,
        float trackWidthPx,
        float beamMaxHeightPx,
        float dpiScale,
        float beadCenterU,
        float opacity,
        float centerGlow,
        bool wrapAround,
        float hoverBoost,
        float hoverU,
        in IndicatorVisualStyle style)
    {
        lock (_lock)
        {
            if (_disposed) return;
            if (_deviceLost && !TryRecoverDeviceLocked()) return;

            try
            {
                _context.OMSetRenderTargets(_rtv);
                _context.ClearRenderTargetView(_rtv, new Color4(0f, 0f, 0f, 0f));

                if (opacity > 0.001f)
                {
                    int flags = (style.ShowHairline ? 1 : 0) |
                                (style.ShowCenterNotch ? 2 : 0) |
                                (style.EnableHoverReveal ? 4 : 0) |
                                (style.ShowRulerTicks ? 8 : 0);

                    var constants = new IndicatorConstants
                    {
                        Resolution = new Vector2(_width, _height),
                        DpiScale = Math.Max(1f, dpiScale),
                        Opacity = Math.Clamp(opacity, 0f, 1f),
                        BarRect = new Vector4(trackLeftPx, seamYPx, trackWidthPx, beamMaxHeightPx),
                        BeadCenterU = beadCenterU,
                        BeadWidthU = style.BeamWidthNorm,
                        CenterGlow = Math.Clamp(centerGlow, 0f, 1f),
                        WrapAround = wrapAround ? 1f : 0f,
                        HoverBoost = Math.Clamp(hoverBoost, 0f, 1f),
                        HoverU = Math.Clamp(hoverU, 0f, 1f),
                        Intensity = style.Intensity,
                        Softness = style.Softness,
                        BeamColor = style.BeamColor,
                        GrainAmount = style.GrainAmount,
                        CenterColor = style.CenterColor,
                        Flags = flags,
                        OrientPad = new Vector4(style.Orientation, style.VeilBoost, style.UniformAlongTrack ? 1f : 0f, style.RulerScreenCount)
                    };

                    _context.UpdateSubresource(in constants, _cb);
                    _context.RSSetState(_rasterState);
                    _context.RSSetViewport(0, 0, _width, _height);
                    _context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
                    _context.IASetInputLayout(null);
                    _context.VSSetShader(_vs);
                    _context.PSSetShader(_ps);
                    _context.PSSetConstantBuffer(0, _cb);
                    _context.OMSetBlendState(_blend);
                    _context.Draw(3, 0);
                }

                var hr = _swapChain.Present(0, PresentFlags.None);
                if (hr.Failure)
                {
                    if (IsDeviceLostHr(hr.Code))
                    {
                        _deviceLost = true;
                        DebugLogger.Log("Indicator", $"GPU device lost/reset (0x{hr.Code:X}), attempting recovery.");
                        TryRecoverDeviceLocked();
                    }
                    return;
                }

                _dcompDevice.Commit();
            }
            catch (Exception ex)
            {
                _deviceLost = true;
                DebugLogger.Log("Indicator", $"Render error: {ex.Message}");
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            DisposeD3DObjectsLocked();
        }
    }
}
