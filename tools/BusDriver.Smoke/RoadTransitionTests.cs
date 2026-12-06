using System;
using BusDriver.Core;
using BusDriver.Core.fs;
using BusDriver.Core.world;

namespace BusDriver.Smoke;

/// <summary>Engine-independent checks for the road material transition rules and map data.</summary>
static class RoadTransitionTests {
    public static int Run() {
        int checks = 0;
        int failures = 0;

        void Check(bool ok, string message) {
            checks++;
            if (!ok) {
                failures++;
                Console.WriteLine($"[FAIL] {message}");
            } else {
                Console.WriteLine($"[ok] {message}");
            }
        }

        var matA = new MbdFile.Road(0) { matNum = 1 };
        var matB = new MbdFile.Road(1) { matNum = 2 };
        var sameMat = new MbdFile.Road(2) { matNum = 1 };

        Check(RoadMaterialTransition.ShouldBuild(matB, matA), "different matNum builds a transition");
        Check(!RoadMaterialTransition.ShouldBuild(sameMat, matA), "same matNum skips the transition");
        Check(!RoadMaterialTransition.ShouldBuild(matB, null), "no backward neighbour skips the transition");

        Check(RoadMaterialTransition.ResolveMaskIndex(1, 2) == 0, "regular material pair uses mask 0");
        Check(RoadMaterialTransition.ResolveMaskIndex(7, 1) == 2, "snow previous material uses mask 2");
        Check(RoadMaterialTransition.ResolveMaskIndex(1, 8) == 2, "snow current material uses mask 2");
        Check(Math.Abs(RoadMaterialTransition.ResolveTextureVStep(true) - 1f) < 1e-6f,
            "half-step column V step is 1");
        Check(Math.Abs(RoadMaterialTransition.ResolveTextureVStep(false) - 3f) < 1e-6f,
            "regular column V step is 3");

        GamePaths.MountGameData();
        if (!GamePaths.ValidateBase(out _)) {
            Console.WriteLine("[FAIL] base data is not mounted");
            return 1;
        }

        var mbd = new MbdFile("/map/bus1.mbd");
        int boundaries = 0;
        int snowPairs = 0;
        int printed = 0;
        for (uint i = 0; i < mbd.originCount; i++) {
            if (mbd.origins[i] is not MbdFile.Road road || road.startIndex >= mbd.nodes.Length) {
                continue;
            }

            var node = mbd.nodes[road.startIndex];
            uint candidate = node.backOrigin;
            if (candidate == uint.MaxValue || candidate >= mbd.originCount
                || mbd.origins[candidate] is not MbdFile.Road previous
                || previous.endIndex != road.startIndex
                || previous.matNum == road.matNum) {
                continue;
            }

            boundaries++;
            if (RoadMaterialTransition.ResolveMaskIndex(previous.matNum, road.matNum) == 2) {
                snowPairs++;
            }

            if (printed < 12) {
                printed++;
                var start = mbd.nodes[road.startIndex];
                Console.WriteLine(
                    $"  boundary origin={i} prev={candidate} mat={previous.matNum}->{road.matNum} " +
                    $"at=({start.position.x:F1},{start.position.y:F1},{start.position.z:F1})");
            }
        }

        Check(boundaries > 0, $"bus1 contains material boundaries (found {boundaries}, snow pairs {snowPairs})");
        Console.WriteLine($"RoadTransitionTests checks={checks} failures={failures}");
        return failures == 0 ? 0 : 1;
    }
}
