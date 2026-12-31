using System.Text.Json;

namespace WideWindow.Core;

public enum BoundaryMode
{
    WrapAround = 0,
    Bounded = 1
}

public enum ScrollModifierKey
{
    None = 0,
    Alt = 1,
    Ctrl = 2,
    Shift = 3
}

public enum WorkMode
{
    ModeA_IconsOnly = 0,
    ModeB_Ultrawide = 1
}

public enum WindowMoveMode
{
    AsyncSWP = 0,  // Async per-window SetWindowPos(SWP_ASYNCWINDOWPOS) — may queue backlog inside Chromium threads
    DeferSync = 1  // Atomic BeginDeferWindowPos/EndDeferWindowPos on dedicated worker thread — zero backlog, exact same damping & zero inter-window jitter (Recommended)
}

public enum IndicatorJumpGesture
{
    DoubleClick = 0, // Default: double-click bottom indicator bar to glide-jump / double-click center to return to origin
    SingleClick = 1  // Single-click bottom indicator bar to glide-jump
}

public sealed class AppSettings
{
    public bool Enabled { get; set; } = true;
    public WorkMode WorkMode { get; set; } = WorkMode.ModeA_IconsOnly;
    public WindowMoveMode WindowMoveMode { get; set; } = WindowMoveMode.DeferSync;
    public bool SkipOffscreenWindowsDuringScroll { get; set; } = true;
    public int WindowSyncHzLimit { get; set; } = 0; // 0 = Smart Auto-Silky (1:1 VSync for <=3 windows, 160Hz integer divisor for 4+); or manual 165 / 120 / 60
    public int ScreenMultiplier { get; set; } = 3; // 2..10
    public BoundaryMode BoundaryMode { get; set; } = BoundaryMode.WrapAround;
    public bool InvertScroll { get; set; } = false;
    public double StepPixelsPerNotch { get; set; } = 280.0;
    public double SmoothnessStiffness { get; set; } = 16.5; // Natural spring angular frequency ω (higher = snappier)
    public double DampingRatio { get; set; } = 0.78;        // ζ: <1.0 gives soft Q-elastic overshoot (0.65..1.0)
    public ScrollModifierKey GlobalModifierKey { get; set; } = ScrollModifierKey.Alt;

    // Stage 3: Bottom spirit-level indicator, taskbar-edge hotzone & smart auto-sleep
    public bool EnableBottomIndicator { get; set; } = true;
    public IndicatorJumpGesture IndicatorJumpGesture { get; set; } = IndicatorJumpGesture.DoubleClick;
    public int IndicatorFadeDelayMs { get; set; } = 1200; // 600..3500ms
    public int BottomHotzoneLogicalPx { get; set; } = 6;  // 4..16px logical (scaled by Per-Monitor V2 DPI)
    public bool EnableAutoSleep { get; set; } = true;     // Auto-sleep on maximized focus / fullscreen game or video

    // Stage 4: Global mode-switch hotkey (empty by default per spec)
    public string ModeSwitchHotkey { get; set; } = string.Empty;

    // Stage 4: Full bottom indicator customization (color, size, length, optical glow)
    public string IndicatorColorHex { get; set; } = "#66CCFF";
    public string IndicatorCenterColorHex { get; set; } = "#EEF9FF";
    public double IndicatorBeamWidthPercent { get; set; } = 4.0;   // 2.0..22.0 (% of track width)
    public int IndicatorGlowHeightDp { get; set; } = 76;           // 28..140 logical px
    public int IndicatorBottomLiftDp { get; set; } = 4;            // 0..24 logical px above taskbar
    public double IndicatorSideMarginPercent { get; set; } = 0.0;  // 0..30 (% per side)
    public double IndicatorIntensity { get; set; } = 1.0;          // 0.35..1.85
    public double IndicatorSoftness { get; set; } = 1.0;           // 0.45..2.0
    public double IndicatorGrainAmount { get; set; } = 0.095;      // 0.0..0.25
    public bool IndicatorShowHairline { get; set; } = true;
    public bool IndicatorShowCenterNotch { get; set; } = true;
    public bool IndicatorEnableHoverReveal { get; set; } = true;

    public static string DataDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LooongWindow");

    private static string LegacyDataDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WideWindow");

    private static string SettingsPath => Path.Combine(DataDirectory, "settings.json");

    private static void MigrateLegacyDataIfNeeded()
    {
        try
        {
            if (Directory.Exists(DataDirectory) || !Directory.Exists(LegacyDataDirectory)) return;
            Directory.CreateDirectory(DataDirectory);
            foreach (var name in new[] { "settings.json", "virtual_layout.json", "original_layout_backup.json" })
            {
                string src = Path.Combine(LegacyDataDirectory, name);
                string dst = Path.Combine(DataDirectory, name);
                if (File.Exists(src) && !File.Exists(dst)) File.Copy(src, dst, overwrite: false);
            }
        }
        catch { }
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    public static AppSettings Load()
    {
        MigrateLegacyDataIfNeeded();
        try
        {
            if (File.Exists(SettingsPath))
            {
                var json = File.ReadAllText(SettingsPath);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
                if (loaded != null)
                {
                    loaded.Clamp();
                    return loaded;
                }
            }
        }
        catch
        {
            // Fallback to defaults on corrupt config
        }

        var defaults = new AppSettings();
        defaults.Save();
        return defaults;
    }

    public void Save()
    {
        try
        {
            Clamp();
            Directory.CreateDirectory(DataDirectory);
            var json = JsonSerializer.Serialize(this, JsonOptions);
            File.WriteAllText(SettingsPath, json);
        }
        catch
        {
            // Ignore transient IO failures
        }
    }

    public void Clamp()
    {
        ScreenMultiplier = Math.Clamp(ScreenMultiplier, 2, 10);
        StepPixelsPerNotch = Math.Clamp(StepPixelsPerNotch, 40.0, 1200.0);
        SmoothnessStiffness = Math.Clamp(SmoothnessStiffness, 6.0, 36.0);
        DampingRatio = Math.Clamp(DampingRatio, 0.45, 1.25);
        WindowSyncHzLimit = WindowSyncHzLimit switch { 60 => 60, 120 => 120, 165 => 165, _ => 0 };
        IndicatorFadeDelayMs = Math.Clamp(IndicatorFadeDelayMs, 600, 3500);
        BottomHotzoneLogicalPx = Math.Clamp(BottomHotzoneLogicalPx, 4, 16);
        IndicatorBeamWidthPercent = Math.Clamp(IndicatorBeamWidthPercent, 2.0, 22.0);
        IndicatorGlowHeightDp = Math.Clamp(IndicatorGlowHeightDp, 28, 140);
        IndicatorBottomLiftDp = Math.Clamp(IndicatorBottomLiftDp, 0, 24);
        IndicatorSideMarginPercent = Math.Clamp(IndicatorSideMarginPercent, 0.0, 30.0);
        IndicatorIntensity = Math.Clamp(IndicatorIntensity, 0.35, 1.85);
        IndicatorSoftness = Math.Clamp(IndicatorSoftness, 0.45, 2.0);
        IndicatorGrainAmount = Math.Clamp(IndicatorGrainAmount, 0.0, 0.25);
        if (string.IsNullOrWhiteSpace(IndicatorColorHex)) IndicatorColorHex = "#66CCFF";
        if (string.IsNullOrWhiteSpace(IndicatorCenterColorHex)) IndicatorCenterColorHex = "#EEF9FF";
        ModeSwitchHotkey ??= string.Empty;
    }
}
