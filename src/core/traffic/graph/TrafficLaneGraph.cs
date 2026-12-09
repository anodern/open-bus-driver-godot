using System;

namespace BusDriver.Core.traffic.graph;

/// <summary>
/// Immutable baked lane graph (impl-plan §2.2). Pure data: no engine types, no per-frame allocation,
/// stable <see cref="Lane.Id"/> values for a given map + profile table.
/// </summary>
public sealed class TrafficLaneGraph {
    /// <summary>Maximum number of lanes returned by one spatial query.</summary>
    public const int QueryBufferSize = 8192;

    readonly Lane[] _lanes;
    readonly LaneSample[] _samples;
    readonly int[] _successors;
    readonly int[] _predecessors;
    readonly LaneSpatialIndex _index;
    readonly TrafficSignalPlan[] _signalPlans;
    [ThreadStatic] private static int[]? _queryBufferThread;
    readonly int _version;

    internal TrafficLaneGraph(Lane[] lanes, LaneSample[] samples, int[] successors, int[] predecessors,
        LaneSpatialIndex index, TrafficSignalPlan[]? signalPlans = null) {
        _lanes = lanes;
        _samples = samples;
        _successors = successors;
        _predecessors = predecessors;
        _index = index;
        _signalPlans = signalPlans ?? Array.Empty<TrafficSignalPlan>();
        _version = ComputeVersion(lanes, samples, successors, predecessors, _signalPlans);
    }

    /// <summary>
    /// Content hash of the lane/sample tables (FNV-1a). Stable for identical graph content, changes when
    /// geometry or topology changes; consumers rebuild when <see cref="Version"/> differs. This is NOT a
    /// monotonic build counter: two different maps may still collide (32-bit), so use it only as a
    /// change detector for the same source data.
    /// </summary>
    static int ComputeVersion(Lane[] lanes, LaneSample[] samples, int[] successors, int[] predecessors,
        TrafficSignalPlan[] signalPlans) {
        uint hash = 2166136261u;
        Mix(ref hash, (uint)lanes.Length);
        Mix(ref hash, (uint)samples.Length);
        Mix(ref hash, (uint)successors.Length);
        Mix(ref hash, (uint)predecessors.Length);
        Mix(ref hash, (uint)signalPlans.Length);
        for (int i = 0; i < lanes.Length; i++) {
            ref readonly Lane lane = ref lanes[i];
            Mix(ref hash, (uint)lane.Kind);
            Mix(ref hash, (uint)(lane.LookId + 1));
            Mix(ref hash, (uint)(lane.JunctionId + 1));
            Mix(ref hash, (uint)(lane.SignalPortId + 1));
            Mix(ref hash, (uint)(lane.SourceOrigin + 1));
            Mix(ref hash, (uint)(lane.SourcePddNode + 1));
            Mix(ref hash, (uint)lane.FirstSample);
            Mix(ref hash, (uint)lane.SampleCount);
            Mix(ref hash, (uint)(lane.SuccessorStart + 1));
            Mix(ref hash, (uint)lane.SuccessorCount);
            Mix(ref hash, (uint)(lane.PredecessorStart + 1));
            Mix(ref hash, (uint)lane.PredecessorCount);
            Mix(ref hash, (uint)(lane.LeftLane + 1));
            Mix(ref hash, (uint)(lane.RightLane + 1));
            Mix(ref hash, (uint)lane.LateralSide);
            Mix(ref hash, lane.AiForbidden ? 1u : 0u);
            Mix(ref hash, BitConverter.SingleToUInt32Bits(lane.Length));
            Mix(ref hash, BitConverter.SingleToUInt32Bits(lane.Width));
            Mix(ref hash, BitConverter.SingleToUInt32Bits(lane.SpeedLimit));
            Mix(ref hash, BitConverter.SingleToUInt32Bits(lane.StopLineS));
            Mix(ref hash, BitConverter.SingleToUInt32Bits(lane.MaxAbsCurvature));
        }

        // Every sample (position + forward + s) and every CSR edge value: the old hash sampled only every
        // fourth sample and hashed successor/predecessor *counts* but not their targets, so a topology-only
        // rebuild could keep a stale version and consumers would never reload.
        for (int i = 0; i < samples.Length; i++) {
            ref readonly LaneSample sample = ref samples[i];
            Mix(ref hash, BitConverter.SingleToUInt32Bits(sample.S));
            Mix(ref hash, BitConverter.SingleToUInt32Bits(sample.Position.x));
            Mix(ref hash, BitConverter.SingleToUInt32Bits(sample.Position.y));
            Mix(ref hash, BitConverter.SingleToUInt32Bits(sample.Position.z));
            Mix(ref hash, BitConverter.SingleToUInt32Bits(sample.Forward.x));
            Mix(ref hash, BitConverter.SingleToUInt32Bits(sample.Forward.y));
            Mix(ref hash, BitConverter.SingleToUInt32Bits(sample.Forward.z));
        }

        for (int i = 0; i < successors.Length; i++) {
            Mix(ref hash, (uint)successors[i]);
        }
        for (int i = 0; i < predecessors.Length; i++) {
            Mix(ref hash, (uint)predecessors[i]);
        }

        for (int p = 0; p < signalPlans.Length; p++) {
            TrafficSignalPlan plan = signalPlans[p];
            Mix(ref hash, (uint)(plan.PlacementOrigin + 1));
            Mix(ref hash, (uint)(plan.IntersectionId + 1));
            Mix(ref hash, (uint)plan.GroupCount);
            for (int i = 0; i < plan.SignalPortIds.Length; i++) {
                Mix(ref hash, (uint)(plan.SignalPortIds[i] + 1));
                Mix(ref hash, (uint)(plan.JunctionGroups[i] + 1));
            }
            for (int i = 0; i < plan.Lights.Length; i++) {
                TrafficSignalLight light = plan.Lights[i];
                Mix(ref hash, BitConverter.SingleToUInt32Bits(light.Position.x));
                Mix(ref hash, BitConverter.SingleToUInt32Bits(light.Position.y));
                Mix(ref hash, BitConverter.SingleToUInt32Bits(light.Position.z));
                Mix(ref hash, BitConverter.SingleToUInt32Bits(light.Direction.x));
                Mix(ref hash, BitConverter.SingleToUInt32Bits(light.Direction.y));
                Mix(ref hash, BitConverter.SingleToUInt32Bits(light.Direction.z));
                Mix(ref hash, (uint)(light.Group + 1));
                Mix(ref hash, (uint)(light.StyleIndex + 1));
            }
        }

        int version = (int)(hash & 0x7FFFFFFF);
        return version == 0 ? 1 : version;
    }

    static void Mix(ref uint hash, uint value) {
        hash ^= value;
        hash *= 16777619u;
    }

    /// <summary>Content hash of the baked graph (see remarks on <see cref="ComputeVersion"/>).</summary>
    public int Version => _version;

    /// <summary>
    /// Recomputes the content hash from the live tables. The audit compares it with <see cref="Version"/>
    /// to prove the version really covers the whole graph (topology, every sample and every signal plan).
    /// </summary>
    public int RecomputeVersion() =>
        ComputeVersion(_lanes, _samples, _successors, _predecessors, _signalPlans);

    public int LaneCount => _lanes.Length;

    public ReadOnlySpan<Lane> Lanes => _lanes;

    public ReadOnlySpan<LaneSample> Samples => _samples;

    /// <summary>CSR successor values; slice with <see cref="Lane.SuccessorStart"/> / <see cref="Lane.SuccessorCount"/>.</summary>
    public ReadOnlySpan<int> Successors => _successors;

    /// <summary>CSR predecessor values; slice with <see cref="Lane.PredecessorStart"/> / <see cref="Lane.PredecessorCount"/>.</summary>
    public ReadOnlySpan<int> Predecessors => _predecessors;

    /// <summary>
    /// Traffic-signal plans parsed from the prefab PDDs (one per prefab placement that carries light
    /// records). Empty for synthetic test graphs. Consumed by the signal controller and the light renderer.
    /// </summary>
    public ReadOnlySpan<TrafficSignalPlan> SignalPlans => _signalPlans;

    /// <summary>Occupied spatial cells (diagnostics).</summary>
    public int SpatialCellCount => _index.CellCount;

    public bool TryGetLane(int laneId, out Lane lane) {
        if ((uint)laneId >= (uint)_lanes.Length) {
            lane = default;
            return false;
        }

        lane = _lanes[laneId];
        return true;
    }

    /// <summary>Own samples of one lane (S starts at 0).</summary>
    public bool TryGetSamples(int laneId, out ReadOnlySpan<LaneSample> samples) {
        if ((uint)laneId >= (uint)_lanes.Length) {
            samples = default;
            return false;
        }

        ref readonly Lane lane = ref _lanes[laneId];
        samples = _samples.AsSpan(lane.FirstSample, lane.SampleCount);
        return true;
    }

    /// <summary>
    /// Samples the lane frame at arc length <paramref name="s"/> (clamped to [0, Length]). Zero
    /// allocation. Returns false for an invalid lane, a degenerate tangent or non-finite output.
    /// </summary>
    public bool TryGetFrame(int laneId, float s, out LaneFrame frame) {
        frame = default;
        if ((uint)laneId >= (uint)_lanes.Length) {
            return false;
        }

        ref readonly Lane lane = ref _lanes[laneId];
        if (lane.SampleCount < 2) {
            return false;
        }

        if (!float.IsFinite(s)) {
            return false;
        }

        float target = s;

        if (target < 0f) {
            target = 0f;
        } else if (target > lane.Length) {
            target = lane.Length;
        }

        int first = lane.FirstSample;
        int last = first + lane.SampleCount - 1;
        int lo = first;
        int hi = last;
        while (lo + 1 < hi) {
            int mid = (lo + hi) >> 1;
            if (_samples[mid].S <= target) {
                lo = mid;
            } else {
                hi = mid;
            }
        }

        ref readonly LaneSample a = ref _samples[lo];
        ref readonly LaneSample b = ref _samples[hi];
        float span = b.S - a.S;
        float t = span > GraphMath.Epsilon ? (target - a.S) / span : 0f;
        Vec3 position = GraphMath.Lerp(a.Position, b.Position, t);
        Vec3 forward = GraphMath.NormalizeOr(GraphMath.Lerp(a.Forward, b.Forward, t), a.Forward);
        if (GraphMath.LengthSq(forward) < 0.25f || !GraphMath.IsFinite(forward) || !GraphMath.IsFinite(position)) {
            return false;
        }

        float horizontal = MathF.Sqrt(forward.x * forward.x + forward.z * forward.z);
        if (horizontal < 0.5f) {
            return false;
        }

        Vec3 right = GraphMath.Right(forward);

        Vec3 up = GraphMath.Up(forward, right);
        frame = new LaneFrame(position, forward, right, up, target);
        return true;
    }

    public bool TryGetSuccessors(int laneId, out ReadOnlySpan<int> successors) {
        if ((uint)laneId >= (uint)_lanes.Length) {
            successors = default;
            return false;
        }

        ref readonly Lane lane = ref _lanes[laneId];
        successors = _successors.AsSpan(lane.SuccessorStart, lane.SuccessorCount);
        return true;
    }

    public bool TryGetPredecessors(int laneId, out ReadOnlySpan<int> predecessors) {
        if ((uint)laneId >= (uint)_lanes.Length) {
            predecessors = default;
            return false;
        }

        ref readonly Lane lane = ref _lanes[laneId];
        predecessors = _predecessors.AsSpan(lane.PredecessorStart, lane.PredecessorCount);
        return true;
    }

    /// <summary>
    /// Nearest lane centreline within <paramref name="maxDistance"/> metres. Zero allocation on the caller
    /// side: the query buffer is thread-static, and the spatial index serialises its visited-stamp access,
    /// so concurrent lookups (streaming worker + main thread) are safe. <paramref name="upAxisFilter"/>
    /// &gt; 0 rejects candidates whose vertical distance exceeds that many metres (default 4 m, which
    /// separates an overpass deck from the road underneath); 0 disables the filter. Ties resolve to the
    /// smaller lane id.
    /// </summary>
    public int FindNearestLane(Vec3 worldPosition, float maxDistance, float upAxisFilter = 4f) {
        if (!GraphMath.IsFinite(worldPosition) || maxDistance <= 0f || _lanes.Length == 0) {
            return -1;
        }

        int[] queryBuffer = _queryBufferThread;
        if (queryBuffer is null || queryBuffer.Length < Math.Min(QueryBufferSize, _lanes.Length)) {
            queryBuffer = new int[Math.Max(QueryBufferSize, _lanes.Length)];
            _queryBufferThread = queryBuffer;
        }
        int candidateCount = _index.Query(worldPosition, maxDistance, queryBuffer);
        float bestDistanceSq = maxDistance * maxDistance;
        int best = -1;
        for (int i = 0; i < candidateCount; i++) {
            int laneId = queryBuffer[i];
            ref readonly Lane lane = ref _lanes[laneId];
            int first = lane.FirstSample;
            int last = first + lane.SampleCount - 1;
            for (int s = first; s < last; s++) {
                ref readonly LaneSample a = ref _samples[s];
                ref readonly LaneSample b = ref _samples[s + 1];
                Vec3 ab = GraphMath.Sub(b.Position, a.Position);
                float lenSq = GraphMath.LengthSq(ab);
                float t = 0f;
                if (lenSq > GraphMath.Epsilon) {
                    t = GraphMath.Dot(GraphMath.Sub(worldPosition, a.Position), ab) / lenSq;
                    if (t < 0f) {
                        t = 0f;
                    } else if (t > 1f) {
                        t = 1f;
                    }
                }

                Vec3 closest = GraphMath.Lerp(a.Position, b.Position, t);
                if (upAxisFilter > 0 && MathF.Abs(closest.y - worldPosition.y) > upAxisFilter) {
                    continue;
                }

                Vec3 d = GraphMath.Sub(closest, worldPosition);
                float distanceSq = GraphMath.LengthSq(d);
                if (distanceSq < bestDistanceSq || (distanceSq == bestDistanceSq && best >= 0 && laneId < best)) {
                    bestDistanceSq = distanceSq;
                    best = laneId;
                }
            }
        }

        return best;
    }
}
