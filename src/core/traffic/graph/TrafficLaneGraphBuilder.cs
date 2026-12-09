using System;
using System.Collections.Generic;

namespace BusDriver.Core.traffic.graph;

/// <summary>
/// Public lane-graph construction API (impl-plan §2.2). Two users: the real-map bake
/// (<see cref="TrafficGraphBuilder"/>) and test fixtures / the P2 simulation bridge, which need to
/// assemble small synthetic graphs without touching graph internals.
/// <para>
/// Contract: <see cref="AddLane"/> requires at least two samples with strictly increasing
/// <see cref="LaneSample.S"/> starting at 0 and unit-length forwards; the builder derives
/// <see cref="Lane.Length"/> and <see cref="Lane.MaxAbsCurvature"/>. Lane ids are assigned in insertion
/// order, so the graph is deterministic. Successor/predecessor CSR arrays are sorted and de-duplicated
/// by lane id at <see cref="Build"/> time.
/// </para>
/// </summary>
public sealed class TrafficLaneGraphBuilder {
    readonly List<Lane> _lanes = new();
    readonly List<LaneSample> _samples = new();
    readonly List<List<int>> _successors = new();
    readonly List<List<int>> _predecessors = new();
    readonly List<int> _left = new();
    readonly List<int> _right = new();
    readonly List<TrafficSignalPlan> _signalPlans = new();

    public int LaneCount => _lanes.Count;

    /// <summary>Registers one traffic-signal plan (prefab PDD light data).</summary>
    public void AddSignalPlan(TrafficSignalPlan plan) {
        ArgumentNullException.ThrowIfNull(plan);
        _signalPlans.Add(plan);
    }

    /// <summary>
    /// Appends one lane and returns its id. The samples are copied; later mutation of the input span
    /// does not affect the graph.
    /// </summary>
    public int AddLane(
        LaneKind kind,
        ReadOnlySpan<LaneSample> samples,
        float width,
        float speedLimit,
        int junctionId = -1,
        bool aiForbidden = false,
        int sourceOrigin = -1,
        int sourcePddNode = -1,
        float stopLineS = -1f,
        uint lookId = Lane.NoLook,
        sbyte lateralSide = 0,
        int signalPortId = -1) {
        if (samples.Length < 2) {
            throw new ArgumentException("a lane needs at least 2 samples", nameof(samples));
        }

        if (!(width > 0f) || !float.IsFinite(width)) {
            throw new ArgumentOutOfRangeException(nameof(width), "lane width must be finite and > 0");
        }

        if (!(speedLimit >= 0f) || !float.IsFinite(speedLimit)) {
            throw new ArgumentOutOfRangeException(nameof(speedLimit), "speed limit must be finite and >= 0");
        }

        int id = _lanes.Count;
        int firstSample = _samples.Count;
        float maxAbsCurvature = 0f;
        for (int i = 0; i < samples.Length; i++) {
            LaneSample sample = samples[i];
            if (!GraphMath.IsFinite(sample.Position) || !GraphMath.IsFinite(sample.Forward)) {
                throw new ArgumentException("sample position/forward must be finite", nameof(samples));
            }

            if (i == 0) {
                if (MathF.Abs(sample.S) > 1e-3f) {
                    throw new ArgumentException("sample S must start at 0", nameof(samples));
                }
            } else {
                float ds = sample.S - samples[i - 1].S;
                if (!(ds > 0f)) {
                    throw new ArgumentException("sample S must be strictly increasing", nameof(samples));
                }

                Vec3 previous = GraphMath.NormalizeOr(samples[i - 1].Forward, new Vec3(0f, 0f, 1f));
                Vec3 current = GraphMath.NormalizeOr(sample.Forward, previous);
                float cos = GraphMath.Clamp(GraphMath.Dot(previous, current), -1f, 1f);
                float curvature = MathF.Acos(cos) / ds;
                if (curvature > maxAbsCurvature) {
                    maxAbsCurvature = curvature;
                }
            }

            Vec3 forward = GraphMath.NormalizeOr(sample.Forward, new Vec3(0f, 0f, 1f));
            _samples.Add(new LaneSample(sample.Position, forward, sample.S));
        }

        float length = samples[samples.Length - 1].S;
        if (!(length > 0f)) {
            throw new ArgumentException("lane length must be > 0", nameof(samples));
        }

        _lanes.Add(new Lane {
            Id = id,
            Kind = kind,
            Length = length,
            Width = width,
            SpeedLimit = speedLimit,
            LeftLane = -1,
            RightLane = -1,
            FirstSample = firstSample,
            SampleCount = samples.Length,
            AiForbidden = aiForbidden,
            SourceOrigin = sourceOrigin,
            SourcePddNode = sourcePddNode,
            StopLineS = stopLineS,
            MaxAbsCurvature = maxAbsCurvature,
            JunctionId = junctionId,
            SignalPortId = signalPortId,
            LookId = lookId,
            LateralSide = lateralSide,
        });
        _successors.Add(new List<int>());
        _predecessors.Add(new List<int>());
        _left.Add(-1);
        _right.Add(-1);
        return id;
    }

    /// <summary>Adds a directed edge <paramref name="from"/> → <paramref name="to"/> (idempotent).</summary>
    public void AddSuccessor(int from, int to) {
        ValidateLane(from);
        ValidateLane(to);
        if (!_successors[from].Contains(to)) {
            _successors[from].Add(to);
        }

        if (!_predecessors[to].Contains(from)) {
            _predecessors[to].Add(from);
        }
    }

    /// <summary>Adds a directed edge <paramref name="from"/> ← <paramref name="to"/> (idempotent).</summary>
    public void AddPredecessor(int from, int to) => AddSuccessor(to, from);

    /// <summary>Sets the adjacent-lane links; -1 clears.</summary>
    public void SetNeighbours(int lane, int left, int right) {
        ValidateLane(lane);
        if (left >= 0) {
            ValidateLane(left);
        }

        if (right >= 0) {
            ValidateLane(right);
        }

        _left[lane] = left;
        _right[lane] = right;
    }

    /// <summary>Flips the AI-forbidden flag (e.g. after port audit discovered an ambiguity).</summary>
    public void SetAiForbidden(int lane, bool value) {
        ValidateLane(lane);
        Lane current = _lanes[lane];
        current.AiForbidden = value;
        _lanes[lane] = current;
    }

    /// <summary>Replaces the junction key of a lane (used by audit overrides).</summary>
    public void SetJunctionId(int lane, int junctionId) {
        ValidateLane(lane);
        Lane current = _lanes[lane];
        current.JunctionId = junctionId;
        _lanes[lane] = current;
    }

    /// <summary>Replaces the signal port key of a lane (entry connectors are patched after port attachment).</summary>
    public void SetSignalPortId(int lane, int signalPortId) {
        ValidateLane(lane);
        Lane current = _lanes[lane];
        current.SignalPortId = signalPortId;
        _lanes[lane] = current;
    }

    /// <summary>
    /// Replaces the speed limit of a lane. Connectors are built before their neighbouring roads, so their
    /// inherited limit is patched here after the road lanes exist.
    /// </summary>
    public void SetSpeedLimit(int lane, float speedLimit) {
        ValidateLane(lane);
        if (!(speedLimit >= 0f) || !float.IsFinite(speedLimit)) {
            return;
        }
        Lane current = _lanes[lane];
        current.SpeedLimit = speedLimit;
        _lanes[lane] = current;
    }

    /// <summary>Replaces the source PDD node of a lane (connectors learn it after port attachment).</summary>
    public void SetSourcePddNode(int lane, int sourcePddNode) {
        ValidateLane(lane);
        Lane current = _lanes[lane];
        current.SourcePddNode = sourcePddNode;
        _lanes[lane] = current;
    }

    /// <summary>Bakes the immutable graph (spatial index included).</summary>
    public TrafficLaneGraph Build() {
        var lanes = new Lane[_lanes.Count];
        var successorValues = new List<int>();
        var predecessorValues = new List<int>();
        for (int i = 0; i < lanes.Length; i++) {
            Lane lane = _lanes[i];
            List<int> successors = _successors[i];
            successors.Sort();
            lane.SuccessorStart = successorValues.Count;
            lane.SuccessorCount = successors.Count;
            successorValues.AddRange(successors);

            List<int> predecessors = _predecessors[i];
            predecessors.Sort();
            lane.PredecessorStart = predecessorValues.Count;
            lane.PredecessorCount = predecessors.Count;
            predecessorValues.AddRange(predecessors);

            lane.LeftLane = _left[i];
            lane.RightLane = _right[i];
            lanes[i] = lane;
        }

        LaneSample[] samples = _samples.ToArray();
        LaneSpatialIndex index = LaneSpatialIndex.Build(lanes, samples);
        return new TrafficLaneGraph(lanes, samples, successorValues.ToArray(), predecessorValues.ToArray(), index,
            _signalPlans.ToArray());
    }

    void ValidateLane(int lane) {
        if ((uint)lane >= (uint)_lanes.Count) {
            throw new ArgumentOutOfRangeException(nameof(lane), "unknown lane id");
        }
    }
}
