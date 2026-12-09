using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using BusDriver.Core;
using BusDriver.Core.fs;
using BusDriver.Core.traffic.graph;
using BusDriver.World;
using Godot;

namespace BusDriver.Traffic.Dev.P4;

/// <summary>
/// P4 物理桥接的<b>真实烘焙图</b>风险审计（task-10）。
///
/// <para>task-7 的 T1–T9 全部跑在合成直道上：平面 + 无地形 + 无曲率。真实 <c>bus1.mbd</c> 的车道图有
/// 曲率、坡度、紧邻的地形/路肩/建筑碰撞体，而运动学阶段的
/// <see cref="TrafficPhysicsShell"/> 的"纯 road/terrain 层接触过滤"（
/// <see cref="TrafficPhysicsBridge.KinematicGroundContactLayers"/>）只在合成场景里验证过。
/// 一旦真实几何上过滤失效，远处 AI 壳会在 P4 里莫名锁存、掉进物理。</para>
///
/// <para>本场景从 VFS 载入真实 map + P1 lane graph + 真实 chunk 碰撞几何（只生成 road/terrain origin，
/// 跳过 prefab/model/mover/sign/building 以缩短无头运行时间），然后断言：</para>
/// <list type="number">
/// <item>R1：20 个壳沿真实车道巡游 1800 个物理步（30 s），位姿跟随误差 &lt; 1 cm、零锁存，
/// 且确实观察到"被过滤的地面接触"（否则过滤断言是空验证）。</item>
/// <item>R2：2 个壳横向偏移到路缘/路肩（±(Width/2 + 0.3)），真实地形接触不误锁存。</item>
/// <item>R3：曲率段 40 km/h 追尾 → 必须锁存，锁存后壳速度与 P0 追尾基线同阶（≤25%）。</item>
/// <item>R4：同一车只锁一次，锁存后所有运动学命令被拒。</item>
/// <item>R5：200 轮 spawn/despawn 后无泄漏、generation 单调、旧句柄失效。</item>
/// <item>R6：瞬移 500 m（模拟流式重载）不锁存、不 NaN、下一帧位姿正确。</item>
/// </list>
///
/// <para>运行：<c>godot --headless --fixed-fps 60 scenes/dev/TrafficPhysicsRealMapTest.tscn</c>。
/// 输出 <c>TrafficPhysicsRealMapTest PASS/FAIL</c> 并以 exit 0/1 退出（用 <c>GetTree().Quit</c>，
/// 不用 <c>System.Environment.Exit</c>，否则 Godot 帧内会在 .NET runtime 已销毁后执行托管代码）。</para>
/// </summary>
public partial class TrafficPhysicsRealMapTestScene : Node3D {
    private const float Dt = 1f / 60f;
    private const float KmhToMs = 1f / 3.6f;
    private const float PlayerMassKg = 12_000f;
    private const float PlayerHalfHeight = 1.5f;
    private const float CruiseSpeed = 6f;
    private const float PlayerImpactSpeed = 40f * KmhToMs;
    /// <summary>P0 追尾基线：玩家 15 m/s 撞静止 1500 kg 壳，壳终速 +14.123 m/s（docs/ai-traffic-p0-collision.md §3-E）。</summary>
    private const float P0RearEndBaseline15Ms = 14.123f;
    private const float P0RearEndPlayerSpeed = 15f;

    [Export] public string MapPath = "/map/bus1.mbd";
    [Export] public float LoadRadius = 320f;
    [Export] public int CruiseTicks = 1800;
    [Export] public int CruiseShells = 20;
    [Export] public int DespawnCycles = 200;

    private readonly List<string> _failures = [];
    private readonly List<TrafficIncidentRequest> _incidents = [];
    private readonly List<TrafficModelInfo> _models = [];
    private readonly List<int> _lanes = [];
    private readonly Dictionary<int, float> _laneGroundOffsets = new();
    private int _checks;

    private TrafficLaneGraph _graph = null!;
    private WorldChunkManager _chunks = null!;
    private TrafficPhysicsBridge _bridge = null!;
    private Vector3 _focus;

    // ================================================================== entry point

    public override async void _Ready() {
        int exitCode;
        try {
            exitCode = await RunAllAsync();
        } catch (Exception e) {
            GD.PrintErr("TrafficPhysicsRealMapTest: unhandled exception: " + e);
            _failures.Add("unhandled exception: " + e.Message);
            exitCode = 1;
        }

        Log($"TrafficPhysicsRealMapTest: checks={_checks} failed={_failures.Count}");
        foreach (string failure in _failures) {
            GD.PrintErr("  FAILED: " + failure);
        }

        Log(_failures.Count == 0 ? "TrafficPhysicsRealMapTest PASS" : "TrafficPhysicsRealMapTest FAIL");
        GetTree().Quit(_failures.Count == 0 ? 0 : Math.Max(1, exitCode));
    }

    private async Task<int> RunAllAsync() {
        Log($"TrafficPhysicsRealMapTest: start map={MapPath} headless={DisplayServer.GetName() == "headless"} " +
                 $"loadRadius={LoadRadius} cruiseTicks={CruiseTicks} shells={CruiseShells}");

        // ---------------------------------------------------------------- 真实图 + 车道图 + 真实碰撞几何
        GamePaths.MountGameData();
        Check("map", "base-mounted", GamePaths.ValidateBase(out _), "vfs mounted");

        MbdFile mbd = new(MapPath);
        RoadDefLoader.EnsureLoaded();
        Cache.PreLoadPrefabDef();
        var buildWatch = System.Diagnostics.Stopwatch.StartNew();
        TrafficGraphBuildResult graphResult = TrafficGraphBuilder.Build(mbd);
        buildWatch.Stop();
        _graph = graphResult.Graph;
        Log($"TrafficPhysicsRealMapTest: lane graph {buildWatch.ElapsedMilliseconds} ms lanes={_graph.LaneCount} " +
                 $"samples={_graph.Samples.Length} version={_graph.Version}");
        Check("R0", "lane-graph-built", _graph.LaneCount > 1000,
            $"lanes={_graph.LaneCount} samples={_graph.Samples.Length} buildMs={buildWatch.ElapsedMilliseconds}");

        int seedLane = PickSeedLane();
        Check("R0", "curvy-seed-lane", seedLane >= 0, seedLane < 0 ? "no candidate lane" : DescribeLane(seedLane));
        if (seedLane < 0) {
            return 1;
        }

        Vector3 focus = LanePosition(seedLane, 0f);
        _focus = focus;
        _chunks = new WorldChunkManager {
            Name = "RealMap",
            MapPath = MapPath,
            ChunkSize = 256,
            LoadRadius = LoadRadius,
            UnloadRadius = LoadRadius * 2f,
            // 只生成 road/terrain origin：无头审计只需碰撞几何，prefab/model/mover/sign/building 一律跳过。
            SpawnPrefabs = false,
            SpawnModels = false,
            SpawnBuildings = false,
            SpawnMovers = false,
            SpawnSigns = false,
            SpawnAllChunksOnReady = false,
            PreloadMetadataOnReady = true,
            StreamingEnabled = false,
        };
        AddChild(_chunks);
        _chunks.LoadMapMetadata();
        Log($"TrafficPhysicsRealMapTest: chunk metadata chunks={_chunks.TotalChunkCount} " +
                 $"origins={_chunks.TotalOriginCount} focus=({focus.X:F1},{focus.Y:F1},{focus.Z:F1})");

        var streamWatch = System.Diagnostics.Stopwatch.StartNew();
        int waitFrames = 0;
        while (waitFrames < 900) {
            _chunks.UpdateStreaming(focus);
            if (_chunks.IsPositionLoaded(focus)) {
                break;
            }

            await NextFrame();
            waitFrames++;
            if (waitFrames % 60 == 0) {
                Log($"TrafficPhysicsRealMapTest: streaming wait f={waitFrames} t={streamWatch.ElapsedMilliseconds} ms " +
                    $"chunks={_chunks.LoadedChunkCount} origins={_chunks.LoadedOriginCount} " +
                    $"focusLoaded={_chunks.IsPositionLoaded(focus)}");
            }
        }

        Log($"TrafficPhysicsRealMapTest: focus chunk streamed in {streamWatch.ElapsedMilliseconds} ms " +
                 $"waitFrames={waitFrames} chunks={_chunks.LoadedChunkCount} origins={_chunks.LoadedOriginCount}");

        for (int i = 0; i < 60; i++) {
            await NextFrame();
        }

        var collectWatch = System.Diagnostics.Stopwatch.StartNew();
        await CollectCandidatesAsync();
        Log($"TrafficPhysicsRealMapTest: candidate scan {collectWatch.ElapsedMilliseconds} ms lanes={_lanes.Count}");

        int groundHits = await CalibrateGroundAsync();
        Log($"TrafficPhysicsRealMapTest: ground calibration {collectWatch.ElapsedMilliseconds} ms hits={groundHits}");
        Check("R0", "real-chunk-geometry-loaded",
            _chunks.LoadedChunkCount > 0 && _chunks.LoadedOriginCount > 0 && _chunks.IsPositionLoaded(focus),
            $"chunks={_chunks.LoadedChunkCount}/{_chunks.TotalChunkCount} origins={_chunks.LoadedOriginCount} " +
            $"focusLoaded={_chunks.IsPositionLoaded(focus)} waitFrames={waitFrames}");
        Check("R0", "lanes-inside-loaded-region", _lanes.Count >= CruiseShells + 4,
            $"lanes with start/mid/end inside loaded chunks={_lanes.Count} (need >= {CruiseShells + 4})");
        Check("R0", "lane-height-matches-road-collision", groundHits >= 3,
            $"raycast down from lane centre hit road/terrain on {groundHits} sampled lanes " +
            "(proves the graph height is usable for shell placement)");

        if (_lanes.Count < CruiseShells + 4 || groundHits < 3) {
            return 1;
        }

        var assetWatch = System.Diagnostics.Stopwatch.StartNew();
        _models.AddRange(TrafficAssetLibrary.LoadAll());
        Log($"TrafficPhysicsRealMapTest: asset library {assetWatch.ElapsedMilliseconds} ms models={_models.Count}");
        _models.RemoveAll(info => info == null || !info.HasCollisionShell || info.CollisionShellMassKg <= 1f);
        var names = new List<string>();
        foreach (TrafficModelInfo info in _models) {
            names.Add(info.VehicleName);
        }

        Check("R0", "asset-shells-available", _models.Count >= 3,
            $"models with collision shell={_models.Count}: {string.Join(", ", names.GetRange(0, Math.Min(5, names.Count)))}");
        if (_models.Count < 3) {
            return 1;
        }

        _bridge = NewBridge("Bridge_RealMap");
        await TestR1_CruiseAsync();
        await TestR2_ShoulderAsync();
        await TestR3_RearEndAsync();
        await TestR4_SingleTakeoverAsync();
        await TestR5_RecycleAsync();
        await TestR6_TeleportAsync();
        await TestR7_BuildingOverlapAsync();
        await CloseAsync();

        int rigidBodies = CountDescendants<RigidBody3D>(this);
        Check("end", "no-rigid-bodies-left", rigidBodies == 0, $"RigidBody3D descendants at end = {rigidBodies}");
        return _failures.Count == 0 ? 0 : 1;
    }

    // ================================================================== R1: 真实弯道巡游

    private async Task TestR1_CruiseAsync() {
        Log("TrafficPhysicsRealMapTest: R1 cruise along real lanes — " +
                 $"{CruiseShells} shells, {CruiseTicks} physics ticks at {CruiseSpeed:F1} m/s");
        var states = new ShellCruiseState[CruiseShells];
        var usedLanes = new HashSet<int>();
        // task-13 A：出生位姿先做多点地面探测（TryResolveSpawnPose），修复"单点 groundY 让长壳在曲率/坡度段
        // 一端埋进路面"。同时记录修正前/修正后的穿透数：修正前用独立 shape query（IsSpawnPoseClear）统计，
        // 修正后用 INITIAL_OVERLAP 诊断 + 同一 shape query 双重确认。
        int spawnDesiredPenetrating = 0;
        int spawnResolveFailures = 0;
        int spawnResolvedUnclear = 0;
        int spawnLongShellLogs = 0;
        float spawnMaxGroundContactImpulse = 0f;
        for (int i = 0; i < CruiseShells; i++) {
            int lane = _lanes[(i * 7) % _lanes.Count];
            int probe = 0;
            while (!usedLanes.Add(lane) && probe++ < _lanes.Count) {
                lane = _lanes[(lane + 1) % _lanes.Count];
            }

            TrafficModelInfo info = _models[i % _models.Count];
            float ground = GroundYAtLane(lane, 0f);
            Vector3 bodyPos = ShellBodyPositionAt(lane, 0f, info, ground);
            var desired = new TrafficPoseSnapshot(
                bodyPos, ShellRotationAt(lane, 0f), CmdVelocityAt(lane, 0f), Vector3.Zero);
            if (!_bridge.IsSpawnPoseClear(info, desired, out _)) {
                spawnDesiredPenetrating++;   // 修正前：单点 groundY 位姿会埋进路面/地形
            }

            TrafficPoseSnapshot spawnPose = desired;
            if (_bridge.TryResolveSpawnPose(info, desired, out TrafficPoseSnapshot resolved, out string resolveReason)) {
                spawnPose = resolved;
                if (info.BodySize.Z >= 8f && spawnLongShellLogs < 3) {
                    spawnLongShellLogs++;
                    Log($"TrafficPhysicsRealMapTest: R1 long shell {info.VehicleName} lane={lane} " +
                        $"bodyZ={info.BodySize.Z:F2} m: {resolveReason}");
                }
            } else {
                spawnResolveFailures++;
                Log($"TrafficPhysicsRealMapTest: R1 resolve failed lane={lane} info={info.VehicleName}: {resolveReason}");
            }

            if (!_bridge.IsSpawnPoseClear(info, spawnPose, out string unclearReason)) {
                spawnResolvedUnclear++;
                Log($"TrafficPhysicsRealMapTest: R1 resolved pose still unclear lane={lane} " +
                    $"{info.VehicleName}: {unclearReason}");
            }

            TrafficPhysicsShell? shell = _bridge.SpawnShell(100 + i, 1, info, spawnPose);
            if (shell == null) {
                Check("R1", "shells-spawned", false, $"SpawnShell({100 + i}) returned null");
                return;
            }

            states[i] = new ShellCruiseState { Id = 100 + i, Lane = lane, S = 0f, Shell = shell, Info = info };
        }

        // 出生窗口（前 3 个物理步）不写巡航目标：目的就是验证"出生位姿本身"不产生穿透修正，
        // 而不是用"每帧重写位姿"把穿透压在 1 帧里。之后恢复逐 tick 命令。
        for (int i = 0; i < 3; i++) {
            await NextFrame();
        }

        foreach (ShellCruiseState state in states) {
            if (state.Shell is { InitialOverlapDetected: true }) {
                spawnMaxGroundContactImpulse = Mathf.Max(spawnMaxGroundContactImpulse,
                    state.Shell.FirstContactImpulse.Length());
            }
        }

        int spawnOverlapShells = 0;
        foreach (ShellCruiseState state in states) {
            if (state.Shell is { InitialOverlapDetected: true }) {
                spawnOverlapShells++;
            }
        }

        Check("R1", "spawn-pose-penetration-zero",
            spawnOverlapShells == 0 && spawnResolvedUnclear == 0 && spawnResolveFailures == 0,
            $"INITIAL_OVERLAP shells={spawnOverlapShells}/{CruiseShells} " +
            $"shapeQueryUnclearOnResolvedPose={spawnResolvedUnclear} resolveFailures={spawnResolveFailures} " +
            $"maxGroundContactImpulse={spawnMaxGroundContactImpulse:F1} N*s (>75 would be flagged)");
        Check("R1", "spawn-penetration-prevented",
            spawnDesiredPenetrating == 0 || spawnDesiredPenetrating > 0 && spawnOverlapShells == 0,
            $"before fix: shape query says {spawnDesiredPenetrating}/{CruiseShells} desired (single-point " +
            $"groundY) poses intersected road/terrain; after TryResolveSpawnPose: " +
            $"{spawnOverlapShells + spawnResolvedUnclear} penetrating (bridge counters: " +
            $"resolved={_bridge.SpawnPoseResolvedCount} prevented={_bridge.SpawnPenetrationPreventedCount} " +
            $"failed={_bridge.SpawnPoseResolveFailedCount} " +
            $"solverLiftMax={_bridge.SpawnSolverLiftMaxMeters:F3} m " +
            $"solverLiftAvg={(_bridge.SpawnPoseResolvedCount == 0 ? 0f : _bridge.SpawnSolverLiftTotalMeters / _bridge.SpawnPoseResolvedCount):F3} m)");

        float maxError = 0f;
        int rejected = 0;
        int jumps = 0;
        int missingStates = 0;
        for (int tick = 0; tick < CruiseTicks; tick++) {
            foreach (ShellCruiseState state in states) {
                if (state.S > _graph.Lanes[state.Lane].Length) {
                    int next = NextLane(state.Lane, usedLanes);
                    if (next >= 0) {
                        usedLanes.Remove(state.Lane);
                        usedLanes.Add(next);
                        state.Lane = next;
                        state.S = 0f;
                        jumps++;
                    } else {
                        state.S = 0f;
                    }
                }

                state.S += CruiseSpeed * Dt;
                float s = Mathf.Min(state.S, _graph.Lanes[state.Lane].Length);
                state.Expected = ShellBodyPositionAt(state.Lane, s, state.Info, GroundYAtLane(state.Lane, s));
                if (!_bridge.TryApplyPoseCommand(state.Id, 1, new TrafficPoseSnapshot(
                        state.Expected, ShellRotationAt(state.Lane, s), CmdVelocityAt(state.Lane, s), Vector3.Zero))) {
                    rejected++;
                }
            }

            await NextFrame();

            foreach (ShellCruiseState state in states) {
                if (_bridge.TryGetState(state.Id, out TrafficShellState shellState)) {
                    maxError = Mathf.Max(maxError, (shellState.Position - state.Expected).Length());
                } else {
                    missingStates++;
                }
            }

            if ((tick + 1) % 300 == 0) {
                Log($"TrafficPhysicsRealMapTest: R1 progress tick={tick + 1}/{CruiseTicks} " +
                    $"maxErr={maxError:F5} incidents={_incidents.Count} rejected={rejected} jumps={jumps}");
            }
        }

        int contacts = 0;
        int latched = 0;
        foreach (ShellCruiseState state in states) {
            contacts += state.Shell?.ContactFrames ?? 0;
            if (_bridge.IsPhysicsOwned(state.Id)) {
                latched++;
            }
        }

        Check("R1", "follow-error", maxError < 0.01f,
            $"max|pos-commanded|={maxError:F5} m over {CruiseTicks} ticks (threshold 0.01)");
        Check("R1", "no-false-latch", latched == 0 && _incidents.Count == 0,
            $"latchedShells={latched}/{CruiseShells} incidents={_incidents.Count} jumps={jumps} " +
            $"rejectedCommands={rejected} missingStates={missingStates}");
        Check("R1", "ground-contacts-observed", contacts > 0,
            $"sum contactFrames={contacts} (must be > 0: the road/terrain contact filter actually saw real " +
            "contacts and suppressed them; a zero here would make this whole test vacuous)");
        Check("R1", "shells-still-alive", _bridge.ActiveShellCount >= CruiseShells,
            $"activeShells={_bridge.ActiveShellCount} liveRigidBodies={_bridge.LiveRigidBodyCount}");
        Check("R1", "kinematic-phase", AllKinematic(100, CruiseShells),
            $"all {CruiseShells} shells still TrafficShellPhase.Kinematic");

        foreach (ShellCruiseState state in states) {
            _bridge.DespawnShell(state.Id);
        }

        await TwoFrames();
    }

    // ================================================================== R2: 路缘/路肩

    private async Task TestR2_ShoulderAsync() {
        Log("TrafficPhysicsRealMapTest: R2 shoulder contact (lanes offset ±(Width/2 + 0.3))");
        int lane = _lanes[(_lanes.Count / 3) % _lanes.Count];
        float width = _graph.Lanes[lane].Width;
        float[] offsets = [width * 0.5f + 0.3f, -(width * 0.5f + 0.3f)];
        var ids = new List<int>();
        for (int i = 0; i < offsets.Length; i++) {
            TrafficModelInfo info = _models[i % _models.Count];
            float s = 3f + i * 4f;
            Vector3 bodyPos = ShellBodyPositionAt(lane, s, info, GroundYAtLane(lane, s), offsets[i]);
            TrafficPhysicsShell? shell = _bridge.SpawnShell(220 + i, 1, info, new TrafficPoseSnapshot(
                bodyPos, ShellRotationAt(lane, s), CmdVelocityAt(lane, s), Vector3.Zero));
            if (shell == null) {
                Check("R2", "shells-spawned", false, $"SpawnShell({220 + i}) returned null");
                return;
            }

            ids.Add(220 + i);
        }

        float maxSurfaceError = 0f;
        for (int tick = 0; tick < 300; tick++) {
            float s = 3f + Mathf.Min(tick * CruiseSpeed * Dt, _graph.Lanes[lane].Length - 6f);
            for (int i = 0; i < offsets.Length; i++) {
                TrafficModelInfo info = _models[i % _models.Count];
                Vector3 pos = ShellBodyPositionAt(lane, s, info, GroundYAtLane(lane, s), offsets[i]);
                _bridge.TryApplyPoseCommand(ids[i], 1, new TrafficPoseSnapshot(
                    pos, ShellRotationAt(lane, s), CmdVelocityAt(lane, s), Vector3.Zero));
                if (_bridge.TryGetState(ids[i], out TrafficShellState state)) {
                    maxSurfaceError = Mathf.Max(maxSurfaceError, Mathf.Abs(state.Position.Y - pos.Y));
                }
            }

            await NextFrame();
        }

        int contacts = 0;
        int latched = 0;
        foreach (int id in ids) {
            TrafficPhysicsShell? shell = _bridge.GetShell(id);
            contacts += shell?.ContactFrames ?? 0;
            if (_bridge.IsPhysicsOwned(id)) {
                latched++;
            }
        }

        Check("R2", "shoulder-contact-observed", contacts > 0,
            $"sum contactFrames={contacts} over 300 ticks on offset lanes (±{offsets[0]:F2} m, laneWidth={width:F2}): " +
            "the shell physically touches the road-side terrain strips here");
        Check("R2", "no-false-latch-on-shoulder", latched == 0,
            $"latched={latched}/{ids.Count} incidents={_incidents.Count} max|dy-commanded|={maxSurfaceError:F4} m");

        foreach (int id in ids) {
            _bridge.DespawnShell(id);
        }

        await TwoFrames();
    }

    // ================================================================== R3: 曲率段 40 km/h 追尾

    private async Task TestR3_RearEndAsync() {
        int lane = CurviestLane();
        Log($"TrafficPhysicsRealMapTest: R3 rear-end 40 km/h on curved lane {DescribeLane(lane)}");
        TrafficModelInfo info = _models[0];
        float length = _graph.Lanes[lane].Length;
        float shellS = Mathf.Clamp(length * 0.5f, 4f, length - 4f);
        float playerS = Mathf.Max(0f, shellS - 16f);
        float shellGround = GroundYAtLane(lane, shellS);
        Vector3 shellPos = ShellBodyPositionAt(lane, shellS, info, shellGround);
        TrafficPhysicsShell? shell = _bridge.SpawnShell(300, 1, info, new TrafficPoseSnapshot(
            shellPos, ShellRotationAt(lane, shellS), Vector3.Zero, Vector3.Zero));
        if (shell == null) {
            Check("R3", "shell-spawned", false, "SpawnShell(300) returned null");
            return;
        }

        float shellMass = shell.Mass;
        Vector3 laneForward = LaneForward(lane, shellS);
        float playerGround = GroundYAtLane(lane, playerS);
        Vector3 playerPos = LanePosition(lane, playerS) + Vector3.Up * (PlayerHalfHeight + 0.05f);
        playerPos.Y = playerGround + PlayerHalfHeight + 0.05f;
        RigidBody3D player = CreatePlayer(playerPos, laneForward * PlayerImpactSpeed, RotationFromForward(laneForward));

        int latchFrame = -1;
        for (int tick = 0; tick < 240; tick++) {
            _bridge.TryApplyPoseCommand(300, 1, new TrafficPoseSnapshot(
                shellPos, ShellRotationAt(lane, shellS), Vector3.Zero, Vector3.Zero));
            await NextFrame();
            if (_bridge.IsPhysicsOwned(300)) {
                latchFrame = tick;
                break;
            }
        }

        await TwoFrames();
        float shellSpeed = shell.LinearVelocity.Length();
        float playerSpeedAfter = player.LinearVelocity.Length();
        Vector3 shellVelocityDir = shell.LinearVelocity.Length() > 0.01f
            ? shell.LinearVelocity.Normalized()
            : Vector3.Zero;
        float directionDot = shellVelocityDir.Dot(laneForward);
        float theory = PlayerMassKg * PlayerImpactSpeed / (PlayerMassKg + shellMass);
        float baseline = P0RearEndBaseline15Ms * (PlayerImpactSpeed / P0RearEndPlayerSpeed);
        float errorTheory = Mathf.Abs(shellSpeed - theory) / theory;
        float errorBaseline = Mathf.Abs(shellSpeed - baseline) / baseline;
        TrafficIncidentRequest? incident = shell.PendingIncident;
        Log($"TrafficPhysicsRealMapTest: R3 shellMass={shellMass:F0}kg playerMass={PlayerMassKg:F0}kg " +
                 $"impact={PlayerImpactSpeed * 3.6f:F1} km/h latchFrame={latchFrame} " +
                 $"latchContacts={incident?.ContactCount} latchImpulse={incident?.Impulse.Length():F1} N*s " +
                 $"firstAnyContact={shell.FirstContactCount}/{shell.FirstContactImpulse.Length():F1} N*s " +
                 $"(includes filtered ground contacts) " +
                 $"shellV=({shell.LinearVelocity.X:F3},{shell.LinearVelocity.Y:F3},{shell.LinearVelocity.Z:F3}) " +
                 $"|v|={shellSpeed:F3} m/s theory={theory:F3} P0-scaled={baseline:F3} playerV={playerSpeedAfter:F3}");

        Check("R3", "latched-on-real-curve", latchFrame >= 0,
            latchFrame >= 0
                ? $"latchFrame={latchFrame} reason={shell.LatchReason} latchContacts={incident?.ContactCount} " +
                  $"latchImpulse={incident?.Impulse.Length():F1} N*s"
                : $"no latch in 240 ticks (player speed={player.LinearVelocity.Length():F3}, phase={_bridge.GetPhase(300)})");
        Check("R3", "latch-impulse-nonzero", incident.HasValue && incident.Value.Impulse.Length() > 100f,
            incident.HasValue
                ? $"|impulse|={incident.Value.Impulse.Length():F1} N*s (a real Jolt contact impulse, not a pose write)"
                : "no incident captured");
        Check("R3", "speed-matches-theory", theory > 0f && errorTheory < 0.25f,
            $"shell|v|={shellSpeed:F3} m/s vs perfect-inelastic theory={theory:F3} (err={errorTheory * 100f:F1}%, threshold 25%)");
        Check("R3", "speed-matches-p0-baseline", errorBaseline < 0.25f,
            $"shell|v|={shellSpeed:F3} m/s vs P0 rear-end baseline scaled to 40 km/h={baseline:F3} " +
            $"(err={errorBaseline * 100f:F1}%, threshold 25%; player after={playerSpeedAfter:F3})");
        Check("R3", "velocity-along-lane", directionDot > 0.9f,
            $"dot(unit(shellV), laneForward)={directionDot:F4} (threshold 0.9) shellV=(" +
            $"{shell.LinearVelocity.X:F3},{shell.LinearVelocity.Y:F3},{shell.LinearVelocity.Z:F3})");

        player.QueueFree();
        _bridge.DespawnShell(300);
        await TwoFrames();
    }

    // ================================================================== R4: 只锁一次 + 命令全拒

    private async Task TestR4_SingleTakeoverAsync() {
        Log("TrafficPhysicsRealMapTest: R4 takeover latch is one-way (same car latches once)");
        int lane = CurviestLane();
        TrafficModelInfo info = _models[1 % _models.Count];
        float s = Mathf.Clamp(_graph.Lanes[lane].Length * 0.6f, 4f, _graph.Lanes[lane].Length - 4f);
        Vector3 pos = ShellBodyPositionAt(lane, s, info, GroundYAtLane(lane, s));
        // 把玩家盒从上方 6 m/s 砸向壳：真实几何上的确定性接触 → 必锁存。
        RigidBody3D hammer = CreatePlayer(pos + Vector3.Up * 4.5f, Vector3.Down * 6f, Quaternion.Identity);
        TrafficPhysicsShell? shell = _bridge.SpawnShell(400, 1, info, new TrafficPoseSnapshot(
            pos, ShellRotationAt(lane, s), Vector3.Zero, Vector3.Zero));
        if (shell == null) {
            Check("R4", "shell-spawned", false, "SpawnShell(400) returned null");
            return;
        }

        int latchFrame = -1;
        for (int tick = 0; tick < 120; tick++) {
            _bridge.TryApplyPoseCommand(400, 1, new TrafficPoseSnapshot(
                pos, ShellRotationAt(lane, s), Vector3.Zero, Vector3.Zero));
            await NextFrame();
            if (_bridge.IsPhysicsOwned(400)) {
                latchFrame = tick;
                break;
            }
        }

        // ShellLatched 由桥接在 _PhysicsProcess 派发（P0 已证明同帧 IF 先于 PP），而我们的
        // await NextFrame() 在帧起始恢复：锁存当帧的 incident 要到本帧 PP 之后才可见，故多等一帧。
        await NextFrame();
        int incidentsBefore = CountIncidents(400);
        int accepted = 0;
        int rejected = 0;
        for (int i = 0; i < 300; i++) {
            bool ok = _bridge.TryApplyPoseCommand(400, 1, new TrafficPoseSnapshot(
                pos + new Vector3(i * 0.1f, 0f, 0f), Quaternion.Identity, new Vector3(30f, 0f, 0f),
                new Vector3(0f, 2f, 0f)));
            if (ok) {
                accepted++;
            } else {
                rejected++;
            }

            await NextFrame();
        }

        await TwoFrames();
        int incidentsAfter = CountIncidents(400);
        Vector3 endPos = shell.GlobalPosition;

        Check("R4", "latched", latchFrame >= 0, $"latchFrame={latchFrame} phase={_bridge.GetPhase(400)}");
        Check("R4", "latches-only-once", incidentsBefore == 1 && incidentsAfter == 1,
            $"ShellLatched events for shell#400 = {incidentsBefore} (at latch) / {incidentsAfter} (after 300 more ticks); expect 1/1");
        Check("R4", "commands-rejected-after-takeover", accepted == 0 && rejected == 300,
            $"accepted={accepted} rejected={rejected} (commands asked 0..29.9 m displacement, 30 m/s, 2 rad/s)");
        Check("R4", "pose-not-rewritten", (endPos - pos).Length() < 8.0f,
            $"|endPos-latchPos|={(endPos - pos).Length():F3} m (physical displacement only: 6 m/s hammer push + " +
            $"gravity; the rejected commands alone would have added {300 * 0.1f:F1} m) " +
            $"custom_integrator={shell.CustomIntegrator} gravityScale={shell.GravityScale}");

        hammer.QueueFree();
        _bridge.DespawnShell(400);
        await TwoFrames();
    }

    // ================================================================== R5: spawn/despawn 200 轮

    private async Task TestR5_RecycleAsync() {
        Log($"TrafficPhysicsRealMapTest: R5 {DespawnCycles} spawn/despawn cycles on a real lane");
        int lane = _lanes[_lanes.Count / 2];
        var generations = new List<int>();
        bool staleRejected = false;
        TrafficPhysicsShell? lastShell = null;
        int lastGeneration = 0;
        for (int i = 0; i < DespawnCycles; i++) {
            int generation = i + 1;
            TrafficModelInfo info = _models[i % _models.Count];
            float s = Mathf.Clamp(i % 7, 2f, _graph.Lanes[lane].Length - 2f);
            Vector3 pos = ShellBodyPositionAt(lane, s, info, GroundYAtLane(lane, s));
            TrafficPhysicsShell? shell = _bridge.SpawnShell(500, generation, info, new TrafficPoseSnapshot(
                pos, ShellRotationAt(lane, s), Vector3.Zero, Vector3.Zero));
            if (shell == null) {
                Check("R5", "spawn-cycle", false, $"cycle {i}: SpawnShell(500, gen={generation}) returned null");
                return;
            }

            generations.Add(shell.Generation);
            lastShell = shell;
            lastGeneration = generation;
            if (generation > 1) {
                staleRejected |= !_bridge.TryApplyPoseCommand(500, generation - 1, new TrafficPoseSnapshot(
                    pos + Vector3.Up * 5f, Quaternion.Identity, Vector3.Zero, Vector3.Zero));
            }

            await NextFrame();
            _bridge.DespawnShell(500);
            await NextFrame();
        }

        bool monotonic = true;
        for (int i = 1; i < generations.Count; i++) {
            if (generations[i] <= generations[i - 1]) {
                monotonic = false;
            }
        }

        await TwoFrames();
        bool lastHandleInvalid = lastShell == null || !IsInstanceValid(lastShell);
        int containerChildren = _bridge.ShellContainer != null && IsInstanceValid(_bridge.ShellContainer)
            ? _bridge.ShellContainer.GetChildCount()
            : -1;
        Check("R5", "spawn-despawn-no-leak",
            _bridge.LiveRigidBodyCount == 0 && _bridge.ActiveShellCount == 0 && containerChildren == 0
            && CountDescendants<RigidBody3D>(this) == 0,
            $"liveRigidBodies={_bridge.LiveRigidBodyCount} activeShells={_bridge.ActiveShellCount} " +
            $"containerChildren={containerChildren} rigidBodiesInScene={CountDescendants<RigidBody3D>(this)} " +
            $"spawns={_bridge.SpawnedShellCount} recycles={_bridge.RecycledShellCount}");
        Check("R5", "generation-monotonic", monotonic && generations.Count == DespawnCycles,
            $"cycles={generations.Count} lastGen={lastGeneration} monotonic={monotonic}");
        Check("R5", "old-handle-invalid", lastHandleInvalid && staleRejected,
            $"lastShellInstanceValid={!lastHandleInvalid} staleGenerationCommandRejected={staleRejected} " +
            $"bridgeRejectedStale={_bridge.RejectedStaleGenerationCount}");
    }

    // ================================================================== R6: 瞬移 500 m

    private async Task TestR6_TeleportAsync() {
        Log("TrafficPhysicsRealMapTest: R6 500 m teleport (streaming reload simulation)");
        int lane = _lanes[(_lanes.Count / 5) % _lanes.Count];
        TrafficModelInfo info = _models[2 % _models.Count];
        float s = Mathf.Clamp(_graph.Lanes[lane].Length * 0.25f, 2f, _graph.Lanes[lane].Length - 2f);
        Vector3 pos = ShellBodyPositionAt(lane, s, info, GroundYAtLane(lane, s));
        TrafficPhysicsShell? shell = _bridge.SpawnShell(600, 1, info, new TrafficPoseSnapshot(
            pos, ShellRotationAt(lane, s), CmdVelocityAt(lane, s), Vector3.Zero));
        if (shell == null) {
            Check("R6", "shell-spawned", false, "SpawnShell(600) returned null");
            return;
        }

        await TwoFrames();
        Vector3 target = pos + new Vector3(500f, 0f, 0f);
        float maxError = 0f;
        bool finite = true;
        for (int tick = 0; tick < 120; tick++) {
            _bridge.TryApplyPoseCommand(600, 1, new TrafficPoseSnapshot(
                target, ShellRotationAt(lane, s), Vector3.Zero, Vector3.Zero));
            await NextFrame();
            if (_bridge.TryGetState(600, out TrafficShellState state)) {
                maxError = Mathf.Max(maxError, (state.Position - target).Length());
                finite &= IsFinite(state.Position) && IsFinite(state.LinearVelocity) && IsFinite(state.AngularVelocity);
            } else {
                finite = false;
            }

            target += new Vector3(0.1f, 0f, 0f);
        }

        Check("R6", "teleport-no-latch", !_bridge.IsPhysicsOwned(600) && CountIncidents(600) == 0,
            $"phase={_bridge.GetPhase(600)} contactFrames={shell.ContactFrames} " +
            $"initialOverlap={shell.InitialOverlapDetected}");
        Check("R6", "teleport-pose-correct", maxError < 0.01f, $"max|pos-teleportTarget|={maxError:F5} m (threshold 0.01)");
        Check("R6", "teleport-finite", finite, "position/velocity/angular velocity all finite over 120 ticks");

        _bridge.DespawnShell(600);
        await TwoFrames();
    }

    // ================================================================== R7: 建筑碰撞重叠（Terrain 层混淆）

    /// <summary>
    /// R7：建筑碰撞体在 <see cref="WorldPhysicsLayers.StaticProp"/> 层（原 Terrain 层混淆已拆分）。
    /// 壳与建筑重叠时必须被判为相交并锁存，而不会被当"地面"过滤。
    ///
    /// <para>本用例重新加载同一区域但 <c>SpawnBuildings=true</c>，对 20 个车道出生位姿（已由
    /// <see cref="TrafficPhysicsBridge.TryResolveSpawnPose"/> 落地）做壳盒 shape query，统计
    /// "落在车道内但与建筑/非道路碰撞体相交"的位姿数；并反向验证 shape query 不是永远返回 clear：
    /// 把壳盒放到建筑碰撞体 AABB 中心（含若干偏移）必须被判为相交。</para>
    /// </summary>
    private async Task TestR7_BuildingOverlapAsync() {
        Log("TrafficPhysicsRealMapTest: R7 building overlap scan (reload region with SpawnBuildings=true)");

        // 释放 phase-1 的 chunk 节点（MapRoot 归场景所有，manager 自己不管销毁），再挂一个新的建筑专用 root。
        var scene = GetTree().CurrentScene;
        Node3D? mapRoot = scene?.GetNodeOrNull<Node3D>("MapRoot");
        if (mapRoot != null) {
            foreach (Node child in mapRoot.GetChildren()) {
                child.QueueFree();
            }
        }

        if (IsInstanceValid(_chunks)) {
            _chunks.QueueFree();
        }

        for (int i = 0; i < 6; i++) {
            await NextFrame();
        }

        var buildingRoot = new Node3D { Name = "MapRootBuildings" };
        (scene ?? (Node)this).AddChild(buildingRoot);
        await TwoFrames();

        _chunks = new WorldChunkManager {
            Name = "RealMapBuildings",
            MapPath = MapPath,
            MapRootPath = "../MapRootBuildings",
            ChunkSize = 256,
            LoadRadius = LoadRadius,
            UnloadRadius = LoadRadius * 2f,
            SpawnPrefabs = false,
            SpawnModels = false,
            SpawnBuildings = true,
            SpawnMovers = false,
            SpawnSigns = false,
            SpawnAllChunksOnReady = false,
            PreloadMetadataOnReady = true,
            StreamingEnabled = false,
        };
        AddChild(_chunks);
        _chunks.LoadMapMetadata();

        int frames = 0;
        while (frames < 1200) {
            _chunks.UpdateStreaming(_focus);
            if (_chunks.IsPositionLoaded(_focus) && CountBuildingColliders(buildingRoot) > 0) {
                break;
            }

            await NextFrame();
            frames++;
        }

        for (int i = 0; i < 60; i++) {
            await NextFrame();
        }

        int buildingColliders = CountBuildingColliders(buildingRoot);
        Log($"TrafficPhysicsRealMapTest: R7 building chunks loaded {frames} frames " +
            $"buildings={buildingColliders} chunks={_chunks.LoadedChunkCount}/{_chunks.TotalChunkCount}");
        Check("R7", "buildings-loaded", buildingColliders > 0,
            $"building colliders (StaticProp layer, name '*_col') in loaded region={buildingColliders}");

        // ---- 车道出生位姿 × 建筑 shape query
        int scanned = 0;
        int unclear = 0;
        int buildingOverlaps = 0;
        int resolveFailures = 0;
        var samples = new List<string>();
        for (int i = 0; i < Math.Min(CruiseShells, _lanes.Count); i++) {
            int lane = _lanes[(i * 7) % _lanes.Count];
            TrafficModelInfo info = _models[i % _models.Count];
            float ground = GroundYAtLane(lane, 0f);
            Vector3 bodyPos = ShellBodyPositionAt(lane, 0f, info, ground);
            var desired = new TrafficPoseSnapshot(
                bodyPos, ShellRotationAt(lane, 0f), Vector3.Zero, Vector3.Zero);
            if (!_bridge.TryResolveSpawnPose(info, desired, out TrafficPoseSnapshot resolved, out _)) {
                resolveFailures++;
                continue;
            }

            scanned++;
            if (!_bridge.IsSpawnPoseClear(info, resolved, out string why)) {
                unclear++;
                if (why.Contains("building-or-prop", StringComparison.Ordinal)) {
                    buildingOverlaps++;
                }

                if (samples.Count < 3) {
                    samples.Add($"lane={lane} {info.VehicleName}: {why}");
                }
            }
        }

        Check("R7", "lane-spawn-poses-clear", unclear == 0 && resolveFailures == 0,
            $"scanned={scanned} unclear={unclear} buildingOverlaps={buildingOverlaps} " +
            $"resolveFailures={resolveFailures} samples=[{(samples.Count == 0 ? "none" : string.Join(" | ", samples))}]");

        // ---- 检测器有效性：把壳盒放到建筑碰撞体 AABB 中心（含偏移）必须报相交
        StaticBody3D? building = FindBuildingCollider(buildingRoot);
        int plantedDetected = 0;
        string plantedWhy = "no building collider found";
        if (building != null && TryGetWorldAabbCenter(building, out Vector3 buildingCenter)) {
            Vector3[] offsets = {
                Vector3.Zero,
                new(1.5f, 0f, 0f), new(-1.5f, 0f, 0f),
                new(0f, 1.5f, 0f), new(0f, -1.5f, 0f),
                new(0f, 0f, 1.5f), new(0f, 0f, -1.5f),
                new(2.5f, 1.0f, 2.5f), new(-2.5f, 1.0f, -2.5f),
                new(2.5f, 1.0f, -2.5f), new(-2.5f, 1.0f, 2.5f),
            };
            foreach (Vector3 offset in offsets) {
                var planted = new TrafficPoseSnapshot(
                    buildingCenter + offset, Quaternion.Identity, Vector3.Zero, Vector3.Zero);
                if (!_bridge.IsSpawnPoseClear(_models[0], planted, out plantedWhy)) {
                    plantedDetected = 1;
                    break;
                }
            }
        }

        Check("R7", "shape-query-detects-building", plantedDetected == 1,
            $"planted shell box at building collider AABB centre reported unclear={plantedDetected == 1} " +
            $"detail=[{plantedWhy}] (proves IsSpawnPoseClear is not vacuous)");

        // ---- §7.3 检测手段：Traffic 层不会被运动学过滤（两车接触=事故），所以 Director 必须靠出生前
        // shape query 发现"运动学壳互相重叠"。验证 IsSpawnPoseClear 的 traffic 分类确实能报出来。
        int trafficLane = _lanes[0];
        TrafficModelInfo trafficInfo = _models[0];
        Vector3 trafficBase = ShellBodyPositionAt(trafficLane, 0f, trafficInfo, GroundYAtLane(trafficLane, 0f));
        _bridge.TryResolveSpawnPose(trafficInfo, new TrafficPoseSnapshot(
            trafficBase, ShellRotationAt(trafficLane, 0f), Vector3.Zero, Vector3.Zero),
            out TrafficPoseSnapshot occupiedPose, out _);
        TrafficPhysicsShell? ghost = _bridge.SpawnShell(700, 1, trafficInfo, occupiedPose);
        string trafficWhy = "SpawnShell(700) returned null";
        bool trafficDetected = false;
        if (ghost != null) {
            await TwoFrames();
            TrafficPoseSnapshot overlapping = occupiedPose with {
                Position = occupiedPose.Position + new Vector3(0.5f, 0f, 0f),
            };
            trafficDetected = !_bridge.IsSpawnPoseClear(trafficInfo, overlapping, out trafficWhy) &&
                              trafficWhy.Contains("traffic", StringComparison.Ordinal);
            _bridge.DespawnShell(700);
            await TwoFrames();
        }

        Check("R7", "shape-query-detects-shell-overlap", trafficDetected,
            $"overlapping live shell detected as unclear with traffic classification={trafficDetected} " +
            $"detail=[{trafficWhy}] (Director can use this to enforce 'kinematic shells never overlap')");
    }

    // ================================================================== helpers: setup

    private int PickSeedLane() {
        ReadOnlySpan<Lane> lanes = _graph.Lanes;
        int best = -1;
        float bestScore = 0f;
        for (int i = 0; i < lanes.Length; i++) {
            ref readonly Lane lane = ref lanes[i];
            if (lane.AiForbidden || lane.Length < 80f || lane.SampleCount < 2 || lane.Width < 2.5f) {
                continue;
            }

            float score = lane.MaxAbsCurvature * 1000f + Mathf.Min(lane.Length, 200f) * 0.01f;
            if (score > bestScore) {
                bestScore = score;
                best = i;
            }
        }

        return best;
    }

    private int CurviestLane() {
        int best = _lanes[0];
        float bestCurvature = _graph.Lanes[best].MaxAbsCurvature;
        foreach (int laneId in _lanes) {
            float curvature = _graph.Lanes[laneId].MaxAbsCurvature;
            if (curvature > bestCurvature) {
                bestCurvature = curvature;
                best = laneId;
            }
        }

        return best;
    }

    /// <summary>收集整条 lane 都落在已加载 chunk 内的候选车道（R1/R2/R3/R5/R6 只在其中跑）。</summary>
    private async Task CollectCandidatesAsync() {
        await NextFrame();
        ReadOnlySpan<Lane> lanes = _graph.Lanes;
        for (int i = 0; i < lanes.Length; i++) {
            ref readonly Lane lane = ref lanes[i];
            if (lane.AiForbidden || lane.Length < 40f || lane.SampleCount < 2 || lane.Width < 2.5f) {
                continue;
            }

            if (!_graph.TryGetSamples(lane.Id, out ReadOnlySpan<LaneSample> samples) || samples.Length < 2) {
                continue;
            }

            bool loaded = true;
            int stride = Mathf.Max(1, samples.Length / 4);
            for (int k = 0; k < samples.Length; k += stride) {
                if (!_chunks.IsPositionLoaded(FsVec.ToGodot(samples[k].Position))) {
                    loaded = false;
                    break;
                }
            }

            if (loaded) {
                _lanes.Add(lane.Id);
            }
        }

        Log($"TrafficPhysicsRealMapTest: candidate lanes in loaded region={_lanes.Count} " +
                 $"chunks={_chunks.LoadedChunkCount}/{_chunks.TotalChunkCount}");
    }

    /// <summary>在候选车道上打向下射线，确认 lane graph 高度与真实 road/terrain 碰撞面一致；返回命中数。</summary>
    private async Task<int> CalibrateGroundAsync() {
        int hits = 0;
        int probes = Math.Min(8, _lanes.Count);
        for (int i = 0; i < probes; i++) {
            int lane = _lanes[i * Math.Max(1, _lanes.Count / probes) % _lanes.Count];
            float s = _graph.Lanes[lane].Length * 0.5f;
            Vector3 lanePos = LanePosition(lane, s);
            bool hit = TryRaycastGround(lanePos + Vector3.Up * 3f, out float groundY, out string collider);
            Log($"TrafficPhysicsRealMapTest: ground probe lane={lane} s={s:F1} laneY={lanePos.Y:F3} " +
                     $"hit={hit} groundY={groundY:F3} delta={groundY - lanePos.Y:F3} collider={collider}");
            if (hit) {
                hits++;
                _laneGroundOffsets[lane] = groundY - lanePos.Y;
            }

            await NextFrame();
        }

        return hits;
    }

    /// <summary>某条 lane 在 s 处的真实碰撞地面高度（每 lane 缓存一次偏移，避免每帧射线）。</summary>
    private float GroundYAtLane(int lane, float s) {
        Vector3 lanePos = LanePosition(lane, s);
        if (_laneGroundOffsets.TryGetValue(lane, out float offset)) {
            return lanePos.Y + offset;
        }

        if (TryRaycastGround(lanePos + Vector3.Up * 3f, out float groundY, out _)) {
            _laneGroundOffsets[lane] = groundY - lanePos.Y;
            return groundY;
        }

        _laneGroundOffsets[lane] = 0f;
        return lanePos.Y;
    }

    private bool TryRaycastGround(Vector3 above, out float groundY, out string collider) {
        groundY = 0f;
        collider = "none";
        PhysicsDirectSpaceState3D? space = GetWorld3D()?.DirectSpaceState;
        if (space == null) {
            return false;
        }

        var query = PhysicsRayQueryParameters3D.Create(
            above, above + Vector3.Down * 12f, WorldPhysicsLayers.VehicleGroundMask);
        query.CollideWithAreas = false;
        Godot.Collections.Dictionary hit = space.IntersectRay(query);
        if (hit.Count == 0 || !hit.TryGetValue("position", out Variant hitPosition)) {
            return false;
        }

        groundY = hitPosition.AsVector3().Y;
        collider = hit.TryGetValue("collider", out Variant hitCollider) && hitCollider.AsGodotObject() is Node node
            ? node.Name.ToString()
            : "?";
        return true;
    }

    // ================================================================== helpers: lane poses

    private LaneFrame GraphFrame(int lane, float s) {
        if (_graph.TryGetFrame(lane, s, out LaneFrame frame)) {
            return frame;
        }

        if (_graph.TryGetSamples(lane, out ReadOnlySpan<LaneSample> samples) && samples.Length > 0) {
            LaneSample sample = samples[0];
            return new LaneFrame(sample.Position, sample.Forward, GraphMath.Right(sample.Forward),
                GraphMath.Up(sample.Forward, GraphMath.Right(sample.Forward)), s);
        }

        return new LaneFrame(default, new Vec3(0f, 0f, 1f), new Vec3(1f, 0f, 0f), new Vec3(0f, 1f, 0f), s);
    }

    private Vector3 LanePosition(int lane, float s) => FsVec.ToGodot(GraphFrame(lane, s).Position);

    private Vector3 LaneForward(int lane, float s) => FsVec.ToGodot(GraphFrame(lane, s).Forward).Normalized();

    private Vector3 CmdVelocityAt(int lane, float s) => LaneForward(lane, s) * CruiseSpeed;

    private Vector3 ShellBodyPositionAt(int lane, float s, TrafficModelInfo info, float groundY,
                                        float lateralOffset = 0f) {
        LaneFrame frame = GraphFrame(lane, s);
        Vector3 position = FsVec.ToGodot(frame.Position);
        Vector3 right = FsVec.ToGodot(frame.Right).Normalized();
        Vector3 bodyPos = position + right * lateralOffset;
        // 盒底贴真实碰撞面：bodyY = 真实地面 + (halfY - shellCenter.Y)。
        bodyPos.Y = groundY + (info.CollisionShellHalfExtents.Y - info.CollisionShellCenter.Y);
        return bodyPos;
    }

    private Quaternion ShellRotationAt(int lane, float s) {
        LaneFrame frame = GraphFrame(lane, s);
        Vector3 forward = FsVec.ToGodot(frame.Forward).Normalized();
        Vector3 up = FsVec.ToGodot(frame.Up).Normalized();
        Vector3 x = up.Cross(forward).Normalized();
        return new Basis(x, up, forward).GetRotationQuaternion();
    }

    private static Quaternion RotationFromForward(Vector3 forward) {
        Vector3 f = forward.Normalized();
        Vector3 x = Vector3.Up.Cross(f).Normalized();
        return new Basis(x, Vector3.Up, f).GetRotationQuaternion();
    }

    // ================================================================== helpers: misc

    private int NextLane(int fromLane, HashSet<int> used) {
        Vector3 from = LanePosition(fromLane, _graph.Lanes[fromLane].Length);
        int best = -1;
        float bestDistance = float.MaxValue;
        foreach (int candidate in _lanes) {
            if (used.Contains(candidate) || candidate == fromLane) {
                continue;
            }

            float distance = LanePosition(candidate, 0f).DistanceTo(from);
            if (distance < bestDistance) {
                bestDistance = distance;
                best = candidate;
            }
        }

        return best;
    }

    private TrafficPhysicsBridge NewBridge(string name) {
        var bridge = new TrafficPhysicsBridge { Name = name };
        bridge.ShellLatched += OnShellLatched;
        AddChild(bridge);
        return bridge;
    }

    private void OnShellLatched(TrafficIncidentRequest incident) {
        _incidents.Add(incident);
        Log($"[TrafficPhysicsRealMapTest] ShellLatched id={incident.Id} gen={incident.Generation} " +
                 $"frame={incident.Frame} contacts={incident.ContactCount} impulse={incident.Impulse.Length():F1} " +
                 $"vehicle={incident.VehicleName} " +
                 $"v=({incident.LinearVelocity.X:F2},{incident.LinearVelocity.Y:F2},{incident.LinearVelocity.Z:F2})");
    }

    private int CountIncidents(int id) {
        int count = 0;
        foreach (TrafficIncidentRequest incident in _incidents) {
            if (incident.Id == id) {
                count++;
            }
        }

        return count;
    }

    private bool AllKinematic(int firstId, int count) {
        for (int i = 0; i < count; i++) {
            if (_bridge.GetPhase(firstId + i) != TrafficShellPhase.Kinematic) {
                return false;
            }
        }

        return true;
    }

    private async Task CloseAsync() {
        if (_bridge != null && IsInstanceValid(_bridge)) {
            _bridge.DespawnAll();
            await TwoFrames();
            _bridge.QueueFree();
            await TwoFrames();
        }
    }

    private RigidBody3D CreatePlayer(Vector3 position, Vector3 velocity, Quaternion rotation) {
        var body = new RigidBody3D {
            Name = "TestPlayer",
            Mass = PlayerMassKg,
            CollisionLayer = WorldPhysicsLayers.Vehicle,
            CollisionMask = WorldPhysicsLayers.Road | WorldPhysicsLayers.Traffic,
            GravityScale = 0f,
            CanSleep = false,
            ContinuousCd = true,
            LinearDamp = 0f,
            AngularDamp = 0f,
            LinearDampMode = RigidBody3D.DampMode.Replace,
            AngularDampMode = RigidBody3D.DampMode.Replace,
            PhysicsMaterialOverride = new PhysicsMaterial { Friction = 0f, Bounce = 0f },
        };
        body.AddChild(new CollisionShape3D {
            Shape = new BoxShape3D { Size = new Vector3(2.5f, 3f, 12f) },
        });
        AddChild(body);
        body.GlobalPosition = position;
        body.GlobalBasis = new Basis(rotation);
        body.LinearVelocity = velocity;
        return body;
    }

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    private async Task NextFrame() => await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame);

    private async Task TwoFrames() {
        await NextFrame();
        await NextFrame();
    }

    private static int CountDescendants<T>(Node root) where T : Node {
        int count = 0;
        foreach (Node child in root.GetChildren()) {
            if (child is T) {
                count++;
            }

            count += CountDescendants<T>(child);
        }

        return count;
    }

    /// <summary>
    /// Building colliders are created by <c>BuildingSpawner.cs</c> through
    /// <c>RoadCollisionBuilder.CreateStaticBody(mesh, WorldPhysicsLayers.StaticProp, name + "_col")</c>:
    /// they live on the dedicated StaticProp layer (not Terrain) and their node name ends with
    /// <c>_col</c>.
    /// </summary>
    private static bool IsBuildingCollider(StaticBody3D body) =>
        body.CollisionLayer == WorldPhysicsLayers.StaticProp &&
        body.Name.ToString().EndsWith("_col", StringComparison.Ordinal);

    private static int CountBuildingColliders(Node root) {
        int count = 0;
        foreach (Node child in root.GetChildren()) {
            if (child is StaticBody3D body && IsBuildingCollider(body)) {
                count++;
            }

            count += CountBuildingColliders(child);
        }

        return count;
    }

    private static StaticBody3D? FindBuildingCollider(Node root) {
        foreach (Node child in root.GetChildren()) {
            if (child is StaticBody3D body && IsBuildingCollider(body)) {
                return body;
            }

            StaticBody3D? nested = FindBuildingCollider(child);
            if (nested != null) {
                return nested;
            }
        }

        return null;
    }

    /// <summary>World-space centre of the first collision shape's AABB approximation.</summary>
    private static bool TryGetWorldAabbCenter(StaticBody3D body, out Vector3 center) {
        center = body.GlobalPosition;
        foreach (Node child in body.GetChildren()) {
            if (child is not CollisionShape3D shape || shape.Shape == null) {
                continue;
            }

            Vector3 localCenter;
            if (shape.Shape is BoxShape3D) {
                localCenter = Vector3.Zero;
            } else if (shape.Shape is ConcavePolygonShape3D concave) {
                Vector3[] faces = concave.GetFaces();
                if (faces.Length == 0) {
                    continue;
                }

                Vector3 min = faces[0];
                Vector3 max = faces[0];
                foreach (Vector3 point in faces) {
                    min = min.Min(point);
                    max = max.Max(point);
                }

                localCenter = (min + max) * 0.5f;
            } else {
                continue;
            }

            center = body.GlobalTransform * (shape.Transform * localCenter);
            return true;
        }

        return false;
    }

    private string DescribeLane(int laneId) {
        if ((uint)laneId >= (uint)_graph.LaneCount) {
            return $"lane#{laneId} (invalid)";
        }

        Lane lane = _graph.Lanes[laneId];
        return $"lane#{lane.Id} len={lane.Length:F1} m width={lane.Width:F2} curv={lane.MaxAbsCurvature:F4} " +
               $"limit={lane.SpeedLimit:F1} m/s kind={lane.Kind} origin={lane.SourceOrigin}";
    }

    /// <summary>
    /// Optional progress mirror: when <c>BUSDRIVER_REALMAP_PROGRESS=&lt;path&gt;</c> is set, every line is
    /// appended to that file immediately. Godot's managed <c>GD.Print</c> is block-buffered when stdout is
    /// redirected, so a headless run that is still working looks frozen; the mirror makes progress visible
    /// without touching stdout behaviour.
    /// </summary>
    private static readonly string ProgressPath = Godot.OS.GetEnvironment("BUSDRIVER_REALMAP_PROGRESS");

    /// <summary>
    /// Writes one line to stdout and flushes immediately. When Godot's stdout is redirected to a
    /// file, GD.Print buffers (4 KB blocks), so a long-running headless run appears frozen with an
    /// almost empty log. Flushing per line keeps progress observable (and costs nothing measurable
    /// at our ~1 line/frame rate).
    /// </summary>
    private static void Log(string message) {
        GD.Print(message);
        Console.Out.Flush();
        if (!string.IsNullOrEmpty(ProgressPath)) {
            try {
                System.IO.File.AppendAllText(ProgressPath, message + "\n");
            } catch (Exception) {
                // Progress mirroring must never break the test.
            }
        }
    }

    private void Check(string scenario, string name, bool condition, string detail) {
        _checks++;
        Log($"[TrafficPhysicsRealMapTest] {scenario} {name}: {(condition ? "PASS" : "FAIL")} | {detail}");
        if (!condition) {
            _failures.Add($"{scenario} {name}: {detail}");
        }
    }

    private sealed class ShellCruiseState {
        public int Id;
        public int Lane;
        public float S;
        public TrafficPhysicsShell? Shell;
        public TrafficModelInfo Info = null!;
        public Vector3 Expected;
    }
}
