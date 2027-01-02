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
    AsyncSWP = 0,  // Async per-window SetWindowPos(SWP_ASYNCWINDOWPOS) — posts messages into target queue; heavy apps (Word/Chromium) can backlog and replay in slow motion
    DeferSync = 1  // Atomic BeginDeferWindowPos/EndDeferWindowPos on dedicated worker: sync latest-wins (zero backlog) + SWP_NOREDRAW mid-flight (~3-5x cheaper) + final redraw on settle (Default, Recommended)
}

public enum IndicatorJumpGesture
{
    DoubleClick = 0, // Default: double-click bottom indicator bar to glide-jump / double-click center to return to origin
    SingleClick = 1  // Single-click bottom indicator bar to glide-jump
}

public sealed class AppSettings
{
    public bool Enabled { get; set; } = true;
    public WorkMode WorkMode { get; set; } = WorkMode.ModeB_Ultrawide; // default = developer-recommended full-window ultrawide mode
    public WindowMoveMode WindowMoveMode { get; set; } = WindowMoveMode.DeferSync;
    public bool SkipOffscreenWindowsDuringScroll { get; set; } = true;
    public int WindowSyncHzLimit { get; set; } = 0; // 0 = Auto: windows follow display refresh rate (up to 320Hz on 320Hz panels); 240/320 etc. = exact manual window submit Hz. Icons always render at full display refresh.
    public int ScreenMultiplier { get; set; } = 4; // 2..10 (default = developer-recommended)
    public BoundaryMode BoundaryMode { get; set; } = BoundaryMode.WrapAround;
    public bool InvertScroll { get; set; } = false;
    public double StepPixelsPerNotch { get; set; } = 170.0;  // default = developer-recommended (one wheel notch moves 170px)
    public double SmoothnessStiffness { get; set; } = 10.5; // Natural spring angular frequency ω (higher = snappier; default = developer-recommended)
    public double DampingRatio { get; set; } = 1.08;        // ζ: ~1.0 slight-critically damped glide (default = developer-recommended)
    public ScrollModifierKey GlobalModifierKey { get; set; } = ScrollModifierKey.Alt;

    // Stage 3: Bottom spirit-level indicator, taskbar-edge hotzone & smart auto-sleep
    public bool EnableBottomIndicator { get; set; } = true;
    public IndicatorJumpGesture IndicatorJumpGesture { get; set; } = IndicatorJumpGesture.DoubleClick;
    public int IndicatorFadeDelayMs { get; set; } = 1200; // 600..3500ms
    public int BottomHotzoneLogicalPx { get; set; } = 6;  // 4..16px logical (scaled by Per-Monitor V2 DPI)
    public bool EnableAutoSleep { get; set; } = true;     // Auto-sleep on maximized focus / fullscreen game or video

    // Stage 4: Global mode-switch hotkey (empty by default per spec)
    public string ModeSwitchHotkey { get; set; } = string.Empty;

    // Desktop shortcuts: empty string / None disables the hotkey cleanly
    public string QuickSearchHotkey { get; set; } = "Ctrl+Space";
    public bool EnableSlashQuickSearch { get; set; } = true;
    public ScrollModifierKey ScreenJumpModifierKey { get; set; } = ScrollModifierKey.Alt;
    public string ScreenStepLeftHotkey { get; set; } = "Left";
    public string ScreenStepRightHotkey { get; set; } = "Right";

    // UI language: "zh" (Chinese, default) or "en" (English)
    public string UiLanguage { get; set; } = "zh";

    // Desktop canvas icon size override in physical px (0 = follow native Explorer size)
    public int DesktopIconSizePx { get; set; } = 0;

    // Stage 4: Full bottom indicator customization — defaults = developer-recommended look
    public string IndicatorColorHex { get; set; } = "#FB7185";
    public string IndicatorCenterColorHex { get; set; } = "#FFF1F2";
    public double IndicatorBeamWidthPercent { get; set; } = 3.0;   // 2.0..22.0 (% of track width)
    public int IndicatorGlowHeightDp { get; set; } = 140;          // 28..140 logical px
    public int IndicatorBottomLiftDp { get; set; } = 0;            // 0..24 logical px above taskbar
    public double IndicatorSideMarginPercent { get; set; } = 0.0;  // 0..30 (% per side)
    public double IndicatorIntensity { get; set; } = 1.85;         // 0.35..1.85
    public double IndicatorSoftness { get; set; } = 0.72;          // 0.45..2.0
    public double IndicatorGrainAmount { get; set; } = 0.12;       // 0.0..0.25
    public bool IndicatorShowHairline { get; set; } = true;
    public bool IndicatorShowCenterNotch { get; set; } = true;
    public bool IndicatorShowRulerTicks { get; set; } = true;
    public bool IndicatorEnableHoverReveal { get; set; } = true;

    // Screen-edge frosted glass + glow — defaults = developer-recommended look (even cyan-blue vertical light column)
    public bool EnableEdgeEffect { get; set; } = true;
    public string EdgeGlowColorHex { get; set; } = "#66CCFF";     // empty = follow bottom indicator color
    public int EdgeGlowWidthDp { get; set; } = 105;               // 80..320 logical px
    public double EdgeGlowStrength { get; set; } = 0.8;           // 0.2..2.0 beam strength scale
    public double EdgeGlowBlurStrength { get; set; } = 1.7;       // 0.45..2.0 spotlight softness (shares bottom optics)
    public double EdgeGlowBeamWidthPercent { get; set; } = 1.5;   // 1.5..20 % of edge length = spotlight width
    public bool EdgeGlowSpotFollowsLoop { get; set; } = false;    // false = spotlight stays fixed at vertical centre
    public bool EdgeGlowUniformVertical { get; set; } = true;     // true = even light column along the whole edge (no spotlight)
    public int EdgeGlowFadeInMs { get; set; } = 150;              // 100..2000 attack after a wheel notch
    public int EdgeGlowHoldMs { get; set; } = 120;                // 0..2500 stay lit after scrolling settles before fading
    public int EdgeGlowFadeOutMs { get; set; } = 350;             // 200..3000 release
    public double EdgeGlowGlassAlpha { get; set; } = 0.30;        // legacy (system-acrylic era), kept for old settings files

    public static string DataDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LooongWindow-UltraSmooth");

    private static string SettingsPath => Path.Combine(DataDirectory, "settings.json");

    public static void MigrateLegacyDataIfNeeded()
    {
        // Isolated data directory: never import or mutate other editions' layout/settings files.
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private static readonly object SaveLock = new();
    private static System.Threading.Timer? _saveTimer;
    private static AppSettings? _pendingSaveInstance;

    public static AppSettings Load()
    {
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
        defaults.SaveImmediate();
        return defaults;
    }

    /// <summary>
    /// Debounced (400ms) off-thread atomic save: safe to call from Slider.ValueChanged without disk storms.
    /// </summary>
    public void Save()
    {
        lock (SaveLock)
        {
            _pendingSaveInstance = this;
            _saveTimer ??= new System.Threading.Timer(_ => FlushPendingSave(), null, Timeout.Infinite, Timeout.Infinite);
            try { _saveTimer.Change(400, Timeout.Infinite); } catch (ObjectDisposedException) { }
        }
    }

    public static void FlushPendingSave()
    {
        AppSettings? inst;
        lock (SaveLock)
        {
            inst = _pendingSaveInstance;
            _pendingSaveInstance = null;
            try { _saveTimer?.Change(Timeout.Infinite, Timeout.Infinite); } catch (ObjectDisposedException) { }
        }
        inst?.SaveImmediate();
    }

    /// <summary>
    /// Immediate atomic write (.tmp -> File.Move) so power loss / hard kill never leaves half-written settings.json.
    /// </summary>
    public void SaveImmediate()
    {
        string? tmp = null;
        try
        {
            lock (SaveLock)
            {
                Clamp();
                Directory.CreateDirectory(DataDirectory);
                string json = JsonSerializer.Serialize(this, JsonOptions);
                tmp = SettingsPath + $".{Environment.ProcessId}.tmp";
                File.WriteAllText(tmp, json);
                File.Move(tmp, SettingsPath, overwrite: true);
                tmp = null;
            }
        }
        catch
        {
            if (tmp != null)
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }
    }

    public void Clamp()
    {
        ScreenMultiplier = Math.Clamp(ScreenMultiplier, 2, 10);
        StepPixelsPerNotch = Math.Clamp(StepPixelsPerNotch, 40.0, 1200.0);
        SmoothnessStiffness = Math.Clamp(SmoothnessStiffness, 6.0, 36.0);
        DampingRatio = Math.Clamp(DampingRatio, 0.45, 1.25);
        WindowSyncHzLimit = WindowSyncHzLimit switch { 60 => 60, 90 => 90, 120 => 120, 165 => 165, 240 => 240, 320 => 320, _ => 0 };
        IndicatorFadeDelayMs = Math.Clamp(IndicatorFadeDelayMs, 600, 3500);
        BottomHotzoneLogicalPx = Math.Clamp(BottomHotzoneLogicalPx, 4, 16);
        IndicatorBeamWidthPercent = Math.Clamp(IndicatorBeamWidthPercent, 2.0, 22.0);
        IndicatorGlowHeightDp = Math.Clamp(IndicatorGlowHeightDp, 28, 140);
        IndicatorBottomLiftDp = Math.Clamp(IndicatorBottomLiftDp, 0, 24);
        IndicatorSideMarginPercent = Math.Clamp(IndicatorSideMarginPercent, 0.0, 30.0);
        IndicatorIntensity = Math.Clamp(IndicatorIntensity, 0.35, 1.85);
        IndicatorSoftness = Math.Clamp(IndicatorSoftness, 0.45, 2.0);
        IndicatorGrainAmount = Math.Clamp(IndicatorGrainAmount, 0.0, 0.25);
        if (string.IsNullOrWhiteSpace(IndicatorColorHex)) IndicatorColorHex = "#FB7185";
        if (string.IsNullOrWhiteSpace(IndicatorCenterColorHex)) IndicatorCenterColorHex = "#FFF1F2";
        EdgeGlowWidthDp = Math.Clamp(EdgeGlowWidthDp, 80, 320);
        EdgeGlowStrength = Math.Clamp(EdgeGlowStrength, 0.2, 2.0);
        EdgeGlowBlurStrength = Math.Clamp(EdgeGlowBlurStrength, 0.45, 2.0);
        EdgeGlowBeamWidthPercent = Math.Clamp(EdgeGlowBeamWidthPercent, 1.5, 20.0);
        EdgeGlowFadeInMs = Math.Clamp(EdgeGlowFadeInMs, 100, 2000);
        EdgeGlowHoldMs = Math.Clamp(EdgeGlowHoldMs, 0, 2500);
        EdgeGlowFadeOutMs = Math.Clamp(EdgeGlowFadeOutMs, 200, 3000);
        EdgeGlowGlassAlpha = Math.Clamp(EdgeGlowGlassAlpha, 0.15, 0.9);
        EdgeGlowColorHex ??= string.Empty;
        ModeSwitchHotkey ??= string.Empty;
        QuickSearchHotkey ??= string.Empty;
        ScreenStepLeftHotkey ??= string.Empty;
        ScreenStepRightHotkey ??= string.Empty;
        if (DesktopIconSizePx != 0) DesktopIconSizePx = Math.Clamp(DesktopIconSizePx, 32, 144);
        if (!Enum.IsDefined(WorkMode)) WorkMode = WorkMode.ModeB_Ultrawide;
        if (!Enum.IsDefined(BoundaryMode)) BoundaryMode = BoundaryMode.WrapAround;
        if (!Enum.IsDefined(GlobalModifierKey)) GlobalModifierKey = ScrollModifierKey.Alt;
        if (!Enum.IsDefined(ScreenJumpModifierKey)) ScreenJumpModifierKey = ScrollModifierKey.Alt;
        if (!Enum.IsDefined(IndicatorJumpGesture)) IndicatorJumpGesture = IndicatorJumpGesture.DoubleClick;
        UiLanguage = string.Equals(UiLanguage, "en", StringComparison.OrdinalIgnoreCase) ? "en" : "zh";
    }
}
