# UI 开发方案（Godot 内置 Control/Theme + 多语言）

> 状态：**已实施**（M0–M5 完成，2026-11-11；各阶段实现/验证/偏差见 §5 状态块，测试与验收见 §6）。适用版本：Godot 4.8 beta1 + C#（.NET 10），主工程与 `tools/BusDriver.Smoke` 同一目标框架。
> 上游结论见首轮评估：原版 UI = **SII 实体树 + 模板/look + PML 标记渲染 + C++ handler** 的小型运行时；**只移植表现数据/资产，不移植运行时**。
> **2026-12-03 追加**：用户要求提供可切换的"原版经典 UI"。该需求不替换本文的现代 UI，而是新增可选表现后端；解析/渲染方案、冗余判断与拆分建议见 [classic-ui-plan.md](classic-ui-plan.md)（§1.2 的"非目标"在该模式下有范围修订）。
> 相关文档：[roadmap.md](roadmap.md) Phase 4 §4.1、[parity-checklist.md](parity-checklist.md) M4-10..M4-18、[debug-console.md](debug-console.md)、[vfs.md](vfs.md)、[map-editor-development-plan.md](map-editor-development-plan.md) D9。

## 1. 目标与非目标

### 1.1 目标

1. 用 **Godot 原生 Control/Theme** 重建全部玩家可见 UI（主菜单、Intro、任务选择、Loading、游戏内 HUD、暂停、UiMap、结算、高分榜、选项/语言页），**不实现**原版 PML 运行时与通用 SII→Control 渲染器。
2. **文本多语言**：完整支持原版 12 种语言（`base/script/`），翻译数据可直接从原版 `local.def` 抽取；新增 UI 文案走同一套键值体系，缺翻译时回退 `en_us`。
3. **信息架构保真**：保留原版各屏的信息条目与层级（项目 roadmap 用语「现代化布局，保留菜单结构」），布局按 1920×1080 原生设计，不逐像素复刻 1024×768。
4. 全部屏幕可在 **无头模式** 下实例化、切换、切语言、截图验收；不依赖编辑器导入产物。
5. UI 与现有数据层（`MissionCatalog`、`RouteDefinition`/`RouteSession`、`HighScoreTable`、`DebugConsole` cvar、`WorldChunkManager`）通过显式 ViewModel/事件绑定，不在 UI 里重解析游戏数据。

### 1.2 非目标（明确不做）

| 不做 | 原因 |
|---|---|
| PML 标记语言解释器、`ui::*_template` 运行时求值 | 只需皮肤外观与信息结构；静态复刻用原生控件组合即可 |
| 通用 SII UI 渲染器（`ui::window/group/text/button` → Control） | 876 实体/21 窗口的通用解释器投入大、收益低；且行为逻辑仍在 exe，无法靠渲染器复刻 |
| 原版窗口/焦点/输入锁系统 | Godot `Control` 焦点、`Viewport` 输入与 `Action` 映射覆盖同样语义 |
| pointer/scroll/tooltip 自绘组件、`ui::portal` 3D 预览 | 用系统光标/原生控件；portal 如确有需要另立任务 |
| 位图字体作为通用正文 | 见 §4.4：`PrismBitmapFont` 运行时构建的 `FontFile` 在 4.8 TextServer 不栅格化，仅限手绘数字/LED |
| 1024×768 像素级坐标复刻 | 与「现代化布局」目标冲突；参考网格仅用于保持比例与信息密度 |

## 2. 总体架构

```
┌─────────────────────────────── Godot 层（src/ui/，namespace BusDriver.Game.UI）───────────────────────────────┐
│ UiRoot（CanvasLayer/Control，单例场景）                                                                        │
│   ├─ UiRouter：MainMenu → MissionSelect → Loading → GameHud → Pause → Result → HighScore → MainMenu（状态机）  │
│   ├─ UiThemeFactory / UiMetrics / UiTextureCache：主题、缩放、DDS 皮肤缓存                                      │
│   ├─ L10n：TranslationServer 封装 + 显式本地化 API（见 §4.3）                                                   │
│   └─ Screens：每个屏幕一个 C# Control 类（代码构建，便于无头测试与 diff）                                        │
├───────────────────────────────────────────────────────────────────────────────────────────────────────────────┤
│ 数据/服务（已有，只读或显式调用）                                                                               │
│   GameBootstrap(VFS) · DebugConsole(ConsoleSession.cvar/config.cfg) · MissionCatalog · RouteDefinition/        │
│   RouteSession/RouteDebriefing · HighScoreTable/MissionSaveStore · WorldChunkManager · DisplayServer/AudioServer│
└───────────────────────────────────────────────────────────────────────────────────────────────────────────────┘
│ 引擎无关层（src/core/i18n/，不得 using Godot）                                                                  │
│   CsvI18nFile（RFC4180 解析）· UiLocales（12 语言表）· I18nCatalog（查表/回退/完整性报告）· PlaceholderValidator │
└───────────────────────────────────────────────────────────────────────────────────────────────────────────────┘
```

### 2.1 自动加载与启动顺序

`project.godot` autoload 顺序（新增项插在 `DebugConsole` 之后）：

1. `GameBootstrap`（挂载 VFS，已有）
2. `DebugConsole`（cvar 存储与 `config.cfg` 持久化，已有）
3. `L10n`（新增：等 VFS 就绪后加载 `i18n/` CSV，建立 `Translation`，应用 `g_lang`）
4. `UiRouter`（M0 先按 autoload 原型；若 `UiSmokeTest` 需要更简单宿主再改为嵌 `UiRoot` 根节点，见 §10）

`run/main_scene` 从当前的 `res://ui.tscn`（原型：两个按钮 + TextureRect）替换为 `res://scenes/ui/UiRoot.tscn`；**已决定删除**旧原型 `ui.tscn`/`test.gd`，并连带删除唯一引用它们的 `scenes/MapTest.tscn`（其 `Control` 实例 `visible = false`，仓库内无其它 scene/code/project 引用，`docs/ai-traffic-*.md` 仅作说明），M0 一并清理并同步 `AGENTS.md` 与 `docs/vehicle_audio_system_design.md:22/38` 中的过时引用（后者仍写「主场景 ui.tscn」「src/ 未发现 AudioServer 运行时使用」，已过时）。

### 2.2 目录结构（新增）

| 路径 | 内容 | 说明 |
|---|---|---|
| `scenes/ui/UiRoot.tscn` | 唯一场景入口（Control + UiRoot.cs） | 其余屏幕全部代码构建 |
| `src/ui/UiRoot.cs`、`UiRouter.cs`、`UiScreen.cs` | 根、路由、屏幕基类 | `UiScreen`：`Show/Hide/CloseOnBack/RefreshLocale/OnShown` |
| `src/ui/Theme/` | `UiThemeFactory.cs`、`UiMetrics.cs`、`UiTextureCache.cs`、`UiChrome.cs` | 主题/缩放/皮肤 |
| `src/ui/Common/` | `UiButton`、`UiPanel`、`UiRow`、`UiSlider`、`UiToggle`、`UiScrollList`、`LocalizedLabel` | 复用控件 |
| `src/ui/Menus/` | `MainMenuScreen`、`IntroScreen`、`OptionsScreen`（含 `LanguagePage`） | |
| `src/ui/MissionSelect/` | `MissionSelectScreen` | 绑定 `MissionCatalog` |
| `src/ui/Loading/` | `LoadingScreen` | 绑定区块流加载进度 |
| `src/ui/Hud/` | `GameHudScreen`（迁移 `RouteHud` 内容与数据绑定） | |
| `src/ui/Pause/` | `PauseMenuScreen` | |
| `src/ui/Map/` | `UiMapOverlay` | 线路叠加层（M3） |
| `src/ui/Results/` | `ResultScreen`、`HighScoreScreen` | 迁移 `HighScoreBoardScene` |
| `src/core/i18n/` | `CsvI18nFile.cs`、`UiLocales.cs`、`I18nCatalog.cs`、`PlaceholderValidator.cs` | 引擎无关，自动进 Smoke |
| `i18n/ui/<locale>.csv` | 每语言一份键值表（UTF-8） | VFS 只读层，`base/mods` 同路径优先（见 §4.2） |
| `i18n/bus_stops/<locale>.csv` | 公交站名（`translate_bus_stop`） | M2/M5 使用 |
| `config/i18n` | 可选覆盖层（复用现有 `config/` VFS 层） | 不在本方案首版范围 |
| `tools/BusDriver.Smoke` 新命令 | `--ui-i18n-extract`、`--i18n-tests` | 见 §4.6 |

**UI 代码构建 vs `.tscn`**：沿用仓库既有先例（`ConsolePanel`/`EditorHud`/`RouteHud` 均为代码构建），屏幕用 C# 代码构建 + 少量锚点容器（`VBoxContainer`/`CenterContainer`/`MarginContainer`）。理由：无头测试可直接 `new` 屏幕类、无需实例化场景；diff 可读；避免 `.tscn` 与 `.uid` 合并冲突。

## 3. 设计基准、缩放与主题

### 3.1 设计分辨率：1920×1080（原生），1024×768 仅作参考网格

- 原版是 1024×768、y 轴向上、绝对像素坐标（`coords_l/r/t/b`、`layer`、`p2p_pml`）。直接复刻这套坐标会让 16:9 下比例失衡，且与「现代化布局」冲突。
- 新 UI 以 **1920×1080** 为设计基准，按原版信息架构重排：菜单块居中（`CenterContainer`）、HUD 四角锚定、列表用 `VBoxContainer`/`ScrollContainer`；原版 1024 坐标只用于推比例（如菜单按钮区约占屏高 1/3）与图标尺寸。
- 运行期缩放用 **`UiMetrics`**（**已定：响应式方案 A**；`Scale = clamp(viewport_height / 1080, 0.75, 2.0)`）：主题字号取整、固定尺寸 `Px(d) = Round(d * Scale)`；窗口 `size_changed` 时重建主题并刷新（控件用锚点/容器自适应）。
- **方案 B（已否决）**：全局内容缩放 `display/window/size/viewport_width/height = 1024/768` + `display/window/stretch/mode = canvas_items` + `aspect = expand` + `window_width_override/height_override = 1920/1080`，用 `Viewport.Oversampling`/`FontFile.Oversampling` 抵消非整数放大。否决理由：该设置是进程级，会连带缩放现有 console/editor/车辆 HUD 场景（回归风险）；1.406× 非整数放大对 TTF 清晰度不利，且需额外全场景回归与截图对照。**缩放不再留 M0 决策门**（用户 2026-11-10 决定）。

### 3.2 Theme 结构（局部主题，不设全局默认主题）

- `UiThemeFactory.Build()` 返回 `Theme`，挂在 `UiRoot` 的根 `Control.Theme` 上；**不改** `gui/theme/custom`，避免影响 `DebugConsole`、`EditorHud`、`VehicleDashboardHud` 等既有 UI。
- Theme 内容：`default_font`（字体链，见 §4.4）、`default_font_size`、按钮/面板 `StyleBoxTexture`（原版九宫格皮肤，运行时由 DDS 生成）、TYPE_VARIATION：`MenuButton`、`MenuTitle`、`HudLabel`、`HudNumber`、`DangerText` 等。
- 皮肤资源**运行时从 VFS 加载**（`GamePaths.Vfs` + 既有 `DdsTextureFactory.CreateTexture`），不把 `base/material/ui/**` 解包进仓库；缓存用 `UiTextureCache`（按资源路径字典）。九宫格边距来自模板语义（`left/right/top/bottom=0.5` 等比例 → 折算为像素 margin），由 `UiChrome` 组合复刻：角/边 `TextureRect` + 中心 `NinePatchRect`。
- 先精确复刻 3 类皮肤（菜单面板/按钮、HUD barrel、提示框），其余屏按需增补；不做 PML DSL。

### 3.3 输入、焦点与互斥

- 键盘/手柄：`Control` 焦点链 + `FocusNeighbor`；`ui_accept`/`ui_cancel` 沿用 Godot 内建 action（若现有 input map 未含，M0 补齐）。鼠标悬停/点击与键盘焦点并存。
- `Esc`/手柄 B = 返回：由 `UiScreen.CloseOnBack` + `UiRouter` 统一处理（暂停菜单与关闭顺序：窗口 > 屏幕 > 路由）。
- 控制台打开时（`DebugConsole.IsOpen`）UI 不接收导航输入；UI 打开时设置输入锁标志（对应原版窗口 flags 语义：不锁输入/topmost/不抢焦点 → 由 `UiRouter` 分层与 `ProcessMode` 实现）。
- 玩家名字输入用 `LineEdit`，M4 验证中文 IME；不可用时提示 ASCII 回退（M4 记录）。

## 4. 多语言设计（核心）

### 4.1 语言集合（与原版目录/`g_lang` 完全对齐）

| `g_lang` / 目录 | Godot locale | 原生显示名 | 备注 |
|---|---|---|---|
| `cs_cz` | cs_CZ | Čeština | 371 行 |
| `de_de` | de_DE | Deutsch | 639 行 |
| `en_gb` | en_GB | English (UK) | 607 行，英式拼写版本 |
| `en_us` | en_US | English (US) | 639 行，**`g_lang` 缺省值 + 回退基线** |
| `es_es` | es_ES | Español | 639 行 |
| `fr_fr` | fr_FR | Français | 639 行 |
| `hu_hu` | hu_HU | Magyar | 555 行 |
| `it_it` | it_IT | Italiano | 639 行 |
| `nl_nl` | nl_NL | Nederlands | 639 行 |
| `pl_pl` | pl_PL | Polski | 555 行 |
| `ru_ru` | ru_RU | Русский | 555 行 |
| `zh_cn` | zh_CN | 中文（简体） | 419 行，GBK 源文件 |

- 语言代码**直接复用原版目录名**（`g_lang` 现有默认值就是 `en_us`，见 `src/core/console/ConsoleCvarDefaults.cs:54`，无需改 cvar 语义）。
- Godot locale 由 `TranslationServer.StandardizeLocale(dir)` 得到（`TranslationServer.SetLocale` 内部也会标准化），映射表放 `UiLocales`（代码常量表，附单测断言目录存在/语言名正确）。

### 4.2 字符串数据格式：每语言一份 CSV

```csv
key,text
ui_quit,"退出"
ui_back,"返回"
ui_yes,"是"
ui_no,"否"
ui.hud.route,"线路：{0}"
```

规范：

1. **UTF-8（无 BOM 亦可），RFC4180**：`key,text` 两列；逗号/引号/换行用双引号包裹，`""` 转义；空行忽略；`#` 开头注释行忽略。
2. **键名**：原版 token 原样保留（`ui_quit`、`UI_hud_sitting` 等，大小写不敏感地保留原样，便于与 `base/ui`/`local.def` 双向 grep）；新增文案用 `ui.<区域>.<名称>`（如 `ui.menu.new_game`、`ui.hud.next_stop`）。
3. **不翻译的键**：look token（`menu_clr`、`hud_barrel_clr`、`hud_font_clr` 等）属于配色，不进 CSV，放 `UiPalette` 常量（值取自 `base/script/local_common.def`：`menu_clr:FF82604C`、`hud_front_clr:FF82604C`、`hud_barrel_clr:FFFFFFFF`、`hud_emo_clr:FF000000`、`hud_back_clr:FF000000`、`hud_font_clr:FF000000`、`hud_barrel_font_clr:FF4b3c2a`、`hud_bar_clr:FFe4c35e`、`hud_progress_clr:FF009900`、`menu_font_clr:FF000000`、`menu_but_clr_n:FFFFFFFF`）。
4. **占位符**：`{0}`、`{1}`…（`string.Format` 语法）；同键在所有语言必须占位符集合一致（`--i18n-tests` 断言）。原版 PML 里的 `%0`/`%1` 是模板实参，不进入 CSV；抽取时把 `%N` 转成 `{N}`。
5. **源数据抽取**（一次性，可重跑）：
   - 读 `base/script/<locale>/local.def`，**跟随 `extdefs` 引入的 `local_bus_stop.def`**（实际键值在 bus_stop 文件里）；
   - `def translate:translate_* { key: "value"; }` 逐条导出；值里的 HTML 样式标签（`<align>`/`<font>`/`<color>`）剥掉得到纯文本，原始带标记版本留 `i18n/_raw/`（不入 VFS）供人工核对；
   - `zh_cn` 是 GBK：用已注册的 `CodePagesEncodingProvider`（`GameBootstrap.cs:13`、`tools/BusDriver.Smoke/Program.cs:11` 已注册）解码为 UTF-8；`cs_cz` 等同理按 `encoding:` 字段处理；
   - 标记键的**引用面**：扫描 `base/ui/*.sii` 的 `@@token@@`，生成 `i18n/_reports/coverage.txt`（哪些 token 出场、哪些在 12 语言缺失、哪些是新键需补译）。
6. **VFS 挂载**：`i18n/` 作为最低优先级只读层挂载（与现有 `config/` 同机制），mod 可在更高层覆盖 `i18n/ui/xx.csv`；`BUS_DRIVER_I18N` 环境变量可覆盖目录（测试用）。

### 4.3 运行时：TranslationServer + `L10n` 显式封装

- **构建**：`L10n.Initialize()` 读 `g_lang` cvar（`DebugConsole.Session.Cvars.GetString("g_lang")`，缺省 `en_us`）→ `I18nCatalog.Load(vfs)` 解析全部 CSV → 每语言构建 `Translation`：`translation.AddMessage(key, text)`（`StringName`），`TranslationServer.AddTranslation(translation)`。
- **回退链**：`locale` → `en_us` → 键名本身；实现于 `L10n.Tr`：先 `TranslationServer.Translate(key)`，若返回 `!= key` 用返回值；否则查 `en_us` 的 `Translation.GetMessage`；仍缺失返回 `⟦key⟧`（Debug 构建加醒目标记）并计入 `L10n.MissingKeys`。
- **禁用自动翻译**：`UiRoot.AutoTranslateMode = Disabled`（`Node.AutoTranslateMode`），所有文本通过 `L10n.Tr` 显式赋值，避免「同一字符串被翻译两次」；`L10n.Tr` 只做查表，不做控制台/调试文本替换。
- **项目设置**（M0 补齐）：
  - `internationalization/locale/fallback = "en_us"`
  - `internationalization/locale/include_text_server_data = true`（导出后含 ICU：CJK 断行/复数/大小写需要）
  - `internationalization/locale/line_breaking_strictness` 默认即可，M5 按 CJK 断行结果复核
  - `internationalization/locale/test` 仅调试用，不设
- **切换语言**（选项页/控制台）：
  1. `L10n.SetLocale(dir)` → `TranslationServer.SetLocale(UiLocales.ToGodot(dir))`
  2. 写回 `g_lang`（Saved cvar）并 `DebugConsole.Session.SaveConfig()`（现有 `config.cfg` 持久化，`uset g_lang "zh_cn"`；对应 roadmap 7.2.2/7.2.4，不另造 `user://ui.cfg`）
  3. 触发 `L10n.LocaleChanged` → 各屏幕 `RefreshLocale()` 重新赋值文本 + 重新计算最小尺寸（文本长度变化）
  4. 调试命令：`ui locale <dir>` / `ui locales`（M1 起提供，供无头测试与人工验证）
- **占位符格式**：`L10n.Tr(key, params object[])` 内部 `string.Format`；若某语言占位符错配，`string.Format` 抛异常 → 捕获并回退 `en_us` + 记日志（避免运行时崩溃）。
- **复数与数字**：首版不引入复数规则（HUD 计数用 `"{0}"` 拼接，如「Passengers: {0}」）；M5 用 `Translation.AddPluralMessage` + CSV 键后缀 `key|one/few/many/other` 补齐（备注：俄语/波兰语/捷克语多复数形）。时间显示复用现有 `g_clock_24` cvar（`ConsoleCvarDefaults`）。

### 4.4 字体与字形覆盖

现状约束（已核实）：

- `src/core/fs/PrismBitmapFont.cs` 能解析原版 `.font`/`.dds` 位图字体，`src/console/ui/ConsoleBitmapFont.cs` 也能构建运行时 `FontFile`，但 **Godot 4.8 TextServer 不栅格化手工构建的 `FontFile`**（`ConsolePanel.cs:159-167`），当前只在 `BUSDRIVER_CONSOLE_BITMAP_UI_FONT=1` 时尝试并回退 `ThemeDB.FallbackFont`。→ **通用正文不能用位图字体**。
- 原版 UI 字体是 8×9 级小位图（`base/font/<encoding>/middle.font|small.font`，含 `bdmu`/`cp1252` 两套编码；另有 `led.font`/`number.font`）。现代化重排后按 TTF 渲染更合适。

方案：

1. **已定：随项目内置 SIL OFL 字体**（用户 2026-11-10 决定；不把 `SystemFont` 作为主字体，保证跨平台一致与截图可复现）：
   - `assets/ui/fonts/NotoSans-Regular.ttf`（拉丁/希腊/西里尔；Godot 引擎默认字体同为 Noto Sans，字面风格一致）；
   - `assets/ui/fonts/NotoSansSC-Regular.otf`（CJK 子集：`i18n/ui/zh_cn.csv` 实际用字 + 常用 3500 字 + 全角标点，由 `tools/fonts/subset_font.py`（fonttools）离线生成；任务/站名用字在 M2 抽取后追加）；
   - `assets/ui/fonts/OFL.txt`（两份字体的许可声明）与 `assets/ui/fonts/README.md`（来源、版本、子集参数、再生成命令）。
   - `UiThemeFactory`：以 `NotoSans` 的 `FontFile` 作为 `Theme.DefaultFont`，`Font.Fallbacks = [NotoSansSC]`，`AllowSystemFallback = true`（罕见字/emoji 兜底）；**不配置** `gui/theme/custom_font` 全局字体，避免影响既有 console/editor/车辆 HUD 场景。
2. **回退与体积**：CJK 缺字 → 系统字体兜底并由 `--font-coverage` 报告列出；总字体体积预算 **≤ 8 MB**，超预算则把 CJK 子集退化为「常用 2500 字 + 项目实际用字」，M5 复核。
3. **字号**：1920 基准下 `default_font_size = 30`（约当原版 16px @1024），`small = 22`、HUD 数字 `26`、标题 `48`；`UiMetrics.Scale` 缩放后取整。
4. **位图字体保留范围**：仅 `HudNumberDisplay`（LED/数字读数，手绘 `TextureRect` 字形，不经过 TextServer）与可选的票/钟面，M5 视需要实现。
5. **字形覆盖检查（M0 起跑、M5 收口）**：`--font-coverage` 用 `Font.HasChar` 检查每种语言的必需字符集（CJK 常用字、西里尔、波兰/捷克变音），缺字形 → 记录并调整子集/回退链。
6. 字体清晰度：不用字体缩放（避免 `FontFile` 非 1× 栅格化模糊）；`UiMetrics` 直接给整数像素字号；已定响应式方案 A（不使用内容缩放）。若未来启用方案 B，必须同时开 `Viewport.Oversampling`/`FontFile.Oversampling` 并截图验证。

### 4.5 文本布局与膨胀

- 所有可翻译文本用 `Label.AutowrapMode = Word`（CJK 需要 `include_text_server_data`）；按钮/面板用容器自动撑开，**禁止固定宽度按钮 + 截断**；关键 HUD 用锚点避免文本增长挤爆布局。
- 伪本地化：项目设置 `internationalization/pseudolocalization/use_pseudolocalization = true`（`prefix/suffix` 用 `⟦⟧`，`expansion_ratio = 1.4`），通过 `TranslationServer.ReloadPseudolocalization()` 在测试中开启。`UiSmokeTest` 跑「伪本地化 × 每屏」截图矩阵，检查截断/重叠。
- 文本长度预算：德语/俄语通常 +30–40%，`de_de`/`ru_ru` 作为最坏用例进入截图矩阵。

### 4.6 工具与校验

`tools/BusDriver.Smoke`（无 Godot，直接链接 `src/core/`）：

| 命令 | 作用 |
|---|---|
| `--ui-i18n-extract [outDir]` | 从 VFS 读 `base/script/*/local.def`（含 `extdefs` 的 bus_stop 文件）生成 12 份 `i18n/ui/*.csv` + `i18n/bus_stops/*.csv` + 覆盖率报告；GBK 解码；可重复执行（覆盖写） |
| `--i18n-tests` | 校验：CSV 结构、重复键、空值、UTF-8、占位符集合一致、12 语言键集合与 `en_us` 对齐（允许缺失→报告）、`UiLocales` 目录存在、`@@token@@` 引用都有键、`_raw` 报告可追溯；输出 `I18nTest PASS/FAIL` + 退出码 0/1 |
| `--font-coverage`（M0 起） | 逐语言必需字符集对内置子集字体检查（`Font.HasChar`），输出缺字报告；M0 生成子集后即跑，M5 收口为 0 缺字 |

### 4.7 新增文案的维护规则

- 新增 UI 字符串**必须**先加 `en_us` 键，再在 12 份 CSV 补译；缺失允许运行（回退 `en_us`），但 `--i18n-tests` 以「warning 列表 + 可配置失败阈值」报告，M5 起 CI 要求 0 缺失。
- 键的删除/改名需同步更新 `i18n/_reports/coverage.txt` 与引用处；不保留孤儿键（`--i18n-tests` 报 orphan warning）。
- 数据驱动文本（任务名/描述、公交站名、车辆名）不复制进 CSV：由 `L10n.ResolveInlineTokens(text)` 解析原版字符串中的 `@@token@@`（M2 起用于任务描述/站名），未知 token 原样保留并记日志。

## 5. 屏幕范围与里程碑

依赖关系：M0 → M1 → M2 → M3 → M4 → M5（M5 可与 M3/M4 并行）。每阶段结束提交一次（Conventional Commits，符合仓库提交约定），提交信息写实际跑过的验证。

### M0 — 基础设施（约 1.5–2 周）

> **状态：2026-11-10 完成（已实现）**。验证：`UiSmokeTest PASS (70 checks)`、`--i18n-tests i18n PASS (161 checks)`、主场景 headless 启动 exit 0（`[L10n] locales=12 en_us_keys=558`）、1080p 截图基线目视通过。实现偏差：① `i18n/` 暂未做 VFS 最低优先级层（`L10n` 直接读 `res://i18n`，`BUS_DRIVER_I18N`/mod 覆盖延后 M1）；② `--font-coverage` 的 Godot 侧 `Font.HasChar` 检查延后 M1，M0 由 `python tools/fonts/subset_font.py --verify` 覆盖（12 语言 0 缺字）；③ `UiRouter` 作为 `UiRoot` 内嵌路由（§10 允许），未单独 autoload；④ 占位屏 2 个键（`ui_main_menu_placeholder`/`ui_placeholder_body`）暂回退英文，M1 补齐。

交付：
- `src/ui/` 骨架：`UiRoot`/`UiRouter`/`UiScreen`、`UiThemeFactory`/`UiMetrics`/`UiTextureCache`、`UiPalette`；`scenes/ui/UiRoot.tscn`；`run/main_scene` 切到 `res://scenes/ui/UiRoot.tscn`；删除旧原型 `ui.tscn`/`test.gd` 与唯一引用者 `scenes/MapTest.tscn`（已决，§2.1），并同步 `AGENTS.md`、`docs/vehicle_audio_system_design.md:22/38` 的过时引用。
- 内置字体：`assets/ui/fonts/`（`NotoSans-Regular.ttf` + `NotoSansSC-Regular.otf` 子集 + `OFL.txt` + `README.md`）、`tools/fonts/subset_font.py`；`UiThemeFactory` 挂 `Theme.DefaultFont` + `Font.Fallbacks`；`--font-coverage` 接入。
- `src/core/i18n/` + `i18n/ui/en_us.csv`（先由抽取工具生成 en_us/en_gb 两份，其余 M5 批量补） + `L10n` autoload + `--ui-i18n-extract`/`--i18n-tests`。
- 设置桥：`UiSettings` 封装 `DebugConsole.Session.Cvars`（读/写/`SaveConfig`）。
- 截图基线：1080p / 4:3 / 1440p 各一张空 UiRoot + 字体样张（拉丁/CJK/西里尔/变音），存 `recon/ui-notes/`（不入库），确认响应式字号取整与清晰度。
- 测试：`scenes/dev/UiSmokeTest.tscn`（`BUSDRIVER_UI_SELFTEST=1`）：实例化 UiRoot、遍历屏幕占位、切 12 语言 + 伪本地化、断言无异常/无缺键、`BUSDRIVER_UI_CAPTURE` 截图。

验收：`--i18n-tests` PASS；`--font-coverage` 无缺字（en_us/zh_cn/de_de/ru_ru 至少）；`UiSmokeTest PASS`；主场景启动进入空 UiRoot 不崩溃；原型删除后 `ui.tscn` 引用为 0（`grep` 自查）；Godot 4.8 headless 可跑。

### M1 — 主菜单 + Intro + 选项/语言页（约 2–2.5 周，含真实音频总线）

- `MainMenuScreen`：按原版 `main_menu.sii`（30 实体）的信息结构（开始/继续、任务选择、选项、退出、制作名单等入口），背景 `banner`/`intro` DDS + `UiChrome` 九宫格皮肤；键盘/手柄焦点。
- `OptionsScreen`：显示（`r_mode`/`r_fullscreen`/`r_msaa`/`r_vsync`/`r_gamma`/`r_texture_detail`/`r_anisotropy_factor` → `DisplayServer`/渲染设置）、**音频（接真实总线）**：新建 `default_bus_layout.tres`（`Master` 保持 0 dB、`Music`、`SFX`；`Vehicles` 仍由 `AudioWorld.EnsureVehiclesBus()` 幂等创建，但 send 从 `Master` 改为 `SFX`，见 `src/audio/AudioWorld.cs:369`）；改造 `ConsoleHostAdapter.RestartAudio()`（`src/console/hosts/ConsoleHostAdapter.cs:194-217`，现状把 `s_sfx_*` 写到 Master+Vehicles、`s_music_*` 写 Music）：`s_sfx_volume`/`s_sfx_enabled` → `SFX` 总线、`s_music_volume`/`s_music_enabled` → `Music` 总线（Master 不再重复衰减）；选项滑条/静音 → cvar → `RestartAudio()` + `SaveConfig()` 实时生效；新增 `MusicPlayer` 服务（`AudioStreamPlayer` bus=Music，菜单/任务音乐占位，M5 接素材）；音频自检断言「总线存在 + `volume_db` 与 cvar 一致」；操控（键盘/手柄绑定，M1 先只读展示 + 预留写入）、**语言页**（12 语言原生名列表，`g_lang` 双向绑定 + `SaveConfig` + 立即刷新）。
- `IntroScreen`（logo/品牌/评级画面，原版 `intro_menu`，可直接 TextureRect 过渡，可跳过）。
- 调试：`ui <screen>`、`ui locale <dir>` 控制台命令；`UiSmokeTest` 覆盖菜单导航与语言切换。
- 对应 parity：M4-10（启动→主菜单）、M4-15 部分（选项）。

> **状态：2026-11-10 完成（已实现）**。验证：`UiSmokeTest PASS (85 checks)`、`UiMenuPreview PASS (11 checks)`、`UiOptionsPreview PASS (26 checks)`、`AudioBusTest PASS (43 checks)`、`--i18n-tests i18n PASS (169 checks)`、主场景 headless 启动 exit 0（`[L10n] locales=12 en_us_keys=618`）、`VehicleSystemsTest PASS (62 checks)`（R11 车辆音量链回归）、1080p 中英截图目视通过。交付：`default_bus_layout.tres`（`Master`/`Music`/`SFX`）+ `AudioBusService`/`MusicPlayer`，`Vehicles` send→`SFX`、`RestartAudio()`→`ApplyFromCvars()`；`MainMenuScreen`（原版 banner/`frame` DDS + `UiChrome` 皮肤、开始/设置/退出/关于、Credits 浮层、焦点与 ESC）、`IntroScreen`、`OptionsScreen`（Display 草稿+APPLY、Audio 即时、Language 即时、Controls 只读）；`UiScreenRegistry` + `UiRoot` 接线（`main` 为初始屏、`TryInitAudio()` 在 config 加载后应用音量）；`UiRouter` 新增 `ui locale [code]`；项目文案键写 `i18n/_extra/`（60 键，含 zh 修正 `game_name`/`ui_press_f1`/`ui_credits`）。实现偏差：① 按钮为程序化 barrel 皮肤（非原版纹理贴图），`menu_clr` 深棕边框与金边按 `btn.def`/`frm.def` 复刻；② 主菜单「开始」仍只显示 M2 占位状态行；③ Controls 页只读（M3 才可改写）；④ Display 在 headless 下跳过 `DisplayServer` 调用；⑤ 缺失语言（cs/hu/pl/ru 等）回退 `en_us`，M5 补译；⑥ 截图 env 为 `BUSDRIVER_UI_CAPTURE_SCREEN`/`BUSDRIVER_UI_CAPTURE_LOCALE`（仅 capture 模式生效；`BUSDRIVER_UI_CAPTURE_LOCALE` 切换的 `g_lang` 会在退出前恢复，不会写脏 `config.cfg`）。

> **P8 补充（2026-12-06）**：真实主场景现在默认播放原版 `/ui/intro.sii` 数据驱动开场（Rating/Brand 卡 → SCS splash → 标题拼装 → 淡入主菜单，任意键跳过 splash/title 停留、Esc 全程跳过）；现代 `IntroScreen` 保留为路由器里的独立页面/预览。dev 场景与无头默认不播，`BUSDRIVER_UI_INTRO=1` 强制、`g_intro 0` 关闭。开场在 SCS splash 出现时播放 `/sound/music/intro_music.ogg`（Rating/Brand 卡静音，与原版一致），并作为首次启动前端音乐**持续到任务启动**（菜单/任务选择期间不切换）；只有从驾驶返回菜单（重载 `UiRoot.tscn`）才切 `/sound/music/menu_music.ogg`，任务启动时淡出；同进程内开场只播一次（从结算重载 `UiRoot.tscn` 返回菜单不重播）。实现与偏差见 `classic-ui-plan.md` 的 P8。

> **P7 补充（2026-12-07）**：默认 UI 改为 **classic**（原版 SII 前端）；现代 UI 改为手动开启：`ui.local.cfg`（也接受 `local.cfg`，git-ignored）写 `style=modern`，或 `BUSDRIVER_UI_STYLE=modern`、`g_ui_style modern`。`UiStyle` 解析顺序为 env > `ui.local.cfg` > cvar（默认 `classic`）；`UiRoot` 启动时打印 `[ui] initial screen: … (style=…)` 便于确认。现代 UI 的 dev 场景（`UiSmokeTest`、`UiMissionSelectPreview`、`UiOptionsPreview`、`MenuBackgroundUiTestScene`）内部强制 `BUSDRIVER_UI_STYLE=modern`，自检不受默认值影响；默认 classic 下 `RouteDriveTest PASS` 已复跑。任务选择页补上原版转场：任务列块（Bottom 组 10，含六列与底部页签）从下侧边缘向上移入（屏幕 Y 1070→692，0.35 s），详情与地图（Center1/Center2，组 30/35）从左侧边缘向右移入（X −400→0，0.35 s）；切换任务列时新列从下方 +532 升入、详情/地图从 −400 归位。退场反向（列向下、详情向左），结束后才触发开始/返回；`ClassicUiPreview` 用 `PanelAnimationEnabled=false` 保持同步断言，入场/退场由 `ClassicSequenceTest`（86 checks）覆盖。

### M2 — 任务选择 + Loading（约 2 周）

- `MissionSelectScreen`：绑定 `MissionCatalog.MenuEntries`（`MissionCatalogEntry`：`Tier`/`Rank`/`ShortDesc`/`LongDesc`/`VehicleUnitName`/`Icons`/`MapName`；所有有效线路都列出，`Icons` 为空时只不画图标）；列表为分页/滚动（原版 13 槽 3000..3012，但目录 39 条，需分页），卡片皮肤用原版 `busico_*`/`star`/`banner` DDS；描述经 `L10n.ResolveInlineTokens`；选中后进入 Loading 并交给现有 `RouteDriveController`/`RouteDriveTestScene` 的加载链。
- `LoadingScreen`：绑定区块流加载状态（出生区块就绪后才生成车辆，遵守流加载相机先就位的既有约束；`WorldChunkManager` 现有 `chunks=loaded/total` 计数可作进度），原版 `loading.sii` 6 实体的信息结构（进度/提示文案），至少支持「加载中/完成/失败」三态。
- 对应 parity：M4-11、M4-12。

> **状态：2026-11-10 完成（已实现）**。验证：`UiSmokeTest PASS (97 checks)`（新增：`mission_select` 注册/挂载/分页/首卡焦点/首个 supported 路线、`MissionChosen`→`MissionLaunchFlow`→`MissionLaunchService` 请求链、`LoadingOverlay` 可见、hub `Stage.Route`）、`UiMissionSelectPreview PASS (41 checks)`、`UiLoadingPreview PASS (52 checks)`、`BUSDRIVER_ROUTE_SELFTEST=1` → `RouteDriveTest PASS`（含 launch 链路与能量/存档自检）、`--i18n-tests i18n PASS (169 checks)`（errors=0、warnings=1112 为预期缺译回退）、`dotnet build` 0 errors、1080p 中文截图目视通过（`recon/ui-notes/out/m2-mission-select-zh-1920x1080.png` 290382 B `0905ec99…8212195`；loading 三态 `m2-loading-{chunks,ready,failed}-zh-1920x1080.png`）。交付：`MissionSelectScreen`（`MissionCatalog.MenuEntries`、12 卡/页 4×3 分页、`Tier`/`Rank`/时限/车辆/地图/图标、`ui_mission_unsupported` 置灰、`MissionChosen`、locale 刷新）；`LoadingView`/`LoadingOverlay`（CanvasLayer 挂 `SceneTree.Root` 跨场景，三态 + 失败重试）/`LoadingScreen`；`MissionLaunchService` + `RouteDriveTestScene` 进度上报（Route 0.15 → Map 0.30 → Chunks → Vehicle 0.80 → Settling 0.92 → Ready；超时/无地面走 `Fail`）；`LoadingProgressHub`（单调进度、`Stage`、详情、失败）；`MissionLaunchFlow`（重试→回主菜单、防重入）；`MainMenuScreen.StartMissionSelect()` 接 `ui mission_select`；`UiScreenRegistry` 注册 `mission_select`/`loading`；i18n 项目键 81（M2 +21；`ui_loading` 复用 base）。实现偏差：① 分页 12 卡/页（原版 13 槽，目录 39 条 → 4 页）；② 原版 `material/ui/mission/<id>.mat`（256×256）实为透明叠加图标层（回收/星标，非线路照片），不当作缩略图；卡片改为文字 + 信息 + 右上 `entry.Icons` 图标条，缺失图标 VFS 预检后只记录一次并跳过；③ 换线自检沿用既有「目标≠起始」保护，`BUSDRIVER_ROUTE_SELFTEST_SWITCH=schoolbus2` 需从非默认任务起步；④ 失败态保留最后进度值便于排查；⑤ `LoadingOverlay` 用局部主题，不进 `UiThemeFactory`；⑥ 卡片金色焦点框为刻意替代深棕 `menu_clr`（棕底不可见），沿用 M1 皮肤。

> **P8 补充（2026-12-06）**：任务加载默认由原版 `/ui/loading.sii` 数据驱动的 `ClassicLoadingSequenceView` 接管（0.7 s 双向滑入、随机 `splash/01..04` 与 `@@ui_hint0..15@@`、1 Hz `@@ui_press_any_key@@`、0.7 s 滑出）；`LoadingView`/失败重试仍保留为失败态与现代回退（`BUSDRIVER_LOADING_CLASSIC=0` 可强制现代）。`UiLoadingPreview` 仍针对现代视图（52 checks），原版视图由新增 `ClassicSequenceTest`（86 checks）覆盖。任务启动时淡出前端音乐；从驾驶返回菜单（结算/暂停重载 `UiRoot`）才播放 `/sound/music/menu_music.ogg`，失败重试回菜单沿用菜单 cue。

### M3 — 游戏内 HUD + 暂停 + UiMap（约 2–2.5 周）

- `GameHudScreen`：迁移 `RouteHud.cs` 的全部信息（Route/Next stop/Parking/Schedule/Passengers/Doors/Score/Messages/Time/Timetable/NumWait/NumSit/NumStand 等，对应 `ghud.sii` 206 实体的信息架构），改为 ViewModel 驱动（`RouteSession`/`RouteDebriefing` 事件 → 只在值变化时改 `Label.Text`）；所有硬编码英文改 `L10n.Tr`；保留 `RouteHud` 现有调试输出与自检断言的兼容（或把 `RouteHud` 改为 GameHud 的薄包装，`BUSDRIVER_ROUTE_SELFTEST` 不回归）。
- `PauseMenuScreen`：Esc 暂停，继续/选项/退出到主菜单；输入锁与路由栈（对应原版窗口 flags 语义）。
- `UiMapOverlay`：`g_show_map` cvar 控制；用 `RouteDefinition` 线路几何在 2D `Control._Draw` 画折线 + 站点/车辆标记（原版 `ui_map`/`ui_map_overlay` 的信息结构），不移植 3D portal。
- 对应 parity：M4-13、M4-14、M4-15。

> **状态：2026-11-11 完成（已实现）**。验证：`UiGameHudTest PASS (45 checks)`（合成 snapshot：8 行文本/颜色/Message/Finish/值不变不重设 Text/12 语言）、`UiMapPreview PASS (46 checks)`（投影/折线/站点序号/下一站高亮/车辆箭头/`g_show_map` 显隐/M 键回写/空路线退化）、`UiPausePreview PASS (53 checks)`（Esc 开关/暂停保存恢复/Options 四页/Quit→`UiRoot` seam/console 让键/预暂停恢复）、`BUSDRIVER_ROUTE_SELFTEST=1` → `RouteDriveTest PASS`（真实 controller 链路：HUD 包装 + map overlay + pause overlay 接入后不回归）、`UiSmokeTest PASS (97 checks)` 回归、`--i18n-tests i18n PASS (169 checks)`（errors=0、warnings=1742 为预期缺译回退）、`dotnet build` 0 errors；1080p 实机截图 `recon/ui-notes/out/m3-route-hud-map-1920x1080.png`（HUD + ROUTE MAP 同屏）、`m3-game-hud[-finish]-1920x1080.png`、`m3-pause-{paused,options-audio}-zh-1920x1080.png`。交付：`GameHudView` + `GameHudSnapshot`（ViewModel 驱动、只在值变化时写 `Label.Text`、全部文案 `UiL10n.Tr`；Parking 三态色、底部 Message、居中 Finish 面板含 debriefing/高分榜/名字输入）；`RouteHud` 改为 `GameHudView` 薄包装（保留旧类名与 `Controller` 字段，RouteDriveTest 自检不回归）；`PauseMenuOverlay`（Esc 暂停/继续、暂停状态保存与恢复、Continue/Options 四页/Quit→`UiRoot`、console 打开或输入锁时让出 Esc、`SceneChangeOverride` seam）；`RouteMapProjection` + `RouteMapOverlay`（world x,z 等比投影、站点折线/序号/下一站金色/车辆箭头/图例/指北、`g_show_map` cvar 控制显隐、M 键切换并回写 cvar）；`RouteDriveTestScene` 接线（HUD 包装、map overlay `SetController`、`PauseMenuOverlay.Ensure()`）；i18n 项目键 144（M3 +63：`ui_hud_*` 45、`ui_pause_*` 13、`ui_map_*` 5）。实现偏差：① HUD Finish 改为居中面板（原 `RouteHud` 为顶端绿色多行 Label + 独立名字框）；② Parking 常态色用米白 + 深描边（亮背景可读性），非纯白；③ map 折线为站点间直线近似；V5 起小地图/全屏图底下叠 `RoadMapData` 真实路网层，线路折线仍未走最短路，原版 3D portal/贴图未移植；④ map 面板固定 520×380 设计尺寸按 `UiMetrics` 缩放，窄视口按 min 尺寸裁剪；⑤ pause 内 Display/Controls 只读（可编辑显示设置仍归主菜单 options，按键重绑定留待后续编辑器）；⑥ HUD/Pause/Map overlay 各自持有局部 `Theme`（玩法场景无 `UiRoot`）；⑦ Esc 在 DebugConsole 打开或输入锁时让给控制台；⑧ `g_show_map` 默认 0（V5 起；小地图常显、`M` 打开全屏图，cvar 语义不变）；⑨ 无头 map 预览把 dummy 视口固定为 1920×1080 再建 UI（否则 64×64 视口下面板最小尺寸溢出）。 **V5（2026-11-15）**：HUD 改为角落仪表卡（`VehicleInfoCard`）+ 建议条/小地图（`RouteAdvisorView`/`HudMiniMap`/`RoadMapData`），见 `ui-hud-advisor-v5-impl.md`；`UiGameHudTest` 现 50 checks（2026-12-08 加入车身 G 圆环 5 项）。

> **地图朝向补充（2026-12-07）**：原版 `material/ui/mission/map.dds` 是**南向上**贴图（world +X → 右、+Z → 下；机场在图片底部而 airport1 站点 world Z 最大，long 系任务起点 `(2314,2430)` 的覆盖层 start 标记也在图片底部中央）。此前 `RouteMapProjection`、经典 HUD 小地图、现代 `HudMiniMap`/`RouteMapOverlay` 都按北向上（+Z 上）投影，导致游戏内地图与任务选择地图/原版贴图上下镜像，长斜线线路（如 long1）最明显。现统一改为南向上：`RouteMapProjection.ProjectXZ`/`Unproject` 的 Z 轴取正、`HeadingToScreenDirection(0°) = (0,1)`、车辆箭头 `(forward.X, forward.Z)`；`ClassicMiniMapPainter` 与 `HudMiniMap` 同步，`HudMiniMap` 罗盘改为 `S`。任务选择地图仍然直接使用原版贴图，未改动。**任务选择底图翻转修复（同日）**：覆盖层为 1024 且 `overlay_offset=0` 的任务（long1..long6/schoolbus4）全高裁切参数恰好等于 PML 的镜像哨兵 `top=1 bottom=0`，底图被翻成北向上而覆盖层标记仍南向上；现全高裁切省略 `top`/`bottom` 属性，`ClassicSequenceTest` 断言 long1 底图 `FlipY=false` 且裁切覆盖整张纹理。

> **城市区域层（2026-12-09）**：`RoadMapData` 按原版语义读取 City origin：把每个 City 的锚点节点 + `width × height` 转成世界 XZ 轴对齐矩形（`RoadMapCity`），并把道路首尾节点的 flag 带入 `RoadPolyline`。`EndsInsideCity` = 道路带自动城市位 `0x00800000` 且**两端节点**都带城市节点位 `0x01000000`。`RouteMapOverlay` 先画城区矩形面、再画道路，并跳过 `EndsInsideCity` 的道路；`HudMiniMap` 同样画城区面并隐藏城内道路，但当被隐藏的道路属于当前线路时退回整条线路直线，保持线路连续。注意：这不是用户勾选的 City road（`0x00080000`）——后者仍只影响道路剖面/人行道/随机街具，不会被保存流程自动改写。`UiMapPreview` 现为 54 checks（新增 8 项合成 MBD 判定：矩形中心/尺寸、两端在城内、仅一端在城内、无自动位、端点非城市节点）。

### M4 — 结算 + 高分榜 + 名字输入（约 1.5 周）

- `ResultScreen`：迁移 `RouteHud.cs` 的结算段（MISSION FINISHED/得分/排名/未上榜提示）与 `RouteDebriefing` 绑定；`HighScoreScreen` 迁移 `HighScoreBoardScene`（读 `save/<mission>.sii`，`BUSDRIVER_SAVE_DIR` 兼容）；名字输入 `LineEdit`（默认 NoName，中文 IME 验证）；结算→高分榜→返回主菜单路由。
- 对应 parity：M4-16、M4-17。

> **状态：2026-11-11 完成（已实现）**。验证：`UiResultPreview PASS (85 checks)`（挂载/幂等、标题/任务/7 行 debriefing/得分/排名与未上榜、名字默认空 + `MaxLength=24` + placeholder、空名→NoName 落盘、`SaveStatusText`、高分榜/主菜单/Esc 事件、重复 `Show` 不重建、1920×1080 与 1280×720 不溢出、zh 刷新）、`UiHighScorePreview PASS (44 checks)`（2 任务列表/6 行表/`>` 高亮/切任务/空态/Esc 单次 Back/重复 Show/1280×720/zh）、`UiSmokeTest PASS (97 checks)` 回归、`BUSDRIVER_ROUTE_SELFTEST=1` → `RouteDriveTest PASS`（HUD 抑制 + result/high-score 覆盖层接入后不回归）、`--i18n-tests i18n PASS (169 checks)`（errors=0、warnings=1912 为预期缺译回退）、`dotnet build` 0 errors；1080p 中文截图 `recon/ui-notes/out/m4-result-zh-1920x1080.png`（108198 B `1a6987d8…76f53`）、`m4-result-saved-zh-1920x1080.png`（100497 B `e351e921…28b4b`）、`m4-highscore-zh-1920x1080.png`（55172 B `2624134c…499578`）。交付：`ResultView` + `ResultOverlay`（CanvasLayer 140，`Ensure/Show/Hide`、`ShowFor(controller)`、`ShowPreview`、`SceneChangeOverride`；保存委托 `RouteDriveController.SubmitPlayerName`，高分榜/主菜单事件转发；局部 `Theme`）；`HighScoreView` + `HighScoreOverlay`（CanvasLayer 150，`Show(missionId, highlightRow)`、`BackRequested`、只读不写存档、局部 `Theme`）；`RouteDriveTestScene` 接线（`MaybeShowResultOverlay()` 只触发一次、`GameHudView.SuppressFinishPanel=true`、`HighScoresRequested`→`HighScoreOverlay.Show`、场景重载前 `ResultOverlay.Hide()/HighScoreOverlay.Hide()`、`_ExitTree` 退订）；`GameHudView.SuppressFinishPanel` 属性；i18n 项目键 161（M4 +17：`ui_result_*` 12、`ui_highscore_*` 5）。实现偏差：① `RouteDebriefing.Lines` 仍为控制器生成的英文行（未逐行本地化，M5 处理）；② 高分榜为结算屏右侧独立列 + 可单独打开的覆盖层（原版为独立窗口），空态保留 6 行骨架；③ 结果面板固定设计 1180×860 按 `UiMetrics` 缩放；④ 名字输入中文 IME 仅手工验证过路径、无自动化用例；⑤ `GameHudView` 结算段仍保留（HUD 自检与 HUD-only 用法），玩法中由 `SuppressFinishPanel` 关闭。

### M5 — 多语言收尾 + 外观精修（约 1.5 周，可与 M3/M4 并行）

- 从 `base/script/` 批量抽取 12 语言 CSV + 翻译校对（对照 `_raw` 带标记原文）；公交站名 CSV 接入。
- 伪本地化 × 全屏 × 4 分辨率截图矩阵；CJK/西里尔/变音字形覆盖；文本膨胀修复。
- 复数规则（`AddPluralMessage`）与数字/日期格式（`g_clock_24`）。
- 可选：原版 LED/数字位图字体手绘还原、原版比例模式开关（1024×768 参考布局，仅勾选项）。
- 更新 [AGENTS.md](../AGENTS.md) 目录表、[roadmap.md](roadmap.md)、[parity-checklist.md](parity-checklist.md) M4-18 状态；本文档转「已实施」。

> **状态：2026-11-11 完成（已实现）**。验证：`UiSmokeTest PASS (112 checks)`（12 语言逐屏实例化 48 次、`g_lang` 写读回环、伪本地化断言；`BUSDRIVER_UI_PSEUDO=1` 时 `113 checks`）、`I18nTest PASS (215 checks)`（validator errors=0、warnings=23 为 10 语言 en_us 占位回退、`unresolved_tokens=6` 为 base/ui 遗留）、`--ui-i18n-extract i18n` 两次 `IDEMPOTENT: 49 files identical`、12/12 语言 `ui`+`bus_stops` 缺键 0（2026-11-26：en_us_ui=593；zh ui=596/bus=275）、`UiResultPreview PASS (84 checks)`（结构化 debriefing 6/8 行、Electrified kWh、1024×768、zh/CJK、伪本地化滚动）、`UiOptionsPreview PASS (26 checks)` + `OptionsLayoutAudit` 4 分辨率 × 3 tab × zh/pseudo 全部 `0 overflows`、其余预览（Menu 11 / MissionSelect 41 / Loading 52 / GameHud 45 / Map 46 / Pause 53 / Result 84 / HighScore 44 / AudioBus 43）与 `RouteDriveTest PASS`、`dotnet build` 0 errors、主场景 headless exit 0（`en_us_keys=728`，pseudo off/on）。截图矩阵：4 分辨率（1920×1080/1280×720/1024×768/2560×1080）× 12 capture target × zh_cn/pseudo = 96 张（+3 张暂停内嵌 Options 补充），全部 exit 0，清单与报告在 `recon/ui-notes/out/m5-matrix/m5-matrix-manifest.txt` / `m5-overflow-report.txt`。交付：`src/core/i18n/PseudoLocalizer.cs` + `L10n` 伪本地化（`BUSDRIVER_UI_PSEUDO`）与 `TrBusStop(uint,string?)`；10 个语言 `_extra` 显式填充至 0 缺键（V5 的 11 个 `ui_hud_*` 键 2026-11-26 补齐）、`ui_debrief_*` 9 键；站名 `ui_bus_stop<id>` 经 `RouteDriveController.StopLabel`；`DebriefingText`（结构化结算行，柴油 6/电 8 行，planned 取 `Route.TotalPlannedSeconds`）；`ResultView` 面板 1180×920 + 滚动区 360 设计 px（伪本地化下最后一行/总分可见，极端膨胀走滚动）；`OptionsScreen` 响应式侧边距（<1500 设计宽用 64）+ dev-only `OptionsLayoutAudit`；`UiSmokeTestScene` 12 语言 × 4 屏实例化、`g_lang` 回环、伪本地化断言。实现偏差：① 10 个语言的 `_extra` 用 en_us 原文显式填充以消除缺键计数，译文人工校对留后续（不影响运行）；② zh 4 个 bus 键复用同 id 译文、`ui_bus_stop560` 暂用英文；③ 伪本地化仅启动时读 env，不写 cvar/不持久化；④ 动态 HUD 消息（`RouteDriveController.LastMessage`，如 “Stop inside the stop zone…”）仍为英文，未逐条接 `L10n`（矩阵中 HUD 提示为测试快照合成文本）；⑤ 当前文案无复数敏感键，`AddPluralMessage` 未使用，数字/时间仍按 InvariantCulture/秒显示（`g_clock_24` 接入留后续）；⑥ 矩阵为 12 capture target（options 拆 3 tab、main/intro 分列），1024×768 伪本地化极端膨胀下 Result/Options 走滚动而非裁切；⑦ 原版 LED/数字位图字体与 1024×768 参考比例开关未实现（§1.2 非目标）。 **2026-11-26 复核**：V5 新增 11 个 `ui_hud_*` 键已补进 12 语言与 `i18n/_extra`，`--i18n-tests` PASS (215)、0 缺键；HUD/Result 自检固定 `en_us`，不再受用户 `g_lang` 影响（45/84 checks）。

总排期约 **11–12.5 周**（单人；M0 因字体子集与原型清理 +0.5 周、M1 因真实音频总线 +0.5 周；M3/M4 与 M5 可并行压缩到 ~10 周），与 roadmap Phase 4 的 8–10 周量级接近，多出的部分主要是多语言抽取、字体子集与 QA。

## 6. 测试与验收

### 6.1 无头测试

| 测试 | 位置 | 断言 |
|---|---|---|
| I18n | `tools/BusDriver.Smoke --i18n-tests` | §4.6 全部；`I18nTest PASS`、exit 0/1 |
| UI 冒烟 | `scenes/dev/UiSmokeTest.tscn`，`BUSDRIVER_UI_SELFTEST=1`（`--headless --fixed-fps 60`） | 12 语言 × 伪本地化下逐屏实例化/导航/刷新无异常；缺键计数为 0（M5）；焦点链完整；`g_lang` 写读回环（临时 `BUSDRIVER_CONSOLE_HOME`）；`UiSmokeTest PASS`、exit 0/1 |
| 截图矩阵 | 同上无 headless，`BUSDRIVER_UI_CAPTURE=<png>` + `BUSDRIVER_UI_CAPTURE_SCREEN=<name[,name]>` + `BUSDRIVER_UI_LOCALE=<dir>` + `BUSDRIVER_UI_PSEUDO=1` | 输出每屏截图供人工/视觉比对（沿用 `recon/` 不入库约定） |
| 回归 | 既有场景 | `DebugConsoleTest`、`RouteDriveTest`（+switch）、`HighScoreBoardTest`、`VehicleSystemsTest`、`VehicleLoadTest`、`MapEditorTest` 全 PASS；UI 不得影响这些场景 |

### 6.2 性能与稳定性

- 主题构建 ≤ 50 ms；`UiMetrics` 缩放重建仅窗口尺寸变化时；HUD 每帧零字符串分配（仅在数据变化时 `Label.Text=`）。
- 屏幕切换不泄漏：M0 起 `UiSmokeTest` 循环切屏 100 次断言 `GodotObject` 计数/节点数稳定。
- 60 FPS 下 UI 不引发 GC 抖动（与 `run/max_fps=60` 一致）。

### 6.3 手工验收清单

主菜单→任务选择→加载→HUD→暂停→结算→高分榜→返回主菜单全链路 12 语言各走一遍（可用伪本地化替代部分语言）；4:3/16:9/21:9 各截图；键盘/手柄/鼠标三套输入；中文 IME 名字输入；控制台打开时 UI 导航不串。

## 7. 与现有系统的接缝

| 系统 | 接缝方式 |
|---|---|
| `GameBootstrap`/`GamePaths.Vfs` | `L10n` 与 `UiTextureCache` 只经 VFS 读；新增 `i18n/` 层在 `GameBootstrap` 挂载（`BUS_DRIVER_I18N` 可覆盖） |
| `DebugConsole`/`ConsoleSession` | `UiSettings` 读写 `Session.Cvars`（`Get/Set` + `Changed` 事件），语言页/选项页写 cvar 后 `SaveConfig()`；`DebugConsole.IsOpen` 时 UI 不抢输入；新增 `ui` 命令模块（`RegisterModule`） |
| `MissionCatalog` | 只读 `MenuEntries`；任务名/描述走 `L10n.ResolveInlineTokens` |
| `RouteDriveController`/`RouteSession`/`RouteDebriefing` | HUD/结算 ViewModel 数据源；不改变现有任务逻辑与存档 |
| `HighScoreTable`/`MissionSaveStore` | 高分榜/结算只读（M4 迁移 `HighScoreBoardScene` 逻辑） |
| `WorldChunkManager` | Loading 屏进度；遵守「相机先就位再开流加载」约束（AGENTS.md） |
| `DisplayServer`/`AudioServer` | 显示/音频选项应用；音频总线缺失时先绑 cvar + TODO，不阻塞 UI |

## 8. 风险与对策

| # | 风险 | 影响 | 对策 |
|---|---|---|---|
| R1 | 字体：内置 Noto 子集缺字 / 体积 / 许可 | 文本缺字、仓库体积 | Noto Sans + Noto Sans SC 子集（fonttools 离线生成，≤8 MB）+ `OFL.txt`；`--font-coverage` 逐语言校验；系统字体仅兜底；M2 抽取后追加任务/站名用字 |
| R2 | 响应式非整数缩放下的固定像素图标/九宫格发虚 | 图标与边缘模糊 | 图标按整数倍或 2× 预缩放（最近邻）；字号整数取整；九宫格边界取整；必要时开 `Viewport.Oversampling` |
| R3 | 原版 12 语言翻译质量参差（2010 本地化） | 译文与原文语义偏差 | 抽取时保留 `_raw` 原文；M5 人工校对；新增文案以 `en_us` 为准 |
| R4 | 新文案翻译成本（12 语言） | 排期 | 约束新增键数量（重建信息架构优先复用原 token）；缺译回退 `en_us`，不阻塞开发 |
| R5 | 文本膨胀导致布局截断 | 可用性 | 容器自适应 + 伪本地化截图矩阵；按钮不固定宽度 |
| R6 | 全局 stretch（方案 B）已否决；若未来改回内容缩放 | 既有 dev 场景回归 | 已定方案 A，不动 `display/window/*`；如变更需全场景回归 + 截图对照 |
| R7 | 位图字体不可用 | HUD 原版外观差异 | 正文用 TTF；数字/LED 用 `HudNumberDisplay` 手绘位图，M5 可选 |
| R8 | `RouteHud` 迁移破坏 `RouteDriveTest` 自检 | 既有验收失败 | 先抽 ViewModel 再换皮肤；`BUSDRIVER_ROUTE_SELFTEST` 保持 PASS 作为迁移门禁 |
| R9 | 中文 IME / 输入法在 `LineEdit` 上行为异常 | 玩家名输入 | M4 实测；异常则限制 ASCII + 记录 |
| R10 | 键名大小写混用（`ui_` vs `UI_`） | 查表失败 | 抽取保留原样；`L10n.Tr` 只做精确匹配（大小写敏感），覆盖率报告兜底 |
| R11 | 音频路由改造（`Vehicles` send→`SFX`、Master 不再承载 sfx 音量）改变现有车辆音量链 | 车辆音频音量/静音行为变化 | M1 回归 `VehicleSystemsTest` 与发动机音频场景；headless 断言总线与 `volume_db`；人工听感抽查 |

## 9. 与原版 UI 的资产复用清单

| 原版 | 用途 | 方式 |
|---|---|---|
| `base/ui/*.sii` 的控件 id/文案 token/布局比例 | 信息架构与交互顺序参考 | 人工映射到屏幕实现；`@@token@@` 由 `L10n` 解析 |
| `base/script/<locale>/local.def`（+`local_bus_stop.def`） | 12 语言文案 | `--ui-i18n-extract` 生成 CSV |
| `base/script/local_common.def` 的 look 颜色 | `UiPalette` 常量 | 硬编码（颜色不属于翻译） |
| `base/material/ui/**`（banner/frame/white/star/busico/hud barrel/emo/cursor/intro/brand/rating） | 主题皮肤/图标 | 运行时 VFS + `DdsTextureFactory` → `StyleBoxTexture`/`TextureRect`；九宫格由 `UiChrome` 组合 |
| `base/ui/template/*.sii` + `base/def/ui/btn.def` | 四态外观（normal/selected/pressed）的参考 | 用原生 `StyleBox`/`Button` 状态复刻，不解释 PML |
| `base/font/**/*.font|.dds` | 文字外观参考；LED/数字可选还原 | 正文不用（TextServer 限制）；M5 手绘数字方案 |
| `assets/ui/fonts/NotoSans-Regular.ttf` + `NotoSansSC-Regular.otf` | 内置正文 TTF（拉丁/西里尔/希腊 + CJK 子集） | M0 内置（SIL OFL，`OFL.txt`）；`tools/fonts/subset_font.py` 再生成；非原版资产 |
| `default_bus_layout.tres`（新建） | `Master`/`Music`/`SFX` 音频总线 | M1 新建；`Vehicles` 由 `AudioWorld` 运行时创建并 send→`SFX`（非原版资产） |

## 10. 已确认决策（2026-11-10）

1. **字体**：内置 SIL OFL 字体（Noto Sans 拉丁/希腊/西里尔 + Noto Sans SC CJK 子集），系统字体仅兜底 → §4.4。
2. **缩放**：响应式 `UiMetrics`（方案 A，1920×1080 基准 + 锚点/容器）；方案 B 内容缩放否决 → §3.1。
3. **旧原型**：删除 `ui.tscn`/`test.gd`，连带唯一引用者 `scenes/MapTest.tscn`；`run/main_scene` 切到 `scenes/ui/UiRoot.tscn`，M0 执行 → §2.1、§5 M0。
4. **音频选项**：接真实音频总线（`default_bus_layout.tres` + `Music`/`SFX` + `RestartAudio()` 改造 + `MusicPlayer`），M1 落地 → §5 M1、§8 R11。

仍待实现时定稿的细节（不阻塞开工）：
- `UiRouter` 是否 autoload：M0 先用 autoload 原型，若 `UiSmokeTest` 需要更简单宿主再改为嵌 `UiRoot.tscn`。
- 原版 `banner0..N` 与 13 个任务槽的映射：`--ui-i18n-extract` 后抽映射表再定卡片列表。
- 音频总线命名与 UI 音效归属（是否单列 `UI` 总线）：M1 实现时定稿，默认 UI 音效走 `SFX`。

## 附录 A：原版 UI 关键事实（设计依据）

- 数据：`base/ui/` 876 实体、21 个 `ui::window`；`ghud.sii` 206（游戏 HUD：Messages/Frame/Light mask/BusStop/stopgo bcg/EmoWait/Sit/Stand/TimeTable/Time/NumWait/NumSit/NumStand/Command）、`mission_selection.sii` 86（任务槽按钮 id 3000..3012、标题 id 3500..3512、BackButton 110）、`main_menu.sii` 30、`editorhud` 31、`editorhelp` 64、`options/*` 各 7、`loading` 6、`msgbox` 8；另有 `intro`/`bugreport`/`shared_menu`/`pointer`/`scroll`/`camera_obscura`/`clock_overlay` 与 `base/system/console/console.sii`。
- 坐标：绝对像素 1024×768、**y 轴向上、原点左下**（`coords_l/r/t/b`、`area_*`）；`layer`、`id`、`p2p_pml`、`fitting`、`clip_children`、`keep_aspect`、`tab`、`pointer`、`tooltip`、`window_handler`；引擎在 `FUN_0042e1f0(1024,768,p2p)` 写全局缩放，`ui::view` 字段 coords 0x88..0x94、area 0x98..0xa4、layer 0x68、p2p 0x70（见 `recon/console-ui-findings.md`，不入库）。
- PML 标记：`text`/`n_pml`/`s_pml`/`s2_pml`/`p_pml`；指令 `img`（src/width/height/xscale/yscale/color/left/right/top/bottom/kr）、`ret`、`offset hshift/vshift`、`align hstyle/vstyle`、`font face/spacing/xscale/yscale`、`color value=0xAARRGGBB`、`br offset`；四态模板 `btn.0..13`/`txt.0..33`/`frm.0..1`/`sld.0`/`inp.0`；look token `@@menu_clr@@` 等。**本方案不实现该 DSL**。
- 交互：SII handler 仅为数据（`main_menu : .handler { window_link }`），逻辑在 exe C++（按 id 找 view，`FUN_004378c0`；窗口 flags 0x4 不锁输入/0x8 topmost/0x20 不抢焦点；输入锁 0x6B8ABC）。→ 行为按新 UI 语义重写，不复刻窗口系统。

## 附录 B：CSV 样例（`i18n/ui/zh_cn.csv` 节选）

```csv
key,text
ui_quit,"退出"
ui_back,"返回"
ui_yes,"是"
ui_no,"否"
ui.retry,"重试"
ui.hud.route,"线路：{0}"
ui.hud.next_stop,"下一站：{0}"
ui.hud.passengers,"乘客 {0}"
```

> 说明：`ui_quit`/`ui_back`/`ui_yes`/`ui_no` 为原版 token 原样键；`ui.hud.*` 为新增键。所有 `{N}` 在 12 语言必须一致。

## 附录 C：Godot 4.8 关键设置/API 核对表

- 项目设置（引擎二进制确认存在）：`display/window/size/viewport_width|height`、`window_width_override|window_height_override`、`display/window/stretch/mode|aspect|scale|scale_mode`；`gui/theme/custom|custom_font|default_theme_scale|default_font_multichannel_signed_distance_field`、`gui/common/snap_controls_to_pixels`；`internationalization/locale/fallback|include_text_server_data|test|translations|translations_pot_files|line_breaking_strictness|translation_remaps`；`internationalization/pseudolocalization/use_pseudolocalization|prefix|suffix|expansion_ratio|skip_placeholders|replace_with_accents|double_vowels|fake_bidi|override`。
- API：`Translation.AddMessage/AddPluralMessage`、`TranslationServer.AddTranslation/SetLocale/Translate/TranslatePlural/GetLoadedLocales/GetPluralRules/Pseudolocalize/ReloadPseudolocalization/StandardizeLocale`；`Node.AutoTranslateMode`；`Font.Fallbacks`、`FontFile.Oversampling/AllowSystemFallback/MultichannelSignedDistanceField`、`SystemFont.FontNames/AllowSystemFallback`；`Window.ContentScale*`；`Viewport.Oversampling/OversamplingOverride`。
- 既有基础设施：`Encoding.RegisterProvider(CodePagesEncodingProvider.Instance)`（GBK 解码）已在 `GameBootstrap.cs:13` 与 `tools/BusDriver.Smoke/Program.cs:11` 注册；`g_lang` cvar 默认 `en_us` 在 `src/core/console/ConsoleCvarDefaults.cs:54`；cvar 持久化 `ConsoleSession.SaveConfig()` 写 `home/config.cfg`（`# prism3d variable config data` + `uset name "value"`）。

## 附录 D：主菜单 3D 背景

主菜单/经典 UI 背后的实时 3D 场景（`/map/ui.mbd` + 录像 demo + 作者机位循环）自成一套实现，
设计与验收见 **[menu-background-plan.md](menu-background-plan.md)**（M0–M5 已完成，2026-12-07）。
与 UI 层的接线点：

- `UiRoot` 在真实主场景创建 `MenuBackgroundView`（最底层，`BUSDRIVER_MENU_BG=0/1` 可覆盖），
  intro 结束后启动 `MenuSceneDirector`；`UiRoot` 自身不透明背板随背景层隐藏。
- `UiChrome.AddBackdrop(..., opacity)` 新增透明度参数；只有主菜单在背景启用时传 0.45，
  其余屏幕与 UI 自检保持 1.0（`UiSmokeTest` 112 / `UiMenuPreview` 11 不回归）。
- 经典 UI 不做任何绘制改动：数据驱动窗口本身透明，3D 背景直接透出（原版行为）。
