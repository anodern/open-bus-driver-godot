using System;
using System.IO;
using System.Text;
using BusDriver.Core;
using BusDriver.Core.fs;

namespace BusDriver.Smoke;

internal static class Program {
    static int Main(string[] args) {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        if (args.Length > 0 && args[0] == "--prefab-terrain-dump") {
            string name = args.Length > 1 ? args[1] : "city5x9y";
            int origin = args.Length > 2 && int.TryParse(args[2], out int o) ? o : -1;
            PrefabTerrainDump.Run(name, origin);
            return 0;
        }

        if (args.Length > 0 && args[0] == "--road-probe") {
            uint origin = args.Length > 1 && uint.TryParse(args[1], out uint o) ? o : 3534;
            GamePaths.MountGameData();
            if (!GamePaths.ValidateBase(out _)) {
                return 1;
            }

            var mbd = new MbdFile("/map/bus1.mbd");
            RoadOriginProbe.Run(mbd, origin);
            return 0;
        }

        if (args.Length > 0 && args[0] == "--sign-probe") {
            return SignProbe.Run(args);
        }

        if (args.Length > 0 && args[0] == "--sign-assets") {
            return SignAssetProbe.Run(args);
        }

        if (args.Length > 0 && args[0] == "--sign-tests") {
            return SignTests.Run() == 0 ? 0 : 5;
        }

        if (args.Length > 0 && args[0] == "--road-transition-tests") {
            return RoadTransitionTests.Run();
        }

        if (args.Length > 0 && args[0] == "--line-marking-tests") {
            return LineMarkingTests.Run();
        }

        if (args.Length > 0 && args[0] == "--traffic-sim-tests") {
            return TrafficSimulationCommands.RunTrafficSimTests() == 0 ? 0 : 6;
        }

        if (args.Length > 0 && args[0] == "--traffic-recovery-tests") {
            return TrafficSimulationCommands.RunTrafficRecoveryTests() == 0 ? 0 : 7;
        }

        if (args.Length > 0 && args[0] == "--map-feature-probe") {
            GamePaths.MountGameData();
            if (!GamePaths.ValidateBase(out _)) {
                return 1;
            }

            var mbd = new MbdFile("/map/bus1.mbd");
            MapFeatureProbe.Run(mbd);
            return 0;
        }

        if (args.Length > 0 && args[0] == "--origin-info") {
            return OriginInfoProbe.Run(args);
        }

        if (args.Length > 0 && args[0] == "--dump-missions") {
            return MissionDataCommands.RunDumpMissions(args);
        }

        if (args.Length > 0 && args[0] == "--dump-route") {
            return MissionDataCommands.RunDumpRoute(args);
        }

        if (args.Length > 0 && args[0] == "--mission-tests") {
            return MissionDataTests.RunStandalone() == 0 ? 0 : 8;
        }

        if (args.Length > 0 && args[0] == "--route-session-tests") {
            return RouteSessionTests.RunStandalone() == 0 ? 0 : 9;
        }

        if (args.Length > 0 && args[0] == "--scoring-tests") {
            return ScoringTests.Run() == 0 ? 0 : 16;
        }

        if (args.Length > 0 && args[0] == "--ride-comfort-tests") {
            return RideComfortTests.Run() == 0 ? 0 : 25;
        }

        if (args.Length > 0 && args[0] == "--save-tests") {
            return SaveDataTests.RunStandalone() == 0 ? 0 : 10;
        }

        if (args.Length > 0 && args[0] == "--vehicle-catalog-tests") {
            return VehicleCatalogTests.Run() == 0 ? 0 : 24;
        }

        if (args.Length > 0 && args[0] == "--console-tests") {
            return ConsoleTests.RunStandalone() == 0 ? 0 : 11;
        }

        if (args.Length > 0 && args[0] == "--classic-ui-tests") {
            return ClassicUiTests.Run() == 0 ? 0 : 12;
        }
        if (args.Length > 0 && args[0] == "--scs-tests") {
            return HashFsTests.Run() == 0 ? 0 : 13;
        }

        if (args.Length > 0 && args[0] == "--gdeflate-tests") {
            return GDeflateTests.Run(args);
        }

        if (args.Length > 0 && args[0] == "--ets2-extra-tests") {
            return Ets2ExtraLayerTests.Run() == 0 ? 0 : 21;
        }

        if (args.Length > 0 && args[0] == "--scs-v2-tests") {
            return HashFsV2Tests.Run() == 0 ? 0 : 18;
        }

        if (args.Length > 0 && args[0] == "--ets2-model-tests") {
            return Ets2ModelTests.Run() == 0 ? 0 : 19;
        }

        if (args.Length > 0 && args[0] == "--ets2-anim-tests") {
            return Ets2AnimTests.Run() == 0 ? 0 : 20;
        }

        if (args.Length > 0 && args[0].StartsWith("--scs-", StringComparison.Ordinal)) {
            return ScsArchiveCommands.Run(args);
        }

        if (args.Length > 0 && args[0] == "--vfs-mount-tests") {
            return VfsMountTests.Run() == 0 ? 0 : 14;
        }

        if (args.Length > 0 && args[0] == "--mods-tests") {
            return ModMountTests.Run() == 0 ? 0 : 15;
        }

        if (args.Length > 0 && args[0] == "--scania-asset-tests") {
            return ScaniaAssetTests.Run(args.Length > 1 ? args[1] : null) == 0 ? 0 : 17;
        }

        if (args.Length > 0 && args[0] == "--mods-info") {
            return BaseMountCommands.RunModsInfo(args);
        }

        if (args.Length > 0 && args[0] == "--base-info") {
            return BaseMountCommands.Run(args);
        }


        if (args.Length > 0 && args[0] == "--dump-highscores") {
            return HighScoreCommands.RunDumpHighScores(args);
        }

        if (args.Length > 0 && args[0] == "--pma-probe") {
            return PmaProbe.Run();
        }

        if (args.Length > 0 && args[0] == "--pmg-skin-probe") {
            return PmgSkinProbe.Run();
        }

        if (args.Length > 0 && args[0] == "--pmg-skinning-probe") {
            return PmgSkinningProbe.Run();
        }

        if (args.Length > 0 && args[0] == "--scania-truck-probe") {
            return ScaniaTruckProbe.Run(args);
        }

        if (args.Length > 0 && args[0] == "--vehicle-mats") {
            return VehicleMaterialProbe.Run(args);
        }

        if (args.Length > 0 && args[0] == "--mover-probe") {
            return MoverDefProbe.Run();
        }

        if (args.Length > 0 && args[0] == "--brush-tests") {
            return BrushTests.Run(args.Length > 1 ? args[1] : null) == 0 ? 0 : 26;
        }

        if (args.Length > 0 && args[0] == "--terrain-tests") {
            int code = TerrainRowLayoutTests.Run();
            code |= TerrainTransitionTests.Run();
            code |= TerrainNoiseProbe.Run();
            code |= LineMarkingTests.Run();
            return code == 0 ? 0 : 4;
        }

        if (args.Length > 0 && args[0] == "--building-scheme-tests") {
            GamePaths.MountGameData(args.Length > 1 ? args[1] : null);
            MbdFile? schemeMap = null;
            if (GamePaths.ValidateBase(out _)) {
                try {
                    schemeMap = new MbdFile("/map/bus1.mbd");
                } catch (Exception e) {
                    Console.WriteLine($"BuildingSchemeTest: bus1 unavailable: {e.Message}");
                }
            }

            return BuildingSchemeTests.Run(schemeMap) == 0 ? 0 : 25;
        }

        if (args.Length > 0 && args[0] == "--mbd-tests") {
            return MissionPointLayoutTest.Run() == 0 ? 0 : 4;
        }

        if (args.Length > 0 && args[0] == "--mbd-editor-tests") {
            string? editorBase = args.Length > 1 ? args[1] : null;
            int editorCode = MbdEditorTests.Run(editorBase);
            editorCode += MbdEditorDocumentTests.Run(editorBase);
            return editorCode == 0 ? 0 : 12;
        }

        if (args.Length > 0 && args[0] == "--vegetation-tests") {
            return VegetationCoreTests.Run() == 0 ? 0 : 6;
        }

        if (args.Length > 0 && args[0] == "--powertrain-tests") {
            return PowertrainCoreTests.Run();
        }

        if (args.Length > 0 && args[0] == "--transmission-tests") {
            return TransmissionCoreTests.Run(args);
        }

        if (args.Length > 0 && args[0] == "--electric-audio-tests") {
            return ElectricAudioTests.Run();
        }

        if (args.Length > 0 && args[0] == "--sii-audio-tests") {
            return SiiAudioTests.Run();
        }

        if (args.Length > 0 && args[0] == "--sii-parser-tests") {
            return SiiParserTests.Run();
        }

        if (args.Length > 0 && args[0] == "--menu-bg-tests") {
            return MenuBackgroundTests.Run();
        }

        if (args.Length > 0 && args[0] == "--vvvf-drive-tests") {
            return VvvfDriveTests.Run();
        }

        if (args.Length > 0 && args[0] == "--vvvf-audio-tests") {
            return VvvfAudioTests.Run();
        }

        if (args.Length > 0 && args[0] == "--vvvf-integration-tests") {
            return VvvfIntegrationTests.Run();
        }

        if (args.Length > 0 && args[0] == "--vvvf-program-tests") {
            return TractionProgramTests.Run();
        }

        if (args.Length > 0 && args[0] == "--vvvf-modulation-tests") {
            return VvvfModulationTests.Run();
        }

        if (args.Length > 0 && args[0] == "--vvvf-program-integration-tests") {
            return VvvfProgramIntegrationTests.Run();
        }

        if (args.Length > 0 && args[0] == "--vvvf-program-audio-tests") {
            return VvvfProgramAudioTests.Run();
        }

        if (args.Length > 0 && args[0] == "--vvvf-acoustic-force-tests") {
            return VvvfAcousticForceTests.Run();
        }

        if (args.Length > 0 && args[0] == "--vvvf-acoustic-compare") {
            return VvvfAcousticComparison.Run();
        }

        if (args.Length > 0 && args[0] == "--vvvf-program-preview") {
            return VvvfProgramPreview.Run(args);
        }

        if (args.Length > 0 && args[0] == "--terrain-audit") {
            GamePaths.MountGameData();
            if (!GamePaths.ValidateBase(out _)) {
                return 1;
            }

            var auditMbd = new MbdFile("/map/bus1.mbd");
            return TerrainLoadingAuditProbe.Run(auditMbd);
        }

        if (args.Length > 0 && args[0] == "--ets2-def-tests") {
            return Ets2DefProbe.Run(args);
        }

        if (args.Length > 0 && args[0] == "--mover-info") {
            if (args.Length > 1 && args[1] == "all") {
                return MoverInfoProbe.Run(uint.MaxValue);
            }

            uint index = args.Length > 1 && uint.TryParse(args[1], out uint parsed) ? parsed : 2181;
            return MoverInfoProbe.Run(index);
        }

        if (args.Length > 0 && args[0].StartsWith("--traffic-graph-", StringComparison.Ordinal)) {
            return TrafficGraphCommands.Run(args);
        }

        if (args.Length > 0 && args[0] == "--ui-i18n-extract") {
            return I18nCommands.RunExtract(args.Length > 1 ? args[1] : "i18n");
        }

        if (args.Length > 0 && args[0] == "--i18n-tests") {
            return I18nCommands.RunTests(args.Length > 1 ? args[1] : "i18n");
        }

        if (args.Length > 0 && args[0] == "--touch-input-tests") {
            return TouchInputTests.Run() == 0 ? 0 : 26;
        }

        int smokeCode = FsSmokeRunner.Run(args);
        if (smokeCode != 0) {
            return smokeCode;
        }

        int terrainUnit = HashFsTests.Run();
        terrainUnit |= TerrainRowLayoutTests.Run();
        terrainUnit |= TerrainTransitionTests.Run();
        terrainUnit |= TerrainNoiseProbe.Run();
        terrainUnit |= LineMarkingTests.Run();
        terrainUnit |= MissionPointLayoutTest.Run();
        terrainUnit |= SignTests.Run();
        terrainUnit |= VegetationCoreTests.Run();
        if (terrainUnit != 0) {
            return 4;
        }

        int missionUnit = 0;
        int sessionUnit = 0;
        int scoringUnit = 0;
        int saveUnit = 0;
        int buildingUnit = 0;
        try {
            GamePaths.MountGameData(args.Length > 0 && !string.IsNullOrWhiteSpace(args[0]) ? args[0] : null);
            if (GamePaths.ValidateBase(out _)) {
                var mbd = new MbdFile("/map/bus1.mbd");
                MbdTerrainResearch.Run(mbd);
                JunctionHeightValidator.Run(mbd);
                RoadTerrainIndexProbe.Run(mbd);
                TerrainBoundaryValidator.Run(mbd);
                missionUnit = MissionDataTests.Run();
                sessionUnit = RouteSessionTests.Run();
                scoringUnit = ScoringTests.Run();
                saveUnit = SaveDataTests.Run();
                buildingUnit = BuildingSchemeTests.Run(mbd);
            }
        } catch (Exception e) {
            Console.WriteLine($"Terrain research skipped: {e.Message}");
        }

        if (missionUnit != 0) {
            return 8;
        }

        if (sessionUnit != 0) {
            return 9;
        }

        if (scoringUnit != 0) {
            return 16;
        }

        if (saveUnit != 0) {
            return 10;
        }

        if (buildingUnit != 0) {
            return 25;
        }

        Console.WriteLine("FsSmokeRunner OK");
        return 0;
    }
}
