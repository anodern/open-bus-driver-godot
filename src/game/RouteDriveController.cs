using System;
using System.Globalization;
using System.IO;
using BusDriver.Core;
using BusDriver.Core.Game;
using BusDriver.Core.Vehicle.Powertrain;
using BusDriver.Vehicle;
using BusDriver.World;
using Godot;

namespace BusDriver.Game;

/// <summary>
/// Runtime bridge between the engine-independent <see cref="RouteSession"/> and the Godot vehicle.
///
/// <para>Responsibilities of the first vertical slice:</para>
/// <list type="bullet">
///   <item>advance the session clock and the per-segment timetable countdown every physics step;</item>
///   <item>detect stopping at the current target <c>BusStop</c> (radius + heading + standstill) and
///         report it to the session, which applies the original scoring events;</item>
///   <item>open the service doors on arrival, wait the planned dwell time, close them and advance the
///         route stop index;</item>
///   <item>flag every other (not yet served) route stop entered while <c>EnRoute</c> as a wrong stop
///         without advancing the mission;</item>
///   <item>produce the debriefing summary when the last stop has been served.</item>
/// </list>
///
/// <para>The controller never reads game files directly: everything comes from the assembled
/// <see cref="RouteDefinition"/>.</para>
/// </summary>
public partial class RouteDriveController : Node {
    /// <summary>Route being driven (assembled by <see cref="RouteAssembler"/>).</summary>
    public RouteDefinition Route { get; private set; } = null!;

    /// <summary>Player vehicle.</summary>
    public VehicleController Vehicle { get; private set; } = null!;

    /// <summary>Engine-independent mission state (timetable, stops, passengers, score).</summary>
    public RouteSession Session { get; private set; } = null!;

    /// <summary>Debriefing summary, available after the last stop.</summary>
    public RouteDebriefing? Debriefing { get; private set; }

    /// <summary>
    /// Result of the last accepted stop arrival (passengers leaving/boarding/left behind). The route
    /// scene uses it to drive the 6-second stop presentation / passenger-exchange animation without
    /// re-deriving the exchange from the session totals.
    /// </summary>
    public StopArrivalResult? LastArrival { get; private set; }

    /// <summary>Save file written with the mission result (temporary program-directory location), or null.</summary>
    public string? SavePath { get; private set; }

    /// <summary>High-score rank (0-based) the mission result was inserted at, or -1 when not inserted.</summary>
    public int SaveRank { get; private set; } = -1;

    /// <summary>
    /// True after the mission debriefing when the final score can be saved and the player still has
    /// to type a name for the high-score row (the original game asks for it on the result screen).
    /// </summary>
    public bool AwaitingPlayerName { get; private set; }

    /// <summary>Final score waiting for the player-typed name, or -1 when nothing is pending.</summary>
    public int PendingResultScore { get; private set; } = -1;

    /// <summary>
    /// Final mission score (mission_data+0x68: Σbonus − Σpenalty clamped to [−9999, 100000]).
    /// The HUD/result overlays must use this value for the score line, not the 0..1 quality score.
    /// </summary>
    public int FinalScore => Session?.Score.FinalScore ?? 0;

    /// <summary>
    /// Original debriefing total score, observed on the retail result screen (2379 = 1000 passengers
    /// + 970 punctuality + 409 driving − 0 penalties): passengers × 50 + punctuality × 10 +
    /// (Σbonus − Σpenalty). This is the value written to the high-score row and shown on the result
    /// overlay; <see cref="FinalScore"/> stays the running driving-only score.
    /// </summary>
    public int TotalScore => Debriefing?.TotalScore ?? 0;

    /// <summary>Debug/self-test time multiplier applied to every tick (1 = real time).</summary>
    public float DebugTimeScale = 1f;

    /// <summary>
    /// Scales <c>impactSpeed²</c> into the 0x03 hard-impact accumulator. The original call site
    /// multiplies the squared contact magnitude by a global factor that could not be recovered
    /// (parity report §10.7), so 0.01 keeps one 8 m/s hit just above the 0.5 threshold.
    /// </summary>
    const float ImpactEnergyScale = 0.01f;

    /// <summary>Smallest impact speed (m/s) that feeds the accumulator, to ignore rolling contacts.</summary>
    const float ImpactMinimumSpeedMs = 1f;

    [ExportGroup("Stop detection")]
    /// <summary>Horizontal distance (m) below which the bus counts as being at the stop.</summary>
    [Export] public float ArrivalRadius = 12f;

    /// <summary>Maximum heading error (degrees) between the bus and the stop node direction.</summary>
    [Export] public float HeadingToleranceDegrees = 20f;

    /// <summary>Speed (m/s) below which the bus counts as stopped.</summary>
    [Export] public float StoppedSpeedMs = 0.5f;

    /// <summary>How long (s) the bus must stand still inside the stop radius before boarding starts.</summary>
    [Export] public float StoppedSeconds = 0.5f;

    /// <summary>Dwell time used when the route has no timetable (or a stop declares 0 s).</summary>
    [Export] public float FallbackDwellSeconds = 5f;

    float _stoppedTimer;
    float _dwellRemaining = -1f;
    float _wrongStopCooldown;
    int _lastWrongStop = -1;
    bool _closingDoors;
    bool _serviceParkingBrakeOwned;
    VehicleController? _contactVehicle;
    VehicleAudioController? _vehicleAudio;

    // Stop-skip detection ("冲站"): arm once the bus has been on the approach side of the target
    // stop, then score the skip when it is more than ArrivalRadius past the stop on the same lane.
    int _skipArmStop = -1;
    bool _skipArmed;

    /// <summary>
    /// Beacon that follows the prison quest marker (helicopter waypoint, FUN_004e3730). The retail
    /// HUD points at this marker (0x56F980); the sphere keeps the current waypoint visible.
    /// </summary>
    public MeshInstance3D? QuestMarkerVisual => _questMarkerVisual;

    MeshInstance3D? _questMarkerVisual;

    // ---- P3 energy tracking / depot charging / session persistence ------------------------------
    /// <summary>Environment switch for the end-of-route depot charge ("0"/"false" disables it).</summary>
    public const string DepotChargeEnv = "BUSDRIVER_ROUTE_DEPOT_CHARGE";
    /// <summary>Environment override for the depot target SOC (fraction, default 0.90).</summary>
    public const string DepotTargetSocEnv = "BUSDRIVER_ROUTE_CHARGE_TARGET";
    /// <summary>Environment switch for restoring the energy sidecar at route start (default off).</summary>
    public const string EnergyLoadEnv = "BUSDRIVER_ROUTE_ENERGY_LOAD";

    bool _energyTrackingInitialized;
    bool _energyRestored;
    float _energyBaseConsumedKwh;
    float _energyBaseRegenKwh;
    float _energyBaseChargedKwh;
    float _energyBaseAuxKwh;
    float _energyBaseDistanceM;
    float _energyBaseSoc;
    float _energySocNow;

    bool _depotStarted;
    bool _depotFinished;
    bool _depotDisabled;
    DepotChargingController? _depotController;
    float _depotTargetSoc = DepotChargingController.DefaultTargetSoc;
    float _depotStartSoc;
    float _depotChargedKwh;
    string _energySaveError = "";
    bool _energySaved;

    /// <summary>
    /// Sidecar file for the electrified session snapshot: <c>&lt;saveDir&gt;/&lt;mission&gt;.energy.json</c>.
    /// </summary>
    public string EnergySavePath { get; private set; } = "";

    /// <summary>True when the mission vehicle has an electrified adapter (BEV or parallel hybrid).</summary>
    public bool Electrified => Vehicle != null && Vehicle.SupportsCharging;

    /// <summary>True when the energy sidecar was restored at route start.</summary>
    public bool EnergyRestored => _energyRestored;

    /// <summary>True when the energy sidecar was written at least once this mission.</summary>
    public bool EnergySaved => _energySaved;

    /// <summary>Last energy-save error (empty when the last save succeeded).</summary>
    public string EnergySaveError => _energySaveError;

    /// <summary>Battery SOC at the start of the tracked mission window, [0,1].</summary>
    public float EnergyStartSoc => _energyBaseSoc;

    /// <summary>Live battery SOC, [0,1].</summary>
    public float EnergyEndSoc => Electrified ? _energySocNow : 0f;

    /// <summary>Battery terminal energy consumed since the tracked mission window started, kWh.</summary>
    public float EnergyConsumedKwh => Electrified
        ? Mathf.Max(0f, Vehicle.TotalConsumedKwh - _energyBaseConsumedKwh)
        : 0f;

    /// <summary>Regen mechanical work recovered at the motor shaft since the tracked window started, kWh.</summary>
    public float EnergyRegenKwh => Electrified
        ? Mathf.Max(0f, Vehicle.TotalRegenKwh - _energyBaseRegenKwh)
        : 0f;

    /// <summary>Battery terminal energy charged since the tracked window started, kWh.</summary>
    public float EnergyChargedKwh => Electrified
        ? Mathf.Max(0f, Vehicle.TotalChargedKwh - _energyBaseChargedKwh)
        : 0f;

    /// <summary>Auxiliary load energy since the tracked window started, kWh.</summary>
    public float EnergyAuxKwh => Electrified
        ? Mathf.Max(0f, Vehicle.TotalAuxKwh - _energyBaseAuxKwh)
        : 0f;

    /// <summary>Distance driven by the electrified adapter since the tracked window started, km.</summary>
    public float EnergyDistanceKm => Electrified
        ? Mathf.Max(0f, Vehicle.ElectrifiedDistanceTravelledM - _energyBaseDistanceM) / 1000f
        : 0f;

    /// <summary>Average battery-terminal consumption per travelled km, kWh/km (0 without travel).</summary>
    public float EnergyKwhPerKm => EnergyDistanceKm > 1e-5f
        ? EnergyConsumedKwh / EnergyDistanceKm
        : 0f;

    /// <summary>True once the first physics tick captured the mission energy baseline.</summary>
    public bool EnergyTrackingReady => _energyTrackingInitialized;

    /// <summary>Depot charging state machine (null before the end-of-route charge starts).</summary>
    public DepotChargingController? DepotController => _depotController;

    /// <summary>Current depot charging state (Idle when not charging).</summary>
    public DepotChargingState DepotState => _depotController?.State ?? DepotChargingState.Idle;

    /// <summary>True while the end-of-route depot charge is in progress (plug inserted, not yet complete).</summary>
    public bool DepotChargingActive => _depotStarted && !_depotFinished;

    /// <summary>True once the end-of-route depot charge finished (or was disabled).</summary>
    public bool DepotChargingDone => _depotFinished;

    /// <summary>True when depot charging was disabled by <see cref="DepotChargeEnv"/>.</summary>
    public bool DepotChargeDisabled => _depotDisabled;

    /// <summary>Configured depot target SOC, [0,1].</summary>
    public float DepotTargetSoc => _depotTargetSoc;

    /// <summary>SOC when the depot charge started, [0,1].</summary>
    public float DepotStartSoc => _depotStartSoc;

    /// <summary>Energy accepted during the depot charge, kWh.</summary>
    public float DepotChargedKwh => _depotChargedKwh;

    /// <summary>True while the charging plug is inserted (drive is inhibited by the adapters).</summary>
    public bool ChargingPlugInserted => Vehicle != null && Vehicle.ChargingPlugInserted;

    /// <summary>Horizontal distance to the next route stop (metres), or -1 when finished.</summary>
    public float DistanceToNextStop { get; private set; } = -1f;

    /// <summary>Live absolute heading error (degrees) between the bus +Z and the stop approach direction.</summary>
    public float StopAngleDegrees { get; private set; }

    /// <summary>Signed heading error (degrees): positive = the approach direction is to the bus's right.</summary>
    public float StopAngleSignedDegrees { get; private set; }

    /// <summary>True while the heading error is within <see cref="HeadingToleranceDegrees"/>.</summary>
    public bool StopAligned { get; private set; }

    /// <summary>True while the bus speed is within <see cref="StoppedSpeedMs"/>.</summary>
    public bool StopStopped { get; private set; }

    /// <summary>Seconds the bus has held the docking conditions (inside radius, aligned, stopped).</summary>
    public float StopHoldSeconds => _stoppedTimer;

    /// <summary>True when every docking condition holds; the player then opens the doors to serve the stop.</summary>
    public bool DockingReady { get; private set; }

    /// <summary>True while a service door is open or moving.</summary>
    public bool ServiceDoorsOpen => Vehicle != null && Vehicle.Doors.IsOpenOrMoving;

    /// <summary>Last user-facing hint/message (wrong stop, boarding, departure ...).</summary>
    public string LastMessage { get; private set; } = "";

    /// <summary>True while the bus stands at a stop and the dwell/boarding timer runs.</summary>
    public bool Dwelling => Session.Phase == RouteSessionPhase.AtStop;

    /// <summary>Remaining dwell time at the current stop (seconds), or -1 when not dwelling.</summary>
    public float DwellRemainingSeconds => _dwellRemaining;

    public bool Finished => Session.Phase == RouteSessionPhase.Finished;

    /// <summary>Creates the session and starts the mission.</summary>
    public void Configure(RouteDefinition route, VehicleController vehicle) {
        Route = route ?? throw new ArgumentNullException(nameof(route));
        Vehicle = vehicle ?? throw new ArgumentNullException(nameof(vehicle));
        AttachVehicleContactScoring();
        Session = new RouteSession(route);
        Session.Start();
        EnergySavePath = ResolveEnergySavePath(route.MissionId);
        ResetEnergyTracking();
        LastMessage = $"Mission '{route.MissionId}' started: {route.StopCount} stops, " +
                      $"next stop #{Session.NextStopIndex} ({StopLabel(Session.NextStopIndex)})";
        GD.Print($"RouteDriveController: {LastMessage}");
        TryLoadEnergySessionOnStart();
    }

    /// <summary>
    /// Debug-only (console <c>vehicle &lt;name&gt;</c>): swaps the driven vehicle without touching the
    /// route session, score, timetable or stop progress. The caller is responsible for moving the new
    /// vehicle to the old pose, updating cameras/HUD and freeing the old body.
    ///
    /// <para>Do not use this in normal gameplay: passenger capacity and the session were built from
    /// the mission vehicle, so a different SII can make boarding counts inconsistent.</para>
    /// </summary>
    public void SetVehicleForDebug(VehicleController vehicle) {
        Vehicle = vehicle ?? throw new ArgumentNullException(nameof(vehicle));
        AttachVehicleContactScoring();
    }

    /// <summary>
    /// Subscribes the driven vehicle's contact events to collision scoring (original 0x0C). The body's
    /// <see cref="VehicleController._IntegrateForces"/> reports the pre-impact relative speed and the real
    /// contact impulse; <c>BodyEntered</c> is kept only for static/road impact scoring, because a fully
    /// inelastic head-on collision leaves both bodies at the same post-contact velocity (Δv ≈ 0).
    /// </summary>
    void AttachVehicleContactScoring() {
        if (_contactVehicle != null && GodotObject.IsInstanceValid(_contactVehicle)) {
            _contactVehicle.BodyEntered -= OnVehicleBodyEntered;
            _contactVehicle.TrafficContactDetected -= OnVehicleTrafficContact;
        }
        _contactVehicle = Vehicle;
        _contactVehicle.BodyEntered += OnVehicleBodyEntered;
        _contactVehicle.TrafficContactDetected += OnVehicleTrafficContact;
        _vehicleAudio = VehicleAudioController.Find(Vehicle);
    }

    void OnVehicleTrafficContact(Node body, float preImpactRelativeSpeed, float impulse) {
        if (Session == null || Vehicle == null) {
            return;
        }
        float effectiveSpeed = Mathf.Max(preImpactRelativeSpeed, impulse / Mathf.Max(1f, Vehicle.Mass));
        if (Session.ReportCollision(effectiveSpeed)) {
            LastMessage = $"Collision with traffic: -100 ({effectiveSpeed:0.0} m/s)";
            GD.Print($"RouteDriveController: collision, score {Session.Score.FinalScore} " +
                     $"(preImpact={preImpactRelativeSpeed:0.0} m/s impulse={impulse:0.0} N*s)");
        }
    }

    void OnVehicleBodyEntered(Node body) {
        if (Session == null || Vehicle == null) {
            return;
        }

        if (body is RigidBody3D rigid && (rigid.CollisionLayer & WorldPhysicsLayers.Traffic) != 0) {
            // Traffic collisions are scored from _IntegrateForces (pre-impact speed + impulse); never
            // score them again from the post-contact velocity here.
            return;
        }

        if (body is not StaticBody3D && body is not RigidBody3D) {
            return;
        }

        // Hard-impact accumulator (original event 0x03): the retail contact solver feeds squared
        // contact magnitudes into a damage accumulator and scores -40 once it passes 0.5.
        float impactSpeed = Vehicle.LinearVelocity.Length();
        if (impactSpeed < ImpactMinimumSpeedMs) {
            return;
        }
        if (Session.ReportImpact(impactSpeed * impactSpeed * ImpactEnergyScale)) {
            LastMessage = $"Hard impact: -40 ({impactSpeed:0.0} m/s)";
            GD.Print($"RouteDriveController: hard impact, score {Session.Score.FinalScore}");
        }
    }

    /// <summary>
    /// Passenger-comfort channel: feeds the body's measured longitudinal/lateral acceleration (and
    /// the grounded state) to <see cref="RouteSession.TickRideComfort"/>. Crossing the intensive-braking
    /// threshold scores the original 0x0C event (-100), exactly like the collision path; the session
    /// shares the 0x0C 5 s lock so the two sources cannot double-score.
    /// </summary>
    void UpdateRideComfort(float dt) {
        if (Vehicle == null) {
            return;
        }

        bool grounded = Vehicle.GroundedWheelCount > 0;
        bool scored = Session.TickRideComfort(
            dt,
            Vehicle.LongitudinalAcceleration,
            Vehicle.LateralAcceleration,
            Vehicle.ForwardSpeed,
            grounded);
        if (!scored) {
            return;
        }

        RideComfortSample sample = Session.LatestComfort;
        float brakingG = -sample.LongitudinalG;
        LastMessage = $"急刹车（{brakingG:0.00} g，jerk {sample.JerkMs3:0.0} m/s³）：驾驶罚分 -100";
        GD.Print($"RouteDriveController: intensive braking {brakingG:0.00} g " +
                 $"(jerk {sample.JerkMs3:0.0} m/s³), score {Session.Score.FinalScore}");
    }

    public override void _ExitTree() {
        if (_contactVehicle != null && GodotObject.IsInstanceValid(_contactVehicle)) {
            _contactVehicle.BodyEntered -= OnVehicleBodyEntered;
            _contactVehicle.TrafficContactDetected -= OnVehicleTrafficContact;
        }
        _contactVehicle = null;
        _vehicleAudio = null;
    }

    public override void _PhysicsProcess(double delta) {
        if (Session == null) {
            return;
        }

        float dt = (float)delta * Mathf.Max(DebugTimeScale, 0.001f);
        TrackEnergy();
        float speed = Mathf.Abs(Vehicle.ForwardSpeed);
        Session.Tick(dt, speed);
        UpdateRideComfort(dt);

        if (_wrongStopCooldown > 0f) {
            _wrongStopCooldown = Mathf.Max(0f, _wrongStopCooldown - dt);
        }

        switch (Session.Phase) {
            case RouteSessionPhase.EnRoute:
                UpdateApproach(dt, speed);
                break;
            case RouteSessionPhase.AtStop:
                HoldServiceParkingBrake();
                UpdateStopDwell(dt);
                break;
            case RouteSessionPhase.Finished:
                if (Debriefing == null) {
                    CompleteMission();
                }
                UpdateDepotCharging(dt);
                break;
        }

        UpdatePrisonQuestMarkerVisual();
    }

    /// <summary>
    /// The retail prison tick advances a quest marker along the quest polyline (FUN_004e3730) and
    /// the HUD points at it (0x56F980). The marker is not a scoring object; this beacon exists so
    /// the chase waypoint stays visible while the off-route rule (0x0A) is validated.
    /// </summary>
    void UpdatePrisonQuestMarkerVisual() {
        if (Session == null || Route.ControllerKind != MissionControllerKind.Prison ||
            !Session.PrisonQuestMarkerInitialized || !IsInsideTree()) {
            if (_questMarkerVisual != null) {
                _questMarkerVisual.Visible = false;
            }
            return;
        }

        if (_questMarkerVisual == null) {
            var material = new StandardMaterial3D {
                AlbedoColor = new Color(1f, 0.55f, 0.1f),
                EmissionEnabled = true,
                Emission = new Color(1f, 0.5f, 0f),
                EmissionEnergyMultiplier = 1.5f,
                ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            };
            _questMarkerVisual = new MeshInstance3D {
                Name = "PrisonQuestMarker",
                Mesh = new SphereMesh { Radius = 1.5f, Height = 3f, Material = material },
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            };
            AddChild(_questMarkerVisual);
        }

        _questMarkerVisual.Visible = true;
        _questMarkerVisual.GlobalPosition = ToGodot(Session.PrisonQuestMarkerPosition);
    }

    void UpdateApproach(float dt, float speed) {
        int target = Session.NextStopIndex;
        if (target < 0 || target >= Route.StopCount) {
            DistanceToNextStop = -1f;
            return;
        }

        RouteStopDefinition stop = Route.Stops[target];
        Vector3 targetPosition = ToGodot(stop.Position);
        Vector3 position = Vehicle.GlobalPosition;
        DistanceToNextStop = new Vector2(position.X - targetPosition.X, position.Z - targetPosition.Z).Length();
        UpdateDockingMetrics(stop);

        // The retail prison controller is not a bus-line stop service: its mission data is a time
        // table of checkpoints to drive through (recon FUN_004e27f0, ctrl+0x4C/0x50) and the same
        // add_score(0x06) call fires on arrival, with no docking, doors or dwell.
        if (Route.ControllerKind == MissionControllerKind.Prison) {
            UpdatePrisonCheckpoint(stop, target, dt);
            return;
        }

        // 冲站 (project-defined trigger): the retail 0x01 emitter sits in the normal stop-service
        // path, so driving past the target stop without serving it scores that stop's waiting
        // passengers with the same per-stop rule and advances to the next stop (the +100 arrival
        // reward is forfeited). Retail skip behaviour is not evidenced; see RouteSession.
        Vector3 skipForward = ToGodot(stop.ApproachForward);
        skipForward.Y = 0f;
        if (skipForward.LengthSquared() > 1e-6f) {
            skipForward = skipForward.Normalized();
            Vector3 offset = position - targetPosition;
            offset.Y = 0f;
            float along = offset.Dot(skipForward);
            float lateral = (offset - skipForward * along).Length();

            if (_skipArmStop != target) {
                _skipArmStop = target;
                _skipArmed = false;
            }
            if (!_skipArmed && along < 0f && along > -60f && lateral <= ArrivalRadius * 2.5f) {
                _skipArmed = true;
            }
            if (_skipArmed && along > ArrivalRadius && lateral <= ArrivalRadius * 1.5f) {
                int points = Session.ReportStopSkipped(target);
                LastMessage = points != 0
                    ? $"Drove past stop #{stop.Order} without serving it: {points} ({StopLabel(target)})"
                    : $"Drove past stop #{stop.Order} without serving it ({StopLabel(target)})";
                GD.Print($"RouteDriveController: {LastMessage} (next stop {Session.NextStopIndex})");
                if (points != 0) {
                    _vehicleAudio?.PlayBonus(false);
                }
                _skipArmed = false;
                _skipArmStop = -1;
                _stoppedTimer = 0f;
                DockingReady = false;
                return;
            }
        }

        // A not-yet-served stop other than the target is a wrong stop: report it (the session refuses
        // it and raises WrongStop) but never advance the mission or award points.
        if (_wrongStopCooldown <= 0f) {
            for (int i = target + 1; i < Route.StopCount; i++) {
                Vector3 other = ToGodot(Route.Stops[i].Position);
                float otherDistance = new Vector2(position.X - other.X, position.Z - other.Z).Length();
                if (otherDistance > ArrivalRadius) {
                    continue;
                }

                _lastWrongStop = i;
                _wrongStopCooldown = 5f;
                StopArrivalResult wrong = Session.ArriveAtStop(i);
                LastMessage = wrong.RejectReason;
                break;
            }
        }

        if (DistanceToNextStop > ArrivalRadius) {
            _stoppedTimer = 0f;
            DockingReady = false;
            return;
        }

        StopStopped = speed <= StoppedSpeedMs;
        if (!StopStopped) {
            _stoppedTimer = 0f;
            DockingReady = false;
            LastMessage = "Stop inside the stop zone to open the doors";
            return;
        }

        if (!StopAligned) {
            _stoppedTimer = 0f;
            DockingReady = false;
            string side = StopAngleSignedDegrees >= 0f ? "right" : "left";
            LastMessage = $"Align the bus with the road: {StopAngleDegrees:0.0}° {side} (max {HeadingToleranceDegrees:0}°)";
            return;
        }

        _stoppedTimer += dt;
        if (_stoppedTimer < StoppedSeconds) {
            DockingReady = false;
            return;
        }

        // Docking conditions are met. The original game opens the doors as part of the stop service;
        // here the player confirms the stop by opening the doors (door_toggle), then boarding/dwell runs.
        DockingReady = true;
        if (!Vehicle.Doors.IsOpenOrMoving) {
            LastMessage = Vehicle.Doors.CanOpen
                ? $"Parked at stop #{stop.Order} ({StopLabel(target)}) - open doors to serve"
                : $"Parked at stop #{stop.Order} ({StopLabel(target)}) - engage parking brake, then open doors";
            return;
        }

        StopArrivalResult arrival = Session.ArriveAtStop(target);
        if (!arrival.Accepted) {
            _stoppedTimer = 0f;
            DockingReady = false;
            LastMessage = arrival.RejectReason;
            return;
        }
        LastArrival = arrival;

        // Original body sound slots: current-stop announcement + boarding reaction / score jingle.
        _vehicleAudio?.PlayCurrentStop();
        if (arrival.PassengersBoarding > 0) {
            _vehicleAudio?.PlayPassengerEnter();
            _vehicleAudio?.PlayMoney();
        }
        if (arrival.PassengersLeftBehind > 0) {
            _vehicleAudio?.PlayBonus(false);
        }

        // Original 0x15: precision reward for stopping close to the marker and aligned with the
        // approach direction (decompiled FUN_004e2150: lateral 0.25→0.5 m, longitudinal 1.0→2.5 m,
        // heading 11→23°, each term up to 20 points). The retail controller emits it during the
        // approach; this port scores it once at the accepted arrival (project-defined trigger).
        if (Route.ControllerKind == MissionControllerKind.BusLane) {
            Vector3 stopPosition = ToGodot(stop.Position);
            Vector3 approachForward = ToGodot(stop.ApproachForward);
            if (approachForward.LengthSquared() > 1e-6f) {
                approachForward = approachForward.Normalized();
                Vector3 approachRight = approachForward.Cross(Vector3.Up).Normalized();
                Vector3 delta = position - stopPosition;
                int precision = Session.ReportStopPrecision(
                    delta.Dot(approachRight),
                    delta.Dot(approachForward),
                    StopAngleDegrees);
                if (precision > 0) {
                    LastMessage = $"Stop precision bonus: +{precision}";
                    GD.Print($"RouteDriveController: stop precision at stop #{stop.Order} +{precision}");
                    _vehicleAudio?.PlayBonus(true);
                }
            }
        }

        // The doors are already open (player action). Keep the parking brake applied for the whole
        // service (stop camera / boarding / door closing) and wait the planned dwell time, then close
        // the doors with their animation and advance the route.
        _dwellRemaining = stop.PlannedDwellSeconds > 0 ? stop.PlannedDwellSeconds : FallbackDwellSeconds;
        if (!Route.TimetableAvailable) {
            _dwellRemaining = FallbackDwellSeconds;
        }

        _closingDoors = false;
        HoldServiceParkingBrake();
        _stoppedTimer = 0f;
        DockingReady = false;
        LastMessage = $"Boarding at stop #{stop.Order} ({StopLabel(target)}): " +
                      $"{arrival.PassengersLeaving} leaving, {arrival.PassengersBoarding} boarding, " +
                      $"{arrival.PassengersOnBoard}/{Session.PassengerCapacity} on board";
        GD.Print($"RouteDriveController: {LastMessage}");
    }

    /// <summary>
    /// Clears the next prison checkpoint on arrival. The retail prison controller drives through a
    /// checkpoint list (recon FUN_004e27f0) and awards the checkpoint with the same add_score(0x06)
    /// call as a bus-line stop; serving happens immediately, without docking, doors or dwell.
    /// </summary>
    void UpdatePrisonCheckpoint(RouteStopDefinition stop, int target, float deltaSeconds) {
        // Prison off-route penalty (0x0A): the original prison tick FUN_004e3e00 → FUN_004e35d0
        // measures the player against the current waypoint and scores -10 every 10 s while farther
        // than 200 m. The next checkpoint is used as the waypoint proxy here.
        if (Session == null) {
            return;
        }

        // The original prison tick advances a quest marker (helicopter waypoint, FUN_004e3730) and
        // measures 0x0A against it; when the route has no quest data fall back to the checkpoint
        // distance so the penalty still works (project-defined proxy).
        Vec3 playerPosition = ToVec(Vehicle.GlobalPosition);
        Session.TickPrisonQuestPath(deltaSeconds, playerPosition);
        float waypointDistance = Session.PrisonQuestMarkerInitialized
            ? Session.DistanceToPrisonQuestMarker(playerPosition)
            : DistanceToNextStop;
        if (Session.TickPrisonOffRoute(deltaSeconds, waypointDistance)) {
            LastMessage = "Off route: -10";
            GD.Print($"RouteDriveController: {LastMessage}");
        }

        if (DistanceToNextStop > ArrivalRadius) {
            LastMessage = $"Checkpoint #{stop.Order} ({StopLabel(target)}): {DistanceToNextStop:0} m";
            return;
        }

        StopArrivalResult arrival = Session.ArriveAtStop(target);
        if (!arrival.Accepted) {
            LastMessage = arrival.RejectReason;
            return;
        }
        LastArrival = arrival;

        LastMessage = $"Checkpoint #{stop.Order} cleared ({StopLabel(target)})";
        GD.Print($"RouteDriveController: {LastMessage}");
        Session.CompleteStop();
    }

    /// <summary>
    /// Live docking metrics. The reference heading is the leg direction into the stop
    /// (<see cref="RouteStopDefinition.ApproachForward"/>), never the MBD node direction (that one
    /// points at the platform/roadside, so aligning to it parks the bus across the road).
    /// </summary>
    void UpdateDockingMetrics(RouteStopDefinition stop) {
        Vector3 forward = Vehicle.GlobalTransform.Basis.Z;
        forward.Y = 0f;
        Vector3 approach = ToGodot(stop.ApproachForward);
        approach.Y = 0f;
        if (forward.LengthSquared() < 0.0001f || approach.LengthSquared() < 0.0001f) {
            StopAngleDegrees = 0f;
            StopAngleSignedDegrees = 0f;
            StopAligned = true;
            return;
        }

        forward = forward.Normalized();
        approach = approach.Normalized();
        float dot = Mathf.Clamp(forward.Dot(approach), -1f, 1f);
        float angle = Mathf.RadToDeg(Mathf.Acos(dot));
        float crossY = forward.Z * approach.X - forward.X * approach.Z;
        StopAngleDegrees = angle;
        StopAngleSignedDegrees = crossY >= 0f ? angle : -angle;
        StopAligned = angle <= HeadingToleranceDegrees;
    }

    /// <summary>
    /// Keeps the spring parking brake applied for the whole stop service (stop camera, boarding and
    /// door closing). Forcing the request also covers players who only hold the handbrake key to open
    /// the doors: during the stop camera the bus must stay parked.
    /// </summary>
    void HoldServiceParkingBrake() {
        if (!_serviceParkingBrakeOwned && !Vehicle.Aids.ParkingBrakeEngaged) {
            _serviceParkingBrakeOwned = true;
        }
        Vehicle.SetParkingBrakeRequested(true);
    }

    /// <summary>Releases the parking brake after the service only when the service itself engaged it.</summary>
    void ReleaseServiceParkingBrake() {
        if (!_serviceParkingBrakeOwned) {
            return;
        }
        _serviceParkingBrakeOwned = false;
        Vehicle.SetParkingBrakeRequested(false);
    }

    void UpdateStopDwell(float dt) {
        if (_dwellRemaining > 0f) {
            _dwellRemaining -= dt;
            if (_dwellRemaining > 0f) {
                return;
            }

            _dwellRemaining = 0f;

            // Service ends: play the real door-closing animation instead of snapping the doors shut.
            if (Vehicle.Doors.IsOpenOrMoving) {
                _closingDoors = Vehicle.Doors.TryClose();
                if (_closingDoors) {
                    LastMessage = $"Closing doors at stop #{Session.NextStopIndex}";
                    GD.Print($"RouteDriveController: {LastMessage} " +
                             $"(frame {Engine.GetPhysicsFrames()}, duration {Vehicle.Doors.DurationSeconds:0.00} s)");
                }
                return;
            }
        }

        // Hold the stop camera and the parking brake until the doors have finished closing.
        if (Vehicle.Doors.IsOpenOrMoving) {
            if (!_closingDoors) {
                _closingDoors = Vehicle.Doors.TryClose();
            }
            return;
        }

        // Departure: the doors are closed, release the service brake (unless the mission ended here,
        // where the bus stays parked) and advance the timetable / stop index.
        _closingDoors = false;
        _dwellRemaining = -1f;
        Session.CompleteStop();
        if (Session.Phase != RouteSessionPhase.Finished) {
            ReleaseServiceParkingBrake();
            _vehicleAudio?.PlayNextStop();
        }
        LastMessage = Session.Phase == RouteSessionPhase.Finished
            ? "All stops served - mission finished"
            : $"Departing stop #{Session.NextStopIndex - 1}; next stop #{Session.NextStopIndex} " +
              $"({StopLabel(Session.NextStopIndex)})";
        GD.Print($"RouteDriveController: {LastMessage}");
    }

    void CompleteMission() {
        Debriefing = Session.GetDebriefing();
        GD.Print($"RouteDriveController: mission '{Debriefing.MissionId}' finished");
        foreach (string line in Debriefing.Lines) {
            GD.Print($"  {line}");
        }
        ApplyEnergySummaryToDebriefing(Debriefing);
        // Write the energy sidecar at mission finish (the depot-complete path overwrites it with the
        // post-charge state). This also covers missions with depot charging disabled.
        SaveEnergySession();

        // The original game asks the player to type a name for the new high-score row on the
        // mission-result screen (empty input becomes "NoName"). Do not save yet: the HUD shows the
        // name prompt and calls SubmitPlayerName() once the player confirms. The result is written
        // exactly once, with the observed debriefing total (passengers×50 + punctuality×10 +
        // Σbonus − Σpenalty; the retail high-score rows 2420/2379 are such totals).
        int finalScore = Debriefing.TotalScore;
        PendingResultScore = finalScore;
        if (finalScore > 0) {
            AwaitingPlayerName = true;
            LastMessage = "Mission finished - type your name and press Enter to save the result";
            GD.Print($"RouteDriveController: awaiting player name for the high-score row (score {finalScore})");
        } else {
            PendingResultScore = -1;
            LastMessage = $"Mission finished - score {finalScore} is not recorded (original rule: only positive scores are saved)";
            GD.Print($"RouteDriveController: mission result not saved (score {finalScore} <= 0)");
        }
    }

    // =============================================================================================
    // P3 energy tracking, depot charging and session persistence
    // =============================================================================================

    /// <summary>Captures the mission energy baseline on the first physics tick (after any restore).</summary>
    void TrackEnergy() {
        if (Vehicle == null) {
            return;
        }
        if (!_energyTrackingInitialized) {
            _energyBaseConsumedKwh = Vehicle.TotalConsumedKwh;
            _energyBaseRegenKwh = Vehicle.TotalRegenKwh;
            _energyBaseChargedKwh = Vehicle.TotalChargedKwh;
            _energyBaseAuxKwh = Vehicle.TotalAuxKwh;
            _energyBaseDistanceM = Vehicle.ElectrifiedDistanceTravelledM;
            _energyBaseSoc = Vehicle.ElectrifiedSoc;
            _energySocNow = _energyBaseSoc;
            _energyTrackingInitialized = true;
            if (Electrified) {
                GD.Print($"RouteDriveController: energy tracking started (SOC {_energyBaseSoc:F4}, " +
                         $"odometer {_energyBaseDistanceM:F0} m, consumed {_energyBaseConsumedKwh:F3} kWh).");
            }
            return;
        }
        if (Electrified) {
            _energySocNow = Vehicle.ElectrifiedSoc;
        }
    }

    /// <summary>Clears the tracked window and depot state (route start / session restore).</summary>
    public void ResetEnergyTracking() {
        _energyTrackingInitialized = false;
        _energyRestored = false;
        _energyBaseConsumedKwh = 0f;
        _energyBaseRegenKwh = 0f;
        _energyBaseChargedKwh = 0f;
        _energyBaseAuxKwh = 0f;
        _energyBaseDistanceM = 0f;
        _energyBaseSoc = 0f;
        _energySocNow = 0f;
        _depotStarted = false;
        _depotFinished = false;
        _depotDisabled = false;
        _depotController = null;
        _depotTargetSoc = DepotChargingController.DefaultTargetSoc;
        _depotStartSoc = 0f;
        _depotChargedKwh = 0f;
        _energySaved = false;
        _energySaveError = "";
    }

    /// <summary>Fills the debriefing energy fields and appends the human-readable energy lines.</summary>
    void ApplyEnergySummaryToDebriefing(RouteDebriefing debriefing) {
        debriefing.Electrified = Electrified;
        debriefing.EnergyRestored = _energyRestored;
        if (!Electrified) {
            AppendDebriefingLine(debriefing, "Energy: diesel powertrain (no battery ledger)");
            return;
        }

        debriefing.EnergyStartSoc = EnergyStartSoc;
        debriefing.EnergyEndSoc = EnergyEndSoc;
        debriefing.EnergyConsumedKwh = EnergyConsumedKwh;
        debriefing.EnergyRegenKwh = EnergyRegenKwh;
        debriefing.EnergyChargedKwh = EnergyChargedKwh;
        debriefing.EnergyAuxKwh = EnergyAuxKwh;
        debriefing.EnergyDistanceKm = EnergyDistanceKm;
        debriefing.EnergyKwhPerKm = EnergyKwhPerKm;

        AppendDebriefingLine(debriefing,
            $"Energy: {EnergyConsumedKwh:0.000} kWh consumed, {EnergyRegenKwh:0.000} kWh regen, " +
            $"{EnergyChargedKwh:0.000} kWh charged");
        AppendDebriefingLine(debriefing,
            $"SOC {EnergyStartSoc:P1} -> {EnergyEndSoc:P1} over {EnergyDistanceKm:0.000} km " +
            $"({EnergyKwhPerKm:0.000} kWh/km)");
        GD.Print($"RouteDriveController: energy {EnergyConsumedKwh:0.000} kWh consumed, " +
                 $"{EnergyRegenKwh:0.000} kWh regen, {EnergyChargedKwh:0.000} kWh charged, " +
                 $"{EnergyDistanceKm:0.000} km, SOC {EnergyStartSoc:P1} -> {EnergyEndSoc:P1}");
    }

    static void AppendDebriefingLine(RouteDebriefing debriefing, string line) {
        string[] lines = new string[debriefing.Lines.Length + 1];
        Array.Copy(debriefing.Lines, lines, debriefing.Lines.Length);
        lines[^1] = line;
        debriefing.Lines = lines;
    }

    /// <summary>Final route stop zone test (horizontal distance, same radius as docking).</summary>
    bool AtFinalStopZone() {
        if (Route == null || Vehicle == null || Route.StopCount == 0) {
            return false;
        }
        RouteStopDefinition last = Route.Stops[Route.StopCount - 1];
        Vector3 target = ToGodot(last.Position);
        Vector3 position = Vehicle.GlobalPosition;
        float distance = new Vector2(position.X - target.X, position.Z - target.Z).Length();
        return distance <= Mathf.Max(ArrivalRadius, 1f);
    }

    /// <summary>
    /// End-of-route depot charge: parks (stopped + parking brake + final stop zone), plugs in, drives the
    /// core <see cref="DepotChargingController"/> to the target SOC while the adapter settles energy, then
    /// unplugs and writes the session sidecar. Disabled with <c>BUSDRIVER_ROUTE_DEPOT_CHARGE=0</c>.
    /// </summary>
    void UpdateDepotCharging(float dt) {
        if (_depotFinished) {
            return;
        }

        // The retail prison controller drives through checkpoints and has no depot/charging cycle of its
        // own; its end-of-route evidence is the checkpoint count and the debriefing total, not depot energy.
        if (Route.ControllerKind == MissionControllerKind.Prison) {
            _depotFinished = true;
            GD.Print("RouteDriveController: depot charging skipped (prison controller has no depot cycle)");
            return;
        }

        if (!Electrified) {
            _depotFinished = true;
            GD.Print("RouteDriveController: depot charging skipped (vehicle is not electrified)");
            return;
        }

        if (!ReadEnvBool(DepotChargeEnv, true)) {
            _depotDisabled = true;
            _depotFinished = true;
            LastMessage = "Depot charging disabled (BUSDRIVER_ROUTE_DEPOT_CHARGE)";
            GD.Print($"RouteDriveController: {LastMessage}");
            if (Debriefing != null) {
                Debriefing.DepotChargeCompleted = false;
                AppendDebriefingLine(Debriefing, LastMessage);
            }
            SaveEnergySession();
            return;
        }

        if (!_depotStarted) {
            if (!AtFinalStopZone()) {
                return;
            }
            if (Vehicle.SpeedKmh > 0.5f) {
                return;
            }
            if (!Vehicle.Aids.ParkingBrakeEngaged && !Vehicle.Brakes.ParkingBrakeEngaged) {
                return;
            }
            if (Vehicle.ChargingModel == null || Vehicle.Battery == null) {
                _depotFinished = true;
                GD.PushError("RouteDriveController: electrified vehicle has no charging/battery model; depot charge skipped");
                return;
            }

            _depotTargetSoc = Mathf.Clamp(
                ReadEnvFloat(DepotTargetSocEnv, DepotChargingController.DefaultTargetSoc), 0.01f, 1f);
            // The depot controller gets its own charging model: the adapter's model is stepped by the
            // normal HV path (and suppressed here), so sharing the session timer would keep resetting it.
            ChargingModel depotModel = Vehicle.CreateChargingModel() ?? Vehicle.ChargingModel;
            _depotController = new DepotChargingController(depotModel);
            _depotStartSoc = Vehicle.ElectrifiedSoc;
            _depotChargedKwh = 0f;
            Vehicle.SetExternalChargingSuppressed(true);
            Vehicle.SetChargePlugInserted(true);
            _depotStarted = true;
            LastMessage = $"Depot charging: plug inserted, SOC {_depotStartSoc:P1}, target {_depotTargetSoc:P1}";
            GD.Print($"RouteDriveController: {LastMessage}");
        }

        DepotChargingInput input = new() {
            Parked = true,
            Stopped = Mathf.Abs(Vehicle.ForwardSpeed) <= StoppedSpeedMs,
            ParkingBrakeEngaged = true,
            ChargingPlugInserted = Vehicle.ChargingPlugInserted,
            DepartureRequested = false,
            ChargerPowerAvailable = true,
            HvReady = Vehicle.ElectrifiedHvState is HighVoltageState.Ready or HighVoltageState.Charging,
            TargetSoc = _depotTargetSoc,
        };

        DepotChargingStepResult result = _depotController!.Step(dt, Vehicle.Battery!, in input);
        _depotChargedKwh += result.AcceptedEnergyKwh;
        LastMessage = $"Depot charging ({result.State}): SOC {result.Soc:P1} -> target {_depotTargetSoc:P1}, " +
                      $"{result.AcceptedPowerKw:0.0} kW, +{_depotChargedKwh:0.000} kWh";

        if (result.State != DepotChargingState.Complete) {
            return;
        }

        Vehicle.SetChargePlugInserted(false);
        Vehicle.SetExternalChargingSuppressed(false);
        _depotFinished = true;
        float endSoc = Vehicle.ElectrifiedSoc;
        LastMessage = $"Depot charging complete: +{_depotChargedKwh:0.000} kWh, " +
                      $"SOC {_depotStartSoc:P1} -> {endSoc:P1}";
        GD.Print($"RouteDriveController: {LastMessage}");
        if (Debriefing != null) {
            Debriefing.DepotChargedKwh = _depotChargedKwh;
            Debriefing.DepotChargeCompleted = true;
            AppendDebriefingLine(Debriefing,
                $"Depot charge: +{_depotChargedKwh:0.000} kWh, SOC {_depotStartSoc:P1} -> {endSoc:P1}");
        }
        SaveEnergySession();
    }

    /// <summary>Save directory sidecar path for the mission's electrified session snapshot.</summary>
    public static string ResolveEnergySavePath(string missionId) {
        string safeMission = string.IsNullOrWhiteSpace(missionId) ? "mission" : missionId;
        return Path.Combine(MissionResultStore.ResolveSaveDirectory(), safeMission + ".energy.json");
    }

    /// <summary>
    /// Restores the energy sidecar at route start when <c>BUSDRIVER_ROUTE_ENERGY_LOAD</c> is enabled
    /// and the mission has a valid, schema-matching snapshot. Logs the explicit path or the error.
    /// </summary>
    public bool TryLoadEnergySessionOnStart() {
        if (!ReadEnvBool(EnergyLoadEnv, false)) {
            GD.Print("RouteDriveController: energy session load disabled (BUSDRIVER_ROUTE_ENERGY_LOAD)");
            return false;
        }
        if (!Electrified) {
            GD.Print("RouteDriveController: energy session load skipped (vehicle is not electrified)");
            return false;
        }
        if (string.IsNullOrWhiteSpace(EnergySavePath) || !File.Exists(EnergySavePath)) {
            GD.Print($"RouteDriveController: no energy session file to restore ('{EnergySavePath}')");
            return false;
        }

        try {
            string json = File.ReadAllText(EnergySavePath);
            if (!ElectrifiedSessionState.TryFromJson(json, out ElectrifiedSessionState? state, out string error)) {
                GD.PushError($"RouteDriveController: energy session '{EnergySavePath}' rejected: {error}");
                return false;
            }
            bool restored = Vehicle.RestoreElectrifiedSession(state!);
            _energyRestored = restored;
            if (restored) {
                ResetEnergyTracking();
                LastMessage = $"Energy restored from '{EnergySavePath}' (SOC {state!.Soc:P1}, " +
                              $"{state.EnergyKwh:0.000} kWh)";
                GD.Print($"RouteDriveController: {LastMessage}");
            }
            return restored;
        } catch (Exception exception) {
            GD.PushError($"RouteDriveController: failed to load energy session '{EnergySavePath}': " +
                         $"{exception.Message}");
            return false;
        }
    }

    /// <summary>
    /// Writes the electrified session sidecar (<c>&lt;saveDir&gt;/&lt;mission&gt;.energy.json</c>).
    /// Pause state is captured from the debug time scale; errors are logged and reported.
    /// </summary>
    public bool SaveEnergySession() => SaveEnergySession(out _, out _);

    public bool SaveEnergySession(out string path, out string error) {
        path = EnergySavePath;
        error = "";
        if (!Electrified) {
            error = "vehicle is not electrified";
            return false;
        }
        if (string.IsNullOrWhiteSpace(path)) {
            error = "energy save path is empty";
            GD.PushError("RouteDriveController: energy session save failed (empty path)");
            return false;
        }

        try {
            ElectrifiedSessionState? state = Vehicle.CaptureElectrifiedSession(
                Session?.ElapsedSeconds ?? 0f, paused: DebugTimeScale <= 0f);
            if (state == null) {
                error = "adapter returned no session snapshot";
                GD.PushError($"RouteDriveController: energy session save failed: {error}");
                return false;
            }
            string? directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(directory)) {
                Directory.CreateDirectory(directory);
            }
            File.WriteAllText(path, state.ToJson());
            _energySaved = true;
            _energySaveError = "";
            if (Debriefing != null) {
                bool newPath = !string.Equals(Debriefing.EnergySavePath, path, StringComparison.Ordinal);
                Debriefing.EnergySavePath = path;
                if (newPath) {
                    AppendDebriefingLine(Debriefing, $"Energy session saved: '{path}'");
                }
            }
            GD.Print($"RouteDriveController: energy session saved to '{path}' " +
                     $"(energy {state.EnergyKwh:F4} kWh, SOC {state.Soc:F4}, " +
                     $"distance {state.DistanceTravelledM:F1} m)");
            return true;
        } catch (Exception exception) {
            _energySaveError = exception.Message;
            error = exception.Message;
            GD.PushError($"RouteDriveController: failed to save energy session '{path}': {exception.Message}");
            return false;
        }
    }

    /// <summary>Debug pause/quit hook: write the energy sidecar if the mission is on an electrified vehicle.</summary>
    public void SaveEnergySessionNow() {
        if (Session == null || Debriefing == null) {
            return;
        }
        SaveEnergySession();
    }

    static float ReadEnvFloat(string name, float fallback) {
        string? raw = System.Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(raw)) {
            return fallback;
        }
        return float.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture,
            out float value) && float.IsFinite(value)
            ? value
            : fallback;
    }

    static bool ReadEnvBool(string name, bool fallback) {
        string? raw = System.Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(raw)) {
            return fallback;
        }
        switch (raw.Trim().ToLowerInvariant()) {
            case "1":
            case "true":
            case "yes":
            case "on":
                return true;
            case "0":
            case "false":
            case "no":
            case "off":
                return false;
            default:
                return fallback;
        }
    }

    /// <summary>
    /// Saves the pending mission result under the player-typed name (empty becomes <c>NoName</c>).
    /// Called by the HUD result screen; returns false when there is nothing pending or the save fails.
    /// </summary>
    public bool SubmitPlayerName(string playerName) {
        if (!AwaitingPlayerName || Debriefing == null) {
            return false;
        }

        string name = MissionResultStore.NormalizePlayerName(playerName);
        int score = PendingResultScore;
        bool saved = MissionResultStore.TryRecordRouteResult(Debriefing.MissionId, name, score,
            out string savePath, out int rank);
        AwaitingPlayerName = false;
        PendingResultScore = -1;
        if (!saved) {
            LastMessage = "Result could not be saved; see the log for the reason";
            return false;
        }

        SavePath = rank >= 0 ? savePath : null;
        SaveRank = rank;
        LastMessage = rank >= 0
            ? $"Result saved as '{name}' - rank #{rank + 1}, score {score}"
            : $"Result not inserted (score {score} is below the six saved scores)";
        GD.Print(rank >= 0
            ? $"RouteDriveController: mission result saved to '{savePath}' " +
              $"(high-score rank #{rank + 1}, score {score}, player '{name}')"
            : $"RouteDriveController: mission result not inserted (score {score} below the six saved scores)");
        return rank >= 0;
    }

    /// <summary>
    /// Label for a stop index, e.g. "490 (A_invisible-route-start)" (data-driven, never guessed).
    /// The display name is localised through the bus-stop catalog (key <c>ui_bus_stop&lt;stopID&gt;</c>,
    /// M5); the original <c>bus_stop.def</c> name is the fallback when the key is missing.
    /// </summary>
    public string StopLabel(int stopIndex) {
        if (stopIndex < 0 || stopIndex >= Route.StopCount) {
            return "-";
        }

        RouteStopDefinition stop = Route.Stops[stopIndex];
        string fallback = string.IsNullOrWhiteSpace(stop.BusStopDefName) ? "bus stop" : stop.BusStopDefName;
        string name = L10n.Instance is { Ready: true } l10n
            ? l10n.Tr($"ui_bus_stop{stop.StopId}", fallback)
            : fallback;
        return $"{stop.StopId} ({name})";
    }

    /// <summary>Formatted schedule delta text for the HUD (empty when the route has no timetable).</summary>
    public string ScheduleText {
        get {
            if (!Route.TimetableAvailable) {
                return "no timetable (no countdown)";
            }

            if (Session.SegmentRemainingSeconds < 0f) {
                return "-";
            }

            float remaining = Session.SegmentRemainingSeconds;
            if (Session.SegmentLate) {
                return $"LATE (segment timer expired)";
            }

            float? delta = Session.ScheduleDeltaSeconds;
            if (delta == null) {
                return $"{remaining:0.0} s to next stop";
            }

            string sign = delta.Value >= 0f ? "+" : "-";
            return $"{remaining:0.0} s to next stop ({sign}{Mathf.Abs(delta.Value):0.0} s vs plan)";
        }
    }

    public static Vector3 ToGodot(Vec3 value) => new(value.x, value.y, value.z);

    public static Vec3 ToVec(Vector3 value) => new(value.X, value.Y, value.Z);
}
