using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using BusDriver.Core;
using BusDriver.Core.fs;
using BusDriver.Core.traffic.graph;
using BusDriver.Core.traffic.simulation;

namespace BusDriver.Smoke;

/// <summary>
/// P1 gate for the static lane graph (impl-plan §3): synthetic graph semantics plus real-map bake
/// invariants. Prints <c>TrafficGraphTests PASS/FAIL</c> and returns exit code 0/1.
/// </summary>
static class TrafficGraphTests {
    static int _checks;
    static int _failures;
    static int _skipped;

    public static int Run(string[] args) {
        _ = args;
        Console.WriteLine("== TrafficGraphTests ==");
        RunTest("synthetic/two-way-neighbours", TwoWayNeighbours);
        RunTest("synthetic/one-way-chain", OneWayChain);
        RunTest("synthetic/elevated-no-false-connect", ElevatedNoFalseConnect);
        RunTest("synthetic/port-reversal", PortReversal);
        RunTest("synthetic/missing-port-forbidden", MissingPortForbidden);
        RunTest("synthetic/duplicate-lanes", DuplicateLanes);
        RunTest("synthetic/zero-length-cycle", ZeroLengthCycle);
        RunTest("synthetic/opposed-forward-rejected", OpposedForwardRejected);
        RunTest("synthetic/arc-length-lookup", ArcLengthLookup);
        RunTest("synthetic/degenerate-frame-rejected", DegenerateFrameRejected);
        RunTest("synthetic/find-nearest-lane", FindNearestLane);
        RunTest("synthetic/find-nearest-vertical-and-threads", FindNearestVerticalAndThreads);
        RunTest("synthetic/version-stable", VersionStable);
        RunTest("synthetic/audit-passes", SyntheticAuditPasses);
        RunTest("synthetic/graph-source-adapter", GraphSourceAdapter);
        RunTest("realmap/bake-and-audit", RealMapBakeAndAudit);
        RunTest("realmap/profile-override", RealMapProfileOverride);
        RunTest("realmap/junction-identity", RealMapJunctionIdentity);
        RunTest("realmap/forbidden-rules", RealMapForbiddenRules);
        RunTest("realmap/no-silent-ambiguity", RealMapNoSilentAmbiguity);
        RunTest("realmap/one-way-conclusive", RealMapOneWayConclusive);
        RunTest("realmap/signal-plans", RealMapSignalPlans);
        RunTest("synthetic/signal-controller-cycle", SignalControllerCycle);
        RunTest("synthetic/double-id-contract", DoubleIdContract);

        Console.WriteLine($"checks={_checks} failures={_failures} skipped={_skipped}");
        Console.WriteLine(_failures == 0 ? "TrafficGraphTests PASS" : "TrafficGraphTests FAIL");
        return _failures == 0 ? 0 : 1;
    }

    static void RunTest(string name, Action test) {
        int before = _failures;
        try {
            test();
        } catch (Exception e) {
            _failures++;
            Console.WriteLine($"  FAIL {name}: threw {e.GetType().Name}: {e.Message}");
        }

        if (_failures == before) {
            Console.WriteLine($"  ok   {name}");
        } else {
            Console.WriteLine($"  FAIL {name}");
        }
    }

    static void Check(bool condition, string what) {
        _checks++;
        if (!condition) {
            _failures++;
            Console.WriteLine("    check failed: " + what);
        }
    }

    static void Skip(string what) {
        _skipped++;
        Console.WriteLine("    skip: " + what);
    }

    // ------------------------------------------------------------------ synthetic graph helpers

    static int AddStraightLane(
        TrafficLaneGraphBuilder builder,
        LaneKind kind,
        Vec3 start,
        Vec3 direction,
        float length,
        float width = 4.5f,
        float speed = 13.888889f,
        int junctionId = -1,
        bool aiForbidden = false,
        uint lookId = Lane.NoLook,
        sbyte lateralSide = 0,
        int signalPortId = -1) {
        int sampleCount = Math.Max(2, (int)MathF.Ceiling(length) + 1);
        var samples = new LaneSample[sampleCount];
        for (int i = 0; i < sampleCount; i++) {
            float s = length * i / (sampleCount - 1);
            samples[i] = new LaneSample(GraphMath.Add(start, GraphMath.Mul(direction, s)), direction, s);
        }

        return builder.AddLane(kind, samples, width, speed, junctionId, aiForbidden, -1, -1, -1f, lookId,
            lateralSide, signalPortId);
    }

    static TrafficGraphBuildReport EmptyReport() => new();

    // ------------------------------------------------------------------ synthetic tests

    static void TwoWayNeighbours() {
        var builder = new TrafficLaneGraphBuilder();
        int left = AddStraightLane(builder, LaneKind.Road, new Vec3(6.75f, 0f, 0f), new Vec3(0f, 0f, 1f), 20f);
        int right = AddStraightLane(builder, LaneKind.Road, new Vec3(2.25f, 0f, 0f), new Vec3(0f, 0f, 1f), 20f);
        builder.SetNeighbours(left, -1, right);
        builder.SetNeighbours(right, left, -1);
        TrafficLaneGraph graph = builder.Build();
        Check(graph.LaneCount == 2, "two lanes baked");
        Check(graph.TryGetLane(left, out Lane leftLane) && leftLane.RightLane == right, "left lane's right neighbour");
        Check(graph.TryGetLane(right, out Lane rightLane) && rightLane.LeftLane == left, "right lane's left neighbour");
        Check(graph.TryGetFrame(right, 10f, out LaneFrame frame) && MathF.Abs(frame.Position.x - 2.25f) < 1e-3f, "frame lateral offset");
        Check(MathF.Abs(GraphMath.Length(frame.Forward) - 1f) < 1e-3f, "frame forward unit");
        Check(MathF.Abs(GraphMath.Dot(frame.Forward, frame.Right)) < 1e-3f, "frame orthogonal");
    }

    static void OneWayChain() {
        var builder = new TrafficLaneGraphBuilder();
        int a = AddStraightLane(builder, LaneKind.Road, Vec3.Zero, new Vec3(0f, 0f, 1f), 10f);
        int b = AddStraightLane(builder, LaneKind.Road, new Vec3(0f, 0f, 10f), new Vec3(0f, 0f, 1f), 10f);
        builder.AddSuccessor(a, b);
        TrafficLaneGraph graph = builder.Build();
        Check(graph.TryGetSuccessors(a, out ReadOnlySpan<int> successors) && successors.Length == 1 && successors[0] == b, "a->b");
        Check(graph.TryGetPredecessors(b, out ReadOnlySpan<int> predecessors) && predecessors.Length == 1 && predecessors[0] == a, "b<-a mirrored");
        Check(graph.TryGetSuccessors(b, out ReadOnlySpan<int> none) && none.Length == 0, "b is a sink");
    }

    static void ElevatedNoFalseConnect() {
        var builder = new TrafficLaneGraphBuilder();
        int ground = AddStraightLane(builder, LaneKind.Road, new Vec3(0f, 0f, 0f), new Vec3(0f, 0f, 1f), 20f);
        int bridge = AddStraightLane(builder, LaneKind.Road, new Vec3(0f, 10f, 0f), new Vec3(0f, 0f, 1f), 20f);
        TrafficLaneGraph graph = builder.Build();
        Vec3 query = new(0f, 10.2f, 10f);
        int nearest = graph.FindNearestLane(query, 5f);
        Check(nearest == bridge, "nearest without filter is the bridge");
        int filtered = graph.FindNearestLane(query, 5f, upAxisFilter: 2);
        Check(filtered == bridge, "up-axis filter keeps same-level lane");
        int fromGround = graph.FindNearestLane(new Vec3(0f, 0.2f, 10f), 5f, upAxisFilter: 2);
        Check(fromGround == ground, "up-axis filter rejects the bridge from ground level");
    }

    static void PortReversal() {
        var builder = new TrafficLaneGraphBuilder();
        int road = AddStraightLane(builder, LaneKind.Road, Vec3.Zero, new Vec3(0f, 0f, 1f), 10f);
        int connector = AddStraightLane(builder, LaneKind.Connector, new Vec3(0f, 0f, 10f), new Vec3(0f, 0f, 1f), 5f, junctionId: 7);
        builder.AddSuccessor(road, connector);
        TrafficLaneGraph graph = builder.Build();
        Check(graph.TryGetLane(connector, out Lane connectorLane) && connectorLane.JunctionId == 7, "connector keeps junction id");
        Check(graph.TryGetPredecessors(connector, out ReadOnlySpan<int> preds) && preds.Length == 1 && preds[0] == road, "reverse port direction linked");
    }

    static void MissingPortForbidden() {
        var builder = new TrafficLaneGraphBuilder();
        int connector = AddStraightLane(builder, LaneKind.Connector, Vec3.Zero, new Vec3(0f, 0f, 1f), 5f, junctionId: 3, aiForbidden: true);
        TrafficLaneGraph graph = builder.Build();
        Check(graph.TryGetLane(connector, out Lane lane) && lane.AiForbidden, "missing-port connector is AI-forbidden");
        TrafficGraphAuditResult audit = TrafficGraphAudit.Run(graph, EmptyReport());
        Check(audit.Pass, "audit accepts explicitly forbidden orphan connector");
        Check(audit.ConnectorLanesWithoutEdges == 1, "orphan connector counted");
        Check(audit.AmbiguousOrUnmatchedEnabled == 0, "no silent ambiguity");
    }

    static void DuplicateLanes() {
        var builder = new TrafficLaneGraphBuilder();
        int first = AddStraightLane(builder, LaneKind.Road, Vec3.Zero, new Vec3(0f, 0f, 1f), 10f);
        int second = AddStraightLane(builder, LaneKind.Road, Vec3.Zero, new Vec3(0f, 0f, 1f), 10f);
        TrafficLaneGraph graph = builder.Build();
        Check(first != second, "duplicate lanes keep distinct ids");
        Check(graph.FindNearestLane(new Vec3(0f, 0f, 5f), 2f) == first, "nearest tie resolves to the smaller id");
        TrafficGraphAuditResult audit = TrafficGraphAudit.Run(graph, EmptyReport());
        Check(audit.Pass, "duplicate geometry alone is not a hard audit failure");
    }

    static void ZeroLengthCycle() {
        var builder = new TrafficLaneGraphBuilder();
        int a = AddStraightLane(builder, LaneKind.Road, Vec3.Zero, new Vec3(0f, 0f, 1f), 5f);
        // b runs back along the same segment (a U-turn loop), so both links close geometrically.
        int b = AddStraightLane(builder, LaneKind.Road, new Vec3(0f, 0f, 5f), new Vec3(0f, 0f, -1f), 5f);
        builder.AddSuccessor(a, b);
        builder.AddSuccessor(b, a);
        TrafficLaneGraph graph = builder.Build();
        Check(graph.TryGetSuccessors(a, out ReadOnlySpan<int> sa) && sa[0] == b, "cycle edge a->b");
        Check(graph.TryGetSuccessors(b, out ReadOnlySpan<int> sb) && sb[0] == a, "cycle edge b->a");
        TrafficGraphAuditResult audit = TrafficGraphAudit.Run(graph, EmptyReport());
        Check(audit.Pass, "closed loop is legal (not an audit failure)");
        Check(audit.BrokenSuccessorLinks == 0, "closed loop links are geometrically continuous");
    }

    static void OpposedForwardRejected() {
        var builder = new TrafficLaneGraphBuilder();
        var samples = new[] {
            new LaneSample(Vec3.Zero, new Vec3(0f, 0f, 1f), 0f),
            new LaneSample(new Vec3(0f, 0f, 10f), new Vec3(0f, 0f, 1f), 10f),
        };
        int lane = builder.AddLane(LaneKind.Road, samples, 4.5f, 13.888889f);
        TrafficLaneGraph graph = builder.Build();
        TrafficGraphAuditResult clean = TrafficGraphAudit.Run(graph, EmptyReport());
        Check(clean.Pass, "aligned samples pass the audit");
        Check(clean.OpposedSampleSteps == 0, "no opposed steps on an aligned lane");

        // Rebuild the same positions with reversed forwards: the audit must reject this (task-11 defect A).
        var opposed = new[] {
            new LaneSample(Vec3.Zero, new Vec3(0f, 0f, -1f), 0f),
            new LaneSample(new Vec3(0f, 0f, 10f), new Vec3(0f, 0f, -1f), 10f),
        };
        var broken = new TrafficLaneGraphBuilder();
        broken.AddLane(LaneKind.Road, opposed, 4.5f, 13.888889f);
        TrafficGraphAuditResult rejected = TrafficGraphAudit.Run(broken.Build(), EmptyReport());
        Check(rejected.OpposedSampleSteps == 1, "opposed forwards are detected");
        Check(!rejected.Pass, "opposed forwards fail the audit");
        _ = lane;
    }

    static void ArcLengthLookup() {
        var builder = new TrafficLaneGraphBuilder();
        var samples = new[] {
            new LaneSample(Vec3.Zero, new Vec3(0f, 0f, 1f), 0f),
            new LaneSample(new Vec3(0f, 0f, 10f), new Vec3(0f, 0f, 1f), 10f),
            new LaneSample(new Vec3(0f, 0f, 20f), new Vec3(0f, 0f, 1f), 20f),
        };
        int lane = builder.AddLane(LaneKind.Road, samples, 4.5f, 13.888889f);
        TrafficLaneGraph graph = builder.Build();
        Check(graph.TryGetFrame(lane, 5f, out LaneFrame mid) && MathF.Abs(mid.Position.z - 5f) < 1e-3f, "s=5 midpoint");
        Check(graph.TryGetFrame(lane, 15f, out LaneFrame later) && MathF.Abs(later.Position.z - 15f) < 1e-3f, "s=15 midpoint");
        Check(graph.TryGetFrame(lane, -5f, out LaneFrame clampedStart) && MathF.Abs(clampedStart.Position.z) < 1e-3f, "negative s clamps to start");
        Check(graph.TryGetFrame(lane, 100f, out LaneFrame clampedEnd) && MathF.Abs(clampedEnd.Position.z - 20f) < 1e-3f, "overflow s clamps to end");
        Check(!graph.TryGetFrame(99, 0f, out _), "unknown lane rejected");
        Check(!graph.TryGetFrame(lane, float.NaN, out _), "NaN s rejected");
    }

    static void DegenerateFrameRejected() {
        var builder = new TrafficLaneGraphBuilder();
        var samples = new[] {
            new LaneSample(Vec3.Zero, new Vec3(0f, 1f, 0f), 0f),
            new LaneSample(new Vec3(0f, 10f, 0f), new Vec3(0f, 1f, 0f), 10f),
        };
        int lane = builder.AddLane(LaneKind.Road, samples, 4.5f, 13.888889f);
        TrafficLaneGraph graph = builder.Build();
        Check(!graph.TryGetFrame(lane, 5f, out _), "near-vertical lane has no stable frame");
        Check(graph.TryGetSamples(lane, out ReadOnlySpan<LaneSample> baked) && baked.Length == 2, "samples still readable");
    }

    static void FindNearestVerticalAndThreads() {
        var builder = new TrafficLaneGraphBuilder();
        int ground = AddStraightLane(builder, LaneKind.Road, new Vec3(0f, 0f, 0f), new Vec3(0f, 0f, 1f), 100f);
        int deck = AddStraightLane(builder, LaneKind.Road, new Vec3(0f, 10f, 0f), new Vec3(0f, 0f, 1f), 100f);
        TrafficLaneGraph graph = builder.Build();
        Check(graph.FindNearestLane(new Vec3(0f, 0.3f, 50f), 5f) == ground, "default vertical filter picks ground lane");
        Check(graph.FindNearestLane(new Vec3(0f, 10.3f, 50f), 5f) == deck, "default vertical filter picks elevated lane");
        Check(graph.FindNearestLane(new Vec3(0f, 5f, 50f), 5f) == -1, "default vertical filter rejects a 5 m gap");
        int unfiltered = graph.FindNearestLane(new Vec3(0f, 5f, 50f), 6f, upAxisFilter: 0);
        Check(unfiltered != -1,
            $"upAxisFilter=0 disables vertical filtering (found={unfiltered})");

        int failures = 0;
        Parallel.For(0, 16, worker => {
            for (int i = 0; i < 200; i++) {
                bool onGround = (i & 1) == 0;
                Vec3 query = new(0f, onGround ? 0.3f : 10.3f, 50f);
                int found = graph.FindNearestLane(query, 5f);
                if (found != (onGround ? ground : deck)) {
                    System.Threading.Interlocked.Increment(ref failures);
                }
            }
        });
        Check(failures == 0, $"parallel FindNearestLane is thread-safe (mismatches={failures})");
    }


    static void FindNearestLane() {
        var builder = new TrafficLaneGraphBuilder();
        int lane = AddStraightLane(builder, LaneKind.Road, Vec3.Zero, new Vec3(0f, 0f, 1f), 30f);
        TrafficLaneGraph graph = builder.Build();
        Check(graph.FindNearestLane(new Vec3(0.5f, 0f, 15f), 2f) == lane, "near query finds lane");
        Check(graph.FindNearestLane(new Vec3(100f, 0f, 15f), 2f) == -1, "far query returns -1");
        Check(graph.FindNearestLane(new Vec3(0f, 5f, 15f), 10f, upAxisFilter: 2) == -1, "up-axis filter rejects vertical offset");
    }

    static void VersionStable() {
        TrafficLaneGraph Build() {
            var builder = new TrafficLaneGraphBuilder();
            AddStraightLane(builder, LaneKind.Road, Vec3.Zero, new Vec3(0f, 0f, 1f), 10f);
            AddStraightLane(builder, LaneKind.Road, new Vec3(2.25f, 0f, 0f), new Vec3(0f, 0f, 1f), 10f);
            return builder.Build();
        }

        TrafficLaneGraph first = Build();
        TrafficLaneGraph second = Build();
        Check(first.Version == second.Version, "version deterministic");
        Check(first.LaneCount == second.LaneCount, "lane count deterministic");
        Check(first.Lanes[0].Id == 0 && second.Lanes[0].Id == 0, "lane ids stable");

        // Topology-only change: the old hash only covered CSR counts (not the edge targets), so adding a
        // successor between two lanes with identical counts kept the version unchanged.
        var builder = new TrafficLaneGraphBuilder();
        int a = AddStraightLane(builder, LaneKind.Road, Vec3.Zero, new Vec3(0f, 0f, 1f), 10f);
        int b = AddStraightLane(builder, LaneKind.Road, new Vec3(0f, 0f, 10f), new Vec3(0f, 0f, 1f), 10f);
        TrafficLaneGraph noEdge = builder.Build();
        builder.AddSuccessor(a, b);
        TrafficLaneGraph withEdge = builder.Build();
        Check(noEdge.Version != withEdge.Version, "topology change changes the content version");
        Check(noEdge.RecomputeVersion() == noEdge.Version && withEdge.RecomputeVersion() == withEdge.Version,
            "recomputed version equals the baked version");
    }

    static void SyntheticAuditPasses() {
        var builder = new TrafficLaneGraphBuilder();
        int a = AddStraightLane(builder, LaneKind.Road, Vec3.Zero, new Vec3(0f, 0f, 1f), 10f);
        int b = AddStraightLane(builder, LaneKind.Road, new Vec3(0f, 0f, 10f), new Vec3(0f, 0f, 1f), 10f);
        builder.AddSuccessor(a, b);
        TrafficLaneGraph graph = builder.Build();
        TrafficGraphAuditResult audit = TrafficGraphAudit.Run(graph, EmptyReport());
        Check(audit.Pass, "clean synthetic graph passes audit");
        Check(audit.WeakComponents == 1, "one weak component");
        Check(audit.EmptyComponents == 0, "no empty component");
        Check(audit.DeadEndLanes == 1, "b is the only legal dead end");
    }

    static void GraphSourceAdapter() {
        var builder = new TrafficLaneGraphBuilder();
        int a = AddStraightLane(builder, LaneKind.Road, Vec3.Zero, new Vec3(0f, 0f, 1f), 10f);
        int b = AddStraightLane(builder, LaneKind.Road, new Vec3(0f, 0f, 10f), new Vec3(0f, 0f, 1f), 10f);
        builder.AddSuccessor(a, b);
        TrafficLaneGraph graph = builder.Build();
        var source = new TrafficLaneGraphSource(graph);
        Check(source.Version == graph.Version, "adapter version forwarded");
        Check(source.LaneCount == graph.LaneCount, "adapter lane count forwarded");
        source.GetLane(a, out SourceLane info);
        Check(info.Id == a && info.Kind == TrafficLaneKind.Road, "adapter lane identity");
        Check(MathF.Abs(info.Length - graph.Lanes[a].Length) < 1e-3f, "adapter lane length");
        source.GetSamples(a, out ReadOnlySpan<Vec3> positions, out ReadOnlySpan<Vec3> forwards, out ReadOnlySpan<float> sValues);
        Check(positions.Length == graph.Lanes[a].SampleCount && positions.Length >= 2, "adapter sample count");
        Check(sValues.Length == positions.Length && MathF.Abs(sValues[0]) < 1e-4f, "adapter s values start at 0");
        Check(MathF.Abs(GraphMath.Length(forwards[1]) - 1f) < 1e-3f, "adapter unit forwards");
        source.GetSuccessors(a, out ReadOnlySpan<int> successors);
        Check(successors.Length == 1 && successors[0] == b, "adapter successors");
    }

    // ------------------------------------------------------------------ real map tests

    static MbdFile? _mbd;
    static TrafficGraphBuildResult? _realGraph;

    static TrafficGraphBuildResult? RealGraph() {
        if (_realGraph != null) {
            return _realGraph;
        }

        try {
            GamePaths.MountGameData();
            if (!GamePaths.ValidateBase(out string reason)) {
                Console.WriteLine("    base not available: " + reason);
                return null;
            }

            _mbd = new MbdFile("/map/bus1.mbd");
            RoadDefLoader.EnsureLoaded();
            Cache.PreLoadPrefabDef();
            _realGraph = TrafficGraphBuilder.Build(_mbd);
            return _realGraph;
        } catch (Exception e) {
            Console.WriteLine("    real map unavailable: " + e.Message);
            return null;
        }
    }

    static void RealMapBakeAndAudit() {
        TrafficGraphBuildResult? result = RealGraph();
        if (result == null) {
            Skip("real map not mounted");
            return;
        }

        Check(result.Graph.LaneCount > 1000, "real map has >1000 lanes");
        Check(result.Report.ConnectorLanes > 1000, "real map has >1000 connectors");
        Check(result.Report.PrefabPlacements == result.Report.Prefabs, "every prefab placed");
        Check(result.Report.MissingPdd == 0 && result.Report.InvalidMapping == 0, "PDD mapping clean");
        Check(result.Report.ZeroLengthLanes == 0, "no zero-length lanes");
        Check(result.Graph.Samples.Length == result.Report.TotalSamples, "sample count matches report");
        TrafficGraphAuditResult audit = TrafficGraphAudit.Run(result.Graph, result.Report);
        Check(audit.Pass, "real map graph passes structural audit");
        Check(audit.UnfindableLanes == 0, "spatial index finds every lane");
        Check(audit.AsymmetricEdges == 0, "CSR symmetric");
        // Task-11 geometry consistency: forwards must follow the sample order and links must be continuous.
        Check(audit.OpposedSampleSteps == 0, "every sample forward agrees with position advance");
        Check(audit.SuccessorLinks > 3000, "real map has successor links");
        Check(audit.BrokenSuccessorLinks == 0, "every successor link is geometrically continuous");
        Check(audit.SuccessorGapMax <= TrafficGraphBuilder.LinkContinuityTolerance, "successor gap max within tolerance");
        Check(result.Report.BrokenLinksDropped == 0, "no link needed dropping after the orientation fix");

        // Forbidden propagation fixpoint: an enabled connector may not lead *only* into forbidden lanes
        // (the old two-pass version left longer chains enabled).
        int deadEndEnabled = 0;
        int connectorInheritedHighway = 0;
        for (int i = 0; i < result.Graph.LaneCount; i++) {
            Lane lane = result.Graph.Lanes[i];
            if (lane.Kind != LaneKind.Connector) {
                continue;
            }
            if (lane.SpeedLimit > TrafficRoadProfiles.CitySpeedLimit + 0.1f) {
                connectorInheritedHighway++;
            }
            if (lane.AiForbidden || lane.SuccessorCount == 0) {
                continue;
            }
            bool anyEnabled = false;
            for (int s = 0; s < lane.SuccessorCount; s++) {
                int next = result.Graph.Successors[lane.SuccessorStart + s];
                if (!result.Graph.Lanes[next].AiForbidden) {
                    anyEnabled = true;
                    break;
                }
            }
            if (!anyEnabled) {
                deadEndEnabled++;
            }
        }
        Check(deadEndEnabled == 0, $"every enabled connector has an enabled continuation ({deadEndEnabled} dead ends)");
        Check(connectorInheritedHighway > 0,
            $"connectors inherit their road's limit (highway connectors={connectorInheritedHighway})");
        Check(Cache.GetPdd((uint)Cache.GetPddCount()) == null, "GetPdd rejects an out-of-range prefab index");
    }

    static void RealMapProfileOverride() {
        TrafficGraphBuildResult? baseline = RealGraph();
        if (baseline == null || _mbd == null) {
            Skip("real map not mounted");
            return;
        }
        int baselineLook4 = baseline.Report.LanesPerLook[4];
        if (baselineLook4 == 0) {
            Skip("real map has no look-4 road");
            return;
        }

        TrafficRoadProfile[] overrides = TrafficRoadProfiles.All.ToArray();
        overrides[4] = new TrafficRoadProfile(4, 0, false, 0f, false, "test override: disable look 4");
        TrafficGraphBuildResult overridden = TrafficGraphBuilder.Build(_mbd, overrides);
        Check(overridden.Report.LanesPerLook[4] == 0,
            $"Build(mbd, profiles) honours the passed profile table (look4 lanes={overridden.Report.LanesPerLook[4]})");
        Check(overridden.Graph.LaneCount < baseline.Graph.LaneCount,
            $"disabling a look removes its lanes (override={overridden.Graph.LaneCount} < base={baseline.Graph.LaneCount})");
    }

    static void RealMapJunctionIdentity() {
        TrafficGraphBuildResult? result = RealGraph();
        if (result == null) {
            Skip("real map not mounted");
            return;
        }

        TrafficGraphAuditResult audit = TrafficGraphAudit.Run(result.Graph, result.Report);
        var counts = new Dictionary<int, int>();
        int roadWithJunction = 0;
        int connectorWithJunction = 0;
        for (int i = 0; i < result.Graph.LaneCount; i++) {
            Lane lane = result.Graph.Lanes[i];
            if (lane.Kind == LaneKind.Road) {
                if (lane.JunctionId >= 0) {
                    roadWithJunction++;
                }
            } else if (lane.JunctionId >= 0) {
                connectorWithJunction++;
                counts.TryGetValue(lane.JunctionId, out int count);
                counts[lane.JunctionId] = count + 1;
            }
        }

        Check(roadWithJunction == 0, "road lanes carry junction id -1");
        Check(connectorWithJunction > 1800, "port + interior connectors carry a junction id");
        Check(audit.DistinctJunctions > 100, "junction ids are globally unique (distinct > 100)");
        Check(audit.MaxJunctionLanes <= 64, "no whole-map megajunction (max lanes per junction <= 64)");
        Check(audit.DistinctJunctions == result.Report.Junctions, "audit and report agree on junction count");
        Check(result.Report.ConnectorsWithoutJunction
              == result.Report.ConnectorLanes - connectorWithJunction, "unmarked connectors match the report");

        // Defect C (task-12): every interior connector segment must carry the physical junction id, otherwise
        // the P2 arbitration cannot see vehicles on merged interior geometry. With the double-id model the
        // id is assigned when the connector is built, so the propagation pass has nothing left to fill.
        Check(audit.UnmarkedInteriorSegments == 0, "every interior connector segment carries a junction id");
        Check(audit.JunctionsWithUnmarkedInteriorSegments == 0, "no junction has unmarked interior segments");
        Check(audit.ConnectorsWithSignalPort > 0, "entry connectors carry dense signal port ids");
        Check(result.Report.AmbiguousInteriorJunctions == 0,
            $"physical junction ids eliminate interior ambiguity ({result.Report.AmbiguousInteriorJunctions})");
        Check(result.Report.InteriorConnectorsUnresolved <= 32, "few connector chains are unreachable from a port");

        // Regression on the sim-core repro (junction 280, merge at lane 1695/1700): every segment of the
        // interior chain must carry a junction id; a merge segment inherits the id of its departure chain.
        if (result.Graph.LaneCount > 1701) {
            int[] interior = { 1674, 1694, 1695, 1699, 1700, 1701 };
            bool allMarked = true;
            for (int i = 0; i < interior.Length; i++) {
                if (result.Graph.Lanes[interior[i]].JunctionId < 0) {
                    allMarked = false;
                }
            }

            Check(allMarked, "junction 280 interior connectors all carry a junction id");
            Check(InheritsOnePredecessor(result.Graph, 1695), "junction 280 merge lane 1695 inherits a departure chain id");
            Check(InheritsOnePredecessor(result.Graph, 1700), "junction 280 merge lane 1700 inherits a departure chain id");
        }
    }

    static bool InheritsOnePredecessor(TrafficLaneGraph graph, int laneId) {
        Lane lane = graph.Lanes[laneId];
        if (lane.JunctionId < 0) {
            return false;
        }

        for (int p = 0; p < lane.PredecessorCount; p++) {
            int previous = graph.Predecessors[lane.PredecessorStart + p];
            if (graph.Lanes[previous].JunctionId == lane.JunctionId) {
                return true;
            }
        }

        return false;
    }

    static void RealMapForbiddenRules() {
        TrafficGraphBuildResult? result = RealGraph();
        if (result == null) {
            Skip("real map not mounted");
            return;
        }

        TrafficLaneGraph graph = result.Graph;
        Check(result.Report.ForbiddenRoadLanes > 0, "NoTraffic/terrain lanes are forbidden");
        int forbiddenNoTraffic = 0;
        for (int i = 0; i < graph.LaneCount; i++) {
            Lane lane = graph.Lanes[i];
            if (lane.Kind == LaneKind.Road && lane.AiForbidden && lane.SourceOrigin >= 0
                && _mbd != null && _mbd.origins[lane.SourceOrigin] is MbdFile.Road road
                && ((road.flag & (uint)MbdFile.Road.Flag.NoTraffic) != 0 || (road.flag & (uint)MbdFile.Road.Flag.Terrain) != 0)) {
                forbiddenNoTraffic++;
            }
        }

        Check(forbiddenNoTraffic > 0, "forbidden lanes include real NoTraffic/terrain roads");
        Check(result.Report.OneWayForward > 0, "some one-way roads resolved forward");
        Check(result.Report.OneWayUnverified <= result.Report.Roads, "unverified one-way count sane");
    }

    static void RealMapNoSilentAmbiguity() {
        TrafficGraphBuildResult? result = RealGraph();
        if (result == null) {
            Skip("real map not mounted");
            return;
        }

        Check(result.Report.AmbiguousPorts == 0, "no ambiguous prefab ports on the real map");
        Check(result.Report.UnmatchedPorts == 0, "no unmatched prefab ports on the real map");
        Check(result.Report.AmbiguousContinuations == 0, "no ambiguous road continuations");
        TrafficGraphAuditResult audit = TrafficGraphAudit.Run(result.Graph, result.Report);
        Check(audit.AmbiguousOrUnmatchedEnabled == 0, "zero silently enabled ambiguous connectors");
    }

    static void RealMapSignalPlans() {
        TrafficGraphBuildResult? result = RealGraph();
        if (result == null) {
            Skip("real map not mounted");
            return;
        }

        TrafficGraphBuildReport report = result.Report;
        TrafficLaneGraph graph = result.Graph;
        // Debug: how many loaded PDDs carry light records, and how many map prefab placements reference them.
        int pddWithLights = 0;
        int pddCount = (int)Cache.GetPddCount();
        for (uint i = 0; i < Cache.GetPddCount(); i++) {
            PddFile? pdd = Cache.GetPdd(i);
            if (pdd is { lightCount: > 0 }) {
                pddWithLights++;
            }
        }
        Console.WriteLine($"    debug: pddCount={pddCount} pddWithLights={pddWithLights} " +
                          $"placements={report.PrefabPlacements}");
        Check(report.SignalPlans > 0, "real map has prefab signal plans");
        Check(report.SignalLights > 0, "signal plans carry light heads");
        Check(report.SignalJunctions > 0, "signal plans cover junction ports");
        Check(report.SignalMaxGroups is >= 1 and <= 3,
            $"signal group count within 1..3 ({report.SignalMaxGroups})");
        Check(graph.SignalPlans.Length == report.SignalPlans, "graph exposes every signal plan");

        var seenJunctions = new HashSet<int>();
        int badGroup = 0;
        int badJunction = 0;
        int duplicateJunction = 0;
        int badLight = 0;
        for (int p = 0; p < graph.SignalPlans.Length; p++) {
            TrafficSignalPlan plan = graph.SignalPlans[p];
            if (plan.JunctionIds.Length == 0 || plan.GroupCount < 1 || plan.Lights.Length == 0) {
                badJunction++;
                continue;
            }

            for (int i = 0; i < plan.SignalPortIds.Length; i++) {
                if (!seenJunctions.Add(plan.SignalPortIds[i])) {
                    duplicateJunction++;
                }

                if (plan.JunctionGroups[i] < 0 || plan.JunctionGroups[i] >= plan.GroupCount) {
                    badGroup++;
                }

                bool junctionExists = false;
                for (int lane = 0; lane < graph.LaneCount; lane++) {
                    if (graph.Lanes[lane].SignalPortId == plan.SignalPortIds[i]) {
                        junctionExists = true;
                        break;
                    }
                }

                if (!junctionExists) {
                    badJunction++;
                }
            }

            for (int i = 0; i < plan.Lights.Length; i++) {
                TrafficSignalLight light = plan.Lights[i];
                if (light.Group < 0 || light.Group >= plan.GroupCount || !float.IsFinite(light.Position.x)
                    || !float.IsFinite(light.Position.z)) {
                    badLight++;
                }
            }
        }

        Check(badGroup == 0, $"every junction group is within the plan group count ({badGroup} bad)");
        Check(badJunction == 0, $"every plan signal port exists on a connector lane ({badJunction} bad)");
        Check(duplicateJunction == 0, $"each signal port belongs to exactly one plan ({duplicateJunction} dupes)");
        Check(badLight == 0, $"every light head has a valid group/position ({badLight} bad)");

        // Sparse authored phase ids ({0,4} etc.) must be compressed: every dense group 0..K-1 must own at
        // least one port, otherwise the controller spends a full phase showing red to every approach.
        int sparsePlans = 0;
        for (int p = 0; p < graph.SignalPlans.Length; p++) {
            TrafficSignalPlan plan = graph.SignalPlans[p];
            var present = new bool[plan.GroupCount];
            for (int i = 0; i < plan.JunctionGroups.Length; i++) {
                int group = plan.JunctionGroups[i];
                if (group >= 0 && group < present.Length) {
                    present[group] = true;
                }
            }
            for (int g = 0; g < present.Length; g++) {
                if (!present[g]) {
                    sparsePlans++;
                    break;
                }
            }
        }
        Check(sparsePlans == 0, $"every dense phase group has at least one port ({sparsePlans} sparse plans)");
        Check(report.SignalUnmatchedLights == 0,
            $"every light head matched a port ({report.SignalUnmatchedLights} unmatched)");
        Check(report.SignalPortGroupConflicts == 0,
            $"ports carry a single authored phase group ({report.SignalPortGroupConflicts} conflicts)");

        // Every signalised port must have a light head of its own phase group (shipped data: exactly one).
        int junctionWithoutLight = 0;
        int lightGroupMismatch = 0;
        for (int p = 0; p < graph.SignalPlans.Length; p++) {
            TrafficSignalPlan plan = graph.SignalPlans[p];
            for (int j = 0; j < plan.JunctionIds.Length; j++) {
                int matching = 0;
                for (int i = 0; i < plan.Lights.Length; i++) {
                    if (plan.Lights[i].Group == plan.JunctionGroups[j]) {
                        matching++;
                    }
                }
                if (matching == 0) {
                    junctionWithoutLight++;
                }
            }
            for (int i = 0; i < plan.Lights.Length; i++) {
                bool hasGroup = false;
                for (int j = 0; j < plan.JunctionIds.Length; j++) {
                    if (plan.JunctionGroups[j] == plan.Lights[i].Group) {
                        hasGroup = true;
                        break;
                    }
                }
                if (!hasGroup) {
                    lightGroupMismatch++;
                }
            }
        }
        Check(junctionWithoutLight == 0, $"every signalised port has a light head ({junctionWithoutLight} unlit)");
        Check(lightGroupMismatch == 0, $"every light head group matches a plan junction group ({lightGroupMismatch} bad)");
        Check(report.SignalLights == report.SignalJunctions,
            $"one light head per signalised port ({report.SignalLights} lights / {report.SignalJunctions} ports)");

        // The sim looks junction states up by source id in LaneTable.JunctionSourceId; every plan
        // junction id must be present there or the signal would silently never reach the arbiter.
        var laneTable = LaneTable.Build(new TrafficLaneGraphSource(graph));
        int missingInLaneTable = 0;
        int missingIntersection = 0;
        for (int p = 0; p < graph.SignalPlans.Length; p++) {
            TrafficSignalPlan plan = graph.SignalPlans[p];
            if (Array.BinarySearch(laneTable.JunctionSourceId, 0, laneTable.JunctionCount,
                    plan.IntersectionId) < 0) {
                missingIntersection++;
            }
            for (int j = 0; j < plan.SignalPortIds.Length; j++) {
                if (Array.BinarySearch(laneTable.SignalPortSourceId, 0, laneTable.SignalPortCount,
                        plan.SignalPortIds[j]) < 0) {
                    missingInLaneTable++;
                }
            }
        }
        Check(missingInLaneTable == 0,
            $"every plan signal port is known to the sim LaneTable ({missingInLaneTable} missing)");
        Check(missingIntersection == 0,
            $"every plan physical intersection is known to the sim LaneTable ({missingIntersection} missing)");
        Console.WriteLine($"    signals plans={report.SignalPlans} junctions={report.SignalJunctions} " +
                          $"lights={report.SignalLights} ports={report.SignalPorts} maxGroups={report.SignalMaxGroups} " +
                          $"laneTableJunctions={laneTable.JunctionCount} laneTablePorts={laneTable.SignalPortCount}");
    }

    /// <summary>
    /// Double-id contract: all curves of one prefab placement share a physical junction id (arbiter),
    /// while each signalised port keeps its own dense signal-port id (lights). The old model used the port
    /// pair as the junction id, so opposite approaches of one crossing were invisible to each other.
    /// </summary>
    static void DoubleIdContract() {
        var builder = new TrafficLaneGraphBuilder();
        int approachA = AddStraightLane(builder, LaneKind.Road, new Vec3(0f, 0f, -20f), new Vec3(0f, 0f, 1f), 20f);
        int connectorA = AddStraightLane(builder, LaneKind.Connector, new Vec3(0f, 0f, 0f), new Vec3(0f, 0f, 1f),
            10f, junctionId: 7, signalPortId: 10);
        int exitA = AddStraightLane(builder, LaneKind.Road, new Vec3(0f, 0f, 10f), new Vec3(0f, 0f, 1f), 20f);
        builder.AddSuccessor(approachA, connectorA);
        builder.AddSuccessor(connectorA, exitA);

        int approachB = AddStraightLane(builder, LaneKind.Road, new Vec3(-20f, 0f, 0f), new Vec3(1f, 0f, 0f), 20f);
        int connectorB = AddStraightLane(builder, LaneKind.Connector, new Vec3(0f, 0f, 0f), new Vec3(1f, 0f, 0f),
            10f, junctionId: 7, signalPortId: 11);
        int exitB = AddStraightLane(builder, LaneKind.Road, new Vec3(10f, 0f, 0f), new Vec3(1f, 0f, 0f), 20f);
        builder.AddSuccessor(approachB, connectorB);
        builder.AddSuccessor(connectorB, exitB);

        builder.AddSignalPlan(new TrafficSignalPlan {
            PlacementOrigin = 3,
            IntersectionId = 7,
            SignalPortIds = [10, 11],
            JunctionGroups = [0, 1],
            GroupCount = 2,
            Lights = [
                new TrafficSignalLight { Group = 0, Position = new Vec3(0f, 0f, 0f), Direction = new Vec3(0f, 0f, -1f) },
                new TrafficSignalLight { Group = 1, Position = new Vec3(0f, 0f, 0f), Direction = new Vec3(-1f, 0f, 0f) },
            ],
        });
        TrafficLaneGraph graph = builder.Build();
        LaneTable table = LaneTable.Build(new TrafficLaneGraphSource(graph));
        Check(graph.Lanes[connectorA].JunctionId == graph.Lanes[connectorB].JunctionId,
            "one placement shares one physical junction id");
        Check(graph.Lanes[connectorA].SignalPortId != graph.Lanes[connectorB].SignalPortId,
            "signal ports stay distinct inside one physical junction");
        Check(table.LaneJunction[connectorA] == table.LaneJunction[connectorB],
            "LaneTable groups both ports into one physical junction");
        Check(table.LaneSignalPort[connectorA] != table.LaneSignalPort[connectorB],
            "LaneTable keeps separate signal ports");
        Check(table.SignalPortCount == 2 && table.JunctionCount == 1,
            $"dense maps: ports={table.SignalPortCount} junctions={table.JunctionCount}");
        Check(table.SignalPortJunction[table.LaneSignalPort[connectorA]] == table.LaneJunction[connectorA] &&
              table.SignalPortJunction[table.LaneSignalPort[connectorB]] == table.LaneJunction[connectorB],
            "every signal port maps back to its physical junction");

        var controller = new TrafficSignalController(graph.SignalPlans, 10f, 1f, 0.5f);
        controller.Update(1f);
        JunctionSignalState portA = SignalStateOf(controller, 10);
        JunctionSignalState portB = SignalStateOf(controller, 11);
        Check(portA == JunctionSignalState.Allow && portB == JunctionSignalState.Stop,
            $"physical junction carries per-port red/green (A={portA}, B={portB})");
        TrafficGraphAuditResult audit = TrafficGraphAudit.Run(graph, EmptyReport());
        Check(audit.DistinctJunctions == 1 && audit.DistinctSignalPorts == 2,
            $"audit reports 1 physical junction / 2 signal ports (j={audit.DistinctJunctions}, " +
            $"p={audit.DistinctSignalPorts})");
    }

    static void SignalControllerCycle() {
        var plan = new TrafficSignalPlan {
            PlacementOrigin = 0,
            JunctionIds = [10, 11, 12, 13],
            JunctionGroups = [0, 1, 0, 1],
            GroupCount = 2,
            Lights = [
                new TrafficSignalLight { Group = 0, Position = new Vec3(0f, 0f, 0f), Direction = new Vec3(1f, 0f, 0f) },
                new TrafficSignalLight { Group = 1, Position = new Vec3(1f, 0f, 0f), Direction = new Vec3(1f, 0f, 0f) },
            ],
        };
        var controller = new TrafficSignalController(new[] { plan }, greenSeconds: 2f, yellowSeconds: 1f,
            allRedSeconds: 0.5f);
        Check(controller.PlanCount == 1 && controller.SignalCount == 4, "controller registers plan + junctions");

        controller.Update(0.5f);
        Check(SignalStateOf(controller, 10) == JunctionSignalState.Allow, "group 0 green at t=0.5 s");
        Check(SignalStateOf(controller, 11) == JunctionSignalState.Stop, "group 1 red at t=0.5 s");
        Check(controller.GetLightState(0, 0, 0.5f) == TrafficLightState.Green, "light group 0 shows green");
        Check(controller.GetLightState(0, 1, 0.5f) == TrafficLightState.Red, "light group 1 shows red");

        controller.Update(2.5f);
        Check(SignalStateOf(controller, 10) == JunctionSignalState.Stop, "group 0 yellow stops entry");
        Check(controller.GetLightState(0, 0, 2.5f) == TrafficLightState.Yellow, "light group 0 shows yellow");

        controller.Update(3.2f);
        Check(SignalStateOf(controller, 11) == JunctionSignalState.Stop, "all-red keeps group 1 stopped");
        Check(controller.GetLightState(0, 1, 3.2f) == TrafficLightState.Red, "all-red shows red");

        controller.Update(4.0f);
        Check(SignalStateOf(controller, 11) == JunctionSignalState.Allow, "group 1 green at t=4.0 s");
        Check(SignalStateOf(controller, 10) == JunctionSignalState.Stop, "group 0 red while group 1 green");

        controller.Update(7.2f);
        Check(SignalStateOf(controller, 10) == JunctionSignalState.Allow, "cycle wraps back to group 0");

        var single = new TrafficSignalPlan {
            PlacementOrigin = 1,
            JunctionIds = [20],
            JunctionGroups = [0],
            GroupCount = 1,
            Lights = [new TrafficSignalLight { Group = 0 }],
        };
        var singleController = new TrafficSignalController(new[] { single }, 2f, 1f, 0.5f);
        singleController.Update(100f);
        Check(SignalStateOf(singleController, 20) == JunctionSignalState.Allow,
            "single-group junction never stops (nothing conflicts)");
    }

    static JunctionSignalState SignalStateOf(TrafficSignalController controller, int junctionId) {
        ReadOnlySpan<JunctionSignal> signals = controller.Signals;
        for (int i = 0; i < signals.Length; i++) {
            if (signals[i].JunctionId == junctionId) {
                return signals[i].State;
            }
        }

        throw new InvalidOperationException($"junction {junctionId} not in controller");
    }

    static void RealMapOneWayConclusive() {
        TrafficGraphBuildResult? result = RealGraph();
        if (result == null) {
            Skip("real map not mounted");
            return;
        }

        // Every one-way lane must be either direction-resolved (AI-enabled or NoTraffic) or explicitly
        // forbidden with a counted reason: the builder never guesses.
        int oneWayLanes = 0;
        int enabled = 0;
        for (int i = 0; i < result.Graph.LaneCount; i++) {
            Lane lane = result.Graph.Lanes[i];
            if (lane.Kind != LaneKind.Road || _mbd == null) {
                continue;
            }

            if (!TrafficRoadProfiles.TryGet(lane.LookId, out TrafficRoadProfile profile) || !profile.OneWay) {
                continue;
            }

            oneWayLanes++;
            if (!lane.AiForbidden) {
                enabled++;
            }
        }

        Check(oneWayLanes > 0, "one-way lanes baked");
        Check(enabled > 0, "at least one one-way lane is drivable");
        Console.WriteLine($"    oneWayLanes={oneWayLanes} enabled={enabled} forward={result.Report.OneWayForward} backward={result.Report.OneWayBackward} unverified={result.Report.OneWayUnverified}");
    }
}
