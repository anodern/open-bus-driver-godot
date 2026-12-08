namespace BusDriver.Core.fs.units {
    /// <summary>
    /// Engine-independent unit factory used by <see cref="SiiNunit"/> and by the
    /// <c>BusDriver.Core.Game</c> loaders that must also run in the headless smoke project.
    /// <para>
    /// It only interprets the unit classes the engine-independent layer needs: mission/timetable
    /// data and the high-score save units. Every other class becomes an
    /// <see cref="UnknownClassUnit"/> so a structural scan does not depend on the Godot-coupled
    /// runtime units (whose <c>Init</c> resolves cameras and placements). Strict validation of the
    /// fields a loader needs is done by the loader itself, not by this factory.
    /// </para>
    /// </summary>
    public sealed class CoreUnitFactory : IUnitFactory {
        public static readonly CoreUnitFactory Instance = new();

        public Unit Create(string className) {
            return className switch {
                "mission" => new Mission(),
                "bus_line_data" => new BusLineData(),
                "bus_line_data_table" => new BusLineDataTable(),
                "high_score_data" => new HighScoreData(),
                "high_score_data_table" => new HighScoreDataTable(),
                // Ambient AI traffic car descriptors (/vehicle/ai/*/!desc.sii); parsed by the traffic
                // asset library (see TrafficAssetLibrary). Read-only data, no Godot dependency.
                "traffic_model" => new TrafficModelUnit(),
                // Main-menu background data (engine-independent; parsed by src/core/menu).
                "menu_scene_data" => new MenuSceneData(),
                "driver_recorder" => new DriverRecorder(),
                "driver_recorder_entry" => new DriverRecorderEntry(),
                _ => new UnknownClassUnit(className),
            };
        }
    }
}
