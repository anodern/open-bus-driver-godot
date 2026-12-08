# 移动端输入适配设计方案

> 日期：2026-12-06。状态：**已实施（2026-12-07，阶段 1 + 阶段 2 主体；2026-12-08 踏板默认改为键盘式按住）；见 §11**。
> 适用范围：Godot 4.8 beta1 + C#（.NET 10.0）移动端运行（手机端已可启动并加载线路）。
> 架构约束：遵循 `AGENTS.md` — `src/core/` 禁止 `using Godot`（必须可被 `tools/BusDriver.Smoke` 无头编译与单测）；不破坏现有桌面键鼠/手柄路径及既有无头回归场景；驾驶层保持 Simulation-first。

---

## 1. 目标与设计原则

1. **复用已有输入预留接口，零侵入物理层**：
   - `VehicleController` 已通过 `IVehicleInputSource`（`src/vehicle/input/IVehicleInputSource.cs`）和 `VehicleCommandState`（`src/vehicle/input/VehicleCommandState.cs`）完成输入解耦。
   - 移动端输入仅作为新的 `IVehicleInputSource` 实现及 UI/相机适配接入，**不修改 `src/vehicle/physics/` 核心动力学逻辑**。
2. **纯逻辑与 Godot 表现分离**：
   - 参考 `src/core/vehicle/input/KeyboardPedalRamp.cs` 的先例，将虚拟方向盘转角积分/回正、重力倾斜滤波/死区/校准、滑动踏板映射、UI→物理帧边沿命令锁存等纯数学/状态机放在 `src/core/vehicle/input/`，零 Godot 依赖，由 `BusDriver.Smoke` 直接回归。
3. **充分发挥 Godot 4.8 原生能力，规避移动端多点触控陷阱**：
   - 菜单与弹窗继续受益于 Godot 原生触摸→鼠标仿真；
   - 驾驶操控直接基于 `InputEventScreenTouch` / `InputEventScreenDrag` 的 `Index` 手指跟踪，避免单指仿真与 `TouchScreenButton` 布局/穿透缺陷。
4. **多输入源无缝共存与热切换**：
   - 手机连接蓝牙手柄或外接键盘时无需重启场景即可无缝接管，断连后触屏立即恢复。
5. **HUD 防遮挡与安全区（SafeArea）原生适配**：
   - 解决现有 `VehicleInfoCard`（左下）与 `RouteAdvisorView`（右下）占用移动端双拇指区的问题，并避开刘海/挖孔/底部手势条。

---

## 2. 现有代码基线与接入点盘点

| 模块 | 现有文件 | 现状与移动端缺口 |
|---|---|---|
| 驾驶输入接口 | `src/vehicle/input/IVehicleInputSource.cs`<br>`src/vehicle/input/VehicleCommandState.cs`<br>`src/vehicle/physics/VehicleInputState.cs` | 已定义 `Poll(input, commands, delta)`、`ProvidesAnalogSteering` 与 12 项离散车辆命令（门/灯/转向灯/双闪/雨刮/缓速器/排气制动/驻车制动/点火/喇叭）；尚无触屏输入源与多源融合器。 |
| 默认输入实现 | `src/vehicle/input/GodotVehicleInputSource.cs`<br>`src/core/vehicle/input/KeyboardPedalRamp.cs` | 仅轮询键鼠与手柄；`KeyboardPedalRamp` 已做平滑斜率限制（默认油门上限 80%、刹车上限 65%），可直接复用于触屏“按钮踏板模式”。 |
| 转向控制器 | `src/vehicle/physics/steering/SteeringController.cs` | `analogSteering == true` 走 `UpdateAnalog`（速率限幅直接跟随）；`false` 时按 `SteerLeft`/`SteerRight` 走 ETS 风格键盘滤镜（低速大转角、高速限幅、行进回正、反打加速）。两种路径恰好分别对应触屏**方向盘/重力**与**左右按键**。 |
| 车辆装配与换车 | `src/game/RouteDriveTestScene.cs` | `VehicleController` 缺省自建 `GodotVehicleInputSource`；运行时 `SwapVehicle` 替换 `_vehicle` 实例，需保证输入源与触控覆盖层同步重绑到新车辆。 |
| 相机控制 | `src/vehicle/camera/VehicleMultiViewCamera.cs` | **阻塞项**：`UpdateMouseMode()` 在 Cockpit/Bumper 强设 `Input.MouseModeEnum.Captured`；Orbit 旋转绑定鼠标右键、缩放绑定滚轮；视角切换绑定数字键 `1..8`。 |
| 驾驶 HUD | `src/ui/Vehicle/VehicleInfoCard.cs`（Layer 9）<br>`src/ui/Hud/GameHudView.cs`（Layer 10）<br>`src/ui/Hud/RouteAdvisorView.cs` | `VehicleInfoCard`（328×378）锚定**左下**，`RouteAdvisorView`（300×336）锚定**右下**，与手机横屏双拇指操控区完全重叠。 |
| 覆盖层与返回键 | `src/ui/Map/RouteMapOverlay.cs`（Layer 20）<br>`src/ui/Pause/PauseMenuOverlay.cs`（Layer 130）<br>`src/ui/UiRouter.cs` | 仅响应 `Esc`（`ui_cancel`）与 `M` 键，未处理移动端 `NotificationWMGoBackRequest` 系统返回手势。 |
| 响应式度量 | `src/ui/UiMetrics.cs` | 仅按 `viewportHeight / 1080` 计算缩放（`[0.75, 2.0]`），未读取 `DisplayServer.GetDisplaySafeArea()` 安全区与 `ScreenGetDpi()` 物理尺寸下限。 |
| 设置与持久化 | `src/core/console/ConsoleCvarDefaults.cs`<br>`src/ui/Common/UiSettings.cs`<br>`src/ui/Options/OptionsScreen.cs` | 统一通过 cvar 写入 `config.cfg`；`OptionsScreen` 与 `PauseMenuOverlay` 的 Controls 页当前仅展示只读键位列表。 |
| 工程配置 | `project.godot` | 尚未配置 `[display]` 移动端横屏方向锁定与 `[input_devices]` 传感器/触摸调试项。 |

---

## 3. 分层架构与目录规划

### 3.1 推荐新增/改造文件

```text
src/core/vehicle/input/               # 纯 C#（无 Godot 依赖，进 BusDriver.Smoke）
  TouchInputConfig.cs                 # 枚举与参数：SteerMode / PedalMode / 灵敏度 / 死区 / 滤波系数
  TouchCommandLatch.cs                # UI 线程触发的边沿/电平命令锁存，按物理步消费一次
  TouchSteeringWheelMath.cs           # 虚拟方向盘多圈角度积分、限位与随速回正算法
  TouchTiltSteeringMath.cs            # 重力向量投影、低通滤波、零点校准、死区与非线性映射
  TouchPedalSliderMath.cs             # 滑动踏板归一化与死区/曲线整形

src/vehicle/input/                    # Godot 适配层
  TouchVehicleInputSource.cs          # IVehicleInputSource 实现：汇聚触控状态 + Input.GetGravity()
  CompositeVehicleInputSource.cs      # 融合 GodotVehicleInputSource + TouchVehicleInputSource

src/ui/Touch/                         # 触控 UI 层（CanvasLayer Layer = 15）
  TouchControlsState.cs               # 统一判定当前是否启用触控布局（cvar + 设备探测 + 事件广播）
  TouchControlsOverlay.cs             # 主触控层容器，管理 SafeArea、三区布局、显隐与车辆/场景绑定
  TouchWidgetBase.cs                  # 多点触控 Control 基类：按 fingerIndex 捕获/释放并 AcceptEvent()
  TouchSteerButtonsWidget.cs          # 左右转向键（支持手指滑过 Passby 切换）
  TouchSteeringWheelWidget.cs         # 矢量 _Draw() 虚拟方向盘（支持多圈拖动 + 同步车轮回正反馈）
  TouchPedalWidget.cs                 # 混合模拟/按钮踏板（支持竖滑开度控制 + 压力条反馈）
  TouchGearStripWidget.cs             # 纵向 D/N/R 挡位条（手动挡车自动切 G+/G- 与离合）
  TouchActionDrawerWidget.cs          # 车载功能折叠抽屉（大灯/双闪/雨刮/缓速器/排气制动/喇叭/点火）
```

### 3.2 CanvasLayer 层级关系

保持与现有 UI 栈完全一致的遮挡语义：

| Layer | 节点 | 说明 |
|---:|---|---|
| 8 | `VehicleMirrorRig` | PIP 后视镜 |
| 9 | `VehicleInfoCard` | 车辆仪表（触屏激活时切顶部紧凑布局） |
| 10 | `GameHudView` | 路线建议卡/小地图/顶部消息（触屏激活时切顶部紧凑布局） |
| **15** | **`TouchControlsOverlay`** | **移动端虚拟驾驶操控层（新增）** |
| 20 | `RouteMapOverlay` | 全屏/半屏路线地图（打开时覆盖触控层） |
| 100 | `DebugConsole` | 调试控制台（开启时 `ConsoleInputLock.Active` 同时清零触控输入） |
| 120 | `LoadingOverlay` | 跨场景加载遮罩 |
| 130 | `PauseMenuOverlay` | 暂停与内嵌选项菜单 |
| 140 | `ResultOverlay` / `ClassicResultOverlay` | 任务结算 |
| 150 | `HighScoreOverlay` | 高分榜 |
| 160 | `VehicleSelectionOverlay` | 选车窗口 |

---

## 4. Godot 原生能力选型与关键避坑

### 4.1 多点触控：为什么选自定义 `Control` 而非 `TouchScreenButton` / `Button`

1. **保持 `input_devices/pointing/emulate_mouse_from_touch = true`（Godot 默认）**：
   - 现有 `MainMenuScreen`、`MissionSelectScreen`、`OptionsScreen`、`PauseMenuOverlay`、`ResultOverlay`、`VehicleSelectionOverlay` 全部为标准 `Control` / `Button` / `ScrollContainer` / `LineEdit`，无需重写即可在触屏上点按和滚动。
2. **驾驶操控不能依赖 `Button`**：
   - `emulate_mouse_from_touch` 只会为单根主手指生成模拟鼠标事件；当右手按住油门踏板时，左手按下普通 `Button`（转向或转向灯）会无法触发或抢断焦点。
3. **驾驶操控不建议用 `TouchScreenButton`**：
   - `TouchScreenButton` 继承自 `Node2D` 而非 `Control`，无法接入项目现有的 `UiMetrics` 锚点、SafeArea 边距和矢量 `_Draw()` 风格；
   - 仅支持数字开关（on/off），无法表达虚拟方向盘转角和纵向滑动模拟踏板；
   - 不参与 `Control` GUI 事件消费链，触摸容易穿透到底层 `_UnhandledInput` 触发误拖相机。
4. **选定方案 — `TouchWidgetBase : Control`**：
   - 重写 `_GuiInput(InputEvent @event)`，直接处理 `InputEventScreenTouch` 与 `InputEventScreenDrag`：
     - 按下时若 `_capturedFinger == -1`，记录 `_capturedFinger = touch.Index` 并调用 `AcceptEvent()`；
     - 拖动/抬起时仅响应 `Index == _capturedFinger` 的事件并调用 `AcceptEvent()`；
     - 控件隐藏、离开树、场景暂停或 `ConsoleInputLock.Active` 激活时强制重置 `_capturedFinger = -1` 并归零输出，防止“卡油门/卡转向”。
   - 未命中任何触控控件的手指不会被消费，自然落入 `VehicleMultiViewCamera._UnhandledInput` 用于拖视角与双指捏合。

### 4.2 传感器、触觉、SafeArea、DPI 与系统生命周期

| 原生 API | 用途 | 关键处理细节 |
|---|---|---|
| `DisplayServer.IsTouchscreenAvailable()` | `g_touch_mode="auto"` 探测 | Android/iOS 真机返回 `true`；PC 端开启 `emulate_touch_from_mouse` 后也可返回 `true` 便于编辑器调试。 |
| `DisplayServer.GetDisplaySafeArea()` + `DisplayServer.WindowGetSize()` | 刘海/挖孔/圆角/手势条避让 | 在 `UiMetrics` 新增 `SafeMarginLeft/Top/Right/Bottom`（像素），在 `_Ready` 与 `SizeChanged` 时更新；屏幕旋转时自动重算。 |
| `DisplayServer.ScreenGetDpi()` | 物理点击热区保底 | 手机高分辨率（如 2400×1080、400+ DPI）下仅靠高度缩放可能导致按钮物理尺寸偏小；为触控按钮提供 `MinTouchPx = max(Px(designSize), dpi / 25.4f * 9.5f)`（约 9.5mm 保底）。 |
| `Input.GetGravity()`（回退 `Input.GetAccelerometer()`） | 重力倾斜转向 | 优先使用系统融合重力向量（抑制手持高频抖动）；结合 `DisplayServer.ScreenGetOrientation()` 判断 `Landscape` / `ReverseLandscape` 自动修正左右符号。 |
| `Input.VibrateHandheld(durationMs, amplitude)` | 触觉反馈 | 切挡、开关门、手刹、转向灯提供 10–15ms 低幅轻震；受 `g_touch_haptics` 开关控制。 |
| `MainLoop.NotificationWMGoBackRequest` | Android 返回键/侧滑返回 | 在 `PauseMenuOverlay`、`RouteMapOverlay`、`UiRouter` 中处理：优先关闭最顶层弹窗（选车/结算/选项/地图/控制台），局内无弹窗时弹出暂停菜单，菜单栈非空时 `Pop`。 |
| `DisplayServer.VirtualKeyboardGetHeight()` | 软键盘遮挡避让 | 高分榜输入玩家名（`GameHudView` / `ResultView` 的 `LineEdit`）弹出键盘时动态上移输入容器。 |
| `DisplayServer.ScreenSetKeepOn(true)` | 驾驶中防息屏 | 进入驾驶场景且触屏模式激活时开启，退出驾驶场景时恢复 `false`（尤其适配重力转向长时间不触屏）。 |

### 4.3 `project.godot` 建议新增配置

```ini
[display]
window/handheld/orientation=4 ; SensorLandscape（允许正向与反向横屏自动旋转）

[input_devices]
pointing/emulate_mouse_from_touch=true
; 仅在桌面开发调试触控时按需开启，不作为发行默认值：
; pointing/emulate_touch_from_mouse=false
```

---

## 5. 输入源接口与多源融合设计

### 5.1 `TouchVehicleInputSource` 与 `CompositeVehicleInputSource`

- `TouchVehicleInputSource : IVehicleInputSource`：
  - `Name => "Touch"`
  - `ProvidesAnalogSteering`：当且仅当当前触控转向模式为 `Wheel` 或 `Tilt` 时为 `true`；为 `Buttons` 时为 `false`。
  - `Poll(VehicleInputState input, VehicleCommandState commands, float delta)`：
    - 若 `ConsoleInputLock.Active` 或触控层不可见，清空内部状态并归零输出；
    - 转向：
      - `Buttons`：写入 `input.SteerLeft` / `input.SteerRight` 与 `input.Steer = right - left`（走 `SteeringController.UpdateKeyboardSimulation`）；
      - `Wheel`：用 `TouchSteeringWheelMath` 更新虚拟方向盘角度（传入当前 `ForwardSpeed` 做随速回正），写入 `input.Steer`；
      - `Tilt`：读取 `Input.GetGravity()` 经 `TouchTiltSteeringMath` 滤波/校准/死区后写入 `input.Steer`。
    - 踏板：
      - `Buttons`（默认，键盘 W/S 手感）：由按下状态驱动 `KeyboardPedalRamp.Step(...)`，避免点按即全力急刹；
      - `Slider`（可选）：由 `TouchPedalWidget` 竖滑位置经 `TouchPedalSliderMath` 输出 `[0, 1]` 连续模拟值，同步调用 `_pedals.TrackAnalog(...)`。
    - 离散命令：从 `TouchCommandLatch` 一次性取出本物理步内所有边沿标记 OR 写入 `commands`（`DoorToggle`、`LightsCycle`、`IndicatorLeft`、`IndicatorRight`、`HazardToggle`、`WiperCycle`、`RetarderUp`、`RetarderDown`、`EngineBrakeToggle`、`ParkingBrakeToggle`、`EngineStart`）以及 `input.ShiftUp`/`input.ShiftDown`；`commands.Horn |= _latch.HornHeld`。

- `CompositeVehicleInputSource : IVehicleInputSource`：
  - 持有 `GodotVehicleInputSource Primary` 与 `TouchVehicleInputSource Touch`。
  - 仲裁规则（每物理步）：
    1. 先 Poll `Primary` 与 `Touch` 到各自临时缓冲（或仅在 `Touch.IsActive` 时 Poll `Touch`）；
    2. **硬件优先热切换**：若 `Primary` 检测到任意键鼠/手柄模拟量超过死区或按键按下，本帧（及短暂保持窗口如 0.3s）转向与踏板由 `Primary` 主导；否则由 `Touch` 主导；
    3. **离散命令合并**：两边触发的边沿命令统一按位 OR 合并，确保外接手柄和触屏快捷按钮可同时使用；
    4. `ProvidesAnalogSteering` 取当前主导转向源的 `ProvidesAnalogSteering`。

- **场景接入与换车保持**（`src/game/RouteDriveTestScene.cs`）：
  - 在车辆创建后创建 `CompositeVehicleInputSource` 并绑定 `TouchControlsOverlay`；
  - 在 `SwapVehicle`（`RouteDriveTestScene.cs` 中替换 `_vehicle` 的路径）时将同一 `CompositeVehicleInputSource` 赋给 `newVehicle.InputSource`，并通知 `TouchControlsOverlay.BindVehicle(newVehicle)` 同步挡位类型（自动/手动/电驱）和车辆状态灯。

---

## 6. 驾驶触控布局与公交专属交互

### 6.1 三区布局草图（横屏，已扣除 SafeArea）

```text
+-------------------------------------------------------------------------+
| [||暂停] [视角] [镜]    <顶部仪表紧凑条 / 提示信息>    [路线紧凑卡+小图] [地图] [⚙] |
|                                                                         |
|                           自由触控区（空白处）                             |
|                     单指拖动：旋转/环视视角 · 双指捏合：缩放                 |
|                            双击：驾驶舱视角回正                            |
|                                                                         |
|  [<转向] [转向>]                                     [P 驻车] [门 开/关] |
|  +-------------+                                     [D]  +----+  +---+ |
|  |  ◀  |  ▶   |   (或 虚拟方向盘 / 重力[校准])        [N]  |刹车|  |油门| |
|  +-------------+                                     [R]  +----+  +---+ |
+-------------------------------------------------------------------------+
```

### 6.2 核心控件交互细则

1. **转向区（左下）**：
   - **左右按键（默认）**：左右两块紧邻热区，支持 **Passby 滑切**（同一根手指不抬起直接从左键滑到右键即平滑反打），走 ETS 风格 `SteeringController` 键盘模拟模型。
   - **虚拟方向盘**：自定义 `_Draw()` 矢量圆形方向盘，按手指相对圆心的角位移增量累计转角（支持 ±450° 多圈打满）；未触摸时读取 `VehicleController.Steering.CurrentSteer` 做随速回正渲染，手感与视觉闭环。
   - **重力倾斜**：左下仅保留小尺寸“校准零点”按钮（点按将当前手机横滚角设为 0°），空出左下视野。
2. **油门与刹车（右下）**：
   - 左刹车、右油门竖向排列。
   - **按键渐进模式（默认，2026-12-08 起）**：按住通过 `KeyboardPedalRamp` 缓升/缓降，手感与键盘 W/S 一致（油门最高 80%、刹车最高 65%，轻点不急刹）；踏板格内显示 HOLD 提示与开度柱。
   - **滑动模拟模式（可选）**：触点位于踏板高度的相对位置映射为 `[0, 1]` 开度；适合精确控制气压制动，但在移动端容易误触，需在 Options → Controls → PEDALS 切到 Slider。
3. **挡位控制（踏板左侧）**：
   - 自动挡 / 纯电 / 混动车型：三段式纵向 `D / N / R` 按钮，高亮当前挡位（对应 `VehicleController.Selector` 或自动触发所需 `ShiftUp`/`ShiftDown` 边沿）。
   - 纯手动挡车型（`TransmissionPreset.Automatic == false`）：自动切换为 `G+` / `G-` 换挡键与可展开离合滑条。
4. **公交停站场景感知提示**：
   - 监听 `GameHudSnapshot` / `RouteDriveController`：
     - 当 `DockingReady == true` 且驻车制动未拉起时，高亮脉冲提示 **`P 驻车`**；
     - 当驻车制动已拉起且 `Doors.CanOpen == true` 时，高亮脉冲提示 **`门 开/关`**；
     - 仅做视觉引导，不自动代操，严格保留 Simulation-first 玩法。
5. **车载功能折叠抽屉（右上 `⚙` 按钮展开）**：
   - 半透明网格浮层，不暂停物理，点击外部或再次点击图标收起：
   - 大灯（`LightsCycle`，显示当前 关/近/远 状态）、双闪（`HazardToggle`）、雨刮（`WiperCycle`，显示档位）、缓速器 `−` / `+`（`RetarderDown`/`RetarderUp`，显示当前级数）、排气制动（`EngineBrakeToggle`）、喇叭（`Horn`，按住持续发声）、引擎点火（`EngineStart`，熄火时顶部常驻小图标提示）。

---

## 7. HUD 防遮挡改造方案

当 `TouchControlsState.Active == true` 时，桌面底角 HUD 自动切换为**移动端顶部紧凑模式**（桌面端 `Active == false` 保持 100% 既有外观不变）：

1. **`VehicleInfoCard`（`src/ui/Vehicle/VehicleInfoCard.cs`）**：
   - 桌面模式：左下 `328×378` 圆形表盘 + 底部状态灯带。
   - 移动紧凑模式：移至 **左上角（暂停/视角按钮右侧）** 的横向精简条（约 `260×76` dp），保留：数字车速、挡位胶囊、转速/功率进度条、关键状态指示灯（转向灯/驻车/车门/ABS/缓速器）及气压/SOC 细条。
2. **`RouteAdvisorView`（`src/ui/Hud/RouteAdvisorView.cs`）**：
   - 桌面模式：右下 `300×336` 路线卡片。
   - 移动紧凑模式：移至 **右上角（地图/抽屉按钮左侧）**，压缩垂直高度（约 `240×170` dp），保留下一站名、剩余距离、停靠对齐状态、准点偏差与精简小地图；**点击小地图区域**可直接调用 `RouteMapOverlay.ToggleVisible()` 展开大图。
3. **Classic UI 兼容**：
   - 若玩家在移动端选择 `g_ui_style = "classic"`，`ClassicHudOverlay` 的底角元素同样避让 SafeArea；如空间冲突，选项页给出推荐 Modern HUD 的提示。

---

## 8. 相机触控改造（`src/vehicle/camera/VehicleMultiViewCamera.cs`）

1. **解除鼠标捕获锁定**：
   - 在 `UpdateMouseMode()` 中判断：若 `TouchControlsState.Active`（或 `DisplayServer.IsTouchscreenAvailable()`），强制保持 `Input.MouseModeEnum.Visible`，禁止进入 `Captured`。
2. **自由区域手势处理**（在 `_UnhandledInput` 中新增触屏分支，只接收未被 `TouchControlsOverlay` 消费的手指）：
   - 维护 `_touchPoints: Dictionary<int, Vector2>`（跟踪自由区域内的活跃手指）：
     - **单指拖动（`_touchPoints.Count == 1`）**：
       - `Orbit`：直接映射 `_orbitYaw` / `_orbitPitch`（灵敏度受 `g_touch_sensitivity` 控制）；
       - `Cockpit` / `Bumper`：直接映射环视 Yaw / Pitch；记录上次轻触时间与位置，**双击自由区域**平滑回正视角；
       - `RearFollow`：允许临时拖动环顾四周，抬手后可按平滑阻尼自动回正。
     - **双指捏合（`_touchPoints.Count == 2`）**：
       - 按两指欧氏距离变化量缩放 `_orbitDistanceTarget`（Orbit）、`_followDistanceTarget`（RearFollow）或 `Fov`（Cockpit/Bumper）。
3. **视角循环接口**：
   - 新增 `public VehicleCameraMode CycleDrivingMode()`：在 `RearFollow → Cockpit → Orbit → Bumper → Door` 间循环切换（跳过依赖 WASD 的 `Free` 调试视角），由顶部触控栏的视角按钮直接调用。

---

## 9. Cvar 配置项与选项页集成

沿用 `src/core/console/ConsoleCvarDefaults.cs` + `src/ui/Common/UiSettings.cs` 单一持久化路径（自动随 `config.cfg` 保存/加载）：

| Cvar 名称 | 类型 | 默认值 | 取值范围 / 说明 |
|---|---|---|---|
| `g_touch_mode` | String (`Saved`) | `"auto"` | `"auto"`（有触屏时自动启用）/ `"on"`（强制开启，便于桌面调试）/ `"off"`（强制关闭） |
| `g_touch_steer` | String (`Saved`) | `"buttons"` | `"buttons"`（左右键）/ `"wheel"`（虚拟方向盘）/ `"tilt"`（重力倾斜） |
| `g_touch_pedal` | String (`Saved`) | `"buttons"` | `"buttons"`（按住缓升，键盘 W/S 手感，默认）/ `"slider"`（滑动模拟踏板） |
| `g_touch_sensitivity` | Float (`Saved`) | `1.0` | `0.5 .. 2.0`，方向盘/重力/视角拖动灵敏度 |
| `g_touch_opacity` | Float (`Saved`) | `0.7` | `0.25 .. 1.0`，虚拟控件不透明度 |
| `g_touch_scale` | Float (`Saved`) | `1.0` | `0.75 .. 1.35`，虚拟控件尺寸倍率 |
| `g_touch_haptics` | Int (`Saved`) | `1` | `0` / `1`，按钮与状态切换震动反馈开关 |

- 在 `OptionsScreen` 与 `PauseMenuOverlay` 的 **Controls** 标签页中：
  - 当 `DisplayServer.IsTouchscreenAvailable()` 或 `g_touch_mode != "off"` 时，在键位表上方展示触控设置区，所有修改即时写入 cvar 并通知 `TouchControlsOverlay` 实时重排/切换，无需重进线路。

---

## 10. 分阶段实施路线与验证计划

### 阶段 1：MVP 可完整跑完线路
- [x] `src/core/vehicle/input/`：实现 `TouchInputConfig`、`TouchCommandLatch`、`TouchPedalSliderMath` 及 `BusDriver.Smoke` 单测（新增 `--touch-input-tests`）。
- [x] `src/vehicle/input/`：实现 `TouchVehicleInputSource`、`CompositeVehicleInputSource`，接入 `RouteDriveTestScene`（含 `SwapVehicle` 保持绑定）与 `MapDriveTestScene`。
- [x] `src/ui/UiMetrics.cs`：补充 SafeArea 四向内边距与基于 DPI 的最小热区换算。
- [x] `src/ui/Touch/`：实现 `TouchControlsState`、`TouchWidgetBase`、`TouchControlsOverlay`（Layer 15）— 包含左右转向键（支持 Passby）、油门/刹车、D/N/R 挡位、驻车制动、车门、左右转向灯及顶部暂停/视角/地图/后视镜按钮。
- [x] `VehicleInfoCard` 与 `RouteAdvisorView` 增加移动端顶部紧凑布局，避免与底部触控区重叠。
- [x] `VehicleMultiViewCamera` 适配触屏（禁用 `Captured`、单指拖视角、双指捏合缩放、`CycleDrivingMode()`）。
- [x] `PauseMenuOverlay` / `RouteMapOverlay` / `UiRouter` 接入 `NotificationWMGoBackRequest` 返回键支持；`project.godot` 配置横屏方向。

### 阶段 2：进阶模拟操控与配置完善
- [x] `src/core/vehicle/input/`：实现 `TouchSteeringWheelMath`、`TouchTiltSteeringMath` 并补充 `BusDriver.Smoke` 单测。
- [x] `src/ui/Touch/`：实现矢量 `TouchSteeringWheelWidget`、重力倾斜零点校准控件、混合模拟滑动踏板视觉压力条、`TouchActionDrawerWidget` 车载功能抽屉、停站 `DockingReady` 脉冲提示与 `Input.VibrateHandheld` 触觉反馈。
- [x] `ConsoleCvarDefaults` + `OptionsScreen` + `PauseMenuOverlay`：接入全部 `g_touch_*` cvar 与局内实时切换 UI；结算输入框增加软键盘高度避让与驾驶中 `ScreenSetKeepOn(true)`。

### 验证矩阵
1. **无头烟雾测试（`dotnet run --project tools/BusDriver.Smoke -- --touch-input-tests`）**：
   - 验证 `TouchCommandLatch` 跨帧锁存与单物理步消费不丢边沿、不连发；
   - 验证 `TouchSteeringWheelMath` 多圈积分、限幅及不同车速下的回正收敛；
   - 验证 `TouchTiltSteeringMath` 低通滤波、零点校准、死区、反横屏符号翻转；
   - 验证 `TouchPedalSliderMath` 边界夹紧与死区响应；
   - 复跑既有 `--vfs-mount-tests`、`VehicleDynamicsTest.tscn`、`VehicleSystemsTest` 确保零回归。
2. **桌面编辑器模拟验证**：
   - 控制台 `uset g_touch_mode on` + 开启 `emulate_touch_from_mouse`，验证按钮响应、停站开关门流程、相机拖拽/缩放、暂停/地图遮挡层级与 `vehicle` 控制台切车后操控不断连。
3. **移动端真机验证**：
   - 多指并发：左手持续转向 + 右手油门/刹车 + 第三指点转向灯或拖视角，确认无事件丢失、无卡键；
   - 刘海/挖孔/手势条 SafeArea 边距与正反横屏旋转切换；
   - 蓝牙手柄热插拔与触屏无缝切换；
   - Android 系统返回手势逐层关闭弹窗/暂停游戏。

---

## 11. 实施记录（2026-12-07）

### 11.1 新增/修改文件

| 层 | 文件 | 说明 |
|---|---|---|
| 纯逻辑 | `src/core/vehicle/input/TouchInputConfig.cs` | `g_touch_*` 解析、范围钳制、steer/pedal 枚举 |
| 纯逻辑 | `src/core/vehicle/input/TouchCommandLatch.cs` | UI 事件跨帧边沿锁存，每物理步 `Consume()` 一次；`Reset()` 清卡键 |
| 纯逻辑 | `src/core/vehicle/input/TouchPedalSliderMath.cs` | 竖向滑动 → 行程、死区、曲线、松手回位 |
| 纯逻辑 | `src/core/vehicle/input/TouchSteeringWheelMath.cs` | 多圈 ±450° 积分、限位、松手跟随 `Steering.CurrentSteer` |
| 纯逻辑 | `src/core/vehicle/input/TouchTiltSteeringMath.cs` | 重力投影、低通、零点校准、死区、反横屏符号 |
| Godot 输入 | `src/vehicle/input/TouchVehicleInputSource.cs` | `IVehicleInputSource`：按钮/方向盘/重力、滑动/渐进踏板、边沿命令 |
| Godot 输入 | `src/vehicle/input/CompositeVehicleInputSource.cs` | 硬件优先热切换（0.3 s 保持窗口），离散命令 OR 合并 |
| UI | `src/ui/Touch/TouchControlsState.cs` | `g_touch_mode` + 触屏探测 + cvar 订阅 |
| UI | `src/ui/Touch/TouchWidgetBase.cs` | 按 fingerIndex 捕获、`AcceptEvent()`、隐藏/暂停/失焦强制释放 |
| UI | `src/ui/Touch/TouchControlsOverlay.cs` | Layer 15 三区布局、SafeArea、顶部工具栏、反馈与紧凑 HUD 绑定 |
| UI | `src/ui/Touch/TouchSteerButtonsWidget.cs` | 左右键 + Passby 滑切 |
| UI | `src/ui/Touch/TouchSteeringWheelWidget.cs` | 矢量方向盘、角增量拖动 |
| UI | `src/ui/Touch/TouchPedalWidget.cs` | 滑动/按钮双模踏板 + 压力条 |
| UI | `src/ui/Touch/TouchGearStripWidget.cs` | 自动 D/N/R；手动 G+/G- + 当前挡位 |
| UI | `src/ui/Touch/TouchActionDrawerWidget.cs` | 大灯/双闪/雨刮/缓速器/排气制动/喇叭/点火 |
| UI | `src/ui/Touch/TouchOptionsSection.cs` | Options / 暂停菜单共用触控设置区 |
| UI | `src/ui/Touch/MobileKeyboardAvoidance.cs` | 软键盘高度避让 |
| 系统 | `src/ui/Common/UiBackRouter.cs` | 系统返回按优先级只消费一次 |
| 集成 | `src/game/RouteDriveTestScene.cs`、`src/vehicle/physics/dev/MapDriveTestScene.cs` | 复合输入源 + 覆盖层绑定；`SwitchVehicle` 保持同一输入源并重绑 |
| 相机 | `src/vehicle/camera/VehicleMultiViewCamera.cs` | 触屏下不捕获鼠标、单指环视、双指捏合、双击回正、`CycleDrivingMode()` |
| HUD | `src/ui/Vehicle/VehicleInfoCard.cs`、`src/ui/Hud/RouteAdvisorView.cs` | 移动端左上/右上紧凑布局；小地图点按打开大图 |
| 配置 | `project.godot` | `SensorLandscape`、`emulate_mouse_from_touch=true` |
| 测试 | `tools/BusDriver.Smoke/TouchInputTests.cs` | `--touch-input-tests`（85 checks） |
| 测试 | `src/ui/Touch/dev/TouchControlsTestScene.cs` + `scenes/dev/TouchControlsTest.tscn` | `BUSDRIVER_TOUCH_SELFTEST=1`（37 checks） |

### 11.2 验证命令与结果

```powershell
dotnet run --project tools/BusDriver.Smoke -- --touch-input-tests   # 85 checks PASS
$env:BUSDRIVER_TOUCH_SELFTEST='1'
& ...Godot_v4.8-beta1_mono_win64_console.exe --path . --headless --fixed-fps 60 scenes/dev/TouchControlsTest.tscn
# TouchControlsTest PASS (37 checks)
```

已复跑的回归（全部 PASS，无改动前后差异）：`VehicleDynamicsTest`（14/14）、`VehicleSystemsTest`（89）、
`UiSmokeTest`（112）、`UiGameHudTest`（45）、`UiResultPreview`（85）、`UiHighScorePreview`（44）、
`UiOptionsPreview`（26）、`UiPausePreview`（53）、`--console-tests`（20）。
集成冒烟：`BUSDRIVER_MAP_STREAM_TEST=1 BUSDRIVER_TOUCH_MODE=on` 跑 `MapDriveTest` → `MapStreamTest PASS`
（真实车辆 + 相机 + 覆盖层绑定）；`BUSDRIVER_TOUCH_MODE=on` 跑 `RouteDriveTest` 截图（1920×1080）确认
覆盖层与紧凑 HUD 正常显示。

### 11.3 已知偏差 / 后续

1. **踏板默认（2026-12-08 用户反馈调整）**：`g_touch_pedal` 默认改为 `"buttons"`，油门/刹车按住即按
   `KeyboardPedalRamp` 缓升（油门 80%、刹车 65%、松手缓降），与键盘 W/S 一致；滑动模拟仍可由 Options →
   Controls → PEDALS 切到 `Slider`。旧 `config.cfg` 中若已保存 `g_touch_pedal "slider"`，会继续使用滑动模式，
   需在选项中手动切回 Buttons。
2. **紧凑 HUD 尺寸**：`VehicleInfoCard` 采用 0.58× 缩放圆表（约 190×219 dp），`RouteAdvisorView` 采用
   0.62× 缩放（约 186×208 dp），而非方案中的 260×76 / 240×170 重排条。功能上已避开双拇指区；若要精确
   尺寸，可后续新增专用 `CompactGaugeBar` / `CompactAdvisor` 绘制。
3. **手动挡离合**：G+/G- 与当前机械挡位已接入，未实现可展开离合滑条；`KeyboardPedalRamp` 的离合轴仍只
   由键盘/脚本驱动。
4. **重力转向**只有零点校准按钮，没有可视化水平仪；倾斜方向依赖 `DisplayServer.ScreenGetOrientation()`
   的正/反横屏符号。
5. `ClassicHudOverlay` 未做 SafeArea 重排（沿用原版作者坐标）；如移动端选 `g_ui_style=classic` 仍建议
   Modern HUD。
6. 仅完成桌面编辑器/无头模拟验证与 Android 构建链路所依赖的 API 适配，**尚未做真机多指 / 刘海 / 系统
   返回手势实机验收**；`BUSDRIVER_TOUCH_MODE=on` 可在桌面上强制触控布局做人工检查。
7. `TouchControlsTest` 必须在 1920×1080 窗口下检查布局（场景会主动设置窗口尺寸；headless 默认 64×64
   不代表真机）。
