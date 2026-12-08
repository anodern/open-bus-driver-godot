# 经典 UI 双后端方案（原版数据解析 + 渲染 + 开关）

> 状态：**方案（决策已锁定；P1 数据层 + P2 主菜单纵切 + P3 主菜单交互 + P4 菜单屏 + P5 任务选择/HUD 已落地；P6/P7 进行中）**，2026-12-04。
> 用户已确认：布局级保真 / 全部玩家界面 / 当前 2020 安装数据 / 拉伸铺满（见 §11）。
> 目标：保留现有现代 UI 不动，增加 `g_ui_style=modern|classic` 开关；`classic` 直接解析原版 `base/ui/*.sii`、`/ui/template/*.sii` 与原始位图字体，按 1024×768 原版坐标渲染。
> 关联：[ui-development-plan.md](ui-development-plan.md)（现代 UI 的已实施记录与偏差）、[roadmap.md](roadmap.md) 的 M5「增强版」、[parity-checklist.md](parity-checklist.md) M4-18。
> 取证来源：`recon/console-ui-findings.md`、`docs/busdriver-exe-recon.md` 与本次新增的 `recon/ui-classic-probe/`（均不入库）。本文只写行为与数据结论，不写原版地址。

---

## 0. 结论摘要

1. **原版数据足够支撑一个"小型 UI 运行时"**：窗口脚本是 `/ui/*.sii`（不是 `.esc`），模板是 `/ui/template/{text,button,frame,slider,inputline}.sii`，控件词汇约 15 类，玩家可见窗口十余个（不含编辑器）。不需要复刻原版 C++ handler，按窗口写薄适配器即可。纯数据层已落地并通过 51 checks（§8.0）。
2. **工作量可控但不小**：解析 + 模板 + PML 排版 + 位图字体 + 交互，单人大约 **9–12 周**（含取证与 QA；若 P0 证明布局比预期简单可压到 7–9 周）；只做主菜单/暂停/HUD 的 MVP 约 **3–4 周**。
3. **玩法与数据绑定部分是冗余的，必须共享**；解析/布局/绘制部分不冗余，是 classic 模式的本体。经典模式只做"表现后端"，不得复制任务、评分、存档、i18n、音频逻辑。
4. **应当单独拆开**：`src/ui/Classic/` + 独立命名空间 + 只通过 `src/ui/Shared/` 契约与现代 UI 接触；**暂不**拆成独立 csproj，给出升级条件（§7）。
5. **最大风险不是解析，而是布局保真**（屏幕缩放/aspect、PML 文本度量、`%N` 参数绑定）。建议先做 **P0 取证 + 主菜单静态纵切**，不过关就退回"现代 UI + 经典皮肤"的低成本方案。当前 P1 数据层、P2 主菜单纵切、P3 主菜单交互与 P4 菜单屏已完成（§8.0），四个按钮 + SCS banner 的位置/尺寸已与基准图对齐，Tab/Enter/Esc/鼠标与 Credits 模态可用；选项壳 + 五个子页、intro/loading/退出确认/msgbox 均可无头实例化，P5 任务选择/HUD 纵切已完成，P6 结算/高分/时钟/地图与 P7 完整双风格路由/QA 进行中。

---

## 1. 目标与非目标

### 1.1 目标

| # | 目标 |
|---|---|
| G1 | 新增持久化 cvar `g_ui_style`（`classic` 默认 / `modern`；现代 UI 通过 `ui.local.cfg` 手动开启），Options → Display 与调试控制台均可切换 |
| G2 | classic 直接消费原版数据：`/ui/*.sii` 实体树、`/ui/template/*.sii` look、`/material/ui/**` 纹理、`/font/**` 位图字体、`local.def`/`local_common.def` 文案与颜色 token |
| G3 | 1024×768、y 轴向上、绝对像素坐标的原版布局语义；窗口/层/id/可见性/焦点与输入锁按已取证行为实现 |
| G4 | 现代 UI 的可见行为、代码结构与既有测试保持不变；只为"风格选择"和"覆盖层工厂"增加窄接缝 |
| G5 | 无头可实例化、可截图、可做结构断言；12 语言可切换；不含 base 数据时自动回退 modern 并给出明确日志 |
| G6 | classic 缺失数据/未知控件时降级而不是崩溃：跳过未知控件、缺失纹理用占位、缺失字形走 TTF 回退 |

### 1.2 非目标（明确不做）

| 不做 | 原因 |
|---|---|
| 通用 `ui::window` C++ handler 解释器 / 行为脚本 VM | 行为在 exe 内，无法从数据还原；按窗口写适配器更小、更可控 |
| 编辑器 UI（`editorhud`/`editorhelp`）、`bugreport`、`camera_obscura`、`gfxtest` | 非玩家路径；编辑器已有独立 Godot 实现 |
| 调试控制台改用 PML 渲染 | 现有 `ConsolePanel` 已按 `console.sii` 复刻布局与交互，重复实现无收益 |
| 车辆选择窗口的 classic 版 | 项目自有功能，无原版对应界面；classic 模式继续用现代窗口 |
| 逐像素 1:1 复刻所有分辨率 | 原版是 4:3 设计；先定一种缩放策略（§4.1），其余作为偏差记录 |
| 把 base 资产解包进仓库 | 继续遵守"运行时 VFS 只读"约束 |

---

## 2. 现状与本次核对结论

### 2.1 现代 UI 现状（不变）

`src/ui/` 已有 20+ 个屏幕/覆盖层（主菜单、Intro、任务选择、Loading、HUD、暂停、选项、线路图、结算、高分榜、车辆选择），12 语言、4 分辨率截图矩阵、`UiSmokeTest` 112 checks 等验收已完成。它们以 1920×1080 为设计基准，用 Godot `Control`/`Theme` 重建信息架构，**不是**原版布局。

### 2.2 原版运行时的文件事实（observed）

| 事实 | 证据/说明 |
|---|---|
| 运行时加载 `.sii`，不加载 `.esc` | exe 内字符串只有 `/ui/main_menu.sii`、`/ui/ghud.sii`、`/ui/options/*.sii`、`/ui/template/*.sii` 等；全二进制无 `.esc` 字符串。安装包 2020 年的修订只改了 `.sii`，`.esc` 停留在 2010 年 → `.esc` 是编辑器/导出遗留，不能作为运行时真值 |
| 模板在 `/ui/template/*.sii`，不在 `base/def/ui/*.def` | 运行时模板类是 `ui::text_template` / `ui::button_template` / `ui::frame_template` / `ui::slider_template` / `ui::inputline_template`，键为 `txt.N` / `btn.N` / `frm.N` / `sld.N` / `inp.N`。`base/def/ui/*.def` 是另一套同源副本（推测供编辑器/工具使用），内容与模板基本一致，但 exe 只引用 `/ui/template/*.sii`，因此不应把 `.def` 当运行时输入 |
| 选项子页是静态窗口，不是代码生成 | `base.scs` 内有 `/ui/options/{display,audio,controls_kbd,controls_joy,gameplay}_menu.sii`，含完整的 slider/button/text 树 |
| 玩家可见窗口十余个 | `main_menu`、`intro`、`mission_selection`、`loading`、`options_menu`、4 个 options 子页、`shared_menu`、`ghud`、`msgbox`、`clock_overlay`；另有 `scroll`/`pointer`/`camera_obscura` 等辅助 |
| 安装数据是 2020 汉化/增强版 | `ghud.sii` 比 2010 版大（109 KB vs 79 KB），多出 `ui_map`/`ui_map_overlay`/`ui_pip`/`ui_gauge` 等控件；`editorhud.sii` 为 GBK 汉化。**"原版"的基准要先定义**（§11 D3） |

### 2.3 本次确认的组件词汇（classic 需要实现的全部控件类型）

| 数据类 | 语义 | 备注 |
|---|---|---|
| `ui::window` | 顶层窗口：`coords_*`、`area_*`、`clip_children`、`keep_aspect`、`fitting`、`id`、`layer`、`tab`、`p2p_pml`、`window_handler` | 全屏或部分屏 |
| `ui::group` | 布局分组；`fitting` 影响子项缩放/布局 | 子项坐标仍是绝对屏幕坐标（数据可见），不是相对父级 |
| `ui::text` | 直接 PML 文本（背景、边框、图片拼贴） | `<img>`/`<ret>`/`<offset>`/`<color>` 等 |
| `ui::text_common` | look 模板 + `value` 参数；用于标签、HUD 数字、高分榜行 | `look_template: txt.N` |
| `ui::frame_common` | 九宫格/边框；`frm.N` | 可直接由 PML 画 |
| `ui::button` / `ui::button_common` | 普通按钮（含 `button_type`） | `btn.N`，四态 `n/s/s2/p_pml` + `d_pml` |
| `ui_kbd_button` | 键盘焦点按钮（主菜单/选项主按钮） | 同上，加焦点态 |
| `ui_no_focus_button` | 不可聚焦按钮（箭头/装饰） | 鼠标可用 |
| `ui_blinking_button` | 闪烁按钮（主菜单 Play/Options/Quit/About） | 有闪烁节奏 |
| `ui::slider_common` | 滑条（音量/gamma 等） | `sld.N`、`margin_*`、`background_*`；有 `action_on_drag` |
| `ui::inputline_common` | 文本输入（高分榜名字） | `inp.N`，原版编辑键行为已部分取证 |
| `ui::portal` | 子窗口/滚动区域（`child_path`） | 用于 `scroll.sii`；HUD 的 `ui_map` 也可能用 |
| `ui::pip` / `ui::map` / `ui::map_overlay` / `ui_gauge` | 2020 增强 HUD 的镜子/地图/仪表 | 仅安装数据有；classic 模式按存在性处理 |

> 结论：控件种类比"通用 UI 工具包"小得多，主要成本在 **PML 排版 + 文本度量 + 交互状态机**，而不是类体系。

### 2.4 已取证、可直接依赖的行为

来自既有控制台 UI 取证（同一套 `ui::view` / PML / 窗口管理代码）：

- 虚拟屏 **1024×768**、原点左下、y 轴向上；`coords_l/r/t/b` 与 `area_l/r/t/b` 是浮点。
- `ui::view` 的 `id` 用于按 id 查子视图；`layer` 是 z 层；`visible`/父可见性有缓存；`offset(x,y,flags)` 平移 coords/area。
- `p2p_pml` 会作为 PML 视口设置的一个标志传入；非 p2p 的文本/图片按窗口面积缩放。
- 窗口管理器：创建/显示/隐藏、按 `name[:class]` 查找、同组互斥、`topmost`、显示时默认 **锁输入 + 抢焦点**、隐藏时解锁；`window_handler` 单元挂在窗口上，由窗口回调驱动。
- PML 指令集：`img`（`src/width/height/xscale/yscale/color/left/right/top/bottom/kr`）、`ret`、`offset hshift/vshift`、`align hstyle/vstyle`、`font face/spacing/xscale/yscale`、`color value=0xAARRGGBB`、`br offset`、`<VERBATIM>`。
- 位图字体：`/font/<encoding>/{small,middle}.font`，8×9 字形，`vert_span`/`line_spacing` 可从字体头读出；`@@encoding@@` 取自当前语言 `local.def` 的 `encoding:`（zh_cn 为 `bdmu`）。
- 纹理：`material/ui/**` 的 `.mat` → `.tobj` → `.dds`；项目已有 `UiTextureCache.LoadMaterialTexture`，可直接复用。
- 颜色 token：`@@menu_clr@@`、`@@hud_*_clr@@` 等来自 `base/script/local_common.def`（项目已抽取到 `UiPalette`）。
- 文本 token：`@@ui_*@@` 由 `local.def` 提供；项目 `i18n/ui/*.csv` 已保留原 token 键，可直接查。

### 2.5 仍需 P0 补的未知（阻塞项已标记）

| # | 未知 | 影响 | 阻塞 |
|---|---|---|---|
| U1 | 1024×768 虚拟屏 → 实际窗口的变换：等比缩放 + 黑边，还是拉伸？`keep_aspect` 的取值语义？ | classic 在 16:9 下是否变形 | **已定（D4）**：拉伸；`keep_aspect` 只记录，不改变全局拉伸 |
| U2 | `p2p_pml` 的确切分支（1:1 像素 vs 设计分辨率缩放） | HUD 文本大小/位置 | P1 |
| U3 | `fitting: true` 对 `ui::group` 子项的作用（缩放？裁剪？重排？） | 选项页/主菜单布局 | P1 |
| U4 | `value` → `%N` 参数绑定规则（`|` 分隔、空字段、按钮的 `%1`、mission 按钮的 `%0..%7`、banner 的 `%7`） | 所有按钮/banner/任务卡片 | **部分解决**：`%N` 逐个替换与 `|` 分隔已确认；空字段/`value2`/`%7` 来源待截图核对 |
| U5 | 按钮四态选择：焦点 vs 悬停 vs 按下 vs 禁用；`button_type` 的作用；闪烁节奏 | 交互外观 | P2 |
| U6 | 焦点/`tab` 顺序、鼠标命中、键盘事件到动作位的映射 | 可操作性 | P2 |
| U7 | `align` 与文本度量：水平/垂直对齐基准、`br offset`、裁剪、自动换行 | 文本位置/截断 | P1 |
| U8 | `img` 的 `left/right/top/bottom` 是纹理比例还是像素；`xscale=repeat` 的平铺原点 | 边框/背景 | P1 |
| U9 | `ghud` 的 id/name ↔ 玩法字段映射；`ui_gauge`/`ui_map`/`ui_pip` 语义；结算/高分榜在 `ghud` 内的显示流程 | HUD 能否动起来 | P4 |
| U10 | 窗口显示/隐藏/过渡、层排序、模态/互斥细节 | 菜单切换 | P2 |
| U11 | 安装版（2020 汉化增强）与 2007 零售数据的差异范围 | 基准/兼容 | 决策 |

> P0 的做法：静态（REA CLI + 本地反汇编）确认 U1/U2/U3/U4/U7/U8/U10；运行时用原版在 1024×768、1280×720、1280×1024 各截一张主菜单/选项/游戏内图，确认缩放策略；`ghud` 的运行中更新用一次任务录屏/截图序列对照。

---

## 3. 解析方案

### 3.1 解析流水线

```
VFS (/ui/*.sii, /ui/template/*.sii)
        │  SiiNunit（现有通用解析器，UnknownClassUnit 即可）
        ▼
UiDocument  ──  entity map: name → {class, props, children[]}
        │      （my_children[i] 引用解析；缺父/断链容错）
        ▼
UiWindowView  ──  递归建树；coords/area 解码（含 &hex 浮点、NaN 哨兵）
        │
        ├─ look 解析：look_template "txt.3" → TemplateLibrary["txt.3"]
        │       text_common: text = template.text.Replace("%0", valueArgs[0]...)
        │       button: 按状态取 n_pml/s_pml/s2_pml/p_pml/d_pml
        │
        ├─ token 解析：@@menu_clr@@ / @@ui_play@@ / @@encoding@@
        │       colors ← local_common.def / UiPalette
        │       texts  ← L10n（i18n CSV，原 token 键）
        │       encoding ← 当前语言
        │
        ▼
PmlDocument  ──  词法/语法：img/ret/offset/align/font/color/br/VERBATIM
        │
        ▼
Layout  ──  在 1024×768、y-up 的虚拟画布上产出 DrawCommand[]
        │      （image quad / glyph quad / clip push-pop）
        ▼
ClassicWindowCanvas (Control._Draw) ──  坐标变换到 Godot、排序、绘制
```

### 3.2 SII 解析

- 复用 `src/core/fs/SiiNunit`：它已经支持 `ui::window` 这类带 `::` 的类名、`[i]` 数组、`name: N` 计数、`my_children[i]` 引用、`&hex` 浮点（保持原文，由 classic 层解码）。
- 不使用 unit 子类：`UnknownClassUnit` + `rawData` 足够，避免为 15 个 UI 类新增核心类型。
- 解码规则：
  - `coords_*`/`area_*`/`layer`/`id`/`tab` 转 float/int；
  - `&xxxxxxxx` → IEEE-754 float；`&ff7d87d7` 是编辑器写出的"未设置区域"哨兵（有限大负数，不是 NaN），按四角相同/量级异常判为未设置；真正的 NaN（如 `&7fc00000`）同样回退到 `coords`/父级；
  - `area_*` 全 0 也按"未设置"处理（数据里与哨兵混用）；
  - `my_children` 按声明计数 + `[i]` 收集，引用按 unit 名解析；断链/缺失只警告一次。
- 模板文件：`/ui/template/text.sii` 等，键 `txt.N`；字段名即 `text`/`n_pml`/`s_pml`/`s2_pml`/`p_pml`/`d_pml`/`width`/`height`/`margin_*`。
- **`.esc` 只做测试 oracle**：对 2010 未改动的窗口（main_menu/shared_menu/loading/options_menu），把我们的解析结果与 `.esc` 的 entity 树做结构对照（类、coords、look、id、layer）；`ghud`/`mission_selection`/`intro` 的 `.esc` 已过期，不参与对照。

### 3.3 `value` 参数与模板

数据里 `ui::text_common.value` 与按钮 `value` 常见 `"a|b|c"` 形式（任务卡 `"0/normal_a|1|FF|0/focused_a|00|0|0"` 是 7 段，banner `txt.27` 模板有 `%0..%7`）。方案：

- 通用按 `|` 切分，得到 `args[]`；`%N` 用 `args[N]`，缺失为空串；
- 对 `text_common`：若模板只含 `%0` 且 value 不含 `|`，`%0` 就是整个 value；
- 对按钮：`%0` = 显示文本（第一段），其余段按模板语义使用；
- 对 `txt.27`（banner）/`btn.2`（任务卡）/`btn.10`（锁定任务卡）：需要 U4 的精确绑定；
- 转义：数据里未见 `\|`；先按"无转义"实现，P0 若发现转义再补。

> 这条规则是 classic 模式最"脆"的一环。P0 必须用原版截图核对：主菜单 4 个按钮、任务选择首屏、banner。

### 3.4 token 解析顺序

1. `%N` 模板参数替换；
2. `@@encoding@@` → 当前语言 encoding；
3. `@@颜色@@` → `UiPalette`/`local_common.def`；
4. `@@文案@@` → `L10n`（键即原 token，大小写敏感；缺失保留原样并计数）；
5. 剩余 `@@...@@` 原样保留 + 一次性警告（避免刷屏）。

颜色值可能是 `FF000000`（8 位 ARGB）或 `%1FFFFFF`（模板拼接），按 8 位十六进制解析；`color=` 覆盖当前颜色，`<color value=>` 改变后续。

---

## 4. 渲染方案

### 4.1 坐标、缩放与分辨率（U1）

- classic 画布固定 **1024×768、y-up**；所有布局在虚拟画布完成，最后一次性变换到 Godot（y 取反 + 缩放 + 偏移）。
- **已定（D4）：拉伸铺满**。`scaleX = viewportWidth / 1024`、`scaleY = viewportHeight / 768`，不做黑边、不做等比裁剪；`keep_aspect` 先记录到实体上，不改变全局拉伸（若 P2 截图证明某个窗口需要例外，再按窗口覆盖）。
- 保留 `ClassicScaleMode` 枚举（`Stretch` 默认 / `Fit` / `Fill`）便于 A/B 与调试，不把它做成用户选项。
- 不采用"按 1080p 重排"——那是现代 UI 的职责。

### 4.2 PML 排版与绘制

- 词法：`<tag attr=value ...>` + 普通文本；`%N` 已在前面替换。
- 状态：当前颜色、当前字体、当前对齐、光标 `(x,y)`、行高、裁剪矩形。
- 指令：
  - `img`：解析 `src`（material/texture）、`width/height`（目标尺寸或 `stretch`）、`left/right/top/bottom`（裁剪比例，U8）、`xscale/yscale`（`stretch`/`repeat`）、`color`；
  - `ret`：换行（回到行首，y 增加行高）；
  - `offset`：`hshift`/`vshift` 相对移动；
  - `align`：设置后续文本/图片的对齐基准（相对当前区域）；
  - `font`：切换字体、`spacing`、`xscale/yscale`；
  - `color`：设置颜色；
  - `br offset`：换行并附加间距；
  - 文本：逐字符取字形，输出 glyph quad。
- 绘制输出统一为 `DrawCommand`：`ImageQuad`（纹理 + 源矩形 + 目标矩形 + 调制色 + 平铺标志）、`GlyphQuad`、`PushClip`/`PopClip`。这样可用一个 `Control._Draw` 批量画，也便于无头断言。
- 文本度量：按字体的 `advance`/`vert_span` 累加；对齐用区域宽高（`coords` 或 `area`）计算。U7 未定前，先按"区域中心/右边"实现，再用截图校准。
- **`<ret>` 语义**：回到视图原点 `(0,0)`，不是"文本换行"；文本行推进用 `<br>`。按钮模板 `btn.0` 的最后四个 `c01` 角依赖这一点落在 `0/56`，否则会被文本行高推到中间形成黑色/白色方块。
- **颜色语义（已由截图确认）**：`local_common.def` 的 token 是 `AABBGGRR`，渲染前需交换 R/B；否则菜单边框会是棕色而不是截图中的蓝色。
- **`<img>` 裁剪语义（已由数据确认）**：只给 `left`/`right`/`top`/`bottom` 之一时表示"裁掉该比例"（`left=0.5` 保留右半、`right=0.5` 保留左半，垂直同理）；两边都给时表示 0..1 位置区间（`top=0 bottom=1` 全幅，`top=1 bottom=1` 为空）；`left=1 right=0`（或 `top=1 bottom=0`）是数据里的**镜像**请求，用于复用同一个圆角纹理。
- **UI 边框贴图方向**：`c01/h01/v01` 这些边缘 alpha 渐变贴图在共享 `UiTextureCache` 的一次 DDS 垂直翻转之上还需要再翻一次，否则按钮内斜面会上下颠倒（已按截图逐像素确认）；圆角贴图 `corner` 不参与这次额外翻转，镜像由上面的 `left=1 right=0` 表达。
- **`layer`**：缺省为 -1；`ui::group` 按子树最高 layer 参与父级排序（banner 背景 -1、Lamels 1、Shadow 2），否则后声明的背景会盖住前景。
- 性能：HUD 只在快照值变化时重建 `DrawCommand` 列表；静态窗口只建一次。目标 <2 ms/帧、零每帧分配（复用 List）。

### 4.3 字体（关键：不用 TextServer）

- 用 `PrismBitmapFont` 解析 `.font`：字形在 DDS 图集中的 `x/y/w/h/offset/advance`。
- 渲染时画 glyph quad（`DrawTextureRectRegion`），按字体 `vert_span` 排行高、按 `advance` 前进；`xscale/yscale`/`spacing` 直接作用在 quad 上。
- 优点：像素级还原 8×9 位图字体，绕开 Godot 4.8 对运行时构建 `FontFile` 不栅格化的限制（现代 UI 已记录该限制）。
- 回退：
  - 字形缺失（如某语言字符不在 `bdmu`/`cp1252` 图集）→ 用内置 Noto TTF 走 `TextServer` 画该 run，并记录偏差；
  - `led.font`/`number.font`/`editor.font` 同样走位图路径；
  - `mu/*.font` 是键帽/图标字体，按普通字体处理（每个 .font 自带图集）。
- 中文：安装版 `bdmu` 字体有中文图集；零售版没有，classic 中文会大量回退 TTF（偏差需在文档标注）。当前实现：位图字形缺失时用内置 `NotoSansSC-Regular.otf` 画该 run，字号取字体 `vert_span`，保证可读；原版汉化由改过的 exe/字体管线完成，不能靠 `bdmu/middle.font`（只有 158 个码位）复现。

### 4.4 纹理与材质

- 复用 `UiTextureCache.LoadMaterialTexture(matPath)`：`.mat` → `.tobj` → `.dds`，已处理 VFS、DDS 解码、缓存、缺失告警。
- `white.mat` 是纯色矩形：可直接用 1×1 白纹理 + modulate，避免每次采样。
- `xscale=repeat`/`yscale=repeat`：**按源 tile 手动展开**（`ClassicWindowCanvas.DrawTiled`），每个 tile 用 `DrawTextureRectRegion` 绘制并在目标边界裁掉不足一格的部分。不用 `DrawTextureRect(tile:true)`：它配合 `AtlasTexture` 区域采样时会被 clamp，8×8 的 LED 遮罩会被拉成条带；菜单 `h01 xscale=repeat` 的点线也会变成实线。数据里 repeat 多用于 LED 遮罩/背景/点线，tile 数可控（时间屏 180×30 约 92 个 quad）。
- 颜色调制：`Modulate` 用 ARGB；注意原版 DDS 的 alpha 预乘/直通差异（现有 `DdsTextureFactory` 与现代 UI 已验证）。

### 4.5 窗口与输入

- `ClassicWindowManager`：
  - 维护窗口栈（menu/pause/confirm/loading），按 `layer` 排序；
  - 显示/隐藏、同组互斥、`topmost`、可见性缓存；
  - 输入锁：复用 `DebugConsole` 的输入锁思路（打开窗口时锁游戏输入，关闭时解锁；计数式）；
  - 暂停：classic 菜单打开时 `GetTree().Paused` 由场景层决定，classic 不直接改全局暂停（与现代 `PauseMenuOverlay` 一致）。
- `ClassicFocusManager`：
  - 焦点顺序按数据 `tab`（若有）+ 树顺序；`Tab`/`Shift+Tab` 循环；
  - 方向键/Enter/Esc 映射到项目 `InputMap`（`ui_accept`/`ui_cancel`/`ui_up`...），鼠标命中用 `coords` 矩形；
  - 悬停/焦点/按下/禁用四态驱动按钮的 `n/s/s2/p/d` PML；
  - 鼠标坐标从 Godot 视口反变换到 1024×768 虚拟画布。
- 按钮动作：每个窗口适配器注册 `id`/`name` → `Action`；`Enter`/点击只调共享 intent（例如 `UiRouter.Show("options")`、`MissionLaunchFlow.Launch(entry)`、`RouteDriveController` 的暂停/继续），不写玩法逻辑。

### 4.6 每窗口适配器（classic 侧的"业务接缝"）

| 原版窗口 | classic 适配器 | 数据来源 | 行为 |
|---|---|---|---|
| `/ui/main_menu.sii` | `ClassicMainMenuWindow` | 实体 id 100/110/120/130（Play/Options/Quit/About） | 进入任务选择 / 选项 / 退出确认 / Credits |
| `/ui/intro.sii` | `ClassicIntroWindow` | 静态 + 点击/任意键跳过 | 播放/跳过 |
| `/ui/mission_selection.sii` | `ClassicMissionSelectWindow` | `MissionCatalog.MenuEntries` + 任务卡 id 3000..3012、标题 3500..3512、返回 110 | 分页/选中/进入 |
| `/ui/loading.sii` | `ClassicLoadingWindow` | `LoadingProgressHub` | 进度/提示文案/失败态 |
| `/ui/options_menu.sii` + `/ui/options/*.sii` | `ClassicOptionsWindow` | `UiSettings` cvar | 4 个 tab + display/audio/controls/gameplay 控件 |
| `/ui/shared_menu.sii` | `ClassicConfirmWindow` | 调用方传入文案 | 是/否确认（退出、覆盖存档等） |
| `/ui/ghud.sii` | `ClassicGameHudWindow` | `GameHudSnapshot` + `RouteSession`/`VehicleDashboardData` | 线路/下一站/时刻表/乘客/车门/评分/速度/RPM/镜子/地图 |
| `/ui/clock_overlay.sii` | `ClassicClockWindow` | `RouteSession` 时间 | 时钟叠加 |
| `/ui/dialog/msgbox.sii` | `ClassicMessageBox` | 调用方 | 通用提示 |
| （`ghud` 内的结算/高分榜段） | `ClassicResultWindow` / `ClassicHighScoreWindow` | `RouteDebriefing` / `HighScoreTable` | 名字输入、保存、榜单 |

> HUD 的 id↔字段映射（U9）优先用 `name`（`ScoreName`、`ScoreAmount`、`TimeTable0..6`、`NumWait`、`Speed`、`RPM`、`Progress`、`PIP-left/right`、`map` 等）而不是硬编码 id；数据在 2020/2007 两版之间 id 可能不同，name 更稳。P0 需确认原版 handler 对每个字段的写入格式（文本/PML/颜色）。

### 4.7 现代 UI 不做的、classic 也不需要做的

- 3D `ui::portal` 子窗口（`scroll.sii`）可先降级为普通滚动列表；HUD 的 `ui_map`/`ui_pip` 若安装数据存在，分别映射到现有 `RouteMapOverlay` 数据/镜子 SubViewport，不重写 3D。
- 指针/滚动条自绘：用系统光标和 `ScrollContainer` 语义，classic 只保留视觉。

---

## 5. 双 UI 开关与共享层

### 5.1 共享契约（新增 `src/ui/Shared/`）

```text
src/ui/Shared/
  UiStyle.cs          // enum UiStyle { Modern, Classic } + 读/写 g_ui_style + Changed 事件
  IUiScreenView.cs    // Show/Hide/RefreshLocale/BackRequested + CanvasItem Root
  IUiOverlayKit.cs    // CreateHud/CreatePause/CreateMap/CreateResult/CreateHighScore/Ensure*
  UiIntents.cs        // Play/Options/Quit/MissionChosen/Resume/ReturnToMenu 等薄回调
```

原则：
- `Shared` 只依赖 Godot + `src/core`，不依赖具体屏幕；
- 现代屏幕类**不修改**，只让 `UiScreenRegistry` 按风格注册不同工厂；
- 覆盖层（HUD/Pause/Result/HighScore/Map）由场景通过 `IUiOverlayKit` 创建；现代 kit 返回现有类，classic kit 返回 classic 类；
- 场景里对覆盖层的调用收敛到接口方法（`SetController`、`CaptureSnapshot`、`ShowFor`、`HighScoresRequested`、`SuppressFinishPanel`、`Hide`），两侧各自实现。

### 5.2 切换机制

- cvar：`g_ui_style`（String，默认 `classic`，Saved），加入 `ConsoleCvarDefaults`。
- 本机开关：`ui.local.cfg`（也接受 `local.cfg`，git-ignored）写 `style=modern` 才启用现代 UI；在项目根、exe 目录、cwd、`user://` 依次查找。
- 环境变量：`BUSDRIVER_UI_STYLE=classic|modern`（测试/截图/无头覆盖，不写盘）。
- 控制台：`uset g_ui_style classic` 即可；另加项目扩展命令 `ui_style [modern|classic]`（走 `DebugConsole` 模块注册，不改原版 `ui` 命令语义）。
- Options → Display 增加一行「界面风格 / Interface style」：Modern / Classic；写入 cvar + `SaveConfig()`；提示"切换后立即生效，当前任务中的覆盖层会重建"。
- 生效时机：
  - 菜单：`UiStyle.Changed` → `UiRoot` 销毁当前屏、按新风格重建（保留路由 id）；
  - 游戏内：场景监听事件，重建 HUD/暂停/结算/地图覆盖层；若正在 Loading/结算动画中，延迟到下一次稳定状态；
  - 控制台/编辑器不受影响（始终现代/自定义）。
- 默认 `classic`（原版前端）；`modern` 是可选模式，需 `ui.local.cfg` 的 `style=modern`、`BUSDRIVER_UI_STYLE=modern` 或 Options/控制台显式切换。

### 5.3 数据缺失回退

启动时探测 `/ui/main_menu.sii` 与 `/ui/template/text.sii`：
- 存在 → classic 可选；
- 缺失 → 强制 modern，记录一次 `[ui] classic UI unavailable: ...`，Options 中该项置灰；
- 纹理/字体缺失 → 单项占位 + 一次性警告，不影响整屏。

### 5.4 逐面切换（可选，非首版）

首版只做全局开关。若后续需要「菜单经典 + HUD 现代」，把 `UiStyle` 扩展为 `UiSurfaceStyles`（`menus/hud/overlays`），共享层不变；首版不做，避免测试矩阵爆炸。

---

## 6. 冗余判断（直接回答）

### 6.1 分层判断

| 层 | 现代 UI 已有 | classic 需要 | 是否冗余 | 结论 |
|---|---|---|---|---|
| 玩法数据（任务、线路、站点、评分、存档、车辆） | 有 | 同样数据 | **是** | 共享，不复制 |
| 屏幕流程/路由（主菜单→选关→加载→HUD→结算） | 有 | 同样流程 | **是** | 共享 `UiRouter`/`MissionLaunchFlow`/intents |
| i18n/颜色/音频/cvar/控制台 | 有 | 同样 | **是** | 直接复用 |
| 布局数据（SII 实体树/模板/坐标） | 无（手写 Control） | 需要 | 否 | 新增解析层 |
| PML 排版 + 位图字体 + 纹理拼贴 | 无 | 需要 | 否 | 新增渲染层 |
| 控件状态机/焦点/窗口管理 | Godot 内建 | 需要自绘 | 否（但可借鉴） | 新增交互层 |
| 每屏适配器（按钮→动作、HUD→快照） | 现代屏幕内已有 | 需要薄适配 | 部分冗余（约 20–30% 逻辑重复） | 只写绑定，不写玩法 |

### 6.2 结论

- **作为"功能"它是冗余的**：classic 不增加任何玩法能力，只是另一种表现；若目标只是"看起来复古"，用现代 UI + 原版 DDS/调色/布局近似，成本约 1–2 周，是 classic 的 1/4–1/5。
- **作为"原版数据驱动的布局/渲染"它不冗余**：只有它能在不手写每个坐标的情况下复现 1024×768 原版布局，并随 mod/汉化数据变化；如果验收标准包含"原版布局/原版 UI 数据"，这就是唯一路径。
- 因此建议：**先做 MVP 纵切证明价值**（主菜单 + 暂停 + HUD 静态），再决定是否扩展到全部界面；不要一开始就承诺 21 个窗口。

### 6.3 成本对比

| 方案 | 工作量 | 保真度 | 维护成本 |
|---|---|---|---|
| A. 现代 UI + classic 皮肤（纹理/颜色/字体近似） | 1–2 周 | 中（布局仍是现代） | 低 |
| B. classic 运行时（本方案） | 9–12 周（乐观 7–9） | 高（数据驱动布局） | 中高（两套表现层） |
| C. 只做 classic 菜单，HUD 保留现代 | 3–4 周 | 中高 | 中 |

---

## 7. 是否单独拆开（直接回答）

**是，先在代码层拆开；暂不拆 csproj。**

### 7.1 目录与命名空间

```text
src/core/ui/classic/           # 纯数据层（无 Godot，进 Smoke 回归）
  ClassicUiValue.cs            # &HEX 浮点、引号、value 分段、%N 替换
  ClassicUiEntity.cs           # 实体 + coords/area（哨兵/NaN 处理）
  ClassicUiDocument.cs         # SII → 视图树 + handler/missing refs
  ClassicUiTemplates.cs        # /ui/template/*.sii → txt.N/btn.N/...

src/ui/
  Shared/                     # 契约（§5.1）
  Classic/
    Data/                     # Godot 侧的 token/纹理/字体桥接
    Pml/                      # PmlLexer, PmlParser, PmlLayout, DrawCommand
    Render/                   # ClassicWindowCanvas, GlyphAtlas, ClassicTextureCache
    Input/                    # FocusManager, HitTest, KeyMap
    Windows/                  # 每窗口适配器（§4.6）
    ClassicUiKit.cs           # 实现 IUiScreenView/IUiOverlayKit
    dev/                      # ClassicUiSmokeTestScene / capture
```

- 命名空间：核心数据层 `BusDriver.Core.Ui.Classic`，Godot 层 `BusDriver.UI.Classic`（与现有 `BusDriver.UI` 一致；不用文档里旧称 `BusDriver.Game.UI`）。
- 依赖规则：
  - `src/core/ui/classic/` 禁止 `using Godot`（与 `src/core/` 全局约束一致），可被 Smoke 直接链接；
  - `BusDriver.UI.Classic` 可依赖 `Shared`、`src/core/**`、`L10n`、`UiL10n`、`UiPalette`、`UiTextureCache`、`DdsTextureFactory`；
  - `BusDriver.UI.Classic` **不得**依赖 `src/ui/Menus|Hud|Pause|Results|Map|MissionSelect|Options|VehicleSelect` 的具体类；
  - 现代 UI **不得**依赖 `Classic`（只依赖 `Shared`）。
- 用一条无头边界测试扫描 `src/ui/**/*.cs` 的 `using`/类型引用，命中即失败；同时纳入 code review checklist。

### 7.2 为什么现在不拆 csproj

Godot 单工程默认编译目录下所有 `.cs`；拆独立项目需要：
- 主 csproj 排除 `src/ui/Classic/**` + `ProjectReference`；
- 所有共享类型 `public` 化、内部可见性用 `InternalsVisibleTo`；
- 无头 Smoke 项目也要决定是否链接 classic（纯数据层在 `src/core/ui/classic/` 已自动进 Smoke；Godot 渲染层仍无法进 Smoke）。

在 classic 尚未证明价值前，这会把构建复杂度提前引入。**升级条件**（满足任一即拆）：
1. classic 代码 > 8–10k 行；
2. 需要"导出包不含 classic"或按平台裁剪；
3. classic 需要独立测试工程/独立程序集边界；
4. 两套 UI 由不同人维护。

### 7.3 数据隔离

- 所有原版数据只经 VFS 读取，不复制进仓库；
- classic 相关测试夹具用内联 SII 字符串（`SiiNunit.ParseText`）或 `config/` 覆盖层，保证无 base 也能单测；
- 截图/对照产物放 `recon/`（不入库）。

---

## 8. 阶段计划与工作量

| 阶段 | 内容 | 交付/验收 | 估算 |
|---|---|---|---|
| P0 取证 | U1–U4/U7/U8/U10 + 原版截图（1024×768/1280×720/1280×1024）+ `ghud` 更新序列 | 取证记录；缩放/参数/对齐结论；主菜单基准图 | 3–5 d |
| P1 解析+模板 | `UiDocument`/`TemplateLibrary`/token/`value` 参数；`.esc` oracle 对照 | 解析全部窗口无异常；main_menu 树与 `.esc` 结构一致（2010 窗口） | 8–10 d || P2 PML+绘制+字体 | 词法/布局/DrawCommand；位图字体 glyph；纹理/平铺/裁剪 | 主菜单静态渲染截图；与基准图对照通过阈值 | 5–7 d |
| P3 交互+窗口 | 焦点/Tab/鼠标/四态按钮；窗口显示隐藏/互斥/输入锁 | 主菜单可键盘/鼠标导航；Esc/确认 | 4–5 d |
| P4 菜单屏 | main/intro/loading/options/shared/msgbox | 12 语言实例化无异常；选项 cvar 双向 | 6–8 d |
| P5 任务选择+HUD | 任务卡分页/选中；HUD 快照绑定（名字/Id） | 选关→加载→HUD 全链路；`RouteDriveTest` 不回归 | 8–10 d |
| P6 结算/高分/地图/时钟 | ghud 内结算段、名字输入、榜单、clock、map/pip | 完成一次任务并保存/读榜 | 5–7 d |
| P7 开关+QA | `g_ui_style`/Options/控制台/环境变量；分辨率矩阵；截图对照；回归 | 双风格回归全绿；classic 截图矩阵 | 5–7 d |
| **合计** | | | **44–59 d（约 9–12 周）** |

> 注：上表偏保守（含 P0 与 QA）。若 P0 证明 PML/文本度量比预期简单，可压到 7–9 周；反之若 U4/U9 复杂，P5/P6 会超。
> **MVP 建议**：P0 + P1 + P2 + P3 + 主菜单/暂停 = 3–4 周，先验证"值不值得"。

### 8.0 当前进度（2026-12-03）

- **P0（部分）**：已确认运行时加载 `.sii` 与 `/ui/template/*.sii`（非 `.esc`/`.def`）；`%N` 由模板参数逐个替换、`|` 为 `value` 分隔符（参数来源/空字段仍待截图核对）。U1 由决策 D4 锁定为拉伸。
- **P1（数据层）**：`src/core/ui/classic/` 已落地 `ClassicUiValue` / `ClassicUiEntity` / `ClassicUiDocument` / `ClassicUiTemplates`；`--classic-ui-tests` **70 checks PASS**（含真实 `main_menu.sii`、`ghud.sii` 与 5 个模板脚本：窗口/实体数量、全部 `my_children` 引用、全部 `look_template` 命中、`&HEX`/area 哨兵、PML 图像/对齐/裁剪/镜像/颜色）。token 颜色/文案解析与 `.esc` oracle 对照尚未做。
- **P2（主菜单纵切）**：新增 `ClassicPmlLayout`（PML 词法/布局/DrawCommand）、`ClassicUiAssets`（材质/位图字体缓存）、`ClassicWindowCanvas`（1024×768 拉伸绘制、位图字形、缺失字形 TTF 回退）、`ClassicUiTokens`（颜色/文案/encoding）、`ClassicMainMenuView`、`scenes/dev/ClassicUiPreview.tscn`。
  - 验证：`BUSDRIVER_CLASSIC_SELFTEST=1` → `ClassicUiPreview PASS (77 commands)`；`BUSDRIVER_CLASSIC_CAPTURE` 在 1024×768 下输出主菜单（en_us / zh_cn）；与 `recon/ui-origin/主菜单.png` 并排对照，四个按钮与 SCS SOFTWARE banner 的位置/尺寸一致。
  - 已确认的渲染语义：颜色 token 是 **AABBGGRR**（需交换 R/B 才得到截图中的蓝色，而非 `local_common.def` 字面棕色）；`value` 的 `|` 参数逐段替换；`<img>` 单边 `left/right/top/bottom` 是**裁掉该比例**（`left=0.5` 保留右半），双边是 0..1 位置（`top=0 bottom=1` 全幅、`top=1 bottom=1` 空），`left=1 right=0` / `top=1 bottom=0` 表示**镜像**；`layer` 缺省为 -1，组按子树最高 layer 排序。
- **按钮边框素材（2026-12-04 修正）**：按钮边框确实来自原版素材（`btn.0` 的 `c01/v01/h01` + 背景 `ui::text` 的 `corner/white`），但此前有三处用错：① `c01/h01/v01` 是 alpha 渐变，共享 `UiTextureCache` 已翻一次 DDS，还需再翻一次，否则内斜面上下颠倒；② 单边 `left/right` 是裁掉比例而非保留比例；③ `<ret>` 被当成文本换行，导致 `c01` 角被推到按钮中部，形成一黑一白两个 8×8 方块。修正后逐像素采样与基准一致（上/下/左/右渐变 82→250、蓝框 76/96/130），方块消失。
  - 已知偏差：3D 背景与顶部点阵横幅不属于 `/ui` 数据（由场景/3D 物体提供），预览只画 UI；`ban_edge` 是黑底 alpha 条，当前 DDS 路径解码成白色，暂跳过；中文用 Noto 回退（原版汉化由改过的 exe/字体渲染，数据里的 `bdmu/middle.font` 只有 158 个码位）；banner 贴图版本随安装数据（2007 为 SCS SOFTWARE，部分 2020 包为 WWW.SCSOFT.COM）。
- **P3（交互，主菜单）**：`ClassicMainMenuView` 改为控制器：收集 4 个菜单按钮（排除 banner 的 `Detector` 命中区），按 `id` 排序；`ClassicMenuButton` 负责 `n/s/p/d` look 字段选择；键盘方向键/Tab/Enter/Esc、鼠标悬停/按下/释放；About 打开原版隐藏的 Credits 组作为模态层（按钮全部 Disabled、Esc 关闭、输入被锁定）。
  - 验证：`ClassicUiPreview PASS (77 commands, 4 buttons)`；headless 自检额外断言 Tab 移动焦点、Enter 产生 action、Credits 命令数增加、Esc 关闭；`BUSDRIVER_CLASSIC_SHOW_CREDITS=1` 截图 `_out-main-credits2.png`。
  - 顺带修正 PML 多行文本：`vstyle=center/bottom` 现在按 `<br>` 行数估算整块高度后锚定，Credits 名单不再叠成一行。
  - **焦点显示（2026-12-04 修复）**：`btn.0` 的四个 look 字段内容相同，原版焦点是把按钮**第一层背景填充**换成选择色 `menu_but_clr_s`（交换 R/B 后为浅蓝），两条白色高光带与文字保持 `menu_but_clr_n`；`ClassicUiTokens.ApplySelectedBackground` 负责这次替换，`ClassicMainMenuView` 对 `Focused`/`Pressed` 应用。默认进入（含重进主菜单/重新 Show）焦点回到 Play；方向键按原版 2×2 网格（Play↔Quit、Play↔Options、Quit↔About，边缘不环绕），鼠标 hover 走 `_GuiInput` 命中按钮即聚焦。`ClassicUiPreview` 现 **272 checks PASS**（新增初始 Play/焦点色/四方向/鼠标 hover/重进复位断言）。
- **P4（菜单屏，2026-12-04）**：新增通用 `ClassicWindowView`（多文档组合、按钮/滑条/`frame_common` 渲染、焦点/鼠标/滑条拖动、按子树最高 layer 排序）、`ClassicScreenHost`（main/options/intro/loading/shared/msgbox 的 screen factory 与动作路由）与 `ClassicOptionsView` + `ClassicOptionsSettings`。
  - 选项屏把 `options_menu.sii` 壳与一个子页脚本组合渲染；Tab 页切换重建组合但复用壳文档；选中页把按钮背景 token 替换为原版高亮青色（原版 handler 的选中态不在数据里，且不能覆盖文字）。Display/Audio/Controller/Gameplay 四页的数值与箭头绑定到 `r_mode/r_fullscreen/r_msaa/g_quality/g_reflection/r_texture_detail/r_anisotropy_factor/s_*/i_*/g_joy_*/g_lang/g_show_map_classic/g_mph/g_clock_24/r_path`，写入后立即回读（不自动写盘；`Apply`/`Start` 才保存）。
  - Keyboard 页 13 行原本由原版 handler 填动作与按键；classic 后端按项目 InputMap 的动作表填只读标签与主/备用键，布局仍完全来自数据。
  - `canvas` 增加 `frame_common` 的 `frm.N` → c01/h01/v01 PML 生成、`<img>` 的 vstyle 对齐、颜色 `0x` 前缀与 AABBGGRR 交换；`ClassicUiEntity.TryGetArea` 拒绝零宽/零高的退化 area（选项按钮的 `area_l/r=0, area_t/b=-64`），回退到 coords。
  - 验证：`--classic-ui-tests` **132 checks PASS**（真实 options 壳 + 5 页解析、frame PML 8 px 内描边四角/两边/颜色、screen catalog）；`ClassicUiPreview PASS (238 checks)`（12 语言 × 10 屏实例化、Tab/Enter/Credits、选项 cvar 回读、Esc 返回选项、退出确认/消息框动作）；主菜单截图与 P3 逐像素一致；截图 `_out-options.png`、`_out-audio.png`、`_out-keyboard.png`、`_out-controller.png`、`_out-quit.png`、`_out-msgbox.png`、`_out-intro.png`、`_out-loading.png`。
  - 已知偏差：① 选项页顶部中央的 SCS banner 不在 `options_menu.sii` 数据里（原版 handler 复用/移动主菜单 banner），classic 选项预览暂不画；② Keyboard/Controller 的按键/轴标签为只读，重绑定未做；③ Gameplay 页没有对应 Tab 按钮（原版未暴露），且其黑色文本落在黑背景上，仅作实例化/结构覆盖；④ Display 页分辨率/全屏/MSAA 等只写 cvar，不即时改窗口（P7 接 Apply）；刷新率无 cvar，按显示设备当前值做会话内选项；⑤ msgbox 使用示例文案（原版数据只给三个按钮槽，文本由调用方提供）；⑥ 按钮闪烁/音效与通用窗口栈（队列多个覆盖层）仍在 P7。
- **P5（任务选择 + HUD 纵切，2026-12-04）**：新增 `ClassicMissionSelectView` 与 `ClassicHudView`。
  - 任务选择：读取 `mission_selection.sii` 的六列任务槽，按 `MissionCatalogEntry.Tier/Rank` 填入真实任务；卡片图标来自 `vehicle_data` 的 `busico_<vehicle>.mat`，标题/简介走 `short_desc/long_desc` inline token，左侧高分行读 `MissionSaveStore`。**列展开/收起与独立焦点（2026-12-06 修复；2026-12-07 方向修正）**：原版任务列（Bottom 组，含六列与底部页签）从下侧边缘向上滑入/向下滑出，详情/地图（Center1/Center2）从左侧边缘向右滑入/向左滑出；卡片宽度仍是数据里的 108（首列 86），不做 160 缩放；当前列按作者坐标展开，其他列隐藏为列槽，左右/PageUp/PageDown/鼠标列槽切换。任务列表与 Start/Back 是两个独立焦点组：方向键只在任务列表内移动，卡片上按 Enter 直接开始当前任务，不必先把焦点移到右上 Start；鼠标点击卡片仍只做预览选择。任务卡焦点沿用主菜单的“首层背景换选择色、白色高光带保留”规则，`btn.2` 焦点取 `s2_pml`。**任务槽/星级（2026-12-06 修复）**：每列 6 个任务行；第 6 行在列收起时作为底部列标签，展开时仍是可选中任务。没有任务的槽保留 `btn.14` 空卡，避免列内出现空洞。星级按存档分数：未玩过 `btn.14` 无星；1..1111 分 `btn.2` 灰星；>1111 分 `btn.15` 金星。地图下方 `Icons` 行按任务 `icons[]` 画 `/material/ui/icon/*.mat`，并显式放在地图框之后避免被面板背景盖住。**补间/文字（2026-12-06 修复；2026-12-07 方向修正）**：列切换按原版 0.35 s `3t²−2t³` smoothstep：任务列从下侧边缘向上移入（+532→0），详情/地图从左侧边缘向右移入（−400→0）并同步归位；地图裁切同步做 0.35 s smoothstep 插值；介绍文字按 `small.font` 实际字宽在 374 px 内自动换行；底部列标签加 4 px `hud_front_clr` 蓝色描边。**小地图**：`mission/map.mat` 按任务 `overlay_offset_x/y` 裁切到任务区域（保持面板纵横比），`/material/ui/mission/<id>.mat` 路线纹理按原 offset/尺寸叠加，不再整图拉伸；`ClassicUiPreview` 增加独立焦点、Enter 开始、上下方向、六任务行/宽度、星级、补间、文字、地图命令和图标断言（当前 336 checks）。
  - HUD：读取 `ghud.sii`，`ClassicHudView.Apply(GameHudSnapshot)` 驱动 `TimeLeft/Time/TimeTable0..6/NumSit/NumStand/NumWait/ProgressNum/TotalScore/Speed10/Speed1/ScaledMessage`；隐藏 `MissionEnd/HiScore/BusStop/PIP-*` 与 `Messages` 内的结束确认弹窗（只保留消息条）。`map` 组只在原版 `g_show_map` 开启时显示（见下方 P6 小地图）。
  - 顺带修正 PML 的裁剪语义：`left/right/top/bottom <=1` 仍按纹理比例，`>1` 按源像素（HUD `barrel.mat` 的 `top=41 bottom=2`），并修复 `area` 零宽、按钮 inline `n_pml`、颜色 `0x` 前缀与 token 大小写回退。
  - 验证：`ClassicUiPreview PASS (336 checks)`（含 mission-select / HUD 快照更新断言）；`ClassicUiTests 132 checks PASS`（含 `frame_common` 四角 0.5 象限断言）；截图 `_out-missions.png`、`_out-hud.png`。
  - 已知偏差：任务选择顶部 banner 与 HUD 顶部中央 banner 仍受共享 banner 数据/纹理限制；任务卡只显示车型图标（原版 handler 的额外状态文字未填）；HUD 顶部计分栏已接真实分数（2026-12-07，见下方 P6 实时仪表条目）；HUD 的 ghud 结束/高分/PIP 段留 P6，左下角小地图已按 P6 条目实现。**GHUD 底栏角饰（2026-12-04 修正）**：面板圆角来自原版 `<img corner.mat>` 的 8×8 四分之一遮罩，面板 blue fill 本来就按 8 px 错位铺满（`<offset hshift=8>` 会把 `vshift` 归零），不需要补丁；此前“把 fill 与角饰求并集”的 HUD 专用补丁反而盖掉了圆角并放大得到处都是的黑块，已删除。底栏/仪表周围的 `frame_common` 阴影是 **8 px 内描边**（四角各取 16×16 `c01` 的一个 0.5 象限，`h01/v01` 各取半条），此前画成整张 16×16 `c01`，中心亮点落在面板内 8 px 处形成菱形黑斑并向内越界 8 px；同时 GHUD 曾单独关闭 `c01` 的额外垂翻，阴影上下颠倒。现统一按 `btn.N` 边框的象限/半条组合，并恢复额外垂翻。
  - **LED 遮罩层级（2026-12-04 核对）**：时间屏与数字速度屏的 `Light mask`（`grid.mat`）在原数据里是 **layer 3**，数字 `TimeLeft`/`Speed10`/`Speed1` 是 **layer 2**，即遮罩确实画在数字之上；复刻的 `SortByLayer` 顺序一致。此前观感不符来自 `xscale=repeat` 的 8×8 tile 用 `DrawTextureRect(tile:true)` + `AtlasTexture` 时被 clamp 成宽条带，不是 z 层反了；`ClassicWindowCanvas.DrawTiled` 改为按源 tile 手动展开后，时间/数字速度的规则点阵与原件一致，选项页 `h01 xscale=repeat` 分隔线也从实线恢复为原点线。
- **P7（部分，2026-12-04；默认切换 2026-12-07）**：新增持久化 cvar `g_ui_style`（现默认 `classic`，`modern` 为手动开启，`ConsoleCvarDefaults`）与 `UiStyle`（`BUSDRIVER_UI_STYLE` 开发覆盖、`ui.local.cfg`/`local.cfg` 的 `style=modern` 本机开关、缺 `/ui/main_menu.sii` 时回退 modern）；现代 Options → Display 增加 “INTERFACE STYLE” 选择；`UiRoot` 在 classic 时把初始屏换成 `ClassicUiScreen`（`ClassicScreenHost` 的主菜单→任务选择→选项→Clock，任务经 `MissionLaunchFlow` 启动），并打印 `[ui] initial screen: … (style=…)` 便于确认；`RouteDriveTest` 在 classic 时隐藏现代 `RouteHud` 并挂 `ClassicHudOverlay`（读取 `GameHudView.LastSnapshot` 驱动 ghud 渲染），默认 classic 下 `RouteDriveTest PASS` 已复跑。经典结算页已接入（见 P6 结算行）；待做：暂停/地图的 classic 覆盖层、12 语言 × 分辨率截图矩阵与双风格回归。

- **P6 结算页（2026-12-04）**：新增 `ClassicResultView` + `ClassicResultOverlay`，直接渲染 ghud.sii 的 `MissionEnd` 子树（只隐藏该子树以外的 HUD 实体）：四行双列结算（乘客/准点/驾驶奖励/驾驶罚分）、`Total Score`、标题 `@@ui_accomplished@@`、六行 `txt.20` 高分榜，以及原版 `inp.0` 名字输入行。数据来自 `RouteDebriefing`/`Controller.SaveRank`/`MissionSaveStore`；保存仍走 `RouteDriveController.SubmitPlayerName`（正分才入库、空名 `NoName`、六槽插入规则），Enter 提交/Esc 离开，预览可无控制器显示。`ClassicUiPreview` 新增 `SCREEN=result`（261 checks，含总计/乘客/准点/罚分/高分行参数/名字输入）；`BUSDRIVER_UI_STYLE=classic BUSDRIVER_ROUTE_SELFTEST=1` 的 `CheckFinalScoreDisplay` 改为按风格读取 `ClassicResultView.TotalId`，实跑 `RouteDriveTest PASS`。已知偏差：行 1 标签 `Passengers Transported` 在当前位图字体度量下比原版列宽（与计数器轻微重叠，属字体 advance 问题）；结算面板保持原版右侧坐标、不额外加全屏 scrim；暂停/地图仍未 classic 化。

- **P8 启动动画 / 加载动画（2026-12-06）**：把原版的两段 UI 动画从 `intro.sii` / `loading.sii` 数据驱动地复刻到运行时。
  - **基础设施**：`ClassicWindowView` 增加按实体（含整棵子树）的运行时状态 `OffsetX/OffsetY/Alpha/Hidden/TextOverride`，`Walk` 时向下累加；`ClassicDrawCommand` 增加 `Translated` / `WithAlpha`。这样位移（原版 `moving_group` 的 `3t²−2t³` 插值）、整树淡化、以及「给全屏贴图换 `AARRGGBB` 颜色」三种原版动画原语都能直接作用于脚本实体，不需要另写渲染器。
  - **开场序列** `ClassicIntroSequenceView`：读 `/ui/intro.sii`，按原版状态机播放 Rating 卡（若 `rating.mat` 存在）→ Brand 卡（若 `brand.mat` 存在）→ 白场过渡到 SCS splash → 停留（任意键跳过）→ 白场盖住 splash → 顶部黑条滑入 + 标题组（bus/towers/game logo）错峰滑入 → 再停留（任意键跳过）→ 黑场 → 淡出本层露出主菜单；Escape 全程跳过。元素 id、图片、文本全部来自脚本，计时常量集中在视图内（1.5 s 淡场/停留、2.0 s 停留、2.0/2.1/2.5 s 标题滑入、0.35/0.5 s 菜单淡入）。两处与原版对齐的细节：① 白场淡出时静态背景组 `Bcg` 与 SCS splash 在**白色遮罩下面**先显示，遮罩退去是“显出 splash”，不是先露出空背景再弹出 splash；② 标题组的滑入目标按**绝对 1024 坐标**（bus 258、towers 382、game logo 720）换算成相对脚本 `coords_l` 的偏移，停下时落在作者坐标上而不是右移一个设计宽度。`UiRoot` 在真实主场景的同帧把它挂在菜单层之上（菜单先在下面建好，不会先闪一帧）；dev 场景/截图/无头默认不播，`BUSDRIVER_UI_INTRO=1` 可强制，`g_intro 0` 或 `BUSDRIVER_UI_INTRO=0` 关闭；同进程内开场完成一次后锁定（`UiRoot.StartupIntroCompleted`），从结算返回菜单（重载 `UiRoot.tscn`）不会重播。
  - **加载画面** `ClassicLoadingSequenceView`：读 `/ui/loading.sii`，复刻原版：全屏 splash 组与顶部文本组从两侧 0.7 s 滑入；splash 从 `splash/01..04.mat` 随机、hint 从 `@@ui_hint0..15@@` 随机（可注入种子）；加载中显示 `@@ui_loading@@`；完成后切成 1 Hz 闪烁的 `@@ui_press_any_key@@`；任意键 → 两组 0.7 s 滑出后关闭。`LoadingOverlay` 在任务启动时默认用这套画面（`ClassicModeOverride=null`），失败时复用原窗口显示错误文案；无头/`BUSDRIVER_LOADING_AUTO=1`/`g_loading_press_key 0` 时自动收起（0.9 s + 0.7 s），窗口化时按原版等待按键。`BUSDRIVER_LOADING_CLASSIC=0` 可退回现代 `LoadingView`（`UiLoadingPreview` 用 `ClassicModeOverride=false` 保持其 52 checks 针对现代视图）。
  - **音乐** `UiMusic`：SCS splash 出现时（原版 state 13）开始播放 `/sound/music/intro_music.ogg`（Rating/Brand 卡保持静音，与原版一致），并**继续作为首次启动前端的背景音乐贯穿主菜单与任务选择，直到任务启动**；只有从驾驶状态返回菜单（结算/暂停退出后重载 `UiRoot.tscn`）才播放 `/sound/music/menu_music.ogg`，之后菜单/任务选择继续沿用该 cue，直到下一次任务启动淡出（`MissionLaunchFlow`；失败重试回菜单恢复菜单 cue）。两条 OGG 均设为循环（`Loop=true`），经 `GamePaths.Vfs` 读取并缓存在 `MusicPlayer`（`Music` 总线，受 `s_music_*` 控制）；缺数据/无音频设备时安全 no-op。原版 OGG 带一条非标准注释（`Sony Ogg Vorbis 1.0 Final`），Godot 解码时会打一条无害 warning。
  - **任务选择页滑入/滑出（2026-12-07）**：`ClassicMissionSelectView` 按原版转场播放：任务列块（Bottom 组 10，含六列与底部页签）从下侧边缘向上移入（屏幕 Y 1070→692，0.35 s），详情与地图（Center1/Center2，组 30/35）从左侧边缘向右移入（X −400→0，0.35 s）；Top1/Top2 按钮保持静止。切换到其他任务列时使用同一方向：新列从下方 +532 升到 0，详情/地图从 −400 归位，0.35 s smoothstep。退场反向（列向下、详情向左），完成前不切屏，之后才触发 `MissionChosen`（开始）或 `BackRequested`（返回），由 `ClassicUiScreen._Process → ClassicScreenHost.Tick` 每帧推进。布局回归用的 `ClassicUiPreview` 通过 `PanelAnimationEnabled=false` 保持同步断言（列切换仍走真实垂直补间）；入场/退场由 `ClassicSequenceTest` 确定性覆盖。**全高裁切哨兵（2026-12-07）**：覆盖层为 1024 且 `overlay_offset=0` 的任务（long1/long2/long4/long5/long6/schoolbus4）裁切参数恰好是 `top=1 bottom=0`，而 PML 把这个组合当作“镜像原图”的哨兵（角饰纹理使用）；此前底图因此被翻成北向上、覆盖层仍是南向上，任务选择页看起来底图反了。现在全高裁切不再输出 `top`/`bottom` 属性（直接使用整张纹理高度），只保留 `left`/`right`；`ClassicSequenceTest` 新增 long1 底图 `FlipY=false` 与全高断言。
  - **验证**：新增 `scenes/dev/ClassicSequenceTest.tscn`（`BUSDRIVER_CLASSIC_SEQUENCE_SELFTEST=1`，**86 checks**）覆盖 draw command 变换、`ui.local.cfg` 解析、任务选择页任务列/详情的下→上、左→右转场与退场、任务地图全高裁切不被镜像、开场全部相位/跳过/白场下的 splash 可见性/标题最终落点、加载随机图与提示、滑入滑出中点、闪烁、自动收起、`UiRoot` 接线（含开场不重播）与 `LoadingOverlay` 集成、intro cue 贯穿首次前端直到任务启动、menu cue 仅在从驾驶返回菜单时启动；`BUSDRIVER_CLASSIC_SEQUENCE_CAPTURE=<png>` + `_STAGE=rating|splash|splash-fade|title|title-final|menu|loading|loading-ready` 可窗口化截图。回归：`UiSmokeTest 112`、`ClassicUiPreview 334`、`UiLoadingPreview 52` 全 PASS。说明：当前 `base/` 解包里 rating/brand 材质在 `rating_/`、`brand_/` 目录（脚本引用 `rating/`、`brand/`），因此按原版规则「材质不存在就跳过该卡」处理——这是预期行为，不是偏差；`loading.sii` 的 splash 实际是本地化版本的 01–04 图。

- **P6（部分，2026-12-04）**：新增 `ClassicClockView`（`/ui/clock_overlay.sii` + `led.font` 大号时钟），`ClassicUiPreview` 的 `SCREEN=clock` 可截图；任务选择左侧 3 行高分读 `MissionSaveStore`；HUD 已驱动时间/乘客/速度/得分。结算/名字输入/保存/高分榜仍复用现代 `ResultOverlay`/`HighScoreOverlay`（功能完整、皮肤未 classic 化）；ghud 内的 `MissionEnd`/`HiScore` 段与 pip 仍隐藏。另修复 GHUD 左上角 `FaceOverlay` 黑色 64×64 quad：它是 handler 动态调制的遮罩，静态 HUD 已隐藏。底部面板四周黑块已随 `frame_common` 内描边与圆角遮罩的正确铺法消失，原“面板同色补丁”已删除。

- **P6 原版左下角小地图（2026-12-07）**：`ghud.sii` 的 `map` 组（204×204，含原版边框、`light_field` 底纹、网格遮罩、距离标签和三个 barrel 数字槽）由 classic 专用 cvar `g_show_map_classic` 控制，**默认开启**；`ClassicOptionsSettings` 的 Gameplay 页已绑定该 cvar，暂停中修改也会在恢复后即时生效。现代全屏地图继续使用 `g_show_map`（默认关闭），两套开关互不干扰。
  - **数据层**：`ClassicHudOverlay` 接收 `RouteDriveController` 与 `RoadMapData`，`ClassicMiniMapPainter` 在 `ui_map_overlay` 的作者矩形内实时绘制；地图**南向上**（与 `mission/map.mat` 原版贴图和任务选择地图一致：world +X → 右、+Z → 下），以公交车为中心，随车滚动、不旋转。**视野距离按原版**：常态 960 m 宽（480 m 半径，192×156 内容区对应约 780 m 高）；车速超过 40 km/h 时以 60 zoom units/s 平滑放大到 1056 m 宽（528 m 半径），低于阈值再平滑收回。
  - **路线/标记**：原版把当前视野内的道路网格作为地图底图，`ui_map_overlay` 只叠加站点与车辆箭头；移植端对应地取 `RoadMapData` 中**当前视野内的全部道路中心线**，按原版黄色串珠样式（深色描边 + 黄色线 + 暗色间隔点）绘制；带 `Road.Terrain` 标记、没有 `road.def` 路面材质、或原版 “Show in ui map” 未勾选（反相位已置位）的道路跳过，不画“幻影路”。`RoadMapData.Prefabs` 的路口/停车场多边形按视野裁剪、三角化后**完整填充亮黄色**，并在道路之后绘制以盖住路口缺口；保留细描边避免糊成一片。无道路数据时退回站点直线。站点画白色圆点、下一站金色高亮；车辆用绿色三角箭头，方向取车体 `+Z`。
  - **距离读数**：`DistanceToNextStop` 换算为 km，按整数/十分位/百分位填入 `2020/2010/2000` 三个原版数字槽；`txt.6` 的 barrel 条带在移植端改为白色数字格 + `number.font`，小数点仍由原数据的 4×4 白色元素绘制。
  - **层级/共存**：`ClassicDrawCommand` 新增 `MiniMap` 类型，`ClassicWindowCanvas` 在 `_Draw` 时调用 painter；命令插在 `ui_map_overlay` 的 layer 3，因此仍在原版 `Light mask`（layer 4）之下。classic 模式下不再挂现代全屏 `RouteMapOverlay`（现代用 `g_show_map`、原版小地图用 `g_show_map_classic`），现代 V5 角落仪表卡也会隐藏，左下角留给原版地图。
  - **验证**：`ClassicUiPreview SELFTEST` **336 checks PASS**（新增 map 组显隐/命令/距离数字断言，`BUSDRIVER_CLASSIC_HUD_MAP=1` 可截图）；`BUSDRIVER_UI_STYLE=classic BUSDRIVER_ROUTE_SELFTEST=1` → `RouteDriveTest PASS`；窗口化实机截图见 `recon/ui-origin/route-classic-map-15-centered.png`（不入库，未改 config 的默认开启状态；地图显示视野内铺装路网与 prefab 连接面）。

- **P6 ghud 实时计分与仪表（2026-12-07）**：把驾驶界面里仍是作者占位值的槽位接到 `GameHudSnapshot` 的真实数据，全部由共享玩法层提供，classic 端只做排版：
  - **实时分数**：左上 `分数/points` 的 4 个 barrel 槽 `2100/2110/2120/2130` = **最近一次评分事件的带符号分值**（例如 `-100`、`0100`），与表情颜色一样保持 3 秒，随后和表情一起归零为 `0000`；右上 `总分/total score` 的 5 个槽 `2200..2240` = `TotalScore`（已送达乘客 ×50 + 跑动分数；准点分只在结算页计入，原版 HUD 两个计数器开局均为 0）。非负值按原版补零，负分用 barrel 字体的 `-` 槽显示；同时把 `分数/总分` 标签的绘制层提到 `TextOverlay` 面板之上（此前被面板填充盖住）。
  - **左上表情方块**：`id 2150` 的 `txt.13` 表情按最近一次评分事件切换 `value`：`0` 灰色（平时）、`1` 绿色（加分）、`2` 红色（扣分）；非零事件保持 3 秒，3 秒到点后表情回灰并同时把左上实时分数归零（右上总分不受影响）。该单位在数据里位于 `TextOverlay` 面板填充之前，classic 端把它的绘制层提到 3，避免被面板盖住（`FaceOverlay` 黑色遮罩仍隐藏）。
  - **挡位**：速度组 `Num`（id 250）走原版 `led_inv.font`。柴油/物理变速车辆 = 实际啮合挡位 `Powertrain.Gear`（`-1/0/1..N` → `R/N/1..N`）；纯电（如 `bydbus1`）与混动车辆没有柴油变速箱，改用驾驶员 `DriveSelector` 的 `D/N/R`（与 `VehicleDashboardHud` 同一数据源），不再因 `Powertrain == null` 永久显示 `N`（2026-12-07 修复）。
  - **转速**：`ui_gauge`（id 220）此前完全未渲染；现在由 `ClassicWindowView` 读 `min/max/range/value`，角度 = `min + (rpm/range) × (max−min)`，用 `ClassicDrawCommand.RotatedImage` 把 `arrow.mat` 旋转绘制；指针以表盘底边中点为枢轴、只取纹理 15%..60% 的针身并按表盘半高缩放，旋转后的四边形再按表盘矩形裁剪，因此不会盖到外框或上方的刻度数字（2026-12-07 修正）；纯电车辆无发动机时回退电机转速。
  - **刹车力度**：`Jerk` 指针（id 210）改由乘客舒适度采样的**车身纵向 G**（`GameHudSnapshot.LongitudinalG`，负值 = 制动）驱动：`fraction = clamp(max(0, -G) / 0.4 g, 0, 1)`，0 = 最左（绿）、0.4 g 及以上 = 最右（红）；这样 0.35 g 的急刹车计分阈值落在原版刹车刻度的红色区段。指针按原版 16×48 标记区裁剪，箭头纹理超出的透明尾部不会再落到外框上。数据不再是踏板压力近似，也不是原来的 `Brakes.Pressure` 直接映射。
  - **数据链路**：`GameHudSnapshot` 增加 `EngineRpm/Gear/GearLabel/BrakeFraction/LongitudinalG/LateralG/JerkMs3/RideSatisfaction/ScorePoints/TotalScore`；`GameHudView` 在步末从 `VehicleController`、`RouteSession`（含 `Comfort` 采样器）与 `ScoreLedger` 填充；`ClassicHudOverlay.Changed` 覆盖这些字段，保证 classic 层随真实状态刷新。舒适度设计见 [passenger-comfort-system.md](./passenger-comfort-system.md)。
  - **验证**：`ClassicUiPreview SELFTEST` **336 checks PASS**（新增分数槽/总分槽/挡位/电动 D/N/R 选择器/转速角度与指针居中裁剪/刹车指针与裁剪/负分显示/表情颜色断言，窗口化 HUD 截图在 `recon/` 不入库）；`BUSDRIVER_UI_STYLE=classic BUSDRIVER_ROUTE_SELFTEST=1` → `RouteDriveTest PASS`（结算 HUD 总分 2140）。

- **P6 ghud LED 消息屏与扣分弹窗/滚动描述（2026-12-07）**：补上 `Messages` 组里原版驱动界面的 592×64 `light_field`/`grid`/`frame` 消息屏（此前只保留 `ScaledMessage` 文本，背景与滚动层被整体隐藏），并把评分事件接入原版消息管线：
  - **消息屏**：保留作者坐标 `216..808 / 470..534` 的 `Light bcg`、`Light mask` 与 `frame_common`，以及 `ScaledMessage` 和 `scroll.sii` portal；隐藏同名的上方确认框大面板、Cancel 文案与 Yes/No 按钮（它们只属于任务取消确认）。
  - **位置控制**：原版驾驶时把整个 `Messages` 组从作者 y 466 上移到 `466 + 226 = 692`（顶部 8..72），确认框/低位置才用作者坐标；本项目 classic 驾驶 HUD 固定采用顶部位置，因此 LED 屏与左上/右上分数栏同高。`scroll.sii` portal 与 `ScaledMessage` 随组一起上移，滚动文本按 portal 矩形裁切。
  - **扣分/加分弹窗**：`ScaledMessage`（id 360）按 `txt.16` 的 `scale|AARRGGBB|text` 播放。文本 = `ui_penalty`/`ui_bonus` + 带符号分数；一秒内 x/y 缩放 1→1.8，后半段 alpha 1→0；同帧多个事件按 0/1/2 优先级替换，低优先级只排队滚动、不抢弹窗。
  - **滚动描述**：`scroll.sii` portal（`216..808 / 500..526` 的作者 586 px 窗口）播放 `描述 + 分数`，按 25 px/字符估算文本宽度，时长 `max(width/100, 5.86 s)`；位置从 `-width` 线性到 586，超出窗口的字形由 `ClassicMessageScrollPainter` 裁掉；超过 5 s 才轮到的事件直接丢弃（原版队列行为）。
  - **事件来源**：`GameHudSnapshot` 新增 `ScoreLog/ScoreLogCount`（只读 `ScoreLedger.Log`），classic HUD 只消费 `Accepted` 的新条目。事件→文案/优先级按原版 dispatcher：0x00/0x01 乘客罚分、0x02 时间表、0x03/0x0D 违规、0x05 下一站、0x0C 急刹、0x0E 红灯、0x0F 绿灯、0x11–0x14 里程、0x15 停车精度等（0x05 额外追加当前站名）。
  - **验证**：`ClassicUiPreview SELFTEST` **336 checks PASS**（新增 LED 背景命令、弹窗起始 scale、滚动文本/偏移、1 s 后弹窗结束、表情灰/红/绿断言）；`BUSDRIVER_UI_STYLE=classic BUSDRIVER_ROUTE_SELFTEST=1` → `RouteDriveTest PASS`；实机 HUD 截图显示消息屏包围开局滚动文案。

### 8.1 实施顺序上的两个硬门禁

1. **G-A 静态主菜单**：1024×768 下与原版截图对比，布局/字体/颜色可接受才继续；
2. **G-B HUD 可动**：一条真实任务的 HUD 能跟随 `GameHudSnapshot` 更新（不是静态贴图）才继续 P6。

不过门禁就停在"classic 菜单 MVP"，或退回方案 A（皮肤）。

---

## 9. 验收与测试

### 9.1 无头

| 测试 | 断言 |
|---|---|
| `--classic-ui-tests`（Smoke，无 Godot） | **已实现（132 checks）**：内联夹具的类映射、`&HEX`/NaN/area 哨兵（含零宽退化 area）、`my_children` 引用、`value` 分段、模板 `%N`、PML 图像裁剪/镜像/vstyle 对齐/文本/颜色、`frame_common` PML 四角 0.5 象限/半条边/颜色、screen catalog 路径/页顺序；有 base 时解析真实 `main_menu.sii`/`ghud.sii`/5 个模板脚本 + options 壳与 5 页 + intro/loading/shared/msgbox，断言窗口数、全部引用与全部 `look_template` 命中 |
| `ClassicUiPreview.tscn`（Godot） | **已实现（主菜单 + 选项/静态屏 + HUD 小地图）**：`BUSDRIVER_CLASSIC_SELFTEST=1` 断言 12 语言 × 10 屏实例化、主菜单 Tab/Enter/Credits/Esc、选项 cvar 回读、Esc 返回、退出确认/消息框动作、HUD 快照更新/原版小地图显隐与距离数字/实时分数与总分/挡位（汽油挡位与电动 D/N/R）/转速指针/刹车指针/LED 消息屏与扣分弹窗/滚动描述/表情颜色（**336 checks**）；`BUSDRIVER_CLASSIC_CAPTURE=<png>` 在 1024×768 保存截图；`BUSDRIVER_CLASSIC_SCREEN=main\|options\|display\|keyboard\|controller\|audio\|gameplay\|intro\|loading\|msgbox\|quit`、`BUSDRIVER_CLASSIC_HUD_MAP=1`、`BUSDRIVER_CLASSIC_HUD_EVENT=1`（合成扣分事件，截图弹窗/滚动描述）、`BUSDRIVER_CLASSIC_LOCALE`、`_WIDTH/_HEIGHT`、`_SHOW_CREDITS=1`、`_FOCUS=play\|options\|quit\|about`、`_DUMP=1` |
| `ClassicSequenceTest.tscn`（Godot，P8） | **已实现（86 checks）**：`BUSDRIVER_CLASSIC_SEQUENCE_SELFTEST=1` 覆盖 draw command 平移/透明度、`ui.local.cfg` 解析、任务选择页任务列下→上/详情左→右的入场与退场、任务地图全高裁切不被 PML 镜像哨兵翻转、开场状态机全相位与任意键跳过、白场下 splash 可见性、标题组最终落点、加载随机 splash/hint、0.7 s 滑入/滑出中点、1 Hz 按键闪烁、自动收起、`UiRoot` 接线（禁用/强制/完成锁定）与 `LoadingOverlay` 原版加载窗集成、intro cue 贯穿首次前端、menu cue 仅从驾驶返回时启动；`BUSDRIVER_CLASSIC_SEQUENCE_CAPTURE=<png>` + `_STAGE=rating\|splash\|splash-fade\|title\|title-final\|menu\|loading\|loading-ready` 窗口化截图 |
| `ClassicUiSmokeTest.tscn` | 每个窗口实例化、切 12 语言、切 4 分辨率不崩溃；`DrawCommand` 数量/裁剪栈平衡；未知控件只警告 |
| `ClassicUiToggleTest` | `g_ui_style` 读/写/持久化；modern↔classic 切换后路由/覆盖层正确重建；缺数据回退 modern |
| 回归 | `UiSmokeTest`（112）、`ClassicSequenceTest`（86）、各 Preview、`RouteDriveTest`（both styles）、`MapDriveTest`、`DebugConsoleTest` 全 PASS |

### 9.2 视觉

- 原版基准：用户已提供 1024×768 主菜单/选项/任务选择/游戏内 HUD 截图（`recon/ui-origin/`，不入库）；HUD 左下角小地图已按原版 `map` 组实现，classic 模式默认开启（`g_show_map_classic` 默认 1）；
- classic 截图：同分辨率、同语言、同状态；人工目视 + 可选 SSIM/像素差（只对静态屏做门禁，HUD 动态屏只做关键区域）；
- 12 语言 × 2 风格 × 3 分辨率矩阵，报告截断/重叠/缺字。

### 9.3 性能

- 静态窗口构建 < 50 ms；HUD 重建 < 2 ms/次；无每帧字符串分配；纹理/字体缓存命中率可观测。

---

## 10. 风险与对策

| # | 风险 | 影响 | 对策 |
|---|---|---|---|
| R1 | 布局保真不及预期（文本度量/对齐/`fitting`） | 观感"像但不完全像" | P0 先定 U1/U3/U7；G-A 门禁；允许容差与已知偏差清单 |
| R2 | `value`→`%N` 绑定错误 | 按钮/任务卡错位/缺字 | P0 用原版截图逐屏核对；绑定规则集中在一个类，易修 |
| R3 | 数据版本差异（2020 汉化 vs 2007 零售） | 两版 id/控件不同 | 以 name 为主、id 为辅；未知类跳过；文档记录基准（D3） |
| R4 | 位图字体缺字（尤其中文零售版） | 文本缺失/回退 TTF 不一致 | 缺字检测 + TTF 回退 + 截图标注；不承诺零售中文完美 |
| R5 | 交互细节（焦点/tab/鼠标/输入锁） | 键鼠体验差 | 用项目 InputMap + 自研焦点；先键盘后鼠标；与原版行为对照 |
| R6 | 范围蔓延（编辑器/控制台/车辆选择） | 工期翻倍 | 非目标表；classic 只覆盖玩家可见窗口 |
| R7 | 双表现层长期维护 | 新功能只做现代，classic 漂移 | 共享 ViewModel/Intent；classic 定位"兼容模式"，不追新功能 |
| R8 | 宽屏策略选错 | 16:9 变形/黑边争议 | P0 用原版实机截图定案；配置可切换 |
| R9 | HUD 与原版玩法字段对不上 | HUD 部分静态 | 先做 name 映射与 8 行核心字段；`ui_gauge`/`map`/`pip` 延后 |

---

## 11. 已确认决策（2026-12-03）

| # | 决策 | 结论 |
|---|---|---|
| D1 | 保真目标 | **布局级**：按原版 SII 坐标与模板重建布局；静态屏与基准图做目视/结构对照，不承诺逐像素 |
| D2 | 覆盖范围 | **全部玩家界面**：主菜单/Intro/选关/Loading/选项/暂停确认/HUD/结算/高分榜/时钟/提示框；编辑器与控制台除外 |
| D3 | 数据基准 | **当前 2020 安装数据**（`base/` + `base.scs`）；代码对未知控件与 2007 零售差异容错 |
| D4 | 宽屏策略 | **拉伸铺满**：`scaleX=vw/1024`、`scaleY=vh/768`；不黑边、不等比 |
| D5 | 现代 UI 接缝 | **接受**窄接缝（`g_ui_style`、Options 一行、`UiStyle`、覆盖层工厂），不改现代屏幕视觉/行为 |
| D6 | classic 项目独有功能 | 不保留现代顾问条/现代小地图/车辆卡；原版 `ghud` 小地图保留；车辆选择仍用现代窗口 |

---

## 附录 A：classic 运行时类骨架（示意）

```csharp
// Data (src/core/ui/classic, engine-free, already implemented)
sealed class ClassicUiDocument {
    IReadOnlyDictionary<string, ClassicUiEntity> Units;   // view units only
    IReadOnlyList<ClassicUiEntity> Windows;               // ui::window
    IReadOnlyDictionary<string, string> Handlers;         // main_menu, game_hud, ...
    IReadOnlyList<string> MissingReferences;
    static ClassicUiDocument Load(string path);           // SiiNunit + UnknownClassUnit
}

sealed class ClassicUiEntity {
    string ClassName;              // ui::window, ui::text_common, ...
    string UnitName;               // .entity0 / _nameless.…
    IReadOnlyDictionary<string,string> Fields;
    IReadOnlyList<ClassicUiEntity> Children;
    bool TryGetCoords(out ClassicUiRect rect);  // y-up
    bool TryGetArea(out ClassicUiRect rect);    // NaN / 全 0 / 哨兵 → false
    int GetInt(string key, int fallback);
    float GetFloat(string key, float fallback);
}

// Templates (src/core/ui/classic, already implemented)
sealed class ClassicUiTemplateSet {
    ClassicUiTemplate? Get(string key);                   // txt.N / btn.N / frm.N / sld.N / inp.N
    string? Resolve(string key, string field, IReadOnlyList<string> args); // %N substitution
    static ClassicUiTemplateSet LoadDefaults();
}

// PML (src/ui/Classic/Pml, next)
readonly struct ClassicDrawCommand { /* ImageQuad | GlyphQuad | Clip */ }
sealed class ClassicPmlLayout {
    static List<ClassicDrawCommand> Build(string pml, ClassicUiEntity view, ClassicRenderAssets assets);
}

// Render (src/ui/Classic/Render, next)
partial class ClassicWindowCanvas : Control {
    void SetCommands(List<ClassicDrawCommand> commands);
    public override void _Draw();
}
```

## 附录 B：屏幕覆盖矩阵（classic v1）

| 原版脚本 | classic v1 | 说明 |
|---|---|---|
| `main_menu.sii` | ✅ | 主菜单 + Credits（Credits 也可先用现代浮层） |
| `intro.sii` | ✅ | 可跳过 |
| `mission_selection.sii` | ✅ | 12 卡/页沿用数据；与原版 13 槽差异记录 |
| `loading.sii` | ✅ | 三态由 `LoadingProgressHub` 驱动 |
| `options_menu.sii` + 4 子页 | ✅ | 显示/音频/操控/手柄；语言用现代语言页或追加 |
| `shared_menu.sii` | ✅ | 确认框 |
| `ghud.sii` | ✅ | HUD + 结算/高分榜段；`ui_gauge`/`map`/`pip` 按存在性 |
| `clock_overlay.sii` | ✅ | 时钟 |
| `dialog/msgbox.sii` | ✅ | 通用提示 |
| `scroll.sii` / `pointer.sii` | ⚠️ | 滚动用原生；指针用系统 |
| `camera_obscura.sii` / `bugreport.sii` | ❌ | 非玩家路径 |
| `editor/*.sii` | ❌ | 编辑器已有实现 |
| `options/gfxtest.sii` | ❌ | 开发工具 |

## 附录 C：与既有文档的差异说明

- `docs/ui-development-plan.md` §1.2 明确"非目标：通用 SII→Control 渲染器 / PML 解释器"；本方案是对该结论的**有范围修订**：只在 classic 可选模式下实现，不替代现代 UI，也不做 C++ handler 解释器。
- 原文附录 A 的实体计数来自早期版本；安装数据 2020 版与之有差异，实施时以运行时扫描为准。
- 现代 UI 的 1920×1080 设计基准、`UiMetrics`、`UiThemeFactory` 不变；classic 使用自己的 1024×768 画布，两者不共享布局缩放。
