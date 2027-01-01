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
    private sealed record WheelSnapshot(long Tick, int Delta, string Decision, bool Intercepted);

    private readonly AppSettings _settings;
    private readonly VirtualSpaceEngine _engine;
    private readonly DesktopIconDriver _driver;
    private readonly WindowManagerDriver _windowDriver;
    private readonly SleepDetector _sleepDetector;

    private HudNativeWindow? _window;
    // Persistent 32bpp DIB section avoids 450MB-1GB/s per-frame GetHbitmap() full-screen copies.
    private IntPtr _dibDc;
    private IntPtr _dibBitmap;
    private IntPtr _dibOldObj;
    private IntPtr _dibBits;
    private Bitmap? _backBuffer;
    private int _bufW;
    private int _bufH;
    private readonly System.Windows.Forms.Timer _renderTimer;
    private readonly ConcurrentQueue<ClickRipple> _ripples = new();
    private int _queuedRippleCount;
    private readonly List<ClickRipple> _activeRipples = new();

    // Cached GDI+ resources (0 per-frame Font/Brush/Pen allocations)
    private readonly Font _fontBold = new("Consolas", 10.5f, FontStyle.Bold);
    private readonly Font _fontReg = new("Consolas", 9.2f, FontStyle.Regular);
    private readonly Font _fontHdr = new("Consolas", 8.8f, FontStyle.Bold);
    private readonly Font _fontLine = new("Consolas", 8.4f, FontStyle.Regular);
    private readonly Font _fontTag = new("Consolas", 8.5f, FontStyle.Bold);
    private readonly SolidBrush _brushBgDark = new(Color.FromArgb(208, 14, 18, 26));
    private readonly SolidBrush _brushBgTicker = new(Color.FromArgb(195, 14, 18, 26));
    private readonly SolidBrush _brushBgTag = new(Color.FromArgb(215, 18, 22, 30));
    private readonly SolidBrush _brushCyan = new(Color.FromArgb(110, 225, 255));
    private readonly SolidBrush _brushRed = new(Color.FromArgb(255, 95, 95));
    private readonly SolidBrush _brushWhite = new(Color.FromArgb(242, 246, 252));
    private readonly SolidBrush _brushSub = new(Color.FromArgb(190, 204, 222));
    private readonly SolidBrush _brushHdr = new(Color.FromArgb(165, 185, 210));
    private readonly SolidBrush _brushLogNormal = new(Color.FromArgb(220, 230, 242));
    private readonly SolidBrush _brushLogErr = new(Color.FromArgb(255, 110, 110));
    private readonly SolidBrush _brushLogSleep = new(Color.FromArgb(255, 215, 90));
    private readonly SolidBrush _brushLogModeB = new(Color.FromArgb(100, 240, 175));
    private readonly SolidBrush _brushLogWheel = new(Color.FromArgb(110, 215, 255));
    private readonly Pen _penBorderRec = new(Color.FromArgb(235, 255, 75, 75), 1.5f);
    private readonly Pen _penBorderCyan = new(Color.FromArgb(170, 80, 200, 255), 1.5f);
    private readonly Pen _penBorderTicker = new(Color.FromArgb(120, 255, 255, 255), 1f);

    private volatile bool _enabled;
    private volatile bool _disposed;
    private volatile bool _lmbDown;
    private volatile bool _rmbDown;
    private WheelSnapshot? _lastWheelSnapshot;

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
        long now = Environment.TickCount64;
        Volatile.Write(ref _lastWheelSnapshot, new WheelSnapshot(now, delta, decision, intercepted));
        string arrow = delta > 0 ? "▲" : "▼";
        Color col = intercepted ? Color.FromArgb(0, 220, 255) : Color.FromArgb(255, 190, 50);
        EnqueueRipple(new ClickRipple(x, y, $"{arrow}{delta}", col, now));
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
        EnqueueRipple(new ClickRipple(x, y, lbl, col, Environment.TickCount64));
    }

    private void EnqueueRipple(ClickRipple r)
    {
        _ripples.Enqueue(r);
        if (Interlocked.Increment(ref _queuedRippleCount) > 64 && _ripples.TryDequeue(out _))
        {
            Interlocked.Decrement(ref _queuedRippleCount);
        }
    }

    private bool EnsurePersistentSurface(int w, int height)
    {
        if (_backBuffer != null && _dibDc != IntPtr.Zero && _bufW == w && _bufH == height) return true;
        ReleasePersistentSurface();

        IntPtr screenDc = Win32.GetDC(IntPtr.Zero);
        try
        {
            _dibDc = Win32.CreateCompatibleDC(screenDc);
            var bmi = new Win32.BITMAPINFO();
            bmi.bmiHeader.biSize = (uint)Marshal.SizeOf<Win32.BITMAPINFOHEADER>();
            bmi.bmiHeader.biWidth = w;
            bmi.bmiHeader.biHeight = -height; // Top-down DIB matches GDI+ Bitmap scan0 orientation
            bmi.bmiHeader.biPlanes = 1;
            bmi.bmiHeader.biBitCount = 32;
            _dibBitmap = Win32.CreateDIBSection(_dibDc, ref bmi, 0, out _dibBits, IntPtr.Zero, 0);
            if (_dibDc == IntPtr.Zero || _dibBitmap == IntPtr.Zero || _dibBits == IntPtr.Zero)
            {
                ReleasePersistentSurface();
                return false;
            }
            _dibOldObj = Win32.SelectObject(_dibDc, _dibBitmap);
            _backBuffer = new Bitmap(w, height, w * 4, PixelFormat.Format32bppPArgb, _dibBits);
            _bufW = w;
            _bufH = height;
            return true;
        }
        finally
        {
            Win32.ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private void ReleasePersistentSurface()
    {
        _backBuffer?.Dispose();
        _backBuffer = null;
        if (_dibDc != IntPtr.Zero)
        {
            if (_dibOldObj != IntPtr.Zero) { Win32.SelectObject(_dibDc, _dibOldObj); _dibOldObj = IntPtr.Zero; }
            if (_dibBitmap != IntPtr.Zero) { Win32.DeleteObject(_dibBitmap); _dibBitmap = IntPtr.Zero; }
            Win32.DeleteDC(_dibDc);
            _dibDc = IntPtr.Zero;
            _dibBits = IntPtr.Zero;
        }
        _bufW = 0;
        _bufH = 0;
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
            Interlocked.Decrement(ref _queuedRippleCount);
            _activeRipples.Add(r);
        }
        _activeRipples.RemoveAll(r => nowTick - r.CreatedTick > 750);
        if (_activeRipples.Count > 64) _activeRipples.RemoveRange(0, _activeRipples.Count - 64);

        if (!EnsurePersistentSurface(w, height) || _backBuffer == null) return;

        using (var g = Graphics.FromImage(_backBuffer))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.Clear(Color.Transparent);

            DrawTopLeftTelemetry(g, h);
            DrawTopRightEventTicker(g, w);
            DrawModeBWindowBadges(g, h);
            DrawCursorAndRipples(g, h, nowTick);
        }

        PresentPersistentSurface(_window.Handle, h.MonitorLeft, h.MonitorTop);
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

        float boxW = Math.Min(650f, Math.Max(320f, h.ScreenWidth * 0.48f));
        var rect = new RectangleF(14, 14, boxW, 102);
        FillRoundedRect(g, _brushBgDark, DebugLogger.IsRecording ? _penBorderRec : _penBorderCyan, rect, 10);

        g.DrawString(line1, _fontBold, DebugLogger.IsRecording ? _brushRed : _brushCyan, rect.X + 12, rect.Y + 9);
        g.DrawString(line2, _fontReg, _brushWhite, rect.X + 12, rect.Y + 32);
        g.DrawString(line3, _fontReg, _brushSub, rect.X + 12, rect.Y + 53);
        g.DrawString(line4, _fontReg, _sleepDetector.IsSleeping ? _brushRed : _brushSub, rect.X + 12, rect.Y + 74);
    }

    private void DrawTopRightEventTicker(Graphics g, int screenW)
    {
        var lines = DebugLogger.GetRecentLines(7);
        int take = lines.Length;
        if (take <= 0) return;

        float boxW = Math.Min(590f, Math.Max(280f, screenW * 0.45f));
        float boxH = 26 + take * 18;
        var rect = new RectangleF(screenW - boxW - 14, 14, boxW, boxH);

        FillRoundedRect(g, _brushBgTicker, _penBorderTicker, rect, 10);
        g.DrawString("LIVE EVENT LOG (matches .md timestamps)", _fontHdr, _brushHdr, rect.X + 10, rect.Y + 6);

        float y = rect.Y + 24;
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i].TrimEnd('\r');
            if (line.Length > 84) line = line[..84] + "...";

            Brush br = _brushLogNormal;
            if (line.Contains("STUTTER") || line.Contains("fallback") || line.Contains("failed") || line.Contains("error", StringComparison.OrdinalIgnoreCase))
                br = _brushLogErr;
            else if (line.Contains("[Sleep]"))
                br = _brushLogSleep;
            else if (line.Contains("[ModeB]") || line.Contains("[Indicator]"))
                br = _brushLogModeB;
            else if (line.Contains("[Wheel]") || line.Contains("[Drop]"))
                br = _brushLogWheel;

            g.DrawString(line, _fontLine, br, rect.X + 10, y);
            y += 18;
        }
    }

    private void DrawModeBWindowBadges(Graphics g, DesktopHandles h)
    {
        if (!_windowDriver.IsModeBActive) return;

        var wins = _windowDriver.GetHudWindowBadges();
        if (wins.Count == 0) return;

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

            // Draw at actual screen-relative coordinates so GDI+ clips naturally when window overhangs left/top edge.
            using var pen = new Pen(frameCol, w.Movable ? 1.5f : 2.5f) { DashStyle = DashStyle.Dash };
            g.DrawRectangle(pen, lx, ly, w.Width, w.Height);

            string state = w.IsUipi ? "UIPI" : (!w.Movable ? "FROZEN!" : (w.IsDragging ? "DRAG" : "OK"));
            string text = $"{w.ProcessName} | x={w.ScreenX} virt={w.VirtualX:F0} [{state}]";
            var sz = g.MeasureString(text, _fontTag);
            float bx = Math.Clamp(lx + 6, 4, h.ScreenWidth - sz.Width - 14);
            float by = Math.Clamp(ly + 6, 120, h.ScreenHeight - 36);
            var tagRect = new RectangleF(bx, by, sz.Width + 10, sz.Height + 4);

            using var bdr = new Pen(frameCol, 1.2f);
            using var br = new SolidBrush(frameCol);
            FillRoundedRect(g, _brushBgTag, bdr, tagRect, 5);
            g.DrawString(text, _fontTag, br, bx + 5, by + 2);
        }
    }

    private void DrawCursorAndRipples(Graphics g, DesktopHandles h, long nowTick)
    {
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
            g.DrawString(r.Label, _fontTag, br, cx + 14, cy - 18 - age * 14);
        }

        if (!Win32.GetCursorPos(out var pt)) return;
        float mx = pt.X - h.MonitorLeft;
        float my = pt.Y - h.MonitorTop;

        bool alt = (Win32.GetAsyncKeyState(Win32.VK_MENU) & 0x8000) != 0;
        bool ctrl = (Win32.GetAsyncKeyState(Win32.VK_CONTROL) & 0x8000) != 0;
        bool shift = (Win32.GetAsyncKeyState(Win32.VK_SHIFT) & 0x8000) != 0;

        string mods = (alt ? "[Alt]" : "") + (ctrl ? "[Ctrl]" : "") + (shift ? "[Shift]" : "");
        string btns = (_lmbDown ? "[LMB]" : "") + (_rmbDown ? "[RMB]" : "");

        var ws = Volatile.Read(ref _lastWheelSnapshot);
        bool recentWheel = ws != null && nowTick - ws.Tick <= 1100;
        string wheelTxt = recentWheel
            ? $" {(ws!.Delta > 0 ? "▲UP" : "▼DN")} {ws.Decision}"
            : string.Empty;

        string pillText = $"({pt.X},{pt.Y}) {mods}{btns}{wheelTxt}".Trim();

        Color ringCol = _lmbDown
            ? Color.FromArgb(230, 60, 240, 150)
            : (_rmbDown ? Color.FromArgb(230, 255, 120, 220) : Color.FromArgb(180, 100, 215, 255));
        using (var rPen = new Pen(ringCol, 1.8f))
        {
            g.DrawEllipse(rPen, mx - 11, my - 11, 22, 22);
        }

        var sz = g.MeasureString(pillText, _fontHdr);
        float px = mx + 18;
        float py = my + 18;
        if (px + sz.Width + 14 > h.ScreenWidth) px = mx - sz.Width - 26;
        if (py + sz.Height + 10 > h.ScreenHeight) py = my - sz.Height - 22;

        var pillRect = new RectangleF(px, py, sz.Width + 12, sz.Height + 6);
        Color accent = recentWheel
            ? (ws!.Intercepted ? Color.FromArgb(0, 220, 255) : Color.FromArgb(255, 195, 60))
            : ringCol;

        using var bdr = new Pen(accent, 1.3f);
        using var brText = new SolidBrush(accent);
        FillRoundedRect(g, _brushBgTag, bdr, pillRect, 6);
        g.DrawString(pillText, _fontHdr, brText, px + 6, py + 3);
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

    private void PresentPersistentSurface(IntPtr hwnd, int screenLeft, int screenTop)
    {
        if (_dibDc == IntPtr.Zero) return;
        IntPtr screenDc = Win32.GetDC(IntPtr.Zero);
        try
        {
            var size = new Win32.SIZE_WIN32 { cx = _bufW, cy = _bufH };
            var ptSrc = new Win32.POINT(0, 0);
            var ptDst = new Win32.POINT(screenLeft, screenTop);
            var blend = new Win32.BLENDFUNCTION
            {
                BlendOp = Win32.AC_SRC_OVER,
                BlendFlags = 0,
                SourceConstantAlpha = 255,
                AlphaFormat = Win32.AC_SRC_ALPHA
            };
            Win32.UpdateLayeredWindow(hwnd, screenDc, ref ptDst, ref size, _dibDc, ref ptSrc, 0, ref blend, Win32.ULW_ALPHA);
        }
        finally
        {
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
        ReleasePersistentSurface();
        _window?.Dispose();
        _window = null;
        _fontBold.Dispose();
        _fontReg.Dispose();
        _fontHdr.Dispose();
        _fontLine.Dispose();
        _fontTag.Dispose();
        _brushBgDark.Dispose();
        _brushBgTicker.Dispose();
        _brushBgTag.Dispose();
        _brushCyan.Dispose();
        _brushRed.Dispose();
        _brushWhite.Dispose();
        _brushSub.Dispose();
        _brushHdr.Dispose();
        _brushLogNormal.Dispose();
        _brushLogErr.Dispose();
        _brushLogSleep.Dispose();
        _brushLogModeB.Dispose();
        _brushLogWheel.Dispose();
        _penBorderRec.Dispose();
        _penBorderCyan.Dispose();
        _penBorderTicker.Dispose();
    }
}
