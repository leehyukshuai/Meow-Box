# Meow Box

[中文说明](#中文说明) | [English](#english)

| 键盘与屏幕提示 / Keyboard & OSD | 触控板 / Touchpad |
| :---: | :---: |
| ![键盘页与磨砂屏幕提示 / Keyboard & Frosted Acrylic OSD](screenshots/keyboard.jpg) | ![触控板页 / Touchpad](screenshots/touchpad.jpg) |

| 电池与性能模式 / Battery & Performance | 内置 NFC / Built-in NFC |
| :---: | :---: |
| ![电池页 / Battery & Performance](screenshots/battery.jpg) | ![NFC 页 / Built-in NFC](screenshots/nfc.jpg) |

## 中文说明

### 🐾 项目介绍

Meow Box 适用于 **Xiaomi Book Pro 14 2026**，可自定义厂商按键、触控板手势和 NFC 轻碰动作，管理性能模式与充电上限。触控板支持角区操作、重按、长按和五指手势。

> 当前的代码是基于作者之前的项目 [`Fn Mapping Tool`](https://github.com/leehyukshuai/Fn-Mapping-Tool) 针对 `Xiaomi Book Pro 14 2026` 进行单独适配得到的，如果你的机型不符合，可以前往 [`Fn Mapping Tool`](https://github.com/leehyukshuai/Fn-Mapping-Tool) 来获取支持的版本。

### ✨ 更新状况

#### **v4.0.0**

##### 主窗口与主题

- 应用图标、五个页面的导航和服务开关合并到一条 48 px 高的顶栏里，为下方的编辑区留出空间。支持 Mica 的 Windows 11 系统会显示原生云母背景。
- 深浅主题采用相同的层次。深色主题在暗底上放置蓝灰色卡片，浅色主题在白底上放置浅米色卡片。选中项和主要操作共用一种强调色，运行、警告和错误状态各有固定的提示色。
- 应用和托盘换用圆耳猫图标，页面保留简洁的线稿猫，触控板预览中央改用细线爪印。

##### 任务栏托盘菜单

- 左键单击托盘图标直接打开主窗口。右键打开原生 Win32 菜单，静谧、智能、极限、省电四档直接列在「仪表盘」和「自动省电」之间。分隔线划分菜单组，对勾标记当前档位。菜单按当前供电方式的循环顺序排列，未勾选参与循环的档位也能手动选择。
- 「自动省电」提供从不、20%、30%、40%、50%、60%、始终七档。「智能充电」可将充电上限切换为 60%、80%、90% 或 100%。菜单底部的「退出服务」可停止后台服务。

##### 按键映射与快捷键录制

- 「键盘」页直接列出电脑管家键、小爱键、设置键、投影键和性能模式键。选中按键后，可按类别浏览或搜索动作。选择「打开应用」时，可搜索已安装应用，绑定后列表直接显示应用名称。
- 选择「发送按键或快捷键」后，点击录制区并按下组合键，录制器会用键帽显示结果。单按 `Esc` 取消录制，保留原有绑定。遇到 `Win + H` 等被系统截获的快捷键，可在「手动微调」中分别指定修饰键和主键。
- 小爱键可保持启用并显示「未选择动作」，此时服务接收按键事件但不执行动作。关闭映射后显示「已禁用」，服务跳过该映射。连续编辑时，程序合并短时间内的变更，并在后台异步保存。

##### 性能模式与充电

- 在「电池」页切换「插电 / 离电」，分别设置两套循环顺序。勾选要参与循环的档位，用左右按钮自由调整全部四档的顺序。要将省电设为默认档，勾选「省电」并把它移到最左侧。四张等宽卡片之间的箭头表示循环方向，左侧的四个模式按钮可直接切换档位。
- 切换供电方式时，从左到右第一个勾选的档位是默认档。拔电时若已满足自动省电条件，则优先进入省电模式。插电时也可以手动选择省电，或把它加入插电循环。
- 切换时，界面和屏幕提示先显示所选档位，后台再写入并核对硬件状态。快速连续切换时，以最后一次选择为准，减少固件回报旧状态造成的档位回跳。
- 开启「同步 Windows 节能模式」后，进入或退出省电档时会同步切换系统节能模式。开启「持久设置充电上限」后，下次开机保留当前上限，关闭时恢复到 100%。

##### 触控板与内置 NFC

- 触控板画布常显。点击左上角或右上角即可编辑该角区的动作，再点同一区域可在重按和长按之间切换。点击两侧边缘可设置滑动动作。服务运行时，画布实时显示触点和压力，复用触点图形以减少重复分配。
- 轻按和重按可分别调整触发阈值与振动反馈强度。调整后可直接在触控板上试按，对照压力读数感受反馈。
- 「NFC」页可读取 Xiaomi Book Pro 14 2026 触控板内置的 NTAG5332 标签，写入 Wi-Fi 连接信息、网址、联系人名片或文字便签等内容。手机轻碰后的实际响应取决于手机系统。
- 程序会在首次写入前自动备份原始内容。已有备份且当前内容与备份不同时，轻碰动作选择器会显示「恢复出厂默认」。确认后将还原首次修改前保存的内容。

##### 屏幕提示与服务设置

- 屏幕提示（OSD）使用 Windows 原生 Acrylic 模糊背景。服务运行时，在「设置」页拖动大小或持续时间滑块，即可预览调整后的提示。
- 「开机自动启动」单独控制登录 Windows 时是否启动后台服务，不影响当前运行状态。服务停止时，键盘、触控板、电池和 NFC 页会显示统一提示条，可从右上角启动服务。

##### 后台运行与便携包

- 后台 Worker 通过事件接收厂商按键、供电变化和配置更新，空闲时无需反复轮询这些状态。开机任务管理和已安装应用扫描直接调用 Windows COM 接口，省去启动并等待 PowerShell 的开销。
- 飞行模式切换改用 Windows 无线电管理 COM 接口。默认便携包的 Worker 根目录仅保留 5 个 DLL，移除了 `WinRT.Runtime.dll` 和 `Microsoft.Windows.SDK.NET.dll`，减少了随包分发的依赖。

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

##### Main window and themes

- A single 48 px title bar combines the app icon, navigation for all five pages and the service control, leaving more room for editing. Windows 11 uses its native Mica backdrop where supported.
- Both themes use the same visual hierarchy. Dark mode places blue-gray cards on a dark background, and light mode places pale beige cards on white. Selections and primary actions share one accent color, with consistent colors for service status, warnings and errors.
- The app and tray icons now feature a cat with rounded ears. The pages retain the simple cat line drawings, and a fine-line paw print sits at the center of the touchpad preview.

##### System tray menu

- Left-click the tray icon once to open the main window. Right-click for a native Win32 menu with Quiet, Smart, Extreme and Power Saver directly between **Dashboard** and **Auto Power Saver**. Separators group the commands, and a check mark identifies the active mode. The menu follows the cycle order for the current power source. You can still select modes excluded from the cycle.
- Set **Auto Power Saver** to Never, 20%, 30%, 40%, 50%, 60% or Always. **Smart Charging** sets the charge limit to 60%, 80%, 90% or 100%. **Exit Service** at the bottom stops the background service.

##### Key mappings and shortcut recording

- **Keyboard** lists the PC Manager, XiaoAi, Settings, Projection and Performance mode keys. Select a key, then browse actions by category or search by name. To open an app, search the installed app picker and select a target. Its name appears in the mapping list.
- To send a key or shortcut, click the recorder and press the combination. The recorder displays the keys as keycaps. Press `Esc` alone to cancel and keep the existing binding. For shortcuts Windows intercepts, such as `Win + H`, use **Manual tweak** to set the modifiers and primary key separately.
- The XiaoAi key can stay enabled with **No action selected**. The service receives the key event and takes no action. Turning the mapping off shows **Disabled** and tells the service to skip it. The app batches edits made in quick succession and saves them asynchronously in the background.

##### Performance modes and charging

- On **Power**, switch between **AC** and **Battery** to edit two independent cycles. Check the modes to include and use the left and right buttons to reorder all four modes. To make **Power Saver** the default, check it and move it to the far left. Arrows between the four equal-width cards show the cycle direction. Use the four mode buttons on the left to switch modes directly.
- When the power source changes, the first checked mode from the left becomes the default. Auto Power Saver takes priority if its conditions are met when you unplug. While plugged in, you can select Power Saver manually or include it in the AC cycle.
- The interface and on-screen display show your selection immediately while the service applies it and checks the hardware state in the background. When you switch quickly, the latest selection takes precedence to reduce jumps caused by delayed firmware reports.
- Enable **Sync Windows Energy Saver** to switch the system setting on and off as you enter and leave Power Saver. **Persist charge limit** keeps the current limit at the next boot. With this option off, the limit resets to 100% at boot.

##### Touchpad and built-in NFC

- The touchpad canvas stays visible. Click either upper corner to edit its action, then click it again to switch between deep press and long press. Click either edge to configure sliding gestures. While the service runs, the canvas shows contacts and pressure in real time and reuses contact visuals to reduce allocations.
- Set trigger thresholds and vibration strength separately for light and deep presses. Try pressing the touchpad after each change to compare the feedback with the pressure reading.
- **NFC** reads the NTAG5332 tag built into the Xiaomi Book Pro 14 2026 touchpad. You can write Wi-Fi connection details, a URL, a contact card or a text note, among other options. How a phone responds to a tap depends on its operating system.
- The app automatically backs up the original contents before the first write. When a backup exists and the current contents differ, the tap action picker offers **Restore factory default**. Confirm to restore the contents saved before the first change.

##### On-screen display and service settings

- The on-screen display (OSD) uses native Windows Acrylic blur. While the service is running, move the size or duration slider in **Settings** to preview the result.
- **Start with Windows** controls whether the background service starts at sign-in, independently of its current state. When the service stops, Keyboard, Touch, Power and NFC show the same banner. You can start the service from the upper-right corner.

##### Background service and portable package

- The Worker receives OEM key events, power changes and configuration updates through notifications, avoiding repeated polling for these changes while idle. Startup task management and installed app discovery call Windows COM interfaces directly, eliminating the wait for a PowerShell process.
- Airplane mode now uses the Windows Radio Management COM interfaces. The default portable package ships just five DLLs in the Worker root directory. Removing `WinRT.Runtime.dll` and `Microsoft.Windows.SDK.NET.dll` reduces the size of the package.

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
