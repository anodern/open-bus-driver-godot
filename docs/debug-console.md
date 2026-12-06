# 调试控制台（反引号 / `g_console`）移植说明

> 状态：**已实现（2026-10-25，Phase 7.0）**。引擎无关核心 + Godot 自动加载层 + 开发自检场景已落地。
> 原版取证：[debug-console-exe-recon.md](debug-console-exe-recon.md)（`busdriver.exe` 1.5 build 26144 的行为、地址与常量）。
> 本文只描述移植现状：架构、激活语义、UI、命令面、扩展方式、文件格式、环境变量、测试与已知偏差。

---

## 1. 概述

原版通过 `g_console` cvar（默认 `"0"`）在启动时**预先创建、初始隐藏**一个控制台窗口；玩家按反引号（`grave`）触发默认绑定 `ui t console:system_02` 切换显示。`g_console=0` 时窗口对象不存在，`ui t` 只会打印 `[ui] (t) console:system_02 could not be created/found`。

移植保持同一套语义，但用 Godot 实现渲染与输入：

- **核心层**（`src/core/console/`，命名空间 `BusDriver.Core.Terminal`）是纯 C#、不引用 Godot：分词器、命令注册/派发、cvar、`exec`、历史、补全、UI 窗口状态机、配置文件读写。无头工具 `BusDriver.Smoke --console-tests` 与 Godot 自检场景共用这套代码。
- **Godot 层**（`src/console/`、`src/autoload/DebugConsole.cs`）：自动加载单例持有 `ConsoleSession`，实现 `IConsoleHost`（退出/暂停/截图/内存统计/世界与车辆服务），绘制面板、处理按键与输入锁，并向外提供扩展注册 API。
- **场景集成**（`src/console/hosts/`）：`MapDriveTest` / `RouteDriveTest` 等场景注册世界/车辆 provider，使 `g_info`、`vehicle` 等命令有真实数据源；`RouteDriveTest` 还注册路由 provider，使 `route <mission>` 能在运行中加载另一条线路。

---

## 2. 架构与文件分布

| 路径 | 作用 |
|------|------|
| `src/core/console/ConsoleSession.cs` | 聚合根：`Log`/`Cvars`/`Commands`/`History`/`Windows`/`Tokenizer`/`Executor`/`Files`/`Bindings` + `IConsoleHost`；`Load()` 读 `config.cfg`/`.history.sii`/`controls.def`，`SaveAll()` 回写 |
| `src/core/console/ConsoleTypes.cs` | `IConsoleHost`、`IConsoleCommandModule`、`IConsoleCommandDefinition`（实现类 `ConsoleCommandDefinition`）、`IConsoleWindow`、`IConsoleInputBindings`、`ConsoleCommandContext`、`ConsoleMemoryStats` |
| `src/core/console/ConsoleCommands.cs` | `ConsoleCommandRegistry`（按名注册、重名先注册者胜）与 `ConsoleExecutor`（行执行：回显→分词→查表→派发 / cvar 回退 / 未知命令） |
| `src/core/console/ConsoleBuiltins.cs` | 原版 37 条命令 + `help`/`clear` 移植扩展 |
| `src/core/console/ConsoleCvarDefaults.cs` | 原版 60 个静态 cvar 的默认值/类型/flags（57 可保存 + `sys_info` 只读 + 2 内部） |
| `src/core/console/ConsoleCvars.cs` | cvar 存储、类型校验、只读保护、`uset` 动态变量、`Changed` 事件（Godot 层据此响应 `g_console`/`g_minicon`） |
| `src/core/console/ConsoleFiles.cs` | `/home/...` 路径解析、`config.cfg`、`.history.sii`、`controls.def` 读写 |
| `src/core/console/ConsoleHistory.cs` | 25 条历史（丢最旧、不去重、上下召回）+ `ConsoleCompletion`（命令名前缀/公共前缀） |
| `src/core/console/ConsoleLog.cs` | 256 行日志环（`Revision` 供 UI 增量刷新） |
| `src/core/console/ConsoleTokenizer.cs` | 原版分词规则（空格/Tab、单双引号、`\` 转义、`$name`/`${name}`、128 token / 2047 字符上限） |
| `src/core/console/ConsoleWindows.cs` | `ui` 命令的窗口注册表（`console:system_02`、`minicon:system_03`） |
| `src/autoload/DebugConsole.cs` | Godot 自动加载单例（`BusDriver`）：`Instance`、`Session`、`IsOpen`、`InputLocked`、`MiniBarVisible`、`ConsoleWindowCreated`、`Open/Close/Toggle`、`Log`、`Execute`、`RegisterCommand`、`RegisterModule`、`RegisterVehicleHost`/`RegisterWorldHost`/`RegisterRouteHost`（及对应 Unregister）、`RebuildUi` |
| `src/console/ui/**`（`BusDriver.ConsoleUI`） | `ConsolePanel`（面板布局/版本行/焦点）、`ConsoleLogView`（日志绘制/滚动）、`ConsoleInputLine`（输入行：回车/历史/Tab/PageUp/Down/Esc）、`ConsoleMiniBar`（顶部小条）、`ConsoleBackground`（p3dlogo 平铺或 alpha 182 纯色）、`ConsoleBitmapFont`（位图字体→Godot Font，缺失回退主题字体）、`ConsoleUserBindings`（`IConsoleInputBindings`：`bind_*`/`imp_alias` 按键解析与派发） |
| `src/console/hosts/**`（`BusDriver.ConsoleHosts`） | `ConsoleHostAdapter`（`IConsoleHost` 的 Godot 实现：退出/暂停/截图/内存/音频/物理/显示/世界委托）、`ConsoleHostRegistry`（世界/车辆/路由 provider 注册表）、`ConsoleInputLock`（控制台打开时的全局输入锁）、`VehicleConsoleHost`（`IVehicleConsoleHost`/`IWorldConsoleHost` 接口）、`VehicleConsoleCommands`（`vehicle`/`unstuck` 扩展命令）、`RouteConsoleHost`（`IRouteConsoleHost` 接口）、`RouteConsoleCommands`（`route` 扩展命令）、`VehicleSiiLibrary`（`vehicle/driveable/*.sii` 枚举/解析） |
| `src/console/dev/DebugConsoleTestScene.cs`（`BusDriver.ConsoleDev`） | 无头自检 / 截图场景（见 §8） |
| `scenes/dev/DebugConsoleTest.tscn` | 自检场景入口 |

数据流（一次回车）：

```
按键 Enter → DebugConsole(UI) → Session.Execute(line)
  → ConsoleExecutor.ExecuteLine：回显 → ConsoleTokenizer → Commands.Find
      ├─ 命中 → Handler(ConsoleCommandContext) → 写 Session.Log / 操作 cvar / 调 IConsoleHost
      ├─ 未命中且是 cvar → 打印 `"name" is:"value"` 或赋值
      └─ 都未命中 → `[cmd] 'name' - unknown command`
  → Log.Revision 变化 → UI 日志区重建（20 Hz 级节流）
```

---

## 3. 激活语义与环境变量

### 3.1 `g_console` / 反引号

| 场景 | 原版行为 | 移植行为 |
|------|----------|----------|
| `g_console=0`（默认） | 启动不创建控制台窗口；反引号打印 `[ui] (t) console:system_02 could not be created/found` | 相同：`Toggle()` 不打开，日志写入同一条 `[ui] (t) console:system_02 could not be created/found` |
| `g_console=1` | 启动即创建面板但**保持隐藏**；首次反引号才显示 | 相同：面板预创建（`Visible=false`），反引号/`Toggle()` 显示；再按隐藏 |
| 打开时 | 推入输入上下文、锁全局输入（flags=`9` 无 `l` 位），抢焦点 | `IsOpen=true`、`InputLocked=true`（UI 层拦输入事件） |
| 关闭时 | 反向解锁 | `IsOpen=false`、`InputLocked=false` |
| 游戏逻辑 | 未见暂停证据（仅锁输入，unknown-6） | 只锁输入，不暂停游戏 |

- 默认绑定：反引号 → `ui t console:system_02`（原版 `def grave { command:"ui t console:system_02" privileged:1 }`）。
- `g_console` 改动在运行时生效：`uset g_console 1` 后下一次 `Toggle()` 即可打开（自动加载层监听 cvar `Changed` 并登记窗口）；运行中把 `g_console` 改回 `0` 会关闭已打开的控制台（移植便利行为）。
- `g_minicon=1` 只在 `g_console=1` 有窗口的前提下显示顶部日志小条；`g_console=0` 时 `g_minicon` 无效（与原版一致）。
- **开发场景默认开启**：`res://scenes/dev/**` 场景启动时自动加载层会在内存中把 `g_console` 置 `1`（延迟到主场景就绪后执行，便于调试）；`BUSDRIVER_CONSOLE=0` 关闭该行为，`BUSDRIVER_CONSOLE=1` 强制开启；真实场景保持原版默认 `0` 或 `config.cfg` 值。自检场景在自身 `_Ready` 运行，早于该延迟逻辑，因此仍能看到默认 `0` 与门控失败文案。
- **导出包默认开启（窗口隐藏）**：`OS.HasFeature("template")` 为真的导出构建会在启动后把 `g_console` 置 `1`（不写 `config.cfg`）并预创建控制台窗口，但**不自动打开**；按反引号即可显示，方便直接 `vehicle` / `route`。`BUSDRIVER_CONSOLE=0` 可整体关闭；`BUSDRIVER_CONSOLE_OPEN=1` 才在启动后自动打开。编辑器内运行保持上一条的开发场景/真实场景规则。

### 3.2 环境变量

| 变量 | 默认 | 说明 |
|------|------|------|
| `BUSDRIVER_CONSOLE` | 空 | 覆盖 `g_console` 的启动门控：`1/true/yes/on` 强制开启，`0/false/no/off` 强制关闭**并禁用开发场景/导出包的默认开启**。用于无编辑器/开发启动（等价原版 `-env g_console=1`） |
| `BUSDRIVER_CONSOLE_HOME` | `%USERPROFILE%\Documents\Bus Driver`（Godot 用户目录） | `config.cfg`、`.history.sii`、`autoexec.cfg`、`controls.def` 的用户数据目录（原版 `/home`）。**测试务必指向临时目录**，避免写用户文档目录 |
| `BUSDRIVER_CONSOLE_OPEN` | 空 | `1` = 启动后自动打开控制台（配合截图/调试）；`0` 或留空 = 只预创建、保持隐藏，反引号手动开 |
| `BUSDRIVER_CONSOLE_SELFTEST` | 空 | `1` = 无头自检，输出 `DebugConsoleTest PASS/FAIL` 并以 0/1 退出 |
| `BUSDRIVER_CONSOLE_CAPTURE` | 空 | PNG 输出路径；启动后（可配合 `BUSDRIVER_CONSOLE_OPEN=1`）等待若干帧截图并退出 |
| `BUSDRIVER_CONSOLE_CAPTURE_FRAMES` | `30` | 截图前等待帧数 |
| `BUSDRIVER_CONSOLE_BITMAP_UI_FONT` | 空 | `1` = 输入行/版本行尝试使用运行时位图 `FontFile`（4.8-beta1 默认不栅格化，默认走 `ThemeDB.FallbackFont`） |
| `BUSDRIVER_CONSOLE_FONT_PROBE` | 空 | `1` = 打印位图字体/`FontFile` 加载诊断 |
| `BUSDRIVER_CONSOLE_SMOKE` | 空 | `1` = 启动后打印一组控制台状态诊断（门控/开窗/输入锁/minibar/字体） |

启动顺序（`DebugConsole._Ready`）：解析 `BUSDRIVER_CONSOLE_HOME` → 读取 `config.cfg` / `.history.sii` / `controls.def` → 应用 `BUSDRIVER_CONSOLE` → 执行 `autoexec.cfg`（用户目录优先，其次游戏根）→ 构建面板/MiniBar 节点 → 若 `g_console != 0` 登记 `console:system_02`/`minicon:system_03` 窗口（保持隐藏）→ 延迟到主场景就绪后应用开发场景/导出包默认开启（仅门控，不开窗）与 `BUSDRIVER_CONSOLE_OPEN`。**场景 `_Ready` 在延迟阶段之前运行**，因此需要隔离数据目录时必须由外部调用方设置 `BUSDRIVER_CONSOLE_HOME`。

---

## 4. UI 布局与绘制

原版 `console.sii`（1152×864 坐标，设计基准 1024×768）到移植的映射：

| 原版节点 | 原版位置（1152×864） | 换算 1024×768 | 移植 |
|----------|---------------------|---------------|------|
| `.wnd` 面板 | `coords 0,1152,864,492`（顶部 372 px） | 顶部 ≈331 px | 顶边锚定、全宽，高 `viewportH × 331/768`（`ConsolePanel.PanelHeightRatio`） |
| `.txt0` 背景 | 全面板，`console.mat`（`p3dlogo.dds` 平铺） | — | `ConsoleBackground`：可用游戏数据时平铺 `p3dlogo.dds`，否则纯黑 **alpha 182/255（≈71%）**（`ConsoleBackground.BackgroundAlpha`） |
| `.log` 日志区 | `0,1152,864,512`（352 px） | ≈313 px / **39 行** | `ConsoleLogView`：占面板余下高度；最新行在底部、向上为旧行；`**** more ****`；20 Hz（0.05 s）节流重绘 |
| `.history` 输入行 | `0,990,512,492`（20 px 高、左 990 px） | ≈18 px | `ConsoleInputLine`（`LineEdit`）：高 `viewportH × 17.8/768`，右侧让出版本列；透明主题、字体见下方说明 |
| `.txt1` 版本行 | `990,1151,512,492`（161×20，`ver 0.0` 占位） | — | 右对齐 `Label`，宽 `viewportW × 161/1152`，文本 `ver. <Host.VersionString>`（移植版本，非原版 `1.5 (26144)`） |
| `.hdl` | `ui::consolehdl` | — | `DebugConsole` + `ConsolePanelWindow`（`IConsoleWindow` 适配） |
| `minicon`（`minicon.sii`） | `0,1152,864,764`（顶部 100 px，日志区 46 px ≈5 行） | ≈89/41 px | `ConsoleMiniBar`：高 `viewportH × 88.9/768`、日志区 `× 40.9/768`、最多 5 行；仅 `g_minicon=1` 且控制台窗口已创建、控制台关闭时可见（`MiniBarVisible`） |

绘制/字体：

- 原版使用位图字体 `/system/font/default.font`（字形 **8×9**、`line_spacing:0`、行高 9 px、无 per-type 颜色，仅 type3 行前缀 `\r`）。
- **日志区与 minicon**：用 `PrismBitmapFont` 解析字形，`ConsoleLogView` 以 `DrawTextureRectRegion` 逐字绘制，保持原版 8×9 像素观感；游戏数据缺失时回退 `ThemeDB.FallbackFont`，仅字形比例不同。
  注意 `DdsFile` 会把 RGBA8 行上下翻转（世界纹理需要），而 `.font` 的字形矩形按 DDS 文件的自上而下坐标书写，因此 UI 侧在创建纹理后又整体 `FlipY` 一次并直接采样字形矩形（`ConsoleBitmapFont` / `ConsoleBackground`）。
- **输入行与版本行**：默认使用 `ThemeDB.FallbackFont`（按布局像素高度保证可读）；Godot 4.8-beta1 的 TextServer 对运行时手工构建的 `FontFile` 缓存不栅格化，故位图 `FontFile` 仅作为**可选**路径保留：`BUSDRIVER_CONSOLE_BITMAP_UI_FONT=1` 时尝试使用。
- 日志按类型仅做前缀/颜色区分（移植扩展；原版无配色）。滚动状态首行显示 `**** more ****`（原版为 `\r**** more ****`）。
- 输入行支持：Enter（执行）、Up/Down（历史、边界钳制）、Tab（命令名补全，唯一候选直接替换，多候选补到公共前缀并把候选打印到日志）、Esc/反引号（关闭）、PageUp/PageDown（日志滚动，原版 2 行/帧、Shift 5、Ctrl/Alt 整页）、Backspace/Delete/Home/End/Left/Right、Ctrl+C/V（剪贴板）。原版**无鼠标滚轮**滚动（有界否定），移植未添加。

---

## 5. 命令面

### 5.1 原版 37 条命令与移植语义

原版静态表 40 条记录，实际注册 37 条（`gps`/`sleep`/`wakeup` 未注册，见 §5.2）。移植 37 条全部注册，行为如下（`-2`=已处理、`-3`=失败/未知，与原版返回码一致）：

| 命令 | 原版语义 | 移植状态与偏差 |
|------|----------|----------------|
| `exec <file...>` | 逐文件执行命令文件，`#` 注释、单行 ≤1023 字符、可嵌套 | ✅ 相同；移植追加单文件 16 MB 上限、嵌套深度上限 8（原版递归无显式上限，属保护性偏差） |
| `echo <text>` | 只打印 `argv[1]` | ✅ 相同（多余参数忽略） |
| `set` | **空 stub**（`mov eax,-2; ret`） | ✅ 保持 stub：静默返回，不改 cvar（不做“可用化”，避免与原版行为分歧） |
| `s_info` | **空 stub** | ✅ 保持 stub |
| `uset <name> <value>` | 恰好 3 token；已存在改值，不存在新建（原版为 shadow cvar） | ✅ 相同；偏差：移植把新建变量作为**动态 cvar 持久化**到 `config.cfg`（原版 shadow 不落盘），便于控制台调参保留 |
| `ui s/h/t/i/r/c ...` | 窗口显示/隐藏/切换/插入/移除/发命令，`name[:class]` + flags | ✅ `s`/`h`/`t`/`c` 完整；`i`/`r` 仅预注册窗口、不支持现场创建/移除（打印提示）。`ui c console:system_02 logview <reset\|clear\|up [n]\|down [n]\|page [n]>` 与 `historyline <clear\|focus>` 为移植补充的组件命令。偏差：无 `ui_script` 现场建窗路径 |
| `bind_cmd <trigger> <cmd> [privileged]` | 运行时把按键绑到控制台命令 | ✅ 通过 `ConsoleUserBindings` 写入 `controls.def`（`bind_cmd: '<t>' -> "<cmd>"`）；控制台关闭时 `_Input` 派发命令绑定（`ConsoleSource.Binding`，privileged 参与校验） |
| `unbind_cmd <trigger>` | 解绑命令 | ✅ 同上；未绑定时 `unbind_cmd: no command binding for '<t>'` |
| `bind_imp <trigger> <impulse>` | 绑定冲量 | ⚠️ **适配**：trigger 绑定到命名 Godot 输入动作（`throttle`/`brake`/`gear_up`/…，见 `ConsoleUserBindings.KnownImpulses` 与 `InputMap`），派发时 `Input.ActionPress/Release`；未知名字报 `bind_imp: unknown impulse '<x>'` |
| `unbind_imp <trigger>` | 解绑冲量 | ✅ 同上；未绑定时 `unbind_imp: no impulse binding for '<t>'` |
| `imp_alias <number> <name>` | 给冲量编号改名（16 B 名） | ⚠️ **适配**：把编号别名到已知输入动作名（`imp_alias: <n> -> "<name>"`），不做原版编号表；未知名字报错 |
| `quit` / `exit` | 入消息队列 1，游戏壳帧末退出 | ✅ 立即调用 `IConsoleHost.Quit()`（移植为主线程立即执行，偏差见 §10） |
| `map <...>` | 进入地图 | ⚠️ **未实现**：注册但打印 `map: not implemented in this port`（场景切换由 `MapDriveTest` 等开发场景承担） |
| `preview` | 预览 | ⚠️ 同上（`preview: not implemented in this port`） |
| `edit [map]` | 进入地图编辑器 | ✅ **全局入口**：有编辑器宿主时委托 `IMapEditorConsoleHost`（`MapEditorTest` 场景注册；无地图名重载当前图，有地图名打开该图）；没有宿主时（菜单/驾驶等任意场景）经自动加载注册的 `IMapEditorLauncher` 切换到 `scenes/dev/MapEditorTest.tscn` 并打开 `map`（默认 `bus1`，参数先校验，失败不切场景）；只有无启动器的无头工具才**逐字**保留 `edit: not implemented in this port`。移植扩展命令：`editor info\|reload\|save\|select <i>\|start\|camera\|undo\|redo`（仅编辑器宿主存在时可用）。见 `docs/map-editor-impl.md` |
| `g_path <n>` | 选择渲染路径 | ⚠️ 同上（Godot 渲染路径不可运行时切换） |
| `pause` | 暂停（默认绑定带 privileged） | ✅ `SceneTree.Paused` 切换并打印 `[sys] pause: paused/resumed`；命令保留 privileged 标记 |
| `screenshot` | 截图到 `/home/screenshot/bus_%05u.png` | ✅ 窗口模式写入 `<home>/screenshot/bus_%05d.png`（1–99999，自动建目录）；headless 报 `screenshot: not available in headless mode` |
| `g_mode` | 图形模式（下游未取证） | ✅ 移植宿主切全屏/窗口（`g_mode: fullscreen\|windowed`）；headless 报 `g_mode: not available in headless mode` |
| `g_msaa <0\|2\|4\|8>` | MSAA（下游未取证） | ✅ 设置 `Viewport.Msaa3D` 并同步 `r_msaa`；非法值报 `g_msaa: invalid value ...`，无参数打印当前值 |
| `g_ui_recache` | UI 重缓存（下游未取证） | ✅ `DebugConsole.RebuildUi()`：重载字体/背景、重算面板布局并刷新版本行 |
| `g_info` | 打印世界 `Item/Node count` | ✅ 经 `IWorldConsoleHost` 输出；无 provider 时 `g_info: no world provider` |
| `g_sel_dist <far\|middle\|close\|n>` | 选择距离 | ⚠️ **未实现**（原版世界选择工具）：打印 `g_sel_dist: not implemented in this port` |
| `g_sel_type <name>` | 选择类型 | ⚠️ 同上 |
| `g_item_count <name>` | 统计 | ⚠️ 同上 |
| `g_bus_stop_dump` | dump 站点 | ✅ 经 world provider；无 provider 时打印 `g_bus_stop_dump: no route/world provider` |
| `g_find_stop <n>` | 定位站点 | ✅ 经 world provider；按编号/名称查找并输出坐标 |
| `g_set_sun <index>` | 切太阳配置 | ✅ 经 `IWorldConsoleHost.TryApplySun`；无 provider 时 `g_set_sun: no environment provider` |
| `g_set_sky <index>` | 切天空 | ✅ 经 `IWorldConsoleHost.TryApplySky`；无 provider 时对应提示 |
| `phys_info` | ODE 物理信息 dump | ✅ 经 `IConsoleHost.TryGetPhysicsInfo`；移植输出自定义车辆/物理统计，无宿主时提示不可用 |
| `mm_dump [?bim]` | Prism 内存服务器 dump | ✅ **近似**：`system memory usage : <n> bytes` + managed/heap/对象/资源/节点计数与 GC 统计；`?` 仍打印用法图例 |
| `mm_sys` | 打印系统内存占用 | ✅ 近似：`system memory usage : <bytes>` |
| `mm_flush` / `mm_defrag` / `mm_check` | 内存刷新/整理/校验 | ✅ 近似：`mm_flush` 强制全代 GC、`mm_defrag` LOH 压缩整理、`mm_check` 输出托管堆/可用内存/碎片/终结器统计（best-effort，非 Prism 内存服务器） |
| `s_restart` | 按 `s_device` 重启声卡 | ✅ 近似：把 `s_sfx_volume`/`s_music_volume`/`s_*_enabled` 重新应用到 Master/Vehicles/Music 总线（Godot 音频设备不重建） |

### 5.2 未注册（原版本构建也不可用）

| 命令 | 原版 | 移植 |
|------|------|------|
| `gps` | 有静态记录与 handler，但无注册点 → 控制台不可用 | 不注册；敲入得到标准未知命令提示 |
| `sleep <name>` | 同上（挂起线程） | 不注册 |
| `wakeup <name>` | 同上（唤醒线程） | 不注册 |

### 5.3 移植扩展命令

| 命令 | 说明 |
|------|------|
| `help [command]` | 列出全部命令；带参数显示帮助/用法/privileged 标记（原版无此命令） |
| `clear` | 清空日志环（原版无此命令） |
| `vehicle` / `vehicle list` / `vehicle <name>` | 无参数：打开车辆选择窗口（搜索/筛选/静态预览/三页详情/换车）；`list`：保留文本列表并标记当前车辆；`<name>`：按 SII 主干名/路径换取当前车辆（保留位姿）。ETS2 客车条目可写 `ets2:<stem>`、`ets2:/def/vehicle/bus_desktop/x.sii` 或裸 `<stem>`（同名时 Bus Driver 的 `vehicle/driveable` 优先），由 `Ets2CoachDriveRig` 组装而非 `VehicleLoader`。由 `IVehicleConsoleHost` 提供；**无宿主时打印 `vehicle: no active vehicle host`；有宿主但窗口服务不可用时打印原因并提示 `vehicle list`，不会静默退回文本列表** |
| `unstuck` | 把当前车辆抬高 2.5 m、清零速度并只保留 yaw（摆正），输出新位置。由 `IVehicleConsoleHost` 提供；**没有宿主时退回场景树中第一个 `VehicleController`**（`Ets2CoachDriveTest`、`VehicleLoadTest`、`WheelPhysicsTest` 等只驾驶、未注册宿主的开发场景），树里也没有车辆时才打印 `unstuck: no active vehicle host` |
| `route [list\|<mission>]` | 无参数/`list`：列出 `def/route/*.sii` 的全部任务 id 并标记当前线路；`<mission>`：**运行中加载另一条线路**（`RouteDriveTest` 重新装配 `RouteDefinition` 并重载场景：新线路、地图流加载、任务车辆、任务会话/评分全部重建，出生点与分数重置）。由 `IRouteConsoleHost` 提供；**无宿主时打印 `route: no active route host`** |

> `vehicle`/`unstuck`/`route` 由 `src/console/hosts/**` 注册；无 provider 时不会崩溃，只输出提示。
>
> 无参数 `vehicle` 的窗口打开服务位于 `src/ui/VehicleSelect/VehicleSelectionService.cs`，命令层只依赖 `src/console/hosts/VehicleSelectionLauncher.cs` 的 `IVehicleSelectionLauncher`（可注入假服务，无窗口环境下可测）。窗口打开期间 `ConsoleModalLock` 让反引号/暂停菜单让出输入，窗口自己保存并恢复暂停、鼠标与焦点；关闭后控制台保持收起。

### 5.4 cvar、分词与派发语义

- **cvar 直接输入**：`name` 打印 `"name" is:"value"`；`name value` 赋值（只取第 2 个 token，多余忽略）。`uset` 额外可新建变量。`$name`/`${name}` 仅在派发器（非 cvar 回退路径）展开。
- **未知命令**：`[cmd] '<name>' - unknown command`。
- **privileged**：绑定触发（`ConsoleSource.Binding`）默认非特权；`bind_cmd ... 1` 或控制台直接输入为特权。特权命令被非特权来源调用时打印 `[cmd] '<name>' - privileged command`。
- **60 个静态 cvar**：默认值与 flags 完全按原版 `.data` 表（`g_console`/`g_minicon` 默认 `0`；`g_console` 的导出包默认在 Godot 层启动时改置 `1` 并自动打开，不改 core 默认。57 个写入 `config.cfg`、`sys_info` 只读、`p_profile_draws`/`fx_flat_factor` 内部）。`config.cfg` 中的未知变量加载为动态 cvar 并在下次保存时保留（兼容新旧版本配置）。

---

## 6. 扩展指南

### 6.1 运行时注册单条命令

```csharp
using BusDriver.Core.Terminal;

// 在任意场景/自动加载中：
DebugConsole.Instance.RegisterCommand(
    "tport",                                   // 命令名（大小写敏感，重名先注册者胜）
    ctx => {                                   // 处理器：-2 = 已处理，-3 = 失败
        if (ctx.Argc < 2) {
            ctx.Session.Log.Add("usage: tport <x> <y> <z>");
            return -3;
        }
        ctx.Session.Log.Add($"[dev] teleport to {ctx.Arg(1)},{ctx.Arg(2)},{ctx.Arg(3)}");
        return -2;
    },
    help: "Teleport the player (dev extension)",
    usage: "tport <x> <y> <z>",
    privileged: true);                         // 仅控制台/带 privileged 的绑定可执行
```

### 6.2 模块批量注册

```csharp
using BusDriver.Core.Terminal;

public sealed class MyDebugCommands : IConsoleCommandModule {
    public void Register(ConsoleSession session) {
        session.Commands.Register(new ConsoleCommandDefinition("spawn_bus", ctx => {
            // ctx.Session.Host / ctx.Session.Windows / ctx.Session.Cvars 均可访问
            ctx.Session.Log.Add("[dev] spawn_bus: using scene provider...");
            return -2;
        }) { Help = "Spawn a bus at the camera", Usage = "spawn_bus [model]", PortExtension = true });
    }
}

// 注册：
DebugConsole.Instance.RegisterModule(new MyDebugCommands());
```

`IConsoleCommandModule` 是核心层接口，因此模块也可以直接在无头测试里 `session.Register(module)`，不需要 Godot。

### 6.3 车辆/世界/路由 provider（`IVehicleConsoleHost` / `IWorldConsoleHost` / `IRouteConsoleHost`）

- `src/console/hosts/VehicleConsoleHost.cs` 定义两个接口（命名空间 `BusDriver.ConsoleHosts`）：
  - `IVehicleConsoleHost`：`CurrentVehicle`（显示名）、`CurrentVehiclePath`（SII 路径或 `ets2:` 条目，可选默认空）、`ListVehicles()`（`vehicle/driveable/*.sii`，挂载 ETS2 时还有 `ets2:def/vehicle/bus_desktop/*.sii`）、`SwitchVehicle(string, out string)`、`Unstuck(out string)` 与可选的 `SelectionContext`（场景显式动力覆盖/路线或地图提示）—— 供 `vehicle`/`unstuck` 与选择窗口使用；
  - `IWorldConsoleHost`：`GetWorldStats()`、`ApplySun(int, out string)`、`ApplySky(int, out string)`、`DumpBusStops()`、`FindStop(string)` —— 供 `g_info`/`g_set_sun`/`g_set_sky`/`g_bus_stop_dump`/`g_find_stop` 使用。
- `src/console/hosts/RouteConsoleHost.cs` 定义 `IRouteConsoleHost`：`CurrentRoute`（当前线路 id）、`ListRoutes()`（`def/route/*.sii` 的任务 id）、`LoadRoute(string, out string)` —— 供 `route` 使用。换线要重建线路数据/地图流加载/任务车辆/会话，因此**由场景决定换线策略**：`RouteDriveTest` 用新任务 id 重载自身场景（新出生点与新分数），失败时保持当前线路。
- 场景在 `_Ready` 中用 `DebugConsole.Instance.RegisterVehicleHost(...)` / `RegisterWorldHost(...)` / `RegisterRouteHost(...)` 注册，在 `_ExitTree` 中对应 `Unregister*`（注册同时写入 `ConsoleHostRegistry`，命令层与宿主适配器共用）。
- 未注册时相关命令打印明确提示（`vehicle: no active vehicle host`、`g_info: no world provider`、`route: no active route host` 等），不影响其它命令。
- 命令处理器只依赖接口，因此车辆/世界/线路实现（`MapDriveTest`、`RouteDriveTest` 或未来的玩法层）可替换而不改核心。
- **`edit` 的全局入口**：编辑器状态属于编辑器场景，而控制台是自动加载（全局）的；没有编辑器场景时 `edit` 先询问核心接口 `IMapEditorLauncher`（`MapEditorLauncherBridge`），由 `src/console/hosts/MapEditorSceneLauncher.cs` 实现——用 `SceneTree.ChangeSceneToFile` 切到 `scenes/dev/MapEditorTest.tscn`，地图参数经 `MapEditorController.PendingMapArgument` 跨场景传递（`OpenDefaultMap` 消费后优先于 `BUSDRIVER_EDITOR_MAP`），切换前用 `MapEditorController.TryResolveMap` 校验参数（打错地图名返回 -3 且不切场景）。已在编辑器场景内时启动器拒绝（返回 false + 空消息），保留原有 no-host 文本，避免自检/无宿主路径重载场景。

```csharp
// 场景内实现 + 注册示例
public partial class MyDrivableScene : Node3D, IVehicleConsoleHost {
    public string CurrentVehicle => _vehicleName;
    public string CurrentVehiclePath => _vehiclePath;

    public IReadOnlyList<string> ListVehicles() {
        // Bus Driver 的 vehicle/driveable/*.sii，挂载 ETS2 后再加上 ets2:def/vehicle/bus_desktop/*.sii
        // （RouteDriveTestScene / MapDriveTestScene 就是这么做的；纯 Bus Driver 场景只需前者）。
        return VehicleSiiLibrary.ListDriveableSii();
    }
    public bool SwitchVehicle(string argument, out string message) { /* 换车；失败时保留旧车 */ }
    public bool Unstuck(out string message) { /* 抬高/清零速度/保留 yaw */ }

    public override void _Ready()   => DebugConsole.Instance?.RegisterVehicleHost(this);
    public override void _ExitTree() => DebugConsole.Instance?.UnregisterVehicleHost(this);
}
```

### 6.4 约定

- 处理器返回 `-2`（成功）或 `-3`（失败/用法错误），与 `IConsoleHost` 及核心测试口径一致。
- 输出一律写 `ctx.Session.Log.Add(...)`；错误加 `ConsoleLineType.Error`。
- 若处理器会改变持久化 cvar，调用 `ctx.Session.MarkDirty()`（`uset` 已内置），退出/`SaveAll()` 时落盘。
- 新增命令优先用 `PortExtension = true` + `Help/Usage`，`help` 命令会显示它们。

---

## 7. 文件、路径与格式

`/home` 映射到用户数据目录（默认 `%USERPROFILE%\Documents\Bus Driver`，可用 `BUSDRIVER_CONSOLE_HOME` 覆盖）：

| 原版路径 | 移植路径 | 内容 |
|----------|----------|------|
| `/home/config.cfg` | `<home>/config.cfg` | cvar 持久化，启动时读取 |
| `/home/.history.sii` | `<home>/.history.sii` | 控制台历史（25 条） |
| `/autoexec.cfg`（先 `/home/autoexec.cfg`） | `<home>/autoexec.cfg` → 游戏根 `autoexec.cfg` | 启动时自动执行的命令脚本 |
| `/home/controls.def` | `<home>/controls.def` | 用户按键绑定（trigger 名 → 控制台命令 / Godot 输入动作） |
| `/home/screenshot/bus_%05u.png` | `<home>/screenshot/bus_%05d.png` | `screenshot` 输出（1–99999 递增） |

### 7.1 `config.cfg`

```
# prism3d variable config data

uset g_minicon "0"
uset g_console "1"
uset r_gamma "1.0"
...
```

- 头部注释 + 每行 `uset <name> "<value>"`；只写可保存（flags `0x1`）与动态 cvar。
- 加载时跳过 `#` 注释/空行，未知名字建为动态 cvar 保留；写入采用临时文件 + `.bak` 备份的原子替换。

### 7.2 `.history.sii`

```
SiiNunit
{
ui::history_storage : _nameless.0000.0000 {
 item: 2
 item[0]: "edit bus1"
 item[1]: "quit"
}

}
```

- 25 条上限、丢最旧、**不去重**（与原版一致）；退出/`SaveAll()` 时写盘。

### 7.3 `autoexec.cfg`

- 纯命令脚本，语法同 `exec`：`#` 注释、一行一条命令、可嵌套 `exec`。
- 启动时在 `config.cfg` 之后、面板创建之前执行（因此 `uset g_console 1` 可决定是否建面板）。

### 7.4 `controls.def`

```
# prism3d user bindings (port subset)
def commands {
 def grave { command:"ui t console:system_02" privileged:1 }
}
def impulses {
}
```

- `bind_cmd <trigger> <command> [privileged]` 写 `command:"..."`；`bind_imp <trigger> <impulse>` 写 `impulse:"..."`。
- 与原版 `def <trigger> { command:"..." privileged:1 }` 语法兼容。
- **trigger 名适配**：原版使用 DirectInput 触发器名（`grave`、`w`、`up`…）；移植按 `OS.GetKeycodeString(Key)` 与少量别名（`grave`=`、`esc`=Escape）匹配。impulse 侧只接受已知 Godot 输入动作/移植冲量名（见 `ConsoleUserBindings.KnownImpulses`），未知名字报错。

---

## 8. 测试

### 8.1 核心层（无 Godot）

```powershell
dotnet run --project tools/BusDriver.Smoke -- --console-tests
```

覆盖分词器/引号/变量展开、命令注册先到先得、echo/未知命令、cvar 回退、`uset` 新建、只读拒绝、privileged、config 往返、历史容量/召回/文件往返、`exec` 嵌套与注释、Tab 补全、`ui` 窗口状态机、扩展模块、`bind_*`。

### 8.2 无头自检场景

```powershell
$env:BUSDRIVER_CONSOLE_SELFTEST = '1'
$env:BUSDRIVER_CONSOLE_HOME = "$env:TEMP\busdriver-console-selftest"
& 'D:\Application\Godot_v4.8-beta1_mono_win64\Godot_v4.8-beta1_mono_win64_console.exe' `
  --path . --headless --fixed-fps 60 scenes/dev/DebugConsoleTest.tscn
```

预期：逐项 `[ok] ...`，最后 `DebugConsoleTest PASS`，退出码 0（失败输出 `FAIL` 并退出 1）。实际输出 28 条断言，覆盖以下 18 组：

1. `DebugConsole` 自动加载单例存在、`Session` 非空；
2. `g_console` 默认 `0`（若设 `BUSDRIVER_CONSOLE` 则记录覆盖值）；独立新 session 的 `g_console`/`g_minicon` 默认均为 `0`；
3. `g_console=0` 时 `Toggle()` 不打开且日志含 `[ui] (t) console:system_02 could not be created/found`（若门控已被环境覆盖或开发场景默认开启则跳过并记录）；
4. 通过 `Cvars.SetString("g_console","1")` 使能门控（不弄脏 config）、窗口登记、`Toggle()` → `IsOpen=true`；
5. 打开时 `InputLocked=true`；
6. `Execute("echo hello")` 后日志含 `hello`；
7. `Execute("nosuchcmd")` → `[cmd] 'nosuchcmd' - unknown command`；
8. 独立 session：`uset testcvar 7` + 裸 `testcvar` → `"testcvar" is:"7"`；
9. 独立 session：`exec` 临时脚本（含 `# comment` + `echo nested`）；
10. 历史 add 30 条 → 容量 25（丢最旧）；
11. 历史 `TryPrevious`/`TryNext` 边界召回；
12. Tab 补全唯一候选/多候选公共前缀（`ech`→`echo`，`g_`→12 个候选）；
13. `RegisterCommand("testext", ...)` 运行时扩展可执行并写日志；
14. `vehicle` 无宿主时输出 `vehicle: no active vehicle host`（有宿主时接受列表输出）；
15. `route` 无宿主时输出 `route: no active route host`（有宿主时 `route list` 列出任务、`route <mission>` 切线路）；
16. `edit` 无编辑器宿主时委托全局 `IMapEditorLauncher`：假启动器接受时返回 -2 并写消息；假启动器返回失败消息时返回 -3；启动器拒绝（空消息）时逐字回退 `edit: not implemented in this port`；
17. `g_minicon=1` 且控制台关闭时 `MiniBarVisible=true`；`Close()` → `IsOpen=false` 且 `InputLocked=false`；
18. 独立 session 的 `config.cfg` + `.history.sii` 保存在临时目录并可重新加载（`g_console=1`/`testcvar=7`/25 条历史保留）。

`g_minicon`/minibar 通过公开的 `DebugConsole.MiniBarVisible` 断言；该 API 缺失时打印说明并跳过（不判失败）。

### 8.3 可视截图（非无头）

```powershell
$env:BUSDRIVER_CONSOLE = '1'
$env:BUSDRIVER_CONSOLE_OPEN = '1'
$env:BUSDRIVER_CONSOLE_HOME = "$env:TEMP\busdriver-console-capture"
$env:BUSDRIVER_CONSOLE_CAPTURE = 'D:\Code\Godot\bus-driver\recon\console-port.png'
$env:BUSDRIVER_CONSOLE_CAPTURE_FRAMES = '30'
& 'D:\Application\Godot_v4.8-beta1_mono_win64\Godot_v4.8-beta1_mono_win64_console.exe' `
  --path . --fixed-fps 60 scenes/dev/DebugConsoleTest.tscn
```

场景在 `_Ready` 中（`BUSDRIVER_CONSOLE_OPEN=1` 时）调用 `DebugConsole.Open()`，第 30 帧（`BUSDRIVER_CONSOLE_CAPTURE_FRAMES`）调用 `GetViewport().GetTexture().GetImage().SavePng(path)`，打印路径与尺寸后退出 0。**headless 不渲染**，必须去掉 `--headless`。注意 `BUSDRIVER_CONSOLE=1` 用于避免开发场景默认开启被 `BUSDRIVER_CONSOLE=0` 意外关闭；数据目录同样建议指向临时目录。

---

## 9. 已知限制与偏差

1. **`map` / `preview` / `g_path` 未实现**：注册为无操作并打印 `... : not implemented in this port`；`edit` 仅在编辑器场景注册宿主后转发（无宿主时保持原版提示），见 `docs/map-editor-impl.md`。
2. **`set` / `s_info` 保持空 stub**、`gps`/`sleep`/`wakeup` 不注册 —— 与原版本构建一致，不臆造行为。
3. **`g_sel_dist` / `g_sel_type` / `g_item_count` 未实现**（原版世界选择工具依赖编辑器内部对象），打印未实现提示。
4. **`bind_imp`/`imp_alias` 为适配语义**：原版编号式 impulse 表改为命名/输入层映射；`unbind_imp` 同理。
5. **`mm_*` 为近似实现**：输出 Godot/OS 统计而非 Prism 内存服务器块表；`mm_defrag`/`mm_check` 为 best-effort（`GC.Collect`/资源缓存整理）。
6. **命令队列语义差异**：原版 `quit`/`map`/`screenshot` 等 11 条引擎命令入消息队列 1，在帧末派发；移植在主线程立即执行（效果等价，时序细节不同）。
7. **`ui i`/`ui r`（现场创建/移除窗口）不支持**：移植只预注册 `console:system_02`、`minicon:system_03`；`ui_script` 建窗路径不存在。
8. **无鼠标滚轮日志滚动**（原版本就没有）；**日志配色为移植扩展**：原版仅按 type 加前缀（type1 空、type3 `\r`）无配色，移植对 normal/echo/error 使用不同颜色（视觉偏差，可用主题覆盖）。
9. **位图字体回退**：`default.font` 位图字体缺失/无法解析时回退 Godot 默认字体，行高与字宽比例与原版不同。
10. **历史写盘时机**：原版保存点未取证（推断退出时）；移植在退出/`SaveAll()` 时写，异常退出可能丢失最近历史。
11. **`g_minicon` 依赖 `g_console=1`**：与原件一致，`g_console=0` 时 minibar 不显示。
12. **暂停**：打开控制台只锁输入，不暂停游戏逻辑（原版是否暂停未取证，见 recon §10.2 unknown-6）；`pause` 命令本身可暂停 `SceneTree`。
13. **截图目录/上限**：原版 `/home/screenshot/` + 数量上限文案仅在 exe 中见到字符串；移植写入 `<home>/screenshot/bus_%05d.png`，上限 99999。
14. **开发场景默认开启 `g_console`**：`res://scenes/dev/**` 场景为调试方便默认在内存中置 `g_console=1`（不改 `config.cfg`）；`BUSDRIVER_CONSOLE=0` 可关闭。真实场景保持原版默认 0。
15. **控制台打开时命令绑定不派发**：`controls.def` 的 `bind_cmd` 绑定只在控制台关闭时由 `_Input` 处理，避免与输入行按键冲突。
16. **`g_console` 运行期归零关闭控制台**：原版窗口对象创建后即使 cvar 归零仍可 toggle；移植为便利在 cvar 改回 0 时主动关闭。
17. **`imp_alias` 只登记别名**：别名表为进程内（不落盘），重启后需重新 `imp_alias`（原版冲量编号表为引擎内建）。
