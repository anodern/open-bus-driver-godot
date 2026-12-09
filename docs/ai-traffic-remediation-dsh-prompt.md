# dsh 提示词：AI 交通系统分阶段修复与重构

以下提示词可直接交给 `dsh` 执行，配套方案文档为 `docs/ai-traffic-remediation-plan.md`。
**推荐按批次派发**（先跑「批次 A：Phase 0」，验收后再跑「批次 B：Phase 1」，最后跑「批次 C：Phase 2」；如需一次连续推进也可使用文末的「全量顺序推进提示词」）。

---

## 批次 A：执行 Phase 0（P0 止血修复，推荐先跑）

```text
请在当前 Godot 公交驾驶项目中落实 docs/ai-traffic-remediation-plan.md 中的 Phase 0（Task 0.1–0.4）。先阅读 AGENTS.md、docs/ai-traffic-status.md、docs/ai-traffic-remediation-plan.md 及相关源码；以工作区现状为准，保留已有未提交修改和 .uid。使用 .NET 10，src/core 严禁引用 Godot，所有游戏数据必须走 GamePaths.Vfs；PowerShell 5.1 不使用 &&/||，Godot 必须使用 AGENTS.md 指定的 4.8 .NET console 可执行文件。

本批次严格限定在 Phase 0 范围（暂不改动路口双 ID 模型与物理层定义）：
1. Task 0.1（事故车恢复止血）：
   - TrafficRecoveryPlanner 保留并沿弧长插值 Y（严禁硬编码 y=0f）；扩大节点池并在 TryAccept 仅当 AddNode>=0 时才更新 bestGoalNode/bestGoalCost；补齐 f>=bestGoalCost 早退、过期堆节点跳过、起点倒车免换挡惩罚、可选障碍回调 isPoseBlocked、以及精确弧长 SampleAt。
   - TrafficPhysicsShell/TrafficPhysicsBridge 新增 TryReenterPhysicsOwned；TrafficDirector.AbortRecovery 切回物理接管态并清零速度，杜绝零重力 2 m/s 雕像死锁；ExecuteRecovery 地面探测基于插值 Y；翻车/长期阻塞在 RecoverGiveUpDespawnSeconds 后触发兜底回收（移出 RecoverAttempts>=3 分支之外）；修复 RejoinPending 缓冲满/被拒永久卡死，并限单帧最多 1 辆车规划。
   - TrafficWorld.BuildOccupancy 跳过 Incident 车（消除撞前冻结位置的幽灵路障）；TrafficWorld.Rejoin 校验 NaN/Infinity、拒绝路口内部 lane、拒绝与现有 Active 车重叠或间距不足的请求。
2. Task 0.2（路口许可隔帧撤销）：
   - JunctionArbiter 增加 _holderEntered 状态；刚获批且仍在入口逼近（未越线、意向未变、距路口 <= JunctionRequestDistance+2m、非红灯）的 holder 保留许可，进入后再清空才释放，消除每 2 tick 撤销-刹车抖动。
3. Task 0.3（Stage F 安全裁剪与障碍遮蔽）：
   - TrafficWorld.TryLimitDistance 起点改为 FrontLane/FrontS（而非 CandLane/CandFrontS）；CommitCandidates 按提交前 FrontLane/FrontS 降序分桶提交；用 LaneOccupancy 查 s 之后最近障碍取代单标量 _obstacleLimit[lane]；顺手修复 ComputeBarrier 的 stopLine >= s-0.1f 边界与 IntegrateMotion 撞障余速。
4. Task 0.4（Director 传参与贴地覆盖）：
   - TrafficDirector.cs L1404/L1487 修正 TryGetFrame(lane, s, out _, out Vec3 spawnForward)；AcquireShell 成功当 tick 跳过同 tick 的 TryApplyPoseCommand。

实现约束与验收：
- 为上述每项补齐对应单元测试与场景断言（高海拔 y=76.2m 恢复、节点池溢出、AbortRecovery 恢复物理接管、翻车回收、进路口不隔帧撤销、Stage F 跨道及双障碍不穿透、Rejoin 拒绝非法/重叠）。
- 按方案第 2 节跑通全部编译检查、Smoke --traffic-* 与 --scoring-tests，以及全部交通与既有核心 Godot 无头场景回归。
- 不要弱化或删除既有断言；不要把未实现项写成已完成。完成后汇报修改文件、新增测试、运行命令与实测结果，以及任何剩余阻塞。
```

---

## 批次 B：执行 Phase 1（P1 核心结构重构，Phase 0 通过后再跑）

```text
请在当前 Godot 公交驾驶项目中落实 docs/ai-traffic-remediation-plan.md 中的 Phase 1（Task 1.1–1.5）。先阅读 AGENTS.md、docs/ai-traffic-remediation-plan.md 与工作区最新代码；保留已有未提交修改和 .uid，严守 src/core 无 Godot、VFS 读取、.NET 10 及 Godot 4.8 .NET console 约束。

按 1.1 → 1.2 → 1.3 → 1.4 → 1.5 顺序逐项实施，每项完成即跑核心与对应场景验证再进下一项：
1. Task 1.1（物理路口 ID 与信号端口 ID 解耦）：
   - Lane/SourceLane/LaneTable 拆分 JunctionId（物理路口 prefab originIndex 级，消除全部 130 处 AmbiguousInteriorJunctions）与 SignalPortId（端口 (originIndex, pddNode) 级，供 TrafficSignalPlan/TrafficSignalController 控灯）。
   - JunctionConflicts 改为物理路口级冲突矩阵，并将 LanesConflict 升级为对称线段-线段距离/相交检测；JunctionArbiter 按物理路口仲裁、按 SignalPortId 查灯，同入口同向跟车豁免但跨端口/对向左转/清场残留严格互斥；HasExitRoom 追踪至真正离开物理路口的出口路并扣减同 tick 并发放行预留长度；_unknownOccupant 纳入路口内 Obstacle。修复 TrafficSignalController 浮点边界 activeGroup clamp。
2. Task 1.2（30 Hz 模拟 ↔ 60 Hz 物理壳同步）：
   - TrafficDirector._Process 限制单帧最多 4 步并在超限时截断 _accumulator；TrafficPhysicsShell 在 60 Hz _IntegrateForces 内基于 Prev->Target 区间平滑子步插值并写计算好的 AngularVelocity（消除隔步回拉锯齿，严守首次接触立即锁存且不覆盖首次冲量的 P0 契约）；修复 TrafficRenderPool TickInterval 同步、外推死代码与事故车 60/120 Hz 视觉同步。
3. Task 1.3（拆分 StaticProp 物理层）：
   - project.godot 补齐 layer_5="traffic" 与 layer_6="static_prop"；WorldPhysicsLayers 新增 StaticProp=32；将建筑、公交站、路牌迁至 StaticProp，并同步将 StaticProp 加入玩家 VehicleController 车身与 TrafficPhysicsShell 的 CollisionMask（车轮 VehicleGroundMask 保持 Road|Terrain 不变！），TrafficPhysicsBridge 清除查询将 StaticProp 明确判为障碍，确保 KinematicGroundContactLayers/SpawnGroundProbeLayers 纯净只含路面地形。
4. Task 1.4（全链路 Y 轴垂直隔离与障碍速度投影）：
   - ObstacleProjector 增加垂直高度重叠过滤（隔离高架上下层）、逆向速度扫掠、横向切入预测并传递真实纵向速度（不再写死 speed=0f）；TrafficLaneGraph.FindNearestLane 默认开启垂直过滤并消除非线程安全共享写缓冲；TrafficRuleTracker/TrafficLightApproachTracker 拆分水平横向与 |Δy|<=3m。
5. Task 1.5（评分与场景集成修复）：
   - RouteDriveController 撞车评分 0x0C 改为基于 VehicleController 真实接触冲量/碰前相对速度（解决非弹性正撞 Δv≈0 漏判 -100）；TrafficRuleTracker 修复首帧误扣（NaN 初始化 + -_approachRadius 下界）、按端口去重消除多车道双扣，TrafficLightApproachTracker 覆盖 6 车道外侧公交道。
   - RouteDriveTestScene.SwitchVehicle 补齐 SetPlayer 重绑；TrafficDirector.FillObstacles 读取真实玩家尺寸并修正 forward=basis.Z；解耦红绿灯控制器/渲染/评分与 AI 车辆开关（SpawnVehicles=false 仍保留红绿灯）；TrafficMapAttachment 支持 SetPlayer 覆盖相机并复用 WorldChunkManager.LoadedMbd 避免重复解析 MBD。

验收要求：
- 补齐跨端口无信号互斥、同绿灯对向左转互斥、相位切换清场、出口并发容量、StaticProp 锁存与顶棚地面探测、高架垂直隔离、正撞 0x0C 与红绿灯首帧/多车道/6 车道测试。
- 跑通方案第 2 节全量命令（含 TrafficBench --realmabench 与全部 Godot 无头场景回归），汇总实测数字（含 AmbiguousInteriorJunctions=0、跨端口冲突拒绝数等）并更新 docs/ai-traffic-status.md。
```

---

## 批次 C：执行 Phase 2（P2 稳健性与性能升级，Phase 1 通过后再跑）

```text
请在当前 Godot 公交驾驶项目中落实 docs/ai-traffic-remediation-plan.md 中的 Phase 2（Task 2.1–2.3）。先阅读 AGENTS.md、docs/ai-traffic-remediation-plan.md 与工作区最新代码；严守工程约束与既有基线。

按 2.1 → 2.2 → 2.3 推进：
1. Task 2.1（核心边界与图构建修复）：
   - LaneOccupancy：WalkVehicleSpan 接入 PrevLaneHint 并在 depth>=1 置 -1；FindLeader 去除 40 m 截断；SpanBlocked 按 _maxEntryLength 修正早退条件。
   - VehicleStore.RemoveAt 调整顺序消除 MapRemove 触发 RebuildMap 重插已删 ID，修复 _slotGeneration 覆盖；TrafficWorld 补齐 Spawn 前驱检查/同帧占位/独立 AuditOverlaps 缓冲/StaticVehicles 统计修复，并在 UpdateIntents 接入每车 TrafficRng。
   - TrafficGraphBuilder 修复 PropagateForbidden 多跳不动点、Build(mbd, profiles) 使用传入参数、CountOneWayMatches 方向校验、BuildSignalPlans 稀疏组压缩、偏移曲线采样与 connector 继承道路限速；Cache.GetPdd 判空；RoadDefLoader 用 InvariantCulture；清理重复 TrafficGraphSource；补全 Version 哈希与 TrafficGraphAudit 校验。
2. Task 2.2（碰撞壳与生成生命周期）：
   - 取消固定 6.5 m 间距改为动态车长/车宽，且已持壳车绝不跳过 TryApplyPoseCommand（消除隐形墙）；修复碰撞盒与质心 180° X/Z 镜像并加视觉/物理中心对齐断言；交互域扩展为「玩家+事故车」并集+速度余量；事故车位移 >32 m 刷新 PhysicsRegionLease；TrafficDirector 补 _ExitTree 清理并接入 ResetTrafficStreaming；等红灯不累计 StuckSeconds，LaneOccupants 实时迁移，选车按 AllowedCount 加权。
3. Task 2.3（渲染池原型共享与热路径优化）：
   - TrafficRenderPool 先落实按 VehicleName 共享 ArrayMesh 与只读 Material 原型（消除每车重编网/重编材质与 WheelNodeCount 泄漏；先不强行改 MultiMesh，待原型共享稳定测速后再评估）；TrafficSignalRenderer 改用真实 dt、首帧即建灯、按 StyleIndex 选样式；TrafficWorld 将 UpdateIntents/PublishPoses 接入并行执行器并做脏车道清扫。

验收要求：
- 跑通方案第 2 节全量回归与 TrafficBench --realmabench，对比优化前后核心 tick 与渲染耗时，更新 docs/ai-traffic-status.md 并汇报结果。
```

---

## 备选：全量顺序推进提示词（仅当希望 dsh 一次连续执行 Phase 0→Phase 2）

```text
请在当前 Godot 公交驾驶项目中按阶段落实 docs/ai-traffic-remediation-plan.md（范围：Phase 0 → Phase 1 → Phase 2；Phase 3 暂不执行，留待后续确认）。先阅读 AGENTS.md、docs/ai-traffic-status.md、docs/ai-traffic-remediation-plan.md 与相关代码；保留已有未提交修改和 .uid，严守 src/core 无 Godot、GamePaths.Vfs、.NET 10、PowerShell 5.1 及 Godot 4.8 .NET console 约束。

必须严格按 Phase 0 → Phase 1（1.1→1.5）→ Phase 2（2.1→2.3）顺序推进：每完成一个 Phase（及 Phase 1 的每项子任务），立即补充对应测试并执行方案第 2 节的全量回归门禁，确认全部 PASS 后再进入下一阶段；遇到测试失败先定位根因修复，禁止弱化或删除既有断言。若某项因外部阻塞无法完成，停在最近一个全绿 Phase 交付并说明阻塞原因。完成后按 Phase 汇报改动文件、新增测试、运行命令、关键指标对比，并同步更新 docs/ai-traffic-status.md。
```
