using System.Text.RegularExpressions;

namespace WideWindow.Core;

/// <summary>
/// UI language manager (Chinese / English).
/// All source strings in code stay Chinese; when Current == "en", T() translates UI text
/// via exact dictionary lookup first, then regex patterns for interpolated strings.
/// </summary>
public static class Loc
{
    public static string Current { get; private set; } = "zh";
    public static bool IsEnglish => Current == "en";

    public static event Action? LanguageChanged;

    public static void Initialize(string? language)
    {
        Current = string.Equals(language, "en", StringComparison.OrdinalIgnoreCase) ? "en" : "zh";
    }

    public static void SetLanguage(string language)
    {
        string next = string.Equals(language, "en", StringComparison.OrdinalIgnoreCase) ? "en" : "zh";
        if (Current == next) return;
        Current = next;
        try { LanguageChanged?.Invoke(); } catch { }
    }

    public static string T(string? text)
    {
        if (string.IsNullOrEmpty(text) || !IsEnglish) return text ?? string.Empty;
        if (!ContainsCjk(text)) return text;

        if (ZhToEn.TryGetValue(text, out string? en)) return en;
        string trimmed = text.Trim();
        if (!ReferenceEquals(trimmed, text) && ZhToEn.TryGetValue(trimmed, out en)) return en;

        foreach (var (rx, eval) in DynamicRules)
        {
            var m = rx.Match(text);
            if (m.Success) return eval(m);
        }

        return text;
    }

    private static bool ContainsCjk(string s)
    {
        foreach (char c in s)
        {
            if (c >= 0x4E00 && c <= 0x9FFF) return true;
        }
        return false;
    }

    private static readonly List<(Regex Rx, Func<Match, string> Eval)> DynamicRules = new()
    {
        (new Regex(@"^(\d+) 块屏 \((\d+)px\)$"), m => $"{m.Groups[1].Value} screens ({m.Groups[2].Value}px)"),
        (new Regex(@"^(\d+) 块标准屏 \((\d+)W\)$"), m => $"{m.Groups[1].Value} screens ({m.Groups[2].Value}W)"),
        (new Regex(@"^自动（跟随屏幕刷新率，本机最高 (\d+)Hz）$"), m => $"Auto (follow screen refresh, max {m.Groups[1].Value}Hz)"),
        (new Regex(@"^当前模式 B 纳管 (\d+) 个窗口；确保所有窗口立即回到主屏可见区域$"), m => $"Currently managing {m.Groups[1].Value} window(s) in Mode B; brings all onto the visible primary screen"),
        (new Regex(@"^休眠\((.+)\)$"), m => $"Sleeping ({m.Groups[1].Value})"),
        (new Regex(@"^(.+) \| 模式(B\((\d+)窗\)|A|B) \| (\d+)图标 \| (\d+)W \| 偏移 (-?\d+)px$"), m =>
        {
            string state = T(m.Groups[1].Value);
            string mode = m.Groups[2].Value.StartsWith("B(") ? $"B ({m.Groups[3].Value} win)" : m.Groups[2].Value;
            return $"{state} | Mode {mode} | {m.Groups[4].Value} icons | {m.Groups[5].Value}W | Offset {m.Groups[6].Value}px";
        }),
        (new Regex(@"^(.+?)\s*\(ω=([\d.]+), ζ=([\d.]+)\)$"), m => $"{T(m.Groups[1].Value)}  (ω={m.Groups[2].Value}, ζ={m.Groups[3].Value})"),
    };

    private static readonly Dictionary<string, string> ZhToEn = new()
    {
        // Window & navigation
        ["LooongWindow — 设置"] = "LooongWindow — Settings",
        ["长长长窗口 · v2.0"] = "Ultrawide Desktop · v2.0",
        ["常规与模式"] = "General & Mode",
        ["空间与手感"] = "Space & Feel",
        ["底部水平仪"] = "Bottom Indicator",
        ["底部水平仪光条"] = "Bottom Level Indicator",
        ["边缘毛玻璃光"] = "Edge Glass Glow",
        ["窗口与安全"] = "Windows & Safety",
        ["关于与维护"] = "About & Maintenance",

        // Page titles & subtitles
        ["控制总开关、工作模式、开机自启与快捷键"] = "Master switch, work mode, startup at login and hotkeys",
        ["调节虚拟超宽空间倍率、边界与丰富阻尼预设"] = "Virtual ultrawide scale, boundary mode and spring damping presets",
        ["精选光学主题与毛玻璃颜色、长短、光晕全方位自定义"] = "Optical themes, frosted glass colors, beam size and glow customization",
        ["屏幕边缘毛玻璃与光效"] = "Screen Edge Frosted Glass & Glow",
        ["上滚图标向右移动时左边缘发光；下滚图标向左移动时右边缘发光"] = "Left edge glows when icons move right; right edge glows when icons move left",
        ["窗口与安全恢复"] = "Windows & Safety Recovery",
        ["管理自动休眠规则及一键恢复安全状态"] = "Auto-sleep rules and one-click recovery back to the native desktop",
        ["软件信息、显示环境与开发者调试入口"] = "App info, display environment and developer diagnostics",

        // General page
        ["启用超宽桌面横滚"] = "Enable Ultrawide Desktop Scroll",
        ["关闭后立即暂停拦截并还原原生桌面显示"] = "Instantly stop wheel interception and restore the native desktop",
        ["工作模式"] = "Work Mode",
        ["模式 A · 纯桌面图标横滚"] = "Mode A · Icon-Only Scroll",
        ["仅横向平滑滚动桌面图标，所有已打开的应用窗口原地不动。"] = "Smoothly scroll desktop icons horizontally only; open app windows stay in place.",
        ["模式 B · 虚拟带鱼屏"] = "Mode B · Virtual Ultrawide",
        ["桌面图标与已打开的窗口共同锚定在同一长桌上，同步丝滑横移。"] = "Desktop icons and open windows share one long ultrawide canvas and glide together.",
        ["开机自动启动"] = "Start Automatically at Login",
        ["登录 Windows 11 后自动在系统托盘静默运行"] = "Run silently in the system tray after signing in to Windows 11",
        ["模式切换快捷键"] = "Mode Switch Hotkey",
        ["点击右侧输入框后按下组合键（默认未绑定），随时一键切换模式 A / B"] = "Click the box and press a key combo (unbound by default) to toggle Mode A / B anytime",
        ["未绑定（点击录入）"] = "Unassigned (click to set)",
        ["请按下组合键..."] = "Press keys...",
        ["清除"] = "Clear",

        // Space & feel page
        ["虚拟空间总宽度（标准屏倍率）"] = "Virtual Space Width (Screen Multiplier)",
        ["以当前物理屏幕宽度 W 为单位拼接扩展（默认 4W）"] = "Extends in multiples of one physical screen width W (default 4W)",
        ["空间边界模式"] = "Boundary Mode",
        ["首尾循环环绕 (360°)"] = "Loop Around (360° Wrap)",
        ["有限边界 (尽头停止)"] = "Bounded (Stop at Ends)",
        ["首尾循环可像 VR 环绕空间一样无缝衔接"] = "Seamless wrap-around like a 360° VR space",
        ["单格滚动步长（灵敏度）"] = "Pixels per Wheel Notch (Sensitivity)",
        ["鼠标滚轮每滚动一格推进的虚拟像素距离"] = "Virtual pixels moved per wheel notch",
        ["反转滚轮方向"] = "Invert Scroll Direction",
        ["切换横向滚动与滚轮上下方向的映射关系"] = "Swap horizontal movement direction relative to wheel up/down",
        ["滑动顺滑度与弹簧阻尼（8 组手感预设）"] = "Smoothness & Spring Damping (8 Feel Presets)",
        ["ζ < 1.0 带来弹性微回荡；ζ = 1.0 临界零回弹极速刹停；ζ > 1.0 沉稳丝绒无晃动"] = "ζ < 1.0 soft bounce · ζ = 1.0 critical (zero overshoot) · ζ > 1.0 smooth, heavy, zero bounce",
        ["灵巧Q弹(默认)"] = "Springy Q",
        ["轻盈微弹 · 跟手顺滑"] = "Light, slightly bouncy & responsive",
        ["苹果丝滑"] = "Apple Smooth",
        ["临界零回弹 · macOS 质感"] = "Critically damped · macOS feel",
        ["Q弹果冻"] = "Jelly Bounce",
        ["明显回荡 · 俏皮解压"] = "Noticeable bounce · Playful",
        ["极速跟手"] = "Instant Track",
        ["超快响应 · 高刷电竞屏"] = "Ultra-fast · High-refresh gaming",
        ["丝绒滑行"] = "Velvet Glide",
        ["温柔长尾 · 电影感平移"] = "Gentle long tail · Cinematic pan",
        ["沉稳阻尼"] = "Steady Damp",
        ["厚重克制 · 零晃动停靠"] = "Heavy & calm · Zero-sway stop",
        ["磁吸回弹"] = "Magnetic Snap",
        ["快去快回 · 清脆弹跳"] = "Quick out & back · Crisp bounce",
        ["轻柔漂浮"] = "Gentle Float",
        ["失重飘逸 · VR 漫游感"] = "Weightless · VR-like drift",
        ["弹力 ω（响应速度）"] = "Stiffness ω (Response)",
        ["阻尼 ζ（抑制回弹）"] = "Damping ζ (Anti-bounce)",
        ["全局辅助触发修饰键"] = "Global Trigger Modifier Key",
        ["按住该键在屏幕任意位置滚动滚轮均可触发横移"] = "Hold this key and scroll anywhere on screen to scroll horizontally",
        ["关闭"] = "Off",
        ["Alt（默认）"] = "Alt (Default)",
        ["模式 B 窗口同步频率"] = "Mode B Window Sync Rate",
        ["320Hz（满高刷）"] = "320Hz (Full Refresh Rate)",
        ["自动：窗口跟随屏幕刷新率（如 320Hz）；也可手动锁定 320 / 240Hz 等档位（只影响窗口提交频率，桌面图标始终保持屏幕全刷新）"] =
            "Auto: windows follow display refresh (e.g. 320Hz), or lock manually to 320 / 240Hz etc. (window updates only; icons always run at full refresh)",

        // Indicator page
        ["启用底部水平仪光条"] = "Enable Bottom Level Indicator",
        ["平时完全隐身穿透，悬停底边热区或滚动时平滑淡入（拖动滑块实时预览）"] =
            "Invisible & click-through normally; fades in on hotzone hover or scrolling (sliders preview live)",
        ["光条跳转手势"] = "Indicator Click Gesture",
        ["双击跳转（默认）"] = "Double-click to Jump (Default)",
        ["单击跳转"] = "Single-click to Jump",
        ["在底部光条任意位置点击跳转；点击正中一键回原点 0"] = "Click anywhere on the bar to jump there; click the exact center to return to origin 0",
        ["光效风格预设"] = "Light Style Presets",
        ["★ 开发者推荐"] = "★ Developer's Pick",
        ["Apple 柔雾打光"] = "Apple Soft Diffuse",
        ["聚光手电筒"] = "Spotlight Torch",
        ["极简细线"] = "Minimal Hairline",
        ["地平线氛围"] = "Horizon Ambience",
        ["居中悬浮条"] = "Floating Center Bar",
        ["光效配色（8 组精选）"] = "Glow Colors (8 Curated Themes)",
        ["珊瑚绯红"] = "Coral Blush",
        ["深海蔚蓝"] = "Deep Ocean Blue",
        ["冰川青蓝"] = "Glacier Cyan",
        ["极光紫蓝"] = "Aurora Violet",
        ["落日琥珀"] = "Sunset Amber",
        ["樱落浅粉"] = "Sakura Pink",
        ["赛博翡翠"] = "Cyber Emerald",
        ["珍珠暖白"] = "Pearl White",
        ["大小、长短与位置"] = "Size, Length & Position",
        ["高亮光束长度"] = "Beam Length",
        ["光晕向上高度"] = "Upward Glow Height",
        ["距任务栏抬高"] = "Lift Above Taskbar",
        ["轨道左右缩进"] = "Side Margins",
        ["光效质感与交互"] = "Glow Texture & Interaction",
        ["整体光效亮度"] = "Overall Intensity",
        ["边缘羽化柔和度"] = "Edge Softness",
        ["磨砂玻璃颗粒感"] = "Frosted Grain",
        ["停止后渐隐延迟"] = "Fade-out Delay After Stop",
        ["底边热区灵敏高度"] = "Bottom Hotzone Height",
        ["显示底边全宽折射细线"] = "Show Full-width Refraction Hairline",
        ["显示中心原点刻度光点"] = "Show Center Origin Notch",
        ["悬停鼠标追光（Fluent Reveal）"] = "Hover Reveal Tracking",
        ["主光束颜色 (HEX)"] = "Main Beam Color (HEX)",
        ["折射核心 / 原点色"] = "Refraction Core / Origin Color",
        ["跟随底部光条"] = "Follow Bottom Indicator",
        ["预览光条"] = "Preview Indicator",
        ["预览底部水平仪光条"] = "Preview Bottom Indicator",

        // Edge glow page
        ["启用左右边缘毛玻璃与发光"] = "Enable Edge Glass & Glow",
        ["与底部光条同款光效（竖向复用）：滚轮向上亮左边、向下亮右边，慢起慢落不闪烁；停手后自动淡出"] =
            "Reuses the bottom indicator shader vertically: scroll up lights left, down lights right. Smooth fade in/out, no per-notch blinking; fades out after stopping",
        ["边缘光效预设"] = "Edge Glow Presets",
        ["★ 开发者推荐（青蓝均匀竖光）"] = "★ Developer's Pick (Even Cyan Column)",
        ["追光光斑（跟随循环·慢起慢落）"] = "Chasing Spot (Follows Loop · Soft Fade)",
        ["边缘光效配色"] = "Edge Glow Color",
        ["自定义主光色 (HEX，留空则跟随底部光条)"] = "Custom Color (HEX, leave empty to follow bottom bar)",
        ["拾色器"] = "Color Picker",
        ["光效形态（调整后自动实时生效）"] = "Shape & Form (Applies Immediately)",
        ["边缘条带宽度"] = "Strip Width",
        ["发光亮度强度"] = "Glow Brightness",
        ["光束柔度（越大越柔）"] = "Beam Softness (higher = softer)",
        ["光束宽度（占边缘长度 %）"] = "Beam Width (% of Edge Length)",
        ["光斑随循环位置上下移动"] = "Spot Moves Up/Down with Loop Position",
        ["开启：光斑像底部光珠一样跟着循环位置滑动；关闭：光斑固定在屏幕正中，不上下移动"] =
            "On: spot slides with loop position like the bottom bead; Off: spot stays fixed at vertical center",
        ["整条边缘均匀发光（无光斑）"] = "Even Glow Along Whole Edge (No Spot)",
        ["不显示单个光斑：整条竖向边缘一起亮，光往屏幕内柔和散开（“竖着均匀”的竖光条）"] =
            "No individual spot: lights the whole vertical edge evenly and diffuses softly inward",
        ["亮起 / 消失节奏（滚一格不再一闪一闪）"] = "Fade-in / Fade-out Rhythm (No Blinking)",
        ["舒缓（慢起慢落）"] = "Gentle (Slow Fade)",
        ["长亮余韵"] = "Long Lingering",
        ["标准"] = "Standard",
        ["跟手（快起快落）"] = "Snappy (Quick Fade)",
        ["亮起时间（淡入）"] = "Fade-in Time",
        ["滚停后保持亮着"] = "Hold After Stopping",
        ["消失时间（淡出）"] = "Fade-out Time",
        ["点这里实时预览当前形态（左侧）"] = "Preview Current Shape Live (Left)",
        ["预览一次亮起-淡出（左侧）"] = "Preview Fade-in / Fade-out (Left)",
        ["预览左边"] = "Preview Left",
        ["预览右边"] = "Preview Right",
        ["恢复默认"] = "Reset to Default",

        // Safety page
        ["最大化 / 全屏应用自动休眠"] = "Auto-sleep on Maximized / Fullscreen Apps",
        ["检测到前台窗口最大化、全屏视频或独占/无边框游戏时，自动隐藏水平仪并禁用全部滚轮与热区拦截（零帧率损耗）"] =
            "When the foreground app is maximized, fullscreen video or an exclusive/borderless game, hide the indicator and disable all wheel/hotzone hooks (zero FPS cost)",
        ["一键丝滑回到中心原点"] = "Glide Back to Center Origin",
        ["将桌面图标与模式 B 窗口平滑对准初始主屏原点（0）"] = "Smoothly align icons and Mode B windows back to primary origin (0)",
        ["回到原点"] = "Go to Origin",
        ["紧急拉回所有窗口"] = "Emergency Pull Windows Back",
        ["拉回窗口"] = "Pull Back",
        ["重置虚拟图标布局"] = "Reset Virtual Icon Layout",
        ["将所有桌面图标坐标还原为原生默认排布，不影响实际文件"] = "Restore desktop icon coordinates to native Windows positions without touching any files",
        ["重置布局"] = "Reset Layout",
        ["紧急复原原生桌面"] = "Emergency Restore Native Desktop",
        ["立即停止拦截、拉回所有窗口并恢复原生桌面状态（兜底保护）"] = "Immediately stop interception, pull all windows back and restore the native desktop (safety failsafe)",
        ["立即复原"] = "Restore Now",

        // About & promo card
        ["v2.0.0 · 320Hz 帧锁相 · 解析弹簧阻尼 · 图标与窗口同帧推进"] = "v2.0.0 · 320Hz Frame-locked · Analytic Spring · Icons & Windows in Sync",
        ["软件信息与显示环境"] = "App Info & Display Environment",
        ["环境信息与反馈"] = "Environment Info & Feedback",
        ["复制当前系统与显示环境，方便在 GitHub 提交 Issue"] = "Copy system and display info for GitHub issue reports",

        // Shortcuts page
        ["快捷键"] = "Shortcuts",
        ["快捷键与手势"] = "Shortcuts & Gestures",
        ["自定义或清空禁用热键，并查看全部桌面快捷键说明"] = "Customize or clear hotkeys to disable them, and view LooongWindow shortcuts",
        ["跨屏极速搜索快捷键（全局）"] = "Quick Search Hotkey (Global)",
        ["任意界面按下即在鼠标当前位置弹出毛玻璃搜索框（默认 Ctrl+Space；点“清除”置空即禁用）"] = "Open Acrylic search at cursor from anywhere (default Ctrl+Space; click Clear to disable)",
        ["桌面单按 / 键呼出跨屏搜索"] = "Press / on Desktop for Quick Search",
        ["在桌面直接按 / 键在鼠标位置弹出搜索浮层；关闭后仅响应上方组合键"] = "Press '/' on desktop to open search at cursor; turn off to use only the combo above",
        ["分屏一键直达热键 (1~9 屏，全局)"] = "Screen Jump Hotkey (1–9, Global)",
        ["按下修饰键 + 数字 1~9 丝滑飞跃到对应屏幕；选“不使用”即禁用"] = "Press modifier + 1–9 from anywhere to glide to that screen; choose Disabled to turn off",
        ["Alt + 1~9（默认）"] = "Alt + 1–9 (Default)",
        ["Ctrl + 1~9"] = "Ctrl + 1–9",
        ["Shift + 1~9"] = "Shift + 1–9",
        ["不使用（禁用）"] = "Disabled",
        ["请按下按键或组合键..."] = "Press key or shortcut...",
        ["向左切换一整屏快捷键"] = "Step Left One Screen Hotkey",
        ["每次向左切换一整块屏幕（默认 Left；单键在桌面生效，设组合键如 Alt+Left 可全局生效；点“清除”禁用）"] = "Step one full screen left (default Left; single key on desktop, combo like Alt+Left works globally; Clear to disable)",
        ["向右切换一整屏快捷键"] = "Step Right One Screen Hotkey",
        ["每次向右切换一整块屏幕（默认 Right；单键在桌面生效，设组合键如 Alt+Right 可全局生效；点“清除”禁用）"] = "Step one full screen right (default Right; single key on desktop, combo like Alt+Right works globally; Clear to disable)",
        ["左右切屏快捷键"] = "Left / Right Screen Step",
        ["按上方自定义的单键或组合键（默认 Left / Right），每次精确切换一整屏"] = "Press your custom single key or combo (default Left / Right) to step one full screen",
        ["模式切换快捷键（全局）"] = "Mode Switch Hotkey (Global)",
        ["任意界面一键切换模式 A / B（默认未绑定；点“清除”置空即禁用）"] = "Toggle Mode A / B from anywhere (unbound by default; click Clear to disable)",
        ["LooongWindow 专属快捷键与手势速查"] = "LooongWindow Shortcuts & Gestures",
        ["桌面滚轮 / 触控板横滑"] = "Desktop Wheel / Touchpad",
        ["在桌面空白处滚动滚轮或双指横向滑动，丝滑横移超宽虚拟空间"] = "Scroll on empty desktop or two-finger swipe horizontally to glide across screens",
        ["修饰键 + 滚轮"] = "Modifier + Wheel",
        ["在任意窗口上按住全局辅助触发修饰键（默认 Alt）+ 滚轮横移"] = "Hold global modifier (default Alt) + scroll wheel over any window",
        ["← / → 或 Alt + ← / →"] = "← / → or Alt + ← / →",
        ["每次精确向左或向右切换一整块屏幕宽度"] = "Step exactly one full screen width left or right",
        ["跨屏搜索点击 / 回车"] = "Quick Search Click / Enter",
        ["直接在当前屏幕原地打开文件，不跳回主屏（Shift + 回车定位）"] = "Open item directly on current screen without jumping home (Shift + Enter locates)",
        ["底部水平仪双击"] = "Double-Click Bottom Bar",
        ["双击轨道平滑跳转至对应屏；双击中央光点回到原点"] = "Glide-jump to clicked screen; double-click center to return to origin",
        ["显示底部标尺刻度（按屏分段，中心最高向两侧递减）"] = "Show Bottom Ruler Ticks (per-screen, tallest at center, tapering outward)",
        ["开源免费 · MIT"] = "Free & Open Source · MIT",
        ["喜欢长长长窗口？欢迎来 GitHub 点颗 Star 支持！"] = "Enjoy LooongWindow? Give us a Star on GitHub!",
        ["★ 项目页"] = "★ Project Page",
        ["作者主页"] = "Author",
        ["GitHub 开源仓库与作者主页"] = "GitHub Repository & Author",
        ["项目完全开源免费，欢迎 Star、提 Issue 反馈 Bug 或参与贡献！"] = "Completely free and open source — Stars, bug reports and contributions are welcome!",
        ["★ GitHub 项目"] = "★ GitHub Repo",
        ["作者主页 (@tjh01a)"] = "Author (@tjh01a)",
        ["反馈 Issue"] = "Report Issue",
        ["当前运行环境"] = "Current Environment",
        ["主显示器"] = "Primary Display",
        ["图形处理器"] = "Graphics (GPU)",
        ["桌面图标引擎"] = "Icon Engine",
        ["Route A · D3D11 + DirectComposition 图集渲染（零注入/零改动原生桌面）"] =
            "Route A · D3D11 + DirectComposition atlas (zero injection, native desktop untouched)",
        ["配置与日志目录"] = "Settings & Logs Folder",
        ["开发者诊断调试台"] = "Developer Diagnostics",
        ["查看实时帧率曲线、模式 B 窗口明细及录制诊断日志"] = "View live FPS graphs, Mode B window details and diagnostic logs",
        ["复制环境信息"] = "Copy System Info",
        ["打开日志目录"] = "Open Logs Folder",
        ["打开调试台"] = "Open Debug Console",

        // Tray menu & status
        ["状态初始化中..."] = "Status initializing...",
        ["打开设置..."] = "Open Settings...",
        ["模式 A：纯桌面图标横滚"] = "Mode A: Icon-only Scroll",
        ["模式 B：虚拟带鱼屏（图标 + 窗口同步）"] = "Mode B: Virtual Ultrawide (Icons + Windows)",
        ["首尾循环环绕模式 (360°)"] = "Loop Around Mode (360° Wrap)",
        ["虚拟空间宽度"] = "Virtual Space Width",
        ["丝滑回到中心原点 (0)"] = "Glide to Center Origin (0)",
        ["紧急拉回所有窗口到主屏"] = "Pull All Windows to Primary Screen",
        ["重置虚拟图标布局为原始位置"] = "Reset Icon Layout to Original Positions",
        ["开发者调试台 (Debug Inspector)"] = "Developer Debug Console (Debug Inspector)",
        ["开发者屏幕调试 HUD (录屏显操作)"] = "On-screen Debug HUD (shows input on recordings)",
        ["开发者屏幕调试 HUD"] = "On-screen Debug HUD",
        ["恢复原始桌面并退出"] = "Restore Desktop & Exit",
        ["退出（保留虚拟布局，窗口安全归位）"] = "Exit (Keep virtual layout, park windows safely)",
        ["已暂停"] = "Paused",
        ["运行中"] = "Running",
        ["模式 A (纯图标)"] = "Mode A (Icons Only)",
        ["模式 B (虚拟带鱼屏)"] = "Mode B (Virtual Ultrawide)",
        ["LooongWindow 已就绪"] = "LooongWindow is Ready",
        ["检测到上次异常退出，已自动恢复桌面与窗口。\n"] = "Recovered from an unexpected exit; desktop and windows restored.\n",
        ["双击托盘图标打开设置。"] = "Double-click the tray icon to open Settings.",
    };
}
