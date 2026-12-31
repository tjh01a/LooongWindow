using System.Diagnostics;
using System.Numerics;
using WideWindow.Core;
using WideWindow.Desktop;
using WideWindow.Diagnostics;
using WideWindow.Input;
using WideWindow.Interop;

namespace WideWindow.Indicator;

/// <summary>
/// Stage 3 bottom "spirit-level glowing bead" indicator & jump bar.
/// - Completely invisible & WS_EX_TRANSPARENT at rest (0% CPU/GPU, zero taskbar interference).
/// - Smoothly fades in on taskbar-edge hover, wheel/hotkey scroll, or debug preview.
/// - Wall-clock animated via DwmFlush() so fade curves feel identical across 60Hz..320Hz+ monitors.
/// - Supports DoubleClick (default) or SingleClick jump-to-position & center origin snap.
/// </summary>
public sealed class LevelIndicatorWindow : IDisposable
{
    private const double FadeInDurationSec = 0.14;
    private const double FadeOutDurationSec = 0.28;
    private const int HoverDwellMs = 45;
    private const int FixedCanvasHeightLogicalPx = 172; // Fixed max height (140 glow + 24 lift + 8 pad) -> zero HWND move/resize jump!
    private const int InteractiveBandLogicalPx = 30;  // Only bottom 30px accepts click/double-click jumps (never blocks desktop above)
    private const float CenterSnapNormThreshold = 0.025f;

    private sealed class IndicatorHostWindow : NativeWindow, IDisposable
    {
        private readonly Func<int> _interactiveBandTopScreenProvider;

        public event Action<int>? LeftClick;
        public event Action<int>? LeftDoubleClick;
        public event Action<int>? MouseWheel;
        public event Action<int>? MouseMoveX;

        public IndicatorHostWindow(int x, int y, int w, int h, Func<int> interactiveBandTopScreenProvider)
        {
            _interactiveBandTopScreenProvider = interactiveBandTopScreenProvider;
            var cp = new CreateParams
            {
                Caption = "LooongWindow.LevelIndicator",
                Style = unchecked((int)Win32.WS_POPUP),
                ExStyle = unchecked((int)(
                    Win32.WS_EX_NOREDIRECTIONBITMAP |
                    Win32.WS_EX_TOOLWINDOW |
                    Win32.WS_EX_TOPMOST |
                    Win32.WS_EX_NOACTIVATE |
                    Win32.WS_EX_TRANSPARENT)),
                ClassStyle = Win32.CS_DBLCLKS,
                X = x,
                Y = y,
                Width = w,
                Height = h
            };
            CreateHandle(cp);
        }

        protected override void WndProc(ref Message m)
        {
            switch ((uint)m.Msg)
            {
                case Win32.WM_NCHITTEST:
                    {
                        // Upper upward-glow canvas (~180px) MUST remain 100% click-through ALWAYS!
                        // Only the bottom ~30dp strip directly above the taskbar accepts clicks/wheel!
                        int screenY = unchecked((short)((m.LParam.ToInt64() >> 16) & 0xFFFF));
                        if (screenY < _interactiveBandTopScreenProvider())
                        {
                            m.Result = (IntPtr)Win32.HTTRANSPARENT;
                            return;
                        }
                        m.Result = (IntPtr)Win32.HTCLIENT;
                        return;
                    }
                case Win32.WM_SETCURSOR:
                    {
                        IntPtr hand = Win32.LoadCursor(IntPtr.Zero, (IntPtr)32649); // IDC_HAND
                        if (hand != IntPtr.Zero)
                        {
                            Win32.SetCursor(hand);
                            m.Result = (IntPtr)1;
                            return;
                        }
                        break;
                    }
                case Win32.WM_MOUSEMOVE:
                    MouseMoveX?.Invoke(unchecked((short)(m.LParam.ToInt64() & 0xFFFF)));
                    return;
                case Win32.WM_LBUTTONDOWN:
                    LeftClick?.Invoke(unchecked((short)(m.LParam.ToInt64() & 0xFFFF)));
                    return;
                case Win32.WM_LBUTTONDBLCLK:
                    LeftDoubleClick?.Invoke(unchecked((short)(m.LParam.ToInt64() & 0xFFFF)));
                    return;
                case Win32.WM_MOUSEWHEEL:
                    MouseWheel?.Invoke(unchecked((short)((m.WParam.ToInt64() >> 16) & 0xFFFF)));
                    return;
            }
            base.WndProc(ref m);
        }

        public void Dispose()
        {
            if (Handle != IntPtr.Zero) DestroyHandle();
        }
    }

    private readonly AppSettings _settings;
    private readonly VirtualSpaceEngine _engine;
    private readonly SleepDetector _sleepDetector;
    private readonly Func<DesktopHandles> _handlesProvider;
    private readonly Action<int> _onWheelImpulse;
    private readonly Action<double> _onJumpToViewport;

    private sealed record IndicatorGeometry(
        int WinLeft,
        int WinTop,
        int WinWidth,
        int WinHeight,
        float TrackLeftPx,
        float TrackWidthPx,
        float SeamYPx,
        float BeamMaxHeightPx,
        float DpiScale);

    private readonly IndicatorHostWindow _host;
    private readonly LevelIndicatorRenderer _renderer;
    private readonly SynchronizationContext? _uiSyncContext;
    private readonly AutoResetEvent _animWake = new(false);
    private readonly Thread _animThread;
    private readonly System.Threading.Timer _hoverTimer;

    private volatile IndicatorGeometry _geo;
    private volatile bool _isTransparent = true;
    private volatile bool _isWindowShown;
    private volatile bool _pointerOnTrack;
    private float _hoverU = 0.5f;
    private long _hoverEnterTick;
    private long _lastActivityTick;
    private long _previewUntilTick;

    private float _opacity;
    private float _targetOpacity;
    private float _hoverBoost;
    private double _currentViewportX;
    private volatile bool _disposed;

    public IntPtr Handle => _host.Handle;
    public bool IsVisibleForDebug => _opacity > 0.02f;
    public float CurrentOpacity => _opacity;
    public bool IsPointerOnTrack => _pointerOnTrack;

    public LevelIndicatorWindow(
        AppSettings settings,
        VirtualSpaceEngine engine,
        SleepDetector sleepDetector,
        Func<DesktopHandles> handlesProvider,
        Action<int> onWheelImpulse,
        Action<double> onJumpToViewport)
    {
        _settings = settings;
        _engine = engine;
        _sleepDetector = sleepDetector;
        _handlesProvider = handlesProvider;
        _onWheelImpulse = onWheelImpulse;
        _onJumpToViewport = onJumpToViewport;

        _uiSyncContext = SynchronizationContext.Current;
        _geo = ComputeGeometrySnapshot();
        _host = new IndicatorHostWindow(
            _geo.WinLeft,
            _geo.WinTop,
            _geo.WinWidth,
            _geo.WinHeight,
            interactiveBandTopScreenProvider: () =>
            {
                var h = _handlesProvider();
                var g = _geo;
                return h.WorkBottom - (int)Math.Round(InteractiveBandLogicalPx * g.DpiScale);
            });
        _renderer = new LevelIndicatorRenderer(_host.Handle, _geo.WinWidth, _geo.WinHeight);

        _host.LeftClick += OnLeftClick;
        _host.LeftDoubleClick += OnLeftDoubleClick;
        _host.MouseWheel += delta =>
        {
            NotifyActivity();
            _onWheelImpulse(delta);
        };
        _host.MouseMoveX += x =>
        {
            var g = _geo;
            Volatile.Write(ref _hoverU, Math.Clamp((x - g.TrackLeftPx) / Math.Max(1f, g.TrackWidthPx), 0f, 1f));
            NotifyActivity();
        };

        _animThread = new Thread(AnimationLoop)
        {
            Name = "LooongWindow.LevelIndicator",
            IsBackground = true
        };
        _animThread.Start();

        // P2-3: 65ms idle poll & completely suspended during sleep/pause (0 wakes during games!)
        _hoverTimer = new System.Threading.Timer(OnHoverPoll, null, 65, 65);
        if (_sleepDetector.IsSleeping || !_settings.Enabled || !_settings.EnableBottomIndicator)
        {
            _hoverTimer.Change(Timeout.Infinite, Timeout.Infinite);
        }
    }

    public void UpdateGeometry()
    {
        if (_disposed) return;
        var prev = _geo;
        var next = ComputeGeometrySnapshot();
        _geo = next;

        if (_host.Handle != IntPtr.Zero &&
            (prev.WinLeft != next.WinLeft || prev.WinTop != next.WinTop || prev.WinWidth != next.WinWidth || prev.WinHeight != next.WinHeight))
        {
            Win32.SetWindowPos(_host.Handle, Win32.HWND_TOP, next.WinLeft, next.WinTop, next.WinWidth, next.WinHeight,
                Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE);
            _renderer.Resize(next.WinWidth, next.WinHeight);
        }

        UpdateHoverTimerState();
        WakeAnimator();
    }

    private void UpdateHoverTimerState()
    {
        if (_disposed) return;
        bool active = _settings.Enabled && _settings.EnableBottomIndicator && !_sleepDetector.IsSleeping;
        try
        {
            _hoverTimer.Change(active ? 65 : Timeout.Infinite, active ? 65 : Timeout.Infinite);
        }
        catch (ObjectDisposedException) { }
    }

    public void NotifyViewportChanged(double viewportX)
    {
        Volatile.Write(ref _currentViewportX, viewportX);
        if (_opacity > 0.001f || _targetOpacity > 0.001f)
        {
            WakeAnimator();
        }
    }

    public void NotifyActivity()
    {
        if (_disposed || !_settings.Enabled || !_settings.EnableBottomIndicator || _sleepDetector.IsSleeping) return;
        Volatile.Write(ref _lastActivityTick, Environment.TickCount64);
        Volatile.Write(ref _targetOpacity, 1f);
        // Never call SetWindowPos synchronously from WH_MOUSE_LL; AnimationLoop shows the window off-hook!
        WakeAnimator();
    }

    public void TriggerPreview(int durationMs = 2400)
    {
        if (_disposed) return;
        Volatile.Write(ref _previewUntilTick, Environment.TickCount64 + durationMs);
        Volatile.Write(ref _lastActivityTick, Environment.TickCount64);
        Volatile.Write(ref _targetOpacity, 1f);
        WakeAnimator();
    }

    public void HandleSleepStateChanged(bool isSleeping)
    {
        if (isSleeping)
        {
            _pointerOnTrack = false;
            _hoverEnterTick = 0;
            Volatile.Write(ref _previewUntilTick, 0);
            Volatile.Write(ref _targetOpacity, 0f);
            SetClickThrough(true);
            UpdateHoverTimerState();
            WakeAnimator();
        }
        else
        {
            UpdateHoverTimerState();
        }
    }

    private IndicatorGeometry ComputeGeometrySnapshot()
    {
        var h = _handlesProvider();
        float dpiScale = Math.Max(1f, h.Dpi / 96f);

        int glowHeightDp = Math.Clamp(_settings.IndicatorGlowHeightDp, 28, 140);
        int bottomLiftDp = Math.Clamp(_settings.IndicatorBottomLiftDp, 0, 24);
        int winH = (int)Math.Round(FixedCanvasHeightLogicalPx * dpiScale);
        int winW = Math.Max(320, h.WorkWidth);

        int winLeft = h.WorkLeft;
        int winTop = Math.Max(h.MonitorTop, h.WorkBottom - winH);

        float marginPx = (float)(winW * (Math.Clamp(_settings.IndicatorSideMarginPercent, 0.0, 30.0) / 100.0));
        float trackLeftPx = marginPx;
        float trackWidthPx = Math.Max(180f, winW - marginPx * 2f);
        float seamYPx = winH - bottomLiftDp * dpiScale;
        float beamMaxHeightPx = Math.Clamp(glowHeightDp * dpiScale, 20f, seamYPx - 2f * dpiScale);

        return new IndicatorGeometry(winLeft, winTop, winW, winH, trackLeftPx, trackWidthPx, seamYPx, beamMaxHeightPx, dpiScale);
    }

    private static bool IsSystemShellFlyoutForeground()
    {
        IntPtr fg = Win32.GetForegroundWindow();
        if (fg == IntPtr.Zero) return false;
        string cls = Win32.GetClassNameString(fg);
        return cls is "Windows.UI.Core.CoreWindow" or "XamlExplorerHostIslandWindow" or "TopLevelWindowForOverflowXamlIsland";
    }

    private IndicatorVisualStyle BuildCurrentStyle()
    {
        return new IndicatorVisualStyle(
            BeamColor: ParseHexColor(_settings.IndicatorColorHex, new Vector3(0.40f, 0.80f, 1.00f)),
            CenterColor: ParseHexColor(_settings.IndicatorCenterColorHex, new Vector3(0.93f, 0.98f, 1.00f)),
            BeamWidthNorm: (float)(Math.Clamp(_settings.IndicatorBeamWidthPercent, 2.0, 22.0) / 100.0),
            Intensity: (float)Math.Clamp(_settings.IndicatorIntensity, 0.35, 1.85),
            Softness: (float)Math.Clamp(_settings.IndicatorSoftness, 0.45, 2.0),
            GrainAmount: (float)Math.Clamp(_settings.IndicatorGrainAmount, 0.0, 0.25),
            ShowHairline: _settings.IndicatorShowHairline,
            ShowCenterNotch: _settings.IndicatorShowCenterNotch,
            EnableHoverReveal: _settings.IndicatorEnableHoverReveal);
    }

    private static Vector3 ParseHexColor(string? hex, Vector3 fallback)
    {
        if (string.IsNullOrWhiteSpace(hex)) return fallback;
        string s = hex.Trim().TrimStart('#');
        if (s.Length == 6 &&
            int.TryParse(s[..2], System.Globalization.NumberStyles.HexNumber, null, out int r) &&
            int.TryParse(s[2..4], System.Globalization.NumberStyles.HexNumber, null, out int g) &&
            int.TryParse(s[4..6], System.Globalization.NumberStyles.HexNumber, null, out int b))
        {
            return new Vector3(r / 255f, g / 255f, b / 255f);
        }
        return fallback;
    }

    private void OnHoverPoll(object? _)
    {
        if (_disposed) return;

        if (!_settings.Enabled || !_settings.EnableBottomIndicator || _sleepDetector.IsSleeping || IsSystemShellFlyoutForeground())
        {
            _pointerOnTrack = false;
            _hoverEnterTick = 0;
            if (_targetOpacity > 0f)
            {
                Volatile.Write(ref _targetOpacity, 0f);
                WakeAnimator();
            }
            SetClickThrough(true);
            return;
        }

        long now = Environment.TickCount64;
        var h = _handlesProvider();
        var g = _geo;
        bool inHotzone = false;
        bool inTrackHit = false;

        if (Win32.GetCursorPos(out var pt))
        {
            int hotzonePx = Math.Max(4, (int)Math.Round(_settings.BottomHotzoneLogicalPx * g.DpiScale));
            bool inY = (h.IsTaskbarAutoHide && h.TaskbarEdge == Win32.ABE_BOTTOM)
                ? (pt.Y >= h.WorkBottom - hotzonePx - 6 && pt.Y <= h.WorkBottom - 3)
                : (pt.Y >= h.WorkBottom - hotzonePx && pt.Y <= h.WorkBottom + 2);
            if (pt.X >= h.WorkLeft && pt.X <= h.WorkRight && inY)
            {
                inHotzone = true;
            }

            // Full-width interactive lower band (only bottom ~30px logical, strictly above WorkBottom!)
            if (_opacity > 0.25f)
            {
                int trackLeftScreen = g.WinLeft + (int)g.TrackLeftPx;
                int trackRightScreen = g.WinLeft + (int)(g.TrackLeftPx + g.TrackWidthPx);
                int trackTopScreen = h.WorkBottom - (int)Math.Round(InteractiveBandLogicalPx * g.DpiScale);
                int trackBottomScreen = h.WorkBottom;

                if (pt.X >= trackLeftScreen && pt.X <= trackRightScreen &&
                    pt.Y >= trackTopScreen && pt.Y <= trackBottomScreen)
                {
                    inTrackHit = true;
                    float hu = Math.Clamp((pt.X - trackLeftScreen) / Math.Max(1f, trackRightScreen - trackLeftScreen), 0f, 1f);
                    Volatile.Write(ref _hoverU, hu);
                }
            }
        }

        _pointerOnTrack = inTrackHit;

        if (inHotzone || inTrackHit)
        {
            if (_hoverEnterTick == 0) _hoverEnterTick = now;
            if (now - _hoverEnterTick >= HoverDwellMs || _opacity > 0.1f)
            {
                Volatile.Write(ref _lastActivityTick, now);
                if (_targetOpacity < 1f)
                {
                    Volatile.Write(ref _targetOpacity, 1f);
                    WakeAnimator();
                }
            }
        }
        else
        {
            _hoverEnterTick = 0;
        }

        // Only disable click-through while cursor is actively hovering the visible indicator strip
        SetClickThrough(!(inTrackHit && _opacity > 0.25f));

        // Auto fade out after idle delay (default 1.2s)
        bool previewing = now < Volatile.Read(ref _previewUntilTick);
        if (!inHotzone && !inTrackHit && !previewing && _targetOpacity > 0f)
        {
            long idleMs = now - Volatile.Read(ref _lastActivityTick);
            if (idleMs >= _settings.IndicatorFadeDelayMs)
            {
                Volatile.Write(ref _targetOpacity, 0f);
                WakeAnimator();
            }
        }
    }

    private void OnLeftClick(int clientX)
    {
        if (_settings.IndicatorJumpGesture == IndicatorJumpGesture.SingleClick)
        {
            JumpFromClientX(clientX);
        }
    }

    private void OnLeftDoubleClick(int clientX)
    {
        if (_settings.IndicatorJumpGesture == IndicatorJumpGesture.DoubleClick)
        {
            JumpFromClientX(clientX);
        }
    }

    private void JumpFromClientX(int clientX)
    {
        var g = _geo;
        float u = Math.Clamp((clientX - g.TrackLeftPx) / Math.Max(1f, g.TrackWidthPx), 0f, 1f);
        double totalW = _engine.TotalWidth;
        double targetVp = Math.Abs(u - 0.5f) <= CenterSnapNormThreshold
            ? 0.0
            : (u - 0.5) * totalW;

        NotifyActivity();
        DebugLogger.Log("Indicator", $"Jump gesture ({_settings.IndicatorJumpGesture}): u={u:F3} -> targetVp={targetVp:F0}");
        _onJumpToViewport(targetVp);
    }

    private void SetClickThrough(bool passThrough)
    {
        if (_isTransparent == passThrough || _host.Handle == IntPtr.Zero || _disposed) return;
        _isTransparent = passThrough;

        void Apply()
        {
            if (_disposed || _host.Handle == IntPtr.Zero) return;
            uint ex = Win32.GetWindowLong(_host.Handle, Win32.GWL_EXSTYLE);
            uint next = passThrough
                ? (ex | Win32.WS_EX_TRANSPARENT)
                : (ex & ~Win32.WS_EX_TRANSPARENT);
            if (next != ex)
            {
                Win32.SetWindowLong(_host.Handle, Win32.GWL_EXSTYLE, next);
                Win32.SetWindowPos(_host.Handle, IntPtr.Zero, 0, 0, 0, 0,
                    Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE | Win32.SWP_FRAMECHANGED);
            }
        }

        if (_uiSyncContext != null && SynchronizationContext.Current != _uiSyncContext)
        {
            _uiSyncContext.Post(_ => Apply(), null);
        }
        else
        {
            Apply();
        }
    }

    private void EnsureWindowShownOnUiOrDirect(bool show)
    {
        if (_host.Handle == IntPtr.Zero || _isWindowShown == show) return;
        _isWindowShown = show;
        if (show)
        {
            var g = _geo;
            Win32.SetWindowPos(_host.Handle, new IntPtr(-1) /* HWND_TOPMOST */,
                g.WinLeft, g.WinTop, g.WinWidth, g.WinHeight,
                Win32.SWP_NOACTIVATE | Win32.SWP_SHOWWINDOW);
        }
        else
        {
            SetClickThrough(true);
            Win32.ShowWindowAsync(_host.Handle, Win32.SW_HIDE);
        }
    }

    private void WakeAnimator()
    {
        if (_disposed) return;
        try
        {
            _animWake.Set();
        }
        catch (ObjectDisposedException)
        {
            // Ignore late WinEvent calls racing with shutdown disposal
        }
    }

    private void AnimationLoop()
    {
        var sw = Stopwatch.StartNew();
        double lastSec = sw.Elapsed.TotalSeconds;

        while (!_disposed)
        {
            bool needsAnim = Math.Abs(_opacity - _targetOpacity) > 0.002f ||
                             (_opacity > 0.002f && (_engine.IsAnimating || _pointerOnTrack || Math.Abs(_hoverBoost - (_pointerOnTrack ? 1f : 0f)) > 0.01f));

            if (!needsAnim)
            {
                if (_opacity <= 0.002f && _isWindowShown)
                {
                    var gIdle = _geo;
                    var emptyStyle = BuildCurrentStyle();
                    _renderer.Render(gIdle.TrackLeftPx, gIdle.SeamYPx, gIdle.TrackWidthPx, gIdle.BeamMaxHeightPx, gIdle.DpiScale, 0.5f, 0f, 0f, true, 0f, 0.5f, in emptyStyle);
                    EnsureWindowShownOnUiOrDirect(false);
                }
                _animWake.WaitOne(250);
                if (_disposed) break;
                lastSec = sw.Elapsed.TotalSeconds;
                continue;
            }

            if (Win32.DwmFlush() != 0) Thread.Sleep(8);
            if (_disposed) break;

            if (_targetOpacity > 0.002f && !_isWindowShown)
            {
                EnsureWindowShownOnUiOrDirect(true);
            }

            double nowSec = sw.Elapsed.TotalSeconds;
            double dt = Math.Clamp(nowSec - lastSec, 0.0005, 0.05);
            lastSec = nowSec;

            // Refresh-rate-invariant wall-clock fade
            float targetOp = Volatile.Read(ref _targetOpacity);
            if (_opacity < targetOp)
            {
                _opacity = Math.Min(targetOp, _opacity + (float)(dt / FadeInDurationSec));
            }
            else if (_opacity > targetOp)
            {
                _opacity = Math.Max(targetOp, _opacity - (float)(dt / FadeOutDurationSec));
            }

            float targetHover = _pointerOnTrack ? 1f : 0f;
            float hoverLerp = 1f - MathF.Exp(-(float)(dt * 14.0));
            _hoverBoost += (targetHover - _hoverBoost) * hoverLerp;

            // Smooth-step visual opacity curve
            float easedOp = targetOp > 0.5f
                ? (1f - MathF.Pow(1f - _opacity, 2.2f))
                : (_opacity * _opacity);

            double vp = Volatile.Read(ref _currentViewportX);
            double totalW = Math.Max(1.0, _engine.TotalWidth);
            double screenW = Math.Max(1.0, _engine.ScreenWidth);
            float beadWidthU = (float)(1.0 / Math.Max(2, _engine.ScreenMultiplier));
            bool wrap = _engine.BoundaryMode == BoundaryMode.WrapAround;

            float normPos = (float)(vp / totalW);
            float beadCenterU = 0.5f + normPos;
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

            // Center origin glow boost (brightens noticeably when bead approaches origin 0)
            double distFromOriginScreens = Math.Abs(vp) / screenW;
            float centerGlow = (float)Math.Clamp(1.0 - distFromOriginScreens / 0.14, 0.0, 1.0);
            centerGlow = centerGlow * centerGlow * (3f - 2f * centerGlow); // smoothstep

            var g = _geo;
            var style = BuildCurrentStyle();
            _renderer.Render(
                g.TrackLeftPx,
                g.SeamYPx,
                g.TrackWidthPx,
                g.BeamMaxHeightPx,
                g.DpiScale,
                beadCenterU,
                easedOp,
                centerGlow,
                wrap,
                _hoverBoost,
                Volatile.Read(ref _hoverU),
                in style);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _hoverTimer.Dispose();
        _animWake.Set();
        _animThread.Join(300);
        _animWake.Dispose();
        _renderer.Dispose();
        _host.Dispose();
    }
}
