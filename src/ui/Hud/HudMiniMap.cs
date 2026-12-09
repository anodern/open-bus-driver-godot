using System;
using System.Globalization;
using BusDriver.Core.Game;
using BusDriver.Game;
using BusDriver.UI.Map;
using BusDriver.Vehicle;
using Godot;

namespace BusDriver.UI.Hud;

/// <summary>
/// Small south-up route map used inside the corner route advisor. It draws the route polyline,
/// stop dots, the next-stop ring and the player arrow. Road geometry from the MBD map is layered in
/// by <see cref="RoadMapLayer"/> when a map is assigned; without one it falls back to the stop line.
/// </summary>
public partial class HudMiniMap : Control {
    readonly UiMetrics _metrics;
    RouteDriveController? _controller;
    RoadMapData? _roads;
    double _redrawTimer;

    public HudMiniMap(UiMetrics metrics) {
        _metrics = metrics;
        MouseFilter = MouseFilterEnum.Ignore;
        ClipContents = true;
    }

    public void SetRoadMap(RoadMapData? roads) {
        _roads = roads;
        QueueRedraw();
    }

    public void SetController(RouteDriveController? controller) {
        _controller = controller;
        QueueRedraw();
    }

    public override void _Process(double delta) {
        if (_controller == null || !Visible) {
            return;
        }
        _redrawTimer += delta;
        if (_redrawTimer < 0.1) {
            return;
        }
        _redrawTimer = 0;
        QueueRedraw();
    }

    public override void _Draw() {
        float s = Mathf.Max(0.1f, Size.X / 276f);
        var rect = new Rect2(0, 0, Size.X, Size.Y);
        DrawRect(rect, new Color("07090c"));
        DrawRect(rect, new Color("1e2329"), false, Mathf.Max(1, s));

        for (float gx = 0; gx < Size.X; gx += 40 * s) {
            DrawLine(new Vector2(gx, 0), new Vector2(gx, Size.Y), new Color("0d1115"), 1);
        }
        for (float gy = 0; gy < Size.Y; gy += 40 * s) {
            DrawLine(new Vector2(0, gy), new Vector2(Size.X, gy), new Color("0d1115"), 1);
        }

        RouteDriveController? controller = _controller;
        if (controller?.Route == null) {
            DrawTextCentered("NO ROUTE", new Vector2(Size.X * 0.5f, Size.Y * 0.5f), 9, new Color("687078"));
            return;
        }

        RouteDefinition route = controller.Route;
        var mapRect = new Rect2(8 * s, 8 * s, Size.X - 16 * s, Size.Y - 16 * s);
        RouteMapProjection projection = RouteMapProjection.FromRoute(route, mapRect, 10 * s);
        Vector2[] points = new Vector2[route.Stops.Length];
        for (int i = 0; i < route.Stops.Length; i++) {
            points[i] = projection.Project(route.Stops[i].Position);
        }

        DrawCityAreas(projection, mapRect, s);
        bool roadRouteDrawn = DrawRoads(projection, route, s);
        if (!roadRouteDrawn) {
            for (int i = 0; i < points.Length - 1; i++) {
                DrawLine(points[i], points[i + 1], new Color(0, 0, 0, 0.45f), Mathf.Max(3, 8 * s), true);
                DrawLine(points[i], points[i + 1], new Color("e7c15c"), Mathf.Max(2, 3.2f * s), true);
            }
        }

        int next = controller.Session?.NextStopIndex ?? -1;
        if (controller.Session?.Phase == RouteSessionPhase.Finished) {
            next = -1;
        }
        for (int i = 0; i < points.Length; i++) {
            bool isNext = i == next;
            if (isNext) {
                DrawCircle(points[i], 7 * s, new Color(0.91f, 0.76f, 0.36f, 0.25f));
                DrawCircle(points[i], 5.4f * s, new Color("e7c15c"));
            }
            DrawCircle(points[i], 3.4f * s, new Color("eef3f8"));
            DrawArc(points[i], 3.4f * s, 0, Mathf.Tau, 16, new Color("080a0d"), 1.2f * s, true);
        }

        VehicleController? vehicle = controller.Vehicle;
        if (vehicle != null) {
            Vector2 marker = projection.Project(vehicle.GlobalPosition);
            Vector3 forward = vehicle.GlobalTransform.Basis.Z;
            var dir = new Vector2(forward.X, forward.Z);
            if (dir.LengthSquared() > 0.0001f) {
                dir = dir.Normalized();
            } else {
                dir = new Vector2(0, 1);
            }
            Vector2 tip = marker + dir * 10 * s;
            Vector2 back = marker - dir * 6 * s;
            Vector2 side = new Vector2(-dir.Y, dir.X) * 5 * s;
            DrawColoredPolygon(new[] { tip, back + side, back - side }, new Color("f0f4f8"));
            DrawPolyline(new[] { tip, back + side, back - side, tip }, new Color("080a0d"), 1.2f * s, true);
        }

        DrawTextCentered("S", new Vector2(14 * s, 14 * s), 8, new Color("8f979f"));
        DrawText($"M {UiL10n.Tr("ui_hud_map_short", "map")}", new Vector2(9 * s, Size.Y - 8 * s),
            8, new Color("687078"));
    }

    void DrawCityAreas(RouteMapProjection projection, Rect2 mapRect, float s) {
        RoadMapData? roads = _roads;
        if (roads == null || roads.CityCount == 0) {
            return;
        }
        Rect2 clip = mapRect.Grow(-1f * s);
        foreach (RoadMapCity city in roads.Cities) {
            Vector2 a = projection.Project(new Vector3(city.WorldBounds.Position.X, 0,
                city.WorldBounds.Position.Y));
            Vector2 b = projection.Project(new Vector3(city.WorldBounds.End.X, 0,
                city.WorldBounds.End.Y));
            var screen = new Rect2(
                Mathf.Min(a.X, b.X),
                Mathf.Min(a.Y, b.Y),
                Mathf.Abs(b.X - a.X),
                Mathf.Abs(b.Y - a.Y));
            Rect2 visible = screen.Intersection(clip);
            if (visible.Size.X <= 0f || visible.Size.Y <= 0f) {
                continue;
            }
            DrawRect(visible, new Color("10151a"));
            DrawRect(visible, new Color("1d242b"), false, Mathf.Max(1f, s));
        }
    }

    bool DrawRoads(RouteMapProjection projection, RouteDefinition route, float s) {
        RoadMapData? roads = _roads;
        if (roads == null || roads.RoadCount == 0) {
            return false;
        }

        foreach (RoadPrefab prefab in roads.Prefabs) {
            if (prefab.Points.Length < 3) {
                continue;
            }
            var pts = new Vector2[prefab.Points.Length];
            for (int i = 0; i < prefab.Points.Length; i++) {
                pts[i] = projection.Project(new Vector3(prefab.Points[i].X, 0, prefab.Points[i].Y));
            }
            DrawColoredPolygon(pts, new Color("2b3239"));
        }

        var routeStops = new Vector2[route.Stops.Length];
        for (int i = 0; i < route.Stops.Length; i++) {
            routeStops[i] = new Vector2(route.Stops[i].Position.x, route.Stops[i].Position.z);
        }

        bool anyOnRoute = false;
        bool skippedOnRoute = false;
        foreach (RoadPolyline road in roads.Roads) {
            if (road.Points.Length < 2) {
                continue;
            }
            bool onRoute = DistanceToRoute(road.Points, routeStops) < 22f;
            if (road.EndsInsideCity) {
                // City-area roads are represented by the filled city polygon on the original map
                // screen. The corner minimap also hides them, but remembers whether the active leg
                // went through one so the fallback route line can keep the route continuous.
                skippedOnRoute |= onRoute;
                continue;
            }
            var pts = new Vector2[road.Points.Length];
            for (int i = 0; i < road.Points.Length; i++) {
                pts[i] = projection.Project(new Vector3(road.Points[i].X, 0, road.Points[i].Y));
            }
            float width = Mathf.Max(1.5f, road.WidthMeters * projection.Scale * 0.55f);
            if (onRoute) {
                anyOnRoute = true;
                DrawPolyline(pts, new Color("12161a"), width + 2.5f * s, true);
                DrawPolyline(pts, new Color("e7c15c"), width, true);
            } else {
                DrawPolyline(pts, new Color("20262c"), width + 1.4f * s, true);
                DrawPolyline(pts, new Color("4e5863"), width, true);
            }
        }
        return anyOnRoute && !skippedOnRoute;
    }

    static float DistanceToRoute(Vector2[] road, Vector2[] stops) {
        float best = float.PositiveInfinity;
        for (int i = 0; i < road.Length; i++) {
            for (int j = 0; j < stops.Length - 1; j++) {
                best = Mathf.Min(best, DistancePointSegment(road[i], stops[j], stops[j + 1]));
            }
        }
        return best;
    }

    static float DistancePointSegment(Vector2 point, Vector2 a, Vector2 b) {
        Vector2 ab = b - a;
        float lengthSquared = ab.LengthSquared();
        if (lengthSquared < 0.0001f) {
            return point.DistanceTo(a);
        }
        float t = Mathf.Clamp((point - a).Dot(ab) / lengthSquared, 0f, 1f);
        return point.DistanceTo(a + ab * t);
    }

    void DrawTextCentered(string text, Vector2 center, int size, Color color) {
        Font font = GetThemeDefaultFont() ?? ThemeDB.FallbackFont;
        int px = Mathf.Max(7, _metrics.Px(size));
        Vector2 measured = font.GetStringSize(text, HorizontalAlignment.Left, -1, px);
        DrawString(font, center + new Vector2(-measured.X * 0.5f, measured.Y * 0.35f), text,
            HorizontalAlignment.Left, -1, px, color);
    }

    void DrawText(string text, Vector2 baselineLeft, int size, Color color) {
        Font font = GetThemeDefaultFont() ?? ThemeDB.FallbackFont;
        DrawString(font, baselineLeft, text, HorizontalAlignment.Left, -1,
            Mathf.Max(7, _metrics.Px(size)), color);
    }
}
