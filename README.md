# Meow Box

[中文说明](#中文说明) | [English](#english)

| 键盘 / Keyboard | 触控板 / Touchpad |
| :---: | :---: |
| ![键盘页 / Keyboard](screenshots/keyboard.jpg) | ![触控板页 / Touchpad](screenshots/touchpad.jpg) |

| 电池与性能模式 / Battery & Performance | 内置 NFC / Built-in NFC |
| :---: | :---: |
| ![电池页 / Battery & Performance](screenshots/battery.jpg) | ![NFC 页 / Built-in NFC](screenshots/nfc.jpg) |

---

## 中文说明

### 项目介绍

Meow Box 是为 **Xiaomi Book Pro 14 2026** 定制的开源工具，可以替代小米电脑管家的常用本地硬件功能，用来自由定制厂商按键、压感触控板手势、性能模式与充电上限，以及读写触控板内置的 NFC 标签。

> [!WARNING]
> 本工具仅适配 **Xiaomi Book Pro 14 2026**，且与**小米电脑管家不兼容**，使用前请先关闭或卸载小米电脑管家。如果你使用的是其他机型，可以前往前代项目 [Fn Mapping Tool](https://github.com/leehyukshuai/Fn-Mapping-Tool)。

### 主要功能

- **键盘映射**：自定义电脑管家键、小爱键、设置键、投影键和性能模式键的触发动作，支持常用系统操作、快速打开已安装应用以及直接录制组合快捷键。
- **压感触控板**：分别调节轻按和重按的触发力度与震动反馈，并可在画布上实时试按查看压力；支持主区域和左上/右上角重按与长按、五指捏合/展开，以及左右边缘滑动调节亮度与音量。
- **电池与性能**：一目了然查看电量、电池健康度与充电上限，自由切换省电、静谧、智能、极限四档模式。支持为插电和离电分别设定循环顺序与默认档，并提供自动省电与智能充电上限保护。
- **内置 NFC**：直接读写触控板内置的 NFC 标签，可写入网址、Wi-Fi、联系人名片或文字便签等内容。首次写入前会自动备份出厂数据，之后随时可以恢复出厂默认。
- **磨砂 OSD 与自定义图标**：支持 Windows 11 磨砂风格的状态提示，可在设置页按喜好调整样式、大小和停留时间。内置提示图标位于程序目录的 `assets/osd/` 下，替换同名 PNG 文件后重启后台服务即可自定义图标（下图含右下角磨砂效果预览）。

![OSD 图标列表与磨砂效果预览](screenshots/osd-icons.png)

- **托盘与设置**：关闭主窗口后会留在后台轻量运行，左键单击托盘图标打开主窗口，右键可快捷切换性能模式、自动省电和充电上限。程序不捆绑或修改系统驱动，所有设置保存在本地，随时可恢复默认。

### 下载与运行环境

可在 [Releases](https://github.com/leehyukshuai/Meow-Box/releases) 页面下载 **Portable 压缩包** 或 **MSI 安装包**：

- **常规版（体积更小）**：需本机已安装 **.NET 8 Desktop Runtime (x64)** 与 **Windows App Runtime (x64，建议 1.7 及以上)**。
- **自包含版（文件名含 `self-contained`）**：已打包所需运行时，下载后可直接运行。

### 更新记录

#### v4.0.2

- 修复开启「持久设置充电上限」后，快速启动或从睡眠、休眠中唤醒时充电上限可能重置为 100% 的问题

#### v4.0.1

- 修复离开省电模式时未能同步关闭原先已开启的 Windows 节能模式的问题
- 优化并修改了界面控件

#### v4.0.0

- 重新设计了主界面、深浅主题配色与应用图标
- 新增 NFC 页面，支持读写触控板内置 NFC 标签并可随时恢复出厂默认
- 支持为插电与离电分别设置四档性能模式的循环顺序和默认档，加入同步 Windows 节能模式与持久保持充电上限
- 新增快捷键直接录制功能，改进了系统托盘右键菜单与磨砂风格屏幕提示（OSD）
- 优化了后台运行效率，精简了便携包体积

<details>
<summary>历史版本（v1.0.0 – v3.3.0）</summary>

- **v3.3.0**：优化了界面布局和控件交互，加入大小写切换提示开关、触摸屏开关动作与设置页版本号显示。
- **v3.2.0**：修复了触控板重按永不触发失效和休眠后充电阈值失效的问题，加入 self-contained 构建选项。
- **v3.1.0**：移除了 Windows 电源计划集成，为轻按和重按模式加入更精细的触发阈值与反馈力度调节。
- **v3.0.0**：引入软硬件集成电源管理、自动省电和电源模式循环顺序自定义，修复搜索框中文输入问题，重绘 OSD 图标。
- **v2.2.0**：优化左右边缘滑动区域的点击处理，仅在配置了滑动映射的一侧屏蔽按压点击，避免误触。
- **v2.1.0**：将 OSD 纳入自定义动作子模块，完整暴露省电、静谧、智能、极速/狂暴五种硬件模式。
- **v2.0.0**：增加左右边缘滑动、五指内收/外展、性能模式切换和智能充电上限（不再兼容小米电脑管家）。
- **v1.0.0**：首个发布版本，支持 OEM 按键映射、触控板重按与角区操作、组合键发送、OSD 提示及 Portable/MSI 分发。

</details>

### 从源码构建

环境要求：Windows 10/11 (x64)、.NET 8 SDK。

```powershell
.\build.ps1
```

默认输出便携版到 `artifacts/MeowBox/`；按需追加 `-Zip`、`-Msi` 或 `-SelfContained` 可生成对应压缩包、安装包或自包含版本。

### 版权相关

- 协议：**GPL-3.0**（见 [LICENSE](LICENSE)）
- 应用图标、OSD 图标及界面插画等全部视觉资源均为作者本人绘制

---

## English

### Overview

Meow Box is an open-source utility built for the **Xiaomi Book Pro 14 2026**. It replaces the everyday local hardware controls of Xiaomi PC Manager, letting you customize OEM keys, haptic touchpad gestures, performance modes, charging limits, and the NFC tag built into the touchpad.

> [!WARNING]
> This tool is made specifically for the **Xiaomi Book Pro 14 2026** and is **not compatible with Xiaomi PC Manager**. Close or uninstall Xiaomi PC Manager before using Meow Box. For other laptops, see [Fn Mapping Tool](https://github.com/leehyukshuai/Fn-Mapping-Tool).

### Features

- **Keyboard mapping**: Reassign the PC Manager, XiaoAi, Settings, Projection, and Performance Mode keys to system actions, installed apps, or recorded keyboard shortcuts.
- **Haptic touchpad**: Adjust trigger force and vibration strength separately for light and deep presses, with a live canvas to test pressure and contacts. Supports global and corner deep/long presses, five-finger pinch gestures, and left/right edge slides for brightness and volume.
- **Battery & performance**: Check battery level, health, and charge limit at a glance, and switch across Power Saver, Quiet, Smart, and Extreme modes. Set separate cycle orders and default modes for AC and battery power, plus Auto Power Saver and Smart Charging limits.
- **Built-in NFC**: Read and write the touchpad's built-in NFC tag with web links, Wi-Fi info, contact cards, text notes, and more. Original tag data is backed up automatically before your first write so you can restore factory defaults anytime.
- **Frosted OSD & custom icons**: Shows Windows 11 frosted-glass status indicators with configurable style, size, and duration in Settings. Built-in icons live in `assets/osd/` next to the app—replace any `.png` with the same filename and restart the background service to use your own (bottom-right corner below shows a live frosted OSD preview).

![Built-in OSD Icons & Frosted Preview](screenshots/osd-icons.png)

- **System tray & settings**: Stays lightweight in the background after closing the window. Left-click the tray icon to open the app, or right-click to switch performance modes, Auto Power Saver, and charge limits. No system drivers are bundled or modified, and all settings are stored locally with one-click reset.

### Download & Requirements

Download either the **Portable ZIP** or **MSI installer** from [Releases](https://github.com/leehyukshuai/Meow-Box/releases):

- **Standard build (smaller)**: requires **.NET 8 Desktop Runtime (x64)** and **Windows App Runtime (x64, 1.7 or newer)**.
- **Self-contained build (labeled `self-contained`)**: bundles the required runtimes and runs out of the box.

### Release History

#### v4.0.2

- Fixed an issue where the charge limit could reset to 100% after Fast Startup or waking from sleep or hibernation with “Persist charge limit” enabled

#### v4.0.1

- Fixed Windows Energy Saver remaining enabled when leaving Power Saver if it had been turned on beforehand
- Refined and updated UI controls

#### v4.0.0

- Redesigned the main interface, light/dark themes, and application icon
- Added the NFC page to read and write the touchpad's built-in NFC tag, with factory restore support
- Added separate AC and battery cycle orders and default modes for all four performance modes, plus Windows Energy Saver sync and persistent charge limits
- Added direct shortcut recording, and improved the system tray menu and frosted-glass OSD
- Improved background efficiency and reduced portable package size

<details>
<summary>Earlier releases (v1.0.0 – v3.3.0)</summary>

- **v3.3.0**: Refined interface layout and controls; added Caps Lock indicator toggle, touchscreen toggle action, and version display in Settings.
- **v3.2.0**: Fixed touchpad deep-press "Never" threshold and charge limit persistence after sleep; added self-contained build option.
- **v3.1.0**: Removed Windows power plan integration; added finer threshold and feedback strength controls for light and deep presses.
- **v3.0.0**: Added integrated hardware/software power management, Auto Power Saver, custom mode cycle order, Chinese input fix in search, and redrawn OSD icons.
- **v2.2.0**: Suppressed edge-press clicks only on sides with an edge-slide mapping to prevent accidental clicks.
- **v2.1.0**: Integrated OSD into custom actions and exposed all five hardware modes (Power Saver, Silent, Smart, Turbo/Beast).
- **v2.0.0**: Added left/right edge slides, five-finger pinch gestures, performance mode switching, and Smart Charging limits (dropped Xiaomi PC Manager compatibility).
- **v1.0.0**: Initial release with OEM key mapping, touchpad deep/corner press actions, key chords, OSD, and Portable/MSI builds.

</details>

### Building from Source

Requirements: Windows 10/11 (x64) and .NET 8 SDK.

```powershell
.\build.ps1
```

Builds the portable folder to `artifacts/MeowBox/`. Pass `-Zip`, `-Msi`, or `-SelfContained` as needed.

### License

- License: **GPL-3.0** (see [LICENSE](LICENSE))
- All visual assets—including the application icon, OSD icons, and UI illustrations—are drawn by the author
