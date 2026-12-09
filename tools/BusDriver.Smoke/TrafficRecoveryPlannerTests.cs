using System;
using BusDriver.Core;
using BusDriver.Core.traffic.recovery;

namespace BusDriver.Smoke;

/// <summary>
/// Headless regression for <see cref="TrafficRecoveryPlanner"/>: the kinematic manoeuvre planner used to
/// steer a knocked-over AI wreck back onto a lane (including reversing / three-point turns).
/// Every check prints concrete numbers so a failure is diagnosable from the log alone.
/// Run with <c>--traffic-recovery-tests</c>.
/// </summary>
internal static class TrafficRecoveryPlannerTests {
    private const float Wheelbase = 5.2f;
    private const float MaxSteer = TrafficRecoveryPlanner.DefaultMaxSteerRadians;
    private static int _failed;
    private static int _checks;

    public static int Run() {
        _failed = 0;
        _checks = 0;

        TestStraightAhead();
        TestReverseOut();
        TestTurnAroundBackToLane();
        TestLateralOffset();
        TestHeadingOnlyGoal();
        TestAlreadyAtGoal();
        TestUnreachableGoal();
        TestDeterminism();
        TestSampleAtClamping();
        TestMinimumTurningRadius();
        TestSampleContinuity();
        TestHighAltitudeInterpolation();
        TestSmallNodePoolKeepsPlan();
        TestRestingStartReverseHasNoGearPenalty();
        TestPoseBlockedDetour();
        TestSampleAtUsesExactArcLength();

        Console.WriteLine($"TrafficRecoveryPlannerTests {(_failed == 0 ? "PASS" : "FAIL")}: {_checks - _failed}/{_checks} checks");
        return _failed;
    }

    // ------------------------------------------------------------------ tests

    private static void TestStraightAhead() {
        var start = new RecoveryPose(new Vec3(0f, 0f, 0f), 0f);
        var goal = new RecoveryPose(new Vec3(0f, 0f, 10f), 0f);
        bool ok = TrafficRecoveryPlanner.TryPlan(start, goal, Wheelbase, MaxSteer, out var trajectory);
        Check("straight-ahead planned", ok, $"ok={ok} distance={trajectory.TotalDistance:F2} primitives={trajectory.Count}");
        if (!ok) {
            return;
        }
        Check("straight-ahead distance", MathF.Abs(trajectory.TotalDistance - 10f) < 2.5f,
            $"total={trajectory.TotalDistance:F2} expected≈10");
        bool forwardOnly = true;
        foreach (var primitive in trajectory.Primitives) {
            forwardOnly &= primitive.Gear == RecoveryGear.Forward;
        }
        Check("straight-ahead uses forward gear only", forwardOnly, $"primitives={trajectory.Count}");
        Check("straight-ahead end pose", EndMatches(trajectory, goal, 0.45f, 0.20f),
            $"end={Fmt(EndPosition(trajectory))} expected=(0.00,0.00,10.00)");
    }

    private static void TestReverseOut() {
        var start = new RecoveryPose(new Vec3(0f, 0f, 0f), 0f);
        var goal = new RecoveryPose(new Vec3(0f, 0f, -8f), 0f);
        bool ok = TrafficRecoveryPlanner.TryPlan(start, goal, Wheelbase, MaxSteer, out var trajectory);
        Check("reverse-out planned", ok, $"ok={ok} distance={trajectory.TotalDistance:F2} primitives={trajectory.Count}");
        if (!ok) {
            return;
        }
        bool hasReverse = false;
        foreach (var primitive in trajectory.Primitives) {
            hasReverse |= primitive.Gear == RecoveryGear.Reverse;
        }
        Check("reverse-out uses reverse gear", hasReverse, $"primitives={trajectory.Count}");
        Check("reverse-out end pose", EndMatches(trajectory, goal, 0.45f, 0.20f),
            $"end={Fmt(EndPosition(trajectory))} expected=(0.00,0.00,-8.00)");
    }

    private static void TestTurnAroundBackToLane() {
        // Real incident case: bus is pushed onto the shoulder facing the wrong way; the lane point is
        // ~10 m back along the road. Requires a reversing turnaround, not a simple U-turn arc.
        var start = new RecoveryPose(new Vec3(6f, 0f, 2f), MathF.PI);
        var goal = new RecoveryPose(new Vec3(0f, 0f, 10f), 0f);
        var options = new RecoveryPlannerOptions {
            StepMeters = 1.0f,
            MaxSteps = 80,
            MaxExpandedNodes = 20000,
            GoalPositionTolerance = 0.6f,
            GoalHeadingToleranceRadians = 0.30f,
        };
        bool ok = TrafficRecoveryPlanner.TryPlan(start, goal, Wheelbase, MaxSteer, options, out var trajectory);
        Check("turn-around planned", ok,
            $"ok={ok} distance={trajectory.TotalDistance:F2} primitives={trajectory.Count}");
        if (!ok) {
            return;
        }
        Check("turn-around end pose", EndMatches(trajectory, goal, 0.65f, 0.32f),
            $"end={Fmt(EndPosition(trajectory))} endHeading={EndHeading(trajectory):F2} expected=(0.00,0.00,10.00) h=0.00");
        bool hasReverse = false;
        for (int i = 0; i < trajectory.Count; i++) {
            hasReverse |= trajectory.Primitives[i].Gear == RecoveryGear.Reverse;
        }
        Check("turn-around uses reverse gear", hasReverse, $"primitives={trajectory.Count}");
        Check("turn-around bounded distance", trajectory.TotalDistance < 60f, $"total={trajectory.TotalDistance:F2}");
    }

    private static void TestLateralOffset() {
        // Wreck pushed 5 m sideways, still pointing straight down the lane.
        var start = new RecoveryPose(new Vec3(0f, 0f, 0f), 0f);
        var goal = new RecoveryPose(new Vec3(5f, 0f, 6f), 0f);
        bool ok = TrafficRecoveryPlanner.TryPlan(start, goal, Wheelbase, MaxSteer, out var trajectory);
        Check("lateral-offset planned", ok, $"ok={ok} distance={trajectory.TotalDistance:F2} primitives={trajectory.Count}");
        if (!ok) {
            return;
        }
        Check("lateral-offset end pose", EndMatches(trajectory, goal, 0.5f, 0.2f),
            $"end={Fmt(EndPosition(trajectory))} heading={EndHeading(trajectory):F2}");
        bool passesGoalArea = false;
        for (int i = 0; i < trajectory.SampleCount; i++) {
            var p = trajectory.SamplePositions[i];
            float dx = p.x - goal.Position.x;
            float dz = p.z - goal.Position.z;
            passesGoalArea |= MathF.Sqrt(dx * dx + dz * dz) <= 0.8f;
        }
        Check("lateral-offset samples reach goal", passesGoalArea, $"samples={trajectory.SampleCount}");
    }

    private static void TestHeadingOnlyGoal() {
        var start = new RecoveryPose(new Vec3(-4f, 0f, 9f), -0.3f);
        var goal = new RecoveryPose(new Vec3(-4f, 0f, 9f), -0.3f + MathF.PI * 0.25f);
        bool ok = TrafficRecoveryPlanner.TryPlan(start, goal, Wheelbase, MaxSteer, out var trajectory);
        Check("heading-only planned", ok, $"ok={ok} distance={trajectory.TotalDistance:F2}");
        if (ok) {
            Check("heading-only end pose", EndMatches(trajectory, goal, 0.6f, 0.25f),
                $"end={Fmt(EndPosition(trajectory))} endHeading={EndHeading(trajectory):F2} expected={goal.Heading:F2}");
        }
    }

    private static void TestAlreadyAtGoal() {
        var pose = new RecoveryPose(new Vec3(12f, 0f, -7f), 1.1f);
        bool ok = TrafficRecoveryPlanner.TryPlan(pose, pose, Wheelbase, MaxSteer, out var trajectory);
        Check("already-at-goal accepted", ok && trajectory.Count == 0 && trajectory.SampleCount == 1,
            $"ok={ok} primitives={trajectory.Count} samples={trajectory.SampleCount}");
    }

    private static void TestUnreachableGoal() {
        // 200 m away with ≤48 × 1.25 m steps: must fail gracefully instead of returning junk.
        var start = new RecoveryPose(new Vec3(0f, 0f, 0f), 0f);
        var goal = new RecoveryPose(new Vec3(200f, 0f, 0f), 0f);
        bool ok = TrafficRecoveryPlanner.TryPlan(start, goal, Wheelbase, MaxSteer, out var trajectory);
        Check("unreachable rejected", !ok, $"ok={ok} primitives={trajectory.Count} distance={trajectory.TotalDistance:F2}");
        Check("unreachable leaves empty trajectory", trajectory.IsEmpty, $"samples={trajectory.SampleCount} count={trajectory.Count}");
    }

    private static void TestDeterminism() {
        var start = new RecoveryPose(new Vec3(6f, 0f, 2f), MathF.PI);
        var goal = new RecoveryPose(new Vec3(0f, 0f, 10f), 0f);
        var options = new RecoveryPlannerOptions {
            StepMeters = 1.0f,
            MaxSteps = 80,
            MaxExpandedNodes = 20000,
            GoalPositionTolerance = 0.6f,
            GoalHeadingToleranceRadians = 0.30f,
        };
        bool firstOk = TrafficRecoveryPlanner.TryPlan(start, goal, Wheelbase, MaxSteer, options, out var first);
        bool secondOk = TrafficRecoveryPlanner.TryPlan(start, goal, Wheelbase, MaxSteer, options, out var second);
        Check("determinism setup planned", firstOk && secondOk,
            $"first={firstOk} second={secondOk} distance={first.TotalDistance:F2}");
        bool same = first.Count == second.Count
            && MathF.Abs(first.TotalDistance - second.TotalDistance) < 1e-3f
            && first.SampleCount == second.SampleCount;
        if (same) {
            for (int i = 0; i < first.Count; i++) {
                same &= first.Primitives[i].Gear == second.Primitives[i].Gear
                    && MathF.Abs(first.Primitives[i].DistanceMeters - second.Primitives[i].DistanceMeters) < 1e-4f;
            }
        }
        Check("deterministic output", same,
            $"first={first.Count}seg/{first.TotalDistance:F2}m second={second.Count}seg/{second.TotalDistance:F2}m");
    }

    private static void TestSampleAtClamping() {
        var start = new RecoveryPose(new Vec3(0f, 0f, 0f), 0f);
        var goal = new RecoveryPose(new Vec3(0f, 0f, 9f), 0f);
        if (!TrafficRecoveryPlanner.TryPlan(start, goal, Wheelbase, MaxSteer, out var trajectory)) {
            Check("sample-at-clamping setup", false, "plan failed");
            return;
        }
        trajectory.SampleAt(-5f, out var beginPosition, out _, out var beginGear);
        trajectory.SampleAt(1e6f, out var endPosition, out _, out var endGear);
        Check("sample-at clamps low", MathF.Abs(beginPosition.z) < 0.01f, $"begin={Fmt(beginPosition)}");
        Check("sample-at clamps high", MathF.Abs(endPosition.z - goal.Position.z) < 0.6f,
            $"end={Fmt(endPosition)} expected z≈{goal.Position.z:F2}");
        Check("sample-at gear forward", beginGear == RecoveryGear.Forward && endGear == RecoveryGear.Forward,
            $"begin={beginGear} end={endGear}");
    }

    private static void TestMinimumTurningRadius() {
        // Steer commands are clamped to the wheelbase's kinematic radius; no teleporting sideways.
        var start = new RecoveryPose(new Vec3(0f, 0f, 0f), 0f);
        var goal = new RecoveryPose(new Vec3(0f, 0f, 6f), 0f);
        if (!TrafficRecoveryPlanner.TryPlan(start, goal, 1.4f, 1.6f, out var trajectory)) {
            Check("min-radius setup", false, "plan failed");
            return;
        }
        float maxAbsSteer = 0f;
        for (int i = 0; i < trajectory.Count; i++) {
            maxAbsSteer = MathF.Max(maxAbsSteer, MathF.Abs(trajectory.Primitives[i].SteerRadians));
        }
        Check("clamped wheelbase keeps steer finite", float.IsFinite(maxAbsSteer) && maxAbsSteer <= 1.2f + 1e-3f,
            $"maxSteer={maxAbsSteer:F3} clamped≥? input=1.6 max=1.2");

        // A wheelbase below the minimum must not produce a zero-radius spin.
        if (TrafficRecoveryPlanner.TryPlan(start, new RecoveryPose(new Vec3(6f, 0f, 0f), MathF.PI * 0.5f),
                0.2f, 1.6f, out var tight)) {
            float tightMax = 0f;
            for (int i = 0; i < tight.Count; i++) {
                tightMax = MathF.Max(tightMax, MathF.Abs(tight.Primitives[i].SteerRadians));
            }
            Check("tiny wheelbase stays clamped", tightMax <= 1.2f + 1e-3f, $"maxSteer={tightMax:F3}");
        } else {
            Check("tiny wheelbase stays clamped", true, "plan rejected (acceptable)");
        }
    }

    private static void TestSampleContinuity() {
        var start = new RecoveryPose(new Vec3(1f, 0f, -1f), 2.2f);
        var goal = new RecoveryPose(new Vec3(-3f, 0f, 4f), 2.0f);
        if (!TrafficRecoveryPlanner.TryPlan(start, goal, Wheelbase, MaxSteer, out var trajectory)) {
            Check("sample-continuity setup", false, "plan failed");
            return;
        }
        float worstStep = 0f;
        for (int i = 1; i < trajectory.SampleCount; i++) {
            var a = trajectory.SamplePositions[i - 1];
            var b = trajectory.SamplePositions[i];
            float dx = b.x - a.x;
            float dz = b.z - a.z;
            worstStep = MathF.Max(worstStep, MathF.Sqrt(dx * dx + dz * dz));
        }
        Check("samples are continuous", worstStep <= trajectory.SampleStep * 1.5f + 1e-3f,
            $"worstStep={worstStep:F3} sampleStep={trajectory.SampleStep:F2} samples={trajectory.SampleCount}");
        Check("samples stay on ground plane", trajectory.SamplePositions[0].y == 0f,
            $"y={trajectory.SamplePositions[0].y:F3}");
    }

    private static void TestHighAltitudeInterpolation() {
        // bus1 sits at ~76 m: the old planner wrote y = 0 into every sample, so recovery teleported the
        // wreck from the mountain road down to sea level. Height must be interpolated by arc length.
        var start = new RecoveryPose(new Vec3(0f, 76.2f, 0f), 0f);
        var goal = new RecoveryPose(new Vec3(0f, 78.2f, 10f), 0f);
        bool ok = TrafficRecoveryPlanner.TryPlan(start, goal, Wheelbase, MaxSteer, out var trajectory);
        Check("altitude planned", ok, $"ok={ok} distance={trajectory.TotalDistance:F2}");
        if (!ok) {
            return;
        }
        float minY = float.PositiveInfinity;
        float maxY = float.NegativeInfinity;
        for (int i = 0; i < trajectory.SampleCount; i++) {
            float y = trajectory.SamplePositions[i].y;
            minY = MathF.Min(minY, y);
            maxY = MathF.Max(maxY, y);
        }
        Check("altitude samples keep the mountain height", minY >= 76.2f - 1e-3f && maxY <= 78.2f + 1e-3f,
            $"minY={minY:F3} maxY={maxY:F3} (expected 76.2..78.2)");
        Check("altitude first sample is start Y", MathF.Abs(trajectory.SamplePositions[0].y - 76.2f) < 1e-3f,
            $"firstY={trajectory.SamplePositions[0].y:F3}");
        Check("altitude last sample is goal Y", MathF.Abs(EndPosition(trajectory).y - 78.2f) < 1e-3f,
            $"lastY={EndPosition(trajectory).y:F3}");
        // Y advances monotonically with arc length (strictly, because start != goal height).
        bool monotonic = true;
        for (int i = 1; i < trajectory.SampleCount; i++) {
            monotonic &= trajectory.SamplePositions[i].y >= trajectory.SamplePositions[i - 1].y - 1e-4f;
        }
        Check("altitude rises monotonically", monotonic, $"samples={trajectory.SampleCount}");
        trajectory.SampleAt(trajectory.TotalDistance * 0.5f, out var mid, out _, out _);
        Check("sample-at mid keeps interpolated height", mid.y > 76.4f && mid.y < 78.0f,
            $"midY={mid.y:F3} at d={trajectory.TotalDistance * 0.5f:F2}");
    }

    private static void TestSmallNodePoolKeepsPlan() {
        // The node pool used to be sized exactly MaxExpandedNodes: the 6-way branching saturated it and
        // AddNode(-1) overwrote bestGoalNode with -1, so a feasible plan failed. Pool is now max(64, 4x).
        // 3.5 m ahead with 1.25 m steps reaches the goal on the 3rd expansion, i.e. after the pool has
        // already had to store ~13 nodes (more than MaxExpandedNodes = 12).
        var start = new RecoveryPose(new Vec3(0f, 0f, 0f), 0f);
        var goal = new RecoveryPose(new Vec3(0f, 0f, 3.5f), 0f);
        var options = new RecoveryPlannerOptions {
            StepMeters = 1.25f,
            MaxExpandedNodes = 12,
            MaxSteps = 48,
            GoalPositionTolerance = 0.45f,
        };
        bool ok = TrafficRecoveryPlanner.TryPlan(start, goal, Wheelbase, MaxSteer, options, out var trajectory);
        Check("small-pool plan survives overflow", ok && !trajectory.IsEmpty,
            $"ok={ok} samples={trajectory.SampleCount} primitives={trajectory.Count} " +
            $"pool={Math.Max(64, options.MaxExpandedNodes * 4)} expansions={options.MaxExpandedNodes}");
        if (ok) {
            Check("small-pool end pose still matches", EndMatches(trajectory, goal, 0.55f, 0.25f),
                $"end={Fmt(EndPosition(trajectory))} expected=(0.00,0.00,3.50)");
        }
    }

    private static void TestRestingStartReverseHasNoGearPenalty() {
        // A resting wreck has no "current gear", so the first reverse arc must not pay GearSwitchCostMeters.
        // 5 m of reverse costs ~5 * 1.35 ≈ 6.75; with the 2.5 m penalty it would be >= 9.2.
        var start = new RecoveryPose(new Vec3(0f, 0f, 0f), 0f);
        var goal = new RecoveryPose(new Vec3(0f, 0f, -5f), 0f);
        bool ok = TrafficRecoveryPlanner.TryPlan(start, goal, Wheelbase, MaxSteer, out var trajectory);
        Check("resting-reverse planned", ok, $"ok={ok} distance={trajectory.TotalDistance:F2} cost={trajectory.Cost:F2}");
        if (!ok) {
            return;
        }
        Check("resting-reverse has no gear-switch penalty", trajectory.Cost < 8.5f,
            $"cost={trajectory.Cost:F2} distance={trajectory.TotalDistance:F2} " +
            $"(reverse factor 1.35; +2.5 penalty would be > 9.2)");
        bool reverseFirst = trajectory.Count > 0 && trajectory.Primitives[0].Gear == RecoveryGear.Reverse;
        Check("resting-reverse starts in reverse", reverseFirst,
            $"firstGear={(trajectory.Count > 0 ? trajectory.Primitives[0].Gear.ToString() : "none")}");
    }

    private static void TestPoseBlockedDetour() {
        // A blocked box on the straight path only: the planner must steer around it, not through it.
        var start = new RecoveryPose(new Vec3(0f, 0f, 0f), 0f);
        var goal = new RecoveryPose(new Vec3(0f, 0f, 10f), 0f);
        int blockedChecks = 0;
        bool IsBlocked(float x, float z, float heading) {
            _ = heading;
            bool blocked = MathF.Abs(x) <= 1.2f && z >= 4f && z <= 6f;
            if (blocked) {
                blockedChecks++;
            }
            return blocked;
        }
        bool ok = TrafficRecoveryPlanner.TryPlan(start, goal, Wheelbase, MaxSteer, null, IsBlocked,
            out var trajectory);
        Check("blocked-detour planned", ok, $"ok={ok} blockedChecks={blockedChecks} " +
                                            $"distance={trajectory.TotalDistance:F2} segments={trajectory.Count}");
        if (!ok) {
            return;
        }
        Check("blocked callback was exercised", blockedChecks > 0, $"blockedChecks={blockedChecks}");
        float maxAbsX = 0f;
        for (int i = 0; i < trajectory.SampleCount; i++) {
            maxAbsX = MathF.Max(maxAbsX, MathF.Abs(trajectory.SamplePositions[i].x));
        }
        Check("detour passes beside the obstacle", maxAbsX > 1.2f,
            $"maxAbsX={maxAbsX:F2} (blocked band |x|<=1.2)");
        Check("detour still reaches the goal", EndMatches(trajectory, goal, 0.5f, 0.25f),
            $"end={Fmt(EndPosition(trajectory))}");
    }

    private static void TestSampleAtUsesExactArcLength() {
        // Non-integer multiple of the nominal step: SampleAt must use the recorded cumulative arc length,
        // not index = d / SampleStep (which drifts by up to a full sample on long manoeuvres).
        var start = new RecoveryPose(new Vec3(0f, 0f, 0f), 0f);
        var goal = new RecoveryPose(new Vec3(0f, 0f, 10.1f), 0f);
        var options = new RecoveryPlannerOptions { SampleStepMeters = 0.3f };
        if (!TrafficRecoveryPlanner.TryPlan(start, goal, Wheelbase, MaxSteer, options, out var trajectory)) {
            Check("arc-length sample setup", false, "plan failed");
            return;
        }
        bool monotonic = true;
        for (int i = 1; i < trajectory.SampleS.Length; i++) {
            monotonic &= trajectory.SampleS[i] >= trajectory.SampleS[i - 1] - 1e-4f;
        }
        Check("sample arc lengths monotonic", monotonic && trajectory.SampleS.Length == trajectory.SampleCount,
            $"samples={trajectory.SampleCount} lastS={(trajectory.SampleS.Length > 0 ? trajectory.SampleS[^1] : float.NaN):F3} " +
            $"total={trajectory.TotalDistance:F3}");
        Check("sample arc length ends at total", MathF.Abs(trajectory.SampleS[^1] - trajectory.TotalDistance) < 1e-3f,
            $"lastS={trajectory.SampleS[^1]:F3} total={trajectory.TotalDistance:F3}");
        float d = trajectory.TotalDistance * 0.37f;
        trajectory.SampleAt(d, out var sampled, out _, out _);
        // Reference: locate the bracketing samples by arc length and interpolate manually.
        int i0 = 0;
        while (i0 + 2 < trajectory.SampleCount && trajectory.SampleS[i0 + 1] <= d) {
            i0++;
        }
        float span = trajectory.SampleS[i0 + 1] - trajectory.SampleS[i0];
        float t = span > 1e-6f ? (d - trajectory.SampleS[i0]) / span : 0f;
        var a = trajectory.SamplePositions[i0];
        var b = trajectory.SamplePositions[i0 + 1];
        var expected = new Vec3(a.x + (b.x - a.x) * t, a.y + (b.y - a.y) * t, a.z + (b.z - a.z) * t);
        float error = MathF.Sqrt((sampled.x - expected.x) * (sampled.x - expected.x)
                                 + (sampled.z - expected.z) * (sampled.z - expected.z));
        Check("sample-at follows exact arc length", error < 1e-3f,
            $"error={error:F5} m at d={d:F3} (nominal index would be {d / trajectory.SampleStep:F2})");
    }

    // ------------------------------------------------------------------ helpers

    private static void Check(string name, bool condition, string detail) {
        _checks++;
        if (!condition) {
            _failed++;
            Console.WriteLine($"  FAIL {name}: {detail}");
        } else {
            Console.WriteLine($"  ok   {name}: {detail}");
        }
    }

    private static string Fmt(Vec3 value) => $"({value.x:F2},{value.y:F2},{value.z:F2})";

    private static Vec3 EndPosition(RecoveryTrajectory trajectory) =>
        trajectory.SamplePositions[trajectory.SampleCount - 1];

    private static float EndHeading(RecoveryTrajectory trajectory) {
        var forward = trajectory.SampleForwards[trajectory.SampleCount - 1];
        return MathF.Atan2(forward.x, forward.z);
    }

    private static bool EndMatches(RecoveryTrajectory trajectory, in RecoveryPose goal,
                                   float positionTolerance, float headingTolerance) {
        var end = EndPosition(trajectory);
        float dx = end.x - goal.Position.x;
        float dz = end.z - goal.Position.z;
        float headingError = MathF.Abs(TrafficRecoveryPlanner.AngleDelta(EndHeading(trajectory), goal.Heading));
        return MathF.Sqrt(dx * dx + dz * dz) <= positionTolerance + 0.05f && headingError <= headingTolerance;
    }
}
