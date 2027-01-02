using System.Diagnostics;
using System.Runtime.InteropServices;
using WideWindow.Core;
using WideWindow.Desktop;
using WideWindow.Diagnostics;
using WideWindow.Interop;

namespace WideWindow.Input;

/// <summary>
/// Ultra-lightweight WH_MOUSE_LL hook running on a dedicated message-pump thread (never starved by UI file I/O, PrintWindow, or SetWindowPos).
/// - Wheel interception logic is identical to existing Route A behavior; Shift/Ctrl pass-through preserved.
/// - Supports bottom/top/left/right taskbar hotzones.
/// - Health re-install is marshaled to the owning hook thread via PostThreadMessage.
/// </summary>
public sealed class MouseHookService : IDisposable
{
    private const uint WmAppReinstallHook = Win32.WM_APP + 31;
    private const uint WmAppStopHookThread = Win32.WM_APP + 32;
    private const uint WmAppSyncKbHook = Win32.WM_APP + 33;

    private readonly Func<DesktopHandles> _handlesProvider;
    private readonly Func<IntPtr> _overlayHwndProvider;
    private readonly Func<bool> _isOverlayVisibleProvider;
    private readonly Func<IntPtr> _indicatorHwndProvider;
    private readonly SleepDetector _sleepDetector;
    private readonly AppSettings _settings;
    private readonly Win32.LowLevelMouseProc _hookCallback;
    private readonly Win32.LowLevelMouseProc _kbHookCallback;

    private Thread? _hookThread;
    private int _hookThreadNativeId;
    private readonly ManualResetEventSlim _hookThreadReady = new(false);
    private string? _hookInstallError;
    private IntPtr _hookHandle;
    private IntPtr _kbHookHandle;
    private uint _singleStepLeftVk;
    private uint _singleStepRightVk;
    private volatile bool _disposed;
    private int _disposeSignaled;

    public bool VerboseWheelLog { get; set; }
#if DEBUG
    public DebugVisualHud? VisualHud { get; set; }
#endif

    public event Action<int>? ScrollImpulse;
    public event Action? HotzoneWheelTriggered;
    public event Action? MouseButtonDown;
    public event Action<int>? SingleKeyScreenStep;

    public void UpdateSingleKeyStepHotkeys(uint leftVk, uint rightVk)
    {
        Volatile.Write(ref _singleStepLeftVk, leftVk);
        Volatile.Write(ref _singleStepRightVk, rightVk);
        int tid = Volatile.Read(ref _hookThreadNativeId);
        if (tid != 0 && !_disposed)
        {
            Win32.PostThreadMessage((uint)tid, WmAppSyncKbHook, IntPtr.Zero, IntPtr.Zero);
        }
    }

    public MouseHookService(
        Func<DesktopHandles> handlesProvider,
        Func<IntPtr> overlayHwndProvider,
        Func<bool> isOverlayVisibleProvider,
        Func<IntPtr> indicatorHwndProvider,
        SleepDetector sleepDetector,
        AppSettings settings)
    {
        _handlesProvider = handlesProvider;
        _overlayHwndProvider = overlayHwndProvider;
        _isOverlayVisibleProvider = isOverlayVisibleProvider;
        _indicatorHwndProvider = indicatorHwndProvider;
        _sleepDetector = sleepDetector;
        _settings = settings;
        _hookCallback = HookProc;
        _kbHookCallback = KeyboardHookProc;
    }

    public void Start()
    {
        if (_disposed) return;
        if (_hookThread != null)
        {
            EnsureHookHealthy();
            return;
        }

        _hookInstallError = null;
        _hookThreadReady.Reset();
        var t = new Thread(HookThreadMain)
        {
            Name = "LooongWindow.MouseHookPump",
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal
        };
        _hookThread = t;
        t.Start();
        bool ready = _hookThreadReady.Wait(4000);

        if (!ready || !string.IsNullOrEmpty(_hookInstallError))
        {
            string err = _hookInstallError ?? "Timed out waiting for WH_MOUSE_LL hook thread startup.";
            int tid = Volatile.Read(ref _hookThreadNativeId);
            if (tid != 0) Win32.PostThreadMessage((uint)tid, WmAppStopHookThread, IntPtr.Zero, IntPtr.Zero);
            _hookThread = null;
            Volatile.Write(ref _hookThreadNativeId, 0);
            throw new InvalidOperationException(err);
        }
    }

    private void HookThreadMain()
    {
        // Force creation of the Win32 message queue BEFORE publishing thread id and signaling ready.
        Win32.PeekMessage(out _, IntPtr.Zero, 0, 0, Win32.PM_NOREMOVE);
        Volatile.Write(ref _hookThreadNativeId, (int)Win32.GetCurrentThreadId());
        InstallHookNative();
        _hookThreadReady.Set();

        while (Win32.GetMessage(out Win32.MSG msg, IntPtr.Zero, 0, 0) > 0)
        {
            if (msg.message == WmAppReinstallHook)
            {
                UninstallHookNative();
                InstallHookNative();
                continue;
            }
            if (msg.message == WmAppSyncKbHook)
            {
                SyncKeyboardHookNative();
                continue;
            }
            if (msg.message == WmAppStopHookThread)
            {
                UninstallHookNative();
                Win32.PostQuitMessage(0);
                break;
            }
            Win32.TranslateMessage(ref msg);
            Win32.DispatchMessage(ref msg);
        }

        UninstallHookNative();
    }

    private void InstallHookNative()
    {
        IntPtr hMod = Win32.GetModuleHandle(null);

        if (_hookHandle == IntPtr.Zero)
        {
            _hookHandle = Win32.SetWindowsHookEx(Win32.WH_MOUSE_LL, _hookCallback, hMod, 0);
            if (_hookHandle == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                _hookInstallError = $"Failed to install WH_MOUSE_LL hook, Win32 error {err}.";
                DebugLogger.Log("Hook", _hookInstallError);
            }
            else
            {
                DebugLogger.Log("Hook", $"WH_MOUSE_LL installed on dedicated pump thread (tid={_hookThreadNativeId}, handle=0x{_hookHandle.ToInt64():X})");
            }
        }

        SyncKeyboardHookNative();
    }

    private void SyncKeyboardHookNative()
    {
        bool needKb = Volatile.Read(ref _singleStepLeftVk) != 0 || Volatile.Read(ref _singleStepRightVk) != 0;
        if (needKb && _kbHookHandle == IntPtr.Zero)
        {
            _kbHookHandle = Win32.SetWindowsHookEx(Win32.WH_KEYBOARD_LL, _kbHookCallback, Win32.GetModuleHandle(null), 0);
        }
        else if (!needKb && _kbHookHandle != IntPtr.Zero)
        {
            try { Win32.UnhookWindowsHookEx(_kbHookHandle); } catch { }
            _kbHookHandle = IntPtr.Zero;
        }
    }

    private void UninstallHookNative()
    {
        if (_hookHandle != IntPtr.Zero)
        {
            try { Win32.UnhookWindowsHookEx(_hookHandle); } catch { }
            _hookHandle = IntPtr.Zero;
        }
        if (_kbHookHandle != IntPtr.Zero)
        {
            try { Win32.UnhookWindowsHookEx(_kbHookHandle); } catch { }
            _kbHookHandle = IntPtr.Zero;
        }
    }

    private IntPtr KeyboardHookProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (nCode >= 0 && (uint)wParam == Win32.WM_KEYDOWN && _settings.Enabled && !_sleepDetector.IsSleeping)
            {
                uint leftVk = Volatile.Read(ref _singleStepLeftVk);
                uint rightVk = Volatile.Read(ref _singleStepRightVk);
                if (leftVk != 0 || rightVk != 0)
                {
                    uint vk = (uint)Marshal.ReadInt32(lParam);
                    int delta = (leftVk != 0 && vk == leftVk) ? -1 : (rightVk != 0 && vk == rightVk) ? 1 : 0;
                    if (delta != 0 &&
                        !IsKeyDown(Win32.VK_CONTROL) &&
                        !IsKeyDown(Win32.VK_MENU) &&
                        !IsKeyDown(Win32.VK_SHIFT) &&
                        !IsKeyDown(Win32.VK_LWIN) &&
                        !IsKeyDown(Win32.VK_RWIN) &&
                        IsDesktopOrShellForeground())
                    {
                        var handler = SingleKeyScreenStep;
                        if (handler != null)
                        {
                            ThreadPool.QueueUserWorkItem(state =>
                            {
                                try { ((Action<int>)state!)(delta); } catch { }
                            }, handler);
                        }
                        return (IntPtr)1;
                    }
                }
            }
        }
        catch { }

        return Win32.CallNextHookEx(_kbHookHandle, nCode, wParam, lParam);
    }

    private bool IsDesktopOrShellForeground()
    {
        IntPtr fg = Win32.GetForegroundWindow();
        if (fg == IntPtr.Zero) return true;

        IntPtr overlay = _overlayHwndProvider();
        if (overlay != IntPtr.Zero && fg == overlay) return true;

        var h = _handlesProvider();
        if (fg == h.Progman || fg == h.DefView || fg == h.ListView) return true;

        string cls = Win32.GetClassNameString(fg);
        return cls is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "SHELLDLL_DefView";
    }

    private IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (nCode >= 0)
            {
                uint msg = (uint)wParam;
                if (msg == Win32.WM_MOUSEWHEEL)
                {
                    if (TryHandleMouseWheel(lParam, isHorizontal: false)) return (IntPtr)1;
                }
                else if (msg == Win32.WM_MOUSEHWHEEL)
                {
                    if (TryHandleMouseWheel(lParam, isHorizontal: true)) return (IntPtr)1;
                }
                else if (msg == Win32.WM_LBUTTONDOWN || msg == Win32.WM_LBUTTONUP ||
                         msg == Win32.WM_RBUTTONDOWN || msg == Win32.WM_RBUTTONUP)
                {
                    bool isDown = msg == Win32.WM_LBUTTONDOWN || msg == Win32.WM_RBUTTONDOWN;
                    var btnHandler = isDown ? MouseButtonDown : null;
                    if (btnHandler != null)
                    {
                        // Never run arbitrary subscribers synchronously inside WH_MOUSE_LL (risks LowLevelHooksTimeout).
                        ThreadPool.QueueUserWorkItem(static h => { try { ((Action)h!)(); } catch { } }, btnHandler);
                    }

#if DEBUG
                    if (VisualHud is { IsEnabled: true } hud)
                    {
                        var hs = Marshal.PtrToStructure<Win32.MSLLHOOKSTRUCT>(lParam);
                        bool isRight = msg == Win32.WM_RBUTTONDOWN || msg == Win32.WM_RBUTTONUP;
                        hud.NotifyMouseButton(hs.pt.X, hs.pt.Y, isRight, isDown);
                    }
#endif
                }
            }
        }
        catch
        {
            // Never let exceptions cross native user32 callback boundary.
        }

        return Win32.CallNextHookEx(_hookHandle, nCode, wParam, lParam);
    }

    private bool TryHandleMouseWheel(IntPtr lParam, bool isHorizontal)
    {
        var hookStruct = Marshal.PtrToStructure<Win32.MSLLHOOKSTRUCT>(lParam);
        short wheelDelta = Win32.GetWheelDelta(hookStruct.mouseData);
        if (wheelDelta == 0) return false;
        // Precision Touchpad / WM_MOUSEHWHEEL uses positive = scroll right (opposite of vertical wheel convention).
        if (isHorizontal) wheelDelta = wheelDelta == short.MinValue ? short.MaxValue : (short)-wheelDelta;

        DebugLogger.Telemetry.WheelEventsSeen++;

        if (!_settings.Enabled)
        {
            RecordWheelDecision(wheelDelta, hookStruct.pt, IntPtr.Zero, "PASSED(Disabled)", false);
            return false;
        }

        if (_sleepDetector.IsSleeping)
        {
            RecordWheelDecision(wheelDelta, hookStruct.pt, IntPtr.Zero, $"PASSED(Sleep:{_sleepDetector.SleepReason})", false);
            return false;
        }

        var guiInfo = new Win32.GUITHREADINFO { cbSize = Marshal.SizeOf<Win32.GUITHREADINFO>() };
        if (Win32.GetGUIThreadInfo(0, ref guiInfo) &&
            (guiInfo.flags & (Win32.GUI_INMENUMODE | Win32.GUI_POPUPMENUMODE)) != 0)
        {
            RecordWheelDecision(wheelDelta, hookStruct.pt, IntPtr.Zero, "PASSED(MenuOpen)", false);
            return false;
        }

        if (IsConfiguredModifierPressed(_settings.GlobalModifierKey))
        {
            RecordWheelDecision(wheelDelta, hookStruct.pt, IntPtr.Zero, $"INTERCEPTED(Mod:{_settings.GlobalModifierKey})", true);
            ScrollImpulse?.Invoke(wheelDelta);
            return true;
        }

        if (_settings.GlobalModifierKey != ScrollModifierKey.Ctrl && IsKeyDown(Win32.VK_CONTROL))
        {
            RecordWheelDecision(wheelDelta, hookStruct.pt, IntPtr.Zero, "PASSED(CtrlMod)", false);
            return false;
        }

        if (_settings.GlobalModifierKey != ScrollModifierKey.Shift && IsKeyDown(Win32.VK_SHIFT))
        {
            RecordWheelDecision(wheelDelta, hookStruct.pt, IntPtr.Zero, "PASSED(ShiftMod)", false);
            return false;
        }

        if (IsInTaskbarHotzone(hookStruct.pt))
        {
            RecordWheelDecision(wheelDelta, hookStruct.pt, IntPtr.Zero, "INTERCEPTED(TaskbarHotzone)", true);
            HotzoneWheelTriggered?.Invoke();
            ScrollImpulse?.Invoke(wheelDelta);
            return true;
        }

        IntPtr hit = Win32.WindowFromPoint(hookStruct.pt);
        IntPtr indicator = _indicatorHwndProvider();
        if (indicator != IntPtr.Zero && hit == indicator)
        {
            RecordWheelDecision(wheelDelta, hookStruct.pt, hit, "INTERCEPTED(IndicatorBar)", true);
            HotzoneWheelTriggered?.Invoke();
            ScrollImpulse?.Invoke(wheelDelta);
            return true;
        }

        if (IsDesktopOrCanvasHandle(hit))
        {
            string tag = hit == _overlayHwndProvider() ? "INTERCEPTED(CanvasHit)" : "INTERCEPTED(DesktopHit)";
            RecordWheelDecision(wheelDelta, hookStruct.pt, hit, tag, true);
            ScrollImpulse?.Invoke(wheelDelta);
            return true;
        }

        RecordWheelDecision(wheelDelta, hookStruct.pt, hit, "PASSED(NonDesktopWindow)", false);
        return false;
    }

    public void EnsureHookHealthy()
    {
        if (_disposed) return;
        int tid = Volatile.Read(ref _hookThreadNativeId);
        if (tid != 0 && _hookThread != null)
        {
            // Must unhook + reinstall ON the hook's owning message-pump thread.
            Win32.PostThreadMessage((uint)tid, WmAppReinstallHook, IntPtr.Zero, IntPtr.Zero);
        }
        else
        {
            Start();
        }
    }

    private bool IsInTaskbarHotzone(Win32.POINT pt)
    {
        var h = _handlesProvider();
        int hotzonePx = Math.Max(4, (int)Math.Round(_settings.BottomHotzoneLogicalPx * (Math.Max(96u, h.Dpi) / 96.0)));
        bool autoHide = h.IsTaskbarAutoHide;

        switch (h.TaskbarEdge)
        {
            case Win32.ABE_LEFT:
                if (pt.Y < h.WorkTop || pt.Y > h.WorkBottom) return false;
                return autoHide
                    ? (pt.X >= h.WorkLeft + 3 && pt.X <= h.WorkLeft + 6 + hotzonePx)
                    : (pt.X >= h.WorkLeft - 2 && pt.X <= h.WorkLeft + hotzonePx);
            case Win32.ABE_RIGHT:
                if (pt.Y < h.WorkTop || pt.Y > h.WorkBottom) return false;
                return autoHide
                    ? (pt.X >= h.WorkRight - 6 - hotzonePx && pt.X <= h.WorkRight - 3)
                    : (pt.X >= h.WorkRight - hotzonePx && pt.X <= h.WorkRight + 2);
            case Win32.ABE_TOP:
                if (pt.X < h.WorkLeft || pt.X > h.WorkRight) return false;
                return autoHide
                    ? (pt.Y >= h.WorkTop + 3 && pt.Y <= h.WorkTop + 6 + hotzonePx)
                    : (pt.Y >= h.WorkTop - 2 && pt.Y <= h.WorkTop + hotzonePx);
            case Win32.ABE_BOTTOM:
            default:
                if (pt.X < h.WorkLeft || pt.X > h.WorkRight) return false;
                return autoHide
                    ? (pt.Y >= h.WorkBottom - hotzonePx - 6 && pt.Y <= h.WorkBottom - 3)
                    : (pt.Y >= h.WorkBottom - hotzonePx && pt.Y <= h.WorkBottom + 2);
        }
    }

    private bool IsDesktopOrCanvasHandle(IntPtr target)
    {
        if (target == IntPtr.Zero) return false;

        IntPtr canvas = _overlayHwndProvider();
        if (canvas != IntPtr.Zero && target == canvas && _isOverlayVisibleProvider()) return true;

        var handles = _handlesProvider();
        if (target == handles.ListView || target == handles.DefView || target == handles.Progman ||
            (handles.DesktopWorkerW != IntPtr.Zero && target == handles.DesktopWorkerW)) return true;

        IntPtr root = Win32.GetAncestor(target, Win32.GA_ROOT);
        if (root != IntPtr.Zero && (root == handles.Progman ||
            (handles.DesktopWorkerW != IntPtr.Zero && root == handles.DesktopWorkerW))) return true;

        return Win32.GetClassNameString(target) == "WPEDesktopDX11Window";
    }

    private void RecordWheelDecision(short delta, Win32.POINT pt, IntPtr hit, string decision, bool intercepted)
    {
        if (intercepted) DebugLogger.Telemetry.WheelEventsIntercepted++;

#if DEBUG
        bool hudActive = VisualHud is { IsEnabled: true };
        if (VerboseWheelLog)
        {
            string hitInfo = hit == IntPtr.Zero ? "-" : $"0x{hit.ToInt64():X}[{Win32.GetClassNameString(hit)}]";
            string summary = $"delta={delta} pt=({pt.X},{pt.Y}) hit={hitInfo} -> {decision}";
            DebugLogger.Log("Wheel", summary);
            DebugLogger.Telemetry.LastWheelDecision = summary;
        }
        else if (intercepted || hudActive)
        {
            DebugLogger.Telemetry.LastWheelDecision = decision;
        }

        if (hudActive) VisualHud!.NotifyWheel(pt.X, pt.Y, delta, decision, intercepted);
#endif
    }

    private static bool IsConfiguredModifierPressed(ScrollModifierKey key) => key switch
    {
        ScrollModifierKey.Alt => IsKeyDown(Win32.VK_MENU),
        ScrollModifierKey.Ctrl => IsKeyDown(Win32.VK_CONTROL),
        ScrollModifierKey.Shift => IsKeyDown(Win32.VK_SHIFT),
        _ => false
    };

    private static bool IsKeyDown(int vk) => (Win32.GetAsyncKeyState(vk) & 0x8000) != 0;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeSignaled, 1) != 0) return;
        _disposed = true;
        int tid = Volatile.Read(ref _hookThreadNativeId);
        if (_hookThread != null && tid != 0)
        {
            Win32.PostThreadMessage((uint)tid, WmAppStopHookThread, IntPtr.Zero, IntPtr.Zero);
            bool exited = _hookThread.Join(2000);
            if (exited) { try { _hookThreadReady.Dispose(); } catch { } }
        }
        else
        {
            try { _hookThreadReady.Dispose(); } catch { }
        }
    }
}
