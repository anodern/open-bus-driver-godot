using System;
using BusDriver.Core.Vehicle.Powertrain;

namespace BusDriver.Core.Audio;

/// <summary>
/// 车辆声音输入的来源/有效性标签。未知不等于 0，Disabled 不等于未知：任何数值在进入声学模型
/// 前都必须携带来源，缺失（Unavailable）的分量由模型显式降级，而不是被当成物理量 0。
/// </summary>
public enum AudioValueOrigin : byte {
    /// <summary>没有权威来源（模块缺失、未实现或读取失败）。</summary>
    Unavailable = 0,

    /// <summary>由当前物理/设备状态直接给出（例如 <c>Engine.Rpm</c>、<c>Brakes.BrakePressureBar</c>）。</summary>
    Simulated = 1,

    /// <summary>由当前输出计算得到的派生量（例如燃烧负载代理、轴功率）。口径必须在文档/调试中说明。</summary>
    Derived = 2,

    /// <summary>估计/代理值（例如 AI 动力代理），不得当作实车测量。</summary>
    Estimated = 3,

    /// <summary>回放/预听用的脚本轨迹，明确不是当前实车状态。</summary>
    Fixture = 4,
}

/// <summary>带来源标签的浮点音频输入。不是所有分量都有权威值。</summary>
public readonly record struct AudioValue(float Value, AudioValueOrigin Origin) {
    public bool IsAvailable => Origin != AudioValueOrigin.Unavailable
                               && float.IsFinite(Value);

    /// <summary>可用时返回数值，否则返回 0（仅供显示/保守降级，不得据此推断物理量）。</summary>
    public float OrZero => IsAvailable ? Value : 0f;

    public static AudioValue Unavailable => default;

    public static AudioValue Simulated(float value) => new(value, AudioValueOrigin.Simulated);

    public static AudioValue Derived(float value) => new(value, AudioValueOrigin.Derived);

    public static AudioValue Estimated(float value) => new(value, AudioValueOrigin.Estimated);
}

/// <summary>声音实体来源域：避免玩家 ID、交通 serial 与预听实例互相碰撞。</summary>
public enum VehicleAudioSourceKind : byte {
    PlayerVehicle = 0,
    TrafficVehicle = 1,
    Preview = 2,
}

/// <summary>
/// 稳定声音实体键：来源域 + 世界纪元 + 递增 ID + 世代。节点名、数组槽位和池化索引都不能代替它。
/// </summary>
public readonly record struct AudioEntityKey(
    VehicleAudioSourceKind Kind,
    int WorldEpoch,
    int Id,
    int Generation) {
    public bool IsValid => Id > 0;

    public override string ToString() => $"{Kind}:{WorldEpoch}/{Id}#{Generation}";
}

/// <summary>
/// 发动机运行状态。柴油物理层报告真实的
/// <c>BusDriver.Core.Vehicle.Powertrain.EngineRunState</c>（运行、启动、停机，以及手动挡熄火映射为
/// <see cref="Off"/>）；没有权威来源时是 <see cref="Unknown"/>；纯电没有发动机，始终是
/// <see cref="Unknown"/>。熄火/停机的发动机没有燃烧噪声，<c>EngineAudioModel</c> 据此让各层淡出。
///
/// <para>并联混动适配器报告真实的启停状态（<c>BusDriver.Core.Vehicle.Powertrain.EngineRunState</c>）：
/// 并联混动在 Off/Cranking/Running/Stopping 之间切换。新增枚举值只追加在末尾，
/// <see cref="Running"/> = 1 保持不变，旧柴油路径行为不变。</para>
/// </summary>
public enum EngineOperatingState : byte {
    Unknown = 0,

    /// <summary>当前物理模型：存在发动机即处于运行怠速以上（来源 Derived/LegacyAlwaysRunning）。</summary>
    Running = 1,

    /// <summary>起动机拖动/发动机正在启动（混动 Cranking），尚未建立稳定燃烧。</summary>
    Cranking = 2,

    /// <summary>发动机正在停机（混动 Stopping），转速仍在衰减。</summary>
    Stopping = 3,

    /// <summary>发动机已停机（混动 Off）；纯电不使用该值，纯电是 <see cref="Unknown"/>。</summary>
    Off = 4,
}

/// <summary>服务门状态（与 <c>BusDriver.Vehicle.DoorState</c> 同值，但 core 不能引用 Godot 层）。</summary>
public enum ServiceDoorState : byte {
    Unknown = 0,
    Closed = 1,
    Opening = 2,
    Open = 3,
    Closing = 4,
}

/// <summary>
/// 发动机子帧。P0 只有一个发动机；字段名与现有 <c>EngineComponent</c> 公开输出一一对应，单位为
/// rpm / N·m，扭矩正 = 驱动、负 = 倒拖。
/// </summary>
public struct EngineAudioFrame {
    public AudioValue Rpm;
    /// <summary>油门产生的驱动扭矩（Nm，≥0）。</summary>
    public AudioValue DriveTorqueNm;
    /// <summary>怠速调速器补偿扭矩（Nm，≥0）。</summary>
    public AudioValue GovernorTorqueNm;
    /// <summary>曲轴净输出扭矩（Nm，正 = 驱动，负 = 倒拖）。</summary>
    public AudioValue OutputTorqueNm;
    /// <summary>机械 + 泵气拖曳扭矩（Nm，≥0）。</summary>
    public AudioValue DragTorqueNm;
    /// <summary>排气制动倒拖扭矩（Nm，≥0）。</summary>
    public AudioValue ExhaustBrakeTorqueNm;
    /// <summary>当前转速下的全负荷扭矩上限（Nm，≥0，Derived）。</summary>
    public AudioValue AvailableTorqueNm;
    public AudioValue IdleRpm;
    public AudioValue MaxRpm;
    /// <summary>有效油门（已扣除门联锁等约束后的、进入动力总成的值）。</summary>
    public AudioValue Throttle01;
    /// <summary>
    /// 服务制动踏板（0..1）。原版发动机声的“负载”目标取油门、并在制动 &gt; 0.05 时按释放速率下降，
    /// 因此模型需要它；不可用时按 0 处理。
    /// </summary>
    public AudioValue ServiceBrake01;
    /// <summary>
    /// 运行状态：柴油 = 真实 <c>EngineRunState</c>（Running；手动挡熄火 = <see cref="EngineOperatingState.Off"/>）；
    /// 并联混动按适配器 Off/Cranking/Running/Stopping；纯电 = <see cref="EngineOperatingState.Unknown"/>（无发动机）。
    /// </summary>
    public EngineOperatingState State;

    public readonly bool IsRunning => State == EngineOperatingState.Running;
}

/// <summary>
/// 电机层运行状态。纯电/并联混动由适配器给出权威的电机转速/扭矩/功率；柴油没有电机层，
/// 保持 <see cref="Unknown"/>，声音模型据此不创建电机声部（而不是播放 0 rpm 的“怠速”）。
/// </summary>
public enum ElectricMotorAudioState : byte {
    /// <summary>没有权威电机来源（柴油车，或电机层尚未发布）。</summary>
    Unknown = 0,

    /// <summary>电机层可用：转速/扭矩/功率为步末权威值（0 rpm 时合成器自动静音）。</summary>
    Active = 1,
}

/// <summary>
/// 电机子帧（P3）：只读步末快照。纯电与并联混动都从适配器 live state 填充；扭矩/功率带符号，
/// **正 = 驱动、负 = 回收**，与 <c>VehicleDashboardData.DrivePowerKw/RegenPowerKw</c> 的拆分量一致。
/// 声学模型只用它驱动通用合成器（<c>ElectricMotorFallbackSynth</c>），不反向决定物理量。
/// </summary>
public struct ElectricMotorAudioFrame {
    /// <summary>电机轴转速（rpm，带符号：正=前进驱动方向，负=倒车；频率用 |rpm|）。</summary>
    public AudioValue Rpm;
    /// <summary>电机轴扭矩（Nm，正 = 驱动，负 = 回收/倒拖）。</summary>
    public AudioValue TorqueNm;
    /// <summary>电机机械功率（kW，正 = 驱动，负 = 回收）。</summary>
    public AudioValue PowerKw;
    public ElectricMotorAudioState State;

    /// <summary>驱动模型类型（Generic / ImVvvf）；音频据此选择合成后端。</summary>
    public MotorDriveModel DriveModel;
    /// <summary>电机极对数（0 = 未知）。</summary>
    public int PolePairs;
    /// <summary>定子电气频率估计（Hz，≥0；含转差）。不可用 = 物理模型未提供。</summary>
    public AudioValue ElectricalFrequencyHz;
    /// <summary>转差（标幺；正=驱动，负=回收）。</summary>
    public AudioValue Slip;
    /// <summary>定子电压估计（V RMS 线电压）。</summary>
    public AudioValue StatorVoltageV;
    /// <summary>磁通标幺值（1 = 基速磁通）。</summary>
    public AudioValue FluxPerUnit;
    /// <summary>载波/开关频率（Hz；0 = 无调制模型）。</summary>
    public AudioValue CarrierFrequencyHz;
    /// <summary>调制方式。</summary>
    public MotorModulationMode Modulation;
    /// <summary>逆变器使能/励磁状态（零速时区分静音与励磁嗡鸣）。</summary>
    public bool ExcitationEnabled;
    /// <summary>负载估计 0..1（|扭矩|/连续扭矩 或 |功率|/峰值功率）。</summary>
    public AudioValue Load01;
    /// <summary>定子电流估计（A RMS；仅当 <see cref="CurrentProvenance"/> != Unavailable 有效）。</summary>
    public AudioValue StatorCurrentArms;
    /// <summary>电流值的来源（不可用/估计/模型）。</summary>
    public MotorCurrentProvenance CurrentProvenance;

    // ---------------------------------------------------------------------------------------------
    // TP3 drive-program / stage / carrier-authority snapshot (docs/vvvf-traction-program-design.md
    // §5.3, §6; docs/vvvf-drive-audio.md). Defaults are inert, so diesel/generic frames keep their
    // existing meaning. The audio layer reads these only to choose a timbre bank and to distinguish a
    // legal no-carrier stage from a missing value; it never feeds anything back into physics.
    // ---------------------------------------------------------------------------------------------

    /// <summary>Observable drive-program status (Legacy/Loaded/InvalidFallback/Limited).</summary>
    public DriveProgramStatus ProgramStatus;

    /// <summary>Program id (shared immutable string; null in the legacy path).</summary>
    public string ProgramId;

    /// <summary>Active branch id (null before the first dispatch / in the legacy path).</summary>
    public string BranchId;

    /// <summary>Active stage id (null before the first dispatch / in the legacy path).</summary>
    public string StageId;

    /// <summary>Acoustic map id the audio layer should select (never used to pick a physical stage).</summary>
    public string AcousticMapId;

    /// <summary>Active stage index (0 when unavailable).</summary>
    public int StageIndex;

    /// <summary>True when a loaded drive program is executing (<see cref="ProgramStatus"/> == Loaded).</summary>
    public bool ProgramActive;

    /// <summary>
    /// True when this frame carries authoritative modulation state (im_vvvf drive model with an
    /// available electrical snapshot). False keeps the legacy profile carrier fallback.
    /// </summary>
    public bool StateAuthority;

    /// <summary>True when the inverter is legally modulating (a legal 0 Hz carrier is not missing).</summary>
    public bool CarrierAvailable;

    /// <summary>Carrier relation of the active stage.</summary>
    public MotorCarrierRelation CarrierRelation;

    /// <summary>Synchronization state of the active stage.</summary>
    public SynchronizationState SynchronizationState;

    /// <summary>True when the resolved carrier was clamped by the hardware range.</summary>
    public bool CarrierLimited;

    /// <summary>
    /// Authoritative carrier target for this step, Hz (program-resolved carrier, 0 when not
    /// modulating). Only meaningful when <see cref="StateAuthority"/> is true; otherwise use
    /// <see cref="CarrierFrequencyHz"/>.
    /// </summary>
    public float TargetCarrierHz;

    /// <summary>Requested synchronous pulse ratio q (0 for asynchronous stages).</summary>
    public float RequestedPulseRatio;

    /// <summary>Resolved carrier / electrical frequency (0 when unavailable).</summary>
    public float ResolvedPulseRatio;

    /// <summary>Effective operating mode (never used to select a physical stage from audio).</summary>
    public ElectricOperatingMode OperatingMode;

    /// <summary>Working region derived from the implemented electrical operating point.</summary>
    public ElectricPowerRegion PowerRegion;

    /// <summary>Kind of the last published program transition.</summary>
    public TractionTransitionKind TransitionKind;

    /// <summary>Progress of the last published transition [0,1].</summary>
    public float TransitionProgress;

    /// <summary>Program-declared audio crossfade duration, s (0 = unset).</summary>
    public float AudioTransitionSeconds;

    /// <summary>True when <see cref="VoltageUtilization"/> has a valid denominator.</summary>
    public bool VoltageUtilizationAvailable;

    /// <summary>Voltage request / available voltage (can exceed 1; 0 when unavailable).</summary>
    public float VoltageUtilization;

    // ---------------------------------------------------------------------------------------------
    // TP4-TP7 reference modulation snapshot (docs/vvvf-modulation-development-plan.md §5, §6, §8).
    // Mirrors DriveProgramState's pattern / phase / voltage capability. Defaults are inert, so
    // diesel/generic frames and schema-v1 stages keep their existing meaning. Audio only.
    // ---------------------------------------------------------------------------------------------

    /// <summary>Normalized modulation kind of the effective stage</summary>
    public ModulationKind ModulationKind;

    /// <summary>
    /// Shared immutable reference modulation pattern of the effective stage (null = legacy carrier
    /// / no pattern authority). The audio layer must not mutate or retain ownership.
    /// </summary>
    public ModulationPattern? Pattern;

    /// <summary>Pattern id (shared string; null in the legacy path).</summary>
    public string PatternId;

    /// <summary>Phase-lock evidence level of the active pattern.</summary>
    public PatternLockState PatternLock;

    /// <summary>Shared electrical phase anchor, rad [0,2π) (signed by rotation in the physical layer).</summary>
    public float ElectricalPhaseRad;

    /// <summary>True when the pattern events are derived from <see cref="ElectricalPhaseRad"/>.</summary>
    public bool PhaseAnchored;

    /// <summary>Actual fold angle, rad (0 for non-fold modes / six-step terminal).</summary>
    public float FoldAngleRad;

    /// <summary>High pulses per bridge leg per electrical cycle (1 = single pulse / six-step).</summary>
    public int PulseNumber;

    /// <summary>Switching edge rate per bridge leg, Hz (six-step: 2·|f_e|; no triangular carrier).</summary>
    public float EdgesPerLegHz;

    /// <summary>True when this step requests an intentional carrier step (no audio slew).</summary>
    public bool CarrierStep;

    /// <summary>Actual fundamental line-line RMS voltage used for flux/torque, V (0 = unavailable).</summary>
    public float ActualFundamentalV;

    /// <summary>Fundamental line-line RMS capability of the executed modulation, V (0 = unavailable).</summary>
    public float AvailableFundamentalV;

    /// <summary>Unclamped fundamental line-line RMS voltage demand, V (0 = unavailable).</summary>
    public float VoltageDemandV;

    /// <summary>Non-zero when the requested modulation could not be executed exactly.</summary>
    public ModulationLimitReason ModulationLimit;

    /// <summary>True when the stage's fixed waveform amplitude is incompatible with the demand.</summary>
    public bool VoltageIncompatible;

    /// <summary>Requested/executed carrier transition policy.</summary>
    public CarrierTransitionKind CarrierTransition;

    /// <summary>权威电机数据是否可用（柴油车为 false）。</summary>
    public readonly bool IsAvailable => State != ElectricMotorAudioState.Unknown && Rpm.IsAvailable;

    /// <summary>当前是否在驱动（正功率）。</summary>
    public readonly bool IsDriving => IsAvailable && PowerKw.OrZero > 0f;

    /// <summary>当前是否在回收（负功率）。</summary>
    public readonly bool IsRegenerating => IsAvailable && PowerKw.OrZero < 0f;
}

/// <summary>
/// 一辆车一个物理步的只读声学输入快照。由 <c>PlayerVehicleAudioSource</c> 在步末填充，
/// 声学模型只读它，不访问 <c>VehicleController</c>。
/// </summary>
public struct VehicleAudioFrame {
    public AudioEntityKey Key;
    public ulong PhysicsSequence;
    public double SimulationTimeSeconds;

    /// <summary>纵向车速（m/s，带符号，+Z 前为正）。</summary>
    public AudioValue ForwardSpeedMs;
    public AudioValue SpeedKmh;
    /// <summary>纵向加速度（m/s²，正 = 加速）。</summary>
    public AudioValue LongitudinalAccelMs2;
    /// <summary>当前有效油门（0..1，已含门联锁削减）。</summary>
    public AudioValue EffectiveThrottle01;
    /// <summary>服务制动踏板（0..1）。</summary>
    public AudioValue ServiceBrake01;

    /// <summary>挡位：-1 = 倒挡，0 = 空挡，1..N = 前进挡。</summary>
    public int Gear;
    public AudioValue GearRatio;
    public bool IsShifting;

    public EngineAudioFrame Engine;

    /// <summary>电机层快照（纯电/混动可用；柴油 Unknown）。</summary>
    public ElectricMotorAudioFrame Motor;

    public ServiceDoorState DoorState;
    public AudioValue DoorOpenFraction;
    /// <summary>喇叭命令保持态（level，不是边沿）。</summary>
    public bool HornHeld;
    /// <summary>左转向灯选中（不要求处于点亮半周期）。</summary>
    public bool IndicatorLeft;
    /// <summary>右转向灯选中。</summary>
    public bool IndicatorRight;
    /// <summary>双闪开启。</summary>
    public bool Hazard;

    public readonly bool IsValid => Key.IsValid;
}

/// <summary>车辆声音离散事件种类。持续声读快照，瞬态读事件。</summary>
public enum VehicleAudioEventKind : byte {
    None = 0,

    /// <summary>服务门开始打开（门联锁拒绝的请求不会产生该事件）。</summary>
    DoorOpening = 1,

    /// <summary>服务门开始关闭。</summary>
    DoorClosing = 2,

    /// <summary>喇叭按下（持续声仍以快照 <see cref="VehicleAudioFrame.HornHeld"/> 为准）。</summary>
    HornStart = 3,

    /// <summary>喇叭松开。</summary>
    HornEnd = 4,

    /// <summary>挡位变化（<see cref="VehicleAudioEvent.IntPayload"/> = 新挡位）。</summary>
    GearChanged = 5,

    /// <summary>
    /// 车辆与其它刚体接触（<see cref="VehicleAudioEvent.FloatPayload"/> = 接触相对速度 m/s）。
    /// 控制器按原版阈值/冷却选择 crash 变体。
    /// </summary>
    Crash = 7,

    /// <summary>重生/传送/世界重置：丢弃此前瞬态，重建平滑基准。</summary>
    Discontinuity = 6,
}

/// <summary>有界事件包：由声源在步末产生，控制器在主线程消费。</summary>
public struct VehicleAudioEvent {
    public AudioEntityKey Key;
    public ulong Sequence;
    public double TimeSeconds;
    public VehicleAudioEventKind Kind;
    /// <summary>事件相关整数（挡位、门状态等）。</summary>
    public int IntPayload;
    /// <summary>事件相关浮点（门开度等）。</summary>
    public float FloatPayload;
}

/// <summary>
/// 每车有界事件队列。满时丢弃低优先级瞬态并记录溢出计数；门/喇叭的持续状态仍由快照每帧校正，
/// 因此即使丢失 HornEnd 也不会让喇叭永久鸣响（控制器以 <see cref="VehicleAudioFrame.HornHeld"/>
/// 为权威）。
/// </summary>
public sealed class VehicleAudioEventQueue {
    private readonly VehicleAudioEvent[] _items;
    private int _head;
    private int _count;

    public VehicleAudioEventQueue(int capacity = 32) {
        if (capacity < 4) {
            capacity = 4;
        }
        _items = new VehicleAudioEvent[capacity];
    }

    public int Capacity => _items.Length;

    public int Count => _count;

    public long OverflowCount { get; private set; }

    public void Clear() {
        _head = 0;
        _count = 0;
    }

    /// <summary>入队；队列满时丢弃最旧的 GearChanged 以给高优先级事件让位，否则丢弃新事件。</summary>
    public bool TryEnqueue(in VehicleAudioEvent item) {
        if (_count == _items.Length) {
            OverflowCount++;
            if (item.Kind is VehicleAudioEventKind.DoorOpening or VehicleAudioEventKind.DoorClosing
                or VehicleAudioEventKind.HornStart or VehicleAudioEventKind.HornEnd
                or VehicleAudioEventKind.Discontinuity) {
                DropOldestGearChange();
            }
            if (_count == _items.Length) {
                return false;
            }
        }
        int tail = (_head + _count) % _items.Length;
        _items[tail] = item;
        _count++;
        return true;
    }

    public bool TryDequeue(out VehicleAudioEvent item) {
        if (_count == 0) {
            item = default;
            return false;
        }
        item = _items[_head];
        _head = (_head + 1) % _items.Length;
        _count--;
        return true;
    }

    private void DropOldestGearChange() {
        for (int i = 0; i < _count; i++) {
            int index = (_head + i) % _items.Length;
            if (_items[index].Kind != VehicleAudioEventKind.GearChanged) {
                continue;
            }
            // Shift everything after it one slot towards the head, then shrink.
            for (int j = i; j < _count - 1; j++) {
                _items[(_head + j) % _items.Length] = _items[(_head + j + 1) % _items.Length];
            }
            _count--;
            return;
        }
    }
}

/// <summary>
/// 内燃机声学派生量。它们是当前简化柴油机输出的**声学代理**，不是燃油质量流量：
/// 燃烧负载用“驱动 + 怠速调速器”相对当前转速的全负荷上限，反拖负载用负净扭矩，
/// 排气制动单独成层。下坡反拖时净扭矩大且为负，燃烧层必须保持低值，不能用 |扭矩| 增强燃烧。
/// </summary>
public static class EngineAudioDerivation {
    public const float Epsilon = 1e-3f;

    /// <summary>Tcomb = max(0, DriveTorque + GovernorTorque)，N·m。</summary>
    public static float CombustionTorqueNm(in EngineAudioFrame frame) {
        return MathF.Max(0f, frame.DriveTorqueNm.OrZero + frame.GovernorTorqueNm.OrZero);
    }

    /// <summary>Lcomb = clamp(Tcomb / max(Tavailable, ε), 0, 1)。怠速时调速器补偿仍算燃烧。</summary>
    public static float CombustionLoad01(in EngineAudioFrame frame) {
        float available = MathF.Max(frame.AvailableTorqueNm.OrZero, Epsilon);
        return Clamp01(CombustionTorqueNm(frame) / available);
    }

    /// <summary>Loverrun = clamp(max(0, -OutputTorque) / TdragReference, 0, 1)。</summary>
    public static float OverrunLoad01(in EngineAudioFrame frame, float dragReferenceNm) {
        float reference = MathF.Max(dragReferenceNm, Epsilon);
        return Clamp01(MathF.Max(0f, -frame.OutputTorqueNm.OrZero) / reference);
    }

    /// <summary>Lexhaust = clamp(ExhaustBrakeTorque / TexhaustReference, 0, 1)。</summary>
    public static float ExhaustBrakeLoad01(in EngineAudioFrame frame, float referenceNm) {
        float reference = MathF.Max(referenceNm, Epsilon);
        return Clamp01(frame.ExhaustBrakeTorqueNm.OrZero / reference);
    }

    /// <summary>Pshaft = OutputTorque × (2π × Rpm / 60)，W，带符号。</summary>
    public static float ShaftPowerW(in EngineAudioFrame frame) {
        float rpm = MathF.Max(frame.Rpm.OrZero, 0f);
        return frame.OutputTorqueNm.OrZero * (2f * MathF.PI * rpm / 60f);
    }

    /// <summary>把线性幅度转成 Godot 的 VolumeDb；静音返回 -80 dB 而不是 -inf。</summary>
    public static float LinearToDb(float gain) {
        return gain <= 1e-4f ? -80f : 20f * MathF.Log10(gain);
    }

    public static float DbToLinear(float db) {
        return MathF.Pow(10f, db / 20f);
    }

    public static float Clamp01(float value) {
        if (!float.IsFinite(value)) {
            return 0f;
        }
        return value < 0f ? 0f : value > 1f ? 1f : value;
    }
}
