using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using BusDriver.Core;
using BusDriver.Core.traffic.simulation;
using BusDriver.Vehicle;
using BusDriver.World;
using Godot;

namespace BusDriver.Traffic.Dev.P4;

/// <summary>
/// P4 物理桥接无头回归（task-7）：AI 车有限质量碰撞壳 + <c>_IntegrateForces</c> 碰撞接管。
///
/// 运行：
///   Godot_v4.8-beta1_mono_win64_console.exe --path . --headless --fixed-fps 60 scenes/dev/TrafficPhysicsBridgeTest.tscn
///
/// 覆盖（任务验收项一一对应）：
///   T1 无接触：壳按目标位姿走，位姿误差 &lt; 1e-2，且没有整车动力学子节点
///   T2 20 km/h 正撞：首次有限质量冲量非零、壳/玩家收敛速度对理论值与 P0 基线一致、动量守恒
///   T3 锁存后 100 次目标命令全部被拒、位姿/速度不再被命令改写、同一 instance/shape、custom_integrator=false
///   T4 锁存后重力恢复：空中锁存的壳下落并落地，不悬空
///   T5 旧 generation 命令无效（重生后旧命令必须被拒）
///   T6 初始重叠给出显式诊断（不静默穿透）
///   T7 质量极大对照：1e6 kg 壳可被检测器识别为"无限质量墙"（非合格路线，仅诊断）
///   T8 回收：DespawnAll 后 RigidBody3D 节点数归零
///   T9 连续两次锁存/重建安全（同 id 两个 generation）
///   T10 接管后残骸被路面摩擦刹住（不再无限滑行）、渲染模型抬回轮平面（轮胎不陷地）
///   T11 退出接管：同一 body 切回车道运动学、命令重新生效、渲染过渡回车道插值
/// </summary>
public partial class TrafficPhysicsBridgeTestScene : Node3D {
    private const float Dt = 1f / 60f;
    private const float PlayerMass = 12000f;
    private static readonly Vector3 PlayerSize = new(2.5f, 3f, 12f);
    private const float KmhToMs = 1f / 3.6f;
    private const string TestVehicle = "/vehicle/ai/ford_taurus";

    private readonly List<string> _failures = new();
    private int _checks;
    private int _fails;
    private TrafficModelInfo? _info;
    private StaticBody3D _ground = null!;
    private readonly List<TrafficIncidentRequest> _incidents = new();

    public override async void _Ready() {
        int exitCode = 2;
        try {
            await RunAllAsync();
            exitCode = _fails == 0 ? 0 : 1;
        } catch (Exception e) {
            GD.PrintErr($"[TrafficPhysicsTest] unhandled exception: {e}");
            _fails++;
            exitCode = 1;
        }

        GD.Print($"[TrafficPhysicsTest] checks={_checks} failed={_fails}");
        foreach (string failure in _failures) {
            GD.PrintErr($"[TrafficPhysicsTest] FAILED - {failure}");
        }
        GD.Print($"TrafficPhysicsBridgeTest {(_fails == 0 ? "PASS" : "FAIL")}");
        // SceneTree.Quit（不是 System.Environment.Exit）：在 Godot 帧内退出 CLR 会触发
        // "managed code after the .NET runtime thread state has been destroyed"，进程码丢失。
        GetTree().Quit(exitCode);
    }

    // ================================================================== driver

    private async Task RunAllAsync() {
        GD.Print("[TrafficPhysicsTest] ===== TrafficPhysicsBridgeTest: AI traffic finite-mass shell + IF collision takeover =====");
        if (!GamePaths.Vfs.Exists("def/world/prefab.def")) {
            GamePaths.MountGameData();
        }
        GD.Print($"[TrafficPhysicsTest] base: {GamePaths.BasePath}");
        Check("world", "game-data-mounted", GamePaths.Vfs.Exists("def/world/prefab.def"), $"base={GamePaths.BasePath}");

        CreateWorld();
        await NextFrame();

        try {
            _info = TrafficAssetLibrary.Load(TestVehicle);
        } catch (Exception e) {
            GD.PrintErr($"[TrafficPhysicsTest] cannot load {TestVehicle}: {e.Message}");
            _info = null;
        }
        Check("asset", "test-vehicle-loaded", _info != null,
            _info == null
                ? $"failed to load {TestVehicle}"
                : $"{_info.VehicleName} mass={_info.MassKg:F0}kg bodySize=({_info.BodySize.X:F2},{_info.BodySize.Y:F2},{_info.BodySize.Z:F2}) " +
                  $"shellSize=({_info.CollisionShellSize.X:F2},{_info.CollisionShellSize.Y:F2},{_info.CollisionShellSize.Z:F2}) " +
                  $"shellCenter=({_info.CollisionShellCenter.X:F2},{_info.CollisionShellCenter.Y:F2},{_info.CollisionShellCenter.Z:F2}) " +
                  $"inertia=({_info.InertiaKgM2.X:F0},{_info.InertiaKgM2.Y:F0},{_info.InertiaKgM2.Z:F0})");
        if (_info == null) {
            return;
        }
        Check("asset", "test-vehicle-has-collision-shell", _info.HasCollisionShell,
            $"primaryCollisionBox={( _info.PrimaryCollisionBox != null ? "present" : "missing" )}");

        await TestT1_KinematicFollowAsync();
        await TestT2_FrontalCollisionAsync();
        await TestT3_LatchRejectsCommandsAsync();
        await TestT4_GravityRestoredAsync();
        await TestT5_StaleGenerationAsync();
        await TestT6_InitialOverlapAsync();
        await TestT7_InfiniteMassDiagnosticAsync();
        await TestT8_RecycleAsync();
        await TestT9_TwoLatchesAsync();
        await TestT10_LatchedWreckDeceleratesAsync();
        await TestT11_ExitPhysicsOwnedAsync();
        await TestT12_ReenterPhysicsOwnedAsync();
        await TestT13_StaticPropLatchAndCeilingProbeAsync();
        await TestT14_SubstepInterpolationAsync();
        await TestT15_PreImpactTrafficContactAsync();

        int rb = CountDescendants<RigidBody3D>(this);
        Check("world", "no-rigid-bodies-left", rb == 0, $"RigidBody3D descendants at end = {rb}");
    }

    // ================================================================== T1

    private async Task TestT1_KinematicFollowAsync() {
        TrafficPhysicsBridge bridge = NewBridge("Bridge_T1");
        Vector3 boxCenter = new(0f, 1f, 0f);
        Vector3 bodyStart = bodyCenterToBody(boxCenter);
        const float speed = 8f;
        TrafficPhysicsShell? shell = bridge.SpawnShell(1, 1, _info!, new TrafficPoseSnapshot(
            bodyStart, Quaternion.Identity, new Vector3(0f, 0f, speed), Vector3.Zero));
        Check("T1", "shell-spawned", shell != null, shell == null ? "SpawnShell returned null" : $"id=1 gen=1");
        if (shell == null) {
            return;
        }

        float maxError = 0f;
        int rejected = 0;
        for (int i = 0; i < 60; i++) {
            Vector3 targetPos = bodyStart + new Vector3(0f, 0f, speed * (i * Dt));
            if (!bridge.TryApplyPoseCommand(1, 1, new TrafficPoseSnapshot(
                    targetPos, Quaternion.Identity, new Vector3(0f, 0f, speed), Vector3.Zero))) {
                rejected++;
            }
            await NextFrame();
            // CustomIntegrator=true 时 _IntegrateForces 里写的 Transform 就是该物理步的最终位姿
            // （默认力积分被关闭，不会再加 v*dt）；实测 T1 第一版把期望写成 pos+v*dt 得到恒定 0.1333 m 偏差。
            Vector3 expected = targetPos;
            float error = (shell.GlobalPosition - expected).Length();
            maxError = Mathf.Max(maxError, error);
        }

        float endZ = shell.GlobalPosition.Z;
        Check("T1", "kinematic-pose-error", maxError < 1e-2f,
            $"max|pos-target|={maxError:F5} m over 60 frames (threshold 1e-2), rejected commands={rejected}");
        Check("T1", "no-physics-takeover", !shell.PhysicsOwned && bridge.GetPhase(1) == TrafficShellPhase.Kinematic,
            $"phase={bridge.GetPhase(1)} owned={shell.PhysicsOwned} contactFrames={shell.ContactFrames}");
        Check("T1", "no-vehicle-dynamics", shell.GetChildCount() == 1
                                         && shell.GetChild(0) is CollisionShape3D { Shape: BoxShape3D },
            $"shell children={shell.GetChildCount()} (expect 1 CollisionShape3D/BoxShape3D, i.e. no wheel/suspension/engine nodes)");
        Check("T1", "kinematic-velocity-matches-target", Mathf.Abs(shell.LinearVelocity.Z - speed) < 0.1f,
            $"end z={endZ:F3} m, linearVelocity=({shell.LinearVelocity.X:F3},{shell.LinearVelocity.Y:F3},{shell.LinearVelocity.Z:F3}) m/s target={speed:F1}");
        Check("T1", "custom-integrator-during-kinematic", shell.CustomIntegrator,
            $"custom_integrator={shell.CustomIntegrator} gravityScale={shell.GravityScale}");
        await CloseAsync(bridge);
    }

    // ================================================================== T2

    private async Task TestT2_FrontalCollisionAsync() {
        TrafficPhysicsBridge bridge = NewBridge("Bridge_T2");
        IncidentLog incidents = CaptureIncidents(bridge);
        const float playerSpeed = 20f * KmhToMs;   // 5.556 m/s

        Vector3 boxCenter = new(0f, 1f, 0f);
        Vector3 shellBody = bodyCenterToBody(boxCenter);
        TrafficPhysicsShell? shell = bridge.SpawnShell(2, 1, _info!, new TrafficPoseSnapshot(
            shellBody, Quaternion.Identity, Vector3.Zero, Vector3.Zero));
        Check("T2", "shell-spawned", shell != null, shell == null ? "SpawnShell returned null" : $"id=2 gen=1");
        if (shell == null) {
            return;
        }

        RigidBody3D player = CreatePlayer(boxCenter + new Vector3(0f, 0f, 12f), new Vector3(0f, 0f, -playerSpeed));
        float shellMass = shell.Mass;
        int frames = 0;
        int latchFrame = -1;
        while (!shell.PhysicsOwned && frames < 300) {
            bridge.TryApplyPoseCommand(2, 1, new TrafficPoseSnapshot(shellBody, Quaternion.Identity, Vector3.Zero, Vector3.Zero));
            await NextFrame();
            frames++;
        }
        latchFrame = shell.LatchFrame;
        Check("T2", "latch-happened", shell.PhysicsOwned,
            $"owned={shell.PhysicsOwned} latchFrame={latchFrame} runFrames={frames} contacts={shell.FirstContactCount} " +
            $"impulse={shell.FirstContactImpulse.Length():F1} N*s");

        TrafficPoseSnapshot parked = new(shellBody, Quaternion.Identity, Vector3.Zero, Vector3.Zero);
        bool rejectedRightAfterLatch = !bridge.TryApplyPoseCommand(2, 1, parked);

        // 锁存后继续 60 帧让速度收敛（重力恢复使壳落地，z 分量不受影响）；每帧都尝试写车道目标。
        int postLatchAttempts = 0;
        int postLatchAccepted = 0;
        for (int i = 0; i < 60; i++) {
            postLatchAttempts++;
            if (bridge.TryApplyPoseCommand(2, 1, parked)) {
                postLatchAccepted++;
            }
            await NextFrame();
        }

        float shellVz = shell.LinearVelocity.Z;
        float playerVz = player.LinearVelocity.Z;
        float momentumBefore = PlayerMass * -playerSpeed;
        float momentumAfter = shellMass * shellVz + PlayerMass * playerVz;
        float momentumError = Mathf.Abs(momentumAfter - momentumBefore) / Mathf.Abs(momentumBefore);
        float theory = momentumBefore / (PlayerMass + shellMass);   // 完全非弹性共同速度
        float relErrTheory = Mathf.Abs(shellVz - theory) / Mathf.Abs(theory);
        // P0 基线（同样 1500kg 壳 / 12000kg 玩家 / 20km/h）实测壳终速。
        const float p0BaselineVz = -5.244f;
        float relErrBaseline = Mathf.Abs(shellVz - p0BaselineVz) / Mathf.Abs(p0BaselineVz);

        Check("T2", "first-contact-impulse-nonzero",
            shell.FirstContactCount > 0 && shell.FirstContactImpulse.Length() > 1000f,
            $"contacts={shell.FirstContactCount} |impulse|={shell.FirstContactImpulse.Length():F1} N*s (threshold 1000)");
        string incidentDetail = incidents.Count > 0
            ? $"incidents={incidents.Count} first=id{incidents[0].Id}/gen{incidents[0].Generation}/f{incidents[0].Frame} " +
              $"imp={incidents[0].Impulse.Length():F1} v=({incidents[0].LinearVelocity.X:F2},{incidents[0].LinearVelocity.Y:F2},{incidents[0].LinearVelocity.Z:F2})"
            : $"incidents={incidents.Count} (<none>)";
        Check("T2", "incident-raised-once", incidents.Count == 1, incidentDetail);
        if (incidents.Count > 0) {
            Check("T2", "incident-payload", incidents[0].Id == 2 && incidents[0].Generation == 1
                                           && incidents[0].ContactCount > 0,
                $"Id={incidents[0].Id} Generation={incidents[0].Generation} contacts={incidents[0].ContactCount} " +
                $"frame={incidents[0].Frame} vehicle={incidents[0].VehicleName}");
        }
        Check("T2", "shell-finite-mass-speed",
            relErrTheory < 0.10f && relErrBaseline < 0.05f,
            $"shell vz={shellVz:F4} m/s theory(inelastic)={theory:F4} ({relErrTheory * 100f:F1}% err) " +
            $"P0-baseline={p0BaselineVz:F4} ({relErrBaseline * 100f:F1}% err) player vz={playerVz:F4}");
        Check("T2", "momentum-conserved", momentumError < 0.02f,
            $"p_before={momentumBefore:F1} p_after={momentumAfter:F1} err={momentumError * 100f:F2}% " +
            $"(shell {shellMass:F0}kg vz {shellVz:F3} / player {PlayerMass:F0}kg vz {playerVz:F3})");
        Check("T2", "player-and-shell-common-velocity",
            Mathf.Abs(shellVz - playerVz) < 1.0f,
            $"|v_shell-v_player|={Mathf.Abs(shellVz - playerVz):F3} m/s (Jolt penetration recovery leaves a small separation)");
        Check("T2", "latch-frame-command-rejected", rejectedRightAfterLatch && bridge.RejectedOwnedCommandCount >= 1,
            $"command right after latch accepted={!rejectedRightAfterLatch} " +
            $"rejectedOwned={bridge.RejectedOwnedCommandCount} phase={bridge.GetPhase(2)}");
        Check("T2", "post-latch-commands-all-rejected", postLatchAttempts == 60 && postLatchAccepted == 0,
            $"attempts={postLatchAttempts} accepted={postLatchAccepted} rejectedOwned={bridge.RejectedOwnedCommandCount} " +
            $"ownedAttempts={shell.OwnedCommandAttempts}");
        // 锁存当帧交给 P2/渲染侧的是 Jolt 物理状态（不是车道目标）：事件载荷必须等于锁存瞬间的速度/位置，
        // 且事件必须由 bridge 在 _PhysicsProcess 同帧派发（否则 Director 会晚一帧看到接管，正是 P0.0 run3 的坏路径）。
        if (incidents.Count > 0) {
            TrafficIncidentRequest first = incidents[0];
            Check("T2", "incident-dispatched-in-physics-process",
                incidents.DispatchFrames[0] == first.Frame,
                $"dispatchFrame={incidents.DispatchFrames[0]} incidentFrame={first.Frame} latchFrame={shell.LatchFrame}");
            Check("T2", "latch-frame-incident-carries-physics-state",
                first.Frame == shell.LatchFrame
                && (first.LinearVelocity - shell.LatchLinearVelocity).Length() < 1e-3f
                && (first.Position - shell.LatchPosition).Length() < 1e-3f,
                $"inc f={first.Frame} v=({first.LinearVelocity.X:F3},{first.LinearVelocity.Y:F3},{first.LinearVelocity.Z:F3}) " +
                $"shell latch f={shell.LatchFrame} v=({shell.LatchLinearVelocity.X:F3},{shell.LatchLinearVelocity.Y:F3},{shell.LatchLinearVelocity.Z:F3}) " +
                $"dv={(first.LinearVelocity - shell.LatchLinearVelocity).Length():F5}");
        }
        Check("T2", "no-writes-after-latch",
            shell.WritesAfterLatch == 0 && shell.OwnedCommandAttempts == postLatchAttempts + 1,
            $"writesAfterLatch={shell.WritesAfterLatch} ownedAttempts={shell.OwnedCommandAttempts} " +
            $"(60 settle attempts + 1 right-after-latch) appliedCommands={shell.AppliedCommands} bridgeAccepted={bridge.AcceptedCommandCount}");
        Check("T2", "shell-became-dynamic", !shell.CustomIntegrator && Mathf.Abs(shell.GravityScale - 1f) < 1e-4f,
            $"custom_integrator={shell.CustomIntegrator} gravityScale={shell.GravityScale} phase={bridge.GetPhase(2)}");
        await CloseAsync(bridge, player);
    }

    // ================================================================== T3

    private async Task TestT3_LatchRejectsCommandsAsync() {
        TrafficPhysicsBridge bridge = NewBridge("Bridge_T3");
        Vector3 boxCenter = new(0f, 1f, 0f);
        Vector3 shellBody = bodyCenterToBody(boxCenter);
        TrafficPhysicsShell? shell = bridge.SpawnShell(3, 1, _info!, new TrafficPoseSnapshot(
            shellBody, Quaternion.Identity, Vector3.Zero, Vector3.Zero));
        if (shell == null) {
            Check("T3", "shell-spawned", false, "SpawnShell returned null");
            return;
        }
        // 出生即重叠（故意）→ 第一个物理步就锁存，随后撤掉玩家让壳落到地面静止。
        RigidBody3D player = CreatePlayer(boxCenter + new Vector3(0.2f, 0f, 0f), Vector3.Zero, gravity: 0f);
        for (int i = 0; i < 3 && !shell.PhysicsOwned; i++) {
            await NextFrame();
        }
        player.QueueFree();
        for (int i = 0; i < 40; i++) {
            await NextFrame();
        }

        Check("T3", "latched-at-rest", shell.PhysicsOwned,
            $"owned={shell.PhysicsOwned} latchFrame={shell.LatchFrame} contacts={shell.FirstContactCount} impulse={shell.FirstContactImpulse.Length():F1}");

        ulong instanceId = shell.GetInstanceId();
        Vector3 posBefore = shell.GlobalPosition;
        Vector3 velBefore = shell.LinearVelocity;
        Quaternion rotBefore = shell.GlobalBasis.GetRotationQuaternion();
        long accepted = 0;
        int rejectedOwned = 0;
        for (int i = 0; i < 100; i++) {
            Vector3 hijack = posBefore + new Vector3(0f, 0f, 50f + i);
            if (bridge.TryApplyPoseCommand(3, 1, new TrafficPoseSnapshot(
                    hijack, Quaternion.Identity, new Vector3(0f, 0f, 30f), new Vector3(0f, 2f, 0f)))) {
                accepted++;
            } else {
                rejectedOwned++;
            }
        }
        await NextFrame();
        Vector3 posAfter = shell.GlobalPosition;
        Vector3 velAfter = shell.LinearVelocity;
        Quaternion rotAfter = shell.GlobalBasis.GetRotationQuaternion();

        Check("T3", "all-100-commands-rejected", accepted == 0 && rejectedOwned == 100,
            $"accepted={accepted} rejected={rejectedOwned} bridgeRejectedOwned={bridge.RejectedOwnedCommandCount} " +
            $"shellOwnedAttempts={shell.OwnedCommandAttempts} shellWritesAfterLatch={shell.WritesAfterLatch}");
        Check("T3", "pose-not-commanded", (posAfter - posBefore).Length() < 0.02f,
            $"|dpos|={(posAfter - posBefore).Length():F5} m (threshold 0.02; commands asked +{50f:F0}..{149f:F0} m)");
        Check("T3", "velocity-not-commanded", (velAfter - velBefore).Length() < 0.3f,
            $"|dvel|={(velAfter - velBefore).Length():F4} m/s (threshold 0.3; commands asked 30 m/s) " +
            $"v=({velAfter.X:F3},{velAfter.Y:F3},{velAfter.Z:F3})");
        Check("T3", "yaw-not-commanded", Mathf.Abs(rotAfter.AngleTo(rotBefore)) < 0.02f,
            $"|drot|={rotAfter.AngleTo(rotBefore):F5} rad (commands asked 2 rad/s angular)");
        var shapeChild = shell.GetChildCount() > 0 ? shell.GetChild(0) as CollisionShape3D : null;
        var boxShape = shapeChild?.Shape as BoxShape3D;
        bool sameShape = shapeChild != null && boxShape != null
                         && Mathf.Abs(boxShape.Size.X - _info!.CollisionShellSize.X) < 1e-3f;
        Check("T3", "same-body-and-shape", shell.GetInstanceId() == instanceId
                                       && shell.GetChildCount() == 1
                                       && sameShape,
            $"instanceId={shell.GetInstanceId()} sameInstance={shell.GetInstanceId() == instanceId} " +
            $"children={shell.GetChildCount()} shapeSize={(boxShape != null ? boxShape.Size.ToString() : "n/a")} " +
            $"assetShellSize={_info!.CollisionShellSize.ToString()}");
        Check("T3", "custom-integrator-off", !shell.CustomIntegrator, $"custom_integrator={shell.CustomIntegrator}");
        await CloseAsync(bridge);
    }

    // ================================================================== T4

    private async Task TestT4_GravityRestoredAsync() {
        TrafficPhysicsBridge bridge = NewBridge("Bridge_T4");
        Vector3 boxCenter = new(0f, 8f, 0f);
        Vector3 shellBody = bodyCenterToBody(boxCenter);
        TrafficPhysicsShell? shell = bridge.SpawnShell(4, 1, _info!, new TrafficPoseSnapshot(
            shellBody, Quaternion.Identity, Vector3.Zero, Vector3.Zero));
        if (shell == null) {
            Check("T4", "shell-spawned", false, "SpawnShell returned null");
            return;
        }
        // 空中横向撞击 → 锁存（不在出生帧重叠，避免初始重叠路径）。
        RigidBody3D player = CreatePlayer(boxCenter + new Vector3(12f, 0f, 0f), new Vector3(-8f, 0f, 0f), gravity: 0f);
        for (int i = 0; i < 120 && !shell.PhysicsOwned; i++) {
            bridge.TryApplyPoseCommand(4, 1, new TrafficPoseSnapshot(shellBody, Quaternion.Identity, Vector3.Zero, Vector3.Zero));
            await NextFrame();
        }
        Check("T4", "air-latch", shell.PhysicsOwned,
            $"owned={shell.PhysicsOwned} latchFrame={shell.LatchFrame} y={shell.GlobalPosition.Y:F2}");
        if (!shell.PhysicsOwned) {
            await CloseAsync(bridge, player);
            return;
        }
        player.QueueFree();
        float yStart = shell.GlobalPosition.Y;
        for (int i = 0; i < 150; i++) {
            await NextFrame();
        }
        float yEnd = shell.GlobalPosition.Y;
        float boxBottom = yEnd + _info!.CollisionShellCenter.Y - _info.CollisionShellHalfExtents.Y;

        Check("T4", "gravity-restored",
            !shell.CustomIntegrator && Mathf.Abs(shell.GravityScale - 1f) < 1e-4f && yStart - yEnd > 5f,
            $"custom_integrator={shell.CustomIntegrator} gravityScale={shell.GravityScale} " +
            $"y {yStart:F2} -> {yEnd:F2} (drop {yStart - yEnd:F2} m, threshold >5)");
        Check("T4", "landed-not-floating", Mathf.Abs(boxBottom) < 0.2f && Mathf.Abs(shell.LinearVelocity.Y) < 0.5f,
            $"box bottom y={boxBottom:F3} m (|.|<0.2), vy={shell.LinearVelocity.Y:F3} m/s (|.|<0.5), contacts={shell.ContactFrames}");
        await CloseAsync(bridge);
    }

    // ================================================================== T5

    private async Task TestT5_StaleGenerationAsync() {
        TrafficPhysicsBridge bridge = NewBridge("Bridge_T5");
        Vector3 boxCenter = new(0f, 1f, 0f);
        Vector3 shellBody = bodyCenterToBody(boxCenter);
        TrafficPhysicsShell? shell1 = bridge.SpawnShell(5, 1, _info!, new TrafficPoseSnapshot(
            shellBody, Quaternion.Identity, Vector3.Zero, Vector3.Zero));
        if (shell1 == null) {
            Check("T5", "shell-spawned", false, "SpawnShell returned null");
            return;
        }
        bool gen1Accepted = bridge.TryApplyPoseCommand(5, 1, new TrafficPoseSnapshot(
            shellBody, Quaternion.Identity, new Vector3(0f, 0f, 1f), Vector3.Zero));
        bool gen2Rejected = !bridge.TryApplyPoseCommand(5, 2, new TrafficPoseSnapshot(
            shellBody, Quaternion.Identity, new Vector3(0f, 0f, 99f), Vector3.Zero));
        Check("T5", "stale-generation-rejected", gen1Accepted && gen2Rejected,
            $"gen1 accepted={gen1Accepted} gen2(stale) rejected={gen2Rejected} " +
            $"bridgeRejectedStale={bridge.RejectedStaleGenerationCount}");

        bridge.DespawnShell(5);
        for (int i = 0; i < 2; i++) {
            await NextFrame();
        }
        TrafficPhysicsShell? shell2 = bridge.SpawnShell(5, 2, _info!, new TrafficPoseSnapshot(
            shellBody + new Vector3(5f, 0f, 0f), Quaternion.Identity, Vector3.Zero, Vector3.Zero));
        Check("T5", "respawn-new-generation", shell2 != null && shell2.Generation == 2,
            shell2 == null ? "respawn returned null" : $"id=5 gen=2 mass={shell2.Mass:F0}");

        bool oldGenRejected = !bridge.TryApplyPoseCommand(5, 1, new TrafficPoseSnapshot(
            shellBody, Quaternion.Identity, new Vector3(0f, 0f, 99f), Vector3.Zero));
        bool newGenAccepted = bridge.TryApplyPoseCommand(5, 2, new TrafficPoseSnapshot(
            shellBody + new Vector3(5f, 0f, 0f), Quaternion.Identity, new Vector3(0f, 0f, 2f), Vector3.Zero));
        Check("T5", "old-generation-dead", oldGenRejected && newGenAccepted,
            $"old gen1 rejected={oldGenRejected} new gen2 accepted={newGenAccepted} " +
            $"rejectedStale={bridge.RejectedStaleGenerationCount} spawns={bridge.SpawnedShellCount} recycles={bridge.RecycledShellCount}");
        await CloseAsync(bridge);
    }

    // ================================================================== T6

    private async Task TestT6_InitialOverlapAsync() {
        TrafficPhysicsBridge bridge = NewBridge("Bridge_T6");
        Vector3 boxCenter = new(0f, 4f, 0f);
        Vector3 shellBody = bodyCenterToBody(boxCenter);
        TrafficPhysicsShell? shell = bridge.SpawnShell(6, 1, _info!, new TrafficPoseSnapshot(
            shellBody, Quaternion.Identity, Vector3.Zero, Vector3.Zero));
        if (shell == null) {
            Check("T6", "shell-spawned", false, "SpawnShell returned null");
            return;
        }
        // 故意在同一位置生成玩家 → 出生即重叠。
        RigidBody3D player = CreatePlayer(boxCenter + new Vector3(0.3f, 0f, 0f), Vector3.Zero, gravity: 0f);
        for (int i = 0; i < 4; i++) {
            await NextFrame();
        }

        Check("T6", "initial-overlap-diagnosed",
            shell.InitialOverlapDetected && shell.InitialOverlapDiagnostic.Contains("INITIAL_OVERLAP"),
            $"detected={shell.InitialOverlapDetected} spawnFrame={shell.SpawnFrame} firstContactFrame={shell.LatchFrame} " +
            $"diagnostic={(shell.InitialOverlapDiagnostic.Length > 0 ? shell.InitialOverlapDiagnostic : "<empty>")}");
        Check("T6", "initial-overlap-still-takes-over", shell.PhysicsOwned && bridge.IncidentCount >= 1,
            $"owned={shell.PhysicsOwned} phase={bridge.GetPhase(6)} incidents={bridge.IncidentCount} " +
            $"contacts={shell.FirstContactCount} impulse={shell.FirstContactImpulse.Length():F1}");
        await CloseAsync(bridge, player);
    }

    // ================================================================== T7

    private async Task TestT7_InfiniteMassDiagnosticAsync() {
        TrafficPhysicsBridge bridge = NewBridge("Bridge_T7");
        bridge.DiagnosticInfiniteMass = true;
        bridge.DiagnosticInfiniteMassKg = 1_000_000f;
        const float playerSpeed = 20f * KmhToMs;
        Vector3 boxCenter = new(0f, 1f, 0f);
        Vector3 shellBody = bodyCenterToBody(boxCenter);
        TrafficPhysicsShell? shell = bridge.SpawnShell(7, 1, _info!, new TrafficPoseSnapshot(
            shellBody, Quaternion.Identity, Vector3.Zero, Vector3.Zero));
        if (shell == null) {
            Check("T7", "shell-spawned", false, "SpawnShell returned null");
            return;
        }
        Check("T7", "diagnostic-mass-applied", Mathf.Abs(shell.Mass - 1_000_000f) < 1f,
            $"shell mass={shell.Mass:F0} kg (diagnostic override)");
        RigidBody3D player = CreatePlayer(boxCenter + new Vector3(0f, 0f, 12f), new Vector3(0f, 0f, -playerSpeed));
        for (int i = 0; i < 300 && !shell.PhysicsOwned; i++) {
            bridge.TryApplyPoseCommand(7, 1, new TrafficPoseSnapshot(shellBody, Quaternion.Identity, Vector3.Zero, Vector3.Zero));
            await NextFrame();
        }
        float shellVzStart = shell.LinearVelocity.Z;
        for (int i = 0; i < 60; i++) {
            await NextFrame();
        }
        float shellVz = shell.LinearVelocity.Z;
        float playerVz = player.LinearVelocity.Z;
        float shellDelta = Mathf.Abs(shellVz - shellVzStart);
        float playerDelta = Mathf.Abs(playerVz - -playerSpeed);
        // "无限质量墙"的判别式：壳几乎不动（|dv| 很小），而玩家损失的速度几乎等于全部入射速度
        // （1e6 kg 壳把 12000 kg 玩家几乎原速反弹：动量守恒 + 微小 restitution）。
        // 正常有限质量壳（T2）是壳 dv≈5.20、玩家 dv≈0.65 —— 两者完全不同。
        bool detectorFired = shellDelta < 0.3f && playerDelta > 0.8f * playerSpeed;
        Check("T7", "infinite-mass-wall-detected", shell.PhysicsOwned && detectorFired,
            $"mass=1e6: shell vz {shellVzStart:F3}->{shellVz:F4} (|dv|={shellDelta:F4}) player vz {-playerSpeed:F4}->{playerVz:F4} " +
            $"(|dv|={playerDelta:F4}) -> detector fired={detectorFired}; normal finite-mass case T2: shell |dv|=5.20, player |dv|=0.65 " +
            $"(this 1e6 kg route is REJECTED, not a pass criterion)");
        await CloseAsync(bridge, player);
    }

    // ================================================================== T8

    private async Task TestT8_RecycleAsync() {
        TrafficPhysicsBridge bridge = NewBridge("Bridge_T8");
        Vector3 boxCenter = new(0f, 8f, 0f);   // 高处，避免与地面/其它场景干扰
        var expectedPositions = new List<Vector3>();
        for (int i = 0; i < 5; i++) {
            Vector3 bodyPos = bodyCenterToBody(boxCenter + new Vector3(i * 6f, 0f, 0f));
            expectedPositions.Add(bodyPos);
            bridge.SpawnShell(80 + i, 1, _info!, new TrafficPoseSnapshot(
                bodyPos, Quaternion.Identity, Vector3.Zero, Vector3.Zero));
        }
        for (int i = 0; i < 2; i++) {
            await NextFrame();
        }
        int containerChildren = bridge.ShellContainer?.GetChildCount() ?? -1;
        int rbBefore = CountDescendants<RigidBody3D>(bridge);
        Check("T8", "five-shells-alive", bridge.ActiveShellCount == 5 && rbBefore == 5,
            $"active={bridge.ActiveShellCount} rigidBodiesUnderBridge={rbBefore} containerChildren={containerChildren}");

        // 回归：壳必须落在命令位姿（初版 Configure 在 AddChild 之前写 GlobalPosition 被引擎忽略，
        // 五个壳全堆在原点并互相 body_entered，此断言专门盯这个 bug）。
        float maxPosErr = 0f;
        for (int i = 0; i < 5; i++) {
            RigidBody3D? body = bridge.GetShellBody(80 + i);
            if (body == null) {
                maxPosErr = float.PositiveInfinity;
                continue;
            }
            maxPosErr = Mathf.Max(maxPosErr, (body.GlobalPosition - expectedPositions[i]).Length());
        }
        Check("T8", "five-shells-at-commanded-poses", maxPosErr < 0.01f,
            $"max|pos-commanded|={maxPosErr:F5} m (threshold 1e-2) shells x=[{string.Join(",", expectedPositions.ConvertAll(p => p.X.ToString("F1")))}]");

        // 让其中一个壳进入接管态，确保回收路径对 PhysicsOwned 壳也安全。
        RigidBody3D latchPlayer = CreatePlayer(boxCenter, Vector3.Zero);
        for (int i = 0; i < 10 && !(bridge.GetShell(80)?.PhysicsOwned ?? false); i++) {
            await NextFrame();
        }
        Check("T8", "one-shell-owned-before-recycle", bridge.GetShell(80)?.PhysicsOwned == true,
            $"phase(80)={bridge.GetPhase(80)} owned={bridge.GetShell(80)?.PhysicsOwned} live={bridge.LiveRigidBodyCount}");

        bridge.DespawnAll();
        latchPlayer.QueueFree();
        for (int i = 0; i < 3; i++) {
            await NextFrame();
        }
        int rbAfter = CountDescendants<RigidBody3D>(bridge);
        int containerAfter = bridge.ShellContainer?.GetChildCount() ?? -1;
        Check("T8", "recycle-zero-leak", rbAfter == 0 && containerAfter == 0
                                         && bridge.ActiveShellCount == 0
                                         && bridge.RecycledShellCount == 5,
            $"rigidBodiesAfter={rbAfter} containerChildrenAfter={containerAfter} active={bridge.ActiveShellCount} " +
            $"recycled={bridge.RecycledShellCount} liveRigidBodyCount={bridge.LiveRigidBodyCount}");
        bool phaseNull = bridge.GetPhase(80) == null && bridge.TryGetState(80, out _) == false;
        Check("T8", "recycled-id-not-found", phaseNull,
            $"GetPhase(80)={bridge.GetPhase(80)?.ToString() ?? "null"} TryGetState(80)={bridge.TryGetState(80, out _)}");
        await CloseAsync(bridge);
    }

    // ================================================================== T9

    private async Task TestT9_TwoLatchesAsync() {
        TrafficPhysicsBridge bridge = NewBridge("Bridge_T9");
        IncidentLog incidents = CaptureIncidents(bridge);
        Vector3 boxCenter = new(0f, 1f, 0f);
        Vector3 shellBody = bodyCenterToBody(boxCenter);

        TrafficPhysicsShell? gen1 = bridge.SpawnShell(9, 1, _info!, new TrafficPoseSnapshot(
            shellBody, Quaternion.Identity, Vector3.Zero, Vector3.Zero));
        if (gen1 == null) {
            Check("T9", "gen1-spawned", false, "SpawnShell returned null");
            return;
        }
        ulong gen1Instance = gen1.GetInstanceId();
        RigidBody3D player1 = CreatePlayer(boxCenter + new Vector3(0.2f, 0f, 0f), Vector3.Zero, gravity: 0f);
        for (int i = 0; i < 4 && !gen1.PhysicsOwned; i++) {
            await NextFrame();
        }
        // 锁存在本帧 sync（_IntegrateForces）完成，ShellLatched 在**同一帧**的 _PhysicsProcess 派发；
        // 测试的 await 在本帧起始恢复，因此要多等 1 帧才能看到派发。
        await NextFrame();
        Check("T9", "first-latch", gen1.PhysicsOwned && incidents.Count == 1,
            $"owned={gen1.PhysicsOwned} incidents={incidents.Count} latchFrame={gen1.LatchFrame}");
        if (incidents.Count > 0) {
            Check("T9", "first-latch-dispatched-same-frame", incidents.DispatchFrames[0] == incidents[0].Frame,
                $"dispatchFrame={incidents.DispatchFrames[0]} incidentFrame={incidents[0].Frame} latchFrame={gen1.LatchFrame}");
        }
        player1.QueueFree();
        bridge.DespawnShell(9);
        for (int i = 0; i < 3; i++) {
            await NextFrame();
        }
        Check("T9", "despawn-clears-live-body", bridge.LiveRigidBodyCount == 0 && bridge.ActiveShellCount == 0
                                                  && bridge.GetShell(9) == null && bridge.GetPhase(9) == null,
            $"liveRigidBodyCount={bridge.LiveRigidBodyCount} active={bridge.ActiveShellCount} " +
            $"GetShell(9)={(bridge.GetShell(9) == null ? "null" : "non-null")} phase={bridge.GetPhase(9)?.ToString() ?? "null"}");
        Check("T9", "old-generation-command-rejected",
            !bridge.TryApplyPoseCommand(9, 1, new TrafficPoseSnapshot(shellBody, Quaternion.Identity, Vector3.Zero, Vector3.Zero)),
            $"command(generation=1) accepted={bridge.TryApplyPoseCommand(9, 1, new TrafficPoseSnapshot(shellBody, Quaternion.Identity, Vector3.Zero, Vector3.Zero))} " +
            $"rejectedStale={bridge.RejectedStaleGenerationCount} missingShell={bridge.MissingShellCommandCount}");

        TrafficPhysicsShell? gen2 = bridge.SpawnShell(9, 2, _info!, new TrafficPoseSnapshot(
            shellBody + new Vector3(0f, 0f, 5f), Quaternion.Identity, Vector3.Zero, Vector3.Zero));
        Check("T9", "gen2-spawned", gen2 != null && gen2.Generation == 2
                                    && (gen2.GetInstanceId() != gen1Instance || !IsInstanceValid(gen1)),
            gen2 == null
                ? "respawn returned null"
                : $"gen2 instance={gen2.GetInstanceId()} (gen1={gen1Instance}) phase={bridge.GetPhase(9)} " +
                  $"owned={gen2.PhysicsOwned} spawns={bridge.SpawnedShellCount}");
        if (gen2 == null) {
            await CloseAsync(bridge);
            return;
        }
        Check("T9", "no-coexistence-after-respawn",
            bridge.LiveRigidBodyCount == 1 && bridge.ActiveShellCount == 1
            && !IsInstanceValid(gen1) && bridge.GetShellBody(9) == gen2,
            $"liveRigidBodyCount={bridge.LiveRigidBodyCount} active={bridge.ActiveShellCount} " +
            $"oldShellValid={IsInstanceValid(gen1)} getShellBodyIsGen2={bridge.GetShellBody(9) == gen2}");
        for (int i = 0; i < 2; i++) {
            await NextFrame();
        }
        bool gen2Kinematic = !gen2.PhysicsOwned && bridge.TryApplyPoseCommand(9, 2, new TrafficPoseSnapshot(
            shellBody + new Vector3(0f, 0f, 5f), Quaternion.Identity, new Vector3(0f, 0f, 1f), Vector3.Zero));
        Check("T9", "gen2-kinematic-again", gen2Kinematic,
            $"gen2 owned={gen2.PhysicsOwned} phase={bridge.GetPhase(9)} accepted={gen2Kinematic}");

        RigidBody3D player2 = CreatePlayer(shellBody + new Vector3(0.2f, 0f, 5f), Vector3.Zero, gravity: 0f);
        for (int i = 0; i < 4 && !gen2.PhysicsOwned; i++) {
            await NextFrame();
        }
        await NextFrame();   // 等 _PhysicsProcess 派发本帧事件
        Check("T9", "second-latch", gen2.PhysicsOwned && incidents.Count == 2,
            $"owned={gen2.PhysicsOwned} incidents={incidents.Count} " +
            $"generations=[{string.Join(",", incidents.Items.ConvertAll(i => i.Generation))}] " +
            $"latchFrames=[{string.Join(",", incidents.Items.ConvertAll(i => i.Frame))}] " +
            $"dispatchFrames=[{string.Join(",", incidents.DispatchFrames)}]");
        Check("T9", "same-frame-dispatch-both-latches",
            incidents.Count == 2
            && incidents.DispatchFrames[0] == incidents[0].Frame
            && incidents.DispatchFrames[1] == incidents[1].Frame
            && incidents[0].Generation == 1 && incidents[1].Generation == 2,
            $"dispatch={string.Join(",", incidents.DispatchFrames)} incidentFrames={string.Join(",", incidents.Items.ConvertAll(i => i.Frame))} " +
            $"generations={string.Join(",", incidents.Items.ConvertAll(i => i.Generation))}");
        await CloseAsync(bridge, player2);
    }

    // ================================================================== T10

    /// <summary>
    /// T10 物理接管后的事故车必须被路面摩擦刹住：锁存瞬间要把壳的接触材质从"车道运动学零摩擦"
    /// 换成生产摩擦（<see cref="TrafficPhysicsBridge.OwnedContactFriction"/>）。否则同一 body 在
    /// <c>CustomIntegrator=false</c> 后既无地面摩擦（Jolt 合成 sqrt(0×1)=0）也无阻尼，被撞飞的 AI 车
    /// 会在地面上一直滑到事故回收距离——玩家看到的就是"撞完之后车在地面自由滑动"。
    ///
    /// <para>本测试场景默认地面 friction=0（T2 要对动量/末期速度理论值），所以这里单独铺一块 friction=1
    /// 的地面，并用"从上方轻压 3 cm"的测试玩家触发锁存：法向接触只产生竖直分离，几乎不改水平速度，
    /// 这样量到的减速完全来自接管后的壳-地面摩擦。</para>
    /// </summary>
    private async Task TestT10_LatchedWreckDeceleratesAsync() {
        TrafficPhysicsBridge bridge = NewBridge("Bridge_T10");
        var frictionGround = new StaticBody3D {
            Name = "FrictionGround",
            CollisionLayer = WorldPhysicsLayers.Road,
            CollisionMask = 0,
            PhysicsMaterialOverride = new PhysicsMaterial { Friction = 1f, Bounce = 0f },
        };
        frictionGround.AddChild(new CollisionShape3D { Shape = new BoxShape3D { Size = new Vector3(200f, 1f, 300f) } });
        AddChild(frictionGround);
        frictionGround.GlobalPosition = new Vector3(0f, -0.5f, 600f);   // 地面顶面 y=0，离开默认 friction=0 平地
        await NextFrame();

        Vector3 size = _info!.CollisionShellSize;
        Vector3 center = _info.HasCollisionShell ? _info.CollisionShellCenter : Vector3.Zero;
        const float speed = 8f;
        float bodyY = 0.02f - (center.Y - size.Y * 0.5f);   // 壳盒底面离地 2 cm
        Vector3 start = new(0f, bodyY, 500f);
        TrafficPhysicsShell? shell = bridge.SpawnShell(10, 1, _info, new TrafficPoseSnapshot(
            start, Quaternion.Identity, new Vector3(0f, 0f, speed), Vector3.Zero));
        Check("T10", "shell-spawned", shell != null, shell == null ? "SpawnShell returned null" : "id=10 gen=1");
        if (shell == null) {
            await CloseAsync(bridge, frictionGround);
            return;
        }
        float kinematicFriction = shell.PhysicsMaterialOverride?.Friction ?? -1f;
        Check("T10", "kinematic-phase-frictionless", Mathf.Abs(kinematicFriction) < 1e-4f,
            $"friction={kinematicFriction:F3} (车道运动学阶段必须是 0：位姿写入不能被地面摩擦拖住)");

        float shellTopY = start.Y + center.Y + size.Y * 0.5f;
        RigidBody3D press = CreatePlayer(
            new Vector3(start.X, shellTopY + PlayerSize.Y * 0.5f - 0.03f, start.Z),
            Vector3.Zero, gravity: 0f);
        int waited = 0;
        while (!shell.PhysicsOwned && waited < 60) {
            bridge.TryApplyPoseCommand(10, 1, new TrafficPoseSnapshot(
                start, Quaternion.Identity, new Vector3(0f, 0f, speed), Vector3.Zero));
            await NextFrame();
            waited++;
        }
        Check("T10", "latched-by-press", shell.PhysicsOwned,
            $"owned={shell.PhysicsOwned} latchFrame={shell.LatchFrame} waited={waited} frames " +
            $"contacts={shell.FirstContactCount} impulse={shell.FirstContactImpulse.Length():F1} N*s");
        if (!shell.PhysicsOwned) {
            await CloseAsync(bridge, press, frictionGround);
            return;
        }

        await NextFrame();   // 等 ShellLatched 在锁存帧的 _PhysicsProcess 派发
        press.QueueFree();
        await NextFrame();
        await NextFrame();

        Vector3 latchPos = shell.GlobalPosition;
        Vector3 v0 = shell.LinearVelocity;
        float latchSpeed = new Vector2(v0.X, v0.Z).Length();
        float ownedFriction = shell.PhysicsMaterialOverride?.Friction ?? -1f;
        Check("T10", "owned-friction-restored", ownedFriction > 0.5f,
            $"friction={ownedFriction:F3} (锁存后必须换成生产接触摩擦；路面默认 1.0，Jolt 合成≈sqrt(f))");

        float speedAt90 = -1f;
        for (int i = 0; i < 240; i++) {
            await NextFrame();
            if (i == 89) {
                Vector3 v = shell.LinearVelocity;
                speedAt90 = new Vector2(v.X, v.Z).Length();
            }
        }
        Vector3 endV = shell.LinearVelocity;
        float endSpeed = new Vector2(endV.X, endV.Z).Length();
        float slid = new Vector2(shell.GlobalPosition.X - latchPos.X,
                                 shell.GlobalPosition.Z - latchPos.Z).Length();

        Check("T10", "speed-preserved-at-latch", latchSpeed > 2f,
            $"horizontal speed at latch={latchSpeed:F2} m/s (target {speed:F1}; 法向轻压不应把车按停)");
        Check("T10", "wreck-decelerates", speedAt90 >= 0f && speedAt90 < 2.5f,
            $"horizontal speed after 90 frames={speedAt90:F2} m/s (8 m/s 起滑；零摩擦会保持 ≈8)");
        Check("T10", "wreck-stops", endSpeed < 0.6f,
            $"horizontal speed after 240 frames={endSpeed:F2} m/s");
        Check("T10", "slide-distance-bounded", slid < 25f,
            $"XZ slide from latch={slid:F2} m (8 m/s、合成摩擦≈0.87 时理论滑行≈3.9 m，翻滚余量放宽到 25)");
        Check("T10", "no-writes-after-latch", shell.WritesAfterLatch == 0,
            $"writesAfterLatch={shell.WritesAfterLatch} ownedAttempts={shell.OwnedCommandAttempts}");

        // 视觉贴地回归（投诉"碰撞后轮胎陷到地面以下"）：壳盒来自 PMC 车体、不含轮子，盒底落到路面后
        // 刚体原点会沉到路面下方一个轮腔；渲染池必须按探测到的地面把模型抬回轮平面（= 地面），
        // 而不是跟着刚体原点一起沉进去。
        CheckWreckVisualGrounding(bridge, shell);

        await CloseAsync(bridge, press, frictionGround);
    }

    /// <summary>
    /// T10 的视觉贴地段：壳已被摩擦刹停、盒底贴在 groundY=0 上，所以刚体原点应在地面下方
    /// <see cref="TrafficRenderPool.WheelClearance"/>（轮腔）；断言渲染池抬升后模型原点回到地面附近。
    /// </summary>
    private void CheckWreckVisualGrounding(TrafficPhysicsBridge bridge, TrafficPhysicsShell shell) {
        const float groundY = 0f;   // T10 的 frictionGround 顶面
        var pool = new TrafficRenderPool { BuildHighDetail = false, BuildLowDetail = false };
        AddChild(pool);
        pool.Configure(new[] { _info! });
        pool.Acquire(10, _info!, new Transform3D(Basis.Identity, Vector3.Zero));

        Vector3 origin = shell.GlobalPosition;
        bool hasGround = bridge.TryProbeWreckGround(origin, out float probed);
        Check("T10", "wreck-ground-probe", hasGround && Mathf.Abs(probed - groundY) < 0.15f,
            $"probeHit={hasGround} groundY={probed:F3} (expected≈{groundY:F2})");

        pool.ApplyShellTransform(10, new Transform3D(shell.GlobalBasis, origin),
            hasGround, probed);
        Transform3D visual = pool.GetVisualTransform(10)!.Value;
        float clearance = TrafficRenderPool.WheelClearance(_info!);
        float lift = TrafficRenderPool.ComputeWreckLift(_info!, origin.Y, probed);

        Check("T10", "wreck-origin-sunk-below-road", origin.Y < groundY - 0.05f,
            $"shellOriginY={origin.Y:F3} groundY={groundY:F2} cavity={clearance:F3} " +
            "(壳盒落地后刚体原点沉到路面下方——这正是轮胎陷地的来源)");
        Check("T10", "wreck-visual-lifted-to-wheel-plane", visual.Origin.Y > groundY - 0.15f,
            $"visualY={visual.Origin.Y:F3} (修复前 = 刚体原点 {origin.Y:F3}，轮胎陷地)");
        Check("T10", "wreck-lift-clamped-to-cavity", Mathf.Abs(lift - clearance) < 0.05f,
            $"lift={lift:F3} cavity={clearance:F3} (贴地停放时抬升量应等于轮腔)");

        pool.Release(10);
        pool.QueueFree();
    }

    // ================================================================== T11

    /// <summary>
    /// T11 退出物理接管（核心 rejoin 的物理侧）：<see cref="TrafficPhysicsShell.ExitPhysicsOwned"/>
    /// 必须把同一个 body 切回车道运动学——接触材质回到 zero-friction（否则车道位姿写入会被地面摩擦
    /// 拖住）、<c>CustomIntegrator</c> 恢复、允许休眠关掉——之后同一 generation 的位姿命令重新生效，
    /// 这样 Director 才能把残骸开回车道。渲染侧 <see cref="TrafficRenderPool.ResumeLaneControl"/>
    /// 必须把视觉从残骸直写平滑交回车道插值，而不是永久停在 <c>DrivenByPhysics</c>。
    /// </summary>
    private async Task TestT11_ExitPhysicsOwnedAsync() {
        TrafficPhysicsBridge bridge = NewBridge("Bridge_T11");
        Vector3 size = _info!.CollisionShellSize;
        Vector3 center = _info.HasCollisionShell ? _info.CollisionShellCenter : Vector3.Zero;
        float bodyY = 0.02f - (center.Y - size.Y * 0.5f);
        Vector3 start = new(0f, bodyY, 0f);
        TrafficPhysicsShell? shell = bridge.SpawnShell(11, 1, _info!, new TrafficPoseSnapshot(
            start, Quaternion.Identity, Vector3.Zero, Vector3.Zero));
        Check("T11", "shell-spawned", shell != null, shell == null ? "SpawnShell returned null" : "id=11 gen=1");
        if (shell == null) {
            await CloseAsync(bridge);
            return;
        }

        // 锁存：与 T10 同法，用玩家盒压住壳顶 3 cm（只关心状态切换，不关心滑行距离）。
        float shellTopY = start.Y + center.Y + size.Y * 0.5f;
        RigidBody3D press = CreatePlayer(
            new Vector3(start.X, shellTopY + PlayerSize.Y * 0.5f - 0.03f, start.Z),
            Vector3.Zero, gravity: 0f);
        int waited = 0;
        while (!shell.PhysicsOwned && waited < 60) {
            bridge.TryApplyPoseCommand(11, 1, new TrafficPoseSnapshot(
                start, Quaternion.Identity, Vector3.Zero, Vector3.Zero));
            await NextFrame();
            waited++;
        }
        await NextFrame();   // 等 ShellLatched 在锁存帧的 _PhysicsProcess 派发
        press.QueueFree();
        await NextFrame();
        Check("T11", "latched-by-press", shell.PhysicsOwned,
            $"owned={shell.PhysicsOwned} latchFrame={shell.LatchFrame} waited={waited} frames");
        if (!shell.PhysicsOwned) {
            await CloseAsync(bridge, press);
            return;
        }

        bool rejectedWhileOwned = !bridge.TryApplyPoseCommand(11, 1, new TrafficPoseSnapshot(
            start, Quaternion.Identity, Vector3.Zero, Vector3.Zero));
        Check("T11", "commands-rejected-while-owned", rejectedWhileOwned && bridge.IsPhysicsOwned(11),
            $"accepted={!rejectedWhileOwned} owned={bridge.IsPhysicsOwned(11)} " +
            $"ownedCommandAttempts={shell.OwnedCommandAttempts}");

        Check("T11", "wrong-generation-exit-rejected",
            !bridge.TryExitPhysicsOwned(11, 999) && bridge.IsPhysicsOwned(11),
            $"owned={bridge.IsPhysicsOwned(11)} exits={bridge.OwnedExitCount} " +
            "(代次不符的退出请求必须被拒绝，否则误重连旧车会破坏接管契约)");

        int exitsBefore = bridge.OwnedExitCount;
        bool exited = bridge.TryExitPhysicsOwned(11, 1);
        await NextFrame();
        float frictionAfter = shell.PhysicsMaterialOverride?.Friction ?? -1f;
        Check("T11", "exit-restores-lane-control",
            exited && !shell.PhysicsOwned && bridge.GetPhase(11) == TrafficShellPhase.Kinematic,
            $"exit={exited} owned={shell.PhysicsOwned} phase={bridge.GetPhase(11)}");
        Check("T11", "exit-restores-frictionless", Mathf.Abs(frictionAfter) < 1e-4f,
            $"friction={frictionAfter:F3} (车道运动学必须回到 0；残留摩擦会拖住位姿写入)");
        Check("T11", "exit-restores-integrator", shell.CustomIntegrator && !shell.CanSleep,
            $"customIntegrator={shell.CustomIntegrator} canSleep={shell.CanSleep} gravityScale={shell.GravityScale}");
        Check("T11", "exit-counted",
            bridge.OwnedExitCount == exitsBefore + 1 && shell.PhysOwnedExits == 1,
            $"bridgeExits={bridge.OwnedExitCount} shellExits={shell.PhysOwnedExits}");
        Check("T11", "exit-twice-rejected",
            !bridge.TryExitPhysicsOwned(11, 1) && bridge.OwnedExitCount == exitsBefore + 1,
            $"exitCount={bridge.OwnedExitCount} owned={bridge.IsPhysicsOwned(11)}");

        // 交还后同一 generation 的命令必须重新生效（Director 靠它把残骸开回车道）。
        Vector3 laneTarget = new(0f, bodyY, 6f);
        bool accepted = bridge.TryApplyPoseCommand(11, 1, new TrafficPoseSnapshot(
            laneTarget, Quaternion.Identity, new Vector3(0f, 0f, 2f), Vector3.Zero));
        await NextFrame();
        await NextFrame();
        Check("T11", "commands-accepted-after-exit",
            accepted && Mathf.Abs(shell.GlobalPosition.Z - laneTarget.Z) < 0.2f,
            $"accepted={accepted} z={shell.GlobalPosition.Z:F3} target={laneTarget.Z:F1}");
        if (bridge.TryGetState(11, out TrafficShellState state)) {
            Check("T11", "owned-blocked-counters-readable",
                state.OwnedBlockedFrames >= 0 && state.LastOwnedBlockedFrame >= -1,
                $"ownedBlockedFrames={state.OwnedBlockedFrames} " +
                $"lastOwnedBlockedFrame={state.LastOwnedBlockedFrame} latchFrame={state.LatchFrame}");
        } else {
            Check("T11", "owned-blocked-counters-readable", false, "shell state unreadable after exit");
        }

        // 渲染侧：残骸直写 → ResumeLaneControl 过渡回车道插值（0.2 s 后收敛到车道目标附近）。
        var pool = new TrafficRenderPool { BuildHighDetail = false, BuildLowDetail = false };
        AddChild(pool);
        pool.Configure(new[] { _info });
        pool.Acquire(11, _info, new Transform3D(Basis.Identity, Vector3.Zero));
        Vector3 wreckOrigin = shell.GlobalPosition;
        pool.ApplyShellTransform(11, new Transform3D(shell.GlobalBasis, wreckOrigin));
        Transform3D? driven = pool.GetVisualTransform(11);
        Check("T11", "render-follows-wreck",
            driven is { } d1 && (d1.Origin - wreckOrigin).Length() < 0.05f,
            $"visual={driven?.Origin.ToString() ?? "null"} wreck={wreckOrigin} ");

        bool resumed = pool.ResumeLaneControl(11, 0.2f);
        Vector3 lanePosePos = laneTarget + new Vector3(0f, 0f, 4f);
        var lanePose = new PoseSnapshot {
            Id = 11,
            Generation = 1,
            Position = new Vec3(lanePosePos.X, lanePosePos.Y, lanePosePos.Z),
            Forward = new Vec3(0f, 0f, 1f),
            Up = new Vec3(0f, 1f, 0f),
            Speed = 2f,
        };
        for (int i = 0; i < 24; i++) {
            pool.SyncPose(lanePose, _info, 10f);
            await NextFrame();
        }
        Transform3D? blended = pool.GetVisualTransform(11);
        Check("T11", "render-resumes-lane-control",
            resumed && blended is { } d2 && (d2.Origin - lanePosePos).Length() < 0.35f,
            $"resumed={resumed} visual={blended?.Origin.ToString() ?? "null"} lane={lanePosePos} " +
            "(过渡结束后必须回到车道位姿，不能停在残骸处)");
        pool.Release(11);
        pool.QueueFree();

        await CloseAsync(bridge);
    }

    // ================================================================== T12

    /// <summary>
    /// T12 恢复中止止损（<see cref="TrafficPhysicsBridge.TryReenterPhysicsOwned"/>）：恢复机动前壳被
    /// <c>ExitPhysicsOwned</c> 切到零重力运动学；若机动被挡中止而只清轨迹，壳会以最后一条 2 m/s 机动
    /// 指令永久悬浮。切回接管必须恢复默认积分器/重力/事故车摩擦/可休眠、把线/角速度清零，并让壳重新
    /// 受重力下落——这正是 Director.AbortRecovery 现在调用的 API。
    /// </summary>
    private async Task TestT12_ReenterPhysicsOwnedAsync() {
        TrafficPhysicsBridge bridge = NewBridge("Bridge_T12");
        Vector3 size = _info!.CollisionShellSize;
        Vector3 center = _info.HasCollisionShell ? _info.CollisionShellCenter : Vector3.Zero;
        float bodyY = 0.02f - (center.Y - size.Y * 0.5f);
        Vector3 start = new(0f, bodyY, 0f);
        TrafficPhysicsShell? shell = bridge.SpawnShell(12, 1, _info!, new TrafficPoseSnapshot(
            start, Quaternion.Identity, Vector3.Zero, Vector3.Zero));
        Check("T12", "shell-spawned", shell != null, shell == null ? "SpawnShell returned null" : "id=12 gen=1");
        if (shell == null) {
            await CloseAsync(bridge);
            return;
        }

        float shellTopY = start.Y + center.Y + size.Y * 0.5f;
        RigidBody3D press = CreatePlayer(
            new Vector3(start.X, shellTopY + PlayerSize.Y * 0.5f - 0.03f, start.Z),
            Vector3.Zero, gravity: 0f);
        int waited = 0;
        while (!shell.PhysicsOwned && waited < 60) {
            bridge.TryApplyPoseCommand(12, 1, new TrafficPoseSnapshot(
                start, Quaternion.Identity, Vector3.Zero, Vector3.Zero));
            await NextFrame();
            waited++;
        }
        await NextFrame();
        press.QueueFree();
        await NextFrame();
        Check("T12", "latched", shell.PhysicsOwned,
            $"owned={shell.PhysicsOwned} latchFrame={shell.LatchFrame} waited={waited}");
        if (!shell.PhysicsOwned) {
            await CloseAsync(bridge, press);
            return;
        }

        // 退出接管 = 恢复机动开始（零重力 + 位姿命令生效）。把壳抬到地面上方，便于观察回落。
        bool exited = bridge.TryExitPhysicsOwned(12, 1);
        Vector3 lifted = new(0f, bodyY + 0.6f, 4f);
        bool commanded = bridge.TryApplyPoseCommand(12, 1, new TrafficPoseSnapshot(
            lifted, Quaternion.Identity, Vector3.Zero, Vector3.Zero));
        await NextFrame();
        await NextFrame();
        Check("T12", "kinematic-lifted-before-reenter",
            exited && commanded && !shell.PhysicsOwned && Mathf.Abs(shell.GlobalPosition.Y - lifted.Y) < 0.05f,
            $"exited={exited} commanded={commanded} owned={shell.PhysicsOwned} " +
            $"y={shell.GlobalPosition.Y:F3} expected={lifted.Y:F3}");

        Check("T12", "wrong-generation-reenter-rejected",
            !bridge.TryReenterPhysicsOwned(12, 999) && !shell.PhysicsOwned,
            $"owned={shell.PhysicsOwned} reentries={bridge.RecoveryReenterCount}");
        int reenterBefore = bridge.RecoveryReenterCount;
        bool reentered = bridge.TryReenterPhysicsOwned(12, 1);
        Check("T12", "reenter-counted",
            reentered && shell.PhysicsOwned && bridge.RecoveryReenterCount == reenterBefore + 1
            && shell.PhysOwnedReentries == 1,
            $"reentered={reentered} owned={shell.PhysicsOwned} bridge={bridge.RecoveryReenterCount} " +
            $"shell={shell.PhysOwnedReentries}");
        float friction = shell.PhysicsMaterialOverride?.Friction ?? -1f;
        Check("T12", "reenter-restores-gravity-takeover",
            !shell.CustomIntegrator && Mathf.IsEqualApprox(shell.GravityScale, 1f) && shell.CanSleep
            && Mathf.Abs(friction - TrafficPhysicsBridge.OwnedContactFriction) < 1e-3f,
            $"customIntegrator={shell.CustomIntegrator} gravity={shell.GravityScale:F2} " +
            $"canSleep={shell.CanSleep} friction={friction:F2} (expect {TrafficPhysicsBridge.OwnedContactFriction:F2})");
        Check("T12", "reenter-zeroes-velocities",
            shell.LinearVelocity.Length() < 1e-3f && shell.AngularVelocity.Length() < 1e-3f,
            $"linear={shell.LinearVelocity.Length():F4} angular={shell.AngularVelocity.Length():F4}");
        Check("T12", "reenter-twice-rejected",
            !bridge.TryReenterPhysicsOwned(12, 1) && bridge.RecoveryReenterCount == reenterBefore + 1,
            $"owned={shell.PhysicsOwned} reentries={bridge.RecoveryReenterCount}");

        // 重力必须真的恢复：抬到 +0.6 m 的壳应在 ~40 帧内落回地面，且不会保留 2 m/s 水平"雕像"速度。
        float fallStartY = shell.GlobalPosition.Y;
        Vector3 fallStartXz = shell.GlobalPosition;
        for (int i = 0; i < 40; i++) {
            await NextFrame();
        }
        float fallen = fallStartY - shell.GlobalPosition.Y;
        float horizontal = new Vector2(shell.GlobalPosition.X - fallStartXz.X,
            shell.GlobalPosition.Z - fallStartXz.Z).Length();
        Check("T12", "gravity-falls-after-reenter", fallen > 0.2f,
            $"startY={fallStartY:F3} endY={shell.GlobalPosition.Y:F3} fallen={fallen:F3} m");
        Check("T12", "no-residual-manoeuvre-velocity", horizontal < 0.2f,
            $"horizontalDrift={horizontal:F3} m over 40 frames (2 m/s statue would be >1 m)");

        await CloseAsync(bridge);
    }

    // ================================================================== T13 / T14

    /// <summary>
    /// T13 StaticProp layer split: buildings/shelters/signs live on <see cref="WorldPhysicsLayers.StaticProp"/>,
    /// so a shell touching one latches physics takeover (they are not "ground"), while the wreck ground probe
    /// (Road|Terrain only) under a bus-stop roof still hits the road, not the roof.
    /// </summary>
    private async Task TestT13_StaticPropLatchAndCeilingProbeAsync() {
        TrafficPhysicsBridge bridge = NewBridge("Bridge_T13");
        Check("T13", "ground-layers-pure",
            TrafficPhysicsBridge.KinematicGroundContactLayers ==
                (WorldPhysicsLayers.Road | WorldPhysicsLayers.Terrain)
            && TrafficPhysicsBridge.SpawnGroundProbeLayers ==
                (WorldPhysicsLayers.Road | WorldPhysicsLayers.Terrain)
            && (WorldPhysicsLayers.StaticProp & TrafficPhysicsBridge.KinematicGroundContactLayers) == 0,
            $"kinematicGround={TrafficPhysicsBridge.KinematicGroundContactLayers} " +
            $"spawnProbe={TrafficPhysicsBridge.SpawnGroundProbeLayers} staticProp={WorldPhysicsLayers.StaticProp}");
        Vector3 size = _info!.CollisionShellSize;
        Vector3 center = _info.HasCollisionShell ? _info.CollisionShellCenter : Vector3.Zero;
        float bodyY = 0.02f - (center.Y - size.Y * 0.5f);
        Vector3 start = new(0f, bodyY, 0f);

        var wall = new StaticBody3D {
            Name = "StaticPropWall",
            CollisionLayer = WorldPhysicsLayers.StaticProp,
            CollisionMask = 0,
        };
        wall.AddChild(new CollisionShape3D { Shape = new BoxShape3D { Size = new Vector3(6f, 3f, 1f) } });
        AddChild(wall);
        wall.GlobalPosition = new Vector3(0f, bodyY + 1.5f, 3f);

        TrafficPhysicsShell? shell = bridge.SpawnShell(13, 1, _info!, new TrafficPoseSnapshot(
            start, Quaternion.Identity, Vector3.Zero, Vector3.Zero));
        Check("T13", "shell-spawned", shell != null, shell == null ? "SpawnShell returned null" : "id=13");
        if (shell == null) {
            wall.QueueFree();
            await CloseAsync(bridge);
            return;
        }

        int waited = 0;
        while (!shell.PhysicsOwned && waited < 180) {
            Vector3 target = new(0f, bodyY, Mathf.Min(2.2f, waited * 0.04f));
            bridge.TryApplyPoseCommand(13, 1, new TrafficPoseSnapshot(
                target, Quaternion.Identity, new Vector3(0f, 0f, 3f), Vector3.Zero, Dt));
            await NextFrame();
            waited++;
        }
        await NextFrame();
        Check("T13", "static-prop-latches", shell.PhysicsOwned,
            $"owned={shell.PhysicsOwned} frame={shell.LatchFrame} waited={waited} contacts={shell.FirstContactCount}");
        Check("T13", "static-prop-counts-as-blocker", shell.OwnedBlockedFrames >= 1,
            $"ownedBlockedFrames={shell.OwnedBlockedFrames} lastBlockedFrame={shell.LastOwnedBlockedFrame}");

        // A bus-stop-style roof on StaticProp above the road: ground probe must pass through it.
        var roof = new StaticBody3D {
            Name = "StaticPropShelterRoof",
            CollisionLayer = WorldPhysicsLayers.StaticProp,
            CollisionMask = 0,
        };
        roof.AddChild(new CollisionShape3D { Shape = new BoxShape3D { Size = new Vector3(8f, 0.25f, 8f) } });
        AddChild(roof);
        roof.GlobalPosition = new Vector3(30f, 3f, 0f);
        bool hasGround = bridge.TryProbeWreckGround(new Vector3(30f, 1f, 0f), out float groundY);
        Check("T13", "ceiling-probe-hits-road-not-roof",
            hasGround && groundY < 0.3f,
            $"hasGround={hasGround} groundY={groundY:F3} (roof at y=3; StaticProp must be ignored by Road|Terrain probe)");

        wall.QueueFree();
        roof.QueueFree();
        await CloseAsync(bridge);
    }

    /// <summary>
    /// T14 30 Hz command → 60 Hz physics substep: the shell interpolates from the previous target to the
    /// new one instead of snapping to the target on the first physics step, and it writes the Director's
    /// shortest-quaternion angular velocity. A second command continues from the reached target (no
    /// saw-tooth pull-back to an older substep t0).
    /// </summary>
    private async Task TestT14_SubstepInterpolationAsync() {
        TrafficPhysicsBridge bridge = NewBridge("Bridge_T14");
        Vector3 size = _info!.CollisionShellSize;
        Vector3 center = _info.HasCollisionShell ? _info.CollisionShellCenter : Vector3.Zero;
        float bodyY = 0.02f - (center.Y - size.Y * 0.5f);
        Vector3 start = new(0f, bodyY, 0f);
        TrafficPhysicsShell? shell = bridge.SpawnShell(14, 1, _info!, new TrafficPoseSnapshot(
            start, Quaternion.Identity, Vector3.Zero, Vector3.Zero));
        Check("T14", "shell-spawned", shell != null, shell == null ? "SpawnShell returned null" : "id=14");
        if (shell == null) {
            await CloseAsync(bridge);
            return;
        }

        const float step = 1f / 30f;
        bridge.TryApplyPoseCommand(14, 1, new TrafficPoseSnapshot(
            start + new Vector3(0f, 0f, 1f), Quaternion.Identity, new Vector3(0f, 0f, 30f), Vector3.Zero, step));
        await NextFrame();
        float firstHalfZ = shell.GlobalPosition.Z;
        await NextFrame();
        float firstEndZ = shell.GlobalPosition.Z;
        Check("T14", "substep-midway", firstHalfZ > 0.2f && firstHalfZ < 0.8f,
            $"after one 1/60 step z={firstHalfZ:F3} (target 1.0; a direct write would be 1.0)");
        Check("T14", "substep-reaches-target", Mathf.Abs(firstEndZ - 1f) < 0.05f,
            $"after two steps z={firstEndZ:F3} (target 1.0)");

        bridge.TryApplyPoseCommand(14, 1, new TrafficPoseSnapshot(
            start + new Vector3(0f, 0f, 2f), Quaternion.Identity, new Vector3(0f, 0f, 30f), Vector3.Zero, step));
        await NextFrame();
        float secondHalfZ = shell.GlobalPosition.Z;
        Check("T14", "substep-no-pullback", secondHalfZ > firstEndZ + 0.2f && secondHalfZ < 1.8f,
            $"after next one 1/60 step z={secondHalfZ:F3} (expected ~1.5, not 1.0/2.0)");

        Quaternion turn = new(Vector3.Up, Mathf.Pi * 0.5f);
        Vector3 turnAngular = Vector3.Up * (Mathf.Pi * 0.5f / step);
        bridge.TryApplyPoseCommand(14, 1, new TrafficPoseSnapshot(
            start + new Vector3(0f, 0f, 2f), turn, Vector3.Zero, turnAngular, step));
        await NextFrame();
        float yaw = shell.GlobalBasis.GetEuler().Y;
        float angularSpeed = shell.LastWrittenAngularVelocity.Length();
        Check("T14", "substep-rotation-halfway", Mathf.Abs(yaw) > 0.2f && Mathf.Abs(yaw) < 1.3f,
            $"yaw={yaw:F3} rad after one 1/60 step (target pi/2=1.571; direct write would be 1.571)");
        Check("T14", "angular-velocity-written", angularSpeed > 20f && angularSpeed < 70f,
            $"|angular|={angularSpeed:F2} rad/s (90° over 1/30 s ≈ 47.1)");

        await CloseAsync(bridge);
    }

    /// <summary>
    /// T15 0x0C source: a fully inelastic head-on collision ends with both bodies at the same velocity
    /// (post-contact Δv ≈ 0), so scoring must use the pre-impact relative speed / contact impulse reported
    /// from <c>VehicleController._IntegrateForces</c>. This test drives a traffic-layer body into a player
    /// body and asserts that callback carries a real speed and a real impulse.
    /// </summary>
    private async Task TestT15_PreImpactTrafficContactAsync() {
        var probe = new VehicleController {
            Name = "ScoreProbe",
            Mass = PlayerMass,
            AutoBuild = false,
            CollisionLayer = WorldPhysicsLayers.Vehicle,
            CollisionMask = WorldPhysicsLayers.Traffic,
            ContactMonitor = true,
            MaxContactsReported = 4,
            ContinuousCd = true,
            GravityScale = 0f,
        };
        probe.AddChild(new CollisionShape3D { Shape = new BoxShape3D { Size = PlayerSize } });
        AddChild(probe);
        probe.GlobalPosition = new Vector3(20f, 1.5f, 0f);

        int events = 0;
        float preImpact = 0f;
        float impulse = 0f;
        probe.TrafficContactDetected += (_, relativeSpeed, normalImpulse) => {
            events++;
            preImpact = Mathf.Max(preImpact, relativeSpeed);
            impulse = Mathf.Max(impulse, normalImpulse);
        };

        var incoming = new RigidBody3D {
            Name = "IncomingTrafficBody",
            Mass = 1500f,
            CollisionLayer = WorldPhysicsLayers.Traffic,
            CollisionMask = WorldPhysicsLayers.Vehicle,
            GravityScale = 0f,
            CanSleep = false,
            ContinuousCd = true,
            ContactMonitor = true,
            MaxContactsReported = 4,
            LinearVelocity = new Vector3(0f, 0f, -12f),
        };
        incoming.AddChild(new CollisionShape3D { Shape = new BoxShape3D { Size = new Vector3(1.9f, 1.5f, 4.6f) } });
        AddChild(incoming);
        incoming.GlobalPosition = new Vector3(20f, 1.5f, 12f);

        for (int i = 0; i < 60; i++) {
            await NextFrame();
        }
        float effective = Mathf.Max(preImpact, impulse / Mathf.Max(1f, probe.Mass));
        Check("T15", "pre-impact-contact-event", events >= 1,
            $"events={events} preImpact={preImpact:F2} m/s impulse={impulse:F1} N*s " +
            "(contacts are reported from _IntegrateForces before the substep writes)");
        Check("T15", "contact-impulse-real", impulse > 1000f, $"impulse={impulse:F1} N*s");
        Check("T15", "0x0c-threshold-passed", effective >= 0.5f,
            $"effective={effective:F2} m/s from max(preImpact={preImpact:F2}, impulse/mass={impulse / probe.Mass:F2}) " +
            "(RouteSession.MinCollisionImpactSpeedMs=0.1; post-contact shared Δv alone would be ~0)");

        incoming.QueueFree();
        probe.QueueFree();
        await NextFrame();
    }

    // ================================================================== helpers

    private void CreateWorld() {
        _ground = new StaticBody3D {
            Name = "Ground",
            CollisionLayer = WorldPhysicsLayers.Road,
            CollisionMask = 0,
            PhysicsMaterialOverride = new PhysicsMaterial { Friction = 0f, Bounce = 0f },
        };
        _ground.AddChild(new CollisionShape3D { Shape = new BoxShape3D { Size = new Vector3(400f, 1f, 400f) } });
        AddChild(_ground);
        _ground.GlobalPosition = new Vector3(0f, -0.5f, 0f);
    }

    private TrafficPhysicsBridge NewBridge(string name) {
        var bridge = new TrafficPhysicsBridge { Name = name };
        AddChild(bridge);
        return bridge;
    }

    /// <summary>记录 ShellLatched 事件及其派发帧。事件由 bridge 在 _PhysicsProcess 派发，
    /// 因此派发帧应等于锁存帧（同帧内 _IntegrateForces 先锁存，_PhysicsProcess 后派发）。</summary>
    private sealed class IncidentLog {
        public readonly List<TrafficIncidentRequest> Items = new();
        public readonly List<int> DispatchFrames = new();
        public int Count => Items.Count;
        public TrafficIncidentRequest this[int index] => Items[index];
    }

    private IncidentLog CaptureIncidents(TrafficPhysicsBridge bridge) {
        var log = new IncidentLog();
        bridge.ShellLatched += incident => {
            log.Items.Add(incident);
            log.DispatchFrames.Add((int)Engine.GetPhysicsFrames());
        };
        return log;
    }

    /// <summary>把"壳盒中心"换算成 RigidBody3D 原点位置（壳 CollisionShape3D 带 CollisionShellCenter 偏移）。</summary>
    private Vector3 bodyCenterToBody(Vector3 boxCenter) => boxCenter - _info!.CollisionShellCenter;

    private RigidBody3D CreatePlayer(Vector3 position, Vector3 velocity, float gravity = 0f) {
        var body = new RigidBody3D {
            Name = "TestPlayer",
            Mass = PlayerMass,
            CollisionLayer = WorldPhysicsLayers.Vehicle,
            CollisionMask = WorldPhysicsLayers.Road | WorldPhysicsLayers.Traffic,
            GravityScale = gravity,
            CanSleep = false,
            ContinuousCd = true,
            LinearDamp = 0f,
            AngularDamp = 0f,
            LinearDampMode = RigidBody3D.DampMode.Replace,
            AngularDampMode = RigidBody3D.DampMode.Replace,
            PhysicsMaterialOverride = new PhysicsMaterial { Friction = 0f, Bounce = 0f },
        };
        body.AddChild(new CollisionShape3D { Shape = new BoxShape3D { Size = PlayerSize } });
        AddChild(body);
        body.GlobalPosition = position;
        body.LinearVelocity = velocity;
        return body;
    }

    private async Task CloseAsync(TrafficPhysicsBridge bridge, params Node[] others) {
        bridge.DespawnAll();
        foreach (Node node in others) {
            if (IsInstanceValid(node)) {
                node.QueueFree();
            }
        }
        if (IsInstanceValid(bridge)) {
            bridge.QueueFree();
        }
        for (int i = 0; i < 2; i++) {
            await NextFrame();
        }
    }

    private async Task NextFrame() => await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame);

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

    private void Check(string scenario, string name, bool condition, string detail) {
        _checks++;
        if (!condition) {
            _fails++;
            _failures.Add($"{scenario} {name}: {detail}");
        }
        GD.Print($"[TrafficPhysicsTest] {scenario} {name}: {(condition ? "PASS" : "FAIL")} | {detail}");
    }
}
