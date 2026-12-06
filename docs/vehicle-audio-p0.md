# 车辆声音系统 P0 实施记录

> 日期：2026-10-25。范围：`docs/vehicle_audio_system_design.md` 的 P0（可用的柴油车辆声音闭环）。
> 本文记录**已实现接口、运行方法与本轮实际验证结果**；设计取舍与阶段划分仍以设计文档为准。
> 本轮未做：电驱/混动/发动机启停声音、AI 交通声音、轮胎/风噪/制动气路、空间遮挡与多普勒调校、
> 车内传递滤波、声纹拟合、真实声卡下的延迟/CPU 基准。这些接口在文中标注为后续阶段。

## 1. 本轮交付概览

| P0 要求 | 实现 | 状态 |
|---|---|---|
| 从物理步末采集真实 RPM、扭矩/负载、挡位、速度、车门、喇叭 | `VehicleController.PhysicsStepCompleted` 步末只读通知 + `PlayerVehicleAudioSource` 快照/事件 | 已实现 |
| 模块化音频控制器 | `VehicleAudioController`（状态机 + 播放层）、`AudioWorld`（场景服务）、`EngineAudioModel`（纯 C# 声学模型）、`AudioAssetCache`（VFS 素材） | 已实现 |
| VFS 配置/素材加载、共享缓存、基础混音 | `VehicleAudioProfile` / `VehicleAudioProfileJson` / `AudioAssetCache`；`Vehicles` 总线 → Master | 已实现 |
| 柴油发动机怠速、转速、负载分层 | 4 层采样（idle / combustion_low / combustion_high / mechanical_tick），RPM 决定覆盖与音高、燃烧负载调制燃烧层 | 已实现 |
| 车门与持续喇叭声音 | 门状态转换事件 → 一次性采样；喇叭按住态 → 循环 + 淡出 | 已实现 |
| 平滑过渡、缺失素材降级 | 层增益/音高/喇叭包络一阶平滑；缺素材只静音对应声部并记录降级原因，不崩溃 | 已实现 |
| 最小 AudioStreamGenerator 探针与调试信息 | `GeneratorProbe`（容量/水位/Skips/欠载/消费诊断）+ 控制器/世界调试报告 + HUD 一行 | 已实现 |
| 暂停、重生、场景销毁、声部上限、无声音残留 | `ProcessMode.Always` 暂停淡停；传送/世界纪元 discontinuity；`_ExitTree` 停播+释放声部+退订；`AudioWorld.MaxActiveVoices`（默认 24） | 已实现 |

## 2. 架构与文件

```text
src/core/audio/                      # 纯 C#，禁止 using Godot（无头烟雾测试也编译）
  VehicleAudioContracts.cs           # 输入契约：AudioValue/来源、AudioEntityKey、Engine/VehicleAudioFrame、
                                     #   事件与有界队列、声学派生量（燃烧负载/反拖/排气制动/轴功率）
  VehicleAudioProfile.cs             # 编译后配置类型、加载结果/状态、Profile 加载 API、发动机模型/合成器 API
  EngineAudioModel.cs                # RPM 分层覆盖 + 音高映射 + 燃烧负载调制 + 平滑/余量归一化
  EngineFallbackSynth.cs             # 缺素材时的通用合成引擎声（同时是 Generator DSP 源，generic）
  VehicleAudioProfileJsonParser.cs   # profile.json 解析/严格校验/编译（schema 见 XML 文档）
  VehicleAudioProfileLoader.cs       # VFS audio/vehicles/<id>/profile.json → 内置默认回退，永不抛
  DefaultDieselProfileFactory.cs     # 内置默认柴油配置（7 个采样、4 个引擎层）
  SiiVehicleAudioProfileBuilder.cs   # SII sound_group_data → CompiledVehicleAudioProfile（纯 C#）

src/core/fs/
  SiiSoundGroupResolver.cs           # def/vehicle/sound/*.sii 跨文件声组索引（sdata_ext）

src/audio/                           # Godot 4.8 播放/混音层
  AudioWorld.cs                      # 场景服务：Vehicles 总线、声部租约、控制器注册、纪元、诊断
  AudioAssetCache.cs                 # VFS Ogg/WAV → 共享不可变 AudioStream，负缓存
  GeneratorProbe.cs / GeneratorProbeMetrics.cs   # AudioStreamGenerator 运行探针
  EngineGeneratorVoice.cs            # 通用合成引擎声的生成器播放声部
  AudioSmoothing.cs / AudioVoiceTicket.cs

src/vehicle/audio/
  PlayerVehicleAudioSource.cs        # 步末只读快照 + 有序事件（门/挡/喇叭/discontinuity）
  VehicleAudioController.cs          # 一辆车的播放组合器：profile、引擎层、门、喇叭、暂停/销毁
  SiiVehicleSoundProfileBuilder.cs   # SII 单元（SoundGroupData）→ 纯数据 sound definition

src/vehicle/physics/VehicleController.cs   # 仅新增只读步末通知与步序号（不改物理求解）
src/vehicle/VehicleLoader.cs               # SII 车辆装配完成后挂接音频（失败不影响加载）
src/vehicle/physics/dev/VehicleDebugHud.cs # 新增一行音频状态
scenes/dev/VehicleAudioTest.tscn           # 无头音频验收 + 播放探针
src/vehicle/audio/dev/VehicleAudioTestScene.cs
```

数据流：物理步末 → `PlayerVehicleAudioSource` 快照/事件 → `EngineAudioModel`（频率/增益/音高）→
`VehicleAudioController` 映射到 `AudioStreamPlayer3D`（采样层 / 门 / 喇叭）与可选 `EngineGeneratorVoice`
→ `Vehicles` 总线 → Master。声音层不写回任何物理/设备状态。

## 3. 输入契约与采集时序

- `VehicleController` 每物理步在 `UpdateTelemetry()` 之后、清边沿命令之前触发
  `event Action<VehicleController> PhysicsStepCompleted`，并发布单调递增的 `PhysicsStepSequence`。
  订阅者只能读，不得修改车辆或输入。
- 快照字段全部携带来源标签（`Simulated`/`Derived`/`Unavailable`），避免“未知当 0”：
  `Engine.Rpm/DriveTorque/GovernorTorque/OutputTorque/DragTorque/ExhaustBrakeTorque`（Simulated）、
  `AvailableTorque`（Derived = `EnginePreset.GetTorqueAtRpm`）、挡位/传动比/换挡、纵向速度/加速度、
  有效油门（含门联锁削减）、制动踏板、门状态/开度、喇叭保持态。
- 声学派生量（`EngineAudioDerivation`）：`Tcomb=max(0, Drive+Governor)`、
  `Lcomb=Tcomb/max(Tavailable,ε)`、`Loverrun=max(0,-Output)/TdragRef`、`Lexhaust=ExhaustBrake/TexRef`、
  `Pshaft=Output·2π·Rpm/60`。下坡反拖只增加反拖量，不增加燃烧层（不使用 `|扭矩|`）。
- 事件：`DoorOpening/DoorClosing`（服务门进入开/关运动；联锁拒绝不产生）、`GearChanged`、
  `HornStart/HornEnd`、`Discontinuity`。喇叭持续声以快照 `HornHeld` 为权威，丢失 HornEnd 也不会永久鸣响。
- 基准/重生：首帧只建立基准，不伪造“门刚开/发动机刚启动”；传送（单步位移 >1.5 m 或物理序号跳变）
  或有显式 `MarkDiscontinuity()` 时，清空待播瞬态、重建平滑基准并跳过该步的门/挡/喇叭边沿。
- `SimulationTimeSeconds` 由物理时钟推导（`PhysicsStepSequence / PhysicsTicksPerSecond`），不是墙钟。

## 4. 配置、素材与降级

运行链有两条来源，最终都编译为不可变 `CompiledVehicleAudioProfile`（数值配置，不含播放状态）。
素材始终只经 `GamePaths.Vfs` 读取。

1. **车辆 SII 声组（当前车辆加载默认）**：`driveable_vehicle_data.sdata_ext` →
   `sound_group_data`（`def/vehicle/sound/*.sii`，跨文件索引解析）→
   `SiiVehicleSoundProfileBuilder`（SII 单元适配）→ `SiiVehicleAudioProfileBuilder`（纯 C# 编译）。
   详见下面 §10。
2. **通用 profile.json（手动/调试/电驱补充）**：`GamePaths.Vfs` 读取
   `audio/vehicles/<profileId>/profile.json` → 校验 → 编译；`BUSDRIVER_AUDIO_PROFILE=<id>` 可覆盖
   车辆 SII 声组。

优先级：调用方显式 override（测试）> `BUSDRIVER_AUDIO_PROFILE` > 车辆 SII 声组 > 内置默认。

- 车辆 SII 无声组 / 声组无可用引擎循环 → `BuiltInDefault`（内置 `default_diesel`，引用现有游戏素材
  `sound/vehicle/ext/{idle_old,low_old,high_old,tick_old,door_open1,door_close1,bus_horn_v3}.ogg`）。
- 配置文件存在但无效 → `InvalidFallback`（回退内置默认 + 一次诊断，不刷屏）。
- 未挂载 VFS / `NullVfs` → `NoVfs`（配置可用、素材全部标记缺失）。
- 单个素材缺失 → 该声部静音 + `Available=false`/`MissingReason` 记录，其他声部继续工作；不抛异常。
- 引擎主循环素材全部缺失：默认静音（`AllowGenericEngineFallback=false`）；把 profile 的
  `allowGenericEngineFallback` 设为 true 时使用明确标记 generic 的合成引擎声（`EngineFallbackSynth`）。
- 未提供 SII 声组且未设置 `BUSDRIVER_AUDIO_PROFILE` 时使用 `default_diesel`。

`profile.json` 字段（P0，`schemaVersion=1`）：

```json
{
  "schemaVersion": 1,
  "id": "default_diesel",
  "fidelity": "generic",
  "allowGenericEngineFallback": false,
  "samples": {
    "engine_idle":  { "path": "sound/vehicle/ext/idle_old.ogg", "looped": true, "gainDb": 0 },
    "engine_low":   { "path": "sound/vehicle/ext/low_old.ogg", "looped": true, "gainDb": 0 },
    "engine_high":  { "path": "sound/vehicle/ext/high_old.ogg", "looped": true, "gainDb": 0 },
    "engine_tick":  { "path": "sound/vehicle/ext/tick_old.ogg", "looped": true, "gainDb": 0 },
    "door_open":    { "path": "sound/vehicle/ext/door_open1.ogg", "looped": false, "gainDb": 0 },
    "door_close":   { "path": "sound/vehicle/ext/door_close1.ogg", "looped": false, "gainDb": 0 },
    "horn":         { "path": "sound/vehicle/ext/bus_horn_v3.ogg", "looped": true, "gainDb": -2 }
  },
  "engine": {
    "idleRpmReference": 600, "maxRpmReference": 2200,
    "dragTorqueReferenceNm": 300, "exhaustBrakeReferenceNm": 420,
    "normalizeLayerGains": false,
    "rpmScale": 0.63, "rpmSlewUpPerSecond": 800, "rpmSlewDownPerSecond": 400,
    "loadSlewUpPerSecond": 1.7, "loadSlewDownPerSecond": 1.8, "useThrottleLoad": true,
    "layers": [
      { "id": "idle", "kind": "Idle", "sample": "engine_idle", "minRpm": 100, "maxRpm": 1500,
        "minPitch": 0.45, "maxPitch": 0.65, "pitchMode": "Natural",
        "gainMode": "RpmFadeOut", "gainDb": -9.63, "responseSeconds": 0.01 },
      { "id": "combustion_low", "kind": "Combustion", "sample": "engine_low", "minRpm": 500, "maxRpm": 2200,
        "minPitch": 0.50, "maxPitch": 1.50, "pitchMode": "RpmMapped",
        "gainMode": "Constant", "gainDb": -9.63, "responseSeconds": 0.01 },
      { "id": "combustion_high", "kind": "Combustion", "sample": "engine_high", "minRpm": 600, "maxRpm": 3200,
        "minPitch": 0.50, "maxPitch": 1.80, "pitchMode": "RpmMapped",
        "gainMode": "RpmLoadMix", "gainRpmWeight": 1.3, "gainLoadWeight": 0.5,
        "gainDb": -9.63, "responseSeconds": 0.01 },
      { "id": "mechanical_tick", "kind": "Mechanical", "sample": "engine_tick", "minRpm": 800, "maxRpm": 2800,
        "minPitch": 0.50, "maxPitch": 1.40, "pitchMode": "RpmMapped",
        "gainMode": "RpmLoadMix", "gainRpmWeight": 1.0, "gainLoadWeight": 0.3,
        "gainDb": -9.63, "responseSeconds": 0.01 }
    ]
  },
  "door": { "openSample": "door_open", "closeSample": "door_close", "gainDb": 0 },
  "horn": { "sample": "horn", "gainDb": -2, "maxHoldSeconds": 8 },
  "mix":  { "masterGainDb": 0, "engineGainDb": 0, "layerFadeSeconds": 0.12 }
}
```

> 上例与内置默认配置一致。**标定依据**（2026-10-25 原版反汇编 + 运行时只读取证，见
> `docs/busdriver-exe-recon.md` §11.3/§11.5）：
> 1. 四层共用一个 base 增益（owner+0xEC，实测 **0.330**），增益公式是代码硬逻辑：
>    `idle = base×clamp(1−rpm/maxRpm)`；`low = base`；`high = base×clamp(1.3×clampx+0.5×load)`；
>    `tick = base×clamp(1.0×clampx+0.3×load)`。用 110 ms 驾驶采样复核：high 拟合 R²=1.000。
> 2. `clampx = clamp((rpm−minRpm)/(maxRpm−minRpm))`；音高公式 `pitch = lerp(minPitch,maxPitch,clampx)`
>    （low/high 各自反推 RPM 平均差 4.5）。
> 3. 输入平滑：rpm 按 +800/−400 rpm/s 斜率再乘 `rpmScale`（原版 0.63；本轮内置/SII/JSON 统一 0.63）；
>    load 取油门（actor+0x13C），按 +1.7/−1.8 /s 平滑；
>    原版释放条件是 actor+0x140（低速蠕行/自动油门斜坡，`veh+0xB8`）> 0.05，本移植以制动/收油近似
>    （实践中目标=油门，制动/收油都会使目标低于当前，行为等价）。
> 4. idle 层**从不写音高字段**，构造默认 1.0 → `pitchMode=Natural`；`normalizeLayerGains=false`
>    （固定 base 增益直接混合，峰值由总线 limiter 兜底）。
>
> 未定位：base 0.33 的外部赋值点、`owner+0xBC` 门控语义、`vehicle+0x13c/+0x140/+0x168` 的物理定义。
> 当前实现按“油门/制动/转速”语义映射到本移植输入，`fidelity=generic`。

校验范围（详见 `VehicleAudioProfileJsonParser` XML 文档）：SchemaVersion、唯一非空 id、
引用存在的采样、有限数值、`minRpm<maxRpm`、音高区间、增益上下界、`loadSensitivity∈[0,1]`、
`pitchMode`/`gainMode` 枚举、`gainMode=Custom` 时 `gainMinRpm<gainMaxRpm` 且
`gainEdgeFadeRpm ≤ gainMaxRpm-gainMinRpm`、`normalizeLayerGains` 布尔、`responseSeconds` 范围、
未知 `kind`、门/喇叭采样引用、路径规范化（拒绝 `..`/URL/盘符）。

## 5. 播放、混音与生命周期

- 总线：`AudioWorld` 幂等创建 `Vehicles`（发送 Master），所有 P0 声部走该总线；不新增/不改动项目
  其他总线和 Master 效果。
- 声部：`AudioWorld` 发放 `AudioVoiceTicket`（P0 上限默认 24，满时拒绝并让控制器虚拟化/静音，
  不做抢占以避免悬空归还）。一辆车的引擎主声部占 1 个声部，门一次性、喇叭循环各自申请；销毁时
  按 owner 兜底归还。
- 引擎：每层一个 `AudioStreamPlayer3D`（引擎舱挂点，关闭 Doppler），共享缓存中的循环流；
  `VolumeDb = 20log10(gain)+profile 增益`（-80 dB 下限），`PitchScale` 来自层音高映射；层增益低于阈值
  或素材缺失时停止/不播放，避免无声播放器占用声部。P0 起层语义按原版实测对齐：
  - `pitchMode=RpmMapped`：`pitch = lerp(minPitch,maxPitch, clamp((rpm-minRpm)/(maxRpm-minRpm)))`；
  - `pitchMode=Natural`：固定 1.0（原版 idle 层从不写音高）；
  - `gainMode`：`PitchWindow`/`Custom`（兼容旧配置）/`Constant`（low 恒 base）/
    `RpmFadeOut`（idle：base×clamp(1−rpm/maxRpm)）/`RpmLoadMix`（high/tick：
    base×clamp(wRpm×clampx + wLoad×load, 0, 1)）；
  - 输入平滑：rpm +800/−400 rpm/s 线性 slew × `rpmScale`；load 取油门，+1.7/−1.8 /s；
    原版释放触发是低速蠕行信号（`actor+0x140`，本移植以制动近似，正常驾驶等价）；
  - `engine.normalizeLayerGains=false` 时不做等功率归一化（原版直接混合），峰值由总线 limiter 兜底。
- 门：`DoorOpening/DoorClosing` 事件各触发一次对应一次性采样；动画/联锁拒绝不触发。
- 喇叭：以快照 `HornHeld` 为权威启动/停止循环，释放时短淡出；`maxHoldSeconds>0` 时限制单次按住时长。
- 暂停：控制器 `ProcessMode=Always`，检测 `SceneTree.Paused` 后淡出并停止全部播放器、释放声部；
  恢复时重新进入 Priming→Audible 并按当前状态淡入。
- 重生/传送：`MarkDiscontinuity()`（或自动检测）重置模型基准、丢弃待播瞬态、复位喇叭/门状态，
  不补播旧事件；世界纪元变化（`AudioWorld.SetWorldEpoch`）清空素材缓存并广播 discontinuity。
- 销毁：`_ExitTree` 停止所有播放器、清空生成器缓冲、释放全部声部、`Dispose` 采集器并退订
  `PhysicsStepCompleted`、从 `AudioWorld` 注销；不残留播放或事件。
- 全局开关：`BUSDRIVER_AUDIO=0` 使 `AudioWorld` 不可用，控制器保持 Virtualized（"audio disabled"），
  物理与车辆加载完全不受影响；`BUSDRIVER_AUDIO_LOG=1` 输出一次性诊断日志。

## 6. Generator 探针

`GeneratorProbe` 用 `AudioStreamGenerator`（`MixRateMode=Custom`、`MixRate=AudioServer.GetMixRate()`、
`BufferLength≈0.12 s`）+ `AudioStreamPlayer` 验证：播放就绪时序、真实容量帧数
（实测 0.12 s @44.1 kHz = **8191 帧**，不等于 `0.12*44100`）、水位闭环推块
（`PushBuffer(ReadOnlySpan<Vector2>)`）、`GetSkips` 增量、欠载/推失败计数、停止/重启/销毁。
它同时是缺素材时的 generic 合成引擎声 DSP 宿主（`EngineGeneratorVoice`）。

无头（`--headless`）使用 Dummy 音频驱动：混音由主循环批量驱动，**不能**据此验证连续音频时钟、
可听输出、延迟或音质；播放行为验证需要真实音频驱动/窗口运行（见第 8 节）。

## 7. 运行方法

```powershell
# 1) 构建
dotnet build 'Bus Driver.csproj'

# 2) 无头音频验收 + 探针（逻辑/生命周期/探针；播放证据可能 SKIP）
& 'D:\Application\Godot_v4.8-beta1_mono_win64\Godot_v4.8-beta1_mono_win64_console.exe' `
    --path . --headless --fixed-fps 60 scenes/dev/VehicleAudioTest.tscn

# 3) 真实音频驱动下的播放证据（窗口运行；场景自检后自行退出）
& 'D:\Application\Godot_v4.8-beta1_mono_win64\Godot_v4.8-beta1_mono_win64_console.exe' `
    --path . scenes/dev/VehicleAudioTest.tscn

# 4) 现有回归（物理/车辆功能不应受声音影响）
& 'D:\Application\Godot_v4.8-beta1_mono_win64\Godot_v4.8-beta1_mono_win64_console.exe' `
    --path . --headless --fixed-fps 60 scenes/dev/VehicleDynamicsTest.tscn
& 'D:\Application\Godot_v4.8-beta1_mono_win64\Godot_v4.8-beta1_mono_win64_console.exe' `
    --path . --headless --fixed-fps 60 scenes/dev/VehicleSystemsTest.tscn

# 5) 人工听测（需要显示器/声卡，加载真实地图与 SII 巴士；音频自动挂接）
& 'D:\Application\Godot_v4.8-beta1_mono_win64\Godot_v4.8-beta1_mono_win64_console.exe' `
    --path . scenes/dev/MapDriveTest.tscn
```

调试变量：`BUSDRIVER_AUDIO=0`（全局静音 A/B）、`BUSDRIVER_AUDIO_LOG=1`（一次性日志）、
`BUSDRIVER_AUDIO_PROFILE=<id>`（VFS profile）、`BUSDRIVER_DYNAMICS_TESTS`（动力学子集）。

人工听测步骤（MapDriveTest）：起步/加速/松油门/换挡/怠速；靠站拉手刹开门再关门；按住/松开喇叭；
切换自由相机观察声像；暂停/继续；重生/退出场景确认无残留。听感问题记录到本文第 9 节，不在无头
测试中伪造结论。

## 8. 本轮验证记录

> 环境：Windows，Godot 4.8 beta1 .NET（`Godot_v4.8-beta1_mono_win64_console.exe`），
> `dotnet 10.0.100-rc.2`；工作区 `base/` 已挂载（含 7 个被引用素材）；2026-10-25 本轮实跑。
> 以下数值是**本机本次运行**结果，不是跨设备承诺；音频只验证到“总线捕获到 PCM 信号”这一层。

### 8.1 构建

| 命令 | 结果 |
|---|---|
| `dotnet build "Bus Driver.csproj"` | 0 errors（0 warnings，增量） |
| `dotnet build tools/BusDriver.Smoke/BusDriver.Smoke.csproj` | 0 errors |
| `grep -rn "using Godot" src/core/audio/` | 无匹配（core 保持引擎无关） |

### 8.2 音频验收套件（68 checks，2026-10-25 parity 更新后）

| 运行方式 | 命令 | 结果 |
|---|---|---|
| 无头（Dummy 驱动） | `… --headless --fixed-fps 60 scenes/dev/VehicleAudioTest.tscn` | **PASS 76/76，0 skipped，exit 0**，约 3 s |
| 窗口（真实 WASAPI 驱动） | `… --path . scenes/dev/VehicleAudioTest.tscn` | **PASS 76/76，0 skipped，exit 0**，约 31 s；`mixRate=44100 Hz`、`outputLatency=0.010 s` |

覆盖：A1 步末采集/字段一致性（含 `ServiceBrake01`）/门·挡·喇叭事件/有界队列/discontinuity；
A2 profile JSON 接受 + 15 类非法拒绝 + 4 种加载状态 + 素材可用性刷新（含 `pitchMode`/5 种
`gainMode`/`normalizeLayerGains`/`rpmScale`/rpm·load slew/`gainRpmWeight`/`gainLoadWeight`）；
A3 怠速/升转接管/层增益（idle `base×clamp(1−rpm/maxRpm)`、low 恒 0.330、
high/tick `base×clamp(wRpm×clampx+wLoad×load)`）/rpm 与 load 线性 slew/反拖/平滑/有限性/缺层静音/
不连续快照 + **xmq-parity-fixture**（用原版 XMQ 窗口与实测样本复核）；A4 Generator 探针；
A5 真实 VFS 播放链路/门/喇叭/声部预算/静音；A6 暂停/恢复/发声时销毁/3 次重生循环；
A7 `AudioEffectCapture` 实测 PCM。

> parity 更新（2026-10-25）：默认 profile 与层增益模型改为原版**逐帧更新函数**的语义（见 §4 标定依据
> 与 `docs/busdriver-exe-recon.md` §11.5）；A2/A3 同步更新，并加入用实测样本（rpm 1900/load 0.85 →
> high 0.2207、tick 0.0841）复核的 fixture。

### 8.3 播放证据（`AudioEffectCapture` 捕获 `Vehicles` 总线，不是状态标志）

| 场景 | 无头（Dummy） | 窗口（WASAPI） |
|---|---|---|
| 发动机升转（约 1240–1800 rpm，4 层播放） | frames=16384/0.40 s，**rms=0.3587，peak=0.8913** | frames=17920/0.42 s，**rms=0.3640，peak=0.8913** |
| `SetMuted(true)` + 0.15 s 排空 | frames=8192，**rms=0.000000，peak=0.00000** | frames=9728，**rms=0.000000，peak=0.00000** |
| 按住喇叭 | frames=12288/0.30 s，**rms=0.3308，peak=0.8913** | frames=13824/0.32 s，**rms=0.3247，peak=0.8913** |

- peak 0.8913 = −1 dBFS：`Vehicles` 总线上的 `AudioEffectHardLimiter` 生效。加限幅器前同一测试
  捕获到 engine peak 1.84 / horn peak 1.86（削波）；修复后不再削波。
- A7 还断言探针结束后总线恢复为“仅 1 个 limiter、无泄漏 capture effect”，且 3 次重生循环不会
  重复安装 limiter。
- 结论口径：**总线确实混出了可捕获的 PCM 信号**；这证明播放链路/VFS 解码/层混音/门喇叭包络在真实
  WASAPI 驱动下工作，但**不等于**已做人工听感、SPL、音色或端到端延迟验收（见 8.6）。

### 8.4 Generator 探针（A4）

- `BufferLength=0.12 s`、`MixRate=44100` 时实测容量 **8191 帧**（不是 `0.12×44100=5292`），
  目标水位取容量一半（4095 帧）。
- 无头 fixed-fps 下 Dummy 驱动的消费呈批量行为；真实时间窗口（0.51 s wall）实测消费
  **22528 帧 / 期望约 22562 帧**，推块与消费闭环成立；warm-up 阶段 `Skips` 0–6（未断言为 0），
  `underruns=0`、`pushFailures=0`；Stop 后不再推块，Start→Stop→Start 与节点销毁均正常。
- 该探针同时是缺素材时 generic 合成引擎声的 DSP 宿主。

### 8.5 现有回归（声音不介入物理）

| 测试 | 结果 | 与改动前基线 |
|---|---|---|
| `VehicleDynamicsTest`（T1–T8，`--headless --fixed-fps 60`） | **PASS 8/8**（5991 帧） | 完全相同（T2 10.83 s / T3 16.53 m / T4 yaw −0.355 等） |
| `VehicleSystemsTest`（车门/雨刷/灯光/刹车灯/HUD/S7） | **PASS（40 checks）** | 完全相同 |

另做一次真实 SII 车辆装配冒烟（`VehicleLoadTest.tscn`，`BUSDRIVER_AUDIO_LOG=1`，60 s 超时后由
runner 终止，退出码 124 是超时非失败）：VFS 解码 7 个素材/223,503 B，`Remark` 车辆
`BuiltInDefault → Audible`、占用 1 个声部（≤24），车辆装配正常完成。

### 8.6 未验证 / 待后续

- **人工听感/音色/SPL/端到端延迟**：本轮没有真人听测或声级标定；只测到总线 PCM 与
  `AudioServer` 输出延迟 0.010 s。
- **长时间稳定性/GC/真实大量交通**：未做长时间挂机、内存增长与 CPU 基准；套件只跑秒级窗口。
- **窗口运行中的 3D 听者**：无头模式下仅用 `AudioListener3D` 时 3D player 无声，测试场景改用
  `Camera3D` 听者后才捕获到信号；真实场景有相机，但“无相机/自定义听者”的路径未系统验证。
- **WAV 循环**：仅 Ogg 实际走通；`AudioStreamWav` 的 LoopEnd 为 best-effort 实现，未用 WAV 素材验证。
- **原版剩余未知项（已与声音无直接关系）**：四个输入字段（速度/油门/rpm/蠕行）的键盘映射与
  `vehicle+0x60/0x38/0x18d` 状态位语义、`FUN_004DCEF0` 的发动机负载公式。声音侧的 base 增益来源
  （构造常量 0.33）、`owner+0xBC` 门控（全 `.text` 仅两处写 0，死分支）、rpm/油门/蠕行字段语义
  已在 recon §11.6 坐实；本移植按“油门=load、制动/收油≈释放”映射，正常驾驶行为等价。
- **MapDriveTest 人工驾驶听测**（起步/换挡/松油门/靠站开关门/喇叭/暂停/退出）未在本轮执行；
  运行方法见第 7 节，结果需人工确认后补记。
- 无头 Dummy 驱动的混音时序是批量/环境相关，不能作为“无欠载/低延迟”结论。

## 9. 已知限制与后续阶段接口

- 素材/音色为 **generic**：现已按车辆 SII 声组取素材与 RPM/音高窗口，但仍沿用旧声组参数，
  未做录音标定或盲听拟合；不是某车型实测声纹。
- 只有 P0 声源：无起动/熄火（物理层没有启停状态）、无进气/排气/涡轮、无轮胎/风噪/制动气路/设备声。
- 电驱、混动、SOC、空压机、启停等权威状态不存在；接口（`ElectricMachineFrame` 等）留待后续阶段，
  不会用踏板/车速冒充。
- 空间层为 P0 近似：引擎舱/喇叭/门挂点是通用坐标，未做遮挡、车内传递滤波、多普勒调校；
  `AudioStreamPlayer3D` 的单源空间化已启用。3D player 需要当前 `Camera3D` 作为听者
  （测试中发现仅 `AudioListener3D` 时无信号；真实场景有相机，但该路径未系统验证）。
- `Vehicles` 总线固定安装一个 `AudioEffectHardLimiter`（ceiling −1 dBFS）保护峰值；不修改 Master
  或项目其他总线，也不做逐源动态处理。
- AI 交通声音（`TrafficVehicleAudioSource`/LOD/预算）未接入；`AudioWorld` 的声部租约与纪元机制为
  P4 预留。
- 无头 Dummy 驱动不能证明可听输出/延迟/无欠载；本轮播放证据见第 8 节的口径说明。
- 已知良性告警：旧 SCS Ogg 的解码器 "Invalid comment" 警告；进程退出时共享 Ogg 流可能产生一次
  ObjectDB 泄漏提示（场景内无增长）。

## 10. 按车型 SII 声组（2026-10-28 追加）

### 10.1 链路

```text
vehicle/driveable/<vehicle>.sii
  driveable_vehicle_data.sdata_ext: sound.xmq.ext
        │  （跨文件：DriveableVehicleData.Init）
        ▼
SiiSoundGroupResolver 索引 def/vehicle/sound/*.sii → sound_group_data: sound.xmq.ext
        │  SoundGroupData.Init 解析同文件相对引用 idle/tick/low_freq/high_freq/horn/door_*
        ▼
SiiVehicleSoundProfileBuilder（src/vehicle/audio）
        │  SoundEngineData/SoundData → SiiVehicleSoundDefinition（纯数据）
        ▼
SiiVehicleAudioProfileBuilder（src/core/audio，纯 C#）
        │  四层映射 + VFS 素材存在性标记
        ▼
CompiledVehicleAudioProfile（profile id: sii:<group>）
        ▼
VehicleAudioController.Attach(siiProfile: …) → LoadedFromSii
```

`VehicleLoadLog` 会打印 `Vehicle audio: loaded SII sound group 'sound.xmq.ext' (...)`；控制器日志
`[VehicleAudio]` 与调试报告新增 `source=sii`（`ProfileSource`）。

### 10.2 SII 字段 → 层映射

SII 只提供素材、RPM 窗口和音高窗口；四层增益公式是原版代码常量（recon §11.5），因此沿用 P0 parity：

| SII 槽 | 编译层 id | Kind | PitchMode | GainMode | SII 字段 |
|---|---|---|---|---|---|
| `idle` | `idle` | Idle | `Natural`（恒 1.0；原版 idle 不写音高） | `RpmFadeOut` | `name/looped`, `min_rpm..max_rpm`, `min_frequency..max_frequency`（频率仅记录） |
| `low_freq` | `combustion_low` | Combustion | `RpmMapped` | `Constant`（base 0.330） | 同上 |
| `high_freq` | `combustion_high` | Combustion | `RpmMapped` | `RpmLoadMix`（1.3 rpm / 0.5 load） | 同上 |
| `tick` | `mechanical_tick` | Mechanical | `RpmMapped` | `RpmLoadMix`（1.0 rpm / 0.3 load） | 同上 |

四层共用 `GainDb = -9.63 dB`（0.330 线性，原版 `base`）；RPM/负载 slew、反拖/排气参考、油门负载
目标与 `normalizeLayerGains=false` 均沿用内置 parity 配置。门/喇叭取同组 `door_open/door_close/horn`；
喇叭循环、门一次性。

同一 `sound_group_data` 里的其余槽位也全部编译为 `CompiledBodyAudioProfile`：`air_brake[6]`、
`change_gear`、`reverse`、`blinker`、`exit_request`、`next_stop`、`current_stop`、`money`、
`plus_bonus`、`minus_bonus`、`passenger_happy/unhappy/enter`、`crash_metal/soft/scratch`、
`passenger_scream`。`is_2d` 随采样保留，播放层据此选择 2D/3D player。

### 10.3 回退与边界

- `sdata_ext` 缺失 / 未能在 `def/vehicle/sound/*.sii` 找到 / 四层全部无效 → builder 返回 null，
  沿用内置 `default_diesel`（不静音、不阻断加载）。
- 单个层 RPM 窗口非法（`max_rpm <= min_rpm`）只跳过该层，其余层仍生效（诊断写入 `ProfileMessage`）。
- `sdata_int` 已解析但**尚未使用**：发行数据里是空组，且当前没有车内传递/遮挡音频阶段。
- 原版单位换算 `RpmScale=0.63` 现已用于本链（内置配置、SII 配置、JSON 缺省值统一 0.63）。若某 mod
  的窗口与物理量程明显不同，仍应通过 profile 的 `rpmScale` 标定，而不是改代码。
- 不同车辆现在会选不同声组（如 `XMQ61271 → sound.xmq.ext`、`remark1 → sound.old.ext`），
  不再全部共用 `old-ext` 素材。

### 10.4 验证

| 命令 | 结果 |
|---|---|
| `dotnet run --project tools/BusDriver.Smoke -- --sii-audio-tests` | 7/7 PASS（四层映射、body 槽位/2D 标记、窗口/音高、VFS 可用性、null/skip 回退） |
| `… --headless --fixed-fps 60 scenes/dev/VehicleAudioTest.tscn` | **PASS 91/91，0 skipped，exit 0**；A9 覆盖 `sdata_ext` 解析、XMQ profile 编译（45 个采样 / 38 个 body 声部）、按车型选择（XMQ vs old-ext）、`VehicleLoader` 端到端挂接 `LoadedFromSii` |
| `… --headless --fixed-fps 60 scenes/dev/VehicleSystemsTest.tscn` | PASS 89/89（车辆加载/门/灯/HUD 无回归） |

## 11. 按原版声组补全车辆音频（2026-12-05）

本轮把 `sound_group_data` 的**全部**槽位接入运行时，不再只保留四个引擎层 + 门 + 喇叭。

### 11.1 数据与声部

- `SoundGroupData.Init` 现在解析索引数组（`air_brake[0..5]`、`crash_metal/soft/scratch`、
  `passenger_scream`），此前这些属性存在但从未填充。
- `SiiVehicleSoundProfileBuilder` 把所有槽位映射为 `SiiVehicleSoundDefinition`；
  `SiiVehicleAudioProfileBuilder` 编译为 `CompiledBodyAudioProfile`。XMQ 组实测 45 个采样、
  38 个 body 声部。
- 每个 body 槽创建一个 player：`is_2d` 用 `AudioStreamPlayer`，其余用 `AudioStreamPlayer3D`
  （Godot 默认衰减，`UnitSize=20`、`MaxDistance=40`，对应原版 20/40 m 量级）。

### 11.2 播放行为

- 四个引擎层在发动机运行期间**一直循环播放**，只改音量/音高；不再因增益低于阈值而 `Stop()`
  造成循环相位重置。熄火时 0.5 s 包络淡出后停止，再启动时淡入。
- RPM 四个层仍按原版公式，`rpmScale=0.63`。
- 车门改为 2D（原版 `door_open/door_close` 的 `is_2d: true`），喇叭与引擎/气刹/换挡/碰撞保持 3D。
- 事件与状态：
  - 挡位变化 → `change_gear` 一次性；
  - 挡位 = −1 → `reverse` 2D 循环，退出倒挡停止；
  - 左/右转向灯或双闪 → `blinker` 2D 循环；
  - 服务制动 > 0.1 时按原版 1 s 计时器播放随机 `air_brake`；同一时间只允许一个该样本在播，
    播完才会重新武装，避免 0.6–1.9 s 的样本重叠成持续气刹声；
  - 车身接触且相对速度 ≥15 km/h → 随机 `crash_metal/soft/scratch`（0.25 s 冷却）；
  - 到站 → `current_stop`；发车 → `next_stop`；精准停站 → `plus_bonus`；
    乘客遗留 → `minus_bonus`；上客 → `passenger_enter`。
- 暂停/静音/销毁/传送：停止全部 body 声部并释放声部租约；恢复/继续后循环声按当前状态重新起播，
  一次性声不补播。

### 11.3 验证

| 命令 | 结果 |
|---|---|
| `dotnet run --project tools/BusDriver.Smoke -- --sii-audio-tests` | 7/7 PASS |
| `… --headless --fixed-fps 60 scenes/dev/VehicleAudioTest.tscn` | PASS 91/91，exit 0 |
| `… --headless --fixed-fps 60 scenes/dev/VehicleSystemsTest.tscn` | PASS 89/89 |
| `… --headless --fixed-fps 60 scenes/dev/VehicleDynamicsTest.tscn` | PASS 14/14 |
| `BUSDRIVER_ROUTE_SELFTEST=1 … scenes/dev/RouteDriveTest.tscn` | PASS，exit 0 |

### 11.4 仍与录音/听感标定有关的边界

- SII 的 `min_rpm/max_rpm` 是旧声组参数，本轮按原版 0.63 缩放后直接使用；某车型若物理 RPM 域
  与窗口明显不符，应通过 `rpmScale` 或 profile 标定，而不是改公式。
- Godot 默认 3D 衰减不是原版的线性 20→40 m 曲线；本轮按“用引擎默认衰减”的约定只设置量级，
  未自行实现衰减函数。
- `passenger_happy/unhappy/enter` 在原版是循环槽，本轮按一次性触发（上车/遗留事件），
  未接“持续上下客循环”状态。
- `exit_request`/`money` 已编译并暴露 API，但任务层目前没有对应的请求/金钱事件可挂。
