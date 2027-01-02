using System.Runtime.InteropServices;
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
    private const int QuickSearchHotkeyId = 9002;
    private const int ScreenJumpHotkeyBase = 9010; // 9010..9018 -> Screens 1..9
    private const int ScreenStepLeftHotkeyId = 9020;
    private const int ScreenStepRightHotkeyId = 9021;

    private sealed class SystemMessageWindow : NativeWindow, IDisposable
    {
        private readonly Action _onShutdown;
        private readonly Action _onSessionEndQuery;
        private readonly Action<string> _onSafeModeReset;
        private readonly Action<string> _onSystemChanged;
        private readonly Action _onThemeChanged;
        private readonly Action<int> _onHotkeyId;
        private readonly Action _onSessionLock;
        private readonly Action _onSessionUnlock;
        private readonly Action _onPowerResume;
        private readonly uint _taskbarCreatedMsg;
        private bool _wtsRegistered;
        private readonly List<int> _registeredHotkeys = new();

        public SystemMessageWindow(
            Action onShutdown,
            Action onSessionEndQuery,
            Action<string> onSafeModeReset,
            Action<string> onSystemChanged,
            Action onThemeChanged,
            Action<int> onHotkeyId,
            Action onSessionLock,
            Action onSessionUnlock,
            Action onPowerResume)
        {
            _onShutdown = onShutdown;
            _onSessionEndQuery = onSessionEndQuery;
            _onSafeModeReset = onSafeModeReset;
            _onSystemChanged = onSystemChanged;
            _onThemeChanged = onThemeChanged;
            _onHotkeyId = onHotkeyId;
            _onSessionLock = onSessionLock;
            _onSessionUnlock = onSessionUnlock;
            _onPowerResume = onPowerResume;
            _taskbarCreatedMsg = Win32.RegisterWindowMessage("TaskbarCreated");
            CreateHandle(new CreateParams { Caption = "LooongWindow.MsgWindow" });
            if (Handle != IntPtr.Zero)
            {
                _wtsRegistered = Win32.WTSRegisterSessionNotification(Handle, Win32.NOTIFY_FOR_THIS_SESSION);
            }
        }

        private void ClearAllHotkeys()
        {
            if (Handle == IntPtr.Zero) return;
            foreach (int id in _registeredHotkeys)
            {
                Win32.UnregisterHotKey(Handle, id);
            }
            _registeredHotkeys.Clear();
        }

        private void TryRegister(int id, uint mods, uint vk)
        {
            if (Win32.RegisterHotKey(Handle, id, mods | Win32.MOD_NOREPEAT, vk))
            {
                _registeredHotkeys.Add(id);
            }
        }

        public void UpdateAllGlobalHotkeys(AppSettings settings)
        {
            if (Handle == IntPtr.Zero) return;
            ClearAllHotkeys();

            if (HotkeyHelper.TryParse(settings.ModeSwitchHotkey, out uint mMods, out uint mVk))
            {
                TryRegister(ModeSwitchHotkeyId, mMods, mVk);
            }

            if (HotkeyHelper.TryParse(settings.QuickSearchHotkey, out uint qMods, out uint qVk))
            {
                TryRegister(QuickSearchHotkeyId, qMods, qVk);
            }

            uint jumpMod = settings.ScreenJumpModifierKey switch
            {
                ScrollModifierKey.Alt => Win32.MOD_ALT,
                ScrollModifierKey.Ctrl => Win32.MOD_CONTROL,
                ScrollModifierKey.Shift => Win32.MOD_SHIFT,
                _ => 0u
            };
            if (jumpMod != 0)
            {
                int count = Math.Clamp(settings.ScreenMultiplier, 1, 9);
                for (int i = 0; i < count; i++)
                {
                    TryRegister(ScreenJumpHotkeyBase + i, jumpMod, (uint)(Keys.D1 + i));
                }
            }

            if (HotkeyHelper.TryParse(settings.ScreenStepLeftHotkey, out uint slMods, out uint slVk, allowSingleKey: true) && slMods != 0)
            {
                TryRegister(ScreenStepLeftHotkeyId, slMods, slVk);
            }
            if (HotkeyHelper.TryParse(settings.ScreenStepRightHotkey, out uint srMods, out uint srVk, allowSingleKey: true) && srMods != 0)
            {
                TryRegister(ScreenStepRightHotkeyId, srMods, srVk);
            }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == (int)Win32.WM_QUERYENDSESSION)
            {
                // Never destroy engine/hooks/tray here: Windows may cancel shutdown later.
                // Only save state/snapshot and allow shutdown.
                try { _onSessionEndQuery(); } catch { }
                m.Result = (IntPtr)1;
                return;
            }
            else if (m.Msg == (int)Win32.WM_ENDSESSION)
            {
                // wParam != 0 means session is actually ending; wParam == 0 means shutdown was canceled.
                if (m.WParam.ToInt64() != 0)
                {
                    try { _onShutdown(); } catch { }
                    m.Result = IntPtr.Zero;
                    return;
                }
                if (Handle != IntPtr.Zero) base.WndProc(ref m);
                return;
            }
            else if (m.Msg == (int)Win32.WM_HOTKEY)
            {
                _onHotkeyId(m.WParam.ToInt32());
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
                    _onSessionUnlock();
                }
            }
            else if (m.Msg == (int)Win32.WM_POWERBROADCAST)
            {
                int pbt = m.WParam.ToInt32();
                if (pbt == Win32.PBT_APMRESUMEAUTOMATIC || pbt == Win32.PBT_APMRESUMESUSPEND)
                {
                    _onPowerResume();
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
                    // Filter unrelated setting broadcasts (audio, input, network, etc.) so they don't rebuild WPF pages or recapture icons.
                    string? settingName = m.LParam != IntPtr.Zero ? Marshal.PtrToStringUni(m.LParam) : null;
                    bool isThemeRelated = string.IsNullOrEmpty(settingName) ||
                        settingName.Contains("ImmersiveColorSet", StringComparison.OrdinalIgnoreCase) ||
                        settingName.Contains("LightTheme", StringComparison.OrdinalIgnoreCase) ||
                        settingName.Contains("ThemeMode", StringComparison.OrdinalIgnoreCase) ||
                        settingName.Contains("AccentColor", StringComparison.OrdinalIgnoreCase);
                    if (isThemeRelated) _onThemeChanged();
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
                ClearAllHotkeys();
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
    private readonly EdgeGlowWindow? _edgeGlow;
    private readonly MouseHookService _mouseHook;
    private readonly SleepDetector _sleepDetector;
    private readonly SystemMessageWindow _msgWindow;
    private readonly ContextMenuStrip _contextMenu;
    private readonly Font _boldMenuFont;
    private readonly NotifyIcon _trayIcon;
    private Icon _currentTrayIcon;
    private readonly SynchronizationContext? _uiSyncContext;
#if DEBUG
    private readonly DebugVisualHud _visualHud;
    private DebugWindow? _debugWindow;
#endif
    private SettingsWindow? _settingsWindow;
    private readonly Action _onLanguageChangedHandler;
    private readonly Action<bool, string> _onSleepStateChangedHandler;

    private readonly ToolStripMenuItem _statusItem;
    private readonly List<(ToolStripItem Item, string Zh)> _trayMenuZh = new();

    private void CollectTrayMenuZh(ToolStripItemCollection items)
    {
        foreach (ToolStripItem item in items)
        {
            if (!ReferenceEquals(item, _statusItem) && item is not ToolStripSeparator && !string.IsNullOrEmpty(item.Text))
                _trayMenuZh.Add((item, item.Text));
            if (item is ToolStripDropDownItem dd && dd.DropDownItems.Count > 0)
                CollectTrayMenuZh(dd.DropDownItems);
        }
    }
    private readonly ToolStripMenuItem _enabledItem;
    private readonly ToolStripMenuItem _modeAItem;
    private readonly ToolStripMenuItem _modeBItem;
    private readonly ToolStripMenuItem _wrapModeItem;
    private readonly ToolStripMenuItem _widthMenuItem;
#if DEBUG
    private readonly ToolStripMenuItem _devHudItem;
    private bool _prevVerboseWheelLog;
#endif

    private volatile bool _exiting;
    private volatile bool _pausedForLock;
    private int _unlockDebounceGen;
    private int _displayResetDebounceGen;
    private int _themeDebounceGen;

    private void HandleSessionEndQuery()
    {
        // Read-only persistence preparation only; nothing destroyed or hidden.
        _settings.SaveImmediate();
    }

    public TrayHost(
        AppSettings settings,
        VirtualSpaceEngine engine,
        DesktopIconDriver driver,
        WindowManagerDriver windowDriver,
        LevelIndicatorWindow? indicator,
        MouseHookService mouseHook,
        SleepDetector sleepDetector,
        bool recoveredFromCrash,
        bool silentStart = false,
        EdgeGlowWindow? edgeGlow = null)
    {
        _settings = settings;
        _engine = engine;
        _driver = driver;
        _windowDriver = windowDriver;
        _indicator = indicator;
        _edgeGlow = edgeGlow ?? EdgeGlowWindow.Instance;
        _mouseHook = mouseHook;
        _sleepDetector = sleepDetector;
        _uiSyncContext = SynchronizationContext.Current;

        _msgWindow = new SystemMessageWindow(
            onShutdown: () => PerformSafeShutdown(exitApp: false, restoreFromPermanentBackup: false),
            onSessionEndQuery: HandleSessionEndQuery,
            onSafeModeReset: ScheduleSafeModeReset,
            onSystemChanged: reason => _driver.MarkNativeContentDirty(reason),
            onThemeChanged: HandleThemeChanged,
            onHotkeyId: HandleGlobalHotkeyId,
            onSessionLock: HandleSessionLock,
            onSessionUnlock: HandleSessionUnlock,
            onPowerResume: HandlePowerResume);

        _currentTrayIcon = IconFactory.CreateTrayIcon(
            _settings.WorkMode,
            _settings.Enabled && !_sleepDetector.IsSleeping,
            IconFactory.IsTaskbarLightTheme());

        _contextMenu = new ContextMenuStrip();
        _boldMenuFont = new Font(_contextMenu.Font, FontStyle.Bold);
        var menu = _contextMenu;

        var titleItem = new ToolStripMenuItem("LooongWindow")
        {
            Enabled = false,
            Font = _boldMenuFont
        };
        _statusItem = new ToolStripMenuItem("状态初始化中...") { Enabled = false };

        var settingsItem = new ToolStripMenuItem("打开设置...", null, (_, _) => ShowSettingsWindow())
        {
            Font = _boldMenuFont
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
#if DEBUG
        var debugItem = new ToolStripMenuItem("开发者调试台 (Debug Inspector)", null, (_, _) => ShowDebugWindow());
        _devHudItem = new ToolStripMenuItem("开发者屏幕调试 HUD (录屏显操作)", null, (_, _) => ToggleVisualHud());
#endif

        var restoreAndExitItem = new ToolStripMenuItem("恢复原始桌面并退出", null, (_, _) => PerformSafeShutdown(exitApp: true, restoreFromPermanentBackup: true))
        {
            Font = _boldMenuFont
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
#if DEBUG
        menu.Items.Add(debugItem);
        menu.Items.Add(_devHudItem);
#endif
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(restoreAndExitItem);
        menu.Items.Add(exitKeepLayoutItem);

        CollectTrayMenuZh(menu.Items);
        _onLanguageChangedHandler = () =>
        {
            if (_exiting) return;
            PostToUiThread(() => { if (!_exiting) RefreshMenuState(); });
        };
        Loc.LanguageChanged += _onLanguageChangedHandler;

        menu.Opening += (_, _) => RefreshMenuState();

#if DEBUG
        _visualHud = new DebugVisualHud(_settings, _engine, _driver, _windowDriver, _sleepDetector);
        _mouseHook.VisualHud = _visualHud;
#endif

        SyncAllHotkeys();

        _trayIcon = new NotifyIcon
        {
            Icon = _currentTrayIcon,
            Text = "LooongWindow",
            ContextMenuStrip = menu,
            Visible = true
        };
        _trayIcon.DoubleClick += (_, _) => ShowSettingsWindow();

        _onSleepStateChangedHandler = (_, _) =>
        {
            if (!_exiting)
            {
                PostToUiThread(() => { if (!_exiting) RefreshTrayIcon(); });
            }
        };
        _sleepDetector.SleepStateChanged += _onSleepStateChangedHandler;

        if (!silentStart)
        {
            ShowStartupNotice(recoveredFromCrash);
            ShowSettingsWindow();
        }
    }

    private void PostToUiThread(Action action)
    {
        if (_uiSyncContext != null && SynchronizationContext.Current != _uiSyncContext)
        {
            try { _uiSyncContext.Post(_ => action(), null); } catch { }
        }
        else
        {
            action();
        }
    }

    private SettingsWindow GetOrCreateSettingsWindow()
    {
        if (_settingsWindow != null) return _settingsWindow;
        var win = new SettingsWindow(
            _settings,
            _engine,
            _driver,
            _windowDriver,
            _indicator,
            onEnabledChanged: SetEnabled,
            onModeChanged: SwitchWorkMode,
            onHotkeyChanged: SyncAllHotkeys,
            onOpenDebugWindow: ShowDebugWindow,
            onRestoreOriginalDesktop: () =>
            {
                _indicator?.HandleSleepStateChanged(true);
                _edgeGlow?.HandleSleepStateChanged(true);
                _windowDriver.DeactivateModeBAndPullBack("ManualEmergencyRestore");
                _engine.SnapToOrigin();
                _driver.RestoreFromPermanentBackup();
                _settings.Enabled = false;
                _settings.Save();
                RefreshMenuState();
                RefreshTrayIcon();
            },
            onResetVirtualLayout: () => _driver.ResetVirtualLayoutToNative(),
            onOpenLogsDir: OpenDebugLogsDirectory,
            sleepDetector: _sleepDetector);
        System.Windows.Forms.Integration.ElementHost.EnableModelessKeyboardInterop(win);
        win.Closed += (_, _) =>
        {
            if (ReferenceEquals(_settingsWindow, win)) _settingsWindow = null;
            // Reclaim WPF visual tree & DirectWrite caches once settings window closes.
            Task.Delay(1500).ContinueWith(_ =>
            {
                if (!_exiting && _settingsWindow == null)
                {
                    GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
                }
            });
        };
        _settingsWindow = win;
        return win;
    }

    private void SyncAllHotkeys()
    {
        _msgWindow.UpdateAllGlobalHotkeys(_settings);

        uint singleLeftVk = 0;
        if (HotkeyHelper.TryParse(_settings.ScreenStepLeftHotkey, out uint slMods, out uint slVk, allowSingleKey: true) && slMods == 0)
        {
            singleLeftVk = slVk;
        }
        uint singleRightVk = 0;
        if (HotkeyHelper.TryParse(_settings.ScreenStepRightHotkey, out uint srMods, out uint srVk, allowSingleKey: true) && srMods == 0)
        {
            singleRightVk = srVk;
        }
        _mouseHook.UpdateSingleKeyStepHotkeys(singleLeftVk, singleRightVk);
    }

    public void ShowSettingsWindow()
    {
        if (_exiting) return;
        var win = GetOrCreateSettingsWindow();
        if (!win.IsVisible) win.Show();
        if (win.WindowState == System.Windows.WindowState.Minimized)
            win.WindowState = System.Windows.WindowState.Normal;
        win.Activate();
    }

    public void ShowDebugWindow()
    {
#if DEBUG
        if (_exiting) return;
        if (_debugWindow == null || _debugWindow.IsDisposed)
        {
            _debugWindow = new DebugWindow(_settings, _engine, _driver, _windowDriver, _indicator, _mouseHook, _sleepDetector, SwitchWorkMode, _visualHud);
        }
        if (!_debugWindow.Visible) _debugWindow.Show();
        if (_debugWindow.WindowState == FormWindowState.Minimized)
            _debugWindow.WindowState = FormWindowState.Normal;
        _debugWindow.Activate();
#endif
    }

#if DEBUG
    private void ToggleVisualHud()
    {
        if (_exiting) return;
        bool next = !_visualHud.IsEnabled;
        if (next) _prevVerboseWheelLog = _mouseHook.VerboseWheelLog;
        _visualHud.SetEnabled(next);
        _mouseHook.VerboseWheelLog = next ? true : _prevVerboseWheelLog;
        if (_debugWindow != null && !_debugWindow.IsDisposed) _debugWindow.SyncHudCheckbox(next);
    }
#endif

    private void ShowStartupNotice(bool recoveredFromCrash)
    {
        var h = _driver.Handles;
        string prefix = recoveredFromCrash ? Loc.T("检测到上次异常退出，已自动恢复桌面与窗口。\n") : string.Empty;
        string modeLabel = Loc.T(_settings.WorkMode == WorkMode.ModeB_Ultrawide ? "模式 B (虚拟带鱼屏)" : "模式 A (纯图标)");
        string body = Loc.IsEnglish
            ? $"{prefix}Current: {modeLabel} | Screen {h.ScreenWidth}x{h.ScreenHeight} @ {h.RefreshRateHz}Hz\n{Loc.T("双击托盘图标打开设置。")}"
            : $"{prefix}当前：{modeLabel} | 屏幕 {h.ScreenWidth}x{h.ScreenHeight} @ {h.RefreshRateHz}Hz\n{Loc.T("双击托盘图标打开设置。")}";
        _trayIcon.ShowBalloonTip(
            3000,
            Loc.T("LooongWindow 已就绪"),
            body,
            ToolTipIcon.Info);
    }

    private void HandleGlobalHotkeyId(int id)
    {
        if (_exiting || _pausedForLock || _sleepDetector.IsSleeping) return;
        if (id == ModeSwitchHotkeyId)
        {
            ToggleWorkModeByHotkey();
            return;
        }
        if (!_settings.Enabled) return;

        if (id == QuickSearchHotkeyId)
        {
            _driver.ShowQuickSearchOverlay();
        }
        else if (id >= ScreenJumpHotkeyBase && id < ScreenJumpHotkeyBase + 9)
        {
            _driver.JumpToScreenIndex(id - ScreenJumpHotkeyBase);
            if (_settings.EnableBottomIndicator) _indicator?.TriggerPreview(1100);
        }
        else if (id == ScreenStepLeftHotkeyId)
        {
            _driver.StepScreenByDelta(-1);
            if (_settings.EnableBottomIndicator) _indicator?.TriggerPreview(1100);
        }
        else if (id == ScreenStepRightHotkeyId)
        {
            _driver.StepScreenByDelta(1);
            if (_settings.EnableBottomIndicator) _indicator?.TriggerPreview(1100);
        }
    }

    private void ToggleWorkModeByHotkey()
    {
        if (_exiting || _pausedForLock || _sleepDetector.IsSleeping) return;
        var next = _settings.WorkMode == WorkMode.ModeA_IconsOnly
            ? WorkMode.ModeB_Ultrawide
            : WorkMode.ModeA_IconsOnly;
        SwitchWorkMode(next);
        if (_settings.Enabled && _settings.EnableBottomIndicator)
        {
            _indicator?.TriggerPreview(1100);
        }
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
        if (_exiting) return;
        Icon? nextIcon = null;
        try
        {
            nextIcon = IconFactory.CreateTrayIcon(
                _settings.WorkMode,
                _settings.Enabled && !_sleepDetector.IsSleeping,
                IconFactory.IsTaskbarLightTheme());
            _trayIcon.Icon = nextIcon;
            var old = _currentTrayIcon;
            _currentTrayIcon = nextIcon;
            nextIcon = null;
            old?.Dispose();
        }
        catch
        {
            nextIcon?.Dispose();
        }
    }

    private void HandleThemeChanged()
    {
        if (_exiting) return;
        // Trailing-edge 200ms debounce so multi-broadcast Win11 theme flips settle in registry before reading.
        int gen = Interlocked.Increment(ref _themeDebounceGen);
        Task.Delay(200).ContinueWith(_ =>
        {
            if (_exiting || gen != Volatile.Read(ref _themeDebounceGen)) return;
            PostToUiThread(() =>
            {
                if (_exiting || gen != Volatile.Read(ref _themeDebounceGen)) return;
                RefreshTrayIcon();
                _settingsWindow?.RefreshThemeAndPage();
            });
        });
    }

    private void RefreshMenuState()
    {
        bool sleeping = _sleepDetector.ShouldSleep(out string sleepReason);
        string stateText = !_settings.Enabled
            ? "已暂停"
            : sleeping ? $"休眠({sleepReason})" : "运行中";
        string modeTag = _settings.WorkMode == WorkMode.ModeB_Ultrawide ? $"B({_windowDriver.ManagedCount}窗)" : "A";

        int offsetPx = (int)Math.Round(_engine.CurrentViewportX);
        foreach (var (item, zh) in _trayMenuZh)
            item.Text = Loc.T(zh);
        _statusItem.Text = Loc.T($"{stateText} | 模式{modeTag} | {_driver.IconCount}图标 | {_settings.ScreenMultiplier}W | 偏移 {offsetPx}px");
        _enabledItem.Checked = _settings.Enabled;
        _modeAItem.Checked = _settings.WorkMode == WorkMode.ModeA_IconsOnly;
        _modeBItem.Checked = _settings.WorkMode == WorkMode.ModeB_Ultrawide;
        _wrapModeItem.Checked = _settings.BoundaryMode == BoundaryMode.WrapAround;
#if DEBUG
        _devHudItem.Checked = _visualHud.IsEnabled;
#endif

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
            _edgeGlow?.HandleSleepStateChanged(true);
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
            _edgeGlow?.HandleSleepStateChanged(_sleepDetector.IsSleeping);
            _edgeGlow?.RefreshGeometry();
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
        SyncAllHotkeys();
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
        Interlocked.Increment(ref _unlockDebounceGen); // Cancel any pending unlock/resume timer
        if (_windowDriver.IsModeBActive)
        {
            _windowDriver.DeactivateModeBAndPullBack("SessionLock");
        }
        _engine.StopImmediately();
        _engine.SnapToOrigin();
        _driver.PauseToNativeLayout();
        _indicator?.HandleSleepStateChanged(true);
        _edgeGlow?.HandleSleepStateChanged(true);
        DebugLogger.Log("Session", "Locked -> safely restored native desktop without recapturing.");
    }

    private void HandleSessionUnlock()
    {
        if (_exiting) return;
        _pausedForLock = false;
        ScheduleResumeAfterDelay("SessionUnlock", 400);
    }

    private void HandlePowerResume()
    {
        if (_exiting || _pausedForLock)
        {
            // Never clear _pausedForLock on WM_POWERBROADCAST: Windows resumes into the lock screen first,
            // and WTS_SESSION_UNLOCK will fire once the user actually unlocks.
            DebugLogger.Log("Session", "PowerResume ignored while session is still locked.");
            return;
        }
        ScheduleResumeAfterDelay("PowerResume", 400);
    }

    private void ScheduleResumeAfterDelay(string reason, int delayMs)
    {
        int gen = Interlocked.Increment(ref _unlockDebounceGen);
        Task.Delay(delayMs).ContinueWith(_ =>
        {
            if (_exiting || _pausedForLock || gen != Volatile.Read(ref _unlockDebounceGen)) return;
            PostToUiThread(() =>
            {
                if (_exiting || _pausedForLock || gen != Volatile.Read(ref _unlockDebounceGen)) return;
                _mouseHook.EnsureHookHealthy();
                HandleSafeModeReset(reason);
                if (_settings.Enabled)
                {
                    _driver.ResumeFromPause();
                    bool sleeping = _sleepDetector.IsSleeping;
                    _indicator?.HandleSleepStateChanged(sleeping);
                    _edgeGlow?.HandleSleepStateChanged(sleeping);
                }
            });
        });
    }

    private void ScheduleSafeModeReset(string reason)
    {
        if (_exiting || _pausedForLock) return;
        if (reason.StartsWith("ExplorerRestart", StringComparison.OrdinalIgnoreCase))
        {
            HandleSafeModeReset(reason);
            return;
        }
        // Coalesce burst WM_DISPLAYCHANGE + WM_DPICHANGED + SPI_SETWORKAREA into a single reset after 180ms.
        int gen = Interlocked.Increment(ref _displayResetDebounceGen);
        Task.Delay(180).ContinueWith(_ =>
        {
            if (_exiting || _pausedForLock || gen != Volatile.Read(ref _displayResetDebounceGen)) return;
            PostToUiThread(() =>
            {
                if (_exiting || _pausedForLock || gen != Volatile.Read(ref _displayResetDebounceGen)) return;
                HandleSafeModeReset(reason);
            });
        });
    }

    private void HandleSafeModeReset(string reason)
    {
        if (_exiting || _pausedForLock) return;
        double savedVp = _engine.CurrentViewportX;
        bool isExplorerRestart = reason.StartsWith("ExplorerRestart", StringComparison.OrdinalIgnoreCase);
        double targetVp = isExplorerRestart ? 0.0 : savedVp;

        if (_windowDriver.IsModeBActive)
        {
            _windowDriver.DeactivateModeBAndPullBack(reason);
        }
        _driver.EnterSafeModeToOrigin(reason);
        _engine.ApplySettings(_settings);
        _engine.UpdateScreenWidth(_driver.Handles.ScreenWidth, _driver.Handles.RefreshRateHz);
        _engine.SnapTo(targetVp);
        _indicator?.UpdateGeometry();
        _edgeGlow?.RefreshGeometry();

        if (!_settings.Enabled) return;

        _driver.ForceRecaptureNativeLayer();
        _driver.RefreshCurrentFrame();
        if (_settings.WorkMode == WorkMode.ModeB_Ultrawide)
        {
            _windowDriver.ActivateModeB(targetVp);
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

        DebugLogger.Log("Shutdown", $"PerformSafeShutdown(exitApp={exitApp}, restoreBackup={restoreFromPermanentBackup}) starting.");
        try { Loc.LanguageChanged -= _onLanguageChangedHandler; } catch { }
        try { _sleepDetector.SleepStateChanged -= _onSleepStateChangedHandler; } catch { }
        try { AppSettings.FlushPendingSave(); _settings.SaveImmediate(); } catch { }

        // Ordered, idempotent, fault-isolated cleanup:
        // 1. Stop input sources first so no new callbacks arrive during teardown.
        try { _sleepDetector.Dispose(); } catch { }
        try { _mouseHook.Dispose(); } catch { }

        // 2. Stop animation production & overlay strips BEFORE disposing engine/driver.
        try { _indicator?.Dispose(); } catch { }
        try { _edgeGlow?.Dispose(); } catch { }
        try { _engine.Dispose(); } catch { }

        // 3. Mode B pullback through its single-writer worker (with timeout + non-blocking fallback).
        try { _windowDriver.DeactivateModeBAndPullBack("Shutdown"); } catch { }
        try { _windowDriver.Dispose(); } catch { }

        // 4. Restore native desktop visibility, then dispose driver.
        try
        {
            if (restoreFromPermanentBackup) _driver.RestoreFromPermanentBackup();
            else _driver.RestoreNativeLayout();
        }
        catch { }
        try { _driver.Dispose(); } catch { }
        try { StatePersistence.ReleaseRunLock(); } catch { }

        // 5. UI surfaces & tray icon.
        try { _settingsWindow?.ForceClose(); } catch { }
#if DEBUG
        try { _visualHud.Dispose(); } catch { }
        try { _debugWindow?.ForceClose(); } catch { }
        try { _debugWindow?.Dispose(); } catch { }
#endif
        try { _trayIcon.Visible = false; _trayIcon.Dispose(); } catch { }
        try { _contextMenu.Dispose(); } catch { }
        try { _boldMenuFont.Dispose(); } catch { }
        try { _currentTrayIcon.Dispose(); } catch { }
        try { _msgWindow.Dispose(); } catch { }

        DebugLogger.Log("Shutdown", "PerformSafeShutdown cleanup finished.");

        if (exitApp)
        {
            ExitThread();
        }
    }
}
