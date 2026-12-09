using BusDriver.Core;
using BusDriver.Core.fs;
using BusDriver.Core.terrain;

namespace BusDriver.Smoke;

static class RoadOriginProbe {
    public static void Run(MbdFile mbd, uint originIndex) {
        if (originIndex >= mbd.originCount || mbd.origins[originIndex] is not MbdFile.Road road) {
            Console.WriteLine($"origin {originIndex}: not a road");
            return;
        }

        TerrainDefLoader.EnsureLoaded();
        RoadDefLoader.EnsureLoaded();

        var look = RoadDefLoader.GetLook(road.roadNum);
        uint segmentNum = (uint)TerrainColumnLayout.ComputeSegmentCount(road);

        Console.WriteLine($"=== Road origin {originIndex} ===");
        Console.WriteLine($"roadNum={road.roadNum} look={look.name} mat={road.matNum} tangent={road.tangent:F2} seg={segmentNum}");
        Console.WriteLine($"flag=0x{road.flag:X8} centerNum={road.centerNum}");
        Console.WriteLine($"nodes start={road.startIndex} end={road.endIndex}");
        if (road.startIndex < mbd.nodes.Length && road.endIndex < mbd.nodes.Length) {
            var start = mbd.nodes[road.startIndex];
            var end = mbd.nodes[road.endIndex];
            Console.WriteLine(
                $"startPos=({start.position.x:F2},{start.position.y:F2},{start.position.z:F2}) " +
                $"startDir=({start.direction.x:F3},{start.direction.y:F3},{start.direction.z:F3})");
            Console.WriteLine(
                $"endPos=({end.position.x:F2},{end.position.y:F2},{end.position.z:F2}) " +
                $"endDir=({end.direction.x:F3},{end.direction.y:F3},{end.direction.z:F3})");
        }
        Console.WriteLine($"CityRoad={GameFlags.GetFlag(road.flag, (uint)MbdFile.Road.Flag.CityRoad)} " +
                          $"HalfRoadStep={GameFlags.GetFlag(road.flag, (uint)MbdFile.Road.Flag.HalfRoadStep)} " +
                          $"Terrain={GameFlags.GetFlag(road.flag, (uint)MbdFile.Road.Flag.Terrain)}");

        DumpSide("LEFT", road.dataLeft, road.flag, isLeft: true);
        DumpSide("RIGHT", road.dataRight, road.flag, isLeft: false);

        var prev = RoadTerrainAdjacency.GetBackwardSide(mbd, road, isLeft: true);
        var next = RoadTerrainAdjacency.GetForwardSide(mbd, road, isLeft: true);
        string previousDetails = prev.IsValid
            ? $"coef={prev.Coef:F3} quad={prev.RowCount} prefab={prev.IsPrefab}"
            : "none";
        Console.WriteLine($"adjacency L: back={prev.OriginIndex} valid={prev.IsValid} {previousDetails} fwd={next.OriginIndex} valid={next.IsValid}");

        int linkedL = TerrainRowLayout.ResolveRowCount(road.dataLeft.terrQuad);
        int linkedR = TerrainRowLayout.ResolveRowCount(road.dataRight.terrQuad);
        Console.WriteLine($"linkedRows L={linkedL} R={linkedR}");

        if (prev.IsValid && road.dataLeft.terrQuad > 0) {
            DumpTransition("LEFT", road.dataLeft, prev, road.flag, isLeft: true,
                rowCount: linkedL, segmentColumns: (int)segmentNum);
        }
    }

    static void DumpTransition(
        string label,
        MbdFile.RoadData current,
        RoadTerrainAdjacency.SideTerrain prev,
        uint flag,
        bool isLeft,
        int rowCount,
        int segmentColumns) {
        var curProfile = TerrainDefLoader.GetProfile(current.terrType);
        var prevProfile = prev.Profile;
        int trans = TerrainTransitionResolver.GetTransitionColumns(flag, isLeft);
        int lastColumn = Math.Min(trans, segmentColumns);
        Console.WriteLine(
            $"  {label} backward transition cols 0..{lastColumn} (width {trans}, segmentColumns {segmentColumns}, " +
            $"row2 height):");
        for (int col = 0; col <= lastColumn; col++) {
            float hf = TerrainTransitionResolver.GetBackwardHeightFactor(col, trans);
            float lf = TerrainTransitionResolver.GetBackwardLateralFactor(col, trans);
            var rows = TerrainStripSampler.SampleCrossSection(
                curProfile,
                current.terrCoef,
                rowCount,
                0f,
                TerrainNoiseLevel.Percent0,
                TerrainCrossSectionFrame.None,
                prevProfile,
                prev.Coef,
                hf,
                lf,
                blendHeightOffsetMeters: 0f,
                prev.RowCount);
            float h = rows.Length > 1 ? rows[1].HeightY : 0f;
            float coef = TerrainTransitionBlend.LerpCoef(prev.Coef, current.terrCoef, hf);
            Console.WriteLine($"    col={col} h={hf:F3} lat={lf:F3} coef~{coef:F3} row2h={h:F2}");
        }
    }

    static void DumpSide(string label, MbdFile.RoadData side, uint flag, bool isLeft) {
        var profile = TerrainDefLoader.GetProfile(side.terrType);
        int trans = TerrainTransitionResolver.GetTransitionColumns(flag, isLeft);
        int rows = side.terrQuad;

        Console.WriteLine($"-- {label} --");
        Console.WriteLine($"  terrQuad={side.terrQuad} terrType={side.terrType} profile={profile.name} coef={side.terrCoef:F3}");
        Console.WriteLine($"  terrMat={side.terrMatNum} height={side.height} sidewalk={side.sidewalk}");
        Console.WriteLine($"  transitionCols={trans} noise={TerrainNoiseSampler.Resolve(flag, isLeft)} " +
                          $"noiseScale={TerrainNoiseSampler.GetScale(TerrainNoiseSampler.Resolve(flag, isLeft)):F2}");

        Console.Write("  profile.height:");
        foreach (float h in profile.height) {
            Console.Write($" {h:F2}");
        }

        Console.WriteLine();
        Console.Write("  profile.step:");
        foreach (float s in profile.step) {
            Console.Write($" {s:F2}");
        }

        Console.WriteLine();
        Console.WriteLine("  rows | stepLat | rowSeqLat | height*coef");
        float stepCum = 0f;
        for (int j = 1; j <= rows; j++) {
            stepCum += profile.step.Length > 0
                ? profile.step[Math.Min(j - 1, profile.step.Length - 1)]
                : 0f;
            float rowLat = TerrainRowLayout.GetLateralOffset(profile, j);
            float h = TerrainRowLayout.GetProfileHeight(profile, j) * side.terrCoef;
            Console.WriteLine($"  {j,4} | {stepCum,7:F2} | {rowLat,9:F2} | {h:F2}");
        }

        float inferSize = TerrainRowLayout.InferSizeFromRowCount(rows);
        Console.WriteLine($"  inferSizeFromQuad={inferSize:F1}m CalculateQuadRows(infer)={TerrainRowLayout.CalculateQuadRows(inferSize)}");
    }
}
