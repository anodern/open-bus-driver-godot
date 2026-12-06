using BusDriver.Core.fs;

namespace BusDriver.Core.world;

/// <summary>
/// Rules for the original road appearance transition: when two consecutive road segments share the
/// same specification but use different asphalt materials, the first longitudinal column of the new
/// segment is replaced by a blended patch. This class stays engine-independent; mesh/material work
/// lives in the Godot layer.
/// </summary>
public static class RoadMaterialTransition {
    /// <summary>Winter/snow asphalt entries in <c>road.def</c>; they use the third transition mask.</summary>
    public const uint SnowMaterialA = 7;
    public const uint SnowMaterialB = 8;

    /// <summary>Mask index used for snow/ice asphalt.</summary>
    public const int SnowMaskIndex = 2;

    /// <summary>Default mask for every other material pair (the original's 0/1 predicate is not reproduced).</summary>
    public const int DefaultMaskIndex = 0;

    /// <summary>
    /// True when <paramref name="previous"/> is a road whose asphalt material differs from
    /// <paramref name="road"/>. Only the backward neighbour matters; the original does not build a
    /// forward patch.
    /// </summary>
    public static bool ShouldBuild(MbdFile.Road road, MbdFile.Road? previous) {
        return previous != null && previous.matNum != road.matNum;
    }

    /// <summary>Transition mask index: snow/ice pairs use the third mask, everything else the default.</summary>
    public static int ResolveMaskIndex(uint previousMaterial, uint currentMaterial) {
        return IsSnowMaterial(previousMaterial) || IsSnowMaterial(currentMaterial)
            ? SnowMaskIndex
            : DefaultMaskIndex;
    }

    public static bool IsSnowMaterial(uint material) {
        return material is SnowMaterialA or SnowMaterialB;
    }

    /// <summary>
    /// V step per road column, in texture periods: 1 for a 5 m half-step column, 3 for a 15 m
    /// column. This keeps the original 0.2 periods per metre regardless of the actual curve length.
    /// </summary>
    public static float ResolveTextureVStep(bool halfRoadStep) {
        return halfRoadStep ? 1f : 3f;
    }
}
