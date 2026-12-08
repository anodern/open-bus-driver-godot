using System;
using System.Collections.Generic;
using BusDriver.Core;
using BusDriver.Core.Game;
using Godot;

namespace BusDriver.UI.Map;

/// <summary>
/// South-up, equal-aspect 2D projection of a route's stop positions into a screen rectangle
/// (docs/ui-development-plan.md §5 M3: <c>UiMapOverlay</c> uses the <see cref="RouteDefinition"/>
/// geometry for a 2D <c>Control._Draw</c> map).
///
/// <para><b>Axes.</b> Only world X/Z is used (the route stops are authored on the ground plane; Y is
/// vertical and deliberately ignored). The projection is <b>south-up</b>: world <c>+Z</c> maps to
/// <b>screen down</b> (<c>+Y</c>) and world <c>+X</c> maps to <b>screen right</b> (<c>+X</c>). This
/// matches the original <c>mission/map.mat</c> artwork, which is authored south-up (its airport lies
/// at the bottom of the image while the airport stops have the largest world Z); the mission-select
/// map and the in-game minimap therefore share one orientation instead of being mirrored.</para>
///
/// <para><b>Fit.</b> The projected content is uniformly scaled (same metres→pixels factor on both
/// axes, so the map is not distorted) and centred inside <see cref="Area"/> minus
/// <see cref="Padding"/>. Degenerate inputs (all stops at the same point, or a single stop) are
/// handled by clamping each world span to <see cref="MinWorldSpanMeters"/> around the real centre, so
/// the scale stays finite and the content still lands in the middle of the area.</para>
/// </summary>
public sealed class RouteMapProjection {
    /// <summary>Smallest world span (metres) used when a route degenerates to one point (avoids division by zero).</summary>
    public const float MinWorldSpanMeters = 1f;

    /// <summary>Default padding between <see cref="Area"/> and the projected content, in screen pixels.</summary>
    public const float DefaultPadding = 12f;

    readonly List<Vector2> _projectedPoints;

    /// <summary>Creates a projection for the given stop world positions.</summary>
    /// <param name="worldPoints">Stop positions in world space (only <c>x</c>/<c>z</c> are used).</param>
    /// <param name="area">Screen-space rectangle the map is fitted into.</param>
    /// <param name="padding">Screen pixels kept free on every side inside <paramref name="area"/>.</param>
    public RouteMapProjection(IReadOnlyList<Vec3> worldPoints, Rect2 area, float padding = DefaultPadding) {
        ArgumentNullException.ThrowIfNull(worldPoints);

        Area = NormalizeArea(area);
        float maxPadding = Mathf.Min(Area.Size.X, Area.Size.Y) * 0.45f;
        Padding = Mathf.Clamp(padding, 0f, Mathf.Max(0f, maxPadding));

        int count = worldPoints.Count;
        var points = new Vector2[count];

        if (count == 0) {
            WorldBounds = new Rect2(0f, 0f, 0f, 0f);
            Bounds = new Rect2(Area.GetCenter(), Vector2.Zero);
            Scale = 0f;
            _projectedPoints = new List<Vector2>(0);
            ProjectedPoints = _projectedPoints;
            return;
        }

        float minX = float.PositiveInfinity, maxX = float.NegativeInfinity;
        float minZ = float.PositiveInfinity, maxZ = float.NegativeInfinity;
        for (int i = 0; i < count; i++) {
            Vec3 point = worldPoints[i];
            minX = Mathf.Min(minX, point.x);
            maxX = Mathf.Max(maxX, point.x);
            minZ = Mathf.Min(minZ, point.z);
            maxZ = Mathf.Max(maxZ, point.z);
        }

        float centerX = (minX + maxX) * 0.5f;
        float centerZ = (minZ + maxZ) * 0.5f;
        float spanX = Mathf.Max(maxX - minX, MinWorldSpanMeters);
        float spanZ = Mathf.Max(maxZ - minZ, MinWorldSpanMeters);
        WorldBounds = new Rect2(centerX - spanX * 0.5f, centerZ - spanZ * 0.5f, spanX, spanZ);

        float usableWidth = Mathf.Max(1f, Area.Size.X - Padding * 2f);
        float usableHeight = Mathf.Max(1f, Area.Size.Y - Padding * 2f);
        Scale = Mathf.Min(usableWidth / spanX, usableHeight / spanZ);

        var contentSize = new Vector2(spanX * Scale, spanZ * Scale);
        var origin = new Vector2(
            Area.Position.X + (Area.Size.X - contentSize.X) * 0.5f,
            Area.Position.Y + (Area.Size.Y - contentSize.Y) * 0.5f);
        Bounds = new Rect2(origin, contentSize);

        _minWorldX = centerX - spanX * 0.5f;
        _minWorldZ = centerZ - spanZ * 0.5f;

        for (int i = 0; i < count; i++) {
            points[i] = Project(worldPoints[i]);
        }
        _projectedPoints = new List<Vector2>(points);
        ProjectedPoints = _projectedPoints;
    }

    float _minWorldX;
    float _minWorldZ;

    /// <summary>Screen-space rectangle the content was fitted into.</summary>
    public Rect2 Area { get; }

    /// <summary>Padding (screen px) kept free on every side of <see cref="Area"/>.</summary>
    public float Padding { get; }

    /// <summary>Uniform metres → pixels factor used on both axes.</summary>
    public float Scale { get; }

    /// <summary>
    /// Screen-space AABB of the projected content: the stop positions scaled and centred inside
    /// <see cref="Area"/>. It is always inside <see cref="Area"/> and honours <see cref="Padding"/>
    /// (up to floating point rounding) for non-degenerate routes.
    /// </summary>
    public Rect2 Bounds { get; }

    /// <summary>World-space AABB of the stop positions on the ground plane; <c>Position.Y</c> is world Z.</summary>
    public Rect2 WorldBounds { get; }

    /// <summary>Projected stop positions, in the same order as the constructor input.</summary>
    public IReadOnlyList<Vector2> ProjectedPoints { get; }

    /// <summary>True: world +Z points down on screen (south-up) and +X points right.</summary>
    public static bool SouthUp => true;

    /// <summary>Projects a world position (Y ignored) to screen space.</summary>
    public Vector2 Project(Vec3 world) => ProjectXZ(world.x, world.z);

    /// <summary>Projects a ground-plane world position to screen space.</summary>
    public Vector2 Project(Vec2 worldXz) => ProjectXZ(worldXz.x, worldXz.y);

    /// <summary>Projects a Godot world position (Y ignored) to screen space.</summary>
    public Vector2 Project(Vector3 world) => ProjectXZ(world.X, world.Z);

    /// <summary>Projects world X/Z to screen space.</summary>
    public Vector2 ProjectXZ(float worldX, float worldZ) {
        if (Scale <= 0f) {
            return Area.GetCenter();
        }
        return new Vector2(
            Bounds.Position.X + (worldX - _minWorldX) * Scale,
            Bounds.Position.Y + (worldZ - _minWorldZ) * Scale);
    }

    /// <summary>Unprojects a screen point to ground-plane world X/Z.</summary>
    public Vector2 Unproject(Vector2 screen) {
        if (Scale <= 0f) {
            return Vector2.Zero;
        }
        return new Vector2(
            _minWorldX + (screen.X - Bounds.Position.X) / Scale,
            _minWorldZ + (screen.Y - Bounds.Position.Y) / Scale);
    }

    /// <summary>True when <paramref name="screen"/> lies inside <see cref="Bounds"/> (with a small tolerance).</summary>
    public bool ContainsScreenPoint(Vector2 screen, float tolerance = 0.5f) =>
        Bounds.Grow(tolerance).HasPoint(screen);

    /// <summary>
    /// Unit screen direction for a world heading in degrees (<c>atan2(x, z)</c>, 0° = +Z).
    /// South-up: 0° → (0, 1) (down), 90° → (1, 0) (right/+X).
    /// </summary>
    public static Vector2 HeadingToScreenDirection(float headingDegrees) {
        float radians = Mathf.DegToRad(headingDegrees);
        return new Vector2(Mathf.Sin(radians), Mathf.Cos(radians));
    }

    /// <summary>Convenience factory projecting an assembled route's ordered stops.</summary>
    public static RouteMapProjection FromRoute(RouteDefinition route, Rect2 area, float padding = DefaultPadding) {
        ArgumentNullException.ThrowIfNull(route);
        var points = new Vec3[route.Stops.Length];
        for (int i = 0; i < route.Stops.Length; i++) {
            points[i] = route.Stops[i].Position;
        }
        return new RouteMapProjection(points, area, padding);
    }

    static Rect2 NormalizeArea(Rect2 area) {
        float width = Mathf.Max(1f, Mathf.Abs(area.Size.X));
        float height = Mathf.Max(1f, Mathf.Abs(area.Size.Y));
        return new Rect2(area.Position, new Vector2(width, height));
    }
}
