# 道路材质过渡（连续同规格、不同 matNum）开发计划

> 目标版本：当前 `main`。（容量函数、过渡贴片、混合材质、`trans0..2` 掩码）。

## 0. 实施进度（2026-12-05）

| 项 | 状态 |
|---|---|
| 无中央带道路改为左右两条半幅 strip（每截面 4 顶点） | 已实现 |
| 路面 V 改为原版 `列号 × (HalfRoadStep ? 1 : 3)`（0.2/m） | 已实现 |
| `matNum` 边界检测 / 首列快照 / 裁剪 / 贴片 + 碰撞 | 已实现 |
| 三纹理混合材质、`trans0..2` 掩码、参数平均、缓存 | 已实现 |
| 无头自检 `RoadTransitionTest`（108/189/216） | PASS |
| `MapEditorTest` 回归 | PASS |
| 截图校准（旧→新方向） | 已完成初版；`FLIP` 默认 0 |
| 原版 0/1 掩码谓词、性能/draw call 统计 | 待后续 |

## 1. 目标

当两条**连续**道路 origin 的 `roadNum` 相同（同宽/同车道/同规格）、但 `matNum` 不同（
`road.def` 的 `materialN`，即沥青/路缘材质）时，复现原版的过渡：

- 在新路段**第一列**（普通路一个 15 m 分段；`HalfRoadStep` 5 m）用一块 8 顶点/12 索引的
  贴片**替换**该列左右车行道路面；
- 贴片使用 `base=前一段材质`、`over=本段材质`、`mask=transN` 的三纹理材质，
  `lerp(base, over, mask.a)`，材质数值参数取两者平均；
- 第二列起恢复本段材质；路缘/人行道、标线、地形、护栏保持现状（节点处直接切换）。

验收以“可见的噪声/渐变溶解替代硬切、无 z-fighting、碰撞不断裂、同 matNum 不生成贴片”为准。

## 2. 现状与差距

| 项 | 现状 | 差距 |
|---|---|---|
| 路面网格 | `RoadMeshGenerator` 每个 road 一个 `road_mesh`，单一材质 | 节点处材质硬切 |
| 三纹理混合 | `shaders/materials/pbr_weight2.gdshader` 已支持 `multi_texture_mode=2`（mask.a） | 未用于道路；mask 采样固定用 UV1 |
| 8-bit alpha DDS | `DdsFile` 已识别 `DDPF_ALPHA` 8bpp 并解成 RGBA8 | 无 `trans0..2` 的加载/缓存 |
| 顶点格式 | `MeshAccumulator` 只有 UV1/颜色/法线 | 无顶点访问器/索引裁剪；mask 与路面共用 UV |
| 边界检测 | `ResolveAdjacentRoad` 已能取后向 Road | 未比较 `matNum`，未生成贴片 |
| 测试 | 无道路材质过渡场景 | 需新增几何/材质/截图回归 |

## 3. 设计决策

### D1 几何：替换第一列，不叠加

- 路面统一为**每个截面 4 个顶点**（左内/左外/右内/右外，左右两条半幅 strip，带不带中央带
  都一样），首列/第二列共 8 个顶点；主路面先按现状**完整**生成后 `EnsureNormals()` 并快照这
  8 个顶点的位置/UV/法线/颜色；
- 再从主网格索引表**头部移除** 12 个索引——它们正好是连接循环写出的首列两个 quad
  （左/右车行道各 6）；
- 用快照单独建贴片，法线用拷贝值 `SetNormal` 覆盖，保证列 1 处与主路面光照连续；
- 贴片使用同一位置/UV，避免共面闪烁；mask 与沥青共用这套 UV（原版行为）；
- 贴片同时生成碰撞体，保证主路面让出首列后碰撞无缝。
- 备选“贴片抬高 2 cm 叠加”会浮空/边缘可见，不采用。

### D2 材质：复用 `pbr_weight2`

- `multi_texture_mode=2`，`base` = 前一段 `.mat` 的 `tobjs[0]`，`over` = 本段 `.mat` 的
  `tobjs[0]`，`mask` = `transN.tobj`；
- 平均 `diffuse`（albedo tint）、`Roughness`、`SpecularAmount`；其余保持默认；
- 不为该功能复制或修改 shader：`pbr_weight2` 现有的 `multi_texture_mode=2` 就以同一 UV 采样 mask。

### D3 mask 的 V：与路面共用 UV，路面 V 按原版对齐

- 原版 mask 与沥青共用同一套 UV；
- 原版路面 V 是“列号 × 3.0（15 m 列）/ × 1.0（`HalfRoadStep` 5 m 列）”，即 0.2/m；
- 本功能直接把路面 V 改成该规则（不再用 `段长 × 0.25` 近似），mask 用同一 UV，
  **不引入 UV2**；
- 人行道/路缘/标线仍使用各自的 V 规则，不在本功能范围。

### D4 mask 选择

- 任一 `matNum == 7` 或 `8`（雪/冰面材质）→ `trans2`；
- 其余默认 `trans0`；原版的 0/1 谓词语义未定位，先用 `BUSDRIVER_ROAD_TRANSITION_MASK=0|1|2`
  做 A/B，默认 0；
- 记录为“与原版的已知偏差”，不阻塞功能。

### D5 混合方向

- 原版材质槽序为 `base=前段`、`over=本段`，mask 白端取 over、黑端取 base；
- 8-bit alpha 纹理在移植侧由 `DdsFile` 统一翻转 Y，实际相位需截图确认；
- 提供 `BUSDRIVER_ROAD_TRANSITION_FLIP=1`：创建材质时**交换 base/over**（等价于 `1-mask`），
  不改 UV；在 P4 用截图锁定默认值。

### D6 缓存

- `(prevMatNum, currMatNum, maskIndex, flip)` → `ShaderMaterial`；
- `trans0..2` → `Texture2D`；
- 避免每个边界重复解码 DDS / 编译材质。

### D7 开关

- `BUSDRIVER_ROAD_TRANSITION=0` 关闭，默认开启；
- 关闭时必须与当前硬切行为逐像素一致（用于 A/B 截图与回滚）。

## 4. 分阶段任务

### P0 设计冻结（0.5 d）

- 复核 `recon/road-mat-transition.md` 与本文的 D1–D7；
- 选定一个真实 `matNum` 不同的边界 origin 作为测试样例（在场景里动态扫描，不写死）；
- 产出：本计划确认、测试样例 origin 列表。

### P1 基础能力（1.5 d）

| # | 任务 | 文件 | 完成标准 |
|---|---|---|---|
| 1.1 | `MeshAccumulator` 增加访问器 / 索引裁剪 | `src/loaders/MeshAccumulator.cs` | `GetUv/GetNormal/GetColor`；`TrimFirstIndices(n)`；不改变现有顶点格式 |
| 1.2 | `trans0..2` 加载/缓存 | `src/roads/RoadTransitionMasks.cs`（新） | 三张 256×256 alpha 纹理可获取；缺失时返回 null 并告警 |
| 1.3 | 材质工厂 | `src/materials/RoadTransitionMaterialFactory.cs`（新） | 传入 prev/curr `MatFile` + mask，返回缓存的 `ShaderMaterial`；参数取平均 |
| 1.4 | 纯核心判定 | `src/core/world/RoadMaterialTransition.cs`（新） | `ShouldBuild(road, prev)`、`ResolveMaskIndex(prevMat, currMat)`；无 Godot 依赖 |

完成标准：`dotnet build` 0 error；`pbr_weight2` 其它使用方无回归。

### P2 几何改造（2 d）

| # | 任务 | 完成标准 |
|---|---|---|
| 2.1 | 在 `RoadMeshGenerator` 判定 `hasPrevAdjacent && prev.matNum != road.matNum && hasRoad`，并先尝试解析前后材质 | 同 matNum / terrain-only / 无后向 Road / 材质不可用 不触发 |
| 2.2 | 主网格 `EnsureNormals()` 后快照列 0/1 顶点（位置/UV/法线/颜色） | 快照与主网格逐点一致（含法线） |
| 2.3 | 仅在过渡材质可解析时，`TrimFirstIndices(12)` 移除首列 quad | 统一 -12；材质失败时保持原索引 |
| 2.4 | 新 `RoadTransitionPatchBuilder` 生成贴片网格（共用 UV1） | 8 顶点/12 索引（左右半幅各一 quad） |
| 2.5 | 贴片挂 `road_transition` 节点并加碰撞 | 碰撞覆盖首列，无空洞 |
| 2.6 | 短段 `segmentNum==1` 兼容 | 主路面无索引时贴片仍可见、可碰撞 |
| 2.7 | 无中央带道路改为两条半幅 strip | 每截面 4 顶点、U 每半幅 `textureLeft..textureRight`；与中央带道路同拓扑 |

文件：`src/roads/RoadMeshGenerator.cs`、`src/roads/RoadTransitionPatchBuilder.cs`（新）、
`src/loaders/MeshAccumulator.cs`。

### P3 材质接入（1.5 d）

| # | 任务 | 完成标准 |
|---|---|---|
| 3.1 | 由 `matNum` 取 `road.def` 材质路径并 `Cache.LoadMat` | 路径缺失时跳过贴片并告警，不留空洞 |
| 3.2 | 用 `RoadTransitionMaterialFactory` 建材质并赋给贴片 | 三个纹理槽绑定正确 |
| 3.3 | `matNum 7/8 → trans2`，其余 0/1 可覆盖 | 规则可单测 |
| 3.4 | 材质缓存 + 统计日志 | 同一 pair 只建一次 |
| 3.5 | 异常兜底：材质/纹理失败时回退为“主路面不跳过首列” | 不允许黑块/空洞 |

### P4 测试与视觉校准（2 d）

| # | 任务 | 完成标准 |
|---|---|---|
| 4.1 | 新增 `scenes/dev/RoadTransitionTest.tscn` + `src/world/dev/RoadTransitionTestScene.cs` | 无头自检 PASS/FAIL、exit 0/1 |
| 4.2 | 几何断言 | 主/贴片索引数、顶点数、位置重合、碰撞体存在 |
| 4.3 | 材质断言 | shader 路径、三纹理非空、roughness/specular 平均值误差 < 1e-4、缓存命中 |
| 4.4 | 截图 A/B：`BUSDRIVER_ROAD_TRANSITION=0/1` | 无 z-fighting、无接缝、过渡可见 |
| 4.5 | 方向校准 | 锁定 `FLIP` 默认值，记录截图与结论 |
| 4.6 | 回归 | 现有 smoke、`WorldLoadTest` 无头 30 s 无新错误 |

### P5 收尾（1 d）

- `docs/world-pipeline.md` / `docs/terrain-road-comparison.md` 补“材质过渡”一节与已知偏差；
- 源码注释只写行为/意图，不写地址/`recon/` 路径；
- 运行 `dotnet run --project tools/BusDriver.Smoke` + 目标无头场景；
- 更新 AGENTS.md 开发场景表（只加一行）。

## 5. 测试矩阵

| 层级 | 内容 | 命令/场景 |
|---|---|---|
| 核心单测 | `ShouldBuild` / `ResolveMaskIndex` 真值表 | `tools/BusDriver.Smoke -- --road-transition-tests` |
| 场景无头 | 几何/材质/碰撞/缓存断言 | `scenes/dev/RoadTransitionTest.tscn`（`BUSDRIVER_ROAD_TRANSITION_SELFTEST=1`） |
| 场景截图 | 同一机位开/关、3 个视角 | `BUSDRIVER_ROAD_TRANSITION_CAPTURE=<png>` |
| 回归 | 全图加载/驾驶不报错 | `WorldLoadTest` / `MapDriveTest` 短跑 |
| 构建 | C# 0 error | `dotnet build "Bus Driver.csproj"` |

建议断言数字（有中央带、`segmentNum>1`）：

- 主 `road_mesh` 索引数比关闭时少 12；
- 贴片 `VertexCount=8`、`IndexCount=12`；
- 贴片列 0/1 顶点与主网格列 0/1 逐点距离 < 1e-5；
- 贴片 `MaterialOverride` 为 `ShaderMaterial`，`albedo_texture`/`over_texture`/`mask_texture` 均非空；
- 贴片碰撞 `StaticBody3D` 存在且 `CollisionShape3D` 非空。

## 6. 验收清单

- [ ] 仅 `matNum` 不同时生成贴片；同 matNum / 前向 / Prefab 邻居不生成；
- [ ] 首列被替换而非叠加，无 z-fighting、无黑缝；
- [ ] 贴片可见“旧→新”的噪声/渐变，HalfRoadStep 段一列一次渐变；
- [ ] 标线、路缘、人行道、地形、护栏不受影响；
- [ ] 碰撞连续（车辆能正常压过过渡列）；
- [ ] 关闭开关后与当前行为一致；
- [ ] 无头自检 PASS、截图归档、现有测试无回归；
- [ ] 源码无 `FUN_`/地址/`recon` 引用。

## 7. 风险与对策

| 风险 | 影响 | 对策 |
|---|---|---|
| mask 方向/相位 | 过渡方向可能“反了” | 已用截图确认默认方向（旧→新）；保留 `FLIP` 开关用于微调 |
| 原版 0/1 掩码谓词未知 | trans0/1 选择不精确 | 默认 0，环境变量可覆盖；写入偏差清单 |
| 路面 V 改为 0.2/m 影响全图贴图平铺 | 所有道路纹理密度变化 | 已更新回归截图；标线/路缘/人行道 V 保持独立，未跟着改 |
| 每个边界多一个 mesh/材质 | draw call 增加 | 材质缓存；贴片很小；按需合并到 road 网格可作后续优化 |
| 材质参数平均语义未完全证实 | 光照细节偏差 | 只平均 diffuse/roughness/specular；截图验收 |
| 短段/异常数据 | 空洞或崩溃 | 材质失败回退“不跳过首列”；`segmentNum==1` 专项断言 |

## 8. 不在本计划范围

- `roadNum` 不同时的宽度/地形/标线过渡（已由地形条带处理）；
- 路缘/人行道材质的混合；
- Prefab 与道路的衔接；
- 人行道/路缘/标线 V 的进一步对齐（本功能只改路面 V）；
- 原版 0/1 mask 谓词的运行期取证（需要实机对比）。

## 9. 文件清单

新增：

- `src/core/world/RoadMaterialTransition.cs`
- `src/roads/RoadTransitionPatchBuilder.cs`
- `src/roads/RoadTransitionMasks.cs`
- `src/materials/RoadTransitionMaterialFactory.cs`
- `src/world/dev/RoadTransitionTestScene.cs`
- `scenes/dev/RoadTransitionTest.tscn`
- `tools/BusDriver.Smoke/RoadTransitionTests.cs`

修改：

- `src/roads/RoadMeshGenerator.cs`
- `src/loaders/MeshAccumulator.cs`
- `tools/BusDriver.Smoke/Program.cs`
- `docs/world-pipeline.md`、`docs/terrain-road-comparison.md`、`AGENTS.md`（开发场景表）

## 10. 排期

| 阶段 | 工作量 | 依赖 |
|---|---|---|
| P0 设计冻结 | 0.5 d | — |
| P1 基础能力 | 1.5 d | P0 |
| P2 几何 | 2 d | P1 |
| P3 材质 | 1.5 d | P1 |
| P4 测试/视觉 | 2 d | P2、P3 |
| P5 收尾 | 1 d | P4 |
| 合计 | **8.5 d**（P2/P3 可并行） | |
