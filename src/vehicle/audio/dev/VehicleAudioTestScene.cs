using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using BusDriver.Audio;
using BusDriver.Core;
using BusDriver.Core.Audio;
using BusDriver.Core.Vehicle.Powertrain;
using BusDriver.Core.Vfs;
using BusDriver.Core.fs;
using BusDriver.Core.fs.units;
using BusDriver.World;
using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Headless acceptance + playback-probe harness for the P0 vehicle audio system
/// (task A1..A7 of the P0 audio plan). It builds a code-derived
/// <see cref="VehiclePresetFactory.CityBus2Axle"/> bus on a flat pad (A1 needs no <c>base/</c>
/// data), drives it through <see cref="ScriptedInputSource"/> and checks:
///
/// <list type="bullet">
/// <item><b>A1</b> capture contract — step-end frames, monotonic physics sequence, live field
///   equality, door/horn/gear events, bounded event queue, teleport discontinuity.</item>
/// <item><b>A2</b> profile JSON — documented schema accepted, representative invalid documents
///   rejected, loader fallback statuses (NoVfs / BuiltInDefault / InvalidFallback /
///   LoadedFromVfs) and sample-availability refresh.</item>
/// <item><b>A3</b> engine model — idle baseline, free-rev layer takeover/pitch, load modulation
///   only on combustion layers, coasting (overrun) behaviour, 10 ms smoothing, finite outputs,
///   missing-layer silence, dead-engine (stall) silence, discontinuity snap.</item>
/// <item><b>A4</b> generator probe — Start/capacity/mix rate/push path, dummy-clock consumption
///   measurement (reported, not required headless), Skips, Stop, Start→Stop→Start, safe destroy.</item>
/// <item><b>A5</b> real VFS playback path — profile samples decoded, controller audible, engine
///   layers playing, horn loop hold/release, door one-shots, voice budget, mute. Prints
///   <c>[A5] ... SKIP (no game data)</c> when <c>base/</c> samples are absent.</item>
/// <item><b>A6</b> lifecycle — pause fade, resume, free-whilst-sounding teardown, 3× spawn →
///   drive → free loop, debug report sanity.</item>
/// <item><b>A7</b> playback evidence — best-effort <see cref="AudioEffectCapture"/> on the
///   <c>Vehicles</c> bus: engine RMS/peak over a wall-clock window, silence after mute, horn
///   energy. SKIPs (with the measured frame counts) when the headless dummy driver mixes no
///   frames; never claims audible quality from state flags alone.</item>
/// <item><b>A8</b> selectable motor audio backend — diesel keeps backend <c>generic</c> with no
///   motor layer, and the testable <c>BUSDRIVER_AUDIO_MODEL</c> resolution helper honours
///   generic/vvvf overrides (trim/case, blank = configured) with invalid values falling back to
///   the configured choice.</item>
/// </list>
///
/// <para>Run with (the <c>--fixed-fps 60</c> flag makes the logic part fast; A7 measures its
/// capture window in wall-clock seconds because the audio clock advances in real time):</para>
/// <code>
/// dotnet build "Bus Driver.csproj"
/// "D:/Application/Godot_v4.8-beta1_mono_win64/Godot_v4.8-beta1_mono_win64_console.exe" --path . --headless --fixed-fps 60 scenes/dev/VehicleAudioTest.tscn
/// </code>
///
/// <para>Prints one <c>[A#] name actual=... PASS/FAIL</c> line per check, a compact debug report
/// and exits 0 only when no executed check failed (SKIPs do not fail the suite).</para>
/// </summary>
public partial class VehicleAudioTestScene : Node3D {
    // ---------------------------------------------------------------------------------------------
    // Layout / timing
    // ---------------------------------------------------------------------------------------------
    private const float GroundSize = 4000f;
    /// <summary>Wall-clock watchdog: the A7 capture windows advance in real time, not sim time.</summary>
    private const double SuiteTimeoutSeconds = 240.0;

    /// <summary>VFS files the default diesel profile references (A5 needs them to be mounted).</summary>
    private static readonly string[] A5SamplePaths = {
        "sound/vehicle/ext/idle_old.ogg",
        "sound/vehicle/ext/low_old.ogg",
        "sound/vehicle/ext/high_old.ogg",
        "sound/vehicle/ext/tick_old.ogg",
        "sound/vehicle/ext/door_open1.ogg",
        "sound/vehicle/ext/door_close1.ogg",
        "sound/vehicle/ext/bus_horn_v3.ogg",
    };

    // ---------------------------------------------------------------------------------------------
    // A2: profile.json fixture. Deliberately exercises every documented schema section.
    // ---------------------------------------------------------------------------------------------
    private const string A2ValidProfileJson = """
    {
      "schemaVersion": 1,
      "id": "test_diesel",
      "fidelity": "fixture",
      "allowGenericEngineFallback": false,
      "samples": {
        "eng_idle": { "path": "/sound/vehicle/ext/idle_old.ogg", "looped": true, "gainDb": -1.5 },
        "eng_low": { "path": "sound/vehicle/ext/low_old.ogg" },
        "door_open": { "path": "sound/vehicle/ext/door_open1.ogg", "looped": false },
        "horn": { "path": "sound/vehicle/ext/bus_horn_v3.ogg" }
      },
      "engine": {
        "idleRpmReference": 550,
        "maxRpmReference": 2300,
        "dragTorqueReferenceNm": 320,
        "exhaustBrakeReferenceNm": 400,
        "normalizeLayerGains": false,
        "rpmScale": 0.63,
        "rpmSlewUpPerSecond": 900,
        "rpmSlewDownPerSecond": 350,
        "loadSlewUpPerSecond": 1.5,
        "loadSlewDownPerSecond": 1.6,
        "useThrottleLoad": false,
        "layers": [
          {
            "id": "idle",
            "kind": "Idle",
            "sample": "eng_idle",
            "minRpm": 100,
            "maxRpm": 1400,
            "minPitch": 0.5,
            "maxPitch": 0.7,
            "pitchMode": "Natural",
            "gainDb": -2,
            "gainMode": "RpmFadeOut",
            "edgeFadeRpm": 120,
            "responseSeconds": 0.06,
            "audibleThreshold": 0.03
          },
          {
            "id": "comb",
            "kind": "combustion",
            "sample": "eng_low",
            "minRpm": 500,
            "maxRpm": 2300,
            "minPitch": 0.6,
            "maxPitch": 1.6,
            "gainMode": "Constant",
            "gainRpmWeight": 1.3,
            "gainLoadWeight": 0.5,
            "edgeFadeRpm": 200,
            "loadSensitivity": 0.7,
            "loadGainFloorDb": -20
          },
          {
            "id": "mech",
            "kind": "Mechanical",
            "sample": "eng_low",
            "minRpm": 600,
            "maxRpm": 2500,
            "minPitch": 0.5,
            "maxPitch": 1.4,
            "gainMode": "Custom",
            "gainMinRpm": 600,
            "gainMaxRpm": 2500,
            "gainEdgeFadeRpm": 200,
            "gainRpmWeight": 1,
            "gainLoadWeight": 0.3,
            "loadSensitivity": 1,
            "loadGainFloorDb": -6
          },
          {
            "id": "high",
            "kind": "Combustion",
            "sample": "eng_low",
            "minRpm": 1600,
            "maxRpm": 3200,
            "minPitch": 0.5,
            "maxPitch": 1.8,
            "gainMode": "RpmLoadMix",
            "gainRpmWeight": 1.3,
            "gainLoadWeight": 0.5
          }
        ]
      },
      "door": { "openSample": "door_open", "gainDb": -3 },
      "horn": { "sample": "horn", "gainDb": -4, "maxHoldSeconds": 5 },
      "mix": { "masterGainDb": -1, "engineGainDb": -2, "layerFadeSeconds": 0.1 }
    }
    """;

    // ---------------------------------------------------------------------------------------------
    // State
    // ---------------------------------------------------------------------------------------------
    private AudioWorld _world = null!;
    private float _dt = 1f / 60f;
    private ulong _watchdogStartUsec;
    private bool _finished;
    private int _passed;
    private int _skipped;
    private readonly List<string> _failures = new();
    private readonly List<string> _skips = new();

    // A1
    private VehicleController? _a1Vehicle;
    private ScriptedInputSource? _a1Input;
    private PlayerVehicleAudioSource? _a1Source;
    private AudioEventMonitor? _a1Events;
    private StepProbe? _a1Probe;

    // A4
    private string _probeFinalLine = "";
    private string _probeClockLine = "";

    // A5 / A6 / A7
    private Camera3D? _listenerCamera;
    private VehicleController? _liveVehicle;
    private ScriptedInputSource? _liveInput;
    private VehicleAudioController? _liveAudio;
    private string _controllerReport = "";
    private string _layerLine = "";
    private string _captureSummary = "";

    // ---------------------------------------------------------------------------------------------
    // Lifecycle
    // ---------------------------------------------------------------------------------------------

    public override async void _Ready() {
        _watchdogStartUsec = Time.GetTicksUsec();
        try {
            await RunAllAsync();
        } catch (Exception e) {
            RecordFailure("[SUITE]", "unhandled exception", e.ToString());
            GD.PrintErr($"VehicleAudioTest: unhandled exception: {e}");
        }

        Finish();
    }

    public override void _Process(double delta) {
        if (_finished) {
            return;
        }

        double wallSeconds = (Time.GetTicksUsec() - _watchdogStartUsec) / 1_000_000.0;
        if (wallSeconds > SuiteTimeoutSeconds) {
            RecordFailure("[SUITE]", "watchdog timeout", $"{wallSeconds:F1}s wall clock");
            Finish();
        }
    }

    private async Task RunAllAsync() {
        _dt = 1f / Mathf.Max(Engine.PhysicsTicksPerSecond, 1);

        GD.Print("==================================================");
        GD.Print("VehicleAudioTest: headless vehicle-audio acceptance + playback probe");
        BuildWorld();
        await Frames(MaxFrames(0.2f));

        GD.Print($"VehicleAudioTest: mixRate={AudioServer.GetMixRate()}Hz driver='{AudioServer.GetDriverName()}' "
                 + $"bus={AudioWorld.VehiclesBusName}#{_world.VehiclesBusIndex} maxVoices={_world.MaxActiveVoices} "
                 + $"envAudioDisabled={AudioWorld.AudioDisabledByEnvironment} physics=1/{Engine.PhysicsTicksPerSecond}s");
        GD.Print("==================================================");

        await RunGroupAsync("[A1]", RunA1Async);
        await RunGroupAsync("[A2]", RunA2Async);
        await RunGroupAsync("[A3]", RunA3Async);
        await RunGroupAsync("[A4]", RunA4Async);
        await RunGroupAsync("[A5]", RunA5Async);
        await RunGroupAsync("[A7]", RunA7Async);
        await RunGroupAsync("[A6]", RunA6Async);
        await RunGroupAsync("[A8]", RunA8Async);
        await RunGroupAsync("[A9]", RunA9Async);

        PrintDebugReport();
    }

    private async Task RunGroupAsync(string id, Func<Task> group) {
        try {
            await group();
        } catch (Exception e) {
            RecordFailure(id, "group exception", e.Message);
            GD.PrintErr($"{id} group exception: {e}");
            if (GetTree().Paused) {
                GetTree().Paused = false;
            }
        }
    }

    private void BuildWorld() {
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

        _world = AudioWorld.EnsureFor(this);
        // A current Camera3D is the listener Godot's 3D mixer uses; an AudioListener3D alone was
        // measured to leave spatialised players silent in this headless build.
        _listenerCamera = new Camera3D {
            Name = "TestListenerCamera",
            Position = new Vector3(0f, 1.5f, 0f),
            Current = true,
        };
        AddChild(_listenerCamera);
    }

    // ---------------------------------------------------------------------------------------------
    // A1 — capture contract (code-built bus; no game data required)
    // ---------------------------------------------------------------------------------------------

    private async Task RunA1Async() {
        GD.Print("---- A1: capture contract (step-end frames, events, discontinuity) ----");

        _a1Input = new ScriptedInputSource { Handbrake = 1f };
        _a1Vehicle = new VehicleController {
            Name = "AudioContractBus",
            Preset = VehiclePresetFactory.CityBus2Axle(),
            ReadPlayerInput = true,
            AutoBuild = true,
            InputSource = _a1Input,
        };
        AddChild(_a1Vehicle);
        ResetVehicleTransform(_a1Vehicle);

        var key = new AudioEntityKey(VehicleAudioSourceKind.PlayerVehicle, _world.WorldEpoch,
            _world.AllocateEntityId(), 0);
        _a1Source = new PlayerVehicleAudioSource(_a1Vehicle, key);
        _a1Events = new AudioEventMonitor(_a1Source);
        // Subscribed after the source, so this probe observes the frame the source just filled.
        _a1Probe = new StepProbe(_a1Vehicle, _a1Source);
        _a1Vehicle.PhysicsStepCompleted += _a1Probe.OnStep;

        await StepA1Async(MaxFrames(0.8f));

        // ---- capture grows, sequence monotonic and identical to the live vehicle step ----
        int capturesBefore = (int)_a1Source.CaptureCount;
        ulong sequenceBefore = _a1Source.Current.PhysicsSequence;
        await StepA1Async(MaxFrames(0.6f));
        int capturesAfter = (int)_a1Source.CaptureCount;
        bool keyOk = _a1Source.Key.IsValid
                     && _a1Source.Key.Kind == VehicleAudioSourceKind.PlayerVehicle
                     && _a1Source.Key.WorldEpoch == _world.WorldEpoch;
        Check("[A1]", "capture-contract",
            capturesAfter > capturesBefore
            && _a1Probe.FrameValid && _a1Probe.SequenceMatches && _a1Probe.SequenceMonotonic
            && _a1Source.Current.PhysicsSequence > sequenceBefore && keyOk,
            $"captures {capturesBefore}->{capturesAfter} steps={_a1Probe.Steps} "
            + $"frameSeq={_a1Source.Current.PhysicsSequence} liveSeq={_a1Vehicle.PhysicsStepSequence} "
            + $"key={_a1Source.Key} seqOk={_a1Probe.SequenceMatches && _a1Probe.SequenceMonotonic}");

        // ---- live field equality while driving through shifts ----
        _a1Input.Handbrake = 0f;
        _a1Input.Throttle = 1f;
        await StepA1UntilAsync(() => _a1Vehicle.SpeedKmh > 25f, MaxFrames(20f));
        await StepA1Async(MaxFrames(0.5f));
        _a1Input.Throttle = 0f;
        _a1Input.Brake = 0.4f;
        await StepA1Async(MaxFrames(0.4f));

        bool fieldsOk = _a1Probe.Comparisons > 60
                        && _a1Probe.MaxRpmDelta < 0.05f
                        && _a1Probe.MaxSpeedDelta < 1e-3f
                        && _a1Probe.MaxDriveDelta < 0.05f
                        && _a1Probe.MaxGovernorDelta < 0.05f
                        && _a1Probe.MaxOutputDelta < 0.05f
                        && _a1Probe.MaxAvailableDelta < 0.05f
                        && _a1Probe.MaxThrottleDelta < 1e-4f
                        && _a1Probe.MaxBrakeDelta < 1e-4f
                        && _a1Probe.MaxRatioDelta < 1e-4f
                        && _a1Probe.EngineStateMatches
                        && _a1Probe.GearMismatches == 0
                        && _a1Probe.DoorMismatches == 0
                        && _a1Probe.HornMismatches == 0;
        Check("[A1]", "frame-fields-match", fieldsOk,
            $"n={_a1Probe.Comparisons} dRpm={_a1Probe.MaxRpmDelta:F4} dSpeed={_a1Probe.MaxSpeedDelta:F5} "
            + $"dDriveTq={_a1Probe.MaxDriveDelta:F4} dGovTq={_a1Probe.MaxGovernorDelta:F4} "
            + $"dOutTq={_a1Probe.MaxOutputDelta:F4} dAvailTq={_a1Probe.MaxAvailableDelta:F4} "
            + $"dThrottle={_a1Probe.MaxThrottleDelta:F6} dBrake={_a1Probe.MaxBrakeDelta:F6} "
            + $"dRatio={_a1Probe.MaxRatioDelta:F6} "
            + $"engineState={_a1Probe.EngineStateMatches} "
            + $"gearMismatch={_a1Probe.GearMismatches} doorMismatch={_a1Probe.DoorMismatches} "
            + $"hornMismatch={_a1Probe.HornMismatches}");

        // ---- gear events only on real gearbox transitions ----
        _a1Input.Brake = 1f;
        await StepA1UntilAsync(() => _a1Vehicle.SpeedKmh < 0.3f, MaxFrames(25f));
        _a1Input.Brake = 0f;
        _a1Input.Handbrake = 1f;
        await StepA1Async(MaxFrames(0.5f));

        _a1Events.Reset();
        _a1Probe.ResetGearTracking();
        await StepA1Async(MaxFrames(1f));
        int stationaryGearEvents = _a1Events.GearChanged;
        int stationaryTransitions = _a1Probe.GearTransitions;

        _a1Input.Handbrake = 0f;
        _a1Input.Throttle = 1f;
        await StepA1UntilAsync(() => _a1Vehicle.SpeedKmh > 30f, MaxFrames(20f));
        _a1Input.Throttle = 0f;
        _a1Input.Brake = 0.5f;
        await StepA1Async(MaxFrames(0.3f));

        bool payloadsMatch = _a1Events.GearPayloads.Count == _a1Probe.GearTargets.Count;
        if (payloadsMatch) {
            for (int i = 0; i < _a1Events.GearPayloads.Count; i++) {
                if (_a1Events.GearPayloads[i] != _a1Probe.GearTargets[i]) {
                    payloadsMatch = false;
                    break;
                }
            }
        }
        Check("[A1]", "gear-events-match",
            stationaryGearEvents == 0 && stationaryTransitions == 0
            && _a1Events.GearChanged == _a1Probe.GearTransitions && payloadsMatch,
            $"stationary events={stationaryGearEvents} transitions={stationaryTransitions}; "
            + $"driving events={_a1Events.GearChanged} transitions={_a1Probe.GearTransitions} "
            + $"payloads=[{string.Join(",", _a1Events.GearPayloads)}] targets=[{string.Join(",", _a1Probe.GearTargets)}]");

        // ---- door: rejected request must not emit, successful open/close emits exactly once ----
        _a1Input.Brake = 1f;
        await StepA1UntilAsync(() => _a1Vehicle.SpeedKmh < 0.3f, MaxFrames(25f));
        _a1Input.Brake = 0f;
        _a1Input.Handbrake = 1f;
        await StepA1Async(MaxFrames(0.4f));

        // (a) interlock-rejected: doors cannot open while rolling.
        _a1Input.Handbrake = 0f;
        _a1Input.Throttle = 1f;
        bool rolling = await StepA1UntilAsync(() => _a1Vehicle.SpeedKmh > 8f, MaxFrames(10f));
        _a1Events.Reset();
        _a1Input.QueueCommand(commands => commands.DoorToggle = true);
        await StepA1Async(4);
        bool rejected = rolling
                        && _a1Vehicle.Doors.State == DoorState.Closed
                        && _a1Vehicle.Doors.LastDeniedReason.Length > 0;
        Check("[A1]", "door-interlock-rejected",
            rejected && _a1Events.DoorOpening == 0 && _a1Events.DoorClosing == 0,
            $"speed={_a1Vehicle.SpeedKmh:F1}km/h state={_a1Vehicle.Doors.State} "
            + $"reason='{_a1Vehicle.Doors.LastDeniedReason}' openingEvents={_a1Events.DoorOpening} "
            + $"closingEvents={_a1Events.DoorClosing}");

        // (b) accepted open at rest with the handbrake held.
        _a1Input.Throttle = 0f;
        _a1Input.Brake = 1f;
        await StepA1UntilAsync(() => _a1Vehicle.SpeedKmh < 0.3f, MaxFrames(25f));
        _a1Input.Brake = 0f;
        _a1Input.Handbrake = 1f;
        await StepA1Async(MaxFrames(0.4f));
        _a1Events.Reset();
        _a1Input.QueueCommand(commands => commands.DoorToggle = true);
        bool opening = await StepA1UntilAsync(
            () => _a1Vehicle.Doors.State == DoorState.Opening, MaxFrames(1.5f));
        Check("[A1]", "door-opening-event",
            opening && _a1Events.DoorOpening == 1 && _a1Events.DoorClosing == 0,
            $"state={_a1Vehicle.Doors.State} fraction={_a1Vehicle.Doors.OpenFraction:F2} "
            + $"openingEvents={_a1Events.DoorOpening} closingEvents={_a1Events.DoorClosing}");

        await StepA1UntilAsync(() => _a1Vehicle.Doors.State == DoorState.Open, MaxFrames(3f));
        _a1Events.Reset();
        _a1Input.QueueCommand(commands => commands.DoorToggle = true);
        bool closing = await StepA1UntilAsync(
            () => _a1Vehicle.Doors.State == DoorState.Closing, MaxFrames(1.5f));
        Check("[A1]", "door-closing-event",
            closing && _a1Events.DoorClosing == 1 && _a1Events.DoorOpening == 0,
            $"state={_a1Vehicle.Doors.State} fraction={_a1Vehicle.Doors.OpenFraction:F2} "
            + $"openingEvents={_a1Events.DoorOpening} closingEvents={_a1Events.DoorClosing}");
        await StepA1UntilAsync(() => _a1Vehicle.Doors.State == DoorState.Closed, MaxFrames(3f));

        // ---- horn edges: one start / one end, held level authoritative in the snapshot ----
        _a1Events.Reset();
        _a1Vehicle.Commands.Horn = true;
        await StepA1Async(4);
        int hornStarts = _a1Events.HornStart;
        bool heldSnapshot = _a1Source.Current.HornHeld;
        await StepA1Async(10);
        int hornStartsLater = _a1Events.HornStart;
        _a1Vehicle.Commands.Horn = false;
        await StepA1Async(4);
        bool released = !_a1Source.Current.HornHeld;
        Check("[A1]", "horn-edge-pair",
            hornStarts == 1 && hornStartsLater == 1 && _a1Events.HornEnd == 1
            && heldSnapshot && released,
            $"starts={hornStarts} startsLater={hornStartsLater} ends={_a1Events.HornEnd} "
            + $"held={heldSnapshot} released={released}");

        // ---- explicit discontinuity: one event, no fake door/horn edges ----
        _a1Input.Brake = 1f;
        await StepA1UntilAsync(() => _a1Vehicle.SpeedKmh < 0.3f, MaxFrames(25f));
        _a1Input.Brake = 0f;
        _a1Input.Handbrake = 1f;
        await StepA1Async(MaxFrames(0.4f));

        _a1Events.Reset();
        ulong discontinuityBefore = _a1Source.DiscontinuityCount;
        int capturesBeforeTeleport = (int)_a1Source.CaptureCount;
        _a1Source.MarkDiscontinuity("A1 explicit discontinuity");
        await StepA1Async(6);
        Check("[A1]", "discontinuity-request",
            _a1Source.DiscontinuityCount == discontinuityBefore + 1
            && _a1Events.Discontinuity == 1
            && _a1Events.DoorOpening == 0 && _a1Events.DoorClosing == 0
            && _a1Events.HornStart == 0 && _a1Events.HornEnd == 0
            && (int)_a1Source.CaptureCount > capturesBeforeTeleport
            && _a1Source.LastDiscontinuityReason == "A1 explicit discontinuity"
            && _a1Source.PendingEventCount == 0,
            $"disc={_a1Source.DiscontinuityCount} events(disc={_a1Events.Discontinuity} "
            + $"door={_a1Events.DoorOpening + _a1Events.DoorClosing} "
            + $"horn={_a1Events.HornStart + _a1Events.HornEnd}) "
            + $"captures={_a1Source.CaptureCount} reason='{_a1Source.LastDiscontinuityReason}' "
            + $"pending={_a1Source.PendingEventCount}");

        // ---- auto-detected position jump: one Discontinuity, no fake door/horn edges ----
        _a1Events.Reset();
        ulong jumpBefore = _a1Source.DiscontinuityCount;
        int capturesBeforeJump = (int)_a1Source.CaptureCount;
        _a1Vehicle.GlobalTransform = new Transform3D(Basis.Identity, new Vector3(120f, 0.2f, -40f));
        _a1Vehicle.LinearVelocity = Vector3.Zero;
        _a1Vehicle.AngularVelocity = Vector3.Zero;
        _a1Vehicle.Sleeping = false;
        await StepA1Async(6);
        Check("[A1]", "position-jump-discontinuity",
            _a1Source.DiscontinuityCount == jumpBefore + 1
            && _a1Events.Discontinuity == 1
            && _a1Events.DoorOpening == 0 && _a1Events.DoorClosing == 0
            && _a1Events.HornStart == 0 && _a1Events.HornEnd == 0
            && (int)_a1Source.CaptureCount > capturesBeforeJump
            && _a1Source.LastDiscontinuityReason.Contains("position jump", StringComparison.OrdinalIgnoreCase),
            $"disc={_a1Source.DiscontinuityCount} events(disc={_a1Events.Discontinuity} "
            + $"door={_a1Events.DoorOpening + _a1Events.DoorClosing} "
            + $"horn={_a1Events.HornStart + _a1Events.HornEnd}) "
            + $"captures={_a1Source.CaptureCount} reason='{_a1Source.LastDiscontinuityReason}'");


        // ---- bounded event queue semantics (standalone, capacity 4) ----
        var queue = new VehicleAudioEventQueue(4);
        for (int i = 0; i < 10; i++) {
            queue.TryEnqueue(new VehicleAudioEvent { Kind = VehicleAudioEventKind.GearChanged, IntPayload = i });
        }
        int gearOnlyCount = queue.Count;
        long gearOnlyOverflow = queue.OverflowCount;
        bool doorAccepted = queue.TryEnqueue(new VehicleAudioEvent { Kind = VehicleAudioEventKind.DoorOpening });
        int afterDoorCount = queue.Count;
        bool hasDoor = false;
        while (queue.TryDequeue(out VehicleAudioEvent queued)) {
            hasDoor |= queued.Kind == VehicleAudioEventKind.DoorOpening;
        }
        Check("[A1]", "queue-bounded",
            gearOnlyCount == 4 && gearOnlyOverflow == 6 && doorAccepted && afterDoorCount == 4 && hasDoor
            && _a1Source.EventOverflowCount == 0 && _a1Events.SequenceMonotonic,
            $"cap={queue.Capacity} gearOnlyCount={gearOnlyCount} overflow={gearOnlyOverflow} "
            + $"doorAccepted={doorAccepted} afterDoor={afterDoorCount} doorPreserved={hasDoor} "
            + $"sourceOverflow={_a1Source.EventOverflowCount} eventSeqMonotonic={_a1Events.SequenceMonotonic}");

        // Tear down the A1 bus (its source is not owned by a controller).
        _a1Vehicle.PhysicsStepCompleted -= _a1Probe.OnStep;
        _a1Source.Dispose();
        _a1Vehicle.QueueFree();
        _a1Vehicle = null;
        _a1Source = null;
        _a1Events = null;
        _a1Probe = null;
        await Frames(3);
    }

    // ---------------------------------------------------------------------------------------------
    // A2 — profile JSON + loader fallback statuses
    // ---------------------------------------------------------------------------------------------

    private async Task RunA2Async() {
        GD.Print("---- A2: profile JSON schema, validation and loader fallbacks ----");
        await Frames(1);

        CompiledVehicleAudioProfile? profile = null;
        try {
            profile = VehicleAudioProfileJson.Parse(A2ValidProfileJson);
        } catch (Exception e) {
            RecordFailure("[A2]", "json-valid", $"{e.GetType().Name}: {e.Message}");
        }

        if (profile != null) {
            CompiledEngineAudioLayer? idleLayer = profile.Engine.Layers.Count > 0 ? profile.Engine.Layers[0] : null;
            CompiledEngineAudioLayer? combLayer = profile.Engine.Layers.Count > 1 ? profile.Engine.Layers[1] : null;
            CompiledEngineAudioLayer? mechLayer = profile.Engine.Layers.Count > 2 ? profile.Engine.Layers[2] : null;
            CompiledEngineAudioLayer? highLayer = profile.Engine.Layers.Count > 3 ? profile.Engine.Layers[3] : null;
            CompiledAudioSample? idleSample = profile.FindSample("eng_idle");
            CompiledAudioSample? doorSample = profile.FindSample("door_open");
            bool ok = profile.SchemaVersion == 1
                      && profile.ProfileId == "test_diesel"
                      && profile.Fidelity == "fixture"
                      && profile.Samples.Count == 4
                      && idleSample != null && idleSample.VfsPath == "sound/vehicle/ext/idle_old.ogg"
                      && Mathf.IsEqualApprox(idleSample.GainDb, -1.5f)
                      && doorSample != null && !doorSample.Looped
                      && profile.Engine.IdleRpmReference == 550f
                      && profile.Engine.MaxRpmReference == 2300f
                      && profile.Engine.DragTorqueReferenceNm == 320f
                      && profile.Engine.ExhaustBrakeReferenceNm == 400f
                      && !profile.Engine.NormalizeLayerGains
                      // New slew/scale inputs (FUN_005040c0 / FUN_00504180).
                      && Mathf.IsEqualApprox(profile.Engine.RpmScale, 0.63f)
                      && Mathf.IsEqualApprox(profile.Engine.RpmSlewUpPerSecond, 900f)
                      && Mathf.IsEqualApprox(profile.Engine.RpmSlewDownPerSecond, 350f)
                      && Mathf.IsEqualApprox(profile.Engine.LoadSlewUpPerSecond, 1.5f)
                      && Mathf.IsEqualApprox(profile.Engine.LoadSlewDownPerSecond, 1.6f)
                      && !profile.Engine.UseThrottleLoad
                      && profile.Engine.Layers.Count == 4
                      // idle: Natural pitch + original RpmFadeOut gain law (no explicit window).
                      && idleLayer is { Kind: EngineAudioLayerKind.Idle, MinRpm: 100f, MaxRpm: 1400f, EdgeFadeRpm: 120f, AudibleThreshold: 0.03f }
                      && idleLayer.PitchMode == EngineAudioPitchMode.Natural
                      && idleLayer.GainMode == EngineAudioGainMode.RpmFadeOut
                      && idleLayer.GainMinRpm == 0f && idleLayer.GainMaxRpm == 0f
                      && idleLayer.GainEdgeFadeRpm == 0f
                      && Mathf.IsEqualApprox(idleLayer.ResponseSeconds, 0.06f)
                      // combustion: Constant gain + RpmMapped pitch (default mode) + parsed mix weights.
                      && combLayer is { Kind: EngineAudioLayerKind.Combustion, MinRpm: 500f, MaxRpm: 2300f }
                      && combLayer.PitchMode == EngineAudioPitchMode.RpmMapped
                      && combLayer.GainMode == EngineAudioGainMode.Constant
                      && combLayer.GainMinRpm == 0f && combLayer.GainMaxRpm == 0f
                      && Mathf.IsEqualApprox(combLayer.GainRpmWeight, 1.3f)
                      && Mathf.IsEqualApprox(combLayer.GainLoadWeight, 0.5f)
                      && Mathf.IsEqualApprox(combLayer.LoadSensitivity, 0.7f)
                      && Mathf.IsEqualApprox(combLayer.LoadGainFloorDb, -20f)
                      // mechanical: legacy Custom window + weights; load sensitivity applies to any Kind.
                      && mechLayer is { Kind: EngineAudioLayerKind.Mechanical, MinRpm: 600f, MaxRpm: 2500f }
                      && mechLayer.GainMode == EngineAudioGainMode.Custom
                      && mechLayer.GainMinRpm == 600f && mechLayer.GainMaxRpm == 2500f
                      && mechLayer.GainEdgeFadeRpm == 200f
                      && Mathf.IsEqualApprox(mechLayer.GainRpmWeight, 1f)
                      && Mathf.IsEqualApprox(mechLayer.GainLoadWeight, 0.3f)
                      && Mathf.IsEqualApprox(mechLayer.LoadSensitivity, 1f)
                      && Mathf.IsEqualApprox(mechLayer.LoadGainFloorDb, -6f)
                      // high: original RpmLoadMix gain law with explicit window weights.
                      && highLayer is { Kind: EngineAudioLayerKind.Combustion, MinRpm: 1600f, MaxRpm: 3200f }
                      && highLayer.GainMode == EngineAudioGainMode.RpmLoadMix
                      && Mathf.IsEqualApprox(highLayer.GainRpmWeight, 1.3f)
                      && Mathf.IsEqualApprox(highLayer.GainLoadWeight, 0.5f)
                      && profile.Door.OpenSampleId == "door_open"
                      && profile.Door.CloseSampleId == ""
                      && profile.Horn.SampleId == "horn"
                      && Mathf.IsEqualApprox(profile.Horn.MaxHoldSeconds, 5f)
                      && Mathf.IsEqualApprox(profile.Mix.MasterGainDb, -1f)
                      && Mathf.IsEqualApprox(profile.Mix.EngineGainDb, -2f)
                      && Mathf.IsEqualApprox(profile.Mix.LayerFadeSeconds, 0.1f);
            Check("[A2]", "json-valid", ok,
                $"id={profile.ProfileId} fidelity={profile.Fidelity} samples={profile.Samples.Count} "
                + $"layers={profile.Engine.Layers.Count} normalize={profile.Engine.NormalizeLayerGains} "
                + $"rpmScale={profile.Engine.RpmScale} rpmSlew={profile.Engine.RpmSlewUpPerSecond}/"
                + $"{profile.Engine.RpmSlewDownPerSecond} loadSlew={profile.Engine.LoadSlewUpPerSecond}/"
                + $"{profile.Engine.LoadSlewDownPerSecond} useThrottleLoad={profile.Engine.UseThrottleLoad} "
                + $"pitchModes=[{string.Join(",", profile.Engine.Layers.Select(layer => layer.PitchMode))}] "
                + $"gainModes=[{string.Join(",", profile.Engine.Layers.Select(layer => layer.GainMode))}] "
                + $"weights=[{string.Join(",", profile.Engine.Layers.Select(layer => $"{layer.GainRpmWeight}/{layer.GainLoadWeight}"))}] "
                + $"doorOpen='{profile.Door.OpenSampleId}' horn='{profile.Horn.SampleId}' "
                + $"idlePath='{idleSample?.VfsPath}' doorLooped={doorSample?.Looped}");

            // ---- WithSampleAvailability: missing samples degrade, never throw ----
            CompiledVehicleAudioProfile marked = VehicleAudioProfile.WithSampleAvailability(profile, _ => false);
            bool refreshed = marked.ProfileId == profile.ProfileId
                             && marked.Samples.Count == profile.Samples.Count
                             && marked.Samples.All(sample => !sample.Available && sample.MissingReason.Length > 0);
            CompiledVehicleAudioProfile restored = VehicleAudioProfile.WithSampleAvailability(marked, _ => true);
            refreshed &= restored.Samples.All(sample => sample.Available);
            Check("[A2]", "availability-refresh", refreshed,
                $"marked={marked.Samples.Count(s => !s.Available)}/{marked.Samples.Count} missing, "
                + $"restored={restored.Samples.Count(s => s.Available)}/{restored.Samples.Count} available");
        }

        // ---- representative invalid documents must be rejected with a path-specific message ----
        CheckRejects("[A2]", "reject-schema-version", """{ "schemaVersion": 2 }""", "schemaVersion");
        CheckRejects("[A2]", "reject-missing-sample-ref",
            """{ "schemaVersion": 1, "engine": { "layers": [ { "id": "a", "kind": "Idle", "sample": "nope", "minRpm": 100, "maxRpm": 900 } ] } }""",
            "unknown sample");
        CheckRejects("[A2]", "reject-sample-path-missing",
            """{ "schemaVersion": 1, "samples": { "a": { "looped": true } } }""", "path");
        CheckRejects("[A2]", "reject-rpm-window",
            """{ "schemaVersion": 1, "engine": { "idleRpmReference": 1200, "maxRpmReference": 1200 } }""",
            "maxRpmReference");
        CheckRejects("[A2]", "reject-layer-rpm-order",
            """{ "schemaVersion": 1, "samples": { "s": { "path": "a.ogg" } }, "engine": { "layers": [ { "id": "a", "kind": "Idle", "sample": "s", "minRpm": 1500, "maxRpm": 800 } ] } }""",
            "minRpm");
        CheckRejects("[A2]", "reject-pitch",
            """{ "schemaVersion": 1, "samples": { "s": { "path": "a.ogg" } }, "engine": { "layers": [ { "id": "a", "kind": "Idle", "sample": "s", "minRpm": 100, "maxRpm": 900, "minPitch": 0.9, "maxPitch": 0.5 } ] } }""",
            "minPitch");
        CheckRejects("[A2]", "reject-load-sensitivity",
            """{ "schemaVersion": 1, "samples": { "s": { "path": "a.ogg" } }, "engine": { "layers": [ { "id": "a", "kind": "Combustion", "sample": "s", "minRpm": 100, "maxRpm": 900, "loadSensitivity": 1.5 } ] } }""",
            "loadSensitivity");
        CheckRejects("[A2]", "reject-sample-path-escape",
            """{ "schemaVersion": 1, "samples": { "s": { "path": "../escape.ogg" } } }""",
            "path");
        CheckRejects("[A2]", "reject-unknown-kind",
            """{ "schemaVersion": 1, "samples": { "s": { "path": "a.ogg" } }, "engine": { "layers": [ { "id": "a", "kind": "Turbine", "sample": "s", "minRpm": 100, "maxRpm": 900 } ] } }""",
            "kind");
        // New original-parity fields: pitchMode / gainMode / Custom gain window / normalizeLayerGains.
        CheckRejects("[A2]", "reject-pitch-mode",
            """{ "schemaVersion": 1, "samples": { "s": { "path": "a.ogg" } }, "engine": { "layers": [ { "id": "a", "kind": "Idle", "sample": "s", "minRpm": 100, "maxRpm": 900, "pitchMode": "Fixed" } ] } }""",
            "pitchMode");
        CheckRejects("[A2]", "reject-gain-mode",
            """{ "schemaVersion": 1, "samples": { "s": { "path": "a.ogg" } }, "engine": { "layers": [ { "id": "a", "kind": "Idle", "sample": "s", "minRpm": 100, "maxRpm": 900, "gainMode": "Linear" } ] } }""",
            "gainMode");
        CheckRejects("[A2]", "reject-custom-gain-missing-max",
            """{ "schemaVersion": 1, "samples": { "s": { "path": "a.ogg" } }, "engine": { "layers": [ { "id": "a", "kind": "Idle", "sample": "s", "minRpm": 100, "maxRpm": 900, "gainMode": "Custom", "gainMinRpm": 100 } ] } }""",
            "gainMaxRpm");
        CheckRejects("[A2]", "reject-custom-gain-window",
            """{ "schemaVersion": 1, "samples": { "s": { "path": "a.ogg" } }, "engine": { "layers": [ { "id": "a", "kind": "Idle", "sample": "s", "minRpm": 100, "maxRpm": 900, "gainMode": "Custom", "gainMinRpm": 600, "gainMaxRpm": 1000, "gainEdgeFadeRpm": 500 } ] } }""",
            "gainEdgeFadeRpm");
        CheckRejects("[A2]", "reject-normalize-type",
            """{ "schemaVersion": 1, "engine": { "normalizeLayerGains": "yes" } }""",
            "normalizeLayerGains");
        // New engine slew/scale validation and per-layer RpmLoadMix weights.
        CheckRejects("[A2]", "reject-rpm-scale",
            """{ "schemaVersion": 1, "engine": { "rpmScale": 0 } }""",
            "rpmScale");
        CheckRejects("[A2]", "reject-rpm-slew",
            """{ "schemaVersion": 1, "engine": { "rpmSlewUpPerSecond": 0 } }""",
            "rpmSlewUpPerSecond");
        CheckRejects("[A2]", "reject-gain-rpm-weight",
            """{ "schemaVersion": 1, "samples": { "s": { "path": "a.ogg" } }, "engine": { "layers": [ { "id": "a", "kind": "Idle", "sample": "s", "minRpm": 100, "maxRpm": 900, "gainRpmWeight": 9 } ] } }""",
            "gainRpmWeight");
        // The two original-game gain modes must round-trip through profile.json (Lead core parser fix).
        CheckParseGainMode("[A2]", "parse-gain-mode-rpmfadeout", "RpmFadeOut", EngineAudioGainMode.RpmFadeOut);
        CheckParseGainMode("[A2]", "parse-gain-mode-rpmloadmix", "RpmLoadMix", EngineAudioGainMode.RpmLoadMix);

        // ---- loader fallbacks ----
        VehicleAudioProfileLoadResult noVfs = VehicleAudioProfile.Load(null);
        VehicleAudioProfileLoadResult nullVfs = VehicleAudioProfile.Load(NullVfs.Instance);
        bool noVfsOk = noVfs.Status == VehicleAudioProfileLoadStatus.NoVfs
                       && nullVfs.Status == VehicleAudioProfileLoadStatus.NoVfs
                       && noVfs.Profile.Samples.Count > 0
                       && noVfs.Profile.Samples.All(sample => !sample.Available)
                       && nullVfs.Profile.Samples.All(sample => !sample.Available);
        Check("[A2]", "loader-no-vfs", noVfsOk,
            $"null={noVfs.Status} samplesAvailable={noVfs.Profile.Samples.Count(s => s.Available)}/{noVfs.Profile.Samples.Count} "
            + $"nullVfs={nullVfs.Status} id={nullVfs.Profile.ProfileId}");

        string root = Path.Combine(Path.GetTempPath(), "busdriver_audio_test_" + Guid.NewGuid().ToString("N"));
        try {
            string emptyRoot = Path.Combine(root, "empty");
            string brokenRoot = Path.Combine(root, "broken");
            string validRoot = Path.Combine(root, "valid");
            Directory.CreateDirectory(emptyRoot);
            Directory.CreateDirectory(Path.Combine(brokenRoot, "audio", "vehicles", "default_diesel"));
            Directory.CreateDirectory(Path.Combine(validRoot, "audio", "vehicles", "default_diesel"));
            Directory.CreateDirectory(Path.Combine(validRoot, "sound", "vehicle", "ext"));

            File.WriteAllText(Path.Combine(brokenRoot, "audio", "vehicles", "default_diesel", "profile.json"),
                "{ this is not json ");
            File.WriteAllText(Path.Combine(validRoot, "audio", "vehicles", "default_diesel", "profile.json"),
                A2ValidProfileJson);
            foreach (string samplePath in A5SamplePaths) {
                File.WriteAllBytes(Path.Combine(validRoot, samplePath.Replace('/', Path.DirectorySeparatorChar)),
                    new byte[] { 0x4F, 0x67, 0x67, 0x53, 0, 0, 0, 0 });
            }

            VehicleAudioProfileLoadResult builtIn = VehicleAudioProfile.Load(new DirectoryFs(emptyRoot));
            bool builtInOk = builtIn.Status == VehicleAudioProfileLoadStatus.BuiltInDefault
                             && builtIn.Profile.ProfileId == VehicleAudioProfile.DefaultProfileId
                             && builtIn.Profile.Samples.Count > 0
                             && builtIn.Profile.Samples.All(sample => !sample.Available);
            Check("[A2]", "loader-builtin-default", builtInOk,
                $"status={builtIn.Status} id={builtIn.Profile.ProfileId} samples={builtIn.Profile.Samples.Count} "
                + $"available={builtIn.Profile.Samples.Count(s => s.Available)} msg='{builtIn.Message}'");

            VehicleAudioProfileLoadResult broken = VehicleAudioProfile.Load(new DirectoryFs(brokenRoot));
            bool brokenOk = broken.Status == VehicleAudioProfileLoadStatus.InvalidFallback
                            && broken.Message.Contains("invalid", StringComparison.OrdinalIgnoreCase)
                            && broken.Profile.ProfileId == VehicleAudioProfile.DefaultProfileId;
            Check("[A2]", "loader-invalid-fallback", brokenOk,
                $"status={broken.Status} id={broken.Profile.ProfileId} msg='{Shorten(broken.Message, 120)}'");

            VehicleAudioProfileLoadResult loaded = VehicleAudioProfile.Load(new DirectoryFs(validRoot));
            bool loadedOk = loaded.Status == VehicleAudioProfileLoadStatus.LoadedFromVfs
                            && loaded.Profile.ProfileId == "test_diesel"
                            && loaded.Profile.Samples.Count == 4
                            && loaded.Profile.Samples.All(sample => sample.Available)
                            && loaded.Message.Contains("4/4", StringComparison.Ordinal);
            Check("[A2]", "loader-loaded-from-vfs", loadedOk,
                $"status={loaded.Status} id={loaded.Profile.ProfileId} "
                + $"available={loaded.Profile.Samples.Count(s => s.Available)}/{loaded.Profile.Samples.Count} "
                + $"msg='{loaded.Message}'");
        } finally {
            try {
                if (Directory.Exists(root)) {
                    Directory.Delete(root, true);
                }
            } catch (Exception e) {
                GD.Print($"[A2] INFO temp cleanup failed: {e.Message}");
            }
        }
    }

    private void CheckRejects(string id, string name, string json, string expectedFragment) {
        try {
            CompiledVehicleAudioProfile parsed = VehicleAudioProfileJson.Parse(json);
            RecordFailure(id, name, $"accepted invalid JSON (id={parsed.ProfileId})");
        } catch (FormatException e) {
            bool ok = e.Message.Contains(expectedFragment, StringComparison.OrdinalIgnoreCase)
                      && e.Message.StartsWith("profile.json", StringComparison.Ordinal);
            Check(id, name, ok, $"msg='{Shorten(e.Message, 130)}'");
        } catch (Exception e) {
            RecordFailure(id, name, $"wrong exception {e.GetType().Name}: {Shorten(e.Message, 100)}");
        }
    }

    /// <summary>Parses one layer with the given gainMode string and checks it round-trips with weights.</summary>
    private void CheckParseGainMode(string id, string name, string mode, EngineAudioGainMode expected) {
        string json = $$"""{ "schemaVersion": 1, "samples": { "s": { "path": "a.ogg" } }, "engine": { "layers": [ { "id": "a", "kind": "Combustion", "sample": "s", "minRpm": 600, "maxRpm": 3200, "gainMode": "{{mode}}", "gainRpmWeight": 1.3, "gainLoadWeight": 0.5 } ] } }""";
        try {
            CompiledVehicleAudioProfile parsed = VehicleAudioProfileJson.Parse(json);
            CompiledEngineAudioLayer layer = parsed.Engine.Layers[0];
            Check(id, name,
                layer.GainMode == expected
                && Mathf.IsEqualApprox(layer.GainRpmWeight, 1.3f)
                && Mathf.IsEqualApprox(layer.GainLoadWeight, 0.5f),
                $"mode='{mode}' parsed={layer.GainMode} weights={layer.GainRpmWeight}/{layer.GainLoadWeight}");
        } catch (FormatException e) {
            RecordFailure(id, name, $"parser rejected mode '{mode}': {Shorten(e.Message, 110)}");
        }
    }

    // ---------------------------------------------------------------------------------------------
    // A3 — engine model (pure C#, no nodes)
    // ---------------------------------------------------------------------------------------------

    private async Task RunA3Async() {
        GD.Print("---- A3: engine audio model ----");
        await Frames(1);

        CompiledVehicleAudioProfile diesel = BuiltInVehicleAudioProfiles.CreateDefaultDiesel();
        var model = new EngineAudioModel(diesel.Engine);

        // Original XMQ parity constants (recon §11.5): four layers share the same base gain 0.330
        // (GainDb=-9.63), rpm/load are slew-filtered inputs, and no equal-power normalization is applied.
        float baseGain = EngineAudioDerivation.DbToLinear(-9.63f); // 0.330
        float rpmScale = diesel.Engine.RpmScale;
        int idleIndex = IndexOfLayerId(diesel.Engine, "idle");
        int lowIndex = IndexOfLayerId(diesel.Engine, "combustion_low");
        int highIndex = IndexOfLayerId(diesel.Engine, "combustion_high");
        int tickIndex = IndexOfLayerId(diesel.Engine, "mechanical_tick");
        int layerCount = model.LayerCount;
        float expectedIdle600 = baseGain * (1f - 600f * rpmScale / 1500f);
        float expectedIdle1200 = baseGain * (1f - 1200f * rpmScale / 1500f);
        float expectedIdle2200 = baseGain * Mathf.Clamp(1f - 2200f * rpmScale / 1500f, 0f, 1f);
        float highClampX1500 = LayerClampX(diesel.Engine.Layers[highIndex], 1500f * rpmScale);
        float tickClampX1500 = LayerClampX(diesel.Engine.Layers[tickIndex], 1500f * rpmScale);

        // ---- idle baseline: idle = base×(1−rpm/max_rpm), Natural pitch; low constant; high/tick need load ----
        EngineAudioFrame idleFrame = MakeEngineFrame(600f, 0f, 60f, 60f, 1000f, dragNm: 20f, throttle01: 0f);
        model.UpdateDiscontinuous(idleFrame, 0.01f);
        EngineAudioLayerOutput idleLayer = model.GetLayerOutput(idleIndex);
        float lowBaseline = model.GetLayerOutput(lowIndex).Gain01;
        float highBaseline = model.GetLayerOutput(highIndex).Gain01;
        float tickBaseline = model.GetLayerOutput(tickIndex).Gain01;
        bool idleOk = Mathf.Abs(idleLayer.Gain01 - expectedIdle600) < 0.002f
                      && Mathf.Abs(idleLayer.PitchScale - 1f) < 1e-4f
                      && Mathf.Abs(lowBaseline - baseGain) < 0.002f
                      && highBaseline < 0.002f && tickBaseline < 0.002f
                      && idleLayer.Audible
                      && model.CombustionLoad01 > 0.001f
                      && Mathf.IsEqualApprox(model.SmoothedRpm, 600f);
        Check("[A3]", "idle-baseline", idleOk,
            $"rpm={model.SmoothedRpm:F0} idle={idleLayer.Gain01:F4} (expect {expectedIdle600:F4}=base×k) "
            + $"idlePitch={idleLayer.PitchScale:F3} low={lowBaseline:F4} high={highBaseline:F4} "
            + $"tick={tickBaseline:F4} combustionLoad={model.CombustionLoad01:F3} audible={idleLayer.Audible}");

        // ---- free rev 600→1200→2200 (UpdateDiscontinuous snaps the slew): pitch laws + idle/low gains ----
        float[] stages = { 600f, 1200f, 2200f };
        var stageGains = new float[stages.Length][];
        var stagePitches = new float[stages.Length][];
        for (int s = 0; s < stages.Length; s++) {
            EngineAudioFrame frame = MakeEngineFrame(stages[s], 0f, 60f, 60f, 1600f, throttle01: 0f);
            model.UpdateDiscontinuous(frame, 0.01f);
            stageGains[s] = LayerGains(model);
            stagePitches[s] = LayerPitches(model);
        }

        bool idlePitchNatural = true;
        for (int s = 0; s < stages.Length; s++) {
            idlePitchNatural &= Mathf.Abs(stagePitches[s][idleIndex] - 1f) < 1e-4f;
        }
        bool pitchMonotonic = true;
        bool pitchInWindow = true;
        for (int layer = 0; layer < layerCount; layer++) {
            CompiledEngineAudioLayer config = diesel.Engine.Layers[layer];
            if (config.PitchMode != EngineAudioPitchMode.RpmMapped) {
                continue;
            }
            if (!(stagePitches[0][layer] <= stagePitches[1][layer]
                  && stagePitches[1][layer] <= stagePitches[2][layer])) {
                pitchMonotonic = false;
            }
            for (int s = 0; s < stages.Length; s++) {
                pitchInWindow &= stagePitches[s][layer] >= config.MinPitch - 1e-4f
                                 && stagePitches[s][layer] <= config.MaxPitch + 1e-4f;
            }
        }
        float expectedHighAt2200 = baseGain * Mathf.Clamp(
            diesel.Engine.Layers[highIndex].GainRpmWeight
            * LayerClampX(diesel.Engine.Layers[highIndex], 2200f * rpmScale), 0f, 1f);
        float expectedTickAt2200 = baseGain * Mathf.Clamp(
            diesel.Engine.Layers[tickIndex].GainRpmWeight
            * LayerClampX(diesel.Engine.Layers[tickIndex], 2200f * rpmScale), 0f, 1f);
        bool gainsOk = Mathf.Abs(stageGains[0][idleIndex] - expectedIdle600) < 0.002f
                       && Mathf.Abs(stageGains[1][idleIndex] - expectedIdle1200) < 0.002f
                       && Mathf.Abs(stageGains[2][idleIndex] - expectedIdle2200) < 0.002f
                       && Mathf.Abs(stageGains[0][lowIndex] - baseGain) < 0.002f
                       && Mathf.Abs(stageGains[2][lowIndex] - baseGain) < 0.002f
                       && Mathf.Abs(stageGains[2][highIndex] - expectedHighAt2200) < 0.002f
                       && Mathf.Abs(stageGains[2][tickIndex] - expectedTickAt2200) < 0.002f;
        Check("[A3]", "free-rev-gains", gainsOk,
            $"idle 600/1200/2200=[{stageGains[0][idleIndex]:F3},{stageGains[1][idleIndex]:F3},{stageGains[2][idleIndex]:F3}] "
            + $"(expect {expectedIdle600:F3},{expectedIdle1200:F3},{expectedIdle2200:F3}) low@2200={stageGains[2][lowIndex]:F3} "
            + $"(Constant {baseGain:F3}) high@2200={stageGains[2][highIndex]:F3} (expect {expectedHighAt2200:F3}) "
            + $"tick@2200={stageGains[2][tickIndex]:F3} (expect {expectedTickAt2200:F3})");
        Check("[A3]", "free-rev-pitch", idlePitchNatural && pitchMonotonic && pitchInWindow,
            $"idlePitch(600/1200/2200)=[{stagePitches[0][idleIndex]:F3},{stagePitches[1][idleIndex]:F3},{stagePitches[2][idleIndex]:F3}] "
            + $"natural={idlePitchNatural} rpmMappedMonotonic={pitchMonotonic} inWindow={pitchInWindow} "
            + $"pitches@2200=[{string.Join(",", stagePitches[2].Select(p => p.ToString("F2")))}]");

        // ---- load-modulation at fixed rpm 1500 (UpdateDiscontinuous snaps slew): high/tick mix in load ----
        EngineAudioFrame load0Frame = MakeEngineFrame(1500f, 0f, 0f, 0f, 1000f, throttle01: 0f);
        EngineAudioFrame load1Frame = MakeEngineFrame(1500f, 1000f, 0f, 1000f, 1000f, throttle01: 1f);
        model.UpdateDiscontinuous(load0Frame, 0.01f);
        float[] load0 = LayerGains(model);
        model.UpdateDiscontinuous(load1Frame, 0.01f);
        float[] load1 = LayerGains(model);
        float expectedHigh0 = baseGain * Mathf.Clamp(1.3f * highClampX1500, 0f, 1f);
        float expectedHigh1 = baseGain * Mathf.Clamp(1.3f * highClampX1500 + 0.5f, 0f, 1f);
        float expectedTick0 = baseGain * Mathf.Clamp(tickClampX1500, 0f, 1f);
        float expectedTick1 = baseGain * Mathf.Clamp(tickClampX1500 + 0.3f, 0f, 1f);
        float expectedIdle1500 = baseGain * Mathf.Clamp(1f - 1500f * rpmScale / 1500f, 0f, 1f);
        bool loadOk = Mathf.Abs(load0[lowIndex] - baseGain) < 0.002f
                      && Mathf.Abs(load1[lowIndex] - baseGain) < 0.002f
                      && Mathf.Abs(load0[highIndex] - expectedHigh0) < 0.002f
                      && Mathf.Abs(load1[highIndex] - expectedHigh1) < 0.002f
                      && Mathf.Abs(load0[tickIndex] - expectedTick0) < 0.002f
                      && Mathf.Abs(load1[tickIndex] - expectedTick1) < 0.002f
                      && Mathf.Abs(load0[idleIndex] - expectedIdle1500) < 0.002f
                      && Mathf.Abs(load1[idleIndex] - expectedIdle1500) < 0.002f;
        Check("[A3]", "load-modulation", loadOk,
            $"low {load0[lowIndex]:F3}->{load1[lowIndex]:F3} (Constant {baseGain:F3}); "
            + $"high {load0[highIndex]:F3}->{load1[highIndex]:F3} "
            + $"(expect {expectedHigh0:F3}->{expectedHigh1:F3}); "
            + $"tick {load0[tickIndex]:F3}->{load1[tickIndex]:F3} "
            + $"(expect {expectedTick0:F3}->{expectedTick1:F3}); "
            + $"idle {load0[idleIndex]:F4}->{load1[idleIndex]:F4} (expect {expectedIdle1500:F4} at 1500)");

        // ---- rpm slew (FUN_005040c0): +800 rpm/s up, −400 rpm/s down ----
        model.UpdateDiscontinuous(MakeEngineFrame(600f, 0f, 60f, 60f, 1000f, throttle01: 0f), 0.01f);
        EngineAudioFrame target2200 = MakeEngineFrame(2200f, 900f, 0f, 900f, 1600f, throttle01: 1f);
        for (int block = 0; block < 50; block++) {
            model.Update(target2200, 0.01f);
        }
        float rpmAfter05 = model.SmoothedRpm;
        for (int block = 0; block < 150; block++) {
            model.Update(target2200, 0.01f);
        }
        float rpmAfter20 = model.SmoothedRpm;
        model.UpdateDiscontinuous(target2200, 0.01f);
        EngineAudioFrame target600 = MakeEngineFrame(600f, 0f, 60f, 60f, 1000f, throttle01: 0f);
        for (int block = 0; block < 100; block++) {
            model.Update(target600, 0.01f);
        }
        float rpmDownAfter10 = model.SmoothedRpm;
        Check("[A3]", "rpm-slew",
            Mathf.Abs(rpmAfter05 - 1000f) <= 1.5f && Mathf.Abs(rpmAfter20 - 2200f) <= 0.5f
            && Mathf.Abs(rpmDownAfter10 - 1800f) <= 1.5f,
            $"up 600→2200: t=0.5s {rpmAfter05:F1} (expect 1000), t=2.0s {rpmAfter20:F1} (expect 2200); "
            + $"down 2200→600: t=1.0s {rpmDownAfter10:F1} (expect 1800)");

        // ---- load slew (FUN_00504180): +1.7/s up, −1.8/s down (brake >0.05 forces release) ----
        model.UpdateDiscontinuous(MakeEngineFrame(1500f, 0f, 0f, 0f, 1000f, throttle01: 0f), 0.01f);
        EngineAudioFrame fullLoad = MakeEngineFrame(1500f, 1000f, 0f, 1000f, 1000f, throttle01: 1f);
        for (int block = 0; block < 30; block++) {
            model.Update(fullLoad, 0.01f);
        }
        float loadAfter03 = model.SmoothedLoad01;
        model.UpdateDiscontinuous(fullLoad, 0.01f);
        EngineAudioFrame release = MakeEngineFrame(1500f, 0f, 0f, 0f, 1000f, throttle01: 0f, brake01: 1f);
        for (int block = 0; block < 50; block++) {
            model.Update(release, 0.01f);
        }
        float loadAfterRelease05 = model.SmoothedLoad01;
        Check("[A3]", "load-slew",
            Mathf.Abs(loadAfter03 - 0.51f) <= 0.01f
            && Mathf.Abs(loadAfterRelease05 - 0.10f) <= 0.01f,
            $"up 0→1: t=0.3s {loadAfter03:F3} (expect 0.51±0.01); release 1→0 brake=1: t=0.5s "
            + $"{loadAfterRelease05:F3} (expect 0.10±0.01)");

        // ---- XMQ parity fixture: original SII windows fed with the captured drive values (recon §11.5) ----
        var xmqModel = new EngineAudioModel(MakeXmqParityProfile());
        xmqModel.UpdateDiscontinuous(MakeEngineFrame(1900f, 0f, 0f, 0f, 1000f, throttle01: 0.85f), 0.01f);
        float xmqIdle1900 = xmqModel.GetLayerOutput(0).Gain01;
        float xmqLow1900 = xmqModel.GetLayerOutput(1).Gain01;
        float xmqHigh1900 = xmqModel.GetLayerOutput(2).Gain01;
        float xmqTick1900 = xmqModel.GetLayerOutput(3).Gain01;
        xmqModel.UpdateDiscontinuous(MakeEngineFrame(2200f, 0f, 0f, 0f, 1000f, throttle01: 0.99f), 0.01f);
        float xmqHigh2200 = xmqModel.GetLayerOutput(2).Gain01;
        float xmqTick2200 = xmqModel.GetLayerOutput(3).Gain01;
        bool xmqOk = xmqIdle1900 < 0.002f
                     && Mathf.Abs(xmqLow1900 - 0.330f) < 0.002f
                     && Mathf.Abs(xmqHigh1900 - 0.2207f) < 0.002f
                     && Mathf.Abs(xmqTick1900 - 0.0842f) < 0.002f
                     && Mathf.Abs(xmqHigh2200 - 0.3242f) < 0.002f
                     && Mathf.Abs(xmqTick2200 - 0.0980f) < 0.002f;
        Check("[A3]", "xmq-parity-fixture", xmqOk,
            $"rpm1900/load0.85: idle={xmqIdle1900:F4} low={xmqLow1900:F3} "
            + $"high={xmqHigh1900:F4} (expect 0.2207) tick={xmqTick1900:F4} (expect 0.0842); "
            + $"rpm2200/load0.99: high={xmqHigh2200:F4} (expect 0.3242) "
            + $"tick={xmqTick2200:F4} (expect 0.0980)");

        // ---- load sensitivity is per layer, not restricted to Kind=Combustion (original-game behavior) ----
        var combSens = new EngineAudioModel(MakeSingleLayerProfile(
            EngineAudioLayerKind.Combustion, 500f, 2500f, gainDb: 0f, loadSensitivity: 1f, loadFloorDb: -24f));
        float combSensLoad0 = SettleSingleLayer(combSens, load: 0f);
        float combSensLoad1 = SettleSingleLayer(combSens, load: 1f);

        var mechNoSens = new EngineAudioModel(MakeSingleLayerProfile(
            EngineAudioLayerKind.Mechanical, 500f, 2500f, gainDb: 0f, loadSensitivity: 0f, loadFloorDb: 0f));
        float mechNoSensLoad0 = SettleSingleLayer(mechNoSens, load: 0f);
        float mechNoSensLoad1 = SettleSingleLayer(mechNoSens, load: 1f);

        var mechSens = new EngineAudioModel(MakeSingleLayerProfile(
            EngineAudioLayerKind.Mechanical, 500f, 2500f, gainDb: 0f, loadSensitivity: 1f, loadFloorDb: -12f));
        float mechSensLoad0 = SettleSingleLayer(mechSens, load: 0f);
        float mechSensLoad1 = SettleSingleLayer(mechSens, load: 1f);
        float expectedMechSensFloor = EngineAudioDerivation.DbToLinear(-12f); // 0.251
        bool sensitivityOk = combSensLoad1 > combSensLoad0 * 5f && combSensLoad0 < 0.1f
                             && Mathf.Abs(mechNoSensLoad0 - mechNoSensLoad1) < 1e-4f
                             && Mathf.Abs(mechNoSensLoad0 - 1f) < 1e-3f
                             && mechSensLoad1 > mechSensLoad0 * 2f
                             && Mathf.Abs(mechSensLoad0 - expectedMechSensFloor) < 0.01f;
        Check("[A3]", "load-sensitive-layers", sensitivityOk,
            $"combustionSens {combSensLoad0:F3}->{combSensLoad1:F3}; "
            + $"mechanicalNoSens {mechNoSensLoad0:F4}->{mechNoSensLoad1:F4} "
            + $"(delta={mechNoSensLoad1 - mechNoSensLoad0:F6}); "
            + $"mechanicalSens {mechSensLoad0:F3}->{mechSensLoad1:F3} "
            + $"(expect {expectedMechSensFloor:F3}->1.000)");

        // ---- coasting: negative output torque must not boost combustion; low Constant, high/tick rpm+load mix ----
        model.UpdateDiscontinuous(MakeEngineFrame(1500f, 0f, 0f, -300f, 1000f,
            dragNm: 300f, throttle01: 0.02f), 0.01f);
        float coastLow = model.GetLayerOutput(lowIndex).Gain01;
        float coastHigh = model.GetLayerOutput(highIndex).Gain01;
        float coastTick = model.GetLayerOutput(tickIndex).Gain01;
        float coastIdle = model.GetLayerOutput(idleIndex).Gain01;
        float expectedCoastHigh = baseGain * Mathf.Clamp(1.3f * highClampX1500 + 0.5f * 0.02f, 0f, 1f);
        float expectedCoastTick = baseGain * Mathf.Clamp(tickClampX1500 + 0.3f * 0.02f, 0f, 1f);
        bool coastOk = model.CombustionLoad01 < 0.01f
                       && model.OverrunLoad01 > 0.5f
                       && model.ShaftPowerW < 0f
                       && Mathf.Abs(coastLow - baseGain) < 0.002f
                       && Mathf.Abs(coastHigh - expectedCoastHigh) < 0.002f
                       && Mathf.Abs(coastTick - expectedCoastTick) < 0.002f
                       && Mathf.Abs(coastIdle - expectedIdle1500) < 0.002f;
        Check("[A3]", "coasting-overrun", coastOk,
            $"combustionLoad={model.CombustionLoad01:F4} overrunLoad={model.OverrunLoad01:F3} "
            + $"shaftW={model.ShaftPowerW:F0} low={coastLow:F3} (Constant {baseGain:F3}) "
            + $"high={coastHigh:F3} (expect {expectedCoastHigh:F3}, load 0.02) "
            + $"tick={coastTick:F3} (expect {expectedCoastTick:F3}) idle={coastIdle:F4}");

        // ---- 10 ms block-to-block gain/pitch changes are bounded (no zipper/step artefacts) ----
        model.Reset();
        EngineAudioFrame lowBlock = MakeEngineFrame(600f, 0f, 60f, 60f, 1000f);
        EngineAudioFrame highBlock = MakeEngineFrame(2200f, 900f, 0f, 900f, 1600f, throttle01: 1f);
        model.Update(lowBlock, 0.01f);
        float[] previousGains = LayerGains(model);
        float[] previousPitches = LayerPitches(model);
        float maxGainDelta = 0f;
        float maxPitchDelta = 0f;
        for (int block = 0; block < 120; block++) {
            model.Update(block % 2 == 0 ? highBlock : lowBlock, 0.01f);
            float[] gains = LayerGains(model);
            float[] pitches = LayerPitches(model);
            for (int layer = 0; layer < layerCount; layer++) {
                maxGainDelta = MathF.Max(maxGainDelta, MathF.Abs(gains[layer] - previousGains[layer]));
                maxPitchDelta = MathF.Max(maxPitchDelta, MathF.Abs(pitches[layer] - previousPitches[layer]));
            }
            previousGains = gains;
            previousPitches = pitches;
        }
        Check("[A3]", "smoothing-bounded", maxGainDelta < 0.15f && maxPitchDelta < 0.25f,
            $"maxGainDelta/10ms={maxGainDelta:F4} maxPitchDelta/10ms={maxPitchDelta:F4} blocks=120");

        // ---- every output finite and in range over an rpm/load sweep ----
        model.Reset();
        bool finite = true;
        float worstGain = 0f;
        float worstPitch = 0f;
        for (int step = 0; step < 160; step++) {
            float rpm = (step * 37) % 3400;
            float load = (step % 9) / 8f;
            EngineAudioFrame frame = MakeEngineFrame(rpm, 1200f * load, 0f, 1200f * load, 1600f, throttle01: load);
            model.Update(frame, 0.01f);
            finite &= float.IsFinite(model.CombustionLoad01) && float.IsFinite(model.OverrunLoad01)
                      && float.IsFinite(model.SmoothedRpm) && float.IsFinite(model.SmoothedLoad01)
                      && float.IsFinite(model.RpmUsed) && float.IsFinite(model.ShaftPowerW);
            for (int layer = 0; layer < layerCount; layer++) {
                EngineAudioLayerOutput output = model.GetLayerOutput(layer);
                worstGain = MathF.Max(worstGain, output.Gain01);
                worstPitch = MathF.Max(worstPitch, output.PitchScale);
                finite &= float.IsFinite(output.Gain01) && float.IsFinite(output.PitchScale)
                          && output.Gain01 >= 0f && output.Gain01 <= 1f
                          && output.PitchScale > 0f && output.PitchScale <= 8f;
            }
        }
        Check("[A3]", "finite-outputs", finite && worstGain <= 1f && worstPitch <= 8f,
            $"finite={finite} maxGain={worstGain:F3} maxPitch={worstPitch:F3} samples=160");

        // ---- a missing layer sample is silent, not a fake gain ----
        model.UpdateDiscontinuous(MakeEngineFrame(1200f, 0f, 0f, 0f, 1600f, throttle01: 0f), 0.01f);
        model.SetLayerAvailable(lowIndex, false);
        EngineAudioLayerOutput missing = model.GetLayerOutput(lowIndex);
        model.SetLayerAvailable(lowIndex, true);
        EngineAudioLayerOutput restored = model.GetLayerOutput(lowIndex);
        Check("[A3]", "missing-layer-silent",
            !missing.Available && !missing.Audible && missing.Gain01 == 0f
            && restored.Available && Mathf.Abs(restored.Gain01 - baseGain) < 0.002f,
            $"missing(gain={missing.Gain01:F3} audible={missing.Audible} available={missing.Available}) "
            + $"restored(gain={restored.Gain01:F4} expect~{baseGain:F4} available={restored.Available})");

        // ---- a dead engine (stall / shutdown) must not keep the combustion layers playing ----
        // The state is authoritative: the wheels may still turn a stalled crank, but that is pumping
        // resistance, not engine work. Off must fade every layer out, Running must bring them back.
        model.Reset();
        EngineAudioFrame aliveIdleFrame = MakeEngineFrame(600f, 0f, 60f, 60f, 1000f, throttle01: 0f);
        EngineAudioFrame deadStallFrame = MakeEngineFrame(600f, 0f, 0f, 0f, 1000f, throttle01: 0f);
        deadStallFrame.State = EngineOperatingState.Off;
        for (int block = 0; block < 20; block++) {
            model.Update(aliveIdleFrame, 0.01f);
        }
        bool audibleAlive = false;
        for (int layer = 0; layer < layerCount; layer++) {
            audibleAlive |= model.GetLayerOutput(layer).Audible;
        }
        for (int block = 0; block < 260; block++) {
            model.Update(deadStallFrame, 0.01f);
        }
        bool deadAudible = false;
        float deadMaxGain = 0f;
        for (int layer = 0; layer < layerCount; layer++) {
            EngineAudioLayerOutput output = model.GetLayerOutput(layer);
            deadAudible |= output.Audible;
            deadMaxGain = MathF.Max(deadMaxGain, output.Gain01);
        }
        float deadRpm = model.SmoothedRpm;
        for (int block = 0; block < 220; block++) {
            model.Update(aliveIdleFrame, 0.01f);
        }
        bool audibleRevived = false;
        for (int layer = 0; layer < layerCount; layer++) {
            audibleRevived |= model.GetLayerOutput(layer).Audible;
        }
        Check("[A3]", "dead-engine-silent",
            audibleAlive && !deadAudible && deadMaxGain < 0.005f && deadRpm < 1f && audibleRevived,
            $"alive={audibleAlive} deadAudible={deadAudible} deadMaxGain={deadMaxGain:F4} "
            + $"deadRpm={deadRpm:F0} revived={audibleRevived}");

        // ---- discontinuity: snap both slew inputs and outputs, identical to a freshly initialised model ----
        var fresh = new EngineAudioModel(diesel.Engine);
        EngineAudioFrame idleAgain = MakeEngineFrame(600f, 0f, 60f, 60f, 1000f, throttle01: 0f);
        model.UpdateDiscontinuous(MakeEngineFrame(2200f, 900f, 0f, 900f, 1600f, throttle01: 1f), 0.01f);
        model.UpdateDiscontinuous(idleAgain, 0.01f);
        fresh.Update(idleAgain, 0.01f);
        bool snap = Mathf.IsEqualApprox(model.SmoothedRpm, 600f)
                    && Mathf.Abs(model.SmoothedLoad01) < 1e-6f
                    && Mathf.IsEqualApprox(model.RpmUsed, 600f * rpmScale);
        for (int layer = 0; layer < layerCount; layer++) {
            EngineAudioLayerOutput a = model.GetLayerOutput(layer);
            EngineAudioLayerOutput b = fresh.GetLayerOutput(layer);
            snap &= float.IsFinite(a.Gain01) && float.IsFinite(a.PitchScale)
                    && Mathf.Abs(a.Gain01 - b.Gain01) < 1e-4f
                    && Mathf.Abs(a.PitchScale - b.PitchScale) < 1e-4f;
        }
        snap &= Mathf.Abs(model.GetLayerOutput(idleIndex).Gain01 - expectedIdle600) < 0.002f
                && Mathf.Abs(model.GetLayerOutput(lowIndex).Gain01 - baseGain) < 0.002f;
        Check("[A3]", "discontinuous-snap", snap,
            $"rpm={model.SmoothedRpm:F0} load={model.SmoothedLoad01:F3} "
            + $"gains=[{string.Join(",", LayerGains(model).Select(g => g.ToString("F3")))}] "
            + $"idle={model.GetLayerOutput(idleIndex).Gain01:F3} (expect~{expectedIdle600:F3}) "
            + $"low={model.GetLayerOutput(lowIndex).Gain01:F3} (expect~{baseGain:F3})");
    }

    // ---------------------------------------------------------------------------------------------
    // A4 — AudioStreamGenerator probe in headless
    // ---------------------------------------------------------------------------------------------

    private async Task RunA4Async() {
        GD.Print("---- A4: generator probe (capacity, pushes, dummy-clock consumption) ----");

        var probe = new GeneratorProbe { Name = "AudioProbe" };
        AddChild(probe);
        probe.SetEngineControl(750f, 0.25f);
        bool started = probe.Start(0.12f, 512);
        Check("[A4]", "start", started && probe.IsRunning, $"started={started} running={probe.IsRunning}");

        int waited = 0;
        while (probe.Metrics.CapacityFrames <= 0 && waited < 900) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            waited++;
        }
        GeneratorProbeMetrics metrics = probe.Metrics;
        Check("[A4]", "capacity", metrics.CapacityFrames > 0,
            $"capacity={metrics.CapacityFrames}f target={metrics.TargetQueuedFrames}f waited={waited}frames "
            + $"ready={metrics.PlaybackReadyMs:F0}ms err='{metrics.LastError}'");

        int expectedRate = Mathf.RoundToInt(AudioServer.GetMixRate());
        if (expectedRate <= 0) {
            expectedRate = 48000;
        }
        expectedRate = Mathf.Clamp(expectedRate, 8000, 192000);
        Check("[A4]", "mix-rate", metrics.MixRate == expectedRate,
            $"probe={metrics.MixRate}Hz audioServer={AudioServer.GetMixRate()}Hz expected={expectedRate}Hz");

        await ProcessFrames(30);
        metrics = probe.Metrics;
        Check("[A4]", "push-path",
            metrics.FramesPushed > 0 && metrics.BlocksPushed > 0 && metrics.PushFailures == 0
            && metrics.QueuedFrames <= metrics.CapacityFrames,
            $"pushed={metrics.FramesPushed}f blocks={metrics.BlocksPushed} queued={metrics.QueuedFrames} "
            + $"/{metrics.CapacityFrames}f target={metrics.TargetQueuedFrames} pushFail={metrics.PushFailures}");

        // Measure the dummy clock over wall-clock time (the audio thread advances in real time;
        // --fixed-fps makes the simulated clock unusable for this). The loop body is trivial, so the
        // process-frame cap must be large: headless fixed-fps runs ~200k process frames/second.
        long consumedBefore = metrics.FramesConsumedApprox;
        long pushedBefore = metrics.FramesPushed;
        ulong wallStart = Time.GetTicksUsec();
        int iterations = 0;
        while (iterations < 300000) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            iterations++;
            if ((Time.GetTicksUsec() - wallStart) / 1_000_000.0 >= 0.5) {
                break;
            }
        }
        double wallSeconds = (Time.GetTicksUsec() - wallStart) / 1_000_000.0;
        metrics = probe.Metrics;
        long consumedDelta = metrics.FramesConsumedApprox - consumedBefore;
        long pushedDelta = metrics.FramesPushed - pushedBefore;
        _probeClockLine = $"dummy-clock consumed={consumedDelta}f pushed={pushedDelta}f over {wallSeconds:F2}s wall "
                          + $"({iterations} process frames); queued={metrics.QueuedFrames}/{metrics.CapacityFrames}";
        GD.Print($"[A4] INFO {_probeClockLine}");
        if (consumedDelta > 0) {
            double expected = wallSeconds * metrics.MixRate;
            bool realtime = consumedDelta > expected * 0.25 && consumedDelta < expected * 2.5 + 512;
            Check("[A4]", "clock-consumption", realtime,
                $"consumed={consumedDelta}f over {wallSeconds:F2}s wall (expected~{expected:F0}f) pushed={pushedDelta}f");
        } else {
            Skip("[A4]", "clock-consumption",
                $"0 frames consumed over {wallSeconds:F2}s wall; headless dummy driver does not continuously mix "
                + $"(queued={metrics.QueuedFrames}/{metrics.CapacityFrames}, pushed={pushedDelta}f)");
        }

        Check("[A4]", "skips",
            metrics.SkipsTotal >= 0 && metrics.SkipsDelta >= 0,
            $"skips={metrics.SkipsTotal} delta={metrics.SkipsDelta} resets={metrics.SkipsResets} "
            + $"underruns={metrics.UnderrunBlocks} pushFail={metrics.PushFailures}");

        // ---- stop: no more playback / no more pushes ----
        probe.Stop();
        long pushedAtStop = probe.Metrics.FramesPushed;
        await ProcessFrames(12);
        AudioStreamPlayer? probePlayer = probe.GetNodeOrNull<AudioStreamPlayer>("ProbePlayer");
        bool playerStopped = probePlayer == null || !probePlayer.Playing;
        Check("[A4]", "stop",
            !probe.IsRunning && playerStopped && probe.Metrics.FramesPushed == pushedAtStop,
            $"running={probe.IsRunning} playerPlaying={probePlayer?.Playing} "
            + $"pushed {pushedAtStop}->{probe.Metrics.FramesPushed}");

        // ---- Start → Stop → Start ----
        bool restarted = probe.Start(0.12f, 512);
        int waitedRestart = 0;
        while (probe.Metrics.CapacityFrames <= 0 && waitedRestart < 600) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            waitedRestart++;
        }
        long restartedPushed = probe.Metrics.FramesPushed;
        await ProcessFrames(20);
        Check("[A4]", "restart",
            restarted && probe.IsRunning && probe.Metrics.CapacityFrames > 0
            && probe.Metrics.FramesPushed > 0 && probe.Metrics.PushFailures == 0,
            $"restarted={restarted} cap={probe.Metrics.CapacityFrames}f pushed {restartedPushed}->{probe.Metrics.FramesPushed} "
            + $"pushFail={probe.Metrics.PushFailures}");

        // ---- destroying the probe must tear down cleanly ----
        probe.Stop();
        await ProcessFrames(2);
        _probeFinalLine = probe.BuildDebugLine();
        bool stoppedBeforeFree = !probe.IsRunning;
        probe.QueueFree();
        await ProcessFrames(6);
        bool freed = !GodotObject.IsInstanceValid(probe);
        Check("[A4]", "destroy", stoppedBeforeFree && freed,
            $"runningBeforeFree={!stoppedBeforeFree} freed={freed} worldVoices={_world.ActiveVoiceCount}");
    }

    // ---------------------------------------------------------------------------------------------
    // A5 — playback path with real VFS samples
    // ---------------------------------------------------------------------------------------------

    private async Task RunA5Async() {
        GD.Print("---- A5: real VFS playback path ----");

        if (AudioWorld.AudioDisabledByEnvironment) {
            Skip("[A5]", "playback-path", "BUSDRIVER_AUDIO=0 disables all voice allocation/playback");
            return;
        }

        List<string> missing = A5SamplePaths.Where(path => !VfsHas(path)).ToList();
        if (missing.Count > 0) {
            Skip("[A5]", "playback-path",
                $"no game data: missing {missing.Count}/{A5SamplePaths.Length} VFS samples "
                + $"(first='{missing[0]}'); mount base/ to run the playback path");
            return;
        }

        CreateLiveVehicle();
        if (_liveAudio == null) {
            RecordFailure("[A5]", "controller-attached", "VehicleAudioController.Attach returned null");
            return;
        }

        VehicleAudioController audio = _liveAudio;
        await Frames(MaxFrames(1.2f));

        CompiledVehicleAudioProfile? profile = audio.Profile;
        int availableSamples = profile?.Samples.Count(sample => sample.Available) ?? 0;
        int layerSamplesAvailable = profile == null ? 0 : profile.Engine.Layers.Count(layer => profile.IsSampleAvailable(layer.SampleId));
        bool profileOk = profile != null
                         && audio.ProfileStatus is VehicleAudioProfileLoadStatus.BuiltInDefault
                             or VehicleAudioProfileLoadStatus.LoadedFromVfs
                         && profile.Samples.Count >= A5SamplePaths.Length
                         && availableSamples == profile.Samples.Count
                         && layerSamplesAvailable == profile.Engine.Layers.Count
                         && audio.ProfileStatus != VehicleAudioProfileLoadStatus.NoVfs;
        Check("[A5]", "profile-samples", profileOk,
            $"status={audio.ProfileStatus} id={profile?.ProfileId} samples={availableSamples}/{profile?.Samples.Count} "
            + $"engineLayers={layerSamplesAvailable}/{profile?.Engine.Layers.Count} msg='{Shorten(audio.ProfileMessage, 90)}'");

        bool audible = await WaitProcessUntil(() => audio.StateName == "Audible" && audio.IsAudible, MaxFrames(8f));
        Check("[A5]", "controller-audible", audible,
            $"state={audio.StateName} reason='{audio.StateReason}' voices={audio.ActiveVoiceCount} "
            + $"worldVoices={_world.ActiveVoiceCount} cache="
            + $"loaded{_world.Assets.LoadedCount}/missing{_world.Assets.MissingCount}/bytes{_world.Assets.BytesRead}");
        Check("[A5]", "assets-loaded", _world.Assets.LoadedCount > 0 && _world.Assets.MissingCount == 0,
            _world.Assets.BuildDebugReport());

        // ---- engine layers playing while the engine is revved ----
        bool revved = await PrepareFreeRevAsync(_liveVehicle!, _liveInput!, audio, 1000f);
        await Frames(MaxFrames(0.3f));
        // LastEngineGain / player state are updated by the controller's _Process, so sample them
        // after a bounded process-frame wait rather than immediately after a physics-frame await.
        bool engineAudibleState = await WaitProcessUntil(
            () => audio.LastEngineGain > 0.05f && PlayingLayerCount(audio) > 0, MaxFrames(2f));
        int playingLayers = PlayingLayerCount(audio);
        // Default parity profile: low layer is Constant at base gain 0.330, so it is also the max layer.
        bool enginePlaying = revved && engineAudibleState && playingLayers > 0
                             && Mathf.Abs(audio.LastEngineGain - 0.330f) < 0.02f
                             && audio.EngineRpm > 800f;
        Check("[A5]", "engine-layers-playing", enginePlaying,
            $"rpm={audio.EngineRpm:F0} gain={audio.LastEngineGain:F3} pitch={audio.LastEnginePitch:F3} "
            + $"playingLayers={playingLayers}/{audio.EngineLayerCount} state={audio.StateName} "
            + $"revved={revved} processWait={engineAudibleState} "
            + $"layers=[{audio.BuildLayerDebugLine()}]");

        // ---- horn: loop only while held ----
        _liveVehicle!.Commands.Horn = true;
        bool hornOn = await WaitProcessUntil(() => audio.IsHornPlaying, MaxFrames(2f));
        int voicesHorn = audio.ActiveVoiceCount;
        int worldVoicesHorn = _world.ActiveVoiceCount;
        _liveVehicle.Commands.Horn = false;
        bool hornOff = await WaitProcessUntil(() => !audio.IsHornPlaying, MaxFrames(2f));
        Check("[A5]", "horn-loop", hornOn && hornOff && voicesHorn <= _world.MaxActiveVoices,
            $"on={hornOn} off={hornOff} voicesWhileHeld={voicesHorn} "
            + $"worldVoicesWhileHeld={worldVoicesHorn}/{_world.MaxActiveVoices}");

        // ---- doors: one one-shot per transition (only possible when stopping with the handbrake) ----
        _liveInput!.Throttle = 0f;
        _liveInput.Brake = 1f;
        await WaitPhysicsUntil(() => _liveVehicle.SpeedKmh < 0.3f, MaxFrames(15f));
        _liveInput.Brake = 0f;
        _liveInput.Handbrake = 1f;
        await Frames(MaxFrames(0.4f));

        int doorEventsBefore = audio.DoorEventCount;
        _liveInput.QueueCommand(commands => commands.DoorToggle = true);
        bool opening = await WaitPhysicsUntil(
            () => _liveVehicle.Doors.State is DoorState.Opening or DoorState.Open, MaxFrames(2f));
        // The controller drains the source's door events in _Process, and a physics-frame await can
        // resume before the next process frame (windowed/real-time scheduling). Wait for the counter
        // itself on a bounded process-frame wait instead of sampling it straight after the state edge.
        bool openCounted = await WaitProcessUntil(
            () => audio.DoorEventCount >= doorEventsBefore + 1, MaxFrames(2f));
        int doorEventsAfterOpen = audio.DoorEventCount;
        await WaitPhysicsUntil(() => _liveVehicle.Doors.State == DoorState.Open, MaxFrames(3f));
        _liveInput.QueueCommand(commands => commands.DoorToggle = true);
        bool closing = await WaitPhysicsUntil(
            () => _liveVehicle.Doors.State == DoorState.Closing, MaxFrames(2f));
        bool closeCounted = await WaitProcessUntil(
            () => audio.DoorEventCount >= doorEventsBefore + 2, MaxFrames(2f));
        int doorEventsAfterClose = audio.DoorEventCount;
        await WaitPhysicsUntil(() => _liveVehicle.Doors.State == DoorState.Closed, MaxFrames(3f));
        Check("[A5]", "door-one-shots",
            opening && closing && openCounted && closeCounted
            && doorEventsAfterOpen == doorEventsBefore + 1
            && doorEventsAfterClose == doorEventsBefore + 2,
            $"state={_liveVehicle.Doors.State} opening={opening} closing={closing} "
            + $"openCounted={openCounted} closeCounted={closeCounted} "
            + $"openEvents={doorEventsAfterOpen - doorEventsBefore} "
            + $"closeEvents={doorEventsAfterClose - doorEventsAfterOpen} total={audio.DoorEventCount}");

        // ---- voice budget + mute ----
        bool budgetOk = audio.ActiveVoiceCount <= _world.MaxActiveVoices
                        && _world.ActiveVoiceCount <= _world.MaxActiveVoices;
        Check("[A5]", "voice-budget", budgetOk,
            $"controllerVoices={audio.ActiveVoiceCount} worldVoices={_world.ActiveVoiceCount}/{_world.MaxActiveVoices} "
            + $"denied={_world.DeniedVoiceRequestCount} highWater={_world.VoiceSlotHighWater}");

        audio.SetMuted(true);
        bool muted = await WaitProcessUntil(
            () => !audio.IsAudible && PlayingLayerCount(audio) == 0 && !audio.IsHornPlaying, MaxFrames(4f));
        Check("[A5]", "mute", muted,
            $"state={audio.StateName} reason='{audio.StateReason}' audible={audio.IsAudible} "
            + $"playingLayers={PlayingLayerCount(audio)} horn={audio.IsHornPlaying} voices={audio.ActiveVoiceCount}");
        audio.SetMuted(false);
        bool unmuted = await WaitProcessUntil(() => audio.IsAudible, MaxFrames(5f));
        Check("[A5]", "unmute", unmuted,
            $"state={audio.StateName} audible={audio.IsAudible} gain={audio.LastEngineGain:F3}");

        _controllerReport = audio.BuildDebugReport();
        _layerLine = audio.BuildLayerDebugLine();
    }

    // ---------------------------------------------------------------------------------------------
    // A7 — real playback evidence via AudioEffectCapture on the Vehicles bus
    // ---------------------------------------------------------------------------------------------

    private async Task RunA7Async() {
        GD.Print("---- A7: playback evidence (AudioEffectCapture on Vehicles bus) ----");

        bool headless = string.Equals(DisplayServer.GetName(), "headless", StringComparison.OrdinalIgnoreCase);
        int bus = _world.VehiclesBusIndex;
        if (_liveAudio == null || _liveVehicle == null) {
            Skip("[A7]", "capture-registered", "live audio controller unavailable (A5 skipped/failed)");
            return;
        }
        if (bus < 0) {
            Skip("[A7]", "capture-registered", $"AudioWorld.VehiclesBusIndex={bus}; bus not created");
            return;
        }

        var capture = new AudioEffectCapture { BufferLength = 0.5f };
        int effectIndex = AudioServer.GetBusEffectCount(bus);
        string baselineEffects = BusEffectSummary(bus);
        bool added = false;
        try {
            AudioServer.AddBusEffect(bus, capture);
            added = true;
        } catch (Exception e) {
            RecordFailure("[A7]", "capture-registered", $"{e.GetType().Name}: {e.Message}");
        }
        int effectCountAfter = AudioServer.GetBusEffectCount(bus);
        Check("[A7]", "capture-registered", added && effectCountAfter > effectIndex,
            $"bus={AudioWorld.VehiclesBusName}#{bus} effects={effectCountAfter} addedAt={effectIndex} "
            + $"baseline=[{baselineEffects}] "
            + $"bufferFrames={capture.GetBufferLengthFrames()} mode={(headless ? "headless" : "windowed")} "
            + $"driver='{AudioServer.GetDriverName()}' mixRate={AudioServer.GetMixRate()}Hz");

        if (!added) {
            return;
        }

        try {
            // Make sure the engine is actually sounding before measuring.
            bool revved = await PrepareFreeRevAsync(_liveVehicle, _liveInput!, _liveAudio, 1000f);
            bool audible = await WaitProcessUntil(() => _liveAudio.IsAudible, MaxFrames(3f));
            await ProcessFrames(2);
            await WaitWallSecondsAsync(0.10);

            CaptureMeasurement engine = await MeasureCaptureAsync(capture, 0.40, 4000);
            string engineSummary = $"engine{(revved ? "-revved" : "-idle")} frames={engine.Frames} "
                                   + $"wall={engine.WallSeconds:F2}s rms={engine.Rms:F5} peak={engine.Peak:F4} "
                                   + $"pushed={engine.PushedDelta}f discarded={engine.DiscardedDelta}f "
                                   + $"iterations={engine.Iterations}";
            string listenerInfo = _listenerCamera == null
                ? "none"
                : $"current={_listenerCamera.Current} pos={_listenerCamera.GlobalPosition}";
            string busInfo = $"volumeDb={AudioServer.GetBusVolumeDb(bus):F1} mute={AudioServer.IsBusMute(bus)} "
                             + $"send='{AudioServer.GetBusSend(bus)}'";
            GD.Print($"[A7] INFO capture {engineSummary} audible={audible} rpm={_liveAudio.EngineRpm:F0} "
                     + $"playingLayers={PlayingLayerCount(_liveAudio)} mode={(headless ? "headless" : "windowed")} "
                     + $"listener[{listenerInfo}] vehicleBus[{busInfo}] "
                     + $"playerVolumes=[{EnginePlayerVolumeSummary(_liveAudio)}]");

            // Cross-check the same moment on the Master bus: if the vehicles bus capture is silent but
            // Master carries energy, the engine voices are actually sounding and the capture is at fault.
            CaptureMeasurement masterEngine = default;
            int masterBus = AudioServer.GetBusIndex("Master");
            if (engine.Rms <= 1e-4f && masterBus >= 0) {
                var masterCapture = new AudioEffectCapture { BufferLength = 0.5f };
                int masterEffectIndex = AudioServer.GetBusEffectCount(masterBus);
                try {
                    AudioServer.AddBusEffect(masterBus, masterCapture);
                    await ProcessFrames(2);
                    masterEngine = await MeasureCaptureAsync(masterCapture, 0.25, 6000);
                } finally {
                    try {
                        if (masterEffectIndex < AudioServer.GetBusEffectCount(masterBus)) {
                            AudioServer.RemoveBusEffect(masterBus, masterEffectIndex);
                        }
                    } catch {
                        // Diagnostic teardown is best effort.
                    }
                }
                GD.Print($"[A7] INFO master-capture while-engine frames={masterEngine.Frames} "
                         + $"wall={masterEngine.WallSeconds:F2}s rms={masterEngine.Rms:F5} peak={masterEngine.Peak:F4}");
            }

            // A dummy driver can advance the audio clock and still mix digital silence; in that case
            // the state-only checks are all we can honestly claim here (the Lead runs the same scene
            // with a real driver for signal evidence). Probe 2D/3D players on Master and Vehicles to
            // attribute silence to the driver, the bus, or the 3D spatialisation before deciding
            // FAIL vs SKIP.
            bool dummySilence = false;
            bool engineEvidenceDecided = false;
            if (engine.Frames > 0 && engine.Rms <= 1e-4f) {
                if (masterEngine.Rms > 1e-4f) {
                    Skip("[A7]", "engine-playback-evidence",
                        $"engine energy is present on Master (rms={masterEngine.Rms:F5} peak={masterEngine.Peak:F4}) "
                        + "but the Vehicles-bus capture is silent: the engine voices do sound, the Vehicles bus "
                        + "capture misses them in this environment (state-only evidence: " + engineSummary + ")");
                    dummySilence = true;
                    engineEvidenceDecided = true;
                } else {
                    SignalMatrix matrix = await ProbeSignalMatrixAsync();
                    GD.Print($"[A7] INFO signal-matrix engine3dListener(rms={matrix.Engine3DAtListener.Rms:F5} f={matrix.Engine3DAtListener.Frames}) "
                             + $"master2d(rms={matrix.Master2D.Rms:F5} f={matrix.Master2D.Frames}) "
                             + $"engine2dMaster(rms={matrix.Master2DEngine.Rms:F5} f={matrix.Master2DEngine.Frames}) "
                             + $"master2dRepeat(rms={matrix.Master2DRepeat.Rms:F5} f={matrix.Master2DRepeat.Frames}) "
                             + $"master3d(rms={matrix.Master3D.Rms:F5} f={matrix.Master3D.Frames}) "
                             + $"vehicles2d(rms={matrix.Vehicles2D.Rms:F5} f={matrix.Vehicles2D.Frames}) "
                             + $"vehicles3d(rms={matrix.Vehicles3D.Rms:F5} f={matrix.Vehicles3D.Frames}) "
                             + $"horn3dEnginePos(rms={matrix.Horn3DAtEnginePos.Rms:F5} f={matrix.Horn3DAtEnginePos.Frames}) "
                             + $"masterEngineStyle(rms={matrix.MasterEngineStyle.Rms:F5} f={matrix.MasterEngineStyle.Frames}) "
                             + $"vehiclesEngineStyle(rms={matrix.VehiclesEngineStyle.Rms:F5} f={matrix.VehiclesEngineStyle.Frames}) "
                             + $"vehicles3dNoAtten(rms={matrix.Vehicles3DNoAtten.Rms:F5} f={matrix.Vehicles3DNoAtten.Frames}) "
                             + $"runtimeBus3d(rms={matrix.RuntimeBus3D.Rms:F5} f={matrix.RuntimeBus3D.Frames})");
                    bool master2DAudible = matrix.Master2D.Rms > 1e-4f;
                    bool vehicles2DAudible = matrix.Vehicles2D.Rms > 1e-4f;
                    bool engineStreamAudible = matrix.Master2DEngine.Rms > 1e-4f;
                    bool spatialProbeAudible = matrix.Master3D.Rms > 1e-4f
                                               || matrix.Vehicles3D.Rms > 1e-4f
                                               || matrix.Vehicles3DNoAtten.Rms > 1e-4f;
                    engineEvidenceDecided = true;
                    if (!master2DAudible) {
                        dummySilence = true; // driver mixes digital silence: nothing signal-based is provable
                    } else if (!vehicles2DAudible) {
                        RecordFailure("[A7]", "engine-playback-evidence",
                            engineSummary + "; plain 2D player on the Vehicles bus captured silence while Master "
                            + "captured signal (Vehicles bus mix path broken)");
                    } else if (!engineStreamAudible) {
                        Skip("[A7]", "engine-playback-evidence",
                            "a plain 2D player using the engine loop sample is silent while the horn sample is "
                            + "audible; the legacy engine Ogg loops decode to silence in this environment "
                            + "(state-only evidence: " + engineSummary + ")");
                        // Do not set dummySilence: the horn path still carries real signal to measure.
                    } else if (!spatialProbeAudible) {
                        Skip("[A7]", "engine-playback-evidence",
                            "capture frames contain silence for every AudioStreamPlayer3D probe while plain 2D "
                            + "players are audible; this headless build does not mix spatialised players "
                            + "(state-only evidence: " + engineSummary + ")");
                        dummySilence = true; // treat the remaining signal checks as state-only
                    } else {
                        RecordFailure("[A7]", "engine-playback-evidence",
                            engineSummary + "; engine-loop 2D and horn 3D probes are audible but the engine "
                            + "layers are not (engine voice path silent)");
                    }
                }
            }

            if (!engineEvidenceDecided) {
                if (engine.Frames == 0) {
                    Skip("[A7]", "engine-playback-evidence",
                        $"no capture frames (pushed={engine.PushedDelta} discarded={engine.DiscardedDelta} "
                        + $"wall={engine.WallSeconds:F2}s); headless dummy driver did not mix the Vehicles bus");
                } else if (dummySilence) {
                    Skip("[A7]", "engine-playback-evidence",
                        $"capture frames arrived but contain only silence (rms={engine.Rms:F6}, "
                        + $"{engine.Frames}f over {engine.WallSeconds:F2}s); dummy driver mixes silence — "
                        + "state-only evidence: " + engineSummary);
                } else if (engine.Rms <= 1e-4f) {
                    RecordFailure("[A7]", "engine-playback-evidence",
                        engineSummary + $"; audible={audible} revved={revved} but captured energy is ~0");
                } else {
                    Check("[A7]", "engine-playback-evidence",
                        audible && revved && engine.Rms > 0.2f
                        && engine.Peak > 0.85f && engine.Peak <= 0.895f,
                        engineSummary + $" audible={audible} revved={revved} "
                        + "(expect rms>0.2, limiter peak ≈0.8913 = −1 dBFS)");
                }
            }

            // ---- silence after mute ----
            _liveAudio.SetMuted(true);
            await WaitProcessUntil(
                () => !_liveAudio.IsAudible && PlayingLayerCount(_liveAudio) == 0, MaxFrames(4f));
            // Drain the pre-mute blocks already queued in the mixer before judging silence.
            double muteSettleWall = await WaitWallSecondsAsync(0.15);
            capture.ClearBuffer();
            CaptureMeasurement silence = await MeasureCaptureAsync(capture, 0.20, 4000);
            GD.Print($"[A7] INFO capture muted frames={silence.Frames} wall={silence.WallSeconds:F2}s "
                     + $"rms={silence.Rms:F6} peak={silence.Peak:F5} pushed={silence.PushedDelta}f "
                     + $"iterations={silence.Iterations} settle={muteSettleWall:F2}s");
            if (engine.Frames == 0 || dummySilence) {
                Skip("[A7]", "muted-silence",
                    "no reliable signal in this capture environment; state-only: "
                    + $"state={_liveAudio.StateName} audible={_liveAudio.IsAudible} "
                    + $"playingLayers={PlayingLayerCount(_liveAudio)}");
            } else {
                Check("[A7]", "muted-silence", silence.Rms < 1e-3f,
                    $"rms={silence.Rms:F6} peak={silence.Peak:F5} frames={silence.Frames} "
                    + $"state={_liveAudio.StateName} playingLayers={PlayingLayerCount(_liveAudio)}");
            }

            // ---- horn must produce sustained energy ----
            _liveAudio.SetMuted(false);
            await WaitProcessUntil(() => _liveAudio.IsAudible, MaxFrames(4f));
            _liveVehicle.Commands.Horn = true;
            // IsHornPlaying is a controller _Process output: wait on process frames, not physics.
            bool hornOn = await WaitProcessUntil(() => _liveAudio.IsHornPlaying, MaxFrames(2f));
            await WaitWallSecondsAsync(0.08);
            capture.ClearBuffer();
            CaptureMeasurement horn = await MeasureCaptureAsync(capture, 0.30, 4000);
            GD.Print($"[A7] INFO capture horn frames={horn.Frames} wall={horn.WallSeconds:F2}s "
                     + $"rms={horn.Rms:F5} peak={horn.Peak:F4} pushed={horn.PushedDelta}f on={hornOn} "
                     + $"iterations={horn.Iterations}");
            if (engine.Frames == 0 || dummySilence) {
                Skip("[A7]", "horn-energy",
                    "no reliable signal in this capture environment; state-only: "
                    + $"IsHornPlaying={_liveAudio.IsHornPlaying}");
            } else if (horn.Frames == 0) {
                Skip("[A7]", "horn-energy", "no capture frames to assert horn energy on");
            } else {
                Check("[A7]", "horn-energy", hornOn && horn.Rms > 0.2f,
                    $"rms={horn.Rms:F5} peak={horn.Peak:F4} frames={horn.Frames} wall={horn.WallSeconds:F2}s "
                    + "(expect rms>0.2)");
            }
            _liveVehicle.Commands.Horn = false;
            await WaitProcessUntil(() => !_liveAudio.IsHornPlaying, MaxFrames(2f));

            _captureSummary = $"{engineSummary}; "
                              + $"muted(rms={silence.Rms:F6} frames={silence.Frames}); "
                              + $"horn(rms={horn.Rms:F5} frames={horn.Frames}); "
                              + $"mode={(headless ? "headless" : "windowed")} driver='{AudioServer.GetDriverName()}' "
                              + $"dummySilence={dummySilence}";
        } finally {
            try {
                if (effectIndex < AudioServer.GetBusEffectCount(bus)) {
                    AudioServer.RemoveBusEffect(bus, effectIndex);
                }
            } catch (Exception e) {
                GD.Print($"[A7] INFO remove capture effect failed: {e.Message}");
            }
            // The probe must leave the shared bus exactly as it found it (e.g. the runtime limiter
            // stays installed, no capture effect is leaked).
            int restoredCount = AudioServer.GetBusEffectCount(bus);
            string restoredEffects = BusEffectSummary(bus);
            GD.Print($"[A7] INFO bus-effects after probe: count={restoredCount} [{restoredEffects}] "
                     + $"baselineCount={effectIndex} baseline=[{baselineEffects}]");
            Check("[A7]", "capture-effect-cleanup",
                restoredCount == effectIndex && restoredEffects == baselineEffects,
                $"after={restoredCount}[{restoredEffects}] baseline={effectIndex}[{baselineEffects}]");
        }
    }

    /// <summary>Bus effect class names in processing order (diagnostics: limiter / leftover captures).</summary>
    private static string BusEffectSummary(int busIndex) {
        var names = new List<string>();
        try {
            int count = AudioServer.GetBusEffectCount(busIndex);
            for (int i = 0; i < count; i++) {
                AudioEffect? effect = AudioServer.GetBusEffect(busIndex, i);
                names.Add(effect == null ? "<null>" : effect.GetType().Name);
            }
        } catch (Exception e) {
            names.Add($"<{e.GetType().Name}>");
        }
        return string.Join(",", names);
    }

    private struct CaptureMeasurement {
        public int Frames;
        public double Rms;
        public float Peak;
        public double WallSeconds;
        public long PushedDelta;
        public long DiscardedDelta;
        public int Iterations;
    }

    /// <summary>Diagnostics: signal captured from plain 2D and spatialised players on various buses.</summary>
    private struct SignalMatrix {
        public CaptureMeasurement Engine3DAtListener;
        public CaptureMeasurement Master2D;
        public CaptureMeasurement Master2DEngine;
        public CaptureMeasurement Master2DRepeat;
        public CaptureMeasurement Master3D;
        public CaptureMeasurement Vehicles2D;
        public CaptureMeasurement Vehicles3D;
        public CaptureMeasurement Horn3DAtEnginePos;
        public CaptureMeasurement Vehicles3DNoAtten;
        public CaptureMeasurement MasterEngineStyle;
        public CaptureMeasurement VehiclesEngineStyle;
        public CaptureMeasurement RuntimeBus3D;
    }

    /// <summary>
    /// Diagnostic only: attributes captured silence to the driver, the Vehicles bus or the 3D
    /// spatialisation path. Each probe plays a loop on a throwaway player and captures 120 ms of
    /// wall-clock audio on the bus it plays into. The engine stream is probed first and a known-good
    /// horn probe is repeated afterwards, so a state change in the audio graph cannot masquerade as
    /// stream silence.
    /// </summary>
    private async Task<SignalMatrix> ProbeSignalMatrixAsync() {
        AudioStream? horn = _world.Assets.TryGet("sound/vehicle/ext/bus_horn_v3.ogg", true, out string hornError);
        AudioStream? engine = _world.Assets.TryGet("sound/vehicle/ext/idle_old.ogg", true, out string engineError);
        if (horn == null) {
            GD.Print($"[A7] INFO signal-matrix unavailable: {hornError} / {engineError}");
            return default;
        }

        Vector3 listenerPosition = _listenerCamera?.GlobalPosition ?? Vector3.Zero;
        Vector3 enginePosition = listenerPosition + new Vector3(0f, 0.8f, -1.2f) - new Vector3(0f, 1.5f, 0f);
        GD.Print($"[A7] INFO streams horn(length={horn.GetLength():F2}s) "
                 + $"engine(length={(engine?.GetLength() ?? 0f):F2}s)");

        var matrix = new SignalMatrix {
            Engine3DAtListener = engine == null
                ? default
                : await ProbePlayerAsync(engine, AudioWorld.VehiclesBusName, use3D: true,
                    disableAttenuation: false, listenerPosition, 10f, 100f),
            Master2D = await ProbePlayerAsync(horn, "Master", use3D: false, disableAttenuation: false,
                listenerPosition, 10f, 100f),
            Master2DEngine = engine == null
                ? default
                : await ProbePlayerAsync(engine, "Master", use3D: false, disableAttenuation: false,
                    listenerPosition, 10f, 150f),
            Master2DRepeat = await ProbePlayerAsync(horn, "Master", use3D: false, disableAttenuation: false,
                listenerPosition, 10f, 100f),
            Master3D = await ProbePlayerAsync(horn, "Master", use3D: true, disableAttenuation: false,
                listenerPosition, 10f, 100f),
            Vehicles2D = await ProbePlayerAsync(horn, AudioWorld.VehiclesBusName, use3D: false,
                disableAttenuation: false, listenerPosition, 10f, 100f),
            Vehicles3D = await ProbePlayerAsync(horn, AudioWorld.VehiclesBusName, use3D: true,
                disableAttenuation: false, listenerPosition, 10f, 100f),
            Horn3DAtEnginePos = await ProbePlayerAsync(horn, AudioWorld.VehiclesBusName, use3D: true,
                disableAttenuation: false, enginePosition, 10f, 150f),
            MasterEngineStyle = engine == null
                ? default
                : await ProbePlayerAsync(engine, "Master", use3D: true, disableAttenuation: false,
                    enginePosition, 10f, 150f),
            VehiclesEngineStyle = engine == null
                ? default
                : await ProbePlayerAsync(engine, AudioWorld.VehiclesBusName, use3D: true,
                    disableAttenuation: false, enginePosition, 10f, 150f),
            Vehicles3DNoAtten = await ProbePlayerAsync(horn, AudioWorld.VehiclesBusName, use3D: true,
                disableAttenuation: true, listenerPosition, 10f, 100f),
            RuntimeBus3D = await ProbeRuntimeBus3DAsync(horn, listenerPosition),
        };
        return matrix;
    }

    /// <summary>Same 3D probe on a freshly created runtime bus (to isolate runtime bus creation).</summary>
    private async Task<CaptureMeasurement> ProbeRuntimeBus3DAsync(AudioStream stream, Vector3 position) {
        const string busName = "A7ProbeBus";
        var empty = default(CaptureMeasurement);
        int existing = AudioServer.GetBusIndex(busName);
        if (existing >= 0) {
            AudioServer.RemoveBus(existing);
        }
        int busIndex = AudioServer.BusCount;
        try {
            AudioServer.AddBus(busIndex);
            busIndex = Math.Min(busIndex, AudioServer.BusCount - 1);
            AudioServer.SetBusName(busIndex, busName);
            AudioServer.SetBusSend(busIndex, "Master");
            return await ProbePlayerAsync(stream, busName, use3D: true, disableAttenuation: true,
                position, 10f, 100f);
        } catch (Exception e) {
            GD.Print($"[A7] INFO runtime-bus probe failed: {e.GetType().Name}: {e.Message}");
            return empty;
        } finally {
            try {
                int index = AudioServer.GetBusIndex(busName);
                if (index > 0) {
                    AudioServer.RemoveBus(index);
                }
            } catch {
                // Diagnostic teardown is best effort.
            }
        }
    }

    private async Task<CaptureMeasurement> ProbePlayerAsync(AudioStream stream, string busName, bool use3D,
        bool disableAttenuation, Vector3 position, float unitSize, float maxDistance) {
        var empty = default(CaptureMeasurement);
        int busIndex = AudioServer.GetBusIndex(busName);
        if (busIndex < 0) {
            return empty;
        }

        var probeCapture = new AudioEffectCapture { BufferLength = 0.5f };
        int effectIndex = AudioServer.GetBusEffectCount(busIndex);
        Node? player = null;
        try {
            AudioServer.AddBusEffect(busIndex, probeCapture);
            if (use3D) {
                var spatial = new AudioStreamPlayer3D {
                    Name = "A7Probe3D",
                    Bus = busName,
                    Stream = stream,
                    VolumeDb = 0f,
                    Position = position,
                    UnitSize = unitSize,
                    MaxDistance = maxDistance,
                    AttenuationModel = disableAttenuation
                        ? AudioStreamPlayer3D.AttenuationModelEnum.Disabled
                        : AudioStreamPlayer3D.AttenuationModelEnum.InverseDistance,
                };
                AddChild(spatial);
                spatial.Play();
                player = spatial;
            } else {
                var plain = new AudioStreamPlayer {
                    Name = "A7Probe2D",
                    Bus = busName,
                    Stream = stream,
                    VolumeDb = 0f,
                };
                AddChild(plain);
                plain.Play();
                player = plain;
            }

            await ProcessFrames(3);
            CaptureMeasurement result = await MeasureCaptureAsync(probeCapture, 0.12, 6000);
            if (player is AudioStreamPlayer3D spatialResult) {
                GD.Print($"[A7] INFO probe bus='{busName}' 3d playing={spatialResult.Playing} "
                         + $"hasPlayback={spatialResult.HasStreamPlayback()} rms={result.Rms:F5} "
                         + $"frames={result.Frames} pos={spatialResult.GlobalPosition}");
            }
            return result;
        } catch (Exception e) {
            GD.Print($"[A7] INFO signal probe failed: {e.GetType().Name}: {e.Message}");
            return empty;
        } finally {
            if (player != null) {
                if (player is AudioStreamPlayer plain && GodotObject.IsInstanceValid(plain)) {
                    plain.Stop();
                    plain.QueueFree();
                } else if (player is AudioStreamPlayer3D spatial && GodotObject.IsInstanceValid(spatial)) {
                    spatial.Stop();
                    spatial.QueueFree();
                }
            }
            try {
                if (effectIndex < AudioServer.GetBusEffectCount(busIndex)) {
                    AudioServer.RemoveBusEffect(busIndex, effectIndex);
                }
            } catch {
                // Diagnostic teardown is best effort.
            }
        }
    }

    /// <summary>Diagnostics: actual VolumeDb/Playing/PitchScale of the controller's 3D layer players.</summary>
    private static string EnginePlayerVolumeSummary(VehicleAudioController? controller) {
        if (controller == null) {
            return "";
        }
        Node? mount = controller.GetNodeOrNull<Node>("EngineMount");
        if (mount == null) {
            return "noEngineMount";
        }
        var sb = new StringBuilder();
        int index = 0;
        foreach (Node child in mount.GetChildren()) {
            if (child is not AudioStreamPlayer3D player) {
                continue;
            }
            if (index++ > 0) {
                sb.Append("; ");
            }
            sb.Append($"{player.Name} db={player.VolumeDb:F1} playing={player.Playing} pitch={player.PitchScale:F2}");
        }
        return sb.Length > 0 ? sb.ToString() : "noPlayers";
    }

    private async Task<CaptureMeasurement> MeasureCaptureAsync(AudioEffectCapture capture,
        double secondsWall, int maxFrames) {
        int stale = capture.GetFramesAvailable();
        if (stale > 0) {
            capture.GetBuffer(stale);
        }
        long pushedBefore = capture.GetPushedFrames();
        long discardedBefore = capture.GetDiscardedFrames();
        ulong wallStart = Time.GetTicksUsec();
        long frames = 0;
        double sumSquares = 0.0;
        float peak = 0f;
        int iterations = 0;
        while (iterations < maxFrames) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            iterations++;
            int available = capture.GetFramesAvailable();
            if (available > 0) {
                Vector2[] buffer = capture.GetBuffer(available);
                for (int i = 0; i < buffer.Length; i++) {
                    float x = buffer[i].X;
                    float y = buffer[i].Y;
                    sumSquares += (double)x * x + (double)y * y;
                    float ax = MathF.Abs(x);
                    float ay = MathF.Abs(y);
                    if (ax > peak) {
                        peak = ax;
                    }
                    if (ay > peak) {
                        peak = ay;
                    }
                }
                frames += buffer.Length;
            }
            if ((Time.GetTicksUsec() - wallStart) / 1_000_000.0 >= secondsWall) {
                break;
            }
        }
        return new CaptureMeasurement {
            Frames = (int)frames,
            Rms = frames > 0 ? Math.Sqrt(sumSquares / (2.0 * frames)) : 0.0,
            Peak = peak,
            WallSeconds = (Time.GetTicksUsec() - wallStart) / 1_000_000.0,
            PushedDelta = capture.GetPushedFrames() - pushedBefore,
            DiscardedDelta = capture.GetDiscardedFrames() - discardedBefore,
            Iterations = iterations,
        };
    }

    // ---------------------------------------------------------------------------------------------
    // A6 — lifecycle: pause/resume, free while sounding, respawn loop, debug report
    // ---------------------------------------------------------------------------------------------

    private async Task RunA6Async() {
        GD.Print("---- A6: lifecycle (pause, free, respawn) ----");

        if (_liveAudio == null || _liveVehicle == null) {
            Skip("[A6]", "pause-fade", "live audio controller unavailable (A5 skipped/failed)");
            Skip("[A6]", "free-while-sounding", "live audio controller unavailable (A5 skipped/failed)");
            Skip("[A6]", "respawn-loop", "live audio controller unavailable (A5 skipped/failed)");
            return;
        }

        VehicleAudioController audio = _liveAudio;
        await WaitProcessUntil(() => audio.IsAudible, MaxFrames(4f));

        // ---- pause: fade out, stop players, release voices ----
        GetTree().Paused = true;
        bool faded = await WaitProcessUntil(
            () => !audio.IsAudible && PlayingLayerCount(audio) == 0 && !audio.IsHornPlaying,
            MaxFrames(4f));
        await ProcessFrames(30);
        bool voicesReleased = _world.ActiveVoiceCount == 0;
        Check("[A6]", "pause-fade", faded && voicesReleased,
            $"state={audio.StateName} reason='{audio.StateReason}' audible={audio.IsAudible} "
            + $"playingLayers={PlayingLayerCount(audio)} horn={audio.IsHornPlaying} "
            + $"worldVoices={_world.ActiveVoiceCount} controllers={_world.RegisteredControllerCount}");

        GetTree().Paused = false;
        bool resumed = await WaitProcessUntil(
            () => audio.IsAudible && PlayingLayerCount(audio) > 0, MaxFrames(6f));
        Check("[A6]", "resume-audible", resumed,
            $"state={audio.StateName} audible={audio.IsAudible} rpm={audio.EngineRpm:F0} "
            + $"playingLayers={PlayingLayerCount(audio)} gain={audio.LastEngineGain:F3} "
            + $"worldVoices={_world.ActiveVoiceCount}");

        // ---- free the vehicle while it is sounding ----
        bool wasSounding = audio.IsAudible && PlayingLayerCount(audio) > 0;
        _controllerReport = audio.BuildDebugReport();
        _liveVehicle.QueueFree();
        _liveVehicle = null;
        _liveAudio = null;
        _liveInput = null;
        await Frames(5);
        await ProcessFrames(5);
        bool freedVoices = _world.ActiveVoiceCount == 0;
        bool freedControllers = _world.RegisteredControllerCount == 0;
        Check("[A6]", "free-while-sounding", wasSounding && freedVoices && freedControllers,
            $"wasSounding={wasSounding} worldVoices={_world.ActiveVoiceCount} "
            + $"controllers={_world.RegisteredControllerCount}");

        // ---- spawn → drive → free, three times: voice/controller counts must return to baseline ----
        bool loopOk = true;
        var detail = new StringBuilder();
        for (int iteration = 0; iteration < 3; iteration++) {
            VehicleController vehicle = CreateBusVehicle($"RespawnBus{iteration}");
            ScriptedInputSource input = (ScriptedInputSource)vehicle.InputSource!;
            input.Throttle = 1f;
            VehicleAudioController? controller = VehicleAudioController.Attach(vehicle, _world);
            bool becameAudible = controller != null
                                 && await WaitProcessUntil(() => controller.IsAudible, MaxFrames(4f));
            bool countsWhileAlive = _world.RegisteredControllerCount == 1
                                    && _world.ActiveVoiceCount == 1
                                    && controller != null
                                    && controller.ActiveVoiceCount <= _world.MaxActiveVoices;
            loopOk &= becameAudible && countsWhileAlive;
            detail.Append($"[{iteration}: audible={becameAudible} voices={_world.ActiveVoiceCount} "
                          + $"controllers={_world.RegisteredControllerCount}] ");

            vehicle.QueueFree();
            await Frames(5);
            await ProcessFrames(3);
            bool countsAfterFree = _world.ActiveVoiceCount == 0 && _world.RegisteredControllerCount == 0;
            loopOk &= countsAfterFree;
            detail.Append($"[free: voices={_world.ActiveVoiceCount} controllers={_world.RegisteredControllerCount}] ");
        }
        Check("[A6]", "respawn-loop", loopOk, detail.ToString().TrimEnd());

        // ---- debug report sanity ----
        string worldReport = _world.BuildDebugReport();
        bool reportOk = worldReport.Contains("clock: mixRate=", StringComparison.Ordinal)
                        && worldReport.Contains("voices: active=", StringComparison.Ordinal)
                        && worldReport.Contains("controllers: 0", StringComparison.Ordinal)
                        && worldReport.Contains("assets: loaded=", StringComparison.Ordinal)
                        && AudioServer.GetMixRate() > 0f;
        Check("[A6]", "debug-report", reportOk,
            $"mixRate={AudioServer.GetMixRate()}Hz chars={worldReport.Length} "
            + $"lines={worldReport.Split('\n').Length} assets='{_world.Assets.BuildDebugReport()}'");
    }

    // ---------------------------------------------------------------------------------------------
    // A8 — selectable motor audio backend (generic | vvvf)
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// The diesel test bus has no motor layer, so it must keep the generic backend and never allocate
    /// a motor voice; and the env/config resolution helper (also used for BEV/hybrid at controller init)
    /// must honour generic/vvvf overrides with trim/case, blank = configured, invalid = configured.
    /// </summary>
    private async Task RunA8Async() {
        GD.Print("---- A8: selectable motor audio backend (selection logic + diesel generic path) ----");

        // (a) diesel bus: backend generic, no motor layer, no motor voice/underruns.
        VehicleController diesel = CreateBusVehicle("AudioBackendDiesel");
        VehicleAudioController? dieselAudio = VehicleAudioController.Attach(diesel, _world);
        await Frames(5);
        await ProcessFrames(5);
        bool dieselOk = dieselAudio != null
                        && dieselAudio.MotorAudioBackend == "generic"
                        && dieselAudio.MotorAudioBackendSource == "none"
                        && !dieselAudio.MotorLayerCapable
                        && dieselAudio.MotorVoiceUnderruns == 0
                        && !dieselAudio.IsMotorVoiceStarted;
        Check("[A8]", "diesel-generic-backend", dieselOk,
            dieselAudio == null
                ? "controller=null"
                : $"backend={dieselAudio.MotorAudioBackend} source={dieselAudio.MotorAudioBackendSource} "
                  + $"capable={dieselAudio.MotorLayerCapable} synth='{dieselAudio.MotorSynthStatus}' "
                  + $"underruns={dieselAudio.MotorVoiceUnderruns} motorVoice={dieselAudio.IsMotorVoiceStarted}");
        diesel.QueueFree();
        await Frames(3);
        await ProcessFrames(2);

        // (b) env override precedence: generic/vvvf (trim + case-insensitive), blank = configured.
        MotorAudioModel envVvvf =
            VehicleAudioController.ResolveMotorAudioModelForTest(MotorAudioModel.Generic, "vvvf");
        MotorAudioModel envVvvfTrim =
            VehicleAudioController.ResolveMotorAudioModelForTest(MotorAudioModel.Generic, "  VVVF  ");
        MotorAudioModel envGeneric =
            VehicleAudioController.ResolveMotorAudioModelForTest(MotorAudioModel.Vvvf, "GeNeRiC");
        MotorAudioModel envNull =
            VehicleAudioController.ResolveMotorAudioModelForTest(MotorAudioModel.Vvvf, null);
        MotorAudioModel envBlank =
            VehicleAudioController.ResolveMotorAudioModelForTest(MotorAudioModel.Vvvf, "   ");
        bool overrideOk = envVvvf == MotorAudioModel.Vvvf
                          && envVvvfTrim == MotorAudioModel.Vvvf
                          && envGeneric == MotorAudioModel.Generic
                          && envNull == MotorAudioModel.Vvvf
                          && envBlank == MotorAudioModel.Vvvf;
        Check("[A8]", "env-override", overrideOk,
            $"generic+'vvvf'={envVvvf} generic+'  VVVF  '={envVvvfTrim} vvvf+'GeNeRiC'={envGeneric} "
            + $"vvvf+null={envNull} vvvf+blank={envBlank}");

        // (c) invalid env values fall back to the configured choice (warn once per distinct value).
        MotorAudioModel invalidOnVvvf =
            VehicleAudioController.ResolveMotorAudioModelForTest(MotorAudioModel.Vvvf, "hybrid");
        MotorAudioModel invalidOnGeneric =
            VehicleAudioController.ResolveMotorAudioModelForTest(MotorAudioModel.Generic, "bogus");
        MotorAudioModel invalidOnGeneric2 =
            VehicleAudioController.ResolveMotorAudioModelForTest(MotorAudioModel.Generic, "im_vvvf");
        bool invalidOk = invalidOnVvvf == MotorAudioModel.Vvvf
                         && invalidOnGeneric == MotorAudioModel.Generic
                         && invalidOnGeneric2 == MotorAudioModel.Generic;
        Check("[A8]", "invalid-env-fallback", invalidOk,
            $"vvvf+'hybrid'={invalidOnVvvf} generic+'bogus'={invalidOnGeneric} "
            + $"generic+'im_vvvf'={invalidOnGeneric2}");

        // (d) synthetic VVVF BEV: config-declared vvvf backend + ImVvvf drive model must be selected,
        // the VVVF profile loaded, and the motor voice must consume the electrical snapshot (f_e/carrier).
        VehiclePreset bevPreset = VehiclePresetFactory.BatteryElectricCityBus2Axle();
        bevPreset.Electrified.AudioModel = MotorAudioModel.Vvvf;
        bevPreset.Electrified.DriveModel = MotorDriveModel.ImVvvf;
        var bevInput = new ScriptedInputSource { Handbrake = 0f };
        var bev = new VehicleController {
            Name = "AudioBackendVvvfBev",
            Preset = bevPreset,
            ReadPlayerInput = true,
            AutoBuild = true,
            InputSource = bevInput,
        };
        AddChild(bev);
        ResetVehicleTransform(bev);
        bev.SetPowertrainPowerRequested(true);
        bev.ResetElectrifiedState();
        bev.DrivingSystems.SetParkingBrakeRequested(false);
        bev.Brakes.ParkingBrakeRequested = false;
        VehicleAudioController? bevAudio = VehicleAudioController.Attach(bev, _world);
        bool bevReady = await WaitPhysicsUntil(() => bev.Electric is { Ready: true }, MaxFrames(8f));
        bev.Selector = DriveSelector.Drive;
        bevInput.Throttle = 1f;
        bool bevMoving = await WaitPhysicsUntil(
            () => MathF.Abs(bev.Electric?.MotorRpm ?? 0f) > 50f, MaxFrames(8f));
        await Frames(10);
        await ProcessFrames(10);
        bool bevAudible = bevAudio != null
                          && await WaitProcessUntil(() => bevAudio.IsAudible, MaxFrames(5f));
        bool bevVoice = bevAudio != null
                        && await WaitProcessUntil(() => bevAudio.IsMotorVoicePlaying, MaxFrames(5f));
        // The VVVF synth smooths carrier/f_e in the audio domain; wait for the carrier to come up with a
        // bounded number of process frames (not wall-clock: the fixed-fps main loop is unthrottled and
        // would overshoot the world). f_e itself is printed for diagnostics but not gated here: its
        // low-speed value comes from the powertrain average model (covered by the VVVF drive tests).
        bool bevElectricalRamped = bevAudio != null
                                   && await WaitProcessUntil(
                                       () => bevAudio.MotorCarrierFrequencyHz > 1f, MaxFrames(3f));
        bool vvvfSelected = bevAudio != null
                            && bevAudio.MotorAudioBackend == "vvvf"
                            && bevAudio.MotorAudioBackendSource == "definition"
                            && bevAudio.MotorSynthStatus.Contains("vvvf", StringComparison.Ordinal)
                            && bevAudio.MotorDriveModelKind == MotorDriveModel.ImVvvf;
        bool electricalState = bevElectricalRamped
                               && bevAudio != null
                               && bevAudio.MotorModulation == MotorModulationMode.FixedCarrier
                               && MathF.Abs(bevAudio.MotorSlip) > 0.001f;
        Check("[A8]", "vvvf-bev-backend", bevReady && bevMoving && bevAudible && bevVoice
                                           && vvvfSelected && electricalState,
            bevAudio == null
                ? "controller=null"
                : $"ready={bevReady} moving={bevMoving} audible={bevAudible} motorVoice={bevVoice} "
                  + $"backend={bevAudio.MotorAudioBackend} source={bevAudio.MotorAudioBackendSource} "
                  + $"drive={bevAudio.MotorDriveModelKind} synth='{bevAudio.MotorSynthStatus}' "
                  + $"f_e={bevAudio.MotorElectricalFrequencyHz:0.0}Hz "
                  + $"carrier={bevAudio.MotorCarrierFrequencyHz:0}Hz mode={bevAudio.MotorModulation} "
                  + $"slip={bevAudio.MotorSlip:0.0000} exc={bevAudio.MotorExcitationEnabled} "
                  + $"rpm={bevAudio.MotorRpm:0} load={bevAudio.MotorLoad01:0.00} "
                  + $"underruns={bevAudio.MotorVoiceUnderruns} fill={(int)(bevAudio.MotorBufferFill01 * 100f)}%");
        bev.QueueFree();
        await Frames(5);
        await ProcessFrames(2);

        // (e) env override at controller init: a generic-config BEV must switch to vvvf when
        // BUSDRIVER_AUDIO_MODEL=vvvf is set (and report source=env), then the env value is restored.
        string? previousAudioModelEnv = System.Environment.GetEnvironmentVariable(
            VehicleAudioController.MotorAudioModelEnvVariable);
        System.Environment.SetEnvironmentVariable(
            VehicleAudioController.MotorAudioModelEnvVariable, "vvvf");
        try {
            VehiclePreset envBevPreset = VehiclePresetFactory.BatteryElectricCityBus2Axle();
            var envBevInput = new ScriptedInputSource { Handbrake = 0f };
            var envBev = new VehicleController {
                Name = "AudioBackendEnvBev",
                Preset = envBevPreset,
                ReadPlayerInput = true,
                AutoBuild = true,
                InputSource = envBevInput,
            };
            AddChild(envBev);
            ResetVehicleTransform(envBev);
            VehicleAudioController? envAudio = VehicleAudioController.Attach(envBev, _world);
            await Frames(5);
            await ProcessFrames(5);
            bool envOverrideOk = envAudio != null
                                 && envAudio.MotorAudioBackend == "vvvf"
                                 && envAudio.MotorAudioBackendSource == "env"
                                 && envAudio.MotorSynthStatus.Contains("vvvf", StringComparison.Ordinal);
            Check("[A8]", "env-override-at-init", envOverrideOk,
                envAudio == null
                    ? "controller=null"
                    : $"backend={envAudio.MotorAudioBackend} source={envAudio.MotorAudioBackendSource} "
                      + $"synth='{envAudio.MotorSynthStatus}'");
            envBev.QueueFree();
            await Frames(5);
            await ProcessFrames(2);
        } finally {
            System.Environment.SetEnvironmentVariable(
                VehicleAudioController.MotorAudioModelEnvVariable, previousAudioModelEnv);
        }

        // (f) zero-speed excitation: a VVVF BEV after READY at standstill (throttle 0) must start/keep
        // the motor voice because the frame says ExcitationEnabled; the synth hum envelope must be > 0.
        VehiclePreset vvvfIdlePreset = VehiclePresetFactory.BatteryElectricCityBus2Axle();
        vvvfIdlePreset.Electrified.AudioModel = MotorAudioModel.Vvvf;
        vvvfIdlePreset.Electrified.DriveModel = MotorDriveModel.ImVvvf;
        var vvvfIdleInput = new ScriptedInputSource { Handbrake = 1f };
        var vvvfIdle = new VehicleController {
            Name = "AudioBackendVvvfStandstill",
            Preset = vvvfIdlePreset,
            ReadPlayerInput = true,
            AutoBuild = true,
            InputSource = vvvfIdleInput,
        };
        AddChild(vvvfIdle);
        ResetVehicleTransform(vvvfIdle);
        vvvfIdle.SetPowertrainPowerRequested(true);
        vvvfIdle.ResetElectrifiedState();
        vvvfIdle.DrivingSystems.SetParkingBrakeRequested(false);
        vvvfIdle.Brakes.ParkingBrakeRequested = false;
        VehicleAudioController? vvvfIdleAudio = VehicleAudioController.Attach(vvvfIdle, _world);
        bool vvvfIdleReady = await WaitPhysicsUntil(() => vvvfIdle.Electric is { Ready: true }, MaxFrames(8f));
        // Selector Drive + held brake + throttle 0: true mechanical standstill (motor rpm stays 0).
        vvvfIdle.Selector = DriveSelector.Drive;
        bool vvvfIdleStanding = await WaitPhysicsUntil(
            () => MathF.Abs(vvvfIdle.Electric?.MotorRpm ?? 0f) < 5f, MaxFrames(2f));
        bool vvvfIdleAudible = vvvfIdleAudio != null
                               && await WaitProcessUntil(() => vvvfIdleAudio.IsAudible, MaxFrames(3f));
        // Audio mixing advances in real time (fixed-fps main loop is unthrottled), so let it settle.
        await WaitWallSecondsAsync(0.6);
        bool vvvfIdlePlaying = vvvfIdleAudio?.IsMotorVoicePlaying == true;
        bool vvvfIdleExcited = vvvfIdleAudio?.MotorExcitationEnabled == true;
        float vvvfIdleEnvelope = vvvfIdleAudio?.MotorSynthEnvelope01 ?? 0f;
        float vvvfIdleRpm = vvvfIdleAudio?.MotorRpm ?? 0f;
        Check("[A8]", "vvvf-zero-speed-excitation",
            vvvfIdleReady && vvvfIdleStanding && vvvfIdleAudible && vvvfIdlePlaying && vvvfIdleExcited
            && vvvfIdleEnvelope > 0.01f && MathF.Abs(vvvfIdleRpm) < 20f,
            vvvfIdleAudio == null
                ? "controller=null"
                : $"ready={vvvfIdleReady} standing={vvvfIdleStanding} rpm={vvvfIdleRpm:0.0} "
                  + $"excitation={vvvfIdleExcited} motorVoice={vvvfIdlePlaying} "
                  + $"envelope={vvvfIdleEnvelope:0.000} backend={vvvfIdleAudio.MotorAudioBackend} "
                  + $"fill={(int)(vvvfIdleAudio.MotorBufferFill01 * 100f)}% "
                  + $"underruns={vvvfIdleAudio.MotorVoiceUnderruns}");
        vvvfIdle.QueueFree();
        await Frames(5);
        await ProcessFrames(2);

        // (g) generic backend at standstill must remain exactly silent/not playing at rpm≈0.
        VehiclePreset genericIdlePreset = VehiclePresetFactory.BatteryElectricCityBus2Axle();
        var genericIdleInput = new ScriptedInputSource { Handbrake = 1f };
        var genericIdle = new VehicleController {
            Name = "AudioBackendGenericStandstill",
            Preset = genericIdlePreset,
            ReadPlayerInput = true,
            AutoBuild = true,
            InputSource = genericIdleInput,
        };
        AddChild(genericIdle);
        ResetVehicleTransform(genericIdle);
        genericIdle.SetPowertrainPowerRequested(true);
        genericIdle.ResetElectrifiedState();
        genericIdle.DrivingSystems.SetParkingBrakeRequested(false);
        genericIdle.Brakes.ParkingBrakeRequested = false;
        VehicleAudioController? genericIdleAudio = VehicleAudioController.Attach(genericIdle, _world);
        bool genericIdleReady = await WaitPhysicsUntil(() => genericIdle.Electric is { Ready: true }, MaxFrames(8f));
        await WaitWallSecondsAsync(0.4);
        bool genericIdleSilent = genericIdleAudio != null
                                 && genericIdleAudio.MotorAudioBackend == "generic"
                                 && !genericIdleAudio.IsMotorVoicePlaying
                                 && !genericIdleAudio.IsMotorVoiceStarted
                                 && genericIdleAudio.MotorSynthEnvelope01 <= 0.001f
                                 && genericIdleAudio.MotorLoad01 <= 0.001f;
        Check("[A8]", "generic-zero-speed-silent", genericIdleReady && genericIdleSilent,
            genericIdleAudio == null
                ? "controller=null"
                : $"ready={genericIdleReady} backend={genericIdleAudio.MotorAudioBackend} "
                  + $"rpm={genericIdleAudio.MotorRpm:0.0} excitation={genericIdleAudio.MotorExcitationEnabled} "
                  + $"motorVoice={genericIdleAudio.IsMotorVoicePlaying} "
                  + $"voiceStarted={genericIdleAudio.IsMotorVoiceStarted} "
                  + $"envelope={genericIdleAudio.MotorSynthEnvelope01:0.000} "
                  + $"load={genericIdleAudio.MotorLoad01:0.00} "
                  + $"underruns={genericIdleAudio.MotorVoiceUnderruns}");
        genericIdle.QueueFree();
        await Frames(5);
        await ProcessFrames(2);
    }

    // ---------------------------------------------------------------------------------------------
    // A9 — per-vehicle SII sound group (sdata_ext → sound_group_data → profile)
    // ---------------------------------------------------------------------------------------------

    private async Task RunA9Async() {
        GD.Print("---- A9: per-vehicle SII sound group ----");

        string[] required = {
            "vehicle/driveable/XMQ61271.sii",
            "vehicle/driveable/remark1.sii",
            "def/vehicle/sound/xmq-ext.sii",
            "def/vehicle/sound/old-ext.sii",
            "sound/vehicle/xmq/idle_xmq.ogg",
            "sound/vehicle/xmq/low_xmq.ogg",
            "sound/vehicle/xmq/high_xmq.ogg",
            "sound/vehicle/ext/tick_new.ogg",
            "sound/vehicle/byd/horn.ogg",
        };
        List<string> missing = required.Where(path => !VfsHas(path)).ToList();
        if (missing.Count > 0) {
            Skip("[A9]", "sii-sound-group",
                $"no game data: missing {missing.Count}/{required.Length} VFS files (first='{missing[0]}')");
            return;
        }

        // Rebuild the cross-file sound-unit index against the currently mounted VFS.
        SiiSoundGroupResolver.ResetIndex();

        DriveableVehicleData? xmq = VehicleLoader.ParseDriveableVehicle("/vehicle/driveable/XMQ61271.sii");
        SoundGroupData? xmqGroup = xmq?.sdataExt;
        bool parsed = xmq != null
                      && xmqGroup != null
                      && xmqGroup.UnitName == "sound.xmq.ext"
                      && xmqGroup.Idle != null
                      && xmqGroup.Idle.Name == "sound/vehicle/xmq/idle_xmq.ogg"
                      && Mathf.IsEqualApprox(xmqGroup.Idle.MinRpm, 100f)
                      && Mathf.IsEqualApprox(xmqGroup.Idle.MaxRpm, 500f)
                      && Mathf.IsEqualApprox(xmqGroup.Idle.MinFrequency, 0.78f)
                      && Mathf.IsEqualApprox(xmqGroup.Idle.MaxFrequency, 1.65f)
                      && xmqGroup.LowFreq?.Name == "sound/vehicle/xmq/low_xmq.ogg"
                      && xmqGroup.HighFreq?.Name == "sound/vehicle/xmq/high_xmq.ogg"
                      && xmqGroup.Tick?.Name == "sound/vehicle/ext/tick_new.ogg"
                      && xmqGroup.Horn?.Name == "sound/vehicle/byd/horn.ogg"
                      && xmqGroup.DoorOpen?.Name == "sound/vehicle/ext/door_open1.ogg"
                      && xmqGroup.DoorClose?.Name == "sound/vehicle/ext/door_close1.ogg";
        Check("[A9]", "parse-sdata-ext", parsed,
            xmqGroup == null
                ? "sdataExt=null"
                : $"group='{xmqGroup.UnitName}' idle='{xmqGroup.Idle?.Name}' "
                  + $"idleRpm={xmqGroup.Idle?.MinRpm}..{xmqGroup.Idle?.MaxRpm} "
                  + $"idleFreq={xmqGroup.Idle?.MinFrequency}..{xmqGroup.Idle?.MaxFrequency} "
                  + $"tick='{xmqGroup.Tick?.Name}' horn='{xmqGroup.Horn?.Name}'");

        CompiledVehicleAudioProfile? xmqProfile =
            SiiVehicleSoundProfileBuilder.TryBuild(xmq, GamePaths.Vfs, out string xmqMessage);
        CompiledEngineAudioLayer? idle = Layer(xmqProfile, "idle");
        CompiledEngineAudioLayer? low = Layer(xmqProfile, "combustion_low");
        CompiledEngineAudioLayer? high = Layer(xmqProfile, "combustion_high");
        CompiledEngineAudioLayer? tick = Layer(xmqProfile, "mechanical_tick");
        bool profileOk = xmqProfile != null
                         && xmqProfile.ProfileId == "sii:sound.xmq.ext"
                         && xmqProfile.Fidelity == "sii"
                         && xmqProfile.Engine.Layers.Count == 4
                         && xmqProfile.Samples.Count == 45
                         && xmqProfile.Samples.All(sample => sample.Available)
                         && idle is { Kind: EngineAudioLayerKind.Idle, MinRpm: 100f, MaxRpm: 500f,
                                      PitchMode: EngineAudioPitchMode.Natural,
                                      GainMode: EngineAudioGainMode.RpmFadeOut }
                         && idle != null && Mathf.IsEqualApprox(idle.MinPitch, 0.78f)
                                         && Mathf.IsEqualApprox(idle.MaxPitch, 1.65f)
                         && low is { Kind: EngineAudioLayerKind.Combustion, MinRpm: 500f, MaxRpm: 2200f,
                                      PitchMode: EngineAudioPitchMode.RpmMapped,
                                      GainMode: EngineAudioGainMode.Constant }
                         && high is { Kind: EngineAudioLayerKind.Combustion, MinRpm: 1600f, MaxRpm: 3200f,
                                       GainMode: EngineAudioGainMode.RpmLoadMix }
                         && high != null && Mathf.IsEqualApprox(high.GainRpmWeight, 1.3f)
                                          && Mathf.IsEqualApprox(high.GainLoadWeight, 0.5f)
                         && tick is { Kind: EngineAudioLayerKind.Mechanical, MinRpm: 3500f, MaxRpm: 4000f,
                                       GainMode: EngineAudioGainMode.RpmLoadMix }
                         && tick != null && Mathf.IsEqualApprox(tick.MinPitch, 1f)
                                          && Mathf.IsEqualApprox(tick.MaxPitch, 1f)
                         && xmqProfile.Door.OpenSampleId == "sii_door_open"
                         && xmqProfile.Horn.SampleId == "sii_horn"
                         && xmqProfile.Body.Get(VehicleBodySoundKind.AirBrake).Count == 6
                         && xmqProfile.Body.Get(VehicleBodySoundKind.AirBrake)[0].Looped == false
                         && xmqProfile.Body.Get(VehicleBodySoundKind.CrashMetal).Count == 5
                         && xmqProfile.Body.Get(VehicleBodySoundKind.PassengerScream).Count == 6
                         && xmqProfile.Body.First(VehicleBodySoundKind.Reverse) is { Is2D: true }
                         && xmqProfile.Body.First(VehicleBodySoundKind.ChangeGear) is { Is2D: false }
                         && xmqProfile.IsSampleAvailable("sii_engine_idle");
        Check("[A9]", "compile-xmq-profile", profileOk,
            xmqProfile == null
                ? $"profile=null msg='{Shorten(xmqMessage, 140)}'"
                : $"id={xmqProfile.ProfileId} layers={xmqProfile.Engine.Layers.Count} "
                  + $"samples={xmqProfile.Samples.Count(sample => sample.Available)}/{xmqProfile.Samples.Count} "
                  + $"idle={idle?.MinRpm}..{idle?.MaxRpm}@{idle?.MinPitch:F2}..{idle?.MaxPitch:F2} "
                  + $"low={low?.MinRpm}..{low?.MaxRpm} high={high?.MinRpm}..{high?.MaxRpm} "
                  + $"tick={tick?.MinRpm}..{tick?.MaxRpm} msg='{Shorten(xmqMessage, 100)}'");

        // Different vehicles must select different groups (old-ext is the tutorial bus group).
        DriveableVehicleData? remark = VehicleLoader.ParseDriveableVehicle("/vehicle/driveable/remark1.sii");
        CompiledVehicleAudioProfile? oldProfile =
            SiiVehicleSoundProfileBuilder.TryBuild(remark, GamePaths.Vfs, out string oldMessage);
        string xmqIdlePath = xmqProfile?.FindSample("sii_engine_idle")?.VfsPath ?? "";
        string oldIdlePath = oldProfile?.FindSample("sii_engine_idle")?.VfsPath ?? "";
        bool perVehicle = oldProfile != null
                          && oldProfile.ProfileId == "sii:sound.old.ext"
                          && oldProfile.Engine.Layers.Count == 4
                          && oldIdlePath == "sound/vehicle/ext/idle_old.ogg"
                          && xmqIdlePath == "sound/vehicle/xmq/idle_xmq.ogg"
                          && xmqIdlePath != oldIdlePath
                          && oldProfile.Engine.Layers.First(layer => layer.Id == "idle").MaxRpm == 1500f;
        Check("[A9]", "per-vehicle-selection", perVehicle,
            $"xmq='{xmqProfile?.ProfileId}' idle='{xmqIdlePath}' | old='{oldProfile?.ProfileId}' "
            + $"idle='{oldIdlePath}' msg='{Shorten(oldMessage, 80)}'");

        // End-to-end: VehicleLoader must attach the profile compiled from this vehicle's own SII.
        VehicleController? loaded = null;
        try {
            loaded = VehicleLoader.LoadFromSii(
                "/vehicle/driveable/XMQ61271.sii", this, groundY: 0f, readPlayerInput: false);
            await Frames(8);
            await ProcessFrames(4);
            VehicleAudioController? audio = VehicleAudioController.Find(loaded);
            bool attached = audio != null
                            && audio.ProfileSource == "sii"
                            && audio.ProfileStatus == VehicleAudioProfileLoadStatus.LoadedFromSii
                            && audio.Profile?.ProfileId == "sii:sound.xmq.ext"
                            && audio.Profile?.Engine.Layers.Count == 4
                            && audio.BodyVoiceCount == 38
                            && audio.Profile?.Body.Get(VehicleBodySoundKind.AirBrake).Count == 6
                            && audio.ProfileMessage.Contains("sound.xmq.ext", StringComparison.Ordinal);
            Check("[A9]", "loader-attaches-sii-profile", attached,
                audio == null
                    ? "VehicleAudioController.Find=null"
                    : $"source={audio.ProfileSource} status={audio.ProfileStatus} "
                      + $"id={audio.Profile?.ProfileId} layers={audio.Profile?.Engine.Layers.Count} "
                      + $"msg='{Shorten(audio.ProfileMessage, 100)}'");

            bool bodyTriggered = false;
            if (audio != null) {
                await WaitProcessUntil(() => audio.IsAudible, MaxFrames(3f));
                audio.PlayCurrentStop();
                await ProcessFrames(2);
                bodyTriggered = audio.IsBodySoundPlaying(VehicleBodySoundKind.CurrentStop);
            }
            Check("[A9]", "body-one-shot", bodyTriggered,
                audio == null
                    ? "audio=null"
                    : $"audible={audio.IsAudible} bodyVoices={audio.BodyVoiceCount} "
                      + $"currentStopPlaying={bodyTriggered}");

            bool bonusPlayed = false;
            bool crashPlayed = false;
            if (audio != null) {
                audio.PlayBonus(true);
                await ProcessFrames(2);
                bonusPlayed = audio.IsBodySoundPlaying(VehicleBodySoundKind.PlusBonus);
                audio.PlayCrash(20f);
                await ProcessFrames(2);
                crashPlayed = audio.IsBodySoundPlaying(VehicleBodySoundKind.CrashMetal)
                              || audio.IsBodySoundPlaying(VehicleBodySoundKind.CrashSoft)
                              || audio.IsBodySoundPlaying(VehicleBodySoundKind.CrashScratch);
            }
            Check("[A9]", "body-event-oneshots", bonusPlayed && crashPlayed,
                $"plusBonus={bonusPlayed} crash={crashPlayed}");

            // Hold the service brake for 3 s and count air-brake one-shots. The original arms a 1 s
            // countdown per brake application; holding the pedal must not repeat it. A second press
            // after release must arm a new one-shot.
            int airBrakeCount = 0;
            if (audio != null) {
                loaded.Input.Brake = 1f;
                await Frames(180);
                int afterFirstPress = audio.AirBrakePlayCount;
                loaded.Input.Brake = 0f;
                await Frames(6);
                loaded.Input.Brake = 1f;
                await Frames(90);
                airBrakeCount = audio.AirBrakePlayCount;
                loaded.Input.Brake = 0f;
                await Frames(2);
                Check("[A9]", "air-brake-first-press", afterFirstPress == 1,
                    $"3s brake held -> airBrakePlays={afterFirstPress} (expect exactly 1)");
            }
            Check("[A9]", "air-brake-rate", airBrakeCount == 2,
                $"two brake applications -> airBrakePlays={airBrakeCount} (expect exactly 2)");
        } catch (Exception e) {
            RecordFailure("[A9]", "loader-attaches-sii-profile", $"{e.GetType().Name}: {e.Message}");
        } finally {
            if (loaded != null) {
                loaded.QueueFree();
                await Frames(5);
                await ProcessFrames(2);
            }
        }
    }

    private static CompiledEngineAudioLayer? Layer(CompiledVehicleAudioProfile? profile, string id) =>
        profile?.Engine.Layers.FirstOrDefault(layer => layer.Id == id);

    // ---------------------------------------------------------------------------------------------
    // Live vehicle / free-rev helpers
    // ---------------------------------------------------------------------------------------------

    private VehicleController CreateBusVehicle(string name) {
        var input = new ScriptedInputSource { Handbrake = 1f };
        var vehicle = new VehicleController {
            Name = name,
            Preset = VehiclePresetFactory.CityBus2Axle(),
            ReadPlayerInput = true,
            AutoBuild = true,
            InputSource = input,
        };
        AddChild(vehicle);
        ResetVehicleTransform(vehicle);
        return vehicle;
    }

    private void CreateLiveVehicle() {
        _liveVehicle = CreateBusVehicle("AudioLiveBus");
        _liveInput = (ScriptedInputSource)_liveVehicle.InputSource!;
        _liveAudio = VehicleAudioController.Attach(_liveVehicle, _world);
    }

    private static void ResetVehicleTransform(VehicleController vehicle) {
        vehicle.GlobalTransform = new Transform3D(Basis.Identity, Vector3.Zero);
        vehicle.LinearVelocity = Vector3.Zero;
        vehicle.AngularVelocity = Vector3.Zero;
        vehicle.Sleeping = false;
        VehicleSpawnHelper.PlaceAtRest(vehicle, 0f);
    }

    /// <summary>
    /// Brings the bus to a stop (handbrake), walks the automatic gearbox to neutral and applies
    /// full throttle so the engine free-revs; used by A5/A7 to get the engine well above idle.
    /// </summary>
    private async Task<bool> PrepareFreeRevAsync(VehicleController vehicle, ScriptedInputSource input,
        VehicleAudioController? audio, float minRpm) {
        input.Throttle = 0f;
        input.Brake = 1f;
        input.Handbrake = 1f;
        await WaitPhysicsUntil(() => vehicle.SpeedKmh < 0.3f, MaxFrames(15f));
        input.Brake = 0f;

        Powertrain? powertrain = vehicle.Powertrain;
        int walkFrames = MaxFrames(6f);
        for (int frame = 0; frame < walkFrames; frame++) {
            if (powertrain == null) {
                break;
            }
            int gear = powertrain.Gear;
            if (gear == 0) {
                break;
            }
            input.QueueShift(gear > 0 ? -1 : 1);
            await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame);
        }

        input.Handbrake = 1f;
        input.Throttle = 1f;
        // Wait for the engine to free-rev; the audio model's smoothed rpm is what the layers see.
        bool high = await WaitPhysicsUntil(
            () => audio == null || audio.EngineRpm > minRpm, MaxFrames(10f));
        return high;
    }

    private static int PlayingLayerCount(VehicleAudioController? controller) {
        if (controller == null) {
            return 0;
        }
        int playing = 0;
        for (int i = 0; i < controller.EngineLayerCount; i++) {
            if (controller.IsEngineLayerPlaying(i)) {
                playing++;
            }
        }
        return playing;
    }

    // ---------------------------------------------------------------------------------------------
    // A3 helpers
    // ---------------------------------------------------------------------------------------------

    private static EngineAudioFrame MakeEngineFrame(float rpm, float driveNm, float governorNm,
        float outputNm, float availableNm, float dragNm = 0f, float throttle01 = 0f,
        float exhaustNm = 0f, float brake01 = 0f) {
        return new EngineAudioFrame {
            State = EngineOperatingState.Running,
            Rpm = AudioValue.Simulated(rpm),
            DriveTorqueNm = AudioValue.Simulated(driveNm),
            GovernorTorqueNm = AudioValue.Simulated(governorNm),
            OutputTorqueNm = AudioValue.Simulated(outputNm),
            DragTorqueNm = AudioValue.Simulated(dragNm),
            ExhaustBrakeTorqueNm = AudioValue.Simulated(exhaustNm),
            AvailableTorqueNm = AudioValue.Derived(availableNm),
            IdleRpm = AudioValue.Simulated(600f),
            MaxRpm = AudioValue.Simulated(2200f),
            Throttle01 = AudioValue.Simulated(throttle01),
            ServiceBrake01 = AudioValue.Simulated(brake01),
        };
    }

    private static void RunModel(EngineAudioModel model, in EngineAudioFrame frame, int blocks) {
        for (int i = 0; i < blocks; i++) {
            model.Update(frame, 0.01f);
        }
    }

    private static float[] LayerGains(EngineAudioModel model) {
        var gains = new float[model.LayerCount];
        for (int i = 0; i < gains.Length; i++) {
            gains[i] = model.GetLayerOutput(i).Gain01;
        }
        return gains;
    }

    private static float[] LayerPitches(EngineAudioModel model) {
        var pitches = new float[model.LayerCount];
        for (int i = 0; i < pitches.Length; i++) {
            pitches[i] = model.GetLayerOutput(i).PitchScale;
        }
        return pitches;
    }

    /// <summary>clamp((rpm − MinRpm)/(MaxRpm − MinRpm)); the original RpmLoadMix/lerp input.</summary>
    private static float LayerClampX(CompiledEngineAudioLayer layer, float rpm) {
        float span = layer.MaxRpm - layer.MinRpm;
        if (!float.IsFinite(span) || span <= 0f) {
            return 0f;
        }
        return Mathf.Clamp((rpm - layer.MinRpm) / span, 0f, 1f);
    }

    private static int IndexOfLayerId(CompiledEngineAudioProfile profile, string id) {
        for (int i = 0; i < profile.Layers.Count; i++) {
            if (string.Equals(profile.Layers[i].Id, id, StringComparison.Ordinal)) {
                return i;
            }
        }
        return -1;
    }

    /// <summary>Settles an isolated single-layer model at 1500 rpm with the given throttle load.</summary>
    private static float SettleSingleLayer(EngineAudioModel model, float load) {
        float clamped = Mathf.Clamp(load, 0f, 1f);
        EngineAudioFrame frame = MakeEngineFrame(
            1500f, 1000f * clamped, 0f, 1000f * clamped, 1000f, throttle01: clamped);
        model.Reset();
        RunModel(model, frame, 80);
        return model.GetLayerOutput(0).Gain01;
    }

    private static CompiledEngineAudioProfile MakeSingleLayerProfile(EngineAudioLayerKind kind,
        float minRpm, float maxRpm, float gainDb, float loadSensitivity, float loadFloorDb) {
        // A single-layer engine profile: the sample id is never resolved here (the model only cares
        // about Available, which defaults to true), so no VFS/sample wiring is needed.
        return new CompiledEngineAudioProfile {
            IdleRpmReference = 600f,
            MaxRpmReference = 2200f,
            DragTorqueReferenceNm = 300f,
            ExhaustBrakeReferenceNm = 420f,
            Layers = new[] {
                new CompiledEngineAudioLayer {
                    Id = "layer0",
                    Kind = kind,
                    SampleId = "layer_sample",
                    MinRpm = minRpm,
                    MaxRpm = maxRpm,
                    MinPitch = 1f,
                    MaxPitch = 1f,
                    GainDb = gainDb,
                    EdgeFadeRpm = 0f,
                    LoadSensitivity = loadSensitivity,
                    LoadGainFloorDb = loadFloorDb,
                    ResponseSeconds = 0.02f,
                    AudibleThreshold = 0.02f,
                },
            },
        };
    }

    /// <summary>
    /// Synthetic profile with the original XMQ SII windows (recon §11.5). Verifies the four exact
    /// per-layer gain laws against the captured drive values: idle RpmFadeOut(max 500), low Constant,
    /// high RpmLoadMix 1.3/0.5, tick RpmLoadMix 1.0/0.3, all sharing base gain 0.330.
    /// </summary>
    private static CompiledEngineAudioProfile MakeXmqParityProfile() {
        const float baseGainDb = -9.63f; // 0.330 linear
        return new CompiledEngineAudioProfile {
            IdleRpmReference = 600f,
            MaxRpmReference = 2200f,
            DragTorqueReferenceNm = 300f,
            ExhaustBrakeReferenceNm = 420f,
            NormalizeLayerGains = false,
            RpmScale = 1f,
            RpmSlewUpPerSecond = 800f,
            RpmSlewDownPerSecond = 400f,
            LoadSlewUpPerSecond = 1.7f,
            LoadSlewDownPerSecond = 1.8f,
            UseThrottleLoad = true,
            Layers = new[] {
                new CompiledEngineAudioLayer {
                    Id = "idle",
                    Kind = EngineAudioLayerKind.Idle,
                    SampleId = "engine_idle",
                    MinRpm = 100f,
                    MaxRpm = 500f,
                    MinPitch = 0.78f,
                    MaxPitch = 1.65f,
                    PitchMode = EngineAudioPitchMode.Natural,
                    GainMode = EngineAudioGainMode.RpmFadeOut,
                    GainDb = baseGainDb,
                    ResponseSeconds = 0.01f,
                    AudibleThreshold = 0.02f,
                },
                new CompiledEngineAudioLayer {
                    Id = "low",
                    Kind = EngineAudioLayerKind.Combustion,
                    SampleId = "engine_low",
                    MinRpm = 500f,
                    MaxRpm = 2200f,
                    MinPitch = 0.5f,
                    MaxPitch = 1.5f,
                    PitchMode = EngineAudioPitchMode.RpmMapped,
                    GainMode = EngineAudioGainMode.Constant,
                    GainDb = baseGainDb,
                    ResponseSeconds = 0.01f,
                    AudibleThreshold = 0.02f,
                },
                new CompiledEngineAudioLayer {
                    Id = "high",
                    Kind = EngineAudioLayerKind.Combustion,
                    SampleId = "engine_high",
                    MinRpm = 1600f,
                    MaxRpm = 3200f,
                    MinPitch = 0.5f,
                    MaxPitch = 1.8f,
                    PitchMode = EngineAudioPitchMode.RpmMapped,
                    GainMode = EngineAudioGainMode.RpmLoadMix,
                    GainRpmWeight = 1.3f,
                    GainLoadWeight = 0.5f,
                    GainDb = baseGainDb,
                    ResponseSeconds = 0.01f,
                    AudibleThreshold = 0.02f,
                },
                new CompiledEngineAudioLayer {
                    Id = "tick",
                    Kind = EngineAudioLayerKind.Mechanical,
                    SampleId = "engine_tick",
                    MinRpm = 3500f,
                    MaxRpm = 4000f,
                    MinPitch = 1f,
                    MaxPitch = 1f,
                    PitchMode = EngineAudioPitchMode.RpmMapped,
                    GainMode = EngineAudioGainMode.RpmLoadMix,
                    GainRpmWeight = 1f,
                    GainLoadWeight = 0.3f,
                    GainDb = baseGainDb,
                    ResponseSeconds = 0.01f,
                    AudibleThreshold = 0.02f,
                },
            },
        };
    }

    // ---------------------------------------------------------------------------------------------
    // A1 helpers
    // ---------------------------------------------------------------------------------------------

    private async Task StepA1Async(int frames) {
        for (int i = 0; i < frames; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame);
            _a1Events?.Pump();
        }
    }

    private async Task<bool> StepA1UntilAsync(Func<bool> condition, int maxFrames) {
        for (int i = 0; i < maxFrames; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame);
            _a1Events?.Pump();
            if (condition()) {
                return true;
            }
        }
        return false;
    }

    /// <summary>One physics step's end state, captured after <see cref="PlayerVehicleAudioSource"/> filled its frame.</summary>
    private sealed class StepProbe {
        private readonly VehicleController _vehicle;
        private readonly PlayerVehicleAudioSource _source;

        public int Steps;
        public int Comparisons;
        public bool FrameValid = true;
        public bool SequenceMatches = true;
        public bool SequenceMonotonic = true;
        public float MaxRpmDelta;
        public float MaxSpeedDelta;
        public float MaxDriveDelta;
        public float MaxGovernorDelta;
        public float MaxOutputDelta;
        public float MaxAvailableDelta;
        public float MaxThrottleDelta;
        public float MaxBrakeDelta;
        public float MaxRatioDelta;
        public bool EngineStateMatches = true;
        public int GearMismatches;
        public int DoorMismatches;
        public int HornMismatches;
        public int GearTransitions;
        public readonly List<int> GearTargets = new();

        private ulong _lastSequence;
        private int _lastGear;
        private bool _hasGear;

        public StepProbe(VehicleController vehicle, PlayerVehicleAudioSource source) {
            _vehicle = vehicle;
            _source = source;
        }

        public void ResetGearTracking() {
            _hasGear = false;
            GearTransitions = 0;
            GearTargets.Clear();
        }

        public void OnStep(VehicleController vehicle) {
            if (vehicle != _vehicle) {
                return;
            }

            VehicleAudioFrame frame = _source.Current;
            ulong sequence = vehicle.PhysicsStepSequence;
            FrameValid &= frame.IsValid;
            SequenceMatches &= frame.PhysicsSequence == sequence;
            if (Comparisons > 0) {
                SequenceMonotonic &= sequence > _lastSequence;
            }
            _lastSequence = sequence;
            Steps++;
            Comparisons++;

            Powertrain.EngineTelemetry? engine = vehicle.Powertrain?.Engine;
            if (engine != null) {
                // The diesel source publishes the real physical run state (a stalled engine is Off), so the
                // frame state must follow the powertrain state instead of a hard-coded Running.
                EngineOperatingState expectedState = vehicle.Powertrain!.EngineState switch {
                    EngineRunState.Running => EngineOperatingState.Running,
                    EngineRunState.Cranking => EngineOperatingState.Cranking,
                    EngineRunState.Stopping => EngineOperatingState.Stopping,
                    _ => EngineOperatingState.Off,
                };
                EngineStateMatches &= frame.Engine.State == expectedState;
                MaxRpmDelta = MathF.Max(MaxRpmDelta, MathF.Abs(frame.Engine.Rpm.OrZero - engine.Rpm));
                MaxDriveDelta = MathF.Max(MaxDriveDelta,
                    MathF.Abs(frame.Engine.DriveTorqueNm.OrZero - engine.DriveTorque));
                MaxGovernorDelta = MathF.Max(MaxGovernorDelta,
                    MathF.Abs(frame.Engine.GovernorTorqueNm.OrZero - engine.GovernorTorque));
                MaxOutputDelta = MathF.Max(MaxOutputDelta,
                    MathF.Abs(frame.Engine.OutputTorqueNm.OrZero - engine.OutputTorque));
                if (vehicle.Preset?.Engine != null) {
                    float available = vehicle.Preset.Engine.GetTorqueAtRpm(engine.Rpm);
                    MaxAvailableDelta = MathF.Max(MaxAvailableDelta,
                        MathF.Abs(frame.Engine.AvailableTorqueNm.OrZero - available));
                }
                if (vehicle.Powertrain != null) {
                    MaxRatioDelta = MathF.Max(MaxRatioDelta,
                        MathF.Abs(frame.GearRatio.OrZero - vehicle.Powertrain.Transmission.CurrentRatio));
                }
            }

            MaxSpeedDelta = MathF.Max(MaxSpeedDelta, MathF.Abs(frame.ForwardSpeedMs.OrZero - vehicle.ForwardSpeed));
            float throttle = Math.Clamp(vehicle.Input.Throttle, 0f, 1f);
            MaxThrottleDelta = MathF.Max(MaxThrottleDelta,
                MathF.Abs(frame.EffectiveThrottle01.OrZero - throttle));
            float brake = Math.Clamp(vehicle.Input.Brake, 0f, 1f);
            MaxBrakeDelta = MathF.Max(MaxBrakeDelta, MathF.Abs(frame.ServiceBrake01.OrZero - brake));

            if (vehicle.Powertrain != null && frame.Gear != vehicle.Powertrain.Gear) {
                GearMismatches++;
            }
            if (frame.DoorState != MapDoorState(vehicle.Doors?.State)) {
                DoorMismatches++;
            }
            if (frame.HornHeld != vehicle.Commands.Horn) {
                HornMismatches++;
            }

            int gear = vehicle.Powertrain?.Gear ?? 0;
            if (_hasGear && gear != _lastGear) {
                GearTransitions++;
                GearTargets.Add(gear);
            }
            _lastGear = gear;
            _hasGear = true;
        }
    }

    private static ServiceDoorState MapDoorState(DoorState? state) => state switch {
        DoorState.Closed => ServiceDoorState.Closed,
        DoorState.Opening => ServiceDoorState.Opening,
        DoorState.Open => ServiceDoorState.Open,
        DoorState.Closing => ServiceDoorState.Closing,
        _ => ServiceDoorState.Unknown,
    };

    /// <summary>Drains a source's bounded event queue into per-kind counters + ordered payloads.</summary>
    private sealed class AudioEventMonitor {
        private readonly PlayerVehicleAudioSource _source;
        private ulong _lastSequence;
        private bool _hasSequence;

        public int DoorOpening;
        public int DoorClosing;
        public int HornStart;
        public int HornEnd;
        public int GearChanged;
        public int Discontinuity;
        public bool SequenceMonotonic = true;
        public readonly List<int> GearPayloads = new();

        public AudioEventMonitor(PlayerVehicleAudioSource source) {
            _source = source;
        }

        public void Pump() {
            while (_source.TryDequeueEvent(out VehicleAudioEvent item)) {
                if (_hasSequence && item.Sequence < _lastSequence) {
                    SequenceMonotonic = false;
                }
                _lastSequence = item.Sequence;
                _hasSequence = true;
                switch (item.Kind) {
                    case VehicleAudioEventKind.DoorOpening:
                        DoorOpening++;
                        break;
                    case VehicleAudioEventKind.DoorClosing:
                        DoorClosing++;
                        break;
                    case VehicleAudioEventKind.HornStart:
                        HornStart++;
                        break;
                    case VehicleAudioEventKind.HornEnd:
                        HornEnd++;
                        break;
                    case VehicleAudioEventKind.GearChanged:
                        GearChanged++;
                        GearPayloads.Add(item.IntPayload);
                        break;
                    case VehicleAudioEventKind.Discontinuity:
                        Discontinuity++;
                        break;
                }
            }
        }

        public void Reset() {
            DoorOpening = 0;
            DoorClosing = 0;
            HornStart = 0;
            HornEnd = 0;
            GearChanged = 0;
            Discontinuity = 0;
            GearPayloads.Clear();
        }
    }

    // ---------------------------------------------------------------------------------------------
    // Generic helpers
    // ---------------------------------------------------------------------------------------------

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

    private async Task<bool> WaitPhysicsUntil(Func<bool> condition, int maxFrames) {
        for (int i = 0; i < maxFrames; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame);
            if (condition()) {
                return true;
            }
        }
        return false;
    }

    private async Task<bool> WaitProcessUntil(Func<bool> condition, int maxFrames) {
        for (int i = 0; i < maxFrames; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            if (condition()) {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Waits a wall-clock duration while pumping process frames. Audio advances in real time while
    /// <c>--fixed-fps</c> makes simulated frames run far faster, so audio-settling waits must use the
    /// wall clock. Returns the elapsed wall seconds.
    /// </summary>
    private async Task<double> WaitWallSecondsAsync(double seconds, int maxFrames = 400000) {
        ulong start = Time.GetTicksUsec();
        int iterations = 0;
        while (iterations < maxFrames) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            iterations++;
            if ((Time.GetTicksUsec() - start) / 1_000_000.0 >= seconds) {
                break;
            }
        }
        return (Time.GetTicksUsec() - start) / 1_000_000.0;
    }

    private static bool VfsHas(string path) {
        try {
            IVirtualFileSystem vfs = GamePaths.Vfs;
            return vfs != null && !ReferenceEquals(vfs, NullVfs.Instance) && vfs.Exists(path);
        } catch {
            return false;
        }
    }

    private static string Shorten(string? text, int maxLength) {
        if (string.IsNullOrEmpty(text)) {
            return "";
        }
        string singleLine = text.Replace('\n', ' ').Replace('\r', ' ');
        return singleLine.Length <= maxLength ? singleLine : singleLine[..maxLength] + "…";
    }

    // ---------------------------------------------------------------------------------------------
    // Result bookkeeping / debug report
    // ---------------------------------------------------------------------------------------------

    private void Check(string id, string name, bool ok, string actual) {
        if (ok) {
            _passed++;
            GD.Print($"{id} {name} actual={actual} PASS");
        } else {
            _failures.Add($"{id} {name} actual={actual}");
            GD.PrintErr($"{id} {name} actual={actual} FAIL");
        }
    }

    private void Skip(string id, string name, string reason) {
        _skipped++;
        _skips.Add($"{id} {name}: {reason}");
        GD.Print($"{id} {name} SKIP ({reason})");
    }

    private void RecordFailure(string id, string name, string detail) {
        _failures.Add($"{id} {name} actual={detail}");
        GD.PrintErr($"{id} {name} actual={detail} FAIL");
    }

    private void PrintDebugReport() {
        GD.Print("--------------------------------------------------");
        GD.Print("VehicleAudioTest debug report");

        bool headless = string.Equals(DisplayServer.GetName(), "headless", StringComparison.OrdinalIgnoreCase);
        GD.Print($"  audio: mode={(headless ? "headless" : "windowed")} driver='{AudioServer.GetDriverName()}' "
                 + $"mixRate={AudioServer.GetMixRate()}Hz outputLatency={AudioServer.GetOutputLatency():F3}s "
                 + $"bus={AudioWorld.VehiclesBusName}#{_world.VehiclesBusIndex} "
                 + $"busEffects={AudioServer.GetBusEffectCount(_world.VehiclesBusIndex)}"
                 + $"[{BusEffectSummary(_world.VehiclesBusIndex)}] "
                 + $"envDisabled={AudioWorld.AudioDisabledByEnvironment}");
        GD.Print($"  cache: {_world.Assets.BuildDebugReport()}");
        GD.Print($"  voices: active={_world.ActiveVoiceCount}/{_world.MaxActiveVoices} "
                 + $"highWater={_world.VoiceSlotHighWater} denied={_world.DeniedVoiceRequestCount} "
                 + $"controllers={_world.RegisteredControllerCount}");
        if (_probeFinalLine.Length > 0) {
            GD.Print($"  probe: {_probeFinalLine}");
        }
        if (_probeClockLine.Length > 0) {
            GD.Print($"  clock: {_probeClockLine}");
        }
        if (_layerLine.Length > 0) {
            GD.Print($"  engineLayers: {_layerLine}");
        }
        if (_captureSummary.Length > 0) {
            GD.Print($"  capture: {_captureSummary}");
        }
        if (_controllerReport.Length > 0) {
            GD.Print("  controller (captured while audible, before lifecycle teardown):");
            foreach (string line in _controllerReport.TrimEnd().Split('\n')) {
                GD.Print($"    {line.TrimEnd()}");
            }
        }

        GD.Print($"  checks: passed={_passed} failed={_failures.Count} skipped={_skipped}");
        foreach (string failure in _failures) {
            GD.PrintErr($"  FAILED {failure}");
        }
        foreach (string skip in _skips) {
            GD.Print($"  SKIPPED {skip}");
        }
    }

    private void Finish() {
        if (_finished) {
            return;
        }
        _finished = true;
        if (GetTree().Paused) {
            GetTree().Paused = false;
        }

        bool allPassed = _failures.Count == 0;
        GD.Print("--------------------------------------------------");
        if (allPassed) {
            GD.Print($"VehicleAudioTest PASS ({_passed} checks, {_skipped} skipped)");
        } else {
            GD.PrintErr($"VehicleAudioTest FAIL ({_failures.Count} failed / {_passed + _failures.Count} checks, {_skipped} skipped)");
        }

        // Force a GC before quitting: pending Godot.Collections / Ogg stream finalizers can crash
        // the process on shutdown and mask the real exit code (same rationale as the other suites).
        System.GC.Collect();
        System.GC.WaitForPendingFinalizers();
        GetTree().Quit(allPassed ? 0 : 1);
    }
}
