using System;
using System.Collections.Generic;
using System.Linq;
using BusDriver;
using BusDriver.Core.fs;

namespace BusDriver.Smoke;

/// <summary>
/// Road marking strip rules: hard-coded 4.5/9/13.5 m lane indices around the look's
/// roadOffset, one 16 cm dashed strip for centerLine==2 (not a mirrored pair), and the
/// longitudinal V step tied to the road column (center band full step, side lines half).
/// laneCount fields must not influence the result.
/// </summary>
internal static class LineMarkingTests {
    static int _checks;
    static int _failures;

    public static int Run() {
        _checks = 0;
        _failures = 0;

        var look24 = new RoadLookData {
            roadSize = 9f,
            roadOffset = 2.25f,
            doubleWLine = false,
            whiteStyle = 1,
            centerLine = 1,
            useWhiteHalf = true,
            laneCountLeft = 1,
            laneCountRight = 1,
        };
        var strips24 = RoadLineUvMapper.CollectStrips(look24);
        Check(strips24.Count == 6, $"look24 strip count 6 (got {strips24.Count})");
        CheckPair(strips24, 2.39f, 0.10f, 1f, "center yellow band ±2.39 half 0.10");
        CheckPair(strips24, 11.25f, 0.08f, 0.5f, "solid edge line ±11.25 half 0.08");
        CheckPair(strips24, 6.75f, 0.08f, 0.5f, "lane dash ±6.75 half 0.08");
        Check(strips24.Count(s => s.Kind == RoadLineKind.CenterDouble) == 2, "yellow band is a mirrored pair");
        Check(strips24.All(s => MathF.Abs(s.HalfWidth - 0.08f) < 1e-4f || MathF.Abs(s.HalfWidth - 0.10f) < 1e-4f),
            "strip widths are 0.16 m / 0.20 m");

        // laneCount must not influence the generated strips.
        var look24NoLanes = CloneWithLanes(look24, 0, 0);
        var strips24NoLanes = RoadLineUvMapper.CollectStrips(look24NoLanes);
        Check(strips24NoLanes.Count == strips24.Count, "laneCount does not change strip count");
        Check(strips24NoLanes.Zip(strips24).All(p =>
                MathF.Abs(p.First.LateralOffset - p.Second.LateralOffset) < 1e-6f),
            "laneCount does not change strip offsets");

        // centerLine == 2: one strip straddling the centerline, side-line V rate.
        var look2 = new RoadLookData {
            roadSize = 4.5f,
            roadOffset = 0f,
            centerLine = 2,
            whiteStyle = 0,
            useWhiteHalf = false,
        };
        var strips2 = RoadLineUvMapper.CollectStrips(look2);
        Check(strips2.Count == 1, $"centerLine==2 produces one strip (got {strips2.Count})");
        Check(strips2[0].Kind == RoadLineKind.CenterSingle, "centerLine==2 kind CenterSingle");
        Check(MathF.Abs(strips2[0].LateralOffset) < 1e-6f, "centerLine==2 strip centred on roadOffset");
        Check(MathF.Abs(strips2[0].VScale - 0.5f) < 1e-6f, "centerLine==2 uses side-line V rate");

        // centerLine==2 with double white lines: 1 center strip + two dash pairs.
        var look3 = new RoadLookData {
            roadSize = 9f,
            roadOffset = 0f,
            centerLine = 2,
            whiteStyle = 0,
            doubleWLine = true,
            useWhiteHalf = true,
        };
        var strips3 = RoadLineUvMapper.CollectStrips(look3);
        Check(strips3.Count(s => s.Kind == RoadLineKind.CenterSingle) == 1, "one center strip with doubleW");
        Check(strips3.Count == 5, $"centerLine==2 + doubleW + bit2 = 5 strips (got {strips3.Count})");

        // White style 0 + bit2 only: no primary edge line, only the 4.5 m dash pair.
        var lookNoEdge = new RoadLookData {
            roadSize = 9f,
            roadOffset = 2.25f,
            centerLine = 1,
            whiteStyle = 0,
            useWhiteHalf = true,
        };
        var stripsNoEdge = RoadLineUvMapper.CollectStrips(lookNoEdge);
        Check(stripsNoEdge.Count == 4, $"no whiteStyle: yellow pair + dash pair (got {stripsNoEdge.Count})");
        Check(stripsNoEdge.Count(s => s.Kind == RoadLineKind.EdgeWhite) == 0, "no primary edge line");

        // No style fields -> no markings.
        var lookNone = new RoadLookData { roadSize = 9f, roadOffset = 0f, centerLine = 0, whiteStyle = 0, useWhiteHalf = false };
        Check(!RoadLineUvMapper.ShouldGenerateLines(lookNone), "no style fields -> no markings");

        Console.WriteLine($"LineMarkingTests: checks={_checks}, failures={_failures}");
        if (_failures == 0) {
            Console.WriteLine("LineMarkingTests PASS");
        }

        return _failures == 0 ? 0 : 1;
    }

    static RoadLookData CloneWithLanes(RoadLookData source, int left, int right) {
        return new RoadLookData {
            roadSize = source.roadSize,
            roadOffset = source.roadOffset,
            textureLeft = source.textureLeft,
            textureRight = source.textureRight,
            doubleWLine = source.doubleWLine,
            whiteStyle = source.whiteStyle,
            centerLine = source.centerLine,
            useWhiteHalf = source.useWhiteHalf,
            laneCountLeft = left,
            laneCountRight = right,
            oneWay = source.oneWay,
            name = source.name,
        };
    }

    static void CheckPair(IReadOnlyList<RoadLineStrip> strips, float expectedAbs, float expectedHalf, float expectedVScale,
        string label) {
        var pair = strips.Where(s => MathF.Abs(MathF.Abs(s.LateralOffset) - expectedAbs) < 1e-3f).ToList();
        Check(pair.Count == 2, $"{label}: mirrored pair (got {pair.Count})");
        if (pair.Count != 2) {
            return;
        }

        Check(pair.All(s => MathF.Abs(s.HalfWidth - expectedHalf) < 1e-4f), $"{label}: half width");
        Check(pair.All(s => MathF.Abs(s.VScale - expectedVScale) < 1e-6f), $"{label}: V scale");
        Check(pair[0].LateralOffset < 0f && pair[1].LateralOffset > 0f, $"{label}: left/right sides");
    }

    static void Check(bool condition, string label) {
        _checks++;
        if (condition) {
            return;
        }

        _failures++;
        Console.WriteLine($"  [fail] {label}");
    }
}
