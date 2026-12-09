using System;
using System.Collections.Generic;

namespace BusDriver.Core.traffic.graph;

/// <summary>Result of <see cref="TrafficGraphAudit"/> (impl-plan §3/§4 audit gate).</summary>
public sealed class TrafficGraphAuditResult {
    public bool Pass;
    public int Lanes;
    public int RoadLanes;
    public int ConnectorLanes;
    public int ForbiddenLanes;
    public int WeakComponents;
    public int EmptyComponents;
    public int DeadEndLanes;
    public int ConnectorLanesWithoutEdges;
    public int BadSampleOrder;
    public int NonFiniteSamples;
    public int NonUnitForwards;
    public int OutOfRangeEdges;
    public int SelfLoops;
    public int AsymmetricEdges;
    public int UnfindableLanes;
    public int AmbiguousOrUnmatchedEnabled;

    // Geometry consistency (task-11): sample forwards must agree with the direction of travel, and every
    // enabled successor link must be geometrically continuous (end == successor start within tolerance).
    public int OpposedSampleSteps;
    public int SuccessorLinks;
    public int BrokenSuccessorLinks;
    public float SuccessorGapP50;
    public float SuccessorGapP95;
    public float SuccessorGapMax;

    // Junction identity (P2 whole-junction mutex key): road lanes must be -1, connectors carry the dense
    // id of the physical junction they depart from.
    public int DistinctJunctions;
    public int MaxJunctionLanes;
    public int ConnectorsWithoutJunction;
    public int ConnectorsWithJunctionId;
    public int InteriorConnectorSegments;
    public int UnmarkedInteriorSegments;
    public int JunctionsWithUnmarkedInteriorSegments;

    // Signal-port identity: entry connectors carry a dense port id (light gating), interior connectors
    // and road lanes must not.
    public int DistinctSignalPorts;
    public int ConnectorsWithSignalPort;
    public int SignalPortsWithoutJunction;

    // Coverage / usability evidence for P4 (impl-plan §3).
    public int EnabledLanes;
    public int LargestComponentLanes;
    public int LargestNonEmptyComponentLanes;
    public float LargestNonEmptyComponentShare;
    public int ForbiddenDeadEndLanes;
    public int SpawnableLanes;
    public readonly int[] SpawnableLanesPerLook = new int[TrafficRoadProfiles.All.Length];
    public readonly List<string> Failures = new();

    public void Fail(string message) {
        if (Failures.Count < 24) {
            Failures.Add(message);
        }

        Pass = false;
    }

    public void Print() {
        Console.WriteLine("-- audit --");
        Console.WriteLine($"lanes={Lanes} road={RoadLanes} connector={ConnectorLanes} forbidden={ForbiddenLanes}");
        Console.WriteLine($"weakComponents={WeakComponents} emptyComponents={EmptyComponents} deadEndLanes={DeadEndLanes} connectorsWithoutEdges={ConnectorLanesWithoutEdges}");
        Console.WriteLine($"badSampleOrder={BadSampleOrder} nonFiniteSamples={NonFiniteSamples} nonUnitForwards={NonUnitForwards}");
        Console.WriteLine($"outOfRangeEdges={OutOfRangeEdges} selfLoops={SelfLoops} asymmetricEdges={AsymmetricEdges} unfindableLanes={UnfindableLanes}");
        Console.WriteLine($"ambiguousOrUnmatchedEnabled={AmbiguousOrUnmatchedEnabled}");
        Console.WriteLine($"sampleForwardOpposed={OpposedSampleSteps} successorLinks={SuccessorLinks} " +
                          $"brokenSuccessorLinks={BrokenSuccessorLinks} successorGapP50={SuccessorGapP50:F3} " +
                          $"successorGapP95={SuccessorGapP95:F3} successorGapMax={SuccessorGapMax:F3}");
        Console.WriteLine($"distinctJunctions={DistinctJunctions} maxJunctionLanes={MaxJunctionLanes} connectorsWithoutJunction={ConnectorsWithoutJunction}");
        Console.WriteLine($"junctionInterior connectorWithJunctionId={ConnectorsWithJunctionId} " +
                          $"interiorSegments={InteriorConnectorSegments} unmarkedInterior={UnmarkedInteriorSegments} " +
                          $"junctionsWithUnmarkedInterior={JunctionsWithUnmarkedInteriorSegments}");
        Console.WriteLine($"signalPorts distinct={DistinctSignalPorts} connectors={ConnectorsWithSignalPort} " +
                          $"withoutJunction={SignalPortsWithoutJunction}");
        Console.WriteLine($"enabledLanes={EnabledLanes} largestComponent={LargestComponentLanes} " +
                          $"largestNonEmptyComponent={LargestNonEmptyComponentLanes} ({LargestNonEmptyComponentShare:P1} of lanes) " +
                          $"forbiddenDeadEnds={ForbiddenDeadEndLanes} spawnableLanes={SpawnableLanes}");
        for (int i = 0; i < SpawnableLanesPerLook.Length; i++) {
            if (SpawnableLanesPerLook[i] > 0) {
                Console.WriteLine($"  spawnable look {i,2}: {SpawnableLanesPerLook[i]}");
            }
        }
        for (int i = 0; i < Failures.Count; i++) {
            Console.WriteLine("  ! " + Failures[i]);
        }
    }
}

/// <summary>
/// Structural audit of a baked lane graph. Hard failures are exactly the invariants the P1 gate forbids:
/// broken sample tables, broken CSR symmetry, edges out of range, lanes the spatial index cannot find,
/// and connectors that lost their ports yet stayed AI-enabled (silent ambiguity).
/// </summary>
public static class TrafficGraphAudit {
    /// <summary>P4 spawn rule: a lane shorter than this is not used as a random spawn point (m).</summary>
    public const float SpawnMinLength = 30f;

    public static TrafficGraphAuditResult Run(TrafficLaneGraph graph, TrafficGraphBuildReport report) {
        ArgumentNullException.ThrowIfNull(graph);
        var result = new TrafficGraphAuditResult { Pass = true, Lanes = graph.LaneCount };
        var junctionLaneCounts = new Dictionary<int, int>();
        var signalPorts = new HashSet<int>();
        var unmarkedInteriorJunctions = new HashSet<int>();        ReadOnlySpan<Lane> lanes = graph.Lanes;
        ReadOnlySpan<LaneSample> samples = graph.Samples;
        ReadOnlySpan<int> successors = graph.Successors;
        ReadOnlySpan<int> predecessors = graph.Predecessors;
        var successorGaps = new List<float>();

        for (int i = 0; i < lanes.Length; i++) {
            ref readonly Lane lane = ref lanes[i];
            if (lane.Kind == LaneKind.Road) {
                result.RoadLanes++;
            } else {
                result.ConnectorLanes++;
            }

            if (lane.AiForbidden) {
                result.ForbiddenLanes++;
            } else {
                result.EnabledLanes++;
            }

            if (lane.Kind == LaneKind.Connector) {
                if (lane.JunctionId >= 0) {
                    result.ConnectorsWithJunctionId++;
                    junctionLaneCounts.TryGetValue(lane.JunctionId, out int junctionLaneCount);
                    junctionLaneCounts[lane.JunctionId] = junctionLaneCount + 1;
                } else {
                    result.ConnectorsWithoutJunction++;
                }
            } else if (lane.JunctionId >= 0) {
                result.Fail($"road lane {i}: JunctionId {lane.JunctionId} must be -1");
            }

            if (lane.SignalPortId >= 0) {
                if (lane.Kind != LaneKind.Connector) {
                    result.Fail($"road lane {i}: SignalPortId {lane.SignalPortId} must be -1");
                } else {
                    result.ConnectorsWithSignalPort++;
                    signalPorts.Add(lane.SignalPortId);
                    if (lane.JunctionId < 0) {
                        result.SignalPortsWithoutJunction++;
                    }
                }
            }

            if (!(lane.Length > 0f) || !float.IsFinite(lane.Length)) {
                result.Fail($"lane {i}: invalid length {lane.Length}");
            }

            if (lane.SampleCount < 2 || lane.FirstSample < 0 || lane.FirstSample + lane.SampleCount > samples.Length) {
                result.Fail($"lane {i}: sample range [{lane.FirstSample},{lane.SampleCount}] out of bounds");
                continue;
            }

            float previousS = -1f;
            for (int s = lane.FirstSample; s < lane.FirstSample + lane.SampleCount; s++) {
                ref readonly LaneSample sample = ref samples[s];
                if (!GraphMath.IsFinite(sample.Position) || !GraphMath.IsFinite(sample.Forward)) {
                    result.NonFiniteSamples++;
                }

                float length = GraphMath.Length(sample.Forward);
                if (MathF.Abs(length - 1f) > 1e-3f) {
                    result.NonUnitForwards++;
                }

                if (s > lane.FirstSample && !(sample.S > previousS)) {
                    result.BadSampleOrder++;
                }

                previousS = sample.S;
            }

            if (MathF.Abs(previousS - lane.Length) > 1e-3f) {
                result.Fail($"lane {i}: last sample S {previousS:F3} != length {lane.Length:F3}");
            }

            // Forward/position agreement: sample forwards must point along increasing S (task-11 defect A).
            for (int s = lane.FirstSample; s + 1 < lane.FirstSample + lane.SampleCount; s++) {
                Vec3 step = GraphMath.Sub(samples[s + 1].Position, samples[s].Position);
                float stepLength = GraphMath.Length(step);
                if (stepLength <= GraphMath.Epsilon) {
                    continue;
                }

                Vec3 stepDirection = GraphMath.Mul(step, 1f / stepLength);
                if (GraphMath.Dot(stepDirection, samples[s].Forward) <= 0f
                    && GraphMath.Dot(stepDirection, samples[s + 1].Forward) <= 0f) {
                    result.OpposedSampleSteps++;
                }
            }

            if (lane.SuccessorStart < 0 || lane.SuccessorStart + lane.SuccessorCount > successors.Length
                || lane.PredecessorStart < 0 || lane.PredecessorStart + lane.PredecessorCount > predecessors.Length) {
                result.Fail($"lane {i}: CSR slice out of bounds");
                continue;
            }

            for (int s = 0; s < lane.SuccessorCount; s++) {
                int next = successors[lane.SuccessorStart + s];
                if ((uint)next >= (uint)lanes.Length) {
                    result.OutOfRangeEdges++;
                } else if (next == i) {
                    result.SelfLoops++;
                } else {
                    // Geometric continuity: P2 assumes predecessor end == successor start (task-11 defect B).
                    ref readonly Lane nextLane = ref lanes[next];
                    if (nextLane.SampleCount > 0) {
                        Vec3 end = samples[lane.FirstSample + lane.SampleCount - 1].Position;
                        Vec3 start = samples[nextLane.FirstSample].Position;
                        float gap = GraphMath.Length(GraphMath.Sub(start, end));
                        result.SuccessorLinks++;
                        successorGaps.Add(gap);
                        if (gap > result.SuccessorGapMax) {
                            result.SuccessorGapMax = gap;
                        }

                        if (gap > TrafficGraphBuilder.LinkContinuityTolerance) {
                            result.BrokenSuccessorLinks++;
                        }
                    }
                }
            }

            bool interiorConnector = false;
            for (int p = 0; p < lane.PredecessorCount; p++) {
                int previous = predecessors[lane.PredecessorStart + p];
                if ((uint)previous >= (uint)lanes.Length) {
                    result.OutOfRangeEdges++;
                    continue;
                }

                if (lane.Kind == LaneKind.Connector && lanes[previous].Kind == LaneKind.Connector) {
                    interiorConnector = true;
                    if (lane.JunctionId < 0) {
                        int inherited = lanes[previous].JunctionId;
                        if (inherited >= 0) {
                            unmarkedInteriorJunctions.Add(inherited);
                        }
                    }
                }
            }

            // Defect C: every connector segment reachable from inside a junction footprint must carry the id,
            // otherwise the P2 whole-junction mutex cannot see vehicles on merged interior geometry.
            if (interiorConnector) {
                result.InteriorConnectorSegments++;
                if (lane.JunctionId < 0) {
                    result.UnmarkedInteriorSegments++;
                }
            }

            if (lane.Kind == LaneKind.Connector && lane.SuccessorCount == 0 && lane.PredecessorCount == 0) {
                result.ConnectorLanesWithoutEdges++;
                if (!lane.AiForbidden) {
                    result.AmbiguousOrUnmatchedEnabled++;
                    result.Fail($"connector {i}: no edges but AI-enabled");
                }
            }
        }

        // CSR symmetry: every successor edge must be mirrored in the predecessor list.
        for (int i = 0; i < lanes.Length; i++) {
            ref readonly Lane lane = ref lanes[i];
            for (int s = 0; s < lane.SuccessorCount; s++) {
                int next = successors[lane.SuccessorStart + s];
                if ((uint)next >= (uint)lanes.Length) {
                    continue;
                }

                if (!Contains(predecessors, lanes[next], i)) {
                    result.AsymmetricEdges++;
                }
            }
        }

        if (result.AsymmetricEdges > 0) {
            result.Fail($"CSR asymmetry on {result.AsymmetricEdges} edges");
        }

        if (result.OutOfRangeEdges > 0) {
            result.Fail($"{result.OutOfRangeEdges} successor edges out of range");
        }

        if (result.SelfLoops > 0) {
            result.Fail($"{result.SelfLoops} self loops");
        }

        if (result.NonFiniteSamples > 0 || result.BadSampleOrder > 0 || result.NonUnitForwards > 0) {
            result.Fail($"sample tables: nonFinite={result.NonFiniteSamples} order={result.BadSampleOrder} nonUnit={result.NonUnitForwards}");
        }

        if (successorGaps.Count > 0) {
            successorGaps.Sort();
            result.SuccessorGapP50 = successorGaps[(int)MathF.Floor(0.5f * (successorGaps.Count - 1))];
            result.SuccessorGapP95 = successorGaps[(int)MathF.Ceiling(0.95f * (successorGaps.Count - 1))];
        }

        if (result.OpposedSampleSteps > 0) {
            result.Fail($"{result.OpposedSampleSteps} sample steps oppose their forwards");
        }

        if (result.BrokenSuccessorLinks > 0) {
            result.Fail($"{result.BrokenSuccessorLinks} successor links are geometrically discontinuous");
        }

        // Weak components over undirected edges; count components without any AI-enabled lane.
        int[] component = new int[lanes.Length];
        for (int i = 0; i < component.Length; i++) {
            component[i] = -1;
        }

        var queue = new Queue<int>();
        int componentCount = 0;
        var enabled = new bool[lanes.Length];
        for (int i = 0; i < lanes.Length; i++) {
            enabled[i] = !lanes[i].AiForbidden;
        }

        for (int i = 0; i < lanes.Length; i++) {
            if (component[i] >= 0) {
                continue;
            }

            bool hasEnabled = false;
            queue.Enqueue(i);
            component[i] = componentCount;
            while (queue.Count > 0) {
                int current = queue.Dequeue();
                if (enabled[current]) {
                    hasEnabled = true;
                }

                ref readonly Lane lane = ref lanes[current];
                for (int s = 0; s < lane.SuccessorCount; s++) {
                    int next = successors[lane.SuccessorStart + s];
                    if ((uint)next < (uint)lanes.Length && component[next] < 0) {
                        component[next] = componentCount;
                        queue.Enqueue(next);
                    }
                }

                for (int p = 0; p < lane.PredecessorCount; p++) {
                    int previous = predecessors[lane.PredecessorStart + p];
                    if ((uint)previous < (uint)lanes.Length && component[previous] < 0) {
                        component[previous] = componentCount;
                        queue.Enqueue(previous);
                    }
                }
            }

            componentCount++;
            if (!hasEnabled) {
                result.EmptyComponents++;
            }
        }

        result.WeakComponents = componentCount;

        var componentSizes = new int[componentCount];
        var componentEnabled = new bool[componentCount];
        for (int i = 0; i < lanes.Length; i++) {
            int c = component[i];
            componentSizes[c]++;
            if (!lanes[i].AiForbidden) {
                componentEnabled[c] = true;
            }
        }

        for (int c = 0; c < componentCount; c++) {
            if (componentSizes[c] > result.LargestComponentLanes) {
                result.LargestComponentLanes = componentSizes[c];
            }

            if (componentEnabled[c] && componentSizes[c] > result.LargestNonEmptyComponentLanes) {
                result.LargestNonEmptyComponentLanes = componentSizes[c];
            }
        }

        result.LargestNonEmptyComponentShare = lanes.Length == 0
            ? 0f
            : result.LargestNonEmptyComponentLanes / (float)lanes.Length;

        // Dead ends and P4 spawn candidates: an enabled lane with an enabled successor and >= 30 m length.
        for (int i = 0; i < lanes.Length; i++) {
            ref readonly Lane lane = ref lanes[i];
            if (lane.SuccessorCount == 0) {
                if (lane.AiForbidden) {
                    result.ForbiddenDeadEndLanes++;
                } else {
                    result.DeadEndLanes++;
                }

                continue;
            }

            if (lane.AiForbidden || lane.Length < SpawnMinLength) {
                continue;
            }

            bool hasEnabledSuccessor = false;
            for (int s = 0; s < lane.SuccessorCount; s++) {
                int next = successors[lane.SuccessorStart + s];
                if ((uint)next < (uint)lanes.Length && !lanes[next].AiForbidden) {
                    hasEnabledSuccessor = true;
                    break;
                }
            }

            if (!hasEnabledSuccessor) {
                continue;
            }

            result.SpawnableLanes++;
            if (lane.Kind == LaneKind.Road && lane.LookId < (uint)result.SpawnableLanesPerLook.Length) {
                result.SpawnableLanesPerLook[lane.LookId]++;
            }
        }

        // Spatial index coverage: every lane must be findable from its own middle sample.
        for (int i = 0; i < lanes.Length; i++) {
            ref readonly Lane lane = ref lanes[i];
            if (lane.SampleCount == 0) {
                continue;
            }

            LaneSample middle = samples[lane.FirstSample + lane.SampleCount / 2];
            int found = graph.FindNearestLane(middle.Position, 2f);
            if (found < 0) {
                result.UnfindableLanes++;
            }
        }

        if (result.UnfindableLanes > 0) {
            result.Fail($"{result.UnfindableLanes} lanes not found by the spatial index");
        }

        if (result.AmbiguousOrUnmatchedEnabled > 0) {
            result.Fail($"{result.AmbiguousOrUnmatchedEnabled} connectors without ports stayed AI-enabled");
        }

        if (report.AmbiguousPorts > 0 && result.Failures.Count > 0) {
            result.Fail($"build reported {report.AmbiguousPorts} ambiguous ports");
        }

        if (graph.RecomputeVersion() != graph.Version) {
            result.Fail($"graph version {graph.Version} does not cover its content " +
                        $"(recomputed {graph.RecomputeVersion()}); stale-change detector");
        }

        // Exact build-report ↔ baked-graph reconciliation (only when the caller supplied a real bake report;
        // synthetic fixtures pass an empty report).
        if (report.TotalLanes > 0) {
            if (report.TotalLanes != graph.LaneCount) {
                result.Fail($"build report lanes={report.TotalLanes} != graph {graph.LaneCount}");
            }
            if (report.TotalSamples != samples.Length) {
                result.Fail($"build report samples={report.TotalSamples} != graph {samples.Length}");
            }
            if (report.RoadLanes != result.RoadLanes) {
                result.Fail($"build report roadLanes={report.RoadLanes} != graph {result.RoadLanes}");
            }
            if (report.ConnectorLanes != result.ConnectorLanes) {
                result.Fail($"build report connectorLanes={report.ConnectorLanes} != graph {result.ConnectorLanes}");
            }
            if (report.ForbiddenRoadLanes + report.ForbiddenConnectorLanes != result.ForbiddenLanes) {
                result.Fail($"build report forbidden={report.ForbiddenRoadLanes + report.ForbiddenConnectorLanes} " +
                            $"!= graph {result.ForbiddenLanes}");
            }
            if (report.AmbiguousInteriorJunctions != 0 || report.InteriorConnectorsUnresolved != 0) {
                result.Fail($"build left {report.AmbiguousInteriorJunctions} ambiguous / " +
                            $"{report.InteriorConnectorsUnresolved} unresolved interior connectors");
            }
            if (report.SignalPlans != graph.SignalPlans.Length) {
                result.Fail($"build report signalPlans={report.SignalPlans} != graph {graph.SignalPlans.Length}");
            }
            int lightTotal = 0;
            int portTotal = 0;
            for (int p = 0; p < graph.SignalPlans.Length; p++) {
                TrafficSignalPlan plan = graph.SignalPlans[p];
                lightTotal += plan.Lights.Length;
                portTotal += plan.SignalPortIds.Length;
                if (plan.GroupCount <= 0) {
                    result.Fail($"signal plan {p}: GroupCount {plan.GroupCount} must be > 0");
                }
                for (int i = 0; i < plan.JunctionGroups.Length; i++) {
                    int group = plan.JunctionGroups[i];
                    if (group < 0 || group >= plan.GroupCount) {
                        result.Fail($"signal plan {p}: port group {group} outside [0,{plan.GroupCount})");
                    }
                    if (!signalPorts.Contains(plan.SignalPortIds[i])) {
                        result.Fail($"signal plan {p}: port {plan.SignalPortIds[i]} has no connector lane");
                    }
                }
                for (int i = 0; i < plan.Lights.Length; i++) {
                    int group = plan.Lights[i].Group;
                    if (group < 0 || group >= plan.GroupCount) {
                        result.Fail($"signal plan {p}: light group {group} outside [0,{plan.GroupCount})");
                    }
                }
            }
            if (lightTotal != report.SignalLights) {
                result.Fail($"build report signalLights={report.SignalLights} != graph {lightTotal}");
            }
            if (portTotal != report.SignalJunctions) {
                result.Fail($"build report signalJunctions={report.SignalJunctions} != graph {portTotal}");
            }
        }

        result.DistinctJunctions = junctionLaneCounts.Count;
        result.DistinctSignalPorts = signalPorts.Count;
        if (result.SignalPortsWithoutJunction > 0) {
            result.Fail($"{result.SignalPortsWithoutJunction} signal ports have no physical junction");
        }
        if (report.SignalPorts > 0 && report.SignalPorts != result.DistinctSignalPorts) {
            result.Fail($"build report signal ports={report.SignalPorts} != graph {result.DistinctSignalPorts}");
        }
        result.JunctionsWithUnmarkedInteriorSegments = unmarkedInteriorJunctions.Count;
        foreach (int junctionLaneCount in junctionLaneCounts.Values) {
            if (junctionLaneCount > result.MaxJunctionLanes) {
                result.MaxJunctionLanes = junctionLaneCount;
            }
        }

        if (report.Junctions > 0 && report.Junctions != result.DistinctJunctions) {
            result.Fail($"build report junctions={report.Junctions} != graph distinct junctions={result.DistinctJunctions}");
        }

        if (report.MaxJunctionLanes > 0 && report.MaxJunctionLanes != result.MaxJunctionLanes) {
            result.Fail($"build report maxJunctionLanes={report.MaxJunctionLanes} != graph {result.MaxJunctionLanes}");
        }

        if (result.UnmarkedInteriorSegments > 0) {
            result.Fail($"{result.UnmarkedInteriorSegments} interior connector segments carry no junction id " +
                        $"(junctions={result.JunctionsWithUnmarkedInteriorSegments}, " +
                        $"ambiguous={report.AmbiguousInteriorJunctions}, unresolved={report.InteriorConnectorsUnresolved})");
        }

        if (result.ConnectorsWithoutJunction != report.ConnectorsWithoutJunction) {
            result.Fail($"build report connectorsWithoutJunction={report.ConnectorsWithoutJunction} != graph {result.ConnectorsWithoutJunction}");
        }

        return result;
    }

    static bool Contains(ReadOnlySpan<int> values, in Lane lane, int value) {
        for (int i = 0; i < lane.PredecessorCount; i++) {
            if (values[lane.PredecessorStart + i] == value) {
                return true;
            }
        }

        return false;
    }
}
