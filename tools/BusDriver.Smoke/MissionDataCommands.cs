using System;
using System.Globalization;
using System.Linq;
using BusDriver.Core;
using BusDriver.Core.Game;
using BusDriver.Core.fs;

namespace BusDriver.Smoke;

/// <summary>
/// Headless mission-data commands:
///   --dump-missions [base]
///   --dump-route &lt;mission-id&gt; [base]
/// All data is read through GamePaths.Vfs; data problems print the mission/field/reason and return
/// a non-zero exit code (no fallback to default vehicle/world origin).
/// </summary>
internal static class MissionDataCommands {
    public static int RunDumpMissions(string[] args) {
        if (!Mount(args, 1)) {
            return 1;
        }

        MissionCatalog catalog;
        try {
            catalog = MissionCatalogLoader.LoadCatalog();
        } catch (MissionDataException ex) {
            Console.Error.WriteLine($"MISSION DATA ERROR: {ex.Message}");
            return 1;
        }

        Console.WriteLine("=== Mission catalog ===");
        Console.WriteLine($"VFS route directory: {MissionCatalogLoader.RouteDirectory}");
        Console.WriteLine($"base: {GamePaths.BasePath}");
        Console.WriteLine($"route files: parsed={catalog.Entries.Count}, failed={catalog.Errors.Count}");

        int busLane = catalog.Entries.Count(e => e.ControllerKind == MissionControllerKind.BusLane);
        int prison = catalog.Entries.Count(e => e.ControllerKind == MissionControllerKind.Prison);
        int unknown = catalog.Entries.Count(e => e.ControllerKind == MissionControllerKind.Unknown);
        int listed = catalog.MenuEntries.Count;
        Console.WriteLine();
        Console.WriteLine($"{"ID",-22} {"CONTROLLER",-24} {"KIND",-10} {"MAP",-8} {"ICONS",-6} {"TIMETABLE",-32} ROUTE");
        foreach (MissionCatalogEntry entry in catalog.Entries) {
            Console.WriteLine(
                $"{entry.MissionId,-22} {entry.ControllerType,-24} {KindText(entry.ControllerKind),-10} " +
                $"{entry.MapName,-8} {entry.Icons.Length,-6} " +
                $"{entry.TimeTablePath,-32} {entry.RoutePath}");
        }

        Console.WriteLine();
        Console.WriteLine($"MISSION TYPES: bus_lane={busLane}, prison={prison}, unknown={unknown}, total={catalog.Entries.Count}");
        Console.WriteLine($"ROUTE MENU:    listed={listed} (所有有效线路都显示；icons: 0 的线路只是不绘制图标)");

        if (catalog.Errors.Count > 0) {
            Console.WriteLine();
            Console.WriteLine("=== Catalog errors ===");
            foreach (MissionCatalogError error in catalog.Errors) {
                Console.Error.WriteLine($"ERROR {error.RoutePath}: {error.Message}");
            }
            return 1;
        }
        return 0;
    }

    public static int RunDumpRoute(string[] args) {
        if (args.Length < 2 || string.IsNullOrWhiteSpace(args[1])) {
            Console.Error.WriteLine("usage: --dump-route <mission-id> [base]");
            return 2;
        }
        string missionId = args[1];
        if (!Mount(args, 2)) {
            return 1;
        }

        try {
            RouteDefinition route = RouteAssembler.LoadRoute(missionId);
            PrintRoute(route);
            return 0;
        } catch (MissionDataException ex) {
            Console.Error.WriteLine($"MISSION DATA ERROR: {ex.Message}");
            Console.Error.WriteLine($"  mission: {ex.MissionId}");
            Console.Error.WriteLine($"  field:   {ex.Field}");
            Console.Error.WriteLine($"  reason:  {ex.Detail}");
            return 1;
        } catch (Exception ex) {
            Console.Error.WriteLine($"MISSION DATA ERROR ({missionId}): {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
    }

    /// <summary>Mounts the game data and validates base/. Argument <paramref name="baseArgIndex"/> is the optional base path.</summary>
    static bool Mount(string[] args, int baseArgIndex) {
        string basePath = args.Length > baseArgIndex ? args[baseArgIndex] : null;
        if (!string.IsNullOrWhiteSpace(basePath)) {
            GamePaths.MountGameData(basePath);
        } else {
            GamePaths.MountGameData();
        }
        if (!GamePaths.ValidateBase(out string reason)) {
            Console.Error.WriteLine($"ERROR: 游戏数据未挂载或无效: {reason}");
            return false;
        }
        return true;
    }

    static void PrintRoute(RouteDefinition route) {
        Console.WriteLine($"=== Mission {route.MissionId} ===");
        Console.WriteLine($"mission id:   {route.MissionId}");
        Console.WriteLine($"mission unit: {route.MissionUnitName}");
        Console.WriteLine($"route:        {route.RoutePath}");
        Console.WriteLine($"controller:   {route.ControllerType} ({KindText(route.ControllerKind)})");
        Console.WriteLine($"map:          {route.MapName} -> {route.MapPath} (exists)");
        Console.WriteLine($"vehicle:      {route.VehicleUnitName} -> {route.VehicleSiiPath}");
        Console.WriteLine($"  unit:       {route.VehicleDataUnitName} (case-insensitive name match: {Bool(route.VehicleUnitNameMatchedCaseInsensitively)})");
        Console.WriteLine($"  model:      {route.VehicleModelPath}");
        Console.WriteLine($"  collision:  {route.VehicleCollisionPath}");
        Console.WriteLine($"timetable:    {route.TimeTablePath}");
        Console.WriteLine(route.TimetableAvailable
            ? "timetable mode: per-stop countdown (driving_times + bus_stop_times present)"
            : $"timetable mode: NO COUNTDOWN - {route.TimetableUnavailableReason}");
        Console.WriteLine($"time limit:   {route.TimeLimit} s (bonus {route.BonusTimeLimit} s)");
        Console.WriteLine($"desc:         short='{route.ShortDesc}' long='{route.LongDesc}'");

        Console.WriteLine();
        Console.WriteLine("--- spawn ---");
        Console.WriteLine($"position:     {Vec(route.Spawn.Position)}");
        Console.WriteLine($"forward:      {Vec(route.Spawn.Forward)}");
        Console.WriteLine($"heading:      {F(route.Spawn.HeadingDegrees)}° (atan2(x,z), 0°=+Z, 90°=+X)");
        Console.WriteLine($"mbd node:     {route.Spawn.MbdNodeIndex}");
        Console.WriteLine($"evidence:     {route.Spawn.Evidence}");

        Console.WriteLine();
        Console.WriteLine("--- environment ---");
        Console.WriteLine($"sun_idx:      [{string.Join(", ", route.SunIndices)}]");
        for (int i = 0; i < route.Suns.Length; i++) {
            SunDef sun = route.Suns[i];
            Console.WriteLine(
                $"  sun[{i}] idx={sun.Index} name={sun.Name} ambient={Ints(sun.Ambient)} diffuse={Ints(sun.Diffuse)} " +
                $"specular={Ints(sun.Specular)} environment={Ints(sun.Environment)} skybox={Ints(sun.SkyboxColor)} " +
                $"direction={Floats(sun.Direction)} lamps={Bool(sun.Lamps)} night={Bool(sun.Night)} model={sun.SunModel ?? ""}");
        }
        Console.WriteLine($"sky_idx:      [{string.Join(", ", route.SkyIndices)}]");
        for (int i = 0; i < route.Skies.Length; i++) {
            SkyDef sky = route.Skies[i];
            Console.WriteLine(
                $"  sky[{i}] idx={sky.Index} name={sky.Name} side={sky.SideTexture ?? ""} top={sky.TopTexture ?? ""} " +
                $"fog={Ints(sky.FogColor)} density={F(sky.FogDensity)} rain={Bool(sky.Rain)} snow={Bool(sky.Snow)}");
        }
        Console.WriteLine($"icons:        [{string.Join(", ", route.Icons)}]" +
            (route.Icons.Length == 0 ? " (no icon artwork; route is still listed)" : ""));

        Console.WriteLine();
        Console.WriteLine($"--- stops ({route.Stops.Length}, from bus_line_data_table.data_table) ---");
        Console.WriteLine(
            $"{"order",-5} {"stopID",-7} {"stopNum",-8} {"nodeIdx",-8} {"origin",-7} " +
            $"{"position",-28} {"heading",-8} {"approach",-9} {"drive",-6} {"dwell",-6} {"arrive",-7} {"depart",-7} " +
            $"{"enter",-6} {"maxLeave",-9} {"cameraDist",-11} bus_stop.def");
        foreach (RouteStopDefinition stop in route.Stops) {
            Console.WriteLine(
                $"{stop.Order,-5} {stop.StopId,-7} {stop.StopNum,-8} {stop.MbdNodeIndex,-8} {stop.BusStopOriginIndex,-7} " +
                $"{Vec(stop.Position),-28} {F(stop.HeadingDegrees) + "°",-8} {F(stop.ApproachHeadingDegrees) + "°",-9} " +
                $"{Sched(stop.PlannedDriveSeconds),-6} {Sched(stop.PlannedDwellSeconds),-6} " +
                $"{Sched(stop.PlannedArrivalSeconds),-7} {Sched(stop.PlannedDepartureSeconds),-7} {stop.EnteringPassengers,-6} {stop.MaxLeavingPassengers,-9} " +
                $"{F(stop.CameraDistanceToStop),-11} {stop.BusStopDefName}");
            Console.WriteLine(
                $"      passengerModel: {(stop.PassengerModelPath.Length == 0 ? "(数据未提供)" : stop.PassengerModelPath)}" +
                $"  pointer: {stop.TimetablePointer}  camera: {stop.CameraPlacementRaw}");
        }

        Console.WriteLine();
        Console.WriteLine($"totals: driving={Sched(route.TotalDrivingSeconds)} s");
        Console.WriteLine($"        dwell={Sched(route.TotalDwellSeconds)} s, planned_total={Sched(route.TotalPlannedSeconds)} s, time_limit={route.TimeLimit} s");
        Console.WriteLine();
        if (route.QuestPointCount == 0) {
            Console.WriteLine("quest points: 0 (no MBD quest_point_item matched this mission)");
        } else {
            Console.WriteLine($"quest points: {route.QuestPointCount} (MBD quest_point_item, origin 0x0D)");
            for (int i = 0; i < route.QuestPointCount; i++) {
                Vec3 position = route.QuestPointPositions[i];
                Console.WriteLine(
                    $"  [{i}] node={route.QuestNodeIndexes[i]} " +
                    $"position=({position.x:0.###},{position.y:0.###},{position.z:0.###})");
            }
        }

        Console.WriteLine();
        Console.WriteLine(
            "NOTE: bus_line_data.node_index is a BusStop.stopID (verified 5/5 on airport1), not an MBD node index; " +
            "camera placements are cinematic stop views and are not used as the vehicle pose.");
    }

    static string KindText(MissionControllerKind kind) => kind switch {
        MissionControllerKind.BusLane => "bus_lane",
        MissionControllerKind.Prison => "prison",
        _ => "unknown",
    };

    static string Bool(bool value) => value ? "true" : "false";

    /// <summary>Scheduled seconds; -1 means "no timetable for this route".</summary>
    static string Sched(int seconds) => seconds < 0 ? "-" : seconds.ToString(CultureInfo.InvariantCulture);

    static string Vec(Vec3 v) => $"({F(v.x)}, {F(v.y)}, {F(v.z)})";

    static string Ints(int[] values) => $"({string.Join(", ", values)})";

    static string Floats(float[] values) => $"({string.Join(", ", values.Select(F))})";

    static string F(float value) => value.ToString("0.###", CultureInfo.InvariantCulture);
}
