<p align="center">
  <img src="assets/logo.png" width="120" alt="LooongWindow Logo" />
</p>

<h1 align="center">LooongWindow</h1>

<p align="center">
  A native-grade ultrawide virtual desktop viewport for single-monitor Windows 11 users.<br/>
  Smoothly pan across a 360° wrap-around ultrawide desktop with just your mouse wheel.
</p>

<p align="center">
  <a href="README.md">简体中文文档</a> ·
  <a href="https://github.com/tjh01a/LooongWindow/releases">Releases</a> ·
  <a href="https://github.com/tjh01a/LooongWindow/issues">Issues</a>
</p>

---

## Highlights

- **100% Native Visual Fidelity**: Renders genuine Windows 11 desktop pixel sprites on a Direct3D 11 + DirectComposition **Texture Atlas** (zero fake icons, zero blur).
- **Zero-Injection Safe Reading**: Uses official `IFolderView` Shell COM APIs instead of keeping `OpenProcess`/`VirtualAllocEx` handles open inside `explorer.exe`.
- **Two Core Modes**:
  - **Mode A (Icons Only)**: Smoothly scroll desktop icons horizontally while leaving open windows anchored.
  - **Mode B (Virtual Ultrawide)**: Pan desktop icons and normal app windows together across a virtual ultrawide desk via a dedicated worker thread + atomic `BeginDeferWindowPos`.
- **Refresh-Rate-Invariant Physics**: Silky spring damping engine built for 60Hz–360Hz+ monitors with 8 spring presets and full customization.
- **Under-Glass Flashlight Indicator**: Hidden at rest, fades in on taskbar-edge hover or scrolling, with customizable color, glow height, beam width, frosted grain, and click/double-click jump navigation.
- **Smart Auto-Sleep & Zero Game Interference**: Suspends timers and hooks while primary-monitor apps are maximized or fullscreen. Uses foreground-PID-scoped WinEvent hooks to avoid global IPC storms from high-polling-rate gaming mice.
- **100% Safe Recovery**: Restores native desktop & pulls off-screen windows back on mode switch, exit, or crash (backed by a named-event companion watchdog).

## Downloads

Visit the [Releases page](https://github.com/tjh01a/LooongWindow/releases):
- **`LooongWindow-v1.0.0-win-x64.exe`**: Standalone single-file executable (zero dependencies).
- **`LooongWindow-v1.0.0-win-x64-portable.zip`**: Lightweight portable archive (requires .NET 8 Desktop Runtime).

## Build from Source

```powershell
git clone https://github.com/tjh01a/LooongWindow.git
cd LooongWindow
dotnet build WideWindow.sln -c Release
```

## License

MIT License — © 2026 [tjh01a](https://github.com/tjh01a).
