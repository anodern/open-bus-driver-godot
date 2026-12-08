# 地图编辑器开发方案（Phase 7.3 / M6）

> 日期：2026-10-28。状态：**开发方案（设计稿），尚未实现**。本文只描述设计与实施计划，不代表任何代码、构建、测试或对原版行为的运行时验证已经完成。
> 范围：原版 Bus Driver（2007）地图编辑器的移植，对应 `roadmap.md` Phase 7.3 的 7 项任务与 `parity-checklist.md` §6.2 的 M6-10…M6-16。
> 规划锚点：编辑器在 M3 垂直切片之后启动（`roadmap.md` §5 Phase 7）；M3 首条线路运行时切片已于 2026-10-21 实现，Phase 7.0 调试控制台已于 2026-10-25 完成，因此本方案 E0/E1 批次可在 M3 验收收尾期间并行启动。
> 关联：[roadmap.md](roadmap.md) §2.6/§5/§8、[parity-checklist.md](parity-checklist.md) §6.2、[vfs.md](vfs.md)、[world-pipeline.md](world-pipeline.md)、[debug-console.md](debug-console.md)、[sign-generation.md](sign-generation.md)、[terrain-parity-validation.md](terrain-parity-validation.md)。

> **研究稿（不入库）**：本方案的原版行为、代码清点与 MBD 字节核验三份研究稿放在 `recon/map-editor-notes/`（`recon/` 已 gitignore）：`recon-evidence.md`、`code-inventory.md`、`mbd-fidelity.md`。本文只引用其中可复核的事实结论与证据级别；具体地址、反汇编与诊断产物按项目约定不入库。

> **修订 2026-10-29**：并入用户提供的原版保存样本（`base/map/ui.mbd` 主界面地图、`base/map/nj.mbd` 第三方 mod 地图）与非汉化编辑器 HUD（`mod/editorhud.sii`）；同日用户用原版编辑器保存了受控 A/B 三样本（`test-default`/`test-move-camera`/`test-move-start`）→ 40 B 尾块字段分组升级为 **observed**；随后反汇编确认 **V7 = top_camera 高度/缩放参数，`cameraY = V7×10250−250`**（15/15 地图零误差）。保存策略更新为：起点与相机 X/Y/Z 可写，相机 V7 按公式重算。实现已启动：E1（MBD 尾块保真 + `--mbd-editor-tests`）落地，E2/E3 进行中（见 `docs/map-editor-impl.md`）。补充取证记录：`recon/map-editor-notes/extra-evidence-2026-10-29.md`、`v7-recon-2026-10-29.md`。

## 1. 目标、范围与验收出口

### 1.1 总目标

在移植版内提供与 2007 原版**行为和数据格式兼容**的地图编辑器：能打开游戏数据中的 `*.mbd` 地图，浏览全部 origin/节点，选择、移动、新建、删除物件并编辑属性，复制粘贴与撤销，支持 Import，并且**保存出的 MBD 既能被移植版重新加载，也能被原版再次打开编辑**。

### 1.2 分期范围（本方案采用）

| 级别 | 能力 | 是否本方案必做 |
|---|---|---|
| L0 只读浏览 | 打开/渲染整图、自由相机、拾取、origin/节点信息查看 | 必做（M6-10） |
| L1 变换与元数据编辑 | 移动/旋转/高度/起点、`Item Properties`/`Node Properties` 字段编辑 | 必做（M6-11） |
| L2 结构编辑 | 新建/删除/复制粘贴、索引重映射、Undo/Redo | 必做（M6-11/13） |
| L3 保存与导入 | MBD 往返保真、覆盖/另存、Prefab 兼容、Import（依赖取证） | 必做（M6-12/14/15） |
| L4 派生几何编辑 | 道路/Prefab/地形/建筑链的**新建与重排**（会牵动道路网格、路侧 sign、护栏链、地形邻接） | 后置，依据取证与 L0–L3 稳定度逐项开放 |
| L5 任务/线路创作 | 在编辑器内写 `/def/mission/*.sii`（原版有该能力，见 §2.4） | 非本阶段目标（不进入 M6 验收） |

### 1.3 明确不做 / 暂不做

- 车辆编辑器（`roadmap.md` §1.3 非目标）。
- 像素级复刻原版 UI 贴图；用 Godot Control 复刻**布局与信息架构**（与项目 UI 总方针一致）。
- 新建原版编辑器私有类型 `Services point`（无 MBD 类型码，见 §2.5）。
- 修改/重建 `base/` 数据本身；编辑器默认写入用户目录（§3.2 D4）。
- `edit.ini` 二进制格式的原样兼容（原版设置持久化；语义未取证，见 §2.5 B6）。

### 1.4 验收出口（三层门禁）

| 层 | 内容 | 判定 |
|---|---|---|
| **G-A 字节保真** | 未修改打开→保存，10 张 `base/map/*.mbd` + `base/vehicle/driveable/opalin/new1.mbd` 与原文件逐字节相同（含 40 B 尾块） | 自动（core 无头测试） |
| **G-B 编辑保真** | 移动/改属性/新建/删除后保存，重新加载后语义一致；索引引用、节点方向、包围盒、尾块通过校验器 | 自动（core + Godot 场景自检） |
| **G-C 原版可再打开** | 把保存结果（先备份）放回 `base/map/`，用真实原版打开并再次保存不报错 | **手工一次性**，证据记录在 §11.3 与后续 `docs/map-editor-impl.md` |

M6-10…M6-16 的勾选只认上述门禁产生的证据（见 §11.3 映射表），不以"代码写完"作为完成依据。

## 2. 依据与现状

### 2.1 规划锚点

- `roadmap.md` Phase 7.3 任务拆分：7.3.1 recon → 7.3.2 MBD 读写保真 → 7.3.3 core 编辑数据模型 → 7.3.4 编辑器 UI → 7.3.5 保存/导入 → 7.3.6 验证 → 7.3.7 与玩法联动；工期 6–10 周。
- 风险登记（`roadmap.md` §8）两条与本方案直接相关：①原版编辑器写侧行为未取证 → **先做读写保真与只读浏览器，编辑功能按取证逐项开放**；②保存破坏原版兼容（缺 40 B 尾块/口令、字段顺序）→ **`MbdFile` 保留尾块 + 全量逐字节往返 + 保存后双端加载**。
- 依赖：Phase 7.0 控制台（已完成，提供 `edit`/`map` 命令入口与扩展宿主范式）；世界管线 13 类 origin（13 个 handler）、区块流加载、道路/地形/sign 生成（已完成并有无头回归）。

### 2.2 现有实现可复用面（代码清点结论）

| 模块 | 现状 | 复用方式 |
|---|---|---|
| `src/core/fs/MbdFile.cs` | 13 类 origin 全部有类与 `Read`/`Write`；`ReadFile`/`WriteFile`/`SaveToFile` 均存在但写路径**全仓库 0 调用**；未知类型码致命抛错 | 作为线格式（wire model）保留；补 40 B 尾块与保存校验 |
| MBD 读/写字节保真 | 用仓库自身 `MbdFile` 读→`SaveToFile`，输出 = 原文件 **−40 B**；补回原样尾块后**原始 10 张图 10/10、A/B 三样本 3/3 逐字节相同**（独立 C# 探针与 Python 第二实现互证；`nj.mbd` 因跨 base prefab 不能完整解析，作为负例，见 §2.4） | 保真工作收敛为"尾块 + 原子保存 + 校验"，不重写解析器 |
| `src/world/` | `IOriginHandler` + `OriginSpawnContext` + 13 个 handler；`WorldChunkIndex`/`WorldChunkManager` 负责索引与区块加载 | 新增 `RebuildChunkIndex`/`RespawnOrigin(s)`/`GetOriginNode`；编辑期暂停流式加载 |
| `src/roads/`、`src/loaders/`、`src/world/*Spawner` | 网格/碰撞/生成入口均为 `static Build/Spawn(MbdFile, 记录, originIndex)` | 预览零新增网格代码；需处理派生依赖（§6.3 脏邻域） |
| `src/core/console/`、`src/console/` | `IConsoleCommandModule`、`RegisterCommand`、`IWorldConsoleHost`/`IRouteConsoleHost` 范式；`map`/`edit` 当前仅打印未实现 | 新增 `IMapEditorConsoleHost` + `MapEditorConsoleCommands` |
| 文件写入范式 | `MissionSaveStore`（tmp→Move）、`ConsoleConfigFile`（tmp + `.bak` + Move）；仓库**没有** `ConfigService` 类型 | 编辑器保存沿用同一套原子写 + 备份范式 |
| 测试设施 | `tools/BusDriver.Smoke` 自动链接 `src/core/**`（排除 `units/`、UI 工厂）；`scenes/dev/*` 的 `BUSDRIVER_*_SELFTEST` + `PASS/FAIL` + exit code 范式 | 新增 `--mbd-editor-tests` 与 `scenes/dev/MapEditorTest.tscn` |
| 相机/输入 | `Scripts/FreeDebugCamera.gd` 交互可移植为 C#；`ConsoleInputLock.Active` 必须尊重 | 新写 `EditorCamera`，不复用驾驶相机 |

### 2.3 已复核的 MBD 格式事实（本轮字节级核验）

> 级别：observed（直接读字节/跑仓库代码），可复核脚本见 `recon/map-editor-notes/`。

| 事实 | 结论 |
|---|---|
| 文件头（12 B） | `u32 magic = 0xD4`、`u32 nodeCount`、`u32 originCount`（原版载入器直接比较 `0xD4`，失败打印 `Incorrect map version.`） |
| origin 区 | 每条 = 4 B 类型码 + 记录体；13 个合法码中，10 张可完整解析的 base 地图只出现 11 种（无 `0x05 MissionPoint`、`0x0F AnimatedModel` 样本）；`0x06/0x09/0x0C` 为非法码 |
| 节点数组 | 固定 **37 B/节点**：`Vec3 position`(12) + `Vec3 direction`(12) + `u32 backOrigin`(4) + `u32 thisOrigin`(4) + `u32 flag`(4) + `u8 divF`(1) |
| 尾部编辑器块 | **40 B**，起点 = `EOF−40`；`+0x00` 3×f32、`+0x0C` 12 B ASCII 口令、`+0x18` 3×f32、`+0x24` 1×f32。14 张 `base/map/*.mbd`（含 3 张 `test-*` 原版保存 A/B 样本、2016 第三方 mod 图 `nj.mbd`、2020 主界面 `ui.mbd`）+ `opalin/new1.mbd` 共 **15/15** 个 `.mbd` 均存在且口令相同 |
| 尾块语义（2026-10-29 A/B + 反汇编，observed） | `+0x00` = **Run Map 起点**（3f）；`+0x18` = **编辑器相机位置**（3f）；`+0x24` = **top_camera 高度/缩放参数 V7**（1f），满足 **`cameraY = V7×10250 − 250`**。证据：A/B 三样本只改对应字段、地图体逐字节相同；反汇编重算函数 `0x501FD0`（`fld[esi+0x58]; fmul 0x6AB488; fsub 0x6AB480; fstp[esi+0x24]`）与 15/15 个 `.mbd` 复算零误差（`test-default` 0.0496→258.4、`test-move-camera` 0.0408→168.2）。相机不能旋转；V7 上限 clamp 1.0、下限未取证（暂取 0） |
| 尾块口令 | 落盘字节是 leet 拼写 **`3d1t0rh34d3r`**（e→3、i→1、o→0、a→4，即 "editorheader"），**不是** 明文字符串 `editorheader`；`.rdata 0x6945A8` 处也是同样字节 |
| 长度恒等式 | `12 + origin区字节数 + 37×nodeCount + 40 == 文件长度`，15/15 个 `.mbd`（含 `test-*`、`nj`、`new1`）精确成立；节点区之后**无对齐填充** |
| 当前写侧缺口 | `SaveToFile` 只写 header+origins+nodes，**尾块丢失**（输出恒短 40 B）；`origins[i]==null`/`nodes[i]==null` 会被静默跳过而头里计数照写 → 可能写出错位文件 |
| 浮点通道 | 全部 f32 二进制直传时 f32→f64→f32 无损、221,135 个值无 NaN/Inf；若经文本（`%.7g`）中转，**54.4% 的 f32 会改字节** → 保存通道禁止文本/JSON 中转 |
| 索引引用 | 原始 10 张图合计 38,907 个引用（节点 `thisOrigin/backOrigin` 20,789 + origin 记录内索引字段 18,118）；`bus1` 单独 19,310 + 16,883 → 增删 origin/节点必须全局重映射 |
| 字符串 | MBD **没有字符串池/偏移表**；`City.cityName`、`QuestPoint.missionName`、`MissionModel.missionName[]`、sign 文本等是 8 B base-38 token（`src/core/fs/Token.cs`）→ 不存在"字符串池重排"风险 |
| 既有 ID | `Road.unknown` 在 `bus1` 为 100000 起递增的分组/区段 ID（1216 条道路仅 302 个不同值）；`BusStop.stopID` 是 UID（原版字符串 `Assigning next free stop uid ...` 证实有分配策略）→ 新建对象分配新 UID、旧对象 ID 一律原样保留，不得回收 |
| 记录长度 | 节点定长；origin 变长：Building 20+ 种、Road 58+ 种、Prefab 97/113/129、Model 恒 85、CutPlane 57、Mover 79…111、NoWeather 61、City 69、QuestPoint 221/313/593、BusStop 59、MissionModel 8 种。**`Prefab` 记录体长度依赖外部 `prefab.def` + `.pdd`**（`61+16·n`） |

### 2.4 原版行为基线（已取证，按证据级别拆分）

**入口与保存流程（observed）**

- 控制台命令 `edit`（无参数检查；本机 `.history.sii` 有 `edit bus1` 用法）由游戏壳切到编辑器，加载 `/ui/editor/editorhud.sii`、`/material/editor/pointer/main.sii` 与 pin/图标材质。
- 保存时原版会把 base 以**读写**方式重挂并写回 `base\map\<name>.mbd`；只读挂载时打印 `Failed to mount the base in read-write mode - the map IS NOT saved.`。
- 编辑器设置写 `/home/edit.ini`（二进制 blob，571 B；字段语义 unknown）。
- 文件对话框过滤器：`Map Binary Data Files (*.mbd)`、`Unit Files (*.sii)`、`All Files (*.*)`；保存/读取/导入文案、地图校验/修复文案（`Edge cannot begin at this node.`、`Road edge #%u is too small and will be deleted...`、`Node %u was orphaned and removed.`、`Item %u has inconsistent linkage` 等）已取证。
- 复制/粘贴走 `/home/~clpbrd.mbd`（**剪贴板本身就是一个 MBD 文件**）；撤销有痕迹：`/temp`、`~undo_tmp~`、`/temp/%s.%u`（深度与 Redo 支持 unknown）。

**原版保存样本（2026-10-29 用户提供）**

- `ui.mbd`（主界面地图，2020）与 `nj.mbd`（第三方 mod 地图，2016）均由原版程序保存：40 B 尾块都在 `EOF-40`、口令一致；节点数组全部 37 B/节点、方向单位、索引有效；`12+origin区+37×nodes+40==文件长度` 成立 → 尾块是**原版写方的固定产物**，不是某版本偶发。
- **受控 A/B（决定性证据）**：用户用原版编辑器保存同一张 1-Model 地图的三份文件，唯一差异全部在尾块内——`test-move-camera` 只改 `+0x18..+0x27`，`test-move-start` 只改 `+0x00..+0x0B`，**地图体逐字节相同**（详见 §2.3 与 `out/extra/ab-report.md`）。据此尾块字段分组为 observed：`+0x00` = Run Map 起点、`+0x18` = 编辑器相机位置、`+0x24` = 相机参数 V7（语义 unknown）。
- `nj.mbd` 依赖其自带 base 的 prefab：origin #219（类型 `0x03`）引用 **prefab #59**，当前 `base/def/world/prefab.def` 只有索引 0..58 → 记录体长度未知，解析必须**明确拒绝**，不能猜长度。这是 M6-14「Prefab 兼容」的真实数据案例，也说明第三方 mod 地图需连同其 base 一起提供。
- **来源存疑文件**：`w.mbd` 的容器结构可解析、也能字节往返，但用户指出它可能是早期实验产物、原版无法加载 → **不纳入"原版可再打开"证据**（G-C 改用 `test-default.mbd`），仅保留为格式样本。

**快捷键（observed，共 31 个 `edit_*` 冲量）**

| 键 | 冲量 | 功能 | 键 | 冲量 | 功能 |
|---|---|---|---|---|---|
| `e` | edit_1 | New Item | `r` | edit_15 | Rotate X / Y / Z |
| `m` | edit_2 | Move Item | `i` | edit_16 | Import Map |
| `d` | edit_3 | Delete Item | `b` | edit_17 | Texture Brush |
| `p` | edit_4 | Item Properties | `1`…`8` | edit_18…edit_25 | 物件种类：Road / City Road / Fork / Cross / Prefab / Free Item / Aux Item / Misc Item |
| `n` | edit_5 | Node Properties | `a` | edit_26 | Background (0/1)（疑 `g_show_map`） |
| `c` | edit_6 | Camera Mode | `f7` | edit_27 | unknown |
| `f` | edit_7 | Find Edge | `9` | edit_28 | unknown |
| `esc` | edit_8 | None（取消模式） | `0` | edit_29 | unknown |
| `space` | edit_9 | Set Defaults | `g` | edit_30 | unknown |
| `s` | edit_10 | Place Start Position | `f3` | edit_31 | unknown |
| `f1` | edit_11 | This Help Screen | 鼠标/方向键 | mlookup/mlookdown/mleft/mright/mwheelup/mwheeldown/forward/backward/left/right | 相机与视口操作 |
| `h` | edit_12 | Height | `pgup`/`pgdn` | up/down | Camera Up / Camera Down |
| `num-` | edit_13 | Prev Preview | `f5` | world_map | 世界地图开关（背景开关为 `a`） |
| `num+` | edit_14 | Next Preview | `grave` | — | 控制台（`ui t console:system_02`） |

> 与既有文档的差异：`roadmap.md`/`M6-16` 写的是 `edit_1..edit_30`，内嵌默认绑定实际是 **`edit_1..edit_31`**（`edit_30 = g`、`edit_31 = f3`）。本方案按 31 条对齐，并在实施时同步修正文档。

**HUD / 模式 / 网格（observed）**

- 工具栏（`editorhud.esc`，2010 英文原件，1024×768 基准）：`New Map`(10)、`Load Map`(20)、`Save Map`(30)、`Build Map`(35)、`Set Defaults`(40)、`Run Map`(50)、`Help`(60)、`Quit`(70)、`Settings`(80)；状态区 `[ x , y ]` 坐标(100)、状态行(130，`Item count`/`Node count`)、下拉 `Grid`(140)、`Current Item Type`(120)、`Current Edit Mode`(110)。
- `Current Edit Mode` 15 项（`None / New Item / Move Item / Delete / Item Properties / Node Properties / Height / Place Start / Rotate X / Rotate Y / Rotate Z / Import / Brush / Sign Add / Bus Line Add`）。
- `Grid` 7 档：`10 cm / 100 cm / 200 cm / 500 cm / 1000 cm / 2000 cm / 5000 cm`（与下拉列表高度互证）。
- `Current Item Type` 14 项编辑器类型名表（含无 MBD 类型码的 `Services point`）；类型图标按**类别**分配：`ico_node_{all,cut,in,in_nt,item,mission,sel,sign,start}`、`ico_height_sel`、`bcgmap`、`startpos`、`pointer/cursor_pointer`（16×16/32×32 DDS，`dry.tex`/`ui` 材质，可直接用现有 DDS→纹理链加载）。
- **资产注意**：`base/ui/editor/*.sii` 是本机中文本地化构建（GBK、键帽是图形字体、按钮文字被改）；2010 英文原件是 `*.esc`（ASCII/CRLF），另有用户提供的**非汉化运行时副本 `mod/editorhud.sii`**（2010-03-26，ASCII，6,826 B，`value:` 文案与 id 均与 `.esc` 一致）。**布局与文案以 `.esc` + 非汉化 SII 为准**，base 的本地化 `.sii` 只作运行时格式参考；`mod/` 是参考副本，不是游戏数据挂载路径。

**证据缺口（unknown，不得作为实现依据）**

| # | 缺口 | 影响 | 处理策略 |
|---|---|---|---|
| B1 | **已解决（2026-10-29）**：尾块三组字段与 V7 公式均由 A/B + 反汇编观测（`cameraY = V7×10250−250`）。剩余：V7 下限、free_camera 模式原版越界写 `+0x58`（inferred）、读侧对缺尾块的运行时行为 | 无（可写起点/相机） | 保存时写起点 `+0x00..+0x0B`、相机 `+0x18..+0x23` 并按公式重算 `+0x24`；读侧：载入器强制读 12 B 起点（EOF 即失败），编辑器口令不匹配静默跳过、不报错 |
| B2 | `edit_27…31`（F7/9/0/G/F3）功能 | 快捷键 5 条 | 先不绑定；取证后补 |
| B3 | `Import` 语义（偏移从哪来、合并还是替换） | M6-15 | 后置到 E6；未取证前只做"导入为只读副本/拒绝" |
| B4 | 剪贴板 `~clpbrd.mbd` 的局部内容与索引规则；Undo 深度/Redo | M6-13 | 采用"子集 MBD + 局部索引"的自洽方案（与主格式同构），行为标为项目实现 |
| B5 | `Services point` 存储/枚举归属 | M6-14 | 只显示、不可新建；保存时若遇到未知类型明确拒绝（不臆造类型码） |
| B6 | `Build Map`/`Run Map` 行为、相机模式切换细节、Grid 吸附的真实作用、`edit.ini` 格式、`>/map/%s/%u.sbd` 文件 | 交互与设置 | HUD 文案/控件 id 已由非汉化 `mod/editorhud.sii` + `.esc` 解决；其余按语义合理实现并标注偏差；`edit.ini` 不做原样兼容 |
| B7 | 原版属性对话框模板（`game.dll` 不在本安装目录） | 属性面板布局/文案 | 按已取证的 `flag` 位语义自行设计 UI，标注为偏差 |

取证方法按 `docs/recon-workflow.md`：优先 `recon/ida-pseudo` 全量导出；缺函数或需要 xref/CFG 时再用 REA CLI（`rea xrefs/decompile`，批量脚本后台跑）与本地线性反汇编；数据侧实验（复制 base 到临时目录做 A/B）不碰原件。2026-10-29 已收到用户提供的**原版 A/B 三样本**（尾块起点/相机分组已 observed）与**非汉化 `mod/editorhud.sii`**；B1 剩余 V7 语义与读侧校验，B6 剩余 Build/Run/Settings/相机切换/Grid 吸附/`edit.ini`。

### 2.5 需同步修正的既有表述

| 文档 | 现表述 | 本方案依据 |
|---|---|---|
| `roadmap.md` §2.6 / M6-16 | `edit_1..edit_30` | 实际为 `edit_1..edit_31` |
| `roadmap.md` §2.6、7.3.2 | 尾块含明文 `editorheader` | 落盘为 leet `3d1t0rh34d3r`（12 B） |
| `docs/mbd-verify-exe-recon.md` §3.4 | `None/New Item/...` 称为"菜单命令" | 实为 `Current Edit Mode` 15 项模式表前 6 项 |
| `AGENTS.md` / §2.1 | "12 个 handler" | 实际注册 13 个 handler（含 MissionPoint） |
| `docs/mbd-verify-exe-recon.md` §4.5 | 尾块存在于"10/10 张地图" | 现为 **14 张 `base/map` 图 + `opalin/new1.mbd`（15/15）**；含 3 张 `test-*` 原版保存 A/B 样本与 2016 第三方 mod 图 `nj.mbd` |
| `docs/mbd-verify-exe-recon.md` §4.5 | 尾块语义未推断 | 2026-10-29 A/B + 反汇编：`+0x00` 起点、`+0x18` 相机、`+0x24` V7=`(cameraY+250)/10250`（observed，见 §2.3） |
| `MbdFile.cs` | `MapData`（36 B：3f+3×u32+3f） | 死代码，且比真实尾块少 1 个 f32，**不能直接接线** |

## 3. 总体设计

### 3.1 分层与模块

```
┌──────────────────────────────────────────────────────────────┐
│ Godot 编辑器层  src/editor/      （BusDriver.Editor）          │
│  MapEditorScene  MapEditorController  EditorViewport          │
│  EditorCamera  EditorPickService  EditorGizmo  EditorHud      │
│  EditorFileDialogs  EditorConsoleHost                         │
├──────────────────────────────────────────────────────────────┤
│ 引擎无关编辑器核心  src/core/editor/ （BusDriver.Core.Editor）  │
│  MbdDocument  MbdTailBlock  MbdDocumentSerializer             │
│  MbdIndexRemap  MbdNodeBounds  MbdValidation                  │
│  MbdClipboard  MbdEditCommands  MbdUndoStack  EditorSelection │
├──────────────────────────────────────────────────────────────┤
│ 既有：src/core/fs（MbdFile 等）· src/core/vfs · src/core/world │
│       src/core/console · src/world（handler/区块）· src/roads  │
└──────────────────────────────────────────────────────────────┘
```

强制约束不变：`src/core/**` 不引用 Godot；游戏资源读取走 VFS；数据（MBD）与表现（Node3D/Control）分离；core 坐标一律 `Vec3`/`FsVec`，Godot `Vector3` 只出现在 `src/editor/`。

### 3.2 关键设计决策

**D1 线格式与文档分离。** `MbdFile` 保持"线格式结构"（数组 + 裸 uint 索引 + 字段），只承担读/写/字节保真；新增 `MbdDocument` 包裹它，持有尾块、来源路径、内容哈希、dirty 标记、稳定句柄表、撤销栈。UI 状态（相机、选择高亮、面板展开）不进文档。

**D2 身份 = 稳定句柄 ↔ 索引。** MBD 以数组索引作身份（节点 `thisOrigin/backOrigin`、各类 `nodeIndex/indexs/startIndex/endIndex` 共约 15 类字段）。文档为每个 origin/节点分配**会话内单调递增、永不复用**的 `OriginHandle/NodeHandle`，维护 `handle → index` 映射；任何增删/排序都统一走 `MbdIndexRemap` 并重建映射。选择集存句柄，结构编辑后重新解析；无法解析时清空选择。

**D3 撤销 = 二进制快照环形缓冲。** 内存中把文档序列化成 `byte[]`（bus1 约 1.5 MB）入环（默认 32 步，可配置），Undo/Redo = 反序列化恢复；避免深拷贝 7,615 个对象的管理开销，也天然覆盖结构编辑。属性连续拖动合并为一步（`MbdEditCommands` 提供 `BeginTransient/CommitTransient`）。若后续实测恢复延迟不可接受，再局部化到"受影响 origin 快照"。

**D4 保存策略：默认不碰 `base/`。**
1. 保存目标默认用户目录（`GamePaths.DataPath` 之下，如 `map/`；测试用 `BUSDRIVER_EDITOR_HOME` 隔离）；
2. "覆盖 `base/map/`"是**显式二次确认**的开发工具操作，且先写 `.bak`；base 为 `.scs` 挂载时禁止覆盖；
3. 写盘顺序：内存序列化 → 自校验（§4.2）→ `tmp` 写入 → 重新读取 `tmp` 比对 → 目标存在则备份 `.bak` → 原子 `Move`；
4. 保存后立即在内存做"读回 == 刚写的字节"断言；若文档未被修改，额外断言与打开时字节相同（即 G-A）。

**D5 VFS 读写分离。** 读取继续走 `GamePaths.Vfs`；"打开任意物理路径 / Import"通过新增 `IMapSource`（`Func<Stream>`）注入，不把目录塞进 VFS。写入新增独立 `IMapWriteStore`（`HostFileMapWriteStore` 默认实现 + 内存实现测试用），**不**给 `IVirtualFileSystem` 加 `OpenWrite`。同步修订 `docs/vfs.md` 的"写路径"表述。

**D6 热重建优先，整图重载兜底。** 编辑后用 `RespawnOrigin(s)` 重建受影响 origin 节点；无法安全增量的场景（新建/删除/结构重排）走"索引重建 + 受影响区块/整图重载"。编辑期 `StreamingEnabled=false` 并固定加载编辑范围，避免相机移动把正在编辑的区块卸掉。静态 registry 类 handler（City/QuestPoint/NoWeather/MissionPoint）先幂等化。

**D7 编辑能力分级开放。** L1（模型/动画模型/任务模型/站点/Mover 路径/城市/任务点/NoWeather/CutPlane 的变换与字段）先做；道路/Prefab/建筑链的几何编辑与新建放到 L4，待脏邻域（§6.3）与校验器稳定后逐项开放。

**D8 输入独立于驾驶与车辆。** 编辑器使用独立 InputMap（`editor_*`），默认绑定照 §2.4 表；尊重 `ConsoleInputLock.Active`（控制台打开时不响应编辑器操作）。后续可接 `controls.def` 兼容层（原版键位即来自默认绑定表），但不阻塞本阶段。

**D9 UI 以 `.esc` 为准，V1 手写布局。** 仓库没有 SII→Control 通用渲染器，`src/ui/` 也不存在；V1 用 `.tscn`/C# 手写编辑器 HUD（1024×768 基准等比缩放），控件 id/位置/文案取自 `editorhud.esc`、`editorhelp.esc`。图标/指针直接由 DDS 载入（既有 `DdsFile`→`ImageTexture` 链）。通用 SII UI 渲染器是独立任务，不阻塞 M6。

**D10 未知类型与私有类型：拒绝而非猜测。** 读侧遇到未知类型码继续致命失败（错误信息补 origin 索引 + 文件偏移）；编辑器不允许新建未知类型；`Services point` 仅在下拉显示，选中后提示"未实现"。Import 遇到未知/私有类型时明确拒绝（方案 B 的 raw 透传后置，需原版写侧取证）。

**D11 派生数据不落盘。** 道路网格、地形条带、sign 摆放、护栏链、植被、碰撞都由 MBD + def 派生；编辑器只保存 MBD 原始字段，不缓存派生结果，避免"保存出原版不认识的数据"。

### 3.3 数据流

```text
打开（VFS/IMapSource）→ MbdFile 解析（含 40 B 尾块）→ MbdDocument（句柄表 + 快照基线）
  → 编辑器 UI（选择/移动/属性/新建/删除/撤销）
  → 标记脏 origin + 脏邻域（§6.3）→ 视图重建（RespawnOrigin / 整图重载）
  → 保存请求 → 序列化 + 校验 + 原子写 + 读回断言 → 用户目录（可选导出到 base/map）
  → 回归：重载地图 / MapDriveTest / RouteDriveTest / 原版手工打开
```

### 3.4 目录与命名空间

| 路径 | 命名空间 | 职责 |
|---|---|---|
| `src/core/editor/` | `BusDriver.Core.Editor` | 文档、尾块、序列化、索引重映射、包围盒、校验、剪贴板、命令与撤销（无 Godot，自动进 smoke） |
| `src/editor/` | `BusDriver.Editor` | 场景、控制器、相机、视口、拾取、Gizmo、HUD、文件对话框、控制台宿主 |
| `src/console/hosts/` | `BusDriver.ConsoleHosts` | `edit`/`map` 命令与编辑器扩展命令宿主 |
| `scenes/dev/MapEditorTest.tscn` | — | 无头自检 + 截图入口 |
| `tools/BusDriver.Smoke/MbdEditorTests.cs` | `BusDriver.Smoke` | `--mbd-editor-tests`（读写/保真/CRUD/重映射/校验/剪贴板/撤销） |

新增 `.cs` 的 `.uid` 由 Godot 正常生成并随源码提交；core 新文件不需要 `.uid`（与现有 `src/core` 一致）。

## 4. MBD 读写保真设计（P0-A，对应 7.3.2 / M6-12）

### 4.1 修改点

1. `MbdFile` 增加 `EditorTail`（40 B raw：`3×f32 + 12 B marker + 4×f32`，以只读属性解出各字段供 UI 展示，**写回永远用 raw 字节**）。读：节点数组读完后读剩余字节——恰 40 B 则保存；0 B 则兼容旧的无尾块文件并给出警告；其它长度抛异常（带偏移）。
2. `WriteFile` 末尾原样写回尾块；`SaveToFile` 保留为"裸路径字节出口"（供 core 序列化与测试），但编辑器走新的 `MbdDocumentSerializer` + `IMapWriteStore`。
3. `SaveToFile` 前增加不变量断言：`origins.Count(o => o != null) == originCount`、`nodes` 同理；不满足直接拒绝写出（修复现状"静默跳过 → 头计数与内容错位"的隐患）。
4. `PrefabTerrain.reserved` 读存写回（当前丢弃并强制 0；本批数据全 0，但 Import 需保真）。
5. 头/尾校验：magic 必须 `0xD4`；`12 + origin区 + 37×nodeCount + 40` 必须等于文件长度；任何不符给出明确诊断（文件、偏移、期望/实际）。
6. 删除 `MbdFile.MapData` 死代码（36 B 结构，易被误接成尾块）。

### 4.2 保存管线与不变量

```text
MbdDocument.Serialize() → byte[]（header + origins + nodes + tail）
  → 自校验：反序列化一遍，比对 originCount/nodeCount/每个 origin 的类型与字节长度/尾块 raw
  → 写入 <target>.tmp → 重新读取 tmp，逐字节比对
  → 目标存在：复制为 <target>.bak
  → File.Move(tmp, target, overwrite)
  → 记录保存事件（路径、字节数、SHA-256、耗时）
```

不变量（保存前后都校验）：

- 引用完整性：所有 `thisOrigin/backOrigin`、`nodeIndex/indexs/startIndex/endIndex/index0..3/index1/2` 必须落在 `[0, originCount)` 或 `0xFFFFFFFF`；
- 节点方向：`|direction| ≈ 1`（新数据允许非单位时明确标注，不静默改）；
- 记录长度：`Prefab` 记录体长度必须与当前 `prefab.def`/PDD 的 `nodeCount` 一致，否则拒绝保存该文档并提示 Prefab 不兼容；
- 尾块：必须 40 B 且口令字节不变（编辑器不重写口令）。**尾块写入策略**：保存编辑器状态时写 `+0x00..+0x0B`（起点）与 `+0x18..+0x23`（相机位置），`+0x24` **V7 按 `V7=(cameraY+250)/10250` 重算**（上限 1.0，下限暂取 0；反汇编 `0x501FD0` 已 observed）；只移动起点时可保留相机组原值，反之亦然。读侧：载入器强制读 12 B 起点（EOF 即加载失败）；编辑器读 12 B 口令做 memcmp，不匹配则静默跳过相机恢复（不报错）；
- 索引/包围盒：保存前可选择重算 `dataHead`（见 §5.4），重算规则与加载期 `WorldChunkIndex` 消费一致。

### 4.3 风险与对策（来自字节核验）

| 风险 | 实测依据 | 对策 |
|---|---|---|
| 浮点经文本中转改字节 | 221,135 个 f32 中 `%.7g` 往返失配 120,358（54.4%），`%.3f` 失配 167,550 | 全链路二进制 `float` 直传；禁止 JSON/文本/`Math.Round` 作为保存通道；如需日志只打印只读快照 |
| 索引重排 | 原始 10 张图 38,907 个引用 | 句柄 + 全局重映射 + 保存前校验（§5.2） |
| 尾块被猜错 | 语义 unknown | raw 保留、不解释；G-A 逐字节门禁 |
| 记录长度依赖外部 PDD | `Prefab` 长度 = 61+16·n，n 来自 PDD | 读/写/改 `prefabNum` 都先解析 PDD；版本不匹配就拒绝 |
| 既有 ID 被覆盖 | `Road.unknown`（100000+ 分组 ID）、`BusStop.stopID` UID | 只读字段原样写回；新建对象 UID 分配（max+1，不回收）单测 |

### 4.4 测试

- **L1 合成 fixture（CI，不依赖 base）**：F1 最小（1 Model + 1 节点 + 40 B 尾块）；F2 全类型（13 类各 1 条，含 `0x05`/`0x0F` 两个真实数据缺失路径与变长数组）；F3 边界（0 长度数组、`PrefabTerrain.reserved != 0`、`rotY = 0x8000`、非单位方向读回原值）；F4 负例（magic 错、尾块 39 B、origin 中间截断、未知类型码）——必须抛异常且信息带偏移。
- **L2 真实数据回归（开发机/挂了 base 的 CI，只读 `base/`，不复制进仓库）**：13 张可解析的 `base/map` 地图（含主界面 `ui.mbd` 与 3 张 `test-*` A/B 样本）+ `opalin/new1.mbd` 共 14 个 `.mbd` 全量 `read → write → cmp`，断言逐字节相同；断言输出长度 == 原长度（防"又少 40 B"回归）。
- **L2 负例 · 跨 base**：`nj.mbd`（2016 第三方 mod 地图）引用当前 `prefab.def` 不存在的 prefab #59 → 期望解析在 origin #219 处**明确报错**（带 origin 索引与偏移），不崩溃、不写出任何文件；若换用其配套 base 则可完整解析并纳入正向样本。
- 命令：`dotnet run --project tools/BusDriver.Smoke -- --mbd-editor-tests`（输出 `MbdEditorTests PASS/FAIL`，exit 0/1）；同时保留既有 `--mbd-tests`。

## 5. 编辑数据模型（P0-B，对应 7.3.3 / M6-11/13）

### 5.1 `MbdDocument`

```text
MbdDocument
├── MbdFile Payload            // 线格式：origins[]、nodes[]、counts
├── EditorTail Tail            // 40 B raw
├── string SourcePath / SourceKind（VFS / 物理文件 / 内存）
├── byte[] BaselineBytes       // 打开时字节（G-A 对照）
├── bool IsDirty
├── HandleTable                // origin/node ↔ 稳定句柄
├── EditCommandStack / UndoStack（二进制快照环）
└── 视图元数据：版本号、最后保存时间、内容的 SHA-256
```

公开核心操作（全部可在无头测试中驱动）：`Open`、`Save/SaveAs`、`Select`、`MoveNode`、`TranslateOrigin`、`SetProperty`、`CreateOrigin`、`DeleteOrigin`、`Copy/Paste`、`Undo/Redo`、`Validate`。

### 5.2 索引重映射（增删/重排的唯一入口）

必须重映射的字段（按 `MbdFile` 类结构清点，实施时以代码为准）：

| 结构 | 字段 |
|---|---|
| `MbdNode` | `backOrigin`、`thisOrigin` |
| `Road` | `startIndex`、`endIndex` |
| `Prefab` | `indexs[]` |
| `Building` | `index0..index3` |
| `Model`/`AnimatedModel`/`BusStop`/`NoWeather` 等 | `nodeIndex`（或等价字段） |
| `Mover`/`QuestPoint`/`MissionPoint` | `nodeIndexs[]` |
| `CutPlane` | 两个节点索引（`index1/index2`） |
| `MissionModel` | 节点/任务索引字段 |

规则：删除 origin 时，若有节点/记录引用它 → 要么先解除引用并标记孤立节点，要么拒绝删除并提示（原版有 `Node %u was orphaned and removed.` 等修复文案，行为按 B3 取证后对齐）；插入只允许追加到数组尾部起步（避免既有记录位移），需要插入中间位置时统一走"重建数组 + 全量 remap + 全量校验"。节点数组索引与 origin 索引是两套独立重映射，不得混用。

### 5.3 新建/删除/默认值

- 各类默认构造器已存在（`new Model(index)` 等），可作为 `New Item` 初始值；字段初值按类型给出安全默认（位置取相机焦点地面点、方向单位化、`distance` 钳制 ≤3、`flag=0`）。
- 新 UID：`BusStop.stopID` 取现有最大值 +1（不回收）；`Road.unknown` 若确为分组/区段 ID（§2.3），新建时复制相邻道路的取值并单列待取证项，不臆造新规则；`Building.seed` 保持 0 或复制相邻项（unknown）。
- 删除：先做引用检查 → 生成 Undo 快照 → 删除并重映射 → 校验器检查孤立节点 → 视图重建。

### 5.4 `dataHead` 包围盒重算

`NodeBoundData` 的 `bound1/bound2` 被 `WorldChunkIndex.GetOriginCenter` 等消费；仓库目前**没有任何重算代码**。节点移动/新建后必须按 origin 实际几何（节点位置 + 记录中的模型/道路尺寸）重算包围盒。重算公式按"保守 AABB 包含全部关联节点与派生几何"实现，并在原版打开验证时确认可用；若后续取证到 KDOP 语义再替换（不阻塞）。

### 5.5 Undo/Redo 与剪贴板

- Undo 快照以"序列化后的完整文档字节"入环形缓冲（默认 32 步），恢复时重建句柄表并按句柄恢复选择；结构编辑与属性编辑统一走它，保证一致性。
- 剪贴板 `/home/~clpbrd.mbd`：把选中 origin 及其引用节点导出为**局部 MBD**（局部索引从 0 开始，尾块保留但标记为剪贴板），`Paste` 时做"局部→全局"重映射与位置偏移（偏移量由当前相机/吸附点决定）。格式与主 MBD 同构，可被 `MbdFile` 直接读写。原版剪贴板内容细节为 B4 unknown，行为标注为项目实现。

### 5.6 校验器 `MbdValidation`

输出分级诊断（error/warning/info）：悬空引用、节点方向非单位、`direction` 为 NaN/Inf、`tangent ≤ 0`、`roadNum/modelNum/prefabNum/busStopNum` 越界或缺 def、Prefab↔PDD 节点数不符、`MissionModel` 的 mission token 不在当前任务表、尾块缺失/口令异常、文件长度恒等式不成立。保存前校验 error 非空则拒绝写出（可"强制保存"但必须记录并二次确认）。

## 6. 热重建与视图同步（P0-C，支撑 7.3.4）

### 6.1 现状障碍（需先改造）

- `WorldChunkIndex` 只在 metadata 阶段构建一次，`_origins` 私有；`WorldChunkManager` 卸载区块时整体 `Free` 子节点，**没有 origin→Node3D 映射**；节点名（`model_{originIndex}_...`）直接含索引，重排后失效。
- 4 个纯 registry handler 在区块重载时会重复登记（City/QuestPoint/NoWeather/MissionPoint）；`TerrainNormalStitcher`、`RoadTerrainBoundaryCache` 等派生缓存无失效机制。
- AI 交通用引用计数保活区块（`WorldChunkManager.Traffic.cs`）并在 chunk 就绪/卸载时通知锚点 → 编辑期重建 chunk 必须配套通知或关闭交通。

### 6.2 新增 API（`WorldChunkManager` / `WorldChunkIndex`）

```
RebuildChunkIndex()                      // 编辑后重建 origin→chunk 归属
RespawnOrigin(uint originIndex)          // 释放旧节点 → handler.Spawn → 挂回 chunk/map root
RespawnOrigins(IEnumerable<uint>)        // 分帧批量（每 N 个让一帧，沿用现有 LoadChunkAsync 节流）
GetOriginNode(uint) → Node3D?            // 拾取/高亮/调试
PauseStreaming()/ResumeStreaming()       // 编辑期固定加载范围
NotifyChunkRebuilt(chunk)                // 交通/派生缓存回调
```

### 6.3 脏邻域表（编辑后必须重建/刷新）

| 编辑对象 | 自身 | 邻域/全局 |
|---|---|---|
| Model / AnimatedModel / MissionModel / BusStop / City / NoWeather / QuestPoint / MissionPoint / CutPlane | 该 origin | 节点移动 → chunk 归属 + `dataHead` |
| Mover | 该 origin（含路径动画） | 多区块归属重算 + 引用计数 |
| Road（节点/属性） | 该 road | 前后相邻道路（护栏链）、相邻 Prefab（地形邻接）、`RoadTerrainBoundaryCache`、`TerrainNormalStitcher`、该 road 的 sign（随重建自动） |
| Road.signs[] | 该 road 的 sign 子节点 | 仅该 road |
| Prefab（地形/节点） | 该 prefab | 相邻道路地形条带、共享同一 PDD 的 prefab |
| Building | 整条建筑链（链头节点） | 相邻建筑链 + `dataHead` |
| 新建/删除/重排 | 全局 | 索引重建 + 全量 remap + 保存校验 |

## 7. 编辑器 UI 与交互（P0-D / P1-E，对应 7.3.4 / M6-16）

### 7.1 场景与相机

- `MapEditorScene`：持有 `WorldChunkManager`、`EditorViewport`、`EditorHud`、拾取/Gizmo、文档与控制器。入口：控制台 `edit [map]`、`scenes/dev/MapEditorTest.tscn`（开发/自检）。**默认地图 `bus1`、默认流式加载**（`BUSDRIVER_EDITOR_LOAD_ALL=1` 才全图）：流式半径由俯视相机高度与 FOV/aspect 计算（`viewR=√((h·tan(fov/2))²+(h·tan(fov/2)·aspect)²)`，`LoadRadius=clamp(viewR×1.15,256,4096)`、`UnloadRadius=×1.6`），画面外内容不加载；pin 同样按半径过滤（选中 pin 强制保留）。
- 相机（2026-10-29 用户按原版截图确认）：**默认俯视 top_camera，固定朝下、不能旋转**；**按住鼠标右键拖动 = 平移视角位置（XZ）**；滚轮 / PgUp / PgDn 调整缩放/高度（即尾块 V7，`cameraY=V7×10250−250`）；保存时把相机 XZ+Y 与派生 V7 写回尾块。`C` 切 free_camera 为可选调试（原版 free 模式写 `top_camera+0x58` 有越界风险，inferred，移植不照抄）。

### 7.2 拾取、框选与高亮

- 原版编辑器视觉（2026-10-29 用户截图 + 反汇编 observed）：节点以彩色 pin 显示，左键单击选中节点。**颜色 100% 来自 `ico_node_*.dds` 像素**（16×16 24-bit RGB，`.mat` 不传颜色），官方映射：origin 节点（节点 `flag` bit0=1）→ `ico_node_in`（红 246,3,43）；普通节点（bit0=0）→ `ico_node_all`（绿 3,246,36）；NoTraffic 路 origin → `ico_node_in_nt`（红+白 X）；sign → `ico_node_sign`（蓝 109,128,237）；cut plane → `ico_node_cut`（黄 255,242,0）；BusStop(0x0E) → **`ico_node_start`**（橙 227,178,98；命名误导，起点实际用 `startpos.mat`）；mission point(0x05) → `ico_node_mission`；其它 item → `ico_node_item`（紫）；悬停/选中覆盖 `ico_node_sel`（黄星芒）。绘制调度：仅 top_camera 活动时；当前物体类型为 BusStop 时只画车站 pin。
- pin 为**固定 12×12 屏幕像素**、轴对齐屏幕 billboard、无旋转/无距离缩放（原版 `push 0xC,0xC`、半宽 6.0 @0x6AB250）；实现用 MultiMesh+按深度缩放 shader 或 Sprite3D FixedSize，保留 2 万+ pin 性能。
- 拾取优先屏幕空间 pin 最近命中；保留"代理几何 + `set_meta` 记录 origin 索引"的物理射线作为后备。框选：屏幕矩形 → 候选 pin 投影相交；结果写入选择集（句柄）。
- 高亮：选中 pin 换成 `ico_node_sel` + 放大/白框，不修改文档数据；提示当前类型/坐标/长度（原版 pin 标签文案格式 `Road:%d, len:%.2fm`、`Buildings:%d, len:%.2fm` 已取证）。

### 7.3 移动/旋转/高度/吸附

- Gizmo 平移/旋转/缩放 + 高度工具（`Height : [ %0.2f ]` 状态显示）；`Grid` 7 档吸附（10 cm…5000 cm），默认 100 cm；`Set Defaults`（Space）恢复默认工具参数；`Place Start Position`（S）修改地图起点——起点即 40 B 尾块的 `+0x00..+0x0B`（2026-10-29 A/B observed），保存写入策略见 §4.2。
- 所有编辑只改文档字段（core），视图通过 `RespawnOrigin` 更新；拖动过程用 transient 快照，释放鼠标时合并为一条 Undo。

### 7.4 HUD / Help / 下拉

- 工具栏按 §2.4 id 复刻，**底部栏布局**（原版截图 2026-10-29 确认）：左列 `New Map` / `Load Map` / `Save Map`，第二列 `Set Defaults` / `Build Map` / `Run Map`，第三列 `Quit` / `Help` / `Settings`；中间坐标 `[ x , z ]`；右侧 `Current Edit Mode` / `Current Item Type` / `Grid` 三行 + 值（如 `None` / `Model` / `10 cm`）。本机汉化版把 Help 改写为"现代旗舰汉化"、按钮文字为中文；移植用 `editorhud.esc` 英文原件文案，中文后置。
- **属性编辑 UI 形态决定（2026-10-31）**：采用**浮动对话框窗口**（嵌入式 Godot `Window`，原版"模型设置"风格），不做右侧边栏。理由：原版即窗口式；3D 视口 + 底部 HUD 已占满屏幕；各类型字段差异大，用**一个窗口框架 + 按类型切换的 schema 行**能保证所有类型 UI 风格统一（同一标题栏/行布局/`OK`·`Use as Default`·`Cancel` 按钮），后续类型只加字段构建器，不新增窗口框架。边栏可作为以后 Settings 的可选形态，不在本轮。
- **Model 属性窗口初版字段**（用户提供原版截图 2026-10-31；`Model` 记录/`model.def`/PMD 语义已核对）：`Position`（节点坐标 3f）、`Rotation`（3f，**度**，不归一化）、`Scale`（3f）、`Model`（`model.def` 条目下拉，值 `modelNum`）、`Type`（当前 PMD 的 look 下拉，值 `matNum`，失败回退 `default`）、`Depth`（`Model.distance` 0..3，显示 `Default (0)`/1/2/3，映射未取证不臆造）；`OK` **即时生效**（transform 直接同步；**modelNum/matNum 变化原地重建该 origin 的节点**，无 `ReloadMap`；Undo 记录；未加载 origin 只改文档待流式加载）、`Cancel` 不改文档、`Use as Default` 存会话内类型默认值。其它类型复用同一窗口框架，逐项补 schema。
- `Grid` 7 档；`Current Item Type` 14 项（含 `Services point` 只读项）；`Current Edit Mode` 15 项。
- 帮助窗（F1）从 `editorhelp.esc` 生成：分组标题 + 键位/功能两列（`Set Defaults/Find Edge/Camera Mode/…/Item type shortcuts/Other shortcuts`），`Close` 按钮；文本用英文原件的字符串，中文/本地化后置。
- 图标/指针：DDS→`ImageTexture`（`DdsFile`）；背景地图层用 `bcgmap`/`startpos` 占位，后续可替换为俯视缩略图。
- **已知资产缺口**：`base/material/editor/bcgmap.dds` 在数据中缺失（`.tobj` 有引用、文件不存在）→ `Background (0/1)`（`A`）的背景图 V1 无法复原；回退为"自生成俯视缩略图/纯色底"，标注偏差。其余图标（`ico_node_*`、`ico_height_sel`、`startpos`）与指针（32×32、带 alpha）齐备。

### 7.5 文件与对话框

- `Load Map`：Godot `FileDialog`（过滤器 `Map Binary Data Files (*.mbd)`），默认目录 `base/map`（经 VFS 只读打开）与用户目录；`Save Map`/另存：默认用户目录，显式"写入 base/map（先备份）"开发选项；`Quit` 前若 dirty 提示保存（原版文案 `Do you want to save current map ?`）。
- `Run Map`（50）：保存校验后进入驾驶/预览（等价 `map <name>`），用于快速验证；`Build Map`（35）语义 unknown（B6）→ V1 实现为"全量校验 + 重建派生缓存"，标注为项目实现。
- `Import`（I）：见 §8.6，未取证前只提供"作为只读参考打开"路径。

### 7.6 快捷键映射（31 条）

编辑器 InputMap 按 §2.4 表逐条建立 `editor_*` action，键位以 DirectInput 名映射到 Godot `Key`（`numminus/numplus/key0..9/f1/f3/f5/f7/uarrow…`）；`grave` 保留给控制台（控制台打开时锁输入）。`edit_27…31`（F7/9/0/G/F3）先不绑定，取证后再补。快捷键表在 `docs/debug-console.md` 的 `controls.def` 兼容层落地后可被 `bind_cmd` 覆盖（后置）。

### 7.7 控制台接驳

- `edit [map]`：无地图名时打开空编辑器；有地图名时直接加载（`edit bus1` 为本机历史常见用法）。宿主接口 `IMapEditorConsoleHost`，实现放 `src/console/hosts/`，照 `IRouteConsoleHost`/`IWorldConsoleHost` 范式注册。
- 移植扩展命令（非原版）：`editor save`、`editor reload`、`editor select <index>`、`editor validate`、`editor stats`、`editor camera <free|top>`；全部 `privileged`，仅在编辑器宿主存在时可用，其余情形保持原版 `not implemented in this port` 文案。
- `map`/`preview` 仍走运行时语义（驾驶/预览），不与编辑器混淆。

### 7.8 编辑器设置

原版 `/home/edit.ini` 为二进制 blob（571 B，语义 unknown，B6）。V1 不追求原样兼容：编辑器状态（相机、Grid、最后打开目录）存 `user://editor/editor.cfg`（键值文本），并在文档标注偏差；若后续取证到 `edit.ini` 字段，可加迁移层。

## 8. 逐项功能设计（M6 映射）

### 8.1 M6-10 打开 `*.mbd` 并渲染全部 origin 类型

- 路径：`edit [map]` 或 `Load Map` 对话框 → `MbdDocument.Open`（VFS 优先，`IMapSource` 支持任意路径）→ `WorldChunkManager.LoadMapMetadata` + 全图/范围加载 → HUD 显示 counts。
- 验收：10 张地图 + `new1.mbd` 全部打开不崩（`bus1` 7615 origins / 16547 nodes）；类型覆盖 11 种（`0x05/0x0F` 无数据样本，用合成 fixture 覆盖）；异常地图（截断/未知类型）给出明确错误而非崩溃。

### 8.2 M6-11 选择 / 移动 / 新建 / 删除 + Item/Node Properties

- 选择：射线/框选/列表（`Current Edit Mode` 切换工具）；属性编辑采用**统一浮动窗口 + 类型 schema**（见 §7.4）：Model 初版已定义 Position/Rotation/Scale/Model/Type/Depth；后续同框架补 Road/Prefab/Building/BusStop 等字段（Item/Node 分组）。编辑即校验（范围/单位化/越界提示）。
- 新建：`Current Item Type` 选择类型 + `New Item` 在相机焦点放置；道路/Prefab 新建归 L4（后置）。
- 删除：引用检查 + 确认 + Undo 快照。
- 验收：移动一个 Model/BusStop 后视图更新、保存重载后位置一致；节点属性编辑后道路/地形重新生成且无裂缝；`--mbd-editor-tests` 覆盖 CRUD/重映射。

### 8.3 M6-12 保存往返保真

见 §4；验收 = G-A 自动门禁（13 张可解析图 + new1 逐字节）+ G-B（编辑后重载语义一致）+ G-C（原版手工打开 2 张：`bus1` 与 `test-default`；`w.mbd` 因来源存疑不用）。

### 8.4 M6-13 复制/粘贴与 Undo/Redo

剪贴板按 §5.5；Undo/Redo 按 §5.5 与 §3.2 D3；验收：复制 1 个 Model 粘贴到别处 → 保存 → 重开断言两份 origin；Undo 后字节与操作前快照一致；连续 20 步 Undo/Redo 后文档校验通过。

### 8.5 M6-14 `Services point` 与 Prefab 兼容

- `Services point`：类型下拉可见、选中提示未实现、不可新建/保存；读侧遇到未知类型码仍拒绝。
- Prefab 兼容：改 `prefabNum` 或导入含 Prefab 的地图时，校验 `prefab.def` 存在且 PDD `nodeCount` 与记录长度匹配，否则拒绝并提示（对齐原版 `The new prefab is not compatible with the original one !` 语义）；记录体长度按 PDD 反查，不允许手填。**真实负例**：`nj.mbd` 的 origin #219 引用 prefab #59，而当前 base 只有 0..58 → 必须明确拒绝（而非崩溃或猜长度）。

### 8.6 M6-15 Import（依赖取证）

- 已取证：对话框同时支持 `*.mbd`/`*.sii`；导入成功文案 `map %s was imported with <%g %g %g> offset`。
- 语义 unknown（B3）：是整体合并、替换，还是把外部地图按偏移插入当前图？V1 先实现"导入为只读参考地图"与"外部地图整体另开"两条安全路径；待 B3 取证后再实现选区合并/偏移。任何 Import 都必须经过 Prefab 兼容与索引重映射校验。

### 8.7 M6-16 快捷键 / 操作流程对等

- 31 条 `edit_*` + 相机绑定（§2.4）落地为 InputMap；`editorhelp.esc` 帮助窗逐条列出；HUD 模式/类型/Grid 下拉与原版同构。
- 偏差：`edit_27…31` 未绑定（unknown）；`Build Map`/`Run Map`/`Settings` 的具体行为按项目实现标注；属性面板文案自行设计（B7）。

## 9. 与运行时/玩法的联动（7.3.7）

- **只读查看**：任务/线路数据可在编辑器中定位——BusStop 的 `stopID` UID、`bus_line_data.node_index`、Mover 路径节点、QuestPoint/MissionPoint、City/NoWeather 区域；HUD/属性面板显示这些字段，不修改任务 SII。
- **编辑后的回归**：保存地图副本后跑 `MapDriveTest`（流式加载/碰撞/车辆出生）、`RouteDriveTest`（`schoolbus2`/`airport1` 线路）、`SignIdleAudit`（全图 sign 静止）、`WorldLoadTest`（渲染），确认没有因编辑器改动破坏运行时假设。
- **任务写侧**（`/def/mission/*.sii`）不进入本阶段；原版编辑器有该能力（§2.4），记为后续可选任务。

## 10. 实施批次、工作量与排期

> 量级参考：S ≤ 3 天、M ≤ 1.5 周、L > 1.5 周（单人，含测试与文档）；总工期对齐 roadmap 的 6–10 周。批次顺序允许 E1/E3 并行。与代码清点工作包的对应：E1≈P0-A、E2≈P0-B、E3/E4≈P0-C/P0-D、E5≈P1-E、E6≈P2-G。

| 批次 | 交付 | 关键门禁 | 量 | 对应 |
|---|---|---|---|---|
| **E0 取证收口与入口骨架** | `edit [map]` 命令接编辑器（空场景/退出）；`MapEditorTest.tscn` 骨架；B1–B7 取证任务列表与批量 recon 脚本 | `edit` 不再打印未实现；场景可进可退 | S | 7.3.1 |
| **E1 读写保真** ✅ | `EditorTail` + `SaveToFile` 不变量 + `MbdTailBlock`/`MapFileWriter` + `--mbd-editor-tests`（F1–F4 + 13 张可解析图 + new1 + `nj.mbd` 负例） | **G-A 逐字节（13 张可解析图 + new1）**；负例全部报错且不写坏文件 | S–M | 7.3.2 |
| **E2 文档模型**（✅ E2-lite） | `MbdDocument` + 稳定句柄 + 索引重映射 + `MbdValidation` + Undo 栈 + 起点/相机 V7 + 原子保存（全部 core，无头可测）；新建 origin/剪贴板/包围盒重算留待 E4 | `--mbd-editor-tests` 全绿；构造型地图编辑/撤销/保存重载断言 | M–L | 7.3.3 |
| **E3 只读浏览 → 可编辑闭环** ✅ | 场景 + 相机 + 拾取 + 高亮 + HUD + 网格吸附移动 + 改起点/相机 + Undo/Redo + 原子保存/重载 + `edit` 控制台入口（原版 HUD 皮肤/属性面板/Gizmo 留待 E4/E5） | 10 张图打开；`test-default` 编辑闭环 PASS；截图 | M | 7.3.4 |
| **E4 编辑与热重建** | `RespawnOrigin(s)` + 索引重建 + 脏邻域 + registry 幂等 + 编辑期暂停流式；L1 类型变换/属性编辑 | 移动/改属性 → 视图更新 → 保存 → 重载断言一致；`MapDriveTest` 回归 | M | 7.3.4 |
| **E5 HUD/快捷键/文件对话框** | `editorhud.esc`/`editorhelp.esc` 布局、9 按钮 + 3 下拉 + 状态区、31 条快捷键、Grid 7 档、Load/Save/另存 | 截图对照布局；键位逐条自检；M6-16 证据 | L | 7.3.4/7.3.6 |
| **E6 保存/导入/兼容/验收** | 覆盖 base 的显式导出（含 `.bak`）、Import 安全路径、Prefab 兼容、`Services point` 策略、10 图保存-重载、原版手工门禁 | G-B/G-C；M6-10…16 逐项证据 | M–L | 7.3.5/7.3.6 |
| **E7 其余类型属性窗口**（✅ 用户追加） | BusStop（Misc Item）/ Mover / MissionModel / City / Building 五页 schema + core 五类快照/编辑 API + `CityDefLoader`/`MissionRefIndex`/building scheme；OK 即时 Apply + Undo；recon 110/112/115/118/120 | 五页自检 PASS；`--mbd-editor-tests` 不回归；截图对照原版 | M | 7.3.4 后续 |

**排期建议**：E0+E1 立即启动（不依赖 M3 验收，且是最小风险交付）；E2 与 E1 尾段重叠；E3 在 E1 后即可交付"只读浏览器"（roadmap 风险缓解要求的第一个可用形态）；E4/E5 在 M3 收尾后投入；E6 依赖 B3/B5 取证，可与 E5 并行。

**实施进度（2026-11-04）**：E1 ✅、E2-lite ✅、E3 ✅、E4a ✅（俯视相机 + 官方 DDS pin + 底部 HUD）、E4b ✅（默认 bus1 + 视距流式 + pin 半径过滤 + mover 跨区块整条加载验证）、E5 初版 ✅（Model 属性窗口 + 通用 schema 框架；**OK 即时生效、无需重载**；**P 详情模式 + 点击开详情页**、OK 主按钮区分、选中框去掉额外球体）、**E6 属性窗口 ✅**（Road Edge Properties / Prefab Edge Properties / Signs Properties；`PropertyWindow` 扩展复选/单选/左右分栏/列表/自定义按钮；core `RoadEdit`/`PrefabEdit`/`SignEdit` + `TryRead*/Apply*`；recon 取证原版 `RT_DIALOG` 100..121 与 flag 位）、**E7 属性窗口 ✅**（BusStop Misc Item / Mover / MissionModel / City / Buildings Edge 五页；core `BusStopEdit`/`CityEdit`/`MoverEdit`/`MissionModelEdit`/`BuildingEdit` + `TryRead*/Apply*`，含 `Origin.distance`；`CityDefLoader`/`MissionRefIndex`/`BuildingDefLoader.Schemes`；recon 取证 `RT_DIALOG` 110/112/115/118/120 与共享窗口过程 0x528650）。回归：`--mbd-editor-tests` E1 81 + E2 **749 checks**；Godot `MapEditorTest` **843 checks**，均 exit 0；默认 smoke 82；bus1 初始 `chunks=4/485`、`pins=335/24162`，远移不累计；mover 4700（span 3123 m）实例 1→1→0→1；Model/ModelNum 原地重建/非法值拒绝/未加载 origin 只改文档、详情模式 P/单击/Esc、OK 主按钮样式、overlay 无线框外球体；Road 7 复选 flag 位/Show in ui map 反相/Terrain gating/右列 Quad 钳 64/Reset Stamps 拒绝/Edit Signs 打开 Signs；Prefab 四 flag 位/Node 0..3/Distance/Apply+Undo；Signs 列表 Add/Remove/多板启用/Board/Direction/Arrow/Text/Road/Close 即 Apply；BusStop 只读 Name/Unique ID/Used in + Apply 只写 stopNum；City token/Width/Height；Building scheme/Generic 哨兵/No Acc/Edge index 只读；Mover 5 flag/Remove 门槛/Append 禁用；MissionModel missions 列表 Add·Remove/Position MoveNode 等自检通过。V7 与 pin 图标映射均由反汇编确定（`cameraY=V7×10250−250`；pin 颜色来自 `ico_node_*.dds` 像素）。剩余：E4b 热重建/新建/Gizmo/包围盒、Item 属性页、Reset Stamps 取证、Prefab Navigation/light model 写回、单位换算、E5 皮肤/31 键、E6 Import/原版门禁，详见 [map-editor-impl.md](map-editor-impl.md)。

## 11. 测试与验收

### 11.1 三层测试

| 层 | 位置 | 内容 |
|---|---|---|
| L1 合成（CI） | `tools/BusDriver.Smoke` | 构造 byte[] fixture：全类型、边界、负例、CRUD/重映射/包围盒/校验/剪贴板/Undo |
| L2 真实数据（开发机/挂 base 的 CI） | 同上，只读 `base/` | 13 张可解析 base 图（含 3 张 `test-*` A/B 样本）+ `new1` 的 `read→write→cmp`；`nj` 为跨 base 负例；编辑后保存→重载→校验；不复制游戏文件进仓库 |
| L3 人工/可视 | `scenes/dev/MapEditorTest.tscn` + 截图 env | 布局/图标/拾取/相机/拖动；原版手工打开门禁 |

### 11.2 命令与场景

```powershell
dotnet run --project tools/BusDriver.Smoke                                  # 默认 smoke（含既有回归）
dotnet run --project tools/BusDriver.Smoke -- --mbd-editor-tests           # 新增：保真/文档/重映射
dotnet run --project tools/BusDriver.Smoke -- --mbd-editor-tests "E:\path\to\base"   # L2 真实图
& 'D:\Application\Godot_v4.8-beta1_mono_win64\Godot_v4.8-beta1_mono_win64_console.exe' --path . --headless --fixed-fps 60 scenes/dev/MapEditorTest.tscn
# 自检：BUSDRIVER_EDITOR_SELFTEST=1（输出 MapEditorTest PASS/FAIL，exit 0/1）
# 隔离目录：BUSDRIVER_EDITOR_HOME=<tmp>；截图：BUSDRIVER_EDITOR_CAPTURE=<png>（去掉 --headless）
```

`MapEditorTest` 自检项（草案）：①打开 `test-default.mbd`（174 B，原版保存的最小图）；②拾取命中预期 origin；③移动节点 → `RespawnOrigin` → 断言节点世界坐标；④改一个属性 → 保存临时目录 → 重读断言；⑤新建+删除+Undo/Redo → 字节回滚断言；⑥保存文件含 40 B 尾块且口令字节正确；⑦未修改打开→保存与原件逐字节相同（小图）；⑧异常地图（`nj.mbd` / 截断）拒绝打开且打印偏移。

### 11.3 验收矩阵（M6-10…M6-16）

| 项 | 验收证据 | 批次 |
|---|---|---|
| M6-10 | 13+1 图全解析（L2；`nj.mbd` 需对应 mod base，否则明确拒绝）；Godot 全量加载统计；异常图明确报错 | E1/E3 |
| M6-11 | 移动/属性/新建/删除的 core 断言 + 场景自检 + 保存重载一致 | E2/E4 |
| M6-12 | G-A 逐字节（13 张可解析图 + new1.mbd）；编辑后 G-B；G-C 手工（`bus1` + `test-default`）；尾块字段分组已由原版 A/B 三样本确认（§2.3） | E1/E6 |
| M6-13 | 剪贴板往返断言；20 步 Undo/Redo 后校验通过 | E2 |
| M6-14 | `Services point` 只读策略自检；Prefab/PDD 不匹配负例 | E2/E6 |
| M6-15 | Import 安全路径自检 + 取证结论；无证据前不宣称对等 | E6 |
| M6-16 | 31 条快捷键 InputMap 自检 + HUD/帮助布局截图 | E5 |

### 11.4 回归

默认 smoke、`--mbd-tests`、`VehicleDynamicsTest`（8/8）、`MapDriveTest`（流式 + 全图）、`RouteDriveTest`（默认 `schoolbus2`）、`SignIdleAudit`、`WorldLoadTest`、`DebugConsoleTest`。编辑器改动不得改变运行时加载结果；`MbdFile` 改动后必须复跑全部 MBD 相关 smoke。

### 11.5 性能与内存预算（目标，实施时实测记录）

| 指标 | 目标 |
|---|---|
| 打开 `bus1`（含全图元数据） | ≤ 10 s（参考现有全图加载约 8 s） |
| 保存 `bus1`（序列化+写盘+读回） | ≤ 2 s |
| 单 origin 重建 | ≤ 150 ms |
| Undo 恢复 | ≤ 300 ms |
| 编辑器内存峰值 | ≤ 1 GB（含全图区块） |

## 12. 风险登记

| 风险 | 影响 | 缓解 |
|---|---|---|
| 保存破坏原版兼容（尾块/口令/字段顺序） | 地图无法被原版打开 | G-A 逐字节门禁 + 原子写/备份 + G-C 手工双端验证；不一致拒绝落盘 |
| 证据缺口（尾块语义、Import、剪贴板、Services point、Build/Run） | 部分功能延期或只能标"项目实现" | 功能分级/门禁；E0 批量 recon；缺证据的功能不假装对等 |
| 派生几何耦合（道路/地形/sign/护栏/建筑链） | 编辑后画面接缝、碰撞错误 | L4 后置；脏邻域表 + 全图重载兜底；编辑后跑 `MapDriveTest`/`SignIdleAudit` |
| 全图编辑内存/加载时间 | 低配机器卡顿/崩溃 | 编辑期固定范围加载；全图模式仅基准/验收用；内存预算门禁 |
| 索引即身份导致错位 | 保存出坏图（最危险） | 句柄层 + 全量 remap + 保存前校验 + 负例测试 |
| 无通用 SII→Control 渲染器，HUD 工作量大 | E5 拖期 | V1 手写布局；通用 UI 后置；先交只读浏览器与功能 UI |
| Undo 快照内存 | 长时间编辑占用升高 | 环形缓冲、可配置深度、快照压缩可选 |
| VFS 只读与"打开任意路径"冲突 | 违反架构约束 | `IMapSource`/`IMapWriteStore` 边界；修订 `docs/vfs.md` |
| `base` 为 `.scs` 时编辑器无法写回 | 发布形态下不可用 | 禁止覆盖 `.scs`；保存到用户目录/导出为模组；Phase 5 后补 `.scs` 写支持 |
| 原版编辑器无法在 CI 运行 | G-C 无法自动化 | 手工一次性验收并记录；以 G-A/G-B 自动门禁兜底 |
| 与并行任务写冲突 | 文件互相覆盖 | 按批次写范围隔离（`src/core/editor/`、`src/editor/`、`src/core/fs/MbdFile.cs` 分属独立任务）；Lead 统一跑最终回归 |

## 13. 文件级实施入口

> 实际落地文件与 E1–E3 验证结果见 [map-editor-impl.md](map-editor-impl.md)；下表保留原规划（E4–E6 仍需新建的项以"待建"标注）。

**新增（core，自动进 smoke）**

- ✅ 已落地：`MbdTailBlock.cs`、`MapFileWriter.cs`、`MbdDocument.cs`、`MbdIndexRemap.cs`、`MbdValidation.cs`、`MbdUndoStack.cs`、`MbdEditCommands.cs`、`EditorSelection.cs`
- 待建（E4/E6）：`MbdNodeBounds.cs`（包围盒重算）、`PrefabCompatibility.cs`（交互式兼容检查）、`MbdClipboard.cs`（`~clpbrd.mbd`）、`IMapSource.cs`（任意路径打开，当前用 VFS + `FromBytes`）

**新增（Godot）**

- ✅ 已落地：`src/editor/dev/MapEditorTestScene.cs` + `scenes/dev/MapEditorTest.tscn`、`MapEditorController.cs`、`MbdDocumentAdapter.cs`、`IMapEditorDocument.cs`、`EditorCamera.cs`、`EditorPickService.cs`、`SelectionOverlay.cs`、`src/console/hosts/MapEditorConsoleCommands.cs`
- 待建（E4/E5）：`EditorGizmo.cs`、`EditorHud.cs`（原版 HUD 皮肤）、`EditorHelpPanel.cs`、`EditorPropertiesPanel.cs`、`EditorFileDialogs.cs`、`EditorOriginRespawner.cs`

**修改（最小侵入）**

- ✅ `src/core/fs/MbdFile.cs`：尾块读写、保存不变量、`PrefabTerrain.reserved`、错误信息带偏移、删除 `MapData` 死代码
- ✅ `src/core/console/ConsoleBuiltins.cs`（`edit` 委托 host + bridge）、`src/autoload/DebugConsole.cs`（注册/注销宿主）
- ✅ `tools/BusDriver.Smoke/Program.cs` + `MbdEditorTests.cs` + `MbdEditorDocumentTests.cs`：`--mbd-editor-tests`
- ✅ 文档：`docs/vfs.md`、`docs/debug-console.md`、`docs/parity-checklist.md` §6.2、`AGENTS.md`、`roadmap.md`、`docs/map-editor-impl.md`
- 待做（E4）：`src/world/WorldChunkManager.cs`、`WorldChunkIndex.cs`、`WorldChunk.cs`（索引重建/origin→Node 映射/`RespawnOrigin(s)`/chunk 重建通知）、4 个 registry handler 幂等登记

**约定**：新增 `.cs` 的 `.uid` 由 Godot 生成并提交；不提交 `base/` 或任何 MBD 黄金样本二进制；研究脚本与诊断产物只在 `recon/`。

## 14. 开放问题与取证 TODO

按"是否阻塞交付"排序；每项都有明确的无证据回退方案。

| # | 问题 | 阻塞 | 回退 |
|---|---|---|---|
| Q1 | ~~尾块 V7 语义~~ **已解决**：V7=`(cameraY+250)/10250`（observed）。剩余：V7 下限、free_camera 模式原版越界写 `+0x58`（inferred）、缺尾块旧文件的运行时表现 | 不阻塞 | 实现按 top_camera 语义写；free 模式统一迁移到 top_camera 语义并标注；下限取 0（可后续 A/B 修正） |
| Q2 | `Import` 合并/替换语义与偏移来源 | M6-15 对等 | 先实现"只读参考/整体另开"安全路径 |
| Q3 | 剪贴板 `~clpbrd.mbd` 内容与 Undo 深度/Redo | M6-13 对等 | 采用 §5.5 项目实现并标注 |
| Q4 | `Services point` 存储/枚举归属 | M6-14 | 只读显示 + 明确拒绝 |
| Q5 | `edit_27…31` 功能 | M6-16 完整度 | 先不绑定 |
| Q6 | `Build Map`/`Run Map`、相机模式切换、Grid 吸附真实作用、`edit.ini` 格式 | 交互保真 | 按语义实现 + 标注偏差 |
| Q7 | 属性对话框模板（`game.dll` 不在安装目录） | UI 保真 | 按 flag 位语义自设计 |
| Q8 | `dataHead` 包围盒原版重算规则（KDOP/AABB） | 编辑后流式加载正确性 | 保守 AABB 重算 + 原版打开验证 |
| Q9 | `>/map/%s/%u.sbd` 文件用途 | 保存产物完整性 | 暂不生成，观察原版行为 |

取证按 `docs/recon-workflow.md` 执行（REA CLI 批量脚本 + 本地反汇编 + 数据 A/B），结论写入 `recon/`，只把事实与地址汇入文档。

## 15. 变更记录

| 日期 | 变更 |
|---|---|
| 2026-11-04（E7 属性窗口） | **BusStop / Mover / MissionModel / City / Building 五页属性窗口**（用户要求"这些图片分别是 BusStop、Mover、MissionModel、City、Building 的属性窗口，将其实现"）：`BusStopPropertyEditor`（Misc Item：Model type/Name/Unique ID/Used in，均按 recon 只读或只写 stopNum）、`MoverPropertyEditor`（model/speed/delay/5 flag/Remove node，Append 暂禁用）、`MissionModelPropertyEditor`（Position/Rotation/Scale/Model/Variant/Distance + missions 列表 Add·Remove）、`CityPropertyEditor`（City token/Width/Height）、`BuildingPropertyEditor`（scheme/First Building Generic 哨兵/Look/Rnd seed/No Acc/Edge index·length 只读）；`PropertyWindow` 补 `AddTextFieldRow`/`AddReadOnlyListRow`/`AddGroupRow`/`AddGenericGroupRow`/`AddStackedButton`/`AddStackedTripleRow`。core 新增 `BusStopEdit`/`CityEdit`/`MoverEdit`/`MissionModelEdit`/`BuildingEdit` 与 `MbdDocument.TryRead*/Apply*Edit`（含 `Origin.distance`），`CityDefLoader`/`MissionRefIndex`/`BuildingDefLoader.Schemes`；recon 取证 `RT_DIALOG` 110/112/115/118/120（`recon/map-editor-notes/property-dialogs-extra-2026-11-04.md`）。回归：`--mbd-editor-tests` E1 81 + E2 **749 checks**；Godot selftest 540→**843 checks**；默认 smoke 82；截图 busstop/city/building/mover/missionmodel 五张。 |
| 2026-11-04（E6 属性窗口） | **Road / Prefab / Signs 三页属性窗口**（用户要求"这是道路属性、路口属性、sign属性，请制作这几个的编辑窗口"）：`PropertyWindow` 扩展复选/单选/复选网格/数字行/左右分栏/列表+Add·Remove/自定义按钮集；`OriginPropertyPage` 统一接口，controller 按 origin 类型派发，Road 页 `Edit Signs` 打开 Signs 页。core 新增 `RoadEdit`/`PrefabEdit`/`SignEdit` 与 `TryReadRoad/ApplyRoadEdit`、`TryReadPrefab/ApplyPrefabEdit`、`TryReadSigns/ApplySignListEdit`（无变化不产生 Undo），`IMapEditorDocument`/adapter 同步。recon 取证原版对话框 `RT_DIALOG` 100..121（Road 双份 RoadData、height=厘米、offset/dist 0.01m、Quad 上限 64、ShowInUiMap 反相；Prefab flag bit16/17/18/19；Signs board token/ArrowCode/DirCode/FollowRoad）并修正 `MbdFile` Invert railing/Shift models 枚举。`FitToContent` 重写修复窗口裁切。回归：`--mbd-editor-tests` E1 81 + E2 **585 checks**；Godot selftest 295→**540 checks**；截图 road/prefab/signs。 |
| 2026-11-01（E5 交互） | **详情模式 + 按钮/选中反馈**：`P` 切换 `MapEditorController.DetailMode`（HUD `Edit Mode`=`Detail`），进入后**单击任意点/pin** 选中并打开详情页（`OpenDetailAtScreen`；开窗即自动退出模式，窗口打开时 `P` 先关窗，`Esc` 先关窗/退模式）；`OK` 改为唯一 primary 按钮（主色填充 + 白字 + 更大字号/内边距），`Use as Default`/`Cancel` 保持扁平；`SelectionOverlay` 删除选中点额外球体，仅保留 AABB 线框（选中态由官方 `ico_node_sel` pin 表达）。selftest 277→**295 checks**。 |
| 2026-10-31（E5 补丁） | **属性 Apply 即时生效（用户要求"确定后直接生效、不要额外重载"）**：`MapEditorController.ApplyModelProperties` 统一处理——transform 直接同步；modelNum/matNum 变化**原地重建**该 origin 的模型节点（候选预构建→应用文档→同父替换→更新映射/选择框/pin，无 `ReloadMap`）；Undo/Redo 同样检测并重建；失败保留旧节点且本次 Apply 不动文档；未加载 origin 只改文档待流式加载。selftest 230→**277 checks**（ModelNum 0→1 实例/mesh 变化且 chunks/spawned 不变、MatNum lookCount=5 重建、非法 modelNum 拒绝、未加载 origin 只改文档）。 |
| 2026-10-31（E5 初版） | **Model 属性窗口 + 通用 schema 框架**：决定采用**浮动嵌入式 `Window`**（原版"模型设置"风格）而非右侧边栏（原版窗口式；视口+底部 HUD 已占满；各类型字段差异大，同一窗口框架按类型换 schema 行最统一）。Model 字段 Position（节点坐标）/Rotation（度，不归一化）/Scale/Model（model.def 下拉，值 modelNum）/Type（PMD look，值 matNum）/Depth（`Model.distance` 0..3）；`OK` 应用（core `ApplyModelEdit` + Undo + Node3D/pin 同步）、`Cancel` 不改、`Use as Default` 存会话默认；`P`/双击 Model pin 打开，`Esc` 关；非 Model 显示占位。core 新增 `ModelEdit`/`TryReadModel`/`ApplyModelEdit` 与 `ModelDefLoader` 无 base 守卫。回归：`--mbd-editor-tests` E1 81 + E2 **392** checks；Godot selftest 165→**230 checks**；截图 `recon/map-editor-notes/out/map-editor-prop-model.png`。 |
| 2026-10-29（E4b） | **默认 bus1 + 视距流式 + mover 整条加载**：默认地图改为 `bus1`、默认流式（`LOAD_ALL=1` 才全图）；流式半径由俯视相机高度/FOV/aspect 计算（`LoadRadius=clamp(viewR×1.15,256,4096)`、`Unload=×1.6`）并随平移/V7 重算；pin 按相机半径过滤（选中强制保留）；沿用 `WorldChunkIndex` 多区块引用计数验证 mover 整条加载。自检 132→**165 checks**：bus1 初始 4/485 chunks、335/24162 pins，远移 3/485 且不累计，mover 4700（span 3123 m）实例 1→1→0→1；截图 `recon/map-editor-notes/out/map-editor-e4b-stream.png`。 |
| 2026-10-29（E4a） | **原版交互落地**：按用户提供的原版截图 + 反汇编实现——①相机固定俯视、不可旋转；RMB 拖动平移 XZ、滚轮/PgUp/PgDn 改 V7（`cameraY=V7×10250−250`）；②节点 pin 使用官方 `ico_node_*` DDS（颜色来自 DDS 像素：origin 红、普通节点绿、sign 蓝、cut plane 黄、BusStop 橙、mission 蓝方块、其它 item 紫、选中黄星芒；12px 屏幕尺寸、MultiMesh 2 万+、距离裁剪、屏幕空间拾取）；③底部 HUD 按 `editorhud.esc`（9 按钮 + 坐标 + Grid/Item Type/Edit Mode）。selftest 64→132 checks PASS；截图 `recon/map-editor-notes/out/map-editor-e4a-ui.png`（`ui.mbd` 1547 pins）。pin 官方映射证据：`recon/map-editor-notes/pin-icons-2026-10-29.md`（不入库）。 |
| 2026-10-29（实现启动） | **E1–E3 落地 + V7 反查完成**：①反汇编确认 V7＝`top_camera` 高度/缩放参数，`cameraY = V7×10250 − 250`（重算函数 `0x501FD0`，常量 `.rdata 0x6AB488/0x6AB480`；15/15 地图复算零误差；写尾块 `0x491A60` 序列 `0x491C74–0x491CA2`；读侧入口 `0x4914C0`，载入器强制读 12 B 起点）。②E1：`MbdFile` 40 B 尾块 raw 保留、`ToBytes/FromBytes`、保存前置断言、`PrefabTerrain.reserved` 保留、错误带偏移；新增 `MbdTailBlock`（V7 公式与写入辅助）与 `MapFileWriter`（tmp→重读校验→`.bak`→Move）。③E2-lite：`MbdDocument`/`MbdIndexRemap`/`MbdValidation`/`MbdUndoStack`/`EditorSelection`/`MbdEditCommands`（句柄、索引重映射、校验、Undo、起点/相机 V7）。④E3：`scenes/dev/MapEditorTest.tscn` + `src/editor/`（场景/控制器/相机/拾取/高亮/文档适配）+ `edit` 控制台入口与 `editor` 扩展命令。验证：`--mbd-editor-tests` E1 81 + E2 297 checks、Godot `MapEditorTest` 64 checks，均 exit 0；默认 smoke/`--mbd-tests`/`--console-tests` PASS；截图 `recon/map-editor-notes/out/map-editor-e3.png`。E4–E6 未开始。实现记录见 `docs/map-editor-impl.md`。 |
| 2026-10-29 | 修订（两轮）：①并入用户提供的原版保存样本 `base/map/ui.mbd`（主界面）/ `base/map/nj.mbd`（第三方 mod）与非汉化 `mod/editorhud.sii`；②用户用原版编辑器保存受控 A/B 三样本（`test-default` / `test-move-camera` / `test-move-start`，均 174 B）→ **尾块字段分组升级为 observed**：`+0x00`=Run Map 起点、`+0x18`=编辑器相机位置、`+0x24`=相机参数 V7（语义仍 unknown）；三份唯一差异都在尾块内、地图体逐字节相同，证明尾块是保存时写入的纯编辑器状态。保存策略仍 raw 原样保留（V7 未解，暂不合成写入）。`nj.mbd` 因引用当前 `prefab.def` 不存在的 prefab #59 作为跨 base 负例（M6-14 真实案例）；`w.mbd` 来源存疑（用户指出可能原版无法加载）不再作为 G-C 证据，改由 `test-default.mbd` 承担。样本集：`base/map` 14 张 + `opalin/new1.mbd` = 15 个 `.mbd`（13 张可完整解析 + `nj` 负例）。B6 部分解决：HUD 文案/控件 id 以 `mod/editorhud.sii` + `.esc` 为准。补充取证：`recon/map-editor-notes/extra-evidence-2026-10-29.md`、`out/extra/ab-report.md`（不入库）。 |
| 2026-10-28 | 初版：基于 roadmap Phase 7.3、M6 验收项、原版行为/资产核验（31 条快捷键、15 项编辑模式、Grid 7 档、类型表 14 项、40 B 尾块、剪贴板/Undo/保存流程）与仓库代码清点（写侧仅缺尾块、10/10 字节保真可达成、13 个 handler、索引引用 38,907 个）编写。设计 6 批 E0–E6、三层测试与 G-A/G-B/G-C 门禁；明确暂无代码实现。 |
