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
    private const float CenterSnapNormThreshold = 0.025f;
    private const uint WmAppSyncClickThrough = Win32.WM_APP + 51;

    private sealed class IndicatorHostWindow : NativeWindow, IDisposable
    {
        private readonly Func<(int Left, int Top, int Right, int Bottom)> _interactiveRectProvider;
        private readonly Action _onSyncClickThrough;

        public event Action<int>? LeftClick;
        public event Action<int>? LeftDoubleClick;
        public event Action<int>? MouseWheel;
        public event Action<int>? MouseMoveX;

        public IndicatorHostWindow(
            int x, int y, int w, int h,
            Func<(int Left, int Top, int Right, int Bottom)> interactiveRectProvider,
            Action onSyncClickThrough)
        {
            _interactiveRectProvider = interactiveRectProvider;
            _onSyncClickThrough = onSyncClickThrough;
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
                case WmAppSyncClickThrough:
                    _onSyncClickThrough();
                    return;
                case Win32.WM_NCHITTEST:
                    {
                        // Upper upward-glow canvas (~180px), side margins, and auto-hide taskbar bottom 3px MUST stay click-through.
                        int screenX = unchecked((short)(m.LParam.ToInt64() & 0xFFFF));
                        int screenY = unchecked((short)((m.LParam.ToInt64() >> 16) & 0xFFFF));
                        var r = _interactiveRectProvider();
                        if (screenX < r.Left || screenX > r.Right || screenY < r.Top || screenY > r.Bottom)
                        {
                            m.Result = (IntPtr)Win32.HTTRANSPARENT;
                            return;
                        }
                        m.Result = (IntPtr)Win32.HTCLIENT;
                        return;
                    }
                case Win32.WM_SETCURSOR:
                    {
                        if ((m.LParam.ToInt64() & 0xFFFF) == Win32.HTCLIENT)
                        {
                            IntPtr hand = Win32.LoadCursor(IntPtr.Zero, (IntPtr)32649); // IDC_HAND
                            if (hand != IntPtr.Zero)
                            {
                                Win32.SetCursor(hand);
                                m.Result = (IntPtr)1;
                                return;
                            }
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
    private readonly AutoResetEvent _animWake = new(false);
    private readonly Thread _animThread;
    private readonly System.Threading.Timer _hoverTimer;

    private volatile IndicatorGeometry _geo;
    private int _desiredTransparent = 1;
    private volatile bool _isWindowShown;
    private volatile bool _pointerOnTrack;
    private int _hoverPolling;
    private float _hoverU = 0.5f;
    private long _hoverEnterTick;
    private long _lastActivityTick;
    private long _previewUntilTick;

    private float _opacity;
    private float _targetOpacity;
    private float _hoverBoost;
    private double _currentViewportX;
    private volatile bool _disposed;

    // Last rendered frame signature for skipping identical static frames (0 GPU work while hovering still).
    private bool _hasLastFrame;
    private float _lastOp, _lastBeadU, _lastCenterGlow, _lastHoverBoost, _lastHoverU;
    private bool _lastWrap;
    private IndicatorVisualStyle _lastStyle;
    private IndicatorGeometry? _lastGeo;

    public IntPtr Handle => _host.Handle;
    public bool IsVisibleForDebug => Volatile.Read(ref _opacity) > 0.02f;
    public float CurrentOpacity => Volatile.Read(ref _opacity);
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

        _geo = ComputeGeometrySnapshot();
        _host = new IndicatorHostWindow(
            _geo.WinLeft,
            _geo.WinTop,
            _geo.WinWidth,
            _geo.WinHeight,
            interactiveRectProvider: GetInteractiveTrackScreenRect,
            onSyncClickThrough: ApplyDesiredClickThroughOnHostThread);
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

        if (_host.Handle != IntPtr.Zero &&
            (prev.WinLeft != next.WinLeft || prev.WinTop != next.WinTop || prev.WinWidth != next.WinWidth || prev.WinHeight != next.WinHeight))
        {
            Win32.SetWindowPos(_host.Handle, Win32.HWND_TOP, next.WinLeft, next.WinTop, next.WinWidth, next.WinHeight,
                Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE | Win32.SWP_ASYNCWINDOWPOS);
            _renderer.Resize(next.WinWidth, next.WinHeight);
        }

        _geo = next;
        Interlocked.Exchange(ref _visualDirty, 1);
        UpdateHoverTimerState();
        WakeAnimator();
    }

    private (int Left, int Top, int Right, int Bottom) GetInteractiveTrackScreenRect()
    {
        var h = _handlesProvider();
        var g = _geo;
        int left = g.WinLeft + (int)g.TrackLeftPx;
        int right = g.WinLeft + (int)(g.TrackLeftPx + g.TrackWidthPx);
        int bandPx = Math.Max(4, (int)Math.Round(Math.Clamp(_settings.BottomHotzoneLogicalPx, 4, 16) * g.DpiScale));
        // Reserve bottom 3px when taskbar auto-hides on bottom edge so Windows taskbar reveal is never blocked.
        int bottom = (h.IsTaskbarAutoHide && h.TaskbarEdge == Win32.ABE_BOTTOM) ? (h.WorkBottom - 3) : h.WorkBottom;
        int top = bottom - bandPx;
        return (left, top, right, bottom);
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
        if (Volatile.Read(ref _opacity) > 0.001f || Volatile.Read(ref _targetOpacity) > 0.001f)
        {
            Interlocked.Exchange(ref _visualDirty, 1);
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
        Interlocked.Exchange(ref _visualDirty, 1);
        WakeAnimator();
    }

    private int _visualDirty = 1;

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
        int winH = Math.Min((int)Math.Round(FixedCanvasHeightLogicalPx * dpiScale), Math.Max(48, h.WorkHeight));
        int winW = Math.Max(320, h.WorkWidth);

        int winLeft = h.WorkLeft;
        int winTop = Math.Max(h.WorkTop, h.WorkBottom - winH);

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
            BeamColor: LevelIndicatorRenderer.ParseHexColor(_settings.IndicatorColorHex, new Vector3(0.40f, 0.80f, 1.00f)),
            CenterColor: LevelIndicatorRenderer.ParseHexColor(_settings.IndicatorCenterColorHex, new Vector3(0.93f, 0.98f, 1.00f)),
            BeamWidthNorm: (float)(Math.Clamp(_settings.IndicatorBeamWidthPercent, 2.0, 22.0) / 100.0),
            Intensity: (float)Math.Clamp(_settings.IndicatorIntensity, 0.35, 1.85),
            Softness: (float)Math.Clamp(_settings.IndicatorSoftness, 0.45, 2.0),
            GrainAmount: (float)Math.Clamp(_settings.IndicatorGrainAmount, 0.0, 0.25),
            ShowHairline: _settings.IndicatorShowHairline,
            ShowCenterNotch: _settings.IndicatorShowCenterNotch,
            EnableHoverReveal: _settings.IndicatorEnableHoverReveal,
            ShowRulerTicks: _settings.IndicatorShowRulerTicks,
            RulerScreenCount: Math.Max(2, _settings.ScreenMultiplier));
    }

    private void OnHoverPoll(object? _)
    {
        if (_disposed || Interlocked.CompareExchange(ref _hoverPolling, 1, 0) != 0) return;
        try
        {
            if (!_settings.Enabled || !_settings.EnableBottomIndicator || _sleepDetector.IsSleeping)
            {
                _pointerOnTrack = false;
                Volatile.Write(ref _hoverEnterTick, 0);
                if (Volatile.Read(ref _targetOpacity) > 0f)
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
            float curOp = Volatile.Read(ref _opacity);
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

                // Narrow interactive band matching BottomHotzoneLogicalPx (and respecting auto-hide bottom 3px clearance)
                if (curOp > 0.25f)
                {
                    var tr = GetInteractiveTrackScreenRect();
                    if (pt.X >= tr.Left && pt.X <= tr.Right && pt.Y >= tr.Top && pt.Y <= tr.Bottom)
                    {
                        inTrackHit = true;
                        float hu = Math.Clamp((pt.X - tr.Left) / Math.Max(1f, tr.Right - tr.Left), 0f, 1f);
                        if (MathF.Abs(hu - Volatile.Read(ref _hoverU)) > 0.002f)
                        {
                            Volatile.Write(ref _hoverU, hu);
                            Interlocked.Exchange(ref _visualDirty, 1);
                            WakeAnimator();
                        }
                    }
                }
            }

            // Only query foreground flyout class when bar is visible or cursor is in the bottom hotzone (skips ~99% Win32 calls at idle).
            if ((inHotzone || inTrackHit || curOp > 0.01f || Volatile.Read(ref _targetOpacity) > 0f) && IsSystemShellFlyoutForeground())
            {
                _pointerOnTrack = false;
                Volatile.Write(ref _hoverEnterTick, 0);
                if (Volatile.Read(ref _targetOpacity) > 0f)
                {
                    Volatile.Write(ref _targetOpacity, 0f);
                    WakeAnimator();
                }
                SetClickThrough(true);
                return;
            }

            bool prevOnTrack = _pointerOnTrack;
            _pointerOnTrack = inTrackHit;
            if (prevOnTrack != inTrackHit)
            {
                Interlocked.Exchange(ref _visualDirty, 1);
                WakeAnimator();
            }

            if (inHotzone || inTrackHit)
            {
                long enterTick = Volatile.Read(ref _hoverEnterTick);
                if (enterTick == 0)
                {
                    enterTick = now;
                    Volatile.Write(ref _hoverEnterTick, enterTick);
                }
                if (now - enterTick >= HoverDwellMs || curOp > 0.1f)
                {
                    Volatile.Write(ref _lastActivityTick, now);
                    if (Volatile.Read(ref _targetOpacity) < 1f)
                    {
                        Volatile.Write(ref _targetOpacity, 1f);
                        WakeAnimator();
                    }
                }
            }
            else
            {
                Volatile.Write(ref _hoverEnterTick, 0);
            }

            // Only disable click-through while cursor is actively hovering the visible indicator strip
            SetClickThrough(!(inTrackHit && curOp > 0.25f));

            // Auto fade out after idle delay (default 1.2s)
            bool previewing = now < Volatile.Read(ref _previewUntilTick);
            if (!inHotzone && !inTrackHit && !previewing && Volatile.Read(ref _targetOpacity) > 0f)
            {
                long idleMs = now - Volatile.Read(ref _lastActivityTick);
                if (idleMs >= _settings.IndicatorFadeDelayMs)
                {
                    Volatile.Write(ref _targetOpacity, 0f);
                    WakeAnimator();
                }
            }
        }
        finally
        {
            Interlocked.Exchange(ref _hoverPolling, 0);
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
        if (_host.Handle == IntPtr.Zero || _disposed) return;
        int nextVal = passThrough ? 1 : 0;
        if (Interlocked.Exchange(ref _desiredTransparent, nextVal) == nextVal) return;

        // Post to host window's own UI message queue so WS_EX_TRANSPARENT is always applied with the LATEST desired state
        // on the owning UI thread (prevents out-of-order overwrites and cross-thread SetWindowPos shutdown deadlocks).
        Win32.PostMessage(_host.Handle, WmAppSyncClickThrough, IntPtr.Zero, IntPtr.Zero);
    }

    private void ApplyDesiredClickThroughOnHostThread()
    {
        if (_disposed || _host.Handle == IntPtr.Zero) return;
        bool passThrough = Volatile.Read(ref _desiredTransparent) != 0;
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

    private void EnsureWindowShownOnUiOrDirect(bool show)
    {
        if (_host.Handle == IntPtr.Zero || _isWindowShown == show) return;
        _isWindowShown = show;
        if (show)
        {
            var g = _geo;
            // SWP_ASYNCWINDOWPOS prevents deadlocking with UI-thread Dispose().Join(2000).
            Win32.SetWindowPos(_host.Handle, new IntPtr(-1) /* HWND_TOPMOST */,
                g.WinLeft, g.WinTop, g.WinWidth, g.WinHeight,
                Win32.SWP_NOACTIVATE | Win32.SWP_SHOWWINDOW | Win32.SWP_ASYNCWINDOWPOS);
        }
        else
        {
            SetClickThrough(true);
            Win32.ShowWindowAsync(_host.Handle, Win32.SW_HIDE);
            _hasLastFrame = false;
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
            float targetOpNow = Volatile.Read(ref _targetOpacity);
            float opNow = Volatile.Read(ref _opacity);
            bool dirty = Volatile.Read(ref _visualDirty) != 0;
            bool hoverConverging = MathF.Abs(_hoverBoost - (_pointerOnTrack ? 1f : 0f)) > 0.005f;
            bool needsAnim = dirty || MathF.Abs(opNow - targetOpNow) > 0.002f ||
                             (opNow > 0.002f && (_engine.IsAnimating || hoverConverging));

            if (!needsAnim)
            {
                if (opNow <= 0.002f && _isWindowShown)
                {
                    var gIdle = _geo;
                    var emptyStyle = BuildCurrentStyle();
                    _renderer.Render(gIdle.TrackLeftPx, gIdle.SeamYPx, gIdle.TrackWidthPx, gIdle.BeamMaxHeightPx, gIdle.DpiScale, 0.5f, 0f, 0f, true, 0f, 0.5f, in emptyStyle);
                    EnsureWindowShownOnUiOrDirect(false);
                }
                // Sleep with 0% CPU wakeups until an event (activity/hover/preview/fade/geometry/dispose) wakes us.
                int waitMs = Timeout.Infinite;
                if (targetOpNow > 0.002f)
                {
                    // If previewing while hover timer might be paused (e.g. disabled settings preview), wake when preview ends.
                    long previewEnd = Volatile.Read(ref _previewUntilTick);
                    long now = Environment.TickCount64;
                    if (previewEnd > now)
                    {
                        waitMs = (int)Math.Clamp(previewEnd - now + 20, 20, 5000);
                    }
                    else if (previewEnd > 0 && (!_settings.Enabled || !_settings.EnableBottomIndicator || _sleepDetector.IsSleeping))
                    {
                        Volatile.Write(ref _previewUntilTick, 0);
                        Volatile.Write(ref _targetOpacity, 0f);
                        continue;
                    }
                }
                try { _animWake.WaitOne(waitMs); } catch (ObjectDisposedException) { break; }
                if (_disposed) break;
                lastSec = sw.Elapsed.TotalSeconds;
                continue;
            }

            if (Win32.DwmFlush() != 0) Thread.Sleep(8);
            if (_disposed) break;

            if (Volatile.Read(ref _targetOpacity) > 0.002f && !_isWindowShown)
            {
                EnsureWindowShownOnUiOrDirect(true);
            }

            double nowSec = sw.Elapsed.TotalSeconds;
            double dt = Math.Clamp(nowSec - lastSec, 0.0005, 0.05);
            lastSec = nowSec;

            // Refresh-rate-invariant wall-clock fade
            float targetOp = Volatile.Read(ref _targetOpacity);
            float op = Volatile.Read(ref _opacity);
            if (op < targetOp)
            {
                op = Math.Min(targetOp, op + (float)(dt / FadeInDurationSec));
            }
            else if (op > targetOp)
            {
                op = Math.Max(targetOp, op - (float)(dt / FadeOutDurationSec));
            }
            Volatile.Write(ref _opacity, op);

            float targetHover = _pointerOnTrack ? 1f : 0f;
            float hoverLerp = 1f - MathF.Exp(-(float)(dt * 14.0));
            _hoverBoost += (targetHover - _hoverBoost) * hoverLerp;
            if (MathF.Abs(_hoverBoost - targetHover) <= 0.003f) _hoverBoost = targetHover;

            // Symmetric smoothstep curve (no discontinuity when reversing mid-fade!)
            float easedOp = LevelIndicatorRenderer.SmoothOpacity(op);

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
            float hoverU = Volatile.Read(ref _hoverU);
            Interlocked.Exchange(ref _visualDirty, 0);

            bool sameAsLast = _hasLastFrame &&
                              ReferenceEquals(g, _lastGeo) &&
                              style == _lastStyle &&
                              wrap == _lastWrap &&
                              MathF.Abs(easedOp - _lastOp) < 0.0005f &&
                              MathF.Abs(beadCenterU - _lastBeadU) < 0.0002f &&
                              MathF.Abs(centerGlow - _lastCenterGlow) < 0.0005f &&
                              MathF.Abs(_hoverBoost - _lastHoverBoost) < 0.0005f &&
                              MathF.Abs(hoverU - _lastHoverU) < 0.0005f;

            if (!sameAsLast)
            {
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
                    hoverU,
                    in style);
                _hasLastFrame = true;
                _lastGeo = g;
                _lastStyle = style;
                _lastWrap = wrap;
                _lastOp = easedOp;
                _lastBeadU = beadCenterU;
                _lastCenterGlow = centerGlow;
                _lastHoverBoost = _hoverBoost;
                _lastHoverU = hoverU;
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeSignaled, 1) != 0) return;
        _disposed = true;
        try
        {
            using var timerDone = new ManualResetEvent(false);
            if (_hoverTimer.Dispose(timerDone))
            {
                timerDone.WaitOne(500);
            }
        }
        catch { }
        try { _animWake.Set(); } catch { }

        bool exited = false;
        try { exited = _animThread.Join(2000); } catch { }
        // Never dispose handles/resources while animation thread could still touch them.
        if (exited)
        {
            try { _animWake.Dispose(); } catch { }
            try { _renderer.Dispose(); } catch { }
        }
        try { _host.Dispose(); } catch { }
    }

    private int _disposeSignaled;
}
