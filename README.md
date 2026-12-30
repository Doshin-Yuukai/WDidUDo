<div align="center">

<img src="docs/images/logo.png" width="112" height="112" alt="WDidUDo Icon" />

# WDidUDo

**《罪恶装备 -奋战-》(GGST) 原版级还原 · 60FPS 零延迟格斗按键与虚拟摇杆实时监测工具**

[![Platform](https://img.shields.io/badge/Platform-Windows%2010%2F11%20x64-0284c7?style=flat-square)](#快速开始)
[![Runtime](https://img.shields.io/badge/.NET-10.0%20WPF-512bd4?style=flat-square)](#源码构建与打包)
[![Frame Lock](https://img.shields.io/badge/Trail%20Animation-60%20FPS%20Locked-f43f5e?style=flat-square)](#核心特性)
[![OBS Ready](https://img.shields.io/badge/OBS%20Browser%20Source-Alpha%20Transparent-10b981?style=flat-square)](#obs-直播与桌面浮窗接入)
[![Zero NuGet](https://img.shields.io/badge/3rd--Party%20NuGet-0%20Dependencies-f59e0b?style=flat-square)](#核心特性)

<br />

<img src="docs/images/overlay-showcase.png" width="940" alt="WDidUDo GGST Virtual Stick & Button Overlay Showcase" />

*左：`41236 + S` 原版红→品红→紫→蓝多段轨迹渐变与按键弹跳放大 ｜ 右：全部 9 颗按键（`P/K/S/HS/D/Dash/RC/挑衅/FD`）按住期间均 1:1 附着跟随摇杆球头移动*

</div>

---

## 简介

**WDidUDo** 是一款专为 **60 帧锁定格斗游戏**打造的超低延迟键盘 / Leverless（Hitbox）输入可视化工具。底层采用被动式 **Windows Raw Input (`RIDEV_INPUTSINK`)** 采集，**深度还原《罪恶装备 -奋战-》（Guilty Gear -Strive-）原版内置虚拟摇杆**的视觉与动态细节：
- **红 → 品红 → 紫 → 皇家蓝** 多段折线轨迹（头部 1:1 焊接实时球头位置，快速搓招紧跟不脱节）；
- **全 9 键球头实时跟随联动**：按下或按住任意按键（`P / K / S / HS / D / Dash / RC / 挑衅 / FD`）时，对应按键徽章直接挂载于摇杆球头之上并 **1:1 跟随摇杆移动**（多键同时按住时优先显示最新按下的按键，松开后平滑回退至仍按住的按键）；
- **右侧 9 键原版物理弹跳手感**（按下 `1.22x` 弹出放大，松开 `0.78x → 1.0x` 快速回弹）；
- 同时支持 **OBS 原生透明浏览器源**（直播推流）与 **桌面逐像素透明鼠标穿透置顶浮窗**（本地录屏 / 对局复盘）。

## 核心特性

- **零钩子被动采集，绝不抢占焦点**：独立后台消息线程监听 `RIDEV_INPUTSINK`，不使用 `WH_KEYBOARD_LL` 全局键盘钩子——不阻塞游戏输入管线、不触发反作弊，桌面浮窗带 `WS_EX_NOACTIVATE | WS_EX_TRANSPARENT` 扩展样式，全屏对战零干扰。
- **0ms 瞬时响应 + 60FPS 锁帧不丢拍 + 空闲 0% 占用**：按键触发瞬时响应与 1 帧（18ms）微滑移残影；动画衰减锁定 **60FPS** 且绝不在高频搓招时饿死渲染帧，静止时自动解绑休眠（**0% CPU / GPU**）。
- **超轻量架构 & ~27MB 超低内存稳定运行**：完全剥离 ASP.NET Core / Kestrel 与 WinForms 框架冗余，改用纯 .NET 原生 `TcpListener` + `WebSocket.CreateFromStream` 本地回环服务、纯 Win32 `Shell_NotifyIconW` 托盘（支持 Explorer 重启自动恢复）以及原生 SIMD 矢量光栅化（彻底隔绝第三方游戏 D3D9 叠层注入干扰）；WPF 端预构建 512 项全冻结画笔/画刷二维查找表（`32 色阶 × 16 衰减阶`），Web/OBS 端采用预分配 SVG 子弦池，高频连段下**零闭包 / 零每帧托管堆分配**，长时间挂机对战内存恒定在 **~27MB**。
- **格斗键盘与小键盘深度适配**：支持 `Neutral` / `Up Priority` / `Last Input` 三种 SOCD 实时切换；针对右手小键盘玩家做物理扫描码固定归一化（按住 `Shift` 或误触 `NumLock` 绝不卡键），并内置 500ms 物理按键自愈巡检（切 UAC / `Win+L` 锁屏后自动解除失步卡键）。
- **纯单文件即开即用 & 本地安全防护**：网页工作台与 OBS 渲染器全量内嵌进单文件 `.exe`，内置回环 `Host` / `Origin` / CSRF 校验拦截跨站 WebSocket 劫持，支持单实例托盘唤醒。

---

## 界面与功能预览

### 1. 网页可视化改键与实时预览工作台（`http://127.0.0.1:17890/`）

点击任意键位块后直接按物理键即可完成改绑（支持 `Esc` 取消、10 秒超时自动退出与**重复绑键冲突提醒**），并支持以 **60FPS 格斗帧数**（默认 `340ms · 20F`）直观调节摇杆轨迹留存时长、底板透明度与缩放比例：

<div align="center">
  <img src="docs/images/web-studio.png" width="920" alt="WDidUDo Web Control Studio" />
</div>

### 2. 桌面快捷控制台与系统托盘

启动后提供精悍的原生深色控制台，可一键复制 OBS 链接、开关桌面置顶浮窗与鼠标穿透、切换 SOCD 或一键重置浮窗位置；最小化后自动隐藏至系统托盘静默运行：

<div align="center">
  <img src="docs/images/control-window.png" width="540" alt="WDidUDo Desktop Control Window" />
</div>

---

## 默认键位与 SOCD 规则

- **默认 SOCD 规则**：`Neutral`（`上 + 下 = 5 回中`、`左 + 右 = 5 回中`），可在控制台或网页工作台随时切换为 `Up Priority`（`上 + 下 = 8 上优先`）或 `Last Input`（后按优先）。

| 类别 | 动作 / 游戏指令 | 默认键盘按键 | 原版视觉联动效果 |
| :--- | :--- | :---: | :--- |
| **左手方向键** | `4 (左)` / `2 (下)` / `6 (右)` / `8 (上)` | `A` / `S` / `D` / `Space` | 合成 `1~9` 八向摇杆与红→紫→蓝多段折线拖尾 |
| **攻击键（上排）** | `P (拳)` / `K (脚)` / `S (斩)` / `HS (重斩)` | `U` / `J` / `I` / `K` | 按键 `1.22x` 弹跳放大 + 球头同步挂载对应字标随球移动 |
| **功能键（中排）** | `D (尘击)` / `Dash (冲刺)` / `RC` / `挑衅` | `O` / `L` / `P` / `Backspace` | 按键 `1.22x` 弹跳放大 + 球头同步挂载图标/字标随球移动 |
| **防御键（下排）** | `FD (绿防)` | `H` | 翠绿护盾弹跳放大 + 球头同步挂载护盾徽章随球移动 |

---

## 快速开始

### 方式一：直接下载单文件发行版（推荐）

前往仓库右侧 **[Releases](../../releases)** 页面下载对应版本（二选一，均无需任何外部资源文件夹）：

- **`WDidUDo-win-x64.zip`（免安装完整版，约 56 MB，推荐大多数玩家）**：解压出 `WDidUDo.exe` 双击即用，无需安装任何 .NET 运行库，采用系统文件映射模式优化超低内存占用（稳定约 27MB）。
- **`WDidUDo-Lite.exe`（超轻量版，仅 ~0.9 MB）**：适合电脑上已安装 **.NET 10 Desktop Runtime** 的用户（无需额外安装 ASP.NET Core 运行库）。

> **配置文件位置**：改键与浮窗位置默认保存在 `%AppData%\WDidUDo\config.json`（更新版本不会丢失配置）；若需**纯便携模式**，只需在 `.exe` 同级目录新建空文件 `portable.mode`（或放置 `config.json`）即可。

### 方式二：源码构建与打包

本项目**零第三方 NuGet 依赖**，仅需安装 [.NET 10 SDK](https://dotnet.microsoft.com/)（Windows x64）：

```powershell
# 开发编译并启动
.\start.bat

# 运行全量自动化单元测试、安全测试、内存零泄漏压测与 UI 回归测试（共 11 组）
dotnet run --project tests\WDidUDo.Tests\WDidUDo.Tests.csproj -c Release

# 一键跑完测试并在 dist\ 目录产出完整版、Lite 版及 Release 压缩包
.\publish.bat
```

---

## OBS 直播与桌面浮窗接入

1. **桌面透明置顶浮窗（本地录屏 / 复盘）**
   - 未勾选「锁定鼠标穿透」时，直接用鼠标左键按住浮窗即可拖动至屏幕任意位置（支持多显示器拔屏越界自动保护与一键重置位置）；
   - 进入对局前勾选 **「锁定鼠标穿透（防误触）」**，鼠标点击将完全穿透浮窗且绝不抢夺游戏窗口焦点。

2. **OBS Studio 浏览器源（直播推流）**
   - 在 OBS 中新建 **「浏览器 (Browser)」** 源：
     - **URL**：`http://127.0.0.1:17890/overlay`
     - **宽度**：`464` ｜ **高度**：`220`（当缩放比例设为 >100% 时按比例放大即可）
   - 自带原生 Alpha 透明通道，**无需配置绿幕抠像**。还支持通过 URL 查询参数单独覆盖 OBS 端样式（不影响桌面浮窗）：
     - 示例：`http://127.0.0.1:17890/overlay?opacity=0&scale=1.25&trail=1`（OBS 端完全隐藏半透明底板并放大至 125%）
