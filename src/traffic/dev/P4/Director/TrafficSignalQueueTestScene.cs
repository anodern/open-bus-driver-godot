using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using BusDriver.Core.traffic.simulation;
using Godot;
using Vec3 = BusDriver.Core.Vec3;

namespace BusDriver.Traffic.Dev.P4.Director;

/// <summary>
/// Director-level red-light queue protection regression.
///
/// <para>Synthetic four-approach junction (<see cref="TrafficDirector.SyntheticLayout"/> = <c>junction</c>)
/// with an explicit red signal override (the synthetic graph has no prefab signal plans). Three cars queue
/// on the approach lane, all of them farther than <see cref="TrafficDirector.ShellExitRadius"/> from the
/// player (the default stuck-recycle protection radius), and wait for a 46 s red phase. Before the fix only
/// the stop-line leader carried <c>WaitingAtSignal</c>, so after <c>StuckDespawnSeconds</c> (20 s) the
/// Director recycled the followers as a "stuck jam". The test asserts every original serial id is still
/// tracked and <c>StuckRecycles</c> stayed 0; after the light turns green the same ids move again.</para>
///
/// <para>A control car waits behind a fixed (test-injected) body on a different exit lane for the same
/// 20 s threshold: it has no signal cause and must still be recycled, proving the queue protection did not
/// disable the real stuck-jam recovery.</para>
///
/// <para>Run: <c>godot --headless --fixed-fps 60 scenes/dev/TrafficSignalQueueTest.tscn</c>.
/// Output <c>TrafficSignalQueueTest PASS/FAIL</c>, exit code 0/1.</para>
/// </summary>
public partial class TrafficSignalQueueTestScene : Node3D {
    [Export] public int QueueCars = 3;
    [Export] public float RedSeconds = 46f;
    [Export] public float StuckSeconds = 20f;

    private readonly List<string> _failures = [];
    private int _checks;
    private TrafficDirector _director = null!;
    private Node3D _player = null!;

    public override async void _Ready() {
        int exitCode;
        try {
            exitCode = await RunAsync();
        } catch (Exception e) {
            GD.PrintErr("TrafficSignalQueueTest: unhandled exception: " + e);
            _failures.Add("unhandled exception: " + e.Message);
            exitCode = 1;
        }
        Engine.TimeScale = 1.0;
        GD.Print(_failures.Count == 0
            ? $"TrafficSignalQueueTest PASS checks={_checks}"
            : $"TrafficSignalQueueTest FAIL checks={_checks} failures={_failures.Count}");
        for (int i = 0; i < _failures.Count; i++) {
            GD.PrintErr("  failure: " + _failures[i]);
        }
        GetTree().Quit(exitCode);
    }

    private async Task<int> RunAsync() {
        _player = new Node3D { Name = "Player" };
        AddChild(_player);
        // The synthetic junction approach runs from z=-120 to z=0. Standing 20 m behind its start keeps the
        // queued cars (>90 m away once at the line) outside the default stuck-recycle protection radius.
        _player.GlobalPosition = new Vector3(0f, 0f, -140f);

        _director = new TrafficDirector {
            Name = "TrafficDirector",
            Enabled = true,
            UseSyntheticGraph = true,
            SyntheticLayout = "junction",
            SyntheticJunctionId = 900,
            MaxVehicles = 64,
            TickRate = 30f,
            SpawnsPerTick = 1,
            PlayerVisibilityDistance = 150f,
            DespawnDistance = 5000f,
            ShellEnterRadius = 60f,
            ShellExitRadius = 90f,
            StuckDespawnSeconds = StuckSeconds,
            CreatePhysicsShells = false,
            EnableTrafficSignals = false,
            Seed = 20251210,
        };
        AddChild(_director);
        Check(_director.Initialized, $"director initialized (lanes={_director.GraphLaneCount})");
        if (!_director.Initialized) {
            return 1;
        }
        _director.SpawnEnabled = false;
        _director.SetPlayer(_player);
        _director.SignalOverrideEnabled = true;
        _director.SignalOverrideJunctionId = 900;
        _director.SignalOverrideState = JunctionSignalState.Stop;

        await WaitFramesAsync(5, () => false, "director warmup");
        Check(_director.World is not null, "core world available");

        // Three cars spaced along the approach; they pack up behind the stop line while the light is red.
        var queue = new List<int>();
        int[] starts = { 80, 68, 56 };
        for (int i = 0; i < Math.Min(QueueCars, starts.Length); i++) {
            int serial = _director.SpawnCarAt(0, starts[i], 0f, 4.5f, 1.8f, 1.5f);
            Check(serial >= 0, $"queue car {i} spawned (serial={serial})");
            if (serial >= 0) {
                queue.Add(serial);
            }
        }
        if (queue.Count == 0) {
            return 1;
        }

        // 46 s of red. TimeScale only changes how fast wall-clock frames feed the fixed-step director; the
        // simulation still sees its normal 30 Hz dt per tick.
        Engine.TimeScale = 4.0;
        await WaitSimSecondsAsync(RedSeconds);
        Engine.TimeScale = 1.0;

        int waiting = 0;
        int movedToLine = 0;
        bool allTracked = true;
        for (int i = 0; i < queue.Count; i++) {
            if (!_director.TryGetCarInfo(queue[i], out _, out bool incident, out _) || incident) {
                allTracked = false;
                continue;
            }
            if (TryGetPose(queue[i], out PoseSnapshot pose)) {
                if ((pose.Flags & TrafficPoseFlags.WaitingAtSignal) != 0) {
                    waiting++;
                }
                if (pose.Speed < 0.2f) {
                    movedToLine++;
                }
            }
        }
        Check(allTracked, $"every original queue id is still tracked after {RedSeconds:F0}s red " +
                          $"(tracked={allTracked} stuckRecycles={_director.StuckRecycles} " +
                          $"retired={_director.RetiredTotal})");
        Check(_director.StuckRecycles == 0,
            $"red queue outside ShellExitRadius was not stuck-recycled (stuckRecycles={_director.StuckRecycles})");
        Check(waiting == queue.Count,
            $"whole queue carries WaitingAtSignal (waiting={waiting}/{queue.Count}; " +
            "only the stop-line leader used to be flagged)");
        Check(movedToLine == queue.Count, $"whole queue is stopped at the line (stopped={movedToLine}/{queue.Count})");
        int retiredBeforeGreen = _director.RetiredTotal;

        // Green: the same cars must pull away; the inherited flag has to disappear with the constraint.
        _director.SignalOverrideState = JunctionSignalState.Allow;
        Engine.TimeScale = 4.0;
        await WaitSimSecondsAsync(8f);
        Engine.TimeScale = 1.0;
        int moving = 0;
        int greenWaiting = 0;
        bool greenTracked = true;
        for (int i = 0; i < queue.Count; i++) {
            if (!_director.TryGetCarInfo(queue[i], out _, out bool incident, out _) || incident) {
                greenTracked = false;
                continue;
            }
            if (TryGetPose(queue[i], out PoseSnapshot pose)) {
                if (pose.Speed > 0.8f) {
                    moving++;
                }
                if ((pose.Flags & TrafficPoseFlags.WaitingAtSignal) != 0) {
                    greenWaiting++;
                }
            }
        }
        Check(greenTracked, "every original queue id still tracked after green");
        Check(moving == queue.Count, $"queue resumes after green (moving={moving}/{queue.Count})");
        Check(greenWaiting == 0, $"inherited WaitingAtSignal cleared after green (waiting={greenWaiting})");
        Check(_director.RetiredTotal == retiredBeforeGreen,
            $"no queue car recycled during green (retired {retiredBeforeGreen}->{_director.RetiredTotal})");

        // Control: a genuinely stuck car has no signal cause and must still be recovered by the existing
        // 20 s stuck timer. Put it behind a fixed body on a different exit lane (lane 5), far from the player.
        int stuck = _director.SpawnCarAt(5, 80f, 0f, 4.5f, 1.8f, 1.5f);
        Check(stuck >= 0, $"control car spawned (serial={stuck})");
        if (stuck >= 0) {
            ObstacleSnapshot parked = ObstacleSnapshot.Create(
                new Vec3(40f, 0f, 114f), new Vec3(0f, 0f, 1f), 2.25f, 1.25f, 1.5f, Vec3.Zero);
            _director.SetTestObstacle(in parked);
            int stuckBefore = _director.StuckRecycles;
            int retiredBefore = _director.RetiredTotal;
            Engine.TimeScale = 4.0;
            bool recycled = await WaitSimSecondsUntilAsync(StuckSeconds + 8f,
                () => _director.StuckRecycles > stuckBefore);
            Engine.TimeScale = 1.0;
            // Give the recycle queue one more director tick to reach the core and clear the car handle.
            await WaitFramesAsync(60, () => false, "control recycle commit", quiet: true);
            bool stillTracked = _director.TryGetCarInfo(stuck, out _, out _, out _);
            Check(recycled && _director.StuckRecycles > stuckBefore,
                $"real stuck car recycled after {StuckSeconds:F0}s (stuckRecycles {stuckBefore}->" +
                $"{_director.StuckRecycles})");
            Check(_director.RetiredTotal > retiredBefore,
                $"retire counter advanced for the stuck car (retired {retiredBefore}->{_director.RetiredTotal})");
            Check(!stillTracked,
                $"stuck car identity is gone (no new car is mistaken for the original; tracked={stillTracked})");
            _director.ClearTestObstacle();
        }

        _director.Shutdown();
        return _failures.Count == 0 ? 0 : 1;
    }

    private bool TryGetPose(int serialId, out PoseSnapshot pose) {
        pose = default;
        if (_director.World is null || !_director.World.TryGetId(serialId, out TrafficId id)) {
            return false;
        }
        return _director.World.TryGetPose(id, out pose);
    }

    /// <summary>
    /// Waits for <paramref name="seconds"/> of simulated time. The synthetic graph has no
    /// <see cref="TrafficSignalController"/>, so <see cref="TrafficDirector.SimTime"/> does not advance;
    /// derive the frame count from the fixed 60 Hz process clock and the current time scale instead.
    /// </summary>
    private async Task WaitSimSecondsAsync(float seconds) {
        int frames = Mathf.CeilToInt((float)(seconds * 60.0 / System.Math.Max(Engine.TimeScale, 0.01)));
        for (int i = 0; i < frames; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            PumpChunks();
        }
    }

    private async Task<bool> WaitSimSecondsUntilAsync(float seconds, Func<bool> predicate) {
        int frames = Mathf.CeilToInt((float)(seconds * 60.0 / System.Math.Max(Engine.TimeScale, 0.01)));
        for (int i = 0; i < frames; i++) {
            if (predicate()) {
                return true;
            }
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            PumpChunks();
        }
        return predicate();
    }

    private async Task WaitFramesAsync(int frames, Func<bool> predicate, string label, bool quiet = false) {
        for (int i = 0; i < frames; i++) {
            if (predicate()) {
                return;
            }
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            PumpChunks();
        }
        if (!quiet) {
            GD.Print($"TrafficSignalQueueTest: wait '{label}' finished after {frames} frames");
        }
    }

    private void PumpChunks() { }

    private void Check(bool condition, string message) {
        _checks++;
        if (condition) {
            GD.Print("  ok   " + message);
        } else {
            _failures.Add(message);
            GD.PrintErr("  FAIL " + message);
        }
    }
}

