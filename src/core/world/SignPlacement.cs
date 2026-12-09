using System;
using BusDriver.Core.fs;

namespace BusDriver.Core.world;

/// <summary>
/// Evaluated frame of a road segment at parameter <c>t</c> (0 = start node, 1 = end node).
/// </summary>
public readonly struct RoadFrame {
    public readonly Vec3 Position;
    public readonly Vec3 Forward;
    public readonly Vec3 Right;
    public readonly Vec3 Up;

    public RoadFrame(Vec3 position, Vec3 forward, Vec3 right, Vec3 up) {
        Position = position;
        Forward = forward;
        Right = right;
        Up = up;
    }
}

/// <summary>
/// Road-linked object placement shared by the map's sign records and the generated road-side
/// (repeated model) objects.
///
/// The world curve of one road segment is a cubic Bezier whose end points are the two MBD nodes and
/// whose control points sit <c>tangent / 3</c> away along the node directions:
/// <code>
/// P0 = startNode.position
/// P1 = endNode.position
/// C1 = P0 + startNode.direction * (road.tangent / 3)
/// C2 = P1 - endNode.direction * (road.tangent / 3)
/// </code>
/// A sign record is placed at <c>curve(t = posCoef)</c> shifted <c>offset</c> metres along the
/// horizontal right axis and <c>height</c> metres up, then rotated around the up axis by
/// <c>rotation</c> degrees.
///
/// This class is engine independent: it only works with <see cref="Vec3"/> and the parsed MBD data,
/// so the same maths is used by the headless probes and by the Godot spawners.
/// </summary>
public static class SignPlacement {
    /// <summary>Horizontal (ground) right axis of a forward direction: <c>cross(forward, up)</c>.</summary>
    public static Vec3 ComputeRight(Vec3 forward) {
        return new Vec3(-forward.z, 0f, forward.x);
    }

    /// <summary>
    /// Yaw (degrees around +Y) that makes a model's local +Z axis point along <paramref name="direction"/>.
    /// </summary>
    public static float YawDegrees(Vec3 direction) {
        return MathF.Atan2(direction.x, direction.z) * (180f / MathF.PI);
    }

    /// <summary>
    /// Evaluates the road curve frame at <paramref name="t"/>.
    /// <paramref name="flattenForward"/> drops the vertical component of the tangent before building
    /// the right axis (the sign record flag bit 0x01000000 clears the tangent's Y component).
    /// </summary>
    public static RoadFrame EvaluateFrame(MbdFile mbd, MbdFile.Road road, float t, bool flattenForward = false) {
        Vec3 p0 = mbd.nodes[road.startIndex].position;
        Vec3 p1 = mbd.nodes[road.endIndex].position;
        Vec3 d0 = mbd.nodes[road.startIndex].direction;
        Vec3 d1 = mbd.nodes[road.endIndex].direction;

        float control = road.tangent / 3f;
        var c1 = new Vec3(p0.x + d0.x * control, p0.y + d0.y * control, p0.z + d0.z * control);
        var c2 = new Vec3(p1.x - d1.x * control, p1.y - d1.y * control, p1.z - d1.z * control);

        t = Math.Clamp(t, 0f, 1f);
        Vec3 position;
        Vec3 forward;
        if (t <= 0f) {
            position = p0;
            forward = d0;
        } else if (t >= 1f) {
            position = p1;
            forward = d1;
        } else {
            position = CubicBezier(p0, p1, c1, c2, t);
            forward = CubicBezierTangent(p0, p1, c1, c2, t);
        }

        if (flattenForward) {
            forward = new Vec3(forward.x, 0f, forward.z);
        }
        forward = NormalizeOr(forward, HorizontalDirection(p0, p1));
        Vec3 right = ComputeRight(forward);
        if (right.x * right.x + right.z * right.z < 1e-8f) {
            right = new Vec3(1f, 0f, 0f);
        } else {
            right = NormalizeOr(right, new Vec3(1f, 0f, 0f));
        }
        return new RoadFrame(position, forward, right, new Vec3(0f, 1f, 0f));
    }

    /// <summary>
    /// World position of a sign record: curve point at <c>posCoef</c>, shifted by the lateral
    /// <c>offset</c> and vertical <c>height</c>.
    /// <paramref name="flattenForward"/> drops the tangent's Y component before building the lateral
    /// axis (the sign record flag bit 0x01000000 keeps the vertical component).
    /// </summary>
    public static RoadFrame ResolveFrame(
        MbdFile mbd,
        MbdFile.Road road,
        float posCoef,
        float offset,
        float height,
        bool flattenForward = false) {
        RoadFrame frame = EvaluateFrame(mbd, road, posCoef, flattenForward);
        var position = new Vec3(
            frame.Position.x + frame.Right.x * offset,
            frame.Position.y + height,
            frame.Position.z + frame.Right.z * offset);
        return new RoadFrame(position, frame.Forward, frame.Right, frame.Up);
    }

    public static RoadFrame ResolveSignFrame(MbdFile mbd, MbdFile.Road road, MbdFile.SignData sign) =>
        ResolveFrame(mbd, road, sign.posCoef, sign.offset, sign.height, FlattenForward(sign.flag));

    public static RoadFrame ResolveSignFrame(MbdFile mbd, MbdFile.Road road, in SignInstance sign) =>
        ResolveFrame(mbd, road, sign.PosCoef, sign.Offset, sign.Height, FlattenForward(sign.Flag));

    /// <summary>
    /// True when the instance's vertical tangent component is dropped. The sign record flag bit
    /// 0x01000000 keeps the road slope (used by flat road decals such as lane arrows).
    /// </summary>
    public static bool FlattenForward(uint flag) => (flag & 0x01000000u) == 0u;

    /// <summary>
    /// Facing direction of a sign instance, i.e. the direction the model's board face (local +Z)
    /// points to. Objects with a positive lateral offset (right of travel) face against the segment
    /// tangent, objects on the left face along it — so every board faces the traffic of its own side.
    /// </summary>
    public static Vec3 FacingForward(MbdFile mbd, MbdFile.Road road, float posCoef, float offset, bool flattenForward = true) {
        Vec3 forward = EvaluateFrame(mbd, road, posCoef, flattenForward).Forward;
        if (offset > 0f) {
            forward = new Vec3(-forward.x, -forward.y, -forward.z);
        }
        return forward;
    }

    /// <summary>
    /// Orientation parts of a sign instance, composed the way the original does:
    /// <c>RotY(BaseYaw) * RotX(Pitch) * RotY(YawOffset)</c>.
    ///
    /// <para>The record's own <c>rotation</c> is applied around the model's local up axis <b>before</b>
    /// the road slope pitch (it is not simply added to the facing yaw). This matters for flat road
    /// decals whose record rotation turns them around by ~180 degrees: the pitch has to follow the
    /// rotated heading, otherwise the decal tilts against the slope and one end sinks into the road.</para>
    /// </summary>
    public readonly struct SignOrientation {
        /// <summary>Pitch around the model's lateral axis in degrees (0 when the road slope is dropped).</summary>
        public readonly float PitchDegrees;

        /// <summary>Yaw that faces the model's board (local +Z) along the unsigned road-side direction.</summary>
        public readonly float BaseYawDegrees;

        /// <summary>Extra yaw around the model's local up axis from the record's <c>rotation</c> field.</summary>
        public readonly float YawOffsetDegrees;

        public SignOrientation(float pitchDegrees, float baseYawDegrees, float yawOffsetDegrees) {
            PitchDegrees = pitchDegrees;
            BaseYawDegrees = baseYawDegrees;
            YawOffsetDegrees = yawOffsetDegrees;
        }
    }

    /// <summary>World-space model basis of a sign instance: matrix columns for local +X, +Y and +Z.</summary>
    public readonly struct SignBasis {
        public readonly Vec3 Right;
        public readonly Vec3 Up;
        public readonly Vec3 Forward;

        public SignBasis(Vec3 right, Vec3 up, Vec3 forward) {
            Right = right;
            Up = up;
            Forward = forward;
        }
    }

    /// <summary>
    /// Yaw of a sign instance in degrees: facing direction yaw plus the record's own rotation.
    /// The model's board face is its local +Z axis.
    /// </summary>
    public static float ResolveSignYaw(MbdFile mbd, MbdFile.Road road, MbdFile.SignData sign) =>
        YawDegrees(FacingForward(mbd, road, sign.posCoef, sign.offset, FlattenForward(sign.flag))) + sign.rotation;

    public static float ResolveSignYaw(MbdFile mbd, MbdFile.Road road, in SignInstance sign) =>
        YawDegrees(FacingForward(mbd, road, sign.PosCoef, sign.Offset, FlattenForward(sign.Flag))) + sign.Rotation;

    /// <summary>
    /// Evaluates the orientation of a sign instance. The pitch only follows the road slope when the
    /// record keeps the tangent's vertical component (flag bit <c>0x01000000</c>).
    /// </summary>
    public static SignOrientation ResolveSignOrientation(
        MbdFile mbd,
        MbdFile.Road road,
        float posCoef,
        float offset,
        uint flag,
        float rotation) {
        bool flatten = FlattenForward(flag);
        RoadFrame frame = EvaluateFrame(mbd, road, posCoef, flatten);
        Vec3 facing = offset > 0f
            ? new Vec3(-frame.Forward.x, -frame.Forward.y, -frame.Forward.z)
            : frame.Forward;
        float pitch = 0f;
        if (!flatten) {
            // The board face is local +Z; its vertical component has to follow the facing direction.
            pitch = MathF.Asin(Math.Clamp(-facing.y, -1f, 1f)) * (180f / MathF.PI);
        }
        return new SignOrientation(pitch, YawDegrees(facing), rotation);
    }

    public static SignOrientation ResolveSignOrientation(MbdFile mbd, MbdFile.Road road, MbdFile.SignData sign) =>
        ResolveSignOrientation(mbd, road, sign.posCoef, sign.offset, sign.flag, sign.rotation);

    public static SignOrientation ResolveSignOrientation(MbdFile mbd, MbdFile.Road road, in SignInstance sign) =>
        ResolveSignOrientation(mbd, road, sign.PosCoef, sign.Offset, sign.Flag, sign.Rotation);

    /// <summary>
    /// Builds the world-space model basis for an orientation. The composition order is
    /// <c>RotY(BaseYaw) * RotX(Pitch) * RotY(YawOffset)</c>; because the local up axis is rotated
    /// first, the model's XZ plane stays coplanar with the road surface for any record rotation.
    /// </summary>
    public static SignBasis ResolveSignBasis(in SignOrientation orientation) {
        const float degreesToRadians = MathF.PI / 180f;
        float cp = MathF.Cos(orientation.PitchDegrees * degreesToRadians);
        float sp = MathF.Sin(orientation.PitchDegrees * degreesToRadians);
        float cb = MathF.Cos(orientation.BaseYawDegrees * degreesToRadians);
        float sb = MathF.Sin(orientation.BaseYawDegrees * degreesToRadians);
        float cr = MathF.Cos(orientation.YawOffsetDegrees * degreesToRadians);
        float sr = MathF.Sin(orientation.YawOffsetDegrees * degreesToRadians);

        Vec3 Rotate(Vec3 local) {
            // Local up-axis rotation from the record.
            var yawed = new Vec3(local.x * cr + local.z * sr, local.y, -local.x * sr + local.z * cr);
            // Slope pitch around the lateral axis.
            var pitched = new Vec3(yawed.x, yawed.y * cp - yawed.z * sp, yawed.y * sp + yawed.z * cp);
            // Base yaw that faces the model along the road side.
            return new Vec3(pitched.x * cb + pitched.z * sb, pitched.y, -pitched.x * sb + pitched.z * cb);
        }

        return new SignBasis(Rotate(new Vec3(1f, 0f, 0f)), Rotate(new Vec3(0f, 1f, 0f)), Rotate(new Vec3(0f, 0f, 1f)));
    }

    static Vec3 CubicBezier(Vec3 p0, Vec3 p1, Vec3 c1, Vec3 c2, float t) {
        float u = 1f - t;
        return new Vec3(
            u * u * u * p0.x + 3f * t * u * u * c1.x + 3f * t * t * u * c2.x + t * t * t * p1.x,
            u * u * u * p0.y + 3f * t * u * u * c1.y + 3f * t * t * u * c2.y + t * t * t * p1.y,
            u * u * u * p0.z + 3f * t * u * u * c1.z + 3f * t * t * u * c2.z + t * t * t * p1.z);
    }

    static Vec3 CubicBezierTangent(Vec3 p0, Vec3 p1, Vec3 c1, Vec3 c2, float t) {
        float u = 1f - t;
        return new Vec3(
            -3f * u * u * p0.x + 3f * (u * u - 2f * t * u) * c1.x + 3f * (2f * t * u - t * t) * c2.x + 3f * t * t * p1.x,
            -3f * u * u * p0.y + 3f * (u * u - 2f * t * u) * c1.y + 3f * (2f * t * u - t * t) * c2.y + 3f * t * t * p1.y,
            -3f * u * u * p0.z + 3f * (u * u - 2f * t * u) * c1.z + 3f * (2f * t * u - t * t) * c2.z + 3f * t * t * p1.z);
    }

    static Vec3 HorizontalDirection(Vec3 a, Vec3 b) {
        var flat = new Vec3(b.x - a.x, 0f, b.z - a.z);
        return NormalizeOr(flat, new Vec3(0f, 0f, 1f));
    }

    static Vec3 NormalizeOr(Vec3 value, Vec3 fallback) {
        float lengthSquared = value.x * value.x + value.y * value.y + value.z * value.z;
        if (lengthSquared < 1e-12f) {
            return fallback;
        }
        float inverse = 1f / MathF.Sqrt(lengthSquared);
        return new Vec3(value.x * inverse, value.y * inverse, value.z * inverse);
    }
}
