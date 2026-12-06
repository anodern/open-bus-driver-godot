# 地图编辑器实施记录（E1–E7）

> 日期：2026-11-04。状态：**已实现并验证**（E1 MBD 保真 / E2-lite core 文档模型 / E3 编辑器闭环 + `edit` 控制台入口 / E4a 俯视相机 + 官方 DDS 节点 pin + 底部 HUD / E4b 默认 bus1 + 视距流式 / E5 Model 属性窗口 + 通用 schema 框架 / E6 Road·Prefab·Signs 三种属性窗口 + core Road/Prefab/Sign 编辑 API / E7 BusStop·Mover·MissionModel·City·Building 五种属性窗口 + core 五类编辑 API）。
> 对应设计：[map-editor-development-plan.md](map-editor-development-plan.md)（Phase 7.3 / M6）；相关原版取证：`recon/map-editor-notes/`（不入库）。
> 本文只记录**实际实现的功能、命令、测试结果与已知限制**，不把未完成项写成已完成。

## 1. 本轮交付概览

| 批次 | 内容 | 状态 |
|---|---|---|
| E1 | MBD 40 B 尾块读写保真、原子保存、往返测试 | ✅ 完成 |
| E2-lite | 引擎无关文档模型（句柄/索引重映射/校验/Undo/起点/相机 V7/原子保存） | ✅ 完成 |
| E3 | Godot 编辑器场景（打开/拾取/移动/改起点/改相机/撤销/保存/重载）+ `edit` 控制台入口 + 扩展 `editor` 命令 | ✅ 完成 |
| E4a | 原版风格俯视相机（RMB 平移 / 滚轮=PgUp/PgDn=V7 缩放，不可旋转）、官方 `ico_node_*` DDS 节点 pin、底部 HUD 栏 | ✅ 完成 |
| E4b | 默认地图 **bus1**、默认**视距流式加载**（画面外不加载）、pin 按半径过滤、mover 跨区块整条加载验证 | ✅ 完成 |
| E5 | **Model 属性窗口**：浮动嵌入式 `Window` + 通用 schema 行框架（Position/Rotation/Scale/Model/Type/Depth + OK/Use as Default/Cancel），`P` 打开、应用后视图同步、Undo；core `TryReadModel/ApplyModelEdit` | ✅ 完成 |
| E6 | **Road / Prefab / Signs 三种属性窗口**：`PropertyWindow` 扩展 checkbox/radio/左右分栏/列表/自定义按钮；`RoadPropertyEditor`（Road Edge Properties）、`PrefabPropertyEditor`、`SignPropertyEditor`（Signs Properties，由 Road 窗口 `Edit Signs` 打开）；core `TryReadRoad/ApplyRoadEdit`、`TryReadPrefab/ApplyPrefabEdit`、`TryReadSigns/ApplySignListEdit`；OK/Close 即时应用 + Undo | ✅ 完成（已知 TODO 见 §6.3） |
| E7 | **BusStop / Mover / MissionModel / City / Building 五种属性窗口**：`BusStopPropertyEditor`（Misc Item Properties）、`MoverPropertyEditor`、`MissionModelPropertyEditor`、`CityPropertyEditor`、`BuildingPropertyEditor`（Buildings Edge Properties）；core 五类快照/编辑 API（含 `Origin.distance`）、`CityDefLoader`/`MissionRefIndex`/`BuildingDefLoader.Schemes`；OK 即时应用 + Undo、SessionDefault | ✅ 完成（已知偏差见 §6.13） |
| V7 反查 | 尾块第 7 个 float 语义 | ✅ 已解：`cameraY = V7×10250 − 250` |
| pin 反查 | 节点 pin 图标/颜色官方映射 | ✅ 已解：颜色来自 DDS 像素（见 §2.1） |

## 2. V7 反查结论（2026-10-29）

- **V7 = 原版编辑器俯视相机 `top_camera` 的高度/缩放参数**（`top_camera+0x58`，float，默认 `0.05f`）。
- **公式（observed）**：`cameraY = V7 × 10250.0 − 250.0`，即 `V7 = (cameraY + 250) / 10250`。
  - 重算函数 `0x501FD0`（`fld [esi+0x58]; fmul 0x6AB488; fsub 0x6AB480; fstp [esi+0x24]`）；常量 `.rdata 0x6AB488 = 10250.0`、`0x6AB480 = 250.0`。
  - 15/15 个 `.mbd` 复算误差 0；A/B：`test-default` 0.0496→258.4、`test-move-camera` 0.0408→168.2、`test-move-start` 不变。
  - 相机不能旋转：X/Z 来自 `set_position`，Y 恒由 V7 重算；V7 由滚轮（±0.0002）与 PgUp/PgDn（±0.16/s）调整，上限 1.0（下限未取证，项目暂取 0）。
- 写尾块：`0x491A60`（序列 `0x491C74–0x491CA2`），起点在 `0x4EA510`（`0x4EA63A` 写 12 B）；保存成功后**无条件**重写尾块。
- 读侧：载入器 `0x4EA680` 强制读 12 B 起点（EOF 即加载失败）；编辑器入口 `0x4914C0` 读 12 B 口令 memcmp，不匹配**静默跳过**相机恢复（不报错）；载入器不校验口令。
- 风险（inferred，不照抄）：原版 free_camera 模式打开可能越界写 `top_camera+0x58`；移植版统一按 top_camera 语义写。
- 详细证据：`recon/map-editor-notes/v7-recon-2026-10-29.md`（不入库）。

## 2.1 E4a：俯视相机 / 官方 DDS pin / 底部 HUD（2026-10-29）

**相机（按用户提供的原版截图与反汇编）**

- 固定 **top_camera**：`rotation=(-90°,0,0)`，不旋转；相机 XZ 由尾块 camera 恢复，Y 恒等于 `V7×10250−250`。
- **按住鼠标右键拖动 = 平移视角位置（XZ，grab 语义）**；**滚轮 / PgUp / PgDn = 调整 V7**（clamp 0..1，滚轮 ±0.0002/档，PgUp/PgDn ±0.16/s）。
- 保存时由 `MbdDocument.SetEditorCamera` 写相机 XZ+Y 并按公式派生 V7；尊重 `ConsoleInputLock`。

**节点 pin（官方映射，颜色来自 DDS 像素，代码不 tint）**

| 类别（判据） | 材质/纹理 | 视觉 |
|---|---|---|
| origin 节点（MBD 节点 `flag` bit0=1） | `ico_node_in` | 红 246,3,43 |
| 普通节点（bit0=0） | `ico_node_all` | 绿 3,246,36 |
| origin 且 NoTraffic 路 | `ico_node_in_nt` | 红+白 X |
| sign 点 | `ico_node_sign` | 蓝 109,128,237 |
| cut plane 点 | `ico_node_cut` | 黄 255,242,0 |
| BusStop(0x0E) | `ico_node_start`（名字误导） | 橙 227,178,98 |
| Mission point(0x05) | `ico_node_mission` | 蓝方块 86,120,255 |
| 其它 item 类型 | `ico_node_item` | 紫 220,110,237 |
| 悬停/选中 | `ico_node_sel` | 黄星芒 232,246,3 |

- 尺寸/朝向：**固定 12×12 屏幕像素**、轴对齐屏幕 billboard、无旋转/无距离缩放（原版 `push 0xC,0xC`、半宽 6.0 @`0x6AB250`）。实现用 MultiMesh 按纹理分批（支持 2 万+ pin），12px 用 `worldSize=12×2·h·tan(fov/2)/vh` 解析换算；距离裁剪 `BUSDRIVER_EDITOR_PIN_RADIUS`。
- 拾取：屏幕空间最近 pin（tie 时 origin 优先）；E3 的 collider/AABB 后备保留。
- 官方绘制顺序：geometry → item → sign → cut plane → 标签。当前实现**未做** item 层紫色 `ico_node_item`、`ico_height_sel` 与世界 `startpos` 信号模型，也**没有**“当前物件类型为 BusStop 时只画车站 pin”的过滤（HUD 的 `Current Item Type` 只是选中 origin 的类型名）；完整证据见 `recon/map-editor-notes/pin-icons-2026-10-29.md`（不入库）。

**底部 HUD（`editorhud.esc` 布局，1024×768 基准，84 px 深蓝半透明）**

- 左列 `Save Map` / `Load Map` / `New Map`；第二列 `Run Map` / `Build Map` / `Set Defaults`；第三列 `Settings` / `Help` / `Quit`；中间 `[ x , z ]` + status；右侧 `Grid` / `Current Item Type` / `Current Edit Mode` + 值。
- 已接线：Save、Quit、Help（占位面板）、Set Defaults；其余打印 placeholder。文案暂用英文原件（中文/皮肤 E5）。

## 2.2 E4b：默认 bus1 / 视距流式 / mover 整条加载（2026-10-29）

**默认值**

- 默认地图 = **`bus1`**（`BUSDRIVER_EDITOR_MAP` 可覆盖）。
- 默认**流式加载**：`BUSDRIVER_EDITOR_LOAD_ALL=1` 才全图；`BUSDRIVER_EDITOR_LOAD_ALL=0/未设` 都是流式。

**视距驱动的流式半径**（`MapEditorController.UpdateStreamingRadius`）

- 俯视相机高度 `h = CameraHeight`（即 `V7×10250−250`），垂直 FOV/aspect 计算可见地面半径：
  `viewR = √((h·tan(fov/2))² + (h·tan(fov/2)·aspect)²)`。
- `LoadRadius = clamp(viewR×1.15, 256, 4096)`，`UnloadRadius = LoadRadius×1.6`，写回 `WorldChunkManager.LoadRadius/UnloadRadius` 并 `UpdateStreaming(camera XZ)`；相机平移或 V7 变化时重算（半径未变时交给 manager 自身 `_Process`，不重复空转）。
- 效果（实测 bus1）：初始 `chunks=4/485`、`loadR=256`、`viewR=47`、`pins=335/24162`；画面外 chunk 不加载。

**pin 过滤**

- `EditorPins.RefreshPins` 只按相机 XZ + `LoadRadius` 构建 pin（选中 pin 用 `EnsurePin` 强制保留）；相机位移 >50 m 或半径变化 >20% 时重建；`BUSDRIVER_EDITOR_PIN_RADIUS` 可覆盖过滤半径。
- HUD 增加 `chunks=loaded/total`、`loadR=`、`viewR=`、`pins=` 与纹理分类计数（in/all/sign/cut/stop）。

**mover 整条加载（复用既有 WorldChunkIndex 多区块机制）**

- 编辑器保持 `SpawnMovers=true` 且流式（不 `SpawnAllChunksOnReady`）；`WorldChunkIndex` 沿 mover 航线每 64 m 把该 origin 登记到所有经过区块，`MultiChunkOrigins` 引用计数保证"任一宿主区块加载→整条生成一次；最后一个卸载→释放"。
- 自检实测（bus1 mover 4700，span 3123 m）：A 端实例 **1** → 移到 B 端（A 已卸载）仍 **1** → 远离整条航线 **0** → 回 A 端 **1**；`totalMovers` 最多 1。
- 新增控制器 API：`StreamToAsync`、`WaitForStreamingSettledAsync`、`CountSpawnedMoverInstances`（供自检/诊断）。

## 2.3 E5：Model 属性窗口（2026-10-31）

**UI 形态决定**：**浮动嵌入式 `Window`**（`GuiEmbedSubwindows=true`，原版"模型设置"风格），不是右侧边栏。

- 理由：原版即窗口式；3D 视口 + 底部 HUD 已占满屏幕；各类型字段差异大，用**同一窗口框架 + 按类型切换的 schema 行**能保证所有类型 UI 风格统一（同一标题栏/行布局/`OK`·`Use as Default`·`Cancel` 按钮），后续类型只加字段构建器；侧栏留作以后 Settings 的可选形态。
- 通用框架 `PropertyWindow`：`AddTripleRow`（3×float，5 位小数）/`AddComboRow`/`AddTextRow`、内容自适应、对话框内 `Esc`/`X` 等同 Cancel；非 Model 选择显示占位行（同一框架）。
- 打开：`P` 进入**详情模式**（HUD `Current Edit Mode` 显示 `Detail`），随后**单击任意点/pin** 即选中并打开该点详情页（打开后自动退出模式）；普通模式下双击 Model pin 也可直接打开；选择切换时刷新字段；`Esc` 先关窗口、再退出详情模式。
- 按钮与选中反馈（2026-11-01）：`OK` 是唯一 primary 按钮（填充主色背景 + 白字 + 略大字号/内边距），`Use as Default`/`Cancel` 保持默认扁平样式；`SelectionOverlay` 只保留 AABB 线框，**移除选中点额外叠加的黄色球体**（点的选中态由官方 `ico_node_sel` pin 表达）。

**Model 字段（用户提供原版截图 + MBD/def 语义核对）**

| 行 | 绑定 | 说明 |
|---|---|---|
| Position | Model.nodeIndex 指向的节点 position | 5 位小数 |
| Rotation | `Model.rotation` | **度**（`MbdModelSpawner` 直接当 RotationDegrees），不归一化（可 −423） |
| Scale | `Model.scale` | — |
| Model | `model.def` 条目（`ModelDefLoader`，显示 PmdPath，值=modelNum） | 空槽不列出/缺失槽标 `(missing) model N` |
| Type | 当前 PMD 的 look 名（`PmdFile.looks[i].Text`，值=matNum） | 加载失败回退 `default (0)`；test-default 的 plaza PMD 只有 1 look |
| Depth | `Model.distance`（0..3） | 显示 `Default (0)`/1/2/3（名称映射未取证，不臆造） |

- 按钮：`OK` → core `MbdDocument.ApplyModelEdit`（自动 Undo/dirty）→ 已生成 Node3D 的 position/RotationDegrees/Scale 与 pin 立即同步；`Cancel`/`Esc`/`X` 不改文档；`Use as Default` 存会话内 `EditorPropertyDefaults.Model` 并状态提示。
- core API：`MbdDocument.TryReadModel(uint/OriginHandle, out ModelSnapshot)`、`ApplyModelEdit(...)`；`src/core/editor/ModelEdit.cs`（快照/编辑 DTO）。校验：NaN/Inf 拒绝、ModelNum 越界（>= `ModelDefLoader.Count`）拒绝、distance>3 仅告警；无变化不产生 Undo。
- 补充：`ModelDefLoader` 在 VFS 未挂 base 时现返回 0 条（不再抛 FileNotFoundException），便于无 base 的属性编辑回归。

**OK 即时生效（2026-10-31 补丁，用户要求"确定后直接生效、不要额外重载"）**

- `MapEditorController.ApplyModelProperties` 统一 Apply：先读 `ModelSnapshot`，再按变化分派：
  - transform 变化 → 同步已生成 Node3D 的 position/RotationDegrees/scale + 选择框/pin；
  - **modelNum / matNum 变化 → 原地重建该 origin 的模型节点**：用新字段 `MbdModelSpawner.Spawn` 预构建候选（失败则保留旧节点、文档不动）→ `ApplyModelEdit` → 同父节点替换子节点（`RemoveChild` + `Free`，避免同名冲突）→ 更新 `_spawnedNodes`、写回 transform、刷新选择框/pin；**全程不调用 `ReloadMap`/整图重载**；
  - `distance` 变化无运行时表现（当前不消费），只标 dirty；未加载（流式范围外）origin 只改文档、不重载，下次加载自然生效。
- Undo/Redo：`_spawnedModelKeys` 基线 + `RefreshAfterHistoryChange` 检测 modelNum/matNum 差异 → 同样原地重建；窗口打开时字段刷新。
- 失败路径：modelNum 非法 / `model.def` 或 PMD 不可加载 / Apply 异常 → 保留旧节点、文档不被本次 Apply 修改、状态提示，不留空节点/悬空映射。

## 2.4 E6：Road / Prefab / Signs 三种属性窗口（2026-11-04）

**共用框架扩展**（`PropertyWindow`，与 E5 同一窗口/按钮/`Esc` 语义）：新增 `SetButtons`/`AddActionButton`（自定义按钮栏，如 `Reset Stamps`/`Edit Signs`/`Close`）、`AddCheckRow`/`AddCheckGrid(flags)`（复选组 ↔ flag 位）、`AddRadioRow`（`ButtonGroup` 互斥单选，如 Noise/Transition/Sidewalk/Board/Direction/Arrow）、`AddNumberRow`、`AddColumns(titles...)`（左右分栏）、`AddListPane`（Signs 列表 + Add/Remove）。`IOriginPropertyPage` 统一四类页面接口（`OpenForSelection/RefreshForSelection/Apply/UseAsDefault/Cancel/Window/OriginIndex`），`MapEditorController.OpenPropertyEditor` 按 origin 类型派发（Road→Road、Prefab→Prefab、Model/其它→Model），成功打开即退出 `DetailMode`。

**Road Edge Properties**（`RoadPropertyEditor`；core `TryReadRoad/ApplyRoadEdit`，字段来自 `Road`/`RoadData`）

- 顶部：Road type（`road.def` look 名，值 roadNum）、Road shader（road.def material 路径，值 matNum）、Center shader（terrain.def material，值 centerNum；recon：原版仅在 road look `+0x10 f32≠0` 时可编辑，暂未做门控）、Distance type（Near/Medium/Far=1/2/3，byte）。
- 类型单选：Road=清 `0x90000`、City road=`0x080000`、Terrain=`0x010000`。
- 全局复选（`AddCheckGrid` 顺序↔flag 位）：Half road step `0x01000000`（原版另有 item+0x3B bit0 双存储，repo 只写 flag）、No speed signs `0x04000000`、Show in ui map `0x02000000`（**反相：勾选=清位**）、No Traffic `0x00400000`、No Boundary `0x08000000`、No random sign `0x00002000`、Cracks `0x00004000`。
- Left/Right 左右分栏（`dataLeft`/`dataRight`，同名 12 行）：Road height offset（u32；recon：原版以米输入 ×100 存厘米）、Shift models（左 `0x200000`/右 `0x100000`）、Model dist（u16，内部 0.01 m）、Model offset（i16，0.01 m）、Model（model.def 下拉，modelNum）、Invert railing（左 `0x040000`/右 `0x020000`）、Railing offset（i16，0.01 m）、Railing（railing.def）、Terrain shader（terrain.def material，terrMatNum）、Quad Count（u16；**右列 >64 钳 64**）、Profile coef（f32）、Terrain profile（terrain.def profile_name，terrType）、Vegetation（vegetation scheme，tree）、Sidewalk（road.def sidewalk 材质，0xFFFF 置灰）、Noise power 0/50/100%、Transition 4/8/16、Sidewalk size 0/2/8/12 m（双位编码按 recon 消费端语义；未编辑的数值行用 `PreserveFloat/PreserveUInt` 原值回写避免文本精度截断）。
- 行为：`OK` → `TryBuildEdit` → `ApplyRoadEdit`（失败保留窗口 + 状态原因），成功关闭；`Use as defaults` → `SessionDefault`（不写文档）；`Reset Stamps` → 未实现（brush 记录布局已取证为 material/stamp/t/n，`Road.BrushData` 可读写，但缺批量清除/写回 API，返回 false + 提示，不改文档）；`Edit Signs` → `SignPropertyEditor.OpenForSelection`；`Cancel` 不改。

**Prefab Edge Properties**（`PrefabPropertyEditor`；core `TryReadPrefab/ApplyPrefabEdit`）

- Prefab model（prefab.def/PDD 下拉）、Prefab look、Navigation（原版未找到持久化写回路径，禁用 TODO）、Y rotation/Z rotation（`u16`，repo 按 `short` 读；显示取反与原版一致）、Distance type（byte）。
- flag 复选（recon 0x50FD70）：Use traffic light `0x00080000`、No Boundary `0x00010000`、Show in ui map **反相** `0x00020000`、State Border `0x00040000`；其余位保留。
- Node #/Origin（只读 origin）；地形组：Terrain shader（terrMatNum）、Quad Count、Profile coef、Terrain profile（按 `terrain[nodeIndex]`）；Node 0..3（每 PDD 节点 terrain profile）。Apply 前校验 PDD 节点数 == `Terrain.Count`。

**Signs Properties**（`SignPropertyEditor`；core `TryReadSigns/ApplySignListEdit`；由 Road 窗口 `Edit Signs` 打开）

- 左侧 `Sign #NN` 列表 + Add/Remove（即时增删，Close 时整表写回并同步 `signCount`）；右侧 Model（sign.def `signNum`）、Position coef、Height（是否含高度：原版字段，repo `SignData.height`）、Side Offset、Follow Road Dir（flag bit24）、Y rotation。
- Additional board information：Board #1..#3 单选（按 sign.def `BoardKind`：<0→1 块、0→全部禁用、1..3→N 块；禁用板位控件全 Disabled）、Direction（None/North/East/South/West，`DirCode=(flag>>(8+board*4))&0xF`）、Arrow（None/Left/Right/Straight，`ArrowCode=(flag>>(board*2))&0x3`）、Text #1/Text #2（city.pmd token 列表）、Road（road.pmd token 列表），未知 token 追加保留不丢数据。
- 按钮栏仅 `Close`（primary，隐藏即 Apply）；`Esc`/标题栏 X = Cancel 不写。原版 Signs 对话框 apply 为空实现（Close 不提交），移植版按"编辑窗口"预期在 Close 时应用，属**有意偏差**。

**自检**（`src/editor/dev/*PropertyEditorChecks.cs`，由 `MapEditorTestScene.RunPropertyPageChecks` 在 bus1 流式段末尾调用）：三页分别覆盖标题/按钮/primary、行标签、字段初值 == 快照、编辑→Apply→dirty/写回、无关字段不变、Undo 全字段恢复、Cancel 不改、Use as defaults 存会话默认、Signs Add/Remove/Board 启用禁用/Esc；数量见 §5。

## 2.5 E7：BusStop / Mover / MissionModel / City / Building 五种属性窗口（2026-11-04）

用户提供原版五张属性对话框截图要求实现（"这些图片分别是 BusStop、Mover、MissionModel、City、Building 的属性窗口，将其实现"）。五个页面复用 E6 的 `PropertyWindow`/`IOriginPropertyPage` 框架，`MapEditorController.OpenPropertyEditor` 按 origin 类型派发；`OK` 即时 `Apply*Edit` 写文档并产生 Undo，`Cancel` 不写，`Use as defaults` 只写会话默认（`SessionDefault`）。取证见 `recon/map-editor-notes/property-dialogs-extra-2026-11-04.md`（RT_DIALOG 110/112/115/118/120，共享窗口过程 0x528650：`OK`=apply+`EndDialog(1)`、`Cancel`=0、`Use as defaults`(890)=apply+(2)；本批 apply 非空，与 Signs 不同）。

**Misc Item Properties（BusStop）**（`BusStopPropertyEditor`；core `TryReadBusStop/ApplyBusStopEdit`）

- Model type（`bus_stop.def` `modelN` 名称，值 `stopNum`）、Name、Unique ID、`Used in:` 列表；OK/Cancel（无 Use as defaults）。
- 原版行为（recon）：**Name 与 Unique ID 只读**——Unique ID 即 `stopID`，Name 为本地化 `@@ui_bus_stop<ID>@@`（查 `local_bus_stop.def`，缺失显示 Noname）；`Used in:` 打开时扫描 `/def/mission/*.sii` 的 stops，按 Unique ID 匹配、不排序；apply 只写 `stopNum`。移植版按此实现（Name 显示本地化名，Unique ID 只读，Used in 只读列表）。

**Mover Properties**（`MoverPropertyEditor`；core `TryReadMover/ApplyMoverEdit`）

- Mover model（`mover.def` 槽位，值 `moverNum`）、Speed、Delay at end（f32，米/秒，F5 文本往返）、Distance type（`Origin.distance` byte）、5 个复选：Use curved path `0x01` / Active during day `0x02` / Active during night `0x04` / Bounce at end `0x08` / Follow dir `0x10`（未知高位 Warn 并保留）；`Remove last node`（节点数 >2 才启用）。
- 原版 `Append node` 会 find-or-create 新节点、位置=最后节点+(10,0,0)、push tangent 10.0f；E2-lite 尚无建节点 API，**移植版 Append 保持禁用并 `SetStatus` 说明**（见 §6.13）。

**Mission Model Item Properties**（`MissionModelPropertyEditor`；core `TryReadMissionModel/ApplyMissionModelEdit`）

- Position/Rotation/Scale（Position 经 `MoveNode`，F5 文本往返）、Model（`model.def`，值 `modelNum`）、Variant（PMD looks，值 `matNum`）、Distance type、`Valid for these missions` 列表 + `Available missions` 下拉 + Add/Remove（mission id 来自 `MissionRefIndex`）；OK/Use as defaults/Cancel。
- 原版 apply 不写回 missions link array；移植版按"编辑窗口"预期写回（有意偏差，见 §6.13）；Position 修改会同时产生 `MoveNode` 与属性记录两条 Undo 步骤。

**City Item Properties**（`CityPropertyEditor`；core `TryReadCity/ApplyCityEdit`）

- City 下拉（`CityDefLoader` 扫 `/def/city/*.sii`：`city_data` token + `city_name`，显示如 `Part6`/`part7`，写 `City.cityName` token）、Width/Height（f32，F5 文本往返）；OK/Cancel。原版下拉项是 city 表指针（`item+0x48` owner_ptr），移植版按 token 匹配。

**Buildings Edge Properties**（`BuildingPropertyEditor`；core `TryReadBuilding/ApplyBuildingEdit`）

- Buildings scheme 下拉（`BuildingDefLoader.Schemes`，来自 `building.def scheme_count/schemeN`；写 `BuildingNum` u32，**改 scheme 或 Rnd seed 时按 `BuildingSchemeGenerator` 重建 `models[]/adds[]/float1`**，`index0..3/length` 不动）、First Building（`building.def modelN` + `Generic`→`0xFFFFFFFF`）、Look（PMD looks，`Generic`/`(no model)` 时禁用）、Rnd seed（u32）、No Acc（flag bit0）、Distance type（`Origin.distance`）、只读 `Edge index : %d length : %.2f m`（Edge index 暂用 `buildingNum`，原版 getter 仍 UNKNOWN）、只读 `Model sequence`；OK/Use as defaults/Cancel。
- `OptionButton.AddItem(text, -1)` 会被 Godot 改写为 item index，用显式哨兵 id（`NoneItemId=1<<20` 等）保住 `0xFFFFFFFF` round-trip；`SelectedLookId` 供自检。

**共用框架补充**（E7 对 `PropertyWindow` 的新增，不破坏 E5/E6）：`AddTextFieldRow`（文本行）、`AddReadOnlyListRow`（只读列表，如 Used in）、`AddGroupRow`（带标题的垂直分组）、`AddGenericGroupRow`（generic StyleBox，避免主题默认 panel 画出"卡片中的卡片"）、`AddStackedButton`/`AddStackedTripleRow`（Mover 右列 Append/Remove 与三数字框窄列）。

**自检**（`src/editor/dev/*PropertyEditorChecks.cs`，由 `MapEditorTestScene.RunPropertyPageChecks` 在 bus1 流式段末尾调用）：五页分别覆盖标题/按钮/primary、行标签、字段初值 == 快照、编辑→Apply→dirty/写回、无关字段不变、Undo 恢复、Cancel 不改、SessionDefault、以及各类型特有语义（BusStop 只读字段/Used in、Mover flag 位/Remove 门槛、MissionModel 列表 Add/Remove、City token、Building scheme/Generic 哨兵/No Acc）。数量见 §5。

## 3. 新增/修改文件

**引擎无关 core（`BusDriver.Core.Editor`，不引用 Godot，自动进 smoke）**

| 文件 | 内容 |
|---|---|
| `src/core/fs/MbdFile.cs`（改） | `editorTail`（40 B raw）读写；`ToBytes/FromBytes/ReadFrom`；保存前置断言（null/计数/尾块长度）；`PrefabTerrain.reserved` 读存写回；错误信息带偏移；删除死代码 `MapData`；未知类型仍致命失败 |
| `src/core/editor/MbdTailBlock.cs` | 尾块拆装：`RunMapStart` / `EditorCamera` / `CameraParam`(V7) / 口令校验；`WithRunMapStart`、`WithEditorCamera`、`WithEditorCameraAndDerivedParam`、`DeriveCameraParam`/`CameraHeightForParam`（10250/−250） |
| `src/core/editor/MapFileWriter.cs` | 原子保存：内存往返校验 → `.tmp` → 读回比对 → `.bak` → Move；`UserMapDirectory/UserMapPath`（`BUSDRIVER_EDITOR_HOME` 可隔离） |
| `src/core/editor/MbdDocument.cs` | 文档：Payload/Tail/SourcePath/BaselineBytes/IsDirty/稳定句柄；`Open/FromBytes/Serialize/Validate/SaveAtomic/SaveToUserDirectory`；`SetStartPosition`、`SetEditorCamera`（派生 V7）、`MoveNode`、`TranslateOrigin`、`DeleteOrigin`、`Undo/Redo`、transient 事务 |
| `src/core/editor/MbdIndexRemap.cs` | origin/node 两套索引重映射（13/13 类型；保留 `0xFFFFFFFF` 哨兵；排除 PDD 局部 `Prefab.nodeIndex` 与模型编号 `Building.firstBuilding`） |
| `src/core/editor/MbdValidation.cs` | 引用越界、方向、NaN、变长数组、`Prefab↔PDD`、尾块 40B/口令、V7↔cameraY、长度恒等式；Error 拒绝落盘 |
| `src/core/editor/MbdUndoStack.cs` | 二进制快照环（默认 32 步，含句柄表元数据，Undo 后句柄可复活） |
| `src/core/editor/ModelEdit.cs`、`RoadEdit.cs`、`PrefabEdit.cs`、`SignEdit.cs` | 属性编辑 DTO：ModelSnapshot/Edit；RoadSnapshot/Edit + RoadSideSnapshot/Edit；PrefabSnapshot/Edit + PrefabTerrainSnapshot；SignSnapshot/Edit + SignBoardSnapshot |
| `src/core/editor/BusStopEdit.cs`、`CityEdit.cs`、`MoverEdit.cs`、`MissionModelEdit.cs`、`BuildingEdit.cs` | E7 属性编辑 DTO：BusStopSnapshot/Edit、CitySnapshot/Edit、MoverSnapshot/Edit（含 `Distance`）、MissionModelSnapshot/Edit（含 `Distance`/missions）、BuildingSnapshot/Edit；`MoverEdit`/`MissionModelEdit`/`BuildingEdit` 为 `sealed record`（`with` 表达式） |
| `src/core/fs/CityDefLoader.cs`、`MissionRefIndex.cs`（新增）、`BuildingDefLoader.cs`（改） | 城市表（`/def/city/*.sii` → `CityDefEntry{Id,DisplayName,TokenValue}`，`TryGetByToken`）；任务反查（`/def/mission/*.sii` 文件名 → `MissionIds`，`MissionsUsingNode` 供 BusStop `Used in`、MissionModel 列表）；building.def `scheme_count/schemeN` → `BuildingSchemeDef{Name,ModelIndices,Enabled}` |
| `src/core/editor/EditorSelection.cs`、`MbdEditCommands.cs` | 纯数据选择集；命令式事务（嵌套/异常回滚） |

**Godot 编辑器层（`BusDriver.Editor`）**

| 文件 | 内容 |
|---|---|
| `scenes/dev/MapEditorTest.tscn` + `src/editor/dev/MapEditorTestScene.cs` | 场景装配：打开地图（默认 **`bus1`**）、默认流式（视距半径）/`LOAD_ALL=1` 全图、俯视相机、pin/HUD、自检/截图入口（`BUSDRIVER_EDITOR_V7` 可覆盖初始缩放） |
| `src/editor/MapEditorController.cs` | 打开/选中（pin 优先）/拖动/方向键吸附/改起点(S)/改相机(C)/撤销重做/原子保存；pin 层与 HUD 生命周期；`edit`/`editor` 命令宿主 |
| `src/editor/EditorCamera.cs` | 固定俯视相机：RMB 拖动平移 XZ、滚轮/PgUp/PgDn 改 V7 并重算 Y、尊重 ConsoleInputLock |
| `src/editor/EditorPins.cs` | 官方 `ico_node_*` DDS pin 层：MultiMesh 按纹理分批、12px 屏幕尺寸、距离裁剪、屏幕空间拾取、选中 sel 图标 |
| `src/editor/EditorHud.cs` | 底部 HUD（`editorhud.esc` 布局）：9 按钮 + 坐标 + Grid/ItemType/EditMode；Save/Quit/Help/Set Defaults 已接线 |
| `src/editor/PropertyWindow.cs` | **通用属性窗口框架**（E5/E6/E7）：浮动嵌入式 `Window`、schema 行（`AddTripleRow`/`AddComboRow`/`AddTextRow`/`AddTextFieldRow`/`AddCheckRow`/`AddCheckGrid`/`AddRadioRow`/`AddNumberRow`/`AddColumns`/`AddListPane`/`AddReadOnlyListRow`/`AddGroupRow`/`AddGenericGroupRow`/`AddStackedButton`/`AddStackedTripleRow`）、`SetButtons`/`AddActionButton` 自定义按钮栏、按内容自适应尺寸（结合 rows/status/buttons 最小尺寸并夹到视口）、`Esc`/`X`=Cancel |
| `src/editor/OriginPropertyPage.cs` | E6 起页面统一接口 `IOriginPropertyPage`（Open/Refresh/Apply/UseAsDefault/Cancel/Window/OriginIndex） |
| `src/editor/ModelPropertyEditor.cs` | **Model schema**：Position/Rotation(度)/Scale/Model(model.def)/Type(PMD look)/Depth(distance)；非 Model 时显示占位行 |
| `src/editor/RoadPropertyEditor.cs` | **Road Edge Properties**：road.def/terrain.def/model.def/railing.def/vegetation 下拉 + flag 复选/单选 + Left/Right 分栏 + OK/Use as defaults/Reset Stamps(TODO)/Edit Signs/Cancel |
| `src/editor/PrefabPropertyEditor.cs` | **Prefab Edge Properties**：prefab model/look、Y/Z rotation、flag 复选（真实位）、Node #/Origin、地形组、Node 0..3、Distance type |
| `src/editor/SignPropertyEditor.cs` | **Signs Properties**：sign 列表 + Add/Remove、Model/Position coef/Height/Side Offset/Follow Road Dir/Y rotation、Board #/Direction/Arrow/Text #1-2/Road、Close(apply) |
| `src/editor/BusStopPropertyEditor.cs` | **Misc Item Properties**：Model type（bus_stop.def）、Name/Unique ID 只读、Used in 只读列表、OK/Cancel |
| `src/editor/MoverPropertyEditor.cs` | **Mover Properties**：Mover model、Speed/Delay、Distance、5 flag 复选、Remove last node（Append 禁用）、OK/Cancel |
| `src/editor/MissionModelPropertyEditor.cs` | **Mission Model Item Properties**：Position/Rotation/Scale、Model/Variant、Distance、missions 列表 + Add/Remove、OK/Use as defaults/Cancel |
| `src/editor/CityPropertyEditor.cs` | **City Item Properties**：City 下拉、Width/Height、OK/Cancel |
| `src/editor/BuildingPropertyEditor.cs` | **Buildings Edge Properties**：scheme/First Building/Look/Rnd seed/No Acc/Distance、Edge index·length 只读、OK/Use as defaults/Cancel |
| `src/editor/EditorPropertyDefaults.cs` | 会话级类型默认值（当前 `Model`），供 `Use as Default` 存储、后续新建消费 |
| `src/editor/MbdDocumentAdapter.cs`、`IMapEditorDocument.cs` | 视图 ↔ core `MbdDocument` 适配（V7 派生、保存校验、`TryReadModel/ApplyModelEdit`、E6 `TryReadRoad/ApplyRoadEdit`、`TryReadPrefab/ApplyPrefabEdit`、`TryReadSigns/ApplySignListEdit`、E7 五类 `TryRead*/Apply*Edit` 委托 core） |
| `src/editor/EditorPickService.cs`、`SelectionOverlay.cs` | E3 拾取/线框后备；绿色 AABB（Road 蓝）选中框，无中心球体 |
| `src/console/hosts/MapEditorConsoleCommands.cs` | 移植扩展命令 `editor info/reload/save/select <i>/start/camera/undo/redo` |
| `src/core/console/ConsoleBuiltins.cs`（改） | `IMapEditorConsoleHost` + `MapEditorConsoleBridge`；`edit` 委托宿主，无宿主时逐字保留 `edit: not implemented in this port`（返回 -2） |
| `src/autoload/DebugConsole.cs`（改） | 注册/注销地图编辑器宿主 |

**测试**

| 文件 | 内容 |
|---|---|
| `tools/BusDriver.Smoke/MbdEditorTests.cs` | E1：合成 fixture 正/负例、13 张可解析图 + `opalin/new1.mbd` 逐字节往返、`test-*` A/B 尾块字段、V7 公式、`nj.mbd` 跨 base 拒绝 |
| `tools/BusDriver.Smoke/MbdEditorDocumentTests.cs` | E2：文档序列化/变更/端点/索引重映射/删除安全/Undo/校验/原子写/选择集；真实 14 个 `.mbd` 端到端；E5/E6 core 属性 API（Model/Road/Prefab/Signs 读取/应用/Undo/负例/保存重读） |
| `src/editor/dev/RoadPropertyEditorChecks.cs`、`PrefabPropertyEditorChecks.cs`、`SignPropertyEditorChecks.cs`、`BusStopPropertyEditorChecks.cs`、`CityPropertyEditorChecks.cs`、`BuildingPropertyEditorChecks.cs`、`MoverPropertyEditorChecks.cs`、`MissionModelPropertyEditorChecks.cs` | 属性窗口无头自检（`Run(controller, check)`，由 `MapEditorTestScene.RunPropertyPageChecks` 在 bus1 流式段调用）；E6 三页 + E7 五页 |
| `tools/BusDriver.Smoke/Program.cs`（改） | 新增 `--mbd-editor-tests [base]`，串联 E1+E2 套件 |

## 4. 已验证能力与命令

```powershell
# 构建
dotnet build "Bus Driver.csproj"

# E1+E2 无头回归（挂 base 时覆盖真实地图；不挂 base 时跑合成套件）
dotnet run --project tools/BusDriver.Smoke -- --mbd-editor-tests "D:\Code\Godot\bus-driver\base"

# E3–E7 Godot 无头自检（打开 → pin 拾取 → 网格吸附移动 → 改起点/相机 → 九类属性窗口 → 保存 → 重读 → Undo/Redo → 流式/pin/HUD 断言）
$env:BUSDRIVER_EDITOR_SELFTEST='1'
$env:BUSDRIVER_EDITOR_HOME="$env:TEMP\busdriver-editor-home"
& 'D:\Application\Godot_v4.8-beta1_mono_win64\Godot_v4.8-beta1_mono_win64_console.exe' --path . --headless --fixed-fps 60 scenes/dev/MapEditorTest.tscn

# 可视截图（去掉 --headless；属性窗口用 OPEN_PROPERTIES=1，Signs 用 OPEN_SIGNS=1）
$env:BUSDRIVER_EDITOR_CAPTURE='out\map-editor-road-props.png'
$env:BUSDRIVER_EDITOR_SELECT='1'
$env:BUSDRIVER_EDITOR_OPEN_PROPERTIES='1'
```

**编辑器操作（E4b/E5/E6/E7）**：`LMB` 选择 pin/拖动、`RMB` 平移视角、滚轮/PgUp/PgDn 缩放（V7）、方向键 nudge（`Shift` 精调）、`P` 进入**详情模式**后单击点打开对应类型属性页（Model/Road/Prefab/BusStop/Mover/MissionModel/City/Building；Road 页 `Edit Signs` 打开 Signs）、普通模式双击 Model pin 打开 Model 页、`S` 写起点、`C` 写相机、`V` 看向相机、`Ctrl+S` 保存、`Ctrl+Z/Y` 撤销/重做、`R` 重载、`Esc` 关窗/退详情模式/清除选择；控制台 `edit [map]` / `editor …`。

**控制台 `edit` 的全局入口**：控制台是自动加载（所有场景都有），编辑器状态属于编辑器场景。在编辑器场景内 `edit [map]` 走 `IMapEditorConsoleHost`（无参数重载当前图、有参数打开该图）；在其它场景（菜单、`RouteDriveTest`/`MapDriveTest` 等驾驶场景、无头开发场景）由 `DebugConsole` 注册的 `MapEditorSceneLauncher` 切到本场景并打开 `map`（默认 `bus1`）——参数先经 `MapEditorController.TryResolveMap` 校验（打错地图名返回 -3 且不切场景），地图名通过 `PendingMapArgument` 跨场景传入。切场景后编辑器内的 `editor …` 子命令照常由宿主处理。

**环境变量**

| 变量 | 作用 |
|---|---|
| `BUSDRIVER_EDITOR_MAP` | 打开的地图（默认 **`bus1`**；VFS 路径或地图名，如 `ui`/`test-default`） |
| `BUSDRIVER_EDITOR_LOAD_ALL` | `1` 全图加载；**默认流式**（未设/`0`） |
| `BUSDRIVER_EDITOR_V7` | 初始相机缩放/高度（0..1；默认取尾块 V7） |
| `BUSDRIVER_EDITOR_PIN_RADIUS` | pin 距离裁剪半径（默认由场景给） |
| `BUSDRIVER_EDITOR_SELECT` | 启动后选中 origin（截图/调试用） |
| `BUSDRIVER_EDITOR_OPEN_PROPERTIES` | `1` 截图/启动时打开属性窗口 |
| `BUSDRIVER_EDITOR_OPEN_SIGNS` | `1` 在 Road 属性页上按 `Edit Signs`（配合 `SELECT=<含 sign 的 Road>` 截图 Signs） |
| `BUSDRIVER_EDITOR_OPEN_PAGE` | `busstop`/`city`/`building`/`mover`/`missionmodel`：扫第一个该类型 origin 并打开对应属性页（截图/调试用，E7） |
| `BUSDRIVER_EDITOR_HOME` | 保存目录根（默认 `Documents/Bus Driver`，写入其下 `map/`）；自检务必指向临时目录 |
| `BUSDRIVER_EDITOR_SELFTEST` | `1` 跑无头自检，输出 `MapEditorTest PASS/FAIL` + exit 0/1 |
| `BUSDRIVER_EDITOR_CAPTURE` | 截图输出路径（需去掉 `--headless`） |
| `BUSDRIVER_EDITOR_CAPTURE_FRAMES` | 截图前等待帧数（默认场景值；`MapEditorTestScene.cs:36`） |
| `BUSDRIVER_EDITOR_CAMERA_POS` / `BUSDRIVER_EDITOR_CAMERA_TARGET` | 固定相机位姿（`x,y,z`，只取 XZ；截屏复现用，`MapEditorTestScene.cs:37`） |

## 5. 验证结果（2026-11-04 实测）

| 命令 | 结果 |
|---|---|
| `dotnet build "Bus Driver.csproj"` | 0 error |
| `--mbd-editor-tests <base>` | `MbdEditorTests PASS (81 checks)` + `MbdEditorDocumentTests PASS (749 checks)`，exit 0（E5 Model + E6/E7 文档 API：Model/Road/Prefab/Signs/BusStop/Mover/MissionModel/City/Building 读取/应用/Undo/负例/保存重读/整表替换） |
| 同上、不挂 base | 合成套件 PASS（E2 26+438 checks，含 Model 只读回归），真实数据 SKIP，exit 0 |
| Godot `BUSDRIVER_EDITOR_SELFTEST=1` | **`MapEditorTest PASS (843 checks)`**，exit 0（540 全保留 + E7 303 新项：五页派发/`AnyPropertyWindowOpen`/`CancelPropertyEditor`；BusStop Model type/Name 本地化/Unique ID/Used in 只读/Apply 只写 stopNum；City token/Width/Height F5/Cancel；Building scheme u32/First Building Generic 哨兵/Look 禁用/Rnd seed/No Acc bit0/Edge index·length 只读/Undo；Mover 5 flag 位保留高位/Remove 门槛/Append 禁用/Distance；MissionModel missions 列表 Add·Remove/Position-MoveNode/Undo；五页截图；bus1 流式段与 mover 断言仍通过） |
| 变体：`BUSDRIVER_EDITOR_LOAD_ALL=1`（全图）/ `BUSDRIVER_EDITOR_MAP=test-move-camera` | 全图仍可用（较重）；非 bus1 地图时 E4b 流式段自动跳过，仅跑 test-default 编辑段 |
| 默认 smoke / `--mbd-tests` / `--console-tests` / `DebugConsoleTest` | PASS / exit 0 |
| 截图 | E7 `out/map-editor-busstop-props.png`（origin 561 SIDE-busstop1、"Maiden Manor"、Unique ID 204、Used in factory1.sii、OK 主色/Cancel）、`out/map-editor-city-props.png`（origin 4709 part7、1010×2030）、`out/map-editor-building-props.png`（origin 10 scheme "8 wall2 models: 8"、Generic、Look (no model) 禁用、Rnd seed 4777、Distance Type 3、Edge index 8 length 40.68 m）、`out/map-editor-mover-props.png`（origin 424 mover 23、2 nodes）、`out/map-editor-missionmodel-props.png`（origin 5739 model 116、1 mission）；E6 `out/map-editor-road-props.png`/`prefab-props.png`/`signs-props.png`；E5 `map-editor-prop-model.png`；E4b `map-editor-e4b-stream.png`；E4a `map-editor-e4a-ui.png`；E3 `map-editor-e3.png` |

> 注：headless 退出时仍会打印 Jolt/RID 资源泄漏日志（项目既有现象，与本次编辑器功能无关）；自检判定以 `PASS` 与 exit code 为准。

## 6. 已知限制 / 未实现（勿当成完成）

1. **E4b 之后的热重建仍未做**：`WorldChunkIndex.Rebuild`/`RespawnOrigin(s)`/脏邻域、`dataHead` 包围盒重算、新建/删除 origin、Gizmo/框选、Item/Node Properties 面板；编辑仍只同步已生成 Node3D，Road/Prefab/Building 链拓扑编辑前建议 `R` 重载。
2. **流式细节**：LoadRadius 有 256 m 下限，近距 V7 时加载范围会略大于严格可视范围；pin 重建以"相机位移 >50 m / 半径变化 >20%"触发，chunk 集合单独变化不单独触发；全图模式（`LOAD_ALL=1`）很重；bus1 初始 `chunks=4/485`、`pins=335/24162` 已验证，长时间大范围漫游的内存/帧时未做长测。
3. **pin 层未完成项**：原版 item 层紫色 `ico_node_item`（当前仅在其它 item 类型回退）、`ico_height_sel`、世界 `startpos` 信号模型、"当前物体类型==BusStop 时只画车站 pin" 未做；选中仍附加 E3 AABB 线框。
4. **E2-lite 范围**：无新建/插入 origin/节点 API；删除被其它 origin 引用的节点会被拒绝（保护数据）。
5. **HUD/属性窗口**：布局/文案按 `editorhud.esc`/英文原件；中文/字体/皮肤/指针（`editorhelp`、图标细节）、`editorhud` 皮肤属 E5 后续。属性窗口已有 **Model / Road / Prefab / Signs / BusStop / Mover / MissionModel / City / Building** 九类完整 schema；Item 类型打开时仍显示占位行（同一框架，逐类型补构建器）。`Use as Default` 仅会话存储，尚未被"新建 Model/新窗口初值"消费（E7 的 Mover/MissionModel/Building 已写入 `SessionDefault`）。
6. **属性 Apply 即时生效（2026-10-31 补丁）**：Model 的 modelNum/matNum 变化会**原地重建**该 origin 的 Node3D（同父节点、同 transform，无整图重载）；transform 直接同步；distance 无运行时表现；未加载 origin 只改文档、待流式加载后生效。**Road/Prefab/Signs/BusStop/City/Mover/MissionModel/Building** 的 Apply 只改 MBD 文档（Road 的地形/护栏/植被等由网格生成器消费，当前不触发链式重建；Sign 的模型变化不改已生成的 sign 场景节点；Mover/MissionModel/Building/City/BusStop 的运行时生成器同样不热重建），这些类型编辑后建议 `R` 重载。候选节点主线程同步构建，新 PMD 首次加载可能有一帧卡顿（之后模板缓存复用）；重建后 chunk 的 `HasSpawned`/归属不重算（E4b 后续）。
7. **快捷键**仅实现操作子集（LMB/RMB/滚轮/PgUp/PgDn/方向键/P/S/C/V/Ctrl+S/Z/Y/R/Esc），原版 31 条 `edit_*` 未全接（E5/M6-16）。
8. **剪贴板/Import/复制粘贴**未做（E6）。
9. Undo 通过重新解析快照恢复；大图（bus1）Undo 延迟未实测（≤300 ms 目标未验证）。
10. `dataHead` 包围盒未重算（E4b 后续），adapter 用锚点偏移兼容选择框/拾取中心。
11. V7 下限 0 为项目假设；pin 缩放只在 V7/高度变化时重建（窗口 resize 后需一次缩放变化才更新）；`edit <newmap>` 在旧图异步加载中重载可能产生错误日志；selftest 只覆盖加载完成后的重载路径。
12. **E6 取证后的已知偏差/TODO**（recon `property-dialogs-2026-11-04.md`）：`Reset Stamps` 未实现（brush 记录布局已取证，缺批量清除/写回 API，返回 false+提示）；Prefab `Navigation` 未找到持久化写回路径（禁用）；`HalfRoadStep` 原版双存储（flag bit24 + item+0x3B bit0），repo 只写 flag；Road height 原版以米输入 ×100 存厘米、rail/model offset 与 model dist 内部 0.01 m，当前 UI 显示原始整数值未做单位换算（显示格式未取证）；Center shader 原版受 road look `+0x10 f32≠0` 门控，暂未禁用；Signs 原版对话框 apply 为空实现（Close 不提交），移植版 Close 即 Apply 属有意偏差）；Sign 换 Model 时原版 flag 重置公式仍为 UNKNOWN。
13. **E7 取证后的已知偏差/TODO**（recon `property-dialogs-extra-2026-11-04.md`，UNKNOWN U1–U13）：Mover `Append node` 保持禁用（E2-lite 无建节点 API；原版 find-or-create 新节点、位置=最后节点+(10,0,0)、push tangent 10.0f）；MissionModel 的 missions link array 移植版**写回**（原版 apply 不写，属有意偏差），且 Position 修改产生 `MoveNode` + 属性记录**两条 Undo**；Building `Edge index` 只读值暂用 `buildingNum`（原版 getter UNKNOWN），scheme 下拉只写 `BuildingNum` u32、不改 `models/adds/index0..3/length`；BusStop Name 本地化依赖 `local_bus_stop.def`（缺失 Noname）、`Used in` 扫描全部 `/def/mission/*.sii` 且未排序、apply 只写 `stopNum`；City 下拉按 `city_data` token 匹配（原版为 city 表 owner_ptr）；Mover 无 `Use as defaults`（原版也无）；跨类型 `Distance type` 统一写 `Origin.distance` byte；Mover flag 未知高位 Warn 并保留；Building `Look` 在 Generic/(no model) 时禁用，`Generic` 哨兵 `0xFFFFFFFF`。

## 7. 下一步（与方案批次对应）

- **E6 后续**：`Reset Stamps`（brush 记录布局已取证；需 core 批量清除/写回 API）、Prefab `Navigation` 持久化、Road 数值单位换算（height 米↔厘米、offset/dist 0.01 m）、Center shader 门控、Sign 换 Model 的 flag 重置公式；Road/Prefab Apply 后的链式热重建。
- **E7 后续**：Mover `Append node`/节点删除的 core 建节点 API；MissionModel missions link array 是否按文档语义写回（当前有意偏差）；Building `Edge index` 原版 getter；BusStop `Used in` 排序与本地化缺口；五类 Apply 后的运行时热重建；Item 类型属性页。
- **E4b 后续**：`WorldChunkIndex.Rebuild`、`RespawnOrigin(s)`、脏邻域、`dataHead` 重算、新建/删除 origin、Gizmo/框选；补 item 层 `ico_node_item`/`ico_height_sel`/`startpos`/BusStop-only pin。
- **E6 保存/导入**：Import 语义、Prefab 兼容交互（原版节点数+位置距离检查）、G-C 原版手工打开门禁（`bus1` + `test-default`）、性能与内存预算实测、M6 逐项验收证据。

## 8. 变更记录

| 日期 | 变更 |
|---|---|
| 2026-11-04 | **E7：BusStop / Mover / MissionModel / City / Building 五种属性窗口（用户要求"这些图片分别是 BusStop、Mover、MissionModel、City、Building 的属性窗口，将其实现"）**：新增 `BusStopPropertyEditor`（Misc Item Properties，Model type/Name/Unique ID/Used in）、`MoverPropertyEditor`（model/speed/delay/5 flag/Remove node/Distance）、`MissionModelPropertyEditor`（Position/Rotation/Scale/Model/Variant/Distance/missions 列表）、`CityPropertyEditor`（City/Width/Height）、`BuildingPropertyEditor`（scheme/First Building/Look/Rnd seed/No Acc/Edge index·length 只读）。core 新增 `BusStopEdit`/`CityEdit`/`MoverEdit`/`MissionModelEdit`/`BuildingEdit` 快照+编辑类型与 `MbdDocument.TryRead*/Apply*Edit` 五对方法、`CityDefLoader`/`MissionRefIndex`/`BuildingDefLoader.Schemes`；`IMapEditorDocument`/`MbdDocumentAdapter` 同步。recon 取证 RT_DIALOG 110/112/115/118/120（`recon/map-editor-notes/property-dialogs-extra-2026-11-04.md`），port 与偏差见 §2.5/§6.13。`PropertyWindow` 补 `AddTextFieldRow`/`AddReadOnlyListRow`/`AddGroupRow`/`AddGenericGroupRow`/`AddStackedButton`/`AddStackedTripleRow`。修复 Godot `OptionButton.AddItem(text,-1)` 哨兵 id 坑。回归：`--mbd-editor-tests` E1 81 + E2 **749 checks**；Godot selftest 540→**843 checks**；默认 smoke 82；截图 busstop/city/building/mover/missionmodel 五张。 |
| 2026-11-04 | **E6：Road / Prefab / Signs 三种属性窗口（用户要求"这是道路属性、路口属性、sign属性，请制作这几个的编辑窗口"）**：`PropertyWindow` 扩展 checkbox/radio/复选网格/数字行/左右分栏/列表+Add·Remove/自定义按钮集；新增 `OriginPropertyPage` 接口与 `RoadPropertyEditor`/`PrefabPropertyEditor`/`SignPropertyEditor`，controller 按 origin 类型派发（Road 页的 `Edit Signs` 打开 Signs 页）。core 新增 `RoadEdit`/`PrefabEdit`/`SignEdit` 快照+编辑类型与 `MbdDocument.TryReadRoad/ApplyRoadEdit`、`TryReadPrefab/ApplyPrefabEdit`、`TryReadSigns/ApplySignListEdit`（无变化不产生 Undo），`IMapEditorDocument`/`MbdDocumentAdapter` 同步。recon 取证原版对话框 `RT_DIALOG` 100..121（`recon/map-editor-notes/property-dialogs-2026-11-04.md`）：Road 双份 RoadData、height=厘米、offset/dist 0.01m、Quad 上限 64、ShowInUiMap 反相；Prefab flag bit16/17/18/19；Signs board token/ArrowCode/DirCode/FollowRoad。修正 `MbdFile` Invert railing/Shift models 枚举值。`PropertyWindow.FitToContent` 重写修复 ScrollContainer 最小尺寸不传播导致的窗口裁切。回归：`--mbd-editor-tests` E1 81 + E2 **585 checks**；Godot selftest 295→**540 checks**；截图 road/prefab/signs 三张。 |
| 2026-11-01 | **详情模式 + 按钮/选中反馈（用户要求"按 P 进入详情模式、点击点开详情页；OK 与其他按钮区分；移除选中点球体"）**：`MapEditorController` 新增 `DetailMode`/`ToggleDetailMode`/`OpenDetailAtScreen`/`ExitDetailMode`，`EditMode` 显示 `Detail`；`P` 切换模式、进入后单击点/pin 选中并开窗（开窗即退出模式），窗口打开时 `P` 先关窗，`Esc` 先关窗/退模式；`PropertyWindow` 为 `OK` 加主色填充 stylebox + 白字 + 13→15 号字（`IsPrimaryButton`/`GetButton` 供自检），其余按钮保持扁平；`SelectionOverlay` 删除 `selection_marker` 球体，仅保留 AABB 线框。selftest 277→**295 checks**。 |
| 2026-10-31 | **E5 补丁（用户要求"确定后直接生效、不要额外重载"）**：`MapEditorController.ApplyModelProperties` 统一 Apply——transform 变化直接同步；modelNum/matNum 变化**原地重建**该 origin 的模型节点（候选预构建→应用文档→同父替换→更新映射/选择框/pin，无 `ReloadMap`）；Undo/Redo 同样检测并原地重建；失败保留旧节点且文档回滚该次 Apply；未加载 origin 只改文档。selftest 230→**277 checks**（ModelNum 0→1 节点实例/mesh 变化且 chunks/spawned 不变、MatNum lookCount=5 重建、非法 modelNum 拒绝、未加载 origin 只改文档）。 |
| 2026-10-31 | 追加 E5：**Model 属性窗口**（浮动嵌入式 `Window` + 通用 schema 框架，Position/Rotation/Scale/Model/Type/Depth + OK/Use as Default/Cancel；`P`/双击打开、应用后 Node3D/pin 同步、Undo；非 Model 占位）。core 新增 `ModelEdit`/`TryReadModel`/`ApplyModelEdit` 与 `ModelDefLoader` 无 base 守卫；回归：`--mbd-editor-tests` E1 81 + E2 **392** checks，Godot selftest 165→**230 checks**；截图 `map-editor-prop-model.png`。 |
| 2026-10-29 | 追加 E4b：默认地图改 **bus1**、默认**视距流式**（半径由俯视相机高度/FOV/aspect 计算，画面外不加载）、pin 按半径过滤（bus1 初始 335/24162）、mover 跨区块整条加载自检（4700 span 3123 m：1→1→0→1）；selftest 132→**165 checks**；截图 `map-editor-e4b-stream.png`。 |
| 2026-10-29 | 追加 E4a：原版俯视相机（RMB 平移 / 滚轮=PgUp/PgDn=V7，不可旋转）、官方 `ico_node_*` DDS 节点 pin（颜色来自 DDS，12px 屏幕尺寸、MultiMesh 2 万+）、底部 HUD（`editorhud.esc` 布局）；selftest 64→132 checks；补充 `EditorPins.cs`/`EditorHud.cs`/重写 `EditorCamera.cs`；截图 `map-editor-e4a-ui.png`。 |
| 2026-10-29 | 初版：E1/E2-lite/E3 实现 + V7 反查结论；记录测试命令与结果、已知限制与 E4–E6 后续项。 |
