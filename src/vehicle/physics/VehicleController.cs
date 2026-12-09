using System;
using System.Collections.Generic;
using BusDriver.ConsoleHosts;
using BusDriver.Core.Vehicle.Powertrain;
using BusDriver.Core.Vehicle.Transmission;
using Godot;
using BusDriver.World;

namespace BusDriver.Vehicle;

/// <summary>
/// Root of a single vehicle unit (tractor, truck or trailer). Owns the chassis <see cref="RigidBody3D"/>
/// and drives the wheel controllers, steering, brakes and powertrain each physics step.
///
/// Forces are applied to this one rigid body; the wheels are logical (cast-based) and never simulate
/// as separate bodies, which keeps a multi-axle articulated rig stable.
///
/// Local frame convention: +Z forward, -X right (right-handed: forward × up), +Y up.
/// </summary>
[GlobalClass]
public partial class VehicleController : RigidBody3D {
    [Export] public VehiclePreset Preset;

    /// <summary>Physics layers treated as drivable ground.</summary>
    [Export(PropertyHint.Layers3DPhysics)] public uint GroundMask = WorldPhysicsLayers.VehicleGroundMask;

    /// <summary>When true this unit reads player input; trailers leave this false.</summary>
    [Export] public bool ReadPlayerInput = true;

    /// <summary>Auto-spawn wheel controllers and a box collider from the preset on ready.</summary>
    [Export] public bool AutoBuild = true;

    /// <summary>
    /// Raised when this body contacts a collider on <see cref="WorldPhysicsLayers.Traffic"/> during
    /// <c>_IntegrateForces</c>. Arguments: collider node, pre-impact relative speed (m/s), contact impulse
    /// magnitude (N·s, the maximum across that body's manifold this frame). Scoring listens to this instead
    /// of <c>BodyEntered</c>: a fully inelastic head-on collision leaves both bodies at the same velocity
    /// afterwards, so the old post-contact Δv was ~0 and the −100 event was missed. The speed uses the
    /// cached pre-step velocity because contact impulses are already solved when this callback runs.
    /// </summary>
    public event Action<Node, float, float>? TrafficContactDetected;

    private readonly Dictionary<Rid, int> _lastTrafficContactFrame = new();

    /// <summary>Optional packed scene used as the visual mesh for each wheel.</summary>
    [Export] public PackedScene WheelVisualScene;

    /// <summary>
    /// Debug mode: disables the service-door interlock — doors may be opened while moving and
    /// without the parking brake, and open doors no longer cut the throttle (the bus can drive away
    /// with the doors open). Can also be switched on with <c>BUSDRIVER_DEBUG_NO_DOOR_INTERLOCK=1</c>.
    /// </summary>
    [Export] public bool DebugNoDoorInterlock;

    public readonly VehicleInputState Input = new();

    /// <summary>Discrete driver commands (doors, lights, wipers, indicators, retarder, parking brake).</summary>
    public readonly VehicleCommandState Commands = new();

    /// <summary>Live state of the electronic driving aids and auxiliary brakes.</summary>
    public readonly DriverAidState Aids = new();

    /// <summary>
    /// Optional input device abstraction. When <see cref="ReadPlayerInput"/> is true and this is
    /// null, a default <see cref="GodotVehicleInputSource"/> (keyboard + gamepad) is created on
    /// ready. Tests/replays set a <see cref="ScriptedInputSource"/> instead.
    /// </summary>
    public IVehicleInputSource InputSource { get; set; }

    /// <summary>Service-door state machine.</summary>
    public VehicleDoorSystem Doors { get; private set; }

    /// <summary>Wiper state machine.</summary>
    public WiperSystem Wipers { get; private set; }

    /// <summary>Exterior lighting controller.</summary>
    public VehicleLightSystem Lights { get; private set; }

    /// <summary>Electronic driving aids (ABS/ASR/ESC) and auxiliary brakes (engine brake/retarder).</summary>
    public VehicleDrivingSystems DrivingSystems { get; private set; }

    /// <summary>
    /// Gameplay/service hook: force the spring parking brake request as a state (used while the bus is
    /// being serviced at a route stop, where the handbrake must stay applied during the stop camera).
    /// The player can still toggle the brake normally after the service ends.
    /// </summary>
    public void SetParkingBrakeRequested(bool engaged) => DrivingSystems?.SetParkingBrakeRequested(engaged);

    public SteeringController Steering => _steering;
    public BrakeController Brakes => _brakes;
    public IReadOnlyList<VehicleAxle> Axles => _axles;
    public Powertrain Powertrain => _powertrain;
    public float ForwardSpeed { get; private set; }

    /// <summary>
    /// Electric powertrain adapter (BEV, P1). Non-null only when <see cref="VehiclePreset.Electrified"/>
    /// declares a battery-electric profile; mutually exclusive with the diesel <see cref="Powertrain"/>
    /// and with <see cref="Hybrid"/>.
    /// </summary>
    public ElectricPowertrain? Electric { get; private set; }

    /// <summary>
    /// Parallel-AMT hybrid adapter (P2). Non-null only when <see cref="VehiclePreset.Electrified"/>
    /// declares a parallel-hybrid profile; mutually exclusive with <see cref="Electric"/> and the diesel
    /// <see cref="Powertrain"/>. Consumers read the end-of-step <c>Snapshot</c> from here.
    /// </summary>
    public HybridPowertrain? Hybrid { get; private set; }

    /// <summary>True when this vehicle runs an electric or parallel-hybrid powertrain instead of diesel.</summary>
    public bool IsElectrified => Electric != null || Hybrid != null;

    /// <summary>
    /// Driver direction selection (D/N/R). Separate from the diesel mechanical gear; tests and
    /// gameplay may set it directly; the adapters also move it on ShiftUp/ShiftDown input edges.
    /// </summary>
    public DriveSelector Selector { get; set; } = DriveSelector.Neutral;

    /// <summary>HVAC request forwarded into the electric/hybrid powertrain step request.</summary>
    public bool HvacOn { get; set; }

    /// <summary>Charging plug state (drive interlock for electric/hybrid powertrains).</summary>
    public bool ChargingPlugInserted { get; private set; }

    /// <summary>HV power-on request (key on). Electrified vehicles default to powered once spawned.</summary>
    public bool PowertrainPowerRequested { get; private set; } = true;

    /// <summary>Inserts/removes the charging plug; forwarded to the electric/hybrid adapter.</summary>
    public void SetChargePlugInserted(bool inserted) {
        ChargingPlugInserted = inserted;
        Electric?.SetChargePlugInserted(inserted);
        Hybrid?.SetChargePlugInserted(inserted);
    }

    /// <summary>Alias kept for call sites that use the longer name.</summary>
    public void SetChargingPlugInserted(bool inserted) => SetChargePlugInserted(inserted);

    /// <summary>HV power on/off request (key); forwarded to the electric/hybrid adapter.</summary>
    public void SetPowertrainPowerRequested(bool on) {
        PowertrainPowerRequested = on;
        Electric?.SetPowerRequested(on);
        Hybrid?.SetPowerRequested(on);
    }

    /// <summary>
    /// Resets the electrified powertrain runtime state (respawn / teleport / headless test reset):
    /// SOC/temperature/timers in the adapter, hybrid engine Off + C0 open + AMT re-initialised, and the
    /// driver-side runtime state (selector Neutral, plug removed, power requested on) made consistent
    /// with a freshly spawned vehicle. Diesel vehicles are unaffected.
    /// </summary>
    public void ResetElectrifiedState() {
        ChargingPlugInserted = false;
        PowertrainPowerRequested = true;
        Selector = DriveSelector.Neutral;

        Electric?.SetChargePlugInserted(false);
        Hybrid?.SetChargePlugInserted(false);
        Electric?.Reset();
        Hybrid?.Reset();
        Electric?.SetPowerRequested(true);
        Hybrid?.SetPowerRequested(true);
    }

    // ---------------------------------------------------------------------------------------------
    // P3 electrified operations / session helpers (forward to Electric/Hybrid; no-ops on diesel)
    // ---------------------------------------------------------------------------------------------

    /// <summary>True when the vehicle has an electrified adapter (BEV or parallel hybrid).</summary>
    public bool SupportsCharging => Electric != null || Hybrid != null;

    /// <summary>Core charging model of the active electrified adapter (null on diesel).</summary>
    public ChargingModel? ChargingModel => Electric?.ChargingModel ?? Hybrid?.ChargingModel;

    /// <summary>
    /// Creates an independent charging model from the active adapter's profile (depot charging session
    /// timer), or null on diesel.
    /// </summary>
    public ChargingModel? CreateChargingModel() =>
        Electric?.CreateChargingModel() ?? Hybrid?.CreateChargingModel();

    /// <summary>Core battery model of the active electrified adapter (null on diesel).</summary>
    public BatteryModel? Battery => Electric?.Battery ?? Hybrid?.Battery;

    /// <summary>Current HV state of the active electrified adapter (null on diesel).</summary>
    public HighVoltageState? ElectrifiedHvState => Electric?.HvState ?? Hybrid?.HvState;

    /// <summary>Battery energy inside the usable window, kWh (0 on diesel).</summary>
    public float ElectrifiedEnergyKwh => Electric?.EnergyKwh ?? Hybrid?.EnergyKwh ?? 0f;

    /// <summary>Battery SOC inside the usable window, [0,1] (0 on diesel).</summary>
    public float ElectrifiedSoc => Electric?.Soc ?? Hybrid?.Soc ?? 0f;

    /// <summary>Cumulative distance driven by committed electrified steps, m (0 on diesel).</summary>
    public float ElectrifiedDistanceTravelledM =>
        Electric?.DistanceTravelledM ?? Hybrid?.DistanceTravelledM ?? 0f;

    /// <summary>Cumulative battery terminal energy discharged, kWh (0 on diesel).</summary>
    public float TotalConsumedKwh => Electric?.TotalConsumedKwh ?? Hybrid?.TotalConsumedKwh ?? 0f;

    /// <summary>Cumulative regen mechanical work at the motor shaft, kWh (0 on diesel).</summary>
    public float TotalRegenKwh => Electric?.TotalRegenKwh ?? Hybrid?.TotalRegenKwh ?? 0f;

    /// <summary>Cumulative battery terminal energy charged, kWh (0 on diesel).</summary>
    public float TotalChargedKwh => Electric?.TotalChargedKwh ?? Hybrid?.TotalChargedKwh ?? 0f;

    /// <summary>Cumulative auxiliary load energy, kWh (0 on diesel).</summary>
    public float TotalAuxKwh => Electric?.TotalAuxKwh ?? Hybrid?.TotalAuxKwh ?? 0f;

    /// <summary>Cumulative air-compressor energy, kWh (0 on diesel).</summary>
    public float TotalCompressorKwh => Electric?.TotalCompressorKwh ?? Hybrid?.TotalCompressorKwh ?? 0f;

    /// <summary>Seconds the charging plug has been engaged in the current session (0 on diesel).</summary>
    public float ChargingSessionSeconds =>
        Electric?.ChargingSessionSeconds ?? Hybrid?.ChargingSessionSeconds ?? 0f;

    /// <summary>P3 depot hook: suspend the adapter's own charger settlement while a depot controller owns it.</summary>
    public void SetExternalChargingSuppressed(bool suppressed) {
        Electric?.SetExternalChargingSuppressed(suppressed);
        Hybrid?.SetExternalChargingSuppressed(suppressed);
    }

    /// <summary>Debug/test hook: set the core ambient temperature (°C) on the active electrified adapter.</summary>
    public void SetAmbientTemperature(float celsius) {
        Electric?.SetAmbientTemperature(celsius);
        Hybrid?.SetAmbientTemperature(celsius);
    }

    /// <summary>Debug/test hook: clamp and set the electrified battery SOC; returns false on diesel.</summary>
    public bool SetBatterySoc(float soc) {
        if (Electric != null) {
            Electric.SetBatterySoc(soc);
            return true;
        }
        if (Hybrid != null) {
            Hybrid.SetBatterySoc(soc);
            return true;
        }
        return false;
    }

    /// <summary>P3 session persistence: capture the active adapter's electrified session snapshot.</summary>
    public ElectrifiedSessionState? CaptureElectrifiedSession(float simTimeSeconds, bool paused) {
        if (Electric != null) {
            return Electric.CaptureSession(simTimeSeconds, paused);
        }
        if (Hybrid != null) {
            return Hybrid.CaptureSession(simTimeSeconds, paused);
        }
        return null;
    }

    /// <summary>P3 session persistence: restore the active adapter's energy/distance/totals.</summary>
    public bool RestoreElectrifiedSession(ElectrifiedSessionState state) {
        if (state == null) {
            return false;
        }
        if (Electric != null) {
            Electric.RestoreSession(state);
            return true;
        }
        if (Hybrid != null) {
            Hybrid.RestoreSession(state);
            return true;
        }
        return false;
    }

    // ---- Live telemetry (written every physics step; consumed by tests, HUD and gameplay) ----
    /// <summary>Absolute road speed in km/h.</summary>
    public float SpeedKmh { get; private set; }
    /// <summary>Yaw rate around the vehicle's up axis, rad/s (positive = turning left in Godot +Y).</summary>
    public float YawRate { get; private set; }
    /// <summary>Lateral acceleration, m/s² (positive = right).</summary>
    public float LateralAcceleration { get; private set; }
    /// <summary>Longitudinal acceleration, m/s² (positive = forward).</summary>
    public float LongitudinalAcceleration { get; private set; }
    /// <summary>Body roll angle in degrees (positive = leaning toward physical right / -X).</summary>
    public float RollAngleDegrees { get; private set; }
    /// <summary>Body pitch angle in degrees (positive = nose down: -forward.Y is positive when the nose dips).</summary>
    public float PitchAngleDegrees { get; private set; }
    /// <summary>
    /// Pitch torque applied this step by the weight-transfer supplement, Nm (positive = nose down).
    /// Diagnostics only: shows how much of the visible dive/squat comes from
    /// <see cref="ApplyWeightTransferPitch"/> rather than the suspension geometry.
    /// </summary>
    public float PitchTransferTorque { get; private set; }
    /// <summary>Smoothed longitudinal acceleration used by the weight-transfer pitch, m/s² (diagnostics).</summary>
    public float SmoothedLongitudinalAccel => _smoothedLongAccel;
    /// <summary>Number of wheels currently touching the ground.</summary>
    public int GroundedWheelCount => _groundedWheelCount;

    public VehicleCameraProfile CameraProfile { get; set; }

    /// <summary>
    /// Read-only end-of-step notification: raised after <see cref="UpdateTelemetry"/> has published
    /// this step's authoritative state and before the edge-triggered inputs are cleared. Audio (and
    /// future telemetry sinks) capture the same physics step from here. Subscribers must not modify
    /// the vehicle or its inputs.
    /// </summary>
    public event System.Action<VehicleController>? PhysicsStepCompleted;

    /// <summary>
    /// Monotonic physics-step counter, published together with <see cref="PhysicsStepCompleted"/>.
    /// Used by observers to detect skipped/coalesced steps (discontinuity handling).
    /// </summary>
    public ulong PhysicsStepSequence { get; private set; }

    /// <summary>
    /// The vehicle's bound <c>.pma</c> animations (<c>door_open</c> / <c>door_close</c> /
    /// <c>wipers</c>), or null when the SII unit declares none. Gameplay triggers playback through
    /// <see cref="BusDriver.VehicleAnimationSet.Play"/> (or the <c>OpenDoors</c>/<c>CloseDoors</c>/
    /// <c>StartWipers</c> helpers); nothing is wired to input yet.
    /// </summary>
    public VehicleAnimationSet.Result Animations { get; set; }

    private readonly List<VehicleAxle> _axles = new();
    private readonly List<WheelController> _wheels = new();
    private SteeringController _steering;
    private BrakeController _brakes;
    private Powertrain _powertrain;
    private FrictionPreset _defaultFriction;
    private Godot.Collections.Array<Rid> _exclude;
    private float _combinedLoad = 1f;
    private int _groundedWheelCount;
    private float _prevForwardSpeed;
    private float _smoothedLongAccel;
    private Vector3 _prevLinVel;
    /// <summary>
    /// Velocity leaving the previous physics step, i.e. the velocity entering this one. Contact impulses
    /// visible in <see cref="_IntegrateForces"/> are already solved, so the body's live velocity is
    /// post-impact; this cached value is what the impact actually happened at.
    /// </summary>
    private Vector3 _preStepLinearVelocity;

    public override void _Ready() {
        if (Preset == null) {
            GD.PushWarning($"{Name}: no VehiclePreset assigned; vehicle physics disabled.");
            SetPhysicsProcess(false);
            return;
        }

        ConfigureBody();
        _defaultFriction = Preset.DefaultFriction ?? FrictionPreset.Tarmac();
        _exclude = new Godot.Collections.Array<Rid> { GetRid() };

        if (AutoBuild) {
            BuildColliderIfNeeded();
            BuildWheels();
        } else {
            CollectExistingWheels();
        }

        _steering = new SteeringController(Preset);
        _brakes = new BrakeController(Preset);
        InitializePowertrain();

        Doors = new VehicleDoorSystem(this);
        Wipers = new WiperSystem(this);
        Lights = new VehicleLightSystem(this);
        DrivingSystems = new VehicleDrivingSystems(this, Preset, Aids);

        // Debug/interlock-off mode (handy while testing doors or garage manoeuvres): open doors must
        // not block the throttle and the doors may be opened regardless of speed/parking brake.
        if (!DebugNoDoorInterlock
            && (System.Environment.GetEnvironmentVariable("BUSDRIVER_DEBUG_NO_DOOR_INTERLOCK") is { } env
                && (env == "1" || string.Equals(env, "true", System.StringComparison.OrdinalIgnoreCase)))) {
            DebugNoDoorInterlock = true;
        }
        Doors.InterlockDisabled = DebugNoDoorInterlock;
        if (DebugNoDoorInterlock) {
            GD.Print($"{Name}: DEBUG door interlock disabled (open doors do not block driving).");
        }

        if (ReadPlayerInput && InputSource == null) {
            InputSource = new GodotVehicleInputSource();
        }

        foreach (WheelController wheel in _wheels) {
            wheel.Configure(GroundMask, _exclude);
            wheel.SetFrictionPreset(wheel.Preset?.Friction ?? _defaultFriction);
            wheel.SetTireModel(Preset.TireModel);
        }
    }

    /// <summary>
    /// Creates the powertrain for the preset: the battery-electric adapter, the parallel-hybrid adapter
    /// or the legacy diesel chain, depending on the declared profile. The paths are mutually
    /// exclusive. An invalid or unsupported electrified profile is reported and leaves the vehicle
    /// without a powertrain — it is never silently replaced by a diesel one.
    /// </summary>
    private void InitializePowertrain() {
        if (Preset.IsTrailer) {
            return;
        }

        ElectrifiedPowertrainPreset? electrified = Preset.Electrified;
        if (electrified != null) {
            if (!electrified.Validate(out string error)) {
                GD.PushError($"{Name}: invalid electrified profile '{electrified.ProfileId}': {error}. " +
                             "No powertrain is created (refusing a silent diesel fallback).");
                return;
            }

            switch (electrified.Kind) {
                case PowertrainKind.BatteryElectric:
                    CreateElectricPowertrain(electrified);
                    return;

                case PowertrainKind.ParallelHybrid:
                    CreateHybridPowertrain(electrified);
                    return;

                default:
                    GD.PushError($"{Name}: electrified profile '{electrified.ProfileId}' declares " +
                                 $"unsupported kind {electrified.Kind}. No powertrain is created.");
                    return;
            }
        }

        if (Preset.Engine != null) {
            _powertrain = new Powertrain(Preset, _axles, Preset.SourceSiiPath, Preset.SourceUnitName);
        }
    }

    private void CreateElectricPowertrain(ElectrifiedPowertrainPreset electrified) {
        if (Preset.Engine != null) {
            GD.PushError($"{Name}: battery-electric profile must not keep Preset.Engine; clearing it.");
            Preset.Engine = null;
        }
        if (Preset.Transmission != null) {
            GD.PushError($"{Name}: battery-electric profile must not keep Preset.Transmission; clearing it.");
            Preset.Transmission = null;
        }

        Electric = new ElectricPowertrain(Preset, _axles,
            ResolveTransmissionDefinition(PowertrainKind.BatteryElectric));
        Electric.SetPowerRequested(PowertrainPowerRequested);
        Electric.SetChargePlugInserted(ChargingPlugInserted);
        GD.Print($"{Name}: battery-electric powertrain '{electrified.ProfileId}' " +
                 $"(motor {Electric.Definition.Motor.PeakPowerKw:0} kW, " +
                 $"battery {Electric.Definition.Battery.UsableCapacityKwh:0} kWh, " +
                 $"reduction {Electric.Definition.Drivetrain.ReductionRatio:0.###}, " +
                 $"transmission {Electric.TransmissionDescription}).");
    }

    /// <summary>
    /// Resolves the physical transmission definition for an electrified vehicle through the VFS
    /// catalog (<c>config/transmission/catalog.json</c>). Catalog defaults map battery-electric
    /// vehicles to the fixed single-speed drive and parallel-hybrid vehicles to the P2 AMT; an
    /// explicit per-vehicle binding can override that. A missing/unavailable definition is a loud
    /// error and the caller keeps the legacy mechanical path — never a silent diesel swap.
    /// </summary>
    private TransmissionDefinition? ResolveTransmissionDefinition(PowertrainKind kind) {
        TransmissionDefinition? definition = TransmissionCatalogLoader.ResolveForVehicle(kind,
            Preset.SourceSiiPath, Preset.SourceUnitName, out string source);
        if (definition == null) {
            GD.PushError($"{Name}: no physical transmission definition resolved for {kind} " +
                         $"({TransmissionCatalogLoader.LastError}); keeping the legacy mechanical path.");
            return null;
        }
        GD.Print($"{Name}: transmission catalog {kind} -> '{definition.Id}' " +
                 $"({TransmissionKindIds.ToId(definition.Kind)}, source={source})");
        return definition;
    }

    private void CreateHybridPowertrain(ElectrifiedPowertrainPreset electrified) {
        if (Preset.Engine == null) {
            GD.PushError($"{Name}: parallel-hybrid profile '{electrified.ProfileId}' requires " +
                         "Preset.Engine (the combustion engine is the hybrid's second source). " +
                         "No powertrain is created (refusing a silent diesel fallback).");
            return;
        }
        if (electrified is not HybridPowertrainPreset hybridPreset) {
            GD.PushError($"{Name}: parallel-hybrid profile '{electrified.ProfileId}' must be a " +
                         "HybridPowertrainPreset. No powertrain is created.");
            return;
        }

        Hybrid = new HybridPowertrain(Preset, _axles,
            ResolveTransmissionDefinition(PowertrainKind.ParallelHybrid));
        Hybrid.SetPowerRequested(PowertrainPowerRequested);
        Hybrid.SetChargePlugInserted(ChargingPlugInserted);
        GD.Print($"{Name}: parallel-hybrid powertrain '{hybridPreset.ProfileId}' " +
                 $"(engine {(Preset.Engine.MaxTorque > 0f ? Preset.Engine.MaxTorque : 0f):0} Nm, " +
                 $"motor {Hybrid.Definition.Motor.PeakPowerKw:0} kW, " +
                 $"battery {Hybrid.Definition.Battery.UsableCapacityKwh:0} kWh, " +
                 $"C0 {Hybrid.Definition.C0CapacityNm:0} Nm, " +
                 $"{Preset.Transmission?.ForwardGearCount ?? 0}-speed AMT).");
    }

    private void ConfigureBody() {
        Mass = Preset.Mass;
        CollisionLayer = WorldPhysicsLayers.Vehicle;
        // Traffic is a separate layer (16) so AI collision shells never collide with each other through
        // the Vehicle layer (or with the player's own trailer); the player must still see them.
        CollisionMask = WorldPhysicsLayers.Road | WorldPhysicsLayers.Terrain | WorldPhysicsLayers.Trigger
                        | WorldPhysicsLayers.Traffic | WorldPhysicsLayers.StaticProp;
        CenterOfMassMode = CenterOfMassModeEnum.Custom;
        CenterOfMass = Preset.CenterOfMass;
        CanSleep = false;
        ContinuousCd = true;
        // Body contact signals feed route collision scoring (original add_score event 0x0C); the route
        // controller subscribes to BodyEntered and only counts bodies on the Traffic layer.
        ContactMonitor = true;
        MaxContactsReported = 4;
        // Low-friction, non-bouncy chassis shell so scraping a guardrail, curb or traffic shell
        // slides cleanly instead of snagging and flipping the bus (default Jolt friction is 1.0).
        PhysicsMaterialOverride ??= new PhysicsMaterial {
            Friction = 0.1f,
            Bounce = 0f,
        };
        // Damping is a *numerical* stabiliser, not the aero drag model (ApplyAeroDrag handles that).
        // Godot combines the body damp with the project default (0.1), which silently capped heavy
        // vehicles at ~30 km/h and damped yaw. Replace mode keeps only the small values below.
        LinearDampMode = DampMode.Replace;
        AngularDampMode = DampMode.Replace;
        LinearDamp = 0.01f;
        AngularDamp = 0.05f;
    }

    private void BuildColliderIfNeeded() {
        foreach (Node child in GetChildren()) {
            if (child is CollisionShape3D) {
                return;
            }
        }
        if (Preset.BodyColliderExtents.LengthSquared() < 1e-4f) {
            return;
        }
        var shape = new BoxShape3D { Size = Preset.BodyColliderExtents * 2f };
        var cs = new CollisionShape3D {
            Name = "BodyCollider",
            Shape = shape,
            Position = Preset.BodyColliderOffset,
        };
        AddChild(cs);
    }

    private void CollectExistingWheels() {
        // Group WheelControllers found in the tree by matching them to axle presets in order.
        var found = new List<WheelController>();
        CollectWheelsRecursive(this, found);
        for (int i = 0; i + 1 < found.Count; i += 2) {
            AxlePreset ap = i / 2 < Preset.Axles.Count ? Preset.Axles[i / 2] : new AxlePreset();
            RegisterAxle(ap, found[i], found[i + 1]);
        }
    }

    private void CollectWheelsRecursive(Node node, List<WheelController> output) {
        foreach (Node child in node.GetChildren()) {
            if (child is WheelController wc) {
                output.Add(wc);
            }
            CollectWheelsRecursive(child, output);
        }
    }

    private void BuildWheels() {
        foreach (AxlePreset axle in Preset.Axles) {
            WheelPreset wheelPreset = axle.Wheel ?? new WheelPreset();
            float halfTrack = axle.TrackWidth * 0.5f;
            WheelController left = CreateWheel($"{axle.Name}_L", new Vector3(-halfTrack, axle.MountHeight, axle.PositionZ), wheelPreset);
            WheelController right = CreateWheel($"{axle.Name}_R", new Vector3(halfTrack, axle.MountHeight, axle.PositionZ), wheelPreset);
            RegisterAxle(axle, left, right);
        }
    }

    private WheelController CreateWheel(string name, Vector3 localPos, WheelPreset preset) {
        var wheel = new WheelController {
            Name = name,
            Preset = preset,
            Position = localPos,
        };
        AddChild(wheel);

        var visual = new Node3D { Name = "Visual" };
        wheel.AddChild(visual);

        if (WheelVisualScene != null) {
            Node inst = WheelVisualScene.Instantiate();
            visual.AddChild(inst);
        } else {
            visual.AddChild(BuildDefaultWheelMesh(preset));
        }
        wheel.SetVisual(visual);
        wheel.ApplyPreset();
        return wheel;
    }

    private static MeshInstance3D BuildDefaultWheelMesh(WheelPreset preset) {
        var mesh = new CylinderMesh {
            TopRadius = preset.Radius,
            BottomRadius = preset.Radius,
            Height = Mathf.Max(preset.Width, 0.15f),
            RadialSegments = 20,
        };
        var mi = new MeshInstance3D {
            Name = "Mesh",
            Mesh = mesh,
            // Align the cylinder axis (Y) with the wheel axle (X).
            Basis = new Basis(Vector3.Back, Mathf.Pi * 0.5f),
        };
        return mi;
    }

    private void RegisterAxle(AxlePreset preset, WheelController left, WheelController right) {
        var axle = new VehicleAxle(preset, left, right);
        _axles.Add(axle);
        _wheels.Add(left);
        _wheels.Add(right);
    }

    public override void _IntegrateForces(PhysicsDirectBodyState3D state) {
        int contacts = state.GetContactCount();
        if (contacts <= 0) {
            return;
        }
        int frame = (int)Engine.GetPhysicsFrames();
        // Contacts are grouped per collider RID: a manifold can report several points, and the first one
        // may carry zero normal impulse even when a later point carries the real hit. Aggregate the whole
        // manifold before the per-collider throttle is written, otherwise the later points are skipped.
        for (int i = 0; i < contacts; i++) {
            if (state.GetContactColliderObject(i) is not CollisionObject3D collider ||
                (collider.CollisionLayer & WorldPhysicsLayers.Traffic) == 0) {
                continue;
            }
            Rid rid = collider.GetRid();
            if (_lastTrafficContactFrame.TryGetValue(rid, out int lastFrame) && frame - lastFrame < 30) {
                continue;
            }
            // Only process the first occurrence of this RID, aggregating every contact point of the body.
            bool firstPoint = true;
            for (int j = 0; j < i; j++) {
                if (state.GetContactColliderObject(j) is CollisionObject3D earlier && earlier.GetRid() == rid) {
                    firstPoint = false;
                    break;
                }
            }
            if (!firstPoint) {
                continue;
            }

            float maxImpulse = 0f;
            for (int j = i; j < contacts; j++) {
                if (state.GetContactColliderObject(j) is not CollisionObject3D point || point.GetRid() != rid) {
                    continue;
                }
                float impulse = state.GetContactImpulse(j).Length();
                if (impulse > maxImpulse) {
                    maxImpulse = impulse;
                }
            }
            _lastTrafficContactFrame[rid] = frame;

            // Relative velocity at the *pre-impact* state: the player body's measured entry velocity minus
            // the other body's live (already decelerated) velocity. Reporting the maximum manifold impulse
            // keeps the scoring threshold comparable across one- and multi-point contacts.
            Vector3 relativeVelocity = _preStepLinearVelocity;
            if (collider is RigidBody3D other) {
                relativeVelocity -= other.LinearVelocity;
            }
            float preImpactSpeed = relativeVelocity.Length();
            TrafficContactDetected?.Invoke(collider, preImpactSpeed, maxImpulse);
        }
    }

    public override void _PhysicsProcess(double delta) {        float dt = (float)delta;
        if (dt < 1e-6f) {
            return;
        }

        if (ReadPlayerInput) {
            if (ConsoleInputLock.Active) {
                // The debug console owns the keyboard/mouse: do not latch gameplay keys (the
                // console types into a LineEdit, but `Input` would still report its keys).
                ClearDriverInput();
            } else if (InputSource != null) {
                InputSource.Poll(Input, Commands, dt);
            } else {
                ReadInput();
            }
        }

        // Door interlock: the vehicle must not be driven away with the service doors open (or
        // moving). Gameplay/route logic can read Doors.CanDriveAway for the violation event. The
        // debug mode (Doors.InterlockDisabled) deliberately skips this cut.
        if (Doors is { IsOpenOrMoving: true, InterlockDisabled: false }) {
            Input.Throttle = 0f;
        }

        PhysicsDirectSpaceState3D space = GetWorld3D().DirectSpaceState;
        PhysicsDirectBodyState3D bodyState = PhysicsServer3D.BodyGetDirectState(GetRid());
        if (bodyState == null) {
            return;
        }
        Vector3 linVel = bodyState.LinearVelocity;
        // This is the velocity the next physics step starts from. Collision impulses land before the
        // following _IntegrateForces, so keep it for the pre-impact relative-speed report.
        _preStepLinearVelocity = linVel;
        Vector3 angVel = bodyState.AngularVelocity;
        // center_of_mass is an offset from the body origin in global axes — not a world position.
        Vector3 com = bodyState.Transform.Origin + bodyState.Transform.Basis * bodyState.CenterOfMassLocal;

        Vector3 forward = GlobalTransform.Basis.Z.Normalized();
        ForwardSpeed = linVel.Dot(forward);

        _steering.Update(
            Input,
            InputSource?.ProvidesAnalogSteering ?? false,
            ForwardSpeed,
            linVel.Length(),
            _axles,
            dt);

        foreach (WheelController wheel in _wheels) {
            wheel.MotorTorque = 0f;
            wheel.DifferentialTorque = 0f;
        }

        // Documented electrified step order (impl doc §5.1): BeginStep (HV/accessories/temperature +
        // drive/regen proposal) before the brake update, so the compressor availability and the regen
        // proposal are known before the friction brake demand is blended.
        Electric?.BeginStep(this, dt);
        Hybrid?.BeginStep(this, dt);

        // Starter edge: only the diesel chain owns a combustion engine here; the hybrid starts its own
        // engine through C0. The powertrain gates the request (neutral or clutch pedal depressed).
        if (Commands.EngineStart) {
            _powertrain?.RequestEngineStart();
        }

        bool parkingEngaged = (_brakes?.ParkingBrakeEngaged ?? false)
                              || (DrivingSystems?.ParkingBrakeRequested ?? false)
                              || Input.Handbrake > 0.05f;
        _powertrain?.Update(Input.Throttle, Input.Clutch, Input.ShiftUp, Input.ShiftDown,
            ForwardSpeed, dt, parkingEngaged);

        // Air compressor availability: electrified vehicles run an electric compressor only when HV
        // is ready; diesel vehicles run an engine-driven compressor (stops when engine is stalled).
        bool compressorAvailable = Electric?.CompressorRunning
                                   ?? Hybrid?.CompressorRunning
                                   ?? !(_powertrain?.EngineStalled ?? false);
        _brakes.SetCompressorPowerAvailable(compressorAvailable);
        _brakes.Update(Input.Brake, Input.Handbrake, _axles, dt);

        // Replace part of the friction service demand with regen before the driving aids see the wheel
        // torques: ABS then still controls the remaining friction channel and can forbid regen.
        Electric?.BlendServiceBrakes(this, dt);
        Hybrid?.BlendServiceBrakes(this, dt);

        // Phase 1: resolve this step's contact speeds and normal loads for ABS and tyre friction.
        foreach (WheelController wheel in _wheels) {
            wheel.StepSuspension(space, this, linVel, angVel, com, dt);
        }

        int grounded = 0;
        foreach (WheelController wheel in _wheels) {
            if (wheel.IsGrounded) {
                grounded++;
            }
        }
        _groundedWheelCount = grounded;

        // Anti-roll load transfer feeds the driving aids and tyres in this same step.
        foreach (VehicleAxle axle in _axles) {
            axle.ApplyAntiRollBar(this);
        }

        DrivingSystems?.Update(Input, Commands, ForwardSpeed, dt);

        // No drive/regen torque while fully airborne (using current-step ground contact prevents
        // one-frame lag on take-off/landing and forbids free regen from a proposal).
        if (_groundedWheelCount == 0) {
            foreach (WheelController wheel in _wheels) {
                wheel.MotorTorque = 0f;
                wheel.RegenTorque = 0f;
            }
        }

        float load = 0f;
        foreach (WheelController wheel in _wheels) {
            load += wheel.Load;
        }
        _combinedLoad = load > 1f ? load : 1f;

        // Phase 2: contact-patch slip, tyre friction forces, reaction torques and wheel visuals
        // using this step's authoritative combinedLoad.
        foreach (WheelController wheel in _wheels) {
            wheel.StepFriction(this, linVel, Mass, _combinedLoad, dt);
        }

        // Settle the electric / hybrid energy ledger from the work actually executed this step.
        Electric?.CommitStep(this, dt);
        Hybrid?.CommitStep(this, dt);

        PublishTransmissionDisplay();

        ApplyWeightTransferPitch(dt, bodyState);

        ApplyAeroDrag(linVel);

        Doors?.Update(Input, Commands, dt);
        Wipers?.Update(Commands, dt);
        Lights?.Update(Input, Commands, Aids, dt);
        UpdateTelemetry(bodyState, linVel, angVel, forward, dt);

        // End-of-step read-only publish (audio capture). Raised before the input edges are cleared so
        // observers see the final state of the step; subscribers must treat the vehicle as read-only.
        PhysicsStepSequence++;
        PhysicsStepCompleted?.Invoke(this);

        // Consume edge-triggered inputs.
        Input.ShiftUp = false;
        Input.ShiftDown = false;
        Commands.ClearEdges();

        _prevForwardSpeed = ForwardSpeed;
    }

    /// <summary>
    /// Publishes the per-step telemetry used by the dashboard, camera effects and the headless
    /// dynamics tests. Accelerations are derived from the velocity delta, so they include tyre,
    /// brake and aerodynamic effects rather than only the commanded inputs.
    /// </summary>
    private void UpdateTelemetry(
        PhysicsDirectBodyState3D bodyState,
        Vector3 linVel,
        Vector3 angVel,
        Vector3 forward,
        float dt) {
        Vector3 up = GlobalTransform.Basis.Y.Normalized();
        // Local frame convention: +Z forward, +Y up, -X physical RIGHT (forward × up).
        Vector3 right = -GlobalTransform.Basis.X.Normalized();

        SpeedKmh = linVel.Length() * 3.6f;
        YawRate = angVel.Dot(up);

        Vector3 accel = dt > 1e-6f ? (linVel - _prevLinVel) / dt : Vector3.Zero;
        LongitudinalAcceleration = accel.Dot(forward);
        LateralAcceleration = accel.Dot(right);
        _prevLinVel = linVel;

        // Positive roll = right side (-X) dips downward (clockwise about forward +Z).
        RollAngleDegrees = Mathf.RadToDeg(Mathf.Atan2(-right.Y, up.Y));
        PitchAngleDegrees = Mathf.RadToDeg(Mathf.Asin(Mathf.Clamp(-forward.Y, -1f, 1f)));

        // Force feedback for a physical steering wheel (if one is attached).
        if (InputSource is WheelInputSource wheelSource) {
            wheelSource.ForceFeedbackTorque = _steering?.SelfAligningTorque ?? 0f;
        }
    }

    /// <summary>
    /// Publishes the step-end physical transmission mirror for the dashboard/debug HUD. Read-only:
    /// the adapters own the model and its result; the HUD only consumes the snapshot. Legacy paths
    /// clear the entry so the HUD falls back to its previous behaviour.
    /// </summary>
    private void PublishTransmissionDisplay() {
        if (_powertrain?.TransmissionResult is { } planetary
            && _powertrain.TransmissionDefinition is { } planetaryDefinition) {
            TransmissionDisplayState state = TransmissionDisplayState.FromResult(
                planetary, planetaryDefinition);
            TransmissionDisplay.Set(this, state);
            LogTransmissionDisplayOnce(state);
            return;
        }
        if (Electric?.TransmissionResult is { } bev && Electric.TransmissionDefinition is { } bevDefinition) {
            TransmissionDisplayState state = TransmissionDisplayState.FromResult(
                bev, bevDefinition);
            TransmissionDisplay.Set(this, state);
            LogTransmissionDisplayOnce(state);
            return;
        }
        if (Hybrid?.TransmissionResult is { } amt && Hybrid.TransmissionDefinition is { } amtDefinition) {
            TransmissionDisplayState state = TransmissionDisplayState.FromResult(
                amt, amtDefinition);
            TransmissionDisplay.Set(this, state);
            LogTransmissionDisplayOnce(state);
            return;
        }
        TransmissionDisplay.Set(this, null);
    }

    private bool _transmissionDisplayLogged;

    private void LogTransmissionDisplayOnce(TransmissionDisplayState state) {
        if (_transmissionDisplayLogged) {
            return;
        }
        _transmissionDisplayLogged = true;
        GD.Print($"[TransmissionDisplay] {Name}: {state.KindId}/{state.DefinitionId} " +
                 $"gear={state.EngagedGear} driver={state.DriverDirection} " +
                 $"phase={state.Phase} label='{state.GearLabel()}'");
    }

    /// <summary>
    /// Supplement to the suspension load transfer, as a pitch torque from longitudinal acceleration.
    ///
    /// <para><b>Sign.</b> A positive torque about the vehicle's +X axis (physical left) rotates +Z
    /// toward -Y, i.e. nose <b>down</b>. Forward acceleration must therefore produce a NEGATIVE torque
    /// (nose up / squat) and braking a positive one (nose down / dive).</para>
    ///
    /// <para><b>Magnitude.</b> The contact-patch forces already create the physical wheelbase transfer
    /// (≈ m·a·h / L per axle) about the centre of mass; this torque is an <b>additional</b> term that
    /// only exists to exaggerate the visible squat/dive (it also adds real axle load transfer). The
    /// shipped default is <c>PitchTransferGain = 0</c> (physical only): the extra term used to double
    /// the load transfer, which made the nose dive hard right before standstill when the ABS handed
    /// the service brake back. Presets may opt into 0.5 (≈1.5×) or 1.0 (≈2×) deliberately.</para>
    /// </summary>
    private void ApplyWeightTransferPitch(float dt, PhysicsDirectBodyState3D bodyState) {
        PitchTransferTorque = 0f;

        // Keep the smoothed longitudinal acceleration current even when the supplement is disabled:
        // it is published as telemetry (<see cref="SmoothedLongitudinalAccel"/>) and used by the
        // headless brake-stop diagnostics.
        float longAccel = (ForwardSpeed - _prevForwardSpeed) / dt;
        float smooth = 1f - Mathf.Exp(-dt / 0.1f);
        _smoothedLongAccel = Mathf.Lerp(_smoothedLongAccel, longAccel, smooth);

        if (Preset.PitchTransferGain <= 0f || _groundedWheelCount == 0) {
            return;
        }

        float cgHeight = EstimateCgHeightAboveGround(bodyState);
        float pitchTorque = -Mass * _smoothedLongAccel * cgHeight * Preset.PitchTransferGain;

        // Cap to avoid instability on spikes (wheel spin, hitch snaps, etc.).
        float wheelbase = EstimateWheelbase();
        float maxTorque = Mass * wheelbase * 4.5f;
        pitchTorque = Mathf.Clamp(pitchTorque, -maxTorque, maxTorque);
        PitchTransferTorque = pitchTorque;

        Vector3 pitchAxis = GlobalTransform.Basis.X.Normalized();
        ApplyTorque(pitchAxis * pitchTorque);
    }

    private float EstimateCgHeightAboveGround(PhysicsDirectBodyState3D bodyState) {
        Vector3 comLocal = Preset.CenterOfMass;
        float sum = 0f;
        int count = 0;
        foreach (WheelController wheel in _wheels) {
            if (!wheel.IsGrounded) {
                continue;
            }
            Vector3 contactLocal = GlobalTransform.AffineInverse() * wheel.Hit.Point;
            sum += comLocal.Y - contactLocal.Y;
            count++;
        }
        if (count > 0) {
            return Mathf.Max(sum / count, 0.4f);
        }

        float contactY = 0f;
        foreach (VehicleAxle axle in _axles) {
            WheelPreset wp = axle.Preset.Wheel ?? new WheelPreset();
            float travel = Mathf.Max(wp.SuspensionTravel, 1e-3f);
            float springLen = travel * (1f - VehicleSpawnHelper.RestCompression);
            contactY += axle.Preset.MountHeight - wp.Radius - springLen;
        }
        contactY /= Mathf.Max(_axles.Count, 1);
        return Mathf.Max(comLocal.Y - contactY, 0.6f);
    }

    private float EstimateWheelbase() {
        if (_axles.Count < 2) {
            return 3.5f;
        }
        float minZ = float.PositiveInfinity;
        float maxZ = float.NegativeInfinity;
        foreach (VehicleAxle axle in _axles) {
            minZ = Mathf.Min(minZ, axle.Preset.PositionZ);
            maxZ = Mathf.Max(maxZ, axle.Preset.PositionZ);
        }
        return Mathf.Max(maxZ - minZ, 1f);
    }

    private void ApplyAeroDrag(Vector3 linVel) {
        float speed = linVel.Length();
        if (speed < 0.1f || Preset.DragArea <= 0f) {
            return;
        }
        // F = 0.5 * rho * Cd*A * v^2, rho(air) ~ 1.2 kg/m^3.
        Vector3 drag = -linVel.Normalized() * (0.5f * 1.2f * Preset.DragArea * speed * speed);
        ApplyCentralForce(drag);
    }

    private void ReadInput() {
        if (ConsoleInputLock.Active) {
            ClearDriverInput();
            return;
        }
        Input.Throttle = Godot.Input.GetActionStrength("throttle");
        Input.Brake = Godot.Input.GetActionStrength("brake");
        Input.Clutch = Godot.Input.GetActionStrength("clutch");
        Input.Handbrake = Godot.Input.GetActionStrength("handbrake");
        Input.Steer = Godot.Input.GetActionStrength("steer_right") - Godot.Input.GetActionStrength("steer_left");
        Input.SteerLeft = Godot.Input.GetActionStrength("steer_left") > 0.01f;
        Input.SteerRight = Godot.Input.GetActionStrength("steer_right") > 0.01f;
        if (Godot.Input.IsActionJustPressed("gear_up")) {
            Input.ShiftUp = true;
        }
        if (Godot.Input.IsActionJustPressed("gear_down")) {
            Input.ShiftDown = true;
        }
        if (Godot.Input.IsActionJustPressed("rapid_action")) {
            Input.TrailerAttachDetach = true;
        }
    }

    /// <summary>
    /// Console input-lock gate: drops every cached analog input and pending command edge so the
    /// next physics step does not act on keystrokes typed into the debug console.
    /// </summary>
    public void ClearDriverInput() {
        Input.Throttle = 0f;
        Input.Brake = 0f;
        Input.Clutch = 0f;
        Input.Handbrake = 0f;
        Input.Steer = 0f;
        Input.SteerLeft = false;
        Input.SteerRight = false;
        Input.ShiftUp = false;
        Input.ShiftDown = false;
        Input.TrailerAttachDetach = false;
        Commands.ClearEdges();
        Commands.Horn = false;
    }

    /// <summary>
    /// Console <c>unstuck</c> (port extension): lifts the vehicle, zeroes both velocities and levels
    /// roll/pitch while keeping the current heading. Used to recover when the bus spawns inside
    /// geometry or falls through a not-yet-streamed chunk.
    /// </summary>
    public void Unstuck(float lift = 2.5f) {
        GlobalPosition += Vector3.Up * Mathf.Max(lift, 0f);
        LinearVelocity = Vector3.Zero;
        AngularVelocity = Vector3.Zero;
        Rotation = new Vector3(0f, Rotation.Y, 0f);
        Sleeping = false;
        _prevLinVel = Vector3.Zero;
        _preStepLinearVelocity = Vector3.Zero;
        _prevForwardSpeed = 0f;
        _smoothedLongAccel = 0f;
        ForwardSpeed = 0f;
        LongitudinalAcceleration = 0f;
        LateralAcceleration = 0f;
        foreach (WheelController wheel in _wheels) {
            wheel.ResetRuntimeState(0f);
        }
        ClearDriverInput();
    }

    /// <summary>Adds a body RID to the wheel ground-cast exclusion list (e.g. an attached unit).</summary>
    public void AddExclusion(Rid rid) {
        if (_exclude != null && !_exclude.Contains(rid)) {
            _exclude.Add(rid);
        }
    }

    public void RemoveExclusion(Rid rid) {
        _exclude?.Remove(rid);
    }

    /// <summary>Attaches the PMG body model as a visual-only child.</summary>
    public void AttachVisualBody(Node3D bodyModel) {
        bodyModel.Name = "VisualBody";
        AddChild(bodyModel);
    }

    /// <summary>Replaces or creates the chassis box collider from PMC data (Euler angles in radians).</summary>
    public void ApplyBodyCollider(BoxShape3D shape, Vector3 position, Vector3 rotationRadians) {
        CollisionShape3D collider = GetNodeOrNull<CollisionShape3D>("BodyCollider");
        if (collider == null) {
            foreach (Node child in GetChildren()) {
                if (child is CollisionShape3D cs) {
                    collider = cs;
                    break;
                }
            }
        }
        if (collider == null) {
            collider = new CollisionShape3D { Name = "BodyCollider" };
            AddChild(collider);
        }
        collider.Shape = shape;
        collider.Position = position;
        collider.Rotation = rotationRadians;
    }

    /// <summary>
    /// Replaces existing chassis colliders with a multi-box set (e.g. multi-block PMC files).
    /// The first box reuses <c>BodyCollider</c>; additional boxes are created as <c>BodyCollider_1</c>…
    /// </summary>
    public void ApplyBodyColliders(IReadOnlyList<(BoxShape3D Shape, Vector3 Position, Vector3 RotationRadians)> boxes) {
        if (boxes == null || boxes.Count == 0) {
            return;
        }
        // Remove any extra colliders from a previous build while keeping the primary BodyCollider.
        for (int i = GetChildCount() - 1; i >= 0; i--) {
            Node child = GetChild(i);
            if (child is CollisionShape3D && child.Name != "BodyCollider") {
                child.QueueFree();
            }
        }
        ApplyBodyCollider(boxes[0].Shape, boxes[0].Position, boxes[0].RotationRadians);
        for (int i = 1; i < boxes.Count; i++) {
            var extra = new CollisionShape3D {
                Name = $"BodyCollider_{i}",
                Shape = boxes[i].Shape,
                Position = boxes[i].Position,
                Rotation = boxes[i].RotationRadians,
            };
            AddChild(extra);
        }
    }

    /// <summary>Returns wheels in axle order (left then right per axle).</summary>
    public IReadOnlyList<WheelController> GetWheels() => _wheels;

    /// <summary>Updates custom centre of mass on the preset and this rigid body (e.g. after load).</summary>
    public void ApplyCenterOfMass(Vector3 localOffset) {
        if (Preset != null) {
            Preset.CenterOfMass = localOffset;
        }
        CenterOfMassMode = CenterOfMassModeEnum.Custom;
        CenterOfMass = localOffset;
    }

    /// <summary>Sets inertia from one body envelope so collision proxy count and overlap do not change it.</summary>
    internal void ApplyChassisInertia(Aabb chassisBounds) {
        Vector3 size = chassisBounds.Size;
        if (!size.IsFinite() || size.X <= 0f || size.Y <= 0f || size.Z <= 0f) {
            return;
        }

        Vector3 square = size * size;
        Vector3 offset = chassisBounds.GetCenter() - CenterOfMass;
        Vector3 offsetSquare = offset * offset;
        // Diagonal box moments at the envelope center, translated to the configured body CoM.
        Vector3 estimate = Mass * new Vector3(
            (square.Y + square.Z) / 12f + offsetSquare.Y + offsetSquare.Z,
            (square.X + square.Z) / 12f + offsetSquare.X + offsetSquare.Z,
            (square.X + square.Y) / 12f + offsetSquare.X + offsetSquare.Y);
        if (estimate.IsFinite()) {
            Inertia = estimate;
        }
    }
}
