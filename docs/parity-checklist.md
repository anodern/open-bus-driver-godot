# Bus Driver (Godot) 对等验收清单

> 用于验证 Godot 重制版与 **Bus Driver (2007) 原版** 的玩法一致性。  
> 画面默认 Modern PBR；Classic 模式与镜头位置需单独勾选。  
> 配合原版存档/录像使用时，在「证据」列填写文件名或链接。

**实现 vs 验收：** 下列 ☐ 表示尚未完成该项验收，不等于未实现。☑ 的证据可能是实现自检、自动回归或原版对照，具体以「证据」和「备注」列为准；实现自检通过不代表已经完成原版对照。M0 项（VFS、smoke）与 M1 部分项（分块加载、道路碰撞、Building）代码已就绪，见 `roadmap.md` §2。

**状态快照（2026-11-26，按代码与回归重新核对）：** 逐行统计共 **135 项，26 项 ☑**：M0 0/7、M1 1/25、**M2 13/26**、M3 0/21、**M4 9/24**、M5 0/16、**M6 3/16**。M2 已勾项为 01/02/05/11/12/14/20/21/22/24/40/42/43；M4-10…18 已勾；M6-01…03 已勾。实现状态：M0 基础设施完成；M1 地图可视且支持范围流加载，仍需接缝/画面对照；M2 模拟驾驶、车辆功能与仪表已实现（2026-11-26 复跑动力学 14/14、车辆功能 65/65）；M3 任务数据层与运行时垂直切片可用（`MissionDataTests` 226、`RouteSessionTests` 91、`RouteDriveTest` PASS），验收项全未勾；M4 主流程 UI 闭环已落地；M6 控制台/高分存档/编辑器首批已落地。☑ 只表示有实现自检/自动回归，原版对照仍以证据列为准。

**历史快照（2026-10-21）**：当时 135 项、14 项 ☑（M1 1、M2 13）；M3 任务数据层 103 项测试、`src/game/`/`src/ui/` 尚未开始。该计数已被上方 2026-11-26 核对取代。

**状态补充（2026-11-11）**：UI M0–M5 已实施并提交（`src/ui/`、`src/audio/`、`src/core/i18n/`，主场景改为 `scenes/ui/UiRoot.tscn`），`RouteDriveTest.tscn` 的运行时垂直切片可用、AI 交通与正式 HUD/结算已接入；道路/护栏/地形/Building 的生成逻辑另立 **Phase 1.5 原版用例对照**（2026-11-11，[original-map-parity-plan.md](original-map-parity-plan.md)）：M1-10/11/13/20/21/30 的原版对等证据必须来自该流程的用例 ID/日期，不能以实现自检代替。

**图例：** ☐ 未测 · ☑ 通过 · ☐✗ 失败 · ➖ 不适用

---

## 使用说明

1. 每个 **里程碑（M0–M6）** 有独立区块；Phase 结束时勾选对应项。
2. 「证据」列：填写测试日期、地图/任务名、原版对比录像名、Godot 遥测 JSON 等。
3. 失败项在「备注」记录偏差描述与 issue 编号。
4. 增强功能（PBR、操控曲线等）在 **Classic / 原版模式** 下不应影响玩法项结果。

---

## M0 — 工程就绪（Phase 0）

| # | 检查项 | 状态 | 证据 | 备注 |
|---|--------|------|------|------|
| M0-01 | 游戏目录放置 `base/` 后零配置启动 | ☐ | | |
| M0-02 | `def/world/prefab.def` 可读取 | ☐ | | |
| M0-03 | VFS 统一入口，无硬编码绝对路径 | ☐ | | |
| M0-04 | `FsSmokeTest` 场景通过 | ☐ | | |
| M0-05 | Headless smoke（`FsSmokeRunner`）通过 | ☐ | | |
| M0-06 | `CompositeFs` 支持 mod 覆盖（路径级） | ☐ | | |
| M0-07 | `BUS_DRIVER_BASE` 仍可覆盖自动发现 | ☐ | | |

---

## M1 — 世界可视（Phase 1）

> **2026-11-11 追加（Phase 1.5）**：M1-10/11/13/20/21/30 的“与原版一致”验收改为**原版用例对照**流程——原版编辑器导出最小地图（`.mbd`）+ 同机位俯视/透视基准截图 → Godot 同图加载生成并 dump 几何指标 → 按 [original-map-parity-plan.md](original-map-parity-plan.md) §6 容差判定。证据列填写用例 ID（R1–R9 / T1–T5 / B1–B7）与对照日期；合成 fixture 与现有 `--terrain-tests`/`--terrain-audit` 只作回归，不作原版对等证据。

### 1.1 地图加载

| # | 检查项 | 状态 | 证据 | 备注 |
|---|--------|------|------|------|
| M1-01 | `bus1.mbd` 全量 Origin 加载（无 300 上限） | ☐ | | |
| M1-02 | 其他地图抽测（至少 2 张）全量加载 | ☐ | | 地图名： |
| M1-03 | Origin 统计与原版一致（数量 by type） | ☐ | | |
| M1-04 | 分块加载不卡顿（可配置帧预算） | ☐ | | |

### 1.2 道路与地形

| # | 检查项 | 状态 | 证据 | 备注 |
|---|--------|------|------|------|
| M1-10 | 道路条带网格无大面积裂缝 | ◐ | 无头检查 856 组相邻（含 Prefab 邻居）共有剖面行连续；保留有意的基点及行数覆盖关系。**R5 原版捕获（2026-12-01）**：1 车道 look0 → 4 车道带中央带 look2 的两段 CityRoad 在 x=0 直接相接，`road_mesh`/`side`/`sidewalkL/R`/`center`/`terrainL/R` 逐顶点 **0.0000 m**，`roadOffset` 0↔2.25 之间原版**没有**额外过渡列（与我们一致）；仅剩路面 z=0 中点、中央带 ±1.25 内边等拓扑/UV 分裂顶点 | 见 docs/terrain-parity-validation.md；原版用例见 [original-map-parity-plan.md](original-map-parity-plan.md)、[parity-cases/README.md](parity-cases/README.md) |
| M1-11 | 路肩/人行道剖面正确 | ☐ | 行数=terrQuad；后向过渡 16/8/4 列（高度 smoothstep、横向线性）；噪声 1.5/0.85/0 且从第 2 条显式行起。**原版对等待 Phase 1.5（T1/T2/T3）** | 仍需原版画面对照；噪声表八度/值域未坐实 |
| M1-12 | 中央隔离带正确显示 | ☐ | | |
| M1-13 | 护栏沿曲线变形正确（5m/15m 段） | ◐ | **R8 原版捕获已对上（2026-11-30）**：`start/center/end` 跨段分配 + 件内"按段两端道路列线性插值"（位置 lerp、方向 lerp 不归一化、railOffset 沿未归一化 right、up 归一化），R8_1–R8_4 全部护栏顶点 0.0000 m。未覆盖：5 m 件与坡道路段（无捕获） | 证据 = `recon/parity/cases/R8/`（本地） |
| M1-14 | 道路具备物理碰撞体 | ☐ | | |
| M1-15 | 车辆可在路面上行驶不穿透 | ☐ | | |
| M1-16 | 道路/路口植被（模型/密度/雪区/假阴影） | ☑ | 规范：[vegetation-generation.md](vegetation-generation.md)；实现自检 `VegetationAudit` PASS（14,575 实例 / 2,166 组 / 8,478 阴影带）；校准开关 `BUSDRIVER_VEG_PATTERN_FILE`（原版 625 点表 14,496 vs 重建 14,575，差 0.5%） | 抽测：城市花园 / hw 乡道 / 东侧雪区；**与原版逐点对照仍未做**（勾选基于实现自检） |

### 1.3 Prefab / PDD

| # | 检查项 | 状态 | 证据 | 备注 |
|---|--------|------|------|------|
| M1-20 | Prefab 路口几何生成（非空节点） | ☐ | | PrefabMeshBuilder PDD 程序化路面；原版对等待 Phase 1.5（T4/T5） |
| M1-21 | 路口与道路段衔接无高度跳变 | ☐ | | 端点 profile 混合已移除（`JunctionTerrainAligner` 为死代码，勿引用）；原版对等待 Phase 1.5（T3/T4/T5） |
| M1-22 | 复杂路口抽测（至少 3 处） | ☐ | | |

### 1.4 模型与场景物体

| # | 检查项 | 状态 | 证据 | 备注 |
|---|--------|------|------|------|
| M1-30 | Building 实例化 | ◐ | **B3（legacy 复合楼）三种变体已对上（2026-12-01）**：`adds[i]` 是每件的 `base/top/acc` 选择（acc 1-based/0=无），每栋按 `models[]` 槽位切等长件、整体拉伸（深/高 1:1、共用 Z 框）；`B3_flagonly`（只置 `flag bit0`）3805/3805 与 `B3_noacc` 的 3964 顶点全部 0.0000 m，`B3` 带附件版仅 24 个 `acc1` 接缝顶点 ≤5.5 cm；**`flag bit0` 本身隐藏附件**已证（5211→3805） | 证据 = `recon/parity/cases/B3/`（本地）；规则见 `docs/building-generation.md`。未覆盖：分段/center-only 连续楼（B1/B2）、`adds=0` 回退、`seed`/`float1` |
| M1-31 | BusStop 标记生成 | ☐ | | |
| M1-32 | Mover 运动物体 | ☐ | | |
| M1-33 | AnimatedModel 播放 | ☐ | | |
| M1-34 | 静态 Model 位置/旋转与原版一致 | ☐ | | 抽测点数： |
| M1-35 | City 区域注册（供任务使用） | ☐ | | |

### 1.5 材质与光照

| # | 检查项 | 状态 | 证据 | 备注 |
|---|--------|------|------|------|
| M1-40 | Modern：PBR 材质正确显示 | ☐ | | |
| M1-41 | Classic：贴近原版简单光照 | ☐ | | |
| M1-42 | 透明/镂空材质（栏杆等）正确 | ☐ | | |
| M1-43 | 昼夜：`sun_idx` 驱动光照变化 | ☐ | | 已实现加载时按任务应用（airport1 sun13/sky0）与按站切换（`RouteDriveTestScene.ApplyStopEnvironment`，`long1` stop#2 实测 sun/sky=8）；站牌材质联动未做，故未勾 |
| M1-44 | 天空：`sky_idx` 正确 | ☐ | | 同上：加载时应用 sky0；按站切换与视觉对照未做 |

---

## M2 — 可驾驶（Phase 2）

> **2026-10-20 说明**：按用户明确要求，驾驶层改为 **Simulation-first（更真实/更模拟化）**，不再以原版糟糕的
> 驾驶手感为对等目标；M2-10 / M2-44 与原版对等目标冲突，保持 ☐ 并在备注记录偏差。新增的驾驶系统与无头
> 验收（`VehicleDynamicsTest` T1–T14、`VehicleSystemsTest` 89 项（2026-11-29，含 S9 后视镜 24 项）；设 `BUSDRIVER_DOOR_ANIM_SII` 追加 S6 门动画 14 项共 103 项，S6 合跑为车辆侧实跑、验证侧待复跑）见 [driving-simulation.md](driving-simulation.md)。

### 2.1 车辆加载

| # | 检查项 | 状态 | 证据 | 备注 |
|---|--------|------|------|------|
| M2-01 | SII `driveable_vehicle_data` 加载车身 PMG | ☑ | 2026-10-20 MapDriveTest headless：remark1 PMG 9 组/15 mesh、材质 0 missing、PMA 3 条绑定 | 车型：remark1 |
| M2-02 | PMC 碰撞体应用 | ☑ | MapDriveTest headless：PMC 碰撞加载、车轮/车身分离 | |
| M2-03 | 车轮视觉与逻辑轮对齐 | ☐ | | PMG locator 对齐日志已有，未逐车型目视验收 |
| M2-04 | 至少 3 款不同车型加载成功 | ☐ | | 待用 3 个 driveable SII 跑 VehicleLoadTest |
| M2-05 | 车辆静平衡生成高度合理 | ☑ | 2026-10-20 VehicleDynamicsTest T1：位移 0.059 m / 倾角 0.49°；MapDriveTest 生成 Y=0.23 | 修复了 CityBus2Axle 车高几何 bug |

### 2.2 物理手感

| # | 检查项 | 状态 | 证据 | 备注 |
|---|--------|------|------|------|
| M2-10 | 加速/换挡与原版主观一致 | ☐ | | **用户要求模拟优先，不追求与原版一致**；模拟数据 T2 0–50 km/h **11.67 s/1 次升挡**（2026-11-26 验证基线） |
| M2-11 | 制动距离合理 | ☑ | T3：50→0 km/h 16.59 m（2026-11-26 基线；≈0.59 g），ABS 触发 | 干沥青、13.5 t 代码预设 |
| M2-12 | 转向半径合理 | ☑ | T4：30 km/h steer 0.4 → 半径≈23.5 m、四轮接地、roll 2.62° | Ackermann 内外轮已启用 |
| M2-13 | 上坡/下坡不异常弹飞 | ☐ | | 仅平地验证（VehicleTestWorld 有坡道但未做断言） |
| M2-14 | 发动机转速与档位显示正确 | ☑ | VehicleSystemsTest S5（gear/rpm/maxRpm 合理）+ MapDriveTest 仪表截图 | |

### 2.3 车辆功能

| # | 检查项 | 状态 | 证据 | 备注 |
|---|--------|------|------|------|
| M2-20 | 车门开关 | ☑ | VehicleSystemsTest S1：行驶中拒绝开门、停稳+驻车可开/关、开门油门清零且不能起步 | PMA `door_open/close` 有则驱动动画，无则 1 s 计时 |
| M2-21 | 前/后灯光 | ☑ | VehicleSystemsTest S3/S4：大灯三档、转向灯/双闪、刹车灯；MapDriveTest 白天截图 | 夜间灯位沿用 `VehicleLights`（此前夜景已验证） |
| M2-22 | 雨刷（如有） | ☑ | VehicleSystemsTest S2：四档循环 + SpeedFactor/StatusLine | PMA `wipers` 有则驱动动画 |
| M2-23 | 后视镜可视 | ☐ | | 已落地：`VehicleMirrorRig`（双 SubViewport ghud PIP、层 8），**默认关闭且为会话级 cvar**（`g_show_mirrors=0`：不读旧 `config.cfg`、不写盘；**F9 只改内存**不落盘，旧 F9 写入值自动失效；`base/autoexec.cfg` 的 `exec /home/config.cfg` 回放被跳过）；可见性优先级 **F9 覆盖 > 双闪/左右转向灯 > 关**（左灯只开左镜、右灯只开右镜、双闪两镜；单侧 `Always`、双侧 `Alternate`、全关 `Disabled`＝0 渲染）；镜内专用 `Environment`（关 SDFGI/SSAO/SSIL/SSR/glow/雾/体积雾、反射 Disabled、`Far=300`），行驶 1080p Alternate +0.23/+0.12 ms、Full +0.42/+0.50 ms（旧实现 +0.72/+0.56、+1.50/+1.56）；`VehicleSystemsTest` S9 24 项 PASS（总数 89，带 S6 时 103）；截图 `recon/mirror-hud/mirror-slim-default-1920x1080.png`、`mirror-slim-left-1920x1080.png`、`mirror-slim-both-1920x1080.png`。未勾原因：`ghud.sii` 水平翻转规则仍 APPROX、无真实反射/镜面几何，需人工目视对等验收 |
| M2-24 | 仪表盘信息正确 | ☑ | VehicleSystemsTest S5（速度/门/灯光/雨刷/HUD 一致）+ 1600×900 截图（速度/转速/挡位/气压/缓速器/警示灯） | `VehicleDashboardHud` |

### 2.4 相机

| # | 检查项 | 状态 | 证据 | 备注 |
|---|--------|------|------|------|
| M2-30 | 驾驶舱相机位置/FOV 与原版一致 | ☐ | | |
| M2-31 | 跟车相机 | ☐ | | 可用（MapDriveTest 默认）但未与原版叠比 |
| M2-32 | 轨道/环视相机 | ☐ | | |
| M2-33 | 保险杠相机 | ☐ | | |
| M2-34 | 站点相机（`bus_stop_camera`）预留可用 | ☐ | | |
| M2-35 | 相机切换快捷键与原版一致 | ☐ | | 1–7、0 |

### 2.5 输入

| # | 检查项 | 状态 | 证据 | 备注 |
|---|--------|------|------|------|
| M2-40 | 键盘驾驶完整可用 | ☑ | 动作映射齐全；2026-10-20 修复转向符号反转；键盘 ETS 模拟转向/油门/刹车/换挡/手刹 | 待人工手感试驾确认 |
| M2-41 | 手柄驾驶可用 | ☐ | | InputMap 已加左摇杆/扳机/按钮映射与模拟转向，未接实物手柄验收 |
| M2-42 | `IVehicleInputSource` 可切换 | ☑ | `IVehicleInputSource` + `GodotVehicleInputSource`/`ScriptedInputSource`/`WheelInputSource`；无头测试用 Scripted 驱动同一物理 | |
| M2-43 | 方向盘接口已预留（配置项存在） | ☑ | `WheelInputSource`（角度→归一化转向、踏板、FFB 扭矩回填，`SteerWheelRangeDegrees` 可配） | 设备后端未接 |
| M2-44 | Enhanced 操控曲线可开关且不影响 Classic | ☐ | | **Simulation-first 默认，未做 Classic 手感开关**（用户明确要求模拟化优先）；偏差记录于 driving-simulation.md §11 |

---

## M3 — 单任务可玩（Phase 3 垂直切片）

> 垂直切片：各 1 条公交线 + 1 条监狱线。任务名填写在证据列。

### 3.1 任务流程（公交线）

| # | 检查项 | 状态 | 证据 | 备注 |
|---|--------|------|------|------|
| M3-01 | 任务选择与加载 | ☐ | | 任务： |
| M3-02 | 指定车辆生成 | ☐ | | |
| M3-03 | 任务简报/倒计时开始 | ☐ | | |
| M3-04 | 路线指引/下一站点提示 | ☐ | | |
| M3-05 | 到达站点触发停靠事件 | ☐ | | |
| M3-06 | 停靠判定（位置+速度）与原版一致 | ☐ | | |
| M3-07 | 上车乘客数量符合 `entering_passengers` | ☐ | | |
| M3-08 | 下车乘客数量符合 `max_leaving_passengers` | ☐ | | |
| M3-09 | 站点停靠时间计入评分 | ☐ | | S0（2026-11-12）：到站 `0x05/0x06` 已入账本；停靠时长本身仍未计入评分 |
| M3-10 | 行驶时间/准点规则正确 | ☐ | | |
| M3-11 | 违规罚分（冲站、撞车等）与原版一致 | ☐ | | S0：23 事件规则目录与监狱白名单已就绪；S1（2026-11-12）：错误站 `0x00`（每站计数 ×`−100`）、碰撞 `0x0C`（5 s 锁定）、信号违规 `0x0E`（`−200`：`TrafficRuleTracker` 路口 approach 越线 + `TrafficSignalController.GetGroupState` 相位）与遵守 `0x0F`（`+30`）均已接入并有断言；`0x03`（2026-11-14 按 `FUN_004f7290` 实现为撞击累积器，能量标定项目定义）已接入；2026-11-27 收口：冲站/容量遗留 `0x01`、信号 approach `0x07/0x09` 已接线（触发项目定义、分值 observed），`0x0B` 仍为 inference 未接线 |
| M3-12 | 任务完成评分界面 | ☐ | | S0：结算面板/HUD 最终分显示已修复（统一用 `FinalScore`）；S1：HUD/结算对碰撞与误停给出提示；S2（2026-11-12）：结算新增 6 行分类明细（碰撞/违规/晚点/误停/里程/时限，12 语言）；S2（2026-11-13）：按原版实机结算截图重排为四行双列 + 总分，落地 `TotalScore = 乘客×50 + 准点×10 + (奖励−罚分)`，存档/榜单/结算用总分，评级按现有证据视为非玩家可见（截图无评级 UI、二进制无渲染点），本仓不显示；S3（2026-11-27）：结算分类明细由 6 行改为 7 行（新增 `ui_debrief_breakdown_skipped`：冲站/容量遗留），`UiResultPreview` 85 checks |
| M3-13 | 分数与原版同任务对比偏差可接受 | ☐ | | 原版分：`schoolbus2` 实机存档 2420（无操作序列）；Godot 分：脚本化自检 220（不可直接比较）。S5（2026-11-12）：事件级对等报告 [`scoring-parity-report.md`](./scoring-parity-report.md) 已列出 23 事件证据与实现状态，逐事件金标比对仍缺原版录像/操作序列；2026-11-13 已获原版结算截图（m02237/m02238），总分公式 2379 = 1000 + 970 + 409 − 0 已坐实并实现；2026-11-14 改用原版进程运行时内存采样直接读取计分计数器（`0x02 −80`、`0x0E −200`、`0x0C −100`、`0x09 +10` 实测），逐事件 id 级金标仍缺，方法与限制见 `scoring-parity-report.md` §10.5 |

### 3.2 任务流程（监狱线）

| # | 检查项 | 状态 | 证据 | 备注 |
|---|--------|------|------|------|
| M3-20 | `prison_mission_ctrl` 加载 | ☐ | | S4（2026-11-12）：`prison1/3/4` 三条真实线路装配通过（13/11/8 站、`vehicle.jail1`、无时刻表），`IsSupported` 已放开监狱线；`prison1` 已在 `RouteDriveTest` 端到端自检 PASS（见 M3-23），真实人工试驾仍未做 |
| M3-21 | 监狱线特有规则生效 | ☐ | | |
| M3-22 | 监狱线站点/上下客逻辑 | ☐ | | |
| M3-23 | 监狱线评分规则 | ☐ | | S0：白名单策略已实现并测试（仅放行 `0x06/0x0A/0x0D/0x10` 与 `>0x15`）；S4（2026-11-12）：监狱线已装配，真实线路上端到端验证策略（错误站/碰撞不扣分、到站 `0x06` `+100`），`ScoringTests` 全事件扫描锁定接受集合 `{0x06,0x0A,0x0D,0x10,0x16}`；`BUSDRIVER_ROUTE_MISSION=prison1` 的 `RouteDriveTest` 端到端自检 PASS（13 站、最终分 1200、信号事件触发但被监狱白名单拒绝）；专属结算行已按反编译证据裁剪（省略乘客行）；2026-11-13 按 `FUN_004e27f0` 证据把到站改为 checkpoint drive-through（进入半径即清点 `0x06`，无停靠/车门/等待），`prison1` 自检 12 个 checkpoint 依次 `+100`、总分 2200；2026-11-14 把 MBD `quest_point_item` 数据装配进 `RouteDefinition`（prison1/3/4 = 63/40/133 节点），`RouteDriveTest` 自检断言 prison1=63/公交线=0；2026-11-14 `0x0A` 监狱偏航罚分已按 `FUN_004e35d0` 静态证据落地（距 waypoint >200 m 计时 10 s 发 −10）；同日按 `FUN_004e3730` 反编译把 waypoint 改为沿 quest 折线推进的 chase 标记（`RouteSession.TickPrisonQuestPath`，速度 ±5 m/s、上限 25），`prison1` 自检总分 2200（传送场景下标记速度衰减、不触发罚分）；同日新增 `PrisonQuestMarker` 可视化信标（跟随 chase 标记，`RouteDriveTest` 断言位置一致，项目定义，不参与计分）；直升机拾取玩法仍未实现，阻塞于原版监狱录像/结算截图（`scoring-parity-report.md` §10.3） |
| M3-24 | 监狱线完整跑通 | ☐ | | |

### 3.3 交通与环境

| # | 检查项 | 状态 | 证据 | 备注 |
|---|--------|------|------|------|
| M3-30 | `NoTraffic` 区域无 AI 车 | ☐ | | |
| M3-31 | 有交通区域 AI 车辆行为合理 | ☐ | | |
| M3-32 | AI 车辆不与玩家任务逻辑冲突 | ☐ | | |

---

## M4 — 全内容（Phase 3 完整 + Phase 4）

### 4.1 全部任务

| # | 检查项 | 状态 | 证据 | 备注 |
|---|--------|------|------|------|
| M4-01 | 所有公交线任务可启动 | ☐ | | 完成数：/总数： |
| M4-02 | 所有监狱线任务可启动 | ☐ | | 完成数：/总数： |
| M4-03 | 各 tier/rank 解锁逻辑（如有） | ☐ | | |
| M4-04 | 时间限制 `time_limit` 正确 | ☐ | | |
| M4-05 | 奖金时间 `bonus_time_limit` 正确 | ☐ | | |

### 4.2 UI 流程

| # | 检查项 | 状态 | 证据 | 备注 |
|---|--------|------|------|------|
| M4-10 | 启动 → 主菜单 | ☑ | 主场景 `scenes/ui/UiRoot.tscn` → `MainMenuScreen`；`UiSmokeTest PASS (112 checks)` | M1 完成（2026-11-10） |
| M4-11 | 主菜单 → 任务选择 | ☑ | 主菜单「开始」→ `MissionSelectScreen`（`ui mission_select`）；`UiSmokeTest PASS (112 checks)`、`UiMissionSelectPreview PASS (41 checks)` | M2 完成（2026-11-10） |
| M4-12 | 任务选择信息（描述、tier、车辆）正确 | ☑ | 卡片绑定 `MissionCatalog.MenuEntries`（tier/rank/描述/时限/车辆/地图/图标，`ui_mission_unsupported` 置灰）；中文截图可读 | M2 完成（2026-11-10） |
| M4-13 | 游戏内 HUD（速度、时间、乘客、下一站） | ☑ | `GameHudView`（ViewModel 驱动）+ `RouteHud` 薄包装；`UiGameHudTest PASS (45 checks)`、`RouteDriveTest PASS` | M3 完成（2026-11-11） |
| M4-14 | 地图叠加 `UiMap` | ☑ | `RouteMapProjection`/`RouteMapOverlay`（`g_show_map`/M 键）；`UiMapPreview PASS (46 checks)` | M3 完成（2026-11-11） |
| M4-15 | 暂停/选项菜单 | ☑ | `PauseMenuOverlay`（Esc/继续/选项/退出）+ M1 `OptionsScreen`；`UiPausePreview PASS (53 checks)`、`UiOptionsPreview PASS (26 checks)` | M3 完成（2026-11-11） |
| M4-16 | 结算 → 高分榜 | ☑ | `ResultOverlay`（`ShowFor`、保存走 `SubmitPlayerName`）+ `HighScoreOverlay`（`FormatRows` 高亮行、`BUSDRIVER_SAVE_DIR`）；`UiResultPreview PASS (85 checks)`、`UiHighScorePreview PASS (44 checks)` | M4 完成（2026-11-11） |
| M4-17 | 返回主菜单无泄漏/崩溃 | ☑ | `ResultOverlay.MainMenuRequested` → `ChangeToMainMenu()`（`SceneChangeOverride` seam 断言）；`UiResultPreview PASS (85 checks)`；主场景 headless exit 0 | M4 完成（2026-11-11）；真实完整驾车→返回主菜单留 M5 手动 QA |
| M4-18 | UI 布局保留原版信息架构 | ☑ | 原版屏幕→移植实现映射：`main_menu.sii`→`MainMenuScreen`（开始/设置/退出/关于+制作人员）、`intro.sii`→`IntroScreen`（背景/brand/fader 跳过）、`mission_selection.sii`→`MissionSelectScreen`（任务卡/等级/排名/时限/车辆/地图，12/页分页）、`ghud.sii`→`GameHudView`（Route/NextStop/Parking/Schedule/Passengers/Doors/Score/Message 八行信息架构）、`options*.sii`→`OptionsScreen`（显示/音频/语言/操控四页）、`loading`→`LoadingScreen`、`pointer/scroll/tooltip` 由 Godot 焦点/滚动替代、`ui_map`→`RouteMapOverlay`、结算/高分榜→`ResultOverlay`/`HighScoreOverlay`；原版 3D portal/UiMap 贴图与 LED 位图字体未移植（记为偏差）。证据：M1–M4 各预览自检 + 截图矩阵（`recon/ui-notes/out/`） | M5 完成（2026-11-11） |
| M4-19 | 主菜单 3D 背景（ui.mbd + 录像 demo + 机位循环） | ☑ | `MenuBackgroundView`（SubViewport 自有 World3D）全量加载 `/map/ui.mbd`；`MenuSceneDirector` 随机场景/车 → 30 Hz 录像速度积分 → 剩余≤`fade_out` 淡出换场；作者机位 `3u²−2u³` lerp/slerp、`use_follow_camera` 用**对应车辆自己的** `camera_behind` 视角（近/远机位按速度插值）；车头朝向 = 录像速度方向（原版前向 −Z 已做 Y-π 换算）；`EnvironmentLighting` 用场景 `sun_idx/sky_idx`。证据：`--menu-bg-tests` 150、`MenuBackgroundTest` 56、`MenuBackgroundUiTest` 8、`UiSmokeTest` 112 不回归；截图 `recon/menu-bg/m5-menu.png`、`fix-follow.png` | AI 交通按决策未做（原版菜单有）；车灯为近似灯面 |

### 4.3 音频

| # | 检查项 | 状态 | 证据 | 备注 |
|---|--------|------|------|------|
| M4-20 | 引擎声随 RPM 变化 | ☐ | | |
| M4-21 | 制动/转向音效 | ☐ | | |
| M4-22 | 乘客上下车音效 | ☐ | | |
| M4-23 | 环境/站点广播（如有） | ☐ | | |
| M4-24 | 3D 定位正确 | ☐ | | |
| M4-25 | 车内外声场切换 | ☐ | | |
| M4-26 | 音量分组可独立调节 | ☐ | | |

### 4.4 稳定性

| # | 检查项 | 状态 | 证据 | 备注 |
|---|--------|------|------|------|
| M4-30 | 连续玩 3 任务无崩溃 | ☐ | | |
| M4-31 | 内存无持续增长（30min） | ☐ | | |
| M4-32 | 加载/卸载地图无资源泄漏 | ☐ | | |

---

## M5 — 增强版与发布（Phase 5–6）

### 5.1 数据包与模组

| # | 检查项 | 状态 | 证据 | 备注 |
|---|--------|------|------|------|
| M5-01 | 仅 `base.scs` 即可运行（无解压目录） | ☐ | | |
| M5-02 | `mods/*.scs` 覆盖加载 | ☐ | | |
| M5-03 | mod 覆盖后资源优先级正确 | ☐ | | |
| M5-04 | 无 mod 时与 `base/` 行为一致 | ☐ | | |

### 5.2 画质模式

| # | 检查项 | 状态 | 证据 | 备注 |
|---|--------|------|------|------|
| M5-10 | Modern PBR 为默认 | ☐ | | |
| M5-11 | Classic 模式可切换 | ☐ | | |
| M5-12 | 切换模式不崩溃、不需重载地图 | ☐ | | |
| M5-13 | 阴影/后处理可配置 | ☐ | | |
| M5-14 | 1080p 中端 PC ≥ 60 FPS（目标地图） | ☐ | | FPS： |

### 5.3 多平台

| # | 检查项 | 状态 | 证据 | 备注 |
|---|--------|------|------|------|
| M5-20 | Windows 导出运行 M4 全流程 | ☐ | | |
| M5-21 | Linux 导出运行（冒烟） | ☐ | | |
| M5-22 | 输入映射各平台一致 | ☐ | | |

### 5.4 开源发布

| # | 检查项 | 状态 | 证据 | 备注 |
|---|--------|------|------|------|
| M5-30 | GPL LICENSE 文件 | ☐ | | |
| M5-31 | THIRD_PARTY.md 第三方许可 | ☐ | | |
| M5-32 | README 安装说明（含 base 自备声明） | ☐ | | |
| M5-33 | 仓库无原版商业资产 | ☐ | | |

---

## M6 — 原版工具与持久化（Phase 7，2026-10-20 追加）

> 对应用户追加需求：地图编辑器 / 反引号调试控制台 / 任务结果存档 / 设置持久化。原版证据与排期见 [roadmap.md](roadmap.md) §2.6 与 Phase 7。

### 6.1 调试控制台

| # | 检查项 | 状态 | 证据 | 备注 |
|---|--------|------|------|------|
| M6-01 | 反引号（`grave`）开关控制台，行为与原版 `ui t console:system_02` 一致 | ☑ | [debug-console.md](debug-console.md) §3/§4；`scenes/dev/DebugConsoleTest.tscn` 自检项 3/4/5/15 | 默认 `g_console=0` 时 toggle 不打开并打印原版 `[ui] (t) console:system_02 could not be created/found`；`g_console=1` 时预创建隐藏、反引号切换、打开锁输入/关闭解锁。偏差：默认绑定由项目输入映射提供，非 `controls.def` 内嵌 |
| M6-02 | 命令系统：`map` / `exec` / `ui t` / `bind_cmd` / `bind_imp` / cvar 读写；未知命令提示与原版一致 | ☑（有偏差） | [debug-console.md](debug-console.md) §5/§7；核心测试 `--console-tests` | 原版 37 条命令全部注册；`exec`/`ui`/`bind_*`/cvar 读写/未知命令文案一致。偏差：`map`/`preview`/`edit`/`g_path` 打印未实现提示（编辑器属 7.3）；`bind_imp`/`imp_alias` 适配命名 impulse；`set`/`s_info` 保持空 stub；`gps`/`sleep`/`wakeup` 不注册 |
| M6-03 | 控制台历史（`/home/.history.sii`）与 `g_minicon`/`g_console` 语义 | ☑ | [debug-console.md](debug-console.md) §3/§4/§7；自检项 10/11/16 | 25 条、丢最旧、不去重、SII `ui::history_storage` 格式往返；`g_minicon` 依赖 `g_console=1`（`g_console=0` 时 minibar 无效，与原版一致）。偏差：写盘时点为退出/`SaveAll()`（原版触发点未取证） |

### 6.2 地图编辑器

> 开发方案：[map-editor-development-plan.md](map-editor-development-plan.md)（2026-10-28，设计）；实现记录：[map-editor-impl.md](map-editor-impl.md)（2026-10-29：E1/E2-lite/E3 已完成并通过自动回归，E4–E6 未开始）。

| # | 检查项 | 状态 | 证据 | 备注 |
|---|--------|------|------|------|
| M6-10 | 打开 `*.mbd`（文件对话框/命令行）并渲染全部 origin 类型 | ☐ | | E3/E4a 可通过 `edit [map]`/场景打开（`ui.mbd` 全图 1547 pins 已跑通）；E4b 默认 `bus1`、默认视距流式（初始 4/485 chunks、335/24162 pins、远移不累计，mover 4700 整条加载 1→1→0→1）。文件对话框与 13 类型全覆盖尚未做 |
| M6-11 | 选择 / 移动 / 新建 / 删除 item 与节点；Item/Node Properties 面板 | ☐ | | E3/E4a 已支持 pin/线框拾取、网格吸附拖动、改起点/改相机、Undo/Redo；**属性窗口已覆盖 Model/Road/Prefab/Signs + E7 五页（BusStop/Mover/MissionModel/City/Building）**（`src/editor/dev/*Checks.cs` 8 个检查器；`MapEditorTest` 843 checks），OK 即时生效无重载；**新建/删除、剪贴板、Import、Gizmo、31 键完整流程未做** |
| M6-12 | 保存 `.mbd` 往返保真（含 40 B 编辑器尾块；原版可再打开） | ☐ | | 2026-10-29：V7 语义反查完成（`cameraY=V7×10250−250`，反汇编 0x501FD0）；E1 尾块读写已落地，`--mbd-editor-tests` 对 13 张可解析图 + `new1.mbd` 逐字节 PASS、A/B 尾块字段断言 PASS、`nj.mbd` 明确拒绝（G-C 原版手工门禁仍待做，样本 `bus1` + `test-default`） |
| M6-13 | 复制/粘贴（`/home/~clpbrd.mbd`）与 Undo/Redo（原版有无待取证） | ☐ | | E2/E3 已实现二进制快照 Undo/Redo（默认 32 步，自检覆盖三级撤销+重做）；剪贴板 `/home/~clpbrd.mbd` 未做 |
| M6-14 | 编辑器私有类型（`Services point`）与 Prefab 兼容检查 | ☐ | | 真实负例：`base/map/nj.mbd`（第三方 mod 地图）引用当前 `prefab.def` 不存在的 prefab #59 → 必须明确拒绝；`Services point` 只显示不新建 |
| M6-15 | Import 语义（外部地图/资产导入）与原版一致 | ☐ | | |
| M6-16 | 快捷键/操作流程与原版对等（`edit_1..edit_31` + `editorhelp.sii`/`editorhelp.esc`） | ☐ | | 内嵌默认绑定实为 31 条（`edit_30`=g、`edit_31`=f3）；`edit_27..31` 功能仍 unknown。E4a 已实现 HUD 底部栏布局（`editorhud.esc` 像素/文案）+ 俯视相机操作（RMB/滚轮/PgUp/PgDn），但完整 31 键与 HUD 皮肤/中文化属 E5 |

### 6.3 任务结果存档

| # | 检查项 | 状态 | 证据 | 备注 |
|---|--------|------|------|------|
| M6-20 | 任务结束写入结果（分数/评级/时间/乘客/违规）到 `/home/save/` | ☐ | | |
| M6-21 | 重启后高分榜、`finished_missions`、tier/rank 解锁保留 | ☐ | | |
| M6-22 | 与原版存档字段/语义对齐（`save_meta_data`/`high_score_data`） | ☐ | | |

### 6.4 设置与持久化

| # | 检查项 | 状态 | 证据 | 备注 |
|---|--------|------|------|------|
| M6-30 | `/home/config.cfg` 读写（图形/音频/输入/玩法 cvar）并在重启后生效 | ☐ | | 实现已落地：`ConsoleSession.SaveConfig`/cvar 读写与 `UiSettings` 转发（`DebugConsoleTest` 16 段往返）；验收（重启后全量生效、图形/输入 cvar 绑定）未做 |
| M6-31 | 按键绑定保存/恢复（game/user bindings） | ☐ | | 实现已落地：`ConsoleBindings.Save/Load`（`/home/controls.def`，`bind_cmd`/`bind_imp`/`unbind_*`）；验收（真实按键重绑 + 重启恢复）未做 |
| M6-32 | 配置缺失/损坏回退默认；版本迁移 | ☐ | | |

---

## 附录 A：垂直切片推荐任务

填写实际用于 M3 验收的任务名：

| 类型 | 推荐任务名（待填） | 地图 | 车辆 |
|------|-------------------|------|------|
| 公交线 | | | |
| 监狱线 | | | |

---

## 附录 B：车型抽测列表

| 车型 SII 路径 | M2 加载 | M2 手感 | M4 任务用过 |
|---------------|---------|---------|-------------|
| | ☐ | ☐ | ☐ |
| | ☐ | ☐ | ☐ |
| | ☐ | ☐ | ☐ |

---

## 附录 C：地图抽测列表

| 地图 (.mbd) | M1 全量 | M1 碰撞 | M4 任务关联 |
|-------------|---------|---------|-------------|
| bus1.mbd | ☐ | ☐ | ☐ |
| | ☐ | ☐ | ☐ |
| | ☐ | ☐ | ☐ |

---

## 附录 D：原版对照资产

| 资产类型 | 文件名/位置 | 对应用途 |
|----------|-------------|----------|
| 原版存档 | | 分数/进度对比 |
| 驾驶录像 | | 镜头/手感对比 |
| 遥测导出 | | 轨迹/速度对比 |
| 原版地图用例（`.mbd`） | `recon/parity/cases/<id>/map/`（不入库；manifest 入 `docs/parity-cases/`） | Phase 1.5 道路/护栏/地形/Building 生成对照 |
| 原版同机位截图 | `recon/parity/cases/<id>/original/`（不入库） | 俯视/透视基准，见 [original-map-parity-plan.md](original-map-parity-plan.md) §2B |
| Godot 对照截图 + 几何指标 | `recon/parity/cases/<id>/godot/`（截图不入库；metrics 摘要可写 `diff.md`） | 同机位对照与容差判定 |
| Ninja Ripper 网格（可选） | `recon/parity/cases/<id>/original/*.obj`（不入库） | 顶点级几何真值 |

---

## 变更记录

| 日期 | 变更 |
|------|------|
| 2026-11-26 | **按代码与回归重新核对**：状态快照改为 26 项 ☑（M1 1、M2 13、M4 9、M6 3，原 14 项为滞后计数）；M2 证据更新为动力学 14/14、车辆功能 65（S6 合计 79 未取证）、T2 11.67 s、T3 16.59 m；M3-20 与 M3-23 矛盾改为「`prison1` 端到端 PASS、人工试驾未做」；M4 自检数改为 UiSmoke 112 / GameHud 45 / Result 84；M6-01…03 统一 ☑，M6-11 补 Road/Prefab/Signs + E7 五页与 843 checks，M6-30/31 注明实现已落地仅验未做；M1-21 标注 `JunctionTerrainAligner` 死代码、M1-43/44 补「加载时应用、按站切换未实现」。 |
| 2026-11-11 | **新增 Phase 1.5 原版用例对照口径**（用户反馈：道路含 railing/terrain 与 Building 生成仍与原版有差异）：M1-10/11/13/20/21/30 的原版对等证据改为原版导出用例 + 同机位基准 + 几何 JSON 容差判定，证据列填用例 ID 与日期，见 [original-map-parity-plan.md](original-map-parity-plan.md)；附录 D 增加原版 `.mbd`/同机位截图/Godot metrics/Ninja Ripper 资产条目。补充 2026-11-11 状态说明：UI M0–M5 已实施、运行时线路切片可用，但上方 2026-10-21 快照计数未重审，未新增勾选。 |
| 2026-06-22 | 初版 |
| 2026-06-28 | 补充「实现 vs 验收」说明；与 `roadmap.md` §2 对齐 |
| 2026-10-20 | 增加状态快照（119 项仅 1 项 ☑）；M1-16 备注补充原版点表校准数据与"逐点对照未做"口径；里程碑状态与 `roadmap.md` §1.2 / §2 同步 |
| 2026-10-20 | 新增 **M6 — 原版工具与持久化**（调试控制台 / 地图编辑器 / 任务结果存档 / 设置持久化，共 16 项，对应 Phase 7）；状态快照总数 119→135；原版证据见 `roadmap.md` §2.6 |
| 2026-10-21 | 按实际表格校正汇总：M2 为 **13/26**，合计 **14/135**；补充已实现/自动回归/原版对照的证据口径。复跑核心 smoke、动力学 8/8、车辆功能 40/40（S6 时 53/53）与地图范围流加载自检；未新增勾选，退出资源诊断待查。 |
| 2026-10-21 | **反馈修复**：A/D 转向方向（`-SteerAngle`，T4 负 yaw 验证）、车门 PMA 开关动画（骨骼表 + 不自播放 + 保持末帧，S6 13 项）、调试模式车门无联锁（S7 9 项）；车辆功能回归默认 40 项、含 S6 53 项；M3 任务数据层 `src/core/game/` + `MissionDataTests` 103 项落地。 |



