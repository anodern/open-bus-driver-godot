using System.Collections.Generic;
using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// 气压制动系统：把脚刹踏板当作“压力(bar)命令”，模拟储气筒、制动阀建压/释压速率、
/// 载荷感知前后轴分配、弹簧驻车制动（失压自动抱死）与挂车从动制动。
///
/// <para><b>为什么是压力而不是扭矩</b>：重型车制动踏板通过双回路制动阀给各轴制动气室一个压力，
/// 压力经凸轮/盘式制动器变成轮端制动扭矩。压力有建立/释放速率，所以重车踩刹车会“慢半拍”；
/// 储气筒容量有限，连续制动会消耗空气，空压机再慢慢补气；压力过低时弹簧驻车制动自动抱死。
/// 这些特性是旧版“踏板→扭矩直接插值”模型表现不出来的。</para>
///
/// <para><b>轮端扭矩映射</b>：
/// 服务制动 = 2 × 轴份额 × 压力比例 × <see cref="VehiclePreset.MaxBrakeTorque"/> × 轴制动系数。
/// 系数 2 的含义：<see cref="BrakeSystemPreset.FrontBrakeShare"/>=0.5（前后各半）时，
/// 每个车轮都获得其额定 <see cref="VehiclePreset.MaxBrakeTorque"/>；前轴份额越大，前轮越高。
/// 轴向分配先按固定 <see cref="BrakeSystemPreset.FrontBrakeShare"/> 分前后，再按
/// <see cref="BrakeSystemPreset.LoadSensingProportioning"/> 用实际轴荷修正（后轴减载 → 少给后轮压力，
/// 防止后轮先抱死）。</para>
///
/// <para><b>签名兼容</b>：<see cref="Update"/> 保持 (brakeInput, handbrakeInput, axles, dt)，
/// 挂车/牵引车共用；挂车通过 <see cref="VehiclePreset.IsTrailer"/> 使用均分逻辑，
/// 由 <c>TrailerHitchModule</c> 每帧复制牵引车制动输入。</para>
///
/// <para><b>调参</b>：制动太“硬” → 降 <see cref="BrakeSystemPreset.ApplyRateBarPerSecond"/>；
/// 制动距离太长 → 增大 <see cref="VehiclePreset.MaxBrakeTorque"/> 或
/// <see cref="BrakeSystemPreset.MaxServicePressureBar"/>；前轮抱死太早 → 降
/// <see cref="BrakeSystemPreset.FrontBrakeShare"/> 或调 <see cref="BrakeSystemPreset.LoadSensingStrength"/>。</para>
/// </summary>
public sealed class BrakeController {
    private readonly VehiclePreset _preset;
    private readonly BrakeSystemPreset _air;

    private float _serviceBar;        // 制动管路压力（bar，尚未按储气筒余量限制）
    private float _reservoirBar;      // 储气筒压力（bar）
    private float _springFraction;    // 弹簧驻车制动施加程度 [0..1]
    private float _legacyPressure;    // AirBrakes=false 时的归一化踏板压力

    /// <summary>旧接口：归一化制动压力 [0..1]（气压模式 = 实际管路压力 / 最大服务压力）。</summary>
    public float Pressure => _air.AirBrakes
        ? (_air.MaxServicePressureBar > 1e-3f ? BrakePressureBar / _air.MaxServicePressureBar : 0f)
        : _legacyPressure;

    /// <summary>实际作用到制动气室的服务制动压力 (bar)，受储气筒余量限制。</summary>
    public float BrakePressureBar { get; private set; }

    /// <summary>储气筒压力 (bar)。</summary>
    public float ReservoirPressureBar => _reservoirBar;

    /// <summary>制动系统是否使用气压模型。</summary>
    public bool AirBrakesEnabled => _air.AirBrakes;

    /// <summary>低压报警（储气筒压力低于阈值）。</summary>
    public bool LowPressureWarning => _air.AirBrakes && _reservoirBar < _air.MinimumWarningPressureBar;

    /// <summary>
    /// 驻车制动手柄请求（由 <see cref="VehicleDrivingSystems"/> 在 ParkingBrakeToggle 时翻转；
    /// 气压不足时即使未请求弹簧制动也会自动抱死）。
    /// </summary>
    public bool ParkingBrakeRequested { get; set; }

    /// <summary>弹簧驻车制动实际施加程度 [0..1]（0 = 完全释放，1 = 完全抱死）。</summary>
    public float SpringBrakeFraction => _springFraction;

    /// <summary>弹簧驻车制动是否已抱死（HUD/Aids 用）。</summary>
    public bool ParkingBrakeEngaged => _springFraction > 0.15f;

    /// <summary>本车的制动系统配置（只读，供 HUD/测试查询）。</summary>
    public BrakeSystemPreset Settings => _air;

    /// <summary>储气筒额定压力 (bar)。等价于 <see cref="BrakeSystemPreset.NominalPressureBar"/>。</summary>
    public float NominalPressureBar => Mathf.Max(_air.NominalPressureBar, 0f);

    // ---- 电动空压机（P1：docs/electrified-powertrain-impl.md §5.4）----
    //
    // 柴油车空压机由发动机常驱动：供电恒可用、储气筒始终朝额定压力恢复（改造前的行为）。
    // 纯电车空压机是电附件：只有 HV/低压供电可用时才补气、且要计入附件功耗（由适配器读取
    // CompressorPowerKw 记入 Electric.BeginStep 的附件负载），不得“只补气不耗电”。
    //
    // 参数默认值 = 开发纯电 profile（ElectrifiedPowertrainPreset.Accessories）的标定值；适配器可以
    // 从 ElectrifiedPowertrainPreset.AirCompressorKw / CompressorOnPressureBar / CompressorOffPressureBar
    // 覆盖下列公开字段。默认值同时保证柴油（供电恒可用）的补气行为与改造前完全一致。

    /// <summary>空压机电机额定电功率 (kW，直流母线)。默认 3.5 kW（开发 profile 的 AirCompressorKw）。</summary>
    public float AirCompressorKw = 3.5f;

    /// <summary>补气起始压力 (bar)：储气筒低于此值请求补气。默认 7.4 bar。</summary>
    public float CompressorOnPressureBar = 7.4f;

    /// <summary>补气停止压力 (bar)：达到/超过此值空压机卸载。默认 8.1 bar。</summary>
    public float CompressorOffPressureBar = 8.1f;

    private bool _compressorPowerAvailable = true;
    private bool _compressorRunning = true;

    /// <summary>空压机供电是否可用（默认 true = 柴油机常驱动 / 无新能源配置时的原行为）。</summary>
    public bool CompressorPowerAvailable => _compressorPowerAvailable;

    /// <summary>
    /// 本步空压机是否实际在补气：供电可用、迟滞状态闭合且储气筒未到额定压力（到额定压力后
    /// 卸载，不再耗电）。只有此时 <see cref="CompressorPowerKw"/> 才大于 0。
    /// </summary>
    public bool CompressorActive { get; private set; }

    /// <summary>本步空压机实际电功率 (kW，直流母线)；未运行/未补气时为 0。</summary>
    public float CompressorPowerKw { get; private set; }

    /// <summary>
    /// 气压是否低于补气起始压力（需求侧判断，与供电是否可用无关）：为 true 表示“需要补气”。
    /// 供电不可用时该值仍可为 true，但空压机不会运行、不会补气。
    /// </summary>
    public bool CompressorNeedsCharge { get; private set; }

    /// <summary>
    /// 设置空压机供电是否可用（纯电 = HV Ready / 低压电源可用，由适配器每步调用）。
    /// 默认 true：柴油（发动机常驱动）行为不变。不可用时停止补气（已储气仍可用于制动），
    /// 恢复供电后按迟滞状态继续补气。
    /// </summary>
    public void SetCompressorPowerAvailable(bool available) {
        _compressorPowerAvailable = available;
    }

    private readonly List<float> _serviceTorquePerWheel = new();
    private bool[] _frontMask = System.Array.Empty<bool>();
    private float[] _axleShare = System.Array.Empty<float>();

    /// <summary>
    /// 本步各轮“服务制动摩擦扭矩需求”(N·m)，**ABS 之前**、不含驻车与缓速器：
    /// 下标 = <c>VehicleController.GetWheels()</c> 顺序（逐轴 left, right）。
    /// 纯电适配器用它把踏板需求拆分给回收与摩擦制动（回收介入时相应减少摩擦扭矩）。
    /// </summary>
    public IReadOnlyList<float> ServiceBrakeTorquePerWheel => _serviceTorquePerWheel;

    /// <summary>本步全部车轮服务制动摩擦扭矩需求之和 (N·m，ABS 前、不含驻车/缓速器)。</summary>
    public float ServiceBrakeTorqueTotal { get; private set; }

    public BrakeController(VehiclePreset preset) {
        _preset = preset;
        _air = preset?.BrakeSystem ?? new BrakeSystemPreset();
        _reservoirBar = Mathf.Max(_air.NominalPressureBar, 0f);
    }

    /// <summary>重置空气系统（储气筒充满、管路排空、弹簧制动释放）。测试/重生车辆时使用。</summary>
    public void ResetAirSystem() {
        _serviceBar = 0f;
        _legacyPressure = 0f;
        BrakePressureBar = 0f;
        _reservoirBar = Mathf.Max(_air.NominalPressureBar, 0f);
        _springFraction = 0f;
        ParkingBrakeRequested = false;
        _compressorRunning = true;
        CompressorActive = false;
        CompressorPowerKw = 0f;
        CompressorNeedsCharge = false;
        _serviceTorquePerWheel.Clear();
        ServiceBrakeTorqueTotal = 0f;
    }

    /// <summary>直接设置储气筒压力 (bar)，用于低气压/故障场景与无头测试。</summary>
    public void SetReservoirPressureBar(float bar) {
        _reservoirBar = Mathf.Clamp(bar, 0f, Mathf.Max(_air.NominalPressureBar * 1.2f, bar));
    }

    /// <summary>消耗储气筒压力（bar，正值），例如测试连续点刹造成气压不足。</summary>
    public void DrainReservoir(float bar) {
        _reservoirBar = Mathf.Max(0f, _reservoirBar - Mathf.Max(bar, 0f));
    }

    /// <summary>
    /// 每物理步更新气压系统并向所有轴写制动扭矩。
    /// </summary>
    /// <param name="brakeInput">脚刹踏板 [0..1]（压力命令）。</param>
    /// <param name="handbrakeInput">手刹/驻车手柄 [0..1]（模拟量，兼容旧输入）。</param>
    /// <param name="axles">运行时轴列表（可为空：仅推进气压状态，测试复位用）。</param>
    /// <param name="dt">物理步长 (s)。</param>
    public void Update(float brakeInput, float handbrakeInput, List<VehicleAxle> axles, float dt) {
        if (dt <= 1e-6f) {
            return;
        }

        float brake = Mathf.Clamp(brakeInput, 0f, 1f);
        float hand = Mathf.Clamp(handbrakeInput, 0f, 1f);
        float maxService = Mathf.Max(_air.MaxServicePressureBar, 1e-3f);

        if (_air.AirBrakes) {
            UpdateAirSystem(brake, dt);
        } else {
            // 兼容模式：踏板 → 归一化压力一阶滞后（旧行为），无储气筒/弹簧逻辑。
            _reservoirBar = Mathf.Max(_air.NominalPressureBar, 0f);
            float tau = Mathf.Max(_preset?.BrakeResponseTime ?? 0.15f, 1e-3f);
            _legacyPressure = Mathf.Lerp(_legacyPressure, brake, 1f - Mathf.Exp(-dt / tau));
            BrakePressureBar = _legacyPressure * maxService;
            AdvanceSpringBrake(ParkingBrakeRequested, dt);
            // 兼容模式没有气压/空压机模型：不上报补气运行或功耗。
            _compressorRunning = false;
            CompressorActive = false;
            CompressorPowerKw = 0f;
            CompressorNeedsCharge = false;
        }

        ApplyToAxles(hand, axles, maxService);
    }

    private void UpdateAirSystem(float brake, float dt) {
        float nominal = Mathf.Max(_air.NominalPressureBar, 1e-3f);

        // ---- 空压机迟滞控制（P1 电动空压机；柴油供电恒可用 ⇒ 与原行为一致）----
        // 低于 CompressorOnPressureBar 请求补气，达到 CompressorOffPressureBar 卸载，两者之间保持
        // 上一状态（迟滞）。只有供电可用时才会真正补气并耗电。
        // 注意默认值：额定储气压力 8.0 bar 低于默认卸载压力 8.1 bar，所以储气筒在逻辑上永远到不了
        // 卸载点，空压机在“低于额定压力”时持续补气 —— 这与改造前无条件的 MoveToward(额定压力)
        // 完全一致，柴油动力学不回归。若 profile 抬高额定压力或降低卸载压力，迟滞会正常启停。
        float onBar = Mathf.Max(CompressorOnPressureBar, 0f);
        float offBar = Mathf.Max(CompressorOffPressureBar, onBar + 0.01f);
        if (_reservoirBar >= offBar) {
            _compressorRunning = false;
        } else if (_reservoirBar < onBar) {
            _compressorRunning = true;
        }
        CompressorNeedsCharge = _reservoirBar < onBar;
        // 储气筒到额定压力后空压机卸载（不再补气、不再耗电）；低于额定压力才继续。
        CompressorActive = _compressorRunning && _compressorPowerAvailable && _reservoirBar < nominal;
        CompressorPowerKw = CompressorActive ? Mathf.Max(AirCompressorKw, 0f) : 0f;

        // ---- 空压机补气：只有供电可用且处于补气状态才恢复储气筒压力 ----
        if (_compressorRunning && _compressorPowerAvailable) {
            _reservoirBar = Mathf.MoveToward(_reservoirBar, nominal,
                Mathf.Max(_air.CompressorRateBarPerSecond, 0f) * dt);
        }

        // ---- 管路压力按 apply/release 速率跟随踏板命令，并受储气筒可用气压约束 ----
        float available = Mathf.Max(0f, _reservoirBar - Mathf.Max(_air.ServicePressureSafetyMarginBar, 0f));
        float targetBar = Mathf.Min(brake * Mathf.Max(_air.MaxServicePressureBar, 0f), available);
        float previous = _serviceBar;
        float rate = targetBar > _serviceBar
            ? Mathf.Max(_air.ApplyRateBarPerSecond, 0f)
            : Mathf.Max(_air.ReleaseRateBarPerSecond, 0f);
        _serviceBar = Mathf.MoveToward(_serviceBar, targetBar, rate * dt);

        // ---- 建压消耗压缩空气（释放时排入大气，不再回收）----
        if (_serviceBar > previous && _air.ReservoirConsumptionPerBar > 0f) {
            _reservoirBar = Mathf.Max(0f,
                _reservoirBar - (_serviceBar - previous) * _air.ReservoirConsumptionPerBar);
        }

        // ---- 储气筒余量限制 + 继动阀一阶滞后得到气室实际作用压力 ----
        float clampedChamberTarget = Mathf.Min(_serviceBar,
            Mathf.Max(0f, _reservoirBar - Mathf.Max(_air.ServicePressureSafetyMarginBar, 0f)));
        float relayLag = Mathf.Max(_air.RelayValveLagSeconds, 0f);
        if (relayLag > 1e-4f) {
            float alpha = 1f - Mathf.Exp(-dt / relayLag);
            BrakePressureBar = Mathf.Lerp(BrakePressureBar, clampedChamberTarget, alpha);
        } else {
            BrakePressureBar = clampedChamberTarget;
        }

        // ---- 弹簧驻车制动：手柄请求或储气筒压力不足时抱死（fail-safe）----
        bool springWanted = ParkingBrakeRequested
                            || _reservoirBar < _air.ParkingBrakeReleasePressureBar;
        AdvanceSpringBrake(springWanted, dt);
    }

    private void AdvanceSpringBrake(bool requested, float dt) {
        float applyTime = Mathf.Max(_air.SpringBrakeApplySeconds, 0.02f);
        float releaseTime = Mathf.Max(_air.SpringBrakeReleaseSeconds, 0.02f);
        float delta = requested ? dt / applyTime : -dt / releaseTime;
        _springFraction = Mathf.Clamp(_springFraction + delta, 0f, 1f);
    }

    /// <summary>
    /// 计算并写入每轴左右轮的制动扭矩：服务制动写入 <see cref="WheelController.BrakeTorque"/>，
    /// 手刹/弹簧驻车写入独立的 <see cref="WheelController.ParkingBrakeTorque"/>（总阻转扭矩不变，
    /// 但 ABS/ESC 只能调节服务通道，驻车安全通道保持独立）。同时记录 ABS 前的逐轮服务需求。
    /// 挂车与无转向轴的车全部按轴均分；牵引车按 FrontBrakeShare + 载荷感知比例阀分配。
    /// </summary>
    private void ApplyToAxles(float handbrake, List<VehicleAxle> axles, float maxService) {
        _serviceTorquePerWheel.Clear();
        ServiceBrakeTorqueTotal = 0f;
        if (axles == null || axles.Count == 0) {
            return;
        }

        float pressureFraction = Mathf.Clamp(BrakePressureBar / maxService, 0f, 1f);
        float parkFraction = Mathf.Max(handbrake, _springFraction);
        float baseBrakeTorque = Mathf.Max(_preset?.MaxBrakeTorque ?? 0f, 0f);
        float handbrakeTorque = Mathf.Max(_preset?.HandbrakeTorque ?? 0f, 0f);
        bool trailer = _preset != null && _preset.IsTrailer;
        bool legacy = !_air.AirBrakes;

        int count = axles.Count;
        if (_frontMask.Length != count) {
            _frontMask = new bool[count];
            _axleShare = new float[count];
        }

        // 前轴组：仅取正向转向的前轴（排除后随动反相转向轴 SteerCoefficient < 0）；
        // 没有前转向轴时（挂车、全驱车）不区分前后。
        int frontCount = 0;
        for (int i = 0; i < count; i++) {
            bool isFront = !trailer && axles[i].Preset.IsSteering && axles[i].Preset.SteerCoefficient > 0f;
            _frontMask[i] = isFront;
            if (isFront) {
                frontCount++;
            }
        }

        if (legacy) {
            // 兼容模式：旧式“每轮 = 压力 × 最大扭矩 × 轴系数”，不做 2× 份额缩放。
            float serviceTotal = 0f;
            foreach (VehicleAxle axle in axles) {
                float service = Mathf.Max(_legacyPressure * baseBrakeTorque
                                          * Mathf.Max(axle.Preset.BrakeCoefficient, 0f), 0f);
                float park = Mathf.Max(parkFraction * handbrakeTorque
                                       * Mathf.Max(axle.Preset.HandbrakeCoefficient, 0f), 0f);
                axle.Left.BrakeTorque = service;
                axle.Right.BrakeTorque = service;
                axle.Left.ParkingBrakeTorque = park;
                axle.Right.ParkingBrakeTorque = park;
                _serviceTorquePerWheel.Add(service);
                _serviceTorquePerWheel.Add(service);
                serviceTotal += service + service;
            }
            ServiceBrakeTorqueTotal = serviceTotal;
            return;
        }

        // ---- 轴向份额（沿左右各轮共享；sum(share)=1）----
        float[] share = _axleShare;
        if (trailer || frontCount == 0) {
            // 挂车 / 无转向轴：各轴平均分配
            float equal = 1f / count;
            for (int i = 0; i < count; i++) {
                share[i] = equal;
            }
        } else {
            float frontShare = Mathf.Clamp(_air.FrontBrakeShare, 0f, 1f);
            int rearCount = count - frontCount;

            // 载荷感知比例阀：按后轴实际载荷 / 额定后轴载荷修正后轴份额，再归一化。
            float rearLoad = 0f;
            for (int i = 0; i < count; i++) {
                if (!_frontMask[i]) {
                    rearLoad += Mathf.Max(axles[i].Load, 0f);
                }
            }
            float loadFactor = 1f;
            if (_air.LoadSensingProportioning && _air.LoadSensingStrength > 0f && rearLoad > 1f) {
                float nominalRearLoad = EstimateNominalRearLoad(axles, _frontMask);
                if (nominalRearLoad > 1f) {
                    // 后轴实际载荷偏离额定值 → 后轴份额相应增减，强度由 LoadSensingStrength 控制
                    float ratio = Mathf.Clamp(rearLoad / nominalRearLoad, 0.5f, 1.15f);
                    loadFactor = Mathf.Lerp(1f, ratio, Mathf.Clamp(_air.LoadSensingStrength, 0f, 1f));
                }
            }

            float sensedRear = Mathf.Max(1f - frontShare, 0f) * loadFactor;
            float sum = frontShare + sensedRear;
            if (sum < 1e-4f) {
                frontShare = 1f;
                sensedRear = 0f;
                sum = 1f;
            }
            float frontPer = frontShare / sum / frontCount;
            float rearPer = rearCount > 0 ? sensedRear / sum / rearCount : 0f;
            for (int i = 0; i < count; i++) {
                share[i] = _frontMask[i] ? frontPer : rearPer;
            }
        }

        float airServiceTotal = 0f;
        for (int i = 0; i < count; i++) {
            VehicleAxle axle = axles[i];
            // count × 轴份额：均分时每轴均获 1.0 × MaxBrakeTorque（2 轴保持 2×share，3 轴挂车/客车不再缩水）。
            // 对非均分多轴限制单轴放大倍率上限，防止 3 轴车单前轴拿到过高比例过早抱死。
            float axleScale = count * share[i];
            if (count > 2) {
                axleScale = Mathf.Min(axleScale, 1.35f);
            }
            float servicePerWheel = Mathf.Max(axleScale * pressureFraction * baseBrakeTorque
                                              * Mathf.Max(axle.Preset.BrakeCoefficient, 0f), 0f);
            float park = Mathf.Max(parkFraction * handbrakeTorque
                                   * Mathf.Max(axle.Preset.HandbrakeCoefficient, 0f), 0f);
            // 服务制动与弹簧驻车分通道写入：总阻转扭矩与旧实现一致（旧实现把两者相加写 BrakeTorque），
            // 但 ABS 只能调服务通道，驻车弹簧制动保持独立安全语义。
            axle.Left.BrakeTorque = servicePerWheel;
            axle.Right.BrakeTorque = servicePerWheel;
            axle.Left.ParkingBrakeTorque = park;
            axle.Right.ParkingBrakeTorque = park;
            _serviceTorquePerWheel.Add(servicePerWheel);
            _serviceTorquePerWheel.Add(servicePerWheel);
            airServiceTotal += servicePerWheel + servicePerWheel;
        }
        ServiceBrakeTorqueTotal = airServiceTotal;
    }

    /// <summary>
    /// 由质量/质心/轴位估计“额定后轴载荷”(N)：用于载荷感知比例阀的参考值。
    /// 把转向轴视为前组、其余视为后组，用两组平均 Z 与质心 Z 的杠杆关系分配总重。
    /// </summary>
    private float EstimateNominalRearLoad(List<VehicleAxle> axles, bool[] frontMask) {
        float totalWeight = Mathf.Max(_preset?.Mass ?? 0f, 1f) * 9.81f;
        float zCom = _preset?.CenterOfMass.Z ?? 0f;

        float frontZ = 0f;
        int frontCount = 0;
        float rearZ = 0f;
        int rearCount = 0;
        for (int i = 0; i < axles.Count; i++) {
            if (frontMask[i]) {
                frontZ += axles[i].Preset.PositionZ;
                frontCount++;
            } else {
                rearZ += axles[i].Preset.PositionZ;
                rearCount++;
            }
        }
        if (frontCount == 0 || rearCount == 0) {
            return totalWeight * 0.5f;
        }
        frontZ /= frontCount;
        rearZ /= rearCount;
        float span = frontZ - rearZ;
        if (Mathf.Abs(span) < 0.2f) {
            return totalWeight * 0.5f;
        }
        // 质心越靠后，后轴分担越多（杠杆比）。
        float frontFraction = Mathf.Clamp((zCom - rearZ) / span, 0.2f, 0.8f);
        return totalWeight * (1f - frontFraction);
    }
}
