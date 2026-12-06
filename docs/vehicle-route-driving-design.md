# 车辆与线路驾驶设计方案

> 当前运行环境（2026-10-24）：Godot 4.8 beta1 .NET 版，主工程 `Godot.NET.Sdk/4.8.0-beta.1`，Jolt Physics；主工程与独立 Smoke、MaterialCheck 工程统一为 `net10.0`，不再维护 .NET 8 兼容。场景命令使用 4.8 控制台，后文历史记录按各自日期和实际引擎版本解读。

> 更新日期：2026-11-26。输入抽象、车门联锁/PMA、车辆功能与仪表已完成；引擎无关的任务/线路数据层（`src/core/game/`）与 Godot 运行时（`RouteDriveTest`/`RouteDriveController` + M4 结算/高分 UI）均已实现并端到端自检。本文保留设计说明；当前验收状态与优先级见 [roadmap.md](roadmap.md) 与 [parity-checklist.md](parity-checklist.md)。

## 1. 目标

下一阶段聚焦“一条公交线路完整可驾驶”的垂直切片，暂不继续扩展底层车辆物理、AI 交通或完整菜单。

新增 `RouteDriveTest.tscn`，实现：

1. 从任务 SII 加载线路、地图和指定车辆。
2. 在任务起点生成车辆。
3. HUD 显示下一站、距离、计划时间和乘客数。
4. 正确识别目标站、错误站和冲站。
5. 停稳、拉驻车制动、开门后完成上下客。
6. 关门发车后自动切换下一站。
7. 跑完全线后显示时间与基础评分。

首个版本只实现 `bus_lane_mission_ctrl`。监狱线（`prison_mission_ctrl`）自 2026-11-12 起可装配并验证评分策略，2026-11-13 起到站改为 checkpoint drive-through（见 §7.3 S4 更新），但直升机 quest item 等玩法差异仍未实现；AI 交通已于 2026-11-10 接入任务场景、2026-11-14 接入评分事件（`0x0C` 碰撞、`0x0E/0x0F` 信号）；3D 乘客、完整导航和原版评分对等放到后续阶段。

## 2. 现有基础与缺口

### 2.1 可直接复用

- `VehicleController` 已有完整物理输入和车辆状态。
- `VehicleLoader` 可从车辆 SII 生成模型、轮组、碰撞和物理参数。
- `BusStopZone` 与 `BusStopOriginHandler` 已生成站点触发区。
- `MapDriveTestScene` 已验证整张地图可以驾驶。
- `MapDriveTestScene` 默认按范围流加载（512/768 m），先等出生区块与碰撞就绪，再生成车辆并射线落地；线路场景复用此顺序。
- `IVehicleInputSource`、`VehicleCommandState`、独立 `door_toggle`、`VehicleDoorSystem`、PMA 绑定与 `VehicleDashboardHud` 已实现。
- 2026-10-21 复跑动力学 8/8、车辆功能 40/40（S6 时 53/53）、核心烟雾测试与 MapStreamTest 通过；A/D 转向方向、车门 PMA 动画、调试无联锁已修；`bus1.mbd` 包含 279 个站点、3 个 QuestPoint 和 7615 个 Origin。MapStreamTest 退出有资源占用诊断，仍需排查。

### 2.2 主要缺口

- `src/core/game/` 数据层已实现：任务目录扫描、`airport1` 线路装配、数组/资源/引用校验、`--dump-missions` / `--dump-route airport1` 与 `MissionDataTests`（`--mission-tests` 232 项）。运行时核心也已实现：`RouteSession`（状态机、分段倒计时、乘客上下车、错误站拒绝）、`ScoreLedger`（原版事件子集、质量分、准点分、里程奖励）、`RouteDebriefing`（结算行）。
- Godot 适配层已实现首版：`RouteDriveTestScene`（按 `RouteDefinition` 加载地图/车辆/spawn/环境/站点/流加载）、`RouteDriveController`（逐帧推进、按进站段方向的停靠判定、开门确认/停站计时、错误站提示、结算）、`RouteHud`（线路/下一站/停车准确性/时刻表/乘客/车门/评分/结算面板；M3 起为 `GameHudView` 薄包装），场景 `scenes/dev/RouteDriveTest.tscn`（默认线路 `schoolbus2`，`BUSDRIVER_ROUTE_MISSION` 可覆盖）。
- 已实现（2026-11-26 复核）：正式任务选择/结算/高分榜 UI（M2–M4）、音频总线 + 车辆引擎声（M1）、AI 交通车流与任务评分事件源（2026-11-10/14）、监狱线专属结算行（2026-11-13，4/6 行）、冲站 `0x01`/信号 approach `0x07/0x09`/6 秒到站演出/按站 sun-sky 切换（2026-11-27）。仍未实现：`DoorServicePoint` 与驻车制动联锁停靠、冲站记录、评级阈值映射、交互式（非自检）实车驾驶验收、3D 乘客/完整导航、监狱线直升机玩法；任务状态跨区块卸载保留只由引擎无关 `RouteSession` 结构保证，尚未做卸载/重载回归。
- 监狱线 `prison_mission_ctrl` 数据管线自 2026-11-12 起支持装配（`prison1/3/4` 真实数据通过，稀疏 `entering_passengers` 补 0 属 inference）；到站流程已按 `FUN_004e27f0` 证据改为 checkpoint drive-through，直升机目标等玩法差异仍未实现。见 §7.3 S4 更新。
- `WorldRegistry` 依赖区块实际生成后才收集 QuestPoint，不能作为线路权威数据源（数据层已验证不需要它）。

## 3. 分层架构

### 3.1 引擎无关数据与规则层

代码放入 `src/core/game/`，命名空间使用 `BusDriver.Core.Game`。

```text
MissionCatalogEntry（任务目录行）
└── RouteDefinition（RouteAssembler 产物）
    ├── RouteSpawnPose（首站节点 position + 首段行车方向，含来源说明）
    ├── VehicleSiiPath / VehicleModelPath / VehicleCollisionPath
    ├── Suns / Skies（sun_idx / sky_idx 经 SunSkyDatabase 解析）
    └── RouteStopDefinition[]
        ├── StopId / StopNum / MbdNodeIndex
        ├── Vec3 Position / Direction（Forward）
        ├── PlannedDriveSeconds / PlannedDwellSeconds
        ├── PlannedArrivalSeconds / PlannedDepartureSeconds
        ├── EnteringPassengers / MaxLeavingPassengers
        └── CameraPlacement / PassengerModelPath
```

核心类型（`src/core/game/`，均已实现）：

| 类型 | 职责 |
|---|---|
| `MissionCatalogLoader` | 通过 `GamePaths.Vfs` 枚举 `def/route/*.sii`，生成任务目录与解析错误 |
| `RouteAssembler` | 关联 Mission → `bus_line_data_table.data_table[i]` → `bus_line_data.node_index` → MBD `BusStop.stopID` → `BusStop.nodeIndex` → MBD 节点；不依赖 QuestPoint 或区块生成 |
| `RouteDefinition` / `RouteStopDefinition` | 引擎无关线路/站点数据，含时刻表累计、乘客数组、相机 placement 与资源路径 |
| `MissionDataException` | 携带任务 ID、字段名和具体原因，命令层据此返回非零退出码 |
| `RouteSession` | 线路运行状态机（已实现）：`Idle→EnRoute→AtStop→Finished`、分段倒计时、时刻表早晚点、先下后上/容量上限、错误站拒绝、事件流 |
| `TimetableEvaluator` | 数据层已算入 `RouteDefinition` 的 `PlannedArrival/DepartureSeconds`；运行时倒计时与 `ScheduleDelta` 已并入 `RouteSession` |
| `PassengerLedger` | 上下客、载客量和容量已并入 `RouteSession`（首版只记数量，不生成角色） |
| `ScoreLedger` / `RouteDebriefing` | 原版事件子集（分值/质量比例）、两项 0..1 质量分与显示分、准点分、里程奖励、罚分累计（已实现）；`RouteDebriefing` 生成 5 行结算文本（乘客 / 准点率 / 驾驶加分 / 驾驶处罚 / 总分；电动 +2 能量行） |
| `DrivingEventLedger` | 冲站/开门行车等事件仍待实现；当前仅有错误站、晚点、到站、完成事件 |

核心逻辑不得持有 `Node3D`、`Area3D` 或 Godot `Vector3`，世界坐标统一使用引擎无关的 `BusDriver.Core.Vec3`。`FsVec` 是 `src/FsVec.cs` 中 Godot 侧的 `Vec3→Vector3` 转换器，`src/core/` 禁止引用，故本层用 `Vec3`，Godot 适配层再经 `FsVec` 转换。

### 3.2 Godot 运行时适配层

代码放入 `src/game/`，命名空间使用 `BusDriver.Game`。

| 类型 | 职责 |
|---|---|
| `RouteDriveController` | 任务加载、地图初始化、车辆生成、线路推进（已实现；停靠检测/服务流程首版内联，未拆独立 adapter） |
| `RouteDriveTestScene` | 开发场景：`RouteDefinition` 解析、环境/流加载/车辆生成/站点呈现与 `BUSDRIVER_ROUTE_SELFTEST` 无头自检（已实现）；默认线路 `schoolbus2`，`BUSDRIVER_ROUTE_MISSION` 覆盖、控制台 `route` 运行中换线（2026-10-26） |
| `RouteHud` | `GameHudView` 薄包装（M3 起）：保留阶段/下一站/距离/计划/实际/乘客/车门/评分等 8 行接口与自检；玩家 HUD 由 V5 角落仪表卡 + 建议条/小地图呈现，见 [ui-hud-advisor-v5-impl.md](ui-hud-advisor-v5-impl.md) |
| `StopDetectorAdapter` / `StopServiceController` | 首版由 `RouteDriveController` 内联实现（半径+进站段方向+静止保持判定、`DockingReady` 后由玩家开门确认、停站计时）；服务点与联锁拆分待 P3 |
| `RouteStopPresentation` | 已实现（2026-10-22）：地图区块流生成站点 plate/shelter/zone，`BusStopSpawner.SetPlateActive/IsPlateActive` 切换 active/inactive 站牌，`RouteDriveTestScene` 按 `RouteSession.NextStopIndex` 高亮目标站的橙色停车区域（见 §5.3）；2026-10-24 起按 PMD look 名 `active/inactive` 切换站亭的绿色/灰色表情，并在世界加载/区块生成阶段一次性应用（见 §5.4） |

线路状态机：

```text
Loading → Briefing → EnRoute → Approaching
        → Docked → Boarding → ReadyToDepart
        → EnRoute → … → Completed / Failed
```

## 4. 线路数据组装

### 4.1 数据源

- Mission SII：地图、车辆、线路名、行驶时间、停站时间和乘客数据。
- `BusLineData` / `BusLineDataTable`：线路节点和顺序。
- MBD `BusStop`：`stopID`、`stopNum` 和世界节点。
- MBD `QuestPoint`：任务名与任务节点（本次 `airport1` 验证表明线路组装不需要它；保留供后续任务标记/任务点使用）。
- `bus_stop.def`：站点模型、站牌和检查半径。

### 4.2 组装规则（已实现并验证，2026-10-21）

无头验证入口：

```powershell
dotnet run --project tools/BusDriver.Smoke -- --dump-missions
dotnet run --project tools/BusDriver.Smoke -- --dump-route airport1
dotnet run --project tools/BusDriver.Smoke -- --mission-tests
```

`airport1` 实测关联链（5/5）：

```text
/def/route/airport1.sii：mission.airport1（controller_type=bus_lane_mission_ctrl，
  vehicle_data=vehicle.xmq61271, time_table_name=/def/mission/airport1.sii, map_name=bus1）
→ data_table[0..4] = _nameless.1072.FFB8 / _nameless.106C.57C8 / _nameless.106C.57E0 /
  _nameless.106C.57B0 / _nameless.107C.CFF0
→ bus_line_data.node_index = 490 / 199 / 189 / 202 / 406
→ MBD BusStop.stopID = 上述值（origin 6826/5432/5073/5583/5716）
→ BusStop.nodeIndex = 15340 / 12548 / 11823 / 12896 / 13169
→ MbdNode.position / direction
```

- `bus_line_data.node_index` 的业务语义是 **`BusStop.stopID`**，不是 MBD 节点索引；误按节点索引或 origin 索引解释在 `airport1` 上 5/5 失败。
- 站序完全由 `data_table` 指针顺序决定；`airport1` 由数据得到 **5 站**（不是硬编码，也不是按距离凑数）。
- 起点/朝向：route 与 mission SII 均无 spawn/start/position 字段；出生**位置**取首站解析出的 MBD 节点 `position`，出生**朝向**取首段（站 0→站 1）行车方向。依据：`airport1` 首站 `node.direction` 归一化朝向为 −102°，与首段方向 167.001° 相差 90.999°；对全部 35 条可解析公交线统计，首站 `node.direction` 与首段方向夹角中位数 92.4°（35 条中 34 条 > 45°），说明站点 `direction` 指向站台/路侧而非行车方向，直接用作车辆朝向会让车横在车道上。`bus_stop_cameras[0]` 是距首站节点 18.012 m 的站台电影机位，不是车辆位姿；不按“下一站方向”或“最近站点”推断（首段方向来自时刻表站序，不是最近点）。
- 数组校验（全部显式报错，不做补齐/回退）：`driving_times` / `bus_stop_times` / `entering_passengers` / `max_leaving_passengers` / `bus_stop_cameras` 的声明计数与条目数、条目数与站数必须一致；`passengers` 允许条目数≠站数（缺项记为空，非空模型路径必须经 VFS 存在）；`icons` 是任务级数组（`airport1` 4 条），不参与站数校验。
- 资源校验：地图 `/map/<map_name>.mbd`、时刻表、任务车辆（枚举 `vehicle/**/*.sii` 后按 unit 名忽略大小写唯一匹配）、车辆 `model` / `collision`、`sun_idx` / `sky_idx` 均必须存在；缺失时抛出 `MissionDataException(任务, 字段, 原因)`，CLI 以 exit 1 结束。
- 运行时首版已实现（2026-10-21，`RouteDriveTest` 自检 PASS，见 §8/§11.2）；剩余为停靠服务点/驻车联锁、冲站记录、评级阈值映射与真实驾驶验收（见 §10）。

正式线路必须使用原始任务中的 ID、Token 和节点顺序，禁止用“距离最近的站点”推断站序。最近点方法只能作为调试回退，并必须输出警告。

## 5. 站点与停靠逻辑

### 5.1 停靠判定

首版实现（`RouteDriveController`）：**对齐基准是进站段行车方向 `RouteStopDefinition.ApproachForward`**（上一站→本站；首站取首段方向），不是 MBD 站点 `node.direction`——后者指向站台/路侧，35 条可解析公交线中首站方向与首段方向夹角中位数 92.4°，直接拿来对齐会让车辆横在车道上（`airport1` 为 −102° vs 167.001°）。判定条件：水平距离 ≤ `ArrivalRadius`（12 m）、车身 +Z 与 `ApproachForward` 水平夹角 ≤ `HeadingToleranceDegrees`（20°）、`|ForwardSpeed| ≤ StoppedSpeedMs`（0.5 m/s）持续 `StoppedSeconds`（0.5 s）。

满足后控制器置 `DockingReady=true` 并提示开门；**不再自动开门**，由玩家按开门键（`door_toggle`，受 `VehicleDoorSystem` 既有联锁约束：停稳 + 手刹/驻车制动）确认。开门后调用 `RouteSession.ArriveAtStop`，按计划（缺时刻表用 `FallbackDwellSeconds`）停站计时，计时结束自动关门并 `CompleteStop` 推进。HUD 实时显示距离/夹角/速度/保持时间四组判断值与 READY 状态（见 §9）。

该实现用于无头自检和首条线闭环，**尚未**接入 `DoorServicePoint` 与“服务点位于检查半径内”条件（P3 待办）；参数均为 `[Export]`，可与原版录像对照调整。“开门确认”按用户反馈实现；原版是否要求开门才推进尚未直接取证。

错误站已实现：进入目标站之后的任一未服务站点半径时向 `RouteSession` 报错站（拒绝、不推进、不计分），并有 5 s 冷却；冲站（离开目标站区域但未完成停靠）尚未记录。

### 5.2 车门服务点

首版停靠判定使用车辆原点，`DoorServicePoint` **尚未实现**（P3）：需要从车辆模型定位器推导服务点，定位器缺失时使用车型可配置的默认前门坐标。当前停靠判定不依赖该点（服务由玩家开门确认）。

### 5.3 目标站橙色停车区域（active plate，2026-10-22 实现）

原版数据里每个站点有 active/inactive 两套地面站牌（`bus_stop.def` 的 active plate / inactive plate 列，`BusStopDefEntry.ActivePlatePmdPath` / `InactivePlatePmdPath`）。地图区块流生成站点时只构建 inactive 变体，因此激活线路的下一站看不到原版的橙色停车区域。

实现：
- `BusStopSpawner.AttachTo` 在 stop root 上记录 `bus_stop_num`，新增 `SetPlateActive(Node3D stopRoot, bool active)` / `IsPlateActive(Node3D stopRoot)` / `CurrentPlatePmdPath(Node3D stopRoot)`：按 stopNum 重新查 def，取 `ResolvePlatePmdPath(active)`，替换 `plate_pivot` 下的站牌网格实例（缓存模板，deactivate 换回 inactive 或移除）。def 没有对应变体时（`NOPLATE-*`、`A_invisible-route-*` 只有 active 站牌）该状态不挂站牌，**不回退另一变体**；`AttachPlate` 把实际挂载的 PMD 写入 `plate_pmd` meta。
- `RouteDriveTestScene._Process` 跟踪 `RouteSession.NextStopIndex`：目标站变化时熄灭上一站、点亮新目标站；任务完成时全部熄灭；区块卸载导致节点释放时跳过，重新流入后自动重亮。
- 地面高度：站点 MBD 节点的 Y 低于路面（`airport1` 站 0/1 节点 y=-0.5，实测路面约 -0.21），active plate 平面若按节点高度放置会被路面深度遮挡。原版材质是 decal（`bus.dif.decal.add.fx`），推测由引擎贴花/深度偏移贴到路面；首版未改材质管线，改为对地面做 `VehicleGroundMask` 射线并抬高 `plate_pivot`（命中点 +0.02 m；无命中回退局部 +0.35 m）。
- 站牌模型构成（`ground_sign_road_active.pmd`，`--stop-plate-probe` 临时探针实测后已删除）：3 个网格 / 2 个材质——4 顶点平面 quad（`bus.dif.decal.add.fx`，`signs_02a.dds` 橙色停车区域 5×15.2 m，法线朝上）+ 两侧竖向发光面（`bus.dif_lum.add.fx`，`signs_01a.dds` 黄色箭头）；inactive 只有 1 个 `bus.dif.a.decal.over.fx` 平面（`ground_title_01`）。材质分类：平面 quad 走 `pbr_decal_add`；竖向发光面 `bus.dif_lum.add.fx` 在原版是 `depth{write:false} + blend(src_alpha, one)`（`x_xxxxx_add.rs`），2026-10-22 起改走新增的 `pbr_emissive_add`——此前落到不透明 `pbr_emissive`，会把贴图 α=0 的黑底画成不透明黑面，导致激活停车区域整块发黑（见 `docs/material-p1-status.md` §3.10）。
- **2026-11-29 修复（用户反馈：任务线上的站点在非下一站也显示橙色停车区）**：根因是 `ResolvePlatePmdPath(active:false)` 在 def 没有 inactive 站牌时回退到 active 路径。`NOPLATE-*`（model 10/13/16/19/27）与 `A_invisible-route-*`（22/26）只定义 active 站牌，区块生成时 `AttachTo` 即把它们挂成 `ground_sign_road_active.pmd`（橙色停车区），离站/任务完成后 `SetPlateActive(false)` 又因回退挂回。修复：inactive 缺失返回空；`SetPlateActive` 对没有对应变体的状态移除实例并清 `plate_active`/`plate_pmd` meta；`RouteDriveTest` 自检改为断言实际站牌 PMD（不再只看 meta），并检查所有已加载的非目标站不挂 active 站牌；`--mission-tests` 新增 `bus stop plate variants (real data)` 6 项（226→232）。验证：schoolbus2 PASS（2140，终点 model26 完成后 plate 为空）、long1（`BUSDRIVER_TRAFFIC=0`）PASS（终点 NOPLATE-hotel 完成后 plate 为空）。
- 未做：错站/冲站时的站牌状态、`sun_idx/sky_idx` 到站切换时的站牌联动（日照切换本身已于 2026-11-27 实现，站牌材质未联动）、原版 `bus_stop_item` transform 消费点（`FUN_0052eee0` 只解析字段）仍未定位；本轮不改地图站点视觉朝向。

### 5.4 站点站亭外观变体（绿色 / 灰色表情，2026-10-24 实现）

原版每个站点模型带两套材质 look，名字分别为 `active` / `inactive`（PMD look 名，`--stop-variant-probe` 临时探针实测后已删除）：

- `active` = 绿色表情站牌：`signs_01a.dds`（绿色笑脸方块 + 绿色 `-- STOP --` 灯条），用于**当前激活线路使用到的站点**。
- `inactive` = 灰色表情站牌：`signs_01b.dds`（灰色方块、X 眼灰脸 + 灰色灯条），用于其余所有站点。

关键数据事实：look 顺序因模型而异（`bus_stop_01a/03a/04a` 的 look0 是 active，`bus_stop_02a/school` 的 look0 是 inactive），不能固定使用 lookIndex 0；必须按 look 名解析。exe 中 `active` / `inactive` 字符串位于 `bus_stop_item` RTTI 附近（VA 0x699c98 / 0x699ca0），但未找到直接立即数引用（推测经表/间接传递），实现以数据 look 名 + 用户描述为准。

实现：
- `PmdFile.GetLookIndex(string name)`：按 look token 名（忽略大小写）返回索引，找不到返回 -1。
- `BusStopSpawner` 新增 `ResolveLookIndex(pmdPath, active)`（缓存每个 PMD 的 active/inactive 索引；请求缺失时回退另一 look，都没有则回退 0），`SetStopActive(Node3D stopRoot, bool active)` / `IsStopActive(Node3D stopRoot)`；`AttachTo` 建站亭时默认使用 `inactive` look（地图无线路上下文，默认灰色），并把状态写入 `model_anchor` 的 `stop_look_active` meta。
- 线路站点外观在**世界加载阶段一次性应用**（2026-10-24 按用户反馈从场景逐帧扫描改为加载期设置，因为“某站是否属于当前线路”在整条线路中是稳定的）：`RouteDriveTestScene` 在创建 `WorldChunkManager` 后、首次 `UpdateStreaming` 前设置 `RouteBusStopIds`（线路站点 stopID 集合）；`OriginSpawnContext.RouteBusStopIds` 随每个 origin 传给 handler，`BusStopOriginHandler.Spawn` 在 `BusStopSpawner.AttachTo` 之后若 `stop.stopID` 属于该集合就调用 `SetStopActive(root, true)`。因此区块首次加载和卸载重载都会在生成时得到正确颜色，无需逐帧扫描或按实例 id 重新追踪；非线路站点保持地图默认 `inactive`（灰色）。`RouteBusStopIds` 必须在首次流加载前赋值（`WorldChunkManager` 注释已注明）。
- 自检新增断言：目标站/所有已加载线路站点为 active、已服务站保持 active、随机的非线路 `bus_stop_*` 节点保持 inactive；`invisible-route-start/end` 等无站亭模型的路线标记跳过（无 look 可切换）。实测输出 `self-test look: bus_stop_5432_199 active=True [initial target look]`、`bus_stop_4305_88 active=False [non-route stop stays gray]`。

截图复核 `recon/stops-look-roadside.png`（及裁剪 `recon/stops-look-roadside-crop.png`）：线路站点为绿色笑脸 + 绿色 `-- STOP --` 灯条，附近非线路站点为灰色站牌。

### 5.5 停站乘客与停站视角（2026-10-24 实现）

原版在站点显示任务定义的乘客模型，并在停站时切到 `bus_stop_cameras[order]`（`mission` 的每站相机 placement）。本批实现：

- 数据：`RouteStopDefinition.PassengerModelPath` 来自 `mission.passengers[order]`（空串 = 该站没有人物模型；`airport1` 仅站 1–3 为 `/model/misc/people/crowd.pmd`）；`CameraPlacement` / `HasCameraPlacement` 来自 `bus_stop_cameras[order]`，位置为 SII placement 的世界坐标，旋转为 `(w; x, y, z)` 四元数。
- 加载期生成人物（与站点视觉同属区块流）：`WorldChunkManager.RouteBusStopPassengerModels`（stopID → PMD）与 `ServedBusStopIds` 随 `OriginSpawnContext` 传给 `BusStopOriginHandler`；handler 在 `BusStopSpawner.AttachTo` 后调用 `BusStopSpawner.AttachPassengers(root, pmdPath)`。人物作为 stop root 的 `passengers` 子节点放在站亭顶棚下：站位取 shelter PMD 顶点包围盒的 XZ 中心（模型原点并不居中，如 `bus_stop_03a` 的 x 范围 −8.6…1.6，固定偏移会让人物站在顶棚一端），再沿 road-side 方向加 `min(0.35, 0.06*offset)` 的小偏置靠近开口；2026-10-24 按用户反馈先后把旧的 `0.62*offset`（落到车道）与 `0.25*offset`（顶棚边缘）改成包围盒中心（“再往站亭中间去一些”）。入树后延迟做地面射线对齐；`invisible-route-start/end` 等无站亭模型的线路标记站跳过。
- 停站视角：`RouteDriveTestScene` 在 `RouteSession.Phase == AtStop` 时按 `bus_stop_cameras[order]` 创建 `Camera3D`（位置 = placement 位置，Fov 60），朝向取 **placement 四元数前向的相反方向**（airport1 四个相机 placement 的 +Z 前向与“相机 → 站点”方向点积为 −0.98 / −0.986 / −0.784 / −0.952，说明原版相机朝自身 −Z 看；用 `Basis.LookingAt` 构建，避免节点未入树时 `LookAt` 报错）。停站计时结束、`CompleteStop` 推进后销毁停站相机并恢复车载 `VehicleMultiViewCamera`；调试相机模式不切换停站相机；无 camera placement 的线路保持驾驶视角。
- 移除与服务：停站倒计时由 `RouteDriveController` 管理（`PlannedDwellSeconds`，无时刻表用 `FallbackDwellSeconds`）。停站服务期间**保持弹簧驻车制动**：`VehicleDrivingSystems.SetParkingBrakeRequested(true)`（状态式、非按键边沿；只有控制器在本次服务中主动拉起时才在离站时释放，终点站保留），因此停站相机/上下客过程中车辆不会溜车。停站计时结束调用 `Vehicle.Doors.TryClose()` **播放真实关门动画**（不再 `Snap(false)`），在 `Doors.IsOpenOrMoving` 期间保持停站相机与制动，门完全关闭后才 `Session.CompleteStop()` 推进；终点站保留制动。场景在离开 `AtStop` 时把该站 stopID 加入 `ServedBusStopIds` 并 `BusStopSpawner.RemovePassengers`——区块重载时 handler 看到已服务标记就不再生成人物。上下车人数仍由 `RouteSession` 计算（`entering_passengers` / `max_leaving_passengers` / 容量），人物只是表现，不改变计数。
- 调试变量：`BUSDRIVER_ROUTE_DEBUG_AUTOSERVE=1`（配合 `BUSDRIVER_ROUTE_DEBUG_DOCK`，停车判定 READY 后自动 `Doors.Snap(true)`）、`BUSDRIVER_ROUTE_DEBUG_HOLD_DWELL=1`（进入 `AtStop` 后把 `DebugTimeScale` 置 0 冻结停站计时，便于截图）。
- HUD：进站前显示停车判断值；停站期间第一行显示 `Parking: serving stop   dwell X s   handbrake held/--`，第二行显示 `serving stop   doors Open   brake held   open to board / close to depart`（关门阶段 `closing doors`；仪表盘 `PARK` 指示灯同时亮起）。
- 自检断言（headless）：初始目标站（站 1）有乘客模型、站 0 与随机非线路站无人物；开门进入 `AtStop` 后停站相机为 `Current` 且人物仍在，**驻车制动为 engaged**；离站后停站相机销毁、驾驶相机恢复、人物已移除、**驻车制动已释放（终点站保留）**、**曾观察到 `DoorState.Closing` 帧且离站时车门为 `Closed`**。
- 截图 `recon/route-stop-camera4.png`：停站相机视角可见公交停靠、约 4 名乘客站在绿色站亭入口/站台内侧、橙色 active plate 发光、HUD `AtStop` / `Doors: Open` / `9/36 on board`；`recon/route-stop-handbrake.png`（2026-10-24 驻车制动/关门修复后）：HUD 显示 `Parking: serving stop   dwell 6.9 s   handbrake held`、`serving stop   doors Open   brake held`，仪表盘 `PARK` 指示灯亮，停站视角/乘客/橙色区域不变；`recon/route-crowd-shelter.png` / `recon/route-crowd-shelter2.png`（2026-10-24 站位修正后）：乘客站在绿色站亭顶棚下、位于公交与站亭之间，不再站到车道上；第二张为按 PMD 包围盒中心定位后（用户要求“再往站亭中间去一些”）；`recon/route-crowd-ortho.png` / `recon/route-crowd-ortho2.png` 正交俯视可见人物被顶棚遮住（未出现在车道）。

## 6. 车辆运营功能

### 6.1 输入抽象（已实现，复用）

车辆输入已经拆分为：

- `VehicleInputState`：油门、制动、离合、转向和挡位。
- `VehicleCommandState`：车门、灯光、转向灯、雨刷等离散命令。

`src/vehicle/input/` 已提供 `IVehicleInputSource`、`GodotVehicleInputSource`、`ScriptedInputSource` 与 `WheelInputSource` 预留。线路测试复用脚本输入源和离散命令；设备后端与实物手柄验证单独排期。

独立的 `door_toggle` 已存在，不复用挂车使用的 `rapid_action`。

### 6.2 车门和联锁（已实现，待接站点服务）

`VehicleDoorSystem` 已实现：

- 车辆运动时拒绝开门，并可选生成违规事件。
- 拉起驻车制动后允许开门。
- 车门未关时禁止完成发车。
- 车门状态分为 `Closed`、`Opening`、`Open`、`Closing`。

原始 `.pma` 播放器与车辆 `door_open/door_close` 动画绑定已实现，有动画时使用 PMA 时长，无动画时按 1 s 回退计时。线路逻辑复用权威车门状态，不得依赖视觉动画；需要新增的是 `DoorServicePoint`、站点识别与上下客服务适配。驾驶系统细节见 [driving-simulation.md](driving-simulation.md)。

## 7. 时刻表与乘客

### 7.1 时刻表

将任务数组转换为累计时刻：

```text
计划到站[0] = 0
计划发车[i] = 计划到站[i] + bus_stop_times[i]
计划到站[i] = 计划发车[i-1] + driving_times[i-1]      (i > 0)
```

即 `driving_times[i]` 是**从站 i 到站 i+1 的行驶秒数**，`bus_stop_times[i]` 是**在站 i 的停站秒数**；这与原版 exe 的“在站 i 每帧扣 `driving_times[i] + bus_stop_times[i+1]`”取证一致（`busdriver-exe-recon.md` §3.6）。`airport1` 实测：到站 `[0, 6, 78, 150, 236]`、发车 `[0, 13, 84, 159, 248]`，总计划 248 s ≤ `time_limit` 250 s；若按旧的错位公式（`driving_times[i]` 前移一位）累计为 242 s，与限时不符。

数组长度必须与线路站点数显式校验：存在时输出任务名、字段名、期望长度和实际长度，禁止静默补齐。**缺时间线路**（`driving_times` 与 `bus_stop_times` 同时声明为 0 且无条目）按原版行为处理：`RouteDefinition.TimetableAvailable=false`，`RouteSession` 不进行分段倒计时、不产生晚点罚分；但 `time_limit/bonus_time_limit` 仍参与准点分（recon Q5 确认原版只在 `time_table` 指针为空时抛错，数组为空时倒计时项恒 0）。两个数组只缺一个、声明计数与条目数不符时仍按 `MissionDataException` 失败。缺失/不一致时，输出任务名、字段名、期望长度和实际长度，禁止静默补齐。

早晚点计算使用 `RouteSession` 自身的单调计时，不使用场景帧数或系统时钟。

### 7.2 乘客

首版只模拟数量，不生成角色：

1. 到站时先下车，再上车。
2. `entering_passengers` 作为计划上车量。
3. 首版把 `max_leaving_passengers[i]` 作为该站下车上限（受车上人数限制）；原版运行时消费方式未取证（recon Q8 unknown）。
4. 总人数受 `capacity_sitting + capacity_standing` 限制。
5. 上下客进度在计划停站时间内均匀推进。

6. 站点人物模型（`passengers[order]`）只是表现层：按 §5.5 在加载期生成、停站服务结束后移除，不改变上下车计数。

如需随机化下车人数，必须使用任务种子，保证测试可复现。

### 7.3 评分（首版，按原版取证实现子集）

`ScoreLedger`（引擎无关）实现原版 `add_score` 的分值表子集与两个 0..1 质量分量：

- 质量分量 `A/B` 每秒各 `+0.002`，夹在 `[0,1]`；显示分 `DisplayedScore=(A+B)/2`，百分比四舍五入。原版 `mission_data+0x68` 的最终总分聚合字段未取证，不以显示分冒充。
- 奖励/罚分累计：到站 `0x05/0x06` `+100`；晚点段 `0x02` `−80`；碰撞 `0x0C` `−100`（质量 `A−0.2/B−0.4`）；交通违规 `0x0E` `−200`（`A−0.1/B−0.05`）；遵守规则 `0x0F` `+30`；里程 `0x14` `+170`。其余事件（`0x00–0x04`、`0x07–0x0D`、`0x15/0x16` 等）当前无运行时触发源，未接入。
- 里程奖励：按车辆速度积分累计里程，累计超过 `1609.344 m` 后**每任务只授予一次**（取文档记录的维度优先级首项 `0x14`，`+170`）；原版维度标志复位点未取证（recon Q4 unknown）。
- 准点分（`time_limit` 250 / `bonus_time_limit` 100 的 airport1 实测）：`L=time_limit`、`B=bonus_time_limit`，缺任一或 `elapsed >= L+B` 为 `0`；否则 `q=clamp((elapsed−L)/B, 0, 1)`，奖励 `= trunc(floor(100·pow(1−q, 1.5) + 0.5))`（recon Q1 实测公式）。
- 结算 `RouteDebriefing` 生成 5 行（2026-11-13 按原版实机截图重排）：运送乘客（人数 | 积分）、准点率（% | 积分）、驾驶加分（次数 | 分值）、驾驶处罚（次数 | 分值）、总分；电动任务追加 2 行能量。运行中 HUD 分数仍为驾驶分 `FinalScore`（对应原版顶栏「总分」），结算总分为 `TotalScore = 乘客×50 + 准点×10 + FinalScore`。
- 尚未取证、不冒充原版：评级阈值映射（原版常量 `2/20/200/2000`，但入参在函数内未比较）、最终总分聚合字段、里程标志复位点、`entering/max_leaving` 的运行时消费规则。首版不据此宣称评分与原版完全对等。

**S4 更新（2026-11-12，监狱线装配·部分）**：

- `RouteAssembler` 不再拒绝 `prison_mission_ctrl`：公交线与监狱线共用同一装配链（`time_table_name` → `data_table` → `BusStop.stopID` → MBD node），未知控制器类型仍报 `controller_type` 错误；`MissionCatalogEntry.IsSupported` 两款控制器都为真，监狱线任务可在选关/启动链路中选择。
- 全图 3 条监狱线路真实数据装配通过：`prison1` 13 站 / `prison3` 11 站 / `prison4` 8 站，车辆 `vehicle.jail1`，`driving_times`/`bus_stop_times` 均为 0 → `TimetableAvailable=false`（无分段倒计时）。
- 数据异常（inference，来自 shipped 数据）：三条监狱线的 `entering_passengers` 只有 1 项、`max_leaving_passengers` 0 项，而时刻表声明 13/11/8 站；`ResolveStopIntArray(..., allowShort: prison)` 把缺失逐站项补 0（不复制、不猜总量），公交线保持严格逐站校验。原版监狱控制器（`0x4E27F0`）的乘客/停站语义未取证，待对等验收核对。
- 策略端到端：真实线路 `RouteSession` 以 `Prison` 策略运行——错误站被拒且不扣分、到站以 `0x06` `+100`、`0x0C` 碰撞不扣分；`ScoringTests` 全事件扫描锁定接受集合 `{0x06, 0x0A, 0x0D, 0x10, 0x16}`。
- 已实现（2026-11-13，按 `0x4E2EB0` 反编译证据）：Prison 结算面板省略乘客行（柴油 4 行 / 电动 6 行）。仍未完成：直升机 quest item 拾取玩法与 checkpoint 专属计分触发源（证据不足，不臆造）。
- 端到端：`BUSDRIVER_ROUTE_MISSION=prison1` 跑 `RouteDriveTest` 自检 PASS（13 站服务、最终分 1200、`traffic rules approaches=379 crossings=4`，信号事件触发但被监狱白名单拒绝为 `accepted=False`）；监狱线能量/depot 断言按控制器跳过（原版监狱控制器无充电循环），`jail1` 出生位姿在地图网格前约 0.27 m 的已知问题记录于计划文档 §6.5。
- 验证：`--mission-tests` 201 checks（新增真实监狱线路 66 项）、`--scoring-tests` 303 checks。

**S4 监狱 checkpoint 更新（2026-11-13，observed）**：

- 原版监狱控制器把任务数据当 “checkpoints to drive through” 的列表（`FUN_004e27f0`，`ctrl+0x4C` = checkpoint 数、`ctrl+0x50` = 当前序号），另有直升机 quest item（`mission_data+0xA8`）。
- `RouteDriveController.UpdatePrisonCheckpoint` 对 Prison 线路在车辆进入 `ArrivalRadius` 时立即 `ArriveAtStop` + `CompleteStop`（记 `0x06` `+100`），不要求停稳/对准/开门/等待；公交线停靠流程不变。
- `RouteDriveTest` 自检对 Prison 走独立 checkpoint 断言：12 个 checkpoint 依次清点（每个 `+100`）、`AtStop` 不出现、车门不打开、停站标牌/crowd 检查跳过（由 schoolbus2 覆盖）；`prison1` PASS，总分 `2200`（准点 1000 + 驾驶 1200、乘客 0；2026-11-14 起 `0x0A` 的 waypoint 改为 chase 标记位置，自检传送场景下标记速度衰减、不触发罚分）；同日为 Prison 线路新增项目定义的可视化信标 `PrisonQuestMarker`（球体、跟随 chase 标记位置，替代原版 `0x56F980` HUD 指向，不参与计分），`RouteDriveTest` 断言 beacon 可见且位置与标记一致。
- 未实现：直升机 quest item 的拾取玩法（数据已装配，见下）、checkpoint 专属计分（`0x0A/0x0D/0x10` 的真实触发源）、checkpoint 视觉高亮语义。
- 验证：build 0 errors/481 warnings；`--mission-tests` 216、`--scoring-tests` 354；`RouteDriveTest` prison1 与 schoolbus2（1960）均 PASS。
- **quest point 数据装配（2026-11-14，observed）**：`RouteAssembler.ResolveQuestPoints` 按 mission name 匹配 MBD `quest_point_item`（origin 0x0D），把 node 索引与坐标写入 `RouteDefinition.QuestNodeIndexes`/`QuestPointPositions`；shipped bus1 为 prison1=63、prison3=40、prison4=133 个节点，`--mission-tests` 与 `--dump-route` 可核对；拾取/直升机玩法未实现。

**S2 更新（2026-11-12，结算分类明细·部分）**：

- `RouteDebriefing` 增加分类字段（`WrongStopCount/Points`、`CollisionCount/Points`、`ViolationCount/Points`、`LateSegmentPoints`、`MileageBonusPoints`），结算时从账本事件累计读回。
- `DebriefingText.BuildBreakdownLines` 生成 7 行本地化明细（碰撞/违规/晚点/误停/里程/时限/冲站与容量遗留），`ResultView` 在正文下方展示；12 语言键 `ui_debrief_breakdown_*` 经 `i18n/_extra` 与 `--ui-i18n-extract` 合并。
- 评级未实现：原版 `{2, 20, 200, 2000}` 阈值语义未取证，不伪造映射。
- 验证：`--scoring-tests` 301 checks、`--route-session-tests` 89、`--i18n-tests` PASS (214)、`UiResultPreview` PASS (81)、`UiGameHudTest` PASS (41)。

**S2 结算面板/总分更新（2026-11-13，observed）**：

- 依据用户提供的原版实机结算截图（m02237/m02238）：面板为四行双列（运送乘客 20\|1000、准点率 97%\|970、驾驶加分 7\|409、驾驶处罚 0\|0）+ 独立总分框 2379；顶栏「总分 409」= 运行中奖励−罚分。
- 实现：`RouteDebriefing` 新增 `PassengersPoints` / `PunctualityScore` / `PunctualityPoints` / `TotalScore` / `DrivingBonusCount` / `DrivingPenaltyCount`；`RouteSession.PassengerPointsEach = 50`、`PunctualityPointsPerPercent = 10`，`TotalScore = 乘客数×50 + 准点百分比×10 + FinalScore`；`RouteDriveController.TotalScore`、`ResultView`、`GameHudView` 结算快照与 `CompleteMission` 存档分改用总分。
- `DebriefingText` 改为 5 行柴油 / 7 行电动，i18n 新增 `ui_debrief_punctuality` / `ui_debrief_total`、乘客/奖励/罚分改双占位，旧键删除；`--ui-i18n-extract` 重新生成 12 语言。
- 验证：`--scoring-tests` 350、`--route-session-tests` 91、`--i18n-tests` 215、`UiResultPreview` 84、`UiGameHudTest` 41、`RouteDriveTest` 自检总分 1960（乘客 1000 + 准点 740 + 驾驶 220）。评级仍 unknown（截图无评级 UI）。

**S1 更新（2026-11-12，事件源接入·基本完成）**：

- 错误停站 `0x00`：`RouteSession.ArriveAtStop` 的非目标站分支按「每站计数」下发变量分（同一站第 1/2/3 次 `−100/−200/−300`，不同站独立）；事件 `WrongStop` 照常抛出、进度不变，拒绝原因追加「误停罚分 N」。监狱线策略过滤该事件（只报不扣）。
- 碰撞 `0x0C`：`VehicleController` 打开 `ContactMonitor`；`RouteDriveController` 订阅 `BodyEntered`，仅统计 AI 交通层刚体，以两体相对速度调用 `RouteSession.ReportCollision`（`Finished` 拒绝、`0.1 m/s` 门槛、5 s 锁定后再次可计分；账本 `−100` + 质量 `0.2/0.4`）。HUD 以 `LastMessage` 提示。
- 信号违规 `0x0E` / 遵守规则 `0x0F`：核心层新增 `TrafficRuleTracker`（从 `TrafficLaneGraph` 预计算「路口 approach 表」：普通车道最后一个采样为停止线，按 `TrafficSignalPlan` 的 `JunctionIds/JunctionGroups` 展开；`Observe` 以 `along`/横向/朝向门限判定越线，绿灯 `Obeyed`、红灯 `Violated`、黄灯不计）；`TrafficSignalController.GetGroupState` 给出与 AI 信号灯同一相位源的组状态；`RouteSession.ReportTrafficRule` 把结果记为 `0x0F +30` / `0x0E −200` 并抛 `TrafficRuleObeyed/Violated`。`RouteDriveTestScene` 等交通导演就绪后用车道图建表（bus1 实测 `approaches=379 plans=70 lanes=5779`），每帧把玩家车位置/车头朝向/`SimTime` 喂给 tracker，自检断言 tracker 已武装。判定条件来自 `FUN_004df050` 反编译（`state != 期望*2+1` → `0x0E`，`state == 期望*2` 且 `+0x148 != −1` → `0x0F`），实现沿用「期望槽」几何近似，属 inference。
- 仍未接入：`0x01/0x03/0x07/0x09/0x0B` 触发条件仍为 inference/unknown（保持中立）。
- 验证：`--scoring-tests` 344 checks、`--route-session-tests` 89 checks、默认 Smoke（Scoring 344）与 `RouteDriveTest` 自检（`score display: final score 220`、`traffic rules: approaches=379 crossings=0`）全部 PASS。

**S0 更新（2026-11-12，规则目录与账本重构）**：

- `ScoreEvent` 扩展为原版完整 `0x00`–`0x16` 共 23 个事件；`ScoreEventCatalog`（`src/core/game/ScoreEvent.cs`）给每条规则标注分值、变量分缩放、质量比例、冷却、一次性、条件与证据等级（`observed` / `inference` / `unknown`）。`0x04` / `0x0D` / `0x10` / `0x15` 仍为 `unknown`（发出点未取证），只提供变量分入口，不伪造触发条件。
- `MissionScoringPolicy`（`src/core/game/MissionScoringPolicy.cs`）实现线路过滤：公交线全放行；监狱线按原版 `0x4E2FC0` 的 22 字节索引表只放行 `0x06 / 0x0A / 0x0D / 0x10` 与 `>0x15`，其余事件记入日志 `Accepted=false, Reason="policy"`。`RouteSession` 按 `Route.ControllerKind` 选策略（未知按公交线）。
- `ScoreLedger` 主入口改为 `AddEvent(ScoreEvent, float value, bool conditionMet = true)`，按目录结算并写 `ScoreLogEntry`（事件、带符号分值、时刻、是否接受、拒绝原因），同时维护每事件次数/累计分；`0x07` 的 5 s 冷却实现在账本内（`0x0C` 的 5 s actor 锁定属事件源层，S1 接入，账本规则未加冷却）。保留 `AddEvent(ScoreEvent, int repeat = 1)` 兼容旧调用点。
- 最终分贯通：`RouteDebriefing.FinalScore`、`RouteDriveController.FinalScore`、结算覆盖层与 HUD 分数行统一使用 `FinalScore`（修复此前用 `0..1` 质量分显示成 `0/1` 的 bug）；`RouteDriveTest` 自检新增端到端断言（结算文本、`ResultView.FinalScore`、HUD 快照一致）。
- 事件源仍未接入（S1）：`0x00/0x01/0x07/0x09/0x0B/0x0C/0x0E/0x0F` 等仍无运行时触发点；评级与分类明细留 S2。
- 验证：`--scoring-tests` 255 checks、`--route-session-tests` 89 checks、默认 Smoke（含 Scoring 255）与 `RouteDriveTest` 自检全部 PASS；完整目标/里程碑见 [`docs/scoring-development-plan.md`](./scoring-development-plan.md)。

### 7.4 任务结果持久化（2026-10-24 首版，按原版 high-score 取证实现）

原版每个任务一个存档文件：`/home/save/<mission>.sii`（样本 `Documents/Bus Driver/save/schoolbus2.sii`，830 B）。文档为 `SiiNunit`，内含一个 `high_score_data_table`（`data_table: 6` + 6 个 `data_table[i]` 指针）与 6 个 `high_score_data` unit（`player_name` / `time` / `score`）；unit 头 `class : _nameless.XXXXXXXX.XXXXXXXX`，属性行前 1 空格，空串写 `""`，CRLF 行尾。

插入语义按原版 `FUN_0049c110`（recon）：

- 容量固定 6，按 `score` 降序；
- 查找第一个 `newScore >= entry.score` 的位置插入（同分新记录排在旧记录之前），其后各行下移，丢弃原最后一行；
- `newScore <= 0` 不插入；低于表中全部 6 行也不插入（此时原版直接跳过，不写文件）；
- 三个字段来自原版 entry 结构：`player_name`(+0x8)、`time`(+0x14)、`score`(+0x20)；`score` 即 `mission_data+0x68` 最终分。

本实现（引擎无关，`src/core/game/`）：

- `SaveDataException`（Path/Detail 与明确消息）、`HighScoreEntry`、`HighScoreTable`（`CreateEmpty` / `Parse` / `Insert` / `ToSiiText`，容量 6、降序、同分在前、非正分/低于全部不插入）、`MissionSaveStore`（`GetSavePath` / `Load` / `RecordScore`，文件缺失视为空表，损坏/缺表/指针未解析抛错，任务 ID 校验，写临时文件后原子替换）。
- SII 复用：`SiiNunit.ParseText(text, IUnitFactory)` 用同一 SII 语法解析存档文本（存档是用户数据、不在游戏 VFS 中）；`HighScoreData` / `HighScoreDataTable` 实现字段解析并注册进 `CoreUnitFactory`。
- 分数：`ScoreLedger.FinalScore = clamp(Σ奖励 − Σ罚分, −9999, 100000)`（原版 `mission_data+0x68`；运行中驾驶分）。2026-11-13 起写盘/榜单使用 `RouteDebriefing.TotalScore = 乘客×50 + 准点百分比×10 + FinalScore`（原版实机截图 observed），仅 `> 0` 才可能写入。
- 保存时机与玩家名：任务结束后 `RouteDriveController.CompleteMission()` 生成结算但**不立即写盘**；若最终分为正，置 `AwaitingPlayerName=true` 并等待结果界面的名字输入（原版由玩家在结算界面手动输入，2026-10-24 用户确认），`SubmitPlayerName(name)` 确认后才写一次；HUD 在结算面板下显示输入框与 `Save score` 按钮（回车/按钮提交）。空输入写 `NoName`（原版插入函数缺省串）；`MissionSaveStore.NormalizePlayerName` 负责 trim 与空值回退，不使用 Windows 账户名。`time` 仍写 `""`（样本与全局空串一致；字段语义未取证）。
- 存档目录：**验证完成前不使用原版 `Documents/Bus Driver/save`**；首版写工程/程序目录下 `save/`（根 `.gitignore` 已排除 `/save/`），`BUSDRIVER_SAVE_DIR` 可覆盖；自检使用 `save/selftest/` 隔离。
- 读榜单（2026-10-24 第二批，写结果的读侧）：`MissionSaveStore.ListMissionIds()` 枚举已保存任务；`HighScoreBoard`（`SavedMissionIds` / `Load` / `Summaries` / `FormatRows` / `FormatSummary`）提供菜单与结算所需的只读视图（空槽显示 `(empty)`，新保存行以 `>` 标记）。结算面板在保存成功后直接列出本任务 6 行；开发场景 `scenes/dev/HighScoreBoardTest.tscn`（`HighScoreBoardScene`）列出全部已保存任务及选中任务榜单（`BUSDRIVER_SAVE_DIR`、`BUSDRIVER_HIGHSCORE_MISSION`、`BUSDRIVER_HIGHSCORE_SELFTEST=1`、`BUSDRIVER_HIGHSCORE_CAPTURE`）；无头命令行 `--dump-highscores [mission]`（`BUSDRIVER_SAVE_DIR`，默认 `<cwd>/save`）。

验证：`SaveDataTests` 82 项（样本结构解析、插入规则、文本往返、临时目录写读、缺失/损坏/非法 ID、玩家名 trim/空值 `NoName`、airport1 到达分 400 落盘、已保存任务列表/榜单摘要/行格式高亮）PASS；`RouteDriveTest` 自检断言“结算后出现名字输入提示、提交前存档不存在、提交 `selftest driver` 后文件存在且名字/分数/名次正确”，实测 `airport1.sii` 839 B 结构与样本一致，score 400、rank #1、player `selftest driver`。未实现/未取证：`~index~`、`save_meta_data`、`finished_missions`、评级/时间/乘客/违规的完整落盘、原版写盘触发点与 `time` 字段语义（玩家名为手动输入，已由用户确认）。

**S3 更新（2026-11-12，存档/榜单完善·已完成）**：

- `time` 字段定案：原版实机存档 `Documents/Bus Driver/save/schoolbus2.sii`（830 B、玩家 `anodern`、最终分 2420）写出的 `time` 是空串 `""`，故写入路径继续保持空 `time`，不自行编造时间编码；读取侧非空 `time` 原样保留并显示在榜单行末。
- 存档格式**不扩展**：原版固定 `player_name`/`time`/`score` 三字段与六槽表；S2 结算明细与评级只存在于运行时/UI，不落盘，避免写出原版读不懂的字段。
- 旧档兼容新增 12 项断言：CRLF 与 LF 行尾、UTF-8 BOM、表旁未知附加 unit 均可解析出六行；在真实原版形状文件上 `RecordScore` 后原 `anodern / 2420` 行保持不变、`time` 仍为空、新行同样写空 `time`、容量仍为 6；榜单行能显示非空 `time`。
- 验证：`--save-tests` 94 checks PASS（原 82）；`BUSDRIVER_HIGHSCORE_SELFTEST=1` / `BUSDRIVER_UI_HIGHSCORE_SELFTEST=1` 读侧断言不变。

## 8. 世界加载与车辆生成

线路元数据应在加载 MBD 时一次性提取，不依赖区块内的站点节点是否已生成。

`RouteDriveController` 的加载顺序：

1. 解析任务和线路。
2. 加载 MBD 元数据。
3. 确定任务起点和朝向。
4. 请求起点附近区块及道路碰撞加载完成。
5. 从任务的 `vehicle_data` 生成车辆。
6. 通过射线修正车辆落地点。
7. 将区块流加载跟随目标切换到车辆或车辆相机。
8. 启动线路状态机。

正式模式中，任务车辆、起点或线路无法解析时应中止加载并给出明确诊断，不得静默回退到 `remark1.sii` 或世界原点。开发场景可保留显式的调试覆盖字段。

首版状态（2026-10-21）：`RouteDriveTestScene` 已按 1–8 顺序实现，并通过 `BUSDRIVER_ROUTE_SELFTEST=1` 无头跑通（输出 `RouteDriveTest PASS`，exit 0）。起点区块完成判定复用 `WorldChunkManager.IsPositionLoaded`；任务车辆使用 `vehicle_data` 解析结果，没有 `remark1.sii` 回退路径。交互式（不使用传送式自检）的完整驾驶验收尚未进行。

## 9. HUD 与线路引导

首版 HUD 显示：

- 线路号和当前阶段。
- 下一站名称或 StopId。
- 下一站直线距离。
- 计划到站时间、实际时间和早晚点。
- 车上乘客数和总容量。
- 车门、驻车制动和停靠判定状态。
- 停车准确性判断值（2026-10-22 新增）：距离 / 12 m、车身与进站段方向夹角 / 20°（带 left/right 符号）、速度 / 0.5 m/s、保持时间 / 0.5 s，均带 `[ok]`/`[--]`；满足后显示 `READY - open doors (door key)`（绿色），进入停车区但未满足时为黄色。

当前目标站使用激活站牌和世界标记高亮。在道路连通图尚未完成前，只提供目标方向与距离，不实现可能误导玩家的自动路径折线。

## 10. 实施批次

| 批次 | 内容 | 2026-10-21 状态 / 验收门槛 |
|---|---|---|
| P0 数据调查 | 增加任务和线路转储，确认 Mission、BusLine、BusStop 的关联规则（QuestPoint 经数据验证不参与线路组装） | **已完成（2026-10-21）**：`--dump-missions` 42 条路线 0 错误；`airport1` 5 站关联链 5/5 验证（`node_index` = `BusStop.stopID`）；起点与朝向、数组/资源校验规则已固化，见 §4.2 |
| P1 核心数据 | 引擎无关 SII 文档、Mission loader、RouteAssembler、数组校验和无头测试 | **已完成（2026-10-21）**：`src/core/game/` 无 Godot 引用；`MissionDataTests` 135 项 PASS（真实 airport1 + 合成路线 + 12 类负例 + 缺时间/缺图标规则 + 进站段方向）；`--dump-missions` / `--dump-route` exit 0，错误路径 exit 1 |
| P2 任务启动 | `RouteDriveController`、起点区块加载、任务车辆生成和线路状态机 | **首版已完成（2026-10-21）**：`RouteDriveTestScene` 按 `RouteDefinition` 预加载起点区块、任务环境/车辆、spawn 位姿与流加载；无头自检 `RouteDriveTest PASS`；交互式驾驶验收待补 |
| P3 车辆运营 | 输入源抽象、车门状态、服务点和驻车制动联锁 | 输入/车门/PMA/联锁已完成；首版停靠用车辆原点 + 进站段方向 + `DockingReady` + 玩家开门确认（停站计时结束自动关门），`DoorServicePoint` 仍待实现 |
| P4 站点闭环 | 目标站检测、停靠、上下客、时刻表和下一站 HUD | **首版已完成（2026-10-21）**：12 m/20°/0.5 m/s/0.5 s 停靠条件、先下后上、容量上限、停站计时、错误站拒绝、HUD/结算；冲站与重复触发专项测试待补 |
| P5 完成与加固 | 冲站、错误站、基础评分、重载和区块卸载测试 | 部分完成：评分子集/准点分/里程一次性奖励/结算已实现；冲站、区块卸载回归、评级对等、交互式完整跑线仍未实现 |

本次不重估工期。P0/P1 已完成；P2/P4 首版已实现并通过无头自检；P3 余服务点、P5 余冲站/重载/评分对等。首条公交线仍是 M3 的内部子目标，完整 M3 仍含监狱线、交通与评分对等验收。

## 11. 测试方案

### 11.1 无头测试

- 任务目录：`--dump-missions` 与 `MissionDataTests` 覆盖全部 42 条路线文件解析（39 bus_lane + 3 prison），解析失败为 0；相关代码不引用 Godot。
- 真实数据装配：`airport1` 的 5 站顺序、`StopId`/`StopNum`/MBD 节点索引、位置/朝向、时刻表累计、乘客数组、车辆与 sun/sky 资源全部断言。
- 资源校验：地图、时刻表、车辆 SII、车辆 model/collision、sun/sky 索引缺失或非法时必须报错。
- 合成与负例：`InMemoryVfs` 构造完整最小路线验证正例；12 类负例（data_table 计数、指针未解析、缺 `node_index`、stopID 不存在、节点越界、`driving_times` 长度、prison 控制器、缺 timetable、缺 vehicle、缺 model、坏 camera placement、非法 `sun_idx`）必须抛 `MissionDataException` 且含任务/字段/原因。
- 兼容规则（2026-12-02 修正）：`MissionCatalog.MenuEntries` 列出**全部**有效路线（42 条），缺少 `icons` 的 `city3r` 也进入菜单、只是不绘制图标（原版行为）；缺 `driving_times/bus_stop_times` 的合成路线 `TimetableAvailable=false`、计划时间为 `-1`、不产生倒计时，`city3r` 装配成功；只缺一个时间数组或声明计数/条目数不一致仍抛错。
- 运行时核心（`RouteSessionTests`，89 项 PASS）：`RouteSession` 分段倒计时、晚点只记一次、到站先下后上/容量截断、错误站拒绝不推进、完成结算；`ScoreLedger` 事件分值、质量分、准点分公式（含 275 s→65、300 s→35 曲线点）、里程一次性 `+170`；`airport1` 全程期望 4 次到站、4 段晚点、27 人、奖励 570、罚分 320。
- 首次无头场景验收：`RouteDriveTest.tscn` 自检 `RouteDriveTest PASS`（exit 0），见 §11.2。
- 任务结果持久化（`SaveDataTests`，82 项 PASS）：原版六槽 `high_score_data_table` 样本结构解析（`player_name`/`time`/`score`）；插入规则（降序、同分在前、满 6 行丢最后、非正分与低于全部不插入）；`ToSiiText` 往返；临时目录写入/重读与原子替换；文件缺失=空表，损坏/缺表/指针未解析抛 `SaveDataException`，非法任务 ID 拒绝；玩家名 trim 与空值回退 `NoName`（`RecordScore` 内部规范化）；已保存任务列表（忽略 `.tmp`/外来文件）、榜单摘要（最佳分/玩家/有效行数）、行格式与 `>` 高亮；`airport1` 仅到站奖励的会话 `FinalScore=400` 且在临时存档中可读。
- 尚未覆盖：交互式实车驾驶、冲站与重复触发专项、区块卸载/重载状态保持、评级阈值与最终总分聚合、其他 41 条路线运行时。

### 11.2 Godot 开发场景

`scenes/dev/RouteDriveTest.tscn` 已实现（`RouteDriveTestScene` / `RouteDriveController` / `RouteHud`），Inspector 可选择 `MissionId`（默认 `schoolbus2`：校车线 4 站、车辆 XMQ61271、地图 `bus1`）。启动其它线路可用 `BUSDRIVER_ROUTE_MISSION=<mission>`；**运行中换线**用调试控制台（反引号）的 `route <mission>` / `route list`。自检命令：

```powershell
$env:BUSDRIVER_ROUTE_SELFTEST=1
& "D:\Application\Godot_v4.8-beta1_mono_win64\Godot_v4.8-beta1_mono_win64_console.exe" --headless --path D:\Code\Godot\bus-driver res://scenes/dev/RouteDriveTest.tscn
```

2026-10-21 实测 exit 0、`RouteDriveTest PASS`：5 站顺序推进、结算 6 行（乘客 27、用时 42 s/计划 248 s、奖励 +400、罚分 −0、准点 +100、显示分 8%）。自检以传送方式逐站触发（无真实驾驶），因此里程奖励未触发。

2026-10-22 修正后复测 exit 0、`RouteDriveTest PASS`，并新增自检断言：出生朝向必须等于 `RouteSpawnPose.HeadingDegrees`（`airport1` 为 167.001°，不再是站点 `node.direction` 的 −102°）；`RouteStops` 下不得出现 `plate_*` / `shelter_*` 网格（地图区块流已通过 `BusStopOriginHandler` 生成站点视觉，场景只加路线 beacon），实测 5 个路线标记节点、5 个 beacon、0 个重复站点网格。

2026-10-22 目标站橙色停车区域（active plate）实现后复测 exit 0、`RouteDriveTest PASS`，自检新增断言：出生后目标站（站 1）为 active、起点站为 inactive；逐站推进时新目标站 active、已服务站 inactive（站点已随区块卸载时跳过并打印）；任务完成清除高亮。实测输出 `self-test plate: stop 1 (bus_stop_5432_199) active=True [initial target]`、`stop 0 ... active=False [start stop]`、`stop 2 ... active=True` 等。截图复核 `recon/route-active-plate-ortho2.png`（正交俯视）与 `recon/route-active-plate-close.png`：目标站出现橙色发光停车区域（`signs_02a`）与两侧箭头面（`signs_01a`），站亭/地面标线正常。

2026-10-22 停车确认修复后复测 exit 0、`RouteDriveTest PASS`：自检改为按 `RouteStopDefinition.ApproachHeadingDegrees` 停车（不再用 `node.direction`），等待 `DockingReady` 后断言“未开门 10 帧内不推进”，再 `Doors.Snap(true)` 模拟玩家开门并等待到达/停站/推进；逐站输出 `Boarding at stop #…` 与 plate 切换断言。实测结算：乘客 27、用时 51 s/计划 248 s、奖励 +400、罚分 −0、准点 +100、显示分 10%。`--dump-route airport1` 的站点表新增 `approach` 列（5 站为 167.001° / 167.001° / 21.118° / 91.413° / 1.958°）。截图 `recon/route-dock-hud.png`（`BUSDRIVER_ROUTE_DEBUG_DOCK=1`）显示左上 `Parking: dist 0.0 / 12.0 m [ok] angle 0.0° / 20° [ok]` 与 `speed 0.0 / 0.5 m/s [ok] hold 4.4 / 0.5 s [ok] READY - open doors (door key)`，底部提示需驻车制动后开门（车辆门联锁既有规则）。

2026-10-24 站点站亭绿色/灰色外观（active/inactive look）实现后复测 exit 0、`RouteDriveTest PASS`（Godot 4.8 beta1 控制台；项目已由并发会话升级到 4.8，4.6.3 可执行文件不再能启动该工程）：线路站点 look 在**世界加载阶段一次性应用**——`RouteDriveTestScene` 在首次 `UpdateStreaming` 前把线路 stopID 集合写入 `WorldChunkManager.RouteBusStopIds`，`OriginSpawnContext` 把它传给 `BusStopOriginHandler`，该 handler 在 `BusStopSpawner.AttachTo` 后按集合调用 `SetStopActive`；区块重载在生成时即得到正确颜色。自检新增断言“目标站与所有已加载线路站点 `active`（绿色）、已服务站保持绿色、随机非线路 `bus_stop_*` 保持 `inactive`（灰色）”，实测输出 `self-test look: bus_stop_5432_199 active=True [initial target look]`、`bus_stop_4305_88 active=False [non-route stop stays gray]`；`invisible-route-start`（站 0，无站亭模型）按预期跳过。截图 `recon/stops-look-roadside.png` 与裁剪 `recon/stops-look-roadside-crop.png`：线路站点为绿色笑脸 + 绿色 `-- STOP --` 灯条，旁边非线路站点为灰色站牌；2026-10-24 改为加载期应用后重新截图 `recon/route-look-loadtime.png`（同位置绿色灯条仍在）。临时探针 `--stop-variant-probe` 与 `StopVariantProbe.cs` 已删除。

2026-10-24 停站驻车制动与关门动画修复后复测 exit 0、`RouteDriveTest PASS`（Godot 4.8 beta1 console；工程已升级 4.8）：用户反馈“停站视角过程中保持拉好手刹；停站结束后车门动画未关闭”。根因：① `Aids.ParkingBrakeEngaged` 每个物理步由 `VehicleDrivingSystems.Update` 按 `_parkingRequested || brakes.ParkingBrakeEngaged` 重算，直接写 `Aids` 会被覆盖，服务期间必须走状态式请求；② 旧实现停站结束用 `Doors.Snap(false)` 瞬切，没有关门动画。修复：`VehicleDrivingSystems.SetParkingBrakeRequested(bool)`（新增状态 hook，非边沿；玩家按键仍可切换）+ `VehicleController.SetParkingBrakeRequested(bool)`；`RouteDriveController` 在 `AtStop` 每帧 `HoldServiceParkingBrake()`（仅当本次服务主动拉起时记录 owned，离站 `ReleaseServiceParkingBrake()`，终点站保留制动）；`UpdateStopDwell` 改成 `Doors.TryClose()` 播放动画并在 `IsOpenOrMoving` 期间保持停站相机/制动，门关闭后才 `CompleteStop`；HUD 停站行追加 `handbrake held/--` 与 `closing doors`。自检新增断言：每站服务中 `parking brake engaged=True`，离站后 `engaged=False`（终点站 `True`），离站时 `doors: closed after service`，且停站等待期间观察到 `DoorState.Closing` 帧；日志 `Closing doors at stop #1..#4 (frame N)`、`Departing stop ...` / `All stops served - mission finished`；exit 0、PASS。截图 `recon/route-stop-handbrake.png`（`BUSDRIVER_ROUTE_DEBUG_DOCK=1 BUSDRIVER_ROUTE_DEBUG_AUTOSERVE=1 BUSDRIVER_ROUTE_DEBUG_HOLD_DWELL=1 BUSDRIVER_ROUTE_CAPTURE_FRAMES=150`，camera=`StopCamera_1`）显示停站视角中 HUD `Parking: serving stop   dwell 6.9 s   handbrake held`、`serving stop   doors Open   brake held`，仪表盘 `PARK` 指示灯亮；乘客与橙色 active plate 均正常。

自检输出（停站乘客/停站相机链路）：`self-test crowd: bus_stop_5432_199 present=True [initial target crowd stop 1]`、`bus_stop_6826_490 present=False`（起点标记站无乘客）、`bus_stop_4305_88 present=False [non-route stop has no route crowd]`；逐站 `serving stop N crowd present=True` → 离站 `departed stop N crowd removed`，停站相机 `stopCamera=True / driving=False` → 离站后恢复。截图 `recon/route-stop-camera4.png`（`BUSDRIVER_ROUTE_DEBUG_DOCK=1 BUSDRIVER_ROUTE_DEBUG_AUTOSERVE=1 BUSDRIVER_ROUTE_DEBUG_HOLD_DWELL=1 BUSDRIVER_ROUTE_CAPTURE_FRAMES=150`，camera=`StopCamera_1`）可见停站视角、乘客模型、橙色 active plate 与 HUD `AtStop/Doors Open/9/36`。

**站点呈现归属**：站牌（plate）、站亭（model）与 `BusStopZone` 由 `WorldChunkManager` → `BusStopOriginHandler` → `BusStopSpawner` 在区块流加载时生成；`RouteDriveTestScene` 只叠加路线级 beacon（悬于车顶以上，避免穿过车辆），不得再次调用 `BusStopSpawner.AttachTo`，否则同一 origin 会出现两套站点网格（2026-10-22 已修复）。

2026-10-24 车站乘客站位修正后复测 exit 0、`RouteDriveTest PASS`：用户反馈车站人物模型偏到车道上、随后要求“再往站亭中间去一些”。根因：`BusStopSpawner.AttachPassengers` 早期用 `-ModelOffset + clamp(offset*0.62, 1, 3)` 定位人物，`offset≈4.8 m` 时人物落在站亭中心前方约 3 m（顶棚投影之外）的车道上；改为 `0.25*offset` 后人物到了顶棚边缘仍偏外。最终修复：读取 shelter PMD 顶点包围盒的 XZ 中心作为站位（模型原点不居中，固定偏移不可靠），再沿 road-side 加 `min(0.35, 0.06*offset)` 偏置靠近开口；地面射线对齐与“服务后移除/区块重载不再生成”逻辑不变。验证：`dotnet build "Bus Driver.csproj"` 0 error；headless `BUSDRIVER_ROUTE_SELFTEST=1` → `RouteDriveTest PASS` exit 0（crowd 断言仍为：目标站 present、起点/非线路站 absent、离站移除）；截图 `recon/route-crowd-shelter2.png`（停站相机）显示乘客站在绿色站亭顶棚下、公交与站亭之间且更靠站亭中间，不再站到车道；`recon/route-crowd-ortho2.png` 正交俯视中人物被顶棚遮挡、车道无人。

2026-10-24 任务结果持久化首版验证（含结果界面手输名字）：`RouteDriveTest` 自检开始时把 `BUSDRIVER_SAVE_DIR` 指到 `res://save/selftest` 并删除上轮残留；结算触发 `CompleteMission()` 后只进入“等待玩家输入名字”状态（`AwaitingPlayerName`），**不写盘**；自检断言此时文件不存在，随后调用 `SubmitPlayerName("  selftest driver  ")`（模拟结果界面输入，同时覆盖 trim），再重新加载文件，断言存在一行 `score == Session.Score.FinalScore` 且 `player_name == "selftest driver"`。实测 exit 0、`RouteDriveTest PASS`：`RouteDriveController: awaiting player name for the high-score row (score 400)`、`RouteDriveTest self-test save: submit player name -> True`、`RouteDriveController: mission result saved to '…\save\selftest\airport1.sii' (high-score rank #1, score 400, player 'selftest driver')`；写出的文件 839 B，结构（`SiiNunit` / `high_score_data_table: data_table: 6` / 6 × `high_score_data` / CRLF / 空串 `""` / 带空格名字加引号）与原版样本 `schoolbus2.sii` 一致。写入位置仅为工程目录 `save/`（`.gitignore` 已排除），**未修改** `Documents/Bus Driver/save` 下的原版文件。玩家名来源按用户说明实现为“任务结束后手动输入”（空输入 `NoName`），不再使用 Windows 账户名。

2026-10-24 高分榜读侧验证（读榜单 + 写结果收尾）：新增 `HighScoreBoard`（core，只读视图）与 `scenes/dev/HighScoreBoardTest.tscn`（`HighScoreBoardScene`，列出已保存任务 + 选中任务 6 行榜单）。无头自检 `BUSDRIVER_HIGHSCORE_SELFTEST=1`（Godot 4.8 console `--headless`）在 `res://save/board-selftest` 播种 airport1=400/250、city1=123 后读回，断言任务列表 `airport1,city1`、摘要 `airport1 400 selftest (2/6)`、行格式 `> 1. selftest  400`、空槽 `(empty)`、缺失任务=空表，输出 `HighScoreBoardTest PASS` exit 0（截图 `recon/highscore-board.png`：标题/保存目录/已保存任务/6 行榜单）。无头命令 `--dump-highscores airport1`（`BUSDRIVER_SAVE_DIR=save/selftest`）exit 0 打印同一数据；`--save-tests` 扩到 82 项覆盖列表/摘要/行高亮；`RouteDriveTest` 自检仍 PASS（结果面板保存后附带 `HIGH SCORES` 行）。仍未改原版存档目录。

调试相机（仅开发场景，用于截图取证；不影响正式运行）：

| 环境变量 | 作用 |
|---|---|
| `BUSDRIVER_ROUTE_MISSION=<mission>` | 覆盖 Inspector 的 `MissionId`（默认 `schoolbus2`），可对任意线路跑同一自检/场景 |
| `BUSDRIVER_ROUTE_SELFTEST_SWITCH=<mission>` | 控制台换线端到端自检：第一个场景实例执行 `route <mission>`，重载后的场景断言新线路/路由 provider 正确并退出 0/1（与 `BUSDRIVER_ROUTE_SELFTEST` 互斥）。自检会真实执行控制台命令，建议同时把 `BUSDRIVER_CONSOLE_HOME` 指到临时目录（退出时会回写 `config.cfg`/`.history.sii`） |
| `BUSDRIVER_ROUTE_STOP_MARKERS=0` | 不生成场景内路线标记/beacon（A/B 对比地图自带站点） |
| `BUSDRIVER_ROUTE_CAMERA_POS=x,y,z` + `BUSDRIVER_ROUTE_CAMERA_TARGET=x,y,z` | 用固定调试相机替代车载相机 |
| `BUSDRIVER_ROUTE_CAMERA_ORTHO=1`（可选 `_ORTHO_SIZE`，默认 80） | 正交俯视相机（`RotationDegrees=(-90,0,0)`；画面 up=−Z、right=+X） |
| `BUSDRIVER_ROUTE_CAPTURE=<png>` + `BUSDRIVER_ROUTE_CAPTURE_FRAMES` | 第 N 帧保存截图后退出；`BUSDRIVER_ROUTE_CAPTURE_KEEP=1` 保留窗口 |
| `BUSDRIVER_ROUTE_DEBUG_DOCK=<stopIndex>` | 把车保持在该站进站位姿（用于验证停车准确性 HUD / 截图；不影响正常驾驶） |
| `BUSDRIVER_ROUTE_DEBUG_AUTOSERVE=1` | 配合 `DEBUG_DOCK`：停车判定 READY 后自动开门，用于截停站视角 |
| `BUSDRIVER_ROUTE_DEBUG_HOLD_DWELL=1` | 进入 `AtStop` 后冻结停站计时，便于截取停站视角 |
| `BUSDRIVER_ROUTE_SPAWN_SETTLE_FRAMES`（默认 12） | 启用流加载后的观察帧数：出生区块必须保持加载（被卸载则强制重新流加载并打印警告）；用于防护“车辆出生后坠落穿地” |
| `BUSDRIVER_ROUTE_SPAWN_GROUND_TIMEOUT`（默认 300） | 等待出生点下方 road/terrain 碰撞与四轮接地的最长帧数；超时打印错误（此时车辆会穿过地图） |

已做断言：正确停靠只推进一次、错误站不推进（`RouteSessionTests` 逻辑层 + 场景自检）、上下客不超容量、跑完全线进入结算、出生朝向等于首段方向、场景内无重复站点网格、目标站 active plate 高亮/切换/清除、未开门不推进且开门后推进、自检停车朝向等于 `ApproachHeadingDegrees`、线路站点站亭为 active（绿色）而非线路站点为 inactive（灰色）、停站时 `bus_stop_cameras[order]` 视角切换/离站恢复、线路定义的乘客模型在加载期生成并在服务站移除、结算后先等待玩家名字输入（提交前不写盘）、提交后任务结果写入临时存档且重新加载可见（分数/名次/玩家名 trim）。

尚未自动验证：不使用调试/传送命令的真实驾驶跑线、行驶中开门拦截（车辆层已有测试但未在场景内断言）、区块卸载/重载后线路状态保持、门联锁与“开门确认”的原版一致性（开门确认按用户反馈实现，原版规则未直接取证）、停站相机与乘客模型相对原版的构图/密度/动画一致性。

2026-10-26 默认线路改为 schoolbus2 + 控制台运行中换线：`MissionId` 默认值由 `airport1` 改为 `schoolbus2`（4 站、`XMQ61271`、`bus1`），新增 `BUSDRIVER_ROUTE_MISSION=<mission>` 覆盖；新增控制台扩展命令 `route [list|<mission>]`（`IRouteConsoleHost` + `RouteConsoleCommands`，`DebugConsole.RegisterRouteHost`），`RouteDriveTest` 用新任务 id 重载自身场景以重建线路/地图流加载/任务车辆/会话（失败时保持当前线路；未知 id、重复切换请求、场景不是当前场景时只报错不动作）。验证：`dotnet build "Bus Driver.csproj"` 0 error；headless `BUSDRIVER_ROUTE_SELFTEST=1`（默认 schoolbus2）→ `RouteDriveTest PASS` exit 0（4 站、结算分数 220、存档 `save/selftest/schoolbus2.sii`）；换线自检 `BUSDRIVER_ROUTE_SELFTEST_SWITCH=schoolbus3` → 首个实例执行 `route schoolbus3`（code −2）、重载后 `mission 'schoolbus3' stops=9` → `RouteDriveTest switch selftest PASS` exit 0；`BUSDRIVER_ROUTE_MISSION=airport1 BUSDRIVER_ROUTE_SELFTEST=1` 回归 PASS；控制台自检 `BUSDRIVER_CONSOLE_SELFTEST=1` → 25 项全过（含 `route: no active route host`）；默认 smoke 全 PASS。注：`XMQ6127.pmg` 引用的 `vehicle/driveable/XMQ6127/Default Material.dif_spec.add.env.mat` 在 base 数据中缺失，加载器打印一条 `[fs] Unable to open file` 后回退默认材质（既有数据缺口，非本次改动引入）。

2026-10-31 修复线路加载后车辆坠落穿地（用户反馈：schoolbus2 加载后公交坠落并穿入地下）：现象为线路加载完成、公交已在出生点后自由下落；帧率低时下落数米到数十米，落到地形以下后碰撞不再接住，持续掉落（`--fixed-fps 5` 复现：10 帧内 Y 76.5→57.2，地面碰撞恢复时车体已在地表下方 19 m）。根因：`RouteDriveTestScene` 先按出生点预加载区块并生成车辆，再创建 `VehicleMultiViewCamera` 作为流加载相机并立即启用流加载；相机变换只在第一个 `_Process` 才写入，而 `WorldChunkManager._Process` 在同一帧先执行，于是**首个流加载 pass 以相机默认原点 (0,0,0) 为中心**（schoolbus2 出生点距原点 3.9 km、airport1 1.2 km，均超过 768 m 卸载半径）→ 刚预加载的出生区块被整块卸载（实测 12→5 区块），车辆在缺少路面/地形碰撞的约 10 帧内自由落体；帧率越低下落越深，慢帧时车体掉到地形表面以下后不再与地形碰撞，表现为“穿入地下”。修复：① `VehicleMultiViewCamera` 新增 `SnapToTarget()` 并在 `_Ready` 调用，把相机立即放到车辆位姿（折出 `UpdateCamera(dt)` 复用 `_Process` 的更新逻辑），保证首个流加载 pass 以车辆为中心；② `RouteDriveTestScene` 新增 `SettleStreamedSpawnAsync()`：启用流加载后观察 `BUSDRIVER_ROUTE_SPAWN_SETTLE_FRAMES`（默认 12）帧，出生区块若被卸载则强制 `UpdateStreaming(出生点)` 并警告，再等待出生点下方 road/terrain 碰撞与四轮接地（超时打印错误）才继续创建控制器/进入任务；③ 自检新增 `CheckSpawnStabilityAsync()`：120 帧内断言出生区块零卸载、四轮持续接地、车身下沉 <0.5 m（回归此缺陷，旧代码会因 `unloadedFrames≈9 / airborneFrames≈10` 失败）。验证：`--fixed-fps 5`（模拟慢帧）→ `spawn chunk kept loaded through 12 streaming pass(es), ground present, wheels grounded after 0 frame(s)`；`BUSDRIVER_ROUTE_SELFTEST=1` → `RouteDriveTest PASS` exit 0（`self-test spawn: streamed spawn stable over 120 frames (unloadedFrames=0, airborneFrames=0, bodyY=76.465..76.480, grounded=4/4)`）；`BUSDRIVER_ROUTE_MISSION=airport1` 自检 PASS（`unloadedFrames=0, airborneFrames=0`）；`BUSDRIVER_ROUTE_SELFTEST_SWITCH=schoolbus3` → switch selftest PASS。该相机修复对所有使用 `VehicleMultiViewCamera` 的流加载场景（含 `MapDriveTest`）同样生效。

## 12. 完成定义

不使用调试命令，从任务加载开始，使用任务指定的车辆，连续跑完一条公交线路，并得到稳定、可复现的到站记录和结算结果。

当前状态（2026-10-21）：仅通过 `BUSDRIVER_ROUTE_SELFTEST` 的传送式自检（见 §11.2），交互式实车驾驶尚未验收，因此**完成定义未达成**；M3 也不因本批运行时首版而标记完成。

实施时应将线路功能按上述批次独立提交，避免与当前地形、道路边界和路口高度相关改动混在同一变更中。
