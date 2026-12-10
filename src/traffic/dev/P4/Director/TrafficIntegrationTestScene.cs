using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using BusDriver.Core.traffic.graph;
using BusDriver.Core.traffic.simulation;
using BusDriver.World;
using Godot;
using Vec3 = BusDriver.Core.Vec3;

namespace BusDriver.Traffic.Dev.P4.Director;

/// <summary>
/// P4 生产集成无头回归：真实地图车道图（或合成图）上的 <see cref="TrafficDirector"/> +
/// <see cref="TrafficRenderPool"/> + <see cref="TrafficPhysicsBridge"/> 端到端自检。
///
/// <para>断言（打印具体数值）：</para>
/// <list type="number">
/// <item>真实图能烘焙（lanes &gt; 0，build ms 打印），或合成图模式。</item>
/// <item>生成：若干 tick 后 <c>vehicles &gt; 0</c>、<c>spawned &gt;= 1</c>、渲染池视觉节点数 == 车辆数。</item>
/// <item>回收：玩家瞬移后旧车进入回收（<c>retired &gt;= 1</c>），消失的车视觉节点也被释放。</item>
/// <item>接管：探针刚体撞上某辆车的壳 → <c>ShellLatched</c> → Director 记为 Incident；
/// 锁存后旧的位姿命令全部返回 false（<c>RejectedOwnedCommandCount</c> 增长），
/// <c>CommandsAfterLatch == 0</c>；事故车在玩家附近保留。</item>
/// <item>性能：核 tick p95 &lt; 8 ms（32 辆）、渲染池 update p95 打印。</item>
/// <item>收尾：<c>DespawnAllVehicles</c> 后 <c>VehicleCount == 0</c>、<c>LiveRigidBodyCount == 0</c>、
/// 渲染池 active == 0。</item>
/// </list>
///
/// <para>命令：<c>godot --headless --fixed-fps 60 scenes/dev/TrafficIntegrationTest.tscn</c>。
/// 环境变量：<c>BUSDRIVER_TRAFFIC_TEST_GRAPH=real|synthetic</c>（默认 real）、
/// <c>BUSDRIVER_TRAFFIC_TEST_MAX</c>（默认 32）。输出 <c>TrafficIntegrationTest PASS/FAIL</c>，退出码 0/1。</para>
///
/// <para>退出必须用 <see cref="SceneTree.Quit(int)"/>：<c>System.Environment.Exit</c> 在 Godot 帧内会
/// 触发 CLR 断言且 shell 只看到 127。</para>
/// </summary>
public partial class TrafficIntegrationTestScene : Node3D {
    [Export] public string GraphMode = "real";
    [Export] public int MaxVehicles = 32;
    [Export] public float TickRate = 30f;
    [Export] public int TimeoutFrames = 3600;

    private readonly List<string> _failures = [];
    private int _checks;

    private Node3D _player = null!;
    private TrafficDirector _director = null!;
    private RigidBody3D? _probe;
    private WorldChunkManager? _chunks;
    private Node3D? _mapRoot;
    private Camera3D? _camera;
    private Vector3 _anchor;
    private Vector3 _anchorForward = Vector3.Forward;
    private bool _useSynthetic;

    private int _peakVehicles;
    private int _peakVisuals;
    private int _popRejectsBaseline;
    private int _popSpawnedBaseline;
    private int _popTicksBaseline;
    private string? _capturePath;
    private bool _groundDebug;
    /// <summary>朝向断言用：每辆车上一帧采样时的视觉位置（用于"视觉前向 · 实际位移方向"检查）。</summary>
    private readonly System.Collections.Generic.Dictionary<int, Vector3> _lastVisualPositions = new();
    private readonly List<int> _motionIds = new();
    private int _motionSamples;
    private float _worstMotionDot = 1f;
    private int _worstMotionId = -1;
    private bool SuppressChunkCamera;

    public override async void _Ready() {
        int exitCode;
        try {
            exitCode = await RunAsync();
        } catch (Exception e) {
            GD.PrintErr("TrafficIntegrationTest: unhandled exception: " + e);
            _failures.Add("unhandled exception: " + e.Message);
            exitCode = 1;
        }

        GD.Print(_failures.Count == 0
            ? $"TrafficIntegrationTest PASS checks={_checks}"
            : $"TrafficIntegrationTest FAIL checks={_checks} failures={_failures.Count}");
        for (int i = 0; i < _failures.Count; i++) {
            GD.PrintErr("  failure: " + _failures[i]);
        }
        GetTree().Quit(exitCode);
    }

    private async Task<int> RunAsync() {
        ParseEnvironment();
        GD.Print($"TrafficIntegrationTest: start graphMode={GraphMode} synthetic={_useSynthetic} " +
                 $"max={MaxVehicles} tickRate={TickRate}");

        _player = new Node3D { Name = "Player" };
        AddChild(_player);

        _director = new TrafficDirector {
            Name = "TrafficDirector",
            Enabled = true,
            UseSyntheticGraph = _useSynthetic,
            SyntheticSegments = 40,
            SyntheticSegmentLength = 100f,
            SyntheticSpeedLimit = 20f,
            MaxVehicles = MaxVehicles,
            TickRate = TickRate,
            SpawnsPerTick = 6,
            // 人口政策取 sim-core task-14 推荐值（与 Director 默认值一致，这里显式写出便于断言对照）。
            SpawnMinDistance = 170f,
            SpawnMaxDistance = 220f,
            DespawnDistance = 300f,
            CellSizeMeters = 200f,
            CellLimit = 8,
            PlayerVisibilityDistance = 150f,
            ShellEnterRadius = 60f,
            ShellExitRadius = 90f,
            // 比区块卸载半径（768 m）更大：测试要区分"区块该卸载"与"事故车还该保留"。
            IncidentDespawnDistance = 3000f,
            CreatePhysicsShells = true,
            Seed = 20251024,
        };
        AddChild(_director);
        Check(_director.Initialized, $"director initialized (lanes={_director.GraphLaneCount} " +
                                     $"build={_director.GraphBuildMs:F1}ms world={_director.WorldBuildMs:F1}ms)");
        if (!_director.Initialized) {
            return 1;
        }
        Check(_director.GraphLaneCount > 0, $"lane graph has lanes (count={_director.GraphLaneCount}, " +
                                            $"samples={_director.GraphSampleCount})");
        Check(_director.RenderPool is not null, "render pool created");
        Check(_director.PhysicsBridge is not null, "physics bridge created");
        // 接管保留/租约/瞬移这几段检查不能被恢复逻辑抢先执行：先把恢复延时拉到很大，
        // RunRecoveryAsync 里再降到 0.1 s 做恢复专项。
        _director.RecoverDelaySeconds = 1000f;

        PickAnchor();
        _player.GlobalPosition = _anchor;
        _director.SetPlayer(_player);
        GD.Print($"TrafficIntegrationTest: anchor=({_anchor.X:F1},{_anchor.Y:F2},{_anchor.Z:F1}) " +
                 $"forward=({_anchorForward.X:F2},{_anchorForward.Y:F2},{_anchorForward.Z:F2})");

        BuildChunkManager();
        await PrepareChunksAsync();

        // ---------------------------------------------------------------- 1) 生成
        await WaitFramesAsync(900, () => _director.VehicleCount >= Math.Min(8, MaxVehicles), "vehicles spawned");
        Check(_director.VehicleCount > 0, $"vehicles > 0 (count={_director.VehicleCount})");
        Check(_director.SpawnedTotal >= 1, $"spawned >= 1 (total={_director.SpawnedTotal})");
        Check(_director.RenderPool!.ActiveVisualCount == _director.VehicleCount,
            $"render visuals == vehicles (visuals={_director.RenderPool.ActiveVisualCount}, " +
            $"vehicles={_director.VehicleCount})");

        int badPose = CountBadPoses();
        Check(badPose == 0, $"all car poses finite and on-map (bad={badPose})");
        CheckPopulation("spawn");

        // 渲染贴合：车道采样点的 y 来自 MBD/PDD 曲线，不一定等于道路网格实际路面 y。
        await WaitForRoadSurfaceAsync();
        CheckGroundFit("spawn");
        await CheckWheelVisualsAsync("spawn");
        await SampleMotionAsync(90);
        CheckLaneAlignment("spawn");
        await CaptureTrafficAsync();
        await CaptureTrafficCloseUpAsync();

        // ---------------------------------------------------------------- 2) 性能采样
        await WaitFramesAsync(300, () => _director.TickCount >= 60, "tick warmup");
        float tickP95 = _director.GetTickP95Ms();
        float tickMean = _director.GetTickMeanMs();
        Check(tickP95 < 8f, $"traffic tick p95 < 8 ms (p95={tickP95:F3}ms mean={tickMean:F3}ms " +
                            $"ticks={_director.TickCount} vehicles={_director.VehicleCount})");
        _peakVehicles = Math.Max(_peakVehicles, _director.VehicleCount);
        _peakVisuals = Math.Max(_peakVisuals, _director.RenderPool.ActiveVisualCount);

        // ---------------------------------------------------------------- 3) 回收 + 重生：玩家瞬移
        int spawnedBefore = _director.SpawnedTotal;
        int retiredBefore = _director.RetiredTotal;
        _player.GlobalPosition = _anchor + _anchorForward * 1200f;
        await WaitFramesAsync(420, () => _director.RetiredTotal > retiredBefore, "recycle after teleport");
        Check(_director.RetiredTotal > retiredBefore,
            $"recycled cars after teleport (retired {retiredBefore}->{_director.RetiredTotal})");
        Check(_director.VehicleCount < _peakVehicles,
            $"vehicle count dropped after teleport (count={_director.VehicleCount} peak={_peakVehicles})");

        // 回到锚点街区重生（保证重生方向一定有车道，避免把测试耦合到地图边角）。
        _player.GlobalPosition = _anchor;
        await WaitFramesAsync(900, () => _director.SpawnedTotal > spawnedBefore, "respawn after teleport");
        Check(_director.SpawnedTotal > spawnedBefore,
            $"respawned after teleport (spawned {spawnedBefore}->{_director.SpawnedTotal})");
        Check(_director.RenderPool!.ActiveVisualCount == _director.VehicleCount,
            $"visuals track vehicles after churn (visuals={_director.RenderPool.ActiveVisualCount}, " +
            $"vehicles={_director.VehicleCount})");
        _peakVehicles = Math.Max(_peakVehicles, _director.VehicleCount);
        _peakVisuals = Math.Max(_peakVisuals, _director.RenderPool.ActiveVisualCount);
        CheckPopulation("respawn");

        // ---------------------------------------------------------------- 3a) 重生后的贴合复检
        // 瞬移回来的头几帧车流还在重新铺开（旧车先按距离回收、新车逐 tick 生成），
        // 等凑够若干辆再做贴合断言，否则会采样到空集。
        await WaitFramesAsync(1200, () => _director.VehicleCount >= 6, "respawned cars before ground fit");
        await WaitForRoadSurfaceAsync();
        CheckGroundFit("respawn");
        await CheckWheelVisualsAsync("respawn");
        await SampleMotionAsync(90);
        CheckLaneAlignment("respawn");
        CheckSignals("respawn");
        await CheckSignalRendererAsync("respawn");
        await CaptureSignalsAsync();

        // ---------------------------------------------------------------- 4) 物理接管
        // 壳只在玩家 60 m 内生成：先把玩家移到最近一辆车的车顶附近，让它的壳出现，再用探针撞。
        int nearest = -1;
        float nearestDistance = float.MaxValue;
        var ids = new List<int>();
        // 重生后车流逐 tick 铺开，允许等一小段时间再挑目标车（否则会挑到空集而误报）。
        for (int attempt = 0; attempt < 120 && nearest < 0; attempt++) {
            _director.FillLiveCarIds(ids);
            for (int i = 0; i < ids.Count; i++) {
                if (!_director.TryGetCarPose(ids[i], out Vector3 position, out _)) {
                    continue;
                }
                float distance = XzDistance(position, _player.GlobalPosition);
                if (distance < nearestDistance) {
                    nearestDistance = distance;
                    nearest = ids[i];
                }
            }
            if (nearest < 0) {
                await WaitFramesAsync(10, () => false, "waiting for a live car", quiet: true);
            }
        }
        Check(nearest >= 0, $"found a car to approach (nearest={nearest} distance={nearestDistance:F1}m)");
        if (nearest < 0) {
            return 1;
        }
        _director.TryGetCarPose(nearest, out Vector3 targetPosition, out _);
        _player.GlobalPosition = targetPosition;
        await WaitFramesAsync(300, () => _director.PhysicsBridge!.ActiveShellCount > 0,
            "shells spawned near player");
        Check(_director.PhysicsBridge!.ActiveShellCount > 0,
            $"physics shells active ({_director.PhysicsBridge.ActiveShellCount} shells for " +
            $"{_director.VehicleCount} cars)");
        // Stop issuing new lane poses for a few frames so the substep-interpolated shell and the
        // interpolated render pose converge on the same last target; only then is the world-space shell
        // box vs rendered AABB comparison free of the 30 Hz/60 Hz temporal offset. Extrapolation is turned
        // off for the settle window (alpha clamps to 1 instead of running past the target).
        float savedExtrapolation = _director.RenderPool!.MaxExtrapolationSeconds;
        _director.RenderPool.MaxExtrapolationSeconds = 0f;
        _director.SetProcess(false);
        await WaitFramesAsync(15, () => false, "settle shell/visual alignment", quiet: true);
        CheckShellVisualAlignment("spawn");
        _director.RenderPool.MaxExtrapolationSeconds = savedExtrapolation;
        _director.SetProcess(true);

        int target = -1;
        float targetDistance = float.MaxValue;
        _director.FillLiveCarIds(ids);
        for (int i = 0; i < ids.Count; i++) {
            if (_director.PhysicsBridge.GetShellBody(ids[i]) is null) {
                continue;
            }
            _director.TryGetCarPose(ids[i], out Vector3 position, out _);
            float distance = XzDistance(position, _player.GlobalPosition);
            if (distance < targetDistance) {
                targetDistance = distance;
                target = ids[i];
            }
        }
        Check(target >= 0, $"found a car with a physics shell (target={target}, candidates={ids.Count})");
        // 出生三步（p0-collision API）：位姿解算 → 不重叠检查 → 建壳；被拒的位姿不得留下刚体。
        GD.Print($"TrafficIntegrationTest: shellSpawn resolve={_director.ShellResolveCount} " +
                 $"resolveFail={_director.ShellResolveFailures} unclear={_director.ShellUnclearRejects} " +
                 $"ok={_director.ShellSpawnTotal} bridgeSpawned={_director.PhysicsBridge!.SpawnedShellCount}");
        Check(_director.ShellResolveCount >= 1,
            $"spawn pose resolved at least once (resolve={_director.ShellResolveCount} " +
            $"resolveFail={_director.ShellResolveFailures})");
        Check(_director.ShellSpawnTotal >= 1 && _director.PhysicsBridge.SpawnedShellCount ==
              _director.ShellSpawnTotal + _director.PhysicsBridge.RecycledShellCount,
            $"shell spawns go through the resolve+clear pipeline (ok={_director.ShellSpawnTotal} " +
            $"bridgeSpawned={_director.PhysicsBridge.SpawnedShellCount} " +
            $"recycled={_director.PhysicsBridge.RecycledShellCount})");
        if (target >= 0) {
            await RunTakeoverAsync(target);
            await RunWreckFollowAsync(target);
            await RunRecoveryAsync(target);
            await RunRolloverGiveUpAsync(target);
            await RunRecoveryAbortAsync(target);
        }

        // ---------------------------------------------------------------- 5) 收尾
        if (_probe is not null && IsInstanceValid(_probe)) {
            _probe.QueueFree();
            _probe = null;
        }
        _director.SpawnEnabled = false;
        _director.DespawnAllVehicles();
        await WaitFramesAsync(180, () => _director.VehicleCount == 0, "despawn all vehicles");
        Check(_director.VehicleCount == 0, $"all vehicles despawned (count={_director.VehicleCount})");
        await WaitFramesAsync(120, () => _director.PhysicsBridge!.LiveRigidBodyCount == 0, "shells released");
        Check(_director.PhysicsBridge!.LiveRigidBodyCount == 0,
            $"LiveRigidBodyCount == 0 after cleanup (live={_director.PhysicsBridge.LiveRigidBodyCount})");
        Check(_director.RenderPool.ActiveVisualCount == 0,
            $"render pool empty after cleanup (visuals={_director.RenderPool.ActiveVisualCount})");
        Check(_director.ActiveIncidentLeaseCount == 0 &&
              _director.IncidentLeasesReleased == _director.IncidentLeasesAcquired,
            $"incident leases all released (acquired={_director.IncidentLeasesAcquired} " +
            $"released={_director.IncidentLeasesReleased} active={_director.ActiveIncidentLeaseCount})");
        if (_chunks is not null) {
            await WaitFramesAsync(240, () => _chunks.PhysicsRegionLeaseCount == 0, "chunk leases released");
            Check(_chunks.PhysicsRegionLeaseCount == 0 && _chunks.RetainedChunkCount == 0,
                $"chunk manager has no leftover retention (leases={_chunks.PhysicsRegionLeaseCount} " +
                $"retainedChunks={_chunks.RetainedChunkCount})");
        }

        GD.Print($"TrafficIntegrationTest: peakVehicles={_peakVehicles} peakVisuals={_peakVisuals} " +
                 $"tick(mean/p95)={_director.GetTickMeanMs():F3}/{_director.GetTickP95Ms():F3}ms " +
                 $"pool(update p95)={_director.RenderPool.GetUpdateP95Ms():F3}ms");
        GD.Print("TrafficIntegrationTest: " + _director.Describe());
        _director.Shutdown();
        return _failures.Count == 0 ? 0 : 1;
    }

    private async Task RunTakeoverAsync(int target) {
        TrafficPhysicsBridge bridge = _director.PhysicsBridge!;
        TrafficPhysicsShell? shell = bridge.GetShellBody(target);
        if (shell is null) {
            Check(false, "target shell vanished");
            return;
        }
        int generation = shell.Generation;
        Vector3 shellPosition = shell.GlobalPosition;
        _director.TryGetCarInfo(target, out string vehicleName, out bool incident, out bool hasShell);
        Check(hasShell && !incident, $"target is kinematic before takeover (name={vehicleName} gen={generation} " +
                                     $"pos=({shellPosition.X:F1},{shellPosition.Y:F1},{shellPosition.Z:F1}))");

        // 探针：位于壳正上方并带向下速度，几帧内制造真实接触（Layer=Vehicle，Mask=Traffic）。
        // 注意必须先 AddChild 再写 GlobalPosition，否则 Node3D 不在树内时全局变换查询返回零，
        // 探针会掉在地图原点而永远撞不到壳。
        _probe = new RigidBody3D {
            Name = "TakeoverProbe",
            Mass = 1500f,
            CanSleep = false,
            ContactMonitor = true,
            MaxContactsReported = 8,
            ContinuousCd = true,
            CollisionLayer = WorldPhysicsLayers.Vehicle,
            CollisionMask = WorldPhysicsLayers.Traffic,
        };
        _probe.AddChild(new CollisionShape3D {
            Name = "ProbeShape",
            Shape = new BoxShape3D { Size = new Vector3(2f, 1f, 2f) },
        });
        AddChild(_probe);
        float dropHeight = Mathf.Max(shell.ShellHalfExtents.Y * 2f + 0.8f, 1.2f);
        _probe.GlobalPosition = shellPosition + new Vector3(0f, dropHeight, 0f);
        _probe.LinearVelocity = new Vector3(0f, -12f, 0f);

        int takeoverBefore = _director.TakeoverTotal;
        await WaitFramesAsync(600, () => _director.TakeoverTotal > takeoverBefore, "shell latched by probe contact");
        Check(_director.TakeoverTotal > takeoverBefore,
            $"takeover latched (takeovers {takeoverBefore}->{_director.TakeoverTotal})");
        Check(bridge.IsPhysicsOwned(target), $"bridge reports shell#{target} physics-owned");
        Check(_director.IncidentCarCount >= 1, $"director tracks incident cars (count={_director.IncidentCarCount})");
        Check(_director.CommandsAfterLatch == 0,
            $"no pose commands written after latch (CommandsAfterLatch={_director.CommandsAfterLatch})");

        // 旧命令必须全部被拒（契约：锁存后同一 generation 的命令永久失效）。
        int rejectedBefore = bridge.RejectedOwnedCommandCount;
        var stale = new TrafficPoseSnapshot(shellPosition, Quaternion.Identity, Vector3.Zero, Vector3.Zero);
        bool accepted = bridge.TryApplyPoseCommand(target, generation, stale);
        bool owned = bridge.IsPhysicsOwned(target);
        Check(!accepted && owned, $"stale pose command after latch is rejected (accepted={accepted} " +
                                  $"rejected {rejectedBefore}->{bridge.RejectedOwnedCommandCount})");
        Check(bridge.RejectedOwnedCommandCount > rejectedBefore,
            $"bridge rejected-owned counter increased ({bridge.RejectedOwnedCommandCount})");

        // 事故车保留（核侧已永久移出积分，只有 RequestDespawn 才回收）。
        int vehiclesBefore = _director.VehicleCount;
        await WaitFramesAsync(120, () => false, "incident retention window", quiet: true);
        _director.TryGetCarInfo(target, out _, out bool stillIncident, out _);
        Check(stillIncident && _director.VehicleCount >= Math.Min(vehiclesBefore, 1),
            $"incident car retained (stillIncident={stillIncident} vehicles={_director.VehicleCount})");
        if (bridge.TryGetState(target, out TrafficShellState state)) {
            Check(state.WritesAfterLatch == 0,
                $"shell wrote no pose after latch (writesAfterLatch={state.WritesAfterLatch} " +
                $"contactFrames={state.ContactFrames} latchFrame={state.LatchFrame})");
        } else {
            Check(false, "shell state unreadable after takeover");
        }

        // 视觉贴地回归（投诉"碰撞后轮胎陷到地面以下"）：壳盒来自 PMC 车体、不含轮子，落地后刚体原点
        // 沉到路面下方一个轮腔；Director 必须按探测到的地面把渲染模型抬回轮平面。翻车/悬空时壳原点
        // 高于地面，抬升量为 0——那种姿态下不做"贴地"断言。
        if (bridge.TryGetState(target, out TrafficShellState wreck) &&
            _director.RenderPool?.GetVisualTransform(target) is { } wreckVisual) {
            float upright = shell.GlobalBasis.Y.Normalized().Y;
            if (TryRaycastGround(wreck.Position + Vector3.Up * 1.5f, out Vector3 ground, out _)) {
                float visualToGround = wreckVisual.Origin.Y - ground.Y;
                if (upright > 0.9f) {
                    Check(Mathf.Abs(visualToGround) <= 0.25f,
                        $"latched wreck visual sits on the road (visualY-groundY={visualToGround:F2} m, " +
                        $"shellY={wreck.Position.Y:F2} groundY={ground.Y:F2} upright={upright:F2})");
                } else {
                    GD.Print("TrafficIntegrationTest: skip wreck grounding check " +
                             $"(wreck tipped over, upright={upright:F2})");
                }
            }
        }

        // 事故车保留租约：壳下方区块必须留在流式加载里，玩家/相机离开后也不能被卸载。
        if (_chunks is not null) {
            Check(_director.ActiveIncidentLeaseCount >= 1,
                $"incident car holds a physics-region lease (active={_director.ActiveIncidentLeaseCount} " +
                $"acquired={_director.IncidentLeasesAcquired})");
            Check(_chunks.PhysicsRegionLeaseCount >= 1 && _chunks.RetainedChunkCount >= 1,
                $"chunk manager retains the incident region (leases={_chunks.PhysicsRegionLeaseCount} " +
                $"retainedChunks={_chunks.RetainedChunkCount})");
            // 把玩家拉开 >UnloadRadius(768 m) 但 <IncidentDespawnDistance(3000 m)：
            // 普通区块照常卸载，但租约区块必须留下。
            Vector3 away = _player.GlobalPosition + new Vector3(1100f, 0f, 0f);
            _player.GlobalPosition = away;
            await WaitFramesAsync(300, () => false, "away from incident region", quiet: true);
            Check(_chunks.RetainedChunkCount >= 1,
                $"retained chunk survives camera leaving (retainedChunks={_chunks.RetainedChunkCount} " +
                $"leases={_chunks.PhysicsRegionLeaseCount} loadedChunks={_chunks.LoadedChunkCount})");
            _player.GlobalPosition = away - new Vector3(1100f, 0f, 0f);
            await WaitFramesAsync(120, () => false, "back near incident region", quiet: true);
        }
    }

    /// <summary>
    /// "A real follower brakes for the latched wreck, and drives on once the wreck is moved": keeps the
    /// physical shell of the just-latched target as the obstacle source, deterministically spawns a real
    /// car 25 m behind it, verifies it stops in front of the projected wreck, then teleports the shell
    /// sideways (the same effect as a recovery pull-away) and verifies the follower passes the old spot.
    /// The follower is despawned before the isolated recovery scenario runs.
    /// </summary>
    private async Task RunWreckFollowAsync(int target) {
        TrafficWorld? world = _director.World;
        TrafficPhysicsBridge bridge = _director.PhysicsBridge!;
        if (world is null || !world.TryGetId(target, out TrafficId targetId)
            || !world.Vehicles.TryFind(targetId, out int targetSlot)) {
            Check(false, "wreck-follow: target is no longer in the core world");
            return;
        }
        TrafficPhysicsShell? shell = bridge.GetShellBody(target);
        if (shell is null) {
            Check(false, "wreck-follow: target shell vanished");
            return;
        }

        // Spawn behind the wreck on a non-junction lane (walk back out of a connector if needed).
        int targetLane = world.Vehicles.FrontLane[targetSlot];
        float wreckFrontS = world.Vehicles.FrontS[targetSlot];
        int lane = targetLane;
        if (world.Lanes.LaneJunction[lane] >= 0) {
            int predecessor = world.Lanes.ChoosePredecessor(lane, -1);
            if (predecessor >= 0) {
                lane = predecessor;
                wreckFrontS = world.Lanes.LaneLength[predecessor] - 5f;
            }
        }
        float spawnS = Mathf.Max(12f, wreckFrontS - 25f);
        // Spawn the follower directly in the core (not as a Director-managed car): it must remain a pure
        // lane-sim vehicle so a stray physics-shell contact cannot turn the follower itself into a second
        // incident during the scenario. The wreck under test is still the real latched physical shell.
        var followerRequest = SpawnRequest.Create(lane, spawnS, 10f);
        followerRequest.Length = 4.5f;
        followerRequest.Width = 1.8f;
        followerRequest.Height = 1.5f;
        followerRequest.AllowVisible = true;
        followerRequest.SkipGapCheck = true;
        int follower = world.Spawn(in followerRequest);
        Check(follower >= 0, $"wreck-follow: spawned a real follower behind the wreck " +
                             $"(serial={follower} lane={lane} s={spawnS:F1} wreckS={wreckFrontS:F1})");
        if (follower < 0) {
            return;
        }

        await WaitFramesAsync(120, () => _director.IncidentObstacleCount >= 1,
            "wreck-follow: incident shell fed as obstacle");
        Check(_director.IncidentObstacleCount >= 1,
            $"wreck-follow: incident shell is part of the obstacle input " +
            $"(incidentObstacles={_director.IncidentObstacleCount} total={_director.LastObstacleCount})");

        int stopFrames = 0;
        int blockedFrames = 0;
        float minSpeed = float.MaxValue;
        float followerMaxFront = float.NegativeInfinity;
        for (int i = 0; i < 480; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            PumpChunks();
            if (!world.TryGetId(follower, out TrafficId followerId)
                || !world.Vehicles.TryFind(followerId, out int slot)) {
                break;
            }
            float speed = world.Vehicles.Speed[slot];
            minSpeed = Mathf.Min(minSpeed, speed);
            int followerLane = world.Vehicles.FrontLane[slot];
            if (followerLane == targetLane || followerLane == lane) {
                followerMaxFront = Mathf.Max(followerMaxFront, world.Vehicles.FrontS[slot]);
            }
            if (_director.World!.LastStats.ObstacleBlocks > 0) {
                blockedFrames++;
            }
            stopFrames = speed < 0.15f ? stopFrames + 1 : 0;
            if (stopFrames >= 20) {
                break;
            }
        }
        Check(stopFrames >= 20, $"wreck-follow: follower stopped behind the real wreck " +
                                $"(minSpeed={minSpeed:F2} m/s obstacleBlockFrames={blockedFrames})");
        Check(blockedFrames > 0, $"wreck-follow: core reported obstacle braking (frames={blockedFrames})");
        Check(followerMaxFront <= wreckFrontS + 1f,
            $"wreck-follow: follower did not drive through the wreck (frontS={followerMaxFront:F1} " +
            $"wreckFrontS={wreckFrontS:F1})");

        // Move the shell out of the way (equivalent to the recovery pull-away). Freeze it first and lift it
        // well above the road: a plain sideways teleport can land on a neighbouring car and latch a second
        // incident, which would keep the follower blocked for the wrong reason. At +40 m the projector's
        // vertical isolation drops the wreck from the lane entirely.
        Vector3 savedPosition = shell.GlobalPosition;
        Basis savedBasis = shell.GlobalBasis;
        shell.Freeze = true;
        shell.GlobalPosition = savedPosition + Vector3.Up * 40f;
        shell.LinearVelocity = Vector3.Zero;
        shell.AngularVelocity = Vector3.Zero;
        await WaitFramesAsync(60, () => false, "wreck-follow: shell lifted out of the lane", quiet: true);

        bool passedOldSpot = false;
        int lastLane = -1;
        float lastFront = float.NaN;
        float lastSpeed = float.NaN;
        for (int i = 0; i < 600 && !passedOldSpot; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            PumpChunks();
            if (!world.TryGetId(follower, out TrafficId followerId)
                || !world.Vehicles.TryFind(followerId, out int slot)) {
                break;
            }
            int followerLane = world.Vehicles.FrontLane[slot];
            float followerFront = world.Vehicles.FrontS[slot];
            lastLane = followerLane;
            lastFront = followerFront;
            lastSpeed = world.Vehicles.Speed[slot];
            passedOldSpot = (followerLane != lane && followerLane != targetLane)
                            || (followerLane == targetLane && followerFront > wreckFrontS + 1f);
        }
        GD.Print($"TrafficIntegrationTest: wreck-follow after shell move lane={lastLane} frontS={lastFront:F1} " +
                 $"v={lastSpeed:F2} targetLane={targetLane} wreckFrontS={wreckFrontS:F1} " +
                 $"passed={passedOldSpot} incidentObstacles={_director.IncidentObstacleCount}");
        _director.TryGetCarInfo(target, out _, out bool targetIncident, out bool targetShell);
        var liveIds = new List<int>();
        _director.FillLiveCarIds(liveIds);
        int incidentCars = 0;
        for (int i = 0; i < liveIds.Count; i++) {
            _director.TryGetCarInfo(liveIds[i], out _, out bool inc, out _);
            incidentCars += inc ? 1 : 0;
        }
        if (world.TryGetId(follower, out TrafficId dbgId) && world.Vehicles.TryFind(dbgId, out int dbgSlot)) {
            GD.Print($"TrafficIntegrationTest: wreck-follow follower state={world.Vehicles.State[dbgSlot]} " +
                     $"targetIncident={targetIncident} targetShell={targetShell} incidentCars={incidentCars} " +
                     $"frontLane={world.Vehicles.FrontLane[dbgSlot]} frontS={world.Vehicles.FrontS[dbgSlot]:F2} " +
                     $"intent={world.Vehicles.IntentSuccessor[dbgSlot]} " +
                     $"junctionHeld={world.Vehicles.JunctionHeld[dbgSlot]} " +
                     $"reason={(TrafficBlockReason)world.Vehicles.CandReason[dbgSlot]} " +
                     $"leaderDist={world.Vehicles.CandLeaderDist[dbgSlot]:F2} " +
                     $"leaderSerial={world.Vehicles.LeaderSerial[dbgSlot]} " +
                     $"laneJunction={world.Lanes.LaneJunction[world.Vehicles.FrontLane[dbgSlot]]} " +
                     $"candidateJunction={world.Vehicles.CandidateJunction[dbgSlot]}");
        }
        Check(passedOldSpot, "wreck-follow: follower passed the old wreck position after the shell moved");

        // Restore the shell so the following isolated recovery scenario starts from the same state.
        if (IsInstanceValid(shell)) {
            shell.GlobalPosition = savedPosition;
            shell.GlobalBasis = savedBasis;
            shell.LinearVelocity = Vector3.Zero;
            shell.AngularVelocity = Vector3.Zero;
            shell.Freeze = false;
        }
        await WaitFramesAsync(30, () => false, "wreck-follow: shell restored", quiet: true);

        if (world.TryGetId(follower, out TrafficId followerHandle)) {
            world.RequestDespawn(followerHandle);
            await WaitFramesAsync(90, () => !_director.TryGetCarInfo(follower, out _, out _, out _),
                "wreck-follow: follower despawned", quiet: true);
        }
    }

    /// <summary>
    /// 恢复行驶回归（m00897）：撞车后残骸若一段时间没被继续阻挡，Director 应把它自动驾驶回最近车道，
    /// 再经核心 rejoin 交还交通模拟、重新像普通 AI 车一样行驶。物理侧必须已退出接管
    /// （<c>TryExitPhysicsOwned</c>，见 TrafficPhysicsBridgeTestScene T11），否则车道位姿命令永远被拒。
    /// </summary>
    private async Task RunRecoveryAsync(int target) {
        TrafficPhysicsBridge bridge = _director.PhysicsBridge!;
        // 撞车探针必须离开：它压在壳上会持续产生非地面接触，恢复门槛会一直等它走开。
        if (_probe is not null && IsInstanceValid(_probe)) {
            _probe.QueueFree();
            _probe = null;
        }
        await WaitFramesAsync(10, () => false, "takeover probe removed", quiet: true);

        // Isolate the recovery scenario: keeping neighbours lets the lateral shove knock a second car into
        // an incident, which then physically blocks the target's manoeuvre (a realistic pile-up, but not
        // what this scenario asserts). Spawn is restored when the scenario ends.
        _director.SpawnEnabled = false;
        _director.DespawnVehiclesExcept(target);
        await WaitFramesAsync(120, () => _director.VehicleCount <= 1, "recovery scene isolated", quiet: true);

        // 残骸先被路面摩擦停稳（生产恢复门槛要求近静止；这里只等，不改状态）。
        int settledFrames = 0;
        for (int i = 0; i < 600 && settledFrames < 30; i++) {
            if (bridge.GetShellBody(target) is not { } body) {
                break;
            }
            Vector3 v = body.LinearVelocity;
            Vector3 w = body.AngularVelocity;
            bool quiet = new Vector2(v.X, v.Z).Length() <= _director.RecoverMaxSpeedMs + 0.5f
                         && w.Length() <= _director.RecoverMaxAngularSpeed + 0.5f;
            settledFrames = quiet ? settledFrames + 1 : 0;
            await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame);
        }

        // 把残骸横向推离车道 ≥1.2 m：只有真正偏离车道时才需要"自主机动回车道"（可能含倒车），
        // 否则恢复退化成原地 rejoin（轨迹 0 段），测试不到机动执行路径。
        if (bridge.GetShellBody(target) is { } wreckBody && _director.LaneGraph is { } graph) {
            var wreckVec = new Vec3(wreckBody.GlobalPosition.X, wreckBody.GlobalPosition.Y,
                                    wreckBody.GlobalPosition.Z);
            int wreckLane = graph.FindNearestLane(wreckVec, 60f);
            float lateralBefore = 0f;
            if (wreckLane >= 0) {
                _director.World!.Lanes.TryProject(wreckLane, wreckVec, out _, out lateralBefore, out _);
            }
            if (wreckLane >= 0 && Mathf.Abs(lateralBefore) < 1.2f) {
                Vector3 side = wreckBody.GlobalBasis.X.Normalized();
                side.Y = 0f;
                side = side.LengthSquared() > 1e-4f ? side.Normalized() : Vector3.Right;
                var shove = new RigidBody3D {
                    Name = "ShoveProbe",
                    Mass = 2500f,
                    CanSleep = false,
                    ContactMonitor = true,
                    MaxContactsReported = 8,
                    ContinuousCd = true,
                    CollisionLayer = WorldPhysicsLayers.Vehicle,
                    CollisionMask = WorldPhysicsLayers.Traffic,
                };
                shove.AddChild(new CollisionShape3D {
                    Name = "ShoveShape",
                    Shape = new BoxShape3D { Size = new Vector3(2f, 1.5f, 2f) },
                });
                AddChild(shove);
                shove.GlobalPosition = wreckBody.GlobalPosition
                                       + side * 3f + Vector3.Up * 0.6f;
                shove.LinearVelocity = -side * 9f;
                GD.Print($"TrafficIntegrationTest: shove wreck off lane (lane={wreckLane} " +
                         $"lateralBefore={lateralBefore:F2} m side=({side.X:F2},{side.Z:F2}))");
                for (int i = 0; i < 90; i++) {
                    await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame);
                    if (bridge.GetShellBody(target) is { } b) {
                        var p = new Vec3(b.GlobalPosition.X, b.GlobalPosition.Y, b.GlobalPosition.Z);
                        if (_director.World!.Lanes.TryProject(wreckLane, p, out _, out float lat, out _)
                            && Mathf.Abs(lat) > 1.2f) {
                            break;
                        }
                    }
                }
                if (IsInstanceValid(shove)) {
                    shove.QueueFree();
                }
                // 推完再等残骸重新停稳。
                settledFrames = 0;
                for (int i = 0; i < 400 && settledFrames < 30; i++) {
                    if (bridge.GetShellBody(target) is not { } body) {
                        break;
                    }
                    Vector3 v = body.LinearVelocity;
                    Vector3 w = body.AngularVelocity;
                    bool quiet = new Vector2(v.X, v.Z).Length() <= _director.RecoverMaxSpeedMs + 0.5f
                                 && w.Length() <= _director.RecoverMaxAngularSpeed + 0.5f;
                    settledFrames = quiet ? settledFrames + 1 : 0;
                    await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame);
                }
            }
        }

        // 记录扰动后残骸相对车道的横向偏移：>1.2 m 时恢复必须真的执行机动（ActiveRecoveryCount 增长），
        // 而不是原地 rejoin（轨迹 0 段）。
        float lateralAfter = 0f;
        if (bridge.GetShellBody(target) is { } afterBody && _director.LaneGraph is { } afterGraph) {
            var afterVec = new Vec3(afterBody.GlobalPosition.X, afterBody.GlobalPosition.Y,
                                    afterBody.GlobalPosition.Z);
            int afterLane = afterGraph.FindNearestLane(afterVec, 60f);
            if (afterLane >= 0) {
                _director.World!.Lanes.TryProject(afterLane, afterVec, out _, out lateralAfter, out _);
            }
        }

        // 自检不能等 4 s 生产延时：只缩短延时/清场时间，速度、直立、间距等门槛保持生产值。
        _director.RecoverDelaySeconds = 0.1f;
        _director.RecoverClearSeconds = 0.1f;
        GD.Print($"TrafficIntegrationTest: recovery armed (delay={_director.RecoverDelaySeconds:F2}s " +
                 $"settleFrames={settledFrames} planned={_director.RecoveryPlannedTotal} " +
                 $"completed={_director.RecoveryCompletedTotal} active={_director.ActiveRecoveryCount} " +
                 $"incident={_director.IncidentCarCount})");

        int maneuverBefore = _director.RecoveryManeuverSegments;
        int completedBefore = _director.RecoveryCompletedTotal;
        int maxActive = 0;
        int waitedFrames = 0;
        float minRecoveryVisualY = float.PositiveInfinity;
        bool targetRejoined = false;
        while (waitedFrames < 1800) {
            maxActive = Math.Max(maxActive, _director.ActiveRecoveryCount);
            // A rejoin is only proven when the car still exists, is no longer an incident and the
            // recovery-complete counter advanced. Just "not incident" also covers a give-up recycle.
            bool infoOk = _director.TryGetCarInfo(target, out _, out bool targetIncident, out _);
            if (infoOk && !targetIncident && _director.RecoveryCompletedTotal > completedBefore) {
                targetRejoined = true;
                break;
            }
            if (_director.ActiveRecoveryCount > 0
                && _director.RenderPool?.GetVisualTransform(target) is { } recoveryVisual) {
                minRecoveryVisualY = Mathf.Min(minRecoveryVisualY, recoveryVisual.Origin.Y);
            }
            if (_director.RecoveryGiveUpRecycles > 0) {
                break;
            }
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            PumpChunks();
            waitedFrames++;
        }
        bool completed = targetRejoined;
        Check(targetRejoined && _director.RecoveryCompletedTotal > completedBefore,
            $"recovery-complete counter advanced for the target " +
            $"(completed {completedBefore}->{_director.RecoveryCompletedTotal})");
        Check(completed, $"wreck recovered and rejoined the simulation " +
                         $"(planned={_director.RecoveryPlannedTotal} " +
                         $"planFailures={_director.RecoveryPlanFailures} " +
                         $"blockedAborts={_director.RecoveryBlockedAborts} " +
                         $"completed={_director.RecoveryCompletedTotal} " +
                         $"giveUp={_director.RecoveryGiveUpRecycles} maxActive={maxActive} " +
                         $"incidentCars={_director.IncidentCarCount} frames={waitedFrames})");
        if (!completed) {
            _director.SpawnEnabled = true;
            return;
        }
        // 高海拔恢复：bus1 道路在 ~76 m，旧规划器把采样点 y 写成 0，恢复会把残骸整段瞬移到地下。
        // 机动期间视觉 Y 必须始终留在锚点路面高程附近（合成图锚点 y=0，不做该断言）。
        if (!_useSynthetic && _anchor.Y > 20f && maxActive > 0 && float.IsFinite(minRecoveryVisualY)) {
            Check(minRecoveryVisualY > _anchor.Y - 20f,
                $"recovery manoeuvre stays at road altitude (minVisualY={minRecoveryVisualY:F2} " +
                $"anchorY={_anchor.Y:F2}, no y=0 teleport)");
        }
        Check(_director.RecoveryManeuverSegments > maneuverBefore,
            $"off-lane wreck was driven back with a planned manoeuvre " +
            $"(segments {maneuverBefore}->{_director.RecoveryManeuverSegments}, " +
            $"lateralAfter={lateralAfter:F2} m, maxActiveRecovery={maxActive})");
        Check(_director.IncidentCarCount == 0,
            $"no incident cars left after recovery (incident={_director.IncidentCarCount})");
        _director.TryGetCarInfo(target, out string name, out bool incident, out bool hasShell);
        Check(!incident && _director.VehicleCount > 0,
            $"rejoined car is a normal traffic entity again (id={target} name={name} " +
            $"incident={incident} hasShell={hasShell} vehicles={_director.VehicleCount})");
        Check(bridge.GetPhase(target) != TrafficShellPhase.PhysicsOwned,
            $"shell is back to lane control after rejoin (phase={bridge.GetPhase(target)})");

        // 交还后必须重新被交通模拟驱动：壳位姿命令重新生效，车辆重新位移。
        Vector3? startPos = bridge.GetShellBody(target)?.GlobalPosition;
        float moved = 0f;
        await WaitFramesAsync(240, () => {
            if (bridge.GetShellBody(target) is not { } body || startPos is null) {
                return false;
            }
            moved = new Vector2(body.GlobalPosition.X - startPos.Value.X,
                                body.GlobalPosition.Z - startPos.Value.Z).Length();
            return moved > 0.5f;
        }, "rejoined car drives again");
        Check(moved > 0.5f, $"rejoined car moves again (moved={moved:F2} m in ≤240 frames)");
        _director.SpawnEnabled = true;
    }

    // ------------------------------------------------------------------ recovery hardening scenarios

    /// <summary>挑一辆当前有物理壳、未事故、且不是 <paramref name="exclude"/> 的车（近玩家优先）。</summary>
    private async Task<int> PickShellTargetAsync(int exclude = -1) {
        TrafficPhysicsBridge bridge = _director.PhysicsBridge!;
        var ids = new List<int>();
        int best = -1;
        float bestDistance = float.MaxValue;
        for (int attempt = 0; attempt < 180 && best < 0; attempt++) {
            if (bridge.ActiveShellCount <= 0) {
                await WaitFramesAsync(10, () => false, "waiting for a shell", quiet: true);
                continue;
            }
            _director.FillLiveCarIds(ids);
            for (int i = 0; i < ids.Count; i++) {
                int id = ids[i];
                if (id == exclude || bridge.GetShellBody(id) is null) {
                    continue;
                }
                _director.TryGetCarInfo(id, out _, out bool incident, out _);
                if (incident) {
                    continue;
                }
                if (!_director.TryGetCarPose(id, out Vector3 position, out _)) {
                    continue;
                }
                float distance = XzDistance(position, _player.GlobalPosition);
                if (distance < bestDistance) {
                    bestDistance = distance;
                    best = id;
                }
            }
            if (best < 0) {
                await WaitFramesAsync(10, () => false, "waiting for a car with a shell", quiet: true);
            }
        }
        return best;
    }

    /// <summary>用下落探针把这辆车撞成 Incident（与 RunTakeoverAsync 相同的真实接触路径）。</summary>
    private async Task<bool> KnockIncidentAsync(int target) {
        TrafficPhysicsBridge bridge = _director.PhysicsBridge!;
        if (bridge.GetShellBody(target) is not { } shell) {
            return false;
        }
        int takeoverBefore = _director.TakeoverTotal;
        _probe = new RigidBody3D {
            Name = "ScenarioProbe",
            Mass = 1500f,
            CanSleep = false,
            ContactMonitor = true,
            MaxContactsReported = 8,
            ContinuousCd = true,
            CollisionLayer = WorldPhysicsLayers.Vehicle,
            CollisionMask = WorldPhysicsLayers.Traffic,
        };
        _probe.AddChild(new CollisionShape3D {
            Name = "ScenarioProbeShape",
            Shape = new BoxShape3D { Size = new Vector3(2f, 1f, 2f) },
        });
        AddChild(_probe);
        _probe.GlobalPosition = shell.GlobalPosition + Vector3.Up * Mathf.Max(1.2f, shell.ShellHalfExtents.Y * 2f + 0.8f);
        _probe.LinearVelocity = new Vector3(0f, -12f, 0f);
        await WaitFramesAsync(600, () => _director.TakeoverTotal > takeoverBefore, "scenario takeover");
        bool latched = _director.TakeoverTotal > takeoverBefore;
        if (_probe is not null && IsInstanceValid(_probe)) {
            _probe.QueueFree();
            _probe = null;
        }
        await WaitFramesAsync(10, () => false, "scenario probe removed", quiet: true);
        return latched;
    }

    /// <summary>等壳停稳（线速度/角速度低于恢复门槛），最多 <paramref name="maxFrames"/> 帧。</summary>
    private async Task<int> SettleShellAsync(int target, int maxFrames) {
        int quiet = 0;
        int frames = 0;
        for (; frames < maxFrames && quiet < 25; frames++) {
            if (_director.PhysicsBridge!.GetShellBody(target) is not { } body) {
                break;
            }
            Vector3 v = body.LinearVelocity;
            Vector3 w = body.AngularVelocity;
            bool quietNow = new Vector2(v.X, v.Z).Length() <= _director.RecoverMaxSpeedMs + 0.5f
                            && w.Length() <= _director.RecoverMaxAngularSpeed + 0.5f;
            quiet = quietNow ? quiet + 1 : 0;
            await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame);
        }
        return quiet;
    }

    /// <summary>把残骸横向推离车道（保证恢复需要真正的机动轨迹而不是原地 rejoin）。</summary>
    private async Task ShoveOffLaneAsync(int target) {
        if (_director.PhysicsBridge!.GetShellBody(target) is not { } body || _director.LaneGraph is not { } graph) {
            return;
        }
        var pos = new Vec3(body.GlobalPosition.X, body.GlobalPosition.Y, body.GlobalPosition.Z);
        int lane = graph.FindNearestLane(pos, 60f);
        if (lane < 0) {
            return;
        }
        _director.World!.Lanes.TryProject(lane, pos, out _, out float lateral, out _);
        if (Mathf.Abs(lateral) >= 1.2f) {
            return;
        }
        Vector3 side = body.GlobalBasis.X.Normalized();
        side.Y = 0f;
        side = side.LengthSquared() > 1e-4f ? side.Normalized() : Vector3.Right;
        body.ApplyCentralImpulse(side * (body.Mass * 7f));
        for (int i = 0; i < 120; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame);
            if (!IsInstanceValid(body)) {
                return;
            }
            var p = new Vec3(body.GlobalPosition.X, body.GlobalPosition.Y, body.GlobalPosition.Z);
            if (_director.World!.Lanes.TryProject(lane, p, out _, out float lat, out _) && Mathf.Abs(lat) > 1.2f) {
                break;
            }
        }
    }

    /// <summary>
    /// 翻车兜底回收（F4）：翻车（up.Y &lt; 0.85）以前在速度/直立门槛处提前 return，45 s 兜底永远到不了。
    /// 场景：撞成 Incident → 车身侧翻并冻结 → 缩短 RecoverGiveUpDespawnSeconds → 必须触发
    /// <c>RecoveryGiveUpRecycles</c> 且该车被移出场景（而不是永久残骸）。
    /// </summary>
    private async Task RunRolloverGiveUpAsync(int exclude) {
        // Do not let the short recovery delay left by the previous scenario plan a manoeuvre before the
        // wreck is actually rolled: a plan created while it is still upright would execute and rejoin it.
        _director.RecoverDelaySeconds = 4f;
        int target = await PickShellTargetAsync(exclude);
        Check(target >= 0, $"rollover scenario found a shell target (target={target})");
        if (target < 0) {
            return;
        }
        if (!await KnockIncidentAsync(target)) {
            Check(false, "rollover scenario could not latch the wreck");
            return;
        }
        TrafficPhysicsBridge bridge = _director.PhysicsBridge!;
        TrafficPhysicsShell? body = bridge.GetShellBody(target);
        if (body is null) {
            Check(false, "rollover scenario lost the shell");
            return;
        }
        // 侧翻 90° 并冻结：稳定保持 up.Y < 0.85，避免物理路面把车扶正。
        body.Freeze = true;
        body.GlobalRotation = new Vector3(0f, 0f, Mathf.Pi * 0.5f);
        float rolledUpY = float.NaN;
        if (bridge.TryGetState(target, out TrafficShellState rolledState)) {
            rolledUpY = (rolledState.Rotation * Vector3.Up).Y;
        }
        Check(rolledUpY < 0.85f, $"rollover wreck is on its side (up.Y={rolledUpY:F2} < 0.85)");

        float previousGiveUp = _director.RecoverGiveUpDespawnSeconds;
        _director.RecoverGiveUpDespawnSeconds = 1.5f;
        _director.RecoverDelaySeconds = 0.1f;
        int giveUpBefore = _director.RecoveryGiveUpRecycles;
        int incidentsBefore = _director.IncidentCarCount;
        await WaitFramesAsync(900, () => _director.RecoveryGiveUpRecycles > giveUpBefore, "rollover give-up recycle");
        bool tracked = _director.TryGetCarInfo(target, out _, out _, out _);
        Check(_director.RecoveryGiveUpRecycles > giveUpBefore,
            $"rollover wreck recycled by the give-up timeout " +
            $"(giveUp {giveUpBefore}->{_director.RecoveryGiveUpRecycles}, incident {incidentsBefore}->" +
            $"{_director.IncidentCarCount}, limit={_director.RecoverGiveUpDespawnSeconds:F1}s)");
        Check(!tracked && _director.IncidentCarCount < incidentsBefore,
            $"rolled wreck removed from the director (tracked={tracked} incident={_director.IncidentCarCount})");
        _director.RecoverGiveUpDespawnSeconds = previousGiveUp;
        _director.RecoverDelaySeconds = 4f;
    }

    /// <summary>
    /// 恢复中止必须切回重力接管（F2）：恢复机动前壳已 <c>ExitPhysicsOwned</c>（零重力 + 最后一条
    /// 2 m/s 机动速度）；若中止只清轨迹而不切回，残骸会永久悬浮成"零重力雕像"。场景：让恢复真的跑起来，
    /// 在路径前方放一个阻挡体迫使机动放弃，断言壳回到 <c>PhysicsOwned</c>（重力恢复、可休眠）而不是
    /// 停在零重力运动学态。
    /// </summary>
    private async Task RunRecoveryAbortAsync(int exclude) {
        const int maxAttempts = 3;
        for (int attempt = 0; attempt < maxAttempts; attempt++) {
            int target = await PickShellTargetAsync(exclude);
            Check(target >= 0, $"abort scenario found a shell target " +
                               $"(target={target}, attempt={attempt + 1}/{maxAttempts})");
            if (target < 0) {
                return;
            }
            // 清场：中止场景需要"只有这辆残骸 + 阻挡体"的干净物理环境，否则旁边车流/事故车物理接触会
            // 提前把壳重新锁存，测不到"运动学机动 → 中止 → 切回重力接管"这条路径。
            _director.SpawnEnabled = false;
            var others = new List<int>();
            _director.FillLiveCarIds(others);
            for (int i = 0; i < others.Count; i++) {
                if (others[i] == target) {
                    continue;
                }
                if (_director.World is { } abortWorld && abortWorld.TryGetId(others[i], out TrafficId otherId)) {
                    abortWorld.RequestDespawn(otherId);
                }
            }
            await WaitFramesAsync(180, () => _director.VehicleCount <= 1, "abort scenario traffic cleared", quiet: true);
            if (!await KnockIncidentAsync(target)) {
                Check(false, "abort scenario could not latch the wreck");
                return;
            }
            await ShoveOffLaneAsync(target);
            await SettleShellAsync(target, 600);

            _director.RecoverDelaySeconds = 0.1f;
            _director.RecoverClearSeconds = 0.1f;
            int waited = 0;
            while (waited < 1200 && _director.ActiveRecoveryCount < 1) {
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                PumpChunks();
                waited++;
            }
            if (_director.ActiveRecoveryCount < 1) {
                // Some spawn positions simply have no plannable manoeuvre (the planner is bounded). Retry
                // with a freshly spawned target instead of failing the whole abort assertion on the pick.
                GD.Print($"TrafficIntegrationTest: abort target {target} could not plan " +
                         $"(attempt {attempt + 1}/{maxAttempts}); retrying with another target");
                if (_director.World is { } retryWorld && retryWorld.TryGetId(target, out TrafficId retryId)) {
                    retryWorld.RequestDespawn(retryId);
                }
                await WaitFramesAsync(180, () => _director.VehicleCount == 0, "abort retry cleanup", quiet: true);
                _director.SpawnEnabled = true;
                await WaitFramesAsync(1200, () => {
                    var probeIds = new List<int>();
                    _director.FillLiveCarIds(probeIds);
                    return probeIds.Count >= 2;
                }, "abort retry respawn", quiet: true);
                continue;
            }
        TrafficPhysicsBridge bridge = _director.PhysicsBridge!;
        TrafficPhysicsShell? body = bridge.GetShellBody(target);
        if (body is null) {
            Check(false, "abort scenario lost the shell");
            return;
        }
        Vector3 wreckPos = body.GlobalPosition;
        Vector3 wreckForward = -body.GlobalBasis.Z;
        wreckForward.Y = 0f;
        wreckForward = wreckForward.LengthSquared() > 1e-4f ? wreckForward.Normalized() : Vector3.Forward;
        bool ownedWhenArmed = bridge.IsPhysicsOwned(target);

        // 在最可能挡住"回车道目标"的位置放阻挡体：优先取事故车冻结车道上的 rejoin 目标点（与
        // Director 计算轨迹终点一致），投影/帧不可用时退回前方 7.5 m。阻挡体不填充壳的当前位姿，
        // 让 IsRecoveryPoseClear 在车辆接近终点时拒绝位姿（不会靠物理接触重新锁存）。
        Vector3 blockerPosition = wreckPos + wreckForward * 7.5f + Vector3.Up * 1.5f;
        Vector3 blockerForward = wreckForward;
        if (_director.TryGetCarLanePose(target, out _, out _, out _, out int frozenLane, out _)
            && frozenLane >= 0 && _director.World is { } world
            && frozenLane < world.Lanes.LaneCount) {
            LaneTable lanes = world.Lanes;
            var shellVec = new Vec3(wreckPos.X, wreckPos.Y, wreckPos.Z);
            if (lanes.TryProject(frozenLane, shellVec, out float lateralS, out _, out _)) {
                float half = Mathf.Max(2f, body.ShellHalfExtents.Z);
                float targetS = Mathf.Clamp(lateralS, half, Mathf.Max(half, lanes.LaneLength[frozenLane] - half));
                if (lanes.TryGetFrame(frozenLane, targetS, out Vec3 goalPosition, out Vec3 goalForward)) {
                    blockerPosition = new Vector3(goalPosition.x, goalPosition.y + 1.5f, goalPosition.z);
                    blockerForward = new Vector3(goalForward.x, 0f, goalForward.z).Normalized();
                }
            }
        }
        var blocker = new StaticBody3D {
            Name = "RecoveryAbortBlocker",
            CollisionLayer = WorldPhysicsLayers.Vehicle,
            CollisionMask = 0,
        };
        blocker.AddChild(new CollisionShape3D {
            Name = "BlockerShape",
            Shape = new BoxShape3D { Size = new Vector3(5f, 3f, 8f) },
        });
        AddChild(blocker);
        blocker.GlobalPosition = blockerPosition;
        blocker.GlobalRotation = new Vector3(0f, Mathf.Atan2(blockerForward.X, blockerForward.Z), 0f);

        int abortsBefore = _director.RecoveryBlockedAborts;
        int reenterBefore = bridge.RecoveryReenterCount;
        await WaitFramesAsync(900,
            () => _director.RecoveryBlockedAborts > abortsBefore || _director.ActiveRecoveryCount < 1,
            "recovery aborted by blocker");
        bool aborted = _director.RecoveryBlockedAborts > abortsBefore;
        bool owned = bridge.IsPhysicsOwned(target);
        bool reentered = bridge.RecoveryReenterCount > reenterBefore;
        TrafficPhysicsShell? afterBody = bridge.GetShellBody(target);
        bool gravityOwned = afterBody is not null
                            && afterBody.PhysicsOwned
                            && !afterBody.CustomIntegrator
                            && Mathf.IsEqualApprox(afterBody.GravityScale, 1f)
                            && afterBody.CanSleep;
        Vector3 residualVelocity = afterBody?.LinearVelocity ?? Vector3.Zero;
        Check(aborted, $"recovery aborted when the manoeuvre path was blocked " +
                       $"(blockedAborts {abortsBefore}->{_director.RecoveryBlockedAborts})");
        // 契约：中止后必须处于"重力接管"（PhysicsOwned、默认积分器、gravity=1、可休眠），而不是停在
        // 零重力 2 m/s 的运动学态。若中止前壳已被真实接触重新锁存，它本来就在重力接管态——这里同样
        // 接受，但日志会把 reentered 区分出来；未锁存路径由 TrafficPhysicsBridgeTest T12 直接断言。
        Check(owned && gravityOwned,
            $"aborted recovery ends in physics takeover instead of hovering " +
            $"(ownedWhenArmed={ownedWhenArmed} owned={owned} reentered={reentered} " +
            $"customIntegrator={(afterBody?.CustomIntegrator.ToString() ?? "?")} " +
            $"gravity={(afterBody?.GravityScale.ToString() ?? "?")} canSleep={(afterBody?.CanSleep.ToString() ?? "?")} " +
            $"reentries={bridge.RecoveryReenterCount - reenterBefore})");
        Check(new Vector2(residualVelocity.X, residualVelocity.Z).Length() < 0.5f,
            $"residual manoeuvre speed cleared on abort (horizontal={new Vector2(residualVelocity.X, residualVelocity.Z).Length():F2} m/s)");

        if (IsInstanceValid(blocker)) {
            blocker.QueueFree();
        }
        await WaitFramesAsync(30, () => false, "abort scenario cleanup", quiet: true);
            return;
        }
        Check(false, $"recovery did not start for the abort scenario after {maxAttempts} targets");
    }

    /// <summary>
    /// 等玩家附近真的出现道路碰撞（F3 射线能打到 Road 层）：<see cref="WorldChunkManager"/> 的
    /// 区块是逐帧生成的，metadata ready ≠ 碰撞体已就绪。
    /// </summary>
    private async Task WaitForRoadSurfaceAsync() {
        int frames = 0;
        while (frames < 900) {
            PumpChunks();
            if (TryRaycastGround(_anchor, out _, out _)) {
                break;
            }
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            frames++;
        }
        GD.Print($"TrafficIntegrationTest: road collision ready under anchor after {frames} frames");
    }

    /// <summary>
    /// 渲染贴合断言：每辆可见 AI 车从车顶向下打射线到 Road（退化到 Terrain）层。
    /// <list type="bullet">
    /// <item>接地面贴合：根节点 y（模型原点 = 接地平面，轮心在 +轮半径处）与路面命中点的偏差
    /// |Δy| ≤ 0.35 m（P4 门禁），且不允许沉入路面 &gt; 0.1 m。</item>
    /// <item>车体-路面间隙：车身 PMG 不含轮子，其最低顶点本应在"轮腔"里；间隙超过轮半径 + 0.25 m
    /// 说明轮子/贴地没把空隙撑满（视觉上会飘）。</item>
    /// </list>
    /// </summary>
    private void CheckGroundFit(string phase) {
        var ids = new List<int>();
        _director.FillLiveCarIds(ids);
        int sampled = 0;
        int missing = 0;
        int sunk = 0;
        int terrainHits = 0;
        int gapTooLarge = 0;
        float maxAbs = 0f;
        float sumAbs = 0f;
        float maxDelta = float.MinValue;
        float minDelta = float.MaxValue;
        float maxBodyGap = float.MinValue;
        float minBodyGap = float.MaxValue;
        string worst = "-";
        for (int i = 0; i < ids.Count; i++) {
            int id = ids[i];
            if (!_director.TryGetCarPose(id, out Vector3 position, out _) || !IsFinite(position)) {
                continue;
            }
            if (!TryRaycastGround(position, out Vector3 hit, out bool onTerrain)) {
                missing++;
                continue;
            }
            if (onTerrain) {
                terrainHits++;
            }
            float poseDelta = position.Y - hit.Y;
            float bodyGap = position.Y + CarBottomOffset(id) - hit.Y;
            float radius = CarWheelRadius(id);
            float absolute = Mathf.Abs(poseDelta);
            if (_groundDebug) {
                _director.TryGetCarInfo(id, out string debugName, out _, out _);
                GD.Print($"TrafficGround: #{id} {debugName} poseY={position.Y:F3} modelMinY={CarBottomOffset(id):F3} " +
                         $"roadY={hit.Y:F3} terrain={onTerrain} poseDy={poseDelta:F3} bodyGap={bodyGap:F3} " +
                         $"wheelR={radius:F3}");
            }
            sampled++;
            sumAbs += absolute;
            if (absolute > maxAbs) {
                maxAbs = absolute;
                _director.TryGetCarInfo(id, out string name, out _, out _);
                worst = $"#{id} {name} poseY={position.Y:F2} road={hit.Y:F2} bodyGap={bodyGap:F2}";
            }
            maxDelta = Mathf.Max(maxDelta, poseDelta);
            minDelta = Mathf.Min(minDelta, poseDelta);
            if (poseDelta < -0.1f) {
                sunk++;
            }
            maxBodyGap = Mathf.Max(maxBodyGap, bodyGap);
            minBodyGap = Mathf.Min(minBodyGap, bodyGap);
            if (bodyGap > radius + 0.25f) {
                gapTooLarge++;
            }
        }
        float meanAbs = sampled > 0 ? sumAbs / sampled : 0f;
        Check(sampled >= 3, $"ground fit sampled >= 3 cars ({phase}: sampled={sampled} missing={missing} " +
                            $"terrain={terrainHits})");
        Check(maxAbs <= 0.35f, $"ground fit max |pose dy| <= 0.35 m ({phase}: max={maxAbs:F3}m " +
                               $"mean={meanAbs:F3}m sampled={sampled} worst={worst})");
        Check(sunk == 0, $"no car sunk below road (poseDy < -0.1 m) ({phase}: sunk={sunk} min={minDelta:F3}m)");
        Check(gapTooLarge == 0, $"body-to-road gap filled by wheels ({phase}: tooLarge={gapTooLarge} " +
                                $"bodyGap=[{minBodyGap:F3},{maxBodyGap:F3}]m)");
        GD.Print($"TrafficIntegrationTest: groundFit {phase} sampled={sampled} missing={missing} " +
                 $"terrainHits={terrainHits} poseDy(max|mean|range)=[{maxAbs:F3}|{meanAbs:F3}|" +
                 $"{minDelta:F3},{maxDelta:F3}]m bodyGap=[{minBodyGap:F3},{maxBodyGap:F3}]m " +
                 $"wheelNodes={_director.RenderPool!.WheelNodeCount}");
    }

    /// <summary>
    /// The physics shell box and the rendered body must describe the same car: read the live
    /// <see cref="TrafficPhysicsShell"/> world transform applied to the PMC box centre and the world-space
    /// AABB centre of the meshes actually rendered. A 180° X/Z mirror in the model→shell conversion moves
    /// them metres apart while every other assertion stays green. The vertical difference is the authored
    /// PMC-vs-mesh box height (up to ~0.27 m) and is reported but not part of the XZ mirror contract.
    /// </summary>
    /// <summary>
    /// The physics shell box and the rendered body must describe the same car: read the live
    /// <see cref="TrafficPhysicsShell"/> world transform applied to the PMC box centre and the world-space
    /// AABB centre of the meshes actually rendered. A 180° X/Z mirror in the model→shell conversion moves
    /// them metres apart while every other assertion stays green.
    /// <para>The 19 ambient cars align within 0.1 m in XZ (their authored PMC and mesh bounds nearly match).
    /// Drivable buses/coaches have authored PMC-vs-mesh centre offsets of up to ~0.3 m (the collision union
    /// excludes body overhangs), so they use a 0.6 m tolerance: still far below the multi-metre signature of
    /// a 180° mirror. Vertical difference is the authored box-height difference and is reported separately.</para>
    /// </summary>
    private void CheckShellVisualAlignment(string phase) {
        var ids = new List<int>();
        _director.FillLiveCarIds(ids);
        TrafficRenderPool pool = _director.RenderPool!;
        int sampled = 0;
        int carSampled = 0;
        int busSampled = 0;
        float worst = 0f;
        float worstCar = 0f;
        float worstBus = 0f;
        float worstVertical = 0f;
        float worst3d = 0f;
        string worstDetail = "";
        for (int i = 0; i < ids.Count && sampled < 8; i++) {
            int id = ids[i];
            if (!_director.TryGetCarShellBoxCenter(id, out Vector3 shellCenter)
                || !_director.TryGetCarVisualBodyCenter(id, out Vector3 bodyCenter)) {
                continue;
            }
            sampled++;
            _director.TryGetCarInfo(id, out string name, out _, out _);
            bool driveable = pool.Models.TryGetValue(name, out TrafficModelInfo? asset)
                             && asset.IsDriveable;
            float planar = new Vector2(shellCenter.X - bodyCenter.X, shellCenter.Z - bodyCenter.Z).Length();
            float vertical = Mathf.Abs(shellCenter.Y - bodyCenter.Y);
            float three = (shellCenter - bodyCenter).Length();
            if (driveable) {
                busSampled++;
                worstBus = Mathf.Max(worstBus, planar);
            } else {
                carSampled++;
                worstCar = Mathf.Max(worstCar, planar);
            }
            if (planar > worst) {
                worst = planar;
                worstVertical = vertical;
                worst3d = three;
                worstDetail = $"#{id} {name} driveable={driveable} " +
                              $"shell=({shellCenter.X:F2},{shellCenter.Y:F2},{shellCenter.Z:F2}) " +
                              $"body=({bodyCenter.X:F2},{bodyCenter.Y:F2},{bodyCenter.Z:F2}) " +
                              $"vertical={vertical:F3}m";
            }
        }
        Check(sampled >= 3, $"shell/visual alignment sampled >= 3 cars ({phase}: sampled={sampled})");
        Check(carSampled == 0 || worstCar < 0.1f,
            $"ambient car shell world centre matches rendered body world AABB centre in XZ " +
            $"(phase={phase} carSampled={carSampled} worst={worstCar:F3}m {worstDetail})");
        Check(busSampled == 0 || worstBus < 0.6f,
            $"drivable bus shell world centre matches rendered body world AABB centre in XZ " +
            $"(phase={phase} busSampled={busSampled} worst={worstBus:F3}m, authored bounds offset <=~0.3m " +
            $"{worstDetail})");
        GD.Print($"TrafficIntegrationTest: shellVisual {phase} sampled={sampled} car={carSampled}/{worstCar:F3}m " +
                 $"bus={busSampled}/{worstBus:F3}m worstXZ={worst:F3}m release-worstVertical={worstVertical:F3}m " +
                 $"release-worst3d={worst3d:F3}m {worstDetail}");
    }

    /// <summary>
    /// 车轮回归：高模车体不含轮子，必须按 <c>!desc.sii</c> 的 <c>wheel_f</c>/<c>wheel_r</c> 加载并挂上；
    /// 低模（18/19 款）自带轮子，此时额外轮子必须隐藏。断言：近档车 4 个轮子可见、轮底贴地、
    /// 前轮在车头侧（不是前后反装）、轮距与车身宽一致；中档 LOD 车不得出现第二套轮子。
    /// </summary>
    private async Task CheckWheelVisualsAsync(string phase) {
        TrafficRenderPool pool = _director.RenderPool!;
        var ids = new List<int>();

        // A) 正常分级：低模自带轮子的车在中档必须隐藏额外轮子（否则一辆车 8 个轮子）。
        int midLodCars = 0;
        int midDoubleWheels = 0;
        _director.FillLiveCarIds(ids);
        for (int i = 0; i < ids.Count; i++) {
            int id = ids[i];
            if (pool.GetTierIndex(id) != TrafficRenderPool.TierMid) {
                continue;
            }
            if (!_director.TryGetCarInfo(id, out string name, out _, out _)
                || !pool.Models.TryGetValue(name, out TrafficModelInfo? asset)
                || !asset.LowIncludesWheels) {
                continue;
            }
            midLodCars++;
            if (pool.TryGetWheelDebug(id, out bool visible, out int count, out _, out _) && visible && count > 0) {
                midDoubleWheels++;
            }
        }
        Check(midDoubleWheels == 0, $"LOD cars hide the extra wheels ({phase}: midLod={midLodCars} " +
                                    $"doubleWheels={midDoubleWheels})");

        // B) 近档（高模）必须显示 4 个由 wheel_f/wheel_r 加载的轮子，且位置正确。
        // 车流正常生成在玩家 170–220 m 外（中档），所以临时强制近档来覆盖这一段代码路径。
        bool previousForce = pool.ForceNearTier;
        pool.ForceNearTier = true;
        int CountLiveNear() {
            var live = new List<int>();
            _director.FillLiveCarIds(live);
            int count = 0;
            foreach (int carId in live) {
                if (pool.GetTierIndex(carId) == TrafficRenderPool.TierNear) {
                    count++;
                }
            }
            return count;
        }
        await WaitFramesAsync(600, () => CountLiveNear() >= 3, "forcing near tier", quiet: true);
        _director.FillLiveCarIds(ids);
        int sampled = 0, missing = 0, hidden = 0, wrongCount = 0, offGround = 0, wrongEnd = 0, wrongTrack = 0;
        int defaultAxleAssets = 0;
        int wrongFacing = 0;
        float worstBottom = 0f;
        string worst = "-";
        for (int i = 0; i < ids.Count; i++) {
            int id = ids[i];
            if (pool.GetTierIndex(id) != TrafficRenderPool.TierNear) {
                continue;
            }
            if (!_director.TryGetCarInfo(id, out string name, out _, out _)
                || !pool.Models.TryGetValue(name, out TrafficModelInfo? asset)
                || !_director.TryGetCarPose(id, out Vector3 position, out Vector3 forward)) {
                continue;
            }
            if (!pool.TryGetWheelDebug(id, out bool visible, out int count, out Vector3[] centers, out float minBottom)) {
                missing++;
                continue;
            }
            sampled++;
            if (!visible) {
                hidden++;
            }
            if (count != 4) {
                wrongCount++;
            }
            float bottomDelta = Mathf.Abs(minBottom - position.Y);
            if (bottomDelta > 0.06f) {
                offGround++;
                if (bottomDelta > worstBottom) {
                    worstBottom = bottomDelta;
                    worst = $"#{id} {name}";
                }
            }
            if (centers.Length == 4) {
                float track = centers[0].DistanceTo(centers[1]);
                // 轮位来自 PMG 内的 wheel locator（资产库已解析），断言实际挂点与标记点一致。
                float expectedTrack = Mathf.Abs(asset.FrontAxleLeft.X - asset.FrontAxleRight.X);
                if (Mathf.Abs(track - expectedTrack) > 0.15f) {
                    wrongTrack++;
                }
                // 左前轮应沿行驶方向在左后轮之前（防止前/后轮装反）。
                float wheelbase = (centers[0] - centers[2]).Dot(forward);
                float expectedBase = asset.FrontAxleLeft.Z - asset.RearAxleLeft.Z;
                if (Mathf.Abs(wheelbase - expectedBase) > 0.3f) {
                    wrongEnd++;
                }
                if (asset.AxlePositionsAreDefaults) {
                    defaultAxleAssets++;
                }
                // 轮子模型的外侧面朝模型空间 +X：每个轮子的世界 +X 轴必须指向车外（防止内外侧再翻反）。
                if (pool.TryGetWheelAxes(id, out Vector3[] wheelAxes)
                    && pool.GetVisualTransform(id) is { } carTransform) {
                    for (int w = 0; w < centers.Length; w++) {
                        Vector3 local = carTransform.Basis.Inverse() * (centers[w] - carTransform.Origin);
                        float sideSign = Mathf.Sign(local.X);
                        if (sideSign == 0f) {
                            continue;
                        }
                        Vector3 outward = (carTransform.Basis * new Vector3(sideSign, 0f, 0f)).Normalized();
                        if (wheelAxes[w].Dot(outward) < 0.9f) {
                            wrongFacing++;
                        }
                    }
                }
            }
        }
        // 车轮滚动：取几辆在动的近档车，采样 2 帧，断言 ①转角增量 = 位移/轮半径；②方向与前进一致
        // （前进 → holder-X 正转角）；③由世界旋转差算出的角速度轴指向渲染根 -X（物理左），
        // 与"轮子顶部朝车头滚"一致（这一条能抓住把旋转轴装反的回归）。
        int spinSampled = 0, spinWrongDirection = 0, spinWrongMagnitude = 0, spinWrongAxis = 0;
        float spinWorstError = 0f;
        for (int attempt = 0; attempt < 120 && spinSampled < 3; attempt++) {
            int spinId = -1;
            _director.FillLiveCarIds(ids);
            for (int i = 0; i < ids.Count; i++) {
                int carId = ids[i];
                if (pool.GetTierIndex(carId) == TrafficRenderPool.TierNear
                    && pool.TryGetWheelSpin(carId, out _, out _)) {
                    spinId = carId;
                    break;
                }
            }
            if (spinId < 0
                || !_director.TryGetCarInfo(spinId, out string spinName, out _, out _)
                || !pool.Models.TryGetValue(spinName, out TrafficModelInfo? spinAsset)
                || !pool.TryGetWheelSpin(spinId, out float angle0, out _)
                || !pool.TryGetWheelRotations(spinId, out Quaternion[] rotation0)
                || !_director.TryGetCarPose(spinId, out Vector3 spinPos0, out _)
                || pool.GetVisualTransform(spinId) is not { } carTransform0) {
                await WaitFramesAsync(2, () => false, "wheel spin candidate", quiet: true);
                continue;
            }
            await WaitFramesAsync(2, () => false, "wheel spin sample", quiet: true);
            if (!pool.TryGetWheelSpin(spinId, out float angle1, out _)
                || !pool.TryGetWheelRotations(spinId, out Quaternion[] rotation1)
                || !_director.TryGetCarPose(spinId, out Vector3 spinPos1, out Vector3 spinForward)) {
                continue;
            }
            float moved = (spinPos1 - spinPos0).Dot(spinForward);
            if (Mathf.Abs(moved) < 0.05f) {
                continue; // 停着的车不参与
            }
            float frontDelta = Mathf.Wrap(angle1 - angle0 + Mathf.Pi, 0f, Mathf.Tau) - Mathf.Pi;
            float expected = moved / Mathf.Max(0.05f, spinAsset.FrontWheel.Radius);
            float expectedWrapped = Mathf.Wrap(expected + Mathf.Pi, 0f, Mathf.Tau) - Mathf.Pi;
            float error = Mathf.Abs(Mathf.Wrap(frontDelta - expectedWrapped + Mathf.Pi, 0f, Mathf.Tau) - Mathf.Pi);
            spinSampled++;
            if (frontDelta * moved <= 0f) {
                spinWrongDirection++;
            }
            if (error > 0.3f) {
                spinWrongMagnitude++;
            }
            spinWorstError = Mathf.Max(spinWorstError, error);
            // 角速度轴：q_delta = q1 * q0^-1；前进时 ω 应指向渲染根 -X（= car basis 的 -X）。
            if (rotation0.Length > 0 && rotation1.Length > 0) {
                Quaternion delta = rotation1[0] * rotation0[0].Inverse();
                if (delta.W < 0f) {
                    delta = new Quaternion(-delta.X, -delta.Y, -delta.Z, -delta.W);
                }
                var axis = new Vector3(delta.X, delta.Y, delta.Z);
                if (axis.LengthSquared() > 1e-6f) {
                    axis = axis.Normalized();
                    float dot = axis.Dot(-carTransform0.Basis.X); // 渲染根 -X（物理左）
                    if (dot * Mathf.Sign(moved) <= 0f) {
                        spinWrongAxis++;
                        GD.Print($"TrafficIntegrationTest: wheel spin axis mismatch id={spinId} {spinName} " +
                                 $"frontDelta={frontDelta:F3}rad angle0={angle0:F3} angle1={angle1:F3} " +
                                 $"moved={moved:F3}m dot={dot:F3} axis=" +
                                 $"({axis.X:F2},{axis.Y:F2},{axis.Z:F2}) sign={Mathf.Sign(moved):F0} " +
                                 $"rootX0=({carTransform0.Basis.X.X:F2},{carTransform0.Basis.X.Y:F2},{carTransform0.Basis.X.Z:F2})");
                    }
                }
            }
        }
        pool.ForceNearTier = previousForce;
        await WaitFramesAsync(120, () => false, "restoring tiers", quiet: true);
        if (sampled < 3) {
            var detail = new System.Text.StringBuilder();
            _director.FillLiveCarIds(ids);
            foreach (int carId in ids) {
                _director.TryGetCarInfo(carId, out string debugName, out bool incident, out _);
                detail.Append($"#{carId}:{debugName}:tier={pool.GetTierIndex(carId)}:incident={incident} ");
            }
            GD.PrintErr($"TrafficIntegrationTest: wheel near sampling short ({phase}) live={ids.Count} " +
                        $"detail=[{detail}]");
        }
        Check(sampled >= 3, $"near-tier cars sampled for wheels ({phase}: sampled={sampled} missing={missing})");
        Check(hidden == 0 && wrongCount == 0, $"near cars show 4 loaded wheels ({phase}: hidden={hidden} " +
                                              $"wrongCount={wrongCount} visible={sampled - hidden})");
        Check(offGround == 0, $"wheel bottoms touch the road ({phase}: offGround={offGround} " +
                              $"worst={worstBottom:F3}m {worst})");
        Check(wrongEnd == 0 && wrongTrack == 0, $"wheels mounted at the right end/track ({phase}: " +
                                                $"wrongEnd={wrongEnd} wrongTrack={wrongTrack})");
        Check(defaultAxleAssets == 0, $"wheel positions come from PMG wheel locators ({phase}: " +
                                      $"defaultAssets={defaultAxleAssets} sampled={sampled})");
        Check(wrongFacing == 0, $"wheel rims face outwards ({phase}: wrongFacing={wrongFacing})");
        Check(spinSampled >= 3, $"wheel spin sampled on moving cars ({phase}: sampled={spinSampled})");
        Check(spinWrongDirection == 0 && spinWrongMagnitude == 0,
            $"wheel spin follows travel direction and distance ({phase}: wrongDirection={spinWrongDirection} " +
            $"wrongMagnitude={spinWrongMagnitude} worstError={spinWorstError:F3}rad)");
        Check(spinWrongAxis == 0, $"wheel spin axis points to the render-root -X (forward roll) " +
                                  $"({phase}: wrongAxis={spinWrongAxis})");
        GD.Print($"TrafficIntegrationTest: wheels {phase} near={sampled} missing={missing} hidden={hidden} " +
                 $"wrongCount={wrongCount} offGround={offGround} worstBottom={worstBottom:F3}m " +
                 $"wrongEnd={wrongEnd} wrongTrack={wrongTrack} defaultAxles={defaultAxleAssets} " +
                 $"wrongFacing={wrongFacing} spin(sampled={spinSampled} wrongDir={spinWrongDirection} " +
                 $"wrongMag={spinWrongMagnitude} wrongAxis={spinWrongAxis} worstError={spinWorstError:F3}rad) " +
                 $"protos={pool.WheelPrototypeBuildCount} errors={pool.WheelBuildErrors} " +
                 $"nodes={pool.WheelNodeCount} spinNodes={pool.WheelSpinNodeUpdates}");
    }

    /// <summary>
    /// 红绿灯计划/相位断言：真实图必须从 prefab PDD 生成信号计划，且同一时刻既有绿灯入口也有红灯入口
    /// （否则说明控制器没有按相位组轮转）。
    /// </summary>
    private void CheckSignals(string phase) {
        TrafficSignalController? controller = _director.SignalController;
        Check(_director.SignalPlanCount > 0,
            $"prefab signal plans baked ({phase}: plans={_director.SignalPlanCount})");
        Check(controller is not null, $"signal controller active ({phase})");
        if (controller is null) {
            return;
        }

        int allow = 0;
        int stop = 0;
        foreach (JunctionSignal signal in controller.Signals) {
            if (signal.State == JunctionSignalState.Allow) {
                allow++;
            } else {
                stop++;
            }
        }
        Check(allow > 0 && stop > 0,
            $"signal cycle shows green and red approaches ({phase}: allow={allow} stop={stop})");

        int changing = 0;
        for (int p = 0; p < controller.PlanCount; p++) {
            if (!controller.TryGetPlan(p, out TrafficSignalPlan plan) || plan.GroupCount < 2
                || plan.Lights.Length == 0) {
                continue;
            }

            float shift = controller.CycleSeconds(plan.GroupCount) / plan.GroupCount;
            TrafficLightState atGreen = controller.GetLightState(p, 0, 0f);
            TrafficLightState later = controller.GetLightState(p, 0, shift);
            if (atGreen != later) {
                changing++;
            }
        }
        Check(changing > 0, $"light colours change across phase groups ({phase}: changingPlans={changing})");
        GD.Print($"TrafficIntegrationTest: signals {phase} plans={controller.PlanCount} " +
                 $"junctions={controller.SignalCount} allow={allow} stop={stop} changingPlans={changing}");
    }

    private async Task CheckSignalRendererAsync(string phase) {
        TrafficSignalRenderer? renderer = _director.SignalRenderer;
        Check(renderer is not null, $"signal renderer created ({phase})");
        if (renderer is null) {
            return;
        }

        await WaitFramesAsync(300, () => renderer.VisibleLightCount > 0, "signal light poles visible", quiet: true);
        if (renderer.VisibleLightCount == 0 && TryFindNearestSignalLight(out Vector3 lightPosition)) {
            // 玩家位置可能离有灯路口较远：挪到最近灯杆附近，覆盖懒创建/显隐路径。
            _player.GlobalPosition = lightPosition + new Vector3(0f, 0f, 24f);
            await WaitFramesAsync(240, () => renderer.VisibleLightCount > 0, "signal lights after teleport",
                quiet: true);
        }

        Check(renderer.BuiltLightCount > 0,
            $"signal light poles built ({phase}: built={renderer.BuiltLightCount})");
        Check(renderer.VisibleLightCount > 0,
            $"signal light poles visible near player ({phase}: visible={renderer.VisibleLightCount})");
        Check(renderer.VisibleLampCount == renderer.VisibleLightCount,
            $"each visible pole shows exactly one lamp ({phase}: lamps={renderer.VisibleLampCount} " +
            $"poles={renderer.VisibleLightCount})");
        Check(renderer.BuildErrors == 0, $"signal renderer build errors = 0 ({phase}: {renderer.BuildErrors})");
        GD.Print($"TrafficIntegrationTest: signalRenderer {phase} built={renderer.BuiltLightCount} " +
                 $"visible={renderer.VisibleLightCount} lamps={renderer.VisibleLampCount} " +
                 $"errors={renderer.BuildErrors}");
    }

    private bool TryFindNearestSignalLight(out Vector3 position) {
        int plan = FindNearestLightPlan(out position);
        return plan >= 0;
    }

    /// <summary>返回离玩家最近的灯头所属的 plan 索引，并输出灯头世界坐标。</summary>
    private int FindNearestLightPlan(out Vector3 position) {
        position = Vector3.Zero;
        TrafficSignalController? controller = _director.SignalController;
        if (controller is null) {
            return -1;
        }

        Vector3 player = _player.GlobalPosition;
        float best = float.MaxValue;
        int bestPlan = -1;
        for (int p = 0; p < controller.PlanCount; p++) {
            if (!controller.TryGetPlan(p, out TrafficSignalPlan plan)) {
                continue;
            }

            for (int i = 0; i < plan.Lights.Length; i++) {
                TrafficSignalLight light = plan.Lights[i];
                var pos = new Vector3(light.Position.x, light.Position.y, light.Position.z);
                float distance = XzDistance(pos, player);
                if (distance < best) {
                    best = distance;
                    position = pos;
                    bestPlan = p;
                }
            }
        }
        return bestPlan;
    }

    /// <summary>
    /// 取证截图（非 headless）：<c>BUSDRIVER_TRAFFIC_CAPTURE_SIGNALS=&lt;png&gt;</c> 把相机对准最近的
    /// 红绿灯，验证灯杆模型 + 红/黄/绿灯头。
    /// </summary>
    private async Task CaptureSignalsAsync() {
        string path = OS.GetEnvironment("BUSDRIVER_TRAFFIC_CAPTURE_SIGNALS");
        if (string.IsNullOrWhiteSpace(path)) {
            return;
        }
        if (DisplayServer.GetName() == "headless") {
            GD.PrintErr("TrafficIntegrationTest: BUSDRIVER_TRAFFIC_CAPTURE_SIGNALS set but headless; drop --headless");
            return;
        }

        // 调试：BUSDRIVER_SIGNAL_CAPTURE_PLAN=<plan|near> 改为俯视该计划（验证灯杆/悬臂相对车道的位置）。
        string planEnv = OS.GetEnvironment("BUSDRIVER_SIGNAL_CAPTURE_PLAN");
        int planIndex = -1;
        if (!string.IsNullOrWhiteSpace(planEnv) && int.TryParse(planEnv, out int parsedPlan)) {
            planIndex = parsedPlan;
        } else if (planEnv == "near") {
            planIndex = FindNearestLightPlan(out _);
        }
        if (planIndex >= 0 && _director.SignalController is { } planController
            && planController.TryGetPlan(planIndex, out TrafficSignalPlan overheadPlan)
            && overheadPlan.Lights.Length > 0) {
            EnsureCaptureLighting();
            Camera3D overheadCamera = _camera ?? new Camera3D { Name = "CaptureCamera" };
            if (overheadCamera.GetParent() is null) {
                AddChild(overheadCamera);
            }
            SuppressChunkCamera = true;
            var centroid = Vector3.Zero;
            for (int i = 0; i < overheadPlan.Lights.Length; i++) {
                centroid += new Vector3(overheadPlan.Lights[i].Position.x, overheadPlan.Lights[i].Position.y,
                    overheadPlan.Lights[i].Position.z);
            }
            centroid /= overheadPlan.Lights.Length;
            overheadCamera.GlobalPosition = centroid + new Vector3(0f, 45f, 0f);
            overheadCamera.Fov = 60f;
            overheadCamera.Current = true;
            overheadCamera.LookAt(centroid, Vector3.Forward);
            await WaitFramesAsync(40, () => false, "signal overhead capture warmup", quiet: true);
            Image overheadImage = GetViewport().GetTexture().GetImage();
            Error overheadError = overheadImage.SavePng(path);
            GD.Print($"TRAFFIC_SIGNAL_OVERHEAD_CAPTURE path={path} error={overheadError} plan={planIndex} " +
                     $"centroid=({centroid.X:F1},{centroid.Y:F1},{centroid.Z:F1})");
            SuppressChunkCamera = false;
            return;
        }

        if (!TryFindNearestSignalLight(out Vector3 lightPosition)) {
            GD.PrintErr("TrafficIntegrationTest: signal capture skipped (no signal lights)");
            return;
        }

        TrafficSignalController controller = _director.SignalController!;
        Vector3 facing = Vector3.Back;
        bool found = false;
        for (int p = 0; p < controller.PlanCount && !found; p++) {
            if (!controller.TryGetPlan(p, out TrafficSignalPlan plan)) {
                continue;
            }

            for (int i = 0; i < plan.Lights.Length; i++) {
                TrafficSignalLight light = plan.Lights[i];
                var pos = new Vector3(light.Position.x, light.Position.y, light.Position.z);
                if (XzDistance(pos, lightPosition) < 0.01f) {
                    facing = new Vector3(light.Direction.x, 0f, light.Direction.z).Normalized();
                    found = true;
                    break;
                }
            }
        }

        EnsureCaptureLighting();
        Camera3D? camera = _camera ?? new Camera3D { Name = "CaptureCamera" };
        if (camera.GetParent() is null) {
            AddChild(camera);
        }
        SuppressChunkCamera = true;
        camera.GlobalPosition = lightPosition + facing * 16f + new Vector3(0f, 3.2f, 0f);
        camera.Fov = 55f;
        camera.Current = true;
        camera.LookAt(lightPosition + new Vector3(0f, 5.6f, 0f));
        await WaitFramesAsync(40, () => false, "signal capture warmup", quiet: true);
        Image image = GetViewport().GetTexture().GetImage();
        Error error = image.SavePng(path);
        GD.Print($"TRAFFIC_SIGNAL_CAPTURE path={path} error={error} " +
                 $"light=({lightPosition.X:F1},{lightPosition.Y:F1},{lightPosition.Z:F1})");
        SuppressChunkCamera = false;
    }

    private float CarWheelRadius(int serialId) {
        if (_director.TryGetCarInfo(serialId, out string name, out _, out _) &&
            _director.RenderPool is not null &&
            _director.RenderPool.Models.TryGetValue(name, out TrafficModelInfo? asset)) {
            float radius = asset.FrontWheel.ModelExists ? asset.FrontWheel.Radius : 0f;
            return radius > 0.05f ? radius : TrafficAssetLibrary.DefaultWheelRadius;
        }
        return TrafficAssetLibrary.DefaultWheelRadius;
    }

    private float CarBottomOffset(int serialId) {
        if (_director.TryGetCarInfo(serialId, out string name, out _, out _) &&
            _director.RenderPool is not null &&
            _director.RenderPool.Models.TryGetValue(name, out TrafficModelInfo? asset)) {
            return asset.BoundingBox.Position.Y;
        }
        return 0f;
    }

    /// <summary>从 <paramref name="point"/> 上方竖直向下打射线，命中 Road 层（退化 Terrain 层）。</summary>
    private bool TryRaycastGround(Vector3 point, out Vector3 hit, out bool onTerrain) {
        hit = default;
        onTerrain = false;
        World3D? world = GetWorld3D();
        if (world is null) {
            return false;
        }
        PhysicsDirectSpaceState3D space = world.DirectSpaceState;
        if (space is null) {
            return false;
        }
        Vector3 from = new(point.X, point.Y + 12f, point.Z);
        Vector3 to = new(point.X, point.Y - 12f, point.Z);
        if (TryIntersectRay(space, from, to, WorldPhysicsLayers.Road, out hit)) {
            return true;
        }
        if (TryIntersectRay(space, from, to, WorldPhysicsLayers.Terrain, out hit)) {
            onTerrain = true;
            return true;
        }
        return false;
    }

    private static bool TryIntersectRay(PhysicsDirectSpaceState3D space, Vector3 from, Vector3 to,
        uint mask, out Vector3 hit) {
        hit = default;
        PhysicsRayQueryParameters3D query = PhysicsRayQueryParameters3D.Create(from, to, mask);
        query.CollideWithAreas = false;
        query.CollideWithBodies = true;
        Godot.Collections.Dictionary result = space.IntersectRay(query);
        if (result.Count == 0) {
            return false;
        }
        hit = (Vector3)result["position"];
        return true;
    }

    /// <summary>
    /// 可选取证截图（非 headless）：<c>BUSDRIVER_TRAFFIC_CAPTURE=&lt;png&gt;</c>。
    /// 相机架在"最近若干辆 AI 车的质心"斜上方俯视，保证画面里有多辆车贴在路面上。
    /// </summary>
    private async Task CaptureTrafficAsync() {
        _capturePath = OS.GetEnvironment("BUSDRIVER_TRAFFIC_CAPTURE");
        if (string.IsNullOrWhiteSpace(_capturePath)) {
            return;
        }
        if (DisplayServer.GetName() == "headless") {
            GD.PrintErr("TrafficIntegrationTest: BUSDRIVER_TRAFFIC_CAPTURE is set but the run is headless; " +
                        "drop --headless to render the screenshot");
            return;
        }
        var ids = new List<int>();
        _director.FillLiveCarIds(ids);
        // 选"邻居最多"的车作种子（同一条路上成串的车），再用其 80 m 内邻居质心构图，
        // 避免相机架在空路口只拍到一辆车。
        var poses = new List<(int Id, Vector3 Position)>();
        for (int i = 0; i < ids.Count; i++) {
            if (_director.TryGetCarPose(ids[i], out Vector3 position, out _) && IsFinite(position)) {
                poses.Add((ids[i], position));
            }
        }
        int seed = -1;
        int bestNeighbours = 0;
        for (int i = 0; i < poses.Count; i++) {
            int neighbours = 0;
            for (int j = 0; j < poses.Count; j++) {
                if (i != j && XzDistance(poses[i].Position, poses[j].Position) <= 80f) {
                    neighbours++;
                }
            }
            if (neighbours > bestNeighbours) {
                bestNeighbours = neighbours;
                seed = i;
            }
        }
        if (seed < 0) {
            GD.PrintErr("TrafficIntegrationTest: capture skipped (no cars to frame)");
            return;
        }
        Vector3 centroid = Vector3.Zero;
        int counted = 0;
        for (int j = 0; j < poses.Count; j++) {
            if (XzDistance(poses[seed].Position, poses[j].Position) <= 80f) {
                centroid += poses[j].Position;
                counted++;
            }
        }
        centroid /= counted;
        var sun = new DirectionalLight3D {
            Name = "CaptureSun",
            RotationDegrees = new Vector3(-50f, 30f, 0f),
            ShadowEnabled = false,
        };
        AddChild(sun);
        AddChild(new WorldEnvironment {
            Name = "CaptureEnvironment",
            Environment = new Godot.Environment {
                BackgroundMode = Godot.Environment.BGMode.Sky,
                Sky = new Sky { SkyMaterial = new ProceduralSkyMaterial() },
                AmbientLightSource = Godot.Environment.AmbientSource.Sky,
                AmbientLightEnergy = 0.9f,
            },
        });
        Camera3D? camera = _camera ?? new Camera3D { Name = "CaptureCamera" };
        if (camera.GetParent() is null) {
            AddChild(camera);
        }
        Vector3 back = (_player.GlobalPosition - centroid);
        back.Y = 0f;
        if (back.LengthSquared() < 1f) {
            back = new Vector3(0f, 0f, 1f);
        }
        back = back.Normalized();
        SuppressChunkCamera = true;
        camera.GlobalPosition = centroid + back * 20f + new Vector3(0f, 12f, 0f);
        camera.Fov = 60f;
        camera.Current = true;
        camera.LookAt(centroid + new Vector3(0f, 1.0f, 0f));
        // 取证模式：强制近档，拍"高模 + 由 !desc.sii 加载的轮子"（默认车流在 170–220 m 处只显示 LOD）。
        bool forceNear = OS.GetEnvironment("BUSDRIVER_TRAFFIC_CAPTURE_NEAR") == "1";
        if (forceNear && _director.RenderPool is not null) {
            _director.RenderPool.ForceNearTier = true;
        }
        // 让插值/材质稳定几帧再存图（fixed-fps 下 40 帧 = 0.67 s）。
        await WaitFramesAsync(40, () => false, "capture warmup", quiet: true);
        Image image = GetViewport().GetTexture().GetImage();
        Error error = image.SavePng(_capturePath);
        if (forceNear && _director.RenderPool is not null) {
            _director.RenderPool.ForceNearTier = false;
        }
        GD.Print($"TRAFFIC_CAPTURE path={_capturePath} error={error} cars={_director.VehicleCount} " +
                 $"framed={counted} camera=({camera.GlobalPosition.X:F1},{camera.GlobalPosition.Y:F1}," +
                 $"{camera.GlobalPosition.Z:F1}) centroid=({centroid.X:F1},{centroid.Y:F1},{centroid.Z:F1})");
        SuppressChunkCamera = false;
    }

    /// <summary>
    /// 低角度近景取证（非 headless）：<c>BUSDRIVER_TRAFFIC_CAPTURE_CLOSEUP=&lt;png&gt;</c>（缺省 = 主截图的 -closeup 变体）。
    /// 相机贴近路面、正对车流，能看清车头朝向（配合 <see cref="CheckLaneAlignment"/> 的数值断言）。
    /// </summary>
    private async Task CaptureTrafficCloseUpAsync() {
        string path = OS.GetEnvironment("BUSDRIVER_TRAFFIC_CAPTURE_CLOSEUP");
        if (string.IsNullOrWhiteSpace(path) && !string.IsNullOrWhiteSpace(_capturePath)) {
            path = _capturePath.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
                ? _capturePath[..^4] + "-closeup.png"
                : _capturePath + "-closeup.png";
        }
        if (string.IsNullOrWhiteSpace(path)) {
            return;
        }
        if (DisplayServer.GetName() == "headless") {
            GD.PrintErr("TrafficIntegrationTest: close-up capture is set but the run is headless; drop --headless");
            return;
        }
        var ids = new List<int>();
        var poses = new List<(int Id, Vector3 Position, Vector3 Forward)>();
        _director.FillLiveCarIds(ids);
        for (int i = 0; i < ids.Count; i++) {
            if (_director.TryGetCarPose(ids[i], out Vector3 position, out Vector3 forward) && IsFinite(position)) {
                poses.Add((ids[i], position, forward));
            }
        }
        if (poses.Count == 0) {
            GD.PrintErr("TrafficIntegrationTest: close-up capture skipped (no cars)");
            return;
        }
        // 选前后有车可拍的那辆（沿车辆前向 40 m 内有邻居），相机顺着它的车头方向看过去。
        int seed = 0;
        int best = -1;
        for (int i = 0; i < poses.Count; i++) {
            int neighbours = 0;
            for (int j = 0; j < poses.Count; j++) {
                if (i == j) {
                    continue;
                }
                Vector3 delta = poses[j].Position - poses[i].Position;
                if (delta.LengthSquared() <= 40f * 40f) {
                    neighbours++;
                }
            }
            if (neighbours > best) {
                best = neighbours;
                seed = i;
            }
        }
        Vector3 focus = poses[seed].Position;
        Vector3 heading = poses[seed].Forward;
        heading.Y = 0f;
        if (heading.LengthSquared() < 0.01f) {
            heading = Vector3.Forward;
        }
        heading = heading.Normalized();
        Vector3 side = heading.Cross(Vector3.Up).Normalized();
        if (side.LengthSquared() < 0.01f) {
            side = Vector3.Right;
        }
        // 站在车头左前方 11 m、离地 1.7 m，视线略高于车顶 → 低角度、看得清车头/车牌朝向。
        Vector3 cameraPosition = focus + heading * 11f - side * 3.5f + new Vector3(0f, 1.7f, 0f);
        EnsureCaptureLighting();
        Camera3D? camera = _camera ?? new Camera3D { Name = "CaptureCamera" };
        if (camera.GetParent() is null) {
            AddChild(camera);
        }
        SuppressChunkCamera = true;
        camera.GlobalPosition = cameraPosition;
        camera.Fov = 55f;
        camera.Current = true;
        camera.LookAt(focus + new Vector3(0f, 0.9f, 0f));
        bool forceNear = OS.GetEnvironment("BUSDRIVER_TRAFFIC_CAPTURE_NEAR") == "1";
        if (forceNear && _director.RenderPool is not null) {
            _director.RenderPool.ForceNearTier = true;
        }
        await WaitFramesAsync(40, () => false, "close-up warmup", quiet: true);
        Image image = GetViewport().GetTexture().GetImage();
        Error error = image.SavePng(path);
        if (forceNear && _director.RenderPool is not null) {
            _director.RenderPool.ForceNearTier = false;
        }
        GD.Print($"TRAFFIC_CAPTURE_CLOSEUP path={path} error={error} cars={_director.VehicleCount} " +
                 $"neighbours={best} focus=({focus.X:F1},{focus.Y:F2},{focus.Z:F1}) " +
                 $"heading=({heading.X:F2},{heading.Y:F2},{heading.Z:F2}) " +
                 $"camera=({camera.GlobalPosition.X:F1},{camera.GlobalPosition.Y:F2},{camera.GlobalPosition.Z:F1})");
        SuppressChunkCamera = false;
    }

    private void EnsureCaptureLighting() {
        if (GetNodeOrNull("CaptureSun") is null) {
            AddChild(new DirectionalLight3D {
                Name = "CaptureSun",
                RotationDegrees = new Vector3(-50f, 30f, 0f),
                ShadowEnabled = false,
            });
        }
        if (GetNodeOrNull("CaptureEnvironment") is null) {
            AddChild(new WorldEnvironment {
                Name = "CaptureEnvironment",
                Environment = new Godot.Environment {
                    BackgroundMode = Godot.Environment.BGMode.Sky,
                    Sky = new Sky { SkyMaterial = new ProceduralSkyMaterial() },
                    AmbientLightSource = Godot.Environment.AmbientSource.Sky,
                    AmbientLightEnergy = 0.9f,
                },
            });
        }
    }

    /// <summary>
    /// 人口政策断言（sim-core task-14）：视野内必须有车、壳体不得滞留在交互域外、生成拒绝计数不得失控。
    /// 数字口径：视野 = <see cref="TrafficDirector.SpawnMaxDistance"/>（policy 220 m）；交互域 = <see cref="TrafficDirector.ShellExitRadius"/>（90 m）。
    /// </summary>
    private void CheckPopulation(string phase) {
        var ids = new List<int>();
        _director.FillLiveCarIds(ids);
        Vector3 player = _player.GlobalPosition;
        int inView = 0;
        int inBand = 0;
        int driveableBuses = 0;
        foreach (int id in ids) {
            if (_director.TryGetCarInfo(id, out string carName, out _, out _)
                && _director.RenderPool!.Models.TryGetValue(carName, out TrafficModelInfo? carAsset)
                && carAsset.IsDriveable) {
                driveableBuses++;
            }
            if (!_director.TryGetCarLanePose(id, out Vector3 position, out _, out _, out _, out _)) {
                continue;
            }
            float distance = XzDistance(position, player);
            if (distance <= _director.SpawnMaxDistance) {
                inView++;
            }
            if (distance >= _director.SpawnMinDistance - 40f && distance <= _director.SpawnMaxDistance + 40f) {
                inBand++;
            }
        }
        Check(inView > 0, $"population {phase}: cars inside view radius ({phase}: inView={inView} " +
                          $"vehicles={ids.Count} viewRadius={_director.SpawnMaxDistance:F0}m)");
        // The drivable buses (/vehicle/driveable/*/!desc.sii) must actually enter the ambient traffic,
        // not just parse in the asset library.
        if (phase == "spawn" || driveableBuses > 0) {
            Check(driveableBuses > 0, $"population {phase}: drivable buses participate in traffic " +
                                      $"(driveable={driveableBuses}/{ids.Count})");
        }

        // 壳体只应存在于交互域附近（进入 60 m / 退出 90 m），不能挂在生成带外沿之外。
        int strayShells = 0;
        int shells = 0;
        float worstShellDistance = 0f;
        foreach (int id in _director.PhysicsBridge!.ShellIds) {
            TrafficPhysicsShell? shell = _director.PhysicsBridge.GetShell(id);
            if (shell is null || !IsInstanceValid(shell)) {
                continue;
            }
            shells++;
            float distance = XzDistance(shell.GlobalPosition, player);
            worstShellDistance = Math.Max(worstShellDistance, distance);
            if (distance > _director.ShellExitRadius + 20f) {
                strayShells++;
            }
        }
        Check(strayShells == 0, $"population {phase}: no shell outside interaction domain ({phase}: stray={strayShells} " +
                                $"shells={shells} worst={worstShellDistance:F1}m exitRadius={_director.ShellExitRadius:F0}m)");

        // 拒绝计数：SpawnMinDistance(170) > PlayerVisibilityDistance(150)，"视野内生成"应严格为 0。
        Check(_director.SpawnRejectsVisible == 0,
            $"population {phase}: no visible-range spawn rejections (visible={_director.SpawnRejectsVisible}, " +
            $"minDistance={_director.SpawnMinDistance:F0}m > visibility={_director.PlayerVisibilityDistance:F0}m)");
        // 拒绝速率：窗口内 delta / tick 必须有界（lane 已占、cell 已满是"饱和"的正常拒绝，但不能失控）。
        int rejects = _director.SpawnRejectsNoSpace + _director.SpawnRejectsSpacing
                      + _director.SpawnRejectsLaneOccupied + _director.SpawnRejectsCellLimit;
        int spawned = _director.SpawnedTotal;
        int ticks = _director.TickCount;
        int rejectsDelta = rejects - _popRejectsBaseline;
        int spawnedDelta = spawned - _popSpawnedBaseline;
        int ticksDelta = ticks - _popTicksBaseline;
        _popRejectsBaseline = rejects;
        _popSpawnedBaseline = spawned;
        _popTicksBaseline = ticks;
        float rejectsPerTick = ticksDelta > 0 ? (float)rejectsDelta / ticksDelta : 0f;
        Check(rejectsPerTick < 500f,
            $"population {phase}: spawn reject rate bounded (rejects/tick={rejectsPerTick:F1} " +
            $"delta={rejectsDelta} ticks={ticksDelta} spawnedDelta={spawnedDelta} " +
            $"laneOccupied={_director.SpawnRejectsLaneOccupied} cellLimit={_director.SpawnRejectsCellLimit})");
        Check(_director.SpawnRejectsNoSpace == 0,
            $"population {phase}: no core geometry spawn rejections (noSpace={_director.SpawnRejectsNoSpace})");
        GD.Print($"population {phase}: inView={inView} inBand={inBand} vehicles={ids.Count} " +
                 $"shells={shells} strayShells={strayShells}");
    }

    /// <summary>
    /// 朝向硬断言（比截图硬）：把"渲染出来的车身"前向（车身节点局部 **-Z**，SCS 模型 -Z 即车头）与核心侧
    /// lane Forward 对比；再用两轮采样之间的**实际位移方向**与视觉前向点积，直接证明车不是倒着开。
    /// 同时统计同路段对向车的 yaw 差（应≈180°），以及车与车之间的纵向/横向间距（运动学壳不得重叠）。
    /// </summary>
    private void CheckLaneAlignment(string phase) {
        var ids = new List<int>();
        _director.FillLiveCarIds(ids);
        int sampled = 0;
        int missingLane = 0;
        int missingVisual = 0;
        float worstAngle = 0f;
        float worstRootAngle = 0f;
        int worstId = -1;
        int opposingPairs = 0;
        float worstOpposingDeviation = 0f;
        int spacingViolations = 0;
        float minLongitudinal = float.MaxValue;
        float minLateral = float.MaxValue;
        var samples = new List<(Vector3 Position, Vector3 Forward, int Lane)>(ids.Count);
        for (int i = 0; i < ids.Count; i++) {
            if (!_director.TryGetCarLanePose(ids[i], out Vector3 position, out Vector3 forward, out _,
                    out int laneId, out _)) {
                missingLane++;
                continue;
            }
            if (!IsFinite(position) || forward.LengthSquared() < 0.5f) {
                missingLane++;
                continue;
            }
            forward = forward.Normalized();
            samples.Add((position, forward, laneId));
            if (!_director.TryGetCarVisualBases(ids[i], out Basis rootBasis, out Basis bodyBasis)) {
                // 视觉节点尚未按档位创建（远处 Hidden 档），不是朝向错误，单独计数不算失败。
                missingVisual++;
                continue;
            }
            // SCS 模型车头朝 -Z；车身节点默认不额外旋转（ModelYawDegrees=0），所以视觉车头 = 车身 -Z。
            Vector3 visualForward = (-bodyBasis.Z).Normalized();
            float visualAngle = Mathf.RadToDeg(Mathf.Acos(Mathf.Clamp(visualForward.Dot(forward), -1f, 1f)));
            // 根节点 -Z 才是 Director 下发的世界前向（对照用，判断朝向是不是只有车体翻转错了）。
            Vector3 rootForward = (-rootBasis.Z).Normalized();
            float rootAngle = Mathf.RadToDeg(Mathf.Acos(Mathf.Clamp(rootForward.Dot(forward), -1f, 1f)));
            sampled++;
            if (visualAngle > worstAngle) {
                worstAngle = visualAngle;
                worstId = ids[i];
            }
            worstRootAngle = Mathf.Max(worstRootAngle, rootAngle);
        }

        // 对向车：XZ 距离 < 30 m 且双方 lane 前向近乎相反 → yaw 差应≈180°（dot≈-1）。
        for (int i = 0; i < samples.Count; i++) {
            for (int j = i + 1; j < samples.Count; j++) {
                if (samples[i].Lane == samples[j].Lane) {
                    continue;
                }
                float distance = XzDistance(samples[i].Position, samples[j].Position);
                if (distance > 30f) {
                    continue;
                }
                float dot = samples[i].Forward.Dot(samples[j].Forward);
                if (dot > -0.85f) {
                    continue;
                }
                opposingPairs++;
                float deviation = Mathf.Abs(180f - Mathf.RadToDeg(Mathf.Acos(Mathf.Clamp(dot, -1f, 1f))));
                worstOpposingDeviation = Mathf.Max(worstOpposingDeviation, deviation);
            }
        }

        // 间距：同路相邻车的纵向/横向间距（运动学壳互不重叠的最低要求 6.5 m / 2.4 m）。
        for (int i = 0; i < samples.Count; i++) {
            for (int j = i + 1; j < samples.Count; j++) {
                if (XzDistance(samples[i].Position, samples[j].Position) > 40f) {
                    continue;
                }
                Vector3 delta = samples[j].Position - samples[i].Position;
                Vector3 forward = samples[i].Forward;
                float along = Mathf.Abs(delta.Dot(forward));
                float lateral = (delta - forward * delta.Dot(forward)).Length();
                minLongitudinal = Mathf.Min(minLongitudinal, along);
                minLateral = Mathf.Min(minLateral, lateral);
                if (along < MinSpawnLongitudinalGapTest && lateral < MinSpawnLateralGapTest) {
                    spacingViolations++;
                }
            }
        }

        if (sampled > 0) {
            GD.Print($"laneAlign {phase} sampled={sampled} missingLane={missingLane} missingVisual={missingVisual} " +
                     $"visualYaw(max={worstAngle:F3}deg worst=#{worstId}) rootYaw(max={worstRootAngle:F3}deg) " +
                     $"motionDot(min={_worstMotionDot:F4} samples={_motionSamples} worst=#{_worstMotionId}) " +
                     $"opposingPairs={opposingPairs} opposingYawDeviation(max={worstOpposingDeviation:F3}deg) " +
                     $"spacingViolations={spacingViolations} minAlong={(minLongitudinal == float.MaxValue ? -1f : minLongitudinal):F2}m " +
                     $"minLateral={(minLateral == float.MaxValue ? -1f : minLateral):F2}m");
        } else {
            GD.Print($"laneAlign {phase} sampled=0 missingLane={missingLane} missingVisual={missingVisual} " +
                     "(no live cars)");
        }

        Check(sampled >= 3, $"lane alignment sampled >= 3 cars ({phase}: sampled={sampled} " +
                            $"missingLane={missingLane} missingVisual={missingVisual} cars={ids.Count})");
        Check(worstAngle <= 8f, $"rendered car heading matches lane forward ({phase}: maxYaw={worstAngle:F3}deg " +
                                $"worst=#{worstId} rootYaw={worstRootAngle:F3}deg)");
        Check(_motionSamples >= 3, $"visual heading vs actual motion sampled ({phase}: samples={_motionSamples})");
        Check(_worstMotionDot >= 0.95f,
            $"visual forward matches actual motion direction ({phase}: minDot={_worstMotionDot:F4} " +
            $"worst=#{_worstMotionId} samples={_motionSamples}; reversed cars would be ~-1)");
        if (opposingPairs > 0) {
            Check(worstOpposingDeviation <= 20f,
                $"opposing lanes differ by ~180deg ({phase}: pairs={opposingPairs} " +
                $"maxDeviation={worstOpposingDeviation:F3}deg)");
        }
        // 只在有同路近邻时才断言间距（刚生成/刚回收的车流可能整段只有 1–2 辆）。
        if (minLongitudinal != float.MaxValue) {
            Check(spacingViolations == 0,
                $"kinematic car spacing kept ({phase}: violations={spacingViolations} " +
                $"minAlong={minLongitudinal:F2}m minLateral={minLateral:F2}m)");
        }
    }

    private const float MinSpawnLongitudinalGapTest = 6.5f;
    private const float MinSpawnLateralGapTest = 2.4f;

    /// <summary>
    /// 逐帧采样"视觉前向 · 实际位移方向"，给 <see cref="CheckLaneAlignment"/> 的"不是倒车"断言提供数据。
    /// 倒着开的车 dot ≈ -1；正常行驶 dot ≈ +1；曲线段因弦向与切线差异会略低。
    /// </summary>
    private async Task SampleMotionAsync(int frames) {
        _motionSamples = 0;
        _worstMotionDot = 1f;
        _worstMotionId = -1;
        _lastVisualPositions.Clear();
        for (int frame = 0; frame < frames; frame++) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            _motionIds.Clear();
            _director.FillLiveCarIds(_motionIds);
            for (int i = 0; i < _motionIds.Count; i++) {
                int id = _motionIds[i];
                if (!_director.TryGetCarVisualBases(id, out _, out Basis bodyBasis)) {
                    continue;
                }
                Vector3 position = _director.RenderPool!.GetVisualPosition(id);
                if (_lastVisualPositions.TryGetValue(id, out Vector3 previous)) {
                    Vector3 delta = position - previous;
                    if (delta.LengthSquared() > 0.04f) {
                        Vector3 visualForward = (-bodyBasis.Z).Normalized();
                        float dot = visualForward.Dot(delta.Normalized());
                        _motionSamples++;
                        if (dot < _worstMotionDot) {
                            _worstMotionDot = dot;
                            _worstMotionId = id;
                        }
                    }
                }
                _lastVisualPositions[id] = position;
            }
        }
    }

    private int CountBadPoses() {
        int bad = 0;
        var ids = new List<int>();
        _director.FillLiveCarIds(ids);
        for (int i = 0; i < ids.Count; i++) {
            Vector3 p = _director.RenderPool!.GetVisualPosition(ids[i]);
            if (!IsFinite(p) || Mathf.Abs(p.Y) > 5000f) {
                bad++;
            }
        }
        return bad;
    }

    private void PickAnchor() {
        LaneTable lanes = _director.World!.Lanes;
        // 真实图：取"车道中点离地图车道质心最近"的可用车道，保证向任意方向瞬移仍在图内。
        Vector3 centroid = Vector3.Zero;
        int samples = 0;
        for (int lane = 0; lane < lanes.LaneCount; lane += 37) {
            if (!lanes.LaneUsable[lane]) {
                continue;
            }
            float mid = lanes.LaneLength[lane] * 0.5f;
            if (lanes.TryGetFrame(lane, mid, out Vec3 p, out _)) {
                centroid += new Vector3(p.x, p.y, p.z);
                samples++;
            }
        }
        if (samples > 0) {
            centroid /= samples;
        }

        int best = -1;
        float bestDistance = float.MaxValue;
        for (int lane = 0; lane < lanes.LaneCount; lane++) {
            if (!lanes.LaneUsable[lane] || lanes.LaneAiForbidden[lane]) {
                continue;
            }
            if (lanes.LaneLength[lane] < 150f || lanes.SuccCount[lane] == 0) {
                continue;
            }
            float mid = lanes.LaneLength[lane] * 0.5f;
            if (!lanes.TryGetFrame(lane, mid, out Vec3 p, out _)) {
                continue;
            }
            var point = new Vector3(p.x, p.y, p.z);
            float distance = (point - centroid).LengthSquared();
            if (distance < bestDistance) {
                bestDistance = distance;
                best = lane;
            }
        }
        if (best < 0) {
            _anchor = centroid;
            _anchorForward = Vector3.Forward;
            return;
        }
        float s = lanes.LaneLength[best] * 0.5f;
        if (!lanes.TryGetFrame(best, s, out Vec3 position, out Vec3 forward)) {
            _anchor = centroid;
            _anchorForward = Vector3.Forward;
            return;
        }
        _anchor = new Vector3(position.x, position.y, position.z);
        _anchorForward = new Vector3(forward.x, forward.y, forward.z).Normalized();
        if (_anchorForward.LengthSquared() < 0.5f) {
            _anchorForward = Vector3.Forward;
        }
    }

    /// <summary>
    /// 建一个只做区块状态（不生成 origin 几何）的 <see cref="WorldChunkManager"/> 并接到 Director 上：
    /// 生成候选点要先过 <c>IsCollisionReady</c>，事故车还要靠 <c>AcquirePhysicsRegion</c> 租约保住脚下区块。
    /// 合成图没有地图区块，跳过。
    /// </summary>
    private void BuildChunkManager() {
        if (_useSynthetic) {
            return;
        }
        _mapRoot = new Node3D { Name = "MapRoot" };
        AddChild(_mapRoot);
        _camera = new Camera3D { Name = "Camera3D", Current = true, GlobalPosition = _anchor + new Vector3(0f, 40f, 0f) };
        AddChild(_camera);
        _chunks = new WorldChunkManager {
            Name = "WorldChunkManager",
            MapPath = "/map/bus1.mbd",
            MapRootPath = new NodePath(),
            CameraPath = new NodePath(),
            ChunkSize = 256,
            LoadRadius = 420f,
            UnloadRadius = 700f,
            OriginsPerFrame = 256,
            // 路面/地形碰撞要真实生成，渲染贴合断言用射线打到 Road 层。
            SpawnPrefabs = true,
            SpawnModels = true,
            SpawnBuildings = false,
            SpawnMovers = false,
            SpawnSigns = false,
            StreamingEnabled = false,
            PreloadMetadataOnReady = true,
        };
        AddChild(_chunks);
        _chunks.SetStreamingCamera(_camera);
        _director.SetChunkManager(_chunks);
        GD.Print($"TrafficIntegrationTest: chunk manager attached (metadataChunks={_chunks.TotalChunkCount} " +
                 $"origins={_chunks.TotalOriginCount})");
    }

    /// <summary>手动推进区块流（StreamingEnabled=false 便于确定性），直到玩家附近区块就绪。</summary>
    private async Task PrepareChunksAsync() {
        if (_chunks is null) {
            return;
        }
        var bounds = new Aabb(_anchor - new Vector3(24f, 12f, 24f), new Vector3(48f, 24f, 48f));
        int frames = 0;
        while (frames < 600) {
            PumpChunks();
            if (_chunks.IsCollisionReady(bounds)) {
                break;
            }
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            frames++;
        }
        Check(_chunks.IsCollisionReady(bounds),
            $"anchor chunks collision-ready after {frames} frames (loadedChunks={_chunks.LoadedChunkCount})");
    }

    /// <summary>
    /// 把相机放到玩家上方并推进一次区块流（<see cref="WaitFramesAsync"/> 每帧调用）。
    /// 取证截图期间用 <see cref="SuppressChunkCamera"/> 暂停搬相机，否则相机会被逐帧覆盖回玩家上方。
    /// </summary>
    private void PumpChunks() {
        if (_chunks is null || _camera is null) {
            return;
        }
        if (!SuppressChunkCamera) {
            _camera.GlobalPosition = _player.GlobalPosition + new Vector3(0f, 40f, 0f);
        }
        _chunks.UpdateStreaming(_player.GlobalPosition);
    }

    private void ParseEnvironment() {
        _groundDebug = OS.GetEnvironment("BUSDRIVER_TRAFFIC_GROUND_DEBUG") == "1";
        string mode = OS.GetEnvironment("BUSDRIVER_TRAFFIC_TEST_GRAPH");
        if (!string.IsNullOrWhiteSpace(mode)) {
            GraphMode = mode.Trim().ToLowerInvariant();
        }
        _useSynthetic = GraphMode == "synthetic";
        string max = OS.GetEnvironment("BUSDRIVER_TRAFFIC_TEST_MAX");
        if (!string.IsNullOrWhiteSpace(max) && int.TryParse(max, out int parsed) && parsed > 0) {
            MaxVehicles = parsed;
        }
        string timeout = OS.GetEnvironment("BUSDRIVER_TRAFFIC_TEST_TIMEOUT");
        if (!string.IsNullOrWhiteSpace(timeout) && int.TryParse(timeout, out int frames) && frames > 0) {
            TimeoutFrames = frames;
        }
    }

    private async Task WaitFramesAsync(int maxFrames, Func<bool> predicate, string label, bool quiet = false) {
        int frames = 0;
        int limit = Math.Min(maxFrames, TimeoutFrames);
        while (!predicate() && frames < limit) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            PumpChunks();
            frames++;
        }
        if (quiet) {
            return;
        }
        if (predicate()) {
            GD.Print($"  ..   {label}: ok after {frames} frames");
        } else {
            GD.PrintErr($"  ..   {label}: TIMEOUT after {frames} frames");
        }
    }

    private void Check(bool condition, string message) {
        _checks++;
        if (condition) {
            GD.Print("  ok   " + message);
        } else {
            _failures.Add(message);
            GD.PrintErr("  FAIL " + message);
        }
    }

    private static bool IsFinite(Vector3 v) =>
        float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    private static float XzDistance(Vector3 a, Vector3 b) {
        float dx = a.X - b.X;
        float dz = a.Z - b.Z;
        return Mathf.Sqrt(dx * dx + dz * dz);
    }
}
