# 项目配置覆盖层（`config/`）

本目录是**纯增量**配置：`GameDataMount` 把它作为**最低优先级** VFS 层挂载（base 游戏数据与 `mods/` 优先），
通过 `GamePaths.Vfs` 以游戏相对路径读取。它不会修改 `base/`，也不影响原版 exe 的逻辑。

## 动力系统配置（纯电 / 混动）

- **`powertrain/profiles.json`**：按车辆绑定动力 profile。车辆可以是纯电
  （`battery_electric`）或并联混动（`parallel_hybrid`），参数全部为 SI 单位
  （s、m/s、rad/s、N·m、kW、kWh、°C；SOC 为 0–1 比例；扭矩默认指电机轴）。
  - 绑定键（优先级从高到低）：`vehicle_path`（如 `vehicle/driveable/bydbus1.sii`）→
    `vehicle_unit`（如 `vehicle.bydbus1`）→ `vehicle_stem`（如 `bydbus1`）。
  - 未列出的车辆保持**原版柴油链**；同一 id/绑定键重复是配置错误。
  - 省略的字段保留核心模型标定默认值；`display_name` 会替换自动追加的 `[BEV]`/`[HYBRID]` 名称。
  - 允许 `//` 注释与尾逗号（`System.Text.Json` 宽松模式）。
- **`powertrain/drive_programs/<id>.json`**：可选的 **VVVF 牵引程序**（TP1–TP7）：任意长度阶段表、
  独立牵引/滑行/回收分支、入口区间、迟滞/Guard/最小驻留、唯一优先级、固定/曲线/分段/同步载波与
  失锁回退。schema v2 增加显式调度轴（`electrical_hz_abs` / `vehicle_speed_kph_abs`）、阶段独立调制
  （异步 PWM / 同步多脉冲 / 参考折角 / SixStep 单脉冲）、局部曲线、`step|slew|phase_boundary` 跳变
  策略和窄窗口重分派。由 `profiles.json` 的 `motor.induction.drive_program` 按车辆引用；空/省略 =
  旧固定载波路径。配置在加载/重建车辆时经 `GamePaths.Vfs` 重新读取，**改 JSON 不需要重编译 C#**；
  非法/不支持的程序会报告 `InvalidFallback` 并继续旧路径（不会假装 `Loaded`）。
  - 旧演示：`dev_im_program_a`（6 阶段，牵引 3 段）/ `dev_im_program_b`（7 阶段，牵引 4 段）。
  - 参考程序 A：`reference_multisync_fold`（异步 300 Hz → 同步 21/15/9/5/3 → 参考折角 → 单脉冲/方波；
    阈值与折角为**开发假设**，非 ONIX 原厂标定）。
  - 参考程序 B：`reference_async_curve_onepulse`（按纵向地速调度；0–3.3 km/h 400 Hz、3.3–3.5
    400→500 Hz、3.5–27.5 固定 500 Hz、27.5–27.8 175→388 Hz、27.8–33 388→350 Hz、33–44 同步 5
    脉冲、44+ 单脉冲；段内线性插值来自**开发假设**，27.5 km/h 是有意跳变；160 km/h 只是截图范围，
    不解除车辆限速）。制动分支使用独立 0–3.3 Off（仅 Actuator）/ 500 / 175→388 / 388→350 / sync5 /
    single 表；`ref_b_coast` 的逆变器声增益为 0。
  - 视频参照 A：`reference_video_a`（与折角实验分离；14.5/20/30/50/105 Hz 为开发映射，不含折角；
    `ref_va_*` 走 `reference_pwm_line`，`ref_va_coast` 断流）。视频参照 B 的 `ref_b_*` 走
    `reference_pwm_actuator`（PWM 线电压 + 独立 Actuator 层）。两者是模拟器声的工程拟合，不是厂商采样。
  - 运行时用 `BUSDRIVER_DRIVE_PROGRAM=<id>` 切换、`=legacy` 关闭；各自绑定独立低频 profile
    （`bydbus4-vvvf-ref-a` / `bydbus5-vvvf-ref-b`）。设计与验证见 `docs/vvvf-modulation-development-plan.md`、
    `docs/vvvf-traction-program.md`。
- **`vehicle/driveable/*.sii`**：可选的增量车辆定义。`bydbus2.sii` 用标准 SII
  （`driveable_vehicle_data` + `engine_data` + `transmission_data`）复用 bydbus 车身，提供
  混动发动机与 6 挡 AMT。

## 变速系统配置（物理 AT / AMT / DCT / CVT / 单速）

- **`transmission/catalog.json`**（schema 1）：物理变速箱定义 + 车辆绑定 + 动力类型默认。
  - `kind`：`planetary_at`（默认柴油 CR-CR 4AT）、`amt`（P2 混动）、`dct`、`cvt`、`single_speed`（BEV）；
    `legacy_discrete` 仅迁移回退，不允许写进 catalog。
  - `definitions`：齿数/行星连接/摩擦元件/各挡接合矩阵/变矩器、AMT 挡比与同步器/PID、DCT 奇偶轴与预选、
    CVT 速比范围/夹紧容量/目标转速图、单速减速比；`final_drive.source=catalog|from_sii` 明确主减来源。
  - `bindings`：`vehicle_path` > `vehicle_unit` > `vehicle_stem`；重复绑定/缺失定义/非法组合（如 BEV+AT）
    在加载时报错，不静默接受。
  - `defaults`：`diesel → generic_bus_at`、`parallel_hybrid → p2_bus_amt`、`battery_electric → bev_single_speed`
    （未绑定车辆按动力类型取默认）。
- 运行时调试覆盖：`BUSDRIVER_TRANSMISSION=at|amt|dct|cvt|single_speed`（选择该类型 catalog 定义，仍校验
  动力类型兼容性；未知值大声报错）。
- 由 `src/vehicle/TransmissionCatalogLoader.cs` 经 `GamePaths.Vfs` 读取；解析失败/非法定义 → 明确报错并回退
  legacy 机械链（不静默换柴油）。实现、验收与限制见 [`../docs/transmission-impl.md`](../docs/transmission-impl.md)。

### 当前已配置的车辆

| 车辆 SII | 目录 profile | 动力 | 说明 |
|---|---|---|---|
| `vehicle/driveable/bydbus1.sii` | `bydbus1-bev` | 纯电 | 350 kWh / 250 kW 中央电机、固定 6.2 减速比；原 SII 的 engine/transmission 在装配时被移除 |
| `vehicle/driveable/bydbus2.sii`（本项目增量文件） | `bydbus2-hybrid` | 并联混动 | 120 kWh / 160 kW 电机 + SII 小排量发动机（legacy 标定约 1610 Nm）+ 6 挡 AMT，C0 1200 Nm |
| `vehicle/driveable/bydbus3.sii`（本项目增量文件） | `bydbus3-vvvf` | 纯电（VVVF） | 复用 bydbus 车身；`drive_model=im_vvvf` 平均 V/f 异步电机 + `audio_model=vvvf` 声音后端 + `drive_program=dev_im_program_a` 牵引程序，参数见 profile 的 `motor.induction` |
| `vehicle/driveable/bydbus4.sii`（本项目增量文件） | `bydbus4-vvvf-ref-a` | 纯电（VVVF 参考 A） | 独立低频电机（基频 85 Hz、载波 150–1000 Hz）+ `reference_multisync_fold`；用于多级同步/折角/单脉冲演示 |
| `vehicle/driveable/bydbus5.sii`（本项目增量文件） | `bydbus5-vvvf-ref-b` | 纯电（VVVF 参考 B） | 独立低频电机 + `reference_async_curve_onepulse`；按地速调度，用于 B 曲线/窄窗口/同步 5/单脉冲演示 |
| `vehicle/driveable/xmq6127amt.sii`（本项目增量） | `transmission/catalog.json` 的 `vehicle_path` 绑定 → `xmq6127_amt` | 柴油 AMT | XMQ61271 车身/发动机/5 挡齿比（6.90/4.13/2.45/1.49/1.00、主减 5.2 来自 SII）+ 物理 AMT（C1/同步器/dog） |
| `vehicle/driveable/xmq6127dct.sii`（本项目增量） | → `xmq6127_dct` | 柴油 DCT | XMQ61271 齿比拆到奇/偶输入轴（奇 6.90/2.45/1.00、偶 4.13/1.49、倒挡 5.89）+ 物理 DCT（预选/交接） |
| `vehicle/driveable/xmq6127cvt.sii`（本项目增量） | → `xmq6127_cvt` | 柴油 CVT | XMQ61271 车身/发动机 + 开发标定机械 CVT（连续速比/带滑/热） |
| `vehicle/driveable/xmq6127mt.sii`（本项目增量） | → `xmq6127_mt` | 柴油 MT | XMQ61271 齿比 + 物理手动挡：离合踏板控制 C1、必须踩离合才接受换挡、同步器/dog 啮合 |
| 其他车辆 | 无绑定 | 原版柴油 | 读取路径、标定与原逻辑一致 |

### 选择车辆

- 调试控制台：`vehicle list` 会列出 `config/vehicle/driveable/` 里的车辆；`vehicle bydbus1` /
  `vehicle bydbus2` / `vehicle bydbus3` / `vehicle bydbus4` / `vehicle bydbus5` 直接切换
  （bydbus1=generic 纯电、bydbus2=混动、bydbus3=VVVF 电驱+声音、bydbus4/5=参考程序 A/B）。
- 开发场景 `MapDriveTest` / `RouteDriveTest` 通过任务/控制台选择车辆时自动按目录绑定。
- 环境变量 `BUSDRIVER_POWERTRAIN=diesel|bev|hybrid` 可强制覆盖目录绑定（仅调试用；显式传入的
  profile 优先级最高）；声音后端可单独用 `BUSDRIVER_AUDIO_MODEL=generic|vvvf` 强制切换（A/B）；
  VVVF 牵引程序用 `BUSDRIVER_DRIVE_PROGRAM=<id>|legacy` 切换/关闭（程序 A/B 对比）。

### 失败行为

- 目录文件缺失：打印一行日志，车辆继续柴油链（与以前完全一致）。
- JSON/SII 非法或 profile 校验失败：打印带 `catalog '<source>': profile '<id>': ...` 的错误，
  该车辆不绑定（回退柴油，但错误显式可见）；若目录有效但运行时 preset 校验失败，加载直接失败，
  绝不静默生成柴油车。

### 注意（SII 语法兼容）

旧版 SII 扫描器用「unit body 花括号前最后一个 `:`」推导类名，**unit 之间的注释会被拼进类名**。
增量 SII 的说明文字必须写在第一个 unit body 内部（行首 `#`），不要写在 `SiiNunit {` 与第一个
unit 之间或两个 unit 之间。`powertrain/profiles.json` 不受此限制（JSON 解析器允许注释）。

实现与完整契约见 `docs/electrified-powertrain-impl.md` §5.8。

## VVVF 声学模型（VA1–VA4）

`config/audio/vvvf.json` 全局 `acoustic_model=legacy_spectral`，由每个 stage map 的 `backend` 选择：
`ref_va_*` 显式走 `reference_pwm_line`（视频 A）、`ref_b_*` 显式走 `reference_pwm_actuator`（视频 B）；
`ref_a_*` 默认继承全局 `legacy_spectral`（避免实验力模型在主线程占用过多预算），显式切换全局
`acoustic_model=force_response_v1` 时按前缀命中进入实验力模型。force 链是“三相图案→复数电流/磁场→电磁力→结构响应”，旧
dev/legacy/bydbus3 仍走 `legacy_spectral`。参考 R/L、结构模态、`field_scale`/`force_gain` 是工程参考参数，
不是厂家标定。当前实现按实际三相段提取正/反序，使用 winding bank（p·{1,5,7}）空间阶次、共同磁链基值、
撤励磁门控、时间戳相位时钟与复数合并/结构裁剪；异步用实际 `fc/fe` 的采样三相比较器网格。视频参照
PWM 层另有 `pwm_line` 参数（增益、滤波、过采样、Actuator 音高）。验证命令
`--vvvf-acoustic-force-tests`（80 checks，含 PWM/连续相位），完整程序旧/新对照
`--vvvf-acoustic-compare`，产物见 `artifacts/vvvf-acoustic/` 与 `artifacts/vvvf-video-reference-fix/`。
