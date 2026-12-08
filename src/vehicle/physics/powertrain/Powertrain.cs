using System;
using System.Collections.Generic;
using BusDriver.Core.Vehicle.Powertrain;
using BusDriver.Core.Vehicle.Transmission;
using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Diesel powertrain: engine → transmission → final drive → driven-axle differentials → wheels.
///
/// <para><b>Physical transmission (P3, default diesel path).</b> The diesel chain no longer runs the
/// legacy single-shot <see cref="TransmissionComponent"/> + <see cref="TorqueConverterComponent"/>
/// forward solve. The transmission catalog (<c>config/transmission/catalog.json</c>, resolved through
/// <see cref="TransmissionCatalogLoader"/>) supplies a <see cref="TransmissionDefinition"/>; the
/// engine-independent <see cref="PlanetaryAtModel"/> then integrates the torque converter, the
/// planetary topology, bounded-capacity clutches/brakes and the shift coordinator at
/// <see cref="SubstepCount"/> substeps per physics step. The model owns the engine speed
/// integration; this class only feeds it the wheel-speed boundary and turns its output-shaft torque
/// into wheel torque:
/// <c>wheelTorque = Result.OutputTorqueNm × finalDrive × efficiency</c>. The gear ratio is already
/// inside the model and must <b>not</b> be multiplied again.</para>
///
/// <para><b>Wheel-speed boundary.</b> The output shaft runs as a speed boundary
/// (<see cref="TransmissionStepInput.OutputInertiaKgM2"/> = 0): its angular velocity is the
/// PowerBias-weighted driven-wheel average angular velocity × final drive, sampled once per physics
/// step. The wheel solver stays the only integrator of wheel speed (see the transmission plan §4.2),
/// and the one-step boundary lag is the documented P1 behaviour.</para>
///
/// <para><b>Legacy fallback.</b> If no catalog/definition can be resolved, or the resolved physical
/// model cannot be constructed (for example an unfinished mechanism), the constructor logs a loud
/// <see cref="GD.PushError"/> and falls back to the pre-P3 discrete chain
/// (<see cref="EngineComponent"/> / <see cref="ClutchComponent"/> / <see cref="TransmissionComponent"/> /
/// <see cref="TorqueConverterComponent"/>). That fallback keeps the exact old behaviour; it is never
/// silent.</para>
///
/// <para><b>Public API.</b> <see cref="Engine"/>, <see cref="Transmission"/> and <see cref="Converter"/>
/// are lightweight read-only telemetry mirrors (filled from the physical model, or from the legacy
/// components when the fallback is active). HUD, audio, lights and the dynamics tests read the same
/// names as before: <see cref="EngineRpm"/>, <see cref="Gear"/>, <see cref="ClutchEngagement"/>,
/// <see cref="ConverterLocked"/>, <see cref="ConverterTorqueMultiplier"/>, <see cref="HasDrivenAxles"/>,
/// <see cref="EngineBrakeActive"/>, <see cref="SetEngineBrakeActive"/> and
/// <c>Transmission.CurrentRatio</c>/<c>Transmission.IsShifting</c>.</para>
/// </summary>
public sealed class Powertrain {
    private const int SubstepCount = 8;
    private const float AmbientTemperatureC = 25f;
    /// <summary>Speed gate used by the driver-selector state machine before D↔N↔R changes.</summary>
    private const float DirectionChangeMaxSpeedMs = 0.5f;

    // ---- Public telemetry mirrors (API compatibility for HUD / audio / lights / tests) ----------
    // The member names mirror the former EngineComponent / TransmissionComponent /
    // TorqueConverterComponent surface that consumers used, but the values are owned by the physical
    // model (or mirrored from the legacy components in fallback mode).

    /// <summary>Engine telemetry (rpm and torque split). Values come from the physical model's
    /// <see cref="TransmissionStepResult"/> (or from the legacy engine in fallback mode).</summary>
    public sealed class EngineTelemetry {
        public float Rpm;
        /// <summary>Combustion/drive torque, N·m (positive).</summary>
        public float DriveTorque;
        /// <summary>Idle-governor torque, N·m (positive).</summary>
        public float GovernorTorque;
        /// <summary>Net crankshaft torque, N·m (positive drives, negative is drag).</summary>
        public float OutputTorque;
        /// <summary>Friction/pumping drag magnitude, N·m (positive).</summary>
        public float DragTorque;
        /// <summary>Exhaust-brake drag magnitude, N·m (positive).</summary>
        public float ExhaustBrakeTorque;
        public float IdleRpm;
        public float MaxRpm;
    }

    /// <summary>Transmission telemetry (engaged gear, ratio, shift state).</summary>
    public sealed class TransmissionTelemetry {
        /// <summary>Engaged gear: -1 reverse, 0 neutral, 1..N forward.</summary>
        public int Gear;
        /// <summary>Current physical input/output speed ratio (signed, negative in reverse).</summary>
        public float CurrentRatio;
        /// <summary>Engine-to-wheel total ratio (CurrentRatio × final drive).</summary>
        public float TotalRatio;
        /// <summary>Forward mechanical efficiency of the transmission path.</summary>
        public float Efficiency;
        /// <summary>True while the mechanism is executing a shift / torque interruption.</summary>
        public bool IsShifting;
    }

    /// <summary>Torque-converter / lock-up telemetry (AT only; disabled for converterless mechanisms).</summary>
    public sealed class ConverterTelemetry {
        /// <summary>Whether this transmission has a torque converter.</summary>
        public bool Enabled;
        /// <summary>Lock-up clutch engagement fraction [0,1] (0 = open, 1 = locked).</summary>
        public float LockupFactor;
        /// <summary>Speed ratio turbine/pump [0..1].</summary>
        public float SpeedRatio;
        /// <summary>Torque multiplication ratio (stall ratio … 1.0).</summary>
        public float TorqueMultiplier = 1f;
        public bool IsLocked;
    }

    public readonly EngineTelemetry Engine = new();
    public readonly TransmissionTelemetry Transmission = new();
    public readonly ConverterTelemetry Converter = new();

    private readonly VehiclePreset _preset;
    private readonly TransmissionPreset _transmissionPreset;
    private readonly List<DifferentialComponent> _axleDiffs = new();
    private readonly List<float> _axleBias = new();
    private float _totalBias;
    private float _avgWheelRadius = 0.52f;

    // ---- Physical transmission path -------------------------------------------------------------
    private ITransmissionModel? _model;
    private TransmissionDefinition? _definition;
    private string _bindingSource = "none";
    private float _finalDrive = 1f;
    private float _forwardEfficiency = 1f;
    private float _reverseEfficiency = 1f;
    private long _stepIndex;
    private TransmissionDirection _selectorDirection = TransmissionDirection.Drive;
    private int _engagedGear;
    private bool _exhaustBrakeRequested;
    private float _lastThrottle;
    private bool _physicalFaultReported;
    private bool _physicalFaulted;
    private bool _engineStartPending;

    /// <summary>Clutch pedal travel at or above which a stalled engine may be cranked in gear.</summary>
    private const float EngineStartClutchPedal = 0.6f;

    private readonly bool _debug = System.Environment.GetEnvironmentVariable(
        "BUSDRIVER_POWERTRAIN_DEBUG") is { Length: > 0 } debugValue
        && debugValue != "0" && !string.Equals(debugValue, "false", StringComparison.OrdinalIgnoreCase);

    // ---- Legacy fallback chain (only created when no physical definition can be used) ------------
    private EngineComponent? _legacyEngine;
    private ClutchComponent? _legacyClutch;
    private TransmissionComponent? _legacyTransmission;
    private TorqueConverterComponent? _legacyConverter;
    private bool _legacyAutomatic;
    private bool _legacyUseConverter;
    private float _prevForwardSpeed;
    private float _smoothedAccel;

    /// <summary>True when the physical transmission model drives this vehicle (normal diesel path).</summary>
    public bool UsesPhysicalTransmission => _model != null && !_physicalFaulted;

    /// <summary>Resolved catalog definition id (or <c>legacy_discrete</c> in fallback mode).</summary>
    public string TransmissionDefinitionId => _definition?.Id ?? "legacy_discrete";

    /// <summary>Catalog binding source reported by <see cref="TransmissionCatalogLoader"/>.</summary>
    public string TransmissionBindingSource => _bindingSource;

    /// <summary>Resolved physical definition (null in legacy fallback mode).</summary>
    public TransmissionDefinition? TransmissionDefinition => _definition;

    /// <summary>Step-end physical model result (null in legacy fallback mode); read-only HUD mirror.</summary>
    public TransmissionStepResult? TransmissionResult { get; private set; }

    /// <summary>Final-drive ratio applied at the wheel boundary (catalog or SII, see definition).</summary>
    public float FinalDriveRatio => _finalDrive;

    public Powertrain(VehiclePreset preset, List<VehicleAxle> axles,
        string? siiPath = null, string? unitName = null) {
        _preset = preset ?? new VehiclePreset();
        _transmissionPreset = _preset.Transmission ?? new TransmissionPreset();

        // ---- Driven-axle differentials (unchanged PowerBias distribution) ----
        float radiusSum = 0f;
        int radiusCount = 0;
        foreach (VehicleAxle axle in axles) {
            if (!axle.Preset.IsPowered) {
                continue;
            }
            var diff = new DifferentialComponent(
                new WheelComponent(axle.Left),
                new WheelComponent(axle.Right),
                axle.Preset.Differential);
            _axleDiffs.Add(diff);
            _axleBias.Add(Mathf.Max(axle.Preset.PowerBias, 0f));
            _totalBias += Mathf.Max(axle.Preset.PowerBias, 0f);
            radiusSum += axle.Left.Radius + axle.Right.Radius;
            radiusCount += 2;
        }
        if (_totalBias <= 0f) {
            _totalBias = 1f;
        }
        if (radiusCount > 0) {
            _avgWheelRadius = radiusSum / radiusCount;
        }

        // ---- Resolve the physical transmission definition through the VFS catalog ----
        TransmissionDefinition? definition = null;
        string source = "none";
        try {
            definition = TransmissionCatalogLoader.ResolveForVehicle(
                PowertrainKind.Diesel, siiPath, unitName, out source);
        } catch (Exception e) {
            GD.PushError($"[Powertrain] transmission catalog resolution threw: {e.Message}");
        }

        if (definition == null) {
            InitLegacy($"{TransmissionCatalogLoader.LastError} (binding source '{source}')");
            return;
        }

        var validationErrors = new List<string>();
        definition.Validate(validationErrors);
        if (validationErrors.Count > 0) {
            GD.PushError($"[Powertrain] physical transmission definition '{definition.Id}' failed " +
                         $"validation: {string.Join(" | ", validationErrors)}");
            InitLegacy($"invalid definition '{definition.Id}'");
            return;
        }

        try {
            _model = TransmissionModelFactory.Create(definition);
        } catch (Exception e) {
            GD.PushError($"[Powertrain] physical transmission '{definition.Id}' " +
                         $"({TransmissionKindIds.ToId(definition.Kind)}) could not be created: {e.Message}");
            _model = null;
            InitLegacy($"mechanism '{TransmissionKindIds.ToId(definition.Kind)}' unavailable");
            return;
        }

        _definition = definition;
        _bindingSource = source;
        _finalDrive = Mathf.Max(
            definition.FinalDriveSource == FinalDriveSource.FromSii
                ? _transmissionPreset.FinalDriveRatio
                : definition.FinalDriveRatio,
            0.05f);
        _forwardEfficiency = Mathf.Clamp(definition.Efficiency, 0.05f, 1f);
        _reverseEfficiency = Mathf.Clamp(definition.ReverseEfficiency, 0.05f, 1f);

        float idleRpm = definition.Engine?.IdleRpm ?? _preset.Engine?.IdleRpm ?? 600f;
        float maxRpm = definition.Engine?.MaxRpm ?? _preset.Engine?.MaxRpm ?? 2200f;
        Engine.Rpm = idleRpm;
        Engine.OutputTorque = 0f;
        Engine.IdleRpm = idleRpm;
        Engine.MaxRpm = maxRpm;
        Transmission.Gear = 0;
        Transmission.CurrentRatio = 0f;
        Transmission.Efficiency = _forwardEfficiency;
        Converter.Enabled = definition.Kind == TransmissionKind.PlanetaryAt;
        Converter.TorqueMultiplier = 1f;

        GD.Print($"[Powertrain] power={PowertrainKind.Diesel} physical transmission: mechanism=" +
                 $"{TransmissionKindIds.ToId(definition.Kind)} definition='{definition.Id}' " +
                 $"binding={source} final_drive={_finalDrive:0.###} " +
                 $"({definition.FinalDriveSource}) efficiency={_forwardEfficiency:0.###}/" +
                 $"{_reverseEfficiency:0.###} gears={definition.ForwardGearCount} " +
                 $"validation=OK; wheel torque = output_shaft × final_drive × efficiency " +
                 $"(gear ratios are inside the model).");
    }

    /// <summary>Creates the pre-P3 discrete chain and mirrors its state into the telemetry objects.</summary>
    private void InitLegacy(string reason) {
        GD.PushError($"[Powertrain] no usable physical transmission definition ({reason}); " +
                     "falling back to the legacy discrete diesel chain. This is the pre-P3 behaviour " +
                     "and is logged loudly, never silent.");
        _legacyEngine = new EngineComponent(_preset.Engine ?? new EnginePreset());
        _legacyClutch = new ClutchComponent();
        _legacyTransmission = new TransmissionComponent(_transmissionPreset);
        _legacyConverter = new TorqueConverterComponent(_transmissionPreset, _preset.Engine);
        _legacyAutomatic = _transmissionPreset.Automatic;
        _legacyUseConverter = _transmissionPreset.Automatic && _transmissionPreset.TorqueConverterEnabled;
        _finalDrive = Mathf.Max(_transmissionPreset.FinalDriveRatio, 0.05f);
        SyncLegacyTelemetry();
        GD.Print($"[Powertrain] power={PowertrainKind.Diesel} legacy transmission: mechanism=legacy_discrete " +
                 $"final_drive={_finalDrive:0.###} efficiency={_transmissionPreset.Efficiency:0.###} " +
                 $"converter={_legacyUseConverter} (fallback; physical AT not active).");
    }

    // ---- Public API (unchanged semantics for HUD / audio / lights / tests) ----------------------

    public float EngineRpm => _legacyEngine != null ? _legacyEngine.Rpm : Engine.Rpm;

    public int Gear => _legacyTransmission != null ? _legacyTransmission.Gear : Transmission.Gear;

    public float ClutchEngagement {
        get {
            if (_legacyTransmission != null) {
                return _legacyUseConverter ? (_legacyTransmission.IsShifting ? 0f : 1f)
                                           : (_legacyClutch?.Engagement ?? 0f);
            }
            // Physical AT: the path is connected whenever a range is engaged; during a shift the
            // torque path may be temporarily interrupted, which is reported as a partial engagement.
            return !Transmission.IsShifting && Transmission.Gear != 0 ? 1f : 0f;
        }
    }

    public bool HasDrivenAxles => _axleDiffs.Count > 0;

    /// <summary>Whether the exhaust brake is producing drag torque this step (HUD/telemetry).</summary>
    public bool EngineBrakeActive => _legacyEngine != null
        ? _legacyEngine.ExhaustBrakeActive
        : _exhaustBrakeRequested && _lastThrottle < 0.05f && Engine.Rpm > Engine.IdleRpm * 1.15f;

    /// <summary>Current torque-converter multiplication ratio (telemetry).</summary>
    public float ConverterTorqueMultiplier => Converter.TorqueMultiplier;

    /// <summary>Whether the torque-converter lock-up clutch is engaged (telemetry).</summary>
    public bool ConverterLocked => Converter.IsLocked;

    /// <summary>
    /// Requests one starter crank (driven by <see cref="VehicleCommandState.EngineStart"/>). The request
    /// is honoured on the next physics step only when the driveline cannot drag the engine: the gearbox
    /// is in neutral, or the clutch pedal is pressed past <see cref="EngineStartClutchPedal"/> — a stalled
    /// manual bus is restarted with the clutch in, exactly like the real thing. Cleared after one step.
    /// </summary>
    public void RequestEngineStart() {
        _engineStartPending = true;
    }

    /// <summary>
    /// Engine state reported by the physical transmission (<see cref="EngineRunState.Running"/> while the
    /// legacy chain is active). A diesel can be <see cref="EngineRunState.Stalled"/> on a manual gearbox.
    /// </summary>
    public EngineRunState EngineState { get; private set; } = EngineRunState.Running;

    /// <summary>True while the combustion engine has stalled and waits for the starter.</summary>
    public bool EngineStalled => EngineState == EngineRunState.Stalled;

    /// <summary>
    /// Sets the driver's exhaust-brake switch (called by <see cref="VehicleDrivingSystems"/>). The
    /// physical AT forwards it as <see cref="TransmissionStepInput.ExhaustBrakeRequested"/>; the legacy
    /// fallback writes it to <see cref="EngineComponent.ExhaustBrakeRequested"/> exactly as before.
    /// </summary>
    public void SetEngineBrakeActive(bool active) {
        _exhaustBrakeRequested = active;
        if (_legacyEngine != null) {
            _legacyEngine.ExhaustBrakeRequested = active;
        }
    }

    /// <summary>Advances one physics step and writes the drive torque to the driven wheels.</summary>
    public void Update(float throttle, float clutchInput, bool shiftUp, bool shiftDown,
        float forwardSpeed, float dt, bool parkingBrakeEngaged = false) {
        if (dt < 1e-6f) {
            dt = 1e-6f;
        }
        _lastThrottle = Mathf.Clamp(throttle, 0f, 1f);
        if (_legacyEngine != null) {
            UpdateLegacy(throttle, clutchInput, shiftUp, shiftDown, forwardSpeed, dt);
            return;
        }
        UpdatePhysical(throttle, clutchInput, shiftUp, shiftDown, forwardSpeed, dt, parkingBrakeEngaged);
    }

    // ---- Physical transmission step -------------------------------------------------------------

    private void UpdatePhysical(float throttle, float clutchInput, bool shiftUp, bool shiftDown,
        float forwardSpeed, float dt, bool parkingBrakeEngaged) {
        float drivetrainOmega = 0f;
        for (int i = 0; i < _axleDiffs.Count; i++) {
            drivetrainOmega += _axleDiffs[i].AverageAngularVelocity * _axleBias[i];
        }
        drivetrainOmega /= _totalBias;

        // Output-shaft boundary. Use the vehicle's road speed instead of the measured wheel spin:
        // the wheel controllers already model tyre slip/ASR, and feeding a spinning wheel's omega back
        // into the transmission creates a 60 Hz torque/omega feedback loop (observed as an MT clutch
        // dump sending the wheel solver into a spin that then reverses the transmission torque).
        float outputOmega = _avgWheelRadius > 0.01f
            ? forwardSpeed / _avgWheelRadius * _finalDrive
            : drivetrainOmega * _finalDrive;
        if (EngineStalled) {
            // At rest the sprung body can rock after a brake release while the driven wheels
            // stay still. Only wheel rotation can turn a dead engine through a closed clutch.
            float roadSpeedWeight = Mathf.SmoothStep(0.08f, 0.15f, Mathf.Abs(forwardSpeed));
            outputOmega = Mathf.Lerp(drivetrainOmega * _finalDrive, outputOmega, roadSpeedWeight);
        }
        if (!float.IsFinite(outputOmega)) {
            outputOmega = 0f;
        }

        TransmissionDirection direction = ResolveDirection(
            shiftDown, shiftUp, throttle, forwardSpeed, out bool manualUp, out bool manualDown);

        // Starter: the driver's edge only reaches the engine when the driveline cannot drag it down
        // (neutral, or clutch pedal depressed). A crank request in gear with the clutch out is refused,
        // so it can never fight the wheels — that is what stalling is about.
        bool engineStartRequest = false;
        if (_engineStartPending) {
            _engineStartPending = false;
            float pedal = Mathf.Clamp(clutchInput, 0f, 1f);
            engineStartRequest = pedal >= EngineStartClutchPedal || Transmission.Gear == 0;
        }

        var input = new TransmissionStepInput {
            StepIndex = _stepIndex++,
            Dt = dt,
            SubstepCount = SubstepCount,
            Throttle = _lastThrottle,
            ForwardSpeedMs = forwardSpeed,
            Direction = direction,
            ManualUpshift = manualUp,
            ManualDownshift = manualDown,
            ClutchPedal = Mathf.Clamp(clutchInput, 0f, 1f),
            OutputAngularVelocityRadPerSec = outputOmega,
            // Zero inertia = speed boundary: the wheel solver owns the vehicle-side inertia.
            OutputInertiaKgM2 = 0f,
            OutputLoadTorqueNm = 0f,
            EnginePresent = true,
            EngineStartRequest = engineStartRequest,
            EngineStopRequest = false,
            ExhaustBrakeRequested = _exhaustBrakeRequested,
            MotorTorqueNm = 0f,
            AmbientTemperatureC = AmbientTemperatureC,
            ParkingBrakeEngaged = parkingBrakeEngaged,
            Paused = false,
        };

        TransmissionStepResult result;
        if (_physicalFaulted) {
            result = new TransmissionStepResult();
        } else {
            try {
                result = _model!.Step(input);
            } catch (Exception e) {
                _physicalFaulted = true;
                if (!_physicalFaultReported) {
                    _physicalFaultReported = true;
                    GD.PushError($"[Powertrain] physical transmission '{_definition?.Id}' threw while " +
                                 $"stepping: {e.Message}. Torque output is disabled (no NaN published); " +
                                 "the vehicle coasts on the wheel/brake model.");
                }
                result = new TransmissionStepResult();
            }
        }

        TransmissionResult = result;
        _engagedGear = result.EngagedGear;

        float outputTorque = float.IsFinite(result.OutputTorqueNm) ? result.OutputTorqueNm : 0f;
        float efficiency = result.EngagedGear < 0 ? _reverseEfficiency : _forwardEfficiency;
        // Power flowing engine -> wheels loses efficiency (* eta); power flowing wheels -> engine
        // (engine/exhaust braking) adds driveline drag (/ eta).
        bool engineBrakingFlow = outputTorque * outputOmega < -1e-2f;
        float wheelTorque = engineBrakingFlow
            ? outputTorque * _finalDrive / efficiency
            : outputTorque * _finalDrive * efficiency;
        if (!float.IsFinite(wheelTorque)) {
            wheelTorque = 0f;
        }
        if (_debug) {
            GD.Print($"[PWR] step={input.StepIndex} dir={direction} gear={result.EngagedGear} " +
                     $"target={result.TargetGear} phase={result.Phase} fault={result.Fault} " +
                     $"rpm={Sanitize(result.EngineRpm):0} turb={Sanitize(result.TurbineRpm):0} " +
                     $"sr={Sanitize(result.ConverterSlipRatio):0.###} " +
                     $"tr={Sanitize(result.ConverterTorqueRatio):0.###} lock={result.ConverterLocked} " +
                     $"out={outputTorque:0} wheel={wheelTorque:0} ratio={Sanitize(result.Ratio):0.###} " +
                     $"conn={result.PathConnected} thr={_lastThrottle:0.##} " +
                     $"v={forwardSpeed:0.##} outOmega={outputOmega:0.##}");
        }
        for (int i = 0; i < _axleDiffs.Count; i++) {
            _axleDiffs[i].Distribute(wheelTorque * (_axleBias[i] / _totalBias), dt);
        }

        UpdatePhysicalTelemetry(result, efficiency);
    }

    /// <summary>
    /// Maps the legacy D/N/R + shift-button gameplay onto the model's direction request. The old
    /// discrete chain reached neutral/reverse by down-shifting through gear 0 (-1 → 0 → 1); that
    /// semantics is preserved, gated by a low-speed check so a D↔R request at speed is held by the
    /// model's direction gate instead of slamming the mechanism. Shift buttons while in Drive are
    /// passed as one-step manual overrides of the automatic schedule (old "temporary intervention").
    /// </summary>
    private TransmissionDirection ResolveDirection(bool shiftDown, bool shiftUp, float throttle,
        float forwardSpeed, out bool manualUp, out bool manualDown) {
        manualUp = false;
        manualDown = false;

        // Legacy automatic behaviour: a throttle request while in neutral selects Drive again
        // (TransmissionComponent did this automatically from gear 0).
        if (_selectorDirection == TransmissionDirection.Neutral
            && throttle > 0.05f && forwardSpeed > -0.5f) {
            _selectorDirection = TransmissionDirection.Drive;
        }

        if (shiftUp) {
            switch (_selectorDirection) {
                case TransmissionDirection.Reverse:
                    _selectorDirection = TransmissionDirection.Neutral;
                    break;
                case TransmissionDirection.Neutral:
                    _selectorDirection = TransmissionDirection.Drive;
                    break;
                default:
                    manualUp = true;
                    break;
            }
        }

        if (shiftDown) {
            switch (_selectorDirection) {
                case TransmissionDirection.Drive:
                    if (_engagedGear > 1) {
                        manualDown = true;
                    } else if (Mathf.Abs(forwardSpeed) <= DirectionChangeMaxSpeedMs) {
                        _selectorDirection = TransmissionDirection.Neutral;
                    }
                    break;
                case TransmissionDirection.Neutral:
                    if (Mathf.Abs(forwardSpeed) <= DirectionChangeMaxSpeedMs) {
                        _selectorDirection = TransmissionDirection.Reverse;
                    }
                    break;
            }
        }

        return _selectorDirection;
    }

    private void UpdatePhysicalTelemetry(TransmissionStepResult result, float efficiency) {
        float rpm = Sanitize(result.EngineRpm);
        float netTorque = Sanitize(result.EngineTorqueNm);
        EngineState = result.EngineState;
        Engine.Rpm = rpm;
        Engine.OutputTorque = netTorque;
        Engine.DriveTorque = Mathf.Max(netTorque, 0f);
        Engine.DragTorque = Mathf.Max(-netTorque, 0f);
        Engine.GovernorTorque = 0f;
        Engine.ExhaustBrakeTorque = _exhaustBrakeRequested && _lastThrottle < 0.06f
            ? Mathf.Max(-netTorque, 0f)
            : 0f;
        Engine.IdleRpm = _definition?.Engine?.IdleRpm ?? _preset.Engine?.IdleRpm ?? 600f;
        Engine.MaxRpm = _definition?.Engine?.MaxRpm ?? _preset.Engine?.MaxRpm ?? 2200f;

        Transmission.Gear = result.EngagedGear;
        Transmission.CurrentRatio = result.PathConnected ? Sanitize(result.Ratio) : 0f;
        Transmission.TotalRatio = Transmission.CurrentRatio * _finalDrive;
        Transmission.Efficiency = efficiency;
        Transmission.IsShifting = result.Phase is TransmissionPhase.Fill
            or TransmissionPhase.TorqueTransfer or TransmissionPhase.InertiaPhase
            or TransmissionPhase.LockVerify or TransmissionPhase.DirectionChange;

        bool hasConverter = _definition?.Kind == TransmissionKind.PlanetaryAt;
        Converter.Enabled = hasConverter;
        if (hasConverter) {
            Converter.IsLocked = result.ConverterLocked;
            Converter.LockupFactor = result.ConverterLocked ? 1f : 0f;
            Converter.SpeedRatio = Sanitize(result.ConverterSlipRatio);
            Converter.TorqueMultiplier = Sanitize(result.ConverterTorqueRatio);
        } else {
            Converter.IsLocked = false;
            Converter.LockupFactor = 0f;
            Converter.SpeedRatio = 0f;
            Converter.TorqueMultiplier = 1f;
        }
    }

    // ---- Legacy discrete chain (pre-P3 behaviour, fallback only) --------------------------------

    private void UpdateLegacy(float throttle, float clutchInput, bool shiftUp, bool shiftDown,
        float forwardSpeed, float dt) {
        // ---- Driven-wheel average angular velocity (PowerBias weighted) ----
        float drivetrainW = 0f;
        for (int i = 0; i < _axleDiffs.Count; i++) {
            drivetrainW += _axleDiffs[i].AverageAngularVelocity * _axleBias[i];
        }
        drivetrainW /= _totalBias;

        // ---- Longitudinal acceleration estimate (smoothed, for the shift schedule) ----
        float rawAccel = (forwardSpeed - _prevForwardSpeed) / dt;
        _prevForwardSpeed = forwardSpeed;
        _smoothedAccel = Mathf.Lerp(_smoothedAccel, Mathf.Clamp(rawAccel, -4f, 4f),
            1f - Mathf.Exp(-dt / 0.3f));

        // ---- Shift schedule: min(wheel-derived, road-derived) turbine rpm, raised to engine rpm ----
        float totalRatio = _legacyTransmission!.TotalRatio;
        float wheelSpinRpm = Mathf.Abs(drivetrainW * totalRatio) * 60f / Mathf.Tau;
        float roadOmega = _avgWheelRadius > 1e-4f ? Mathf.Abs(forwardSpeed) / _avgWheelRadius : 0f;
        float roadSpeedRpm = Mathf.Abs(roadOmega * totalRatio) * 60f / Mathf.Tau;
        float turbineShiftRpm = Mathf.Min(wheelSpinRpm, roadSpeedRpm);
        float shiftRpm = Mathf.Max(turbineShiftRpm, _legacyEngine!.Rpm);
        _legacyTransmission.Update(shiftRpm, forwardSpeed, throttle, _smoothedAccel,
            shiftUp, shiftDown, dt);

        totalRatio = _legacyTransmission.TotalRatio;
        float turbineRpm = Mathf.Abs(drivetrainW * totalRatio) * 60f / Mathf.Tau;
        bool gearEngaged = _legacyTransmission.Gear != 0 && Mathf.Abs(totalRatio) > 1e-4f;

        // ---- Engine speed target & transmitted torque ----
        float transmittedTorque;
        if (_legacyUseConverter) {
            float targetRpm = _legacyConverter!.ComputeEngineRpmTarget(
                turbineRpm, throttle, gearEngaged, _legacyTransmission.IsShifting,
                forwardSpeed, _legacyEngine.IdleRpm, _legacyEngine.MaxRpm, dt);
            _legacyEngine.Update(throttle, targetRpm, dt);

            if (!gearEngaged || _legacyTransmission.IsShifting) {
                transmittedTorque = 0f;
            } else {
                float pumpTorque = _legacyConverter.ApplyCapacityLimit(
                    _legacyEngine.OutputTorque, _legacyEngine.Rpm);
                transmittedTorque = _legacyConverter.TransformTorque(pumpTorque);
            }
        } else {
            _legacyClutch!.Update(clutchInput, _legacyTransmission.IsShifting, turbineRpm,
                forwardSpeed, _legacyEngine.Rpm, _legacyEngine.IdleRpm, throttle);
            float freeRevRpm = Mathf.Lerp(_legacyEngine.IdleRpm, _legacyEngine.MaxRpm,
                Mathf.Clamp(throttle, 0f, 1f));
            float coupledRpm = Mathf.Max(_legacyEngine.IdleRpm, turbineRpm);
            float targetRpm = Mathf.Lerp(freeRevRpm, coupledRpm, _legacyClutch.Engagement);
            _legacyEngine.Update(throttle, targetRpm, dt);

            transmittedTorque = gearEngaged && !_legacyTransmission.IsShifting
                ? _legacyEngine.OutputTorque * _legacyClutch.Engagement
                : 0f;
        }

        // ---- Wheel torque = turbine/clutch output × gear ratio × final drive × efficiency ----
        float wheelTorque = transmittedTorque * totalRatio * _legacyTransmission.Efficiency;

        bool neutral = !gearEngaged;
        for (int i = 0; i < _axleDiffs.Count; i++) {
            if (neutral) {
                _axleDiffs[i].OutputA.ApplyMotorTorque(0f);
                _axleDiffs[i].OutputB.ApplyMotorTorque(0f);
            } else {
                float axleTorque = wheelTorque * (_axleBias[i] / _totalBias);
                _axleDiffs[i].Distribute(axleTorque, dt);
            }
        }

        SyncLegacyTelemetry();
    }

    private void SyncLegacyTelemetry() {
        if (_legacyEngine == null || _legacyTransmission == null || _legacyConverter == null) {
            return;
        }
        Engine.Rpm = _legacyEngine.Rpm;
        EngineState = _legacyEngine.Rpm > 1f ? EngineRunState.Running : EngineRunState.Off;
        Engine.DriveTorque = _legacyEngine.DriveTorque;
        Engine.GovernorTorque = _legacyEngine.GovernorTorque;
        Engine.OutputTorque = _legacyEngine.OutputTorque;
        Engine.DragTorque = _legacyEngine.DragTorque;
        Engine.ExhaustBrakeTorque = _legacyEngine.ExhaustBrakeTorque;
        Engine.IdleRpm = _legacyEngine.IdleRpm;
        Engine.MaxRpm = _legacyEngine.MaxRpm;

        Transmission.Gear = _legacyTransmission.Gear;
        Transmission.CurrentRatio = _legacyTransmission.CurrentRatio;
        Transmission.TotalRatio = _legacyTransmission.TotalRatio;
        Transmission.Efficiency = _legacyTransmission.Efficiency;
        Transmission.IsShifting = _legacyTransmission.IsShifting;

        Converter.Enabled = _legacyConverter.Enabled;
        Converter.LockupFactor = _legacyConverter.LockupFactor;
        Converter.SpeedRatio = _legacyConverter.SpeedRatio;
        Converter.TorqueMultiplier = _legacyConverter.TorqueMultiplier;
        Converter.IsLocked = _legacyConverter.IsLocked;
    }

    private static float Sanitize(float value) => float.IsFinite(value) ? value : 0f;
}
