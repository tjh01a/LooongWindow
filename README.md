<p align="center">
  <img src="assets/logo.png" width="120" alt="LooongWindow Logo" />
</p>

<h1 align="center">LooongWindow（长长长窗口）</h1>

<p align="center">
  面向单显示器 Windows 11 用户的<strong>原生级超宽虚拟桌面视口工具</strong><br/>
  只需轻滚鼠标滚轮，就能在单块屏幕上获得如 VR 环绕带鱼屏般的丝滑 360° 横移体验
</p>

<p align="center">
  <a href="README_EN.md">English README</a> ·
  <a href="https://github.com/tjh01a/LooongWindow/releases">下载最新版本</a> ·
  <a href="https://github.com/tjh01a/LooongWindow/issues">反馈问题</a>
</p>

<p align="center">
  <img alt="Platform" src="https://img.shields.io/badge/platform-Windows%2011%20x64-0078D4?style=flat-square" />
  <img alt="Runtime" src="https://img.shields.io/badge/.NET-8.0-512BD4?style=flat-square" />
  <img alt="Graphics" src="https://img.shields.io/badge/GPU-D3D11%20%2B%20DirectComposition-2ea44f?style=flat-square" />
  <img alt="License" src="https://img.shields.io/badge/license-MIT-blue?style=flat-square" />
</p>

---

## 预览截图

<!-- 配图占位：上传截图后替换以下链接 -->
> 截图即将补充（欢迎体验或 Star 关注后续更新！）

---

## 核心特性

- **100% 原生桌面视觉，零“假桌面”遮罩感**
  - 使用 Direct3D 11 + DXGI FlipSequential + DirectComposition **单图集（Texture Atlas）**合批渲染原生桌面像素精灵，清晰度、缩略图与字体阴影与 Windows 11 原版完全一致。
  - **零跨进程内存注入**：通过微软官方 `IFolderView` COM 接口读取桌面图标位置，告别 `OpenProcess` / `VirtualAllocEx` 跨进程注入风险（对杀毒软件与游戏反作弊更友好）。
- **双核心工作模式，随时一键切换**
  - **模式 A（纯桌面图标横滚）**：仅横向平滑滚动桌面图标，所有已打开应用窗口保持原地不动。
  - **模式 B（虚拟带鱼屏）**：桌面图标与已打开的普通窗口锚定在同一张虚拟超宽长桌上，采用独立工作线程 + `BeginDeferWindowPos` 原子同步，同步丝滑滑入/滑出视野。
- **360° 首尾环绕 & 高刷自适应物理手感**
  - 默认 3 块标准屏宽度（`2W ~ 10W` 可调），支持首尾循环环绕与有限边界两种模式。
  - 独立高刷弹簧插值引擎（自适应 60Hz / 120Hz / 144Hz / 165Hz / 240Hz / 320Hz / 360Hz+），内建 8 组弹簧手感预设与自定义参数。
- **底部“毛玻璃手电筒”水平仪指示器**
  - 平时完全隐身，悬停底边热区或滚动时平滑淡入；支持 360° 环绕光束、中心原点增亮、Fluent Reveal 鼠标追光，并可实时自定义颜色、长短、光晕高度、抬高距离与颗粒质感。
  - 支持双击（默认）或单击快速跳转至任意空间位置，双击正中一键回原点。
- **智能休眠与零游戏干扰**
  - 检测到主屏前台窗口最大化、无边框/独占全屏游戏或视频时自动休眠，挂起热区与定时器（零帧率损耗）。
  - 监听仅绑定当前非休眠前台进程 PID，彻底避免高回报率游戏鼠标（1000Hz–8000Hz）的全局 WinEvent 风暴。
- **安全可复原 & 多屏隔离**
  - 退出、暂停或切回模式 A 时，原生桌面 100% 原样显现，所有视野外窗口自动安全拉回主屏；配套零阻塞内核事件看门狗进程，即使异常强杀也能自动恢复。
  - 多显示器模式下自动隔离副屏窗口，副屏看视频不影响主屏操作。
- **Win11 原生 Fluent / Mica 设置界面**
  - 真正的云母（Mica）半透明材质，跟随系统浅色/深色主题自动切换，带物理阻尼顺滑滚动。

---

## 下载与使用

前往 [Releases 页面](https://github.com/tjh01a/LooongWindow/releases) 下载：

- **`LooongWindow-v1.0.0-win-x64.exe`（推荐 · 单文件独立版）**：内置运行环境，下载双击即可运行，无需安装 .NET Runtime。
- **`LooongWindow-v1.0.0-win-x64-portable.zip`（轻量便携版）**：解压后运行 `LooongWindow.exe`（需本机已安装 .NET 8 Desktop Runtime）。

> **关于 Windows SmartScreen 提示**
> 本项目为个人开源软件，暂未购买昂贵的商业代码签名证书。首次运行若出现“Windows 已保护你的电脑”，点击 **“更多信息 → 仍要运行”** 即可。你也可以直接使用下方命令从源码本地编译。

---

## 默认交互速查

| 场景 | 操作 | 效果 |
| :--- | :--- | :--- |
| 桌面空白处 | 滚轮上下滚动 | 横向平滑滚动桌面（模式 A 滚图标 / 模式 B 滚图标+窗口） |
| 普通非最大化窗口内 | 滚轮滚动 | 正常滚动窗口自身内容，绝不拦截 |
| 屏幕底部任务栏上沿热区 | 滚轮滚动 | 触发超宽桌面横滚并唤醒水平仪光条 |
| 任意非休眠位置 | `Alt` + 滚轮（可改/可关） | 全局快速横滚 |
| 底部水平仪光条 | 双击（可改为单击） | 丝滑跳转至目标位置；双击正中一键回原点 |
| 模式 B 拖动窗口 | 拖至屏幕最左/最右边缘 | 自动平滑外滚扩屏放置窗口 |
| 模式 B 切换任务栏 / `Alt+Tab` | 聚焦视野外窗口 | 缓动平移将该窗口带入当前视野 |
| 桌面图标操作 | 右键 / 双击 / F2 / 框选 / 拖拽进微信或浏览器 | 完整保留原生交互体验 |

---

## 兼容性说明

- **操作系统**：Windows 11（64 位，推荐 22H2 / 23H2 / 24H2 及以上）
- **显卡**：AMD / NVIDIA / Intel 独立与集成显卡均支持（D3D11 Hardware，异常自动回退 WARP 与设备丢失自愈）
- **刷新率与缩放**：60Hz ~ 360Hz+ 任意刷新率，100% / 125% / 150% / 200% Per-Monitor V2 高分屏缩放
- **壁纸软件**：兼容 Wallpaper Engine 等动态壁纸层级

---

## 从源码构建

需要安装 [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)：

```powershell
git clone https://github.com/tjh01a/LooongWindow.git
cd LooongWindow
dotnet build WideWindow.sln -c Release
```

打包自包含单文件版：

```powershell
dotnet publish WideWindow.App/WideWindow.App.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o ./dist/single
```

---

## 隐私与安全声明

- **完全离线本地运行**：无任何遥测上报、无联网请求、无广告。
- **配置与日志位置**：仅存放在本机 `%LocalAppData%\LooongWindow\`（可随时删除卸载）。
- **无注入风险**：默认通过官方 Shell `IFolderView` COM 接口读取桌面图标位置，不修改系统文件或注册表深层键值（开机自启仅在用户手动开启时写入标准 `HKCU\...\Run` 项）。

---

## 开源协议

基于 [MIT License](LICENSE) 开源。如果这个小工具对你有帮助，欢迎点一颗 **Star** 支持 [@tjh01a](https://github.com/tjh01a)！
