using System.Diagnostics;
using System.Numerics;
using WideWindow.Core;
using WideWindow.Desktop;
using WideWindow.Diagnostics;
using WideWindow.Input;
using WideWindow.Interop;

namespace WideWindow.Indicator;

/// <summary>
/// Left/right screen-edge frosted-glass light strips — the bottom indicator's "under-glass horizon light"
/// re-used in a vertical orientation:
/// - Direction-driven: content moving right (wheel up) lights LEFT edge; content moving left (wheel down) lights RIGHT edge.
/// - Same D3D11/DirectComposition renderer + shader as the bottom spirit-level bar (LevelIndicatorRenderer with
///   Orientation 1/2): airy glass veil, hairline on the screen border, spotlight beam, diffused halo, conic fan,
///   frosted grain and centre notch.
/// - Calm envelope: each wheel notch starts a slow rise (FadeIn), stays lit while scrolling / for a hold time after
///   motion settles, then slowly fades out (FadeOut) — no per-notch flashing.
/// - Options: spotlight follows the loop position vertically (or stays fixed at the middle); or an even light
///   column along the whole edge (UniformAlongTrack).
/// - Each edge is a borderless, click-through, topmost DComp window; fully hidden (zero CPU/GPU) when idle or sleeping.
/// </summary>
public sealed class EdgeGlowWindow : IDisposable
{
    public static EdgeGlowWindow? Instance { get; private set; }

    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private const double ActivityVelThreshold = 25.0; // px/s of content motion that counts as "scrolling"

    private sealed class GlowHostWindow : NativeWindow, IDisposable
    {
        public GlowHostWindow(string name, int x, int y, int w, int h)
        {
            var cp = new CreateParams
            {
                Caption = name,
                Style = unchecked((int)Win32.WS_POPUP),
                ExStyle = unchecked((int)(Win32.WS_EX_NOREDIRECTIONBITMAP | Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_TOPMOST | Win32.WS_EX_NOACTIVATE | Win32.WS_EX_TRANSPARENT)),
                X = x,
                Y = y,
                Width = w,
                Height = h
            };
            CreateHandle(cp);
        }

        protected override void WndProc(ref Message m)
        {
            if ((uint)m.Msg == Win32.WM_NCHITTEST)
            {
                m.Result = (IntPtr)Win32.HTTRANSPARENT;
                return;
            }
            base.WndProc(ref m);
        }

        public void Dispose()
        {
            if (Handle != IntPtr.Zero) DestroyHandle();
        }
    }

    private sealed class SideState
    {
        public required bool IsRight { get; init; }
        public required GlowHostWindow Host { get; init; }
        public LevelIndicatorRenderer? Renderer { get; set; }
        public int LastSetX = int.MinValue, LastSetY, LastSetW = -1, LastSetH = -1;
        public bool IsShown;
        public int WinW, WinH;
        public float Opacity;
        public bool HasLastFrame;
        public float LastOp, LastBeadU, LastCenterGlow;
        public bool LastWrap;
        public IndicatorVisualStyle LastStyle;
    }

    private readonly AppSettings _settings;
    private readonly VirtualSpaceEngine _engine;
    private readonly SleepDetector _sleepDetector;
    private readonly Func<DesktopHandles> _handlesProvider;
    private readonly SideState _left;
    private readonly SideState _right;
    private readonly AutoResetEvent _wake = new(false);
    private readonly Thread _thread;
    private long _previewUntilTick;
    private int _previewLeft = 1;
    private int _pendingDirectionHint;
    private int _forceSuppressNextDelta;
    private volatile bool _disposed;
    private int _disposeSignaled;

    // Calm-envelope state (engine loop thread only)
    private long _holdUntilTick;
    private int _direction = 1; // +1 = content moving right => LEFT edge; -1 => RIGHT edge
    private double _lastVp;

    public EdgeGlowWindow(AppSettings settings, VirtualSpaceEngine engine, SleepDetector sleepDetector, Func<DesktopHandles> handlesProvider)
    {
        _settings = settings;
        _engine = engine;
        _sleepDetector = sleepDetector;
        _handlesProvider = handlesProvider;

        _left = new SideState { IsRight = false, Host = new GlowHostWindow("LooongWindow.EdgeGlowLeft", 0, 0, 200, 600) };
        _right = new SideState { IsRight = true, Host = new GlowHostWindow("LooongWindow.EdgeGlowRight", 0, 0, 200, 600) };
        foreach (var s in new[] { _left, _right })
        {
            try { s.Renderer = new LevelIndicatorRenderer(s.Host.Handle, 200, 600); }
            catch (Exception ex) { DebugLogger.Log("EdgeGlow", $"Renderer init failed: {ex.Message}"); }
        }

        _thread = new Thread(AnimationLoop) { Name = "LooongWindow.EdgeGlow", IsBackground = true, Priority = ThreadPriority.Normal };
        Instance = this;
        _thread.Start();
        DebugLogger.Log("EdgeGlow", "Edge glow strips initialized (reusing bottom indicator renderer, vertical orientation).");

#if DEBUG
        // Debug / tuning hook: LW_EDGE_PREVIEW=left|right[,ms] auto-plays the preview on startup.
        string? preview = Environment.GetEnvironmentVariable("LW_EDGE_PREVIEW");
        if (!string.IsNullOrWhiteSpace(preview))
        {
            string[] parts = preview.Split(',');
            int ms = parts.Length > 1 && int.TryParse(parts[1], out int m) ? m : 5000;
            TriggerPreview(!preview.StartsWith("right", StringComparison.OrdinalIgnoreCase), ms);
        }
#endif
    }
    public void TriggerPreview(bool left, int durationMs = 2200)
    {
        if (_disposed) return;
        Volatile.Write(ref _previewLeft, left ? 1 : 0);
        Volatile.Write(ref _previewUntilTick, Environment.TickCount64 + durationMs);
        WakeSafe();
    }

    public void NotifyActivity(int wheelDelta = 0)
    {
        if (_disposed || !_settings.Enabled || !_settings.EnableEdgeEffect || _sleepDetector.IsSleeping) return;
        if (wheelDelta != 0)
        {
            // Wheel up (delta > 0, non-inverted) scrolls viewport left => content moves right (+1 => LEFT edge).
            int dir = wheelDelta > 0 ? 1 : -1;
            if (_settings.InvertScroll) dir = -dir;
            Volatile.Write(ref _pendingDirectionHint, dir);
        }
        WakeSafe();
    }

    public void NotifyViewportChanged(double viewportX)
    {
        if (_disposed || !_settings.Enabled || !_settings.EnableEdgeEffect || _sleepDetector.IsSleeping) return;
        WakeSafe();
    }

    public void HandleSleepStateChanged(bool sleeping)
    {
        if (sleeping)
        {
            Volatile.Write(ref _previewUntilTick, 0);
            Volatile.Write(ref _forceSuppressNextDelta, 1);
        }
        WakeSafe();
    }

    public void HideImmediately()
    {
        Volatile.Write(ref _previewUntilTick, 0);
        Volatile.Write(ref _forceSuppressNextDelta, 1);
        WakeSafe();
    }

    public void RefreshGeometry()
    {
        WakeSafe();
    }

    private void WakeSafe()
    {
        if (_disposed) return;
        try { _wake.Set(); } catch (ObjectDisposedException) { }
    }

    private void AnimationLoop()
    {
        var sw = Stopwatch.StartNew();
        double lastSec = sw.Elapsed.TotalSeconds;
        _lastVp = _engine.CurrentViewportX;

        while (!_disposed)
        {
            try
            {
                var h = _handlesProvider();
                float dpiScale = Math.Max(1f, h.Dpi / 96f);
                int bandW = (int)Math.Round(Math.Clamp(_settings.EdgeGlowWidthDp, 80, 320) * dpiScale);
                int winH = Math.Max(200, h.WorkHeight);
                int winTop = h.WorkTop;
                int leftX = h.WorkLeft;
                int rightX = h.WorkRight - bandW;

                bool enabled = _settings.Enabled && _settings.EnableEdgeEffect && !_sleepDetector.IsSleeping;
                double dt = Math.Clamp(sw.Elapsed.TotalSeconds - lastSec, 0.0005, 0.05);
                lastSec = sw.Elapsed.TotalSeconds;
                long now = Environment.TickCount64;

                double contentVelX = -_engine.LastVelocityX;
                double vp = _engine.CurrentViewportX;
                double deltaVp = vp - _lastVp;
                _lastVp = vp;

                bool suppressDelta = Interlocked.Exchange(ref _forceSuppressNextDelta, 0) != 0;
                int dirHint = Interlocked.Exchange(ref _pendingDirectionHint, 0);
                bool moving = !suppressDelta && (Math.Abs(contentVelX) > ActivityVelThreshold || Math.Abs(deltaVp) > 0.01 || dirHint != 0);

                if (Math.Abs(contentVelX) > ActivityVelThreshold) _direction = contentVelX > 0 ? 1 : -1;
                else if (dirHint != 0) _direction = dirHint;
                else if (!suppressDelta && Math.Abs(deltaVp) > 0.01) _direction = deltaVp < 0 ? 1 : -1;

                if (enabled && moving)
                {
                    _holdUntilTick = now + Math.Clamp(_settings.EdgeGlowHoldMs, 0, 2500);
                }
                else if (!enabled || suppressDelta)
                {
                    _holdUntilTick = 0;
                }

                long previewUntil = Volatile.Read(ref _previewUntilTick);
                bool lit = enabled && now < _holdUntilTick;
                float targetL = lit && _direction > 0 ? 1f : 0f;
                float targetR = lit && _direction < 0 ? 1f : 0f;
                bool previewActive = enabled && now < previewUntil;
                if (previewActive)
                {
                    if (Volatile.Read(ref _previewLeft) != 0) targetL = Math.Max(targetL, 0.95f);
                    else targetR = Math.Max(targetR, 0.95f);
                }

                // Loop-position "bead" (same mapping as the bottom bar) unless fixed or uniform column.
                float beadCenterU = 0.5f;
                float centerGlow = 0f;
                bool wrap = _engine.BoundaryMode == BoundaryMode.WrapAround;
                if (_settings.EdgeGlowSpotFollowsLoop && !_settings.EdgeGlowUniformVertical)
                {
                    double totalW = Math.Max(1.0, _engine.TotalWidth);
                    double screenW = Math.Max(1.0, _engine.ScreenWidth);
                    float beadWidthU = (float)(1.0 / Math.Max(2, _engine.ScreenMultiplier));
                    float normPos = (float)(vp / totalW);
                    beadCenterU = 0.5f + normPos;
                    if (wrap)
                    {
                        beadCenterU %= 1.0f;
                        if (beadCenterU < 0f) beadCenterU += 1.0f;
                    }
                    else
                    {
                        float halfW = beadWidthU * 0.5f;
                        beadCenterU = Math.Clamp(beadCenterU, halfW, 1.0f - halfW);
                    }
                    double distFromOriginScreens = Math.Abs(vp) / screenW;
                    centerGlow = (float)Math.Clamp(1.0 - distFromOriginScreens / 0.14, 0.0, 1.0);
                    centerGlow = centerGlow * centerGlow * (3f - 2f * centerGlow);
                }

                float fadeInSec = Math.Clamp(_settings.EdgeGlowFadeInMs, 100, 2000) / 1000f;
                float fadeOutSec = Math.Clamp(_settings.EdgeGlowFadeOutMs, 200, 3000) / 1000f;

                PrepareSide(_left, targetL, leftX, winTop, bandW, winH, dpiScale, dt, fadeInSec, fadeOutSec, beadCenterU, centerGlow, wrap);
                PrepareSide(_right, targetR, rightX, winTop, bandW, winH, dpiScale, dt, fadeInSec, fadeOutSec, beadCenterU, centerGlow, wrap);

                bool opAnimating = MathF.Abs(_left.Opacity - targetL) > 0.002f || MathF.Abs(_right.Opacity - targetR) > 0.002f;
                bool anyVisible = _left.Opacity > 0.002f || _right.Opacity > 0.002f;
                bool beadAnimating = (enabled || previewActive) && anyVisible &&
                                     _engine.IsAnimating && _settings.EdgeGlowSpotFollowsLoop && !_settings.EdgeGlowUniformVertical;
                bool needsFrame = opAnimating || beadAnimating;

                if (!needsFrame)
                {
                    int waitMs = Timeout.Infinite;
                    long nextDeadline = long.MaxValue;
                    if (enabled && _holdUntilTick > now) nextDeadline = Math.Min(nextDeadline, _holdUntilTick);
                    if (previewActive && previewUntil > now) nextDeadline = Math.Min(nextDeadline, previewUntil);
                    if (nextDeadline < long.MaxValue)
                    {
                        waitMs = (int)Math.Clamp(nextDeadline - now + 4, 4, 5000);
                    }
                    try { _wake.WaitOne(waitMs); } catch (ObjectDisposedException) { break; }
                    if (_disposed) break;
                    lastSec = sw.Elapsed.TotalSeconds;
                    continue;
                }

                if (Win32.DwmFlush() != 0) Thread.Sleep(6);
                if (_disposed) break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                DebugLogger.Log("EdgeGlow", $"AnimationLoop error: {ex.Message}");
                Thread.Sleep(50);
            }
        }
    }

    private void PrepareSide(SideState s, float targetOpacity, int winX, int winY, int bandW, int winH, float dpiScale, double dt,
        float fadeInSec, float fadeOutSec, float beadCenterU, float centerGlow, bool wrap)
    {
        s.WinW = bandW; s.WinH = winH;

        if (s.Opacity < targetOpacity)
            s.Opacity = Math.Min(targetOpacity, s.Opacity + (float)dt / fadeInSec);
        else if (s.Opacity > targetOpacity)
            s.Opacity = Math.Max(targetOpacity, s.Opacity - (float)dt / fadeOutSec);
        if (s.Opacity < 0.003f && targetOpacity <= 0f) s.Opacity = 0f;

        if (s.Opacity <= 0f)
        {
            if (s.IsShown)
            {
                var emptyStyle = BuildStyle(s.IsRight);
                s.Renderer?.Render(0f, 0f, winH, bandW, dpiScale, 0.5f, 0f, 0f, wrap, 0f, 0.5f, in emptyStyle);
                Win32.ShowWindowAsync(s.Host.Handle, Win32.SW_HIDE);
                s.IsShown = false;
                s.HasLastFrame = false;
            }
            return;
        }

        // Symmetric smoothstep curve (zero brightness cliff when reversing mid-fade)
        float easedOp = LevelIndicatorRenderer.SmoothOpacity(s.Opacity);

        bool justResized = s.LastSetW != bandW || s.LastSetH != winH;
        if (justResized)
        {
            s.Renderer?.Resize(bandW, winH);
            s.HasLastFrame = false;
        }
        if (s.Host.Handle != IntPtr.Zero && (justResized || !s.IsShown || s.LastSetX != winX || s.LastSetY != winY))
        {
            // SWP_ASYNCWINDOWPOS prevents deadlocking with UI-thread Dispose().Join(2000).
            Win32.SetWindowPos(s.Host.Handle, HWND_TOPMOST, winX, winY, bandW, winH,
                Win32.SWP_NOACTIVATE | Win32.SWP_SHOWWINDOW | Win32.SWP_ASYNCWINDOWPOS);
            s.LastSetX = winX; s.LastSetY = winY; s.LastSetW = bandW; s.LastSetH = winH;
            s.IsShown = true;
            s.HasLastFrame = false;
        }

        var style = BuildStyle(s.IsRight);
        bool sameAsLast = s.HasLastFrame &&
                          style == s.LastStyle &&
                          wrap == s.LastWrap &&
                          MathF.Abs(easedOp - s.LastOp) < 0.0005f &&
                          MathF.Abs(beadCenterU - s.LastBeadU) < 0.0002f &&
                          MathF.Abs(centerGlow - s.LastCenterGlow) < 0.0005f;
        if (sameAsLast) return;

        // Vertical geometry: track along y (0..winH), seam on the physical screen border (window-local x), light extends inward.
        float seamX = s.IsRight ? bandW : 0f;
        s.Renderer?.Render(
            trackLeftPx: 0f,
            seamYPx: seamX,
            trackWidthPx: winH,
            beamMaxHeightPx: bandW,
            dpiScale: dpiScale,
            beadCenterU: beadCenterU,
            opacity: easedOp,
            centerGlow: centerGlow,
            wrapAround: wrap,
            hoverBoost: 0f,
            hoverU: 0.5f,
            in style);
        s.HasLastFrame = true;
        s.LastStyle = style;
        s.LastWrap = wrap;
        s.LastOp = easedOp;
        s.LastBeadU = beadCenterU;
        s.LastCenterGlow = centerGlow;
    }

    private IndicatorVisualStyle BuildStyle(bool isRight)
    {
        string hex = string.IsNullOrWhiteSpace(_settings.EdgeGlowColorHex) ? _settings.IndicatorColorHex : _settings.EdgeGlowColorHex;
        return new IndicatorVisualStyle(
            BeamColor: LevelIndicatorRenderer.ParseHexColor(hex, new Vector3(0.40f, 0.80f, 1.00f)),
            CenterColor: LevelIndicatorRenderer.ParseHexColor(_settings.IndicatorCenterColorHex, new Vector3(0.93f, 0.98f, 1.00f)),
            BeamWidthNorm: (float)(Math.Clamp(_settings.EdgeGlowBeamWidthPercent, 1.5, 20.0) / 100.0),
            Intensity: (float)Math.Clamp(_settings.EdgeGlowStrength * 1.25, 0.3, 1.9),
            Softness: (float)Math.Clamp(_settings.EdgeGlowBlurStrength, 0.45, 2.0),
            GrainAmount: (float)Math.Clamp(_settings.IndicatorGrainAmount, 0.0, 0.25),
            ShowHairline: _settings.IndicatorShowHairline,
            ShowCenterNotch: _settings.IndicatorShowCenterNotch,
            EnableHoverReveal: false,
            Orientation: isRight ? 2 : 1,
            VeilBoost: 2.2f,
            UniformAlongTrack: _settings.EdgeGlowUniformVertical);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeSignaled, 1) != 0) return;
        _disposed = true;
        if (ReferenceEquals(Instance, this)) Instance = null;
        try { _wake.Set(); } catch { }
        bool exited = false;
        try { exited = _thread.Join(2000); } catch { }
        foreach (var s in new[] { _left, _right })
        {
            if (exited) { try { s.Renderer?.Dispose(); } catch { } }
            try { s.Host.Dispose(); } catch { }
        }
        if (exited) { try { _wake.Dispose(); } catch { } }
    }
}
