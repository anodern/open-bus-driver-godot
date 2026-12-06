# Bus Driver (Godot) 开发路线图

> 个人学习项目 · 计划 GPL 开源  
> 技术栈：Godot 4.8 beta1 + C#（`Godot.NET.Sdk/4.8.0-beta.1`）+ Jolt Physics；主工程与独立无头工具统一为 .NET 10（net10.0），不再维护 .NET 8 兼容。
>
> 更新日期：2026-11-26（按代码与无头/Godot 回归重新核对 §2；2026-10-21 / `ca0337a` 等历史核对记录保留原测试环境）

---

## 1. 项目愿景

在游戏目录放置原版数据包后，无需手工配置即可启动，完成与 **Bus Driver (2007) 原版** 等价的巴士运营玩法（含公交线与监狱线），并在画质与操控上提供现代化增强。

### 1.1 北极星目标

| 维度 | 目标 |
|------|------|
| **数据** | 调试阶段使用解压 `base/` 目录；正式版支持 `base.scs` 单文件挂载 + 模组 `.scs` 覆盖 |
| **玩法** | 任务流程、停靠、上下客、评分、准点规则与原版一致 |
| **画面** | 默认现代化 PBR；原版画风作为可切换选项 |
| **UI** | 保留原版信息架构与布局逻辑，用 Godot Control 现代化呈现 |
| **镜头** | 各视角位置/FOV 与原版一致（数据来自 SII `actor_*_camera`） |
| **音频** | 原版音效为基准，扩展空间混响、音量分层等现代功能 |
| **输入** | 键盘/手柄首发；为方向盘、踏板、H 档等外设预留接口 |
| **平台** | 基于 Godot 多平台导出（Windows 优先验证） |

### 1.2 里程碑验收标准

| 里程碑 | 名称 | 验收标准 | 当前状态（2026-10-21） |
|--------|------|----------|------------------------|
| **M0** | 工程就绪 | VFS 挂载 `base/`；headless 烟雾测试通过 | **代码完成、清单 0/7**：VFS 与核心 smoke 可用，2026-10-21 复跑 exit 0；清单七项仍待逐项记录证据 |
| **M1** | 世界可视 | 指定地图全部 Origin 渲染；无明显空洞；可自由浏览 | **进行中、验收 1/25**：13 类 Origin handler、道路/地形/碰撞/标线、Building、BusStop、Prefab PMD、Mover 与 `.pma` 动画、sign、植被、材质 14 有效族（`MaterialFamily` 15 值含 Unknown，`shaders/materials/` 20 个 `.gdshader`）、天空三档、夜灯均已实现；剩余缺口见 §2.2 / §2.3；道路/护栏/地形/Building 的生成逻辑对照于 2026-11-11 立项（Phase 1.5），见 §2.8 与 [original-map-parity-plan.md](original-map-parity-plan.md) |
| **M2** | 可驾驶 | SII 车辆在真实道路碰撞上行驶；多视角镜头与原版一致 | **功能层大部分完成、清单 13/26**：输入抽象 + Simulation-first 驾驶系统（载荷敏感轮胎/松弛、液力变矩器+自动换挡、气压制动+ABS/ASR/缓速器、转向手感）、车门/雨刷/灯光状态机、仪表 HUD、电动化动力（BEV/混动/VVVF）；2026-11-29 复跑 `VehicleDynamicsTest` 14/14（T1–T14）+ `VehicleSystemsTest` 89 PASS（S9 后视镜 24 项；S6 门动画 14 项合计 103，车辆侧实跑）；按既定要求不以原版驾驶手感为对等目标；剩余：手柄实物验收、相机叠比、上下坡断言（后视镜已落地，见 §2.2）；Classic 手感为已记录偏差，不阻塞首条线路 |
| **M3** | 单任务可玩 | 任选一条公交线：选关 → 发车 → 停靠 → 上下客 → 评分 | **首个公交线垂直切片运行时已实现、验收仍未完成（0/21）**：`src/core/game/` 数据层（42 条路线、`airport1` 5 站、MissionDataTests 232）；引擎无关 `RouteSession` / `ScoreLedger` / `RouteDebriefing`；`src/ui/` 主菜单/选关/Loading/HUD/暂停/地图/结算/高分榜 + `src/game/` `RouteDriveTestScene`/`RouteDriveController` 已接入 `RouteDriveTest.tscn`，`BUSDRIVER_ROUTE_SELFTEST=1` PASS（schoolbus2 总分 2140）；监狱线 `prison1/3/4` 可装配并端到端 PASS。2026-11-27 收口：冲站/容量遗留 `0x01`、信号 approach `0x07/0x09`、上下客演出（6 秒 observed 窗口）、按站 `sun_idx/sky_idx` 切换已补（`long1` stop#2 实测 sun/sky=8），结算明细 7 行；剩余：评级阈值映射（四常量已收 `MissionRating`，语义 unknown）、`0x0B` 触发源、原版金标录像与 21 项逐项验收 |
| **M4** | 全内容 | 全部公交任务 + 监狱线；主菜单到结算完整闭环 | **主流程闭环已实现、验收 9/24（依赖 M3 逐项收口）**：M4-10…18 已勾（启动→主菜单→任务选择→HUD→地图→暂停/选项→结算→高分榜→返回主菜单）；全部任务启动/监狱线全量/3 任务稳定性/30 min 内存未验收 |
| **M5** | 增强版 | PBR/操控/UI/音频增强可切换；不破坏 M4 玩法对等 | **进行中（验收 0/16）**：PBR/天空/夜灯/12 语言/伪本地化已落地；Classic 仅环境变量、无 Options 入口；发布与多平台未开始 |
| **M6** | 原版工具与持久化 | 反引号调试控制台可用；地图可加载/编辑/保存/导入（MBD 往返保真、原版可再打开）；任务结果/高分/进度存档跨重启保留；设置与按键绑定持久化 | **首批已落地、验收 3/16**：控制台 M6-01…03 ✅（37 命令/cvar/历史/补全，`--console-tests` 20 + `DebugConsoleTest` 28）；高分存档写读榜（`--save-tests` 94）；地图编辑器 E1–E7（843 + 81 + 749 checks）；`save_meta_data`/`finished_missions`/剪贴板/Import/31 键/Options 全量绑定未做 |

### 1.3 非目标（现阶段）

- 车辆编辑器（**地图编辑器已于 2026-10-20 移出非目标，排入 Phase 7.3**）
- 联网多人
- OMSI 移植内容
- 像素级复刻原版 UI 贴图（用现代化布局替代）

### 1.4 法律与分发

- 本仓库**不包含** SCS 商业资产；用户自行提供合法获得的 `base` 数据
- 开源协议：**GPL**
- 分发时仅发布引擎代码，不捆绑 `base` / `base.scs`

---

## 2. 现状评估

> **状态快照（2026-11-26，按代码与无头/Godot 回归重新核对；历史 2026-10-21 记录保留在 §2.5）**
>
> - **总体阶段：从 M1/M2 基础能力转入 M3 玩法闭环。** M3 主循环（选关→发车→停靠→上下客→评分→结算→高分榜）已可玩；M4 的 UI/音频基础层与 M6 的调试控制台/存档/编辑器首批能力已提前落地，验收项按 `parity-checklist.md` 逐条补证据。
> - **M0 代码完成、清单 0/7**：`dotnet build` 0 error；默认 smoke 全 PASS（MissionData 226 / RouteSession 91 / Scoring 463 / Save 94 / HashFs 62 等）。
> - **M1 世界管线可用、清单 1/25**：13 类 Origin handler、道路/地形/碰撞/标线、Building、BusStop、Prefab PMD、Mover 与 `.pma` 动画、sign、植被、材质 14 有效族（`MaterialFamily` 15 值含 Unknown，20 个 `.gdshader`）、天空三档、夜灯已实现。缺口：路口实车接缝/坡道验收、行驶帧时、任务光照接线、原版画面对照；PDD 逐车道网格与拓扑未完成；流加载测试退出仍报资源未释放。
> - **M2 功能层大部分完成、清单 13/26**：Simulation-first 驾驶系统、输入抽象、车门联锁/PMA、雨刷/灯光状态机、仪表 HUD、电动化动力（BEV/混动/VVVF）已实现；2026-11-29 复跑动力学 14/14、车辆功能 89/89 PASS（S9 后视镜 24 项，S6 合计 103）；后视镜 `VehicleMirrorRig` 已落地且**默认关闭**（F9 覆盖 > 转向灯按侧 > 关；镜内专用 Environment，只保留 Sky/环境光/Filmic/方向光阴影）。手柄实物验收、相机叠比、上下坡断言仍缺；方向盘仅接口预留。
> - **M3 首个垂直切片运行时已实现、验收 0/21**：`src/core/game/` 数据层（42 条路线、`airport1` 5 站、MissionDataTests 232）+ 引擎无关 `RouteSession`/`ScoreLedger`/`RouteDebriefing`；`src/ui/`（主菜单/选关/Loading/HUD/暂停/地图/结算/高分榜/车辆选择）与 `src/game/` 接入 `RouteDriveTest.tscn`；`BUSDRIVER_ROUTE_SELFTEST=1` PASS（schoolbus2 总分 2140）；监狱线 `prison1/3/4` 可装配并端到端 PASS。2026-11-27 补上冲站/容量遗留 `0x01`、信号 approach `0x07/0x09`、上下客演出（6 秒 observed 窗口，整组人群平移）与按站日照切换；仍缺评级映射（`src/core/game/MissionRating.cs` 四常量，语义 unknown）、`0x0B` 触发源、原版金标与逐项验收。
> - **M4 主流程闭环已落地、验收 9/24**：M4-10…18 已勾；音频总线与 3D 车辆声已接（`src/audio/`），完整音乐/环境层与 3 任务/30 min 稳定性未验收。
> - **M5 部分增强提前落地、验收 0/16**：PBR/天空/夜灯/12 语言 i18n 已实现；Classic 仅环境变量切换；发布与多平台未开始。
> - **M6 首批工具已落地、验收 3/16**：调试控制台（M6-01…03 ✅；`--console-tests` 20 + `DebugConsoleTest` 28）、高分存档写读榜（`--save-tests` 94）、地图编辑器 E1–E7（`MapEditorTest` 843、`--mbd-editor-tests` 81+749）、`config.cfg`/`controls.def` 持久化；`save_meta_data`/`finished_missions`/剪贴板/Import/31 键/Options 全量绑定仍缺。
> - **验收口径**：清单逐行 135 项，当前 **23 项 ☑ + 3 项 ✅**（M1 1、M2 13、M4 9、M6 3）；☑ 只表示有实现自检/自动回归，原版对照以证据列为准，不是游戏整体完成度。
> - **数字口径**：本节与 §2.5 的构建/回归数字来自 2026-11-26 `验证` 基线（构建 0 error；MissionData 226 / RouteSession 91 / Save 94 / Scoring 463；VehicleDynamics 14/14；VehicleSystems 65；RouteDriveTest 66 条 self-test 行；MapEditor 843）。历史 2026-10-21 数字保留在 §2.5 下文并注明版本。
>
> 详见各专题文档与 §2.5「最近工作与验证入口」；驾驶系统细节见 [driving-simulation.md](driving-simulation.md)。

### 2.1 已实现

| 模块 | 路径 | 状态 |
|------|------|------|
| VFS 挂载（目录 / ZIP `.scs` / HashFS v1 / HashFS v2 / mod 覆盖 / ETS2 分层） | `src/core/vfs/`、`GamePaths` | 完整（见 `vfs.md`） |
| Headless / Godot 烟雾测试 | `FsSmokeRunner`、`FsSmokeTest` | 完整 |
| PMD/PMG/PMC/MAT/DDS/TOBJ 解析 | `src/core/fs/` | 完整 |
| SiiNunit（40+ Unit 数据类） | `src/core/fs/SiiNunit.cs` | 解析框架与数据类可用；已拆 `IUnitFactory`（core/Godot 双工厂）支持无头，`Mission.LoadAll()`、`BusLineData/BusLineDataTable.Init()` 已实现并有 `MissionDataTests` 覆盖，见 §2.7 |
| 任务目录与线路数据装配 | `src/core/game/` | 完整（2026-11-29 复跑）：`MissionCatalogLoader` / `RouteAssembler` / `RouteDefinition`；42 条路线目录 0 错误、`airport1` 5 站装配与 `MissionDataTests` 232 项 PASS；运行时首版已实现（`RouteSession` + `src/game/`，见 `vehicle-route-driving-design.md`） |
| MBD 二进制解析 | `src/core/fs/MbdFile.cs` | 完整 |
| 分块流式加载 + Origin Handler（原版共 13 种类型） | `src/world/WorldChunkManager.cs` | 可用（13 个 Handler，含 `0x05 mission_point`；`MapDriveTest` 默认按范围流式加载 512/768 m，全图模式 `BUSDRIVER_MAP_LOAD_ALL=1`；退出资源释放待查，见 §2.5） |
| 道路/路肩/人行道贝塞尔网格 + 护栏件列插值 | `src/roads/RoadMeshGenerator.cs` | 完整（护栏放置已用 R8 原版捕获证实，0.0000 m） |
| 道路/路口植被（`vegetation.def` scheme + 25×25 模板 + billboard） | `VegetationDefLoader`、`VegetationPlanner`、`VegetationRenderer` | 可用（545 生成侧 ≈14.6k 实例；假阴影 overlay；见 `vegetation-generation.md`） |
| 道路标线（`road.def` + atlas UV） | `RoadDefLoader`、`RoadLineUvMapper` | 完整 |
| 道路物理碰撞 | `RoadCollisionBuilder` | 完整（road / terrain 层） |
| 道路附属 sign（显式记录 + 路侧自动行 + 随机街具） | `SignPlacement`、`SignSpawner`、`SignOverlay`、`RoadSideSigns`、`RoadRandomSigns` | 可用（890 显式 + 2332 自动 + 66 随机街具；fall 为刚体；见 `sign-generation.md`） |
| 地图 Model / Prefab 实例化 | `MbdModelSpawner`、`PrefabSpawner` | 完整 |
| Building 沿边生成 | `BuildingSpawner`、`building.def` | 可用（见 `building-generation.md`） |
| BusStop 触发区 | `BusStopZone`、`BusStopOriginHandler` | 可用 |
| 材质 Modern PBR | `MatMaterialFactory`、`MaterialConverter`、`shaders/materials/*.gdshader` | 可用（`MaterialFamily` 15 值 = 14 有效族 + `Unknown`；`shaders/materials/` 20 个 `.gdshader`；`world_pbr.gdshader` 已无引用） |
| 天空三档 `original` / `godot` / `hybrid` | `SkyboxController`、`shaders/sky/` | 可用（默认 hybrid，见 `skybox-status.md`） |
| 夜间路灯、灯晕与灯贴花、车辆大灯 | `NightLighting`、`SignSpawner`、`VehicleLights` | 可用（近似参数，见 `night-lighting-status.md`） |
| 自定义车辆物理 + SII 桥接 | `src/vehicle/` | 成熟（见 `vehicle-physics.md`） |
| SII 整车加载（PMG 视觉 + PMC 碰撞） | `VehicleLoader` | 可用 |
| 多视角相机 + SII 视角 | `src/vehicle/camera/` | 可用 |
| 输入抽象 + 离散驾驶命令 | `src/vehicle/input/` | 完整（`IVehicleInputSource`、键盘+手柄/脚本/方向盘预留、`VehicleCommandState`） |
| 真实驾驶系统（Simulation-first） | `physics/{wheel,powertrain,brakes,aids}` + `config/{TireModel,BrakeSystem,DrivingAids}Preset` | 可用（载荷敏感轮胎+松弛+滚动阻力、液力变矩器+油门相关自动换挡、气压制动+逐轮 ABS/ASR/多挡缓速器；见 `driving-simulation.md`） |
| 车辆功能状态机 | `src/vehicle/systems/` | 完整（车门联锁+PMA、雨刮、大灯/转向灯/双闪/刹车灯/倒车灯） |
| 仪表 HUD | `src/vehicle/ui/` | 可用（速度/转速/挡位/气压/缓速器/ABS/ASR/车门/灯光；MapDriveTest 等已挂载） |
| 后视镜 | `src/vehicle/camera/VehicleMirrorRig.cs` | 可用：双 SubViewport（共享主 World3D→ghud PIP，层 8），**默认关闭且为会话级 cvar**（`g_show_mirrors=0`：不读旧 `config.cfg`、不写盘；**F9 只改内存**不落盘；`base/autoexec.cfg` 的 `exec /home/config.cfg` 回放跳过它）；可见性优先级 F9 覆盖 > 双闪/左右转向灯 > 关（左灯只开左镜、右灯只开右镜、双闪两镜；单侧 `Always`、双侧 `Alternate`、全关 `Disabled` 零成本）；镜内专用 `Environment`（关 SDFGI/SSAO/SSIL/SSR/glow/雾/体积雾、反射 Disabled、`Far=300`），行驶 1080p Alternate +0.23/+0.12 ms、Full +0.42/+0.50 ms；无真实反射/镜面几何，翻转规则 APPROX |
| 无头车辆回归 | `VehicleDynamicsTest` / `VehicleSystemsTest` | **14/14 + 89 PASS**（2026-11-29；`--headless --fixed-fps 60`；S9 后视镜 24 项；S6 门动画 14 项合计 103 为车辆侧实跑） |
| PDD 数据解析；简化程序化路面 | `src/core/fs/PddFile.cs`、`src/world/PrefabMeshBuilder.cs` | PDD 全量解析；几何仅有默认关闭的 7 m 条带 debug 实现 |
| Godot UI 层 | `src/ui/`、`scenes/ui/UiRoot.tscn` | 完整：主菜单/Intro/选关/Loading/HUD/暂停/选项/线路地图/结算/高分榜/车辆选择 + 12 语言与伪本地化；见 `ui-development-plan.md` |
| 音频 | `src/audio/`、`src/core/audio/`、`default_bus_layout.tres` | 可用：`Master`/`Music`/`SFX` 总线、菜单音乐占位、车辆 3D 引擎声（`AudioBusTest` 43 checks）；Mover 声音与完整音乐/环境层未接 |
| 调试控制台 | `src/core/console/`、`src/console/`、`DebugConsole` autoload | 完整：37 条命令 + cvar + 历史/补全/扩展命令；`--console-tests` 20、`DebugConsoleTest` 28 |
| 任务结果存档 / 高分榜 | `src/core/game/MissionSaveStore.cs`、`HighScoreBoard.cs`、`src/game/MissionResultStore.cs` | 可用：6 槽高分表写读、榜单、结算落盘（`--save-tests` 94）；`save_meta_data`/`~index~`/`finished_missions` 未实现 |
| 地图编辑器 | `src/core/editor/`、`src/editor/` | E1–E7 首批：MBD 尾块保真、文档/索引/Undo/原子保存、九类属性页（`MapEditorTest` 843、`--mbd-editor-tests` 81+749）；Import/剪贴板/新建删除/31 键未做 |
| i18n | `src/core/i18n/`、`i18n/` | 完整：CSV 抽取/校验/伪本地化，12 语言；`--i18n-tests` PASS（215 checks），12 语言 0 缺键（2026-11-26 补齐 11 个 V5 HUD 键，合并 `_extra` 后各语言 `ui` 593 键、`zh_cn` 596）；`i18n/_reports/coverage.txt` 仍是旧口径（en_us ui=459），见 §2.3 |
| ETS2 / Scania 车辆链 | `src/loaders/Ets2*`、`ScaniaMaterialFactory` 等 | 可用：ETS2 客车 206 网格 / 239,631 三角形；Scania 51→27 网格 + eut2 分族；见 `ets2-bus-scene.md`、`scs-scania-formats.md` |
| 电动化动力（BEV/混动/VVVF） | `src/vehicle/physics/powertrain/`、`src/core/vehicle/` | 可用：`--powertrain` profile 绑定、BEV/混动 20 项 + VVVF 牵引程序 313 checks；见 `electrified-powertrain-impl.md` |
| 车辆选择窗口 | `src/ui/VehicleSelect/` | 完整：94 checks，38 条目录/筛选/静态预览/运行中换车；见 `vehicle-selection-design-and-development.md` |

### 2.2 部分实现

| 项 | 现状 | 阻塞 |
|----|------|------|
| Prefab / PDD | `PrefabSpawner` 已实例化 `prefab.def` 中的 PMD（路口路面/标线来自模板 PMD，含碰撞） | PDD 仅 7 m 平条带 debug 实现（`BUSDRIVER_PDD_ROADS=1` 默认关）；逐车道/profile 网格与车道拓扑未移植，车道拓扑未接 AI/导航 |
| 道路附属 sign 高级行为 | 模型/文本板/灯贴花/`.pmc` 碰撞/`fall` 刚体/出生睡眠/`short` 剔除/随机街具已实现（`SignPhysicsTest` + `SignIdleAudit` 无头回归，全图 2,898 个 fall 刚体零漂移） | 物理质量与低重心为近似值；随机街具 PRNG 序列与原版不同（同分布）；灯贴花投影盒精确系数未确认；见 `sign-generation.md` §9 |
| Building | 三种生成模式已实现 | 需 `building.def`；`seed`/`adds[]` 未用；`distance` 已用于非相邻链合并（`BuildingSpawner.cs:558`） |
| 原版生成对照（道路/护栏/地形/Building） | 已有生成前数据一致性检查（856 组相邻剖面、117 个 prefab 剖面统计）与目视截图；**缺原版用例、同机位基准与量化指标** | 2026-11-11 立项 Phase 1.5：原版编辑器导出最小用例 → Godot 同图生成对照 → 复原生成逻辑；见 §2.8 / [original-map-parity-plan.md](original-map-parity-plan.md) |
| AnimatedModel | **已实现**：PMG bind 表 + CPU 线性混合蒙皮（每 mesh 一个实例、跨组三角形只画一次）+ `.pma` 逐骨轨道 | frame-0 装配误差 ≤ 3.8e-6 模型单位；修复 mesh AABB 后目视验证（旋翼/吊车/招牌/旗子可见）；详见 `world-pipeline.md` |
| Mover | **已实现**：`MoverDefLoader` + `MoverPath` + 模型/动画装配，沿 MBD 节点路径运动 | Hermite 切线、`BounceAtEnd` 往返、`delay`、`FollowDir` 使模型 -Z 对准行进方向；静止 mover 停首节点；多区块归属+引用计数；bus1 26 个（7 往返 / 14 静止）；剩余：声音未接 |
| City / QuestPoint / NoWeather | 写入 `WorldRegistry` | 无几何，供后续任务/UI |
| CutPlane | 调试可视化 | **语义已确认：不是渲染剔除平面**，而是「由节点对定义、注册进场景空间索引的区域 cutter」；原版裁剪按区域侧判定；运行时消费者未实现 |
| 材质 Classic 模式 | `StandardMaterial3D` 启发式分支已有 | 仅环境变量 `BUSDRIVER_GRAPHICS_PROFILE=classic` 切换；无 Options UI；ORM/透明多 pass 为近似 |
| 昼夜 / 天空 | 天空三档、夜灯、日/夜预设均已实现 | 任务 `sun_idx`/`sky_idx` 已由 `RouteDriveTestScene` 在加载时应用（airport1 sun13/sky0）；**按站切换日照尚未实现**（原版到站会切 sun/sky，见 `busdriver-exe-recon.md` §3.14），运行中切昼夜不刷新已生成灯/decal |
| UI | `src/ui/`（20+ 屏类） | 已实现：主菜单/Intro/选关/Loading/HUD/暂停/选项/线路地图/结算/高分榜/车辆选择，12 语言；`RouteHud` 已是 `GameHudView` 薄包装。偏差：原版 3D portal/UiMap 贴图与 LED 位图字体未移植；选项页画质 profile 未接 UI |
| 任务 | `Mission` 数据容器 + `src/core/game/` 目录扫描/路线装配（42 条路线）+ 引擎无关运行时（`RouteSession`/`ScoreLedger`/`RouteDebriefing`）+ `src/game/`（`RouteDriveTestScene`/`RouteDriveController`） | 已实现首版闭环：选关→发车→停靠→上下客→评分→结算→高分榜；监狱线 `prison1/3/4` 可装配并端到端 PASS。剩余：评级阈值、原版金标、冲站与部分评分事件触发源 |
| 地图性能 | 分块异步加载可用；全图静止基线白天 92.3 fps / 夜间 66.0 fps（出生点，**4.6.3 历史基线，4.8 未复测**） | 无 mesh LOD / 静态合并；行驶中 chunk 流 hitch 未测（见 `performance-benchmark.md`） |

### 2.3 未实现 / 未完成

- PDD 逐车道/profile 网格与车道拓扑（现有 `PrefabMeshBuilder` 仅为 7 m 平条带 debug 实现，默认关闭；路口路面短期依赖 Prefab PMD）
- 道路/护栏/地形/Building 生成逻辑与原版的**逐项对照**：目前只有生成前数据一致性自检与目视截图，没有原版用例、同机位基准或量化判据；2026-11-11 立项 Phase 1.5（见 §2.8 与 [original-map-parity-plan.md](original-map-parity-plan.md)）
- 玩法收口：2026-11-27 已补冲站/容量遗留 `0x01`、信号 approach `0x07/0x09`、上下客演出（项目定义近似：整组人群平移 + 下客复制组，6 秒 observed 窗口 `ctrl+0x90=6.0`；`crowd.pmg` 无 PMA，故无逐人骨骼步行动画，原版逐人动画仍无取证）、按站切换日照（`RouteDriveTestScene.ApplyStopEnvironment`）；剩余评级阈值映射（四常量已收 `src/core/game/MissionRating.cs`，映射 unknown、不显示不落盘）、`0x0B` 触发语义、原版金标录像/操作序列
- 监狱线玩法差异：`prison1/3/4` 已可装配、checkpoint 计分与专属结算行已落地；直升机拾取玩法未实现
- AI 交通：任务场景已接入且碰撞 `0x0C`、信号 `0x0E/0x0F` 已接评分（见 [ai-traffic-p4-integration.md](ai-traffic-p4-integration.md) §6.3）；仍缺车流密度/长时演示验收与 `NoTraffic` 区域证据
- 音频完整层：总线/菜单音乐/车辆 3D 引擎声已实现；Mover 声音、完整音乐/环境层与 3 任务稳定性未验收
- 后视镜尾项（M2-23 已落地）：`VehicleMirrorRig` 双 SubViewport（层 8），**默认关闭、会话级 cvar（F9 只改内存不落盘；旧配置里的 F9 写入值自动失效）**，可见性优先 F9 覆盖 > 双闪/转向灯按侧 > 关；镜内专用 `Environment` 瘦身后行驶 1080p Full +0.42/+0.50、Alternate +0.23/+0.12 ms（旧实现 Full +1.50/+1.56、Alternate +0.72/+0.56），全关 0 成本；未做：真实反射/镜面几何、`ghud.sii` 水平翻转规则取证（现 `FlipH` 标 APPROX），见 `vehicle-mirrors.md`
- 方向盘设备后端（`WheelInputSource` 接口/FFB 已预留，未接 HID/DirectInput）
- Classic/原版手感开关（当前 Simulation-first 为默认，Classic 仅环境变量 `BUSDRIVER_GRAPHICS_PROFILE`，见 `driving-simulation.md` §11）
- 设置持久化尾项：`config.cfg` 读写与 `controls.def` 绑定已落地；Options 画质/按键重绑定与版本迁移未做
- 存档尾项：`high_score_data_table` 已写读；`save_meta_data`、`~index~`、`finished_missions`、tier/rank 解锁未做
- i18n 覆盖率报告重生成：门禁 `--i18n-tests` 已 PASS（215 checks，12 语言 0 缺键），但 `i18n/_reports/coverage.txt` 仍是旧口径（en_us ui=459，实为 593）；本机 `base/` 不完整且缺 `base.scs`，跑 `--ui-i18n-extract` 会丢 123 个键，需在挂载完整 `base.scs` 的环境重生成
- 地图编辑器尾项：Import、`~clpbrd.mbd` 复制粘贴、新建/删除、31 键完整流程、HUD 皮肤
- GPL LICENSE、发布打包（`THIRD_PARTY.md` 已有）

### 2.4 可移植资产（Unity 旧工程）

| 来源 | 内容 | 优先级 |
|------|------|--------|
| Unity `Assets/Scripts/fs` | 已移植至 `src/core/fs` | — |
| Unity PDD 逻辑 | 路口/预制体几何生成 | **P0**（简化条带版已移植；逐车道/profile 待补） |
| Unity UI 逻辑 | SII UI → 控件映射参考 | **P1** |
| Unity 任务逻辑 | 无 | 需从零设计 |

### 2.5 最近工作与验证入口（2026-11-26）

**2026-11-26 基线（`验证` 实跑，构建 0 error；工作区有未提交改动，与被测项无关）：**

| 检查 | 命令 / 入口 | 结果 |
|------|-------------|------|
| C# 构建 | `dotnet build "Bus Driver.csproj" --nologo` | PASS，0 warning / 0 error（2.65 s）；smoke 自身 231 条既有警告，0 error |
| 核心 smoke | `dotnet run --project tools/BusDriver.Smoke` | PASS；0 failed（MissionData 226 / RouteSession 91 / Scoring 463 / Save 94 / HashFs 62） |
| 任务数据管线 | `--mission-tests` | PASS，checks=226；`--dump-missions` parsed=42 failed=0 |
| 线路运行时（core） | `--route-session-tests` | PASS，checks=91 |
| 存档 | `--save-tests` | PASS，checks=94 |
| 评分 | `--scoring-tests` | PASS，checks=463 |
| 控制台（core） | `--console-tests` | PASS（20 checks） |
| 动力学 | `VehicleDynamicsTest.tscn`，`--headless --fixed-fps 60` | PASS 14/14：T2 11.67 s / T3 16.59 m / T13 19.7 mm |
| 车辆功能 | `VehicleSystemsTest.tscn` | PASS（89 checks，含 S9 后视镜 24 项；S6 门动画 14 项合计 103 为车辆侧实跑） |
| 线路驾驶 | `BUSDRIVER_ROUTE_SELFTEST=1` 跑 `RouteDriveTest.tscn` | PASS，66 条 self-test 行；schoolbus2 总分 2140，energy 存档 round-trip OK |
| 地图编辑器 | `BUSDRIVER_EDITOR_SELFTEST=1` 跑 `MapEditorTest.tscn` | PASS（843 checks） |
| 地图编辑器 core | `--mbd-editor-tests` | PASS（81 + 749 checks） |
| i18n 门禁 | `--i18n-tests i18n`（2026-11-26 晚补齐 11 个 HUD 键后复验） | PASS（215 checks），12 语言 `missing ui=0 bus_stops=0`；`coverage.txt` 未同步重生成 |
| 游戏内 HUD | `BUSDRIVER_UI_HUD_SELFTEST=1` 跑 `UiGameHudTest.tscn` | PASS（45 checks；已固定 `en_us`、收尾还原） |
| 结算覆盖层 | `BUSDRIVER_UI_RESULT_SELFTEST=1` 跑 `UiResultPreview.tscn` | PASS（85 checks，含冲站/容量遗留第 7 行断言；已固定 `en_us`、收尾还原） |

**已知问题（2026-11-26）**：`RouteDriveTest`/`MapEditorTest` 退出期仍报 RID/Jolt 泄漏 ERROR 行，exit 0 且 PASS，未与干净基线对照，标「未取证」。原两条（i18n 12/215 FAIL、两个 UI 自检随用户 `g_lang=zh_cn` 失败）已于 2026-11-26 晚修复并复验：`--i18n-tests` PASS（215 checks，11 键 ×12 语言补齐，22 文件 +242 行）、`UiGameHudTest` 45、`UiResultPreview` 84 全 PASS（自检内固定 `en_us` 并在收尾还原）。遗留：`i18n/_reports/coverage.txt` 仍是 HEAD 旧口径（en_us ui=459），需完整 `base.scs` 环境重生成，见 §2.3。

以下保留 **2026-10-21 的历史核对记录**：当时基线为 `ca0337a`（2026-10-20 最新提交），主项目 `Godot.NET.Sdk/4.6.3`、.NET 8、Jolt Physics，核对前工作区无改动。当前工程已升级为 Godot 4.8 beta1 / .NET 10；这些历史复跑结果不等于升级后重新验收，也不替代人工试驾或原版画面对照：

| 检查 | 命令 / 入口 | 结果与边界 |
|------|-------------|------------|
| C# 构建 | `dotnet build "Bus Driver.csproj" --nologo -v quiet` | exit 0；本次增量构建 0 warning / 0 error，不代表 clean build 无历史警告 |
| 核心 smoke | `dotnet run --project tools/BusDriver.Smoke` | exit 0；`FsSmokeRunner OK`，地形/MissionPoint/sign/植被检查通过；856 对地形边界 `issues=0`，不等于路口实车碰撞通过 |
| 动力学 | `VehicleDynamicsTest.tscn`，`--headless --fixed-fps 60` | 9/9 PASS、exit 0；0–50 km/h 12.55 s，50–0 km/h 16.45 m（2026-10-28 变矩器模型改进后；新增 T9 锁止） |
| 车辆功能 | `VehicleSystemsTest.tscn`，同上参数 | 40/40 PASS、exit 0（默认 40 项；S6 用 SII remark1 时 53/53，覆盖 PMA 车门动画与调试无联锁） |
| 任务数据管线 | `dotnet run --project tools/BusDriver.Smoke -- --dump-missions`；`--dump-route airport1`；`--mission-tests` | 均 exit 0：catalog `parsed=42, failed=0`（bus_lane=39 / prison=3，菜单 41 / 缺图标隐藏 1）；`airport1` 输出 5 站（stopID 490/199/189/202/406 → MBD node 15340/12548/11823/12896/13169）、累计 248 s ≤ 250、sun13/sky0；`MissionDataTests` 135 项 0 失败。错误路径 `--dump-route no-such-mission` / `prison1` 均 exit 1 并打印 mission/field/reason；`--dump-route city3` 现按“缺时间线路”成功装配（no-countdown） |
| 线路运行时 | `dotnet run --project tools/BusDriver.Smoke -- --route-session-tests`；`BUSDRIVER_ROUTE_SELFTEST=1` 运行 `RouteDriveTest.tscn` | exit 0：`RouteSessionTests` 89 项 0 失败；`RouteDriveTest PASS`（5 站服务、乘客 27、计划 248 s、奖励 +400、罚分 0、准点 +100、结算 6 行） |
| 范围流加载 | `MapDriveTest.tscn`，同上参数；`BUSDRIVER_MAP_STREAM_TEST=1` | PASS、exit 0；出生点 9/485 chunks、75/7615 origins → 传送 1280 m 后 12/485、129/7615，出生区块已卸载；退出仍有资源诊断 |

Godot 命令前缀：`& 'D:/Application/Godot_v4.8-beta1_mono_win64/Godot_v4.8-beta1_mono_win64_console.exe' --path . --headless --fixed-fps 60`，后接 `scenes/dev/<场景名>.tscn`（并发会话已将工程升级到 Godot 4.8 beta1，4.6.3 控制台无法再启动本工程）。

**本次发现与待查：**

- smoke 编译仍有 nullable / obsolete 警告；`MissionPointLayoutTest` 中「错误的原点类型:6」来自主动构造 `0x06` 的异常路径测试，随后 PASS。
- 三个 Godot 进程同时复跑时，车辆功能测试出现一次 Jolt job 数量警告；单独复跑 40/40 PASS 且未再见该警告，暂不能确定原因。
- MapStreamTest 运行时缺 `procedural/water_noise.tobj`；退出报 `PagedAllocator`、Jolt/Renderer RID、ObjectDB 与资源仍占用。需要排查测试退出清理、区块卸载与资源持有关系；本次未定位根因，不能据此断言行驶过程存在持续内存增长。
- 本次未新增截图、未做手柄实物验收、未复跑全地图 sign 审计或 30 分钟稳定性测试。17 个开发场景仍在。

**以下为 2026-10-20 已完成工作的历史记录：**

- **Simulation-first 驾驶系统落地（2026-10-20 22:00–22:40，本轮最大变更）**：
  - 输入：`IVehicleInputSource`（键盘+手柄模拟轴 / `ScriptedInputSource` / `WheelInputSource` 预留）、
    `VehicleCommandState`（车门/灯光/雨刷/转向灯/缓速器/驻车），project.godot 新增 10 组动作。
  - 物理：载荷敏感轮胎 μ(Fz)、侧向/纵向松弛长度、载荷×车速滚动阻力、SII Pacejka 重标定；非线性速度敏感
    转向 + 速率限制 + 回正 + FFB 自回正力矩；液力变矩器（失速比 2.2/容量因子/锁止）+ 油门相关自动换挡
    （kickdown/坡度迟滞/双向防抖）；bar 级气压制动 + 载荷感知分配 + 驻车弹簧；逐轮 ABS + ASR + 多挡缓速器。
  - 功能：车门状态机 + 联锁（停稳+手刹才能开、开门不能起步）+ PMA 动画；雨刮四档；大灯三档/转向灯/双闪/
    刹车灯/倒车灯；`VehicleDashboardHud` 仪表。
  - **顺带修复 4 个真实 bug**：① `LinearDamp` 与项目默认 0.1 叠加把极速锁在 ~30 km/h（`DampMode.Replace`）；
    ② `WheelController` 转向符号反转（+Z 前向系里按 D 左转）；③ 防倾杆符号相反（加硬反而更侧倾）；
    ④ `CityBus2Axle` MountHeight/质心/碰撞盒与车身原点不自洽（轮子悬空、箱体滑行）。
  - **验证**：`VehicleDynamicsTest` T1–T8 **8/8 PASS**、`VehicleSystemsTest` **40/40 PASS**（S6 时 53/53）、MapDriveTest
    headless 加载无车辆相关 ERROR、1600×900 仪表截图确认。详见
    [driving-simulation.md](driving-simulation.md) §9–§10。
- **MapDriveTest 改为按范围流式加载（2026-10-20 追加）**：默认只加载跟随相机 512 m 内的区块、768 m 外卸载，
  不再一次性生成全图（485 chunks / 6448 origins）→ 默认约 **9 chunks / 75 origins**；出生点区块预加载完成后
  才生成车辆（并对地面做射线落位），全图模式保留（`BUSDRIVER_MAP_LOAD_ALL=1`，`BUSDRIVER_BENCH=1` 自动全图）。
  新增 `WorldChunkManager.StreamingEnabled/IsPositionLoaded/HasChunkAt/TotalChunkCount/SetStreamingCamera`
  小 API；`BUSDRIVER_MAP_STREAM_TEST=1` 无头自检（初始范围 → 传送到地图内 1.28 km 外 → 旧区块卸载、新区块加载）
  实测 **MapStreamTest PASS**（9→12 chunks，spawn chunk unloaded=True）。
- **路口 4174 发黑已修复**：`WorldLoadTest` 在 `bus1` origin 4174（prefab #3 / look 3）曾出现交叉口整块近黑；mesh dump 定位到 `prefab_4174_3` 的 `line_white_cross` decal 面 16 个顶点色全黑（其它面为 0.498 中灰），`pbr_decal_over` 乘 `2×COLOR` 后整块变黑。`e944e82 fix(loaders)` 把路面标线 decal 的**未绘制顶点色改白**；同批 `5e7ce24`（材质高光/环境反射按基础贴图 alpha 遮罩）、`fcfd5a2`（`BUSDRIVER_DEBUG_MESH_AT` mesh dump 探针转正）。
- **后续顺序**：以 §2.7 为准；本次已同步 README、验收汇总、线路设计与世界管线的过时状态。

### 2.6 新增需求：原版工具与持久化（2026-10-20 追加）

> 用户要求补齐 4 项原版外围能力，排期见 §5 Phase 7，验收项见 `parity-checklist.md` M6。

| # | 需求 | 原版证据（本轮取证） | 现状 | 计划 |
|---|------|----------------------|------|------|
| 1 | **地图编辑器**：地图加载 / 编辑 / 保存 / 导入 | 游戏数据自带编辑器 UI 与图标：`base/ui/editor/editorhud.sii`、`editorhelp.sii`、`base/material/editor/*`（指针/节点图标/bcgmap/startpos）；exe `.rdata` 内嵌默认绑定（编辑器 `e/m/d/p/n/c/f/esc/space/s/f1/h/num±/r/i/b/keys/a/f7/g → edit_1..edit_31`）与菜单命令（`New Item`/`Move Item`/`Delete`/`Item Properties`/`Node Properties`/`Import`）；`Map Binary Data Files (*.mbd)` 文件对话框；剪贴板 `/home/~clpbrd.mbd`；10/10 地图尾部 40 B 编辑器标记（3×f32 + leet 口令 `3d1t0rh34d3r` + 4×f32） | 已实现 E1–E7 首批：打开/选择/移动/属性（九类）/Undo/原子保存/尾块保真；Import、剪贴板、新建删除、31 键未做（见 [map-editor-impl.md](map-editor-impl.md)） | **Phase 7.3**（6–10 周；方案见 [map-editor-development-plan.md](map-editor-development-plan.md)） |
| 2 | **调试控制台**（反引号） | 默认绑定 `def grave { command:"ui t console:system_02" privileged:1 }`；UI `base/system/console/console.sii`（logview/historyline/version）；历史 `/home/.history.sii`；命令系统含 `map`/`exec`/`bind_cmd`/`bind_imp`/`ui`/`mm_dump` 与 cvar 族（`g_*`/`r_*`/`s_*`/`i_*`/`m_*`） | **已完成（Phase 7.0.1–7.0.5，2026-10-25）**：UI/开关、37 命令、cvar、历史、补全、扩展命令；`--console-tests` 20 + `DebugConsoleTest` 28 | **Phase 7.0**（3–5 天，建议随 Phase 2 收尾） |
| 3 | **任务结果存档** | `/home/save/` + `/home/save/~index~`；SII unit `save_meta_data(_table)`（`file_name`/`save_name`）、`high_score_data(_table)`、`finished_missions`；`%s/!desc.sii`；repo 已解析 `HighScoreData(Table)`，缺 `SaveMetaData` | **部分实现（首版 2026-10-24，2026-11-26 复跑 `--save-tests` 94）**：每任务 `<mission>.sii` 的 `high_score_data_table`（6 槽、原版插入规则）已可写读并接运行时结算；菜单/结算可读榜单（`HighScoreBoard`）；`save_meta_data`/`~index~`/`finished_missions` 未实现 | **Phase 7.1**（1–2 周，随 Phase 3/4） |
| 4 | **设置等持久化** | `/home/config.cfg`、`/autoexec.cfg`、`/home/.history.sii`；cvar 清单（图形 `r_mode/r_fullscreen/r_msaa/r_vsync/r_texture_detail/r_anisotropy_factor/r_gamma`、音频 `s_*_volume/s_*_enabled`、输入 `i_joystick*/i_deadzone/i_force_gain/g_joy_*`、玩法 `g_lang/g_quality/g_reflection/g_clock_24/g_show_map/g_flyspeed`）；`[inp] Cannot save/read game bindings` | **部分实现**：`config.cfg` 读写（cvar → `uset`）与 `controls.def` 绑定读写已落地（`ConsoleSession.SaveConfig`、`ConsoleBindings.Save`）；Options 画质/按键重绑定与损坏迁移未做 | **Phase 7.2**（3–5 天，随 Phase 4 Options UI） |

---

### 2.7 下一步执行顺序（2026-10-21）

**首要交付：`airport1` 的公交线路垂直切片。** 先得到可在无头环境验证的任务数据，再把现有地图、车辆和站点接成可玩的运营流程。无需等待全地图画面精修、完整菜单、AI 交通或地图编辑器完成。

| 顺序 | 工作 | 完成标准 |
|------|------|----------|
| 1：已完成（2026-10-21） | `src/core/game/` 任务数据管线：`MissionCatalogLoader` / `RouteAssembler`；`--dump-missions` / `--dump-route airport1` | ✅ 通过 VFS 读取 `/def/route/airport1.sii` 及其引用，输出地图/车型/起点/有序 5 站/时刻表/乘客数组；`bus_line_data.node_index = BusStop.stopID` 关联 5/5 验证，起点取首站 MBD 节点 position + direction；资源缺失和数组不一致抛 `MissionDataException` 并 exit 1；`src/core/game/` 无 Godot 引用，`MissionDataTests` 135 项 PASS。细节见 [vehicle-route-driving-design.md](vehicle-route-driving-design.md) §4.2 |
| 2：已完成（2026-10-21） | `RouteDriveTest.tscn` + `RouteDriveController` + 最小线路 HUD | ✅ 按任务起点预加载区块和碰撞，生成任务指定车型；HUD 显示下一站、距离、时间、人数；任务 `sun_idx/sky_idx` 接已有环境 API；站点数据直接来自 `RouteDefinition`，不依赖 `WorldRegistry`；`RouteDriveTestScene` 提供 `BUSDRIVER_ROUTE_SELFTEST=1` 无头自检（exit 0/1） |
| 3：已完成（2026-10-21，MVP） | `RouteSession`、停靠判定、乘客计数、时刻表、基础评分/结果 | ✅ 停稳+朝向+开门服务，关门发车切下一站；错误站/重复触发不推进；`airport1` 无头自检 27 名乘客、4 次到站、结算 6 行；准点分公式、事件分值、里程奖励按 recon 实现，未取证部分（评级阈值、里程标志复位点等）明确标 `unknown`，不宣称原版对等 |
| 伴随 2–3 完成 | 驾驶可靠性与资源释放排查 | 至少 3 处 prefab↔road 接缝实车穿越、上下坡断言；采样实际行驶中的流加载帧时；定位 MapStreamTest 退出资源诊断并复测加载/卸载，不把静止 FPS 或传送自检当成长时稳定性证据 |
| 新增（2026-11-11） | 原版地图用例对照与生成逻辑复原（道路/护栏/地形/Building，Phase 1.5） | 按 [original-map-parity-plan.md](original-map-parity-plan.md) 的 R/T/B 用例矩阵：从原版编辑器导出最小地图 + 原版同机位截图，Godot 同图生成并 dump 几何指标，逐项 PASS 或记录已解释偏差；M1-10/11/13/20/21/30 证据列填写用例 ID 与日期 |
| 第一条线之后 | 监狱线/评分对等、结果持久化、完整 UI/音频；补 M1/M2 剩余验收 | 逐步满足完整 M3/M4；Phase 7.0 控制台可作为调试工具提前插入，地图编辑器按原计划放在 M3 之后 |

**运行时切片已实现（2026-10-21）：** `src/core/game/` 除任务数据层外新增 `RouteSession`（状态机/时刻表/上下客/错误站拒绝）、`ScoreLedger`（原版事件分值、质量分、准点分、里程奖励）、`RouteDebriefing`（结算行）；Godot 侧 `src/game/` 新增 `RouteDriveTestScene`（按 `RouteDefinition` 加载地图/车辆/环境/站点并跑自检）、`RouteDriveController`（逐帧推进、停靠检测、自动开关门与停站计时）、`RouteHud`（线路/下一站/时刻表/乘客/车门/评分与结算面板），场景 `scenes/dev/RouteDriveTest.tscn`。缺时间线路按原版行为不进行分段倒计时（`TimetableAvailable=false`，但 `time_limit/bonus_time_limit` 仍参与准点分）；缺 `icons` 的线路在数据层 `MissionCatalog.MenuEntries` 中被过滤（用户指定的线路列表行为；recon Q6 只证实原版行内跳过图标段，全局菜单过滤仍未知，故文档标为项目规则）。**2026-11-26 更新：** 选关菜单/正式 UI/音频/监狱线均已落地（`src/ui/`、`src/audio/`、`prison1/3/4` 可装配并端到端 PASS）；AI 交通已于 2026-11-10 接入任务场景（见 [ai-traffic-p4-integration.md](ai-traffic-p4-integration.md) §6.3），碰撞 `0x0C` 与信号 `0x0E/0x0F` 已接评分。`RouteAssembler` 已支持 prison（`RouteAssembler.cs:55`），不再报「控制器类型未实现」。**仍未实现：** 评级阈值映射、原版金标、冲站与部分推理事件触发源、监狱线直升机拾取、完整音乐/环境音频层。复用已完成的输入源、车门/PMA 和仪表，避免重复实现车辆基础功能。细节见 [vehicle-route-driving-design.md](vehicle-route-driving-design.md)。

**2026-10-22 反馈修复（出生朝向 / 重复站点 / 目标站 active plate）：** ① 出生朝向改为**首段行车方向**：`airport1` 首站 `node.direction` 归一化朝向 −102°，而站 0→站 1 行车方向 167.001°；对 35 条可解析公交线统计首站 direction 与首段方向夹角中位数 92.4°、34/35 > 45°，说明该字段指向站台/路侧而非行车方向，直接当车辆朝向会让车横在车道上。`RouteAssembler.BuildSpawn` 用 `NormalizeDirection(stops[1].Position - stops[0].Position)`，退化时才回退 node.direction；evidence 文本保留两者角度与依据。② 重复站点：地图区块流（`WorldChunkManager`→`BusStopOriginHandler`→`BusStopSpawner`）已经为每个 BusStop origin 生成 plate/shelter/zone，`RouteDriveTestScene` 曾再次 `AttachTo` 生成第二套；已删除该调用，场景只保留悬空 beacon，并新增自检断言“出生 yaw == 首段方向、RouteStops 无 plate/shelter 网格”。③ 未改地图站点视觉朝向：`bus_stop.def` 的 model offset 与 plate yaw 合成仍缺原版消费点证据（`FUN_0052eee0` 只解析字段，transform 合成位置未定位），故不臆造修改。④ 目标站橙色停车区域（active plate）：`BusStopSpawner.AttachTo` 原先永远使用 inactive 站牌，原版的橙色停车区从未生成；新增 `SetPlateActive/IsPlateActive`，按 `bus_stop.def` 的 active/inactive plate 切换站牌，`RouteDriveTestScene` 按 `RouteSession.NextStopIndex` 高亮当前目标站、任务完成后清除；站点节点 Y 低于路面（`airport1` 站 0/1 节点 y=-0.5、实测路面约 −0.21），对地面射线后抬高 `plate_pivot`，否则橙色平面被路面深度遮挡。验证：`MissionDataTests` 128 项、`RouteSessionTests` 89 项 PASS，默认 smoke 与 `RouteDriveTest` 自检均 exit 0（自检输出 spawn yaw=167.001°、5 个路线标记/5 个 beacon/0 重复网格，以及目标站 active/起点站 inactive/逐站切换/完成清除）；截图 `recon/route-active-plate-ortho2.png` 与 `recon/route-active-plate-close.png` 可见橙色停车区域与两侧箭头面。

**2026-10-22 停车确认修复（airport1 切片反馈：开进橙色停车区后卡住）：** 玩家把车停进橙色区域后，HUD 一直显示 `Align the bus with the stop (max 20°)`，任务无法推进。根因：停靠对齐基准是站点 MBD `node.direction`（指向站台/路侧，与进站段行车方向中位差约 92°），沿道路行驶永远无法满足 20°；而自检传送时用 `HeadingDegrees`（节点朝向）对齐，掩盖了该缺陷。修复：① `RouteStopDefinition` 新增 `ApproachForward/ApproachHeadingDegrees`（进站段方向：上一站→本站，首站取首段），`RouteDriveController` 的距离/角度判定、`RouteAssembler.BuildSpawn` 与自检全部改用该基准，不再用 `node.direction`；② 取消自动开门：距离/夹角/速度/保持时间达标后置 `DockingReady`，由玩家按开门键确认（受 `VehicleDoorSystem` 既有联锁约束：停稳 + 手刹/驻车制动），开门后才 `RouteSession.ArriveAtStop`，停站计时结束自动关门并推进；③ HUD 左上新增两行停车准确性判断值（`dist X / 12 m [ok]  angle Y° (left/right) / 20° [ok]` 与 `speed / 0.5 m/s [ok]  hold / 0.5 s [ok]  READY - open doors (door key)`，READY 绿色、进入停车区黄色）；④ 自检改为按 `ApproachHeadingDegrees` 停车、断言未开门 10 帧不推进、`Doors.Snap(true)` 后推进；新增 `BUSDRIVER_ROUTE_DEBUG_DOCK=<stopIndex>` 供 windowed 截图验证 HUD。验证：`MissionDataTests` 135 项、`RouteSessionTests` 89 项 PASS；默认 smoke 与 `RouteDriveTest` 自检 exit 0；`--dump-route airport1` 站点表新增 `approach` 列（167.001°/167.001°/21.118°/91.413°/1.958°）；截图 `recon/route-dock-hud.png` 显示 `Parking: dist 0.0 / 12.0 m [ok] angle 0.0° / 20° [ok]` 与 `READY - open doors (door key)`。开门确认按用户反馈实现，原版是否要求开门才推进尚未直接取证；门联锁保持车辆既有规则。

**2026-10-24 站点外观变体（线路绿色表情 / 非线路灰色表情）：** 原版每个站点模型有 `active` / `inactive` 两套 PMD look——`active` 用 `signs_01a.dds`（绿色笑脸 + 绿色 `-- STOP --` 灯条），`inactive` 用 `signs_01b.dds`（灰色方块、X 眼灰脸 + 灰色灯条）；look 顺序因模型而异（`bus_stop_01a/03a/04a` 的 look0=active，`bus_stop_02a/school` 的 look0=inactive），不能固定 lookIndex 0。原实现固定 look0，导致部分线路站点显示灰色。修复：`PmdFile.GetLookIndex(name)` 按 look 名解析；`BusStopSpawner` 新增 `ResolveLookIndex`（缓存、缺失回退）与 `SetStopActive/IsStopActive`，地图生成时默认 `inactive`；线路站点 look 在**世界加载阶段一次性应用**（2026-10-24 按用户反馈从场景逐帧扫描改来，因为线路站点集合在整条线路内稳定）：`RouteDriveTestScene` 在首次 `UpdateStreaming` 前把线路 stopID 集合写入 `WorldChunkManager.RouteBusStopIds`，`OriginSpawnContext` 传给 `BusStopOriginHandler`，该 handler 在 `AttachTo` 后按集合调用 `SetStopActive`；区块重载在生成时即得到正确颜色，非线路站点保持 `inactive`。验证：`dotnet build "Bus Driver.csproj"` 0 error；`MissionDataTests` 135 项、`RouteSessionTests` 89 项 PASS；默认 smoke exit 0；Godot 4.8 beta1 headless `BUSDRIVER_ROUTE_SELFTEST=1` → `RouteDriveTest PASS` exit 0（自检输出 `bus_stop_5432_199 active=True [initial target look]`、`bus_stop_4305_88 active=False [non-route stop stays gray]`，`invisible-route-start` 无站亭模型按预期跳过）；截图 `recon/stops-look-roadside.png` / `recon/stops-look-roadside-crop.png` 与改加载期后复拍的 `recon/route-look-loadtime.png` 可见线路站绿色笑脸灯条（相邻非线路站灰色）。注意：并发会话已把工程升级到 Godot 4.8 beta1，4.6.3 可执行文件无法再启动本工程，本轮自检使用 4.8 console。临时探针 `--stop-variant-probe` 已删除。

**2026-10-24 停站乘客与停站视角（airport1 切片）：** 原版在站点显示任务定义的乘客模型（`mission.passengers[order]`，`airport1` 仅站 1–3 为 `/model/misc/people/crowd.pmd`），停站时切到 `bus_stop_cameras[order]` 视角。实现：① 加载期由 `WorldChunkManager.RouteBusStopPassengerModels` / `ServedBusStopIds` → `OriginSpawnContext` → `BusStopOriginHandler` → `BusStopSpawner.AttachPassengers` 在站亭内部靠路一侧生成人物（模型锚点 `-ModelOffset` 向 local +Z 内缩，入树后地面射线对齐）；② `RouteDriveTestScene` 在 `RouteSession.Phase == AtStop` 时按 `bus_stop_cameras[order]` 创建停站相机（朝向取 placement 四元数前向的相反方向；airport1 四个相机与“相机 → 站点”方向点积 −0.78…−0.99，证实原版朝自身 −Z 看），`CompleteStop` 后销毁并恢复 `VehicleMultiViewCamera`；③ 离开 `AtStop` 时把该站 stopID 写入 `ServedBusStopIds` 并 `RemovePassengers`，区块重载不再生成已服务站人物；上下车人数仍由 `RouteSession` 计算，人物模型只是表现。调试变量 `BUSDRIVER_ROUTE_DEBUG_AUTOSERVE` / `BUSDRIVER_ROUTE_DEBUG_HOLD_DWELL` 用于截图。验证：`dotnet build "Bus Driver.csproj"` 0 error；`MissionDataTests` 135 项、`RouteSessionTests` 89 项 PASS；默认 smoke exit 0；Godot 4.8 beta1 headless `BUSDRIVER_ROUTE_SELFTEST=1` → `RouteDriveTest PASS` exit 0（自检断言目标站有人物、起点/非线路站无人物、停站相机切换/恢复、离站人物移除）；截图 `recon/route-stop-camera4.png`（停站视角，乘客站在绿色站亭入口、橙色 active plate、HUD `AtStop` / `Doors: Open` / `9/36`）。

**2026-10-24 停站驻车制动与关门动画（用户反馈）：** 停站视角/上下客期间车辆未保持驻车制动，且停站结束后旧实现用 `Doors.Snap(false)` 瞬切、看不到关门动画。根因：① `Aids.ParkingBrakeEngaged` 每个物理步由 `VehicleDrivingSystems.Update` 按 `_parkingRequested || brakes.ParkingBrakeEngaged` 重算，直接写 `Aids` 会被覆盖；② 旧实现停站结束用 `Snap(false)` 跳过动画。修复：`VehicleDrivingSystems.SetParkingBrakeRequested(bool)` 新增状态式请求（非按键边沿，玩家按键仍可切换）+ `VehicleController.SetParkingBrakeRequested(bool)` 转发；`RouteDriveController` 在 `AtStop` 每帧保持手刹（仅当本次服务主动拉起时记录 owned，离站 `ReleaseServiceParkingBrake()`，终点站保留制动），停站计时结束用 `Doors.TryClose()` 播放真实关门动画并在 `Doors.IsOpenOrMoving` 期间保持停站相机/制动，门完全关闭后才 `Session.CompleteStop()`；HUD 停站行追加 `handbrake held/--` 与 `closing doors`。验证：`dotnet build "Bus Driver.csproj"` 0 error；`MissionDataTests` 135 项、`RouteSessionTests` 89 项 PASS；默认 smoke exit 0；Godot 4.8 beta1 headless `BUSDRIVER_ROUTE_SELFTEST=1` → `RouteDriveTest PASS` exit 0，自检输出 `self-test brake: parking brake engaged=True [serving stop N]` / `engaged=False [departed stop N]`（终点站 `True`）、`self-test doors: closed after service`，日志 `Closing doors at stop #1..#4 (frame N)` 后 `Departing stop ...` / `All stops served - mission finished`。截图 `recon/route-stop-handbrake.png` 显示停站视角中 HUD `Parking: serving stop   dwell 6.9 s   handbrake held`、`serving stop   doors Open   brake held`，仪表盘 `PARK` 指示灯亮。

**2026-10-24 车站乘客站位修正（用户反馈）：** 用户反馈车站人物模型偏到车道上，随后要求“再往站亭中间去一些”。根因：`BusStopSpawner.AttachPassengers` 早期用 `-ModelOffset + clamp(offset*0.62, 1, 3)` 定位 crowd，`offset≈4.8 m` 时人物落在站亭中心前方约 3 m（顶棚投影之外）的车道上；改为 `0.25*offset` 后仍停在顶棚边缘。最终修复：读取 shelter PMD 顶点包围盒的 XZ 中心作为站位（模型原点不居中，固定偏移不可靠），再沿 road-side 加 `min(0.35, 0.06*offset)` 偏置靠近开口；地面射线对齐与“服务后移除 / `ServedBusStopIds` 区块重载不再生成”逻辑不变。验证：`dotnet build "Bus Driver.csproj"` 0 error；Godot 4.8 beta1 headless `BUSDRIVER_ROUTE_SELFTEST=1` → `RouteDriveTest PASS` exit 0（crowd 断言不变：目标站 present、起点/非线路站 absent、离站移除）；截图 `recon/route-crowd-shelter2.png`（停站相机：乘客站在绿色站亭顶棚下、公交与站亭之间且更靠站亭中间）与 `recon/route-crowd-ortho2.png`（正交俯视：人物被顶棚遮挡、车道无人）。

**2026-10-24 任务结果持久化（首版，用户需求 m03380）：** 目标：把线路驾驶分数按原版规则写入存档，参考原版 `Documents/Bus Driver/save`，验证前不得修改原版存档，临时存档放工程目录并排除 git。取证：原版每任务一个 `/home/save/<mission>.sii`（样本 `schoolbus2.sii` 830 B），内容为 `high_score_data_table`（`data_table: 6` + 6 个指针）+ 6 个 `high_score_data`（`player_name`/`time`/`score`，CRLF、空串 `""`、非空名字无引号）；exe `FUN_0049c110` 插入规则：容量 6、按 score 降序、同分新记录在前、`score<=0` 不插入、低于全部不插入、超出丢最后一条；`FUN_0046f1e0` 输出 `/home/save/` + 输入文件名；分数取 `mission_data+0x68` 最终分；缺省玩家名 `NoName`、time 缺省空串。实现：core `SaveDataException`/`HighScoreEntry`/`HighScoreTable`（CreateEmpty/Parse/Insert/ToSiiText）/`MissionSaveStore`（任务 ID 校验、缺失文件=空表、tmp 原子写），`SiiNunit.ParseText` + `HighScoreData(Table).Init` 复用 SII 语法；`ScoreLedger.FinalScore = clamp(Σ奖励−Σ罚分, −9999, 100000)`；Godot `MissionResultStore`（目录解析，`BUSDRIVER_SAVE_DIR` 可覆盖，默认 `res://save/`）；`RouteDriveController.CompleteMission()` 生成结算后进入等待玩家输入名字状态（`AwaitingPlayerName`，结果界面 HUD 输入框/按钮），`SubmitPlayerName()` 提交后才落盘一次（空输入写 `NoName`，不用 Windows 账户名；用户 2026-10-24 确认原版为手动输入）；`.gitignore` 排除 `/save/`；自检新增“等待输入、提交前无文件、提交后存档存在/分数/名次/名字正确”断言，并把自检存档隔离到 `save/selftest/`。验证：`--save-tests` 66 项 PASS（原版样本解析、插入边界、往返、损坏/非法 ID、临时目录写读、玩家名 trim/空值 `NoName`、airport1 分 400）；`--mission-tests` 135、`--route-session-tests` 89 PASS；默认 smoke 三套 PASS + `FsSmokeRunner OK`；Godot 4.8 headless `RouteDriveTest PASS` exit 0，日志 `awaiting player name ... (score 400)` → `saved to '…\save\selftest\airport1.sii' (high-score rank #1, score 400, player 'selftest driver')`，写出文件 839 B 与原版样本结构一致（长度差为名字/分数文本）。未实现/未取证：`~index~`、`save_meta_data`、`finished_missions`、评级/时间/乘客/违规完整落盘、`time` 语义；原版存档目录未被写入，待确认后再切换保存位置。

**2026-10-24 高分榜读侧（用户需求：继续执行下一批读榜单和写结果）：** 新增 core `HighScoreBoard`（`SavedMissionIds`/`Load`/`Summaries`/`FormatRows`/`FormatSummary`，空槽 `(empty)`、新保存行 `>` 高亮）与 `MissionSaveStore.ListMissionIds()`；结算面板保存后列出本任务 6 行；新开发场景 `scenes/dev/HighScoreBoardTest.tscn`（`HighScoreBoardScene`：列已保存任务 + 选中任务榜单；env `BUSDRIVER_SAVE_DIR`/`BUSDRIVER_HIGHSCORE_MISSION`，自检 `BUSDRIVER_HIGHSCORE_SELFTEST=1`，截图 `BUSDRIVER_HIGHSCORE_CAPTURE`）；无头命令 `--dump-highscores [mission]`。验证：`--save-tests` 82 项 PASS（新增已保存列表/摘要/行高亮）；`HighScoreBoardTest PASS` exit 0（airport1 400/250、city1 123 播种后读回）；`--dump-highscores airport1` exit 0；`RouteDriveTest PASS` 回归；截图 `recon/highscore-board.png`。仍未写原版存档目录。

### 2.8 原版生成逻辑对照（2026-11-11 追加，Phase 1.5）

> 用户反馈：道路（含 railing、terrain）与 Building 的生成结果仍与原版存在差异；要求**从原版导出含特定验证元素的地图用例**，在 Godot 中加载生成后做对照，逐项复原原版生成逻辑，并纳入项目规划。
> 完整方案、用例矩阵、manifest/目录约定、容差与门禁见 [original-map-parity-plan.md](original-map-parity-plan.md)。

**为什么需要新流程**：现有 `TerrainBoundaryValidator`（bus1 856 组相邻剖面 0 issues）、`JunctionHeightValidator`（117 个 prefab 的原始剖面差异由端点过渡吸收）只证明“我们的数据解释自洽”；`--terrain-tests`/building smoke 只覆盖已写下的规则；`MapDriveTest`/`WorldLoadTest` 截图没有同机位原版基准。因此 M1 的“道路/地形/Building 原版对等”无法仅靠现有自检勾选。

**四步闭环**：

1. **原版用例导出**：原版地图编辑器新建最小地图（一张图只验证一类元素），`Save Map` 得到 `.mbd`（含 40 B 尾块；`Run Map` 起点/编辑器相机可用于复现机位）；编辑器 UI 改不到的字段用 MBD 字节级单字段 A/B 补丁，补丁后必须能被原版重新加载。
2. **原版基准采集**：每个用例保存俯视（editor top_camera）与透视（Run Map 起点/固定视角）基准截图；顶点级差异可用 Ninja Ripper 导出 OBJ（terrain 对照已用过）。固定分辨率/画质/`sun_idx`/`sky_idx` 并记录在 manifest。
3. **Godot 对照生成**：新增 dev 场景按 manifest 把用例目录作为最高优先级只读 VFS 层挂载，全图加载同图；固定机位/光照，关闭交通/车辆/HUD/流式；输出同机位截图与几何指标 JSON（道路列/剖面、terrain 行/噪声/过渡、railing 链段、building piece/链/AABB）。
4. **差异分级与逻辑复原**：按“拓扑/计数 → 位置/形状 → 朝向/选择 → 表现差异”顺序判定；FAIL 项用 REA 反汇编/数据反证定位规则，修复后补合成单测并复跑用例；解不出的标 `UNKNOWN`，不静默放过。

**用例矩阵（详见方案 §3）**：道路/护栏 R1–R9（直线/曲线/短段/5 m 步长/16-8-4 过渡/terrain-only/CityRoad/护栏链/急弯中心线），地形 T1–T5（横断面行/噪声/road-road 过渡/road-prefab 过渡/Prefab 条带），Building B1–B7（分段连续/center-only/legacy base-top-acc/链合并边界/tail/未消费字段/No Acc），组合 C1。首批 R1、R8、T2、B3。

**资产与目录**：原版 `.mbd`、截图、OBJ 一律不入库，放 `recon/parity/cases/<id>/`；仓库只提交 manifest（`docs/parity-cases/`）、工具代码与合成 fixture 回归。原版 golden 由本地有游戏的开发者执行；CI 只跑合成图的不变量检查。

**排期与优先级**：P0 工装 + 4 个冒烟用例（3–5 天）；P1 主体矩阵 + 逐差异复原（1.5–2 周）；P2 组合/边界/证据收口（3–5 天），合计 **约 2–3 个专注周**，并入 Phase 1 验收；优先级 P1（M1 验收），不阻塞 M3 线路玩法。

**门禁**：每个用例 G1 加载、G2 几何容差、G3 同机位人工复核、G4 parity-checklist 证据、G5 合成回归进 smoke、G6 生成文档更新为“已证实/仍未知”。通过后才把 parity-checklist 的 M1-10/11/13/20/21/30 勾选。

---

## 3. 架构与工程规范

### 3.1 分层架构

```
┌──────────────────────────────────────────────┐
│  Game Layer                                   │
│  missions, passengers, scoring, traffic       │  src/game/
├──────────────────────────────────────────────┤
│  Godot Runtime                                │
│  loaders, world, vehicle, ui, audio           │  src/ (loaders, vehicle, roads, …)
├──────────────────────────────────────────────┤
│  Core FS（引擎无关）                           │
│  parsers, units, defs                         │  src/core/fs/
├──────────────────────────────────────────────┤
│  VFS                                          │
│  base/ · base.scs · mod.scs 挂载与覆盖        │  src/core/vfs/
└──────────────────────────────────────────────┘
```

**强制规则：**

1. `src/core/**` 不得 `using Godot`（支持 headless 测试）
2. 所有资源路径经 `IVirtualFileSystem`，禁止散落 `File.ReadAllBytes`
3. 数据（SII/MBD）与表现（Node3D/Control）严格分离
4. 车辆局部坐标：**+Z 前、+X 右、+Y 上**（见 `vehicle-physics.md`）
5. 世界坐标转换统一走 `FsVec`
6. 命名空间：`BusDriver.Core.*` / `BusDriver`（Godot）/ `BusDriver.Game`（玩法）

### 3.2 目标目录结构

```
src/
├── core/
│   ├── fs/              # 现有
│   ├── vfs/             # ScsArchive, CompositeFs, ModLoader
│   ├── game/            # MissionState, Scoring, Timetable（纯逻辑）
│   ├── console/         # 调试控制台核心（Phase 7.0）
│   ├── editor/          # 地图编辑器核心（Phase 7.3）
│   └── i18n/            # 翻译 CSV / 校验 / 伪本地化
├── loaders/
├── roads/
├── vehicle/             # 物理/输入/相机/系统/仪表
├── world/               # BuildingSpawner, PrefabBuilder, BusStopZone
├── console/             # 控制台 Godot 层（UI/hosts/dev）
├── editor/              # 地图编辑器 Godot 层（场景/控制器/属性页）
├── ui/                  # MainMenu, GameHud, MissionSelect, Results, VehicleSelect
├── audio/               # 音频总线/菜单音乐/车辆 3D 声
├── game/                # MissionController 节点侧、存档/加载
├── traffic/             # AI 交通（图/模拟/物理/渲染）
└── tests/
docs/
├── roadmap.md           # 本文档
├── parity-checklist.md  # 对等验收清单
├── vehicle-physics.md
├── vfs.md               # Phase 0（已完成）
├── world-pipeline.md    # Phase 1（进行中）
└── building-generation.md
```

### 3.3 渲染与画质策略

| 模式 | 说明 | 默认 |
|------|------|------|
| **Modern (PBR)** | 自定义 shader：albedo + normal + roughness/metal；动态光影 | 是 |
| **Classic** | 贴近原版：`dif_spec` 简单光照、固定昼夜表 | 否 |

选项入口：`OptionsMenu` → `graphics_profile: modern | classic`

### 3.4 输入设备抽象

```csharp
// 实际接口（2026-11-26，src/vehicle/input/IVehicleInputSource.cs）
public interface IVehicleInputSource {
    string Name { get; }
    bool ProvidesAnalogSteering { get; }
    void Poll(VehicleInputState input, VehicleCommandState commands, float delta);
}
// 实现：GodotVehicleInputSource（键盘+手柄）、ScriptedInputSource（无头/回放）、WheelInputSource（预留）
```

`VehicleController` 通过 `IVehicleInputSource` 轮询，不再直接读 Godot `Input` 单例，支持运行时切换。

### 3.5 测试规范

| 类型 | 入口 | 频率 |
|------|------|------|
| Headless 烟雾 | `FsSmokeRunner` / `dotnet test` | 每次 PR |
| Godot 场景 | `scenes/dev/FsSmokeTest.tscn` 等 | 每周 |
| 对等回归 | `parity-checklist.md` + 原版录像对照 | 每里程碑 |
| 驾驶遥测 | 固定输入序列 → 轨迹 JSON 快照 | M2 起 |

### 3.6 开源与协作（GPL）

- 新增文件头部可选 GPL 版权声明
- 第三方：`SimpleJSON` 等保留原许可说明于 `THIRD_PARTY.md`（后续补充）
- 不接受含原版资产的 PR

---

## 4. 开发节奏说明

- **人力**：个人 + AI Agent，约 **10 小时/周**
- **估算**：下方「周数」为专注工作量，日历时间约 ×1.5（考虑上下文切换与 Agent 往返）
- **策略**：每个 Phase 结束必须有可运行的 dev 场景演示；优先垂直切片（一条线跑通）而非水平铺全

---

## 5. 分阶段路线图

### Phase 0：基础设施与 VFS（约 3–4 周）— **已完成**

**目标**：M0——零配置加载 `base/`，为 `base.scs` 和模组铺路。

| # | 任务 | 交付物 | 状态 |
|---|------|--------|------|
| 0.1 | `IVirtualFileSystem` 接口 | `src/core/vfs/` | ✅ |
| 0.2 | `DirectoryFs` 实现 | 包装现有 `GamePaths` 行为 | ✅ |
| 0.3 | `CompositeFs` 多层挂载 | mod 覆盖 base | ✅ |
| 0.4 | `ScsArchiveFs` | ZIP + HashFS v1 `.scs`（v2 仍留 Phase 5） | ✅ |
| 0.5 | 改造所有资源入口 | `SiiNunit`, `MbdFile`, `Cache`, `DefReader` 走 VFS | ✅ |
| 0.6 | 自动发现 | 游戏目录 `base/` 或 `base.scs`；`mods/*.scs` | ✅ |
| 0.7 | 恢复 headless smoke | `dotnet run` 验证 prefab.def + MBD | ✅ |
| 0.8 | 清理遗留 | 移除断引用场景/GDScript 原型 | ⏳ 部分遗留场景仍在 |
| 0.9 | 文档 | `docs/vfs.md`、更新 `README.md` | ✅ |

**验收**：拷贝 `base/` 到可执行文件旁，不设 `BUS_DRIVER_BASE` 即可运行 `FsSmokeTest` 或 `dotnet run --project tools/BusDriver.Smoke`。

---

### Phase 1：世界管线完整性（约 12–17 周，含 2026-11-11 追加的 1.5 原版生成对照）— **管线可用，接缝/画面/稳定性验收仍在进行（清单 1/25）**

**目标**：M1——完整地图可视化 + 道路可承载车辆。

#### 1.1 PDD / Prefab（Unity 移植）

| # | 任务 | 状态 |
|---|------|------|
| 1.1.1 | 从 Unity 工程提取 PDD 网格生成逻辑 → `PrefabMeshBuilder` | ⏳ 简化版已实现（7 m 平条带 + 节点连接 + 碰撞；`BUSDRIVER_PDD_ROADS=1` 默认关闭）；逐车道/profile 网格未移植 |
| 1.1.2 | `PrefabOriginHandler` 接入 PMD 实例化 | ✅ `PrefabSpawner`（含 PMD 自带碰撞） |
| 1.1.3 | 路口与道路条带衔接 | ⏳ headless 856 组相邻剖面连续；视觉缝隙与碰撞穿越未验证 |

#### 1.2 MBD Origin 全覆盖

| Origin 类型 | 处理 | 状态 |
|-------------|------|------|
| Road | 贝塞尔网格 + 标线 + 碰撞 | ✅ |
| Model | PMD 实例化 | ✅ |
| Prefab | `prefab.def` PMD 放置 | ✅（模板 PMD 自带路面/标线/碰撞；PDD 简化条带默认关） |
| Building | `BuildingSpawner` | ✅（需 `building.def`） |
| BusStop | 模型 + `BusStopZone` Area3D | ✅ |
| MissionModel | 当作 Model + 元数据 | ✅ |
| AnimatedModel | PMG bind 表 + CPU 线性混合蒙皮 + `.pma` 逐骨轨道 | ✅ **已实现并目视验证**：56 B/记录（局部旋转四元数/位移/缩放，通道=PMG 骨骼索引）；每源 mesh 一个 `MeshInstance3D`（跨组三角形只画一次），bind 权重 u8/255；frame-0 装配误差 ≤ 3.8e-6、网格 AABB 修复后截图确认可见 |
| Mover | `MoverDefLoader` + `MoverPath` + 模型/动画装配 | ✅ 按 `moverNum` 实例化（`mover.def` 24 槽 / 12 有模型 / 6 有动画），沿 MBD 节点路径运动（切线 Hermite、`BounceAtEnd`、`delay`、`FollowDir` 使模型 -Z 对准行进方向），并播放对应 `.pma`；`ActiveDay/ActiveNight` 走可注入的 `IsDay`（项目暂无昼夜时钟 → 默认白天）；音频 TODO。验收：26/26 origin 解析到有模型的槽；移动型实测位移非零、静止型 10 s 位移 0；多区块归属 + 引用计数 |
| CutPlane | 调试半透明 box | ⏳（语义已确认：区域 cutter，非渲染裁剪） |
| City / QuestPoint / NoWeather | `WorldRegistry` 注册 | ✅ 无几何 |
| MissionPoint（`0x05`） | `MissionPointOriginHandler` → `WorldRegistry.MissionPoints`（无几何） | ✅ 解析 + Handler + 回归测试 |

`WorldChunkManager` 分块异步加载已替代 `MaxOrigins=300` 限制（`MbdSceneBuilder.MaxOrigins` 已废弃）。

#### 1.3 道路与地形物理

| 项 | 状态 |
|----|------|
| 路面 `StaticBody3D` + `ConcavePolygonShape3D` | ✅ |
| 碰撞层 `road` / `terrain` / `vehicle` / `trigger` | ✅ |
| 车辆 `VehicleGroundMask`（road \| terrain） | ✅ |
| 道路标线（无碰撞条带） | ✅ |
| 道路/路口植被（billboard + 假阴影） | ✅ 实现（全图 14,575 实例，`VegetationAudit` PASS；待原版逐点对照，见 [vegetation-generation.md](vegetation-generation.md)） |
| 路口/接缝碰撞连通性（prefab 路面 ↔ road 路面） | ⏳ 无穿越/高度断言（M2 驾驶前需补，1–3 天） |

#### 1.4 材质与 PBR 管线

| # | 任务 | 状态 |
|---|------|------|
| 1.4.1 | `MatMaterialFactory`：albedo + normal + alpha cutout | ✅ 部分（ORM 近似） |
| 1.4.2 | Modern shader（`shaders/materials/*.gdshader`，14 有效族 / 20 个 shader） | ✅（`world_pbr.gdshader` 已无引用） |
| 1.4.3 | Classic 分支（`StandardMaterial3D`） | ✅ 启发式；无 UI 切换（仅 `BUSDRIVER_GRAPHICS_PROFILE`） |
| 1.4.4 | `Mission.sun_idx` / `sky_idx` → 昼夜天空 | ⏳ 未接线；天空三档 `SkyboxController` 与夜灯已实现 |
| 1.4.5 | 色彩 / 雾标定 | ✅ AgX + 半雾 555 m 匹配；未做像素级差分 |

#### 1.5 原版生成逻辑对照与用例验证（2026-11-11 追加）

> 用户需求：道路（含 railing、terrain）与 Building 生成仍与原版有差异，需要从原版导出含特定验证元素的地图用例，在 Godot 加载生成后对照，复原原版生成逻辑。方案与用例矩阵见 [original-map-parity-plan.md](original-map-parity-plan.md)，状态说明见 §2.8。

| # | 任务 | 状态 / 交付物 |
|---|------|---------------|
| 1.5.1 | 用例 manifest 与目录约定 | ⏳ `docs/parity-cases/*.json` + `recon/parity/` 本地资产布局；原版 `.mbd`/截图/OBJ 不入库 |
| 1.5.2 | 原版用例导出与基准采集 | ◐ R8（护栏）、T2（噪声）、B3（legacy 复合楼，含 `B3_noacc`/`B3_flagonly` 字节补丁 A/B）、R5（道路过渡）已导出并捕获且对拍通过；其余用例待导出 |
| 1.5.3 | Godot 对照场景与指标 dump | ◐ `ParityCaseTest.tscn`（`BUSDRIVER_PARITY_MAP`/`_DUMP`，逐 origin 世界坐标顶点 JSON）已可用；VFS 叠加与固定机位截图仍未接 |
| 1.5.4 | 对照器与合成回归 | ◐ `recon/parity/compare_capture.py`（AABB 过滤、双向最近点、逐 mesh、额外 draw 诊断）+ 索引对齐/逐件拟合脚本；未接 manifest 判定与 smoke |
| 1.5.5 | 主体用例矩阵 | ◐ R8 全中（护栏 0.0000 m）、B3 legacy 复合楼 3 变体全中（3805/3805 与 3964/3966 均为 0.0000）、R5 道路/地形/路缘/人行道/中央带 0.0000 m、T2 噪声 168/168；R2–R7/R9、T1/T3–T5、B1/B2/B4/B6/B7 未做 |
| 1.5.6 | 门禁与证据回写 | ◐ M1-10（道路过渡）、M1-13（护栏）、M1-30（Building + `No Acc`）已回写证据与残余；G1–G6 判定流程未落地 |

**排期**：P0 工装 + 4 个冒烟用例 3–5 天 → P1 主体矩阵 1.5–2 周 → P2 收口 3–5 天，合计约 **2–3 个专注周**。前置：用户可用原版编辑器；不阻塞 M3 线路玩法，但阻塞 M1 原版对等勾选。

**验收（Phase 1.5）**：每个用例同图同机位对照；拓扑/计数/朝向/选择必须完全一致，剖面/基点/接缝在 [original-map-parity-plan.md](original-map-parity-plan.md) §6 容差内；未解项标 `UNKNOWN` 并记录证据面，不以自检代替原版对照。

**验收**：`bus1.mbd` 全量加载（`MapDriveTest` 全图模式 `BUSDRIVER_MAP_LOAD_ALL=1` / `SpawnAllChunksOnReady`）；`MapDriveTest` 在地图上行驶不坠落；Prefab 路口无明显断裂 — **后两项待正式 parity 勾选**。默认开发场景已改为按范围流式加载（512/768 m），启动与内存开销大幅下降。

---

### Phase 2：车辆、镜头与输入（约 6–8 周）— **驾驶系统与车辆功能大部分完成（清单 13/26）**

**目标**：M2——真实巴士可驾，镜头与原版一致。

| # | 任务 | 状态 |
|---|------|------|
| 2.1 | `DriveableVehicleData` 字段全覆盖 | ⏳ 数据类全字段解析；`VehiclePhysicsBridge` 已桥接发动机/变速箱/制动/底盘/Pacejka（含单位标定），质量/轴荷仍用预设 |
| 2.2 | 车门/灯光/雨刷 | ✅ 状态机完成：车门联锁+PMA、雨刮四档、大灯三档/转向灯/双闪/刹车灯/倒车灯；`VehicleSystemsTest` 89 项（S6 时 103 项）PASS |
| 2.3 | 后视镜 | ✅ 已落地：`VehicleMirrorRig` 双 SubViewport（ghud PIP，层 8），**默认关闭、会话级 cvar**（`g_show_mirrors=0`，F9 不落盘），可见性 F9 覆盖 > 转向灯按侧 > 关；镜内专用 Environment（关 SDFGI/SSAO/SSIL/SSR/glow/雾，`Far=300`），行驶 1080p Alternate +0.23 / Full +0.42 ms（全关 0 成本）；翻转规则 APPROX、无真实反射（见 `vehicle-mirrors.md`） |
| 2.4 | 镜头对等验证 | ⏳ `VehicleMultiViewCamera` 8 模式可用，未与原版叠比 |
| 2.5 | `IVehicleInputSource` | ✅ 键盘+手柄 / 脚本 / 方向盘预留；`GodotVehicleInputSource` 为默认 |
| 2.6 | `WheelInput` 预留 | ✅ `WheelInputSource`（角度→转向、踏板、FFB 扭矩回填、`SteerWheelRangeDegrees`） |
| 2.7 | 操控曲线 | ✅ Simulation-first：非线性速度敏感转向 + 回正/反打 + 载荷敏感轮胎 + 松弛 + 变矩器 + 气压制动 + ABS/ASR |
| 2.8 | 仪表盘 | ✅ `VehicleDashboardHud`（速度/转速/挡位/气压/缓速器/警示灯/车门灯光状态） |
| — | 自定义物理 + `VehicleLoader` + 地图驾驶 | ✅ `MapDriveTest`、`VehicleLoadTest` |
| — | **真实驾驶系统无头验收**（2026-10-20 追加） | ✅ `VehicleDynamicsTest` T1–T8 与 `VehicleSystemsTest` 40 项（S6 时 53 项）全 PASS；见 `driving-simulation.md` §9 |

**验收**：3 款车型驾驶手感主观一致；7 种相机视角与原版位置偏差 < 5cm（或 FOV 一致）。
**2026-10-20 偏差说明**：用户明确要求"原版手感糟糕，做成更真实/更有模拟性的驾驶系统"，因此调整验收目标为
**Simulation-first**（物理量可测、辅助可关），M2-10 / M2-44 两项原版对等目标保持未勾选并记录偏差。

---

### Phase 3：游戏核心循环（约 12–16 周）— **进行中（首条公交线运行时切片已实现）**

**目标**：M3——垂直切片：一条公交线 + 一条监狱线完整可玩。

> **就绪度（2026-11-26 复跑）**：`src/core/game/` 任务数据层（真实数据 42 条路线、`airport1` 5 站装配、`MissionDataTests` 226、`--dump-missions` / `--dump-route` CLI，数据管线已打通 `bus_line_data.node_index ↔ BusStop.stopID ↔ BusStop.nodeIndex ↔ MBD node`）。运行时：`RouteSession` / `ScoreLedger` / `RouteDebriefing`（引擎无关）、`RouteDriveTest.tscn` + `RouteDriveController`（Godot 侧），`BUSDRIVER_ROUTE_SELFTEST=1` 的 schoolbus2 自检完成停靠/上下客/评分/结算并 PASS（总分 2140）；`RouteSessionTests` 91 项、`MissionDataTests` 226 项回归通过。准点分公式（`trunc(floor(100·pow(1−q,1.5)+0.5)`）、事件分值、缺时间线路不进行倒计时、缺图标不进线路菜单已按 recon/用户规则实现。选关/结算 UI 与音频已落地；仍缺：评级阈值映射、原版金标与逐项验收、监狱线玩法差异（直升机拾取）。设计见 [vehicle-route-driving-design.md](./vehicle-route-driving-design.md)。

#### 3.1 任务框架

```
MissionController (abstract)
├── BusLaneMissionController   # bus_lane_mission_ctrl
└── PrisonMissionController    # prison_mission_ctrl
```

状态机：

```
Idle → LoadMap → SpawnVehicle → Briefing → EnRoute
  → ApproachStop → Stopped → Boarding → Depart
  → ... → MissionEnd → Score → ReturnMenu
```

> **2026-11-26 核对**：上述 `MissionController` / `BusLaneMissionController` / `PrisonMissionController` 抽象类**尚未落地**（代码中不存在）；实际由 `MissionControllerKind` 枚举 + `RouteSession`（`Idle/EnRoute/AtStop/Finished`）+ `RouteDriveController` 实现，公交线与监狱线共用该时钟。

#### 3.2 子系统

| 子系统 | 数据源 | 职责 |
|--------|--------|------|
| TimetableEvaluator | `Mission.driving_times`, `bus_stop_times` | 准点/奖金时间 |
| PassengerSystem | `entering_passengers`, `max_leaving_passengers` | 上下客计数与动画 |
| StopDetector | MBD `BusStop` + `BusStopZone` | 停靠判定 |
| ScoringSystem | `HighScoreData` | 罚分/评级 |
| TrafficSpawner | MBD `NoTraffic` 标志 | 基础 AI 车辆 |

#### 3.3 监狱线差异

- 单独梳理 `prison_mission_ctrl` 规则（安检、路线限制等）
- 与公交线共用框架，覆写 `OnStop` / `OnViolation` 钩子

**验收**：各选 1 条公交线 + 1 条监狱线，从头到尾完成，评分与原版规则一致（用原版存档/录像对照）。

> **评分进度（2026-11-14，S0 完成 / S1 基本完成 / S2 部分完成 / S3 完成 / S4 部分完成 / S5 部分完成并阻塞）**：`ScoreEvent` 已扩展为原版完整 `0x00`–`0x16` 23 事件，新增 `ScoreEventCatalog`（分值/变量分/质量比例/冷却/一次性/条件/证据等级）、`MissionScoringPolicy`（公交线全放行 / 监狱线白名单）与账本事件日志；`RouteDebriefing.FinalScore` 贯通结算、HUD、高分榜与存档，修复结算面板显示 `0/1` 而非最终分的 bug。S1 接入错误停站 `0x00`（每站计数 ×`−100`，同站升级）、碰撞 `0x0C`（仅 AI 交通层刚体、`0.1 m/s` 门槛、5 s 锁定、质量 `0.2/0.4`）与信号事件 `0x0E/0x0F`（`TrafficRuleTracker` 从车道图预计算路口 approach 表做停止线越线检测，相位复用 AI 信号灯控制器，bus1 实测 `approaches=379 plans=70`；自检打印 `approaches=379 crossings=0`），HUD 给出提示。S2 落地结算分类明细：`RouteDebriefing` 新增误停/碰撞/违规/晚点/里程分项，`ResultView` 展示 6 行本地化明细（12 语言 `ui_debrief_breakdown_*`）。S2 更新（2026-11-13）：按用户提供的原版实机结算截图（m02237/m02238）把结算面板重排为四行双列 + 独立总分框，落地 `TotalScore = 乘客数×50 + 准点百分比×10 + FinalScore`（实测 1960 = 1000 + 740 + 220），结算/榜单/存档改用总分、HUD 运行中仍显示驾驶分（对应原版顶栏「总分」），评级仍 unknown（截图无评级 UI）；`DebriefingText` 柴油 5 行 / 电动 7 行，12 语言键调整（新增 `ui_debrief_punctuality` / `ui_debrief_total`）。S4 放开监狱线装配：`prison1/3/4` 真实线路（13/11/8 站、`vehicle.jail1`、无时刻表）通过，稀疏 `entering_passengers` 补 0（inference），监狱策略在真实线路上端到端验证并用全事件扫描锁定接受集合；`prison1` 已在 `RouteDriveTest` 端到端自检 PASS（13 站服务、`approaches=379 crossings=4`，信号事件触发但被监狱白名单拒绝），能量/depot 断言按控制器跳过（原版监狱控制器无充电循环），出生位姿顶地图网格的已知问题记录在计划文档；2026-11-13 按 `0x4E2EB0` 反编译观察补上监狱专属结算行——Prison 结算面板省略乘客行（柴油 4 行 / 电动 6 行），`prison1` 端到端总分 2200（乘客 0 + 准点 1000 + 驾驶 1200）；2026-11-13 再按 `FUN_004e27f0` 证据把监狱到站改为 checkpoint drive-through（进入半径即清点、无停靠/车门/等待，12 个 checkpoint 依次 `+100`）。2026-11-14 再落地监狱偏航 `0x0A` 罚分（距 waypoint >200 m 计时 10 s）；同日反编译 `FUN_004e3730` 把 waypoint 改为沿 quest 折线推进的 chase 标记（速度 ±5 m/s、上限 25，`prison1` 自检总分 2200、标记 segment=3/62），`--scoring-tests` 463。2026-11-14 进一步把 MBD `quest_point_item`（origin 0x0D）按 mission name 装配进 `RouteDefinition.QuestNodeIndexes`/`QuestPointPositions`（prison1/3/4 = 63/40/133 节点，直升机拾取玩法未实现）。S3 存档/榜单完善：原版实机存档 `time` 为空串故写入保持空 `time`、存档三字段格式不扩展、LF/BOM/未知 unit 等旧档变体兼容、在真实原版形状文件上插入新分不清除旧行。S5 产出事件级对等报告（`docs/scoring-parity-report.md`）：23 事件逐条证据等级与实现状态（已实现 11 条运行时事件、11 条部分实现、0 条冒充）、质量/准点/里程/白名单/存档对照、金标缺口与采集计划。验证：`--mission-tests` 226 checks、`--scoring-tests` 463 checks、`--save-tests` 94 checks、`--route-session-tests` 91 checks、`--i18n-tests` PASS (215)、默认 Smoke、`RouteDriveTest` 自检（schoolbus2 总分 2140 / prison1 总分 2200）、`UiResultPreview` PASS (84) 与 `UiGameHudTest` PASS (45)。仍缺：`0x0B` 等 inference 事件触发源（S1 余项，证据不足保持中立）、评级映射（S2，阈值 `{2,20,200,2000}` 未取证，四常量已收 `src/core/game/MissionRating.cs`）、监狱线玩法差异（S4 余项，专属结算行已落地）、原版金标录像/操作序列对照（S5 余项）。2026-11-14 把 quest 点数据接入 `RouteDriveTest` 自检（prison1=63 / 公交线=0），并反汇编 `FUN_004e3730`/`FUN_004e3e00` 确认 quest 路径是脚本化 chase 标记（不产生评分事件）；同日为 Prison 线路新增 `PrisonQuestMarker` 可视化信标（跟随 chase 标记位置，替代原版 `0x56F980` HUD 指向，不参与计分，`RouteDriveTest` 断言 beacon 位置与标记一致）。剩余 4 项均依赖原版运行时证据（完整任务录像/操作序列、监狱结算截图、可选评级画面），所需产物与拿到后的对照步骤见 [scoring-parity-report.md](./scoring-parity-report.md) §10；2026-11-14 已用外部内存探针直接采样原版计分计数器（实测 `0x02 −80`、`0x0E −200`、`0x0C −100`、`0x09 +10`，奖励侧含非整数 variable 事件），并用 `add_score` 钩子取得 id 级事件序列（`0x03/0x07/0x16/0x01/0x02/0x05/0x0C/0x0D/0x10/0x11/0x12/0x14/0x09` 实测；`0x01` 确认为「值×−90」变量分并修正目录；32 条真实事件序列已回放进 `ScoringTests`，并据「两次 `0x07` 相隔 0.9 s」移除账本 5 s 冷却假设；2026-11-14 返回地址钩子定位 `0x05/0x15/0x16` 发出点（`0x49A0DD`/`0x4E231A`/`0x4E241E`），并更正 CSV 十进制误读（`21/22` → `0x15/0x16`、`16`×9 → `0x10`×9，回放断言更新为 363），2026-11-14 又按 `FUN_004e2150`/`FUN_004e20f0` 反编译把 `0x15` 停靠精度奖励落地（到站触发，项目定义；`--scoring-tests` 463）），方法与限制见 §10.5/§10.6。2026-11-14 进一步把 `add_score` 钩子与计分计数器放在同一次原版运行中采样，账本回放与零售累加器逐项一致（12 条事件：bonus 406.402/8、penalty −50/1），并据此删除 `0x10` 的质量比例推断（`--scoring-tests` 463）。2026-11-14 按 `FUN_004f7290`/`FUN_004801e0` 反编译把 `0x03` 落成撞击累积器（平方接触量度累加、超 0.5 发 −40 并重置 −10，`RouteSession.ReportImpact` + 场景碰撞接线，能量尺度项目定义，`--scoring-tests` 463）。2026-11-27 玩法收口：冲站/容量遗留 `0x01`、信号 approach `0x07/0x09` 已接线（触发项目定义、分值 observed），结算分类明细 6 → 7 行（新增 `ui_debrief_breakdown_skipped`），评级四常量收进 `src/core/game/MissionRating.cs`（映射仍 unknown、不显示不落盘）；`RouteDriveTest` schoolbus2 2140 PASS、`long1`（`BUSDRIVER_TRAFFIC=0`）PASS 且 stop#2 实测 sun/sky=8，`--route-session-tests` 148、`--scoring-tests` 477、`UiResultPreview` 85。计划见 [scoring-development-plan.md](./scoring-development-plan.md)。

---

### Phase 4：UI 与音频（约 8–10 周）

**目标**：M4——主流程无需 dev 场景。

#### 4.1 UI（Godot 重制 + 数据绑定）

| 界面 | SII 数据源 | 策略 |
|------|-----------|------|
| 主菜单 | `MainMenu`, `IntroMenu` | 现代化布局，保留菜单结构 |
| 任务选择 | `MissionSelection` | 绑定 tier/rank/描述 |
| 游戏 HUD | `GameHud` | 速度/时间/下一站/乘客 |
| 地图叠加 | `UiMap` | 线路叠加层 |
| 选项 | `OptionsMenu` | 画质/操控/音频配置 |
| 结算 | `HighScoreDataTable` | 分数与排行 |

从 Unity 旧工程移植 UI 逻辑作为布局与数据绑定参考。

> **状态（2026-11-11）**：UI 部分已实施（M0–M5），见 [ui-development-plan.md](ui-development-plan.md)。主菜单/Intro/任务选择/Loading/HUD/暂停/UiMap/结算/高分榜/选项与 12 语言（含伪本地化截图矩阵）均已落地，音频总线 `Master`/`Music`/`SFX` 已接入（M1）。§4.2 的完整音频层（3D 声场、混响、动态范围）仍按原排期。

#### 4.2 音频

| 层 | 内容 |
|----|------|
| 基础 | `SoundGroupData` → 引擎/制动/环境/乘客音效 |
| 扩展 | 3D 定位、内外声场切换、音量分组、可选 Reverb |
| 现代 | 动态范围压缩选项、独立通道音量 |

**验收**：启动 → 选关 → 游戏 → 结算 → 返回，全程 UI + 音频；无 dev 场景依赖。

---

### Phase 5：scs 归档、模组与多平台（约 6–8 周）

**目标**：正式数据包形态 + 模组 + 跨平台验证。

| # | 任务 |
|---|------|
| 5.1 | `ScsArchiveFs` HashFS v2（GDeflate）支持 | ✅ 已完成（v1 亦完成，见 `vfs.md` / `scs-hashfs-v2.md`） |
| 5.2 | `mods/` 目录扫描，挂载顺序与覆盖规则 |
| 5.3 | 模组清单 UI（可选） |
| 5.4 | Windows / Linux 导出验证 |
| 5.5 | 输入设备在各平台映射表 |
| 5.6 | 性能：地图分块流式 + 静态网格合并 + LOD |

**验收**：仅放 `base.scs` + 可选 `mods/*.scs` 即可运行 M4 全流程。

---

### Phase 6：画质增强与发布准备（约 4–6 周）

**目标**：M5——增强模式值得开启，GPL 发布就绪。

| # | 任务 |
|---|------|
| 6.1 | PBR 全面启用：阴影、SSAO、Bloom、抗锯齿 |
| 6.2 | Classic 模式回归测试 |
| 6.3 | `parity-checklist.md` 全勾 |
| 6.4 | GPL LICENSE + THIRD_PARTY.md + 贡献指南 |
| 6.5 | 发布包：引擎 + 文档，不含 base |

---

### Phase 7：原版工具与持久化（约 10–14 周）— **进行中（2026-11-26：7.0 完成；7.1/7.2 部分；7.3 E1–E7）**

**目标**：M6——补齐原版工具链与数据持久化：反引号调试控制台、地图编辑器、任务结果存档、设置持久化。

> **排期建议**：7.0 控制台是编辑器与后续调试的基础设施，建议随 Phase 2 收尾就做；7.1/7.2 分别与 Phase 3（评分/结算）和 Phase 4（Options UI）合并；7.3 编辑器在 M3 垂直切片跑通后启动（可早于 Phase 5/6，或与 Phase 5 并行）。

#### 7.0 调试控制台（反引号键，3–5 天）

| # | 任务 | 说明 |
|---|------|------|
| 7.0.1 | 控制台 UI + 开关 | **完成（2026-10-25）**：反引号（原版 `grave`）切换；`g_console` 默认 0、面板预创建隐藏、`g_console=0` 时 toggle 打印原版文案 `[ui] (t) console:system_02 could not be created/found`；打开锁输入（`InputLocked`）；布局按 `console.sii` 的 logview/historyline/version（顶部面板、20 px 输入行、右端版本行、半透明黑底 alpha 182）；`g_minicon` 顶部日志小条（依赖 `g_console=1`）。见 [debug-console.md](debug-console.md) §3/§4 |
| 7.0.2 | 命令与 cvar 系统 | **完成（2026-10-25）**：原版 37 条命令全部注册（`exec`/`ui`/`cvar`/`bind_*`/`mm_*`/`g_*`/`phys_info` 等），60 个静态 cvar 默认值与 flags 对齐；未知命令 `[cmd] '%s' - unknown command`；`map`/`edit`/`preview`/`g_path` 为显式未实现提示，`set`/`s_info` 保持原版空 stub，`gps`/`sleep`/`wakeup` 不注册；`config.cfg` 读/原子写回。见 [debug-console.md](debug-console.md) §5/§7 |
| 7.0.3 | 历史与补全 | **完成（2026-10-25）**：`/home/.history.sii`（`ui::history_storage`，25 条、丢最旧、不去重）读写；Up/Down 召回；Tab 命令名补全（唯一候选替换、多候选公共前缀+打印候选）。见 [debug-console.md](debug-console.md) §4/§7 |
| 7.0.4 | 开发扩展命令 | **完成（2026-10-25）**：`IConsoleCommandModule` + `DebugConsole.RegisterCommand(help/usage/privileged)` 运行时扩展；车辆/世界 provider 接口（`IVehicleConsoleHost`/`IWorldConsoleHost`）与 `vehicle`/`unstuck` 扩展命令；`help`/`clear` 移植扩展；`privileged` 命令分级与绑定来源校验。见 [debug-console.md](debug-console.md) §5.3/§6 |
| 7.0.5 | 测试 | **完成（2026-10-25）**：核心无头测试 `dotnet run --project tools/BusDriver.Smoke -- --console-tests`；`scenes/dev/DebugConsoleTest.tscn` 24 项无头自检（`BUSDRIVER_CONSOLE_SELFTEST=1` → `DebugConsoleTest PASS`，exit 0/1）+ `BUSDRIVER_CONSOLE_CAPTURE=<png>` 可视截图。见 [debug-console.md](debug-console.md) §8 |

#### 7.1 任务结果存档（约 1–2 周，随 Phase 3/4）

| # | 任务 | 说明 |
|---|------|------|
| 7.1.1 | 存档格式 recon | `/home/save/` 目录结构、`~index~`、`!desc.sii`、unit 字段（`save_meta_data`/`high_score_data`/`finished_missions`）与写回规则。**首版已取证（2026-10-24）**：每任务 `/home/save/<mission>.sii` 一个 `high_score_data_table`（`data_table: 6`）+ 6 个 `high_score_data`（`player_name`/`time`/`score`）、CRLF/空串 `""` 格式、`FUN_0049c110` 降序插入规则、`FUN_0046f1e0` 路径拼接；`~index~`/`!desc.sii`/`save_meta_data`/`finished_missions` 仍未取证 |
| 7.1.2 | 存档服务 | 引擎无关 `SaveGame`（槽位/元数据/任务结果/高分/已完成任务/解锁）；文本 SII 读写（补齐 `SaveMetaData(Table)` 数据类）。**首版（2026-10-24）**：`SaveDataException`/`HighScoreEntry`/`HighScoreTable`/`MissionSaveStore` + `SiiNunit.ParseText`；仅 high-score 表，槽位/元数据/解锁未实现 |
| 7.1.3 | 任务结果落盘 | 任务结束写入分数/评级/时间/乘客/违规记录；高分榜与 tier/rank 解锁联动。**首版（2026-10-24）**：任务结束把 `ScoreLedger.FinalScore` 写入 high-score 表（非正分/低于全部不写）；评级/时间/乘客/违规/解锁未实现 |
| 7.1.4 | UI 接驳 | MissionSelection 已完成标记、结算页写分、高分榜读取 |
| 7.1.5 | 验收 | 与原版存档字段语义对照；连续 3 任务 + 重启后状态保留 |

#### 7.2 设置与绑定持久化（3–5 天，随 Phase 4 Options UI）

| # | 任务 | 说明 |
|---|------|------|
| 7.2.1 | 配置 recon | `/home/config.cfg` 语法与 cvar 默认值；`/autoexec.cfg` 的用途与加载顺序 |
| 7.2.2 | ConfigService | 启动读取 → 应用 → 退出/修改时写回；缺省值、未知键保留、损坏回退 |
| 7.2.3 | 按键绑定 | game/user bindings 读写（`bind_cmd`/`bind_imp`/`unbind_*` 语义）；键盘/手柄 profile |
| 7.2.4 | Options UI 接驳 | 图形 profile（Modern/Classic）/显示/音频/操控/语言页与 cvar 双向绑定 |
| 7.2.5 | 验收 | 重启后配置与绑定保持；删除/损坏配置文件可回退默认；与原版 config.cfg 字段对齐 |

#### 7.3 原版地图编辑器（约 6–10 周，最大块）

| # | 任务 | 说明 |
|---|------|------|
| 7.3.1 | 编辑器 recon（P0） | 入口/启动方式、完整快捷键表、菜单命令、保存写侧字段顺序、`Services point` 私有类型；证据面：exe `.rdata` 内嵌配置、`base/ui/editor/*`、`.mbd` 尾块与口令 |
| 7.3.2 | MBD 读写保真（P0） | 扩展 `MbdFile`：读取并原样保留/写回**尾部 40 B 编辑器块**（3×f32 + leet 口令 `3d1t0rh34d3r` + 4×f32）；`SaveToFile` 后逐字节往返测试（bus1 全量 + 10 张地图 + `opalin/new1.mbd`）；未知/编辑器私有类型透传策略 |
| 7.3.3 | 编辑数据模型（core） | item/节点 CRUD、属性编辑（`Item/Node Properties`）、移动/吸附/复制粘贴（`~clpbrd.mbd`）、Undo/Redo（可后置）；引擎无关，可无头测试 |
| 7.3.4 | 编辑器 UI（Godot） | 自由相机/选择/框选/节点连接；移植 `editorhud.sii` + `editorhelp.sii` 布局与图标；文件对话框（打开/保存 `*.mbd`/导入） |
| 7.3.5 | 保存 / 导入 | 保存回 `base/map/*.mbd`（或用户目录）；导入外部/旧地图（`Import` 语义待取证）；Prefab 兼容检查（原版 `The new prefab is not compatible…`） |
| 7.3.6 | 验证 | ① 打开全部 10 张地图不崩；② 编辑后保存 → 正常加载；③ 原版游戏可再次打开保存结果（尾块/口令正确）；④ 无头往返与 UI 冒烟 |
| 7.3.7 | 与玩法联动 | 任务/路线数据（MBD `node_index`、BusStop、Mover）可在编辑器中查看；保存后 `--mbd-tests`/`MapDriveTest` 回归 |

> **执行方案**：[map-editor-development-plan.md](map-editor-development-plan.md)（2026-10-28）：批次 E0–E6、G-A 字节保真 / G-B 编辑保真 / G-C 原版可再打开三层门禁、`--mbd-editor-tests` 与 `MapEditorTest` 自检矩阵、B1–B7 取证缺口与回退策略。

**验收**：M6 全项（见 `parity-checklist.md`）；编辑器保存的地图可被移植版正常加载、可被原版再次打开编辑。

---

## 6. 总体时间线（参考）

以 10h/周估算，含 Agent 协作开销：

| Phase | 专注周数 | 大约日历 |
|-------|----------|----------|
| 0 基础设施 | 3–4 | 1 个月 |
| 1 世界管线（含 1.5 原版生成对照） | 12–17 | 3.5–4.5 个月 |
| 2 车辆镜头 | 6–8 | 2 个月 |
| 3 游戏循环 | 12–16 | 4–5 个月 |
| 4 UI 音频 | 8–10 | 3 个月 |
| 5 scs/模组/平台 | 6–8 | 2 个月 |
| 6 增强/发布 | 4–6 | 1.5 个月 |
| 7 工具/持久化 | 10–14 | 2.5–3.5 个月 |
| **合计** | **61–83 周** | **约 15.5–21 个月** |

建议并行策略：Phase 1 后期可启动 Phase 2 车辆调校；Phase 3 垂直切片优先于 Phase 4 全 UI；Phase 7 的 7.0 控制台随 Phase 2 收尾、7.1/7.2 并入 Phase 3/4、7.3 编辑器在 M3 后启动。
Phase 1 于 2026-11-11 追加 §1.5 原版生成对照（2–3 个专注周），Phase 1 由 10–14 → **12–17 周**，总工期由 59–80 → **61–83 周**（约 15.5–21 个月）。

> **实际进度（2026-10-21）**：Phase 0 实现完成（清单 0/7）；Phase 1 世界管线可用（清单 1/25）；Phase 2 驾驶系统与车辆功能大部分完成（动力学 8/8 + 车辆功能 40/40（S6 时 53/53），清单 13/26）；Phase 3 首条公交线运行时切片已实现（数据层 + `RouteSession`/`ScoreLedger` + `RouteDriveTest`/`RouteDriveController`/`RouteHud`，airport1 无头自检 PASS），验收项仍未开始。下一交付为选关菜单/正式 UI/监狱线与评分对等补全，执行顺序见 §2.7。以上参考工期未经剩余工作重新估算，不是交付日期承诺。

---

## 7. 优先级总览

```
P0（当前交付）
  airport1 任务数据管线 → 任务启动 → 停靠/上下客/时刻表/基础结算
  沿线路验证接缝/坡道/流加载帧时，排查退出资源释放

P1（首条线之后与验收补齐）
  监狱线 + 评分对等，完成 M3 完整范围
  原版地图用例对照与生成逻辑复原（道路/护栏/地形/Building，Phase 1.5；M1 验收前置）
  M1/M2 验收：画面对照、后视镜、相机、手柄与多车型
  Phase 7.0 调试控制台（可按调试需要提前，不是任务数据前置条件）

P2（完整游戏）
  Phase 3 全任务
  Phase 4 UI/音频
  Phase 7.1 任务结果存档（并入 Phase 3/4）
  Phase 7.2 设置/绑定持久化（并入 Phase 4）
  Phase 7.3 原版地图编辑器（M3 后启动，可先做只读浏览）

P3（发布形态）
  Phase 5 scs/模组/多平台
  Phase 6 PBR 增强与 GPL 发布
```

---

## 8. 风险登记

| 风险 | 影响 | 缓解 |
|------|------|------|
| PDD 移植复杂度超预期 | M1 延期 | 先支持直线路口，复杂路口迭代 |
| ~~AnimatedModel 格式不明~~ | Mover/动画缺失 | **已解除**（2026-10-16 已确认）：动画是独立 `.pma`（版本 3/帧数/骨骼数/时长/每帧时间），unit 属性 4 个；剩余工作是移植播放，不再是"格式未知" |
| scs 格式文档不足 | Phase 5 阻塞 | Phase 0–4 继续用 `base/`；参考 SCS Wiki |
| 单人 10h/周精力有限 | 整体延期 | 垂直切片；Agent 分模块并行；严格 Phase 验收 |
| 监狱线规则文档少 | M3/M4 评分争议 | 用原版录像/存档做黄金对照 |
| GPL 与第三方库 | 合规 | 整理 `THIRD_PARTY.md`（已有）；注意 Godot 引擎许可与 GPL 联动 |
| 路口接缝碰撞/高度未验证 | M2 驾驶可能颠簸/卡住 | 无头断言 prefab↔road 接缝 + `MapDriveTest` 脚本化穿越，Phase 1 收尾（1–3 天） |
| 道路/护栏/地形/Building 生成逻辑缺少原版基准 | M1 无法签收；后续地图画面/碰撞返工 | 2026-11-11 立项 Phase 1.5：原版导出最小用例 + 同机位截图 + 几何 JSON 对照，G1–G6 门禁；见 [original-map-parity-plan.md](original-map-parity-plan.md) |
| 原版对照资产不可入库、CI 无法跑原版 golden | 证据不可复现、回归靠人工 | 原版 `.mbd`/截图/OBJ 只放 `recon/parity/`；仓库提交 manifest + 合成 fixture，CI 跑不依赖原版资产的不变量检查 |
| 文档与代码漂移 | 误导排期与后续会话 | 2026-10-21 同步路线图、清单、README、世界管线与线路设计；汇总应按实际勾选计数，实现自检与原版对照分别注明 |
| MapStreamTest 退出仍报 PagedAllocator / RID / ObjectDB 资源占用 | 生命周期未完成验收，可能掩盖卸载问题 | 自检 PASS 仅证明范围加载/卸载断言；单独排查退出清理和引用持有，再验证重载及长时间内存趋势 |
| 382 条 nullable warning 无门禁 | 真回归被警告淹没 | 对 `units` / `third_party` 加 NoWarn 或分批补 `?`；后续加 CI 门禁 |
| 行驶中 chunk 流 hitch 未测 | M2 驾驶体验 | `MapDriveTest` 默认已按范围流式加载（512/768 m，可用 `BUSDRIVER_MAP_STREAM_LOG=1` 观察）；仍需在行驶路径上补帧时采样 |
| 原版编辑器写侧行为未取证（入口/命令表/保存字段序/`Services point`） | Phase 7.3 可能延期或保存不兼容 | 先做 MBD 读写保真与只读浏览器，编辑功能按取证逐项开放；保存必须过"原版可再打开"门禁 |
| 存档/配置路径与格式未取证（`/home` 映射、`config.cfg` 语法、save 目录结构） | Phase 7.1/7.2 返工 | 先按字段语义实现自有格式并留迁移层，再对齐原版文件；用原版存档/配置做黄金样本 |
| 编辑器保存破坏原版兼容性（缺 40 B 尾块/口令、字段顺序） | 地图无法被原版打开 | `MbdFile` 保留尾块 + 10 张地图逐字节往返测试；保存后双端加载验证 |

---

## 9. 相关文档

| 文档 | 说明 |
|------|------|
| [parity-checklist.md](./parity-checklist.md) | 里程碑验收勾选清单 |
| [vfs.md](./vfs.md) | VFS 挂载与 `.scs` 支持 |
| [world-pipeline.md](./world-pipeline.md) | 地图分块加载与 Origin Handler |
| [map-editor-development-plan.md](./map-editor-development-plan.md) | Phase 7.3 地图编辑器开发方案（设计，含 MBD 往返保真/编辑模型/UI/测试与门禁） |
| [building-generation.md](./building-generation.md) | Building 生成笔记 |
| [original-map-parity-plan.md](./original-map-parity-plan.md) | 原版地图用例对照与道路/护栏/地形/Building 生成逻辑复原方案（Phase 1.5，2026-11-11） |
| [sign-generation.md](./sign-generation.md) | 道路附属 sign（显式记录 / 文本板 / 路侧模型行 / 随机街具 / fall 物理）生成机制 |
| [vehicle-physics.md](./vehicle-physics.md) | 车辆物理开发者指南 |
| [driving-simulation.md](./driving-simulation.md) | **Simulation-first 驾驶系统**：输入抽象/轮胎/变矩器/气压制动+ABS/ASR/缓速器/车辆功能/仪表/无头验收 |
| [../README.md](../README.md) | 项目安装与快速开始 |

---

## 10. 变更记录

| 日期 | 变更 |
|------|------|
| 2026-11-29 | **非目标站误显示橙色停车区修复（用户反馈：任务所属站点在非下一站也显示停车区域）**：根因是 `BusStopDefLoader.ResolvePlatePmdPath(active:false)` 在 def 没有 inactive 站牌时回退到 active 路径——`NOPLATE-*`（model 10/13/16/19/27）和 `A_invisible-route-*`（22/26）只定义 active 站牌，区块流 `AttachTo` 因此把 `ground_sign_road_active.pmd`（橙色停车区）挂到所有此类站（含任务线上未到的未来站），离站/任务完成后 `SetPlateActive(false)` 又因回退挂回。修复：inactive 缺失返回空；`BusStopSpawner.SetPlateActive` 对没有对应变体的状态移除实例并清 `plate_active`/`plate_pmd` meta，`AttachPlate` 记录实际挂载 PMD 并提供 `CurrentPlatePmdPath`；`RouteDriveTest` 自检改为断言实际站牌路径（不再只看 meta）并扫描已加载的非目标站。`--mission-tests` 226→**232**（新增 plate variants 6 项）；`RouteDriveTest` schoolbus2 PASS（2140）、long1（`BUSDRIVER_TRAFFIC=0`）PASS，终点（model26 / NOPLATE-hotel）完成后 plate 为空。 |
| 2026-11-29 | **后视镜「默认开启」根因修复（会话级 cvar）**：`g_show_mirrors` 改为会话级 cvar——`ConsoleCvarDefaults.cs:56` 不带 `Saved` 标志、`ConsoleFiles.cs:178` 加载只恢复 `Saved`、`ConsoleBuiltins.cs:263/278` 与 `ConsoleCommands.cs:146/156` 令 `ExecFile` 回放与 `uset` 不再标脏、`VehicleMirrorRig.cs:233` 的 F9 只改内存。根因链：F9 → `_store.SetString` → cvar 标脏 → 退出 `SaveConfigIfDirty` 落盘 → 下次启动 `base/autoexec.cfg` 的 `exec /home/config.cfg` 把旧 `uset g_show_mirrors "1"` 当命令回放，绕过 `ConfigFile.Load` 的会话级过滤。实测旧配置副本启动即 `[mirror] ready visible=False cvar=0 sessionOnly=True`，F9 前后 config SHA 恒为 `5F6D6C76…F189155`。§2.1/§2.3/§2.5/§4 计数 86→89（S6 100→103、S9 21→24）。 |
| 2026-11-29 | **后视镜瘦身 + 默认关闭回写（车辆域，跨范围由本域改）**：§2.1「后视镜」行与 §2.3 尾项改为「**默认关闭**（`g_show_mirrors=0`）、可见性 F9 覆盖 > 双闪/转向灯按侧 > 关、单侧 Always/双侧 Alternate/全关 Disabled、镜内专用 `Environment`（关 SDFGI/SSAO/SSIL/SSR/glow/雾/体积雾、反射 Disabled、`Far=300`）」；成本改为行驶 1080p Alternate +0.23/+0.12 ms、Full +0.42/+0.50 ms（旧实现 +0.72/+0.56、+1.50/+1.56），全关 0；2026-11-27 行里「左 PIP 被 V5 角落仪表遮挡」的原因作废（PIP 已上移 + 默认关）；§1.2 M2、§2 快照、§2.1 无头车辆回归、§2.5 车辆功能、§4 Phase 2.2/2.3 计数改 83→86（S6 97→100、S9 18→21）。车辆域 `vehicle-mirrors.md`/`driving-simulation.md`/`vehicle-physics.md` 由 车辆 改。 |
| 2026-11-27 | **后视镜 M2-23 落地回写（车辆域，跨范围由本域改）**：§2.1 新增「后视镜」行（`VehicleMirrorRig` 双 SubViewport ghud PIP、层 8、默认 `Alternate` +0.71/+0.65 ms、`g_show_mirrors`+F9）；§2.3 的「后视镜（M2-23）」未实现条目改为尾项（无真实反射、`ghud.sii` 翻转规则 APPROX、左 PIP 被 V5 角落仪表遮挡，层 8<9）；§1.2 M2 与 §2 快照、§2.1 无头车辆回归、§2.5 车辆功能改 83（S6 97）；§4 Phase 2.2/2.3 表改 83/97、后视镜 ✅。车辆域文档 `vehicle-mirrors.md`、`vehicle-physics.md`、`driving-simulation.md` 由 车辆 改。 |
| 2026-11-27 | **玩法 M3/M4 收口回写**：§1.2 M3 行与 §2 快照删除「冲站/`0x01/0x07/0x09`/6 秒到站演出/按站日照」缺项，改为已补 + 剩余评级映射/`0x0B`/原版金标；§2.3 玩法收口条目同口径（评级四常量收 `src/core/game/MissionRating.cs`，映射 unknown）；§2.5 结算覆盖层 84 → 85；§5 评分进度段「仍缺」去掉 `0x01/0x07/0x09` 并追加 2026-11-27 收口段（`--route-session-tests` 148、`--scoring-tests` 477、`UiResultPreview` 85、schoolbus2 2140、long1 stop#2 sun/sky=8）。 |
| 2026-11-27 | **i18n 与 UI 自检语言依赖修复后回写**：§2.1 i18n 行由「12/215 FAIL」改为「PASS（215 checks），12 语言 0 缺键，`ui`/`_extra` 各 593 键」；§2.3 的 i18n 回归条目改为「覆盖率报告重生成」尾项（`i18n/_reports/coverage.txt` 仍是旧口径 en_us ui=459，需挂载完整 `base.scs` 的环境重生成，本机抽取会丢 123 键）；§2.5 实跑表补 i18n 门禁 215、`UiGameHudTest` 45、`UiResultPreview` 84 三行，已知问题删掉 i18n/语言依赖两条、保留退出期 RID/Jolt 未取证。依据 `验证` 复跑（11 键 ×12 语言补齐，22 文件 +242 行；两个自检内固定 `en_us` 并在收尾还原）。 |
| 2026-11-26 | **按代码与回归重新核对（用户要求「现有代码实际状态」核对）**：§1.2 M3/M4/M5/M6 状态重写（M4 9/24、M6 3/16 等）；§2 状态快照改为 2026-11-26 基线并给出实际 checks；§2.1 补 UI/音频/控制台/存档/地图编辑器/i18n/ETS2/Scania/电动化/车辆选择，材质口径统一为 `MaterialFamily` 15 值=14 有效族+Unknown、20 个 `.gdshader`，车辆回归改 14/14 + 65/65；§2.2 UI/任务/地图性能重写；§2.3 未实现清单按实际收窄；§2.5 新增 2026-11-26 实跑表与已知问题（i18n 12/215 FAIL、UI 自检依赖 g_lang、退出期 RID/Jolt 告警），旧 2026-10-21 表标注历史；§2.6 控制台/存档/设置/编辑器现状改写；§2.7 监狱线/RouteAssembler 描述纠正；§3.1 标注抽象控制器类未落地、§3.2 目录结构与 §3.4 接口签名改为实际；Phase 5.1 HashFS v2 标完成、Phase 7 标进行中。数字来自 验证 2026-11-26 基线（226/91/94/463、14/14、65、2140、843）。 |
| 2026-11-11 | **新增 Phase 1.5：原版地图用例对照与道路/护栏/地形/Building 生成逻辑复原（用户反馈：生成结果仍与原版有差异，要求从原版导出测试地图用例、在 Godot 加载对照并复原生成逻辑）**：新增 [original-map-parity-plan.md](original-map-parity-plan.md)——四步闭环（原版编辑器最小用例导出 → 俯视/透视/Ninja Ripper 原版基准 → Godot 同图生成 + 几何 JSON dump → 差异分级 + REA 复原逻辑）、用例矩阵 R1–R9、T1–T5、B1–B7、C1（首批 R1/R8/T2/B3）、manifest 与目录约定（原版 `.mbd`/截图/OBJ 不入库，放 `recon/parity/`；仓库只存 manifest/代码/合成 fixture）、几何容差与 G1–G6 门禁、P0 3–5 天 + P1 1.5–2 周 + P2 3–5 天（约 2–3 个专注周）。路线图同步：§1.2 M1 行与 §2.2/§2.3 标注对照缺口；新增 §2.8 与 §1.5 任务表（1.5.1–1.5.6）；§2.7 增加该交付行；Phase 1 工期 10–14 → 12–17 周，总工期 59–80 → 61–83 周；§7 P1、§8 风险、§9 文档同步。仅规划与文档，未改生成代码。 |
| 2026-11-04 | **控制台 `edit` 改为全局入口（用户反馈：当前场景 `edit bus1` 无法进入地图编辑器）**：控制台 `DebugConsole` 是自动加载（所有场景都在），但 `edit` 此前只委托编辑器场景注册的 `IMapEditorConsoleHost`；`src/` 里根本没有运行时切场景的代码，所以在驾驶/菜单等场景输入 `edit bus1` 只能落回原版 `edit: not implemented in this port`，`editor …` 子命令同样不可用——这是"按场景注册 provider"的既有设计，不是控制台本身不全局。修复：core 新增 `IMapEditorLauncher` + `MapEditorLauncherBridge`（保持 `src/core` 不依赖 Godot）；`DebugConsole.Initialize` 注册全局 `MapEditorSceneLauncher`——无编辑器宿主时 `SceneTree.ChangeSceneToFile("res://scenes/dev/MapEditorTest.tscn")` 切到编辑器，地图参数经 `MapEditorController.PendingMapArgument` 跨场景传递（`OpenDefaultMap` 优先消费，其次 `BUSDRIVER_EDITOR_MAP`，最后 `bus1`），切场景前用 `MapEditorController.TryResolveMap` 校验（名字错误返回 -3 且不切场景）；已在编辑器场景时启动器拒绝，保留原 no-host 文本（编辑器自检不受影响）；重复触发同一帧报 "already opening"，5 s 后允许重试。验证：`dotnet build` 0 error；`DebugConsoleTest` 25→**28 checks PASS**（假启动器接受/失败/拒绝三态）；临时探针场景真实切场景：`edit bus1` → -2、编辑器场景 current、`pendingConsumed=True`、`map=/map/bus1.mbd`；`edit nosuchmap` → -3 且场景未切换；`MapEditorTest` 自检中 `edit` 无宿主仍输出原文本、`edit test-default`/裸 `edit` 经宿主正常（292/295，3 个 E5 属性页失败为当时未提交的 Road/Prefab/Sign 属性页 WIP 引起，与本次无关）；`BusDriver.Smoke` 82 checks PASS。 |
| 2026-10-31 | **修复公交线加载后车辆坠落穿地（用户反馈 schoolbus2）**：现象为线路加载完成、公交已在出生点后持续自由下落，慢帧时穿过地形一直掉。根因：`RouteDriveTestScene` 先按出生点预加载区块并生成车辆，随后创建 `VehicleMultiViewCamera` 作流加载相机并立即启用流加载；相机变换只在第一个 `_Process` 写入，而 `WorldChunkManager._Process` 在同一帧先执行 → 首个流加载 pass 以相机默认原点 (0,0,0) 为中心（schoolbus2 出生点距原点 3.9 km、airport1 1.2 km，均超过 768 m 卸载半径），刚预加载的出生区块被整块卸载（12→5 区块），车辆在缺少路面/地形碰撞的约 10 帧内自由落体；帧率越低掉得越深，落到地形表面以下后碰撞不再接住（`--fixed-fps 5` 复现：10 帧内 Y 76.5→57.2，地面碰撞恢复时已在地表下 19 m）。修复：① `VehicleMultiViewCamera` 新增 `SnapToTarget()` 并在 `_Ready` 调用（复用 `_Process` 的 `UpdateCamera` 逻辑），保证首个流加载 pass 以车辆为中心；对所有使用该相机的流加载场景（含 `MapDriveTest`）生效；② `RouteDriveTestScene` 新增 `SettleStreamedSpawnAsync()`（观察出生区块 12 帧，被卸载则强制重流 + 警告；等待出生点下方 road/terrain 碰撞与四轮接地，超时报错）；③ 自检新增 `CheckSpawnStabilityAsync()`：120 帧断言出生区块零卸载、四轮持续接地、车身下沉 <0.5 m。验证：`--fixed-fps 5` → `spawn chunk kept loaded through 12 streaming pass(es), ground present, wheels grounded after 0 frame(s)`；`BUSDRIVER_ROUTE_SELFTEST=1` → `RouteDriveTest PASS` exit 0（`unloadedFrames=0, airborneFrames=0, bodyY=76.465..76.480, grounded=4/4`）；`BUSDRIVER_ROUTE_MISSION=airport1` 自检 PASS；`BUSDRIVER_ROUTE_SELFTEST_SWITCH=schoolbus3` PASS。 |
| 2026-10-31（E5 补丁） | **地图编辑器属性 Apply 即时生效（无重载）**：用户要求"确定后直接生效、不要额外重载"——`ApplyModelProperties`：transform 直接同步；modelNum/matNum 变化**原地重建**该 origin 模型节点（候选预构建→应用文档→同父替换→更新映射/选择框/pin，无 `ReloadMap`）；Undo/Redo 同样重建；失败保留旧节点且文档不动；未加载 origin 只改文档。`MapEditorTest` selftest 230→**277 checks PASS**（ModelNum 0→1 节点/mesh 变化且 chunks/spawned 不变、MatNum lookCount=5 重建、非法 modelNum 拒绝、未加载 origin 仅文档）。 |
| 2026-10-31（E5 初版） | **地图编辑器 Model 属性窗口（浮动窗口 + 通用 schema）**：决定用**浮动嵌入式 `Window`**（原版"模型设置"风格）而非侧边栏（原版窗口式；视口+底部 HUD 已占满；各类型字段差异大，同一窗口框架按类型换 schema 最统一）。Model 字段 Position/Rotation(度、不归一化)/Scale/Model(model.def)/Type(PMD look)/Depth(distance)，`OK`/`Use as Default`/`Cancel`；`P`/双击 Model pin 打开；应用走 core `ApplyModelEdit`（Undo + Node3D/pin 同步），`Cancel` 不改；其它类型占位。core 新增 `ModelEdit`/`TryReadModel`/`ApplyModelEdit` + `ModelDefLoader` 无 base 守卫。回归：`--mbd-editor-tests` E1 81 + E2 **392** checks；`MapEditorTest` selftest 165→**230 checks PASS**；截图 `recon/map-editor-notes/out/map-editor-prop-model.png`。 |
| 2026-10-29（E4b） | **地图编辑器默认 bus1 + 视距流式 + mover 整条加载**：默认地图 `bus1`（`BUSDRIVER_EDITOR_MAP` 可覆盖）、默认流式（`BUSDRIVER_EDITOR_LOAD_ALL=1` 才全图）；流式半径由俯视相机高度/FOV/aspect 计算（`LoadRadius=clamp(viewR×1.15,256,4096)`、`Unload=×1.6`），画面外不加载；pin 按相机半径过滤（bus1 初始 335/24162，选中 pin 强制保留）；mover 沿用 `WorldChunkIndex` 多区块引用计数，自检 4700（span 3123 m）实例 1→1→0→1。`MapEditorTest` selftest 132→**165 checks PASS**：bus1 初始 chunks=4/485、远移 3/485 不累计、HUD 显示 chunks/loadR/viewR/pins。截图 `recon/map-editor-notes/out/map-editor-e4b-stream.png`；实现记录 `docs/map-editor-impl.md`。 |
| 2026-10-29（E4a） | **地图编辑器原版交互（俯视相机/官方 DDS pin/底部 HUD）**：按用户提供的原版编辑器截图 + 反汇编：①相机固定俯视、不可旋转，RMB 拖动平移 XZ、滚轮/PgUp/PgDn 改 V7（`cameraY=V7×10250−250`）；②节点 pin 用官方 `ico_node_*` DDS（颜色来自 DDS 像素：origin 红 `ico_node_in`、普通节点绿 `ico_node_all`、sign 蓝、cut plane 黄、BusStop 橙 `ico_node_start`、mission 蓝方块、其它 item 紫、选中黄星芒 `ico_node_sel`；12px 屏幕尺寸、MultiMesh、距离裁剪、屏幕空间拾取）；③底部 HUD 按 `editorhud.esc` 布局（Save/Load/New、Run/Build/Set Defaults、Settings/Help/Quit、坐标、Grid/Item Type/Edit Mode）。`MapEditorTest` selftest 64→**132 checks PASS**（RMB/滚轮真实输入、pin 纹理映射、HUD 控件、保存重读 camera/V7）；截图 `recon/map-editor-notes/out/map-editor-e4a-ui.png`（ui.mbd 1547 pins）。pin 官方映射证据 `recon/map-editor-notes/pin-icons-2026-10-29.md`（不入库）；实现记录 `docs/map-editor-impl.md`。 |
| 2026-10-29（实现启动） | **地图编辑器 E1–E3 落地 + 尾块 V7 反查完成**：①反汇编确认 V7＝原版 `top_camera` 高度/缩放参数（`+0x58`，float），`cameraY = V7×10250−250`（重算函数 `0x501FD0`，常量 `.rdata 0x6AB488/0x6AB480`；15/15 个 `.mbd` 复算零误差；写尾块 `0x491A60` 序列 `0x491C74–0x491CA2`；读入口 `0x4914C0`，载入器 `0x4EA680` 强制读 12 B 起点）。②**E1**：`src/core/fs/MbdFile.cs` 40 B 尾块 raw 保留 + `ToBytes/FromBytes/ReadFrom` + 保存前置断言 + `PrefabTerrain.reserved` 保留 + 错误带偏移 + 删死代码 `MapData`；新增 `src/core/editor/`（`MbdTailBlock`、`MapFileWriter`、`MbdDocument`、`MbdIndexRemap`、`MbdValidation`、`MbdUndoStack`、`EditorSelection`、`MbdEditCommands`）。③**E2-lite**：无头命令 `--mbd-editor-tests` 覆盖文档序列化/索引重映射/删除/Undo/校验/原子写 + 14 个真实 `.mbd` 端到端。④**E3**：`scenes/dev/MapEditorTest.tscn` + `src/editor/`（场景/控制器/相机/拾取/选择高亮/文档适配）+ `edit` 控制台入口（无宿主保留原文案）与扩展命令 `editor info/reload/save/select/start/camera/undo/redo`；可打开/拾取/网格吸附移动/改起点/改相机（V7 派生）/Undo/Redo/原子保存/重载。验证：`dotnet build "Bus Driver.csproj"` 0 error；`--mbd-editor-tests` → E1 `PASS(81)` + E2 `PASS(297)`，exit 0；Godot headless `BUSDRIVER_EDITOR_SELFTEST=1` → `MapEditorTest PASS (64)`，exit 0（流式/`test-move-camera` 变体 64/61 PASS）；默认 smoke、`--mbd-tests`、`--console-tests`、`DebugConsoleTest` 均 PASS；截图 `recon/map-editor-notes/out/map-editor-e3.png`。未完成：热重建/新建/属性面板/Gizmo/HUD 皮肤/31 键/Import（E4–E6）。细节见 `docs/map-editor-impl.md` 与 `docs/map-editor-development-plan.md` §15。 |
| 2026-10-29 | **地图编辑器方案补充取证（原版保存样本 / 受控 A/B / 非汉化 HUD）**：①`base/map/ui.mbd`（主界面）与 `base/map/nj.mbd`（第三方 mod）确认为原版保存——40 B 尾块均在 `EOF-40`、口令 `3d1t0rh34d3r`、长度恒等式与节点 37 B/单位方向全部成立；②用户用原版编辑器等同一张 1-Model 地图保存受控 A/B 三样本（`test-default` / `test-move-camera` / `test-move-start`，各 174 B）→ **尾块字段分组升级为 observed**：`+0x00`=Run Map 起点、`+0x18`=编辑器相机位置、`+0x24`=相机参数 V7（语义仍 unknown）；三份唯一差异都在尾块内、地图体逐字节相同；保存策略仍 raw 原样保留（V7 未解，不合成写入）。`nj.mbd` 引用当前 `prefab.def` 不存在的 prefab #59（解析在 origin #219 明确中止），成为 M6-14 Prefab 兼容真实负例；`w.mbd` 来源存疑（原版可能无法加载）不再作 G-C 证据，改由 `test-default.mbd`。非汉化编辑器 HUD 位于 `mod/editorhud.sii`（2010-03-26，英文原件）。样本集：`base/map` 14 张 + `opalin/new1.mbd` = 15 个 `.mbd`。同步更新 [map-editor-development-plan.md](map-editor-development-plan.md) 与 [parity-checklist.md](parity-checklist.md) M6-12/M6-14 备注；研究稿 `recon/map-editor-notes/extra-evidence-2026-10-29.md`、`out/extra/ab-report.md`（不入库）。 |
| 2026-10-28 | **新增地图编辑器开发方案（Phase 7.3 / M6 设计稿，未实现）**：[map-editor-development-plan.md](map-editor-development-plan.md)。基于原版行为/资产取证（31 条 `edit_*` 默认绑定、15 项编辑模式、Grid 7 档、14 项类型表、40 B 尾块 leet 口令 `3d1t0rh34d3r`、保存需 base 读写重挂、剪贴板/Undo/导入文案）与仓库代码清点（写侧仅缺 40 B 尾块，10/10 图补尾块后逐字节往返；13 个 handler；索引引用 38,907 个；MBD 无字符串池）制定 E0–E6 批次、G-A/G-B/G-C 三层门禁、`--mbd-editor-tests` 与 `MapEditorTest` 自检矩阵及 B1–B7 取证缺口。同步修正 §2.6/7.3.2 的 `edit_1..edit_30`→`edit_1..edit_31` 与尾块口令表述；M6 验收项仍未勾选。 |
| 2026-10-26 | **默认线路改为 schoolbus2 + 控制台运行中换线**：`RouteDriveTestScene.MissionId` 默认 `airport1` → `schoolbus2`（4 站、车辆 XMQ61271、地图 `bus1`），新增 `BUSDRIVER_ROUTE_MISSION=<mission>` 覆盖；新增控制台移植扩展命令 `route [list\|<mission>]`（`IRouteConsoleHost` + `RouteConsoleCommands` + `ConsoleHostRegistry.RouteHost` + `DebugConsole.RegisterRouteHost`）：`route <mission>` 先经数据层 `RouteAssembler.LoadRoute` 装配校验，再用新任务 id 重载开发场景（线路/区块流加载/任务车辆/任务会话与评分全部重建，出生点与分数重置）；未知 id、装配失败、重复请求、非当前场景时保持当前线路。新增无头换线端到端自检 `BUSDRIVER_ROUTE_SELFTEST_SWITCH=<mission>`（第一个场景实例走真实控制台命令 → 重载后的场景断言新线路、路由 provider 与命令行为）。验证：`dotnet build "Bus Driver.csproj"` 0 error；headless `BUSDRIVER_ROUTE_SELFTEST=1` → `RouteDriveTest PASS` exit 0（schoolbus2，4 站，存档分数 220）；`BUSDRIVER_ROUTE_SELFTEST_SWITCH=schoolbus3` → `RouteDriveTest switch selftest PASS` exit 0（9 站线路，重载后 `mission 'schoolbus3'`）；`BUSDRIVER_ROUTE_MISSION=airport1 BUSDRIVER_ROUTE_SELFTEST=1` 回归 PASS；`BUSDRIVER_CONSOLE_SELFTEST=1` 25 项 PASS（新增 `route: no active route host`）；默认 smoke 全 PASS。注：`XMQ6127.pmg` 引用的 `vehicle/driveable/XMQ6127/Default Material.dif_spec.add.env.mat` 在 base 数据中缺失，加载时打印一条 `[fs] Unable to open file` 后回退默认材质（既有数据缺口，非本次改动引入）。 |
| 2026-10-22 | **修复激活线路的车站方向与重复站点（airport1 切片反馈）**：① 车辆出生朝向不再用首站 `node.direction`（该字段指向站台/路侧），改为**首段（站 0→站 1）行车方向**——对 35 条可解析公交线统计，首站 `node.direction` 与首段方向夹角中位数 92.4°（34/35 > 45°），`airport1` 为 −102° vs 167.001°；`RouteAssembler.BuildSpawn` 与 `RouteSpawnPose.Evidence` 同步记录来源，退化时才回退 node.direction。② 重复站点根因：`WorldChunkManager`→`BusStopOriginHandler` 已在区块流加载时为每个 BusStop origin 生成 plate/shelter/zone，`RouteDriveTestScene.SpawnRouteStops` 又调 `BusStopSpawner.AttachTo` 生成第二套；已删除场景内 AttachTo，场景只保留悬空路线 beacon（不再穿过车顶），并新增自检断言“场景内无重复 plate/shelter 网格、出生 yaw 等于首段方向”。③ `RouteDriveTestScene` 新增调试相机/截图环境变量（`BUSDRIVER_ROUTE_CAMERA_POS/TARGET`、`_ORTHO(_SIZE)`、`BUSDRIVER_ROUTE_STOP_MARKERS=0`）。验证：`MissionDataTests` 128 项 PASS、`RouteSessionTests` 89 项 PASS、默认 smoke exit 0、`dotnet build "Bus Driver.csproj"` 0 error、`BUSDRIVER_ROUTE_SELFTEST=1` → `RouteDriveTest PASS` exit 0（spawn yaw 167.001°、5 个路线标记/5 个 beacon/0 重复站点网格）。未改地图站点视觉朝向（`bus_stop.def` offset/plate 合成仍无 exe 消费点证据）；base 数据被并发会话改为 `vehicle.remark1`，测试已改为数据无关。 |
| 2026-10-22 | **目标站橙色停车区域（active plate，airport1 切片反馈）**：原版数据为每站提供 active/inactive 两套地面站牌，但 `BusStopSpawner.AttachTo` 原先永远使用 inactive 变体，橙色停车区从未生成。新增 `BusStopSpawner.SetPlateActive/IsPlateActive`（按 `bus_stop.def` 的 stopNum 重新解析 plate 路径、替换 `plate_pivot` 下网格实例，缓存模板）；`RouteDriveTestScene` 按 `RouteSession.NextStopIndex` 切换高亮：目标站 active、上一站 inactive、任务完成清除，区块卸载导致节点释放时跳过并在重载后恢复。active plate 模型 3 网格/2 材质（`signs_02a` 橙色 5×15.2 m 平面 + `signs_01a` 两侧箭头面）；因站点节点 Y 低于路面（airport1 站 0/1 节点 y=-0.5、路面约 −0.21），对地面做 `VehicleGroundMask` 射线并抬高 `plate_pivot`（命中点 +0.02 m），否则橙色平面被深度遮挡。验证：`dotnet build "Bus Driver.csproj"` 0 error；`BUSDRIVER_ROUTE_SELFTEST=1` → `RouteDriveTest PASS` exit 0（自检断言目标站 active/起点站 inactive/逐站切换/完成清除）；截图 `recon/route-active-plate-ortho2.png`、`recon/route-active-plate-close.png` 可见橙色停车区。临时探针 `--stop-plate-probe` 已删除。 |
| 2026-10-22 | **停车确认修复（airport1 切片反馈：开进橙色停车区后卡住）**：根因是停靠对齐基准用了站点 MBD `node.direction`（指向站台/路侧，与进站段方向中位差约 92°），沿道路行驶永远无法满足 20°；自检传送时用 `HeadingDegrees` 对齐掩盖了缺陷。① `RouteStopDefinition` 新增 `ApproachForward/ApproachHeadingDegrees`（上一站→本站，首站取首段），`RouteDriveController` 停靠判定、`RouteAssembler.BuildSpawn`、`RouteDriveTestScene` 自检全部改用该基准；② 取消自动开门：距离/夹角/速度/保持时间达标后 `DockingReady`，玩家按开门键确认（受 `VehicleDoorSystem` 既有联锁：停稳 + 手刹/驻车制动）才 `RouteSession.ArriveAtStop`，停站计时结束自动关门推进；③ `RouteHud` 新增两行停车准确性判断值（距离/夹角/速度/保持时间 + `[ok]`/`[--]` + READY 提示）；④ 自检新增“未开门不推进、开门后推进”断言，新增 `BUSDRIVER_ROUTE_DEBUG_DOCK=<stopIndex>` 截图辅助；`--dump-route` 站点表新增 `approach` 列。验证：`MissionDataTests` 135 项、`RouteSessionTests` 89 项 PASS；默认 smoke、`dotnet build "Bus Driver.csproj"`、`BUSDRIVER_ROUTE_SELFTEST=1` 均 exit 0；截图 `recon/route-dock-hud.png` 显示 `Parking: dist 0.0 / 12.0 m [ok] angle 0.0° / 20° [ok]` 与 `READY - open doors (door key)`。开门确认按用户反馈实现；原版是否要求开门才推进尚未直接取证。 |
| 2026-10-24 | **站点外观变体（线路绿色 / 非线路灰色表情，airport1 切片反馈）**：原版站点模型有 `active`/`inactive` 两套 PMD look——`active` 用 `signs_01a.dds`（绿色笑脸 + 绿色 `-- STOP --` 灯条），`inactive` 用 `signs_01b.dds`（灰色方块、X 眼灰脸 + 灰色灯条）；look 顺序因模型而异（`bus_stop_01a/03a/04a` look0=active，`bus_stop_02a/school` look0=inactive），原实现固定 lookIndex 0，导致部分线路站点显示灰色。修复：`PmdFile.GetLookIndex(name)` 按 look 名解析；`BusStopSpawner` 新增 `ResolveLookIndex`（按 PMD 缓存、缺失回退）与 `SetStopActive/IsStopActive`（`stop_look_active` meta，重建 shelter 网格），地图生成默认 `inactive`；线路站点 look 在**世界加载阶段一次性应用**（2026-10-24 按用户反馈从场景逐帧扫描改来）：`RouteDriveTestScene` 在首次 `UpdateStreaming` 前把线路 stopID 集合写入 `WorldChunkManager.RouteBusStopIds`，`OriginSpawnContext` 传给 `BusStopOriginHandler`，该 handler 在 `AttachTo` 后按集合调用 `SetStopActive`；区块重载在生成时即得到正确颜色，非线路站点保持 `inactive`。验证：`dotnet build "Bus Driver.csproj"` 0 error；`MissionDataTests` 135 项、`RouteSessionTests` 89 项 PASS；默认 smoke exit 0；Godot 4.8 beta1 headless `BUSDRIVER_ROUTE_SELFTEST=1` → `RouteDriveTest PASS` exit 0（`bus_stop_5432_199 active=True [initial target look]`、`bus_stop_4305_88 active=False [non-route stop stays gray]`、`invisible-route-start` 跳过）；截图 `recon/stops-look-roadside.png` / `-crop.png` 与改加载期后复拍的 `recon/route-look-loadtime.png` 可见线路站绿色笑脸灯条（邻站灰色）。临时探针 `--stop-variant-probe` 已删除。工程已被并发会话升级到 Godot 4.8 beta1（4.6.3 无法再启动）。 |
| 2026-10-24 | **停站乘客与停站视角（airport1 切片）**：加载期按 `mission.passengers[order]` 在站亭内部生成乘客模型（`WorldChunkManager.RouteBusStopPassengerModels` / `ServedBusStopIds` → `OriginSpawnContext` → `BusStopOriginHandler` → `BusStopSpawner.AttachPassengers`；模型锚点向 local +Z 内缩、地面射线对齐；无站亭模型的线路标记站跳过）；停站时按 `bus_stop_cameras[order]` 切停站相机（朝向取 placement 四元数前向的相反方向，airport1 四个相机与“相机 → 站点”方向点积 −0.78…−0.99，用 `Basis.LookingAt` 构建），停站计时结束 `CompleteStop` 后销毁停站相机并恢复驾驶视角；离开 `AtStop` 时把站 ID 写入 `ServedBusStopIds` 并移除人物，区块重载不再生成已服务站人物。上下车人数仍由 `RouteSession` 计算，人物模型只是表现。验证：`dotnet build "Bus Driver.csproj"` 0 error；`MissionDataTests` 135 项、`RouteSessionTests` 89 项 PASS；默认 smoke exit 0；Godot 4.8 beta1 headless `BUSDRIVER_ROUTE_SELFTEST=1` → `RouteDriveTest PASS` exit 0（`self-test crowd: bus_stop_5432_199 present=True [initial target crowd stop 1]`、`bus_stop_6826_490 present=False`、`bus_stop_4305_88 present=False [non-route stop has no route crowd]`、逐站 serving/departed、停站相机切换与恢复）；截图 `recon/route-stop-camera4.png` 显示停站视角、乘客模型与橙色 active plate，HUD `AtStop` / `Doors: Open` / `9/36`。 |
| 2026-10-24 | **停站驻车制动 + 关门动画（airport1 切片反馈）**：用户反馈“停站视角过程中保持拉好手刹；停站结束后车门动画未关闭”。根因：① `Aids.ParkingBrakeEngaged` 每物理步由 `VehicleDrivingSystems.Update` 重算（`_parkingRequested || brakes.ParkingBrakeEngaged`），直接写 `Aids` 会被覆盖；② 旧实现停站结束用 `Doors.Snap(false)` 瞬切，跳过关门动画。修复：`VehicleDrivingSystems.SetParkingBrakeRequested(bool)` 状态式请求（非边沿，玩家按键仍可切换）+ `VehicleController` 转发；`RouteDriveController` 在 `AtStop` 每帧保持手刹（仅本次服务主动拉起才在离站释放，终点站保留），`UpdateStopDwell` 用 `Doors.TryClose()` 播放关门动画，`IsOpenOrMoving` 期间保持停站相机/制动，门完全关闭后才 `CompleteStop`；`RouteHud` 停站行显示 `handbrake held/--` 与 `closing doors`。验证：`dotnet build "Bus Driver.csproj"` 0 error；`MissionDataTests` 135 项、`RouteSessionTests` 89 项 PASS；默认 smoke exit 0；Godot 4.8 beta1 headless `BUSDRIVER_ROUTE_SELFTEST=1` → `RouteDriveTest PASS` exit 0（`self-test brake: parking brake engaged=True [serving stop N]` / `engaged=False [departed stop N]`（终点站 `True`）、`self-test doors: closed after service`、`RouteDriveController: Closing doors at stop #1..#4 (frame N)`）。截图 `recon/route-stop-handbrake.png` 显示 `handbrake held` 与仪表盘 `PARK`。 |
| 2026-10-24 | **车站乘客站位修正（用户反馈）**：用户反馈车站人物模型偏到车道上，随后要求“再往站亭中间去一些”。根因：`BusStopSpawner.AttachPassengers` 早期用 `-ModelOffset + clamp(offset*0.62, 1, 3)` 定位 crowd，`offset≈4.8 m` 时人物位于站亭中心前约 3 m（顶棚投影之外）的车道上；改为 `0.25*offset` 后仍在顶棚边缘。最终修复：读取 shelter PMD 顶点包围盒的 XZ 中心作为站位（模型原点不居中，固定偏移不可靠），再沿 road-side 加 `min(0.35, 0.06*offset)` 偏置靠近开口；地面射线对齐与“服务后移除 / `ServedBusStopIds` 区块重载不再生成”逻辑不变。验证：`dotnet build "Bus Driver.csproj"` 0 error；Godot 4.8 beta1 headless `BUSDRIVER_ROUTE_SELFTEST=1` → `RouteDriveTest PASS` exit 0（crowd 断言不变）；截图 `recon/route-crowd-shelter2.png`（停站相机：乘客在绿色站亭顶棚下、更靠站亭中间）与 `recon/route-crowd-ortho2.png`（正交俯视人物被顶棚遮挡、车道无人）。 |
| 2026-10-21 | **首条公交线运行时切片（M3 前置）**：新增引擎无关 `src/core/game/RouteSession`（Idle→EnRoute→AtStop→Finished、分段倒计时、错误站拒绝、先下后上/容量上限、结算）、`ScoreLedger`（23 类原版事件中的已取证子集、两项 0..1 质量分与显示分、准点分 `trunc(floor(100·pow(1−q,1.5)+0.5))`、里程奖励、罚分累计）、`RouteDebriefing`；Godot 侧新增 `src/game/RouteDriveTestScene` / `RouteDriveController` / `RouteHud` 与 `scenes/dev/RouteDriveTest.tscn`（按 `RouteDefinition` 加载地图/车辆/spawn/环境/站点，停稳+朝向检测、自动开关门、停站计时、HUD、自检）。兼容规则：缺 `driving_times/bus_stop_times` 的线路不进行分段倒计时（`TimetableAvailable=false`，`time_limit/bonus_time_limit` 仍参与准点分）、缺 `icons` 的线路从 `MissionCatalog.MenuEntries` 过滤。验证：`RouteSessionTests` 89 项 PASS、`MissionDataTests` 123 项 PASS、`dotnet build "Bus Driver.csproj"` 0 error、`BUSDRIVER_ROUTE_SELFTEST=1` 跑 `RouteDriveTest.tscn` 输出 `RouteDriveTest PASS` 且 exit 0。未实现选关菜单、正式 UI、音频、AI 交通、监狱线与评级阈值映射，故不标记 M3 玩法完成。 |
| 2026-10-21 | **任务数据管线（M3 前置）**：`SiiNunit` 改为 `IUnitFactory` 注入（`CoreUnitFactory` / `GameUnitFactory` / `UnknownClassUnit`）；`Mission.LoadAll()`、`BusLineData/BusLineDataTable.Init()` 实现；新增 `src/core/game/`（`MissionCatalog` / `MissionCatalogEntry` / `MissionCatalogLoader` / `MissionControllerKind` / `RouteAssembler` / `RouteDefinition` / `RouteStopDefinition` / `RouteSpawnPose` / `SiiPlacement` / `MissionDataException`）；无头 CLI `--dump-missions` / `--dump-route <id>`；`tools/BusDriver.Smoke` 新增 `MissionDataTests`（真实数据 42 条路线 0 错误、`airport1` 5 站装配、合成路线与 **12 类负例**，**103 项 PASS**）并纳入默认 smoke。`--dump-missions` / `--dump-route airport1` exit 0；错误路径 exit 1 且打印任务/字段/原因。未实现运行时控制器，故不标记 M3 玩法完成。 |
| 2026-10-21 | **反馈修复（A/D 转向、车门动画、调试无联锁）**：① 键盘 A 右转——`WheelController` 转向 basis 与轮视觉恢复 `-SteerAngle`（Godot 右手系绕 +Y 正转 = 左），`SteeringController` 键盘模拟与 ESC 期望横摆同步修正，`VehicleDynamicsTest` T4 复跑 `yaw_rate_avg_last1s=-0.355 rad/s`、`lateral_dx=-35.16 m` 验证右转；② 车门开关无动画——`animated_model` 改为带 PMG 骨骼表构建并复用 `PmaRig`、`TryAttach(autoPlay:false)` 绑定后不再自播放、门 ramp 结束 `ApplyFrame(末帧)` + `Stop(keepState:true)` 不再弹回，新增 S6 无头门动画回归（13 项，`BUSDRIVER_DOOR_ANIM_SII`）与截图通道（`BUSDRIVER_DOOR_ANIM_CAPTURE`）；③ 新增调试模式车门不联锁（`DebugNoDoorInterlock` / `BUSDRIVER_DEBUG_NO_DOOR_INTERLOCK=1`：行驶中可开门、开门可起步）+ S7 回归 9 项。`VehicleSystemsTest` 默认 **40 项**、含 S6 **53 项**；文档同步 driving-simulation / vehicle-physics / AGENTS / README / 验收清单。 |
| 2026-10-21 | 核对 `ca0337a` 与实际代码，更新当前状态、§2.5 复测记录、§2.7 下一交付及优先级；M2 实际 **13/26**（原 11/26 为汇总错误），总计 14/135，未新增勾选。构建、核心 smoke、动力学 8/8、车辆功能 31/31、MapStreamTest 均 exit 0；单列退出资源占用与测试边界。下一步为 `airport1` 数据管线，再做站点/上下客/时刻表/基础结算；同步 README、世界管线、线路设计与验收清单。 |
| 2026-06-22 | 初版：基于项目现状与需求补充信息编写 |
| 2026-06-28 | §2 现状评估与 Phase 0–2 进度同步代码（VFS、分块加载、道路碰撞、Building、PBR、VehicleLoader） |
| 2026-10-15 | 证实 `base/bus_lane/prison_mission_ctrl` 类、`time_table_name`/乘客/评分字段 |
| 2026-10-15 | 评分事件号 → 玩法情形全量映射（含 `0x02` 晚点、`0x06` 到站 +100、`0x0C` 碰撞 −100、`0x11–0x14` 里程奖励、`0x16` 开门提示）；并**推翻**主文档 §3.20 两条结论 |
| 2026-10-16 | **按原版规则实现地形噪声**：`TerrainNoiseSampler`（256×256 无缝表 + 世界坐标取整查表 + 倍率 1.5/0.85/0）、`TerrainStripSampler`（新增世界坐标框架，仅第 3 行起生效）、`TerrainTransitionResolver`（16/8/4，删除 32）、`TerrainStripMeshBuilder`/`RoadMeshGenerator` 不再硬编码 `Percent0`；新增 `TerrainNoiseProbe`，全量 smoke 通过 |
| 2026-10-16 | 修复仓库隐患：`Bus Driver.csproj` 排除 `tools\**`，否则嵌套工程的源码与 `obj/bin` 被 Godot 工程通配导致 `dotnet build` 报 CS0579 / CS0101 |
| 2026-10-16 | **道路—道路过渡语义修正**：过渡终点列 `k = 本段列数 − (16\|8\|4)` 夹 ≥1，列 0 = 邻段剖面、列 ≥k = 本段剖面，混合改用 **smoothstep**（原为线性），且**过渡期同样加噪声**（原版无条件施加）；`GetStartBlendFactor` → `GetEndBlendFactor`。全量 smoke 与 693 组边界验收通过 |
| 2026-10-16 | 12/12 Origin 类型名、`AnimatedModel` = 独立 `.pma` 动画 + 4 个 unit 属性、`Mover` 速度/延迟来自 MBD 记录、`CutPlane` 实为区域 cutter（非渲染裁剪）。§1.2/§2.2 三行状态同步更新 |
| 2026-10-16 | **MBD Origin 类型码确定性确认**：12 个数值码全部与仓库枚举一致，但原版还有**第 13 类 `0x05 = mission_point_item`**（记录体 65 B）。已补 `MbdFile.MissionPoint` + 枚举 + `case`，并把 `default` 从「报错后 continue」改为**抛异常致命失败**（否则遇到未知码会整表错位）。另核实 Model 记录实为 **81 B**，此前的「118 B / 61 B」均为误记，**无需补丁** |
| 2026-10-16 | MissionPoint 收口：新增 `MissionPointOriginHandler`（写入 `WorldRegistry.MissionPoints`，为 Phase 3 任务点铺路）+ `--mbd-tests` 回归测试（记录体必须恰好 65 B 且读写对称；未知类型码必须抛 `InvalidDataException` 而非跳过导致整表错位） |
| 2026-10-16 | **`.pma` 动画体语法解出**（47/47 逐字节，5 条头部关系主 agent 独立验算全中）：`+0x1C` 是**字节**偏移 `=0x2C+4×帧数`、`+0x20=+0x1C+骨骼数`、`+0x24=` 文件长度 `=+0x20+帧数×骨骼数×56`、`+0x28=+0x24+12×帧数`（虚拟、EOF 之外）。体 = 每通道 1 字节的 **PMG 骨骼索引** + frame-major **56 B** 记录（`+0x10` 局部旋转四元数/含 bind、`+0x20` 位移、`+0x2C` 缩放，分量序 w,x,y,z）。判据：`\| \|q\|−1 \|` ≤ 1.8e-7、帧 0 == PMG bind（7 对）、逐帧最大 31.4°、世界动画闭合 7/7。新增 `PmaSample`/`PmgBoneTable`，重写 `PmaFile`/`PmaAnimationPlayer`（`HasTransformTrack=true`） |
| 2026-10-16 | **动画在引擎内跑通并修掉两个致命缺陷**：新增 `scenes/dev/MoverAnimTest.tscn`（并排加载 6 个带动画的 mover，HUD/控制台每秒打印每根骨骼的 `rot(1s)`/`pos(1s)`）。headless 实测抓出：① 轨道路径扁平 `PmaRig/Bone{i}` 与**嵌套** rig 不匹配 → 子骨骼轨道全部解析失败；② `PmaFile.TimeAtFrame` 返回每帧**增量**而非累计时间 → 所有关键帧挤在同一时刻、姿态恒定。修复后实测 heli `rot≈1.31`、旗子 `rot≈0.43/pos≈8.1m`、招牌 `0.10/0.05`、吊车1 `pos≈4.2m`（位移型） |
| 2026-10-16 | **修正动画错位：改用 PMG 自带 bind 表（权威）**。作者目视发现 `crane1a` 错位、`crane2a` 与原版不符、`heli` 旋转不对，根因是上一轮的"几何最近骨骼"启发式指派错误（`crane1a` 本体 458 顶点错位、`crane2a` 165/330、`heli` 主旋翼盘被拆成 12/12），改用权威 bind 表：`bindOffset`=组号、`unint0`=slot stride、`bindBones`=索引、`bindWeights`=u8/255 且每组和精确 255（101/102 组，唯一例外 `waterpump` 未蒙皮组）；坐标帧改用 `transform`/`transformReversed`（补上此前遗漏的骨骼 **scale**，`restaurant2` 偏差 9.13→9.5e-7、`waterpump` 1.55→1.9e-6）。判据：frame-0 装配几何 == 源模型（全 8 对最坏 3.8e-6）。**遗留**：138 个混合权重顶点仍按主骨骼刚性处理（`flags` 最坏 0.879），彻底修好需 `Skeleton3D`+`Skin` |
| 2026-10-16 | **修正"面不完整"：跨 bind 组的三角形不再被截断**。作者目视发现旗子的面残缺。根因：`PmgSkinBinding.BuildGroupTriangles` 对跨组三角形只加入"属于本组的那部分顶点"，导致面丢失**且索引列表失去 3 的倍数对齐**，该组之后所有三角形顶点配对全错。量化：`flags.pmg` mesh0 共 222 个三角形，**186 个跨 3 根骨骼、6 个跨 2 根**（86%），旧实现下 12 个组的索引数不是 3 的倍数。修复：跨组三角形完整发射，外来顶点以"额外成员"加入该组并由调用方变换到该骨骼空间。判据新增：每个源三角形必须至少被一个组画出、每组索引数必须为 3 的倍数。探针实测 **3547 → 3732 个三角形（接缝重复 185），0 缺失** |
| 2026-10-16 | **改用真加权蒙皮（CPU LBS），消除"多层分离"**。作者目视发现旗子动画时散成多层——根因是上一条为修"面残缺"引入的**接缝重复绘制**（同一跨组三角形被每根骨骼各画一份，`duplicates=185`），骨骼一旋转这些副本就分开。改为每源 mesh **一个** `MeshInstance3D` + 逐顶点（≤4，stride=5 时取最大 4 并归一化）LBS：`v' = Σ wᵢ·(Mᵢ(pose)·invBindᵢ)·v`，骨骼矩阵由 `.pma` 采样 + `PmgBoneTable.Parents` 合成（引擎无关，`PmgSkinnedMesh`），实例侧每帧从 `PmaRig/Bone{i}` 合成 pose 并更新网格。**数字**：flags 实例 13 → **1**、三角形 3732 → **3547（重复 0）**、加权蒙皮误差 0.997 → **3.815e-6** 模型单位、ship vs 双精度参考 8.219e-1 → **4.486e-6**；引擎内 frame-0 校验 flags 2.3e-6 / heli 4.8e-7 / crane1a 1.4e-6。**同时纠正一条我下错的判据**：曾要求"边长比 ≤2%"，实测真 LBS 自身就有 flags 75.86%、heli 822.65%（共位顶点被 100% 绑到不同骨骼，是数据自带），该指标已降级为**仅诊断输出**，门禁改为"ship ≤ 加权参考 1e-5 + 每三角形只画一次 + 单实例" |
| 2026-10-16 | **修复"所有模型不可见"（渲染级，headless 抓不到）**。真蒙皮上线后作者报告测试场景里模型全都不显示；headless 显示一切正常（三角形/顶点/骨骼姿态都对、0 ERROR），因为 headless 不渲染。用新加的截图通道（`BUSDRIVER_CAPTURE=<png>` + `BUSDRIVER_CAPTURE_FOCUS=<slot>`，非 headless 跑）拿到真实画面确认"确实什么都没画"，再逐层定位：**`Mesh.GetAabb()` 恒为 0** → 渲染器剔除整个实例。根因是 `PmgSkinnedMeshInstance` 把普通 `Vector3[]`/`int[]` 直接赋给 `Godot.Collections.Array`，得到的是**非 packed 的 Array**，Godot 照单全收、表面也建得出来，但 AABB 算成 0。修复：用 `Variant.From(...)` 传 packed 数组（`PackedVector3Array`/`PackedInt32Array`），并在每次重建表面时重新发布（`Variant.From` 会复制数据）。修复后 `meshAabb=33.2`、`instAabb=33.2`，截图确认吊车/招牌/旗杆/直升机全部可见。**教训：Godot 侧功能必须真渲染验证一次**（`Skeleton3D` 路线当时也踩过同类"接受的格式"坑）|
| 2026-10-17 | **Mover 与调试标记解耦 + 修掉重复挂载**。作者问"自由视角场景是否加载 Mover"：origin 一直会分发到 Mover handler，但 `WorldLoadTest` 的 `ShowDebugMarkers = true` 让 handler 短路成只造一个空 `Path3D`（Path3D 不渲染几何）→ 看不到 mover。新增独立开关 `WorldChunkManager.SpawnMovers`（默认 true）与 `ShowMoverPaths`（默认 false，附加 MBD 路径便于观察），`ShouldSpawn` 对 Mover 用 `SpawnMovers \|\| ShowMoverPaths \|\| ShowDebugMarkers`；`WorldLoadTest` 显式打开 `SpawnMovers`；`MbdSceneBuilder` 同步透传。顺带修掉一个真 bug：Mover handler 自己 `ctx.Parent.AddChild` 过一次、`WorldChunkManager` 又挂一次 → Godot 报 `Can't add child … already has a parent`（`MapDriveTest` 每次加载约 26 条 ERROR）；现在 handler 只返回节点、由管理器挂载，与其它 handler 一致。实测：`WorldLoadTest` 1 个 mover（流式范围内、带 `restaurant2.pma` 动画）、`MapDriveTest` 26 个（13 个带动画），两者该错误均为 **0**；截图确认自由视角下招牌 mover 正常显示 |
| 2026-10-17 | **修正 Mover 运动语义（4 处）**。作者对照原版报告两个现象，追出四处问题：① **`speed=0` 被当成 1 单位/秒**（`MoverPath` 里 `speed > 0 ? speed : 1f`）→ "静止"的飞机缓慢漂移；改为真静止（`IsParked`，10 秒位移实测 0.000）。② **存储的节点顺序与行进方向相反**：原版把 mover 放在**最后一个**节点（作者实测 2181 停在 5005），且由此行进朝第一个节点；新增 `MoverPath.FromMoverRecord` 统一反转（并同序反转 control 长度）。③ **`FollowDir` 朝向差了 180°**：PMD 模型是 **-Z 朝前**（几何判定 `plane_big.pmg` 尾翼在 z+：maxY 11.38 vs 3.50；项目里车辆正是用 `VehicleCoordinateFix.ModelYawCorrection = π` 补偿）→ yaw 改为把 **-Z** 对准行进方向。④ **切线长度被当导数**（乘整段弦向量）→ 航线长度算出 **1 312 740** 单位（实际 2 756）。另修**区块归属**：mover 的 `dataHead` 包围盒覆盖整条航线，`GetOriginCenter` 取包围盒中点会把 2 km 航线登记在中途 → 起点附近永不加载；改为按**起飞节点**登记。探针新增护栏：起点必须等于最后节点、路径长度不得超折线 4 倍、`speed=0` 不得漂移。实测：`WorldLoadTest` 相机在起飞点可见 2190 逐秒位移 `(3082,30,2434)→(3056,32,2447)`、yaw 117.6°（期望 116.5°）；静态 2181 `pos=(2611,28,2482)` 恒定、`yaw=144.5` 恒定；截图确认机头朝前 |
| 2026-10-17 | **修正上一行的方向语义（重要更正）**：上一条把"节点顺序与行进方向相反"当成规则，导致**静止飞机朝向反了**（作者目视发现）。正确语义是：**行进沿存储顺序（首→尾）**，`FollowDir` 的 -Z 机头指向该方向；**`speed=0` 的 mover 是静态道具，被摆放在最后一个节点**（这是"摆放"规则，与行进顺序无关）；单向 mover 到末端**环绕**重来，`BounceAtEnd` 的才在两端**掉头往返**。实测：2181 `initial=(2610.91,28.10,2481.83)`=节点 5005、`yaw=-35.5°`（沿 5004→5005，与上一版相反）；2190 首节点=(946,225,1366)、1 leg 47.4 s、`flips=0`、下降（着陆循环）；4700 `flips=2`=**往返** ✓。另新增观察模式：`BUSDRIVER_MOVER_ORIGIN=<origin>`（直接构建某条地图 mover，不走区块流式加载，因此永不卸载；`dir`/`legs`/`along` 见 HUD）+ `BUSDRIVER_MOVER_TIMESCALE=<n>`（长航线快速看到掉头）；`--mover-info all` 列出全部 26 个 mover（本轮统计：**7 个往返、14 个静止**）|
| 2026-10-17 | **修正静止 Mover 的停放点**。作者发现两架停放飞机的机身有一部分越出机场围墙（原版完全在墙内）。上一版把静止 mover 摆在**最后一个节点**，这与移动 mover 的"首节点起步"不一致，且恰好把飞机沿机身方向外移约 **30 m（半个机身）**。用**俯视对比**判定三个候选（首节点 / 中点=记录 `dataHead` 盒心 / 末节点）：末节点时机头正压在围墙线上、右侧那架越线；**首节点**两架整体退回墙内且有余量。据此把默认改为**首节点**（与移动 mover 统一），并保留运行时开关 `BUSDRIVER_PARK_AT=first|mid|last` 供与原版对照（作者确认首节点行为正确后，该调试开关已连同 `MoverPath.ParkPlacement` 一并移除）。区块归属同步改为按首节点。实测 2181 `initial=(2593.71,28.10,2505.92)`（节点 5004，原为 5005）、`parked=True`、`yaw=-35.5°`；探针改为断言"起点=首节点"；全部探针 PASS、smoke OK、MapDriveTest 26 mover/0 错误 |
| 2026-10-17 | **修正长航线 Mover 的加载机制（多区块归属 + 引用计数）**。作者验证 4700（航线节点 10912→10915，约 5.3 km）时发现：只在 10912 附近能看到它，到 10915 附近整条 mover 已被卸载。原因是每个 origin 只登记到**单个**区块（mover 用首节点）。改为：mover 按**航线实际经过的每个区块**登记（沿 `MoverPath` 以 1/4 区块=64 m 步长采样，覆盖曲线而非仅弦线），`WorldChunkManager` 对这类"多区块 origin"做**引用计数**——挂到 map root（不属于任何区块）、任一宿主区块加载时首次生成、最后一个宿主区块卸载时才释放，因此**不会重复生成**。实测：索引 485 区块（原 462）、**15 个多区块 origin**；相机放在 10915 附近时 `mover_4700_4` **已加载并逐秒移动**（修复前完全不生成），放在 10912 附近同样只生成 1 次；`MapDriveTest` 仍是 26 个 mover、无重复；全部探针 PASS、smoke OK |
| 2026-10-17 | **修复 `model.def` 的 `use` 列被误当成生成开关**。作者对照原版发现 origin 2438（`(911.52,5.60,-399.18)`）处应有停车场模型，而移植版该处是空地。根因：`ModelDefLoader.GetModel` 把 `model.def` 首列 `use=false` 当作"不生成"，但地图本身放着 **20 个**引用 `use=false` 条目的 Model origin（2438 → model 26 `/model/plaza/corner2_parking.pmd`，另有 model 1 / 25 / 26 等）→ 这些对象被静默跳过。改为：**显式放置的 origin 只要有 PMD 路径就生成**，`use` 列仅作信息保留（`FindByPmd` 同步不再过滤 `Enabled`；空路径/越界仍返回 null）。实测：相机对准 2438 前后截图对比，修复前该处为纯空地，修复后出现整片停车场标线；同一视角 `Origins spawned 179 → 180`（仅多出这一个 origin）。新增 `--origin-info <index>|all-models` 探针；全部探针 PASS、smoke OK |
| 2026-10-18 | **道路附属 sign 生成**：搞清原版两类来源并移植——MBD Road 记录里的显式 sign 数组（96 B/条：`signNum`/`offset`/`flag`/`posCoef`/`height`/`rotation` + 3 块板的 road/city/dir token）与 `RoadData.modelNum/modelOffset/modelDistance` 的路侧自动重复行（单位 cm，按段中点向两端等距布置）。放置 = 节点方向构造的三次 Bezier 曲线（`posCoef` 为参数）+ 横向 `offset` + 竖直 `height`，朝向按 `offset` 侧别对准各侧来车；文本板 overlay 按 PMG locator 名称块（`sign.city1_N`/`sign.arrow_N` 等）挂 `city/road/dir/arrow.pmd` 的 look，箭头编码来自 `flag` 位。新增 `src/core/world/{SignPlacement,SignOverlay,RoadSideSigns}.cs`、`src/world/SignSpawner.cs`、`SignDefLoader`、`WorldChunkManager.SpawnSigns` 开关与 `--sign-probe`/`--sign-tests`（含在默认 smoke），并写 `docs/sign-generation.md`。实测 bus1：890 显式 sign / 237 条道路 + 2332 路侧自动实例（路灯/桥墩）；截图验证 origin 18 门架（3 块中文城市板 + 直行箭头）与 origin 26（2 板中型牌、4 个可撞倒桶、中央灯杆）；MapDriveTest 无 sign 相关 ERROR。遗留：倒地物理、`short` 距离剔除、`random_signs` 池、限速牌自动生成、灯贴花 offset 精确语义（见 `sign-generation.md` §9） |
| 2026-10-18 | **sign 剩余行为收尾**：① `fall=true` 条目改为 `RigidBody3D`（碰撞来自 `.pmc`，缺失时用模型 AABB 兜底；质量按碰撞体积估算、低重心、可休眠），车辆可把桶/锥/灯撞倒；新增 `scenes/dev/SignPhysicsTest.tscn` 无头回归（静置 0 漂移、灯杆倾角 0.2°、重盒撞桶位移 6.6 m，PASS）。② 实现第三类来源 `random_signs` 随机街具：条件（CityRoad、无 NoRandomSign、铺装人行道等）+ 每路 3–5 个池内随机家具 + 按道路 origin 确定性 LCG；bus1 实测 16 条路/66 个实例，截图确认长椅/电话亭落在人行道。③ `--sign-probe furniture` 探针、`SignTests` 增加随机街具回归（含在默认 smoke）。④ MapDriveTest 全图加载（含全部 sign 刚体）7.0 s、无 sign 相关 ERROR。剩余近似：物理质量/重心参数、随机街具 PRNG 样本与原版不同、灯贴花投影盒系数（见 `sign-generation.md` §9） |
| 2026-10-19 | **修复 sign 刚体出生时自己倾倒/掉下高架**：作者报告路灯等 `fall` 物体生成后会因与路面挤压或高架边缘无支撑而倒下。实现「出生即睡眠」：`fall` 刚体进入场景树即 `Sleeping=true`，不计算重力/接触，保持数据里的作者姿态，直到被车辆/运动物体碰撞才唤醒；Godot/Jolt 会在刚体插入物理空间的头 1–2 帧重置睡眠，故新增短命 `SignSleepGuard`（前 8 个物理帧重申睡眠后自删）。`BUSDRIVER_SIGN_SLEEP=0` 可关闭做 A/B。新增 `scenes/dev/SignIdleAudit.tscn` 全图 idle 审计：**2898 个 fall 刚体全部睡眠、150 帧零漂移**；`BUSDRIVER_SIGN_AUDIT_FULL=1` 连同 prefab/model/building/mover 全量生成时同样 PASS（6448 origins）；关闭 spawn sleep 时同一审计失败（A/B 对照）。`SignPhysicsTest` 复跑确认睡眠体被重盒撞醒并翻倒（桶位移 24 m）。MapDriveTest 7.8 s、无 sign 相关 ERROR；截图确认 origin 26 桶/灯/牌与随机街具仍正常。 |
| 2026-10-20 | **里程碑/现状同步**：新增 §1.2 当前状态列与 §2 状态快照、§2.5「最近工作与验证入口」。核对 119 项 parity：M0 0/7、M1 1/25（仅 M1-16）、M2 0/26、M3 0/21、M4 0/24、M5 0/16。修正本文档与代码的漂移：Origin handler 12→**13**（含 MissionPoint）、AnimatedModel「静态回退」→**真 LBS 蒙皮 + `.pma` 轨道已实现并目视验证**、Mover「Path3D 占位」→**运动/动画/多区块归属已实现**、Modern 材质 `world_pbr.gdshader`→`shaders/materials/*`（16 族）、PDD 网格为**默认关闭的简化实现**、`THIRD_PARTY.md` 已存在 |
| 2026-10-20 | **缺口量化**：路口接缝碰撞/高度无断言（M2 前需补）；`Mission.sun_idx/sky_idx` 无消费者；Classic 仅环境变量切换；植被已勾选但原版逐点对照未做；行驶中 chunk 流 hitch 未测；全图静止基线白天 92.3 fps / 夜间 66.0 fps（出生点） |
| 2026-10-20 | **路口 4174 发黑修复**：`e944e82 fix(loaders): whiten the unpainted vertex colour on road-marking decals` 把路面标线 decal 的未绘制顶点色改白（此前 `prefab_4174_3` 的 `line_white_cross` 面 16 个顶点色全黑，`pbr_decal_over` 乘 `2×COLOR` 后整块发黑）；同批 `5e7ce24 feat(materials): mask specular and environment reflection by the base texture alpha`、`fcfd5a2 feat(dev): dump meshes near a point to debug dark decals`（`BUSDRIVER_DEBUG_MESH_AT` 探针转正） |
| 2026-10-20 | **开发计划追加 4 项原版能力（用户需求）**：地图编辑器（加载/编辑/保存/导入）、反引号调试控制台、任务结果存档、设置等持久化；新增里程碑 **M6** 与 **Phase 7**（约 10–14 周，总工期 59–80 周）。已取证支撑：游戏数据自带 `base/ui/editor/*`（editorhud/editorhelp + 图标/指针/bcgmap/startpos 材质）、`base/system/console/console.sii`；exe `.rdata` 内嵌默认绑定（`grave` → `ui t console:system_02` privileged；编辑器 `e/m/d/p/n/c/f/esc/space/s/f1/h/num±/r/i/b/keys/a/f7/g → edit_1..edit_30`）、菜单命令（New/Move/Delete/Item/Node Properties/Import）、`Map Binary Data Files (*.mbd)` 对话框、剪贴板 `/home/~clpbrd.mbd`；持久化路径 `/home/config.cfg`、`/home/.history.sii`、`/home/save/`（`~index~`、`save_meta_data*`、`high_score_data*`、`finished_missions`）；MBD 尾部 40 B 编辑器标记（3×f32 + `editorheader` + 4×f32，10/10 地图）。详见 §2.6 与 Phase 7 |
| 2026-10-20 | **Simulation-first 驾驶系统（用户需求：原版手感糟糕，做成更真实/更有模拟性的驾驶系统）**。新增 `src/vehicle/input/`（`IVehicleInputSource` 键盘+手柄/脚本/方向盘预留、`VehicleCommandState`）、`src/vehicle/systems/`（车门联锁+PMA、雨刮、灯光）、`src/vehicle/ui/`（`VehicleDashboardHud`）；物理层升级：`TireModelPreset` 载荷敏感 μ/松弛长度/滚动阻力、`TorqueConverterComponent` 液力变矩器+油门相关自动换挡、`BrakeSystemPreset` bar 级气压制动+载荷感知分配+驻车弹簧、`VehicleDrivingSystems` 逐轮 ABS/ASR/多挡缓速器、非线性速度敏感转向+FFB 自回正、SII 单位标定（`VehiclePresetBuilder`）。**修复 4 个真实 bug**：阻尼叠加锁极速（~30 km/h）、转向符号反转、防倾杆符号相反、代码巴士悬架几何不自洽。新增无头回归 `VehicleDynamicsTest`（T1–T8，8/8 PASS）与 `VehicleSystemsTest`（31/31 PASS）、`VehicleTelemetry`；文档新增 [driving-simulation.md](driving-simulation.md)，同步 `vehicle-physics.md`/`parity-checklist.md`（M2 勾选 11 项）。**验收目标调整**：M2-10/M2-44 两项原版对等目标按用户要求不再追求。 |
| 2026-10-24 | **任务结果持久化首版（用户需求 m03380）**：按原版 high-score 存档格式实现每任务 `<mission>.sii` 写入。取证：样本 `Documents/Bus Driver/save/schoolbus2.sii`（`high_score_data_table` 6 槽 + 6 个 `high_score_data`，字段 `player_name/time/score`，CRLF/空串 `""`）；exe `FUN_0049c110` 降序插入/同分在前/非正分与低于全部不插入/满槽丢最后，`FUN_0046f1e0` 路径 `/home/save/`+文件名，分数取 `mission_data+0x68`（Σ奖励−Σ罚分，clamp −9999..100000）。实现：core `HighScoreTable`/`MissionSaveStore`/`SaveDataException`/`HighScoreEntry` + `SiiNunit.ParseText` + `HighScoreData(Table).Init`；Godot `MissionResultStore`+`RouteDriveController`（结算后等待玩家手动输入名字，`SubmitPlayerName` 提交后才写盘）；`.gitignore` 排除 `/save/`，自检存档隔离 `save/selftest/`，`BUSDRIVER_SAVE_DIR` 可覆盖；**未写原版存档目录**。验证：`--save-tests` 66 PASS（含玩家名 trim/空值 `NoName`）、mission 135 PASS、session 89 PASS、默认 smoke PASS、Godot 4.8 headless `RouteDriveTest PASS`（结算先出现名字输入断言、提交前无文件；`airport1.sii` 839 B、score 400、rank #1、player `selftest driver`）。未实现：`~index~`/`save_meta_data`/`finished_missions`/评级/时间/乘客/违规完整落盘；玩家名按用户确认改为结果界面手动输入，`time` 语义待取证 |
| 2026-10-24 | **高分榜读侧（读榜单 + 写结果收尾，用户需求）**：core `MissionSaveStore.ListMissionIds` + `HighScoreBoard`（已保存任务列表/最佳分摘要/6 行格式化/保存行高亮）；结算 HUD 保存后显示本任务 6 行；新增 `scenes/dev/HighScoreBoardTest.tscn`（列出已保存任务与选中任务榜单，自检 `BUSDRIVER_HIGHSCORE_SELFTEST=1`、截图 `BUSDRIVER_HIGHSCORE_CAPTURE`）；命令行 `--dump-highscores [mission]`；`SaveDataTests` 82 项 PASS；`HighScoreBoardTest PASS` exit 0 与截图 `recon/highscore-board.png`；未写原版存档目录 |
| 2026-10-20 | **MapDriveTest 地图加载改为按范围流式加载（用户需求）**。`MapDriveTestScene` 不再 `SpawnAllChunksOnReady=true`：默认只加载跟车相机 512 m 内区块、768 m 外卸载（实测出生点 **9/485 chunks、75/7615 origins**，全图模式仍保留 `BUSDRIVER_MAP_LOAD_ALL=1`/`LoadWholeMap`，`BUSDRIVER_BENCH=1` 自动全图）；出生点区块预加载完成后才生成车辆，并用 `road\|terrain` 掩码向下射线把车辆落到真实路面（`MapDriveTest: spawn ground at Y=-5.40`）。新增 `WorldChunkManager` 小 API：`StreamingEnabled`、`IsPositionLoaded`、`HasChunkAt`、`TotalChunkCount`、`SetStreamingCamera`；新增无头自检 `BUSDRIVER_MAP_STREAM_TEST=1`（初始范围 → 传送到地图内 1.28 km 外 → 断言旧区块卸载/新区块加载/数量不累计）实测 **MapStreamTest PASS**（spawn 9 chunks → far 12 chunks，spawn chunk unloaded=True，exit 0）；`BUSDRIVER_MAP_STREAM_LOG=1` 打印每秒统计。截图确认流式模式下画面/仪表正常。 |
