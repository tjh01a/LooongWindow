using System.Runtime.InteropServices;
using WideWindow.Interop;

namespace WideWindow.Desktop;

/// <summary>
/// Locates the native Windows 11 desktop SysListView32 without modifying Progman/WorkerW hierarchy,
/// guaranteeing 100% compatibility with Wallpaper Engine and other live wallpaper tools.
/// </summary>
public static class DesktopWindowFinder
{
    public static DesktopHandles? FindDesktop()
    {
        IntPtr progman = Win32.FindWindow("Progman", null);
        if (progman == IntPtr.Zero) return null;

        IntPtr defView = Win32.FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
        IntPtr desktopWorkerW = IntPtr.Zero;

        // Fallback for configurations where SHELLDLL_DefView is hosted under a top-level WorkerW
        if (defView == IntPtr.Zero)
        {
            Win32.EnumWindows((hWnd, _) =>
            {
                if (Win32.GetClassNameString(hWnd) == "WorkerW")
                {
                    IntPtr candidate = Win32.FindWindowEx(hWnd, IntPtr.Zero, "SHELLDLL_DefView", null);
                    if (candidate != IntPtr.Zero)
                    {
                        defView = candidate;
                        desktopWorkerW = hWnd;
                        return false;
                    }
                }
                return true;
            }, IntPtr.Zero);
        }
        else
        {
            // On Win11 24H2+, WorkerW (and Wallpaper Engine DX11 child) sits as a sibling child of Progman
            desktopWorkerW = Win32.FindWindowEx(progman, IntPtr.Zero, "WorkerW", null);
        }

        if (defView == IntPtr.Zero) return null;

        IntPtr listView = Win32.FindWindowEx(defView, IntPtr.Zero, "SysListView32", "FolderView");
        if (listView == IntPtr.Zero)
        {
            listView = Win32.FindWindowEx(defView, IntPtr.Zero, "SysListView32", null);
        }
        if (listView == IntPtr.Zero) return null;

        Win32.GetWindowThreadProcessId(listView, out uint pid);

        IntPtr hMon = Win32.MonitorFromPoint(new Win32.POINT(0, 0), Win32.MONITOR_DEFAULTTOPRIMARY);
        var mi = new Win32.MONITORINFOEX { cbSize = Marshal.SizeOf<Win32.MONITORINFOEX>() };
        Win32.GetMonitorInfo(hMon, ref mi);

        var dm = new Win32.DEVMODE { dmSize = (short)Marshal.SizeOf<Win32.DEVMODE>() };
        int refreshHz = 60;
        if (!string.IsNullOrEmpty(mi.szDevice) && Win32.EnumDisplaySettings(mi.szDevice, -1, ref dm) && dm.dmDisplayFrequency > 1)
        {
            refreshHz = dm.dmDisplayFrequency;
        }
        // Normalize integer-truncated broadcast rates (e.g. 59->60, 119->120, 143->144, 239->240, 319->320)
        // while leaving genuine rates (60, 75, 90, 100, 120, 144, 165, 180, 240, 320, 360, etc.) untouched.
        if (refreshHz is 59 or 119 or 143 or 164 or 179 or 239 or 299 or 319 or 359 or 479)
        {
            refreshHz += 1;
        }
        refreshHz = Math.Clamp(refreshHz, 30, 1000);

        uint dpiX = 96;
        try
        {
            if (Win32.GetDpiForMonitor(hMon, 0, out dpiX, out _) != 0 || dpiX == 0)
            {
                dpiX = 96;
            }
        }
        catch
        {
            dpiX = 96;
        }

        int screenW = mi.rcMonitor.Width > 0 ? mi.rcMonitor.Width : 1920;
        int screenH = mi.rcMonitor.Height > 0 ? mi.rcMonitor.Height : 1080;
        int workW = mi.rcWork.Width > 0 ? mi.rcWork.Width : screenW;
        int workH = mi.rcWork.Height > 0 ? mi.rcWork.Height : screenH;

        Win32.GetWindowRect(defView, out var defRc);
        int defL = defRc.Width > 0 ? defRc.Left : mi.rcMonitor.Left;
        int defT = defRc.Height > 0 ? defRc.Top : mi.rcMonitor.Top;
        int defW = defRc.Width > 0 ? defRc.Width : screenW;
        int defH = defRc.Height > 0 ? defRc.Height : screenH;

        int vsL = Win32.GetSystemMetrics(Win32.SM_XVIRTUALSCREEN);
        int vsT = Win32.GetSystemMetrics(Win32.SM_YVIRTUALSCREEN);
        int vsW = Math.Max(screenW, Win32.GetSystemMetrics(Win32.SM_CXVIRTUALSCREEN));
        int vsH = Math.Max(screenH, Win32.GetSystemMetrics(Win32.SM_CYVIRTUALSCREEN));

        bool autoHide = false;
        uint tbEdge = Win32.ABE_BOTTOM;
        try
        {
            var abd = new Win32.APPBARDATA { cbSize = Marshal.SizeOf<Win32.APPBARDATA>() };
            uint state = (uint)Win32.SHAppBarMessage(Win32.ABM_GETSTATE, ref abd).ToUInt64();
            autoHide = (state & Win32.ABS_AUTOHIDE) != 0;
            if (Win32.SHAppBarMessage(Win32.ABM_GETTASKBARPOS, ref abd) != UIntPtr.Zero)
            {
                tbEdge = abd.uEdge;
            }
        }
        catch { }

        return new DesktopHandles
        {
            Progman = progman,
            DefView = defView,
            ListView = listView,
            DesktopWorkerW = desktopWorkerW,
            PrimaryMonitorHandle = hMon,
            ExplorerPid = pid,
            ScreenWidth = screenW,
            ScreenHeight = screenH,
            MonitorLeft = mi.rcMonitor.Left,
            MonitorTop = mi.rcMonitor.Top,
            WorkLeft = mi.rcWork.Left,
            WorkTop = mi.rcWork.Top,
            WorkWidth = workW,
            WorkHeight = workH,
            DefViewLeft = defL,
            DefViewTop = defT,
            DefViewWidth = defW,
            DefViewHeight = defH,
            VirtualScreenLeft = vsL,
            VirtualScreenTop = vsT,
            VirtualScreenWidth = vsW,
            VirtualScreenHeight = vsH,
            IsTaskbarAutoHide = autoHide,
            TaskbarEdge = tbEdge,
            RefreshRateHz = refreshHz,
            Dpi = dpiX
        };
    }
}
