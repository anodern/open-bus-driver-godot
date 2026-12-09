using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using BusDriver.Core;
using BusDriver.Core.Game;
using BusDriver.Core.fs;
using BusDriver.Core.Vfs;

namespace BusDriver.Smoke;

/// <summary>
/// Headless mission-data tests:
///  - real data: catalog shape (42 routes, 39 bus_lane / 3 prison) and full airport1 assembly
///    (5 stops, stopID→BusStop→MBD node chain, timetable math, spawn, environment, vehicle);
///  - synthetic data: one complete in-memory route (proves the loader is not tied to airport1);
///  - negative cases: missing resources, broken references, node out of range, array mismatches,
///    unsupported controller, bad camera placement, invalid sun index. Every negative case must
///    raise MissionDataException with the expected field, never fall back silently.
/// </summary>
internal static class MissionDataTests {
    static int _checks;
    static int _failures;

    public static int RunStandalone() {
        GamePaths.MountGameData();
        if (!GamePaths.ValidateBase(out string reason)) {
            Console.Error.WriteLine($"MissionDataTests SKIP: 游戏数据未挂载或无效: {reason}");
            return 1;
        }
        return Run();
    }

    public static int Run() {
        _checks = 0;
        _failures = 0;
        Console.WriteLine("=== MissionDataTests ===");
        Checked("catalog (real data)", RealCatalog);
        Checked("route menu inclusion (real data)", MenuInclusion);
        Checked("airport1 assembly (real data)", RealAirport1);
        Checked("prison routes assembly (real data)", RealPrisonRoutes);
        Checked("bus stop plate variants (real data)", RealBusStopPlates);
        Checked("mission model route filter (real data)", RealMissionModelFilter);
        Checked("mission model filter names (synthetic)", SyntheticMissionModelFilter);
        Checked("synthetic positive route", SyntheticPositive);
        Checked("synthetic: missing timetable = no countdown", SyntheticNoTimetable);
        Checked("synthetic: data_table count mismatch", NegativeDataTableCountMismatch);
        Checked("synthetic: unresolved timetable pointer", NegativeUnresolvedPointer);
        Checked("synthetic: missing node_index", NegativeMissingNodeIndex);
        Checked("synthetic: stopID not found in MBD", NegativeStopIdNotFound);
        Checked("synthetic: BusStop nodeIndex out of range", NegativeNodeIndexOutOfRange);
        Checked("synthetic: partial timetable", NegativePartialTimetable);
        Checked("synthetic: declared timetable without entries", NegativeDeclaredTimetableWithoutEntries);
        Checked("synthetic: unsupported controller", NegativeUnsupportedController);
        Checked("synthetic: missing timetable resource", NegativeMissingTimetable);
        Checked("synthetic: missing vehicle unit", NegativeMissingVehicle);
        Checked("synthetic: vehicle model resource missing", NegativeMissingVehicleModel);
        Checked("synthetic: bad camera placement", NegativeBadCameraPlacement);
        Checked("synthetic: invalid sun index", NegativeInvalidSunIndex);
        Checked("catalog: missing map resource is an error", CatalogMissingMap);

        Console.WriteLine($"checks={_checks}, failures={_failures}");
        if (_failures == 0) {
            Console.WriteLine("MissionDataTests PASS");
            return 0;
        }
        Console.Error.WriteLine($"MissionDataTests FAIL ({_failures})");
        return 1;
    }

    // ---------------------------------------------------------------- real data

    static void RealCatalog() {
        MissionCatalog catalog = MissionCatalogLoader.LoadCatalog();
        Check("catalog errors", catalog.Errors.Count == 0, DescribeErrors(catalog));
        Check("catalog entries=42", catalog.Entries.Count == 42, $"actual {catalog.Entries.Count}");
        Check("bus_lane=39",
            catalog.Entries.Count(e => e.ControllerKind == MissionControllerKind.BusLane) == 39);
        Check("prison=3",
            catalog.Entries.Count(e => e.ControllerKind == MissionControllerKind.Prison) == 3);

        MissionCatalogEntry entry = MissionCatalogLoader.LoadEntry("airport1");
        Check("airport1 id", entry.MissionId == "airport1", entry.MissionId);
        Check("airport1 unit", entry.UnitName == "mission.airport1", entry.UnitName);
        Check("airport1 route", entry.RoutePath == "def/route/airport1.sii", entry.RoutePath);
        Check("airport1 controller", entry.ControllerType == MissionControllerTypes.BusLane, entry.ControllerType);
        Check("airport1 map", entry.MapName == "bus1" && entry.MapPath == "/map/bus1.mbd", entry.MapPath);
        Check("airport1 map exists", entry.MapExists);
        Check("airport1 vehicle declared", entry.VehicleUnitName.StartsWith("vehicle.", StringComparison.OrdinalIgnoreCase), entry.VehicleUnitName);
        Check("airport1 timetable", entry.TimeTablePath == "def/mission/airport1.sii", entry.TimeTablePath);
        Check("airport1 time limit", entry.TimeLimit == 250, $"{entry.TimeLimit}");

        // id resolution is tolerant but must stay deterministic
        Check("LoadEntry(mission.airport1)",
            MissionCatalogLoader.LoadEntry("mission.airport1").MissionId == "airport1");
        Check("LoadEntry(AIRPORT1)",
            MissionCatalogLoader.LoadEntry("AIRPORT1").MissionId == "airport1");
        ExpectField("LoadEntry(no-such-mission)", "mission_id",
            () => MissionCatalogLoader.LoadEntry("no-such-mission"));
    }

    static void MenuInclusion() {
        // Original route list page: every valid route is listed. A route without icon slots
        // (shipped data: city3r) is shown with no icon artwork, not hidden.
        MissionCatalog catalog = MissionCatalogLoader.LoadCatalog();
        Check("menu lists every route", catalog.MenuEntries.Count == catalog.Entries.Count,
            $"menu {catalog.MenuEntries.Count} of {catalog.Entries.Count}");
        Check("menu listed=42", catalog.MenuEntries.Count == 42, $"actual {catalog.MenuEntries.Count}");

        MissionCatalogEntry airport1 = catalog.Entries.First(e =>
            e.MissionId.Equals("airport1", StringComparison.OrdinalIgnoreCase));
        Check("airport1 present in menu",
            catalog.MenuEntries.Contains(airport1));
        Check("airport1 icons=4", airport1.Icons.Length == 4, $"actual {airport1.Icons.Length}");

        MissionCatalogEntry city3 = catalog.Entries.First(e =>
            e.RoutePath.EndsWith("city3r.sii", StringComparison.OrdinalIgnoreCase));
        Check("city3 icons=0", city3.Icons.Length == 0, $"actual {city3.Icons.Length}");
        Check("city3 present in menu", catalog.MenuEntries.Contains(city3));
        Check("city3 kept in catalog", catalog.Entries.Count(e => e.MissionId == city3.MissionId) == 1);
    }

    static void RealAirport1() {
        RouteDefinition route = RouteAssembler.LoadRoute("airport1");

        Check("controller", route.ControllerKind == MissionControllerKind.BusLane);
        Check("map path", route.MapPath == "/map/bus1.mbd", route.MapPath);
        Check("stop count (data_table)", route.Stops.Length == 5, $"actual {route.Stops.Length}");
        Check("time limit", route.TimeLimit == 250, $"{route.TimeLimit}");
        Check("bonus time limit", route.BonusTimeLimit == 100, $"{route.BonusTimeLimit}");
        Check("no quest points on a bus-lane route", route.QuestPointCount == 0, $"{route.QuestPointCount}");

        uint[] stopIds = route.Stops.Select(s => s.StopId).ToArray();
        uint[] nodeIndices = route.Stops.Select(s => s.MbdNodeIndex).ToArray();
        ushort[] stopNums = route.Stops.Select(s => s.StopNum).ToArray();
        CheckSequence("stopID chain", [490u, 199u, 189u, 202u, 406u], stopIds);
        CheckSequence("MBD node indices", [15340u, 12548u, 11823u, 12896u, 13169u], nodeIndices);
        CheckSequence("stopNum", new ushort[] { 22, 3, 19, 19, 7 }, stopNums);

        CheckVec("stop0 pos", route.Stops[0].Position, 1052.72f, -0.5f, 557.8f);
        CheckVec("stop1 pos", route.Stops[1].Position, 1058.521f, -0.5f, 532.674f);
        CheckVec("stop2 pos", route.Stops[2].Position, 1363.285f, 5.4f, 1321.745f);
        CheckVec("stop3 pos", route.Stops[3].Position, 2230.281f, -0.1f, 1300.36f);
        CheckVec("stop4 pos", route.Stops[4].Position, 2266.527f, 12.3f, 2360.582f);

        CheckNear("stop0 heading", -102.0f, route.Stops[0].HeadingDegrees, 0.6f);
        CheckNear("stop2 heading", 92.0f, route.Stops[2].HeadingDegrees, 0.6f);
        CheckNear("stop3 heading", 159.0f, route.Stops[3].HeadingDegrees, 0.6f);
        CheckNear("stop4 heading", 89.0f, route.Stops[4].HeadingDegrees, 0.6f);

        // Docking heading = leg direction into the stop (previous → this); first stop = first leg.
        // These are the polyline segment yaws from the recon probe (167.001 / 21.118 / 91.413 / 1.958).
        CheckNear("stop0 approach", 167.0f, route.Stops[0].ApproachHeadingDegrees, 0.6f);
        CheckNear("stop1 approach", 167.0f, route.Stops[1].ApproachHeadingDegrees, 0.6f);
        CheckNear("stop2 approach", 21.118f, route.Stops[2].ApproachHeadingDegrees, 0.6f);
        CheckNear("stop3 approach", 91.413f, route.Stops[3].ApproachHeadingDegrees, 0.6f);
        CheckNear("stop4 approach", 1.958f, route.Stops[4].ApproachHeadingDegrees, 0.6f);
        CheckVec("stop1 approach forward", route.Stops[1].ApproachForward, 0.22496f, 0f, -0.97435f);
        CheckNear("spawn heading equals stop0 approach", 0f,
            MathF.Abs(route.Spawn.HeadingDegrees - route.Stops[0].ApproachHeadingDegrees), 0.001f);

        // spawn position = first resolved node; heading follows the first route leg (stop0→stop1),
        // because the map bus-stop node.direction points at the stand/side of the road, not along it.
        Check("spawn node", route.Spawn.MbdNodeIndex == 15340, $"{route.Spawn.MbdNodeIndex}");
        CheckVec("spawn position", route.Spawn.Position, 1052.72f, -0.5f, 557.8f);
        CheckVec("spawn forward", route.Spawn.Forward, 0.22496f, 0f, -0.97435f);
        CheckNear("spawn heading = first leg", 167.0f, route.Spawn.HeadingDegrees, 0.6f);
        float nodeHeadingDelta = MathF.Abs(route.Spawn.HeadingDegrees - route.Stops[0].HeadingDegrees);
        if (nodeHeadingDelta > 180f) {
            nodeHeadingDelta = 360f - nodeHeadingDelta;
        }
        CheckNear("spawn heading differs from node dir", 91.0f, nodeHeadingDelta, 1.0f);
        CheckContains("spawn evidence no-spawn-key", route.Spawn.Evidence, "无 spawn/start");
        CheckContains("spawn evidence first-leg", route.Spawn.Evidence, "首段");
        CheckContains("spawn evidence camera", route.Spawn.Evidence, "bus_stop_cameras[0]");
        CheckContains("spawn evidence no-guess", route.Spawn.Evidence, "未按最近站点");

        // Arrays: driving_times[i] = leg i→i+1, bus_stop_times[i] = dwell at stop i.
        CheckSequence("driving_times", [6, 65, 66, 77, 0], route.Stops.Select(s => s.PlannedDriveSeconds).ToArray());
        CheckSequence("bus_stop_times", [0, 7, 6, 9, 12], route.Stops.Select(s => s.PlannedDwellSeconds).ToArray());
        CheckSequence("entering_passengers", [0, 9, 7, 11, 0], route.Stops.Select(s => s.EnteringPassengers).ToArray());
        CheckSequence("max_leaving_passengers", [0, 0, 1, 2, 99], route.Stops.Select(s => s.MaxLeavingPassengers).ToArray());
        CheckSequence("arrival", [0, 6, 78, 150, 236], route.Stops.Select(s => s.PlannedArrivalSeconds).ToArray());
        CheckSequence("departure", [0, 13, 84, 159, 248], route.Stops.Select(s => s.PlannedDepartureSeconds).ToArray());
        Check("total planned 248", route.TotalPlannedSeconds == 248, $"{route.TotalPlannedSeconds}");
        Check("total driving 214", route.TotalDrivingSeconds == 214, $"{route.TotalDrivingSeconds}");
        Check("total dwell 34", route.TotalDwellSeconds == 34, $"{route.TotalDwellSeconds}");
        Check("planned <= time_limit", route.TotalPlannedSeconds <= route.TimeLimit,
            $"{route.TotalPlannedSeconds} > {route.TimeLimit}");

        CheckSequence("timetable pointers",
            ["_nameless.1072.FFB8", "_nameless.106C.57C8", "_nameless.106C.57E0", "_nameless.106C.57B0", "_nameless.107C.CFF0"],
            route.Stops.Select(s => s.TimetablePointer).ToArray());
        CheckSequence("BusStop origin indices", [6826u, 5432u, 5073u, 5583u, 5716u],
            route.Stops.Select(s => s.BusStopOriginIndex).ToArray());

        CheckSequence("passengers[0] empty", new[] { "" }, new[] { route.Stops[0].PassengerModelPath });
        Check("passengers[1..3] crowd", route.Stops.Skip(1).Take(3)
            .All(s => s.PassengerModelPath == "model/misc/people/crowd.pmd"));
        Check("passengers[4] empty", route.Stops[4].PassengerModelPath.Length == 0);

        // vehicle: unit name is resolved case-insensitively over VFS "vehicle/*.sii"; the shipped
        // route data may point at different driveable units over time, so assert the resolution
        // invariants instead of hard-coding one vehicle id.
        Check("vehicle sii non-empty", !string.IsNullOrWhiteSpace(route.VehicleSiiPath), route.VehicleSiiPath);
        Check("vehicle sii exists", GamePaths.Vfs.Exists(route.VehicleSiiPath), route.VehicleSiiPath);
        Check("vehicle unit matches mission declaration",
            string.Equals(route.VehicleUnitName, route.VehicleDataUnitName, StringComparison.OrdinalIgnoreCase),
            $"{route.VehicleUnitName} vs {route.VehicleDataUnitName}");
        Check("vehicle unit matches file stem",
            string.Equals(route.VehicleDataUnitName,
                "vehicle." + Path.GetFileNameWithoutExtension(route.VehicleSiiPath), StringComparison.OrdinalIgnoreCase),
            $"{route.VehicleDataUnitName} vs {route.VehicleSiiPath}");
        Check("vehicle case-insensitive flag consistent",
            route.VehicleUnitNameMatchedCaseInsensitively ==
            !string.Equals(route.VehicleUnitName, route.VehicleDataUnitName, StringComparison.Ordinal),
            $"matched={route.VehicleUnitNameMatchedCaseInsensitively}");
        Check("vehicle model path non-empty", !string.IsNullOrWhiteSpace(route.VehicleModelPath), route.VehicleModelPath);
        Check("vehicle collision path non-empty", !string.IsNullOrWhiteSpace(route.VehicleCollisionPath), route.VehicleCollisionPath);
        Check("vehicle model exists", GamePaths.Vfs.Exists(route.VehicleModelPath), route.VehicleModelPath);
        Check("vehicle collision exists", GamePaths.Vfs.Exists(route.VehicleCollisionPath), route.VehicleCollisionPath);

        // environment
        CheckSequence("sun_idx", [13], route.SunIndices);
        CheckSequence("sky_idx", [0], route.SkyIndices);
        Check("sun name", route.Suns.Length == 1 && route.Suns[0].Name == "airport1",
            route.Suns.Length == 1 ? route.Suns[0].Name : $"count {route.Suns.Length}");
        Check("sun model", route.Suns[0].SunModel == "/model/flare/sun.pmd", route.Suns[0].SunModel);
        Check("sky name", route.Skies.Length == 1 && route.Skies[0].Name == "clear",
            route.Skies.Length == 1 ? route.Skies[0].Name : $"count {route.Skies.Length}");
        Check("icons=4", route.Icons.Length == 4, $"actual {route.Icons.Length}");
        Check("icons contains e_airport", route.Icons.Contains("e_airport"));

        // cameras: decoded placements are cinematic views, used only as evidence
        CheckNear("camera0 distance", 18.012f, route.Stops[0].CameraDistanceToStop, 0.01f);
        CheckNear("camera4 distance", 10.229f, route.Stops[4].CameraDistanceToStop, 0.01f);
        Check("camera0 placement", route.Stops[0].HasCameraPlacement);
        CheckVec("camera0 position", route.Stops[0].CameraPlacement.Position, 1062.329f, 0.477f, 542.597f);
    }

    // ---------------------------------------------------------------- prison (real data)

    /// <summary>
    /// The three shipped prison routes use <c>controller_type: prison_mission_ctrl</c> and carry
    /// <c>entering_passengers</c> with a single entry (prison1 = 9, prison3 = 12, prison4 = 10) plus an
    /// empty <c>max_leaving_passengers</c>, while their timetables declare 13/11/8 stops. S4 assembles
    /// them by padding missing per-stop entries with 0 (documented inference, plan §6.5) and checks the
    /// prison scoring policy end-to-end: arrival is forwarded as 0x06, a wrong stop / collision is filtered.
    /// </summary>
    static void RealPrisonRoutes() {
        (string Id, int Stops, int Entering, int QuestNodes)[] cases =
            [("prison1", 13, 9, 63), ("prison3", 11, 12, 40), ("prison4", 8, 10, 133)];
        foreach ((string id, int stops, int entering, int questNodes) in cases) {
            RouteDefinition route = RouteAssembler.LoadRoute(id);

            Check($"{id} controller", route.ControllerKind == MissionControllerKind.Prison);
            Check($"{id} controller_type kept", route.ControllerType == MissionControllerTypes.Prison, route.ControllerType);
            Check($"{id} stop count", route.Stops.Length == stops, $"actual {route.Stops.Length}");
            Check($"{id} timetable unavailable", !route.TimetableAvailable);
            CheckContains($"{id} timetable reason", route.TimetableUnavailableReason, "未提供");
            Check($"{id} vehicle unit", route.VehicleUnitName == "vehicle.jail1", route.VehicleUnitName);
            Check($"{id} vehicle model exists", GamePaths.Vfs.Exists(route.VehicleModelPath), route.VehicleModelPath);

            // per-stop arrays: only the first entry survives; the rest is padded with 0.
            Check($"{id} entering[0]", route.Stops[0].EnteringPassengers == entering,
                $"{route.Stops[0].EnteringPassengers}");
            Check($"{id} entering padded", route.Stops.Skip(1).All(s => s.EnteringPassengers == 0),
                string.Join(",", route.Stops.Select(s => s.EnteringPassengers)));
            Check($"{id} max leaving padded", route.Stops.All(s => s.MaxLeavingPassengers == 0),
                string.Join(",", route.Stops.Select(s => s.MaxLeavingPassengers)));
            Check($"{id} no segment countdown", route.Stops.All(s => s.PlannedDriveSeconds == -1));
            Check($"{id} spawn position finite",
                float.IsFinite(route.Spawn.Position.x) && float.IsFinite(route.Spawn.Position.y)
                && float.IsFinite(route.Spawn.Position.z),
                $"{route.Spawn.Position.x},{route.Spawn.Position.y},{route.Spawn.Position.z}");

            // MBD quest_point_item origins are per-mission node paths (shipped bus1 map: prison1=63,
            // prison3=40, prison4=133 nodes). FUN_004e27f0 asserts the prison controller needs one;
            // only the data is assembled, the helicopter pickup gameplay is not implemented.
            Check($"{id} quest point count", route.QuestPointCount == questNodes, $"{route.QuestPointCount}");
            Check($"{id} quest indexes and positions pair",
                route.QuestNodeIndexes.Count == route.QuestPointPositions.Count,
                $"{route.QuestNodeIndexes.Count}/{route.QuestPointPositions.Count}");
            Check($"{id} quest positions finite",
                route.QuestPointPositions.All(p => float.IsFinite(p.x) && float.IsFinite(p.y) && float.IsFinite(p.z)));

            // scoring policy end-to-end on the assembled route.
            var session = new RouteSession(route);
            Check($"{id} prison policy", session.Score.Policy == MissionScoringPolicy.Prison,
                session.Score.Policy.ToString());
            session.Start();
            StopArrivalResult wrong = session.ArriveAtStop(0);
            Check($"{id} wrong stop rejected", !wrong.Accepted);
            Check($"{id} wrong stop not charged", session.Score.PenaltyPoints == 0,
                $"{session.Score.PenaltyPoints}");
            Check($"{id} wrong stop reason has no penalty", !wrong.RejectReason.Contains("误停罚分", StringComparison.Ordinal),
                wrong.RejectReason);

            StopArrivalResult arrival = session.ArriveAtStop(1);
            Check($"{id} stop1 accepted", arrival.Accepted, arrival.RejectReason);
            Check($"{id} arrival uses 0x06", session.Score.GetEventCount(ScoreEvent.StopArrivedAlt) == 1,
                $"{session.Score.GetEventCount(ScoreEvent.StopArrivedAlt)}");
            Check($"{id} arrival skips 0x05", session.Score.GetEventCount(ScoreEvent.StopArrived) == 0);
            Check($"{id} arrival +100", session.Score.BonusPoints == 100, $"{session.Score.BonusPoints}");
            RouteDebriefing debriefing = session.GetDebriefing();
            Check($"{id} prison debriefing rows", debriefing.Lines.Length == 4,
                $"{debriefing.Lines.Length}");
            Check($"{id} prison debriefing controller", debriefing.ControllerKind == MissionControllerKind.Prison);
            Check($"{id} prison debriefing omits passengers",
                debriefing.Lines.All(l => !l.Contains("passengers", StringComparison.OrdinalIgnoreCase)),
                string.Join(" | ", debriefing.Lines));
            Check($"{id} prison debriefing first row is punctuality",
                debriefing.Lines.Length > 0
                && debriefing.Lines[0].StartsWith("punctuality", StringComparison.OrdinalIgnoreCase),
                debriefing.Lines.Length > 0 ? debriefing.Lines[0] : "<empty>");
            Check($"{id} prison debriefing total", debriefing.PassengersPoints == 0
                && debriefing.TotalScore == debriefing.PunctualityPoints + debriefing.FinalScore,
                $"{debriefing.TotalScore}");
            Check($"{id} collision filtered", !session.ReportCollision(5f));
            Check($"{id} collision not charged", session.Score.PenaltyPoints == 0, $"{session.Score.PenaltyPoints}");
        }
    }

    // ---------------------------------------------------------------- real data: bus stop plates

    /// <summary>
    /// bus_stop.def plate variants: the map spawner builds the inactive variant by default and the
    /// route scene swaps in the active one (the orange stop area) only for the current target. Defs
    /// without an inactive plate ("NOPLATE-*" and "A_invisible-route-*") must resolve to "" in the
    /// inactive state; the old fallback to the active path attached the orange plate to every such
    /// stop at spawn time, regardless of whether it was the next stop.
    /// </summary>
    static void RealBusStopPlates() {
        BusStopDefEntry? noplate = BusStopDefLoader.GetModel(16); // NOPLATE-hotel
        Check("bus stop 16 is NOPLATE-hotel", noplate != null && noplate.Name == "NOPLATE-hotel",
            noplate?.Name);
        Check("NOPLATE stop has no inactive plate",
            noplate != null && noplate.ResolvePlatePmdPath(active: false) == "",
            noplate?.ResolvePlatePmdPath(active: false));
        Check("NOPLATE stop keeps its active target plate",
            noplate != null && noplate.ResolvePlatePmdPath(active: true).EndsWith(
                "ground_sign_road_active.pmd", StringComparison.Ordinal),
            noplate?.ResolvePlatePmdPath(active: true));

        BusStopDefEntry? regular = BusStopDefLoader.GetModel(3); // ROAD-busstop1: both variants
        Check("regular stop has an inactive plate",
            regular != null && regular.ResolvePlatePmdPath(active: false).EndsWith(
                "ground_sign_road_inactive.pmd", StringComparison.Ordinal),
            regular?.ResolvePlatePmdPath(active: false));
        Check("regular stop active and inactive differ",
            regular != null && regular.ResolvePlatePmdPath(active: true) != regular.ResolvePlatePmdPath(active: false));

        BusStopDefEntry? routeStart = BusStopDefLoader.GetModel(22); // A_invisible-route-start
        Check("invisible route start has no inactive plate",
            routeStart != null && routeStart.ResolvePlatePmdPath(active: false) == "",
            routeStart?.ResolvePlatePmdPath(active: false));
    }

    // ---------------------------------------------------------------- real data: mission models

    /// <summary>
    /// bus1 stores mission props for every mission side by side (927 mission_model origins for 42
    /// missions). The route filter must select exactly the records whose mission list names the route,
    /// so RouteDriveTest can spawn only its own props while the editor/free-roam scenes keep all of them.
    /// </summary>
    static void RealMissionModelFilter() {
        var map = new MbdFile("/map/bus1.mbd");
        RouteDefinition route = RouteAssembler.LoadRoute("schoolbus2");
        var filter = MissionModelFilter.ForRoute(route);
        ulong schoolbus2 = Token.StringToToken("schoolbus2");

        Check("schoolbus2 route filter resolves one token",
            !filter.IsEmpty && filter.Tokens.Count == 1 && filter.Tokens.Contains(schoolbus2),
            $"tokens={filter.Tokens.Count}, id='{route.MissionId}', unit='{route.MissionUnitName}'");

        int total = 0;
        int visible = 0;
        int hidden = 0;
        int emptyLists = 0;
        bool selectionMatchesTokenList = true;
        for (uint i = 0; i < map.originCount; i++) {
            if (map.origins[i] is not MbdFile.MissionModel missionModel) {
                continue;
            }

            total++;
            ulong[] names = missionModel.missionName ?? [];
            if (names.Length == 0) {
                emptyLists++;
            }

            bool listsRoute = names.Contains(schoolbus2);
            bool allowed = filter.IsVisible(missionModel);
            selectionMatchesTokenList &= allowed == listsRoute;
            if (allowed) {
                visible++;
            } else {
                hidden++;
            }
        }

        Check("bus1 has mission models", total > 0, $"{total}");
        Check("every mission model lists a mission", emptyLists == 0, $"empty={emptyLists}");
        Check("schoolbus2 has visible mission models", visible > 0, $"{visible}");
        Check("schoolbus2 filter hides other missions' models", hidden > 0, $"{hidden}");
        Check("filter selection equals the record's mission tokens",
            selectionMatchesTokenList,
            "a model was shown/hidden against its missionName[] list");

        RouteDefinition prison = RouteAssembler.LoadRoute("prison1");
        var prisonFilter = MissionModelFilter.ForRoute(prison);
        ulong prison1 = Token.StringToToken("prison1");
        Check("prison1 route filter resolves its mission token",
            !prisonFilter.IsEmpty && prisonFilter.Tokens.Contains(prison1),
            $"id='{prison.MissionId}', unit='{prison.MissionUnitName}'");

        int prisonTotal = 0;
        int prisonVisible = 0;
        for (uint i = 0; i < map.originCount; i++) {
            if (map.origins[i] is not MbdFile.MissionModel missionModel) {
                continue;
            }

            prisonTotal++;
            if (prisonFilter.IsVisible(missionModel)) {
                prisonVisible++;
            }
        }

        Check("prison1 selects a subset of the map's mission models",
            prisonVisible > 0 && prisonVisible < prisonTotal,
            $"{prisonVisible} of {prisonTotal}");
    }

    // ---------------------------------------------------------------- synthetic: mission model filter

    static void SyntheticMissionModelFilter() {
        Check("mission token from id",
            MissionModelFilter.TryToken("schoolbus2", out ulong fromId) &&
            fromId == Token.StringToToken("schoolbus2"));
        Check("mission token from unit name",
            MissionModelFilter.TryToken("mission.SCHOOLBUS2", out ulong fromUnit) && fromUnit == fromId);
        Check("mission token from path",
            MissionModelFilter.TryToken("def/mission/schoolbus2.sii", out ulong fromPath) &&
            fromPath == fromId);
        Check("invalid mission name is rejected", !MissionModelFilter.TryToken("no-dash", out _));
        Check("blank mission name is rejected", !MissionModelFilter.TryToken("  ", out _));

        var model = new MbdFile.MissionModel(0) {
            missionName = [fromId, Token.StringToToken("long1")],
        };
        var matching = new MissionModelFilter(["schoolbus2"]);
        var other = new MissionModelFilter(["long2"]);
        var empty = new MissionModelFilter([]);
        Check("synthetic model visible for its mission", matching.IsVisible(model));
        Check("synthetic model hidden for another mission", !other.IsVisible(model));
        Check("empty filter is empty and hides every model",
            empty.IsEmpty && !empty.IsVisible(model));
        Check("mission model without missions is hidden by a non-empty filter",
            !matching.IsVisible(new MbdFile.MissionModel(0)));
        Check("null filter rejects null model", !matching.IsVisible(null!));
    }

    // ---------------------------------------------------------------- synthetic positive

    static void SyntheticPositive() {
        var vfs = new InMemoryVfs();
        vfs.AddText("def/route/synthetic1.sii", BuildMissionSii());
        vfs.AddText("def/mission/synthetic1.sii", BuildTimetableSii(["_nameless.line0"], 1));
        vfs.AddText("vehicle/test.sii", BuildVehicleSii());
        vfs.AddText("model/test.pmd", "pmd");
        vfs.AddText("model/test.pmc", "pmc");

        MissionCatalogEntry entry = SyntheticEntry();
        RouteDefinition route = RouteAssembler.Assemble(entry, vfs, BuildMap());

        Check("synthetic stop count", route.Stops.Length == 1, $"{route.Stops.Length}");
        Check("synthetic stopID", route.Stops[0].StopId == 490, $"{route.Stops[0].StopId}");
        Check("synthetic node index", route.Stops[0].MbdNodeIndex == 1, $"{route.Stops[0].MbdNodeIndex}");
        Check("synthetic stopNum", route.Stops[0].StopNum == 22, $"{route.Stops[0].StopNum}");
        CheckVec("synthetic position", route.Stops[0].Position, 10f, 0f, 0f);
        CheckNear("synthetic heading", 0f, route.Stops[0].HeadingDegrees, 0.001f);
        Check("synthetic arrive", route.Stops[0].PlannedArrivalSeconds == 0);
        Check("synthetic depart", route.Stops[0].PlannedDepartureSeconds == 5, $"{route.Stops[0].PlannedDepartureSeconds}");
        Check("synthetic drive", route.Stops[0].PlannedDriveSeconds == 10, $"{route.Stops[0].PlannedDriveSeconds}");
        Check("synthetic camera distance", Math.Abs(route.Stops[0].CameraDistanceToStop - MathF.Sqrt(94f)) < 0.001f,
            $"{route.Stops[0].CameraDistanceToStop}");
        Check("synthetic vehicle sii", route.VehicleSiiPath == "vehicle/test.sii", route.VehicleSiiPath);
        Check("synthetic vehicle model", route.VehicleModelPath == "model/test.pmd", route.VehicleModelPath);
        Check("synthetic icons", route.Icons.Length == 4, $"{route.Icons.Length}");
        Check("synthetic sun", route.SunIndices.Length == 1 && route.SunIndices[0] == 0);
        CheckContains("synthetic spawn evidence", route.Spawn.Evidence, "node[1]");
    }

    static void SyntheticNoTimetable() {
        // The shipped city3r route stores driving_times: 0 / bus_stop_times: 0. The original runs such
        // routes without a segment countdown, so assembly must succeed with "no schedule" markers.
        var vfs = ValidVfs(arrays: ArrayBlock(stopCount: 1, omitDrivingTimes: true, omitBusStopTimes: true));
        RouteDefinition route = AssembleSynthetic(vfs);

        Check("no-countdown flag", !route.TimetableAvailable);
        CheckContains("no-countdown reason", route.TimetableUnavailableReason, "不进行分段倒计时");
        Check("no-countdown stop count", route.Stops.Length == 1, $"{route.Stops.Length}");
        Check("no-countdown drive=-1", route.Stops[0].PlannedDriveSeconds == -1, $"{route.Stops[0].PlannedDriveSeconds}");
        Check("no-countdown dwell=-1", route.Stops[0].PlannedDwellSeconds == -1, $"{route.Stops[0].PlannedDwellSeconds}");
        Check("no-countdown arrival=-1", route.Stops[0].PlannedArrivalSeconds == -1);
        Check("no-countdown departure=-1", route.Stops[0].PlannedDepartureSeconds == -1);
        Check("no-countdown totals=-1",
            route.TotalPlannedSeconds == -1 && route.TotalDrivingSeconds == -1 && route.TotalDwellSeconds == -1);
        Check("no-countdown spawn still resolved", route.Spawn.MbdNodeIndex == 1, $"{route.Spawn.MbdNodeIndex}");
        Check("no-countdown icons", route.Icons.Length == 4, $"{route.Icons.Length}");
    }

    // ---------------------------------------------------------------- synthetic negatives

    static void NegativePartialTimetable() {
        var vfs = ValidVfs(arrays: ArrayBlock(stopCount: 1, omitBusStopTimes: true));
        ExpectField("partial timetable", "bus_stop_times", () => AssembleSynthetic(vfs));
    }

    static void NegativeDeclaredTimetableWithoutEntries() {
        string arrays = ArrayBlock(stopCount: 1, omitDrivingTimes: true, omitBusStopTimes: true) +
            "driving_times: 2\nbus_stop_times: 0\n";
        var vfs = ValidVfs(arrays: arrays);
        ExpectField("declared timetable without entries", "driving_times", () => AssembleSynthetic(vfs));
    }

    static void NegativeDataTableCountMismatch() {
        var vfs = ValidVfs();
        vfs.AddText("def/mission/synthetic1.sii",
            BuildTimetableSii(["_nameless.line0", "_nameless.line1", "_nameless.line2"], declared: 5));
        ExpectField("data_table count", "data_table", () => AssembleSynthetic(vfs));
    }

    static void NegativeUnresolvedPointer() {
        var vfs = ValidVfs();
        vfs.AddText("def/mission/synthetic1.sii",
            BuildTimetableSii(["_nameless.line0", "_nameless.does.not.exist"], declared: 2, unitsToDefine: 1));
        ExpectField("data_table[1] pointer", "data_table[1]", () => AssembleSynthetic(vfs));
    }

    static void NegativeMissingNodeIndex() {
        var vfs = ValidVfs();
        vfs.AddText("def/mission/synthetic1.sii",
            BuildTimetableSii(["_nameless.line0"], declared: 1, includeNodeIndex: false));
        ExpectField("node_index missing", "data_table[0].node_index", () => AssembleSynthetic(vfs));
    }

    static void NegativeStopIdNotFound() {
        var vfs = ValidVfs(stopId: 999);
        ExpectField("stopID not found", "data_table[0].node_index", () => AssembleSynthetic(vfs));
    }

    static void NegativeNodeIndexOutOfRange() {
        var vfs = ValidVfs();
        ExpectField("BusStop node out of range", "BusStop[", () => AssembleSynthetic(vfs, BuildMap(nodeIndex: 5)));
    }

    static void NegativeDrivingTimesMismatch() {
        var vfs = ValidVfs(arrays: ArrayBlock(stopCount: 1, drivingCount: 2));
        ExpectField("driving_times mismatch", "driving_times", () => AssembleSynthetic(vfs));
    }

    static void NegativeUnsupportedController() {
        var vfs = new InMemoryVfs();
        vfs.AddText("def/route/synthetic1.sii",
            BuildMissionSii(controller: "police_mission_ctrl"));
        vfs.AddText("def/mission/synthetic1.sii", BuildTimetableSii(["_nameless.line0"], 1));
        MissionCatalogEntry entry = SyntheticEntry();
        entry.ControllerType = "police_mission_ctrl";
        entry.ControllerKind = MissionControllerKind.Unknown;
        ExpectField("unknown controller", "controller_type",
            () => RouteAssembler.Assemble(entry, vfs, BuildMap()));
    }

    static void NegativeMissingTimetable() {
        var vfs = ValidVfs();
        vfs.AddText("def/route/synthetic1.sii",
            BuildMissionSii(timeTable: "/def/mission/missing.sii"));
        ExpectField("missing timetable", "time_table_name", () => AssembleSynthetic(vfs));
    }

    static void NegativeMissingVehicle() {
        var vfs = ValidVfs(includeVehicle: false);
        ExpectField("missing vehicle unit", "vehicle_data", () => AssembleSynthetic(vfs));
    }

    static void NegativeMissingVehicleModel() {
        var vfs = ValidVfs(vehicleSii: BuildVehicleSii(model: "/model/missing.pmd"));
        ExpectField("missing vehicle model", "vehicle_data.model", () => AssembleSynthetic(vfs));
    }

    static void NegativeBadCameraPlacement() {
        var vfs = ValidVfs(arrays: ArrayBlock(stopCount: 1, drivingCount: 1, cameraRaw: "(not a placement)"));
        ExpectField("bad camera", "bus_stop_cameras[0]", () => AssembleSynthetic(vfs));
    }

    static void NegativeInvalidSunIndex() {
        var vfs = ValidVfs(sunIdx: 999);
        ExpectField("invalid sun index", "sun_idx[0]", () => AssembleSynthetic(vfs));
    }

    static void CatalogMissingMap() {
        var vfs = new InMemoryVfs();
        vfs.AddText("def/route/synthetic1.sii", BuildMissionSii());
        vfs.AddText("def/mission/synthetic1.sii", BuildTimetableSii(["_nameless.line0"], 1));
        MissionCatalog catalog = MissionCatalogLoader.LoadCatalog(vfs);
        Check("catalog missing map: no entries", catalog.Entries.Count == 0, $"{catalog.Entries.Count}");
        Check("catalog missing map: one error", catalog.Errors.Count == 1, $"{catalog.Errors.Count}");
        CheckContains("catalog missing map message",
            catalog.Errors.Count > 0 ? catalog.Errors[0].Message : "", "地图资源缺失");
        ExpectField("LoadEntry through error catalog", "mission_id",
            () => MissionCatalogLoader.LoadEntry("synthetic1", vfs));
    }

    // ---------------------------------------------------------------- synthetic data builders

    static RouteDefinition AssembleSynthetic(InMemoryVfs vfs, MbdFile map = null) {
        return RouteAssembler.Assemble(SyntheticEntry(), vfs, map ?? BuildMap());
    }

    static MissionCatalogEntry SyntheticEntry() {
        return new MissionCatalogEntry {
            MissionId = "synthetic1",
            UnitName = "mission.synthetic1",
            RoutePath = "def/route/synthetic1.sii",
            ControllerType = MissionControllerTypes.BusLane,
            ControllerKind = MissionControllerKind.BusLane,
            MapName = "testmap",
            MapPath = "/map/testmap.mbd",
            MapExists = true,
            VehicleUnitName = "vehicle.test",
            TimeTablePath = "def/mission/synthetic1.sii",
            TimeLimit = 100,
            BonusTimeLimit = 10,
        };
    }

    static MbdFile BuildMap(uint stopId = 490, ushort stopNum = 22, uint nodeIndex = 1, int nodeCount = 2) {
        var map = new MbdFile {
            nodeCount = (uint)nodeCount,
            originCount = 1,
            nodes = new MbdNode[nodeCount],
            origins = [new MbdFile.BusStop(0) { stopID = stopId, stopNum = stopNum, nodeIndex = nodeIndex }],
        };
        for (int i = 0; i < nodeCount; i++) {
            map.nodes[i] = new MbdNode((uint)i) {
                position = new Vec3(i * 10f, 0f, 0f),
                direction = new Vec3(0f, 0f, 1f),
            };
        }
        return map;
    }

    static InMemoryVfs ValidVfs(int stopCount = 1, uint stopId = 490, int sunIdx = 0,
        bool includeVehicle = true, string vehicleSii = null, string arrays = null) {
        var vfs = new InMemoryVfs();
        vfs.AddText("def/route/synthetic1.sii",
            BuildMissionSii(arrays: arrays ?? ArrayBlock(stopCount, sunIdx: sunIdx)));
        var pointers = Enumerable.Range(0, stopCount).Select(i => $"_nameless.line{i}").ToArray();
        vfs.AddText("def/mission/synthetic1.sii", BuildTimetableSii(pointers, stopCount, stopId: stopId));
        if (includeVehicle) {
            vfs.AddText("vehicle/test.sii", vehicleSii ?? BuildVehicleSii());
        }
        vfs.AddText("model/test.pmd", "pmd");
        vfs.AddText("model/test.pmc", "pmc");
        return vfs;
    }

    static string BuildMissionSii(string controller = MissionControllerTypes.BusLane,
        string timeTable = "/def/mission/synthetic1.sii",
        string vehicle = "vehicle.test",
        string arrays = null,
        int sunIdx = 0,
        int skyIdx = 0) {
        arrays ??= ArrayBlock(1, sunIdx: sunIdx, skyIdx: skyIdx);
        return
            "SiiNunit {\n" +
            "mission : mission.synthetic1 {\n" +
            $"controller_type: {controller}\n" +
            "short_desc: \"synthetic\"\n" +
            "long_desc: \"synthetic route\"\n" +
            "map_name: testmap\n" +
            "time_limit: 100\n" +
            "bonus_time_limit: 10\n" +
            $"vehicle_data: {vehicle}\n" +
            $"time_table_name: \"{timeTable}\"\n" +
            "tier: 0\nrank: 0\noverlay_offset_x: 0\noverlay_offset_y: 0\nbus_number: 1\n" +
            arrays +
            "}\n}\n";
    }

    static string ArrayBlock(int stopCount, int drivingCount = -1, string cameraRaw = "(1, 2, 3) (1; 0, 0, 0)",
        int sunIdx = 0, int skyIdx = 0, bool omitDrivingTimes = false, bool omitBusStopTimes = false) {
        drivingCount = drivingCount < 0 ? stopCount : drivingCount;
        var sb = new StringBuilder();
        void IntArray(string name, int count, Func<int, int> value) {
            sb.Append(name).Append(": ").Append(count).Append('\n');
            for (int i = 0; i < count; i++) {
                sb.Append(name).Append('[').Append(i).Append("]: ").Append(value(i)).Append('\n');
            }
        }
        if (!omitDrivingTimes) {
            IntArray("driving_times", drivingCount, i => 10 + i);
        }
        if (!omitBusStopTimes) {
            IntArray("bus_stop_times", stopCount, _ => 5);
        }
        IntArray("entering_passengers", stopCount, _ => 0);
        IntArray("max_leaving_passengers", stopCount, _ => 0);
        sb.Append("bus_stop_cameras: ").Append(stopCount).Append('\n');
        for (int i = 0; i < stopCount; i++) {
            sb.Append("bus_stop_cameras[").Append(i).Append("]: \"").Append(cameraRaw).Append("\"\n");
        }
        sb.Append("passengers: ").Append(stopCount).Append('\n');
        for (int i = 0; i < stopCount; i++) {
            sb.Append("passengers[").Append(i).Append("]: \"\"\n");
        }
        sb.Append("sun_idx: 1\nsun_idx[0]: ").Append(sunIdx).Append('\n');
        sb.Append("sky_idx: 1\nsky_idx[0]: ").Append(skyIdx).Append('\n');
        sb.Append("icons: 4\n");
        for (int i = 0; i < 4; i++) {
            sb.Append("icons[]: \"icon").Append(i).Append("\"\n");
        }
        return sb.ToString();
    }

    static string BuildTimetableSii(string[] pointers, int declared, bool includeNodeIndex = true, uint stopId = 490,
        int unitsToDefine = -1) {
        int unitCount = unitsToDefine < 0 ? pointers.Length : unitsToDefine;
        var sb = new StringBuilder("SiiNunit {\n");
        sb.Append("bus_line_data_table : _nameless.table {\n");
        sb.Append("data_table: ").Append(declared).Append('\n');
        for (int i = 0; i < pointers.Length; i++) {
            sb.Append("data_table[").Append(i).Append("]: ").Append(pointers[i]).Append('\n');
        }
        sb.Append("}\n");
        if (includeNodeIndex) {
            for (int i = 0; i < unitCount; i++) {
                sb.Append("bus_line_data : ").Append(pointers[i]).Append(" {\n");
                sb.Append("node_index: ").Append(stopId).Append('\n');
                sb.Append("}\n");
            }
        } else {
            sb.Append("bus_line_data : ").Append(pointers[0]).Append(" {\n");
            sb.Append("placeholder: 1\n");
            sb.Append("}\n");
        }
        sb.Append("}\n");
        return sb.ToString();
    }

    static string BuildVehicleSii(string unitName = "vehicle.test", string className = "driveable_vehicle_data",
        string model = "/model/test.pmd", string collision = "/model/test.pmc") {
        return
            "SiiNunit {\n" +
            $"{className} : {unitName} {{\n" +
            $"model: \"{model}\"\n" +
            $"collision: \"{collision}\"\n" +
            "}\n}\n";
    }

    // ---------------------------------------------------------------- assertions

    static void Checked(string name, Action test) {
        try {
            test();
        } catch (Exception ex) {
            _failures++;
            Console.Error.WriteLine($"  FAIL [{name}] unexpected {ex.GetType().Name}: {ex.Message}");
        }
    }

    static void Check(string label, bool condition, string detail = null) {
        _checks++;
        if (!condition) {
            _failures++;
            Console.Error.WriteLine($"  FAIL {label}{(detail == null ? "" : $": {detail}")}");
        }
    }

    static void CheckSequence<T>(string label, T[] expected, T[] actual) {
        _checks++;
        if (expected.Length != actual.Length || !expected.SequenceEqual(actual)) {
            _failures++;
            Console.Error.WriteLine($"  FAIL {label}: expected [{string.Join(", ", expected)}], actual [{string.Join(", ", actual)}]");
        }
    }

    static void CheckVec(string label, Vec3 actual, float x, float y, float z) {
        _checks++;
        if (Math.Abs(actual.x - x) > 0.01f || Math.Abs(actual.y - y) > 0.01f || Math.Abs(actual.z - z) > 0.01f) {
            _failures++;
            Console.Error.WriteLine($"  FAIL {label}: expected ({x}, {y}, {z}), actual ({actual.x}, {actual.y}, {actual.z})");
        }
    }

    static void CheckNear(string label, float expected, float actual, float tolerance) {
        _checks++;
        if (Math.Abs(expected - actual) > tolerance) {
            _failures++;
            Console.Error.WriteLine($"  FAIL {label}: expected {expected}, actual {actual} (tolerance {tolerance})");
        }
    }

    static void CheckContains(string label, string haystack, string needle) {
        _checks++;
        if (haystack == null || !haystack.Contains(needle, StringComparison.Ordinal)) {
            _failures++;
            Console.Error.WriteLine($"  FAIL {label}: '{needle}' not found in '{haystack}'");
        }
    }

    static void ExpectField(string label, string expectedField, Action action) {
        _checks++;
        try {
            action();
            _failures++;
            Console.Error.WriteLine($"  FAIL {label}: expected MissionDataException(field='{expectedField}') but no exception was thrown");
        } catch (MissionDataException ex) {
            bool match = expectedField.EndsWith("[", StringComparison.Ordinal)
                ? ex.Field.StartsWith(expectedField, StringComparison.Ordinal)
                : string.Equals(ex.Field, expectedField, StringComparison.Ordinal);
            if (!match) {
                _failures++;
                Console.Error.WriteLine($"  FAIL {label}: expected field '{expectedField}', got '{ex.Field}': {ex.Message}");
            } else if (string.IsNullOrEmpty(ex.MissionId) || string.IsNullOrEmpty(ex.Detail)) {
                _failures++;
                Console.Error.WriteLine($"  FAIL {label}: exception is missing mission id/detail: {ex.Message}");
            }
        } catch (Exception ex) {
            _failures++;
            Console.Error.WriteLine($"  FAIL {label}: expected MissionDataException, got {ex.GetType().Name}: {ex.Message}");
        }
    }

    static string DescribeErrors(MissionCatalog catalog) {
        return string.Join(" | ", catalog.Errors.Select(e => $"{e.RoutePath}: {e.Message}"));
    }

    // ---------------------------------------------------------------- test VFS

    sealed class InMemoryVfs : IVirtualFileSystem {
        readonly Dictionary<string, byte[]> _files = new(StringComparer.OrdinalIgnoreCase);

        public void AddText(string path, string text) {
            _files[GamePaths.NormalizeRelativePath(path)] = Encoding.UTF8.GetBytes(text);
        }

        public bool Exists(string gameRelativePath) {
            return _files.ContainsKey(GamePaths.NormalizeRelativePath(gameRelativePath));
        }

        public Stream OpenRead(string gameRelativePath) {
            string key = GamePaths.NormalizeRelativePath(gameRelativePath);
            if (!_files.TryGetValue(key, out byte[] bytes)) {
                throw new FileNotFoundException($"InMemoryVfs 中不存在文件: '{key}'");
            }
            return new MemoryStream(bytes, writable: false);
        }

        public IEnumerable<string> EnumerateFiles(string prefix, string searchPattern = "*") {
            string normalizedPrefix = GamePaths.NormalizeRelativePath(prefix);
            foreach (KeyValuePair<string, byte[]> pair in _files) {
                if (normalizedPrefix.Length > 0
                    && !pair.Key.StartsWith(normalizedPrefix, StringComparison.OrdinalIgnoreCase)) {
                    continue;
                }
                string name = pair.Key[(pair.Key.LastIndexOf('/') + 1)..];
                if (Matches(name, searchPattern)) {
                    yield return pair.Key;
                }
            }
        }

        static bool Matches(string fileName, string searchPattern) {
            if (string.IsNullOrEmpty(searchPattern) || searchPattern == "*") {
                return true;
            }
            if (searchPattern.StartsWith("*.", StringComparison.Ordinal)) {
                return fileName.EndsWith(searchPattern[1..], StringComparison.OrdinalIgnoreCase);
            }
            return string.Equals(fileName, searchPattern, StringComparison.OrdinalIgnoreCase);
        }
    }
}
