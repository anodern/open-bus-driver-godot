# 地形 Brush 渲染开发计划

> 目标：把原版 `Road` 记录里的地形 brush（stamp）数据接入本项目的道路地形网格，做到**材质分区 + 边缘过渡**与数据语义一致；
> 并在编辑器里补上 `Reset Stamps`（绘制工具为可选项）。
>
> 版本：2026-12-05 · 状态：待评审

---

## 1. 目标与范围

### 1.1 必做（P0，本计划门禁）

1. 解析 `stamp.def` 与 `.btf` 模板，缓存到内存。
2. 按原版规则把 brush 栅格化到**道路两侧地形条带**的 cell 网格：
   列号/行号、左右侧符号、中心对齐、越界裁剪、后写覆盖、空白格跳过、实心/过渡格区分。
3. 网格构建时按最终材质把每个 cell 的两个三角形分到对应材质 surface；重刷材质，不改变几何。
4. 顶点过渡属性（原版每顶点 24 字节处写入的属性）按取证结论复刻；未定论前用开关做 A/B。
5. 无 brush 的道路**完全走旧路径**（单 surface、无顶点色），零回归、零额外开销。
6. terrain-only 道路只处理右侧；Prefab 地形**不在本功能范围**（原版不消费）。
7. 编辑器 `Reset Stamps` 可用：清空列表、可撤销、保存后字节一致。
8. 无头测试与全图审计通过。

### 1.2 可选（P1，不阻塞 P0）

- 编辑器笔画工具：选模板 + 材质，点击地形格添加/删除 brush，撤销/重做，即时重建道路节点。
- 地形 brush 调试可视化（按材质着色、显示被裁剪/忽略的记录）。

### 1.3 明确不做

- 不改变地形高度、横断面、噪声、植被、法线、碰撞形状。
- 不处理 Prefab 的 `PrefabTerrain`（原版只对 Road 条带生效）。
- 不新增 MBD 文件格式；`MbdFile.BrushData` 已能读写往返。
- 不做运行时热更新（编辑器绘制除外，需显式重建）。

---

## 2. 实现依据（行为规格）

### 2.1 数据

- 道路记录尾部：`brushCount(u32)` + `brushCount × 16 B`，字段序 `matNum, stampNum, tIndex, nIndex`。
- `matNum`：`terrain.def` 的材质索引，与 `RoadData.terrMatNum` 同一张表（0-based，`material_count = 32`）。
- `stampNum`：`stamp.def` 的 `stamp%u` 索引。
- `tIndex`：沿路方向的地形**列**号（0-based，列数 = `ComputeSegmentCount`）。
- `nIndex`：横向**行**号；`>0` 右侧（`row = nIndex-1`），`<0` 左侧（`row = -nIndex-1`）。

### 2.2 模板

- `stamp.def` 每条是 `显示名 | .btf 路径`，必须恰好两段；否则跳过并告警。
- `.btf`：`width(1B) + height(1B) + width*height 字节`；每格 0..15。
- 格值语义：
  - `0`：不画（保留基础材质）；
  - `15`：实心格（四角都不做过渡）；
  - `1..14`：四角过渡位掩码。
- 文件名不可信，以 `.btf` 头为准；加载时校验 `2 + w*h == 文件长度`，不合法则告警并跳过该模板。

### 2.3 放置与合成

对每侧（右、左）与每列 `j ∈ [0, N)`、每行 `k ∈ [0, rows)`：

1. 初始为**该侧基础材质**（`terrMatNum`），无过渡。
2. 按 brush 数组顺序遍历；只处理 `nIndex` 符号匹配当前侧的记录。
3. `startCol = tIndex - width/2`，`startRow = row - height/2`；只处理落在
   `[startCol, startCol+width) × [startRow, startRow+height)` 内的 cell。
4. 取模板格 `m`：
   - `m == 0`：跳过；
   - `m == 15`：材质 = `matNum`，过渡 = 无；
   - `1..14`：材质 = `matNum`，过渡 = 掩码。
5. **后处理的 brush 覆盖先处理的**（数组顺序即绘制顺序）。
6. 超出网格的部分静默裁剪；完全落在网格外的记录不产生任何效果（`bus1` 有 91 条这种陈旧数据）。

### 2.4 渲染

- 每侧最终按 **(材质路径, 是否过渡)** 分组：每组一个 surface，组内是该材质的所有 cell 两三角形。
- 每格固定两个三角形，不新增几何；顶点仍复用列×行网格。
- 过渡掩码把对应角点的顶点属性置 0；实心格不置。
- 角点顺序与现有 `ConnectStripColumns` / `ConnectStripColumnsMirrored`
  （`A,B,C` + `C,B,D`）一致；左/右的位到角映射按侧交换中间两位。
- 碰撞用**一份与材质无关的完整地形网格**，形状与当前完全一致。

### 2.5 待定项（M0 必须先定）

原版写入的每顶点属性是**顶点色/光照**还是**alpha 过渡**，现有证据只能确认：

- 基础地形该属性是高字节 `0xFF` 的灰度打包值；
- brush 过渡格会把对应角点写成 `0`；
- 材质本身多为不透明。

M0 用二选一实现并做 A/B：

| 方案 | 实现 | 判定 |
|------|------|------|
| A. 顶点色乘算 | 基础顶点白色，过渡角点黑色；材质 `VertexColorUseAsAlbedo` | 边界出现暗过渡 = 原版观感 |
| B. alpha 过渡 | 过渡角点 alpha=0，材质开透明/alpha-to-coverage，并在下方保留基础地形 surface | 边界出现材质融合 = 原版观感 |

**默认走 A**（与已知的灰度打包值最一致）；若 A 出现明显暗缝而原版没有，切 B。开关 `BUSDRIVER_TERRAIN_BRUSH_BLEND=color|alpha` 保留到验收后。

> **M0 结论（2026-12-08，已完成）**：36 字节顶点的写入点可确定布局为
> `位置(0..11) / 法线(12..23) / 颜色(24..27) / UV(28..35)`；`+24` 是 `0x4FD070`
> 采样地形变化纹理 × 噪声后得到的灰度 diffuse（A=0xFF），羽化掩码把对应角点写成 0。
> 地形材质不透明，alpha 不参与混合，因此**确定为 A（顶点色乘算 / 边界变暗）**；
> `alpha` 仅保留为诊断开关，M3 用原版截图做一次观感复核。

---

## 3. 现状与差距

| 位置 | 现状 | 差距 |
|------|------|------|
| `src/core/fs/MbdFile.cs` | `BrushData` 已按 16 B 读写往返 | 无消费方 |
| `src/core/fs/TerrainDefLoader.cs` | 已能按 `matNum` 取材质路径 | 无 `stamp.def` / `.btf` 加载 |
| `src/roads/RoadMeshGenerator.cs` | 每侧地形一个 `MeshAccumulator`、一个材质 surface | 无逐 cell 材质分组、无过渡属性 |
| `src/roads/TerrainStripMeshBuilder.cs` | 只负责列/横断面采样与索引连接 | 需要可注入的 cell→surface 连接器 |
| `src/loaders/MeshAccumulator.cs` | 单 surface；支持顶点色但未用于地形 | 需要多 surface 构建能力 |
| `src/editor/RoadPropertyEditor.cs` | `Reset Stamps` 返回未实现 | 需要清空 + Undo + 重建 |
| `src/core/editor/MbdDocument.cs` | Road 编辑不含 brush 列表 | 需要 `ApplyBrushListEdit` |

---

## 4. 技术方案

### 4.1 核心层（引擎无关）

新增：

- `src/core/fs/StampDefLoader.cs`
  - `EnsureLoaded()`：用 `DefReader` 读 `/def/world/stamp.def`；按 `stamp_count` 逐条解析。
  - `.btf` 通过 `GamePaths.Vfs.OpenRead` 读取；校验尺寸与长度。
  - 暴露 `IReadOnlyList<StampTemplate>`、`TryGet(int, out StampTemplate)`、`Count`。
  - 失败策略：单条损坏只告警并跳过，不让整图加载失败。
- `src/core/fs/StampTemplate.cs`
  - `Name`、`Width`、`Height`、`byte[] Cells`（或 `uint[]`）、`string SourcePath`。
- `src/core/terrain/TerrainBrushRasterizer.cs`
  - 纯函数：`Rasterize(road, isLeft, columns, rows, brushes, stampLibrary)`。
  - 输出 `BrushCell[,]`：`MaterialIndex`、`Mask`（0/15/1..14）、`IsStamped`。
  - 同时输出统计：`Applied`、`Clipped`、`Ignored`、`MaxGroupCount`，供审计/日志。
  - 不依赖 Godot，进 smoke 编译。
- `src/core/terrain/BrushCell.cs`（或同文件内 struct）。

约定：

- 材质索引越界（`GetMaterialPath` 返回 null）→ 回退该侧基础材质并 `CoreLog.Warn`，不抛异常。
- 模板索引越界 → 跳过该记录并告警。
- `tIndex`/`nIndex` 越界按 §2.3 裁剪。
- 如需范围判断，给 `TerrainDefLoader` 补一个只读 `MaterialCount`（现只有 `GetMaterialPath`）。

### 4.2 网格层

1. **扩展 `MeshAccumulator`**（或新增 `SurfaceMeshBuilder`）：
   - 共享顶点/法线/UV 数组；
   - 每个 surface 一份索引数组 + 可选颜色数组；
   - `BuildMultiSurface()` 逐 surface `AddSurfaceFromArrays`；
   - 保留现有 `BuildArrayMesh()` 单 surface 行为不变。
2. **新增 `src/roads/TerrainBrushMeshBuilder.cs`**：
   - 输入：`TerrainCrossSectionRow[][]` 或已生成的列顶点、每侧 rows、最终 `BrushCell[,]`、材质路径解析。
   - 输出：`SurfaceMeshBuilder` 或 `Dictionary<SurfaceKey, MeshAccumulator>`。
   - 负责：
     - 按 `(matPath, feathered)` 建组；
     - 每格两三角形按现有绕序写入组；
     - 过渡角点写颜色 0；
     - 生成与材质无关的碰撞网格。
3. **改造 `RoadMeshGenerator`**：
   - 保留现有顶点生成、法线缝合、植被列采集；
   - `ConnectStripColumns*` 改为 `TerrainBrushMeshBuilder.Connect(...)`；
   - `brushCount == 0` 时走旧函数（快速路径）；
   - 每侧地形改为：一个 `terrainL/R` 渲染 MeshInstance（可能多 surface）+ 一个碰撞体；
   - 材质解析统一走 `TerrainDefLoader.GetMaterialPath`，失败回退基础材质；
   - 材质实例按路径缓存，避免每 surface 重复创建。
4. **正常/顶点色**：
   - 地形顶点默认白色（或不着色）；
   - 只在有过渡的 surface 上写颜色，避免影响无 brush 道路。

### 4.3 材质与着色

- A 方案：给 `MatMaterialFactory` 增加可选 `useVertexColor`，StandardMaterial3D 用
  `VertexColorUseAsAlbedo`；自定义 `world_pbr.gdshader` 增加 `ALBEDO *= COLOR.rgb`（或单独地形变体）。
- B 方案：增加地形透明变体，`ALBEDO.a *= COLOR.a`，并确认基础 surface 在下方；
  若原版无基础层，则 B 只作为诊断开关，不默认开启。
- 不改变现有 `.mat` 解析与材质链；只加渲染选项。

### 4.4 编辑器

P0（Reset）：

- `RoadSnapshot.Brushes` + `BrushSnapshot`（mat/stamp/t/n，只读展示）。
- `MbdDocument.ApplyBrushListEdit(originIndex, IReadOnlyList<BrushEdit>)`：
  - 空列表 = 清空；写 `brushCount/brushs`；`RecordBeforeMutation()`；dirty。
- `IMapEditorDocument` / `MbdDocumentAdapter` 转发。
- `RoadPropertyEditor`：
  - 属性页显示 `Brush Count` 与少量摘要；
  - `Reset Stamps` → `ApplyBrushListEdit(empty)`，成功后刷新窗口并重建道路节点（或提示 `R` 重载，最少做到前者）。
- 编辑器自检新增：Reset 后 `brushCount=0`、Undo 恢复原列表、保存/重载字节一致。

P1（绘制，可选）：

- `src/editor/TerrainBrushTool.cs`：
  - 模板/材质选择面板；
  - 射线命中道路地形 cell → `(t,n)`；
  - 左键添加、Ctrl/右键删除；同 `(t,n)` 切换；
  - 一次点击 = 一步 Undo；
  - 提交后重建该道路节点。
- 需要在地形网格构建时缓存每列顶点（现有 `vegColsL/R` 已接近），复用为拾取网格。

### 4.5 开关与回退

- `BUSDRIVER_TERRAIN_BRUSH=0`：完全旧路径（单材质），用于性能/视觉 A/B。
- `BUSDRIVER_TERRAIN_BRUSH_LOG=1`：打印每道路 `brushes/applied/clipped/ignored/surfaces`。
- 默认值：P0 验收通过前默认 0，通过后默认 1。

---

## 5. 任务分解与估时

> 人日按熟悉本项目计；依赖关系用 `→` 表示。

### M0 语义钉死（1 天）

| ID | 任务 | 产出 | 验收 |
|----|------|------|------|
| M0.1 | 取原版有 brush 的道路截图（至少 3 条：3x3、15x3、从左/右覆盖） | 本地取证目录（不入库）的截图与坐标 | 能定位到`bus1` 中已知 brush 的 cell |
| M0.2 | 对比边界观感，确定 A/B 方案 | 决策记录（1 页） | 选定默认方案，写下理由 |
| M0.3 | 若 B：确认原版边界处是否有基础地形垫底 | 结论 | 决定 B 是否只做诊断 |

### M1 核心数据与算法（2 天）

| ID | 任务 | 文件 | 验收 |
|----|------|------|------|
| M1.1 | `StampDefLoader` + `StampTemplate` | `src/core/fs/` | 13 条全解析，`3x3` 的 9 格值正确 |
| M1.2 | `.btf` 尺寸/长度校验与降级 | 同上 | 损坏文件只告警、不崩溃 |
| M1.3 | `TerrainBrushRasterizer` | `src/core/terrain/` | 覆盖右/左、裁剪、0/15、后写覆盖、terrain-only |
| M1.4 | `--brush-tests`（≥ 40 checks） | `tools/BusDriver.Smoke/` | PASS，bus1 计数与探针一致（1242 条 / 91 条忽略） |
| M1.5 | 编辑器校验：stamp/mat 范围告警；t/n 由栅格化统计 | `MbdValidation.cs` | 越界只报告，不阻断加载；91 条陈旧记录不算错误 |

> **M1 完成（2026-12-08）**：
> - 新增 `StampDefLoader` / `StampTemplate`、`TerrainBrushRasterizer` / `BrushCell` / `BrushRasterStats`；
>   `TerrainDefLoader` 补 `MaterialCount` 与无 VFS 守卫；`MbdValidation` 增加
>   `origin.brush-stamp-out-of-range` / `origin.brush-material-out-of-range` 告警。
> - `dotnet run --project tools/BusDriver.Smoke -- --brush-tests`：带 base **89 checks PASS**，
>   无 base 时 57 checks + `SKIP`（合成用例仍全跑）。
> - `bus1`：applied **537** / clipped **614** / ignored **91**，stamped cells **14153**，
>   invalidStamp 0 / invalidMaterial 0。
> - **列数修正**：cell 列数 = `ComputeSegmentCount`（N），不是 N+1；早期探针按 N+1 得到的
>   571/568/103 已作废并按 N 修正。

### M2 多 surface 网格（3 天）

| ID | 任务 | 文件 | 验收 |
|----|------|------|------|
| M2.1 | `MeshAccumulator` 多 surface | `src/loaders/` | 单 surface 旧行为逐字节不变 |
| M2.2 | `TerrainBrushMeshBuilder` | `src/roads/` | 无 brush 时索引/法线与旧路径一致 |
| M2.3 | `RoadMeshGenerator` 接入 + 快速路径 | `src/roads/` | 全图加载不崩；碰撞体三角形数与旧版一致 |
| M2.4 | 顶点色/alpha 写入与共享顶点顺序 | 同上 | 3x3 过渡格四角只清对应角 |
| M2.5 | 材质缓存与路径回退 | `src/materials/` | 同材质只建一次；缺材质回退基础 |

### M3 视觉与性能（2 天）

| ID | 任务 | 验收 |
|----|------|------|
| M3.1 | A/B 方案接入材质/着色器 | 截图与 M0 原版观感一致 |
| M3.2 | 全图 draw call / 内存测量 | 相对旧版 +≤10% draw calls、+≤5% 帧时间 |
| M3.3 | 调试可视化（按材质 tint、统计日志） | 开关打开可定位每条 brush |

### M4 编辑器 P0（1.5 天）

| ID | 任务 | 验收 |
|----|------|------|
| M4.1 | `ApplyBrushListEdit` + Undo | Reset 一步撤销恢复全部记录 |
| M4.2 | 属性页 Brush 摘要 + Reset | 点击后计数归零、文档 dirty |
| M4.3 | 保存/重载往返 | 字节一致（`MbdFile` 往返 + 编辑器保存） |
| M4.4 | 道路节点重建或重载提示 | Reset 后无需猜 `R` |

### M5 编辑器 P1（可选，3 天）

绘制工具、拾取、预览、按笔刷 Undo；不通过则保持 Reset-only。

### M6 验收与文档（1.5 天）

- 全量回归、性能报告、`docs/terrain-brush-impl.md`、更新 `world-pipeline.md` / `terrain-format-research.md` / `map-editor-impl.md` / AGENTS 开发场景表。
- `BUSDRIVER_TERRAIN_BRUSH` 默认切 1。

**合计：必需 11 人日；含 P1 约 14 人日。**

---

## 6. 测试计划

### 6.1 单元/数据（smoke）

```powershell
dotnet run --project tools/BusDriver.Smoke -- --brush-tests
dotnet run --project tools/BusDriver.Smoke -- --terrain-tests
dotnet run --project tools/BusDriver.Smoke -- --vfs-mount-tests
```

`--brush-tests` 至少覆盖：

1. `stamp.def`：13 条、名称/路径、坏行跳过。
2. `.btf`：尺寸、`w*h`、0/15/1..14 值域、文件名与头不一致的资产。
3. 栅格化：
   - 右/左符号；
   - 中心对齐（奇偶宽高）；
   - 四边裁剪与完全忽略；
   - 0 跳过、15 实心、1..14 掩码；
   - 后写覆盖先写；
   - terrain-only 只右；
   - 材质/模板越界回退。
4. `bus1` 金标：`roadsWithBrush=221`、`brushes=1242`、`ignored=91`、
   stamp 直方图与 mat 直方图（可选，防止数据漂移）。

### 6.2 全图审计

```powershell
dotnet run --project tools/BusDriver.Smoke -- --terrain-audit
# 新增 --brush-audit：逐道路构建并断言
```

断言：

- 无异常、无越界断言；
- 每条道路 surface 数 = 1 + 实际材质组数；
- 顶点/索引总数与 cell 数一致（每 cell 6 索引）；
- 所有材质路径可解析（缺失计入警告而非崩溃）；
- 无 brush 道路的网格与旧路径哈希一致。

### 6.3 Godot 无头/可视

- 新增 `scenes/dev/TerrainBrushTest.tscn`：
  - 默认加载 `bus1` 中 3 条已知 brush 道路；
  - `BUSDRIVER_BRUSH_SELFTEST=1` 断言：surfaces、材质、过渡角点颜色、裁剪统计；
  - `BUSDRIVER_BRUSH_CAPTURE=<png>` 截图，用于与原版 A/B。
- 编辑器：
  - `MapEditorTest` 增加 Reset/Undo/保存往返 checks；
  - 现有 `BUSDRIVER_EDITOR_SELFTEST=1` 不得回退（check 只增不减）。

### 6.4 性能

- `BUSDRIVER_BENCH=1` 全图基准：记录 draw calls、三角形数、帧时间、内存；
- 对比开关 0/1；
- 若 surface 过多：先按 `(材质, 是否过渡)` 合并，再考虑按 chunk 合批。

---

## 7. 风险与对策

| 风险 | 影响 | 对策 |
|------|------|------|
| 顶点属性语义误判（A/B） | 边界观感不对 | M0 截图钉死；双实现 + cvar；不通过不切默认 |
| 多 surface 导致 draw call 暴涨 | 帧时间回退 | 按材质合并；每侧上限告警；全图基准门禁 |
| 共享顶点的过渡色污染相邻格 | 过渡溢出 | 复刻原版写入顺序；必要时按 cell 拆顶点（仅过渡组） |
| 材质索引 +1/0-based 混淆 | 材质错位 | 用 `terrain.def` 0-based；越界回退 + 日志；M1 用 bus1 全量验证 |
| 陈旧/越界 brush | 崩溃或异常图形 | 严格裁剪；`--brush-audit` 金标 91 条忽略 |
| 碰撞与渲染分家 | 物理回退 | 碰撞用独立全量网格；对比三角形数/包围盒 |
| 编辑器节点不重建 | Reset 后画面不变 | 显式重建该 origin；否则提示 `R` 且写测试 |
| 旧路径回归 | 无 brush 地图变化 | `brushCount==0` 快速路径 + 网格哈希对比 |

---

## 8. 交付物

1. 核心：`StampDefLoader` / `StampTemplate` / `TerrainBrushRasterizer`（含测试）。
2. 渲染：`TerrainBrushMeshBuilder` + 多 surface 支持 + 材质/着色接线。
3. 编辑器：`ApplyBrushListEdit` + Reset（P1：绘制工具）。
4. 测试：`--brush-tests`、`--brush-audit`、`TerrainBrushTest.tscn`、编辑器 checks。
5. 文档：`docs/terrain-brush-impl.md`（行为/限制/命令），并更新相关管线文档与 AGENTS 场景表。
6. 实测数字：bus1 统计、draw call/帧时间对比、截图 A/B。

---

## 9. 建议排期

| 周 | 内容 | 出口 |
|----|------|------|
| W1 | M0 + M1 | 语义决策 + 核心测试绿 |
| W2 | M2 | 全图不崩、无 brush 零回归 |
| W3 | M3 + M4 | 视觉 A/B、性能达标、Reset 可用 |
| W4 | M5（可选）+ M6 | 全量回归、文档、默认开启 |

**门禁顺序：M1 测试绿 → M2 零回归 → M3 视觉/性能 → M4 编辑器 → 默认开启。**

