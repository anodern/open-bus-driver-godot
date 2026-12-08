using System;
using System.Collections.Generic;
using BusDriver.Core.fs;

namespace BusDriver.Core.terrain;

/// <summary>
/// 一个地形 cell 的最终 brush 结果。
/// <para><see cref="Mask"/> 0 = 未命中（保留基础地形）；15 = 实心格；1..14 = 四角过渡掩码。</para>
/// </summary>
public readonly struct BrushCell {
    public BrushCell(int materialIndex, byte mask) {
        MaterialIndex = materialIndex;
        Mask = mask;
    }

    public int MaterialIndex { get; }
    public byte Mask { get; }

    public bool IsStamped => Mask != 0;
    public bool IsOpaque => Mask == 15;
    public bool IsFeathered => Mask is > 0 and < 15;
}

/// <summary>一次栅格化的计数，供日志、审计与测试使用。</summary>
public sealed class BrushRasterStats {
    public int TotalRecords { get; internal set; }
    public int RecordsForSide { get; internal set; }
    public int Applied { get; internal set; }
    public int Clipped { get; internal set; }
    public int Ignored { get; internal set; }
    public int InvalidStamp { get; internal set; }
    public int InvalidMaterial { get; internal set; }
    public int StampedCells { get; internal set; }
    public int OpaqueCells { get; internal set; }
    public int FeatheredCells { get; internal set; }
    public int ZeroCells { get; internal set; }

    public int FootprintRecords => Applied + Clipped + Ignored;
}

/// <summary>单侧地形 cell 网格与统计。索引为 <c>Cells[row, column]</c>。</summary>
public sealed class BrushRasterResult {
    public BrushRasterResult(BrushCell[,] cells, int columns, int rows, BrushRasterStats stats) {
        Cells = cells;
        Columns = columns;
        Rows = rows;
        Stats = stats;
    }

    public BrushCell[,] Cells { get; }
    public int Columns { get; }
    public int Rows { get; }
    public BrushRasterStats Stats { get; }

    public BrushCell GetCell(int row, int column) => Cells[row, column];
}

/// <summary>
/// 把道路记录里的 brush 栅格化到一侧地形 cell 网格。
/// <para>规则：t 为沿路列号（0-based），n 为 1-based 行号（正右负左）；stamp 以
/// <c>(t, row)</c> 为中心；只处理与本侧符号匹配的记录；0 格跳过、15 实心、1..14 过渡；
/// 后处理的记录覆盖先处理的；超出网格的部分裁剪，完全在网格外静默忽略。</para>
/// <para>引擎无关：不解析材质、不创建网格，只产出每格结果。</para>
/// </summary>
public static class TerrainBrushRasterizer {
    public static BrushRasterResult Empty(int columns, int rows, int baseMaterialIndex) {
        columns = Math.Max(columns, 0);
        rows = Math.Max(rows, 0);
        var cells = new BrushCell[rows, columns];
        FillBase(cells, baseMaterialIndex);
        return new BrushRasterResult(cells, columns, rows, new BrushRasterStats());
    }

    public static BrushRasterResult Rasterize(
        MbdFile.Road road,
        bool isLeft,
        int columns,
        int rows,
        IReadOnlyList<StampTemplate?>? templates,
        int baseMaterialIndex,
        int materialCount = -1) {
        columns = Math.Max(columns, 0);
        rows = Math.Max(rows, 0);
        var cells = new BrushCell[rows, columns];
        FillBase(cells, baseMaterialIndex);

        var stats = new BrushRasterStats();
        var brushes = road.brushs ?? [];
        stats.TotalRecords = brushes.Length;

        // 原版 terrain-only 道路不生成左侧地形，左半侧 brush 永远不生效。
        bool terrainOnly = GameFlags.GetFlag(road.flag, (uint)MbdFile.Road.Flag.Terrain);
        if (isLeft && terrainOnly) {
            return new BrushRasterResult(cells, columns, rows, stats);
        }

        if (columns == 0 || rows == 0) {
            return new BrushRasterResult(cells, columns, rows, stats);
        }

        foreach (MbdFile.BrushData brush in brushes) {
            int row;
            if (isLeft) {
                if (brush.nIndex >= 0) {
                    continue;
                }

                row = -brush.nIndex - 1;
            } else {
                if (brush.nIndex <= 0) {
                    continue;
                }

                row = brush.nIndex - 1;
            }

            stats.RecordsForSide++;

            if (templates == null
                || (long)brush.stampNum >= templates.Count
                || templates[(int)brush.stampNum] is not { } template) {
                stats.InvalidStamp++;
                stats.Ignored++;
                continue;
            }

            int startColumn = brush.tIndex - template.Width / 2;
            int startRow = row - template.Height / 2;
            int endColumn = startColumn + template.Width - 1;
            int endRow = startRow + template.Height - 1;

            int clipLeft = Math.Max(0, startColumn);
            int clipTop = Math.Max(0, startRow);
            int clipRight = Math.Min(columns - 1, endColumn);
            int clipBottom = Math.Min(rows - 1, endRow);
            if (clipLeft > clipRight || clipTop > clipBottom) {
                stats.Ignored++;
                continue;
            }

            bool clipped = startColumn < 0 || startRow < 0 || endColumn >= columns || endRow >= rows;
            if (clipped) {
                stats.Clipped++;
            } else {
                stats.Applied++;
            }

            int materialIndex = unchecked((int)brush.matNum);
            if (materialCount > 0 && (materialIndex < 0 || materialIndex >= materialCount)) {
                materialIndex = baseMaterialIndex;
                stats.InvalidMaterial++;
            }

            for (int y = clipTop; y <= clipBottom; y++) {
                int templateY = y - startRow;
                for (int x = clipLeft; x <= clipRight; x++) {
                    int templateX = x - startColumn;
                    byte mask = template.GetCell(templateX, templateY);
                    if (mask == 0) {
                        stats.ZeroCells++;
                        continue;
                    }

                    cells[y, x] = new BrushCell(materialIndex, mask);
                    stats.StampedCells++;
                    if (mask == 15) {
                        stats.OpaqueCells++;
                    } else {
                        stats.FeatheredCells++;
                    }
                }
            }
        }

        return new BrushRasterResult(cells, columns, rows, stats);
    }

    static void FillBase(BrushCell[,] cells, int baseMaterialIndex) {
        for (int y = 0; y < cells.GetLength(0); y++) {
            for (int x = 0; x < cells.GetLength(1); x++) {
                cells[y, x] = new BrushCell(baseMaterialIndex, 0);
            }
        }
    }
}
