using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using BusDriver.Core;
using BusDriver.Core.traffic.graph;
using BusDriver.Core.traffic.simulation;

namespace BusDriver.Smoke;

/// <summary>
/// P2 integration coverage: cross-lane occupancy, stop line / red signal, junction mutex, blocked
/// exit, sudden obstacle, incident latching, stale events after swap-remove, and the 500-vehicle
/// 20-minute soak run. Numeric details are printed for every check.
/// </summary>
internal static partial class TrafficSimulationTests {
    private static void RunIntegrationTests() {
        TestCrossLaneSpan();
        TestRedLightGate();
        TestJunctionConflictTable();
        TestJunctionConcurrency();
        TestJunctionSameMovementFollow();
        TestCrossingJunctionConflict();
        TestCrossPortJunctionConflict();
        TestSameGreenOpposingLeftTurnConflict();
        TestPhaseSwitchClearsResidualHolder();
        TestExitCapacityReservation();
        TestPhaseSwitchWithExitReservation();
        TestJunctionNoStopAb();
        TestExitBlocked();
        TestSuddenObstacle();
        TestIncidentLatch();
        TestIncidentRejoin();
        TestRejoinValidation();
        TestIncidentGhostOccupancy();
        TestIncidentWreckObstacleAndRejoin();
        TestJunctionPermitRetention();
        TestJunctionHolderPortCompaction();
        TestJunctionSegmentDistanceDegenerate();
        TestLaneSpatialIndexStampWrap();
        TestLaneOccupancyObstacleQuery();
        TestObstacleProjectionIsolation();
        TestStageFDoubleObstacleAndCrossLane();
        TestLaneOccupancyHintsAndWindows();
        TestSpawnChecksEveryPredecessor();
        TestWaitingAtSignalWithLeaderAcrossJunction();
        TestWaitingAtSignalQueuePropagation();
        TestVehicleStoreSwapMapConsistency();
        TestSpawnSameTickAndStaticStats();
        TestIntentRngDeterministic();
        TestStaleEventAfterSwapRemove();
        TestLongRun500();
    }

    // ------------------------------------------------------------------ helpers

    private static TrafficId HandleOf(TrafficWorld world, int serialId) {
        if (!world.TryGetId(serialId, out TrafficId id)) {
            throw new InvalidOperationException($"serial {serialId} not found");
        }
        return id;
    }

    private static bool TrySlotOf(TrafficWorld world, int serialId, out int slot) {
        slot = -1;
        return world.TryGetId(serialId, out TrafficId id) && world.Vehicles.TryFind(id, out slot);
    }

    private static int MaxLaneReached(TrafficWorld world, int serialId) {
        return TrySlotOf(world, serialId, out int slot) ? world.Vehicles.FrontLane[slot] : -1;
    }

    /// <summary>Incident-wreck obstacle snapshot: same geometry path the Director feeds from a physics shell.</summary>
    private static ObstacleSnapshot WreckObstacle(TrafficId owner, Vec3 center, Vec3 forward,
        float halfLength, float halfWidth, float halfHeight, Vec3 velocity) {
        ObstacleSnapshot obstacle = ObstacleSnapshot.Create(center, forward, halfLength, halfWidth, halfHeight,
            velocity);
        obstacle.Kind = 2;
        obstacle.ExternalId = owner.Id;
        obstacle.Owner = owner;
        return obstacle;
    }

    // ------------------------------------------------------------------ cross lane

    private static void TestCrossLaneSpan() {
        Console.WriteLine("[cross-lane-span]");
        TrafficWorld world = new(SyntheticGraphs.Chain(3, 100f), NewSettings());
        // 12 m bus spawns with its front bumper exactly on the lane 0 -> 1 boundary.
        int bus = SpawnAt(world, 0, 94f, 12f, 12f);
        int carA = SpawnAt(world, 0, 75f, 12f);
        int carB = SpawnAt(world, 0, 55f, 12f);
        TrafficTickInput input = TrafficTickInput.Create();

        bool observedSpan = false;
        bool observedLane1 = false;
        int violations = 0;
        int gapViolations = 0;
        float worstGap = float.PositiveInfinity;
        for (int tick = 0; tick < 120; tick++) {
            Step(world, tick, ref input);
            violations += world.AuditOverlaps(out _);
            if (!TrySlotOf(world, bus, out int busSlot)) {
                continue;
            }
            int busLane = world.Vehicles.FrontLane[busSlot];
            float busFront = world.Vehicles.FrontS[busSlot];
            if (busLane == 1) {
                observedLane1 = true;
                if (busFront - 12f < 0f) {
                    observedSpan = true;
                }
            }
            // While the bus tail is still in lane 0 the follower front must stay behind it.
            if (busLane == 1) {
                float tailInLane0 = 100f + busFront - 12f;
                if (TrySlotOf(world, carA, out int carSlot) && world.Vehicles.FrontLane[carSlot] == 0) {
                    float gap = tailInLane0 - 2f - world.Vehicles.FrontS[carSlot];
                    if (gap < worstGap) {
                        worstGap = gap;
                    }
                    if (gap < -0.05f) {
                        gapViolations++;
                    }
                }
            }
        }

        (_, float busSpeed, _) = LeadState(world, bus);
        (_, float carSpeed, _) = LeadState(world, carA);
        Check("bus-into-lane1", observedLane1, "front lane advanced across the 100 m seam");
        Check("tail-spans-seam", observedSpan, "bus body occupied two lanes at once");
        Check("seam-gap-kept", gapViolations == 0, $"violations={gapViolations} worstGap={worstGap:F2}");
        Check("no-overlap", violations == 0, $"violations={violations}");
        Check("cross-lane-following", carSpeed > 5f && busSpeed > 5f, $"vBus={busSpeed:F2} vCar={carSpeed:F2}");
        _ = carB;
    }

    // ------------------------------------------------------------------ junction

    private static void TestRedLightGate() {
        Console.WriteLine("[red-light-gate]");
        TrafficSimSettings settings = NewSettings();
        settings.MaxVehicles = 32;
        TrafficWorld world = new(SyntheticGraphs.CrossJunction(120f, 14f, 200f), settings);
        int car = SpawnAt(world, 0, 80f, 15f);
        TrafficTickInput input = TrafficTickInput.Create();
        JunctionSignal[] signals = { new() { JunctionId = 900, State = JunctionSignalState.Stop } };
        input.Signals = signals;
        input.SignalCount = 1;

        int grants = 0;
        for (int tick = 0; tick < 300; tick++) {
            grants += Step(world, tick, ref input).Stats.JunctionGrants;
        }
        (_, float stoppedSpeed, float stoppedFront) = LeadState(world, car);
        Check("red-stops-before-line", stoppedSpeed < 0.3f && stoppedFront <= 120.5f && stoppedFront >= 118f,
            $"v={stoppedSpeed:F3} frontS={stoppedFront:F2} laneEnd=120");
        Check("red-no-grant", grants == 0, $"grants={grants}");
        bool signalWaitFlag = world.TryGetPose(HandleOf(world, car), out PoseSnapshot stoppedPose)
                              && (stoppedPose.Flags & TrafficPoseFlags.WaitingAtSignal) != 0;
        byte waitReason = TrySlotOf(world, car, out int waitSlot) ? world.Vehicles.CandReason[waitSlot] : (byte)255;
        string waitDetail = TrySlotOf(world, car, out int waitSlot2)
            ? $"valid={world.Vehicles.CandValid[waitSlot2]} barrier={world.Vehicles.CandBarrierDist[waitSlot2]:F2} " +
              $"intent={world.Vehicles.IntentSuccessor[waitSlot2]} candJ={world.Vehicles.CandidateJunction[waitSlot2]} " +
              $"lane={world.Vehicles.FrontLane[waitSlot2]} front={world.Vehicles.FrontS[waitSlot2]:F2}"
            : "no slot";
        Check("red-pose-marks-signal-wait", signalWaitFlag,
            $"flags={stoppedPose.Flags} reason={waitReason} {waitDetail}");

        signals[0] = new JunctionSignal { JunctionId = 900, State = JunctionSignalState.Allow };
        int allowGrants = 0;
        int maxLane = 0;
        for (int tick = 300; tick < 900; tick++) {
            allowGrants += Step(world, tick, ref input).Stats.JunctionGrants;
            int lane = MaxLaneReached(world, car);
            if (lane > maxLane) {
                maxLane = lane;
            }
        }
        Check("green-granted", allowGrants > 0, $"grants={allowGrants}");
        Check("green-passes-junction", maxLane >= 2, $"maxLane={maxLane} (0=approach,1=connector,2=exit)");
    }

    /// <summary>
    /// The junction conflict table is the safety input of the multi-holder arbiter. Check the two
    /// synthetic extremes plus the criterion itself: the fixed ~2 m clearance keeps close-but-parallel
    /// lanes concurrent, while the old lane-width formula (half widths * 0.9 ≈ 3.2 m) marks them
    /// conflicting and degenerates back to a near-mutex.
    /// </summary>
    private static void TestJunctionConflictTable() {
        Console.WriteLine("[junction-conflict-table]");
        LaneTable wideLanes = LaneTable.Build(SyntheticGraphs.CrossJunction(120f, 14f, 200f));
        JunctionConflicts wide = JunctionConflicts.Build(wideLanes);
        Check("conflict-parallel-nonconflicting",
            wide.MovementCount == 4 && wide.ConflictingPairs == 0 && wide.NonConflictingPairs == 6,
            $"movements={wide.MovementCount} conflicting={wide.ConflictingPairs} nonConflicting={wide.NonConflictingPairs} (40 m apart)");

        LaneTable crossLanes = LaneTable.Build(SyntheticGraphs.CrossingJunction(120f, 14f, 200f));
        JunctionConflicts cross = JunctionConflicts.Build(crossLanes);
        Check("conflict-crossing-serialised",
            cross.MovementCount == 2 && cross.ConflictingPairs == 1 && cross.NonConflictingPairs == 0,
            $"movements={cross.MovementCount} conflicting={cross.ConflictingPairs} nonConflicting={cross.NonConflictingPairs} (perpendicular)");

        // Two parallel approaches 3 m apart: bodies (1.9 m) pass but the old lane-width threshold does not.
        var builder = new SyntheticGraphBuilder();
        for (int i = 0; i < 2; i++) {
            float offset = i * 3f;
            int approach = builder.AddStraightLane(new Vec3(offset, 0f, -120f), new Vec3(0f, 0f, 1f), 120f);
            int connector = builder.AddStraightLane(new Vec3(offset, 0f, 0f), new Vec3(0f, 0f, 1f), 14f,
                3.5f, 20f, TrafficLaneKind.Connector, 900);
            int exit = builder.AddStraightLane(new Vec3(offset, 0f, 14f), new Vec3(0f, 0f, 1f), 200f);
            builder.AddSuccessor(approach, connector);
            builder.AddSuccessor(connector, exit);
        }
        LaneTable closeLanes = LaneTable.Build(builder.Build());
        JunctionConflicts closeClearance = JunctionConflicts.Build(closeLanes);
        JunctionConflicts closeWidths = JunctionConflicts.Build(closeLanes, 2f, useLaneWidths: true);
        Check("conflict-clearance-vs-lanewidth",
            closeClearance.NonConflictingPairs == 1 && closeWidths.ConflictingPairs == 1,
            $"3m parallel pair: clearance mode nonConflicting={closeClearance.NonConflictingPairs} " +
            $"laneWidth mode conflicting={closeWidths.ConflictingPairs} (clearance={closeClearance.Clearance:F1}m)");
    }

    /// <summary>
    /// Four parallel connector lanes (40 m apart, one junction id) must be granted concurrently: their
    /// paths never cross, so a vehicle on one approach should not be forced to stop because another
    /// approach is inside the junction. This is the regression for "no-signal junction with no conflict
    /// still queues" (the old whole-junction mutex).
    /// </summary>
    private static void TestJunctionConcurrency() {
        Console.WriteLine("[junction-concurrency]");
        TrafficSimSettings settings = NewSettings();
        settings.MaxVehicles = 32;
        TrafficWorld world = new(SyntheticGraphs.CrossJunction(120f, 14f, 200f), settings);
        int[] cars = {
            SpawnAt(world, 0, 80f, 12f),
            SpawnAt(world, 3, 80f, 12f),
            SpawnAt(world, 6, 80f, 12f),
            SpawnAt(world, 9, 80f, 12f),
        };
        TrafficTickInput input = TrafficTickInput.Create();
        float[] minSpeed = { float.MaxValue, float.MaxValue, float.MaxValue, float.MaxValue };
        int[] maxLane = new int[cars.Length];
        int maxConcurrent = 0;
        int concurrentGrants = 0;
        int grants = 0;
        int violations = 0;
        for (int tick = 0; tick < 600; tick++) {
            TrafficTickOutput output = Step(world, tick, ref input);
            grants += output.Stats.JunctionGrants;
            concurrentGrants += output.Stats.JunctionConcurrentGrants;
            if (output.Stats.JunctionMaxConcurrentHolders > maxConcurrent) {
                maxConcurrent = output.Stats.JunctionMaxConcurrentHolders;
            }
            violations += world.AuditOverlaps(out _);
            for (int i = 0; i < cars.Length; i++) {
                if (world.TryGetId(cars[i], out TrafficId id) && world.Vehicles.TryFind(id, out int slot)
                    && world.Vehicles.State[slot] == TrafficEntityState.Active) {
                    float speed = world.Vehicles.Speed[slot];
                    if (speed < minSpeed[i]) {
                        minSpeed[i] = speed;
                    }
                    int lane = world.Vehicles.FrontLane[slot];
                    if (lane > maxLane[i]) {
                        maxLane[i] = lane;
                    }
                }
            }
        }
        float worstMin = MathF.Min(MathF.Min(minSpeed[0], minSpeed[1]), MathF.Min(minSpeed[2], minSpeed[3]));
        int cleared = 0;
        for (int i = 0; i < cars.Length; i++) {
            if (maxLane[i] >= 2) {
                cleared++;
            }
        }
        Check("nonconflicting-concurrent", maxConcurrent >= 2,
            $"maxConcurrentHolders={maxConcurrent} concurrentGrants={concurrentGrants} grants={grants}");
        Check("nonconflicting-all-granted", grants >= cars.Length, $"grants={grants}");
        Check("nonconflicting-no-stop", worstMin > 2f,
            $"worstMinSpeed={worstMin:F2} m/s perCar=[{minSpeed[0]:F2},{minSpeed[1]:F2},{minSpeed[2]:F2},{minSpeed[3]:F2}]");
        Check("nonconflicting-all-cleared", cleared == cars.Length, $"cleared={cleared}/{cars.Length}");
        Check("nonconflicting-no-overlap", violations == 0, $"violations={violations}");
    }

    /// <summary>
    /// Regression for "AI stops at a green light": two cars following the same entry movement must not be
    /// serialised by the junction conflict table (the table marks a movement as conflicting with itself).
    /// Before the fix the follower was denied until the leader had cleared the whole junction, so it
    /// stopped at the stop line and pulled away again (measured on the real map: 42 925 / 42 925 conflict
    /// denials were same-movement). Now the follower keeps rolling and only leader spacing / exit room apply.
    /// </summary>
    private static void TestJunctionSameMovementFollow() {
        Console.WriteLine("[junction-same-movement-follow]");
        TrafficSimSettings settings = NewSettings();
        settings.MaxVehicles = 32;
        TrafficWorld world = new(SyntheticGraphs.CrossJunction(120f, 14f, 200f), settings);
        int leader = SpawnAt(world, 0, 60f, 12f);
        int follower = SpawnAt(world, 0, 40f, 12f);
        TrafficTickInput input = TrafficTickInput.Create();
        int sameMovementDenials = 0;
        int crossMovementDenials = 0;
        int grants = 0;
        float followerMinSpeed = float.MaxValue;
        int leaderLane = -1;
        int followerLane = -1;
        int violations = 0;
        for (int tick = 0; tick < 600; tick++) {
            TrafficTickOutput output = Step(world, tick, ref input);
            grants += output.Stats.JunctionGrants;
            sameMovementDenials += output.Stats.JunctionSameMovementConflictDenials;
            crossMovementDenials += output.Stats.JunctionCrossMovementConflictDenials;
            violations += world.AuditOverlaps(out _);
            if (TrySlotOf(world, follower, out int slot)
                && world.Vehicles.State[slot] == TrafficEntityState.Active) {
                followerMinSpeed = MathF.Min(followerMinSpeed, world.Vehicles.Speed[slot]);
                followerLane = Math.Max(followerLane, world.Vehicles.FrontLane[slot]);
            }
            if (TrySlotOf(world, leader, out int leaderSlot)
                && world.Vehicles.State[leaderSlot] == TrafficEntityState.Active) {
                leaderLane = Math.Max(leaderLane, world.Vehicles.FrontLane[leaderSlot]);
            }
        }
        Check("same-movement-no-self-conflict", sameMovementDenials == 0,
            $"sameMovementDenials={sameMovementDenials} crossMovementDenials={crossMovementDenials} grants={grants}");
        Check("same-movement-follower-keeps-rolling", followerMinSpeed > 2f,
            $"followerMinSpeed={followerMinSpeed:F2} m/s");
        Check("same-movement-both-cleared", leaderLane >= 2 && followerLane >= 2,
            $"leaderLane={leaderLane} followerLane={followerLane}");
        Check("same-movement-no-overlap", violations == 0, $"violations={violations}");
    }

    /// <summary>
    /// Two perpendicular connectors crossing at the origin must stay mutually exclusive: the conflict
    /// table has to deny the second movement until the first holder clears, even though both use the same
    /// junction id.
    /// </summary>
    private static void TestCrossingJunctionConflict() {
        Console.WriteLine("[junction-crossing-conflict]");
        TrafficSimSettings settings = NewSettings();
        settings.MaxVehicles = 32;
        TrafficWorld world = new(SyntheticGraphs.CrossingJunction(120f, 14f, 200f), settings);
        int carSouth = SpawnAt(world, 0, 80f, 12f);
        int carWest = SpawnAt(world, 3, 80f, 12f);
        TrafficTickInput input = TrafficTickInput.Create();
        int maxConcurrent = 0;
        int grants = 0;
        int conflictDenials = 0;
        int violations = 0;
        int laneSouth = 0;
        int laneWest = 0;
        for (int tick = 0; tick < 600; tick++) {
            TrafficTickOutput output = Step(world, tick, ref input);
            grants += output.Stats.JunctionGrants;
            conflictDenials += output.Stats.JunctionConflictDenials;
            if (output.Stats.JunctionMaxConcurrentHolders > maxConcurrent) {
                maxConcurrent = output.Stats.JunctionMaxConcurrentHolders;
            }
            violations += world.AuditOverlaps(out _);
            laneSouth = Math.Max(laneSouth, MaxLaneReached(world, carSouth));
            laneWest = Math.Max(laneWest, MaxLaneReached(world, carWest));
        }
        Check("crossing-never-concurrent", maxConcurrent <= 1,
            $"maxConcurrentHolders={maxConcurrent} grants={grants}");
        Check("crossing-both-granted", grants >= 2, $"grants={grants}");
        Check("crossing-conflict-denials", conflictDenials > 0, $"conflictDenials={conflictDenials}");
        Check("crossing-both-passed", laneSouth >= 2 && laneWest >= 5,
            $"laneSouth={laneSouth} laneWest={laneWest} (2 = north exit, 5 = east exit)");
        Check("crossing-no-overlap", violations == 0, $"violations={violations}");
    }

    /// <summary>
    /// Two different signal ports of one physical junction whose connector paths cross must still be
    /// mutually exclusive without signals. This is the F8 regression: before the double-id split each
    /// port was its own junction, so neither the conflict table nor the arbiter could see the crossing.
    /// </summary>
    private static void TestCrossPortJunctionConflict() {
        Console.WriteLine("[junction-cross-port-conflict]");
        TrafficSimSettings settings = NewSettings();
        settings.MaxVehicles = 32;
        TrafficWorld world = new(SyntheticGraphs.CrossingJunctionWithPorts(120f, 14f, 200f), settings);
        int carSouth = SpawnAt(world, 0, 80f, 12f);
        int carWest = SpawnAt(world, 3, 80f, 12f);
        TrafficTickInput input = TrafficTickInput.Create();
        int maxConcurrent = 0;
        int conflictDenials = 0;
        int grants = 0;
        int laneSouth = 0;
        int laneWest = 0;
        for (int tick = 0; tick < 600; tick++) {
            TrafficTickOutput output = Step(world, tick, ref input);
            grants += output.Stats.JunctionGrants;
            conflictDenials += output.Stats.JunctionConflictDenials;
            maxConcurrent = Math.Max(maxConcurrent, output.Stats.JunctionMaxConcurrentHolders);
            laneSouth = Math.Max(laneSouth, MaxLaneReached(world, carSouth));
            laneWest = Math.Max(laneWest, MaxLaneReached(world, carWest));
        }
        Check("cross-port-never-concurrent", maxConcurrent <= 1,
            $"maxConcurrentHolders={maxConcurrent} grants={grants}");
        Check("cross-port-conflict-denials", conflictDenials > 0, $"conflictDenials={conflictDenials}");
        Check("cross-port-both-passed", laneSouth >= 2 && laneWest >= 5,
            $"laneSouth={laneSouth} laneWest={laneWest}");
        Check("cross-port-no-overlap", world.AuditOverlaps(out _) == 0, "post-run overlap audit");
    }

    /// <summary>
    /// Opposite approaches of one physical junction can both show green in the same phase (a left turn
    /// and the opposing through movement). The arbiter must still serialise them because their connector
    /// paths cross — green is a permission to request, not a conflict exemption.
    /// </summary>
    private static void TestSameGreenOpposingLeftTurnConflict() {
        Console.WriteLine("[junction-same-green-opposing-left]");
        TrafficSimSettings settings = NewSettings();
        settings.MaxVehicles = 32;
        TrafficWorld world = new(SyntheticGraphs.OpposingLeftTurnJunction(120f), settings);
        int carSouth = SpawnAt(world, 0, 80f, 12f);
        int carNorth = SpawnAt(world, 3, 80f, 12f);
        JunctionSignal[] signals = {
            new() { JunctionId = 0, State = JunctionSignalState.Allow },
            new() { JunctionId = 1, State = JunctionSignalState.Allow },
        };
        TrafficTickInput input = TrafficTickInput.Create();
        input.Signals = signals;
        input.SignalCount = signals.Length;
        int maxConcurrent = 0;
        int conflictDenials = 0;
        int grants = 0;
        int laneSouth = 0;
        int laneNorth = 0;
        for (int tick = 0; tick < 900; tick++) {
            TrafficTickOutput output = Step(world, tick, ref input);
            grants += output.Stats.JunctionGrants;
            conflictDenials += output.Stats.JunctionConflictDenials;
            maxConcurrent = Math.Max(maxConcurrent, output.Stats.JunctionMaxConcurrentHolders);
            laneSouth = Math.Max(laneSouth, MaxLaneReached(world, carSouth));
            laneNorth = Math.Max(laneNorth, MaxLaneReached(world, carNorth));
        }
        Check("same-green-never-concurrent", maxConcurrent <= 1,
            $"maxConcurrentHolders={maxConcurrent} grants={grants}");
        Check("same-green-conflict-denials", conflictDenials > 0, $"conflictDenials={conflictDenials}");
        Check("same-green-both-passed", laneSouth >= 2 && laneNorth >= 5,
            $"laneSouth={laneSouth} (left-turn exit=2) laneNorth={laneNorth} (through exit=5)");
        Check("same-green-no-overlap", world.AuditOverlaps(out _) == 0, "post-run overlap audit");
    }

    /// <summary>
    /// Phase switch while a car from the previous phase is still inside the junction: the newly green
    /// movement must wait for the residual holder to clear, not be released into its path.
    /// </summary>
    private static void TestPhaseSwitchClearsResidualHolder() {
        Console.WriteLine("[junction-phase-switch-clear]");
        TrafficSimSettings settings = NewSettings();
        settings.MaxVehicles = 32;
        TrafficWorld world = new(SyntheticGraphs.CrossingJunctionWithPorts(120f, 14f, 200f), settings);
        int carSouth = SpawnAt(world, 0, 80f, 12f);
        int carWest = SpawnAt(world, 3, 80f, 12f);
        JunctionSignal[] signals = {
            new() { JunctionId = 0, State = JunctionSignalState.Allow },
            new() { JunctionId = 1, State = JunctionSignalState.Stop },
        };
        TrafficTickInput input = TrafficTickInput.Create();
        input.Signals = signals;
        input.SignalCount = signals.Length;

        // Let the south car enter the junction under its green.
        bool southEntered = false;
        for (int tick = 0; tick < 300 && !southEntered; tick++) {
            Step(world, tick, ref input);
            if (TrySlotOf(world, carSouth, out int slot) &&
                world.Lanes.LaneJunction[world.Vehicles.FrontLane[slot]] >= 0) {
                southEntered = true;
            }
        }
        Check("phase-south-entered", southEntered, "south car reached the connector");

        // Switch the phase: south red, west green while the south car is still inside.
        signals[0] = new JunctionSignal { JunctionId = 0, State = JunctionSignalState.Stop };
        signals[1] = new JunctionSignal { JunctionId = 1, State = JunctionSignalState.Allow };
        int residualDenials = 0;
        int overlapTicks = 0;
        int maxConcurrent = 0;
        bool southCleared = false;
        int westMaxLane = 0;
        for (int tick = 300; tick < 900; tick++) {
            TrafficTickOutput output = Step(world, tick, ref input);
            residualDenials += output.Stats.JunctionConflictDenials;
            maxConcurrent = Math.Max(maxConcurrent, output.Stats.JunctionMaxConcurrentHolders);
            westMaxLane = Math.Max(westMaxLane, MaxLaneReached(world, carWest));
            bool southInside = TrySlotOf(world, carSouth, out int southSlot) &&
                               world.Lanes.LaneJunction[world.Vehicles.FrontLane[southSlot]] >= 0;
            bool westInside = TrySlotOf(world, carWest, out int westSlot) &&
                              world.Lanes.LaneJunction[world.Vehicles.FrontLane[westSlot]] >= 0;
            if (southInside && westInside) {
                overlapTicks++;
            }
            if (!southInside) {
                southCleared = true;
            }
        }
        Check("phase-switch-residual-denials", residualDenials > 0,
            $"conflictDenials after switch={residualDenials}");
        Check("phase-switch-no-concurrent-entry", maxConcurrent <= 1 && overlapTicks == 0,
            $"maxConcurrent={maxConcurrent} bothInsideTicks={overlapTicks}");
        Check("phase-switch-south-cleared", southCleared, "south car left the junction");
        Check("phase-switch-west-passed", westMaxLane >= 5, $"westMaxLane={westMaxLane} (exit=5)");
    }

    /// <summary>
    /// Exit capacity must hold across ticks, not only inside one <c>Arbitrate</c> pass. The fixture's exit
    /// lane fits exactly one car (a parked body closes it right after the junction mouth), so:
    /// tick 0 grants the leader, tick 1 and every following tick deny the follower (the leader's exit
    /// space stays reserved until its body actually reaches the exit). Removing the downstream body then
    /// lets the follower through. A second fixture drops the holder while it still reserves the exit and
    /// checks that the reservation is released with it.
    /// </summary>
    private static void TestExitCapacityReservation() {
        Console.WriteLine("[junction-exit-capacity]");
        TrafficSimSettings settings = NewSettings();
        settings.MaxVehicles = 32;
        TrafficWorld world = new(SyntheticGraphs.CrossJunction(120f, 14f, 200f), settings);
        int leader = SpawnAt(world, 0, 100f, 0f);
        int follower = SpawnAt(world, 0, 88f, 0f);
        ObstacleSnapshot[] obstacles = {
            ObstacleSnapshot.Create(new Vec3(0f, 0f, 24.25f), new Vec3(0f, 0f, 1f), 2.25f, 1.25f, 1.5f,
                Vec3.Zero),
        };
        TrafficTickInput input = TrafficTickInput.Create();
        input.Obstacles = obstacles;
        input.ObstacleCount = 1;
        TrafficTickOutput output = Step(world, 0, ref input);
        Check("exit-capacity-one-grant", output.Stats.JunctionGrants == 1,
            $"grants={output.Stats.JunctionGrants} (exit free gap fits exactly one car)");
        Check("exit-capacity-second-denied", output.Stats.JunctionExitDenials >= 1,
            $"exitDenials={output.Stats.JunctionExitDenials}");
        TrafficId leaderId = HandleOf(world, leader);
        TrafficId followerId = HandleOf(world, follower);
        bool leaderHolds = world.Arbiter.IsHolder(0, leaderId);
        bool followerHolds = world.Arbiter.IsHolder(0, followerId);
        Check("exit-capacity-only-first-entered", leaderHolds && !followerHolds,
            $"leaderHolds={leaderHolds} followerHolds={followerHolds} holders={world.Arbiter.HolderCount(0)}");

        // The exact cross-tick regression: the reservation must survive into tick 1.
        output = Step(world, 1, ref input);
        Check("exit-capacity-tick1-denied",
            output.Stats.JunctionGrants == 0 && !world.Arbiter.IsHolder(0, followerId),
            $"tick1 grants={output.Stats.JunctionGrants} exitDenials={output.Stats.JunctionExitDenials} " +
            $"followerHolds={world.Arbiter.IsHolder(0, followerId)}");

        // Keep stepping until the leader's front bumper actually reaches the exit lane. The follower must
        // never receive a permit and must stay on the approach lane (front bumper outside the junction).
        int ticksToExit = 0;
        bool followerEverHeld = false;
        bool followerStayedOutside = true;
        for (int tick = 2; tick < 500; tick++) {
            output = Step(world, tick, ref input);
            followerEverHeld |= world.Arbiter.IsHolder(0, followerId);
            if (TrySlotOf(world, follower, out int followerSlot)
                && world.Vehicles.FrontLane[followerSlot] != 0) {
                followerStayedOutside = false;
            }
            if (TrySlotOf(world, leader, out int leaderSlot) && world.Vehicles.FrontLane[leaderSlot] == 2) {
                ticksToExit = tick;
                break;
            }
        }
        Check("exit-capacity-waits-until-leader-reaches-exit",
            ticksToExit > 1 && !followerEverHeld && followerStayedOutside,
            $"ticksToExit={ticksToExit} followerEverHeld={followerEverHeld} " +
            $"followerStayedOutside={followerStayedOutside}");

        // The exit is still physically blocked, so the reservation hand-off to occupancy must keep denying
        // the follower for a while (tail of the leader never clears the parked body).
        int blockedTicks = 0;
        for (int tick = ticksToExit + 1; tick < ticksToExit + 150; tick++) {
            output = Step(world, tick, ref input);
            if (world.Arbiter.IsHolder(0, followerId)) {
                blockedTicks = -1;
                break;
            }
        }
        Check("exit-capacity-blocked-exit-keeps-follower-out", blockedTicks == 0,
            $"blockedTicks={blockedTicks} followerHolds={world.Arbiter.IsHolder(0, followerId)}");

        // Clear the downstream body: the leader pulls away and the follower must be granted/pass.
        input.ObstacleCount = 0;
        bool followerGranted = false;
        int maxFollowerLane = 0;
        for (int tick = ticksToExit + 151; tick < ticksToExit + 900; tick++) {
            output = Step(world, tick, ref input);
            followerGranted |= world.Arbiter.IsHolder(0, followerId);
            if (TrySlotOf(world, follower, out int slot)) {
                maxFollowerLane = Math.Max(maxFollowerLane, world.Vehicles.FrontLane[slot]);
            }
            if (followerGranted && maxFollowerLane >= 2) {
                break;
            }
        }
        Check("exit-capacity-follower-granted-after-clear", followerGranted,
            $"followerGranted={followerGranted} maxFollowerLane={maxFollowerLane}");
        Check("exit-capacity-follower-passed-exit", maxFollowerLane >= 2,
            $"maxFollowerLane={maxFollowerLane} (2 = exit lane)");
        Check("exit-capacity-no-overlap", world.AuditOverlaps(out _) == 0, "post-run overlap audit");

        // Removing a holder must release its reservation immediately (no stale cross-tick capacity).
        TrafficWorld releaseWorld = new(SyntheticGraphs.CrossJunction(120f, 14f, 200f), settings);
        int releaseLeader = SpawnAt(releaseWorld, 0, 100f, 0f);
        int releaseFollower = SpawnAt(releaseWorld, 0, 88f, 0f);
        TrafficTickInput releaseInput = TrafficTickInput.Create();
        releaseInput.Obstacles = obstacles;
        releaseInput.ObstacleCount = 1;
        Step(releaseWorld, 0, ref releaseInput);
        TrafficId releaseFollowerId = HandleOf(releaseWorld, releaseFollower);
        bool deniedBeforeRelease = !releaseWorld.Arbiter.IsHolder(0, releaseFollowerId);
        Check("exit-capacity-release-setup-denied", deniedBeforeRelease,
            $"followerHolds={releaseWorld.Arbiter.IsHolder(0, releaseFollowerId)}");
        Check("exit-capacity-release-despawn", releaseWorld.RequestDespawn(HandleOf(releaseWorld, releaseLeader)),
            "leader despawn accepted");
        releaseInput.ObstacleCount = 0;
        TrafficTickOutput releaseOutput = Step(releaseWorld, 1, ref releaseInput);
        // The follower also needs to have entered the request window by this tick; it has (spawned 88 m in
        // a 120 m lane). It must now be granted: the removed holder no longer reserves the exit.
        Check("exit-capacity-released-with-holder",
            releaseWorld.Arbiter.IsHolder(0, releaseFollowerId) || releaseOutput.Stats.JunctionGrants >= 1,
            $"followerHolds={releaseWorld.Arbiter.IsHolder(0, releaseFollowerId)} " +
            $"grants={releaseOutput.Stats.JunctionGrants}");
    }

    /// <summary>
    /// Phase switch combined with a one-car exit: the same-direction follower is denied while the first
    /// holder approaches/occupies the exit. After the phase turns red for that approach, the follower
    /// remains at the entry (no permit) and the crossing movement gets the junction only once the holder
    /// has physically cleared it.
    /// </summary>
    private static void TestPhaseSwitchWithExitReservation() {
        Console.WriteLine("[junction-phase-switch-exit-reservation]");
        TrafficSimSettings settings = NewSettings();
        settings.MaxVehicles = 32;
        TrafficWorld world = new(SyntheticGraphs.CrossingJunctionWithPorts(120f, 14f, 200f), settings);
        int southLeader = SpawnAt(world, 0, 80f, 12f);
        int southFollower = SpawnAt(world, 0, 66f, 12f);
        int westCar = SpawnAt(world, 3, 80f, 12f);
        // Close the north exit right after the junction mouth (same fixture as the capacity test).
        ObstacleSnapshot[] obstacles = {
            ObstacleSnapshot.Create(new Vec3(0f, 0f, 24.25f), new Vec3(0f, 0f, 1f), 2.25f, 1.25f, 1.5f,
                Vec3.Zero),
        };
        JunctionSignal[] signals = {
            new() { JunctionId = 0, State = JunctionSignalState.Allow },
            new() { JunctionId = 1, State = JunctionSignalState.Stop },
        };
        TrafficTickInput input = TrafficTickInput.Create();
        input.Obstacles = obstacles;
        input.ObstacleCount = 1;
        input.Signals = signals;
        input.SignalCount = 2;

        TrafficId leaderId = HandleOf(world, southLeader);
        TrafficId followerId = HandleOf(world, southFollower);
        // Run until the leader is inside the junction; the follower must not have entered.
        bool leaderInside = false;
        bool followerHeld = false;
        int maxFollowerLane = 0;
        for (int tick = 0; tick < 300 && !leaderInside; tick++) {
            Step(world, tick, ref input);
            followerHeld |= world.Arbiter.IsHolder(0, followerId);
            if (TrySlotOf(world, southFollower, out int followerSlot)) {
                maxFollowerLane = Math.Max(maxFollowerLane, world.Vehicles.FrontLane[followerSlot]);
            }
            leaderInside = TrySlotOf(world, southLeader, out int leaderSlot)
                           && world.Lanes.LaneJunction[world.Vehicles.FrontLane[leaderSlot]] >= 0;
        }
        Check("phase-exit-leader-inside", leaderInside, "south leader reached the junction");
        Check("phase-exit-follower-outside", !followerHeld && maxFollowerLane == 0,
            $"followerHeld={followerHeld} maxFollowerLane={maxFollowerLane}");

        // Switch phases while the leader is still inside. The west car is green but must wait for clearance.
        signals[0] = new JunctionSignal { JunctionId = 0, State = JunctionSignalState.Stop };
        signals[1] = new JunctionSignal { JunctionId = 1, State = JunctionSignalState.Allow };
        int bothInsideTicks = 0;
        bool westEnteredBeforeClear = false;
        bool leaderCleared = false;
        int westMaxLane = 0;
        for (int tick = 301; tick < 1200; tick++) {
            Step(world, tick, ref input);
            bool leaderInsideNow = TrySlotOf(world, southLeader, out int leaderSlot)
                                   && world.Lanes.LaneJunction[world.Vehicles.FrontLane[leaderSlot]] >= 0;
            bool westInside = TrySlotOf(world, westCar, out int westSlot)
                              && world.Lanes.LaneJunction[world.Vehicles.FrontLane[westSlot]] >= 0;
            if (leaderInsideNow && westInside) {
                bothInsideTicks++;
            }
            if (westInside && !leaderCleared) {
                westEnteredBeforeClear = true;
            }
            if (!leaderInsideNow) {
                leaderCleared = true;
            }
            westMaxLane = Math.Max(westMaxLane, MaxLaneReached(world, westCar));
            if (leaderCleared && westMaxLane >= 5) {
                break;
            }
        }
        Check("phase-exit-never-both-inside", bothInsideTicks == 0 && !westEnteredBeforeClear,
            $"bothInsideTicks={bothInsideTicks} westEnteredBeforeClear={westEnteredBeforeClear}");
        Check("phase-exit-follower-still-outside", maxFollowerLane == 0,
            $"maxFollowerLane={maxFollowerLane}");
        Check("phase-exit-west-passes-after-clear", westMaxLane >= 5,
            $"westMaxLane={westMaxLane} (5 = east exit)");
        Check("phase-exit-leader-cleared", leaderCleared, "south leader left the junction");
        Check("phase-exit-no-overlap", world.AuditOverlaps(out _) == 0, "post-run overlap audit");
    }

    /// <summary>
    /// Obstacle projection must isolate elevated from ground roads and must sweep both along-lane
    /// directions plus lateral cut-ins. A body on an overpass must not brake the road under it; a body
    /// approaching backwards must still widen its blocked interval towards the approaching car.
    /// </summary>
    private static void TestObstacleProjectionIsolation() {
        Console.WriteLine("[obstacle-projection-isolation]");
        TrafficSimSettings settings = NewSettings();
        settings.ObstaclePredictionTicks = 10;

        var builder = new SyntheticGraphBuilder();
        int ground = builder.AddStraightLane(new Vec3(0f, 0f, 0f), new Vec3(0f, 0f, 1f), 600f);
        int deck = builder.AddStraightLane(new Vec3(0f, 10f, 0f), new Vec3(0f, 0f, 1f), 600f);
        LaneTable table = LaneTable.Build(builder.Build());
        var projector = new ObstacleProjector(table, settings);
        ObstacleSnapshot[] upper = {
            ObstacleSnapshot.Create(new Vec3(0f, 10f, 100f), new Vec3(0f, 0f, 1f), 2.25f, 1.25f, 1.5f,
                Vec3.Zero),
        };
        TrafficTickInput input = TrafficTickInput.Create();
        input.Obstacles = upper;
        input.ObstacleCount = 1;
        projector.Collect(in input, 0.1f);
        bool hitGround = false;
        bool hitDeck = false;
        for (int i = 0; i < projector.IntervalCount; i++) {
            if (projector.IntervalLane(i) == ground) hitGround = true;
            if (projector.IntervalLane(i) == deck) hitDeck = true;
        }
        Check("vertical-isolation-overpass", hitDeck && !hitGround,
            $"ground={hitGround} deck={hitDeck} intervals={projector.IntervalCount}");

        // Backwards-moving body: the interval must widen behind its centre (negative along velocity).
        var flatBuilder = new SyntheticGraphBuilder();
        flatBuilder.AddStraightLane(Vec3.Zero, new Vec3(0f, 0f, 1f), 600f);
        LaneTable flat = LaneTable.Build(flatBuilder.Build());
        var backProjector = new ObstacleProjector(flat, settings);
        ObstacleSnapshot[] backwards = {
            ObstacleSnapshot.Create(new Vec3(0f, 0f, 100f), new Vec3(0f, 0f, 1f), 2.25f, 1.25f, 1.5f,
                new Vec3(0f, 0f, -10f)),
        };
        input.Obstacles = backwards;
        backProjector.Collect(in input, 0.1f);
        float tail = backProjector.IntervalCount > 0 ? backProjector.IntervalTail(0) : float.NaN;
        Check("backward-sweep", backProjector.IntervalCount > 0 && tail <= 100f - 2.25f - 9f,
            $"tail={tail:F2} (expected <= {100f - 2.25f - 9f:F2})");

        // Fast lateral cut-in: the current pose is outside the lane, the predicted pose is on it.
        var cutProjector = new ObstacleProjector(flat, settings);
        ObstacleSnapshot[] cutIn = {
            ObstacleSnapshot.Create(new Vec3(10f, 0f, 100f), new Vec3(0f, 0f, 1f), 2.25f, 1.25f, 1.5f,
                new Vec3(-10f, 0f, 0f)),
        };
        input.Obstacles = cutIn;
        cutProjector.Collect(in input, 0.1f);
        Check("lateral-cutin", cutProjector.IntervalCount > 0,
            $"intervals={cutProjector.IntervalCount} (predicted pose reaches the lane)");

        // Real longitudinal speed is carried into the occupancy entry (not hard-coded 0).
        var occupancy = new LaneOccupancy(flat, settings);
        backProjector.CountInto(occupancy);
        occupancy.AllocateLanes(backProjector.IntervalCount);
        backProjector.EmitInto(occupancy);
        occupancy.EndBuild();
        var forwardProjector = new ObstacleProjector(flat, settings);
        ObstacleSnapshot[] forward = {
            ObstacleSnapshot.Create(new Vec3(0f, 0f, 100f), new Vec3(0f, 0f, 1f), 2.25f, 1.25f, 1.5f,
                new Vec3(0f, 0f, 8f)),
        };
        input.Obstacles = forward;
        forwardProjector.Collect(in input, 0.1f);
        var forwardOccupancy = new LaneOccupancy(flat, settings);
        forwardProjector.CountInto(forwardOccupancy);
        forwardOccupancy.AllocateLanes(forwardProjector.IntervalCount);
        forwardProjector.EmitInto(forwardOccupancy);
        forwardOccupancy.EndBuild();
        float speed = forwardOccupancy.LaneEntryCount(0) > 0 ? forwardOccupancy.EntrySpeed(0, 0) : -1f;
        Check("obstacle-speed-projected", speed >= 8f - 1e-3f, $"entrySpeed={speed:F2} m/s");
    }

    /// <summary>
    /// A/B regression for "no-signal junction must not stop traffic that does not conflict":
    /// the same four parallel approaches are run with the conflict-aware arbiter (default) and with the
    /// old whole-junction mutex. The mutex forces the followers to stop at the stop line; the default
    /// keeps them rolling.
    /// </summary>
    private static void TestJunctionNoStopAb() {
        Console.WriteLine("[junction-no-stop-ab]");
        (int concurrentMulti, float worstMulti, int grantsMulti) = RunFourApproachJunction(wholeMutex: false);
        (int concurrentMutex, float worstMutex, int grantsMutex) = RunFourApproachJunction(wholeMutex: true);
        Check("ab-multi-concurrent", concurrentMulti >= 2,
            $"maxConcurrentHolders={concurrentMulti} (mutex={concurrentMutex})");
        Check("ab-mutex-serial", concurrentMutex <= 1, $"maxConcurrentHolders={concurrentMutex}");
        Check("ab-no-stop-with-conflict-table", worstMulti > 2f,
            $"worstMinSpeed multi={worstMulti:F2} m/s mutex={worstMutex:F2} m/s grants={grantsMulti}");
        Check("ab-mutex-does-stop", worstMutex < 0.5f && grantsMutex >= 4,
            $"worstMinSpeed mutex={worstMutex:F2} grants={grantsMutex}");
    }

    private static (int MaxConcurrent, float WorstMinSpeed, int Grants) RunFourApproachJunction(bool wholeMutex) {
        TrafficSimSettings settings = NewSettings();
        settings.MaxVehicles = 32;
        settings.WholeJunctionMutex = wholeMutex;
        TrafficWorld world = new(SyntheticGraphs.CrossJunction(120f, 14f, 200f), settings);
        int[] cars = {
            SpawnAt(world, 0, 80f, 12f),
            SpawnAt(world, 3, 80f, 12f),
            SpawnAt(world, 6, 80f, 12f),
            SpawnAt(world, 9, 80f, 12f),
        };
        TrafficTickInput input = TrafficTickInput.Create();
        float[] minSpeed = { float.MaxValue, float.MaxValue, float.MaxValue, float.MaxValue };
        int maxConcurrent = 0;
        int grants = 0;
        for (int tick = 0; tick < 600; tick++) {
            TrafficTickOutput output = Step(world, tick, ref input);
            grants += output.Stats.JunctionGrants;
            if (output.Stats.JunctionMaxConcurrentHolders > maxConcurrent) {
                maxConcurrent = output.Stats.JunctionMaxConcurrentHolders;
            }
            for (int i = 0; i < cars.Length; i++) {
                if (world.TryGetId(cars[i], out TrafficId id) && world.Vehicles.TryFind(id, out int slot)
                    && world.Vehicles.State[slot] == TrafficEntityState.Active) {
                    float speed = world.Vehicles.Speed[slot];
                    if (speed < minSpeed[i]) {
                        minSpeed[i] = speed;
                    }
                }
            }
        }
        float worst = MathF.Min(MathF.Min(minSpeed[0], minSpeed[1]), MathF.Min(minSpeed[2], minSpeed[3]));
        return (maxConcurrent, worst, grants);
    }

    private static void TestExitBlocked() {
        Console.WriteLine("[exit-blocked]");
        TrafficSimSettings settings = NewSettings();
        settings.MaxVehicles = 32;
        TrafficWorld world = new(SyntheticGraphs.CrossJunction(120f, 14f, 200f), settings);
        int car = SpawnAt(world, 0, 80f, 15f);

        // Parked body inside the exit lane, right behind the junction mouth: no room for a 4.5 m car.
        ObstacleSnapshot parked = ObstacleSnapshot.Create(
            new Vec3(0f, 0f, 14f + 2f), new Vec3(0f, 0f, 1f), 2.25f, 1.25f, 1.5f, Vec3.Zero);
        ObstacleSnapshot[] obstacles = { parked };
        TrafficTickInput input = TrafficTickInput.Create();
        input.Obstacles = obstacles;
        input.ObstacleCount = 1;

        int grants = 0;
        int denials = 0;
        for (int tick = 0; tick < 240; tick++) {
            TrafficTickOutput output = Step(world, tick, ref input);
            grants += output.Stats.JunctionGrants;
            denials += output.Stats.JunctionDenials;
        }
        (_, float blockedSpeed, float blockedFront) = LeadState(world, car);
        int blockedLane = MaxLaneReached(world, car);
        Check("exit-blocked-no-entry", blockedLane == 0 && blockedFront <= 120.5f,
            $"lane={blockedLane} frontS={blockedFront:F2} v={blockedSpeed:F3}");
        Check("exit-blocked-denied", grants == 0 && denials > 0, $"grants={grants} denials={denials}");

        input.ObstacleCount = 0;
        int grantsAfter = 0;
        int maxLane = 0;
        for (int tick = 240; tick < 600; tick++) {
            grantsAfter += Step(world, tick, ref input).Stats.JunctionGrants;
            int lane = MaxLaneReached(world, car);
            if (lane > maxLane) {
                maxLane = lane;
            }
        }
        Check("exit-cleared-enters", grantsAfter > 0 && maxLane >= 1, $"grants={grantsAfter} maxLane={maxLane}");
    }

    // ------------------------------------------------------------------ obstacles

    private static void TestSuddenObstacle() {
        Console.WriteLine("[sudden-obstacle]");
        TrafficWorld world = new(SyntheticGraphs.Straight(1200f), NewSettings());
        int car = SpawnAt(world, 0, 100f, 20f);
        TrafficTickInput input = TrafficTickInput.Create();
        for (int tick = 0; tick < 30; tick++) {
            Step(world, tick, ref input);
        }
        (_, _, float frontBefore) = LeadState(world, car);
        // Obstacle appears 8 m ahead of the bumper: inside the physical stopping distance at 20 m/s.
        float obstacleCentre = frontBefore + 8f + 2.25f;
        ObstacleSnapshot[] obstacles = {
            ObstacleSnapshot.Create(new Vec3(0f, 0f, obstacleCentre), new Vec3(0f, 0f, 1f), 2.25f, 1.25f, 1.5f,
                Vec3.Zero),
        };
        input.Obstacles = obstacles;
        input.ObstacleCount = 1;

        float previousFront = frontBefore;
        int backwards = 0;
        int corrections = 0;
        int violations = 0;
        float closest = float.PositiveInfinity;
        for (int tick = 30; tick < 200; tick++) {
            TrafficTickOutput output = Step(world, tick, ref input);
            corrections += output.Stats.SafetyCorrections;
            if (!TrySlotOf(world, car, out int slot)) {
                continue;
            }
            float front = world.Vehicles.FrontS[slot];
            if (front < previousFront - 1e-4f) {
                backwards++;
            }
            previousFront = front;
            float gap = obstacleCentre - 2.25f - front;
            if (gap < closest) {
                closest = gap;
            }
            violations += world.AuditOverlaps(out _);
        }
        (_, float speed, float front2) = LeadState(world, car);
        Check("no-backwards-clip", backwards == 0, $"backwardsTicks={backwards}");
        Check("hard-barrier", closest >= 1.9f, $"closestGap={closest:F3} minGap=2.0");
        // Stage F now measures the commit limit from the pre-commit front position (same reference as the
        // perception advance) and caps the residual speed at the displacement limit, so this emergency
        // stop needs no post-hoc safety clamp: 0 corrections is the correct (and stronger) outcome.
        Check("no-safety-correction-needed", corrections == 0,
            $"corrections={corrections} closestGap={closest:F3}");
        Check("stopped", speed < 0.2f, $"v={speed:F3} frontS={front2:F2}");
        Check("no-overlap", violations == 0, $"violations={violations}");

        input.ObstacleCount = 0;
        for (int tick = 200; tick < 400; tick++) {
            Step(world, tick, ref input);
        }
        (_, float resumedSpeed, _) = LeadState(world, car);
        Check("resumes-after-clear", resumedSpeed > 3f, $"v={resumedSpeed:F3}");
    }

    // ------------------------------------------------------------------ incidents / stale events

    private static void TestIncidentLatch() {
        Console.WriteLine("[incident-latch]");
        TrafficWorld world = new(SyntheticGraphs.Straight(2000f), NewSettings());
        int a = SpawnAt(world, 0, 100f, 10f);
        int b = SpawnAt(world, 0, 300f, 10f);
        int c = SpawnAt(world, 0, 500f, 10f);
        TrafficId incidentId = HandleOf(world, a);
        IncidentRequest[] incidents = { new() { Id = incidentId, ImpactSpeed = 12.5f } };
        TrafficTickInput input = TrafficTickInput.Create();
        input.Incidents = incidents;
        input.IncidentCount = 1;

        TrafficTickOutput firstOutput = Step(world, 0, ref input);
        int takeoverEvents = 0;
        for (int e = 0; e < firstOutput.EventCount; e++) {
            if (world.Events[e].Kind == TrafficEventKind.IncidentTakeover) {
                takeoverEvents++;
            }
        }
        if (!TrySlotOf(world, a, out int slotA)) {
            Check("incident-entity-present", false, "entity vanished");
            return;
        }
        float frozenFront = world.Vehicles.FrontS[slotA];
        int generations = 1;
        TrafficPoseFlags flags = world.Vehicles.Flags[slotA];

        int staleRequests = 0;
        for (int tick = 1; tick < 121; tick++) {
            TrafficTickOutput output = Step(world, tick, ref input);
            staleRequests += output.Stats.StaleRequests;
            for (int e = 0; e < output.EventCount; e++) {
                if (world.Events[e].Kind == TrafficEventKind.IncidentTakeover) {
                    takeoverEvents++;
                }
            }
            if (TrySlotOf(world, a, out slotA)) {
                generations = world.Vehicles.Generation[slotA];
            }
        }

        bool stillIncident = TrySlotOf(world, a, out slotA)
                             && world.Vehicles.State[slotA] == TrafficEntityState.Incident;
        float frozenAfter = stillIncident ? world.Vehicles.FrontS[slotA] : float.NaN;
        float frozenSpeed = stillIncident ? world.Vehicles.Speed[slotA] : float.NaN;
        Check("latched-incident", stillIncident, $"state={(stillIncident ? "Incident" : "changed")} gen={generations}");
        Check("takeover-flag", (flags & TrafficPoseFlags.CollisionTakeover) != 0, $"flags={flags}");
        Check("pose-frozen", MathF.Abs(frozenAfter - frozenFront) < 1e-4f && frozenSpeed == 0f,
            $"frontS {frozenFront:F3} -> {frozenAfter:F3} speed={frozenSpeed:F3}");
        Check("single-event", takeoverEvents == 1 && staleRequests == 0,
            $"takeoverEvents={takeoverEvents} duplicateStale={staleRequests}");
        Check("frozen-pose-has-flag", world.TryGetPose(incidentId, out PoseSnapshot pose)
                                     && (pose.Flags & TrafficPoseFlags.CollisionTakeover) != 0, $"poseSpeed={pose.Speed:F3}");

        (_, float bSpeed, _) = LeadState(world, b);
        (_, float cSpeed, _) = LeadState(world, c);
        Check("others-continue", bSpeed > 5f && cSpeed > 5f, $"vB={bSpeed:F2} vC={cSpeed:F2}");

        Check("despawn-incident", world.RequestDespawn(incidentId), "RequestDespawn accepted");
        Step(world, 121, ref input);
        Check("retired-removed", world.VehicleCount == 2, $"count={world.VehicleCount}");
        Check("stale-resolve", !world.TryGetId(a, out _), "old serial no longer resolves");
    }

    private static void TestIncidentRejoin() {
        Console.WriteLine("[incident-rejoin]");
        TrafficWorld world = new(SyntheticGraphs.Straight(2000f), NewSettings());
        int wreck = SpawnAt(world, 0, 100f, 10f);
        int other = SpawnAt(world, 0, 400f, 10f);
        TrafficId wreckId = HandleOf(world, wreck);
        TrafficTickInput input = TrafficTickInput.Create();
        input.Incidents = new[] { new IncidentRequest { Id = wreckId, ImpactSpeed = 12f } };
        input.IncidentCount = 1;
        Step(world, 0, ref input);
        input.IncidentCount = 0;

        bool latched = TrySlotOf(world, wreck, out int slot)
                       && world.Vehicles.State[slot] == TrafficEntityState.Incident;
        Check("rejoin-setup-latched", latched, $"state={(latched ? "Incident" : "unexpected")}");
        if (!latched) {
            return;
        }

        // Rejoining an entity that is not incident must be rejected as stale, not silently applied.
        TrafficTickInput staleInput = TrafficTickInput.Create();
        staleInput.Rejoins = new[] { new RejoinRequest { Id = HandleOf(world, other), LaneId = 0, S = 120f } };
        staleInput.RejoinCount = 1;
        TrafficTickOutput staleOutput = Step(world, 1, ref staleInput);
        Check("rejoin-rejects-active-entity", staleOutput.Stats.StaleRequests == 1,
            $"staleRequests={staleOutput.Stats.StaleRequests}");

        // The real rejoin: put the wreck back on lane 0, 50 m ahead of where it was frozen.
        TrafficTickInput rejoinInput = TrafficTickInput.Create();
        rejoinInput.Rejoins = new[] { new RejoinRequest { Id = wreckId, LaneId = 0, S = 150f, Speed = 0f } };
        rejoinInput.RejoinCount = 1;
        TrafficTickOutput rejoinOutput = Step(world, 2, ref rejoinInput);
        int rejoinEvents = 0;
        for (int e = 0; e < rejoinOutput.EventCount; e++) {
            if (world.Events[e].Kind == TrafficEventKind.Rejoined && world.Events[e].Id.Equals(wreckId)) {
                rejoinEvents++;
            }
        }
        bool active = TrySlotOf(world, wreck, out slot)
                      && world.Vehicles.State[slot] == TrafficEntityState.Active;
        TrafficPoseFlags flags = active ? world.Vehicles.Flags[slot] : TrafficPoseFlags.None;
        float speed = active ? world.Vehicles.Speed[slot] : float.NaN;
        bool poseAtLane = world.TryGetPose(wreckId, out PoseSnapshot pose) && MathF.Abs(pose.Position.z - 150f) < 0.01f;
        Check("rejoin-single-event", rejoinEvents == 1, $"rejoinEvents={rejoinEvents}");
        Check("rejoin-active", active, $"state={(active ? "Active" : "incident/missing")}");
        Check("rejoin-clears-takeover-flag", active && (flags & TrafficPoseFlags.CollisionTakeover) == 0,
            $"flags={flags}");
        Check("rejoin-pose-on-lane", poseAtLane, $"pose={(poseAtLane ? "z=150" : "off")} speed={speed:F2}");
        Check("rejoin-starts-from-rest", active && MathF.Abs(speed) < 0.2f, $"speed={speed:F3}");

        // Once rejoined the car accelerates like any other vehicle instead of staying frozen.
        TrafficTickInput steady = TrafficTickInput.Create();
        for (int tick = 3; tick < 63; tick++) {
            Step(world, tick, ref steady);
        }
        bool accelerating = TrySlotOf(world, wreck, out slot) && world.Vehicles.Speed[slot] > 1f;
        float resumedSpeed = TrySlotOf(world, wreck, out slot) ? world.Vehicles.Speed[slot] : float.NaN;
        Check("rejoin-resumes-driving", accelerating, $"v={resumedSpeed:F3} (>1)");

        // Re-rejoining an active entity is a no-op stale request (idempotence guard).
        TrafficTickInput secondRejoin = TrafficTickInput.Create();
        secondRejoin.Rejoins = new[] { new RejoinRequest { Id = wreckId, LaneId = 0, S = 160f } };
        secondRejoin.RejoinCount = 1;
        TrafficTickOutput secondOutput = Step(world, 63, ref secondRejoin);
        Check("rejoin-rejects-second-time", secondOutput.Stats.StaleRequests == 1,
            $"staleRequests={secondOutput.Stats.StaleRequests}");

        Check("rejoin-then-despawn", world.RequestDespawn(wreckId), "RequestDespawn accepted after rejoin");
        TrafficTickInput final = TrafficTickInput.Create();
        Step(world, 64, ref final);
        Check("rejoin-despawn-removes", world.TryGetId(wreck, out _) == false && world.VehicleCount == 1,
            $"count={world.VehicleCount}");
    }

    // ------------------------------------------------------------------ phase 2.1 boundaries

    /// <summary>Fork fixture: lane 0 and lane 2 both feed lane 1 (two possible predecessors for a straddle).</summary>
    private static ITrafficGraphSource ForkSource() {
        var builder = new SyntheticGraphBuilder();
        int left = builder.AddStraightLane(Vec3.Zero, new Vec3(0f, 0f, 1f), 10f);
        int merge = builder.AddStraightLane(new Vec3(4f, 0f, 0f), new Vec3(0f, 0f, 1f), 10f);
        int right = builder.AddStraightLane(new Vec3(8f, 0f, 0f), new Vec3(0f, 0f, 1f), 10f);
        builder.AddSuccessor(left, merge);
        builder.AddSuccessor(right, merge);
        return builder.Build();
    }

    private static void TestLaneOccupancyHintsAndWindows() {
        Console.WriteLine("[lane-occupancy-hints-windows]");
        TrafficSimSettings settings = NewSettings();
        LaneTable forkLanes = LaneTable.Build(ForkSource());
        const int leftLane = 0;
        const int mergeLane = 1;
        const int rightLane = 2;

        // A body whose front is in the merge lane extends back into a predecessor. The committed hint (2)
        // must win over the lowest-id predecessor (0), or the wrong lane gets painted and a real follower
        // there is invisible to the safety commit.
        var hinted = new LaneOccupancy(forkLanes, settings);
        hinted.BeginBuild();
        hinted.CountVehicleSpan(mergeLane, 3f, 10f, rightLane);
        hinted.AllocateLanes(0);
        hinted.EmitVehicleSpan(mergeLane, 3f, 10f, 0f, 7, rightLane);
        hinted.EndBuild();
        Check("span-hint-paints-hinted-predecessor",
            hinted.LaneEntryCount(rightLane) == 1 && hinted.LaneEntryCount(leftLane) == 0,
            $"left={hinted.LaneEntryCount(leftLane)} right={hinted.LaneEntryCount(rightLane)}");

        var unhinted = new LaneOccupancy(forkLanes, settings);
        unhinted.BeginBuild();
        unhinted.CountVehicleSpan(mergeLane, 3f, 10f);
        unhinted.AllocateLanes(0);
        unhinted.EmitVehicleSpan(mergeLane, 3f, 10f, 0f, 7);
        unhinted.EndBuild();
        Check("span-no-hint-falls-back-to-lowest-predecessor",
            unhinted.LaneEntryCount(leftLane) == 1 && unhinted.LaneEntryCount(rightLane) == 0,
            $"left={unhinted.LaneEntryCount(leftLane)} right={unhinted.LaneEntryCount(rightLane)}");

        // FindLeader must not truncate at 40 m: a long body whose front is 60 m ahead is still a leader.
        var far = new LaneOccupancy(LaneTable.Build(SyntheticGraphs.Straight(400f)), settings);
        far.BeginBuild();
        far.CountInterval(0, 60f, 55f);
        far.AllocateLanes(1);
        far.EmitInterval(0, 60f, 55f, 0f, OccupancyKind.Vehicle, 11);
        far.EndBuild();
        bool found = far.FindLeader(0, 0f, -1, 12, 100f, out float tailDistance, out _, out _, out _, out _);
        Check("leader-not-truncated-at-40m", found && MathF.Abs(tailDistance - 55f) < 0.01f,
            $"found={found} tailDistance={tailDistance:F2}");

        // SpanBlocked early exit must allow for the longest entry: [5.2,8] overlaps a span ending at 6 even
        // though its front (8) is past the old `front + padding` bound.
        var span = new LaneOccupancy(LaneTable.Build(SyntheticGraphs.Straight(400f)), settings);
        span.BeginBuild();
        span.CountInterval(0, 8f, 5.2f);
        span.AllocateLanes(1);
        span.EmitInterval(0, 8f, 5.2f, 0f, OccupancyKind.Obstacle, 3);
        span.EndBuild();
        Check("span-blocked-long-entry-detected", span.SpanBlocked(0, 0f, 6f, 0f),
            "entry [5.2,8] must block the span ending at 6");
    }

    private static void TestVehicleStoreSwapMapConsistency() {
        Console.WriteLine("[vehicle-store-swap-map]");
        TrafficSimSettings settings = NewSettings();
        var store = new VehicleStore(8);
        for (int i = 0; i < 4; i++) {
            SpawnRequest request = SpawnRequest.Create(0, 50f + i * 10f, 0f);
            request.Length = 3f;
            request.Width = 1.8f;
            Check($"spawn-{i}", store.Spawn(request, settings, 1) >= 0, "spawn accepted");
        }

        // Enough removes to push the tombstone count over the rebuild threshold on the last one; the old
        // order called MapRemove before shrinking and RebuildMap re-inserted the removed id.
        store.RemoveAt(1);
        store.RemoveAt(2);
        store.RemoveAt(0);
        Check("count-after-removals", store.Count == 1, $"count={store.Count}");
        Check("removed-id-not-reinserted", !store.TryFindSerial(0, out _),
            "serial 0 must stay deleted across RebuildMap");
        int movedSlot = -1;
        bool movedFound = store.TryFindSerial(3, out TrafficId moved) && store.TryFind(moved, out movedSlot);
        Check("moved-id-remapped", movedFound && movedSlot == 0 && store.Id[0] == 3,
            $"found={movedFound} slot={movedSlot} id0={store.Id[0]}");
    }

    private static void TestSpawnSameTickAndStaticStats() {
        Console.WriteLine("[spawn-same-tick-static-stats]");
        TrafficSimSettings settings = NewSettings();
        TrafficWorld world = new(SyntheticGraphs.Straight(400f), settings);
        SpawnRequest first = SpawnRequest.Create(0, 100f, 0f);
        first.Length = 4.5f;
        first.Width = 1.8f;
        int firstSerial = world.Spawn(first);
        SpawnRequest second = SpawnRequest.Create(0, 103f, 0f);
        second.Length = 4.5f;
        second.Width = 1.8f;
        int secondSerial = world.Spawn(second);
        Check("first-same-tick-spawn", firstSerial >= 0, $"serial={firstSerial}");
        Check("second-same-tick-spawn-rejected", secondSerial == -3,
            $"serial={secondSerial} (expected -3 overlap, the occupancy snapshot is one tick old)");

        // StaticVehicles used to go negative when sink recycling removed integrated cars after the commit.
        TrafficWorld stats = new(SyntheticGraphs.Straight(120f), settings);
        SpawnAt(stats, 0, 100f, 10f);
        TrafficTickInput input = TrafficTickInput.Create();
        int minStatic = int.MaxValue;
        for (int tick = 0; tick < 180; tick++) {
            Step(stats, tick, ref input);
            int value = stats.LastStats.StaticVehicles;
            if (value < minStatic) {
                minStatic = value;
            }
            stats.AuditOverlaps(out _);
        }
        Check("static-vehicles-non-negative", minStatic >= 0, $"minStatic={minStatic}");
    }

    private static ITrafficGraphSource ForkFleetSource(int approaches) {
        var builder = new SyntheticGraphBuilder();
        for (int i = 0; i < approaches; i++) {
            int approach = builder.AddStraightLane(new Vec3(i * 30f, 0f, 0f), new Vec3(0f, 0f, 1f), 80f);
            int left = builder.AddStraightLane(new Vec3(i * 30f - 6f, 0f, 80f), new Vec3(0f, 0f, 1f), 80f);
            int right = builder.AddStraightLane(new Vec3(i * 30f + 6f, 0f, 80f), new Vec3(0f, 0f, 1f), 80f);
            builder.AddSuccessor(approach, left);
            builder.AddSuccessor(approach, right);
        }
        return builder.Build();
    }

    private static List<int> IntentPattern(TrafficWorld world) {
        var pattern = new List<int>();
        for (int slot = 0; slot < world.VehicleCount; slot++) {
            pattern.Add(world.Vehicles.FrontLane[slot] * 1000 + world.Vehicles.IntentSuccessor[slot]);
        }
        pattern.Sort();
        return pattern;
    }

    /// <summary>
    /// Route intents must come from the per-entity TrafficRng: both branches of a fork are used, and two
    /// worlds with the same seed make identical choices (independent of slot order / worker count).
    /// </summary>
    private static void TestIntentRngDeterministic() {
        Console.WriteLine("[intent-rng]");
        const int approaches = 24;
        TrafficSimSettings settings = NewSettings();
        settings.MaxVehicles = 128;
        TrafficWorld worldA = new(ForkFleetSource(approaches), settings);
        TrafficWorld worldB = new(ForkFleetSource(approaches), settings);
        for (int i = 0; i < approaches; i++) {
            int lane = i * 3;
            for (int w = 0; w < 2; w++) {
                TrafficWorld world = w == 0 ? worldA : worldB;
                SpawnRequest request = SpawnRequest.Create(lane, 40f, 0f);
                request.Length = 4.5f;
                request.Width = 1.8f;
                Check($"spawn-{i}-{w}", world.Spawn(request) >= 0, "fleet spawn accepted");
            }
        }

        TrafficTickInput input = TrafficTickInput.Create();
        Step(worldA, 0, ref input);
        Step(worldB, 0, ref input);
        int leftChoices = 0;
        int rightChoices = 0;
        int other = 0;
        for (int slot = 0; slot < worldA.VehicleCount; slot++) {
            int intent = worldA.Vehicles.IntentSuccessor[slot];
            int lane = worldA.Vehicles.FrontLane[slot];
            if (intent == lane + 1) {
                leftChoices++;
            } else if (intent == lane + 2) {
                rightChoices++;
            } else {
                other++;
            }
        }
        Check("intent-both-branches-used", leftChoices > 0 && rightChoices > 0,
            $"left={leftChoices} right={rightChoices} other={other}");
        Check("intent-all-cars-routed", other == 0 && leftChoices + rightChoices == approaches,
            $"routed={leftChoices + rightChoices}/{approaches} other={other}");
        List<int> patternA = IntentPattern(worldA);
        List<int> patternB = IntentPattern(worldB);
        bool identical = patternA.Count == patternB.Count;
        for (int i = 0; identical && i < patternA.Count; i++) {
            identical = patternA[i] == patternB[i];
        }
        Check("intent-seed-deterministic", identical,
            $"hashA={worldA.ComputeStateHash():X} hashB={worldB.ComputeStateHash():X}");
    }

    private static void TestStaleEventAfterSwapRemove() {
        Console.WriteLine("[stale-event-swap-remove]");
        TrafficWorld world = new(SyntheticGraphs.Straight(2000f), NewSettings());
        int a = SpawnAt(world, 0, 100f, 10f);
        int b = SpawnAt(world, 0, 400f, 12f);
        int c = SpawnAt(world, 0, 700f, 14f);
        TrafficTickInput input = TrafficTickInput.Create();
        Step(world, 0, ref input);

        TrafficId oldA = HandleOf(world, a);
        int oldGeneration = oldA.Generation;
        world.RequestDespawn(oldA);
        TrafficTickOutput retireOutput = Step(world, 1, ref input);
        bool retireEvent = false;
        for (int e = 0; e < retireOutput.EventCount; e++) {
            if (world.Events[e].Kind == TrafficEventKind.Retired
                && world.Events[e].Id.Id == oldA.Id && world.Events[e].Id.Generation == oldA.Generation) {
                retireEvent = true;
            }
        }
        // New entity likely reuses the freed slot; its generation must differ.
        int d = SpawnAt(world, 0, 100f, 10f);
        TrafficId newD = HandleOf(world, d);
        Check("retired-event-matches", retireEvent, "Retired event carried the exact old id+generation");
        Check("generation-bumped", newD.Generation != oldGeneration,
            $"oldGen={oldGeneration} newGen={newD.Generation} slotReuse={(newD.Generation != oldGeneration ? "yes" : "unknown")}");

        // Stale incident request for the retired handle must not touch the replacement entity.
        IncidentRequest[] stale = { new() { Id = oldA, ImpactSpeed = 30f } };
        input.Incidents = stale;
        input.IncidentCount = 1;
        TrafficTickOutput staleOutput = Step(world, 2, ref input);
        int takeoverEvents = 0;
        for (int e = 0; e < staleOutput.EventCount; e++) {
            if (world.Events[e].Kind == TrafficEventKind.IncidentTakeover) {
                takeoverEvents++;
            }
        }
        bool dActive = TrySlotOf(world, d, out int slotD) && world.Vehicles.State[slotD] == TrafficEntityState.Active;
        Check("stale-dropped", staleOutput.Stats.StaleRequests > 0 && takeoverEvents == 0,
            $"stale={staleOutput.Stats.StaleRequests} takeoverEvents={takeoverEvents}");
        Check("new-entity-unaffected", dActive, "replacement entity stayed Active");

        // Live neighbours must have survived the swap-remove intact and keep moving.
        (_, float bSpeed, _) = LeadState(world, b);
        (_, float cSpeed, _) = LeadState(world, c);
        Check("neighbours-intact", bSpeed > 5f && cSpeed > 5f, $"vB={bSpeed:F2} vC={cSpeed:F2}");
    }

    // ------------------------------------------------------------------ rejoin validation (Task 0.1)

    private static bool StillIncident(TrafficWorld world, int serialId) {
        return TrySlotOf(world, serialId, out int slot) && world.Vehicles.State[slot] == TrafficEntityState.Incident;
    }

    /// <summary>
    /// Core-side rejoin validation: NaN/Infinity, junction-interior lanes and positions that overlap (or
    /// leave less than minGap to) an Active body must be rejected without changing the entity from
    /// Incident. Previously the core accepted any finite lane/S and the wreck could pop into the middle of
    /// a junction or on top of a car.
    /// </summary>
    private static void TestRejoinValidation() {
        Console.WriteLine("[rejoin-validation]");
        TrafficSimSettings settings = NewSettings();
        settings.MaxVehicles = 32;

        TrafficWorld world = new(SyntheticGraphs.Straight(2000f), settings);
        int wreck = SpawnAt(world, 0, 100f, 8f);
        int other = SpawnAt(world, 0, 400f, 0f);
        TrafficId wreckId = HandleOf(world, wreck);
        TrafficTickInput latch = TrafficTickInput.Create();
        latch.Incidents = new[] { new IncidentRequest { Id = wreckId, ImpactSpeed = 9f } };
        latch.IncidentCount = 1;
        Step(world, 0, ref latch);
        Check("rejoin-validation setup", StillIncident(world, wreck), $"state of wreck#{wreck}");

        int rejections = 0;
        void ExpectReject(string name, RejoinRequest request) {
            TrafficTickInput input = TrafficTickInput.Create();
            input.Rejoins = new[] { request };
            input.RejoinCount = 1;
            TrafficTickOutput output = Step(world, 1, ref input);
            bool rejoined = false;
            for (int e = 0; e < output.EventCount; e++) {
                if (world.Events[e].Kind == TrafficEventKind.Rejoined) {
                    rejoined = true;
                }
            }
            bool rejected = output.Stats.StaleRequests > 0 && !rejoined && StillIncident(world, wreck);
            if (rejected) {
                rejections++;
            }
            Check(name, rejected,
                $"stale={output.Stats.StaleRequests} rejoined={rejoined} incident={StillIncident(world, wreck)}");
        }

        ExpectReject("rejoin-rejects-NaN-S", new RejoinRequest { Id = wreckId, LaneId = 0, S = float.NaN });
        ExpectReject("rejoin-rejects-infinite-speed",
            new RejoinRequest { Id = wreckId, LaneId = 0, S = 150f, Speed = float.PositiveInfinity });
        ExpectReject("rejoin-rejects-overlap",
            new RejoinRequest { Id = wreckId, LaneId = 0, S = 400f, Speed = 0f });
        ExpectReject("rejoin-rejects-too-small-gap",
            new RejoinRequest { Id = wreckId, LaneId = 0, S = 399f, Speed = 0f });

        // A clean position still works (the validation must not block the normal path).
        TrafficTickInput valid = TrafficTickInput.Create();
        valid.Rejoins = new[] { new RejoinRequest { Id = wreckId, LaneId = 0, S = 150f, Speed = 0f } };
        valid.RejoinCount = 1;
        TrafficTickOutput validOutput = Step(world, 2, ref valid);
        int rejoinedEvents = 0;
        for (int e = 0; e < validOutput.EventCount; e++) {
            if (world.Events[e].Kind == TrafficEventKind.Rejoined) {
                rejoinedEvents++;
            }
        }
        Check("rejoin-accepts-clear-position", rejoinedEvents == 1 && !StillIncident(world, wreck),
            $"events={rejoinedEvents} rejected={rejections} incident={StillIncident(world, wreck)}");
        _ = other;

        // Junction-interior lanes: a connector lane is never a valid rejoin target.
        TrafficWorld junctionWorld = new(SyntheticGraphs.CrossJunction(120f, 14f, 200f), settings);
        int wreck2 = SpawnAt(junctionWorld, 0, 80f, 6f);
        TrafficId wreck2Id = HandleOf(junctionWorld, wreck2);
        TrafficTickInput latch2 = TrafficTickInput.Create();
        latch2.Incidents = new[] { new IncidentRequest { Id = wreck2Id, ImpactSpeed = 8f } };
        latch2.IncidentCount = 1;
        Step(junctionWorld, 0, ref latch2);
        int interiorLane = junctionWorld.Lanes.LaneJunction[0] >= 0 ? 0 : 1;
        for (int lane = 0; lane < junctionWorld.Lanes.LaneCount; lane++) {
            if (junctionWorld.Lanes.LaneJunction[lane] >= 0) {
                interiorLane = lane;
                break;
            }
        }
        TrafficTickInput junctionRejoin = TrafficTickInput.Create();
        junctionRejoin.Rejoins = new[] {
            new RejoinRequest { Id = wreck2Id, LaneId = interiorLane, S = 5f, Speed = 0f },
        };
        junctionRejoin.RejoinCount = 1;
        TrafficTickOutput junctionOutput = Step(junctionWorld, 1, ref junctionRejoin);
        bool stillIncident2 = TrySlotOf(junctionWorld, wreck2, out int slot2)
                              && junctionWorld.Vehicles.State[slot2] == TrafficEntityState.Incident;
        Check("rejoin-rejects-junction-interior-lane",
            junctionOutput.Stats.StaleRequests > 0 && stillIncident2 && junctionWorld.Lanes.LaneJunction[interiorLane] >= 0,
            $"lane={interiorLane} junction={junctionWorld.Lanes.LaneJunction[interiorLane]} " +
            $"stale={junctionOutput.Stats.StaleRequests} incident={stillIncident2}");
    }

    /// <summary>
    /// BuildOccupancy must not paint a frozen ghost span for Incident bodies: after a takeover the physical
    /// wreck is somewhere else, so keeping its pre-collision lane pose blocked the lane forever. A follower
    /// behind the wreck must be able to drive past the old position.
    /// </summary>
    private static void TestIncidentGhostOccupancy() {
        Console.WriteLine("[incident-ghost-occupancy]");
        TrafficWorld world = new(SyntheticGraphs.Straight(2000f), NewSettings());
        int wreck = SpawnAt(world, 0, 100f, 10f);
        int follower = SpawnAt(world, 0, 60f, 8f);
        TrafficId wreckId = HandleOf(world, wreck);
        TrafficTickInput input = TrafficTickInput.Create();
        input.Incidents = new[] { new IncidentRequest { Id = wreckId, ImpactSpeed = 12f } };
        input.IncidentCount = 1;
        Step(world, 0, ref input);
        input.IncidentCount = 0;

        float maxFront = 0f;
        for (int tick = 1; tick < 300; tick++) {
            Step(world, tick, ref input);
            if (TrySlotOf(world, follower, out int slot)) {
                maxFront = MathF.Max(maxFront, world.Vehicles.FrontS[slot]);
            }
        }
        (_, float followerSpeed, float followerFront) = LeadState(world, follower);
        Check("ghost-span-not-blocking", followerFront > 120f,
            $"followerFront={followerFront:F2} maxFront={maxFront:F2} wreckFrozenSpan=95.5..104.5");
        Check("ghost-span-follower-keeps-moving", followerSpeed > 5f, $"v={followerSpeed:F2}");
        Check("ghost-span-wreck-still-incident", StillIncident(world, wreck), $"wreck state");
        Check("ghost-span-audit-clean", world.AuditOverlaps(out _) == 0,
            $"audit after the follower passed the frozen position");

        // The audit must ignore an Incident body's frozen pre-collision span too. Two overlapping bodies,
        // one latched: the old Active|Incident audit reported the wreck's frozen footprint as an overlap.
        TrafficWorld auditWorld = new(SyntheticGraphs.Straight(1000f), NewSettings());
        int survivor = SpawnAt(auditWorld, 0, 100f, 0f, 10f);
        int auditWreck = SpawnAt(auditWorld, 0, 98f, 0f, 10f);
        TrafficId auditWreckId = HandleOf(auditWorld, auditWreck);
        TrafficTickInput incidentInput = TrafficTickInput.Create();
        incidentInput.Incidents = new[] { new IncidentRequest { Id = auditWreckId, ImpactSpeed = 10f } };
        incidentInput.IncidentCount = 1;
        Step(auditWorld, 0, ref incidentInput);
        int auditViolations = auditWorld.AuditOverlaps(out _);
        Check("audit-ignores-incident-frozen-span",
            StillIncident(auditWorld, auditWreck) && auditViolations == 0,
            $"auditViolations={auditViolations} survivor={survivor} " +
            $"incident={StillIncident(auditWorld, auditWreck)} " +
            "(the wreck's frozen 93..103 span overlaps the survivor 95..105)");
    }

    /// <summary>
    /// Incident wrecks must be fed to the core as real-time obstacles (the Director used to submit only the
    /// player/trailer, so the frozen wreck was invisible and followers drove through it). The tests below
    /// cover the real geometry path: a following car brakes before the projected wreck, a side push clears
    /// the old position, a wreck's own projection cannot block its rejoin, other wrecks still can, and an
    /// overpass / in-junction wreck only affects the lane it really occupies.
    /// </summary>
    private static void TestIncidentWreckObstacleAndRejoin() {
        Console.WriteLine("[incident-wreck-obstacle]");

        // Reproduction baseline (the pre-fix Director behaviour): the latched wreck is invisible, so the
        // same follower drives straight through its position. The plan's field measurement was
        // s=158.42 m / 16.70 m/s after 6 s; the exact value here depends on the fixed 30 Hz fixture.
        TrafficWorld noObstacle = new(SyntheticGraphs.Straight(400f), NewSettings());
        int ghostWreck = SpawnAt(noObstacle, 0, 100f, 0f, 9f);
        int ghostFollower = SpawnAt(noObstacle, 0, 76f, 10f);
        TrafficTickInput ghostInput = TrafficTickInput.Create();
        ghostInput.Incidents = new[] { new IncidentRequest { Id = HandleOf(noObstacle, ghostWreck), ImpactSpeed = 12f } };
        ghostInput.IncidentCount = 1;
        for (int tick = 0; tick < 180; tick++) {
            Step(noObstacle, tick, ref ghostInput);
        }
        (_, float ghostSpeed, float ghostFront) = LeadState(noObstacle, ghostFollower);
        Check("wreck-obstacle-baseline-drives-through", ghostFront > 150f && ghostSpeed > 15f,
            $"no obstacle: frontS={ghostFront:F2} v={ghostSpeed:F2} after 6 s (reproduces the reported " +
            "158.42 m / 16.70 m/s drive-through)");

        // (a) Straight lane: wreck at s=100, follower from s=76 at 10 m/s. Without the obstacle the follower
        // covered 82 m in 6 s and was still at ~16.7 m/s; with the real wreck it must stop ~2 m behind it.
        TrafficWorld world = new(SyntheticGraphs.Straight(400f), NewSettings());
        int wreck = SpawnAt(world, 0, 100f, 0f, 9f);
        int follower = SpawnAt(world, 0, 76f, 10f);
        TrafficId wreckId = HandleOf(world, wreck);
        TrafficTickInput input = TrafficTickInput.Create();
        input.Incidents = new[] { new IncidentRequest { Id = wreckId, ImpactSpeed = 12f } };
        input.IncidentCount = 1;
        // Player and a coupled trailer are separate ownerless obstacles; keep them off-lane so they prove
        // the multi-source array works without changing this assertion.
        ObstacleSnapshot[] obstacles = {
            WreckObstacle(wreckId, new Vec3(0f, 0f, 100f), new Vec3(0f, 0f, 1f), 4.5f, 1.25f, 1.5f, Vec3.Zero),
            ObstacleSnapshot.Create(new Vec3(20f, 0f, 60f), new Vec3(0f, 0f, 1f), 6f, 1.3f, 1.6f, Vec3.Zero),
            ObstacleSnapshot.Create(new Vec3(24f, 0f, 60f), new Vec3(0f, 0f, 1f), 5f, 1.2f, 1.4f, Vec3.Zero),
        };
        input.Obstacles = obstacles;
        input.ObstacleCount = obstacles.Length;
        int blockTicks = 0;
        for (int tick = 0; tick < 180; tick++) {
            TrafficTickOutput output = Step(world, tick, ref input);
            if (output.Stats.ObstacleBlocks > 0) {
                blockTicks++;
            }
        }
        (_, float followerSpeed, float followerFront) = LeadState(world, follower);
        float gapToWreck = 95.5f - followerFront;
        Check("wreck-obstacle-follower-stops", followerSpeed < 0.2f,
            $"v={followerSpeed:F3} frontS={followerFront:F2} (no obstacle: ~158 m / 16.7 m/s after 6 s)");
        Check("wreck-obstacle-gap-kept", gapToWreck >= 1.5f && gapToWreck <= 3.0f,
            $"gapToWreck={gapToWreck:F2} m (minGap 2 m)");
        Check("wreck-obstacle-blocks-reported", blockTicks > 0, $"obstacleBlockTicks={blockTicks}");

        // Side push: the wreck's collision box leaves the lane; the follower drives through the old spot.
        obstacles[0] = WreckObstacle(wreckId, new Vec3(9f, 0f, 100f), new Vec3(0f, 0f, 1f), 4.5f, 1.25f, 1.5f,
            new Vec3(6f, 0f, 0f));
        for (int tick = 180; tick < 480; tick++) {
            Step(world, tick, ref input);
        }
        (_, float releasedSpeed, float releasedFront) = LeadState(world, follower);
        Check("wreck-obstacle-released-passes-old-spot", releasedFront > 105f && releasedSpeed > 3f,
            $"frontS={releasedFront:F2} v={releasedSpeed:F2} after the wreck was pushed aside");
        Check("wreck-obstacle-no-overlap", world.AuditOverlaps(out _) == 0, "post-run overlap audit");

        // (b) The wreck's own projection must not block its own rejoin; after the same tick the active
        // vehicle span must take over the occupancy (a duplicate spawn on the spot is rejected).
        TrafficWorld selfWorld = new(SyntheticGraphs.Straight(400f), NewSettings());
        int selfWreck = SpawnAt(selfWorld, 0, 100f, 0f);
        TrafficId selfId = HandleOf(selfWorld, selfWreck);
        ObstacleSnapshot[] selfObstacle = {
            WreckObstacle(selfId, new Vec3(0f, 0f, 100f), new Vec3(0f, 0f, 1f), 2.25f, 1.25f, 1.5f, Vec3.Zero),
        };
        TrafficTickInput selfInput = TrafficTickInput.Create();
        selfInput.Incidents = new[] { new IncidentRequest { Id = selfId, ImpactSpeed = 8f } };
        selfInput.IncidentCount = 1;
        selfInput.Obstacles = selfObstacle;
        selfInput.ObstacleCount = 1;
        Step(selfWorld, 0, ref selfInput);
        selfInput.Incidents = Array.Empty<IncidentRequest>();
        selfInput.IncidentCount = 0;
        selfInput.Rejoins = new[] { new RejoinRequest { Id = selfId, LaneId = 0, S = 100f, Speed = 0f } };
        selfInput.RejoinCount = 1;
        Step(selfWorld, 1, ref selfInput);
        bool selfRejoined = !StillIncident(selfWorld, selfWreck)
                            && TrySlotOf(selfWorld, selfWreck, out int selfSlot)
                            && selfWorld.Vehicles.State[selfSlot] == TrafficEntityState.Active;
        Check("rejoin-own-wreck-obstacle-ignored", selfRejoined,
            $"rejoined={selfRejoined} (the previous occupancy only contained its own projected wreck)");
        SpawnRequest duplicate = SpawnRequest.Create(0, 100f, 0f);
        duplicate.AllowVisible = true;
        int duplicateCode = selfWorld.Spawn(in duplicate);
        Check("rejoin-active-span-takes-over-occupancy", duplicateCode == -3,
            $"spawnCode={duplicateCode} (one effective occupancy: the Active vehicle, not wreck+vehicle)");

        // Recycling the rejoined car clears that occupancy again (the spot becomes spawnable).
        selfWorld.RequestDespawn(selfId);
        TrafficTickInput afterDespawn = TrafficTickInput.Create();
        Step(selfWorld, 2, ref afterDespawn);
        SpawnRequest afterCode = SpawnRequest.Create(0, 100f, 0f);
        afterCode.AllowVisible = true;
        int recycledCode = selfWorld.Spawn(in afterCode);
        Check("rejoin-recycled-occupancy-cleared", recycledCode >= 0,
            $"spawnCode={recycledCode} after the rejoined car was recycled");

        // (c) Another incident wreck's projection still rejects the rejoin (only the mover's own is ignored).
        TrafficWorld pairWorld = new(SyntheticGraphs.Straight(400f), NewSettings());
        int moverWreck = SpawnAt(pairWorld, 0, 60f, 0f);
        int blockerWreck = SpawnAt(pairWorld, 0, 140f, 0f);
        TrafficId moverId = HandleOf(pairWorld, moverWreck);
        TrafficId blockerId = HandleOf(pairWorld, blockerWreck);
        TrafficTickInput pairInput = TrafficTickInput.Create();
        pairInput.Incidents = new[] {
            new IncidentRequest { Id = moverId, ImpactSpeed = 8f },
            new IncidentRequest { Id = blockerId, ImpactSpeed = 8f },
        };
        pairInput.IncidentCount = 2;
        pairInput.Obstacles = new[] {
            WreckObstacle(moverId, new Vec3(0f, 0f, 60f), new Vec3(0f, 0f, 1f), 2.25f, 1.25f, 1.5f, Vec3.Zero),
            WreckObstacle(blockerId, new Vec3(0f, 0f, 140f), new Vec3(0f, 0f, 1f), 2.25f, 1.25f, 1.5f,
                Vec3.Zero),
        };
        pairInput.ObstacleCount = 2;
        Step(pairWorld, 0, ref pairInput);
        pairInput.Incidents = Array.Empty<IncidentRequest>();
        pairInput.IncidentCount = 0;
        pairInput.Rejoins = new[] { new RejoinRequest { Id = moverId, LaneId = 0, S = 140f, Speed = 0f } };
        pairInput.RejoinCount = 1;
        Step(pairWorld, 1, ref pairInput);
        Check("rejoin-other-wreck-obstacle-rejects", StillIncident(pairWorld, moverWreck),
            $"mover stayed Incident={StillIncident(pairWorld, moverWreck)} (target occupied by another wreck)");
        // Moving the target to free road must succeed with both projections still submitted.
        pairInput.Rejoins = new[] { new RejoinRequest { Id = moverId, LaneId = 0, S = 200f, Speed = 0f } };
        pairInput.RejoinCount = 1;
        Step(pairWorld, 2, ref pairInput);
        Check("rejoin-free-target-accepted", !StillIncident(pairWorld, moverWreck),
            $"mover rejoined at s=200 (other wreck projection no longer overlaps)");

        // (d) Overpass isolation: the deck wreck must not brake the road underneath.
        var builder = new SyntheticGraphBuilder();
        int groundLane = builder.AddStraightLane(new Vec3(0f, 0f, 0f), new Vec3(0f, 0f, 1f), 400f);
        int deckLane = builder.AddStraightLane(new Vec3(0f, 10f, 0f), new Vec3(0f, 0f, 1f), 400f);
        TrafficWorld deckWorld = new(builder.Build(), NewSettings());
        int deckWreck = SpawnAt(deckWorld, deckLane, 100f, 0f, 9f);
        int deckFollower = SpawnAt(deckWorld, deckLane, 76f, 10f);
        int groundCar = SpawnAt(deckWorld, groundLane, 76f, 10f);
        TrafficId deckWreckId = HandleOf(deckWorld, deckWreck);
        TrafficTickInput deckInput = TrafficTickInput.Create();
        deckInput.Incidents = new[] { new IncidentRequest { Id = deckWreckId, ImpactSpeed = 8f } };
        deckInput.IncidentCount = 1;
        deckInput.Obstacles = new[] {
            WreckObstacle(deckWreckId, new Vec3(0f, 10f, 100f), new Vec3(0f, 0f, 1f), 4.5f, 1.25f, 1.5f,
                Vec3.Zero),
        };
        deckInput.ObstacleCount = 1;
        for (int tick = 0; tick < 180; tick++) {
            Step(deckWorld, tick, ref deckInput);
        }
        (_, float deckSpeed, float deckFront) = LeadState(deckWorld, deckFollower);
        (_, float groundSpeed, float groundFront) = LeadState(deckWorld, groundCar);
        Check("wreck-overpass-deck-brakes", deckSpeed < 0.2f && deckFront < 96f,
            $"deck v={deckSpeed:F2} frontS={deckFront:F2}");
        Check("wreck-overpass-ground-unaffected", groundSpeed > 8f && groundFront > 105f,
            $"ground v={groundSpeed:F2} frontS={groundFront:F2} (must pass under the deck wreck)");

        // (e) A wreck inside a junction connector blocks every grant until it is removed.
        TrafficSimSettings junctionSettings = NewSettings();
        junctionSettings.MaxVehicles = 32;
        TrafficWorld junctionWorld = new(SyntheticGraphs.CrossJunction(120f, 14f, 200f), junctionSettings);
        int junctionWreck = SpawnAt(junctionWorld, 1, 7f, 0f, 6f);
        int approacher = SpawnAt(junctionWorld, 0, 100f, 0f);
        TrafficId junctionWreckId = HandleOf(junctionWorld, junctionWreck);
        TrafficTickInput junctionInput = TrafficTickInput.Create();
        junctionInput.Incidents = new[] { new IncidentRequest { Id = junctionWreckId, ImpactSpeed = 8f } };
        junctionInput.IncidentCount = 1;
        junctionInput.Obstacles = new[] {
            WreckObstacle(junctionWreckId, new Vec3(0f, 0f, 7f), new Vec3(0f, 0f, 1f), 3f, 1.25f, 1.5f,
                Vec3.Zero),
        };
        junctionInput.ObstacleCount = 1;
        int blockedGrants = 0;
        int unknownDenials = 0;
        for (int tick = 0; tick < 180; tick++) {
            TrafficTickOutput output = Step(junctionWorld, tick, ref junctionInput);
            blockedGrants += output.Stats.JunctionGrants;
            unknownDenials += output.Stats.JunctionUnknownOccupantDenials;
        }
        (_, float approachSpeed, float approachFront) = LeadState(junctionWorld, approacher);
        Check("wreck-in-junction-blocks-grant", blockedGrants == 0 && unknownDenials > 0,
            $"grants={blockedGrants} unknownOccupantDenials={unknownDenials}");
        Check("wreck-in-junction-holds-approach", approachSpeed < 3f && approachFront <= 120.5f,
            $"v={approachSpeed:F2} frontS={approachFront:F2} (front bumper stays outside the junction)");
        junctionInput.ObstacleCount = 0;
        int grantsAfterClear = 0;
        for (int tick = 180; tick < 480; tick++) {
            TrafficTickOutput output = Step(junctionWorld, tick, ref junctionInput);
            grantsAfterClear += output.Stats.JunctionGrants;
        }
        Check("wreck-in-junction-cleared-grants", grantsAfterClear > 0, $"grants={grantsAfterClear}");
        Check("wreck-in-junction-no-overlap", junctionWorld.AuditOverlaps(out _) == 0,
            "post-run overlap audit");
    }

    /// <summary>
    /// ReleaseCleared regression: a permit granted while the car is still on the approach lane must not be
    /// dropped on the next tick just because the body does not touch the junction yet. Before the fix the
    /// car re-requested and got re-granted every 2 ticks (brake/grant oscillation); now it holds one permit
    /// until it has entered and cleared.
    /// </summary>
    private static void TestJunctionPermitRetention() {
        Console.WriteLine("[junction-permit-retention]");
        TrafficSimSettings settings = NewSettings();
        settings.MaxVehicles = 32;
        TrafficWorld world = new(SyntheticGraphs.CrossJunction(120f, 14f, 200f), settings);
        int car = SpawnAt(world, 0, 70f, 12f);
        TrafficTickInput input = TrafficTickInput.Create();

        int grantTransitions = 0;
        int releasesWhileApproaching = 0;
        bool everHeld = false;
        bool wasHeld = false;
        bool entered = false;
        float firstHoldFrontS = float.NaN;
        int approachTicksHeld = 0;
        for (int tick = 0; tick < 600; tick++) {
            Step(world, tick, ref input);
            if (!TrySlotOf(world, car, out int slot) || world.Vehicles.State[slot] != TrafficEntityState.Active) {
                continue;
            }
            int lane = world.Vehicles.FrontLane[slot];
            float front = world.Vehicles.FrontS[slot];
            bool held = world.Vehicles.JunctionHeld[slot] >= 0;
            bool inJunction = lane > 0 && world.Lanes.LaneJunction[lane] >= 0;
            bool onApproach = !inJunction;
            if (held && !wasHeld) {
                if (!everHeld) {
                    firstHoldFrontS = front;
                } else if (!entered) {
                    grantTransitions++;   // re-grant while still approaching = the old 2-tick bug
                }
                everHeld = true;
            }
            if (!held && wasHeld && !entered && onApproach) {
                releasesWhileApproaching++;
            }
            if (held && onApproach) {
                approachTicksHeld++;
            }
            if (inJunction) {
                entered = true;
            }
            wasHeld = held;
        }
        Check("permit-kept-while-approaching", releasesWhileApproaching == 0 && approachTicksHeld > 0,
            $"releasesWhileApproaching={releasesWhileApproaching} heldTicksWhileApproaching={approachTicksHeld}");
        Check("permit-single-grant", grantTransitions == 0, $"extraGrantsWhileApproaching={grantTransitions}");
        Check("permit-granted-in-window", everHeld && firstHoldFrontS >= 89f && firstHoldFrontS <= 92f,
            $"firstHoldFrontS={firstHoldFrontS:F2} (lane end 120, request window 30 m)");
        Check("permit-enters-junction", entered, "car reached the connector lane");
    }

    /// <summary>
    /// ReleaseCleared compaction regression. Two parallel ports of one physical junction hold permits at
    /// the same time; when the first holder leaves, the surviving holder is moved to slot 0. The old loop
    /// copied the id/movement but not the signal port, so the survivor inherited the departed holder's
    /// port and a same-port follower was misclassified as a cross-port conflict and denied.
    /// Lane map (ParallelPortsJunction): 0/1/2 = approach A/connector A/exit A, 3/4/5 = the same for B.
    /// </summary>
    private static void TestJunctionHolderPortCompaction() {
        Console.WriteLine("[junction-holder-port-compaction]");
        TrafficSimSettings settings = NewSettings();
        settings.MaxVehicles = 32;
        TrafficWorld world = new(SyntheticGraphs.ParallelPortsJunction(120f, 14f, 200f), settings);
        int carA = SpawnAt(world, 0, 100f, 0f, 6f);
        int carB = SpawnAt(world, 3, 100f, 0f, 6f);
        TrafficTickInput input = TrafficTickInput.Create();
        JunctionSignal[] signals = {
            new() { JunctionId = 0, State = JunctionSignalState.Allow },
            new() { JunctionId = 1, State = JunctionSignalState.Allow },
        };
        input.Signals = signals;
        input.SignalCount = signals.Length;

        Step(world, 0, ref input);
        TrafficId idA = HandleOf(world, carA);
        TrafficId idB = HandleOf(world, carB);
        bool bothHeld = world.Arbiter.HolderCount(0) == 2
                        && world.Arbiter.HolderAt(0, 0).Equals(idA)
                        && world.Arbiter.HolderAt(0, 1).Equals(idB);
        Check("holder-port-two-concurrent-holders", bothHeld,
            $"holders={world.Arbiter.HolderCount(0)} first={world.Arbiter.HolderAt(0, 0).Id} " +
            $"second={world.Arbiter.HolderAt(0, 1).Id} (expected {idA.Id}, {idB.Id})");

        // Remove the holder in slot 0; the survivor must be compacted to slot 0 together with its port.
        world.RequestDespawn(idA);
        Step(world, 1, ref input);
        bool survivorMoved = world.Arbiter.HolderCount(0) == 1
                             && world.Arbiter.HolderAt(0, 0).Equals(idB);
        Check("holder-port-survivor-compacted", survivorMoved,
            $"holders={world.Arbiter.HolderCount(0)} slot0={world.Arbiter.HolderAt(0, 0).Id} " +
            $"expected={idB.Id}");

        // A same-port follower on B's approach must be granted while B still holds: the compacted holder
        // has to keep port 1, not the departed holder's port 0.
        int carC = SpawnAt(world, 3, 88f, 0f, 6f);
        TrafficTickOutput output = Step(world, 2, ref input);
        TrafficId idC = HandleOf(world, carC);
        bool followerGranted = world.Arbiter.HolderCount(0) == 2
                               && world.Arbiter.HolderAt(0, 0).Equals(idB)
                               && world.Arbiter.HolderAt(0, 1).Equals(idC);
        Check("holder-port-same-port-follower-not-denied",
            followerGranted && output.Stats.JunctionSameMovementConflictDenials == 0,
            $"holders={world.Arbiter.HolderCount(0)} slot0={world.Arbiter.HolderAt(0, 0).Id} " +
            $"slot1={world.Arbiter.HolderAt(0, 1).Id} grants={output.Stats.JunctionGrants} " +
            $"sameMovementDenials={output.Stats.JunctionSameMovementConflictDenials}");
    }

    /// <summary>
    /// SegmentDistanceXZ must stay finite and symmetric for parallel and degenerate segments. The old
    /// closed form divided by `denom` (~0 for parallel) and by `e` (0 for a point segment), which could
    /// turn the quotient into NaN and silently drop a conflict.
    /// </summary>
    private static void TestJunctionSegmentDistanceDegenerate() {
        Console.WriteLine("[junction-segment-distance-degenerate]");

        static (float d2, float yA, float yB, bool hit) Distance(
            Vec3 a0, Vec3 a1, Vec3 b0, Vec3 b1) {
            JunctionConflicts.SegmentDistanceXZ(a0, a1, b0, b1,
                out float d2, out float yA, out float yB, out bool hit);
            return (d2, yA, yB, hit);
        }

        // Parallel, 2 m apart and staggered: the true minimum distance is 2 m.
        var parallel = Distance(new Vec3(0f, 0f, 0f), new Vec3(10f, 0f, 0f),
            new Vec3(5f, 0f, 2f), new Vec3(15f, 0f, 2f));
        var parallelSwapped = Distance(new Vec3(5f, 0f, 2f), new Vec3(15f, 0f, 2f),
            new Vec3(0f, 0f, 0f), new Vec3(10f, 0f, 0f));
        Check("segment-parallel-finite-distance",
            float.IsFinite(parallel.d2) && !parallel.hit
            && MathF.Abs(MathF.Sqrt(parallel.d2) - 2f) < 1e-3f,
            $"distance={MathF.Sqrt(parallel.d2):F4} intersects={parallel.hit}");
        Check("segment-parallel-symmetric",
            MathF.Abs(parallel.d2 - parallelSwapped.d2) < 1e-3f
            && MathF.Abs(parallel.yA - parallelSwapped.yB) < 1e-4f
            && parallel.hit == parallelSwapped.hit,
            $"d2={parallel.d2:F4}/{parallelSwapped.d2:F4} yA/yB={parallel.yA:F3}/{parallel.yB:F3} " +
            $"swapped={parallelSwapped.yA:F3}/{parallelSwapped.yB:F3}");

        // Reversed parallel direction takes the other endpoint branch and must also stay symmetric.
        var reversed = Distance(new Vec3(0f, 0f, 0f), new Vec3(10f, 0f, 0f),
            new Vec3(10f, 0f, 2f), new Vec3(0f, 0f, 2f));
        var reversedSwapped = Distance(new Vec3(10f, 0f, 2f), new Vec3(0f, 0f, 2f),
            new Vec3(0f, 0f, 0f), new Vec3(10f, 0f, 0f));
        Check("segment-parallel-reversed-symmetric",
            float.IsFinite(reversed.d2)
            && MathF.Abs(reversed.d2 - reversedSwapped.d2) < 1e-3f
            && MathF.Abs(reversed.d2 - parallel.d2) < 1e-3f,
            $"d2={reversed.d2:F4}/{reversedSwapped.d2:F4} forward={parallel.d2:F4}");

        // Degenerate second segment (point): projection onto A, no 0/0.
        var pointSecond = Distance(new Vec3(0f, 0f, 0f), new Vec3(10f, 0f, 0f),
            new Vec3(5f, 0f, 2f), new Vec3(5f, 0f, 2f));
        var pointSecondSwapped = Distance(new Vec3(5f, 0f, 2f), new Vec3(5f, 0f, 2f),
            new Vec3(0f, 0f, 0f), new Vec3(10f, 0f, 0f));
        Check("segment-degenerate-second-finite",
            float.IsFinite(pointSecond.d2) && MathF.Abs(MathF.Sqrt(pointSecond.d2) - 2f) < 1e-3f
            && !pointSecond.hit,
            $"distance={MathF.Sqrt(pointSecond.d2):F4} intersects={pointSecond.hit}");
        Check("segment-degenerate-second-symmetric",
            MathF.Abs(pointSecond.d2 - pointSecondSwapped.d2) < 1e-3f,
            $"d2={pointSecond.d2:F4}/{pointSecondSwapped.d2:F4}");

        // Both segments are points.
        var bothPoints = Distance(new Vec3(0f, 0f, 0f), new Vec3(0f, 0f, 0f),
            new Vec3(3f, 0f, 4f), new Vec3(3f, 0f, 4f));
        Check("segment-both-points-finite",
            float.IsFinite(bothPoints.d2) && MathF.Abs(bothPoints.d2 - 25f) < 1e-3f && !bothPoints.hit,
            $"d2={bothPoints.d2:F4} (expected 25) intersects={bothPoints.hit}");

        // Proper crossing still reports an intersection.
        var crossing = Distance(new Vec3(-5f, 0f, 0f), new Vec3(5f, 0f, 0f),
            new Vec3(0f, 0f, -5f), new Vec3(0f, 0f, 5f));
        Check("segment-crossing-still-detected",
            crossing.hit && MathF.Abs(crossing.d2) < 1e-6f,
            $"d2={crossing.d2:F6} intersects={crossing.hit}");
    }

    /// <summary>
    /// Query stamp wraparound: reaching int.MaxValue must clear the visited table and restart at 1, never
    /// overflow into int.MinValue (after which the old `== int.MaxValue` guard could never fire again).
    /// </summary>
    private static void TestLaneSpatialIndexStampWrap() {
        Console.WriteLine("[lane-spatial-index-stamp-wrap]");
        var builder = new TrafficLaneGraphBuilder();
        LaneSample[] samples = {
            new(new Vec3(0f, 0f, 0f), new Vec3(0f, 0f, 1f), 0f),
            new(new Vec3(0f, 0f, 20f), new Vec3(0f, 0f, 1f), 20f),
            new(new Vec3(5f, 0f, 0f), new Vec3(0f, 0f, 1f), 0f),
            new(new Vec3(5f, 0f, 20f), new Vec3(0f, 0f, 1f), 20f),
        };
        builder.AddLane(LaneKind.Road, samples.AsSpan(0, 2), 3.5f, 20f);
        builder.AddLane(LaneKind.Road, samples.AsSpan(2, 2), 3.5f, 20f);
        TrafficLaneGraph graph = builder.Build();

        FieldInfo indexField = typeof(TrafficLaneGraph).GetField("_index",
            BindingFlags.NonPublic | BindingFlags.Instance)!;
        var index = (LaneSpatialIndex)indexField.GetValue(graph)!;
        FieldInfo stampField = typeof(LaneSpatialIndex).GetField("_stamp",
            BindingFlags.NonPublic | BindingFlags.Instance)!;
        stampField.SetValue(index, int.MaxValue - 1);

        int first = graph.FindNearestLane(new Vec3(0f, 0f, 10f), 100f);
        int afterFirst = (int)stampField.GetValue(index)!;
        int second = graph.FindNearestLane(new Vec3(0f, 0f, 10f), 100f);
        int afterSecond = (int)stampField.GetValue(index)!;
        Check("spatial-stamp-reaches-max", afterFirst == int.MaxValue && first >= 0,
            $"stamp={afterFirst} nearest={first}");
        Check("spatial-stamp-wraps-to-one", afterSecond == 1 && second >= 0,
            $"stamp={afterSecond} nearest={second} (must not be {int.MinValue})");
    }


    /// <summary>
    /// Direct regression for the Stage F obstacle query: an obstacle already behind the bumper must not
    /// mask a second obstacle further ahead (the old per-lane scalar stored min(tail) and the depth-0
    /// guard `obstacle > s` then ignored both). A long obstacle further ahead may itself have a smaller
    /// tail than the first one, so the query must return the minimum tail rather than the first match.
    /// </summary>
    private static void TestLaneOccupancyObstacleQuery() {
        Console.WriteLine("[lane-occupancy-obstacle-query]");
        LaneTable lanes = LaneTable.Build(SyntheticGraphs.Straight(300f));
        var occupancy = new LaneOccupancy(lanes, NewSettings());
        occupancy.BeginBuild();
        occupancy.CountInterval(0, 90f, 85f);     // passed obstacle (behind the bumper at s=100)
        occupancy.CountInterval(0, 200f, 195f);   // real obstacle ahead
        occupancy.AllocateLanes(2);
        occupancy.EmitInterval(0, 90f, 85f, 0f, OccupancyKind.Obstacle, 1);
        occupancy.EmitInterval(0, 200f, 195f, 0f, OccupancyKind.Obstacle, 2);
        occupancy.EndBuild();

        bool downstream = occupancy.TryFindNextObstacleTail(0, 100f, includeBeforeMinS: false, out float tail);
        Check("obstacle-query-skips-passed-obstacle", downstream && MathF.Abs(tail - 195f) < 0.01f,
            $"found={downstream} tail={tail:F2} (expected 195, upstream obstacle tail 85)");

        bool fromBehind = occupancy.TryFindNextObstacleTail(0, 80f, includeBeforeMinS: false, out float nearTail);
        Check("obstacle-query-nearest-first", fromBehind && MathF.Abs(nearTail - 85f) < 0.01f,
            $"found={fromBehind} tail={nearTail:F2} (expected 85)");

        bool past = occupancy.TryFindNextObstacleTail(0, 250f, includeBeforeMinS: false, out float none);
        Check("obstacle-query-none-past-end", !past && float.IsPositiveInfinity(none),
            $"found={past} tail={none}");

        // Two overlapping obstacles: the one with the farther front owns the smaller (nearer) tail, so the
        // old first-match scan returned 205 and let the candidate drive into the 150..220 span.
        occupancy.BeginBuild();
        occupancy.CountInterval(0, 210f, 205f);
        occupancy.CountInterval(0, 220f, 150f);
        occupancy.AllocateLanes(2);
        occupancy.EmitInterval(0, 210f, 205f, 0f, OccupancyKind.Obstacle, 3);
        occupancy.EmitInterval(0, 220f, 150f, 0f, OccupancyKind.Obstacle, 4);
        occupancy.EndBuild();
        bool overlap = occupancy.TryFindNextObstacleTail(0, 100f, includeBeforeMinS: false, out float overlapTail);
        Check("obstacle-query-min-tail-overlapping", overlap && MathF.Abs(overlapTail - 150f) < 0.01f,
            $"found={overlap} tail={overlapTail:F2} (expected the long obstacle tail 150, not 205)");

        // A straddling obstacle (front just past the probe) still clamps the advance to its tail.
        occupancy.BeginBuild();
        occupancy.CountInterval(0, 260f, 240f);
        occupancy.CountInterval(0, 300f, 120f);
        occupancy.AllocateLanes(2);
        occupancy.EmitInterval(0, 260f, 240f, 0f, OccupancyKind.Obstacle, 5);
        occupancy.EmitInterval(0, 300f, 120f, 0f, OccupancyKind.Obstacle, 6);
        occupancy.EndBuild();
        bool straddling = occupancy.TryFindNextObstacleTail(0, 250f, includeBeforeMinS: true, out float straddleTail);
        Check("obstacle-query-min-tail-include-before", straddling && MathF.Abs(straddleTail - 120f) < 0.01f,
            $"found={straddling} tail={straddleTail:F2} (expected 120)");

        // FollowerGap treats a front exactly at the follower tail as touching (gap 0), not as "no one".
        occupancy.BeginBuild();
        occupancy.CountInterval(0, 100f, 90f);
        occupancy.AllocateLanes(1);
        occupancy.EmitInterval(0, 100f, 90f, 0f, OccupancyKind.Vehicle, 9);
        occupancy.EndBuild();
        float touchedGap = occupancy.FollowerGap(0, 100f);
        Check("follower-gap-touching-is-zero", MathF.Abs(touchedGap) < 1e-4f,
            $"gap={touchedGap:F4} at tailS=100 with occupant front=100");
    }

    /// <summary>
    /// A merge lane with two feeding predecessors must check every one of them. The old spawn guard picked
    /// only the lowest-id predecessor, so a body waiting on the other predecessor was ignored and the new
    /// car could be placed on top of it.
    /// </summary>
    private static void TestSpawnChecksEveryPredecessor() {
        Console.WriteLine("[spawn-all-predecessors]");
        var builder = new SyntheticGraphBuilder();
        int predLow = builder.AddStraightLane(new Vec3(0f, 0f, 0f), new Vec3(0f, 0f, 1f), 100f);
        int predHigh = builder.AddStraightLane(new Vec3(4f, 0f, 0f), new Vec3(0f, 0f, 1f), 100f);
        int merge = builder.AddStraightLane(new Vec3(2f, 0f, 100f), new Vec3(0f, 0f, 1f), 200f);
        builder.AddSuccessor(predLow, merge);
        builder.AddSuccessor(predHigh, merge);
        TrafficWorld world = new(builder.Build(), NewSettings());
        Check("spawn-predecessors-merge-has-two",
            world.Lanes.PredCount[merge] == 2, $"predCount={world.Lanes.PredCount[merge]}");

        // Park a car at the very end of the *higher-id* predecessor, then try to place a body whose tail
        // still lies before the seam on the merge lane.
        int blocker = SpawnAt(world, predHigh, 95f, 0f, 8f);
        TrafficTickInput input = TrafficTickInput.Create();
        Step(world, 0, ref input);
        SpawnRequest request = SpawnRequest.Create(merge, 4f, 0f);
        request.Length = 8f;
        request.AllowVisible = true;
        int code = world.Spawn(in request);
        Check("spawn-checks-non-lowest-predecessor",
            code == -3,
            $"code={code} blocker={blocker} mergePreds={world.Lanes.PredCount[merge]} " +
            "(the old single-predecessor guard returned a valid id here)");
    }

    /// <summary>
    /// A red-light queue that has a vehicle across the junction must still be published as
    /// <see cref="TrafficPoseFlags.WaitingAtSignal"/>: the old reason precedence kept `Leader`, so the
    /// Director counted the red wait as a stuck jam and recycled the car.
    /// </summary>
    private static void TestWaitingAtSignalWithLeaderAcrossJunction() {
        Console.WriteLine("[waiting-at-signal-with-leader]");
        TrafficSimSettings settings = NewSettings();
        settings.MaxVehicles = 32;
        TrafficWorld world = new(SyntheticGraphs.CrossJunction(120f, 14f, 200f), settings);
        int leader = SpawnAt(world, 2, 5f, 0f, 6f);   // exit lane just past the crossing
        int follower = SpawnAt(world, 0, 117f, 0f, 6f); // front bumper exactly on the stop line
        TrafficTickInput input = TrafficTickInput.Create();
        JunctionSignal[] signals = { new() { JunctionId = 900, State = JunctionSignalState.Stop } };
        input.Signals = signals;
        input.SignalCount = 1;

        bool waitingFlag = false;
        bool foundLeader = false;
        for (int tick = 0; tick < 90; tick++) {
            Step(world, tick, ref input);
            if (TrySlotOf(world, follower, out int slot)) {
                foundLeader |= world.Vehicles.CandLeaderDist[slot] < float.PositiveInfinity;
                waitingFlag |= (world.Vehicles.CandReason[slot] == (byte)TrafficBlockReason.StopLine);
            }
        }
        bool poseFlag = world.TryGetPose(HandleOf(world, follower), out PoseSnapshot pose)
                        && (pose.Flags & TrafficPoseFlags.WaitingAtSignal) != 0;
        (_, float followerSpeed, float followerFront) = LeadState(world, follower);
        Check("waiting-signal-leader-visible", foundLeader,
            $"leader={leader} followerCandLeaderDist finite");
        Check("waiting-signal-stop-line-wins-over-leader", waitingFlag || poseFlag,
            $"stopLineReasonSeen={waitingFlag} poseWaitingFlag={poseFlag}");
        Check("waiting-signal-stopped-at-line", followerSpeed < 0.3f && followerFront <= 120.5f,
            $"v={followerSpeed:F3} frontS={followerFront:F2}");
    }

    /// <summary>
    /// Red-light queue protection: only the first car on the stop line used to carry
    /// <see cref="TrafficPoseFlags.WaitingAtSignal"/>; every follower reported `Leader`, so the Director
    /// recycled a perfectly waiting queue after <c>StuckDespawnSeconds</c> (20 s). The core must hand the
    /// wait down the blocked low-speed queue, across lane seams, for the whole red phase (46 s here), and
    /// clear it as soon as the light turns green. Non-signal queues (parked body / dead end) must never
    /// inherit the flag — they stay subject to the regular stuck recycle.
    /// </summary>
    private static void TestWaitingAtSignalQueuePropagation() {
        Console.WriteLine("[waiting-at-signal-queue]");
        TrafficSimSettings settings = NewSettings();
        settings.MaxVehicles = 32;
        settings.AutoRecycleSink = false;
        TrafficWorld world = new(SignalQueueSeamGraph(out int approachA, out int approachB, out int exitLane),
            settings);
        // Five cars: the queue packs from the stop line backwards across the A/B seam (lane B is the last
        // 30 m before the stop line, so the last body's tail stays on A while its front is already on B).
        int car1 = SpawnAt(world, approachB, 27f, 0f);
        int car2 = SpawnAt(world, approachB, 15f, 0f);
        int car3 = SpawnAt(world, approachA, 60f, 0f);
        int car4 = SpawnAt(world, approachA, 48f, 0f);
        int car5 = SpawnAt(world, approachA, 36f, 0f);
        int[] cars = { car1, car2, car3, car4, car5 };
        TrafficTickInput input = TrafficTickInput.Create();
        JunctionSignal[] signals = { new() { JunctionId = 900, State = JunctionSignalState.Stop } };
        input.Signals = signals;
        input.SignalCount = 1;

        // 46 s red at 30 Hz. Keep the phase red the whole time; the queue settles within ~10 s.
        for (int tick = 0; tick < 46 * 30; tick++) {
            Step(world, tick, ref input);
        }

        int waiting = 0;
        int stopped = 0;
        bool spansSeam = false;
        string seamDetail = "";
        for (int i = 0; i < cars.Length; i++) {
            if (!TrySlotOf(world, cars[i], out int slot)) {
                continue;
            }
            if (world.TryGetPose(HandleOf(world, cars[i]), out PoseSnapshot pose)
                && (pose.Flags & TrafficPoseFlags.WaitingAtSignal) != 0) {
                waiting++;
            }
            if (world.Vehicles.Speed[slot] < 0.2f) {
                stopped++;
            }
            seamDetail += $" [{i}]lane={world.Vehicles.FrontLane[slot]} s={world.Vehicles.FrontS[slot]:F2} " +
                          $"len={world.Vehicles.Length[slot]:F2} v={world.Vehicles.Speed[slot]:F2};";
            if (world.Vehicles.FrontLane[slot] == approachB
                && world.Vehicles.FrontS[slot] - world.Vehicles.Length[slot] < 0f) {
                spansSeam = true;
            }
        }
        Check("signal-queue-all-stopped", stopped == cars.Length, $"stopped={stopped}/{cars.Length}");
        Check("signal-queue-all-waiting", waiting == cars.Length,
            $"waiting={waiting}/{cars.Length} (only the stop-line leader used to be flagged)");
        Check("signal-queue-spans-seam", spansSeam,
            $"a queued body straddled the approach seam and still got the inherited flag;{seamDetail}");
        int sequentialWaiting = waiting;

        // Green: every car must resume and the inherited flag must be gone.
        signals[0] = new JunctionSignal { JunctionId = 900, State = JunctionSignalState.Allow };
        bool[] moved = new bool[cars.Length];
        bool[] flagCleared = new bool[cars.Length];
        int[] maxLane = new int[cars.Length];
        for (int tick = 46 * 30; tick < 46 * 30 + 900; tick++) {
            Step(world, tick, ref input);
            for (int i = 0; i < cars.Length; i++) {
                if (!TrySlotOf(world, cars[i], out int slot)) {
                    continue;
                }
                moved[i] |= world.Vehicles.Speed[slot] > 0.8f;
                maxLane[i] = Math.Max(maxLane[i], world.Vehicles.FrontLane[slot]);
                if (world.TryGetPose(HandleOf(world, cars[i]), out PoseSnapshot pose)
                    && (pose.Flags & TrafficPoseFlags.WaitingAtSignal) == 0) {
                    flagCleared[i] = true;
                }
            }
        }
        int resumed = 0;
        int cleared = 0;
        for (int i = 0; i < cars.Length; i++) {
            resumed += moved[i] ? 1 : 0;
            cleared += flagCleared[i] ? 1 : 0;
        }
        Check("signal-queue-green-resumes", resumed == cars.Length, $"resumed={resumed}/{cars.Length}");
        Check("signal-queue-green-clears-flag", cleared == cars.Length, $"cleared={cleared}/{cars.Length}");
        Check("signal-queue-green-passes-line", maxLane[0] >= 2 || maxLane[1] >= 2,
            $"maxLane=[{string.Join(",", maxLane)}] (2 = exit lane)");

        // Worker count must not change the published flag: the propagation runs after the parallel
        // decision stage and reads only this tick's committed state.
        TrafficSimSettings parallel = NewSettings();
        parallel.MaxVehicles = 32;
        parallel.AutoRecycleSink = false;
        parallel.Workers = 4;
        parallel.MinVehiclesForParallel = 0;
        TrafficWorld parallelWorld = new(SignalQueueSeamGraph(out _, out _, out _), parallel);
        int[] parallelCars = {
            SpawnAt(parallelWorld, approachB, 27f, 0f),
            SpawnAt(parallelWorld, approachB, 15f, 0f),
            SpawnAt(parallelWorld, approachA, 60f, 0f),
            SpawnAt(parallelWorld, approachA, 48f, 0f),
            SpawnAt(parallelWorld, approachA, 36f, 0f),
        };
        TrafficTickInput parallelInput = TrafficTickInput.Create();
        JunctionSignal[] parallelSignals = { new() { JunctionId = 900, State = JunctionSignalState.Stop } };
        parallelInput.Signals = parallelSignals;
        parallelInput.SignalCount = 1;
        for (int tick = 0; tick < 600; tick++) {
            Step(parallelWorld, tick, ref parallelInput);
        }
        int sequentialFlags = sequentialWaiting;
        int parallelFlags = CountWaitingFlags(parallelWorld, parallelCars);
        Check("signal-queue-worker-independent", sequentialFlags == parallelFlags && parallelFlags == cars.Length,
            $"sequential={sequentialFlags} parallel(4)={parallelFlags}");

        // Control 1: a queue blocked by a fixed body has no signal cause -> never WaitingAtSignal.
        TrafficWorld blocked = new(SyntheticGraphs.Straight(400f), NewSettings());
        int blockedCar = SpawnAt(blocked, 0, 120f, 0f);
        ObstacleSnapshot[] parked = {
            ObstacleSnapshot.Create(new Vec3(0f, 0f, 160f), new Vec3(0f, 0f, 1f), 2.25f, 1.25f, 1.5f,
                Vec3.Zero),
        };
        TrafficTickInput blockedInput = TrafficTickInput.Create();
        blockedInput.Obstacles = parked;
        blockedInput.ObstacleCount = 1;
        for (int tick = 0; tick < 600; tick++) {
            Step(blocked, tick, ref blockedInput);
        }
        Check("signal-queue-blocked-body-not-waiting",
            CountWaitingFlags(blocked, new[] { blockedCar }) == 0,
            $"blockedCarFlag={blocked.TryGetPose(HandleOf(blocked, blockedCar), out PoseSnapshot bp) && (bp.Flags & TrafficPoseFlags.WaitingAtSignal) != 0}");

        // Control 2: a real dead end (no signal at all) queues behind the path end and must stay clear.
        TrafficWorld deadEnd = new(SyntheticGraphs.Chain(2, 100f), settings);
        int lead = SpawnAt(deadEnd, 1, 80f, 0f);
        int follow = SpawnAt(deadEnd, 1, 66f, 0f);
        TrafficTickInput deadInput = TrafficTickInput.Create();
        for (int tick = 0; tick < 600; tick++) {
            Step(deadEnd, tick, ref deadInput);
        }
        int deadFlags = CountWaitingFlags(deadEnd, new[] { lead, follow });
        Check("signal-queue-dead-end-not-waiting", deadFlags == 0, $"deadEndFlags={deadFlags}");
        _ = exitLane;
    }

    /// <summary>Two-lane approach with a seam before the signalised junction (queue can straddle it).</summary>
    private static ITrafficGraphSource SignalQueueSeamGraph(out int approachA, out int approachB, out int exitLane) {
        var builder = new SyntheticGraphBuilder();
        approachA = builder.AddStraightLane(Vec3.Zero, new Vec3(0f, 0f, 1f), 70f);
        approachB = builder.AddStraightLane(new Vec3(0f, 0f, 70f), new Vec3(0f, 0f, 1f), 30f);
        int connector = builder.AddStraightLane(new Vec3(0f, 0f, 100f), new Vec3(0f, 0f, 1f), 14f, 3.5f, 20f,
            TrafficLaneKind.Connector, 900);
        exitLane = builder.AddStraightLane(new Vec3(0f, 0f, 114f), new Vec3(0f, 0f, 1f), 200f);
        builder.AddSuccessor(approachA, approachB);
        builder.AddSuccessor(approachB, connector);
        builder.AddSuccessor(connector, exitLane);
        return builder.Build();
    }

    private static int CountWaitingFlags(TrafficWorld world, int[] serials) {
        int count = 0;
        for (int i = 0; i < serials.Length; i++) {
            if (world.TryGetId(serials[i], out TrafficId id) && world.TryGetPose(id, out PoseSnapshot pose)
                && (pose.Flags & TrafficPoseFlags.WaitingAtSignal) != 0) {
                count++;
            }
        }
        return count;
    }

    /// <summary>Stage F commit safety in the two shapes the old implementation got wrong: (a) a candidate crossing a
    /// lane seam must still respect its original lane leader and (b) two obstacles on the same lane (one
    /// passed, one ahead) must both be honoured without penetration.
    /// </summary>
    private static void TestStageFDoubleObstacleAndCrossLane() {
        Console.WriteLine("[stageF-double-obstacle-cross-lane]");

        // (a) Cross-lane: a slow leader just inside lane 1, follower accelerating in lane 0 at the seam.
        TrafficWorld cross = new(SyntheticGraphs.Chain(2, 100f), NewSettings());
        int leader = SpawnAt(cross, 1, 10f, 2f, 9f);
        int follower = SpawnAt(cross, 0, 94f, 14f);
        TrafficTickInput crossInput = TrafficTickInput.Create();
        int crossViolations = 0;
        float worstGap = float.PositiveInfinity;
        bool followerCrossed = false;
        for (int tick = 0; tick < 300; tick++) {
            Step(cross, tick, ref crossInput);
            crossViolations += cross.AuditOverlaps(out float minGap);
            if (!float.IsPositiveInfinity(minGap) && minGap < worstGap) {
                worstGap = minGap;
            }
            if (TrySlotOf(cross, follower, out int fSlot) && TrySlotOf(cross, leader, out int lSlot)) {
                int fLane = cross.Vehicles.FrontLane[fSlot];
                if (fLane == 1 && cross.Vehicles.FrontLane[lSlot] == 1) {
                    followerCrossed |= true;
                    float gap = cross.Vehicles.FrontS[lSlot] - 9f * 0.5f - cross.Vehicles.FrontS[fSlot];
                    if (gap < worstGap) {
                        worstGap = gap;
                    }
                }
            }
        }
        (_, float followerSpeed, float followerFrontS) = LeadState(cross, follower);
        (_, float leaderSpeed, float leaderFrontS) = LeadState(cross, leader);
        int followerFinalLane = MaxLaneReached(cross, follower);
        float finalGap = followerFinalLane == 1 && MaxLaneReached(cross, leader) == 1
            ? leaderFrontS - 4.5f - followerFrontS
            : float.NaN;
        Check("cross-lane-crossed-seam", followerCrossed && followerFinalLane == 1,
            $"followLane={followerFinalLane} followFrontS={followerFrontS:F2} v={followerSpeed:F2}");
        Check("cross-lane-no-overlap", crossViolations == 0, $"violations={crossViolations} worstGap={worstGap:F2}");
        Check("cross-lane-gap-kept", float.IsNaN(finalGap) || finalGap >= 1.5f,
            $"finalGap={finalGap:F2} leaderFrontS={leaderFrontS:F2} vLeader={leaderSpeed:F2}");

        // (b) Double obstacle: one already behind the bumper, one ahead. Both must be honoured (the old
        // per-lane scalar stored the passed obstacle's tail and skipped the ahead one at depth 0).
        TrafficWorld doubleWorld = new(SyntheticGraphs.Straight(1200f), NewSettings());
        int car = SpawnAt(doubleWorld, 0, 120f, 18f);
        ObstacleSnapshot[] obstacles = {
            ObstacleSnapshot.Create(new Vec3(0f, 0f, 80f), new Vec3(0f, 0f, 1f), 2.25f, 1.25f, 1.5f, Vec3.Zero),
            ObstacleSnapshot.Create(new Vec3(0f, 0f, 220f), new Vec3(0f, 0f, 1f), 2.25f, 1.25f, 1.5f, Vec3.Zero),
        };
        TrafficTickInput doubleInput = TrafficTickInput.Create();
        doubleInput.Obstacles = obstacles;
        doubleInput.ObstacleCount = obstacles.Length;
        int doubleViolations = 0;
        float closest = float.PositiveInfinity;
        for (int tick = 0; tick < 400; tick++) {
            Step(doubleWorld, tick, ref doubleInput);
            doubleViolations += doubleWorld.AuditOverlaps(out _);
            if (TrySlotOf(doubleWorld, car, out int slot)) {
                float gap = 220f - 2.25f - doubleWorld.Vehicles.FrontS[slot];
                if (gap < closest) {
                    closest = gap;
                }
            }
        }
        (_, float speed, float frontS) = LeadState(doubleWorld, car);
        Check("double-obstacle-no-side-effect", doubleViolations == 0, $"violations={doubleViolations}");
        Check("double-obstacle-far-edge-respected", closest >= 1.9f,
            $"closestGap={closest:F3} frontS={frontS:F2} v={speed:F2}");
        Check("double-obstacle-car-stopped", speed < 0.3f, $"v={speed:F2} frontS={frontS:F2}");
    }

    // ------------------------------------------------------------------ soak

    private static void TestLongRun500() {
        Console.WriteLine("[long-run-500x20min]");
        TrafficSimSettings settings = NewSettings();
        settings.MaxVehicles = 600;
        const int vehicles = 500;
        TrafficWorld world = new(SyntheticGraphs.Ring(60, 150f, 25f), settings);

        int spawned = 0;
        int spawnFailures = 0;
        for (int i = 0; i < vehicles; i++) {
            float g = 5f + i * 18f;
            int lane = (int)(g / 150f);
            float s = g - lane * 150f;
            if (s > 145f) {
                s = 145f;
            }
            SpawnRequest request = SpawnRequest.Create(lane, s, 8f);
            request.SkipGapCheck = true;
            if (world.Spawn(in request) >= 0) {
                spawned++;
            } else {
                spawnFailures++;
            }
        }
        Check("spawn-500", spawned == vehicles, $"spawned={spawned} failures={spawnFailures}");

        TrafficTickInput input = TrafficTickInput.Create();
        Stopwatch watch = Stopwatch.StartNew();
        int violations = 0;
        int corrections = 0;
        int retired = 0;
        float worstGap = float.PositiveInfinity;
        float maxSpeed = 0f;
        int minCount = int.MaxValue;
        int maxCount = 0;
        bool finite = true;
        int auditTicks = 0;
        for (int tick = 0; tick < 36000; tick++) {
            TrafficTickOutput output = Step(world, tick, ref input);
            corrections += output.Stats.SafetyCorrections;
            retired += output.Stats.Retired;
            if (output.Stats.MaxSpeed > maxSpeed) {
                maxSpeed = output.Stats.MaxSpeed;
            }
            if (world.VehicleCount < minCount) {
                minCount = world.VehicleCount;
            }
            if (world.VehicleCount > maxCount) {
                maxCount = world.VehicleCount;
            }
            if ((tick % 15) == 0) {
                auditTicks++;
                violations += world.AuditOverlaps(out float minGap);
                if (!float.IsPositiveInfinity(minGap) && minGap < worstGap) {
                    worstGap = minGap;
                }
                for (int slot = 0; slot < world.Vehicles.Count; slot++) {
                    float front = world.Vehicles.FrontS[slot];
                    float speed = world.Vehicles.Speed[slot];
                    if (!float.IsFinite(front) || !float.IsFinite(speed) || speed < 0f) {
                        finite = false;
                    }
                }
            }
        }
        watch.Stop();
        ulong hash = world.ComputeStateHash();
        double seconds = watch.Elapsed.TotalSeconds;
        Check("no-overlap", violations == 0, $"violations={violations} audits={auditTicks} worstGap={worstGap:F2}");
        Check("no-entity-leak", minCount == vehicles && maxCount == vehicles && retired == 0,
            $"count=[{minCount},{maxCount}] retired={retired}");
        Check("finite-state", finite, "all sampled positions/speeds finite and non-negative");
        Check("corrections-low", corrections < 36000 * vehicles / 1000,
            $"corrections={corrections} maxSpeed={maxSpeed:F2}");
        Console.WriteLine($"  info 500 x 20 min: {seconds:F2} s wall, {36000 / seconds:F0} ticks/s, hash=0x{hash:X16}");
    }
}
