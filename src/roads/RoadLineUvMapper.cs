using System.Collections.Generic;
using BusDriver.Core.fs;

namespace BusDriver;

public enum RoadLineKind {
    EdgeWhite,
    EdgeYellow,
    LaneDash,
    CenterSingle,
    CenterDouble,
}

/// <summary>
/// One road marking quad strip: lateral center offset from the road centerline,
/// half width in metres, the lines.dds U window used across the strip, and the
/// longitudinal V scale relative to the road column step (1 = center band, 0.5 = side lines).
/// </summary>
public readonly struct RoadLineStrip {
    public readonly float LateralOffset;
    public readonly float HalfWidth;
    public readonly float U0;
    public readonly float U1;
    public readonly float VScale;
    public readonly RoadLineKind Kind;

    public RoadLineStrip(
        float lateralOffset,
        float halfWidth,
        float u0,
        float u1,
        float vScale,
        RoadLineKind kind) {
        LateralOffset = lateralOffset;
        HalfWidth = halfWidth;
        U0 = u0;
        U1 = u1;
        VScale = vScale;
        Kind = kind;
    }
}

/// <summary>
/// Builds road marking strips from road_look flags: positions are hard-coded lane-line indices
/// (4.5/9/13.5 m) around the interpolated roadOffset, not laneCount fields. lines.dds is 128×256
/// with three usable bands: A = solid white, B = long white dash, C = yellow.
/// </summary>
public static class RoadLineUvMapper {
    // lines.dds UV windows measured from the texture bands.
    const float UWhiteSolid0 = 0.0f;
    const float UWhiteSolid1 = 0.265625f;
    const float UWhiteDash0 = 0.328125f;
    const float UWhiteDash1 = 0.578125f;
    const float UYellow0 = 0.7421875f;
    const float UYellow1 = 1.0f;

    /// <summary>0.16 m quad for side/dashed lines (visible width ≈10–12 cm through the atlas).</summary>
    const float SideHalfWidth = 0.08f;

    /// <summary>0.20 m yellow center band.</summary>
    const float CenterHalfWidth = 0.10f;

    /// <summary>Center band V advances one road-column step per column.</summary>
    const float CenterVScale = 1f;

    /// <summary>Side lines and the single center dash use half a road-column step.</summary>
    const float SideVScale = 0.5f;

    // Hard-coded lane-line indices (lane width 4.5 m).
    const float Lane1 = 4.5f;
    const float Lane2 = 9.0f;
    const float Lane3 = 13.5f;

    // centerLine==1 yellow band sits 4..24 cm outside the interpolated roadOffset.
    const float CenterBandInset = 0.04f;
    const float CenterBandWidth = 0.20f;
    const float CenterBandCenter = CenterBandInset + CenterBandWidth * 0.5f;

    public static bool ShouldGenerateLines(RoadLookData look) => look.HasLineMarkings();

    public static IReadOnlyList<RoadLineStrip> CollectStrips(RoadLookData look) {
        var strips = new List<RoadLineStrip>();

        // A. center markings
        if (look.centerLine == 1) {
            AddPair(strips, look, look.roadOffset + CenterBandCenter, CenterHalfWidth,
                UYellow0, UYellow1, CenterVScale, RoadLineKind.CenterDouble);
        } else if (look.centerLine == 2) {
            // Single 16 cm dashed line straddling the centerline (not one strip per side).
            strips.Add(new RoadLineStrip(look.roadOffset, SideHalfWidth,
                UWhiteDash0, UWhiteDash1, SideVScale, RoadLineKind.CenterSingle));
        }

        // B. side main line
        if (look.whiteStyle > 0) {
            float off = look.doubleWLine ? Lane3 : (look.useWhiteHalf ? Lane2 : Lane1);
            bool solid = look.whiteStyle == 1;
            AddPair(strips, look, look.roadOffset + off, SideHalfWidth,
                solid ? UWhiteSolid0 : UWhiteDash0,
                solid ? UWhiteSolid1 : UWhiteDash1,
                SideVScale,
                solid ? RoadLineKind.EdgeWhite : RoadLineKind.LaneDash);
        }

        // C. extra white lane dashes enabled by the 8th road_look field
        if (look.useWhiteHalf) {
            if (look.doubleWLine) {
                AddLaneDashPair(strips, look, look.roadOffset + Lane2);
                AddLaneDashPair(strips, look, look.roadOffset + Lane1);
            } else {
                AddLaneDashPair(strips, look, look.roadOffset + Lane1);
            }
        }

        return strips;
    }

    static void AddLaneDashPair(List<RoadLineStrip> strips, RoadLookData look, float offset) {
        AddPair(strips, look, offset, SideHalfWidth,
            UWhiteDash0, UWhiteDash1, SideVScale, RoadLineKind.LaneDash);
    }

    static void AddPair(
        List<RoadLineStrip> strips,
        RoadLookData look,
        float rightOffset,
        float halfWidth,
        float u0,
        float u1,
        float vScale,
        RoadLineKind kind) {
        strips.Add(new RoadLineStrip(-rightOffset, halfWidth, u0, u1, vScale, kind));
        strips.Add(new RoadLineStrip(+rightOffset, halfWidth, u0, u1, vScale, kind));
    }
}
