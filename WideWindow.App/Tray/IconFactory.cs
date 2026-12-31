using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Reflection;
using Microsoft.Win32;
using WideWindow.Core;

namespace WideWindow.Tray;

public static class IconFactory
{
    private static readonly Lazy<Bitmap?> DarkLogo = new(() => LoadEmbeddedBitmap("WideWindow.Assets.logo_dark_strokes.png"));
    private static readonly Lazy<Bitmap?> LightLogo = new(() => LoadEmbeddedBitmap("WideWindow.Assets.logo_light_strokes.png"));

    public static Bitmap? LoadBrandBitmap(bool lightStrokes) => lightStrokes ? LightLogo.Value : DarkLogo.Value;

    public static Stream? OpenBrandPngStream(bool lightStrokes)
    {
        string name = lightStrokes
            ? "WideWindow.Assets.logo_light_strokes.png"
            : "WideWindow.Assets.logo_dark_strokes.png";
        return Assembly.GetExecutingAssembly().GetManifestResourceStream(name);
    }

    private static Bitmap? LoadEmbeddedBitmap(string resourceName)
    {
        try
        {
            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName);
            if (stream == null) return null;
            using var temp = new Bitmap(stream);
            return new Bitmap(temp);
        }
        catch
        {
            return null;
        }
    }

    public static bool IsTaskbarLightTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", writable: false);
            var val = key?.GetValue("SystemUsesLightTheme");
            return val is int i && i == 1;
        }
        catch
        {
            return false;
        }
    }

    public static bool IsAppsLightTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", writable: false);
            var val = key?.GetValue("AppsUseLightTheme");
            return val is int i && i == 1;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Creates an adaptive monochrome tray icon using the user's custom logo:
    /// - Automatically flips between crisp dark ink (light taskbar) and crisp white ink (dark taskbar).
    /// - Subtle status badge dot: cyan/blue solid = Mode B, hollow ring = Mode A, dimmed = Sleep/Paused.
    /// </summary>
    public static Icon CreateTrayIcon(WorkMode mode, bool isActive, bool lightTaskbar)
    {
        const int size = 32;
        using var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.Clear(Color.Transparent);

        var logo = lightTaskbar ? DarkLogo.Value : LightLogo.Value;
        if (logo != null)
        {
            float opacity = isActive ? 1.0f : 0.45f;
            var cm = new ColorMatrix { Matrix33 = opacity };
            using var attrs = new ImageAttributes();
            attrs.SetColorMatrix(cm, ColorMatrixFlag.Default, ColorAdjustType.Bitmap);
            g.DrawImage(logo, new Rectangle(0, 0, size, size), 0, 0, logo.Width, logo.Height, GraphicsUnit.Pixel, attrs);
        }

        // Subtle corner state dot so Mode A / Mode B / Sleep are distinguishable at a glance
        if (isActive && mode == WorkMode.ModeB_Ultrawide)
        {
            Color accent = lightTaskbar ? Color.FromArgb(255, 0, 120, 212) : Color.FromArgb(255, 86, 218, 255);
            using var dotBrush = new SolidBrush(accent);
            g.FillEllipse(dotBrush, 23f, 2f, 7f, 7f);
        }
        else if (isActive)
        {
            Color ringColor = lightTaskbar ? Color.FromArgb(220, 24, 24, 28) : Color.FromArgb(220, 245, 248, 255);
            using var ringPen = new Pen(ringColor, 1.8f);
            g.DrawEllipse(ringPen, 23.5f, 2.5f, 6f, 6f);
        }

        IntPtr hIcon = bmp.GetHicon();
        try
        {
            return (Icon)Icon.FromHandle(hIcon).Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);
}
