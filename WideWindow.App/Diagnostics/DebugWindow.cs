using System.Text;
using WideWindow.Core;
using WideWindow.Desktop;
using WideWindow.Indicator;
using WideWindow.Input;
using WideWindow.Windows;

namespace WideWindow.Diagnostics;

/// <summary>
/// Live Debug Inspector for GPU DirectComposition desktop scroll architecture.
/// </summary>
public sealed class DebugWindow : Form
{
    private readonly AppSettings _settings;
    private readonly VirtualSpaceEngine _engine;
    private readonly DesktopIconDriver _driver;
    private readonly WindowManagerDriver _windowDriver;
    private readonly LevelIndicatorWindow? _indicator;
    private readonly MouseHookService _mouseHook;
    private readonly SleepDetector _sleepDetector;
    private readonly DebugVisualHud? _visualHud;
    private readonly Action<WorkMode> _onModeChanged;

    private readonly ComboBox _modeCombo;
    private readonly CheckBox _hudCheck;
    private readonly CheckBox _topMostCheck;
    private readonly CheckBox _pixelSnapCheck;
    private readonly CheckBox _bypassSleepCheck;
    private readonly CheckBox _verboseWheelCheck;
    private bool _userVerboseWheel;
    private bool _syncingUi;
    private string _lastTelemetryText = string.Empty;
    private readonly Font _uiFont;
    private readonly Font _boldUiFont;
    private readonly Font _monoFont;
    private readonly Font _logMonoFont;
    private readonly CheckBox _skipOffscreenCheck;
    private readonly CheckBox _stutterLogCheck;
    private readonly ComboBox _winMoveModeCombo;
    private readonly ComboBox _winHzCombo;
    private readonly Button _recordBtn;
    private readonly PerfSparklineControl _sparkline;
    private readonly TextBox _telemetryBox;
    private readonly TextBox _logBox;
    private readonly System.Windows.Forms.Timer _refreshTimer;

    private bool _allowClose;

    public DebugWindow(
        AppSettings settings,
        VirtualSpaceEngine engine,
        DesktopIconDriver driver,
        WindowManagerDriver windowDriver,
        LevelIndicatorWindow? indicator,
        MouseHookService mouseHook,
        SleepDetector sleepDetector,
        Action<WorkMode> onModeChanged,
        DebugVisualHud? visualHud = null)
    {
        _settings = settings;
        _engine = engine;
        _driver = driver;
        _windowDriver = windowDriver;
        _indicator = indicator;
        _mouseHook = mouseHook;
        _sleepDetector = sleepDetector;
        _visualHud = visualHud;
        _onModeChanged = onModeChanged;

        Text = "LooongWindow 调试台 · 实时性能与诊断";
        Width = 840;
        Height = 760;
        MinimumSize = new Size(660, 480);
        StartPosition = FormStartPosition.Manual;
        var wa = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
        Location = new Point(Math.Max(wa.Left + 20, wa.Right - Width - 30), Math.Max(wa.Top + 20, wa.Bottom - Height - 30));
        _uiFont = new Font("Segoe UI", 9f);
        _boldUiFont = new Font(_uiFont, FontStyle.Bold);
        _monoFont = new Font("Consolas", 9f);
        _logMonoFont = new Font("Consolas", 8.5f);
        Font = _uiFont;
        TopMost = true;

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            RowCount = 8,
            ColumnCount = 1,
            Padding = new Padding(8)
        };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 68));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 215));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        // Row 0: Engine selector & toggles
        var row0 = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            WrapContents = true
        };

        row0.Controls.Add(new Label
        {
            Text = "工作模式:",
            AutoSize = true,
            Margin = new Padding(0, 6, 4, 0)
        });

        _modeCombo = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            Width = 265
        };
        _modeCombo.Items.AddRange(new object[]
        {
            "模式 A: 纯桌面图标横滚 (窗口不动)",
            "模式 B: 虚拟带鱼屏 (图标 + 窗口同步)"
        });
        _modeCombo.SelectedIndex = Math.Clamp((int)_settings.WorkMode, 0, _modeCombo.Items.Count - 1);
        _modeCombo.SelectedIndexChanged += (_, _) =>
        {
            if (_syncingUi) return;
            if (_modeCombo.SelectedIndex >= 0)
            {
                _onModeChanged((WorkMode)_modeCombo.SelectedIndex);
                RefreshTelemetry();
            }
        };
        row0.Controls.Add(_modeCombo);

        _pixelSnapCheck = new CheckBox { Text = "像素对齐(锐利)", AutoSize = true, Checked = _driver.GpuRenderer?.PixelSnapPointSample ?? true, Margin = new Padding(8, 4, 4, 0) };
        _pixelSnapCheck.CheckedChanged += (_, _) =>
        {
            if (_driver.GpuRenderer != null) _driver.GpuRenderer.PixelSnapPointSample = _pixelSnapCheck.Checked;
            DebugLogger.Log("GPU", $"PixelSnapPointSample = {_pixelSnapCheck.Checked}");
        };
        row0.Controls.Add(_pixelSnapCheck);

        _topMostCheck = new CheckBox { Text = "置顶", AutoSize = true, Checked = true, Margin = new Padding(4, 4, 4, 0) };
        _topMostCheck.CheckedChanged += (_, _) => TopMost = _topMostCheck.Checked;
        row0.Controls.Add(_topMostCheck);

        _bypassSleepCheck = new CheckBox { Text = "忽略休眠", AutoSize = true, Checked = _sleepDetector.BypassSleepForDebug, Margin = new Padding(4, 4, 4, 0) };
        _bypassSleepCheck.CheckedChanged += (_, _) =>
        {
            _sleepDetector.BypassSleepForDebug = _bypassSleepCheck.Checked;
            _sleepDetector.Refresh();
            DebugLogger.Log("Debug", $"BypassSleepForDebug = {_bypassSleepCheck.Checked}");
        };
        row0.Controls.Add(_bypassSleepCheck);

        _userVerboseWheel = _mouseHook.VerboseWheelLog;
        _verboseWheelCheck = new CheckBox { Text = "滚轮日志", AutoSize = true, Checked = _mouseHook.VerboseWheelLog, Margin = new Padding(4, 4, 4, 0) };
        _verboseWheelCheck.CheckedChanged += (_, _) =>
        {
            if (_syncingUi) return;
            _userVerboseWheel = _verboseWheelCheck.Checked;
            UpdateEffectiveVerboseWheel();
        };
        row0.Controls.Add(_verboseWheelCheck);

        _hudCheck = new CheckBox
        {
            Text = "屏幕调试HUD(录屏显操作)",
            AutoSize = true,
            Checked = _visualHud?.IsEnabled ?? false,
            ForeColor = Color.FromArgb(0, 115, 200),
            Font = _boldUiFont,
            Margin = new Padding(6, 4, 0, 0)
        };
        _hudCheck.CheckedChanged += (_, _) =>
        {
            if (_syncingUi) return;
            _visualHud?.SetEnabled(_hudCheck.Checked);
            UpdateEffectiveVerboseWheel();
        };
        row0.Controls.Add(_hudCheck);

        // Row 1: Action buttons
        var row1 = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            WrapContents = true,
            Margin = new Padding(0, 4, 0, 4)
        };

        row1.Controls.Add(MakeBtn("← 左滚 260px", () => _driver.NotifyWheelActivity(120)));
        row1.Controls.Add(MakeBtn("右滚 260px →", () => _driver.NotifyWheelActivity(-120)));
        row1.Controls.Add(MakeBtn("← 滚一整屏", () => _driver.NotifyScrollToRequested(_engine.CurrentViewportX - _engine.ScreenWidth)));
        row1.Controls.Add(MakeBtn("滚一整屏 →", () => _driver.NotifyScrollToRequested(_engine.CurrentViewportX + _engine.ScreenWidth)));
        row1.Controls.Add(MakeBtn("回原点 0", () => _driver.NotifyScrollToRequested(0)));
        row1.Controls.Add(MakeBtn("重抓原生截图", () => _driver.ForceRecaptureNativeLayer()));
        row1.Controls.Add(MakeBtn("还原原生桌面", () =>
        {
            _windowDriver.DeactivateModeBAndPullBack("DebugRestoreNative");
            _engine.SnapToOrigin();
            _driver.PauseToNativeLayout();
            _settings.Enabled = false;
            _settings.Save();
            DebugLogger.Log("Manual", "Restored native layout (mode B windows pulled back, paused).");
        }));
        row1.Controls.Add(MakeBtn("拉回所有窗口", () =>
        {
            int n = _windowDriver.PullAllWindowsBackToSafeScreen(resetVirtualCoords: false);
            DebugLogger.Log("Manual", $"已安全拉回 {n} 个窗口到主屏可见区。");
        }));
        row1.Controls.Add(MakeBtn("刷新窗口列表", () =>
        {
            _windowDriver.RefreshManagedWindows();
            RefreshTelemetry();
        }));
        row1.Controls.Add(MakeBtn("重置虚拟布局", () =>
        {
            _driver.ResetVirtualLayoutToNative();
            DebugLogger.Log("Manual", "已将虚拟布局重置回原始位置。");
        }));
        _recordBtn = new Button
        {
            Text = "● 开始录制日志",
            AutoSize = true,
            Padding = new Padding(6, 2, 6, 2),
            Margin = new Padding(0, 2, 6, 2),
            BackColor = Color.FromArgb(45, 115, 200),
            ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat
        };
        _recordBtn.FlatAppearance.BorderSize = 0;
        _recordBtn.Click += (_, _) => ToggleLogRecording();
        row1.Controls.Add(_recordBtn);

        row1.Controls.Add(MakeBtn("保存诊断报告(.md)", SaveReportMarkdown));
        row1.Controls.Add(MakeBtn("打开日志目录", OpenReportDirectory));
        row1.Controls.Add(MakeBtn("复制诊断报告", CopyReportToClipboard));
        row1.Controls.Add(MakeBtn("清空日志", () =>
        {
            DebugLogger.Clear();
            _logBox!.Clear();
        }));

        // Row 2: Live Q-elastic spring tuning bar
        var rowSpring = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            WrapContents = true,
            Margin = new Padding(0, 2, 0, 4)
        };

        var omegaLbl = new Label { Text = $"弹力ω:{_settings.SmoothnessStiffness:F1}", AutoSize = true, Margin = new Padding(0, 6, 2, 0) };
        var omegaBar = new TrackBar
        {
            Minimum = 12, // 0.5 resolution (6.0..36.0)
            Maximum = 72,
            Value = Math.Clamp((int)Math.Round(_settings.SmoothnessStiffness * 2.0), 12, 72),
            Width = 105,
            TickStyle = TickStyle.None,
            AutoSize = false,
            Height = 24
        };
        var zetaLbl = new Label { Text = $"阻尼ζ:{_settings.DampingRatio:F2}", AutoSize = true, Margin = new Padding(6, 6, 2, 0) };
        var zetaBar = new TrackBar
        {
            Minimum = 45,
            Maximum = 125,
            Value = Math.Clamp((int)Math.Round(_settings.DampingRatio * 100), 45, 125),
            Width = 105,
            TickStyle = TickStyle.None,
            AutoSize = false,
            Height = 24
        };

        void ApplySpring(double omega, double zeta)
        {
            _settings.SmoothnessStiffness = omega;
            _settings.DampingRatio = zeta;
            _settings.Save();
            _engine.ApplySettings(_settings);
            omegaLbl.Text = $"弹力ω:{omega:F1}";
            zetaLbl.Text = $"阻尼ζ:{zeta:F2}";
        }

        omegaBar.Scroll += (_, _) => ApplySpring(omegaBar.Value / 2.0, zetaBar.Value / 100.0);
        zetaBar.Scroll += (_, _) => ApplySpring(omegaBar.Value / 2.0, zetaBar.Value / 100.0);

        rowSpring.Controls.Add(omegaLbl);
        rowSpring.Controls.Add(omegaBar);
        rowSpring.Controls.Add(zetaLbl);
        rowSpring.Controls.Add(zetaBar);
        rowSpring.Controls.Add(MakeBtn("Q弹果冻", () => { omegaBar.Value = 32; zetaBar.Value = 68; ApplySpring(16.0, 0.68); }));
        rowSpring.Controls.Add(MakeBtn("灵巧Q弹(默认)", () => { omegaBar.Value = 33; zetaBar.Value = 78; ApplySpring(16.5, 0.78); }));
        rowSpring.Controls.Add(MakeBtn("苹果阻尼", () => { omegaBar.Value = 30; zetaBar.Value = 90; ApplySpring(15.0, 0.90); }));
        rowSpring.Controls.Add(MakeBtn("零回弹", () => { omegaBar.Value = 36; zetaBar.Value = 100; ApplySpring(18.0, 1.00); }));

        // Row 3: Mode B Performance Tuning & A/B Benchmark bar
        var rowPerf = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            WrapContents = true,
            Margin = new Padding(0, 2, 0, 4)
        };

        rowPerf.Controls.Add(new Label { Text = "窗口策略:", AutoSize = true, Margin = new Padding(0, 6, 2, 0) });
        _winMoveModeCombo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 225 };
        _winMoveModeCombo.Items.AddRange(new object[]
        {
            "AsyncSWP (异步队列 · 重软件易慢动作)",
            "AtomicDefer (原子同阻尼 · 推荐默认)"
        });
        _winMoveModeCombo.SelectedIndex = Math.Clamp((int)_settings.WindowMoveMode, 0, _winMoveModeCombo.Items.Count - 1);
        _winMoveModeCombo.SelectedIndexChanged += (_, _) =>
        {
            if (_syncingUi) return;
            _settings.WindowMoveMode = (WindowMoveMode)_winMoveModeCombo.SelectedIndex;
            _settings.Save();
            _engine.ResetPerfStats();
            DebugLogger.Log("Perf", $"WindowMoveMode = {_settings.WindowMoveMode}");
        };
        rowPerf.Controls.Add(_winMoveModeCombo);

        rowPerf.Controls.Add(new Label { Text = "窗口Hz:", AutoSize = true, Margin = new Padding(6, 6, 2, 0) });
        _winHzCombo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 118 };
        _winHzCombo.Items.AddRange(new object[] { "自动丝滑(推荐)", "320Hz", "240Hz", "165Hz", "120Hz", "90Hz", "60Hz" });
        _winHzCombo.SelectedIndex = _settings.WindowSyncHzLimit switch { 320 => 1, 240 => 2, 165 => 3, 120 => 4, 90 => 5, 60 => 6, _ => 0 };
        _winHzCombo.SelectedIndexChanged += (_, _) =>
        {
            if (_syncingUi) return;
            _settings.WindowSyncHzLimit = _winHzCombo.SelectedIndex switch { 1 => 320, 2 => 240, 3 => 165, 4 => 120, 5 => 90, 6 => 60, _ => 0 };
            _settings.Save();
            _engine.ResetPerfStats();
            DebugLogger.Log("Perf", $"WindowSyncHzLimit = {_settings.WindowSyncHzLimit}");
        };
        rowPerf.Controls.Add(_winHzCombo);

        _skipOffscreenCheck = new CheckBox { Text = "跳过屏外窗口", AutoSize = true, Checked = _settings.SkipOffscreenWindowsDuringScroll, Margin = new Padding(8, 4, 4, 0) };
        _skipOffscreenCheck.CheckedChanged += (_, _) =>
        {
            _settings.SkipOffscreenWindowsDuringScroll = _skipOffscreenCheck.Checked;
            _settings.Save();
            _engine.ResetPerfStats();
            DebugLogger.Log("Perf", $"SkipOffscreenWindowsDuringScroll = {_skipOffscreenCheck.Checked}");
        };
        rowPerf.Controls.Add(_skipOffscreenCheck);

        _stutterLogCheck = new CheckBox { Text = "卡顿自动日志", AutoSize = true, Checked = DebugLogger.Telemetry.AutoLogStutters, Margin = new Padding(4, 4, 4, 0) };
        _stutterLogCheck.CheckedChanged += (_, _) => DebugLogger.Telemetry.AutoLogStutters = _stutterLogCheck.Checked;
        rowPerf.Controls.Add(_stutterLogCheck);

        rowPerf.Controls.Add(MakeBtn("重置性能统计", () =>
        {
            _engine.ResetPerfStats();
            _sparkline?.Invalidate();
            DebugLogger.Log("Perf", "Performance counters reset.");
        }));

        // Row 4: Stage 3 Bottom Level Indicator & Auto-Sleep bar
        var rowStage3 = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            WrapContents = true,
            Margin = new Padding(0, 2, 0, 4)
        };

        var indicatorEnableCheck = new CheckBox
        {
            Text = "底部水平仪",
            AutoSize = true,
            Checked = _settings.EnableBottomIndicator,
            Margin = new Padding(0, 4, 6, 0)
        };
        indicatorEnableCheck.CheckedChanged += (_, _) =>
        {
            _settings.EnableBottomIndicator = indicatorEnableCheck.Checked;
            _settings.Save();
            if (!indicatorEnableCheck.Checked) _indicator?.HandleSleepStateChanged(true);
            else _indicator?.TriggerPreview(1600);
            DebugLogger.Log("Indicator", $"EnableBottomIndicator = {_settings.EnableBottomIndicator}");
        };
        rowStage3.Controls.Add(indicatorEnableCheck);

        rowStage3.Controls.Add(new Label { Text = "跳转手势:", AutoSize = true, Margin = new Padding(4, 6, 2, 0) });
        var gestureCombo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 112 };
        gestureCombo.Items.AddRange(new object[] { "双击跳转(默认)", "单击跳转" });
        gestureCombo.SelectedIndex = Math.Clamp((int)_settings.IndicatorJumpGesture, 0, gestureCombo.Items.Count - 1);
        gestureCombo.SelectedIndexChanged += (_, _) =>
        {
            _settings.IndicatorJumpGesture = (IndicatorJumpGesture)gestureCombo.SelectedIndex;
            _settings.Save();
            DebugLogger.Log("Indicator", $"IndicatorJumpGesture = {_settings.IndicatorJumpGesture}");
        };
        rowStage3.Controls.Add(gestureCombo);

        rowStage3.Controls.Add(new Label { Text = "渐隐:", AutoSize = true, Margin = new Padding(6, 6, 2, 0) });
        var fadeCombo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 78 };
        fadeCombo.Items.AddRange(new object[] { "800ms", "1200ms", "1800ms", "2500ms" });
        fadeCombo.SelectedIndex = _settings.IndicatorFadeDelayMs switch { <= 900 => 0, <= 1400 => 1, <= 2100 => 2, _ => 3 };
        fadeCombo.SelectedIndexChanged += (_, _) =>
        {
            _settings.IndicatorFadeDelayMs = fadeCombo.SelectedIndex switch { 0 => 800, 1 => 1200, 2 => 1800, _ => 2500 };
            _settings.Save();
            DebugLogger.Log("Indicator", $"IndicatorFadeDelayMs = {_settings.IndicatorFadeDelayMs}");
        };
        rowStage3.Controls.Add(fadeCombo);

        rowStage3.Controls.Add(new Label { Text = "热区px:", AutoSize = true, Margin = new Padding(6, 6, 2, 0) });
        var hotzoneCombo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 62 };
        hotzoneCombo.Items.AddRange(new object[] { "4px", "6px", "8px", "10px" });
        hotzoneCombo.SelectedIndex = _settings.BottomHotzoneLogicalPx switch { <= 4 => 0, <= 6 => 1, <= 8 => 2, _ => 3 };
        hotzoneCombo.SelectedIndexChanged += (_, _) =>
        {
            _settings.BottomHotzoneLogicalPx = hotzoneCombo.SelectedIndex switch { 0 => 4, 1 => 6, 2 => 8, _ => 10 };
            _settings.Save();
            DebugLogger.Log("Indicator", $"BottomHotzoneLogicalPx = {_settings.BottomHotzoneLogicalPx}");
        };
        rowStage3.Controls.Add(hotzoneCombo);

        var autoSleepCheck = new CheckBox
        {
            Text = "全屏/最大化休眠",
            AutoSize = true,
            Checked = _settings.EnableAutoSleep,
            Margin = new Padding(8, 4, 6, 0)
        };
        autoSleepCheck.CheckedChanged += (_, _) =>
        {
            _settings.EnableAutoSleep = autoSleepCheck.Checked;
            _settings.Save();
            _sleepDetector.Refresh();
            DebugLogger.Log("Sleep", $"EnableAutoSleep = {_settings.EnableAutoSleep}");
        };
        rowStage3.Controls.Add(autoSleepCheck);

        rowStage3.Controls.Add(MakeBtn("预览水平仪", () => _indicator?.TriggerPreview(2600)));

        // Row 5: Live Frame-Time Sparkline Monitor
        _sparkline = new PerfSparklineControl { Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, 4) };

        // Row 6: Live telemetry snapshot box
        _telemetryBox = new TextBox
        {
            Dock = DockStyle.Fill,
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            Font = _monoFont,
            BackColor = Color.FromArgb(24, 24, 28),
            ForeColor = Color.FromArgb(220, 235, 255)
        };

        // Row 7: Live event log
        _logBox = new TextBox
        {
            Dock = DockStyle.Fill,
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Both,
            WordWrap = false,
            Font = _logMonoFont,
            BackColor = Color.FromArgb(16, 16, 20),
            ForeColor = Color.FromArgb(195, 225, 195),
            Text = DebugLogger.GetAllLines()
        };

        root.Controls.Add(row0, 0, 0);
        root.Controls.Add(row1, 0, 1);
        root.Controls.Add(rowSpring, 0, 2);
        root.Controls.Add(rowPerf, 0, 3);
        root.Controls.Add(rowStage3, 0, 4);
        root.Controls.Add(_sparkline, 0, 5);
        root.Controls.Add(_telemetryBox, 0, 6);
        root.Controls.Add(_logBox, 0, 7);
        Controls.Add(root);

        _refreshTimer = new System.Windows.Forms.Timer { Interval = 200 };
        _refreshTimer.Tick += (_, _) => RefreshTelemetry();
        VisibleChanged += (_, _) =>
        {
            if (IsDisposed) return;
            _refreshTimer.Enabled = Visible;
            if (Visible) RefreshTelemetry();
        };
    }

    private void UpdateEffectiveVerboseWheel()
    {
        bool effective = _userVerboseWheel || _hudCheck.Checked || DebugLogger.IsRecording;
        _mouseHook.VerboseWheelLog = effective;
        _syncingUi = true;
        try
        {
            if (_verboseWheelCheck.Checked != effective) _verboseWheelCheck.Checked = effective;
        }
        finally
        {
            _syncingUi = false;
        }
    }

    private static Button MakeBtn(string text, Action onClick)
    {
        var btn = new Button
        {
            Text = text,
            AutoSize = true,
            Padding = new Padding(4, 2, 4, 2),
            Margin = new Padding(0, 2, 6, 2)
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private void RefreshTelemetry()
    {
        if (IsDisposed || !Visible) return;

        // Batched UI log drain (trim strictly below 35000 threshold so we never rewrite 100KB every 200ms!)
        string pending = DebugLogger.DrainPendingDebugUiLines();
        if (!string.IsNullOrEmpty(pending))
        {
            if (_logBox.TextLength + pending.Length > 35000)
            {
                string all = DebugLogger.GetAllLines();
                const int keepChars = 24000;
                if (all.Length > keepChars)
                {
                    int nl = all.IndexOf('\n', all.Length - keepChars);
                    all = nl >= 0 ? all[(nl + 1)..] : all[^keepChars..];
                }
                _logBox.Text = all;
            }
            else
            {
                _logBox.AppendText(pending);
            }
            _logBox.SelectionStart = _logBox.TextLength;
            _logBox.ScrollToCaret();
        }

        _engine.SnapshotPercentiles();
        var t = DebugLogger.Telemetry;
        var sb = new StringBuilder();
        double fps = t.AvgFrameMs > 0.01 ? 1000.0 / t.AvgFrameMs : 0;
        int desiredModeIdx = Math.Clamp((int)_settings.WorkMode, 0, _modeCombo.Items.Count - 1);
        int desiredHzIdx = _settings.WindowSyncHzLimit switch { 320 => 1, 240 => 2, 165 => 3, 120 => 4, 90 => 5, 60 => 6, _ => 0 };
        if (_modeCombo.SelectedIndex != desiredModeIdx || _winHzCombo.SelectedIndex != desiredHzIdx)
        {
            _syncingUi = true;
            try
            {
                if (_modeCombo.SelectedIndex != desiredModeIdx) _modeCombo.SelectedIndex = desiredModeIdx;
                if (_winHzCombo.SelectedIndex != desiredHzIdx) _winHzCombo.SelectedIndex = desiredHzIdx;
            }
            finally
            {
                _syncingUi = false;
            }
        }
        sb.AppendLine($"GPU: {t.GpuAdapterName} [{t.GpuVendor}] ({t.GpuFeatureLevel}) | VSync={t.TargetVsyncMs:F2}ms | DwmFlush={t.LastDwmFlushMs:F2}ms | Stutters={t.StutterCount}");
        sb.AppendLine($"Work: Icon={t.LastIconWorkMs:F2}ms (GPU={t.LastGpuDrawMs:F2}ms, Quads={t.LastDrawQuads}) | Win={t.LastWinWorkMs:F2}ms (peak={t.PeakWinWorkMs:F2}ms, moved={t.LastWinMovedCount}, offskip={t.LastWinSkippedOffscreen}, same={t.LastWinSkippedUnchanged}) | Slowest={t.LastWinSlowestName}({t.LastWinSlowestMs:F2}ms)");
        sb.AppendLine($"Enabled={_settings.Enabled} | WorkMode={_settings.WorkMode} | Boundary={_settings.BoundaryMode} | Width={_settings.ScreenMultiplier}W ({_engine.TotalWidth}px) | Sleep={_sleepDetector.SleepReason}");
        sb.AppendLine($"ViewportX={_engine.CurrentViewportX:F1} | TargetX={t.TargetX:F1} | Anim={_engine.IsAnimating} | Frames={t.TotalFrames} (~{fps:F0} FPS) | p50={t.IntervalP50Ms:F2} p95={t.IntervalP95Ms:F2} p99={t.IntervalP99Ms:F2} max={t.IntervalMaxMs:F2} drops={t.IntervalDrops}");
        sb.AppendLine($"Wheel: seen={t.WheelEventsSeen}, intercepted={t.WheelEventsIntercepted} | Last: {t.LastWheelDecision}");
        sb.AppendLine($"Stage3: Indicator={_settings.EnableBottomIndicator} op={(_indicator?.CurrentOpacity ?? 0f):F2} hover={_indicator?.IsPointerOnTrack ?? false} gesture={_settings.IndicatorJumpGesture} fade={_settings.IndicatorFadeDelayMs}ms hotzone={_settings.BottomHotzoneLogicalPx}px | AutoSleep={_settings.EnableAutoSleep} ({_sleepDetector.SleepReason}) | Refresh={_engine.RefreshRateHz}Hz");
        sb.Append(_driver.GetDiagnosticSnapshot());
        sb.Append(_windowDriver.GetDiagnosticSummary());

        string nextTelemetry = sb.ToString();
        if (!string.Equals(nextTelemetry, _lastTelemetryText, StringComparison.Ordinal) && _telemetryBox.SelectionLength == 0)
        {
            _lastTelemetryText = nextTelemetry;
            _telemetryBox.Text = nextTelemetry;
        }
        _sparkline.Invalidate();

        if (DebugLogger.IsRecording)
        {
            var elapsed = DateTime.Now - DebugLogger.RecordingStartTime;
            _recordBtn.Text = $"■ 结束录制并保存 ({elapsed:mm\\:ss} · {DebugLogger.RecordedLineCount}条)";
        }
    }

    public void SyncHudCheckbox(bool enabled)
    {
        if (IsDisposed) return;
        _syncingUi = true;
        try
        {
            if (_hudCheck.Checked != enabled) _hudCheck.Checked = enabled;
        }
        finally
        {
            _syncingUi = false;
        }
        UpdateEffectiveVerboseWheel();
    }

    private void ToggleLogRecording()
    {
        if (!DebugLogger.IsRecording)
        {
            _engine.ResetPerfStats();
            DebugLogger.StartRecording();
            UpdateEffectiveVerboseWheel();
            _recordBtn.BackColor = Color.FromArgb(205, 48, 48);
            _recordBtn.ForeColor = Color.White;
            _recordBtn.Text = "■ 结束录制并保存 (00:00 · 1条)";
            _sparkline.Invalidate();
            return;
        }

        var (clipText, startTime, endTime, lineCount) = DebugLogger.StopRecording();
        UpdateEffectiveVerboseWheel();
        _recordBtn.BackColor = Color.FromArgb(45, 115, 200);
        _recordBtn.ForeColor = Color.White;
        _recordBtn.Text = "● 开始录制日志";

        SaveMarkdownFile(
            filePrefix: "looongwindow_rec",
            reportTitle: $"LooongWindow 定向录制日志 — {startTime:HH:mm:ss} ~ {endTime:HH:mm:ss} ({(endTime - startTime).TotalSeconds:F1}s, {lineCount} 条)",
            logSectionTitle: $"5. 录制片段日志（共 {lineCount} 条，{startTime:HH:mm:ss.fff} ~ {endTime:HH:mm:ss.fff}）",
            logContent: clipText);
    }

    private static string ResolveReportDirectory()
    {
        try
        {
            // Walk up from exe directory to find workspace root containing WideWindow.sln
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            for (int i = 0; i < 8 && dir != null; i++)
            {
                if (Directory.Exists(Path.Combine(dir.FullName, "debug_logs")))
                {
                    return Path.Combine(dir.FullName, "debug_logs");
                }
                if (File.Exists(Path.Combine(dir.FullName, "WideWindow.sln")) && dir.Parent != null)
                {
                    string wsLogs = Path.Combine(dir.Parent.FullName, "debug_logs");
                    Directory.CreateDirectory(wsLogs);
                    return wsLogs;
                }
                dir = dir.Parent;
            }
        }
        catch
        {
            // Fallback below
        }

        string fallback = Path.Combine(AppSettings.DataDirectory, "debug_logs");
        Directory.CreateDirectory(fallback);
        return fallback;
    }

    private void SaveReportMarkdown()
    {
        SaveMarkdownFile(
            filePrefix: "looongwindow_debug",
            reportTitle: $"LooongWindow 诊断报告 — {DateTime.Now:yyyy-MM-dd HH:mm:ss}",
            logSectionTitle: "5. 完整事件日志（最近 1000 条）",
            logContent: DebugLogger.GetAllLines());
    }

    private void SaveMarkdownFile(string filePrefix, string reportTitle, string logSectionTitle, string logContent)
    {
        try
        {
            _engine.SnapshotPercentiles();
            var t = DebugLogger.Telemetry;
            var h = _driver.Handles;
            string dir = ResolveReportDirectory();
            string fileName = $"{filePrefix}_{DateTime.Now:yyyyMMdd_HHmmss}.md";
            string fullPath = Path.Combine(dir, fileName);

            double fps = t.AvgFrameMs > 0.01 ? 1000.0 / t.AvgFrameMs : 0;
            var sb = new StringBuilder();
            sb.AppendLine($"# {reportTitle}");
            sb.AppendLine();
            sb.AppendLine("## 1. 运行环境与显卡信息");
            sb.AppendLine($"- **操作系统**: `{Environment.OSVersion}` (64位={Environment.Is64BitOperatingSystem})");
            sb.AppendLine($"- **显示器**: `{h.ScreenWidth}×{h.ScreenHeight}` @ `{h.RefreshRateHz}Hz` | 工作区 `{h.WorkWidth}×{h.WorkHeight}` | DPI `{h.Dpi}` ({h.Dpi * 100 / 96}%)");
            sb.AppendLine($"- **GPU**: `{t.GpuAdapterName}` (`{t.GpuVendor}`) | D3D11 `{t.GpuFeatureLevel}`");
            sb.AppendLine($"- **当前配置**: Enabled=`{_settings.Enabled}` | WorkMode=`{_settings.WorkMode}` | Boundary=`{_settings.BoundaryMode}` | Width=`{_settings.ScreenMultiplier}W` (`{_engine.TotalWidth}px`)");
            sb.AppendLine($"- **窗口移动策略**: `{_settings.WindowMoveMode}` | 跳过屏外=`{_settings.SkipOffscreenWindowsDuringScroll}` | 窗口Hz上限=`{(_settings.WindowSyncHzLimit == 0 ? "跟随刷新率" : _settings.WindowSyncHzLimit + "Hz")}`");
            sb.AppendLine($"- **弹簧参数**: `ω={_settings.SmoothnessStiffness:F1}` / `ζ={_settings.DampingRatio:F2}` | 步长=`{_settings.StepPixelsPerNotch:F0}px` | 反转=`{_settings.InvertScroll}`");
            sb.AppendLine($"- **休眠状态**: `{_sleepDetector.SleepReason}` | 自动休眠=`{_settings.EnableAutoSleep}` | 日志源文件: `{DebugLogger.LogFilePath}`");
            sb.AppendLine($"- **水平仪指示器**: 启用=`{_settings.EnableBottomIndicator}` | 跳转手势=`{_settings.IndicatorJumpGesture}` | 渐隐延迟=`{_settings.IndicatorFadeDelayMs}ms` | 底部热区=`{_settings.BottomHotzoneLogicalPx}px` (逻辑)");
            sb.AppendLine();
            sb.AppendLine("## 2. 帧率与耗时统计");
            sb.AppendLine($"- **总帧数**: `{t.TotalFrames}` | 估算平均帧率: `~{fps:F0} FPS` | VSync 预算: `{t.TargetVsyncMs:F2}ms`");
            sb.AppendLine($"- **帧间隔百分位**: `p50={t.IntervalP50Ms:F2}ms` | `p95={t.IntervalP95Ms:F2}ms` | `p99={t.IntervalP99Ms:F2}ms` | `max={t.IntervalMaxMs:F2}ms` | 掉帧=`{t.IntervalDrops}` | 卡顿事件=`{t.StutterCount}`");
            sb.AppendLine($"- **最近一帧拆解**: `Icon={t.LastIconWorkMs:F2}ms` (GPU Draw=`{t.LastGpuDrawMs:F2}ms`, Quads=`{t.LastDrawQuads}`) | `Win={t.LastWinWorkMs:F2}ms` (Peak=`{t.PeakWinWorkMs:F2}ms`, moved=`{t.LastWinMovedCount}`, offskip=`{t.LastWinSkippedOffscreen}`, same=`{t.LastWinSkippedUnchanged}`) | `DwmFlush={t.LastDwmFlushMs:F2}ms`");
            sb.AppendLine($"- **最慢窗口**: `{t.LastWinSlowestName}` (`{t.LastWinSlowestMs:F2}ms`)");
            sb.AppendLine($"- **滚轮计数**: seen=`{t.WheelEventsSeen}` / intercepted=`{t.WheelEventsIntercepted}` | 最近决策: `{t.LastWheelDecision}`");
            sb.AppendLine();
            sb.AppendLine("### 最近 120 帧间隔分布直方图");
            sb.AppendLine(t.BuildIntervalHistogramMarkdown());
            sb.AppendLine();
            sb.AppendLine("## 3. 桌面画布（Route A）状态");
            sb.AppendLine("```text");
            sb.Append(_driver.GetDiagnosticSnapshot());
            sb.AppendLine("```");
            sb.AppendLine();
            sb.AppendLine("## 4. 模式 B 纳管窗口与排除明细");
            sb.AppendLine(_windowDriver.GetDetailedMarkdownTable());
            sb.AppendLine();
            sb.AppendLine($"## {logSectionTitle}");
            sb.AppendLine("```text");
            sb.Append(logContent);
            sb.AppendLine("```");

            File.WriteAllText(fullPath, sb.ToString(), Encoding.UTF8);
            DebugLogger.Log("Debug", $"诊断报告已保存: {fullPath}");
            MessageBox.Show(this, $"日志报告已保存：\n{fullPath}\n\n回到对话框直接叫我看 debug_logs 文件夹即可。", "保存成功", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            DebugLogger.Log("Debug", $"Save markdown report failed: {ex.Message}");
            MessageBox.Show(this, $"保存失败：{ex.Message}", "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private static void OpenReportDirectory()
    {
        try
        {
            string dir = ResolveReportDirectory();
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = dir,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            DebugLogger.Log("Debug", $"Open report directory failed: {ex.Message}");
        }
    }

    private void CopyReportToClipboard()
    {
        try
        {
            var sb = new StringBuilder();
            sb.AppendLine("=== LooongWindow Diagnostic Report ===");
            sb.AppendLine($"Time: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            sb.AppendLine($"LogFile: {DebugLogger.LogFilePath}");
            sb.AppendLine();
            sb.AppendLine(_telemetryBox.Text);
            sb.AppendLine();
            sb.AppendLine("=== Recent Logs ===");
            sb.Append(DebugLogger.GetAllLines());
            Clipboard.SetText(sb.ToString());
            DebugLogger.Log("Debug", "Diagnostic report copied to clipboard.");
        }
        catch (Exception ex)
        {
            DebugLogger.Log("Debug", $"Clipboard copy failed: {ex.Message}");
        }
    }

    public void ForceClose()
    {
        _allowClose = true;
        Close();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_allowClose && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        _refreshTimer.Stop();
        _refreshTimer.Dispose();
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _uiFont.Dispose();
            _boldUiFont.Dispose();
            _monoFont.Dispose();
            _logMonoFont.Dispose();
        }
        base.Dispose(disposing);
    }

    /// <summary>
    /// Compact real-time frame-interval & window-move cost sparkline graph (zero-allocation double-buffered GDI+).
    /// Green = on VSync budget, Amber = >1.35x VSync, Red = dropped frame (>2x VSync), Cyan overlay = Mode B window dispatch ms.
    /// </summary>
    private sealed class PerfSparklineControl : Control
    {
        private readonly float[] _intervals = new float[DebugTelemetry.SparklineSamples];
        private readonly float[] _winWork = new float[DebugTelemetry.SparklineSamples];
        private readonly Pen _targetPen = new(Color.FromArgb(100, 90, 200, 255), 1f) { DashStyle = System.Drawing.Drawing2D.DashStyle.Dash };
        private readonly SolidBrush _greenBrush = new(Color.FromArgb(200, 62, 205, 130));
        private readonly SolidBrush _amberBrush = new(Color.FromArgb(220, 245, 185, 65));
        private readonly SolidBrush _redBrush = new(Color.FromArgb(235, 240, 82, 82));
        private readonly SolidBrush _cyanBrush = new(Color.FromArgb(215, 70, 210, 255));
        private readonly SolidBrush _textBrush = new(Color.FromArgb(190, 210, 225, 245));
        private readonly Font _labelFont = new("Consolas", 8f);

        public PerfSparklineControl()
        {
            DoubleBuffered = true;
            BackColor = Color.FromArgb(18, 20, 26);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            int w = Width;
            int h = Height;
            if (w < 40 || h < 20) return;

            var t = DebugLogger.Telemetry;
            t.CopySparkline(_intervals, _winWork);

            double targetMs = Math.Max(1.0, t.TargetVsyncMs);
            float maxMs = (float)Math.Max(targetMs * 4.0, 12.0);
            for (int i = 0; i < _intervals.Length; i++)
            {
                if (_intervals[i] > maxMs) maxMs = _intervals[i];
            }
            maxMs = Math.Min(maxMs, 50f);

            // Dashed target VSync budget line
            float targetY = h - (float)(targetMs / maxMs) * (h - 6) - 2;
            g.DrawLine(_targetPen, 0, targetY, w, targetY);

            float barW = w / (float)_intervals.Length;
            for (int i = 0; i < _intervals.Length; i++)
            {
                float ms = _intervals[i];
                if (ms <= 0.01f) continue;

                float norm = Math.Min(1f, ms / maxMs);
                float bh = Math.Max(1f, norm * (h - 6));
                float bx = i * barW;
                var brush = ms > targetMs * 2.0 ? _redBrush : (ms > targetMs * 1.35 ? _amberBrush : _greenBrush);
                g.FillRectangle(brush, bx, h - bh - 1, Math.Max(1f, barW - 0.8f), bh);

                float wms = _winWork[i];
                if (wms > 0.05f)
                {
                    float wh = Math.Max(1f, Math.Min(1f, wms / maxMs) * (h - 6));
                    g.FillRectangle(_cyanBrush, bx, h - wh - 1, Math.Max(1f, barW - 0.8f), Math.Min(wh, 3f));
                }
            }

            g.DrawString(
                $"Frame Interval Sparkline (绿=达标 黄=偏慢 红=掉帧 青线=窗口耗时)  VSync={targetMs:F2}ms  Scale=0..{maxMs:F0}ms  PeakWin={t.PeakWinWorkMs:F2}ms  Stutters={t.StutterCount}",
                _labelFont,
                _textBrush,
                6, 3);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _targetPen.Dispose();
                _greenBrush.Dispose();
                _amberBrush.Dispose();
                _redBrush.Dispose();
                _cyanBrush.Dispose();
                _textBrush.Dispose();
                _labelFont.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
