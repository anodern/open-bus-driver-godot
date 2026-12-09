using System;
using System.Collections.Generic;
using BusDriver.Core;

namespace BusDriver.Core.traffic.simulation;

/// <summary>
/// Test-only graph builder. It owns no Godot dependency and produces the same flat columns as the
/// P1 <c>TrafficLaneGraph</c> adapter, so the whole tick pipeline can be exercised before the baked
/// lane graph exists. Sample spacing is fixed at 4 m; the last sample is always exactly at s = length.
/// </summary>
public sealed class SyntheticGraphBuilder {
    public const float SampleSpacing = 4f;

    private readonly List<SourceLane> _lanes = new();
    private readonly List<Vec3[]> _positions = new();
    private readonly List<Vec3[]> _forwards = new();
    private readonly List<float[]> _sValues = new();
    private readonly List<int[]> _successors = new();
    private int _version = 1;

    public int LaneCount => _lanes.Count;

    /// <summary>Adds a straight lane starting at <paramref name="start"/> heading along <paramref name="forward"/>.</summary>
    public int AddStraightLane(Vec3 start, Vec3 forward, float length, float width = 3.5f, float speedLimit = 20f,
        TrafficLaneKind kind = TrafficLaneKind.Road, int junctionId = -1, float maxAbsCurvature = 0f,
        float stopLineS = -1f, int sourceOrigin = 0, int sourcePddNode = 0, int signalPortId = -1) {
        Vec3 f = TrafficVec.Normalize(forward);
        int sampleCount = Math.Max(2, (int)MathF.Floor(length / SampleSpacing) + 1);
        if (sampleCount * SampleSpacing < length - 1e-3f) {
            sampleCount++;
        }
        Vec3[] positions = new Vec3[sampleCount];
        Vec3[] forwards = new Vec3[sampleCount];
        float[] samples = new float[sampleCount];
        for (int i = 0; i < sampleCount; i++) {
            float s = i == sampleCount - 1 ? length : MathF.Min(length, i * SampleSpacing);
            samples[i] = s;
            positions[i] = new Vec3(start.x + f.x * s, start.y + f.y * s, start.z + f.z * s);
            forwards[i] = f;
        }
        return AddRawLane(length, width, speedLimit, kind, junctionId, maxAbsCurvature, stopLineS, sourceOrigin,
            sourcePddNode, signalPortId, positions, forwards, samples);
    }

    /// <summary>Adds a circular arc lane; <paramref name="radius"/> must be &gt; 0.</summary>
    public int AddArcLane(float radius, float startAngleRad, float length, float width = 3.5f, float speedLimit = 20f,
        TrafficLaneKind kind = TrafficLaneKind.Road, int junctionId = -1, int signalPortId = -1) {
        int sampleCount = Math.Max(2, (int)MathF.Floor(length / SampleSpacing) + 1);
        if (sampleCount * SampleSpacing < length - 1e-3f) {
            sampleCount++;
        }
        Vec3[] positions = new Vec3[sampleCount];
        Vec3[] forwards = new Vec3[sampleCount];
        float[] samples = new float[sampleCount];
        float sweep = length / MathF.Max(radius, 1e-3f);
        for (int i = 0; i < sampleCount; i++) {
            float s = i == sampleCount - 1 ? length : MathF.Min(length, i * SampleSpacing);
            float angle = startAngleRad + sweep * (s / length);
            positions[i] = new Vec3(radius * MathF.Sin(angle), 0f, radius * MathF.Cos(angle));
            forwards[i] = new Vec3(MathF.Cos(angle), 0f, -MathF.Sin(angle));
            samples[i] = s;
        }
        return AddRawLane(length, width, speedLimit, kind, junctionId, 1f / MathF.Max(radius, 1e-3f), -1f, 0, 0,
            signalPortId, positions, forwards, samples);
    }

    private int AddRawLane(float length, float width, float speedLimit, TrafficLaneKind kind, int junctionId,
        float maxAbsCurvature, float stopLineS, int sourceOrigin, int sourcePddNode, int signalPortId,
        Vec3[] positions, Vec3[] forwards, float[] samples) {
        SourceLane lane = new() {
            Id = _lanes.Count,
            Kind = kind,
            Length = length,
            Width = width,
            SpeedLimit = speedLimit,
            LeftLane = -1,
            RightLane = -1,
            StopLineS = stopLineS,
            MaxAbsCurvature = maxAbsCurvature,
            AiForbidden = false,
            SourceOrigin = sourceOrigin,
            SourcePddNode = sourcePddNode,
            JunctionId = junctionId,
            SignalPortId = signalPortId,
        };
        _lanes.Add(lane);
        _positions.Add(positions);
        _forwards.Add(forwards);
        _sValues.Add(samples);
        _successors.Add(Array.Empty<int>());
        return lane.Id;
    }

    public void AddSuccessor(int from, int to) {
        int[] existing = _successors[from];
        int[] grown = new int[existing.Length + 1];
        Array.Copy(existing, grown, existing.Length);
        grown[existing.Length] = to;
        _successors[from] = grown;
    }

    public void SetLanePair(int left, int right) {
        SourceLane a = _lanes[left];
        a.LeftLane = right;
        _lanes[left] = a;
        SourceLane b = _lanes[right];
        b.RightLane = left;
        _lanes[right] = b;
    }

    public ITrafficGraphSource Build() {
        _version++;
        return new SyntheticGraph(_version, _lanes.ToArray(), _positions.ToArray(), _forwards.ToArray(),
            _sValues.ToArray(), _successors.ToArray());
    }

    private sealed class SyntheticGraph : ITrafficGraphSource {
        private readonly SourceLane[] _lanes;
        private readonly Vec3[][] _positions;
        private readonly Vec3[][] _forwards;
        private readonly float[][] _sValues;
        private readonly int[][] _successors;

        public SyntheticGraph(int version, SourceLane[] lanes, Vec3[][] positions, Vec3[][] forwards,
            float[][] sValues, int[][] successors) {
            Version = version;
            _lanes = lanes;
            _positions = positions;
            _forwards = forwards;
            _sValues = sValues;
            _successors = successors;
        }

        public int Version { get; }

        public int LaneCount => _lanes.Length;

        public void GetLane(int lane, out SourceLane info) => info = _lanes[lane];

        public void GetSamples(int lane, out ReadOnlySpan<Vec3> positions, out ReadOnlySpan<Vec3> forwards,
            out ReadOnlySpan<float> sValues) {
            positions = _positions[lane];
            forwards = _forwards[lane];
            sValues = _sValues[lane];
        }

        public void GetSuccessors(int lane, out ReadOnlySpan<int> successors) => successors = _successors[lane];
    }
}

/// <summary>Ready-made synthetic topologies used by the headless traffic simulation tests.</summary>
public static class SyntheticGraphs {
    /// <summary>Single straight lane, 600 m by default.</summary>
    public static ITrafficGraphSource Straight(float length = 600f, float speedLimit = 25f, int lanes = 1) {
        SyntheticGraphBuilder builder = new();
        int first = builder.AddStraightLane(Vec3.Zero, new Vec3(0f, 0f, 1f), length, 3.5f, speedLimit);
        for (int i = 1; i < lanes; i++) {
            int lane = builder.AddStraightLane(new Vec3(i * 3.5f, 0f, 0f), new Vec3(0f, 0f, 1f), length, 3.5f,
                speedLimit);
            builder.SetLanePair(first + i - 1, lane);
            first = lane;
        }
        return builder.Build();
    }

    /// <summary>Straight chain of ordinary road lanes, lane i feeds lane i+1 (last lane is a sink).</summary>
    public static ITrafficGraphSource Chain(int segments = 4, float segmentLength = 100f, float speedLimit = 20f) {
        segments = Math.Max(2, segments);
        segmentLength = MathF.Max(20f, segmentLength);
        SyntheticGraphBuilder builder = new();
        for (int i = 0; i < segments; i++) {
            builder.AddStraightLane(new Vec3(0f, 0f, i * segmentLength), new Vec3(0f, 0f, 1f), segmentLength, 3.5f,
                speedLimit);
        }
        for (int i = 0; i + 1 < segments; i++) {
            builder.AddSuccessor(i, i + 1);
        }
        return builder.Build();
    }

    /// <summary>Two straight lanes going in the same direction (side by side, no lane changing yet).</summary>
    public static ITrafficGraphSource StraightPair(float length = 600f, float speedLimit = 25f) {
        SyntheticGraphBuilder builder = new();
        builder.AddStraightLane(Vec3.Zero, new Vec3(0f, 0f, 1f), length, 3.5f, speedLimit);
        builder.AddStraightLane(new Vec3(3.5f, 0f, 0f), new Vec3(0f, 0f, 1f), length, 3.5f, speedLimit);
        builder.SetLanePair(0, 1);
        return builder.Build();
    }

    /// <summary>
    /// Long ring used for sustained runs: <paramref name="segments"/> arc lanes, every lane has exactly one
    /// successor and the last one closes the loop, so vehicles never reach a sink.
    /// </summary>
    public static ITrafficGraphSource Ring(int segments = 40, float segmentLength = 150f, float speedLimit = 25f) {
        segments = Math.Max(4, segments);
        segmentLength = MathF.Max(20f, segmentLength);
        SyntheticGraphBuilder builder = new();
        float radius = segments * segmentLength / (2f * MathF.PI);
        float sweep = 2f * MathF.PI / segments;
        for (int i = 0; i < segments; i++) {
            builder.AddArcLane(radius, i * sweep, segmentLength, 3.5f, speedLimit);
        }
        for (int i = 0; i < segments; i++) {
            builder.AddSuccessor(i, (i + 1) % segments);
        }
        return builder.Build();
    }

    /// <summary>
    /// Four approaches feeding four connector lanes that all share one junction id, then four exit lanes.
    /// Layout: lane 4i = approach, 4i+? is not used; the exact index map is returned by
    /// <see cref="CrossJunctionLayout"/>.
    /// </summary>
    public static ITrafficGraphSource CrossJunction(float approachLength = 120f, float connectorLength = 14f,
        float exitLength = 200f, float speedLimit = 20f, int junctionId = 900) {
        SyntheticGraphBuilder builder = new();
        for (int i = 0; i < 4; i++) {
            float offset = i * 40f;
            int approach = builder.AddStraightLane(new Vec3(offset, 0f, -approachLength), new Vec3(0f, 0f, 1f),
                approachLength, 3.5f, speedLimit);
            int connector = builder.AddStraightLane(new Vec3(offset, 0f, 0f), new Vec3(0f, 0f, 1f), connectorLength,
                3.5f, speedLimit, TrafficLaneKind.Connector, junctionId, 0f);
            int exit = builder.AddStraightLane(new Vec3(offset, 0f, connectorLength), new Vec3(0f, 0f, 1f),
                exitLength, 3.5f, speedLimit);
            builder.AddSuccessor(approach, connector);
            builder.AddSuccessor(connector, exit);
        }
        return builder.Build();
    }

    /// <summary>
    /// Two parallel approaches feeding one physical junction through separate signal ports (0 and 1).
    /// The connector centre lines are 40 m apart, so both ports may hold a permit at the same time.
    /// Used by the ReleaseCleared regression: after the first holder leaves, the compacted holder must keep
    /// its own port so a same-port follower is not rejected as a cross-port conflict.
    /// Lane map: 0 = approach A, 1 = connector A, 2 = exit A, 3 = approach B, 4 = connector B, 5 = exit B.
    /// </summary>
    public static ITrafficGraphSource ParallelPortsJunction(float approachLength = 120f,
        float connectorLength = 14f, float exitLength = 200f, float speedLimit = 20f, int junctionId = 900) {
        SyntheticGraphBuilder builder = new();
        for (int i = 0; i < 2; i++) {
            float offset = i * 40f;
            int approach = builder.AddStraightLane(new Vec3(offset, 0f, -approachLength),
                new Vec3(0f, 0f, 1f), approachLength, 3.5f, speedLimit);
            int connector = builder.AddStraightLane(new Vec3(offset, 0f, 0f), new Vec3(0f, 0f, 1f),
                connectorLength, 3.5f, speedLimit, TrafficLaneKind.Connector, junctionId, 0f, -1f, 0, 0, i);
            int exit = builder.AddStraightLane(new Vec3(offset, 0f, connectorLength), new Vec3(0f, 0f, 1f),
                exitLength, 3.5f, speedLimit);
            builder.AddSuccessor(approach, connector);
            builder.AddSuccessor(connector, exit);
        }
        return builder.Build();
    }

    /// <summary>
    /// Four-way crossing with two perpendicular approaches whose connector lanes cross at the origin
    /// (south approach joins the +Z connector, west approach joins the +X connector). Both connectors share
    /// one junction id, so the conflict table has to serialise those two movements while the parallel
    /// <see cref="CrossJunction"/> graph must stay concurrent.
    /// Lane map: 0 = south approach, 1 = south connector (+Z), 2 = north exit, 3 = west approach,
    /// 4 = west connector (+X), 5 = east exit.
    /// </summary>
    public static ITrafficGraphSource CrossingJunction(float approachLength = 120f, float connectorLength = 14f,
        float exitLength = 200f, float speedLimit = 20f, int junctionId = 900) {
        SyntheticGraphBuilder builder = new();
        int southApproach = builder.AddStraightLane(new Vec3(0f, 0f, -approachLength), new Vec3(0f, 0f, 1f),
            approachLength, 3.5f, speedLimit);
        int southConnector = builder.AddStraightLane(new Vec3(0f, 0f, 0f), new Vec3(0f, 0f, 1f), connectorLength,
            3.5f, speedLimit, TrafficLaneKind.Connector, junctionId, 0f);
        int northExit = builder.AddStraightLane(new Vec3(0f, 0f, connectorLength), new Vec3(0f, 0f, 1f),
            exitLength, 3.5f, speedLimit);
        builder.AddSuccessor(southApproach, southConnector);
        builder.AddSuccessor(southConnector, northExit);

        int westApproach = builder.AddStraightLane(new Vec3(-approachLength, 0f, 0f), new Vec3(1f, 0f, 0f),
            approachLength, 3.5f, speedLimit);
        int westConnector = builder.AddStraightLane(new Vec3(0f, 0f, 0f), new Vec3(1f, 0f, 0f), connectorLength,
            3.5f, speedLimit, TrafficLaneKind.Connector, junctionId, 0f);
        int eastExit = builder.AddStraightLane(new Vec3(connectorLength, 0f, 0f), new Vec3(1f, 0f, 0f),
            exitLength, 3.5f, speedLimit);
        builder.AddSuccessor(westApproach, westConnector);
        builder.AddSuccessor(westConnector, eastExit);
        return builder.Build();
    }

    /// <summary>
    /// Same perpendicular crossing as <see cref="CrossingJunction"/>, but the two entry connectors carry
    /// explicit signal port ids (0 and 1) so a test can drive them with independent lights while the
    /// arbiter still sees one physical junction.
    /// </summary>
    public static ITrafficGraphSource CrossingJunctionWithPorts(float approachLength = 120f,
        float connectorLength = 14f, float exitLength = 200f, float speedLimit = 20f, int junctionId = 900) {
        SyntheticGraphBuilder builder = new();
        int southApproach = builder.AddStraightLane(new Vec3(0f, 0f, -approachLength), new Vec3(0f, 0f, 1f),
            approachLength, 3.5f, speedLimit);
        int southConnector = builder.AddStraightLane(new Vec3(0f, 0f, 0f), new Vec3(0f, 0f, 1f), connectorLength,
            3.5f, speedLimit, TrafficLaneKind.Connector, junctionId, 0f, -1f, 0, 0, 0);
        int northExit = builder.AddStraightLane(new Vec3(0f, 0f, connectorLength), new Vec3(0f, 0f, 1f),
            exitLength, 3.5f, speedLimit);
        builder.AddSuccessor(southApproach, southConnector);
        builder.AddSuccessor(southConnector, northExit);

        int westApproach = builder.AddStraightLane(new Vec3(-approachLength, 0f, 0f), new Vec3(1f, 0f, 0f),
            approachLength, 3.5f, speedLimit);
        int westConnector = builder.AddStraightLane(new Vec3(0f, 0f, 0f), new Vec3(1f, 0f, 0f), connectorLength,
            3.5f, speedLimit, TrafficLaneKind.Connector, junctionId, 0f, -1f, 0, 0, 1);
        int eastExit = builder.AddStraightLane(new Vec3(connectorLength, 0f, 0f), new Vec3(1f, 0f, 0f),
            exitLength, 3.5f, speedLimit);
        builder.AddSuccessor(westApproach, westConnector);
        builder.AddSuccessor(westConnector, eastExit);
        return builder.Build();
    }

    /// <summary>
    /// Opposing movements of one physical junction whose paths cross: the south approach turns left while
    /// the opposite (north) approach runs straight through. Used to prove that two ports showing green in
    /// the same phase still cannot enter together when their movements conflict.
    /// Lane map: 0 = south approach, 1 = south left-turn connector, 2 = west exit,
    /// 3 = north approach, 4 = north through connector, 5 = south exit.
    /// </summary>
    public static ITrafficGraphSource OpposingLeftTurnJunction(float approachLength = 120f,
        float speedLimit = 20f, int junctionId = 900) {
        SyntheticGraphBuilder builder = new();
        int southApproach = builder.AddStraightLane(new Vec3(0f, 0f, -approachLength), new Vec3(0f, 0f, 1f),
            approachLength, 3.5f, speedLimit);
        // Left turn from the south: north-west diagonal, crossing the opposing through movement at x=-5,z=5.
        int southConnector = builder.AddStraightLane(new Vec3(0f, 0f, 0f),
            new Vec3(-0.70710678f, 0f, 0.70710678f), 14.142136f, 3.5f, speedLimit,
            TrafficLaneKind.Connector, junctionId, 0f, -1f, 0, 0, 0);
        Vec3 southExitStart = new(-10f, 0f, 10f);
        int westExit = builder.AddStraightLane(southExitStart, new Vec3(-1f, 0f, 0f), 200f, 3.5f, speedLimit);
        builder.AddSuccessor(southApproach, southConnector);
        builder.AddSuccessor(southConnector, westExit);

        int northApproach = builder.AddStraightLane(new Vec3(-5f, 0f, 14f + approachLength), new Vec3(0f, 0f, -1f),
            approachLength, 3.5f, speedLimit);
        int northConnector = builder.AddStraightLane(new Vec3(-5f, 0f, 14f), new Vec3(0f, 0f, -1f), 28f, 3.5f,
            speedLimit, TrafficLaneKind.Connector, junctionId, 0f, -1f, 0, 0, 1);
        int southExit = builder.AddStraightLane(new Vec3(-5f, 0f, -14f), new Vec3(0f, 0f, -1f), 200f, 3.5f,
            speedLimit);
        builder.AddSuccessor(northApproach, northConnector);
        builder.AddSuccessor(northConnector, southExit);
        return builder.Build();
    }
}
