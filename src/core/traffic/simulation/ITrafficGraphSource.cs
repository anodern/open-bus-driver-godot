using System;

namespace BusDriver.Core.traffic.simulation;

/// <summary>
/// Immutable lane description consumed by the simulation. Deliberately a plain struct owned by the
/// simulation namespace: the P1 lane graph (impl-plan §2.2) and the test-only synthetic builder both
/// feed the same columns, so the tick code never depends on the graph implementation.
/// </summary>
public struct SourceLane {
    /// <summary>Lane id; must equal the index passed to <see cref="ITrafficGraphSource"/>.</summary>
    public int Id;
    public TrafficLaneKind Kind;
    /// <summary>Arc length (m), must be &gt; 0.</summary>
    public float Length;
    /// <summary>Drivable width (m), used for obstacle lane projection.</summary>
    public float Width;
    /// <summary>Speed limit (m/s) from the frozen road profile.</summary>
    public float SpeedLimit;
    public int LeftLane;
    public int RightLane;
    /// <summary>Stop line distance from lane start, -1 when absent.</summary>
    public float StopLineS;
    public float MaxAbsCurvature;
    public bool AiForbidden;
    public int SourceOrigin;
    public int SourcePddNode;
    /// <summary>
    /// Physical junction the lane belongs to (-1 for ordinary road lanes). Every connector of one prefab
    /// placement shares it; the arbiter grants/conflicts at this level.
    /// </summary>
    public int JunctionId;
    /// <summary>
    /// Signal port the lane departs from (-1 when the lane is not a signalised entry connector). Dense per
    /// (prefab placement, PDD port node); traffic lights are looked up by this id.
    /// </summary>
    public int SignalPortId;
}

/// <summary>
/// Read-only graph input used only while building the simulation's flat lane columns. Implementations
/// may allocate; the tick hot path never calls this interface.
/// </summary>
public interface ITrafficGraphSource {
    int Version { get; }

    int LaneCount { get; }

    void GetLane(int lane, out SourceLane info);

    /// <summary>
    /// Lane centre polyline. Samples must be ordered by increasing <paramref name="sValues"/>, start at
    /// s = 0, and forwards must be unit length. A minimum of two samples is required.
    /// </summary>
    void GetSamples(int lane, out ReadOnlySpan<Vec3> positions, out ReadOnlySpan<Vec3> forwards, out ReadOnlySpan<float> sValues);

    void GetSuccessors(int lane, out ReadOnlySpan<int> successors);
}
