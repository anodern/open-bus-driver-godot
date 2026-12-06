using System;
using BusDriver.Audio;
using BusDriver.Core.Audio;
using BusDriver.Core.Vehicle.Powertrain;
using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// 玩家车辆的步末只读声学输入采集器：订阅 <see cref="VehicleController.PhysicsStepCompleted"/>，
/// 在物理步结束、遥测已发布之后把权威字段复制成 <see cref="VehicleAudioFrame"/>，并生成有序的离散
/// 事件（门开始开/关、挡位变化、喇叭按下/松开、传送/跳步 discontinuity）。
///
/// <para><b>时序</b>：该通知在 <c>UpdateTelemetry()</c> 之后、清边沿命令之前触发，因此门状态/挡位/
/// 喇叭保持态都属于同一步的最终状态；采集器绝不回写车辆或输入。</para>
///
/// <para><b>基准</b>：第一帧只建立基准，不伪造“门刚开/发动机刚启动”事件；重生/传送/序列跳变会
/// 清空待播瞬态并重新建立基准，避免旧事件在传送后补播。</para>
///
/// <para>所有字段都带 <see cref="AudioValueOrigin"/>：缺失模块（无动力总成）记为 Unavailable，
/// 而不是 0。事件队列有界，溢出计数可查。</para>
/// </summary>
public sealed class PlayerVehicleAudioSource : IDisposable {
    private readonly VehicleController _vehicle;
    private readonly VehicleAudioEventQueue _events = new(32);
    private readonly AudioEntityKey _key;

    private VehicleAudioFrame _current;
    private ulong _captureCount;
    private ulong _lastSequence;
    private bool _hasBaseline;
    private bool _disposed;
    private bool _skipTransitionsNextStep;
    private DoorState _lastDoorState;
    private int _lastGear;
    private bool _lastHorn;
    private bool _hasLastPosition;
    private Vector3 _lastPosition;
    private string _lastDiscontinuityReason = "";
    private ulong _discontinuityCount;
    private double _lastCrashSeconds = -1.0;

    public PlayerVehicleAudioSource(VehicleController vehicle, AudioEntityKey key) {
        _vehicle = vehicle ?? throw new ArgumentNullException(nameof(vehicle));
        _key = key.IsValid ? key : DeriveKey(vehicle, key);
        _vehicle.PhysicsStepCompleted += OnPhysicsStep;
        _vehicle.BodyEntered += OnBodyEntered;
    }

    /// <summary>本车稳定声音实体键（无效输入会在构造时派生一个合法键）。</summary>
    public AudioEntityKey Key => _key;

    /// <summary>最近一次成功采集的帧（未采集前 <see cref="VehicleAudioFrame.IsValid"/> = false）。</summary>
    public VehicleAudioFrame Current => _current;

    /// <summary>已采集的物理步数（含 discontinuity 步）。</summary>
    public ulong CaptureCount => _captureCount;

    /// <summary>是否已建立事件基准。</summary>
    public bool HasBaseline => _hasBaseline;

    /// <summary>当前队列中的事件数。</summary>
    public int PendingEventCount => _events.Count;

    /// <summary>事件队列溢出次数（持续态仍会由快照校正）。</summary>
    public long EventOverflowCount => _events.OverflowCount;

    /// <summary>最近一次 discontinuity 的原因（空 = 从未发生）。</summary>
    public string LastDiscontinuityReason => _lastDiscontinuityReason;

    /// <summary>累计 discontinuity 次数。</summary>
    public ulong DiscontinuityCount => _discontinuityCount;

    /// <summary>把当前帧复制到调用方存储；尚未采集到有效物理步时返回 false。</summary>
    public bool TryCapture(ref VehicleAudioFrame destination) {
        if (!_hasBaseline || !_current.IsValid) {
            return false;
        }
        destination = _current;
        return true;
    }

    /// <summary>把队列中的事件按产生顺序复制到 <paramref name="destination"/>，返回条数。</summary>
    public int DrainEvents(Span<VehicleAudioEvent> destination) {
        int written = 0;
        while (written < destination.Length && _events.TryDequeue(out VehicleAudioEvent item)) {
            destination[written++] = item;
        }
        return written;
    }

    /// <summary>事件出队（单条）；无事件返回 false。</summary>
    public bool TryDequeueEvent(out VehicleAudioEvent item) => _events.TryDequeue(out item);

    /// <summary>
    /// 标记不连续（传送/重生/世界重建/序列跳变）。清空待播瞬态，入队一条
    /// <see cref="VehicleAudioEventKind.Discontinuity"/>；下一步只重建基准、不补发门/挡/喇叭事件。
    /// 可在任意线程/时刻调用（实际由主线程使用）。
    /// </summary>
    public void MarkDiscontinuity(string reason) {
        if (_disposed) {
            return;
        }
        _events.Clear();
        _skipTransitionsNextStep = true;
        // Rebase the teleport detector so the same jump is not reported twice (once by the explicit
        // call, once by the next step's position check).
        try {
            if (_vehicle != null && GodotObject.IsInstanceValid(_vehicle)) {
                _lastPosition = _vehicle.GlobalPosition;
                _hasLastPosition = true;
            }
        } catch {
            // Vehicle may already be freed; the detector simply re-baselines on the next capture.
        }
        _lastDiscontinuityReason = string.IsNullOrWhiteSpace(reason) ? "unspecified" : reason;
        _discontinuityCount++;
        _events.TryEnqueue(new VehicleAudioEvent {
            Key = _key,
            Sequence = _lastSequence,
            TimeSeconds = _current.SimulationTimeSeconds,
            Kind = VehicleAudioEventKind.Discontinuity,
            IntPayload = 0,
            FloatPayload = 0f,
        });
        AudioWorld.LogOnce("source-disc:" + _key + _lastDiscontinuityReason,
            $"audio source discontinuity {_key}: {_lastDiscontinuityReason}");
    }

    public void Dispose() {
        if (_disposed) {
            return;
        }
        _disposed = true;
        try {
            _vehicle.PhysicsStepCompleted -= OnPhysicsStep;
            _vehicle.BodyEntered -= OnBodyEntered;
        } catch {
            // The vehicle may already be freed; the subscription dies with it.
        }
        _events.Clear();
    }

    // ---------------------------------------------------------------- capture

    private void OnPhysicsStep(VehicleController vehicle) {
        if (_disposed || vehicle == null) {
            return;
        }

        ulong sequence = vehicle.PhysicsStepSequence;
        bool skippedSteps = _hasBaseline
                            && (sequence <= _lastSequence || sequence > _lastSequence + 1);

        // Teleport/respawn detection: a step that moves much farther than the current speed allows.
        Vector3 position = vehicle.GlobalPosition;
        float movedMeters = _hasLastPosition ? position.DistanceTo(_lastPosition) : 0f;
        bool teleported = _hasBaseline && _hasLastPosition && IsTeleport(movedMeters, vehicle.ForwardSpeed);
        _lastPosition = position;
        _hasLastPosition = true;

        bool discontinuity = skippedSteps || teleported;
        string gapReason = skippedSteps
            ? $"physics sequence {_lastSequence} -> {sequence}"
            : teleported
                ? $"position jump ({movedMeters:0.0} m in one step)"
                : "";

        FillFrame(vehicle, sequence);

        if (discontinuity) {
            MarkDiscontinuityThenCapture(gapReason);
        } else if (!_hasBaseline) {
            // Establish the baseline from the *current* state without fake transition events.
            _hasBaseline = true;
            RecordStates(vehicle);
        } else if (_skipTransitionsNextStep) {
            _skipTransitionsNextStep = false;
            RecordStates(vehicle);
        } else {
            EmitTransitionEvents(vehicle);
            RecordStates(vehicle);
        }

        _lastSequence = sequence;
        _captureCount++;
    }

    /// <summary>
    /// Body contact → crash transient. The original collision path gates on a 15 km/h impact and a
    /// short per-actor lock; the audio controller applies the same threshold/variant selection.
    /// </summary>
    private void OnBodyEntered(Node body) {
        if (_disposed || !_hasBaseline || _vehicle == null || !GodotObject.IsInstanceValid(_vehicle)) {
            return;
        }
        float speed = MathF.Abs(_vehicle.ForwardSpeed);
        if (!float.IsFinite(speed) || speed < 4.17f) {
            return;
        }
        double now = Time.GetTicksMsec() / 1000.0;
        if (_lastCrashSeconds >= 0.0 && now - _lastCrashSeconds < 0.25) {
            return;
        }
        _lastCrashSeconds = now;
        _events.TryEnqueue(new VehicleAudioEvent {
            Key = _key,
            Sequence = _lastSequence,
            TimeSeconds = _current.SimulationTimeSeconds,
            Kind = VehicleAudioEventKind.Crash,
            FloatPayload = speed,
        });
    }

    private void MarkDiscontinuityThenCapture(string reason) {        _events.Clear();
        _lastDiscontinuityReason = reason;
        _discontinuityCount++;
        _events.TryEnqueue(new VehicleAudioEvent {
            Key = _key,
            Sequence = _lastSequence,
            TimeSeconds = _current.SimulationTimeSeconds,
            Kind = VehicleAudioEventKind.Discontinuity,
        });
        // Treat this step as the new baseline: no door/horn/gear edges from the gap.
        RecordStates(_vehicle);
    }

    private void FillFrame(VehicleController vehicle, ulong sequence) {
        _current = default;
        _current.Key = _key;
        _current.PhysicsSequence = sequence;
        // Simulation time, not wall clock: derived from the monotonic physics-step counter and the
        // engine's physics tick rate so headless/fixed-fps runs are deterministic.
        _current.SimulationTimeSeconds = PhysicsTimeSeconds(sequence);

        _current.ForwardSpeedMs = AudioValue.Simulated(vehicle.ForwardSpeed);
        _current.SpeedKmh = AudioValue.Simulated(vehicle.SpeedKmh);
        _current.LongitudinalAccelMs2 = AudioValue.Simulated(vehicle.LongitudinalAcceleration);
        _current.EffectiveThrottle01 = AudioValue.Simulated(Clamp01(vehicle.Input.Throttle));
        _current.ServiceBrake01 = AudioValue.Simulated(Clamp01(vehicle.Input.Brake));

        Powertrain? powertrain = vehicle.Powertrain;
        HybridPowertrain? hybrid = vehicle.Hybrid;
        _current.Gear = CurrentGear(powertrain, hybrid);
        _current.GearRatio = powertrain != null
            ? AudioValue.Simulated(powertrain.Transmission.CurrentRatio)
            : AudioValue.Unavailable; // hybrid AMT/direct-drive ratio is not published as a ratio
        _current.IsShifting = powertrain != null
            ? powertrain.Transmission.IsShifting
            : hybrid != null && hybrid.Mode == HybridMode.AmtShift;
        // A battery-electric bus has no diesel Powertrain, so the BEV frame stays
        // Unknown/Unavailable below (never a fabricated idle). The hybrid maps its real
        // EngineRunState; the diesel path is unchanged.
        _current.Engine = BuildEngineFrame(vehicle, powertrain, hybrid);
        // P3 motor layer: available for BEV and hybrid only, always from the step-end adapter state.
        _current.Motor = BuildMotorFrame(vehicle);

        if (vehicle.Doors != null) {
            _current.DoorState = MapDoorState(vehicle.Doors.State);
            _current.DoorOpenFraction = AudioValue.Simulated(Clamp01(vehicle.Doors.OpenFraction));
        } else {
            _current.DoorState = ServiceDoorState.Unknown;
            _current.DoorOpenFraction = AudioValue.Unavailable;
        }

        _current.HornHeld = vehicle.Commands != null && vehicle.Commands.Horn;
        if (vehicle.Lights != null) {
            _current.IndicatorLeft = vehicle.Lights.IndicatorLeft;
            _current.IndicatorRight = vehicle.Lights.IndicatorRight;
            _current.Hazard = vehicle.Lights.Hazard;
        }
    }

    private static EngineAudioFrame BuildEngineFrame(
        VehicleController vehicle,
        Powertrain? powertrain,
        HybridPowertrain? hybrid) {
        // Pure electric: a BEV has no diesel Powertrain (Preset.Engine == null is required by the
        // assembly rules), so the frame stays Unknown/Unavailable and the audio model cannot fabricate
        // a diesel idle. This guard keeps that true even if a profile ever wrongly keeps an Engine
        // resource around. (P3 adds a separate motor layer.)
        if (vehicle.Electric != null) {
            return default;
        }

        if (hybrid != null) {
            return BuildHybridEngineFrame(vehicle, hybrid);
        }

        Powertrain.EngineTelemetry? engine = powertrain?.Engine;
        if (engine == null || vehicle.Preset?.Engine == null) {
            return default; // State = Unknown, all AudioValue = Unavailable.
        }

        // The diesel path publishes the physical run state too: a stalled (or shut-down) engine must not
        // keep the combustion layers running just because the wheels turn the crank. Only a running
        // engine receives the combustion throttle; a dead one just gets turned over by the driveline.
        EngineRunState runState = powertrain!.EngineState;
        bool running = runState == EngineRunState.Running;
        float rpm = engine.Rpm;
        var frame = new EngineAudioFrame {
            State = MapEngineState(runState),
            Rpm = AudioValue.Simulated(rpm),
            DriveTorqueNm = AudioValue.Simulated(running ? engine.DriveTorque : 0f),
            GovernorTorqueNm = AudioValue.Simulated(running ? engine.GovernorTorque : 0f),
            OutputTorqueNm = AudioValue.Simulated(engine.OutputTorque),
            DragTorqueNm = AudioValue.Simulated(engine.DragTorque),
            ExhaustBrakeTorqueNm = AudioValue.Simulated(running ? engine.ExhaustBrakeTorque : 0f),
            AvailableTorqueNm = AudioValue.Derived(vehicle.Preset.Engine.GetTorqueAtRpm(rpm)),
            IdleRpm = AudioValue.Simulated(engine.IdleRpm),
            MaxRpm = AudioValue.Simulated(engine.MaxRpm),
            Throttle01 = AudioValue.Simulated(running ? Clamp01(vehicle.Input.Throttle) : 0f),
            ServiceBrake01 = AudioValue.Simulated(Clamp01(vehicle.Input.Brake)),
        };
        return frame;
    }

    /// <summary>
    /// Parallel hybrid: the adapter publishes the real engine run state, so map
    /// Off/Cranking/Running/Stopping onto the audio enum instead of assuming a running diesel. Only
    /// a running engine receives the throttle signal (while off/cranking the combustion load stays
    /// zero, otherwise the diesel layers would "rev" for an electrically launched bus); the net
    /// engine torque comes from the common-shaft ledger, and the governor/drag split is not published,
    /// so it is intentionally left Unavailable rather than fabricated.
    /// </summary>
    private static EngineAudioFrame BuildHybridEngineFrame(VehicleController vehicle, HybridPowertrain hybrid) {
        EngineOperatingState state = MapEngineState(hybrid.EngineState);
        EnginePreset? presetEngine = vehicle.Preset?.Engine;
        float engineRpm = state == EngineOperatingState.Off ? 0f : hybrid.EngineRpm;
        float outputTorque = state is EngineOperatingState.Off or EngineOperatingState.Unknown or EngineOperatingState.Stopping
            ? (state == EngineOperatingState.Stopping ? hybrid.EngineTorqueNm : 0f)
            : hybrid.EngineTorqueNm;

        var frame = new EngineAudioFrame {
            State = state,
            Rpm = AudioValue.Simulated(engineRpm),
            OutputTorqueNm = AudioValue.Simulated(outputTorque),
            AvailableTorqueNm = presetEngine != null && engineRpm > 1f
                ? AudioValue.Derived(presetEngine.GetTorqueAtRpm(engineRpm))
                : AudioValue.Unavailable,
            IdleRpm = presetEngine != null ? AudioValue.Simulated(presetEngine.IdleRpm) : AudioValue.Unavailable,
            MaxRpm = presetEngine != null ? AudioValue.Simulated(presetEngine.MaxRpm) : AudioValue.Unavailable,
            Throttle01 = AudioValue.Simulated(
                state == EngineOperatingState.Running ? Clamp01(vehicle.Input.Throttle) : 0f),
            ServiceBrake01 = AudioValue.Simulated(Clamp01(vehicle.Input.Brake)),
        };
        return frame;
    }

    /// <summary>Core engine run state → audio state (the audio enum keeps Unknown = no authority).</summary>
    private static EngineOperatingState MapEngineState(EngineRunState state) => state switch {
        EngineRunState.Cranking => EngineOperatingState.Cranking,
        EngineRunState.Running => EngineOperatingState.Running,
        EngineRunState.Stopping => EngineOperatingState.Stopping,
        EngineRunState.Off => EngineOperatingState.Off,
        // A stalled engine is silent (no combustion) until the starter cranks it again.
        EngineRunState.Stalled => EngineOperatingState.Off,
        _ => EngineOperatingState.Unknown,
    };

    /// <summary>
    /// P3 electric-motor sub-frame. Filled from the electrified adapter's authoritative live state
    /// (never a proposal): rpm/torque are motor-shaft values, power is signed (positive = drive,
    /// negative = regen) by combining the adapter's split drive/regen magnitudes. The optional
    /// <c>ElectricDriveState</c> end-of-step snapshot adds the electrical fields used by the selectable
    /// VVVF backend (drive model, pole pairs, f_e, slip, voltage, flux, carrier, modulation, excitation,
    /// current + provenance); a generic drive model publishes none of them, so those stay Unavailable
    /// and the generic fallbacks are explicit. Diesel has no motor source, so the frame stays Unknown.
    /// </summary>
    private static ElectricMotorAudioFrame BuildMotorFrame(VehicleController vehicle) {
        ElectricPowertrain? electric = vehicle.Electric;
        if (electric != null) {
            var frame = new ElectricMotorAudioFrame {
                State = ElectricMotorAudioState.Active,
                Rpm = AudioValue.Simulated(electric.MotorRpm),
                TorqueNm = AudioValue.Simulated(electric.MotorTorqueNm),
                PowerKw = AudioValue.Simulated(
                    electric.DrivePowerKw - electric.RegenPowerKw),
            };
            ApplyElectricDriveState(ref frame, electric.Snapshot?.Drive);
            return frame;
        }

        HybridPowertrain? hybrid = vehicle.Hybrid;
        if (hybrid != null) {
            var frame = new ElectricMotorAudioFrame {
                State = ElectricMotorAudioState.Active,
                Rpm = AudioValue.Simulated(hybrid.MotorRpm),
                TorqueNm = AudioValue.Simulated(hybrid.MotorTorqueNm),
                PowerKw = AudioValue.Simulated(hybrid.DrivePowerKw - hybrid.RegenPowerKw),
            };
            ApplyElectricDriveState(ref frame, hybrid.Snapshot?.Drive);
            return frame;
        }

        return default; // State = Unknown, all AudioValue = Unavailable (diesel / trailer).
    }

    /// <summary>
    /// Copy the optional average-model electrical state into the motor audio frame. Missing/!Available
    /// drives (generic model, or no snapshot yet) keep <c>DriveModel=Generic</c> and Unavailable
    /// electrical fields; <c>Load01</c> is still published from the signed torque/power proxy so the
    /// generic synth keeps a load signal.
    /// </summary>
    private static void ApplyElectricDriveState(ref ElectricMotorAudioFrame frame, ElectricDriveState? driveState) {
        bool available = driveState is { Available: true };
        if (!available) {
            ElectricDriveState generic = default;
            frame.DriveModel = MotorDriveModel.Generic;
            frame.PolePairs = (int)ElectricMotorFallbackSynth.PolePairs;
            frame.ElectricalFrequencyHz = AudioValue.Unavailable;
            frame.CarrierFrequencyHz = AudioValue.Unavailable;
            frame.Slip = AudioValue.Unavailable;
            frame.StatorVoltageV = AudioValue.Unavailable;
            frame.FluxPerUnit = AudioValue.Unavailable;
            frame.Modulation = MotorModulationMode.None;
            frame.ExcitationEnabled = false;
            frame.StatorCurrentArms = AudioValue.Unavailable;
            frame.CurrentProvenance = generic.CurrentProvenance;
            frame.Load01 = AudioValue.Derived(VehicleAudioController.ComputeMotorLoad01(frame));
            return;
        }

        ElectricDriveState drive = driveState!.Value;
        frame.DriveModel = drive.Model;
        frame.PolePairs = drive.PolePairs;
        frame.ElectricalFrequencyHz = EstimatedNonNegative(drive.ElectricalFrequencyHz);
        frame.CarrierFrequencyHz = EstimatedNonNegative(drive.CarrierFrequencyHz);
        frame.Slip = EstimatedFinite(drive.Slip);
        frame.StatorVoltageV = EstimatedNonNegative(drive.StatorVoltageV);
        frame.FluxPerUnit = EstimatedNonNegative(drive.FluxPerUnit);
        frame.Modulation = drive.Modulation;
        frame.ExcitationEnabled = drive.ExcitationEnabled;
        frame.CurrentProvenance = drive.CurrentProvenance;
        frame.StatorCurrentArms = drive.CurrentProvenance != MotorCurrentProvenance.Unavailable
            ? EstimatedNonNegative(drive.StatorCurrentArms)
            : AudioValue.Unavailable;
        frame.Load01 = float.IsFinite(drive.Load01)
            ? AudioValue.Estimated(Clamp01(drive.Load01))
            : AudioValue.Derived(VehicleAudioController.ComputeMotorLoad01(frame));

        // TP3: program / stage / carrier-authority snapshot. Only an im_vvvf electrical model carries a
        // physical modulation authority; a generic model leaves the audio layer on the legacy fallback.
        DriveProgramState program = drive.Program;
        bool stateAuthority = drive.Model == MotorDriveModel.ImVvvf;
        frame.ProgramStatus = program.Status;
        frame.ProgramId = program.ProgramId;
        frame.BranchId = program.BranchId;
        frame.StageId = program.StageId;
        frame.AcousticMapId = program.AcousticMapId;
        frame.StageIndex = program.StageIndex >= 0 ? program.StageIndex : 0;
        frame.ProgramActive = program.Status == DriveProgramStatus.Loaded;
        frame.StateAuthority = stateAuthority;
        frame.CarrierAvailable = program.CarrierAvailable;
        frame.CarrierRelation = program.CarrierRelation;
        frame.SynchronizationState = program.SynchronizationState;
        frame.CarrierLimited = program.CarrierLimited;
        frame.TargetCarrierHz = stateAuthority
            ? SanitizeCarrierHz(program.ResolvedCarrierHz, drive.CarrierFrequencyHz)
            : 0f;
        frame.RequestedPulseRatio = SanitizeNonNegative(program.RequestedPulseRatio);
        frame.ResolvedPulseRatio = SanitizeNonNegative(program.ResolvedPulseRatio);
        frame.OperatingMode = program.OperatingMode;
        frame.PowerRegion = program.PowerRegion;
        frame.TransitionKind = program.TransitionKind;
        frame.TransitionProgress = Clamp01(program.TransitionProgress);
        // Program-declared audio crossfade duration (already published on the physical snapshot). This
        // only shapes the audio bank crossfade; the synth may still prefer the stage map's own
        // transition_seconds. It never drives the physical transition timing.
        frame.AudioTransitionSeconds = Math.Clamp(
            SanitizeNonNegative(program.AudioTransitionSeconds), 0f, 2f);
        frame.VoltageUtilizationAvailable = program.VoltageUtilizationAvailable;
        frame.VoltageUtilization = program.VoltageUtilizationAvailable
            ? SanitizeNonNegative(program.VoltageUtilization)
            : 0f;

        // TP4-TP7: reference modulation pattern / phase anchor / voltage capability. Only a v2 stage
        // executes a reference pattern; schema-v1 stages keep ModulationKind=LegacyCarrier and a null
        // pattern, so the audio layer stays on the legacy carrier path.
        frame.ModulationKind = program.ModulationKind;
        frame.Pattern = program.Pattern;
        frame.PatternId = program.PatternId;
        frame.PatternLock = program.PatternLock;
        float electricalPhase = float.IsFinite(program.ElectricalPhaseRad)
            ? program.ElectricalPhaseRad % (2f * MathF.PI)
            : 0f;
        if (electricalPhase < 0f) {
            electricalPhase += 2f * MathF.PI;
        }
        frame.ElectricalPhaseRad = electricalPhase;
        frame.PhaseAnchored = program.PatternLock == PatternLockState.PhaseAnchored;
        frame.FoldAngleRad = float.IsFinite(program.FoldAngleRad)
            ? Math.Clamp(program.FoldAngleRad, 0f, ModulationReference.MaxCornerFoldAngleRad)
            : 0f;
        frame.PulseNumber = program.PulseNumber > 0
            ? Math.Clamp(program.PulseNumber, 1, 2000)
            : 0;
        frame.EdgesPerLegHz = SanitizeNonNegative(program.EdgesPerLegHz);
        // An asynchronous stage with an explicit step/phase-boundary policy keeps its intentional
        // carrier jump visible: the synth steps the carrier target instead of slewing it.
        frame.CarrierStep = program.ModulationKind == ModulationKind.AsynchronousPwm
                            && (program.CarrierTransition == CarrierTransitionKind.Step
                                || program.CarrierTransition == CarrierTransitionKind.PhaseBoundary);
        frame.ActualFundamentalV = SanitizeNonNegative(program.ActualFundamentalV);
        frame.AvailableFundamentalV = SanitizeNonNegative(program.AvailableFundamentalV);
        frame.VoltageDemandV = SanitizeNonNegative(program.VoltageDemandV);
        frame.ModulationLimit = program.ModulationLimit;
        frame.VoltageIncompatible = program.VoltageIncompatible;
        frame.CarrierTransition = program.CarrierTransition;
    }

    /// <summary>
    /// Authoritative carrier target: the program-resolved carrier when published, else the model's
    /// carrier. Finite and ≥ 0, otherwise 0 (never a fabricated 4000 Hz audition value).
    /// </summary>
    private static float SanitizeCarrierHz(float resolved, float fallback) {
        if (float.IsFinite(resolved) && resolved >= 0f) {
            return resolved;
        }
        return float.IsFinite(fallback) && fallback >= 0f ? fallback : 0f;
    }

    /// <summary>Finite and ≥ 0 → value; otherwise 0.</summary>
    private static float SanitizeNonNegative(float value) =>
        float.IsFinite(value) && value >= 0f ? value : 0f;

    /// <summary>Finite and ≥ 0 → Estimated value; otherwise Unavailable (never fabricate a value).</summary>
    private static AudioValue EstimatedNonNegative(float value) =>
        float.IsFinite(value) && value >= 0f ? AudioValue.Estimated(value) : AudioValue.Unavailable;

    /// <summary>Finite (any sign, e.g. slip) → Estimated; otherwise Unavailable.</summary>
    private static AudioValue EstimatedFinite(float value) =>
        float.IsFinite(value) ? AudioValue.Estimated(value) : AudioValue.Unavailable;

    /// <summary>Gear shown to the audio layer: diesel gearbox, else the hybrid AMT gear (0 on a BEV).</summary>
    private static int CurrentGear(Powertrain? powertrain, HybridPowertrain? hybrid) {
        if (powertrain != null) {
            return powertrain.Gear;
        }
        return hybrid?.MechanicalGear ?? 0;
    }

    // ---------------------------------------------------------------- events

    private void EmitTransitionEvents(VehicleController vehicle) {
        DoorState doorState = vehicle.Doors?.State ?? DoorState.Closed;
        if (doorState != _lastDoorState) {
            if (doorState == DoorState.Opening) {
                Enqueue(VehicleAudioEventKind.DoorOpening, (int)doorState, vehicle.Doors?.OpenFraction ?? 0f);
            } else if (doorState == DoorState.Closing) {
                Enqueue(VehicleAudioEventKind.DoorClosing, (int)doorState, vehicle.Doors?.OpenFraction ?? 0f);
            }
        }

        int gear = CurrentGear(vehicle.Powertrain, vehicle.Hybrid);
        if (gear != _lastGear) {
            Enqueue(VehicleAudioEventKind.GearChanged, gear);
        }

        bool horn = vehicle.Commands?.Horn ?? false;
        if (horn && !_lastHorn) {
            Enqueue(VehicleAudioEventKind.HornStart);
        } else if (!horn && _lastHorn) {
            Enqueue(VehicleAudioEventKind.HornEnd);
        }
    }

    private void RecordStates(VehicleController vehicle) {
        _lastDoorState = vehicle.Doors?.State ?? DoorState.Closed;
        _lastGear = CurrentGear(vehicle.Powertrain, vehicle.Hybrid);
        _lastHorn = vehicle.Commands?.Horn ?? false;
    }

    private void Enqueue(VehicleAudioEventKind kind, int intPayload = 0, float floatPayload = 0f) {
        _events.TryEnqueue(new VehicleAudioEvent {
            Key = _key,
            Sequence = _current.PhysicsSequence,
            TimeSeconds = _current.SimulationTimeSeconds,
            Kind = kind,
            IntPayload = intPayload,
            FloatPayload = floatPayload,
        });
    }

    // ---------------------------------------------------------------- helpers

    private static ServiceDoorState MapDoorState(DoorState state) => state switch {
        DoorState.Closed => ServiceDoorState.Closed,
        DoorState.Opening => ServiceDoorState.Opening,
        DoorState.Open => ServiceDoorState.Open,
        DoorState.Closing => ServiceDoorState.Closing,
        _ => ServiceDoorState.Unknown,
    };

    private static float Clamp01(float value) => float.IsFinite(value) ? Math.Clamp(value, 0f, 1f) : 0f;

    /// <summary>物理步序号 → 仿真时间（秒），用于帧与事件的一致时间基准。</summary>
    private static double PhysicsTimeSeconds(ulong sequence) {
        double ticksPerSecond = Engine.PhysicsTicksPerSecond;
        if (!double.IsFinite(ticksPerSecond) || ticksPerSecond <= 0.0) {
            ticksPerSecond = 60.0;
        }
        return sequence / ticksPerSecond;
    }

    /// <summary>
    /// 单步位移是否属于传送：允许 1 个物理步按当前车速应有的位移的 4 倍，再加 1 m 余量；
    /// 这样正常高速/腾空/悬挂抖动不会误报，而瞬移（几十米）会稳定触发 discontinuity。
    /// </summary>
    private static bool IsTeleport(float movedMeters, float forwardSpeed) {
        double ticksPerSecond = Engine.PhysicsTicksPerSecond;
        if (!double.IsFinite(ticksPerSecond) || ticksPerSecond <= 0.0) {
            ticksPerSecond = 60.0;
        }
        float speed = float.IsFinite(forwardSpeed) ? MathF.Abs(forwardSpeed) : 0f;
        float expected = (float)(speed / ticksPerSecond);
        float threshold = MathF.Max(1.5f, expected * 4f + 1f);
        return movedMeters > threshold;
    }

    private static AudioEntityKey DeriveKey(VehicleController vehicle, AudioEntityKey requested) {
        int id = (int)(vehicle.GetInstanceId() & 0x3FFFFFFF);
        if (id <= 0) {
            id = 1;
        }
        return new AudioEntityKey(
            requested.Kind == VehicleAudioSourceKind.TrafficVehicle
                ? VehicleAudioSourceKind.TrafficVehicle
                : VehicleAudioSourceKind.PlayerVehicle,
            Math.Max(requested.WorldEpoch, 1),
            id,
            requested.Generation);
    }
}
