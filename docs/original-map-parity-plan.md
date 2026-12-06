# 原版地图用例对照与生成逻辑复原方案（Phase 1.5）

> 立项：2026-11-11（用户需求）。范围：**道路（含 railing / terrain）与 Building 的程序化生成**。
> 目标不是“地图能加载”，而是用**原版导出的最小地图用例 + 原版基准**逐项证明生成结果与原版一致；差异处用反汇编/数据反证复原生成逻辑，并把证据写回 M1 验收清单。
> 相关文档：[roadmap.md](roadmap.md) §1.2/§2.7/§5 Phase 1、[parity-checklist.md](parity-checklist.md) M1、[terrain-road-comparison.md](terrain-road-comparison.md)、[terrain-parity-validation.md](terrain-parity-validation.md)、[building-generation.md](building-generation.md)、[world-pipeline.md](world-pipeline.md)、[map-editor-development-plan.md](map-editor-development-plan.md)、[recon-workflow.md](recon-workflow.md)。

## 1. 问题与现状

道路/地形/护栏/Building 的生成链路已实现，但当前验收只有三类证据：

1. **生成前数据一致性**：`TerrainBoundaryValidator`（bus1 实测 856 组相邻剖面，0 issues）、`JunctionHeightValidator`（117 个 prefab / 13 处原始剖面差异由端点过渡吸收）——只说明“我们的数据解释自洽”，不说明与原版生成一致。
2. **实现自检**：`--terrain-tests` / `--terrain-audit` / building 相关 smoke——只覆盖我们已写下的规则。
3. **开发者目视截图**：`MapDriveTest` / `WorldLoadTest` 截图，没有同机位原版基准，也无法量化。

已知仍可能不一致的点（详见各专题文档）：

- 地形噪声表：倍率 1.5/0.85/0 已实现，但表的**八度常量、值域、是否单向抬升**未坐实；噪声“行/列条件”是靠反汇编推断的。
- 道路接缝：道路—道路只靠“列 0 = 后向邻段剖面”，道路—Prefab 靠前向过渡；跨段 `roadOffset` 只做后向插值；急弯中心线采样未核对。
- 护栏：`RoadRailingChain` 的 start/center/end 角色分配规则来自生成结果推断，M1-13 证据为空。**2026-11-30 已收敛**：R8_1–R8_4 原版捕获逐顶点比对，护栏全部 0.0000 m；件内放置规则（按段两端道路列线性插值）已复原并实现，见 [world-pipeline.md](world-pipeline.md) §Road Railings 与 [parity-cases/README.md](parity-cases/README.md)。
- Building：`adds[]`、`seed`、`float1`、`distance`、`building.def` 的 width/depth 未消费；链合并规则（相邻/非相邻 + `distance`）是从数据反推的；三种生成模式（连续 start/center/end、center-only、legacy base/top/acc 刚体块）和 `No Acc` 语义仍需原版 A/B。**2026-11-30 部分收敛**：B3 证明 `adds[i]` 是每件的 `base/top/acc` 选择（acc 1-based、0=无），legacy 复合楼按 `models[]` 槽位切等长件、每件整体拉伸一次；B3 捕获 4855/4879 顶点 ≤1 cm，详见 [building-generation.md](building-generation.md)。`adds=0` 回退、`seed`/`float1`、B1/B2 连续楼仍待用例。
- PDD 程序化路面仍是默认关闭的 7 m 调试条带，真正的路口路面来自 Prefab PMD；这不是本方案的生成对照对象，但对照时要区分。

用户要求（2026-11-11）：**通过原版导出含有特定验证元素的地图用例，在 Godot 中加载生成后做对照，复原原版生成逻辑，并写进项目规划。** 本方案就是这条工作流。

## 2. 四步闭环

```
A. 原版用例设计/导出           B. 原版基准采集
   原版编辑器搭最小地图    →     同图 Run Map / 俯视相机截图
   Save .mbd（40 B 尾块）        （可选 Ninja Ripper 网格 OBJ）
            │                            │
            └──────────────┬─────────────┘
                           ▼
C. Godot 对照生成              D. 差异分级与逻辑复原
   同图加载 + 固定机位/光照  →   几何/拓扑/朝向/材质分类
   截图 + 几何指标 JSON            REA 反汇编 + A/B 数据反证
            │                            │
            └──────────────┬─────────────┘
                           ▼
                改实现 → 用例回归 PASS → 证据写回 M1
```

### A. 原版用例设计/导出（用户 + Agent）

- 用**原版地图编辑器**（`New Map` → 放物件/节点 → `Save Map`；`Run Map` 可先预览）新建**最小地图**，一张图只验证一类元素，避免互相干扰。
- 用例地图保存为原版 `.mbd`（含 40 B 尾块；`Run Map` 起点与编辑器相机位置/ V7 也一并保存，可复现机位）。原版编辑器入口/保存语义与尾块字段见 [map-editor-development-plan.md](map-editor-development-plan.md) §2.3/§2.4。
- 若某字段（flag 位、terrain quad/coef、building seed 等）在编辑器 UI 中无法直接编辑：先由原版编辑器保存出结构合法的基准图，再在 **MBD 记录字节层做单字段 A/B 补丁**（补丁脚本与 diff 存 `recon/parity/`），补丁后必须能用原版重新加载/`Run Map`，否则该用例作废。
- 每个用例登记 manifest（见 §4），记录：元素清单、关键字段值、相机、期望判据、原版文件 hash。**原版 .mbd 与截图不入库**（见 §4 目录约定）。

### B. 原版基准采集（用户执行一次，Agent 整理）

每个用例至少采集两类基准，能确定相机时再补第三类：

| 基准 | 采集方式 | 用途 |
|------|----------|------|
| **俯视基准** | 原版编辑器 top_camera（固定俯视、不可旋转；位置/ V7 已存在尾块，可重开同一图复现） | 道路中心线/边缘、接缝、建筑 footprint、链分段/间距 |
| **透视基准** | `Run Map` 出生点（尾块 `+0x00`）或可复现的固定视角 | 护栏形态、地形横断面、建筑立面/朝向 |
| **网格基准（可选）** | 同机位 **Ninja Ripper** 导出 OBJ（项目已在 terrain 对照中使用过） | 顶点级几何真值，优先用于地形/道路接缝 |

采集规范：

- 固定分辨率（建议 1024×768，与 `editorhud.esc` 基准一致；或 1280×720），记录 `r_mode/r_msaa/r_vsync/r_texture_detail/r_anisotropy_factor/r_gamma`、`g_quality`、`sun_idx/sky_idx`（如可设置）、GPU/驱动与汉化 mod 状态。
- HUD/编辑器 pin 尽量隐藏或统一裁切；同一用例连拍 2 次确认画面稳定（云/时间/随机植被若有变化，记录在 manifest）。
- 原始 PNG 不压缩、不缩放；文件名 `<case>-<view>-<n>.png`。

### C. Godot 对照生成（Agent）

新增对照入口（dev 场景，非正式玩法）：

- `scenes/dev/ParityCaseTest.tscn`（名称可调）：以 `BUSDRIVER_PARITY_CASE=<manifest.json>` 选择用例，把一个**本地用例目录**以最高优先级 VFS 叠加层挂到 `base/map` 之上（不修改 `base/`），然后**全图加载**（`SpawnAllChunksOnReady`/`LoadAll`，关闭流式）该 `.mbd`。
- 确定性：关闭 AI 交通、车辆、音频、调试 marker、HUD；固定噪声/植被 RNG（如与用例相关则保留，并在 manifest 标注）；相机从 manifest 读取 `pos/target/fov/ortho`；光照按 manifest 的固定 sun/sky/profile；渲染设置与基准一致。
- 输出：
  - `BUSDRIVER_PARITY_CAPTURE=<dir>`：窗口模式（非 headless）保存同机位截图，文件名 `<case>-godot-<view>.png`；
  - `BUSDRIVER_PARITY_DUMP=<dir>`：headless 输出几何指标 JSON（见下）；
  - 失败时打印用例 ID 与缺失项，exit 非 0。

几何指标 JSON 至少包含（稳定排序，便于 diff）：

| 类别 | 指标 |
|------|------|
| 道路 | 每条 road origin：两侧 flag、列数 N、切线长度、路面/路缘/人行道/terrain 基点每列坐标、标线横向位置与 UV、`roadOffset` 插值列、碰撞三角形数 |
| 地形 | 每个采样站每侧：terrQuad、显式行 step/height×terrCoef、噪声倍率与施加起始行、后向/前向过渡宽度与混合列、行方向、基点到 201 m 外侧参考曲线方向 |
| 护栏 | 每个 chain 的 segment 列表（origin、side、start/center/end、railNum/railOffset、长度、模型/look、实例 transform） |
| Building | 每个 chain：origin 序列、生成模式、piece 数/间距/tail 处理、每 piece AABB/朝向/镜像、选中的 base/top/acc look、`No Acc` 生效、未使用字段原值 |
| 合入项 | 所有 mesh 的顶点/三角形总数、AABB（用于粗筛，不单独判决） |

### D. 差异分级与生成逻辑复原（Agent）

差异按优先级分类，判定顺序固定：

1. **拓扑/计数**：段数 N、terrain 行数、transition 列数、railing segment 数、building piece 数 —— 必须完全相等，否则先修规则。
2. **位置/形状**：横断面顶点、接缝重合、建筑 footprint、护栏间距 —— 在容差内（见 §6）。
3. **朝向/选择**：左右侧、镜像、start/center/end 角色、base/top/acc/No Acc 选择、链合并边界 —— 必须完全相等。
4. **表现差异**：材质/贴图/水/雾/光照/植被密度 —— 只记录，不在本方案门禁内（材质另有 P0/P1 文档）。

对每个 FAIL：形成假设 → 用 REA 反汇编定位原版生成函数/常量（流程见 [recon-workflow.md](recon-workflow.md)；结果只写入 `recon/` 与 `docs/*-exe-recon.md`）→ 修改实现 → 同时补**合成数据单测**（不依赖原版资产）→ 用例复跑。若无法取证，标 `UNKNOWN` 并写明剩余证据面，不得猜测后静默通过。

## 3. 用例矩阵

优先级：`P0`=首批冒烟（先立工具与流程），`P1`=主体，`P2`=边界/补充。每个用例一张最小图；组合图只做最终回归。

### 3.1 道路 / 护栏（Road & Railing）

| ID | 优先级 | 验证元素 | 关键数据/字段 | 主要判据 |
|----|--------|----------|----------------|----------|
| R1 | P0 | 直线普通路 | 15 m 步长、默认 profile、两侧非 terrain-only | 列数=N+1、横断面逐列、贴图 V、碰撞 |
| R2 | P1 | 曲线路（90°/大半径） | 贝塞尔切线、N=ceil(tangent/15)、控制柄=长度/3 | 列采样 t=i/N、基点与参考曲线方向、接缝 |
| R3 | P1 | 短段（< 半个步长） | tangent < step/2 | N=0、不生成网格 |
| R4 | P1 | `HalfRoadStep` 5 m 段 | flag 0x01000000 | 段长 5 m、N 计算 |
| R5 | P1 | 后向过渡 16/8/4 列 | 两侧不同 roadNum、`roadOffset`、人行道宽 | 列 0=邻段剖面、列≥宽度=本段、高度 smoothstep/横向线性、噪声照样施加 |
| R6 | P1 | terrain-only 道路 | flag 0x010000，Quad 默认 4 / 0x800=12 / 0x400=16 m | 段长、横向宽度、无路面 |
| R7 | P1 | CityRoad | CityRoad 标志、宽人行道、路缘“平 0.5→竖 0.2→平 0.5”、基点 +1 m / y+0.2 | 路缘截面、基点、接缝处无 cap（按原版） |
| R8 | P0 | 护栏链 | `railing.def`、`railNum/railOffset`、5 m/15 m、start/center/end 角色 | 链沿 MBD 节点拓扑、角色分配、实例数/间距、side/镜像、断链处收尾 |
| R9 | P2 | 急弯中心线 | 贝塞尔参数 vs 弧长采样 | 中心线/标线在急弯处的采样分布 |

### 3.2 地形（Terrain）

| ID | 优先级 | 验证元素 | 关键数据/字段 | 主要判据 |
|----|--------|----------|----------------|----------|
| T1 | P1 | 横断面行 | `terrQuad` 0/1/3、`profile.step[]/height[]`、`terrCoef` | 行数、逐行距离、高度=height×coef（step 不乘） |
| T2 | P0 | 噪声 | flag 低 4 位：1.5 / 0.85 / 0；世界坐标取整查 256×256 表 | 起始行 >1、列 0/末列施加、倍率、表值域/八度（与原版表对拍） |
| T3 | P1 | road→road 过渡 | 16/8/4 列、后向剖面 | 列 0 对齐、混合因子、噪声 |
| T4 | P1 | road→Prefab 前向过渡 | 首/末列、Prefab 邻居槽位 `(nodeIndex+k) mod nodeCount` | 列 N=Prefab 剖面、nodeIndex≠0 时槽位轮转正确 |
| T5 | P1 | Prefab 地形条带 | PDD terrain points、`terrQuad`、slerp 行方向、`terrQuad=0` 收拢 | 行方向=dA/dB 水平 slerp、边拓扑/端点、与道路基点重合（4524 Node#0 式 0.000 m） |

### 3.3 Building

| ID | 优先级 | 验证元素 | 关键数据/字段 | 主要判据 |
|----|--------|----------|----------------|----------|
| B1 | P1 | 分段连续楼（start/center/end） | PMD 组 `start/center/end(+col)` | 弯曲贴合曲线、start/end cap、piece 数/间距 |
| B2 | P1 | center-only 连续楼 | PMD 组 `center(+col)` | 平铺/拉伸/tail 规则 |
| B3 | P0 | legacy 刚体楼 | PMG `baseN/topN/accN/coll`、baseLook/topLook/accLook | 只选一层 base/top/acc、整块刚体放置、不逐顶点弯曲、AABB/朝向 |
| B4 | P1 | 链合并边界 | 相邻/非相邻 origin、`distance`、`buildingNum`、首模型、`flag bit0` | terrace2 `4538→4537→4540` 合并；miami rail `2589→2590` 不并 `2591`；不产生重复 cap |
| B5 | P2 | tail 余量 | `MinSpacing`、tail ratio | 不压出薄片、末尾保留规则 |
| B6 | P1 | 未消费字段 | `seed`、`float1`、`adds[]`、`distance`、`building.def` width/depth | 用原版 A/B 判定是否影响选型/缩放/附件/间距 |
| B7 | P2 | `No Acc` 与朝向 | `flag bit0`、`index0→index2` 侧判定 | 附件消失但朝向不翻 |

### 3.4 组合

| ID | 优先级 | 内容 |
|----|--------|------|
| C1 | P2 | 一条道路 + 一个 Prefab 路口 + 一排 Building + 两侧地形/护栏的组合图，作为最终回归与截图展示用例 |

> 首批落地：**R1、R8、T2、B3**（各覆盖一条主链路：道路基础网格、护栏链、地形噪声、legacy Building）。这 4 个用例跑通流程后，再按 P1 批量补齐。

## 4. 目录与数据约定

**入库（仓库）**：

```
docs/original-map-parity-plan.md          # 本方案
docs/parity-cases/<case-id>.json           # 用例 manifest（无二进制资产；字段/模板见 parity-cases/README.md）
tools/...                                  # 对照器/指标 dump 代码
src/...                                    # 生成逻辑修复 + 合成数据单测
```

**不入库（本地，`recon/` 已 gitignore）**：

```
recon/parity/
  cases/<case-id>/
    map/<name>.mbd                # 原版编辑器导出（或单字段 A/B 补丁后）
    original/<view>-<n>.png       # 原版基准截图
    original/<view>.obj           # 可选 Ninja Ripper 网格
    godot/<view>-<n>.png          # Godot 同机位截图
    godot/metrics.json            # 几何指标 dump
    diff.md                       # 差异结论（可摘要后入库）
    patch.diff                    # 如做了 MBD 字节补丁
```

**manifest 示例**（入库）：

```json
{
  "id": "R8",
  "title": "railing chain start/center/end",
  "map": "parity_r8.mbd",
  "mapSha256": "<原版导出文件 hash；A/B 补丁后重新记录>",
  "source": "original-editor",
  "originalVersion": "2007 / 汉化状态",
  "views": [
    {"name": "top", "kind": "editor-top", "camera": {"pos": [0,258.4,0], "target": [0,0,0], "ortho": true, "size": 120}},
    {"name": "persp", "kind": "run-map-start", "camera": {"pos": [12,3,40], "target": [0,1.5,0], "fov": 60}}
  ],
  "elements": [
    {"type": "road", "origins": [0, 1, 2], "railNum": 3, "railOffset": 0.4, "expect": "start(road0)/center(road1)/end(road2), 15m models"}
  ],
  "expected": {"railingSegments": 3, "roleOrder": ["start", "center", "end"], "postSpacingToleranceM": 0.01},
  "measure": ["railing.segments", "road.section.vertices"],
  "notes": "原版编辑器 Save 后未做字节补丁"
}
```

**资产合规**：原版 `.mbd`/截图/OBJ 均可能包含原版资产，不得提交；仓库只提交我们自己编写的 manifest、代码与合成测试。CI/他人复现时使用**合成 fixture**（我们 MBD writer 生成的最小图，不引用原版 PMD）验证解析与拓扑不变量，原版 golden 由本地有游戏的开发者执行。

## 5. 工具与代码改动点

| # | 改动 | 说明 |
|---|------|------|
| 1 | `ParityCaseManifest`（`src/core/`） | 引擎无关：加载/校验 manifest、hash、view/elements 解析；smoke 可测 |
| 2 | `ParityCaseFs`/VFS 叠加 | 对照场景把 `recon/parity/cases/<id>/map` 作为最高优先级只读层挂到 VFS（不写 base） |
| 3 | `scenes/dev/ParityCaseTest.tscn` + `src/world/dev/ParityCaseScene.cs` | 全图加载、确定性相机/光照、截图与 dump 入口；复用 `WorldChunkManager`/`MbdSceneBuilder` |
| 4 | 几何 dump | 扩展 `RoadMeshProbe`/`RoadRailingChain`/`Terrain*Builder`/`BuildingSpawner`，输出 §2C 的 JSON；不改变生成行为 |
| 5 | 对照器 | 读取 Godot metrics + manifest expected；输出 PASS/FAIL/UNKNOWN 表与 exit code（优先 C#，无头） |
| 6 | 合成 fixture 回归 | 用 `MbdFile` writer 生成 R/T/B 最小合成图，进默认 smoke；不依赖原版资产，保证规则不回归 |
| 7 | 文档证据回写 | [parity-checklist.md](parity-checklist.md) M1-10/11/13/20/21/30、附录 D；[terrain-road-comparison.md](terrain-road-comparison.md)/[building-generation.md](building-generation.md) 更新已证实规则 |

> 不改 `src/core` 的“禁止 `using Godot`”约束；所有资源仍走 VFS。
> 现有 `--terrain-tests` / `--terrain-audit` 保留为快速回归，但它们不能替代原版用例证据。

## 6. 容差与判定

| 指标 | 容差（初版） | 说明 |
|------|--------------|------|
| 段数 N、terrain 行数/列数、transition 宽度、railing segment 数、building piece 数 | 必须相等 | 拓扑/计数错即 FAIL |
| 横断面顶点/剖面高度（同 station/row） | ≤ 0.05 m | 噪声表差异可能先超差，按 T2 单独校准 |
| 横向宽度、基点、护栏横向 offset | ≤ 0.02 m | 路缘/人行道基点按原版 +1 / +W / y+0.2 |
| 接缝重合（成对顶点） | ≤ 0.01 m | 接缝错位先于外观 |
| Building chain 端点/footprint 角点 | ≤ 0.05 m | 链规则/朝向必须 exact |
| start/center/end、base/top/acc、`No Acc`、镜像、左右侧 | 必须相等 | 选中/朝向错即 FAIL |
| 顶点级 OBJ 对拍（有 Ninja Ripper 用例时） | 逐顶点 ≤ 0.01 m（拓扑对应后） | 可选强化证据，不作为所有用例前置 |
| 像素差/材质/光照/水/雾/植被分布 | 不设门禁 | 记录到 diff.md；材质单独验收 |

判定：同一用例所有必需指标 PASS → 用例 PASS；仅表现差异 → `PASS (visual deviations recorded)`；缺基准/缺取证 → `UNKNOWN`（不得算 PASS）。

## 7. 阶段与排期

| 阶段 | 内容 | 估算 |
|------|------|------|
| **P0 工装 + 冒烟** | manifest/场景/VFS 叠加/dump/对照器；R1、R8、T2、B3 四个用例（需用户导出 4 张最小图并截图） | 3–5 天 |
| **P1 主体矩阵** | R2–R7、T1/T3–T5、B1/B2/B4/B6；逐差异 REA 取证与实现修复；每条规则补合成单测 | 1.5–2 周 |
| **P2 收口** | C1 组合回归、R9/B5/B7 边界、parity checklist 证据、文档同步 | 3–5 天 |
| **合计** | | **约 2–3 个专注周**（不含用户导出/截图时间；可分批进行，每批 4–6 个用例） |

依赖：原版编辑器可用（用户操作）+ 反汇编取证（REA）；不阻塞 M3 线路玩法，但阻塞 M1 的“道路/地形/Building 原版对等”勾选。

## 8. 验收门禁（G1–G6）

| 门禁 | 标准 |
|------|------|
| G1 加载 | 每个用例 `.mbd` 在 Godot 全图加载无错误；原版可再次打开同一文件（未被对照流程破坏） |
| G2 几何 | §6 中必需指标全部 PASS，或差异被归为已解释的表现差异并记录影响 |
| G3 视觉 | 每个用例至少俯视 + 透视两张同机位对照图人工复核，结论写入 `diff.md` |
| G4 证据 | parity-checklist M1-10/11/13/20/21/30 与附录 D 填写用例 ID、日期、结论；未通过项保持 ☐ |
| G5 回归 | 合成 fixture 单测进默认 smoke；Godot 对照器命令固定、可重复、exit code 明确 |
| G6 文档 | `terrain-road-comparison.md` / `building-generation.md` 更新为“已证实/仍未知”；未知项列证据面，不写臆测 |

## 9. 风险与对策

| 风险 | 应对 |
|------|------|
| 原版编辑器无法直接编辑某些字段（flag/terrain/building 参数） | 原版保存合法底图 + MBD 字节级单字段 A/B 补丁；补丁后原版必须能加载/`Run Map`，否则用例作废 |
| 原版抓图不可完全自动化、机位/时间/画质有随机性 | 用例自带相机与设置写入 manifest；连拍两次校验稳定；俯视用尾块相机复现；接受少量人工成本 |
| Prism3D 与 Godot 渲染差异导致像素对比无意义 | 先几何/数据门禁，像素只做人工 sanity check；材质/光照另立验收 |
| 原版资产不能入库，CI 无法跑原版基准 | 本地 golden + 入库 manifest/hash；CI 只跑合成 fixture 与格式校验 |
| 噪声表/seed/float1/adds 等语义仍未解 | 用 A/B 用例 + REA；解不出时标 UNKNOWN 并保留证据面，不阻塞其它用例 |
| 用例过多导致成本膨胀 | 首批 4 例，按 P1 批量；只在发现差异时扩展边界用例 |
| 生成逻辑修改引入回归 | 每条修复必须附合成单测；`MapDriveTest`/`RouteDriveTest`/terrain audit 全量回归 |

## 10. 待确认（开始执行前）

1. 用户可投入的原版编辑器批次时间（建议每批 4–6 个用例，一次导出 + 截图）。
2. 原版编辑器当前是否已能稳定创建 **Road/Building 类型 item 与节点**（B6 类交互仍部分 unknown）；若不能，改用“已有地图单字段 A/B 补丁 + 原版重开验证”的降级路径。
3. Ninja Ripper 网格基准是否继续采用（已在 terrain 对照中用过）；若不采用，T 类用例以截面测量为主。

## 11. 变更记录

| 日期 | 变更 |
|------|------|
| 2026-11-11 | 初版：用户指出道路（含 railing/terrain）与 Building 生成仍与原版有差异，要求用原版导出测试地图 → Godot 加载对照 → 复原生成逻辑并写入规划。建立四步闭环、R1–R9/T1–T5/B1–B7/C1 用例矩阵、目录/manifest 约定、工具改动点、容差与 G1–G6 门禁、2–3 周排期。 |
| 2026-11-30 | **R8 护栏链对照收敛**：D3D9 捕获与我们的几何 dump 做逐顶点索引对齐（护栏顶点顺序与原版一致），再用逐件刚体拟合 + 列插值模型反推，得到原版护栏放置规则（件内位置/方向在两列间线性插值、方向不归一化、`up` 归一化、`railOffset` 沿未归一化 right）。实现后 R8_1–R8_4 护栏全部 0.0000 m（此前最大 42.2 cm）。规则写入 [world-pipeline.md](world-pipeline.md)，状态写回 M1-13；证据与残余项见 [parity-cases/README.md](parity-cases/README.md)。未覆盖 5 m 件与坡道。 |
| 2026-11-30 | **B3 legacy 复合楼对照收敛**：用 `pmd:`/`pmdjson:` 导出 `newyork2.pmd` 各组顶点，按候选组逐件打分反推原版选择，证明 `adds[i]` 是每件的 `base/top/acc` 选择（base/top 0-based、acc 1-based、0=无），且每栋按 `models[]` 槽位切等长件、每件整体拉伸一次（深度/高度 1:1、各组共用 Z 框）；旧的 18 m 平铺 + `models[i].look` 选择已替换。B3 捕获 4855/4879 顶点 ≤1 cm。同一轮修复 D3D9 代理的缺 VB 问题（Reset 不再清表、指针复用覆盖、miss 时直接 Lock 流内 VB、`.dbg` footer 写 `missdraws=`）。 |
| 2026-12-01 | **R5 道路过渡 + B3 三变体对照收敛**：R5 重抓（新代理 `.dbg` `missdraws=0`）后，look0（4.5/offset 0/无中央带）→ look2（9.0/2.25/有中央带）两段 CityRoad 的 `road_mesh`/`side`/`sidewalkL/R`/`center`/`terrainL/R` 逐顶点 **0.0000 m**；原版在 `roadOffset` 0↔2.25 之间不做插值、无额外过渡列，与实现一致。B3 补抓 `B3_noacc` 与字节补丁图 `B3_flagonly`（B3 只置 4 个 flag 字节）：`B3_flagonly` 3805/3805 双向 **0.0000 m**、`B3_noacc` 3964/3966 全部 0.0000，证明 **`flag bit0` 本身在运行时隐藏附件**（5211→3805），而编辑器勾 No Acc 还会改写 `models/adds`（用户确认）；`B3` 带附件版仅剩 24 个 `acc1` 接缝顶点 ≤5.5 cm。剩余：拓扑/UV 分裂顶点（R5）、`road_lines` +2 cm、附件接缝。状态写回 M1-10/M1-30，遗留项见 [parity-cases/README.md](parity-cases/README.md) L2–L10。 |
