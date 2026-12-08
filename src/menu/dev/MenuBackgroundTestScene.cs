using System;
using System.Diagnostics;
using System.Threading.Tasks;
using BusDriver.Core.menu;
using MenuPlacement = BusDriver.Core.Game.SiiPlacement;
using BusDriver.World;
using Godot;

namespace BusDriver.Menu.Dev;

/// <summary>
/// Dev scene for the main-menu 3D background (M1: map + environment + authored camera).
///
/// <para>Environment switches:</para>
/// <list type="bullet">
///   <item><c>BUSDRIVER_MENU_BG_SELFTEST=1</c> — headless acceptance checks, PASS/FAIL + exit 0/1.</item>
///   <item><c>BUSDRIVER_MENU_BG_CAPTURE=&lt;png&gt;</c> — non-headless screenshot after
///     <c>BUSDRIVER_MENU_BG_FRAMES</c> frames (default 30), then quit.</item>
///   <item><c>BUSDRIVER_MENU_BG_SCENE</c> — unit name or recording suffix (default <c>.fsmile</c>).</item>
///   <item><c>BUSDRIVER_MENU_BG_TIME</c> — camera clock used for the capture (seconds).</item>
/// </list>
/// </summary>
public partial class MenuBackgroundTestScene : Control {
    MenuBackgroundView? _view;
    int _checks;
    int _failures;

    public override void _Ready() {
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);

        _view = new MenuBackgroundView { Name = MenuBackgroundView.NodeName };
        AddChild(_view);

        if (OS.GetEnvironment("BUSDRIVER_MENU_BG_SELFTEST") == "1") {
            _ = RunSelfTestAsync();
        } else {
            _ = RunPreviewAsync();
        }
    }

    // ---------------------------------------------------------------------------------------------
    // self test
    // ---------------------------------------------------------------------------------------------
    async Task RunSelfTestAsync() {
        _checks = 0;
        _failures = 0;

        bool loaded = await WaitForReadyAsync(TimeSpan.FromSeconds(90));
        MenuBackgroundView view = _view!;
        Check(loaded && view.IsMapLoaded, $"ui.mbd 全量加载（{view.LastError}）");

        MenuSceneCatalog? catalog = view.Catalog;
        Check(catalog != null && catalog.Scenes.Count == 18,
            $"scenes.sii = 18 场景（实际 {catalog?.Scenes.Count}）");
        Check(catalog != null && catalog.Errors.Count == 0, "scenes.sii 无解析错误");
        Check(catalog != null && catalog.PlayableScenes.Count > 0, "存在可播放场景");

        Check(view.ChunkManager != null && view.ChunkManager.TotalOriginCount > 0,
            $"ui.mbd origin 数 > 0（实际 {view.ChunkManager?.TotalOriginCount}）");
        Check(view.ChunkManager != null
              && view.ChunkManager.LoadedChunkCount == view.ChunkManager.TotalChunkCount,
            $"全部区块已加载（{view.ChunkManager?.LoadedChunkCount}/{view.ChunkManager?.TotalChunkCount}）");
        Check(view.MapRoot != null && view.MapRoot.GetChildCount() > 0,
            $"MapRoot 有子节点（{view.MapRoot?.GetChildCount()}）");

        MenuSceneDefinition? smile = view.FindScene(MenuBackgroundView.DefaultSceneUnit);
        Check(smile != null, $"默认场景 {MenuBackgroundView.DefaultSceneUnit} 存在");
        if (smile != null) {
            view.ApplyScene(smile);

            WorldEnvironment? environment = view.WorldRoot?.GetNodeOrNull<WorldEnvironment>(
                EnvironmentLighting.WorldEnvironmentNodeName);
            Check(environment?.Environment != null, "WorldEnvironment 已创建且带 Environment");
            Check(view.WorldRoot?.GetNodeOrNull<DirectionalLight3D>(EnvironmentLighting.SunNodeName) != null,
                "Sun（方向光）已创建");
            Check(Mathf.Abs(view.Config.FollowOffset.Z + 9f) < 0.5f,
                $"背景配置已读取（follow offset z={view.Config.FollowOffset.Z:F1}）");
            Check(view.Config.SceneLighting, "配置默认使用场景光照");

            MenuSceneDefinition scene = smile;
            MenuCameraPose expectedStart = MenuCameraTrack.Evaluate(scene, 0f);
            Camera3D camera = view.CameraRig!;
            Check(Near(camera.Position, expectedStart.Position), "t=0 相机 = 起始机位");
            Check(Near(camera.Quaternion, expectedStart.Rotation), "t=0 相机旋转 = 起始四元数");

            view.CameraRig!.SetElapsed(5f);
            MenuCameraPose expectedFive = MenuCameraTrack.Evaluate(scene, 5f);
            Check(Near(camera.Position, expectedFive.Position, 0.002f), "t=5 s 相机位置 = 插值结果");
            Check(Near(camera.Quaternion, expectedFive.Rotation, 0.002f), "t=5 s 相机旋转 = slerp 结果");

            view.CameraRig!.SetElapsed(12f);
            MenuCameraPose expectedEnd = MenuCameraTrack.Evaluate(scene, 12f);
            Check(Near(camera.Position, expectedEnd.Position, 0.002f), "t=12 s 相机到结束机位");

            view.CameraRig!.SetElapsed(0f);
            Check(Near(camera.Position, expectedStart.Position, 0.002f), "相机可复位到起点");

            MenuSceneDefinition? followScene = view.FindScene(".zfollow");
            Check(followScene != null && followScene.UseFollowCamera, "追车场景可被识别");

            RunVehicleChecks(view, scene);
            RunDirectorChecks(view);
        }

        Console.WriteLine($"MenuBackgroundTest: {_checks} checks, {_failures} failures");
        if (_failures == 0) {
            Console.WriteLine("MenuBackgroundTest PASS");
            GetTree().Quit(0);
        } else {
            Console.WriteLine("MenuBackgroundTest FAIL");
            GetTree().Quit(1);
        }
    }

    async Task<bool> WaitForReadyAsync(TimeSpan timeout) {
        var watch = Stopwatch.StartNew();
        while (!_view!.ReadyTask.IsCompleted) {
            if (watch.Elapsed > timeout) {
                return false;
            }
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }
        // Let one frame run so the viewport has a size and the camera is current.
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        return _view.ReadyTask.IsCompletedSuccessfully;
    }

    // ---------------------------------------------------------------------------------------------
    // recorded vehicle (M2)
    // ---------------------------------------------------------------------------------------------
    void RunVehicleChecks(MenuBackgroundView view, MenuSceneDefinition scene) {
        string bus = scene.FeasibleBuses.Length > 0 ? scene.FeasibleBuses[0] : "vehicle.generic1";
        RecordedVehicle? vehicle = RecordedVehicle.Spawn(bus, scene.RecordedDrivePath, view.WorldRoot!, out string error);
        Check(vehicle != null, $"录像车创建（{error}）");
        if (vehicle == null) {
            return;
        }

        Check(vehicle.Geometry.MeshInstanceCount > 0,
            $"车身网格 > 0（{vehicle.Geometry.MeshInstanceCount}）");
        Check(vehicle.Axles.Length > 0 && vehicle.Axles.Length * 2 == vehicle.GetWheelCount(),
            $"车轮数 = 轴数×2（{vehicle.GetWheelCount()}）");

        MenuPlacement initial = vehicle.Recording.InitialPlacement;
        Check(Near(vehicle.Position, initial.Position, 0.01f), "车位于 initial_placement");

        Vector3 start = vehicle.Position;
        for (int i = 0; i < 30; i++) {
            vehicle.StepOnce();
        }
        Check(vehicle.Position.DistanceTo(start) > 0.3f,
            $"30 步后位移 > 0.3 m（{vehicle.Position.DistanceTo(start):F2}）");
        Check(vehicle.HeadlightsOn, "首条 flags=1 → 前照灯点亮");
        Check(Mathf.Abs(vehicle.WheelSpinRadians) > 1e-3f, "车轮累计转角非 0");

        // The model must face the recorded travel direction (engine forward is -Z).
        var firstVelocity = new Vector3(vehicle.Recording.Entries[0].LinearVelocity.x,
            vehicle.Recording.Entries[0].LinearVelocity.y, vehicle.Recording.Entries[0].LinearVelocity.z);
        float alignment = vehicle.Forward.Dot(firstVelocity.Normalized());
        Check(alignment > 0.95f, $"车头朝向 = 行驶方向（dot={alignment:F3}）");

        int guard = 0;
        while (!vehicle.RightIndicatorOn && guard++ < vehicle.Recording.Count) {
            vehicle.StepOnce();
        }
        Check(vehicle.RightIndicatorOn, $"flags&4 → 右转向灯开（第 {guard} 条）");
        Check(vehicle.IndicatorBlinkOn, "转向灯切换瞬间处于亮点相");

        vehicle.Tick(0.6f);
        Check(!vehicle.IndicatorBlinkOn, "0.6 s 后进入熄灭相位（1 Hz）");

        guard = 0;
        while (!vehicle.BrakeLightsOn && guard++ < vehicle.Recording.Count) {
            vehicle.StepOnce();
        }
        Check(vehicle.BrakeLightsOn, $"刹车灯随 brake 输入点亮（第 {guard} 条）");

        int remaining = vehicle.Recording.Count - vehicle.Player.Cursor;
        for (int i = 0; i < remaining; i++) {
            vehicle.StepOnce();
        }
        Check(vehicle.Finished && vehicle.Player.Cursor == vehicle.Recording.Count,
            "回放走到最后一条后结束");
        Check(vehicle.Position.DistanceTo(start) > 100f,
            $"走完全程位移 > 100 m（{vehicle.Position.DistanceTo(start):F1}）");
        Check(Mathf.Abs(vehicle.Position.Y - initial.Position.y) < 8f,
            $"全程高度漂移 < 8 m（ΔY={vehicle.Position.Y - initial.Position.y:F2}）");

        Check(!vehicle.StepOnce(), "结束后不再消耗条目");
        vehicle.QueueFree();
    }

    // ---------------------------------------------------------------------------------------------
    // director loop (M3)
    // ---------------------------------------------------------------------------------------------
    void RunDirectorChecks(MenuBackgroundView view) {
        int chunksBefore = view.ChunkManager?.LoadedChunkCount ?? 0;

        view.StartDirector(2024u);
        MenuSceneDirector dir = view.Director!;
        Check(dir.CurrentPhase == MenuSceneDirector.Phase.Playing, "Director 启动进入 Playing");
        Check(dir.CurrentScene != null && dir.Vehicle != null, "Director 选中场景并生成车");

        dir.ForceScene(".fsmile", 7u);
        MenuSceneDefinition smile = dir.CurrentScene!;
        RecordedVehicle vehicle = dir.Vehicle!;
        Check(dir.CurrentPhase == MenuSceneDirector.Phase.Playing, "ForceScene 后仍在 Playing");
        Check(dir.FadeAlpha >= 0.99f, "换场初始为全黑（淡入开始）");

        dir.Tick(0.5f);
        Check(Mathf.Abs(dir.FadeAlpha - 0.5f) < 0.08f,
            $"淡入 0.5 s 后 alpha ≈ 0.5（实际 {dir.FadeAlpha:F2}）");
        dir.Tick(0.6f);
        Check(dir.FadeAlpha < 0.01f, "淡入 1 s 后完全透明");

        int guard = 0;
        while (dir.CurrentPhase == MenuSceneDirector.Phase.Playing && guard++ < 1100) {
            dir.Tick(1f / 30f);
        }
        Check(dir.CurrentPhase == MenuSceneDirector.Phase.FadingOut,
            "录像剩余 ≤ fade_out 时开始淡出（Playing→FadingOut）");
        dir.Tick(1f / 30f);
        Check(dir.FadeAlpha > 0.01f, $"淡出中 alpha 上升（{dir.FadeAlpha:F2}）");

        int transitionsBefore = dir.Transitions;
        guard = 0;
        while (dir.CurrentPhase == MenuSceneDirector.Phase.FadingOut && guard++ < 120) {
            dir.Tick(1f / 30f);
        }
        Check(dir.CurrentPhase == MenuSceneDirector.Phase.Playing, "淡出结束后开始下一个场景");
        Check(dir.Transitions == transitionsBefore + 1, "换场计数 +1");
        Check(dir.Vehicle != null && !ReferenceEquals(dir.Vehicle, vehicle), "换场后车辆实例已重建");
        Check(dir.Vehicle!.Player.Cursor < 5, "新场景从录像起点开始");

        Check(view.ChunkManager != null && view.ChunkManager.LoadedChunkCount == chunksBefore,
            "换场不重载地图（区块数不变）");
        Check(view.ActiveScene != null && view.ActiveScene.UnitName == dir.CurrentScene!.UnitName,
            "环境/机位跟随当前场景");

        // Follow camera: the chase rig keeps ~9 m behind / 3.8 m above the vehicle.
        Check(dir.ForceScene(".zfollow", 11u), "切入追车场景");
        dir.Tick(1f / 30f);
        Check(view.CameraRig!.IsFollow, "追车场景 → rig.IsFollow");
        Check(view.CameraRig.FollowCamera != null, "追车镜头来自车辆 camera_behind 单元");
        for (int i = 0; i < 30; i++) {
            dir.Tick(1f / 30f);
        }
        RecordedVehicle followVehicle = dir.Vehicle!;
        float distance = view.CameraRig.GlobalPosition.DistanceTo(followVehicle.GlobalPosition);
        Check(distance > 9f && distance < 14f, $"追车距离 = 车辆相机机位（{distance:F1} m）");
        Check(view.CameraRig.GlobalPosition.Y > followVehicle.GlobalPosition.Y + 2f,
            $"追车相机高于车（ΔY={view.CameraRig.GlobalPosition.Y - followVehicle.GlobalPosition.Y:F1}）");
        float behind = (view.CameraRig.GlobalPosition - followVehicle.GlobalPosition).Dot(followVehicle.Forward);
        Check(behind < -5f, $"镜头位于车后（前向点积 {behind:F1} m）");
        Check(dir.CurrentScene!.UnitName == ".zfollow", "当前场景 = .zfollow");
    }

    // ---------------------------------------------------------------------------------------------
    // preview / capture
    // ---------------------------------------------------------------------------------------------
    async Task RunPreviewAsync() {
        await WaitForReadyAsync(TimeSpan.FromSeconds(90));
        MenuBackgroundView view = _view!;
        string sceneKey = OS.GetEnvironment("BUSDRIVER_MENU_BG_SCENE");
        if (string.IsNullOrWhiteSpace(sceneKey)) {
            sceneKey = MenuBackgroundView.DefaultSceneUnit;
        }
        MenuSceneDefinition? scene = view.FindScene(sceneKey);
        if (scene == null) {
            GD.PushError($"MenuBackgroundTest: 找不到场景 '{sceneKey}'");
            GetTree().Quit(1);
            return;
        }
        view.ApplyScene(scene);
        view.SetFadeAlpha(0f);

        float elapsed = 0f;
        string timeText = OS.GetEnvironment("BUSDRIVER_MENU_BG_TIME");
        if (float.TryParse(timeText, out float parsedTime) && parsedTime > 0f) {
            elapsed = parsedTime;
            view.CameraRig?.SetElapsed(elapsed);
        }

        RecordedVehicle? vehicle = null;
        if (scene.FeasibleBuses.Length > 0) {
            vehicle = RecordedVehicle.Spawn(scene.FeasibleBuses[0], scene.RecordedDrivePath,
                view.WorldRoot!, out string vehicleError);
            if (vehicle == null) {
                GD.PushWarning($"MenuBackgroundTest: 录像车未创建: {vehicleError}");
            } else {
                int steps = Mathf.FloorToInt(elapsed / RecordedVehicle.StepSeconds);
                for (int i = 0; i < steps && vehicle.StepOnce(); i++) {
                }
                if (scene.UseFollowCamera) {
                    view.CameraRig?.SetFollowCamera(vehicle.CameraBehind);
                    view.CameraRig?.SetFollowTarget(vehicle);
                    view.CameraRig?.FollowTick(0f, vehicle, snap: true);
                }
            }
        }

        string capture = OS.GetEnvironment("BUSDRIVER_MENU_BG_CAPTURE");
        if (string.IsNullOrWhiteSpace(capture)) {
            return;
        }

        view.SetProcess(false);

        int frames = 30;
        string framesText = OS.GetEnvironment("BUSDRIVER_MENU_BG_FRAMES");
        if (int.TryParse(framesText, out int parsed)) {
            frames = Math.Max(1, parsed);
        }
        for (int i = 0; i < frames; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }

        Image image = GetViewport().GetTexture().GetImage();
        Error error = image.SavePng(capture);
        if (error != Error.Ok) {
            GD.PushError($"MenuBackgroundTest: 截图失败 {error} -> {capture}");
            GetTree().Quit(1);
            return;
        }
        Console.WriteLine($"MenuBackgroundTest: 截图 {capture}");
        GetTree().Quit(0);
    }

    // ---------------------------------------------------------------------------------------------
    // checks
    // ---------------------------------------------------------------------------------------------
    static bool Near(Vector3 actual, BusDriver.Core.Vec3 expected, float tolerance = 1e-3f) {
        return Mathf.Abs(actual.X - expected.x) <= tolerance
               && Mathf.Abs(actual.Y - expected.y) <= tolerance
               && Mathf.Abs(actual.Z - expected.z) <= tolerance;
    }

    static bool Near(Quaternion actual, BusDriver.Core.Vec4 expected, float tolerance = 1e-4f) {
        // Quaternions q and -q are the same rotation.
        float dot = actual.X * expected.x + actual.Y * expected.y + actual.Z * expected.z + actual.W * expected.w;
        return Mathf.Abs(Mathf.Abs(dot) - 1f) <= tolerance;
    }

    void Check(bool condition, string message) {
        _checks++;
        if (condition) {
            return;
        }
        _failures++;
        Console.WriteLine($"  FAIL: {message}");
    }
}






