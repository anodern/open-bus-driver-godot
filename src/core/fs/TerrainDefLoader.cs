using BusDriver.Core;

namespace BusDriver.Core.fs;

public sealed class TerrainProfile {
    public string name = "";
    public float[] height = [];
    public float[] step = [];
}

public static class TerrainDefLoader {
    static TerrainProfile[] _profiles = [];
    static string[] _materialPaths = [];
    static bool _loaded;

    public static void EnsureLoaded() {
        if (_loaded) {
            return;
        }
        _loaded = true;

        if (!GamePaths.Vfs.Exists("def/world/terrain.def")) {
            return;
        }

        var def = new DefReader("/def/world/terrain.def");
        if (!def.keys.TryGetValue("material_count", out var temp)) {
            return;
        }
        int matCount = int.Parse(temp);
        _materialPaths = new string[matCount];
        for (int i = 0; i < matCount; i++) {
            if (!def.keys.TryGetValue("material" + i, out temp) || temp == "\"\"") {
                continue;
            }
            _materialPaths[i] = temp.Trim('"').Trim();
        }

        if (!def.keys.TryGetValue("profile_count", out temp)) {
            return;
        }
        int profileCount = int.Parse(temp);
        _profiles = new TerrainProfile[profileCount];
        for (int i = 0; i < profileCount; i++) {
            var profile = new TerrainProfile();
            if (def.keys.TryGetValue("profile_name" + i, out temp)) {
                profile.name = temp.Trim('"').Trim();
            }
            if (def.keys.TryGetValue("profile_height" + i, out temp)) {
                var heights = temp.Trim('"').Trim().Split(';');
                profile.height = new float[heights.Length];
                for (int j = 0; j < heights.Length; j++) {
                    profile.height[j] = float.Parse(heights[j].Trim());
                }
            }
            if (def.keys.TryGetValue("profile_step" + i, out temp)) {
                var steps = temp.Trim('"').Trim().Split(';');
                profile.step = new float[steps.Length];
                for (int j = 0; j < steps.Length; j++) {
                    profile.step[j] = float.Parse(steps[j].Trim());
                }
            }
            _profiles[i] = profile;
        }
    }

    /// <summary><c>terrain.def</c> 的 <c>material_count</c>（未加载时为 0）。</summary>
    public static int MaterialCount {
        get {
            EnsureLoaded();
            return _materialPaths.Length;
        }
    }

    /// <summary>测试用：允许在重新挂载 VFS 后重新解析。</summary>
    public static void ResetForTests() {
        _loaded = false;
        _profiles = [];
        _materialPaths = [];
    }

    public static TerrainProfile GetProfile(ushort terrType) {
        EnsureLoaded();
        if (terrType < _profiles.Length && _profiles[terrType] != null) {
            return _profiles[terrType];
        }
        return new TerrainProfile {
            height = [0f],
            step = [2f],
        };
    }

    public static string? GetMaterialPath(ushort matNum) {
        EnsureLoaded();
        if (matNum < _materialPaths.Length && !string.IsNullOrEmpty(_materialPaths[matNum])) {
            return _materialPaths[matNum];
        }
        return null;
    }
}
