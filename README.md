# Meow Box

[中文说明](#中文说明) | [English](#english)

![screenshot 1](screenshots/keyboard.png)

![screenshot 2](screenshots/touchpad.png)

![screenshot 3](screenshots/battery.png)

## 中文说明

### 🐾 项目介绍

Meow Box 适用于 **Xiaomi Book Pro 14 2026**，可自定义厂商按键、触控板手势和 NFC 轻碰动作，管理性能模式与充电上限。触控板支持角区操作、重按、长按和五指手势。

> 当前的代码是基于作者之前的项目 [`Fn Mapping Tool`](https://github.com/leehyukshuai/Fn-Mapping-Tool) 针对 `Xiaomi Book Pro 14 2026` 进行单独适配得到的，如果你的机型不符合，可以前往 [`Fn Mapping Tool`](https://github.com/leehyukshuai/Fn-Mapping-Tool) 来获取支持的版本。

### ✨ 更新状况

#### **v4.0.0**

- 插电和离电可分别设置性能模式的循环顺序。切换供电方式时，首个勾选项为默认档。拔电时若满足自动省电条件，则优先进入省电模式。
- 插电时也能使用省电模式，可选同步 Windows 节能模式。右键单击托盘图标即可切换四档性能模式、调整自动省电阈值和充电上限。
- 新增触控板 NFC 页面，可写入网址、联系人等内容，也可恢复首次修改前保存的标签内容。

#### **v3.3.0**

- 优化了界面布局和控件交互
- 加入了大小写切换提示开关
- 加入了关闭或重新开启触摸屏的按键动作
- 在设置页显示当前版本号

#### **v3.2.0**

- 修复了触控板重按永不触发失效的问题
- 修复了充电阈值在电脑休眠后失效的问题
- 加入了 self-contained 的构建选项

#### **v3.1.0**

- 移除了 Windows 电源计划集成，避免修改亮度等系统设置
- 为触控板轻按和重按模式加入更精细的触发阈值与反馈力度调节

#### **v3.0.0**

- 引入了软硬件集成的电源管理策略
- 加入了自动省电设置
- 加入了电源模式循环顺序的自定义选项
- 修复了动作和应用搜索界面无法输入中文的 bug
- 优化了界面 UI 和配色，加入了猫猫装饰，重绘了 OSD 图案

#### **v2.2.0**

- 优化了触控板左右边缘滑动区域的点击处理：只有在该侧配置了滑动映射时，才会屏蔽按压触发的点击，避免边缘滑动误触；轻触和双击轻触保持正常

#### **v2.1.0**

- 修复了 OSD 显示的逻辑问题，将 OSD 纳入为自定义动作的子模块
- 暴露了厂商的五种硬件模式：省电模式、静谧、智能、极速 / 狂暴（分别对应离电和插电情况）

#### **v2.0.0**

> [!WARNING]
>
> 本版本集成了小米电脑管家的除了互联生态之外的大部分重要功能，因此*不再兼容*小米电脑管家。

- 增加了触控板左右区域边缘滑动的功能，可以映射为亮度和音量调节，还有死区防误触
- 增加了触控板五指内收和外展的自定义动作，相比于重按更加方便好用
- 增加了厂商设置的三种性能模式：静谧、智能和狂暴模式，可通过快捷键循环切换
- 增加了智能充电的功能，通过设置充电上限，更好的保护锂电池健康度
- 删去了过于细节的自定义选项，界面更简洁

#### **v1.0.0**

- 触控板自定义动作，支持 **全局重按**、**左上角重按 / 长按**、**右上角重按 / 长按**
- 厂商按键自定义动作，可自定义 **小爱键、管家键、设置键、投屏键** 等 OEM 按键
- 发送标准按键的功能现在不仅支持发送单键，也支持发送 **组合键**
- 重绘了 **Caps Lock / Backlight / Microphone / Fn Lock** 的 OSD 显示，更美观克制
- 有更贴合这台机器的默认配置与界面流程，省去了预设和配置的操作
- 添加了随系统启动的选项，开机启动更加即时快速
- 支持 Portable 和 Msi 两种运行方式，可以从 [release 界面](https://github.com/leehyukshuai/Meow-Box/releases/tag/v1.0.0) 进行下载

### 🧩 项目说明

#### 📁 项目结构

- `src/MeowBox.Controller/` — WinUI 3 控制器
- `src/MeowBox.Worker/` — 后台 Worker
- `src/MeowBox.Core/` — 共享模型、服务、IPC
- `src/MeowBox.Setup/` — WiX 安装包工程
- `assets/` — 应用资源
- `build/` — 中间产物
- `artifacts/` — 最终发布产物

#### 🧱 运行时要求

默认构建产物是 **framework-dependent**，体积更小。

目标电脑如果没装运行时，需要先安装：

- **.NET 8 Desktop Runtime x64**
- **Windows App Runtime x64（建议 1.7 或更新）**

#### 🔨 构建

日常本地调试直接用：

```powershell
dotnet build .\src\MeowBox.Controller\MeowBox.Controller.csproj -c Debug
```

默认会把可直接运行的二进制统一放到：

- `build/bin/MeowBox/`
- `build/bin/MeowBox/runtime/worker/`

发布时使用：

```powershell
.\build.ps1
```

可选参数：

- `-Version 4.0.0` — 覆盖版本号，默认读取 `Directory.Build.props`，同步用于程序、压缩包和安装包
- `-Zip` — 额外生成 Portable zip 包
- `-Msi` — 额外生成 MSI 安装包
- `-SelfContained` — 生成自包含包，内置 .NET 和 Windows App SDK 运行时

示例：

```powershell
.\build.ps1 -Zip
.\build.ps1 -Msi
.\build.ps1 -Zip -Msi
.\build.ps1 -Zip -SelfContained
```

本地构建输出：

- `build/bin/MeowBox/`
- `build/bin/MeowBox/runtime/worker/`

发布输出：

- `artifacts/MeowBox/`
- `artifacts/MeowBox-portable-v<version>.zip`
- `artifacts/MeowBox-setup-v<version>.msi`

使用 `-SelfContained` 时，发布名称会标注为 self-contained：

- `artifacts/MeowBox-self-contained/`
- `artifacts/MeowBox-self-contained-portable-v<version>.zip`
- `artifacts/MeowBox-self-contained-setup-v<version>.msi`

### 🎨 版权相关

- 协议：**GPL-3.0**（见 `LICENSE`）
- 应用 icon 来源：
  - [https://www.flaticon.com](https://www.flaticon.com/)
- OSD 图标均为作者本人绘制

---

## English

### 🐾 Project introduction

Meow Box lets you customize OEM keys, touchpad gestures and NFC tap actions on the **Xiaomi Book Pro 14 2026**. You can also manage performance modes and charging limits. Touchpad controls include corner actions, deep presses, long presses and five-finger gestures.

> The current codebase is a standalone adaptation of the author's previous project, [`Fn Mapping Tool`](https://github.com/leehyukshuai/Fn-Mapping-Tool), specifically tailored for `Xiaomi Book Pro 14 2026`. If your device does not match, you can use [`Fn Mapping Tool`](https://github.com/leehyukshuai/Fn-Mapping-Tool) for the supported version instead.

### ✨ Release status

#### **v4.0.0**

- Set separate performance mode cycles for AC and battery power. When the power source changes, the first checked mode becomes the default. Auto Power Saver takes priority when you unplug and its conditions are met.
- Use Power Saver while plugged in and optionally sync it with Windows Energy Saver. Right-click the tray icon to switch between all four modes, adjust the Auto Power Saver threshold or set a charge limit.
- Use the new NFC page to write a URL, contact card or other content to the touchpad tag, or restore the content saved before the first change.

#### **v3.3.0**

- Improved the interface layout and controls
- Added a Caps Lock indicator toggle
- Added an action to turn the touchscreen off or back on
- Added the current version to Settings

#### **v3.2.0**

- Fixed an issue where touchpad deep press could stop triggering permanently
- Fixed an issue where the charging threshold could stop working after the PC resumed from sleep
- Added a self-contained build option

#### **v3.1.0**

- Removed Windows power plan integration to avoid changing brightness and other system settings
- Added finer controls for trigger thresholds and feedback strength in the touchpad light-press and deep-press modes

#### **v3.0.0**

- Introduced a software-and-hardware integrated power management strategy
- Added the Auto Power Saver setting
- Added customization options for the power mode cycle order
- Fixed Chinese input in the action and application search interfaces
- Refined the UI and color palette, added cat decorations, and redrew the OSD artwork

#### **v2.2.0**

- Refined click handling for the left and right touchpad edge-slide regions: press-triggered clicks are suppressed only on the side that actually has an edge-slide mapping, which avoids accidental clicks during edge sliding while keeping tap and double-tap behavior intact

#### **v2.1.0**

- Fixed the OSD logic issue by making OSD an intrinsic submodule of custom actions
- Fully exposed the vendor's five hardware modes: **Power Saver**, **Silent**, **Smart**, and **Turbo / Beast** for battery and plugged-in states respectively

#### **v2.0.0**

> [!WARNING]
>
> This release integrates most of the major Xiaomi PC Manager features except the interconnect ecosystem, so it is *no longer compatible* with Xiaomi PC Manager.

- Added left and right touchpad edge-slide regions, which can be mapped to brightness and volume adjustment, and there is also a dead zone to prevent accidental triggering
- Added customizable five-finger pinch-in and pinch-out touchpad actions, which are more convenient to use than deep press in many cases
- Added the three vendor performance modes: **Silent**, **Smart**, and **Beast**, with configurable shortcut cycling
- Added **Smart charging**, with configurable charge limits to better protect long-term lithium battery health
- Removed overly granular customization options for a cleaner and simpler UI

#### **v1.0.0**

- Custom touchpad actions with **global deep press**, **left-top deep press / long press**, and **right-top deep press / long press**
- Custom OEM key actions for **XiaoAi key, Manager key, Settings key, Projection key**, and similar vendor keys
- Standard-key sending now supports both single keys and **key chords**
- Redesigned **Caps Lock / Backlight / Microphone / Fn Lock** OSD with a cleaner and more restrained look
- A default configuration and UI flow tailored to this device, without preset/model setup steps
- Added startup-with-Windows support for faster and earlier launch after sign-in
- Both Portable and MSI distributions are available on the [release page](https://github.com/leehyukshuai/Meow-Box/releases/tag/v1.0.0)

### 🧩 Project details

#### 📁 Project layout

- `src/MeowBox.Controller/` — WinUI 3 controller
- `src/MeowBox.Worker/` — background worker
- `src/MeowBox.Core/` — shared models, services, IPC
- `src/MeowBox.Setup/` — WiX installer project
- `assets/` — application assets
- `build/` — intermediate outputs
- `artifacts/` — final distributables

#### 🧱 Runtime requirements

The default build output is **framework-dependent**, which keeps the package smaller.

If the target PC does not already have the required runtime installed, add these first:

- **.NET 8 Desktop Runtime x64**
- **Windows App Runtime x64 (1.7 or newer recommended)**

#### 🔨 Build

For everyday local debugging, use:

```powershell
dotnet build .\src\MeowBox.Controller\MeowBox.Controller.csproj -c Debug
```

This produces a directly runnable local layout under:

- `build/bin/MeowBox/`
- `build/bin/MeowBox/runtime/worker/`

For release packaging, use:

```powershell
.\build.ps1
```

Optional arguments:

- `-Version 4.0.0` — overrides the version in `Directory.Build.props` for the application, archive and installer
- `-Zip` — also builds a Portable zip
- `-Msi` — also builds an MSI installer
- `-SelfContained` — builds a self-contained package with bundled .NET and Windows App SDK runtimes

Examples:

```powershell
.\build.ps1 -Zip
.\build.ps1 -Msi
.\build.ps1 -Zip -Msi
.\build.ps1 -Zip -SelfContained
```

Local build outputs:

- `build/bin/MeowBox/`
- `build/bin/MeowBox/runtime/worker/`

Release outputs:

- `artifacts/MeowBox/`
- `artifacts/MeowBox-portable-v<version>.zip`
- `artifacts/MeowBox-setup-v<version>.msi`

With `-SelfContained`, release names are marked as self-contained:

- `artifacts/MeowBox-self-contained/`
- `artifacts/MeowBox-self-contained-portable-v<version>.zip`
- `artifacts/MeowBox-self-contained-setup-v<version>.msi`

### 🎨 Copyright

- License: **GPL-3.0** (see `LICENSE`)
- Application icon attribution:
  - [https://www.flaticon.com](https://www.flaticon.com/)
- All OSD icons are drawn by the author
