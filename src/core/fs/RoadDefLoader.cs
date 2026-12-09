using System;
using System.Globalization;
using BusDriver.Core;

namespace BusDriver.Core.fs;

public sealed class RoadLookData {
    public float roadSize;
    public float roadOffset;
    public float textureLeft;
    public float textureRight;
    public bool doubleWLine;
    public int whiteStyle;
    public int centerLine;
    public bool useWhiteHalf;
    public int laneCountLeft;
    public int laneCountRight;
    public bool oneWay;
    public string name = "";

    public bool HasLineMarkings() {
        // 原版标线函数只读取 centerLine / whiteStyle / useWhiteHalf（第 8 字段）；
        // 不使用 laneCountLeft/Right（我方旧规则据其生成虚线，已废弃）。
        return centerLine > 0
            || whiteStyle > 0
            || useWhiteHalf;
    }
}

public static class RoadDefLoader {
    static RoadLookData[] _looks = [];
    static string[][] _materialPairs = [];
    static string[] _sidewalkMaterials = [];
    static string? _lineMaterialPath;
    static bool _loaded;

    public static void EnsureLoaded() {
        if (_loaded) {
            return;
        }
        _loaded = true;

        var def = new DefReader("/def/world/road.def");

        if (def.keys.TryGetValue("acc_material0", out var accMat)) {
            _lineMaterialPath = accMat.Trim('"').Trim();
        }

        if (def.keys.TryGetValue("sidewalk_material_count", out var temp)) {
            int sidewalkCount = int.Parse(temp);
            _sidewalkMaterials = new string[sidewalkCount];
            for (int i = 0; i < sidewalkCount; i++) {
                if (!def.keys.TryGetValue("sidewalk" + i, out temp) || temp == "\"\"") {
                    continue;
                }
                _sidewalkMaterials[i] = temp.Trim('"').Trim();
            }
        }

        if (!def.keys.TryGetValue("road_look_count", out temp)) {
            return;
        }
        int lookCount = int.Parse(temp);
        _looks = new RoadLookData[lookCount];
        for (int i = 0; i < lookCount; i++) {
            if (!def.keys.TryGetValue("road_look_data" + i, out temp) || temp == "\"\"") {
                continue;
            }
            temp = temp.Trim('"').Trim();
            var parts = temp.Split(';');
            if (parts.Length < 12) {
                CoreLog.Warn($"[road.def] road_look_data{i} 字段不足");
                continue;
            }
            _looks[i] = new RoadLookData {
                // road.def is authored with '.' decimal separators: never parse with the machine culture
                // (a comma-decimal locale would read 4.5 as 45 and shift every lane centre).
                roadSize = float.Parse(parts[0].Trim(), CultureInfo.InvariantCulture),
                roadOffset = float.Parse(parts[1].Trim(), CultureInfo.InvariantCulture),
                textureLeft = float.Parse(parts[2].Trim(), CultureInfo.InvariantCulture),
                textureRight = float.Parse(parts[3].Trim(), CultureInfo.InvariantCulture),
                doubleWLine = bool.Parse(parts[4].Trim()),
                whiteStyle = int.Parse(parts[5].Trim(), CultureInfo.InvariantCulture),
                centerLine = int.Parse(parts[6].Trim(), CultureInfo.InvariantCulture),
                useWhiteHalf = bool.Parse(parts[7].Trim()),
                laneCountLeft = int.Parse(parts[8].Trim(), CultureInfo.InvariantCulture),
                laneCountRight = int.Parse(parts[9].Trim(), CultureInfo.InvariantCulture),
                oneWay = bool.Parse(parts[10].Trim()),
                name = parts[11].Trim(),
            };
        }

        if (!def.keys.TryGetValue("material_count", out temp)) {
            return;
        }
        int matCount = int.Parse(temp);
        _materialPairs = new string[matCount][];
        for (int i = 0; i < matCount; i++) {
            if (!def.keys.TryGetValue("material" + i, out temp) || temp == "\"\"") {
                continue;
            }
            temp = temp.Trim('"').Trim();
            var pair = temp.Split('|');
            if (pair.Length >= 2) {
                _materialPairs[i] = new[] { pair[0].Trim(), pair[1].Trim() };
            }
        }
    }

    public static RoadLookData GetLook(uint roadNum) {
        EnsureLoaded();
        if (roadNum < _looks.Length && _looks[roadNum] != null) {
            return _looks[roadNum];
        }
        return new RoadLookData { roadSize = 4f, roadOffset = 0f, textureLeft = 0f, textureRight = 1f };
    }

    public static string? GetRoadMaterialPath(uint matNum) {
        EnsureLoaded();
        if (matNum < _materialPairs.Length && _materialPairs[matNum] is { Length: > 0 } pair) {
            return pair[0];
        }
        return null;
    }

    public static string? GetRoadSideMaterialPath(uint matNum) {
        EnsureLoaded();
        if (matNum < _materialPairs.Length && _materialPairs[matNum] is { Length: > 1 } pair) {
            return pair[1];
        }
        return null;
    }

    public static string? GetSidewalkMaterialPath(ushort sidewalk) {
        EnsureLoaded();
        if (sidewalk == 0xFFFF || sidewalk >= _sidewalkMaterials.Length) {
            return null;
        }
        var path = _sidewalkMaterials[sidewalk];
        return string.IsNullOrEmpty(path) ? null : path;
    }

    public static string? GetLineMaterialPath() {
        EnsureLoaded();
        return string.IsNullOrEmpty(_lineMaterialPath) ? null : _lineMaterialPath;
    }

    public static int GetLookCount() {
        EnsureLoaded();
        return _looks.Length;
    }
}
