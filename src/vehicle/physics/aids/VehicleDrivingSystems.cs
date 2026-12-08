using System.Collections.Generic;
using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// 每物理步运行的电子驾驶辅助与辅助制动：逐轮 ABS、ASR 驱动防滑、可选 ESC 车身稳定、
/// 发动机排气制动、多挡缓速器与弹簧驻车制动开关。
///
/// <para><b>调用位置</b>：由 <see cref="VehicleController"/> 在 <see cref="BrakeController.Update"/>
/// 之后、<c>WheelController.Step</c> 之前调用，因此本类可以直接改写本帧各轮的
/// <see cref="WheelController.BrakeTorque"/>、<see cref="WheelController.RegenTorque"/> 与
/// <see cref="WheelController.MotorTorque"/>。<see cref="WheelController.ParkingBrakeTorque"/> 是
/// 独立的弹簧驻车安全通道，本类任何环节都不会缩放它。所有开关都来自
/// <see cref="VehiclePreset.DrivingAids"/>；全部关闭时本类只清零遥测标志，不改动任何扭矩 ——
/// 即回到纯机械行为。</para>
///
/// <para><b>ABS 原理</b>：制动时轮胎纵向滑移率超过峰值附着附近（约 0.12）后，附着系数反而下降、
/// 且失去侧向导向能力，所以 ABS 用“卸压—保压—加压”循环把滑移率控制在目标值附近。本实现
/// 用 <see cref="WheelController.SlipRatio"/>（原始纵向滑移率）做阈值判断，逐轮乘一个 0..1 的
/// 压力系数：超过目标+滞回 → 按 AbsReleaseRate 快速卸压；低于目标-滞回 → 按 AbsApplyRate 缓慢回压。</para>
///
/// <para><b>ASR 原理</b>：驱动轮滑移（加速时轮速高于车速）超过目标时，先削减驱动扭矩，仍打滑则
/// 对空转轮施加制动，等效于差速锁/发动机扭矩限制。</para>
///
/// <para><b>缓速器</b>：在驱动轮上施加与挡位、车速相关的减速扭矩；车速越低效果越弱
/// （液力缓速器低速几乎无制动力），到 <see cref="DrivingAidsPreset.RetarderMinSpeedMs"/> 以下自动退出。</para>
/// </summary>
public sealed class VehicleDrivingSystems {
    private readonly VehicleController _vehicle;
    private readonly VehiclePreset _preset;
    private readonly DriverAidState _aids;
    private readonly DrivingAidsPreset _aidsPreset;
    private readonly List<WheelController> _wheels = new();
    private readonly List<WheelController> _drivenWheels = new();
    private readonly List<WheelController> _frontWheels = new();
    private readonly float[] _absModifier;
    private readonly float _wheelbase;

    private bool _parkingRequested;
    private bool _engineBrakeSwitch;

    /// <summary>
    /// Gameplay/service hook: force the spring parking brake request as a state (route stop service).
    /// Unlike <see cref="VehicleCommandState.ParkingBrakeToggle"/> this is not an edge; the next
    /// <see cref="Update"/> picks it up and the player can still toggle the brake normally afterwards.
    /// </summary>
    public void SetParkingBrakeRequested(bool engaged) => _parkingRequested = engaged;

    /// <summary>驻车制动手柄是否处于请求状态（HUD/测试可读）。</summary>
    public bool ParkingBrakeRequested => _parkingRequested;

    /// <summary>排气制动开关是否打开（HUD/测试可读）。</summary>
    public bool EngineBrakeSwitch => _engineBrakeSwitch;

    /// <summary>
    /// ABS 当前作用于该轮的制动压力系数 [0..1]（1 = 未干预）。诊断/HUD 用；索引与
    /// <see cref="VehicleController.GetWheels"/> 一致（每轴先左后右）。
    /// </summary>
    public float AbsModifierAt(int wheelIndex) =>
        wheelIndex >= 0 && wheelIndex < _absModifier.Length ? _absModifier[wheelIndex] : 1f;

    public VehicleDrivingSystems(VehicleController vehicle, VehiclePreset preset, DriverAidState aids) {
        _vehicle = vehicle;
        _preset = preset;
        _aids = aids;
        _aidsPreset = preset?.DrivingAids ?? new DrivingAidsPreset();
        _aids.RetarderLevelCount = Mathf.Max(_aidsPreset.RetarderLevels, 0);

        if (vehicle != null) {
            IReadOnlyList<WheelController> wheels = vehicle.GetWheels();
            _wheels.AddRange(wheels);
            IReadOnlyList<VehicleAxle> axles = vehicle.Axles;
            float frontZ = 0f;
            int frontCount = 0;
            float rearZ = 0f;
            int rearCount = 0;
            foreach (VehicleAxle axle in axles) {
                if (axle.Preset.IsPowered) {
                    _drivenWheels.Add(axle.Left);
                    _drivenWheels.Add(axle.Right);
                }
                if (axle.Preset.IsSteering && axle.Preset.SteerCoefficient > 0f) {
                    _frontWheels.Add(axle.Left);
                    _frontWheels.Add(axle.Right);
                    frontZ += axle.Preset.PositionZ;
                    frontCount++;
                } else if (!axle.Preset.IsSteering) {
                    rearZ += axle.Preset.PositionZ;
                    rearCount++;
                }
            }
            if (frontCount > 0 && rearCount > 0) {
                _wheelbase = Mathf.Max(Mathf.Abs(frontZ / frontCount - rearZ / rearCount), 1f);
            } else {
                _wheelbase = 3.6f;
            }
        }
        _wheelbase = Mathf.Max(_wheelbase, 1f);
        _absModifier = new float[_wheels.Count];
        for (int i = 0; i < _absModifier.Length; i++) {
            _absModifier[i] = 1f;
        }
    }

    /// <summary>推进一个物理步的辅助系统。</summary>
    /// <param name="input">模拟输入（油门/制动/手刹）。</param>
    /// <param name="commands">边沿命令（缓速器/排气制动/驻车制动开关）。</param>
    /// <param name="forwardSpeed">纵向车速 (m/s，带符号)。</param>
    /// <param name="dt">物理步长 (s)。</param>
    public void Update(VehicleInputState input, VehicleCommandState commands, float forwardSpeed, float dt) {
        if (dt <= 1e-6f) {
            return;
        }
        _aids.BeginStep();

        float speedAbs = Mathf.Abs(forwardSpeed);
        float idleRpm = _preset?.Engine?.IdleRpm ?? 600f;
        float maxBrakeTorque = Mathf.Max(_preset?.MaxBrakeTorque ?? 16000f, 0f);
        BrakeController brakes = _vehicle?.Brakes;
        Powertrain powertrain = _vehicle?.Powertrain;

        // ---- 气压系统遥测：从 BrakeController 同步到共享 Aids 契约 ----
        if (brakes != null) {
            _aids.BrakePressureBar = brakes.BrakePressureBar;
            _aids.ReservoirPressureBar = brakes.ReservoirPressureBar;
            _aids.LowPressureWarning = brakes.LowPressureWarning;
        }

        // ---- 驻车弹簧制动开关（边沿翻转；缺压时 BrakeController 会自动抱死）----
        if (commands.ParkingBrakeToggle) {
            _parkingRequested = !_parkingRequested;
        }
        if (brakes != null) {
            brakes.ParkingBrakeRequested = _parkingRequested;
        }
        _aids.ParkingBrakeEngaged = _parkingRequested || (brakes != null && brakes.ParkingBrakeEngaged);

        // ---- 排气制动：开关 + 收油 + 有车速时生效（引擎侧下一帧真正出力）----
        if (commands.EngineBrakeToggle && _aidsPreset.EngineBrakeEnabled) {
            _engineBrakeSwitch = !_engineBrakeSwitch;
        }
        bool engineBrakeProducing = _engineBrakeSwitch
                                    && _aidsPreset.EngineBrakeEnabled
                                    && input.Throttle < 0.05f
                                    && speedAbs > _aidsPreset.ExhaustBrakeMinSpeedMs;
        powertrain?.SetEngineBrakeActive(engineBrakeProducing);
        HybridPowertrain? hybrid = _vehicle?.Hybrid;
        hybrid?.SetEngineBrakeActive(engineBrakeProducing);
        float activeEngineRpm = powertrain != null
            ? powertrain.EngineRpm
            : (hybrid is { EngineRunning: true } ? hybrid.EngineRpm : 0f);
        _aids.EngineBrakeActive = engineBrakeProducing && activeEngineRpm > idleRpm * 1.1f;

        // ---- 缓速器挡位：用 Aids.RetarderLevel 作为唯一状态（外部清零/测试写入立即生效）----
        int retarderLevels = _aidsPreset.RetarderEnabled
            ? Mathf.Max(_aidsPreset.RetarderLevels, 0)
            : 0;
        _aids.RetarderLevelCount = retarderLevels;
        int level = Mathf.Clamp(_aids.RetarderLevel, 0, retarderLevels);
        if (retarderLevels > 0) {
            if (commands.RetarderUp) {
                level = Mathf.Min(level + 1, retarderLevels);
            }
            if (commands.RetarderDown) {
                level = Mathf.Max(level - 1, 0);
            }
        } else {
            level = 0;
        }
        _aids.RetarderLevel = level;

        // ---- 缓速器：先于 ABS 叠加到制动扭矩上（这样 ABS 也能调节缓速器造成的抱死趋势）----
        if (level > 0 && _drivenWheels.Count > 0) {
            float minSpeed = Mathf.Max(_aidsPreset.RetarderMinSpeedMs, 0f);
            float fullSpeed = Mathf.Max(_aidsPreset.RetarderFullEffectSpeedMs, minSpeed + 0.1f);
            float speedFactor = Mathf.Clamp((speedAbs - minSpeed) / (fullSpeed - minSpeed), 0f, 1f);
            if (speedFactor > 0f) {
                float totalTorque = Mathf.Max(_aidsPreset.RetarderMaxTorque, 0f)
                                    * (level / (float)retarderLevels)
                                    * speedFactor;
                if (totalTorque > 1f) {
                    float perWheel = totalTorque / _drivenWheels.Count;
                    foreach (WheelController wheel in _drivenWheels) {
                        wheel.BrakeTorque += perWheel;
                    }
                    _aids.RetarderActive = true;
                }
            }
        }

        // ---- ABS：逐轮调节基础制动扭矩 ----
        ApplyAbs(speedAbs, dt);

        // ---- ASR：削减驱动扭矩 / 给空转轮加制动 ----
        ApplyTractionControl(forwardSpeed);

        // ---- ESC（可选）：过度转向时制动外侧前轮 ----
        ApplyStabilityControl(forwardSpeed, speedAbs, maxBrakeTorque);
    }

    /// <summary>
    /// 逐轮 ABS：用原始纵向滑移率调节各轮制动扭矩比例，把滑移率控制在目标值附近。
    ///
    /// <para><b>回收参与（P1）</b>：抱死趋势由“总服务阻转扭矩”决定，即
    /// <see cref="WheelController.BrakeTorque"/>（摩擦/缓速器）+ <see cref="WheelController.RegenTorque"/>
    /// （电回收），两者都参与 ABS 的介入判断与滑移评估。ABS 介入时只按压力系数缩放摩擦通道
    /// <see cref="WheelController.BrakeTorque"/>，并把该轮 <see cref="WheelController.RegenTorque"/>
    /// 置 0（回收退出，由摩擦通道接管）；**不会**把刚被 ABS 卸掉的摩擦扭矩事后补回，也**不会**
    /// 缩放 <see cref="WheelController.ParkingBrakeTorque"/>（弹簧驻车是独立安全通道）。柴油车
    /// RegenTorque 恒为 0，行为与改造前一致。</para>
    /// </summary>
    private void ApplyAbs(float speedAbs, float dt) {
        bool enabled = _aidsPreset.AbsEnabled;
        float target = Mathf.Clamp(_aidsPreset.AbsSlipTarget, 0.01f, 0.5f);
        float hysteresis = Mathf.Max(_aidsPreset.AbsSlipHysteresis, 0.005f);
        int absWheelCount = 0;
        float activitySum = 0f;
        int activityCount = 0;
        float minSpeed = Mathf.Max(_aidsPreset.AbsMinSpeedMs, 1e-3f);

        for (int i = 0; i < _wheels.Count; i++) {
            WheelController wheel = _wheels[i];
            float baseTorque = Mathf.Max(wheel.BrakeTorque, 0f);   // service/friction + retarder
            float regenTorque = Mathf.Max(wheel.RegenTorque, 0f);  // electric regenerative braking
            float totalServiceTorque = baseTorque + regenTorque;
            float modifier = 1f;
            float slip = 0f;

            bool canModulate = enabled && wheel.IsGrounded && wheel.Load > 500f
                               && totalServiceTorque > _aidsPreset.AbsMinBrakeTorque;
            // Keep the vehicle-wide low-speed hand-off synchronized. A nearly stationary inner
            // tyre also exits locally, since there isn't enough patch speed for a reliable ratio.
            bool wheelEligible = canModulate && speedAbs > minSpeed
                                 && TryMeasureBrakeSlip(wheel.ForwardSpeed, wheel.AngularVelocity * wheel.Radius, out slip);
            // ABS is still holding the brake pressure below its minimum speed: hand the driver's full
            // pressure back gradually instead of dumping it in one step (see
            // DrivingAidsPreset.AbsLowSpeedHandoffSeconds — the step is what makes the nose dive hard
            // right before stopping with the service brake).
            bool lowSpeedHandoff = canModulate && !wheelEligible;
            if (wheelEligible) {
                if (slip > target + hysteresis) {
                    // 接近/已经抱死：快速卸压，让车轮恢复转动。
                    _absModifier[i] = Mathf.MoveToward(_absModifier[i],
                        Mathf.Clamp(_aidsPreset.AbsMinPressureFraction, 0f, 0.5f),
                        Mathf.Max(_aidsPreset.AbsReleaseRatePerSecond, 0f) * dt);
                } else if (slip < target - hysteresis) {
                    // 滑移率已低于目标：缓慢回压，恢复制动力。
                    _absModifier[i] = Mathf.MoveToward(_absModifier[i], 1f,
                        Mathf.Max(_aidsPreset.AbsApplyRatePerSecond, 0f) * dt);
                }
                modifier = Mathf.Clamp(_absModifier[i], 0f, 1f);
                if (slip > target) {
                    absWheelCount++;
                }
                if (modifier < 0.999f) {
                    activitySum += 1f - modifier;
                    activityCount++;
                }

                // ABS 只调节摩擦/缓速器通道；驻车弹簧制动不在此处缩放（ParkingBrakeTorque 不动）。
                wheel.BrakeTorque = Mathf.Max(baseTorque * modifier, 0f);

                // 回收退出：本步 ABS 已经介入（卸压）或滑移率超过目标时，电回收不得继续施加，
                // 由 ABS 控制的摩擦通道接管；不把被卸掉的摩擦扭矩补回来。
                if (regenTorque > 0f && (modifier < 0.999f || slip > target)) {
                    wheel.RegenTorque = 0f;
                }
            } else if (lowSpeedHandoff) {
                // Smooth ABS hand-off: ramp the pressure modifier back to the driver's full pressure
                // over AbsLowSpeedHandoffSeconds. At a standstill the ramp has finished, so the bus is
                // held at full brake pressure; while still rolling the brake force (and the pitch dive
                // / axle load transfer) rises gradually instead of stepping.
                float handoffRate = 1f / Mathf.Max(_aidsPreset.AbsLowSpeedHandoffSeconds, 0.05f);
                _absModifier[i] = Mathf.MoveToward(_absModifier[i], 1f, handoffRate * dt);
                modifier = Mathf.Clamp(_absModifier[i], 0f, 1f);
                if (modifier < 0.999f) {
                    activitySum += 1f - modifier;
                    activityCount++;
                }
                wheel.BrakeTorque = Mathf.Max(baseTorque * modifier, 0f);
            } else {
                // 未接地/未制动：复位，避免下次制动从“半压力”开始。
                _absModifier[i] = 1f;
                wheel.BrakeTorque = baseTorque;
            }
        }

        _aids.AbsWheelCount = absWheelCount;
        _aids.AbsActivity = activityCount > 0 ? activitySum / activityCount : 0f;
        _aids.AbsActive = enabled && (activityCount > 0 || absWheelCount > 0);
    }

    internal static bool TryMeasureBrakeSlip(float groundSpeed, float treadSpeed, out float slip) {
        const float minPatchSpeed = 0.5f;
        if (Mathf.Abs(groundSpeed) <= minPatchSpeed) {
            slip = 0f;
            return false;
        }
        // Positive slip means the tread is moving slower than this patch, in either travel direction.
        slip = (groundSpeed - treadSpeed) / groundSpeed;
        return true;
    }

    /// <summary>
    /// ASR 驱动防滑：驱动轮加速滑移超过目标时削减 <see cref="WheelController.MotorTorque"/>，
    /// 滑移过大再对该轮加制动。削扭比例写入 <see cref="DriverAidState.TractionCutFraction"/>。
    /// </summary>
    private void ApplyTractionControl(float forwardSpeed) {
        float maxCut = 0f;
        if (_aidsPreset.TractionControlEnabled && _drivenWheels.Count > 0) {
            float target = Mathf.Clamp(_aidsPreset.TractionSlipTarget, 0.03f, 0.6f);
            float cutRange = Mathf.Max(target * 2f, 0.05f);
            float direction = forwardSpeed >= 0f ? 1f : -1f;

            foreach (WheelController wheel in _drivenWheels) {
                if (!wheel.IsGrounded) {
                    continue;
                }
                float slip = wheel.SlipRatio;
                // 驱动打滑：轮速高于地面速度 → 滑移率与前进方向相反。
                float spin = -slip * direction;
                if (spin <= target) {
                    continue;
                }

                float over = spin - target;
                float cut = Mathf.Clamp(over / cutRange, 0f, 1f)
                            * Mathf.Clamp(_aidsPreset.TractionTorqueCut, 0f, 1f);
                wheel.MotorTorque *= 1f - cut;
                maxCut = Mathf.Max(maxCut, cut);

                // 削减发动机扭矩仍压不住空转时，直接对该轮施加制动（模拟 ASR 的制动干预）。
                if (spin > target * 1.4f) {
                    float brakeGain = Mathf.Clamp((spin - target * 1.4f) / 0.35f, 0f, 1f);
                    wheel.BrakeTorque += Mathf.Max(_aidsPreset.TractionBrakeTorque, 0f) * brakeGain;
                }
            }
        }
        _aids.TractionCutFraction = maxCut;
        _aids.TractionControlActive = maxCut > 0.01f;
    }

    /// <summary>
    /// 可选车身稳定辅助（ESC）：以“方向盘期望横摆率 vs 实际横摆率”的误差判断过度转向，
    /// 对产生反向横摆力矩的外侧前轮施加制动。默认关闭（<see cref="DrivingAidsPreset.StabilityControlEnabled"/>）。
    /// </summary>
    private void ApplyStabilityControl(float forwardSpeed, float speedAbs, float maxBrakeTorque) {
        if (!_aidsPreset.StabilityControlEnabled
            || speedAbs < _aidsPreset.StabilityMinSpeedMs
            || _frontWheels.Count == 0) {
            return;
        }

        // 用实际前轮平均转角 δ（已含速度敏感转向缩减）套入运动学自行车模型：
        //   desiredYaw = -v * tan(δ) / L（Godot +Y 正旋转 = 左转，SteerAngle > 0 = 右转）。
        // 带符号车速 forwardSpeed 自动兼容倒车时的横摆方向。
        float steerDegSum = 0f;
        foreach (WheelController wheel in _frontWheels) {
            steerDegSum += wheel.SteerAngle;
        }
        float avgSteerRad = Mathf.DegToRad(steerDegSum / _frontWheels.Count);
        float desiredYaw = -forwardSpeed * Mathf.Tan(avgSteerRad) / _wheelbase;
        // 按物理侧向附着上限（μg/v）限制目标横摆率，避免高速时追逐物理上不可能达到的横摆率。
        float maxPhysicalYaw = speedAbs > 1f ? 9.81f * 0.85f / speedAbs : 2f;
        desiredYaw = Mathf.Clamp(desiredYaw, -maxPhysicalYaw, maxPhysicalYaw);

        float actualYaw = _vehicle?.YawRate ?? 0f;
        float yawError = actualYaw - desiredYaw;
        if (Mathf.Abs(yawError) <= _aidsPreset.StabilityYawErrorThreshold) {
            return;
        }

        // 过度转向修正：正横摆误差 = 实际横摆偏左 → 前进时制动右侧前轮（-X）产生右转（-Y）力矩；倒车时相反。
        float correction = Mathf.Clamp(Mathf.Abs(yawError) * _aidsPreset.StabilityGain, 0f, 1f)
                           * maxBrakeTorque
                           * Mathf.Clamp(_aidsPreset.StabilityMaxBrakeFraction, 0f, 1f);
        if (correction <= 1f) {
            return;
        }

        float travelSign = forwardSpeed >= 0f ? 1f : -1f;
        float wantedSide = -Mathf.Sign(yawError) * travelSign;
        bool applied = false;
        foreach (WheelController wheel in _frontWheels) {
            if (!wheel.IsGrounded || Mathf.Abs(wheel.Position.X) < 0.05f) {
                continue;
            }
            if (Mathf.Sign(wheel.Position.X) == wantedSide) {
                wheel.BrakeTorque += correction;
                applied = true;
            }
        }
        _aids.StabilityControlActive = applied;
    }
}
