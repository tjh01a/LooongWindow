using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using WideWindow.Core;
using WideWindow.Desktop;
using WideWindow.Diagnostics;
using WideWindow.Interop;

namespace WideWindow.Windows;

/// <summary>
/// Stage 2 Mode B Virtual Ultrawide Window Manager (single-writer worker architecture).
/// - All real-window moves, pullbacks, state refreshes and adoptions execute serially on WindowMoveWorker.
/// - UI/render threads never issue blocking cross-process SetWindowPos calls for normal viewport motion.
/// - Off-screen windows are parked once at a far-away virtual parking position and cost zero per-frame calls.
/// - Recovery snapshots are serialized to disk off-lock on background threads with generation-based anti-resurrection.
/// </summary>
public sealed class WindowManagerDriver : IDisposable
{
    private const int MinWindowSizePx = 48;
    private const int EdgeDragZonePx = 20;
    private const int EdgeDragDwellMs = 110;
    private const int EdgeDragImpulseIntervalMs = 55;
    private const int FocusGlideDurationMs = 260;
    // Windows fully beyond 600px outside the physical screen edge are simply left resting at their last
    // offscreen position (never teleported to an artificial -26000 parking X). They re-enter smoothly from
    // the opposite edge under WrapAround because the wrap seam itself lies far outside this margin.
    private const int OffscreenMarginPx = 600;
    // Final / settle moves (with redraw): Word and Chrome repaint crisp at the exact final position.
    private const uint PureDeferFlags = Win32.SWP_NOSIZE | Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE | Win32.SWP_NOOWNERZORDER;
    // Mid-flight animation moves: SWP_NOREDRAW skips per-step app repaints. DWM still translates each window's
    // existing surface at GPU speed, and per-move cost drops ~3-5x (Word 3.9ms -> 1.3ms for a 2-window batch).
    private const uint PureDeferNoRedrawFlags = PureDeferFlags | Win32.SWP_NOREDRAW;
    private const uint PureAsyncFlags = Win32.SWP_NOSIZE | Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE | Win32.SWP_NOOWNERZORDER | Win32.SWP_ASYNCWINDOWPOS;

    private static readonly HashSet<string> ExcludedClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd",
        "Windows.UI.Core.CoreWindow", "EdgeUiInputTopWndClass", "DummyDWMListenerWindow",
        "MultitaskingViewFrame", "XamlExplorerHostIslandWindow", "TopLevelWindowForOverflowXamlIsland",
        "NotifyIconOverflowWindow", "TaskListThumbnailWnd", "ForegroundStaging", "Shell_Dim",
        "WPEDesktopDX11Window", "AMDDVROVERLAYWINDOWCLASS", "RTSSOverlayClass", "#32768",
        "tooltips_class32", "IME", "MSCTFIME UI", "SysShadow", "Tao Thread Event Target"
    };

    private static readonly HashSet<string> OverlayProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "amdow", "RTSS", "RTSSHooksLoader64", "MSIAfterburner", "PresentMon", "GameBarPresenceWriter", "WerFault"
    };

    // Windows shell / compositor internal windows (e.g. the DWM drag-ghost mirror window with the same title as
    // the dragged app) must never be adopted as user windows: moving them fails with ERROR_ACCESS_DENIED.
    private static readonly HashSet<string> NeverManageProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "dwm", "ShellExperienceHost", "StartMenuExperienceHost", "SearchHost", "TextInputHost", "LockApp", "ShellHost"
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
        public IntPtr OwnerHwnd { get; set; }
        public int OrigX { get; set; }
        public int OrigY { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public double VirtualX { get; set; }
        public int LastAppliedX { get; set; }
        public int LastKnownY { get; set; }
        public long LastMoveTimestamp { get; set; }
        public long HeavyThrottleUntilTick { get; set; }
        public bool CachedMovable { get; set; } = true;
        public long LastStateCheckTick { get; set; }
        public bool IsParked { get; set; }
        public int OffsetFromOwnerX { get; set; }
        public int CandidateExternalX { get; set; } = int.MinValue;
        public long CandidateExternalTick { get; set; }
        public bool NeedsImmediateStateCheck { get; set; } = true;
    }

    private readonly record struct WindowMoveItem(ManagedWindow Win, int TargetX, int CurrentY, bool IsParkTarget);

    private readonly object _lock = new();
    private readonly object _cmdLock = new();
    private readonly object _timerLock = new();
    private readonly object _snapshotFileLock = new();
    private readonly uint _ownPid = (uint)Environment.ProcessId;
    private readonly VirtualSpaceEngine _engine;
    private readonly AppSettings _settings;
    private readonly Func<DesktopHandles> _handlesProvider;

    private readonly Dictionary<IntPtr, ManagedWindow> _managed = new();
    private readonly ConcurrentDictionary<IntPtr, byte> _uipiBlocked = new();
    private readonly ConcurrentDictionary<IntPtr, byte> _deferBlacklist = new();
    private readonly ConcurrentQueue<IntPtr> _pendingAdoptQueue = new();
    private readonly Dictionary<IntPtr, int> _adoptRetries = new();
    private readonly HashSet<IntPtr> _adoptInFlight = new();

    private readonly Queue<Action> _commands = new();
    private readonly List<(long DueTick, Action Work)> _scheduled = new();

    private readonly System.Threading.Timer _edgeDragTimer;
    private readonly AutoResetEvent _moveWakeEvent = new(false);
    private readonly Thread _moveWorkerThread;
    private long _pendingViewportBits;
    private int _pendingForceAll;
    private int _hasPendingMove;
    private long _nextMoveDueTs;
    private long _lastViewportBatchTickMs;
    private long _lastMaintenanceTickMs;
    private long _pendingForegroundBits;
    private int _pendingForegroundUserInitiated;

    private volatile IntPtr _draggingHwnd;
    private volatile bool _hasEdgeDragStart;
    private int _edgeDragPolling;
    private long _edgeDwellStartTick;
    private int _edgeDwellDir;
    private long _lastEdgeImpulseTick;
    private int _edgeDragStartLeft;
    private int _edgeDragStartTop;

    private volatile bool _modeBActive;
    private volatile bool _sleepSuspended;
    private volatile bool _disposed;
    private int _disposeStarted;
    private int _modeEpoch;
    private int _isApplyingBatch;

    private double _lastViewportX;
    private long _lastSweepTick;
    private long _lastSnapshotQueueTick;
    private long _suppressFocusGlideUntilTick;
    private long _lastDeferFailLogTick;

    private int _snapshotSaving;
    private int _snapshotDirty;
    private int _snapshotGen;
    private volatile bool _snapshotDisabled;

    // Window-move pacing: synchronous NOREDRAW batches on the dedicated worker are always latest-wins (zero backlog),
    // so no artificial Hz downshift is applied — the mover runs as fast as windows + VBlank allow.
    private double _moveCostEmaMs = 1.0;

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

    public bool IsModeBActive => _modeBActive;
    public bool IsScrollProxyActive => false; // DWM live-thumbnail proxy remains disabled (deadlock-prone)
    public bool IsSleepSuspended => _sleepSuspended;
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
            Priority = ThreadPriority.Highest
        };
        _moveWorkerThread.Start();
    }

    public void RequestImmediateProxyCommit() => ApplyViewport(_engine.CurrentViewportX, forceAll: true);

    public void StartHooks()
    {
        if (_disposed || _winEventProc != null) return;
        _winEventProc = OnWinEvent;
        uint flags = Win32.WINEVENT_OUTOFCONTEXT | Win32.WINEVENT_SKIPOWNPROCESS;
        _moveSizeStartHook = Win32.SetWinEventHook(Win32.EVENT_SYSTEM_MOVESIZESTART, Win32.EVENT_SYSTEM_MOVESIZESTART, IntPtr.Zero, _winEventProc, 0, 0, flags);
        _moveSizeEndHook = Win32.SetWinEventHook(Win32.EVENT_SYSTEM_MOVESIZEEND, Win32.EVENT_SYSTEM_MOVESIZEEND, IntPtr.Zero, _winEventProc, 0, 0, flags);
        _minimizeStartHook = Win32.SetWinEventHook(Win32.EVENT_SYSTEM_MINIMIZESTART, Win32.EVENT_SYSTEM_MINIMIZESTART, IntPtr.Zero, _winEventProc, 0, 0, flags);
        _minimizeEndHook = Win32.SetWinEventHook(Win32.EVENT_SYSTEM_MINIMIZEEND, Win32.EVENT_SYSTEM_MINIMIZEEND, IntPtr.Zero, _winEventProc, 0, 0, flags);
        _objectShowHook = Win32.SetWinEventHook(Win32.EVENT_OBJECT_SHOW, Win32.EVENT_OBJECT_SHOW, IntPtr.Zero, _winEventProc, 0, 0, flags);
        _objectDestroyHook = Win32.SetWinEventHook(Win32.EVENT_OBJECT_DESTROY, Win32.EVENT_OBJECT_DESTROY, IntPtr.Zero, _winEventProc, 0, 0, flags);
        _objectUncloakedHook = Win32.SetWinEventHook(Win32.EVENT_OBJECT_UNCLOAKED, Win32.EVENT_OBJECT_UNCLOAKED, IntPtr.Zero, _winEventProc, 0, 0, flags);
        DebugLogger.Log("ModeB", "WinEvent hooks installed (MoveSizeStart/End, MinimizeStart/End, ObjectShow, ObjectDestroy, Uncloaked).");
    }

    public void StopHooks()
    {
        try { _edgeDragTimer.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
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

    #region Mode Lifecycle & Public Commands

    public void ActivateModeB(double currentViewportX)
    {
        if (_disposed) return;

        // Enumerate Win32 windows and run classification outside _lock so UI/worker never block on cross-process queries.
        var (found, excluded) = EnumerateEligibleWindows();

        lock (_lock)
        {
            _lastViewportX = currentViewportX;
            _managed.Clear();
            _uipiBlocked.Clear();
            _deferBlacklist.Clear();
            MergeEligibleIntoManagedLocked(found, excluded, currentViewportX);
            _snapshotDisabled = false;
        }
        lock (_timerLock) _scheduled.Clear();
        while (_pendingAdoptQueue.TryDequeue(out _)) { }
        EnqueueCommand(() =>
        {
            _adoptRetries.Clear();
            _adoptInFlight.Clear();
        });

        _sleepSuspended = false;
        _modeBActive = true;
        Interlocked.Increment(ref _modeEpoch);
        Volatile.Write(ref _lastSweepTick, Environment.TickCount64);
        Interlocked.Exchange(ref _nextMoveDueTs, 0);
        QueueSnapshotSave();
        ApplyViewport(currentViewportX, forceAll: true);
        DebugLogger.Log("ModeB", $"Activated Mode B (managed={ManagedCount}, vp={currentViewportX:F0}, autoHz={GetTargetMoveHz():F0}).");
    }

    public void DeactivateModeBAndPullBack(string reason)
    {
        _modeBActive = false;
        Interlocked.Increment(ref _modeEpoch);
        Volatile.Write(ref _hasPendingMove, 0);
        Volatile.Write(ref _pendingForceAll, 0);
        Volatile.Write(ref _pendingForegroundBits, 0);
        _draggingHwnd = IntPtr.Zero;
        _hasEdgeDragStart = false;
        lock (_timerLock) _scheduled.Clear();
        while (_pendingAdoptQueue.TryDequeue(out _)) { }
        try { _edgeDragTimer.Change(Timeout.Infinite, Timeout.Infinite); } catch { }

        if (_disposed)
        {
            int pulledDirect = PullAllWindowsBackToSafeScreenCore(forModeBExit: true, allowWorkerBuffers: false);
            DebugLogger.Log("ModeB", $"Deactivated Mode B ({reason}) [direct] -> pulled {pulledDirect} window(s).");
            return;
        }

        bool ranOnWorker = RunOnWorkerSync(() =>
        {
            _modeBActive = false;
            _adoptRetries.Clear();
            _adoptInFlight.Clear();
            int pulled = PullAllWindowsBackToSafeScreenCore(forModeBExit: true, allowWorkerBuffers: true);
            DebugLogger.Log("ModeB", $"Deactivated Mode B ({reason}) -> pulled {pulled} window(s) back to safe screen.");
        }, timeoutMs: 1500);

        if (!ranOnWorker)
        {
            DebugLogger.Log("ModeB", "Deactivate worker barrier timed out; executing non-blocking async pullback fallback.");
            PullAllWindowsBackToSafeScreenCore(forModeBExit: true, allowWorkerBuffers: false);
        }
    }

    public int PullAllWindowsBackToSafeScreen(bool resetVirtualCoords)
    {
        if (_disposed) return PullAllWindowsBackToSafeScreenCore(forModeBExit: resetVirtualCoords, allowWorkerBuffers: false);

        if (resetVirtualCoords)
        {
            _modeBActive = false;
            Volatile.Write(ref _hasPendingMove, 0);
        }

        int result = 0;
        bool ok = RunOnWorkerSync(() =>
        {
            result = PullAllWindowsBackToSafeScreenCore(forModeBExit: resetVirtualCoords, allowWorkerBuffers: true);
        }, timeoutMs: 1500);
        if (!ok)
        {
            result = PullAllWindowsBackToSafeScreenCore(forModeBExit: resetVirtualCoords, allowWorkerBuffers: false);
        }
        return result;
    }

    public void RefreshManagedWindows()
    {
        if (_modeBActive && !_disposed) QueueBackgroundSweep();
    }

    public void ApplyViewport(double viewportX, bool forceAll = false)
    {
        if (_disposed || !_modeBActive || _sleepSuspended) return;

        Volatile.Write(ref _pendingViewportBits, BitConverter.DoubleToInt64Bits(viewportX));
        if (forceAll)
        {
            Volatile.Write(ref _pendingForceAll, 1);
            Volatile.Write(ref _hasPendingMove, 1);
            _nextMoveDueTs = 0;
            SafeWakeWorker();
            return;
        }

        // When manual Hz cap is configured, let the worker's single phase-accumulated _manualDueTs pace batches
        // (avoids dual-clock beat frequencies between producer and worker).
        if (_settings.WindowSyncHzLimit > 0)
        {
            Volatile.Write(ref _hasPendingMove, 1);
            SafeWakeWorker();
            return;
        }

        long nowTs = Stopwatch.GetTimestamp();
        double periodTs = GetTargetMoveIntervalSeconds() * Stopwatch.Frequency;
        long due = Interlocked.Read(ref _nextMoveDueTs);
        if (nowTs >= due)
        {
            long nextDue = due + (long)periodTs;
            if (nextDue < nowTs || nowTs - due > (long)(periodTs * 2))
            {
                nextDue = nowTs + (long)periodTs;
            }
            Interlocked.CompareExchange(ref _nextMoveDueTs, nextDue, due);
            Volatile.Write(ref _hasPendingMove, 1);
            SafeWakeWorker();
        }
    }

    /// <summary>
    /// UltraSmooth viewport push driven by FrameConductor on each VBlank tick (latest-wins coalescing).
    /// </summary>
    public bool ApplyViewportLockstep(double viewportX, double targetIntervalMs, bool forceAll = false)
    {
        if (_disposed || !_modeBActive || _sleepSuspended) return false;

        Volatile.Write(ref _pendingViewportBits, BitConverter.DoubleToInt64Bits(viewportX));

        if (forceAll)
        {
            Volatile.Write(ref _pendingForceAll, 1);
            Volatile.Write(ref _hasPendingMove, 1);
            Interlocked.Exchange(ref _nextMoveDueTs, Stopwatch.GetTimestamp());
            SafeWakeWorker();
            return true;
        }

        Volatile.Write(ref _hasPendingMove, 1);
        SafeWakeWorker();
        return true;
    }

    private long _manualDueTs;

    private bool TryConsumeManualSlot(int manualHz)
    {
        long freq = Stopwatch.Frequency;
        long period = (long)Math.Max(1, Math.Round(freq / (double)manualHz));
        long nowTs = Stopwatch.GetTimestamp();
        long due = Interlocked.Read(ref _manualDueTs);
        if (due == 0 || nowTs - due > period * 3)
        {
            Interlocked.Exchange(ref _manualDueTs, nowTs + period);
            return true;
        }
        if (nowTs >= due)
        {
            Interlocked.Exchange(ref _manualDueTs, due + period);
            return true;
        }
        return false;
    }

    public double GetWindowMoveCostEmaMs() => _moveCostEmaMs;

    private IntPtr _traceHwnd;

    /// <summary>Stage-0 trace helper: sample one representative window's expected (at given vp), applied and real screen left.</summary>
    public void TryGetTraceSample(int vpInt, out int expected, out int applied, out int actual)
    {
        expected = 0; applied = 0; actual = int.MinValue;
        if (!_modeBActive) return;
        try
        {
            IntPtr h = _traceHwnd;
            ManagedWindow? w = null;
            lock (_lock)
            {
                if (h != IntPtr.Zero) _managed.TryGetValue(h, out w);
                if (w == null || !w.CachedMovable || w.IsParked)
                {
                    w = null;
                    foreach (var kv in _managed)
                    {
                        if (kv.Value.CachedMovable && !kv.Value.IsParked)
                        {
                            w = kv.Value;
                            _traceHwnd = w.Hwnd;
                            break;
                        }
                    }
                }
            }
            if (w == null) return;
            expected = (int)Math.Round(_engine.VirtualToScreenXFast(w.VirtualX, vpInt));
            applied = w.LastAppliedX;
            if (Win32.IsWindow(w.Hwnd) && Win32.GetWindowRect(w.Hwnd, out var rc)) actual = rc.Left;
        }
        catch { }
    }

    public void OnAnimationSettled(double viewportX)
    {
        if (!_modeBActive || _disposed || _sleepSuspended) return;
        // One exact final sync so every visible window lands on its exact settled coordinate.
        ApplyViewport(viewportX, forceAll: true);
        QueueSnapshotSave();
    }

    public void SetSleepSuspended(bool sleeping)
    {
        if (_disposed) return;
        if (_sleepSuspended == sleeping) return;
        _sleepSuspended = sleeping;
        if (sleeping)
        {
            _draggingHwnd = IntPtr.Zero;
            Volatile.Write(ref _hasPendingMove, 0);
            Volatile.Write(ref _pendingForegroundBits, 0);
            try { _edgeDragTimer.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
            DebugLogger.Log("ModeB", "Sleep suspended Mode B window moves & edge scroll (windows frozen in place).");
        }
        else
        {
            EnqueueCommand(() =>
            {
                if (!_modeBActive) return;
                ReconcileExternalWindowPositions();
                ApplyViewport(_engine.CurrentViewportX, forceAll: true);
            });
            DebugLogger.Log("ModeB", "Woke from sleep: re-anchored real window positions and resumed Mode B.");
        }
        SafeWakeWorker();
    }

    #endregion

    #region Single-Writer Worker Loop

    private void SafeWakeWorker()
    {
        try { _moveWakeEvent.Set(); } catch (ObjectDisposedException) { }
    }

    private void EnqueueCommand(Action action)
    {
        lock (_cmdLock) _commands.Enqueue(action);
        SafeWakeWorker();
    }

    private void ScheduleOnWorker(int delayMs, Action work)
    {
        lock (_timerLock) _scheduled.Add((Environment.TickCount64 + delayMs, work));
        SafeWakeWorker();
    }

    private bool RunOnWorkerSync(Action action, int timeoutMs)
    {
        if (Thread.CurrentThread == _moveWorkerThread || _disposed)
        {
            action();
            return true;
        }
        using var done = new ManualResetEventSlim(false);
        EnqueueCommand(() =>
        {
            try { action(); }
            finally { try { done.Set(); } catch (ObjectDisposedException) { } }
        });
        return done.Wait(timeoutMs);
    }

    private void WindowMoveWorkerLoop()
    {
        Win32.DisableCurrentThreadEcoQoS();
        while (!_disposed)
        {
            try
            {
                bool didWork = DrainCommands();

                long nowTick = Environment.TickCount64;
                if (DrainDueTimers(nowTick)) didWork = true;
                if (CheckPendingForeground()) didWork = true;

                if (_modeBActive && !_sleepSuspended)
                {
                    if (Volatile.Read(ref _hasPendingMove) != 0)
                    {
                        bool peekForce = Volatile.Read(ref _pendingForceAll) != 0;
                        int manualHz = _settings.WindowSyncHzLimit;
                        bool dueOk = peekForce || manualHz <= 0 || TryConsumeManualSlot(manualHz);
                        if (dueOk)
                        {
                            // Consume _hasPendingMove BEFORE _pendingForceAll so a concurrent settle (forceAll=1) can never be lost.
                            Interlocked.Exchange(ref _hasPendingMove, 0);
                            bool forceAll = Interlocked.Exchange(ref _pendingForceAll, 0) != 0;
                            double vp = BitConverter.Int64BitsToDouble(Volatile.Read(ref _pendingViewportBits));
                            ExecuteViewportMove(vp, forceAll);
                            Interlocked.Exchange(ref _lastViewportBatchTickMs, nowTick);
                            didWork = true;
                        }
                    }

                    // While the viewport is actively animating the worker is dedicated 100% to moving windows
                    // (state refreshes / adoptions / sweeps would steal milliseconds from the move cadence).
                    // Maintenance resumes the moment scrolling settles.
                    bool scrollBurstActive = nowTick - Interlocked.Read(ref _lastViewportBatchTickMs) < 40;
                    if (!scrollBurstActive)
                    {
                        long lastMaint = Interlocked.Read(ref _lastMaintenanceTickMs);
                        if (nowTick - lastMaint >= 16)
                        {
                            Interlocked.Exchange(ref _lastMaintenanceTickMs, nowTick);
                            if (DrainPendingAdoptions()) didWork = true;

                            if (nowTick - _lastSweepTick >= 1200)
                            {
                                _lastSweepTick = nowTick;
                                QueueBackgroundSweep();
                            }

                            RefreshBatchOfWindowStates(out int refreshed);
                            if (refreshed > 0) didWork = true;
                        }
                    }

                    if (Volatile.Read(ref _snapshotDirty) != 0 && nowTick - Interlocked.Read(ref _lastSnapshotQueueTick) >= 600)
                    {
                        Interlocked.Exchange(ref _snapshotDirty, 0);
                        Interlocked.Exchange(ref _lastSnapshotQueueTick, nowTick);
                        QueueSnapshotBackgroundWrite();
                    }
                }

                if (_disposed) break;
                if (didWork)
                {
                    Thread.Yield();
                    continue;
                }

                int waitMs = ComputeWorkerWaitMs();
                // Low-latency wake during active scroll: brief bounded spin (<0.7ms) before blocking cuts event-wake jitter.
                if (waitMs > 1 && Volatile.Read(ref _hasPendingMove) == 0 && _modeBActive && _engine.IsAnimating && !_sleepSuspended)
                {
                    long spinStart = Stopwatch.GetTimestamp();
                    long spinBudget = (long)(Stopwatch.Frequency * 0.0007);
                    while (Volatile.Read(ref _hasPendingMove) == 0 && Stopwatch.GetTimestamp() - spinStart < spinBudget && !_disposed)
                    {
                        Thread.SpinWait(20);
                    }
                    if (Volatile.Read(ref _hasPendingMove) != 0) continue;
                }
                if (waitMs > 0)
                {
                    _moveWakeEvent.WaitOne(waitMs);
                }
                // Sub-ms precision tail for manual Hz caps (WaitOne with timeBeginPeriod(1) is only ~0.5ms accurate).
                if (_settings.WindowSyncHzLimit > 0 && Volatile.Read(ref _hasPendingMove) != 0 && Volatile.Read(ref _pendingForceAll) == 0)
                {
                    long dueTs = Interlocked.Read(ref _manualDueTs);
                    long nTs = Stopwatch.GetTimestamp();
                    while (dueTs > nTs && dueTs - nTs < Stopwatch.Frequency / 400 && Volatile.Read(ref _hasPendingMove) != 0 && !_disposed)
                    {
                        Thread.SpinWait(40);
                        nTs = Stopwatch.GetTimestamp();
                    }
                }
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                DebugLogger.Log("ModeB", $"Worker loop error: {ex.Message}");
                Thread.Sleep(20);
            }
        }
    }

    private int ComputeWorkerWaitMs()
    {
        long now = Environment.TickCount64;
        int wait = 200;
        bool hasScheduled = false;
        lock (_timerLock)
        {
            foreach (var item in _scheduled)
            {
                hasScheduled = true;
                int ms = (int)(item.DueTick - now);
                if (ms < wait) wait = ms;
            }
        }
        // Sleep indefinitely (0 wakeups) when Mode B is inactive or sleeping and no timers are pending.
        if ((!_modeBActive || _sleepSuspended) && !hasScheduled && Volatile.Read(ref _hasPendingMove) == 0)
        {
            return Timeout.Infinite;
        }
        // Manual window Hz caps: wake just before the scheduled slot (the spin tail handles the sub-ms part).
        if (_modeBActive && Volatile.Read(ref _hasPendingMove) != 0 && _settings.WindowSyncHzLimit > 0)
        {
            long due = Interlocked.Read(ref _manualDueTs);
            long nowTs = Stopwatch.GetTimestamp();
            if (due > nowTs)
            {
                double msUntilDue = (due - nowTs) * 1000.0 / Stopwatch.Frequency;
                int dueMs = (int)Math.Floor(msUntilDue);
                if (dueMs < 0) dueMs = 0;
                if (dueMs < wait) wait = dueMs;
            }
            else
            {
                if (0 < wait) wait = 0;
            }
        }
        return Math.Clamp(wait, 0, 250);
    }

    private bool DrainCommands()
    {
        List<Action>? batch = null;
        lock (_cmdLock)
        {
            if (_commands.Count == 0) return false;
            batch = new List<Action>(_commands.Count);
            while (_commands.Count > 0) batch.Add(_commands.Dequeue());
        }
        foreach (var cmd in batch)
        {
            if (_disposed) break;
            try { cmd(); } catch (Exception ex) { DebugLogger.Log("ModeB", $"Worker cmd error: {ex.Message}"); }
        }
        return true;
    }

    private bool DrainDueTimers(long nowTick)
    {
        List<Action>? dueList = null;
        lock (_timerLock)
        {
            for (int i = _scheduled.Count - 1; i >= 0; i--)
            {
                if (_scheduled[i].DueTick <= nowTick)
                {
                    dueList ??= new List<Action>(4);
                    dueList.Add(_scheduled[i].Work);
                    _scheduled.RemoveAt(i);
                }
            }
        }
        if (dueList == null) return false;
        for (int i = dueList.Count - 1; i >= 0; i--)
        {
            if (_disposed) break;
            try { dueList[i](); } catch (Exception ex) { DebugLogger.Log("ModeB", $"Worker timer error: {ex.Message}"); }
        }
        return true;
    }

    private bool CheckPendingForeground()
    {
        long bits = Interlocked.Exchange(ref _pendingForegroundBits, 0);
        if (bits == 0) return false;
        bool userInit = Interlocked.Exchange(ref _pendingForegroundUserInitiated, 0) == 1;
        ProcessForegroundChanged(new IntPtr(bits), userInit);
        return true;
    }

    private int GetTargetMoveHz()
    {
        int refreshHz = Math.Clamp(_handlesProvider().RefreshRateHz, 60, 500);
        int limit = _settings.WindowSyncHzLimit;
        double baseHz = limit > 0 ? Math.Min(refreshHz, limit) : refreshHz;
        return (int)Math.Round(Math.Max(30.0, baseHz));
    }

    private double GetTargetMoveIntervalSeconds() => 1.0 / Math.Max(30.0, GetTargetMoveHz());

    #endregion

    #region Viewport Move Execution & Batch API

    private readonly List<ManagedWindow> _reuseSnapshot = new(64);
    private readonly List<ManagedWindow> _reuseRefreshSnapshot = new(64);
    private readonly List<ManagedWindow> _reuseOwned = new(32);
    private readonly List<WindowMoveItem> _reuseTargets = new(64);
    private readonly List<WindowMoveItem> _reuseBatch = new(64);
    private readonly HashSet<IntPtr> _reuseIncluded = new();
    private readonly HashSet<IntPtr> _reuseFailed = new();
    private readonly Dictionary<IntPtr, int> _ownerTargetMap = new();
    private readonly HashSet<IntPtr> _ownerParkedSet = new();
    private readonly HashSet<IntPtr> _knownHwndSet = new();

    private void ExecuteViewportMove(double viewportX, bool forceAll)
    {
        if (_disposed || !_modeBActive || _sleepSuspended) return;

        long tStart = Stopwatch.GetTimestamp();
        var dh = _handlesProvider();
        int screenW = dh.ScreenWidth;
        int screenLeft = dh.MonitorLeft;
        bool skipOffscreen = _settings.SkipOffscreenWindowsDuringScroll;
        int skippedOffscreen = 0;
        int skippedUnchanged = 0;
        long nowTick = Environment.TickCount64;

        List<ManagedWindow> snapshot = _reuseSnapshot;
        lock (_lock)
        {
            _lastViewportX = viewportX;
            snapshot.Clear();
            snapshot.AddRange(_managed.Values);
        }

        var targets = _reuseTargets;
        targets.Clear();
        var ownedList = _reuseOwned;
        ownedList.Clear();
        var ownerTargetMap = _ownerTargetMap;
        ownerTargetMap.Clear();
        var ownerParkedSet = _ownerParkedSet;
        ownerParkedSet.Clear();
        var knownHwnds = _knownHwndSet;
        knownHwnds.Clear();
        foreach (var w in snapshot) knownHwnds.Add(w.Hwnd);

        foreach (var w in snapshot)
        {
            if (w.Hwnd == _draggingHwnd || !w.CachedMovable || _uipiBlocked.ContainsKey(w.Hwnd)) continue;
            if (nowTick < w.HeavyThrottleUntilTick && w.LastMoveTimestamp != 0 && w.IsHeavyWinUi &&
                Stopwatch.GetElapsedTime(w.LastMoveTimestamp).TotalMilliseconds < 16)
            {
                skippedUnchanged++;
                continue;
            }

            // Owned dialogs/floating popups ride rigidly with their owner in pass 2 (never drift or park separately).
            if (w.OwnerHwnd != IntPtr.Zero && knownHwnds.Contains(w.OwnerHwnd))
            {
                ownedList.Add(w);
                continue;
            }

            int targetX = (int)Math.Round(_engine.VirtualToScreenXFast(w.VirtualX, viewportX));
            bool isFarOffscreen = (targetX + w.Width) < (screenLeft - OffscreenMarginPx) || targetX > (screenLeft + screenW + OffscreenMarginPx);
            bool alreadyOffscreen = (w.LastAppliedX + w.Width) <= screenLeft || w.LastAppliedX >= (screenLeft + screenW);

            if (skipOffscreen && isFarOffscreen && alreadyOffscreen)
            {
                // Window is already safely offscreen; leave it parked without issuing redundant Win32 moves.
                w.IsParked = true;
                ownerParkedSet.Add(w.Hwnd);
                ownerTargetMap[w.Hwnd] = targetX;
                skippedOffscreen++;
                continue;
            }

            // If target is far offscreen while window is STILL visibly on screen (fast scroll / jump), push it offscreen first, then park.
            bool parkAfterMove = skipOffscreen && isFarOffscreen;
            bool wasParked = w.IsParked;
            if (parkAfterMove) ownerParkedSet.Add(w.Hwnd);
            ownerTargetMap[w.Hwnd] = targetX;
            if (targetX == w.LastAppliedX && !wasParked)
            {
                w.IsParked = parkAfterMove;
                skippedUnchanged++;
                continue;
            }

            targets.Add(new WindowMoveItem(w, targetX, w.LastKnownY, parkAfterMove));
        }

        // Pass 2: owned popups follow their owner's exact frame target (rigid horizontal offset).
        foreach (var w in ownedList)
        {
            // Never move the dragged window, nor popups owned by it (Windows moves them with their owner).
            if (w.Hwnd == _draggingHwnd || w.OwnerHwnd == _draggingHwnd || !w.CachedMovable || _uipiBlocked.ContainsKey(w.Hwnd)) continue;
            // If the managed owner was not moved (maximized / minimized / UIPI-blocked), leave its popup attached in place!
            if (!ownerTargetMap.TryGetValue(w.OwnerHwnd, out int otx)) continue;

            int tx = otx + w.OffsetFromOwnerX;
            bool isFar = ownerParkedSet.Contains(w.OwnerHwnd) ||
                         (skipOffscreen && ((tx + w.Width) < (screenLeft - OffscreenMarginPx) || tx > (screenLeft + screenW + OffscreenMarginPx)));
            bool alreadyOffscreen = (w.LastAppliedX + w.Width) <= screenLeft || w.LastAppliedX >= (screenLeft + screenW);

            if (isFar && alreadyOffscreen)
            {
                w.IsParked = true;
                skippedOffscreen++;
                continue;
            }

            bool parkAfterMove = isFar;
            bool wasParked = w.IsParked;
            if (tx == w.LastAppliedX && !wasParked)
            {
                w.IsParked = parkAfterMove;
                skippedUnchanged++;
                continue;
            }
            targets.Add(new WindowMoveItem(w, tx, w.LastKnownY, parkAfterMove));
        }

        string slowestName = "-";
        double slowestMs = 0;
        _isApplyingBatch = 1;
        try
        {
            if (targets.Count > 0)
            {
                // DWM composited surfaces on Windows 11 translate cleanly with SWP_NOREDRAW; avoiding a forced
                // full-window repaint storm on settle eliminates the visible end-of-scroll hitch.
                (slowestName, slowestMs) = ApplyWindowMoves(targets, noRedraw: !forceAll, failedSet: _reuseFailed);
                CommitMoveResults(targets, _reuseFailed);
            }
        }
        finally
        {
            _isApplyingBatch = 0;
        }

        double workMs = Stopwatch.GetElapsedTime(tStart).TotalMilliseconds;
        UpdateAdaptiveGovernor(workMs, targets.Count);

        var t = DebugLogger.Telemetry;
        t.LastWinWorkMs = workMs;
        t.LastWinMovedCount = targets.Count;
        t.LastWinSkippedOffscreen = skippedOffscreen;
        t.LastWinSkippedUnchanged = skippedUnchanged;
        t.LastWinSlowestName = targets.Count > 0 ? slowestName : "-";
        t.LastWinSlowestMs = targets.Count > 0 ? slowestMs : 0;
#if DEBUG
        if (SpringTrace.Enabled) SpringTrace.Batch(viewportX, workMs, targets.Count);
#endif
    }

    private void CommitMoveResults(List<WindowMoveItem> items, HashSet<IntPtr>? failedSet)
    {
        long nowTs = Stopwatch.GetTimestamp();
        foreach (var item in items)
        {
            if (failedSet != null && failedSet.Contains(item.Win.Hwnd)) continue;
            var w = item.Win;
            w.LastAppliedX = item.TargetX;
            w.LastKnownY = item.CurrentY;
            w.IsParked = item.IsParkTarget;
            w.LastMoveTimestamp = nowTs;
        }
    }

    private void UpdateAdaptiveGovernor(double workMs, int movedCount)
    {
        _moveCostEmaMs = _moveCostEmaMs * 0.85 + workMs * 0.15;
    }

    private readonly HashSet<IntPtr> _lastBatchDispatched = new();

    private (string SlowestName, double SlowestMs) ApplyWindowMoves(
        List<WindowMoveItem> moves,
        bool forceAsyncOnly = false,
        bool noRedraw = false,
        HashSet<IntPtr>? failedSet = null)
    {
        failedSet?.Clear();
        _lastBatchDispatched.Clear();
        string slowestName = "-";
        double slowestMs = 0;
        bool useAsyncOnly = forceAsyncOnly || _settings.WindowMoveMode == WindowMoveMode.AsyncSWP;
        uint deferFlags = noRedraw ? PureDeferNoRedrawFlags : PureDeferFlags;

        if (!useAsyncOnly)
        {
            long bt0 = Stopwatch.GetTimestamp();
            var batch = _reuseBatch;
            batch.Clear();
            foreach (var m in moves)
            {
                if (!_uipiBlocked.ContainsKey(m.Win.Hwnd) && !_deferBlacklist.ContainsKey(m.Win.Hwnd)) batch.Add(m);
            }

            int rounds = 0;
            while (batch.Count > 0 && rounds < 4)
            {
                rounds++;
                IntPtr hdwp = Win32.BeginDeferWindowPos(batch.Count);
                if (hdwp == IntPtr.Zero) break; // Remaining items fall through to non-blocking async SWP

                bool failed = false;
                IntPtr failedHwnd = IntPtr.Zero;
                string failedProc = "-";
                int failErr = 0;
                IntPtr cur = hdwp;

                foreach (var item in batch)
                {
                    IntPtr next = Win32.DeferWindowPos(cur, item.Win.Hwnd, IntPtr.Zero, item.TargetX, item.CurrentY, 0, 0, deferFlags);
                    if (next == IntPtr.Zero)
                    {
                        failErr = Marshal.GetLastWin32Error();
                        failed = true;
                        failedHwnd = item.Win.Hwnd;
                        failedProc = item.Win.ProcessName;
                        // MSDN: abandon failed HDWP without EndDeferWindowPos -> zero partial commits, zero double-moves.
                        break;
                    }
                    cur = next;
                }

                if (failed)
                {
                    batch.RemoveAll(m => m.Win.Hwnd == failedHwnd);
                    if (failErr == 5)
                    {
                        _uipiBlocked[failedHwnd] = 1;
                        failedSet?.Add(failedHwnd);
                    }
                    else if (failErr == 1400)
                    {
                        lock (_lock) _managed.Remove(failedHwnd);
                        failedSet?.Add(failedHwnd);
                    }
                    else
                    {
                        _deferBlacklist[failedHwnd] = 1; // Excluded from future batches; dispatched via non-blocking async SWP below.
                    }

                    if (nowTickMinusLastLog(ref _lastDeferFailLogTick, 5000))
                    {
                        DebugLogger.Log("ModeB", $"Defer excluded 1 HWND '{failedProc}' err={failErr} (HDWP abandoned cleanly, no double-move); remainingBatch={batch.Count}");
                    }
                    continue;
                }

                bool ended = Win32.EndDeferWindowPos(cur);
                if (ended)
                {
                    foreach (var item in batch) _lastBatchDispatched.Add(item.Win.Hwnd);
                    slowestMs = Stopwatch.GetElapsedTime(bt0).TotalMilliseconds;
                    slowestName = $"Atomic({batch.Count})";
                }
                else if (nowTickMinusLastLog(ref _lastDeferFailLogTick, 5000))
                {
                    DebugLogger.Log("ModeB", $"EndDeferWindowPos failed err={Marshal.GetLastWin32Error()}; issuing non-blocking async positions");
                }
                break;
            }
        }

        // Fallback for items not covered by a successful atomic batch: use PureAsyncFlags for defer-blacklisted or
        // async-only windows so a hung/incompatible target can never freeze the dedicated worker thread.
        foreach (var item in moves)
        {
            var w = item.Win;
            if (_lastBatchDispatched.Contains(w.Hwnd) || _uipiBlocked.ContainsKey(w.Hwnd)) continue;

            uint moveFlags = (useAsyncOnly || _deferBlacklist.ContainsKey(w.Hwnd)) ? PureAsyncFlags : deferFlags;
            long t0 = Stopwatch.GetTimestamp();
            bool ok = Win32.SetWindowPos(w.Hwnd, IntPtr.Zero, item.TargetX, item.CurrentY, 0, 0, moveFlags);
            double ms = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            if (ms > slowestMs)
            {
                slowestMs = ms;
                slowestName = w.ProcessName;
            }
            if (!ok)
            {
                failedSet?.Add(w.Hwnd);
                int err = Marshal.GetLastWin32Error();
                if (err == 5) _uipiBlocked[w.Hwnd] = 1;
                else if (err == 1400) lock (_lock) _managed.Remove(w.Hwnd);
            }
            else if (w.IsHeavyWinUi && ms >= 2.0)
            {
                w.HeavyThrottleUntilTick = Environment.TickCount64 + 1500;
            }
        }

        _lastBatchDispatched.Clear();
        return (slowestName, slowestMs);
    }

    private static bool nowTickMinusLastLog(ref long lastField, int intervalMs)
    {
        long now = Environment.TickCount64;
        if (now - Interlocked.Read(ref lastField) < intervalMs) return false;
        Interlocked.Exchange(ref lastField, now);
        return true;
    }

    #endregion

    #region State Refresh, Scanning & Adoption (Worker-Only)

    private void RefreshSingleWindowState(ManagedWindow w, long nowTick)
    {
        if (!Win32.IsWindow(w.Hwnd))
        {
            lock (_lock) _managed.Remove(w.Hwnd);
            _uipiBlocked.TryRemove(w.Hwnd, out _);
            _deferBlacklist.TryRemove(w.Hwnd, out _);
            return;
        }

        bool movable = Win32.IsWindowVisible(w.Hwnd) &&
                       !Win32.IsIconic(w.Hwnd) &&
                       !Win32.IsZoomed(w.Hwnd) &&
                       !IsCloaked(w.Hwnd);

        if (movable && Win32.GetWindowRect(w.Hwnd, out var rc) && rc.Width >= MinWindowSizePx && rc.Height >= MinWindowSizePx)
        {
            if (rc.Width != w.Width || rc.Height != w.Height)
            {
                double centerVirt = w.VirtualX + w.Width * 0.5;
                w.Width = rc.Width;
                w.Height = rc.Height;
                w.VirtualX = centerVirt - rc.Width * 0.5;
            }
            w.LastKnownY = rc.Top;

            // Detect deliberate external/user window moves ONLY when spring is idle, enough time has passed
            // for any in-flight batch to land, window is NOT parked offscreen by us, AND position is stable
            // across two consecutive checks (prevents re-anchoring lagging targets into wrong ring positions).
            if (!w.IsParked && w.Hwnd != _draggingHwnd &&
                !_engine.IsAnimating && Stopwatch.GetElapsedTime(w.LastMoveTimestamp).TotalMilliseconds > 350)
            {
                if (Math.Abs(rc.Left - w.LastAppliedX) > 12)
                {
                    if (w.CandidateExternalX != int.MinValue &&
                        Math.Abs(rc.Left - w.CandidateExternalX) <= 2 &&
                        nowTick - w.CandidateExternalTick >= 120)
                    {
                        w.IsParked = false;
                        w.LastAppliedX = rc.Left;
                        w.VirtualX = _engine.ScreenToVirtualX(rc.Left + rc.Width * 0.5) - rc.Width * 0.5;
                        w.OrigX = rc.Left;
                        w.OrigY = rc.Top;
                        w.CandidateExternalX = int.MinValue;
                        if (w.OwnerHwnd != IntPtr.Zero && Win32.GetWindowRect(w.OwnerHwnd, out var orc2))
                        {
                            w.OffsetFromOwnerX = rc.Left - orc2.Left;
                        }
                    }
                    else
                    {
                        w.CandidateExternalX = rc.Left;
                        w.CandidateExternalTick = nowTick;
                    }
                }
                else
                {
                    w.CandidateExternalX = int.MinValue;
                }
            }
        }

        w.CachedMovable = movable && w.Hwnd != _draggingHwnd;
        w.LastStateCheckTick = nowTick;
        w.NeedsImmediateStateCheck = false;
    }

    private bool RefreshBatchOfWindowStates(out int refreshed)
    {
        refreshed = 0;
        if (_sleepSuspended || _modeBActive == false) return false;

        var snapshot = _reuseRefreshSnapshot;
        lock (_lock)
        {
            snapshot.Clear();
            snapshot.AddRange(_managed.Values);
        }

        long now = Environment.TickCount64;
        int budget = 4;
        foreach (var w in snapshot)
        {
            if (budget <= 0) break;
            if (w.NeedsImmediateStateCheck || now - w.LastStateCheckTick >= 500)
            {
                RefreshSingleWindowState(w, now);
                refreshed++;
                budget--;
            }
        }
        return true;
    }

    private void ReconcileExternalWindowPositions()
    {
        var snapshot = _reuseRefreshSnapshot;
        lock (_lock)
        {
            snapshot.Clear();
            snapshot.AddRange(_managed.Values);
        }
        long now = Environment.TickCount64;
        foreach (var w in snapshot) RefreshSingleWindowState(w, now);
    }

    private (List<ManagedWindow> Found, Dictionary<IntPtr, string> Excluded) EnumerateEligibleWindows()
    {
        var found = new List<ManagedWindow>();
        var excluded = new Dictionary<IntPtr, string>();
        Win32.EnumWindows((hwnd, _) =>
        {
            if (TryClassifyEligible(hwnd, out var info, out string excludeReason))
            {
                found.Add(info);
            }
            else if (!string.IsNullOrEmpty(excludeReason) && excluded.Count < 16)
            {
                excluded[hwnd] = $"{GetProcessNameCached(hwnd)}[{Win32.GetClassNameString(hwnd)}]({excludeReason})";
            }
            return true;
        }, IntPtr.Zero);
        return (found, excluded);
    }

    private void MergeEligibleIntoManagedLocked(
        List<ManagedWindow> found,
        Dictionary<IntPtr, string> excluded,
        double viewportX)
    {
        _lastExcludedSample.Clear();
        foreach (var kv in excluded) _lastExcludedSample[kv.Key] = kv.Value;

        var foundHwnds = new HashSet<IntPtr>();
        long now = Environment.TickCount64;
        foreach (var info in found)
        {
            foundHwnds.Add(info.Hwnd);
            if (_managed.TryGetValue(info.Hwnd, out var existing))
            {
                existing.Title = info.Title;
                if (existing.Width != info.Width || existing.Height != info.Height)
                {
                    double centerVirt = existing.VirtualX + existing.Width * 0.5;
                    existing.Width = info.Width;
                    existing.Height = info.Height;
                    existing.VirtualX = centerVirt - info.Width * 0.5;
                }
                existing.LastKnownY = info.LastKnownY;
                existing.CachedMovable = true;
                existing.LastStateCheckTick = now;
            }
            else
            {
                info.CachedMovable = true;
                info.LastStateCheckTick = now;
                info.VirtualX = _engine.ScreenToVirtualX(info.OrigX + info.Width * 0.5) - info.Width * 0.5;
                info.LastAppliedX = info.OrigX;
                info.IsParked = false;
                _managed[info.Hwnd] = info;
            }
        }

        // Windows that became maximized / cloaked / minimized are excluded from active motion,
        // but NEVER freeze an already-managed window simply because Mode B scrolled it onto a secondary monitor.
        var toRemove = new List<IntPtr>();
        foreach (var kv in _managed)
        {
            if (!Win32.IsWindow(kv.Key))
            {
                toRemove.Add(kv.Key);
            }
            else if (!foundHwnds.Contains(kv.Key) && kv.Value.Hwnd != _draggingHwnd)
            {
                bool stillMovable = Win32.IsWindowVisible(kv.Key) &&
                                    !Win32.IsIconic(kv.Key) &&
                                    !Win32.IsZoomed(kv.Key) &&
                                    !IsCloaked(kv.Key);
                if (!stillMovable) kv.Value.CachedMovable = false;
            }
        }
        foreach (var h in toRemove)
        {
            _managed.Remove(h);
            _uipiBlocked.TryRemove(h, out _);
            _deferBlacklist.TryRemove(h, out _);
        }
    }

    private int _sweepScanRunning;

    private void QueueBackgroundSweep()
    {
        if (_disposed || !_modeBActive || _sleepSuspended) return;
        if (Interlocked.CompareExchange(ref _sweepScanRunning, 1, 0) != 0) return;
        int epoch = Volatile.Read(ref _modeEpoch);

        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                if (_disposed || !_modeBActive || epoch != Volatile.Read(ref _modeEpoch)) return;
                var (found, excluded) = EnumerateEligibleWindows();
                EnqueueCommand(() =>
                {
                    if (!_modeBActive || _sleepSuspended || epoch != Volatile.Read(ref _modeEpoch)) return;
                    MergeSweepResultsOnWorker(found, excluded);
                });
            }
            catch (Exception ex) { DebugLogger.Log("ModeB", $"Background sweep failed: {ex.Message}"); }
            finally { Interlocked.Exchange(ref _sweepScanRunning, 0); }
        });
    }

    private void MergeSweepResultsOnWorker(List<ManagedWindow> found, Dictionary<IntPtr, string> excluded)
    {
        double vp = _engine.CurrentViewportX;
        int before, after;
        lock (_lock)
        {
            before = _managed.Count;
            MergeEligibleIntoManagedLocked(found, excluded, vp);
            after = _managed.Count;
        }
        if (after != before)
        {
            QueueSnapshotSave();
            // Never inject a forced batch into an active scroll animation (settle does the final exact pass).
            if (!_engine.IsAnimating) ApplyViewport(vp, forceAll: true);
        }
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
        if (Win32.IsZoomed(hwnd)) { excludeReason = "Maximized"; return false; }
        if (IsCloaked(hwnd)) { excludeReason = "Cloaked"; return false; }

        string cls = Win32.GetClassNameString(hwnd);
        if (ExcludedClasses.Contains(cls)) { excludeReason = "ShellOrOverlayClass"; return false; }

        if (!Win32.GetWindowRect(hwnd, out var rc)) return false;
        int w = rc.Width;
        int h = rc.Height;
        if (w < MinWindowSizePx || h < MinWindowSizePx) return false;

        uint ex = Win32.GetWindowLong(hwnd, Win32.GWL_EXSTYLE);
        if ((ex & Win32.WS_EX_TRANSPARENT) != 0) { excludeReason = "TransparentOverlay"; return false; }

        bool hasCaption = (style & Win32.WS_CAPTION) == Win32.WS_CAPTION;
        bool isNoActivate = (ex & Win32.WS_EX_NOACTIVATE) != 0;
        bool isTopMost = (ex & Win32.WS_EX_TOPMOST) != 0;
        bool isToolWindow = (ex & Win32.WS_EX_TOOLWINDOW) != 0;

        if (isNoActivate && !hasCaption) { excludeReason = "NoActivateHUD"; return false; }

        string proc = GetProcessNameCached(pid);
        if (NeverManageProcessNames.Contains(proc)) { excludeReason = "ShellProcess"; return false; }
        if (OverlayProcessNames.Contains(proc) && !hasCaption) { excludeReason = "KnownGpuOverlay"; return false; }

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

        if (rc.Left <= dh.MonitorLeft && rc.Top <= dh.MonitorTop &&
            rc.Right >= dh.MonitorLeft + dh.ScreenWidth && rc.Bottom >= dh.MonitorTop + dh.ScreenHeight)
        {
            excludeReason = "Fullscreen";
            return false;
        }

        string title = Win32.GetWindowTextSafe(hwnd, 25);
        if (cls == "ApplicationFrameWindow" && string.IsNullOrEmpty(title)) { excludeReason = "EmptyUwpShell"; return false; }

        bool isFloater = isTopMost || isToolWindow || !hasCaption;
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
            OwnerHwnd = Win32.GetWindow(hwnd, Win32.GW_OWNER),
            OrigX = rc.Left, // Keep true original position (no silent clamp) for accurate user placement restore
            OrigY = rc.Top,
            Width = w,
            Height = h,
            LastAppliedX = rc.Left,
            LastKnownY = rc.Top
        };
        if (info.OwnerHwnd != IntPtr.Zero && Win32.GetWindowRect(info.OwnerHwnd, out var ownerRc))
        {
            info.OffsetFromOwnerX = info.OrigX - ownerRc.Left;
        }
        return true;
    }

    private bool DrainPendingAdoptions()
    {
        int count = 0;
        while (_pendingAdoptQueue.TryDequeue(out IntPtr hwnd))
        {
            if (!_modeBActive || _sleepSuspended) return count > 0;
            TryAdoptNewWindowOnWorker(hwnd);
            count++;
            if (count >= 8) break;
        }
        return count > 0;
    }

    private bool TryAdoptNewWindowOnWorker(IntPtr hwnd)
    {
        if (!Win32.IsWindow(hwnd))
        {
            _adoptRetries.Remove(hwnd);
            _adoptInFlight.Remove(hwnd);
            return true;
        }
        lock (_lock)
        {
            if (_managed.ContainsKey(hwnd))
            {
                _adoptRetries.Remove(hwnd);
                _adoptInFlight.Remove(hwnd);
                return true;
            }
        }

        if (!TryClassifyEligible(hwnd, out var info, out _))
        {
            // Retry at most 2 times (bounded!) via worker timer queue for windows still completing first-frame creation.
            int retries = _adoptRetries.TryGetValue(hwnd, out int r) ? r : 0;
            if (retries < 2)
            {
                if (_adoptInFlight.Add(hwnd))
                {
                    _adoptRetries[hwnd] = retries + 1;
                    IntPtr captured = hwnd;
                    int epoch = Volatile.Read(ref _modeEpoch);
                    ScheduleOnWorker(retries == 0 ? 180 : 450, () =>
                    {
                        _adoptInFlight.Remove(captured);
                        if (_disposed || !_modeBActive || epoch != Volatile.Read(ref _modeEpoch)) return;
                        TryAdoptNewWindowOnWorker(captured);
                    });
                }
            }
            else
            {
                _adoptRetries.Remove(hwnd);
                _adoptInFlight.Remove(hwnd);
            }
            return false;
        }

        var h = _handlesProvider();
        int screenW = h.ScreenWidth;
        int workW = h.WorkWidth;
        int workH = h.WorkHeight;
        int workLeft = h.WorkLeft;
        int workTop = h.WorkTop;

        int targetLeft = info.OrigX;
        int targetTop = info.OrigY;
        // Spawned off primary physical monitor -> bring into current visible viewport so user sees it immediately.
        bool spawnedOffScreen = info.OrigX + info.Width < h.MonitorLeft + 40 || info.OrigX > h.MonitorLeft + screenW - 40;
        if (spawnedOffScreen)
        {
            targetLeft = ClampSafeWindowX(workLeft + (workW - info.Width) / 2, info.Width, workLeft, workW);
            targetTop = ClampSafeWindowY(targetTop, info.Height, workTop, workH);
            bool movedOk = Win32.SetWindowPos(hwnd, IntPtr.Zero, targetLeft, targetTop, 0, 0, PureAsyncFlags);
            if (!movedOk)
            {
                if (Marshal.GetLastWin32Error() == 5) _uipiBlocked[hwnd] = 1;
                targetLeft = info.OrigX;
                targetTop = info.OrigY;
            }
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
        _adoptRetries.Remove(hwnd);
        _adoptInFlight.Remove(hwnd);

        QueueSnapshotSave();
        DebugLogger.Log("ModeB", $"Adopted window '{info.ProcessName}' ({Trunc(info.Title, 30)}) @ screenX={targetLeft}, virtX={info.VirtualX:F0} (floater={info.IsFloater})");
        return true;
    }

    private void FocusWindowOnRestore(IntPtr hwnd)
    {
        int epoch = Volatile.Read(ref _modeEpoch);
        lock (_lock)
        {
            if (_managed.TryGetValue(hwnd, out var mw))
            {
                mw.CachedMovable = true;
                mw.LastStateCheckTick = 0;
                mw.NeedsImmediateStateCheck = true;
            }
        }
        ScheduleOnWorker(50, () =>
        {
            if (_disposed || !_modeBActive || epoch != Volatile.Read(ref _modeEpoch)) return;
            if (Win32.IsWindow(hwnd) && !Win32.IsIconic(hwnd) && Win32.GetWindowRect(hwnd, out var rc))
            {
                var h = _handlesProvider();
                bool visibleOnPrimary = RectOverlapsWorkAreaEnough(rc, h.WorkLeft, h.WorkTop, h.WorkWidth, h.WorkHeight, Math.Max(1, rc.Width));
                if (visibleOnPrimary)
                {
                    lock (_lock)
                    {
                        if (_managed.TryGetValue(hwnd, out var mw))
                        {
                            // Re-anchor restored on-screen window to current viewport so next wheel scroll never teleports it away.
                            mw.LastAppliedX = rc.Left;
                            mw.LastKnownY = rc.Top;
                            mw.IsParked = false;
                            mw.VirtualX = _engine.ScreenToVirtualX(rc.Left + rc.Width * 0.5) - rc.Width * 0.5;
                            mw.LastMoveTimestamp = Stopwatch.GetTimestamp();
                        }
                    }
                }
            }
            if (Win32.GetForegroundWindow() == hwnd)
            {
                Volatile.Write(ref _pendingForegroundBits, hwnd.ToInt64());
                Volatile.Write(ref _pendingForegroundUserInitiated, 1);
                SafeWakeWorker();
            }
        });
    }

    #endregion

    #region Foreground Focus Glide (Worker-Only)

    public void HandleForegroundChanged(IntPtr fgHwnd)
    {
        if (!_modeBActive || _disposed || _sleepSuspended || _draggingHwnd != IntPtr.Zero || _isApplyingBatch != 0) return;
        if (fgHwnd == IntPtr.Zero || !Win32.IsWindow(fgHwnd)) return;
        Volatile.Write(ref _pendingForegroundBits, fgHwnd.ToInt64());
        SafeWakeWorker();
    }

    private void ProcessForegroundChanged(IntPtr fgHwnd, bool userInitiatedOverride)
    {
        // Never let a background foreground-change auto-glide hijack active wheel/spring scrolling.
        if (!_modeBActive || _sleepSuspended || _draggingHwnd != IntPtr.Zero || _engine.IsAnimating) return;
        if (fgHwnd == IntPtr.Zero || !Win32.IsWindow(fgHwnd)) return;

        Win32.GetWindowThreadProcessId(fgHwnd, out uint pid);
        if (pid == _ownPid) return;
        if (Win32.IsIconic(fgHwnd) || Win32.IsZoomed(fgHwnd) || IsCloaked(fgHwnd)) return;

        ManagedWindow? managed;
        double currentVp;
        bool newlyAdopted = false;
        lock (_lock)
        {
            _managed.TryGetValue(fgHwnd, out managed);
            currentVp = _lastViewportX;
        }

        if (managed == null)
        {
            if (!TryClassifyEligible(fgHwnd, out managed, out _)) return;
            managed.VirtualX = _engine.ScreenToVirtualX(managed.OrigX + managed.Width * 0.5) - managed.Width * 0.5;
            lock (_lock)
            {
                if (_managed.TryGetValue(fgHwnd, out var existing)) managed = existing;
                else
                {
                    _managed[fgHwnd] = managed;
                    newlyAdopted = true;
                }
            }
            if (newlyAdopted) QueueSnapshotSave();
        }

        if (!Win32.GetWindowRect(fgHwnd, out var rc) || rc.Width < MinWindowSizePx || rc.Height < MinWindowSizePx) return;
        lock (_lock)
        {
            managed.CachedMovable = true;
            managed.LastStateCheckTick = Environment.TickCount64;
            managed.NeedsImmediateStateCheck = false;
        }

        var h = _handlesProvider();
        int screenLeft = h.MonitorLeft;
        int screenW = h.ScreenWidth;

        int visLeft = Math.Max(screenLeft, rc.Left);
        int visRight = Math.Min(screenLeft + screenW, rc.Right);
        int visW = Math.Max(0, visRight - visLeft);
        int winW = Math.Max(1, rc.Width);
        int centerX = rc.Left + winW / 2;

        bool mostlyOffScreen = managed.IsParked ||
                               visW < Math.Min(winW * 0.45, 220) ||
                               centerX < screenLeft || centerX > screenLeft + screenW;
        if (!mostlyOffScreen) return;

        double winVirtCenter = managed.VirtualX + winW * 0.5;
        double targetVp = winVirtCenter - screenW * 0.5;
        if (_settings.BoundaryMode == BoundaryMode.WrapAround)
        {
            targetVp = VirtualSpaceEngine.WrapSigned(targetVp, _engine.TotalWidth);
        }
        if (Math.Abs(VirtualSpaceEngine.WrapSigned(targetVp - currentVp, _engine.TotalWidth)) < 4.0) return;

        long suppressUntil = Volatile.Read(ref _suppressFocusGlideUntilTick);
        bool isUserInitiated = userInitiatedOverride || IsUserInitiatedFocusSwitch();
        // Only auto-glide to an off-screen window on explicit user switch (taskbar click or Alt+Tab / Win+Tab).
        // Closing or minimizing a window on another screen passively shifts focus to an old window on Screen 1;
        // never jump the user back to Screen 1 on passive focus fallback!
        if (!isUserInitiated || Environment.TickCount64 <= suppressUntil)
        {
            DebugLogger.Log("ModeB", $"Suppressed passive focus-glide (fg='{Win32.GetClassNameString(fgHwnd)}', userInit={isUserInitiated}).");
            return;
        }

        DebugLogger.Log("ModeB", $"Focus glide -> '{managed.ProcessName}' targetVp={targetVp:F0} ({FocusGlideDurationMs}ms Ease-Out)");
        _engine.ScrollTo(targetVp, easeOutDurationMs: FocusGlideDurationMs);
    }

    private static bool IsUserInitiatedFocusSwitch()
    {
        if ((Win32.GetAsyncKeyState(Win32.VK_MENU) & 0x8000) != 0) return true;
        if ((Win32.GetAsyncKeyState(Win32.VK_LWIN) & 0x8000) != 0 || (Win32.GetAsyncKeyState(Win32.VK_RWIN) & 0x8000) != 0) return true;

        if (Win32.GetCursorPos(out var pt))
        {
            IntPtr hit = Win32.WindowFromPoint(pt);
            if (hit != IntPtr.Zero)
            {
                IntPtr root = Win32.GetAncestor(hit, Win32.GA_ROOT);
                string rootCls = Win32.GetClassNameString(root);
                string cls = Win32.GetClassNameString(hit);
                if (rootCls is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "XamlExplorerHostIslandWindow" or "MultitaskingViewFrame" or "TaskListThumbnailWnd") return true;
                if (cls is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "NotifyIconOverflowWindow") return true;
            }
        }
        return false;
    }

    #endregion

    #region Pullback & Crash Recovery

    private static bool IsRectVisibleOnAnyPhysicalMonitor(Win32.RECT rc, int cw)
    {
        IntPtr mon = Win32.MonitorFromRect(ref rc, Win32.MONITOR_DEFAULTTONULL);
        if (mon == IntPtr.Zero) return false;
        var mi = new Win32.MONITORINFOEX { cbSize = Marshal.SizeOf<Win32.MONITORINFOEX>() };
        if (!Win32.GetMonitorInfo(mon, ref mi)) return true;
        var wr = mi.rcWork;
        // UltraSmooth: a window hanging almost entirely off the left/right screen edge (e.g. only 120px sliver visible)
        // is NOT considered safely visible on exit — pull it back so the user can actually grab its title bar.
        int minVis = Math.Min(cw, Math.Max(180, cw * 45 / 100));
        int overlapW = Math.Max(0, Math.Min(rc.Right, wr.Right) - Math.Max(rc.Left, wr.Left));
        int overlapH = Math.Max(0, Math.Min(rc.Bottom, wr.Bottom) - Math.Max(rc.Top, wr.Top));
        bool titleBarReachable = rc.Top >= wr.Top - 5 && rc.Top < wr.Bottom - 40;
        return overlapW >= minVis && overlapH >= 60 && titleBarReachable;
    }

    private static bool EnsureMinimizedNormalRectSafe(IntPtr hwnd, int origX, int origY, int workLeft, int workTop, int workW, int workH)
    {
        var wp = new Win32.WINDOWPLACEMENT { length = Marshal.SizeOf<Win32.WINDOWPLACEMENT>() };
        if (!Win32.GetWindowPlacement(hwnd, ref wp)) return false;
        int w = Math.Max(1, wp.rcNormalPosition.Width);
        int h = Math.Max(1, wp.rcNormalPosition.Height);
        if (RectOverlapsWorkAreaEnough(wp.rcNormalPosition, workLeft, workTop, workW, workH, w)) return false;
        int safeX = ClampSafeWindowX(origX, w, workLeft, workW);
        int safeY = ClampSafeWindowY(origY, h, workTop, workH);
        wp.rcNormalPosition = new Win32.RECT { Left = safeX, Top = safeY, Right = safeX + w, Bottom = safeY + h };
        return Win32.SetWindowPlacement(hwnd, ref wp);
    }

    private int PullAllWindowsBackToSafeScreenCore(bool forModeBExit, bool allowWorkerBuffers = true)
    {
        var h = _handlesProvider();
        int workW = Math.Max(320, h.WorkWidth);
        int workH = Math.Max(240, h.WorkHeight);
        int workLeft = h.WorkLeft;
        int workTop = h.WorkTop;

        List<ManagedWindow> snapshot;
        lock (_lock)
        {
            snapshot = new List<ManagedWindow>(_managed.Values);
            if (forModeBExit) _managed.Clear();
        }

        int pulledCount = 0;
        var moves = new List<WindowMoveItem>();
        foreach (var w in snapshot)
        {
            if (!Win32.IsWindow(w.Hwnd) || Win32.IsZoomed(w.Hwnd)) continue;
            if (_uipiBlocked.ContainsKey(w.Hwnd)) continue;
            if (Win32.IsIconic(w.Hwnd))
            {
                if (EnsureMinimizedNormalRectSafe(w.Hwnd, w.OrigX, w.OrigY, workLeft, workTop, workW, workH)) pulledCount++;
                continue;
            }
            if (!Win32.GetWindowRect(w.Hwnd, out var rc)) continue;
            int cw = Math.Max(1, rc.Width);
            int ch = Math.Max(1, rc.Height);

            bool visibleSomewhere = IsRectVisibleOnAnyPhysicalMonitor(rc, cw);
            bool visibleOnPrimary = RectOverlapsWorkAreaEnough(rc, workLeft, workTop, workW, workH, cw);
            bool pushedOffPrimaryByModeB = !visibleOnPrimary && Math.Abs(rc.Left - w.OrigX) > 20;
            bool needsPull = forModeBExit ? (!visibleSomewhere || pushedOffPrimaryByModeB) : !visibleOnPrimary;

            if (needsPull)
            {
                int safeX = ClampSafeWindowX(w.OrigX, cw, workLeft, workW);
                int safeY = ClampSafeWindowY(w.OrigY, ch, workTop, workH);
                moves.Add(new WindowMoveItem(w, safeX, safeY, false));
                w.LastAppliedX = safeX;
                w.LastKnownY = safeY;
                w.IsParked = false;
                if (!forModeBExit)
                {
                    w.VirtualX = _engine.ScreenToVirtualX(safeX + cw * 0.5) - cw * 0.5;
                    w.CachedMovable = true;
                }
            }
        }

        if (moves.Count > 0)
        {
            if (allowWorkerBuffers)
            {
                // Non-blocking SWP_ASYNCWINDOWPOS pullback so recovery never hangs on a busy target app.
                ApplyWindowMoves(moves, forceAsyncOnly: true);
            }
            else
            {
                // Timeout fallback runs on UI thread: never touch worker-owned _lastBatchDispatched/_reuseBatch!
                foreach (var item in moves)
                {
                    Win32.SetWindowPos(item.Win.Hwnd, IntPtr.Zero, item.TargetX, item.CurrentY, 0, 0, PureAsyncFlags);
                }
            }
            pulledCount += moves.Count;
        }

        if (forModeBExit)
        {
            lock (_snapshotFileLock)
            {
                _snapshotDisabled = true;
                Interlocked.Increment(ref _snapshotGen);
                StatePersistence.ClearWindowSnapshot();
            }
        }
        else
        {
            QueueSnapshotSave();
        }
        return pulledCount;
    }

    private static bool RectOverlapsWorkAreaEnough(Win32.RECT rc, int workLeft, int workTop, int workW, int workH, int cw)
    {
        int minVis = Math.Min(120, Math.Max(48, cw / 2));
        int overlapW = Math.Max(0, Math.Min(rc.Right, workLeft + workW) - Math.Max(rc.Left, workLeft));
        int overlapH = Math.Max(0, Math.Min(rc.Bottom, workTop + workH) - Math.Max(rc.Top, workTop));
        return overlapW >= minVis && overlapH >= 40;
    }

    public static int RecoverWindowsFromCrashSnapshot()
    {
        try
        {
            // Cross-instance safety: if another live LooongWindow instance currently holds running.lock, never touch its windows.
            int lockPid = StatePersistence.GetRunLockPid();
            if (lockPid > 0 && lockPid != Environment.ProcessId)
            {
                try
                {
                    string selfName = Process.GetCurrentProcess().ProcessName;
                    using var proc = Process.GetProcessById(lockPid);
                    if (!proc.HasExited && string.Equals(proc.ProcessName, selfName, StringComparison.OrdinalIgnoreCase))
                    {
                        return 0;
                    }
                }
                catch { }
            }
        }
        catch { }

        var snapshot = StatePersistence.LoadWindowSnapshot();
        if (snapshot == null || snapshot.Windows.Count == 0) return 0;

        int workLeft = snapshot.WorkLeft;
        int workTop = snapshot.WorkTop;
        int workW = snapshot.WorkWidth > 0 ? snapshot.WorkWidth : 1920;
        int workH = snapshot.WorkHeight > 0 ? snapshot.WorkHeight : 1080;
        IntPtr hMon = Win32.MonitorFromPoint(new Win32.POINT(0, 0), Win32.MONITOR_DEFAULTTOPRIMARY);
        if (hMon != IntPtr.Zero)
        {
            var mi = new Win32.MONITORINFOEX { cbSize = Marshal.SizeOf<Win32.MONITORINFOEX>() };
            if (Win32.GetMonitorInfo(hMon, ref mi) && mi.rcWork.Width > 0)
            {
                workLeft = mi.rcWork.Left;
                workTop = mi.rcWork.Top;
                workW = mi.rcWork.Width;
                workH = mi.rcWork.Height;
            }
        }

        int recovered = 0;
        bool anyFailed = false;
        foreach (var saved in snapshot.Windows)
        {
            IntPtr hwnd = new(saved.Hwnd);
            if (!Win32.IsWindow(hwnd)) continue;
            Win32.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid != saved.Pid) continue;
            if (!string.IsNullOrEmpty(saved.ClassName) && !string.Equals(Win32.GetClassNameString(hwnd), saved.ClassName, StringComparison.OrdinalIgnoreCase)) continue;
            if (Win32.IsZoomed(hwnd)) continue;
            if (Win32.IsIconic(hwnd))
            {
                if (EnsureMinimizedNormalRectSafe(hwnd, saved.OrigX, saved.OrigY, workLeft, workTop, workW, workH)) recovered++;
                continue;
            }
            if (!Win32.GetWindowRect(hwnd, out var rc)) continue;

            bool offscreen = !IsRectVisibleOnAnyPhysicalMonitor(rc, Math.Max(1, rc.Width));
            if (offscreen)
            {
                int safeX = ClampSafeWindowX(saved.OrigX, rc.Width, workLeft, workW);
                int safeY = ClampSafeWindowY(saved.OrigY, rc.Height, workTop, workH);
                bool ok = Win32.SetWindowPos(hwnd, IntPtr.Zero, safeX, safeY, 0, 0,
                    Win32.SWP_NOSIZE | Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE | Win32.SWP_ASYNCWINDOWPOS);
                if (ok) recovered++;
                else if (Marshal.GetLastWin32Error() != 5) anyFailed = true; // Ignore UIPI access denied so snapshot still clears
            }
        }

        if (!anyFailed) StatePersistence.ClearWindowSnapshot();
        return recovered;
    }

    private static int ClampSafeWindowX(int x, int width, int workLeft, int workW)
    {
        int maxLeft = Math.Max(0, workW - Math.Min(Math.Max(1, width), workW));
        return Math.Clamp(x, workLeft, workLeft + maxLeft);
    }

    private static int ClampSafeWindowY(int y, int height, int workTop, int workH)
    {
        int maxTop = Math.Max(0, workH - Math.Min(Math.Max(1, height), workH));
        return Math.Clamp(y, workTop, workTop + maxTop);
    }

    #endregion

    #region Snapshot Persistence (Off-lock, Generation-Gated)

    private void QueueSnapshotSave()
    {
        if (_snapshotDisabled) return;
        Interlocked.Exchange(ref _snapshotDirty, 1);
        long now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _lastSnapshotQueueTick) >= 350)
        {
            Interlocked.Exchange(ref _lastSnapshotQueueTick, now);
            Interlocked.Exchange(ref _snapshotDirty, 0);
            QueueSnapshotBackgroundWrite();
        }
        SafeWakeWorker();
    }

    private void QueueSnapshotBackgroundWrite()
    {
        if (_snapshotDisabled || Interlocked.CompareExchange(ref _snapshotSaving, 1, 0) != 0) return;
        int gen = Volatile.Read(ref _snapshotGen);
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                WindowRecoverySnapshot? snap = null;
                lock (_lock)
                {
                    if (_snapshotDisabled || _managed.Count == 0) return;
                    var h = _handlesProvider();
                    snap = new WindowRecoverySnapshot
                    {
                        UpdatedAtUtc = DateTime.UtcNow,
                        ScreenWidth = h.ScreenWidth,
                        ScreenHeight = h.ScreenHeight,
                        WorkLeft = h.WorkLeft,
                        WorkTop = h.WorkTop,
                        WorkWidth = h.WorkWidth,
                        WorkHeight = h.WorkHeight,
                        OwnerPid = Environment.ProcessId,
                        Windows = _managed.Values.Select(w => new SavedWindowState
                        {
                            Hwnd = w.Hwnd.ToInt64(),
                            Pid = w.Pid,
                            ClassName = w.ClassName,
                            Title = string.Empty,
                            OrigX = w.OrigX,
                            OrigY = w.OrigY,
                            Width = w.Width,
                            Height = w.Height,
                            VirtualX = w.VirtualX
                        }).ToList()
                    };
                }

                // Atomic file replace outside _lock and outside UI/worker threads, gated by generation to prevent post-clear resurrection.
                lock (_snapshotFileLock)
                {
                    if (gen != Volatile.Read(ref _snapshotGen) || _snapshotDisabled) return;
                    StatePersistence.SaveWindowSnapshot(snap);
                }
            }
            catch { }
            finally
            {
                Interlocked.Exchange(ref _snapshotSaving, 0);
            }
        });
    }

    #endregion

    #region Edge Drag & WinEvent Handlers

    private void OnEdgeDragPoll(object? _)
    {
        if (Interlocked.CompareExchange(ref _edgeDragPolling, 1, 0) != 0) return;
        try
        {
            IntPtr dragHwnd = _draggingHwnd;
            if (_disposed || !_modeBActive || _sleepSuspended || dragHwnd == IntPtr.Zero)
            {
                try { _edgeDragTimer.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
                return;
            }

            int primaryBtn = Win32.GetSystemMetrics(Win32.SM_SWAPBUTTON) != 0 ? Win32.VK_RBUTTON : Win32.VK_LBUTTON;
            if ((Win32.GetAsyncKeyState(primaryBtn) & 0x8000) == 0)
            {
                _draggingHwnd = IntPtr.Zero;
                _hasEdgeDragStart = false;
                try { _edgeDragTimer.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
                return;
            }

            Win32.GetCursorPos(out var pt);
            // Guard: a plain (long) click on a title bar near the screen edge also fires MOVESIZESTART but never moves
            // the window — only start edge auto-scroll once the window has really been dragged with the cursor.
            if (Win32.GetWindowRect(dragHwnd, out var dragRc))
            {
                if (!_hasEdgeDragStart)
                {
                    _edgeDragStartLeft = dragRc.Left;
                    _edgeDragStartTop = dragRc.Top;
                    _hasEdgeDragStart = true;
                    return;
                }
                long moved = Math.Abs((long)dragRc.Left - _edgeDragStartLeft) + Math.Abs((long)dragRc.Top - _edgeDragStartTop);
                if (moved < 4)
                {
                    _edgeDwellDir = 0;
                    _edgeDwellStartTick = 0;
                    return;
                }
            }
            var h = _handlesProvider();
            int screenLeft = h.MonitorLeft;
            int screenW = h.ScreenWidth;

            int dir = pt.X <= screenLeft + EdgeDragZonePx ? -1 : (pt.X >= screenLeft + screenW - EdgeDragZonePx ? 1 : 0);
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

            if (now - _edgeDwellStartTick < EdgeDragDwellMs || now - _lastEdgeImpulseTick < EdgeDragImpulseIntervalMs) return;
            _lastEdgeImpulseTick = now;
            _engine.AddWheelImpulse(dir < 0 ? 95 : -95);
        }
        catch (Exception ex)
        {
            DebugLogger.Log("ModeB", $"EdgeDragPoll error: {ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _edgeDragPolling, 0);
        }
    }

    private void OnWinEvent(
        IntPtr hWinEventHook, uint eventType, IntPtr hwnd,
        int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
    {
        if (_disposed || !_modeBActive || _sleepSuspended || idObject != Win32.OBJID_WINDOW || idChild != Win32.CHILDID_SELF) return;
        if (hwnd == IntPtr.Zero) return;

        if (eventType == Win32.EVENT_OBJECT_DESTROY)
        {
            bool wasManaged;
            lock (_lock)
            {
                wasManaged = _managed.Remove(hwnd);
            }
            _uipiBlocked.TryRemove(hwnd, out _);
            _deferBlacklist.TryRemove(hwnd, out _);
            if (wasManaged)
            {
                Volatile.Write(ref _suppressFocusGlideUntilTick, Environment.TickCount64 + 500);
                QueueSnapshotSave();
            }
            return;
        }

        if (eventType == Win32.EVENT_SYSTEM_MINIMIZESTART)
        {
            bool isManaged;
            lock (_lock)
            {
                isManaged = _managed.TryGetValue(hwnd, out var mw);
                if (isManaged) mw!.CachedMovable = false;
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
                    mw.LastStateCheckTick = 0;
                    mw.NeedsImmediateStateCheck = true;
                }
            }
            FocusWindowOnRestore(hwnd);
            SafeWakeWorker();
            return;
        }

        if (eventType == Win32.EVENT_SYSTEM_MOVESIZESTART)
        {
            bool alreadyManaged;
            lock (_lock) alreadyManaged = _managed.ContainsKey(hwnd);
            if (!alreadyManaged)
            {
                // Classify outside _lock so cross-process Win32 queries never stall the 320Hz worker.
                if (!TryClassifyEligible(hwnd, out var info, out _)) return;
                info.VirtualX = _engine.ScreenToVirtualX(info.OrigX + info.Width * 0.5) - info.Width * 0.5;
                lock (_lock)
                {
                    if (!_managed.ContainsKey(hwnd)) _managed[hwnd] = info;
                }
            }
            _draggingHwnd = hwnd;
            _edgeDwellDir = 0;
            _edgeDwellStartTick = 0;
            if (Win32.GetWindowRect(hwnd, out var dragStartRc))
            {
                _edgeDragStartLeft = dragStartRc.Left;
                _edgeDragStartTop = dragStartRc.Top;
                _hasEdgeDragStart = true;
            }
            else
            {
                _hasEdgeDragStart = false;
            }
            // Edge-drag auto-scroll (user-confirmed feature): holding a dragged window at the left/right screen
            // edge keeps scrolling the desktop so the window can be dropped further out in virtual space.
            try { _edgeDragTimer.Change(16, 16); } catch { }
            return;
        }

        if (eventType == Win32.EVENT_SYSTEM_MOVESIZEEND)
        {
            bool wasDragging = _draggingHwnd == hwnd;
            if (wasDragging)
            {
                _draggingHwnd = IntPtr.Zero;
                _hasEdgeDragStart = false;
                _edgeDwellDir = 0;
                try { _edgeDragTimer.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
            }

            IntPtr capturedHwnd = hwnd;
            int epoch = Volatile.Read(ref _modeEpoch);
            EnqueueCommand(() =>
            {
                if (!_modeBActive || epoch != Volatile.Read(ref _modeEpoch)) return;
                if (!Win32.IsWindow(capturedHwnd) || Win32.IsIconic(capturedHwnd) || Win32.IsZoomed(capturedHwnd) || !Win32.GetWindowRect(capturedHwnd, out var rc)) return;
                lock (_lock)
                {
                    if (_managed.TryGetValue(capturedHwnd, out var w))
                    {
                        w.Width = rc.Width;
                        w.Height = rc.Height;
                        w.LastAppliedX = rc.Left;
                        w.LastKnownY = rc.Top;
                        w.IsParked = false;
                        w.VirtualX = _engine.ScreenToVirtualX(rc.Left + rc.Width * 0.5) - rc.Width * 0.5;
                        w.OrigX = rc.Left;
                        w.OrigY = rc.Top;
                        w.CandidateExternalX = int.MinValue;
                        w.LastMoveTimestamp = Stopwatch.GetTimestamp();
                        if (w.OwnerHwnd != IntPtr.Zero && Win32.GetWindowRect(w.OwnerHwnd, out var orcDrop))
                        {
                            w.OffsetFromOwnerX = rc.Left - orcDrop.Left;
                        }
                        DebugLogger.Log("ModeB", $"Window dropped '{w.ProcessName}' -> screenX={rc.Left}, virtX={w.VirtualX:F0}");
                    }
                }
                QueueSnapshotSave();
            });
            return;
        }

        if (eventType == Win32.EVENT_OBJECT_SHOW)
        {
            if (!Win32.IsWindow(hwnd)) return;
            // Defer all expensive classification to the single writer worker (no ThreadPool/Task.Delay fan-out).
            _pendingAdoptQueue.Enqueue(hwnd);
            SafeWakeWorker();
        }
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
                using var p = Process.GetProcessById((int)pid);
                name = p.ProcessName;
            }
            catch { name = $"pid:{pid}"; }
            if (_procNameCache.Count > 256) _procNameCache.Clear();
            _procNameCache[pid] = name;
            return name;
        }
    }

    #endregion

    #region Diagnostics & Dispose

    public string GetDetailedMarkdownTable()
    {
        var sb = new StringBuilder();
        lock (_lock)
        {
            sb.AppendLine($"- 激活状态: `{_modeBActive}` | 休眠挂起: `{_sleepSuspended}` | 移动策略: `{_settings.WindowMoveMode}` | 自适应目标Hz: `{GetTargetMoveHz():F0}` | 跳过屏外: `{_settings.SkipOffscreenWindowsDuringScroll}` | 手动Hz上限: `{(_settings.WindowSyncHzLimit == 0 ? "自动(跟随刷新率)" : _settings.WindowSyncHzLimit + "Hz")}`");
            sb.AppendLine($"- 纳管窗口数: `{_managed.Count}` | UIPI 屏蔽数: `{_uipiBlocked.Count}` | Defer隔离数: `{_deferBlacklist.Count}` | 当前拖拽 HWND: `0x{_draggingHwnd.ToInt64():X}`");
            sb.AppendLine();
            if (_managed.Count > 0)
            {
                sb.AppendLine("| 类型 | 进程 | 类名 | 标题 | HWND | PID | 尺寸 | 当前X | 虚拟X | 原始(X,Y) | 可移动 | 停驻 |");
                sb.AppendLine("| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |");
                foreach (var w in _managed.Values)
                {
                    string tag = w.IsFloater ? "FLOATER" : "APP";
                    string safeTitle = (w.Title ?? string.Empty).Replace("|", "/").Replace("\r", " ").Replace("\n", " ");
                    if (safeTitle.Length > 36) safeTitle = safeTitle[..36] + "...";
                    sb.AppendLine($"| {tag} | `{w.ProcessName}` | `{w.ClassName}` | {safeTitle} | `0x{w.Hwnd.ToInt64():X}` | {w.Pid} | {w.Width}×{w.Height} | {w.LastAppliedX} | {w.VirtualX:F1} | ({w.OrigX},{w.OrigY}) | {w.CachedMovable} | {w.IsParked} |");
                }
            }
            else sb.AppendLine("_当前无纳管窗口（可能处于模式 A 或尚未切换模式 B）。_");
            if (_lastExcludedSample.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("### 已排除窗口样本");
                foreach (var ex in _lastExcludedSample.Values) sb.AppendLine($"- `{ex}`");
            }
        }
        return sb.ToString().TrimEnd();
    }

#if DEBUG
    public List<HudWindowBadge> GetHudWindowBadges()
    {
        var list = new List<HudWindowBadge>();
        lock (_lock)
        {
            foreach (var w in _managed.Values)
            {
                list.Add(new HudWindowBadge(w.ProcessName, w.LastAppliedX, w.LastKnownY, w.Width, w.Height, w.VirtualX,
                    w.CachedMovable, _uipiBlocked.ContainsKey(w.Hwnd), w.Hwnd == _draggingHwnd));
            }
        }
        return list;
    }
#endif

    public string GetDiagnosticSummary()
    {
        var sb = new StringBuilder();
        lock (_lock)
        {
            sb.AppendLine($"ModeB: active={_modeBActive} | sleepSusp={_sleepSuspended} | move={_settings.WindowMoveMode} | effHz={GetTargetMoveHz():F0} | offSkip={_settings.SkipOffscreenWindowsDuringScroll} | managed={_managed.Count} | uipi={_uipiBlocked.Count} | deferQ={_deferBlacklist.Count}");
            int shown = 0;
            foreach (var w in _managed.Values)
            {
                if (shown >= 5) break;
                sb.AppendLine($"  {(w.IsFloater ? "[FLOATER]" : "[APP]")} {w.ProcessName} '{Trunc(w.Title, 24)}' x={w.LastAppliedX} virtX={w.VirtualX:F0}{(w.IsParked ? " [parked]" : "")}");
                shown++;
            }
            if (_lastExcludedSample.Count > 0) sb.AppendLine("  Excluded: " + string.Join(", ", _lastExcludedSample.Values.Take(4)));
        }
        return sb.ToString();
    }

    private static string Trunc(string s, int max) =>
        string.IsNullOrEmpty(s) ? "-" : (s.Length <= max ? s : s[..max] + "...");

    public void Dispose()
    {
        if (Interlocked.CompareExchange(ref _disposeStarted, 1, 0) != 0) return;

        // 1. Pull back windows BEFORE stopping the single-writer worker (uses worker barrier with timeout).
        if (_modeBActive)
        {
            try { DeactivateModeBAndPullBack("Dispose"); } catch { }
        }

        _disposed = true;
        _modeBActive = false;
        try { StopHooks(); } catch { }
        try { _moveWakeEvent.Set(); } catch { }

        bool exited = false;
        try { exited = _moveWorkerThread.Join(2000); } catch { }

        // Only dispose the synchronization event when worker is confirmed stopped; OS reclaims on process exit otherwise.
        if (exited) { try { _moveWakeEvent.Dispose(); } catch { } }

        try { _edgeDragTimer.Dispose(); } catch { }
    }

    #endregion
}
