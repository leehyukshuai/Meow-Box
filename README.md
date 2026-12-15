# Meow Box

[中文说明](#中文说明) | [English](#english)

| 键盘与屏幕提示 / Keyboard & OSD | 触控板 / Touchpad |
| :---: | :---: |
| ![键盘页与磨砂屏幕提示 / Keyboard & Frosted Acrylic OSD](screenshots/keyboard.jpg) | ![触控板页 / Touchpad](screenshots/touchpad.jpg) |

| 电池与性能模式 / Battery & Performance | 内置 NFC / Built-in NFC |
| :---: | :---: |
| ![电池页 / Battery & Performance](screenshots/battery.jpg) | ![NFC 页 / Built-in NFC](screenshots/nfc.jpg) |

---

## 中文说明

Meow Box 是面向 **Xiaomi Book Pro 14 2026** 的开源控制工具，用于替代小米电脑管家的本地硬件管理功能，支持厂商按键映射、压感触控板手势与反馈调节、性能模式与充电上限控制，以及触控板内置 NFC 标签读写。

> [!WARNING]
> 本工具仅适配 **Xiaomi Book Pro 14 2026**，且与**小米电脑管家不兼容**（两者会竞争同一套 WMI/HID 与电源控制接口），使用前请先卸载或关闭小米电脑管家。若使用其他机型，请参考前代通用项目 [Fn Mapping Tool](https://github.com/leehyukshuai/Fn-Mapping-Tool)。

### 功能概览

主窗口包含 5 个功能页与后台服务开关：

- **键盘**
  - 直接管理电脑管家键、小爱键、设置键、投影键、性能模式键 5 个硬件按键（默认：电脑管家键切换性能模式，小爱键为打开应用，设置键打开 Windows 设置，投影键打开投影切换器，性能模式键未分配）。
  - 支持系统/媒体/显示动作、启动已安装应用（内置搜索）以及快捷键录制；遇到 `Win + H` 等会被系统拦截的组合键，可通过「手动微调」分别指定修饰键与主键。
  - Fn 锁、大小写锁定、麦克风静音与键盘背光切换事件由后台自动接管并弹出对应 OSD。
- **触控板**
  - 独立调节轻按/重按的触发阈值与震动反馈强度，支持设置长按时长（默认 `800 ms`）。
  - 服务运行时，画布实时显示多指触点与压力值，可直接试按校准手感。
  - 支持主区域重按、左上角/右上角重按与长按、五指内收/外展，以及左右边缘滑动（默认左侧调亮度、右侧调音量）。
- **电池**
  - 顶部状态栏显示供电状态、当前电量、电池健康度与充电上限。
  - 支持四档硬件性能模式：**省电**、**静谧**、**智能**、**极限**（离电对应极速、插电对应狂暴）。
  - 插电与离电各自维护独立的循环顺序，可勾选参与循环的档位并排序；从左到右第一个勾选的档位作为对应供电状态下的默认档。
  - 支持离电自动省电（从不 / 20%–60% / 始终）、同步 Windows 节能模式，以及智能充电上限（60% / 80% / 90% / 100%，可选开机保持或恢复 100%）。
- **NFC**
  - 通过系统原有的 `NTAG5Driver`（`\\.\SPBNFC01`）读写触控板内置的 NTAG5332 标签。
  - 支持写入网址、Wi-Fi、联系人名片（vCard）、文字便签、电话、邮件、短信、自定义 URI、Android 应用或清空标签。
  - 首次写入前自动将出厂数据备份至 `%LocalAppData%\MeowBox\nfc-backups\original-factory.bin`；存在备份且当前内容不同时，在动作选择器中提供「恢复出厂默认」。
  - 仅读写用户 EEPROM 区（块 `0x0000`–`0x01FE`，共 2044 字节）并在写入后整区回读校验，不触碰芯片配置区与锁定位。
- **设置**
  - 支持主题（跟随系统 / 浅色 / 深色）、语言（跟随系统 / 简体中文 / English，重启生效）、页面猫猫线稿开关、开机自动启动、托盘图标开关。
  - 支持配置 OSD 显示内容（仅图标 / 图标+标题 / 仅标题）、显示时长（`200`–`2000 ms`）、缩放比例（`50%`–`200%`）以及大小写提示开关；服务运行时拖动滑块可即时预览。
  - 提供一键打开配置目录与恢复默认设置。

### 后台服务、托盘与自定义 OSD 图标

- **双进程结构**：`MeowBox.Controller.exe` 仅在编辑配置时启动；关闭主窗口后，`runtime\worker\MeowBox.Worker.exe` 留在后台处理按键、触控板、电源状态与 OSD。
- **托盘操作**：左键单击打开主窗口；右键呼出原生 Win32 菜单，可按当前供电循环顺序直接切换性能模式、修改自动省电阈值与充电上限，或退出后台服务。
- **磨砂 OSD 与图标替换**：在 Windows 11 上使用原生 Acrylic 模糊与系统圆角，快速连按时原地刷新避免闪烁。全部 19 个内置 OSD 图标位于程序目录的 `assets/osd/` 下：

![OSD 图标资源一览 / Built-in OSD Icons](screenshots/osd-icons.png)

如需自定义图标，直接用同名 `.png`（建议使用透明背景的单色图形）替换 `assets/osd/` 下对应文件，重启后台服务即可生效；程序会根据深浅主题自动对非透明像素着色。

### 安装与运行环境

发布页提供 **Portable（ZIP 压缩包）** 与 **MSI 安装包** 两种形式，分别包含常规版（framework-dependent）与自包含版（self-contained）：

- **常规版（推荐，体积更小）**：需本机已安装 **.NET 8 Desktop Runtime (x64)** 与 **Windows App Runtime (x64, 1.7 及以上)**。
- **自包含版**：已内置上述运行时，解压或安装后可直接运行。

常规便携包中 `runtime\worker\` 根目录仅保留 5 个托管 DLL，不携带 `WinRT.Runtime.dll` 与 `Microsoft.Windows.SDK.NET.dll`。

### 配置、权限与安全说明

- **配置文件**：`%LocalAppData%\MeowBox\config.json`（单一结构，包含 `Theme`、`Preferences`、`Touchpad`、`Keys`、`Mappings`）。
- **NFC 出厂备份**：`%LocalAppData%\MeowBox\nfc-backups\original-factory.bin`。
- **权限模型**：`MeowBox.Controller.exe` 以普通用户权限运行；后台 `MeowBox.Worker.exe` 通过提权 Windows 计划任务（`MeowBoxWorker.Runtime`，开启开机自启时同步维护 `MeowBoxWorker`）启动，以便访问 WMI、私有 HID 与 `NTAG5Driver` 而无需每次弹 UAC。
- **无第三方内核驱动**：程序不捆绑或安装任何自定义内核驱动，仅调用 Windows 标准 WMI/HID/COM 接口与设备出厂自带驱动。

### 从源码构建

环境要求：Windows 10/11 (x64)、.NET 8 SDK。

```powershell
# 本地调试构建 -> build/bin/MeowBox/
dotnet build .\src\MeowBox.Controller\MeowBox.Controller.csproj -c Debug

# 发布打包 -> artifacts/MeowBox/（可选参数：-Zip / -Msi / -SelfContained）
.\build.ps1
```

### 更新记录

#### v4.0.0

- 重新设计了主界面、主题配色与应用图标
- 新增 NFC 页面，支持读写触控板内置 NFC 标签并可恢复出厂数据
- 支持为插电与离电分别设置四档性能模式的循环顺序和默认档，新增同步 Windows 节能模式与开机保持充电上限选项
- 新增快捷键直接录制功能，优化了系统托盘右键菜单与磨砂风格屏幕提示（OSD）
- 精简了后台服务与便携包依赖，降低了后台资源占用

<details>
<summary>历史版本（v1.0.0 – v3.3.0）</summary>

- **v3.3.0**：优化界面布局与交互，新增大小写切换 OSD 开关、触摸屏开关动作与设置页版本号显示。
- **v3.2.0**：修复触控板重按“永不触发”失效与休眠后充电阈值失效问题，新增 `-SelfContained` 构建选项。
- **v3.1.0**：移除 Windows 电源计划集成，为轻按和重按模式加入独立阈值与反馈力度调节。
- **v3.0.0**：引入软硬件整合电源管理、自动省电与循环顺序自定义；修复搜索框中文输入问题，重绘 OSD 图标。
- **v2.2.0**：仅在已绑定边缘滑动动作的一侧屏蔽边缘按压点击，避免误触。
- **v2.1.0**：将 OSD 整合为动作子模块，完整暴露省电、静谧、智能、极速/狂暴硬件模式。
- **v2.0.0**：新增左右边缘滑动、五指内收/外展、性能模式切换与智能充电上限（不再兼容小米电脑管家）。
- **v1.0.0**：首个发布版本，支持 OEM 按键映射、触控板重按/角区操作、组合键发送、OSD 显示及 Portable/MSI 分发。

</details>

### 许可与致谢

- 开源协议：**GPL-3.0**（见 [LICENSE](LICENSE)）
- 应用图标来源：[Flaticon](https://www.flaticon.com/)
- 内置 OSD 图标由作者绘制

---

## English

Meow Box is an open-source hardware control utility for the **Xiaomi Book Pro 14 2026**. It replaces the local hardware features of Xiaomi PC Manager: OEM key remapping, haptic touchpad gestures and pressure tuning, performance modes, battery charge limits, and reading/writing the NFC tag built into the touchpad.

> [!WARNING]
> This tool is tailored specifically for the **Xiaomi Book Pro 14 2026** and is **not compatible with Xiaomi PC Manager** (both access the same OEM WMI/HID and power interfaces). Close or uninstall Xiaomi PC Manager before running Meow Box. For other models, see [Fn Mapping Tool](https://github.com/leehyukshuai/Fn-Mapping-Tool).

### Features

The main window includes five pages and a background service toggle:

- **Keyboard**
  - Remaps five hardware keys: PC Manager, XiaoAi, Settings, Projection, and Performance Mode (defaults: PC Manager cycles performance mode, XiaoAi is set to Open Application, Settings opens Windows Settings, Projection opens the projection switcher, and Performance Mode is unassigned).
  - Supports system, media, and display actions, launching installed applications with built-in search, and shortcut recording. For system-intercepted combinations such as `Win + H`, use **Manual tweak** to set modifiers and the primary key separately.
  - Built-in hardware OSD events (Fn Lock, Caps Lock, microphone mute, and keyboard backlight) are handled automatically.
- **Touchpad**
  - Separate trigger thresholds and haptic feedback levels for light press and deep press, plus configurable long-press duration (default `800 ms`).
  - Live canvas displays multi-touch contacts and real-time pressure readings while the service is running.
  - Configurable actions for global deep press, top-left and top-right corner deep/long press, five-finger pinch-in / pinch-out, and left/right edge slides (default: brightness on the left, volume on the right).
- **Battery**
  - Top summary bar shows power source, battery level, battery health, and active charge limit.
  - Four hardware performance modes: **Power Saver**, **Quiet**, **Smart**, and **Extreme** (Turbo on battery, Beast on AC).
  - Independent AC and Battery cycle orders: toggle which modes participate and reorder all four; the leftmost enabled mode becomes the default when the power source changes.
  - Auto Power Saver on battery (`Never`, `20%`–`60%`, `Always`), optional Windows Energy Saver sync, and Smart Charging limit (`60%`, `80%`, `90%`, `100%`) with boot persistence toggle.
- **NFC**
  - Reads and writes the NTAG5332 tag embedded in the touchpad through the OEM `NTAG5Driver` (`\\.\SPBNFC01`).
  - Supports Web URL, Wi-Fi, Contact Card (vCard), Text Note, Phone Call, Email, SMS, Custom URI, Android App, and clearing the tag.
  - Saves a one-time backup of the original tag data to `%LocalAppData%\MeowBox\nfc-backups\original-factory.bin` before the first write. When a backup exists and current contents differ, **Restore factory default** appears in the action picker.
  - Writes only the 2044-byte user EEPROM range (`0x0000`–`0x01FE`, 511 blocks) with full post-write read-back verification. Chip configuration and lock bits are never modified.
- **Settings**
  - Theme (System / Light / Dark), language (System / English / Chinese, applied on restart), cat line-art toggle, Start with Windows, and tray icon visibility.
  - OSD content mode (Icon only / Icon + title / Title only), duration (`200`–`2000 ms`), scale (`50%`–`200%`), and Caps Lock indicator toggle, with live preview while adjusting sliders.
  - Quick buttons to open the config directory or restore defaults.

### Background Service, Tray & Custom OSD Icons

- **Two-process design**: `MeowBox.Controller.exe` is only needed while editing settings. Closing the window leaves `runtime\worker\MeowBox.Worker.exe` running in the background for input listeners, power management, tray menu, and OSD.
- **System tray**: Left-click opens the main window. Right-click opens a native Win32 menu to switch performance modes (following the active AC/Battery cycle order), change the Auto Power Saver threshold or charge limit, or exit the service.
- **Acrylic OSD & icon replacement**: On Windows 11, the OSD uses native Acrylic blur and rounded corners, updating in place on rapid presses to prevent flicker. All 19 built-in icons live in `assets/osd/` next to the application:

![Built-in OSD Icons](screenshots/osd-icons.png)

To customize an icon, replace the matching `.png` in `assets/osd/` (transparent-background monochrome PNGs work best; non-transparent pixels are automatically tinted for light and dark themes) and restart the background service.

### Installation & Runtime Requirements

Releases ship as **Portable ZIP** and **MSI installer** packages, each available in framework-dependent (default) and self-contained variants:

- **Framework-dependent (recommended, smaller)**: requires **.NET 8 Desktop Runtime (x64)** and **Windows App Runtime (x64, 1.7 or newer)**.
- **Self-contained**: bundles both runtimes and runs out of the box.

In the default framework-dependent package, `runtime\worker\` contains only 5 managed DLLs at its root (`WinRT.Runtime.dll` and `Microsoft.Windows.SDK.NET.dll` are not required).

### Configuration, Permissions & Safety

- **Config file**: `%LocalAppData%\MeowBox\config.json` (single schema: `Theme`, `Preferences`, `Touchpad`, `Keys`, `Mappings`).
- **NFC factory backup**: `%LocalAppData%\MeowBox\nfc-backups\original-factory.bin`.
- **Permissions**: `MeowBox.Controller.exe` runs as a standard user. `MeowBox.Worker.exe` launches via an elevated Windows Scheduled Task (`MeowBoxWorker.Runtime`, plus `MeowBoxWorker` when sign-in autostart is enabled) so WMI, private HID, and `NTAG5Driver` access work without repeated UAC prompts.
- **No bundled kernel drivers**: Meow Box does not ship or install third-party kernel drivers; it uses standard Windows WMI/HID/COM APIs and the OEM-installed `NTAG5Driver`.

### Building from Source

Requirements: Windows 10/11 (x64) and .NET 8 SDK.

```powershell
# Local debug build -> build/bin/MeowBox/
dotnet build .\src\MeowBox.Controller\MeowBox.Controller.csproj -c Debug

# Release package -> artifacts/MeowBox/ (optional switches: -Zip, -Msi, -SelfContained)
.\build.ps1
```

### Release History

#### v4.0.0

- Redesigned the main interface, light/dark themes, and application icon
- Added the NFC page to read and write the touchpad's built-in NFC tag, with factory restore support
- Added separate AC and battery cycle orders and default modes for all four performance modes, plus Windows Energy Saver sync and persistent charge limits
- Added direct shortcut recording, and updated the system tray menu and frosted Acrylic OSD
- Trimmed background service and portable package dependencies to reduce overhead

<details>
<summary>Earlier releases (v1.0.0 – v3.3.0)</summary>

- **v3.3.0**: Refined UI layout and controls; added Caps Lock OSD toggle, touchscreen toggle action, and version display in Settings.
- **v3.2.0**: Fixed touchpad deep-press "Never" threshold and charge limit persistence across sleep; added `-SelfContained` build option.
- **v3.1.0**: Removed Windows power plan integration; added separate threshold and haptic strength controls for light and deep presses.
- **v3.0.0**: Added integrated hardware/software power management, Auto Power Saver, custom mode cycle order, Chinese IME search fix, and redrawn OSD icons.
- **v2.2.0**: Suppressed edge-press clicks only on sides with an active edge-slide mapping.
- **v2.1.0**: Integrated OSD into custom actions and exposed all five hardware modes (Power Saver, Silent, Smart, Turbo/Beast).
- **v2.0.0**: Added left/right edge slides, five-finger pinch gestures, performance mode cycling, and Smart Charging limits (dropped Xiaomi PC Manager compatibility).
- **v1.0.0**: Initial release with OEM key remapping, touchpad deep/corner press actions, key chords, OSD, and Portable/MSI builds.

</details>

### License & Credits

- License: **GPL-3.0** (see [LICENSE](LICENSE))
- Application icon: [Flaticon](https://www.flaticon.com/)
- Built-in OSD icons drawn by the author
