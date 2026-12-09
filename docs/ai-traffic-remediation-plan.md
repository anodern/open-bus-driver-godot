# AI 交通系统问题清单与分阶段开发改进方案

> 日期：2026-12-09
> 定位：面向实施的修复与架构改进方案（配合 `docs/ai-traffic-remediation-dsh-prompt.md` 使用）。
> 原则：按 **Phase 0 → Phase 1 → Phase 2 → Phase 3** 顺序分批交付；每完成一批必须跑通对应无头测试与 Godot 4.8 场景门禁，禁止跨批混改或弱化既有断言。

---

## 0. 全局工程约束（红线）

1. **核心层引擎隔离**：`src/core/`（含 `src/core/traffic/**` 与 `src/core/game/TrafficRuleTracker.cs`）**严禁 `using Godot`**，必须可在 `tools/BusDriver.Smoke`（`net10.0`）独立编译运行。
2. **数据走 VFS**：所有游戏资源读取必须走 `GamePaths.Vfs`，禁止直接 `File.ReadAllBytes` 或裸路径访问。
3. **坐标系与符号约定**：
   - 玩家与物理车辆：`+Z` 前、`-X` 右、`+Y` 上（右手系）；语义右转 `SteerAngle > 0`，轮视觉转向 `-SteerAngle`。
   - SCS PMD/PMG 模型与 `TrafficDirector.BasisFrom` 渲染根：`-Z` 前、`+X` 右、`+Y` 上。
   - 修改碰撞盒偏移、轮位、玩家障碍朝向后，必须确保 `TrafficIntegrationTest` 的车头运动点积、轮位与轮辋朝向断言全绿。
4. **工具链与环境**：
   - 统一目标框架 `net10.0`；保留已有未提交修改和 `.uid` 文件。
   - Windows PowerShell 5.1 语法（用 `;` 并检查 `$LASTEXITCODE`，不用 `&&`/`||`）。
   - Godot 无头回归统一使用 `D:\Application\Godot_v4.8-beta1_mono_win64\Godot_v4.8-beta1_mono_win64_console.exe`。

---

## 1. 审计问题总览（按优先级归档）

| 编号 | 级别 | 模块 | 核心问题 | 对应任务 |
|---|---|---|---|---|
| F1 | P0 | `TrafficRecoveryPlanner` / `TrafficDirector` | 轨迹采样点硬编码 `y = 0f`，高海拔道路（如 `bus1` 76 m）恢复整段瞬移地下 | Task 0.1 |
| F2 | P0 | `TrafficDirector` / `TrafficPhysicsShell` | `AbortRecovery` 未把已 `TryExitPhysicsOwned` 的壳切回物理接管也未清零 `2 m/s` 速度，导致永久零重力雕像死锁 | Task 0.1 |
| F3 | P0 | `TrafficRecoveryPlanner` | 节点池容量等于 `MaxExpandedNodes`（6 分支很快爆池），`AddNode` 返回 `-1` 覆盖已有 `bestGoalNode`；无障碍感知；同帧多车规划卡主线程 | Task 0.1 |
| F4 | P0 | `TrafficDirector` / `TrafficWorld` | 翻车永不触发 45 s 兜底回收；`RejoinPending` 溢出/被拒永久卡死；`Rejoin` 无重叠/路口/`NaN` 校验；`BuildOccupancy` 为事故车在撞前位置画幽灵占道 | Task 0.1 |
| F5 | P0 | `JunctionArbiter` | `ReleaseCleared` 要求 `TouchesJunction` 为真，导致未越线刚获批的车每 2 tick 被撤销许可、抖动刹车且破坏 FIFO | Task 0.2 |
| F6 | P0 | `TrafficWorld` | Stage F `TryLimitDistance` 从推进后的 `CandLane`/`CandFrontS` 起算（双重扣减 + 跨道跳过原车道限制）；`_obstacleLimit[lane]` 单标量上游遮蔽下游；`StopLineS` 停在 `s == stopLine` 下帧冲线 | Task 0.3 |
| F7 | P0 | `TrafficDirector` | `TryGetFrame(lane, s, out Vec3 frame, out _)` 把世界坐标当方向向量传给 `IsSpawnSpacingClear`；`AcquireShell` 同 tick 被 `TryApplyPoseCommand` 覆盖贴地结果 | Task 0.4 |
| F8 | P1 | `TrafficGraphBuilder` / `JunctionConflicts` / `JunctionArbiter` | `JunctionId` 按入口端口 `(originIndex, pddNode)` 分配，同十字路口 4 个方向互不可见（无信号交叉撞车、同绿灯对向左转撞直行、130 条内部 connector 歧义）；`LanesConflict` 单向不对称；`HasExitRoom` 只看 1 跳且不扣减同 tick 并发放行 | Task 1.1 |
| F9 | P1 | `TrafficDirector` / `TrafficPhysicsShell` / `TrafficRenderPool` | 30 Hz 目标 + 60 Hz `_IntegrateForces` 强写 `Transform` 致锯齿回弹；`_accumulator` 达 6 步未截断；事故车视觉 30 Hz 无插值；外推分支死代码 | Task 1.2 |
| F10 | P1 | `WorldPhysicsLayers` / `TrafficPhysicsShell` / `TrafficPhysicsBridge` | 建筑/公交站占 `Terrain`、路牌占 `Road`，被 `IsGroundOnlyContact` 与 `IsRecoveryPoseClear` 误当纯地面忽略 | Task 1.3 |
| F11 | P1 | `ObstacleProjector` / `TrafficLaneGraph` / `TrafficRuleTracker` | 缺少 Y 轴垂直隔离（高架桥上下层串扰）；障碍投影写死 `speed = 0f` 且无逆向扫掠；`FindNearestLane` 共享可写缓冲非线程安全 | Task 1.4 |
| F12 | P1 | `RouteDriveController` / `TrafficRuleTracker` / `RouteDriveTestScene` / `TrafficMapAttachment` | `BodyEntered` 读碰后速度差导致非弹性正撞漏判 `-100`；红绿灯首帧误扣/多车道双扣/6 车道公交道漏检；`SwitchVehicle` 未重绑 `SetPlayer`；红绿灯与 AI 开关强耦合；`MbdFile` 重复解析 | Task 1.5 |
| F13 | P2 | `LaneOccupancy` / `VehicleStore` / `TrafficWorld` / `TrafficGraphBuilder` / `RoadDefLoader` | 合流道 `WalkVehicleSpan` 忽略 `PrevLaneHint`、`FindLeader` 40 m 截断、`SpanBlocked` 早退漏检长车；`VehicleStore.MapRemove` 重插已删 ID；`PropagateForbidden` 二遍死代码；`Build(mbd, profiles)` 忽略参数；`BuildSignalPlans` 稀疏组幽灵全红；`RoadDefLoader` 区域相关 `float.Parse`；未接 `TrafficRng` | Task 2.1 |
| F14 | P2 | `TrafficDirector` / `TrafficPhysicsShell` / `TrafficAssetLibrary` | 固定 6.5 m OBB 间距致排队车无壳幽灵化或停发命令变隐形墙；碰撞盒与质心 180° X/Z 镜像；交互域缺事故车并集与速度余量；区块租约静态不跟随；缺 `_ExitTree`；20 s 卡死回收误删 46 s 红灯车；`LaneOccupants` 不随跨道更新且忽略 `AllowedCount` | Task 2.2 |
| F15 | P2 | `TrafficRenderPool` / `TrafficSignalRenderer` / `TrafficWorld` | 每车新建独立 `ArrayMesh` 与 `ShaderMaterial`（无原型复用/无 MultiMesh）；`TrafficSignalRenderer` 写死 1/60 致首秒无灯杆且只用 1 种灯杆；仅 Stage E 并行且全图 `O(LaneCount)` 清扫 | Task 2.3 |
| F16 | P3 | 体验补齐 | 视锥/后视镜弹出、AI 夜间车灯/刹车灯/转向灯、前轮转向角、AI 音效接入 `AudioWorld` | Phase 3 |

---

## Phase 0（P0 止血修复）：消除瞬移、死锁、隔帧抖动与安全裁剪失效

> **本阶段目标**：以最小改动面止血，不改路口数据模型与物理层定义。

### Task 0.1 修复事故车恢复规划器与状态机（F1–F4）

1. **`src/core/traffic/recovery/TrafficRecoveryPlanner.cs`**：
   - **保留并插值 `Y`**：在 `Reconstruct`（`L424-L462`）中从 `start.Position.y` 到 `goal.Position.y` 按累计弧长比例线性插值写入 `SamplePositions[i].y`（不再写死 `0f`）。
   - **扩大节点池并保护最优解**：`capacity = Math.Max(64, options.MaxExpandedNodes * 4)`；在 `TryAccept`（`L234-L240`）先 `int goalNode = AddNode(...)`，**仅当 `goalNode >= 0`** 时更新 `bestGoalCost` 与 `bestGoalNode`。
   - **剪枝与起点公平**：`Pop` 后若 `poppedF >= bestGoalCost` 直接 `break`；若 `bestCost.TryGetValue(key, out float best) && nodeCost[current] > best + 1e-4f` 直接 `continue` 跳过过期堆节点；`nodeParent[current] < 0`（起点静止）倒车时不加 `GearSwitchCostMeters`。
   - **可选障碍回调**：`TryPlan` 增加可选参数 `Func<float, float, float, bool>? isPoseBlocked = null`（默认 `null`，不破坏现有调用方），在每个弧段中点与终点检测，被挡直接跳过。
   - **精确弧长采样**：`RecoveryTrajectory` 记录每个采样点的真实累计弧长 `SampleS`（或按固定步长重采样），`SampleAt(d)` 使用二分+线性插值，修复非整数倍步长漂移。

2. **`src/traffic/TrafficPhysicsShell.cs` & `src/traffic/TrafficPhysicsBridge.cs`**：
   - 新增 `TrafficPhysicsShell.ReenterPhysicsOwnedFromRecovery()` 与 `TrafficPhysicsBridge.TryReenterPhysicsOwned(int id, int generation)`：
     - 切回 `PhysicsOwned = true`、`CustomIntegrator = false`、`GravityScale = 1f`、`CanSleep = true`、恢复 `OwnedContactFriction` 材质、`LinearVelocity = Vector3.Zero`、`AngularVelocity = Vector3.Zero`、清空 `_hasTarget`。

3. **`src/traffic/TrafficDirector.cs`**：
   - **`AbortRecovery`（`L1161-L1169`）**：若 `!_bridge.IsPhysicsOwned(id)`，立即调用 `_bridge.TryReenterPhysicsOwned(id, car.ShellGeneration)`，消除零重力 2 m/s 雕像死锁。
   - **`ExecuteRecovery` & `stateGroundY`（`L1088-L1140`）**：`samplePosition.y` 已含插值高程；将地面探测起点设为 `fallback + 1.5f`、向下探 `3.5f`（扩展 `TryProbeWreckGround` 支持深度参数），未命中时回退 `samplePosition.y`；`CompleteRecovery` 用贴地后真实 `endVec` 做 `lanes.TryProject`。
   - **翻车/长期阻塞 45 s 兜底回收（`L969-L995`）**：把 `car.IncidentSeconds >= RecoverGiveUpDespawnSeconds` 判定移到速度/阻塞/翻车早退**之前**——满足 `RecoverAttempts >= RecoverMaxAttempts`、翻车（`up.Y < 0.85`）、或超过 `RecoverGiveUpDespawnSeconds * 1.5f` 时统一触发 `RequestRecycle`。
   - **`RejoinPending` 防卡死与规划节流**：
     - `_rejoinCount >= _rejoins.Length` 时不得清空 `car.Recovery` 或设 `RejoinPending = true`，留到下 tick 重发；
     - 为 `CarState` 增加 `RejoinPendingTicks`，超过 2 tick 核仍未清 `CollisionTakeover` 时复位 `RejoinPending = false` 并重试/计入 `RecoverAttempts`；
     - 单 tick 最多允许 1 辆车执行 `TryPlan`（避免连环事故同帧主线程尖峰），并传入基于 `_bridge.IsRecoveryPoseClear` 的障碍检查回调。

4. **`src/core/traffic/simulation/TrafficWorld.cs`**：
   - **`BuildOccupancy`（`L518-L532`）**：仅发射 `State == TrafficEntityState.Active` 车辆（不再为 `Incident` 车在撞前冻结位置画幽灵占道体）。
   - **`Rejoin`（`L455-L500`）**：拒绝 `!float.IsFinite(req.S) || !float.IsFinite(req.Speed)`；拒绝路口内部 lane（`_lanes.LaneJunction[req.LaneId] >= 0`）；拒绝与同车道现有 `Active` 车辆重叠或间距小于 `minGap` 的请求（返回 `false`，不改状态）。

### Task 0.2 修复 `JunctionArbiter.ReleaseCleared` 隔帧撤销许可（F5）

- **位置**：`src/core/traffic/simulation/JunctionArbiter.cs`（`L232-L263`）、`src/core/traffic/simulation/TrafficWorld.cs`（`L553-L570`）
- **改动**：
  1. 在 `JunctionArbiter` 增加与 `_holderIds` 等长的 `bool[] _holderEntered`（`Arbitrate` 授予时置 `false`）。
  2. `ReleaseCleared` 中对每个 holder：
     - 实体不存在或 `State != Active` → 释放。
     - `TouchesJunction(store, slot, j) == true` → 置 `_holderEntered[idx] = true` 并保留。
     - `TouchesJunction == false && _holderEntered[idx] == true` → 已进入并完全清空 → 释放。
     - `TouchesJunction == false && _holderEntered[idx] == false`（正在入口车道逼近）→ 仅当 `IntentSuccessor[slot]` 仍指向路口 `j`、距入口剩余距离 `<= _settings.JunctionRequestDistance + 2f` 且当前端口非红灯停线状态时**保留**；否则释放。
  3. 释放时清零 `_holderEntered[idx] = false`。

### Task 0.3 修复 Stage F `TryLimitDistance` 起点错用与障碍遮蔽（F6）

- **位置**：`src/core/traffic/simulation/TrafficWorld.cs`（`L745-L978`）、`src/core/traffic/simulation/LaneOccupancy.cs`
- **改动**：
  1. **`TryLimitDistance`（`L943-L945`）**：起点改为 `int lane = _vehicles.FrontLane[slot]; float s = _vehicles.FrontS[slot]; int choice = _vehicles.IntentSuccessor[slot];`。
  2. **`CommitCandidates` 分桶排序（`L832-L875`）**：改按**提交前位置** `FrontLane[slot]` 分桶、`FrontS[slot]` 降序提交，保证同车道前车永远先于后车提交。
  3. **取消单标量 `_obstacleLimit[lane]`**：在 `LaneOccupancy` 增加 `TryFindNextObstacleTail(int lane, float minS, bool includeBeforeMinS, out float tail)`，在 `TryLimitDistance` 中直接查 `s` 之后最近的 `OccupancyKind.Obstacle` 尾部，解决上游障碍遮蔽下游障碍。
  4. **`StopLineS` 与 `IntegrateMotion` 边界**：
     - `ComputeBarrier`（`L749`）：`stopLine >= 0f && stopLine >= s - 0.1f` 时取 `MathF.Max(0f, stopLine - s)`。
     - `IntegrateMotion`（`L787-L798`）：当被 `maxAdvance` 截断时，`newSpeed = maxAdvance <= 0f ? 0f : MathF.Min(newSpeed, 2f * maxAdvance / dt)`。

### Task 0.4 修复 `TrafficDirector` 生成方向传参与同 tick 覆盖贴地（F7）

- **位置**：`src/traffic/TrafficDirector.cs`（`L902-L925`, `L1404`, `L1487`）
- **改动**：
  1. `L1404`、`L1487`：`TryGetFrame(lane, s, out _, out Vec3 spawnForward)`（取第 4 个参数 `forward`，不再传位置坐标）。
  2. `L902-L925`：`AcquireShell(car, pose)` 刚建壳成功时记 `bool acquiredThisTick = true;`，仅当 `car.HasShell && !acquiredThisTick` 时执行 `TryApplyPoseCommand`。

### Phase 0 新增测试要求
- `TrafficRecoveryPlannerTests`：高程 `y = 76.2 m` 轨迹非零 Y；小节点池不丢失最优解；起点倒车不罚换挡；`isPoseBlocked` 绕障。
- `TrafficSimulationTests`：进路口连续保持许可不隔帧撤销；Stage F 跨道不穿透原车道前车及双障碍；`Rejoin` 拒绝 `NaN`/路口内/重叠；事故车不在撞前位置留幽灵占道。
- `TrafficIntegrationTest`：`AbortRecovery` 切回物理接管；翻车超时触发兜底回收。

---

## Phase 1（P1 核心结构重构）：路口模型、物理壳同步、碰撞层、Y 轴隔离与评分

> **建议拆成 5 个独立小提交（1.1 → 1.5），每提交跑通门禁再继续。**

### Task 1.1 解耦「物理路口 ID」与「信号端口 ID」（F8）

- **涉及文件**：
  - `src/core/traffic/graph/LaneTypes.cs`、`TrafficSignalPlan.cs`、`TrafficGraphBuilder.cs`、`TrafficLaneGraphBuilder.cs`、`TrafficGraphAudit.cs`
  - `src/core/traffic/simulation/ITrafficGraphSource.cs`、`TrafficLaneGraphSource.cs`、`LaneTable.cs`、`JunctionConflicts.cs`、`JunctionArbiter.cs`、`TrafficSignalController.cs`、`TrafficTypes.cs`、`SyntheticGraphBuilder.cs`
  - `src/core/game/TrafficRuleTracker.cs`
- **设计变更**：
  1. **双 ID 契约**：
     - `Lane.JunctionId` / `SourceLane.JunctionId`：**物理路口 ID**（按 prefab `originIndex` 稠密分配 `0..IntersectionCount-1`，普通路为 `-1`）。同一 prefab 全部曲线共享同一个 `JunctionId`，`AmbiguousInteriorJunctions` 归零。
     - 新增 `Lane.SignalPortId` / `SourceLane.SignalPortId`（`int`，默认 `-1`）：按 `(originIndex, pddNode)` 稠密分配 `0..SignalPortCount-1`，标记在入口 connector 上。`LaneTable` 中若来源未显式赋值（如旧合成图），当 `JunctionId >= 0` 时默认回退 `SignalPortId = JunctionId`。
  2. **`TrafficSignalPlan` & `TrafficSignalController`**：
     - `TrafficSignalPlan` 新增 `IntersectionId`；`JunctionIds` 明确存储 `SignalPortId`（可同步提供 `SignalPortIds` 属性避免大面积破坏旧测试名）；`JunctionSignal` 按 `SignalPortId` 发送红/绿状态。
     - `TrafficSignalController` 修复 `activeGroup = Math.Clamp((int)(t / slot), 0, groupCount - 1)`，统一 `GetGroupState`/`GetLightState` 校验并清理未使用字段 `_cycleSeconds`。
  3. **`JunctionConflicts` 升级**：
     - 以物理路口 `JunctionId` 聚合整座路口全部入口的 movement 构建跨方向冲突矩阵。
     - `LanesConflict`（`L409-L467`）改为**对称线段-线段 3D/XZ 最短距离 + 2D 线段相交判定**，消除稀疏采样 X 交叉漏检与 ID 顺序不对称。
  4. **`JunctionArbiter` 升级**：
     - 入口放行查信号改查 `_portSignalStop[signalPort]`；持有者与冲突互斥按物理路口 `JunctionId` 统一管理。
     - `ConflictsWithHolders`：仅当 `holderSignalPort == reqSignalPort && holderMovement == movement` 时跳过（同入口同向跟车）；不同入口的交叉/对向左转/合流运动严格查冲突矩阵。
     - `HasExitRoom`：沿 `connector` 后继链追踪至真正离开物理路口（`LaneJunction[cur] != j`）的出口道路 `exitLane`；并在单次 `Arbitrate` 内按 `exitLane` 累加 `_exitReservedMeters`，防止同 tick 并发放行填死出口。
     - `_unknownOccupant[j]` 同时检查 `occupancy` 中落在路口 `j` 内的 `OccupancyKind.Obstacle`（防止玩家/事故车停在路口中央时 AI 照常放行）。
- **新增测试**：① 无信号十字路口垂直方向互斥；② 同绿灯相位对向左转与对向直行互斥；③ 相位切换后残留车未清场时横向绿灯等待；④ 出口仅容 1 车时同 tick 不放行 2 车。

### Task 1.2 修复 30 Hz 模拟 ↔ 60 Hz 物理壳锯齿同步与时钟追帧（F9）

- **位置**：`src/traffic/TrafficDirector.cs`、`src/traffic/TrafficPhysicsShell.cs`、`src/traffic/TrafficRenderPool.cs`
- **改动**：
  1. **`TrafficDirector._Process`（`L620-L626`）**：每帧补算上限 `guard < 4`，循环结束后截断 `if (_accumulator > step) _accumulator = step;`；多步补算时只在末步更新渲染池插值快照。
  2. **物理壳平滑子步驱动（`TrafficPhysicsShell`）**：
     - `TrafficPoseSnapshot` 携带 `(PrevPosition, PrevRotation, TargetPosition, TargetRotation, LinearVelocity, AngularVelocity, StepDuration)`（由 `TrafficDirector` 用最短四元数差计算真实 `AngularVelocity`）。
     - `TrafficPhysicsShell._IntegrateForces`（未锁存时）累计 `_substepElapsed += (float)state.Step`，按 `t = Mathf.Clamp(_substepElapsed / _targetDuration, 0f, 1f)` 在 `Prev -> Target` 间平滑 `Lerp`/`Slerp` 写入 `state.Transform`、`LinearVelocity`、`AngularVelocity`（杜绝第 2 步回拉到旧 `t0`！同时严格保持「有非地面接触立即锁存并 `return` 不写速度/位姿」的 P0 契约）。
  3. **`TrafficRenderPool`**：
     - `CarVisual.TickInterval` 与 `1f / director.TickRate` 同步；
     - 修复 `L606-L610` 死代码外推逻辑（`alpha` clamp 上限改为 `maxAlpha`）；
     - 事故车（`DrivenByPhysics == true`）在 `_Process` 中每渲染帧读取对应壳的实时 `GlobalTransform` 并叠加缓存 `WreckLift`，消除 30 Hz 撕裂。

### Task 1.3 拆分静态障碍物理层 `StaticProp`（F10）

- **改动清单**：
  1. `project.godot`：`[layer_names]` 补齐 `3d_physics/layer_5="traffic"`、`3d_physics/layer_6="static_prop"`。
  2. `src/world/WorldPhysicsLayers.cs`：新增 `public const uint StaticProp = 32;`；`VehicleGroundMask` 保持 `Road | Terrain`。
  3. 迁出非地面静态碰撞体至 `StaticProp`：
     - `src/world/BuildingSpawner.cs`（`L695`）
     - `src/world/BusStopSpawner.cs`（`L549`, `L573`）
     - `src/world/SignSpawner.cs`（`L199`；同时 `L200` `CollisionMask |= WorldPhysicsLayers.Traffic | WorldPhysicsLayers.StaticProp`）
  4. **同步更新刚体 `CollisionMask`（关键，勿漏！）**：
     - `src/vehicle/physics/VehicleController.cs`（`L476`）：车身 `CollisionMask |= WorldPhysicsLayers.StaticProp`（车轮射线仍用 `VehicleGroundMask`，不改）。
     - `src/traffic/TrafficPhysicsShell.cs`（`L111`）：`CollisionMask |= WorldPhysicsLayers.StaticProp`。
     - `src/traffic/TrafficPhysicsBridge.cs`：`IsSpawnPoseClear` 与 `IsRecoveryPoseClear` 的 `CollisionMask` 加入 `StaticProp` 并将其判为建筑/障碍阻挡；`KinematicGroundContactLayers` 与 `SpawnGroundProbeLayers` 维持 `Road | Terrain`（彻底纯净）。
- **新增测试**：AI 壳撞 `StaticProp` 立即锁存；事故车顶住 `StaticProp` 递增 `OwnedBlockedFrames`；公交站顶棚下 `TryProbeWreckGround` 命中路面而非顶棚。

### Task 1.4 全链路 Y 轴垂直隔离与障碍速度投影（F11）

1. **`src/core/traffic/simulation/ObstacleProjector.cs`**：
   - 垂直过滤：`MathF.Abs(obstacle.Center.y - (projectedPoint.y + 1.0f)) > Math.Max(obstacle.HalfHeight, 0.5f) + 2.2f` 直接跳过。
   - 逆向扫掠：`float backwardSweep = Math.Max(0f, -velocityAlong) * predictionTime; float intervalTail = s - alongExtent - backwardSweep;`。
   - 横向切入预测：对 `obstacle.Center` 与 `center + velocity * predictionTime` 同时做窄相测试，合并区间。
   - 传递纵向速度：`AddInterval` 记录 `Math.Max(0f, velocityAlong)`，`EmitInto` 传入真实速度而非 `0f`。
   - 合并每候选车道重复的 `GetLaneForward`/`TryGetFrame` 为单次查询。
2. **`src/core/traffic/graph/TrafficLaneGraph.cs` & `LaneSpatialIndex.cs`**：
   - `FindNearestLane` 的垂直过滤改为 `float maxVerticalDiff = 4.0f`（`<= 0` 关闭），`TrafficDirector` 所有调用默认启用。
   - 将 `_queryBuffer` 与 `_visited`/`_stamp` 改为线程安全实现（`[ThreadStatic]` 或调用方传入 scratch），并处理 `++_stamp == 0` 溢出清零。
3. **`src/core/game/TrafficRuleTracker.cs`**：
   - 将横向判定拆分为水平 `lateralXZ <= _lateralTolerance` 与垂直 `MathF.Abs(relative.y) <= 3.0f`。

### Task 1.5 修复任务评分、碰撞检测与场景集成耦合（F12）

1. **撞车评分 `0x0C`（`src/vehicle/physics/VehicleController.cs` + `src/game/RouteDriveController.cs`）**：
   - 在 `VehicleController._IntegrateForces` 中检测与 `WorldPhysicsLayers.Traffic` 刚体的接触，读取 `state.GetContactImpulse(i).Length()` 与步前相对速度，通过事件（如 `TrafficContactDetected(Node collider, float preImpactRelSpeed, float impulse)`）通知 `RouteDriveController` 触发 `Session.ReportCollision`（不再在 `BodyEntered` 里用碰撞后共速差判断）。
2. **红绿灯评分 3 个 bug（`src/core/game/TrafficRuleTracker.cs`）**：
   - `_lastDistance[i]` 初始为 `float.NaN`，首帧只记录不判越线；越线要求 `float.IsFinite(_lastDistance[i]) && _lastDistance[i] >= -_approachRadius && _lastDistance[i] < 0f && along >= 0f`。
   - `TrafficRuleApproachTable.Build` 按 `(PlanIndex, SignalPortId, Group, RoadLaneId)` 去重（不再按后继重复发射）；`TrafficRuleTracker` 按 `(PlanIndex, SignalPortId)` 共享 `_portArmed` 状态，消除多车道双倍扣分。
   - `TrafficLightApproachTracker` 保留同端口所有车道条目参与测距、按 `(PlanIndex, SignalPortId)` 共享触发/重武装状态，覆盖 6 车道最外侧公交道。
3. **场景集成解耦（`src/game/RouteDriveTestScene.cs` + `src/traffic/dev/Map/TrafficMapAttachment.cs` + `src/traffic/TrafficDirector.cs` + `src/world/WorldChunkManager.cs`）**：
   - `RouteDriveTestScene.SwitchVehicle` 末尾调用 `_traffic?.Director?.SetPlayer(newVehicle)`。
   - `TrafficDirector.FillObstacles` 从玩家车辆动态读取车体半尺寸（含 ETS2 14 m 客车与拖挂，默认回退 `(1.3, 1.6, 6.0)`），`forward` 修正为 `basis.Z`。
   - `TrafficDirector` 增加 `bool SpawnVehicles = true`：`BUSDRIVER_TRAFFIC=0` 时仍运行红绿灯控制器、灯杆渲染与 `TrafficRuleTracker`，仅停用 AI 车辆生成与模拟。
   - `TrafficMapAttachment` 支持 `SetPlayer(VehicleController)` 覆盖早先临时绑定的相机锚点；`WorldChunkManager` 暴露只读 `LoadedMbd` 供 `TrafficDirector` 复用，消除二次解析全图 MBD。

---

## Phase 2（P2 稳健性与性能升级）：边界修复、壳对齐与渲染/核心优化

### Task 2.1 核心占用表、存储、图构建与选路边界修复（F13）

1. **`src/core/traffic/simulation/LaneOccupancy.cs`**：
   - `WalkVehicleSpan` 接收 `int prevLaneHint`（由 `TrafficWorld.BuildOccupancy` 传入 `_vehicles.PrevLaneHint[slot]`）；`depth >= 1` 步进时 `prevHint = -1`。
   - `FindLeader` 用 `maxDistance + _maxEntryLength` 取代固定 `LeaderScanWindow = 40f`。
   - `SpanBlocked` 维护 `_maxEntryLength`，早退条件改为 `_entryFront[k] > front + padding + _maxEntryLength`。
2. **`src/core/traffic/simulation/VehicleStore.cs`**：
   - `RemoveAt(int slot)` 先保存 `removedId`，完成 `--Count` 与 `MoveSlot(last, slot)` 后**再**调用 `MapRemove(removedId)`；`MoveSlot` 不覆盖 `_slotGeneration[to]`。
3. **`src/core/traffic/simulation/TrafficWorld.cs`**：
   - `Spawn()` 补齐前驱车道 `FollowerGap` 检查，并对同 tick 多次生成做实时局部占位登记（或统一入队 Stage A 提交）；`AuditOverlaps()` 使用独立临时缓冲不污染 `_occupancy`；修复 `StaticVehicles` 负值统计；`UpdateIntents()` 接入每车 `TrafficRng.NextUInt(ref _vehicles.RngState[slot])` 随机选合法后继。
4. **图构建与配置健壮性**：
   - `TrafficGraphBuilder.PropagateForbidden` 改为不动点 `while (changed)` 循环（仅当 connector **所有**后继均 `AiForbidden` 才传播）。
   - `TrafficGraphBuilder.Build(MbdFile, ReadOnlySpan<TrafficRoadProfile>)` 实际使用传入 `profiles`。
   - `CountOneWayMatches` 的 `Matches` 补齐 `Dot(port.Direction, roadDir) >= PortDirectionCos`。
   - `BuildSignalPlans` 将实际出现的 `lightTime` 排序压缩映射为稠密 `0..K-1`，消除稀疏组幽灵全红；记录同 port 组冲突或未匹配灯头警告。
   - `BuildSamples` 按偏移后车道评估弦误差与内弯折返；connector 限速继承相邻 road 限速而非写死 `CitySpeedLimit`。
   - `Cache.GetPdd` 加 null 判断；`RoadDefLoader.cs:75-78` 补 `CultureInfo.InvariantCulture`；删除冗余的 `src/core/traffic/graph/TrafficGraphSource.cs`（统一用低分配扁平源）；补全 `TrafficLaneGraph.ComputeVersion` 与 `TrafficGraphAudit` 精确校验。

### Task 2.2 碰撞壳动态间距、180° 镜像对齐、动态租约与生成策略（F14）

- **位置**：`src/traffic/TrafficDirector.cs`、`TrafficPhysicsShell.cs`、`TrafficAssetLibrary.cs`
- **改动**：
  1. `IsSpacingClearAgainstCars` 改用动态车长/车宽：`minLong = (lenA + lenB) * 0.5f + 0.35f`、`minLat = (widA + widB) * 0.5f + 0.15f`；对**已持壳**车辆**绝不跳过 `TryApplyPoseCommand`**（彻底消除隐形空气墙）。
  2. 修复碰撞盒与质心 180° X/Z 镜像，使其与 `-Z` 前的渲染网格重合；在 `TrafficIntegrationTest` 增加「碰撞盒世界中心与渲染车体 AABB 中心误差 `< 0.1 m`」断言。
  3. 建壳交互域扩展为「玩家 + 所有活跃事故车」并集，建壳半径加相对速度余量 `ShellEnterRadius + MathF.Min(40f, playerSpeed * 0.8f)`。
  4. 事故车位移超过 `32 m` 时刷新 `PhysicsRegionLease` 覆盖当前区块；`TrafficDirector` 增加 `public override void _ExitTree() => Shutdown();`；传送/切线调用 `WorldChunkManager.ResetTrafficStreaming()`。
  5. 等待红灯（`TrafficBlockReason.Signal`）不累计 `StuckSeconds`；`LaneOccupants` 随车辆跨道实时更新；生成选车按 `TrafficModelInfo.AllowedCount` 加权采样。

### Task 2.3 渲染池共享原型、信号灯修复与核心热路径扩展（F15）

1. **`src/traffic/TrafficRenderPool.cs`**：
   - 按 `VehicleName` 缓存高模/LOD 共享 `ArrayMesh` 与只读 `Material` 原型，每辆车仅实例化轻量 `MeshInstance3D` 复用共享 `Mesh`（零重复建网/零重复材质编译）；修复 `WheelNodeCount` 释放泄漏；仅首次建节点调一次 `DynamicGi.MarkDisabled`。
   - （第二步可选，待原型共享稳定后推进）：中远档按 `(VehicleName, SpatialCell_128m)` 分桶迁移至 `MultiMeshInstance3D`。
2. **`src/traffic/TrafficSignalRenderer.cs`**：
   - `UpdateView(Vector3 cameraPos, float dt)` 使用真实 `dt`，首帧立即建灯不再空等 1 s，并按 `head.StyleIndex` 映射加载 `tr_light.def` 全部样式。
3. **`src/core/traffic/simulation/TrafficWorld.cs` & `TrafficTypes.cs`**：
   - 将 `UpdateIntents` 与 `PublishPoses` 纳入 `ITrafficJobExecutor`；使用脏车道表减少 `O(LaneCount)` 全图清扫；统一 `TrafficSimSettings.Workers` 注释与实现。

---

## Phase 3（P3 驾驶体验补齐 — 可独立分批合入，F16）

1. **视锥与后视镜防弹出**：生成/常规回收前检查主相机与 `VehicleMirrorRig` 视锥，处于视野且 `< FarDistance` 时暂缓生成或回收。
2. **AI 车灯**：在 `PoseSnapshot` 新增紧凑位标志 `TrafficLightFlags`（头灯/刹车灯/左右转向灯），渲染池用共享自发光贴片/着色器参数表现（不逐车挂 `OmniLight3D`）。
3. **前轮转向角**：`PublishPoses` 计算 `WheelAngleRad`，`TrafficWheelVisuals` 近档叠加前轮转向（遵守 `-SteerAngle` 约定）。
4. **AI 车辆音效**：最近 6–8 辆 AI 复用 `AudioWorld` 的 `Vehicles` 池播引擎声，被堵 > 3 s 冷却触发 `aihorn*.ogg`，首撞按冲量播碰撞声。

---

## 2. 回归与门禁命令清单（PowerShell 5.1）

每个 Phase（及 Phase 1 各子任务）完成后，执行以下验证并确认全部退出码为 `0`：

```powershell
$Godot = 'D:\Application\Godot_v4.8-beta1_mono_win64\Godot_v4.8-beta1_mono_win64_console.exe'

# 1. 编译检查
dotnet build "Bus Driver.csproj"
dotnet build tools/BusDriver.Smoke/BusDriver.Smoke.csproj -c Release
dotnet build tools/BusDriver.TrafficBench/BusDriver.TrafficBench.csproj -c Release

# 2. 纯核心无头测试
dotnet run --project tools/BusDriver.Smoke -c Release -- --traffic-graph-audit
dotnet run --project tools/BusDriver.Smoke -c Release -- --traffic-graph-tests
dotnet run --project tools/BusDriver.Smoke -c Release -- --traffic-sim-tests
dotnet run --project tools/BusDriver.Smoke -c Release -- --traffic-recovery-tests
dotnet run --project tools/BusDriver.Smoke -c Release -- --scoring-tests

# 3. 真实图基准（Phase 1 / Phase 2 必跑）
dotnet run --project tools/BusDriver.TrafficBench -c Release -- --realmabench

# 4. 交通 Godot 无头门禁
& $Godot --path . --headless --fixed-fps 60 scenes/dev/TrafficCollisionTest.tscn
& $Godot --path . --headless --fixed-fps 60 scenes/dev/TrafficChunkBridgeTest.tscn
& $Godot --path . --headless --fixed-fps 60 scenes/dev/TrafficAssetTest.tscn
& $Godot --path . --headless --fixed-fps 60 scenes/dev/TrafficGraphTest.tscn
& $Godot --path . --headless --fixed-fps 60 scenes/dev/TrafficPhysicsBridgeTest.tscn
& $Godot --path . --headless --fixed-fps 60 scenes/dev/TrafficPhysicsRealMapTest.tscn
& $Godot --path . --headless --fixed-fps 60 scenes/dev/TrafficIntegrationTest.tscn

# 5. 既有核心系统防回归
& $Godot --path . --headless --fixed-fps 60 scenes/dev/VehicleDynamicsTest.tscn
& $Godot --path . --headless --fixed-fps 60 scenes/dev/VehicleSystemsTest.tscn

$env:BUSDRIVER_MAP_STREAM_TEST = '1'; $env:BUSDRIVER_TRAFFIC = '1'; $env:BUSDRIVER_TRAFFIC_MAX = '40'
& $Godot --path . --headless --fixed-fps 60 scenes/dev/MapDriveTest.tscn
Remove-Item Env:BUSDRIVER_MAP_STREAM_TEST, Env:BUSDRIVER_TRAFFIC, Env:BUSDRIVER_TRAFFIC_MAX -ErrorAction SilentlyContinue

$env:BUSDRIVER_ROUTE_SELFTEST = '1'
& $Godot --path . --headless --fixed-fps 60 scenes/dev/RouteDriveTest.tscn
Remove-Item Env:BUSDRIVER_ROUTE_SELFTEST -ErrorAction SilentlyContinue
```
