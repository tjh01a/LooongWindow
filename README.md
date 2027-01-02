<p align="center">
  <img src="assets/logo.png" alt="LooongWindow Logo" width="128" />
</p>

<h1 align="center">LooongWindow</h1>

<p align="center">
  <strong>Windows 11 原生级超宽虚拟桌面视口工具</strong><br/>
  用鼠标滚轮在单块显示器上获得丝滑 360° 环绕超宽带鱼屏体验
</p>

<p align="center">
  <a href="./README_EN.md">English</a> · <strong>简体中文</strong>
</p>

<p align="center">
  <img alt="Platform" src="https://img.shields.io/badge/Platform-Windows%2011%20x64-0078D4?logo=windows11&logoColor=white" />
  <img alt="Runtime" src="https://img.shields.io/badge/.NET-8.0-512BD4?logo=dotnet&logoColor=white" />
  <img alt="Graphics" src="https://img.shields.io/badge/Renderer-D3D11%20%2B%20DirectComposition-76B900" />
  <img alt="License" src="https://img.shields.io/badge/License-MIT-green" />
</p>

---

## 预览截图

> 截图占位：后续补充实际运行效果图与动图。

| 主桌面与超宽滚动 | 底部水平仪与边缘光效 | 设置面板 |
| :---: | :---: | :---: |
| `<!-- 在此处插入截图：assets/demo-desktop.png -->` | `<!-- 在此处插入截图：assets/demo-indicator.png -->` | `<!-- 在此处插入截图：assets/demo-settings.png -->` |

---

## 核心特性

- **零注入原生图标画布**：仅通过官方 Shell COM（`IFolderView` / `IFolderView2`）与 `PrintWindow` 抓取真实桌面像素，**不使用** `OpenProcess` / `VirtualAllocEx` 等跨进程注入，退出或暂停时真实桌面 100% 原封不动恢复。
- **高刷新率 VBlank 同步（最高支持 320Hz）**：基于 `D3D11 + DirectComposition` 硬件加速透明画布与统一弹簧阻尼引擎，C¹ 连续着陆减速，消除滚动结束时的顿挫与抖动。
- **两种工作模式**：
  - **模式 A（仅图标超宽）**：只横移桌面图标，应用窗口保持正常位置。
  - **模式 B（全窗口超宽，默认推荐）**：桌面图标与普通应用窗口协同横移，支持 `BeginDeferWindowPos` 原子同步与自适应刷新率降频。
- **360° 环绕 / 有界双模式**：默认无限环绕（WrapAround），可自由设置 `2× ~ 10×` 屏幕宽度的虚拟空间。
- **完整日常办公交互**：
  - 拖拽排序、框选、边缘自动滚屏跨屏拖拽、原生 OLE 拖出到外部应用、外部文件拖入桌面/文件夹/回收站。
  - 原生 `IContextMenu3` 右键菜单，空白处右键内置可用的**查看（大/中/小图标）**、**排序方式（名称/大小/项目类型/修改日期）**、**刷新 (F5)**。
  - 完整快捷键支持：`Ctrl+C` / `Ctrl+X` / `Ctrl+V`、`Ctrl+A`、`Delete` / `Shift+Delete`、`F2` 原生样式内联重命名、`Alt+Enter` 属性、`F5` 刷新、`↑/↓/←/→` / `Home` / `End` 网格导航、**打字首字母定位**、`Ctrl+滚轮` 缩放图标。
  - 新拖入/重命名图标自动补齐系统快捷方式角标，并使用系统字体（`SPI_GETICONTITLELOGFONT`）+ 5×5 高斯投影渲染。
- **底部水平仪与边缘毛玻璃光效**：
  - 屏幕底部实时显示当前视口位置，支持按屏分段标尺刻度（中心最高向两侧递减，可开关）、双击/单击平滑跳转与双击居中回原点。
  - 滑动时两侧触发柔和边缘光晕，支持自定义颜色、宽度、强度、淡入淡出时长。
- **智能自动休眠与多屏/DPI 适配**：
  - 全屏游戏、视频或最大化窗口时自动休眠避免误触。
  - 支持 `PerMonitorV2` 高 DPI、多显示器与任务栏任意停靠方向（底/顶/左/右/自动隐藏）。
- **独立守护进程与崩溃恢复**：异常退出时 Watchdog 自动恢复桌面可见性与窗口位置。

---

## 快速开始

### 环境要求
- Windows 10 19041+ / Windows 11（64 位）
- 直接下载 `LooongWindow-v2.0.0-win-x64-portable.zip`（约 7.3 MB，需 [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0)）或 `LooongWindow-v2.0.0-win-x64-standalone.zip`（免安装运行时单文件版），解压运行 `LooongWindow.exe`（Release 版已彻底剔除调试模块与零开销日志裁剪）

### 默认操作
| 操作 | 说明 |
| --- | --- |
| **桌面空白处滚轮 / 触控板双指横滑** | 横向平滑滚动虚拟桌面 |
| **按住 `Alt` + 任意位置滚轮** | 全局触发横移（可在设置中修改为 `Ctrl` / `Shift` / 关闭） |
| **`/` 或 `Ctrl+Space`** | 在鼠标当前位置呼出毛玻璃跨屏搜索，直接原地打开文件不跳回主屏（支持改键或禁用） |
| **`←` / `→`（可自定义单键或组合键）** | 每次精确向左/向右切换一整屏（单键仅在桌面生效，设组合键可全局生效） |
| **`Alt + 1~9`** | 一键丝滑飞跃到第 1~9 屏（可在设置「快捷键」页改修饰键或禁用） |
| **`Ctrl` + 滚轮** | 实时缩放桌面图标大小 |
| **底部水平仪双击** | 跳转至目标位置 / 双击中央回到原点 |
| **托盘图标右键** | 打开设置、暂停/恢复、回原点、退出 |

### 快捷键一览
| 快捷键 | 功能 |
| --- | --- |
| `Ctrl+C` / `Ctrl+X` / `Ctrl+V` | 复制 / 剪切 / 粘贴（自动落入当前视口） |
| `Ctrl+A` | 全选图标 |
| `Delete` / `Shift+Delete` | 删除到回收站 / 永久删除 |
| `F2` | 内联重命名 |
| `Alt+Enter` | 打开属性 |
| `F5` | 刷新桌面与回收站状态 |
| `↑` `↓` `←` `→` / `Home` / `End` | 网格方向导航并自动滚屏跟随 |
| 直接打字 | 按文件名前缀快速定位（连按同字母循环切换） |
| `Esc` | 取消选择/取消拖拽 |

---

## 从源码构建

需要 [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)：

```powershell
# 还原并编译 Release
dotnet build WideWindow.sln -c Release

# 发布便携版（依赖 .NET 8 Desktop Runtime，体积小）
dotnet publish WideWindow.App/WideWindow.App.csproj -c Release -r win-x64 --self-contained false -p:DebugType=none -p:DebugSymbols=false -o publish/portable

# 发布单文件独立版（免安装运行时）
dotnet publish WideWindow.App/WideWindow.App.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=none -p:DebugSymbols=false -o publish/single
```

---

## 目录结构

```text
LooongWindow/
├── WideWindow.sln
├── WideWindow.App/
│   ├── Core/          # 设置、热键、本地化、状态持久化、弹簧引擎、帧调度、守护进程
│   ├── Desktop/       # D3D11+DComp 渲染器、图标驱动、桌面窗口查找
│   ├── Shell/         # 零注入 Shell COM 服务（IFolderView / IContextMenu3 / 缩略图与阴影）
│   ├── Windows/       # 模式 B 窗口协同横移驱动（BeginDeferWindowPos）
│   ├── Input/         # 鼠标钩子与全屏/最大化智能休眠检测
│   ├── Indicator/     # 底部水平仪与边缘毛玻璃光效
│   ├── Settings/      # WPF Fluent 设置面板（中/英双语）
│   ├── Tray/          # 系统托盘与图标工厂
│   ├── Diagnostics/   # 调试日志、性能 HUD、诊断窗口
│   └── Interop/       # Win32 P/Invoke 封装
└── assets/            # Logo 与后续补充截图
```

---

## 隐私与安全说明

- 纯本地运行，**无联网上报、无遥测、无广告**。
- **零跨进程内存注入**：不读取或写入 `explorer.exe` 内存。
- 配置与布局仅保存在本地 `%LOCALAPPDATA%` 对应目录中。

---

## 开源协议

本项目基于 [MIT License](./LICENSE) 开源。
