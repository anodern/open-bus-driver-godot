# 道路附属 Sign 生成机制

> 范围：原版 Bus Driver `bus1.mbd` 里**挂在道路下**的 sign 模型（官方编辑器用 "Sign Add" 点击道路
> 创建的那些）以及道路两侧**自动重复生成**的路灯/桥墩行。内容包括数据格式、放置公式、文本板
> overlay、灯贴花、物理与移植现状。
>
> 与 `world-pipeline.md` 的关系：Sign 不是 MBD 的 origin 类型，而是 Road origin 记录的一部分，
> 由 `RoadOriginHandler` 在道路节点下生成，随道路区块一起流式加载。

---

## 1. 两类来源

| 来源 | 存储位置 | 数量（bus1） | 生成方式 |
|------|----------|--------------|----------|
| 地图显式 sign（编辑器 Sign Add 写入） | Road 记录的 `signCount` + 每条 96 B 记录 | 890 条 / 237 条道路有 | 逐条读取 |
| 路侧自动行（路灯、桥墩等） | 每侧 `RoadData.modelNum / modelOffset / modelDistance` | 1015 个路侧有值 → 2332 个实例 | 沿路按固定间距重复生成 |

两者最终都走同一套放置/贴板/碰撞流程（`SignPlacement` + `SignSpawner`），区别只在于
`SignInstance.Data` 是否携带显式记录（文本板内容只在显式记录里有）。

---

## 2. MBD：Road 记录里的 sign 数组

Sign 不是独立 origin。`OriginType.Road`（`0x02`）的记录体在 `brushCount` 之前有一组
`signCount` + `signCount × 96 B`：

| 偏移 | 类型 | 字段 | 含义 |
|------|------|------|------|
| `+0x00` | u32 | `signNum` | `sign.def` 索引（59 条表） |
| `+0x04` | f32 | `offset` | 横向偏移（米，正 = 行进方向右侧） |
| `+0x08` | u32 | `flag` | 板/朝向标志，见 §3 |
| `+0x0C` | f32 | `posCoef` | 沿路段参数，0 = 起点节点，1 = 终点节点 |
| `+0x10` | f32 | `height` | 竖直偏移（米） |
| `+0x14` | f32 | `rotation` | 附加 yaw（度） |
| `+0x18` | 3 × 24 B | 板记录 ×3 | 每块板 3 个 token，见下 |

每块板记录（24 B）：

| 偏移 | 类型 | 含义 | bus1 实测 |
|------|------|------|-----------|
| `+0x00` | u64 token | 高速公路编号盾牌（road_data 类型） | 全为 0（市区地图不用） |
| `+0x08` | u64 token | 城市名（city_data 类型） | 25 种城市 token，如 `cb_district` |
| `+0x10` | u64 token | 第二个城市名（city_data 类型） | 全为 0（数据未用到） |

> token 是 38 进制字符串编码（`Token.GetString`），机场/城市名来自 `base/def/city/*.sii`。
> 文件里三条板记录是交错存放的（板 0 的三个 token、板 1 的三个 token……），语义上等价于
> 「三组平行的 token 数组」；三个数组的类型依次是 road / city / city。

### 2.1 flag 位

实测 `flag` 只出现两个区段的值（890 条记录）：

| 位 | 掩码 | 用途 |
|----|------|------|
| 0–1 | `0x00000003` | 板 1 的箭头编码（0=无、1=左、2=右、3=直行） |
| 2–3 | `0x0000000C` | 板 2 的箭头编码 |
| 4–5 | `0x00000030` | 板 3 的箭头编码 |
| 8–19 | `0x000FFF00` | 方向板编码，每板 4 bit（0=无、1=north、2=east、3=south、4=west）；bus1 未使用 |
| 24 | `0x01000000` | 「保留切线竖直分量」。置位时求 right/朝向保留道路纵坡；未置位时先把切线 Y 清零（绝大多数 sign 未置位；贴地箭头/隧道灯等 decal 类置位） |

例：origin 18 的门架 `flag=0x3F` → 三块板都是「直行」箭头；origin 26 的中型牌
`flag=0x2B` → `0b101011` → 板 1 直行、板 2 右转。

---

## 3. `sign.def` 表

`/def/world/sign.def` 共 59 条 `sign0..sign58`，每行 8 列（按 `|` 分割，缺少 8 段会被原版跳过）：

| # | 列 | 含义 |
|---|----|------|
| 1 | sign type | `-1` = 通用文字板；`0` = 无导航板；`1..3` = 导航板数量 |
| 2 | fall | 可被撞倒（`true/false`）：原版用**物理节点**而不是静态节点生成它，落地行为由物理模拟产生 |
| 3 | short | 近距离物体：原版按 **250 m** 距离剔除 |
| 4 | decal mat | 地面灯贴花材质基名（`lamp1` → `/material/decal/lamp1.mat`） |
| 5 | decal size | 3 个浮点（`15.0-2.0-12.0`） |
| 6 | decal off | 2 个浮点（`0.0-0.0`、`9-0`） |
| 7 | model path | 直接给 PMD 路径（**不经过 `model.def`**） |
| 8 | nocollide | 为 `nocollide` 时原版不加载同名 `.pmc` 碰撞 |

末行 `random_signs` 是 28 个 `sign.def` 索引组成的池（bench/hydrant/post 等街道家具）。
bus1 的路侧自动行只使用 `modelNum ∈ {0,2,3,6,7,8,9,11,12,13}`（路灯与桥墩），
该池在 bus1 的显式/自动行路径中不出现，它是第三类来源「随机街具」的选择池（见 §7.1）。

### 3.1 多板导航模型（带文本板）

只有 6 个模型带导航板和 overlay locator：

| sign | 模型 | 板数 | 备注 |
|------|------|------|------|
| 5 | `/model/sign/traffic/small_road1.pmd` | 1 | 小板 |
| 14 | `/model/sign/traffic/big_road9.pmd` | 3 | 大型门架（横跨 9 车道快速路） |
| 15 | `/model/sign/traffic/big_road9simple.pmd` | 3 | 门架简化版 |
| 17 | `/model/sign/traffic/medium_road2.pmd` | 2 | 中型路侧牌 |
| 21 | `/model/sign/traffic/medium_road3.pmd` | 3 | 中型路侧牌 |
| 22 | `/model/sign/traffic/medium_simple.pmd` | 2 | 中型路侧牌 |

其余 sign 模型把图案烘在模型贴图里（限速牌、单行道牌、箭头地贴、锥桶、护栏等）。

---

## 4. 放置公式

一段道路的曲线是三次 Bezier：

```
P0 = startNode.position
P1 = endNode.position
C1 = P0 + startNode.direction * (L / 3)
C2 = P1 - endNode.direction * (L / 3)
L  = road.tangent（记录里的路段长度，单位米）
```

`posCoef` 直接作为曲线参数 `t`：

```
P(t)   = CubicBezier(P0, P1, C1, C2, t)
T(t)   = normalize(dP/dt)
right  = normalize(cross(T, (0,1,0)))          // 水平横向轴
pos    = P(t) + right * offset + (0, height, 0)
```

> `L` 在运行时由两个节点位置 + 端点方向重新计算（对 Bezier 做 4 段折线弧长近似，
> 覆盖文件里的 tangent 字段）；移植版直接使用记录中的 `road.tangent`（两者对平缓弯道
> 基本一致，误差只影响 `posCoef` 的沿线位置，不影响横向/朝向）。

朝向（**板面 = 模型局部 +Z**；`RotX/RotY` 为绕模型局部轴的旋转）：

```
forward = offset > 0 ? -T : T              // 板面 +Z 对准本侧来车方向
baseYaw = atan2(forward.x, forward.z)
pitch   = flag & 0x01000000 ? asin(-forward.y) : 0
basis   = RotY(baseYaw) * RotX(pitch) * RotY(record.rotation)
```

即 `offset > 0`（行进方向右侧）的牌面朝 `-T`、`offset <= 0`（左侧/中线）的牌面朝 `+T`：
每块牌都正对**本侧车道**的来车方向。

> **记录 rotation 的作用次序（2026-12-09 修正）**：`record.rotation` 是绕**模型局部**上轴
> 的附加 yaw，在坡度 pitch **之前**应用（上式右侧的 `RotY(record.rotation)`）；不能简单加到
> `baseYaw` 上（即 `RotY(baseYaw + rotation) * RotX(pitch)`）。两者的区别只在同时满足
> 「保留坡度（flag 0x01000000）」且 `rotation` 非 0 时出现：贴地箭头/地贴的记录 rotation
> 常常接近 ±180°（用于翻到对向车道），此时旧的合成顺序会让箭头沿道路坡度**反向**倾斜，
> 12 m 长的箭头尖端最多可沉入路面约 1 m（实测 origin 187 的 `city_arrows_straight_m`：
> 坡度 4.6°、rotation −167°，旧垂直分量 −0.080 而正确值 +0.078）。`RotY(rot)` 在局部
> 坐标系先转，再 pitch，可保证模型 XZ 平面始终与路面共面。实现见
> `SignPlacement.ResolveSignOrientation` / `ResolveSignBasis`；`--sign-probe slope` 会打印
> 每个保留坡度实例的坡度、pitch 与板面偏离路面的角度（正确值 0°）。

> 实现：`src/core/world/SignPlacement.cs`（引擎无关，无头探针可直接用）。
> 注意曲线控制点用**节点方向**（3D 单位向量）；`flag & 0x01000000` 未置位时
> 在求 right/朝向之前把切线 Y 清零（只有贴地箭头/隧道灯这类 decal 才保留坡度）。

---

## 5. 文本板（overlay）挂接

带板模型在 PMG 里带若干 locator，locator 的**名称块字符串**是 `sign_overlay` unit 名
（`/unit/hookup/sign_*.sii`），例如 `sign.city1_0`、`sign.arrow_2`。名称由
`<model_type>_<board_index>` 构成：

| model_type | 名称 | 叠加模型 | look 来源 |
|------------|------|----------|-----------|
| 0 | `city1` | `/model/sign/overlay/city.pmd` | 板记录的**城市 token** 在 PMD look 表里查索引 |
| 1 | `city2` | 同上 | 板记录的**第二个城市 token**（bus1 全 0，未使用） |
| 2 | `road` | `/model/sign/overlay/road.pmd` | 板记录的**公路编号 token**（bus1 全 0） |
| 3 | `dir` | `/model/sign/overlay/dir.pmd` | `flag` 位 8+4×board 的 4 bit（none/north/east/south/west） |
| 4 | `arrow` | `/model/sign/overlay/arrow.pmd` | `flag` 位 2×board 的 2 bit（none/left/right/straight） |

基座模型本身的 PMD look 恒为 0（限速牌等模型的多个 look 不会被选中，原版没有选择它们的路径）。

实现要点（`src/core/world/SignOverlay.cs` + `src/world/SignSpawner.cs`）：

- 遍历基础模型 PMG 的全部 locator，读**名称块字符串**（不能用 8 字节 token 名猜；
  `medium_road3` 的 token 顺序是 `l_city0/l_city2/l_city1` 而 unit 名是 `city1_0/1/2`）；
- overlay 对应不存在的板（token=0 / 箭头编码 0）就跳过该板；
- 每块 overlay 是单个 4 顶点 quad，**尺寸已按最终世界尺寸做好**（city 4.05×1.53、
  road 1.44×1.38、dir 2.06×0.76、arrow 1.07×1.01 米），挂到 locator 时只应用
  locator 的 position/rotation/scale，不要再缩放；
- PMG locator 的四元数存储序是 **(w,x,y,z)**，转 Godot 用
  `new Quaternion(q.x, q.y, q.z, q.w)`（Prism 分量 → Godot x,y,z,w）。

bus1 实际用到的 overlay 只有 city1（25 个 look 中 16 种城市被引用）+ arrow（left/right/straight）；
`city2/road/dir` 在数据中没有模型引用，且 `road.pmd` 的 48 个 look 贴图在 `base/` 里整体缺失。

---

## 6. 灯贴花

路灯 sign（`sign0/6/7/8/9/10/11/12/13`，对应 `lamp1..lamp9`）在 `sign.def` 里带：
`decal mat` = `lampN`（→ `/material/decal/lampN.mat`，effect 为 additive decal）、
`decal size` 3 个浮点、`decal off` 2 个浮点。

原版的行为（已按运行时公式复刻到移植版）：

- **位置**：`decalPos = signPos + dir * off2 ± right * off1`，其中 `off1` = 第 6 列第一个
  浮点（横向）、`off2` = 第二个浮点（沿路方向）；`offset <= 0` 取 `+right*off1`，
  `offset > 0` 取 `-right*off1`（单臂灯 `lamp5/6/8/10/12` 的 `off1 = 9`，把光斑从灯杆
  沿横向移到灯头下方的路面，符号随道路侧别自动翻转）。
- **尺寸**：`size` 三元组 =（地面边长 x，投影参数 y，地面边长 z）；移植版按 x × z 生成
  水平 quad。原版对 3D 投影盒还有一层 ×0.5 半径换算，精确系数尚未确认。
- **距离**：200–300 m 之间淡出，>300 m 隐藏；`short` 类的其它 sign 则在 250 m 处剔除。
- **材质**：additive、unlit、贴花纹理；灯贴花纹理是「深灰 RGB 光池」，
  在黑暗路面上只做轻微加色（白天几乎不可见，符合原版观感）。

移植实现：`SignSpawner.AddLampDecal`（水平 quad + `StandardMaterial3D` additive，
应用上述横向偏移；高度抬 2 cm 防 z-fighting）。

---

## 7. 路侧自动行（路灯 / 桥墩）

每条道路的左右两侧各有一组字段（`RoadData`，12+ 字节结构里的三个 u16）：

| 字段 | 单位 | 含义 |
|------|------|------|
| `modelNum` | — | `sign.def` 索引；`0xFFFF` = 该侧没有 |
| `modelOffset` | 厘米 | 距道路中线的横向距离（左正右负取反） |
| `modelDistance` | 厘米 | 重复间距 |

生成规则（`src/core/world/RoadSideSigns.cs`）：

- 从路段中点 `L/2` 开始；
- 向起点方向：`L/2`、`L/2 - d`、`L/2 - 2d`……直到 ≤ 0；
- 向终点方向：`L/2 + d`、`L/2 + 2d`……直到 ≥ L；
- 左侧对象 offset 用原值，右侧取负；
- 道路 flag 位 `0x00100000`（左）/`0x00200000`（右）置位时，整行相位偏移半个间距；
- `posCoef` = 沿线距离 / L，`height = 0`，`rotation = 0`，`flag = 0`。

bus1 统计：1015 / 2432 个路侧有 modelNum（全部是路灯或桥墩），共 2332 个实例。
典型参数：`lamp9`（中央分隔带双臂灯）每 60 m 一个、offset 0；`lamp5` 每 50 m、offset 580 cm；
`pillar03` 每 50 m、offset 0（高架桥下桥墩）。

> 显式 sign 与自动行会同时存在：例如 origin 26 同时有 2 个显式 `lamp9`（offset ±22.8 m）
> 和 1 个自动 `lamp9`（中线中点，60.7 m 路段只放 1 个），以及 4 个显式 `barrel3`
> 和 1 个 `medium_road2` 双板牌。

### 7.1 随机街具（`random_signs` 池）

`sign.def` 末行的 `random_signs` 池是第三类来源：原版对满足条件的**城市道路**随机撒
3–5 个街道家具（bench/board/parkingmeter/post/phone/junk/hydrant…）。触发条件：

```
Road.flag 含 CityRoad (0x00080000)，且不含 NoRandomSign (0x00002000)；
左右人行道 flag 不同时置 0x300 / 0xC00（即两侧都不是"12m+2m 同时"的特殊组合）；
两侧 sidewalk 索引 ≠ 7 且 < 10（铺装人行道材质）。
```

命中后每个道路：数量 = 3 + rand(3)；类型 = 池里随机一项；`posCoef` = 随机 0..1；
侧别随机；横向 offset = 路面半宽 + 路缘 1 m + (1.8 + rand·2) m，并夹在该侧人行道宽度内；
`height` 取对应侧的 `RoadData.height`（cm→m）。生成项没有 MBD 记录，因此不建文本板/贴花，
但走同一放置与物理流程。

**移植实现**：`src/core/world/RoadRandomSigns.cs`（条件判定 + 确定性的小型 LCG，按道路
origin 索引播种，保证每次加载布局一致）。bus1 实测 **16 条道路 / 66 个实例**
（bench、phone、parkingmeter、junk、post、board、hydrant），截图已确认它们正确落在人行道上。
> 原版 offset 公式的具体分量来自节点缓存中的道路宽度字段（未逐字段核实），本移植用
> 路面半宽 + 路缘 + 1.8..3.8 m 近似，落在人行道范围内。

---

## 8. 物理与加载

- **碰撞**：sign.def 的 model 路径换成 `.pmc` 后读取，逐个 box primitive 生成
  `BoxShape3D`；`nocollide` 条目不加载 `.pmc`。没有可用 `.pmc` box 的模型（少数 header-only
  文件）退化为按模型 AABB 生成一个 box 碰撞体。
- **fall**：原版对 `fall=true` 的条目使用**物理节点**（不是静态节点）并在节点上挂碰撞形状，
  倒地是物理模拟的自然结果，没有专门的倒地动画/状态机。移植版对 `fall=true` 且能求出碰撞
  形状的条目生成 `RigidBody3D`（质量按碰撞体积 × 80 估算、低重心、摩擦 0.9），
  车辆可直接把桶/锥/灯撞倒；`BUSDRIVER_SIGN_PHYSICS=0` 可退回静态碰撞做 A/B。
- **出生即睡眠（`BUSDRIVER_SIGN_SLEEP`，默认开）**：`fall` 刚体进入场景树时即置
  `Sleeping = true`，不计算重力/接触力，**保持数据里的初始姿态**，避免出生时与路面轻微
  穿透/悬空/位于高架边缘就自己倒下或掉下去；直到被车辆或其它运动物体碰撞才由引擎唤醒。
  Godot/Jolt 在刚体插入物理空间后的头 1–2 个物理帧可能重置睡眠状态，因此由一个短命
  `SignSleepGuard` 节点在头 8 个物理帧内持续重申睡眠（之后自删）。`BUSDRIVER_SIGN_SLEEP=0`
  可关闭该行为做 A/B。
- **回归场景**：
  - `scenes/dev/SignPhysicsTest.tscn`：origin 26/18 静置稳定性 + 重盒撞桶唤醒；
  - `scenes/dev/SignIdleAudit.tscn`：**全地图**加载（默认只生成道路/sign，`BUSDRIVER_SIGN_AUDIT_FULL=1`
    连 prefab/model/building/mover 一起生成），断言全部 fall 刚体保持睡眠、位置零漂移。
- **short**：原版按 250 m 距离剔除 `short=true` 的 sign；移植版对这类实例的所有
  `MeshInstance3D` 设置 `VisibilityRangeEnd = 250`。
- **归属/卸载**：sign 节点挂在**道路节点**下（`RoadOriginHandler`），因此随道路区块一起
  加载/卸载；模板按「PMD 路径」缓存后用 `Duplicate()` 实例化，道路节点的
  `Position = startNode.position`，sign 的变换在生成时先换算成道路节点的局部坐标。
- **开关**：`WorldChunkManager.SpawnSigns`（默认 true，开发场景可用 `BUSDRIVER_SIGNS=0` A/B）；
  `OriginSpawnContext.SpawnSigns` 透传。缓存清理由 `WorldChunkManager.LoadMapMetadata` 调用
  `SignSpawner.ClearTemplateCache()`。

---

## 9. 已实现 / 已知差异

已实现（headless 回归 + 非 headless 截图验证）：

- 890 条显式 sign：模型、位置/朝向（含 `flag 0x01000000` 的坡度 pitch）、碰撞、
  文本板（city + arrow；dir/road/city2 代码路径也在但 bus1 无数据）全部生成；
- 2332 个路侧自动行：路灯/桥墩模型、位置、碰撞；
- 66 个随机街具（16 条城市道路，见 §7.1）；
- `fall=true` 的条目为动态刚体，出生即睡眠、保持作者姿态，被车辆撞到才唤醒翻倒；
- 全图 idle 审计（`SignIdleAudit`）：2898 个 fall 刚体全部睡眠、150 帧零漂移；关闭 spawn
  sleep 时同一审计会失败（A/B 已对照）；
- 灯贴花 quad（含横向 offset 与 200–300 m 淡出）；
- `short` 条目的 250 m 距离剔除；
- `--sign-probe stats|models|overlay|place|anomalies|roadsides|furniture` 数据探针、
  `--sign-tests` 回归测试；
- 截图验证：origin 18 门架（3 块中文城市板 + 直行箭头，横跨路面、正对来车）、
  origin 26（2 板中型牌「老城区↓ / 中央商务区↘」、4 个可撞倒桶、中央灯杆）、
  路侧路灯行/灯下光斑、随机街具（长椅/电话亭）。

尚未实现 / 与原版差异：

1. **倒地物理参数**：质量（碰撞体积 × 80）、低重心与阻尼是移植的近似值；原版物理节点的
   200.0 参数语义未确认。被撞后翻倒方向/幅度可能与原版略有差异。
2. **睡眠唤醒的边界**：出生后前 8 个物理帧由一个短命 guard 强制保持睡眠；若车辆恰好在这个
   窗口内撞到刚生成的 sign，撞击响应会延迟到窗口结束（约 0.13 s，实际几乎不可见）。睡眠体
   也可能被其它已经运动起来的 sign/车辆连锁唤醒，这是预期行为。
3. **随机街具布局**：数量/类型/位置分布按原版规则复刻，但 PRNG 序列与原版不同
   （原版种子来源未确认），因此具体摆放位置是"同分布不同样本"；offset 用路面半宽近似。
4. **限速牌多 look**：`sign40/41` 的模型有多个 look（35/45/65、50/70/110），但原版基座模型
   恒用 look 0（没有多 look 选择路径），因此不算缺口；bus1 也没有显式使用这两个 sign。
5. **灯贴花投影盒**：尺寸三元组的中间分量（投影参数）与 ×0.5 半径换算的精确系数尚未确认；
   当前按地面 quad 近似。
6. **`dir` / `road` / `city2` overlay**：代码路径已支持，但数据里没有模型引用
   （road.pmd 的 48 个 look 贴图整体缺失），未做纹理兜底。
7. **曲线长度 L**：原版运行时用 4 段折线近似 Bezier 弧长重算；移植版用记录里的
   `road.tangent`（平缓弯道差异很小）。

---

## 10. 调试与回归

```powershell
# 数据统计/逐条 dump/模型 & overlay 结构/放置结果/坡度朝向/异常记录/路侧行/随机街具
dotnet run --project tools/BusDriver.Smoke -- --sign-probe stats
dotnet run --project tools/BusDriver.Smoke -- --sign-probe 18
dotnet run --project tools/BusDriver.Smoke -- --sign-probe overlay
dotnet run --project tools/BusDriver.Smoke -- --sign-probe place
dotnet run --project tools/BusDriver.Smoke -- --sign-probe slope
dotnet run --project tools/BusDriver.Smoke -- --sign-probe roadsides
dotnet run --project tools/BusDriver.Smoke -- --sign-probe furniture

# 回归（含在默认 headless smoke 里）
dotnet run --project tools/BusDriver.Smoke -- --sign-tests

# 物理回归：静置稳定性 + 撞击翻倒（无头）
& 'D:\Application\Godot_v4.8-beta1_mono_win64\Godot_v4.8-beta1_mono_win64_console.exe' --path . --headless scenes/dev/SignPhysicsTest.tscn

# 全图 idle 审计：所有 fall 刚体必须保持睡眠、零漂移（无头；约 1–2 分钟）
& 'D:\Application\Godot_v4.8-beta1_mono_win64\Godot_v4.8-beta1_mono_win64_console.exe' --path . --headless scenes/dev/SignIdleAudit.tscn

# 关闭出生睡眠做 A/B（预期：审计 FAIL、刚体自己倒/掉）
$env:BUSDRIVER_SIGN_SLEEP='0'
& 'D:\Application\Godot_v4.8-beta1_mono_win64\Godot_v4.8-beta1_mono_win64_console.exe' --path . --headless scenes/dev/SignIdleAudit.tscn

# 截图验证（非 headless；BUSDRIVER_SIGNS=0 / BUSDRIVER_SIGN_PHYSICS=0 用于 A/B 对照）
$env:BUS_DRIVER_DEBUG_CAMERA_POS='-240,32,-193'
$env:BUS_DRIVER_DEBUG_CAMERA_TARGET='-301,34,-205'
$env:BUS_DRIVER_DEBUG_CAPTURE="$env:TEMP\sign-verify-18b.png"
& 'D:\Application\Godot_v4.8-beta1_mono_win64\Godot_v4.8-beta1_mono_win64_console.exe' --path . --resolution 1600x900 scenes/dev/WorldLoadTest.tscn
```

截图参考位置（bus1）：

| 对象 | 相机位置 | 目标 |
|------|----------|------|
| origin 18 门架（正面） | `(-268,31,-199)` | `(-301,33,-205)` |
| origin 26 中型牌（正面） | `(-430,31,-215)` | `(-407,32,-206)` |
| origin 26 路段（桶/灯/牌全景） | `(-445,42,-255)` | `(-415,26,-240)` |
| origin 18 自动灯（近景） | `(-318,34,-202)` | `(-323,28,-209)` |
| 随机街具（origin 178 长椅/电话亭） | `(1111,8,-1136)` | `(1116,5,-1150)` |
