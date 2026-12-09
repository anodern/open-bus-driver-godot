using System;

namespace BusDriver.Core.traffic.graph;

/// <summary>Lane origin class (impl-plan §2.2).</summary>
public enum LaneKind : byte {
    /// <summary>Lane carved from an MBD road segment (one side of the centreline).</summary>
    Road = 0,
    /// <summary>Lane carved from a PDD prefab curve (junction / connector).</summary>
    Connector = 1,
}

/// <summary>
/// Immutable lane snapshot (impl-plan §2.2). Stored in a flat array owned by
/// <see cref="TrafficLaneGraph"/>; <see cref="Id"/> always equals the array index and is stable for a
/// given map + profile table (build order is deterministic).
/// </summary>
public struct Lane {
    /// <summary>Lane id; equals the index in <see cref="TrafficLaneGraph.Lanes"/>.</summary>
    public int Id;
    public LaneKind Kind;
    /// <summary>Own arc length (m), measured on this lane's centre polyline. Always &gt; 0.</summary>
    public float Length;
    /// <summary>Drivable width (m).</summary>
    public float Width;
    /// <summary>Speed limit (m/s) from the frozen road profile (documented class default).</summary>
    public float SpeedLimit;
    /// <summary>Adjacent lane to the left of the travel direction, -1 when none.</summary>
    public int LeftLane;
    /// <summary>Adjacent lane to the right of the travel direction, -1 when none.</summary>
    public int RightLane;
    /// <summary>Index of the first <see cref="LaneSample"/> in the graph sample array.</summary>
    public int FirstSample;
    /// <summary>Number of samples owned by this lane (always &gt;= 2).</summary>
    public int SampleCount;
    /// <summary>True when AI traffic must never enter this lane (NoTraffic, terrain-only, unverified port).</summary>
    public bool AiForbidden;
    /// <summary>MBD origin index for road lanes; -1 for connector lanes.</summary>
    public int SourceOrigin;
    /// <summary>PDD node index for connector lanes; -1 for road lanes.</summary>
    public int SourcePddNode;
    /// <summary>Stop line distance from lane start (m); -1 when the lane has none.</summary>
    public float StopLineS;
    /// <summary>Maximum absolute curvature along the lane (1/m).</summary>
    public float MaxAbsCurvature;
    /// <summary>CSR start into <see cref="TrafficLaneGraph.Successors"/>.</summary>
    public int SuccessorStart;
    public int SuccessorCount;
    /// <summary>CSR start into <see cref="TrafficLaneGraph.Predecessors"/>.</summary>
    public int PredecessorStart;
    public int PredecessorCount;
    /// <summary>
    /// Physical junction id (dense 0..IntersectionCount-1, one per prefab placement). Every connector
    /// curve of the same prefab placement shares it; the arbiter grants/conflicts at this level. -1 for
    /// ordinary road lanes.
    /// </summary>
    public int JunctionId;
    /// <summary>
    /// Signal port id (dense 0..SignalPortCount-1, one per prefab placement + PDD port node). Only the
    /// entry connector that departs a signalised port carries it; traffic lights are keyed by this id.
    /// -1 for interior connectors, road lanes, and unsignalised ports.
    /// </summary>
    public int SignalPortId;
    /// <summary>Road look id this lane was baked from; <see cref="NoLook"/> for connectors.</summary>
    public uint LookId;
    /// <summary>Lateral side of the road centreline: +1 / -1; 0 for connectors.</summary>
    public sbyte LateralSide;

    /// <summary>Sentinel look id used for connector lanes.</summary>
    public const uint NoLook = uint.MaxValue;
}

/// <summary>Sampled lane frame (position + orthonormal basis) at arc length <see cref="S"/>.</summary>
public readonly struct LaneFrame {
    public readonly Vec3 Position;
    public readonly Vec3 Forward;
    public readonly Vec3 Right;
    public readonly Vec3 Up;
    public readonly float S;

    public LaneFrame(Vec3 position, Vec3 forward, Vec3 right, Vec3 up, float s) {
        Position = position;
        Forward = forward;
        Right = right;
        Up = up;
        S = s;
    }
}

/// <summary>Polyline sample of a lane centreline. Forward is unit length.</summary>
public readonly struct LaneSample {
    public readonly Vec3 Position;
    public readonly Vec3 Forward;
    public readonly float S;

    public LaneSample(Vec3 position, Vec3 forward, float s) {
        Position = position;
        Forward = forward;
        S = s;
    }
}

/// <summary>Small engine-free vector helpers over the shared <see cref="Vec3"/> struct.</summary>
public static class GraphMath {
    public const float Epsilon = 1e-5f;

    public static Vec3 Add(Vec3 a, Vec3 b) => new(a.x + b.x, a.y + b.y, a.z + b.z);
    public static Vec3 Sub(Vec3 a, Vec3 b) => new(a.x - b.x, a.y - b.y, a.z - b.z);
    public static Vec3 Mul(Vec3 a, float s) => new(a.x * s, a.y * s, a.z * s);
    public static float Dot(Vec3 a, Vec3 b) => a.x * b.x + a.y * b.y + a.z * b.z;

    public static Vec3 Cross(Vec3 a, Vec3 b) => new(
        a.y * b.z - a.z * b.y,
        a.z * b.x - a.x * b.z,
        a.x * b.y - a.y * b.x);

    public static float LengthSq(Vec3 v) => v.x * v.x + v.y * v.y + v.z * v.z;

    public static float Length(Vec3 v) => MathF.Sqrt(LengthSq(v));

    public static bool IsFinite(Vec3 v) => float.IsFinite(v.x) && float.IsFinite(v.y) && float.IsFinite(v.z);

    /// <summary>Normalizes <paramref name="v"/>, returning <paramref name="fallback"/> when degenerate.</summary>
    public static Vec3 NormalizeOr(Vec3 v, Vec3 fallback) {
        float len = Length(v);
        if (len <= Epsilon || !float.IsFinite(len)) {
            return fallback;
        }

        return new Vec3(v.x / len, v.y / len, v.z / len);
    }

    /// <summary>Horizontal right of a forward direction: (-f.z, 0, f.x). Degenerate input returns +X.</summary>
    public static Vec3 Right(Vec3 forward) {
        Vec3 r = new(-forward.z, 0f, forward.x);
        float len = Length(r);
        if (len <= Epsilon) {
            return new Vec3(1f, 0f, 0f);
        }

        return new Vec3(r.x / len, 0f, r.z / len);
    }

    /// <summary>Up from right × forward (normalized). Degenerate input returns world up.</summary>
    public static Vec3 Up(Vec3 forward, Vec3 right) {
        Vec3 up = Cross(right, forward);
        float len = Length(up);
        if (len <= Epsilon) {
            return new Vec3(0f, 1f, 0f);
        }

        return new Vec3(up.x / len, up.y / len, up.z / len);
    }

    public static Vec3 Lerp(Vec3 a, Vec3 b, float t) => new(
        a.x + (b.x - a.x) * t,
        a.y + (b.y - a.y) * t,
        a.z + (b.z - a.z) * t);

    public static float Clamp(float v, float min, float max) => v < min ? min : (v > max ? max : v);

    /// <summary>Converts a direction to a yaw in degrees using the project's atan2(x, z) convention.</summary>
    public static float YawDegrees(Vec3 direction) =>
        MathF.Atan2(direction.x, direction.z) * (180f / MathF.PI);

    /// <summary>Rotation about +Y (Godot/right-handed convention) in degrees.</summary>
    public static void RotationY(float degrees, out float m00, out float m02, out float m20, out float m22) {
        float r = degrees * (MathF.PI / 180f);
        float c = MathF.Cos(r);
        float s = MathF.Sin(r);
        m00 = c;
        m02 = s;
        m20 = -s;
        m22 = c;
    }

    /// <summary>Rotation about +Z in degrees.</summary>
    public static void RotationZ(float degrees, out float m00, out float m01, out float m10, out float m11) {
        float r = degrees * (MathF.PI / 180f);
        float c = MathF.Cos(r);
        float s = MathF.Sin(r);
        m00 = c;
        m01 = -s;
        m10 = s;
        m11 = c;
    }
}
