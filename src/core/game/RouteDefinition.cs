using BusDriver.Core.fs;

namespace BusDriver.Core.Game;

/// <summary>
/// Fully assembled, engine-independent bus route. Built by <see cref="RouteAssembler"/> from the
/// route SII, its timetable SII, the map's BusStop origins/nodes, the vehicle SII, the sun/sky defs
/// and bus_stop.def. This is the data interface the later RouteDriveTest / RouteSession consumes.
/// </summary>
public sealed class RouteDefinition {
    // Mission identity.
    public string MissionId = "";
    public string MissionUnitName = "";
    public string RoutePath = "";
    public string ControllerType = "";
    public MissionControllerKind ControllerKind;
    public string ShortDesc = "";
    public string LongDesc = "";
    public string BusNumber = "";
    public int Tier;
    public int Rank;
    public int TimeLimit;
    public int BonusTimeLimit;

    // Map.
    public string MapName = "";
    public string MapPath = "";

    // Vehicle.
    public string VehicleUnitName = "";
    /// <summary>Unit name as spelled in the vehicle SII (may differ in case from vehicle_data).</summary>
    public string VehicleDataUnitName = "";
    public string VehicleSiiPath = "";
    public bool VehicleUnitNameMatchedCaseInsensitively;
    public string VehicleModelPath = "";
    public string VehicleCollisionPath = "";
    /// <summary>Vehicle capacity from the driveable_vehicle_data unit (capacity_sitting / capacity_standing).</summary>
    public int VehicleCapacitySitting;
    public int VehicleCapacityStanding;
    public int VehicleCapacity => VehicleCapacitySitting + VehicleCapacityStanding;

    // Timetable.
    public string TimeTablePath = "";
    /// <summary>
    /// True when the route provides per-stop driving/dwell time arrays and a schedule can be built.
    /// Some shipped bus-lane routes (e.g. city3r) declare <c>driving_times: 0</c> and
    /// <c>bus_stop_times: 0</c>; the original game then runs the route without a segment countdown.
    /// Such routes are still fully playable, but no planned arrival/departure or late penalties exist.
    /// </summary>
    public bool TimetableAvailable;
    /// <summary>Human-readable reason when <see cref="TimetableAvailable"/> is false.</summary>
    public string TimetableUnavailableReason = "";
    /// <summary>Number of ordered stops derived from bus_line_data_table.data_table (never hard-coded).</summary>
    public int StopCount => Stops.Length;

    // Environment (route SII gives indices; resolved against sun_data.def / sky_data.def).
    public int[] SunIndices = [];
    public int[] SkyIndices = [];
    public SunDef[] Suns = [];
    public SkyDef[] Skies = [];

    /// <summary>
    /// Sun preset applied when the bus arrives at <paramref name="stopIndex"/>. The retail stop
    /// handler compares the per-stop <c>sun_idx[]</c> entry with the currently applied preset
    /// (docs/busdriver-exe-recon.md §3.14). Most shipped routes carry a single entry; a route with
    /// fewer entries than stops clamps to the last one (shipped long1 has 4 entries for 5 stops).
    /// </summary>
    public int SunIndexForStop(int stopIndex) => ResolveEnvironmentIndex(SunIndices, stopIndex);

    /// <summary>Sky preset for <paramref name="stopIndex"/> (same clamping rule as sun).</summary>
    public int SkyIndexForStop(int stopIndex) => ResolveEnvironmentIndex(SkyIndices, stopIndex);

    static int ResolveEnvironmentIndex(int[] indices, int stopIndex) {
        if (indices.Length == 0) {
            return 0;
        }
        return indices[Math.Clamp(stopIndex, 0, indices.Length - 1)];
    }

    // Mission-level arrays (not per stop).
    public string[] Icons = [];
    public string[] PassengerModels = [];

    public RouteStopDefinition[] Stops = [];

    /// <summary>
    /// MBD <c>quest_point_item</c> (origin 0x0D) node indexes whose mission name matches this route.
    /// Observed: the prison controller requires a quest item ("to get the helicopter points from")
    /// before it starts (FUN_004e27f0), and the shipped bus1 map carries three quest points.
    /// </summary>
    public List<uint> QuestNodeIndexes = [];

    /// <summary>Resolved world positions for <see cref="QuestNodeIndexes"/> (same order).</summary>
    public List<Vec3> QuestPointPositions = [];

    public int QuestPointCount => QuestPointPositions.Count;
    public RouteSpawnPose Spawn = new();

    /// <summary>Planned total seconds, or -1 when the route has no timetable (no countdown).</summary>
    public int TotalPlannedSeconds => !TimetableAvailable || Stops.Length == 0 ? -1 : Stops[^1].PlannedDepartureSeconds;
    public int TotalDrivingSeconds {
        get {
            if (!TimetableAvailable) {
                return -1;
            }
            int total = 0;
            for (int i = 0; i < Stops.Length; i++) {
                total += Stops[i].PlannedDriveSeconds;
            }
            return total;
        }
    }
    public int TotalDwellSeconds {
        get {
            if (!TimetableAvailable) {
                return -1;
            }
            int total = 0;
            for (int i = 0; i < Stops.Length; i++) {
                total += Stops[i].PlannedDwellSeconds;
            }
            return total;
        }
    }
}
