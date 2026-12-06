# 道路 / 路口地形生成逻辑梳理

> 更新日期：2026-10-17。结论以 Bus Driver 实际 MBD/PDD 数据和当前 Godot 实现为准；TruckLib / 旧 Unity 工程只作辅助参考，不能直接当作原版规格。
> 2026-10-17 一轮对原版行为的逐函数核对修正了纵向段数、过渡参数、噪声行规则、terrain-only 与 Prefab 邻居混合等多项旧结论。

## 当前生成链路

### 道路

1. `RoadOriginHandler` 调用 `RoadMeshGenerator.BuildRoadSegment`。
2. **纵向段数**：`N = ceil(tangent / 段长)`，曲线长度即 MBD 道路记录的 `tangent`（与三次贝塞尔固定点长度逐条相等）；曲线长度低于半个段长时 `N = 0`，不生成网格。列号为 `0..N`（N+1 列），列位置为贝塞尔参数 `t = i/N`，控制柄长度 = 曲线长度/3。
   - 段长：普通道路 15 m；`HalfRoadStep`（flag 0x01000000）时 5 m。
   - **terrain-only 道路**（flag 0x010000）使用 Quad size：默认 4 m、Flag 0x800 → 12 m、Flag 0x400 → 16 m。
3. 路面、车道线、路缘/人行道、道路两侧地形和护栏分别累积网格。
4. 地形横向行数取 `RoadData.terrQuad`；`profile.height[0]` 属于道路边缘的隐式锚点（不参与几何，base 数据全为 0），第 `j` 行累计 `profile.step[j-1]`，高度读取 `profile.height[j] * terrCoef`。`terrCoef` 只乘高度、不乘 step。`terrQuad=0` 表示该侧不生成地形行。
5. **过渡**（road→road）：后向过渡宽度由**本段自身** flag 的 `0x30`（左）/`0xC0`（右）决定（16/8/4 列），占据本段**前 `宽度` 列**：
   - 列 0 = 完全后向邻段剖面；列 `≥ 宽度` = 完全本段剖面；中间列在两者之间混合。
   - **高度用 smoothstep**（`t²(3−2t)`），**横向距离用线性**插值，两者因子不同。
   - 过渡混合期间同样施加噪声。
6. **前向过渡**（仅当道路终点连接 Prefab 时）：起始列 `max(1, N − 宽度)`、末列 `N`；高度 smoothstep、横向线性；列 `N` = 完全 Prefab 剖面。road→road 没有前向混合。
7. **Prefab 邻居剖面**：道路端点连接 Prefab 时，后向端点取「左 = 本节点块、右 = 下一节点块」，前向端点取「右 = 本节点块、左 = 下一节点块」（按 PDD 顺时针边序）；槽位由「地图节点在 `prefab.indexs` 中的下标」确定。Prefab 邻居的噪声倍率沿用本段该侧档位。
8. 地形横断面顶点 = 曲线采样点 + 横向距离（含路缘/人行道外偏移）；**行方向 = 指向 201 m 外侧参考曲线同 f 点的方向**（`far(f) = Bezier(P0±N0·e04, P1±N1·e04, c1±N0·e04, c2±N1·e04)`，`e04 = roadSize + 201`，terrain-only 为 201），不是局部垂线；行 0 不受影响。**道路—道路接缝只靠“列 0 = 后向邻段剖面”对齐，不移动基点**；Prefab 端点由前向剖面过渡对齐。两段行数不同时各自保留 MBD 序列化的行数，只对当前段真实存在的行做剖面过渡，允许带覆盖。
9. 碰撞构建跳过有意生成的零面积三角形。

### 行结构与噪声

- 每列地形顶点：索引 0 = 道路边缘锚点（横向 0、无剖面高度），索引 1..terrQuad = 显式地形行。
- **噪声**：顶点世界坐标**取整** → 查 `256×256` float 噪声表（每 256 单位平铺、不插值）→ 乘以该侧倍率 → 加到顶点 Y。
- 倍率由 flag 低 4 位决定：未置位 1.5f / 「50%」0.85f /「00%」0.0f。
- **行条件**：只在顶点索引 > 1 时施加（锚点行与第一条显式地形行不加）。
- **列条件**：列 0 与末列**同样加噪声**；列 0 使用后向邻段的噪声倍率，其余列用本段倍率。

### Prefab 路口

1. `PrefabSpawner` 放置 prefab 静态 PMD；`PrefabMeshBuilder` 的 PDD 程序化路面是移植期占位几何，默认关闭（原版路口路面由 PMD 自带；调试设 `BUSDRIVER_PDD_ROADS=1`）。
2. `PrefabTerrainMeshBuilder` 按 PDD 每个节点的 terrain-point 折线生成外围地形条带；沿边行数 = 该槽位 PDD 地形点数，横向列数 = `terrQuad+1`。**只使用 Prefab 自身的地形剖面/coef，不与相邻道路剖面混合**（道路侧由道路的前向/后向过渡负责）。
3. **行方向 = 两端节点方向的水平 slerp，不是折线逐点法线**：`dA = normalize_xz(首 PDD 点 − node[indexs[k]])`、`dB = normalize_xz(末 PDD 点 − node[indexs[k−1]])`，第 r 行 `t=r/(rows−1)` 球面插值（首末行精确取 dA/dB）。用折线切线会让中间行偏转（最坏 31.4°、外缘错位数十米），产生路口地形鳍片/黑缝。
4. **terrain 记录按「Node #」索引，不是循环序号**：原版 `slot = (prefab.nodeIndex + k) mod nodeCount`，`terrain[slot]`、PDD 地形点、噪声所属边都用这个 slot；而行方向 dA/dB 用 `indexs[k] / indexs[k−1]`。nodeIndex≠0 的 Prefab 若按 k 取 terrain，会把 quad/coef/type 挂到错误的 PDD 边上，导致该边（如 4524 的 Node #0）地形缺失、别处多出一块。
5. PDD 地形边按顺时针拓扑存储：边所属节点是首端，节点表中循环前一个节点是尾端。端点关联必须按该拓扑映射，不能用“离哪个节点最近”的空间启发式替代。
6. Prefab 条带始终保留自身的 `terrQuad` 行数；不与道路行数合并，也不为对齐道路而收缩/拉平。
7. 道路地形基点**始终等于本段自己的路面/路缘/人行道外缘**，但**本段的最后一个分段**会用来做跨段连接：若前方相邻道路的地形外缘距离或基准高（CityRoad +0.2 m）不同，则本段最后一列改用**前方道路的边界基点**采样（仍用本段剖面/噪声），最后一个分段沿路方向斜扫到前方道路外缘；前方道路第 0 列后向锚点得到同一组顶点，两段在同一 step 上完全重合。人行道/路缘条带在此时补**竖直端面**，保持直角收边，不露出地形斜切面。
8. 道路进入或离开 Prefab 时，道路剖面向 Prefab 剖面过渡（见上），道路基点不移动到 PDD 边界；Prefab 基点即 PDD 地形点经 prefab 根变换后的位置。Prefab 地形点与道路基点由数据保证重合（4524 Node#0 实测两端与 road 18 L / road 26 L 基点距离 0.000 m），原版没有额外桥接/填充面。
9. 道路—Prefab 过渡选边同样要按 **Node # 槽位**：`s = (prefab.nodeIndex + MBD 子节点下标) mod nodeCount`，再按原版左/右规则取 `s` 或 `s+1` 的地形块；直接用 MBD 子节点下标会在 nodeIndex≠0 的 Prefab 上过渡到错误的边（多为 quad=0），造成路口两侧地形接不上。

## 已确认的格式语义

| 字段/机制 | 当前结论 |
|---|---|
| `RoadData` 记录 | 28 B：railNum/railOffset/modelNum/modelOffset/modelDistance/terrMatNum/terrQuad/terrType(u16)/terrCoef(f32)/tree/sidewalk/height(u32)；两侧各一份 |
| `PrefabTerrain` 记录 | 12 B：quad(u8) + type(u8) + reserved(u16) + mat(u16) + coef(f32) + tree(u16) |
| `RoadData.terrQuad` | 道路地形横向 Quad Count，即显式地形行数 |
| `PrefabTerrain.terrQuad` | 路口地形横向 Quad Count |
| `profile.step[]` / `height[]` | `height[0]` 为边缘锚点（不参与几何）；第 j 行累计 `step[j-1]`，高度取 `height[j] * terrCoef` |
| `terrCoef` | 只乘高度，不乘 step |
| `RoadData.height` | 当前地图恒为 0，语义未证实，暂不参与生成 |
| Noise 位 | 1.5 / 0.85 / 0，规则见上；表内 3 个八度的确切频率/权重常量与值域仍未解出 |
| Transition 位 | 4/8/16 列**后向**过渡宽度；短段按实际列数截断 |
| Flag 0x400/0x800 | 普通道路 = 人行道宽度位；terrain-only 道路 = Quad size（16/12 m） |
| `HalfRoadStep` (0x01000000) | 普通道路纵向段长 5 m（否则 15 m） |

## 验证

```powershell
dotnet run --project tools/BusDriver.Smoke -- --terrain-tests
dotnet run --project tools/BusDriver.Smoke -- --terrain-audit
dotnet run --project tools/BusDriver.Smoke
```

- 单元测试覆盖行宽/高度索引、后向过渡（高度 smoothstep + 横向线性）、Prefab 节点轮转映射、短路段过渡与完整截面插值、噪声行规则。
- `TerrainBoundaryValidator` 使用实际 `bus1.mbd` 检查相邻道路（含 Prefab 邻居）共有剖面行的连续性，并单独报告有意存在的基点及行数差异，避免再次把覆盖关系误判为裂缝。
- `TerrainLoadingAuditProbe`（`--terrain-audit`）检查 `tangent` 与曲线长度一致性、段数公式、terrain-only 数据分布、Prefab 邻居数量。
- `JunctionHeightValidator` 只统计生成前的原始道路/Prefab 剖面差异；这些差异由端点过渡处理，不代表生成后的裂缝。
- 最终画面一致性仍需在 `MapDriveTest.tscn` / `WorldLoadTest.tscn` 中与原版截图或录像对照验收。

## 原版用例对照（Phase 1.5，2026-11-11 追加）

上面这些规则大多由反汇编 + 生成结果反推得到，现有回归只验证“我们按这些规则自洽”。为确认真与原版一致，按 [original-map-parity-plan.md](original-map-parity-plan.md) 用**原版编辑器导出的最小地图 + 同机位截图 + 几何 JSON 容差**逐项对照：

| 本文规则/待确认项 | 对应用例 |
|-------------------|----------|
| 段长 N/步长（15 m、5 m、terrain-only 4/12/16 m） | R1/R3/R4/R6/T1 |
| 横断面行、高度/基点、`terrCoef` | T1 |
| 噪声表（倍率、起始行、列规则、八度/值域） | T2（重点） |
| road→road 后向过渡 16/8/4 列、`roadOffset` 后向插值 | T3/R5 |
| road→Prefab 前向过渡、Prefab 条带 slerp/槽位 | T4/T5 |
| CityRoad 路缘截面/基点/接缝 | R7 |
| 急弯中心线/标线采样 | R9 |
| 贴图 V、水体材质、标线外观 | 记录到差异，不设几何门禁（材质/表现另验） |

未通过用例前，本文“已按原版实现”的表述只算实现主张；对照后应改为“已证实（用例 ID + 日期）”或“仍未知（证据面）”。

## 仍需后续确认

- **噪声（2026-11-29 已用 T2 用例证实）**：`ΔY = tableA[round(X)&0xFF, round(Z)&0xFF] × 1.5/0.85`，逐顶点 (168/168) 精确命中、残差 0；前两行（row 0/1）不施加；路面/人行道不受影响；噪声双向（有正有负）。原版表 A 实测值域 ≈ `[-0.713, 0.756]`、均值≈0、std≈0.209；我方默认重建表值域仍为 `[-0.999, 0.976]`（偏强）。原版生成器 `0x51fc00` 的八度频率/权重已解出（`1/2/4`、`1/0.25/0.0625`），基础噪声场的 3×3 插值核尚未逐指令复原；**位置级对拍用 `BUSDRIVER_TERRAIN_NOISE_TABLE=<noise_table_a.bin>` 装载本地 dump 的原版表**（`recon/noisedump/` 生成，不入库）。
- Prefab 自身地形条带的噪声已按原版接入：行方向 = 两端节点方向 slerp；噪声倍率取该 PDD 边两端节点相邻道路对应侧的 flags（首行用 node[indexs[k]]，其余用 node[indexs[k−1]]），按顶点世界坐标查表。
- **护栏放置（2026-11-30 已用 R8 用例证实）**：护栏每件覆盖一段道路，件内顶点不沿贝塞尔曲线逐点求值，而是**在该段两端道路列之间线性插值**：位置 `lerp(colStart, colEnd, progress)`，方向 `lerp(dirStart, dirEnd, progress)` **不归一化**（弯道处横断面与 `railOffset` 一起按 `|lerp|` 收缩），`up` 归一化，`railOffset` 沿未归一化的 right 施加。逐顶点对拍 R8_1–R8_4 全部 0.0000 m（此前弯道护栏最大偏 42.2 cm）。直线段与逐点贝塞尔等价，所以旧实现只在弯道上有差。详见 [world-pipeline.md](world-pipeline.md) §Road Railings。
- 跨段 `roadOffset` 插值已按原版实现（desc+0x38/0x3c/0x48，标志 desc+0x32）：仅**后向邻段**；当前段 roadOffset>0、邻段 roadNum 不同且邻段 roadOffset>0 时，列 0 取邻段值、末列回到本段值、中间线性。没有前向插值，也不插值 roadSize/人行道宽。同一 per-column offset 同步作用于路面、中央带、标线、路缘/人行道、地形基点与护栏。
- **道路过渡（2026-12-01 已用 R5 用例证实）**：`roadOffset` 从 0（look0，`4.5/0`，无中央带）切到 2.25（look2，`9.0/2.25`，有中央带）时，原版在 x=0 让两段各用自己的剖面**直接相接**，没有额外过渡列，也不做 0↔positive 的 `roadOffset` 插值；`road_mesh`/`side`/`sidewalkL/R`/`center`/`terrainL/R` 与捕获逐顶点 0.0000 m。剩余差异只是拓扑/UV 分裂顶点：非中央带道路的路面条带在 z=0 多一个中点、中央带在 ±(roadOffset−1.0)=±1.25 多一圈内边（形状不变）；`road_lines` 仍是我们的 +2 cm 抬升。
- 官方对 CityRoad 宽人行道→普通路的接缝**不做特殊处理**（无端面 cap、无人行道收窄、无宽度插值），靠两段地形条带重叠覆盖；人行道板 0.2 m 高竖直端面原版也不封。
- 原版地形基点 = 半宽 + `roadOffset` + `1`（非 CityRoad）/ `1 + W`（CityRoad），CityRoad 额外 `y+0.2`；左右两侧都含 `+1`。
- 路面纹理 v 坐标：原版按列号步进（普通 15 m 列 +3、`HalfRoadStep` 5 m 列 +1，0.2/m），已对齐；人行道 V 仍是段长 × 0.25 的独立近似，标线/路缘各自使用自己的 V。
- 水体材质（`bus.water.fx`）仍未按原版 effect 还原：当前 water 程序化材质偏暗且 `procedural/water_noise.tobj` 缺失，湖面在对比图中会表现为暗色/露出水下地形。
- CityRoad 路缘截面已按原版改为「平 0.5 m → 竖直抬高 0.2 m → 平 0.5 m」的直角路缘（每侧 4 顶点），不再用单段斜面；地形基点的横向 +1.0 m / 竖向 +0.2 m 不变。
- 标线按原版规则生成：位置是硬编码车道索引（`4.5/9/13.5 m`）+ 逐段 `roadOffset`，不使用 `laneCountLeft/Right`；`centerLine==1` 为 20 cm 黄色中央带，`whiteStyle==1` 白实边线、其余白长虚，第 8 字段 `useWhiteHalf` 追加白色车道虚线；侧线 V=0.1/m（5 m 画/5 m 空）、中央 V=0.2/m。仍需更多路口画面对照。
- 急弯处中心线采样（贝塞尔参数 vs 弧长分布）尚未实现/核对。
- 植被（`RoadData.tree` / `PrefabTerrain.tree`）生成规律与移植见 [vegetation-generation.md](vegetation-generation.md)。

