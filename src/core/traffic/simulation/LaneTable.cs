using System;

namespace BusDriver.Core.traffic.simulation;

/// <summary>
/// Flat, allocation-free view of the lane graph used by the tick hot path. Built once per graph
/// version from an <see cref="ITrafficGraphSource"/>; the source itself is never touched afterwards.
/// All columns are struct-of-arrays so the parallel executor can hand out disjoint ranges safely.
///
/// Layout:
///  * lanes: geometry + limits, indexed by lane id (lane ids are dense 0..LaneCount-1 by contract),
///  * samples: CSR over lanes (position / forward / s),
///  * successors / predecessors: CSR,
///  * <see cref="ProcessOrder"/>: reverse topological order, successors before predecessors, so a
///    downstream-first safety commit can propagate in a single pass,
///  * spatial grid over XZ for obstacle -> lane projection.
/// </summary>
public sealed class LaneTable {
    public const float GridCellSize = 64f;
    public const float GridMargin = 6f;

    public int Version;

    public int LaneCount;

    // Per-lane columns.
    public byte[] LaneKind = Array.Empty<byte>();
    public float[] LaneLength = Array.Empty<float>();
    public float[] LaneWidth = Array.Empty<float>();
    public float[] LaneSpeedLimit = Array.Empty<float>();
    public int[] LaneLeft = Array.Empty<int>();
    public int[] LaneRight = Array.Empty<int>();
    public float[] LaneStopLineS = Array.Empty<float>();
    public float[] LaneMaxAbsCurvature = Array.Empty<float>();
    public bool[] LaneAiForbidden = Array.Empty<bool>();
    public int[] LaneSourceOrigin = Array.Empty<int>();
    public int[] LaneSourcePddNode = Array.Empty<int>();
    /// <summary>Index into the physical-junction arrays, or -1 for lanes that do not belong to a junction.</summary>
    public int[] LaneJunction = Array.Empty<int>();
    /// <summary>Index into the signal-port arrays, or -1 when the lane departs no signalised port.</summary>
    public int[] LaneSignalPort = Array.Empty<int>();
    /// <summary>True when the lane has usable geometry and may be spawned on.</summary>
    public bool[] LaneUsable = Array.Empty<bool>();

    // Sample CSR.
    public int[] LaneSampleStart = Array.Empty<int>();
    public int[] LaneSampleCount = Array.Empty<int>();
    public Vec3[] SamplePosition = Array.Empty<Vec3>();
    public Vec3[] SampleForward = Array.Empty<Vec3>();
    public float[] SampleS = Array.Empty<float>();

    // Successor / predecessor CSR.
    public int[] SuccStart = Array.Empty<int>();
    public int[] SuccCount = Array.Empty<int>();
    public int[] SuccData = Array.Empty<int>();
    public int[] PredStart = Array.Empty<int>();
    public int[] PredCount = Array.Empty<int>();
    public int[] PredData = Array.Empty<int>();

    // Reverse topological order (successors first).
    public int[] ProcessOrder = Array.Empty<int>();
    public int[] ProcessIndex = Array.Empty<int>();

    // Junction map (unique sorted source junction ids).
    public int JunctionCount;
    public int[] JunctionSourceId = Array.Empty<int>();

    // Signal-port map (unique sorted source port ids; physical junction index per port).
    public int SignalPortCount;
    public int[] SignalPortSourceId = Array.Empty<int>();
    /// <summary>Physical junction index each signal port belongs to, or -1.</summary>
    public int[] SignalPortJunction = Array.Empty<int>();

    // Spatial grid (CSR over XZ cells).
    private float _minX;
    private float _minZ;
    private int _gridNx = 1;
    private int _gridNz = 1;
    private int[] _cellStart = Array.Empty<int>();
    private int[] _cellData = Array.Empty<int>();
    private int[] _queryStamp = Array.Empty<int>();
    private int _stamp;

    private const int MaxAdvanceDepth = 32;

    private LaneTable() { }

    public int Succ(int lane, int index) => SuccData[SuccStart[lane] + index];

    public int Pred(int lane, int index) => PredData[PredStart[lane] + index];

    public bool IsSink(int lane) => SuccCount[lane] == 0;

    public bool IsSource(int lane) => PredCount[lane] == 0;

    public int LastSampleIndex(int lane) => LaneSampleStart[lane] + LaneSampleCount[lane] - 1;

    // ------------------------------------------------------------------ build

    public static LaneTable Build(ITrafficGraphSource source) {
        if (source is null) {
            throw new ArgumentNullException(nameof(source));
        }
        int n = source.LaneCount;
        if (n <= 0) {
            throw new ArgumentException("traffic lane graph has no lanes", nameof(source));
        }

        var t = new LaneTable {
            Version = source.Version,
            LaneCount = n,
            LaneKind = new byte[n],
            LaneLength = new float[n],
            LaneWidth = new float[n],
            LaneSpeedLimit = new float[n],
            LaneLeft = new int[n],
            LaneRight = new int[n],
            LaneStopLineS = new float[n],
            LaneMaxAbsCurvature = new float[n],
            LaneAiForbidden = new bool[n],
            LaneSourceOrigin = new int[n],
            LaneSourcePddNode = new int[n],
            LaneJunction = new int[n],
            LaneSignalPort = new int[n],
            LaneUsable = new bool[n],
            LaneSampleStart = new int[n],
            LaneSampleCount = new int[n],
        };

        // Pass 1: lane metadata + sample totals.
        int totalSamples = 0;
        bool hasExplicitSignalPorts = false;
        var laneSource = new SourceLane[n];
        for (int i = 0; i < n; i++) {
            source.GetLane(i, out SourceLane info);
            laneSource[i] = info;
            if (info.SignalPortId >= 0) {
                hasExplicitSignalPorts = true;
            }
            t.LaneKind[i] = (byte)info.Kind;
            t.LaneLength[i] = float.IsFinite(info.Length) && info.Length > 0f ? info.Length : 0f;
            t.LaneWidth[i] = float.IsFinite(info.Width) && info.Width > 0f ? info.Width : 3.0f;
            t.LaneSpeedLimit[i] = float.IsFinite(info.SpeedLimit) && info.SpeedLimit > 0f ? info.SpeedLimit : 0f;
            t.LaneLeft[i] = info.LeftLane;
            t.LaneRight[i] = info.RightLane;
            t.LaneStopLineS[i] = info.StopLineS;
            t.LaneMaxAbsCurvature[i] = float.IsFinite(info.MaxAbsCurvature) ? MathF.Abs(info.MaxAbsCurvature) : 0f;
            t.LaneSourceOrigin[i] = info.SourceOrigin;
            t.LaneSourcePddNode[i] = info.SourcePddNode;

            source.GetSamples(i, out ReadOnlySpan<Vec3> positions, out ReadOnlySpan<Vec3> forwards, out ReadOnlySpan<float> sValues);
            int count = positions.Length;
            if (count > 0) {
                count = Math.Min(count, Math.Min(forwards.Length, sValues.Length));
            }
            t.LaneSampleStart[i] = totalSamples;
            t.LaneSampleCount[i] = count;
            totalSamples += count;

            bool usable = t.LaneLength[i] > 0f && count >= 2 && !info.AiForbidden;
            t.LaneUsable[i] = usable;
            t.LaneAiForbidden[i] = info.AiForbidden;
        }

        t.SamplePosition = new Vec3[totalSamples];
        t.SampleForward = new Vec3[totalSamples];
        t.SampleS = new float[totalSamples];

        // Pass 2: copy geometry, validating monotone s and finite values.
        int cursor = 0;
        for (int i = 0; i < n; i++) {
            int count = t.LaneSampleCount[i];
            if (count <= 0) {
                continue;
            }
            source.GetSamples(i, out ReadOnlySpan<Vec3> positions, out ReadOnlySpan<Vec3> forwards, out ReadOnlySpan<float> sValues);
            float prevS = float.NegativeInfinity;
            bool ok = t.LaneLength[i] > 0f;
            for (int k = 0; k < count; k++) {
                Vec3 p = positions[k];
                Vec3 f = forwards[k];
                float s = sValues[k];
                if (!TrafficVec.IsFinite(p) || !float.IsFinite(s) || !(s >= prevS)) {
                    ok = false;
                    break;
                }
                prevS = s;
                t.SamplePosition[cursor + k] = p;
                t.SampleForward[cursor + k] = TrafficVec.IsFinite(f) && TrafficVec.LengthSq(f) > 1e-10f
                    ? TrafficVec.Normalize(f)
                    : new Vec3(0f, 0f, 1f);
                t.SampleS[cursor + k] = s;
            }
            if (!ok) {
                t.LaneUsable[i] = false;
            }
            cursor += count;
        }

        // Successor / predecessor CSR.
        t.BuildSuccessors(source, n);
        t.BuildPredecessors(n);
        t.BuildJunctions(laneSource, n);
        t.BuildSignalPorts(laneSource, n, hasExplicitSignalPorts);
        t.BuildProcessOrder(n);
        t.BuildGrid(n);

        t._queryStamp = new int[n];
        t._stamp = 0;
        t.PrepareScratch();
        return t;
    }

    private void BuildSuccessors(ITrafficGraphSource source, int n) {
        SuccStart = new int[n + 1];
        var lists = new int[n][];
        int total = 0;
        for (int i = 0; i < n; i++) {
            source.GetSuccessors(i, out ReadOnlySpan<int> succ);
            int[] filtered;
            int count = 0;
            if (succ.Length == 0) {
                filtered = Array.Empty<int>();
            } else {
                filtered = new int[succ.Length];
                for (int k = 0; k < succ.Length; k++) {
                    int id = succ[k];
                    // An AI vehicle must never route into a lane the graph marks AI-forbidden (reverse/service lanes
                    // and zero-length lanes the baker disabled). Keeping such a link would let cars drive into
                    // geometry the AI is not supposed to occupy and overlap bodies there, so the link is dropped
                    // at table build time; the lane then becomes a sink for the AI and is recycled like any other.
                    if (id < 0 || id >= n || id == i || !LaneUsable[id]) {
                        continue;
                    }
                    bool dup = false;
                    for (int m = 0; m < count; m++) {
                        if (filtered[m] == id) {
                            dup = true;
                            break;
                        }
                    }
                    if (!dup) {
                        filtered[count++] = id;
                    }
                }
                if (count != filtered.Length) {
                    Array.Resize(ref filtered, count);
                }
            }
            lists[i] = filtered;
            total += count;
        }

        SuccCount = new int[n];
        SuccData = new int[total];
        int pos = 0;
        for (int i = 0; i < n; i++) {
            SuccStart[i] = pos;
            SuccCount[i] = lists[i].Length;
            if (lists[i].Length > 0) {
                Array.Copy(lists[i], 0, SuccData, pos, lists[i].Length);
                pos += lists[i].Length;
            }
        }
        SuccStart[n] = pos;
    }

    private void BuildPredecessors(int n) {
        PredStart = new int[n + 1];
        PredCount = new int[n];
        int total = 0;
        for (int i = 0; i < n; i++) {
            for (int k = 0; k < SuccCount[i]; k++) {
                PredCount[Succ(i, k)]++;
                total++;
            }
        }
        var cursor = new int[n];
        for (int i = 0; i < n; i++) {
            PredStart[i] = i == 0 ? 0 : PredStart[i - 1] + PredCount[i - 1];
            cursor[i] = PredStart[i];
        }
        PredStart[n] = total;
        PredData = new int[total];
        // Iterating lanes ascending gives ascending predecessor ids in PredData (deterministic order).
        for (int i = 0; i < n; i++) {
            for (int k = 0; k < SuccCount[i]; k++) {
                int j = Succ(i, k);
                PredData[cursor[j]++] = i;
            }
        }
    }

    private void BuildJunctions(SourceLane[] lanes, int n) {
        var ids = new int[n];
        int count = 0;
        for (int i = 0; i < n; i++) {
            int id = lanes[i].JunctionId;
            if (id < 0) {
                continue;
            }
            bool dup = false;
            for (int k = 0; k < count; k++) {
                if (ids[k] == id) {
                    dup = true;
                    break;
                }
            }
            if (!dup) {
                ids[count++] = id;
            }
        }
        Array.Sort(ids, 0, count);
        JunctionCount = count;
        JunctionSourceId = new int[count];
        Array.Copy(ids, JunctionSourceId, count);
        for (int i = 0; i < n; i++) {
            int id = lanes[i].JunctionId;
            if (id < 0) {
                LaneJunction[i] = -1;
                continue;
            }
            int idx = Array.BinarySearch(JunctionSourceId, 0, count, id);
            LaneJunction[i] = idx >= 0 ? idx : -1;
        }
    }

    /// <summary>
    /// Builds the signal-port map. Entry connectors carry an explicit dense port id (per prefab placement
    /// and PDD port node). Legacy/synthetic sources that only set <see cref="SourceLane.JunctionId"/>
    /// fall back to that id, which keeps old synthetic tests signal-capable.
    /// </summary>
    private void BuildSignalPorts(SourceLane[] lanes, int n, bool hasExplicitSignalPorts) {
        var ids = new int[n];
        int count = 0;
        for (int i = 0; i < n; i++) {
            int id = lanes[i].SignalPortId;
            // Legacy/synthetic sources (no explicit ports anywhere) fall back to the junction id. When
            // the graph does provide ports, interior connectors intentionally stay port-less: falling
            // back there would alias physical junction ids onto unrelated signal port ids.
            if (id < 0 && !hasExplicitSignalPorts && lanes[i].JunctionId >= 0) {
                id = lanes[i].JunctionId;
            }
            if (id < 0) {
                continue;
            }
            bool dup = false;
            for (int k = 0; k < count; k++) {
                if (ids[k] == id) {
                    dup = true;
                    break;
                }
            }
            if (!dup) {
                ids[count++] = id;
            }
        }
        Array.Sort(ids, 0, count);
        SignalPortCount = count;
        SignalPortSourceId = new int[count];
        SignalPortJunction = new int[count];
        Array.Copy(ids, SignalPortSourceId, count);
        Array.Fill(SignalPortJunction, -1);
        for (int i = 0; i < n; i++) {
            int id = lanes[i].SignalPortId;
            if (id < 0 && !hasExplicitSignalPorts && lanes[i].JunctionId >= 0) {
                id = lanes[i].JunctionId;
            }
            if (id < 0) {
                LaneSignalPort[i] = -1;
                continue;
            }
            int idx = Array.BinarySearch(SignalPortSourceId, 0, count, id);
            LaneSignalPort[i] = idx >= 0 ? idx : -1;
            if (idx >= 0) {
                SignalPortJunction[idx] = LaneJunction[i];
            }
        }
    }

    /// <summary>Dense signal-port index for a source (graph) signal-port id, or -1.</summary>
    public int FindSignalPort(int sourceSignalPortId) {
        if (SignalPortCount == 0) {
            return -1;
        }
        int index = Array.BinarySearch(SignalPortSourceId, 0, SignalPortCount, sourceSignalPortId);
        return index >= 0 ? index : -1;
    }

    /// <summary>
    /// Iterative DFS post-order. Successors are emitted before the lane that points at them, so a
    /// downstream-first commit touches a stop-line queue before its upstream neighbours. Back edges
    /// (lane cycles, e.g. a loop road) are broken deterministically by visitation order.
    /// </summary>
    private void BuildProcessOrder(int n) {
        ProcessOrder = new int[n];
        ProcessIndex = new int[n];
        var state = new byte[n]; // 0 unvisited, 1 on stack, 2 emitted
        var stackLane = new int[n];
        var stackNext = new int[n];
        int emitted = 0;
        for (int root = 0; root < n; root++) {
            if (state[root] != 0) {
                continue;
            }
            int depth = 0;
            stackLane[0] = root;
            stackNext[0] = 0;
            state[root] = 1;
            depth = 1;
            while (depth > 0) {
                int lane = stackLane[depth - 1];
                int next = stackNext[depth - 1];
                if (next < SuccCount[lane]) {
                    stackNext[depth - 1] = next + 1;
                    int succ = Succ(lane, next);
                    if (state[succ] == 0) {
                        state[succ] = 1;
                        stackLane[depth] = succ;
                        stackNext[depth] = 0;
                        depth++;
                    }
                    continue;
                }
                state[lane] = 2;
                ProcessIndex[lane] = emitted;
                ProcessOrder[emitted] = lane;
                emitted++;
                depth--;
            }
        }
    }

    private void BuildGrid(int n) {
        float minX = float.PositiveInfinity;
        float minZ = float.PositiveInfinity;
        float maxX = float.NegativeInfinity;
        float maxZ = float.NegativeInfinity;
        bool any = false;
        for (int lane = 0; lane < n; lane++) {
            int start = LaneSampleStart[lane];
            int count = LaneSampleCount[lane];
            if (count <= 0) {
                continue;
            }
            for (int k = 0; k < count; k++) {
                Vec3 p = SamplePosition[start + k];
                if (p.x < minX) minX = p.x;
                if (p.z < minZ) minZ = p.z;
                if (p.x > maxX) maxX = p.x;
                if (p.z > maxZ) maxZ = p.z;
                any = true;
            }
        }
        if (!any) {
            minX = minZ = 0f;
            maxX = maxZ = 0f;
        }
        _minX = minX - GridMargin;
        _minZ = minZ - GridMargin;
        _gridNx = Math.Max(1, (int)MathF.Ceiling((maxX + GridMargin - _minX) / GridCellSize) + 1);
        _gridNz = Math.Max(1, (int)MathF.Ceiling((maxZ + GridMargin - _minZ) / GridCellSize) + 1);
        // Guard pathological graphs: fall back to one big cell (still correct, just slower).
        const long maxCells = 4_000_000L;
        if ((long)_gridNx * _gridNz > maxCells) {
            _gridNx = 1;
            _gridNz = 1;
        }

        int cellCount = _gridNx * _gridNz;
        _cellStart = new int[cellCount + 1];
        for (int lane = 0; lane < n; lane++) {
            if (!LaneUsable[lane]) {
                continue;
            }
            GetLaneCellRange(lane, out int x0, out int x1, out int z0, out int z1);
            for (int z = z0; z <= z1; z++) {
                int row = z * _gridNx;
                for (int x = x0; x <= x1; x++) {
                    _cellStart[row + x + 1]++;
                }
            }
        }
        for (int i = 0; i < cellCount; i++) {
            _cellStart[i + 1] += _cellStart[i];
        }
        _cellData = new int[_cellStart[cellCount]];
        var cursor = new int[cellCount];
        for (int lane = 0; lane < n; lane++) {
            if (!LaneUsable[lane]) {
                continue;
            }
            GetLaneCellRange(lane, out int x0, out int x1, out int z0, out int z1);
            for (int z = z0; z <= z1; z++) {
                int row = z * _gridNx;
                for (int x = x0; x <= x1; x++) {
                    int cell = row + x;
                    _cellData[_cellStart[cell] + cursor[cell]++] = lane;
                }
            }
        }
    }

    private void GetLaneCellRange(int lane, out int x0, out int x1, out int z0, out int z1) {
        int start = LaneSampleStart[lane];
        int count = LaneSampleCount[lane];
        float minX = float.PositiveInfinity, minZ = float.PositiveInfinity;
        float maxX = float.NegativeInfinity, maxZ = float.NegativeInfinity;
        float pad = LaneWidth[lane] * 0.5f + GridMargin;
        for (int k = 0; k < count; k++) {
            Vec3 p = SamplePosition[start + k];
            if (p.x < minX) minX = p.x;
            if (p.x > maxX) maxX = p.x;
            if (p.z < minZ) minZ = p.z;
            if (p.z > maxZ) maxZ = p.z;
        }
        x0 = ClampCellX(minX - pad);
        x1 = ClampCellX(maxX + pad);
        z0 = ClampCellZ(minZ - pad);
        z1 = ClampCellZ(maxZ + pad);
    }

    private int ClampCellX(float x) => TrafficMath.Clamp((int)MathF.Floor((x - _minX) / GridCellSize), 0, _gridNx - 1);

    private int ClampCellZ(float z) => TrafficMath.Clamp((int)MathF.Floor((z - _minZ) / GridCellSize), 0, _gridNz - 1);

    // ------------------------------------------------------------------ queries

    /// <summary>Lane centre position/forward at arc length <paramref name="s"/>.</summary>
    public bool TryGetFrame(int lane, float s, out Vec3 position, out Vec3 forward) {
        position = default;
        forward = new Vec3(0f, 0f, 1f);
        if ((uint)lane >= (uint)LaneCount) {
            return false;
        }
        int start = LaneSampleStart[lane];
        int count = LaneSampleCount[lane];
        if (count <= 0) {
            return false;
        }
        if (count == 1) {
            position = SamplePosition[start];
            forward = SampleForward[start];
            return true;
        }
        int last = start + count - 1;
        float clamped = TrafficMath.Clamp(s, 0f, LaneLength[lane] > 0f ? LaneLength[lane] : SampleS[last]);
        if (clamped <= SampleS[start]) {
            position = SamplePosition[start];
            forward = SampleForward[start];
            return true;
        }
        if (clamped >= SampleS[last]) {
            position = SamplePosition[last];
            forward = SampleForward[last];
            return true;
        }
        int lo = start + 1;
        int hi = last;
        while (lo < hi) {
            int mid = (lo + hi) >> 1;
            if (SampleS[mid] <= clamped) {
                lo = mid + 1;
            } else {
                hi = mid;
            }
        }
        int i1 = lo;
        int i0 = lo - 1;
        float s0 = SampleS[i0];
        float s1 = SampleS[i1];
        float denom = s1 - s0;
        float t = denom > 1e-6f ? (clamped - s0) / denom : 0f;
        position = Lerp(SamplePosition[i0], SamplePosition[i1], t);
        Vec3 f = Lerp(SampleForward[i0], SampleForward[i1], t);
        forward = TrafficVec.LengthSq(f) > 1e-10f ? TrafficVec.Normalize(f) : SampleForward[i0];
        return true;
    }

    private static Vec3 Lerp(in Vec3 a, in Vec3 b, float t) => new(
        a.x + (b.x - a.x) * t,
        a.y + (b.y - a.y) * t,
        a.z + (b.z - a.z) * t);

    /// <summary>
    /// Projects a world position onto a lane polyline. <paramref name="lateral"/> is signed along the
    /// lane's right vector, <paramref name="distance"/> is the 3D distance to the centre line.
    /// </summary>
    public bool TryProject(int lane, in Vec3 p, out float s, out float lateral, out float distance) {
        s = 0f;
        lateral = 0f;
        distance = float.PositiveInfinity;
        if ((uint)lane >= (uint)LaneCount) {
            return false;
        }
        int start = LaneSampleStart[lane];
        int count = LaneSampleCount[lane];
        if (count < 2) {
            return false;
        }
        float best = float.PositiveInfinity;
        float bestS = 0f;
        Vec3 bestPoint = default;
        Vec3 bestForward = default;
        for (int k = 0; k < count - 1; k++) {
            Vec3 a = SamplePosition[start + k];
            Vec3 b = SamplePosition[start + k + 1];
            Vec3 ab = TrafficVec.Sub(b, a);
            float abLenSq = TrafficVec.LengthSq(ab);
            float t = 0f;
            if (abLenSq > 1e-10f) {
                t = TrafficVec.Dot(TrafficVec.Sub(p, a), ab) / abLenSq;
                t = TrafficMath.Clamp(t, 0f, 1f);
            }
            Vec3 point = Lerp(a, b, t);
            float distSq = TrafficVec.LengthSq(TrafficVec.Sub(p, point));
            if (distSq < best) {
                best = distSq;
                float s0 = SampleS[start + k];
                float s1 = SampleS[start + k + 1];
                bestS = s0 + (s1 - s0) * t;
                bestPoint = point;
                bestForward = abLenSq > 1e-10f ? TrafficVec.Normalize(ab) : SampleForward[start + k];
            }
        }
        if (!float.IsFinite(best)) {
            return false;
        }
        Vec3 right = TrafficVec.RightFromForward(bestForward, TrafficVec.WorldUp);
        s = bestS;
        lateral = TrafficVec.Dot(TrafficVec.Sub(p, bestPoint), right);
        distance = MathF.Sqrt(best);
        return true;
    }

    /// <summary>Collects lanes whose grid cells intersect the XZ box. Returns the number written.</summary>
    public int CollectLanes(float minX, float minZ, float maxX, float maxZ, int[] result) {
        int count = 0;
        if (_cellData.Length == 0 || result.Length == 0) {
            return 0;
        }
        int x0 = ClampCellX(minX);
        int x1 = ClampCellX(maxX);
        int z0 = ClampCellZ(minZ);
        int z1 = ClampCellZ(maxZ);
        _stamp++;
        if (_stamp == int.MaxValue) {
            Array.Clear(_queryStamp);
            _stamp = 1;
        }
        for (int z = z0; z <= z1; z++) {
            int row = z * _gridNx;
            for (int x = x0; x <= x1; x++) {
                int cell = row + x;
                int begin = _cellStart[cell];
                int end = _cellStart[cell + 1];
                for (int i = begin; i < end; i++) {
                    int lane = _cellData[i];
                    if (_queryStamp[lane] == _stamp) {
                        continue;
                    }
                    _queryStamp[lane] = _stamp;
                    if (count < result.Length) {
                        result[count++] = lane;
                    }
                }
            }
        }
        return count;
    }

    /// <summary>Deterministic successor choice: the preferred lane when it is a successor, else the lowest id.</summary>
    public int ChooseSuccessor(int lane, int preferred) {
        int count = SuccCount[lane];
        if (count == 0) {
            return -1;
        }
        if (preferred >= 0) {
            for (int k = 0; k < count; k++) {
                if (Succ(lane, k) == preferred) {
                    return preferred;
                }
            }
        }
        int best = int.MaxValue;
        for (int k = 0; k < count; k++) {
            int id = Succ(lane, k);
            if (id < best) {
                best = id;
            }
        }
        return best == int.MaxValue ? -1 : best;
    }

    public int ChoosePredecessor(int lane, int preferred) {
        int count = PredCount[lane];
        if (count == 0) {
            return -1;
        }
        if (preferred >= 0) {
            for (int k = 0; k < count; k++) {
                if (Pred(lane, k) == preferred) {
                    return preferred;
                }
            }
        }
        int best = int.MaxValue;
        for (int k = 0; k < count; k++) {
            int id = Pred(lane, k);
            if (id < best) {
                best = id;
            }
        }
        return best == int.MaxValue ? -1 : best;
    }

    /// <summary>
    /// Walks <paramref name="distance"/> metres forward from (lane, s). When the lane ends the walk
    /// crosses into successors (preferred first, then lowest id). Returns false when the walk hit a
    /// sink (dead end) or exceeded the depth guard; the outputs are then clamped to that lane end.
    /// <paramref name="prevLane"/> is the lane immediately before the returned lane (-1 if no crossing).
    /// </summary>
    public bool Advance(int lane, float s, float distance, int preferred, out int outLane, out float outS, out int prevLane) {
        outLane = lane;
        outS = TrafficMath.Clamp(s, 0f, LaneLength[lane]);
        prevLane = -1;
        if (!(distance > 0f)) {
            return true;
        }
        float remain = distance;
        int cur = lane;
        float curS = outS;
        int choice = preferred;
        for (int depth = 0; depth < MaxAdvanceDepth; depth++) {
            float len = LaneLength[cur];
            float avail = len - curS;
            if (remain <= avail) {
                outLane = cur;
                outS = curS + remain;
                return true;
            }
            remain -= avail > 0f ? avail : 0f;
            int next = ChooseSuccessor(cur, choice);
            if (next < 0) {
                outLane = cur;
                outS = len;
                return false;
            }
            prevLane = cur;
            cur = next;
            curS = 0f;
            choice = -1;
            if (!(LaneLength[cur] > 0f)) {
                outLane = cur;
                outS = 0f;
                return false;
            }
        }
        outLane = cur;
        outS = curS;
        return false;
    }

    /// <summary>
    /// Walks backwards from (lane, s). Mirrors <see cref="Advance"/>; a return of false means the walk
    /// ran out of predecessors (the remaining distance is clamped to lane start).
    /// </summary>
    public bool Retreat(int lane, float s, float distance, int preferred, out int outLane, out float outS) {
        outLane = lane;
        outS = TrafficMath.Clamp(s, 0f, LaneLength[lane]);
        if (!(distance > 0f)) {
            return true;
        }
        float remain = distance;
        int cur = lane;
        float curS = outS;
        int choice = preferred;
        for (int depth = 0; depth < MaxAdvanceDepth; depth++) {
            if (remain <= curS) {
                outLane = cur;
                outS = curS - remain;
                return true;
            }
            remain -= curS > 0f ? curS : 0f;
            int prev = ChoosePredecessor(cur, choice);
            if (prev < 0) {
                outLane = cur;
                outS = 0f;
                return false;
            }
            cur = prev;
            curS = LaneLength[cur];
            choice = -1;
        }
        outLane = cur;
        outS = curS;
        return false;
    }

    /// <summary>Free distance from (lane, s) until a blocked lane or the chain end, capped at maxDistance.</summary>
    public float FreeDistanceAhead(int lane, float s, float maxDistance, int preferred, int maxLanes) {
        float travelled = 0f;
        int cur = lane;
        float curS = s;
        int choice = preferred;
        for (int depth = 0; depth < maxLanes; depth++) {
            float avail = LaneLength[cur] - curS;
            if (avail <= 0f) {
                avail = 0f;
            }
            if (travelled + avail >= maxDistance) {
                return maxDistance;
            }
            travelled += avail;
            int next = ChooseSuccessor(cur, choice);
            if (next < 0) {
                return travelled;
            }
            cur = next;
            curS = 0f;
            choice = -1;
        }
        return travelled;
    }

    /// <summary>Lane id whose centre line is closest to <paramref name="p"/>, or -1.</summary>
    public int FindNearestLane(in Vec3 p, float maxDistance) {
        int resultCount = CollectLanes(p.x - maxDistance, p.z - maxDistance, p.x + maxDistance, p.z + maxDistance, _findScratch);
        int best = -1;
        float bestDist = maxDistance;
        for (int i = 0; i < resultCount; i++) {
            int lane = _findScratch[i];
            if (!LaneUsable[lane]) {
                continue;
            }
            if (TryProject(lane, p, out _, out _, out float dist) && dist <= bestDist) {
                if (best < 0 || dist < bestDist || (dist == bestDist && lane < best)) {
                    best = lane;
                    bestDist = dist;
                }
            }
        }
        return best;
    }

    private int[] _findScratch = Array.Empty<int>();

    /// <summary>Call after construction; sizes scratch buffers that depend on lane count.</summary>
    public void PrepareScratch() {
        _findScratch = new int[LaneCount];
    }
}
