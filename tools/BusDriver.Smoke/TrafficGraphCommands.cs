using System;
using System.Collections.Generic;
using System.Globalization;
using BusDriver.Core;
using BusDriver.Core.fs;
using BusDriver.Core.traffic.graph;

namespace BusDriver.Smoke;

/// <summary>
/// Headless commands for the AI traffic static lane graph (P1).
/// <c>--traffic-graph-audit [profile|prefab|offsets|all]</c> dumps evidence used to freeze the
/// road-type lane profiles; <c>--traffic-graph-tests</c> runs the graph regression suite.
/// </summary>
static class TrafficGraphCommands {
    public static int Run(string[] args) {
        string cmd = args[0];
        try {
            if (cmd == "--traffic-graph-audit") {
                return RunAudit(args);
            }

            if (cmd == "--traffic-graph-tests") {
                return TrafficGraphTests.Run(args);
            }
        } catch (Exception e) {
            Console.WriteLine("TrafficGraph FAIL: " + e);
            return 1;
        }

        Console.WriteLine("unknown traffic-graph command: " + cmd);
        return 2;
    }

    static int RunAudit(string[] args) {
        string mode = args.Length > 1 ? args[1] : "all";
        GamePaths.MountGameData();
        if (!GamePaths.ValidateBase(out string reason)) {
            Console.WriteLine("base missing: " + reason);
            return 1;
        }

        var mbd = new MbdFile("/map/bus1.mbd");
        RoadDefLoader.EnsureLoaded();
        Cache.PreLoadPrefabDef();
        if (mode == "all" || mode == "graph") {
            return RunGraphAudit(mbd);
        }

        if (mode == "oneway") {
            return RunOneWayEvidence(mbd);
        }

        var probe = new M1Probe(mbd);
        switch (mode) {
            case "profile":
                probe.DumpLooks();
                break;
            case "prefab":
                probe.DumpPrefabPlacement();
                break;
            case "offsets":
                probe.DumpPortOffsets();
                break;
            case "pdd":
                probe.DumpPddStructure();
                break;
            case "dirs":
                probe.DumpLaneDirections();
                break;
            case "dirs2":
                probe.DumpLaneDirectionsByRole();
                break;
            default:
                probe.DumpLooks();
                probe.DumpPrefabPlacement();
                probe.DumpPortOffsets();
                probe.DumpPddStructure();
                probe.DumpLaneDirections();
                break;
        }

        return 0;
    }

    // ------------------------------------------------------------------ real map graph audit

    static int RunGraphAudit(MbdFile mbd) {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        TrafficGraphBuildResult result = TrafficGraphBuilder.Build(mbd);
        stopwatch.Stop();
        TrafficLaneGraph graph = result.Graph;
        Console.WriteLine("== TRAFFIC LANE GRAPH AUDIT (real map /map/bus1.mbd) ==");
        Console.WriteLine($"buildMs={stopwatch.ElapsedMilliseconds} version={graph.Version} lanes={graph.LaneCount} samples={graph.Samples.Length} spatialCells={graph.SpatialCellCount}");
        result.Report.Print();
        TrafficGraphAuditResult audit = TrafficGraphAudit.Run(graph, result.Report);
        audit.Print();

        // Junction identity distribution: P2 uses JunctionId as the whole-junction mutex key, so a small
        // number of distinct ids with huge per-junction lane counts means the ids are not globally unique.
        var junctionLaneCounts = new Dictionary<int, int>();
        for (int i = 0; i < graph.LaneCount; i++) {
            Lane lane = graph.Lanes[i];
            if (lane.Kind != LaneKind.Connector || lane.JunctionId < 0) {
                continue;
            }

            junctionLaneCounts.TryGetValue(lane.JunctionId, out int count);
            junctionLaneCounts[lane.JunctionId] = count + 1;
        }

        var junctionTop = new List<KeyValuePair<int, int>>(junctionLaneCounts);
        junctionTop.Sort((a, b) => b.Value != a.Value ? b.Value.CompareTo(a.Value) : a.Key.CompareTo(b.Key));
        string top = string.Empty;
        for (int i = 0; i < junctionTop.Count && i < 5; i++) {
            top += (i == 0 ? "j" : ", j") + junctionTop[i].Key + ":" + junctionTop[i].Value;
        }

        Console.WriteLine($"-- junction identity (connectors) distinct={junctionLaneCounts.Count} "
                          + $"maxLanes={audit.MaxJunctionLanes} top5={top}");

        Console.WriteLine("-- road look coverage (expected = roads x lanesPerSide x sides, disabled lanes are AI-forbidden) --");
        int totalExpected = 0;
        int totalEnabled = 0;
        int totalForbidden = 0;
        for (int i = 0; i < result.Report.LanesPerLook.Length; i++) {
            if (result.Report.RoadsPerLook[i] == 0 && result.Report.LanesPerLook[i] == 0
                && result.Report.ForbiddenLanesPerLook[i] == 0) {
                continue;
            }

            TrafficRoadProfiles.TryGet((uint)i, out TrafficRoadProfile profile);
            int expected = profile.LanesPerSide == 0
                ? 0
                : result.Report.RoadsPerLook[i] * profile.LanesPerSide * 2;
            totalExpected += expected;
            totalEnabled += result.Report.LanesPerLook[i];
            totalForbidden += result.Report.ForbiddenLanesPerLook[i];
            Console.WriteLine(
                $"  look {i,2} roads={result.Report.RoadsPerLook[i],4} expected={expected,5} "
                + $"enabled={result.Report.LanesPerLook[i],5} forbidden={result.Report.ForbiddenLanesPerLook[i],4} "
                + $"spawnable={audit.SpawnableLanesPerLook[i],4} verified={profile.Verified} "
                + $"lanesPerSide={profile.LanesPerSide} oneWay={profile.OneWay} speed={profile.SpeedLimit:F2}");
        }

        Console.WriteLine($"  TOTAL expected={totalExpected} enabled={totalEnabled} forbidden={totalForbidden}");

        Console.WriteLine("-- lane examples --");
        int shownRoad = 0;
        int shownConnector = 0;
        for (int i = 0; i < graph.LaneCount && (shownRoad < 5 || shownConnector < 5); i++) {
            Lane lane = graph.Lanes[i];
            if (lane.Kind == LaneKind.Road && shownRoad < 5) {
                PrintLane(graph, lane);
                shownRoad++;
            } else if (lane.Kind == LaneKind.Connector && shownConnector < 5) {
                PrintLane(graph, lane);
                shownConnector++;
            }
        }

        Console.WriteLine(audit.Pass ? "TrafficGraphAudit PASS" : "TrafficGraphAudit FAIL");
        return audit.Pass ? 0 : 1;
    }

    // ------------------------------------------------------------------ one-way direction evidence (task-9)

    static int RunOneWayEvidence(MbdFile mbd) {
        TrafficGraphBuildResult result = TrafficGraphBuilder.Build(mbd);
        Console.WriteLine("== ONE-WAY DIRECTION EVIDENCE (real map) ==");
        Console.WriteLine($"oneWayForward={result.Report.OneWayForward} oneWayBackward={result.Report.OneWayBackward} oneWayUnverified={result.Report.OneWayUnverified}");
        Console.WriteLine("legend: S/E = road start/end node; ports: [o|i]<lateral>/<dot(dir,nodeDir)>/d<distToNearestLaneCentre>; startLanes/endLanes = baked lanes starting/ending at that node");
        for (int i = 0; i < result.Report.OneWayDiagnostics.Count; i++) {
            Console.WriteLine("  " + result.Report.OneWayDiagnostics[i]);
        }

        Console.WriteLine("-- neighbour look analysis for one-way roads (anchor candidates at shared nodes) --");
        var verdict = new Dictionary<int, string>();
        for (int i = 0; i < result.Report.OneWayDiagnostics.Count; i++) {
            string line = result.Report.OneWayDiagnostics[i];
            string? originText = ReadValue(line, "origin=");
            string? verdictText = ReadValue(line, "verdict=");
            if (originText != null && verdictText != null) {
                verdict[int.Parse(originText, CultureInfo.InvariantCulture)] = verdictText;
            }
        }

        var nodeRoads = new Dictionary<uint, List<int>>();
        var roadOrigins = new List<int>();
        for (int i = 0; i < mbd.origins.Length; i++) {
            if (mbd.origins[i] is not MbdFile.Road road) {
                continue;
            }

            roadOrigins.Add(i);
            AddNodeRoad(nodeRoads, road.startIndex, i);
            AddNodeRoad(nodeRoads, road.endIndex, i);
        }

        int withTwoWayPeer = 0;
        int withVerifiedOneWayPeer = 0;
        int onlyUnverifiedPeers = 0;
        int noPeers = 0;
        int sharedPortNode = 0;
        for (int i = 0; i < roadOrigins.Count; i++) {
            int origin = roadOrigins[i];
            if (mbd.origins[origin] is not MbdFile.Road road) {
                continue;
            }

            if (!verdict.TryGetValue(origin, out string? v) || v != "unverified") {
                continue;
            }

            var peers = new SortedSet<int>();
            CollectPeers(nodeRoads, road.startIndex, origin, peers);
            CollectPeers(nodeRoads, road.endIndex, origin, peers);
            int twoWay = 0;
            int verifiedOneWay = 0;
            int unverifiedOneWay = 0;
            var peerText = new System.Text.StringBuilder();
            foreach (int peer in peers) {
                if (mbd.origins[peer] is not MbdFile.Road peerRoad) {
                    continue;
                }

                TrafficRoadProfiles.TryGet(peerRoad.roadNum, out TrafficRoadProfile peerProfile);
                peerText.Append(peerRoad.roadNum).Append('/').Append(peerProfile.OneWay ? '1' : '0').Append('/');
                if (!peerProfile.OneWay) {
                    twoWay++;
                } else if (verdict.TryGetValue(peer, out string? pv) && pv != "unverified") {
                    verifiedOneWay++;
                } else {
                    unverifiedOneWay++;
                }
            }

            if (peers.Count == 0) {
                noPeers++;
            } else if (twoWay > 0) {
                withTwoWayPeer++;
            } else if (verifiedOneWay > 0) {
                withVerifiedOneWayPeer++;
            } else {
                onlyUnverifiedPeers++;
            }

            if (peers.Count > 0) {
                sharedPortNode++;
            }

            Console.WriteLine($"  unverified origin={origin,5} look={road.roadNum,2} nodes={road.startIndex}/{road.endIndex} peers={peers.Count} twoWay={twoWay} verifiedOneWay={verifiedOneWay} unverifiedOneWay={unverifiedOneWay} peerLooks=[{peerText}]");
        }

        Console.WriteLine($"summary unverifiedWithTwoWayPeer={withTwoWayPeer} unverifiedWithVerifiedOneWayPeer={withVerifiedOneWayPeer} unverifiedOnlyUnverifiedPeers={onlyUnverifiedPeers} unverifiedNoPeers={noPeers} (roadsWithAnyPeer={sharedPortNode})");
        return 0;
    }

    static string? ReadValue(string line, string key) {
        int index = line.IndexOf(key, StringComparison.Ordinal);
        if (index < 0) {
            return null;
        }

        int start = index + key.Length;
        int end = line.IndexOf(' ', start);
        return (end < 0 ? line[start..] : line[start..end]).TrimEnd(']', ';');
    }

    static void AddNodeRoad(Dictionary<uint, List<int>> nodeRoads, uint node, int origin) {
        if (!nodeRoads.TryGetValue(node, out List<int>? list)) {
            list = new List<int>();
            nodeRoads[node] = list;
        }

        list.Add(origin);
    }

    static void CollectPeers(Dictionary<uint, List<int>> nodeRoads, uint node, int origin, SortedSet<int> peers) {
        if (!nodeRoads.TryGetValue(node, out List<int>? list)) {
            return;
        }

        for (int i = 0; i < list.Count; i++) {
            if (list[i] != origin) {
                peers.Add(list[i]);
            }
        }
    }

    static void PrintLane(TrafficLaneGraph graph, in Lane lane) {
        ReadOnlySpan<LaneSample> samples = graph.Samples.Slice(lane.FirstSample, lane.SampleCount);
        Vec3 first = samples[0].Position;
        Vec3 last = samples[^1].Position;
        Console.WriteLine(
            $"  lane {lane.Id,6} {lane.Kind,-9} len={lane.Length,7:F2} w={lane.Width:F1} speed={lane.SpeedLimit:F2}"
            + $" forbidden={(lane.AiForbidden ? 1 : 0)} look={lane.LookId} side={lane.LateralSide,2} junction={lane.JunctionId,4}"
            + $" succ={lane.SuccessorCount} pred={lane.PredecessorCount} left={lane.LeftLane} right={lane.RightLane}"
            + $" start=({first.x:F1},{first.y:F1},{first.z:F1}) end=({last.x:F1},{last.y:F1},{last.z:F1})");
    }
}

/// <summary>M1 evidence: road looks, MBD/prefab placement agreement and PDD port lateral offsets.</summary>
sealed class M1Probe {
    readonly MbdFile mbd;
    readonly List<MbdFile.Road> roads = [];
    readonly List<MbdFile.Prefab> prefabs = [];

    public M1Probe(MbdFile mbd) {
        this.mbd = mbd;
        for (int i = 0; i < mbd.origins.Length; i++) {
            if (mbd.origins[i] is MbdFile.Road r) {
                roads.Add(r);
            } else if (mbd.origins[i] is MbdFile.Prefab p) {
                prefabs.Add(p);
            }
        }
    }

    static Vec3 Sub(Vec3 a, Vec3 b) => new(a.x - b.x, a.y - b.y, a.z - b.z);
    static Vec3 Add(Vec3 a, Vec3 b) => new(a.x + b.x, a.y + b.y, a.z + b.z);
    static Vec3 Mul(Vec3 a, float s) => new(a.x * s, a.y * s, a.z * s);
    static float Dot(Vec3 a, Vec3 b) => a.x * b.x + a.y * b.y + a.z * b.z;
    static Vec3 Cross(Vec3 a, Vec3 b) =>
        new(a.y * b.z - a.z * b.y, a.z * b.x - a.x * b.z, a.x * b.y - a.y * b.x);
    static float Len(Vec3 a) => MathF.Sqrt(Dot(a, a));

    static Vec3 NormalizeOr(Vec3 a, Vec3 fallback) {
        float len = Len(a);
        return len > 1e-6f ? Mul(a, 1f / len) : fallback;
    }

    /// <summary>Flat right vector, same convention as SignPlacement.ComputeRight.</summary>
    static Vec3 Right(Vec3 forward) {
        float len = MathF.Sqrt(forward.x * forward.x + forward.z * forward.z);
        return len > 1e-6f ? new Vec3(-forward.z / len, 0f, forward.x / len) : new Vec3(1f, 0f, 0f);
    }

    static string F(float v) => v.ToString("0.000", CultureInfo.InvariantCulture);

    // ---------------------------------------------------------------- looks

    public void DumpLooks() {
        int lookCount = RoadDefLoader.GetLookCount();
        Console.WriteLine($"== LOOKS ({lookCount}) ==");
        Console.WriteLine("id | name | roadSize | roadOffset | laneCountL | laneCountR | oneWay | whiteStyle | centerLine | useWhiteHalf | doubleWLine | hasMarkings");
        for (uint i = 0; i < lookCount; i++) {
            var look = RoadDefLoader.GetLook(i);
            if (look == null) {
                Console.WriteLine($"{i} | <null>");
                continue;
            }

            Console.WriteLine(string.Join(" | ", new[] {
                i.ToString(CultureInfo.InvariantCulture),
                look.name ?? "",
                F(look.roadSize),
                F(look.roadOffset),
                look.laneCountLeft.ToString(CultureInfo.InvariantCulture),
                look.laneCountRight.ToString(CultureInfo.InvariantCulture),
                look.oneWay ? "1" : "0",
                look.whiteStyle.ToString(CultureInfo.InvariantCulture),
                look.centerLine.ToString(CultureInfo.InvariantCulture),
                look.useWhiteHalf ? "1" : "0",
                look.doubleWLine ? "1" : "0",
                look.HasLineMarkings() ? "1" : "0",
            }));
        }

        var counts = new Dictionary<uint, int>();
        var lengths = new Dictionary<uint, float>();
        var flags = new Dictionary<uint, (int terrain, int noTraffic, int city)>();
        float totalLength = 0f;
        foreach (var road in roads) {
            counts.TryGetValue(road.roadNum, out int c);
            counts[road.roadNum] = c + 1;
            float len = EstimateLength(road);
            lengths.TryGetValue(road.roadNum, out float l);
            lengths[road.roadNum] = l + len;
            totalLength += len;
            flags.TryGetValue(road.roadNum, out var f);
            if (HasFlag(road, MbdFile.Road.Flag.Terrain)) f.terrain++;
            if (HasFlag(road, MbdFile.Road.Flag.NoTraffic)) f.noTraffic++;
            if (HasFlag(road, MbdFile.Road.Flag.CityRoad)) f.city++;
            flags[road.roadNum] = f;
        }

        Console.WriteLine();
        Console.WriteLine($"== ROADS by look (roads={roads.Count}, totalLength={F(totalLength)} m) ==");
        Console.WriteLine("look | count | km | terrainOnly | noTraffic | city");
        for (uint i = 0; i < lookCount; i++) {
            counts.TryGetValue(i, out int c);
            if (c == 0) {
                continue;
            }

            lengths.TryGetValue(i, out float l);
            flags.TryGetValue(i, out var f);
            Console.WriteLine($"{i} | {c} | {F(l / 1000f)} | {f.terrain} | {f.noTraffic} | {f.city}");
        }
    }

    static bool HasFlag(MbdFile.Road road, MbdFile.Road.Flag flag) =>
        GameFlags.GetFlag(road.flag, (uint)flag);

    /// <summary>Chord length between the two endpoint nodes (lower bound of the Bezier length).</summary>
    float EstimateLength(MbdFile.Road road) {
        if (road.startIndex >= mbd.nodes.Length || road.endIndex >= mbd.nodes.Length) {
            return 0f;
        }

        return Len(Sub(mbd.nodes[road.endIndex].position, mbd.nodes[road.startIndex].position));
    }

    // ---------------------------------------------------------------- prefab placement

    sealed class Placement {
        public MbdFile.Prefab Prefab = null!;
        public PddFile Pdd = null!;
        public bool HasFrame;      // rigid fit succeeded
        public double[] R = new double[9]; // world = W0 + R * (local - V0)
        public Vec3 LocalOrigin;   // V0
        public Vec3 WorldOrigin;   // W0
        public float MaxResidual;
        public int ValidPairs;
        public int TotalPairs;
        public float FittedYawDeg;
        public float FittedRollDeg;
        public double FormulaErr;
        public int FormulaIndex = -1;
        public int[] PddToMbd = [];  // pdd node index -> MBD node index, -1 when unmapped
        public int MapShift;
        public int MapDir = 1;
    }

    readonly List<Placement> placements = [];

    /// <summary>
    /// Rotation of a placed prefab, mirroring <c>WorldCoordinateFix.UnityPrefabRotationBasis</c> without
    /// Godot: <c>R = Ry(-rotY) * Rz(-rotZ)</c> (the Z reflection in the placement code flips both angles;
    /// <c>prefab.rotY</c> is already the negated raw file value). <paramref name="sign"/> = +1 uses this
    /// hypothesis, -1 the opposite Y sign, so the data can decide.
    /// </summary>
    static double[] PrefabRotation(MbdFile.Prefab prefab, int sign) {
        double radY = prefab.rotY * Math.PI / 180.0 * sign;
        double radZ = prefab.rotZ * Math.PI / 180.0;
        return MatMul(Ry(-radY), Rz(-radZ));
    }

    /// <summary>Builds pddNode→mbdNode mapping for a candidate (shift, dir), -1 when the node is unusable.</summary>
    static void BuildMapping(MbdFile.Prefab prefab, int count, int shift, int dir, out int[] map) {
        map = new int[count];
        Array.Fill(map, -1);
        for (int i = 0; i < count; i++) {
            int pddIdx = ((dir * i + shift) % count + count) % count;
            map[pddIdx] = (int)prefab.indexs[i];
        }
    }

    /// <summary>
    /// Scores a mapping candidate by (a) the residual after estimating the translation that best fits
    /// all mapped node positions and (b) the worst direction mismatch between prefab node co-directions
    /// and MBD node directions. Directions are essential: junction nodes of symmetric prefabs are
    /// geometrically indistinguishable under a cyclic shift, only their authored directions break the tie.
    /// </summary>
    static double ScoreMapping(MbdFile mbd, PddFile pdd, MbdFile.Prefab prefab, double[] R, int[] map,
        out float maxResidual, out float maxDirErrDeg) {
        maxResidual = float.MaxValue;
        maxDirErrDeg = float.MaxValue;
        int n = 0;
        double tx = 0, ty = 0, tz = 0;
        for (int j = 0; j < map.Length; j++) {
            if (map[j] < 0) {
                continue;
            }

            Vec3 rv = Apply(R, pdd.node[j].pos);
            Vec3 w = mbd.nodes[map[j]].position;
            tx += w.x - rv.x;
            ty += w.y - rv.y;
            tz += w.z - rv.z;
            n++;
        }

        if (n == 0) {
            return double.MaxValue;
        }

        tx /= n;
        ty /= n;
        tz /= n;
        float maxRes = 0f, maxDir = 0f;
        for (int j = 0; j < map.Length; j++) {
            if (map[j] < 0) {
                continue;
            }

            Vec3 rv = Apply(R, pdd.node[j].pos);
            Vec3 w = mbd.nodes[map[j]].position;
            float dx = (float)(rv.x + tx - w.x);
            float dy = (float)(rv.y + ty - w.y);
            float dz = (float)(rv.z + tz - w.z);
            float res = MathF.Sqrt(dx * dx + dy * dy + dz * dz);
            if (res > maxRes) {
                maxRes = res;
            }

            Vec3 rd = Apply(R, pdd.node[j].dir);
            Vec3 wd = mbd.nodes[map[j]].direction;
            float rdl = MathF.Sqrt(rd.x * rd.x + rd.y * rd.y + rd.z * rd.z);
            float wdl = MathF.Sqrt(wd.x * wd.x + wd.y * wd.y + wd.z * wd.z);
            if (rdl > 1e-4f && wdl > 1e-4f) {
                float cos = (rd.x * wd.x + rd.y * wd.y + rd.z * wd.z) / (rdl * wdl);
                cos = Math.Clamp(cos, -1f, 1f);
                float angle = MathF.Acos(cos) * (180f / MathF.PI);
                if (angle > maxDir) {
                    maxDir = angle;
                }
            }
        }

        maxResidual = maxRes;
        maxDirErrDeg = maxDir;
        return maxRes + maxDir * 0.05f;
    }

    public void DumpPrefabPlacement() {
        Console.WriteLine();
        Console.WriteLine($"== PREFAB PLACEMENT (instances={prefabs.Count}) ==");
        int mappedCount = 0, unmapped = 0, ruleShift = 0, ruleDir = 0, ruleNegShift = 0;
        int twoNode = 0, dirBad = 0;
        float maxResidual = 0f, maxDirErr = 0f, maxPairErr = 0f;
        var shiftCounts = new Dictionary<(int shift, int dir), int>();
        var signCounts = new Dictionary<int, int>();

        foreach (var prefab in prefabs) {
            var pdd = Cache.GetPdd(prefab.prefabNum);
            if (pdd == null) {
                continue;
            }
            var placement = new Placement { Prefab = prefab, Pdd = pdd };
            placements.Add(placement);
            int count = Math.Min(prefab.indexs.Length, pdd.nodeCount);
            placement.TotalPairs = count;
            if (count <= 0) {
                unmapped++;
                continue;
            }

            if (count < 3) {
                twoNode++;
            }

            int bestShift = -1, bestDir = 1, bestSign = 1;
            double bestScore = double.MaxValue;
            float bestRes = 0f, bestDirErr = 0f;
            int[] bestMap = [];
            for (int sign = 1; sign >= -1; sign -= 2) {
                double[] R = PrefabRotation(prefab, sign);
                for (int dir = 1; dir >= -1; dir -= 2) {
                    for (int shift = 0; shift < count; shift++) {
                        BuildMapping(prefab, count, shift, dir, out var map);
                        double score = ScoreMapping(mbd, pdd, prefab, R, map, out float res, out float derr);
                        if (score < bestScore) {
                            bestScore = score;
                            bestShift = shift;
                            bestDir = dir;
                            bestSign = sign;
                            bestRes = res;
                            bestDirErr = derr;
                            bestMap = map;
                        }
                    }
                }
            }

            if (bestShift < 0) {
                unmapped++;
                continue;
            }

            mappedCount++;
            shiftCounts.TryGetValue((bestShift, bestDir), out int sc);
            shiftCounts[(bestShift, bestDir)] = sc + 1;
            signCounts.TryGetValue(bestSign, out int sgc);
            signCounts[bestSign] = sgc + 1;

            var prefabRot = PrefabRotation(prefab, bestSign);
            placement.HasFrame = true;
            placement.R = prefabRot;
            placement.MaxResidual = bestRes;
            placement.PddToMbd = bestMap;
            placement.MapShift = bestShift;
            placement.MapDir = bestDir;
            placement.ValidPairs = count;
            if (bestRes > maxResidual) {
                maxResidual = bestRes;
            }

            if (bestDirErr > maxDirErr) {
                maxDirErr = bestDirErr;
            }

            if (bestDirErr > 15f) {
                dirBad++;
            }

            for (int j = 0; j < bestMap.Length; j++) {
                if (bestMap[j] >= 0) {
                    placement.LocalOrigin = pdd.node[j].pos;
                    placement.WorldOrigin = mbd.nodes[bestMap[j]].position;
                    break;
                }
            }

            ExtractYawRoll(prefabRot, out placement.FittedYawDeg, out placement.FittedRollDeg);

            if (bestShift == prefab.nodeIndex && bestDir == 1) {
                ruleShift++;
            }

            int neg = ((-prefab.nodeIndex) % count + count) % count;
            if (bestShift == neg && bestDir == 1) {
                ruleNegShift++;
            }

            for (int i = 0; i < bestMap.Length; i++) {
                if (bestMap[i] < 0) continue;
                for (int j = i + 1; j < bestMap.Length; j++) {
                    if (bestMap[j] < 0) continue;
                    double dl = Len(Sub(pdd.node[i].pos, pdd.node[j].pos));
                    double dw = Len(Sub(mbd.nodes[bestMap[i]].position, mbd.nodes[bestMap[j]].position));
                    double err = Math.Abs(dl - dw);
                    if (err > maxPairErr) {
                        maxPairErr = (float)err;
                    }
                }
            }
        }

        Console.WriteLine($"instances={prefabs.Count} mapped={mappedCount} unmapped={unmapped} twoNodePdds={twoNode}");
        Console.WriteLine($"chosen residual max={F(maxResidual)} m, maxNodeDirError={F(maxDirErr)} deg, dirBad(>15deg)={dirBad}, maxPairwiseDistanceError={F(maxPairErr)} m");
        Console.WriteLine($"mapping rule: shift==prefab.nodeIndex&&dir=1 -> {ruleShift}/{mappedCount}; shift==(-nodeIndex)&&dir=1 -> {ruleNegShift}/{mappedCount}");
        Console.WriteLine($"rotation sign: Ry(-rotY)={signCounts.GetValueOrDefault(1)} Ry(+rotY)={signCounts.GetValueOrDefault(-1)}");
        Console.WriteLine("chosen (shift,dir) histogram:");
        foreach (var kv in shiftCounts) {
            Console.WriteLine($"  shift={kv.Key.shift} dir={kv.Key.dir} count={kv.Value}");
        }

        Console.WriteLine("instance dump: lookNum prefabNum pddNodes pddCurves rotY rotZ nodeIndex chosen fitResidual dirErrDeg yawFit");
        for (int i = 0; i < placements.Count; i++) {
            var p = placements[i];
            var prefab = p.Prefab;
            Console.WriteLine(string.Join(" ", new[] {
                prefab.lookNum.ToString(CultureInfo.InvariantCulture),
                prefab.prefabNum.ToString(CultureInfo.InvariantCulture),
                p.Pdd.nodeCount.ToString(CultureInfo.InvariantCulture),
                p.Pdd.curveCount.ToString(CultureInfo.InvariantCulture),
                prefab.rotY.ToString(CultureInfo.InvariantCulture),
                prefab.rotZ.ToString(CultureInfo.InvariantCulture),
                prefab.nodeIndex.ToString(CultureInfo.InvariantCulture),
                p.HasFrame ? $"{p.MapShift}/{p.MapDir}" : "-",
                p.HasFrame ? F(p.MaxResidual) : "-",
                p.HasFrame ? F(p.FittedRollDeg) : "-",
                p.HasFrame ? F(p.FittedYawDeg) : "-",
            }));
        }

        int totalPddNodes = 0, totalPddCurves = 0, nonNegIn = 0, nonNegOut = 0;
        int exactAttach = 0, nearAttach = 0, badAttach = 0;
        float maxAttachDist = 0f;
        foreach (var p in placements) {
            var pdd = p.Pdd;
            totalPddNodes += pdd.nodeCount;
            totalPddCurves += pdd.curveCount;
            foreach (var node in pdd.node) {
                foreach (int k in node.inLane) {
                    if (k >= 0) nonNegIn++;
                }

                foreach (int k in node.outLane) {
                    if (k >= 0) nonNegOut++;
                }
            }

            for (int i = 0; i < pdd.nodeCount; i++) {
                var pnode = pdd.node[i];
                for (int k = 0; k < 8; k++) {
                    int ci = pnode.inLane[k];
                    if (ci >= 0 && ci < pdd.curveCount) {
                        float d = Len(Sub(pdd.curve[ci].endPos, pnode.pos));
                        if (d > maxAttachDist) maxAttachDist = d;
                        if (d < 0.05f) exactAttach++;
                        else if (d < 16f) nearAttach++;
                        else badAttach++;
                    }

                    int co = pnode.outLane[k];
                    if (co >= 0 && co < pdd.curveCount) {
                        float d = Len(Sub(pdd.curve[co].startPos, pnode.pos));
                        if (d > maxAttachDist) maxAttachDist = d;
                        if (d < 0.05f) exactAttach++;
                        else if (d < 16f) nearAttach++;
                        else badAttach++;
                    }
                }
            }
        }

        Console.WriteLine($"pddNodes={totalPddNodes} pddCurves={totalPddCurves} nonNegInLane={nonNegIn} nonNegOutLane={nonNegOut}");
        Console.WriteLine($"inLane/outLane geometric attachment: exact(<0.05m)={exactAttach} near(<16m)={nearAttach} bad(>16m)={badAttach} maxAttachDist={F(maxAttachDist)}");
    }

    /// <summary>
    /// Fits a rigid transform local→world from node correspondences. Uses an orthonormal frame built
    /// from the three most independent node pairs, then measures the residual over all pairs.
    /// </summary>
    static bool TryFitRigid(List<Vec3> v, List<Vec3> w, out double[] R, out Vec3 localOrigin, out Vec3 worldOrigin, out float maxResidual) {
        R = new double[9];
        localOrigin = Vec3.Zero;
        worldOrigin = Vec3.Zero;
        maxResidual = float.MaxValue;
        if (v.Count < 3) {
            return false;
        }

        int i0 = 0;
        int i1 = -1;
        float bestLen = 0f;
        for (int i = 1; i < v.Count; i++) {
            float len = Len(Sub(v[i], v[0]));
            if (len > bestLen) {
                bestLen = len;
                i1 = i;
            }
        }

        if (i1 < 0 || bestLen < 0.05f) {
            return false;
        }

        Vec3 e1 = NormalizeOr(Sub(v[i1], v[0]), new Vec3(1f, 0f, 0f));
        int i2 = -1;
        float bestArea = 0f;
        for (int i = 1; i < v.Count; i++) {
            Vec3 d = Sub(v[i], v[0]);
            Vec3 perp = Sub(d, Mul(e1, Dot(d, e1)));
            float area = Len(perp);
            if (area > bestArea) {
                bestArea = area;
                i2 = i;
            }
        }

        if (i2 < 0 || bestArea < 0.05f) {
            return false;
        }

        Vec3 e2 = NormalizeOr(Sub(Sub(v[i2], v[0]), Mul(e1, Dot(Sub(v[i2], v[0]), e1))), new Vec3(0f, 1f, 0f));
        Vec3 e3 = Cross(e1, e2);

        // Same construction on the world side, using the SAME node picks.
        Vec3 f1 = NormalizeOr(Sub(w[i1], w[0]), new Vec3(1f, 0f, 0f));
        Vec3 wd2 = Sub(w[i2], w[0]);
        Vec3 f2 = NormalizeOr(Sub(wd2, Mul(f1, Dot(wd2, f1))), new Vec3(0f, 1f, 0f));
        Vec3 f3 = Cross(f1, f2);

        // R = f1*e1^T + f2*e2^T + f3*e3^T maps e_k -> f_k.
        double[] r = new double[9];
        AddOuter(r, f1, e1);
        AddOuter(r, f2, e2);
        AddOuter(r, f3, e3);
        R = r;
        localOrigin = v[0];
        worldOrigin = w[0];

        float worst = 0f;
        for (int i = 0; i < v.Count; i++) {
            Vec3 pred = Add(worldOrigin, Apply(R, Sub(v[i], localOrigin)));
            float err = Len(Sub(pred, w[i]));
            if (err > worst) {
                worst = err;
            }
        }

        maxResidual = worst;
        return true;
    }

    static void AddOuter(double[] r, Vec3 a, Vec3 b) {
        r[0] += a.x * b.x; r[1] += a.x * b.y; r[2] += a.x * b.z;
        r[3] += a.y * b.x; r[4] += a.y * b.y; r[5] += a.y * b.z;
        r[6] += a.z * b.x; r[7] += a.z * b.y; r[8] += a.z * b.z;
    }

    static Vec3 Apply(double[] r, Vec3 v) => new(
        (float)(r[0] * v.x + r[1] * v.y + r[2] * v.z),
        (float)(r[3] * v.x + r[4] * v.y + r[5] * v.z),
        (float)(r[6] * v.x + r[7] * v.y + r[8] * v.z));

    static void ExtractYawRoll(double[] r, out float yawDeg, out float rollDeg) {
        // R = R_y(yaw) * R_z(roll) in Godot's vector-transform convention:
        // R_y(a) = [[c,0,s],[0,1,0],[-s,0,c]], R_z(b) = [[c,-s,0],[s,c,0],[0,0,1]].
        yawDeg = MathF.Atan2((float)r[2], (float)r[8]) * (180f / MathF.PI);
        rollDeg = MathF.Atan2((float)r[3], (float)r[4]) * (180f / MathF.PI);
    }

    static double FormulaError(MbdFile.Prefab prefab, int candidate, double[] fitted) {
        double ry = prefab.rotY * Math.PI / 180.0 * -1.0; // stored already negated by the reader
        double rz = prefab.rotZ * Math.PI / 180.0;
        double[] ryPos = Ry(ry);
        double[] ryNeg = Ry(-ry);
        double[] rzPos = Rz(rz);
        double[] rzNeg = Rz(-rz);
        double[] cand = candidate switch {
            0 => ryPos,
            1 => ryNeg,
            2 => MatMul(ryPos, rzPos),
            3 => MatMul(ryNeg, rzPos),
            4 => MatMul(ryPos, rzNeg),
            5 => MatMul(rzPos, ryPos),
            6 => MatMul(ryNeg, rzNeg),
            _ => Identity(),
        };
        double err = 0;
        for (int i = 0; i < 9; i++) {
            err += Math.Abs(cand[i] - fitted[i]);
        }

        return err / 9.0;
    }

    static double[] Identity() { var m = new double[9]; m[0] = m[4] = m[8] = 1; return m; }

    static double[] Ry(double a) {
        double c = Math.Cos(a), s = Math.Sin(a);
        return [c, 0, s, 0, 1, 0, -s, 0, c];
    }

    static double[] Rz(double a) {
        double c = Math.Cos(a), s = Math.Sin(a);
        return [c, -s, 0, s, c, 0, 0, 0, 1];
    }

    static double[] MatMul(double[] a, double[] b) {
        var r = new double[9];
        for (int i = 0; i < 3; i++) {
            for (int j = 0; j < 3; j++) {
                double sum = 0;
                for (int k = 0; k < 3; k++) {
                    sum += a[i * 3 + k] * b[k * 3 + j];
                }

                r[i * 3 + j] = sum;
            }
        }

        return r;
    }

    // ---------------------------------------------------------------- port offsets

    /// <summary>
    /// Derives the real lane-centre lateral offsets from the PDD junction prefabs. Every prefab node
    /// maps exactly onto an MBD road node; the lanes attached to it start/end at that node plane and are
    /// offset laterally. Verified from prefab structure dumps: <c>node.inLane[k]</c> is a curve that
    /// STARTS at the node, <c>node.outLane[k]</c> one that ENDS at the node. Grouping the lateral offset
    /// by the road look touching the node gives the per-look lane-centre table used to freeze profiles.
    /// </summary>
    public void DumpPortOffsets() {
        Console.WriteLine();
        Console.WriteLine("== PDD PORT LATERAL OFFSETS ==");
        if (placements.Count == 0) {
            DumpPrefabPlacement();
        }

        var nodeRoads = new Dictionary<uint, List<MbdFile.Road>>();
        foreach (var road in roads) {
            AddNodeRoadSimple(nodeRoads, road.startIndex, road);
            AddNodeRoadSimple(nodeRoads, road.endIndex, road);
        }

        var lookNums = new Dictionary<uint, int>();
        foreach (var pl in placements) {
            lookNums.TryGetValue(pl.Prefab.lookNum, out int c);
            lookNums[pl.Prefab.lookNum] = c + 1;
        }

        Console.Write("prefab.lookNum histogram:");
        foreach (var kv in lookNums.OrderBy(k => k.Key)) {
            Console.Write($" {kv.Key}:{kv.Value}");
        }

        Console.WriteLine();

        var perLookSide = new Dictionary<(uint look, int side), List<float>>();
        var longSamples = new List<float>();
        var heightSamples = new List<float>();
        int attachNoRoad = 0, inCount = 0, outCount = 0, attachPairs = 0;

        foreach (var pl in placements) {
            if (!pl.HasFrame) {
                continue;
            }

            var pdd = pl.Pdd;
            Vec3 t = Sub(pl.WorldOrigin, Apply(pl.R, pl.LocalOrigin));
            for (int j = 0; j < pdd.nodeCount; j++) {
                int mbdNode = pl.PddToMbd[j];
                if (mbdNode < 0 || mbdNode >= mbd.nodes.Length) {
                    continue;
                }

                if (!nodeRoads.TryGetValue((uint)mbdNode, out var list) || list.Count == 0) {
                    attachNoRoad++;
                    continue;
                }

                Vec3 worldNode = mbd.nodes[mbdNode].position;
                Vec3 fwd = NormalizeOr(mbd.nodes[mbdNode].direction, new Vec3(0f, 0f, 1f));
                Vec3 right = Right(fwd);
                var looks = new List<uint>();
                foreach (var road in list) {
                    if (!looks.Contains(road.roadNum)) {
                        looks.Add(road.roadNum);
                    }
                }

                for (int k = 0; k < 8; k++) {
                    int ci = pdd.node[j].inLane[k];
                    if (ci >= 0 && ci < pdd.curveCount) {
                        inCount++;
                        Vec3 wp = Add(Apply(pl.R, pdd.curve[ci].startPos), t);
                        RecordOffset(perLookSide, looks, wp, worldNode, fwd, right, longSamples, heightSamples);
                        attachPairs += looks.Count;
                    }

                    int co = pdd.node[j].outLane[k];
                    if (co >= 0 && co < pdd.curveCount) {
                        outCount++;
                        Vec3 wp = Add(Apply(pl.R, pdd.curve[co].endPos), t);
                        RecordOffset(perLookSide, looks, wp, worldNode, fwd, right, longSamples, heightSamples);
                        attachPairs += looks.Count;
                    }
                }
            }
        }

        float maxLong = 0f, maxHeight = 0f;
        foreach (float v in longSamples) {
            if (MathF.Abs(v) > maxLong) maxLong = MathF.Abs(v);
        }

        foreach (float v in heightSamples) {
            if (MathF.Abs(v) > maxHeight) maxHeight = MathF.Abs(v);
        }

        Console.WriteLine($"curveAttachments in={inCount} out={outCount} nodeWithoutRoad={attachNoRoad} pairs={attachPairs} max|long|={F(maxLong)} m max|height|={F(maxHeight)} m");
        Console.WriteLine("look | side | count | meanLat | minLat | maxLat | distinct | roadSize | roadOffset | laneL | laneR | oneWay | whiteStyle | centerLine | name");
        foreach (var key in perLookSide.Keys.OrderBy(k => k.look).ThenBy(k => k.side)) {
            var list = perLookSide[key];
            float mean = 0f, min = float.MaxValue, max = float.MinValue;
            foreach (float v in list) {
                mean += v;
                if (v < min) min = v;
                if (v > max) max = v;
            }

            mean /= list.Count;
            var look = RoadDefLoader.GetLook(key.look);
            var distinct = new SortedDictionary<float, int>();
            foreach (float v in list) {
                float r = MathF.Round(v * 4f) / 4f;
                distinct.TryGetValue(r, out int dc);
                distinct[r] = dc + 1;
            }

            Console.Write($"{key.look} | {(key.side > 0 ? "R" : "L"),2} | {list.Count,4} | {F(mean),8} | {F(min),8} | {F(max),8} | ");
            foreach (var kv in distinct) {
                Console.Write($"{kv.Key:F2}x{kv.Value} ");
            }

            Console.WriteLine($"| {look?.roadSize} | {look?.roadOffset} | {look?.laneCountLeft} | {look?.laneCountRight} | {look?.oneWay} | {look?.whiteStyle} | {look?.centerLine} | {look?.name}");
        }

        Console.WriteLine();
        Console.WriteLine("combined distinct |lat| per look (lane-centre candidates):");
        foreach (var key in perLookSide.Keys.Select(k => k.look).Distinct().OrderBy(k => k)) {
            var vals = new SortedDictionary<float, int>();
            foreach (var side in new[] { -1, 1 }) {
                if (!perLookSide.TryGetValue((key, side), out var list)) {
                    continue;
                }

                foreach (float v in list) {
                    float r = MathF.Round(MathF.Abs(v) * 4f) / 4f;
                    vals.TryGetValue(r, out int c);
                    vals[r] = c + 1;
                }
            }

            Console.Write($"  look {key} ({RoadDefLoader.GetLook(key)?.name}): ");
            foreach (var kv in vals) {
                Console.Write($"{kv.Key:F2}x{kv.Value} ");
            }

            Console.WriteLine();
        }
    }

    static void AddNodeRoadSimple(Dictionary<uint, List<MbdFile.Road>> map, uint node, MbdFile.Road road) {
        if (node >= 1u << 30) {
            return;
        }

        if (!map.TryGetValue(node, out var list)) {
            list = [];
            map[node] = list;
        }

        list.Add(road);
    }

    static void RecordOffset(
        Dictionary<(uint look, int side), List<float>> perLookSide,
        List<uint> looks,
        Vec3 worldPoint,
        Vec3 worldNode,
        Vec3 fwd,
        Vec3 right,
        List<float> longSamples,
        List<float> heightSamples) {
        Vec3 d = Sub(worldPoint, worldNode);
        float lateral = Dot(d, right);
        float longitudinal = Dot(d, fwd);
        float height = d.y;
        longSamples.Add(longitudinal);
        heightSamples.Add(height);
        int side = lateral >= 0f ? 1 : -1;
        foreach (uint look in looks) {
            if (!perLookSide.TryGetValue((look, side), out var list)) {
                list = [];
                perLookSide[(look, side)] = list;
            }

            list.Add(lateral);
        }
    }


    static void AddNodeRoad(Dictionary<uint, List<(MbdFile.Road, bool)>> map, uint node, MbdFile.Road road, bool atStart) {
        if (node >= 1u << 30) {
            return;
        }

        if (!map.TryGetValue(node, out var list)) {
            list = [];
            map[node] = list;
        }

        list.Add((road, atStart));
    }
    // ---------------------------------------------------------------- PDD structure decode

    /// <summary>
    /// Decodes the PDD lane/port semantics from data: which curve ends the inLane/outLane slots point
    /// at, whether those ends sit on the node (and in which local direction), and how curve next/prve
    /// chains relate to node slots. Needed before any connector can be trusted.
    /// </summary>
    public void DumpPddStructure() {
        Console.WriteLine();
        Console.WriteLine("== PDD NODE/CURVE STRUCTURE ==");
        if (placements.Count == 0) {
            DumpPrefabPlacement();
        }

        var seen = new HashSet<uint>();
        var unique = new List<Placement>();
        foreach (var pl in placements) {
            if (seen.Add(pl.Prefab.prefabNum)) {
                unique.Add(pl);
            }
        }

        Console.WriteLine($"uniquePrefabTypes={unique.Count}");
        int curves = 0, nextRefs = 0, prveRefs = 0, badNext = 0, badPrve = 0;
        int inRefs = 0, outRefs = 0, badIn = 0, badOut = 0;
        int inMinus = 0, outMinus = 0;
        var longBins = new int[13];
        var latBins = new int[13];
        var heightBins = new int[6];
        var longBinsOut = new int[13];
        var latBinsOut = new int[13];
        float maxInValue = -1f, maxOutValue = -1f;
        int curveNodeMatchesIn = 0, curveNodeMatchesOut = 0;

        foreach (var pl in unique) {
            var pdd = pl.Pdd;
            var pn = pdd.node;
            curves += pdd.curveCount;
            foreach (var c in pdd.curve) {
                foreach (int n in c.next) {
                    if (n < 0) continue;
                    nextRefs++;
                    if (n >= pdd.curveCount) badNext++;
                }

                foreach (int p in c.prve) {
                    if (p < 0) continue;
                    prveRefs++;
                    if (p >= pdd.curveCount) badPrve++;
                }
            }

            for (int i = 0; i < pdd.nodeCount; i++) {
                var node = pn[i];
                Vec3 fwd = NormalizeOr(node.dir, new Vec3(0f, 0f, 1f));
                Vec3 right = Right(fwd);
                Vec3 up = Cross(right, fwd);

                for (int k = 0; k < 8; k++) {
                    int ci = node.inLane[k];
                    if (ci < 0) {
                        if (ci == -1) inMinus++;
                        continue;
                    }

                    inRefs++;
                    if (ci >= pdd.curveCount) {
                        badIn++;
                        continue;
                    }

                    if (ci > maxInValue) maxInValue = ci;
                    Vec3 d = Sub(pdd.curve[ci].endPos, node.pos);
                    RecordBin(longBins, latBins, heightBins, d, fwd, right, up);
                    if (Len(d) < 0.05f) curveNodeMatchesIn++;
                }

                for (int k = 0; k < 8; k++) {
                    int co = node.outLane[k];
                    if (co < 0) {
                        if (co == -1) outMinus++;
                        continue;
                    }

                    outRefs++;
                    if (co >= pdd.curveCount) {
                        badOut++;
                        continue;
                    }

                    if (co > maxOutValue) maxOutValue = co;
                    Vec3 d = Sub(pdd.curve[co].startPos, node.pos);
                    RecordBin(longBinsOut, latBinsOut, heightBins, d, fwd, right, up);
                    if (Len(d) < 0.05f) curveNodeMatchesOut++;
                }
            }
        }

        Console.WriteLine($"curveCount={curves} nextRefs={nextRefs} (bad={badNext}) prveRefs={prveRefs} (bad={badPrve})");
        Console.WriteLine($"inLaneRefs={inRefs} bad={badIn} endPosOnNode(<5cm)={curveNodeMatchesIn} maxIdx={maxInValue}");
        Console.WriteLine($"outLaneRefs={outRefs} bad={badOut} startPosOnNode(<5cm)={curveNodeMatchesOut} maxIdx={maxOutValue}");
        Console.WriteLine("inLane endPos delta bins (|long|,|lat|,|h| in 0.1m / 0.2m):");
        DumpBins(longBins, latBins, heightBins);
        Console.WriteLine("outLane startPos delta bins:");
        DumpBins(longBinsOut, latBinsOut, heightBins);

        int dumpCount = 0;
        foreach (var pl in unique) {
            if (dumpCount >= 6) break;
            var pdd = pl.Pdd;
            Console.WriteLine($"-- prefabNum={pl.Prefab.prefabNum} lookNum={pl.Prefab.lookNum} nodeIndex={pl.Prefab.nodeIndex} nodes={pdd.nodeCount} curves={pdd.curveCount} rotY={pl.Prefab.rotY} rotZ={pl.Prefab.rotZ}");
            for (int i = 0; i < pdd.nodeCount; i++) {
                var node = pdd.node[i];
                Console.Write($"  node[{i}] pos=({F(node.pos.x)},{F(node.pos.y)},{F(node.pos.z)}) dir=({F(node.dir.x)},{F(node.dir.y)},{F(node.dir.z)}) in=[");
                for (int k = 0; k < 8; k++) {
                    if (node.inLane[k] >= 0) Console.Write($"{node.inLane[k]} ");
                }

                Console.Write("] out=[");
                for (int k = 0; k < 8; k++) {
                    if (node.outLane[k] >= 0) Console.Write($"{node.outLane[k]} ");
                }

                Console.WriteLine("]");
            }

            for (int i = 0; i < pdd.curveCount; i++) {
                var c = pdd.curve[i];
                Console.Write($"  curve[{i}] len={F(c.length)} start=({F(c.startPos.x)},{F(c.startPos.y)},{F(c.startPos.z)}) end=({F(c.endPos.x)},{F(c.endPos.y)},{F(c.endPos.z)}) startDir=({F(c.startDir.x)},{F(c.startDir.y)},{F(c.startDir.z)}) endDir=({F(c.endDir.x)},{F(c.endDir.y)},{F(c.endDir.z)}) next=[");
                for (int k = 0; k < 4; k++) {
                    if (c.next[k] >= 0) Console.Write($"{c.next[k]} ");
                }

                Console.Write("] prve=[");
                for (int k = 0; k < 4; k++) {
                    if (c.prve[k] >= 0) Console.Write($"{c.prve[k]} ");
                }

                Console.WriteLine($"] inCount={c.inCount} outCount={c.outCount}");
            }

            dumpCount++;
        }
    }

    static void RecordBin(int[] longBins, int[] latBins, int[] heightBins, Vec3 d, Vec3 fwd, Vec3 right, Vec3 up) {
        float l = MathF.Abs(Dot(d, fwd));
        float t = MathF.Abs(Dot(d, right));
        float h = MathF.Abs(Dot(d, up));
        int li = Math.Min(12, (int)(l / 0.1f));
        int ti = Math.Min(12, (int)(t / 0.1f));
        int hi = Math.Min(5, (int)(h / 0.2f));
        longBins[li]++;
        latBins[ti]++;
        heightBins[hi]++;
    }

    static void DumpBins(int[] longBins, int[] latBins, int[] heightBins) {
        Console.Write("  long:");
        for (int i = 0; i < longBins.Length; i++) {
            if (longBins[i] > 0) Console.Write($" {i * 0.1f:F1}:{longBins[i]}");
        }

        Console.WriteLine();
        Console.Write("  lat:");
        for (int i = 0; i < latBins.Length; i++) {
            if (latBins[i] > 0) Console.Write($" {i * 0.1f:F1}:{latBins[i]}");
        }

        Console.WriteLine();
        Console.Write("  h:");
        for (int i = 0; i < heightBins.Length; i++) {
            if (heightBins[i] > 0) Console.Write($" {i * 0.2f:F1}:{heightBins[i]}");
        }

        Console.WriteLine();
    }

    // ---------------------------------------------------------------- lane directions

    /// <summary>
    /// Measures, per road look and lateral side, whether the PDD lane travel direction runs along or
    /// against the MBD node direction. This is the evidence needed to assign road-lane travel
    /// directions (which side of the centreline goes which way) instead of guessing.
    /// </summary>
    public void DumpLaneDirections() {
        Console.WriteLine();
        Console.WriteLine("== PDD LANE TRAVEL DIRECTION VS ROAD NODE DIRECTION ==");
        if (placements.Count == 0) {
            DumpPrefabPlacement();
        }

        var nodeRoads = new Dictionary<uint, List<MbdFile.Road>>();
        foreach (var road in roads) {
            AddNodeRoadSimple(nodeRoads, road.startIndex, road);
            AddNodeRoadSimple(nodeRoads, road.endIndex, road);
        }

        var signs = new Dictionary<(uint look, int side), int[]>();
        var latDir = new Dictionary<(uint look, int side), SortedDictionary<float, int[]>>();
        int total = 0, nodeNoRoad = 0;

        foreach (var pl in placements) {
            if (!pl.HasFrame) {
                continue;
            }

            var pdd = pl.Pdd;
            Vec3 t = Sub(pl.WorldOrigin, Apply(pl.R, pl.LocalOrigin));
            for (int j = 0; j < pdd.nodeCount; j++) {
                int mbdNode = pl.PddToMbd[j];
                if (mbdNode < 0 || mbdNode >= mbd.nodes.Length) {
                    continue;
                }

                if (!nodeRoads.TryGetValue((uint)mbdNode, out var list) || list.Count == 0) {
                    nodeNoRoad++;
                    continue;
                }

                Vec3 worldNode = mbd.nodes[mbdNode].position;
                Vec3 fwd = NormalizeOr(mbd.nodes[mbdNode].direction, new Vec3(0f, 0f, 1f));
                Vec3 right = Right(fwd);
                var looks = new List<uint>();
                foreach (var road in list) {
                    if (!looks.Contains(road.roadNum)) {
                        looks.Add(road.roadNum);
                    }
                }

                for (int k = 0; k < 8; k++) {
                    int ci = pdd.node[j].inLane[k];
                    if (ci >= 0 && ci < pdd.curveCount) {
                        Vec3 travel = NormalizeOr(pdd.curve[ci].startDir, fwd);
                        Vec3 wp = Add(Apply(pl.R, pdd.curve[ci].startPos), t);
                        RecordDirection(signs, latDir, looks, wp, worldNode, fwd, right, travel);
                        total++;
                    }

                    int co = pdd.node[j].outLane[k];
                    if (co >= 0 && co < pdd.curveCount) {
                        Vec3 travel = NormalizeOr(pdd.curve[co].endDir, fwd);
                        Vec3 wp = Add(Apply(pl.R, pdd.curve[co].endPos), t);
                        RecordDirection(signs, latDir, looks, wp, worldNode, fwd, right, travel);
                        total++;
                    }
                }
            }
        }

        Console.WriteLine($"attachments={total} nodeWithoutRoad={nodeNoRoad}");
        Console.WriteLine("look | side | count | along(+) | against(-) | lateral offsets with travel sign");
        foreach (var key in signs.Keys.OrderBy(k => k.look).ThenBy(k => k.side)) {
            var arr = signs[key];
            Console.Write($"{key.look} | {(key.side > 0 ? "R" : "L"),2} | {arr[0] + arr[1],4} | {arr[0],8} | {arr[1],9} | ");
            if (latDir.TryGetValue(key, out var dist)) {
                foreach (var kv in dist) {
                    Console.Write($"{kv.Key:F2}[+{kv.Value[0]}/-{kv.Value[1]}] ");
                }
            }

            Console.WriteLine();
        }
    }

    static void RecordDirection(
        Dictionary<(uint look, int side), int[]> signs,
        Dictionary<(uint look, int side), SortedDictionary<float, int[]>> latDir,
        List<uint> looks,
        Vec3 worldPoint,
        Vec3 worldNode,
        Vec3 fwd,
        Vec3 right,
        Vec3 travel) {
        Vec3 d = Sub(worldPoint, worldNode);
        float lateral = Dot(d, right);
        int side = lateral >= 0f ? 1 : -1;
        int along = Dot(travel, fwd) >= 0f ? 0 : 1;
        foreach (uint look in looks) {
            var key = (look, side);
            if (!signs.TryGetValue(key, out var arr)) {
                arr = new int[2];
                signs[key] = arr;
            }

            arr[along]++;
            if (!latDir.TryGetValue(key, out var dist)) {
                dist = new SortedDictionary<float, int[]>();
                latDir[key] = dist;
            }

            float r = MathF.Round(lateral * 4f) / 4f;
            if (!dist.TryGetValue(r, out var pair)) {
                pair = new int[2];
                dist[r] = pair;
            }

            pair[along]++;
        }
    }

    // ---------------------------------------------------------------- direction by road-end role

    /// <summary>
    /// Splits each PDD lane attachment by its role relative to the attached road:
    /// inLane = lane leaving the road into the junction, outLane = lane entering the road from the
    /// junction; combined with whether the MBD node is the road's start or end node this yields the
    /// side↔travel-direction convention (RHT) evidence for two-way looks.
    /// </summary>
    public void DumpLaneDirectionsByRole() {
        Console.WriteLine();
        Console.WriteLine("== PDD LANE TRAVEL DIRECTION BY ROAD-END ROLE ==");
        if (placements.Count == 0) {
            DumpPrefabPlacement();
        }

        var nodeRoads = new Dictionary<uint, List<MbdFile.Road>>();
        foreach (var road in roads) {
            AddNodeRoadSimple(nodeRoads, road.startIndex, road);
            AddNodeRoadSimple(nodeRoads, road.endIndex, road);
        }

        // key: (look, role, side); role: 0 inLane@start, 1 inLane@end, 2 outLane@start, 3 outLane@end.
        var counts = new SortedDictionary<(uint look, int role, int side), int[]>();
        int total = 0, nodeNoRoad = 0;

        foreach (var pl in placements) {
            if (!pl.HasFrame) {
                continue;
            }

            var pdd = pl.Pdd;
            Vec3 t = Sub(pl.WorldOrigin, Apply(pl.R, pl.LocalOrigin));
            for (int j = 0; j < pdd.nodeCount; j++) {
                int mbdNode = pl.PddToMbd[j];
                if (mbdNode < 0 || mbdNode >= mbd.nodes.Length) {
                    continue;
                }

                if (!nodeRoads.TryGetValue((uint)mbdNode, out var list) || list.Count == 0) {
                    nodeNoRoad++;
                    continue;
                }

                Vec3 worldNode = mbd.nodes[mbdNode].position;
                Vec3 fwd = NormalizeOr(mbd.nodes[mbdNode].direction, new Vec3(0f, 0f, 1f));
                Vec3 right = Right(fwd);
                for (int k = 0; k < 8; k++) {
                    int ci = pdd.node[j].inLane[k];
                    if (ci >= 0 && ci < pdd.curveCount) {
                        AddRoleCount(counts, list, mbdNode, 0, worldNode, fwd, right,
                            Add(Apply(pl.R, pdd.curve[ci].startPos), t), NormalizeOr(pdd.curve[ci].startDir, fwd));
                        total++;
                    }

                    int co = pdd.node[j].outLane[k];
                    if (co >= 0 && co < pdd.curveCount) {
                        AddRoleCount(counts, list, mbdNode, 2, worldNode, fwd, right,
                            Add(Apply(pl.R, pdd.curve[co].endPos), t), NormalizeOr(pdd.curve[co].endDir, fwd));
                        total++;
                    }
                }
            }
        }

        Console.WriteLine($"attachments={total} nodeWithoutRoad={nodeNoRoad}");
        Console.WriteLine("look | role      | side | count | along | against");
        foreach (var kv in counts) {
            var a = kv.Value;
            string role = kv.Key.role switch {
                0 => "in@start ",
                1 => "in@end   ",
                2 => "out@start",
                _ => "out@end  ",
            };
            Console.WriteLine($"{kv.Key.look,4} | {role} | {(kv.Key.side > 0 ? "R" : "L")}    | {a[0] + a[1],5} | {a[0],5} | {a[1],7}");
        }
    }

    static void AddRoleCount(
        SortedDictionary<(uint look, int role, int side), int[]> counts,
        List<MbdFile.Road> list,
        int mbdNode,
        int roleBase,
        Vec3 worldNode,
        Vec3 fwd,
        Vec3 right,
        Vec3 worldPoint,
        Vec3 travel) {
        Vec3 d = Sub(worldPoint, worldNode);
        float lateral = Dot(d, right);
        int side = lateral >= 0f ? 1 : -1;
        int along = Dot(travel, fwd) >= 0f ? 0 : 1;
        foreach (var road in list) {
            int role = roleBase + (road.startIndex == (uint)mbdNode ? 0 : 1);
            var key = (road.roadNum, role, side);
            if (!counts.TryGetValue(key, out var arr)) {
                arr = new int[2];
                counts[key] = arr;
            }

            arr[along]++;
        }
    }

}
