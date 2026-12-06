# ETS2 客车在 Bus Driver 地图上驾驶（M7）

`scenes/dev/Ets2CoachDriveTest.tscn` 把 **ETS2 1.50 + 客车 DLC（`dlc_bus.scs`）中的 MAN Lion's Coach**
加载进 Bus Driver (2007) 的 `bus1` 地图，并用项目自己的 `VehicleController` 物理驾驶它：

```
ETS2 视觉（Ets2BusVehicleLoader，206 网格 / 239,631 三角形 / 30 车轮实例）
  + 项目物理（3 轴 6 轮、19 t、6×2 转向+随动轴、d2676 发动机、12 挡 TipMatic、气压制动/ABS/缓速器）
  + bus1 的区块流式加载（WorldChunkManager）
  → 可键盘驾驶、带仪表的完整场景
```

ETS2 数据始终以 **additive（追加）** 方式挂在 Bus Driver 数据**下面**（`BUS_DRIVER_ETS2_MODE=extra`），
所以 `base/`、`base.scs`、`def.scs`（`bus1` 地图与所有原版车辆定义）保持最高优先级，不被 ETS2 覆盖。
默认出生点是 `schoolbus2` 线路第 2 个站点（MBD 节点 14347，Road 层的 BUS 站位），车头朝向线路方向。

状态：**自检 35/35 PASS**，无头退出码 0；侧视 / 前视 / 3/4 / 车轮特写截图已目检（车身直立、6 轮贴地、
轮胎外侧朝外、前轮随转向角偏转）。ETS2 的 30 个车轮网格由物理轮的转速、转向角**和悬挂行程**驱动
（见「车轮视觉」），刹车点头时轮胎保持贴地。
客车也**出现在 `vehicle` 控制台车辆列表**里，可在 `RouteDriveTest` / `MapDriveTest` 运行中换车
（见「在 RouteDriveTest / MapDriveTest 里用控制台换车」）。

## 文件

| 文件 | 行数 | 作用 |
|------|-----:|------|
| `src/loaders/Ets2CoachDriveRig.cs` | 740 | 新增：ETS2 视觉 + 项目物理的装配器（`Ets2CoachDriveDef` / `Ets2CoachDriveRig`） |
| `src/loaders/Ets2CoachWheelVisuals.cs` | 368 | 新增：把 ETS2 车轮网格按 locator 分组 reparent 到物理轮 `Visual` 下（转向/滚动/悬挂由层级动画提供，见「车轮视觉」） |
| `src/core/fs/Ets2CoachCatalog.cs` | 164 | 新增：ETS2 客车目录（`def/vehicle/bus_desktop/*.sii` → `ets2:` 条目，引擎无关） |
| `src/loaders/Ets2CoachVehicleFactory.cs` | 89 | 新增：控制台换车的客车装配入口（mod 物理参数 + 选中车体） |
| `src/tests/Ets2CoachDriveTestScene.cs` | 810 | 新增：地图流式加载 + 相机/HUD/自检/截图（含车轮绑定层级/滚动/转向/刹车点头断言） |
| `src/tests/Ets2CoachDriveTestScene.cs.uid` | 1 | Godot 脚本 UID（必须提交） |
| `scenes/dev/Ets2CoachDriveTest.tscn` | 6 | 新增：开发场景 |
| `mods/ets2_coach_mod.disabled/**` | 121 | 新增：默认禁用的 mod 示例（改名即启用） |
| `docs/ets2-coach-drive.md` | — | 本文 |

没有修改 `base/`、`src/vehicle/loaders/*`、`src/vehicle/physics/*`、`project.godot`。

## 架构

```
GameBootstrap → GamePaths.MountGameData()
│
├── bus1 数据（高优先级）：base/ 目录 + base.scs + def.scs …… 地图 / prefab / 原版车辆
├── ETS2 追加层（BUS_DRIVER_ETS2_MODE=extra，低优先级）：
│     base*.scs、dlc_bus.scs（relative_priority 107）、def.scs ……
└── mod 层（可选，最高）：mods/ets2_coach_mod/def/ets2_coach/man_lions_24.sii
        │
        ▼
Ets2BusVehicleLoader.Load(vfs, "/def/vehicle/bus_desktop/man_lions_24.sii")
   ETS2 accessory 链 → PMG/PMD + 材质 → Node3D（chassis/cabin/interior/doors/windows/addons/wheels）
        │
        ▼
Ets2CoachDriveRig.Build(vfs, parent, groundY, defPath, animation)
   1. 读取 mod def（可选）→ Ets2CoachDriveDef（质量/轴距系数/悬架/制动/风阻/碰撞盒/车漆）
   2. 从 chassis PMG 的 wheel_* locator 推导轴几何（轴数、轴距、轮距、轮胎半径）
   3. 读取 chassis / engine / transmission 的 accessory_data 单元 → VehiclePreset
   4. new VehicleController{ Preset, ReadPlayerInput, AutoBuild=true }（自动建 3 轴 6 轮 + 车身盒）
   5. 剥离视觉根里的 PMC 碰撞代理（CollisionObject3D）
   6. 视觉根 Y 旋转 180° + 原点偏移后 AttachVisualBody()
   7. 物理轮默认圆柱视觉替换为空节点（ETS2 车轮是刚体车身的一部分）
        │
        ▼
Ets2CoachDriveTestScene：WorldChunkManager 流式 bus1 + VehicleMultiViewCamera / 截图相机 + 仪表 HUD
```

复用关系：M6 的 additive ETS2 挂载、M4/M5 的 `Ets2BusVehicleLoader`（含 PMA/PMC）、
`src/vehicle/physics` 的 `VehicleController` / `VehicleSpawnHelper` / `VehiclePreset*` 原样使用，
没有改一行核心物理。

## 坐标映射（最容易错的地方）

| 坐标系 | +Z | +X | +Y |
|--------|----|----|----|
| 项目车辆物理（`VehicleController`） | **前** | 左（**物理右 = −X**） | 上 |
| ETS2 模型（PMG/PMD） | **后**（前 = −Z） | 右 | 上 |

因此视觉根用 **绕 Y 轴 180°** 的旋转把 ETS2 模型映射到项目车体坐标系，并把模型原点
（ETS2 模型原点在地面）平移到项目物理车体原点：

```csharp
// Ets2CoachDriveRig.Build()
visualTransform = new Transform3D(
    new Basis(new Vector3(0, 1, 0), Mathf.Pi),          // Y-180: ETS2 +Z 后 → 项目 +Z 前
    new Vector3(0, -bodyOriginHeight, modelAxleZ));     // 车身原点 = 轴距质心、离地 body_origin_height
```

* `modelAxleZ = Σ(kerb_weight_i × modelAxleZ_i) / Σ(kerb_weight_i)`：把视觉原点放在轴距质心，
  物理车体因此关于原点对称，`CenterOfMass.z = 0`。
* 轴距：`AxlePreset.PositionZ = modelAxleZ − locatorZ`；轮胎半径直接取 chassis 车轮 locator 的
  Y 坐标（ETS2 的 `wheel_*` locator 原点就是轮心，MAN 实测 0.515–0.517 m）。
* `MountHeight = Radius + SuspensionTravel × (1 − 0.35) − bodyOriginHeight`：
  `VehicleSpawnHelper.RestCompression = 0.35`，静态时悬挂正好压缩 35%。
* 截图验证：侧视图中前轴在左、驱动+随动双轴在右，6 轮贴地、车身水平；前视图能看到 MAN 车标、
  挡风玻璃/雨刮/后视镜，车头朝向车道前方；3/4 视图无漂浮/穿地。

## ETS2 → 项目字段映射

### 1) 视觉 / 配件链

| ETS2 来源 | 字段 | 项目结果 |
|-----------|------|----------|
| `def/vehicle/bus_desktop/man_lions_24.sii` | `accessories[]`（51 个槽） | `Ets2VehicleChain` 解析 chassis/cabin/interior/doors/headl/paint/tank/轮毂等配件 → `Ets2BusVehicleLoader` 组装 Node3D |
| chassis PMG | `wheel_a_0/1`、`wheel_b_0/1`、`wheel_a_2/3` locator | 3 轴：a_0 前转向轴、b_0 驱动轴、a_2 随动转向轴；每轴左右轮距/半径/纵向位置 |
| `paint_job/color7m_b.sii` | 车漆 look | 默认 DLC 车漆（截图为深蓝）；mod `paint_rgb` 可覆盖 |
| vehicle/data.sii | cameras / defaults | 本场景用 `VehicleMultiViewCamera`（Orbit 默认），未使用 ETS2 相机锚点 |

### 2) 物理（chassis / engine / transmission 的 `accessory_*_data` 单元）

| ETS2 def 字段 | 值（MAN） | 项目参数 | 处理 |
|---------------|-----------|----------|------|
| `kerb_weight[0..2]` | 5200 / 6200 / 4100 kg | 轴荷比例 | `SpringMaxForce = (Mass×9.81×share/2) / 0.28175`（smoothstep(0.35)=0.28175），静止恰好 35% 压缩 |
| `powered_axle[]` | false/true/false | `IsPowered` / `PowerBias` / `HandbrakeCoefficient` | 驱动轴 `Differential = LimitedSlip`，手刹只作用驱动轴 |
| `steerable_axle[]` | true/false/true | `IsSteering` / `SteerCoefficient` | 第 1 轴 1.0；第 3 轴 = `tag_steer_coefficient`（默认 **−0.4**，反相位随动转向） |
| `max_steering_angle` | 53° | `VehiclePreset.MaxSteerAngle` | 直接使用（clamp 5..70） |
| `cog_height` | 1.25 m | `CenterOfMass.y` | `1.25 − body_origin_height(1.0) = 0.25`（车体坐标系） |
| `residual_travel[]` | 0.12/0.08/0.08 m | 悬架行程 | **未逐轴使用**，统一 `suspension_travel = 0.30`（见限制） |
| `model` / `collision` (.pmd/.pmc) | chs_139_6x24 | 视觉 / 碰撞 | 视觉照常加载；PMC 代理剥离，改用 AABB 盒 |
| engine `torque` | 2650 Nm | `EnginePreset.MaxTorque` | 直接使用 |
| engine `rpm_limit` | 2100 rpm | `EnginePreset.MaxRpm` | 直接使用；`IdleRpm = 0.26×MaxRpm ≈ 546` |
| engine `torque_curve[]` | (rpm, fraction) 7 点 | `EnginePreset.TorqueCurve` | X 归一化 `(rpm−idle)/(max−idle)`，逐点取样；`PeakTorqueRpm ≈ 1400` |
| transmission `ratios_forward[0..11]` | 16.69 … 1.0 | `TransmissionPreset.ForwardGearRatios` | 12 挡直取 |
| `ratios_reverse[0]` | −15.54 | `ReverseGearRatio` | 取绝对值；4 个倒挡只建模 1 个（见限制） |
| `differential_ratio` | 2.53 | `FinalDriveRatio` | 直接使用 |
| `retarder` | 3 | `DrivingAids.RetarderLevels` | 3 挡缓速器，上限 3000 Nm |
| —（ETS2 无整备质量总重） | — | `VehiclePreset.Mass` | 默认 **19000 kg**（kerb 15.5 t + ~3.5 t 油/载荷），mod `mass` 可改 |
| —（ETS2 前进挡为 AMT） | — | 换挡策略 | `Automatic = true`、`TorqueConverterEnabled = false`（TipMatic 是 AMT，用项目自动离合起步） |
| —（ETS2 无项目制动力矩） | — | `MaxBrakeTorque` / `HandbrakeTorque` / `DragArea` | 24000 / 30000 Nm、8.6 m²（mod 可覆盖） |

## 车轮视觉（`Ets2CoachWheelVisuals`）

ETS2 的 30 个车轮网格（每轮 5 个：轮胎、轮辋、轮毂螺母、气门嘴、刹车盘等）由加载器放在 chassis PMG 的
locator 上。`Ets2CoachWheelVisuals` 是**绑定层**：把每个 locator 组从 ETS2 视觉根 **reparent** 到对应
`WheelController` 的 `Visual` 子节点下。之后转向、滚动、悬挂全部由 `WheelController.UpdateVisual` 的层级
动画提供，不再有每帧写 30 个节点 transform 的代码：

* **分组与配对**：按 PMG locator 名分组（`wheel_a_0`…`wheel_b_1`），一组 = 一个物理轮；用**车体坐标系
  XZ 最近距离**（≤1.0 m）把组配到 `VehicleController.GetWheels()` 的物理轮，因此左右/轴序不依赖 locator
  命名规则。配不上的组留在视觉根下（静态，写 warning）；配不上的物理轮换成空 `RigidEts2Wheel`（隐藏
  默认圆柱，避免两套轮子）。
* **reparent 的烘焙**：容器局部变换 = 定位器姿态相对 `Visual` 静止位姿的逆（
  `(Wheel.Transform × T(0,−RestSpringLength,0))⁻¹ × visualTransform × locator`），网格节点本身置单位变换。
  静止姿态与改造前完全一致；之后 `Visual` 的 `steer × roll` 旋转与 `(0,−spring.Length,0)` 位移直接作用
  在容器上。
* **坐标系**：ETS2 模型是 `+X 右 / +Z 尾`，rig 的视觉根已经绕 Y 转了 180°；容器把这个 180° 烘进自己的
  basis，于是 `WheelController` 在车体系里绕 +Y 的 `−SteerAngle`、绕 +X 的正 spin 作用到模型上，正好等价
  于旧实现的模型系 `−spin`（`R_y180 · R_x(θ) = R_x(−θ) · R_y180`），不需要任何符号补丁。随动轴
  （`a_2`，`SteerCoefficient = −0.4`）也由同一个 `Visual` 变换自然得到反向偏转。
* **悬挂**：`Visual` 的 `−spring.Length` 位移让轮胎跟随弹簧压缩/伸长（刹车点头时前轴抬起、后轴落下），
  与项目自有巴士/卡车车轮共用同一套语义，不需要手工位移。`LiftOf()` 只作为诊断保留。
* **静止姿态不做 locator 旋转**：`Ets2BusLoadOptions.UseWheelLocatorRotation` 默认 **false**。客车底盘的
  `wheel_*` locator 带一个绕模型 Z 轴 180° 的旋转，直接套用会把每个轮胎**翻成内侧朝外**（轮辋/螺母
  面朝车身）；而 SCS 车轮模型本身已按 `left`/`right` 两个 PMD variant 分别建模（内侧/外侧镜像由 variant
  负责），所以只取 locator 的位置即可。自检会断言静止轮轴方向仍为模型 +X（`RestAxleOf`），防止有人
  重新打开这个开关。
* **绑定失败**（locator 找不到或距离过远）会写进 `rig.Warnings`，自检会失败而不是静默。

自检对车轮的断言（除通用 14 项外新增 16 项）：

1. 绑定成功、`groups == wheels`（6）、0 个未匹配物理轮、0 个未知 locator；
2. 每个 locator 组确实挂在对应物理轮的 `Visual` 子节点下（`IsBoundToWheelHierarchyOf`，防止退回“每帧写
   transform”的旧实现）；
3. 至少有 6 个网格节点挂在物理轮下；
4. `|SpinTotal|` 达到期望值（`travelled / radius`，31.7 m / 0.517 m ≈ 61.3 rad）的 60%–125%；
5. 正滚动方向使**接地点向后移动**（车体坐标 `Δz < 0`，用解析式 `−(X × down)` 归一化后判定，防止轴/号写反）；
6. 按住 `steer_left` 45 帧后，每个 `|SteerAngle| ≥ 5°` 的轮的**可见偏角**（由其 locator 静止姿态作参考）
   与 `−SteerAngle` 误差 < 2°，且至少 2 个轮在转；
7. 静止轮轴方向 ≈ 模型 +X（轮胎外侧朝外，未被 locator 旋转翻面）。

## 实测物理参数（自检输出，MAN Lion's Coach `man.lions_24`）

| 轴 | locator | PositionZ | MountHeight | TrackWidth | 半径 | 转向 | 驱动 | 设计轴荷 | SpringMaxForce |
|----|---------|----------:|------------:|-----------:|-----:|------|------|---------:|---------------:|
| 0 | `a_0` | +4.75 m | −0.29 m | 2.04 m | 0.517 m | 1.00 | 否 | 6,374 kg | 110,969 N |
| 1 | `b_0` | −1.82 m | −0.29 m | 1.80 m | 0.515 m | — | 是 | 7,600 kg | 132,309 N |
| 2 | `a_2` | −3.28 m | −0.29 m | 2.04 m | 0.517 m | −0.40 | 否 | 5,026 kg | 87,495 N |

* 质量 19,000 kg；质心 (0, 0.25, 0)（车体坐标，即离地 1.25 m）。
* 车体碰撞盒：extents ≈ (1.38, 1.73, 6.63) m，offset ≈ (0, 1.18, 0.52) m（由模型 AABB 0.93/0.95 缩放，
  底 0.45 m、顶 3.90 m）。
* 视觉包围盒 2.97 × 4.23 × 13.96 m（模型原点 (−1.49, 0.01, −5.68)），总长 ~14 m。

## mod 示例（`mods/ets2_coach_mod.disabled/`）

目录名带 `.disabled` 时 `GameDataMount` 会跳过（与 `*.off`、`.` 开头同理），因此**提交在仓库里默认不生效**，
普通 Bus Driver 启动完全不受影响。启用只需改名：

```
mods/ets2_coach_mod.disabled   →   mods/ets2_coach_mod
```

它只新增一个项目自定义 SII 单元（`ets2_coach_drive_data`），不替换、不修改任何原版
`driveable_vehicle_data`：

```sii
ets2_coach_drive_data : .man_lions_24
{
    ets2_vehicle: "/def/vehicle/bus_desktop/man_lions_24.sii"
    mass: 19000
    body_origin_height: 1.0
    max_steer_angle: 53
    tag_steer_coefficient: -0.4
    suspension_travel: 0.30
    max_brake_torque: 24000
    handbrake_torque: 30000
    drag_area: 8.6
    collider_width_factor: 0.93
    collider_length_factor: 0.95
    collider_bottom_height: 0.45
    collider_top_height: 3.9
    include_interior: true
    include_addons: true
    # paint_rgb: (0.75, 0.12, 0.10)
}
```

每个字段都是可选的（缺省用代码内默认值，即上表）。启用后场景日志从
`def=builtin ets2=…` 变成 `def=/def/ets2_coach/man_lions_24.sii (mod) ets2=…`；自检同样 14/14 PASS。

**为什么 mod 定义由新代码消费、而不是走通用 `VehicleLoader`**：项目通用车辆加载器只解析
Bus Driver 的旧 PMG/PMD，ETS2 的 HashFS v2 PMG/PMD 不在它的支持范围内（且不在本任务范围内改动它）。
因此示例的正确用法是 **mod 定义 + `Ets2CoachDriveTest.tscn` 开发场景**：mod 提供可调物理参数与
ETS2 def 路径，场景负责用 ETS2 加载器组视觉、用项目物理驾驶。

启用后 `--mods-tests` 仍应保持 37/37（已验证禁用状态下 37 checks 0 failed）。

## 运行

前置：`.NET 10`；Bus Driver 数据在仓库根 `base/`（gitignore）；ETS2 1.50+ 安装 + 客车 DLC。

### 方式 A：Godot 编辑器里按 F6（推荐）

**编辑器进程不继承终端里的环境变量**，所以 `$env:BUS_DRIVER_ETS2_*` 只对命令行启动的 Godot 有效；
在编辑器里按 F6 时 `GameBootstrap` 只能在挂载前读到别的来源。把安装路径写进项目根目录的
`ets2.local.cfg`（已 gitignore，属于本机配置，不进仓库）：

```ini
# ets2.local.cfg（项目根目录）
# extra=  追加：Bus Driver 数据（bus1 地图、原版定义）在上，ETS2 在下
extra = D:\Users\SteamLibrary\steamapps\common\Euro Truck Simulator 2
dlc   = bus
```

可用键：`extra`（追加，等价 `BUS_DRIVER_ETS2_EXTRA`；单独出现时自动等价 `mode=extra`）、
`install`（替换 Bus Driver 数据，等价 `BUS_DRIVER_ETS2`，此时 bus1 不可用）、`mode`（`replace`/`extra`）、
`dlc`（`all`/`none`/`bus,iceland`）、`base`（Bus Driver 数据覆盖，等价 `BUS_DRIVER_BASE`）。
优先序：**进程环境变量 > `GameBootstrap` Inspector 字段 > `ets2.local.cfg`**。

然后：

1. Godot 编辑器打开 `scenes/dev/Ets2CoachDriveTest.tscn`
2. 右上角 ▶ 下拉选 **Current Scene**，或直接按 **F6**
3. 输出里出现 `[bootstrap] ETS2 mount from ets2.local.cfg: install=- extra=… mode=extra dlc=bus`
   和 `[ets2-coach] def=… mass=19000kg axles=3 …` 即挂载成功，`W`/`S`/`A`/`D` 即可驾驶

想确认是不是 ETS2 真的挂上了，看挂载日志那一行是否包含 `ets2 (additive): dlc_bus.scs (hashfs2, priority 107)`。

**DLC 文件不需要（也不建议）放进 `mods/`**：`dlc_bus.scs` 留在 ETS2 安装目录，由 HashFS v2 读取器
直接从安装根挂载（就是 `extra=` 那一行）；`mods/ets2_coach_mod/` 里只有一个可选的 `.sii` 物理定义，
不含任何 DLC 数据。把 430 MB 的 `dlc_bus.scs` 拷进 `mods/` 也不会让客车"自带"共享资源——
它依赖 `base_vehicle.scs`/`base_share.scs`/`base.scs` 里的车轮、材质、灯光等，仍然需要整个安装。

### 方式 B：命令行 / 无头（环境变量）

```powershell
# 0) 构建 C#（主工程）
dotnet build "Bus Driver.csproj" -v q --nologo

# 1) ETS2 以 additive 方式追加到 Bus Driver 数据之下
$env:BUS_DRIVER_ETS2_EXTRA = 'D:\Users\SteamLibrary\steamapps\common\Euro Truck Simulator 2'
$env:BUS_DRIVER_ETS2_MODE  = 'extra'
$env:BUS_DRIVER_ETS2_DLC   = 'bus'

# 2) 交互驾驶（窗口）
& 'D:\Application\Godot_v4.8-beta1_mono_win64\Godot_v4.8-beta1_mono_win64_console.exe' `
  --path . scenes/dev/Ets2CoachDriveTest.tscn
```

驾驶：`W`/`S`/`A`/`D`，按住 `Shift` = 油门全行程（键盘默认只给部分行程），`Space` = 驻车制动。
`Esc`/控制台等沿用项目全局自动加载。

### 方式 C：导出后的 exe

导出包不会把 `ets2.local.cfg` 打进 PCK（它是本机路径配置，且被 gitignore），把同一份文件放到
`Bus Driver.exe` 旁边即可：

```ini
# <导出目录>\ets2.local.cfg
extra = D:\Users\SteamLibrary\steamapps\common\Euro Truck Simulator 2
dlc   = bus
# 可选：Bus Driver 数据不在 {exe}\base 或 {exe}\base.scs 时再加一行
# base = D:\path\to\BusDriver\base
```

启动后 stdout/日志里应出现：

```text
[bootstrap] ETS2 mount from D:\...\Bus Driver.exe 所在目录\ets2.local.cfg: install=- extra=... mode=extra dlc=bus
OK: ... -> ets2 (additive): dlc_bus.scs (hashfs2, priority 107): ...\dlc_bus.scs -> ...
```

`GameBootstrap` 查找 `ets2.local.cfg` 的顺序是：`res://`（编辑器项目根）→ **exe 目录** →
当前工作目录 → Godot 用户数据目录；进程环境变量仍然优先于文件。`dlc_bus.scs` 等 DLC 留在 ETS2
安装目录，不要拷进 `mods/`。

进入游戏后按反引号打开控制台：

- `vehicle`：打开车辆选择窗口，来源筛选里会出现 ETS2 条目；
- `vehicle ets2:man_lions_24`：直接换成 MAN Lion's Coach；
- `ets2:scania_touring_23`、`ets2:volvo_9700_23` 同理。

导出包（`OS.HasFeature("template")`）默认把 `g_console` 置 1 并预创建控制台窗口，但窗口保持隐藏；直接按
反引号即可打开/关闭，不需要启动脚本。`BUSDRIVER_CONSOLE=0` 可整体关闭；`BUSDRIVER_CONSOLE_OPEN=1` 才会
在启动后自动打开。

目前只有 Coaches DLC 的 `def/vehicle/bus_desktop/*` 客车可驾驶；欧卡卡车（`def/vehicle/truck/*`）
不在支持范围内。

### 无头自检

```powershell
$env:BUSDRIVER_ETS2_DRIVE_SELFTEST = '1'
& '...\Godot_v4.8-beta1_mono_win64_console.exe' --path . --headless --fixed-fps 60 `
  scenes/dev/Ets2CoachDriveTest.tscn
```

* 正常：`Ets2CoachDriveTest PASS`，退出码 0。
* 未挂载 ETS2 客车数据（无 `dlc_bus.scs` 或 def 不可见）：打印
  `Ets2CoachDriveTest SKIP (ETS2 coach data not mounted)`，退出码 0（CI 保持绿）。
* 真正失败（视觉/物理/行驶断言不过）：打印 `Ets2CoachDriveTest FAIL …`，退出码 1。

自检内容（35 项 = 通用 14 项 + 车轮 16 项 + 刹车点头 5 项）：

1. 轴数 ≥ 2 且 `wheels = 2 × axles`（MAN 为 3 轴 6 轮）；
2. 车身网格数 > 100（实测 206）且视觉根已挂进物理体；
3. 6 轮全部接地、轮载 > 1000 N；
4. 出生射线落在可行驶碰撞层（打印 `colliderLayer=0x1`，road=True）；
5. 车体直立（up·Y > 0.9）、车体原点离地 ≈ `body_origin_height`（±0.6 m）；
6. 键盘式输入（`Input.ActionPress("throttle")` + `pedal_boost`，即真实 `GodotVehicleInputSource`）
   驾驶 **390 帧（6.5 s）**：水平位移 > 30 m、沿车体 +Z 前进 > 25 m、最高车速 > 15 km/h；
7. 结束后最多 1 个车轮瞬间离地（路面拱起可接受）、车体没有下沉/弹起（±1.0 m）；
8. 车轮视觉（见「车轮视觉」）：绑定、`groups=6`、每个组确实挂在物理轮 `Visual` 下（`IsBoundToWheelHierarchyOf`）、
   滚动量 ≈ 距离/半径、接地点向后、可见转向角 ≈ `−SteerAngle`、轮胎外侧朝外（静止轮轴 = 模型 +X）；
9. 刹车点头（新增 5 项，见「悬挂跟随修复」）：车身俯仰 < −0.15°、ETS2 轮心跟随物理轮心 < 1 cm、
   平地接地轮胎离地 < 5 mm、采样到 ≥10 帧平地接触、悬挂位移 > 5 mm。

### 截图（去掉 --headless）

```powershell
$env:BUSDRIVER_ETS2_DRIVE_CAPTURE = 'D:/tmp/ets2coach_drive_side.png'
$env:BUSDRIVER_ETS2_DRIVE_VIEW    = 'side'          # side | front | rear | top | three_quarter | front_wheel
$env:BUSDRIVER_ETS2_DRIVE_CAPTURE_FRAMES = '120'    # 先让悬挂/区块稳定
# 可选：截图时把方向盘打到底 / 踩油门，让车轮有明显转向/滚动
$env:BUSDRIVER_ETS2_DRIVE_CAPTURE_STEER  = 'left'   # left | right | 不设
$env:BUSDRIVER_ETS2_DRIVE_CAPTURE_DRIVE  = '1'
# 可选：抓刹车点头（先加速，再全刹若干帧后存图；车轮应仍贴地）
$env:BUSDRIVER_ETS2_DRIVE_CAPTURE_BRAKE  = '1'
$env:BUSDRIVER_ETS2_DRIVE_CAPTURE_BRAKE_FRAMES = '12'
# 可选：front_wheel 特写拍第几个 locator 组（0 = 左前，1 = 右前；不设则拍转角最大的轮）
$env:BUSDRIVER_ETS2_DRIVE_CAPTURE_WHEEL  = '0'
& '...\Godot_v4.8-beta1_mono_win64_console.exe' --path . scenes/dev/Ets2CoachDriveTest.tscn
```

`--headless` 不渲染，截图必须去掉。视角方向是**车体相对**的（`+Z`=前、`+X`=左）。

### 环境变量

| 变量 | 默认 | 说明 |
|------|------|------|
| `BUSDRIVER_ETS2_DRIVE_SELFTEST` | 0 | 1 = 无头自检后退出（0/1） |
| `BUSDRIVER_ETS2_DRIVE_CAPTURE` | — | PNG 路径；设置后进入截图模式（自动退出 0） |
| `BUSDRIVER_ETS2_DRIVE_CAPTURE_FRAMES` | 90 | 截图前等待帧数 |
| `BUSDRIVER_ETS2_DRIVE_VIEW` | three_quarter | `side` / `front` / `rear` / `top` / `three_quarter` / `front_wheel`（前轮特写） |
| `BUSDRIVER_ETS2_DRIVE_CAPTURE_STEER` | — | 截图时按住 `left` / `right`（转向到锁止，用于目检车轮偏转） |
| `BUSDRIVER_ETS2_DRIVE_CAPTURE_WHEEL` | — | `front_wheel` 特写选择的 locator 组序号（0 起，按 locator 顺序；不设则取转角最大的轮） |
| `BUSDRIVER_ETS2_DRIVE_CAPTURE_DRIVE` | 0 | 1 = 截图时踩油门（车轮明显滚动、车身前移） |
| `BUSDRIVER_ETS2_DRIVE_CAPTURE_BRAKE` | 0 | 1 = 截屏前全刹（抓刹车点头：车身前倾、轮胎仍贴地） |
| `BUSDRIVER_ETS2_DRIVE_CAPTURE_BRAKE_FRAMES` | 12 | 全刹保持多少帧后截图（点头在最初 10–20 帧最明显） |
| `BUSDRIVER_ETS2_DRIVE_FRAMES` | 390 | 自检驾驶帧数（60 fps → 6.5 s） |
| `BUSDRIVER_ETS2_DRIVE_LOG` | 0 | >0 时每 N 帧打印 `t/speed/gear/rpm/pos` |
| `BUSDRIVER_ETS2_DRIVE_SPAWN` | 站位 | `"x,y,z[,headingDeg]"` 覆盖出生点；未落在 Road 层时自动向左右/前后搜索最近道路并吸附 |
| `BUSDRIVER_ETS2_ANIM` | — | 透传给加载器：`wiper` / `doors` / `both`（PMA 动画，见限制）；控制台换车同样读取它 |
| `BUSDRIVER_ROUTE_SELFTEST_ETS2` | 0 | 1 = `RouteDriveTest` 自检末尾追加控制台换车段（ETS2 未挂载时 skipped） |
| `BUSDRIVER_MAP_LOAD_ALL` | 0 | 1 = 一次性加载全图（慢，调试用） |
| `BUSDRIVER_MAP_PRELOAD_TIMEOUT` | 1800 | 出生区块预加载超时帧数 |

默认出生点：`(2078.835, 76.179, -4006.164)`，heading `-115.792°`——`schoolbus2` 第 2 个站点
（MBD 节点 14347，Road 层 BUS 站位）。注意 `schoolbus2` 起点站（节点 10310）落在 terrain 层，
所以没有用它；场景对任意出生点都会做“是否在可行驶层”的检查并尝试吸附到最近道路。

## 在 RouteDriveTest / MapDriveTest 里用控制台换车（2026-11-14 晚）

客车现在**出现在 `vehicle` 命令的车辆列表里**，可以在运行中的任务/自由驾驶场景直接切换，不再需要
单独的 `Ets2CoachDriveTest` 场景：

```
`（反引号）打开控制台
vehicle list                    # Bus Driver 的 vehicle/driveable/*.sii + ETS2 客车
vehicle ets2:man_lions_24       # 换到客车（保留位姿；任务会话/评分继续）
vehicle XMQ61271                # 换回任务车辆
```

`vehicle list` 里 ETS2 条目的写法是 `ets2:<游戏内路径>`，例如
`man_lions_24  (ets2:def/vehicle/bus_desktop/man_lions_24.sii)`；当前车辆前有 `*`。
解析优先级：先匹配 Bus Driver 的 `vehicle/driveable/*.sii`，未命中才查 `def/vehicle/bus_desktop/*.sii`
（同名时原版车辆胜出）。可接受的写法：

| 写法 | 例 |
|------|----|
| 列表里的完整条目 | `vehicle ets2:def/vehicle/bus_desktop/man_lions_24.sii` |
| 带 prefix 的绝对路径 | `vehicle ets2:/def/vehicle/bus_desktop/man_lions_24.sii` |
| 主干名 | `vehicle ets2:man_lions_24` / `vehicle man_lions_24` |

实现（3 个新文件 + 2 个场景接线）：

| 文件 | 作用 |
|------|------|
| `src/core/fs/Ets2CoachCatalog.cs` | 引擎无关：枚举 `def/vehicle/bus_desktop/*.sii`、`ets2:` 命名空间与名字/路径解析（核心层，`--ets2-extra-tests` 覆盖 24 项） |
| `src/loaders/Ets2CoachVehicleFactory.cs` | 用 mod 的物理定义 + 选中的 ETS2 车体调用 `Ets2CoachDriveRig.Build`，返回可直接驾驶的 `VehicleController`；失败时保留旧车 |
| `src/game/RouteDriveTestScene.cs` | `ListVehicles()` 合并两类车辆；`SwitchVehicle()` 分流；新增 opt-in 自检段 `BUSDRIVER_ROUTE_SELFTEST_ETS2=1` |
| `src/vehicle/physics/dev/MapDriveTestScene.cs` | 同一套列表/切换（自由驾驶场景） |
| `src/loaders/Ets2CoachDriveRig.cs` | `Build(..., Ets2CoachDriveDef? definition)`：复用 mod 的物理参数，只替换车体 def |

行为与边界：

* 车辆在**当前位姿**重建（速度清零、yaw 保留），任务会话、分数、乘客、地图流加载都不重置
  （走 `RouteDriveController.SetVehicleForDebug`，与 Bus Driver 内部换车同一路径）。
* 客车没有电动适配器，切走时捕获的 `ElectrifiedSessionState` 不会被恢复：切回纯电车辆是全新电池状态。
* 物理仍是 MAN 的调校（19 t、53° 转向角、`d2676` 动力链）；换 `scania_touring_23` / `volvo_9700_23`
  只换车体（轴数/轴距/发动机/变速仍按各自 def 推导），整车参数不随车种重标定。
* 装配是同步的（约 24 万三角形），控制台会短暂卡一下；ETS2 未挂载时列表里没有 `ets2:` 条目，
  敲了只会得到 `vehicle: unknown vehicle …`。
* `mods/ets2_coach_mod` 只是可选覆盖：没有它也能用（内置默认值）。

**换车落点（2026-11-15 修复）**：新车身按**自己的静止高度**放到旧车所在位置的地面上，而不是照抄旧车体
原点 Y。XMQ6127 的模型原点离地只有 0.245 m，客车 rig 的原点在 1.0 m；直接抄 Y 会把客车的轮胎埋进路面
约 0.75 m，悬挂压到底后被弹力整台弹起（实测弹到 5.2 m 高再落下）。现在
`VehicleSpawnHelper.PlaceReplacementAt` 用 road|terrain 射线取地面高度 + `ComputeRestBodyY`（射线失败时
用两车静止高度差换算），只保留 yaw、摆正车身、清零速度。`BUSDRIVER_ROUTE_SELFTEST_ETS2=1` 会对目录里
**每一台**客车做一次 `XMQ → 客车 → XMQ` 往返，断言落点 = 自身静止高度（±5 cm）、没有弹跳
（超过初始/落定高度 15 cm 即失败）、所有车轮接地。

无头验证（`BUSDRIVER_ROUTE_SELFTEST=1` + `BUSDRIVER_ROUTE_SELFTEST_ETS2=1`，ETS2 additive + `dlc_bus`）：

```
RouteDriveTest self-test ETS2: man_lions_24 placement oldRel=0.245 newRel=1.000 expectedRel=1.000
  maxRel=1.136 settledRel=1.070 wheels=6 grounded=6 meshes=188
RouteDriveTest self-test ETS2: back on 'vehicle/driveable/XMQ61271.sii' wheels=4 grounded=4 rel=0.230 expectedRel=0.230
RouteDriveTest self-test ETS2: scania_touring_23 placement oldRel=0.230 newRel=1.000 expectedRel=1.000
  maxRel=1.136 settledRel=1.069 wheels=6 grounded=6 meshes=166
RouteDriveTest self-test ETS2: volvo_9700_23 placement oldRel=0.230 newRel=1.000 expectedRel=1.000
  maxRel=1.140 settledRel=1.069 wheels=6 grounded=6 meshes=197
RouteDriveTest PASS
```

该自检段在任务结算/存档/评分断言之后执行，所以换车不会影响既有的线任务自检；ETS2 未挂载时打印
`console coach switch skipped` 且不计失败。`vehicle list` 的 `*` 标记、每台客车的落点/弹跳/接地，以及
切回任务车辆都在段内断言。

## 验证记录（2026-11-14）

构建：`dotnet build "Bus Driver.csproj" -v q --nologo` → **0 个错误**（warnings 为既有基线）。

无头自检（ETS2 additive + `dlc_bus`）：

```
[ets2-coach] scene: map=/map/bus1.mbd streaming=True selftest=True capture=-
[ets2-coach] spawn chunk loaded in 10 frames (chunks=11 origins=219)
[ets2-coach] spawn ground y=76.28 colliderLayer=0x1 (road bit=True)
[ets2-coach] def=builtin ets2=/def/vehicle/bus_desktop/man_lions_24.sii
[ets2-coach] mass=19000kg axles=3 wheels=6 grounded=6/6 meshes=206 tris=239631 anim=-
[ets2-coach]   axle0 locator=a_0 z=4.75 mountY=-0.29 track=2.04 r=0.517 steer=1.00 drive=no kerb=6374kg spring=110969N
[ets2-coach]   axle1 locator=b_0 z=-1.82 mountY=-0.29 track=1.80 r=0.515 steer=no drive=yes kerb=7600kg spring=132309N
[ets2-coach]   axle2 locator=a_2 z=-3.28 mountY=-0.29 track=2.04 r=0.517 steer=-0.40 drive=no kerb=5026kg spring=87495N
[ets2-coach] model bounds pos=(-1.49,0.01,-5.68) size=(2.97,4.23,13.96)
[ets2-coach] body origin y=1.00m above ground; visual=(0, -1, 1.8107721) yaw=-180.0deg
[ets2-coach] drive frames=390 travelled=31.7m forward=31.7m maxSpeed=29.4km/h endSpeed=29.6km/h bodyY=1.06m yaw=-117.5deg
[ets2-coach] selftest checks=14 failed=0
Ets2CoachDriveTest PASS
```

mod 验证：把目录改名为 `mods/ets2_coach_mod` 后重跑自检 →

```
[ets2-coach] def=/def/ets2_coach/man_lions_24.sii (mod) ets2=/def/vehicle/bus_desktop/man_lions_24.sii
[ets2-coach] selftest checks=14 failed=0
Ets2CoachDriveTest PASS
```

随后已改回 `.disabled`；`dotnet run --project tools/BusDriver.Smoke -- --mods-tests` → **37 checks, 0 failed**
（禁用目录存在时被正确跳过）。

截图（1920×1080，`D:/tmp/ets2coach_drive_{side,front,three_quarter}.png`，非仓库内容）目检结论：

* `side`：客车停在 BUS 站位标线上，前轴 + 双后轴共 6 轮全部落在沥青路面，车身水平、无下沉/漂浮，
  车头（挡风玻璃一侧）朝向车道前方，与站点及道路方向一致；车身深蓝（DLC 车漆）。
* `front`：MAN 车标、挡风玻璃、雨刮、后视镜可见；车辆位于车道内、正对行驶方向。
* `three_quarter`：整车比例（长约 14 m、宽约 3 m）与地图路灯/站牌尺度一致。

### 车轮视觉修复（2026-11-14 晚）

无头自检 29/29 PASS：

```
[ets2-coach] wheel visuals: groups=6 nodes=30 unmatchedWheels=0 unknownGroups=0 frames=439 stepped=7.32s maxOmega=21.7
  [wheel_a_0 wheel=Axle0_R meshes=5 r=0.517 ...] [wheel_a_1→Axle0_L] [wheel_a_2→Axle2_R] [wheel_a_3→Axle2_L]
  [wheel_b_0→Axle1_R] [wheel_b_1→Axle1_L]
[ets2-coach] wheel debug: wheel_a_0: baseX=(1,0,0) baseY=(0,1,0) baseZ=(0,0,1) scale=(1,1,1)
  spinTotal=61.066 bottom=(0,0,-1)
[ets2-coach] selftest checks=29 failed=0
Ets2CoachDriveTest PASS
```

`spinTotal = 61.066 rad` 与 `31.7 m / 0.517 m = 61.3 rad` 一致；`bottom = (0,0,-1)` 表示正滚动把接地点向
车尾推（正确）；转向段 4 个前/随动轮的可见偏角与 `−SteerAngle` 误差 < 2°。

截图（`_VIEW=front_wheel`，`D:/tmp/ets2coach_wheel_{none,left,right}.png`，非仓库内容）目检：
`none` 时轮辋正面朝向镜头，`left` / `right` 时轮胎胎面朝镜头方向明显偏转，与 `steer0` 读数一致。

### 车轮朝向修复（2026-11-14 晚）

接线之后截图发现**两侧轮胎都是内侧朝外**（轮辋螺母面朝车身、外侧只看到光板胎侧）。根因是
`Ets2BusLoadOptions.UseWheelLocatorRotation` 默认 `true`：客车底盘 `wheel_*` locator 的旋转是
**绕模型 Z 轴 180°**（`baseX=(-1,0,0) baseY=(0,-1,0)`），而 SCS 车轮模型已按 `left`/`right` variant
分侧建模，两侧都被这个 Z 轴翻转把外侧面转向车身。改为默认 `false`（只取 locator 位置）后两轮辋面
都朝外，且自检新增第 29 项断言 `RestAxleOf(i) ≈ +X`。

修复前后对比（同一 `_VIEW=front_wheel` 特写，左为修复前的光板内侧，右为修复后的轮辋/螺母/MAN 轮毂）：

```
修复前 baseX=(-1,0,0) baseY=(0,-1,0)：内侧朝外       修复后 baseX=(1,0,0)：外侧朝外
```

截图复查：`_VIEW=front_wheel` + `_CAPTURE_WHEEL=0/1` 分别拍左右前轮，修复后两侧都能看到轮辋孔、
螺母圈与 MAN 轮毂标志；`_VIEW=side` 整车侧面也一致。相关截图（非仓库内容）：
`D:/tmp/wheel_before_0.png`、`D:/tmp/wheel_after_{0,1}.png`、`D:/tmp/coach_wheels_side.png`。

回归（`BUS_DRIVER_ETS2*` 未设置）：`--ets2-extra-tests` 91、`--ets2-def-tests` 1523、`--ets2-model-tests` 170、
`--ets2-anim-tests` 143、`--scs-v2-tests` 87、`--gdeflate-tests` 924、`--scs-tests` 62、`--mods-tests` 37
全部 0 failed；`--vfs-mount-tests` 20/20，但**启用 `mods/ets2_coach_mod` 时会失败 2 项**（挂载层多出 mod 层，
断言按「无 mod」口径写），改名回 `.disabled` 即恢复 20/20 —— 本地启用 mod 的预期副作用，不是回归。

### 悬挂跟随修复（2026-11-14 晚）

现象：在 `RouteDriveTest` 里用控制台换到客车后，重刹时**车身前倾但轮胎跟着车身一起转**——后轮甚至
离地抬起；同一场景里原版巴士的车轮则始终贴地。

根因：ETS2 车轮网格是车体视觉根（`Ets2CoachVisual`）的子节点，`Ets2CoachWheelVisuals` 之前只写了
转向 + 滚动两个旋转，**没有写悬挂位移**。物理轮的真实轮心在车体坐标里是
`mount − bodyUp × WheelController.SpringLength`：刹车点头时前轴弹簧压缩（轮心相对车身上升）、后轴伸长
（轮心相对车身下降），原版巴士的 `WheelController.Visual` 每帧用 `(0, −spring.Length, 0)` 体现这件事，
而 ETS2 轮胎固定不动，于是后胎跟着车尾一起抬起来。

修复（两版）：

1. **第一版（`bce4b95`，已删除）**：在每帧变换里手工加 `RestSpringLength − SpringLength` 的位移。它修好了
   现象，但等于在同一份"轮子视觉约定"上再抄一遍 `WheelController.UpdateVisual`——约定一改就会漂移
   （这次 bug 本身就是这么来的）。
2. **当前版本（`2026-11-14` 二次重构）**：`Ets2CoachWheelVisuals` 不再每帧写 transform，而是把每个
   locator 组 **reparent 到物理轮的 `Visual` 子节点**（见「车轮视觉」）。转向、滚动、`(0,−spring.Length,0)`
   悬挂位移都由 `WheelController.UpdateVisual` 的层级动画直接提供：悬挂跟随成为结构保证，`HubErrorOf()`
   恒为 0，不会再出现"物理约定升级、ETS2 视觉忘了同步"。

自检（35 项；其中刹车点头 5 项在既有断言之后；先传回出生点、直线加速 240 帧再全刹 90 帧，避免长距离
行驶后压到路缘导致接地测量失真）：

```
[ets2-coach] brake dive: 21.6->3.6 km/h pitch=-0.21deg worstHubError=0.0000m
  worstContactError=0.0012m maxLift=0.017m flatFrames=90 minGrounded=6/6
[ets2-coach] brake dive worst contact: frame=20 group=0 bodyY=1.000 wheel=Axle0_R grounded=True
  spring=0.188 radius=0.517 hub=(...,76.79495,...) bottom=(...,76.27776,...) hit=(...,76.278946,...) normal=(0,1,0)
[ets2-coach] selftest checks=35 failed=0
Ets2CoachDriveTest PASS
```

* `worstHubError = 0.0000 m`：6 个 ETS2 轮心与物理轮轮心严格一致（结构保证）；第一版是 0.3 mm，
  而修复前该值就等于悬挂位移（重刹时 1–2 cm，路面颠簸/压过路缘时可到 10 cm 以上）。
* `worstContactError = 1.2 mm`：平地接地时胎底与接触点重合；修复前后轮会悬空同样的量。
* `maxLift = 17 mm`：悬挂确实推动轮胎网格上下运动（轮胎不是被焊死）。
* `pitch = −0.21°`、`minGrounded=6/6`：车身确实前倾且不抬轮（客车的弹簧/三轴比原版巴士硬，点头角小）。
* 新增断言 `IsBoundToWheelHierarchyOf`：每个组必须真的挂在物理轮 `Visual` 下，防止以后又退回手写变换。

回归：`RouteDriveTest` 自检（含 `BUSDRIVER_ROUTE_SELFTEST_ETS2=1` 换车往返）PASS；`VehicleDynamicsTest` 14/14、
`Ets2BusTest` PASS、`--ets2-extra-tests` 91、`--ets2-def-tests` 1523、`--ets2-model-tests` 170、
`--ets2-anim-tests` 143、`--mods-tests` 37、`DebugConsoleTest` 28 全绿。

## 已知限制与后续 hook

1. **车轮视觉已接物理轮（2026-11-14 修复，含悬挂行程）**：`Ets2CoachWheelVisuals` 用 locator 分组 +
   最近距离配对，用 `AngularVelocity` 驱动滚动、`SteerAngle` 驱动转向、`SpringLength` 驱动垂向悬挂位移
   （详见「车轮视觉」与「悬挂跟随修复」）。仍有的近似：轮胎只做「整体平移 + 绕轴滚动 + 绕 Y 转向」，
   没有逐轮外倾角/前束、悬挂几何引起的轮距变化，轮胎半径取 locator 推导值而不是随载荷变化；
   视觉上不表现轮胎/轮辋形变。物理轮的默认圆柱视觉仍被替换为空节点，避免两套轮子叠在一起。
2. **PMA 动画未接线**：M5 已提供 `Ets2Pma` / `Ets2Animations` / `Ets2PmaPlayer`，加载器选项
   `Ets2BusLoadOptions.Animation` 支持 `wiper` / `doors` / `both`；本 rig 已把 `BUSDRIVER_ETS2_ANIM`
   透传给加载器，但场景没有创建播放器、没有按键绑定（雨刮/车门不会动）。这是明确的 hook 点。
3. **PMC 碰撞被简化**：视觉根中的 `StaticBody3D`/`Area3D`（PMC 碰撞代理）被剥离，改用单个
   `BodyColliderExtents` AABB 盒（约 2.76 × 3.45 × 13.26 m，离地 0.45–3.9 m）。
   后视镜、保险杠角、车门等局部形状不单独参与碰撞。
4. **悬架行程未逐轴**：ETS2 `residual_travel[]` 为 0.12/0.08/0.08 m，本实现统一用
   `suspension_travel = 0.30 m`（项目轮模型的舒适范围）；弹簧按轴荷标定到 35% 静压缩。
5. **AMT/倒挡近似**：ETS2 TipMatic 12F/4R 有 4 个倒挡，这里只建 1 个（−15.54）；
   换挡点 1600/1000 rpm 是经验值（未消费 ETS2 的 `rpm_range_low_gear/high_gear`）；
   缓速器 3 挡、上限 3000 Nm。起步为项目自动离合（无液力变矩器），加速比真车略慢
   （19 t 在 6.5 s 内到 ~29 km/h）。
6. **车漆**：默认使用 DLC `paint_job/color7m_b`，截图为深蓝近黑；可用 mod `paint_rgb` 覆盖。
   加载器会打印 `f_intake_bar: no variant selected; all PMG groups are visible`（无视觉影响）。
7. **内饰/仪表**：内饰已随视觉加载，但没有驾驶舱相机，也没有把 ETS2 仪表动画映射到项目
   `VehicleDashboardHud`（HUD 显示项目自己的物理仪表）。
8. **其他车种未实测**：`vehicle ets2:scania_touring_23` / `vehicle ets2:volvo_9700_23` 可以走
   同一条加载链（轴数/轴距/发动机/变速按各自 def 推导，整车物理仍是 MAN 的调校），但只实测了
   MAN Lion's Coach。
9. **前提**：ETS2 1.50+（HashFS v2）+ 客车 DLC + M6 的 additive 挂载；Bus Driver 数据必须存在。

## 相关文档

* [`docs/ets2-bus-scene.md`](ets2-bus-scene.md)：ETS2 客车纯视觉场景（M4/M5，PMA/PMC）
* [`docs/ets2-bus-formats.md`](ets2-bus-formats.md)、[`docs/ets2-model-formats.md`](ets2-model-formats.md)：SII / PMG / PMD 格式
* [`docs/scs-hashfs-v2.md`](scs-hashfs-v2.md)：ETS2 1.50+ HashFS v2 与 additive 挂载
* [`docs/driving-simulation.md`](driving-simulation.md)：项目车辆物理/驾驶层
* `AGENTS.md` 开发场景表（新增本场景一行由 Lead 维护）
