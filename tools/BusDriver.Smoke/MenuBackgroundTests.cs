using System;
using System.Collections.Generic;
using System.Linq;
using BusDriver.Core;
using BusDriver.Core.fs.units;
using BusDriver.Core.Game;
using BusDriver.Core.menu;

namespace BusDriver.Smoke;

/// <summary>
/// Headless acceptance tests for the main-menu background data layer:
/// <c>/def/menu/scenes.sii</c> → <see cref="MenuSceneCatalog"/>,
/// <c>driver_recorder</c> recordings → <see cref="DriverRecording"/> /
/// <see cref="RecordedDrivePlayer"/>, the authored camera move → <see cref="MenuCameraTrack"/>,
/// and the MT19937 scene/vehicle picker → <see cref="MenuSceneSelector"/>.
///
/// <para>Uses the real shipped data (base/ or base.scs); skips with exit 0 when the game data is not
/// mounted, like the other data-dependent Smoke suites.</para>
/// </summary>
internal static class MenuBackgroundTests {
    static int _checks;
    static int _failures;

    public static int Run() {
        _checks = 0;
        _failures = 0;

        GamePaths.MountGameData();
        if (!GamePaths.Vfs.Exists(MenuSceneCatalog.ScenesPath)) {
            Console.WriteLine($"MenuBackgroundTests SKIP: {MenuSceneCatalog.ScenesPath} 未挂载");
            return 0;
        }

        MenuSceneCatalog catalog = MenuSceneCatalog.Load();
        TestCatalog(catalog);

        Dictionary<string, DriverRecording> recordings = LoadRecordings(catalog);
        TestRecordings(catalog, recordings);
        TestSmileRecording(recordings);
        TestShareRecords(catalog, recordings);
        TestPlayer(recordings);
        TestCamera(catalog, recordings);
        TestSelector(catalog);

        Console.WriteLine($"MenuBackgroundTests: {_checks} checks, {_failures} failures");
        if (_failures == 0) {
            Console.WriteLine("MenuBackgroundTests PASS");
            return 0;
        }

        Console.WriteLine("MenuBackgroundTests FAIL");
        return 1;
    }

    // ---------------------------------------------------------------------------------------------
    // Catalog
    // ---------------------------------------------------------------------------------------------
    static void TestCatalog(MenuSceneCatalog catalog) {
        Check(catalog.Scenes.Count == 18, $"scenes.sii 场景数 = 18（实际 {catalog.Scenes.Count}）");
        Check(catalog.Errors.Count == 0,
            $"scenes.sii 无字段错误（{string.Join(" | ", catalog.Errors.Take(3))}）");
        Check(catalog.Scenes.All(static s => s.IsPlayable), "所有场景都有录像与候选车");
        Check(catalog.Scenes.Select(static s => s.UnitName).Distinct().Count() == catalog.Scenes.Count,
            "场景单元名唯一");
        Check(catalog.Scenes.SequenceEqual(catalog.Scenes.OrderBy(static s => s.UnitName, StringComparer.Ordinal)),
            "目录按单元名稳定排序（可复现）");

        MenuSceneDefinition? smile = FindByRecord(catalog, "smile_record.sii");
        Check(smile != null, "存在 fulwell/smile 场景");
        if (smile != null) {
            Check(smile.FeasibleBuses.Length == 2, $"smile 候选车 = 2（实际 {smile.FeasibleBuses.Length}）");
            Check(smile.FeasibleBuses.Contains("vehicle.generic1") && smile.FeasibleBuses.Contains("vehicle.remark2"),
                "smile 候选车 = generic1 + remark2");
            Check(Near(smile.FadeInSeconds, 1f) && Near(smile.FadeOutSeconds, 1f), "smile 淡入/淡出 = 1/1 s");
            Check(Near(smile.CameraStartSeconds, 2f) && Near(smile.CameraEndSeconds, 12f), "smile 机位窗口 = 2→12 s");
            Check(Near(smile.CameraStart.Position.x, -76f) && Near(smile.CameraStart.Position.y, 44f)
                  && Near(smile.CameraStart.Position.z, -40f), "smile 起始机位 = (-76, 44, -40)");
            Check(Near(smile.CameraEnd.Position.x, -50f) && Near(smile.CameraEnd.Position.y, 32.5f)
                  && Near(smile.CameraEnd.Position.z, -36f), "smile 结束机位 = (-50, 32.5, -36)");
            Check(Near(smile.CameraStart.Rotation.w, 0.5601f, 0.001f), "smile 机位四元数 w ≈ 0.5601");
            Check(Near(smile.CameraStartFov, 90f) && Near(smile.CameraEndFov, 90f), "smile FOV 缺省 = 90/90");
            Check(!smile.UseFollowCamera, "smile 使用作者机位（非追车）");
        }

        MenuSceneDefinition? below = FindByRecord(catalog, "winter/below_record.sii");
        Check(below != null, "存在 winter/below 场景");
        if (below != null) {
            Check(below.FeasibleBuses.Length == 1 && below.FeasibleBuses[0] == "vehicle.sista2",
                "winter/below 候选车 = sista2");
            Check(Near(below.CameraStartSeconds, 10f) && Near(below.CameraEndSeconds, 30f),
                "winter/below 机位窗口 = 10→30 s");
        }

        MenuSceneDefinition[] follow = catalog.Scenes.Where(static s => s.UseFollowCamera).ToArray();
        Check(follow.Length == 6, $"追车镜头场景 = 6（实际 {follow.Length}）");
        Check(follow.All(static s => Near(s.CameraStartSeconds, 0f) && Near(s.CameraEndSeconds, 0f)),
            "追车场景没有机位时间窗");
        Check(catalog.Scenes.All(static s => s.SunIndex == s.SkyIndex), "每个场景 sun_idx == sky_idx");
        Check(catalog.Scenes.Where(static s => s.SunIndex >= 0).All(static s => s.SunIndex <= 10),
            "sun/sky 预设号在 0..10");
        Check(catalog.Scenes.All(static s => s.WeatherIndex == -1), "场景都不写 wather_idx（默认 -1）");
    }

    // ---------------------------------------------------------------------------------------------
    // Recordings
    // ---------------------------------------------------------------------------------------------
    static Dictionary<string, DriverRecording> LoadRecordings(MenuSceneCatalog catalog) {
        var recordings = new Dictionary<string, DriverRecording>(StringComparer.OrdinalIgnoreCase);
        foreach (MenuSceneDefinition scene in catalog.Scenes) {
            if (recordings.ContainsKey(scene.RecordedDrivePath)) {
                continue;
            }
            recordings[scene.RecordedDrivePath] = DriverRecording.Load(scene.RecordedDrivePath);
        }
        return recordings;
    }

    static void TestRecordings(MenuSceneCatalog catalog, Dictionary<string, DriverRecording> recordings) {
        string[] uniquePaths = catalog.Scenes.Select(static s => s.RecordedDrivePath)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        // 18 scenes reference 16 distinct recordings: station/title_record is used by both
        // station scenes, zigzag/upward_record by upfollow + upward (the on-disk
        // station/follow_record.sii is not referenced by the shipped scenes.sii).
        Check(uniquePaths.Length == 16, $"唯一录像引用 = 16（实际 {uniquePaths.Length}）");
        Check(recordings.Count == uniquePaths.Length, "全部录像加载成功");

        foreach ((string path, DriverRecording recording) in recordings) {
            Check(recording.Count > 0, $"{path}: 条目数 > 0（{recording.Count}）");
            Check(recording.Errors.Count == 0,
                $"{path}: 无字段错误（{string.Join(" | ", recording.Errors.Take(2))}）");
            Check(recording.Entries.All(static e => float.IsFinite(e.Throttle)
                                                    && float.IsFinite(e.Brake)
                                                    && float.IsFinite(e.Steering)
                                                    && float.IsFinite(e.LinearVelocity.x)
                                                    && float.IsFinite(e.AngularVelocity.x)),
                $"{path}: 采样数值有限");
            Check(recording.Entries.All(static e => e.Gear >= 0 && e.Gear <= 8), $"{path}: 挡位在 0..8");
            Check(recording.Entries.All(static e => e.Throttle >= 0f && e.Throttle <= 1.5f
                                                    && e.Brake >= 0f && e.Brake <= 1.5f),
                $"{path}: 油门/刹车在 0..1.5");
        }

        // Only declare the shape of one representative recording here; the per-file loop above
        // already proves every file parses.
        Check(recordings.Values.All(static r => r.DurationSeconds >= 15f),
            "每个录像 ≥ 15 s（菜单循环不会一闪而过）");
    }

    static void TestSmileRecording(Dictionary<string, DriverRecording> recordings) {
        DriverRecording smile = recordings.Values.First(static r => r.SourcePath.EndsWith("smile_record.sii"));
        Check(smile.Count == 1005, $"smile 条目数 = 1005（实际 {smile.Count}）");
        Check(Near(smile.InitialPlacement.Position.x, -79.55f, 0.02f)
              && Near(smile.InitialPlacement.Position.y, 29.89f, 0.02f)
              && Near(smile.InitialPlacement.Position.z, -122.87f, 0.02f),
            "smile 起始位姿 ≈ (-79.55, 29.89, -122.87)");
        Check(Near(smile.InitialPlacement.Rotation.y, 1f, 0.001f)
              && Near(smile.InitialPlacement.Rotation.w, 0f, 0.01f),
            "smile 起始朝向 ≈ 180° 偏航（y≈1, w≈0）");

        DriverRecorderEntry first = smile.Entries[0];
        Check(Near(first.LinearVelocity.x, 0.00106f, 1e-4f)
              && Near(first.LinearVelocity.y, -0.01431f, 1e-4f)
              && Near(first.LinearVelocity.z, 0.80944f, 1e-4f),
            "smile 首条线速度 = (0.0011, -0.0143, 0.8094) m/s");
        Check(first.Flags == 1, $"smile 首条 flags = 1（实际 {first.Flags}）");
        Check(smile.Entries.All(static e => e.Gear >= 1 && e.Gear <= 3), "smile 挡位在 1..3");

        float maxSpeed = smile.Entries.Max(static e => Magnitude(e.LinearVelocity));
        Check(maxSpeed > 9f && maxSpeed < 10f, $"smile 最大速度 ≈ 9.7 m/s（实际 {maxSpeed:F2}）");

        float distance = smile.Entries.Sum(e => Magnitude(e.LinearVelocity)) * DriverRecording.TickSeconds;
        Check(Near(distance, 146.4f, 3f), $"smile 33.5 s 积分里程 ≈ 146 m（实际 {distance:F1}）");
    }

    static void TestShareRecords(MenuSceneCatalog catalog, Dictionary<string, DriverRecording> recordings) {
        DriverRecording follow = recordings.Values.First(static r => r.SourcePath.EndsWith("zigzag/follow_record.sii"));
        Check(follow.Count == 2432, $"zigzag/follow 条目数 = 2432（实际 {follow.Count}）");

        MenuSceneDefinition[] upwardScenes = catalog.Scenes
            .Where(static s => s.RecordedDrivePath.EndsWith("zigzag/upward_record.sii"))
            .ToArray();
        Check(upwardScenes.Length == 2, $"upward_record 被 2 个场景共用（实际 {upwardScenes.Length}）");
        Check(upwardScenes.All(static s => s.FeasibleBuses.Length == 1), "upward 场景各 1 辆候选车");
    }

    // ---------------------------------------------------------------------------------------------
    // Player
    // ---------------------------------------------------------------------------------------------
    static void TestPlayer(Dictionary<string, DriverRecording> recordings) {
        DriverRecording smile = recordings.Values.First(static r => r.SourcePath.EndsWith("smile_record.sii"));
        var player = new RecordedDrivePlayer(smile);
        Check(Near(player.TickSeconds, 1f / 30f, 1e-7f), "回放步长 = 1/30 s");
        Check(player.Cursor == 0 && !player.Finished, "初始游标 = 0 且未结束");
        Check(Near(player.RemainingSeconds, smile.Count / 30f, 0.01f),
            "初始剩余时间 = 条目数 / 30");

        Check(player.TryPeek(out DriverRecorderEntry peeked) && ReferenceEquals(peeked, smile.Entries[0]),
            "TryPeek 返回首条且不前进");
        Check(player.Step(out DriverRecorderEntry stepped) && ReferenceEquals(stepped, smile.Entries[0]),
            "Step 返回首条");
        Check(player.Cursor == 1, "Step 后游标 = 1");
        Check(Near(player.RemainingSeconds, (smile.Count - 1) / 30f, 0.01f), "Step 后剩余时间递减一条");

        player.Reset();
        Check(player.Cursor == 0, "Reset 回到 0");

        Check(player.Advance(1f / 30f) == 1, "Advance(1/30) 消耗 1 条");
        Check(player.Advance(0f) == 0 && player.Advance(-1f) == 0 && player.Advance(float.NaN) == 0,
            "非正/NaN dt 不消耗");
        player.Reset();
        Check(player.Advance(1f) == RecordedDrivePlayer.MaxStepsPerAdvance,
            $"Advance(1 s) 被上限截断为 {RecordedDrivePlayer.MaxStepsPerAdvance} 条（防跳段）");

        player.Reset();
        int total = 0;
        for (int i = 0; i < smile.Count; i++) {
            total += player.Step(out _) ? 1 : 0;
        }
        Check(total == smile.Count && player.Finished, "走完所有条目后 Finished");
        Check(!player.TryPeek(out _) && !player.Step(out _), "结束后 TryPeek/Step 返回 false");
        Check(Near(player.RemainingSeconds, 0f), "结束后剩余时间为 0");

        player.Reset();
        Check(!player.Finished && Near(player.RemainingSeconds, smile.Count / 30f, 0.01f), "Reset 后剩余时间恢复");
    }

    // ---------------------------------------------------------------------------------------------
    // Camera
    // ---------------------------------------------------------------------------------------------
    static void TestCamera(MenuSceneCatalog catalog, Dictionary<string, DriverRecording> recordings) {
        MenuSceneDefinition smile = FindByRecord(catalog, "smile_record.sii")!;
        SiiPlacement start = smile.CameraStart;
        SiiPlacement end = smile.CameraEnd;

        Check(Near(MenuCameraTrack.Progress(-1f, 2f, 12f), 0f), "t < start → 进度 0");
        Check(Near(MenuCameraTrack.Progress(20f, 2f, 12f), 1f), "t > end → 进度 1");
        Check(Near(MenuCameraTrack.Progress(7f, 2f, 12f), 0.5f), "t = 中点 → 进度 0.5");
        Check(Near(MenuCameraTrack.Progress(5f, 5f, 5f), 0f), "零长度窗口 → 进度 0（原版行为）");
        Check(Near(MenuCameraTrack.Progress(5.1f, 5f, 5f), 1f), "越过零长度窗口 → 进度 1（原版行为）");
        Check(Near(MenuCameraTrack.Smoothstep(0.5f), 0.5f), "smoothstep(0.5) = 0.5");
        Check(Near(MenuCameraTrack.Smoothstep(0f), 0f) && Near(MenuCameraTrack.Smoothstep(1f), 1f),
            "smoothstep 端点 = 0/1");

        MenuCameraPose atStart = MenuCameraTrack.Evaluate(start, end, smile.CameraStartSeconds, 2f, 12f);
        Check(Near(atStart.Position.x, -76f) && Near(atStart.Position.y, 44f) && Near(atStart.Position.z, -40f),
            "t = start → 起始机位");

        MenuCameraPose atEnd = MenuCameraTrack.Evaluate(start, end, 12f, 2f, 12f);
        Check(Near(atEnd.Position.x, -50f) && Near(atEnd.Position.y, 32.5f) && Near(atEnd.Position.z, -36f),
            "t = end → 结束机位");

        MenuCameraPose mid = MenuCameraTrack.Evaluate(start, end, 7f, 2f, 12f);
        Check(Near(mid.Position.x, -63f) && Near(mid.Position.y, 38.25f) && Near(mid.Position.z, -38f),
            "t = 中点 → 位置 = 起终平均");

        float length = MathF.Sqrt(mid.Rotation.x * mid.Rotation.x + mid.Rotation.y * mid.Rotation.y
                                  + mid.Rotation.z * mid.Rotation.z + mid.Rotation.w * mid.Rotation.w);
        Check(Near(length, 1f, 1e-4f), "中点四元数已归一化");

        SiiPlacement identity = SiiPlacementText.Identity;
        MenuCameraPose zeroWindowAtZero = MenuCameraTrack.Evaluate(identity, identity, 0f, 0f, 0f);
        Check(Near(zeroWindowAtZero.Position.x, 0f) && Near(zeroWindowAtZero.Position.z, 0f),
            "零长度窗口 t=0 → 起点（原点）");
        MenuSceneDefinition outside = FindByRecord(catalog, "winter/outside_record.sii")!;
        MenuCameraPose zeroWindowAfter = MenuCameraTrack.Evaluate(outside, 0.1f);
        Check(Near(zeroWindowAfter.Position.x, outside.CameraEnd.Position.x, 1e-3f),
            "零长度窗口 t>0 → 直接到终点（原版行为）");

        Check(recordings.Count > 0, "相机测试已加载录像上下文");
    }

    // ---------------------------------------------------------------------------------------------
    // Selector
    // ---------------------------------------------------------------------------------------------
    static void TestSelector(MenuSceneCatalog catalog) {
        var a = new MenuSceneSelector(catalog.Scenes, 12345u);
        var b = new MenuSceneSelector(catalog.Scenes, 12345u);
        Check(a.SceneCount == catalog.PlayableScenes.Count,
            $"选择器只收可播放场景（{a.SceneCount}）");

        var sequenceA = new List<string>();
        var sequenceB = new List<string>();
        for (int i = 0; i < 8; i++) {
            MenuSceneDefinition sceneA = a.PickScene();
            sequenceA.Add(sceneA.UnitName + ":" + a.PickBus(sceneA));
            MenuSceneDefinition sceneB = b.PickScene();
            sequenceB.Add(sceneB.UnitName + ":" + b.PickBus(sceneB));
        }
        Check(sequenceA.SequenceEqual(sequenceB), "同种子 → 相同 8 次（场景+车）序列");

        var c = new MenuSceneSelector(catalog.Scenes, 98765u);
        var sequenceC = new List<string>();
        for (int i = 0; i < 8; i++) {
            MenuSceneDefinition scene = c.PickScene();
            sequenceC.Add(scene.UnitName + ":" + c.PickBus(scene));
        }
        Check(!sequenceA.SequenceEqual(sequenceC), "不同种子 → 序列不同");

        var d = new MenuSceneSelector(catalog.Scenes, 7u);
        bool busAlwaysValid = true;
        for (int i = 0; i < 200; i++) {
            MenuSceneDefinition scene = d.PickScene();
            string bus = d.PickBus(scene);
            if (!scene.FeasibleBuses.Contains(bus)) {
                busAlwaysValid = false;
                break;
            }
        }
        Check(busAlwaysValid, "200 次选车都落在该场景的 feasible_buses 内");
    }

    // ---------------------------------------------------------------------------------------------
    // helpers
    // ---------------------------------------------------------------------------------------------
    static MenuSceneDefinition? FindByRecord(MenuSceneCatalog catalog, string suffix) {
        return catalog.Scenes.FirstOrDefault(scene =>
            scene.RecordedDrivePath.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
    }

    static float Magnitude(Vec3 value) => MathF.Sqrt(value.x * value.x + value.y * value.y + value.z * value.z);

    static bool Near(float actual, float expected, float tolerance = 1e-3f) {
        return MathF.Abs(actual - expected) <= tolerance;
    }

    static void Check(bool condition, string message) {
        _checks++;
        if (condition) {
            return;
        }
        _failures++;
        Console.WriteLine($"  FAIL: {message}");
    }
}
