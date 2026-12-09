using System;
using System.Collections.Generic;
using BusDriver.Core;
using BusDriver.Core.fs;
using BusDriver.Core.terrain;
using BusDriver.Core.world;
using BusDriver.World;
using Godot;

namespace BusDriver;

public static class RoadMeshGenerator {
    /// <summary>Diagnostic switch: log every railing piece's role, template and placement parameters.</summary>
    static bool RailDebug =>
        OS.GetEnvironment("BUSDRIVER_RAIL_DEBUG").Trim() is "1" or "yes" or "true";

    static uint _debugOriginIndex;
    static Vector3 _debugStartPos;

    /// <summary>Set <c>BUSDRIVER_ROAD_TRANSITION=0</c> to fall back to the hard material cut.</summary>
    static bool RoadTransitionEnabled {
        get {
            string value = OS.GetEnvironment("BUSDRIVER_ROAD_TRANSITION").Trim().ToLowerInvariant();
            return value is not ("0" or "false" or "off" or "no");
        }
    }

    static bool RoadTransitionFlip =>
        OS.GetEnvironment("BUSDRIVER_ROAD_TRANSITION_FLIP").Trim() is "1" or "true" or "yes";

    static int RoadTransitionMaskOverride {
        get {
            string value = OS.GetEnvironment("BUSDRIVER_ROAD_TRANSITION_MASK").Trim();
            return int.TryParse(value, out int mask) && mask is >= 0 and < RoadTransitionMasks.Count
                ? mask
                : -1;
        }
    }

    public static Node3D? BuildRoadSegment(MbdFile mbd, MbdFile.Road originRoad, uint originIndex) {
        if (RailDebug) {
            _debugOriginIndex = originIndex;
        }

        var nodeStart = mbd.GetNode(originRoad.startIndex);
        var nodeEnd = mbd.GetNode(originRoad.endIndex);

        if (nodeStart.thisOrigin >= mbd.origins.Length) {
            return null;
        }

        var road = mbd.origins[nodeStart.thisOrigin] is MbdFile.Road resolved
            ? resolved
            : originRoad;

        uint chainOriginIndex = nodeStart.thisOrigin < mbd.originCount
            && mbd.origins[nodeStart.thisOrigin] is MbdFile.Road
            ? nodeStart.thisOrigin
            : originIndex;

        nodeStart = mbd.GetNode(road.startIndex);
        nodeEnd = mbd.GetNode(road.endIndex);

        int quadL = TerrainStripMeshBuilder.ResolveRowCount(mbd, road, isLeft: true, road.dataLeft);
        int quadR = TerrainStripMeshBuilder.ResolveRowCount(mbd, road, isLeft: false, road.dataRight);
        // Terrain 标志：仅地形道路。该路径只构建**右侧**地形条带（左侧行数不写入），
        // 无路面/人行道/车道线/中央带/标志/brush/裂缝；横向基点取中心线。
        bool terrainOnly = GameFlags.GetFlag(road.flag, (uint)MbdFile.Road.Flag.Terrain);
        bool hasRoad = !terrainOnly;

        uint segmentNum = RoadRailingChain.ComputeSegmentNum(road);
        if (segmentNum == 0) {
            return null;
        }

        bool railChain = segmentNum > 1;
        bool terL = hasRoad && quadL > 0;
        bool terR = quadR > 0;
        bool hasRailL = hasRoad && railChain && road.dataLeft.railNum != 0xFFFF;
        bool hasRailR = railChain && road.dataRight.railNum != 0xFFFF;

        if (!hasRoad && !terL && !terR && !hasRailL && !hasRailR) {
            return null;
        }

        var look = RoadDefLoader.GetLook(road.roadNum);
        float roadSize = look.roadSize;
        float roadOffset = look.roadOffset;
        // 原版中央隔离带判据是 roadOffset > 0（不是经验阈值 0.1）。
        bool hasCenter = hasRoad && roadOffset > 0f;
        bool hasLines = hasRoad && RoadLineUvMapper.ShouldGenerateLines(look);
        // 护栏横向基准：只有带路面的道路才计入隔离带宽度；terrain-only 的原版 railing 不读 road_look。
        bool useCenterOffset = hasRoad && roadOffset > 0f;
        bool hasSide = hasRoad && GameFlags.GetFlag(road.flag, (uint)MbdFile.Road.Flag.CityRoad);
        float widthL = hasSide ? road.SidewalkWidthL : 0f;
        float widthR = hasSide ? road.SidewalkWidthR : 0f;
        bool hasSideL = hasSide && widthL > 0f;
        bool hasSideR = hasSide && widthR > 0f;
        // 普通 Road（非 CityRoad）：路面外缘与 CityRoad 无路牙平面时的总宽度一致（含路牙 1m）
        float pavementExtra = hasRoad && !hasSide ? KerbHorizontalReach : 0f;

        float tangentLen = road.tangent / 3f;
        float segmentLength = road.tangent / segmentNum;
        bool halfRoadStep = GameFlags.GetFlag(road.flag, (uint)MbdFile.Road.Flag.HalfRoadStep);
        float roadTextureVStep = RoadMaterialTransition.ResolveTextureVStep(halfRoadStep);

        RoadRailingSpan railSpanL = default;
        RoadRailingSpan railSpanR = default;
        if (hasRailL) {
            railSpanL = RoadRailingChain.ResolveSpan(mbd, chainOriginIndex, road, isLeft: true);
        }
        if (hasRailR) {
            railSpanR = RoadRailingChain.ResolveSpan(mbd, chainOriginIndex, road, isLeft: false);
        }

        var startPos = FsVec.ToGodot(nodeStart.position);
        if (RailDebug) {
            _debugStartPos = startPos;
        }
        var endPos = FsVec.ToGodot(nodeEnd.position);
        var startDir = FsVec.ToGodot(nodeStart.direction);
        var endDir = FsVec.ToGodot(nodeEnd.direction);

        var p0 = Vector3.Zero;
        var p1 = endPos - startPos;
        var c1 = startDir * tangentLen;
        var c2 = p1 - endDir * tangentLen;

        var meshRoad = hasRoad ? new MeshAccumulator() : null;
        var meshLines = hasLines ? new MeshAccumulator() : null;
        var lineStrips = hasLines ? RoadLineUvMapper.CollectStrips(look) : null;
        int lineStripCount = lineStrips?.Count ?? 0;
        var meshCenter = hasCenter ? new MeshAccumulator() : null;
        var meshSide = hasSide ? new MeshAccumulator() : null;
        var meshSideL = hasSideL ? new MeshAccumulator() : null;
        var meshSideR = hasSideR ? new MeshAccumulator() : null;
        var meshTerL = terL ? new MeshAccumulator() : null;
        var meshTerR = terR ? new MeshAccumulator() : null;
        // Vegetation generation needs the terrain strip vertex grid (column i × row r) in the same order the
        // original walks it. Capture each column's vertices while the mesh is built (root-local space).
        List<Vector3[]>? vegColsL = terL ? [] : null;
        List<Vector3[]>? vegColsR = terR ? [] : null;
        var meshRailL = hasRailL ? new MeshAccumulator() : null;
        var meshRailR = hasRailR ? new MeshAccumulator() : null;

        var profileL = TerrainDefLoader.GetProfile(road.dataLeft.terrType);
        var profileR = TerrainDefLoader.GetProfile(road.dataRight.terrType);

        // 原版只有“后向邻段”的 roadOffset 逐列插值：
        // 当前段 roadOffset>0、与后向邻段 roadNum 不同且邻段 roadOffset>0 时，
        // 列 0 取邻段值，末列（i=N）回到本段值，中间线性（desc+0x38/0x3c/0x48，标志 desc+0x32）。
        // 没有前向插值，也没有对 roadSize/人行道宽的插值。
        float prevRoadOffset = ResolveAdjacentRoadOffset(mbd, road, atStart: true, out bool hasPrevOffset);

        var prevAdjacentRoad = ResolveAdjacentRoad(mbd, road, atStart: true);
        bool hasPrevAdjacent = prevAdjacentRoad != null && !terrainOnly;

        // Appearance transition: only the backward neighbour matters and only the asphalt material
        // number is compared (the original does not require the same road spec here).
        Material? transitionMaterial = null;
        if (hasRoad && hasPrevAdjacent && RoadMaterialTransition.ShouldBuild(road, prevAdjacentRoad)) {
            transitionMaterial = TryCreateRoadTransitionMaterial(prevAdjacentRoad!, road);
        }

        bool hasTransition = transitionMaterial != null;

        var nextAdjacentRoad = ResolveAdjacentRoad(mbd, road, atStart: false);
        bool hasNextAdjacent = nextAdjacentRoad != null && !terrainOnly;
        float nextBaseDistL = hasNextAdjacent ? ResolveSideBaseDistance(nextAdjacentRoad!, isLeft: true) : 0f;
        float nextBaseDistR = hasNextAdjacent ? ResolveSideBaseDistance(nextAdjacentRoad!, isLeft: false) : 0f;
        float nextBaseHeight = hasNextAdjacent
            && GameFlags.GetFlag(nextAdjacentRoad!.flag, (uint)MbdFile.Road.Flag.CityRoad)
            ? KerbHeight
            : 0f;

        // Per-side vertical offset (0.01 * RoadData.height). When the backward neighbour exists the
        // offset is interpolated from the neighbour at column 0 to this road's value at the last column,
        // mirroring the roadOffset smoothing.
        float ownHeightL = road.dataLeft.height * 0.01f;
        float ownHeightR = road.dataRight.height * 0.01f;
        float prevHeightL = hasPrevAdjacent ? prevAdjacentRoad!.dataLeft.height * 0.01f : 0f;
        float prevHeightR = hasPrevAdjacent ? prevAdjacentRoad!.dataRight.height * 0.01f : 0f;

        // 原版横断面行方向不是局部垂线，而是指向 201 m 外侧参考曲线上的同 f 点：
        // far0/1 = 端点 ± N*e04（e04 = roadSize + 201，terrain-only 为 201），
        // 参考曲线与中心线共用切向控制点（仅四控制点整体侧移 A/B）。
        float farOffset = (terrainOnly ? 0f : roadSize) + 201f;
        var n0 = ComputeRight(startDir);
        var n1 = ComputeRight(endDir);
        var farR0 = p0 + n0 * farOffset;
        var farR1 = p1 + n1 * farOffset;
        var farRC1 = c1 + n0 * farOffset;
        var farRC2 = c2 + n1 * farOffset;
        var farL0 = p0 - n0 * farOffset;
        var farL1 = p1 - n1 * farOffset;
        var farLC1 = c1 - n0 * farOffset;
        var farLC2 = c2 - n1 * farOffset;

        Vector3 rightOld = ComputeRight(startDir);

        for (int i = 0; i <= segmentNum; i++) {
            Vector3 thisPos;
            Vector3 fwd;
            if (i == 0) {
                thisPos = p0;
                fwd = startDir;
            } else if (i == segmentNum) {
                thisPos = p1;
                fwd = endDir;
            } else {
                float t = i / (float)segmentNum;
                thisPos = CubicBezier(p0, p1, c1, c2, t);
                fwd = CubicBezierTangent(p0, p1, c1, c2, t);
            }

            var right = ComputeRight(fwd);
            if (right.LengthSquared() < 1e-6f) {
                right = rightOld;
            }

            var offsetL = Vector3.Zero;
            var offsetR = Vector3.Zero;

            float roadOffsetCol = ResolveColumnRoadOffset(
                i, (int)segmentNum, roadOffset, prevRoadOffset, hasPrevOffset);
            float columnHeightL = ResolveColumnHeightOffset(
                i, (int)segmentNum, ownHeightL, prevHeightL, hasPrevAdjacent);
            float columnHeightR = ResolveColumnHeightOffset(
                i, (int)segmentNum, ownHeightR, prevHeightR, hasPrevAdjacent);

            if (hasRoad) {
                float lineDistance = i * segmentLength;
                float lineOffsetDelta = roadOffsetCol - roadOffset;
                // Original road V is per-column: 3 texture periods for a 15 m column and 1 for a
                // 5 m half-step column (0.2 periods per metre), independent of the curve length.
                float roadV = i * roadTextureVStep;
                float sidewalkV = i * segmentLength * 0.25f;

                if (hasCenter) {
                    var centerLeftV = thisPos - roadOffsetCol * right;
                    var centerRightV = thisPos + roadOffsetCol * right;
                    meshCenter!.Add(centerLeftV);
                    meshCenter.Add(centerRightV);
                    meshCenter.AddUv(new Vector2(centerLeftV.X * 0.25f, centerLeftV.Z * 0.25f));
                    meshCenter.AddUv(new Vector2(centerRightV.X * 0.25f, centerRightV.Z * 0.25f));
                }

                // The road surface is always two half-width strips (left/right of the centre
                // line), matching the original layout even when there is no raised median.
                float innerOffset = hasCenter ? roadOffsetCol : 0f;
                float outerLane = innerOffset + roadSize + pavementExtra;
                meshRoad!.Add(thisPos - innerOffset * right);
                meshRoad.Add(thisPos - outerLane * right);
                meshRoad.Add(thisPos + innerOffset * right);
                meshRoad.Add(thisPos + outerLane * right);
                // 与 Unity 一致：每侧车道 inner→textureLeft, outer→textureRight
                meshRoad.AddUv(new Vector2(look.textureLeft, roadV));
                meshRoad.AddUv(new Vector2(look.textureRight, roadV));
                meshRoad.AddUv(new Vector2(look.textureLeft, roadV));
                meshRoad.AddUv(new Vector2(look.textureRight, roadV));

                if (hasLines && lineStripCount > 0) {
                    AppendLineSlice(meshLines!, thisPos, right, i, roadTextureVStep,
                        lineOffsetDelta, columnHeightL, columnHeightR, lineStrips!);
                }

                float roadEdgeHalfCol = roadSize + roadOffsetCol;
                float outerHalfEdgeCol = roadEdgeHalfCol + pavementExtra;
                if (hasSide) {
                    offsetL = -roadEdgeHalfCol * right;
                    offsetR = roadEdgeHalfCol * right;
                } else {
                    offsetL = -outerHalfEdgeCol * right;
                    offsetR = outerHalfEdgeCol * right;
                }

                offsetL.Y += columnHeightL;
                offsetR.Y += columnHeightR;

                if (hasSide) {
                    // 路缘截面 U 按 1.2 m 路径铺满 0..1；V 用同一密度（每米 1/1.2），
                    // 保证纹素方正，水平面与竖直面沿路方向都不被拉伸。
                    float kerbVCoord = lineDistance * 0.1f;
                    AppendKerbSlice(meshSide!, thisPos, ref offsetL, right, kerbVCoord, isLeft: true);
                    AppendKerbSlice(meshSide, thisPos, ref offsetR, right, kerbVCoord, isLeft: false);

                    if (hasSideL) {
                        meshSideL!.Add(thisPos + offsetL);
                        meshSideL.AddUv(new Vector2(0f, sidewalkV));
                        offsetL -= widthL * right;
                        meshSideL.Add(thisPos + offsetL);
                        meshSideL.AddUv(new Vector2(3f, sidewalkV));
                    }

                    if (hasSideR) {
                        meshSideR!.Add(thisPos + offsetR);
                        meshSideR.AddUv(new Vector2(3f, sidewalkV));
                        offsetR += widthR * right;
                        meshSideR.Add(thisPos + offsetR);
                        meshSideR.AddUv(new Vector2(0f, sidewalkV));
                    }
                }
            }

            if (terL) {
                float ownBaseDistL = hasRoad
                    ? roadSize + roadOffsetCol + KerbHorizontalReach + (hasSide ? widthL : 0f)
                    : 0f;
                float ownBaseHeightL = hasSide ? KerbHeight : 0f;
                bool endToNextL = hasNextAdjacent && i == segmentNum
                    && (Math.Abs(nextBaseDistL - ownBaseDistL) > 1e-4f
                        || Math.Abs(nextBaseHeight - ownBaseHeightL) > 1e-4f);
                var rowBaseL = endToNextL
                    ? thisPos - right * nextBaseDistL + new Vector3(0f, nextBaseHeight + columnHeightL, 0f)
                    : thisPos + offsetL;
                var farL = CubicBezier(farL0, farL1, farLC1, farLC2, ColumnT(i, segmentNum));
                var dirL = FlattenXz(farL - rowBaseL);
                if (dirL.LengthSquared() < 1e-8f) {
                    dirL = -right;
                } else {
                    dirL = dirL.Normalized();
                }

                var rowsL = TryAppendTerrainColumn(
                    meshTerL!, mbd, road, chainOriginIndex, isLeft: true, i, (int)segmentNum, quadL,
                    profileL, road.dataLeft.terrCoef, road.dataLeft,
                    rowBaseL, dirL, startPos);
                if (rowsL != null) {
                    vegColsL!.Add(BuildTerrainColumn(rowBaseL, dirL, rowsL));
                }
            }

            if (terR) {
                float ownBaseDistR = hasRoad
                    ? roadSize + roadOffsetCol + KerbHorizontalReach + (hasSide ? widthR : 0f)
                    : 0f;
                float ownBaseHeightR = hasSide ? KerbHeight : 0f;
                bool endToNextR = hasNextAdjacent && i == segmentNum
                    && (Math.Abs(nextBaseDistR - ownBaseDistR) > 1e-4f
                        || Math.Abs(nextBaseHeight - ownBaseHeightR) > 1e-4f);
                var rowBaseR = endToNextR
                    ? thisPos + right * nextBaseDistR + new Vector3(0f, nextBaseHeight + columnHeightR, 0f)
                    : thisPos + offsetR + (hasRoad ? Vector3.Zero : new Vector3(0f, columnHeightR, 0f));
                var farR = CubicBezier(farR0, farR1, farRC1, farRC2, ColumnT(i, segmentNum));
                var dirR = FlattenXz(farR - rowBaseR);
                if (dirR.LengthSquared() < 1e-8f) {
                    dirR = right;
                } else {
                    dirR = dirR.Normalized();
                }

                var rowsR = TryAppendTerrainColumn(
                    meshTerR!, mbd, road, chainOriginIndex, isLeft: false, i, (int)segmentNum, quadR,
                    profileR, road.dataRight.terrCoef, road.dataRight,
                    rowBaseR, dirR, startPos);
                if (rowsR != null) {
                    vegColsR!.Add(BuildTerrainColumn(rowBaseR, dirR, rowsR));
                }
            }

            if (hasRailL && i < segmentNum) {
                uint globalIndex = railSpanL.SegmentStartIndex + (uint)i;
                var role = RailingDefLoader.GetChainSegmentRole(globalIndex, railSpanL.TotalSegments);
                AppendRailingSegment(
                    meshRailL!, road.dataLeft.railNum, road.dataLeft.railOffset,
                    segmentLength, segmentNum, i, role, useCenterOffset, roadOffsetCol,
                    p0, p1, c1, c2, startDir, endDir, flipX: false, mirrorTemplateX: hasRoad);
            }

            if (hasRailR && i < segmentNum) {
                uint globalIndex = railSpanR.SegmentStartIndex + (uint)i;
                var role = RailingDefLoader.GetChainSegmentRole(globalIndex, railSpanR.TotalSegments);
                AppendRailingSegment(
                    meshRailR!, road.dataRight.railNum, road.dataRight.railOffset,
                    segmentLength, segmentNum, i, role, useCenterOffset, roadOffsetCol,
                    p0, p1, c1, c2, startDir, endDir, flipX: true, mirrorTemplateX: hasRoad);
            }

            rightOld = right;
        }

        for (int index = 1; index <= segmentNum; index++) {
            if (hasRoad) {
                if (hasCenter) {
                    ConnectCenterStrip(meshCenter!, index);
                }

                ConnectLeftLane(meshRoad!, index);
                ConnectRightLane(meshRoad!, index);

                if (hasLines && lineStripCount > 0) {
                    for (int s = 0; s < lineStripCount; s++) {
                        ConnectLineStrip(meshLines!, index, lineStripCount, s);
                    }
                }

                if (hasSide) {
                    ConnectKerbStrip(meshSide!, index);

                    if (hasSideL) {
                        ConnectSidewalkLeft(meshSideL!, index);
                    }

                    if (hasSideR) {
                        ConnectSidewalkRight(meshSideR!, index);
                    }
                }
            }

            if (terL) {
                TerrainStripMeshBuilder.ConnectStripColumns(meshTerL!, quadL, index, baseVertex: 0);
            }

            if (terR) {
                TerrainStripMeshBuilder.ConnectStripColumnsMirrored(meshTerR!, quadR, index, baseVertex: 0);
            }
        }

        // Appearance transition: snapshot the first two cross-sections, then hand the first column
        // over to a separately-drawn patched mesh. Everything else (kerb, sidewalk, lines, terrain)
        // stays untouched.
        ArrayMesh? transitionMesh = null;
        if (hasTransition && meshRoad != null && meshRoad.VertexCount >= RoadTransitionPatchBuilder.VertexCount) {
            meshRoad.EnsureNormals();
            try {
                var patch = RoadTransitionPatchBuilder.Build(meshRoad);
                if (patch != null
                    && patch.VertexCount >= RoadTransitionPatchBuilder.VertexCount
                    && patch.IndexCount >= RoadTransitionPatchBuilder.IndexCount) {
                    transitionMesh = patch.BuildArrayMesh();
                }
            } catch (Exception e) {
                CoreLog.Warn($"road {nodeStart.thisOrigin}: transition patch build failed: {e.Message}");
            }

            if (transitionMesh != null) {
                meshRoad.TrimFirstIndices(RoadTransitionPatchBuilder.IndexCount);
            } else {
                hasTransition = false;
                transitionMaterial = null;
            }
        } else if (hasTransition) {
            hasTransition = false;
            transitionMaterial = null;
        }

        // 两段道路地形在共享节点处是两套独立网格；把边界列的法线改成按节点切向/该列横向差分的
        // 统一法线，使两侧使用相同法线，反光/高光跨接缝连续。
        StitchTerrainNormals(meshTerL, quadL, segmentNum, startDir, endDir, hasPrevAdjacent, hasNextAdjacent);
        StitchTerrainNormals(meshTerR, quadR, segmentNum, startDir, endDir, hasPrevAdjacent, hasNextAdjacent);

        var root = new Node3D {
            Name = $"road_{nodeStart.thisOrigin}",
            Position = startPos,
        };

        if (hasRoad && meshRoad is { VertexCount: >= 4, IndexCount: >= 6 }) {
            TryAddSurfaceWithCollision(root,
                "road_mesh", meshRoad, RoadDefLoader.GetRoadMaterialPath(road.matNum), WorldPhysicsLayers.Road);
        }

        if (hasTransition && transitionMesh != null && transitionMaterial != null) {
            TryAddTransitionSurface(root, "road_transition", transitionMesh, transitionMaterial);
        }

        if (hasLines && meshLines is { VertexCount: >= 4, IndexCount: >= 6 }) {
            TryAddSurfaceOnly(root, "road_lines", meshLines, RoadDefLoader.GetLineMaterialPath());
        }

        if (hasCenter && meshCenter is { VertexCount: >= 4, IndexCount: >= 6 }) {
            TryAddSurfaceWithCollision(root,
                "center", meshCenter, TerrainDefLoader.GetMaterialPath(road.centerNum), WorldPhysicsLayers.Road);
        }

        if (hasSide && meshSide is { VertexCount: >= 8, IndexCount: >= 6 }) {
            TryAddSurfaceWithCollision(root,
                "side", meshSide, RoadDefLoader.GetRoadSideMaterialPath(road.matNum), WorldPhysicsLayers.Road);
        }

        // 与 Unity 一致：hasSideL 即创建人行道网格，不额外做索引阈值过滤
        if (hasSideL && meshSideL != null) {
            if (meshSideL.IndexCount < 6) {
                CoreLog.Warn(
                    $"road {nodeStart.thisOrigin}: sidewalkL 无三角形 vtx={meshSideL.VertexCount} idx={meshSideL.IndexCount} seg={segmentNum}");
            }
            TryAddSurfaceWithCollision(root,
                "sidewalkL", meshSideL, RoadDefLoader.GetSidewalkMaterialPath(road.dataLeft.sidewalk), WorldPhysicsLayers.Road);
        }

        if (hasSideR && meshSideR != null) {
            if (meshSideR.IndexCount < 6) {
                CoreLog.Warn(
                    $"road {nodeStart.thisOrigin}: sidewalkR 无三角形 vtx={meshSideR.VertexCount} idx={meshSideR.IndexCount} seg={segmentNum}");
            }
            TryAddSurfaceWithCollision(root,
                "sidewalkR", meshSideR, RoadDefLoader.GetSidewalkMaterialPath(road.dataRight.sidewalk), WorldPhysicsLayers.Road);
        }

        if (terL && meshTerL is { VertexCount: >= 4, IndexCount: >= 6 }) {
            TryAddSurfaceWithCollision(root,
                "terrainL", meshTerL, TerrainDefLoader.GetMaterialPath(road.dataLeft.terrMatNum), WorldPhysicsLayers.Terrain);
        }

        if (terR && meshTerR is { VertexCount: >= 4, IndexCount: >= 6 }) {
            TryAddSurfaceWithCollision(root,
                "terrainR", meshTerR, TerrainDefLoader.GetMaterialPath(road.dataRight.terrMatNum), WorldPhysicsLayers.Terrain);
        }

        if (hasRailL && meshRailL is { VertexCount: >= 3, IndexCount: >= 3 }) {
            var railTemplate = RailingDefLoader.GetTemplate(road.dataLeft.railNum);
            TryAddSurfaceWithCollision(root, "railLeft", meshRailL, railTemplate?.MatPath, WorldPhysicsLayers.Road);
        }

        if (hasRailR && meshRailR is { VertexCount: >= 3, IndexCount: >= 3 }) {
            var railTemplate = RailingDefLoader.GetTemplate(road.dataRight.railNum);
            TryAddSurfaceWithCollision(root, "railRight", meshRailR, railTemplate?.MatPath, WorldPhysicsLayers.Road);
        }

        // 原版在道路网格构建完成后按 [右侧, 左侧] 顺序生成植被实例（固定 RNG 种子、两侧共用一个随机流）。
        AttachVegetation(root, startPos, road, quadR, vegColsR, quadL, vegColsL);

        return root.GetChildCount() > 0 ? root : null;
    }

    /// <summary>
    /// Builds the two-texture road transition material for a backward material change.
    /// Returns null when the feature is disabled or either material/mask is unavailable.
    /// </summary>
    static Material? TryCreateRoadTransitionMaterial(MbdFile.Road previous, MbdFile.Road current) {
        if (!RoadTransitionEnabled) {
            return null;
        }

        string? previousPath = RoadDefLoader.GetRoadMaterialPath(previous.matNum);
        string? currentPath = RoadDefLoader.GetRoadMaterialPath(current.matNum);
        if (string.IsNullOrEmpty(previousPath) || string.IsNullOrEmpty(currentPath)) {
            CoreLog.Warn(
                $"road transition skipped: missing material path (prev mat {previous.matNum} -> {previousPath ?? "<null>"}, " +
                $"curr mat {current.matNum} -> {currentPath ?? "<null>"})");
            return null;
        }

        try {
            MatFile previousMaterial = Cache.LoadMat(previousPath);
            MatFile currentMaterial = Cache.LoadMat(currentPath);
            int maskIndex = RoadMaterialTransition.ResolveMaskIndex(previous.matNum, current.matNum);
            int maskOverride = RoadTransitionMaskOverride;
            if (maskOverride >= 0) {
                maskIndex = maskOverride;
            }

            return RoadTransitionMaterialFactory.TryCreate(previousMaterial, currentMaterial, maskIndex, RoadTransitionFlip);
        } catch (Exception e) {
            CoreLog.Warn($"road transition material failed ({previousPath} -> {currentPath}): {e.Message}");
            return null;
        }
    }

    /// <summary>Band 生成用的单列顶点：索引 0 = 地形内缘锚点，索引 r+1 = 第 r 行地形顶点（root 局部空间）。</summary>
    static Vector3[] BuildTerrainColumn(Vector3 edgePos, Vector3 rowDir, TerrainCrossSectionRow[] rows) {
        var column = new Vector3[rows.Length + 1];
        column[0] = edgePos;
        for (int r = 0; r < rows.Length; r++) {
            column[r + 1] = edgePos + rowDir * rows[r].LateralDistance + Vector3.Up * rows[r].HeightY;
        }

        return column;
    }

    /// <summary>
    /// 按原版规则为一条道路的两侧生成植被并与地形条带顶点对齐：
    /// 右=dataRight(0)、左=dataLeft(1)，固定 MT19937 种子 221778，每侧逐列/逐行带查询 25×25 模板。
    /// 位置是世界坐标（道路根节点只有平移）；渲染实例挂回道路根节点（区块流式加载时随之卸载）。
    /// </summary>
    static void AttachVegetation(
        Node3D root,
        Vector3 rootWorld,
        MbdFile.Road road,
        int quadR,
        List<Vector3[]>? columnsR,
        int quadL,
        List<Vector3[]>? columnsL) {
        if ((columnsR == null || columnsR.Count < 2) && (columnsL == null || columnsL.Count < 2)) {
            return;
        }

        try {
            VegetationDefLoader.EnsureLoaded();
            var def = VegetationDefLoader.Def;
            if (def.Schemes.Length == 0) {
                return;
            }

            var instances = new List<VegetationInstance>();
            var shadowQuads = new List<VegetationShadowQuad>();
            // 原版种子 = (origin 的 3 字节 id + 0x29A) * 0x14D；id 恒 0 ⇒ 221778，每个道路 origin 重新播种。
            var rng = new Mt19937(221778u);
            var pattern = VegetationPattern.Active;

            PlanVegetationSide(def, road.dataRight.tree, quadR, columnsR, rootWorld, pattern, rng, instances, shadowQuads);
            PlanVegetationSide(def, road.dataLeft.tree, quadL, columnsL, rootWorld, pattern, rng, instances, shadowQuads);

            if (instances.Count > 0) {
                VegetationRenderer.Attach(root, root.Transform, instances, def);
            }

            if (shadowQuads.Count > 0) {
                VegetationRenderer.AttachShadowQuads(root, root.Transform, shadowQuads);
            }
        } catch (Exception e) {
            CoreLog.Warn($"road vegetation failed: {e.Message}");
        }
    }

    static void PlanVegetationSide(
        VegetationDef def,
        ushort tree,
        int rowCount,
        List<Vector3[]>? columns,
        Vector3 worldOrigin,
        VegetationPattern pattern,
        Mt19937 rng,
        List<VegetationInstance> instances,
        List<VegetationShadowQuad> shadowQuads) {
        if (columns == null || columns.Count < 2 || rowCount <= 0 || tree == 0xFFFF) {
            return;
        }

        var scheme = VegetationDefLoader.GetScheme(tree);
        if (scheme == null || scheme.ModelIndices.Length == 0) {
            return;
        }

        int instanceStart = instances.Count;
        int shadowStart = shadowQuads.Count;

        var worldColumns = new Vec3[columns.Count][];
        for (int i = 0; i < columns.Count; i++) {
            var local = columns[i];
            var world = new Vec3[local.Length];
            for (int r = 0; r < local.Length; r++) {
                var p = worldOrigin + local[r];
                world[r] = new Vec3(p.X, p.Y, p.Z);
            }

            worldColumns[i] = world;
        }

        VegetationPlanner.Plan(scheme, worldColumns, rowCount, pattern, rng, instances, shadowQuads);
        VegetationBuildStats.RecordSide(tree, instances.Count - instanceStart, shadowQuads.Count - shadowStart,
            roadSide: true);
    }

    /// <summary>
    /// 后向邻段地形外缘与本段路缘相距一段时，用一条“带状”三角形网格把两段地形的每个 step 顶点
    /// 逐行直接连接起来（官方即此行为）：邻段最后一列的 anchor/row1.. 与本段第 0 列对应顶点成对连成四边形，
    /// 从而封住节点处因人行道宽度/高度差产生的楔形缺口，而不是靠移动本段地形基点。
    /// </summary>
    static TerrainCrossSectionRow[]? TryAppendTerrainColumn(
        MeshAccumulator meshTer,
        MbdFile mbd,
        MbdFile.Road road,
        uint chainOriginIndex,
        bool isLeft,
        int columnIndex,
        int segmentColumns,
        int rowCount,
        TerrainProfile profile,
        float terrCoef,
        MbdFile.RoadData sideData,
        Vector3 edgePos,
        Vector3 rowDir,
        Vector3 rootWorldPos) {
        try {
            // 原版按顶点世界坐标取整查噪声表。道路根节点只有平移，
            // 因此世界 XZ = 根节点世界坐标 + 网格局部坐标（地形基点）。
            var worldAnchor = rootWorldPos + edgePos;
            var noiseFrame = new TerrainCrossSectionFrame {
                Anchor = new Vec3(worldAnchor.X, 0f, worldAnchor.Z),
                LateralDir = new Vec3(rowDir.X, 0f, rowDir.Z),
                LateralSign = 1f,
            };

            var rows = TerrainStripMeshBuilder.BuildCrossSection(
                mbd, road, chainOriginIndex, isLeft, columnIndex, segmentColumns, rowCount,
                profile, terrCoef, sideData, noiseFrame);

            TerrainStripMeshBuilder.AppendCrossSection(
                meshTer, edgePos, rowDir, lateralPositive: true, rows);
            return rows;
        } catch (Exception e) {
            CoreLog.Warn(
                $"road {chainOriginIndex} terrain{(isLeft ? "L" : "R")} col={columnIndex} failed: {e.Message}");
            return null;
        }
    }

    /// <summary>
    /// 给地形条带两端边界列写入统一的边界法线：法线只由「该列横向差分」与「节点切向」决定，
    /// 因此相邻两段道路在共享节点处会得到完全相同的法线，反光不再在接缝处跳变。
    /// </summary>
    static void StitchTerrainNormals(
        MeshAccumulator? mesh,
        int rowCount,
        uint segmentNum,
        Vector3 startTangent,
        Vector3 endTangent,
        bool stitchStart,
        bool stitchEnd) {
        if (mesh == null) {
            return;
        }

        mesh.EnsureNormals();
        int stride = rowCount + 1;
        if (stitchStart) {
            ApplyBoundaryNormals(mesh, 0, rowCount, startTangent);
        }

        if (stitchEnd) {
            ApplyBoundaryNormals(mesh, (int)segmentNum * stride, rowCount, endTangent);
        }
    }

    static void ApplyBoundaryNormals(MeshAccumulator mesh, int baseIndex, int rowCount, Vector3 tangent) {
        tangent = FlattenXz(tangent);
        if (tangent.LengthSquared() < 1e-8f) {
            return;
        }

        tangent = tangent.Normalized();
        int count = rowCount + 1;
        for (int j = 0; j < count; j++) {
            int prev = baseIndex + (j > 0 ? j - 1 : 0);
            int next = baseIndex + (j < count - 1 ? j + 1 : count - 1);
            if (next <= prev) {
                continue;
            }

            var across = mesh.GetVertex(next) - mesh.GetVertex(prev);
            var normal = across.Cross(tangent);
            if (normal.LengthSquared() < 1e-10f) {
                normal = Vector3.Up;
            } else if (normal.Y < 0f) {
                normal = -normal;
            }

            mesh.SetNormal(baseIndex + j, normal);
        }
    }
    static float ColumnT(int index, uint segmentNum) {
        if (segmentNum == 0) {
            return 0f;
        }

        return index >= segmentNum ? 1f : index / (float)segmentNum;
    }

    static Vector3 FlattenXz(Vector3 v) => new(v.X, 0f, v.Z);

    static void TryAddSurfaceOnly(Node3D root, string name, MeshAccumulator acc, string? matPath) {
        try {
            AddSurfaceOnly(root, name, acc, matPath);
        } catch (Exception e) {
            CoreLog.Warn($"road surface {name} failed: {e.Message}");
        }
    }

    static void TryAddSurfaceWithCollision(Node3D root, string name, MeshAccumulator acc, string? matPath, uint collisionLayer) {
        try {
            AddSurfaceWithCollision(root, name, acc, matPath, collisionLayer);
        } catch (Exception e) {
            CoreLog.Warn($"road surface {name} failed: {e.Message}");
        }
    }

    static void TryAddTransitionSurface(Node3D root, string name, ArrayMesh mesh, Material material) {
        try {
            var meshInstance = new MeshInstance3D {
                Name = name,
                Mesh = mesh,
                GIMode = GeometryInstance3D.GIModeEnum.Static,
                MaterialOverride = material,
            };
            root.AddChild(meshInstance);
            root.AddChild(RoadCollisionBuilder.CreateStaticBody(mesh, WorldPhysicsLayers.Road, name + "_col"));
        } catch (Exception e) {
            CoreLog.Warn($"road transition surface {name} failed: {e.Message}");
        }
    }

    /// <summary>CityRoad 路牙在路面外侧水平延伸量（AppendKerbSlice 两段各 0.5m）。</summary>
    const float KerbHorizontalReach = 1.0f;

    /// <summary>CityRoad 路牙抬升高度；地形基点在该侧同样抬升 0.2 m。</summary>
    const float KerbHeight = 0.2f;

    /// <summary>车道线贴花相对路面的抬升量，避免共面 z-fighting。</summary>
    const float LineDecalLift = 0.02f;

    static void AppendLineSlice(
        MeshAccumulator acc,
        Vector3 thisPos,
        Vector3 right,
        int columnIndex,
        float vStep,
        float lateralOffsetDelta,
        float leftHeight,
        float rightHeight,
        IReadOnlyList<RoadLineStrip> strips) {
        // 标线是贴花：整体抬高 2 cm，避免与路面/中央带/人行道共面时被后绘制的网格遮住。
        var lift = Vector3.Up * LineDecalLift;
        for (int s = 0; s < strips.Count; s++) {
            var strip = strips[s];
            float v = columnIndex * vStep * strip.VScale;
            float lateral = strip.LateralOffset + lateralOffsetDelta;
            float leftLateral = lateral - strip.HalfWidth;
            float rightLateral = lateral + strip.HalfWidth;
            float leftY = leftLateral < 0f ? leftHeight : rightHeight;
            float rightY = rightLateral < 0f ? leftHeight : rightHeight;
            acc.Add(thisPos + leftLateral * right + new Vector3(0f, leftY, 0f) + lift);
            acc.Add(thisPos + rightLateral * right + new Vector3(0f, rightY, 0f) + lift);
            acc.AddUv(new Vector2(strip.U0, v));
            acc.AddUv(new Vector2(strip.U1, v));
        }
    }

    /// <summary>相邻段 roadOffset（仅用于跨段宽度平滑）；无相邻道路或同 roadNum 时返回本段值。</summary>
    static float ResolveAdjacentRoadOffset(MbdFile mbd, MbdFile.Road road, bool atStart, out bool valid) {
        valid = false;
        uint mapNodeIndex = atStart ? road.startIndex : road.endIndex;
        if (mapNodeIndex >= mbd.nodes.Length) {
            return 0f;
        }

        var node = mbd.nodes[mapNodeIndex];
        uint candidate = atStart ? node.backOrigin : node.thisOrigin;
        if (candidate >= mbd.originCount || mbd.origins[candidate] is not MbdFile.Road other) {
            return 0f;
        }

        bool connects = atStart
            ? other.endIndex == road.startIndex
            : other.startIndex == road.endIndex;
        if (!connects || other.roadNum == road.roadNum) {
            return 0f;
        }

        float otherOffset = RoadDefLoader.GetLook(other.roadNum).roadOffset;
        float ownOffset = RoadDefLoader.GetLook(road.roadNum).roadOffset;
        if (otherOffset <= 0f || ownOffset <= 0f) {
            return 0f;
        }

        valid = true;
        return otherOffset;
    }

    /// <summary>相邻的同向道路段（仅用于地形基点差扇形过渡）。</summary>
    static MbdFile.Road? ResolveAdjacentRoad(MbdFile mbd, MbdFile.Road road, bool atStart) {
        uint mapNodeIndex = atStart ? road.startIndex : road.endIndex;
        if (mapNodeIndex >= mbd.nodes.Length) {
            return null;
        }

        var node = mbd.nodes[mapNodeIndex];
        uint candidate = atStart ? node.backOrigin : node.thisOrigin;
        if (candidate >= mbd.originCount || mbd.origins[candidate] is not MbdFile.Road other) {
            return null;
        }

        bool connects = atStart
            ? other.endIndex == road.startIndex
            : other.startIndex == road.endIndex;
        return connects ? other : null;
    }

    /// <summary>
    /// 某段端点一侧的地形基点横向距离 = roadSize + roadOffset + 1（路缘）
    /// + CityRoad 人行道宽。用于计算后向邻段/本段的外缘差。
    /// </summary>
    static float ResolveSideBaseDistance(MbdFile.Road road, bool isLeft) {
        var look = RoadDefLoader.GetLook(road.roadNum);
        bool cityRoad = GameFlags.GetFlag(road.flag, (uint)MbdFile.Road.Flag.CityRoad);
        float distance = look.roadSize + look.roadOffset + KerbHorizontalReach;
        if (cityRoad) {
            distance += isLeft ? road.SidewalkWidthL : road.SidewalkWidthR;
        }

        return distance;
    }

    /// <summary>
    /// 原版 desc+0x38/0x3c/0x48（标志 desc+0x32）的后向邻段 roadOffset 逐列插值：
    /// 列 0 = 邻段值，末列 = 本段值，中间线性；无前向插值。
    /// </summary>
    static float ResolveColumnRoadOffset(
        int columnIndex,
        int segmentColumns,
        float ownOffset,
        float prevOffset,
        bool hasPrev) {
        if (!hasPrev || segmentColumns <= 0) {
            return ownOffset;
        }

        if (columnIndex >= segmentColumns) {
            return ownOffset;
        }

        float t = columnIndex / (float)segmentColumns;
        return prevOffset + (ownOffset - prevOffset) * t;
    }

    /// <summary>
    /// Per-column vertical offset (metres) from the 0.01 * RoadData.height field:
    /// the backward neighbour's value at column 0, this road's value at the last column.
    /// </summary>
    static float ResolveColumnHeightOffset(
        int columnIndex,
        int segmentColumns,
        float own,
        float previous,
        bool hasPrevious) {
        if (!hasPrevious || segmentColumns <= 0 || columnIndex >= segmentColumns) {
            return own;
        }

        float t = columnIndex / (float)segmentColumns;
        return previous + (own - previous) * t;
    }

    static void ConnectLineStrip(MeshAccumulator acc, int index, int stripCount, int stripIndex) {
        int cur = index * stripCount * 2 + stripIndex * 2;
        int prev = cur - stripCount * 2;
        AddQuadStrip(acc, prev, prev + 1, cur, cur + 1);
    }

    /// <summary>
    /// CityRoad 路缘：原版是「平段 0.5 m → 竖直抬高 0.2 m → 平段 0.5 m」的直角路缘，
    /// 不是单段斜面。每侧输出 4 个顶点（路面边缘/竖脚/竖顶/人行道内缘），
    /// offset 最终停在抬高后的人行道内缘。
    /// </summary>
    static void AppendKerbSlice(
        MeshAccumulator acc,
        Vector3 thisPos,
        ref Vector3 offset,
        Vector3 right,
        float vCoord,
        bool isLeft) {
        float sign = isLeft ? -1f : 1f;
        acc.Add(thisPos + offset);
        acc.AddUv(new Vector2(1f, vCoord));

        // 平段 1（路面同高）：占贴图横向 1/3
        offset += sign * 0.5f * right;
        acc.Add(thisPos + offset);
        acc.AddUv(new Vector2(0.5826f, vCoord));

        // 竖直面：单独占贴图横向 1/3（完整展开，不压缩）
        offset += 0.2f * Vector3.Up;
        acc.Add(thisPos + offset);
        acc.AddUv(new Vector2(0.4166f, vCoord));

        // 平段 2（人行道同高）：占贴图横向最后 1/3
        offset += sign * 0.5f * right;
        acc.Add(thisPos + offset);
        acc.AddUv(new Vector2(0f, vCoord));
    }

    static void AppendRailingSegment(
        MeshAccumulator acc,
        ushort railNum,
        short railOffsetRaw,
        float segmentLength,
        uint segmentNum,
        int segmentIndex,
        RailingSegmentRole role,
        bool useCenterOffset,
        float centerOffset,
        Vector3 p0,
        Vector3 p1,
        Vector3 c1,
        Vector3 c2,
        Vector3 startDir,
        Vector3 endDir,
        bool flipX,
        bool mirrorTemplateX) {
        var template = RailingDefLoader.GetTemplate(railNum);
        if (template == null) {
            return;
        }

        bool use5mScale = segmentLength <= 7.5f;
        var meshTemplate = RailingDefLoader.ResolveVisualMesh(template, use5mScale, role);
        if (meshTemplate == null) {
            return;
        }

        float railOffset = railOffsetRaw / 100f;
        float templateLength = meshTemplate.LengthZ;
        int vertBase = acc.VertexCount;

        float segmentStartT = segmentIndex / (float)segmentNum;
        float segmentEndT = Math.Clamp((segmentIndex + 1) / (float)segmentNum, 0f, 1f);
        Vector3 columnStartPos = CurvePoint(p0, p1, c1, c2, startDir, endDir, segmentStartT);
        Vector3 columnEndPos = CurvePoint(p0, p1, c1, c2, startDir, endDir, segmentEndT);
        Vector3 columnStartDir = CurveForward(p0, p1, c1, c2, startDir, endDir, segmentStartT);
        Vector3 columnEndDir = CurveForward(p0, p1, c1, c2, startDir, endDir, segmentEndT);

        if (RailDebug) {
            CoreLog.Info($"[rail] o={_debugOriginIndex} seg={segmentIndex}/{segmentNum} role={role} " +
                         $"rail={railNum} scale={(use5mScale ? 5 : 15)} flipX={flipX} " +
                         $"verts={meshTemplate.Vertices.Length} len={templateLength:F4} minz={meshTemplate.MinZ:F4} " +
                         $"seglen={segmentLength:F4} t0={segmentStartT:F6} t1={segmentEndT:F6} " +
                         $"so=({_debugStartPos.X:F4},{_debugStartPos.Y:F4},{_debugStartPos.Z:F4}) " +
                         $"off={railOffset:F3} center={(useCenterOffset ? centerOffset : 0f):F3} " +
                         $"p0=({p0.X:F4},{p0.Y:F4},{p0.Z:F4}) p1=({p1.X:F4},{p1.Y:F4},{p1.Z:F4}) " +
                         $"c1=({c1.X:F4},{c1.Y:F4},{c1.Z:F4}) c2=({c2.X:F4},{c2.Y:F4},{c2.Z:F4}) " +
                         $"sd=({startDir.X:F5},{startDir.Y:F5},{startDir.Z:F5}) ed=({endDir.X:F5},{endDir.Y:F5},{endDir.Z:F5}) " +
                         $"csp=({columnStartPos.X:F4},{columnStartPos.Y:F4},{columnStartPos.Z:F4}) " +
                         $"cep=({columnEndPos.X:F4},{columnEndPos.Y:F4},{columnEndPos.Z:F4})");
        }

        // 原版护栏件放置（R8_1..R8_4 顶点级验证，最大偏差 0.12 mm）：每件覆盖一段道路，件内顶点不是沿
        // 贝塞尔曲线逐点求值，而是在**该段两端道路列之间线性插值**：
        //   位置 pos = lerp(colStartPos, colEndPos, progress)
        //   方向 fwd = lerp(colStartDir, colEndDir, progress)（**不归一化**，长度 < 1，弯道处横断面按该
        //   长度收缩；10 m railOffset 也沿这条未归一的 right 施加，否则弯道外侧会差到 12 cm）
        //   up 取归一化后的竖直正交基（直线段为 (0,-1,0)，与模板 +Y 镜像配合后世界 Y 不缩放）
        // 直线段两者重合，所以旧实现只在弯道上有偏差。
        Vector3 lastRight = ComputeRight(columnStartDir);
        float sideSign = flipX ? 1f : -1f;
        float lateralOffset = useCenterOffset ? centerOffset + railOffset : railOffset;

        for (int j = 0; j < meshTemplate.Vertices.Length; j++) {
            var templateVert = meshTemplate.Vertices[j];
            float vertexProgress = (templateVert.z - meshTemplate.MinZ) / templateLength;

            var curvePos = columnStartPos + (columnEndPos - columnStartPos) * vertexProgress;
            var dirLerp = columnStartDir + (columnEndDir - columnStartDir) * vertexProgress;
            var flatDir = new Vector3(dirLerp.X, 0f, dirLerp.Z);
            Vector3 curveRight;
            if (flatDir.LengthSquared() < 1e-8f) {
                curveRight = lastRight;
            } else {
                // 未归一化：长度 = |flatDir|，与道路列方向的线性插值一致
                curveRight = new Vector3(-flatDir.Z, 0f, flatDir.X);
                lastRight = curveRight;
            }

            var rightUnit = curveRight.LengthSquared() > 1e-8f ? curveRight.Normalized() : Vector3.Right;
            var fwdUnit = dirLerp.LengthSquared() > 1e-8f ? dirLerp.Normalized() : rightUnit.Cross(Vector3.Up);
            var curveUp = fwdUnit.Cross(rightUnit);
            if (curveUp.LengthSquared() < 1e-12f) {
                curveUp = Vector3.Up;
            } else {
                curveUp = curveUp.Normalized();
            }

            var axisX = flipX ? -curveRight : curveRight;

            // 有路面与仅地形使用的模板朝向不同：有路面需 X 镜像，仅地形保持原始 X
            float templateX = mirrorTemplateX ? -templateVert.x : templateVert.x;
            var localVert = new Vector3(templateX, -templateVert.y, 0f);
            var worldVert = axisX * localVert.X + curveUp * localVert.Y;
            // Godot ComputeRight 与 Unity curveRight 反向：左侧用负偏移，右侧用正偏移
            worldVert += curvePos + sideSign * lateralOffset * curveRight;

            acc.Add(worldVert);
            acc.AddUv(new Vector2(meshTemplate.Uvs[j].x, -meshTemplate.Uvs[j].y));
        }

        for (int j = 0; j < meshTemplate.Triangles.Length; j += 3) {
            int v0 = meshTemplate.Triangles[j] + vertBase;
            int v1 = meshTemplate.Triangles[j + 1] + vertBase;
            int v2 = meshTemplate.Triangles[j + 2] + vertBase;
            bool flipWinding = flipX ^ mirrorTemplateX;
            if (flipWinding) {
                AddTriangleCw(acc, v0, v2, v1);
            } else {
                AddTriangleCw(acc, v0, v1, v2);
            }
        }
    }

    /// <summary>Decal overlay surface without collision (e.g. road line markings).</summary>
    static void AddSurfaceOnly(Node3D root, string name, MeshAccumulator acc, string? matPath) {
        var mesh = acc.BuildArrayMesh();
        var meshInstance = new MeshInstance3D {
            Name = name,
            Mesh = mesh,
            GIMode = GeometryInstance3D.GIModeEnum.Static,
        };
        ApplyMaterial(meshInstance, matPath);
        root.AddChild(meshInstance);
    }

    /// <summary>在道路根下直接挂 MeshInstance3D（与旧版 CreateMeshInstance 命名一致）+ 碰撞体兄弟节点。</summary>
    static void AddSurfaceWithCollision(Node3D root, string name, MeshAccumulator acc, string? matPath, uint collisionLayer) {
        var mesh = acc.BuildArrayMesh();
        var meshInstance = new MeshInstance3D {
            Name = name,
            Mesh = mesh,
            GIMode = GeometryInstance3D.GIModeEnum.Static,
        };
        ApplyMaterial(meshInstance, matPath);
        root.AddChild(meshInstance);
        root.AddChild(RoadCollisionBuilder.CreateStaticBody(mesh, collisionLayer, name + "_col"));
    }

    static void ApplyMaterial(MeshInstance3D meshInstance, string? matPath) {
        if (!string.IsNullOrEmpty(matPath)) {
            try {
                meshInstance.MaterialOverride = MatMaterialFactory.Create(Cache.LoadMat(matPath));
                return;
            } catch (Exception e) {
                CoreLog.Warn($"材质加载失败 path={matPath}: {e.Message}");
            }
        }
        meshInstance.MaterialOverride = new StandardMaterial3D {
            AlbedoColor = new Color(0.5f, 0.5f, 0.5f),
        };
    }

    /// <summary>横跨型条带（单向路面、中央隔离带）：prev(a,b) → cur(c,d)。</summary>
    static void ConnectRoadStrip(MeshAccumulator acc, int index) {
        int cur = index * 2;
        int prev = cur - 2;
        AddQuadStrip(acc, prev, prev + 1, cur, cur + 1);
    }

    static void ConnectSidewalkLeft(MeshAccumulator acc, int index) {
        int cur = index * 2;
        int prev = cur - 2;
        acc.AddTriangle(cur, prev, cur + 1);
        acc.AddTriangle(cur + 1, prev, prev + 1);
    }

    static void ConnectSidewalkRight(MeshAccumulator acc, int index) {
        int cur = index * 2;
        int prev = cur - 2;
        acc.AddTriangle(cur, cur + 1, prev);
        acc.AddTriangle(cur + 1, prev + 1, prev);
    }

    static void ConnectCenterStrip(MeshAccumulator acc, int index) => ConnectRoadStrip(acc, index);

    /// <summary>路缘条带：每截面 8 个顶点（左 4：路面缘/竖脚/竖顶/人行道缘，右 4 同）。</summary>
    static void ConnectKerbStrip(MeshAccumulator acc, int index) {
        int cur = index * 8;
        int prev = cur - 8;
        for (int p = 0; p < 3; p++) {
            acc.AddTriangle(cur + p, prev + p, prev + p + 1);
            acc.AddTriangle(cur + p, prev + p + 1, cur + p + 1);
        }

        for (int p = 0; p < 3; p++) {
            int a = 4 + p;
            acc.AddTriangle(cur + a + 1, prev + a + 1, prev + a);
            acc.AddTriangle(cur + a + 1, prev + a, cur + a);
        }
    }

    static void ConnectLeftLane(MeshAccumulator acc, int index) {
        int cur = index * 4;
        int prev = cur - 4;
        // Unity Bezier.cs 左车道索引，与横跨型 AddQuadStrip 不同
        acc.AddTriangle(cur, prev, prev + 1);
        acc.AddTriangle(cur, prev + 1, cur + 1);
    }

    static void ConnectRightLane(MeshAccumulator acc, int index) {
        int cur = index * 4;
        int prev = cur - 4;
        acc.AddTriangle(cur + 3, prev + 3, prev + 2);
        acc.AddTriangle(cur + 3, prev + 2, cur + 2);
    }

    /// <summary>横跨型条带（中心/单向）：a,b 为上一截面，c,d 为当前截面。</summary>
    static void AddQuadStrip(MeshAccumulator acc, int a, int b, int c, int d) {
        acc.AddTriangle(a, c, d);
        acc.AddTriangle(a, d, b);
    }

    /// <summary>沿道路两侧的纵向条带（左右车道），绕序与横跨型相反。</summary>
    static void AddQuadStripMirrored(MeshAccumulator acc, int a, int b, int c, int d) {
        acc.AddTriangle(a, d, c);
        acc.AddTriangle(a, b, d);
    }

    static void AddQuad(MeshAccumulator acc, int a, int b, int c, int d) {
        AddQuadStrip(acc, a, b, c, d);
    }

    /// <summary>Unity 三角形索引 → Godot CCW 正面。</summary>
    static void AddTriangleCw(MeshAccumulator acc, int a, int b, int c) {
        acc.AddTriangle(a, c, b);
    }

    static Vector3 CubicBezier(Vector3 p0, Vector3 p1, Vector3 c1, Vector3 c2, float t) {
        float u = 1f - t;
        return u * u * u * p0 + 3f * t * u * u * c1 + 3f * t * t * u * c2 + t * t * t * p1;
    }

    /// <summary>
    /// 道路列位置（列号 i → t = i / segmentNum）。端点列直接取 MBD 节点位置，与道路/人行道网格
    /// 的列取值完全一致，护栏件因此和路缘、路面对齐。
    /// </summary>
    static Vector3 CurvePoint(Vector3 p0, Vector3 p1, Vector3 c1, Vector3 c2, Vector3 startDir, Vector3 endDir, float t) {
        if (t <= 0f) {
            return p0;
        }

        if (t >= 1f) {
            return p1;
        }

        return CubicBezier(p0, p1, c1, c2, t);
    }

    /// <summary>道路列方向（端点列用 MBD 节点方向，与道路网格列一致）。</summary>
    static Vector3 CurveForward(Vector3 p0, Vector3 p1, Vector3 c1, Vector3 c2, Vector3 startDir, Vector3 endDir, float t) {
        if (t <= 0f) {
            return startDir;
        }

        if (t >= 1f) {
            return endDir;
        }

        return CubicBezierTangent(p0, p1, c1, c2, t);
    }

    static Vector3 CubicBezierTangent(Vector3 p0, Vector3 p1, Vector3 c1, Vector3 c2, float t) {
        float u = 1f - t;
        var tan = -3f * u * u * p0 + 3f * (u * u - 2f * t * u) * c1 + 3f * (2f * t * u - t * t) * c2 + 3f * t * t * p1;
        return tan.LengthSquared() > 1e-8f ? tan.Normalized() : Vector3.Forward;
    }

    static Vector3 ComputeRight(Vector3 fwd) {
        var flat = new Vector3(fwd.X, 0f, fwd.Z);
        if (flat.LengthSquared() < 1e-8f) {
            return Vector3.Right;
        }
        flat = flat.Normalized();
        return new Vector3(-flat.Z, 0f, flat.X);
    }
}



