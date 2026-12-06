# Phase 1.5 原版对照用例清单

道路/护栏/地形/Building 生成逻辑的**原版用例对照**清单目录。完整流程、四步闭环、用例矩阵、容差与门禁见 [../original-map-parity-plan.md](../original-map-parity-plan.md)。

**状态（2026-12-01）：**

- **R8 已收敛。** 五套数据（原 4 段带缺口 + 单段/两段/四段全护栏/路接 Prefab）捕获全部干净；护栏放置规则复原后，R8_1–R8_4 的 `railLeft`/`railRight`、`road_mesh`、`side`、`sidewalkL/R`、Prefab 网格全部 **0.0000 m**（此前 R8_2 左 6.9 / 右 12.1 cm、R8_3 右 42.2 cm、R8_4 39.9 cm）。规则：每件覆盖一段道路，件内顶点在**该段两端道路列之间线性插值**（位置 lerp、方向 lerp **不归一化**、`up` 归一化、`railOffset` 沿未归一化的 right 施加），见 [../world-pipeline.md](../world-pipeline.md) §Road Railings。未覆盖：5 m 件、坡道、terrain-only 侧护栏。残余仅 `road_lines` 的 +2 cm 抬升与反向最近点 4.47 cm（T2 已知项，用户确认抬升暂不动）。
- **B3（legacy 复合楼）三种变体全部收敛（2026-12-01）。** 4 栋 `newyork2.pmd`（20/40/60/80 m）三种记录各一张捕获，全部干净（`.dbg` footer `missdraws=0`）：

  | 变体 | 我们的顶点 | 捕获 map 顶点 | 我们→捕获 | 捕获→我们 |
  |---|---|---|---|---|
  | `B3.mbd`（adds 带附件，bit0=0） | 5211 | 4879（332 丢失） | 4869/5211 ≤1 cm，其余为 60 m 楼基座的丢失 draw | max 0.055 m（24 个 `acc1` 接缝顶点） |
  | `B3_flagonly.mbd`（同 B3，只置 bit0） | 3805 | 3805 | **0.0000 全部** | **0.0000 全部** |
  | `B3_noacc.mbd`（编辑器 No Acc，记录本身改了） | 3964 | 3966 | **0.0000 全部** | 3965/3966 ≤1 cm（1 个 `(0,84,0)` 编辑器标记顶点） |

  规则：**每栋按 `models[]` 槽位切等长件，每件的 `base/top/acc` 选择来自 `adds[i]`（base/top 0-based、acc 1-based、0 = 无）**；件沿长度轴整体拉伸到件长、深度/高度 1:1，`base/top/acc` 共用 Z 框（附件不被单独拉伸）。**`flag bit0` 本身就在运行时隐藏附件**（同一记录只置 bit0：5211 → 3805，正好少掉 1406 个附件顶点，其余逐顶点 0.0000）；编辑器勾 No Acc 时还会另外改写 `models[]`/`adds[]`（用户 2026-12-01 确认），所以 `B3_noacc` 是与 `B3_flagonly` 不同的另一套合法配置。详见 [../building-generation.md](../building-generation.md)。
- **R5（道路过渡）几何已对上（2026-12-01 重抓，`.dbg` footer `missdraws=0 zeros=0`）。** 2 段相邻 60 m CityRoad：look0（4.5 / offset 0 / 无中央带）→ look2（9.0 / 2.25 / 有中央带），flag `0x00082000`。`road_mesh`、`side`、`sidewalkL/R`、`center`、`terrainL/R` **全部 0.0000 m**，AABB 完全一致；`roadOffset` 0↔2.25 之间原版**没有**额外过渡列（两段在 x=0 各用自身剖面直接相接），我们的实现一致。仅 `road_lines` +2 cm（已知）。剩余差异只是**拓扑/UV 分裂顶点**：非中央带道路的路面条带在 z=0 多一个中点（12 个，0.045 m 内）、中央带在 ±1.25（= 2.25−1.0）多一圈内边（20 个，1.0 m 内），形状完全一致。捕获里的 `y=0.15` LINELIST 是编辑器节点标记（x=-60/0 的十字+短线），不参与判定。
- **「No Acc」语义已判定（2026-12-01）。** 三张 B3 变体把两件事分开证死：① `flag bit0` **本身**在运行时隐藏附件（`B3_flagonly` 与 `B3` 记录相同，只置 bit0 → 5211→3805，正好少 1406 个附件顶点，其余逐顶点 0.0000）；② 原版编辑器勾 `No Acc` 时**还会改写** `models[]`/`adds[]`（用户确认），所以 `B3_noacc.mbd` 是另一套合法配置，我们按其记录生成 3964 顶点也与捕获 0.0000 对上。我们的实现（`includeAcc = !flag bit0`，且选择来自记录）与两者都一致。
- **T2（2026-11-29）：** `ΔY = tableA[round(X)&0xFF, round(Z)&0xFF] × 1.5/0.85` 168/168 精确命中（残差 0），前两行不抖动、噪声双向；地形/路面/路缘/人行道与捕获 0–0.1 mm。噪声表已从进程 dump（本地 `recon/noisedump/out/`，不入库），`BUSDRIVER_TERRAIN_NOISE_TABLE` 可装载对拍。

本目录只提交我们自己编写的 manifest/说明，不提交任何原版地图/截图/捕获。

## 遗留事项（2026-12-01 更新，后续执行）

| # | 事项 | 状态 / 触发条件 |
|---|------|-----------------|
| L1 | ~~B3_noacc / R5 重抓~~ | **已完成（2026-12-01）**：R5、B3_noacc、B3_flagonly 全部干净（`.dbg` `missdraws=0`）并已对拍 |
| L2 | 5 m 步长护栏件、坡道路段护栏、terrain-only 侧护栏的原版证据 | 需 R4/坡道/terrain-only 用例捕获 |
| L3 | T 口/分叉处护栏收尾（prefab 支路） | 需一张带支路 prefab 的护栏图 |
| L4 | 噪声生成器 3×3 插值核（做到不依赖本地表 dump 也能生成原版噪声表） | 本地 REA（`0x51f850` 的插值函数） |
| L5 | 建筑 `adds=0` 时的选择回退、`seed`/`float1`/`building.def` width/depth | 2026-12-01 普查：`bus1` 的 2689 栋 `adds=0` 全部是分段楼（`start/center/end`），复合楼一律带 `adds` → 回退路径在官方地图上不出现；`seed`/`float1` 用 B6 样例判定（已生成 `B6.mbd`，见下节） |
| L6 | 复合楼件边界处附件接缝 ≤5.5 cm（B3 的 24 个顶点，`acc1` 外缘） | 待解释；偏差随横向距离增大（≈1.2° 的绕 Y 旋转量级），其余 3805 个顶点精确。可能是原版附件按链曲线/平均方向放置 |
| L7 | ~~`flag bit0` 是否隐藏附件~~ | **已判定（2026-12-01）**：bit0 本身隐藏附件（`B3_flagonly` 5211→3805 全部 0.0000）；编辑器同时改写记录是额外行为 |
| L8 | 路面条带 z=0 中点、中央带 ±1.25 内边等**拓扑/UV 分裂顶点** | R5 已量出（12 + 20 个，形状不变）；缺 UV 证据，先不实现 |
| L9 | `road_lines` +2 cm 抬升与原版多出顶点（用户 2026-11-30 确认暂不动） | 用户决定后再动 |
| L10 | 其余 P0/P1 用例（B4/B7、B1/B2、R2/R3/R6/R7/R9、T1/T4/T5、C1） | 按方案 §3 矩阵逐例导出；B6 样例已生成（见下节） |
| L11 | 278 栋「树行」建筑（building 记录的 `modelNum` 指向植被 PMD，如 `sycamore2_b_*`，合计 16.2 km） | 与 B1/B2 不同的一类：我们的复合/分段加载器在这些 PMD 里找不到建筑组，原版应该渲染成行道树行；需单独用例或 REA |

## B6 单字段 A/B 样例（2026-12-01 生成，待捕获）

`recon/parity/cases/B6/B6.mbd` 由 `B3.mbd` 字节手术生成（1 个文件同时测 4 个字段，按建筑空间位置区分；生成脚本本地 `recon/parity/make_b6.py`，补丁如下，任何十六进制编辑器可复现）：

| 建筑（x 范围） | 字段 | 原值 → 新值 | 字节偏移 | 若我们实现正确，捕获应表现为 |
|---|---|---|---|---|
| 0–20 m | `seed` u32 | 1 → 0x0055AA33 | +77（记录体）| **与 B3 完全相同**（我们不消费 seed） |
| 20–60 m | `float1` f32 | 0.8 → 3.5 | +81 | **与 B3 完全相同**（不消费 float1） |
| 60–120 m | `models[0].topLook` u8 | 3 → 0 | +91 | **与 B3 完全相同**（有 `adds` 时忽略 models 的 look） |
| 120–200 m | `adds[0].accModel` u8 | 4 → 2 | +103（记录体；`adds[0]` 第 3 字节）| 该栋前半段附件由 `acc3`(124 顶点) 变 `acc1`(249 顶点)，其余不变 |

我们当前对 B6 的 dump = **5336 顶点**（B3 的 5211 − 124 + 249），除第 4 栋前半附件外与 B3 逐顶点一致。判定方式：捕获与 `d3d9cap_B3.bin` 对齐逐栋比较——0–120 m 三栋应逐顶点一致（容差 1 cm）；120–160 m 半栋的附件应变成 `acc1` 的细长条（y 10.14–12.14、z −0.08–3.5）。**任一同位置建筑出现变化 → 该字段被原版消费**，需回到 REA/实现。

已知基线：`acc1` 在 B3 里本身有 24 个接缝顶点 ≤5.5 cm 的残差，比较时对 `acc1` 放宽到 6 cm。


## 文件命名

`<case-id>.json`，case-id 与方案 §3 用例矩阵一致：`R1`–`R9`（道路/护栏）、`T1`–`T5`（地形）、`B1`–`B7`（Building）、`C1`（组合）。一个用例一个文件。

## manifest 字段

| 字段 | 必填 | 说明 |
|------|------|------|
| `id` | ✓ | 用例 ID（如 `R8`） |
| `title` | ✓ | 一句话说明验证元素 |
| `map` | ✓ | 原版导出的 `.mbd` 文件名（放 `recon/parity/cases/<id>/map/`） |
| `mapSha256` | ✓ | 原版导出文件 hash（若做过字节补丁，记录补丁后 hash） |
| `source` | ✓ | `original-editor` / `original-editor+byte-patch` |
| `originalVersion` | ✓ | 原版版本/汉化状态/资产来源（如 Steam 版 + 汉化 mod 版本） |
| `views` | ✓ | 基准机位数组：`name`、`kind`（`editor-top` / `run-map-start` / `fixed`）、`camera`（`pos`/`target`/`fov`/`ortho`/`size`） |
| `elements` | ✓ | 用例包含的元素与关键字段值（道路 origin 列表、flag、railNum/railOffset、terrain quad/coef、building origin 链等） |
| `expected` | ✓ | 期望判据（计数/角色顺序/容差等），供对照器读取 |
| `measure` | ✓ | 需要 dump 的指标键（见方案 §2C 表） |
| `notes` |  | 补丁说明、画质/时间/随机性记录、已知偏差 |

模板（复制后替换即可）：

```json
{
  "id": "R1",
  "title": "straight normal road, 15 m step",
  "map": "parity_r1.mbd",
  "mapSha256": "<sha256>",
  "source": "original-editor",
  "originalVersion": "Bus Driver 2007 <version>, <localization>",
  "views": [
    {"name": "top", "kind": "editor-top", "camera": {"pos": [0, 258.4, 0], "target": [0, 0, 0], "ortho": true, "size": 120}},
    {"name": "persp", "kind": "run-map-start", "camera": {"pos": [12, 3, 40], "target": [0, 1.5, 0], "fov": 60}}
  ],
  "elements": [
    {"type": "road", "origins": [0, 1], "flags": ["normal", "normal"], "expect": "N=16 columns per segment, 15 m step"}
  ],
  "expected": {"roadColumns": 17, "segmentStepM": 15.0},
  "measure": ["road.section.vertices", "road.mesh.reference"],
  "notes": "no byte patch; deterministic day preset"
}
```

## 资产布局（本地，不入库）

```
recon/parity/cases/<case-id>/
  map/<name>.mbd
  original/<view>-<n>.png        # 原版基准截图
  original/<view>.obj            # 可选 Ninja Ripper
  godot/<view>-<n>.png           # Godot 同机位截图
  godot/metrics.json             # 几何指标 dump
  patch.diff                     # 若做 MBD 单字段补丁
  diff.md                        # 差异结论（可摘要后写入文档）
```

## 用户导出清单（每例）

P0 的具体建图步骤、字段期望值与“先解析后截图”流程见 [authoring-sheet.md](authoring-sheet.md)。通用步骤：

1. 原版编辑器新建最小图（一图只验证一类元素），放好元素后 `Save Map`，得到 `.mbd`。
2. 记录编辑器俯视机位（重开同一图应能复现）并截图（俯视）。
3. `Run Map`/固定视角截图（透视）；能固定机位时连拍 2 张确认稳定。
4. 记录分辨率、`r_*` 画质、`g_quality`、sun/sky、GPU/驱动、汉化 mod 状态。
5. 若某字段在编辑器 UI 改不到：保存合法底图后做 MBD 字节单字段补丁，**补丁图必须能被原版重新加载/`Run Map`**，并把补丁 diff 一并保存。
6. 把文件放到上述目录，填写同目录 manifest；不要提交原版资产。

## 首批 4 例建议

| 用例 | 最小图建议 |
|------|------------|
| R1 | 2–3 段直线普通路，默认 profile；一条边即可 |
| R8 | 与 R1 同图或单独 3 段路，设置 `railNum`/`railOffset`，让护栏跨 start/center/end |
| T2 | 1–2 段直路，带噪声 flag（1.5/0.85/0 各一例更佳），两侧 terrain |
| B3 | 一排 legacy/composite Building（`baseN/topN/accN`），至少 2 个 origin，便于验证刚体放置与选型 |

## 执行与判定（工装落地后）

```powershell
# 生成 + 截图（非 headless）
$env:BUSDRIVER_PARITY_CASE='docs/parity-cases/R1.json'
$env:BUSDRIVER_PARITY_CAPTURE='recon/parity/cases/R1/godot'
& 'D:\Application\Godot_v4.8-beta1_mono_win64\Godot_v4.8-beta1_mono_win64_console.exe' --path . scenes/dev/ParityCaseTest.tscn

# 几何 dump（headless）
$env:BUSDRIVER_PARITY_DUMP='recon/parity/cases/R1/godot'
& 'D:\Application\Godot_v4.8-beta1_mono_win64\Godot_v4.8-beta1_mono_win64_console.exe' --path . --headless scenes/dev/ParityCaseTest.tscn
```

判定遵循方案 G1–G6：拓扑/计数/朝向/选择必须完全一致，位置在容差内；缺基准或未取证标 `UNKNOWN`，不得算 PASS。PASS 后把用例 ID + 日期写入 [../parity-checklist.md](../parity-checklist.md) 对应 M1 行的证据列。

## 变更记录

| 日期 | 变更 |
|------|------|
| 2026-11-11 | 初版：目录/命名/manifest 字段与模板、本地资产布局、用户导出清单、首批 R1/R8/T2/B3 建议、执行命令占位（工装尚未实现） |
| 2026-11-30 | R8 收敛：护栏件放置改为"按段两端道路列线性插值"后，R8_1–R8_4 全部网格逐顶点 0.0000 m；记录复原规则、残余项（`road_lines` +2 cm）与 R8 分析口径（`BUSDRIVER_RAIL_DEBUG`、栏杆模板 dump、逐件刚体拟合） |
