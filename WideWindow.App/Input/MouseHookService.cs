using System.Diagnostics;
using System.Runtime.InteropServices;
using WideWindow.Core;
using WideWindow.Desktop;
using WideWindow.Diagnostics;
using WideWindow.Interop;

namespace WideWindow.Input;

/// <summary>
/// Ultra-lightweight WH_MOUSE_LL hook for Route A:
/// - Only inspects WM_MOUSEWHEEL (~1ns cached sleep read, zero click/drag interception!).
/// - Allows scrolling the desktop canvas even when another non-maximized window has focus,
///   plus global Alt+Wheel (configurable modifier) from anywhere.
/// - Automatically passes through whenever a context menu or popup menu is open or SleepDetector is active.
/// </summary>
public sealed class MouseHookService : IDisposable
{
    private readonly Func<DesktopHandles> _handlesProvider;
    private readonly Func<IntPtr> _overlayHwndProvider;
    private readonly Func<bool> _isOverlayVisibleProvider;
    private readonly Func<IntPtr> _indicatorHwndProvider;
    private readonly SleepDetector _sleepDetector;
    private readonly AppSettings _settings;
    private readonly Win32.LowLevelMouseProc _hookCallback;

    private IntPtr _hookHandle;
    private bool _disposed;

    public bool VerboseWheelLog { get; set; } = false; // Default off in production to keep WH_MOUSE_LL nanosecond-fast & avoid disk I/O (P2-4)
    public DebugVisualHud? VisualHud { get; set; }

    public event Action<int>? ScrollImpulse;
    public event Action? HotzoneWheelTriggered;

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
    }

    public void Start()
    {
        if (_hookHandle != IntPtr.Zero) return;

        using var process = Process.GetCurrentProcess();
        using var module = process.MainModule;
        IntPtr hMod = Win32.GetModuleHandle(module?.ModuleName);

        _hookHandle = Win32.SetWindowsHookEx(Win32.WH_MOUSE_LL, _hookCallback, hMod, 0);
        if (_hookHandle == IntPtr.Zero)
        {
            throw new InvalidOperationException($"Failed to install WH_MOUSE_LL hook, Win32 error {Marshal.GetLastWin32Error()}.");
        }

        DebugLogger.Log("Hook", $"WH_MOUSE_LL installed successfully (handle=0x{_hookHandle.ToInt64():X})");
    }

    private IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            uint msg = (uint)wParam;
            if (msg == Win32.WM_MOUSEWHEEL)
            {
                if (TryHandleMouseWheel(lParam))
                {
                    return (IntPtr)1;
                }
            }
            else if (VisualHud is { IsEnabled: true } hud &&
                (msg == Win32.WM_LBUTTONDOWN || msg == Win32.WM_LBUTTONUP ||
                 msg == Win32.WM_RBUTTONDOWN || msg == Win32.WM_RBUTTONUP))
            {
                var hs = Marshal.PtrToStructure<Win32.MSLLHOOKSTRUCT>(lParam);
                bool isRight = msg == Win32.WM_RBUTTONDOWN || msg == Win32.WM_RBUTTONUP;
                bool isDown = msg == Win32.WM_LBUTTONDOWN || msg == Win32.WM_RBUTTONDOWN;
                hud.NotifyMouseButton(hs.pt.X, hs.pt.Y, isRight, isDown);
            }
        }

        return Win32.CallNextHookEx(_hookHandle, nCode, wParam, lParam);
    }

    private bool TryHandleMouseWheel(IntPtr lParam)
    {
        var hookStruct = Marshal.PtrToStructure<Win32.MSLLHOOKSTRUCT>(lParam);
        short wheelDelta = Win32.GetWheelDelta(hookStruct.mouseData);
        if (wheelDelta == 0) return false;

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

        // Never intercept while a context menu or popup menu is active
        var guiInfo = new Win32.GUITHREADINFO { cbSize = Marshal.SizeOf<Win32.GUITHREADINFO>() };
        if (Win32.GetGUIThreadInfo(0, ref guiInfo) &&
            (guiInfo.flags & (Win32.GUI_INMENUMODE | Win32.GUI_POPUPMENUMODE)) != 0)
        {
            RecordWheelDecision(wheelDelta, hookStruct.pt, IntPtr.Zero, "PASSED(MenuOpen)", false);
            return false;
        }

        // Global modifier + wheel (default Alt + Wheel anywhere)
        if (IsConfiguredModifierPressed(_settings.GlobalModifierKey))
        {
            RecordWheelDecision(wheelDelta, hookStruct.pt, IntPtr.Zero, $"INTERCEPTED(Mod:{_settings.GlobalModifierKey})", true);
            ScrollImpulse?.Invoke(wheelDelta);
            return true;
        }

        // Preserve Ctrl+Wheel if Ctrl isn't the configured modifier
        if (_settings.GlobalModifierKey != ScrollModifierKey.Ctrl && IsKeyDown(Win32.VK_CONTROL))
        {
            RecordWheelDecision(wheelDelta, hookStruct.pt, IntPtr.Zero, "PASSED(CtrlMod)", false);
            return false;
        }

        // Bottom taskbar-edge hotzone check (even when a normal non-maximized window covers the desktop!)
        if (IsInBottomHotzone(hookStruct.pt))
        {
            RecordWheelDecision(wheelDelta, hookStruct.pt, IntPtr.Zero, "INTERCEPTED(BottomHotzone)", true);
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
        if (_hookHandle != IntPtr.Zero)
        {
            Win32.UnhookWindowsHookEx(_hookHandle);
            _hookHandle = IntPtr.Zero;
        }
        Start();
    }

    private bool IsInBottomHotzone(Win32.POINT pt)
    {
        var h = _handlesProvider();
        int hotzonePx = Math.Max(4, (int)Math.Round(_settings.BottomHotzoneLogicalPx * (Math.Max(96u, h.Dpi) / 96.0)));
        if (pt.X < h.WorkLeft || pt.X > h.WorkRight) return false;
        int edgeY = h.WorkBottom;
        // Avoid competing with Win11's bottom 2px auto-hide taskbar reveal strip (P1-4)
        if (h.IsTaskbarAutoHide && h.TaskbarEdge == Win32.ABE_BOTTOM)
        {
            return pt.Y >= edgeY - hotzonePx - 6 && pt.Y <= edgeY - 3;
        }
        return pt.Y >= edgeY - hotzonePx && pt.Y <= edgeY + 2;
    }

    private bool IsDesktopOrCanvasHandle(IntPtr target)
    {
        if (target == IntPtr.Zero) return false;

        IntPtr canvas = _overlayHwndProvider();
        if (canvas != IntPtr.Zero && target == canvas && _isOverlayVisibleProvider())
        {
            return true;
        }

        var handles = _handlesProvider();
        if (target == handles.ListView ||
            target == handles.DefView ||
            target == handles.Progman ||
            (handles.DesktopWorkerW != IntPtr.Zero && target == handles.DesktopWorkerW))
        {
            return true;
        }

        IntPtr root = Win32.GetAncestor(target, Win32.GA_ROOT);
        if (root != IntPtr.Zero && (root == handles.Progman ||
            (handles.DesktopWorkerW != IntPtr.Zero && root == handles.DesktopWorkerW)))
        {
            return true;
        }

        return Win32.GetClassNameString(target) == "WPEDesktopDX11Window";
    }

    private void RecordWheelDecision(short delta, Win32.POINT pt, IntPtr hit, string decision, bool intercepted)
    {
        if (intercepted) DebugLogger.Telemetry.WheelEventsIntercepted++;

        string summary;
        if (VerboseWheelLog)
        {
            string hitInfo = hit == IntPtr.Zero ? "-" : $"0x{hit.ToInt64():X}[{Win32.GetClassNameString(hit)}]";
            summary = $"delta={delta} pt=({pt.X},{pt.Y}) hit={hitInfo} -> {decision}";
            DebugLogger.Log("Wheel", summary);
        }
        else
        {
            summary = $"delta={delta} pt=({pt.X},{pt.Y}) -> {decision}";
        }

        DebugLogger.Telemetry.LastWheelDecision = summary;
        if (VisualHud is { IsEnabled: true } hud)
        {
            hud.NotifyWheel(pt.X, pt.Y, delta, decision, intercepted);
        }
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
        if (_disposed) return;
        _disposed = true;
        if (_hookHandle != IntPtr.Zero)
        {
            Win32.UnhookWindowsHookEx(_hookHandle);
            _hookHandle = IntPtr.Zero;
        }
    }
}
