using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using BusDriver.ConsoleHosts;
using BusDriver.Core;
using BusDriver.Core.fs;
using BusDriver.Core.Game;
using BusDriver.Core.traffic.graph;
using BusDriver.Core.traffic.simulation;
using BusDriver.Core.Terminal;
using BusDriver.Core.Ui.Classic;
using BusDriver.Core.Vehicle.Powertrain;
using BusDriver.Traffic;
using BusDriver.Traffic.Dev.Map;
using BusDriver.UI;
using BusDriver.UI.Classic;
using BusDriver.UI.Map;
using BusDriver.UI.Vehicle;
using BusDriver.UI.Pause;
using BusDriver.UI.Results;
using BusDriver.UI.Touch;
using BusDriver.Vehicle;
using BusDriver.World;
using Godot;

namespace BusDriver.Game;

/// <summary>
/// Dev scene for the route vertical slice: loads a mission through the engine-independent
/// data layer, spawns the mission vehicle at the data-derived spawn pose, streams the map around
/// the bus and runs the mission state machine / original score ledger.
///
/// <para>Data driven: nothing about a specific route is hard-coded here (mission id, map file,
/// vehicle SII path and start pose all come from <see cref="RouteDefinition"/>). The default mission
/// is the school-bus line <c>schoolbus2</c> (4 stops, XMQ61271 on <c>bus1</c>); use
/// <c>BUSDRIVER_ROUTE_MISSION=&lt;mission&gt;</c> to start another line, or the console command
/// <c>route &lt;mission&gt;</c> (<c>route list</c>) to load another line while the game is running:
/// the scene reloads itself with the requested mission, which restarts the route session with a
/// fresh spawn and score.</para>
///
/// <para><b>AI traffic</b>: the scene carries a <c>TrafficIntegration</c>
/// (<see cref="TrafficMapAttachment"/>) node with <c>Enabled=true</c>: the lane graph is baked from the
/// mission's own <see cref="RouteDefinition.MapPath"/> and cars spawn/despawn around the mission bus.
/// <c>BUSDRIVER_TRAFFIC=0</c> restores the original empty-road behaviour, <c>BUSDRIVER_TRAFFIC_MAX</c>
/// caps the fleet and <c>BUSDRIVER_TRAFFIC_NEAR=1</c> moves the spawn band close for debugging.</para>
///
/// <para><b>Headless self-test</b>: set <c>BUSDRIVER_ROUTE_SELFTEST=1</c> and run the scene with
/// <c>--headless --fixed-fps 60</c>. The scene teleports the bus through every route stop (speed 0,
/// aligned with the stop direction), lets the controller detect/board/advance, then asserts the
/// session finished, printed <c>RouteDriveTest PASS/FAIL</c> and exits 0/1. The time multiplier for
/// the dwell timer comes from <c>BUSDRIVER_ROUTE_SELFTEST_SPEED</c> (default 8).</para>
///
/// <para><b>Console switch self-test</b>: set
/// <c>BUSDRIVER_ROUTE_SELFTEST_SWITCH=&lt;mission&gt;</c> instead. The scene issues
/// <c>route &lt;mission&gt;</c> through the debug console, the reloaded scene asserts the requested
/// mission was assembled and the route console host re-registered, prints
/// <c>RouteDriveTest switch selftest PASS/FAIL</c> and exits 0/1.</para>
///
/// <para><b>Console vehicle switch</b>: while running, the <c>vehicle</c> command lists the Bus Driver
/// <c>vehicle/driveable/*.sii</c> units and, when ETS2 data is mounted additively, the Coaches DLC bodies
/// as <c>ets2:def/vehicle/bus_desktop/*.sii</c> entries: <c>vehicle ets2:man_lions_24</c> replaces the
/// mission vehicle at its current pose without resetting the route session (debug tool, see
/// <see cref="Ets2CoachCatalog"/> / <see cref="Ets2CoachVehicleFactory"/>). The opt-in
/// <c>BUSDRIVER_ROUTE_SELFTEST_ETS2=1</c> stage exercises the round trip at the end of the self-test.</para>
/// </summary>
public partial class RouteDriveTestScene : Node3D, IVehicleConsoleHost, IWorldConsoleHost, IRouteConsoleHost {
    /// <summary>
    /// Mission loaded on start. Default is the school-bus line (<c>schoolbus2</c>, 4 stops on
    /// <c>bus1</c> with the XMQ61271 coach). Override per run with
    /// <c>BUSDRIVER_ROUTE_MISSION=&lt;mission&gt;</c> or at runtime with the console command
    /// <c>route &lt;mission&gt;</c>.
    /// </summary>
    [Export] public string MissionId = "schoolbus2";
    [Export] public Vector3 CockpitLocalPosition = new(0.7f, 1.5f, 2.0f);
    [Export] public Vector3 CockpitLocalRotationDegrees = Vector3.Zero;

    [ExportGroup("Range streaming")]
    [Export] public float LoadRadius = 512f;
    [Export] public float UnloadRadius = 768f;
    [Export] public int OriginsPerFrame = 8;
    [Export] public bool LoadWholeMap;

    /// <summary>
    /// Mission requested by the console <c>route</c> command. Survives the scene reload the switch
    /// performs (static, cleared when the reloaded scene consumes it).
    /// </summary>
    static string? _pendingMissionReload;

    /// <summary>True once <see cref="LoadRoute"/> accepted a reload (the old scene must keep the pending mission).</summary>
    static bool _reloadAccepted;

    /// <summary>How many scene reloads the console route switch performed (switch self-test stage).</summary>
    static int _switchSelfTestReloads;

    [ExportGroup("Mission presentation")]
    /// <summary>Apply the mission's <c>sun_idx</c>/<c>sky_idx</c> presets (first entry) through the data tables.</summary>
    [Export] public bool ApplyMissionEnvironment = true;

    /// <summary>Instantiate the bus stop meshes from <c>bus_stop.def</c> plus a small marker beacon.</summary>
    [Export] public bool SpawnStopMarkers = true;

    RouteDefinition _route = null!;
    VehicleController _vehicle = null!;
    WorldChunkManager _manager = null!;
    RouteDriveController _controller = null!;
    VehicleInfoCard? _vehicleInfo;
    VehicleMirrorRig? _mirrorRig;
    VehicleDebugHud? _debugHud;
    string _vehicleSiiPath = "";
    /// <summary>Dev powertrain profile selected by BUSDRIVER_POWERTRAIN (null = diesel).</summary>
    ElectrifiedPowertrainPreset? _electrifiedProfile;
    int _appliedSunIndex;
    int _appliedSkyIndex;
    readonly List<MeshInstance3D> _beacons = new();
    Node3D? _highlightedStopRoot;
    int _highlightedStopIndex = -1;
    int _debugDockStop = -1;
    bool _debugAutoServe;
    bool _debugHoldDwell;
    VehicleMultiViewCamera? _vehicleCamera;
    Camera3D? _stopCamera;
    int _stopCameraStopIndex = -1;

    /// <summary>Keyboard/gamepad + touch arbitration source shared by the spawned and swapped vehicles.</summary>
    CompositeVehicleInputSource? _compositeInput;

    /// <summary>Mobile driving overlay (Layer 15); null in headless self-tests.</summary>
    TouchControlsOverlay? _touchOverlay;

    // 6-second arrival presentation (observed ctrl+0x90 timer; walking pass is project-defined).
    bool _presentationActive;
    Node3D? _presentationCrowd;
    Node3D? _presentationAlighters;
    Vector3 _presentationCrowdStart;
    Vector3 _presentationDoorPoint;
    readonly HashSet<uint> _servedStopIds = new();
    /// <summary>Task-scene AI traffic mount point (scene node "TrafficIntegration"), if present.</summary>
    TrafficMapAttachment? _traffic;

    /// <summary>Signal-rule scoring bridge (0x0E/0x0F): built from the traffic lane graph once baked.</summary>
    TrafficRuleTracker? _trafficRuleTracker;
    int _trafficRuleApproachCount;
    int _trafficRuleCrossings;

    /// <summary>
    /// Signal-approach scoring bridge (0x07 −10 / 0x09 +10), built from the same approach table:
    /// one event per signalised approach group entry, red on entry → 0x07, green → 0x09.
    /// </summary>
    TrafficLightApproachTracker? _trafficLightApproachTracker;
    int _trafficLightApproachGroups;
    int _trafficLightApproachEvents;

    /// <summary>M3/M4 HUD (thin <see cref="RouteHud"/> wrapper around <c>GameHudView</c>).</summary>
    RouteHud? _routeHud;
    ClassicHudOverlay? _classicHud;

    /// <summary>M4 result overlay host (lives under <c>SceneTree.Root</c>, survives scene swaps).</summary>
    ResultOverlay? _resultOverlay;

    /// <summary>Classic result page (ghud.sii MissionEnd) used when <c>g_ui_style=classic</c>.</summary>
    ClassicResultOverlay? _classicResultOverlay;

    /// <summary>True once the finished mission was handed to <see cref="_resultOverlay"/>.</summary>
    bool _resultOverlayShown;

    public override async void _Ready() {
        try {
            await ReadyAsync();
        } catch (Exception e) {
            GD.PushError($"RouteDriveTest: setup failed: {e}");
            LoadingProgressHub.Fail(e.Message);
            GetTree().Quit(2);
        }
    }

    /// <summary>
    /// Mission id for this scene instance: pending menu launch (one scene load) &gt; pending console
    /// switch (one reload only) &gt; <c>BUSDRIVER_ROUTE_MISSION</c> &gt; the exported
    /// <see cref="MissionId"/>.
    /// </summary>
    string ResolveMissionId() {
        string? launch = MissionLaunchService.ConsumePendingMission();
        if (!string.IsNullOrWhiteSpace(launch)) {
            GD.Print($"RouteDriveTest: launch request -> mission '{launch}'");
            return launch.Trim();
        }

        string? pending = _pendingMissionReload;
        if (!string.IsNullOrWhiteSpace(pending)) {
            _pendingMissionReload = null;
            _reloadAccepted = false;
            _switchSelfTestReloads++;
            GD.Print($"RouteDriveTest: console route switch -> mission '{pending.Trim()}'");
            return pending.Trim();
        }

        string? envMission = System.Environment.GetEnvironmentVariable("BUSDRIVER_ROUTE_MISSION");
        if (!string.IsNullOrWhiteSpace(envMission)) {
            GD.Print($"RouteDriveTest: BUSDRIVER_ROUTE_MISSION='{envMission.Trim()}' overrides the " +
                     $"exported mission '{MissionId}'");
            return envMission.Trim();
        }

        return MissionId;
    }

    async Task ReadyAsync() {
        bool selfTest = System.Environment.GetEnvironmentVariable("BUSDRIVER_ROUTE_SELFTEST") == "1";
        bool loadWholeMap = LoadWholeMap
            || System.Environment.GetEnvironmentVariable("BUSDRIVER_ROUTE_LOAD_ALL") == "1";

        // Console `route` switches reuse this scene without going through the menu launch; clear a
        // stale Ready/Failed state first so the persistent loading overlay does not keep showing it.
        if (!LoadingProgressHub.IsActive) {
            LoadingProgressHub.Reset();
        }

        // A scene reload (console `route` switch / menu launch) must not inherit the previous mission's
        // result or high-score panels: the M4 overlays live under SceneTree.Root and survive scene swaps.
        ResultOverlay.Hide();
        HighScoreOverlay.Hide();
        ClassicResultOverlay.Hide();

        _route = RouteAssembler.LoadRoute(ResolveMissionId());
        // Dev aid: swap the driven bus without changing the mission (screenshot/vehicle triage).
        string? vehicleOverride = System.Environment.GetEnvironmentVariable("BUSDRIVER_ROUTE_VEHICLE");
        if (!string.IsNullOrWhiteSpace(vehicleOverride)) {
            _route.VehicleSiiPath = vehicleOverride.Trim().TrimStart('/');
            GD.Print($"RouteDriveTest: vehicle override '{_route.VehicleSiiPath}'");
        }
        LoadingProgressHub.Report(LoadingProgressHub.Stage.Route, 0.15f);
        GD.Print($"RouteDriveTest: mission '{_route.MissionId}' stops={_route.StopCount} " +
                 $"map='{_route.MapPath}' vehicle='{_route.VehicleSiiPath}' " +
                 $"timetable={( _route.TimetableAvailable ? "countdown" : "none")}");
        SetUpTraffic();
        PrepareSelfTestEnergyEnvironment(selfTest);

        var mapRoot = new Node3D { Name = "MapRoot" };
        AddChild(mapRoot);

        ApplyLighting();

        var spawnPosition = ToGodot(_route.Spawn.Position);
        _manager = new WorldChunkManager {
            Name = "WorldChunkManager",
            MapPath = _route.MapPath,
            MapRootPath = new NodePath("../MapRoot"),
            SpawnAllChunksOnReady = loadWholeMap,
            StreamingEnabled = false,
            LoadRadius = Mathf.Max(LoadRadius, 64f),
            UnloadRadius = Mathf.Max(UnloadRadius, Mathf.Max(LoadRadius, 64f) + 1f),
            OriginsPerFrame = Mathf.Max(OriginsPerFrame, 1),
            SpawnPrefabs = true,
            SpawnModels = true,
            SpawnBuildings = true,
        };
        // Bus stop looks are route-stable: hand the map loader the active route's stop IDs before it
        // joins the tree and starts streaming, so every chunk (including re-streamed ones) applies the
        // green "active" look at spawn time.
        var routeStopIds = new HashSet<uint>();
        foreach (RouteStopDefinition stop in _route.Stops) {
            routeStopIds.Add(stop.StopId);
        }
        _manager.RouteBusStopIds = routeStopIds;

        // Route crowds are load-time data too: mission passengers[order] PMD per stop ID. The bus-stop
        // handler places them inside the shelter; served stops are tracked so a re-streamed chunk does
        // not respawn a crowd that was already picked up.
        var passengerModels = new Dictionary<uint, string>();
        foreach (RouteStopDefinition stop in _route.Stops) {
            if (!string.IsNullOrWhiteSpace(stop.PassengerModelPath)) {
                passengerModels[stop.StopId] = stop.PassengerModelPath;
            }
        }
        _manager.RouteBusStopPassengerModels = passengerModels;
        _manager.ServedBusStopIds = _servedStopIds;

        // Mission models are route-scoped too: the map stores every mission's props side by side, so
        // spawn only the ones listed for this mission. The map editor, free-roam map and debug scenes
        // never set the filter and keep showing the whole map.
        var missionModels = MissionModelFilter.ForRoute(_route);
        _manager.RouteMissionModels = missionModels;
        GD.Print($"RouteDriveTest: mission models limited to '{_route.MissionId}' " +
                 $"({string.Join(",", missionModels.Tokens.Select(Token.GetString))})");

        AddChild(_manager);
        _manager.UpdateStreaming(spawnPosition);
        LoadingProgressHub.Report(LoadingProgressHub.Stage.Map, 0.3f);
        await WaitForSpawnAreaAsync(spawnPosition);

        float groundY = ResolveGroundY(spawnPosition);
        _electrifiedProfile = VehiclePresetFactory.ResolveDevElectrifiedProfile();
        _vehicle = VehicleLoader.LoadFromSii(
            "/" + _route.VehicleSiiPath,
            this,
            groundY: groundY,
            readPlayerInput: !selfTest,
            electrified: _electrifiedProfile);
        _vehicle.Position = new Vector3(spawnPosition.X, _vehicle.Position.Y, spawnPosition.Z);
        float spawnHeading = _route.Spawn.HeadingDegrees;
        if (float.TryParse(System.Environment.GetEnvironmentVariable("BUSDRIVER_ROUTE_YAW"),
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out float yawOverride)) {
            spawnHeading = yawOverride;
            GD.Print($"RouteDriveTest: spawn yaw override {spawnHeading:F1} deg");
        }
        _vehicle.Rotation = new Vector3(0f, Mathf.DegToRad(spawnHeading), 0f);
        _vehicleSiiPath = VehicleSiiLibrary.NormalizePath(_route.VehicleSiiPath);

        // Mobile: the keyboard/gamepad + touch arbitration source replaces the controller's default
        // source so swapping vehicles later keeps the same overlay binding (docs/mobile-input-design.md §5.1).
        if (!selfTest) {
            _compositeInput = new CompositeVehicleInputSource();
            _vehicle.InputSource = _compositeInput;
        }

        if (System.Environment.GetEnvironmentVariable("BUSDRIVER_ROUTE_STOP_MARKERS") == "0") {
            SpawnStopMarkers = false;
        }

        SpawnRouteStops();
        LoadingProgressHub.Report(LoadingProgressHub.Stage.Vehicle, 0.8f);

        // Dev aid: a free camera for screenshots/inspection (e.g. top-down views of the bus stops).
        // BUSDRIVER_ROUTE_CAMERA_POS=x,y,z and optional BUSDRIVER_ROUTE_CAMERA_TARGET=x,y,z.
        Camera3D camera;
        Vector3? debugCameraPosition = ParseEnvVector("BUSDRIVER_ROUTE_CAMERA_POS");
        if (debugCameraPosition.HasValue) {
            bool orthogonalTopDown = System.Environment.GetEnvironmentVariable("BUSDRIVER_ROUTE_CAMERA_ORTHO") == "1";
            var debugCamera = new Camera3D {
                Name = "DebugCamera",
                Position = debugCameraPosition.Value,
                Current = true,
            };
            if (orthogonalTopDown) {
                debugCamera.Projection = Camera3D.ProjectionType.Orthogonal;
                debugCamera.Size = Mathf.Max(ParseEnvInt("BUSDRIVER_ROUTE_CAMERA_ORTHO_SIZE", 80), 4);
                debugCamera.RotationDegrees = new Vector3(-90f, 0f, 0f);
            }

            AddChild(debugCamera);
            Vector3 target = ParseEnvVector("BUSDRIVER_ROUTE_CAMERA_TARGET") ?? spawnPosition;
            if (!orthogonalTopDown && debugCameraPosition.Value.DistanceTo(target) > 0.01f) {
                debugCamera.LookAt(target, Vector3.Up);
            }

            camera = debugCamera;
            GD.Print($"RouteDriveTest: debug camera pos={debugCameraPosition.Value} target={target} " +
                     $"ortho={orthogonalTopDown}");
        } else {
            var vehicleCamera = new VehicleMultiViewCamera {
                Name = "MultiViewCamera",
                Target = _vehicle,
                Profile = _vehicle.CameraProfile,
                CockpitLocalPosition = CockpitLocalPosition,
                CockpitLocalRotationDegrees = CockpitLocalRotationDegrees,
                Current = true,
            };
            AddChild(vehicleCamera);
            camera = vehicleCamera;
            _vehicleCamera = vehicleCamera;
        }

        _manager.SetStreamingCamera(camera);
        _manager.StreamingEnabled = true;
        await SettleStreamedSpawnAsync(spawnPosition);
        LoadingProgressHub.Report(LoadingProgressHub.Stage.Settling, 0.92f);

        _vehicleInfo = new VehicleInfoCard { Name = "VehicleInfo", Target = _vehicle };
        AddChild(_vehicleInfo);

        // M2-23 rear-view mirrors: live rear cameras in the original HUD PIP panes. Hidden and
        // render-disabled once the mission is finished (result/high-score overlays take over).
        _mirrorRig = new VehicleMirrorRig { Name = "Mirrors", Target = _vehicle };
        AddChild(_mirrorRig);
        SyncDebugHud(_vehicle);

        _controller = new RouteDriveController { Name = "RouteDrive" };
        AddChild(_controller);
        _controller.Configure(_route, _vehicle);

        // Console extension providers: `vehicle` / `unstuck` (vehicle host), the original
        // g_info / g_set_sun / g_set_sky / g_bus_stop_dump / g_find_stop (world host) and the
        // port extension `route` (route host: load another line at runtime).
        DebugConsole.Instance?.RegisterVehicleHost(this);
        DebugConsole.Instance?.RegisterWorldHost(this);
        DebugConsole.Instance?.RegisterRouteHost(this);

        RoadMapData? roads = RoadMapData.BuildForRoute(_manager.Map, _route);
        var hud = new RouteHud { Name = "RouteHud", Controller = _controller };
        AddChild(hud);
        hud.SetRoadMap(roads);
        _routeHud = hud;

        if (UiStyle.IsClassic && GamePaths.Vfs.Exists(ClassicUiScreens.GameHud)) {
            // The modern HUD stays the snapshot producer; the classic layer renders the original
            // ghud.sii against that snapshot and the modern layer is hidden.
            hud.Visible = false;
            _classicHud = new ClassicHudOverlay {
                Name = "ClassicHudOverlay",
                Source = hud,
                Controller = _controller,
                RoadMap = roads,
            };
            AddChild(_classicHud);
            // The Transit Cockpit corner card / engine strip belongs to the modern HUD; the classic
            // backend has its own original panels and the bottom-left minimap must not sit under it.
            _vehicleInfo.Visible = false;
            GD.Print("[classic-ui] RouteDrive HUD switched to the classic backend");
        }

        // M3 UI: the route-map overlay reads the same controller (g_show_map / M toggle it) and the
        // pause overlay installs the Esc handler once per gameplay scene (docs/ui-development-plan.md §5 M3).
        // Classic mode keeps the original bottom-left minimap on its own cvar
        // (g_show_map_classic), so the modern full-screen map is not attached there.
        RouteMapOverlay? mapOverlay = null;
        if (!UiStyle.IsClassic) {
            mapOverlay = new RouteMapOverlay { Name = "RouteMapOverlay" };
            AddChild(mapOverlay);
            mapOverlay.SetController(_controller);
            mapOverlay.SetRoadMap(roads);
            bool showMapForCapture = System.Environment.GetEnvironmentVariable("BUSDRIVER_ROUTE_SHOW_MAP") == "1";
            if (mapOverlay.WantsVisible != showMapForCapture) {
                mapOverlay.ToggleVisible();
            }
        }
        PauseMenuOverlay.Ensure();

        // Mobile touch driving controls (Layer 15). Always created for player-driven scenes; the
        // overlay itself hides unless g_touch_mode/auto detection says a touchscreen is present.
        if (_compositeInput != null) {
            _touchOverlay = new TouchControlsOverlay { Name = "TouchControls" };
            AddChild(_touchOverlay);
            _touchOverlay.BindVehicle(_vehicle, _compositeInput);
            _touchOverlay.BindController(_controller);
            _touchOverlay.BindMap(mapOverlay);
            _touchOverlay.BindCamera(_vehicleCamera);
            _touchOverlay.BindInfoCard(_vehicleInfo);
            _touchOverlay.BindHud(hud);
        }

        // M4: the result overlay owns the mission-finish screen (MISSION FINISHED / score / rank /
        // name input) and the high-score board opens from it; the HUD stops drawing its own copy.
        // In classic mode the original ghud.sii MissionEnd panel (right-hand result page with the
        // six-row high-score table) replaces the modern dialog and is created lazily on finish.
        if (!UiStyle.IsClassic) {
            _resultOverlay = ResultOverlay.Ensure();
            if (_resultOverlay != null) {
                _resultOverlay.HighScoresRequested += OnResultHighScoresRequested;
            }
        }

        string? debugDock = System.Environment.GetEnvironmentVariable("BUSDRIVER_ROUTE_DEBUG_DOCK");
        if (int.TryParse(debugDock, out int dockStop) && dockStop > 0 && dockStop < _route.StopCount) {
            _debugDockStop = dockStop;
            _debugAutoServe = System.Environment.GetEnvironmentVariable("BUSDRIVER_ROUTE_DEBUG_AUTOSERVE") == "1";
            _debugHoldDwell = System.Environment.GetEnvironmentVariable("BUSDRIVER_ROUTE_DEBUG_HOLD_DWELL") == "1";
            GD.Print($"RouteDriveTest: debug dock mode at stop #{dockStop} " +
                     $"({StopNodeName(_route.Stops[dockStop])}, approach " +
                     $"{_route.Stops[dockStop].ApproachHeadingDegrees:0.##}°)" +
                     (_debugAutoServe ? ", auto-serve (doors open when docking is ready)" : "") +
                     (_debugHoldDwell ? ", hold dwell (stop camera stays for capture)" : ""));
        }

        string? capturePath = System.Environment.GetEnvironmentVariable("BUSDRIVER_ROUTE_CAPTURE");
        if (!string.IsNullOrWhiteSpace(capturePath)) {
            _ = CaptureAsync(capturePath!.Trim());
        }

        GD.Print($"RouteDriveTest: spawn pos={_route.Spawn.Position} heading={_route.Spawn.HeadingDegrees:0.##}° " +
                 $"forward={_route.Spawn.Forward} (evidence: {_route.Spawn.Evidence})");
        GD.Print($"RouteDriveTest: streaming enabled, chunks={_manager.LoadedChunkCount}/{_manager.TotalChunkCount} " +
                 $"origins={_manager.LoadedOriginCount}/{_manager.TotalOriginCount}");

        // The scene is fully set up (route, spawn area, vehicle, HUD): the loading overlay can hide.
        // A failure reported by the spawn checks keeps priority over "ready".
        if (LoadingProgressHub.CurrentStage != LoadingProgressHub.Stage.Failed) {
            LoadingProgressHub.Complete();
        }

        if (selfTest) {
            int scale = ParseEnvInt("BUSDRIVER_ROUTE_SELFTEST_SPEED", 8);
            _ = RunSelfTestAsync(Mathf.Max(scale, 1));
            return;
        }

        string? switchTarget = System.Environment.GetEnvironmentVariable("BUSDRIVER_ROUTE_SELFTEST_SWITCH");
        if (!string.IsNullOrWhiteSpace(switchTarget)) {
            _ = RunRouteSwitchSelfTestAsync(switchTarget.Trim());
        }
    }

    /// <summary>
    /// Mission AI traffic: the scene carries a <see cref="TrafficMapAttachment"/> ("TrafficIntegration").
    /// The lane graph is baked from the mission's own map (currently every mission route runs on
    /// <c>bus1</c>, but the scene is data-driven and <c>base/map/</c> ships other maps), so the path is
    /// handed over before the attachment's first attach pass (the route is assembled synchronously in
    /// <see cref="ReadyAsync"/> before the first <c>await</c>). Missing node = mission simply runs
    /// without traffic; <c>BUSDRIVER_TRAFFIC=0</c> keeps the attachment dormant.
    /// </summary>
    /// <summary>
    /// S1 scoring event sources 0x0E/0x0F: once the AI traffic lane graph exists, build the
    /// engine-independent <see cref="TrafficRuleApproachTable"/> and score the player's signalized
    /// junction crossings against the same <see cref="TrafficSignalController"/> that drives the AI
    /// lights. Original evidence: FUN_004df050 fires 0x0E when the crossed group state is not the
    /// expected green slot and 0x0F when it is (see docs/scoring-parity-report.md).
    /// </summary>
    void UpdateTrafficRuleScoring() {
        if (_controller == null || _traffic == null) {
            return;
        }

        TrafficDirector? director = _traffic.Director;
        if (director == null) {
            return;
        }

        if (_trafficRuleTracker == null) {
            TrafficLaneGraph? graph = director.LaneGraph;
            if (graph == null || graph.SignalPlans.Length == 0) {
                return;
            }

            TrafficRuleApproach[] approaches = TrafficRuleApproachTable.Build(graph);
            if (approaches.Length == 0) {
                return;
            }

            _trafficRuleTracker = new TrafficRuleTracker(approaches);
            _trafficRuleApproachCount = approaches.Length;
            _trafficLightApproachTracker = new TrafficLightApproachTracker(approaches);
            _trafficLightApproachGroups = _trafficLightApproachTracker.ApproachGroupCount;
            GD.Print($"RouteDriveTest: traffic rule scoring armed approaches={approaches.Length} " +
                     $"plans={director.SignalPlanCount} lanes={director.GraphLaneCount} " +
                     $"approachGroups={_trafficLightApproachGroups}");
        }

        TrafficSignalController? signals = director.SignalController;
        if (signals == null || _vehicle == null) {
            return;
        }

        // 0x07 / 0x09: one event per signalised approach group entry, using the light state at
        // entry (red → −10, green → +10, yellow ignored). Project-defined trigger, observed points.
        if (_trafficLightApproachTracker != null) {
            TrafficLightApproachResult approach = _trafficLightApproachTracker.Observe(
                ToVec(_vehicle.GlobalPosition),
                ToVec(_vehicle.GlobalTransform.Basis.Z.Normalized()),
                (plan, group) => signals.GetGroupState(plan, group, director.SimTime));
            if (approach.Fired && approach.State != TrafficLightState.Yellow) {
                _trafficLightApproachEvents++;
                bool lightAccepted = _controller.Session.ReportTrafficLightApproach(approach.State);
                GD.Print($"RouteDriveTest: traffic light approach {approach.State} " +
                         $"junction={approach.JunctionId} plan={approach.PlanIndex} group={approach.Group} " +
                         $"accepted={lightAccepted} approaches={_trafficLightApproachEvents}");
            }
        }

        TrafficRuleResult result = _trafficRuleTracker.Observe(
            ToVec(_vehicle.GlobalPosition),
            ToVec(_vehicle.GlobalTransform.Basis.Z.Normalized()),
            (plan, group) => signals.GetGroupState(plan, group, director.SimTime));
        if (result.Outcome == TrafficRuleOutcome.None) {
            return;
        }

        _trafficRuleCrossings++;
        bool accepted = _controller.Session.ReportTrafficRule(result.Outcome);
        GD.Print($"RouteDriveTest: traffic rule {result.Outcome} junction={result.JunctionId} " +
                 $"plan={result.PlanIndex} group={result.Group} accepted={accepted} " +
                 $"crossings={_trafficRuleCrossings}");
    }

    void SetUpTraffic() {
        _traffic = GetNodeOrNull<TrafficMapAttachment>("TrafficIntegration");
        if (_traffic is null) {
            GD.Print("RouteDriveTest: no TrafficIntegration node; mission runs without AI traffic " +
                     "(add one, or set BUSDRIVER_TRAFFIC=1 in a scene that has it)");
            return;
        }

        _traffic.SetMapPath(_route.MapPath);
        GD.Print($"RouteDriveTest: AI traffic map='{_route.MapPath}' (scene default; " +
                 "BUSDRIVER_TRAFFIC=0 disables, BUSDRIVER_TRAFFIC_MAX caps vehicles)");
    }

    /// <summary>
    /// Headless self-test environment: deterministic save directory, an electrified default profile
    /// (so the energy/depot assertions have a battery ledger) and the energy sidecar load switch.
    /// Runs before the map/vehicle setup so the real loader chain sees the profile and save dir.
    /// </summary>
    void PrepareSelfTestEnergyEnvironment(bool selfTest) {
        if (!selfTest) {
            return;
        }

        if (string.IsNullOrWhiteSpace(System.Environment.GetEnvironmentVariable("BUSDRIVER_POWERTRAIN"))) {
            System.Environment.SetEnvironmentVariable("BUSDRIVER_POWERTRAIN", "bev");
            GD.Print("RouteDriveTest self-test: BUSDRIVER_POWERTRAIN unset -> bev " +
                     "(energy/depot assertions need an electrified adapter)");
        }
        if (string.IsNullOrWhiteSpace(System.Environment.GetEnvironmentVariable(RouteDriveController.EnergyLoadEnv))) {
            System.Environment.SetEnvironmentVariable(RouteDriveController.EnergyLoadEnv, "1");
            GD.Print("RouteDriveTest self-test: BUSDRIVER_ROUTE_ENERGY_LOAD=1 (session sidecar round-trip)");
        }

        string saveDirectory = Path.Combine(ProjectSettings.GlobalizePath("res://"), "save", "selftest");
        Directory.CreateDirectory(saveDirectory);
        System.Environment.SetEnvironmentVariable(MissionResultStore.SaveDirectoryEnv, saveDirectory);
        string staleSave = Path.Combine(saveDirectory, _route.MissionId + MissionSaveStore.SaveFileExtension);
        if (File.Exists(staleSave)) {
            File.Delete(staleSave);
        }
        string staleEnergy = RouteDriveController.ResolveEnergySavePath(_route.MissionId);
        if (File.Exists(staleEnergy)) {
            File.Delete(staleEnergy);
        }
        GD.Print($"RouteDriveTest self-test: save dir='{saveDirectory}' energy sidecar='{staleEnergy}'");
    }

    void ApplyLighting() {
        if (ApplyMissionEnvironment && _route.Suns.Length > 0 && _route.Skies.Length > 0) {
            _appliedSunIndex = _route.SunIndices.Length > 0 ? _route.SunIndices[0] : 0;
            _appliedSkyIndex = _route.SkyIndices.Length > 0 ? _route.SkyIndices[0] : 0;
            EnvironmentLighting.Apply(this, _route.Suns[0], _route.Skies[0]);
            return;
        }

        AddChild(OutdoorSceneLighting.CreateSun());
        AddChild(OutdoorSceneLighting.CreateWorldEnvironment());
    }

    public override void _ExitTree() {
        // Debug pause/quit hook: the mission energy sidecar is written when the scene goes away after
        // the debriefing (idempotent; the mission finish/depot paths already write it once).
        if (_controller != null) {
            _controller.SaveEnergySessionNow();
        }
        DebugConsole.Instance?.UnregisterVehicleHost(this);
        DebugConsole.Instance?.UnregisterWorldHost(this);
        DebugConsole.Instance?.UnregisterRouteHost(this);
        // A pending mission is only kept across the reload that LoadRoute accepted; on any other exit
        // (quit/editor stop) it must not leak into the next RouteDriveTest instance.
        if (!_reloadAccepted) {
            _pendingMissionReload = null;
        }

        // M4: drop the result overlay's event subscription so the persistent overlay never calls into
        // a freed scene instance.
        if (_resultOverlay != null && GodotObject.IsInstanceValid(_resultOverlay)) {
            _resultOverlay.HighScoresRequested -= OnResultHighScoresRequested;
        }
    }

    // ------------------------------------------------------------------------------------------
    // IVehicleConsoleHost : `vehicle` (list / switch) and `unstuck`
    // ------------------------------------------------------------------------------------------

    public string CurrentVehicle =>
        _vehicle != null && GodotObject.IsInstanceValid(_vehicle) ? _vehicle.Name.ToString() : "";

    public string CurrentVehiclePath => _vehicleSiiPath;

    public VehicleSelectionContext SelectionContext => new() {
        ExplicitProfile = _electrifiedProfile,
        DebugOverrideApplied = _electrifiedProfile != null,
        DebugOverrideNote = _electrifiedProfile != null
            ? "BUSDRIVER_POWERTRAIN explicit powertrain override is active for this scene."
            : "",
        IsRouteScene = true,
        FooterHintKey = "ui_vehicle_hint_route",
    };

    public string CurrentVehiclePose {
        get {
            if (_vehicle == null || !GodotObject.IsInstanceValid(_vehicle)) {
                return "";
            }
            Vector3 position = _vehicle.GlobalPosition;
            return $"pos=({position.X:F1},{position.Y:F1},{position.Z:F1}) " +
                   $"yaw={Mathf.RadToDeg(_vehicle.Rotation.Y):F1}deg";
        }
    }

    public IReadOnlyList<string> ListVehicles() {
        var paths = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in VehicleSiiLibrary.ListDriveableSii()) {
            paths.Add(path);
        }
        // ETS2 Coaches DLC bodies are composed by Ets2CoachDriveRig instead of VehicleLoader, so they get
        // their own `ets2:` namespace in the same list. Empty unless an ETS2 install is mounted (additive
        // mode keeps the Bus Driver units above them); see Ets2CoachCatalog.
        foreach (string path in Ets2CoachCatalog.List(GamePaths.Vfs)) {
            paths.Add(path);
        }
        return new List<string>(paths);
    }

    /// <summary>
    /// Debug-only vehicle swap (console `vehicle &lt;name&gt;`): respawns at the old pose and keeps the
    /// mission session running. The controller keeps the route state; the new SII may have a different
    /// body/capacity, so the HUD and the session totals can disagree — this is a developer tool.
    ///
    /// <para>The argument may also be an ETS2 coach catalog entry (<c>ets2:man_lions_24</c>,
    /// <c>ets2:def/vehicle/bus_desktop/man_lions_24.sii</c> or the bare stem) when the ETS2 data is
    /// mounted; that path builds a <see cref="VehicleController"/> through
    /// <see cref="Ets2CoachVehicleFactory"/> instead of <c>VehicleLoader</c>.</para>
    /// </summary>
    public bool SwitchVehicle(string argument, out string message) {
        if (_vehicle == null || !GodotObject.IsInstanceValid(_vehicle)) {
            message = "vehicle: no vehicle to replace";
            return false;
        }

        // Bus Driver units first: a `vehicle/driveable/*.sii` of the same name always wins over an ETS2
        // coach stem, so the console stays deterministic when both families are mounted.
        bool ets2Coach = false;
        string path;
        if (VehicleSiiLibrary.TryResolve(argument, out string siiPath)) {
            path = siiPath;
        } else if (Ets2CoachCatalog.TryResolve(GamePaths.Vfs, argument, out string coachPath)) {
            path = coachPath;
            ets2Coach = true;
        } else {
            message = $"vehicle: unknown vehicle '{argument}' (try 'vehicle list')";
            return false;
        }
        if (string.Equals(path, _vehicleSiiPath, StringComparison.OrdinalIgnoreCase)) {
            message = $"vehicle: '{VehicleSiiLibrary.Stem(path)}' is already active";
            return true;
        }

        Vector3 oldPosition = _vehicle.GlobalPosition;
        VehicleController oldVehicle = _vehicle;
        // Respawn policy: the electrified energy/distance/totals survive a vehicle switch (the new unit
        // continues the same mission session; a teleport-like position change adds no distance). An ETS2
        // coach has no electrified adapter, so the captured session is simply not restored.
        ElectrifiedSessionState? carriedSession = oldVehicle.CaptureElectrifiedSession(
            _controller?.Session?.ElapsedSeconds ?? 0f, paused: false);

        VehicleController newVehicle;
        try {
            if (ets2Coach) {
                if (!Ets2CoachVehicleFactory.TryBuild(this, path, oldPosition.Y,
                        out VehicleController? coach, out string coachError) || coach == null) {
                    message = coachError;
                    return false;
                }
                newVehicle = coach;
            } else {
                newVehicle = VehicleLoader.LoadFromSii(
                    "/" + path,
                    this,
                    groundY: oldPosition.Y,
                    readPlayerInput: true,
                    electrified: _electrifiedProfile);
            }
        } catch (Exception e) {
            message = $"vehicle: failed to load '{path}': {e.Message}";
            return false;
        }

        // Put the replacement on the ground at its own rest height: copying the old body-origin Y is wrong
        // when the wheelbase/origin heights differ (XMQ6127 origin 0.245 m vs ETS2 coach 1.0 m), which
        // buried the coach's tyres and let the bottomed springs launch the body.
        VehicleSpawnHelper.PlaceReplacementAt(oldVehicle, newVehicle, oldPosition);
        if (carriedSession != null) {
            newVehicle.RestoreElectrifiedSession(carriedSession);
        }
        _vehicle = newVehicle;
        _vehicleSiiPath = path;

        // Keep the same composite source (keyboard + touch) across the debug vehicle swap so the
        // touch overlay's gear type / wheel feedback simply rebind to the replacement bus.
        if (_compositeInput != null) {
            newVehicle.InputSource = _compositeInput;
        }

        _controller.SetVehicleForDebug(newVehicle);
        // The traffic director caches the player body for obstacles / spawn band / recovery queries;
        // rebind it to the replacement or it keeps steering traffic around the freed old body.
        _traffic?.SetPlayer(newVehicle);
        _traffic?.Director?.SetPlayer(newVehicle);
        if (_vehicleCamera != null && GodotObject.IsInstanceValid(_vehicleCamera)) {
            _vehicleCamera.Target = newVehicle;
            _vehicleCamera.Profile = newVehicle.CameraProfile;
        }
        if (_vehicleInfo != null && GodotObject.IsInstanceValid(_vehicleInfo)) {
            _vehicleInfo.Target = newVehicle;
        }
        if (_mirrorRig != null && GodotObject.IsInstanceValid(_mirrorRig)) {
            _mirrorRig.Target = newVehicle;
        }
        _touchOverlay?.BindVehicle(newVehicle, _compositeInput);
        SyncDebugHud(newVehicle);

        oldVehicle.QueueFree();
        message = $"vehicle: debug-switched to '{VehicleSiiLibrary.Stem(path)}' ({newVehicle.Name}) at {oldPosition}; " +
                  (ets2Coach
                      ? "ETS2 coach body, route session/score kept; switch back with `vehicle " +
                        VehicleSiiLibrary.Stem(_route.VehicleSiiPath) + "`"
                      : "route session, score and passengers were not reset");
        GD.PushWarning("RouteDriveTest: " + message);
        return true;
    }

    /// <summary>VVVF vehicles default to the text telemetry HUD; BUSDRIVER_DEBUG_HUD=0/1 overrides.</summary>
    private void SyncDebugHud(VehicleController vehicle) {
        bool want = VehicleDebugHud.ShouldAutoShow(vehicle);
        if (!want) {
            if (_debugHud != null) {
                _debugHud.QueueFree();
                _debugHud = null;
            }
            return;
        }

        if (_debugHud == null || !GodotObject.IsInstanceValid(_debugHud)) {
            _debugHud = new VehicleDebugHud {
                Name = "Hud",
                Target = vehicle,
                Camera = _vehicleCamera,
            };
            AddChild(_debugHud);
            return;
        }

        _debugHud.Target = vehicle;
        _debugHud.Camera = _vehicleCamera;
    }

    /// <summary>Lifts the bus 2.5 m and zeroes its velocities (console `unstuck`).</summary>
    public bool Unstuck(out string message) {
        if (_vehicle == null || !GodotObject.IsInstanceValid(_vehicle)) {
            message = "unstuck: no active vehicle";
            return false;
        }
        _vehicle.Unstuck();
        message = $"unstuck: {_vehicle.Name} lifted to {_vehicle.GlobalPosition}";
        GD.Print("RouteDriveTest: " + message);
        return true;
    }

    // ------------------------------------------------------------------------------------------
    // IWorldConsoleHost : g_info / g_set_sun / g_set_sky / g_bus_stop_dump / g_find_stop
    // ------------------------------------------------------------------------------------------

    public string GetWorldStats() =>
        $"chunks={_manager?.LoadedChunkCount ?? 0}/{_manager?.TotalChunkCount ?? 0} " +
        $"origins={_manager?.LoadedOriginCount ?? 0}/{_manager?.TotalOriginCount ?? 0}";

    public bool ApplySun(int index, out string message) {
        if (_route.Suns.Length == 0) {
            message = "g_set_sun: the active route has no sun presets";
            return false;
        }
        if (!SunSkyDatabase.TryGetSun(index, out _)) {
            message = $"g_set_sun: sun_data.def has no preset {index} ({SunSkyDatabase.LastError})";
            return false;
        }
        EnvironmentLighting.Apply(this, index, _appliedSkyIndex);
        _appliedSunIndex = index;
        message = $"g_set_sun: applied sun preset {index} (sky {_appliedSkyIndex})";
        return true;
    }

    public bool ApplySky(int index, out string message) {
        if (_route.Skies.Length == 0) {
            message = "g_set_sky: the active route has no sky presets";
            return false;
        }
        if (!SunSkyDatabase.TryGetSky(index, out _)) {
            message = $"g_set_sky: sky_data.def has no preset {index} ({SunSkyDatabase.LastError})";
            return false;
        }
        EnvironmentLighting.Apply(this, _appliedSunIndex, index);
        _appliedSkyIndex = index;
        message = $"g_set_sky: applied sky preset {index} (sun {_appliedSunIndex})";
        return true;
    }

    public string DumpBusStops() {
        if (_route.StopCount == 0) {
            return "g_bus_stop_dump: the active route has no stops";
        }
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture,
            $"g_bus_stop_dump: {_route.StopCount} stop(s) of mission '{_route.MissionId}'");
        foreach (RouteStopDefinition stop in _route.Stops) {
            bool served = _servedStopIds.Contains(stop.StopId) ||
                          (_controller?.Session != null && _controller.Session.NextStopIndex > stop.Order);
            text.Append('\n').Append(CultureInfo.InvariantCulture,
                $"  #{stop.Order} stopID={stop.StopId} node={stop.MbdNodeIndex} " +
                $"name={DisplayStopName(stop)} served={(served ? "yes" : "no")}");
        }
        return text.ToString();
    }

    public string FindStop(string argument) {
        string query = (argument ?? "").Trim();
        if (query.Length == 0) {
            return "g_find_stop: missing stop id/name (usage: g_find_stop <id|name>)";
        }

        bool numeric = uint.TryParse(query, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint stopId);
        foreach (RouteStopDefinition stop in _route.Stops) {
            bool match = numeric
                ? stop.StopId == stopId
                : DisplayStopName(stop).Contains(query, StringComparison.OrdinalIgnoreCase);
            if (!match) {
                continue;
            }
            bool served = _servedStopIds.Contains(stop.StopId) ||
                          (_controller?.Session != null && _controller.Session.NextStopIndex > stop.Order);
            return $"g_find_stop: #{stop.Order} stopID={stop.StopId} node={stop.MbdNodeIndex} " +
                   $"name={DisplayStopName(stop)} served={(served ? "yes" : "no")} pos={stop.Position}";
        }
        return $"g_find_stop: '<not found>' for '{query}'";
    }

    string DisplayStopName(RouteStopDefinition stop) =>
        string.IsNullOrWhiteSpace(stop.BusStopDefName) ? StopNodeName(stop) : stop.BusStopDefName;

    // ------------------------------------------------------------------------------------------
    // IRouteConsoleHost : `route` (list missions / load another line at runtime)
    // ------------------------------------------------------------------------------------------

    public string CurrentRoute => _route?.MissionId ?? "";

    /// <summary>Every mission id in the mounted game data (<c>def/route/*.sii</c>), sorted.</summary>
    public IReadOnlyList<string> ListRoutes() =>
        MissionCatalogLoader.LoadCatalog().Entries
            .Select(entry => entry.MissionId)
            .OrderBy(id => id, StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>
    /// Console `route &lt;mission&gt;`: assembles the requested mission through the data layer and
    /// reloads this dev scene so the new route, map streaming, mission vehicle, session, HUD and
    /// console providers are all rebuilt (fresh spawn and score, like loading the line from the
    /// route menu). The old scene stays untouched when the id is unknown or assembly fails.
    /// </summary>
    public bool LoadRoute(string argument, out string message) {
        string id = (argument ?? "").Trim();
        if (id.Length == 0) {
            message = "route: missing mission id (usage: route <mission>; 'route list' shows every id)";
            return false;
        }

        SceneTree? tree = GetTree();
        if (tree == null) {
            message = "route: the route scene is not inside the scene tree";
            return false;
        }
        // One switch at a time: the first ReloadCurrentScene() removes current_scene immediately, so a
        // second call in the same frame would fail and (worse) clear the accepted pending mission.
        if (_pendingMissionReload != null) {
            message = $"route: switch to '{_pendingMissionReload}' is already pending; waiting for the scene reload";
            return false;
        }
        // The switch reloads `this` scene; that only means "load another line" when this scene is the
        // running one (it is when scenes/dev/RouteDriveTest.tscn runs from the editor or the command line).
        if (!ReferenceEquals(tree.CurrentScene, this)) {
            message = "route: RouteDriveTest is not the current scene; runtime route switching needs it to " +
                      "run as the active scene";
            return false;
        }

        RouteDefinition route;
        try {
            route = RouteAssembler.LoadRoute(id);
        } catch (Exception e) {
            message = $"route: cannot load '{id}': {e.Message}";
            return false;
        }

        if (string.Equals(route.MissionId, _route?.MissionId, StringComparison.OrdinalIgnoreCase)) {
            message = $"route: '{route.MissionId}' is already the active route";
            return true;
        }

        string previous = CurrentRoute;
        _pendingMissionReload = route.MissionId;
        // Godot removes current_scene (running its _ExitTree) inside ReloadCurrentScene, so the flag
        // that keeps the pending mission alive must be set *before* the call, not after it returns.
        _reloadAccepted = true;
        Error error = tree.ReloadCurrentScene();
        if (error != Error.Ok) {
            _pendingMissionReload = null;
            _reloadAccepted = false;
            message = $"route: reloading the scene for '{route.MissionId}' failed ({error}); " +
                      $"still driving '{previous}'";
            return false;
        }

        message = $"route: loading '{route.MissionId}' ({route.StopCount} stops, map '{route.MapPath}', " +
                  $"vehicle '{route.VehicleSiiPath}'); route session restarts (fresh spawn and score)";
        GD.Print("RouteDriveTest: " + message);
        return true;
    }

    void SpawnRouteStops() {
        if (!SpawnStopMarkers) {
            return;
        }

        // The map chunk stream already spawns every BusStop origin through BusStopOriginHandler
        // (plate + shelter + trigger zone). This scene only adds route-level beacons on top of the
        // existing stops; re-running BusStopSpawner.AttachTo here duplicated the visual stop meshes.
        var root = new Node3D { Name = "RouteStops" };
        AddChild(root);
        foreach (RouteStopDefinition stop in _route.Stops) {
            var stopRoot = new Node3D {
                Name = $"Stop_{stop.Order}_{stop.StopId}",
                Position = ToGodot(stop.Position),
                Rotation = MbdModelSpawner.RotationFromNodeDirection(stop.Direction),
            };
            root.AddChild(stopRoot);
            _beacons.Add(CreateBeacon(stopRoot, stop.Order));
        }
    }

    static MeshInstance3D CreateBeacon(Node3D parent, int order) {
        // Floating marker above the roof line: the stop node is where the bus parks, so a full-height
        // column would pass through the vehicle.
        var mesh = new MeshInstance3D {
            Name = "beacon",
            Position = new Vector3(0f, 5.5f, 0f),
            Mesh = new CylinderMesh {
                TopRadius = 0.35f,
                BottomRadius = 0.35f,
                Height = 2f,
                RadialSegments = 8,
            },
            MaterialOverride = new StandardMaterial3D {
                AlbedoColor = new Color(1f, 0.8f, 0.2f),
                EmissionEnabled = true,
                Emission = new Color(1f, 0.7f, 0.1f),
                EmissionEnergyMultiplier = 2f,
                ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            },
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
        };
        parent.AddChild(mesh);
        return mesh;
    }

    /// <summary>
    /// M2-23: the mirror PIP is a driving HUD. Hide it (and its render targets) as soon as the mission
    /// result owns the screen or a stop/cinematic camera replaces the driving camera; the pause menu
    /// is covered by the tree pause inside <see cref="VehicleMirrorRig"/> itself.
    /// </summary>
    void UpdateMirrorSuppression() {
        if (_mirrorRig == null || !GodotObject.IsInstanceValid(_mirrorRig)) {
            return;
        }

        bool drivingCamera = _vehicleCamera != null
                             && GodotObject.IsInstanceValid(_vehicleCamera)
                             && _vehicleCamera.Current;
        _mirrorRig.Suppressed = (_controller?.Finished ?? false) || !drivingCamera;
    }

    public override void _Process(double delta) {
        UpdateTrafficRuleScoring();
        UpdateBeacons();
        UpdateTargetStopPlate();
        UpdateRouteStopCamera();
        MaybeShowResultOverlay();
        UpdateMirrorSuppression();

        // Debug dock: hold the bus at the configured stop so a windowed capture shows the parking
        // accuracy readout (distance/angle/speed/hold) without driving the route by hand.
        if (_debugDockStop > 0 && _controller != null && !_controller.Finished &&
            _controller.Session.NextStopIndex == _debugDockStop) {
            HoldBusAt(_route.Stops[_debugDockStop]);
            if (_debugAutoServe && _controller.DockingReady && !_controller.ServiceDoorsOpen) {
                _vehicle.Doors.Snap(fullyOpen: true);
            }

            // Screenshot aid: freeze the dwell timer on the first served frame so a windowed capture
            // always shows the mission stop camera and the crowd instead of racing a 7 s dwell.
            if (_debugHoldDwell && _controller.Session.Phase == RouteSessionPhase.AtStop) {
                _controller.DebugTimeScale = 0f;
            }
        }
    }

    /// <summary>
    /// M4: hands the finished mission to the persistent result overlay exactly once and disables the
    /// HUD's own finish panel / name prompt (the overlay owns that content now).
    /// </summary>
    void MaybeShowResultOverlay() {
        if (_resultOverlayShown || _controller == null || !_controller.Finished ||
            _controller.Debriefing == null) {
            return;
        }

        _resultOverlayShown = true;
        if (_routeHud != null && GodotObject.IsInstanceValid(_routeHud)) {
            _routeHud.SuppressFinishPanel = true;
        }

        if (UiStyle.IsClassic) {
            ClassicResultOverlay? classic = _classicResultOverlay;
            if (classic == null || !GodotObject.IsInstanceValid(classic)) {
                classic = ClassicResultOverlay.Ensure();
                if (classic == null) {
                    return;
                }
                _classicResultOverlay = classic;
            }

            classic.ShowFor(_controller);
            GD.Print("[classic-ui] RouteDrive result switched to the classic MissionEnd page");
            return;
        }

        ResultOverlay? overlay = _resultOverlay;
        if (overlay == null || !GodotObject.IsInstanceValid(overlay)) {
            overlay = ResultOverlay.Ensure();
            if (overlay == null) {
                return;
            }
            _resultOverlay = overlay;
            overlay.HighScoresRequested += OnResultHighScoresRequested;
        }

        overlay.ShowFor(_controller);
    }

    /// <summary>M4: the result screen's HIGH SCORES button opens the persistent high-score board.</summary>
    void OnResultHighScoresRequested() {
        if (_controller == null || !GodotObject.IsInstanceValid(_controller) || _route == null) {
            return;
        }
        HighScoreOverlay.Show(_route.MissionId, _controller.SaveRank);
    }

    /// <summary>
    /// Switches to the mission-defined stop camera while the bus serves a stop (the route's
    /// <c>bus_stop_cameras[order]</c> placement), then restores the driving camera and removes the
    /// served stop's crowd when the dwell ends. The stop camera replaces the driving view only; the
    /// vehicle keeps simulating (the original blends a cinematic view for the boarding sequence).
    /// </summary>
    void UpdateRouteStopCamera() {
        if (_controller?.Session == null) {
            return;
        }

        RouteSession session = _controller.Session;
        int serving = session.Phase == RouteSessionPhase.AtStop ? session.NextStopIndex : -1;

        if (serving == _stopCameraStopIndex) {
            if (serving >= 0 && session.ArrivalPresentationActive) {
                UpdatePresentationPositions(session);
            } else if (serving >= 0 && _presentationActive) {
                // The observed 6-second arrival window is over: restore the driving camera and let
                // the boarded crowd disappear even if the planned dwell/door closing still runs.
                EndStopPresentation(serving, removeCrowd: true);
            }
            return;
        }

        if (_stopCameraStopIndex >= 0) {
            EndStopPresentation(_stopCameraStopIndex, removeCrowd: true);
        }

        _stopCameraStopIndex = serving;
        if (serving < 0 || serving >= _route.Stops.Length) {
            return;
        }

        // Observed: the retail arrival handler compares the stop's sun_idx[]/sky_idx[] entry with the
        // applied environment and applies it on arrival (docs/busdriver-exe-recon.md §3.14).
        ApplyStopEnvironment(serving);
        BeginStopPresentation(serving);

        RouteStopDefinition stop = _route.Stops[serving];
        if (_vehicleCamera == null) {
            // Free/debug camera: serving still tracked (crowd animation), but no camera switch.
            return;
        }

        if (!stop.HasCameraPlacement) {
            GD.Print($"RouteDriveTest: stop #{serving} has no bus_stop_cameras placement; keeping driving camera");
            return;
        }

        _stopCamera = CreateStopCamera(stop);
        AddChild(_stopCamera);
        _stopCamera.Current = true;
        Vec3 cameraPosition = stop.CameraPlacement.Position;
        GD.Print($"RouteDriveTest: stop camera on for stop #{serving} ({_controller.StopLabel(serving)}) " +
                 $"pos=({cameraPosition.x:0.##},{cameraPosition.y:0.##},{cameraPosition.z:0.##}) " +
                 $"distanceToStop={stop.CameraDistanceToStop:0.###} m " +
                 $"presentation={RouteSession.ArrivalPresentationSeconds:0.0} s");
    }

    /// <summary>
    /// Applies the stop's per-stop <c>sun_idx[]</c>/<c>sky_idx[]</c> preset when it differs from the
    /// one already in use. Retail evidence: the arrival handler writes the stop's entry into the
    /// applied sun/sky fields before calling the environment update (docs/busdriver-exe-recon.md
    /// §3.14). Only the sun/sky presets are switched here; already spawned lamp/decal nodes do not
    /// re-light until the chunk reloads (known limitation recorded in docs/roadmap.md).
    /// </summary>
    void ApplyStopEnvironment(int stopIndex) {
        if (!ApplyMissionEnvironment || _route.Suns.Length == 0 || _route.Skies.Length == 0) {
            return;
        }

        int sun = _route.SunIndexForStop(stopIndex);
        int sky = _route.SkyIndexForStop(stopIndex);
        if (sun == _appliedSunIndex && sky == _appliedSkyIndex) {
            return;
        }

        EnvironmentLighting.Apply(this, sun, sky);
        _appliedSunIndex = sun;
        _appliedSkyIndex = sky;
        GD.Print($"RouteDriveTest: stop #{stopIndex} environment sun={sun} sky={sky} " +
                 $"(per-stop sun_idx/sky_idx)");
    }

    /// <summary>
    /// Starts the 6-second arrival presentation: the stop crowd walks towards the bus door and, when
    /// passengers alight, a duplicate crowd walks from the door back to the shelter. The retail
    /// 6-second timer is observed (<c>ctrl+0x90 = 6.0</c>); the walking path/duplicate is a
    /// project-defined presentation because crowd.pmg is a single static mesh with no PMA animation.
    /// </summary>
    void BeginStopPresentation(int serving) {
        _presentationActive = true;
        _presentationCrowd = null;
        _presentationAlighters = null;

        RouteStopDefinition stop = _route.Stops[serving];
        Node3D? stopNode = FindMapStop(stop);
        if (stopNode == null) {
            return;
        }

        Node3D? crowd = BusStopSpawner.GetPassengers(stopNode);
        if (crowd == null) {
            return;
        }

        _presentationCrowd = crowd;
        _presentationCrowdStart = crowd.GlobalPosition;
        _presentationDoorPoint = BusDoorPoint();

        StopArrivalResult? arrival = _controller?.LastArrival;
        if (arrival != null && arrival.PassengersLeaving > 0) {
            var alighters = (Node3D)crowd.Duplicate();
            alighters.Name = "alighters";
            stopNode.AddChild(alighters);
            alighters.GlobalPosition = _presentationDoorPoint;
            _presentationAlighters = alighters;
        }

        GD.Print($"RouteDriveTest: stop presentation started for stop #{serving}: " +
                 $"boarding={arrival?.PassengersBoarding ?? 0} leaving={arrival?.PassengersLeaving ?? 0} " +
                 $"crowd={crowd.Name}");
    }

    /// <summary>Moves the presentation crowd/alighters along the 6-second window (eased, with a bob).</summary>
    void UpdatePresentationPositions(RouteSession session) {
        float progress = 1f - Mathf.Clamp(
            session.ArrivalPresentationRemainingSeconds / RouteSession.ArrivalPresentationSeconds, 0f, 1f);
        float eased = progress * progress * (3f - 2f * progress);

        if (_presentationCrowd != null && GodotObject.IsInstanceValid(_presentationCrowd)) {
            Vector3 position = _presentationCrowdStart.Lerp(_presentationDoorPoint, eased);
            // Small vertical step so the walking crowd does not slide like a rigid block.
            position.Y += 0.05f * Mathf.Abs(Mathf.Sin(progress * Mathf.Pi * 4f)) * (1f - progress);
            _presentationCrowd.GlobalPosition = position;
        }

        if (_presentationAlighters != null && GodotObject.IsInstanceValid(_presentationAlighters)) {
            _presentationAlighters.GlobalPosition =
                _presentationDoorPoint.Lerp(_presentationCrowdStart, eased);
        }
    }

    /// <summary>Restores the driving camera and removes the presentation crowd / alighter duplicate.</summary>
    void EndStopPresentation(int served, bool removeCrowd) {
        _presentationActive = false;

        if (served >= 0 && served < _route.Stops.Length) {
            RouteStopDefinition servedStop = _route.Stops[served];
            _servedStopIds.Add(servedStop.StopId);

            Node3D? stopNode = FindMapStop(servedStop);
            if (removeCrowd && stopNode != null) {
                BusStopSpawner.RemovePassengers(stopNode);
            }
        }

        if (_presentationCrowd != null) {
            _presentationCrowd = null;
        }

        if (_presentationAlighters != null && GodotObject.IsInstanceValid(_presentationAlighters)) {
            _presentationAlighters.QueueFree();
        }
        _presentationAlighters = null;

        bool hadCamera = _stopCamera != null;
        if (_stopCamera != null && GodotObject.IsInstanceValid(_stopCamera)) {
            _stopCamera.QueueFree();
        }
        _stopCamera = null;
        if (hadCamera && _vehicleCamera != null) {
            _vehicleCamera.Current = true;
        }
        if (hadCamera) {
            GD.Print($"RouteDriveTest: stop presentation ended for stop #{served}; " +
                     "driving camera restored" + (removeCrowd ? " (crowd removed)" : ""));
        }
    }

    /// <summary>
    /// Approximate bus-door point for the presentation walk: 1.6 m to the physical right (-X basis)
    /// and 3.2 m forward of the body origin. Only cosmetic; the animation never feeds gameplay.
    /// </summary>
    Vector3 BusDoorPoint() {
        Basis basis = _vehicle.GlobalTransform.Basis;
        Vector3 point = _vehicle.GlobalPosition - basis.X * 1.6f + basis.Z * 3.2f;
        point.Y = _vehicle.GlobalPosition.Y;
        return point;
    }

    Camera3D CreateStopCamera(RouteStopDefinition stop) {
        Vector3 position = ToGodot(stop.CameraPlacement.Position);
        var camera = new Camera3D {
            Name = $"StopCamera_{stop.Order}",
            Position = position,
            Fov = 60f,
            Near = 0.1f,
            Far = 1500f,
        };

        // The placement quaternion's +Z points *away* from the stop node for every airport1 stop
        // (dot(forward, toNode) is -0.78..-0.99), i.e. the original cinematic camera looks along its
        // own -Z. Godot cameras also look along -Z, so pass the negated placement forward to LookingAt.
        Vector3 forward = -QuaternionForward(stop.CameraPlacement.Rotation);
        Basis basis;
        if (forward.LengthSquared() < 0.0001f) {
            Vector3 target = ToGodot(stop.Position) + new Vector3(0f, 1.5f, 0f);
            basis = Basis.LookingAt(target - position, Vector3.Up);
        } else {
            basis = Basis.LookingAt(forward.Normalized(), Vector3.Up);
        }

        camera.Transform = new Transform3D(basis, position);
        return camera;
    }

    /// <summary>Rotates +Z by the placement quaternion (x,y,z,w): the original's placement forward.</summary>
    static Vector3 QuaternionForward(Vec4 q) {
        float x = q.x;
        float y = q.y;
        float z = q.z;
        float w = q.w;
        return new Vector3(
            2f * (x * z + w * y),
            2f * (y * z - w * x),
            1f - 2f * (x * x + y * y));
    }

    /// <summary>
    /// Highlights the upcoming stop with the original's active ground plate (the orange stop area).
    /// The map chunk stream always builds the inactive plate; the route scene swaps the plate of the
    /// current target stop and restores it when the session advances or finishes.
    /// </summary>
    void UpdateTargetStopPlate() {
        if (_controller?.Session == null) {
            return;
        }

        int next = _controller.Finished ? -1 : _controller.Session.NextStopIndex;
        if (_highlightedStopRoot != null && !GodotObject.IsInstanceValid(_highlightedStopRoot)) {
            // The chunk that owned the stop was unloaded; re-apply once it streams back in.
            _highlightedStopRoot = null;
        }

        if (next != _highlightedStopIndex) {
            if (_highlightedStopRoot != null) {
                BusStopSpawner.SetPlateActive(_highlightedStopRoot, false);
                _highlightedStopRoot = null;
            }

            _highlightedStopIndex = next;
        }

        if (next < 0 || next >= _route.Stops.Length) {
            return;
        }

        if (_highlightedStopRoot == null) {
            Node3D? node = FindMapStop(_route.Stops[next]);
            if (node != null && BusStopSpawner.SetPlateActive(node, true)) {
                _highlightedStopRoot = node;
            }
        }
    }

    /// <summary>
    /// Applies the original's per-route bus-stop look: stops used by the active route show the green
    /// "active" shelter look (smiling signs), every other stop keeps the map's gray "inactive" look.
    /// The look is route-stable, so it is applied by the chunk loader at spawn time through
    /// <see cref="WorldChunkManager.RouteBusStopIds"/>; this scene does not rescan stop nodes per frame.
    /// </summary>
    Node3D? FindMapStop(RouteStopDefinition stop) {
        string nodeName = StopNodeName(stop);
        return GetTree().Root.FindChild(nodeName, recursive: true, owned: false) as Node3D;
    }

    static string StopNodeName(RouteStopDefinition stop) =>
        $"bus_stop_{stop.BusStopOriginIndex}_{stop.StopId}";

    void UpdateBeacons() {
        if (_controller?.Session == null) {
            return;
        }

        int next = _controller.Session.NextStopIndex;
        for (int i = 0; i < _beacons.Count; i++) {
            StandardMaterial3D? material = _beacons[i].MaterialOverride as StandardMaterial3D;
            if (material == null) {
                continue;
            }

            Color color = i < next ? new Color(0.3f, 0.9f, 0.3f)   // already served
                : i == next ? new Color(1f, 0.8f, 0.2f)            // current target
                : new Color(0.5f, 0.5f, 0.5f);                     // later stop
            material.AlbedoColor = color;
            material.Emission = color;
        }
    }

    /// <summary>
    /// Settles the streamed world around the spawn before the mission starts.
    ///
    /// <para>The mission vehicle is already in the physics world when streaming starts, so the first
    /// streaming passes must keep the spawn chunk loaded: the bus free-falls through the map while the
    /// road/terrain collision under it is unloaded, and on slow frames it drops below the terrain and
    /// is never caught again. The streaming camera is snapped to the bus before streaming starts
    /// (<see cref="VehicleMultiViewCamera.SnapToTarget"/>); this method additionally verifies that the
    /// spawn chunk survives the first passes, forces it back if a pass ever drops it, and waits for the
    /// ground raycast and the wheel contact before the route session is allowed to start.</para>
    /// </summary>
    async Task SettleStreamedSpawnAsync(Vector3 spawnPosition) {
        int settleFrames = Mathf.Max(ParseEnvInt("BUSDRIVER_ROUTE_SPAWN_SETTLE_FRAMES", 12), 1);
        int droppedFrames = 0;
        for (int i = 0; i < settleFrames; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            if (!_manager.IsPositionLoaded(spawnPosition)) {
                droppedFrames++;
                _manager.UpdateStreaming(spawnPosition);
            }
        }

        int groundTimeout = Mathf.Max(ParseEnvInt("BUSDRIVER_ROUTE_SPAWN_GROUND_TIMEOUT", 300), 1);
        int waited = 0;
        while (waited < groundTimeout && !HasGroundUnder(spawnPosition)) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            waited++;
        }

        if (!HasGroundUnder(spawnPosition)) {
            GD.PushError($"RouteDriveTest: no road/terrain collision under the spawn after {waited} frames; " +
                         "the mission vehicle would fall through the map");
            LoadingProgressHub.Fail("no road/terrain collision under the spawn; the mission vehicle would " +
                                    "fall through the map");
            return;
        }

        int wheelTimeout = 120;
        int wheelWaited = 0;
        while (wheelWaited < wheelTimeout && _vehicle.GroundedWheelCount == 0) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            wheelWaited++;
        }

        if (droppedFrames > 0) {
            GD.PushWarning($"RouteDriveTest: spawn chunk was unloaded during the first {settleFrames} " +
                           $"streaming pass(es) ({droppedFrames} frame(s)); re-streamed it and the ground " +
                           $"is present again (wheels grounded after {wheelWaited} frame(s))");
            return;
        }

        GD.Print($"RouteDriveTest: spawn chunk kept loaded through {settleFrames} streaming pass(es), " +
                 $"ground present, wheels grounded after {wheelWaited} frame(s) " +
                 $"(bodyY={_vehicle.GlobalPosition.Y:F3}, terrainY={ResolveGroundY(spawnPosition):F3})");
    }

    /// <summary>True when the road/terrain collision layer has a surface under <paramref name="position"/>.</summary>
    bool HasGroundUnder(Vector3 position) {
        var space = GetWorld3D()?.DirectSpaceState;
        if (space == null) {
            return false;
        }

        var query = PhysicsRayQueryParameters3D.Create(
            position + new Vector3(0f, 300f, 0f),
            position + new Vector3(0f, -300f, 0f),
            WorldPhysicsLayers.VehicleGroundMask);
        query.CollideWithAreas = false;
        return space.IntersectRay(query).Count > 0;
    }

    async Task WaitForSpawnAreaAsync(Vector3 spawnPosition) {
        int timeoutFrames = ParseEnvInt("BUSDRIVER_ROUTE_PRELOAD_TIMEOUT", 1800);
        int frame = 0;
        while (frame < timeoutFrames && !_manager.IsPositionLoaded(spawnPosition)) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            frame++;
            int total = _manager.TotalChunkCount;
            int loaded = _manager.LoadedChunkCount;
            LoadingProgressHub.Report(
                LoadingProgressHub.Stage.Chunks,
                total > 0 ? 0.3f + 0.4f * loaded / (float)total : 0.3f,
                $"{loaded}/{total}");
        }

        if (!_manager.IsPositionLoaded(spawnPosition)) {
            GD.PushError($"RouteDriveTest: spawn area still not loaded after {timeoutFrames} frames");
            LoadingProgressHub.Fail($"spawn area did not load within {timeoutFrames} frames");
        } else {
            GD.Print($"RouteDriveTest: spawn area loaded in {frame} frames");
        }

        for (int i = 0; i < 2; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }
    }

    float ResolveGroundY(Vector3 spawnPosition) {
        var space = GetWorld3D()?.DirectSpaceState;
        if (space == null) {
            return spawnPosition.Y;
        }

        const float probeHeight = 500f;
        var query = PhysicsRayQueryParameters3D.Create(
            spawnPosition + new Vector3(0f, probeHeight, 0f),
            spawnPosition + new Vector3(0f, -probeHeight, 0f),
            WorldPhysicsLayers.VehicleGroundMask);
        query.CollideWithAreas = false;
        Godot.Collections.Dictionary hit = space.IntersectRay(query);
        if (hit.Count > 0 && hit.TryGetValue("position", out Variant hitPosition)) {
            return hitPosition.AsVector3().Y;
        }

        GD.PushWarning("RouteDriveTest: no road/terrain under spawn; using configured Y");
        return spawnPosition.Y;
    }

    int CheckSpawnPose() {
        if (_vehicle == null) {
            GD.PushError("RouteDriveTest self-test: no vehicle to verify spawn pose");
            return 1;
        }

        float yawError = Mathf.RadToDeg(Mathf.AngleDifference(_vehicle.Rotation.Y, Mathf.DegToRad(_route.Spawn.HeadingDegrees)));
        if (Mathf.Abs(yawError) > 1f) {
            GD.PushError($"RouteDriveTest self-test: vehicle yaw {Mathf.RadToDeg(_vehicle.Rotation.Y):0.###}° " +
                         $"!= spawn heading {_route.Spawn.HeadingDegrees:0.###}° (error {yawError:0.###}°)");
            return 1;
        }

        GD.Print($"RouteDriveTest self-test spawn: pos={_vehicle.GlobalPosition}, " +
                 $"yaw={Mathf.RadToDeg(_vehicle.Rotation.Y):0.###}° (first-leg heading), stops[0].node.dir={_route.Stops[0].HeadingDegrees:0.###}°");
        return 0;
    }

    // Prison missions carry the retail quest item (FUN_004e27f0 demands it at controller init);
    // the MBD quest_point_item origin is the only shipped source, so the assembled prison route must
    // carry its points and a bus-lane route must not. The pickup gameplay itself is not implemented.
    int CheckQuestPoints() {
        int count = _route.QuestPointCount;
        if (count != _route.QuestNodeIndexes.Count) {
            GD.PushError($"RouteDriveTest self-test quest: {count} position(s) != " +
                         $"{_route.QuestNodeIndexes.Count} node index(es)");
            return 1;
        }

        if (_route.ControllerKind != MissionControllerKind.Prison) {
            if (count == 0) {
                GD.Print("RouteDriveTest self-test quest: none on a bus-lane route (expected 0)");
                return 0;
            }

            GD.PushError($"RouteDriveTest self-test quest: bus-lane route carries {count} quest point(s)");
            return 1;
        }

        if (count == 0) {
            GD.PushError("RouteDriveTest self-test quest: prison route carries no MBD quest points");
            return 1;
        }

        for (int i = 0; i < count; i++) {
            Vec3 position = _route.QuestPointPositions[i];
            if (!float.IsFinite(position.x) || !float.IsFinite(position.y) || !float.IsFinite(position.z)) {
                GD.PushError($"RouteDriveTest self-test quest: point {i} is not finite " +
                             $"({position.x}, {position.y}, {position.z})");
                return 1;
            }
        }

        Vec3 first = _route.QuestPointPositions[0];
        Vec3 last = _route.QuestPointPositions[count - 1];
        GD.Print($"RouteDriveTest self-test quest: {count} MBD quest point(s) wired into the prison route " +
                 $"(first=({first.x:0.#},{first.y:0.#},{first.z:0.#}), " +
                 $"last=({last.x:0.#},{last.y:0.#},{last.z:0.#}))");
        return 0;
    }

    // Mission models are route-scoped map props: the map carries every mission's models, and the world
    // loader must spawn only the records whose mission list names this route. The map editor, free-roam
    // map and debug scenes leave WorldChunkManager.RouteMissionModels unset and keep every model.
    int CheckMissionModels() {
        if (_manager == null || _manager.Map == null) {
            GD.PushError("RouteDriveTest self-test mission models: world manager/map not loaded");
            return 1;
        }

        MissionModelFilter? filter = _manager.RouteMissionModels;
        if (filter == null || filter.IsEmpty) {
            GD.PushError("RouteDriveTest self-test mission models: route mission-model filter is not installed");
            return 1;
        }

        Node3D? mapRoot = GetNodeOrNull<Node3D>("MapRoot");
        if (mapRoot == null) {
            GD.PushError("RouteDriveTest self-test mission models: MapRoot missing");
            return 1;
        }

        MbdFile map = _manager.Map;
        int expectedInLoadedChunks = 0;
        foreach (Node child in mapRoot.GetChildren()) {
            if (child is not WorldChunk chunk) {
                continue;
            }

            foreach (uint originIndex in chunk.OriginIndices) {
                if (originIndex < map.originCount &&
                    map.origins[originIndex] is MbdFile.MissionModel missionModel &&
                    filter.IsVisible(missionModel)) {
                    expectedInLoadedChunks++;
                }
            }
        }

        int spawned = 0;
        int foreign = 0;
        foreach (Node node in WalkMissionModelNodes(mapRoot)) {
            spawned++;
            string name = node.Name.ToString();
            if (!TryParseMissionModelNodeName(name, out uint originIndex)) {
                GD.PushError($"RouteDriveTest self-test mission models: cannot parse spawned node '{name}'");
                foreign++;
                continue;
            }

            if (originIndex >= map.originCount ||
                map.origins[originIndex] is not MbdFile.MissionModel record ||
                !filter.IsVisible(record)) {
                string missions = originIndex < map.originCount && map.origins[originIndex] is MbdFile.MissionModel other
                    ? string.Join(",", (other.missionName ?? []).Select(t => Token.GetString(t)))
                    : "(unreadable origin)";
                GD.PushError($"RouteDriveTest self-test mission models: origin {originIndex} spawned for " +
                             $"mission '{_route.MissionId}' but lists [{missions}]");
                foreign++;
            }
        }

        if (foreign != 0) {
            return 1;
        }

        // Every allowed model in a loaded chunk is a visible prop: it must have been spawned, and no
        // model outside the route list may exist. A nearby route with no mission models would make both
        // counts zero, which is fine (the foreign scan above still proves nothing leaked in).
        if (spawned != expectedInLoadedChunks) {
            GD.PushError($"RouteDriveTest self-test mission models: spawned {spawned} != " +
                         $"{expectedInLoadedChunks} allowed mission model(s) in loaded chunks");
            return 1;
        }

        GD.Print($"RouteDriveTest self-test mission models: spawned {spawned} model(s) for " +
                 $"'{_route.MissionId}', 0 foreign model(s), filter tokens={filter.Tokens.Count}");
        return 0;
    }

    static IEnumerable<Node> WalkMissionModelNodes(Node root) {
        foreach (Node child in root.GetChildren()) {
            if (child.Name.ToString().StartsWith("mission_model_", StringComparison.Ordinal)) {
                yield return child;
                continue;
            }

            foreach (Node nested in WalkMissionModelNodes(child)) {
                yield return nested;
            }
        }
    }

    static bool TryParseMissionModelNodeName(string name, out uint originIndex) {
        originIndex = 0;
        const string prefix = "mission_model_";
        if (!name.StartsWith(prefix, StringComparison.Ordinal)) {
            return false;
        }

        string rest = name[prefix.Length..];
        int separator = rest.IndexOf('_');
        if (separator <= 0) {
            return false;
        }

        return uint.TryParse(rest[..separator], NumberStyles.Integer, CultureInfo.InvariantCulture,
            out originIndex);
    }

    int CheckNoDuplicateStopVisuals() {
        Node? routeStops = GetNodeOrNull("RouteStops");
        if (routeStops == null) {
            GD.PushError("RouteDriveTest self-test: RouteStops root missing");
            return 1;
        }

        int stopNodes = 0;
        int visualMeshes = 0;
        int beacons = 0;
        foreach (Node child in routeStops.GetChildren()) {
            if (!child.Name.ToString().StartsWith("Stop_", StringComparison.Ordinal)) {
                continue;
            }

            stopNodes++;
            foreach (Node grandChild in child.GetChildren()) {
                string name = grandChild.Name.ToString();
                if (name.StartsWith("plate_", StringComparison.Ordinal) || name.StartsWith("shelter_", StringComparison.Ordinal)) {
                    visualMeshes++;
                } else if (name == "beacon") {
                    beacons++;
                }
            }
        }

        if (stopNodes != _route.StopCount) {
            GD.PushError($"RouteDriveTest self-test: RouteStops nodes {stopNodes} != stops {_route.StopCount}");
            return 1;
        }

        if (visualMeshes != 0) {
            GD.PushError($"RouteDriveTest self-test: {visualMeshes} duplicate stop visual mesh(es) under RouteStops; " +
                         "the map chunk stream already spawns every BusStop origin");
            return 1;
        }

        if (beacons != _route.StopCount) {
            GD.PushError($"RouteDriveTest self-test: beacons {beacons} != stops {_route.StopCount}");
            return 1;
        }

        GD.Print($"RouteDriveTest self-test stops: {stopNodes} route marker node(s), {beacons} beacon(s), " +
                 "0 duplicate plate/shelter meshes (map chunk spawn owns stop visuals)");
        return 0;
    }

    int CheckStopLook(RouteStopDefinition stop, bool expectedActive, string label, bool allowMissing = false) {
        Node3D? node = FindMapStop(stop);
        if (node == null) {
            if (allowMissing) {
                GD.Print($"RouteDriveTest self-test look: stop {stop.Order} node {StopNodeName(stop)} " +
                         $"not loaded, skipped ({label})");
                return 0;
            }

            GD.PushError($"RouteDriveTest self-test look: stop {stop.Order} node {StopNodeName(stop)} not loaded ({label})");
            return 1;
        }

        return CheckNodeStopLook(node, expectedActive, label);
    }

    int CheckNodeStopLook(Node3D node, bool expectedActive, string label) {
        if (!BusStopSpawner.HasShelterModel(node)) {
            GD.Print($"RouteDriveTest self-test look: {node.Name} has no shelter model (route marker), skipped ({label})");
            return 0;
        }

        bool active = BusStopSpawner.IsStopActive(node);
        if (active != expectedActive) {
            GD.PushError($"RouteDriveTest self-test look: {node.Name} active={active} expected={expectedActive} ({label})");
            return 1;
        }

        GD.Print($"RouteDriveTest self-test look: {node.Name} active={active} [{label}]");
        return 0;
    }

    Node3D? FindNonRouteStopNode() {
        var routeNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (RouteStopDefinition stop in _route.Stops) {
            routeNames.Add(StopNodeName(stop));
        }

        return FindNonRouteStopNode(GetTree().Root, routeNames);
    }

    static Node3D? FindNonRouteStopNode(Node node, HashSet<string> routeNames) {
        foreach (Node child in node.GetChildren()) {
            if (child is Node3D candidate && candidate.Name.ToString().StartsWith("bus_stop_", StringComparison.Ordinal)
                && !routeNames.Contains(candidate.Name)) {
                return candidate;
            }

            Node3D? nested = FindNonRouteStopNode(child, routeNames);
            if (nested != null) {
                return nested;
            }
        }

        return null;
    }

    int CheckStopPlate(RouteStopDefinition stop, bool expectedActive, string label, bool allowMissing = false) {
        Node3D? node = FindMapStop(stop);
        if (node == null) {
            if (allowMissing) {
                GD.Print($"RouteDriveTest self-test plate: stop {stop.Order} node {StopNodeName(stop)} " +
                         $"not loaded, skipped ({label})");
                return 0;
            }

            GD.PushError($"RouteDriveTest self-test plate: stop {stop.Order} node {StopNodeName(stop)} not loaded ({label})");
            return 1;
        }

        bool active = BusStopSpawner.IsPlateActive(node);
        string platePath = BusStopSpawner.CurrentPlatePmdPath(node);
        string activePath = BusStopDefLoader.GetModel(stop.StopNum)?.ResolvePlatePmdPath(active: true) ?? "";
        // Assert the attached mesh, not just the plate_active meta: defs without an inactive plate
        // (NOPLATE-*) used to fall back to the active mesh while the flag still said inactive.
        bool attachesActivePlate = !string.IsNullOrEmpty(activePath) &&
                                   string.Equals(platePath, activePath, StringComparison.Ordinal);
        bool pathOk = expectedActive ? attachesActivePlate : !attachesActivePlate;
        if (active != expectedActive || !pathOk) {
            GD.PushError($"RouteDriveTest self-test plate: stop {stop.Order} ({StopNodeName(stop)}) " +
                         $"active={active} expected={expectedActive} plate='{platePath}' " +
                         $"activePlate='{activePath}' ({label})");
            return 1;
        }

        GD.Print($"RouteDriveTest self-test plate: stop {stop.Order} ({StopNodeName(stop)}) active={active} " +
                 $"plate='{platePath}' [{label}]");
        return 0;
    }

    int CheckStopPassengers(RouteStopDefinition stop, bool expected, string label, bool allowMissing = false) {
        Node3D? node = FindMapStop(stop);
        if (node == null) {
            if (allowMissing) {
                GD.Print($"RouteDriveTest self-test crowd: stop {stop.Order} node {StopNodeName(stop)} " +
                         $"not loaded, skipped ({label})");
                return 0;
            }

            GD.PushError($"RouteDriveTest self-test crowd: stop {stop.Order} node {StopNodeName(stop)} not loaded ({label})");
            return 1;
        }

        return CheckNodePassengers(node, expected, $"{label} stop {stop.Order}");
    }

    int CheckNodePassengers(Node3D node, bool expected, string label) {
        bool present = BusStopSpawner.HasPassengers(node);
        if (present != expected) {
            GD.PushError($"RouteDriveTest self-test crowd: {node.Name} present={present} expected={expected} ({label})");
            return 1;
        }

        GD.Print($"RouteDriveTest self-test crowd: {node.Name} present={present} [{label}]");
        return 0;
    }

    int CheckStopCamera(bool expectedStopCamera, string label) {
        bool stopCameraActive = _stopCamera != null && GodotObject.IsInstanceValid(_stopCamera) && _stopCamera.Current;
        bool drivingActive = _vehicleCamera != null && GodotObject.IsInstanceValid(_vehicleCamera) && _vehicleCamera.Current;
        if (stopCameraActive != expectedStopCamera || stopCameraActive == drivingActive) {
            GD.PushError($"RouteDriveTest self-test camera: stopCamera={stopCameraActive} " +
                         $"drivingCamera={drivingActive} expectedStopCamera={expectedStopCamera} ({label})");
            return 1;
        }

        GD.Print($"RouteDriveTest self-test camera: stopCamera={stopCameraActive} " +
                 $"drivingCamera={drivingActive} [{label}]");
        return 0;
    }

    async Task<Node3D?> WaitForMapStopAsync(RouteStopDefinition stop, int maxFrames) {
        for (int i = 0; i < maxFrames; i++) {
            Node3D? node = FindMapStop(stop);
            if (node != null) {
                return node;
            }

            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }

        return FindMapStop(stop);
    }

    async Task<Node3D?> WaitForMapStopHeldAsync(RouteStopDefinition stop, int maxFrames) {
        // The chunk stream follows the camera, so the bus must be moved to the next stop first;
        // otherwise a stop hundreds of metres away is never loaded and its plate can't be checked.
        for (int i = 0; i < maxFrames; i++) {
            HoldBusAt(stop);
            Node3D? node = FindMapStop(stop);
            if (node != null) {
                return node;
            }

            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }

        return FindMapStop(stop);
    }

    int CheckParkingBrake(bool expected, string label) {
        bool engaged = _vehicle.Aids.ParkingBrakeEngaged;
        if (engaged != expected) {
            GD.PushError($"RouteDriveTest self-test brake: parking brake engaged={engaged} != expected {expected} [{label}]");
            return 1;
        }

        GD.Print($"RouteDriveTest self-test brake: parking brake engaged={engaged} [{label}]");
        return 0;
    }

    int CheckDoorsClosed(string label) {
        if (_vehicle.Doors.State != DoorState.Closed) {
            GD.PushError($"RouteDriveTest self-test doors: state={_vehicle.Doors.State} fraction={_vehicle.Doors.OpenFraction:0.00} [{label}]");
            return 1;
        }

        GD.Print($"RouteDriveTest self-test doors: closed after service [{label}]");
        return 0;
    }

    int CheckMissionSave(string expectedPlayerName) {
        string saveDirectory = MissionResultStore.ResolveSaveDirectory();
        string path = Path.Combine(saveDirectory, _route.MissionId + MissionSaveStore.SaveFileExtension);
        int expectedScore = _controller.Debriefing?.TotalScore ?? _controller.Session.Score.FinalScore;
        if (!File.Exists(path)) {
            GD.PushError($"RouteDriveTest self-test save: file '{path}' missing (expected score {expectedScore})");
            return 1;
        }

        try {
            var store = new MissionSaveStore(saveDirectory);
            HighScoreTable table = store.Load(_route.MissionId);
            int rank = -1;
            for (int i = 0; i < table.Count; i++) {
                if (table[i].Score == expectedScore && table[i].PlayerName == expectedPlayerName) {
                    rank = i;
                    break;
                }
            }

            if (rank < 0) {
                GD.PushError($"RouteDriveTest self-test save: no row with score {expectedScore} / player " +
                             $"'{expectedPlayerName}' in '{path}'");
                return 1;
            }

            GD.Print($"RouteDriveTest self-test save: path='{path}' score={expectedScore} " +
                     $"rank=#{rank + 1} player='{table[rank].PlayerName}' rows={table.Count}");
            return 0;
        } catch (Exception exception) {
            GD.PushError($"RouteDriveTest self-test save: failed to read '{path}': {exception.Message}");
            return 1;
        }
    }

    // ------------------------------------------------------------------------------------------
    // S4 prison checkpoints: drive-through servicing (recon FUN_004e27f0)
    // ------------------------------------------------------------------------------------------

    /// <summary>
    /// The retail prison controller drives through a checkpoint list instead of serving bus stops:
    /// reaching a checkpoint clears it immediately with the same add_score(0x06) call (+100) and no
    /// door/dwell/camera flow. The self-test parks the bus on the checkpoint and expects the session
    /// to advance in the controller's next physics step.
    /// </summary>
    async Task<int> RunPrisonCheckpointAsync(int stop, RouteStopDefinition definition) {
        int failures = 0;

        if (_controller.Session.NextStopIndex < stop && !_controller.Finished) {
            GD.PushError($"RouteDriveTest self-test: prison checkpoint order broken at {stop} " +
                         $"(next={_controller.Session.NextStopIndex})");
            return failures + 1;
        }

        int before = _controller.Session.Score.GetEventCount(ScoreEvent.StopArrivedAlt);

        // Adjacent checkpoints can share their arrival radius, so the controller may already have
        // cleared this checkpoint while the bus stood on the previous one.
        if (_controller.Session.NextStopIndex > stop || _controller.Finished) {
            GD.Print($"RouteDriveTest self-test prison checkpoint: {stop} cleared together with the " +
                     $"previous one (next={_controller.Session.NextStopIndex}, finished={_controller.Finished})");
        } else {
            int frames = 0;
            while (frames < 300 && _controller.Session.NextStopIndex == stop && !_controller.Finished) {
                HoldBusAt(definition);
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                frames++;
            }

            if (!_controller.Finished && _controller.Session.NextStopIndex == stop) {
                GD.PushError($"RouteDriveTest self-test: prison checkpoint {stop} was not cleared " +
                             $"(dist={_controller.DistanceToNextStop:0.0}, phase={_controller.Session.Phase})");
                return failures + 1;
            }

            if (_controller.Session.Phase == RouteSessionPhase.AtStop) {
                GD.PushError($"RouteDriveTest self-test: prison checkpoint {stop} entered AtStop " +
                             "(drive-through expected)");
                failures++;
            }
        }

        int awarded = _controller.Session.Score.GetEventCount(ScoreEvent.StopArrivedAlt) - before;
        if (awarded > 1) {
            GD.PushError($"RouteDriveTest self-test: prison checkpoint {stop} awarded {awarded} " +
                         "checkpoint events, expected at most 1");
            failures++;
        }

        if (_vehicle.Doors.IsOpenOrMoving) {
            GD.PushError($"RouteDriveTest self-test: prison checkpoint {stop} opened the doors");
            failures++;
        }

        GD.Print($"RouteDriveTest self-test prison checkpoint: cleared {stop}/{_route.StopCount - 1} " +
                 $"(awarded={awarded}, next={_controller.Session.NextStopIndex}, finished={_controller.Finished})");
        return failures;
    }

    // ------------------------------------------------------------------------------------------
    // S0 scoring: final-score display (result overlay + game HUD view model)
    // ------------------------------------------------------------------------------------------

    /// <summary>
    /// S0/S2: the result overlay and the game HUD view model must show the observed retail debriefing
    /// total (passengers×50 + punctuality×10 + Σbonus − Σpenalty), never the 0..1 quality score that
    /// used to leak into the panel as 0/1, and never the driving-only running score.
    /// </summary>
    int CheckFinalScoreDisplay() {
        if (_controller == null || _routeHud == null) {
            GD.PushError("RouteDriveTest self-test score display: controller or HUD missing");
            return 1;
        }

        int failures = 0;
        int driving = _controller.FinalScore;
        int expected = _controller.TotalScore;
        if (driving != _controller.Session.Score.FinalScore) {
            GD.PushError($"RouteDriveTest self-test score display: controller.FinalScore={driving} " +
                         $"!= ledger {_controller.Session.Score.FinalScore}");
            failures++;
        }
        if (_controller.Debriefing is not { } debriefing) {
            GD.PushError("RouteDriveTest self-test score display: debriefing missing");
            return failures + 1;
        }

        if (debriefing.FinalScore != driving) {
            GD.PushError($"RouteDriveTest self-test score display: debriefing FinalScore=" +
                         $"{debriefing.FinalScore} != {driving}");
            failures++;
        }
        if (debriefing.PassengersPoints != debriefing.PassengersTransported * RouteSession.PassengerPointsEach) {
            GD.PushError($"RouteDriveTest self-test score display: passengers points " +
                         $"{debriefing.PassengersPoints} != {debriefing.PassengersTransported} × " +
                         $"{RouteSession.PassengerPointsEach}");
            failures++;
        }
        if (debriefing.PunctualityPoints != debriefing.PunctualityScore * RouteSession.PunctualityPointsPerPercent) {
            GD.PushError($"RouteDriveTest self-test score display: punctuality points " +
                         $"{debriefing.PunctualityPoints} != {debriefing.PunctualityScore} × " +
                         $"{RouteSession.PunctualityPointsPerPercent}");
            failures++;
        }
        int expectedTotal = debriefing.PassengersPoints + debriefing.PunctualityPoints + debriefing.FinalScore;
        if (debriefing.TotalScore != expectedTotal || expected != debriefing.TotalScore) {
            GD.PushError($"RouteDriveTest self-test score display: total {debriefing.TotalScore} " +
                         $"(controller {expected}) != {expectedTotal}");
            failures++;
        }

        string resultText = string.Empty;
        if (UiStyle.IsClassic) {
            ClassicResultView? classic = _classicResultOverlay?.View;
            if (classic == null) {
                GD.PushError("RouteDriveTest self-test score display: classic result view missing");
                failures++;
            } else {
                string total = classic.TextFor(ClassicResultView.TotalId) ?? string.Empty;
                resultText = total;
                if (total != expected.ToString(CultureInfo.InvariantCulture)) {
                    GD.PushError($"RouteDriveTest self-test score display: classic result total='{total}' " +
                                 $"!= {expected}");
                    failures++;
                }
            }
        } else {
            ResultView? view = _resultOverlay?.View;
            if (view == null) {
                GD.PushError("RouteDriveTest self-test score display: result overlay view missing");
                failures++;
            } else {
                resultText = view.ScoreText;
                if (view.FinalScore != expected) {
                    GD.PushError($"RouteDriveTest self-test score display: result view FinalScore=" +
                                 $"{view.FinalScore} != {expected}");
                    failures++;
                }
                string expectedDigits = expected.ToString(CultureInfo.InvariantCulture);
                if (!view.ScoreText.Contains(expectedDigits, StringComparison.Ordinal)) {
                    GD.PushError($"RouteDriveTest self-test score display: result ScoreText='{view.ScoreText}' " +
                                 $"does not contain {expectedDigits}");
                    failures++;
                }
            }
        }

        var hudSnapshot = _routeHud.CaptureSnapshot(_controller);
        if (hudSnapshot.FinalScore != expected) {
            GD.PushError($"RouteDriveTest self-test score display: HUD snapshot FinalScore=" +
                         $"{hudSnapshot.FinalScore} != {expected}");
            failures++;
        }

        if (failures == 0) {
            GD.Print($"RouteDriveTest self-test score display: final score {expected} " +
                     $"(passengers {debriefing.PassengersPoints} + punctuality " +
                     $"{debriefing.PunctualityPoints} + driving {debriefing.FinalScore}; " +
                     $"result='{resultText}', hud={hudSnapshot.FinalScore})");
        }
        return failures;
    }

    // ------------------------------------------------------------------------------------------
    // S1 scoring: signalized junction rule events (0x0E / 0x0F)
    // ------------------------------------------------------------------------------------------

    /// <summary>
    /// S1: with AI traffic enabled the scene must arm the signal-rule tracker from the baked lane
    /// graph, and every scored crossing must be one of the two added session event types.
    /// </summary>
    int CheckTrafficRuleWiring() {
        if (_traffic == null || _traffic.IsDormant) {
            GD.Print("RouteDriveTest self-test traffic rules: skipped (AI traffic disabled)");
            return 0;
        }

        if (_trafficRuleTracker == null || _trafficRuleApproachCount <= 0) {
            GD.PushError("RouteDriveTest self-test traffic rules: tracker was never armed from the lane graph");
            return 1;
        }

        GD.Print($"RouteDriveTest self-test traffic rules: approaches={_trafficRuleApproachCount} " +
                 $"crossings={_trafficRuleCrossings}");
        return 0;
    }

    // ------------------------------------------------------------------------------------------
    // Console `route` switch self-test (BUSDRIVER_ROUTE_SELFTEST_SWITCH=<mission>)
    // ------------------------------------------------------------------------------------------

    /// <summary>
    /// Headless end-to-end check of the console route switch: the first scene instance issues
    /// <c>route &lt;target&gt;</c> through the real debug console (autoload command module served by
    /// this scene's <see cref="IRouteConsoleHost"/>), lets the deferred scene reload happen, and the
    /// reloaded instance asserts it really assembled the requested mission and re-registered the
    /// console providers, then quits 0/1.
    ///
    /// <para>The reload frees this node, so the timeout watchdog holds the <see cref="SceneTree"/>
    /// reference captured before issuing the command (a scene change does not free the tree). Every
    /// stage runs inside a try/catch: fire-and-forget tasks that throw would otherwise leave the
    /// headless process alive with no failure signal.</para>
    /// </summary>
    async Task RunRouteSwitchSelfTestAsync(string target) {
        SceneTree tree = GetTree();

        if (_switchSelfTestReloads > 0) {
            int failures;
            try {
                failures = CheckReloadedRouteSwitchStage(target);
            } catch (Exception e) {
                GD.PushError($"RouteDriveTest switch selftest FAIL: reloaded-stage check threw: {e}");
                tree.Quit(1);
                return;
            }

            for (int i = 0; i < 5; i++) {
                await ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            }

            if (failures == 0) {
                GD.Print("RouteDriveTest switch selftest PASS");
                tree.Quit(0);
            } else {
                GD.PushError($"RouteDriveTest switch selftest FAIL ({failures})");
                tree.Quit(1);
            }
            return;
        }

        if (string.Equals(_route.MissionId, target, StringComparison.OrdinalIgnoreCase)) {
            GD.PushError($"RouteDriveTest switch self-test: target '{target}' equals the starting mission; " +
                         "choose another line");
            tree.Quit(1);
            return;
        }

        try {
            for (int i = 0; i < 30; i++) {
                await ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            }

            int code = DebugConsole.Instance?.Execute($"route {target}") ?? -3;
            // The command handler appends exactly one line (the switch message); reading the newest line
            // is robust against the 256-entry log ring wrapping, unlike a count/Skip diff.
            string? newestLine = DebugConsole.Instance?.Session?.Log.Newest?.Text;
            bool logged = newestLine != null &&
                          newestLine.Contains(target, StringComparison.OrdinalIgnoreCase);

            GD.Print($"RouteDriveTest switch self-test: `route {target}` -> code={code} logged={logged} " +
                     $"(active='{CurrentRoute}', line='{newestLine}')");
            if (code != -2 || !logged) {
                GD.PushError("RouteDriveTest switch selftest FAIL: console `route` did not accept the switch");
                tree.Quit(1);
                return;
            }

            // The reload is deferred to the end of the frame. This node is freed by it; the captured tree
            // stays valid, so reaching the timeout means the switch silently did nothing. The budget is
            // above the spawn-area preload budget (1800 frames) so a slow reloaded scene is not mistaken
            // for a failed switch.
            for (int i = 0; i < 3600; i++) {
                await ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            }
        } catch (Exception e) {
            GD.PushError($"RouteDriveTest switch selftest FAIL: issuing the console `route` threw: {e}");
            tree.Quit(1);
            return;
        }

        GD.PushError("RouteDriveTest switch selftest FAIL: scene was not reloaded after `route <mission>`");
        tree.Quit(1);
    }

    /// <summary>
    /// Assertions of the reloaded scene instance (stage 2 of the switch self-test): the requested
    /// mission was assembled, this scene re-registered as the route console host, and the command
    /// surface behaves (list contains the mission, unknown ids and the active id are rejected as no-ops).
    /// </summary>
    int CheckReloadedRouteSwitchStage(string target) {
        int failures = 0;
        GD.Print($"RouteDriveTest switch self-test: reloaded with mission '{_route.MissionId}' " +
                 $"(stops={_route.StopCount}, map='{_route.MapPath}', vehicle='{_route.VehicleSiiPath}')");

        if (!string.Equals(_route.MissionId, target, StringComparison.OrdinalIgnoreCase)) {
            GD.PushError($"RouteDriveTest switch self-test: mission '{_route.MissionId}' != requested '{target}'");
            failures++;
        }
        if (!ReferenceEquals(DebugConsole.Instance?.RouteHost, this)) {
            GD.PushError("RouteDriveTest switch self-test: reloaded scene is not the active route console host");
            failures++;
        }
        if (!string.Equals(CurrentRoute, target, StringComparison.OrdinalIgnoreCase)) {
            GD.PushError($"RouteDriveTest switch self-test: CurrentRoute '{CurrentRoute}' != '{target}'");
            failures++;
        }

        IReadOnlyList<string> missions = ListRoutes();
        if (!missions.Any(id => string.Equals(id, target, StringComparison.OrdinalIgnoreCase))) {
            GD.PushError($"RouteDriveTest switch self-test: '{target}' missing from route list " +
                         $"({missions.Count} mission(s))");
            failures++;
        }

        // Unknown mission ids must be rejected without touching the running route.
        if (LoadRoute("no_such_mission_for_switch_test", out string unknownMessage)) {
            GD.PushError("RouteDriveTest switch self-test: unknown mission id was accepted");
            failures++;
        } else if (!unknownMessage.Contains("cannot load", StringComparison.OrdinalIgnoreCase)) {
            GD.PushError($"RouteDriveTest switch self-test: unexpected unknown-id message: {unknownMessage}");
            failures++;
        }
        if (!string.Equals(CurrentRoute, target, StringComparison.OrdinalIgnoreCase)) {
            GD.PushError($"RouteDriveTest switch self-test: rejected switch changed the active route " +
                         $"('{CurrentRoute}')");
            failures++;
        }

        // Re-requesting the active route is a no-op (no reload).
        if (!LoadRoute(target, out string sameMessage) ||
            !sameMessage.Contains("already", StringComparison.OrdinalIgnoreCase)) {
            GD.PushError($"RouteDriveTest switch self-test: re-loading the active route: {sameMessage}");
            failures++;
        }

        return failures;
    }

    async Task RunSelfTestAsync(int timeScale) {
        _controller.DebugTimeScale = timeScale;
        GD.Print($"RouteDriveTest self-test: scale={timeScale}x, expected stops={_route.StopCount}");

        // Keep the result-save assertion deterministic: write this run's save into the git-ignored
        // save/selftest subdirectory and drop a stale file from an earlier run.
        string saveDirectory = Path.Combine(ProjectSettings.GlobalizePath("res://"), "save", "selftest");
        Directory.CreateDirectory(saveDirectory);
        System.Environment.SetEnvironmentVariable(MissionResultStore.SaveDirectoryEnv, saveDirectory);
        string staleSave = Path.Combine(saveDirectory, _route.MissionId + MissionSaveStore.SaveFileExtension);
        if (File.Exists(staleSave)) {
            File.Delete(staleSave);
        }
        GD.Print($"RouteDriveTest self-test: save dir='{saveDirectory}'");

        for (int i = 0; i < 30; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }

        int failures = 0;
        failures += CheckSpawnPose();
        failures += CheckNoDuplicateStopVisuals();
        failures += CheckQuestPoints();
        failures += CheckMissionModels();
        failures += await CheckSpawnStabilityAsync();
        failures += await CheckTrafficAsync();

        if (_route.ControllerKind == MissionControllerKind.Prison) {
            // Prison missions are checkpoint drive-throughs (recon FUN_004e27f0), not bus-stop
            // services; the marker/crowd highlight assertions below stay covered by schoolbus2.
            GD.Print("RouteDriveTest self-test: prison route uses checkpoint drive-through, stop marker checks skipped");
        } else {
            Node3D? initialTarget = await WaitForMapStopAsync(_route.Stops[1], 300);
            if (initialTarget == null) {
                GD.PushError($"RouteDriveTest self-test: initial target stop node {StopNodeName(_route.Stops[1])} not loaded");
                failures++;
            } else {
                failures += CheckStopPlate(_route.Stops[1], true, "initial target");
                failures += CheckStopPlate(_route.Stops[0], false, "start stop", allowMissing: true);
                // Every other loaded route stop is dormant: NOPLATE defs must not fall back to the
                // orange target plate just because the map chunk spawned them.
                for (int index = 0; index < _route.StopCount; index++) {
                    if (index != 1) {
                        failures += CheckStopPlate(_route.Stops[index], false,
                            $"initial non-target stop {index}", allowMissing: true);
                    }
                }
                failures += CheckStopLook(_route.Stops[1], true, "initial target look");
                failures += CheckStopLook(_route.Stops[0], true, "start stop look", allowMissing: true);
                // Route crowds are load-time data: stop #1 defines passengers[1]=crowd.pmd and must have
                // the crowd inside the shelter; the route start marker defines no passenger model.
                // Sparse controllers (e.g. prison missions) may define a passenger model for a stop
                // without any boarding passengers; the crowd follows the model path, not the count.
                bool initialCrowd = !string.IsNullOrWhiteSpace(_route.Stops[1].PassengerModelPath);
                failures += CheckStopPassengers(_route.Stops[1], initialCrowd, "initial target crowd");
                failures += CheckStopPassengers(_route.Stops[0], false, "start stop crowd", allowMissing: true);
                Node3D? otherStop = FindNonRouteStopNode();
                if (otherStop == null) {
                    GD.Print("RouteDriveTest self-test look: no non-route stop loaded, gray check skipped");
                } else {
                    failures += CheckNodeStopLook(otherStop, false, "non-route stop stays gray");
                    failures += CheckNodePassengers(otherStop, false, "non-route stop has no route crowd");
                }
            }
        }

        // P3: drive briefly so the electrified energy ledger and odometer see real travel before the
        // teleport-based stop loop (which must not add distance).
        failures += await DriveEnergyEvidenceAsync();

        for (int stop = 1; stop < _route.StopCount; stop++) {
            if (_controller.Session.NextStopIndex != stop) {
                GD.PushError($"RouteDriveTest self-test: expected next stop {stop}, got {_controller.Session.NextStopIndex}");
                failures++;
                break;
            }

            RouteStopDefinition definition = _route.Stops[stop];

            // S4: prison missions are checkpoint drive-throughs, not bus-stop services: no docking,
            // doors, dwell, camera or stop-marker highlight checks.
            if (_route.ControllerKind == MissionControllerKind.Prison) {
                failures += await RunPrisonCheckpointAsync(stop, definition);
                continue;
            }

            if (stop == _route.StopCount - 1) {
                // P3: pick a nearby depot target for the self-test so the end-of-route charge completes
                // quickly (normal play uses the 0.90 default or BUSDRIVER_ROUTE_CHARGE_TARGET).
                float target = Mathf.Clamp(_controller.EnergyEndSoc + 0.002f, 0.05f, 1f);
                System.Environment.SetEnvironmentVariable(RouteDriveController.DepotTargetSocEnv,
                    target.ToString("R", CultureInfo.InvariantCulture));
                GD.Print($"RouteDriveTest self-test depot: target SOC {target:F4} " +
                         $"(current {_controller.EnergyEndSoc:F4})");
            }
            if (stop == 1) {
                // Teleport safety: HoldBusAt moves the bus with zero velocity; the adapter odometer must
                // not count the jump as travel.
                float distanceBeforeTeleport = _controller.EnergyDistanceKm;
                for (int i = 0; i < 5; i++) {
                    HoldBusAt(definition);
                    await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                }
                float teleportDelta = _controller.EnergyDistanceKm - distanceBeforeTeleport;
                GD.Print($"RouteDriveTest self-test energy: teleport distance delta={teleportDelta:0.000000} km");
                if (teleportDelta > 0.01f) {
                    GD.PushError($"RouteDriveTest self-test energy: teleport added {teleportDelta:0.000000} km");
                    failures++;
                }
            }
            Node3D? targetNode = await WaitForMapStopHeldAsync(definition, 300);
            if (targetNode == null) {
                GD.PushError($"RouteDriveTest self-test: target stop {stop} node " +
                             $"{StopNodeName(definition)} not loaded");
                failures++;
                break;
            }

            failures += CheckStopPlate(definition, true, $"target stop {stop}");
            failures += CheckStopPlate(_route.Stops[stop - 1], false, $"served stop {stop - 1}", allowMissing: true);
            failures += CheckStopLook(definition, true, $"target stop {stop} look");
            failures += CheckStopLook(_route.Stops[stop - 1], true, $"served stop {stop - 1} look", allowMissing: true);

            int frames = 0;

            // Park exactly at the stop facing the approach direction. The controller must report
            // docking-ready from distance/angle/standstill alone; it must NOT serve the stop yet.
            while (frames < 300 && !_controller.DockingReady) {
                HoldBusAt(definition);
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                frames++;
            }

            if (!_controller.DockingReady) {
                GD.PushError($"RouteDriveTest self-test: stop {stop} never became docking-ready " +
                             $"(dist={_controller.DistanceToNextStop:0.0}, angle={_controller.StopAngleDegrees:0.0}°, " +
                             $"speed={Mathf.Abs(_vehicle.ForwardSpeed):0.00}, hold={_controller.StopHoldSeconds:0.0}, " +
                             $"phase={_controller.Session.Phase})");
                failures++;
                break;
            }

            // Doors are still closed: the session must stay on the same stop (opening the doors is
            // the player action that confirms the stop in the original).
            for (int i = 0; i < 10; i++) {
                HoldBusAt(definition);
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            }

            if (_controller.Session.NextStopIndex != stop) {
                GD.PushError($"RouteDriveTest self-test: stop {stop} advanced without opening the doors");
                failures++;
                break;
            }

            _vehicle.Doors.Snap(true);

            // Opening the doors serves the stop: the session switches to AtStop, the route scene
            // enters the mission-defined stop camera and keeps the crowd until the dwell ends.
            frames = 0;
            while (frames < 60 && _controller.Session.Phase != RouteSessionPhase.AtStop) {
                HoldBusAt(definition);
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                frames++;
            }

            if (_controller.Session.Phase != RouteSessionPhase.AtStop) {
                GD.PushError($"RouteDriveTest self-test: stop {stop} never entered AtStop after opening the doors " +
                             $"(phase={_controller.Session.Phase})");
                failures++;
                break;
            }

            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            bool expectsCrowd = !string.IsNullOrWhiteSpace(definition.PassengerModelPath);
            failures += CheckStopCamera(true, $"serving stop {stop}");
            failures += CheckStopPassengers(definition, expectsCrowd, $"serving stop {stop} crowd");

            // 6-second arrival presentation (observed ctrl+0x90 = 6.0 at arrival): the stop camera and
            // the walking crowd/alighter duplicate must be active on the arrival frame.
            if (!_controller.Session.ArrivalPresentationActive) {
                GD.PushError($"RouteDriveTest self-test: stop {stop} arrival presentation is not active " +
                             $"(remaining={_controller.Session.ArrivalPresentationRemainingSeconds:0.00} s)");
                failures++;
            }
            if (expectsCrowd && (_presentationCrowd == null ||
                                 !GodotObject.IsInstanceValid(_presentationCrowd))) {
                GD.PushError($"RouteDriveTest self-test: stop {stop} presentation crowd is not attached");
                failures++;
            }

            // Per-stop sun_idx/sky_idx (observed arrival handler): the applied presets must match the
            // stop's entries after the arrival frame.
            if (ApplyMissionEnvironment && _route.Suns.Length > 0 && _route.Skies.Length > 0) {
                int expectedSun = _route.SunIndexForStop(stop);
                int expectedSky = _route.SkyIndexForStop(stop);
                if (_appliedSunIndex != expectedSun || _appliedSkyIndex != expectedSky) {
                    GD.PushError($"RouteDriveTest self-test: stop {stop} environment " +
                                 $"sun={_appliedSunIndex}/sky={_appliedSkyIndex} != " +
                                 $"route sun={expectedSun}/sky={expectedSky}");
                    failures++;
                }
            }
            // The handbrake must stay applied for the whole stop service (stop camera / boarding /
            // door closing), including when the player only held the handbrake key to open the doors.
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            failures += CheckParkingBrake(true, $"serving stop {stop}");

            bool sawDoorClosing = false;
            frames = 0;
            while (frames < 300 && _controller.Session.NextStopIndex == stop && !_controller.Finished) {
                HoldBusAt(definition);
                if (_vehicle.Doors.State == DoorState.Closing) {
                    sawDoorClosing = true;
                }
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                frames++;
            }

            if (!sawDoorClosing) {
                GD.PushError($"RouteDriveTest self-test: stop {stop} left AtStop without playing the door-closing animation");
                failures++;
            }

            // The last served stop ends the mission without advancing NextStopIndex, so the
            // self-test must also treat a finished session as "arrived".
            bool arrived = _controller.Session.NextStopIndex > stop || _controller.Finished;
            if (!arrived) {
                GD.PushError($"RouteDriveTest self-test: stop {stop} was not served within {frames} frames after " +
                             $"opening the doors (phase={_controller.Session.Phase}, " +
                             $"distance={_controller.DistanceToNextStop:0.0}, dockingReady={_controller.DockingReady})");
                failures++;
                break;
            }

            for (int i = 0; i < 5; i++) {
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            }

            // The service brake is released when the bus departs; the spring brake takes a moment to
            // vent, so wait for the physical release before asserting. The end-of-route terminus keeps
            // it engaged so the finished bus stays parked.
            if (!_controller.Finished) {
                for (int i = 0; i < 240 && _vehicle.Aids.ParkingBrakeEngaged; i++) {
                    await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                }
            }

            failures += CheckParkingBrake(_controller.Finished, $"departed stop {stop}");
            failures += CheckDoorsClosed($"departed stop {stop}");

            failures += CheckStopCamera(false, $"departed stop {stop}");
            failures += CheckStopPassengers(definition, false, $"departed stop {stop} crowd removed", allowMissing: true);
        }

        if (!_controller.Finished) {
            GD.PushError($"RouteDriveTest self-test: mission not finished (phase={_controller.Session.Phase})");
            failures++;
        }

        // The last CompleteStop() switches the session to Finished, but the controller builds the
        // debriefing summary in its next physics step, so let a few frames pass before reading it.
        for (int i = 0; i < 60 && _controller.Debriefing == null; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }

        for (int i = 0; i < 5; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }

        failures += CheckStopPlate(_route.Stops[^1], false, "mission finished clears highlight");

        RouteDebriefing? debriefing = _controller.Debriefing;
        if (debriefing == null) {
            GD.PushError("RouteDriveTest self-test: no debriefing produced");
            failures++;
        } else {
            GD.Print("RouteDriveTest self-test debriefing:");
            foreach (string line in debriefing.Lines) {
                GD.Print($"  {line}");
            }

            int expectedArrivals = _route.StopCount - 1;
            if (debriefing.ArrivedStops != expectedArrivals) {
                GD.PushError($"RouteDriveTest self-test: arrived stops {debriefing.ArrivedStops} != {expectedArrivals}");
                failures++;
            }

            // S4: every prison checkpoint is a drive-through checkpoint (0x06/+100) and the result
            // panel drops the passengers row, so the driving bonus is the whole checkpoint total.
            if (_route.ControllerKind != MissionControllerKind.Prison) {
                // The self-test serves every stop, so neither the 0x01 skip trigger nor the capacity
                // left-behind counter may fire on the happy path.
                if (debriefing.SkippedStopCount != 0 || debriefing.SkippedStopPoints != 0) {
                    GD.PushError($"RouteDriveTest self-test 0x01: skipped stops " +
                                 $"{debriefing.SkippedStopCount}/{debriefing.SkippedStopPoints} on a fully served route");
                    failures++;
                }
                if (debriefing.LeftBehindPassengers != 0 || debriefing.LeftBehindPoints != 0) {
                    GD.PushError($"RouteDriveTest self-test 0x01: left-behind " +
                                 $"{debriefing.LeftBehindPassengers}/{debriefing.LeftBehindPoints} on a fully served route");
                    failures++;
                }
            }
            if (_route.ControllerKind == MissionControllerKind.Prison) {
                int expectedCheckpoints = _route.StopCount - 1;
                int checkpointEvents = _controller.Session.Score.GetEventCount(ScoreEvent.StopArrivedAlt);
                if (checkpointEvents != expectedCheckpoints) {
                    GD.PushError($"RouteDriveTest self-test prison checkpoints: {checkpointEvents} " +
                                 $"checkpoint events != {expectedCheckpoints}");
                    failures++;
                }
                if (debriefing.DrivingBonusPoints != expectedCheckpoints * 100) {
                    GD.PushError($"RouteDriveTest self-test prison checkpoints: driving bonus " +
                                 $"{debriefing.DrivingBonusPoints} != {expectedCheckpoints * 100}");
                    failures++;
                }
                if (debriefing.Lines.Length < 4) {
                    GD.PushError($"RouteDriveTest self-test prison checkpoints: only " +
                                 $"{debriefing.Lines.Length} debriefing lines");
                    failures++;
                }
                if (debriefing.Lines.Any(line =>
                        line.StartsWith("passengers", StringComparison.Ordinal))) {
                    GD.PushError("RouteDriveTest self-test prison checkpoints: passengers row present");
                    failures++;
                }
                GD.Print($"RouteDriveTest self-test prison checkpoints: {checkpointEvents} cleared, " +
                         $"driving bonus={debriefing.DrivingBonusPoints}");

                // S4: the prison tick advances a quest marker (FUN_004e3730) and 0x0A measures the
                // player against it; assert the marker was seeded from the MBD quest points.
                RouteSession prisonSession = _controller.Session;
                if (!prisonSession.PrisonQuestMarkerInitialized) {
                    GD.PushError("RouteDriveTest self-test prison quest marker: never initialised");
                    failures++;
                } else {
                    Vec3 marker = prisonSession.PrisonQuestMarkerPosition;
                    if (!float.IsFinite(marker.x) || !float.IsFinite(marker.y) ||
                        !float.IsFinite(marker.z)) {
                        GD.PushError("RouteDriveTest self-test prison quest marker: non-finite position");
                        failures++;
                    }
                    GD.Print($"RouteDriveTest self-test prison quest marker: " +
                             $"segment={prisonSession.PrisonQuestSegmentIndex}/{_route.QuestPointCount - 1} " +
                             $"progress={prisonSession.PrisonQuestSegmentProgress:0.000} " +
                             $"speed={prisonSession.PrisonQuestMarkerSpeed:0.0} " +
                             $"pos=({marker.x:0.0},{marker.y:0.0},{marker.z:0.0})");

                    MeshInstance3D? markerVisual = _controller.QuestMarkerVisual;
                    if (markerVisual == null || !markerVisual.Visible) {
                        GD.PushError("RouteDriveTest self-test prison quest marker: beacon missing");
                        failures++;
                    } else {
                        Vector3 expectedMarker = RouteDriveController.ToGodot(marker);
                        if (markerVisual.GlobalPosition.DistanceTo(expectedMarker) > 0.05f) {
                            GD.PushError("RouteDriveTest self-test prison quest marker: beacon drifted " +
                                         $"from ({expectedMarker.X:0.0},{expectedMarker.Y:0.0},{expectedMarker.Z:0.0})");
                            failures++;
                        }
                        GD.Print($"RouteDriveTest self-test prison quest marker beacon: " +
                                 $"visible at ({markerVisual.GlobalPosition.X:0.0}," +
                                 $"{markerVisual.GlobalPosition.Y:0.0},{markerVisual.GlobalPosition.Z:0.0})");
                    }
                }
            }

            // P3 energy summary: the mission must report the electrified ledger and the tracked window.
            // Prison routes have no depot/energy semantics, so their end-to-end run checks scoring only.
            bool energyEvidence = _route.ControllerKind != MissionControllerKind.Prison;
            if (energyEvidence) {
                if (!debriefing.Electrified) {
                    GD.PushError("RouteDriveTest self-test energy: debriefing is not flagged electrified");
                    failures++;
                }
                if (debriefing.EnergyDistanceKm <= 0.01f) {
                    GD.PushError($"RouteDriveTest self-test energy: debriefing distance " +
                                 $"{debriefing.EnergyDistanceKm:0.000} km too small");
                    failures++;
                }
                if (debriefing.EnergyConsumedKwh <= 0f) {
                    GD.PushError($"RouteDriveTest self-test energy: debriefing consumed " +
                                 $"{debriefing.EnergyConsumedKwh:0.000000} kWh");
                    failures++;
                }
                GD.Print($"RouteDriveTest self-test energy debriefing: consumed={debriefing.EnergyConsumedKwh:0.000} kWh " +
                         $"regen={debriefing.EnergyRegenKwh:0.000} charged={debriefing.EnergyChargedKwh:0.000} " +
                         $"distance={debriefing.EnergyDistanceKm:0.000} km " +
                         $"soc={debriefing.EnergyStartSoc:F4}->{debriefing.EnergyEndSoc:F4}");
            }

            // P3: end-of-route depot charge, then read the energy sidecar back and restore it.
            if (energyEvidence) {
                failures += await WaitForDepotChargingAsync();
                failures += CheckEnergySessionRoundTrip();
            } else {
                GD.Print("RouteDriveTest self-test energy: depot charge and sidecar round-trip skipped (prison controller)");
            }
        }

        // The original game asks for the player name on the result screen; the file must not be
        // written before the player confirms. The self-test types a deterministic name.
        const string selfTestPlayerName = "selftest driver";
        string expectedSavePath = Path.Combine(MissionResultStore.ResolveSaveDirectory(),
            _route.MissionId + MissionSaveStore.SaveFileExtension);
        if (!_controller.AwaitingPlayerName) {
            GD.PushError("RouteDriveTest self-test save: expected the player-name prompt after finishing");
            failures++;
        }

        if (File.Exists(expectedSavePath)) {
            GD.PushError($"RouteDriveTest self-test save: '{expectedSavePath}' was written before the name was submitted");
            failures++;
        }

        if (_controller.AwaitingPlayerName) {
            bool submitted = _controller.SubmitPlayerName("  " + selfTestPlayerName + "  ");
            GD.Print($"RouteDriveTest self-test save: submit player name -> {submitted}");
            if (!submitted) {
                failures++;
            }
        }

        for (int i = 0; i < 3; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }

        failures += CheckMissionSave(selfTestPlayerName);
        failures += CheckFinalScoreDisplay();
        failures += CheckTrafficRuleWiring();

        // Opt-in ETS2 console stage (BUSDRIVER_ROUTE_SELFTEST_ETS2=1): switch the finished mission to a
        // Coaches DLC body through the `vehicle` command and back. Runs last so the swap cannot perturb
        // the mission/energy/score assertions above.
        if (System.Environment.GetEnvironmentVariable("BUSDRIVER_ROUTE_SELFTEST_ETS2") == "1") {
            failures += await CheckEts2CoachConsoleSwitchAsync();
        }

        if (failures == 0) {
            GD.Print("RouteDriveTest PASS");
            GetTree().Quit(0);
        } else {
            GD.PushError($"RouteDriveTest FAIL ({failures})");
            GetTree().Quit(1);
        }
    }

    /// <summary>
    /// Opt-in stage (<c>BUSDRIVER_ROUTE_SELFTEST_ETS2=1</c>): the console <c>vehicle</c> command must list
    /// the mounted ETS2 coach bodies, switch the running mission to one at its current pose, keep the
    /// route session and the traffic alive, and switch back to the mission unit. Skips (no failure) when
    /// ETS2 or the Coaches DLC are not mounted, so the default headless baseline stays unchanged.
    /// </summary>
    async Task<int> CheckEts2CoachConsoleSwitchAsync() {
        IReadOnlyList<string> coaches = Ets2CoachCatalog.List(GamePaths.Vfs);
        if (coaches.Count == 0) {
            GD.Print("RouteDriveTest self-test ETS2: no def/vehicle/bus_desktop/*.sii mounted, " +
                     "console coach switch skipped");
            return 0;
        }

        ConsoleSession? session = DebugConsole.Instance?.Session;
        if (session == null) {
            GD.PushError("RouteDriveTest self-test ETS2: debug console is not available");
            return 1;
        }

        string missionVehicle = _vehicleSiiPath;
        RouteSession? routeSession = _controller.Session;
        int failures = 0;
        // Every mounted coach: mission unit -> coach (placement/bounce/ground/list) -> mission unit.
        foreach (string coachEntry in coaches) {
            failures += await SwitchToCoachAndBackAsync(coachEntry, session, missionVehicle, routeSession);
        }
        return failures;
    }

    /// <summary>
    /// One mission-unit -> coach -> mission-unit round trip. Asserts the console command works, the route
    /// session survives, the replacement is placed on the ground at its own rest height (no buried wheels
    /// and no suspension launch), all wheels ground, and `vehicle list` marks the coach as active.
    /// </summary>
    async Task<int> SwitchToCoachAndBackAsync(string coachEntry, ConsoleSession session,
        string missionVehicle, RouteSession? routeSession) {
        int failures = 0;
        string coachStem = Ets2CoachCatalog.EntryStem(coachEntry);
        VehicleController before = _vehicle;
        Vector3 beforePosition = _vehicle.GlobalPosition;

        int code = DebugConsole.Instance!.Execute($"vehicle {coachEntry}");
        string? line = session.Log.Newest?.Text;
        GD.Print($"RouteDriveTest self-test ETS2: `vehicle {coachEntry}` -> code={code} line='{line}'");
        if (code != -2) {
            GD.PushError($"RouteDriveTest self-test ETS2: console switch returned {code} (expected -2)");
            failures++;
        }
        if (ReferenceEquals(_vehicle, before) || _vehicle == null || !GodotObject.IsInstanceValid(_vehicle)) {
            GD.PushError("RouteDriveTest self-test ETS2: console switch did not replace the vehicle");
            return failures + 1;
        }
        if (!string.Equals(_vehicleSiiPath, coachEntry, StringComparison.OrdinalIgnoreCase)) {
            GD.PushError($"RouteDriveTest self-test ETS2: active path '{_vehicleSiiPath}' != '{coachEntry}'");
            failures++;
        }
        if (!ReferenceEquals(_controller.Session, routeSession)) {
            GD.PushError("RouteDriveTest self-test ETS2: the switch recreated the route session");
            failures++;
        }

        int wheels = _vehicle.GetWheels().Count;
        int meshes = CountMeshInstances(_vehicle);
        // Placement regression: the replacement must sit at its own rest height and must not be launched by
        // bottomed suspension. The old console switch copied the XMQ6127 origin Y (0.245 m above the road)
        // onto the coach (rest origin 1.0 m), burying the tyres and bouncing the body ~5 m.
        float groundHere = ResolveGroundY(beforePosition);
        float expectedRel = VehicleSpawnHelper.ComputeRestBodyY(_vehicle, groundHere) - groundHere;
        float initialRel = _vehicle.GlobalPosition.Y - groundHere;
        float maxRel = initialRel;
        for (int i = 0; i < 120; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            maxRel = Mathf.Max(maxRel, _vehicle.GlobalPosition.Y - groundHere);
        }
        float settledRel = _vehicle.GlobalPosition.Y - groundHere;
        for (int i = 0; i < 120 && _vehicle.GroundedWheelCount < wheels; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }
        GD.Print($"RouteDriveTest self-test ETS2: {coachStem} placement oldRel={beforePosition.Y - groundHere:F3} " +
                 $"newRel={initialRel:F3} expectedRel={expectedRel:F3} maxRel={maxRel:F3} " +
                 $"settledRel={settledRel:F3} wheels={wheels} grounded={_vehicle.GroundedWheelCount} " +
                 $"meshes={meshes}");
        if (wheels < 4) {
            GD.PushError($"RouteDriveTest self-test ETS2: coach '{coachStem}' has {wheels} wheels");
            failures++;
        }
        if (meshes < 100) {
            GD.PushError($"RouteDriveTest self-test ETS2: coach body has {meshes} mesh instances");
            failures++;
        }
        if (Mathf.Abs(initialRel - expectedRel) > 0.05f) {
            GD.PushError($"RouteDriveTest self-test ETS2: replacement placed {initialRel:F3} m above ground, " +
                         $"expected its own rest height {expectedRel:F3} m");
            failures++;
        }
        if (maxRel - Mathf.Max(initialRel, settledRel) > 0.15f) {
            GD.PushError($"RouteDriveTest self-test ETS2: replacement bounced to {maxRel:F3} m " +
                         $"(settled {settledRel:F3} m, rest {expectedRel:F3} m)");
            failures++;
        }
        if (_vehicle.GroundedWheelCount < wheels) {
            GD.PushError($"RouteDriveTest self-test ETS2: only {_vehicle.GroundedWheelCount}/{wheels} " +
                         "coach wheels grounded");
            failures++;
        }

        // `vehicle list` must offer the coach and mark it as the active entry (both families in one list).
        DebugConsole.Instance.Execute("vehicle list");
        bool listed = session.Log.Snapshot().Any(l =>
            l.Text.Contains(coachStem, StringComparison.OrdinalIgnoreCase));
        bool starred = session.Log.Snapshot().Any(l =>
            l.Text.StartsWith("* ", StringComparison.Ordinal) &&
            l.Text.Contains(coachStem, StringComparison.OrdinalIgnoreCase));
        if (!listed || !starred) {
            GD.PushError($"RouteDriveTest self-test ETS2: `vehicle list` did not list/mark '{coachStem}' " +
                         $"(listed={listed}, starred={starred})");
            failures++;
        }

        // Switch back to the mission unit: the same command, the Bus Driver SII family.
        string backArgument = VehicleSiiLibrary.Stem(missionVehicle);
        int backCode = DebugConsole.Instance.Execute($"vehicle {backArgument}");
        string? backLine = session.Log.Newest?.Text;
        GD.Print($"RouteDriveTest self-test ETS2: `vehicle {backArgument}` -> code={backCode} " +
                 $"line='{backLine}'");
        if (backCode != -2 ||
            !string.Equals(_vehicleSiiPath, missionVehicle, StringComparison.OrdinalIgnoreCase)) {
            GD.PushError($"RouteDriveTest self-test ETS2: switch back to '{backArgument}' failed " +
                         $"(code={backCode}, path='{_vehicleSiiPath}')");
            failures++;
            return failures;
        }

        int backWheels = _vehicle.GetWheels().Count;
        float backGround = ResolveGroundY(_vehicle.GlobalPosition);
        float backExpected = VehicleSpawnHelper.ComputeRestBodyY(_vehicle, backGround) - backGround;
        float backRel = _vehicle.GlobalPosition.Y - backGround;
        for (int i = 0; i < 120 && _vehicle.GroundedWheelCount < backWheels; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }
        GD.Print($"RouteDriveTest self-test ETS2: back on '{_vehicleSiiPath}' " +
                 $"wheels={backWheels} grounded={_vehicle.GroundedWheelCount} " +
                 $"rel={backRel:F3} expectedRel={backExpected:F3}");
        if (backWheels < 4) {
            GD.PushError($"RouteDriveTest self-test ETS2: mission unit has {backWheels} wheels after switching back");
            failures++;
        }
        if (Mathf.Abs(backRel - backExpected) > 0.05f) {
            GD.PushError($"RouteDriveTest self-test ETS2: mission unit placed {backRel:F3} m above ground, " +
                         $"expected its own rest height {backExpected:F3} m");
            failures++;
        }
        if (_vehicle.GroundedWheelCount < backWheels) {
            GD.PushError($"RouteDriveTest self-test ETS2: mission unit only " +
                         $"{_vehicle.GroundedWheelCount}/{backWheels} wheels grounded after switching back");
            failures++;
        }

        return failures;
    }

    static int CountMeshInstances(Node node) {
        int count = node is MeshInstance3D ? 1 : 0;
        foreach (Node child in node.GetChildren()) {
            count += CountMeshInstances(child);
        }
        return count;
    }

    // ------------------------------------------------------------------------------------------
    // P3 energy / depot / session self-test helpers
    // ------------------------------------------------------------------------------------------

    /// <summary>
    /// Short scripted drive so the energy ledger and the adapter odometer track real driving (the rest
    /// of the self-test teleports between stops, which must not count as travel).
    /// </summary>
    async Task<int> DriveEnergyEvidenceAsync() {
        int failures = 0;
        if (_route.ControllerKind == MissionControllerKind.Prison) {
            // Prison routes score stops and events only: the original controller has no depot charge
            // cycle, and the jail1 spawn sits against map geometry (observed a mesh contact ~0.27 m
            // ahead of the derived stop-0 spawn), so a scripted drive from the spawn is not evidence
            // about the scoring pipeline. The prison end-to-end run asserts stops/events/debriefing.
            GD.Print("RouteDriveTest self-test energy: skipped (prison controller has no depot energy evidence)");
            return 0;
        }
        if (!_controller.Electrified) {
            GD.PushError("RouteDriveTest self-test energy: vehicle has no electrified adapter");
            return 1;
        }

        float startSoc = _controller.EnergyEndSoc;
        float startConsumed = _controller.EnergyConsumedKwh;
        float startDistance = _controller.EnergyDistanceKm;

        // Drive with the D selector selected (the mission vehicle reads no player input in self-test,
        // so the scripted state must include the direction selection) and wait for HV READY first.
        _vehicle.Selector = DriveSelector.Drive;
        int readyFrames = 0;
        while (readyFrames < 300 && _vehicle.ElectrifiedHvState is not HighVoltageState.Ready) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            readyFrames++;
        }
        _vehicle.Input.Throttle = 0.6f;
        int frames = 0;
        while (frames < 300 && _controller.EnergyDistanceKm < startDistance + 0.01f) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            frames++;
        }
        _vehicle.Input.Throttle = 0f;
        _vehicle.Input.Brake = 1f;

        int brakeFrames = 0;
        while (brakeFrames < 300 && Mathf.Abs(_vehicle.ForwardSpeed) > 0.1f) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            brakeFrames++;
        }
        _vehicle.Input.Brake = 0f;
        for (int i = 0; i < 5; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }

        float endSoc = _controller.EnergyEndSoc;
        float consumed = _controller.EnergyConsumedKwh - startConsumed;
        float distance = _controller.EnergyDistanceKm - startDistance;
        float regen = _controller.EnergyRegenKwh;
        GD.Print($"RouteDriveTest self-test energy: drove {frames} frames, braked {brakeFrames}, " +
                 $"distance={distance:0.000} km, consumed={consumed:0.000} kWh, " +
                 $"SOC {startSoc:F4}->{endSoc:F4}, regen={regen:0.000} kWh");
        GD.Print($"RouteDriveTest self-test energy diagnostics: hv={_vehicle.ElectrifiedHvState} " +
                 $"selector={_vehicle.Selector} speed={_vehicle.ForwardSpeed:0.000} " +
                 $"throttle={_vehicle.Input.Throttle:0.00} doorsOpen={_vehicle.Doors?.IsOpenOrMoving} " +
                 $"transmission='{_vehicle.Electric?.TransmissionDescription}' axles=" +
                 string.Join("; ", _vehicle.Axles.Select(a =>
                     $"{a.Preset.Name}:powered={a.Preset.IsPowered}:steer={a.Preset.IsSteering}:" +
                     $"wl={a.Left.AngularVelocity:0.00}:wr={a.Right.AngularVelocity:0.00}:" +
                     $"gl={a.Left.IsGrounded}/{a.Right.IsGrounded}:" +
                     $"loadl={a.Left.Load:0}:loadr={a.Right.Load:0}")));
        PowertrainStepResult? energySnapshot = _vehicle.Electric?.Snapshot;
        GD.Print($"RouteDriveTest self-test energy snapshot: permitted={energySnapshot?.DrivePermitted} " +
                 $"limit={energySnapshot?.DriveLimit} motorTorque={energySnapshot?.MotorTorqueNm:0.0} " +
                 $"unfulfilledDrive={energySnapshot?.UnfulfilledDriveTorqueNm:0.0} " +
                 $"distance={energySnapshot?.DistanceTravelledM:0.000} m");

        if (distance <= 0.01f) {
            GD.PushError($"RouteDriveTest self-test energy: drive distance {distance:0.000} km too small");
            failures++;
        }
        if (consumed <= 1e-4f) {
            GD.PushError($"RouteDriveTest self-test energy: consumed {consumed:0.000000} kWh is not positive");
            failures++;
        }
        if (!(endSoc < startSoc - 1e-6f)) {
            GD.PushError($"RouteDriveTest self-test energy: SOC did not drop while driving " +
                         $"({startSoc:F5} -> {endSoc:F5})");
            failures++;
        }
        if (regen < 0f || !float.IsFinite(regen)) {
            GD.PushError($"RouteDriveTest self-test energy: regen {regen} kWh is invalid");
            failures++;
        }
        return failures;
    }

    /// <summary>Waits for the end-of-route depot charge and asserts plug/charge/SOC/unplug behaviour.</summary>
    async Task<int> WaitForDepotChargingAsync() {
        if (!_controller.Electrified) {
            GD.PushError("RouteDriveTest self-test depot: vehicle has no electrified adapter");
            return 1;
        }

        float socBefore = _controller.EnergyEndSoc;
        bool sawCharging = false;
        bool plugSeen = false;
        int frames = 0;
        while (frames < 3600 && !_controller.DepotChargingDone) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            frames++;
            if (!_controller.DepotChargingActive) {
                continue;
            }
            plugSeen |= _vehicle.ChargingPlugInserted;
            sawCharging |= _controller.DepotState == DepotChargingState.Charging;
        }

        if (_controller.DepotChargeDisabled) {
            GD.Print("RouteDriveTest self-test depot: disabled by BUSDRIVER_ROUTE_DEPOT_CHARGE, assertions skipped");
            return 0;
        }

        int failures = 0;
        GD.Print($"RouteDriveTest self-test depot: done={_controller.DepotChargingDone} frames={frames} " +
                 $"state={_controller.DepotState} target={_controller.DepotTargetSoc:F3} " +
                 $"startSoc={_controller.DepotStartSoc:F4} endSoc={_controller.EnergyEndSoc:F4} " +
                 $"charged={_controller.DepotChargedKwh:0.000} kWh plugSeen={plugSeen} " +
                 $"chargingSeen={sawCharging} savePath='{_controller.EnergySavePath}'");

        if (!_controller.DepotChargingDone) {
            GD.PushError("RouteDriveTest self-test depot: charge did not complete within the frame budget");
            failures++;
        }
        if (!plugSeen) {
            GD.PushError("RouteDriveTest self-test depot: charging plug was never observed inserted");
            failures++;
        }
        if (!sawCharging) {
            GD.PushError("RouteDriveTest self-test depot: depot state never reached Charging");
            failures++;
        }
        if (_controller.DepotChargedKwh <= 0f) {
            GD.PushError($"RouteDriveTest self-test depot: charged {_controller.DepotChargedKwh:0.000000} kWh");
            failures++;
        }
        if (!(_controller.EnergyEndSoc > socBefore + 1e-6f)) {
            GD.PushError($"RouteDriveTest self-test depot: SOC did not rise during the depot charge " +
                         $"({socBefore:F5} -> {_controller.EnergyEndSoc:F5})");
            failures++;
        }
        if (_vehicle.ChargingPlugInserted) {
            GD.PushError("RouteDriveTest self-test depot: plug was not removed after the charge completed");
            failures++;
        }
        if (!File.Exists(_controller.EnergySavePath)) {
            GD.PushError($"RouteDriveTest self-test depot: energy sidecar '{_controller.EnergySavePath}' missing");
            failures++;
        }
        return failures;
    }

    /// <summary>Reads the energy sidecar back, validates the schema and restores it (round-trip).</summary>
    int CheckEnergySessionRoundTrip() {
        // Persist the current state first so the comparison is not skewed by a few frames of auxiliary
        // drain between the finish/depot save and this check.
        if (!_controller.SaveEnergySession(out _, out string saveError)) {
            GD.PushError($"RouteDriveTest self-test energy save: save failed ({saveError})");
            return 1;
        }

        string path = _controller.EnergySavePath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) {
            GD.PushError($"RouteDriveTest self-test energy save: sidecar '{path}' missing");
            return 1;
        }

        try {
            string json = File.ReadAllText(path);
            if (!ElectrifiedSessionState.TryFromJson(json, out ElectrifiedSessionState? state, out string error)) {
                GD.PushError($"RouteDriveTest self-test energy save: '{path}' rejected: {error}");
                return 1;
            }

            float energyBefore = _vehicle.Battery!.EnergyKwh;
            if (Mathf.Abs(state!.EnergyKwh - energyBefore) > 1e-6f) {
                GD.PushError($"RouteDriveTest self-test energy save: serialized energy {state.EnergyKwh:F6} " +
                             $"!= live {energyBefore:F6} kWh");
                return 1;
            }
            if (!_vehicle.RestoreElectrifiedSession(state)) {
                GD.PushError("RouteDriveTest self-test energy save: RestoreSession returned false");
                return 1;
            }
            float energyAfter = _vehicle.Battery.EnergyKwh;
            if (Mathf.Abs(energyAfter - energyBefore) > 1e-6f) {
                GD.PushError($"RouteDriveTest self-test energy save: restored energy {energyAfter:F6} " +
                             $"!= saved {energyBefore:F6} kWh");
                return 1;
            }

            GD.Print($"RouteDriveTest self-test energy save: round-trip OK path='{path}' " +
                     $"energy={energyBefore:F6} kWh soc={state.Soc:F5} " +
                     $"distance={state.DistanceTravelledM:0.0} m");
            return 0;
        } catch (Exception exception) {
            GD.PushError($"RouteDriveTest self-test energy save: failed to read '{path}': {exception.Message}");
            return 1;
        }
    }

    /// <summary>
    /// Regression check for "the bus free-falls through the map right after the route loads": the
    /// spawn chunk must stay streamed in and the bus must stay on its wheels during the first
    /// streaming passes (the bug was the streaming camera still at the node origin, which unloaded
    /// the preloaded spawn chunk for ~10 frames).
    /// </summary>
    async Task<int> CheckSpawnStabilityAsync() {
        int failures = 0;
        Vector3 spawnPosition = ToGodot(_route.Spawn.Position);
        Vector3 start = _vehicle.GlobalPosition;
        int wheelCount = _vehicle.GetWheels().Count;
        int unloadedFrames = 0;
        int airborneFrames = 0;
        float minY = start.Y;

        for (int i = 0; i < 120; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            if (!_manager.IsPositionLoaded(spawnPosition)) {
                unloadedFrames++;
            }
            if (_vehicle.GroundedWheelCount < wheelCount) {
                airborneFrames++;
            }
            minY = Mathf.Min(minY, _vehicle.GlobalPosition.Y);
        }

        if (unloadedFrames > 0) {
            GD.PushError($"RouteDriveTest self-test spawn: spawn chunk unloaded for {unloadedFrames}/120 " +
                         "frames while the bus is in the physics world (it can free-fall through the map)");
            failures++;
        }

        if (airborneFrames > 3) {
            GD.PushError($"RouteDriveTest self-test spawn: {airborneFrames}/120 frames without full wheel " +
                         $"contact (grounded={_vehicle.GroundedWheelCount}/{wheelCount}, bodyY={_vehicle.GlobalPosition.Y:F3})");
            failures++;
        }

        if (minY < start.Y - 0.5f) {
            GD.PushError($"RouteDriveTest self-test spawn: body dropped {start.Y - minY:F3} m during the " +
                         "first streaming passes");
            failures++;
        }

        if (_vehicle.GroundedWheelCount < wheelCount) {
            GD.PushError($"RouteDriveTest self-test spawn: bus is airborne after the streaming settle " +
                         $"(grounded={_vehicle.GroundedWheelCount}/{wheelCount}, " +
                         $"bodyY={_vehicle.GlobalPosition.Y:F3}, startY={start.Y:F3})");
            failures++;
        }

        GD.Print($"RouteDriveTest self-test spawn: streamed spawn stable over 120 frames " +
                 $"(unloadedFrames={unloadedFrames}, airborneFrames={airborneFrames}, " +
                 $"bodyY={minY:F3}..{_vehicle.GlobalPosition.Y:F3}, " +
                 $"grounded={_vehicle.GroundedWheelCount}/{wheelCount})");
        return failures;
    }

    /// <summary>
    /// AI traffic regression for the mission scene: the <c>TrafficIntegration</c> node must bake the
    /// mission's own map (not the default bus1) and really spawn cars around the bus. Traffic disabled
    /// through <c>BUSDRIVER_TRAFFIC=0</c> (or <c>BUSDRIVER_BENCH=1</c>) is skipped with a note, which
    /// keeps the old "no traffic" baseline behaviour available for A/B runs.
    /// </summary>
    async Task<int> CheckTrafficAsync() {
        if (_traffic is null) {
            GD.PushError("RouteDriveTest self-test traffic: scene has no TrafficIntegration node");
            return 1;
        }

        int frames = 0;
        while (frames < 600 && !_traffic.IsAttached && !_traffic.IsDormant) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            frames++;
        }
        if (_traffic.IsDormant) {
            GD.Print("RouteDriveTest self-test traffic: attachment dormant (BUSDRIVER_TRAFFIC=0 / " +
                     "BUSDRIVER_BENCH=1); traffic assertions skipped");
            return 0;
        }

        int failures = 0;
        TrafficDirector? director = _traffic.Director;
        if (director is null || !director.Initialized) {
            GD.PushError($"RouteDriveTest self-test traffic: director not ready after {frames} frames " +
                         $"(map='{_traffic.MapPath}')");
            return 1;
        }
        if (!director.SpawnVehicles) {
            GD.Print("RouteDriveTest self-test traffic: signals-only mode (BUSDRIVER_TRAFFIC=0); " +
                     "AI vehicle assertions skipped, signal plans still active=" + director.SignalPlanCount);
            return 0;
        }

        if (!string.Equals(director.MapPath, _route.MapPath, StringComparison.OrdinalIgnoreCase)) {
            GD.PushError($"RouteDriveTest self-test traffic: lane graph map '{director.MapPath}' does not " +
                         $"match the mission map '{_route.MapPath}'");
            failures++;
        }
        if (director.GraphLaneCount <= 0) {
            GD.PushError($"RouteDriveTest self-test traffic: map '{_route.MapPath}' produced no usable lanes");
            failures++;
        }
        if (director.PhysicsBridge is null) {
            GD.PushError("RouteDriveTest self-test traffic: physics bridge missing (near AI cars would not collide)");
            failures++;
        }

        // 0x07/0x09 approach scoring bridge: built from the same approach table once the graph exists.
        if (director.SignalPlanCount > 0) {
            frames = 0;
            while (frames < 120 && _trafficLightApproachGroups == 0) {
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                frames++;
            }
            if (_trafficLightApproachGroups == 0) {
                GD.PushError("RouteDriveTest self-test traffic: signal plans exist but the 0x07/0x09 " +
                             "approach tracker has no groups");
                failures++;
            } else {
                GD.Print($"RouteDriveTest self-test traffic: light approach groups={_trafficLightApproachGroups} " +
                         $"plans={director.SignalPlanCount}");
            }
        }

        float nearestLane = _traffic.MeasureNearestLaneDistance();
        GD.Print($"RouteDriveTest self-test traffic: attached after {frames} frames map='{director.MapPath}' " +
                 $"lanes={director.GraphLaneCount} build={director.GraphBuildMs:F1}ms " +
                 $"signals={director.SignalPlanCount} nearestLane={nearestLane:F1}m");

        frames = 0;
        while (frames < 900 && director.SpawnedTotal == 0) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            frames++;
        }
        if (director.SpawnedTotal == 0) {
            GD.PushError($"RouteDriveTest self-test traffic: no AI vehicle spawned within {frames} frames " +
                         $"(spawnBand={director.SpawnMinDistance:F0}-{director.SpawnMaxDistance:F0}m " +
                         $"nearestLane={nearestLane:F1}m lanes={director.GraphLaneCount} " +
                         $"rejectsNoLane={director.SpawnPickNoLane} rejectsBand={director.SpawnPickBandFails} " +
                         $"rejectsChunk={director.SpawnRejectsChunk})");
            failures++;
        } else if (director.VehicleCount <= 0) {
            GD.PushError($"RouteDriveTest self-test traffic: spawnedTotal={director.SpawnedTotal} but live " +
                         $"vehicles={director.VehicleCount}");
            failures++;
        } else if (director.PlayerPosition.DistanceTo(_vehicle.GlobalPosition) > 1f) {
            GD.PushError($"RouteDriveTest self-test traffic: director player anchor " +
                         $"{director.PlayerPosition} does not track the mission bus {_vehicle.GlobalPosition}");
            failures++;
        } else {
            GD.Print($"RouteDriveTest self-test traffic: live={director.VehicleCount} " +
                     $"spawned={director.SpawnedTotal} spawnLanes={director.SpawnLaneComponentSize} " +
                     $"ticks={director.TickCount} player=bus");
        }

        return failures;
    }

    async Task CaptureAsync(string path) {
        int frames = Mathf.Max(ParseEnvInt("BUSDRIVER_ROUTE_CAPTURE_FRAMES", 120), 1);
        for (int i = 0; i < frames; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }

        Image image = GetViewport().GetTexture().GetImage();
        Error error = image.SavePng(path);
        GD.Print($"RouteDriveTest capture: path={path} error={error} " +
                 $"size={image.GetWidth()}x{image.GetHeight()} camera={GetViewport().GetCamera3D()?.Name}");
        if (_vehicle != null) {
            GD.Print($"RouteDriveTest capture: vehicle pos={_vehicle.GlobalPosition} " +
                     $"yaw={Mathf.RadToDeg(_vehicle.Rotation.Y):0.###}° forwardSpeed={_vehicle.ForwardSpeed:0.###}");
        }
        if (System.Environment.GetEnvironmentVariable("BUSDRIVER_ROUTE_CAPTURE_KEEP") != "1") {
            GetTree().Quit();
        }
    }

    void HoldBusAt(RouteStopDefinition stop) {
        Vector3 target = ToGodot(stop.Position);
        // Self-test teleports can jump kilometres between stops: release traffic chunk retention for the
        // abandoned area so streaming does not keep the old map loaded (and re-lease live wreck ground).
        if (_vehicle.GlobalPosition.DistanceTo(target) > 64f) {
            _traffic?.NotifyPlayerTeleported();
        }
        _vehicle.GlobalPosition = target;
        _vehicle.Rotation = new Vector3(0f, Mathf.DegToRad(stop.ApproachHeadingDegrees), 0f);
        _vehicle.LinearVelocity = Vector3.Zero;
        _vehicle.AngularVelocity = Vector3.Zero;
    }

    static Vector3 ToGodot(Vec3 value) => new(value.x, value.y, value.z);

    static Vec3 ToVec(Vector3 value) => new(value.X, value.Y, value.Z);

    static Vector3? ParseEnvVector(string name) {
        string? text = System.Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(text)) {
            return null;
        }

        string[] parts = text.Split(',');
        if (parts.Length != 3
            || !float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float x)
            || !float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float y)
            || !float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float z)) {
            return null;
        }

        return new Vector3(x, y, z);
    }

    static int ParseEnvInt(string name, int fallback) {
        string? text = System.Environment.GetEnvironmentVariable(name);
        return int.TryParse(text, out int value) ? value : fallback;
    }
}
