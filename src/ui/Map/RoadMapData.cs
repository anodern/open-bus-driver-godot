using System;
using System.Collections.Generic;
using BusDriver.Core;
using BusDriver.Core.fs;
using BusDriver.Core.Game;
using Godot;

namespace BusDriver.UI.Map;

/// <summary>One sampled road centreline in world XZ, with its paved width and origin flags.</summary>
public sealed class RoadPolyline {
    public Vector2[] Points = Array.Empty<Vector2>();
    public float WidthMeters = 9f;
    public uint Flag;

    /// <summary>Flag word of the start/end map node (city-area membership lives there).</summary>
    public uint StartNodeFlag;
    public uint EndNodeFlag;

    /// <summary>False for terrain-only road items with no road.def surface material.</summary>
    public bool HasPavement = true;

    /// <summary>
    /// Original road dialog's "Show in ui map" (inverted flag: checked clears the bit). When the
    /// box is unchecked the road must not appear on the minimap.
    /// </summary>
    public bool ShowInUiMap = true;

    /// <summary>
    /// True when the road is an auto-derived city-area road: it carries the city-area bit and both
    /// end nodes lie inside a City rectangle. The original map screen draws the city area polygon
    /// instead of these road lines. This is deliberately not the road dialog's user-editable
    /// "City road" property (that one changes the road profile, not map drawing).
    /// </summary>
    public bool EndsInsideCity =>
        (Flag & RoadMapData.CityAreaRoadFlag) != 0
        && (StartNodeFlag & RoadMapData.CityAreaNodeFlag) != 0
        && (EndNodeFlag & RoadMapData.CityAreaNodeFlag) != 0;
}

/// <summary>One City origin projected onto the UI map as an axis-aligned world-XZ rectangle.</summary>
public sealed class RoadMapCity {
    public Rect2 WorldBounds;
}

/// <summary>One prefab connector polygon (parking lot, junction, yard) and its origin flags.</summary>
public sealed class RoadPrefab {
    public Vector2[] Points = Array.Empty<Vector2>();
    public uint Flag;
}

/// <summary>
/// Route-local road extract: samples <see cref="MbdFile.Road"/> centre lines (the same cubic Bezier
/// used by <c>RoadMeshGenerator</c>) and prefab connector polygons around the route. Built once per
/// mission and shared by the corner minimap and the full map overlay.
/// </summary>
public sealed class RoadMapData {
    public const float DefaultMarginMeters = 450f;

    /// <summary>
    /// Auto city-area road bit. The original editor derives it from City rectangles when a map is
    /// saved in place: any road with at least one node inside a city gets it, and the map screen
    /// then omits that road when both end nodes are also city nodes. It is not the authored
    /// "City road" flag (that one selects the wide-sidewalk urban road profile).
    /// </summary>
    public const uint CityAreaRoadFlag = 0x00800000;

    /// <summary>Per-node bit marking a node inside a City rectangle (auto-derived on save).</summary>
    public const uint CityAreaNodeFlag = 0x01000000;

    public IReadOnlyList<RoadPolyline> Roads { get; private init; } = Array.Empty<RoadPolyline>();
    public IReadOnlyList<RoadPrefab> Prefabs { get; private init; } = Array.Empty<RoadPrefab>();
    public IReadOnlyList<RoadMapCity> Cities { get; private init; } = Array.Empty<RoadMapCity>();
    public Rect2 WorldBounds { get; private init; }
    public int RoadCount => Roads.Count;
    public int PrefabCount => Prefabs.Count;
    public int CityCount => Cities.Count;

    /// <summary>Extracts roads/prefabs inside the route stops' bounding box + margin, plus every selected City rectangle.</summary>
    public static RoadMapData? BuildForRoute(MbdFile? map, RouteDefinition? route,
        float margin = DefaultMarginMeters) {
        if (map == null || route == null || route.Stops.Length == 0) {
            return null;
        }
        try {
            RoadDefLoader.EnsureLoaded();
        } catch (Exception) {
            // road.def is optional for the minimap; widths fall back to 9 m.
        }

        float minX = float.PositiveInfinity, maxX = float.NegativeInfinity;
        float minZ = float.PositiveInfinity, maxZ = float.NegativeInfinity;
        foreach (RouteStopDefinition stop in route.Stops) {
            minX = Mathf.Min(minX, stop.Position.x);
            maxX = Mathf.Max(maxX, stop.Position.x);
            minZ = Mathf.Min(minZ, stop.Position.z);
            maxZ = Mathf.Max(maxZ, stop.Position.z);
        }
        minX -= margin;
        maxX += margin;
        minZ -= margin;
        maxZ += margin;

        var roads = new List<RoadPolyline>();
        var prefabs = new List<RoadPrefab>();
        var cities = new List<RoadMapCity>();
        for (uint i = 0; i < map.originCount; i++) {
            switch (map.origins[i]) {
                case MbdFile.City city when city.nodeIndex < map.nodes.Length
                                             && city.cityName is { Value: > 0 }: {
                    float width = Mathf.Abs(city.width);
                    float height = Mathf.Abs(city.height);
                    if (width <= 0f || height <= 0f) {
                        break;
                    }
                    MbdNode anchor = map.nodes[city.nodeIndex];
                    cities.Add(new RoadMapCity {
                        WorldBounds = new Rect2(
                            anchor.position.x - width * 0.5f,
                            anchor.position.z - height * 0.5f,
                            width,
                            height),
                    });
                    break;
                }
                case MbdFile.Road road: {
                    if (road.startIndex >= map.nodes.Length || road.endIndex >= map.nodes.Length) {
                        break;
                    }
                    MbdNode start = map.nodes[road.startIndex];
                    MbdNode end = map.nodes[road.endIndex];
                    float tangent = road.tangent / 3f;
                    var points = new List<Vector2>(18);
                    bool inside = false;
                    const int Samples = 18;
                    for (int s = 0; s <= Samples; s++) {
                        float t = s / (float)Samples;
                        float mt = 1f - t;
                        float x = mt * mt * mt * start.position.x
                                  + 3f * mt * mt * t * (start.position.x + start.direction.x * tangent)
                                  + 3f * mt * t * t * (end.position.x - end.direction.x * tangent)
                                  + t * t * t * end.position.x;
                        float z = mt * mt * mt * start.position.z
                                  + 3f * mt * mt * t * (start.position.z + start.direction.z * tangent)
                                  + 3f * mt * t * t * (end.position.z - end.direction.z * tangent)
                                  + t * t * t * end.position.z;
                        if (x >= minX && x <= maxX && z >= minZ && z <= maxZ) {
                            inside = true;
                        }
                        points.Add(new Vector2(x, z));
                    }
                    if (!inside) {
                        break;
                    }
                    float width = 9f;
                    try {
                        float lookWidth = RoadDefLoader.GetLook(road.roadNum).roadSize;
                        if (lookWidth > 1f && float.IsFinite(lookWidth)) {
                            width = lookWidth;
                        }
                    } catch (Exception) {
                        // keep the default width
                    }
                    roads.Add(new RoadPolyline {
                        Points = points.ToArray(),
                        WidthMeters = width,
                        Flag = road.flag,
                        StartNodeFlag = start.flag,
                        EndNodeFlag = end.flag,
                        HasPavement = !GameFlags.GetFlag(road.flag, (uint)MbdFile.Road.Flag.Terrain) &&
                            !string.IsNullOrEmpty(RoadDefLoader.GetRoadMaterialPath(road.matNum)),
                        ShowInUiMap = !GameFlags.GetFlag(road.flag,
                            (uint)MbdFile.Road.Flag.ShowInUiMap),
                    });
                    break;
                }
                case MbdFile.Prefab prefab: {
                    var points = new List<Vector2>(prefab.indexs.Length);
                    bool inside = false;
                    foreach (uint nodeIndex in prefab.indexs) {
                        if (nodeIndex >= map.nodes.Length) {
                            continue;
                        }
                        MbdNode node = map.nodes[nodeIndex];
                        points.Add(new Vector2(node.position.x, node.position.z));
                        if (node.position.x >= minX && node.position.x <= maxX
                            && node.position.z >= minZ && node.position.z <= maxZ) {
                            inside = true;
                        }
                    }
                    if (inside && points.Count >= 3) {
                        prefabs.Add(new RoadPrefab {
                            Points = points.ToArray(),
                            Flag = prefab.flag,
                        });
                    }
                    break;
                }
            }
        }

        return new RoadMapData {
            Roads = roads,
            Prefabs = prefabs,
            Cities = cities,
            WorldBounds = new Rect2(minX, minZ, maxX - minX, maxZ - minZ),
        };
    }
}


