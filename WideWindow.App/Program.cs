using System.Diagnostics;
using WideWindow.Core;
using WideWindow.Desktop;
using WideWindow.Diagnostics;
using WideWindow.Indicator;
using WideWindow.Input;
using WideWindow.Interop;
using WideWindow.Tray;
using WideWindow.Windows;

namespace WideWindow;

internal static class Program
{
    private const string SingleInstanceMutexName = @"Local\LooongWindow_SingleInstance_Mutex";

    [STAThread]
    private static void Main(string[] args)
    {
        // Enforce Per-Monitor V2 DPI awareness before any Win32 or WinForms call
        Win32.SetProcessDpiAwarenessContext(Win32.DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);

        // Zero-CPU companion watchdog mode (must run before WinForms init)
        if (args.Length >= 2 && args[0] == "--watchdog" && int.TryParse(args[1], out int mainPid))
        {
            Watchdog.Run(mainPid);
            return;
        }

        using var mutex = new Mutex(true, SingleInstanceMutexName, out bool isFirstInstance);
        if (!isFirstInstance)
        {
            MessageBox.Show(
                "LooongWindow（长长长窗口）已在后台运行，请在右下角系统托盘查看图标。",
                "LooongWindow",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            return;
        }

        ApplicationConfiguration.Initialize();
        DebugLogger.InitSession();

        Process? watchdogProcess = Watchdog.SpawnForCurrentProcess();

        var handles = DesktopWindowFinder.FindDesktop();
        if (handles == null)
        {
            Watchdog.SignalCleanExitAndStop(watchdogProcess);
            MessageBox.Show(
                "未找到 Windows 原生桌面窗口（SHELLDLL_DefView / SysListView32），无法启动。",
                "LooongWindow 启动失败",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
            return;
        }

        var settings = AppSettings.Load();
        bool silentStart = args.Any(a =>
            string.Equals(a, "--autostart", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(a, "--silent", StringComparison.OrdinalIgnoreCase));
        DesktopGpuRenderer? gpuRenderer = null;
        try
        {
            gpuRenderer = new DesktopGpuRenderer(handles.ScreenWidth, handles.ScreenHeight, handles.Progman, handles.MonitorLeft, handles.MonitorTop);
        }
        catch (Exception ex)
        {
            DebugLogger.Log("GPU", $"DirectComposition init failed: {ex.Message}");
        }

        var engine = new VirtualSpaceEngine(handles.ScreenWidth, handles.RefreshRateHz, settings);
        var driver = new DesktopIconDriver(handles, engine, settings, gpuRenderer);
        var windowDriver = new WindowManagerDriver(engine, settings, () => driver.Handles);
        var sleepDetector = new SleepDetector(() => driver.Handles, settings);
        LevelIndicatorWindow? indicator = null;
        var mouseHook = new MouseHookService(
            handlesProvider: () => driver.Handles,
            overlayHwndProvider: () => gpuRenderer?.OverlayHandle ?? IntPtr.Zero,
            isOverlayVisibleProvider: () => gpuRenderer?.IsOverlayVisible ?? false,
            indicatorHwndProvider: () => indicator?.Handle ?? IntPtr.Zero,
            sleepDetector: sleepDetector,
            settings: settings);

        TrayHost? trayHost = null;

        AppDomain.CurrentDomain.UnhandledException += (_, _) =>
        {
            try { windowDriver.DeactivateModeBAndPullBack("UnhandledException"); } catch { }
            try { driver.RestoreNativeLayout(); } catch { }
            DebugLogger.FlushAndStop();
        };
        Application.ApplicationExit += (_, _) =>
        {
            try { trayHost?.PerformSafeShutdown(exitApp: false); } catch { }
        };

        try
        {
            // Recover any windows left off-screen by a previous crash before initializing
            int crashRecoveredWins = WindowManagerDriver.RecoverWindowsFromCrashSnapshot();
            if (crashRecoveredWins > 0)
            {
                DebugLogger.Log("Recovery", $"Startup crash recovery pulled back {crashRecoveredWins} window(s).");
            }

            if (!driver.InitializeOnStartup(out bool recoveredFromCrash))
            {
                MessageBox.Show(
                    "无法附加到桌面进程读取图标坐标，请检查权限后重试。",
                    "LooongWindow 启动失败",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
                return;
            }
            if (crashRecoveredWins > 0) recoveredFromCrash = true;

            // Event-driven sleep detector + Mode B cross-screen focus auto-glide + Stage 3 bottom indicator
            try
            {
                indicator = new LevelIndicatorWindow(
                    settings,
                    engine,
                    sleepDetector,
                    () => driver.Handles,
                    onWheelImpulse: delta => driver.NotifyWheelActivity(delta),
                    onJumpToViewport: targetVp => engine.ScrollTo(targetVp, easeOutDurationMs: 280));
                DebugLogger.Log("Indicator", $"Bottom spirit-level indicator initialized ({handles.RefreshRateHz}Hz, DPI={handles.Dpi}).");
            }
            catch (Exception ex)
            {
                DebugLogger.Log("Indicator", $"Indicator init failed: {ex.Message}");
            }

            sleepDetector.ForegroundChanged += fg => windowDriver.HandleForegroundChanged(fg);
            sleepDetector.SleepStateChanged += (sleeping, reason) =>
            {
                indicator?.HandleSleepStateChanged(sleeping);
                DebugLogger.Log("Sleep", sleeping ? $"Entered sleep ({reason})" : $"Woke up ({reason})");
            };
            sleepDetector.Start();
            windowDriver.StartHooks();

            if (settings.Enabled && settings.WorkMode == WorkMode.ModeB_Ultrawide)
            {
                windowDriver.ActivateModeB(engine.CurrentViewportX);
            }

            engine.FrameTick += viewportX =>
            {
                // Wake WindowMoveWorker FIRST (0.001ms lock-free mailbox) so Core B dispatches SetWindowPos
                // in parallel with Core A's D3D11/DComp icon draw -> both land in the EXACT same DWM VSync frame!
                if (windowDriver.IsModeBActive)
                {
                    windowDriver.ApplyViewport(viewportX);
                }
                driver.ApplyViewport(viewportX);
                indicator?.NotifyViewportChanged(viewportX);
            };
            engine.AnimationSettled += viewportX =>
            {
                driver.OnAnimationSettled(viewportX);
                if (windowDriver.IsModeBActive)
                {
                    windowDriver.OnAnimationSettled(viewportX);
                }
                indicator?.NotifyViewportChanged(viewportX);
            };
            mouseHook.ScrollImpulse += delta =>
            {
                indicator?.NotifyActivity();
                driver.NotifyWheelActivity(delta);
            };
            mouseHook.HotzoneWheelTriggered += () => indicator?.NotifyActivity();

            mouseHook.Start();

            trayHost = new TrayHost(
                settings,
                engine,
                driver,
                windowDriver,
                indicator,
                mouseHook,
                sleepDetector,
                recoveredFromCrash,
                silentStart);

            Application.Run(trayHost);
        }
        catch (Exception ex)
        {
            try { windowDriver.DeactivateModeBAndPullBack("StartupException"); } catch { }
            try { driver.RestoreNativeLayout(); } catch { }
            MessageBox.Show(
                $"LooongWindow 运行异常，已自动尝试恢复桌面状态：\n{ex.Message}",
                "LooongWindow 错误",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        }
        finally
        {
            sleepDetector.Dispose();
            mouseHook.Dispose();
            engine.Dispose();
            indicator?.Dispose();
            windowDriver.Dispose();
            driver.Dispose();
            gpuRenderer?.Dispose();
            Watchdog.SignalCleanExitAndStop(watchdogProcess);
            DebugLogger.FlushAndStop();
        }
    }
}
