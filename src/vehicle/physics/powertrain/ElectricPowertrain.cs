using System;
using System.Collections.Generic;
using BusDriver.Core.Vehicle.Powertrain;
using BusDriver.Core.Vehicle.Transmission;
using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Godot-side battery-electric powertrain adapter (P1, see <c>docs/electrified-powertrain-impl.md</c>
/// §5.1/§5.6). One instance per vehicle: it owns the engine-independent
/// <see cref="ElectrifiedPowertrainController"/>, the driven-axle <see cref="DifferentialComponent"/>s
/// and the fixed reduction between the central motor and the driven wheels.
///
/// <para><b>Two-phase step (driven by <see cref="VehicleController"/>)</b>:
/// <list type="number">
/// <item><see cref="BeginStep"/> maps the vehicle state (pedals, selector, interlocks, driven-axle
/// speed) into a <see cref="PowertrainStepRequest"/>, advances HV/accessory/temperature timers in the
/// core and applies the drive proposal to the driven wheels through the differentials. Phase 1 never
/// deducts energy.</item>
/// <item><see cref="BlendServiceBrakes"/> replaces part of the per-wheel friction service demand with
/// regen torque (<c>wheel.RegenTorque)</c> so the total braking demand is preserved. Coast regen (no
/// brake pedal) is additive instead of replacing friction.</item>
/// <item><see cref="CommitStep"/> collects the <i>actually executed</i> per-wheel work after every
/// <c>wheel.Step</c>, converts it to the motor shaft and settles battery energy / temperatures
/// exactly once per step. The resulting <see cref="Snapshot"/> is the authoritative end-of-step state
/// read by HUD, telemetry, lights and audio.</item>
/// </list></para>
///
/// <para><b>Units and signs</b>: N·m at the motor shaft unless a name says otherwise; s, m/s, rad/s,
/// kW, kWh, °C. Battery terminal power is positive while discharging (§4). Regen is applied as a
/// non-negative resisting torque magnitude at the wheels; the executed work book is positive in both
/// directions and settled with the correct driveline efficiency.</para>
public sealed class ElectricPowertrain {
    /// <summary>Below this speed (m/s) the vehicle is not considered to be moving for the brake lamp.</summary>
    private const float MovingSpeedThresholdMs = 0.5f;

    /// <summary>Minimum realized wheel-end regen torque (N·m) for the brake lamp to count it as braking.</summary>
    private const float BrakeLampRegenThresholdNm = 100f;

    private readonly VehiclePreset _preset;
    private readonly IReadOnlyList<VehicleAxle> _axles;
    private readonly ElectricPowertrainDefinition _definition;

    // ---- physical transmission (core SingleSpeedModel; null = legacy adapter math) --------------
    private readonly ITransmissionModel? _transmissionModel;
    private readonly TransmissionDefinition? _transmissionDefinition;
    private readonly string _transmissionSource = "";
    private float _modelMotorWorkJ;
    private float _modelMotorOmegaRadPerSec;
    private float _modelOutputTorqueNm;
    private bool _modelFaultLogged;
    private TransmissionStepResult? _modelResult;

    private readonly List<DifferentialComponent> _drivenAxles = new();
    private readonly List<float> _axleBias = new();
    private readonly List<int> _drivenAxleIndices = new();
    private readonly List<WheelController> _drivenWheels = new();
    private readonly List<bool> _drivenWheelMask = new();
    private readonly List<float> _prevWheelAngularVelocity = new();

    private ElectrifiedPowertrainController _controller;
    private float _totalBias = 1f;

    private PowertrainProposal? _proposal;
    private PowertrainStepResult? _snapshot;
    private long _nextStepIndex;
    private long _begunStepIndex;
    private bool _hasBegun;

    private bool _chargePlugInserted;
    private bool _powerOnRequested = true;
    private DriveSelector _selector = DriveSelector.Neutral;
    private float _ambientTempC;
    private bool _externalChargingSuppressed;

    private float _lastThrottle;
    private float _lastBrakePedal;
    private bool _lastGrounded;
    private float _prevDrivenAxleOmega;
    private float _appliedDriveMotorTorqueNm;
    private float _appliedRegenMotorTorqueNm;
    private float _regenAppliedAtWheelsNm;
    private bool _brakeLampActive;

    /// <summary>
    /// Creates the adapter for a preset that carries a battery-electric profile and the already-built
    /// axle list. Throws when the preset has no electrified profile (assembly bug) or a non-BEV kind.
    /// <paramref name="transmission"/> is the physical single-speed definition resolved by
    /// <see cref="TransmissionCatalogLoader"/>; when null/unavailable the adapter keeps its legacy
    /// reduction/efficiency math (and the caller reports the configuration error).
    /// </summary>
    public ElectricPowertrain(VehiclePreset preset, IReadOnlyList<VehicleAxle> axles,
        TransmissionDefinition? transmission = null) {
        _preset = preset ?? throw new ArgumentNullException(nameof(preset));
        _axles = axles ?? Array.Empty<VehicleAxle>();
        ElectrifiedPowertrainPreset profile = preset.Electrified
            ?? throw new ArgumentException(
                "ElectricPowertrain requires VehiclePreset.Electrified (BatteryElectric profile).",
                nameof(preset));
        if (profile.Kind != PowertrainKind.BatteryElectric) {
            throw new ArgumentException(
                $"ElectricPowertrain only supports BatteryElectric profiles (got {profile.Kind}).",
                nameof(preset));
        }

        _definition = profile.ToDefinition();
        _controller = new ElectrifiedPowertrainController(_definition);
        _ambientTempC = _definition.Motor.AmbientTempC;

        if (transmission != null) {
            try {
                if (transmission.Kind != TransmissionKind.SingleSpeed) {
                    throw new TransmissionConfigurationException(
                        $"{transmission.Id}: expected single_speed, got {TransmissionKindIds.ToId(transmission.Kind)}");
                }
                _transmissionModel = TransmissionModelFactory.Create(transmission);
                _transmissionDefinition = transmission;
                _transmissionSource = transmission.BindingSource;
                float ratio = transmission.SingleSpeed?.Ratio ?? 1f;
                GD.Print($"{preset.DisplayName}: BEV mechanical path = '{transmission.Id}' " +
                         $"(single_speed ratio={ratio:0.###}, eff={transmission.Efficiency:0.###}, " +
                         $"source={_transmissionSource})");
            } catch (Exception e) {
                GD.PushError($"{preset.DisplayName}: BEV physical transmission '{transmission.Id}' " +
                             $"unavailable ({e.Message}); keeping the legacy reduction/efficiency path.");
                _transmissionModel = null;
                _transmissionDefinition = null;
            }
        }

        BuildDrivetrain();
    }

    // ---------------------------------------------------------------------------------------------
    // Immutable definition / authoritative snapshot
    // ---------------------------------------------------------------------------------------------

    /// <summary>Profile copied into the engine-independent core definition.</summary>
    public ElectricPowertrainDefinition Definition => _definition;

    /// <summary>Last accepted end-of-step snapshot, or null before the first commit.</summary>
    public PowertrainStepResult? Snapshot => _snapshot;

    /// <summary>Physical single-speed model, or null when the legacy adapter math is in use.</summary>
    public ITransmissionModel? TransmissionModel => _transmissionModel;

    /// <summary>Resolved physical transmission definition (null in the legacy path).</summary>
    public TransmissionDefinition? TransmissionDefinition => _transmissionDefinition;

    /// <summary>Last physical single-speed result (null in the legacy path); read-only HUD mirror.</summary>
    public TransmissionStepResult? TransmissionResult => _modelResult;

    /// <summary>Human-readable transmission configuration (binding source included).</summary>
    public string TransmissionDescription => _transmissionModel?.Describe()
        ?? $"legacy reduction ({_definition.Drivetrain.ReductionRatio:0.###} / " +
           $"{_definition.Drivetrain.DriveEfficiency:0.###})";

    /// <summary>Delivered torque at the single-speed output shaft (axle side), N·m (last step).</summary>
    public float TransmissionOutputTorqueNm => _modelOutputTorqueNm;

    /// <summary>Motor shaft speed reported by the physical model, rad/s (last step).</summary>
    public float TransmissionMotorOmegaRadPerSec => _modelMotorOmegaRadPerSec;

    /// <summary>Motor mechanical work executed by the physical model in the last step, J.</summary>
    public float TransmissionMotorWorkJ => _modelMotorWorkJ;

    // ---------------------------------------------------------------------------------------------
    // Traction program (TP1/TP2): read-only physical state + lifecycle hook
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Authoritative per-step traction-program state (program id/status, branch/stage, acoustic map,
    /// carrier, synchronization, voltage, power region, transition). Prefers the committed snapshot;
    /// before the first commit it falls back to the controller's live state, and to <c>default</c>
    /// (Legacy, no stage) when no program controller exists. Audio/HUD read this, never the reverse.
    /// </summary>
    public DriveProgramState DriveProgramState =>
        _snapshot?.Drive.Program ?? _controller.DriveProgram?.State ?? default;

    /// <summary>Compiled program shared by the definition (null on the legacy carrier path).</summary>
    public CompiledTractionProgram? TractionProgram => _definition.TractionProgram;

    /// <summary>Observable program status (Legacy / Loaded / InvalidFallback / Limited).</summary>
    public DriveProgramStatus DriveProgramStatus => _definition.TractionProgramStatus;

    /// <summary>
    /// Compact one-line program summary for HUD/logs (id, status, branch/stage, acoustic map); returns
    /// <c>"legacy"</c> when no program stage is active. Verbose HUD detail builds on
    /// <see cref="DriveProgramState"/>.
    /// </summary>
    public string DriveProgramStatusLine => FormatDriveProgramStatus(DriveProgramState);

    /// <summary>Number of program transitions drained from the per-vehicle transition log so far.</summary>
    public int DriveProgramTransitionCount { get; private set; }

    /// <summary>
    /// Drain one pending program-transition event (simulation step/time, from/to, kind/reason, guard,
    /// min-hold blocking, carrier/sync). Normal driving already drains the log (see
    /// <see cref="DrainDriveProgramTransitions"/>); this is for dev tools/HUD consumers.
    /// </summary>
    public bool TryDequeueDriveProgramTransition(out TractionTransitionEvent transition) {
        if (_controller.DriveProgram != null) {
            return _controller.DriveProgram.TryDequeueTransition(out transition);
        }

        transition = default;
        return false;
    }

    /// <summary>
    /// Clears the per-vehicle program runtime state (stage, guard/residency timers, transition events,
    /// synchronization capture) without touching the shared compiled program or the energy state.
    /// Teleport/respawn hooks call this; <see cref="Reset"/> and <see cref="RestoreSession"/> already
    /// rebuild/reset the controller, which does the same.
    /// </summary>
    public void ResetDriveProgram() => _controller.ResetDriveProgram();

    /// <summary>Shared one-line formatter used by the BEV, hybrid and debug HUD program lines.</summary>
    public static string FormatDriveProgramStatus(in DriveProgramState state) {
        if (!state.HasStage) {
            if (state.Status == DriveProgramStatus.Legacy) {
                return string.IsNullOrEmpty(state.ProgramId) ? "legacy" : $"legacy ({state.ProgramId})";
            }
            string detail = string.IsNullOrEmpty(state.ProgramId) ? "" : $" '{state.ProgramId}'";
            return $"{state.Status}{detail}" +
                   (string.IsNullOrEmpty(state.StatusMessage) ? "" : $": {state.StatusMessage}");
        }

        string program = string.IsNullOrEmpty(state.ProgramId) ? "(no program)" : state.ProgramId;
        string branch = string.IsNullOrEmpty(state.BranchId) ? "-" : state.BranchId;
        string stage = string.IsNullOrEmpty(state.StageId) ? "-" : state.StageId;
        string map = string.IsNullOrEmpty(state.AcousticMapId) ? "-" : state.AcousticMapId;
        return $"{program} {state.Status} rev 0x{state.ProgramRevision:X8} | " +
               $"{branch}[{state.BranchIndex}] {stage}[{state.StageIndex}] map {map} | " +
               $"sync {state.SynchronizationState} | fc {state.ResolvedCarrierHz:0.#} Hz" +
               (state.CarrierLimited ? " (limited)" : "") +
               $" (req {state.RequestedCarrierHz:0.#}) q {state.RequestedPulseRatio:0.##}/" +
               $"{state.ResolvedPulseRatio:0.###} | V {state.VoltageRequestV:0}/{state.AvailableVoltageV:0}" +
               (state.VoltageUtilizationAvailable ? $" util {state.VoltageUtilization:0.00}" : " util n/a") +
               $" | {state.PowerRegion} | transition {state.TransitionKind}" +
               (state.TransitionSequence > 0
                   ? $" #{state.TransitionSequence} {state.TransitionProgress:0.00}"
                   : "");
    }

    // ---------------------------------------------------------------------------------------------
    // Live state (safe to read every frame by HUD / telemetry / lights / audio)
    // ---------------------------------------------------------------------------------------------

    /// <summary>Active driver selection (D/N/R) mirrored from <see cref="VehicleController.Selector"/>.</summary>
    public DriveSelector Selector => _selector;

    /// <summary>HV READY.</summary>
    public bool Ready => _snapshot?.Ready ?? _proposal?.Ready ?? (_controller.Hv.State == HighVoltageState.Ready);

    /// <summary>Current high-voltage state.</summary>
    public HighVoltageState HvState => _snapshot?.HvState ?? _proposal?.HvState ?? _controller.Hv.State;

    /// <summary>Charging session active (plug inserted and HV state machine in Charging).</summary>
    public bool Charging => _chargePlugInserted && HvState == HighVoltageState.Charging;

    /// <summary>Battery SOC inside the usable energy window, [0,1].</summary>
    public float Soc => _snapshot?.BatterySoc ?? _proposal?.BatterySoc ?? _controller.Soc;

    /// <summary>Remaining battery energy inside the usable window, kWh.</summary>
    public float EnergyKwh => _snapshot?.BatteryEnergyKwh ?? _proposal?.BatteryEnergyKwh ?? _controller.EnergyKwh;

    /// <summary>Battery pack temperature, °C.</summary>
    public float BatteryTempC => _snapshot?.BatteryTempC ?? _proposal?.BatteryTempC ?? _controller.Battery.TemperatureC;

    /// <summary>Motor / inverter temperature, °C.</summary>
    public float MotorTempC => _snapshot?.MotorTempC ?? _proposal?.MotorTempC ?? _controller.Motor.TemperatureC;

    /// <summary>Motor shaft speed, rpm (positive forward).</summary>
    public float MotorRpm => _snapshot?.MotorRpm ?? _proposal?.MotorRpm ?? 0f;

    /// <summary>Motor shaft torque, N·m (positive = drive, negative = regen).</summary>
    public float MotorTorqueNm => _snapshot?.MotorTorqueNm ?? _proposal?.MotorTorqueNm ?? 0f;

    /// <summary>Motor mechanical power, kW (positive = driving).</summary>
    public float DrivePowerKw => _snapshot != null ? Mathf.Max(_snapshot.MotorMechanicalPowerKw, 0f) : 0f;

    /// <summary>Motor mechanical regen power, kW (positive = absorbing).</summary>
    public float RegenPowerKw => _snapshot != null ? Mathf.Max(-_snapshot.MotorMechanicalPowerKw, 0f) : 0f;

    /// <summary>Auxiliary (non-compressor) DC load, kW.</summary>
    public float AuxPowerKw => _snapshot?.AuxPowerKw ?? _proposal?.AuxLoadKw ?? 0f;

    /// <summary>Charger DC power accepted this step, kW (&gt;= 0).</summary>
    public float ChargerPowerKw => _snapshot?.ChargerPowerKw ?? _proposal?.ChargerPowerKw ?? 0f;

    /// <summary>
    /// Capability estimate of the drive power currently available at the motor shaft, kW. Combines the
    /// motor peak power with the temperature-derated torque boundary and the battery discharge limit.
    /// </summary>
    public float AvailableDrivePowerKw {
        get {
            float peakTorque = Mathf.Max(_definition.Motor.PeakTorqueNm, 1e-3f);
            float maxTorque = _proposal?.MaxDriveTorqueNm ?? 0f;
            float fraction = Mathf.Clamp(maxTorque / peakTorque, 0f, 1f);
            float capability = Mathf.Min(Mathf.Max(_definition.Motor.PeakPowerKw, 0f),
                Mathf.Max(_definition.Battery.MaxDischargePowerKw, 0f));
            return Mathf.Max(capability * fraction, 0f);
        }
    }

    /// <summary>Range estimate from recent net consumption, km (0 = unavailable).</summary>
    public float RangeKmEstimate => _snapshot?.RangeKmEstimate ?? _controller.RangeKmEstimate;

    /// <summary>Cumulative distance driven by committed steps, m.</summary>
    public float DistanceTravelledM => _controller.DistanceTravelledM;

    /// <summary>Reasons the drive torque boundary is reduced.</summary>
    public TorqueLimitReason DriveLimit => _snapshot?.DriveLimit ?? _proposal?.DriveLimit ?? TorqueLimitReason.None;

    /// <summary>Reasons the regen torque boundary is reduced.</summary>
    public RegenLimitReason RegenLimit => _snapshot?.RegenLimit ?? _proposal?.RegenLimit ?? RegenLimitReason.None;

    /// <summary>Drive torque proposed but not realized this step, N·m.</summary>
    public float UnfulfilledDriveTorqueNm => _snapshot?.UnfulfilledDriveTorqueNm ?? 0f;

    /// <summary>Regen torque proposed but not realized this step, N·m.</summary>
    public float UnfulfilledRegenTorqueNm => _snapshot?.UnfulfilledRegenTorqueNm ?? 0f;

    /// <summary>
    /// True while the electric air compressor is running (the same flag is handed to the brake
    /// controller so air consumption and electric load can never disagree).
    /// </summary>
    public bool CompressorRunning => _proposal?.CompressorRunning ?? false;

    /// <summary>Air compressor electric load, kW.</summary>
    public float CompressorPowerKw => _snapshot?.CompressorPowerKw ?? _proposal?.CompressorKw ?? 0f;

    /// <summary>
    /// True only while regen is actually braking the moving vehicle (realized regen torque above the
    /// threshold with the brake pedal applied) — pure coasting does not light the brake lamps.
    /// </summary>
    public bool BrakeLampActive => _brakeLampActive;

    /// <summary>Applied regen torque at the driven wheels, N·m at the wheels (sum over driven wheels).</summary>
    public float RegenBrakeTorqueNm => _regenAppliedAtWheelsNm;

    /// <summary>Charging plug physically inserted (drive interlock).</summary>
    public bool ChargePlugInserted => _chargePlugInserted;

    /// <summary>HV power-on request (key on). True by default once the vehicle is spawned.</summary>
    public bool PowerOnRequested => _powerOnRequested;

    /// <summary>
    /// Ambient temperature used by the core thermal/accessory model, °C. Defaults to the profile's
    /// motor ambient; override with <see cref="SetAmbientTemperature"/> for cold/hot tests and depots.
    /// </summary>
    public float AmbientTemperatureC => _ambientTempC;

    /// <summary>Core charging model shared with the depot charging state machine (P3).</summary>
    public ChargingModel ChargingModel => _controller.ChargingModel;

    /// <summary>
    /// Creates an independent charging model from the same profile (depot charging uses its own
    /// plug-in session timer; the adapter's model keeps the normal driving/HV session state).
    /// </summary>
    public ChargingModel CreateChargingModel() => new(_definition.Charging, _definition.Battery);

    /// <summary>Core battery model (authoritative energy state; diagnostics and depot charging).</summary>
    public BatteryModel Battery => _controller.Battery;

    /// <summary>Seconds the charging plug has been engaged in the current charging session.</summary>
    public float ChargingSessionSeconds => _controller.ChargingSessionSeconds;

    /// <summary>Cumulative battery terminal energy discharged, kWh.</summary>
    public float TotalConsumedKwh => _controller.TotalConsumedKwh;

    /// <summary>Cumulative regen mechanical work at the motor shaft, kWh.</summary>
    public float TotalRegenKwh => _controller.TotalRegenKwh;

    /// <summary>Cumulative battery terminal energy charged (regen/charger), kWh.</summary>
    public float TotalChargedKwh => _controller.TotalChargedKwh;

    /// <summary>Cumulative auxiliary load energy (excluding compressor), kWh.</summary>
    public float TotalAuxKwh => _controller.TotalAuxKwh;

    /// <summary>Cumulative air-compressor energy, kWh.</summary>
    public float TotalCompressorKwh => _controller.TotalCompressorKwh;

    // ---------------------------------------------------------------------------------------------
    // Driver / external commands
    // ---------------------------------------------------------------------------------------------

    /// <summary>Inserts/removes the charging plug. Plugged-in vehicles cannot produce drive torque.</summary>
    public void SetChargePlugInserted(bool inserted) {
        if (_chargePlugInserted == inserted) {
            return;
        }
        _chargePlugInserted = inserted;
        GD.Print($"{_preset.DisplayName}: charging plug {(inserted ? "inserted (drive interlocked)" : "removed")}.");
    }

    /// <summary>HV power on/off request (key). Power-off makes the HV state machine leave READY.</summary>
    public void SetPowerRequested(bool on) {
        _powerOnRequested = on;
    }

    /// <summary>
    /// Debug/test hook: set the ambient temperature (°C) fed into the core thermal/accessory model
    /// (battery/motor cooling, cabin heating request). Non-finite values are ignored.
    /// </summary>
    public void SetAmbientTemperature(float celsius) {
        if (!float.IsFinite(celsius)) {
            return;
        }
        _ambientTempC = celsius;
    }

    /// <summary>
    /// P3 depot hook: while enabled, the route/depot layer owns the charger settlement through the
    /// core depot charging controller, so this adapter must not settle the same charger energy again
    /// in <see cref="BeginStep"/>. Default false (normal charging is settled by this adapter).
    /// </summary>
    public void SetExternalChargingSuppressed(bool suppressed) {
        _externalChargingSuppressed = suppressed;
    }

    /// <summary>Debug/test hook: clamp and set the battery SOC (0..1), reseeding the core battery state.</summary>
    public void SetBatterySoc(float soc) {
        _controller.Battery.Reset(Mathf.Clamp(soc, 0f, 1f), _controller.Battery.TemperatureC);
        GD.Print($"{_preset.DisplayName}: battery SOC forced to {_controller.Soc:F3}.");
    }

    /// <summary>
    /// P3 session persistence: capture the authoritative energy/distance/totals snapshot.
    /// <paramref name="simTimeSeconds"/> is the caller's simulated clock, never wall-clock time.
    /// </summary>
    public ElectrifiedSessionState CaptureSession(float simTimeSeconds, bool paused) =>
        _controller.CaptureSession(simTimeSeconds, paused);

    /// <summary>
    /// P3 session persistence: restore energy/distance/totals (respawn, save-game load, teleport).
    /// Call between physics steps. Energy is authoritative on load; a teleport adds no travel.
    /// </summary>
    public void RestoreSession(ElectrifiedSessionState state) {
        _controller.RestoreSession(state);
        _transmissionModel?.Reset();
        _proposal = null;
        _snapshot = null;
        _hasBegun = false;
        GD.Print($"{_preset.DisplayName}: electrified session restored " +
                 $"(energy {state.EnergyKwh:F4} kWh, SOC {state.Soc:F4}, " +
                 $"distance {state.DistanceTravelledM:F1} m).");
    }

    /// <summary>
    /// Resets the runtime state: SOC back to <see cref="BatteryDefinition.InitialSoc"/>, temperature to
    /// ambient, timers and the torque slew cleared. The selector, plug and power-request state are
    /// driver state and are kept.
    /// </summary>
    public void Reset() {
        _controller = new ElectrifiedPowertrainController(_definition);
        _transmissionModel?.Reset();
        _modelMotorWorkJ = 0f;
        _modelMotorOmegaRadPerSec = 0f;
        _modelOutputTorqueNm = 0f;
        _modelFaultLogged = false;
        _ambientTempC = _definition.Motor.AmbientTempC;
        _externalChargingSuppressed = false;
        _proposal = null;
        _snapshot = null;
        _nextStepIndex = 0L;
        _begunStepIndex = 0L;
        _hasBegun = false;
        _lastThrottle = 0f;
        _lastBrakePedal = 0f;
        _lastGrounded = false;
        _prevDrivenAxleOmega = 0f;
        _appliedDriveMotorTorqueNm = 0f;
        _appliedRegenMotorTorqueNm = 0f;
        _regenAppliedAtWheelsNm = 0f;
        _brakeLampActive = false;
        for (int i = 0; i < _prevWheelAngularVelocity.Count; i++) {
            _prevWheelAngularVelocity[i] = 0f;
        }
        foreach (WheelController wheel in _drivenWheels) {
            wheel.RegenTorque = 0f;
        }
    }

    // ---------------------------------------------------------------------------------------------
    // Documented step order (called by VehicleController)
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Phase 1–2: maps the vehicle state into the core request, advances HV / accessory / temperature
    /// state and applies the drive proposal (motor shaft torque → differential → driven wheels).
    /// Must run before the brake controller update. Does not settle energy.
    /// </summary>
    public void BeginStep(VehicleController vehicle, float dt) {
        if (vehicle == null) {
            return;
        }

        UpdateSelector(vehicle);

        _lastThrottle = Mathf.Clamp(vehicle.Input.Throttle, 0f, 1f);
        _lastBrakePedal = Mathf.Clamp(vehicle.Input.Brake, 0f, 1f);
        // Whole-vehicle ground contact is one physics step delayed by construction (the wheels have
        // not run for this step yet); this is the documented P0/P1 feedback behaviour.
        _lastGrounded = vehicle.GroundedWheelCount > 0;

        float drivenAxleOmega = DrivenAxleAngularVelocity();
        _prevDrivenAxleOmega = drivenAxleOmega;

        var request = new PowertrainStepRequest {
            StepIndex = _nextStepIndex,
            Dt = dt,
            Throttle = _lastThrottle,
            BrakePedal = _lastBrakePedal,
            Selector = _selector,
            ParkingBrakeEngaged = ParkingBrakeEngaged(vehicle),
            DoorOpen = vehicle.Doors is { IsOpenOrMoving: true },
            ChargingPlugInserted = !_externalChargingSuppressed && _chargePlugInserted,
            PowerOnRequested = _powerOnRequested,
            PowerOffRequested = !_powerOnRequested,
            Grounded = _lastGrounded,
            ForwardSpeedMs = vehicle.ForwardSpeed,
            DrivenAxleAngularVelocityRadPerSec = drivenAxleOmega,
            AbsActive = vehicle.Aids != null && vehicle.Aids.AbsActive,
            ShiftInProgress = false,
            MechanicalPathEngaged = _selector != DriveSelector.Neutral,
            AmbientTempC = _ambientTempC,
            ReservoirPressureBar = vehicle.Brakes?.ReservoirPressureBar ?? 0f,
            CompressorPowerAvailable = CompressorPowerAvailable(),
            HvacOn = vehicle.HvacOn || _definition.Accessories.HvacAlwaysOn,
            Paused = false,
        };

        _proposal = _controller.BeginStep(in request);
        // P3: settle the external charger energy for this step (CommitStep excludes it from P_terminal
        // so it is never counted twice). Suppressed while the depot charging controller owns the plug.
        if (!_externalChargingSuppressed) {
            _controller.ApplyExternalCharging(dt, in request);
        }
        _begunStepIndex = request.StepIndex;
        _hasBegun = true;
        _nextStepIndex = request.StepIndex + 1;
        DrainDriveProgramTransitions();
        StepTransmissionModel(vehicle, dt, drivenAxleOmega);
        ApplyDriveTorque(dt);
    }

    /// <summary>
    /// Drain the bounded program transition log (simulation step/time, never wall clock). The log entry
    /// is only produced on an actual transition, so no per-physics-frame work or disk IO happens; when
    /// <c>BUSDRIVER_DRIVE_PROGRAM_LOG=1</c> each transition is printed once (rate-limited naturally by
    /// transition frequency, not every frame).
    /// </summary>
    void DrainDriveProgramTransitions() {
        TractionProgramController? program = _controller.DriveProgram;
        if (program == null) {
            return;
        }

        bool logRead = false;
        bool logEnabled = false;
        while (program.TryDequeueTransition(out TractionTransitionEvent transition)) {
            DriveProgramTransitionCount++;
            if (!logRead) {
                logEnabled = System.Environment.GetEnvironmentVariable("BUSDRIVER_DRIVE_PROGRAM_LOG") == "1";
                logRead = true;
            }

            if (!logEnabled) {
                continue;
            }

            GD.Print($"[DriveProgram] {_preset.DisplayName} step={transition.StepIndex} " +
                     $"t={transition.ProgramTimeSeconds:F3}s {transition.FromStageId}->" +
                     $"{transition.ToStageId} {transition.Kind}/{transition.Reason} " +
                     $"fe={transition.ElectricalHz:F1}Hz fc={transition.RequestedCarrierHz:F0}->" +
                     $"{transition.ResolvedCarrierHz:F0}Hz guard={transition.GuardSatisfied} " +
                     $"minHoldBlocked={transition.BlockedByMinHold} " +
                     $"limited={transition.CarrierLimited} sync={transition.SynchronizationState}");
        }
    }

    /// <summary>
    /// Phase 5: blends the regen proposal into the per-wheel service brake demand set by
    /// <see cref="BrakeController"/>. Runs after the brake update and before the driving aids, so ABS
    /// can still reduce the remaining friction torque. Total braking demand is preserved for a braked
    /// step; coast regen (pedal released) is additive because there is no friction demand to replace.
    /// </summary>
    public void BlendServiceBrakes(VehicleController vehicle, float dt) {
        _regenAppliedAtWheelsNm = 0f;
        _appliedRegenMotorTorqueNm = 0f;
        if (vehicle == null) {
            return;
        }

        IReadOnlyList<WheelController> wheels = vehicle.GetWheels();
        // Never leave a regen torque from the previous step on the wheels: every early return below
        // (airborne, interlock, ABS, low speed) must leave the friction channel alone. Otherwise a
        // stale RegenTorque would keep braking (and its work book would describe a different step).
        for (int i = 0; i < wheels.Count; i++) {
            wheels[i].RegenTorque = 0f;
        }
        if (_proposal == null) {
            return;
        }

        float motorRegen = Mathf.Max(_proposal.RegenTorqueNm, 0f);
        float speedMs = Mathf.Abs(vehicle.ForwardSpeed);
        float minRegenSpeedMs = Mathf.Max(_definition.Traction.RegenMinSpeedMs, 0f);
        bool regenPermitted = _proposal.Ready
                              && !_chargePlugInserted
                              && _lastGrounded
                              && speedMs >= minRegenSpeedMs
                              && !_proposal.RegenLimit.HasFlag(RegenLimitReason.AbsActive)
                              && !_proposal.RegenLimit.HasFlag(RegenLimitReason.Airborne)
                              && !_proposal.RegenLimit.HasFlag(RegenLimitReason.NoMechanicalPath);
        if (!regenPermitted || motorRegen <= 1e-3f) {
            return;
        }

        IReadOnlyList<float>? serviceDemand = vehicle.Brakes?.ServiceBrakeTorquePerWheel;
        float reduction = ReductionRatio();
        float regenEfficiency = DrivelineRegenEfficiency();
        // Regen energy flows wheel -> motor, so the driveline efficiency multiplies in that direction:
        //   W_motor = W_wheel * eta, and therefore the wheel torque that realizes a motor-shaft regen
        //   torque is T_wheel = T_motor * reduction / eta (the inverse mapping). Using
        //   T_motor * reduction * eta here would double-apply the efficiency (eta^2) and settle more
        //   motor energy than the wheel actually absorbed.
        float axleRegenTotal = motorRegen * reduction / regenEfficiency;
        bool coasting = _lastBrakePedal <= 0.02f;

        for (int drivenIndex = 0; drivenIndex < _drivenAxles.Count; drivenIndex++) {
            int axleIndex = _drivenAxleIndices[drivenIndex];
            int leftIndex = axleIndex * 2;
            int rightIndex = leftIndex + 1;
            if (leftIndex < 0 || rightIndex >= wheels.Count) {
                continue;
            }

            WheelController left = wheels[leftIndex];
            WheelController right = wheels[rightIndex];
            float requestPerWheel = axleRegenTotal * (_axleBias[drivenIndex] / _totalBias) * 0.5f;
            float serviceLeft = ServiceDemand(serviceDemand, leftIndex, left);
            float serviceRight = ServiceDemand(serviceDemand, rightIndex, right);

            // A braked step must not increase the total braking demand: regen only replaces friction.
            // Coasting has no friction demand, so the coast regen is applied on top.
            float allowed = coasting
                ? requestPerWheel
                : Mathf.Min(requestPerWheel, Mathf.Min(serviceLeft, serviceRight));
            allowed = Mathf.Max(allowed, 0f);
            if (allowed <= 1e-3f) {
                continue;
            }

            left.RegenTorque = allowed;
            right.RegenTorque = allowed;
            if (serviceDemand != null) {
                left.BrakeTorque = Mathf.Max(serviceLeft - allowed, 0f);
                right.BrakeTorque = Mathf.Max(serviceRight - allowed, 0f);
            } else {
                left.BrakeTorque = Mathf.Max(left.BrakeTorque - allowed, 0f);
                right.BrakeTorque = Mathf.Max(right.BrakeTorque - allowed, 0f);
            }

            _regenAppliedAtWheelsNm += 2f * allowed;
        }

        if (_regenAppliedAtWheelsNm > 0f) {
            float wheelEndPerMotor = Mathf.Max(reduction / regenEfficiency, 1e-6f);
            _appliedRegenMotorTorqueNm = _regenAppliedAtWheelsNm / wheelEndPerMotor;
        }
    }

    /// <summary>
    /// Phase 5–6: collects the executed per-wheel work after every <c>wheel.Step</c>, converts it to the
    /// motor shaft (driveline efficiency applied in the energy-flow direction) and settles the battery
    /// energy / temperatures exactly once for this step. Publishes <see cref="Snapshot"/>.
    /// </summary>
    public void CommitStep(VehicleController vehicle, float dt) {
        if (vehicle == null || !_hasBegun || _proposal == null) {
            return;
        }

        IReadOnlyList<WheelController> wheels = vehicle.GetWheels();
        bool airborne = wheels.Count == 0;
        for (int i = 0; i < wheels.Count; i++) {
            if (wheels[i].IsGrounded) {
                airborne = false;
                break;
            }
        }

        var execution = new PowertrainExecution {
            StepIndex = _begunStepIndex,
            Airborne = airborne,
        };

        bool useModel = _transmissionModel != null;
        float driveEfficiency = DrivelineDriveEfficiency();
        float regenEfficiency = DrivelineRegenEfficiency();
        float totalDriveWorkJ = 0f;
        float totalRegenWorkJ = 0f;
        float realizedRegenTorque = 0f;

        for (int i = 0; i < wheels.Count; i++) {
            WheelController wheel = wheels[i];
            bool driven = i < _drivenWheelMask.Count && _drivenWheelMask[i];
            float meanOmega = i < _prevWheelAngularVelocity.Count
                ? 0.5f * (_prevWheelAngularVelocity[i] + wheel.AngularVelocity)
                : wheel.AngularVelocity;

            float motorDriveWorkJ = 0f;
            float motorRegenWorkJ = 0f;
            if (driven && !airborne && !useModel) {
                // Legacy path: wheel work is already at the wheel (no gear ratio to re-apply). The
                // driveline efficiency converts to the motor shaft in the energy-flow direction:
                // drive: motor work = wheel work / eta, regen: motor work = wheel work * eta.
                motorDriveWorkJ = Mathf.Max(wheel.DriveWorkJ, 0f) / driveEfficiency;
                motorRegenWorkJ = Mathf.Max(wheel.RegenWorkJ, 0f) * regenEfficiency;
            } else if (driven && !airborne) {
                // Physical model: drive work comes from the model's own motor-shaft ledger (below), so
                // the wheel ledger must not be converted a second time. Regen still uses the executed
                // wheel ledger because the adapter owns the regen torque path.
                motorRegenWorkJ = Mathf.Max(wheel.RegenWorkJ, 0f) * regenEfficiency;
            }

            totalDriveWorkJ += motorDriveWorkJ;
            totalRegenWorkJ += motorRegenWorkJ;
            realizedRegenTorque += driven ? Mathf.Abs(wheel.ExecutedRegenTorque) : 0f;

            execution.Wheels.Add(new WheelExecutionFeedback {
                WheelIndex = i,
                Driven = driven,
                WheelAngularVelocityRadPerSec = meanOmega,
                MotorDriveWorkJ = motorDriveWorkJ,
                MotorRegenWorkJ = motorRegenWorkJ,
                FrictionBrakeWorkJ = wheel.FrictionBrakeWorkJ,
                ParkingBrakeWorkJ = wheel.ParkingBrakeWorkJ,
                RollingResistanceWorkJ = wheel.RollingResistanceWorkJ,
                ResidualJ = wheel.ResidualWorkJ,
                RealizedRegenTorqueNm = wheel.ExecutedRegenTorque,
                RealizedDriveTorqueNm = wheel.ExecutedDriveTorque,
            });
        }

        if (airborne) {
            totalDriveWorkJ = 0f;
            totalRegenWorkJ = 0f;
        } else if (useModel) {
            // The model books the real motor-shaft work (its own efficiency/parasitic losses included),
            // which is exactly what the battery ledger must settle — no second driveline conversion.
            // ASR may have scaled the wheel torque after the model step: the battery must only pay for
            // the torque that actually reached the wheels, never the pre-ASR request.
            float asrScale = AsrDriveScale(wheels, Mathf.Abs(_modelOutputTorqueNm));
            totalDriveWorkJ = Mathf.Max(0f, _modelMotorWorkJ) * asrScale;
        }

        execution.MotorDriveWorkJ = totalDriveWorkJ;
        execution.MotorRegenWorkJ = totalRegenWorkJ;

        float reduction = ReductionRatio();
        float axleOmegaNow = DrivenAxleAngularVelocity();
        float meanAxleOmega = 0.5f * (_prevDrivenAxleOmega + axleOmegaNow);
        execution.MotorSpeedRadPerSec = useModel
            ? _modelMotorOmegaRadPerSec
            : meanAxleOmega * reduction;

        float angularDisplacement = Mathf.Abs(execution.MotorSpeedRadPerSec) * Mathf.Max(dt, 0f);
        float averageDriveTorque;
        float averageRegenTorque;
        if (angularDisplacement > 1e-3f) {
            // Signed net motor-shaft work / angular displacement = step-mean motor torque.
            averageDriveTorque = totalDriveWorkJ / angularDisplacement;
            averageRegenTorque = totalRegenWorkJ / angularDisplacement;
        } else {
            // Standstill: report the applied holding torque so standstill losses and the unfulfilled
            // audit see the real actuator effort despite zero work.
            averageDriveTorque = Mathf.Max(_appliedDriveMotorTorqueNm, 0f);
            averageRegenTorque = Mathf.Max(_appliedRegenMotorTorqueNm, 0f);
        }

        execution.AverageMotorTorqueNm = averageDriveTorque - averageRegenTorque;

        for (int i = 0; i < wheels.Count && i < _prevWheelAngularVelocity.Count; i++) {
            _prevWheelAngularVelocity[i] = wheels[i].AngularVelocity;
        }

        PowertrainStepResult? result = _controller.CommitStep(in execution);
        if (result != null && result.Accepted) {
            _snapshot = result;
        }

        UpdateBrakeLamp(vehicle, airborne, realizedRegenTorque);
    }

    // ---------------------------------------------------------------------------------------------
    // Internals
    // ---------------------------------------------------------------------------------------------

    private void BuildDrivetrain() {
        _drivenAxles.Clear();
        _axleBias.Clear();
        _drivenAxleIndices.Clear();
        _drivenWheels.Clear();
        _drivenWheelMask.Clear();
        _prevWheelAngularVelocity.Clear();
        _totalBias = 0f;

        int wheelCount = _axles.Count * 2;
        for (int i = 0; i < wheelCount; i++) {
            _drivenWheelMask.Add(false);
            _prevWheelAngularVelocity.Add(0f);
        }

        for (int axleIndex = 0; axleIndex < _axles.Count; axleIndex++) {
            VehicleAxle axle = _axles[axleIndex];
            if (!axle.Preset.IsPowered) {
                continue;
            }
            var differential = new DifferentialComponent(
                new WheelComponent(axle.Left),
                new WheelComponent(axle.Right),
                axle.Preset.Differential);
            _drivenAxles.Add(differential);
            _drivenAxleIndices.Add(axleIndex);
            float bias = Mathf.Max(axle.Preset.PowerBias, 0f);
            _axleBias.Add(bias);
            _totalBias += bias;
            _drivenWheels.Add(axle.Left);
            _drivenWheels.Add(axle.Right);
            int leftIndex = axleIndex * 2;
            if (leftIndex < _drivenWheelMask.Count) {
                _drivenWheelMask[leftIndex] = true;
            }
            if (leftIndex + 1 < _drivenWheelMask.Count) {
                _drivenWheelMask[leftIndex + 1] = true;
            }
        }

        if (_totalBias <= 0f) {
            _totalBias = 1f;
        }
    }

    /// <summary>
    /// D/N/R selection driven by the existing <see cref="VehicleInputState.ShiftUp"/>/<c>ShiftDown</c>
    /// edges: up moves toward Drive (R→N→D), down moves toward Reverse (D→N→R). Direction changes at
    /// speed are gated by the core traction controller (<see cref="TorqueLimitReason.DirectionGate"/>).
    /// The selector lives on <see cref="VehicleController"/> so tests/gameplay can set it directly.
    /// </summary>
    private void UpdateSelector(VehicleController vehicle) {
        DriveSelector selector = vehicle.Selector;
        if (vehicle.Input.ShiftUp) {
            selector = selector switch {
                DriveSelector.Reverse => DriveSelector.Neutral,
                DriveSelector.Neutral => DriveSelector.Drive,
                _ => selector,
            };
        }
        if (vehicle.Input.ShiftDown) {
            selector = selector switch {
                DriveSelector.Drive => DriveSelector.Neutral,
                DriveSelector.Neutral => DriveSelector.Reverse,
                _ => selector,
            };
        }

        if (selector != vehicle.Selector) {
            GD.Print($"{vehicle.Name}: selector {vehicle.Selector} -> {selector} " +
                     $"(speed {vehicle.ForwardSpeed:F2} m/s).");
            vehicle.Selector = selector;
        }
        _selector = selector;
    }

    private void ApplyDriveTorque(float dt) {
        _appliedDriveMotorTorqueNm = 0f;
        if (_proposal == null || !_proposal.DrivePermitted) {
            return;
        }
        // Execution-layer gates: never apply drive torque while airborne, plugged in, during a
        // direction change above the safe speed (the core reports DirectionGate) or when the
        // mechanical path is not engaged.
        if (!_lastGrounded || _chargePlugInserted
            || _proposal.DriveLimit.HasFlag(TorqueLimitReason.DirectionGate)
            || _proposal.DriveLimit.HasFlag(TorqueLimitReason.Airborne)
            || _proposal.DriveLimit.HasFlag(TorqueLimitReason.Interlock)) {
            return;
        }

        float motorTorque = _proposal.MotorTorqueNm;
        if (Mathf.Abs(motorTorque) <= 1e-3f) {
            return;
        }

        _appliedDriveMotorTorqueNm = motorTorque;

        if (_transmissionModel != null) {
            // The physical single-speed model already applied the reduction and its own efficiency;
            // its output-shaft torque is the axle torque, so it must not be scaled again here.
            float axleTorqueTotal = _modelOutputTorqueNm;
            if (Mathf.Abs(axleTorqueTotal) <= 1e-3f) {
                return;
            }
            for (int i = 0; i < _drivenAxles.Count; i++) {
                float share = _axleBias[i] / _totalBias;
                _drivenAxles[i].Distribute(axleTorqueTotal * share, dt);
            }
            return;
        }

        // Legacy path: adapter owns the fixed reduction/efficiency conversion.
        float legacyAxleTorqueTotal = motorTorque * ReductionRatio() * DrivelineDriveEfficiency();
        for (int i = 0; i < _drivenAxles.Count; i++) {
            float share = _axleBias[i] / _totalBias;
            _drivenAxles[i].Distribute(legacyAxleTorqueTotal * share, dt);
        }
    }

    /// <summary>
    /// Steps the physical single-speed model with the core motor-torque proposal. The output shaft is a
    /// speed boundary driven by the measured driven-wheel angular velocity (the BEV reduction includes
    /// the final drive), so the model returns the axle torque to write back to the wheels.
    /// </summary>
    private void StepTransmissionModel(VehicleController vehicle, float dt, float drivenAxleOmega) {
        if (_transmissionModel == null || _proposal == null) {
            return;
        }

        float motorTorque = 0f;
        bool driveAllowed = _proposal.DrivePermitted
                            && _lastGrounded
                            && !_chargePlugInserted
                            && !_proposal.DriveLimit.HasFlag(TorqueLimitReason.DirectionGate)
                            && !_proposal.DriveLimit.HasFlag(TorqueLimitReason.Airborne)
                            && !_proposal.DriveLimit.HasFlag(TorqueLimitReason.Interlock);
        if (driveAllowed) {
            motorTorque = _proposal.MotorTorqueNm;
        }

        var input = new TransmissionStepInput {
            StepIndex = _begunStepIndex,
            Dt = dt,
            SubstepCount = 8,
            Throttle = _lastThrottle,
            ForwardSpeedMs = vehicle.ForwardSpeed,
            Direction = ToTransmissionDirection(_selector),
            ManualUpshift = false,
            ManualDownshift = false,
            OutputAngularVelocityRadPerSec = drivenAxleOmega,
            OutputInertiaKgM2 = 0f,
            OutputLoadTorqueNm = 0f,
            EnginePresent = false,
            EngineStartRequest = false,
            EngineStopRequest = false,
            MotorTorqueNm = motorTorque,
            AmbientTemperatureC = _ambientTempC,
            ParkingBrakeEngaged = ParkingBrakeEngaged(vehicle),
            Paused = false,
        };

        TransmissionStepResult result = _transmissionModel.Step(in input);
        _modelResult = result;
        _modelMotorWorkJ = result.MotorWorkJ;
        _modelMotorOmegaRadPerSec = result.MotorRpm * Mathf.Tau / 60f;
        _modelOutputTorqueNm = result.OutputTorqueNm;
        if (result.Fault != TransmissionFault.None && !_modelFaultLogged) {
            _modelFaultLogged = true;
            GD.PushWarning($"{_preset.DisplayName}: single-speed transmission fault " +
                           $"{result.Fault} ({result.FaultDetail}); drive torque is limited by the model.");
        }
    }

    private static TransmissionDirection ToTransmissionDirection(DriveSelector selector) => selector switch {
        DriveSelector.Drive => TransmissionDirection.Drive,
        DriveSelector.Reverse => TransmissionDirection.Reverse,
        _ => TransmissionDirection.Neutral,
    };

    /// <summary>
    /// Ratio between the axle torque that actually reached the driven wheels after the driving aids
    /// (ASR/ABS) and the torque the adapter/model delivered. 1 when nothing cut it.
    /// </summary>
    private float AsrDriveScale(IReadOnlyList<WheelController> wheels, float deliveredAxleTorque) {
        if (deliveredAxleTorque <= 1e-3f) {
            return 1f;
        }
        // MotorTorque excludes wheel-to-wheel differential coupling, even after a one-wheel cut.
        float actual = 0f;
        for (int i = 0; i < _drivenAxleIndices.Count; i++) {
            int leftIdx = _drivenAxleIndices[i] * 2;
            int rightIdx = leftIdx + 1;
            if (leftIdx >= 0 && rightIdx < wheels.Count) {
                actual += Mathf.Abs(wheels[leftIdx].MotorTorque + wheels[rightIdx].MotorTorque);
            }
        }
        return Mathf.Clamp(actual / deliveredAxleTorque, 0f, 1f);
    }

    private void UpdateBrakeLamp(VehicleController vehicle, bool airborne, float realizedRegenTorque) {
        bool moving = Mathf.Abs(vehicle.ForwardSpeed) > MovingSpeedThresholdMs;
        // "Braking", not coasting: the driver has the service brake applied and regen is actually
        // delivering resistance above the display threshold.
        _brakeLampActive = !airborne
                           && _lastBrakePedal > 0.02f
                           && moving
                           && realizedRegenTorque > BrakeLampRegenThresholdNm;
    }

    private float DrivenAxleAngularVelocity() {
        if (_drivenAxles.Count == 0) {
            return 0f;
        }
        float weighted = 0f;
        for (int i = 0; i < _drivenAxles.Count; i++) {
            weighted += _drivenAxles[i].AverageAngularVelocity * _axleBias[i];
        }
        return weighted / _totalBias;
    }

    private bool ParkingBrakeEngaged(VehicleController vehicle) {
        if (vehicle.Brakes is { ParkingBrakeEngaged: true }) {
            return true;
        }
        if (vehicle.DrivingSystems is { ParkingBrakeRequested: true }) {
            return true;
        }
        return vehicle.Input.Handbrake > 0.05f;
    }

    private bool CompressorPowerAvailable() {
        // Caller's view of "HV can supply the electric compressor": contactors closed (READY or
        // Charging) and no charging plug inserted. The core additionally requires READY when the
        // profile says the compressor needs the HV bus.
        HighVoltageState state = _controller.Hv.State;
        return !_chargePlugInserted
               && state is HighVoltageState.Ready or HighVoltageState.Charging;
    }

    private static float ServiceDemand(IReadOnlyList<float>? serviceDemand, int index, WheelController wheel) {
        if (serviceDemand != null && index < serviceDemand.Count) {
            return Mathf.Max(serviceDemand[index], 0f);
        }
        return Mathf.Max(wheel.BrakeTorque, 0f);
    }

    private float ReductionRatio() => Mathf.Max(_definition.Drivetrain.ReductionRatio, 1e-3f);

    private float DrivelineDriveEfficiency() =>
        Mathf.Clamp(_definition.Drivetrain.DriveEfficiency, 1e-4f, 1f);

    private float DrivelineRegenEfficiency() =>
        Mathf.Clamp(_definition.Drivetrain.RegenEfficiency, 1e-4f, 1f);
}
