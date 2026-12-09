using System;
using System.Collections.Generic;

namespace BusDriver.Core.traffic.graph;

/// <summary>Diagnostics produced by <see cref="TrafficGraphBuilder"/> (impl-plan §4 audit evidence).</summary>
public sealed class TrafficGraphBuildReport {
    public int MapNodes;
    public int Roads;
    public int RoadsWithProfile;
    public int RoadsWithoutProfile;
    public int DegenerateRoads;
    public int RoadLanes;
    public int ConnectorLanes;
    public int TotalLanes;
    public int TotalSamples;
    public int ZeroLengthLanes;
    public int Prefabs;
    public int PrefabPlacements;
    public int MissingPdd;
    public int InvalidMapping;
    public int ConnectorCurves;
    public int DuplicateConnectors;
    public int UnmatchedPorts;
    public int AmbiguousPorts;
    /// <summary>Offset road lanes whose inner edge folded back through itself (lane disabled).</summary>
    public int OffsetCurveFoldbacks;
    public int ContinuationLinks;
    public int AmbiguousContinuations;
    public int ForbiddenRoadLanes;
    public int ForbiddenConnectorLanes;
    public int OneWayForward;
    public int OneWayBackward;
    public int OneWayUnverified;
    public int OneWayAmbiguous;
    public int SpatialCells;

    // Forbidden reason breakdown (impl-plan §4: every disabled lane must have a counted reason).
    public int ForbiddenByTerrain;
    public int ForbiddenByNoTraffic;
    public int ForbiddenByOneWayUnverified;
    public int ForbiddenByOther;
    public int ConnectorForbiddenNoPort;
    public int ConnectorForbiddenContinuationAmbiguous;
    public int ConnectorForbiddenPropagated;
    public int ConnectorForbiddenDuplicate;
    public int ConnectorForbiddenOther;

    /// <summary>Prefab placements that produced a traffic-signal plan (PDD light records present).</summary>
    public int SignalPlans;

    /// <summary>Traffic-light heads placed by the plans (world-space light records).</summary>
    public int SignalLights;

    /// <summary>Signalised junctions (prefab port nodes) covered by the plans.</summary>
    public int SignalJunctions;

    /// <summary>Distinct dense signal-port ids carried by entry connector lanes.</summary>
    public int SignalPorts;

    /// <summary>Largest number of phase groups on one plan (authored 0/2/4 → 1..3).</summary>
    public int SignalMaxGroups;

    /// <summary>Plans whose authored phase ids were sparse and got compressed to a dense 0..K-1 range.</summary>
    public int SignalGroupCompressions;

    /// <summary>Prefab ports whose incoming lane curves disagree on the authored lightTime phase group.</summary>
    public int SignalPortGroupConflicts;

    /// <summary>Light heads that could not be matched to any signalised port (never silently dropped).</summary>
    public int SignalUnmatchedLights;

    /// <summary>Distinct physical junctions (dense ids) carried by connector lanes.</summary>
    public int Junctions;

    /// <summary>Most connector lanes that share one junction id (whole-junction mutex contention bound).</summary>
    public int MaxJunctionLanes;

    /// <summary>Connector lanes that carry no junction id (interior prefab lanes: no port start node).</summary>
    public int ConnectorsWithoutJunction;

    /// <summary>Interior connector lanes that received a junction id by propagating along connector chains.</summary>
    public int InteriorConnectorsMarked;

    /// <summary>
    /// Interior connector lanes reached from two different junction ids (an interior segment shared by more
    /// than one port node). Assigned deterministically to the first id seen (lowest lane id) and counted
    /// here — the ambiguity is never resolved by picking a "better looking" match.
    /// </summary>
    public int AmbiguousInteriorJunctions;

    /// <summary>
    /// Connector lanes still without a junction id after propagation because no marked entry connector
    /// reaches them along the connector chains.
    /// </summary>
    public int InteriorConnectorsUnresolved;

    /// <summary>
    /// Successor links dropped because the successor start was not geometrically continuous with the
    /// predecessor end (&gt; <see cref="TrafficGraphBuilder.LinkContinuityTolerance"/>). Such links must never
    /// be kept silently: P2 projects occupancy across segments assuming end == successor start.
    /// </summary>
    public int BrokenLinksDropped;

    /// <summary>Largest end-to-start gap among the dropped (broken) successor links (m).</summary>
    public float BrokenLinkMaxGap;

    /// <summary>AI-enabled road lanes per road look id (index = look id).</summary>
    public readonly int[] LanesPerLook = new int[TrafficRoadProfiles.All.Length];

    /// <summary>AI-forbidden road lanes per road look id (index = look id).</summary>
    public readonly int[] ForbiddenLanesPerLook = new int[TrafficRoadProfiles.All.Length];

    /// <summary>Roads seen per road look id (index = look id).</summary>
    public readonly int[] RoadsPerLook = new int[TrafficRoadProfiles.All.Length];

    /// <summary>Human-readable examples for the audit command (bounded).</summary>
    public readonly List<string> Examples = new();

    /// <summary>
    /// One-way direction evidence lines (bounded): per one-way road the port laterals/directions seen at
    /// each end node plus the two hypothesis scores. Printed by <c>--traffic-graph-audit oneway</c>.
    /// </summary>
    public readonly List<string> OneWayDiagnostics = new();

    public void AddOneWayDiagnostic(string text) {
        if (OneWayDiagnostics.Count < 400) {
            OneWayDiagnostics.Add(text);
        }
    }

    public void AddExample(string text) {
        if (Examples.Count < 24) {
            Examples.Add(text);
        }
    }

    public void Print() {
        Console.WriteLine($"nodes={MapNodes} roads={Roads} roadsWithProfile={RoadsWithProfile} roadsWithoutProfile={RoadsWithoutProfile} degenerateRoads={DegenerateRoads}");
        Console.WriteLine($"prefabs={Prefabs} placements={PrefabPlacements} missingPdd={MissingPdd} invalidMapping={InvalidMapping} connectorCurves={ConnectorCurves}");
        Console.WriteLine($"lanes road={RoadLanes} connector={ConnectorLanes} total={TotalLanes} samples={TotalSamples} zeroLength={ZeroLengthLanes} spatialCells={SpatialCells}");
        Console.WriteLine($"forbidden road={ForbiddenRoadLanes} connector={ForbiddenConnectorLanes}");
        Console.WriteLine($"  forbiddenReason road: terrain={ForbiddenByTerrain} noTraffic={ForbiddenByNoTraffic} " +
                          $"oneWayUnverified={ForbiddenByOneWayUnverified} other={ForbiddenByOther}");
        Console.WriteLine($"  forbiddenReason connector: noPort={ConnectorForbiddenNoPort} " +
                          $"continuationAmbiguous={ConnectorForbiddenContinuationAmbiguous} propagated={ConnectorForbiddenPropagated} " +
                          $"duplicate={ConnectorForbiddenDuplicate} other={ConnectorForbiddenOther}");
        Console.WriteLine($"ports unmatched={UnmatchedPorts} ambiguous={AmbiguousPorts} duplicateConnectors={DuplicateConnectors} continuations={ContinuationLinks} ambiguousContinuations={AmbiguousContinuations} offsetFoldbacks={OffsetCurveFoldbacks}");
        Console.WriteLine($"oneWay forward={OneWayForward} backward={OneWayBackward} unverified={OneWayUnverified} ambiguous={OneWayAmbiguous}");
        Console.WriteLine($"junctions={Junctions} maxJunctionLanes={MaxJunctionLanes} connectorsWithoutJunction={ConnectorsWithoutJunction}");
        Console.WriteLine($"signals plans={SignalPlans} junctions={SignalJunctions} lights={SignalLights} " +
                          $"ports={SignalPorts} maxGroups={SignalMaxGroups} " +
                          $"compressed={SignalGroupCompressions} groupConflicts={SignalPortGroupConflicts} " +
                          $"unmatchedLights={SignalUnmatchedLights}");
        Console.WriteLine($"junctionInterior propagated={InteriorConnectorsMarked} ambiguous={AmbiguousInteriorJunctions} unresolved={InteriorConnectorsUnresolved}");
        Console.WriteLine($"linkContinuity brokenLinksDropped={BrokenLinksDropped} brokenLinkMaxGap={BrokenLinkMaxGap:F2}");
        for (int i = 0; i < LanesPerLook.Length; i++) {
            if (RoadsPerLook[i] > 0 || LanesPerLook[i] > 0 || ForbiddenLanesPerLook[i] > 0) {
                TrafficRoadProfiles.TryGet((uint)i, out var profile);
                int expected = profile.LanesPerSide == 0
                    ? 0
                    : RoadsPerLook[i] * profile.LanesPerSide * 2;
                Console.WriteLine($"  look {i,2} {profile.Notes,-20} roads={RoadsPerLook[i],4} " +
                                  $"expected={expected,5} enabled={LanesPerLook[i],5} forbidden={ForbiddenLanesPerLook[i],4} verified={profile.Verified}");
            }
        }

        for (int i = 0; i < Examples.Count; i++) {
            Console.WriteLine("  ! " + Examples[i]);
        }
    }
}

/// <summary>Bake result: the immutable graph plus its build report.</summary>
public sealed class TrafficGraphBuildResult {
    public TrafficGraphBuildResult(TrafficLaneGraph graph, TrafficGraphBuildReport report) {
        Graph = graph;
        Report = report;
    }

    public TrafficLaneGraph Graph { get; }
    public TrafficGraphBuildReport Report { get; }
}
