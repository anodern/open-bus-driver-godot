using System;
using System.Collections.Generic;
using BusDriver.Core;

namespace BusDriver.Core.fs;

public sealed class BuildingMeshTemplate {
    public Vec3[] Vertices = [];
    public Vec2[] Uvs = [];
    public int[] Triangles = [];
    public float MinZ;
    public float LengthZ;
    public string? MatPath;
}

public sealed class BuildingSegmentTemplates {
    public BuildingMeshTemplate? Visual;
    public BuildingMeshTemplate[] VisualSurfaces = [];
    public BuildingMeshTemplate? Collider;
}

public sealed class BuildingModelTemplates {
    public BuildingSegmentTemplates? Start;
    public BuildingSegmentTemplates? Center;
    public BuildingSegmentTemplates? End;
    public BuildingMeshTemplate? LegacyVisual;
    public BuildingMeshTemplate[] LegacyVisualSurfaces = [];
    public BuildingMeshTemplate? LegacyCollider;

    public bool HasSegmentedLayout =>
        Start?.Visual != null && Center?.Visual != null && End?.Visual != null;

    public bool HasCenterOnlyLayout =>
        Center?.Visual != null && Start?.Visual == null && End?.Visual == null;

    /// <summary>Z length a composite piece occupies before the global stretch ratio is applied.</summary>
    public float NaturalLength => LegacyVisual?.LengthZ ?? 0f;

    public string? MatPath =>
        Start?.Visual?.MatPath ?? Center?.Visual?.MatPath ?? End?.Visual?.MatPath ?? LegacyVisual?.MatPath;
}

public static class BuildingMeshTemplateLoader {
    sealed class MeshBucket {
        public readonly List<Vec3> Vertices = [];
        public readonly List<Vec2> Uvs = [];
        public readonly List<int> Triangles = [];
        public string? MatPath;
    }

    public static bool TryLoadComposite(
        string pmdPath,
        int lookIndex,
        int baseIndex,
        int topIndex,
        int accIndex,
        bool includeAcc,
        float placementLength,
        float colliderLength,
        out BuildingModelTemplates templates) {
        templates = new BuildingModelTemplates();
        if (!GamePaths.Vfs.Exists(GamePaths.NormalizeRelativePath(pmdPath))) {
            return false;
        }

        var groupNames = new List<string> {
            "base" + baseIndex,
            "top" + topIndex,
        };
        if (includeAcc && accIndex >= 0) {
            groupNames.Add("acc" + accIndex);
        }

        if (!TryExtractNamedGroups(pmdPath, lookIndex, groupNames, placementLength, out var compositeSurfaces)) {
            return false;
        }

        templates.LegacyVisualSurfaces = compositeSurfaces;
        templates.LegacyVisual = compositeSurfaces.Length > 0 ? compositeSurfaces[0] : null;

        // The collider group is placed in the model frame shared with the visual groups, otherwise
        // a short collider (for example a tree trunk) would be stretched across the whole piece.
        // A building.def collider length is an explicit override: the collider then keeps its own
        // origin and only that length is scaled.
        var modelBounds = ComputeModelBounds(Cache.LoadPmd(pmdPath));
        float colliderFrameMin = colliderLength > 0f ? float.NaN : modelBounds.MinZ;
        float colliderFrameLength = colliderLength > 0f ? colliderLength : placementLength;
        if (TryExtractLegacy(pmdPath, lookIndex, colliderOnly: true, colliderFrameMin, colliderFrameLength,
                out var legacyCollider)) {
            templates.LegacyCollider = legacyCollider;
        }
        return true;
    }

    public static bool TryLoad(string pmdPath, int lookIndex, out BuildingModelTemplates templates) {
        templates = new BuildingModelTemplates();
        if (!GamePaths.Vfs.Exists(GamePaths.NormalizeRelativePath(pmdPath))) {
            return false;
        }

        if (TryExtractGroupVisual(pmdPath, lookIndex, "start", out var startVisualSurfaces)) {
            templates.Start ??= new BuildingSegmentTemplates();
            templates.Start.VisualSurfaces = startVisualSurfaces;
            templates.Start.Visual = startVisualSurfaces.Length > 0 ? startVisualSurfaces[0] : null;
        }
        if (TryExtractGroupVisual(pmdPath, lookIndex, "center", out var centerVisualSurfaces)) {
            templates.Center ??= new BuildingSegmentTemplates();
            templates.Center.VisualSurfaces = centerVisualSurfaces;
            templates.Center.Visual = centerVisualSurfaces.Length > 0 ? centerVisualSurfaces[0] : null;
        }
        if (TryExtractGroupVisual(pmdPath, lookIndex, "end", out var endVisualSurfaces)) {
            templates.End ??= new BuildingSegmentTemplates();
            templates.End.VisualSurfaces = endVisualSurfaces;
            templates.End.Visual = endVisualSurfaces.Length > 0 ? endVisualSurfaces[0] : null;
        }

        if (TryExtractGroup(pmdPath, lookIndex, "startcol", colliderOnly: true, out var startCol)) {
            templates.Start ??= new BuildingSegmentTemplates();
            templates.Start.Collider = startCol;
        }
        if (TryExtractGroup(pmdPath, lookIndex, "centercol", colliderOnly: true, out var centerCol)) {
            templates.Center ??= new BuildingSegmentTemplates();
            templates.Center.Collider = centerCol;
        }
        if (TryExtractGroup(pmdPath, lookIndex, "endcol", colliderOnly: true, out var endCol)) {
            templates.End ??= new BuildingSegmentTemplates();
            templates.End.Collider = endCol;
        }

        if (templates.HasSegmentedLayout || templates.HasCenterOnlyLayout) {
            return true;
        }

        if (!TryExtractLegacyVisual(pmdPath, lookIndex, out var legacyVisualSurfaces)) {
            return false;
        }

        templates.LegacyVisualSurfaces = legacyVisualSurfaces;
        templates.LegacyVisual = legacyVisualSurfaces.Length > 0 ? legacyVisualSurfaces[0] : null;
        if (TryExtractLegacy(pmdPath, lookIndex, colliderOnly: true, out var legacyCollider)) {
            templates.LegacyCollider = legacyCollider;
        }
        return true;
    }

    static bool TryExtractNamedGroups(
        string pmdPath,
        int lookIndex,
        IReadOnlyList<string> groupNames,
        float placementLength,
        out BuildingMeshTemplate[] templates) {
        templates = [];
        if (!GamePaths.Vfs.Exists(GamePaths.NormalizeRelativePath(pmdPath))) {
            return false;
        }

        var pmd = Cache.LoadPmd(pmdPath);
        var pmg = pmd.pmgFile;
        var buckets = new Dictionary<string, MeshBucket>(StringComparer.OrdinalIgnoreCase);
        var modelBounds = ComputeModelBounds(pmd);

        for (int groupIndex = 0; groupIndex < pmg.groupCount; groupIndex++) {
            var group = pmg.groups[groupIndex];
            if (PmgColliderGroups.IsColliderGroup(group.name.Text)) {
                continue;
            }
            if (!ContainsGroupName(groupNames, group.name.Text)) {
                continue;
            }
            if (group.meshCount <= 0) {
                continue;
            }

            AppendGroupVisualMeshes(pmd, pmdPath, lookIndex, pmg, group, buckets, ref modelBounds);
        }

        float forcedLength = placementLength > 0f ? placementLength : 0f;
        templates = BuildSurfaceTemplates(buckets, modelBounds, forcedLength);
        return templates.Length > 0;
    }

    /// <summary>
    /// Z extent of the whole model (all groups, colliders included). Composite pieces are
    /// normalised against this frame, so a piece keeps its authored position along the edge.
    /// </summary>
    public static (float MinZ, float MaxZ) ComputeModelBounds(PmdFile pmd) {
        var bounds = InitBounds();
        var pmg = pmd.pmgFile;
        for (int groupIndex = 0; groupIndex < pmg.groupCount; groupIndex++) {
            var group = pmg.groups[groupIndex];
            if (group.meshCount <= 0) {
                continue;
            }

            for (int meshIndex = 0; meshIndex < group.meshCount; meshIndex++) {
                var mesh = pmg.meshes[group.meshID + meshIndex];
                int count = (int)mesh.vertsCount;
                for (int i = 0; i < count; i++) {
                    float z = mesh.vertex[i].z;
                    bounds.MinZ = Math.Min(bounds.MinZ, z);
                    bounds.MaxZ = Math.Max(bounds.MaxZ, z);
                }
            }
        }

        return bounds;
    }

    static bool TryExtractGroupVisual(
        string pmdPath,
        int lookIndex,
        string groupName,
        out BuildingMeshTemplate[] templates) {
        templates = [];
        if (!GamePaths.Vfs.Exists(GamePaths.NormalizeRelativePath(pmdPath))) {
            return false;
        }

        var pmd = Cache.LoadPmd(pmdPath);
        var pmg = pmd.pmgFile;
        var buckets = new Dictionary<string, MeshBucket>(StringComparer.OrdinalIgnoreCase);
        var bounds = InitBounds();
        bool found = false;

        for (int groupIndex = 0; groupIndex < pmg.groupCount; groupIndex++) {
            var group = pmg.groups[groupIndex];
            if (!string.Equals(group.name.Text, groupName, StringComparison.OrdinalIgnoreCase)) {
                continue;
            }
            if (group.meshCount <= 0 || PmgColliderGroups.IsColliderGroup(group.name.Text)) {
                return false;
            }

            found = true;
            AppendGroupVisualMeshes(pmd, pmdPath, lookIndex, pmg, group, buckets, ref bounds);
            break;
        }

        templates = BuildSurfaceTemplates(buckets, bounds);
        return found && templates.Length > 0;
    }

    static bool ContainsGroupName(IReadOnlyList<string> groupNames, string groupName) {
        for (int i = 0; i < groupNames.Count; i++) {
            if (string.Equals(groupNames[i], groupName, StringComparison.OrdinalIgnoreCase)) {
                return true;
            }
        }
        return false;
    }

    static bool TryExtractGroup(
        string pmdPath,
        int lookIndex,
        string groupName,
        bool colliderOnly,
        out BuildingMeshTemplate template) {
        template = new BuildingMeshTemplate();
        if (!GamePaths.Vfs.Exists(GamePaths.NormalizeRelativePath(pmdPath))) {
            return false;
        }

        var pmd = Cache.LoadPmd(pmdPath);
        var pmg = pmd.pmgFile;
        var vertices = new List<Vec3>();
        var uvs = new List<Vec2>();
        var triangles = new List<int>();
        string? matPath = null;
        bool found = false;

        for (int groupIndex = 0; groupIndex < pmg.groupCount; groupIndex++) {
            var group = pmg.groups[groupIndex];
            if (!string.Equals(group.name.Text, groupName, StringComparison.OrdinalIgnoreCase)) {
                continue;
            }
            if (group.meshCount <= 0) {
                return false;
            }
            if (PmgColliderGroups.IsColliderGroup(group.name.Text) != colliderOnly) {
                return false;
            }

            found = true;
            AppendGroupMeshes(pmd, pmdPath, lookIndex, pmg, group, colliderOnly, vertices, uvs, triangles, ref matPath);
            break;
        }

        if (!found || vertices.Count == 0 || triangles.Count == 0) {
            return false;
        }

        template = BuildTemplate(vertices, uvs, triangles, matPath);
        return true;
    }

    static bool TryExtractLegacy(string pmdPath, int lookIndex, bool colliderOnly, out BuildingMeshTemplate template) =>
        TryExtractLegacy(pmdPath, lookIndex, colliderOnly, 0f, 0f, out template);

    static bool TryExtractLegacy(
        string pmdPath,
        int lookIndex,
        bool colliderOnly,
        float fixedMinZ,
        float fixedLengthZ,
        out BuildingMeshTemplate template) {
        template = new BuildingMeshTemplate();
        if (!GamePaths.Vfs.Exists(GamePaths.NormalizeRelativePath(pmdPath))) {
            return false;
        }

        var pmd = Cache.LoadPmd(pmdPath);
        var pmg = pmd.pmgFile;
        var vertices = new List<Vec3>();
        var uvs = new List<Vec2>();
        var triangles = new List<int>();
        string? matPath = null;

        for (int groupIndex = 0; groupIndex < pmg.groupCount; groupIndex++) {
            var group = pmg.groups[groupIndex];
            bool isCollider = PmgColliderGroups.IsColliderGroup(group.name.Text);
            if (group.meshCount <= 0 || isCollider != colliderOnly) {
                continue;
            }
            if (IsSegmentGroupName(group.name.Text)) {
                continue;
            }

            AppendGroupMeshes(pmd, pmdPath, lookIndex, pmg, group, colliderOnly, vertices, uvs, triangles, ref matPath);
        }

        if (vertices.Count == 0 || triangles.Count == 0) {
            return false;
        }

        if (fixedLengthZ > 0f) {
            float minZ = fixedMinZ;
            if (float.IsNaN(minZ)) {
                minZ = float.MaxValue;
                foreach (var vertex in vertices) {
                    minZ = Math.Min(minZ, vertex.z);
                }
            }
            template = BuildTemplate(vertices, uvs, triangles, matPath, minZ, fixedLengthZ);
        } else {
            template = BuildTemplate(vertices, uvs, triangles, matPath);
        }
        return true;
    }

    static bool TryExtractLegacyVisual(string pmdPath, int lookIndex, out BuildingMeshTemplate[] templates) {
        templates = [];
        if (!GamePaths.Vfs.Exists(GamePaths.NormalizeRelativePath(pmdPath))) {
            return false;
        }

        var pmd = Cache.LoadPmd(pmdPath);
        var pmg = pmd.pmgFile;
        var buckets = new Dictionary<string, MeshBucket>(StringComparer.OrdinalIgnoreCase);
        var bounds = InitBounds();

        for (int groupIndex = 0; groupIndex < pmg.groupCount; groupIndex++) {
            var group = pmg.groups[groupIndex];
            bool isCollider = PmgColliderGroups.IsColliderGroup(group.name.Text);
            if (group.meshCount <= 0 || isCollider) {
                continue;
            }
            if (IsSegmentGroupName(group.name.Text)) {
                continue;
            }

            AppendGroupVisualMeshes(pmd, pmdPath, lookIndex, pmg, group, buckets, ref bounds);
        }

        templates = BuildSurfaceTemplates(buckets, bounds);
        return templates.Length > 0;
    }

    static bool IsSegmentGroupName(string groupName) {
        return string.Equals(groupName, "start", StringComparison.OrdinalIgnoreCase)
            || string.Equals(groupName, "center", StringComparison.OrdinalIgnoreCase)
            || string.Equals(groupName, "end", StringComparison.OrdinalIgnoreCase)
            || string.Equals(groupName, "startcol", StringComparison.OrdinalIgnoreCase)
            || string.Equals(groupName, "centercol", StringComparison.OrdinalIgnoreCase)
            || string.Equals(groupName, "endcol", StringComparison.OrdinalIgnoreCase);
    }

    static void AppendGroupMeshes(
        PmdFile pmd,
        string pmdPath,
        int lookIndex,
        PmgFile pmg,
        PmgFile.Group group,
        bool colliderOnly,
        List<Vec3> vertices,
        List<Vec2> uvs,
        List<int> triangles,
        ref string? matPath) {
        for (int meshIndex = 0; meshIndex < group.meshCount; meshIndex++) {
            int meshId = group.meshID + meshIndex;
            var pmgMesh = pmg.meshes[meshId];
            int vertBase = vertices.Count;
            int vertCount = (int)pmgMesh.vertsCount;
            for (int i = 0; i < vertCount; i++) {
                vertices.Add(pmgMesh.vertex[i]);
                uvs.Add(pmgMesh.uv[i]);
            }

            for (int i = 0; i < pmgMesh.triangleCount; i++) {
                triangles.Add(pmgMesh.triangle[i] + vertBase);
            }

            if (!colliderOnly) {
                matPath ??= ResolveMatPath(pmd, lookIndex, pmgMesh.material, pmdPath);
            }
        }
    }

    static void AppendGroupVisualMeshes(
        PmdFile pmd,
        string pmdPath,
        int lookIndex,
        PmgFile pmg,
        PmgFile.Group group,
        Dictionary<string, MeshBucket> buckets,
        ref (float MinZ, float MaxZ) bounds) {
        for (int meshIndex = 0; meshIndex < group.meshCount; meshIndex++) {
            int meshId = group.meshID + meshIndex;
            var pmgMesh = pmg.meshes[meshId];
            string matPath = ResolveMatPath(pmd, lookIndex, pmgMesh.material, pmdPath);
            string key = string.IsNullOrEmpty(matPath) ? "" : matPath;
            if (!buckets.TryGetValue(key, out var bucket)) {
                bucket = new MeshBucket { MatPath = matPath };
                buckets[key] = bucket;
            }

            int vertBase = bucket.Vertices.Count;
            int vertCount = (int)pmgMesh.vertsCount;
            for (int i = 0; i < vertCount; i++) {
                var vertex = pmgMesh.vertex[i];
                bucket.Vertices.Add(vertex);
                bucket.Uvs.Add(pmgMesh.uv[i]);
                bounds.MinZ = Math.Min(bounds.MinZ, vertex.z);
                bounds.MaxZ = Math.Max(bounds.MaxZ, vertex.z);
            }

            for (int i = 0; i < pmgMesh.triangleCount; i++) {
                bucket.Triangles.Add(pmgMesh.triangle[i] + vertBase);
            }
        }
    }

    static (float MinZ, float MaxZ) InitBounds() => (float.MaxValue, float.MinValue);

    static BuildingMeshTemplate[] BuildSurfaceTemplates(
        Dictionary<string, MeshBucket> buckets,
        (float MinZ, float MaxZ) bounds,
        float forcedLengthZ = 0f) {
        if (buckets.Count == 0 || bounds.MinZ == float.MaxValue || bounds.MaxZ == float.MinValue) {
            return [];
        }

        float lengthZ = forcedLengthZ > 0f ? forcedLengthZ : bounds.MaxZ - bounds.MinZ;
        if (lengthZ < 0.001f) {
            lengthZ = 1f;
        }

        var templates = new List<BuildingMeshTemplate>();
        foreach (var bucket in buckets.Values) {
            if (bucket.Vertices.Count == 0 || bucket.Triangles.Count == 0) {
                continue;
            }
            templates.Add(BuildTemplate(bucket.Vertices, bucket.Uvs, bucket.Triangles, bucket.MatPath, bounds.MinZ, lengthZ));
        }
        return templates.ToArray();
    }

    static BuildingMeshTemplate BuildTemplate(
        List<Vec3> vertices,
        List<Vec2> uvs,
        List<int> triangles,
        string? matPath,
        float? fixedMinZ = null,
        float? fixedLengthZ = null) {
        float minZ = float.MaxValue;
        float maxZ = float.MinValue;
        for (int i = 0; i < vertices.Count; i++) {
            minZ = Math.Min(minZ, vertices[i].z);
            maxZ = Math.Max(maxZ, vertices[i].z);
        }

        float lengthZ = maxZ - minZ;
        if (lengthZ < 0.001f) {
            lengthZ = 1f;
        }
        if (fixedMinZ.HasValue && fixedLengthZ.HasValue) {
            minZ = fixedMinZ.Value;
            lengthZ = fixedLengthZ.Value;
        }

        return new BuildingMeshTemplate {
            Vertices = vertices.ToArray(),
            Uvs = uvs.ToArray(),
            Triangles = triangles.ToArray(),
            MinZ = minZ,
            LengthZ = lengthZ,
            MatPath = matPath,
        };
    }

    static string ResolveMatPath(PmdFile pmd, int lookIndex, int materialSlot, string pmdPath) {
        int index = lookIndex * (int)pmd.materialCount + materialSlot;
        string path = index >= 0 && index < pmd.matPath.Length ? pmd.matPath[index] : "";
        if (string.IsNullOrEmpty(path) && materialSlot >= 0 && materialSlot < pmd.matPath.Length) {
            path = pmd.matPath[materialSlot];
        }
        if (string.IsNullOrEmpty(path)) {
            return "";
        }
        if (path.IndexOf('/') < 0 && path.IndexOf('\\') < 0) {
            path = pmdPath.Substring(0, pmdPath.LastIndexOf('/') + 1) + path;
        }
        return GamePaths.NormalizeRelativePath(path);
    }
}
