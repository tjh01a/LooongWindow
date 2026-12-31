using WideWindow.Core;
using WideWindow.Desktop;
using WideWindow.Diagnostics;
using WideWindow.Indicator;
using WideWindow.Input;
using WideWindow.Interop;
using WideWindow.Settings;
using WideWindow.Windows;

namespace WideWindow.Tray;

/// <summary>
/// Stage 4 Tray Host:
/// - Adaptive monochrome tray icon (auto-switches light/dark following Win11 taskbar theme, dot hints Mode A/B/Sleep).
/// - Hosts the Win11 Fluent/Mica SettingsWindow & keeps the developer DebugWindow accessible on demand.
/// - Manages global mode-switch hotkey (WM_HOTKEY), display/DPI/work-area safety resets, and clean shutdown.
/// </summary>
public sealed class TrayHost : ApplicationContext
{
    private const int ModeSwitchHotkeyId = 9001;

    private sealed class SystemMessageWindow : NativeWindow, IDisposable
    {
        private readonly Action _onShutdown;
        private readonly Action<string> _onSafeModeReset;
        private readonly Action<string> _onSystemChanged;
        private readonly Action _onThemeChanged;
        private readonly Action _onHotkeyPressed;
        private readonly Action _onSessionLock;
        private readonly Action _onSessionUnlockOrResume;
        private readonly uint _taskbarCreatedMsg;
        private bool _wtsRegistered;
        private bool _hotkeyRegistered;

        public SystemMessageWindow(
            Action onShutdown,
            Action<string> onSafeModeReset,
            Action<string> onSystemChanged,
            Action onThemeChanged,
            Action onHotkeyPressed,
            Action onSessionLock,
            Action onSessionUnlockOrResume)
        {
            _onShutdown = onShutdown;
            _onSafeModeReset = onSafeModeReset;
            _onSystemChanged = onSystemChanged;
            _onThemeChanged = onThemeChanged;
            _onHotkeyPressed = onHotkeyPressed;
            _onSessionLock = onSessionLock;
            _onSessionUnlockOrResume = onSessionUnlockOrResume;
            _taskbarCreatedMsg = Win32.RegisterWindowMessage("TaskbarCreated");
            CreateHandle(new CreateParams { Caption = "LooongWindow.MsgWindow" });
            if (Handle != IntPtr.Zero)
            {
                _wtsRegistered = Win32.WTSRegisterSessionNotification(Handle, Win32.NOTIFY_FOR_THIS_SESSION);
            }
        }

        public void UpdateGlobalHotkey(string? spec)
        {
            if (Handle == IntPtr.Zero) return;
            if (_hotkeyRegistered)
            {
                Win32.UnregisterHotKey(Handle, ModeSwitchHotkeyId);
                _hotkeyRegistered = false;
            }

            if (HotkeyHelper.TryParse(spec, out uint mods, out uint vk))
            {
                _hotkeyRegistered = Win32.RegisterHotKey(Handle, ModeSwitchHotkeyId, mods | Win32.MOD_NOREPEAT, vk);
                DebugLogger.Log("Hotkey", _hotkeyRegistered
                    ? $"Registered global hotkey: {spec}"
                    : $"Failed to register hotkey (in use?): {spec}");
            }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == (int)Win32.WM_QUERYENDSESSION || m.Msg == (int)Win32.WM_ENDSESSION)
            {
                _onShutdown();
            }
            else if (m.Msg == (int)Win32.WM_HOTKEY && m.WParam.ToInt32() == ModeSwitchHotkeyId)
            {
                _onHotkeyPressed();
            }
            else if (m.Msg == (int)Win32.WM_DISPLAYCHANGE || m.Msg == (int)Win32.WM_DPICHANGED)
            {
                _onSafeModeReset($"DisplayOrDpi(0x{m.Msg:X})");
            }
            else if (_taskbarCreatedMsg != 0 && (uint)m.Msg == _taskbarCreatedMsg)
            {
                _onSafeModeReset("ExplorerRestart(TaskbarCreated)");
            }
            else if (m.Msg == (int)Win32.WM_WTSSESSION_CHANGE)
            {
                int wtsEvent = m.WParam.ToInt32();
                if (wtsEvent == Win32.WTS_SESSION_LOCK)
                {
                    // Never PrintWindow-capture while locked (secure desktop returns black frames!) (P1-3)
                    _onSessionLock();
                }
                else if (wtsEvent == Win32.WTS_SESSION_UNLOCK)
                {
                    _onSessionUnlockOrResume();
                }
            }
            else if (m.Msg == (int)Win32.WM_POWERBROADCAST)
            {
                int pbt = m.WParam.ToInt32();
                if (pbt == Win32.PBT_APMRESUMEAUTOMATIC || pbt == Win32.PBT_APMRESUMESUSPEND)
                {
                    _onSessionUnlockOrResume();
                }
            }
            else if (m.Msg == (int)Win32.WM_SETTINGCHANGE)
            {
                if ((uint)m.WParam.ToInt64() == Win32.SPI_SETWORKAREA)
                {
                    _onSafeModeReset("WorkAreaChanged");
                }
                else
                {
                    _onThemeChanged();
                    _onSystemChanged("SettingChange");
                }
            }
            else if (m.Msg == (int)Win32.WM_SYSCOLORCHANGE || m.Msg == (int)Win32.WM_THEMECHANGED)
            {
                _onThemeChanged();
                _onSystemChanged($"Msg=0x{m.Msg:X}");
            }
            base.WndProc(ref m);
        }

        public void Dispose()
        {
            if (Handle != IntPtr.Zero)
            {
                if (_hotkeyRegistered)
                {
                    Win32.UnregisterHotKey(Handle, ModeSwitchHotkeyId);
                    _hotkeyRegistered = false;
                }
                if (_wtsRegistered)
                {
                    Win32.WTSUnRegisterSessionNotification(Handle);
                    _wtsRegistered = false;
                }
                DestroyHandle();
            }
        }
    }

    private readonly AppSettings _settings;
    private readonly VirtualSpaceEngine _engine;
    private readonly DesktopIconDriver _driver;
    private readonly WindowManagerDriver _windowDriver;
    private readonly LevelIndicatorWindow? _indicator;
    private readonly MouseHookService _mouseHook;
    private readonly SleepDetector _sleepDetector;
    private readonly SystemMessageWindow _msgWindow;
    private readonly NotifyIcon _trayIcon;
    private Icon _currentTrayIcon;
    private readonly DebugVisualHud _visualHud;
    private readonly DebugWindow _debugWindow;
    private readonly SettingsWindow _settingsWindow;

    private readonly ToolStripMenuItem _statusItem;
    private readonly ToolStripMenuItem _enabledItem;
    private readonly ToolStripMenuItem _modeAItem;
    private readonly ToolStripMenuItem _modeBItem;
    private readonly ToolStripMenuItem _wrapModeItem;
    private readonly ToolStripMenuItem _widthMenuItem;
    private readonly ToolStripMenuItem _devHudItem;

    private bool _exiting;
    private bool _pausedForLock;

    public TrayHost(
        AppSettings settings,
        VirtualSpaceEngine engine,
        DesktopIconDriver driver,
        WindowManagerDriver windowDriver,
        LevelIndicatorWindow? indicator,
        MouseHookService mouseHook,
        SleepDetector sleepDetector,
        bool recoveredFromCrash,
        bool silentStart = false)
    {
        _settings = settings;
        _engine = engine;
        _driver = driver;
        _windowDriver = windowDriver;
        _indicator = indicator;
        _mouseHook = mouseHook;
        _sleepDetector = sleepDetector;

        _msgWindow = new SystemMessageWindow(
            onShutdown: () => PerformSafeShutdown(exitApp: false, restoreFromPermanentBackup: false),
            onSafeModeReset: HandleSafeModeReset,
            onSystemChanged: reason => _driver.MarkNativeContentDirty(reason),
            onThemeChanged: HandleThemeChanged,
            onHotkeyPressed: ToggleWorkModeByHotkey,
            onSessionLock: HandleSessionLock,
            onSessionUnlockOrResume: HandleSessionUnlockOrResume);

        _currentTrayIcon = IconFactory.CreateTrayIcon(
            _settings.WorkMode,
            _settings.Enabled && !_sleepDetector.IsSleeping,
            IconFactory.IsTaskbarLightTheme());

        var menu = new ContextMenuStrip();

        var titleItem = new ToolStripMenuItem("LooongWindow 长长长窗口 v1.0")
        {
            Enabled = false,
            Font = new Font(menu.Font, FontStyle.Bold)
        };
        _statusItem = new ToolStripMenuItem("状态初始化中...") { Enabled = false };

        var settingsItem = new ToolStripMenuItem("打开设置...", null, (_, _) => ShowSettingsWindow())
        {
            Font = new Font(menu.Font, FontStyle.Bold)
        };

        _enabledItem = new ToolStripMenuItem("启用超宽桌面横滚", null, (_, _) => SetEnabled(!_settings.Enabled))
        {
            Checked = _settings.Enabled
        };

        _modeAItem = new ToolStripMenuItem("模式 A：纯桌面图标横滚", null, (_, _) => SwitchWorkMode(WorkMode.ModeA_IconsOnly))
        {
            Checked = _settings.WorkMode == WorkMode.ModeA_IconsOnly
        };
        _modeBItem = new ToolStripMenuItem("模式 B：虚拟带鱼屏（图标 + 窗口同步）", null, (_, _) => SwitchWorkMode(WorkMode.ModeB_Ultrawide))
        {
            Checked = _settings.WorkMode == WorkMode.ModeB_Ultrawide
        };

        _wrapModeItem = new ToolStripMenuItem("首尾循环环绕模式 (360°)", null, (_, _) => ToggleBoundaryMode())
        {
            Checked = _settings.BoundaryMode == BoundaryMode.WrapAround
        };

        _widthMenuItem = new ToolStripMenuItem("虚拟空间宽度");
        foreach (int mult in new[] { 2, 3, 4, 5, 6, 8, 10 })
        {
            int captured = mult;
            var sub = new ToolStripMenuItem($"{captured} 块标准屏 ({captured}W)", null, (_, _) => SetMultiplier(captured))
            {
                Tag = captured,
                Checked = _settings.ScreenMultiplier == captured
            };
            _widthMenuItem.DropDownItems.Add(sub);
        }

        var centerItem = new ToolStripMenuItem("丝滑回到中心原点 (0)", null, (_, _) => _engine.ScrollTo(0, easeOutDurationMs: 280));
        var previewBarItem = new ToolStripMenuItem("预览底部水平仪光条", null, (_, _) => _indicator?.TriggerPreview(2600));
        var pullBackWinsItem = new ToolStripMenuItem("紧急拉回所有窗口到主屏", null, (_, _) => _windowDriver.PullAllWindowsBackToSafeScreen(resetVirtualCoords: false));
        var resetVirtualItem = new ToolStripMenuItem("重置虚拟图标布局为原始位置", null, (_, _) => _driver.ResetVirtualLayoutToNative());
        var debugItem = new ToolStripMenuItem("开发者调试台 (Debug Inspector)", null, (_, _) => ShowDebugWindow());
        _devHudItem = new ToolStripMenuItem("开发者屏幕调试 HUD (录屏显操作)", null, (_, _) => ToggleVisualHud());

        var restoreAndExitItem = new ToolStripMenuItem("恢复原始桌面并退出", null, (_, _) => PerformSafeShutdown(exitApp: true, restoreFromPermanentBackup: true))
        {
            Font = new Font(menu.Font, FontStyle.Bold)
        };
        var exitKeepLayoutItem = new ToolStripMenuItem("退出（保留虚拟布局，窗口安全归位）", null, (_, _) => PerformSafeShutdown(exitApp: true, restoreFromPermanentBackup: false));

        menu.Items.Add(titleItem);
        menu.Items.Add(_statusItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(settingsItem);
        menu.Items.Add(_enabledItem);
        menu.Items.Add(_modeAItem);
        menu.Items.Add(_modeBItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_wrapModeItem);
        menu.Items.Add(_widthMenuItem);
        menu.Items.Add(centerItem);
        menu.Items.Add(previewBarItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(pullBackWinsItem);
        menu.Items.Add(resetVirtualItem);
        menu.Items.Add(debugItem);
        menu.Items.Add(_devHudItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(restoreAndExitItem);
        menu.Items.Add(exitKeepLayoutItem);

        menu.Opening += (_, _) => RefreshMenuState();

        _visualHud = new DebugVisualHud(_settings, _engine, _driver, _windowDriver, _sleepDetector);
        _mouseHook.VisualHud = _visualHud;
        _debugWindow = new DebugWindow(_settings, _engine, _driver, _windowDriver, _indicator, _mouseHook, _sleepDetector, SwitchWorkMode, _visualHud);

        _settingsWindow = new SettingsWindow(
            _settings,
            _engine,
            _driver,
            _windowDriver,
            _indicator,
            onEnabledChanged: SetEnabled,
            onModeChanged: SwitchWorkMode,
            onHotkeyChanged: () => _msgWindow.UpdateGlobalHotkey(_settings.ModeSwitchHotkey),
            onOpenDebugWindow: ShowDebugWindow,
            onRestoreOriginalDesktop: () =>
            {
                _windowDriver.DeactivateModeBAndPullBack("ManualEmergencyRestore");
                _engine.SnapToOrigin();
                _driver.RestoreFromPermanentBackup();
                _settings.Enabled = false;
                _settings.Save();
                RefreshTrayIcon();
            },
            onResetVirtualLayout: () => _driver.ResetVirtualLayoutToNative(),
            onOpenLogsDir: OpenDebugLogsDirectory);
        System.Windows.Forms.Integration.ElementHost.EnableModelessKeyboardInterop(_settingsWindow);

        _msgWindow.UpdateGlobalHotkey(_settings.ModeSwitchHotkey);

        _trayIcon = new NotifyIcon
        {
            Icon = _currentTrayIcon,
            Text = "LooongWindow 长长长窗口",
            ContextMenuStrip = menu,
            Visible = true
        };
        _trayIcon.DoubleClick += (_, _) => ShowSettingsWindow();

        _sleepDetector.SleepStateChanged += (_, _) =>
        {
            if (!_exiting)
            {
                try { _settingsWindow.Dispatcher.BeginInvoke(RefreshTrayIcon); } catch { }
            }
        };

        if (!silentStart)
        {
            ShowStartupNotice(recoveredFromCrash);
            ShowSettingsWindow();
        }
    }

    public void ShowSettingsWindow()
    {
        if (_exiting) return;
        if (!_settingsWindow.IsVisible) _settingsWindow.Show();
        if (_settingsWindow.WindowState == System.Windows.WindowState.Minimized)
            _settingsWindow.WindowState = System.Windows.WindowState.Normal;
        _settingsWindow.Activate();
    }

    public void ShowDebugWindow()
    {
        if (_exiting || _debugWindow.IsDisposed) return;
        if (!_debugWindow.Visible) _debugWindow.Show();
        if (_debugWindow.WindowState == FormWindowState.Minimized)
            _debugWindow.WindowState = FormWindowState.Normal;
        _debugWindow.Activate();
    }

    private void ToggleVisualHud()
    {
        if (_exiting) return;
        bool next = !_visualHud.IsEnabled;
        _visualHud.SetEnabled(next);
        if (next) _mouseHook.VerboseWheelLog = true;
        _debugWindow.SyncHudCheckbox(next);
    }

    private void ShowStartupNotice(bool recoveredFromCrash)
    {
        var h = _driver.Handles;
        string prefix = recoveredFromCrash ? "检测到上次异常退出，已自动恢复桌面与窗口。\n" : string.Empty;
        string modeLabel = _settings.WorkMode == WorkMode.ModeB_Ultrawide ? "模式 B (虚拟带鱼屏)" : "模式 A (纯图标)";
        _trayIcon.ShowBalloonTip(
            3000,
            "LooongWindow 长长长窗口已就绪",
            $"{prefix}当前：{modeLabel} | 屏幕 {h.ScreenWidth}x{h.ScreenHeight} @ {h.RefreshRateHz}Hz\n双击托盘图标打开设置。",
            ToolTipIcon.Info);
    }

    private void ToggleWorkModeByHotkey()
    {
        var next = _settings.WorkMode == WorkMode.ModeA_IconsOnly
            ? WorkMode.ModeB_Ultrawide
            : WorkMode.ModeA_IconsOnly;
        SwitchWorkMode(next);
        _indicator?.TriggerPreview(1100);
        DebugLogger.Log("Hotkey", $"Switched mode -> {next}");
    }

    private void SwitchWorkMode(WorkMode mode)
    {
        if (_settings.WorkMode == mode && (_windowDriver.IsModeBActive == (mode == WorkMode.ModeB_Ultrawide)))
        {
            RefreshTrayIcon();
            return;
        }

        _settings.WorkMode = mode;
        _settings.Save();

        if (!_settings.Enabled)
        {
            RefreshMenuState();
            RefreshTrayIcon();
            return;
        }

        if (mode == WorkMode.ModeB_Ultrawide)
        {
            _windowDriver.ActivateModeB(_engine.CurrentViewportX);
        }
        else
        {
            _windowDriver.DeactivateModeBAndPullBack("SwitchToModeA");
        }

        RefreshMenuState();
        RefreshTrayIcon();
    }

    private void RefreshTrayIcon()
    {
        try
        {
            var nextIcon = IconFactory.CreateTrayIcon(
                _settings.WorkMode,
                _settings.Enabled && !_sleepDetector.IsSleeping,
                IconFactory.IsTaskbarLightTheme());
            var old = _currentTrayIcon;
            _currentTrayIcon = nextIcon;
            _trayIcon.Icon = nextIcon;
            old?.Dispose();
        }
        catch { }
    }

    private void HandleThemeChanged()
    {
        RefreshTrayIcon();
        try
        {
            _settingsWindow.Dispatcher.BeginInvoke(() =>
            {
                if (!_exiting) _settingsWindow.RefreshThemeAndPage();
            });
        }
        catch { }
    }

    private void RefreshMenuState()
    {
        bool sleeping = _sleepDetector.ShouldSleep(out string sleepReason);
        string stateText = !_settings.Enabled
            ? "已暂停"
            : sleeping ? $"休眠({sleepReason})" : "运行中";
        string modeTag = _settings.WorkMode == WorkMode.ModeB_Ultrawide ? $"B({_windowDriver.ManagedCount}窗)" : "A";

        int offsetPx = (int)Math.Round(_engine.CurrentViewportX);
        _statusItem.Text = $"{stateText} | 模式{modeTag} | {_driver.IconCount}图标 | {_settings.ScreenMultiplier}W | 偏移 {offsetPx}px";
        _enabledItem.Checked = _settings.Enabled;
        _modeAItem.Checked = _settings.WorkMode == WorkMode.ModeA_IconsOnly;
        _modeBItem.Checked = _settings.WorkMode == WorkMode.ModeB_Ultrawide;
        _wrapModeItem.Checked = _settings.BoundaryMode == BoundaryMode.WrapAround;
        _devHudItem.Checked = _visualHud.IsEnabled;

        foreach (ToolStripItem item in _widthMenuItem.DropDownItems)
        {
            if (item is ToolStripMenuItem mi && mi.Tag is int mult)
            {
                mi.Checked = _settings.ScreenMultiplier == mult;
            }
        }
    }

    private void SetEnabled(bool enabled)
    {
        _settings.Enabled = enabled;
        _settings.Save();

        if (!_settings.Enabled)
        {
            _indicator?.HandleSleepStateChanged(true);
            _windowDriver.DeactivateModeBAndPullBack("Paused");
            _engine.SnapToOrigin();
            _driver.PauseToNativeLayout();
        }
        else
        {
            _driver.ResumeFromPause();
            if (_settings.WorkMode == WorkMode.ModeB_Ultrawide)
            {
                _windowDriver.ActivateModeB(_engine.CurrentViewportX);
            }
            _indicator?.UpdateGeometry();
        }
        RefreshTrayIcon();
    }

    private void ToggleBoundaryMode()
    {
        _settings.BoundaryMode = _settings.BoundaryMode == BoundaryMode.WrapAround
            ? BoundaryMode.Bounded
            : BoundaryMode.WrapAround;
        _settings.Save();
        _engine.ApplySettings(_settings);
        _driver.RefreshCurrentFrame();
        if (_windowDriver.IsModeBActive)
        {
            _windowDriver.ApplyViewport(_engine.CurrentViewportX, forceAll: true);
        }
    }

    private void SetMultiplier(int mult)
    {
        _settings.ScreenMultiplier = mult;
        _settings.Save();
        _engine.ApplySettings(_settings);
        _driver.RefreshCurrentFrame();
        if (_windowDriver.IsModeBActive)
        {
            _windowDriver.ApplyViewport(_engine.CurrentViewportX, forceAll: true);
        }
    }

    private void HandleSessionLock()
    {
        if (_exiting) return;
        _pausedForLock = true;
        if (_windowDriver.IsModeBActive)
        {
            _windowDriver.DeactivateModeBAndPullBack("SessionLock");
        }
        _engine.StopImmediately();
        _engine.SnapToOrigin();
        _driver.PauseToNativeLayout();
        _indicator?.HandleSleepStateChanged(true);
        DebugLogger.Log("Session", "Locked -> safely restored native desktop without recapturing.");
    }

    private void HandleSessionUnlockOrResume()
    {
        if (_exiting) return;
        bool wasLocked = _pausedForLock;
        _pausedForLock = false;
        // Wait 400ms after unlock/resume so DWM and GPU driver finish reinitializing before recapture
        Task.Delay(400).ContinueWith(_ =>
        {
            if (_exiting) return;
            try
            {
                _settingsWindow.Dispatcher.BeginInvoke(() =>
                {
                    if (_exiting) return;
                    _mouseHook.EnsureHookHealthy();
                    HandleSafeModeReset(wasLocked ? "SessionUnlock" : "PowerResume");
                    if (_settings.Enabled)
                    {
                        _driver.ResumeFromPause();
                        _indicator?.HandleSleepStateChanged(_sleepDetector.IsSleeping);
                    }
                });
            }
            catch { }
        });
    }

    private void HandleSafeModeReset(string reason)
    {
        if (_exiting || _pausedForLock) return;
        if (_windowDriver.IsModeBActive)
        {
            _windowDriver.DeactivateModeBAndPullBack(reason);
        }
        _driver.EnterSafeModeToOrigin(reason);
        _engine.ApplySettings(_settings);
        _engine.UpdateScreenWidth(_driver.Handles.ScreenWidth, _driver.Handles.RefreshRateHz);
        _indicator?.UpdateGeometry();
        _driver.ForceRecaptureNativeLayer();
        if (_settings.Enabled && _settings.WorkMode == WorkMode.ModeB_Ultrawide)
        {
            _windowDriver.ActivateModeB(0);
        }
    }

    private static void OpenDebugLogsDirectory()
    {
        try
        {
            string dir = AppSettings.DataDirectory;
            var cur = new DirectoryInfo(AppContext.BaseDirectory);
            for (int i = 0; i < 8 && cur != null; i++)
            {
                if (Directory.Exists(Path.Combine(cur.FullName, "debug_logs")))
                {
                    dir = Path.Combine(cur.FullName, "debug_logs");
                    break;
                }
                if (File.Exists(Path.Combine(cur.FullName, "WideWindow.sln")) && cur.Parent != null)
                {
                    dir = Path.Combine(cur.Parent.FullName, "debug_logs");
                    Directory.CreateDirectory(dir);
                    break;
                }
                cur = cur.Parent;
            }
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = dir,
                UseShellExecute = true
            });
        }
        catch { }
    }

    public void PerformSafeShutdown(bool exitApp, bool restoreFromPermanentBackup = true)
    {
        if (_exiting) return;
        _exiting = true;

        // Unhook WinEvent / mouse hooks BEFORE disposing indicator so late events never hit disposed handles
        _sleepDetector.Dispose();
        _mouseHook.Dispose();
        _engine.Dispose();
        _indicator?.Dispose();

        _windowDriver.DeactivateModeBAndPullBack("Shutdown");
        _windowDriver.Dispose();

        if (restoreFromPermanentBackup)
        {
            _driver.RestoreFromPermanentBackup();
            StatePersistence.ReleaseRunLock();
        }
        else
        {
            _driver.RestoreNativeLayout();
        }
        _driver.Dispose();

        _settingsWindow.ForceClose();
        _visualHud.Dispose();
        _debugWindow.ForceClose();
        _debugWindow.Dispose();
        _trayIcon.Visible = false;
        _trayIcon.Dispose();
        _currentTrayIcon.Dispose();
        _msgWindow.Dispose();

        if (exitApp)
        {
            ExitThread();
        }
    }
}
