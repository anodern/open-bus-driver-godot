using System;
using System.Collections.Generic;
using BusDriver.Core;
using BusDriver.Core.fs;
using Godot;

namespace BusDriver.World;

/// <summary>Procedural building placement along MBD building spline nodes.</summary>
public static class BuildingSpawner {
    const float MinSpacing = 1.0f;
    const float MinCenterFillRatio = 0.95f;

    static readonly HashSet<string> FailedPaths = new();

    static readonly bool DebugSpans = System.Environment.GetEnvironmentVariable("BUSDRIVER_BUILDING_DEBUG") is "1" or "true";

    public static void ClearCache() {
        BuildingSpawnerCache.Clear();
        FailedPaths.Clear();
    }

    public static Node3D? Spawn(MbdFile mbd, MbdFile.Building building, uint originIndex) {
        if (!BuildingDefLoader.HasCatalog) {
            return null;
        }

        if (building.index0 >= mbd.nodes.Length || building.index1 >= mbd.nodes.Length) {
            return null;
        }

        if (building.models.Length == 0) {
            return null;
        }

        var chain = ResolveBuildingChain(mbd, originIndex, building);
        uint chainHead = chain[0].OriginIndex;
        if (chain.Count > 1 && originIndex != chainHead) {
            return null;
        }

        var visualAccs = new BuildingVisualAccumulators();
        var collAcc = new MeshAccumulator();

        for (int k = 0; k < chain.Count; k++) {
            var segmentBuilding = chain[k].Building;
            var curve = BuildCurve(mbd, segmentBuilding);
            if (!curve.Valid) {
                continue;
            }

            bool includeStart = k == 0;
            bool includeEnd = k == chain.Count - 1;
            bool flipX = ShouldFlipBuildingX(mbd, segmentBuilding);

            AppendBuildingForOriginRange(
                visualAccs, collAcc, segmentBuilding, curve, flipX, includeStart, includeEnd);
        }

        if (visualAccs.VertexCount < 3 || visualAccs.IndexCount < 3) {
            return null;
        }

        string name = chain.Count > 1
            ? $"building_chain_{chainHead}_{chain[^1].OriginIndex}_{chain[0].Building.buildingNum}"
            : $"building_{originIndex}_{chain[0].Building.buildingNum}";
        var root = new Node3D { Name = name };
        root.AddChild(CreateSurface("building_mesh", visualAccs, collAcc));
        return root;
    }

    static bool AppendBuildingForOriginRange(
        BuildingVisualAccumulators visualAccs,
        MeshAccumulator collAcc,
        MbdFile.Building building,
        BuildingCurve curve,
        bool flipX,
        bool includeStart,
        bool includeEnd) {
        if (building.models.Length == 0) {
            return false;
        }

        var firstTemplates = GetOrLoadTemplates(building.models[0].modelNum, SelectLook(building.models[0]));
        if (firstTemplates == null) {
            return false;
        }

        bool added = false;
        if (firstTemplates.HasSegmentedLayout) {
            added = AppendSegmentedLayout(
                visualAccs, collAcc, building, curve, flipX, includeStart, includeEnd);
        } else if (firstTemplates.HasCenterOnlyLayout) {
            TileCenterSegment(visualAccs, collAcc, firstTemplates, curve, 0f, curve.Length, flipX);
            added = true;
        } else {
            // Composite pieces: one rigid instance per model slot. Piece spans are proportional
            // to each model's natural placement length (the model's own Z span, or the
            // building.def length override) and share one global stretch ratio, so mixed-model
            // rows keep the original piece boundaries instead of equal shares.
            bool includeAcc = !GameFlags.GetFlag(building.flag, 1u);
            int pieceCount = building.models.Length;
            float totalLength = curve.Length;

            var pieces = new List<(BuildingModelTemplates templates, int index, float natural)>();
            float totalNatural = 0f;
            for (int i = 0; i < pieceCount; i++) {
                var modelData = building.models[i];
                bool useFirstBuilding = i == 0
                    && building.firstBuilding != 0xFFFFFFFF
                    && building.firstBuilding <= byte.MaxValue;
                byte modelNum = useFirstBuilding ? (byte)building.firstBuilding : modelData.modelNum;
                int materialLook = useFirstBuilding && building.fbLook != 0xFFFFFFFF
                    ? (int)building.fbLook
                    : 0;

                int baseLook = modelData.baseLook;
                int topLook = modelData.topLook;
                int accLook = modelData.accLook;
                if (building.adds.Length > 0) {
                    var add = building.adds[Math.Min(i, building.adds.Length - 1)];
                    baseLook = add.baseModel;
                    topLook = add.topModel;
                    accLook = add.accModel - 1;
                }

                var templates = GetOrLoadCompositeTemplates(modelNum, materialLook, baseLook, topLook, accLook, includeAcc)
                    ?? GetOrLoadTemplates(modelNum, materialLook);
                if (templates?.LegacyVisual == null || templates.NaturalLength <= 1e-4f) {
                    continue;
                }

                float natural = templates.NaturalLength;
                pieces.Add((templates, i, natural));
                totalNatural += natural;
            }

            if (pieces.Count > 0 && totalNatural > 1e-4f) {
                float ratio = totalLength / totalNatural;
                float cursor = 0f;
                if (DebugSpans) {
                    var bounds = new List<string>(pieces.Count);
                    foreach (var piece in pieces) {
                        float pieceStart = cursor;
                        float pieceEnd = Mathf.Min(cursor + piece.natural * ratio, totalLength);
                        cursor = pieceEnd;
                        bounds.Add($"{pieceStart:F2}-{pieceEnd:F2}");
                    }
                    CoreLog.Info($"building spans scheme={building.buildingNum} mode=composite pieces={pieces.Count} " +
                                 $"range={totalLength:F2} natural={totalNatural:F2} ratio={ratio:F4} spans=[{string.Join(" ", bounds)}]");
                    cursor = 0f;
                }
                foreach (var piece in pieces) {
                    float pieceStart = cursor;
                    float pieceEnd = Mathf.Min(cursor + piece.natural * ratio, totalLength);
                    cursor = pieceEnd;
                    if (pieceEnd <= pieceStart + 1e-4f) {
                        continue;
                    }

                    AppendRigidBuildingSurfaces(visualAccs, piece.templates, curve, pieceStart, pieceEnd, flipX);
                    if (piece.templates.LegacyCollider != null) {
                        AppendRigidBuildingSegment(collAcc, piece.templates.LegacyCollider, curve, pieceStart, pieceEnd, flipX);
                    }
                    added = true;
                }
            }
        }

        return added;
    }

    static bool AppendSegmentedLayout(
        BuildingVisualAccumulators visualAccs,
        MeshAccumulator collAcc,
        MbdFile.Building building,
        BuildingCurve curve,
        bool flipX,
        bool includeStart,
        bool includeEnd) {
        int modelCount = building.models.Length;
        if (modelCount == 0) {
            return false;
        }

        float rangeStart = 0f;
        float rangeEnd = curve.Length;
        float totalLength = rangeEnd - rangeStart;
        if (totalLength <= 1e-4f) {
            return false;
        }

        // One piece per stored model slot. The group is chosen by the piece position inside this
        // building item: the first piece of a chain uses "start" only when the chain has a start
        // cap, the last one uses "end" only when it has an end cap, everything else is "center".
        // The piece LENGTH follows the original fit rule instead of the group: chain ends use the
        // center length when the remaining room still fits a cap plus itself, otherwise the cap
        // length; the whole run is then scaled by one global ratio instead of being tiled locally.
        var pieces = new List<(BuildingSegmentTemplates segment, float natural)>(modelCount);
        float totalNatural = 0f;
        for (int i = 0; i < modelCount; i++) {
            var modelData = building.models[i];
            var templates = GetOrLoadTemplates(modelData.modelNum, SelectLook(modelData));
            if (templates == null) {
                continue;
            }

            bool first = i == 0;
            bool last = i == modelCount - 1;
            float startSpan = templates.Start?.Visual?.LengthZ ?? 0f;
            float centerSpan = templates.Center?.Visual?.LengthZ ?? 0f;

            BuildingSegmentTemplates? segment;
            float natural;
            if (first) {
                bool useStart = includeStart && templates.Start?.Visual != null;
                segment = useStart ? templates.Start : templates.Center ?? templates.Start;
                natural = useStart ? startSpan : centerSpan;
            } else if (last) {
                if (includeEnd && templates.End?.Visual != null) {
                    segment = templates.End;
                    float maxSpan = Mathf.Max(startSpan, centerSpan);
                    natural = totalLength >= maxSpan + totalNatural ? centerSpan : startSpan;
                    if (natural <= 1e-4f) {
                        natural = templates.End.Visual.LengthZ;
                    }
                } else {
                    segment = templates.Center ?? templates.Start;
                    natural = centerSpan;
                }
            } else {
                segment = templates.Center ?? templates.Start;
                natural = centerSpan;
            }

            if (segment?.Visual == null || natural <= 1e-4f) {
                continue;
            }

            pieces.Add((segment, natural));
            totalNatural += natural;
        }

        if (pieces.Count == 0 || totalNatural <= 1e-4f) {
            var fallback = GetOrLoadTemplates(building.models[0].modelNum, SelectLook(building.models[0]));
            if (fallback?.Center?.Visual != null || fallback?.Start?.Visual != null) {
                TileCenterSegment(visualAccs, collAcc, fallback, curve, rangeStart, rangeEnd, flipX);
            }
            return visualAccs.VertexCount >= 3;
        }

        float ratio = totalLength / totalNatural;
        var spans = new List<(BuildingSegmentTemplates segment, float d0, float d1)>(pieces.Count);
        float cursor = rangeStart;
        foreach (var (segment, natural) in pieces) {
            float pieceEnd = Mathf.Min(cursor + natural * ratio, rangeEnd);
            if (pieceEnd <= cursor + 1e-4f) {
                continue;
            }

            spans.Add((segment, cursor, pieceEnd));
            cursor = pieceEnd;
        }

        if (spans.Count == 0) {
            return false;
        }

        // The stored list is expected to fill the edge exactly; if a model failed to resolve,
        // close the remaining tail on the last piece instead of leaving a hole.
        var lastSpan = spans[^1];
        lastSpan.d1 = rangeEnd;
        spans[^1] = lastSpan;

        if (DebugSpans) {
            var bounds = new List<string>(spans.Count);
            foreach (var span in spans) {
                bounds.Add($"{span.d0 - rangeStart:F2}-{span.d1 - rangeStart:F2}");
            }
            CoreLog.Info($"building spans scheme={building.buildingNum} mode=segmented pieces={spans.Count} " +
                         $"range={totalLength:F2} natural={totalNatural:F2} ratio={ratio:F4} spans=[{string.Join(" ", bounds)}]");
        }

        foreach (var (segment, d0, d1) in spans) {
            AppendSegmentPair(visualAccs, collAcc, segment, curve, d0, d1, flipX);
        }

        return visualAccs.VertexCount >= 3;
    }

    static void TileCenterSegment(
        BuildingVisualAccumulators visualAccs,
        MeshAccumulator collAcc,
        BuildingModelTemplates templates,
        BuildingCurve curve,
        float startDistance,
        float endDistance,
        bool flipX,
        bool stretchTailToEnd = false) {
        var centerSegment = templates.Center;
        if (centerSegment?.Visual == null) {
            return;
        }

        float centerLen = Mathf.Max(centerSegment.Visual.LengthZ, MinSpacing);
        float currentDistance = startDistance;
        while (currentDistance < endDistance - 1e-4f) {
            float remaining = endDistance - currentDistance;
            float pieceEnd;
            if (stretchTailToEnd && (remaining <= centerLen
                    || remaining - centerLen < centerLen * MinCenterFillRatio)) {
                pieceEnd = endDistance;
            } else {
                pieceEnd = Mathf.Min(currentDistance + centerLen, endDistance);
            }

            AppendSegmentPair(visualAccs, collAcc, centerSegment, curve, currentDistance, pieceEnd, flipX);
            if (pieceEnd <= currentDistance + 1e-4f) {
                break;
            }
            currentDistance = pieceEnd;
        }
    }

    static void AppendSegmentPair(
        BuildingVisualAccumulators visualAccs,
        MeshAccumulator collAcc,
        BuildingSegmentTemplates segment,
        BuildingCurve curve,
        float startDistance,
        float endDistance,
        bool flipX) {
        if (segment.VisualSurfaces.Length > 0) {
            foreach (var surface in segment.VisualSurfaces) {
                AppendBuildingSegment(visualAccs.For(surface.MatPath), surface, curve, startDistance, endDistance, flipX);
            }
        } else if (segment.Visual != null) {
            AppendBuildingSegment(visualAccs.For(segment.Visual.MatPath), segment.Visual, curve, startDistance, endDistance, flipX);
        }
        if (segment.Collider != null) {
            AppendBuildingSegment(collAcc, segment.Collider, curve, startDistance, endDistance, flipX);
        }
    }

    static void AppendRigidBuildingSurfaces(
        BuildingVisualAccumulators visualAccs,
        BuildingModelTemplates templates,
        BuildingCurve curve,
        float startDistance,
        float endDistance,
        bool flipX) {
        if (templates.LegacyVisualSurfaces.Length > 0) {
            foreach (var surface in templates.LegacyVisualSurfaces) {
                AppendRigidBuildingSegment(visualAccs.For(surface.MatPath), surface, curve, startDistance, endDistance, flipX);
            }
        } else if (templates.LegacyVisual != null) {
            AppendRigidBuildingSegment(visualAccs.For(templates.LegacyVisual.MatPath), templates.LegacyVisual, curve, startDistance, endDistance, flipX);
        }
    }

    /// <summary>
    /// Cubic Bezier of one building edge: P0/P3 are the two nodes, P1/P2 are offset along the
    /// node directions by a third of the edge length. Sampling uses the Bezier parameter, which is
    /// how the original distributes piece boundaries (not an arc-length reparameterisation).
    /// </summary>
    readonly struct BuildingCurve {
        public readonly Vector3 P0;
        public readonly Vector3 P1;
        public readonly Vector3 C1;
        public readonly Vector3 C2;
        public readonly float Length;
        public readonly bool Valid;

        public BuildingCurve(Vector3 p0, Vector3 p1, Vector3 c1, Vector3 c2, float length, bool valid) {
            P0 = p0;
            P1 = p1;
            C1 = c1;
            C2 = c2;
            Length = length;
            Valid = valid;
        }

        public float ToT(float distance) {
            if (Length <= 1e-4f) {
                return 0f;
            }
            return Mathf.Clamp(distance / Length, 0f, 1f);
        }

        public (Vector3 Position, Vector3 Forward) Sample(float t) {
            t = Mathf.Clamp(t, 0f, 1f);
            float u = 1f - t;
            var position = u * u * u * P0 + 3f * u * u * t * C1 + 3f * u * t * t * C2 + t * t * t * P1;
            var tangent = 3f * u * u * (C1 - P0) + 6f * u * t * (C2 - C1) + 3f * t * t * (P1 - C2);
            if (tangent.LengthSquared() < 1e-8f) {
                tangent = P1 - P0;
                if (tangent.LengthSquared() < 1e-8f) {
                    tangent = Vector3.Forward;
                }
            }
            return (position, tangent.Normalized());
        }
    }

    static BuildingCurve BuildCurve(MbdFile mbd, MbdFile.Building building) {
        if (building.index0 >= mbd.nodes.Length || building.index1 >= mbd.nodes.Length) {
            return default;
        }

        var start = mbd.nodes[building.index0];
        var end = mbd.nodes[building.index1];
        var p0 = FsVec.ToGodot(start.position);
        var p1 = FsVec.ToGodot(end.position);
        var chord = p1 - p0;
        if (chord.LengthSquared() < 1e-6f) {
            return default;
        }

        var dir0 = FsVec.ToGodot(start.direction);
        var dir1 = FsVec.ToGodot(end.direction);
        if (dir0.LengthSquared() < 1e-8f) {
            dir0 = chord;
        }
        if (dir1.LengthSquared() < 1e-8f) {
            dir1 = chord;
        }
        dir0 = dir0.Normalized();
        dir1 = dir1.Normalized();

        // The edge length stored in the map is the arc length of the edge curve, not the chord.
        // Measure it on a curve whose control offsets use the chord, then build the placed curve
        // with one third of that length, which is what the piece tangents use.
        float chordLength = chord.Length();
        float length = ApproximateArcLength(p0, p1, dir0, dir1, chordLength / 3f);
        if (length < 0.01f) {
            length = chordLength;
        }

        float tangent = length / 3f;
        return new BuildingCurve(p0, p1, p0 + dir0 * tangent, p1 - dir1 * tangent, length, true);
    }

    static float ApproximateArcLength(Vector3 p0, Vector3 p1, Vector3 dir0, Vector3 dir1, float tangent) {
        var c1 = p0 + dir0 * tangent;
        var c2 = p1 - dir1 * tangent;
        const int steps = 300;
        float total = 0f;
        var previous = p0;
        for (int i = 1; i <= steps; i++) {
            float t = i / (float)steps;
            float u = 1f - t;
            var point = u * u * u * p0 + 3f * u * u * t * c1 + 3f * u * t * t * c2 + t * t * t * p1;
            total += previous.DistanceTo(point);
            previous = point;
        }
        return total;
    }

    static List<(uint OriginIndex, MbdFile.Building Building)> ResolveBuildingChain(
        MbdFile mbd,
        uint originIndex,
        MbdFile.Building building) {
        uint head = originIndex;
        var headBuilding = building;
        var headVisited = new HashSet<uint> { originIndex };
        while (true) {
            var previous = FindPreviousBuildingInChain(mbd, head, headBuilding, headVisited);
            if (previous == null) {
                break;
            }

            head = previous.Value;
            headBuilding = (MbdFile.Building)mbd.origins[head];
            headVisited.Add(head);
        }

        var chain = new List<(uint OriginIndex, MbdFile.Building Building)> {
            (head, headBuilding),
        };

        uint tail = head;
        var tailBuilding = headBuilding;
        var tailVisited = new HashSet<uint> { head };
        while (true) {
            var next = FindNextBuildingInChain(mbd, tail, tailBuilding, tailVisited);
            if (next == null) {
                break;
            }

            tail = next.Value;
            tailBuilding = (MbdFile.Building)mbd.origins[tail];
            tailVisited.Add(tail);
            chain.Add((tail, tailBuilding));
        }

        return chain;
    }

    /// <summary>
    /// Two building edges belong to the same continuous run when they share an MBD node and use
    /// the same scheme. Model slot 0, No Acc and distance are not part of the test.
    /// </summary>
    static bool CanChainBuildings(MbdFile.Building left, MbdFile.Building right) =>
        left.buildingNum == right.buildingNum;

    static bool ShouldFlipBuildingX(MbdFile mbd, MbdFile.Building building) {
        if (building.index0 >= mbd.nodes.Length
            || building.index1 >= mbd.nodes.Length
            || building.index2 >= mbd.nodes.Length) {
            return false;
        }

        var p0 = FsVec.ToGodot(mbd.nodes[building.index0].position);
        var p1 = FsVec.ToGodot(mbd.nodes[building.index1].position);
        var p2 = FsVec.ToGodot(mbd.nodes[building.index2].position);
        var forward = p1 - p0;
        forward.Y = 0f;
        if (forward.LengthSquared() < 1e-8f) {
            forward = FsVec.ToGodot(mbd.nodes[building.index0].direction);
            forward.Y = 0f;
        }
        if (forward.LengthSquared() < 1e-8f) {
            return false;
        }

        var right = ComputeRight(forward.Normalized());
        var side = p2 - p0;
        side.Y = 0f;
        if (side.LengthSquared() < 1e-8f) {
            return false;
        }

        return side.Dot(right) < 0f;
    }

    static uint? FindPreviousBuildingInChain(
        MbdFile mbd,
        uint originIndex,
        MbdFile.Building building,
        HashSet<uint> visited) {
        for (uint candidate = 0; candidate < mbd.originCount; candidate++) {
            if (candidate == originIndex || visited.Contains(candidate)) {
                continue;
            }
            if (mbd.origins[candidate] is not MbdFile.Building other) {
                continue;
            }
            if (other.index1 != building.index0 || !CanChainBuildings(other, building)) {
                continue;
            }

            return candidate;
        }

        return null;
    }

    static uint? FindNextBuildingInChain(
        MbdFile mbd,
        uint originIndex,
        MbdFile.Building building,
        HashSet<uint> visited) {
        for (uint candidate = 0; candidate < mbd.originCount; candidate++) {
            if (candidate == originIndex || visited.Contains(candidate)) {
                continue;
            }
            if (mbd.origins[candidate] is not MbdFile.Building other) {
                continue;
            }
            if (other.index0 != building.index1 || !CanChainBuildings(building, other)) {
                continue;
            }

            return candidate;
        }

        return null;
    }

    static void AppendBuildingSegment(
        MeshAccumulator acc,
        BuildingMeshTemplate template,
        BuildingCurve curve,
        float startDistance,
        float endDistance,
        bool flipX) {
        float templateLength = template.LengthZ;
        int vertBase = acc.VertexCount;
        float tStart = curve.ToT(startDistance);
        float tEnd = curve.ToT(endDistance);

        for (int j = 0; j < template.Vertices.Length; j++) {
            var templateVert = template.Vertices[j];
            float vertexProgress = templateLength > 1e-5f
                ? (templateVert.z - template.MinZ) / templateLength
                : 0f;
            float t = Mathf.Lerp(tStart, tEnd, vertexProgress);
            var sample = curve.Sample(t);

            var curveFwd = sample.Forward.LengthSquared() > 1e-8f ? sample.Forward.Normalized() : Vector3.Forward;
            var curveRight = ComputeRight(curveFwd);
            var curveUp = curveFwd.Cross(curveRight);
            var axisX = flipX ? -curveRight : curveRight;

            var localVert = new Vector3(templateVert.x, -templateVert.y, 0f);
            var worldVert = axisX * localVert.X + curveUp * localVert.Y + curveFwd * localVert.Z + sample.Position;
            acc.Add(worldVert);
            acc.AddUv(new Vector2(template.Uvs[j].x, -template.Uvs[j].y));
        }

        for (int j = 0; j < template.Triangles.Length; j += 3) {
            int v0 = template.Triangles[j] + vertBase;
            int v1 = template.Triangles[j + 1] + vertBase;
            int v2 = template.Triangles[j + 2] + vertBase;
            if (flipX) {
                AddTriangleCw(acc, v0, v2, v1);
            } else {
                AddTriangleCw(acc, v0, v1, v2);
            }
        }
    }

    static void AppendRigidBuildingSegment(
        MeshAccumulator acc,
        BuildingMeshTemplate template,
        BuildingCurve curve,
        float startDistance,
        float endDistance,
        bool flipX) {
        float templateLength = template.LengthZ;
        float tStart = curve.ToT(startDistance);
        float tEnd = curve.ToT(endDistance);
        var frameStart = curve.Sample(tStart);
        var frameEnd = curve.Sample(tEnd);
        int vertBase = acc.VertexCount;

        for (int j = 0; j < template.Vertices.Length; j++) {
            var templateVert = template.Vertices[j];
            float progress = templateLength > 1e-5f
                ? Mathf.Clamp((templateVert.z - template.MinZ) / templateLength, 0f, 1f)
                : 0f;

            // Consecutive piece frames: the piece is stretched between the two boundary frames
            // instead of being sampled per vertex on the curve (which twists tall models).
            var forward = frameStart.Forward.Lerp(frameEnd.Forward, progress);
            if (forward.LengthSquared() < 1e-8f) {
                forward = frameStart.Forward;
            } else {
                forward = forward.Normalized();
            }
            var position = frameStart.Position.Lerp(frameEnd.Position, progress);
            var curveRight = ComputeRight(forward);
            var curveUp = forward.Cross(curveRight);
            var axisX = flipX ? -curveRight : curveRight;
            var worldVert = position
                            + axisX * templateVert.x
                            - curveUp * templateVert.y;
            acc.Add(worldVert);
            acc.AddUv(new Vector2(template.Uvs[j].x, -template.Uvs[j].y));
        }

        for (int j = 0; j < template.Triangles.Length; j += 3) {
            int v0 = template.Triangles[j] + vertBase;
            int v1 = template.Triangles[j + 1] + vertBase;
            int v2 = template.Triangles[j + 2] + vertBase;
            if (flipX) {
                AddTriangleCw(acc, v0, v2, v1);
            } else {
                AddTriangleCw(acc, v0, v1, v2);
            }
        }
    }

    static Node3D CreateSurface(string name, BuildingVisualAccumulators visualAccs, MeshAccumulator collAcc) {
        var root = new Node3D { Name = name };
        int surfaceIndex = 0;
        foreach (var (matPath, visualAcc) in visualAccs.Surfaces) {
            if (visualAcc.VertexCount < 3 || visualAcc.IndexCount < 3) {
                continue;
            }

            var visualMesh = visualAcc.BuildArrayMesh();
            var meshInstance = new MeshInstance3D {
                Name = surfaceIndex == 0 ? name + "_mesh" : $"{name}_mesh_{surfaceIndex}",
                Mesh = visualMesh,
                GIMode = GeometryInstance3D.GIModeEnum.Static,
            };
            ApplyMaterial(meshInstance, matPath);
            root.AddChild(meshInstance);
            surfaceIndex++;
        }

        if (collAcc.VertexCount >= 3 && collAcc.IndexCount >= 3) {
            var collMesh = collAcc.BuildArrayMesh();
            root.AddChild(RoadCollisionBuilder.CreateStaticBody(collMesh, WorldPhysicsLayers.StaticProp, name + "_col"));
        }

        return root;
    }

    static void ApplyMaterial(MeshInstance3D meshInstance, string? matPath) {
        if (!string.IsNullOrEmpty(matPath)) {
            try {
                meshInstance.MaterialOverride = MatMaterialFactory.Create(Cache.LoadMat(matPath));
                return;
            } catch (Exception e) {
                CoreLog.Warn($"Building material load failed path={matPath}: {e.Message}");
            }
        }
        meshInstance.MaterialOverride = new StandardMaterial3D {
            AlbedoColor = new Color(0.5f, 0.5f, 0.5f),
        };
    }

    static int SelectLook(MbdFile.Building.ModelData modelData) {
        if (modelData.baseLook != 0) {
            return modelData.baseLook;
        }
        if (modelData.topLook != 0) {
            return modelData.topLook;
        }
        if (modelData.accLook != 0) {
            return modelData.accLook;
        }
        return 0;
    }

    static BuildingModelTemplates? GetOrLoadCompositeTemplates(
        byte modelNum,
        int materialLook,
        int baseLook,
        int topLook,
        int accLook,
        bool includeAcc) {
        var entry = BuildingDefLoader.GetModel(modelNum);
        if (entry == null) {
            return null;
        }

        int lookIndex = materialLook != 0 ? materialLook : entry.LookIndex;
        string normalized = GamePaths.NormalizeRelativePath(entry.PmdPath);
        string cacheKey = $"{normalized}|{lookIndex}|base{baseLook}|top{topLook}|acc{accLook}|includeAcc{includeAcc}" +
                          $"|len{entry.PlacementLength:F2}|coll{entry.ColliderLength:F2}";

        if (BuildingSpawnerCache.TryGetTemplates(cacheKey, out var cached)) {
            return cached;
        }

        if (!BuildingMeshTemplateLoader.TryLoadComposite(
                entry.PmdPath,
                lookIndex,
                baseLook,
                topLook,
                accLook,
                includeAcc: includeAcc,
                placementLength: entry.PlacementLength,
                colliderLength: entry.ColliderLength,
                out var templates)) {
            return null;
        }

        BuildingSpawnerCache.StoreTemplates(cacheKey, templates);
        return templates;
    }

    static BuildingModelTemplates? GetOrLoadTemplates(byte modelNum, int lookNum) {
        var entry = BuildingDefLoader.GetModel(modelNum);
        if (entry == null) {
            return null;
        }

        int lookIndex = lookNum != 0 ? lookNum : entry.LookIndex;
        string normalized = GamePaths.NormalizeRelativePath(entry.PmdPath);
        string cacheKey = $"{normalized}|{lookIndex}";

        if (BuildingSpawnerCache.TryGetTemplates(cacheKey, out var cached)) {
            return cached;
        }

        if (!BuildingMeshTemplateLoader.TryLoad(entry.PmdPath, lookIndex, out var templates)) {
            LogFailedPathOnce(modelNum, normalized);
            return null;
        }

        BuildingSpawnerCache.StoreTemplates(cacheKey, templates);
        return templates;
    }

    static void AddTriangleCw(MeshAccumulator acc, int a, int b, int c) {
        acc.AddTriangle(a, c, b);
    }

    static void LogFailedPathOnce(byte modelNum, string detail) {
        if (!FailedPaths.Add($"{modelNum}|{detail}")) {
            return;
        }
        CoreLog.Warn($"Building model {modelNum} skipped: {detail}");
    }

    static Vector3 ComputeRight(Vector3 fwd) {
        var flat = new Vector3(fwd.X, 0f, fwd.Z);
        if (flat.LengthSquared() < 1e-8f) {
            return Vector3.Right;
        }
        flat = flat.Normalized();
        return new Vector3(-flat.Z, 0f, flat.X);
    }

    sealed class BuildingVisualAccumulators {
        readonly Dictionary<string, MeshAccumulator> _surfaces = new(StringComparer.OrdinalIgnoreCase);

        public int VertexCount {
            get {
                int count = 0;
                foreach (var acc in _surfaces.Values) {
                    count += acc.VertexCount;
                }
                return count;
            }
        }

        public int IndexCount {
            get {
                int count = 0;
                foreach (var acc in _surfaces.Values) {
                    count += acc.IndexCount;
                }
                return count;
            }
        }

        public IEnumerable<KeyValuePair<string, MeshAccumulator>> Surfaces => _surfaces;

        public MeshAccumulator For(string? matPath) {
            string key = string.IsNullOrEmpty(matPath) ? "" : matPath;
            if (!_surfaces.TryGetValue(key, out var acc)) {
                acc = new MeshAccumulator();
                _surfaces[key] = acc;
            }
            return acc;
        }
    }
}

static class BuildingSpawnerCache {
    static readonly Dictionary<string, BuildingModelTemplates> Templates = new();

    public static bool TryGetTemplates(string key, out BuildingModelTemplates templates) =>
        Templates.TryGetValue(key, out templates!);

    public static void StoreTemplates(string key, BuildingModelTemplates templates) => Templates[key] = templates;

    public static void Clear() => Templates.Clear();
}
