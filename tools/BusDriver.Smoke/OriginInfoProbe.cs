using System;
using BusDriver.Core;
using BusDriver.Core.fs;

namespace BusDriver.Smoke;

/// <summary>
/// Map-object audit: dumps one MBD origin together with how it resolves against <c>model.def</c>,
/// or lists every <c>0x04 Model</c> origin in the map.
/// </summary>
internal static class OriginInfoProbe {
    public static int Run(string[] args) {
        GamePaths.MountGameData();
        if (!GamePaths.ValidateBase(out _)) {
            return 1;
        }

        var mbd = new MbdFile("/map/bus1.mbd");
        Console.WriteLine($"origins={mbd.originCount} nodes={mbd.nodeCount}");

        if (args.Length > 1 && args[1] == "mission-models") {
            int count = 0;
            for (uint i = 0; i < mbd.originCount; i++) {
                if (mbd.origins[i] is not MbdFile.MissionModel mission) {
                    continue;
                }

                count++;
                string names = mission.missionName == null || mission.missionName.Length == 0
                    ? "(none)"
                    : string.Join(",", mission.missionName.Select(t => $"{Token.GetString(t)}[{t}]"));
                var node = mission.nodeIndex < mbd.nodeCount ? mbd.nodes[mission.nodeIndex] : null;
                Console.WriteLine($"{i,5} modelNum={mission.modelNum,3} mat={mission.matNum,2} " +
                                  $"node={mission.nodeIndex,5} pos={Fmt(node?.position)} names={names}");
            }

            Console.WriteLine($"mission models: {count}");
            return 0;
        }

        if (args.Length > 1 && args[1] == "all-models") {
            for (uint i = 0; i < mbd.originCount; i++) {
                if (mbd.origins[i] is not MbdFile.Model model) {
                    continue;
                }

                var node = model.nodeIndex < mbd.nodeCount ? mbd.nodes[model.nodeIndex] : null;
                var entry = ModelDefLoader.GetModel(model.modelNum);
                string use = entry == null ? "missing" : entry.Enabled ? "true" : "false";
                Console.WriteLine($"{i,5} modelNum={model.modelNum,3} mat={model.matNum,2} node={model.nodeIndex,5} " +
                                  $"use={use,-7} pos={Fmt(node?.position)} rot={Fmt(model.rotation)} scale={Fmt(model.scale)}");
            }
            return 0;
        }

        if (args.Length > 1 && uint.TryParse(args[1], out uint index)) {
            if (index >= mbd.originCount) {
                Console.WriteLine($"origin {index} out of range");
                return 2;
            }

            var origin = mbd.origins[index];
            Console.WriteLine($"origin {index}: {origin?.GetType().Name} {origin}");
            if (origin is MbdFile.Model model) {
                var node = model.nodeIndex < mbd.nodeCount ? mbd.nodes[model.nodeIndex] : null;
                Console.WriteLine($"  modelNum={model.modelNum} mat={model.matNum} node={model.nodeIndex} " +
                                  $"pos={Fmt(node?.position)} rot={Fmt(model.rotation)} scale={Fmt(model.scale)} " +
                                  $"flag=0x{model.flag:X} dist={model.distance}");
                var entry = ModelDefLoader.GetModel(model.modelNum);
                Console.WriteLine(entry == null
                    ? "  model.def: no usable entry (empty path or index out of range)"
                    : $"  model.def: use={(entry.Enabled ? "true" : "false")} path={entry.PmdPath} " +
                      $"distance={entry.DistanceType}");
            }
        }

        return 0;
    }

    static string Fmt(Vec3? v) => v == null ? "-" : $"({v.Value.x:F2},{v.Value.y:F2},{v.Value.z:F2})";
}
