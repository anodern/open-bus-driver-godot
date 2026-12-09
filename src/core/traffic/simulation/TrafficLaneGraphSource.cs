using System;
using BusDriver.Core.traffic.graph;
using Vec3 = BusDriver.Core.Vec3;

namespace BusDriver.Core.traffic.simulation;

/// <summary>
/// Bridges the baked lane graph (<see cref="TrafficLaneGraph"/>, owned by the graph/bake stage) into the
/// flat, engine-independent view the simulation consumes (<see cref="ITrafficGraphSource"/>).
///
/// The adapter snapshots the graph once at construction: the simulation copies lane columns and sample
/// arrays into its own SoA tables anyway, and a snapshot keeps <see cref="Version"/> tied to exactly the
/// data it was built from. When the bake publishes a new graph version, construct a new adapter and a new
/// <see cref="TrafficWorld"/>; the world rejects tick inputs carrying an older graph version.
/// </summary>
public sealed class TrafficLaneGraphSource : ITrafficGraphSource {
    private readonly SourceLane[] _lanes;
    private readonly Vec3[][] _positions;
    private readonly Vec3[][] _forwards;
    private readonly float[][] _sValues;
    private readonly int[][] _successors;

    public TrafficLaneGraphSource(TrafficLaneGraph graph) {
        ArgumentNullException.ThrowIfNull(graph);
        Graph = graph;
        int laneCount = graph.LaneCount;
        _lanes = new SourceLane[laneCount];
        _positions = new Vec3[laneCount][];
        _forwards = new Vec3[laneCount][];
        _sValues = new float[laneCount][];
        _successors = new int[laneCount][];

        ReadOnlySpan<Lane> lanes = graph.Lanes;
        ReadOnlySpan<LaneSample> samples = graph.Samples;
        ReadOnlySpan<int> successors = graph.Successors;
        for (int i = 0; i < laneCount; i++) {
            ref readonly Lane lane = ref lanes[i];
            SourceLane info = default;
            info.Id = lane.Id;
            info.Kind = lane.Kind == LaneKind.Connector ? TrafficLaneKind.Connector : TrafficLaneKind.Road;
            info.Length = lane.Length;
            info.Width = lane.Width;
            info.SpeedLimit = lane.SpeedLimit;
            info.LeftLane = lane.LeftLane;
            info.RightLane = lane.RightLane;
            info.StopLineS = lane.StopLineS;
            info.MaxAbsCurvature = lane.MaxAbsCurvature;
            info.AiForbidden = lane.AiForbidden;
            info.SourceOrigin = lane.SourceOrigin;
            info.SourcePddNode = lane.SourcePddNode;
            info.JunctionId = lane.JunctionId >= 0 ? lane.JunctionId : -1;
            info.SignalPortId = lane.SignalPortId >= 0 ? lane.SignalPortId : -1;
            _lanes[i] = info;

            int sampleStart = lane.FirstSample;
            int sampleCount = lane.SampleCount;
            Vec3[] positions = new Vec3[sampleCount];
            Vec3[] forwards = new Vec3[sampleCount];
            float[] sValues = new float[sampleCount];
            for (int k = 0; k < sampleCount; k++) {
                ref readonly LaneSample sample = ref samples[sampleStart + k];
                positions[k] = sample.Position;
                forwards[k] = sample.Forward;
                sValues[k] = sample.S;
            }
            _positions[i] = positions;
            _forwards[i] = forwards;
            _sValues[i] = sValues;

            int succStart = lane.SuccessorStart;
            int succCount = lane.SuccessorCount;
            int[] laneSuccessors = new int[succCount];
            for (int k = 0; k < succCount; k++) {
                laneSuccessors[k] = successors[succStart + k];
            }
            _successors[i] = laneSuccessors;
        }
    }

    /// <summary>The wrapped graph (version, spatial index and raw columns remain available).</summary>
    public TrafficLaneGraph Graph { get; }

    public int Version => Graph.Version;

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
