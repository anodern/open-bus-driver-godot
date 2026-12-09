using BusDriver.Core;
using BusDriver.Core.fs;
using BusDriver.Core.terrain;

namespace BusDriver.Smoke;

/// <summary>Validates profile continuity between consecutive road terrain strips.</summary>
static class TerrainBoundaryValidator {
    const float MaxPositionDelta = 0.05f;

    public static int Run(MbdFile mbd) {
        TerrainDefLoader.EnsureLoaded();
        RoadDefLoader.EnsureLoaded();
        int issues = 0;
        int checkedPairs = 0;
        float worstDelta = 0f;
        var largestAnchorMoves = new List<(float Delta, uint Current, uint Previous, bool IsLeft, Vec3 Position)>();

        for (uint i = 0; i < mbd.originCount; i++) {
            if (mbd.origins[i] is not MbdFile.Road current
                || GameFlags.GetFlag(current.flag, (uint)MbdFile.Road.Flag.Terrain)) {
                continue;
            }

            foreach (bool isLeft in new[] { true, false }) {
                var side = isLeft ? current.dataLeft : current.dataRight;
                int currentRows = RoadTerrainAdjacency.ResolveLinkedRowCount(
                    mbd, current, isLeft, side);
                if (currentRows == 0) {
                    continue;
                }

                var previous = RoadTerrainAdjacency.GetBackwardSide(mbd, current, isLeft);
                if (!previous.IsValid || previous.OriginIndex >= mbd.originCount) {
                    continue;
                }

                var previousOrigin = mbd.origins[previous.OriginIndex];
                var previousRoad = previousOrigin as MbdFile.Road;
                int previousRows = previous.RowCount;

                var currentProfile = TerrainDefLoader.GetProfile(side.terrType);
                var previousEnd = TerrainBoundarySampler.SampleForwardAnchor(
                    previous.Profile,
                    previous.Coef,
                    previousRows,
                    0f,
                    previous.RowCount,
                    previous.Noise,
                    TerrainCrossSectionFrame.None);
                var currentStart = TerrainBoundarySampler.SampleBackwardAnchor(
                    previous,
                    currentProfile,
                    side.terrCoef,
                    currentRows,
                    0f,
                    side.terrQuad,
                    TerrainNoiseSampler.Resolve(current.flag, isLeft),
                    TerrainCrossSectionFrame.None);

                if (previousRoad != null) {
                    Vec3 previousAnchor = RoadTerrainBoundaryGeometry.ResolveAnchor(
                        mbd, previousRoad, isLeft, atEnd: true);
                    Vec3 unadjustedAnchor = RoadTerrainBoundaryGeometry.ResolveAnchor(
                        mbd, current, isLeft, atEnd: false);
                    float anchorMove = Distance(previousAnchor, unadjustedAnchor);
                    if (anchorMove > 0.05f) {
                        largestAnchorMoves.Add((anchorMove, i, previous.OriginIndex, isLeft,
                            mbd.nodes[current.startIndex].position));
                    }
                }
                // Compare only rows that both serialized topologies actually own. Different
                // quad counts overlap at the junction; inventing rows and collapsing them to
                // one outer vertex is the triangle-fan bug this validator must not reintroduce.
                int commonRows = Math.Min(previousEnd.Length, currentStart.Length);
                float delta = 0f;
                for (int row = 0; row < commonRows; row++) {
                    delta = MathF.Max(delta,
                        MathF.Abs(previousEnd[row].LateralDistance - currentStart[row].LateralDistance));
                    delta = MathF.Max(delta,
                        MathF.Abs(previousEnd[row].HeightY - currentStart[row].HeightY));
                }

                checkedPairs++;
                worstDelta = MathF.Max(worstDelta, delta);
                if (delta > MaxPositionDelta) {
                    issues++;
                    if (issues <= 10) {
                        Console.WriteLine(
                            $"  origin {i} side={(isLeft ? "L" : "R")} prev={previous.OriginIndex} " +
                            $"profileDelta={delta:F3} prevRows={previousRows} currentRows={currentRows}");
                    }
                }
            }
        }

        Console.WriteLine(
            $"TerrainBoundaryValidator: roadPairs={checkedPairs} issues={issues} " +
            $"worstProfileDelta={worstDelta:F3}m threshold={MaxPositionDelta}m");
        if (largestAnchorMoves.Count > 0) {
            int overOneMeter = largestAnchorMoves.Count(item => item.Delta > 1f);
            int overFiveMeters = largestAnchorMoves.Count(item => item.Delta > 5f);
            Console.WriteLine(
                $"  intentionalAnchorDifferences={largestAnchorMoves.Count} over1m={overOneMeter} over5m={overFiveMeters}");
            foreach (var item in largestAnchorMoves.OrderByDescending(item => item.Delta).Take(12)) {
                Console.WriteLine(
                    $"  anchorMove={item.Delta:F2} current={item.Current} prev={item.Previous} " +
                    $"side={(item.IsLeft ? "L" : "R")} " +
                    $"pos=({item.Position.x:F1},{item.Position.y:F1},{item.Position.z:F1})");
            }
        }
        return issues > 0 ? 1 : 0;
    }

    static float Distance(Vec3 a, Vec3 b) {
        float dx = a.x - b.x;
        float dy = a.y - b.y;
        float dz = a.z - b.z;
        return MathF.Sqrt(dx * dx + dy * dy + dz * dz);
    }

}
