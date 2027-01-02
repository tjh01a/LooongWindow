using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using WideWindow.Core;
using WideWindow.Desktop;
using WideWindow.Diagnostics;
using WideWindow.Indicator;
using WideWindow.Input;
using WideWindow.Interop;
using WideWindow.Tray;
using WideWindow.Windows;

using WpfBrush = System.Windows.Media.Brush;
using WpfBrushes = System.Windows.Media.Brushes;
using WpfButton = System.Windows.Controls.Button;
using WpfButtonBase = System.Windows.Controls.Primitives.ButtonBase;
using WpfColor = System.Windows.Media.Color;
using WpfColorConverter = System.Windows.Media.ColorConverter;
using WpfComboBox = System.Windows.Controls.ComboBox;
using WpfControl = System.Windows.Controls.Control;
using WpfFontFamily = System.Windows.Media.FontFamily;
using WpfHorizontalAlignment = System.Windows.HorizontalAlignment;
using WpfOrientation = System.Windows.Controls.Orientation;
using WpfPanel = System.Windows.Controls.Panel;
using WpfPath = System.Windows.Shapes.Path;
using WpfTextBox = System.Windows.Controls.TextBox;
using WpfVerticalAlignment = System.Windows.VerticalAlignment;

namespace WideWindow.Settings;

/// <summary>
/// Windows 11 Native Fluent Design (true DWM Mica + transparent CompositionTarget,
/// custom rounded sliders/buttons/scrollbar, silky damped vertical scrolling,
/// rich spring & optical indicator presets).
/// </summary>
public sealed class SettingsWindow : Window
{
    private sealed record NavTab(string Id, string Title, string IconData);

    private static readonly NavTab[] Tabs =
    [
        new("general",   "常规与模式",   "M3 10.5L12 3l9 7.5V20a1 1 0 0 1-1 1h-5v-6H9v6H4a1 1 0 0 1-1-1v-9.5z"),
        new("space",     "空间与手感",   "M2 9.5C7 11.5 17 11.5 22 9.5V16.5C17 14.5 7 14.5 2 16.5Z M12 13a1.5 1.5 0 1 0 0-.01"),
        new("shortcuts", "快捷键",       "M4 6h16a2 2 0 0 1 2 2v8a2 2 0 0 1-2 2H4a2 2 0 0 1-2-2V8a2 2 0 0 1 2-2z M6 10h.01 M10 10h.01 M14 10h.01 M18 10h.01 M8 14h8"),
        new("indicator", "底部水平仪",   "M3 16h18 M6 16c2-5 10-5 12 0 M12 8v2"),
        new("edge",      "边缘毛玻璃光", "M4 3v18 M20 3v18 M4 12h3 M17 12h3 M9 7h6 M9 17h6"),
        new("safety",    "窗口与安全",   "M12 3l7 3v5c0 5-3 8.5-7 10-4-1.5-7-5-7-10V6l7-3z"),
        new("about",     "关于与维护",   "M12 22a10 10 0 1 0 0-20 10 10 0 0 0 0 20z M12 16v-4 M12 8h.01")
    ];

    private readonly AppSettings _settings;
    private readonly VirtualSpaceEngine _engine;
    private readonly DesktopIconDriver _driver;
    private readonly WindowManagerDriver _windowDriver;
    private readonly LevelIndicatorWindow? _indicator;
    private readonly SleepDetector? _sleepDetector;
    private readonly Action<bool> _onEnabledChanged;
    private readonly Action<WorkMode> _onModeChanged;
    private readonly Action _onHotkeyChanged;
    private readonly Action _onOpenDebugWindow;
    private readonly Action _onRestoreOriginalDesktop;
    private readonly Action _onResetVirtualLayout;
    private readonly Action _onOpenLogsDir;

    private bool _isDark;
    private bool _capturingHotkey;
    private bool _suppressSpringCallback;
    private string _activeTab = "general";

    private ScrollViewer? _mainScroll;
    private readonly ContentControl _pageHost = new();
    private readonly List<(string Id, Border Pill, Border AccentBar, TextBlock Label, WpfPath Icon)> _navButtons = new();
    private readonly TextBlock _pageTitleBlock = new();
    private readonly TextBlock _pageSubBlock = new();

    // Smooth damped vertical scrolling state (refresh-rate invariant via Stopwatch)
    private double _scrollTargetY;
    private double _scrollCurrentY;
    private double _scrollVelocityY;
    private bool _scrollAnimating;
    private readonly Stopwatch _scrollWatch = Stopwatch.StartNew();
    private double _lastScrollSec;

    // Theme palette
    private WpfBrush _sidebarBg = null!;
    private WpfBrush _cardBg = null!;
    private WpfBrush _cardBorder = null!;
    private WpfBrush _textPrimary = null!;
    private WpfBrush _textSecondary = null!;
    private WpfBrush _accentBrush = null!;
    private WpfBrush _accentHover = null!;
    private WpfBrush _accentSoft = null!;
    private WpfBrush _navActiveBg = null!;
    private WpfBrush _navHoverBg = null!;
    private WpfBrush _controlBg = null!;
    private WpfBrush _controlHoverBg = null!;
    private WpfBrush _trackBg = null!;
    private WpfBrush _scrollThumbBg = null!;
    private WpfBrush _dangerBg = null!;
    private WpfBrush _dangerFg = null!;

    public SettingsWindow(
        AppSettings settings,
        VirtualSpaceEngine engine,
        DesktopIconDriver driver,
        WindowManagerDriver windowDriver,
        LevelIndicatorWindow? indicator,
        Action<bool> onEnabledChanged,
        Action<WorkMode> onModeChanged,
        Action onHotkeyChanged,
        Action onOpenDebugWindow,
        Action onRestoreOriginalDesktop,
        Action onResetVirtualLayout,
        Action onOpenLogsDir,
        SleepDetector? sleepDetector = null)
    {
        _settings = settings;
        _engine = engine;
        _driver = driver;
        _windowDriver = windowDriver;
        _indicator = indicator;
        _sleepDetector = sleepDetector;
        _onEnabledChanged = onEnabledChanged;
        _onModeChanged = onModeChanged;
        _onHotkeyChanged = onHotkeyChanged;
        _onOpenDebugWindow = onOpenDebugWindow;
        _onRestoreOriginalDesktop = onRestoreOriginalDesktop;
        _onResetVirtualLayout = onResetVirtualLayout;
        _onOpenLogsDir = onOpenLogsDir;

        Title = Loc.T("LooongWindow — 设置");
        Width = 940;
        Height = 690;
        MinWidth = 800;
        MinHeight = 560;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        FontFamily = new WpfFontFamily("Segoe UI Variable Text, Microsoft YaHei UI, Segoe UI");
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;

        ApplyThemePalette();
        InstallModernControlTemplates();
        BuildRootLayout();
        SelectTab("general");

        SourceInitialized += (_, _) => ApplyWin11MicaBackdrop();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
            {
                SelectTab(_activeTab, preserveScroll: true);
            }
        };
        Deactivated += (_, _) =>
        {
            if (_capturingHotkey)
            {
                _capturingHotkey = false;
                Keyboard.ClearFocus();
            }
        };
        Closing += (_, _) =>
        {
            StopSmoothScroll();
            if (_capturingHotkey)
            {
                _capturingHotkey = false;
                Keyboard.ClearFocus();
            }
            // Release WPF visual tree & resources cleanly on close so idle RAM drops back down!
            Content = null;
            _pageHost.Content = null;
            _navButtons.Clear();
            Resources.Clear();
            Resources.MergedDictionaries.Clear();
        };
    }

    public void ForceClose()
    {
        StopSmoothScroll();
        try { Close(); } catch { }
    }

    public void RefreshThemeAndPage()
    {
        double savedOffset = _mainScroll?.VerticalOffset ?? 0;
        ApplyThemePalette();
        InstallModernControlTemplates();
        ApplyWin11MicaBackdrop();
        BuildRootLayout();
        SelectTab(_activeTab);
        if (_mainScroll != null && savedOffset > 0.5)
        {
            Dispatcher.BeginInvoke(() => _mainScroll?.ScrollToVerticalOffset(savedOffset));
        }
    }

    private void ApplyThemePalette()
    {
        _isDark = !IconFactory.IsAppsLightTheme();

        // Crisp, clean Win11 / Apple sky-blue accent (never inherits muddy grey/taupe wallpaper glass color!)
        var accent = _isDark ? WpfColor.FromRgb(86, 204, 242) : WpfColor.FromRgb(0, 103, 192);
        var accentHover = _isDark ? WpfColor.FromRgb(122, 220, 250) : WpfColor.FromRgb(0, 118, 218);
        _accentBrush = Freeze(new SolidColorBrush(accent));
        _accentHover = Freeze(new SolidColorBrush(accentHover));
        _accentSoft = Freeze(new SolidColorBrush(WpfColor.FromArgb(_isDark ? (byte)42 : (byte)22, accent.R, accent.G, accent.B)));

        if (_isDark)
        {
            _sidebarBg = Freeze(new SolidColorBrush(WpfColor.FromArgb(95, 24, 26, 30)));
            _cardBg = Freeze(new SolidColorBrush(WpfColor.FromArgb(148, 43, 45, 52)));
            _cardBorder = Freeze(new SolidColorBrush(WpfColor.FromArgb(30, 255, 255, 255)));
            _textPrimary = Freeze(new SolidColorBrush(WpfColor.FromRgb(245, 247, 250)));
            _textSecondary = Freeze(new SolidColorBrush(WpfColor.FromRgb(176, 183, 194)));
            _navActiveBg = Freeze(new SolidColorBrush(WpfColor.FromArgb(30, 255, 255, 255)));
            _navHoverBg = Freeze(new SolidColorBrush(WpfColor.FromArgb(16, 255, 255, 255)));
            _controlBg = Freeze(new SolidColorBrush(WpfColor.FromArgb(175, 58, 61, 68)));
            _controlHoverBg = Freeze(new SolidColorBrush(WpfColor.FromArgb(205, 70, 74, 82)));
            _trackBg = Freeze(new SolidColorBrush(WpfColor.FromArgb(65, 255, 255, 255)));
            _scrollThumbBg = Freeze(new SolidColorBrush(WpfColor.FromArgb(90, 220, 228, 240)));
            _dangerBg = Freeze(new SolidColorBrush(WpfColor.FromArgb(46, 232, 72, 72)));
            _dangerFg = Freeze(new SolidColorBrush(WpfColor.FromRgb(255, 148, 148)));
        }
        else
        {
            // Airy porcelain Win11 light palette (crisp, luminous, zero muddy grey!)
            _sidebarBg = Freeze(new SolidColorBrush(WpfColor.FromArgb(115, 242, 245, 250)));
            _cardBg = Freeze(new SolidColorBrush(WpfColor.FromArgb(215, 255, 255, 255)));
            _cardBorder = Freeze(new SolidColorBrush(WpfColor.FromArgb(20, 15, 23, 42)));
            _textPrimary = Freeze(new SolidColorBrush(WpfColor.FromRgb(22, 26, 34)));
            _textSecondary = Freeze(new SolidColorBrush(WpfColor.FromRgb(94, 102, 114)));
            _navActiveBg = Freeze(new SolidColorBrush(WpfColor.FromArgb(190, 255, 255, 255)));
            _navHoverBg = Freeze(new SolidColorBrush(WpfColor.FromArgb(100, 255, 255, 255)));
            _controlBg = Freeze(new SolidColorBrush(WpfColor.FromArgb(230, 245, 247, 251)));
            _controlHoverBg = Freeze(new SolidColorBrush(WpfColor.FromArgb(255, 235, 239, 246)));
            _trackBg = Freeze(new SolidColorBrush(WpfColor.FromArgb(40, 15, 23, 42)));
            _scrollThumbBg = Freeze(new SolidColorBrush(WpfColor.FromArgb(72, 60, 72, 92)));
            _dangerBg = Freeze(new SolidColorBrush(WpfColor.FromArgb(26, 200, 48, 48)));
            _dangerFg = Freeze(new SolidColorBrush(WpfColor.FromRgb(185, 36, 36)));
        }
    }

    private void ApplyWin11MicaBackdrop()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        try
        {
            // Crucial: clear WPF's opaque black client surface so DWM Mica renders crisply (never muddy grey!)
            var src = HwndSource.FromHwnd(hwnd);
            if (src?.CompositionTarget != null)
            {
                src.CompositionTarget.BackgroundColor = Colors.Transparent;
            }

            int dark = _isDark ? 1 : 0;
            Win32.DwmSetWindowAttribute(hwnd, Win32.DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));

            int round = Win32.DWMWCP_ROUND;
            Win32.DwmSetWindowAttribute(hwnd, Win32.DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));

            var margins = new Win32.MARGINS { cxLeftWidth = -1, cxRightWidth = -1, cyTopHeight = -1, cyBottomHeight = -1 };
            Win32.DwmExtendFrameIntoClientArea(hwnd, ref margins);

            int mica = Win32.DWMSBT_MAINWINDOW;
            int hr = Win32.DwmSetWindowAttribute(hwnd, Win32.DWMWA_SYSTEMBACKDROP_TYPE, ref mica, sizeof(int));
            if (hr == 0)
            {
                Background = WpfBrushes.Transparent;
            }
            else
            {
                int acrylic = Win32.DWMSBT_TRANSIENTWINDOW;
                if (Win32.DwmSetWindowAttribute(hwnd, Win32.DWMWA_SYSTEMBACKDROP_TYPE, ref acrylic, sizeof(int)) == 0)
                {
                    Background = WpfBrushes.Transparent;
                }
                else
                {
                    Background = Freeze(new SolidColorBrush(_isDark
                        ? WpfColor.FromRgb(28, 30, 35)
                        : WpfColor.FromRgb(245, 247, 250)));
                }
            }
        }
        catch
        {
            Background = Freeze(new SolidColorBrush(_isDark
                ? WpfColor.FromRgb(28, 30, 35)
                : WpfColor.FromRgb(245, 247, 250)));
        }
    }

    private void InstallModernControlTemplates()
    {
        var res = Resources;
        res.Clear();
        res.MergedDictionaries.Clear();
        res["WwAccent"] = _accentBrush;
        res["WwTrack"] = _trackBg;
        res["WwScrollThumb"] = _scrollThumbBg;
        res["WwCardBorder"] = _cardBorder;
        res["WwControlBg"] = _controlBg;

        const string xaml = @"
<ResourceDictionary xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
                    xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'>
  <Style TargetType='{x:Type ScrollViewer}'>
    <Setter Property='Focusable' Value='False'/>
    <Setter Property='FocusVisualStyle' Value='{x:Null}'/>
  </Style>

  <Style TargetType='{x:Type ScrollBar}'>
    <Setter Property='Width' Value='8'/>
    <Setter Property='MinWidth' Value='8'/>
    <Setter Property='Background' Value='Transparent'/>
    <Setter Property='Template'>
      <Setter.Value>
        <ControlTemplate TargetType='{x:Type ScrollBar}'>
          <Grid Background='Transparent'>
            <Track x:Name='PART_Track' IsDirectionReversed='True'>
              <Track.DecreaseRepeatButton>
                <RepeatButton Command='ScrollBar.PageUpCommand' Opacity='0' Focusable='False'/>
              </Track.DecreaseRepeatButton>
              <Track.IncreaseRepeatButton>
                <RepeatButton Command='ScrollBar.PageDownCommand' Opacity='0' Focusable='False'/>
              </Track.IncreaseRepeatButton>
              <Track.Thumb>
                <Thumb Cursor='Hand'>
                  <Thumb.Template>
                    <ControlTemplate TargetType='{x:Type Thumb}'>
                      <Border x:Name='t' Margin='2,1' CornerRadius='3' Background='{DynamicResource WwScrollThumb}' Opacity='0.75'/>
                      <ControlTemplate.Triggers>
                        <Trigger Property='IsMouseOver' Value='True'>
                          <Setter TargetName='t' Property='Opacity' Value='1'/>
                        </Trigger>
                      </ControlTemplate.Triggers>
                    </ControlTemplate>
                  </Thumb.Template>
                </Thumb>
              </Track.Thumb>
            </Track>
          </Grid>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>

  <Style TargetType='{x:Type Slider}'>
    <Setter Property='Focusable' Value='False'/>
    <Setter Property='Template'>
      <Setter.Value>
        <ControlTemplate TargetType='{x:Type Slider}'>
          <Grid Height='22' Background='Transparent' VerticalAlignment='Center'>
            <Border Height='4' CornerRadius='2' Background='{DynamicResource WwTrack}' VerticalAlignment='Center'/>
            <Track x:Name='PART_Track'>
              <Track.DecreaseRepeatButton>
                <RepeatButton Command='Slider.DecreaseLarge' Focusable='False'>
                  <RepeatButton.Template>
                    <ControlTemplate TargetType='{x:Type RepeatButton}'>
                      <Border Height='4' CornerRadius='2' Background='{DynamicResource WwAccent}' VerticalAlignment='Center'/>
                    </ControlTemplate>
                  </RepeatButton.Template>
                </RepeatButton>
              </Track.DecreaseRepeatButton>
              <Track.IncreaseRepeatButton>
                <RepeatButton Command='Slider.IncreaseLarge' Focusable='False'>
                  <RepeatButton.Template>
                    <ControlTemplate TargetType='{x:Type RepeatButton}'>
                      <Border Height='16' Background='Transparent'/>
                    </ControlTemplate>
                  </RepeatButton.Template>
                </RepeatButton>
              </Track.IncreaseRepeatButton>
              <Track.Thumb>
                <Thumb Cursor='Hand'>
                  <Thumb.Template>
                    <ControlTemplate TargetType='{x:Type Thumb}'>
                      <Border x:Name='knob' Width='16' Height='16' CornerRadius='8'
                              Background='White' BorderBrush='{DynamicResource WwCardBorder}' BorderThickness='1'>
                        <Ellipse Width='8' Height='8' Fill='{DynamicResource WwAccent}'/>
                      </Border>
                      <ControlTemplate.Triggers>
                        <Trigger Property='IsMouseOver' Value='True'>
                          <Setter TargetName='knob' Property='Width' Value='18'/>
                          <Setter TargetName='knob' Property='Height' Value='18'/>
                          <Setter TargetName='knob' Property='CornerRadius' Value='9'/>
                        </Trigger>
                      </ControlTemplate.Triggers>
                    </ControlTemplate>
                  </Thumb.Template>
                </Thumb>
              </Track.Thumb>
            </Track>
          </Grid>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>

  <Style TargetType='{x:Type Button}'>
    <Setter Property='Focusable' Value='False'/>
    <Setter Property='Template'>
      <Setter.Value>
        <ControlTemplate TargetType='{x:Type Button}'>
          <Border x:Name='bd' CornerRadius='6'
                  Background='{TemplateBinding Background}'
                  BorderBrush='{TemplateBinding BorderBrush}'
                  BorderThickness='{TemplateBinding BorderThickness}'
                  Padding='{TemplateBinding Padding}'>
            <ContentPresenter HorizontalAlignment='Center' VerticalAlignment='Center'/>
          </Border>
          <ControlTemplate.Triggers>
            <Trigger Property='IsMouseOver' Value='True'>
              <Setter TargetName='bd' Property='Opacity' Value='0.86'/>
            </Trigger>
            <Trigger Property='IsPressed' Value='True'>
              <Setter TargetName='bd' Property='Opacity' Value='0.68'/>
            </Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>
</ResourceDictionary>";

        if (System.Windows.Markup.XamlReader.Parse(xaml) is ResourceDictionary parsed)
        {
            res.MergedDictionaries.Add(parsed);
        }
    }

    private void BuildRootLayout()
    {
        _navButtons.Clear();

        var root = new Grid();
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(220) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // Soft translucent sidebar rail
        var sidebarHost = new Border
        {
            Background = _sidebarBg,
            BorderBrush = _cardBorder,
            BorderThickness = new Thickness(0, 0, 1, 0)
        };
        var sidebarGrid = new Grid { Margin = new Thickness(14, 20, 12, 16) };
        sidebarGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        sidebarGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var navPanel = new StackPanel();

        // App Header Brand
        var brandRow = new StackPanel
        {
            Orientation = WpfOrientation.Horizontal,
            Margin = new Thickness(8, 2, 8, 22),
            VerticalAlignment = WpfVerticalAlignment.Center
        };
        brandRow.Children.Add(CreateBrandMark(34));
        var brandText = new StackPanel { Margin = new Thickness(11, 0, 0, 0), VerticalAlignment = WpfVerticalAlignment.Center };
        brandText.Children.Add(new TextBlock
        {
            Text = "LooongWindow",
            FontSize = 14.8,
            FontWeight = FontWeights.SemiBold,
            Foreground = _textPrimary
        });
        brandText.Children.Add(new TextBlock
        {
            Text = Loc.T("长长长窗口 · v2.0"),
            FontSize = 11.2,
            Foreground = _textSecondary
        });
        brandRow.Children.Add(brandText);
        navPanel.Children.Add(brandRow);

        foreach (var tab in Tabs)
        {
            string tabId = tab.Id;
            var pill = new Border
            {
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(6, 9, 10, 9),
                Margin = new Thickness(0, 2, 0, 2),
                Cursor = System.Windows.Input.Cursors.Hand,
                Background = WpfBrushes.Transparent
            };

            var row = new StackPanel { Orientation = WpfOrientation.Horizontal };
            var accentBar = new Border
            {
                Width = 3,
                Height = 16,
                CornerRadius = new CornerRadius(1.5),
                Background = _accentBrush,
                Margin = new Thickness(0, 0, 9, 0),
                Opacity = 0,
                VerticalAlignment = WpfVerticalAlignment.Center
            };
            var icon = new WpfPath
            {
                Data = Geometry.Parse(tab.IconData),
                Stroke = _textSecondary,
                StrokeThickness = 1.6,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round,
                Width = 15.5,
                Height = 15.5,
                Stretch = Stretch.Uniform,
                VerticalAlignment = WpfVerticalAlignment.Center
            };
            var lbl = new TextBlock
            {
                Text = Loc.T(tab.Title),
                FontSize = 13.5,
                Foreground = _textPrimary,
                Margin = new Thickness(11, 0, 0, 0),
                VerticalAlignment = WpfVerticalAlignment.Center
            };
            row.Children.Add(accentBar);
            row.Children.Add(icon);
            row.Children.Add(lbl);
            pill.Child = row;

            pill.MouseEnter += (_, _) =>
            {
                if (_activeTab != tabId) pill.Background = _navHoverBg;
            };
            pill.MouseLeave += (_, _) =>
            {
                if (_activeTab != tabId) pill.Background = WpfBrushes.Transparent;
            };
            pill.MouseLeftButtonUp += (_, _) => SelectTab(tabId);

            _navButtons.Add((tabId, pill, accentBar, lbl, icon));
            navPanel.Children.Add(pill);
        }

        // GitHub open-source promo card right below "关于与维护" (per user screenshot red box!)
        var promoCard = CreateGitHubPromoCard();
        promoCard.Margin = new Thickness(0, 16, 0, 0);
        navPanel.Children.Add(promoCard);

        Grid.SetRow(navPanel, 0);
        sidebarGrid.Children.Add(navPanel);
        sidebarHost.Child = sidebarGrid;
        Grid.SetColumn(sidebarHost, 0);
        root.Children.Add(sidebarHost);

        // Right content pane (detach reused field elements before re-parenting on theme change!)
        DetachFromParent(_pageTitleBlock);
        DetachFromParent(_pageSubBlock);
        DetachFromParent(_pageHost);
        if (_mainScroll != null) _mainScroll.Content = null;

        var rightGrid = new Grid { Margin = new Thickness(24, 24, 18, 12) };
        rightGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rightGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var header = new StackPanel { Margin = new Thickness(4, 0, 8, 16) };
        _pageTitleBlock.FontSize = 25;
        _pageTitleBlock.FontWeight = FontWeights.SemiBold;
        _pageTitleBlock.Foreground = _textPrimary;
        _pageSubBlock.FontSize = 12.6;
        _pageSubBlock.Foreground = _textSecondary;
        _pageSubBlock.Margin = new Thickness(0, 4, 0, 0);
        header.Children.Add(_pageTitleBlock);
        header.Children.Add(_pageSubBlock);

        var headerDock = new DockPanel { Margin = new Thickness(4, 0, 8, 16) };
        var langSwitch = BuildLanguageSwitch();
        DockPanel.SetDock(langSwitch, Dock.Right);
        headerDock.Children.Add(langSwitch);
        header.Margin = new Thickness(0);
        headerDock.Children.Add(header);
        Grid.SetRow(headerDock, 0);
        rightGrid.Children.Add(headerDock);

        _mainScroll = new ScrollViewer
        {
            Focusable = false,
            FocusVisualStyle = null,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Padding = new Thickness(0, 0, 12, 16),
            Content = _pageHost,
            PanningMode = PanningMode.VerticalOnly
        };
        _mainScroll.PreviewMouseWheel += OnMainScrollPreviewWheel;
        _mainScroll.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (_scrollAnimating && e.OriginalSource is DependencyObject dep)
            {
                for (var cur = dep; cur != null; cur = VisualTreeHelper.GetParent(cur))
                {
                    if (cur is System.Windows.Controls.Primitives.ScrollBar)
                    {
                        StopSmoothScroll();
                        break;
                    }
                }
            }
        };
        _mainScroll.ScrollChanged += (_, e) =>
        {
            // Keep target synced when user drags scrollbar thumb directly
            if (!_scrollAnimating && Math.Abs(e.VerticalChange) > 0.1)
            {
                _scrollCurrentY = _mainScroll.VerticalOffset;
                _scrollTargetY = _mainScroll.VerticalOffset;
                _scrollVelocityY = 0;
            }
        };

        Grid.SetRow(_mainScroll, 1);
        rightGrid.Children.Add(_mainScroll);

        Grid.SetColumn(rightGrid, 1);
        root.Children.Add(rightGrid);

        Content = root;
        TranslateVisualTree(root);
        Title = Loc.T("LooongWindow — 设置");
    }

    private FrameworkElement BuildLanguageSwitch()
    {
        var pill = new Border
        {
            Background = _controlBg,
            BorderBrush = _cardBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(3),
            VerticalAlignment = WpfVerticalAlignment.Top,
            Margin = new Thickness(12, 2, 0, 0),
            Cursor = System.Windows.Input.Cursors.Hand,
            ToolTip = Loc.IsEnglish ? "界面语言 / Language" : "Language / 界面语言"
        };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        Border MakeSeg(string label, string code)
        {
            bool active = (code == "en") == Loc.IsEnglish;
            var b = new Border
            {
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(11, 4, 11, 4),
                Background = active ? _accentBrush : WpfBrushes.Transparent
            };
            b.Child = new TextBlock
            {
                Text = Loc.T(label),
                FontSize = 12.2,
                FontWeight = active ? FontWeights.SemiBold : FontWeights.Medium,
                Foreground = active ? Freeze(new SolidColorBrush(Colors.White)) : _textSecondary
            };
            b.MouseLeftButtonUp += (_, _) => SwitchLanguage(code);
            return b;
        }

        var segZh = MakeSeg("中文", "zh");
        var segEn = MakeSeg("EN", "en");
        Grid.SetColumn(segZh, 0);
        Grid.SetColumn(segEn, 1);
        grid.Children.Add(segZh);
        grid.Children.Add(segEn);
        pill.Child = grid;
        return pill;
    }

    private void SwitchLanguage(string code)
    {
        string target = code == "en" ? "en" : "zh";
        if ((target == "en") == Loc.IsEnglish) return;
        _settings.UiLanguage = target;
        _settings.Save();
        Loc.SetLanguage(target);
        RefreshThemeAndPage();
        Title = Loc.T("LooongWindow — 设置");
    }

    private void TranslateVisualTree(DependencyObject root)
    {
        if (root == null) return;
        int count;
        try { count = VisualTreeHelper.GetChildrenCount(root); } catch { return; }
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            switch (child)
            {
                case TextBlock tb when !string.IsNullOrEmpty(tb.Text):
                    tb.Text = Loc.T(tb.Text);
                    break;
                case WpfButton btn when btn.Content is string bs:
                    btn.Content = Loc.T(bs);
                    break;
            }
            if (child is FrameworkElement fe && fe.ToolTip is string tipStr)
                fe.ToolTip = Loc.T(tipStr);
            TranslateVisualTree(child);
        }
    }

    #region Smooth Damped Vertical Scroll (Apple/macOS feel)

    private void OnMainScrollPreviewWheel(object sender, MouseWheelEventArgs e)
    {
        if (_mainScroll == null) return;
        if (_mainScroll.ScrollableHeight <= 0.5) return;

        e.Handled = true;
        if (!_scrollAnimating)
        {
            _scrollCurrentY = _mainScroll.VerticalOffset;
            _scrollTargetY = _scrollCurrentY;
            _scrollVelocityY = 0;
            _lastScrollSec = _scrollWatch.Elapsed.TotalSeconds;
            CompositionTarget.Rendering += OnSmoothScrollFrame;
            _scrollAnimating = true;
        }

        double step = -e.Delta * 0.72;
        _scrollTargetY = Math.Clamp(_scrollTargetY + step, 0.0, _mainScroll.ScrollableHeight);
    }

    private void OnSmoothScrollFrame(object? sender, EventArgs e)
    {
        if (_mainScroll == null) { StopSmoothScroll(); return; }

        double now = _scrollWatch.Elapsed.TotalSeconds;
        double dt = Math.Clamp(now - _lastScrollSec, 0.001, 0.04);
        _lastScrollSec = now;

        // Critically-damped silky spring (ω = 17, ζ = 0.96 -> instant responsiveness, velvety stop)
        const double omega = 17.0;
        const double zeta = 0.96;
        int sub = Math.Clamp((int)Math.Ceiling(dt / 0.004), 2, 12);
        double subDt = dt / sub;
        for (int i = 0; i < sub; i++)
        {
            double disp = _scrollCurrentY - _scrollTargetY;
            double acc = -omega * omega * disp - 2.0 * zeta * omega * _scrollVelocityY;
            _scrollVelocityY += acc * subDt;
            _scrollCurrentY += _scrollVelocityY * subDt;
        }

        double maxY = _mainScroll.ScrollableHeight;
        _scrollCurrentY = Math.Clamp(_scrollCurrentY, 0.0, maxY);
        _mainScroll.ScrollToVerticalOffset(_scrollCurrentY);

        if (Math.Abs(_scrollTargetY - _scrollCurrentY) < 0.35 && Math.Abs(_scrollVelocityY) < 6.0)
        {
            _scrollCurrentY = Math.Clamp(_scrollTargetY, 0.0, maxY);
            _mainScroll.ScrollToVerticalOffset(_scrollCurrentY);
            StopSmoothScroll();
        }
    }

    private void StopSmoothScroll()
    {
        if (!_scrollAnimating) return;
        CompositionTarget.Rendering -= OnSmoothScrollFrame;
        _scrollAnimating = false;
        _scrollVelocityY = 0;
    }

    #endregion

    private void SelectTab(string tabId, bool preserveScroll = false)
    {
        double savedOffset = preserveScroll && _mainScroll != null ? _mainScroll.VerticalOffset : 0;
        _activeTab = tabId;
        _capturingHotkey = false;
        StopSmoothScroll();

        foreach (var (id, pill, accentBar, lbl, icon) in _navButtons)
        {
            bool active = id == tabId;
            pill.Background = active ? _navActiveBg : WpfBrushes.Transparent;
            accentBar.Opacity = active ? 1 : 0;
            lbl.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
            icon.Stroke = active ? _accentBrush : _textSecondary;
        }

        (string rawTitle, string rawSub, object pageContent) = tabId switch
        {
            "general" => ("常规与模式", "控制总开关、工作模式、开机自启与快捷键", BuildGeneralPage()),
            "space" => ("空间与手感", "调节虚拟超宽空间倍率、边界与丰富阻尼预设", BuildSpacePage()),
            "shortcuts" => ("快捷键与手势", "自定义或清空禁用热键，并查看全部桌面快捷键说明", BuildShortcutsPage()),
            "indicator" => ("底部水平仪光条", "精选光学主题与毛玻璃颜色、长短、光晕全方位自定义", BuildIndicatorPage()),
            "edge" => ("屏幕边缘毛玻璃与光效", "上滚图标向右移动时左边缘发光；下滚图标向左移动时右边缘发光", BuildEdgeGlowPage()),
            "safety" => ("窗口与安全恢复", "管理自动休眠规则及一键恢复安全状态", BuildSafetyPage()),
            _ => ("关于与维护", "软件信息与显示环境", BuildAboutPage())
        };
        _pageTitleBlock.Text = Loc.T(rawTitle);
        _pageSubBlock.Text = Loc.T(rawSub);
        _pageHost.Content = pageContent;
        Title = Loc.T("LooongWindow — 设置");

        if (_mainScroll != null)
        {
            _mainScroll.ScrollToVerticalOffset(savedOffset);
            _scrollCurrentY = savedOffset;
            _scrollTargetY = savedOffset;
        }
    }

    #region Pages

    private UIElement BuildGeneralPage()
    {
        var panel = new StackPanel();

        panel.Children.Add(CreateToggleCard(
            "启用超宽桌面横滚",
            "关闭后立即暂停拦截并还原原生桌面显示",
            _settings.Enabled,
            val =>
            {
                _settings.Enabled = val;
                _settings.Save();
                _onEnabledChanged(val);
            }));

        var modeGroup = CreateCardContainer();
        var modeStack = new StackPanel();
        modeStack.Children.Add(new TextBlock
        {
            Text = Loc.T("工作模式"),
            FontSize = 14,
            FontWeight = FontWeights.Medium,
            Foreground = _textPrimary,
            Margin = new Thickness(0, 0, 0, 10)
        });

        var modeGrid = new Grid();
        modeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        modeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        modeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        Border cardA = null!, cardB = null!;
        void RefreshModeSelection()
        {
            bool isB = _settings.WorkMode == WorkMode.ModeB_Ultrawide;
            cardA.BorderBrush = !isB ? _accentBrush : _cardBorder;
            cardA.BorderThickness = new Thickness(!isB ? 1.8 : 1);
            cardA.Background = !isB ? _accentSoft : _controlBg;

            cardB.BorderBrush = isB ? _accentBrush : _cardBorder;
            cardB.BorderThickness = new Thickness(isB ? 1.8 : 1);
            cardB.Background = isB ? _accentSoft : _controlBg;
        }

        cardA = CreateModeOptionCard(
            "模式 A · 纯桌面图标横滚",
            "仅横向平滑滚动桌面图标，所有已打开的应用窗口原地不动。",
            () =>
            {
                _settings.WorkMode = WorkMode.ModeA_IconsOnly;
                _settings.Save();
                _onModeChanged(WorkMode.ModeA_IconsOnly);
                RefreshModeSelection();
            });
        cardB = CreateModeOptionCard(
            "模式 B · 虚拟带鱼屏",
            "桌面图标与已打开的窗口共同锚定在同一长桌上，同步丝滑横移。",
            () =>
            {
                _settings.WorkMode = WorkMode.ModeB_Ultrawide;
                _settings.Save();
                _onModeChanged(WorkMode.ModeB_Ultrawide);
                RefreshModeSelection();
            });

        Grid.SetColumn(cardA, 0);
        Grid.SetColumn(cardB, 2);
        modeGrid.Children.Add(cardA);
        modeGrid.Children.Add(cardB);
        modeStack.Children.Add(modeGrid);
        RefreshModeSelection();
        modeGroup.Child = modeStack;
        panel.Children.Add(modeGroup);

        panel.Children.Add(CreateToggleCard(
            "开机自动启动",
            "登录 Windows 11 后自动在系统托盘静默运行",
            AutoStartHelper.IsEnabled(),
            val => AutoStartHelper.SetEnabled(val)));

        panel.Children.Add(CreateRowCard(
            "模式切换快捷键",
            "点击右侧输入框后按下组合键（默认未绑定），随时一键切换模式 A / B",
            BuildHotkeyRecorder(
                () => _settings.ModeSwitchHotkey,
                val =>
                {
                    _settings.ModeSwitchHotkey = val;
                    _settings.Save();
                    _onHotkeyChanged();
                })));

        return panel;
    }

    private UIElement BuildShortcutsPage()
    {
        var panel = new StackPanel();

        panel.Children.Add(CreateRowCard(
            "跨屏极速搜索快捷键（全局）",
            "任意界面按下即在鼠标当前位置弹出毛玻璃搜索框（默认 Ctrl+Space；点“清除”置空即禁用）",
            BuildHotkeyRecorder(
                () => _settings.QuickSearchHotkey,
                val =>
                {
                    _settings.QuickSearchHotkey = val;
                    _settings.Save();
                    _onHotkeyChanged();
                })));

        panel.Children.Add(CreateToggleCard(
            "桌面单按 / 键呼出跨屏搜索",
            "在桌面直接按 / 键在鼠标位置弹出搜索浮层；关闭后仅响应上方组合键",
            _settings.EnableSlashQuickSearch,
            val =>
            {
                _settings.EnableSlashQuickSearch = val;
                _settings.Save();
            }));

        var jumpCombo = new WpfComboBox
        {
            Width = Loc.IsEnglish ? 195 : 168,
            Height = 32,
            FontSize = 12.5
        };
        var jumpOptions = new (string Label, ScrollModifierKey Val)[]
        {
            ("Alt + 1~9（默认）", ScrollModifierKey.Alt),
            ("Ctrl + 1~9", ScrollModifierKey.Ctrl),
            ("Shift + 1~9", ScrollModifierKey.Shift),
            ("不使用（禁用）", ScrollModifierKey.None)
        };
        foreach (var opt in jumpOptions) jumpCombo.Items.Add(Loc.T(opt.Label));
        jumpCombo.SelectedIndex = Array.FindIndex(jumpOptions, o => o.Val == _settings.ScreenJumpModifierKey);
        if (jumpCombo.SelectedIndex < 0) jumpCombo.SelectedIndex = 0;
        jumpCombo.SelectionChanged += (_, _) =>
        {
            int idx = jumpCombo.SelectedIndex;
            if (idx >= 0 && idx < jumpOptions.Length)
            {
                _settings.ScreenJumpModifierKey = jumpOptions[idx].Val;
                _settings.Save();
                _onHotkeyChanged();
            }
        };
        panel.Children.Add(CreateRowCard(
            "分屏一键直达热键 (1~9 屏，全局)",
            "按下修饰键 + 数字 1~9 丝滑飞跃到对应屏幕；选“不使用”即禁用",
            jumpCombo));

        panel.Children.Add(CreateRowCard(
            "向左切换一整屏快捷键",
            "每次向左切换一整块屏幕（默认 Left；单键在桌面生效，设组合键如 Alt+Left 可全局生效；点“清除”禁用）",
            BuildHotkeyRecorder(
                () => _settings.ScreenStepLeftHotkey,
                val =>
                {
                    _settings.ScreenStepLeftHotkey = val;
                    _settings.Save();
                    _onHotkeyChanged();
                },
                allowSingleKey: true)));

        panel.Children.Add(CreateRowCard(
            "向右切换一整屏快捷键",
            "每次向右切换一整块屏幕（默认 Right；单键在桌面生效，设组合键如 Alt+Right 可全局生效；点“清除”禁用）",
            BuildHotkeyRecorder(
                () => _settings.ScreenStepRightHotkey,
                val =>
                {
                    _settings.ScreenStepRightHotkey = val;
                    _settings.Save();
                    _onHotkeyChanged();
                },
                allowSingleKey: true)));

        panel.Children.Add(CreateRowCard(
            "模式切换快捷键（全局）",
            "任意界面一键切换模式 A / B（默认未绑定；点“清除”置空即禁用）",
            BuildHotkeyRecorder(
                () => _settings.ModeSwitchHotkey,
                val =>
                {
                    _settings.ModeSwitchHotkey = val;
                    _settings.Save();
                    _onHotkeyChanged();
                })));

        var guideCard = CreateCardContainer();
        var guideStack = new StackPanel();
        guideStack.Children.Add(new TextBlock
        {
            Text = Loc.T("LooongWindow 专属快捷键与手势速查"),
            FontSize = 14,
            FontWeight = FontWeights.Medium,
            Foreground = _textPrimary,
            Margin = new Thickness(0, 0, 0, 8)
        });
        guideStack.Children.Add(CreateInfoLine("桌面滚轮 / 触控板横滑", "在桌面空白处滚动滚轮或双指横向滑动，丝滑横移超宽虚拟空间"));
        guideStack.Children.Add(CreateInfoLine("修饰键 + 滚轮", "在任意窗口上按住全局辅助触发修饰键（默认 Alt）+ 滚轮横移"));
        guideStack.Children.Add(CreateInfoLine("左右切屏快捷键", "按上方自定义的单键或组合键（默认 Left / Right），每次精确切换一整屏"));
        guideStack.Children.Add(CreateInfoLine("跨屏搜索点击 / 回车", "直接在当前屏幕原地打开文件，不跳回主屏（Shift + 回车定位）"));
        guideStack.Children.Add(CreateInfoLine("底部水平仪双击", "双击轨道平滑跳转至对应屏；双击中央光点回到原点"));
        guideCard.Child = guideStack;
        panel.Children.Add(guideCard);

        return panel;
    }

    private UIElement BuildHotkeyRecorder(Func<string> getSpec, Action<string> setSpec, bool allowWin = true, bool allowSingleKey = false)
    {
        var row = new StackPanel { Orientation = WpfOrientation.Horizontal, VerticalAlignment = WpfVerticalAlignment.Center };

        var box = new WpfTextBox
        {
            Width = Loc.IsEnglish ? 205 : 154,
            Height = 31,
            IsReadOnly = true,
            TextAlignment = TextAlignment.Center,
            VerticalContentAlignment = WpfVerticalAlignment.Center,
            FontSize = 12.5,
            Background = _controlBg,
            Foreground = _textPrimary,
            BorderBrush = _cardBorder,
            BorderThickness = new Thickness(1),
            Text = string.IsNullOrEmpty(getSpec()) ? Loc.T("未绑定（点击录入）") : getSpec(),
            Cursor = System.Windows.Input.Cursors.Hand
        };

        InputMethod.SetIsInputMethodEnabled(box, false);
        box.GotFocus += (_, _) =>
        {
            _capturingHotkey = true;
            box.Text = Loc.T(allowSingleKey ? "请按下按键或组合键..." : "请按下组合键...");
            box.BorderBrush = _accentBrush;
        };
        box.LostFocus += (_, _) =>
        {
            _capturingHotkey = false;
            box.Text = string.IsNullOrEmpty(getSpec()) ? Loc.T("未绑定（点击录入）") : getSpec();
            box.BorderBrush = _cardBorder;
        };
        box.PreviewKeyDown += (_, e) =>
        {
            if (!_capturingHotkey) return;
            e.Handled = true;
            var key = e.Key switch
            {
                Key.System => e.SystemKey,
                Key.ImeProcessed => e.ImeProcessedKey,
                _ => e.Key
            };
            if (key is Key.Escape)
            {
                Keyboard.ClearFocus();
                return;
            }
            bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
            bool alt = (Keyboard.Modifiers & ModifierKeys.Alt) != 0;
            bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
            bool win = allowWin && (Keyboard.Modifiers & ModifierKeys.Windows) != 0;
            var wfKey = (Keys)KeyInterop.VirtualKeyFromKey(key);
            string formatted = HotkeyHelper.Format(ctrl, alt, shift, win, wfKey, allowSingleKey);
            if (!string.IsNullOrEmpty(formatted))
            {
                setSpec(formatted);
                box.Text = formatted;
                Keyboard.ClearFocus();
            }
        };

        var clearBtn = CreateSmallButton("清除", () =>
        {
            setSpec(string.Empty);
            box.Text = Loc.T("未绑定（点击录入）");
        });
        clearBtn.Margin = new Thickness(8, 0, 0, 0);

        row.Children.Add(box);
        row.Children.Add(clearBtn);
        return row;
    }

    private UIElement BuildSpacePage()
    {
        var panel = new StackPanel();

        panel.Children.Add(CreateSliderCard(
            "虚拟空间总宽度（标准屏倍率）",
            "以当前物理屏幕宽度 W 为单位拼接扩展（默认 4W）",
            2, 10, 1, _settings.ScreenMultiplier,
            v => $"{(int)Math.Round(v)} 块屏 ({(int)Math.Round(v) * _engine.ScreenWidth}px)",
            v =>
            {
                _settings.ScreenMultiplier = (int)Math.Round(v);
                _settings.Save();
                _engine.ApplySettings(_settings);
                _onHotkeyChanged();
                _driver.RefreshCurrentFrame();
                if (_windowDriver.IsModeBActive) _windowDriver.ApplyViewport(_engine.CurrentViewportX, forceAll: true);
                _indicator?.TriggerPreview(1800);
            }));

        var boundaryCombo = CreateCombo(
            ["首尾循环环绕 (360°)", "有限边界 (尽头停止)"],
            (int)_settings.BoundaryMode,
            idx =>
            {
                _settings.BoundaryMode = (BoundaryMode)idx;
                _settings.Save();
                _engine.ApplySettings(_settings);
                _driver.RefreshCurrentFrame();
                if (_windowDriver.IsModeBActive) _windowDriver.ApplyViewport(_engine.CurrentViewportX, forceAll: true);
            });
        panel.Children.Add(CreateRowCard("空间边界模式", "首尾循环可像 VR 环绕空间一样无缝衔接", boundaryCombo));

        panel.Children.Add(CreateToggleCard(
            "反转滚轮方向",
            "切换横向滚动与滚轮上下方向的映射关系",
            _settings.InvertScroll,
            v =>
            {
                _settings.InvertScroll = v;
                _settings.Save();
                _engine.ApplySettings(_settings);
            }));

        panel.Children.Add(CreateSliderCard(
            "单格滚动步长（灵敏度）",
            "鼠标滚轮每滚动一格推进的虚拟像素距离",
            80, 800, 10, _settings.StepPixelsPerNotch,
            v => $"{v:F0} px",
            v =>
            {
                _settings.StepPixelsPerNotch = Math.Round(v);
                _settings.Save();
                _engine.ApplySettings(_settings);
            }));

        // Rich Spring & Damping Presets Card (8 curated feels + zero re-entrancy!)
        var springCard = CreateCardContainer();
        var sStack = new StackPanel();
        sStack.Children.Add(new TextBlock
        {
            Text = Loc.T("滑动顺滑度与弹簧阻尼（8 组手感预设）"),
            FontSize = 14,
            FontWeight = FontWeights.Medium,
            Foreground = _textPrimary
        });
        sStack.Children.Add(new TextBlock
        {
            Text = Loc.T("ζ < 1.0 带来弹性微回荡；ζ = 1.0 临界零回弹极速刹停；ζ > 1.0 沉稳丝绒无晃动"),
            FontSize = 11.6,
            Foreground = _textSecondary,
            Margin = new Thickness(0, 2, 0, 10)
        });

        var presetWrap = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
        (string Name, string Tip, double Omega, double Zeta)[] springPresets =
        [
            ("灵巧Q弹(默认)", "轻盈微弹 · 跟手顺滑", 16.5, 0.78),
            ("苹果丝滑",       "临界零回弹 · macOS 质感", 15.0, 1.00),
            ("Q弹果冻",       "明显回荡 · 俏皮解压", 16.0, 0.62),
            ("极速跟手",       "超快响应 · 高刷电竞屏", 24.0, 0.96),
            ("丝绒滑行",       "温柔长尾 · 电影感平移", 10.5, 1.08),
            ("沉稳阻尼",       "厚重克制 · 零晃动停靠", 12.0, 1.18),
            ("磁吸回弹",       "快去快回 · 清脆弹跳", 20.0, 0.68),
            ("轻柔漂浮",       "失重飘逸 · VR 漫游感", 8.5,  0.92)
        ];

        Slider omegaSlider = null!, zetaSlider = null!;
        TextBlock omegaVal = null!, zetaVal = null!;

        void ApplySpringPreset(double w, double z)
        {
            _suppressSpringCallback = true;
            try
            {
                _settings.SmoothnessStiffness = w;
                _settings.DampingRatio = z;
                _settings.Save();
                _engine.ApplySettings(_settings);
                omegaSlider.Value = w;
                zetaSlider.Value = z;
                omegaVal.Text = $"{w:F1}";
                zetaVal.Text = $"{z:F2}";
            }
            finally
            {
                _suppressSpringCallback = false;
            }
        }

        foreach (var (name, tip, w, z) in springPresets)
        {
            double cw = w, cz = z;
            var chip = CreatePresetChip($"{name}", () => ApplySpringPreset(cw, cz));
            chip.ToolTip = Loc.T($"{tip}  (ω={w:F1}, ζ={z:F2})");
            chip.Margin = new Thickness(0, 0, 7, 7);
            presetWrap.Children.Add(chip);
        }
        sStack.Children.Add(presetWrap);

        (omegaSlider, omegaVal) = AddInlineSlider(sStack, "弹力 ω（响应速度）", 6, 36, 0.5, _settings.SmoothnessStiffness, v => $"{v:F1}", v =>
        {
            if (_suppressSpringCallback) return;
            _settings.SmoothnessStiffness = v;
            _settings.Save();
            _engine.ApplySettings(_settings);
        });
        (zetaSlider, zetaVal) = AddInlineSlider(sStack, "阻尼 ζ（抑制回弹）", 0.45, 1.25, 0.01, _settings.DampingRatio, v => $"{v:F2}", v =>
        {
            if (_suppressSpringCallback) return;
            _settings.DampingRatio = v;
            _settings.Save();
            _engine.ApplySettings(_settings);
        });
        springCard.Child = sStack;
        panel.Children.Add(springCard);

        var modCombo = CreateCombo(
            ["关闭", "Alt（默认）", "Ctrl", "Shift"],
            (int)_settings.GlobalModifierKey,
            idx =>
            {
                _settings.GlobalModifierKey = (ScrollModifierKey)idx;
                _settings.Save();
            });
        panel.Children.Add(CreateRowCard("全局辅助触发修饰键", "按住该键在屏幕任意位置滚动滚轮均可触发横移", modCombo));

        var hzCombo = CreateCombo(
            [$"自动（跟随屏幕刷新率，本机最高 {_engine.RefreshRateHz}Hz）", "320Hz（满高刷）", "240Hz", "165Hz", "120Hz", "90Hz", "60Hz"],
            _settings.WindowSyncHzLimit switch { 320 => 1, 240 => 2, 165 => 3, 120 => 4, 90 => 5, 60 => 6, _ => 0 },
            idx =>
            {
                _settings.WindowSyncHzLimit = idx switch { 1 => 320, 2 => 240, 3 => 165, 4 => 120, 5 => 90, 6 => 60, _ => 0 };
                _settings.Save();
            });
        panel.Children.Add(CreateRowCard("模式 B 窗口同步频率", "自动：窗口跟随屏幕刷新率（如 320Hz）；也可手动锁定 320 / 240Hz 等档位（只影响窗口提交频率，桌面图标始终保持屏幕全刷新）", hzCombo));

        return panel;
    }

    // ── Developer-recommended light preset: the exact look the project author uses, and the shipped defaults ──
    private void ApplyDeveloperIndicatorLight()
    {
        _settings.IndicatorColorHex = "#FB7185";
        _settings.IndicatorCenterColorHex = "#FFF1F2";
        _settings.IndicatorBeamWidthPercent = 3.0;
        _settings.IndicatorGlowHeightDp = 140;
        _settings.IndicatorBottomLiftDp = 0;
        _settings.IndicatorSideMarginPercent = 0.0;
        _settings.IndicatorIntensity = 1.85;
        _settings.IndicatorSoftness = 0.72;
        _settings.IndicatorGrainAmount = 0.12;
        _settings.IndicatorShowHairline = true;
        _settings.IndicatorShowCenterNotch = true;
        _settings.IndicatorEnableHoverReveal = true;
    }

    private void ApplyDeveloperEdgeLight()
    {
        _settings.EnableEdgeEffect = true;
        _settings.EdgeGlowColorHex = "#66CCFF";
        _settings.EdgeGlowWidthDp = 105;
        _settings.EdgeGlowStrength = 0.8;
        _settings.EdgeGlowBlurStrength = 1.7;
        _settings.EdgeGlowBeamWidthPercent = 1.5;
        _settings.EdgeGlowSpotFollowsLoop = false;
        _settings.EdgeGlowUniformVertical = true;
        _settings.EdgeGlowFadeInMs = 150;
        _settings.EdgeGlowHoldMs = 120;
        _settings.EdgeGlowFadeOutMs = 350;
    }

    private void ApplyDeveloperLightPreset(string returnTab)
    {
        // Only overwrite the page the user actually clicked on (never silently clobber the other light page).
        if (returnTab == "edge")
        {
            ApplyDeveloperEdgeLight();
            _settings.Save();
            WideWindow.Indicator.EdgeGlowWindow.Instance?.RefreshGeometry();
            SelectTab("edge", preserveScroll: true);
            WideWindow.Indicator.EdgeGlowWindow.Instance?.TriggerPreview(true, 3200);
        }
        else
        {
            ApplyDeveloperIndicatorLight();
            _settings.Save();
            _indicator?.UpdateGeometry();
            SelectTab("indicator", preserveScroll: true);
            _indicator?.TriggerPreview(3200);
        }
    }

    private UIElement BuildEdgeGlowPage()
    {
        var panel = new StackPanel();

        void PreviewEdge(bool left, int ms = 2400) => WideWindow.Indicator.EdgeGlowWindow.Instance?.TriggerPreview(left, ms);

        var topCard = CreateRowCard(
            "启用左右边缘毛玻璃与发光",
            "与底部光条同款光效（竖向复用）：滚轮向上亮左边、向下亮右边，慢起慢落不闪烁；停手后自动淡出",
            new StackPanel
            {
                Orientation = WpfOrientation.Horizontal,
                Children =
                {
                    CreateAccentButton("预览左边", () => PreviewEdge(true)),
                    CreateSmallButtonWithMargin("预览右边", () => PreviewEdge(false), new Thickness(8, 0, 12, 0)),
                    CreateSmallButtonWithMargin("恢复默认", () =>
                    {
                        ApplyDeveloperEdgeLight();
                        _settings.Save();
                        WideWindow.Indicator.EdgeGlowWindow.Instance?.RefreshGeometry();
                        SelectTab("edge", preserveScroll: true);
                        PreviewEdge(true, 1800);
                    }, new Thickness(0, 0, 12, 0)),
                    CreateSwitch(_settings.EnableEdgeEffect, val =>
                    {
                        _settings.EnableEdgeEffect = val;
                        _settings.Save();
                        if (val) PreviewEdge(true, 2000);
                        else WideWindow.Indicator.EdgeGlowWindow.Instance?.HideImmediately();
                    })
                }
            });
        panel.Children.Add(topCard);

        // Light-style presets
        var edgePresetCard = CreateCardContainer();
        var epStack = new StackPanel();
        epStack.Children.Add(new TextBlock
        {
            Text = Loc.T("边缘光效预设"),
            FontSize = 14,
            FontWeight = FontWeights.Medium,
            Foreground = _textPrimary,
            Margin = new Thickness(0, 0, 0, 8)
        });
        var epWrap = new WrapPanel();
        epWrap.Children.Add(CreatePresetChip("★ 开发者推荐（青蓝均匀竖光）", () => ApplyDeveloperLightPreset("edge")));
        epWrap.Children.Add(CreatePresetChip("追光光斑（跟随循环·慢起慢落）", () =>
        {
            _settings.EdgeGlowColorHex = string.Empty;
            _settings.EdgeGlowWidthDp = 160;
            _settings.EdgeGlowStrength = 1.0;
            _settings.EdgeGlowBlurStrength = 1.0;
            _settings.EdgeGlowBeamWidthPercent = 6.0;
            _settings.EdgeGlowSpotFollowsLoop = true;
            _settings.EdgeGlowUniformVertical = false;
            _settings.EdgeGlowFadeInMs = 450;
            _settings.EdgeGlowHoldMs = 500;
            _settings.EdgeGlowFadeOutMs = 900;
            _settings.Save();
            WideWindow.Indicator.EdgeGlowWindow.Instance?.RefreshGeometry();
            SelectTab("edge", preserveScroll: true);
            PreviewEdge(true, 3200);
        }));
        foreach (UIElement el in epWrap.Children)
        {
            if (el is FrameworkElement fe) fe.Margin = new Thickness(0, 0, 8, 6);
        }
        epStack.Children.Add(epWrap);
        edgePresetCard.Child = epStack;
        panel.Children.Add(edgePresetCard);

        // Color card
        var colorCard = CreateCardContainer();
        var cStack = new StackPanel();
        cStack.Children.Add(new TextBlock
        {
            Text = Loc.T("边缘光效配色"),
            FontSize = 14,
            FontWeight = FontWeights.Medium,
            Foreground = _textPrimary,
            Margin = new Thickness(0, 0, 0, 8)
        });
        var swWrap = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        cStack.Children.Add(swWrap);
        var (edgeHexBox, edgeHexPreview) = AddColorPickerRow(
            cStack,
            "自定义主光色 (HEX，留空则跟随底部光条)",
            _settings.EdgeGlowColorHex,
            hex =>
            {
                _settings.EdgeGlowColorHex = string.IsNullOrWhiteSpace(hex) ? string.Empty : hex;
                _settings.Save();
                PreviewEdge(true, 2200);
            },
            allowEmpty: true,
            fallbackHexProvider: () => _settings.IndicatorColorHex);

        (string Name, string Hex)[] colors =
        [
            ("跟随底部光条", ""),
            ("冰川青蓝", "#66CCFF"),
            ("极光紫蓝", "#A78BFA"),
            ("落日琥珀", "#F59E0B"),
            ("赛博翡翠", "#34D399"),
            ("樱落浅粉", "#F472B6"),
            ("深海蔚蓝", "#3B82F6"),
            ("珊瑚绯红", "#FB7185")
        ];
        foreach (var (name, hex) in colors)
        {
            string h = hex;
            var content = new StackPanel { Orientation = WpfOrientation.Horizontal };
            content.Children.Add(new Ellipse
            {
                Width = 12, Height = 12,
                Fill = string.IsNullOrEmpty(h) ? HexToBrush(_settings.IndicatorColorHex) : HexToBrush(h),
                Margin = new Thickness(0, 0, 6, 0)
            });
            content.Children.Add(new TextBlock { Text = Loc.T(name), FontSize = 12.2, Foreground = _textPrimary, VerticalAlignment = WpfVerticalAlignment.Center });
            var btn = new WpfButton
            {
                Padding = new Thickness(10, 5.5, 11, 5.5),
                Margin = new Thickness(0, 0, 8, 8),
                Background = _controlBg,
                BorderBrush = _cardBorder,
                BorderThickness = new Thickness(1),
                Cursor = System.Windows.Input.Cursors.Hand,
                Content = content
            };
            btn.Click += (_, _) =>
            {
                _settings.EdgeGlowColorHex = h;
                _settings.Save();
                edgeHexBox.Text = h;
                edgeHexPreview.Background = HexToBrush(string.IsNullOrEmpty(h) ? _settings.IndicatorColorHex : h);
                PreviewEdge(true, 2200);
            };
            swWrap.Children.Add(btn);
        }
        colorCard.Child = cStack;
        panel.Children.Add(colorCard);

        // Geometry & optics card
        var optCard = CreateCardContainer();
        var oStack = new StackPanel();
        oStack.Children.Add(new TextBlock
        {
            Text = Loc.T("光效形态（调整后自动实时生效）"),
            FontSize = 14,
            FontWeight = FontWeights.Medium,
            Foreground = _textPrimary,
            Margin = new Thickness(0, 0, 0, 8)
        });
        AddInlineSlider(oStack, "边缘条带宽度", 80, 320, 5, _settings.EdgeGlowWidthDp, v => $"{v:F0} dp", v =>
        {
            _settings.EdgeGlowWidthDp = (int)Math.Round(v);
            _settings.Save();
            WideWindow.Indicator.EdgeGlowWindow.Instance?.RefreshGeometry();
        });
        AddInlineSlider(oStack, "发光亮度强度", 0.2, 2.0, 0.05, _settings.EdgeGlowStrength, v => $"{v:F2}", v =>
        {
            _settings.EdgeGlowStrength = v;
            _settings.Save();
        });
        AddInlineSlider(oStack, "光束柔度（越大越柔）", 0.45, 2.0, 0.05, _settings.EdgeGlowBlurStrength, v => $"{v:F2}", v =>
        {
            _settings.EdgeGlowBlurStrength = v;
            _settings.Save();
        });
        AddInlineSlider(oStack, "光束宽度（占边缘长度 %）", 1.5, 20.0, 0.5, _settings.EdgeGlowBeamWidthPercent, v => $"{v:F1}%", v =>
        {
            _settings.EdgeGlowBeamWidthPercent = v;
            _settings.Save();
        });
        oStack.Children.Add(CreateSmallButtonWithMargin("点这里实时预览当前形态（左侧）", () => PreviewEdge(true, 3000), new Thickness(0, 6, 0, 0)));
        optCard.Child = oStack;
        panel.Children.Add(optCard);

        // Shape switches: fixed spotlight / even vertical column
        panel.Children.Add(CreateRowCard(
            "光斑随循环位置上下移动",
            "开启：光斑像底部光珠一样跟着循环位置滑动；关闭：光斑固定在屏幕正中，不上下移动",
            CreateSwitch(_settings.EdgeGlowSpotFollowsLoop, val =>
            {
                _settings.EdgeGlowSpotFollowsLoop = val;
                _settings.Save();
                PreviewEdge(true, 1800);
            })));
        panel.Children.Add(CreateRowCard(
            "整条边缘均匀发光（无光斑）",
            "不显示单个光斑：整条竖向边缘一起亮，光往屏幕内柔和散开（“竖着均匀”的竖光条）",
            CreateSwitch(_settings.EdgeGlowUniformVertical, val =>
            {
                _settings.EdgeGlowUniformVertical = val;
                _settings.Save();
                PreviewEdge(true, 1800);
            })));

        // Rhythm card: slow attack / hold / slow release so per-notch scrolling never flashes
        var rhythmCard = CreateCardContainer();
        var rStack = new StackPanel();
        rStack.Children.Add(new TextBlock
        {
            Text = Loc.T("亮起 / 消失节奏（滚一格不再一闪一闪）"),
            FontSize = 14,
            FontWeight = FontWeights.Medium,
            Foreground = _textPrimary,
            Margin = new Thickness(0, 0, 0, 8)
        });
        void ApplyRhythm(int fadeInMs, int holdMs, int fadeOutMs)
        {
            _settings.EdgeGlowFadeInMs = fadeInMs;
            _settings.EdgeGlowHoldMs = holdMs;
            _settings.EdgeGlowFadeOutMs = fadeOutMs;
            _settings.Save();
            SelectTab("edge", preserveScroll: true);
            PreviewEdge(true, 3200);
        }
        var rhythmWrap = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        rhythmWrap.Children.Add(CreatePresetChip("舒缓（慢起慢落）", () => ApplyRhythm(650, 650, 1400)));
        rhythmWrap.Children.Add(CreatePresetChip("长亮余韵", () => ApplyRhythm(350, 1500, 1700)));
        rhythmWrap.Children.Add(CreatePresetChip("标准", () => ApplyRhythm(450, 500, 900)));
        rhythmWrap.Children.Add(CreatePresetChip("跟手（快起快落）", () => ApplyRhythm(150, 120, 350)));
        foreach (UIElement el in rhythmWrap.Children)
        {
            if (el is FrameworkElement fe) fe.Margin = new Thickness(0, 0, 8, 6);
        }
        rStack.Children.Add(rhythmWrap);
        AddInlineSlider(rStack, "亮起时间（淡入）", 0.10, 2.00, 0.05, _settings.EdgeGlowFadeInMs / 1000.0, v => $"{v:F2} s", v =>
        {
            _settings.EdgeGlowFadeInMs = (int)Math.Round(v * 1000);
            _settings.Save();
        });
        AddInlineSlider(rStack, "滚停后保持亮着", 0.0, 2.5, 0.1, _settings.EdgeGlowHoldMs / 1000.0, v => $"{v:F2} s", v =>
        {
            _settings.EdgeGlowHoldMs = (int)Math.Round(v * 1000);
            _settings.Save();
        });
        AddInlineSlider(rStack, "消失时间（淡出）", 0.20, 3.00, 0.05, _settings.EdgeGlowFadeOutMs / 1000.0, v => $"{v:F2} s", v =>
        {
            _settings.EdgeGlowFadeOutMs = (int)Math.Round(v * 1000);
            _settings.Save();
        });
        rStack.Children.Add(CreateSmallButtonWithMargin("预览一次亮起-淡出（左侧）", () => PreviewEdge(true, 3200), new Thickness(0, 6, 0, 0)));
        rhythmCard.Child = rStack;
        panel.Children.Add(rhythmCard);

        return panel;
    }

    private UIElement BuildIndicatorPage()
    {
        var panel = new StackPanel();

        var topBar = CreateRowCard(
            "启用底部水平仪光条",
            "平时完全隐身穿透，悬停底边热区或滚动时平滑淡入（拖动滑块实时预览）",
            new StackPanel
            {
                Orientation = WpfOrientation.Horizontal,
                Children =
                {
                    CreateAccentButton("预览光条", () => _indicator?.TriggerPreview(3200)),
                    CreateSmallButtonWithMargin("恢复默认", () =>
                    {
                        ApplyDeveloperIndicatorLight();
                        _settings.IndicatorFadeDelayMs = 1200;
                        _settings.BottomHotzoneLogicalPx = 6;
                        _settings.Save();
                        _indicator?.UpdateGeometry();
                        _indicator?.TriggerPreview(3000);
                        SelectTab("indicator", preserveScroll: true);
                    }, new Thickness(8, 0, 12, 0)),
                    CreateSwitch(_settings.EnableBottomIndicator, val =>
                    {
                        _settings.EnableBottomIndicator = val;
                        _settings.Save();
                        if (!val)
                        {
                            _indicator?.HandleSleepStateChanged(true);
                        }
                        else
                        {
                            _indicator?.HandleSleepStateChanged(false);
                            _indicator?.TriggerPreview(2400);
                        }
                    })
                }
            });
        panel.Children.Add(topBar);

        var gestureCombo = CreateCombo(
            ["双击跳转（默认）", "单击跳转"],
            (int)_settings.IndicatorJumpGesture,
            idx =>
            {
                _settings.IndicatorJumpGesture = (IndicatorJumpGesture)idx;
                _settings.Save();
            });
        panel.Children.Add(CreateRowCard("光条跳转手势", "在底部光条任意位置点击跳转；点击正中一键回原点 0", gestureCombo));

        // Optical style presets card
        var styleCard = CreateCardContainer();
        var stStack = new StackPanel();
        stStack.Children.Add(new TextBlock
        {
            Text = Loc.T("光效风格预设"),
            FontSize = 14,
            FontWeight = FontWeights.Medium,
            Foreground = _textPrimary,
            Margin = new Thickness(0, 0, 0, 8)
        });
        var styleWrap = new WrapPanel();
        void ApplyOpticalPreset(double w, int h, int lift, double margin, double intensity, double soft, double grain, bool hairline, bool notch, bool reveal)
        {
            _settings.IndicatorBeamWidthPercent = w;
            _settings.IndicatorGlowHeightDp = h;
            _settings.IndicatorBottomLiftDp = lift;
            _settings.IndicatorSideMarginPercent = margin;
            _settings.IndicatorIntensity = intensity;
            _settings.IndicatorSoftness = soft;
            _settings.IndicatorGrainAmount = grain;
            _settings.IndicatorShowHairline = hairline;
            _settings.IndicatorShowCenterNotch = notch;
            _settings.IndicatorEnableHoverReveal = reveal;
            _settings.Save();
            _indicator?.UpdateGeometry();
            _indicator?.TriggerPreview(3200);
            SelectTab("indicator", preserveScroll: true);
        }
        styleWrap.Children.Add(CreatePresetChip("★ 开发者推荐", () => ApplyDeveloperLightPreset("indicator")));
        styleWrap.Children.Add(CreatePresetChip("Apple 柔雾打光", () => ApplyOpticalPreset(4.0, 76, 4, 0, 1.0, 1.0, 0.095, true, true, true)));
        styleWrap.Children.Add(CreatePresetChip("聚光手电筒",     () => ApplyOpticalPreset(3.0, 96, 2, 0, 1.25, 0.72, 0.12, true, true, true)));
        styleWrap.Children.Add(CreatePresetChip("极简细线",       () => ApplyOpticalPreset(5.0, 38, 2, 12, 0.90, 0.58, 0.03, true, true, false)));
        styleWrap.Children.Add(CreatePresetChip("地平线氛围",     () => ApplyOpticalPreset(11.0, 118, 0, 0, 0.82, 1.45, 0.11, false, true, true)));
        styleWrap.Children.Add(CreatePresetChip("居中悬浮条",     () => ApplyOpticalPreset(6.0, 56, 8, 22, 1.05, 0.85, 0.08, true, true, true)));
        foreach (UIElement el in styleWrap.Children)
        {
            if (el is FrameworkElement fe) fe.Margin = new Thickness(0, 0, 8, 6);
        }
        stStack.Children.Add(styleWrap);
        styleCard.Child = stStack;
        panel.Children.Add(styleCard);

        // Rich Color & Palette Presets (8 curated colors!)
        var colorCard = CreateCardContainer();
        var cStack = new StackPanel();
        cStack.Children.Add(new TextBlock
        {
            Text = Loc.T("光效配色（8 组精选）"),
            FontSize = 14,
            FontWeight = FontWeights.Medium,
            Foreground = _textPrimary,
            Margin = new Thickness(0, 0, 0, 8)
        });

        var presetSwatches = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
        (string Name, string Beam, string Center)[] palettes =
        [
            ("冰川青蓝", "#66CCFF", "#EEF9FF"),
            ("极光紫蓝", "#A78BFA", "#F5F3FF"),
            ("珍珠暖白", "#DCE6F2", "#FFFFFF"),
            ("落日琥珀", "#F59E0B", "#FFFBEB"),
            ("赛博翡翠", "#34D399", "#ECFDF5"),
            ("樱落浅粉", "#F472B6", "#FDF2F8"),
            ("深海蔚蓝", "#3B82F6", "#EFF6FF"),
            ("珊瑚绯红", "#FB7185", "#FFF1F2")
        ];
        WpfTextBox beamHexBox = null!, centerHexBox = null!;
        Border beamPreview = null!, centerPreview = null!;

        void ApplyColor(string beam, string center)
        {
            _settings.IndicatorColorHex = beam;
            _settings.IndicatorCenterColorHex = center;
            _settings.Save();
            beamHexBox.Text = beam;
            centerHexBox.Text = center;
            beamPreview.Background = HexToBrush(beam);
            centerPreview.Background = HexToBrush(center);
            _indicator?.TriggerPreview(3200);
        }

        foreach (var (name, beam, center) in palettes)
        {
            var btn = new WpfButton
            {
                Padding = new Thickness(10, 5.5, 11, 5.5),
                Margin = new Thickness(0, 0, 8, 8),
                Background = _controlBg,
                BorderBrush = _cardBorder,
                BorderThickness = new Thickness(1),
                Cursor = System.Windows.Input.Cursors.Hand,
                Content = new StackPanel
                {
                    Orientation = WpfOrientation.Horizontal,
                    Children =
                    {
                        new Ellipse { Width = 12, Height = 12, Fill = HexToBrush(beam), Margin = new Thickness(0, 0, 6, 0) },
                        new TextBlock { Text = Loc.T(name), FontSize = 12.2, Foreground = _textPrimary, VerticalAlignment = WpfVerticalAlignment.Center }
                    }
                }
            };
            btn.Click += (_, _) => ApplyColor(beam, center);
            presetSwatches.Children.Add(btn);
        }
        cStack.Children.Add(presetSwatches);

        (beamHexBox, beamPreview) = AddColorPickerRow(cStack, "主光束颜色 (HEX)", _settings.IndicatorColorHex, hex =>
        {
            _settings.IndicatorColorHex = hex;
            _settings.Save();
            _indicator?.TriggerPreview(3000);
        });
        (centerHexBox, centerPreview) = AddColorPickerRow(cStack, "折射核心 / 原点色", _settings.IndicatorCenterColorHex, hex =>
        {
            _settings.IndicatorCenterColorHex = hex;
            _settings.Save();
            _indicator?.TriggerPreview(3000);
        });
        colorCard.Child = cStack;
        panel.Children.Add(colorCard);

        // Size & length card
        var sizeCard = CreateCardContainer();
        var szStack = new StackPanel();
        szStack.Children.Add(new TextBlock
        {
            Text = Loc.T("大小、长短与位置"),
            FontSize = 14,
            FontWeight = FontWeights.Medium,
            Foreground = _textPrimary,
            Margin = new Thickness(0, 0, 0, 8)
        });
        AddInlineSlider(szStack, "高亮光束长度", 2.0, 22.0, 0.5, _settings.IndicatorBeamWidthPercent, v => $"{v:F1}%", v =>
        {
            _settings.IndicatorBeamWidthPercent = v;
            _settings.Save();
            _indicator?.TriggerPreview(2600);
        });
        AddInlineSlider(szStack, "光晕向上高度", 28, 140, 2, _settings.IndicatorGlowHeightDp, v => $"{v:F0} dp", v =>
        {
            _settings.IndicatorGlowHeightDp = (int)Math.Round(v);
            _settings.Save();
            _indicator?.UpdateGeometry();
            _indicator?.TriggerPreview(2600);
        });
        AddInlineSlider(szStack, "距任务栏抬高", 0, 24, 1, _settings.IndicatorBottomLiftDp, v => $"{v:F0} dp", v =>
        {
            _settings.IndicatorBottomLiftDp = (int)Math.Round(v);
            _settings.Save();
            _indicator?.UpdateGeometry();
            _indicator?.TriggerPreview(2600);
        });
        AddInlineSlider(szStack, "轨道左右缩进", 0, 30, 1, _settings.IndicatorSideMarginPercent, v => $"{v:F0}%", v =>
        {
            _settings.IndicatorSideMarginPercent = v;
            _settings.Save();
            _indicator?.UpdateGeometry();
            _indicator?.TriggerPreview(2600);
        });
        sizeCard.Child = szStack;
        panel.Children.Add(sizeCard);

        // Optical glow effects card
        var fxCard = CreateCardContainer();
        var fxStack = new StackPanel();
        fxStack.Children.Add(new TextBlock
        {
            Text = Loc.T("光效质感与交互"),
            FontSize = 14,
            FontWeight = FontWeights.Medium,
            Foreground = _textPrimary,
            Margin = new Thickness(0, 0, 0, 8)
        });
        AddInlineSlider(fxStack, "整体光效亮度", 0.35, 1.85, 0.05, _settings.IndicatorIntensity, v => $"{v:F2}x", v =>
        {
            _settings.IndicatorIntensity = v;
            _settings.Save();
            _indicator?.TriggerPreview(2600);
        });
        AddInlineSlider(fxStack, "边缘羽化柔和度", 0.45, 2.0, 0.05, _settings.IndicatorSoftness, v => $"{v:F2}", v =>
        {
            _settings.IndicatorSoftness = v;
            _settings.Save();
            _indicator?.TriggerPreview(2600);
        });
        AddInlineSlider(fxStack, "磨砂玻璃颗粒感", 0.0, 0.25, 0.005, _settings.IndicatorGrainAmount, v => $"{v * 100:F1}%", v =>
        {
            _settings.IndicatorGrainAmount = v;
            _settings.Save();
            _indicator?.TriggerPreview(2600);
        });
        AddInlineSlider(fxStack, "停止后渐隐延迟", 600, 3500, 100, _settings.IndicatorFadeDelayMs, v => $"{v / 1000.0:F1} s", v =>
        {
            _settings.IndicatorFadeDelayMs = (int)Math.Round(v);
            _settings.Save();
        });
        AddInlineSlider(fxStack, "底边热区灵敏高度", 4, 16, 1, _settings.BottomHotzoneLogicalPx, v => $"{v:F0} dp", v =>
        {
            _settings.BottomHotzoneLogicalPx = (int)Math.Round(v);
            _settings.Save();
        });

        fxStack.Children.Add(CreateInlineToggle("显示底边全宽折射细线", _settings.IndicatorShowHairline, v =>
        {
            _settings.IndicatorShowHairline = v;
            _settings.Save();
            _indicator?.TriggerPreview(2600);
        }));
        fxStack.Children.Add(CreateInlineToggle("显示中心原点刻度光点", _settings.IndicatorShowCenterNotch, v =>
        {
            _settings.IndicatorShowCenterNotch = v;
            _settings.Save();
            _indicator?.TriggerPreview(2600);
        }));
        fxStack.Children.Add(CreateInlineToggle("显示底部标尺刻度（按屏分段，中心最高向两侧递减）", _settings.IndicatorShowRulerTicks, v =>
        {
            _settings.IndicatorShowRulerTicks = v;
            _settings.Save();
            _indicator?.TriggerPreview(2600);
        }));
        fxStack.Children.Add(CreateInlineToggle("悬停鼠标追光（Fluent Reveal）", _settings.IndicatorEnableHoverReveal, v =>
        {
            _settings.IndicatorEnableHoverReveal = v;
            _settings.Save();
            _indicator?.TriggerPreview(2600);
        }));
        fxCard.Child = fxStack;
        panel.Children.Add(fxCard);

        return panel;
    }

    private UIElement BuildSafetyPage()
    {
        var panel = new StackPanel();

        panel.Children.Add(CreateToggleCard(
            "最大化 / 全屏应用自动休眠",
            "检测到前台窗口最大化、全屏视频或独占/无边框游戏时，自动隐藏水平仪并禁用全部滚轮与热区拦截（零帧率损耗）",
            _settings.EnableAutoSleep,
            v =>
            {
                _settings.EnableAutoSleep = v;
                _settings.Save();
                _sleepDetector?.Refresh();
            }));

        panel.Children.Add(CreateRowCard(
            "一键丝滑回到中心原点",
            "将桌面图标与模式 B 窗口平滑对准初始主屏原点（0）",
            CreateAccentButton("回到原点", () => _driver.NotifyScrollToRequested(0))));

        panel.Children.Add(CreateRowCard(
            "紧急拉回所有窗口",
            $"当前模式 B 纳管 {_windowDriver.ManagedCount} 个窗口；确保所有窗口立即回到主屏可见区域",
            CreateSmallButton("拉回窗口", () =>
            {
                int n = _windowDriver.PullAllWindowsBackToSafeScreen(resetVirtualCoords: false);
                DebugLogger.Log("Settings", $"Pulled back {n} window(s) to safe screen.");
                SelectTab("safety", preserveScroll: true);
            })));

        panel.Children.Add(CreateRowCard(
            "重置虚拟图标布局",
            "将所有桌面图标坐标还原为原生默认排布，不影响实际文件",
            CreateSmallButton("重置布局", _onResetVirtualLayout)));

        panel.Children.Add(CreateRowCard(
            "紧急复原原生桌面",
            "立即停止拦截、拉回所有窗口并恢复原生桌面状态（兜底保护）",
            CreateDangerButton("立即复原", _onRestoreOriginalDesktop)));

        return panel;
    }

    private const string GitHubProfileUrl = "https://github.com/tjh01a";
    private const string GitHubRepoUrl = "https://github.com/tjh01a/LooongWindow";
    private const string GitHubIssuesUrl = "https://github.com/tjh01a/LooongWindow/issues";

    private static void DetachFromParent(FrameworkElement el)
    {
        switch (el.Parent)
        {
            case WpfPanel panel:
                panel.Children.Remove(el);
                break;
            case ContentControl cc when ReferenceEquals(cc.Content, el):
                cc.Content = null;
                break;
            case Decorator dec when ReferenceEquals(dec.Child, el):
                dec.Child = null;
                break;
        }
    }

    private static void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
        }
        catch { }
    }

    private Border CreateGitHubPromoCard()
    {
        var card = new Border
        {
            Background = _cardBg,
            BorderBrush = _cardBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(11, 10, 11, 10)
        };
        var stack = new StackPanel();

        var topRow = new StackPanel { Orientation = WpfOrientation.Horizontal, VerticalAlignment = WpfVerticalAlignment.Center };
        var octocat = new WpfPath
        {
            Data = Geometry.Parse("M12 2C6.477 2 2 6.484 2 12.017c0 4.425 2.865 8.18 6.839 9.504.5.092.682-.217.682-.483 0-.237-.008-.868-.013-1.703-2.782.605-3.369-1.343-3.369-1.343-.454-1.158-1.11-1.466-1.11-1.466-.908-.62.069-.608.069-.608 1.003.07 1.53 1.032 1.53 1.032.892 1.53 2.341 1.088 2.91.832.092-.647.35-1.088.636-1.338-2.22-.253-4.555-1.113-4.555-4.951 0-1.093.39-1.988 1.029-2.688-.103-.253-.446-1.272.098-2.65 0 0 .84-.27 2.75 1.026A9.564 9.564 0 0 1 12 6.844a9.59 9.59 0 0 1 2.504.337c1.909-1.296 2.747-1.027 2.747-1.027.546 1.379.202 2.398.1 2.651.64.7 1.028 1.595 1.028 2.688 0 3.848-2.339 4.695-4.566 4.943.359.309.678.92.678 1.855 0 1.338-.012 2.419-.012 2.747 0 .268.18.58.688.482A10.02 10.02 0 0 0 22 12.017C22 6.484 17.522 2 12 2z"),
            Fill = _textPrimary,
            Width = 14,
            Height = 14,
            Stretch = Stretch.Uniform,
            VerticalAlignment = WpfVerticalAlignment.Center
        };
        topRow.Children.Add(octocat);
        topRow.Children.Add(new TextBlock
        {
            Text = Loc.T("开源免费 · MIT"),
            FontSize = 11.2,
            FontWeight = FontWeights.SemiBold,
            Foreground = _textPrimary,
            Margin = new Thickness(7, 0, 0, 0),
            VerticalAlignment = WpfVerticalAlignment.Center
        });
        stack.Children.Add(topRow);

        stack.Children.Add(new TextBlock
        {
            Text = Loc.T("喜欢长长长窗口？欢迎来 GitHub 点颗 Star 支持！"),
            FontSize = 10.8,
            Foreground = _textSecondary,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 8),
            LineHeight = 15
        });

        var btnGrid = new Grid();
        btnGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        btnGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        btnGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var repoBtn = CreateAccentButton("★ 项目页", () => OpenUrl(GitHubRepoUrl));
        repoBtn.Padding = new Thickness(6, 4.5, 6, 4.5);
        repoBtn.FontSize = 11.0;

        var profileBtn = CreateSmallButton("作者主页", () => OpenUrl(GitHubProfileUrl));
        profileBtn.Padding = new Thickness(6, 4.5, 6, 4.5);
        profileBtn.FontSize = 11.0;

        Grid.SetColumn(repoBtn, 0);
        Grid.SetColumn(profileBtn, 2);
        btnGrid.Children.Add(repoBtn);
        btnGrid.Children.Add(profileBtn);
        stack.Children.Add(btnGrid);

        card.Child = stack;
        return card;
    }

    private UIElement BuildAboutPage()
    {
        var panel = new StackPanel();
        var h = _driver.Handles;
        var t = DebugLogger.Telemetry;

        var hero = CreateCardContainer();
        var hRow = new StackPanel { Orientation = WpfOrientation.Horizontal, VerticalAlignment = WpfVerticalAlignment.Center };
        hRow.Children.Add(CreateBrandMark(54));
        var hInfo = new StackPanel { Margin = new Thickness(16, 0, 0, 0), VerticalAlignment = WpfVerticalAlignment.Center };
        hInfo.Children.Add(new TextBlock
        {
            Text = "LooongWindow",
            FontSize = 18,
            FontWeight = FontWeights.SemiBold,
            Foreground = _textPrimary
        });
        hInfo.Children.Add(new TextBlock
        {
            Text = Loc.T("v2.0.0 · 320Hz 帧锁相 · 解析弹簧阻尼 · 图标与窗口同帧推进"),
            FontSize = 12.5,
            Foreground = _textSecondary,
            Margin = new Thickness(0, 3, 0, 0)
        });
        hRow.Children.Add(hInfo);
        hero.Child = hRow;
        panel.Children.Add(hero);

        panel.Children.Add(CreateRowCard(
            "GitHub 开源仓库与作者主页",
            "项目完全开源免费，欢迎 Star、提 Issue 反馈 Bug 或参与贡献！",
            new StackPanel
            {
                Orientation = WpfOrientation.Horizontal,
                Children =
                {
                    CreateAccentButton("★ GitHub 项目", () => OpenUrl(GitHubRepoUrl)),
                    CreateSmallButtonWithMargin("作者主页 (@tjh01a)", () => OpenUrl(GitHubProfileUrl), new Thickness(8, 0, 0, 0)),
                    CreateSmallButtonWithMargin("反馈 Issue", () => OpenUrl(GitHubIssuesUrl), new Thickness(8, 0, 0, 0))
                }
            }));

        var envCard = CreateCardContainer();
        var envStack = new StackPanel();
        envStack.Children.Add(new TextBlock
        {
            Text = Loc.T("当前运行环境"),
            FontSize = 14,
            FontWeight = FontWeights.Medium,
            Foreground = _textPrimary,
            Margin = new Thickness(0, 0, 0, 8)
        });
        envStack.Children.Add(CreateInfoLine("主显示器", $"{h.ScreenWidth} × {h.ScreenHeight} @ {h.RefreshRateHz} Hz（DPI {h.Dpi} / {h.Dpi * 100 / 96}%）"));
        envStack.Children.Add(CreateInfoLine("图形处理器", $"{t.GpuAdapterName} [{t.GpuVendor}] · {t.GpuFeatureLevel}"));
        envStack.Children.Add(CreateInfoLine("桌面图标引擎", "Route A · D3D11 + DirectComposition 图集渲染（零注入/零改动原生桌面）"));
        envStack.Children.Add(CreateInfoLine("配置与日志目录", AppSettings.DataDirectory));
        envCard.Child = envStack;
        panel.Children.Add(envCard);

        var envActions = new StackPanel { Orientation = WpfOrientation.Horizontal };
        envActions.Children.Add(CreateSmallButton("复制环境信息", () =>
        {
            string env = $"LooongWindow v2.0.0 | OS={Environment.OSVersion} | {h.ScreenWidth}x{h.ScreenHeight}@{h.RefreshRateHz}Hz DPI={h.Dpi} | GPU={t.GpuAdapterName} [{t.GpuVendor}] {t.GpuFeatureLevel} | Mode={_settings.WorkMode}";
            try { System.Windows.Clipboard.SetText(env); } catch { }
        }));
#if DEBUG
        envActions.Children.Add(CreateSmallButtonWithMargin("打开日志目录", _onOpenLogsDir, new Thickness(8, 0, 0, 0)));
        envActions.Children.Add(CreateSmallButtonWithMargin("打开调试台", _onOpenDebugWindow, new Thickness(8, 0, 0, 0)));
#endif
        panel.Children.Add(CreateRowCard(
#if DEBUG
            "开发者诊断调试台",
            "查看实时帧率曲线、模式 B 窗口明细及录制诊断日志",
#else
            "环境信息与反馈",
            "复制当前系统与显示环境，方便在 GitHub 提交 Issue",
#endif
            envActions));

        return panel;
    }

    #endregion

    #region UI Component Builders

    private Border CreateCardContainer() => new()
    {
        Background = _cardBg,
        BorderBrush = _cardBorder,
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(10),
        Padding = new Thickness(18, 14, 18, 14),
        Margin = new Thickness(0, 0, 0, 10)
    };

    private Border CreateRowCard(string title, string subtitle, UIElement rightControl)
    {
        var card = CreateCardContainer();
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var left = new StackPanel { VerticalAlignment = WpfVerticalAlignment.Center, Margin = new Thickness(0, 0, 16, 0) };
        left.Children.Add(new TextBlock { Text = Loc.T(title), FontSize = 13.8, FontWeight = FontWeights.Medium, Foreground = _textPrimary, TextWrapping = TextWrapping.Wrap });
        left.Children.Add(new TextBlock { Text = Loc.T(subtitle), FontSize = 11.8, Foreground = _textSecondary, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2.5, 0, 0) });

        Grid.SetColumn(left, 0);
        if (rightControl is FrameworkElement fe) fe.VerticalAlignment = WpfVerticalAlignment.Center;
        Grid.SetColumn(rightControl, 1);

        grid.Children.Add(left);
        grid.Children.Add(rightControl);
        card.Child = grid;
        return card;
    }

    private Border CreateToggleCard(string title, string subtitle, bool initial, Action<bool> onChanged) =>
        CreateRowCard(title, subtitle, CreateSwitch(initial, onChanged));

    private Border CreateModeOptionCard(string title, string desc, Action onSelect)
    {
        var card = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(15, 13, 15, 13),
            Cursor = System.Windows.Input.Cursors.Hand
        };
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock { Text = Loc.T(title), FontSize = 13.3, FontWeight = FontWeights.SemiBold, Foreground = _textPrimary, TextWrapping = TextWrapping.Wrap });
        stack.Children.Add(new TextBlock { Text = Loc.T(desc), FontSize = 11.6, Foreground = _textSecondary, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) });
        card.Child = stack;
        card.MouseLeftButtonUp += (_, _) => onSelect();
        return card;
    }

    private Border CreateSliderCard(string title, string subtitle, double min, double max, double step, double initial, Func<double, string> fmt, Action<double> onChanged)
    {
        var card = CreateCardContainer();
        var stack = new StackPanel();
        var header = new DockPanel();
        var valText = new TextBlock { Text = Loc.T(fmt(initial)), FontSize = 12.8, FontWeight = FontWeights.SemiBold, Foreground = _accentBrush };
        DockPanel.SetDock(valText, Dock.Right);
        header.Children.Add(valText);
        header.Children.Add(new TextBlock { Text = Loc.T(title), FontSize = 13.8, FontWeight = FontWeights.Medium, Foreground = _textPrimary, TextWrapping = TextWrapping.Wrap });
        stack.Children.Add(header);
        stack.Children.Add(new TextBlock { Text = Loc.T(subtitle), FontSize = 11.8, Foreground = _textSecondary, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2.5, 0, 8) });

        var slider = new Slider
        {
            Minimum = min,
            Maximum = max,
            SmallChange = step,
            LargeChange = step * 2,
            TickFrequency = step,
            IsSnapToTickEnabled = true,
            Value = Math.Clamp(initial, min, max)
        };
        slider.ValueChanged += (_, e) =>
        {
            valText.Text = Loc.T(fmt(e.NewValue));
            onChanged(e.NewValue);
        };
        stack.Children.Add(slider);
        card.Child = stack;
        return card;
    }

    private (Slider Slider, TextBlock ValText) AddInlineSlider(StackPanel parent, string label, double min, double max, double step, double initial, Func<double, string> fmt, Action<double> onChanged)
    {
        var grid = new Grid { Margin = new Thickness(0, 6, 0, 6) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Loc.IsEnglish ? 218 : 148) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Loc.IsEnglish ? 80 : 66) });

        var lbl = new TextBlock { Text = Loc.T(label), FontSize = 12.6, Foreground = _textPrimary, VerticalAlignment = WpfVerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 8, 0) };
        var slider = new Slider
        {
            Minimum = min,
            Maximum = max,
            SmallChange = step,
            LargeChange = step * 2,
            TickFrequency = step,
            IsSnapToTickEnabled = true,
            Value = Math.Clamp(initial, min, max),
            VerticalAlignment = WpfVerticalAlignment.Center,
            Margin = new Thickness(8, 0, 12, 0)
        };
        var val = new TextBlock { Text = Loc.T(fmt(initial)), FontSize = 12.2, FontWeight = FontWeights.Medium, Foreground = _textSecondary, HorizontalAlignment = WpfHorizontalAlignment.Right, VerticalAlignment = WpfVerticalAlignment.Center };
        slider.ValueChanged += (_, e) =>
        {
            val.Text = Loc.T(fmt(e.NewValue));
            onChanged(e.NewValue);
        };

        Grid.SetColumn(lbl, 0);
        Grid.SetColumn(slider, 1);
        Grid.SetColumn(val, 2);
        grid.Children.Add(lbl);
        grid.Children.Add(slider);
        grid.Children.Add(val);
        parent.Children.Add(grid);
        return (slider, val);
    }

    private sealed class Win32WindowOwner(IntPtr handle) : System.Windows.Forms.IWin32Window
    {
        public IntPtr Handle => handle;
    }

    private (WpfTextBox HexBox, Border Preview) AddColorPickerRow(
        StackPanel parent,
        string label,
        string initialHex,
        Action<string> onHexChanged,
        bool allowEmpty = false,
        Func<string>? fallbackHexProvider = null)
    {
        var grid = new Grid { Margin = new Thickness(0, 5, 0, 5) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Loc.IsEnglish ? 210 : 152) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        string lastValid = initialHex ?? string.Empty;
        string ResolvePreviewHex(string raw) => string.IsNullOrWhiteSpace(raw) ? (fallbackHexProvider?.Invoke() ?? "#66CCFF") : raw;

        var lbl = new TextBlock { Text = Loc.T(label), FontSize = 12.6, Foreground = _textPrimary, VerticalAlignment = WpfVerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        var preview = new Border
        {
            Width = 24,
            Height = 24,
            CornerRadius = new CornerRadius(6),
            BorderBrush = _cardBorder,
            BorderThickness = new Thickness(1),
            Background = HexToBrush(ResolvePreviewHex(lastValid)),
            Margin = new Thickness(0, 0, 8, 0)
        };
        var box = new WpfTextBox
        {
            Width = 88,
            Height = 29,
            Text = lastValid,
            FontSize = 12.2,
            VerticalContentAlignment = WpfVerticalAlignment.Center,
            Background = _controlBg,
            Foreground = _textPrimary,
            BorderBrush = _cardBorder,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(7, 0, 7, 0)
        };

        void CommitBox()
        {
            if (allowEmpty && string.IsNullOrWhiteSpace(box.Text))
            {
                lastValid = string.Empty;
                box.Text = string.Empty;
                preview.Background = HexToBrush(ResolvePreviewHex(string.Empty));
                onHexChanged(string.Empty);
            }
            else if (TryNormalizeHex(box.Text, out string norm))
            {
                lastValid = norm;
                box.Text = norm;
                preview.Background = HexToBrush(norm);
                onHexChanged(norm);
            }
            else
            {
                box.Text = lastValid;
            }
        }

        box.LostFocus += (_, _) => CommitBox();
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                CommitBox();
                Keyboard.ClearFocus();
                e.Handled = true;
            }
        };
        var pickBtn = CreateSmallButton("拾色器", () =>
        {
            using var dlg = new System.Windows.Forms.ColorDialog { FullOpen = true };
            if (TryNormalizeHex(ResolvePreviewHex(box.Text), out string norm))
            {
                dlg.Color = System.Drawing.ColorTranslator.FromHtml(norm);
            }
            IntPtr ownerHwnd = new WindowInteropHelper(this).Handle;
            var res = ownerHwnd != IntPtr.Zero
                ? dlg.ShowDialog(new Win32WindowOwner(ownerHwnd))
                : dlg.ShowDialog();
            if (res == System.Windows.Forms.DialogResult.OK)
            {
                string hex = $"#{dlg.Color.R:X2}{dlg.Color.G:X2}{dlg.Color.B:X2}";
                lastValid = hex;
                box.Text = hex;
                preview.Background = HexToBrush(hex);
                onHexChanged(hex);
            }
        });
        pickBtn.Margin = new Thickness(8, 0, 0, 0);

        Grid.SetColumn(lbl, 0);
        Grid.SetColumn(preview, 1);
        Grid.SetColumn(box, 2);
        Grid.SetColumn(pickBtn, 3);
        grid.Children.Add(lbl);
        grid.Children.Add(preview);
        grid.Children.Add(box);
        grid.Children.Add(pickBtn);
        parent.Children.Add(grid);
        return (box, preview);
    }

    private UIElement CreateInlineToggle(string label, bool initial, Action<bool> onChanged)
    {
        var dock = new DockPanel { Margin = new Thickness(0, 7, 0, 3) };
        var sw = CreateSwitch(initial, onChanged);
        DockPanel.SetDock(sw, Dock.Right);
        dock.Children.Add(sw);
        dock.Children.Add(new TextBlock { Text = Loc.T(label), FontSize = 12.6, Foreground = _textPrimary, VerticalAlignment = WpfVerticalAlignment.Center, TextWrapping = TextWrapping.Wrap });
        return dock;
    }

    private UIElement CreateSwitch(bool initial, Action<bool> onChanged)
    {
        bool state = initial;
        var track = new Border
        {
            Width = 42,
            Height = 22,
            CornerRadius = new CornerRadius(11),
            Cursor = System.Windows.Input.Cursors.Hand,
            BorderThickness = new Thickness(1)
        };
        var knob = new Ellipse
        {
            Width = 14,
            Height = 14,
            VerticalAlignment = WpfVerticalAlignment.Center,
            Margin = new Thickness(3, 0, 3, 0)
        };
        track.Child = knob;

        void Sync()
        {
            track.Background = state ? _accentBrush : WpfBrushes.Transparent;
            track.BorderBrush = state ? _accentBrush : _textSecondary;
            knob.Fill = state ? Freeze(new SolidColorBrush(Colors.White)) : _textSecondary;
            knob.HorizontalAlignment = state ? WpfHorizontalAlignment.Right : WpfHorizontalAlignment.Left;
        }

        Sync();
        track.MouseLeftButtonUp += (_, _) =>
        {
            state = !state;
            Sync();
            onChanged(state);
        };
        return track;
    }

    private WpfComboBox CreateCombo(string[] items, int selectedIdx, Action<int> onChanged)
    {
        double comboW = Loc.IsEnglish ? Math.Clamp(items.Select(i => Loc.T(i).Length).DefaultIfEmpty(10).Max() * 6.6 + 40, 210, 340) : 190;
        var combo = new WpfComboBox
        {
            Width = comboW,
            Height = 31,
            FontSize = 12.5,
            VerticalContentAlignment = WpfVerticalAlignment.Center
        };
        foreach (var it in items) combo.Items.Add(Loc.T(it));
        combo.SelectedIndex = Math.Clamp(selectedIdx, 0, Math.Max(0, items.Length - 1));
        combo.SelectionChanged += (_, _) =>
        {
            if (combo.SelectedIndex >= 0) onChanged(combo.SelectedIndex);
        };
        return combo;
    }

    private WpfButton CreateSmallButton(string text, Action onClick)
    {
        var btn = new WpfButton
        {
            Content = Loc.T(text),
            Padding = new Thickness(13, 6, 13, 6),
            FontSize = 12.4,
            Background = _controlBg,
            Foreground = _textPrimary,
            BorderBrush = _cardBorder,
            BorderThickness = new Thickness(1),
            Cursor = System.Windows.Input.Cursors.Hand
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private WpfButton CreateSmallButtonWithMargin(string text, Action onClick, Thickness margin)
    {
        var btn = CreateSmallButton(text, onClick);
        btn.Margin = margin;
        return btn;
    }

    private WpfButton CreateAccentButton(string text, Action onClick)
    {
        var btn = new WpfButton
        {
            Content = Loc.T(text),
            Padding = new Thickness(15, 6, 15, 6),
            FontSize = 12.5,
            FontWeight = FontWeights.Medium,
            Background = _accentBrush,
            Foreground = Freeze(new SolidColorBrush(Colors.White)),
            BorderThickness = new Thickness(0),
            Cursor = System.Windows.Input.Cursors.Hand
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private WpfButton CreateDangerButton(string text, Action onClick)
    {
        var btn = new WpfButton
        {
            Content = Loc.T(text),
            Padding = new Thickness(15, 6, 15, 6),
            FontSize = 12.5,
            FontWeight = FontWeights.Medium,
            Background = _dangerBg,
            Foreground = _dangerFg,
            BorderThickness = new Thickness(0),
            Cursor = System.Windows.Input.Cursors.Hand
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private WpfButton CreatePresetChip(string text, Action onClick)
    {
        var btn = CreateSmallButton(text, onClick);
        btn.Padding = new Thickness(11, 5, 11, 5);
        btn.FontSize = 12.0;
        return btn;
    }

    private UIElement CreateInfoLine(string key, string value)
    {
        var grid = new Grid { Margin = new Thickness(0, 3.5, 0, 3.5) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Loc.IsEnglish ? 168 : 120) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.Children.Add(new TextBlock { Text = Loc.T(key), FontSize = 12.5, Foreground = _textSecondary, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 10, 0) });
        var val = new TextBlock { Text = Loc.T(value), FontSize = 12.5, Foreground = _textPrimary, TextWrapping = TextWrapping.Wrap };
        Grid.SetColumn(val, 1);
        grid.Children.Add(val);
        return grid;
    }

    private static readonly Lazy<System.Windows.Media.Imaging.BitmapImage?> CachedBrandImage = new(() =>
    {
        try
        {
            using var stream = IconFactory.OpenBrandPngStream(lightStrokes: false);
            if (stream == null) return null;
            var bi = new System.Windows.Media.Imaging.BitmapImage();
            bi.BeginInit();
            bi.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
            bi.StreamSource = stream;
            bi.EndInit();
            bi.Freeze();
            return bi;
        }
        catch { return null; }
    });

    private UIElement CreateBrandMark(double size)
    {
        var host = new Grid { Width = size, Height = size };
        var bg = new Border
        {
            CornerRadius = new CornerRadius(size * 0.24),
            Background = Freeze(new LinearGradientBrush(WpfColor.FromRgb(255, 255, 255), WpfColor.FromRgb(238, 242, 248), 45)),
            BorderBrush = Freeze(new SolidColorBrush(WpfColor.FromArgb(46, 15, 23, 42))),
            BorderThickness = new Thickness(1)
        };
        host.Children.Add(bg);

        if (CachedBrandImage.Value is { } bi)
        {
            var img = new System.Windows.Controls.Image
            {
                Source = bi,
                Stretch = Stretch.Uniform,
                Margin = new Thickness(size * 0.08)
            };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            host.Children.Add(img);
        }

        return host;
    }

    private static WpfBrush HexToBrush(string? hex)
    {
        try
        {
            if (TryNormalizeHex(hex, out string norm))
            {
                return Freeze(new SolidColorBrush((WpfColor)WpfColorConverter.ConvertFromString(norm)));
            }
        }
        catch { }
        return Freeze(new SolidColorBrush(WpfColor.FromRgb(102, 204, 255)));
    }

    private static bool TryNormalizeHex(string? raw, out string normalized)
    {
        normalized = "#66CCFF";
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string s = raw.Trim().TrimStart('#');
        if (s.Length == 6 && int.TryParse(s, System.Globalization.NumberStyles.HexNumber, null, out _))
        {
            normalized = "#" + s.ToUpperInvariant();
            return true;
        }
        return false;
    }

    private static T Freeze<T>(T freezable) where T : Freezable
    {
        if (freezable.CanFreeze) freezable.Freeze();
        return freezable;
    }

    #endregion
}
