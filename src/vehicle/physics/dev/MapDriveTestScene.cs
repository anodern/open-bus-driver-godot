using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using BusDriver.ConsoleHosts;
using BusDriver.Core;
using BusDriver.Core.fs;
using BusDriver.Traffic.Dev.Map;
using Godot;
using BusDriver.UI.Touch;
using BusDriver.UI.Vehicle;
using BusDriver.Vehicle;
using BusDriver.World;

namespace BusDriver;

/// <summary>
/// Dev scene: drivable SII bus on the streamed <c>bus1</c> map.
///
/// <para><b>按范围流式加载（默认）</b>：只加载车辆/相机周围 <see cref="LoadRadius"/> 内的区块，
/// 离开 <see cref="UnloadRadius"/> 的区块自动卸载，不再像旧版那样一次性生成整张地图（485 区块 /
/// 6448 origin）。出生点所在区块会在生成车辆之前预加载完成，避免车辆在无碰撞地面上自由落体。
/// 全图模式（旧行为）用 <c>BUSDRIVER_MAP_LOAD_ALL=1</c> 或 Inspector 的 <see cref="LoadWholeMap"/>
/// 打开；性能基准 <c>BUSDRIVER_BENCH=1</c> 会自动使用全图模式。</para>
///
/// <para><b>无头自检</b>：<c>BUSDRIVER_MAP_STREAM_TEST=1</c> 时等待初始范围稳定 → 记录 chunk/origin
/// 数 → 把车辆传送到一个"地图内且足够远"的位置 → 等待流式加载重新稳定 → 断言旧区块已卸载、新区块
/// 已加载、区块数不累计 → 输出 <c>MapStreamTest PASS/FAIL</c> 并以 0/1 退出。
/// <c>BUSDRIVER_MAP_STREAM_LOG=1</c> 每秒打印一次加载统计。</para>
///
/// <para><b>P1.7 性能基准</b>：<c>BUSDRIVER_BENCH=1</c> + 可选 <c>BUSDRIVER_LIGHTING=1</c>
/// （数据驱动 sun/sky 预设，用于白昼/夜景 + 路灯/hybrid 天空的完整地图开销）。
/// <c>BUSDRIVER_MAP_CAPTURE=&lt;png&gt;</c> 可在第 N 帧截图并退出（非 headless）。</para>
/// </summary>
public partial class MapDriveTestScene : Node3D, IVehicleConsoleHost {
    [Export] public string MapPath = "/map/bus1.mbd";
    [Export] public string SiiPath = "/vehicle/driveable/remark1.sii";
    [Export] public Vector3 SpawnPosition = new(0f, 0f, 0f);
    [Export] public Vector3 CockpitLocalPosition = new(0.7f, 1.5f, 2.0f);
    [Export] public Vector3 CockpitLocalRotationDegrees = Vector3.Zero;

    [ExportGroup("Range streaming")]
    /// <summary>Radius (metres) kept loaded around the streaming camera.</summary>
    [Export] public float LoadRadius = 512f;

    /// <summary>Radius (metres) beyond which loaded chunks are released; clamped to &gt; LoadRadius.</summary>
    [Export] public float UnloadRadius = 768f;

    /// <summary>Origins spawned per frame while a chunk streams in (smaller = smoother, slower).</summary>
    [Export] public int OriginsPerFrame = 8;

    /// <summary>Load the whole map instead of streaming (old behaviour; the benchmark forces it).</summary>
    [Export] public bool LoadWholeMap;

    WorldChunkManager? _manager;
    VehicleController? _vehicle;
    VehicleMultiViewCamera? _camera;
    VehicleInfoCard? _vehicleInfo;
    VehicleMirrorRig? _mirrorRig;
    VehicleDebugHud? _debugHud;
    CompositeVehicleInputSource? _compositeInput;
    TouchControlsOverlay? _touchOverlay;
    string _vehicleSiiPath = "";
    bool _streaming;
    int _streamLogFrame;
    /// <summary>Dev powertrain profile selected by BUSDRIVER_POWERTRAIN (null = diesel).</summary>
    ElectrifiedPowertrainPreset? _electrifiedProfile;
    ScriptedInputSource? _autoDrive;

    static void DisableGiOnMeshes(Node root) {
        var stack = new System.Collections.Generic.Stack<Node>();
        stack.Push(root);
        while (stack.Count > 0) {
            Node node = stack.Pop();
            if (node is MeshInstance3D mesh) {
                mesh.GIMode = GeometryInstance3D.GIModeEnum.Disabled;
            }
            foreach (Node child in node.GetChildren()) {
                stack.Push(child);
            }
        }
    }

    public override async void _Ready() {
        try {
            await ReadyAsync();
        } catch (Exception e) {
            GD.PushError($"MapDriveTest: setup failed: {e}");
            GetTree().Quit(2);
        }
    }

    private async Task ReadyAsync() {
        // Dev triage knobs: spawn elsewhere / swap the bus / rotate it / park a screenshot camera.
        // Used by the vehicle-shading A/B captures; defaults keep the normal free-drive setup.
        Vector3? spawnOverride = ParseEnvVector("BUSDRIVER_MAP_SPAWN_POS");
        if (spawnOverride.HasValue) {
            SpawnPosition = spawnOverride.Value;
        }
        string? vehicleOverride = System.Environment.GetEnvironmentVariable("BUSDRIVER_MAP_VEHICLE");
        if (!string.IsNullOrWhiteSpace(vehicleOverride)) {
            SiiPath = vehicleOverride.Trim();
        }
        float yawOverride = 0f;
        if (float.TryParse(System.Environment.GetEnvironmentVariable("BUSDRIVER_MAP_YAW"),
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out float parsedYaw)) {
            yawOverride = parsedYaw;
        }

        bool bench = System.Environment.GetEnvironmentVariable("BUSDRIVER_BENCH") == "1";
        bool loadWholeMap = LoadWholeMap
            || bench
            || System.Environment.GetEnvironmentVariable("BUSDRIVER_MAP_LOAD_ALL") == "1";
        _streaming = !loadWholeMap;

        var mapRoot = new Node3D { Name = "MapRoot" };
        AddChild(mapRoot);

        // P1.7: optional data-driven lighting (sun_data/sky_data) so the full-map benchmark can
        // measure day/night, street lamps and the hybrid sky. Default keeps the flat dev lighting.
        bool dataLighting = System.Environment.GetEnvironmentVariable("BUSDRIVER_LIGHTING") == "1";
        if (dataLighting) {
            EnvironmentLighting.Apply(this, ParseEnvInt("BUSDRIVER_SUN", 0), ParseEnvInt("BUSDRIVER_SKY", 0));
        } else {
            AddChild(OutdoorSceneLighting.CreateSun());
            AddChild(OutdoorSceneLighting.CreateWorldEnvironment());
        }

        _manager = new WorldChunkManager {
            Name = "WorldChunkManager",
            MapPath = MapPath,
            MapRootPath = new NodePath("../MapRoot"),
            SpawnAllChunksOnReady = loadWholeMap,
            // The camera-driven streaming pass stays paused until the player camera exists; the
            // spawn area is preloaded manually below.
            StreamingEnabled = false,
            LoadRadius = Mathf.Max(LoadRadius, 64f),
            UnloadRadius = Mathf.Max(UnloadRadius, Mathf.Max(LoadRadius, 64f) + 1f),
            OriginsPerFrame = Mathf.Max(OriginsPerFrame, 1),
            SpawnPrefabs = true,
            SpawnModels = true,
            SpawnBuildings = true,
        };
        AddChild(_manager);

        if (_streaming) {
            _manager.UpdateStreaming(SpawnPosition);
        }
        await WaitForSpawnAreaAsync();

        // Place the bus on the actual road/terrain surface instead of an arbitrary Y: the spawn
        // chunk is loaded now, so a downward raycast against the vehicle ground mask is reliable.
        float spawnGroundY = ResolveSpawnGroundY();
        _electrifiedProfile = VehiclePresetFactory.ResolveDevElectrifiedProfile();
        _vehicle = VehicleLoader.LoadFromSii(
            SiiPath,
            this,
            groundY: spawnGroundY,
            readPlayerInput: true,
            electrified: _electrifiedProfile);
        _vehicle.Position = new Vector3(SpawnPosition.X, _vehicle.Position.Y, SpawnPosition.Z);
        _vehicle.Rotation = new Vector3(0f, Mathf.DegToRad(yawOverride), 0f);
        _vehicleSiiPath = VehicleSiiLibrary.NormalizePath(SiiPath);

        if (System.Environment.GetEnvironmentVariable("BUSDRIVER_MAP_AUTODRIVE") == "1") {
            _autoDrive = new ScriptedInputSource { AnalogSteering = true };
            _vehicle.InputSource = _autoDrive;
            _vehicle.ReadPlayerInput = true;
            _autoDrive.QueueShift(1);
            GD.Print("MapDriveTest: autodrive (D, throttle 0.45) for shading A/B");
        } else {
            // Keyboard/gamepad + touch arbitration source for the mobile overlay.
            _compositeInput = new CompositeVehicleInputSource();
            _vehicle.InputSource = _compositeInput;
        }
        if (System.Environment.GetEnvironmentVariable("BUSDRIVER_MAP_VEHICLE_GI_DISABLED") == "1") {
            DisableGiOnMeshes(_vehicle);
            GD.Print("MapDriveTest: vehicle mesh GI mode = Disabled");
        }

        _camera = new VehicleMultiViewCamera {
            Name = "MultiViewCamera",
            Target = _vehicle,
            Profile = _vehicle.CameraProfile,
            CockpitLocalPosition = CockpitLocalPosition,
            CockpitLocalRotationDegrees = CockpitLocalRotationDegrees,
            Current = true,
        };
        AddChild(_camera);

        Vector3? debugCameraPos = ParseEnvVector("BUSDRIVER_MAP_CAMERA_POS");
        if (debugCameraPos.HasValue) {
            var debugCamera = new Camera3D {
                Name = "DebugCamera",
                Position = debugCameraPos.Value,
                Current = true,
            };
            AddChild(debugCamera);
            Vector3 debugTarget = ParseEnvVector("BUSDRIVER_MAP_CAMERA_TARGET") ?? SpawnPosition;
            debugCamera.LookAt(debugTarget, Vector3.Up);
            GD.Print($"MapDriveTest: debug camera pos={debugCameraPos.Value} target={debugTarget}");
        }

        if (_streaming) {
            // From now on stream around the real player camera (it follows the bus while driving).
            _manager.SetStreamingCamera(_camera);
            _manager.StreamingEnabled = true;
        }

        _vehicleInfo = new VehicleInfoCard {
            Name = "VehicleInfo",
            Target = _vehicle,
        };
        AddChild(_vehicleInfo);

        // M2-23 rear-view mirrors: two live rear cameras in the original HUD PIP panes.
        _mirrorRig = new VehicleMirrorRig { Name = "Mirrors", Target = _vehicle };
        AddChild(_mirrorRig);

        // Mobile driving overlay (Layer 15); hidden unless a touchscreen / g_touch_mode=on.
        if (_compositeInput != null) {
            _touchOverlay = new TouchControlsOverlay { Name = "TouchControls" };
            AddChild(_touchOverlay);
            _touchOverlay.BindVehicle(_vehicle, _compositeInput);
            _touchOverlay.BindCamera(_camera);
            _touchOverlay.BindInfoCard(_vehicleInfo);
        }

        // Dev A/B frame-time probe (BUSDRIVER_MIRROR_PERF=1): mirrors off/on while stationary and moving.
        if (System.Environment.GetEnvironmentVariable("BUSDRIVER_MIRROR_PERF") == "1") {
            AddChild(new MirrorPerfProbe { Name = "MirrorPerf", Rig = _mirrorRig, Vehicle = _vehicle });
        }

        // VVVF vehicles default to the text telemetry HUD (program/stage/carrier diagnostics);
        // diesel/generic vehicles keep the old opt-in behaviour. BUSDRIVER_DEBUG_HUD=0/1 overrides.
        SyncDebugHud(_vehicle, _camera);

        // Port-extension console commands (`vehicle`, `unstuck`) are driven through the active host.
        // DebugConsole is an autoload, so Instance already exists by the time this scene is ready.
        DebugConsole.Instance?.RegisterVehicleHost(this);

        GD.Print($"MapDriveTest: streaming={_streaming} loadRadius={_manager.LoadRadius} " +
                 $"unloadRadius={_manager.UnloadRadius} chunks={_manager.LoadedChunkCount}/{_manager.TotalChunkCount} " +
                 $"origins={_manager.LoadedOriginCount}/{_manager.TotalOriginCount}");

        InitBenchmark();
        string? capturePath = System.Environment.GetEnvironmentVariable("BUSDRIVER_MAP_CAPTURE");
        if (!string.IsNullOrWhiteSpace(capturePath)) {
            _ = CaptureDebugFrame(capturePath);
        }

        if (_streaming && System.Environment.GetEnvironmentVariable("BUSDRIVER_MAP_STREAM_TEST") == "1") {
            _ = RunStreamTestAsync();
        }
    }

    public override void _ExitTree() {
        DebugConsole.Instance?.UnregisterVehicleHost(this);
    }

    // ------------------------------------------------------------------------------------------
    // IVehicleConsoleHost : the port-extension `vehicle` / `unstuck` commands.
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
        IsRouteScene = false,
        FooterHintKey = "ui_vehicle_hint_map",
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
        // ETS2 Coaches DLC bodies are composed by Ets2CoachDriveRig, not VehicleLoader; they are listed
        // under the `ets2:` namespace (empty unless an ETS2 install is mounted).
        foreach (string path in Ets2CoachCatalog.List(GamePaths.Vfs)) {
            paths.Add(path);
        }
        return new List<string>(paths);
    }

    /// <summary>Respawns the driven bus at its current pose (dev/console only).</summary>
    public bool SwitchVehicle(string argument, out string message) {
        if (_vehicle == null || !GodotObject.IsInstanceValid(_vehicle)) {
            message = "vehicle: no vehicle to replace";
            return false;
        }

        // Bus Driver SII first; an ETS2 coach entry (`ets2:...`) is built by the coach rig instead.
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
            // Old vehicle was never touched, so the scene keeps driving it.
            message = $"vehicle: failed to load '{path}': {e.Message}";
            return false;
        }

        // Place the replacement at its own rest height instead of copying the old body-origin Y (different
        // wheelbase/origin heights would bury the wheels and let the suspension launch the body).
        VehicleSpawnHelper.PlaceReplacementAt(oldVehicle, newVehicle, oldPosition);
        _vehicle = newVehicle;
        _vehicleSiiPath = path;

        if (_compositeInput != null) {
            newVehicle.InputSource = _compositeInput;
        }
        _touchOverlay?.BindVehicle(newVehicle, _compositeInput);

        if (_camera != null && GodotObject.IsInstanceValid(_camera)) {
            _camera.Target = newVehicle;
            _camera.Profile = newVehicle.CameraProfile;
        }
        if (_vehicleInfo != null && GodotObject.IsInstanceValid(_vehicleInfo)) {
            _vehicleInfo.Target = newVehicle;
        }
        if (_mirrorRig != null && GodotObject.IsInstanceValid(_mirrorRig)) {
            _mirrorRig.Target = newVehicle;
        }
        SyncDebugHud(newVehicle, _camera);

        oldVehicle.QueueFree();
        message = $"vehicle: switched to '{VehicleSiiLibrary.Stem(path)}' ({newVehicle.Name}) at {oldPosition}" +
                  (ets2Coach ? " (ETS2 coach)" : "");
        GD.Print("MapDriveTest: " + message);
        return true;
    }

    /// <summary>
    /// Create/retarget/remove the shared text HUD according to
    /// <see cref="VehicleDebugHud.ShouldAutoShow"/> (VVVF vehicles default on).
    /// </summary>
    private void SyncDebugHud(VehicleController vehicle, VehicleMultiViewCamera? camera) {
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
                Camera = camera,
            };
            AddChild(_debugHud);
            return;
        }

        _debugHud.Target = vehicle;
        _debugHud.Camera = camera;
    }

    /// <summary>Lifts the bus 2.5 m and zeroes its velocities (console `unstuck`).</summary>
    public bool Unstuck(out string message) {
        if (_vehicle == null || !GodotObject.IsInstanceValid(_vehicle)) {
            message = "unstuck: no active vehicle";
            return false;
        }
        _vehicle.Unstuck();
        message = $"unstuck: {_vehicle.Name} lifted to {_vehicle.GlobalPosition}";
        GD.Print("MapDriveTest: " + message);
        return true;
    }

    /// <summary>
    /// Waits until the chunk under <see cref="SpawnPosition"/> (and therefore the road/terrain
    /// collision below it) has finished loading. In streaming mode this also starts the load of the
    /// surrounding chunks; in whole-map mode it waits for the asynchronous full-map loader to reach
    /// the spawn chunk.
    /// </summary>
    private async Task WaitForSpawnAreaAsync() {
        if (_manager == null) {
            return;
        }

        int timeoutFrames = ParseEnvInt("BUSDRIVER_MAP_PRELOAD_TIMEOUT", 1800);
        int frame = 0;
        while (frame < timeoutFrames && !_manager.IsPositionLoaded(SpawnPosition)) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            frame++;
        }

        if (!_manager.IsPositionLoaded(SpawnPosition)) {
            GD.PushError($"MapDriveTest: spawn chunk at {SpawnPosition} still not loaded after {timeoutFrames} frames; " +
                         "the vehicle may fall. Raise BUSDRIVER_MAP_PRELOAD_TIMEOUT or use BUSDRIVER_MAP_LOAD_ALL=1.");
        } else {
            GD.Print($"MapDriveTest: spawn chunk loaded in {frame} frames " +
                     $"(chunks={_manager.LoadedChunkCount} origins={_manager.LoadedOriginCount})");
        }

        // A couple more frames so the origin queue has started filling the immediate surroundings
        // and the physics server has inserted the new collision bodies.
        for (int i = 0; i < 2; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }
    }

    /// <summary>
    /// Finds the drivable surface height at <see cref="SpawnPosition"/> with a downward raycast
    /// (road | terrain layers only, so building roofs cannot win). Falls back to the configured
    /// spawn Y when nothing is hit.
    /// </summary>
    private float ResolveSpawnGroundY() {
        var space = GetWorld3D()?.DirectSpaceState;
        if (space == null) {
            return SpawnPosition.Y;
        }

        const float probeHeight = 500f;
        var query = PhysicsRayQueryParameters3D.Create(
            SpawnPosition + new Vector3(0f, probeHeight, 0f),
            SpawnPosition + new Vector3(0f, -probeHeight, 0f),
            WorldPhysicsLayers.VehicleGroundMask);
        query.CollideWithAreas = false;

        Godot.Collections.Dictionary hit = space.IntersectRay(query);
        if (hit.Count > 0 && hit.TryGetValue("position", out Variant hitPosition)) {
            float groundY = hitPosition.AsVector3().Y;
            GD.Print($"MapDriveTest: spawn ground at Y={groundY:F2} (configured SpawnPosition.Y={SpawnPosition.Y:F2})");
            return groundY;
        }

        GD.PushWarning($"MapDriveTest: no road/terrain under spawn {SpawnPosition}; using configured Y={SpawnPosition.Y:F2}");
        return SpawnPosition.Y;
    }

    public override void _Process(double delta) {
        if (_autoDrive != null) {
            _autoDrive.Throttle = 0.45f;
            _autoDrive.Brake = 0f;
            _autoDrive.Steer = 0f;
        }
        UpdateBenchmark(delta);
        UpdateStreamLog();
    }

    private void UpdateStreamLog() {
        if (System.Environment.GetEnvironmentVariable("BUSDRIVER_MAP_STREAM_LOG") != "1") {
            return;
        }

        _streamLogFrame++;
        if (_streamLogFrame % 60 != 0 || _manager == null) {
            return;
        }

        Vector3 cameraPos = _camera != null && IsInstanceValid(_camera) ? _camera.GlobalPosition : Vector3.Zero;
        Vector3 vehiclePos = _vehicle != null && IsInstanceValid(_vehicle) ? _vehicle.GlobalPosition : Vector3.Zero;
        GD.Print($"MAP_STREAM chunks={_manager.LoadedChunkCount}/{_manager.TotalChunkCount} " +
                 $"origins={_manager.LoadedOriginCount}/{_manager.TotalOriginCount} " +
                 $"vehicle=({vehiclePos.X:F0},{vehiclePos.Y:F1},{vehiclePos.Z:F0}) " +
                 $"camera=({cameraPos.X:F0},{cameraPos.Y:F1},{cameraPos.Z:F0})");
    }

    /// <summary>
    /// Headless range-streaming self-test: verifies the loader keeps only a bounded set of chunks,
    /// unloads the old area after a long teleport and loads the new area.
    /// </summary>
    private async Task RunStreamTestAsync() {
        if (_manager == null || _vehicle == null) {
            return;
        }

        bool pass = true;
        await AwaitChunksStableAsync(180, 600);

        int spawnChunks = _manager.LoadedChunkCount;
        int spawnOrigins = _manager.LoadedOriginCount;
        int totalChunks = _manager.TotalChunkCount;
        int totalOrigins = _manager.TotalOriginCount;
        GD.Print($"MAP_STREAM_TEST spawn: chunks={spawnChunks}/{totalChunks} origins={spawnOrigins}/{totalOrigins} " +
                 $"loadRadius={_manager.LoadRadius} unloadRadius={_manager.UnloadRadius}");
        pass &= spawnChunks > 0 && spawnChunks < totalChunks;
        pass &= spawnOrigins > 0 && spawnOrigins < totalOrigins;

        if (!TryFindFarMapPosition(SpawnPosition, _manager.UnloadRadius + 512f, out Vector3 far)) {
            GD.PrintErr("MAP_STREAM_TEST: no map chunk found far enough from the spawn to test unloading");
            await FinishStreamTestAsync(false);
            return;
        }

        GD.Print($"MAP_STREAM_TEST teleport: {SpawnPosition} -> {far}");
        _vehicle.GlobalPosition = new Vector3(far.X, _vehicle.GlobalPosition.Y + 5f, far.Z);
        _vehicle.LinearVelocity = Vector3.Zero;
        _vehicle.AngularVelocity = Vector3.Zero;
        // Teleport: let the traffic layer drop retention leases of the abandoned area.
        if (GetTree().CurrentScene?.GetNodeOrNull<TrafficMapAttachment>("TrafficIntegration") is { } traffic) {
            traffic.NotifyPlayerTeleported();
        }

        await AwaitChunksStableAsync(360, 1200);

        int farChunks = _manager.LoadedChunkCount;
        int farOrigins = _manager.LoadedOriginCount;
        GD.Print($"MAP_STREAM_TEST far: chunks={farChunks}/{totalChunks} origins={farOrigins}/{totalOrigins}");

        bool spawnAreaUnloaded = !_manager.IsPositionLoaded(SpawnPosition);
        GD.Print($"MAP_STREAM_TEST spawn chunk unloaded={spawnAreaUnloaded}");

        pass &= farChunks > 0 && farChunks < totalChunks;
        pass &= farOrigins > 0;
        // The same load radius must not accumulate the old chunks: allow a small settling margin.
        pass &= farChunks <= spawnChunks + 4;
        pass &= spawnAreaUnloaded;

        await FinishStreamTestAsync(pass);
    }

    private async Task FinishStreamTestAsync(bool pass) {
        GD.Print(pass ? "MapStreamTest PASS" : "MapStreamTest FAIL");
        // Avoid the Godot C# Godot.Collections.Array finalizer crash at shutdown.
        System.GC.Collect();
        System.GC.WaitForPendingFinalizers();
        GetTree().Quit(pass ? 0 : 1);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
    }

    /// <summary>Waits until both the loaded chunk count and the loaded origin count stop changing.</summary>
    private async Task AwaitChunksStableAsync(int stableFrames, int timeoutFrames) {
        if (_manager == null) {
            return;
        }

        int lastChunks = -1;
        int lastOrigins = -1;
        int stable = 0;
        for (int frame = 0; frame < timeoutFrames; frame++) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            int chunks = _manager.LoadedChunkCount;
            int origins = _manager.LoadedOriginCount;
            if (chunks == lastChunks && origins == lastOrigins) {
                stable++;
                if (stable >= stableFrames) {
                    return;
                }
            } else {
                stable = 0;
                lastChunks = chunks;
                lastOrigins = origins;
            }
        }

        GD.PushWarning($"MapDriveTest: chunk streaming did not stabilise within {timeoutFrames} frames");
    }

    /// <summary>Finds a map chunk centre that is at least <paramref name="minDistance"/> from
    /// <paramref name="origin"/> (rings outwards, X/Z axis aligned first).</summary>
    private bool TryFindFarMapPosition(Vector3 origin, float minDistance, out Vector3 position) {
        // Generous ring search: bus1 spans several km in X and Z, but it is not rectangular.
        int chunk = _manager?.ChunkSize ?? 256;
        for (int ring = 1; ring <= 24; ring++) {
            float distance = ring * chunk;
            foreach (Vector3 dir in new[] {
                         Vector3.Right, Vector3.Left, Vector3.Back, Vector3.Forward,
                     }) {
                if (distance < minDistance) {
                    continue;
                }
                Vector3 candidate = origin + dir * distance;
                if (_manager != null && _manager.HasChunkAt(candidate)) {
                    position = candidate;
                    return true;
                }
            }

            // Diagonal rings (city blocks are not axis-aligned).
            for (int i = 0; i < 4; i++) {
                float diagonal = distance * 0.7071f;
                Vector3 dir = i switch {
                    0 => new Vector3(1f, 0f, 1f),
                    1 => new Vector3(-1f, 0f, 1f),
                    2 => new Vector3(1f, 0f, -1f),
                    _ => new Vector3(-1f, 0f, -1f),
                };
                Vector3 candidate = origin + dir * diagonal;
                if (distance >= minDistance && _manager != null && _manager.HasChunkAt(candidate)) {
                    position = candidate;
                    return true;
                }
            }
        }

        position = origin;
        return false;
    }

    // ------------------------------------------------------------------------------------------
    // Optional frame-time benchmark (matches WorldLoadTestScene: BUSDRIVER_BENCH=1,
    // BUSDRIVER_BENCH_WARMUP=240, BUSDRIVER_BENCH_FRAMES=180, BUSDRIVER_BENCH_QUIT=0).
    // The benchmark forces the whole map (see ReadyAsync) so numbers stay comparable with the
    // pre-streaming baseline.
    // ------------------------------------------------------------------------------------------
    bool _benchEnabled;
    bool _benchQuit;
    bool _benchWaitStreaming;
    bool _benchStarted;
    int _benchWarmup;
    int _benchWindowFrames;
    int _benchLoadTimeout;
    int _benchFrame;
    int _benchStreamingSettleFrames;
    int _benchLastChunkCount = -1;
    int _benchChunkStableFrames;
    int _benchSamples;
    int _benchSlow16;
    int _benchSlow33;
    int _benchSlow100;
    double _benchAccumMs;
    double _benchMinMs = double.MaxValue;
    double _benchMaxMs;

    void InitBenchmark() {
        _benchEnabled = System.Environment.GetEnvironmentVariable("BUSDRIVER_BENCH") == "1";
        if (!_benchEnabled) {
            return;
        }
        _benchWarmup = ParseEnvInt("BUSDRIVER_BENCH_WARMUP", 240);
        _benchWindowFrames = ParseEnvInt("BUSDRIVER_BENCH_FRAMES", 180);
        _benchLoadTimeout = ParseEnvInt("BUSDRIVER_BENCH_LOAD_TIMEOUT", 1800);
        // Whole-map scene: measure only after chunk streaming has been stable for 2 s (+60 settle
        // frames), otherwise the in-flight chunk load dominates the number.
        _benchWaitStreaming = System.Environment.GetEnvironmentVariable("BUSDRIVER_BENCH_STREAMING") != "0";
        _benchQuit = System.Environment.GetEnvironmentVariable("BUSDRIVER_BENCH_QUIT") != "0";
        Engine.MaxFps = 0;
        DisplayServer.WindowSetVsyncMode(DisplayServer.VSyncMode.Disabled);
        _benchFrame = 0;
        _benchStreamingSettleFrames = 0;
        _benchLastChunkCount = -1;
        _benchChunkStableFrames = 0;
        _benchSamples = 0;
        _benchSlow16 = 0;
        _benchSlow33 = 0;
        _benchSlow100 = 0;
        _benchAccumMs = 0;
        _benchMinMs = double.MaxValue;
        _benchMaxMs = 0;
    }

    void UpdateBenchmark(double delta) {
        if (!_benchEnabled) {
            return;
        }
        _benchFrame++;

        if (!_benchStarted) {
            // Full-map mode loads origins through the per-frame queue (OriginsPerFrame), so
            // "streaming finished" == loaded-chunk count stopped growing.
            int chunks = _manager?.LoadedChunkCount ?? 0;
            if (_benchWaitStreaming && _manager != null) {
                if (chunks == _benchLastChunkCount) {
                    _benchChunkStableFrames++;
                } else {
                    _benchChunkStableFrames = 0;
                    _benchLastChunkCount = chunks;
                }
                // 485 chunks in bus1 (full-map benchmark mode); 120 stable frames (≈2 s) is enough
                // for the origin queue to drain.
                if (_benchChunkStableFrames >= 120 && chunks >= 400) {
                    _benchStreamingSettleFrames++;
                    if (_benchStreamingSettleFrames >= 60) {
                        _benchStarted = true;
                    }
                }
            } else if (_benchWaitStreaming && _benchFrame > _benchLoadTimeout) {
                GD.PushWarning($"MapDriveTest bench: streaming timeout after {_benchLoadTimeout} frames " +
                               $"({_manager?.LoadedOriginCount}/{_manager?.TotalOriginCount}), measuring anyway");
                _benchStarted = true;
            } else if (!_benchWaitStreaming && _benchFrame > _benchWarmup) {
                _benchStarted = true;
            }
            if (_benchStarted) {
                GD.Print($"BENCH_MAP begin after frame={_benchFrame} chunks={_manager?.LoadedChunkCount} " +
                         $"origins={_manager?.LoadedOriginCount}/{_manager?.TotalOriginCount}");
            }
            return;
        }

        double ms = delta * 1000.0;
        _benchSamples++;
        _benchAccumMs += ms;
        _benchMinMs = Math.Min(_benchMinMs, ms);
        _benchMaxMs = Math.Max(_benchMaxMs, ms);
        if (ms > 16.7) {
            _benchSlow16++;
        }
        if (ms > 33.3) {
            _benchSlow33++;
        }
        if (ms > 100.0) {
            _benchSlow100++;
        }
        if (_benchSamples < _benchWindowFrames) {
            return;
        }

        double avgMs = _benchAccumMs / _benchSamples;
        double fps = avgMs > 0 ? 1000.0 / avgMs : 0;
        GD.Print($"BENCH_MAP fps_avg={fps:F1} frame_ms_avg={avgMs:F2} frame_ms_min={_benchMinMs:F2} " +
                 $"frame_ms_max={_benchMaxMs:F2} samples={_benchSamples} " +
                 $"slow16={_benchSlow16} slow33={_benchSlow33} slow100={_benchSlow100} " +
                 $"chunks={_manager?.LoadedChunkCount ?? 0} origins={_manager?.LoadedOriginCount ?? 0}/{_manager?.TotalOriginCount ?? 0} " +
                 $"materials_shader={MaterialConverter.CreatedCount} " +
                 $"materials_fallback={MaterialConverter.FallbackCount} " +
                 $"draw_calls={Performance.GetMonitor(Performance.Monitor.RenderTotalDrawCallsInFrame)} " +
                 $"primitives={Performance.GetMonitor(Performance.Monitor.RenderTotalPrimitivesInFrame)} " +
                 $"nodes={Performance.GetMonitor(Performance.Monitor.ObjectNodeCount)}");

        _benchSamples = 0;
        _benchSlow16 = 0;
        _benchSlow33 = 0;
        _benchSlow100 = 0;
        _benchAccumMs = 0;
        _benchMinMs = double.MaxValue;
        _benchMaxMs = 0;
        if (_benchQuit) {
            GetTree().Quit(0);
        }
    }

    async System.Threading.Tasks.Task CaptureDebugFrame(string capturePath) {
        // Streaming loads only the area around the camera; wait long enough for that to settle and
        // for the dashboard/HUD to appear (full-map mode still needs its origin queue to drain).
        int captureFrames = ParseEnvInt("BUSDRIVER_MAP_CAPTURE_FRAMES", 1200);
        for (int i = 0; i < captureFrames; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }

        ApplyCaptureMirrorState();
        for (int i = 0; i < 4; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }

        Image image = GetViewport().GetTexture().GetImage();
        Error error = image.SavePng(capturePath);
        GD.Print($"MAP_CAPTURE path={capturePath} error={error} chunks={_manager?.LoadedChunkCount ?? 0} " +
                 $"origins={_manager?.LoadedOriginCount ?? 0} materials_shader={MaterialConverter.CreatedCount} " +
                 $"materials_fallback={MaterialConverter.FallbackCount}");
        GetTree().Quit(error == Error.Ok ? 0 : 1);
    }

    /// <summary>
    /// Dev-only mirror state for screenshots: <c>BUSDRIVER_MAP_MIRROR=off|left|right|hazard|both</c>.
    /// Default (unset) leaves the rig's normal rules (off unless the stalk is on or F9 is held).
    /// </summary>
    void ApplyCaptureMirrorState() {
        if (_mirrorRig == null || !GodotObject.IsInstanceValid(_mirrorRig) || _vehicle == null) {
            return;
        }

        string state = (System.Environment.GetEnvironmentVariable("BUSDRIVER_MAP_MIRROR") ?? "")
            .Trim().ToLowerInvariant();
        switch (state) {
            case "left":
                _mirrorRig.SetVisibleWanted(false);
                _vehicle.Lights.SetHazard(false);
                _vehicle.Lights.SetIndicators(true, false);
                break;
            case "right":
                _mirrorRig.SetVisibleWanted(false);
                _vehicle.Lights.SetHazard(false);
                _vehicle.Lights.SetIndicators(false, true);
                break;
            case "hazard":
                _mirrorRig.SetVisibleWanted(false);
                _vehicle.Lights.SetHazard(true);
                break;
            case "both":
                _vehicle.Lights.SetHazard(false);
                _vehicle.Lights.SetIndicators(false, false);
                _mirrorRig.SetVisibleWanted(true);
                break;
            case "toggle":
                // Same path as F9 (session-only override, must not dirty/persist the cvar).
                _mirrorRig.ToggleVisible();
                break;
            case "off":
                _mirrorRig.SetVisibleWanted(false);
                _vehicle.Lights.SetHazard(false);
                _vehicle.Lights.SetIndicators(false, false);
                break;
        }

        GD.Print($"[mirror] capture state=\"{state}\" override={(state == "both" ? "on" : "off")} " +
                 $"leftIndicator={_vehicle.Lights.IndicatorLeft} rightIndicator={_vehicle.Lights.IndicatorRight} " +
                 $"hazard={_vehicle.Lights.Hazard}");
    }

    static int ParseEnvInt(string name, int fallback) {
        string? value = System.Environment.GetEnvironmentVariable(name);
        return int.TryParse(value, System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out int parsed) ? parsed : fallback;
    }

    static Vector3? ParseEnvVector(string name) {
        string? value = System.Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(value)) {
            return null;
        }
        string[] parts = value.Split(',');
        if (parts.Length < 3 ||
            !float.TryParse(parts[0], System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out float x) ||
            !float.TryParse(parts[1], System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out float y) ||
            !float.TryParse(parts[2], System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out float z)) {
            return null;
        }
        return new Vector3(x, y, z);
    }
}
