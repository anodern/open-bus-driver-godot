using BusDriver.Core;

namespace BusDriver.Core.fs;

public sealed class RailingMeshTemplate {
    public Vec3[] Vertices = [];
    public Vec2[] Uvs = [];
    public int[] Triangles = [];
    public float MinZ;
    public float LengthZ;
    public string? MatPath;
}

public sealed class RailingScaleTemplates {
    public RailingMeshTemplate? Start;
    public RailingMeshTemplate? Center;
    public RailingMeshTemplate? End;
    public RailingMeshTemplate? StartCollider;
    public RailingMeshTemplate? CenterCollider;
    public RailingMeshTemplate? EndCollider;
}

public sealed class RailingTemplate {
    public RailingScaleTemplates Scale5 = new();
    public RailingScaleTemplates Scale15 = new();

    public RailingMeshTemplate? Center5 => Scale5.Center;
    public RailingMeshTemplate? Center15 => Scale15.Center;

    public string? MatPath =>
        Scale5.Start?.MatPath
        ?? Scale5.Center?.MatPath
        ?? Scale5.End?.MatPath
        ?? Scale15.Start?.MatPath
        ?? Scale15.Center?.MatPath
        ?? Scale15.End?.MatPath;
}

public enum RailingSegmentRole {
    Start,
    Center,
    End,
}

public static class RailingDefLoader {
    static string[] _modelPaths = [];
    static RailingTemplate?[] _cache = [];
    static bool _pathsLoaded;

    public static void EnsureLoaded() {
        if (_pathsLoaded) {
            return;
        }
        _pathsLoaded = true;

        var def = new DefReader("/def/world/railing.def");
        if (!def.keys.TryGetValue("model_count", out var temp)) {
            return;
        }
        int modelCount = int.Parse(temp);
        _modelPaths = new string[modelCount];
        _cache = new RailingTemplate?[modelCount];
        for (int i = 0; i < modelCount; i++) {
            if (!def.keys.TryGetValue("model" + i, out temp) || temp == "\"\"") {
                continue;
            }
            _modelPaths[i] = temp.Trim('"').Trim();
        }
    }

    /// <summary>Number of railing model slots in <c>def/world/railing.def</c> (diagnostic use).</summary>
    public static int TemplateCount {
        get {
            EnsureLoaded();
            return _modelPaths.Length;
        }
    }

    public static RailingTemplate? GetTemplate(ushort railNum) {
        EnsureLoaded();
        if (railNum == 0xFFFF || railNum >= _modelPaths.Length) {
            return null;
        }
        if (string.IsNullOrEmpty(_modelPaths[railNum])) {
            return null;
        }
        if (_cache[railNum] == null) {
            _cache[railNum] = LoadTemplate(_modelPaths[railNum]);
        }
        return _cache[railNum];
    }

    public static RailingSegmentRole GetSegmentRole(int segmentIndex, uint segmentNum) {
        if (segmentNum <= 1) {
            return RailingSegmentRole.Center;
        }
        if (segmentIndex == 0) {
            return RailingSegmentRole.Start;
        }
        if (segmentIndex == segmentNum - 1) {
            return RailingSegmentRole.End;
        }
        return RailingSegmentRole.Center;
    }

    public static RailingSegmentRole GetChainSegmentRole(uint globalSegmentIndex, uint totalSegments) {
        return GetSegmentRole((int)globalSegmentIndex, totalSegments);
    }

    public static RailingMeshTemplate? ResolveVisualMesh(
        RailingTemplate template,
        bool use5mScale,
        RailingSegmentRole role) {
        var primary = use5mScale ? template.Scale5 : template.Scale15;
        var fallback = use5mScale ? template.Scale15 : template.Scale5;
        return SelectMesh(primary, role) ?? SelectMesh(fallback, role);
    }

    static RailingMeshTemplate? SelectMesh(RailingScaleTemplates scale, RailingSegmentRole role) {
        return role switch {
            RailingSegmentRole.Start => scale.Start ?? scale.Center,
            RailingSegmentRole.End => scale.End ?? scale.Center,
            _ => scale.Center ?? scale.Start ?? scale.End,
        };
    }

    static RailingTemplate LoadTemplate(string pmdPath) {
        var template = new RailingTemplate();
        LoadScale(pmdPath, template.Scale5, "5m");
        LoadScale(pmdPath, template.Scale15, "15m");
        return template;
    }

    static void LoadScale(string pmdPath, RailingScaleTemplates scale, string suffix) {
        scale.Start = TryLoadMeshTemplate(pmdPath, $"start{suffix}");
        scale.Center = TryLoadMeshTemplate(pmdPath, $"center{suffix}");
        scale.End = TryLoadMeshTemplate(pmdPath, $"end{suffix}");
        scale.StartCollider = TryLoadMeshTemplate(pmdPath, $"startcol{suffix}");
        scale.CenterCollider = TryLoadMeshTemplate(pmdPath, $"centercol{suffix}");
        scale.EndCollider = TryLoadMeshTemplate(pmdPath, $"endcol{suffix}");
    }

    static RailingMeshTemplate? TryLoadMeshTemplate(string pmdPath, string groupName) {
        if (!PmgGroupMeshExtractor.TryExtractGroupMesh(
                pmdPath, groupName, out var vertices, out var uvs, out var indices, out var matPath)) {
            return null;
        }

        float minZ = float.MaxValue;
        float maxZ = float.MinValue;
        for (int i = 0; i < vertices.Length; i++) {
            minZ = Math.Min(minZ, vertices[i].z);
            maxZ = Math.Max(maxZ, vertices[i].z);
        }
        float lengthZ = maxZ - minZ;
        if (lengthZ < 0.001f) {
            lengthZ = groupName.Contains("15") ? 15f : 5f;
        }

        return new RailingMeshTemplate {
            Vertices = vertices,
            Uvs = uvs,
            Triangles = indices,
            MinZ = minZ,
            LengthZ = lengthZ,
            MatPath = matPath,
        };
    }
}
