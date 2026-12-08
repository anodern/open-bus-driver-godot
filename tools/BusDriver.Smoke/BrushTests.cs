using System;
using System.Collections.Generic;
using BusDriver.Core;
using BusDriver.Core.fs;
using BusDriver.Core.terrain;

namespace BusDriver.Smoke;

/// <summary>stamp.def/.btf 解析与地形 brush 栅格化回归。</summary>
static class BrushTests {
    static int _checks;
    static int _failures;

    public static int Run(string? basePath = null) {
        _checks = 0;
        _failures = 0;

        RunSynthetic();
        RunLoaderAndBus1(basePath);

        Console.WriteLine(_failures == 0
            ? $"BrushTests: PASS ({_checks} checks)"
            : $"BrushTests: FAIL ({_failures} failures / {_checks} checks)");
        return _failures == 0 ? 0 : 1;
    }

    static void RunSynthetic() {
        StampTemplate threeByThree = Template("3x3", 3, 3, [
            1, 3, 2,
            5, 15, 10,
            4, 12, 8,
        ]);
        StampTemplate oneOpaque = Template("1x1 opaque", 1, 1, [15]);
        StampTemplate oneFeather = Template("1x1 feather", 1, 1, [5]);
        StampTemplate oneZero = Template("1x1 zero", 1, 1, [0]);
        StampTemplate oneMask14 = Template("1x1 mask14", 1, 1, [14]);
        StampTemplate twoByTwo = Template("2x2", 2, 2, [1, 2, 4, 8]);
        StampTemplate?[] stamps = [threeByThree, oneOpaque, oneFeather, oneZero, oneMask14, twoByTwo];

        // 右侧：3x3 以 (t=2, row=1) 为中心 → 覆盖列 1..3、行 0..2。
        var rightRoad = Road(Brush(3, 0, t: 2, n: 2));
        BrushRasterResult right = Rasterize(rightRoad, isLeft: false, columns: 6, rows: 5, stamps, baseMaterial: 1);
        Check(right.Stats.Applied == 1, "right applied");
        Check(right.Stats.Clipped == 0, "right not clipped");
        Check(right.Stats.Ignored == 0, "right not ignored");
        Check(right.Stats.StampedCells == 9, "right stamps 9 cells");
        Check(right.Stats.OpaqueCells == 1, "right opaque count");
        Check(right.Stats.FeatheredCells == 8, "right feather count");
        Check(right.GetCell(0, 1).Mask == 1, "right top-left mask");
        Check(right.GetCell(1, 1).Mask == 5, "right middle-left mask");
        Check(right.GetCell(1, 2).Mask == 15, "right center mask");
        Check(right.GetCell(1, 2).MaterialIndex == 3, "right material");
        Check(right.GetCell(0, 0).Mask == 0, "right base cell untouched");
        Check(right.GetCell(0, 0).MaterialIndex == 1, "right base material");

        // 左侧：n=-2 → row=1。
        var leftRoad = Road(Brush(4, 0, t: 2, n: -2));
        BrushRasterResult left = Rasterize(leftRoad, isLeft: true, columns: 6, rows: 5, stamps, baseMaterial: 1);
        Check(left.Stats.Applied == 1, "left applied");
        Check(left.GetCell(0, 1).Mask == 1, "left uses positive row");
        Check(left.GetCell(0, 1).MaterialIndex == 4, "left material");

        // 侧别不匹配。
        BrushRasterResult wrongSide = Rasterize(
            Road(Brush(3, 0, t: 2, n: -2)), isLeft: false, columns: 6, rows: 5, stamps, baseMaterial: 1);
        Check(wrongSide.Stats.RecordsForSide == 0, "wrong side skipped");
        Check(wrongSide.Stats.StampedCells == 0, "wrong side no stamps");

        BrushRasterResult zeroSide = Rasterize(
            Road(Brush(3, 0, t: 2, n: 0)), isLeft: false, columns: 6, rows: 5, stamps, baseMaterial: 1);
        Check(zeroSide.Stats.RecordsForSide == 0, "n=0 matches no side");

        // 0 格 = 不画，但仍算 footprint。
        BrushRasterResult zero = Rasterize(
            Road(Brush(3, 3, t: 0, n: 1)), isLeft: false, columns: 4, rows: 2, stamps, baseMaterial: 1);
        Check(zero.Stats.Applied == 1, "zero cell applied footprint");
        Check(zero.Stats.ZeroCells == 1, "zero cell counted");
        Check(zero.Stats.StampedCells == 0, "zero cell leaves base");

        // 15 实心 / 1..14 掩码原样保留。
        BrushRasterResult opaque = Rasterize(
            Road(Brush(3, 1, t: 0, n: 1)), isLeft: false, columns: 4, rows: 2, stamps, baseMaterial: 1);
        Check(opaque.GetCell(0, 0).Mask == 15, "opaque mask preserved");
        Check(opaque.GetCell(0, 0).IsOpaque, "opaque flag");
        Check(!opaque.GetCell(0, 0).IsFeathered, "opaque not feathered");

        BrushRasterResult feather = Rasterize(
            Road(Brush(3, 2, t: 0, n: 1)), isLeft: false, columns: 4, rows: 2, stamps, baseMaterial: 1);
        Check(feather.GetCell(0, 0).Mask == 5, "feather mask preserved");
        Check(feather.GetCell(0, 0).IsFeathered, "feather flag");

        BrushRasterResult mask14 = Rasterize(
            Road(Brush(3, 4, t: 0, n: 1)), isLeft: false, columns: 4, rows: 2, stamps, baseMaterial: 1);
        Check(mask14.GetCell(0, 0).Mask == 14, "mask 14 preserved");

        // 左裁剪：t=0、宽 3 → start=-1，可见列 0..1（模板 x=1..2）。
        BrushRasterResult clipLeft = Rasterize(
            Road(Brush(3, 0, t: 0, n: 2)), isLeft: false, columns: 5, rows: 5, stamps, baseMaterial: 1);
        Check(clipLeft.Stats.Clipped == 1, "left clip counted");
        Check(clipLeft.Stats.Applied == 0, "left clip not applied");
        Check(clipLeft.GetCell(0, 0).Mask == 3, "left clip samples template x=1");
        Check(clipLeft.GetCell(0, 1).Mask == 2, "left clip samples template x=2");

        // 右裁剪：t=4、宽 3 → start=3，可见列 3..4。
        BrushRasterResult clipRight = Rasterize(
            Road(Brush(3, 0, t: 4, n: 2)), isLeft: false, columns: 5, rows: 5, stamps, baseMaterial: 1);
        Check(clipRight.Stats.Clipped == 1, "right clip counted");
        Check(clipRight.GetCell(0, 3).Mask == 1, "right clip samples template x=0");
        Check(clipRight.GetCell(0, 4).Mask == 3, "right clip samples template x=1");

        // 行裁剪：n=1、高 3 → startRow=-1。
        BrushRasterResult clipRow = Rasterize(
            Road(Brush(3, 0, t: 2, n: 1)), isLeft: false, columns: 6, rows: 5, stamps, baseMaterial: 1);
        Check(clipRow.Stats.Clipped == 1, "row clip counted");
        Check(clipRow.GetCell(0, 1).Mask == 5, "row clip samples template row1");

        // 完全越界。
        BrushRasterResult ignored = Rasterize(
            Road(Brush(3, 0, t: 20, n: 2)), isLeft: false, columns: 6, rows: 5, stamps, baseMaterial: 1);
        Check(ignored.Stats.Ignored == 1, "far stamp ignored");
        Check(ignored.Stats.Applied == 0 && ignored.Stats.Clipped == 0, "ignored not applied/clipped");

        BrushRasterResult negativeT = Rasterize(
            Road(Brush(3, 0, t: -2, n: 2)), isLeft: false, columns: 6, rows: 5, stamps, baseMaterial: 1);
        Check(negativeT.Stats.Ignored == 1, "negative t ignored");

        // 后写覆盖先写。
        var overlapRoad = Road(
            Brush(3, 0, t: 2, n: 2),
            Brush(4, 1, t: 2, n: 2));
        BrushRasterResult overlap = Rasterize(overlapRoad, isLeft: false, columns: 6, rows: 5, stamps, baseMaterial: 1);
        Check(overlap.GetCell(1, 2).MaterialIndex == 4, "later brush material wins");
        Check(overlap.GetCell(1, 2).Mask == 15, "later brush mask wins");
        Check(overlap.GetCell(0, 1).MaterialIndex == 3, "earlier brush cells remain");

        // 偶/奇宽度中心对齐：宽 2 → t - 1；宽 3 → t - 1。
        BrushRasterResult wideEven = Rasterize(
            Road(Brush(3, 5, t: 2, n: 2)), isLeft: false, columns: 6, rows: 3, stamps, baseMaterial: 1);
        Check(wideEven.GetCell(0, 1).Mask == 1, "even width starts at t-1");
        Check(wideEven.GetCell(0, 2).Mask == 2, "even width second column");

        // terrain-only 不处理左侧。
        var terrainOnly = Road(Brush(3, 0, t: 2, n: -2));
        terrainOnly.flag = (uint)MbdFile.Road.Flag.Terrain;
        BrushRasterResult terrainOnlyLeft = Rasterize(
            terrainOnly, isLeft: true, columns: 6, rows: 5, stamps, baseMaterial: 1);
        Check(terrainOnlyLeft.Stats.RecordsForSide == 0, "terrain-only left skipped");
        Check(terrainOnlyLeft.Stats.StampedCells == 0, "terrain-only left no stamps");

        // 无效模板 / 无效材质。
        BrushRasterResult invalidStamp = Rasterize(
            Road(Brush(3, 9, t: 0, n: 1)), isLeft: false, columns: 4, rows: 2, stamps, baseMaterial: 1);
        Check(invalidStamp.Stats.InvalidStamp == 1, "invalid stamp counted");
        Check(invalidStamp.Stats.Ignored == 1, "invalid stamp ignored");
        Check(invalidStamp.Stats.StampedCells == 0, "invalid stamp draws nothing");

        BrushRasterResult invalidMaterial = Rasterize(
            Road(Brush(99, 1, t: 0, n: 1)), isLeft: false, columns: 4, rows: 2, stamps,
            baseMaterial: 1, materialCount: 3);
        Check(invalidMaterial.Stats.InvalidMaterial == 1, "invalid material counted");
        Check(invalidMaterial.GetCell(0, 0).MaterialIndex == 1, "invalid material falls back");

        // 空网格。
        BrushRasterResult empty = Rasterize(
            Road(Brush(3, 0, t: 0, n: 1)), isLeft: false, columns: 0, rows: 0, stamps, baseMaterial: 1);
        Check(empty.Stats.StampedCells == 0, "empty grid no stamps");
        Check(empty.Cells.GetLength(0) == 0 && empty.Cells.GetLength(1) == 0, "empty grid shape");

        // 多记录 footprint 统计。
        var statsRoad = Road(
            Brush(3, 1, t: 0, n: 1),
            Brush(3, 1, t: 2, n: 1),
            Brush(3, 1, t: 20, n: 1));
        BrushRasterResult stats = Rasterize(statsRoad, isLeft: false, columns: 4, rows: 2, stamps, baseMaterial: 1);
        Check(stats.Stats.Applied == 2, "stats applied");
        Check(stats.Stats.Ignored == 1, "stats ignored");
        Check(stats.Stats.Clipped == 0, "stats clipped");
        Check(stats.Stats.TotalRecords == 3, "stats total records");
    }

    static void RunLoaderAndBus1(string? basePath) {
        GamePaths.MountGameData(basePath);
        if (!GamePaths.ValidateBase(out _)) {
            Console.WriteLine("BrushTests: stamp.def/bus1 SKIP (no base mounted)");
            return;
        }

        StampDefLoader.ResetForTests();
        TerrainDefLoader.ResetForTests();

        Check(StampDefLoader.Count == 13, "stamp.def count 13");
        Check(StampDefLoader.InvalidTemplateCount == 0, "stamp.def no invalid templates");
        Check(TerrainDefLoader.MaterialCount == 32, "terrain.def material count 32");
        if (StampDefLoader.Count != 13) {
            Console.WriteLine("BrushTests: stamp.def golden SKIP (unexpected template count)");
            return;
        }

        Check(StampDefLoader.TryGet(0, out StampTemplate t0), "stamp0 exists");
        Check(t0.Width == 3 && t0.Height == 3, "stamp0 3x3");
        Check(t0.GetCell(0, 0) == 1 && t0.GetCell(1, 1) == 15 && t0.GetCell(2, 2) == 8,
            "stamp0 cell values");
        Check(t0.Name.Contains("3x3"), "stamp0 name");

        Check(StampDefLoader.TryGet(2, out StampTemplate t2), "stamp2 exists");
        Check(t2.Width == 10 && t2.Height == 6, "stamp2 header 10x6");
        Check(StampDefLoader.TryGet(8, out StampTemplate t8), "stamp8 exists");
        Check(t8.Width == 7 && t8.Height == 4, "stamp8 header 7x4");
        Check(StampDefLoader.TryGet(10, out StampTemplate t10), "stamp10 exists");
        Check(t10.Width == 12 && t10.Height == 5, "stamp10 header 12x5");

        Check(StampDefLoader.TryGet(11, out StampTemplate t11), "stamp11 exists");
        Check(t11.Width == 1 && t11.Height == 12, "stamp11 1x12");
        Check(AllCells(t11, 15), "stamp11 all opaque");
        Check(StampDefLoader.TryGet(12, out StampTemplate t12), "stamp12 exists");
        Check(t12.Width == 6 && t12.Height == 1, "stamp12 6x1");
        Check(AllCells(t12, 15), "stamp12 all opaque");

        Check(TerrainDefLoader.GetMaterialPath(2) != null, "material 2 path exists");
        Check(TerrainDefLoader.GetMaterialPath(31) != null, "material 31 path exists");

        MbdFile mbd;
        try {
            mbd = new MbdFile("/map/bus1.mbd");
        } catch (Exception e) {
            Console.WriteLine($"BrushTests: bus1 golden SKIP ({e.Message})");
            return;
        }

        int roads = 0;
        int roadsWith = 0;
        int records = 0;
        int applied = 0;
        int clipped = 0;
        int ignored = 0;
        int stamped = 0;
        int invalidStamp = 0;
        int invalidMaterial = 0;
        int missingMaterial = 0;

        for (uint i = 0; i < mbd.originCount; i++) {
            if (mbd.origins[i] is not MbdFile.Road road) {
                continue;
            }

            roads++;
            if (road.brushCount == 0) {
                continue;
            }

            roadsWith++;
            records += road.brushs?.Length ?? 0;
            int columns = TerrainColumnLayout.ComputeSegmentCount(road);
            if (columns <= 0) {
                continue;
            }

            for (int side = 0; side < 2; side++) {
                bool isLeft = side == 1;
                int rows = isLeft ? road.dataLeft.terrQuad : road.dataRight.terrQuad;
                int baseMaterial = isLeft ? road.dataLeft.terrMatNum : road.dataRight.terrMatNum;
                BrushRasterResult result = TerrainBrushRasterizer.Rasterize(
                    road, isLeft, columns, rows, StampDefLoader.Templates, baseMaterial,
                    TerrainDefLoader.MaterialCount);
                applied += result.Stats.Applied;
                clipped += result.Stats.Clipped;
                ignored += result.Stats.Ignored;
                invalidStamp += result.Stats.InvalidStamp;
                invalidMaterial += result.Stats.InvalidMaterial;

                for (int y = 0; y < result.Rows; y++) {
                    for (int x = 0; x < result.Columns; x++) {
                        BrushCell cell = result.GetCell(y, x);
                        if (!cell.IsStamped) {
                            continue;
                        }

                        stamped++;
                        if (TerrainDefLoader.GetMaterialPath((ushort)cell.MaterialIndex) == null) {
                            missingMaterial++;
                        }
                    }
                }
            }
        }

        Check(roads == 1216, "bus1 road count");
        Check(roadsWith == 221, "bus1 roads with brushes");
        Check(records == 1242, "bus1 brush records");
        Console.WriteLine($"  bus1 footprint: applied={applied} clipped={clipped} ignored={ignored} " +
                          $"stampedCells={stamped} invalidStamp={invalidStamp} invalidMaterial={invalidMaterial}");
        Check(applied + clipped + ignored == records, "bus1 footprint covers all records");
        Check(applied == 537, "bus1 applied");
        Check(clipped == 614, "bus1 clipped");
        Check(ignored == 91, "bus1 ignored");
        Check(invalidStamp == 0, "bus1 no invalid stamps");
        Check(invalidMaterial == 0, "bus1 no invalid materials");
        Check(stamped > 0, "bus1 stamps cells");
        Check(missingMaterial == 0, "bus1 materials resolve");
    }

    static void Check(bool ok, string name) {
        _checks++;
        if (!ok) {
            _failures++;
            Console.WriteLine($"  FAIL {name}");
        }
    }

    static bool AllCells(StampTemplate template, byte expected) {
        foreach (byte cell in template.Cells) {
            if (cell != expected) {
                return false;
            }
        }

        return true;
    }

    static StampTemplate Template(string name, int width, int height, byte[] cells) => new() {
        Name = name,
        SourcePath = name + ".btf",
        Width = width,
        Height = height,
        Cells = cells,
    };

    static MbdFile.BrushData Brush(uint material, uint stamp, int t, int n) =>
        new(material, stamp, t, n);

    static MbdFile.Road Road(params MbdFile.BrushData[] brushes) {
        var road = new MbdFile.Road { flag = 0 };
        road.brushs = brushes;
        road.brushCount = (uint)brushes.Length;
        return road;
    }

    static BrushRasterResult Rasterize(
        MbdFile.Road road, bool isLeft, int columns, int rows,
        IReadOnlyList<StampTemplate?> stamps, int baseMaterial, int materialCount = -1) =>
        TerrainBrushRasterizer.Rasterize(road, isLeft, columns, rows, stamps, baseMaterial, materialCount);
}
