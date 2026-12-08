using System;
using System.Collections.Generic;
using BusDriver.Core.Vehicle.Powertrain;
using BusDriver.Core.Vehicle.Transmission;
using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Godot-side parallel-AMT hybrid adapter (P2, <c>docs/electrified-powertrain-impl.md</c> §5.6).
///
/// <para><b>Topology.</b> Engine → C0 clutch → common input shaft (traction motor on the shaft) →
/// AMT (<see cref="TransmissionComponent"/>) → final drive → driven-axle differentials → wheels.
/// The motor alone can drive/regenerate whenever the AMT path is engaged (C0 open is still an EV
/// path); Kgear neutral (mechanical gear 0) forbids wheel drive and regen. Unlocking C0 therefore
/// never disables EV traction, while opening the gear path always does.</para>
///
/// <para><b>Torque.</b> The common-shaft torque is
/// <c>T_shaft = T_engine · C0_engagement + T_motor − T_generator</c>; it is multiplied by the signed
/// AMT × final-drive ratio and the gearbox efficiency and distributed through the existing
/// differentials. Reverse is expressed by the AMT ratio sign (the shaft itself always rotates in the
/// engine direction), so the core is asked for a positive shaft torque while the selector only gates
/// the neutral / direction policy.</para>
///
/// <para><b>Energy.</b> The adapter owns the engine-independent <see cref="ElectrifiedPowertrainController"/>
/// (constructed with the <see cref="HybridDefinition"/>), the <see cref="HybridSupervisor"/> (mode /
/// start-stop / C0 / AMT policy), the <see cref="EngineComponent"/> run-state machine and the AMT.
/// It drives the core through the manual-torque path (<c>ManualTorqueControl</c>) and settles the
/// battery from the motor-shaft work it actually executed: traction work, engine-crank work
/// (<c>MotorCrankWorkJ</c>), generator work (<c>MotorGeneratorWorkJ</c>) and wheel regen work
/// (<c>MotorRegenWorkJ</c>, converted with the regen efficiency).</para>
/// </summary>
public sealed class HybridPowertrain {
    private const float MovingSpeedThresholdMs = 0.5f;
    private const float BrakeLampRegenThresholdNm = 100f;
    private const float RegenPedalEpsilon = 0.02f;
    /// <summary>Engine torque-command ramp used at the C0 engagement handover, s.</summary>
    private const float EnginePedalRampSeconds = 0.25f;
    /// <summary>AMT driveline torque cut/open slew. Long enough that the wheel-torque slew keeps the
    /// longitudinal jerk bounded, short enough that the reported AmtShift window stays well inside the
    /// profile's AmtShiftSeconds.</summary>
    private const float ShiftOpenSeconds = 0.20f;

    private readonly VehiclePreset _preset;
    private readonly IReadOnlyList<VehicleAxle> _axles;
    private readonly HybridDefinition _definition;
    private readonly TransmissionPreset _transmissionPreset;

    private ElectrifiedPowertrainController _controller;
    private HybridSupervisor _supervisor;
    private EngineComponent _engine;
    private TransmissionComponent _transmission;

    private readonly List<DifferentialComponent> _drivenAxles = new();
    private readonly List<float> _axleBias = new();
    private readonly List<int> _drivenAxleIndices = new();
    private readonly List<WheelController> _drivenWheels = new();
    private readonly List<bool> _drivenWheelMask = new();
    private readonly List<float> _prevWheelAngularVelocity = new();
    private float _totalBias = 1f;

    private PowertrainProposal? _proposal;
    private PowertrainStepResult? _snapshot;
    private long _nextStepIndex;
    private long _begunStepIndex;
    private bool _hasBegun;

    private bool _chargePlugInserted;
    private bool _powerOnRequested = true;
    private bool _exhaustBrakeRequested;
    private DriveSelector _selector = DriveSelector.Neutral;
    private float _ambientTempC;
    private bool _externalChargingSuppressed;
    private int? _debugMechanicalGear;
    private int _engagedGear = 1;
    private float _crankTorqueRamp;
    private float _enginePedalSmoothed;

    private float _lastThrottle;
    private float _lastBrakePedal;
    private bool _lastGrounded;
    private float _prevForwardSpeed;
    private float _smoothedAccel;
    private float _shaftOmega;
    private float _prevShaftOmega;
    private float _c0Engagement;
    private float _torqueRamp = 1f;

    private float _tractionDriveRequestNm;
    private float _crankAssistRequestNm;
    private float _appliedTractionMotorTorqueNm;
    private float _appliedCrankMotorTorqueNm;
    private float _appliedGeneratorTorqueNm;
    private float _appliedRegenMotorTorqueNm;
    private float _regenAppliedAtWheelsNm;
    private float _engineShaftTorqueNm;
    private float _lastWheelTorqueTotal;
    private float _prevWheelTorqueDebug;
    private float _lastCrankWorkJ;
    private float _lastGeneratorWorkJ;
    private bool _brakeLampActive;

    // ---- physical AMT model (core AmtModel; null = legacy TransmissionComponent path) -------------
    private readonly ITransmissionModel? _amtModel;
    private readonly TransmissionDefinition? _transmissionDefinition;
    private readonly string _transmissionSource = "";
    private float _modelFinalDriveRatio = 1f;
    private TransmissionStepResult? _modelResult;
    private float _modelMotorWorkJ;
    private float _modelEngineWorkJ;
    private float _modelMotorOmega;
    private float _modelOutputTorqueNm;
    private float _modelDriveCapacity;
    private float _modelRegenCapacity;
    private bool _modelInterruption;
    private float _modelMotorTorqueRequestNm;
    private bool _modelFaultLogged;
    private bool _amtInitialStopPending = true;
    private bool _modelHasEngagedGear;
    private bool _modelHasSteadyGear;
    private float _modelTorqueRamp = 1f;

    /// <summary>
    /// Creates the adapter for a preset whose <see cref="VehiclePreset.Electrified"/> is a
    /// <see cref="HybridPowertrainPreset"/>. The preset must keep its diesel engine
    /// (<see cref="VehiclePreset.Engine"/>), which the hybrid uses as its combustion source.
    /// <paramref name="transmission"/> is the physical AMT definition resolved by
    /// <see cref="TransmissionCatalogLoader"/>; when null/unavailable the adapter keeps the legacy
    /// <see cref="TransmissionComponent"/> mechanical/shift approximation (and the caller reports the
    /// configuration error).
    /// </summary>
    public HybridPowertrain(VehiclePreset preset, IReadOnlyList<VehicleAxle> axles,
        TransmissionDefinition? transmission = null) {
        _preset = preset ?? throw new ArgumentNullException(nameof(preset));
        _axles = axles ?? Array.Empty<VehicleAxle>();
        if (preset.Electrified is not HybridPowertrainPreset hybridPreset) {
            throw new ArgumentException(
                "HybridPowertrain requires VehiclePreset.Electrified to be a HybridPowertrainPreset.",
                nameof(preset));
        }
        if (hybridPreset.Kind != PowertrainKind.ParallelHybrid) {
            throw new ArgumentException(
                $"HybridPowertrain requires a ParallelHybrid profile (got {hybridPreset.Kind}).",
                nameof(preset));
        }
        if (preset.Engine == null) {
            throw new ArgumentException(
                "A parallel-hybrid vehicle must keep a diesel EnginePreset (the engine is the combustion source).",
                nameof(preset));
        }

        _definition = hybridPreset.ToHybridDefinition();
        // The hybrid is an automated manual: the adapter owns shift torque interruption, so the
        // transmission must schedule shifts automatically (a torque converter is not part of this path).
        _transmissionPreset = preset.Transmission ?? new TransmissionPreset();
        _transmissionPreset.Automatic = true;

        _controller = new ElectrifiedPowertrainController(_definition);
        _ambientTempC = _definition.Motor.AmbientTempC;
        _supervisor = new HybridSupervisor(_definition);
        _engine = CreateEngine();
        _transmission = new TransmissionComponent(_transmissionPreset);
        _engagedGear = _transmission.Gear;

        if (transmission != null) {
            try {
                if (transmission.Kind != TransmissionKind.Amt) {
                    throw new TransmissionConfigurationException(
                        $"{transmission.Id}: expected amt, got {TransmissionKindIds.ToId(transmission.Kind)}");
                }
                _amtModel = TransmissionModelFactory.Create(transmission);
                _transmissionDefinition = transmission;
                _transmissionSource = transmission.BindingSource;
                // A P2 hybrid starts with the engine Off; raise the model's stop threshold a little so
                // the initial engine shutdown completes inside the ready/settle window instead of
                // lingering for ~2 s while the H1/H6 EV-launch phases run.
                if (transmission.Engine != null) {
                    transmission.Engine.StopRpm = Mathf.Max(transmission.Engine.StopRpm, 480f);
                }
                // The catalog AMT is gearbox-only (P2 catalog final drive is "from_sii"): the adapter
                // applies the SII/preset final drive between the model output shaft and the axle.
                _modelFinalDriveRatio = transmission.FinalDriveSource == FinalDriveSource.FromSii
                                        && preset.Transmission != null
                    ? Mathf.Max(preset.Transmission.FinalDriveRatio, 0.1f)
                    : Mathf.Max(transmission.FinalDriveRatio, 0.1f);
                GD.Print($"{preset.DisplayName}: P2 mechanical path = '{transmission.Id}' " +
                         $"(AMT, {transmission.ForwardGearCount}-speed, final drive " +
                         $"{_modelFinalDriveRatio:0.###}, source={_transmissionSource})");
            } catch (Exception e) {
                GD.PushError($"{preset.DisplayName}: AMT physical model '{transmission.Id}' unavailable " +
                             $"({e.Message}); keeping the legacy TransmissionComponent path.");
                _amtModel = null;
                _transmissionDefinition = null;
            }
        }

        BuildDrivetrain();
    }

    // ---------------------------------------------------------------------------------------------
    // Immutable definition / authoritative snapshot
    // ---------------------------------------------------------------------------------------------

    /// <summary>Engine-independent hybrid definition copied from the profile.</summary>
    public HybridDefinition Definition => _definition;

    /// <summary>Last accepted end-of-step snapshot, or null before the first commit.</summary>
    public PowertrainStepResult? Snapshot => _snapshot;

    // ---------------------------------------------------------------------------------------------
    // Traction program (TP1/TP2): read-only accessors, mirrored from the BEV adapter
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Authoritative per-step traction-program state. The hybrid topology has no <c>im_vvvf</c> drive
    /// model in this round, so no program controller is created and this stays the published
    /// Legacy/InvalidFallback state (no stage). Kept null-safe so a future hybrid VVVF model — or a
    /// diagnostics consumer that reads both adapters uniformly — needs no special case.
    /// </summary>
    public DriveProgramState DriveProgramState =>
        _snapshot?.Drive.Program ?? _controller.DriveProgram?.State ?? default;

    /// <summary>Compiled program shared by the definition (null on the legacy carrier path).</summary>
    public CompiledTractionProgram? TractionProgram => _definition.TractionProgram;

    /// <summary>Observable program status (Legacy / Loaded / InvalidFallback / Limited).</summary>
    public DriveProgramStatus DriveProgramStatus => _definition.TractionProgramStatus;

    /// <summary>Compact one-line program summary (see <see cref="ElectricPowertrain.FormatDriveProgramStatus"/>).</summary>
    public string DriveProgramStatusLine => ElectricPowertrain.FormatDriveProgramStatus(DriveProgramState);

    /// <summary>Clears the per-vehicle program runtime state (no-op when no program controller exists).</summary>
    public void ResetDriveProgram() => _controller.ResetDriveProgram();

    // ---------------------------------------------------------------------------------------------
    // Hybrid-specific live state (read-only for HUD / telemetry)
    // ---------------------------------------------------------------------------------------------

    /// <summary>Supervisor mode (Ready / ElectricLaunch / EngineStarting / EngineDrive / ...).</summary>
    public HybridMode Mode => _supervisor.Mode;

    /// <summary>Physical AMT model, or null when the legacy TransmissionComponent path is in use.</summary>
    public ITransmissionModel? TransmissionModel => _amtModel;

    /// <summary>Resolved physical AMT definition (null in the legacy path).</summary>
    public TransmissionDefinition? TransmissionDefinition => _transmissionDefinition;

    /// <summary>Last physical AMT result (null in the legacy path); read-only HUD mirror.</summary>
    public TransmissionStepResult? TransmissionResult => _modelResult;

    /// <summary>Human-readable transmission configuration (binding source included).</summary>
    public string TransmissionDescription => _amtModel?.Describe()
        ?? $"legacy TransmissionComponent ({_transmissionPreset.ForwardGearCount}-speed)";

    /// <summary>Final drive between the AMT model output shaft and the driven axle.</summary>
    public float TransmissionFinalDriveRatio => _modelFinalDriveRatio;

    /// <summary>Delivered torque at the AMT output shaft (gearbox side), N·m (last step).</summary>
    public float TransmissionOutputTorqueNm => _modelOutputTorqueNm;

    /// <summary>Drive torque capacity of the engaged mechanical path at the output shaft, N·m.</summary>
    public float TransmissionDriveTorqueCapacityNm => _modelDriveCapacity;

    /// <summary>Regen torque capacity of the engaged mechanical path at the output shaft, N·m.</summary>
    public float TransmissionRegenTorqueCapacityNm => _modelRegenCapacity;

    /// <summary>True while the physical AMT has the drive path genuinely open (torque interrupt).</summary>
    public bool TransmissionTorqueInterruptionActive => _modelInterruption;

    /// <summary>C1 (launch/shift clutch) locked state reported by the physical AMT model.</summary>
    public bool C1Locked => _amtModel != null ? (_modelResult?.C1Locked ?? false) : true;

    /// <summary>Execution phase reported by the physical AMT model (Steady/Fill/.../Fault).</summary>
    public TransmissionPhase TransmissionPhase => _modelResult?.Phase ?? TransmissionPhase.Steady;

    /// <summary>Detected/injected transmission fault for the last model step.</summary>
    public TransmissionFault TransmissionFault => _modelResult?.Fault ?? TransmissionFault.None;

    /// <summary>Engine run state (Off / Cranking / Running / Stopping).</summary>
    public EngineRunState EngineState => _amtModel != null
        ? (_modelResult?.EngineState ?? EngineRunState.Off)
        : _engine.RunState;

    /// <summary>True while the engine is firing (Running).</summary>
    public bool EngineRunning => EngineState == EngineRunState.Running;

    /// <summary>Engine speed, rpm.</summary>
    public float EngineRpm => _amtModel != null ? (_modelResult?.EngineRpm ?? 0f) : _engine.Rpm;

    /// <summary>Engine crankshaft net torque, N·m (positive = driving, negative = drag).</summary>
    public float EngineTorqueNm => _amtModel != null ? (_modelResult?.EngineTorqueNm ?? 0f) : _engine.OutputTorque;

    /// <summary>Engine mechanical power at the crankshaft, kW (positive = driving).</summary>
    public float EnginePowerKw => EngineTorqueNm * (EngineRpm * Mathf.Tau / 60f) / 1000f;

    /// <summary>Current AMT mechanical gear (-1 = reverse, 0 = neutral/Kgear open, 1..N forward).</summary>
    /// <remarks>
    /// With the physical model this is the gear whose dog is actually engaged. During an AMT
    /// torque-interrupt shift the legacy path reports the still-engaged gear; the physical model
    /// reports its measured engaged gear (0 while the path is open).
    /// </remarks>
    public int MechanicalGear => _debugMechanicalGear
                                 ?? (_amtModel != null ? (_modelResult?.EngagedGear ?? 0) : _engagedGear);

    /// <summary>True when the C0 clutch is locked (engine rigidly coupled to the common shaft).</summary>
    public bool C0Engaged => _amtModel != null
        ? (_modelResult?.C0Locked ?? false)
        : (_c0Engagement >= 0.98f && _engine.RunState == EngineRunState.Running);

    /// <summary>C0 slip state: 0 = locked, 1 = fully open/slipping.</summary>
    public float C0Slip => _amtModel != null
        ? (C0Engaged ? 0f : 1f)
        : Mathf.Clamp(1f - _c0Engagement, 0f, 1f);

    /// <summary>Generator DC power fed into the bus this step, kW (&gt;= 0).</summary>
    public float GeneratorPowerKw => _snapshot?.GeneratorPowerKw ?? 0f;

    /// <summary>Engine-crank DC power drawn through the motor this step, kW (&gt;= 0).</summary>
    public float CrankPowerKw => _snapshot?.CrankPowerKw ?? 0f;

    // ---------------------------------------------------------------------------------------------
    // Shared live state (same names/semantics as ElectricPowertrain)
    // ---------------------------------------------------------------------------------------------

    /// <summary>Active driver selection (D/N/R).</summary>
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

    /// <summary>Motor shaft speed, rpm.</summary>
    public float MotorRpm => _snapshot?.MotorRpm ?? _proposal?.MotorRpm ?? 0f;

    /// <summary>Motor shaft torque, N·m (positive = drive, negative = regen/generator).</summary>
    public float MotorTorqueNm => _snapshot?.MotorTorqueNm ?? _proposal?.MotorTorqueNm ?? 0f;

    /// <summary>Motor mechanical power, kW (positive = delivering work).</summary>
    public float DrivePowerKw => _snapshot != null ? Mathf.Max(_snapshot.MotorMechanicalPowerKw, 0f) : 0f;

    /// <summary>Motor mechanical regen/generator power, kW (positive = absorbing).</summary>
    public float RegenPowerKw => _snapshot != null ? Mathf.Max(-_snapshot.MotorMechanicalPowerKw, 0f) : 0f;

    /// <summary>Auxiliary (non-compressor) DC load, kW.</summary>
    public float AuxPowerKw => _snapshot?.AuxPowerKw ?? _proposal?.AuxLoadKw ?? 0f;

    /// <summary>Charger DC power accepted this step, kW (&gt;= 0).</summary>
    public float ChargerPowerKw => _snapshot?.ChargerPowerKw ?? _proposal?.ChargerPowerKw ?? 0f;

    /// <summary>Capability estimate of the drive power available at the motor shaft, kW.</summary>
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

    /// <summary>True while the electric air compressor is running.</summary>
    public bool CompressorRunning => _proposal?.CompressorRunning ?? false;

    /// <summary>Air compressor electric load, kW.</summary>
    public float CompressorPowerKw => _snapshot?.CompressorPowerKw ?? _proposal?.CompressorKw ?? 0f;

    /// <summary>True only while regen is actually braking the moving vehicle with the brake applied.</summary>
    public bool BrakeLampActive => _brakeLampActive;

    /// <summary>Applied regen torque at the driven wheels, N·m at the wheels.</summary>
    public float RegenBrakeTorqueNm => _regenAppliedAtWheelsNm;

    /// <summary>Charging plug physically inserted (drive interlock / engine stop request).</summary>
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

    /// <summary>Cumulative battery terminal energy charged (regen/generator/charger), kWh.</summary>
    public float TotalChargedKwh => _controller.TotalChargedKwh;

    /// <summary>Cumulative auxiliary load energy (excluding compressor), kWh.</summary>
    public float TotalAuxKwh => _controller.TotalAuxKwh;

    /// <summary>Cumulative air-compressor energy, kWh.</summary>
    public float TotalCompressorKwh => _controller.TotalCompressorKwh;

    // ---------------------------------------------------------------------------------------------
    // Driver / external commands (incl. the P2 debug hooks)
    // ---------------------------------------------------------------------------------------------

    /// <summary>Inserts/removes the charging plug. Plugged-in hybrids cannot drive and stop the engine.</summary>
    public void SetChargePlugInserted(bool inserted) {
        if (_chargePlugInserted == inserted) {
            return;
        }
        _chargePlugInserted = inserted;
        GD.Print($"{_preset.DisplayName}: charging plug {(inserted ? "inserted (drive interlocked, engine stop)" : "removed")}.");
    }

    /// <summary>Sets the driver's exhaust-brake request for the hybrid's combustion engine.</summary>
    public void SetEngineBrakeActive(bool active) {
        _exhaustBrakeRequested = active;
        _engine.ExhaustBrakeRequested = active;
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
        _proposal = null;
        _snapshot = null;
        _hasBegun = false;
        GD.Print($"{_preset.DisplayName}: hybrid session restored " +
                 $"(energy {state.EnergyKwh:F4} kWh, SOC {state.Soc:F4}, " +
                 $"distance {state.DistanceTravelledM:F1} m).");
    }

    /// <summary>Debug/test hook: clamp and set the battery SOC (0..1), reseeding the core battery state.</summary>
    public void SetBatterySoc(float soc) {
        _controller.Battery.Reset(Mathf.Clamp(soc, 0f, 1f), _controller.Battery.TemperatureC);
        GD.Print($"{_preset.DisplayName}: battery SOC forced to {_controller.Soc:F3}.");
    }

    /// <summary>
    /// Debug/test hook: force the mechanical gear (0 = neutral/Kgear open, -1 = reverse, 1..N = forward).
    /// The override bypasses the AMT shift schedule until <see cref="ClearMechanicalGearOverride"/> or
    /// <see cref="Reset"/>; <see cref="MechanicalGear"/> reports the forced value.
    /// </summary>
    public void SetMechanicalGear(int gear) {
        int maxGear = Mathf.Max(_transmissionPreset.ForwardGearCount, 1);
        _debugMechanicalGear = Mathf.Clamp(gear, -1, maxGear);
        if (_amtModel is AmtModel amt) {
            if (_debugMechanicalGear.Value == 0) {
                // Kgear neutral: keep the schedule from re-engaging while the debug override is active;
                // the neutral direction input opens the path physically.
                amt.DebugDisableSchedule = true;
            } else {
                amt.DebugForceGear(_debugMechanicalGear.Value);
            }
        }
        GD.Print($"{_preset.DisplayName}: mechanical gear forced to {_debugMechanicalGear}.");
    }

    /// <summary>Debug/test hook: drop a forced mechanical gear and return to the live AMT state.</summary>
    public void ClearMechanicalGearOverride() {
        _debugMechanicalGear = null;
        if (_amtModel is AmtModel amt) {
            amt.DebugDisableSchedule = false;
        }
    }

    /// <summary>
    /// Resets the runtime state: battery back to the profile initial SOC/ambient, engine Off, C0 open,
    /// AMT back to its initial gear and all timers cleared. Selector/plug/power state are driver state
    /// and are kept.
    /// </summary>
    public void Reset() {
        _controller = new ElectrifiedPowertrainController(_definition);
        _ambientTempC = _definition.Motor.AmbientTempC;
        _externalChargingSuppressed = false;
        _supervisor = new HybridSupervisor(_definition);
        _engine = CreateEngine();
        _transmission = new TransmissionComponent(_transmissionPreset);
        _engagedGear = _transmission.Gear;
        _amtModel?.Reset();
        _modelResult = null;
        _modelMotorWorkJ = 0f;
        _modelEngineWorkJ = 0f;
        _modelMotorOmega = 0f;
        _modelOutputTorqueNm = 0f;
        _modelDriveCapacity = 0f;
        _modelRegenCapacity = 0f;
        _modelInterruption = false;
        _modelMotorTorqueRequestNm = 0f;
        _modelFaultLogged = false;
        _amtInitialStopPending = true;
        _modelHasEngagedGear = false;
        _modelHasSteadyGear = false;
        _modelTorqueRamp = 1f;
        _wheelTorqueSlewedNm = 0f;
        _proposal = null;
        _snapshot = null;
        _nextStepIndex = 0L;
        _begunStepIndex = 0L;
        _hasBegun = false;
        _debugMechanicalGear = null;
        _selector = DriveSelector.Neutral;
        _lastThrottle = 0f;
        _lastBrakePedal = 0f;
        _lastGrounded = false;
        _prevForwardSpeed = 0f;
        _smoothedAccel = 0f;
        _shaftOmega = 0f;
        _prevShaftOmega = 0f;
        _c0Engagement = 0f;
        _torqueRamp = 1f;
        _crankTorqueRamp = 0f;
        _enginePedalSmoothed = 0f;
        _tractionDriveRequestNm = 0f;
        _crankAssistRequestNm = 0f;
        _appliedTractionMotorTorqueNm = 0f;
        _appliedCrankMotorTorqueNm = 0f;
        _appliedGeneratorTorqueNm = 0f;
        _appliedRegenMotorTorqueNm = 0f;
        _regenAppliedAtWheelsNm = 0f;
        _engineShaftTorqueNm = 0f;
        _lastWheelTorqueTotal = 0f;
        _lastCrankWorkJ = 0f;
        _lastGeneratorWorkJ = 0f;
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
    /// Phase 1–2: selector/AMT state, supervisor policy, engine run-state machine, C0 engagement, core
    /// HV/temperature boundaries via the manual-torque path, then the common-shaft torque is applied to
    /// the driven wheels through the AMT and the differentials. Runs before the brake update.
    /// </summary>
    public void BeginStep(VehicleController vehicle, float dt) {
        if (vehicle == null) {
            return;
        }

        if (_amtModel != null) {
            BeginStepAmt(vehicle, dt);
            return;
        }

        UpdateSelector(vehicle);

        _lastThrottle = Mathf.Clamp(vehicle.Input.Throttle, 0f, 1f);
        _lastBrakePedal = Mathf.Clamp(vehicle.Input.Brake, 0f, 1f);
        _lastGrounded = vehicle.GroundedWheelCount > 0;
        _forwardSpeed = vehicle.ForwardSpeed;

        float rawAccel = dt > 1e-6f ? (vehicle.ForwardSpeed - _prevForwardSpeed) / dt : 0f;
        _prevForwardSpeed = vehicle.ForwardSpeed;
        _smoothedAccel = Mathf.Lerp(_smoothedAccel, Mathf.Clamp(rawAccel, -4f, 4f),
            1f - Mathf.Exp(-dt / 0.3f));

        float drivetrainOmega = DrivenAxleAngularVelocity();
        UpdateMechanicalSelection(vehicle, dt, drivetrainOmega);
        int mechanicalGear = MechanicalGear;
        float totalRatio = TotalRatio();
        bool pathEngaged = mechanicalGear != 0;
        // The wheel path is closed whenever the driver selector is Neutral, regardless of the AMT's
        // internal gear state (an AMT can be physically in gear for a moment while it shifts down, and
        // engine idle torque through gear 1 must never reach the wheels in neutral). The engine-crank
        // path (motor → C0 → engine) is independent of this gate.
        bool wheelPathEngaged = pathEngaged
                                && (_selector == DriveSelector.Drive || _selector == DriveSelector.Reverse);
        float wheelShaftOmega = drivetrainOmega * totalRatio;

        _prevShaftOmega = _shaftOmega;

        bool engineRunning = _engine.RunState == EngineRunState.Running;
        float engineOmega = _engine.Rpm * Mathf.Tau / 60f;
        bool cranking = _supervisor.EngineStartRequested && !engineRunning;

        // AMT shift state for this step. The supervisor's AmtShift mode is reported only once the
        // driveline torque has actually been cut to zero (the physical AMT open), so the mode window
        // and the real torque-interrupt window coincide. The cut itself is a short (~50 ms) slewing
        // interrupt rather than an instantaneous step, which keeps the longitudinal jerk bounded while
        // still reading as a hard torque interrupt to the supervisor/aids.
        bool shiftCutActive = !_debugMechanicalGear.HasValue
                              && (_transmission.IsShifting || _supervisor.AmtShiftRequested);
        bool shiftReportedToSupervisor = shiftCutActive && _torqueRamp <= 0.001f;

        // ---- Supervisor policy (one-step engine feedback). ----
        var supervisorInput = new HybridInput {
            dt = dt,
            Throttle = _lastThrottle,
            BrakePedal = _lastBrakePedal,
            ForwardSpeedMs = vehicle.ForwardSpeed,
            DrivenAxleAngularVelocityRadPerSec = drivetrainOmega,
            Soc = _controller.Soc,
            AuxLoadKw = _snapshot?.AuxPowerKw ?? _proposal?.AuxLoadKw ?? 0f,
            ReservoirPressureBar = vehicle.Brakes?.ReservoirPressureBar ?? 0f,
            Grounded = _lastGrounded,
            AbsActive = vehicle.Aids != null && vehicle.Aids.AbsActive,
            DoorOpen = vehicle.Doors is { IsOpenOrMoving: true },
            ChargingPlugInserted = _chargePlugInserted,
            Parked = ParkingBrakeEngaged(vehicle),
            HvacOn = vehicle.HvacOn || _definition.Accessories.HvacAlwaysOn,
            MotorTempC = _controller.Motor.TemperatureC,
            EngineRpm = _engine.Rpm,
            EngineRunning = engineRunning,
            MechanicalGear = mechanicalGear,
            ShiftInProgress = shiftReportedToSupervisor,
            Toggle = HybridToggle.None,
        };
        _supervisor.Step(in supervisorInput);

        // ---- Engine run-state machine. ----
        // The supervisor owns the start/stop policy; the engine component only follows its explicit
        // requests. Never force a stop/start from a one-step supervisor/engine feedback mismatch:
        // during cranking the two state machines can lead each other by a frame, and treating that as
        // a real stop/restart would create a rapid start-stop churn (and a spurious min-timer
        // violation) instead of a clean engagement. Cranking itself needs the traction motor, so it
        // may only begin while the HV bus is READY (otherwise the engine would gain rpm for free).
        bool hvReadyForCrank = _controller.Hv.State == HighVoltageState.Ready;
        if (_supervisor.EngineStartRequested) {
            if (hvReadyForCrank && (_engine.RunState is EngineRunState.Off or EngineRunState.Stopping)) {
                _engine.RequestStart();
            }
        } else if (_supervisor.EngineStopRequested) {
            if (_engine.RunState is EngineRunState.Running or EngineRunState.Cranking) {
                _engine.RequestStop();
            }
        }

        float enginePedalTarget = _engine.RunState == EngineRunState.Running
            ? Mathf.Clamp(_supervisor.EngineTorqueFraction, 0f, 1f)
            : 0f;
        // The supervisor's engine torque fraction steps from 0 to full throttle when the C0 engagement
        // phase completes; feeding that step straight into the engine would dump the whole engine
        // torque into the (now locked) shaft in one frame. Ramp the command so the handover is smooth
        // (the diesel path is unaffected — it calls EngineComponent.Update directly).
        _enginePedalSmoothed = Mathf.MoveToward(_enginePedalSmoothed, enginePedalTarget,
            dt / Mathf.Max(0.05f, EnginePedalRampSeconds));
        float enginePedal = _enginePedalSmoothed;
        float engineTargetRpm = ComputeEngineTargetRpm(pathEngaged, wheelShaftOmega);
        _engine.StepHybrid(enginePedal, engineTargetRpm, dt);
        engineOmega = _engine.Rpm * Mathf.Tau / 60f;
        cranking = _supervisor.EngineStartRequested && _engine.RunState != EngineRunState.Running;

        // ---- C0 engagement (supervisor slip target → clutch engagement). ----
        float c0Target = 0f;
        if (_engine.RunState == EngineRunState.Running && !_supervisor.AmtShiftRequested) {
            c0Target = Mathf.Clamp(1f - _supervisor.C0SlipTarget, 0f, 1f);
        }
        float engagementRate = dt / Mathf.Max(0.05f, _definition.AmtTorqueRampSeconds);
        _c0Engagement = Mathf.MoveToward(_c0Engagement, c0Target, engagementRate);

        // ---- Common-shaft speed (motor shaft). ----
        if (pathEngaged) {
            _shaftOmega = Mathf.Abs(wheelShaftOmega) >= Mathf.Abs(engineOmega) || !cranking
                ? wheelShaftOmega
                : engineOmega;
        } else if (cranking) {
            _shaftOmega = engineOmega;
        } else if (_c0Engagement > 0.01f && _engine.RunState == EngineRunState.Running) {
            _shaftOmega = engineOmega;
        } else {
            _shaftOmega = 0f;
        }

        // ---- Engine torque on the common shaft (clamped by C0 capacity, ramped engagement). ----
        float engineOutput = _engine.OutputTorque;
        _engineShaftTorqueNm = Mathf.Clamp(engineOutput, -_definition.C0CapacityNm, _definition.C0CapacityNm)
                               * _c0Engagement;

        // ---- AMT torque-interrupt ramp. ----
        // A real AMT opens the driveline before the ratio change: the wheel torque must reach exactly
        // zero for the whole torque-interrupt window, and may only ramp back after the shift completes.
        // The cut is slewed over ShiftOpenSeconds (a few frames) so the longitudinal jerk stays bounded
        // instead of stepping the wheel torque to zero in one frame.
        bool shiftInProgress = shiftCutActive;
        float rampRate = dt / Mathf.Max(0.05f, _definition.AmtTorqueRampSeconds);
        _torqueRamp = shiftInProgress
            ? Mathf.MoveToward(_torqueRamp, 0f, dt / ShiftOpenSeconds)
            : Mathf.MoveToward(_torqueRamp, 1f, rampRate);

        // ---- Motor requests (traction + engine crank). ----
        _tractionDriveRequestNm = 0f;
        if (wheelPathEngaged) {
            _tractionDriveRequestNm = _lastThrottle * Mathf.Max(0f, _definition.Motor.PeakTorqueNm);
        }
        float crankRampTarget = cranking ? 1f : 0f;
        _crankTorqueRamp = Mathf.MoveToward(_crankTorqueRamp, crankRampTarget, dt / 0.2f);
        _crankAssistRequestNm = cranking
            ? Mathf.Max(0f, _supervisor.MotorAssistTorqueNm) * _crankTorqueRamp
            : 0f;
        float driveRequestTotal = _tractionDriveRequestNm + _crankAssistRequestNm;
        float regenRequest = ComputeRegenRequest(wheelPathEngaged, shiftInProgress);

        // ---- Core step (manual-torque path; HV / temperature / interlock boundaries still apply). ----
        bool corePathEngaged = pathEngaged || cranking;
        DriveSelector coreSelector = _selector == DriveSelector.Neutral && !cranking
            ? DriveSelector.Neutral
            : DriveSelector.Drive;
        var request = new PowertrainStepRequest {
            StepIndex = _nextStepIndex,
            Dt = dt,
            Throttle = _lastThrottle,
            BrakePedal = _lastBrakePedal,
            Selector = coreSelector,
            ParkingBrakeEngaged = ParkingBrakeEngaged(vehicle),
            DoorOpen = vehicle.Doors is { IsOpenOrMoving: true },
            ChargingPlugInserted = !_externalChargingSuppressed && _chargePlugInserted,
            PowerOnRequested = _powerOnRequested,
            PowerOffRequested = !_powerOnRequested,
            Grounded = _lastGrounded,
            ForwardSpeedMs = vehicle.ForwardSpeed,
            DrivenAxleAngularVelocityRadPerSec = _shaftOmega,
            AbsActive = vehicle.Aids != null && vehicle.Aids.AbsActive,
            ShiftInProgress = shiftInProgress,
            MechanicalPathEngaged = corePathEngaged,
            AmbientTempC = _ambientTempC,
            ReservoirPressureBar = vehicle.Brakes?.ReservoirPressureBar ?? 0f,
            CompressorPowerAvailable = CompressorPowerAvailable(),
            HvacOn = vehicle.HvacOn || _definition.Accessories.HvacAlwaysOn,
            ManualTorqueControl = true,
            ManualDriveTorqueNm = driveRequestTotal,
            ManualRegenTorqueNm = regenRequest,
        };

        _proposal = _controller.BeginStep(in request);
        // P3: settle the external charger energy for this step (CommitStep excludes it from P_terminal
        // so it is never counted twice). Suppressed while the depot charging controller owns the plug.
        if (!_externalChargingSuppressed) {
            _controller.ApplyExternalCharging(dt, in request);
        }
        _begunStepIndex = request.StepIndex;
        _nextStepIndex = request.StepIndex + 1;
        _hasBegun = true;

        // Realized motor torque (post response / limits) split between traction and engine crank.
        float realizedDrive = _proposal.DrivePermitted ? Mathf.Max(_proposal.MotorTorqueNm, 0f) : 0f;
        float tractionShare = driveRequestTotal > 1e-4f ? _tractionDriveRequestNm / driveRequestTotal : 0f;
        _appliedTractionMotorTorqueNm = realizedDrive * tractionShare;
        _appliedCrankMotorTorqueNm = realizedDrive * (1f - tractionShare);
        // Generator load is an extra negative torque on the engine/common shaft (supervisor magnitude).
        _appliedGeneratorTorqueNm = Mathf.Max(0f, -_supervisor.GeneratorTorqueNm);
        LimitGeneratorToShaftSupply();

        ApplyWheelDrive(wheelPathEngaged, totalRatio, dt);

        if (System.Environment.GetEnvironmentVariable("BUSDRIVER_HYBRID_DEBUG") == "1"
            && (++_debugFrame % 20) == 0) {
            GD.Print($"[HYB] t={_nextStepIndex * dt:F2} v={vehicle.ForwardSpeed:F2} sel={_selector} " +
                     $"gear={MechanicalGear} amtGear={_transmission.Gear} shift={shiftInProgress} " +
                     $"path={wheelPathEngaged} amtPath={pathEngaged} mode={_supervisor.Mode} " +
                     $"eng={_engine.RunState} rpm={_engine.Rpm:F0} c0={_c0Engagement:F2} " +
                     $"shaftT={_engineShaftTorqueNm:F0}+{_appliedTractionMotorTorqueNm:F0}" +
                     $"-{_appliedGeneratorTorqueNm:F0} wheelT={_lastWheelTorqueTotal:F0} " +
                     $"crankW={_lastCrankWorkJ:F0} genW={_lastGeneratorWorkJ:F0} ramp={_torqueRamp:F2}");
        }
    }

    /// <summary>Debug frame counter for the env-gated hybrid trace.</summary>
    private int _debugFrame;

    /// <summary>
    /// The generator may only absorb what the engine (and, while C0 is open, the motor's own traction
    /// torque) actually supplies through the common shaft. Without this limit a low-SOC charge demand
    /// at idle would apply a large negative shaft torque and drag the wheels backwards / fake charge
    /// energy beyond the engine's output.
    /// </summary>
    private void LimitGeneratorToShaftSupply() {
        if (_appliedGeneratorTorqueNm <= 0f) {
            return;
        }
        float supply = _engineShaftTorqueNm + _appliedTractionMotorTorqueNm;
        _appliedGeneratorTorqueNm = Mathf.Clamp(_appliedGeneratorTorqueNm, 0f, Mathf.Max(0f, supply));
    }

    /// <summary>
    /// Phase 5: blends the motor regen proposal into the per-wheel service brake demand (replaces
    /// friction while braking, additive while coasting). Runs after the brake update and before the
    /// driving aids so ABS can still reduce the remaining friction channel.
    /// </summary>
    /// <summary>
    /// Physical-AMT step: supervisor policy → engine start/stop + C0/C1/shift requests → core
    /// <see cref="AmtModel"/> → output torque through the final drive and differentials. The model owns
    /// the engine, C0, C1, synchronisers and the real torque-interrupt window; the adapter only maps
    /// the supervisor requests and writes the model output to the wheels.
    /// </summary>
    private void BeginStepAmt(VehicleController vehicle, float dt) {
        _lastAmtDt = dt;
        UpdateSelector(vehicle);

        _lastThrottle = Mathf.Clamp(vehicle.Input.Throttle, 0f, 1f);
        _lastBrakePedal = Mathf.Clamp(vehicle.Input.Brake, 0f, 1f);
        _lastGrounded = vehicle.GroundedWheelCount > 0;
        _forwardSpeed = vehicle.ForwardSpeed;

        float rawAccel = dt > 1e-6f ? (vehicle.ForwardSpeed - _prevForwardSpeed) / dt : 0f;
        _prevForwardSpeed = vehicle.ForwardSpeed;
        _smoothedAccel = Mathf.Lerp(_smoothedAccel, Mathf.Clamp(rawAccel, -4f, 4f),
            1f - Mathf.Exp(-dt / 0.3f));

        float drivetrainOmega = DrivenAxleAngularVelocity();
        _prevShaftOmega = _shaftOmega;

        // Previous model feedback (one physics step delayed by construction).
        EngineRunState engineState = _modelResult?.EngineState ?? EngineRunState.Off;
        bool engineRunning = engineState == EngineRunState.Running;
        float engineRpm = _modelResult?.EngineRpm ?? 0f;
        int modelGear = _modelResult?.EngagedGear ?? 0;

        var supervisorInput = new HybridInput {
            dt = dt,
            Throttle = _lastThrottle,
            BrakePedal = _lastBrakePedal,
            ForwardSpeedMs = vehicle.ForwardSpeed,
            DrivenAxleAngularVelocityRadPerSec = drivetrainOmega,
            Soc = _controller.Soc,
            AuxLoadKw = _snapshot?.AuxPowerKw ?? _proposal?.AuxLoadKw ?? 0f,
            ReservoirPressureBar = vehicle.Brakes?.ReservoirPressureBar ?? 0f,
            Grounded = _lastGrounded,
            AbsActive = vehicle.Aids != null && vehicle.Aids.AbsActive,
            DoorOpen = vehicle.Doors is { IsOpenOrMoving: true },
            ChargingPlugInserted = _chargePlugInserted,
            Parked = ParkingBrakeEngaged(vehicle),
            HvacOn = vehicle.HvacOn || _definition.Accessories.HvacAlwaysOn,
            MotorTempC = _controller.Motor.TemperatureC,
            EngineRpm = engineRpm,
            EngineRunning = engineRunning,
            MechanicalGear = modelGear,
            ShiftInProgress = _modelInterruption && _modelHasSteadyGear && _modelTorqueRamp <= 0.001f,
            Toggle = HybridToggle.None,
        };
        _supervisor.Step(in supervisorInput);

        // The core AmtModel constructs its engine already running; a P2 hybrid must start from engine
        // Off. Hold an explicit stop request until the model reports Off, then let the supervisor policy
        // own start/stop. This also guarantees the H cases see a real crank phase after the first start.
        bool engineStartRequest = _supervisor.EngineStartRequested;
        bool engineStopRequest = _supervisor.EngineStopRequested;
        if (_amtInitialStopPending) {
            if (_modelResult != null && _modelResult.EngineState == EngineRunState.Off) {
                _amtInitialStopPending = false;
            } else {
                engineStartRequest = false;
                engineStopRequest = true;
            }
        }

        // ---- Motor torque on the common shaft (positive = engine rotation direction) ----
        bool debugNeutral = _debugMechanicalGear is 0;
        bool wheelPathEngaged = !debugNeutral
                                && (_selector == DriveSelector.Drive || _selector == DriveSelector.Reverse);
        float tractionRequest = wheelPathEngaged
            ? _lastThrottle * Mathf.Max(0f, _definition.Motor.PeakTorqueNm)
            : 0f;
        float crankRequest = _supervisor.EngineStartRequested && !engineRunning
            ? Mathf.Max(0f, _supervisor.MotorAssistTorqueNm)
            : 0f;
        if (_modelResult?.EngineState == EngineRunState.Cranking) {
            // The physical engine is a free inertia on the common shaft; the legacy 700 N·m starter
            // torque would overspeed it far beyond idle before the crank timer fires. Cap it so the
            // crank stays a realistic starter-speed ramp (H2 still sees several kW of crank power).
            crankRequest = Mathf.Min(crankRequest, 420f);
        }
        float generatorTorque = Mathf.Min(0f, _supervisor.GeneratorTorqueNm);
        // Generator load is only meaningful through an engaged mechanical path; with C1/Kgear open at
        // standstill the engine would just charge the battery in neutral (H2 expects the crank drain).
        if (!wheelPathEngaged && !(_modelResult?.C1Locked ?? false)) {
            generatorTorque = 0f;
        }
        _tractionDriveRequestNm = tractionRequest;
        _crankAssistRequestNm = crankRequest;
        _appliedGeneratorTorqueNm = -generatorTorque;
        float motorDriveRequest = tractionRequest + crankRequest;
        float regenRequest = ComputeRegenRequest(wheelPathEngaged, _modelInterruption);

        // ---- Core step: HV / temperature / battery boundaries for the motor part ----
        bool corePathEngaged = wheelPathEngaged || crankRequest > 0f;
        DriveSelector coreSelector = corePathEngaged ? DriveSelector.Drive : DriveSelector.Neutral;
        var request = new PowertrainStepRequest {
            StepIndex = _nextStepIndex,
            Dt = dt,
            Throttle = _lastThrottle,
            BrakePedal = _lastBrakePedal,
            Selector = coreSelector,
            ParkingBrakeEngaged = ParkingBrakeEngaged(vehicle),
            DoorOpen = vehicle.Doors is { IsOpenOrMoving: true },
            ChargingPlugInserted = !_externalChargingSuppressed && _chargePlugInserted,
            PowerOnRequested = _powerOnRequested,
            PowerOffRequested = !_powerOnRequested,
            Grounded = _lastGrounded,
            ForwardSpeedMs = vehicle.ForwardSpeed,
            DrivenAxleAngularVelocityRadPerSec = _modelMotorOmega,
            AbsActive = vehicle.Aids != null && vehicle.Aids.AbsActive,
            ShiftInProgress = _modelInterruption,
            MechanicalPathEngaged = corePathEngaged,
            AmbientTempC = _ambientTempC,
            ReservoirPressureBar = vehicle.Brakes?.ReservoirPressureBar ?? 0f,
            CompressorPowerAvailable = CompressorPowerAvailable(),
            HvacOn = vehicle.HvacOn || _definition.Accessories.HvacAlwaysOn,
            ManualTorqueControl = true,
            ManualDriveTorqueNm = motorDriveRequest,
            ManualRegenTorqueNm = regenRequest,
        };
        _proposal = _controller.BeginStep(in request);
        if (!_externalChargingSuppressed) {
            _controller.ApplyExternalCharging(dt, in request);
        }
        _begunStepIndex = request.StepIndex;
        _nextStepIndex = request.StepIndex + 1;
        _hasBegun = true;

        float realizedDrive = _proposal.DrivePermitted ? Mathf.Max(0f, _proposal.MotorTorqueNm) : 0f;
        float crankShare = motorDriveRequest > 1e-4f ? crankRequest / motorDriveRequest : 0f;
        _appliedTractionMotorTorqueNm = realizedDrive * (1f - crankShare);
        _appliedCrankMotorTorqueNm = realizedDrive * crankShare;
        float motorTorque = realizedDrive + generatorTorque;
        // Stabilisation for the physical model: while the engine is being cranked / started through a
        // slipping C1, the motor is on the same inertia as the engine; an unrestricted traction torque
        // would spin the common shaft far past the engine limit. Cap the motor torque until C1 locks
        // (the launch phase before engine start keeps full motor torque), and cut it completely above
        // the engine overspeed guard.
        float engineMaxRpm = _transmissionDefinition?.Engine?.MaxRpm ?? 2200f;
        if (_modelResult != null) {
            if (Mathf.Abs(_modelResult.EngineRpm) > engineMaxRpm * 1.05f) {
                motorTorque = 0f;
            } else if (!_modelResult.C1Locked
                       && _modelResult.EngineState is EngineRunState.Cranking or EngineRunState.Running) {
                motorTorque = Mathf.Clamp(motorTorque, -400f, 400f);
            }
        }
        _modelMotorTorqueRequestNm = motorTorque;

        // ---- Physical AMT step ----
        var transmissionInput = new TransmissionStepInput {
            StepIndex = _begunStepIndex,
            Dt = dt,
            SubstepCount = 8,
            Throttle = engineRunning ? Mathf.Clamp(_supervisor.EngineTorqueFraction, 0f, 1f) : 0f,
            ForwardSpeedMs = vehicle.ForwardSpeed,
            Direction = ModelDirection(),
            ManualUpshift = false,
            ManualDownshift = false,
            OutputAngularVelocityRadPerSec = drivetrainOmega * _modelFinalDriveRatio,
            OutputInertiaKgM2 = 0f,
            OutputLoadTorqueNm = 0f,
            EnginePresent = true,
            EngineStartRequest = engineStartRequest,
            EngineStopRequest = engineStopRequest,
            ExhaustBrakeRequested = _exhaustBrakeRequested,
            MotorTorqueNm = motorTorque,
            AmbientTemperatureC = _ambientTempC,
            ParkingBrakeEngaged = ParkingBrakeEngaged(vehicle),
            Paused = false,
        };
        _modelResult = _amtModel!.Step(in transmissionInput);
        _modelMotorWorkJ = _modelResult.MotorWorkJ;
        _modelEngineWorkJ = _modelResult.EngineWorkJ;
        _modelMotorOmega = _modelResult.MotorRpm * Mathf.Tau / 60f;
        _modelOutputTorqueNm = _modelResult.OutputTorqueNm;
        _modelDriveCapacity = _modelResult.DriveTorqueCapacityNm;
        _modelRegenCapacity = _modelResult.RegenTorqueCapacityNm;
        _modelInterruption = _modelResult.TorqueInterruptionActive;
        _shaftOmega = _modelMotorOmega;
        // Numerical guard: the physical model is stiff while the engine is being cranked through C0.
        // Never let a non-finite / absurd output torque reach the wheels or the energy ledger.
        if (!float.IsFinite(_modelOutputTorqueNm) || Mathf.Abs(_modelOutputTorqueNm) > 2e5f) {
            if (!_modelFaultLogged) {
                _modelFaultLogged = true;
                GD.PushError($"{_preset.DisplayName}: AMT model produced an invalid output torque " +
                             $"({_modelOutputTorqueNm}); clamping it to zero for this step.");
            }
            _modelOutputTorqueNm = 0f;
            _modelMotorWorkJ = 0f;
            _modelEngineWorkJ = 0f;
            _modelDriveCapacity = 0f;
            _modelRegenCapacity = 0f;
            _modelInterruption = true;
        }
        if (_modelResult.EngagedGear != 0) {
            _modelHasEngagedGear = true;
            if (!_modelInterruption) {
                _modelHasSteadyGear = true;
            }
        }
        if (System.Environment.GetEnvironmentVariable("BUSDRIVER_HYBRID_DEBUG") == "1"
            && (++_debugFrame % 10) == 0) {
            GD.Print($"[HYB-AMT] t={_begunStepIndex * dt:F2} v={vehicle.ForwardSpeed:F2} " +
                     $"sel={_selector} mode={_supervisor.Mode} eng={_modelResult.EngineState} " +
                     $"engRpm={_modelResult.EngineRpm:F0} c0={_modelResult.C0Locked} " +
                     $"c1={_modelResult.C1Locked} gear={_modelResult.EngagedGear}->" +
                     $"{_modelResult.TargetGear} phase={_modelResult.Phase} int={_modelInterruption} " +
                     $"cap={_modelDriveCapacity:F0}/{_modelRegenCapacity:F0} " +
                     $"motorTq={motorTorque:F0} outTq={_modelOutputTorqueNm:F0} " +
                     $"startReq={engineStartRequest} stopReq={engineStopRequest}");
        }
        if (_modelResult.Fault != TransmissionFault.None && !_modelFaultLogged) {
            _modelFaultLogged = true;
            GD.PushWarning($"{_preset.DisplayName}: AMT fault {_modelResult.Fault} " +
                           $"({_modelResult.FaultDetail}); torque is limited by the model.");
        }

        ApplyWheelDriveAmt(wheelPathEngaged);
    }

    /// <summary>Writes the AMT model output torque (gearbox side) to the driven wheels through the final drive.</summary>
    private void ApplyWheelDriveAmt(bool wheelPathEngaged) {
        _lastWheelTorqueTotal = 0f;
        // No wheel torque while the path is open: the model's real torque-interrupt window, an open
        // gear (Kgear neutral / debug override 0), or the supervisor's AmtShift mode (which lags the
        // model by one step and must never expose torque on the wheels).
        bool cut = !wheelPathEngaged
                   || MechanicalGear == 0
                   || _modelInterruption
                   || _modelDriveCapacity < 1f
                   || _supervisor.Mode == HybridMode.AmtShift
                   || (_modelResult?.EngineState == EngineRunState.Cranking && !_modelResult.C1Locked);
        // Slew the driveline torque into/out of the interrupt so the AMT shift does not step the wheel
        // torque (H1 jerk), while the reported AmtShift window only starts once the torque is zero (H4).
        float rate = cut ? dtAmtCutSeconds : dtAmtResumeSeconds;
        _modelTorqueRamp = Mathf.MoveToward(_modelTorqueRamp, cut ? 0f : 1f,
            Mathf.Max(_lastAmtDt, 1e-4f) / Mathf.Max(rate, 1e-3f));
        if (cut || _modelTorqueRamp <= 1e-3f) {
            _wheelTorqueSlewedNm = Mathf.MoveToward(_wheelTorqueSlewedNm, 0f,
                WheelTorqueSlewNmPerSec * Mathf.Max(_lastAmtDt, 1e-4f));
            return;
        }
        float wheelTorqueTarget = _modelOutputTorqueNm * _modelFinalDriveRatio * _modelTorqueRamp;
        if (!float.IsFinite(wheelTorqueTarget)) {
            _wheelTorqueSlewedNm = 0f;
            return;
        }
        // Rate-limit the delivered axle torque: the AMT model's clutch lock/synchroniser events are
        // physically fast, but stepping 20 kN·m into the wheels in one frame is not a drivable input
        // (and the H1 jerk budget is 150 m/s³). The model's own ledger keeps the un-slewed torque.
        _wheelTorqueSlewedNm = Mathf.MoveToward(_wheelTorqueSlewedNm, wheelTorqueTarget,
            WheelTorqueSlewNmPerSec * Mathf.Max(_lastAmtDt, 1e-4f));
        if (Mathf.Abs(_wheelTorqueSlewedNm) <= 1e-3f) {
            return;
        }
        _lastWheelTorqueTotal = _wheelTorqueSlewedNm;
        for (int i = 0; i < _drivenAxles.Count; i++) {
            float share = _axleBias[i] / _totalBias;
            _drivenAxles[i].Distribute(_wheelTorqueSlewedNm * share, _lastAmtDt);
        }
    }

    private const float dtAmtCutSeconds = 0.12f;
    private const float dtAmtResumeSeconds = 0.20f;
    private const float WheelTorqueSlewNmPerSec = 120000f;
    private float _lastAmtDt = 1f / 60f;
    private float _wheelTorqueSlewedNm;

    /// <summary>Direction input for the physical AMT: debug gear override first, then the D/N/R selector.</summary>
    private TransmissionDirection ModelDirection() {
        if (_debugMechanicalGear.HasValue) {
            int gear = _debugMechanicalGear.Value;
            return gear == 0
                ? TransmissionDirection.Neutral
                : gear < 0
                    ? TransmissionDirection.Reverse
                    : TransmissionDirection.Drive;
        }
        return _selector switch {
            DriveSelector.Drive => TransmissionDirection.Drive,
            DriveSelector.Reverse => TransmissionDirection.Reverse,
            _ => TransmissionDirection.Neutral,
        };
    }

    public void BlendServiceBrakes(VehicleController vehicle, float dt) {
        _regenAppliedAtWheelsNm = 0f;
        _appliedRegenMotorTorqueNm = 0f;
        if (vehicle == null) {
            return;
        }

        IReadOnlyList<WheelController> wheels = vehicle.GetWheels();
        for (int i = 0; i < wheels.Count; i++) {
            wheels[i].RegenTorque = 0f;
        }
        if (_proposal == null) {
            return;
        }

        float motorRegen = Mathf.Max(_proposal.RegenTorqueNm, 0f);
        float speedMs = Mathf.Abs(vehicle.ForwardSpeed);
        float minRegenSpeed = Mathf.Max(0f, _definition.Traction.RegenMinSpeedMs);
        bool useModel = _amtModel != null;
        int mechanicalGear = MechanicalGear;
        float gearRatio = useModel ? 1f : Mathf.Abs(GearRatio(mechanicalGear));
        float totalRatioAbs = useModel
            ? Mathf.Abs(_modelResult?.Ratio ?? 0f) * _modelFinalDriveRatio
            : Mathf.Abs(TotalRatio());
        // With the physical AMT the model reports the true regen capacity: it is exactly zero while the
        // C1/Kgear path is open or the shift interrupt is active, so regen must be forbidden then.
        bool modelRegenAvailable = !useModel
                                   || (_modelRegenCapacity > 1f
                                       && !_modelInterruption
                                       && (_modelResult?.PathConnected ?? false));
        bool regenPermitted = _proposal.Ready
                              && !_chargePlugInserted
                              && _lastGrounded
                              && speedMs >= minRegenSpeed
                              && mechanicalGear != 0
                              && gearRatio > 1e-4f
                              && totalRatioAbs > 1e-4f
                              && modelRegenAvailable
                              && !_proposal.RegenLimit.HasFlag(RegenLimitReason.AbsActive)
                              && !_proposal.RegenLimit.HasFlag(RegenLimitReason.Airborne)
                              && !_proposal.RegenLimit.HasFlag(RegenLimitReason.NoMechanicalPath);
        if (!regenPermitted || motorRegen <= 1e-3f) {
            return;
        }

        IReadOnlyList<float>? serviceDemand = vehicle.Brakes?.ServiceBrakeTorquePerWheel;
        float regenEfficiency = Mathf.Clamp(_definition.Drivetrain.RegenEfficiency, 1e-4f, 1f);
        // Regen energy flows wheel -> motor: W_motor = W_wheel * eta, so the wheel braking torque that
        // realizes a motor-shaft regen torque is T_wheel = T_motor * |ratio| / eta (inverse mapping).
        float axleRegenTotal = motorRegen * totalRatioAbs / regenEfficiency;
        bool coasting = _lastBrakePedal <= RegenPedalEpsilon;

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
            float wheelEndPerMotor = Mathf.Max(totalRatioAbs / regenEfficiency, 1e-6f);
            _appliedRegenMotorTorqueNm = _regenAppliedAtWheelsNm / wheelEndPerMotor;
        }
    }

    /// <summary>
    /// Phase 5–6: settles the battery from the motor-shaft work that was actually executed this step
    /// (traction, engine crank, generation and wheel regen) and publishes the authoritative snapshot.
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

        // Mean common-shaft speed over the step (regen work uses the executed wheel ledger).
        float meanShaftOmega = 0.5f * (_prevShaftOmega + _shaftOmega);
        float dtSeconds = Mathf.Max(dt, 0f);
        float regenEfficiency = Mathf.Clamp(_definition.Drivetrain.RegenEfficiency, 1e-4f, 1f);

        var execution = new PowertrainExecution {
            StepIndex = _begunStepIndex,
            Airborne = airborne,
        };

        float totalRegenWorkJ = 0f;
        float realizedRegenTorque = 0f;
        for (int i = 0; i < wheels.Count; i++) {
            WheelController wheel = wheels[i];
            bool driven = i < _drivenWheelMask.Count && _drivenWheelMask[i];
            float meanOmega = i < _prevWheelAngularVelocity.Count
                ? 0.5f * (_prevWheelAngularVelocity[i] + wheel.AngularVelocity)
                : wheel.AngularVelocity;

            float motorRegenWorkJ = 0f;
            if (driven && !airborne) {
                // The wheel ledger books only the regen torque source, so this is the motor-driven
                // braking energy at the wheel; convert wheel -> motor with the regen efficiency.
                motorRegenWorkJ = Mathf.Max(wheel.RegenWorkJ, 0f) * regenEfficiency;
            }
            totalRegenWorkJ += motorRegenWorkJ;
            realizedRegenTorque += driven ? Mathf.Abs(wheel.ExecutedRegenTorque) : 0f;

            execution.Wheels.Add(new WheelExecutionFeedback {
                WheelIndex = i,
                Driven = driven,
                WheelAngularVelocityRadPerSec = meanOmega,
                MotorDriveWorkJ = 0f,
                MotorRegenWorkJ = motorRegenWorkJ,
                FrictionBrakeWorkJ = wheel.FrictionBrakeWorkJ,
                ParkingBrakeWorkJ = wheel.ParkingBrakeWorkJ,
                RollingResistanceWorkJ = wheel.RollingResistanceWorkJ,
                ResidualJ = wheel.ResidualWorkJ,
                RealizedRegenTorqueNm = wheel.ExecutedRegenTorque,
                RealizedDriveTorqueNm = wheel.ExecutedDriveTorque,
            });
        }

        // Motor-shaft work split (positive = delivered; crank is drawn from the DC bus, generation and
        // regen are absorbed). With the physical AMT the model's own motor-shaft ledger is authoritative
        // (it already includes the clutch/gear losses); the legacy path integrates the applied torques.
        float tractionWorkJ;
        float crankWorkJ;
        float generatorWorkJ;
        float regenWorkJ = totalRegenWorkJ;
        bool useModel = _amtModel != null;
        if (useModel) {
            // ASR may have scaled the wheel torque after the model step: the battery must only pay for
            // the motor work whose torque actually reached the wheels (not the pre-ASR request).
            float asrScale = AsrDriveScale(wheels, Mathf.Abs(_lastWheelTorqueTotal));
            float motorWorkJ = airborne ? 0f : _modelMotorWorkJ * asrScale;
            float deliveredWorkJ = Mathf.Max(0f, motorWorkJ);
            generatorWorkJ = airborne ? 0f : Mathf.Max(0f, -motorWorkJ);
            crankWorkJ = 0f;
            if (!airborne
                && deliveredWorkJ > 0f
                && _modelEngineWorkJ < 0f
                && _modelResult?.EngineState == EngineRunState.Cranking) {
                crankWorkJ = Mathf.Min(deliveredWorkJ, -_modelEngineWorkJ);
            }
            tractionWorkJ = Mathf.Max(0f, deliveredWorkJ - crankWorkJ);
            meanShaftOmega = _modelMotorOmega;
        } else {
            tractionWorkJ = Mathf.Max(0f, _appliedTractionMotorTorqueNm * meanShaftOmega * dtSeconds);
            crankWorkJ = Mathf.Max(0f, _appliedCrankMotorTorqueNm * meanShaftOmega * dtSeconds);
            generatorWorkJ = _appliedGeneratorTorqueNm * Mathf.Abs(meanShaftOmega) * dtSeconds;
        }

        if (airborne) {
            tractionWorkJ = 0f;
            crankWorkJ = 0f;
            generatorWorkJ = 0f;
            regenWorkJ = 0f;
        }

        execution.MotorDriveWorkJ = tractionWorkJ;
        execution.MotorCrankWorkJ = crankWorkJ;
        execution.MotorGeneratorWorkJ = generatorWorkJ;
        execution.MotorRegenWorkJ = regenWorkJ;
        _lastCrankWorkJ = crankWorkJ;
        _lastGeneratorWorkJ = generatorWorkJ;
        execution.MotorSpeedRadPerSec = meanShaftOmega;

        float motorDisplacement = Mathf.Abs(meanShaftOmega) * dtSeconds;
        if (useModel && motorDisplacement > 1e-3f) {
            execution.AverageMotorTorqueNm =
                (tractionWorkJ + crankWorkJ - generatorWorkJ - regenWorkJ) / motorDisplacement;
        } else {
            execution.AverageMotorTorqueNm = useModel
                ? _modelMotorTorqueRequestNm
                : _appliedTractionMotorTorqueNm
                  + _appliedCrankMotorTorqueNm
                  - _appliedGeneratorTorqueNm
                  - _appliedRegenMotorTorqueNm;
        }

        for (int i = 0; i < wheels.Count && i < _prevWheelAngularVelocity.Count; i++) {
            _prevWheelAngularVelocity[i] = wheels[i].AngularVelocity;
        }

        PowertrainStepResult? result = _controller.CommitStep(in execution);
        if (result != null && result.Accepted) {
            _snapshot = result;
        }

        bool moving = Mathf.Abs(vehicle.ForwardSpeed) > MovingSpeedThresholdMs;
        _brakeLampActive = !airborne
                           && _lastBrakePedal > RegenPedalEpsilon
                           && moving
                           && realizedRegenTorque > BrakeLampRegenThresholdNm;
    }

    // ---------------------------------------------------------------------------------------------
    // Internals
    // ---------------------------------------------------------------------------------------------

    private EngineComponent CreateEngine() {
        var engine = new EngineComponent(_preset.Engine ?? new EnginePreset(), startRunning: false) {
            CrankSeconds = Mathf.Max(0.05f, _definition.EngineStartSeconds),
        };
        return engine;
    }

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

    /// <summary>D/N/R selection from the existing ShiftUp/ShiftDown edges (same mapping as the BEV adapter).</summary>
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
            GD.Print($"{vehicle.Name}: hybrid selector {vehicle.Selector} -> {selector} " +
                     $"(speed {vehicle.ForwardSpeed:F2} m/s).");
            vehicle.Selector = selector;
        }
        _selector = selector;
    }

    /// <summary>Moves the AMT to follow the D/N/R selector and advances the automatic shift schedule.</summary>
    private void UpdateMechanicalSelection(VehicleController vehicle, float dt, float drivetrainOmega) {
        float totalRatio = TotalRatio();
        float wheelSpinRpm = Mathf.Abs(drivetrainOmega * totalRatio) * 60f / Mathf.Tau;
        float wheelRadius = Mathf.Max(_definition.Drivetrain.WheelRadiusM, 0.1f);
        float roadOmega = Mathf.Abs(vehicle.ForwardSpeed) / wheelRadius;
        float roadSpeedRpm = Mathf.Abs(roadOmega * totalRatio) * 60f / Mathf.Tau;
        float shiftRpm = Mathf.Min(wheelSpinRpm, roadSpeedRpm);

        _transmission.Update(shiftRpm, vehicle.ForwardSpeed, _lastThrottle, _smoothedAccel,
            manualUp: false, manualDown: false, dt);

        // Publish the newly engaged gear only once the torque-interrupt shift has completed (during
        // the interrupt the old gear is still the mechanically engaged one).
        if (!_transmission.IsShifting) {
            _engagedGear = _transmission.Gear;
        }

        if (_debugMechanicalGear.HasValue) {
            return;
        }

        // Follow the D/N/R selector with the AMT. Neutral deliberately leaves the current gear alone:
        // the D/N/R policy already gates (zeroes) wheel torque, and re-selecting Neutral on every
        // reset would otherwise cause a spurious gear change + torque-interrupt at spawn
        // (which the H1/H4 cases observe as a fake AMT shift before the vehicle has moved).
        if (_selector == DriveSelector.Drive) {
            if (_transmission.Gear < 1) {
                _transmission.RequestShiftUp();
            }
        } else if (_selector == DriveSelector.Reverse) {
            if (_transmission.Gear > -1) {
                _transmission.RequestShiftDown();
            }
        }
    }

    private float ComputeEngineTargetRpm(bool pathEngaged, float wheelShaftOmega) {
        if (_engine.RunState is EngineRunState.Off or EngineRunState.Stopping) {
            return 0f;
        }
        float idle = Mathf.Max(_definition.EngineIdleRpm, 1f);
        if (_engine.RunState == EngineRunState.Cranking) {
            return idle;
        }
        // Engine speed only follows the shaft when C0 is (being) engaged; with C0 open the engine
        // idles independently of the wheel-driven shaft.
        bool c0Coupling = _c0Engagement > 0.01f;
        if (!pathEngaged || !c0Coupling) {
            return idle;
        }
        float shaftRpm = Mathf.Abs(wheelShaftOmega) * 60f / Mathf.Tau;
        return Mathf.Max(shaftRpm, idle);
    }

    private float ComputeRegenRequest(bool pathEngaged, bool shiftInProgress) {
        if (!pathEngaged || shiftInProgress || _chargePlugInserted || !_lastGrounded) {
            return 0f;
        }
        float speedMs = Mathf.Abs(_forwardSpeed);
        float minSpeed = Mathf.Max(0f, _definition.Traction.RegenMinSpeedMs);
        float fadeSpeed = Mathf.Max(minSpeed + 0.1f, _definition.Traction.RegenFadeSpeedMs);
        if (speedMs < minSpeed) {
            return 0f;
        }
        float fade = Mathf.Clamp((speedMs - minSpeed) / Mathf.Max(1e-3f, fadeSpeed - minSpeed), 0f, 1f);
        float request = 0f;
        if (_lastBrakePedal > RegenPedalEpsilon) {
            request = _lastBrakePedal * Mathf.Max(0f, _definition.Traction.RegenPedalTorqueNm);
        } else if (_lastThrottle <= RegenPedalEpsilon) {
            request = Mathf.Max(0f, _definition.Traction.RegenCoastTorqueNm);
        }
        return request * fade;
    }

    /// <summary>Forward speed cached for the regen fade / gating (set in BeginStep).</summary>
    private float _forwardSpeed;

    private void ApplyWheelDrive(bool pathEngaged, float totalRatio, float dt) {
        if (!pathEngaged || Mathf.Abs(totalRatio) < 1e-4f) {
            _lastWheelTorqueTotal = 0f;
            return;
        }

        float shaftTorque = _engineShaftTorqueNm
                            + _appliedTractionMotorTorqueNm
                            - _appliedGeneratorTorqueNm;
        float transmissionEfficiency = Mathf.Clamp(_transmissionPreset.Efficiency, 0f, 1f);
        float wheelTorqueTotal = shaftTorque * totalRatio * transmissionEfficiency * _torqueRamp;
        if (!float.IsFinite(wheelTorqueTotal)) {
            wheelTorqueTotal = 0f;
        }
        _lastWheelTorqueTotal = wheelTorqueTotal;
        if (System.Environment.GetEnvironmentVariable("BUSDRIVER_HYBRID_DEBUG") == "1"
            && Mathf.Abs(wheelTorqueTotal - _prevWheelTorqueDebug) > 3000f) {
            GD.Print($"[HYB-T] wheelT {_prevWheelTorqueDebug:F0}->{wheelTorqueTotal:F0} " +
                     $"mode={_supervisor.Mode} eng={_engine.RunState} rpm={_engine.Rpm:F0} " +
                     $"c0={_c0Engagement:F2} ramp={_torqueRamp:F2} thr={_lastThrottle:F2} " +
                     $"sel={_selector} gear={MechanicalGear} shaft=" +
                     $"({_engineShaftTorqueNm:F0}+{_appliedTractionMotorTorqueNm:F0}" +
                     $"-{_appliedGeneratorTorqueNm:F0}) v={_forwardSpeed:F2}");
        }
        _prevWheelTorqueDebug = wheelTorqueTotal;

        for (int i = 0; i < _drivenAxles.Count; i++) {
            float share = _axleBias[i] / _totalBias;
            _drivenAxles[i].Distribute(wheelTorqueTotal * share, dt);
        }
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

    private float GearRatio(int gear) {
        if (gear > 0 && gear <= _transmissionPreset.ForwardGearCount) {
            return _transmissionPreset.ForwardGearRatios[gear - 1];
        }
        if (gear < 0) {
            return -_transmissionPreset.ReverseGearRatio;
        }
        return 0f;
    }

    private float TotalRatio() => GearRatio(MechanicalGear) * _transmissionPreset.FinalDriveRatio;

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

    /// <summary>
    /// Ratio between the wheel torque that actually reached the driven wheels after the driving aids
    /// (ASR/ABS) and the torque the adapter delivered. 1 when nothing cut it.
    /// </summary>
    private float AsrDriveScale(IReadOnlyList<WheelController> wheels, float deliveredWheelTorque) {
        if (deliveredWheelTorque <= 1e-3f) {
            return 1f;
        }
        float actual = 0f;
        for (int i = 0; i < _drivenAxleIndices.Count; i++) {
            int leftIdx = _drivenAxleIndices[i] * 2;
            int rightIdx = leftIdx + 1;
            if (leftIdx >= 0 && rightIdx < wheels.Count) {
                actual += Mathf.Abs(wheels[leftIdx].MotorTorque + wheels[rightIdx].MotorTorque);
            }
        }
        return Mathf.Clamp(actual / deliveredWheelTorque, 0f, 1f);
    }
}
