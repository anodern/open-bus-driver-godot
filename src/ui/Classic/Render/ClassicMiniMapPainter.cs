using System;
using System.Collections.Generic;
using BusDriver.Core.Game;
using BusDriver.Core.Ui.Classic;
using BusDriver.Game;
using BusDriver.UI.Map;
using BusDriver.Vehicle;
using Godot;

namespace BusDriver.UI.Classic {
    /// <summary>
    /// Draws the original HUD's live navigation map (<c>ui_map_overlay</c>) inside the authored
    /// 204×204 <c>map</c> group. The original data keeps the surrounding frame, light grid and
    /// "distance to next stop" labels; this painter only supplies the dynamic layer:
    ///
    /// <list type="bullet">
    /// <item>every road centreline inside the current map view, in the original's beaded yellow;</item>
    /// <item>the next stop highlight and the remaining stop dots;</item>
    /// <item>the green vehicle arrow, pointing along the bus's +Z forward axis.</item>
    /// </list>
    ///
    /// <para>Coordinates are classic-canvas pixels (1024×768), south-up like the original map texture
    /// and the mission-selection map (world +Z down, +X right), matching
    /// <see cref="RouteMapProjection"/>.</para>
    /// <see cref="RouteMapProjection"/>: world +X → screen right, world +Z → screen up. The view is
    /// bus-centred and scrolls with the vehicle; the map does not rotate, matching the original
    /// navigator.</para>
    /// </summary>
    public sealed class ClassicMiniMapPainter {
        /// <summary>Default width of the world area covered by the 192 px minimap interior.</summary>
        public const float DefaultViewWidthMeters = 960f;

        /// <summary>Wider view used above 40 km/h (the original zooms out one step).</summary>
        public const float HighSpeedViewWidthMeters = 1056f;

        /// <summary>Speed threshold for the original one-step map zoom.</summary>
        public const float HighSpeedZoomThresholdKmh = 40f;

        // The original map radius is 480 m at its normal zoom (192 px interior → 960 m view
        // width); it eases to 528 m (1056 m view) above 40 km/h at 60 zoom units per second.
        const float NormalZoomUnits = 1000f;
        const float HighSpeedZoomUnits = 1100f;
        const float ZoomUnitsPerSecond = 60f;
        const float ViewWidthPerZoomUnit = 0.96f;

        // Original HUD colours sampled from the minimap capture.
        static readonly Color RouteEdge = new("3b2f05");
        static readonly Color RouteYellow = new("f2e21b");
        static readonly Color StopFill = new("eef3f8");
        static readonly Color StopEdge = new("101418");
        static readonly Color NextStop = new("ffd24a");
        static readonly Color BusGreen = new("22b14c");
        static readonly Color BusGreenDark = new("06260f");
        static readonly Color PrefabFill = new("f2e21b");
        static readonly Color PrefabEdge = new("f2e21b");

        public RouteDriveController? Controller { get; set; }
        public RoadMapData? Roads { get; set; }

        /// <summary>World width (metres) covered by the minimap; larger values zoom out.</summary>
        public float ViewWidthMeters { get; set; } = DefaultViewWidthMeters;

        float _zoomUnits = NormalZoomUnits;

        /// <summary>
        /// Advances the original map zoom. Normal driving keeps a 960 m view; above 40 km/h the
        /// original eases out to 1056 m at 60 zoom units per second.
        /// </summary>
        public void UpdateView(double delta, float speedMs) {
            float target = speedMs * 3.6f > HighSpeedZoomThresholdKmh ? HighSpeedZoomUnits : NormalZoomUnits;
            float step = Mathf.Max(0f, (float)delta) * ZoomUnitsPerSecond;
            if (_zoomUnits < target) {
                _zoomUnits = Mathf.Min(target, _zoomUnits + step);
            } else if (_zoomUnits > target) {
                _zoomUnits = Mathf.Max(target, _zoomUnits - step);
            }

            ViewWidthMeters = _zoomUnits * ViewWidthPerZoomUnit;
        }

        /// <summary>How strongly the view follows the next stop instead of the bus (0 = original bus-centred).</summary>
        public float NextStopBias { get; set; }

        // Diagnostics used by previews/self-tests (no gameplay effect).
        public int RouteLineSegments { get; private set; }
        public int StopMarkersDrawn { get; private set; }
        public Vector2? LastBusMarker { get; private set; }
        public Rect2 LastMapRect { get; private set; }
        public float LastScale { get; private set; }

        public bool HasRoute => Controller?.Route is { Stops.Length: > 0 };

        public void Draw(CanvasItem canvas, ClassicDrawRect rect) {
            LastMapRect = new Rect2(rect.Left, rect.Top, rect.Width, rect.Height);
            RouteLineSegments = 0;
            StopMarkersDrawn = 0;
            LastBusMarker = null;
            LastScale = 0f;

            if (canvas == null || rect.Width <= 1f || rect.Height <= 1f || !HasRoute) {
                return;
            }

            RouteDefinition route = Controller!.Route;
            VehicleController? vehicle = Controller.Vehicle;
            Vector2 busXZ;
            if (vehicle != null) {
                busXZ = new Vector2(vehicle.GlobalPosition.X, vehicle.GlobalPosition.Z);
            } else {
                RouteStopDefinition first = route.Stops[0];
                busXZ = new Vector2(first.Position.x, first.Position.z);
            }

            int nextIndex = ResolveNextStopIndex(route);
            Vector2 nextXZ = nextIndex >= 0
                ? new Vector2(route.Stops[nextIndex].Position.x, route.Stops[nextIndex].Position.z)
                : busXZ;
            Vector2 center = busXZ;
            if (nextIndex >= 0 && NextStopBias > 0f) {
                Vector2 delta = nextXZ - busXZ;
                if (delta.LengthSquared() > 1f) {
                    center += delta * NextStopBias;
                }
            }

            float scale = rect.Width / Mathf.Max(1f, ViewWidthMeters);
            LastScale = scale;
            var map = new MapProjection(LastMapRect, center, scale);

            var stops = new Vector2[route.Stops.Length];
            for (int i = 0; i < route.Stops.Length; i++) {
                stops[i] = new Vector2(route.Stops[i].Position.x, route.Stops[i].Position.z);
            }

            Rect2 clip = new(rect.Left + 1f, rect.Top + 1f, Mathf.Max(1f, rect.Width - 2f),
                Mathf.Max(1f, rect.Height - 2f));
            bool drewRoads = DrawRoads(canvas, map, clip);

            // Road and prefab surfaces overlap at junctions; paint the prefab patch last so the
            // yellow road ends are covered instead of leaving a thin dark gap.
            DrawPrefabs(canvas, map, clip);

            // Fallback for maps without an extracted road network: draw the authored stop line.
            if (!drewRoads) {
                for (int i = 0; i < stops.Length - 1; i++) {
                    DrawBeadedSegment(canvas, map.Project(stops[i]), map.Project(stops[i + 1]), clip);
                }
            }

            DrawStops(canvas, map, clip, route, nextIndex);

            if (vehicle != null) {
                Vector3 forward = vehicle.GlobalTransform.Basis.Z;
                var screenForward = new Vector2(forward.X, forward.Z);
                if (screenForward.LengthSquared() < 1e-6f) {
                    screenForward = new Vector2(0f, 1f);
                }

                LastBusMarker = map.Project(busXZ);
                DrawVehicle(canvas, LastBusMarker.Value, screenForward.Normalized());
            }
        }

        int ResolveNextStopIndex(RouteDefinition route) {
            int next = Controller?.Session?.NextStopIndex ?? 0;
            if (next < 0 || next >= route.Stops.Length) {
                next = 0;
            }

            return route.Stops.Length == 0 ? -1 : next;
        }

        void DrawPrefabs(CanvasItem canvas, MapProjection map, Rect2 clip) {
            RoadMapData? roads = Roads;
            if (roads == null || roads.Prefabs.Count == 0) {
                return;
            }

            foreach (RoadPrefab prefab in roads.Prefabs) {
                if (prefab.Points.Length < 3) {
                    continue;
                }

                var points = new Vector2[prefab.Points.Length];
                for (int i = 0; i < prefab.Points.Length; i++) {
                    points[i] = map.Project(prefab.Points[i]);
                }

                List<Vector2> clipped = ClipPolygon(clip, points);
                if (clipped.Count < 3) {
                    continue;
                }

                // Prefab polygons are often small concave junction patches. Fill every triangulated
                // piece so the yellow road network has no hole at the junction, then keep a thin
                // dark edge for readability.
                int[] triangles = Geometry2D.TriangulatePolygon(clipped.ToArray());
                if (triangles.Length >= 3) {
                    for (int i = 0; i + 2 < triangles.Length; i += 3) {
                        canvas.DrawColoredPolygon(new[] {
                            clipped[triangles[i]],
                            clipped[triangles[i + 1]],
                            clipped[triangles[i + 2]],
                        }, PrefabFill);
                    }
                } else {
                    canvas.DrawColoredPolygon(clipped.ToArray(), PrefabFill);
                }

                Vector2[] outline = new Vector2[clipped.Count + 1];
                clipped.CopyTo(outline);
                outline[^1] = clipped[0];
                canvas.DrawPolyline(outline, PrefabEdge, 1.2f, true);
            }
        }

        bool DrawRoads(CanvasItem canvas, MapProjection map, Rect2 clip) {
            RoadMapData? roads = Roads;
            if (roads == null || roads.RoadCount == 0) {
                return false;
            }

            bool any = false;
            foreach (RoadPolyline road in roads.Roads) {
                if (road.Points.Length < 2) {
                    continue;
                }

                // Terrain-only road items have no paved surface; the original navigator keeps
                // them off the map instead of drawing a phantom street.
                if (!road.HasPavement || !road.ShowInUiMap) {
                    continue;
                }

                any = true;
                Vector2? previous = null;
                for (int i = 0; i < road.Points.Length; i++) {
                    Vector2 point = map.Project(road.Points[i]);
                    if (previous is Vector2 from) {
                        DrawBeadedSegment(canvas, from, point, clip);
                    }

                    previous = point;
                }
            }

            return any;
        }

        static List<Vector2> ClipPolygon(Rect2 rect, IReadOnlyList<Vector2> points) {
            var output = new List<Vector2>(points);
            output = ClipPolygonEdge(output, rect.Position.X, true, true);
            output = ClipPolygonEdge(output, rect.End.X, true, false);
            output = ClipPolygonEdge(output, rect.Position.Y, false, true);
            output = ClipPolygonEdge(output, rect.End.Y, false, false);
            return output;
        }

        static List<Vector2> ClipPolygonEdge(List<Vector2> input, float edge, bool horizontal,
            bool keepGreater) {
            var output = new List<Vector2>(input.Count);
            for (int i = 0; i < input.Count; i++) {
                Vector2 current = input[i];
                Vector2 previous = input[(i + input.Count - 1) % input.Count];
                float currentValue = horizontal ? current.X : current.Y;
                float previousValue = horizontal ? previous.X : previous.Y;
                bool currentInside = keepGreater ? currentValue >= edge : currentValue <= edge;
                bool previousInside = keepGreater ? previousValue >= edge : previousValue <= edge;
                if (currentInside != previousInside) {
                    float denominator = currentValue - previousValue;
                    if (Mathf.Abs(denominator) > 0.000001f) {
                        float t = (edge - previousValue) / denominator;
                        output.Add(previous + (current - previous) * t);
                    }
                }

                if (currentInside) {
                    output.Add(current);
                }
            }

            return output;
        }

        void DrawStops(CanvasItem canvas, MapProjection map, Rect2 clip, RouteDefinition route, int nextIndex) {
            if (route.Stops.Length > 80) {
                return; // keep the minimap readable on pathological data
            }

            for (int i = 0; i < route.Stops.Length; i++) {
                Vector2 marker = map.Project(new Vector2(route.Stops[i].Position.x, route.Stops[i].Position.z));
                if (!clip.Grow(-3f).HasPoint(marker)) {
                    continue;
                }

                bool isNext = i == nextIndex;
                float radius = isNext ? 4.2f : 2.8f;
                canvas.DrawCircle(marker, radius + 1.3f, StopEdge, true, -1f, true);
                canvas.DrawCircle(marker, radius, isNext ? NextStop : StopFill, true, -1f, true);
                StopMarkersDrawn++;
            }
        }

        void DrawVehicle(CanvasItem canvas, Vector2 center, Vector2 forward) {
            Vector2 tip = center + forward * 8.5f;
            Vector2 back = center - forward * 6.5f;
            Vector2 side = new Vector2(-forward.Y, forward.X) * 5.2f;
            Vector2[] arrow = [tip, back + side, back - side];
            canvas.DrawColoredPolygon(arrow, BusGreen);
            canvas.DrawPolyline([tip, back + side, back - side, tip], BusGreenDark, 1.3f, true);

            // A small darker centre notch keeps the arrow readable over the yellow route.
            canvas.DrawLine(center - forward * 1.5f, center + forward * 3.5f, BusGreenDark, 1f, true);
        }

        void DrawBeadedSegment(CanvasItem canvas, Vector2 a, Vector2 b, Rect2 clip) {
            if (!ClipSegment(clip, ref a, ref b)) {
                return;
            }

            RouteLineSegments++;
            canvas.DrawLine(a, b, RouteEdge, 6.2f, true);
            canvas.DrawLine(a, b, RouteYellow, 4.2f, true);

            // The original route is a chain of yellow beads separated by dark gaps.
            float length = a.DistanceTo(b);
            if (length < 1f) {
                return;
            }

            Vector2 direction = (b - a) / length;
            const float Spacing = 5.2f;
            for (float offset = Spacing * 0.5f; offset < length; offset += Spacing) {
                canvas.DrawCircle(a + direction * offset, 1.35f, RouteEdge, true, -1f, true);
            }
        }

        /// <summary>Liang–Barsky segment clip against the map interior.</summary>
        static bool ClipSegment(Rect2 rect, ref Vector2 a, ref Vector2 b) {
            float t0 = 0f, t1 = 1f;
            float dx = b.X - a.X;
            float dy = b.Y - a.Y;
            if (!ClipTest(-dx, a.X - rect.Position.X, ref t0, ref t1) ||
                !ClipTest(dx, rect.End.X - a.X, ref t0, ref t1) ||
                !ClipTest(-dy, a.Y - rect.Position.Y, ref t0, ref t1) ||
                !ClipTest(dy, rect.End.Y - a.Y, ref t0, ref t1)) {
                return false;
            }

            Vector2 start = a;
            a = start + new Vector2(dx, dy) * t0;
            b = start + new Vector2(dx, dy) * t1;
            return true;
        }

        static bool ClipTest(float p, float q, ref float t0, ref float t1) {
            if (Mathf.Abs(p) < 0.000001f) {
                return q >= 0f;
            }

            float r = q / p;
            if (p < 0f) {
                if (r > t1) {
                    return false;
                }

                if (r > t0) {
                    t0 = r;
                }
            } else {
                if (r < t0) {
                    return false;
                }

                if (r < t1) {
                    t1 = r;
                }
            }

            return true;
        }

        readonly struct MapProjection {
            readonly Rect2 _rect;
            readonly Vector2 _center;
            readonly float _scale;

            public MapProjection(Rect2 rect, Vector2 center, float scale) {
                _rect = rect;
                _center = center;
                _scale = scale;
            }

            public Vector2 Project(Vector2 worldXZ) => new(
                _rect.Position.X + _rect.Size.X * 0.5f + (worldXZ.X - _center.X) * _scale,
                _rect.Position.Y + _rect.Size.Y * 0.5f + (worldXZ.Y - _center.Y) * _scale);
        }
    }
}


