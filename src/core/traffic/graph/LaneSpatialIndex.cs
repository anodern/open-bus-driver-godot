using System;
using System.Collections.Generic;

namespace BusDriver.Core.traffic.graph;

/// <summary>
/// Uniform XZ-grid over lane bounding boxes (impl-plan §4: spatial index is registered from the FULL
/// lane geometry, never from the first sample; elevation is preserved because candidate filtering never
/// collapses Y). Query results are deterministic: cells iterate in a fixed order and lane ids are sorted.
/// </summary>
public sealed class LaneSpatialIndex {
    /// <summary>Cell edge length in metres (design doc §4 suggests 32-64 m).</summary>
    public const float CellSize = 64f;

    readonly Dictionary<long, int[]> _cells;
    readonly int[] _visited;
    readonly object _gate = new();
    int _stamp;

    LaneSpatialIndex(Dictionary<long, int[]> cells, int laneCount) {
        _cells = cells;
        _visited = new int[laneCount];
    }

    /// <summary>Number of occupied cells (diagnostics).</summary>
    public int CellCount => _cells.Count;

    static long Key(int cx, int cz) => ((long)cx << 32) ^ (uint)cz;

    static int CellOf(float v) => (int)MathF.Floor(v / CellSize);

    /// <summary>Builds the index from lane sample ranges.</summary>
    public static LaneSpatialIndex Build(ReadOnlySpan<Lane> lanes, ReadOnlySpan<LaneSample> samples) {
        var accum = new Dictionary<long, List<int>>(lanes.Length * 2);
        for (int i = 0; i < lanes.Length; i++) {
            ref readonly Lane lane = ref lanes[i];
            int first = lane.FirstSample;
            int last = lane.FirstSample + lane.SampleCount - 1;
            float minX = float.MaxValue, minZ = float.MaxValue, maxX = float.MinValue, maxZ = float.MinValue;
            for (int s = first; s <= last; s++) {
                ref readonly LaneSample sample = ref samples[s];
                if (sample.Position.x < minX) {
                    minX = sample.Position.x;
                }

                if (sample.Position.z < minZ) {
                    minZ = sample.Position.z;
                }

                if (sample.Position.x > maxX) {
                    maxX = sample.Position.x;
                }

                if (sample.Position.z > maxZ) {
                    maxZ = sample.Position.z;
                }
            }

            if (minX > maxX) {
                continue;
            }

            int cx0 = CellOf(minX);
            int cx1 = CellOf(maxX);
            int cz0 = CellOf(minZ);
            int cz1 = CellOf(maxZ);
            for (int cx = cx0; cx <= cx1; cx++) {
                for (int cz = cz0; cz <= cz1; cz++) {
                    long key = Key(cx, cz);
                    if (!accum.TryGetValue(key, out var list)) {
                        list = new List<int>();
                        accum[key] = list;
                    }

                    list.Add(i);
                }
            }
        }

        var cells = new Dictionary<long, int[]>(accum.Count);
        foreach (var kv in accum) {
            int[] ids = kv.Value.ToArray();
            Array.Sort(ids);
            cells[kv.Key] = ids;
        }

        return new LaneSpatialIndex(cells, lanes.Length);
    }

    /// <summary>
    /// Collects lane ids whose bounding-box cells intersect the query square. Zero allocation; the caller
    /// provides the buffer. Results are deduplicated and deterministic (cell order, then lane id).
    /// </summary>
    public int Query(Vec3 position, float radius, Span<int> results) {
        lock (_gate) {
            float r = radius > 0f ? radius : 0f;
            int cx0 = CellOf(position.x - r);
            int cx1 = CellOf(position.x + r);
            int cz0 = CellOf(position.z - r);
            int cz1 = CellOf(position.z + r);
            int count = 0;
            // Stamp before the increment so reaching int.MaxValue clears the table and restarts from 1.
            // The old post-increment guard wrapped to int.MinValue, after which `== int.MaxValue` never
            // matched again and stale positive stamps could collide with the reused array.
            if (_stamp == int.MaxValue) {
                Array.Clear(_visited);
                _stamp = 0;
            }
            int stamp = ++_stamp;
            for (int cx = cx0; cx <= cx1; cx++) {
                for (int cz = cz0; cz <= cz1; cz++) {
                    if (!_cells.TryGetValue(Key(cx, cz), out var ids)) {
                        continue;
                    }

                    for (int i = 0; i < ids.Length; i++) {
                        int id = ids[i];
                        if (_visited[id] == stamp) {
                            continue;
                        }

                        _visited[id] = stamp;
                        if (count < results.Length) {
                            results[count] = id;
                        }

                        count++;
                    }
                }
            }

            if (count > results.Length) {
                count = results.Length;
            }

            return count;
        }
    }
}
