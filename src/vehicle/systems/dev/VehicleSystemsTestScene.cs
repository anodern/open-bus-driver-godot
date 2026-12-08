using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using BusDriver.Core.Terminal;
using BusDriver.Core.Vehicle.Input;
using BusDriver.UI.Vehicle;
using BusDriver.World;
using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Headless functional regression harness for the vehicle feature layer (task B / B2):
/// service doors, wipers, exterior lighting / indicators, brake lamps and the dashboard snapshot.
///
/// <para>It builds a 400×400 flat pad, spawns the code-built <see cref="VehiclePresetFactory.CityBus2Axle"/>
/// bus (so the test needs no <c>base/</c> game data) and drives it through the public scripted input
/// contract (<see cref="ScriptedInputSource"/> + <see cref="VehicleCommandState"/> edges). Every
/// assertion prints one <c>[S#] ... PASS/FAIL (actual values)</c> line; the suite prints
/// <c>VehicleSystemsTest PASS</c> and exits 0 only when all checks pass, otherwise
/// <c>VehicleSystemsTest FAIL</c> + exit 1.</para>
///
/// <para>Run with (the <c>--fixed-fps 60</c> flag makes the run fast and deterministic):</para>
/// <code>
/// D:\Application\Godot_v4.6.3-stable_mono_win64\Godot_v4.6.3-stable_mono_win64_console.exe ^
///     --path . --headless --fixed-fps 60 scenes/dev/VehicleSystemsTest.tscn
/// </code>
///
/// <para>Test groups:</para>
/// <list type="bullet">
/// <item><b>S1</b> door interlock: denied while moving, opens only when stopped + parking brake,
///   the controller's throttle cut really engages while the doors are not closed, and the bus drives
///   again once they are shut.</item>
/// <item><b>S2</b> wipers: Off → Intermittent → Slow → Fast → Off.</item>
/// <item><b>S3</b> lights: Off → Low → High → Off; left/right indicators replace each other; the
///   ~1.5 Hz blink square wave toggles; hazards toggle.</item>
/// <item><b>S4</b> brake lamps: on with the pedal, off when released.</item>
/// <item><b>S5</b> dashboard: <see cref="VehicleDashboardHud"/> builds and its
///   <see cref="VehicleDashboardHud.Data"/> snapshot matches live vehicle state.</item>
/// <item><b>S6</b> door animation rigging on an SII vehicle (opt-in: set
///   <c>BUSDRIVER_DOOR_ANIM_SII=vehicle/driveable/remark1.sii</c>); asserts the animated_model is
///   built bone-aware (PmaRig), the door clip drives it and the visible geometry actually moves.</item>
/// <item><b>S7</b> debug door-interlock-off mode: opening while moving, no throttle cut, driving away
///   with open doors, the <c>BUSDRIVER_DEBUG_NO_DOOR_INTERLOCK=1</c> wiring, and restoring the interlock.</item>
/// <item><b>S8</b> keyboard pedal ramps: a key press builds pedal travel gradually and stops short of
///   full travel, the boost modifier (Shift) ramps faster and allows 100%, releasing returns
///   gradually, gamepad analog travel bypasses the ramp, and the InputMap bindings stay as documented.</item>
/// <item><b>S9</b> rear-view mirrors (M2-23): <see cref="VehicleMirrorRig"/> builds the two HUD PIP
///   panes at the ghud.sii proportions, the cameras sit outside the body AABB and look backwards,
///   <c>g_show_mirrors</c> / F9 and scene suppression hide the panes and disable their render targets,
///   and the main viewport camera is never taken over.</item>
/// </list>
/// </summary>
public partial class VehicleSystemsTestScene : Node3D {
    /// <summary>Flat proving-ground size; the whole test stays well inside it.</summary>
    private const float GroundSize = 400f;

    /// <summary>Wall-clock watchdog in simulated seconds (safety net so a hung await cannot block CI).</summary>
    private const float SuiteTimeoutSeconds = 180f;

    private VehicleController _vehicle = null!;
    private ScriptedInputSource _input = null!;
    private VehicleDashboardHud? _hud;
    private float _dt = 1f / 60f;
    private float _watchdog;
    private bool _finished;
    private int _passed;
    private readonly List<string> _failures = new();

    // ---- lifecycle ---------------------------------------------------------------------------

    public override async void _Ready() {
        try {
            await RunAllAsync();
        } catch (Exception e) {
            RecordFailure("SUITE", "unhandled exception", e.ToString());
            GD.PrintErr($"VehicleSystemsTest: unhandled exception: {e}");
        }

        Finish();
    }

    public override void _Process(double delta) {
        if (_finished) {
            return;
        }

        _watchdog += (float)delta;
        if (_watchdog > SuiteTimeoutSeconds) {
            RecordFailure("SUITE", "watchdog timeout", $"{_watchdog:F1}s simulated");
            Finish();
        }
    }

    private async Task RunAllAsync() {
        _dt = 1f / Mathf.Max(Engine.PhysicsTicksPerSecond, 1);

        GD.Print("==================================================");
        GD.Print("VehicleSystemsTest: headless functional regression");
        BuildWorld();
        CreateVehicle();
        await Frames(MaxFrames(1f)); // settle on the pad for 60 physics frames

        VehiclePreset preset = _vehicle.Preset;
        GD.Print($"VehicleSystemsTest: preset=\"{preset.DisplayName}\" mass={preset.Mass:F0}kg "
                 + $"wheels={_vehicle.GetWheels().Count} physics=1/{Engine.PhysicsTicksPerSecond}s "
                 + $"ground={GroundSize:F0}m animations={( _vehicle.Animations == null ? "none" : "bound")}");
        GD.Print("==================================================");

        await RunS1DoorsAsync();
        await RunS2WipersAsync();
        await RunS3LightsAsync();
        await RunS4BrakeLightsAsync();
        await RunS5DashboardAsync();
        await RunS6DoorAnimationAsync();
        await RunS7DebugInterlockAsync();
        await RunS8PedalRampAsync();
        await RunS9MirrorsAsync();
        RunS10ChassisCalibration();
    }

    private void RunS10ChassisCalibration() {
        const string id = "S10";
        using var left = new WheelController { Preset = new WheelPreset(), MotorTorque = 1200f };
        using var right = new WheelController { Preset = new WheelPreset() };
        left.ApplyPreset();
        right.ApplyPreset();
        left.StepFriction(_vehicle, Vector3.Zero, _vehicle.Mass, 1f, _dt);
        var diff = new DifferentialComponent(new WheelComponent(left), new WheelComponent(right),
            DifferentialType.Locked) { LockStiffness = 1e6f };
        diff.Distribute(1000f, _dt);
        left.MotorTorque *= 0.5f;
        Check(id, "one-wheel ASR leaves the differential torque pair intact",
            left.DifferentialTorque < 0f && right.DifferentialTorque == -left.DifferentialTorque
            && left.MotorTorque + right.MotorTorque == 750f,
            $"source={left.MotorTorque + right.MotorTorque:F1} Nm, coupling={left.DifferentialTorque:F1} Nm");
        float coupling = left.DifferentialTorque;
        diff.Distribute(1000f, 2f * _dt);
        Check(id, "differential stability bound uses the current time step",
            Mathf.IsEqualApprox(left.DifferentialTorque, 0.5f * coupling),
            $"coupling={coupling:F1}→{left.DifferentialTorque:F1} Nm");

        VehiclePreset bus = VehiclePresetFactory.CityBus2Axle();
        bus.BrakeSystem.FrontBrakeShare = 0.8f;
        bus.BrakeSystem.LoadSensingProportioning = false;
        var brakes = new BrakeController(bus);
        brakes.Update(1f, 0f, new List<VehicleAxle> {
            new(bus.Axles[0], left, right),
            new(bus.Axles[1], left, right),
        }, _dt);
        float frontScale = brakes.ServiceBrakeTorquePerWheel[0]
                           / (bus.MaxBrakeTorque * brakes.Pressure * bus.Axles[0].BrakeCoefficient);
        Check(id, "two-axle brake bias keeps the 2 × share mapping",
            Mathf.IsEqualApprox(frontScale, 1.6f), $"front multiplier={frontScale:F3}");
        bool turningInnerWheel = VehicleDrivingSystems.TryMeasureBrakeSlip(0.4f, 0.4f, out _);
        bool rollingOuterWheel = VehicleDrivingSystems.TryMeasureBrakeSlip(2.5f, 2.5f, out float outerSlip);
        bool reversingWheel = VehicleDrivingSystems.TryMeasureBrakeSlip(-2.5f, -1.5f, out float reverseSlip);
        Check(id, "ABS rejects a near-stationary patch and uses signed speed in reverse",
            !turningInnerWheel && rollingOuterWheel && outerSlip == 0f && reversingWheel
            && Mathf.IsEqualApprox(reverseSlip, 0.4f),
            $"inner active={turningInnerWheel}, outer slip={outerSlip:F2}, reverse slip={reverseSlip:F2}");

        (float pushBefore, float unloadBefore) = VehicleAxle.ResolveBarLoads(4000f, 12000f, 1f);
        (float pushAfter, float unloadAfter) = VehicleAxle.ResolveBarLoads(4000f, 12000f, 0f);
        Check(id, "anti-roll transfer is continuous at wheel lift",
            Mathf.Abs(pushBefore - pushAfter) <= 1f && unloadBefore <= 1f && unloadAfter == 0f && pushAfter > 0f,
            $"compressed side={pushBefore:F1}→{pushAfter:F1} N");

        VehiclePreset threeAxle = VehiclePresetFactory.Tractor6x4();
        threeAxle.Axles[0].PositionZ = 4f;
        threeAxle.Axles[1].PositionZ = -2f;
        threeAxle.Axles[2].PositionZ = -4f;
        threeAxle.CenterOfMass = new Vector3(0f, 1f, 3f);
        float[] loads = VehiclePresetBuilder.EstimateAxleLoads(threeAxle);
        float totalLoad = loads[0] + loads[1] + loads[2];
        float axleMoment = 4f * loads[0] - 2f * loads[1] - 4f * loads[2];
        Check(id, "three-axle loads stay nonnegative and satisfy force and moment equilibrium",
            loads[2] == 0f && Mathf.IsEqualApprox(totalLoad, threeAxle.Mass * 9.81f)
            && Mathf.IsEqualApprox(axleMoment, 3f * totalLoad),
            $"load={totalLoad:F1} N, moment={axleMoment:F1} Nm");

        VehiclePresetBuilder.ScaleSuspensionForMass(threeAxle);
        WheelPreset wheel = threeAxle.Axles[0].Wheel;
        float spring = wheel.SpringMaxForce;
        float damper = wheel.DamperBumpSlow;
        float nominal = threeAxle.TireModel.NominalLoad;
        VehiclePresetBuilder.ApplyMassDelta(threeAxle, -0.25f * threeAxle.Mass);
        Check(id, "reducing mass recalibrates spring, damper and nominal load together",
            Mathf.IsEqualApprox(wheel.SpringMaxForce / spring, 0.75f)
            && Mathf.IsEqualApprox(wheel.DamperBumpSlow / damper, 0.75f)
            && Mathf.IsEqualApprox(threeAxle.TireModel.NominalLoad / nominal, 0.75f),
            $"spring={wheel.SpringMaxForce / spring:F3}, damper={wheel.DamperBumpSlow / damper:F3}, tyre={threeAxle.TireModel.NominalLoad / nominal:F3}");
    }

    // ---- world / vehicle ---------------------------------------------------------------------

    private void BuildWorld() {
        // Flat 400 m pad on physics layer 1 (Road), which is part of the wheels' ground mask.
        var ground = new StaticBody3D {
            Name = "Ground",
            CollisionLayer = WorldPhysicsLayers.Road,
            CollisionMask = 0,
        };
        AddChild(ground);
        ground.AddChild(new CollisionShape3D {
            Name = "GroundShape",
            Shape = new BoxShape3D { Size = new Vector3(GroundSize, 1f, GroundSize) },
            Position = new Vector3(0f, -0.5f, 0f),
        });
    }

    private void CreateVehicle() {
        _input = new ScriptedInputSource();
        _vehicle = new VehicleController {
            Name = "SystemsBus",
            Preset = VehiclePresetFactory.CityBus2Axle(),
            ReadPlayerInput = true,
            AutoBuild = true,
            InputSource = _input,
        };
        AddChild(_vehicle);

        _vehicle.GlobalTransform = new Transform3D(Basis.Identity, Vector3.Zero);
        _vehicle.LinearVelocity = Vector3.Zero;
        _vehicle.AngularVelocity = Vector3.Zero;
        _vehicle.Sleeping = false;
        VehicleSpawnHelper.PlaceAtRest(_vehicle, 0f);
    }

    // ---- S1: service doors ----------------------------------------------------------------

    private async Task RunS1DoorsAsync() {
        GD.Print("---- S1: service door interlock ----");

        // (a) The request must be rejected while the bus is rolling.
        _input.Handbrake = 0f;
        _input.Brake = 0f;
        _input.Steer = 0f;
        _input.Throttle = 1f;
        await WaitUntil(() => _vehicle.SpeedKmh > 3.6f, MaxFrames(10f));
        Check("S1", "bus is moving (>1 m/s) for the interlock test", _vehicle.SpeedKmh > 3.6f,
            $"speed={_vehicle.SpeedKmh:F1}km/h");

        _input.QueueCommand(c => c.DoorToggle = true);
        await Frames(MaxFrames(0.1f));
        Check("S1", "door request denied while moving",
            _vehicle.Doors.State == DoorState.Closed && _vehicle.Doors.LastDeniedReason.Length > 0,
            $"state={_vehicle.Doors.State} reason=\"{_vehicle.Doors.LastDeniedReason}\" "
            + $"speed={_vehicle.SpeedKmh:F1}km/h canOpen={_vehicle.Doors.CanOpen}");

        // (b) Stop, apply the parking brake, then the same request must be accepted and completed.
        _input.Throttle = 0f;
        _input.Brake = 1f;
        await WaitUntil(() => _vehicle.SpeedKmh < 0.2f, MaxFrames(15f));
        _input.Brake = 0f;
        _input.Handbrake = 1f;
        await Frames(MaxFrames(0.5f)); // 30 frames with the parking brake applied

        Check("S1", "bus is stopped with the parking brake for the open test",
            _vehicle.SpeedKmh < 0.5f && _vehicle.Doors.CanOpen,
            $"speed={_vehicle.SpeedKmh:F2}km/h canOpen={_vehicle.Doors.CanOpen}");

        _input.QueueCommand(c => c.DoorToggle = true);
        await Frames(MaxFrames(1.5f)); // 90 frames; the fallback door ramp is 1.0 s
        Check("S1", "doors open when stopped + parking brake",
            _vehicle.Doors.State == DoorState.Open && _vehicle.Doors.OpenFraction > 0.99f,
            $"state={_vehicle.Doors.State} fraction={_vehicle.Doors.OpenFraction:F3} "
            + $"duration={_vehicle.Doors.DurationSeconds:F2}s animation={_vehicle.Doors.IsAnimationDriven}");
        Check("S1", "open doors block driving away", !_vehicle.Doors.CanDriveAway && _vehicle.Doors.IsOpenOrMoving,
            $"canDriveAway={_vehicle.Doors.CanDriveAway} isOpenOrMoving={_vehicle.Doors.IsOpenOrMoving}");

        // (c) With the doors open, the controller must cut the throttle and the bus must not pull away.
        _input.Handbrake = 0f;
        float openStartSpeed = _vehicle.SpeedKmh;
        _input.Throttle = 1f;
        await Frames(10);
        Check("S1", "throttle cut while doors are open", _vehicle.Input.Throttle <= 0.01f,
            $"Input.Throttle={_vehicle.Input.Throttle:F2} (scripted=1.00) doors={_vehicle.Doors.State}");

        await Frames(MaxFrames(1f));
        float openEndSpeed = _vehicle.SpeedKmh;
        Check("S1", "no pull-away with doors open", openEndSpeed - openStartSpeed < 5f,
            $"speed {openStartSpeed:F2}->{openEndSpeed:F2}km/h over ~1s (delta {openEndSpeed - openStartSpeed:F2})");

        // (d) Close again, then the vehicle must accelerate normally.
        _input.Throttle = 0f;
        _input.QueueCommand(c => c.DoorToggle = true);
        await Frames(MaxFrames(1.5f));
        Check("S1", "doors close again",
            _vehicle.Doors.State == DoorState.Closed && _vehicle.Doors.OpenFraction < 0.01f,
            $"state={_vehicle.Doors.State} fraction={_vehicle.Doors.OpenFraction:F3}");

        float closedStartSpeed = _vehicle.SpeedKmh;
        _input.Throttle = 1f;
        bool drove = await WaitUntil(() => _vehicle.SpeedKmh > closedStartSpeed + 3f, MaxFrames(3f));
        Check("S1", "bus drives again once doors are closed", drove,
            $"speed {closedStartSpeed:F2}->{_vehicle.SpeedKmh:F2}km/h");
        Check("S1", "door interlock released", _vehicle.Doors.CanDriveAway && _vehicle.Doors.State == DoorState.Closed,
            $"canDriveAway={_vehicle.Doors.CanDriveAway} state={_vehicle.Doors.State}");

        // Stop and neutralise the analog input for the remaining groups.
        _input.Throttle = 0f;
        _input.Brake = 1f;
        await WaitUntil(() => _vehicle.SpeedKmh < 0.2f, MaxFrames(15f));
        _input.Brake = 0f;
        _input.Handbrake = 0f;
        await Frames(MaxFrames(0.3f));
    }

    // ---- S2: wipers -----------------------------------------------------------------------

    private async Task RunS2WipersAsync() {
        GD.Print("---- S2: wipers ----");
        WiperMode[] expected = { WiperMode.Intermittent, WiperMode.Slow, WiperMode.Fast, WiperMode.Off };
        for (int i = 0; i < expected.Length; i++) {
            _input.QueueCommand(c => c.WiperCycle = true);
            await Frames(5);
            WiperMode actual = _vehicle.Wipers.Mode;
            Check("S2", $"WiperCycle #{i + 1} -> {expected[i]}", actual == expected[i],
                $"mode={actual} speedFactor={_vehicle.Wipers.SpeedFactor:F2} "
                + $"status=\"{_vehicle.Wipers.StatusLine}\" wiping={_vehicle.Wipers.IsWiping}");
        }
    }

    // ---- S3: headlights / indicators / hazards --------------------------------------------

    private async Task RunS3LightsAsync() {
        GD.Print("---- S3: lights / indicators ----");

        HeadlightMode[] expected = { HeadlightMode.LowBeam, HeadlightMode.HighBeam, HeadlightMode.Off };
        for (int i = 0; i < expected.Length; i++) {
            _input.QueueCommand(c => c.LightsCycle = true);
            await Frames(5);
            Check("S3", $"LightsCycle #{i + 1} -> {expected[i]}", _vehicle.Lights.Mode == expected[i],
                $"mode={_vehicle.Lights.Mode} status=\"{_vehicle.Lights.StatusLine}\"");
        }

        _input.QueueCommand(c => c.IndicatorLeft = true);
        await Frames(5);
        Check("S3", "left indicator selected", _vehicle.Lights.IndicatorLeft && !_vehicle.Lights.IndicatorRight,
            $"left={_vehicle.Lights.IndicatorLeft} right={_vehicle.Lights.IndicatorRight} "
            + $"blinking={_vehicle.Lights.IsBlinking}");

        bool initialBlink = _vehicle.Lights.BlinkOn;
        bool blinked = await WaitUntil(() => _vehicle.Lights.BlinkOn != initialBlink, MaxFrames(2f));
        Check("S3", "indicator blink toggles within 2 s", blinked,
            $"initialBlinkOn={initialBlink} now={_vehicle.Lights.BlinkOn} "
            + $"phase={_vehicle.Lights.IndicatorPhase:F0} freq={VehicleLightSystem.BlinkFrequencyHz:F1}Hz");

        _input.QueueCommand(c => c.IndicatorRight = true);
        await Frames(5);
        Check("S3", "right indicator replaces left",
            _vehicle.Lights.IndicatorRight && !_vehicle.Lights.IndicatorLeft,
            $"left={_vehicle.Lights.IndicatorLeft} right={_vehicle.Lights.IndicatorRight}");

        _input.QueueCommand(c => c.HazardToggle = true);
        await Frames(5);
        Check("S3", "hazard lights on", _vehicle.Lights.Hazard && _vehicle.Lights.IsBlinking,
            $"hazard={_vehicle.Lights.Hazard} blinking={_vehicle.Lights.IsBlinking}");

        _input.QueueCommand(c => c.HazardToggle = true);
        await Frames(5);
        Check("S3", "hazard lights off", !_vehicle.Lights.Hazard && !_vehicle.Lights.IsBlinking,
            $"hazard={_vehicle.Lights.Hazard} blinking={_vehicle.Lights.IsBlinking}");
    }

    // ---- S4: brake lamps ------------------------------------------------------------------

    private async Task RunS4BrakeLightsAsync() {
        GD.Print("---- S4: brake lights ----");

        _input.Brake = 0f;
        _input.Handbrake = 0f;
        await Frames(10);
        Check("S4", "brake lamps off with pedal released", !_vehicle.Lights.BrakeLightOn,
            $"brakeLightOn={_vehicle.Lights.BrakeLightOn} brake={_vehicle.Input.Brake:F2} "
            + $"handbrake={_vehicle.Input.Handbrake:F2}");

        _input.Brake = 0.8f;
        await Frames(10);
        Check("S4", "brake lamps on at 80% pedal", _vehicle.Lights.BrakeLightOn,
            $"brakeLightOn={_vehicle.Lights.BrakeLightOn} brake={_vehicle.Input.Brake:F2}");

        _input.Brake = 0f;
        await Frames(10);
        Check("S4", "brake lamps off after release", !_vehicle.Lights.BrakeLightOn,
            $"brakeLightOn={_vehicle.Lights.BrakeLightOn} brake={_vehicle.Input.Brake:F2}");
    }

    // ---- S5: dashboard snapshot -----------------------------------------------------------

    private async Task RunS5DashboardAsync() {
        GD.Print("---- S5: dashboard data ----");

        _hud = new VehicleDashboardHud { Name = "Dashboard", Target = _vehicle };
        AddChild(_hud);
        await ProcessFrames(MaxFrames(0.5f)); // 30 frames so _Process has refreshed the snapshot

        VehicleDashboardData data = _hud.Data;
        Check("S5", "HUD built its control tree", _hud.GetNodeOrNull("DashboardRoot") is Control,
            $"children={_hud.GetChildCount()}");

        // Corner gauge: same data feed, transparent cluster (no 880x270 panel).
        var corner = new VehicleInfoCard { Name = "CornerGauge", Target = _vehicle };
        AddChild(corner);
        await ProcessFrames(3);
        Check("S5", "corner gauge built its cluster",
            corner.GetNodeOrNull<Control>("VehicleInfoRoot/GaugeCluster") is Control,
            $"children={corner.GetChildCount()}");
        Check("S5", "corner gauge shares the dashboard snapshot",
            Mathf.Abs(corner.Data.SpeedKmh - _vehicle.SpeedKmh) <= 2f
            && corner.Data.GearLabel.Length > 0
            && Mathf.Abs(corner.Data.ReservoirPressureBar - data.ReservoirPressureBar) <= 0.05f,
            $"speed={corner.Data.SpeedKmh:F2} gear={corner.Data.GearLabel} "
            + $"air={corner.Data.ReservoirPressureBar:F2}");
        Check("S5", "corner gauge follows target swaps",
            corner.Target == _vehicle && corner.Data.VehicleName.Length > 0,
            $"target={corner.Target?.Name} name=\"{corner.Data.VehicleName}\"");

        Check("S5", "HUD speed matches vehicle", Mathf.Abs(data.SpeedKmh - _vehicle.SpeedKmh) <= 2f,
            $"hud={data.SpeedKmh:F2} vehicle={_vehicle.SpeedKmh:F2}km/h");
        Check("S5", "HUD doors match door system", data.Doors == _vehicle.Doors.State,
            $"hud={data.Doors} vehicle={_vehicle.Doors.State} fraction={data.DoorOpenFraction:F2}");
        Check("S5", "HUD headlights match light system", data.Headlights == _vehicle.Lights.Mode,
            $"hud={data.Headlights} vehicle={_vehicle.Lights.Mode}");
        Check("S5", "HUD wipers match wiper system", data.Wipers == _vehicle.Wipers.Mode,
            $"hud={data.Wipers} vehicle={_vehicle.Wipers.Mode}");

        bool saneTelemetry = data.GearLabel.Length > 0
            && data.EngineMaxRpm > 100f
            && float.IsFinite(data.EngineRpm)
            && float.IsFinite(data.SpeedKmh);
        Check("S5", "HUD drivetrain telemetry sane", saneTelemetry,
            $"name=\"{data.VehicleName}\" gear={data.GearLabel} rpm={data.EngineRpm:F0} "
            + $"maxRpm={data.EngineMaxRpm:F0} engineBrake={data.EngineBrakeActive}");

        // Pedal input module: exists and follows the RAW pedal travel (data.ClutchPedal, not the
        // clutch engagement kept in data.Clutch). Drive the scripted input, let the HUD refresh,
        // then compare both the snapshot and the rendered percentage labels.
        Control? pedalPanel = _hud.GetNodeOrNull<Control>("DashboardRoot/Panel/PedalPanel");
        Check("S5", "HUD built the pedal input module", pedalPanel is { Visible: true },
            $"node={(pedalPanel != null ? pedalPanel.Name : "<missing>")} "
            + $"show={_hud.ShowPedals}");

        float savedThrottle = _input.Throttle;
        float savedBrake = _input.Brake;
        float savedClutch = _input.Clutch;
        _input.Throttle = 0.42f;
        _input.Brake = 0.31f;
        _input.Clutch = 0.87f;
        await ProcessFrames(4);
        Check("S5", "HUD pedal travel matches scripted input",
            Mathf.Abs(data.Throttle - 0.42f) <= 0.05f
            && Mathf.Abs(data.Brake - 0.31f) <= 0.05f
            && Mathf.Abs(data.ClutchPedal - 0.87f) <= 0.05f,
            $"throttle={data.Throttle:F2} brake={data.Brake:F2} clutchPedal={data.ClutchPedal:F2}");

        Label? clutchValue = _hud.GetNodeOrNull<Label>("DashboardRoot/Panel/PedalPanel/ClutchValue");
        Label? brakeValue = _hud.GetNodeOrNull<Label>("DashboardRoot/Panel/PedalPanel/BrakeValue");
        Label? throttleValue = _hud.GetNodeOrNull<Label>("DashboardRoot/Panel/PedalPanel/ThrottleValue");
        Check("S5", "HUD pedal bars show input percentages",
            clutchValue?.Text == "87%" && brakeValue?.Text == "31%" && throttleValue?.Text == "42%",
            $"clutch={clutchValue?.Text} brake={brakeValue?.Text} throttle={throttleValue?.Text}");

        _input.Throttle = savedThrottle;
        _input.Brake = savedBrake;
        _input.Clutch = savedClutch;
        await ProcessFrames(4);
        Check("S5", "HUD pedal travel follows scripted idle",
            Mathf.Abs(data.Throttle - savedThrottle) <= 0.05f
            && Mathf.Abs(data.Brake - savedBrake) <= 0.05f
            && Mathf.Abs(data.ClutchPedal - savedClutch) <= 0.05f,
            $"throttle={data.Throttle:F2} brake={data.Brake:F2} clutchPedal={data.ClutchPedal:F2}");

        // Reverse gear slot. Regression 2026-11-01: the display contract stores -1 for R while the
        // physics enum stores Reverse = 2, and the raw cast made every physical mechanism show "D".
        // Stop the bus, then step the lever D -> N -> R (one down-shift per press, gated by speed) and
        // wait for the reverse dog to engage.
        _input.Brake = 1f;
        await Frames(MaxFrames(2f));
        _input.Brake = 0f;
        for (int attempt = 0; attempt < 4 && !data.GearLabel.StartsWith("R", StringComparison.Ordinal);
             attempt++) {
            _input.QueueShift(-1);
            await ProcessFrames(MaxFrames(0.8f));
        }
        await ProcessFrames(MaxFrames(1.2f));
        bool reverseLabel = data.GearLabel.StartsWith("R", StringComparison.Ordinal)
                            && data.Gear < 0;
        Check("S5", "HUD reverse gear slot shows R", reverseLabel,
            $"gearLabel={data.GearLabel} gear={data.Gear} engaged={data.TransmissionEngagedGear} "
            + $"available={data.TransmissionAvailable} speed={data.SpeedKmh:F2}km/h");

        // Restore a drive range so later groups start from the same state as before.
        _input.QueueShift(1);
        await ProcessFrames(MaxFrames(0.5f));
        _input.QueueShift(1);
        await ProcessFrames(MaxFrames(1.5f));
    }

    // ---- S6: door animation rigging on an SII vehicle (needs base/ game data) -------------

    /// <summary>Optional SII driveable path; S6 is skipped when the variable is unset.</summary>
    public const string DoorAnimSiiEnv = "BUSDRIVER_DOOR_ANIM_SII";

    private async Task RunS6DoorAnimationAsync() {
        string sii = System.Environment.GetEnvironmentVariable(DoorAnimSiiEnv);
        if (string.IsNullOrWhiteSpace(sii)) {
            GD.Print($"---- S6: door animation rigging (skipped; set {DoorAnimSiiEnv} to run) ----");
            return;
        }

        GD.Print("---- S6: door animation rigging on SII vehicle ----");
        VehicleController bus;
        try {
            bus = VehicleLoader.LoadFromSii(sii, this, groundY: 0f, readPlayerInput: false);
        } catch (Exception e) {
            RecordFailure("S6", "load SII vehicle", $"{sii}: {e.Message}");
            return;
        }

        // Park it well away from the code-built bus (and from the S7 probe at -140 m).
        bus.Position = new Vector3(0f, bus.Position.Y, 140f);
        VehicleSpawnHelper.PlaceAtRest(bus, 0f);
        var input = new ScriptedInputSource { Handbrake = 1f };
        bus.ReadPlayerInput = true;
        bus.InputSource = input;
        await Frames(MaxFrames(1f));

        Node3D? animated = bus.GetNodeOrNull<Node3D>("VisualBody/AnimatedParts");
        Node3D? aiTrafficGroup = bus.GetNodeOrNull<Node3D>("VisualBody/traffic");
        Check("S6", "AI-traffic static group hidden on the driveable bus",
            aiTrafficGroup == null || !aiTrafficGroup.Visible,
            aiTrafficGroup == null ? "no 'traffic' group" : $"visible={aiTrafficGroup.Visible}");
        Check("S6", "SII vehicle declares door_open/door_close clips",
            bus.Doors.HasOpenAnimation && bus.Doors.HasCloseAnimation,
            $"open={bus.Doors.HasOpenAnimation} close={bus.Doors.HasCloseAnimation} "
            + $"animations={bus.Animations?.BoundCount ?? 0}");
        Check("S6", "animated_model built a PmaRig bone hierarchy",
            animated != null && animated.FindChild("PmaRig", true, false) != null && animated.GetChildCount() > 1,
            animated == null
                ? "no AnimatedParts node"
                : $"children={animated.GetChildCount()} rig={animated.FindChild("PmaRig", true, false)?.Name}");
        PmaAnimationPlayer? player = bus.Animations?.Get(VehicleAnimationSet.DoorOpenKey);
        Check("S6", "door clip adopted the animated_model rig",
            player != null && player.Bones.Count > 0,
            player == null ? "no door_open player" : $"bones={player.Bones.Count}");
        Check("S6", "vehicle clips stay idle until requested",
            player != null && !player.Player.IsPlaying()
            && !(bus.Animations?.Get(VehicleAnimationSet.WipersKey)?.Player.IsPlaying() ?? false),
            player == null ? "no door_open player"
                : $"door_playing={player.Player.IsPlaying()} "
                  + $"wipers_playing={bus.Animations?.Get(VehicleAnimationSet.WipersKey)?.Player.IsPlaying()}");

        bool debugAnim = System.Environment.GetEnvironmentVariable("BUSDRIVER_DOOR_ANIM_DEBUG") == "1";
        Dictionary<string, Transform3D> rigPoseBefore = new();
        if (debugAnim) {
            DumpDoorAnimationDiagnostics(player, animated);
            rigPoseBefore = RigPose(player?.Rig);
        }

        string? captureBase = System.Environment.GetEnvironmentVariable("BUSDRIVER_DOOR_ANIM_CAPTURE");
        Camera3D? captureCamera = null;
        if (!string.IsNullOrWhiteSpace(captureBase)) {
            if (DisplayServer.GetName() == "headless") {
                GD.Print("[S6] door capture skipped: headless rendering is unavailable "
                         + "(run without --headless to capture)");
            } else {
                captureCamera = new Camera3D { Name = "S6DoorCaptureCamera", Fov = 50f, Current = true };
                AddChild(captureCamera);
                AddChild(new DirectionalLight3D {
                    LightEnergy = 1.3f,
                    RotationDegrees = new Vector3(-55f, 35f, 0f),
                    ShadowEnabled = false,
                });
                AddChild(new WorldEnvironment {
                    Environment = new Godot.Environment {
                        BackgroundMode = Godot.Environment.BGMode.Color,
                        BackgroundColor = new Color(0.55f, 0.65f, 0.78f),
                        AmbientLightSource = Godot.Environment.AmbientSource.Color,
                        AmbientLightColor = new Color(0.45f, 0.45f, 0.45f),
                    },
                });
                GD.Print($"[S6] capture camera enabled -> {captureBase}.<phase>-<view>.png");
                if (System.Environment.GetEnvironmentVariable("BUSDRIVER_DOOR_ANIM_HIDE_STATIC") == "1"
                    && animated?.GetParent() is Node3D visualBody) {
                    int hidden = 0;
                    foreach (Node child in visualBody.GetChildren()) {
                        if (child == animated || child.Name == animated.Name) {
                            continue;
                        }
                        if (child is Node3D node3D) {
                            node3D.Visible = false;
                            hidden++;
                        }
                    }
                    GD.Print($"[S6] static visuals hidden for capture ({hidden} nodes)");
                }
                await CaptureDoorPhaseAsync(captureCamera, bus, captureBase, "closed", animated);
                if (System.Environment.GetEnvironmentVariable("BUSDRIVER_DOOR_ANIM_HIDE") == "1"
                    && animated != null) {
                    animated.Visible = false;
                    await CaptureDoorPhaseAsync(captureCamera, bus, captureBase, "hidden", animated);
                    animated.Visible = true;
                }
            }
        }

        float bindDisplacement = MaxSkinnedDisplacement(animated);
        long bindUpdates = SkinnedPoseUpdates(animated);
        Dictionary<string, Vector3> bindOrigins = MeshOrigins(animated);
        if (debugAnim) {
            DumpDoorRigValues(player, "closed-bind");
        }

        bool opened = bus.Doors.TryOpen();
        Check("S6", "door request accepted at rest with parking brake", opened,
            $"state={bus.Doors.State} canOpen={bus.Doors.CanOpen} reason=\"{bus.Doors.LastDeniedReason}\"");
        if (debugAnim) {
            for (int i = 0; i < 7; i++) {
                await Frames(MaxFrames(0.1f));
                PmaAnimationPlayer? rampPlayer = bus.Animations?.Get(VehicleAnimationSet.DoorOpenKey);
                Node3D? bone1 = rampPlayer?.Rig != null ? FindRigBone(rampPlayer.Rig, 1) : null;
                Node3D? bone11 = rampPlayer?.Rig != null ? FindRigBone(rampPlayer.Rig, 11) : null;
                GD.Print($"[S6dbg] ramp{i}: state={bus.Doors.State} frac={bus.Doors.OpenFraction:F2} "
                         + $"playing={rampPlayer?.Player.IsPlaying()} "
                         + $"anim='{rampPlayer?.Player.CurrentAnimation}' "
                         + $"pos={rampPlayer?.Player.CurrentAnimationPosition:F2} "
                         + $"bone1Q={bone1?.Quaternion} bone1P={bone1?.Position} "
                         + $"bone11Q={bone11?.Quaternion}");
            }
        }
        await Frames(MaxFrames(0.15f));
        Check("S6", "door ramp is driven by the PMA clip", bus.Doors.IsAnimationDriven,
            $"state={bus.Doors.State} animation={bus.Doors.IsAnimationDriven} "
            + $"duration={bus.Doors.DurationSeconds:F2}s");

        await Frames(MaxFrames(0.45f));
        float openDisplacement = MaxSkinnedDisplacement(animated);
        long openUpdates = SkinnedPoseUpdates(animated);
        float rigidDelta = MaxOriginDelta(bindOrigins, MeshOrigins(animated));
        bool geometryMoved = openDisplacement - bindDisplacement > 0.001f
                             || openUpdates > bindUpdates
                             || rigidDelta > 0.001f;
        Check("S6", "door animation moves the visible door geometry", geometryMoved,
            $"skinned_displacement={openDisplacement:F3}m pose_updates={openUpdates - bindUpdates} "
            + $"rigid_delta={rigidDelta:F3}m fraction={bus.Doors.OpenFraction:F2}");

        if (captureCamera != null && !string.IsNullOrWhiteSpace(captureBase)) {
            await CaptureDoorPhaseAsync(captureCamera, bus, captureBase, "opening", animated);
        }

        bool fullyOpen = await WaitUntil(() => bus.Doors.State == DoorState.Open, MaxFrames(2f));
        Check("S6", "door reaches the fully-open state", fullyOpen,
            $"state={bus.Doors.State} fraction={bus.Doors.OpenFraction:F2}");
        float openBoneAngle = RigBoneAngle(player, 1);
        Check("S6", "open pose stays on the rig after the ramp completes", openBoneAngle > 45f,
            $"hinge_bone1_angle={openBoneAngle:F1}° (expected ~90°)");
        if (debugAnim) {
            DumpRigPoseChanges(player?.Rig, rigPoseBefore, animated, "doors open");
            DumpDoorRigValues(player, "doors-open");
        }
        if (captureCamera != null && !string.IsNullOrWhiteSpace(captureBase)) {
            await CaptureDoorPhaseAsync(captureCamera, bus, captureBase, "open", animated);
        }

        bool closeAccepted = bus.Doors.TryClose();
        Check("S6", "close request accepted after the open ramp", closeAccepted,
            $"state={bus.Doors.State} canClose={bus.Doors.CanClose}");
        await Frames(MaxFrames(0.15f));
        Check("S6", "closing ramp is driven by the PMA clip",
            bus.Doors.State == DoorState.Closing && bus.Doors.IsAnimationDriven,
            $"state={bus.Doors.State} animation={bus.Doors.IsAnimationDriven}");
        if (captureCamera != null && !string.IsNullOrWhiteSpace(captureBase)) {
            await CaptureDoorPhaseAsync(captureCamera, bus, captureBase, "closing", animated);
        }

        bool closed = await WaitUntil(() => bus.Doors.State == DoorState.Closed, MaxFrames(3f));
        Check("S6", "doors complete the animation-driven ramp and close", closed,
            $"state={bus.Doors.State} fraction={bus.Doors.OpenFraction:F2} "
            + $"animation={bus.Doors.IsAnimationDriven}");
        float closedBoneAngle = RigBoneAngle(player, 1);
        Check("S6", "closed pose is restored after the close ramp", closedBoneAngle < 8f,
            $"hinge_bone1_angle={closedBoneAngle:F1}° (expected ~0°)");
        if (captureCamera != null && !string.IsNullOrWhiteSpace(captureBase)) {
            await CaptureDoorPhaseAsync(captureCamera, bus, captureBase, "closed-again", animated);
            captureCamera.QueueFree();
        }

        bus.QueueFree();
        await Frames(2);
    }

    /// <summary>Captures the door-animation phases from a door-side view and a three-quarter front view.</summary>
    private async Task CaptureDoorPhaseAsync(Camera3D camera, VehicleController bus, string basePath,
        string phase, Node3D? animated) {
        Vector3 center = bus.GlobalPosition + new Vector3(0f, 1.2f, 2.0f);
        Vector3 doorCenter = bus.GlobalPosition + new Vector3(0f, 1.3f, 4.2f);
        (string Label, Vector3 Position, Vector3 Target)[] views = {
            ("side", bus.GlobalPosition + new Vector3(-10.5f, 2.3f, 2.0f), center),
            ("front", bus.GlobalPosition + new Vector3(-7.0f, 3.4f, 11.0f), center),
            ("close", bus.GlobalPosition + new Vector3(-6.5f, 1.9f, 4.6f), doorCenter),
            ("threequarter", bus.GlobalPosition + new Vector3(-9.0f, 2.4f, 8.5f), doorCenter),
        };
        foreach ((string label, Vector3 position, Vector3 target) in views) {
            camera.GlobalPosition = position;
            camera.LookAt(target, Vector3.Up);
            await Frames(MaxFrames(0.1f));
            string path = $"{basePath}.{phase}-{label}.png";
            Image image = GetViewport().GetTexture().GetImage();
            Error error = image.SavePng(path);
            GD.Print($"[S6] capture {phase}/{label}: {error} {path} "
                     + $"fraction={bus.Doors.OpenFraction:F2} "
                     + $"displacement={MaxSkinnedDisplacement(animated):F3}");
        }
    }

    /// <summary>Prints clip/rig/skin wiring for the door animation (env <c>BUSDRIVER_DOOR_ANIM_DEBUG=1</c>).</summary>
    private void DumpDoorAnimationDiagnostics(PmaAnimationPlayer? player, Node3D? animated) {
        if (player == null) {
            GD.Print("[S6dbg] no door_open player");
            return;
        }
        Animation? clip = player.Player.GetAnimation(PmaAnimationPlayer.AnimationName);
        GD.Print($"[S6dbg] pma={player.SourcePath} frames={player.Pma.Frames} channels={player.Pma.Bones} "
                 + $"duration={player.Pma.Duration:F3}s loop={player.Loop} rigBones={player.RigBoneCount} "
                 + $"rig={player.Rig?.Name.ToString() ?? "none"} tracks={clip?.GetTrackCount() ?? -1} "
                 + $"bones={player.Bones.Count}");
        if (clip != null) {
            int missing = 0;
            for (int t = 0; t < clip.GetTrackCount(); t++) {
                NodePath path = clip.TrackGetPath(t);
                Node3D? resolved = animated?.GetNodeOrNull<Node3D>(path);
                if (t % 3 == 0) {
                    GD.Print($"[S6dbg] track{t} {clip.TrackGetType(t)} path='{path}' "
                             + $"resolved={(resolved != null ? resolved.Name.ToString() : "MISSING")}");
                }
                if (resolved == null) {
                    missing++;
                }
            }
            GD.Print($"[S6dbg] missing track targets: {missing}/{clip.GetTrackCount()}");
        }
        for (int c = 0; c < player.Pma.ChannelBoneIndices.Length; c++) {
            int bone = player.Pma.ChannelBoneIndices[c];
            string name = bone >= 0 && bone < player.Bones.Names.Length ? player.Bones.Names[bone] : "?";
            GD.Print($"[S6dbg] channel{c} -> bone{bone} '{name}'");
        }
        // Raw clip range: how much does the animation itself move each channel?
        int lastFrame = Math.Max(0, (int)player.Pma.Frames - 1);
        for (int c = 0; c < player.Pma.Bones; c++) {
            var first = player.Pma.SampleAt(0, c);
            var last = player.Pma.SampleAt(lastFrame, c);
            float dot = (first.Rotation.W * last.Rotation.W) + (first.Rotation.X * last.Rotation.X)
                        + (first.Rotation.Y * last.Rotation.Y) + (first.Rotation.Z * last.Rotation.Z);
            float degrees = Mathf.RadToDeg(2f * Mathf.Acos(Mathf.Clamp(Mathf.Abs(dot), 0f, 1f)));
            float dx = last.Position.x - first.Position.x;
            float dy = last.Position.y - first.Position.y;
            float dz = last.Position.z - first.Position.z;
            float positionDelta = Mathf.Sqrt((dx * dx) + (dy * dy) + (dz * dz));
            GD.Print($"[S6dbg] sample c{c}: rot0=({first.Rotation.W:F3},{first.Rotation.X:F3},"
                     + $"{first.Rotation.Y:F3},{first.Rotation.Z:F3}) rotN=({last.Rotation.W:F3},"
                     + $"{last.Rotation.X:F3},{last.Rotation.Y:F3},{last.Rotation.Z:F3}) "
                     + $"angle0N={degrees:F2}deg posDelta0N={positionDelta:F4}");
        }
        if (animated != null) {
            CollectMeshes(animated);
            DumpMeshWorldBounds(animated.GetParent() as Node3D, animated);
        }

        void CollectMeshes(Node node) {
            if (node is PmgSkinnedMeshInstance skinned) {
                var skin = skinned.Skin;
                GD.Print($"[S6dbg] skinned '{skinned.Name}' boneCount={skin.BoneCount} verts={skin.VertexCount} "
                         + $"usedBindTable={skin.UsedBindTable} skinned={skin.SkinnedVertexCount} "
                         + $"weighted={skin.WeightedVertexCount} unskinned={skin.UnskinnedVertexCount} "
                         + $"maxInfluences={skin.MaxInfluencesUsed} "
                         + $"currentPoseMax={skinned.CurrentPoseMaxDisplacement:F4}");
                var counts = skin.VertexCountsPerBone();
                var parts = new List<string>();
                foreach (KeyValuePair<int, int> pair in counts) {
                    string boneName = pair.Key >= 0 && pair.Key < player.Bones.Names.Length
                        ? player.Bones.Names[pair.Key]
                        : "?";
                    parts.Add($"b{pair.Key}:{boneName}={pair.Value}v");
                }
                GD.Print($"[S6dbg] skinned '{skinned.Name}' bound={string.Join(", ", parts)}");
            }
            foreach (Node child in node.GetChildren()) {
                CollectMeshes(child);
            }
        }
    }

    /// <summary>Prints the world-space bounds of every mesh under the visual root (static + animated).</summary>
    private static void DumpMeshWorldBounds(Node3D? visualRoot, Node3D? animated) {
        if (visualRoot == null) {
            return;
        }
        GD.Print($"[S6dbg] visual mesh bounds (root='{visualRoot.Name}'):");
        Walk(visualRoot, false);

        void Walk(Node node, bool inAnimated) {
            bool isAnimated = inAnimated || node == animated;
            if (node is MeshInstance3D mesh && mesh.Mesh != null) {
                Aabb local = mesh.Mesh.GetAabb();
                Vector3 center = mesh.GlobalTransform * local.GetCenter();
                Vector3 size = (mesh.GlobalTransform.Basis * local.Size).Abs();
                string skin = mesh is PmgSkinnedMeshInstance skinned
                    ? $" skinVerts={skinned.Skin.VertexCount} posed={skinned.CurrentPoseMaxDisplacement:F3}"
                    : string.Empty;
                GD.Print($"[S6dbg]  mesh '{mesh.Name}' animated={isAnimated} "
                         + $"surf={mesh.Mesh.GetSurfaceCount()} "
                         + $"center=({center.X:F2},{center.Y:F2},{center.Z:F2}) "
                         + $"size=({size.X:F2},{size.Y:F2},{size.Z:F2}){skin}");
            }
            foreach (Node child in node.GetChildren()) {
                Walk(child, isAnimated);
            }
        }
    }

    /// <summary>Snapshots every rig node transform keyed by absolute node path.</summary>
    private static Dictionary<string, Transform3D> RigPose(Node3D? rig) {
        var pose = new Dictionary<string, Transform3D>();
        if (rig == null) {
            return pose;
        }
        Collect(rig);
        return pose;

        void Collect(Node node) {
            if (node is Node3D node3D) {
                pose[node3D.GetPath()] = node3D.Transform;
            }
            foreach (Node child in node.GetChildren()) {
                Collect(child);
            }
        }
    }

    /// <summary>Prints rig bones whose transform changed since <paramref name="before"/> and the pose displacement.</summary>
    private void DumpRigPoseChanges(Node3D? rig, Dictionary<string, Transform3D> before, Node3D? animated,
        string phase) {
        if (rig == null) {
            GD.Print($"[S6dbg] {phase}: no rig");
            return;
        }
        int changed = 0;
        foreach ((string path, Transform3D old) in before) {
            Node3D? node = rig.GetNodeOrNull<Node3D>(path);
            if (node == null) {
                continue;
            }
            Transform3D now = node.Transform;
            Quaternion delta = (now.Basis.Orthonormalized() * old.Basis.Orthonormalized().Transposed())
                .GetRotationQuaternion();
            float degrees = Mathf.RadToDeg(delta.GetAngle());
            float metres = (now.Origin - old.Origin).Length();
            if (degrees > 0.5f || metres > 0.001f) {
                changed++;
                GD.Print($"[S6dbg] {phase}: bone '{node.Name}' dRot={degrees:F1}deg dPos={metres:F3}");
            }
        }
        GD.Print($"[S6dbg] {phase}: {changed} rig bones changed");
        if (animated != null) {
            Collect(animated);
        }

        void Collect(Node node) {
            if (node is PmgSkinnedMeshInstance skinned) {
                GD.Print($"[S6dbg] {phase}: skinned '{skinned.Name}' "
                         + $"currentPoseMax={skinned.CurrentPoseMaxDisplacement:F4} "
                         + $"updates={skinned.PoseUpdateCount} skips={skinned.PoseSkipCount}");
            }
            foreach (Node child in node.GetChildren()) {
                Collect(child);
            }
        }
    }

    /// <summary>Prints each animated rig bone's actual node pose next to the clip's last-frame sample.</summary>
    private void DumpDoorRigValues(PmaAnimationPlayer? player, string phase) {
        if (player?.Rig == null) {
            GD.Print($"[S6dbg] {phase}: no rig");
            return;
        }
        GD.Print($"[S6dbg] {phase}: playing={player.Player.IsPlaying()} "
                 + $"anim='{player.Player.CurrentAnimation}' pos={player.Player.CurrentAnimationPosition:F2} "
                 + $"root='{player.Player.RootNode}'");
        int lastFrame = Math.Max(0, (int)player.Pma.Frames - 1);
        for (int c = 0; c < player.Pma.Bones; c++) {
            int bone = player.Pma.ChannelBoneIndices[c];
            Node3D? node = FindRigBone(player.Rig, bone);
            if (node == null) {
                continue;
            }
            var sample = player.Pma.SampleAt(lastFrame, c);
            Quaternion q = node.Quaternion;
            GD.Print($"[S6dbg] {phase}: c{c} bone{bone} nodeQ=({q.X:F2},{q.Y:F2},{q.Z:F2},{q.W:F2}) "
                     + $"nodeP=({node.Position.X:F2},{node.Position.Y:F2},{node.Position.Z:F2}) "
                     + $"sampleLastQ=({sample.Rotation.X:F2},{sample.Rotation.Y:F2},"
                     + $"{sample.Rotation.Z:F2},{sample.Rotation.W:F2}) "
                     + $"sampleLastP=({sample.Position.x:F2},{sample.Position.y:F2},{sample.Position.z:F2})");
        }
    }

    private static Node3D? FindRigBone(Node root, int bone) {
        foreach (Node child in root.GetChildren()) {
            if (child is Node3D node3D && node3D.Name == $"Bone{bone}") {
                return node3D;
            }
            Node3D? nested = FindRigBone(child, bone);
            if (nested != null) {
                return nested;
            }
        }
        return null;
    }

    /// <summary>Angle (degrees) between the rig node of <paramref name="bone"/> and its bind rotation.</summary>
    private static float RigBoneAngle(PmaAnimationPlayer? player, int bone) {
        Node3D? node = player?.Rig != null ? FindRigBone(player.Rig, bone) : null;
        if (node == null) {
            return -1f;
        }

        Quaternion q = node.Quaternion.Normalized();
        return Mathf.RadToDeg(2f * Mathf.Acos(Mathf.Clamp(Mathf.Abs(q.W), 0f, 1f)));
    }

    private static float MaxSkinnedDisplacement(Node3D? animated) {
        float max = 0f;
        if (animated == null) {
            return max;
        }
        Collect(animated);
        return max;

        void Collect(Node node) {
            if (node is PmgSkinnedMeshInstance skinned) {
                max = Mathf.Max(max, skinned.MaxDisplacementFromBind);
            }
            foreach (Node child in node.GetChildren()) {
                Collect(child);
            }
        }
    }

    private static long SkinnedPoseUpdates(Node3D? animated) {
        long updates = 0;
        if (animated == null) {
            return updates;
        }
        Collect(animated);
        return updates;

        void Collect(Node node) {
            if (node is PmgSkinnedMeshInstance skinned) {
                updates += skinned.PoseUpdateCount;
            }
            foreach (Node child in node.GetChildren()) {
                Collect(child);
            }
        }
    }

    private static Dictionary<string, Vector3> MeshOrigins(Node3D? animated) {
        var origins = new Dictionary<string, Vector3>();
        if (animated == null) {
            return origins;
        }
        Collect(animated);
        return origins;

        void Collect(Node node) {
            if (node is MeshInstance3D mesh && node is not PmgSkinnedMeshInstance) {
                origins[mesh.GetPath()] = mesh.GlobalTransform.Origin;
            }
            foreach (Node child in node.GetChildren()) {
                Collect(child);
            }
        }
    }

    private static float MaxOriginDelta(Dictionary<string, Vector3> before, Dictionary<string, Vector3> after) {
        float max = 0f;
        foreach (var pair in before) {
            if (after.TryGetValue(pair.Key, out Vector3 now)) {
                max = Mathf.Max(max, (now - pair.Value).Length());
            }
        }
        return max;
    }

    // ---- S7: debug door interlock mode ----------------------------------------------------

    private async Task RunS7DebugInterlockAsync() {
        GD.Print("---- S7: debug door interlock mode ----");

        VehicleDoorSystem doors = _vehicle.Doors;
        Check("S7", "debug flag wiring (export/env → door system)", doors.InterlockDisabled == _vehicle.DebugNoDoorInterlock,
            $"doors.InterlockDisabled={doors.InterlockDisabled} controller.DebugNoDoorInterlock={_vehicle.DebugNoDoorInterlock}");

        if (!doors.InterlockDisabled) {
            doors.InterlockDisabled = true;
            _vehicle.DebugNoDoorInterlock = true;
        }

        Check("S7", "debug mode: CanOpen while driving without parking brake",
            doors.CanOpen && doors.InterlockDisabled,
            $"canOpen={doors.CanOpen} disabled={doors.InterlockDisabled}");

        // (a) Open the doors while the bus is rolling, then keep driving with them open.
        _input.Handbrake = 0f;
        _input.Brake = 0f;
        _input.Throttle = 1f;
        bool rolled = await WaitUntil(() => _vehicle.SpeedKmh > 5f, MaxFrames(8f));
        bool openedWhileMoving = doors.CanOpen && doors.TryOpen();
        Check("S7", "debug mode allows opening the doors while moving", rolled && openedWhileMoving,
            $"speed={_vehicle.SpeedKmh:F1}km/h opened={openedWhileMoving} canOpen={doors.CanOpen}");
        await WaitUntil(() => doors.State == DoorState.Open, MaxFrames(2f));

        Check("S7", "debug mode: CanDriveAway with doors open",
            doors.CanDriveAway && doors.State == DoorState.Open,
            $"canDriveAway={doors.CanDriveAway} state={doors.State} fraction={doors.OpenFraction:F2}");
        Check("S7", "debug mode: ClampThrottle passes through",
            Mathf.IsEqualApprox(doors.ClampThrottle(0.7f), 0.7f),
            $"clamped={doors.ClampThrottle(0.7f):F2} requested=0.70");

        _input.Throttle = 1f;
        await Frames(10);
        Check("S7", "debug mode: throttle is not cut with doors open", _vehicle.Input.Throttle > 0.5f,
            $"Input.Throttle={_vehicle.Input.Throttle:F2} (scripted=1.00) doors={doors.State}");
        float startSpeed = _vehicle.SpeedKmh;
        await Frames(MaxFrames(1f));
        Check("S7", "debug mode: bus actually pulls away with doors open",
            _vehicle.SpeedKmh > startSpeed + 2f,
            $"speed {startSpeed:F2}->{_vehicle.SpeedKmh:F2}km/h");

        // (b) Restore the interlock: the throttle cut and the drive-away block must come back.
        doors.InterlockDisabled = false;
        _vehicle.DebugNoDoorInterlock = false;
        _input.Throttle = 1f;
        await Frames(10);
        Check("S7", "interlock restored: throttle is cut again with doors open",
            _vehicle.Input.Throttle <= 0.01f && !doors.CanDriveAway,
            $"Input.Throttle={_vehicle.Input.Throttle:F2} canDriveAway={doors.CanDriveAway} state={doors.State}");

        // (c) The env-var path: a fresh controller must pick up BUSDRIVER_DEBUG_NO_DOOR_INTERLOCK=1.
        System.Environment.SetEnvironmentVariable("BUSDRIVER_DEBUG_NO_DOOR_INTERLOCK", "1");
        var probe = new VehicleController {
            Name = "DebugEnvProbe",
            Preset = VehiclePresetFactory.CityBus2Axle(),
            ReadPlayerInput = false,
            AutoBuild = true,
        };
        probe.Position = new Vector3(0f, 0f, -140f);
        AddChild(probe);
        await Frames(MaxFrames(0.2f));
        bool envApplied = probe.DebugNoDoorInterlock && probe.Doors.InterlockDisabled && probe.Doors.CanDriveAway;
        string envDetail = $"controller={probe.DebugNoDoorInterlock} doors={probe.Doors.InterlockDisabled} "
                           + $"canDriveAway={probe.Doors.CanDriveAway}";
        probe.QueueFree();
        System.Environment.SetEnvironmentVariable("BUSDRIVER_DEBUG_NO_DOOR_INTERLOCK", null);
        await Frames(2);
        Check("S7", "BUSDRIVER_DEBUG_NO_DOOR_INTERLOCK=1 enables the debug mode", envApplied, envDetail);

        // Leave the vehicle stopped, doors closed.
        _input.Throttle = 0f;
        _input.Brake = 1f;
        await WaitUntil(() => _vehicle.SpeedKmh < 0.2f, MaxFrames(15f));
        _input.Brake = 0f;
        _input.Handbrake = 1f;
        doors.TryClose();
        await WaitUntil(() => doors.State == DoorState.Closed, MaxFrames(3f));
        _input.Handbrake = 0f;
    }

    // ---- S8: keyboard pedal ramp ------------------------------------------------------------

    /// <summary>
    /// S8: keyboard driving must feel like pedals. The keys are digital, so a press builds travel
    /// gradually and stops short of full — otherwise every press is a full-throttle launch or an
    /// emergency brake. The boost modifier (Shift) ramps faster and allows 100%, releasing the key
    /// returns the pedal gradually, and real gamepad trigger travel bypasses the ramp.
    /// </summary>
    private async Task RunS8PedalRampAsync() {
        KeyboardPedalRamp ramp = KeyboardPedalRamp.CreateDefault();
        KeyboardPedalTuning throttle = ramp.Tuning(PedalAxis.Throttle);
        KeyboardPedalTuning brake = ramp.Tuning(PedalAxis.Brake);
        KeyboardPedalTuning clutch = ramp.Tuning(PedalAxis.Clutch);

        // A fresh key press never jumps straight to full travel.
        float firstFrame = ramp.Step(PedalAxis.Throttle, pressed: true, boost: false, _dt);
        Check("S8", "keyboard throttle starts gradually", firstFrame > 0f && firstFrame < 0.1f,
            $"after 1 frame={firstFrame:F3}");

        float afterSixFrames = firstFrame;
        for (int i = 0; i < 5; i++) {
            afterSixFrames = ramp.Step(PedalAxis.Throttle, pressed: true, boost: false, _dt);
        }
        Check("S8", "keyboard throttle keeps building", afterSixFrames > 0.05f && afterSixFrames < 0.2f,
            $"after 6 frames={afterSixFrames:F3} limit={throttle.RegularTravelLimit:F2}");

        // Holding the key settles at the regular limit, never at 1.
        float held = afterSixFrames;
        for (int i = 0; i < MaxFrames(2f); i++) {
            held = ramp.Step(PedalAxis.Throttle, pressed: true, boost: false, _dt);
        }
        Check("S8", "regular keyboard throttle stops short of full travel",
            Mathf.IsEqualApprox(held, throttle.RegularTravelLimit) && held < 0.999f,
            $"held={held:F3} limit={throttle.RegularTravelLimit:F2}");

        // Shift boost fills the pedal (and ramps faster).
        float boosted = held;
        for (int i = 0; i < MaxFrames(1f); i++) {
            boosted = ramp.Step(PedalAxis.Throttle, pressed: true, boost: true, _dt);
        }
        Check("S8", "boost lets the keyboard pedal reach 100%", Mathf.IsEqualApprox(boosted, 1f),
            $"boosted={boosted:F3} pressRate={throttle.PressRate * throttle.BoostRateMultiplier:F2}/s");

        // Letting go of Shift while still holding the key relaxes back to the regular limit.
        float relaxed = boosted;
        for (int i = 0; i < MaxFrames(0.5f); i++) {
            relaxed = ramp.Step(PedalAxis.Throttle, pressed: true, boost: false, _dt);
        }
        Check("S8", "releasing boost relaxes to the regular limit",
            Mathf.IsEqualApprox(relaxed, throttle.RegularTravelLimit), $"relaxed={relaxed:F3}");

        // Releasing the key is gradual, then settles at zero.
        float releaseFirstFrame = ramp.Step(PedalAxis.Throttle, pressed: false, boost: false, _dt);
        Check("S8", "released keyboard pedal falls gradually", releaseFirstFrame > 0.5f,
            $"after 1 frame={releaseFirstFrame:F3}");
        float released = releaseFirstFrame;
        for (int i = 0; i < MaxFrames(1f); i++) {
            released = ramp.Step(PedalAxis.Throttle, pressed: false, boost: false, _dt);
        }
        Check("S8", "released keyboard pedal returns to zero", released <= 0.0001f, $"released={released:F3}");

        // The service brake key alone must not become a full-pressure panic stop.
        float brakeHeld = 0f;
        for (int i = 0; i < MaxFrames(2f); i++) {
            brakeHeld = ramp.Step(PedalAxis.Brake, pressed: true, boost: false, _dt);
        }
        Check("S8", "regular keyboard braking stops short of full pressure",
            Mathf.IsEqualApprox(brakeHeld, brake.RegularTravelLimit) && brakeHeld < 0.8f,
            $"held={brakeHeld:F3} limit={brake.RegularTravelLimit:F2}");

        // The clutch key alone must still disengage past the physical bite point (0.35 in AmtModel).
        float clutchHeld = 0f;
        for (int i = 0; i < MaxFrames(2f); i++) {
            clutchHeld = ramp.Step(PedalAxis.Clutch, pressed: true, boost: false, _dt);
        }
        Check("S8", "regular clutch travel still disengages the clutch",
            Mathf.IsEqualApprox(clutchHeld, clutch.RegularTravelLimit) && clutchHeld > 0.5f,
            $"held={clutchHeld:F3} limit={clutch.RegularTravelLimit:F2}");

        // Gamepad trigger travel is analog: it bypasses the ramp completely.
        ramp.TrackAnalog(PedalAxis.Throttle, 0.42f);
        Check("S8", "analog gamepad travel bypasses the ramp",
            Mathf.IsEqualApprox(ramp.Value(PedalAxis.Throttle), 0.42f),
            $"analog={ramp.Value(PedalAxis.Throttle):F3}");

        ramp.Reset();
        bool resetClean = ramp.Value(PedalAxis.Throttle) <= 0.0001f
                          && ramp.Value(PedalAxis.Brake) <= 0.0001f
                          && ramp.Value(PedalAxis.Clutch) <= 0.0001f;
        Check("S8", "ramp reset releases every pedal", resetClean,
            $"values={ramp.Value(PedalAxis.Throttle):F3}/{ramp.Value(PedalAxis.Brake):F3}/{ramp.Value(PedalAxis.Clutch):F3}");

        // Real InputMap wiring: Shift boosts pedals, trailer attach moved off Shift to J.
        bool boostBound = ActionHasPhysicalKey(GodotVehicleInputSource.PedalBoostAction, Key.Shift);
        Check("S8", "pedal boost action is bound to Shift", boostBound,
            $"action={GodotVehicleInputSource.PedalBoostAction} exists={InputMap.HasAction(GodotVehicleInputSource.PedalBoostAction)} bound={boostBound}");

        bool rapidMoved = ActionHasPhysicalKey("rapid_action", Key.J)
                          && !ActionHasPhysicalKey("rapid_action", Key.Shift);
        Check("S8", "trailer attach no longer shares the Shift key", rapidMoved,
            $"rapid_action J={ActionHasPhysicalKey("rapid_action", Key.J)} shift={ActionHasPhysicalKey("rapid_action", Key.Shift)}");

        // Integration: the real input source ramps a held pedal action through Godot's input state.
        // (Headless builds do not dispatch synthetic InputEventKey events into the action state, so
        // the test drives the action state directly — the source still reads it through
        // Input.GetActionStrength / IsActionPressed exactly like a real key press.)
        var source = new GodotVehicleInputSource();
        var probeInput = new VehicleInputState();
        var probeCommands = new VehicleCommandState();
        try {
            source.Poll(probeInput, probeCommands, _dt);
            float idle = probeInput.Throttle;
            PressAction("throttle", true);
            float ramped = 0f;
            for (int i = 0; i < 3; i++) {
                source.Poll(probeInput, probeCommands, _dt);
                ramped = probeInput.Throttle;
            }
            Check("S8", "input source ramps a held throttle key",
                idle <= 0.0001f && ramped > 0f && ramped < 0.2f,
                $"idle={idle:F3} after3frames={ramped:F3}");

            float capped = ramped;
            for (int i = 0; i < MaxFrames(2f); i++) {
                source.Poll(probeInput, probeCommands, _dt);
                capped = probeInput.Throttle;
            }
            Check("S8", "input source caps plain keyboard throttle",
                Mathf.IsEqualApprox(capped, throttle.RegularTravelLimit), $"capped={capped:F3}");

            PressAction(GodotVehicleInputSource.PedalBoostAction, true);
            float boostedInput = capped;
            for (int i = 0; i < MaxFrames(1f); i++) {
                source.Poll(probeInput, probeCommands, _dt);
                boostedInput = probeInput.Throttle;
            }
            Check("S8", "input source boost reaches full throttle", Mathf.IsEqualApprox(boostedInput, 1f),
                $"boosted={boostedInput:F3}");

            PressAction("throttle", false);
            PressAction(GodotVehicleInputSource.PedalBoostAction, false);
            source.Poll(probeInput, probeCommands, _dt);
            float releasing = probeInput.Throttle;
            float settled = releasing;
            for (int i = 0; i < MaxFrames(1f); i++) {
                source.Poll(probeInput, probeCommands, _dt);
                settled = probeInput.Throttle;
            }
            Check("S8", "input source releases the throttle gradually",
                releasing > 0.5f && settled <= 0.0001f,
                $"after1frame={releasing:F3} settled={settled:F3}");
        } finally {
            PressAction("throttle", false);
            PressAction(GodotVehicleInputSource.PedalBoostAction, false);
        }

        await Frames(1);
    }

    // ---- S9: rear-view mirrors ------------------------------------------------------------

    /// S9: the M2-23 mirror rig. The panes follow the original <c>ghud.sii</c> PIP geometry; the
    /// cameras are placed from the body AABB (never a hard-coded width) and look backwards; the cvar,
    /// the F9 action and scene suppression all gate the panes *and* the render targets; and the main
    /// viewport keeps its own camera.
    private async Task RunS9MirrorsAsync() {
        GD.Print("---- S9: rear-view mirrors ----");

        ConsoleCvarStore? store = DebugConsole.Instance?.Session?.Cvars;
        ConsoleSession? session = DebugConsole.Instance?.Session;
        int savedCvar = store?.GetInt(VehicleMirrorRig.CvarName) ?? 0;
        // Deterministic starting point: F9 override off, no indicator/hazard active.
        store?.SetString(VehicleMirrorRig.CvarName, "0", out _);
        _vehicle.Lights.SetIndicators(false, false);
        _vehicle.Lights.SetHazard(false);

        var mainCamera = new Camera3D {
            Name = "S9MainCamera",
            Position = new Vector3(0f, 4f, -14f),
            Current = true,
        };
        AddChild(mainCamera);
        await ProcessFrames(2);

        var rig = new VehicleMirrorRig { Name = "S9Mirrors", Target = _vehicle };
        AddChild(rig);
        await ProcessFrames(8);

        Check("S9", "mirror HUD built both panes",
            GodotObject.IsInstanceValid(rig.Hud)
            && rig.LeftPane.Size.X >= 200f && rig.LeftPane.Size.Y >= 400f
            && rig.RightPane.Size.X >= 200f && rig.RightPane.Size.Y >= 400f,
            $"layer={rig.Hud.Layer} left={(int)rig.LeftPane.Size.X}x{(int)rig.LeftPane.Size.Y} "
            + $"right={(int)rig.RightPane.Size.X}x{(int)rig.RightPane.Size.Y} showing={rig.Showing}");

        // Default (2026-11-29): g_show_mirrors=0 and no turn signal -> both panes hidden and both
        // render targets disabled, so a stationary or straight-driving bus pays zero mirror cost.
        Check("S9", "mirrors are off by default (no F9, no indicator)",
            !rig.Showing && !rig.Hud.Visible && !rig.LeftVisible && !rig.RightVisible
            && rig.LeftViewport.RenderTargetUpdateMode == SubViewport.UpdateMode.Disabled
            && rig.RightViewport.RenderTargetUpdateMode == SubViewport.UpdateMode.Disabled,
            $"showing={rig.Showing} left={rig.LeftVisible} right={rig.RightVisible} "
            + $"modes={rig.LeftViewport.RenderTargetUpdateMode}/{rig.RightViewport.RenderTargetUpdateMode}");

        // g_show_mirrors is session-only: an old F9-written "1" in config.cfg must not win on load,
        // and F9 itself must not write the value back (that was the "mirrors on every launch" bug).
        var mirrorCvar = store?.Find(VehicleMirrorRig.CvarName);
        Check("S9", "g_show_mirrors is a session-only cvar",
            mirrorCvar != null && !mirrorCvar.Saved,
            $"found={mirrorCvar != null} saved={mirrorCvar?.Saved} default={mirrorCvar?.DefaultValue}");

        int storeBeforeF9 = store?.GetInt(VehicleMirrorRig.CvarName) ?? -1;
        bool dirtyBeforeF9 = session?.Dirty ?? false;
        bool f9Visible = rig.ToggleVisible();
        await ProcessFrames(4);
        int storeAfterF9 = store?.GetInt(VehicleMirrorRig.CvarName) ?? -1;
        Check("S9", "F9 opens both panes without persisting the cvar",
            f9Visible && rig.LeftVisible && rig.RightVisible && rig.Hud.Visible
            && storeAfterF9 == storeBeforeF9 && (session?.Dirty ?? false) == dirtyBeforeF9,
            $"storeBefore={storeBeforeF9} storeAfter={storeAfterF9} dirty={dirtyBeforeF9}->"
            + $"{session?.Dirty} visible={f9Visible} left={rig.LeftVisible} right={rig.RightVisible}");
        rig.ToggleVisible();
        await ProcessFrames(4);

        // base/autoexec.cfg replays `exec /home/config.cfg` as console lines; an old written
        // `uset g_show_mirrors 1` must not re-enable the mirrors through that path.
        session?.Execute($"uset {VehicleMirrorRig.CvarName} \"1\"", ConsoleSource.ExecFile);
        await ProcessFrames(2);
        Check("S9", "config replay (exec) cannot re-enable mirrors",
            (store?.GetInt(VehicleMirrorRig.CvarName) ?? -1) == 0 && !rig.Showing,
            $"cvar={store?.GetInt(VehicleMirrorRig.CvarName)} showing={rig.Showing}");

        // The panes must keep the ghud.sii 172:330 aspect (no stretch on 16:9 / 21:9).
        float paneAspect = rig.LeftPane.Size.X / Mathf.Max(rig.LeftPane.Size.Y, 1f);
        Check("S9", "pane keeps the ghud.sii 172:330 aspect ratio",
            Mathf.Abs(paneAspect - 172f / 330f) < 0.01f,
            $"aspect={paneAspect:F3} target={172f / 330f:F3} size={(int)rig.LeftPane.Size.X}x{(int)rig.LeftPane.Size.Y}");

        Check("S9", "each pane renders its own viewport camera",
            rig.LeftViewport.Size.X > 0 && rig.RightViewport.Size.X > 0
            && rig.LeftViewport.GetChildCount() > 0 && rig.RightViewport.GetChildCount() > 0,
            $"sizes={rig.LeftViewport.Size}/{rig.RightViewport.Size} showing={rig.Showing}");

        // Cost ladder: the shipped default is the alternating step (one pane per frame, ≈0.67 ms).
        int paneW = Mathf.Max((int)rig.LeftPane.Size.X, 1);
        int paneH = Mathf.Max((int)rig.LeftPane.Size.Y, 1);
        Check("S9", "default quality is the alternating step",
            rig.Quality == VehicleMirrorRig.MirrorQuality.Alternate
            && Mathf.IsEqualApprox(rig.QualityResolutionScale, 1f)
            && Mathf.Abs(rig.LeftViewport.Size.X - paneW) <= 1
            && Mathf.Abs(rig.LeftViewport.Size.Y - paneH) <= 1,
            $"quality={rig.Quality} scale={rig.QualityResolutionScale:F2} "
            + $"viewport={rig.LeftViewport.Size} pane={paneW}x{paneH}");

        Check("S9", "left camera on physical +X, right on -X",
            rig.LeftCameraLocalPosition.X > 1f && rig.RightCameraLocalPosition.X < -1f,
            $"left={Format(rig.LeftCameraLocalPosition)} right={Format(rig.RightCameraLocalPosition)}");

        float halfWidth = rig.BodyHalfWidth;
        float leftBeyond = rig.LeftCameraLocalPosition.X - halfWidth;
        float rightBeyond = -rig.RightCameraLocalPosition.X - halfWidth;
        Check("S9", "mirror cameras sit outside the body AABB width",
            halfWidth > 0.5f && leftBeyond > 0f && rightBeyond > 0f,
            $"halfWidth={halfWidth:F3} leftBeyond={leftBeyond:F3} rightBeyond={rightBeyond:F3}");

        Basis vehicleBasis = _vehicle.GlobalBasis;
        float leftDot = rig.LeftCamera.GlobalBasis.Z.Dot(vehicleBasis.Z);
        float rightDot = rig.RightCamera.GlobalBasis.Z.Dot(vehicleBasis.Z);
        Check("S9", "mirror cameras look backwards",
            leftDot > 0.85f && rightDot > 0.85f,
            $"leftDot={leftDot:F3} rightDot={rightDot:F3} (camera +Z = view direction)");

        VehicleCameraBounds.TryGetLocalBounds(_vehicle, out Aabb bounds);
        bool nearFront = rig.LeftCameraLocalPosition.Z > bounds.Position.Z + bounds.Size.Z * 0.5f;
        bool atHeight = rig.LeftCameraLocalPosition.Y > bounds.Position.Y + bounds.Size.Y * 0.35f;
        Check("S9", "mirror cameras sit near the front, above the body centre line",
            nearFront && atHeight,
            $"z={rig.LeftCameraLocalPosition.Z:F2} (front={bounds.End.Z:F2}) "
            + $"y={rig.LeftCameraLocalPosition.Y:F2} (top={bounds.End.Y:F2})");

        Check("S9", "APPROX horizontal flip is applied to the pane texture",
            rig.LeftTexture.FlipH && rig.RightTexture.FlipH,
            $"flipH={rig.LeftTexture.FlipH}/{rig.RightTexture.FlipH} (original mirror:true flip rule unknown)");

        Check("S9", "mirror layer stays below the V5 gauge, HUD and overlays",
            rig.Hud.Layer == VehicleMirrorRig.HudLayer
            && rig.Hud.Layer < VehicleInfoCard.CardLayer
            && VehicleInfoCard.CardLayer < 10
            && rig.Hud.Layer < 130,
            $"mirror={rig.Hud.Layer} card={VehicleInfoCard.CardLayer} hud=10 overlays=130/140/150");

        Check("S9", "F9 toggle action is bound",
            ActionHasPhysicalKey(VehicleMirrorRig.ToggleAction, VehicleMirrorRig.ToggleKey),
            $"action={VehicleMirrorRig.ToggleAction} key={VehicleMirrorRig.ToggleKey}");

        // Left turn signal -> the left pane only (single side renders every frame).
        _vehicle.Lights.SetIndicators(true, false);
        await ProcessFrames(4);
        Check("S9", "left indicator opens only the left pane",
            rig.LeftVisible && !rig.RightVisible && rig.Hud.Visible
            && rig.LeftViewport.RenderTargetUpdateMode == SubViewport.UpdateMode.Always
            && rig.RightViewport.RenderTargetUpdateMode == SubViewport.UpdateMode.Disabled,
            $"left={rig.LeftVisible} right={rig.RightVisible} "
            + $"modes={rig.LeftViewport.RenderTargetUpdateMode}/{rig.RightViewport.RenderTargetUpdateMode}");

        // Hazard -> both panes.
        _vehicle.Lights.SetHazard(true);
        await ProcessFrames(4);
        Check("S9", "hazard lights open both panes",
            rig.LeftVisible && rig.RightVisible && rig.Hud.Visible
            && rig.LeftPane.Visible && rig.RightPane.Visible,
            $"left={rig.LeftVisible} right={rig.RightVisible} hazard={_vehicle.Lights.Hazard}");

        // Explicit console `uset g_show_mirrors 1` (user choice, session-only) -> both panes.
        _vehicle.Lights.SetHazard(false);
        _vehicle.Lights.SetIndicators(false, false);
        session?.Execute($"uset {VehicleMirrorRig.CvarName} 1");
        await ProcessFrames(4);
        Check("S9", "explicit uset g_show_mirrors=1 opens both panes",
            rig.LeftVisible && rig.RightVisible && rig.Hud.Visible
            && (rig.LeftViewport.RenderTargetUpdateMode != SubViewport.UpdateMode.Disabled
                || rig.RightViewport.RenderTargetUpdateMode != SubViewport.UpdateMode.Disabled),
            $"left={rig.LeftVisible} right={rig.RightVisible} modes="
            + $"{rig.LeftViewport.RenderTargetUpdateMode}/{rig.RightViewport.RenderTargetUpdateMode}");

        // Removing the explicit value with no signal falls back to hidden/zero render.
        session?.Execute($"uset {VehicleMirrorRig.CvarName} 0");
        await ProcessFrames(4);
        Check("S9", "clearing g_show_mirrors falls back to hidden",
            !rig.Showing && !rig.Hud.Visible && !rig.LeftVisible && !rig.RightVisible
            && rig.LeftViewport.RenderTargetUpdateMode == SubViewport.UpdateMode.Disabled
            && rig.RightViewport.RenderTargetUpdateMode == SubViewport.UpdateMode.Disabled,
            $"showing={rig.Showing} modes={rig.LeftViewport.RenderTargetUpdateMode}/"
            + $"{rig.RightViewport.RenderTargetUpdateMode}");

        // Quality ladder still applies while both sides are visible via the override.
        store?.SetString(VehicleMirrorRig.CvarName, "1", out _);
        rig.Quality = VehicleMirrorRig.MirrorQuality.HalfRes;
        await ProcessFrames(4);
        int halfW = Mathf.Max((int)(paneW * 0.5f), 1);
        int halfH = Mathf.Max((int)(paneH * 0.5f), 1);
        Check("S9", "half-res quality renders both panes at half size",
            rig.LeftViewport.Size.X == halfW && rig.LeftViewport.Size.Y == halfH
            && rig.LeftViewport.RenderTargetUpdateMode == SubViewport.UpdateMode.Always
            && rig.RightViewport.RenderTargetUpdateMode == SubViewport.UpdateMode.Always,
            $"viewport={rig.LeftViewport.Size} expected={halfW}x{halfH} "
            + $"modes={rig.LeftViewport.RenderTargetUpdateMode}/{rig.RightViewport.RenderTargetUpdateMode}");

        rig.Quality = VehicleMirrorRig.MirrorQuality.Alternate;
        await ProcessFrames(4);
        bool oneSide = (rig.LeftViewport.RenderTargetUpdateMode == SubViewport.UpdateMode.Always
                        && rig.RightViewport.RenderTargetUpdateMode == SubViewport.UpdateMode.Disabled)
                       || (rig.LeftViewport.RenderTargetUpdateMode == SubViewport.UpdateMode.Disabled
                           && rig.RightViewport.RenderTargetUpdateMode == SubViewport.UpdateMode.Always);
        Check("S9", "alternate quality updates one pane per frame",
            oneSide && rig.LeftVisible && rig.RightVisible,
            $"left={rig.LeftViewport.RenderTargetUpdateMode} right={rig.RightViewport.RenderTargetUpdateMode}");

        // Scene-side suppression (result / high-score) behaves like the pause gate.
        rig.Suppressed = true;
        await ProcessFrames(4);
        bool suppressedHidden = !rig.Hud.Visible
                                && rig.LeftViewport.RenderTargetUpdateMode == SubViewport.UpdateMode.Disabled
                                && rig.RightViewport.RenderTargetUpdateMode == SubViewport.UpdateMode.Disabled;
        rig.Suppressed = false;
        await ProcessFrames(4);
        Check("S9", "scene suppression hides mirrors until cleared",
            suppressedHidden && rig.Hud.Visible && rig.Showing,
            $"suppressedHidden={suppressedHidden} restored={rig.Hud.Visible}");

        // Pause menu (Esc) pauses the SceneTree; the rig runs at ProcessMode=Always and must hide
        // itself so no mirror pass is submitted behind the pause overlay.
        GetTree().Paused = true;
        await ProcessFrames(3);
        bool pausedHidden = !rig.Hud.Visible
                            && rig.LeftViewport.RenderTargetUpdateMode == SubViewport.UpdateMode.Disabled
                            && rig.RightViewport.RenderTargetUpdateMode == SubViewport.UpdateMode.Disabled;
        GetTree().Paused = false;
        await ProcessFrames(3);
        Check("S9", "tree pause hides mirrors and stops rendering",
            pausedHidden && rig.Hud.Visible && rig.Showing,
            $"pausedHidden={pausedHidden} restored={rig.Hud.Visible}");

        Check("S9", "main viewport camera is untouched by the mirror rig",
            GetViewport().GetCamera3D() == mainCamera
            && rig.LeftCamera.Current
            && rig.RightCamera.Current,
            $"mainCurrent={GetViewport().GetCamera3D()?.Name} leftInSub={rig.LeftCamera.Current}");

        store?.SetString(VehicleMirrorRig.CvarName, savedCvar.ToString(), out _);
        _vehicle.Lights.SetIndicators(false, false);
        _vehicle.Lights.SetHazard(false);
        rig.QueueFree();
        mainCamera.QueueFree();
        await Frames(2);
    }

    private static string Format(Vector3 v) => $"({v.X:F2}, {v.Y:F2}, {v.Z:F2})";


    private static bool ActionHasPhysicalKey(string action, Key key) {
        if (!InputMap.HasAction(action)) {
            return false;
        }

        foreach (InputEvent @event in InputMap.ActionGetEvents(action)) {
            if (@event is InputEventKey keyEvent && keyEvent.PhysicalKeycode == key) {
                return true;
            }
        }

        return false;
    }

    /// <summary>Presses/releases an InputMap action in the input state (headless-safe).</summary>
    private static void PressAction(string action, bool pressed) {
        if (pressed) {
            Input.ActionPress(action, 1f);
        } else {
            Input.ActionRelease(action);
        }
    }

    // ---- frame helpers --------------------------------------------------------------------

    private int MaxFrames(float seconds) => Mathf.Max(1, Mathf.CeilToInt(seconds / _dt));

    private async Task Frames(int count) {
        for (int i = 0; i < count; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame);
        }
    }

    private async Task ProcessFrames(int count) {
        for (int i = 0; i < count; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }
    }

    private async Task<bool> WaitUntil(Func<bool> condition, int maxFrames) {
        for (int i = 0; i < maxFrames; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame);
            if (condition()) {
                return true;
            }
        }

        return false;
    }

    // ---- result bookkeeping ---------------------------------------------------------------

    private void Check(string id, string name, bool ok, string detail) {
        if (ok) {
            _passed++;
            GD.Print($"[{id}] {name}: PASS ({detail})");
        } else {
            RecordFailure(id, name, detail);
        }
    }

    private void RecordFailure(string id, string name, string detail) {
        _failures.Add($"[{id}] {name}: {detail}");
        GD.PrintErr($"[{id}] {name}: FAIL ({detail})");
    }

    private void Finish() {
        if (_finished) {
            return;
        }

        _finished = true;
        GD.Print("--------------------------------------------------");
        if (_failures.Count == 0) {
            GD.Print($"VehicleSystemsTest PASS ({_passed} checks)");
        } else {
            GD.PrintErr($"VehicleSystemsTest FAIL ({_failures.Count} failed / {_passed + _failures.Count} checks)");
            foreach (string failure in _failures) {
                GD.PrintErr($"  FAILED {failure}");
            }
        }

        // Quitting while native Godot.Collections finalizers are still pending can crash the
        // process on shutdown and corrupt the exit code, so force a GC first (as in the other tests).
        System.GC.Collect();
        System.GC.WaitForPendingFinalizers();
        GetTree().Quit(_failures.Count == 0 ? 0 : 1);
    }
}
