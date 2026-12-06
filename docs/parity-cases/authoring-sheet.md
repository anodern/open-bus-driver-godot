# 原版最小图导出清单（P0 / 2026-11-29）

> 用途：给原版对照（Phase 1.5）准备**结构真值**。方案与判定规则见 [../original-map-parity-plan.md](../original-map-parity-plan.md)，manifest 字段见 [README.md](README.md)。
>
> 2026-11-29 用户确认：原版编辑器可新建 Road / Building / Prefab；**不使用** `base/map` 里的遗留小图，全部按本清单新建；噪声表另走运行时内存 dump（`recon/noisedump/dump-noise-table.ps1`，本地工具，不入库）。
>
> 只做 P0 四项。P0 跑通并验证工具链后，再按 §5 细化 P1。**每建完一张图先不要截图，把 `.mbd` 放进 `recon/parity/cases/<ID>/map/` 告诉我**——我先解析字节核对 flag/护栏/quad/seed 等字段是否真是你要的值，确认后再截图，避免白拍。
>
> **2026-11-29 修订（证据方式）**：截图不作为判定依据（人工看图不可靠）。原版是 D3D9 着色器路径（实测 `SetFVF`/`SetTransform` 均为 0 次、5 流顶点声明、WRITEONLY 动态 VB），改为用本地 `d3d9.dll` 代理在运行时抓**一帧的绘制数据**（顶点/索引/VS 常量/声明），与我们的几何 dump 做数值对比；截图只留 1 张/例做最终人工 sanity，不进判定。工具与已验证事实见 `recon/d3d9proxy/README.md`（本地，不入库）。

## 0. 通用约定

- 一例一图，命名 `parity_<id>.mbd`（如 `parity_R8.mbd`）；不要把多个用例塞进一张图。
- 地面 `y = 0`，道路平放；单段 60–150 m 直线；除用例要求外**不要**放 sign / 植被 / Model / BusStop / 其它道具。
- 保存前设置 **Run Map 起点**（写进 40 B 尾块）；保存后不要再改文件。
- **每张图跑一次捕获**（见 §6）：把 `d3d9.dll` 代理放进 `bin\win_x86`，进图后按 **F8**（焦点不在游戏时，在游戏目录创建 `d3d9cap.trigger` 空文件），得到 `d3d9cap_<pid>_<tick>.bin` 和同名 `.bin.dbg`。**捕获后必须检查 `.dbg` 最后一行 `S ... missdraws=0 zeros=0`**（非 0 表示该帧有 draw 的顶点缓冲没找到、顶点被写成 0，该捕获不可用，重抓）。旧代理的 `miss` 在 `.dbg` 每行也有 `miss=`/`oor=`；2026-11-30 起代理不再在 `Reset` 清空资源表、并在 miss 时直接 Lock 流里的 VB，但仍以 footer `missdraws=0` 为准。退出后**删除代理**。
- 截图只留 1 张/例做人工 sanity（编辑器俯视即可，记下 HUD 的 V7：`cameraY = V7×10250−250`），**不进判定**。
- 分辨率、太阳/天空/时间尽量固定并记录；捕获不依赖光照。
- 文件放 `recon/parity/cases/<ID>/`：`map/`、`capture/`（可选 `original/` 放那张 sanity 截图）。原版 `.mbd`/捕获/截图 **不入库**（`recon/` 已 gitignore）。

## 1. T2 噪声 A/B（3 张图，最重要）

**要解决**：噪声表的八度常量与值域、是单向抬升还是上下抖动、从第几行开始施加、列 0/末列是否施加。这是目前和原版观感差距最大的一处。

**建图**

1. `New Map`，放 1 段直路，约 150 m，方向随意；保留两侧地形（默认就有）。
2. 道路属性里把**左、右噪声都设为 100%** → 保存 `parity_T2_100.mbd`。
3. 只改噪声：左右都设 **50%** → 保存 `parity_T2_50.mbd`。
4. 再只改噪声：左右都设 **00%** → 保存 `parity_T2_00.mbd`。
5. 三次保存之间**不要移动节点、不要改宽度/人行道/地形参数**；三张图应只差 flag 低 4 位。
6. Run Map 起点放在路一端、路中心线上。

**截图/捕获**：每张图跑一次捕获（F8 或 trigger 文件），得到 `d3d9cap_*.bin`；同一图可再截 1 张编辑器俯视做 sanity。捕获里只有该图几何，逐站/逐行数值由我方解析。

**我方预期字节**：`flag & 0x0F` 分别为 `0x00`（100/100）、`0x05`（50/50）、`0x0A`（00/00）。若编辑器只有**一个**“噪声”总开关而分不了左右，先按单侧设置并在 manifest 记下实际值。

## 2. R8 护栏链（1 张图）

**要解决**：`start / center / end` 角色是跨段分配的（不是每段独立），断链、T 口收尾规则目前只有“从生成结果反推”的证据。

**建图**

1. 4 段相连道路，直线或缓弯，总长约 100 m（每段 15–40 m 即可，注意 15 m/5 m 步长）。
2. 第 1–3 段：**左右两侧都选同一个护栏模型**（例如 `bus1` 常用的 22），横向 offset 0；第 4 段：左右都**不选**护栏。
3. 在第 2 段中部接一条支路（形成 T 口），支路两侧也不放护栏。
4. Run Map 起点放在第 1 段一端。

**捕获**：F8 抓一帧；护栏段数/角色/断链收尾由捕获里的实例几何判定，俯视截图只做 sanity。

## 3. B3 legacy 复合建筑排（2 张图）

**要解决**：`baseN/topN/accN` 的选型与整块刚体放置、piece 数与尾段规则、`No Acc`（flag bit0）的语义。

**建图**

1. 用建筑边工具画一条直线建筑边，放 **4 栋**，首尾相接，长度依次 **20 / 40 / 60 / 80 m**。
2. 四栋都用同一种 **First model**：选一栋 legacy 复合楼（`base/top/acc` 三组都有、`bus1` 里纽约街区那种），不要用 `start/center/end` 连续楼。
3. 保存 `parity_B3.mbd`。
4. 复制这张图，把四栋的 **`No Acc`（不生成附件）** 勾上，保存 `parity_B3_noacc.mbd`。
5. Run Map 起点放在这一排的排头、面向建筑。

**捕获**：两张图各抓一帧；piece 数/间距/选型/No Acc 由捕获几何判定，俯视截图只做 sanity。

## 4. R5/T3 道路过渡（1 张图）

**要解决**：不同宽度道路相接时的 16/8/4 列过渡、`roadOffset` 后向插值、路缘/人行道/地形基点是否同步。

**建图**

1. 两段相连直路，各约 60 m。
2. 第二段换**不同的 road look**（明显更宽或更窄，例如单车道 ↔ 四车道）。
3. 两段都把 **offset 设为 1.0 m**（若编辑器有该字段）；过渡宽度保留默认。
4. Run Map 起点放在第一段远端。

**捕获**：抓一帧；过渡列数/混合因子直接由逐列顶点差判定，截图只做 sanity。

## 5. P1 预告（P0 验证后再细化，不必现在做）

| 用例 | 最小图内容 | 目的 |
|------|-----------|------|
| R2 | 90° 弯 + S 弯各一段 | 贝塞尔切线/N=ceil(tangent/15) |
| R3 | 一段 < 7.5 m 的极短路 | N=0 时不生成网格 |
| R4 | 一段勾 `Half step` 的路 | 5 m 步长 |
| R6 | 一条 terrain-only 路（无路面），quad 分别设 4/12/16 | 段长与宽度 |
| R7 | 一条 CityRoad 接一条普通路 | 宽人行道/路缘截面/接缝 |
| R9 | 大半径急弯 + 小半径急弯 | 中心线/标线采样 |
| T1 | 一段 `terrType` 不同、`coef` 取 0.5 和 2 的路 | 横断面行高 = height×coef |
| T4 | 一条路接一个 4 节点 Prefab（一边与路端点重合） | 前向过渡列 N=Prefab 剖面 |
| T5 | 同一 Prefab 换 `nodeIndex`（0 与非 0） | PDD 槽位轮转与条带 slerp |
| B1 | 一种 `start/center/end` 连续楼，3 段 | 弯曲贴合与端头 cap |
| B2 | 一种只有 `center` 的连续楼 | 平铺/拉伸/tail |
| B4 | 两栋相邻合并 + 一栋隔开（`distance=2`） | 链合并边界 |
| B7 | B3 的 `No Acc` 版加一段朝向相反的边 | 附件消失但朝向不翻 |
| B6 | 不新建：用 B3 图的副本做单字段字节补丁（`seed`/`float1`/`adds`） | 未消费字段是否影响选型 |

## 6. 文件与命名

```
recon/parity/cases/T2_100/map/parity_T2_100.mbd
recon/parity/cases/T2_100/capture/d3d9cap_<pid>_<tick>.bin
recon/parity/cases/T2_100/original/T2_100-top-1.png   # 可选，人工 sanity
```

捕获文件命名 `capture/d3d9cap_*.bin`；同一用例可重抓一帧确认稳定（几何应逐位一致）。

## 7. 之后的自动步骤（我方）

1. 解析 `.mbd`：记录 flag/railNum/railOffset/terrQuad/terrType/coef/seed/float1/adds 等真实值，回你一份“字段核对单”；不符就先修图，不捕获。`recon/mapprobe` 的 `file:<mbd>` 会打印道路两侧、Building 的 `models[]`/`adds[]` 与四个节点坐标；`pmd:<vfs路径>` 打印 PMD 各组（名称/顶点数/AABB），`pmdjson:<vfs路径>,<out>` 导出组顶点供逐件拟合；`flagpatch:<in>,<out>,<bits>` 做单字段字节补丁（只改 origin 的 `flag |= bits`，其余字节原样，用于编辑器改不到的 A/B，例如 `No Acc` bit0）。
2. 生成 `recon/parity/cases/<ID>.json` manifest（含 sha256、期望判据），入库。
3. 建 `ParityCaseTest.tscn` + manifest 加载 + VFS 叠加 + **我方几何 dump**（世界坐标顶点/索引/逐站截面）。
4. 对照器：`parse_cap.py` 解析原版捕获，和我方 dump 做最近点距离/bbox/计数对比，输出 `diff.md`；差异按“拓扑/计数 → 位置/形状 → 朝向/选型 → 表现”分级。`PARITY_ALL_DRAWS=1` 时不做“draw 是否属于地图”的过滤（我方几何整体偏差较大时用，避免把整批 draw 当成道具丢掉）。
5. 差异定位（护栏/Building 已走通的经验，后续弯道路段同样适用）：**先把两边顶点索引对齐**——原版静态世界几何在世界空间、且生成顺序与我们一致，所以捕获 draw 内的顶点顺序就是模板顺序。用 `analyze_rails.py`（索引对齐打分 + 逐顶点剖面）、`rail_profile.py`（按模板截面聚合偏差）、`piece_detect.py` / `rail_frames.py`（逐件拟合，判断是刚体还是逐点形变）、`rail_models.py`（候选放置模型对拍）即可把“差几厘米”落到具体规则；Building 用 `b3_select.py`（按候选组逐个打分，反推原版选了哪一组）与 `b3_predict.py`（整排预测对拍）。调试开关：`BUSDRIVER_RAIL_DEBUG=1` 让 `RoadMeshGenerator` 打印每件的 role/scale/模板长/两端道路列/偏移；`BUSDRIVER_PARITY_RAIL_TEMPLATES=<json>` 让 `ParityCaseScene` 直接导出 `railing.def` 的全部模板局部网格（不需要地图）。

## 8. 变更记录

| 日期 | 变更 |
|------|------|
| 2026-11-29 | 初版：用户确认可新建 Road/Building/Prefab、不使用遗留小图、噪声表走运行时 dump；定 P0 四项（T2/R8/B3/R5-T3）建图步骤、截图规范、“先解析后截图”流程与 P1 预告。 |
| 2026-11-29 | 证据方式改为 d3d9 代理单帧捕获（世界坐标顶点/索引/声明/VS 常量）；每例改为“建图 → 抓一帧 → 交付 capture”，截图降为 1 张 sanity；新增 `capture/` 目录约定与捕获稳定性检查。 |
| 2026-11-30 | 补 §7.5 差异定位方法（索引对齐 + 逐件刚体/列插值模型对拍）与两个调试开关（`BUSDRIVER_RAIL_DEBUG`、`BUSDRIVER_PARITY_RAIL_TEMPLATES`）；R8 用该方法确认护栏放置规则并收敛到 0.0000 m。 |
| 2026-11-30 | 捕获质量判据改为 `.dbg` 末尾 `S ... missdraws=0 zeros=0`（B3_noacc/R5 因代理丢 VB 出现全 0 顶点，需重抓）；§7 增加 `PARITY_ALL_DRAWS`、`mapprobe` 的 `file:`/`pmd:`/`pmdjson:` 与 Building 逐组反推脚本。 |

