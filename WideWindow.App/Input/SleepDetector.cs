using System.Runtime.InteropServices;
using WideWindow.Core;
using WideWindow.Desktop;
using WideWindow.Diagnostics;
using WideWindow.Interop;

namespace WideWindow.Input;

/// <summary>
/// Event-driven + cached foreground-geometry sleep detector.
/// - ALL WinEvent hooks (foreground + location-change) and state evaluation run on ONE dedicated thread with a real GetMessage pump.
///   (WINEVENT_OUTOFCONTEXT callbacks require that thread to pump messages — ThreadPool threads must never own these hooks.)
/// - Mouse hook only reads a single volatile bool (~1ns). UI receives coalesced events via SynchronizationContext when available.
/// </summary>
public sealed class SleepDetector : IDisposable
{
    private const uint WmAppEvalTick = Win32.WM_APP + 35;
    private const uint WmAppStopSleepThread = Win32.WM_APP + 36;

    private readonly Func<DesktopHandles> _handlesProvider;
    private readonly AppSettings _settings;
    private readonly uint _ownPid = (uint)Environment.ProcessId;
    private readonly SynchronizationContext? _uiSyncContext;

    private readonly Win32.WinEventDelegate _fgCallback;
    private readonly Win32.WinEventDelegate _locCallback;

    private Thread? _hookThread;
    private int _hookThreadNativeId;
    private readonly ManualResetEventSlim _hookReady = new(false);
    private IntPtr _fgHook;
    private IntPtr _locHook;
    private uint _locHookPid;
    private System.Threading.Timer? _pollTimer;

    private volatile bool _isSleeping;
    private bool _lastNotifiedEffectiveSleeping;
    private volatile string _sleepReason = "Active";
    private volatile bool _disposed;
    private int _disposeSignaled;
    private int _fgPostQueued;
    private IntPtr _latestFgHwnd;
    private long _lastLocEvalTick;

    public bool BypassSleepForDebug { get; set; }
    public bool IsSleeping => !BypassSleepForDebug && _settings.EnableAutoSleep && _isSleeping;
    public string SleepReason => BypassSleepForDebug
        ? "Bypassed(Debug)"
        : (!_settings.EnableAutoSleep ? "AutoSleepOff" : _sleepReason);

    public event Action<IntPtr>? ForegroundChanged;
    public event Action<bool, string>? SleepStateChanged;

    public SleepDetector(Func<DesktopHandles> handlesProvider, AppSettings settings, SynchronizationContext? uiSyncContext = null)
    {
        _handlesProvider = handlesProvider;
        _settings = settings;
        _uiSyncContext = uiSyncContext ?? SynchronizationContext.Current;
        _fgCallback = OnWinEventForeground;
        _locCallback = OnWinEventLocationChange;
    }

    public void Start()
    {
        if (_disposed || _hookThread != null) return;

        var t = new Thread(HookThreadLoop)
        {
            Name = "LooongWindow.SleepHookPump",
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal
        };
        _hookThread = t;
        t.Start();
        _hookReady.Wait(3000);
    }

    private void HookThreadLoop()
    {
        // Force creation of Win32 message queue BEFORE publishing thread id and signaling ready.
        Win32.PeekMessage(out _, IntPtr.Zero, 0, 0, Win32.PM_NOREMOVE);
        Volatile.Write(ref _hookThreadNativeId, (int)Win32.GetCurrentThreadId());

        if (_fgHook == IntPtr.Zero)
        {
            _fgHook = Win32.SetWinEventHook(
                Win32.EVENT_SYSTEM_FOREGROUND, Win32.EVENT_SYSTEM_FOREGROUND,
                IntPtr.Zero, _fgCallback, 0, 0, Win32.WINEVENT_OUTOFCONTEXT);
        }

        RefreshOnHookThread(checkD3dNotification: true);
        _hookReady.Set();

        if (!_disposed)
        {
            // Timer callback only posts a message to this pumping thread (no concurrent Refresh on ThreadPool).
            _pollTimer = new System.Threading.Timer(_ =>
            {
                int tid = Volatile.Read(ref _hookThreadNativeId);
                if (tid != 0 && !_disposed) Win32.PostThreadMessage((uint)tid, WmAppEvalTick, IntPtr.Zero, IntPtr.Zero);
            }, null, 500, 500);
        }

        while (!_disposed && Win32.GetMessage(out Win32.MSG msg, IntPtr.Zero, 0, 0) > 0)
        {
            if (msg.message == WmAppEvalTick)
            {
                RefreshOnHookThread(checkD3dNotification: true);
                continue;
            }
            if (msg.message == WmAppStopSleepThread)
            {
                UnhookAllOnHookThread();
                Win32.PostQuitMessage(0);
                break;
            }
            Win32.TranslateMessage(ref msg);
            Win32.DispatchMessage(ref msg);
        }

        try { _pollTimer?.Dispose(); } catch { }
        _pollTimer = null;
        UnhookAllOnHookThread();
    }

    private void UnhookAllOnHookThread()
    {
        if (_fgHook != IntPtr.Zero) { Win32.UnhookWinEvent(_fgHook); _fgHook = IntPtr.Zero; }
        if (_locHook != IntPtr.Zero) { Win32.UnhookWinEvent(_locHook); _locHook = IntPtr.Zero; _locHookPid = 0; }
    }

    private void UpdateLocationHookForForeground(IntPtr fgHwnd, bool isD3dFullScreen)
    {
        // Only runs on _hookThread (single owner, single message pump, no cross-thread races).
        // Keep _locHook installed for maximized/borderless windows so un-maximizing wakes immediately without 500ms lag.
        uint desiredPid = 0;
        if (!isD3dFullScreen && fgHwnd != IntPtr.Zero && !IsDesktopOrShellWindow(fgHwnd))
        {
            Win32.GetWindowThreadProcessId(fgHwnd, out uint fgPid);
            if (fgPid != 0 && fgPid != _ownPid) desiredPid = fgPid;
        }

        if (desiredPid == _locHookPid && (_locHook != IntPtr.Zero || desiredPid == 0)) return;

        if (_locHook != IntPtr.Zero)
        {
            Win32.UnhookWinEvent(_locHook);
            _locHook = IntPtr.Zero;
            _locHookPid = 0;
        }

        if (desiredPid != 0)
        {
            _locHook = Win32.SetWinEventHook(
                Win32.EVENT_OBJECT_LOCATIONCHANGE, Win32.EVENT_OBJECT_LOCATIONCHANGE,
                IntPtr.Zero, _locCallback, desiredPid, 0,
                Win32.WINEVENT_OUTOFCONTEXT | Win32.WINEVENT_SKIPOWNPROCESS);
            if (_locHook != IntPtr.Zero) _locHookPid = desiredPid;
        }
    }

    private void OnWinEventForeground(
        IntPtr hWinEventHook, uint eventType, IntPtr hwnd,
        int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
    {
        if (_disposed) return;
        RefreshOnHookThread(checkD3dNotification: true);
        if (hwnd != IntPtr.Zero) PostForegroundEvent(hwnd);
    }

    private void OnWinEventLocationChange(
        IntPtr hWinEventHook, uint eventType, IntPtr hwnd,
        int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
    {
        if (idObject != Win32.OBJID_WINDOW || idChild != Win32.CHILDID_SELF || hwnd == IntPtr.Zero) return;
        // Throttle high-frequency Mode B scroll location-change events (up to 320Hz) and skip heavy SHQueryUserNotificationState.
        long now = Environment.TickCount64;
        if (now - _lastLocEvalTick < 80) return;
        if (hwnd == Win32.GetForegroundWindow())
        {
            _lastLocEvalTick = now;
            RefreshOnHookThread(checkD3dNotification: false);
        }
    }

    public void Refresh()
    {
        if (_disposed) return;
        if (Thread.CurrentThread == _hookThread)
        {
            RefreshOnHookThread(checkD3dNotification: true);
            return;
        }
        int tid = Volatile.Read(ref _hookThreadNativeId);
        if (tid != 0) Win32.PostThreadMessage((uint)tid, WmAppEvalTick, IntPtr.Zero, IntPtr.Zero);
    }

    private void RefreshOnHookThread(bool checkD3dNotification)
    {
        if (_disposed) return;

        var (sleep, reason) = Evaluate(checkD3dNotification);
        _isSleeping = sleep;
        _sleepReason = reason;

        bool nextEffective = IsSleeping;
        DebugLogger.Telemetry.LastSleepStatus = SleepReason;
        bool isD3dFull = sleep && string.Equals(reason, "D3DFullScreen", StringComparison.Ordinal);
        UpdateLocationHookForForeground(Win32.GetForegroundWindow(), isD3dFull);
        if (nextEffective != _lastNotifiedEffectiveSleeping)
        {
            _lastNotifiedEffectiveSleeping = nextEffective;
            PostSleepStateEvent(nextEffective, SleepReason);
        }
    }

    private void PostForegroundEvent(IntPtr hwnd)
    {
        Volatile.Write(ref _latestFgHwnd, hwnd);
        if (Interlocked.CompareExchange(ref _fgPostQueued, 1, 0) != 0) return;

        void Deliver()
        {
            Interlocked.Exchange(ref _fgPostQueued, 0);
            if (_disposed) return;
            IntPtr target = Volatile.Read(ref _latestFgHwnd);
            if (target == IntPtr.Zero) return;
            try { ForegroundChanged?.Invoke(target); } catch (Exception ex) { DebugLogger.Log("Sleep", $"Foreground handler error: {ex.Message}"); }
        }

        if (_uiSyncContext != null) _uiSyncContext.Post(_ => Deliver(), null);
        else Deliver();
    }

    private void PostSleepStateEvent(bool sleeping, string reason)
    {
        void Deliver()
        {
            if (_disposed) return;
            try { SleepStateChanged?.Invoke(sleeping, reason); } catch (Exception ex) { DebugLogger.Log("Sleep", $"Sleep handler error: {ex.Message}"); }
        }

        if (_uiSyncContext != null) _uiSyncContext.Post(_ => Deliver(), null);
        else Deliver();
    }

    public bool ShouldSleep(out string reason)
    {
        if (BypassSleepForDebug) { reason = "Bypassed(Debug)"; return false; }
        if (!_settings.EnableAutoSleep) { reason = "AutoSleepOff"; return false; }
        reason = _sleepReason;
        return _isSleeping;
    }

    private (bool Sleep, string Reason) Evaluate(bool checkD3dNotification)
    {
        if (checkD3dNotification &&
            Win32.SHQueryUserNotificationState(out var q) == 0 &&
            q == Win32.QUERY_USER_NOTIFICATION_STATE.QUNS_RUNNING_D3D_FULL_SCREEN)
        {
            return (true, "D3DFullScreen");
        }

        IntPtr fg = Win32.GetForegroundWindow();
        if (fg == IntPtr.Zero || IsDesktopOrShellWindow(fg)) return (false, "Active(Desktop)");

        Win32.GetWindowThreadProcessId(fg, out uint pid);
        if (pid == _ownPid) return (false, "Active(Self)");
        if (Win32.IsIconic(fg)) return (false, "Active(Minimized)");

        if (Win32.DwmGetWindowAttribute(fg, Win32.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
            return (false, "Active(Cloaked)");

        uint ex = Win32.GetWindowLong(fg, Win32.GWL_EXSTYLE);
        if ((ex & (Win32.WS_EX_NOACTIVATE | Win32.WS_EX_TRANSPARENT)) != 0)
            return (false, "Active(Overlay)");

        var primaryMon = _handlesProvider().PrimaryMonitorHandle;
        IntPtr fgMon = Win32.MonitorFromWindow(fg, Win32.MONITOR_DEFAULTTONEAREST);
        if (primaryMon != IntPtr.Zero && fgMon != IntPtr.Zero && fgMon != primaryMon)
            return (false, $"Active(SecondaryMonitor:{Win32.GetClassNameString(fg)})");

        string cls = Win32.GetClassNameString(fg);
        if (cls is "XamlExplorerHostIslandWindow" or "MultitaskingViewFrame" or "ForegroundStaging"
            or "Shell_InputSwitchTopLevelWindow" or "Windows.UI.Core.CoreWindow")
            return (false, $"Active(ShellSwitcher:{cls})");

        if (Win32.IsZoomed(fg)) return (true, $"Maximized({cls})");

        // Use DWMWA_EXTENDED_FRAME_BOUNDS to avoid false-positive BorderlessFull triggers from invisible 7px DWM resize shadows.
        bool hasRect = Win32.DwmGetWindowAttribute(fg, Win32.DWMWA_EXTENDED_FRAME_BOUNDS, out Win32.RECT r, Marshal.SizeOf<Win32.RECT>()) == 0
                       || Win32.GetWindowRect(fg, out r);
        if (hasRect)
        {
            var mi = new Win32.MONITORINFOEX { cbSize = Marshal.SizeOf<Win32.MONITORINFOEX>() };
            if (Win32.GetMonitorInfo(fgMon, ref mi))
            {
                var mon = mi.rcMonitor;
                if (r.Left <= mon.Left + 1 && r.Top <= mon.Top + 1 && r.Right >= mon.Right - 1 && r.Bottom >= mon.Bottom - 1)
                    return (true, $"BorderlessFull({cls})");
            }
        }

        return (false, $"Active(FG={cls})");
    }

    private bool IsDesktopOrShellWindow(IntPtr hWnd)
    {
        var handles = _handlesProvider();
        if (hWnd == handles.Progman || hWnd == handles.DefView || hWnd == handles.ListView ||
            (handles.DesktopWorkerW != IntPtr.Zero && hWnd == handles.DesktopWorkerW)) return true;

        string cls = Win32.GetClassNameString(hWnd);
        return cls is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "WPEDesktopDX11Window";
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeSignaled, 1) != 0) return;
        _disposed = true;
        try { _pollTimer?.Dispose(); } catch { }
        _pollTimer = null;

        int tid = Volatile.Read(ref _hookThreadNativeId);
        if (_hookThread != null && tid != 0)
        {
            Win32.PostThreadMessage((uint)tid, WmAppStopSleepThread, IntPtr.Zero, IntPtr.Zero);
            bool exited = _hookThread.Join(2000);
            if (exited) { try { _hookReady.Dispose(); } catch { } }
        }
        else
        {
            try { _hookReady.Dispose(); } catch { }
        }
    }
}
