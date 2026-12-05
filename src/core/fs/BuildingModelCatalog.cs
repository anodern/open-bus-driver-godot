using System;
using System.Collections.Generic;

namespace BusDriver.Core.fs;

/// <summary>
/// Resolves the per-model metadata the scheme generator needs (mode, group spans, looks) from
/// <c>building.def</c> + the model's PMD/PMG. Results are cached per model index; a failed load is
/// cached too so a broken mod entry does not retry on every dialog apply.
/// </summary>
public static class BuildingModelCatalog {
    static readonly Dictionary<int, BuildingModelInfo> InfoCache = new();
    static readonly Dictionary<int, string> Failures = new();

    /// <summary>Drops all cached model metadata (use after remounting mods/def data).</summary>
    public static void ClearCache() {
        InfoCache.Clear();
        Failures.Clear();
    }

    public static bool TryGet(int modelNum, out BuildingModelInfo info, out string error) {
        if (InfoCache.TryGetValue(modelNum, out info)) {
            error = "";
            return true;
        }

        if (Failures.TryGetValue(modelNum, out string? cachedError)) {
            info = default;
            error = cachedError;
            return false;
        }

        if (!TryBuild(modelNum, out info, out error)) {
            Failures[modelNum] = error;
            return false;
        }

        InfoCache[modelNum] = info;
        return true;
    }

    /// <summary>Nullable adapter for <see cref="BuildingSchemeGenerator"/>; null = unavailable.</summary>
    public static BuildingModelInfo? Resolve(int modelNum) =>
        TryGet(modelNum, out BuildingModelInfo info, out _) ? info : null;

    static bool TryBuild(int modelNum, out BuildingModelInfo info, out string error) {
        info = default;
        error = "";
        if (modelNum < 0 || modelNum > byte.MaxValue) {
            error = $"model index {modelNum} is outside building.def (0..{byte.MaxValue})";
            return false;
        }

        BuildingDefEntry? entry = BuildingDefLoader.GetModel((byte)modelNum);
        if (entry == null) {
            error = $"building.def model {modelNum} is missing or disabled";
            return false;
        }

        PmdFile pmd;
        try {
            pmd = BusDriver.Core.fs.Cache.LoadPmd(entry.PmdPath);
        } catch (Exception e) {
            error = $"model {modelNum} ({entry.PmdPath}) failed to load: {e.Message}";
            return false;
        }

        var (minZ, maxZ) = BuildingMeshTemplateLoader.ComputeModelBounds(pmd);
        float modelSpan = maxZ - minZ;

        var pmg = pmd.pmgFile;
        float startSpan = 0f;
        float centerSpan = 0f;
        bool hasCenter = false;
        bool hasTopGroups = false;

        for (int groupIndex = 0; groupIndex < pmg.groupCount; groupIndex++) {
            string name = pmg.groups[groupIndex].name.Text;
            if (name.Equals("start", StringComparison.OrdinalIgnoreCase)) {
                startSpan = GroupZSpan(pmg, groupIndex);
            } else if (name.Equals("center", StringComparison.OrdinalIgnoreCase)) {
                centerSpan = GroupZSpan(pmg, groupIndex);
                hasCenter = centerSpan > 1e-4f;
            }

            if (name.StartsWith("top", StringComparison.OrdinalIgnoreCase)) {
                hasTopGroups = true;
            }
        }

        bool continuous = hasCenter;
        if (continuous) {
            // A center-only model has no start cap geometry; reuse the center span so the first
            // piece still receives a usable length.
            if (startSpan <= 1e-4f) {
                startSpan = centerSpan > 1e-4f ? centerSpan : modelSpan;
            }
            if (centerSpan <= 1e-4f) {
                centerSpan = startSpan;
            }
        }

        float compositeSpan = entry.PlacementLength > 0f
            ? entry.PlacementLength
            : modelSpan;

        info = new BuildingModelInfo(
            continuous,
            hasTopGroups,
            (int)pmd.lookCount,
            entry.HasFixedLook ? entry.LookIndex : -1,
            compositeSpan,
            startSpan,
            centerSpan);
        return true;
    }

    static float GroupZSpan(PmgFile pmg, int groupIndex) {
        var group = pmg.groups[groupIndex];
        if (group.meshCount <= 0) {
            return 0f;
        }

        float min = float.PositiveInfinity;
        float max = float.NegativeInfinity;
        for (int meshIndex = 0; meshIndex < group.meshCount; meshIndex++) {
            int index = group.meshID + meshIndex;
            if (index < 0 || index >= pmg.meshes.Length || pmg.meshes[index] == null) {
                continue;
            }

            var mesh = pmg.meshes[index];
            int count = (int)mesh.vertsCount;
            for (int i = 0; i < count; i++) {
                float z = mesh.vertex[i].z;
                min = Math.Min(min, z);
                max = Math.Max(max, z);
            }
        }

        return max > min ? max - min : 0f;
    }
}

/// <summary>
/// Bridges an <see cref="MbdFile.Building"/> record (or a proposed edit of one) to
/// <see cref="BuildingSchemeGenerator"/>: resolves the scheme and the run caps from the MBD node
/// links, then converts the generated pieces back into MBD model/add arrays.
///
/// <para>Run caps follow the original rule: an edge continues a run when the node it shares with the
/// neighbouring edge references another <c>Building</c> origin with the same <c>buildingNum</c>.
/// <c>node0.backOrigin</c> is the previous edge, <c>node1.thisOrigin</c> the next one.</para>
/// </summary>
public static class BuildingSchemeBuilder {
    /// <summary>Generates the arrays for an existing origin from its stored fields.</summary>
    public static bool TryGenerateFor(
        MbdFile mbd,
        MbdFile.Building building,
        out BuildingSchemeResult result,
        out string error) {
        ArgumentNullException.ThrowIfNull(mbd);
        ArgumentNullException.ThrowIfNull(building);
        return TryGenerate(
            mbd,
            building.index0,
            building.index1,
            building.buildingNum,
            building.length,
            building.seed,
            building.firstBuilding,
            building.fbLook,
            GameFlags.GetFlag(building.flag, 1u),
            out result,
            out error);
    }

    /// <summary>Generates the arrays for a proposed building record (used by the editor dialog).</summary>
    public static bool TryGenerate(
        MbdFile mbd,
        uint index0,
        uint index1,
        uint buildingNum,
        float edgeLength,
        uint seed,
        uint firstBuilding,
        uint fbLook,
        bool noAcc,
        out BuildingSchemeResult result,
        out string error) {
        result = BuildingSchemeResult.Empty;
        error = "";
        ArgumentNullException.ThrowIfNull(mbd);

        BuildingSchemeDef? scheme = buildingNum <= int.MaxValue
            ? BuildingDefLoader.GetScheme((int)buildingNum)
            : null;
        if (scheme == null || !scheme.Enabled) {
            error = $"building.def has no enabled scheme {buildingNum}";
            return false;
        }

        int firstModel = firstBuilding < int.MaxValue ? (int)firstBuilding : -1;
        int firstLook = fbLook < int.MaxValue ? (int)fbLook : -1;
        bool startCap = !ContinuesRun(mbd, index0, buildingNum, previous: true);
        bool endCap = !ContinuesRun(mbd, index1, buildingNum, previous: false);

        return BuildingSchemeGenerator.TryGenerate(
            scheme,
            seed,
            edgeLength,
            firstModel,
            firstLook,
            noAcc,
            startCap,
            endCap,
            BuildingModelCatalog.Resolve,
            out result,
            out error);
    }

    /// <summary>Converts a generated result into MBD arrays (continuous layouts carry no add list).</summary>
    public static void ToMbdArrays(
        BuildingSchemeResult result,
        out MbdFile.Building.ModelData[] models,
        out MbdFile.Building.AddData[] adds) {
        ArgumentNullException.ThrowIfNull(result);
        models = new MbdFile.Building.ModelData[result.Pieces.Length];
        for (int i = 0; i < result.Pieces.Length; i++) {
            BuildingSchemePiece piece = result.Pieces[i];
            models[i] = new MbdFile.Building.ModelData {
                modelNum = (byte)piece.ModelIndex,
                baseLook = piece.BaseLook,
                topLook = piece.TopLook,
                accLook = piece.AccLook,
            };
        }

        if (result.Continuous) {
            adds = [];
            return;
        }

        adds = new MbdFile.Building.AddData[result.Pieces.Length];
        for (int i = 0; i < result.Pieces.Length; i++) {
            BuildingSchemePiece piece = result.Pieces[i];
            adds[i] = new MbdFile.Building.AddData {
                baseModel = piece.BaseVariant,
                topModel = piece.TopVariant,
                accModel = piece.AccVariant,
            };
        }
    }

    static bool ContinuesRun(MbdFile mbd, uint nodeIndex, uint buildingNum, bool previous) {
        if (nodeIndex >= mbd.nodeCount || nodeIndex >= mbd.nodes.Length) {
            return false;
        }

        MbdNode node = mbd.nodes[nodeIndex];
        uint originIndex = previous ? node.backOrigin : node.thisOrigin;
        if (originIndex == uint.MaxValue || originIndex >= mbd.originCount || originIndex >= mbd.origins.Length) {
            return false;
        }

        return mbd.origins[originIndex] is MbdFile.Building other
            && other.buildingNum == buildingNum;
    }
}
