using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using BusDriver.Core.fs;

namespace BusDriver.Core.traffic.graph;

/// <summary>
/// Bakes a <see cref="TrafficLaneGraph"/> from the MBD map (impl-plan §2.2/§4, design doc §4).
/// <para>
/// Evidence and tolerances are documented in docs/ai-traffic-p1-graph.md:
/// road lane centres are <c>roadOffset + 4.5*(k+0.5)</c> per side (measured from 1099 PDD port
/// attachments with 0.002 m longitudinal residual); two-way lanes follow right-hand traffic
/// (+lateral = start→end); one-way roads get their travel direction inferred from port match counts and
/// are AI-forbidden when no evidence exists. Connectors are PDD curves placed with the validated
/// prefab transform; a connector port must match exactly one lane within 0.3 m lateral / 0.2 m height /
/// 10° direction, otherwise the connector is AI-forbidden (never guessed).
/// </para>
/// </summary>
public static class TrafficGraphBuilder {
    /// <summary>Maximum chord error when flattening a Bezier lane centre (m).</summary>
    public const float ChordTolerance = 0.05f;

    /// <summary>Maximum spacing between two samples (m).</summary>
    public const float MaxSegmentLength = 2f;

    /// <summary>Port lateral match tolerance (m).</summary>
    public const float PortLateralTolerance = 0.3f;

    /// <summary>Port height match tolerance (m).</summary>
    public const float PortHeightTolerance = 0.2f;

    /// <summary>cos(10°) — minimum direction agreement between a port and a lane endpoint.</summary>
    public const float PortDirectionCos = 0.98480775f;

    /// <summary>Lanes shorter than this are rejected as zero length (m).</summary>
    public const float MinLaneLength = 0.05f;

    /// <summary>Two connectors whose start/end positions agree within this distance are duplicates (m).</summary>
    public const float DuplicateTolerance = 0.05f;

    /// <summary>
    /// Maximum end→successor-start gap for which a link is kept (m). P2 advances vehicles across
    /// segments assuming <c>predecessor end == successor start</c>; a larger gap would teleport the
    /// occupancy projection, so such links are dropped and counted in the report.
    /// </summary>
    public const float LinkContinuityTolerance = 0.5f;

    // Forbidden reason codes (counted in TrafficGraphBuildReport; 0 = not forbidden).
    const byte ForbiddenTerrain = 1;
    const byte ForbiddenNoTraffic = 2;
    const byte ForbiddenOneWayUnverified = 3;
    const byte ForbiddenNoPort = 4;
    const byte ForbiddenContinuationAmbiguous = 5;
    const byte ForbiddenPropagated = 6;
    const byte ForbiddenDuplicate = 7;
    const byte ForbiddenOther = 8;

    /// <summary>Bakes the graph using the frozen <see cref="TrafficRoadProfiles"/> table.</summary>
    public static TrafficGraphBuildResult Build(MbdFile mbd) => Build(mbd, TrafficRoadProfiles.All);

    /// <summary>Bakes the graph with an explicit look table (tests pass a synthetic table).</summary>
    public static TrafficGraphBuildResult Build(MbdFile mbd, ReadOnlySpan<TrafficRoadProfile> profiles) {
        ArgumentNullException.ThrowIfNull(mbd);
        var report = new TrafficGraphBuildReport();
        report.MapNodes = mbd.nodes.Length;
        var builder = new TrafficLaneGraphBuilder();
        var drafts = new List<LaneDraft>();
        var portsAtNode = new Dictionary<uint, List<Port>>();
        var placements = new List<Placement>();

        // Phase 1: prefabs -> connector lanes + port evidence.
        // Two independent identities:
        //  * physical junction (one per prefab placement) — the arbiter's arbitration unit,
        //  * signal port (one per prefab placement + PDD port node) — the traffic-light unit.
        var junctionIds = new Dictionary<int, int>();
        var signalPortIds = new Dictionary<long, int>();
        for (int i = 0; i < mbd.origins.Length; i++) {
            if (mbd.origins[i] is MbdFile.Prefab prefab) {
                report.Prefabs++;
                BuildPrefab(mbd, prefab, i, builder, drafts, portsAtNode, junctionIds, signalPortIds, placements,
                    report);
            }
        }

        // Phase 1a: traffic-signal plans from the same prefab PDDs (lights + per-approach lightTime).
        BuildSignalPlans(placements, junctionIds, signalPortIds, builder, report);

        // Phase 1b (junction identity writeback) runs after Phase 4c/4d, once the ids have been propagated
        // to the interior connector segments.

        // Phase 2: roads -> road lanes. Two-way roads are baked first because their travel direction is
        // proven (right-hand traffic), so their lane endpoints become evidence for one-way inference.
        var roadLanes = new List<RoadLaneInfo>();
        var startingAt = new Dictionary<uint, List<int>>();
        var endingAt = new Dictionary<uint, List<int>>();
        for (int i = 0; i < mbd.origins.Length; i++) {
            if (mbd.origins[i] is MbdFile.Road countedRoad) {
                report.Roads++;
                if (countedRoad.roadNum < report.RoadsPerLook.Length) {
                    report.RoadsPerLook[countedRoad.roadNum]++;
                }
            }
        }

        // Phase 2a: two-way roads -> lanes. Their travel direction is proven by right-hand traffic, so
        // their lane endpoints are valid absolute evidence for one-way direction inference.
        for (int i = 0; i < mbd.origins.Length; i++) {
            if (mbd.origins[i] is not MbdFile.Road twoWayRoad) {
                continue;
            }

            if (!TryGetProfile(profiles, twoWayRoad.roadNum, out TrafficRoadProfile twoWayProfile)
                || !twoWayProfile.Verified
                || twoWayProfile.OneWay) {
                continue;
            }

            BuildRoad(mbd, twoWayRoad, i, profiles, builder, drafts, portsAtNode, startingAt, endingAt, roadLanes, report, 0);
        }

        // Phase 2b: one-way roads. A direction is only accepted when exactly one hypothesis has evidence
        // (prefab ports or lanes whose direction is already proven); unproven lanes never feed evidence.
        // Iterate to a fixpoint so roads verified in round k anchor their neighbours in round k+1.
        var oneWayPending = new List<(int Origin, MbdFile.Road Road)>();
        var oneWayNoTraffic = new List<(int Origin, MbdFile.Road Road)>();
        for (int i = 0; i < mbd.origins.Length; i++) {
            if (mbd.origins[i] is not MbdFile.Road oneWayRoad) {
                continue;
            }

            if (!TryGetProfile(profiles, oneWayRoad.roadNum, out TrafficRoadProfile oneWayProfile)
                || !oneWayProfile.Verified
                || !oneWayProfile.OneWay) {
                continue;
            }

            bool roadNoTraffic = (oneWayRoad.flag & ((uint)MbdFile.Road.Flag.Terrain | (uint)MbdFile.Road.Flag.NoTraffic)) != 0;
            if (roadNoTraffic) {
                oneWayNoTraffic.Add((i, oneWayRoad));
            } else {
                oneWayPending.Add((i, oneWayRoad));
            }
        }

        // Terrain/NoTraffic one-way lanes are forbidden anyway; bake them without a direction claim.
        for (int i = 0; i < oneWayNoTraffic.Count; i++) {
            BuildRoad(mbd, oneWayNoTraffic[i].Road, oneWayNoTraffic[i].Origin, profiles, builder, drafts,
                portsAtNode, startingAt, endingAt, roadLanes, report, 0);
        }

        for (int round = 0; round < 256 && oneWayPending.Count > 0; round++) {
            bool progressed = false;
            for (int j = oneWayPending.Count - 1; j >= 0; j--) {
                (int origin, MbdFile.Road road) = oneWayPending[j];
                int sign = ResolveOneWayDirection(mbd, road, profiles, portsAtNode, startingAt, endingAt, drafts);
                if (sign == 0) {
                    continue;
                }

                oneWayPending.RemoveAt(j);
                BuildRoad(mbd, road, origin, profiles, builder, drafts, portsAtNode, startingAt, endingAt, roadLanes, report, sign);
                progressed = true;
            }

            if (!progressed) {
                break;
            }
        }

        // Remaining one-way roads: no usable evidence -> forbidden, never guessed.
        for (int i = 0; i < oneWayPending.Count; i++) {
            BuildRoad(mbd, oneWayPending[i].Road, oneWayPending[i].Origin, profiles, builder, drafts,
                portsAtNode, startingAt, endingAt, roadLanes, report, 0);
        }

        // Phase 2c: connect road lanes and connectors through the shared ports.
        LinkPorts(drafts, portsAtNode, startingAt, endingAt, report);

        // Phase 3b: direct road continuation where no prefab owns the node (road chains).
        LinkContinuations(drafts, portsAtNode, startingAt, endingAt, report);

        // Phase 4: PDD curve next/prve chains (turn-lane topology inside a prefab).
        LinkCurveChains(drafts, placements);

        // Phase 4b: drop links whose successor start is not geometrically continuous with this lane's
        // end (defect B). Never keep "linked but unreachable" edges: P2 relies on end == next start.
        PruneDiscontinuousLinks(drafts, report);

        // Phase 4c: connectors inherit the speed limit of the road lanes they connect to. Must run after
        // every linking phase and use the real predecessor/successor graph (the old node-dictionary pass
        // ran before LinkPorts, so interior connectors with no port geometry kept the 50 km/h default).
        InheritConnectorSpeedLimits(drafts);

        // Phase 4d: propagate the junction id from entry connectors along connector→connector chains so
        // every segment inside a junction footprint is visible to the P2 whole-junction mutex (defect C).
        PropagateJunctionIds(drafts, report);

        // Phase 4e: write the (propagated) junction identity back into the already-added builder lanes:
        // AddLane runs before the ports are attached, so Lane.JunctionId must be patched afterwards.
        for (int d = 0; d < drafts.Count; d++) {
            LaneDraft draft = drafts[d];
            if (draft.LaneId >= 0) {
                if (draft.JunctionId >= 0) {
                    builder.SetJunctionId(draft.LaneId, draft.JunctionId);
                    builder.SetSignalPortId(draft.LaneId, draft.SignalPortId);
                    builder.SetSourcePddNode(draft.LaneId, draft.SourcePddNode);
                }
                builder.SetSpeedLimit(draft.LaneId, draft.SpeedLimit);
            }
        }

        // Phase 5: duplicate connectors and forbidden propagation.
        MarkDuplicates(drafts, report);
        PropagateForbidden(drafts);

        // Phase 6: adjacent-lane links for road lanes.
        AssignNeighbours(drafts, roadLanes);

        // Phase 7: bake.
        for (int i = 0; i < drafts.Count; i++) {
            LaneDraft draft = drafts[i];
            for (int s = 0; s < draft.Successors.Count; s++) {
                builder.AddSuccessor(draft.LaneId, draft.Successors[s]);
            }

            for (int p = 0; p < draft.Predecessors.Count; p++) {
                builder.AddSuccessor(draft.Predecessors[p], draft.LaneId);
            }

            if (draft.LeftLane >= 0 || draft.RightLane >= 0) {
                builder.SetNeighbours(draft.LaneId, draft.LeftLane, draft.RightLane);
            }

            if (draft.AiForbidden) {
                builder.SetAiForbidden(draft.LaneId, true);
            }
        }

        TrafficLaneGraph graph = builder.Build();
        report.TotalLanes = graph.LaneCount;
        report.TotalSamples = graph.Samples.Length;
        report.SpatialCells = graph.SpatialCellCount;
        report.RoadLanes = 0;
        report.ConnectorLanes = 0;
        var junctionLaneCounts = new Dictionary<int, int>();
        var signalPortIdsSeen = new HashSet<int>();
        for (int i = 0; i < drafts.Count; i++) {
            LaneDraft draft = drafts[i];
            if (draft.SignalPortId >= 0) {
                signalPortIdsSeen.Add(draft.SignalPortId);
            }
            if (draft.Kind == LaneKind.Road) {
                report.RoadLanes++;
                if (draft.AiForbidden) {
                    report.ForbiddenRoadLanes++;
                    switch (draft.ForbiddenReason) {
                        case ForbiddenTerrain:
                            report.ForbiddenByTerrain++;
                            break;
                        case ForbiddenNoTraffic:
                            report.ForbiddenByNoTraffic++;
                            break;
                        case ForbiddenOneWayUnverified:
                            report.ForbiddenByOneWayUnverified++;
                            break;
                        default:
                            report.ForbiddenByOther++;
                            break;
                    }

                    if (draft.LookId < report.ForbiddenLanesPerLook.Length) {
                        report.ForbiddenLanesPerLook[draft.LookId]++;
                    }
                } else if (draft.LookId < report.LanesPerLook.Length) {
                    report.LanesPerLook[draft.LookId]++;
                }
            } else {
                report.ConnectorLanes++;
                if (draft.JunctionId >= 0) {
                    junctionLaneCounts.TryGetValue(draft.JunctionId, out int laneCount);
                    junctionLaneCounts[draft.JunctionId] = laneCount + 1;
                } else {
                    report.ConnectorsWithoutJunction++;
                }
                if (draft.AiForbidden) {
                    report.ForbiddenConnectorLanes++;
                    switch (draft.ForbiddenReason) {
                        case ForbiddenNoPort:
                            report.ConnectorForbiddenNoPort++;
                            break;
                        case ForbiddenContinuationAmbiguous:
                            report.ConnectorForbiddenContinuationAmbiguous++;
                            break;
                        case ForbiddenPropagated:
                            report.ConnectorForbiddenPropagated++;
                            break;
                        case ForbiddenDuplicate:
                            report.ConnectorForbiddenDuplicate++;
                            break;
                        default:
                            report.ConnectorForbiddenOther++;
                            break;
                    }
                }
            }
        }

        report.Junctions = junctionLaneCounts.Count;
        report.SignalPorts = signalPortIdsSeen.Count;
        foreach (int laneCount in junctionLaneCounts.Values) {
            if (laneCount > report.MaxJunctionLanes) {
                report.MaxJunctionLanes = laneCount;
            }
        }

        return new TrafficGraphBuildResult(graph, report);
    }

    // ------------------------------------------------------------------ prefabs

    static void BuildPrefab(
        MbdFile mbd,
        MbdFile.Prefab prefab,
        int originIndex,
        TrafficLaneGraphBuilder builder,
        List<LaneDraft> drafts,
        Dictionary<uint, List<Port>> portsAtNode,
        Dictionary<int, int> junctionIds,
        Dictionary<long, int> signalPortIds,
        List<Placement> placements,
        TrafficGraphBuildReport report) {
        if (prefab.prefabNum >= Cache.GetPddCount()) {
            report.MissingPdd++;
            return;
        }

        PddFile? pdd = Cache.GetPdd(prefab.prefabNum);
        if (pdd is null) {
            // prefab.def can leave an unused slot empty (null PDD): treat it like a missing prefab instead
            // of dereferencing null (the real map has such holes in some map variants).
            report.MissingPdd++;
            return;
        }
        int nodeCount = pdd.nodeCount;
        if (pdd.curve == null || pdd.node == null || nodeCount <= 0) {
            report.MissingPdd++;
            return;
        }

        uint[] indexs = prefab.indexs;
        if (indexs == null || indexs.Length < nodeCount) {
            report.InvalidMapping++;
            return;
        }

        int shift = prefab.nodeIndex % nodeCount;
        if (shift < 0) {
            shift += nodeCount;
        }

        var map = new int[nodeCount];
        for (int j = 0; j < nodeCount; j++) {
            uint raw = indexs[(j - shift + nodeCount) % nodeCount];
            map[j] = raw < (uint)mbd.nodes.Length ? (int)raw : -1;
        }

        int anchor = shift;
        if (map[anchor] < 0) {
            anchor = -1;
            for (int j = 0; j < nodeCount; j++) {
                if (map[j] >= 0) {
                    anchor = j;
                    break;
                }
            }

            if (anchor < 0) {
                report.InvalidMapping++;
                return;
            }
        }

        // Rotation: R = Ry(-rotY) * Rz(-rotZ), validated with residual 0.000 m on all 117 placements.
        float yaw = -prefab.rotY;
        float roll = -prefab.rotZ;
        float ca = MathF.Cos(yaw * (MathF.PI / 180f));
        float sa = MathF.Sin(yaw * (MathF.PI / 180f));
        float cb = MathF.Cos(roll * (MathF.PI / 180f));
        float sb = MathF.Sin(roll * (MathF.PI / 180f));
        float[] r = [
            ca * cb, -ca * sb, sa,
            sb, cb, 0f,
            -sa * cb, sa * sb, ca,
        ];

        Vec3 localOrigin = pdd.node[anchor].pos;
        Vec3 worldAnchor = mbd.nodes[map[anchor]].position;
        Vec3 translation = GraphMath.Sub(worldAnchor, Apply(r, localOrigin));

        placements.Add(new Placement {
            OriginIndex = originIndex,
            Pdd = pdd,
            Map = map,
            Rotation = r,
            Translation = translation,
            CurveDrafts = new int[pdd.curveCount],
            CurveLaneIds = new int[pdd.curveCount],
        });
        Placement placement = placements[^1];
        report.PrefabPlacements++;
        int physicalJunctionId = -1;

        for (int ci = 0; ci < pdd.curveCount; ci++) {
            placement.CurveDrafts[ci] = -1;
            placement.CurveLaneIds[ci] = -1;
            PddFile.Curve curve = pdd.curve[ci];
            Vec3 p0 = GraphMath.Add(Apply(r, curve.startPos), translation);
            Vec3 p1 = GraphMath.Add(Apply(r, curve.endPos), translation);
            Vec3 d0 = GraphMath.NormalizeOr(Apply(r, curve.startDir), new Vec3(0f, 0f, 1f));
            Vec3 d1 = GraphMath.NormalizeOr(Apply(r, curve.endDir), d0);
            float tangentLength = curve.length > 0.1f ? curve.length : GraphMath.Length(GraphMath.Sub(p1, p0));
            Vec3 c1 = GraphMath.Add(p0, GraphMath.Mul(d0, tangentLength / 3f));
            Vec3 c2 = GraphMath.Sub(p1, GraphMath.Mul(d1, tangentLength / 3f));

            var draft = new LaneDraft {
                Kind = LaneKind.Connector,
                SourceOrigin = originIndex,
                SpeedLimit = TrafficRoadProfiles.CitySpeedLimit,
                JunctionId = -1,
                SignalPortId = -1,
                SourcePddNode = -1,
            };
            if (!BuildSamples(c1, c2, p0, p1, 0f, 1, draft, out float length, out _)) {
                report.ZeroLengthLanes++;
                continue;
            }

            if (physicalJunctionId < 0) {
                physicalJunctionId = RegisterPhysicalJunction(junctionIds, originIndex);
            }
            draft.JunctionId = physicalJunctionId;
            draft.Length = length;
            draft.LaneId = builder.AddLane(
                LaneKind.Connector,
                CollectionsMarshal.AsSpan(draft.Samples),
                draft.Width,
                draft.SpeedLimit,
                draft.JunctionId,
                false,
                originIndex,
                -1,
                -1f);
            report.ConnectorCurves++;
            drafts.Add(draft);
            placement.CurveDrafts[ci] = drafts.Count - 1;
            placement.CurveLaneIds[ci] = draft.LaneId;
        }

        for (int j = 0; j < nodeCount; j++) {
            if (map[j] < 0) {
                continue;
            }

            Vec3 nodePosition = mbd.nodes[map[j]].position;
            Vec3 nodeForward = GraphMath.NormalizeOr(mbd.nodes[map[j]].direction, new Vec3(0f, 0f, 1f));
            Vec3 right = GraphMath.Right(nodeForward);
            PddFile.PNode pnode = pdd.node[j];
            for (int k = 0; k < pnode.inLane.Length; k++) {
                int ci = pnode.inLane[k];
                if (ci < 0 || ci >= pdd.curveCount) {
                    continue;
                }

                int draftIndex = placement.CurveDrafts[ci];
                if (draftIndex < 0) {
                    continue;
                }

                LaneDraft draft = drafts[draftIndex];
                Vec3 startWorld = GraphMath.Add(Apply(r, pdd.curve[ci].startPos), translation);
                Vec3 direction = GraphMath.NormalizeOr(Apply(r, pdd.curve[ci].startDir), nodeForward);
                float lateral = GraphMath.Dot(GraphMath.Sub(startWorld, nodePosition), right);
                draft.StartNode = (uint)map[j];
                draft.StartLateral = lateral;
                draft.StartDirection = direction;
                draft.StartHeight = MathF.Abs(startWorld.y - nodePosition.y);
                // Every connector curve of a prefab already carries the placement's physical junction id
                // (assigned when it was built). The signal port, however, identifies the departing PDD port
                // node and is only meaningful on entry connectors.
                draft.SignalPortId = RegisterSignalPort(signalPortIds, originIndex, j);
                draft.SourcePddNode = j;
                AddPort(portsAtNode, (uint)map[j], new Port(draftIndex, true, lateral, direction, draft.StartHeight));
            }

            for (int k = 0; k < pnode.outLane.Length; k++) {
                int ci = pnode.outLane[k];
                if (ci < 0 || ci >= pdd.curveCount) {
                    continue;
                }

                int draftIndex = placement.CurveDrafts[ci];
                if (draftIndex < 0) {
                    continue;
                }

                LaneDraft draft = drafts[draftIndex];
                Vec3 endWorld = GraphMath.Add(Apply(r, pdd.curve[ci].endPos), translation);
                Vec3 direction = GraphMath.NormalizeOr(Apply(r, pdd.curve[ci].endDir), nodeForward);
                float lateral = GraphMath.Dot(GraphMath.Sub(endWorld, nodePosition), right);
                draft.EndNode = (uint)map[j];
                draft.EndLateral = lateral;
                draft.EndDirection = direction;
                draft.EndHeight = MathF.Abs(endWorld.y - nodePosition.y);

                AddPort(portsAtNode, (uint)map[j], new Port(draftIndex, false, lateral, direction, draft.EndHeight));
            }
        }
    }

    /// <summary>
    /// Dense, globally unique physical-junction id: one per prefab placement (origin index). Every curve
    /// of the placement shares it, so the arbiter sees the whole crossing as one conflict domain.
    /// </summary>
    static int RegisterPhysicalJunction(Dictionary<int, int> junctionIds, int originIndex) {
        if (junctionIds.TryGetValue(originIndex, out int existing)) {
            return existing;
        }

        int id = junctionIds.Count;
        junctionIds[originIndex] = id;
        return id;
    }

    /// <summary>
    /// Dense, globally unique signal-port id: one per (prefab placement origin, PDD port node). This is
    /// the traffic-light key; the physical junction id above is the arbiter key.
    /// </summary>
    static int RegisterSignalPort(Dictionary<long, int> signalPortIds, int originIndex, int pddNode) {
        long key = ((long)originIndex << 32) | (uint)pddNode;
        if (signalPortIds.TryGetValue(key, out int existing)) {
            return existing;
        }

        int id = signalPortIds.Count;
        signalPortIds[key] = id;
        return id;
    }

    /// <summary>
    /// Profile lookup against the table passed to <see cref="Build(MbdFile, ReadOnlySpan{TrafficRoadProfile})"/>.
    /// The bake must honour the caller's table (tests pass synthetic profiles); the frozen shipped table is
    /// only the default argument, never consulted directly on this path.
    /// </summary>
    static bool TryGetProfile(ReadOnlySpan<TrafficRoadProfile> profiles, uint lookId,
        out TrafficRoadProfile profile) {
        if (lookId < profiles.Length) {
            profile = profiles[(int)lookId];
            return true;
        }
        profile = default;
        return false;
    }

    // ------------------------------------------------------------------ roads

    static void BuildRoad(
        MbdFile mbd,
        MbdFile.Road road,
        int originIndex,
        ReadOnlySpan<TrafficRoadProfile> profiles,
        TrafficLaneGraphBuilder builder,
        List<LaneDraft> drafts,
        Dictionary<uint, List<Port>> portsAtNode,
        Dictionary<uint, List<int>> startingAt,
        Dictionary<uint, List<int>> endingAt,
        List<RoadLaneInfo> roadLanes,
        TrafficGraphBuildReport report,
        int travelSignOverride) {
        if (!TryGetProfile(profiles, road.roadNum, out TrafficRoadProfile profile)
            || !profile.Verified
            || profile.LanesPerSide <= 0) {
            report.RoadsWithoutProfile++;
            return;
        }

        if (road.startIndex >= (uint)mbd.nodes.Length || road.endIndex >= (uint)mbd.nodes.Length) {
            report.DegenerateRoads++;
            return;
        }

        Vec3 p0 = mbd.nodes[road.startIndex].position;
        Vec3 p1 = mbd.nodes[road.endIndex].position;
        Vec3 d0 = GraphMath.NormalizeOr(mbd.nodes[road.startIndex].direction, new Vec3(0f, 0f, 1f));
        Vec3 d1 = GraphMath.NormalizeOr(mbd.nodes[road.endIndex].direction, d0);
        float chordLength = GraphMath.Length(GraphMath.Sub(p1, p0));
        if (chordLength < 0.5f || GraphMath.Dot(d0, GraphMath.Sub(p1, p0)) < 0f) {
            report.DegenerateRoads++;
            report.AddExample($"degenerate road origin={originIndex} look={road.roadNum} chord={chordLength:F2}");
            return;
        }

        RoadLookData look = RoadDefLoader.GetLook(road.roadNum);
        float roadOffset = look.roadOffset;
        float tangentLength = road.tangent > 0.1f ? road.tangent : chordLength;
        Vec3 c1 = GraphMath.Add(p0, GraphMath.Mul(d0, tangentLength / 3f));
        Vec3 c2 = GraphMath.Sub(p1, GraphMath.Mul(d1, tangentLength / 3f));
        bool terrainOnly = (road.flag & (uint)MbdFile.Road.Flag.Terrain) != 0;
        bool noTrafficFlag = (road.flag & (uint)MbdFile.Road.Flag.NoTraffic) != 0;
        bool noTraffic = terrainOnly || noTrafficFlag;

        int travelSign = 1;
        bool oneWayUnverified = false;
        if (profile.OneWay) {
            int forwardMatches = CountOneWayMatches(portsAtNode, startingAt, endingAt, drafts, road, d0, d1, roadOffset, profile, 1);
            int backwardMatches = CountOneWayMatches(portsAtNode, startingAt, endingAt, drafts, road, d0, d1, roadOffset, profile, -1);
            if (travelSignOverride != 0) {
                travelSign = travelSignOverride > 0 ? 1 : -1;
                if (travelSign > 0) {
                    report.OneWayForward++;
                } else {
                    report.OneWayBackward++;
                }
            } else {
                // No proven direction: keep the road's own sign at the neutral value and disable its lanes.
                travelSign = 1;
                oneWayUnverified = true;
                if (!noTraffic) {
                    if (forwardMatches > 0 && backwardMatches > 0) {
                        report.OneWayAmbiguous++;
                        report.AddExample($"one-way evidence conflict (kept disabled) origin={originIndex} look={road.roadNum} fwd={forwardMatches} bwd={backwardMatches}");
                    } else {
                        report.OneWayUnverified++;
                        report.AddExample($"one-way direction unverified origin={originIndex} look={road.roadNum} fwd={forwardMatches} bwd={backwardMatches}");
                    }
                }
            }

            if (!noTraffic) {
                DescribeOneWayEvidence(
                    mbd, road, originIndex, portsAtNode, startingAt, endingAt, d0, d1, roadOffset, profile,
                    forwardMatches, backwardMatches, travelSign, oneWayUnverified, report);
            }
        }

        report.RoadsWithProfile++;
        for (int side = 0; side < 2; side++) {
            int lateralSign = side == 0 ? 1 : -1;
            int laneTravelSign = profile.OneWay ? travelSign : lateralSign;
            for (int k = 0; k < profile.LanesPerSide; k++) {
                float lateral = lateralSign * (roadOffset + profile.LaneWidth * (k + 0.5f));
                var draft = new LaneDraft {
                    Kind = LaneKind.Road,
                    SourceOrigin = originIndex,
                    SpeedLimit = profile.SpeedLimit,
                    LookId = road.roadNum,
                    LateralSide = (sbyte)lateralSign,
                    Lateral = lateral,
                    TravelSign = laneTravelSign,
                    AiForbidden = noTraffic || oneWayUnverified,
                    DirectionUnverified = profile.OneWay && oneWayUnverified,
                    ForbiddenReason = terrainOnly ? ForbiddenTerrain
                        : noTrafficFlag ? ForbiddenNoTraffic
                        : oneWayUnverified ? ForbiddenOneWayUnverified
                        : (byte)0,
                    Width = profile.LaneWidth,
                };
                if (!BuildSamples(c1, c2, p0, p1, lateral, laneTravelSign, draft, out float length,
                        out bool foldback)) {
                    report.ZeroLengthLanes++;
                    continue;
                }

                if (foldback) {
                    // An inner offset curve whose radius is below the lane offset folds back through itself;
                    // such a lane can never be driven safely, so disable it (counted, never silent).
                    draft.AiForbidden = true;
                    draft.ForbiddenReason = ForbiddenOther;
                    report.OffsetCurveFoldbacks++;
                }

                draft.Length = length;
                if (laneTravelSign > 0) {
                    draft.StartNode = road.startIndex;
                    draft.StartLateral = lateral;
                    draft.StartDirection = d0;
                    draft.EndNode = road.endIndex;
                    draft.EndLateral = lateral;
                    draft.EndDirection = d1;
                } else {
                    draft.StartNode = road.endIndex;
                    draft.StartLateral = lateral;
                    draft.StartDirection = GraphMath.Mul(d1, -1f);
                    draft.EndNode = road.startIndex;
                    draft.EndLateral = lateral;
                    draft.EndDirection = GraphMath.Mul(d0, -1f);
                }

                draft.LaneId = builder.AddLane(
                    LaneKind.Road,
                    CollectionsMarshal.AsSpan(draft.Samples),
                    draft.Width,
                    draft.SpeedLimit,
                    -1,
                    draft.AiForbidden,
                    originIndex,
                    -1,
                    -1f,
                    road.roadNum,
                    (sbyte)lateralSign);
                drafts.Add(draft);
                int draftIndex = drafts.Count - 1;
                roadLanes.Add(new RoadLaneInfo(draftIndex, originIndex, laneTravelSign, lateral));
                AddNodeLane(startingAt, draft.StartNode, draftIndex);
                AddNodeLane(endingAt, draft.EndNode, draftIndex);
            }
        }
    }

    /// <summary>
    /// Counts how many prefab ports and already-baked lane endpoints would match this one-way road under
    /// a travel-direction hypothesis. A hypothesis with more matches wins; ties or zero leave the road
    /// AI-forbidden (no guessing).
    /// </summary>
    /// <summary>
    /// Direction proof for one one-way road: +1 / -1 only when exactly one hypothesis has evidence
    /// (prefab ports or lanes whose direction is already proven); 0 = no proof or contradictory
    /// evidence, in which case the road stays forbidden. Never guesses.
    /// </summary>
    static int ResolveOneWayDirection(
        MbdFile mbd,
        MbdFile.Road road,
        ReadOnlySpan<TrafficRoadProfile> profiles,
        Dictionary<uint, List<Port>> portsAtNode,
        Dictionary<uint, List<int>> startingAt,
        Dictionary<uint, List<int>> endingAt,
        List<LaneDraft> drafts) {
        if (!TryGetProfile(profiles, road.roadNum, out TrafficRoadProfile profile)
            || !profile.Verified
            || !profile.OneWay) {
            return 0;
        }

        if (road.startIndex >= (uint)mbd.nodes.Length || road.endIndex >= (uint)mbd.nodes.Length) {
            return 0;
        }

        Vec3 p0 = mbd.nodes[road.startIndex].position;
        Vec3 p1 = mbd.nodes[road.endIndex].position;
        Vec3 d0 = GraphMath.NormalizeOr(mbd.nodes[road.startIndex].direction, new Vec3(0f, 0f, 1f));
        Vec3 d1 = GraphMath.NormalizeOr(mbd.nodes[road.endIndex].direction, d0);
        if (GraphMath.Length(GraphMath.Sub(p1, p0)) < 0.5f || GraphMath.Dot(d0, GraphMath.Sub(p1, p0)) < 0f) {
            return 0;
        }

        RoadLookData look = RoadDefLoader.GetLook(road.roadNum);
        int forward = CountOneWayMatches(portsAtNode, startingAt, endingAt, drafts, road, d0, d1, look.roadOffset, profile, 1);
        int backward = CountOneWayMatches(portsAtNode, startingAt, endingAt, drafts, road, d0, d1, look.roadOffset, profile, -1);
        if (forward > 0 && backward == 0) {
            return 1;
        }

        if (backward > 0 && forward == 0) {
            return -1;
        }

        return 0;
    }

    static int CountOneWayMatches(
        Dictionary<uint, List<Port>> portsAtNode,
        Dictionary<uint, List<int>> startingAt,
        Dictionary<uint, List<int>> endingAt,
        List<LaneDraft> drafts,
        MbdFile.Road road,
        Vec3 d0,
        Vec3 d1,
        float roadOffset,
        TrafficRoadProfile profile,
        int travelSign) {
        int matches = 0;
        uint startNode = travelSign > 0 ? road.startIndex : road.endIndex;
        uint endNode = travelSign > 0 ? road.endIndex : road.startIndex;
        Vec3 startDirection = travelSign > 0 ? d0 : GraphMath.Mul(d1, -1f);
        Vec3 endDirection = travelSign > 0 ? d1 : GraphMath.Mul(d0, -1f);
        for (int side = 0; side < 2; side++) {
            int lateralSign = side == 0 ? 1 : -1;
            for (int k = 0; k < profile.LanesPerSide; k++) {
                float lateral = lateralSign * (roadOffset + profile.LaneWidth * (k + 0.5f));
                if (portsAtNode.TryGetValue(startNode, out var startPorts)) {
                    for (int i = 0; i < startPorts.Count; i++) {
                        Port port = startPorts[i];
                        if (!port.IsStart && Matches(port, lateral, startDirection, startNode, out _)) {
                            matches++;
                        }
                    }
                }

                if (portsAtNode.TryGetValue(endNode, out var endPorts)) {
                    for (int i = 0; i < endPorts.Count; i++) {
                        Port port = endPorts[i];
                        if (port.IsStart && Matches(port, lateral, endDirection, endNode, out _)) {
                            matches++;
                        }
                    }
                }

                if (startingAt.TryGetValue(startNode, out List<int>? startLanes)) {
                    for (int i = 0; i < startLanes.Count; i++) {
                        LaneDraft other = drafts[startLanes[i]];
                        if (!other.DirectionUnverified
                            && MathF.Abs(other.StartLateral - lateral) <= PortLateralTolerance
                            && GraphMath.Dot(other.StartDirection, startDirection) >= PortDirectionCos) {
                            matches++;
                        }
                    }
                }

                if (endingAt.TryGetValue(endNode, out List<int>? endLanes)) {
                    for (int i = 0; i < endLanes.Count; i++) {
                        LaneDraft other = drafts[endLanes[i]];
                        if (!other.DirectionUnverified
                            && MathF.Abs(other.EndLateral - lateral) <= PortLateralTolerance
                            && GraphMath.Dot(other.EndDirection, endDirection) >= PortDirectionCos) {
                            matches++;
                        }
                    }
                }

                // Road-chain continuation: a proven lane arriving at this lane's start node.
                if (endingAt.TryGetValue(startNode, out List<int>? startIncoming)) {
                    for (int i = 0; i < startIncoming.Count; i++) {
                        LaneDraft other = drafts[startIncoming[i]];
                        if (!other.DirectionUnverified
                            && MathF.Abs(other.EndLateral - lateral) <= PortLateralTolerance
                            && GraphMath.Dot(other.EndDirection, startDirection) >= PortDirectionCos) {
                            matches++;
                        }
                    }
                }

                // Road-chain continuation: a proven lane leaving this lane's end node.
                if (startingAt.TryGetValue(endNode, out List<int>? endOutgoing)) {
                    for (int i = 0; i < endOutgoing.Count; i++) {
                        LaneDraft other = drafts[endOutgoing[i]];
                        if (!other.DirectionUnverified
                            && MathF.Abs(other.StartLateral - lateral) <= PortLateralTolerance
                            && GraphMath.Dot(other.StartDirection, endDirection) >= PortDirectionCos) {
                            matches++;
                        }
                    }
                }
            }
        }

        return matches;
    }

    /// <summary>
    /// Evidence dump for one-way direction inference (task-9): per end node the prefab ports with their
    /// lateral offset, direction agreement against the node direction, and distance to the nearest lane
    /// centre, plus how many already-baked lanes start/end there. Pure diagnostics; never changes baking.
    /// </summary>
    static void DescribeOneWayEvidence(
        MbdFile mbd,
        MbdFile.Road road,
        int originIndex,
        Dictionary<uint, List<Port>> portsAtNode,
        Dictionary<uint, List<int>> startingAt,
        Dictionary<uint, List<int>> endingAt,
        Vec3 d0,
        Vec3 d1,
        float roadOffset,
        TrafficRoadProfile profile,
        int forwardMatches,
        int backwardMatches,
        int travelSign,
        bool unverified,
        TrafficGraphBuildReport report) {
        var sb = new System.Text.StringBuilder();
        sb.Append("oneway origin=").Append(originIndex).Append(" look=").Append(road.roadNum);
        sb.Append(" nodes=").Append(road.startIndex).Append('/').Append(road.endIndex);
        sb.Append(" fwd=").Append(forwardMatches).Append(" bwd=").Append(backwardMatches);
        sb.Append(" verdict=").Append(unverified ? "unverified" : travelSign > 0 ? "fwd" : "bwd");
        AppendNodeEvidence(sb, " S", road.startIndex, d0, portsAtNode, startingAt, endingAt, roadOffset, profile);
        AppendNodeEvidence(sb, " E", road.endIndex, d1, portsAtNode, startingAt, endingAt, roadOffset, profile);
        report.AddOneWayDiagnostic(sb.ToString());
    }

    static void AppendNodeEvidence(
        System.Text.StringBuilder sb,
        string label,
        uint node,
        Vec3 nodeDirection,
        Dictionary<uint, List<Port>> portsAtNode,
        Dictionary<uint, List<int>> startingAt,
        Dictionary<uint, List<int>> endingAt,
        float roadOffset,
        TrafficRoadProfile profile) {
        sb.Append(label).Append("[node=").Append(node);
        sb.Append(" dir=").Append(nodeDirection.x.ToString("F2")).Append(',')
            .Append(nodeDirection.z.ToString("F2"));
        if (portsAtNode.TryGetValue(node, out List<Port>? ports) && ports.Count > 0) {
            sb.Append(" ports=").Append(ports.Count).Append(':');
            for (int i = 0; i < ports.Count; i++) {
                Port port = ports[i];
                float nearest = float.MaxValue;
                for (int side = 0; side < 2; side++) {
                    int lateralSign = side == 0 ? 1 : -1;
                    for (int k = 0; k < profile.LanesPerSide; k++) {
                        float centre = lateralSign * (roadOffset + profile.LaneWidth * (k + 0.5f));
                        nearest = MathF.Min(nearest, MathF.Abs(port.Lateral - centre));
                    }
                }

                float dot = GraphMath.Dot(port.Direction, nodeDirection);
                sb.Append(port.IsStart ? 'o' : 'i')
                    .Append(port.Lateral.ToString("F2")).Append('/')
                    .Append(dot.ToString("F2")).Append("/d")
                    .Append(nearest.ToString("F2")).Append(';');
            }
        } else {
            sb.Append(" ports=0");
        }

        sb.Append(" startLanes=").Append(startingAt.TryGetValue(node, out List<int>? starts) ? starts.Count : 0);
        sb.Append(" endLanes=").Append(endingAt.TryGetValue(node, out List<int>? ends) ? ends.Count : 0);
        sb.Append(']');
    }

    /// <summary>
    /// Connectors were baked with the city default before the road lanes existed. After every linking phase
    /// each connector takes the lowest positive limit among the road lanes it is really connected to
    /// (predecessors as entry, successors as exit), then the limit is propagated through the linked
    /// connector chain so interior connectors with no direct road contact inherit their entry/exit road
    /// limit instead of keeping the 50 km/h default.
    /// </summary>
    static void InheritConnectorSpeedLimits(List<LaneDraft> drafts) {
        int count = drafts.Count;
        bool[] resolved = new bool[count];
        for (int d = 0; d < count; d++) {
            LaneDraft draft = drafts[d];
            if (draft.Kind != LaneKind.Connector) {
                continue;
            }

            float limit = float.PositiveInfinity;
            for (int p = 0; p < draft.Predecessors.Count; p++) {
                LaneDraft road = drafts[draft.Predecessors[p]];
                if (road.Kind == LaneKind.Road && road.SpeedLimit > 0f && road.SpeedLimit < limit) {
                    limit = road.SpeedLimit;
                }
            }
            for (int s = 0; s < draft.Successors.Count; s++) {
                LaneDraft road = drafts[draft.Successors[s]];
                if (road.Kind == LaneKind.Road && road.SpeedLimit > 0f && road.SpeedLimit < limit) {
                    limit = road.SpeedLimit;
                }
            }
            if (float.IsFinite(limit)) {
                draft.SpeedLimit = limit;
                resolved[d] = true;
            }
        }

        // Plain relaxation over the connector adjacency. Unresolved connectors never seed a value, so a
        // dead-end interior connector's city default cannot lower the limit of a connected 80 km/h chain.
        bool changed = true;
        while (changed) {
            changed = false;
            for (int d = 0; d < count; d++) {
                LaneDraft draft = drafts[d];
                if (draft.Kind != LaneKind.Connector || !resolved[d]) {
                    continue;
                }
                float limit = draft.SpeedLimit;
                for (int s = 0; s < draft.Successors.Count; s++) {
                    int next = draft.Successors[s];
                    if (drafts[next].Kind != LaneKind.Connector) {
                        continue;
                    }
                    if (!resolved[next]) {
                        drafts[next].SpeedLimit = limit;
                        resolved[next] = true;
                        changed = true;
                    } else if (limit < drafts[next].SpeedLimit - 1e-4f) {
                        drafts[next].SpeedLimit = limit;
                        changed = true;
                    }
                }
                for (int p = 0; p < draft.Predecessors.Count; p++) {
                    int previous = draft.Predecessors[p];
                    if (drafts[previous].Kind != LaneKind.Connector) {
                        continue;
                    }
                    if (!resolved[previous]) {
                        drafts[previous].SpeedLimit = limit;
                        resolved[previous] = true;
                        changed = true;
                    } else if (limit < drafts[previous].SpeedLimit - 1e-4f) {
                        drafts[previous].SpeedLimit = limit;
                        changed = true;
                    }
                }
            }
        }
    }

    // ------------------------------------------------------------------ linking

    static void LinkPorts(
        List<LaneDraft> drafts,
        Dictionary<uint, List<Port>> portsAtNode,
        Dictionary<uint, List<int>> startingAt,
        Dictionary<uint, List<int>> endingAt,
        TrafficGraphBuildReport report) {
        var nodes = new List<uint>(portsAtNode.Keys);
        nodes.Sort();
        for (int n = 0; n < nodes.Count; n++) {
            uint node = nodes[n];
            List<Port> ports = portsAtNode[node];
            for (int p = 0; p < ports.Count; p++) {
                Port port = ports[p];
                LaneDraft draft = drafts[port.Draft];
                Dictionary<uint, List<int>> candidates = port.IsStart ? endingAt : startingAt;
                if (!candidates.TryGetValue(node, out List<int>? list)) {
                    continue;
                }

                int matchCount = 0;
                int match = -1;
                for (int c = 0; c < list.Count; c++) {
                    int otherIndex = list[c];
                    if (otherIndex == port.Draft) {
                        continue;
                    }

                    LaneDraft other = drafts[otherIndex];
                    float lateral = port.IsStart ? other.EndLateral : other.StartLateral;
                    Vec3 direction = port.IsStart ? other.EndDirection : other.StartDirection;
                    float height = port.IsStart ? other.EndHeight : other.StartHeight;
                    if (MathF.Abs(lateral - port.Lateral) > PortLateralTolerance
                        || MathF.Abs(height - port.Height) > PortHeightTolerance
                        || GraphMath.Dot(direction, port.Direction) < PortDirectionCos) {
                        continue;
                    }

                    matchCount++;
                    match = otherIndex;
                }

                if (matchCount == 1) {
                    if (port.IsStart) {
                        Link(drafts, match, port.Draft);
                    } else {
                        Link(drafts, port.Draft, match);
                    }
                } else if (matchCount > 1) {
                    draft.AiForbidden = true;
                    draft.ForbiddenReason = ForbiddenNoPort;
                    report.AmbiguousPorts++;
                    report.AddExample($"ambiguous port node={node} lane={draft.LaneId} matches={matchCount}");
                } else {
                    draft.AiForbidden = true;
                    draft.ForbiddenReason = ForbiddenNoPort;
                    report.UnmatchedPorts++;
                    report.AddExample($"unmatched port node={node} lane={draft.LaneId} lateral={port.Lateral:F2}");
                }
            }
        }
    }

    /// <summary>
    /// Links road lanes straight through a node that no prefab owns (road chains). This is only applied
    /// where the node has no prefab ports, so junction topology is never short-cut; the match uses the
    /// same lateral/height/direction tolerances as prefab ports and any ambiguity disables the lane.
    /// </summary>
    static void LinkContinuations(
        List<LaneDraft> drafts,
        Dictionary<uint, List<Port>> portsAtNode,
        Dictionary<uint, List<int>> startingAt,
        Dictionary<uint, List<int>> endingAt,
        TrafficGraphBuildReport report) {
        var nodes = new List<uint>(endingAt.Keys);
        nodes.Sort();
        for (int n = 0; n < nodes.Count; n++) {
            uint node = nodes[n];
            if (portsAtNode.ContainsKey(node)) {
                continue;
            }

            if (!startingAt.TryGetValue(node, out List<int>? starts)) {
                continue;
            }

            List<int> ends = endingAt[node];
            for (int e = 0; e < ends.Count; e++) {
                LaneDraft ending = drafts[ends[e]];
                if (ending.Kind != LaneKind.Road) {
                    continue;
                }

                int matchCount = 0;
                int match = -1;
                for (int s = 0; s < starts.Count; s++) {
                    LaneDraft starting = drafts[starts[s]];
                    if (starting.Kind != LaneKind.Road || starts[s] == ends[e]) {
                        continue;
                    }

                    if (MathF.Abs(starting.StartLateral - ending.EndLateral) > PortLateralTolerance
                        || MathF.Abs(starting.StartHeight - ending.EndHeight) > PortHeightTolerance
                        || GraphMath.Dot(starting.StartDirection, ending.EndDirection) < PortDirectionCos) {
                        continue;
                    }

                    matchCount++;
                    match = starts[s];
                }

                if (matchCount == 1) {
                    Link(drafts, ends[e], match);
                    report.ContinuationLinks++;
                } else if (matchCount > 1) {
                    ending.AiForbidden = true;
                    ending.ForbiddenReason = ForbiddenContinuationAmbiguous;
                    report.AmbiguousContinuations++;
                    report.AddExample($"ambiguous continuation node={node} lane={ending.LaneId} matches={matchCount}");
                }
            }
        }
    }

    static void LinkCurveChains(List<LaneDraft> drafts, List<Placement> placements) {        for (int i = 0; i < placements.Count; i++) {
            Placement placement = placements[i];
            int curveCount = placement.Pdd.curveCount;
            for (int ci = 0; ci < curveCount; ci++) {
                int fromDraft = placement.CurveDrafts[ci];
                if (fromDraft < 0) {
                    continue;
                }

                PddFile.Curve curve = placement.Pdd.curve[ci];
                for (int k = 0; k < curve.next.Length; k++) {
                    int next = curve.next[k];
                    if (next < 0 || next >= curveCount) {
                        continue;
                    }

                    int toDraft = placement.CurveDrafts[next];
                    if (toDraft >= 0) {
                        Link(drafts, fromDraft, toDraft);
                    }
                }
            }
        }
    }

    static void MarkDuplicates(List<LaneDraft> drafts, TrafficGraphBuildReport report) {
        var seen = new Dictionary<(long, long, long, long, long, long), int>();
        for (int i = 0; i < drafts.Count; i++) {
            LaneDraft draft = drafts[i];
            if (draft.Kind != LaneKind.Connector || draft.Samples.Count == 0) {
                continue;
            }

            Vec3 start = draft.Samples[0].Position;
            Vec3 end = draft.Samples[^1].Position;
            var key = (
                Quantize(start.x), Quantize(start.y), Quantize(start.z),
                Quantize(end.x), Quantize(end.y), Quantize(end.z));
            if (seen.TryGetValue(key, out int first)) {
                draft.AiForbidden = true;
                draft.ForbiddenReason = ForbiddenDuplicate;
                report.DuplicateConnectors++;
                report.AddExample($"duplicate connector lane={draft.LaneId} of lane={drafts[first].LaneId}");
            } else {
                seen[key] = i;
            }
        }
    }

    static long Quantize(float value) => (long)MathF.Round(value / DuplicateTolerance);

    static void PropagateForbidden(List<LaneDraft> drafts) {
        // Fixpoint: a connector is AI-forbidden only when *every* successor is forbidden (no legal
        // continuation at all). A single pass left multi-hop chains (entry -> interior -> dead end)
        // enabled, so cars could be routed several segments into a dead end before discovering it.
        bool changed = true;
        while (changed) {
            changed = false;
            for (int i = 0; i < drafts.Count; i++) {
                LaneDraft draft = drafts[i];
                if (draft.Kind != LaneKind.Connector || draft.AiForbidden || draft.Successors.Count == 0) {
                    continue;
                }

                bool allForbidden = true;
                for (int s = 0; s < draft.Successors.Count; s++) {
                    if (!drafts[draft.Successors[s]].AiForbidden) {
                        allForbidden = false;
                        break;
                    }
                }

                if (allForbidden) {
                    draft.AiForbidden = true;
                    draft.ForbiddenReason = ForbiddenPropagated;
                    changed = true;
                }
            }
        }
    }

    static void AssignNeighbours(List<LaneDraft> drafts, List<RoadLaneInfo> roadLanes) {
        roadLanes.Sort((a, b) => {
            int byOrigin = a.OriginIndex.CompareTo(b.OriginIndex);
            if (byOrigin != 0) {
                return byOrigin;
            }

            int bySign = a.TravelSign.CompareTo(b.TravelSign);
            return bySign != 0 ? bySign : a.Lateral.CompareTo(b.Lateral);
        });

        int i = 0;
        while (i < roadLanes.Count) {
            int j = i;
            while (j < roadLanes.Count
                   && roadLanes[j].OriginIndex == roadLanes[i].OriginIndex
                   && roadLanes[j].TravelSign == roadLanes[i].TravelSign) {
                j++;
            }

            int count = j - i;
            for (int k = 0; k < count; k++) {
                LaneDraft draft = drafts[roadLanes[i + k].Draft];
                int previous = k > 0 ? roadLanes[i + k - 1].Draft : -1;
                int next = k + 1 < count ? roadLanes[i + k + 1].Draft : -1;
                if (roadLanes[i].TravelSign > 0) {
                    draft.LeftLane = previous;
                    draft.RightLane = next;
                } else {
                    draft.LeftLane = next;
                    draft.RightLane = previous;
                }
            }

            i = j;
        }
    }

    /// <summary>
    /// Drops successor/predecessor links whose endpoints are not geometrically continuous. A link is
    /// kept only when the successor's first sample lies within <see cref="LinkContinuityTolerance"/> of
    /// this lane's last sample. Dropped links are counted and sampled into the report (never silent).
    /// </summary>
    static void PruneDiscontinuousLinks(List<LaneDraft> drafts, TrafficGraphBuildReport report) {
        for (int i = 0; i < drafts.Count; i++) {
            LaneDraft draft = drafts[i];
            if (draft.Samples.Count == 0 || draft.Successors.Count == 0) {
                continue;
            }

            Vec3 end = draft.Samples[^1].Position;
            for (int s = draft.Successors.Count - 1; s >= 0; s--) {
                int successorIndex = draft.Successors[s];
                LaneDraft successor = drafts[successorIndex];
                float gap = successor.Samples.Count == 0
                    ? float.PositiveInfinity
                    : GraphMath.Length(GraphMath.Sub(successor.Samples[0].Position, end));
                if (gap <= LinkContinuityTolerance) {
                    continue;
                }

                draft.Successors.RemoveAt(s);
                successor.Predecessors.Remove(i);
                report.BrokenLinksDropped++;
                if (gap > report.BrokenLinkMaxGap && !float.IsInfinity(gap)) {
                    report.BrokenLinkMaxGap = gap;
                }

                report.AddExample($"broken link dropped lane={draft.LaneId}->{successor.LaneId} gap={gap:F2}");
            }
        }
    }

    /// <summary>
    /// Propagates the physical junction id along connector→connector chains. Every connector curve now
    /// receives the id of its own prefab placement when it is built, so this pass only fills rare holes
    /// (e.g. a curve that was added before the placement id existed). A connector reached from two
    /// different junction ids is *not* ambiguous any more: those are two physically distinct prefabs, and
    /// keeping the first id is the conservative choice. The old per-port id scheme reported ~130 such
    /// lanes because the same physical crossing used four different ids.
    /// </summary>
    static void PropagateJunctionIds(List<LaneDraft> drafts, TrafficGraphBuildReport report) {
        var connectorIndexByLane = new Dictionary<int, int>();
        var queue = new Queue<int>();
        for (int d = 0; d < drafts.Count; d++) {
            LaneDraft draft = drafts[d];
            if (draft.Kind != LaneKind.Connector || draft.LaneId < 0) {
                continue;
            }

            connectorIndexByLane[draft.LaneId] = d;
            if (draft.JunctionId >= 0) {
                queue.Enqueue(d);
            }
        }

        while (queue.Count > 0) {
            int d = queue.Dequeue();
            LaneDraft draft = drafts[d];
            for (int s = 0; s < draft.Successors.Count; s++) {
                if (!connectorIndexByLane.TryGetValue(draft.Successors[s], out int successorIndex)) {
                    continue; // successor is a road lane: the chain has left the junction footprint.
                }

                LaneDraft successor = drafts[successorIndex];
                if (successor.JunctionId < 0) {
                    successor.JunctionId = draft.JunctionId;
                    successor.SourcePddNode = draft.SourcePddNode;
                    report.InteriorConnectorsMarked++;
                    queue.Enqueue(successorIndex);
                }
            }
        }

        report.AmbiguousInteriorJunctions = 0;
        for (int d = 0; d < drafts.Count; d++) {
            LaneDraft draft = drafts[d];
            if (draft.Kind == LaneKind.Connector && draft.LaneId >= 0 && draft.JunctionId < 0) {
                report.InteriorConnectorsUnresolved++;
            }
        }
    }

    static void Link(List<LaneDraft> drafts, int from, int to) {
        if (from == to) {
            return;
        }
        LaneDraft source = drafts[from];
        if (!source.Successors.Contains(to)) {
            source.Successors.Add(to);
        }

        LaneDraft target = drafts[to];
        if (!target.Predecessors.Contains(from)) {
            target.Predecessors.Add(from);
        }
    }

    static void AddNodeLane(Dictionary<uint, List<int>> map, uint node, int draft) {
        if (!map.TryGetValue(node, out List<int>? list)) {
            list = new List<int>();
            map[node] = list;
        }

        list.Add(draft);
    }

    static void AddPort(Dictionary<uint, List<Port>> map, uint node, Port port) {
        if (!map.TryGetValue(node, out List<Port>? list)) {
            list = new List<Port>();
            map[node] = list;
        }

        list.Add(port);
    }

    static bool Matches(Port port, float lateral, Vec3 roadDirection, uint node, out float lateralDifference) {
        _ = node;
        lateralDifference = MathF.Abs(port.Lateral - lateral);
        // Direction is part of the evidence: a port that leaves/enters the same node but points the other
        // way (opposite carriageway / wrong turn) must never vote for this one-way hypothesis.
        return lateralDifference <= PortLateralTolerance
               && port.Height <= PortHeightTolerance
               && GraphMath.Dot(port.Direction, roadDirection) >= PortDirectionCos;
    }

    // ------------------------------------------------------------------ geometry

    /// <summary>
    /// Flattens a cubic Bezier lane centre with adaptive chord error and inserts samples so that no
    /// segment exceeds <see cref="MaxSegmentLength"/>. Forwards are unit tangents times
    /// <paramref name="travelSign"/>.
    /// </summary>
    static bool BuildSamples(
        Vec3 c1,
        Vec3 c2,
        Vec3 p0,
        Vec3 p1,
        float lateral,
        int travelSign,
        LaneDraft draft,
        out float length,
        out bool foldback) {
        length = 0f;
        foldback = false;
        var parameters = new List<float>(96) { 0f };
        // Flatten the *offset* curve, not the centreline: with a 13.5 m outer lane the same parameter
        // spacing leaves a much larger chord error, which the audit later flags as an opposed step.
        FlattenOffset(c1, c2, p0, p1, lateral, 0f, 1f, ChordTolerance, 0, parameters);
        draft.Samples.Clear();
        Vec3 previousPosition = default;
        Vec3 previousForward = default;
        Vec3 previousStepDirection = default;
        bool hasPrevious = false;
        bool hasStep = false;
        float s = 0f;
        int parameterCount = parameters.Count;
        for (int n = 0; n < parameterCount; n++) {
            // Backward lanes must visit the same centreline in reverse: position order and forwards
            // have to agree, otherwise P2 projects vehicles backwards along the lane (defect A).
            float t = parameters[travelSign < 0 ? parameterCount - 1 - n : n];
            Vec3 position = OffsetPoint(c1, c2, p0, p1, t, lateral);
            Vec3 tangent = BezierTangent(c1, c2, p0, p1, t);
            Vec3 forward = GraphMath.NormalizeOr(tangent, new Vec3(0f, 0f, 1f));
            if (travelSign < 0) {
                forward = GraphMath.Mul(forward, -1f);
            }

            if (!GraphMath.IsFinite(position) || !GraphMath.IsFinite(forward)) {
                return false;
            }

            if (!hasPrevious) {
                draft.Samples.Add(new LaneSample(position, forward, 0f));
                previousPosition = position;
                previousForward = forward;
                hasPrevious = true;
                continue;
            }

            float distance = GraphMath.Length(GraphMath.Sub(position, previousPosition));
            if (distance > GraphMath.Epsilon) {
                Vec3 stepDirection = GraphMath.Mul(GraphMath.Sub(position, previousPosition), 1f / distance);
                if (hasStep && GraphMath.Dot(previousStepDirection, stepDirection) < -0.25f) {
                    // The offset curve folded back on itself (inner lane radius <= lateral offset). Keep the
                    // samples but tell the caller so it can disable the lane instead of shipping a cusp.
                    foldback = true;
                }
                if (GraphMath.Dot(stepDirection, forward) < -0.25f) {
                    foldback = true;
                }
                previousStepDirection = stepDirection;
                hasStep = true;
            }

            if (distance > MaxSegmentLength) {
                int steps = (int)MathF.Ceiling(distance / MaxSegmentLength);
                for (int k = 1; k <= steps; k++) {
                    float fraction = (float)k / steps;
                    Vec3 intermediate = GraphMath.Lerp(previousPosition, position, fraction);
                    Vec3 intermediateForward = GraphMath.NormalizeOr(
                        GraphMath.Lerp(previousForward, forward, fraction),
                        forward);
                    s += distance / steps;
                    draft.Samples.Add(new LaneSample(intermediate, intermediateForward, s));
                }
            } else if (distance > GraphMath.Epsilon) {
                s += distance;
                draft.Samples.Add(new LaneSample(position, forward, s));
            }

            previousPosition = position;
            previousForward = forward;
        }

        if (s < MinLaneLength || draft.Samples.Count < 2) {
            draft.Samples.Clear();
            return false;
        }

        length = s;
        return true;
    }

    /// <summary>Adaptive flattening of the lateral-offset curve (<see cref="OffsetPoint"/>).</summary>
    static void FlattenOffset(Vec3 c1, Vec3 c2, Vec3 p0, Vec3 p1, float lateral, float t0, float t1,
        float tolerance, int depth, List<float> parameters) {
        Vec3 start = OffsetPoint(c1, c2, p0, p1, t0, lateral);
        Vec3 end = OffsetPoint(c1, c2, p0, p1, t1, lateral);
        Vec3 middle = OffsetPoint(c1, c2, p0, p1, (t0 + t1) * 0.5f, lateral);
        Vec3 chordMiddle = GraphMath.Lerp(start, end, 0.5f);
        if (depth >= 10 || GraphMath.Length(GraphMath.Sub(middle, chordMiddle)) <= tolerance) {
            parameters.Add(t1);
            return;
        }

        float tm = (t0 + t1) * 0.5f;
        FlattenOffset(c1, c2, p0, p1, lateral, t0, tm, tolerance, depth + 1, parameters);
        FlattenOffset(c1, c2, p0, p1, lateral, tm, t1, tolerance, depth + 1, parameters);
    }

    static void Flatten(Vec3 c1, Vec3 c2, Vec3 p0, Vec3 p1, float t0, float t1, float tolerance, int depth, List<float> parameters) {
        Vec3 start = Bezier(c1, c2, p0, p1, t0);
        Vec3 end = Bezier(c1, c2, p0, p1, t1);
        Vec3 middle = Bezier(c1, c2, p0, p1, (t0 + t1) * 0.5f);
        Vec3 chordMiddle = GraphMath.Lerp(start, end, 0.5f);
        if (depth >= 10 || GraphMath.Length(GraphMath.Sub(middle, chordMiddle)) <= tolerance) {
            parameters.Add(t1);
            return;
        }

        float tm = (t0 + t1) * 0.5f;
        Flatten(c1, c2, p0, p1, t0, tm, tolerance, depth + 1, parameters);
        Flatten(c1, c2, p0, p1, tm, t1, tolerance, depth + 1, parameters);
    }

    static Vec3 OffsetPoint(Vec3 c1, Vec3 c2, Vec3 p0, Vec3 p1, float t, float lateral) {
        Vec3 position = Bezier(c1, c2, p0, p1, t);
        if (MathF.Abs(lateral) <= GraphMath.Epsilon) {
            return position;
        }

        Vec3 tangent = BezierTangent(c1, c2, p0, p1, t);
        Vec3 right = GraphMath.Right(GraphMath.NormalizeOr(tangent, new Vec3(0f, 0f, 1f)));
        return GraphMath.Add(position, GraphMath.Mul(right, lateral));
    }

    static Vec3 Bezier(Vec3 c1, Vec3 c2, Vec3 p0, Vec3 p1, float t) {
        float u = 1f - t;
        float b0 = u * u * u;
        float b1 = 3f * u * u * t;
        float b2 = 3f * u * t * t;
        float b3 = t * t * t;
        return new Vec3(
            b0 * p0.x + b1 * c1.x + b2 * c2.x + b3 * p1.x,
            b0 * p0.y + b1 * c1.y + b2 * c2.y + b3 * p1.y,
            b0 * p0.z + b1 * c1.z + b2 * c2.z + b3 * p1.z);
    }

    static Vec3 BezierTangent(Vec3 c1, Vec3 c2, Vec3 p0, Vec3 p1, float t) {
        float u = 1f - t;
        Vec3 a = GraphMath.Mul(GraphMath.Sub(c1, p0), 3f * u * u);
        Vec3 b = GraphMath.Mul(GraphMath.Sub(c2, c1), 6f * u * t);
        Vec3 c = GraphMath.Mul(GraphMath.Sub(p1, c2), 3f * t * t);
        return GraphMath.Add(a, GraphMath.Add(b, c));
    }

    static Vec3 Apply(float[] rotation, Vec3 value) => new(
        rotation[0] * value.x + rotation[1] * value.y + rotation[2] * value.z,
        rotation[3] * value.x + rotation[4] * value.y + rotation[5] * value.z,
        rotation[6] * value.x + rotation[7] * value.y + rotation[8] * value.z);

    // ------------------------------------------------------------------ traffic signals

    /// <summary>
    /// Builds one <see cref="TrafficSignalPlan"/> per prefab placement that carries PDD light records.
    ///
    /// <para>Data layout recovered from the shipped <c>.pdd</c> files: every incoming lane curve stores a
    /// <c>lightTime</c> value (0/2/4 = phase group id; normalised here to 0/1/2), and the prefab carries up
    /// to four light heads. A light record is <c>pos(3f)</c> followed by a yaw-only quaternion
    /// <c>(w,x,y,z) = (dir.x, dir.y, dir.z, uData0)</c> — the stored "direction" components are
    /// <c>cos/sin</c> of the half angle (0 / ±0.7071 / ±1 for 0/90/180/270°), not a facing vector. The
    /// model's lamp face is -Z, so the lamp looks along <c>-Z</c> rotated by <c>yaw = 2*atan2(dir.z, dir.x)</c>.
    /// A light head is bound to the port whose oncoming traffic it faces (<c>facing ≈ -approach</c>); on
    /// all 29 shipped light-bearing prefabs this yields exactly one head per signalised port (93/93).</para>
    /// </summary>
    static void BuildSignalPlans(
        List<Placement> placements,
        Dictionary<int, int> junctionIds,
        Dictionary<long, int> signalPortIds,
        TrafficLaneGraphBuilder builder,
        TrafficGraphBuildReport report) {
        foreach (Placement placement in placements) {
            PddFile pdd = placement.Pdd;
            if (pdd.light == null || pdd.lightCount <= 0 || pdd.curve == null || pdd.node == null) {
                continue;
            }

            // Ports with incoming lanes: (junction id, group, world approach direction, world position).
            var portNodes = new List<(int Node, int Group, Vec3 Approach, Vec3 Position)>();
            for (int j = 0; j < pdd.nodeCount; j++) {
                PddFile.PNode pnode = pdd.node[j];
                if (pnode.inLane == null) {
                    continue;
                }

                int group = -1;
                Vec3 sum = default;
                int count = 0;
                for (int k = 0; k < pnode.inLane.Length; k++) {
                    int ci = pnode.inLane[k];
                    if (ci < 0 || ci >= pdd.curveCount) {
                        continue;
                    }

                    int authored = pdd.curve[ci].lightTime;
                    if (authored < 0) {
                        continue;
                    }

                    int normalised = authored / 2;
                    if (group < 0) {
                        group = normalised;
                    } else if (group != normalised) {
                        // One port may not belong to two phases (the controller keys lights by port). Keep the
                        // first authored group deterministically and report the data conflict.
                        report.SignalPortGroupConflicts++;
                    }

                    sum = GraphMath.Add(sum, GraphMath.NormalizeOr(pdd.curve[ci].startDir, new Vec3(0f, 0f, 1f)));
                    count++;
                }

                if (group < 0 || count == 0) {
                    continue;
                }

                long key = ((long)placement.OriginIndex << 32) | (uint)j;
                if (!signalPortIds.TryGetValue(key, out int signalPortId)) {
                    continue;
                }

                Vec3 approachWorld = GraphMath.NormalizeOr(Apply(placement.Rotation, sum), new Vec3(0f, 0f, 1f));
                Vec3 portWorld = GraphMath.Add(Apply(placement.Rotation, pnode.pos), placement.Translation);
                portNodes.Add((j, group, approachWorld, portWorld));
                _ = signalPortId;
            }

            if (portNodes.Count == 0) {
                continue;
            }

            // Compress the authored phase ids (e.g. {0,1,2}, {4,6}) into a dense 0..K-1 range. Using
            // max(authored)+1 left holes for sparse plans; the controller then cycled through a phantom
            // group with no ports, i.e. every approach showed red for one full phase.
            var authoredGroups = new List<int>(portNodes.Count);
            for (int p = 0; p < portNodes.Count; p++) {
                authoredGroups.Add(portNodes[p].Group);
            }
            authoredGroups.Sort();
            var groupMap = new Dictionary<int, int>(authoredGroups.Count);
            for (int g = 0; g < authoredGroups.Count; g++) {
                if (!groupMap.ContainsKey(authoredGroups[g])) {
                    groupMap[authoredGroups[g]] = groupMap.Count;
                }
            }
            int groupCount = groupMap.Count;
            bool compressed = false;
            for (int p = 0; p < portNodes.Count; p++) {
                int authored = portNodes[p].Group;
                int dense = groupMap[authored];
                if (dense != authored) {
                    compressed = true;
                }
                portNodes[p] = (portNodes[p].Node, dense, portNodes[p].Approach, portNodes[p].Position);
            }
            if (compressed) {
                report.SignalGroupCompressions++;
            }

            var lights = new TrafficSignalLight[pdd.lightCount];
            int lightCount = 0;
            for (int i = 0; i < pdd.lightCount; i++) {
                PddFile.Light light = pdd.light[i];
                Vec3 worldPosition = GraphMath.Add(Apply(placement.Rotation, light.pos), placement.Translation);
                // The PDD light record is pos(3f) followed by a yaw-only quaternion in (w,x,y,z) order:
                //   w = light.dir.x, x = light.dir.y (always 0), y = light.dir.z, z = light.uData0 (always 0).
                // Every shipped light is axis-aligned, so the stored "direction" is really
                // (cos(yaw/2), 0, sin(yaw/2)) — NOT a facing vector. The model's lamp face is -Z, so the
                // lamp looks along -Z rotated by yaw: face = (-sin(yaw), 0, -cos(yaw)).
                float halfCos = light.dir.x;
                float halfSin = light.dir.z;
                float yaw = 2f * MathF.Atan2(halfSin, halfCos);
                var faceLocal = new Vec3(-MathF.Sin(yaw), 0f, -MathF.Cos(yaw));
                Vec3 worldFacing = GraphMath.NormalizeOr(Apply(placement.Rotation, faceLocal),
                    new Vec3(0f, 0f, 1f));
                int bestPort = -1;
                float bestScore = float.MinValue;
                for (int p = 0; p < portNodes.Count; p++) {
                    Vec3 approach = portNodes[p].Approach;
                    // A light faces the oncoming traffic of the approach it controls: facing ≈ -approach.
                    float dot = -GraphMath.Dot(worldFacing, approach);
                    if (dot < 0.5f) {
                        continue; // does not face this approach (shipped data: dot ≈ 1.0)
                    }

                    float dx = worldPosition.x - portNodes[p].Position.x;
                    float dz = worldPosition.z - portNodes[p].Position.z;
                    float distance = MathF.Sqrt(dx * dx + dz * dz);
                    float score = dot - 0.02f * distance;
                    if (score > bestScore) {
                        bestScore = score;
                        bestPort = p;
                    }
                }

                if (bestPort < 0) {
                    report.SignalUnmatchedLights++;
                    continue;
                }

                lights[lightCount++] = new TrafficSignalLight {
                    Position = worldPosition,
                    Direction = worldFacing,
                    Group = portNodes[bestPort].Group,
                    StyleIndex = light.lightNum,
                };
            }

            if (lightCount == 0) {
                continue;
            }

            var plan = new TrafficSignalPlan {
                PlacementOrigin = placement.OriginIndex,
                IntersectionId = junctionIds.TryGetValue(placement.OriginIndex, out int physicalId)
                    ? physicalId
                    : -1,
                SignalPortIds = new int[portNodes.Count],
                JunctionGroups = new int[portNodes.Count],
                GroupCount = groupCount,
                Lights = new TrafficSignalLight[lightCount],
            };
            for (int p = 0; p < portNodes.Count; p++) {
                plan.SignalPortIds[p] =
                    signalPortIds[((long)placement.OriginIndex << 32) | (uint)portNodes[p].Node];
                plan.JunctionGroups[p] = portNodes[p].Group;
            }

            Array.Copy(lights, plan.Lights, lightCount);
            builder.AddSignalPlan(plan);
            report.SignalPlans++;
            report.SignalLights += lightCount;
            report.SignalJunctions += portNodes.Count;
            if (groupCount > report.SignalMaxGroups) {
                report.SignalMaxGroups = groupCount;
            }
        }
    }

    // ------------------------------------------------------------------ draft types

    sealed class LaneDraft {
        public LaneKind Kind;
        public int LaneId = -1;
        public float Width = TrafficRoadProfiles.LaneWidth;
        public float SpeedLimit = TrafficRoadProfiles.CitySpeedLimit;
        public bool AiForbidden;
        public byte ForbiddenReason;
        /// <summary>True when this is a one-way road lane whose travel direction could not be proven from
        /// prefab/verified-lane evidence; such lanes must never be used as direction evidence for other roads.</summary>
        public bool DirectionUnverified;
        public int SourceOrigin = -1;
        public int SourcePddNode = -1;
        public int JunctionId = -1;
        public int SignalPortId = -1;
        public uint LookId = Lane.NoLook;
        public sbyte LateralSide;
        public int TravelSign = 1;
        public float Lateral;
        public float Length;
        public readonly List<LaneSample> Samples = new();
        public uint StartNode = uint.MaxValue;
        public uint EndNode = uint.MaxValue;
        public Vec3 StartDirection;
        public Vec3 EndDirection;
        public float StartLateral;
        public float EndLateral;
        public float StartHeight;
        public float EndHeight;
        public int LeftLane = -1;
        public int RightLane = -1;
        public readonly List<int> Successors = new();
        public readonly List<int> Predecessors = new();
    }

    readonly struct RoadLaneInfo {
        public readonly int Draft;
        public readonly int OriginIndex;
        public readonly int TravelSign;
        public readonly float Lateral;

        public RoadLaneInfo(int draft, int originIndex, int travelSign, float lateral) {
            Draft = draft;
            OriginIndex = originIndex;
            TravelSign = travelSign;
            Lateral = lateral;
        }
    }

    readonly struct Port {
        public readonly int Draft;
        public readonly bool IsStart;
        public readonly float Lateral;
        public readonly Vec3 Direction;
        public readonly float Height;

        public Port(int draft, bool isStart, float lateral, Vec3 direction, float height) {
            Draft = draft;
            IsStart = isStart;
            Lateral = lateral;
            Direction = direction;
            Height = height;
        }
    }

    sealed class Placement {
        public int OriginIndex;
        public PddFile Pdd = null!;
        public int[] Map = [];
        public float[] Rotation = [];
        public Vec3 Translation;
        public int[] CurveDrafts = [];
        public int[] CurveLaneIds = [];
    }
}
