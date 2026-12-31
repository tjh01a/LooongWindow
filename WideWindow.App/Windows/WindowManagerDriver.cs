using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using WideWindow.Core;
using WideWindow.Desktop;
using WideWindow.Diagnostics;
using WideWindow.Interop;

namespace WideWindow.Windows;

/// <summary>
/// Stage 2 Mode B Virtual Ultrawide Window Manager:
/// - Anchors real Win32 top-level windows & movable app floaters (WeChat floater, PiP, sticky notes)
///   to the same virtual ultrawide canvas as desktop icons.
/// - Excludes system shell, Wallpaper Engine, click-through hardware overlays (AMD Adrenalin, RTSS),
///   and non-activating HUD overlays.
/// - Moves all managed windows atomically via BeginDeferWindowPos/DeferWindowPos/EndDeferWindowPos
///   with UIPI-safe per-window SetWindowPos fallback.
/// - Supports edge-drag auto-scroll, open-new-app-in-current-view, Taskbar/Alt+Tab 260ms Ease-Out
///   focus glide, and 100% crash-safe pull-back recovery.
/// </summary>
public sealed class WindowManagerDriver : IDisposable
{
    private const int MinWindowSizePx = 48;
    private const int EdgeDragZonePx = 20;
    private const int EdgeDragDwellMs = 110;
    private const int EdgeDragImpulseIntervalMs = 55;
    private const int FocusGlideDurationMs = 260;
    private const int OffscreenMarginPx = 140;
    private const long StateCacheRefreshMs = 220;

    private static readonly HashSet<string> ExcludedClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman",
        "WorkerW",
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "Windows.UI.Core.CoreWindow",
        "EdgeUiInputTopWndClass",
        "DummyDWMListenerWindow",
        "MultitaskingViewFrame",
        "XamlExplorerHostIslandWindow",
        "TopLevelWindowForOverflowXamlIsland",
        "NotifyIconOverflowWindow",
        "TaskListThumbnailWnd",
        "ForegroundStaging",
        "Shell_Dim",
        "WPEDesktopDX11Window",
        "AMDDVROVERLAYWINDOWCLASS",
        "RTSSOverlayClass",
        "#32768",
        "tooltips_class32",
        "IME",
        "MSCTFIME UI",
        "SysShadow",
        "Tao Thread Event Target"
    };

    private static readonly HashSet<string> OverlayProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "amdow",
        "RTSS",
        "RTSSHooksLoader64",
        "MSIAfterburner",
        "PresentMon",
        "GameBarPresenceWriter"
    };

    private sealed class ManagedWindow
    {
        public IntPtr Hwnd { get; init; }
        public uint Pid { get; init; }
        public string ProcessName { get; init; } = string.Empty;
        public string ClassName { get; init; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public bool IsFloater { get; init; }
        public bool IsHeavyWinUi { get; init; }
        public int OrigX { get; set; }
        public int OrigY { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public double VirtualX { get; set; } // Virtual left edge
        public int LastAppliedX { get; set; }
        public int LastKnownY { get; set; }
        public long LastMoveTimestamp { get; set; }
        public long HeavyThrottleUntilTick { get; set; }
        public bool CachedMovable { get; set; } = true;
        public long LastStateCheckTick { get; set; }
    }

    private readonly object _lock = new();
    private readonly uint _ownPid = (uint)Environment.ProcessId;
    private readonly VirtualSpaceEngine _engine;
    private readonly AppSettings _settings;
    private readonly Func<DesktopHandles> _handlesProvider;

    private readonly Dictionary<IntPtr, ManagedWindow> _managed = new();
    private readonly HashSet<IntPtr> _uipiBlocked = new();
    private readonly Dictionary<IntPtr, string> _lastExcludedSample = new();
    private readonly Dictionary<uint, string> _procNameCache = new();

    private Win32.WinEventDelegate? _winEventProc;
    private IntPtr _moveSizeStartHook;
    private IntPtr _moveSizeEndHook;
    private IntPtr _minimizeStartHook;
    private IntPtr _minimizeEndHook;
    private IntPtr _objectShowHook;
    private IntPtr _objectDestroyHook;
    private IntPtr _objectUncloakedHook;

    private readonly System.Threading.Timer _edgeDragTimer;
    private readonly AutoResetEvent _moveWakeEvent = new(false);
    private readonly Thread _moveWorkerThread;
    private long _pendingViewportBits;
    private int _pendingForceAll;
    private int _hasPendingMove;
    private int _stateCheckCursor;
    private int _vsyncTick;
    private volatile int _lastVisibleMoveCount;

    private volatile IntPtr _draggingHwnd;
    private long _edgeDwellStartTick;
    private int _edgeDwellDir; // -1 left, +1 right, 0 none
    private long _lastEdgeImpulseTick;

    private volatile bool _modeBActive;
    private volatile bool _isApplyingBatch;
    private double _lastViewportX;
    private long _lastAutoSweepTick;
    private int _sweepQueued;
    private int _snapshotSaveQueued;
    private long _suppressFocusGlideUntilTick;
    private long _lastDeferFailLogTick;
    private bool _disposed;

    public bool IsModeBActive => _modeBActive;
    public int ManagedCount { get { lock (_lock) return _managed.Count; } }

    public WindowManagerDriver(
        VirtualSpaceEngine engine,
        AppSettings settings,
        Func<DesktopHandles> handlesProvider)
    {
        _engine = engine;
        _settings = settings;
        _handlesProvider = handlesProvider;

        _edgeDragTimer = new System.Threading.Timer(OnEdgeDragPoll, null, Timeout.Infinite, Timeout.Infinite);
        _moveWorkerThread = new Thread(WindowMoveWorkerLoop)
        {
            Name = "LooongWindow.WindowMoveWorker",
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal
        };
        _moveWorkerThread.Start();
    }

    /// <summary>
    /// Installs WinEvent hooks for edge-drag auto-scroll and new-window open-in-view.
    /// Must be called on the UI thread (requires message pump for WINEVENT_OUTOFCONTEXT).
    /// </summary>
    public void StartHooks()
    {
        if (_disposed || _winEventProc != null) return;

        _winEventProc = OnWinEvent;
        uint flags = Win32.WINEVENT_OUTOFCONTEXT | Win32.WINEVENT_SKIPOWNPROCESS;

        _moveSizeStartHook = Win32.SetWinEventHook(
            Win32.EVENT_SYSTEM_MOVESIZESTART, Win32.EVENT_SYSTEM_MOVESIZESTART,
            IntPtr.Zero, _winEventProc, 0, 0, flags);
        _moveSizeEndHook = Win32.SetWinEventHook(
            Win32.EVENT_SYSTEM_MOVESIZEEND, Win32.EVENT_SYSTEM_MOVESIZEEND,
            IntPtr.Zero, _winEventProc, 0, 0, flags);
        _minimizeStartHook = Win32.SetWinEventHook(
            Win32.EVENT_SYSTEM_MINIMIZESTART, Win32.EVENT_SYSTEM_MINIMIZESTART,
            IntPtr.Zero, _winEventProc, 0, 0, flags);
        _minimizeEndHook = Win32.SetWinEventHook(
            Win32.EVENT_SYSTEM_MINIMIZEEND, Win32.EVENT_SYSTEM_MINIMIZEEND,
            IntPtr.Zero, _winEventProc, 0, 0, flags);
        _objectShowHook = Win32.SetWinEventHook(
            Win32.EVENT_OBJECT_SHOW, Win32.EVENT_OBJECT_SHOW,
            IntPtr.Zero, _winEventProc, 0, 0, flags);
        _objectDestroyHook = Win32.SetWinEventHook(
            Win32.EVENT_OBJECT_DESTROY, Win32.EVENT_OBJECT_DESTROY,
            IntPtr.Zero, _winEventProc, 0, 0, flags);
        _objectUncloakedHook = Win32.SetWinEventHook(
            Win32.EVENT_OBJECT_UNCLOAKED, Win32.EVENT_OBJECT_UNCLOAKED,
            IntPtr.Zero, _winEventProc, 0, 0, flags);

        DebugLogger.Log("ModeB", "WinEvent hooks installed (MoveSizeStart/End, MinimizeStart, ObjectShow, ObjectDestroy).");
    }

    public void StopHooks()
    {
        _edgeDragTimer.Change(Timeout.Infinite, Timeout.Infinite);
        _draggingHwnd = IntPtr.Zero;

        if (_moveSizeStartHook != IntPtr.Zero) { Win32.UnhookWinEvent(_moveSizeStartHook); _moveSizeStartHook = IntPtr.Zero; }
        if (_moveSizeEndHook != IntPtr.Zero) { Win32.UnhookWinEvent(_moveSizeEndHook); _moveSizeEndHook = IntPtr.Zero; }
        if (_minimizeStartHook != IntPtr.Zero) { Win32.UnhookWinEvent(_minimizeStartHook); _minimizeStartHook = IntPtr.Zero; }
        if (_minimizeEndHook != IntPtr.Zero) { Win32.UnhookWinEvent(_minimizeEndHook); _minimizeEndHook = IntPtr.Zero; }
        if (_objectShowHook != IntPtr.Zero) { Win32.UnhookWinEvent(_objectShowHook); _objectShowHook = IntPtr.Zero; }
        if (_objectDestroyHook != IntPtr.Zero) { Win32.UnhookWinEvent(_objectDestroyHook); _objectDestroyHook = IntPtr.Zero; }
        if (_objectUncloakedHook != IntPtr.Zero) { Win32.UnhookWinEvent(_objectUncloakedHook); _objectUncloakedHook = IntPtr.Zero; }
        _winEventProc = null;
    }

    public void ActivateModeB(double currentViewportX)
    {
        if (_disposed) return;

        lock (_lock)
        {
            _lastViewportX = currentViewportX;
            _managed.Clear();
            _uipiBlocked.Clear();
            ScanAndAdoptWindowsLocked(currentViewportX);
            _modeBActive = true;
            SaveRecoverySnapshotLocked();
        }

        DebugLogger.Log("ModeB", $"Activated Mode B (managed={ManagedCount}, vp={currentViewportX:F0}).");
    }

    public void DeactivateModeBAndPullBack(string reason)
    {
        _modeBActive = false;
        _draggingHwnd = IntPtr.Zero;
        _edgeDragTimer.Change(Timeout.Infinite, Timeout.Infinite);

        int pulled = PullAllWindowsBackToSafeScreen(resetVirtualCoords: true);
        DebugLogger.Log("ModeB", $"Deactivated Mode B ({reason}) -> pulled {pulled} window(s) back to safe screen.");
    }

    public void RefreshManagedWindows()
    {
        if (!_modeBActive || _disposed) return;
        lock (_lock)
        {
            ScanAndAdoptWindowsLocked(_lastViewportX);
            SaveRecoverySnapshotLocked();
        }
    }

    /// <summary>
    /// Non-blocking latest-viewport mailbox called from the 320Hz DwmFlush animation thread.
    /// Phase-locked to AnimationLoop's VSync ticks (no second DwmFlush!) so icons & windows land in the same DWM frame.
    /// </summary>
    public void ApplyViewport(double viewportX, bool forceAll = false)
    {
        if (_disposed || !_modeBActive) return;

        Volatile.Write(ref _pendingViewportBits, BitConverter.DoubleToInt64Bits(viewportX));
        if (forceAll)
        {
            Volatile.Write(ref _pendingForceAll, 1);
            Volatile.Write(ref _hasPendingMove, 1);
            _moveWakeEvent.Set();
            return;
        }

        int tick = Interlocked.Increment(ref _vsyncTick);
        int refreshHz = Math.Max(60, _handlesProvider().RefreshRateHz);
        int hzLimit = _settings.WindowSyncHzLimit;
        int divisor;
        if (hzLimit == 0)
        {
            // AtomicDefer on the dedicated worker thread self-paces cleanly without ever queueing stale moves
            // into target app message queues, so 1:1 VSync wake keeps windows 100% locked to the global spring!
            divisor = _settings.WindowMoveMode == WindowMoveMode.DeferSync
                ? 1
                : (_lastVisibleMoveCount <= 3 ? 1 : Math.Max(1, (int)Math.Round(refreshHz / 160.0)));
        }
        else
        {
            divisor = Math.Max(1, (int)Math.Round(refreshHz / (double)hzLimit));
        }

        if (tick % divisor == 0)
        {
            Volatile.Write(ref _hasPendingMove, 1);
            _moveWakeEvent.Set();
        }
    }

    private void WindowMoveWorkerLoop()
    {
        while (!_disposed)
        {
            if (Volatile.Read(ref _hasPendingMove) == 0)
            {
                _moveWakeEvent.WaitOne(200);
                if (_disposed) break;
                if (Volatile.Read(ref _hasPendingMove) == 0) continue;
            }

            if (!_modeBActive)
            {
                Volatile.Write(ref _hasPendingMove, 0);
                continue;
            }

            // Always consume the LATEST viewportX immediately (already phase-locked by ApplyViewport VSync ticks!)
            Volatile.Write(ref _hasPendingMove, 0);
            bool forceAll = Interlocked.Exchange(ref _pendingForceAll, 0) == 1;
            double viewportX = BitConverter.Int64BitsToDouble(Volatile.Read(ref _pendingViewportBits));

            ExecuteViewportMove(viewportX, forceAll);
        }
    }

    private void ExecuteViewportMove(double viewportX, bool forceAll)
    {
        if (_disposed || !_modeBActive) return;

        var sw = Stopwatch.StartNew();
        int screenW = _handlesProvider().ScreenWidth;
        bool skipOffscreen = _settings.SkipOffscreenWindowsDuringScroll && !forceAll;
        int skippedOffscreen = 0;
        int skippedUnchanged = 0;

        var moves = new List<(ManagedWindow Win, int TargetX, int CurrentY)>();
        var stale = new List<IntPtr>();
        long nowTick = Environment.TickCount64;

        // Offload periodic adoption sweep onto ThreadPool (EnumWindows runs completely outside _lock!)
        if (nowTick - Volatile.Read(ref _lastAutoSweepTick) >= 500)
        {
            Volatile.Write(ref _lastAutoSweepTick, nowTick);
            if (forceAll)
            {
                ScanAndAdoptWindows(viewportX);
            }
            else if (Interlocked.CompareExchange(ref _sweepQueued, 1, 0) == 0)
            {
                double capturedVp = viewportX;
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    try
                    {
                        if (!_disposed && _modeBActive) ScanAndAdoptWindows(capturedVp);
                    }
                    finally
                    {
                        Interlocked.Exchange(ref _sweepQueued, 0);
                    }
                });
            }
        }

        lock (_lock)
        {
            _lastViewportX = viewportX;

            // Staggered state refresh: inspect at most 2 windows per tick during scroll to eliminate 2.8ms thundering-herd spikes!
            int checkedThisTick = 0;
            int totalManaged = _managed.Count;
            int startIdx = totalManaged > 0 ? (_stateCheckCursor++ % totalManaged) : 0;
            int idx = 0;

            foreach (var kv in _managed)
            {
                var w = kv.Value;
                bool inCheckSlot = forceAll || (checkedThisTick < 2 && ((idx - startIdx + totalManaged) % Math.Max(1, totalManaged)) < 2);
                idx++;

                if (w.Hwnd == _draggingHwnd || _uipiBlocked.Contains(w.Hwnd)) continue;

                if (inCheckSlot && (forceAll || nowTick - w.LastStateCheckTick >= StateCacheRefreshMs))
                {
                    checkedThisTick++;
                    w.LastStateCheckTick = nowTick;
                    if (!Win32.IsWindow(w.Hwnd))
                    {
                        stale.Add(w.Hwnd);
                        continue;
                    }

                    bool movable = Win32.IsWindowVisible(w.Hwnd) &&
                                   !Win32.IsIconic(w.Hwnd) &&
                                   !Win32.IsZoomed(w.Hwnd) &&
                                   !Win32.IsHungAppWindow(w.Hwnd) &&
                                   !IsCloaked(w.Hwnd);
                    w.CachedMovable = movable;

                    if (movable && Win32.GetWindowRect(w.Hwnd, out var rc))
                    {
                        if (rc.Width >= MinWindowSizePx && rc.Height >= MinWindowSizePx)
                        {
                            if (rc.Width != w.Width || rc.Height != w.Height)
                            {
                                double centerVirt = w.VirtualX + w.Width * 0.5;
                                w.Width = rc.Width;
                                w.Height = rc.Height;
                                w.VirtualX = centerVirt - rc.Width * 0.5;
                            }
                            w.LastKnownY = rc.Top;
                        }
                    }
                }

                if (!w.CachedMovable) continue;

                // Keep ALL normal windows moving in lockstep at the exact same Hz to eliminate relative trembling/judder!
                // Only throttle truly stalling WinUI 3 / Mica windows (>1.5ms SetWindowPos) to ~60Hz.
                if (!forceAll && w.IsHeavyWinUi && nowTick < w.HeavyThrottleUntilTick && w.LastMoveTimestamp != 0)
                {
                    if (Stopwatch.GetElapsedTime(w.LastMoveTimestamp).TotalMilliseconds < 15.5)
                    {
                        skippedUnchanged++;
                        continue;
                    }
                }

                double targetCenterScreenX = _engine.VirtualToScreenX(w.VirtualX + w.Width * 0.5, viewportX);
                int targetX = (int)Math.Round(targetCenterScreenX - w.Width * 0.5);

                if (targetX == w.LastAppliedX)
                {
                    skippedUnchanged++;
                    continue;
                }

                // Off-screen culling: skip moving windows that are completely outside [-margin, screenW + margin]
                // both before and after this frame.
                if (skipOffscreen)
                {
                    int oldLeft = w.LastAppliedX;
                    int oldRight = oldLeft + w.Width;
                    int newLeft = targetX;
                    int newRight = newLeft + w.Width;

                    bool oldVisible = oldRight > -OffscreenMarginPx && oldLeft < screenW + OffscreenMarginPx;
                    bool newVisible = newRight > -OffscreenMarginPx && newLeft < screenW + OffscreenMarginPx;
                    if (!oldVisible && !newVisible)
                    {
                        skippedOffscreen++;
                        continue;
                    }
                }

                moves.Add((w, targetX, w.LastKnownY));
            }

            foreach (var h in stale) _managed.Remove(h);
        }

        string slowestName = "-";
        double slowestMs = 0;

        if (moves.Count > 0)
        {
            _lastVisibleMoveCount = moves.Count;
            (slowestName, slowestMs) = ApplyBatchWindowMoves(moves, useAsync: _settings.WindowMoveMode == WindowMoveMode.AsyncSWP);
        }

        sw.Stop();
        var t = DebugLogger.Telemetry;
        t.LastWinWorkMs = sw.Elapsed.TotalMilliseconds;
        t.LastWinMovedCount = moves.Count;
        t.LastWinSkippedOffscreen = skippedOffscreen;
        t.LastWinSkippedUnchanged = skippedUnchanged;
        if (moves.Count > 0)
        {
            t.LastWinSlowestName = slowestName;
            t.LastWinSlowestMs = slowestMs;
        }
    }

    public void OnAnimationSettled(double viewportX)
    {
        if (!_modeBActive || _disposed) return;

        // One final exact sync so any culled off-screen windows settle cleanly at their true virtual coordinates
        ApplyViewport(viewportX, forceAll: true);

        // Save recovery snapshot off the render thread so disk I/O never causes an end-of-scroll hitch!
        if (Interlocked.CompareExchange(ref _snapshotSaveQueued, 1, 0) == 0)
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    lock (_lock)
                    {
                        if (_modeBActive) SaveRecoverySnapshotLocked();
                    }
                }
                finally
                {
                    Interlocked.Exchange(ref _snapshotSaveQueued, 0);
                }
            });
        }
    }

    public void HandleForegroundChanged(IntPtr fgHwnd)
    {
        if (!_modeBActive || _disposed || _draggingHwnd != IntPtr.Zero || _isApplyingBatch) return;
        if (fgHwnd == IntPtr.Zero || !Win32.IsWindow(fgHwnd)) return;

        Win32.GetWindowThreadProcessId(fgHwnd, out uint pid);
        if (pid == _ownPid) return;
        if (Win32.IsIconic(fgHwnd) || Win32.IsZoomed(fgHwnd) || IsCloaked(fgHwnd)) return;

        ManagedWindow? managed;
        double currentVp;
        lock (_lock)
        {
            if (!_managed.TryGetValue(fgHwnd, out managed))
            {
                // Newly focused window not yet managed -> check if eligible and adopt it!
                if (TryClassifyEligible(fgHwnd, out var info, out _))
                {
                    managed = info;
                    managed.VirtualX = _engine.ScreenToVirtualX(info.OrigX + info.Width * 0.5) - info.Width * 0.5;
                    _managed[fgHwnd] = managed;
                    SaveRecoverySnapshotLocked();
                }
                return;
            }
            currentVp = _lastViewportX;
        }

        if (!Win32.GetWindowRect(fgHwnd, out var rc)) return;
        if (rc.Left <= -30000 || rc.Top <= -30000 || rc.Width < MinWindowSizePx || rc.Height < MinWindowSizePx) return;
        lock (_lock)
        {
            managed.CachedMovable = true;
            managed.LastStateCheckTick = Environment.TickCount64;
        }
        var h = _handlesProvider();
        int screenW = h.ScreenWidth;

        // Calculate visible horizontal overlap with physical primary monitor [0, screenW]
        int visLeft = Math.Max(0, rc.Left);
        int visRight = Math.Min(screenW, rc.Right);
        int visW = Math.Max(0, visRight - visLeft);
        int winW = Math.Max(1, rc.Width);
        int centerX = rc.Left + winW / 2;

        bool mostlyOffScreen = visW < Math.Min(winW * 0.45, 220) || centerX < 0 || centerX > screenW;
        if (!mostlyOffScreen) return;

        // Compute shortest wrap-around viewport X that brings window centered into view!
        double winVirtCenter = managed.VirtualX + winW * 0.5;
        double targetVp = winVirtCenter - screenW * 0.5;

        if (_settings.BoundaryMode == BoundaryMode.WrapAround)
        {
            targetVp = VirtualSpaceEngine.WrapSigned(targetVp, _engine.TotalWidth);
        }

        if (Math.Abs(VirtualSpaceEngine.WrapSigned(targetVp - currentVp, _engine.TotalWidth)) < 4.0) return;

        // If a managed window was just closed or minimized, Windows auto-focuses the next Z-order window
        // (which may sit on another screen!). Do NOT yank the user away unless they clicked the Taskbar or pressed Alt+Tab!
        long suppressUntil = Volatile.Read(ref _suppressFocusGlideUntilTick);
        if (Environment.TickCount64 <= suppressUntil && !IsUserInitiatedFocusSwitch())
        {
            DebugLogger.Log("ModeB", $"Suppressed auto focus-glide after close/minimize (fg='{Win32.GetClassNameString(fgHwnd)}').");
            return;
        }

        DebugLogger.Log("ModeB", $"Focus glide -> '{managed.ProcessName}' ({managed.Title}) targetVp={targetVp:F0} ({FocusGlideDurationMs}ms Ease-Out)");
        _engine.ScrollTo(targetVp, easeOutDurationMs: FocusGlideDurationMs);
    }

    private static bool IsUserInitiatedFocusSwitch()
    {
        // Alt key held (Alt+Tab)
        if ((Win32.GetAsyncKeyState(Win32.VK_MENU) & 0x8000) != 0) return true;

        // Cursor hovering over Taskbar (user clicked a Taskbar button)
        if (Win32.GetCursorPos(out var pt))
        {
            IntPtr hit = Win32.WindowFromPoint(pt);
            if (hit != IntPtr.Zero)
            {
                IntPtr root = Win32.GetAncestor(hit, Win32.GA_ROOT);
                string rootCls = Win32.GetClassNameString(root);
                if (rootCls is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd") return true;
            }
        }
        return false;
    }

    public int PullAllWindowsBackToSafeScreen(bool resetVirtualCoords)
    {
        var h = _handlesProvider();
        int workW = Math.Max(320, h.WorkWidth);
        int workH = Math.Max(240, h.WorkHeight);

        var moves = new List<(ManagedWindow Win, int TargetX, int CurrentY)>();

        lock (_lock)
        {
            foreach (var w in _managed.Values)
            {
                if (!Win32.IsWindow(w.Hwnd) || Win32.IsIconic(w.Hwnd) || Win32.IsZoomed(w.Hwnd)) continue;
                if (_uipiBlocked.Contains(w.Hwnd)) continue;

                if (!Win32.GetWindowRect(w.Hwnd, out var rc)) continue;
                int cw = rc.Width;
                int ch = rc.Height;
                if (cw <= 0 || ch <= 0) continue;

                int minVisible = Math.Min(120, Math.Max(48, cw / 2));
                bool isOffScreen = rc.Right < minVisible || rc.Left > workW - minVisible || rc.Bottom < 40 || rc.Top > workH - 40;

                if (isOffScreen || (resetVirtualCoords && Math.Abs(rc.Left - w.OrigX) > 2))
                {
                    int safeX = ClampSafeWindowX(w.OrigX, cw, workW);
                    int safeY = ClampSafeWindowY(isOffScreen ? w.OrigY : rc.Top, ch, workH);
                    moves.Add((w, safeX, safeY));

                    // Always re-anchor VirtualX & LastAppliedX to the pulled-back safe position
                    // when NOT resetting all managed windows, so the next Mode B frame never drags
                    // pulled-back windows right back off-screen!
                    if (!resetVirtualCoords)
                    {
                        w.LastAppliedX = safeX;
                        w.LastKnownY = safeY;
                        w.VirtualX = _engine.ScreenToVirtualX(safeX + cw * 0.5) - cw * 0.5;
                    }
                }
            }

            if (resetVirtualCoords)
            {
                _managed.Clear();
                StatePersistence.ClearWindowSnapshot();
            }
            else if (moves.Count > 0)
            {
                SaveRecoverySnapshotLocked();
            }
        }

        if (moves.Count > 0)
        {
            ApplyBatchWindowMoves(moves, useAsync: false);
        }

        return moves.Count;
    }

    /// <summary>
    /// Static crash-recovery helper called by BOTH Watchdog.exe (after hard kill)
    /// and main process startup (when unclean shutdown lock is detected).
    /// </summary>
    public static int RecoverWindowsFromCrashSnapshot()
    {
        var snapshot = StatePersistence.LoadWindowSnapshot();
        if (snapshot == null || snapshot.Windows.Count == 0) return 0;

        int workW = snapshot.WorkWidth > 0 ? snapshot.WorkWidth : 1920;
        int workH = snapshot.WorkHeight > 0 ? snapshot.WorkHeight : 1080;

        // Refresh actual current primary monitor work area in case resolution changed
        IntPtr progman = Win32.FindWindow("Progman", null);
        if (progman != IntPtr.Zero)
        {
            IntPtr hMon = Win32.MonitorFromWindow(progman, Win32.MONITOR_DEFAULTTOPRIMARY);
            var mi = new Win32.MONITORINFOEX { cbSize = Marshal.SizeOf<Win32.MONITORINFOEX>() };
            if (Win32.GetMonitorInfo(hMon, ref mi) && mi.rcWork.Width > 0)
            {
                workW = mi.rcWork.Width;
                workH = mi.rcWork.Height;
            }
        }

        int recovered = 0;
        foreach (var saved in snapshot.Windows)
        {
            IntPtr hwnd = new(saved.Hwnd);
            if (!Win32.IsWindow(hwnd)) continue;

            // Verify PID matches to prevent moving an unrelated recycled HWND!
            Win32.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid != saved.Pid) continue;
            if (Win32.IsIconic(hwnd) || Win32.IsZoomed(hwnd)) continue;

            if (!Win32.GetWindowRect(hwnd, out var rc)) continue;
            int minVisible = Math.Min(120, Math.Max(48, rc.Width / 2));
            bool isOffScreen = rc.Right < minVisible || rc.Left > workW - minVisible || rc.Bottom < 40 || rc.Top > workH - 40;

            if (isOffScreen)
            {
                int safeX = ClampSafeWindowX(saved.OrigX, rc.Width, workW);
                int safeY = ClampSafeWindowY(saved.OrigY, rc.Height, workH);
                Win32.SetWindowPos(hwnd, IntPtr.Zero, safeX, safeY, 0, 0,
                    Win32.SWP_NOSIZE | Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE | Win32.SWP_ASYNCWINDOWPOS);
                recovered++;
            }
        }

        StatePersistence.ClearWindowSnapshot();
        return recovered;
    }

    private (string SlowestName, double SlowestMs) ApplyBatchWindowMoves(
        List<(ManagedWindow Win, int TargetX, int CurrentY)> moves,
        bool useAsync)
    {
        _isApplyingBatch = true;
        string slowestName = "-";
        double slowestMs = 0;

        try
        {
            if (!useAsync)
            {
                long bt0 = Stopwatch.GetTimestamp();
                var activeMoves = new List<(ManagedWindow Win, int TargetX, int CurrentY)>(moves.Count);
                foreach (var m in moves)
                {
                    if (Win32.IsWindow(m.Win.Hwnd) && !Win32.IsHungAppWindow(m.Win.Hwnd)) activeMoves.Add(m);
                }
                if (activeMoves.Count == 0) return ("-", 0);

                bool batchOk = false;
                IntPtr hdwp = Win32.BeginDeferWindowPos(activeMoves.Count);
                if (hdwp != IntPtr.Zero)
                {
                    // CRITICAL FIX: DeferWindowPos ONLY supports standard SWP flags — SWP_DEFERERASE (0x2000) is
                    // INVALID for DeferWindowPos and previously caused 100% ERROR_INVALID_PARAMETER (87) fallback!
                    const uint flags = Win32.SWP_NOSIZE | Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE |
                                       Win32.SWP_NOOWNERZORDER | Win32.SWP_NOSENDCHANGING;
                    IntPtr lastValidHdwp = hdwp;
                    bool deferFailed = false;
                    ManagedWindow? failedWin = null;
                    int deferErr = 0;
                    foreach (var (w, tx, ty) in activeMoves)
                    {
                        IntPtr next = Win32.DeferWindowPos(lastValidHdwp, w.Hwnd, IntPtr.Zero, tx, ty, 0, 0, flags);
                        if (next == IntPtr.Zero)
                        {
                            deferFailed = true;
                            failedWin = w;
                            deferErr = Marshal.GetLastWin32Error();
                            // Isolate UIPI / dead window immediately instead of collapsing the whole atomic batch (P1-7)
                            if (deferErr == 5 /* ERROR_ACCESS_DENIED */)
                            {
                                lock (_lock) _uipiBlocked.Add(w.Hwnd);
                            }
                            else if (deferErr == 1400 /* ERROR_INVALID_WINDOW_HANDLE */)
                            {
                                lock (_lock) _managed.Remove(w.Hwnd);
                            }
                            break;
                        }
                        lastValidHdwp = next;
                    }

                    // MUST ALWAYS call EndDeferWindowPos on lastValidHdwp to release the kernel USER handle!
                    bool ended = Win32.EndDeferWindowPos(lastValidHdwp);
                    batchOk = !deferFailed && ended;
                    if (!batchOk && Environment.TickCount64 - Volatile.Read(ref _lastDeferFailLogTick) >= 5000)
                    {
                        Volatile.Write(ref _lastDeferFailLogTick, Environment.TickCount64);
                        int endErr = ended ? 0 : Marshal.GetLastWin32Error();
                        DebugLogger.Log("ModeB", $"AtomicDefer fallback (deferFailed={deferFailed} win='{failedWin?.ProcessName}' err={deferErr}, ended={ended} endErr={endErr})");
                    }
                }

                if (batchOk)
                {
                    double batchMs = Stopwatch.GetElapsedTime(bt0).TotalMilliseconds;
                    long doneTs = Stopwatch.GetTimestamp();
                    lock (_lock)
                    {
                        foreach (var (w, tx, ty) in activeMoves)
                        {
                            w.LastAppliedX = tx;
                            w.LastKnownY = ty;
                            w.LastMoveTimestamp = doneTs;
                        }
                    }
                    return ($"Atomic({activeMoves.Count})", batchMs);
                }
            }

            // Per-window fallback (for AsyncSWP mode OR one-time UIPI discovery when EndDeferWindowPos fails)
            uint perWinFlags = Win32.SWP_NOSIZE | Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE |
                               Win32.SWP_NOOWNERZORDER | Win32.SWP_NOSENDCHANGING | Win32.SWP_DEFERERASE |
                               (useAsync ? Win32.SWP_ASYNCWINDOWPOS : 0u);
            long nowTick = Environment.TickCount64;
            foreach (var (w, tx, ty) in moves)
            {
                if (!useAsync && Win32.IsHungAppWindow(w.Hwnd)) continue;
                long t0 = Stopwatch.GetTimestamp();
                bool ok = Win32.SetWindowPos(w.Hwnd, IntPtr.Zero, tx, ty, 0, 0, perWinFlags);
                double ms = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                if (ms > slowestMs)
                {
                    slowestMs = ms;
                    slowestName = w.ProcessName;
                }

                if (!ok)
                {
                    int err = Marshal.GetLastWin32Error();
                    if (err == 5) // ERROR_ACCESS_DENIED (UIPI elevated window)
                    {
                        lock (_lock) _uipiBlocked.Add(w.Hwnd);
                        DebugLogger.Log("ModeB", $"Skipped UIPI-protected window '{w.ProcessName}' ({w.Title})");
                    }
                }
                else
                {
                    lock (_lock)
                    {
                        w.LastAppliedX = tx;
                        w.LastKnownY = ty;
                        w.LastMoveTimestamp = Stopwatch.GetTimestamp();
                        if (w.IsHeavyWinUi && ms >= 1.5)
                        {
                            // Only throttle WinUI 3 / Mica windows if they genuinely stall (>=1.5ms)
                            w.HeavyThrottleUntilTick = nowTick + 1200;
                        }
                    }
                }
            }
        }
        finally
        {
            _isApplyingBatch = false;
        }

        return (slowestName, slowestMs);
    }

    #region WinEvent Handlers (Edge-Drag Auto-Scroll & Open-In-Current-View)

    private void OnWinEvent(
        IntPtr hWinEventHook, uint eventType, IntPtr hwnd,
        int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
    {
        if (_disposed || !_modeBActive || idObject != Win32.OBJID_WINDOW || idChild != Win32.CHILDID_SELF) return;
        if (hwnd == IntPtr.Zero) return;

        if (eventType == Win32.EVENT_OBJECT_DESTROY)
        {
            bool wasManaged;
            lock (_lock)
            {
                wasManaged = _managed.Remove(hwnd);
                if (wasManaged)
                {
                    _uipiBlocked.Remove(hwnd);
                }
            }
            if (wasManaged)
            {
                // Suppress automatic Windows Z-order fallback focus-glide for 500ms after closing a window!
                Volatile.Write(ref _suppressFocusGlideUntilTick, Environment.TickCount64 + 500);
            }
            return;
        }

        if (eventType == Win32.EVENT_SYSTEM_MINIMIZESTART)
        {
            bool isManaged;
            lock (_lock)
            {
                isManaged = _managed.TryGetValue(hwnd, out var mw);
                if (isManaged && mw != null) mw.CachedMovable = false;
            }
            if (isManaged)
            {
                Volatile.Write(ref _suppressFocusGlideUntilTick, Environment.TickCount64 + 500);
            }
            return;
        }

        if (eventType == Win32.EVENT_SYSTEM_MINIMIZEEND || eventType == Win32.EVENT_OBJECT_UNCLOAKED)
        {
            lock (_lock)
            {
                if (_managed.TryGetValue(hwnd, out var mw))
                {
                    mw.CachedMovable = true;
                    mw.LastStateCheckTick = 0; // force fresh rect/state check on next tick
                }
            }
            return;
        }

        if (eventType == Win32.EVENT_SYSTEM_MOVESIZESTART)
        {
            lock (_lock)
            {
                if (!_managed.ContainsKey(hwnd))
                {
                    if (TryClassifyEligible(hwnd, out var info, out _))
                    {
                        info.VirtualX = _engine.ScreenToVirtualX(info.OrigX + info.Width * 0.5) - info.Width * 0.5;
                        _managed[hwnd] = info;
                    }
                    else
                    {
                        return;
                    }
                }
            }
            _draggingHwnd = hwnd;
            _edgeDwellDir = 0;
            _edgeDwellStartTick = 0;
            _edgeDragTimer.Change(16, 16);
            return;
        }

        if (eventType == Win32.EVENT_SYSTEM_MOVESIZEEND)
        {
            bool wasDragging = _draggingHwnd == hwnd;
            if (wasDragging)
            {
                _draggingHwnd = IntPtr.Zero;
                _edgeDwellDir = 0;
                _edgeDragTimer.Change(Timeout.Infinite, Timeout.Infinite);
            }

            if (Win32.IsWindow(hwnd) && !Win32.IsIconic(hwnd) && !Win32.IsZoomed(hwnd) && Win32.GetWindowRect(hwnd, out var rc))
            {
                lock (_lock)
                {
                    if (_managed.TryGetValue(hwnd, out var w))
                    {
                        w.Width = rc.Width;
                        w.Height = rc.Height;
                        w.LastAppliedX = rc.Left;
                        w.LastKnownY = rc.Top;
                        w.VirtualX = _engine.ScreenToVirtualX(rc.Left + rc.Width * 0.5) - rc.Width * 0.5;
                        SaveRecoverySnapshotLocked();
                        DebugLogger.Log("ModeB", $"Window dropped '{w.ProcessName}' -> screenX={rc.Left}, virtX={w.VirtualX:F0}");
                    }
                }
            }
            return;
        }

        if (eventType == Win32.EVENT_OBJECT_SHOW)
        {
            if (_isApplyingBatch || !Win32.IsWindow(hwnd)) return;
            IntPtr captured = hwnd;
            // Defer off OnWinEvent so app launch never hitches the UI message pump!
            ThreadPool.QueueUserWorkItem(_ =>
            {
                if (_disposed || !_modeBActive) return;
                if (!TryAdoptNewWindow(captured))
                {
                    Task.Delay(150).ContinueWith(__ => { if (!_disposed && _modeBActive) TryAdoptNewWindow(captured); });
                    Task.Delay(450).ContinueWith(__ => { if (!_disposed && _modeBActive) TryAdoptNewWindow(captured); });
                }
            });
        }
    }

    private bool TryAdoptNewWindow(IntPtr hwnd)
    {
        if (!Win32.IsWindow(hwnd)) return false;
        lock (_lock)
        {
            if (_managed.ContainsKey(hwnd)) return true;
        }

        if (!TryClassifyEligible(hwnd, out var info, out _)) return false;

        var h = _handlesProvider();
        int screenW = h.ScreenWidth;
        int workH = h.WorkHeight;
        double vp = _engine.CurrentViewportX;

        // Rule: Open new apps IN the current physical viewport so the user always sees them immediately!
        int targetLeft = info.OrigX;
        int targetTop = info.OrigY;
        bool spawnedOffScreen = info.OrigX + info.Width < 40 || info.OrigX > screenW - 40;
        if (spawnedOffScreen)
        {
            targetLeft = ClampSafeWindowX((screenW - info.Width) / 2, info.Width, screenW);
            targetTop = ClampSafeWindowY(targetTop, info.Height, workH);
            Win32.SetWindowPos(hwnd, IntPtr.Zero, targetLeft, targetTop, 0, 0,
                Win32.SWP_NOSIZE | Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE | Win32.SWP_ASYNCWINDOWPOS);
        }

        info.LastAppliedX = targetLeft;
        info.LastKnownY = targetTop;
        info.CachedMovable = true;
        info.LastStateCheckTick = Environment.TickCount64;
        info.VirtualX = _engine.ScreenToVirtualX(targetLeft + info.Width * 0.5) - info.Width * 0.5;

        lock (_lock)
        {
            if (_managed.ContainsKey(hwnd)) return true;
            _managed[hwnd] = info;
        }

        // Write recovery snapshot asynchronously so launching apps never stalls on disk I/O
        QueueAsyncSnapshotSave();

        DebugLogger.Log("ModeB", $"Adopted new window '{info.ProcessName}' ({info.Title}) @ screenX={targetLeft}, virtX={info.VirtualX:F0} (vp={vp:F0}, floater={info.IsFloater}, winUi={info.IsHeavyWinUi})");
        return true;
    }

    private void QueueAsyncSnapshotSave()
    {
        if (Interlocked.CompareExchange(ref _snapshotSaveQueued, 1, 0) != 0) return;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                lock (_lock)
                {
                    if (_modeBActive) SaveRecoverySnapshotLocked();
                }
            }
            finally
            {
                Interlocked.Exchange(ref _snapshotSaveQueued, 0);
            }
        });
    }

    private void OnEdgeDragPoll(object? _)
    {
        if (_disposed || !_modeBActive || _draggingHwnd == IntPtr.Zero)
        {
            _edgeDragTimer.Change(Timeout.Infinite, Timeout.Infinite);
            return;
        }

        if ((Win32.GetAsyncKeyState(Win32.VK_LBUTTON) & 0x8000) == 0)
        {
            _draggingHwnd = IntPtr.Zero;
            _edgeDragTimer.Change(Timeout.Infinite, Timeout.Infinite);
            return;
        }

        Win32.GetCursorPos(out var pt);
        int screenW = _handlesProvider().ScreenWidth;

        int dir = pt.X <= EdgeDragZonePx ? -1 : (pt.X >= screenW - EdgeDragZonePx ? 1 : 0);
        if (dir == 0)
        {
            _edgeDwellDir = 0;
            _edgeDwellStartTick = 0;
            return;
        }

        long now = Environment.TickCount64;
        if (dir != _edgeDwellDir)
        {
            _edgeDwellDir = dir;
            _edgeDwellStartTick = now;
            return;
        }

        if (now - _edgeDwellStartTick < EdgeDragDwellMs) return;
        if (now - _lastEdgeImpulseTick < EdgeDragImpulseIntervalMs) return;

        _lastEdgeImpulseTick = now;
        // Positive delta scrolls left (revealing left canvas), negative scrolls right (revealing right canvas)
        _engine.AddWheelImpulse(dir < 0 ? 95 : -95);
    }

    #endregion

    #region Classification & Snapshot Helpers

    private void ScanAndAdoptWindows(double viewportX)
    {
        var found = new List<ManagedWindow>();
        var excludedSample = new Dictionary<IntPtr, string>();

        // EnumWindows runs completely OUTSIDE _lock so WindowMoveWorker never blocks!
        Win32.EnumWindows((hwnd, _) =>
        {
            if (TryClassifyEligible(hwnd, out var info, out string excludeReason))
            {
                found.Add(info);
            }
            else if (!string.IsNullOrEmpty(excludeReason) && excludedSample.Count < 16)
            {
                string proc = GetProcessNameCached(hwnd);
                string cls = Win32.GetClassNameString(hwnd);
                excludedSample[hwnd] = $"{proc}[{cls}]({excludeReason})";
            }
            return true;
        }, IntPtr.Zero);

        long nowTick = Environment.TickCount64;
        lock (_lock)
        {
            _lastExcludedSample.Clear();
            foreach (var kv in excludedSample) _lastExcludedSample[kv.Key] = kv.Value;

            foreach (var info in found)
            {
                if (_managed.TryGetValue(info.Hwnd, out var existing))
                {
                    existing.Title = info.Title;
                    existing.Width = info.Width;
                    existing.Height = info.Height;
                    existing.LastKnownY = info.LastKnownY;
                    existing.CachedMovable = true;
                    existing.LastStateCheckTick = nowTick;
                }
                else
                {
                    info.CachedMovable = true;
                    info.LastStateCheckTick = nowTick;
                    info.VirtualX = _engine.ScreenToVirtualX(info.OrigX + info.Width * 0.5) - info.Width * 0.5;
                    _managed[info.Hwnd] = info;
                }
            }

            var toRemove = new List<IntPtr>();
            foreach (var kv in _managed)
            {
                if (!Win32.IsWindow(kv.Key)) toRemove.Add(kv.Key);
            }
            foreach (var h in toRemove) _managed.Remove(h);
        }
    }

    private void ScanAndAdoptWindowsLocked(double viewportX)
    {
        _lastExcludedSample.Clear();
        Win32.EnumWindows((hwnd, _) =>
        {
            if (TryClassifyEligible(hwnd, out var info, out string excludeReason))
            {
                if (_managed.TryGetValue(hwnd, out var existing))
                {
                    existing.Title = info.Title;
                    existing.Width = info.Width;
                    existing.Height = info.Height;
                    existing.LastKnownY = info.LastKnownY;
                    existing.CachedMovable = true;
                    existing.LastStateCheckTick = Environment.TickCount64;
                }
                else
                {
                    info.CachedMovable = true;
                    info.LastStateCheckTick = Environment.TickCount64;
                    info.VirtualX = _engine.ScreenToVirtualX(info.OrigX + info.Width * 0.5) - info.Width * 0.5;
                    _managed[hwnd] = info;
                }
            }
            else if (!string.IsNullOrEmpty(excludeReason) && _lastExcludedSample.Count < 16)
            {
                string proc = GetProcessNameCached(hwnd);
                string cls = Win32.GetClassNameString(hwnd);
                _lastExcludedSample[hwnd] = $"{proc}[{cls}]({excludeReason})";
            }
            return true;
        }, IntPtr.Zero);

        var toRemove = new List<IntPtr>();
        foreach (var kv in _managed)
        {
            if (!Win32.IsWindow(kv.Key)) toRemove.Add(kv.Key);
        }
        foreach (var h in toRemove) _managed.Remove(h);
    }

    private bool TryClassifyEligible(IntPtr hwnd, out ManagedWindow info, out string excludeReason)
    {
        info = null!;
        excludeReason = string.Empty;

        if (hwnd == IntPtr.Zero || !Win32.IsWindow(hwnd)) return false;
        if (!Win32.IsWindowVisible(hwnd)) return false;

        Win32.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == _ownPid) return false;

        uint style = Win32.GetWindowLong(hwnd, Win32.GWL_STYLE);
        if ((style & Win32.WS_CHILD) != 0) return false;

        if (Win32.IsIconic(hwnd)) return false;
        if (Win32.IsZoomed(hwnd))
        {
            excludeReason = "Maximized";
            return false;
        }
        if (IsCloaked(hwnd)) return false;

        string cls = Win32.GetClassNameString(hwnd);
        if (ExcludedClasses.Contains(cls))
        {
            excludeReason = "ShellOrOverlayClass";
            return false;
        }

        if (!Win32.GetWindowRect(hwnd, out var rc)) return false;
        int w = rc.Width;
        int h = rc.Height;
        if (w < MinWindowSizePx || h < MinWindowSizePx) return false;

        uint ex = Win32.GetWindowLong(hwnd, Win32.GWL_EXSTYLE);

        // Exclude click-through hardware/game overlays (AMD Adrenalin, RTSS, etc.)
        if ((ex & Win32.WS_EX_TRANSPARENT) != 0)
        {
            excludeReason = "TransparentOverlay";
            return false;
        }

        bool hasCaption = (style & Win32.WS_CAPTION) == Win32.WS_CAPTION;
        bool isNoActivate = (ex & Win32.WS_EX_NOACTIVATE) != 0;
        bool isTopMost = (ex & Win32.WS_EX_TOPMOST) != 0;
        bool isToolWindow = (ex & Win32.WS_EX_TOOLWINDOW) != 0;

        // Exclude non-activating captionless overlays / HUDs
        if (isNoActivate && !hasCaption)
        {
            excludeReason = "NoActivateHUD";
            return false;
        }

        string proc = GetProcessNameCached(pid);
        if (OverlayProcessNames.Contains(proc) && !hasCaption)
        {
            excludeReason = "KnownGpuOverlay";
            return false;
        }

        // Multi-monitor isolation (P1-1): NEVER pull windows living on secondary monitors into the primary virtual desktop!
        var dh = _handlesProvider();
        if (dh.PrimaryMonitorHandle != IntPtr.Zero)
        {
            IntPtr winMon = Win32.MonitorFromWindow(hwnd, Win32.MONITOR_DEFAULTTONEAREST);
            if (winMon != IntPtr.Zero && winMon != dh.PrimaryMonitorHandle)
            {
                excludeReason = "SecondaryMonitor";
                return false;
            }
        }

        // Exclude full-monitor borderless windows/games so we never slide a fullscreen game off-screen
        if (rc.Left <= dh.MonitorLeft && rc.Top <= dh.MonitorTop &&
            rc.Right >= dh.MonitorLeft + dh.ScreenWidth && rc.Bottom >= dh.MonitorTop + dh.ScreenHeight)
        {
            excludeReason = "Fullscreen";
            return false;
        }

        // Exclude hidden/empty XAML hosts unless they have a real title or caption
        string title = Win32.GetWindowTextString(hwnd);
        if (cls == "ApplicationFrameWindow" && string.IsNullOrEmpty(title))
        {
            excludeReason = "EmptyUwpShell";
            return false;
        }

        // Movable real app floaters (WeChat voice/video floater, PiP, sticky notes) are INCLUDED!
        bool isFloater = isTopMost || isToolWindow || !hasCaption;
        // WinUI 3 / Mica backdrop windows (like Win11 Photos) stall heavily when flooded with 120Hz+ WM_MOVE
        bool isHeavyWinUi = string.Equals(cls, "WinUIDesktopWin32WindowClass", StringComparison.OrdinalIgnoreCase);

        info = new ManagedWindow
        {
            Hwnd = hwnd,
            Pid = pid,
            ProcessName = proc,
            ClassName = cls,
            Title = title,
            IsFloater = isFloater,
            IsHeavyWinUi = isHeavyWinUi,
            OrigX = ClampSafeWindowX(rc.Left, w, dh.WorkWidth),
            OrigY = ClampSafeWindowY(rc.Top, h, dh.WorkHeight),
            Width = w,
            Height = h,
            LastAppliedX = rc.Left,
            LastKnownY = rc.Top
        };
        return true;
    }

    private void SaveRecoverySnapshotLocked()
    {
        if (_managed.Count == 0)
        {
            StatePersistence.ClearWindowSnapshot();
            return;
        }

        var h = _handlesProvider();
        var snap = new WindowRecoverySnapshot
        {
            UpdatedAtUtc = DateTime.UtcNow,
            ScreenWidth = h.ScreenWidth,
            ScreenHeight = h.ScreenHeight,
            WorkWidth = h.WorkWidth,
            WorkHeight = h.WorkHeight,
            Windows = _managed.Values.Select(w => new SavedWindowState
            {
                Hwnd = w.Hwnd.ToInt64(),
                Pid = w.Pid,
                ClassName = w.ClassName,
                Title = w.Title,
                OrigX = w.OrigX,
                OrigY = w.OrigY,
                Width = w.Width,
                Height = w.Height,
                VirtualX = w.VirtualX
            }).ToList()
        };
        StatePersistence.SaveWindowSnapshot(snap);
    }

    private static bool IsCloaked(IntPtr hwnd) =>
        Win32.DwmGetWindowAttribute(hwnd, Win32.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0;

    private string GetProcessNameCached(IntPtr hwnd)
    {
        Win32.GetWindowThreadProcessId(hwnd, out uint pid);
        return GetProcessNameCached(pid);
    }

    private string GetProcessNameCached(uint pid)
    {
        if (pid == 0) return "?";
        lock (_procNameCache)
        {
            if (_procNameCache.TryGetValue(pid, out var name)) return name;
            try
            {
                name = Process.GetProcessById((int)pid).ProcessName;
            }
            catch
            {
                name = $"pid:{pid}";
            }
            if (_procNameCache.Count > 256) _procNameCache.Clear();
            _procNameCache[pid] = name;
            return name;
        }
    }

    private static int ClampSafeWindowX(int x, int width, int workW)
    {
        int maxLeft = Math.Max(0, workW - Math.Min(width, workW));
        return Math.Clamp(x, 0, Math.Max(0, maxLeft));
    }

    private static int ClampSafeWindowY(int y, int height, int workH)
    {
        int maxTop = Math.Max(0, workH - Math.Min(height, workH));
        return Math.Clamp(y, 0, Math.Max(0, maxTop));
    }

    public string GetDetailedMarkdownTable()
    {
        var sb = new StringBuilder();
        lock (_lock)
        {
            sb.AppendLine($"- 激活状态: `{_modeBActive}` | 移动策略: `{_settings.WindowMoveMode}` | 跳过屏外: `{_settings.SkipOffscreenWindowsDuringScroll}` | 窗口Hz上限: `{(_settings.WindowSyncHzLimit == 0 ? "跟随刷新率" : _settings.WindowSyncHzLimit + "Hz")}`");
            sb.AppendLine($"- 纳管窗口数: `{_managed.Count}` | UIPI 屏蔽数: `{_uipiBlocked.Count}` | 当前拖拽 HWND: `0x{_draggingHwnd.ToInt64():X}`");
            sb.AppendLine();

            if (_managed.Count > 0)
            {
                sb.AppendLine("| 类型 | 进程 | 类名 | 标题 | HWND | PID | 尺寸 | 当前X | 虚拟X | 原始(X,Y) | 可移动 |");
                sb.AppendLine("| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |");
                foreach (var w in _managed.Values)
                {
                    string tag = w.IsFloater ? "FLOATER" : "APP";
                    string safeTitle = (w.Title ?? string.Empty).Replace("|", "/").Replace("\r", " ").Replace("\n", " ");
                    if (safeTitle.Length > 36) safeTitle = safeTitle[..36] + "...";
                    sb.AppendLine($"| {tag} | `{w.ProcessName}` | `{w.ClassName}` | {safeTitle} | `0x{w.Hwnd.ToInt64():X}` | {w.Pid} | {w.Width}×{w.Height} | {w.LastAppliedX} | {w.VirtualX:F1} | ({w.OrigX},{w.OrigY}) | {w.CachedMovable} |");
                }
            }
            else
            {
                sb.AppendLine("_当前无纳管窗口（可能处于模式 A 或尚未切换模式 B）。_");
            }

            if (_lastExcludedSample.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("### 已排除窗口样本");
                foreach (var ex in _lastExcludedSample.Values)
                {
                    sb.AppendLine($"- `{ex}`");
                }
            }
        }
        return sb.ToString().TrimEnd();
    }

    public List<HudWindowBadge> GetHudWindowBadges()
    {
        var list = new List<HudWindowBadge>();
        lock (_lock)
        {
            foreach (var w in _managed.Values)
            {
                list.Add(new HudWindowBadge(
                    w.ProcessName,
                    w.LastAppliedX,
                    w.LastKnownY,
                    w.Width,
                    w.Height,
                    w.VirtualX,
                    w.CachedMovable,
                    _uipiBlocked.Contains(w.Hwnd),
                    w.Hwnd == _draggingHwnd));
            }
        }
        return list;
    }

    public string GetDiagnosticSummary()
    {
        var sb = new StringBuilder();
        lock (_lock)
        {
            sb.AppendLine($"ModeB: active={_modeBActive} | move={_settings.WindowMoveMode} | offSkip={_settings.SkipOffscreenWindowsDuringScroll} | hzCap={(_settings.WindowSyncHzLimit == 0 ? "Native" : _settings.WindowSyncHzLimit + "Hz")} | managed={_managed.Count} | uipi={_uipiBlocked.Count}");
            int shown = 0;
            foreach (var w in _managed.Values)
            {
                if (shown >= 5) break;
                string tag = w.IsFloater ? "[FLOATER]" : "[APP]";
                sb.AppendLine($"  {tag} {w.ProcessName} '{Trunc(w.Title, 24)}' x={w.LastAppliedX} virtX={w.VirtualX:F0}");
                shown++;
            }
            if (_lastExcludedSample.Count > 0)
            {
                sb.AppendLine("  Excluded: " + string.Join(", ", _lastExcludedSample.Values.Take(4)));
            }
        }
        return sb.ToString();
    }

    private static string Trunc(string s, int max) =>
        string.IsNullOrEmpty(s) ? "-" : (s.Length <= max ? s : s[..max] + "...");

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _moveWakeEvent.Set();
        _moveWorkerThread.Join(300);
        _moveWakeEvent.Dispose();
        StopHooks();
        _edgeDragTimer.Dispose();
        if (_modeBActive)
        {
            DeactivateModeBAndPullBack("Dispose");
        }
    }

    #endregion
}
