using System.Runtime.InteropServices;
using WideWindow.Core;
using WideWindow.Desktop;
using WideWindow.Diagnostics;
using WideWindow.Interop;

namespace WideWindow.Input;

/// <summary>
/// Event-driven + cached foreground-geometry sleep detector.
/// - Eliminates the QUNS_BUSY self-lock caused by our own fullscreen GPU overlay.
/// - Never calls Shell/Win32 APIs inside WH_MOUSE_LL: hook reads a single volatile bool (~1ns).
/// </summary>
public sealed class SleepDetector : IDisposable
{
    private readonly Func<DesktopHandles> _handlesProvider;
    private readonly AppSettings _settings;
    private readonly uint _ownPid = (uint)Environment.ProcessId;
    private readonly Win32.WinEventDelegate _fgCallback; // strong ref against GC
    private readonly Win32.WinEventDelegate _locCallback; // tracks ONLY the active non-sleeping foreground PID!
    private IntPtr _fgHook;
    private IntPtr _locHook;
    private uint _locHookPid;
    private System.Threading.Timer? _pollTimer;

    private volatile bool _isSleeping;
    private volatile string _sleepReason = "Active";
    private bool _disposed;

    public bool BypassSleepForDebug { get; set; }

    public bool IsSleeping => !BypassSleepForDebug && _settings.EnableAutoSleep && _isSleeping;
    public string SleepReason => BypassSleepForDebug
        ? "Bypassed(Debug)"
        : (!_settings.EnableAutoSleep ? "AutoSleepOff" : _sleepReason);

    public event Action<IntPtr>? ForegroundChanged;
    public event Action<bool, string>? SleepStateChanged;

    public SleepDetector(Func<DesktopHandles> handlesProvider, AppSettings settings)
    {
        _handlesProvider = handlesProvider;
        _settings = settings;
        _fgCallback = OnWinEventForeground;
        _locCallback = OnWinEventLocationChange;
    }

    public void Start()
    {
        Refresh();

        if (_fgHook == IntPtr.Zero)
        {
            _fgHook = Win32.SetWinEventHook(
                Win32.EVENT_SYSTEM_FOREGROUND,
                Win32.EVENT_SYSTEM_FOREGROUND,
                IntPtr.Zero,
                _fgCallback,
                0,
                0,
                Win32.WINEVENT_OUTOFCONTEXT);
        }

        _pollTimer ??= new System.Threading.Timer(_ => Refresh(), null, 500, 500);
    }

    private void UpdateLocationHookForForeground(IntPtr fgHwnd, bool currentlySleeping)
    {
        // Only hook EVENT_OBJECT_LOCATIONCHANGE for the SINGLE active foreground process when NOT sleeping/desktop!
        // Eliminates the global pid=0 IPC storm from 1000Hz-8000Hz gaming mice during gameplay (P1-2).
        uint desiredPid = 0;
        if (!currentlySleeping && fgHwnd != IntPtr.Zero && !IsDesktopOrShellWindow(fgHwnd))
        {
            Win32.GetWindowThreadProcessId(fgHwnd, out uint fgPid);
            if (fgPid != 0 && fgPid != _ownPid)
            {
                desiredPid = fgPid;
            }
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
                Win32.EVENT_OBJECT_LOCATIONCHANGE,
                Win32.EVENT_OBJECT_LOCATIONCHANGE,
                IntPtr.Zero,
                _locCallback,
                desiredPid,
                0,
                Win32.WINEVENT_OUTOFCONTEXT | Win32.WINEVENT_SKIPOWNPROCESS);
            if (_locHook != IntPtr.Zero)
            {
                _locHookPid = desiredPid;
            }
        }
    }

    private void OnWinEventForeground(
        IntPtr hWinEventHook, uint eventType, IntPtr hwnd,
        int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
    {
        Refresh();
        ForegroundChanged?.Invoke(hwnd);
    }

    private void OnWinEventLocationChange(
        IntPtr hWinEventHook, uint eventType, IntPtr hwnd,
        int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
    {
        if (idObject != Win32.OBJID_WINDOW || idChild != Win32.CHILDID_SELF || hwnd == IntPtr.Zero) return;
        // Only react when the current foreground window itself resizes/maximizes/enters borderless fullscreen
        if (hwnd == Win32.GetForegroundWindow())
        {
            Refresh();
        }
    }

    public void Refresh()
    {
        if (_disposed) return;

        bool prevEffective = IsSleeping;
        var (sleep, reason) = Evaluate();
        _isSleeping = sleep;
        _sleepReason = reason;

        bool nextEffective = IsSleeping;
        DebugLogger.Telemetry.LastSleepStatus = SleepReason;
        UpdateLocationHookForForeground(Win32.GetForegroundWindow(), _isSleeping);
        if (nextEffective != prevEffective)
        {
            SleepStateChanged?.Invoke(nextEffective, SleepReason);
        }
    }

    public bool ShouldSleep(out string reason)
    {
        if (BypassSleepForDebug)
        {
            reason = "Bypassed(Debug)";
            return false;
        }
        if (!_settings.EnableAutoSleep)
        {
            reason = "AutoSleepOff";
            return false;
        }

        reason = _sleepReason;
        return _isSleeping;
    }

    private (bool Sleep, string Reason) Evaluate()
    {
        // Only rely on QUNS_RUNNING_D3D_FULL_SCREEN (exclusive fullscreen D3D).
        // NEVER use QUNS_BUSY, because our own borderless fullscreen DComp overlay triggers QUNS_BUSY.
        if (Win32.SHQueryUserNotificationState(out var q) == 0 &&
            q == Win32.QUERY_USER_NOTIFICATION_STATE.QUNS_RUNNING_D3D_FULL_SCREEN)
        {
            return (true, "D3DFullScreen");
        }

        IntPtr fg = Win32.GetForegroundWindow();
        if (fg == IntPtr.Zero || IsDesktopOrShellWindow(fg))
        {
            return (false, "Active(Desktop)");
        }

        // Ignore our own process windows (GPU overlay, debug window, tray)
        Win32.GetWindowThreadProcessId(fg, out uint pid);
        if (pid == _ownPid)
        {
            return (false, "Active(Self)");
        }

        if (Win32.IsIconic(fg))
        {
            return (false, "Active(Minimized)");
        }

        // Ignore DWM-cloaked windows (other virtual desktops, suspended UWP shells)
        if (Win32.DwmGetWindowAttribute(fg, Win32.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
        {
            return (false, "Active(Cloaked)");
        }

        // Ignore transparent / non-activating overlays (AMD Adrenalin, RTSS, etc.)
        uint ex = Win32.GetWindowLong(fg, Win32.GWL_EXSTYLE);
        if ((ex & (Win32.WS_EX_NOACTIVATE | Win32.WS_EX_TRANSPARENT)) != 0)
        {
            return (false, "Active(Overlay)");
        }

        // Multi-monitor awareness: a maximized/fullscreen video or app on a secondary monitor
        // does not cover our primary monitor, so keep primary desktop scrolling responsive!
        var primaryMon = _handlesProvider().PrimaryMonitorHandle;
        IntPtr fgMon = Win32.MonitorFromWindow(fg, Win32.MONITOR_DEFAULTTONEAREST);
        if (primaryMon != IntPtr.Zero && fgMon != IntPtr.Zero && fgMon != primaryMon)
        {
            return (false, $"Active(SecondaryMonitor:{Win32.GetClassNameString(fg)})");
        }

        string cls = Win32.GetClassNameString(fg);

        // Ignore transient Windows 11 Alt+Tab / Task View / Input Switcher overlays so Alt+Tab never triggers false sleep!
        if (cls is "XamlExplorerHostIslandWindow" or "MultitaskingViewFrame" or "ForegroundStaging" or "Shell_InputSwitchTopLevelWindow")
        {
            return (false, $"Active(ShellSwitcher:{cls})");
        }

        if (Win32.IsZoomed(fg))
        {
            return (true, $"Maximized({cls})");
        }

        if (Win32.GetWindowRect(fg, out var r))
        {
            var mi = new Win32.MONITORINFOEX { cbSize = Marshal.SizeOf<Win32.MONITORINFOEX>() };
            if (Win32.GetMonitorInfo(fgMon, ref mi))
            {
                var mon = mi.rcMonitor;
                // Allow 1px tolerance for borderless games / browser fullscreen video frames across DPI scales
                if (r.Left <= mon.Left + 1 &&
                    r.Top <= mon.Top + 1 &&
                    r.Right >= mon.Right - 1 &&
                    r.Bottom >= mon.Bottom - 1)
                {
                    return (true, $"BorderlessFull({cls})");
                }
            }
        }

        return (false, $"Active(FG={cls})");
    }

    private bool IsDesktopOrShellWindow(IntPtr hWnd)
    {
        var handles = _handlesProvider();
        if (hWnd == handles.Progman ||
            hWnd == handles.DefView ||
            hWnd == handles.ListView ||
            (handles.DesktopWorkerW != IntPtr.Zero && hWnd == handles.DesktopWorkerW))
        {
            return true;
        }

        string cls = Win32.GetClassNameString(hWnd);
        return cls is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "WPEDesktopDX11Window";
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _pollTimer?.Dispose();
        _pollTimer = null;
        if (_fgHook != IntPtr.Zero)
        {
            Win32.UnhookWinEvent(_fgHook);
            _fgHook = IntPtr.Zero;
        }
        if (_locHook != IntPtr.Zero)
        {
            Win32.UnhookWinEvent(_locHook);
            _locHook = IntPtr.Zero;
        }
    }
}
