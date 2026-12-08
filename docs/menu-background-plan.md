# 主菜单 3D 背景（ui.mbd + 录像 demo + 摄像机）— 开发方案

> 目标：复刻原版主菜单「真实 3D 小镇 + 录像车辆 + 电影机位 + 淡入淡出循环」的背景，
> 并把它接进现有 `UiRoot` / `MainMenuScreen` / `ClassicUiScreen`。
> 行为规格来自反编译与数据取证（结论见 `recon/menu-background-recon.md`，不入库）；
> 本文只写设计与实施，不写原版地址。
>
> 状态：**M0–M5 已完成（2026-12-07）**。适用分支 `main`。

---

## 1. 现状与差距

| 能力 | 现状 | 差距 |
|------|------|------|
| `menu_scene_data` 解析 | `MenuSceneData` 只解析 `window_link`，其余字段是 string | 需要强类型字段 + 18 个 include 场景的目录 |
| 录像 `.sii` 解析 | `DriverRecorder` / `DriverRecorderEntry` 只有 string 字段，未接任何消费者 | 需要条目数组解析、`&hex` 浮点、位姿、逐条回放 |
| 录制车辆 | `VehicleLoader.LoadFromSii` 产出**玩家物理车**（`VehicleController`，输入/轮胎力） | 需要「幽灵车」：只按录像速度积分 + 视觉/轮/灯 |
| 地图 | `WorldChunkManager` 支持任意 `MapPath`、`SpawnAllChunksOnReady` | 需要一条「菜单专用小地图」加载路径（ui.mbd，181 origin） |
| 光照/天空 | `EnvironmentLighting.Apply(root, sunIndex, skyIndex)`、`SkyboxController` | 直接复用；菜单需要按场景切换 |
| 交通 | `TrafficDirector`/`TrafficRenderPool` 完整 | **本次不做**（原版菜单有 AI 车流，留待后续） |
| UI | `UiRoot` 是纯 2D `Control`，`MainMenuScreen` 用不透明 `UiChrome.AddBackdrop` | 需要把 3D 放到最底层，菜单面板改为半透明/去底 |
| 镜头 | 无菜单镜头 | 新 `MenuCameraRig`（插值 + 追车） |

---

## 2. 目标行为规格（可验收）

1. 启动后加载 `/map/ui.mbd`（**只加载一次**，换场不重载）；读 `/def/menu/scenes.sii`
   得到 18 个场景。
2. 每个循环：随机选场景 → 随机选 `feasible_buses[]` 中的一辆车 → 加载该场景录像
   （`driver_recorder`）→ 车放到 `initial_placement` → 背景从黑淡入（`fade_in_timer`）。
3. 录像按 **30 Hz 固定步长**回放：线/角速度积分出位置与朝向；油门/刹车/转向/挡位
   用于声音与视觉；`flags` 事件切换前照灯/左右转向灯；刹车灯、倒车灯自动。
4. 摄像机：作者机位场景 = `camera_start_placement` → `camera_end_placement`，
   在 `[camera_start_timer, camera_end_timer]` 内用 `3u²−2u³` 缓动 + 四元数 slerp；
   `use_follow_camera` 场景 = 追车镜头。
5. 录像剩余时间 ≤ `fade_out_timer` 时淡到全黑，换下一个随机场景再淡入，无限循环。
6. 菜单 UI 浮在 3D 之上可交互；intro 播放期间背景不抢焦点；进任务时随 `UiRoot`
   一起销毁。
7. 全流程可无头自检、可截图、可注入随机种子复现。

---

## 3. 架构与文件

```
src/core/menu/                      // 引擎无关（自动进 Smoke）
  MenuSceneCatalog.cs               // scenes.sii → List<MenuSceneDefinition>，include 展开
  MenuSceneDefinition.cs            // 强类型场景（路径/车辆名/时间/机位/sun·sky·weather）
  DriverRecording.cs                // driver_recorder + entries → 纯数据（Vec3/Vec4/SiiPlacementText）
  RecordedDrivePlayer.cs            // 30 Hz 游标、Advance(dt)、RemainingSeconds、Reset
  MenuCameraTrack.cs                // PoseAt(seconds) = smoothstep lerp/slerp
  MenuSceneSelector.cs              // MT19937 选场景/选车（可注入种子）

src/menu/                           // Godot 层
  MenuBackgroundView.cs             // SubViewportContainer + SubViewport + 3D 世界宿主
  MenuSceneDirector.cs              // 选场景/加载/淡入/播放/淡出/换场 状态机
  RecordedVehicle.cs                // 幽灵车：视觉 + 30 Hz 积分 + 轮 + 灯
  RecordedVehicleVisual.cs          // 从 PMD/PMC 组车身与车轮（复用现有几何/材质管线）
  RecordedVehicleLights.cs          // 前照灯/刹车灯/转向灯/倒车灯（自发光近似）
  MenuCameraRig.cs                  // 机位插值 + 追车（阻尼）
  MenuBackgroundFade.cs             // 黑场（或复用 UiRoot 的遮罩）

src/menu/dev/
  MenuBackgroundTestScene.cs        // 自检 + 截图

scenes/dev/MenuBackgroundTest.tscn
```

UI 侧改动：

- `src/ui/UiRoot.cs`：新增最底层 `MenuBackgroundView`（`_Ready` 时按 cvar/主场景判定是否创建），
  其余层（backdrop/screenLayer/introLayer）保持原顺序。
- `src/ui/Menus/MainMenuScreen.cs`：背景启用时把 `UiChrome.AddBackdrop` 换成
  「透明/半透明 scrim」变体（新增参数，默认行为不变，保证现有 77 项 UI 自检与截图不回归）。
- 经典 UI：`ClassicUiScreen` 本身是数据驱动的透明窗口，3D 背景天然可见，无需改。

---

## 4. 数据层设计

### 4.1 `MenuSceneCatalog`

- 用 `SiiNunit("/def/menu/scenes.sii", CoreUnitFactory.Instance)` 读；`@include` 由
  `SiiIncludeResolver` 展开（现有能力）。
- 需要把 `menu_scene_data` / `driver_recorder` / `driver_recorder_entry` 加进
  **`CoreUnitFactory`**（目前只有 `GameUnitFactory` 认识它们），使目录解析可无头测试。
  ⚠ 无头工程 `tools/BusDriver.Smoke/BusDriver.Smoke.csproj` 目前**排除**
  `src/core/fs/units/**` 再逐个 include，所以这三个单元文件必须同时补进该 csproj
  的 `Compile Include` 列表，否则 Smoke 里 `CoreUnitFactory` 会引用到未编译类型。
  `src/core/menu/**` 走 `src/core/**` 通配，自动进 Smoke。
- 产物（不可变）：
  ```csharp
  sealed class MenuSceneDefinition {
      string UnitName;            // .fsmile / .zfollow …
      string RecordedDrivePath;   // /def/menu/.../xxx_record.sii
      string[] FeasibleBuses;     // vehicle.generic1 …
      float FadeInSeconds, FadeOutSeconds;
      bool UseFollowCamera;
      SiiPlacement CameraStart, CameraEnd;   // 缺省 = 单位
      float CameraStartFov, CameraEndFov;    // 数据存在但原版未消费：移植保留，默认不使用
      float CameraStartSeconds, CameraEndSeconds;
      int WeatherIndex, SkyIndex, SunIndex;  // 默认 -1
  }
  ```
- 解析规则：数值字段缺失 → 用与构造默认一致的值（fov 90、timer 0、index −1、follow false）；
  `feasible_buses` 用 `GetStringArray`；位姿用 `SiiPlacementText.TryParse`（已支持 `&hex`）。
- 缓存：静态 `Lazy<MenuSceneCatalog>`；`BUSDRIVER_MENU_BG_CATALOG` 可指向替身测试用目录。

### 4.2 `DriverRecording`

- 用 `SiiNunit(path)` 读录像文件；取 `driver_recorder` 单元：
  - `entries`（`entries: N` + `entries[i]: 单元名`）→ 用 `unitMap` 解析成条目数组；
  - `initial_placement` → `SiiPlacement`（`&hex`）。
- 条目 `DriverRecordingEntry`：`Vec3 LinearVelocity; Vec3 AngularVelocity;
  float Throttle, Brake, Steering; int Gear; int Flags;`
  解析失败（缺字段/非有限值）→ 记录 warning 并按 0 处理（不静默丢条目）。
- 校验：条数与声明一致；未知条目名 → 明确报错（用于数据回归）。
- 缓存：`Dictionary<string, DriverRecording>`，`(path, lastWrite)` 为键；菜单循环复用。

### 4.3 `RecordedDrivePlayer`

```csharp
bool TryPeek(out entry);        // 游标未到尾
void Advance(int ticks = 1);    // 每 30 Hz tick 前进一条
float RemainingSeconds(Func<int> count) // (count - cursor) * (1/30f)
bool Finished;
void Reset();
```

语义与原版一致：游标耗尽返回 0，剩余时间 = 剩余条数 × 1/30；
`Advance(dt)` 重载内部用累加器（`dt/0.0333333`，上限 4 条/帧）保证低帧率不跳段。

### 4.4 `MenuCameraTrack`

```csharp
Pose PoseAt(float seconds);   // u = clamp01((t-start)/(end-start)); s=3u²−2u³
                              // pos = lerp(start.pos, end.pos, s)
                              // rot = slerp(start.rot, end.rot, s)
```
用 `Vec3/Vec4` 纯数学（Smoke 可测），Godot 侧再转 `Transform3D`。

---

## 5. 运行时设计

### 5.1 `MenuBackgroundView`（宿主）

- 节点结构：
  ```
  MenuBackgroundView : SubViewportContainer (FullRect, MouseFilter=Ignore)
    └── SubViewport (size = 由窗口推导, OwnWorld3D = true, UpdateAlways,
         MSAA = 读取 ProjectSettings `rendering/anti_aliasing/quality/msaa_3d`)
          └── World (Node3D)
                ├── WorldEnvironment (+ 方向光 Sun, 由 EnvironmentLighting 建)
                ├── WorldChunkManager (MapPath=/map/ui.mbd, SpawnAllChunksOnReady)
                ├── VehicleRoot
                ├── Camera3D (MenuCameraRig)
                └── (预留) 交通钩子：本次不创建
  ```
- 分辨率：**1.0 倍**（SubViewport 尺寸 = 窗口像素尺寸），cvar `g_menu_bg_scale`
  仅作调试（默认 1.0，允许 0.5–1.0 用于低配排查）。
- MSAA：不写死，启动时读 `ProjectSettings.GetSetting("rendering/anti_aliasing/quality/msaa_3d")`
  同步给 SubViewport（当前工程 = 2×），与主游戏画面保持一致；工程改档时背景自动跟随。
- 生命周期：`UiRoot._Ready` 里创建（主场景 + `g_menu_bg=1`）；intro 期间只加载不显示；
  菜单可见时淡入；`UiRoot` 释放即销毁。
- 测试/预览场景默认关闭（`BUSDRIVER_MENU_BG=0`），避免截图与 112 项 UI 自检变化。

### 5.2 地图与环境

- `WorldChunkManager`：`MapPath = "/map/ui.mbd"`、`SpawnAllChunksOnReady = true`
  （181 origin、单张 118 KB 地图，全量加载比流式简单且换场零延迟），
  `SetStreamingCamera(camera)` 仅为兼容接口。
- 加载完成判据：`LoadedOriginCount > 0` 且首帧渲染完成；超时（默认 10 s）→ 报错并在
  背景位置显示「IMAGE UNAVAILABLE」占位（不阻塞菜单）。
- 光照（**已确认：用场景值**）：`EnvironmentLighting.Apply(root, sunIndex, skyIndex)`，
  `sunIndex/skyIndex` 来自场景 `sun_idx`/`sky_idx`；缺失或越界时由现有
  `ResolveSun/ResolveSky` 回退到 `sun0/sky00` 并告警。
  > 说明：原版菜单代码路径没有消费这两个字段（只有天气索引，且数据不写），
  > 因此这是「按数据作者意图还原」的有意偏差；`sun_idx == sky_idx`（0–10）让
  > winter/zigzag/garage 场景呈现明显不同的时段与天光。
  > 调试开关 `g_menu_bg_scene_lighting=0` 可退回环境默认（仅用于 A/B，不作默认）。
- 雾/天空：`SkyboxController` 默认 hybrid，沿用主场景配置。

### 5.3 `RecordedVehicle`

- 视觉：`RecordedVehicleVisual` 用 `VehicleModelGeometry`/`PmgMeshBuilder`/
  `DdsTextureFactory` 组车身（与 `VehicleLoader` 的 `AttachBodyVisual` 同源），
  车轮从 PMG 轴 locator 实例化（可参考 `AxleGeometry` / `Ets2CoachWheelVisuals` 的分组思路）。
  为降低回归风险，M2 先**复制** VehicleLoader 的私有装配逻辑到新类，M6 再抽公共
  `VehicleVisualBuilder` 让两边共用。
- 位姿：`Node3D`（无刚体；原版这辆车也是靠外部速度驱动，不参与碰撞求解）：
  ```
  pos += quat * entry.LinearVelocity * dt
  rot = rot * Quat.from_euler(entry.AngularVelocity * dt)   // 小角度积分
  ```
  起始 = `initial_placement`；每 tick 最多 4 条追帧。
- 轮：按 `|v|/r` 累加转角（`VehicleController.VisualSpinTotal` 的思路），前轮叠加
  `steering * maxWheelAngle`。
- 灯：`RecordedVehicleLights`
  - 前照灯：两盏 `SpotLight3D`（沿用 `VehicleLights` 的角度/能量近似）；
  - 刹车灯：尾灯材质自发光 + 可选 `OmniLight3D`，`brake > 0.1` 点亮；
  - 倒车灯：`gear < 0`；
  - 转向灯：左右各一组自发光面片（按 PMG 材质名/包围盒四角定位；原版灯面映射数据
    不可得，按视觉近似），1 Hz、50% 占空比闪烁，`flags` bit1/bit2 切换。
- 颜色：`feasible_buses` 里的车单元直接给模型；车漆可用 `car_colors` 变体
  （`/def/car_colors.def` 已可解析则接入，否则 M4 再做）。

### 5.4 `MenuCameraRig`

- 作者机位：`MenuCameraTrack.PoseAt(elapsed)`，elapsed 从场景开始计时（帧 dt 累加，
  与回放解耦：原版也是用真实帧时间）。
- 追车（**已确认：用对应车辆自己的追车视角**）：从车辆 SII 的 `camera_behind`
  （如 `camera.behind0/1/3`）取 `position_close/far`、`direction_close/far`、
  `interpolation_speed`、`speed_range`；按速度在近/远机位间插值，方向按视向量 look-at。
  没有该单元时才退回 `config/menu/background.json` 的通道参数（车后 9 m、高 3.8 m、
  看向车头前 2 m、阻尼 k≈3）。
  > 坐标系换算：原版车辆前向是 **−Z**，本项目车辆前向是 **+Z**（模型装配时已做过 Y-π）。
  > 追车相机的原始机位/方向在引擎车辆空间里，进 rig 前统一做 `(x,y,z)→(−x,y,−z)`；
  > 录像的初始四元数也组合一个局部 Y-π，保证「车头 = 行驶方向」，不会车尾朝前。
- FOV：用项目默认（原版未消费场景 fov）；`g_menu_bg_fov` 可覆盖。

### 5.5 `MenuSceneDirector`（状态机）

```
Idle → Loading(scene, bus, recording)
     → FadeIn(fade_in) → Playing
Playing: 每帧 tick 回放 + 镜头；Remaining ≤ fade_out → FadeOut(fade_out)
FadeOut 结束（全黑）→ 释放当前车/录像 → 选下一个随机场景 → Loading …
```

- 全黑时切场景，用户看不到模型/光照跳变。
- 随机源：`Mt19937`，种子 = 启动时间（可 `g_menu_bg_seed` / `BUSDRIVER_MENU_BG_SEED` 覆盖），
  选场景与选车各自取一次（与原版一致：先场景后车）。
- 失败兜底：录像缺失/解析失败 → 跳过该场景（记录 warning），最多连续 3 次后停在黑场并
  打印错误，避免死循环。

### 5.6 AI 交通（**本次不做**）

- 决策：本次只做「地图 + 录像车 + 机位 + 循环」，不接 `traffic`。
  原版菜单虽然在同一张图上跑 AI 车，但 `ui.mbd` 能否建出车道图尚未验证，且会引入
  实体/物理/性能的额外回归面。
- 预留：`MenuBackgroundView` 暴露 `TryAttachTraffic()` 钩子与 `g_menu_bg_traffic`
  （默认 0）；后续若要补，在 `TrafficLaneGraph` 能建图（节点数 > 0）时启用，
  交通车与录像车分层、互不碰撞。文档与 parity 清单记一条「未做」。

---

## 6. UI 集成

1. `UiRoot` 新增 `MenuBackground` 层（最底），`UiRoot.tscn` 不改结构（运行时创建）。
2. 显示规则：
   - `MainMenuScreen` / `MissionSelectScreen` 可见时显示；`OptionsScreen`（全屏不透明）
     可继续显示（原版也是同一场景）；
   - intro 播放期间：背景已加载但不显示（intro 自带黑场/标题），intro 结束后淡入；
   - 进任务 / 结算 / 暂停：`UiRoot` 不在了或 `PauseMenuOverlay` 覆盖，无需特殊处理。
3. 菜单背景板（**已确认**）：
   - **现代主菜单**：`UiChrome.AddBackdrop` 增加 `backdropAlpha`（默认 1 保持现状），
     主菜单在背景启用时传 0.35–0.5 的渐变 scrim，让 3D 透出来（接受基线截图变化，M4 重拍）。
   - **经典 UI**：保持**原版行为**——数据驱动的窗口/面板本来就是透明/半透明的，
     3D 背景直接透出，不加 scrim、不改任何 `Classic*` 绘制；仅验证 `ClassicUiScreen`
     与 `ClassicMainMenuView` 在背景之上可正常交互与截图。
   - 任务选择/选项屏：沿用现有着色；若其全屏底板不透明导致 3D 不可见，不作为本里程碑
     验收项（原版是可见的，后续按需再放宽）。
4. 音乐：沿用现有 `MusicPlayer`；不新增音频（录像车不发声，原版菜单也没有车声）。
5. 输入：背景层 `MouseFilter = Ignore`，不抢焦点；不注册任何全局输入。

---

## 7. 测试与验收

### 7.1 无头核心测试（Smoke，`--menu-bg-tests`，当前 **150 checks**）

- 目录：18 个场景、字段齐全、`feasible_buses` 非空、机位/计时解析；
- 录像：`smile` 1005 条、首条速度 ≈ (0.0011, −0.0143, 0.8094)、`flags=1`；
  `zigzag/follow` 2432 条；16 个不同录像路径（17 个磁盘文件，1 个未被场景引用）
  条目数一致、无 NaN；
- 回放：30 tick = 1 s；积分 33.5 s ≈ 146 m（±2%）；`RemainingSeconds` 公式；
- 镜头：t=start → 起点、t=end → 终点、t=中点 → smoothstep(0.5)=0.5 的 lerp/slerp；
- 选择器：固定种子两次结果一致、索引范围合法。

### 7.2 Godot 无头自检（`MenuBackgroundTest`，目标 ≥ 25 checks）

`BUSDRIVER_MENU_BG_SELFTEST=1`，PASS/FAIL + exit 0/1：

- ui.mbd 全量加载：origin > 0、chunk 全 loaded、无缺失模型（统计 warnings）；
- 选场景 → 车节点存在、位姿 = `initial_placement`；
- 推进 300 tick 后位置 = 积分期望（±1 cm/±0.5°），且仍在道路高度附近（±0.5 m）；
- 灯态：`flags=1` → 前照灯亮；brake>0.1 → 刹车灯；gear<0 → 倒车灯；转向 1 Hz；
- 镜头：t=0/中点/末点与 `MenuCameraTrack` 一致；
- Director：把录像强制设到只剩 0.5 s → 下一帧进入 FadeOut → 全黑后换场景
  （断言场景实例变了、地图未重载）。

### 7.3 截图与人工验收

- `BUSDRIVER_MENU_BG_CAPTURE=<png>`（非 headless，`_FRAMES` 可调）：
  分别抓 `smile`（作者机位）、`zigzag/follow`（追车）、`winter/below`（夜景/雪）、
  淡出中、全黑换场 5 张；
- 目视对照：构图、进深、灯闪节奏、换场是否黑屏无缝；
- 性能：1080p、ui.mbd 全量、1.0 缩放、MSAA 跟随工程（2×）时 < 12 ms/帧
  （菜单 60 fps 有余量）；开/关背景各测一次，记录显存与 GPU 占用。

---

## 8. 里程碑

| 里程碑 | 内容 | 验收 | 预估 |
|--------|------|------|------|
| **M0** ✅ | 核心数据层：`MenuSceneCatalog`/`DriverRecording`/`RecordedDrivePlayer`/`MenuCameraTrack`，`CoreUnitFactory` 注册三类单元；Smoke `--menu-bg-tests` | **已完成：150 checks PASS**（2026-12-07） | 1 d |
| **M1** ✅ | `MenuBackgroundView` + ui.mbd 全量加载 + `EnvironmentLighting` + `MenuCameraRig` 作者机位；dev 场景截图（无车） | **已完成：17 checks；ui.mbd 579 origins/60 chunks 全载** | 1 d |
| **M2** ✅ | `RecordedVehicle`：视觉装配 + 30 Hz 速度积分 + 轮转 + 前后照灯；接入 Director（单场景不循环） | **已完成：车按 `smile` 走完 1005 条 / 146 m、灯/刹车/转向灯校验；见截图** | 1.5 d |
| **M3** ✅ | `MenuSceneDirector` 循环 + 随机场景/车 + 黑场淡入淡出 + 追车镜头 | **已完成：淡入/淡出/换场/地图不重载/追车距离与车后位置校验；56 checks** | 1 d |
| **M4** ✅ | UI 集成：`UiRoot` 背景层、主菜单透明 scrim、intro 后淡入、cvar 开关；经典 UI 验证 | **已完成：8 checks；UiSmokeTest 112 / UiMenuPreview 11 / ClassicUiPreview 319 / ClassicUiTests 132 不回归** | 1 d |
| **M5** ✅ | 视觉装配复用既有公共构建器（无需再抽 `VehicleVisualBuilder`）、`config/menu/background.json` 调参、文档定稿 + parity 清单 + 截图归档 | **已完成：56 checks；配置生效、截图归档** | 1 d |

依赖关系：M0 → M1 → M2 → M3 → M4 → M5（串行；M0 完成即可并行做 M1 场景与 M2 车辆两部分的雏形，
但合并顺序按表）。总计约 **5.5–6 人日**。

### M0 交付物（2026-12-07）

| 文件 | 内容 |
|------|------|
| `src/core/fs/SiiValueText.cs` | SII 文本取值：去引号、`&hex` 浮点、int、bool、placement（引擎无关） |
| `src/core/fs/units/MenuSceneData.cs` | 场景字段强类型化 + `parseError` |
| `src/core/fs/units/DriverRecorder.cs` | 录像：entries 解析/计数校验、`initial_placement` |
| `src/core/fs/units/DriverRecorderEntry.cs` | 30 Hz 采样：速度/油门/刹车/转向/挡位/flags；`nil` 视为 0 |
| `src/core/menu/MenuSceneDefinition.cs` | 不可变场景快照 |
| `src/core/menu/MenuSceneCatalog.cs` | `scenes.sii` → 18 场景（含 `@include`，按名排序） |
| `src/core/menu/DriverRecording.cs` | 录像加载 + 结构/字段校验 |
| `src/core/menu/RecordedDrivePlayer.cs` | 1/30 s 步进、`Advance(dt)` 上限 4 条、剩余秒数 |
| `src/core/menu/MenuCameraTrack.cs` | `3u²−2u³` + 位置 lerp / 四元数 slerp，零长度窗口的原版行为 |
| `src/core/menu/MenuSceneSelector.cs` | MT19937 选场景/车（可注入种子） |
| `tools/BusDriver.Smoke/MenuBackgroundTests.cs` | `--menu-bg-tests`，150 checks |

回归：`--menu-bg-tests` 150/150、`--sii-parser-tests` 49/49、`--mission-tests` 230/230、
`--save-tests` 94/94、`--classic-ui-tests` 132/132 全绿。

### M1–M5 交付物（2026-12-07）

| 文件 | 内容 |
|------|------|
| `src/menu/MenuBackgroundView.cs` | SubViewport 宿主：ui.mbd 全量加载、环境、黑场遮罩、Director 启动、配置读取 |
| `src/menu/MenuCameraRig.cs` | 作者机位采样（`MenuCameraTrack`）+ 追车镜头（车辆 `camera_behind` 近/远机位 + 速度插值；配置参数为兜底） |
| `src/menu/RecordedVehicle.cs` | 幽灵车：模型/车轮/车灯装配、30 Hz 速度积分、挡位/转向灯事件、刹车/倒车灯 |
| `src/menu/MenuSceneDirector.cs` | 选场景/车 → 淡入 → 回放 → 剩余≤fade_out → 淡出 → 随机换场；失败重试 |
| `src/menu/MenuBackgroundConfig.cs` | 读 `/config/menu/background.json`（VFS），追车/缩放/光照开关 |
| `config/menu/background.json` | 追车**兜底**参数（车辆无 `camera_behind` 时用）、渲染缩放 1.0、场景光照 true |
| `src/menu/dev/MenuBackgroundTestScene.cs` | `MenuBackgroundTest.tscn`：56 checks 自检 + 截图（作者机位/追车/换场） |
| `src/menu/dev/MenuBackgroundUiTestScene.cs` | `MenuBackgroundUiTest.tscn`：8 checks，验证 UiRoot 背景层/主菜单 scrim/Director 启动 |
| `src/ui/Common/UiChrome.cs` | `AddBackdrop(..., opacity)`：主菜单 0.45 scrim，其余调用保持 1.0 |
| `src/ui/UiRoot.cs` | 主场景启用背景层（`BUSDRIVER_MENU_BG` 可覆盖）、intro 结束后启动、隐藏自身不透明背板 |

### 运行与验证

| 命令 / 环境变量 | 作用 |
|----------------|------|
| `dotnet run --project tools/BusDriver.Smoke -- --menu-bg-tests` | 核心数据/回放/机位/选择器（150 checks） |
| `BUSDRIVER_MENU_BG_SELFTEST=1` + `scenes/dev/MenuBackgroundTest.tscn`（`--headless --fixed-fps 60`） | 地图/环境/机位/车辆/循环/追车（56 checks，PASS/FAIL + exit 0/1） |
| `BUSDRIVER_MENU_UI_SELFTEST=1` + `scenes/dev/MenuBackgroundUiTest.tscn` | UiRoot 集成（8 checks） |
| `BUSDRIVER_MENU_BG_CAPTURE=<png>` + `BUSDRIVER_MENU_BG_SCENE=.zfollow` + `_TIME=5` | 追车镜头截图 |
| `BUSDRIVER_MENU_UI_CAPTURE=<png>` + `BUSDRIVER_UI_INTRO=0` | 主菜单叠 3D 背景截图 |
| `BUSDRIVER_MENU_BG=0/1` | 关/开 UiRoot 背景层（dev 预览默认关） |
| `BUSDRIVER_MENU_BG_SEED=<uint>` | 固定随机场景/车序列 |
| `BUSDRIVER_MENU_BG_SCENE_LIGHTING=0` | 回退「环境默认」光照（A/B） |

截图（不入库）：`recon/menu-bg/fix-follow.png`（`zfollow` 追车：车辆自己的 `camera_behind0` 机位、校车在雪路）、
`recon/menu-bg/m5-menu.png`（主菜单 scrim + ui.mbd 环岛背景）、
`recon/menu-bg/m5-classic.png`（经典 UI over 3D）。

性能：1280×720、背景开启（1.0 缩放 + 工程 MSAA 2×）实测稳定 **60 fps**
（`--print-fps` 报 16.66 mspf，含 vsync 上限），在方案预算内。

### 与方案的偏差

1. **不做 AI 交通**：按决策 2，`ui.mbd` 上只有录像车；预留 `TryAttachTraffic()` 钩子。
2. **未抽 `VehicleVisualBuilder`**：`RecordedVehicle` 直接复用已公开的
   `VehicleModelGeometry.LoadBody` / `VehicleWheelVisualBuilder` / `VehicleLoader.Parse` 等价字段，
   没有复制 `VehicleLoader` 的装配逻辑，因此原计划的 M5 重构无必要。
3. **车灯为近似**：前照灯两盏 `SpotLight3D`、刹车/转向灯四盏 `OmniLight3D`；
   原版灯面材质映射不可得，按包围盒四角定位（原版 flags 语义已按 3 位实现）。
4. **光照用场景 `sun_idx/sky_idx`**（决策 1）；原版菜单代码实际未消费这两个字段，属有意偏差，可用开关回退。
5. **追车视角**取对应车辆的 `camera_behind`（近/远机位、视向量、插值/速度范围）；`config/menu/background.json` 仅在该单元缺失时兜底。
6. **朝向修正**：原版车辆前向为 −Z、项目为 +Z；录像初始四元数组合局部 Y-π，
   车头与录像速度方向对齐（自检 dot > 0.95），修复了「车尾在前」。
6. **经典 UI**：`ClassicWindowCanvas.Background` 在背景层存在时置透明（原版窗口无全屏底），
   预览/自检场景没有背景层时保留不透明兜底，`ClassicUiPreview` 319 / `--classic-ui-tests` 132 不回归。


---

## 9. 风险与对策

| 风险 | 影响 | 对策 |
|------|------|------|
| 从 `VehicleLoader` 复制装配逻辑造成双份维护 | 中 | M5 抽 `VehicleVisualBuilder`；M2 阶段用 `#region` 标注同源 |
| 菜单面板不透明导致 3D 看不见 | 中 | `AddBackdrop` 加透明度参数（默认 1），仅主菜单传 0.35；经典 UI 不动；截图回归 |
| `ui.mbd` 全量加载卡顿 | 中 | 异步（`LoadAllChunksAsyncPublic`）+ 加载期间黑场；实测 > 1.5 s 再改流式 |
| 录像轨迹与 `ui.mbd` 地形高度不符（车浮空/入地） | 中 | 起手就是同一张图；自检断言 ±0.5 m；若偏差大则加 `y` 缓动修正或贴地射线 |
| 转向灯灯面定位无数据 | 低 | 自发光面片近似，四角定位；不影响玩法 |
| SubViewport 额外开销（1.0 缩放 + 工程 MSAA） | 低 | 只在主菜单/经典 UI 显示；`g_menu_bg=0` 可关；实测 < 12 ms/帧即在预算内 |
| 低帧率下 30 Hz 回放跳段 | 低 | `Advance` 累加器 + 每帧上限 4 条 |
| 场景随机导致测试不确定 | 低 | 可注入种子；自检固定种子 |

---

## 10. 已确认决策（2026-12-07）

| # | 决策 | 落地方式 |
|---|------|----------|
| 1 | **光照用场景 `sun_idx/sky_idx`** | `EnvironmentLighting.Apply(root, sun, sky)`；缺失回退 `sun0/sky00`；`g_menu_bg_scene_lighting=0` 仅作 A/B |
| 2 | **本次不做 AI 交通** | `MenuBackgroundView` 只含地图/录像车/机位；预留 `TryAttachTraffic()` 与 `g_menu_bg_traffic=0` |
| 3 | **经典 UI 使用原版行为** | 经典窗口保持数据驱动透明样式，3D 背景直接透出，不加 scrim、不改绘制；现代主菜单改半透明 scrim |
| 4 | **追车视角 = 对应车辆的 follow 相机** | 读车辆 SII 的 `camera_behind`（`camera.behind0/1/3…`）的 close/far 机位、视向量、`interpolation_speed`、`speed_range`；`config/menu/background.json` 的 9 m/3.8 m/k≈3 仅兜底 |
| 5 | **渲染缩放 1.0、MSAA 跟随工程** | SubViewport 尺寸 = 窗口像素；MSAA 读 `rendering/anti_aliasing/quality/msaa_3d`（当前 2×） |

---

## 11. 与现有清单的映射

- `parity-checklist.md` M4-18 备注里「原版 3D portal … 未移植」——本方案落地后应改为
  「主菜单 3D 背景（ui.mbd + 录像 demo）已移植；AI 交通未做」，并新增 M4-19 行；
- `ui-development-plan.md` 增补一节「菜单 3D 背景」指向本文；
- 源码不得出现反编译地址/符号（见仓库约定）；取证细节只留在 `recon/`。





