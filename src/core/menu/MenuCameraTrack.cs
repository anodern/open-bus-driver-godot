using System;
using BusDriver.Core.Game;

namespace BusDriver.Core.menu;

/// <summary>Camera pose in engine coordinates: position plus an (x, y, z, w) rotation.</summary>
public readonly struct MenuCameraPose {
    public readonly Vec3 Position;
    public readonly Vec4 Rotation;

    public MenuCameraPose(Vec3 position, Vec4 rotation) {
        Position = position;
        Rotation = rotation;
    }
}

/// <summary>
/// Authored camera move: from <c>CameraStart</c> to <c>CameraEnd</c> over
/// <c>[CameraStartSeconds, CameraEndSeconds]</c>, eased with <c>3u² − 2u³</c> (smoothstep).
/// Position is linearly interpolated; rotation is slerped along the shortest arc.
///
/// <para>Outside the window the pose clamps to the start (before) or end (after) placement. When the
/// window has zero length the original never reports progress, so a scene with
/// <c>start = end</c> keeps the start pose until the clock passes the window and then shows the end
/// pose; <see cref="Progress"/> reproduces that quirk.</para>
/// </summary>
public static class MenuCameraTrack {
    /// <summary>
    /// Normalized progress for the authored window. Mirrors the original range test:
    /// <c>seconds &lt; start → 0</c>, <c>seconds &gt; end → 1</c>, zero-length window → 0.
    /// </summary>
    public static float Progress(float seconds, float startSeconds, float endSeconds) {
        if (!float.IsFinite(seconds)) {
            return 0f;
        }
        if (startSeconds > seconds) {
            return 0f;
        }
        if (endSeconds < seconds) {
            return 1f;
        }
        if (endSeconds == startSeconds) {
            return 0f;
        }
        return Math.Clamp((seconds - startSeconds) / (endSeconds - startSeconds), 0f, 1f);
    }

    /// <summary>Smoothstep easing used by the menu camera.</summary>
    public static float Smoothstep(float u) {
        u = Math.Clamp(u, 0f, 1f);
        return u * u * (3f - 2f * u);
    }

    /// <summary>Camera pose for a scene at <paramref name="seconds"/> after the scene started.</summary>
    public static MenuCameraPose Evaluate(MenuSceneDefinition scene, float seconds) {
        ArgumentNullException.ThrowIfNull(scene);
        return Evaluate(scene.CameraStart, scene.CameraEnd, seconds, scene.CameraStartSeconds, scene.CameraEndSeconds);
    }

    /// <summary>Camera pose for an explicit authored move.</summary>
    public static MenuCameraPose Evaluate(SiiPlacement start, SiiPlacement end, float seconds,
        float startSeconds, float endSeconds) {
        float u = Progress(seconds, startSeconds, endSeconds);
        return Evaluate(start, end, u);
    }

    /// <summary>Interpolates between the two placements with progress <paramref name="u"/> in [0, 1].</summary>
    public static MenuCameraPose Evaluate(SiiPlacement start, SiiPlacement end, float u) {
        float s = Smoothstep(u);
        Vec3 position = Lerp(start.Position, end.Position, s);
        Vec4 rotation = Slerp(ToXyzw(start.Rotation), ToXyzw(end.Rotation), s);
        return new MenuCameraPose(position, rotation);
    }

    /// <summary>Normalizes an (x, y, z, w) quaternion; returns identity when degenerate.</summary>
    public static Vec4 Normalize(Vec4 q) {
        float lengthSquared = q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w;
        if (!(lengthSquared > 1e-12f)) {
            return new Vec4(0f, 0f, 0f, 1f);
        }
        float inverse = 1f / MathF.Sqrt(lengthSquared);
        return new Vec4(q.x * inverse, q.y * inverse, q.z * inverse, q.w * inverse);
    }

    /// <summary>
    /// Shortest-arc spherical interpolation of two (x, y, z, w) quaternions; falls back to a
    /// normalized linear blend for nearly identical orientations.
    /// </summary>
    public static Vec4 Slerp(Vec4 from, Vec4 to, float t) {
        Vec4 a = Normalize(from);
        Vec4 b = Normalize(to);
        float dot = a.x * b.x + a.y * b.y + a.z * b.z + a.w * b.w;
        if (dot < 0f) {
            dot = -dot;
            b = new Vec4(-b.x, -b.y, -b.z, -b.w);
        }

        if (dot > 0.9995f) {
            return Normalize(new Vec4(
                a.x + (b.x - a.x) * t,
                a.y + (b.y - a.y) * t,
                a.z + (b.z - a.z) * t,
                a.w + (b.w - a.w) * t));
        }

        float theta = MathF.Acos(Math.Clamp(dot, -1f, 1f));
        float sinTheta = MathF.Sin(theta);
        float weightFrom = MathF.Sin((1f - t) * theta) / sinTheta;
        float weightTo = MathF.Sin(t * theta) / sinTheta;
        return new Vec4(
            a.x * weightFrom + b.x * weightTo,
            a.y * weightFrom + b.y * weightTo,
            a.z * weightFrom + b.z * weightTo,
            a.w * weightFrom + b.w * weightTo);
    }

    public static Vec3 Lerp(Vec3 from, Vec3 to, float t) {
        return new Vec3(
            from.x + (to.x - from.x) * t,
            from.y + (to.y - from.y) * t,
            from.z + (to.z - from.z) * t);
    }

    /// <summary>
    /// The SII placement stores the quaternion as (x, y, z, w) already, so this is only a named
    /// accessor to make the math above readable.
    /// </summary>
    static Vec4 ToXyzw(Vec4 rotation) => rotation;
}
