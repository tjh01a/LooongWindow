using System.Diagnostics;
using System.Runtime.InteropServices;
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
    private const string UltraMutexName = @"Local\LooongWindow_UltraSmooth_SingleInstance_Mutex";
    private const string MainEditionMutexName = @"Local\LooongWindow_SingleInstance_Mutex";
    private const string NativeEditionMutexName = @"Local\LooongWindow_Native_SingleInstance_Mutex";

    [STAThread]
    private static void Main(string[] args)
    {
        Win32.SetProcessDpiAwarenessContext(Win32.DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);

        if (args.Length >= 2 && args[0] == "--watchdog" && int.TryParse(args[1], out int mainPid))
        {
            Watchdog.Run(mainPid);
            return;
        }

        using var mutex = new Mutex(true, UltraMutexName, out bool isFirstInstance);
        if (!isFirstInstance)
        {
            MessageBox.Show(
                "LooongWindow 已经在后台运行中，请查看右下角系统托盘图标。",
                "LooongWindow",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            return;
        }

        bool otherMainRunning = IsMutexHeld(MainEditionMutexName);
        bool otherNativeRunning = IsMutexHeld(NativeEditionMutexName);
        if (otherMainRunning || otherNativeRunning)
        {
            var choice = MessageBox.Show(
                "检测到另一个 LooongWindow 实例正在运行。\n\n两个实例同时运行会互相抢桌面。\n点击【是】：让正在运行的实例安全复原桌面并关闭，然后启动当前这个（推荐）。\n点击【否】：取消本次启动。",
                "LooongWindow - 启动确认",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question);
            if (choice != DialogResult.Yes) return;

            TryCloseOtherEditionProcesses();
            for (int i = 0; i < 30 && (IsMutexHeld(MainEditionMutexName) || IsMutexHeld(NativeEditionMutexName)); i++)
                Thread.Sleep(150);
        }

        AppSettings.MigrateLegacyDataIfNeeded();
        ApplicationConfiguration.Initialize();
#if DEBUG
        DebugLogger.InitSession();
        SpringTrace.InitIfRequested();
#endif

        // Latency tuning: High priority + opt out of Windows 11 EcoQoS throttling.
        // Note: timeBeginPeriod(1) is deferred until after pre-flight checks so every exit path balances timeEndPeriod(1).
        try { Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.High; } catch { }
        try { Win32.DisableProcessEcoQoS(); } catch { }

        Process? watchdogProcess = Watchdog.SpawnForCurrentProcess();

        var handles = DesktopWindowFinder.FindDesktop();
        if (handles == null)
        {
            Watchdog.SignalCleanExitAndStop(watchdogProcess);
            MessageBox.Show("未找到 Windows 原生桌面窗口（SHELLDLL_DefView / SysListView32）。", "启动失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        bool timerPeriodSet = false;
        try { timerPeriodSet = Win32.timeBeginPeriod(1) == 0; } catch { }

        var settings = AppSettings.Load();
        Loc.Initialize(settings.UiLanguage);
        bool silentStart = args.Any(a =>
            string.Equals(a, "--autostart", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(a, "--silent", StringComparison.OrdinalIgnoreCase));

        DesktopGpuRenderer? gpuRenderer = null;
        try
        {
            var cb = DesktopGpuRenderer.ComputeSafeCanvasBounds(handles);
            gpuRenderer = new DesktopGpuRenderer(cb.Width, cb.Height, handles.Progman, cb.Left, cb.Top);
        }
        catch (Exception ex)
        {
            DebugLogger.Log("GPU", $"DirectComposition init failed: {ex.Message}");
        }

        var engine = new VirtualSpaceEngine(handles.ScreenWidth, handles.RefreshRateHz, settings, externalDriveMode: true);
        var driver = new DesktopIconDriver(handles, engine, settings, gpuRenderer);
        var windowDriver = new WindowManagerDriver(engine, settings, () => driver.Handles);
        var sleepDetector = new SleepDetector(() => driver.Handles, settings);
        LevelIndicatorWindow? indicator = null;
        EdgeGlowWindow? edgeGlow = null;
        FrameConductor? conductor = null;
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
            try { conductor?.Dispose(); } catch { }
            try { windowDriver.DeactivateModeBAndPullBack("UnhandledException"); } catch { }
            try { driver.RestoreNativeLayout(); } catch { }
            DebugLogger.FlushAndStop();
        };
        Application.ApplicationExit += (_, _) =>
        {
            try { conductor?.Dispose(); } catch { }
            try { trayHost?.PerformSafeShutdown(exitApp: false); } catch { }
        };

        try
        {
            int crashRecoveredWins = WindowManagerDriver.RecoverWindowsFromCrashSnapshot();
            if (crashRecoveredWins > 0)
            {
                DebugLogger.Log("Recovery", $"Startup crash recovery pulled back {crashRecoveredWins} window(s).");
            }

            if (!driver.InitializeOnStartup(out bool recoveredFromCrash))
            {
                MessageBox.Show("无法读取桌面图标，请检查权限后重试。", "LooongWindow 启动失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
            if (crashRecoveredWins > 0) recoveredFromCrash = true;

            // Start VBlank-locked master frame conductor AFTER initial capture so initial GPU setup runs undisturbed.
            conductor = new FrameConductor(engine, driver, windowDriver);
            conductor.Start();

            try
            {
                indicator = new LevelIndicatorWindow(
                    settings,
                    engine,
                    sleepDetector,
                    () => driver.Handles,
                    onWheelImpulse: delta => driver.NotifyWheelActivity(delta),
                    onJumpToViewport: targetVp => engine.ScrollTo(targetVp, easeOutDurationMs: 280));
            }
            catch (Exception ex)
            {
                DebugLogger.Log("Indicator", $"Indicator init failed: {ex.Message}");
            }

            try
            {
                edgeGlow = new EdgeGlowWindow(settings, engine, sleepDetector, () => driver.Handles);
            }
            catch (Exception ex)
            {
                DebugLogger.Log("EdgeGlow", $"EdgeGlow init failed: {ex.Message}");
            }

            sleepDetector.ForegroundChanged += fg => windowDriver.HandleForegroundChanged(fg);
            sleepDetector.SleepStateChanged += (sleeping, reason) =>
            {
                if (sleeping)
                {
                    engine.StopImmediately();
                    windowDriver.SetSleepSuspended(true);
                }
                else
                {
                    windowDriver.SetSleepSuspended(false);
                }
                indicator?.HandleSleepStateChanged(sleeping);
                edgeGlow?.HandleSleepStateChanged(sleeping);
            };
            sleepDetector.Start();
            windowDriver.StartHooks();

            if (settings.Enabled && settings.WorkMode == WorkMode.ModeB_Ultrawide)
            {
                windowDriver.ActivateModeB(engine.CurrentViewportX);
            }

            // Conductor already drives windows & icon GPU frames in lockstep on each drawn frame.
            // FrameTick updates the bottom spirit-level indicator & vertical edge glow strips.
            engine.FrameTick += viewportX =>
            {
                indicator?.NotifyViewportChanged(viewportX);
                edgeGlow?.NotifyViewportChanged(viewportX);
            };

            mouseHook.ScrollImpulse += delta =>
            {
                indicator?.NotifyActivity();
                edgeGlow?.NotifyActivity(delta);
                driver.NotifyWheelActivity(delta);
            };
            mouseHook.HotzoneWheelTriggered += () => indicator?.NotifyActivity();
            mouseHook.SingleKeyScreenStep += delta =>
            {
                indicator?.NotifyActivity();
                driver.StepScreenByDelta(delta);
            };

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
                silentStart,
                edgeGlow);

            // 3-way mutual exclusion handoff: if main or native edition starts while UltraSmooth is running,
            // cleanly restore native desktop & exit so the user never gets two versions fighting.
            using var coexistGuard = new System.Windows.Forms.Timer { Interval = 1000 };
            coexistGuard.Tick += (_, _) =>
            {
                try
                {
                    if (trayHost == null) return;
                    if (!IsMutexHeld(MainEditionMutexName) && !IsMutexHeld(NativeEditionMutexName)) return;
                    coexistGuard.Stop();
                    DebugLogger.Log("Coexistence", "Another LooongWindow edition started; UltraSmooth yielding desktop cleanly.");
                    trayHost.PerformSafeShutdown(exitApp: true, restoreFromPermanentBackup: false);
                }
                catch { }
            };
            coexistGuard.Start();

            DebugLogger.Log("Startup", "LooongWindow running: VBlank conductor + analytic spring + pixel-aligned motion + Mode B lockstep.");
            Application.Run(trayHost);
        }
        catch (Exception ex)
        {
            try { conductor?.Dispose(); } catch { }
            try { windowDriver.DeactivateModeBAndPullBack("StartupException"); } catch { }
            try { driver.RestoreNativeLayout(); } catch { }
            MessageBox.Show($"LooongWindow 运行异常，已自动恢复桌面状态：\n{ex.Message}", "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            try { conductor?.Dispose(); } catch { }
            try { AppSettings.FlushPendingSave(); } catch { }

            // Restore desktop & windows BEFORE deleting running.lock and stopping Watchdog so a hang/crash
            // during shutdown still leaves Watchdog armed to recover the desktop safely.
            try
            {
                if (trayHost != null)
                {
                    trayHost.PerformSafeShutdown(exitApp: false);
                }
                else
                {
                    try { windowDriver.DeactivateModeBAndPullBack("ShutdownFallback"); } catch { }
                    try { driver.RestoreNativeLayout(); } catch { }
                }
            }
            catch { }

            try { edgeGlow?.Dispose(); } catch { }
            try { sleepDetector.Dispose(); } catch { }
            try { mouseHook.Dispose(); } catch { }
            try { engine.Dispose(); } catch { }
            try { indicator?.Dispose(); } catch { }
            try { windowDriver.Dispose(); } catch { }
            try { driver.Dispose(); } catch { }
            try { gpuRenderer?.Dispose(); } catch { }

            try { StatePersistence.ReleaseRunLock(); } catch { }
            try { Watchdog.SignalCleanExitAndStop(watchdogProcess); } catch { }

            if (timerPeriodSet) { try { Win32.timeEndPeriod(1); } catch { } }
#if DEBUG
            SpringTrace.Close();
            DebugLogger.FlushAndStop();
#endif
        }
    }

    private static bool IsMutexHeld(string name)
    {
        const uint SYNCHRONIZE = 0x00100000;
        IntPtr h = OpenMutex(SYNCHRONIZE, false, name);
        if (h == IntPtr.Zero) return false;
        CloseHandle(h);
        return true;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern IntPtr OpenMutex(uint dwDesiredAccess, bool bInheritHandle, string lpName);

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr hObject);

    private static void TryCloseOtherEditionProcesses()
    {
        try
        {
            foreach (var p in Process.GetProcessesByName("LooongWindow"))
            {
                using (p)
                try
                {
                    if (p.Id == Environment.ProcessId) continue;
                    IntPtr msgWnd = FindWindowByCaptionInProcess(p.Id, "LooongWindow.MsgWindow");
                    if (msgWnd == IntPtr.Zero) continue;

                    SendMessageTimeout(msgWnd, 0x0011, IntPtr.Zero, IntPtr.Zero, 2, 3000, out _);
                    SendMessageTimeout(msgWnd, 0x0016, new IntPtr(1), IntPtr.Zero, 2, 8000, out _);
                    Thread.Sleep(1800);

                    try
                    {
                        using var stopEvt = EventWaitHandle.OpenExisting($@"Local\LooongWindow_WatchdogStop_{p.Id}");
                        stopEvt.Set();
                    }
                    catch { }

                    Thread.Sleep(400);
                    try
                    {
                        using var fresh = Process.GetProcessById(p.Id);
                        if (!fresh.HasExited) fresh.Kill(entireProcessTree: false);
                    }
                    catch { }
                }
                catch { }
            }
        }
        catch { }
    }

    private static IntPtr FindWindowByCaptionInProcess(int pid, string exactCaption)
    {
        IntPtr found = IntPtr.Zero;
        EnumWindows((h, _) =>
        {
            GetWindowThreadProcessId(h, out uint wpid);
            if (wpid == pid)
            {
                var sb = new System.Text.StringBuilder(256);
                GetWindowText(h, sb, sb.Capacity);
                if (string.Equals(sb.ToString(), exactCaption, StringComparison.Ordinal))
                {
                    found = h;
                    return false;
                }
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hWnd, System.Text.StringBuilder lpString, int nMaxCount);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam, uint fuFlags, uint uTimeout, out IntPtr lpdwResult);
}
