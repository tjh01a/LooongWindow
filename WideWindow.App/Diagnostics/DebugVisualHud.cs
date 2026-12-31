using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using WideWindow.Core;
using WideWindow.Desktop;
using WideWindow.Input;
using WideWindow.Interop;
using WideWindow.Windows;

namespace WideWindow.Diagnostics;

public readonly record struct HudWindowBadge(
    string ProcessName,
    int ScreenX,
    int ScreenY,
    int Width,
    int Height,
    double VirtualX,
    bool Movable,
    bool IsUipi,
    bool IsDragging);

/// <summary>
/// 100% click-through (WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOPMOST) on-screen Developer Debug HUD.
/// Designed specifically for screen-recording bug reports alongside DebugLogger .md files:
/// - Millisecond wall-clock timestamp (HH:mm:ss.fff) matching exact log lines
/// - Live mouse coordinates, LMB/RMB click ripples, drag state, modifier keys, and Wheel UP/DOWN decision pill
/// - Live Mode B managed-window status badges (Movable=True / FROZEN / UIPI / DRAG)
/// - Recent color-coded event ticker (top-right) & red REC timer badge
/// Consumes 0% CPU and hides its HWND completely when disabled.
/// </summary>
public sealed class DebugVisualHud : IDisposable
{
    private sealed class HudNativeWindow : NativeWindow, IDisposable
    {
        public HudNativeWindow(int x, int y, int w, int h)
        {
            var cp = new CreateParams
            {
                Caption = "LooongWindow.DebugVisualHud",
                Style = unchecked((int)Win32.WS_POPUP),
                ExStyle = unchecked((int)(
                    Win32.WS_EX_LAYERED |
                    Win32.WS_EX_TRANSPARENT |
                    Win32.WS_EX_TOPMOST |
                    Win32.WS_EX_TOOLWINDOW |
                    Win32.WS_EX_NOACTIVATE)),
                X = x,
                Y = y,
                Width = w,
                Height = h
            };
            CreateHandle(cp);
        }

        public void Dispose()
        {
            if (Handle != IntPtr.Zero) DestroyHandle();
        }
    }

    private sealed record ClickRipple(int X, int Y, string Label, Color Color, long CreatedTick);

    private readonly AppSettings _settings;
    private readonly VirtualSpaceEngine _engine;
    private readonly DesktopIconDriver _driver;
    private readonly WindowManagerDriver _windowDriver;
    private readonly SleepDetector _sleepDetector;

    private HudNativeWindow? _window;
    private readonly System.Windows.Forms.Timer _renderTimer;
    private readonly ConcurrentQueue<ClickRipple> _ripples = new();
    private readonly List<ClickRipple> _activeRipples = new();

    private volatile bool _enabled;
    private volatile bool _disposed;
    private volatile bool _lmbDown;
    private volatile bool _rmbDown;
    private long _lastWheelTick;
    private int _lastWheelDelta;
    private string _lastWheelDecision = string.Empty;
    private bool _lastWheelIntercepted;

    public bool IsEnabled => _enabled;

    public DebugVisualHud(
        AppSettings settings,
        VirtualSpaceEngine engine,
        DesktopIconDriver driver,
        WindowManagerDriver windowDriver,
        SleepDetector sleepDetector)
    {
        _settings = settings;
        _engine = engine;
        _driver = driver;
        _windowDriver = windowDriver;
        _sleepDetector = sleepDetector;

        _renderTimer = new System.Windows.Forms.Timer { Interval = 33 }; // ~30 FPS, ultra-lightweight
        _renderTimer.Tick += (_, _) => RenderFrame();
    }

    public void SetEnabled(bool enabled)
    {
        if (_disposed || _enabled == enabled) return;
        _enabled = enabled;

        if (enabled)
        {
            var h = _driver.Handles;
            _window ??= new HudNativeWindow(h.MonitorLeft, h.MonitorTop, h.ScreenWidth, h.ScreenHeight);
            Win32.SetWindowPos(_window.Handle, new IntPtr(-1), h.MonitorLeft, h.MonitorTop, h.ScreenWidth, h.ScreenHeight,
                Win32.SWP_NOACTIVATE | Win32.SWP_SHOWWINDOW);
            _renderTimer.Start();
            RenderFrame();
            DebugLogger.Log("DevHUD", "On-screen Developer Visual Debug HUD enabled.");
        }
        else
        {
            _renderTimer.Stop();
            if (_window != null && _window.Handle != IntPtr.Zero)
            {
                Win32.ShowWindow(_window.Handle, Win32.SW_HIDE);
            }
            DebugLogger.Log("DevHUD", "On-screen Developer Visual Debug HUD disabled.");
        }
    }

    public void NotifyWheel(int x, int y, short delta, string decision, bool intercepted)
    {
        if (!_enabled || _disposed) return;
        _lastWheelDelta = delta;
        _lastWheelDecision = decision;
        _lastWheelIntercepted = intercepted;
        Volatile.Write(ref _lastWheelTick, Environment.TickCount64);
        string arrow = delta > 0 ? "▲" : "▼";
        Color col = intercepted ? Color.FromArgb(0, 220, 255) : Color.FromArgb(255, 190, 50);
        _ripples.Enqueue(new ClickRipple(x, y, $"{arrow}{delta}", col, Environment.TickCount64));
    }

    public void NotifyMouseButton(int x, int y, bool isRight, bool isDown)
    {
        if (!_enabled || _disposed) return;
        if (isRight) _rmbDown = isDown;
        else _lmbDown = isDown;

        string lbl = isRight ? (isDown ? "RMB▼" : "RMB▲") : (isDown ? "LMB▼" : "LMB▲");
        Color col = isRight
            ? Color.FromArgb(255, 120, 220)
            : (isDown ? Color.FromArgb(60, 240, 150) : Color.FromArgb(140, 210, 255));
        _ripples.Enqueue(new ClickRipple(x, y, lbl, col, Environment.TickCount64));
    }

    private void RenderFrame()
    {
        if (_disposed || !_enabled || _window == null || _window.Handle == IntPtr.Zero) return;

        var h = _driver.Handles;
        int w = Math.Max(320, h.ScreenWidth);
        int height = Math.Max(240, h.ScreenHeight);
        long nowTick = Environment.TickCount64;

        while (_ripples.TryDequeue(out var r))
        {
            _activeRipples.Add(r);
        }
        _activeRipples.RemoveAll(r => nowTick - r.CreatedTick > 750);

        using var bmp = new Bitmap(w, height, PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.Clear(Color.Transparent);

            DrawTopLeftTelemetry(g, h);
            DrawTopRightEventTicker(g, w);
            DrawModeBWindowBadges(g, h);
            DrawCursorAndRipples(g, h, nowTick);
        }

        PresentLayeredBitmap(_window.Handle, bmp, h.MonitorLeft, h.MonitorTop);
    }

    private void DrawTopLeftTelemetry(Graphics g, DesktopHandles h)
    {
        var t = DebugLogger.Telemetry;
        string ts = DateTime.Now.ToString("HH:mm:ss.fff");
        string recBadge = DebugLogger.IsRecording
            ? $"  ● REC {(DateTime.Now - DebugLogger.RecordingStartTime).TotalSeconds:F1}s"
            : "";

        string line1 = $"[LooongWindow DEV HUD]  {ts}{recBadge}";
        string modeStr = _settings.WorkMode == WorkMode.ModeB_Ultrawide
            ? $"Mode B ({_windowDriver.ManagedCount} wins)"
            : "Mode A (Icons)";
        string line2 = $"{modeStr} | VP={t.ViewportX:F0} -> {t.TargetX:F0} | {h.ScreenWidth}x{h.ScreenHeight}@{h.RefreshRateHz}Hz | {_settings.ScreenMultiplier}W";
        string line3 = $"dt={t.IntervalP50Ms:F1}ms(p99={t.IntervalP99Ms:F1}) | Icon={t.LastIconWorkMs:F2}ms ({t.LastDrawQuads}q) | Win={t.LastWinWorkMs:F2}ms [{t.LastWinSlowestName}]";
        string line4 = $"Sleep: {_sleepDetector.SleepReason} | Drops={t.IntervalDrops} | Stutters={t.StutterCount}";

        var rect = new RectangleF(14, 14, 650, 102);
        using var bg = new SolidBrush(Color.FromArgb(208, 14, 18, 26));
        using var border = new Pen(DebugLogger.IsRecording ? Color.FromArgb(235, 255, 75, 75) : Color.FromArgb(170, 80, 200, 255), 1.5f);
        FillRoundedRect(g, bg, border, rect, 10);

        using var fBold = new Font("Consolas", 10.5f, FontStyle.Bold);
        using var fReg = new Font("Consolas", 9.2f, FontStyle.Regular);
        using var bCyan = new SolidBrush(Color.FromArgb(110, 225, 255));
        using var bRed = new SolidBrush(Color.FromArgb(255, 95, 95));
        using var bWhite = new SolidBrush(Color.FromArgb(242, 246, 252));
        using var bSub = new SolidBrush(Color.FromArgb(190, 204, 222));

        g.DrawString(line1, fBold, DebugLogger.IsRecording ? bRed : bCyan, rect.X + 12, rect.Y + 9);
        g.DrawString(line2, fReg, bWhite, rect.X + 12, rect.Y + 32);
        g.DrawString(line3, fReg, bSub, rect.X + 12, rect.Y + 53);
        g.DrawString(line4, fReg, _sleepDetector.IsSleeping ? bRed : bSub, rect.X + 12, rect.Y + 74);
    }

    private void DrawTopRightEventTicker(Graphics g, int screenW)
    {
        var all = DebugLogger.GetAllLines();
        if (string.IsNullOrEmpty(all)) return;

        var lines = all.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        int take = Math.Min(7, lines.Length);
        if (take <= 0) return;

        float boxW = 590;
        float boxH = 26 + take * 18;
        var rect = new RectangleF(screenW - boxW - 14, 14, boxW, boxH);

        using var bg = new SolidBrush(Color.FromArgb(195, 14, 18, 26));
        using var border = new Pen(Color.FromArgb(120, 255, 255, 255), 1f);
        FillRoundedRect(g, bg, border, rect, 10);

        using var fHdr = new Font("Consolas", 8.8f, FontStyle.Bold);
        using var fLine = new Font("Consolas", 8.4f, FontStyle.Regular);
        using var bHdr = new SolidBrush(Color.FromArgb(165, 185, 210));
        g.DrawString("LIVE EVENT LOG (matches .md timestamps)", fHdr, bHdr, rect.X + 10, rect.Y + 6);

        float y = rect.Y + 24;
        for (int i = lines.Length - take; i < lines.Length; i++)
        {
            string line = lines[i].TrimEnd('\r');
            if (line.Length > 84) line = line[..84] + "...";

            Color col = Color.FromArgb(220, 230, 242);
            if (line.Contains("STUTTER") || line.Contains("fallback") || line.Contains("failed") || line.Contains("error", StringComparison.OrdinalIgnoreCase))
                col = Color.FromArgb(255, 110, 110);
            else if (line.Contains("[Sleep]"))
                col = Color.FromArgb(255, 215, 90);
            else if (line.Contains("[ModeB]") || line.Contains("[Indicator]"))
                col = Color.FromArgb(100, 240, 175);
            else if (line.Contains("[Wheel]") || line.Contains("[Drop]"))
                col = Color.FromArgb(110, 215, 255);

            using var br = new SolidBrush(col);
            g.DrawString(line, fLine, br, rect.X + 10, y);
            y += 18;
        }
    }

    private void DrawModeBWindowBadges(Graphics g, DesktopHandles h)
    {
        if (!_windowDriver.IsModeBActive) return;

        var wins = _windowDriver.GetHudWindowBadges();
        if (wins.Count == 0) return;

        using var fTag = new Font("Consolas", 8.5f, FontStyle.Bold);
        foreach (var w in wins)
        {
            int lx = w.ScreenX - h.MonitorLeft;
            int ly = w.ScreenY - h.MonitorTop;
            if (lx + w.Width < 0 || lx > h.ScreenWidth || ly + w.Height < 0 || ly > h.ScreenHeight) continue;

            Color frameCol = w.IsUipi
                ? Color.FromArgb(220, 240, 80, 255)
                : (!w.Movable
                    ? Color.FromArgb(230, 255, 70, 70)
                    : (w.IsDragging ? Color.FromArgb(230, 255, 200, 60) : Color.FromArgb(150, 70, 235, 160)));

            using var pen = new Pen(frameCol, w.Movable ? 1.5f : 2.5f) { DashStyle = DashStyle.Dash };
            g.DrawRectangle(pen, Math.Clamp(lx, 0, h.ScreenWidth - 2), Math.Clamp(ly, 0, h.ScreenHeight - 2),
                Math.Min(w.Width, h.ScreenWidth), Math.Min(w.Height, h.ScreenHeight));

            string state = w.IsUipi ? "UIPI" : (!w.Movable ? "FROZEN!" : (w.IsDragging ? "DRAG" : "OK"));
            string text = $"{w.ProcessName} | x={w.ScreenX} virt={w.VirtualX:F0} [{state}]";
            var sz = g.MeasureString(text, fTag);
            float bx = Math.Clamp(lx + 6, 4, h.ScreenWidth - sz.Width - 14);
            float by = Math.Clamp(ly + 6, 120, h.ScreenHeight - 36);
            var tagRect = new RectangleF(bx, by, sz.Width + 10, sz.Height + 4);

            using var bg = new SolidBrush(Color.FromArgb(215, 18, 22, 30));
            using var bdr = new Pen(frameCol, 1.2f);
            using var br = new SolidBrush(frameCol);
            FillRoundedRect(g, bg, bdr, tagRect, 5);
            g.DrawString(text, fTag, br, bx + 5, by + 2);
        }
    }

    private void DrawCursorAndRipples(Graphics g, DesktopHandles h, long nowTick)
    {
        // Expanding click / wheel ripples
        using var fRip = new Font("Consolas", 8.5f, FontStyle.Bold);
        foreach (var r in _activeRipples)
        {
            float age = Math.Clamp((nowTick - r.CreatedTick) / 750f, 0f, 1f);
            int alpha = (int)((1f - age) * 235);
            if (alpha <= 5) continue;

            float cx = r.X - h.MonitorLeft;
            float cy = r.Y - h.MonitorTop;
            float rad = 10f + age * 34f;
            using var pen = new Pen(Color.FromArgb(alpha, r.Color), 2.2f);
            g.DrawEllipse(pen, cx - rad, cy - rad, rad * 2, rad * 2);

            using var br = new SolidBrush(Color.FromArgb(alpha, r.Color));
            g.DrawString(r.Label, fRip, br, cx + 14, cy - 18 - age * 14);
        }

        // Live cursor pill (coords + modifiers + mouse buttons + last wheel decision)
        if (!Win32.GetCursorPos(out var pt)) return;
        float mx = pt.X - h.MonitorLeft;
        float my = pt.Y - h.MonitorTop;

        bool alt = (Win32.GetAsyncKeyState(Win32.VK_MENU) & 0x8000) != 0;
        bool ctrl = (Win32.GetAsyncKeyState(Win32.VK_CONTROL) & 0x8000) != 0;
        bool shift = (Win32.GetAsyncKeyState(Win32.VK_SHIFT) & 0x8000) != 0;

        string mods = (alt ? "[Alt]" : "") + (ctrl ? "[Ctrl]" : "") + (shift ? "[Shift]" : "");
        string btns = (_lmbDown ? "[LMB]" : "") + (_rmbDown ? "[RMB]" : "");

        bool recentWheel = nowTick - Volatile.Read(ref _lastWheelTick) <= 1100;
        string wheelTxt = recentWheel
            ? $" {(_lastWheelDelta > 0 ? "▲UP" : "▼DN")} {_lastWheelDecision}"
            : string.Empty;

        string pillText = $"({pt.X},{pt.Y}) {mods}{btns}{wheelTxt}".Trim();

        // Subtle cursor crosshair ring
        Color ringCol = _lmbDown
            ? Color.FromArgb(230, 60, 240, 150)
            : (_rmbDown ? Color.FromArgb(230, 255, 120, 220) : Color.FromArgb(180, 100, 215, 255));
        using (var rPen = new Pen(ringCol, 1.8f))
        {
            g.DrawEllipse(rPen, mx - 11, my - 11, 22, 22);
        }

        using var fPill = new Font("Consolas", 8.8f, FontStyle.Bold);
        var sz = g.MeasureString(pillText, fPill);
        float px = mx + 18;
        float py = my + 18;
        if (px + sz.Width + 14 > h.ScreenWidth) px = mx - sz.Width - 26;
        if (py + sz.Height + 10 > h.ScreenHeight) py = my - sz.Height - 22;

        var pillRect = new RectangleF(px, py, sz.Width + 12, sz.Height + 6);
        Color accent = recentWheel
            ? (_lastWheelIntercepted ? Color.FromArgb(0, 220, 255) : Color.FromArgb(255, 195, 60))
            : ringCol;

        using var bg = new SolidBrush(Color.FromArgb(215, 14, 18, 26));
        using var bdr = new Pen(accent, 1.3f);
        using var brText = new SolidBrush(accent);
        FillRoundedRect(g, bg, bdr, pillRect, 6);
        g.DrawString(pillText, fPill, brText, px + 6, py + 3);
    }

    private static void FillRoundedRect(Graphics g, Brush fill, Pen border, RectangleF rect, float radius)
    {
        using var path = new GraphicsPath();
        float d = radius * 2;
        path.AddArc(rect.X, rect.Y, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        g.FillPath(fill, path);
        g.DrawPath(border, path);
    }

    private static void PresentLayeredBitmap(IntPtr hwnd, Bitmap bmp, int screenLeft, int screenTop)
    {
        IntPtr screenDc = Win32.GetDC(IntPtr.Zero);
        IntPtr memDc = Win32.CreateCompatibleDC(screenDc);
        IntPtr hBitmap = IntPtr.Zero;
        IntPtr oldBitmap = IntPtr.Zero;
        try
        {
            hBitmap = bmp.GetHbitmap(Color.FromArgb(0));
            oldBitmap = Win32.SelectObject(memDc, hBitmap);

            var size = new Win32.SIZE_WIN32 { cx = bmp.Width, cy = bmp.Height };
            var ptSrc = new Win32.POINT(0, 0);
            var ptDst = new Win32.POINT(screenLeft, screenTop);
            var blend = new Win32.BLENDFUNCTION
            {
                BlendOp = Win32.AC_SRC_OVER,
                BlendFlags = 0,
                SourceConstantAlpha = 255,
                AlphaFormat = Win32.AC_SRC_ALPHA
            };
            Win32.UpdateLayeredWindow(hwnd, screenDc, ref ptDst, ref size, memDc, ref ptSrc, 0, ref blend, Win32.ULW_ALPHA);
        }
        finally
        {
            if (oldBitmap != IntPtr.Zero) Win32.SelectObject(memDc, oldBitmap);
            if (hBitmap != IntPtr.Zero) Win32.DeleteObject(hBitmap);
            Win32.DeleteDC(memDc);
            Win32.ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _enabled = false;
        _renderTimer.Stop();
        _renderTimer.Dispose();
        _window?.Dispose();
        _window = null;
    }
}
