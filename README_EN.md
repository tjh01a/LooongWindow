<p align="center">
  <img src="assets/logo.png" alt="LooongWindow Logo" width="128" />
</p>

<h1 align="center">LooongWindow</h1>

<p align="center">
  <strong>Native-grade ultrawide virtual desktop viewport for Windows 11</strong><br/>
  Turn a single monitor into a silky-smooth 360° wrap-around ultrawide workspace with your mouse wheel
</p>

<p align="center">
  <strong>English</strong> · <a href="./README.md">简体中文</a>
</p>

<p align="center">
  <img alt="Platform" src="https://img.shields.io/badge/Platform-Windows%2011%20x64-0078D4?logo=windows11&logoColor=white" />
  <img alt="Runtime" src="https://img.shields.io/badge/.NET-8.0-512BD4?logo=dotnet&logoColor=white" />
  <img alt="Graphics" src="https://img.shields.io/badge/Renderer-D3D11%20%2B%20DirectComposition-76B900" />
  <img alt="License" src="https://img.shields.io/badge/License-MIT-green" />
</p>

---

## Screenshots

> Placeholder: real screenshots and GIFs will be added here soon.

| Ultrawide Desktop Scrolling | Bottom Level Indicator & Edge Glow | Settings Panel |
| :---: | :---: | :---: |
| `<!-- Insert screenshot: assets/demo-desktop.png -->` | `<!-- Insert screenshot: assets/demo-indicator.png -->` | `<!-- Insert screenshot: assets/demo-settings.png -->` |

---

## Key Features

- **Zero-injection native icon canvas**: Uses only official Shell COM (`IFolderView` / `IFolderView2`) and `PrintWindow` to capture real desktop pixels — **no** `OpenProcess` / `VirtualAllocEx` memory injection. Exiting or pausing restores your untouched native desktop instantly.
- **High-refresh VBlank-synced rendering (up to 320Hz)**: Hardware-accelerated `D3D11 + DirectComposition` transparent canvas with a unified spring-damper engine and C¹-continuous landing deceleration to eliminate post-scroll stutter.
- **Two work modes**:
  - **Mode A (Icons Only)**: Scrolls desktop icons across an ultrawide canvas while leaving app windows fixed.
  - **Mode B (Ultrawide, default)**: Moves desktop icons and normal app windows together using atomic `BeginDeferWindowPos` updates with adaptive refresh-rate throttling.
- **360° WrapAround / Bounded space**: Configurable `2× – 10×` monitor-width virtual workspace.
- **Everyday desktop workflows built in**:
  - Drag-and-drop sorting, marquee selection, edge-scroll dragging across screens, native OLE drag-out to external apps, and drag-in onto desktop/folders/Recycle Bin.
  - Native `IContextMenu3` context menus, with working **View (Large / Medium / Small icons)**, **Sort by (Name / Size / Item type / Date modified)**, and **Refresh (F5)** injected at the top of the background menu.
  - Full keyboard shortcuts: `Ctrl+C` / `Ctrl+X` / `Ctrl+V`, `Ctrl+A`, `Delete` / `Shift+Delete`, `F2` inline rename, `Alt+Enter` properties, `F5` refresh, `Arrow` / `Home` / `End` grid navigation, **type-ahead prefix search**, and `Ctrl+Wheel` icon zoom.
  - Newly added/renamed icons automatically draw the native Windows shortcut overlay badge, system icon title font (`SPI_GETICONTITLELOGFONT`), and a 5×5 Gaussian drop shadow.
- **Bottom spirit-level indicator & edge frosted glow**:
  - Shows your live viewport position at the bottom edge with optional per-screen ruler ticks (tallest at center, tapering outward), double/single-click jump, and return-to-origin.
  - Subtle side glow during scrolling with customizable color, width, intensity, and attack/release timings.
- **Smart auto-sleep & multi-monitor / DPI support**:
  - Automatically sleeps for fullscreen games, videos, or maximized windows.
  - Full `PerMonitorV2` DPI awareness, multi-monitor coordinates, and any taskbar edge (bottom/top/left/right/auto-hide).
- **Watchdog crash recovery**: Automatically restores desktop visibility and windows on unexpected termination.

---

## Quick Start

### Requirements
- Windows 10 19041+ / Windows 11 (x64)
- Download `LooongWindow-v2.0.0-win-x64-portable.zip` (~7.3 MB, requires [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0)) or `LooongWindow-v2.0.0-win-x64-standalone.zip` (self-contained single-file, no runtime needed), extract, and run `LooongWindow.exe`. Release builds strip all developer debug tools and compile out debug logging for minimal footprint.

### Controls
| Action | Description |
| --- | --- |
| **Mouse wheel on desktop / Touchpad horizontal swipe** | Smoothly scroll the ultrawide workspace horizontally |
| **`Alt` + Wheel anywhere** | Global horizontal scroll (configurable to `Ctrl` / `Shift` / Off) |
| **`/` or `Ctrl+Space`** | Open Acrylic cross-screen search at cursor and open items in place without jumping home (customizable or clearable) |
| **`←` / `→` (customizable single key or combo)** | Step exactly one full screen left/right (single key on desktop; set a combo for global use) |
| **`Alt + 1–9`** | Glide directly to screen 1–9 (customizable modifier or disable in Settings -> Shortcuts) |
| **`Ctrl` + Wheel** | Zoom desktop icon size live |
| **Double-click bottom indicator** | Glide-jump to position / double-click center to return to origin |
| **Right-click tray icon** | Open Settings, Pause/Resume, Return to Origin, Exit |

### Keyboard Shortcuts
| Shortcut | Action |
| --- | --- |
| `Ctrl+C` / `Ctrl+X` / `Ctrl+V` | Copy / Cut / Paste (lands in the current viewport) |
| `Ctrl+A` | Select all icons |
| `Delete` / `Shift+Delete` | Move to Recycle Bin / Permanently delete |
| `F2` | Inline rename |
| `Alt+Enter` | Open properties |
| `F5` | Refresh desktop & Recycle Bin state |
| `Arrow` keys / `Home` / `End` | 2D grid navigation with auto-scroll |
| Type characters | Jump by filename prefix (press again to cycle matches) |
| `Esc` | Clear selection / cancel drag |

---

## Build from Source

Requires [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0):

```powershell
# Build Release
dotnet build WideWindow.sln -c Release

# Publish portable (framework-dependent)
dotnet publish WideWindow.App/WideWindow.App.csproj -c Release -r win-x64 --self-contained false -p:DebugType=none -p:DebugSymbols=false -o publish/portable

# Publish standalone single-file
dotnet publish WideWindow.App/WideWindow.App.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=none -p:DebugSymbols=false -o publish/single
```

---

## Project Structure

```text
LooongWindow/
├── WideWindow.sln
├── WideWindow.App/
│   ├── Core/          # Settings, hotkeys, localization, persistence, spring engine, frame conductor, watchdog
│   ├── Desktop/       # D3D11+DComp renderer, icon driver, desktop window finder
│   ├── Shell/         # Zero-injection Shell COM service (IFolderView / IContextMenu3 / thumbnails & shadows)
│   ├── Windows/       # Mode B window scrolling driver (BeginDeferWindowPos)
│   ├── Input/         # Low-level mouse hook & smart auto-sleep detector
│   ├── Indicator/     # Bottom spirit-level indicator & side edge glow
│   ├── Settings/      # WPF Fluent settings window (ZH / EN)
│   ├── Tray/          # System tray & icon factory
│   ├── Diagnostics/   # Logger, HUD & debug window
│   └── Interop/       # Win32 P/Invoke definitions
└── assets/            # Logo & future screenshots
```

---

## Privacy & Security

- Runs 100% locally — **no telemetry, no network calls, no ads**.
- **Zero cross-process injection**: never reads or modifies `explorer.exe` memory.
- Settings and layouts are stored strictly under your local `%LOCALAPPDATA%` folder.

---

## License

Licensed under the [MIT License](./LICENSE).
