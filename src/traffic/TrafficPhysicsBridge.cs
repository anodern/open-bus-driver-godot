using System;
using System.Collections.Generic;
using BusDriver.World;
using Godot;

namespace BusDriver.Traffic;

/// <summary>壳的生命周期阶段。</summary>
public enum TrafficShellPhase {
    /// <summary>车道运动学：由外部目标快照驱动，<c>CustomIntegrator=true</c>（无重力/阻尼）。</summary>
    Kinematic = 0,
    /// <summary>碰撞后动力学：Jolt 全权接管（<c>CustomIntegrator=false</c>, gravity=1）。永久状态。</summary>
    PhysicsOwned = 1,
    /// <summary>已回收（节点已 QueueFree，仅作为查询结果存在）。</summary>
    Recycled = 2,
}

/// <summary>
/// 逐 tick 下发给壳的目标位姿快照（车道运动学阶段使用，物理接管后失效）。
/// <para><see cref="StepDuration"/> 是产生该目标的模拟步长（秒）：壳在 60/120 Hz 物理步里按
/// “上一目标 → 本目标”的区间平滑子步插值，消除 30 Hz 目标与 60 Hz 物理步之间的隔步回拉锯齿。
/// 0 表示未提供（测试直接构造快照时），此时壳直写目标位姿。</para>
/// </summary>
public readonly record struct TrafficPoseSnapshot(
    Vector3 Position,
    Quaternion Rotation,
    Vector3 LinearVelocity,
    Vector3 AngularVelocity,
    float StepDuration = 0f) {
    public Transform3D ToTransform() => new(new Basis(Rotation), Position);

    public static TrafficPoseSnapshot FromTransform(Transform3D transform, Vector3 linearVelocity = default,
                                                   Vector3 angularVelocity = default) => new(
        transform.Origin, transform.Basis.GetRotationQuaternion(), linearVelocity, angularVelocity);
}

/// <summary>锁存事件载荷：壳接触后进入物理接管，Director 用它把 AI 从"车道模拟"迁到"事故处理"。</summary>
public readonly record struct TrafficIncidentRequest(
    int Id,
    int Generation,
    string VehicleName,
    int Frame,
    int ContactCount,
    Vector3 Impulse,
    Vector3 Position,
    Vector3 LinearVelocity,
    Vector3 AngularVelocity);

/// <summary>只读壳状态快照（渲染池 / 诊断 / 测试读，不做分配）。</summary>
public readonly record struct TrafficShellState(
    int Id,
    int Generation,
    TrafficShellPhase Phase,
    string VehicleName,
    float MassKg,
    Vector3 Position,
    Quaternion Rotation,
    Vector3 LinearVelocity,
    Vector3 AngularVelocity,
    int ContactFrames,
    int LatchFrame,
    int WritesAfterLatch,
    int OwnedBlockedFrames,
    int LastOwnedBlockedFrame);

/// <summary>
/// 生产级 AI 交通物理桥接（task-7）。
///
/// <para><b>职责边界</b>：本类只管理"每辆被接管 AI 车 = 一个 <see cref="TrafficPhysicsShell"/> 刚体"，
/// 不关心车道图、不持有 Director 状态、不渲染。Director（task-6）通过本类 API 创建/驱动/回收壳，
/// 并消费 <see cref="ShellLatched"/> 事件。</para>
///
/// <para><b>线程归属</b>：全部 API 与事件都在主线程（Godot 场景树 / 物理步）调用。
/// <see cref="ShellLatched"/> 在 <see cref="_PhysicsProcess"/> 里派发，位于同一物理帧
/// <c>_IntegrateForces</c> 之后；因此 Director 可在帧内同步处理，也可排队到下一 tick。</para>
///
/// <para><b>生命周期</b>：SpawnShell → （每 tick）TryApplyPoseCommand → ShellLatched（锁存，此后命令被拒）
/// → DespawnShell（可选回收，重建时 Generation+1）。</para>
/// </summary>
public sealed partial class TrafficPhysicsBridge : Node3D {
    /// <summary>每个壳上报的最大接触数（P0 实测正撞 4 点、初始重叠 4 点足够）。</summary>
    public const int MaxContactsReported = 8;

    /// <summary>
    /// 车道运动学阶段**不**用于接管判定的接触层（地面）：AI 车壳正常贴着路面，
    /// 若地面接触也算接管，壳出生即被误锁存。只有与 Traffic/Vehicle（或未知层）的接触才锁存。
    /// </summary>
    public const uint KinematicGroundContactLayers = WorldPhysicsLayers.Road | WorldPhysicsLayers.Terrain;

    /// <summary>
    /// 出生位姿落地探测使用的层。只认路面/地形；建筑/公交站/路牌已迁到 <see cref="WorldPhysicsLayers.StaticProp"/>，
    /// 不再与地形同层，因此顶棚下的地面探测不会命中顶棚。
    /// </summary>
    public const uint SpawnGroundProbeLayers = WorldPhysicsLayers.Road | WorldPhysicsLayers.Terrain;

    /// <summary>出生落地余量默认值（米）：吸收双线性路面/曲率采样误差，同时保证壳不悬空。</summary>
    public const float DefaultSpawnGroundClearanceMeters = 0.04f;

    /// <summary><see cref="TryResolveSpawnPose"/> 求解器余量补偿的抬升步长（米）。</summary>
    public const float SpawnLiftStepMeters = 0.01f;

    /// <summary>
    /// 物理接管后（<see cref="TrafficShellPhase.PhysicsOwned"/>）壳与路面的接触摩擦。
    ///
    /// <para>车道运动学阶段必须 friction=0：位姿/速度每步由外部快照写入，地面摩擦只会与写入互斗
    /// （把壳拖慢/拱起），P0 平地上也是 friction=0。但同一 body 锁存成动力学体后，若材质仍是 0，
    /// Jolt 合成摩擦 sqrt(0×路面1.0)=0、阻尼也仍是 0，被撞飞的 AI 车会在地面上**无限滑行**
    /// （实测投诉"撞完在地面自由滑动"）。因此锁存瞬间把壳材质换成该值：Jolt 对路面默认摩擦 1.0
    /// 取 sqrt 合成，有效 μ≈0.87，8 m/s 起滑约 3.9 m 停下，看起来像被撞歪的车体在路面摩擦。</para>
    /// </summary>
    public const float OwnedContactFriction = 0.75f;

    /// <summary>
    /// 事故车视觉贴地探测：射线起点在壳刚体原点（世界 Y）上方该高度。
    ///
    /// <para>壳盒来自 PMC 车体碰撞（不含轮子），盒底比模型原点（轮平面）高一个"轮腔"。盒底落到路面后
    /// 刚体原点会沉到路面下方这么多；渲染必须把模型抬回轮平面，否则轮胎陷进地面。起点取 0.8 m 可覆盖
    /// 轮腔（0.16–0.45 m）+ 少量弹跳余量，又不会打到更上方的桥面/建筑。</para>
    /// </summary>
    public const float WreckGroundProbeUpMeters = 0.8f;

    /// <summary>事故车视觉贴地探测：射线下探总长度（米，含 <see cref="WreckGroundProbeUpMeters"/>）。</summary>
    public const float WreckGroundProbeDownMeters = 2.6f;

    /// <summary>抬升步数上限（20 × 1 cm = 20 cm；超过说明该处几何异常，宁可不生也不穿模）。</summary>
    public const int MaxSpawnLiftSteps = 20;

    /// <summary>查询 clear 之后仍追加的固定安全余量（米），吸收 Jolt 求解器 margin。</summary>
    public const float SpawnSolverPaddingMeters = 0.01f;

    /// <summary>
    /// 恢复路径位姿查询时沿 +Y 抬高壳盒的距离（米）。事故车静止时壳盒底面恰好压在路面上
    /// （轮腔已被路面"吃掉"），不抬高会被 Road/Terrain 命中，永远判不出 clear。
    /// </summary>
    public const float RecoveryClearanceLiftMeters = 0.06f;

    /// <summary>均质盒惯量（kg·m²）。Godot/Jolt 在未显式设置时也会算，这里显式设置保证与 <paramref name="massKg"/> 一致。</summary>
    public static Vector3 BoxInertia(float massKg, Vector3 size) {
        float x = size.X;
        float y = size.Y;
        float z = size.Z;
        return new Vector3(
            massKg / 12f * (y * y + z * z),
            massKg / 12f * (x * x + z * z),
            massKg / 12f * (x * x + y * y));
    }

    /// <summary>壳锁存后派发（主线程，同一物理帧内，_IntegrateForces 之后）。</summary>
    public event Action<TrafficIncidentRequest>? ShellLatched;

    /// <summary>仅测试用：把壳质量替换为 <see cref="DiagnosticInfiniteMassKg"/> 以复现"无限质量墙"错误行为。默认关闭。</summary>
    public bool DiagnosticInfiniteMass { get; set; }

    /// <summary>仅测试用 + <see cref="DiagnosticInfiniteMass"/> 时生效，默认 1e6 kg。</summary>
    public float DiagnosticInfiniteMassKg { get; set; } = 1_000_000f;

    /// <summary>壳节点挂载的父节点；为空时自动在第一个壳创建时建立 <c>Shells</c> 子节点。</summary>
    public Node3D? ShellContainer { get; set; }

    /// <summary>
    /// 为 true 时 <see cref="SpawnShell"/> 内部先调 <see cref="TryResolveSpawnPose"/> 再落位。
    /// 默认 <b>false</b>：保持 P4 T1–T9 / T3 / T6 的"按给定位姿出生"语义；生产成本建议显式调用
    /// <see cref="TryResolveSpawnPose"/>（可拿到 reason 与拒绝率统计），行为等价。
    /// </summary>
    public bool AutoSnapSpawnToGround { get; set; }

    /// <summary>出生落地余量（米），由 <see cref="TryResolveSpawnPose"/> 使用。</summary>
    public float SpawnGroundClearanceMeters { get; set; } = DefaultSpawnGroundClearanceMeters;

    /// <summary>诊断计数：<see cref="TryResolveSpawnPose"/> 成功修正次数（只读统计，不影响物理/生命周期）。</summary>
    public int SpawnPoseResolvedCount { get; private set; }

    /// <summary>诊断计数：<see cref="TryResolveSpawnPose"/> 失败次数（该处无路面命中/无物理空间）。</summary>
    public int SpawnPoseResolveFailedCount { get; private set; }

    /// <summary>诊断计数：期望位姿本来会与碰撞体相交、已被修正的出生点数量。</summary>
    public int SpawnPenetrationPreventedCount { get; private set; }

    /// <summary>诊断计数：<see cref="IsSpawnPoseClear"/> 判为不清（相交）的次数。</summary>
    public int SpawnPoseUnclearCount { get; private set; }

    /// <summary>诊断：单次出生位姿求解中求解器余量补偿的最大抬升量（米）。</summary>
    public float SpawnSolverLiftMaxMeters { get; private set; }

    /// <summary>诊断：所有出生位姿求解中求解器余量补偿的累计抬升量（米）。</summary>
    public float SpawnSolverLiftTotalMeters { get; private set; }

    public int SpawnedShellCount { get; private set; }
    public int RecycledShellCount { get; private set; }
    public int ActiveShellCount => _shells.Count;
    public int AcceptedCommandCount { get; private set; }
    public int RejectedStaleGenerationCount { get; private set; }
    public int RejectedOwnedCommandCount { get; private set; }
    public int MissingShellCommandCount { get; private set; }
    public int IncidentCount { get; private set; }
    public int PendingIncidentCount => _pendingIncidents.Count;

    /// <summary>恢复逻辑把壳从事故刚体切回车道运动学的次数（诊断/测试）。</summary>
    public int OwnedExitCount { get; private set; }

    /// <summary>恢复路径位姿被判为"被挡住"的次数（诊断/测试）。</summary>
    public int RecoveryPoseUnclearCount { get; private set; }

    /// <summary>当前存活壳的 ID（升序，主线程快照）。</summary>
    public IReadOnlyList<int> ShellIds => _shellIds;

    private readonly Dictionary<int, TrafficPhysicsShell> _shells = new();
    private readonly List<int> _shellIds = new();
    private readonly Queue<TrafficIncidentRequest> _pendingIncidents = new();
    private Node3D? _defaultContainer;

    // ------------------------------------------------------------------ lifecycle

    public override void _Ready() {
        EnsureContainer();
        SetPhysicsProcess(true);
    }

    private Node3D EnsureContainer() {
        if (ShellContainer != null && IsInstanceValid(ShellContainer)) {
            return ShellContainer;
        }
        if (_defaultContainer != null && IsInstanceValid(_defaultContainer)) {
            return _defaultContainer;
        }
        _defaultContainer = new Node3D { Name = "Shells" };
        AddChild(_defaultContainer);
        ShellContainer = _defaultContainer;   // 回写属性，外部（测试/场景）可观察容器
        return _defaultContainer;
    }

    // ------------------------------------------------------------------ spawn / recycle

    /// <summary>
    /// 为一辆 AI 车创建有限质量碰撞壳。<paramref name="id"/> 已存在时返回 null（必须显式 Despawn 再重建）。
    /// </summary>
    /// <param name="id">业务 ID（Director 的实体 ID）。</param>
    /// <param name="generation">代次；重建时递增，旧代次命令全部失效。</param>
    /// <param name="info">资产库的车辆信息（壳尺寸/中心/质量/惯量来源）。</param>
    /// <param name="initialPose">初始位姿+速度（车道运动学阶段起点）。只有 <see cref="AutoSnapSpawnToGround"/>=true
    /// 时才会被修正为不穿透路面的位姿；否则按给定值落位。</param>
    public TrafficPhysicsShell? SpawnShell(int id, int generation, TrafficModelInfo info,
                                           TrafficPoseSnapshot initialPose) {
        if (_shells.ContainsKey(id)) {
            GD.PushError($"TrafficPhysicsBridge.SpawnShell: shell#{id} already exists; despawn first");
            return null;
        }
        if (info == null) {
            GD.PushError("TrafficPhysicsBridge.SpawnShell: null TrafficModelInfo");
            return null;
        }
        if (!info.HasCollisionShell) {
            GD.PushWarning($"TrafficPhysicsBridge.SpawnShell: {info.VehicleName} has no collision shell; " +
                           $"using BodySize as fallback");
        }

        ResolveShellBox(info, out Vector3 size, out Vector3 center);
        float massKg = DiagnosticInfiniteMass
            ? Mathf.Max(1f, DiagnosticInfiniteMassKg)
            : Mathf.Max(1f, info.CollisionShellMassKg > 0f ? info.CollisionShellMassKg : info.MassKg);

        string snapReason = string.Empty;
        if (AutoSnapSpawnToGround &&
            TryResolveSpawnPose(info, initialPose, out TrafficPoseSnapshot snapped, out snapReason)) {
            initialPose = snapped;
        } else if (AutoSnapSpawnToGround) {
            GD.PushWarning($"TrafficPhysicsBridge.SpawnShell: shell#{id} spawn pose not resolved " +
                           $"({snapReason}); using desired pose");
        }

        var shell = new TrafficPhysicsShell();
        // 必须先入树再 Configure：Node3D.GlobalPosition/GlobalBasis 在未入树时会报
        // "Condition !is_inside_tree() is true" 并被忽略（初版 T8 五个壳全部堆在原点就是这个 bug）。
        EnsureContainer().AddChild(shell);
        shell.Configure(this, id, generation, info.VehicleName, massKg, size, center, initialPose);

        _shells[id] = shell;
        _shellIds.Add(id);
        _shellIds.Sort();
        SpawnedShellCount++;
        return shell;
    }

    // ------------------------------------------------------------------ spawn pose resolution (task-13)

    /// <summary>
    /// 把期望出生位姿修正为**不穿透路面**的位姿：沿车身前/中/后 + 左/中/右打 5 条向下射线
    /// （mask = <see cref="SpawnGroundProbeLayers"/>），用命中点拟合路面法线做俯仰/侧倾对齐，
    /// 再按外壳盒 8 个角的最低点取"最高地面点 + <see cref="SpawnGroundClearanceMeters"/> m"落位。
    ///
    /// <para><b>纯查询</b>：只做 <see cref="PhysicsDirectSpaceState3D"/> 查询与纯数学，不创建/修改刚体、
    /// 不改壳生命周期；除诊断计数外不修改桥接状态，因此可在 <c>_Process</c> 里对多个候选位姿连续调用。</para>
    ///
    /// <para><b>失败</b>：该处没有任何 Road/Terrain 命中（空中/地图外）、桥接不在场景树内、info 为空 →
    /// 返回 false，<paramref name="resolved"/> 原样返回 <paramref name="desired"/>，Director 应跳过/下 tick 重试。</para>
    /// </summary>
    public bool TryResolveSpawnPose(TrafficModelInfo info, in TrafficPoseSnapshot desired,
                                    out TrafficPoseSnapshot resolved, out string reason) {
        resolved = desired;
        if (info == null) {
            reason = "null TrafficModelInfo";
            SpawnPoseResolveFailedCount++;
            return false;
        }

        PhysicsDirectSpaceState3D? space = GetWorld3D()?.DirectSpaceState;
        if (space == null) {
            reason = "bridge has no physics space (not inside a scene tree?)";
            SpawnPoseResolveFailedCount++;
            return false;
        }

        ResolveShellBox(info, out Vector3 size, out Vector3 center);
        Basis desiredBasis = new(desired.Rotation);
        Vector3 forward = desiredBasis.Z;
        Vector3 forwardFlat = new(forward.X, 0f, forward.Z);
        if (forwardFlat.LengthSquared() < 1e-6f) {
            forwardFlat = new Vector3(0f, 0f, 1f);
        }
        forwardFlat = forwardFlat.Normalized();
        // 物理右侧 = forward × up = (fz, 0, -fx)；探测点前后左右对称，符号不影响结果。
        Vector3 rightFlat = new(forwardFlat.Z, 0f, -forwardFlat.X);

        Vector3 boxCenter = desired.Position + desiredBasis * center;
        float halfX = size.X * 0.5f;
        float halfY = size.Y * 0.5f;
        float halfZ = size.Z * 0.5f;
        float lift = Mathf.Max(6f, size.Y * 2f);
        float drop = lift + Mathf.Max(8f, size.Y * 8f);

        // 探测顺序固定：0=中心 1=前 2=后 3=右 4=左（与 forward/right 对齐）。
        Vector3[] offsets = {
            Vector3.Zero,
            forwardFlat * (halfZ * 0.8f),
            forwardFlat * (-halfZ * 0.8f),
            rightFlat * (halfX * 0.8f),
            rightFlat * (-halfX * 0.8f),
        };
        var hitPoints = new Vector3[offsets.Length];
        var hitOk = new bool[offsets.Length];
        int hitCount = 0;
        float groundPeakY = float.NegativeInfinity;
        for (int i = 0; i < offsets.Length; i++) {
            Vector3 from = boxCenter + offsets[i] + Vector3.Up * lift;
            if (TryRaycastDown(space, from, drop, out Vector3 point)) {
                hitPoints[i] = point;
                hitOk[i] = true;
                hitCount++;
                if (point.Y > groundPeakY) {
                    groundPeakY = point.Y;
                }
            }
        }

        if (hitCount == 0) {
            reason = $"no road/terrain under spawn pose (y={desired.Position.Y:F2}, probes=0/5)";
            SpawnPoseResolveFailedCount++;
            return false;
        }

        // 路面法线：前/后/右三点拟合平面（曲率+坡度都会体现在三点高度差里）。三点不全命中时退回世界向上，
        // 只做高度对齐——比"按 lane Up 硬贴"更保守：不会把车壳转到与真实路面不一致的俯仰上。
        Vector3 normal = Vector3.Up;
        if (hitOk[1] && hitOk[2] && hitOk[3]) {
            Vector3 candidate = (hitPoints[1] - hitPoints[2]).Cross(hitPoints[3] - hitPoints[2]);
            if (candidate.LengthSquared() > 1e-8f) {
                candidate = candidate.Normalized();
                if (candidate.Y < 0f) {
                    candidate = -candidate;
                }
                if (float.IsFinite(candidate.X) && float.IsFinite(candidate.Y) && float.IsFinite(candidate.Z) &&
                    candidate.Y > 0.5f) {
                    normal = candidate;
                }
            }
        }

        Vector3 planeForward = forward - normal * forward.Dot(normal);
        if (planeForward.LengthSquared() < 1e-6f) {
            planeForward = forwardFlat;
        }
        planeForward = planeForward.Normalized();
        Vector3 planeRight = normal.Cross(planeForward).Normalized();   // Basis X = up × forward
        var basis = new Basis(planeRight, normal, planeForward);

        // 旋转后盒子的最低角：盒底 = 最高地面点 + 余量 → 保证整块盒（含前后端/左右角）都不穿透。
        float lowestCornerY = float.MaxValue;
        for (int sx = -1; sx <= 1; sx += 2) {
            for (int sy = -1; sy <= 1; sy += 2) {
                for (int sz = -1; sz <= 1; sz += 2) {
                    Vector3 local = center + new Vector3(halfX * sx, halfY * sy, halfZ * sz);
                    float cornerY = (basis * local).Y;
                    if (cornerY < lowestCornerY) {
                        lowestCornerY = cornerY;
                    }
                }
            }
        }

        float bodyY = groundPeakY + SpawnGroundClearanceMeters - lowestCornerY;
        resolved = new TrafficPoseSnapshot(
            new Vector3(desired.Position.X, bodyY, desired.Position.Z),
            basis.GetRotationQuaternion(),
            desired.LinearVelocity,
            desired.AngularVelocity);

        // 求解器余量：shape query 用精确几何判断，Jolt 求解器还会叠 margin/恢复，实测 4 cm 余量下
        // 仍有长壳（gmc_10ft，9 m 级）在出生首帧擦出 ~100 N*s 的接触冲量。按 1 cm 步进抬升直到查询
        // clear，再额外加一个固定安全余量；代价只是几厘米的视觉悬浮，避免把正常停放误判成穿透。
        int liftSteps = LiftUntilClear(space, info, ref resolved, SpawnLiftStepMeters, MaxSpawnLiftSteps);
        resolved = resolved with {
            Position = resolved.Position + Vector3.Up * SpawnSolverPaddingMeters,
        };
        float liftedBy = liftSteps * SpawnLiftStepMeters + SpawnSolverPaddingMeters;

        bool desiredClear = IsSpawnPoseClearInternal(space, info, desired, out _);
        bool resolvedClear = IsSpawnPoseClearInternal(space, info, resolved, out string resolvedDetail);
        SpawnPoseResolvedCount++;
        if (!desiredClear) {
            SpawnPenetrationPreventedCount++;
        }

        reason = $"snapped y {desired.Position.Y:F3}->{resolved.Position.Y:F3} m " +
                 $"(groundPeak={groundPeakY:F3}, clearance={SpawnGroundClearanceMeters:F2} m, " +
                 $"solverLift={liftedBy:F2} m, probes={hitCount}/5, " +
                 $"normal=({normal.X:F2},{normal.Y:F2},{normal.Z:F2}), desiredClear={desiredClear}, " +
                 $"resolvedClear={resolvedClear}{(resolvedClear ? string.Empty : "; " + resolvedDetail)})";
        SpawnSolverLiftMaxMeters = Mathf.Max(SpawnSolverLiftMaxMeters, liftedBy);
        SpawnSolverLiftTotalMeters += liftedBy;
        return true;
    }

    /// <summary>
    /// 逐步抬升 <paramref name="pose"/>，直到壳盒形状查询返回 clear（最多 <paramref name="maxSteps"/> 步）。
    /// 返回实际抬升步数。用于吸收"查询精确 clear 但求解器 margin 仍产生擦地接触"的边界情形。
    /// 纯查询 + 纯数学，不修改刚体或物理状态。
    /// </summary>
    private static int LiftUntilClear(PhysicsDirectSpaceState3D space, TrafficModelInfo info,
                                      ref TrafficPoseSnapshot pose, float stepMeters, int maxSteps) {
        for (int steps = 0; steps < maxSteps; steps++) {
            if (IsSpawnPoseClearInternal(space, info, pose, out _)) {
                return steps;
            }

            pose = pose with { Position = pose.Position + Vector3.Up * stepMeters };
        }

        return maxSteps;
    }

    /// <summary>
    /// 以该车型的壳盒做形状查询（mask = Road|Terrain|Vehicle|Traffic），判断该位姿是否会与任何碰撞体相交。
    /// 用途：<b>建筑碰撞与地形同在 Terrain 层</b>（`BuildingSpawner.cs:846`），仅靠层无法区分，出生前用本方法
    /// 对已落地位姿做最后一道过滤；Director 对返回 false 的位姿应跳过/重试。纯查询，不修改物理状态。
    /// </summary>
    public bool IsSpawnPoseClear(TrafficModelInfo info, in TrafficPoseSnapshot pose, out string reason) {
        if (info == null) {
            reason = "null TrafficModelInfo";
            SpawnPoseUnclearCount++;
            return false;
        }
        PhysicsDirectSpaceState3D? space = GetWorld3D()?.DirectSpaceState;
        if (space == null) {
            reason = "bridge has no physics space (not inside a scene tree?)";
            SpawnPoseUnclearCount++;
            return false;
        }

        bool clear = IsSpawnPoseClearInternal(space, info, pose, out reason);
        if (!clear) {
            SpawnPoseUnclearCount++;
        }
        return clear;
    }

    private static bool IsSpawnPoseClearInternal(PhysicsDirectSpaceState3D space, TrafficModelInfo info,
                                                 in TrafficPoseSnapshot pose, out string reason) {
        ResolveShellBox(info, out Vector3 size, out Vector3 center);
        var basis = new Basis(pose.Rotation);
        var query = new PhysicsShapeQueryParameters3D {
            Shape = new BoxShape3D { Size = size },
            Transform = new Transform3D(basis, pose.Position + basis * center),
            CollisionMask = WorldPhysicsLayers.Road | WorldPhysicsLayers.Terrain
                            | WorldPhysicsLayers.Vehicle | WorldPhysicsLayers.Traffic
                            | WorldPhysicsLayers.StaticProp,
            CollideWithAreas = false,
        };
        Godot.Collections.Array<Godot.Collections.Dictionary> hits = space.IntersectShape(query, 8);
        if (hits.Count == 0) {
            reason = "clear";
            return true;
        }

        var builder = new System.Text.StringBuilder();
        builder.Append(hits.Count).Append(" overlap(s): ");
        for (int i = 0; i < hits.Count; i++) {
            Godot.Collections.Dictionary hit = hits[i];
            string colliderName = "?";
            uint layer = 0;
            if (hit.TryGetValue("collider", out Variant collider) &&
                collider.AsGodotObject() is CollisionObject3D body) {
                colliderName = body.Name.ToString();
                layer = body.CollisionLayer;
            }
            if (i > 0) {
                builder.Append(", ");
            }
            builder.Append("layer=").Append(layer)
                .Append(' ').Append(ClassifySpawnOverlap(layer, colliderName))
                .Append(" name=").Append(colliderName);
        }
        reason = builder.ToString();
        return false;
    }

    /// <summary>层 + 命名启发式区分碰撞体来源（建筑碰撞在 Terrain 层且命名为 <c>*_col</c>；地形为 <c>terrain_*</c>）。</summary>
    public static string ClassifySpawnOverlap(uint layer, string colliderName) {
        if (layer == WorldPhysicsLayers.Road) {
            return "road";
        }
        if (layer == WorldPhysicsLayers.Terrain) {
            return colliderName.StartsWith("terrain_", StringComparison.Ordinal)
                ? "terrain"
                : "terrain-layer-static(building-or-prop)";
        }
        if (layer == WorldPhysicsLayers.Vehicle) {
            return "vehicle";
        }
        if (layer == WorldPhysicsLayers.Traffic) {
            return "traffic";
        }
        if (layer == WorldPhysicsLayers.StaticProp) {
            return "static-prop(building-or-prop)";
        }
        return "other";
    }

    /// <summary>
    /// 事故车视觉贴地探测：从壳刚体原点上方 <see cref="WreckGroundProbeUpMeters"/> 向下
    /// <see cref="WreckGroundProbeDownMeters"/> 打一条 Road/Terrain 射线，返回命中地面高度。
    ///
    /// <para>只做查询、不改物理。用途见 <see cref="TrafficRenderPool.ApplyShellTransform(int, Transform3D, bool, float)"/>：
    /// 事故车的壳盒（PMC 车体、不含轮子）落地后刚体原点沉到路面下方一个轮腔，渲染层按探测到的地面
    /// 把模型连续抬回轮平面。探测失败（悬空/飞出地图）返回 false，调用方保持壳体位姿不变。</para>
    /// </summary>
    public bool TryProbeWreckGround(Vector3 shellOrigin, out float groundY) =>
        TryProbeWreckGround(shellOrigin, WreckGroundProbeUpMeters, WreckGroundProbeDownMeters, out groundY);

    /// <summary>
    /// Same probe with explicit vertical extents. The recovery manoeuvre samples at the interpolated
    /// trajectory Y (e.g. 76 m on bus1) and probes <c>fallback + up</c> / <c>down</c> so a wreck that is
    /// still settling above/below the lane plane still finds the road instead of falling back to y=0.
    /// </summary>
    public bool TryProbeWreckGround(Vector3 shellOrigin, float upMeters, float downMeters, out float groundY) {
        groundY = 0f;
        PhysicsDirectSpaceState3D? space = GetWorld3D()?.DirectSpaceState;
        if (space is null) {
            return false;
        }
        if (!TryRaycastDown(space, shellOrigin + Vector3.Up * Mathf.Max(0f, upMeters),
                Mathf.Max(0.1f, downMeters), out Vector3 point)) {
            return false;
        }
        groundY = point.Y;
        return true;
    }

    private static bool TryRaycastDown(PhysicsDirectSpaceState3D space, Vector3 from, float distance,
                                       out Vector3 point) {
        point = default;
        var query = PhysicsRayQueryParameters3D.Create(from, from + Vector3.Down * distance,
            SpawnGroundProbeLayers);
        query.CollideWithAreas = false;
        Godot.Collections.Dictionary hit = space.IntersectRay(query);
        if (hit.Count == 0 || !hit.TryGetValue("position", out Variant hitPosition)) {
            return false;
        }
        point = hitPosition.AsVector3();
        return float.IsFinite(point.X) && float.IsFinite(point.Y) && float.IsFinite(point.Z);
    }

    /// <summary>
    /// 恢复：把已锁存的壳切回车道运动学（<see cref="TrafficPhysicsShell.ExitPhysicsOwned"/>）。
    /// 只接受同一 generation 且当前确实处于物理接管的壳；调用方必须先确认残骸已停稳且位姿不穿插。
    /// </summary>
    public bool TryExitPhysicsOwned(int id, int generation) {
        if (!_shells.TryGetValue(id, out TrafficPhysicsShell? shell) || !IsInstanceValid(shell)) {
            return false;
        }
        if (shell.Generation != generation || !shell.PhysicsOwned) {
            return false;
        }
        shell.ExitPhysicsOwned();
        OwnedExitCount++;
        return true;
    }

    /// <summary>
    /// 止损反向：恢复机动被挡/被中止后，把壳从"零重力运动学"切回重力接管并清零速度
    /// （<see cref="TrafficPhysicsShell.ReenterPhysicsOwnedFromRecovery"/>）。只接受同一 generation、
    /// 且当前确实未处于物理接管的壳（其它情况返回 false，调用方无需处理）。
    /// </summary>
    public bool TryReenterPhysicsOwned(int id, int generation) {
        if (!_shells.TryGetValue(id, out TrafficPhysicsShell? shell) || !IsInstanceValid(shell)) {
            return false;
        }
        if (shell.Generation != generation || shell.PhysicsOwned) {
            return false;
        }
        shell.ReenterPhysicsOwnedFromRecovery();
        RecoveryReenterCount++;
        return true;
    }

    /// <summary>恢复中止后切回物理接管的次数（诊断/测试）。</summary>
    public int RecoveryReenterCount { get; private set; }

    /// <summary>
    /// 恢复机动路径检查：该位姿是否会让壳盒撞上建筑/车辆/其它交通壳。
    ///
    /// <para>与 <see cref="IsSpawnPoseClear"/> 的区别：壳盒沿 +Y 抬高
    /// <see cref="RecoveryClearanceLiftMeters"/>，并忽略 Road 层与 <c>terrain_*</c> 地面命中
    /// （事故车本来就贴着路面行驶/滑行，地面不是阻挡）；只把建筑碰撞、车辆、其它交通壳算作阻挡。
    /// 排除 <paramref name="ownShellId"/> 自己的刚体，否则查询永远命中自身。</para>
    /// </summary>
    public bool IsRecoveryPoseClear(TrafficModelInfo info, in TrafficPoseSnapshot pose, int ownShellId,
                                    out string reason) {
        reason = "clear";
        PhysicsDirectSpaceState3D? space = GetWorld3D()?.DirectSpaceState;
        if (space == null) {
            reason = "no physics space";
            RecoveryPoseUnclearCount++;
            return false;
        }
        ResolveShellBox(info, out Vector3 size, out Vector3 center);
        var basis = new Basis(pose.Rotation);
        var query = new PhysicsShapeQueryParameters3D {
            Shape = new BoxShape3D { Size = size },
            Transform = new Transform3D(basis,
                pose.Position + basis * center + Vector3.Up * RecoveryClearanceLiftMeters),
            CollisionMask = WorldPhysicsLayers.Road | WorldPhysicsLayers.Terrain
                            | WorldPhysicsLayers.Vehicle | WorldPhysicsLayers.Traffic
                            | WorldPhysicsLayers.StaticProp,
            CollideWithAreas = false,
        };
        if (ownShellId >= 0 && _shells.TryGetValue(ownShellId, out TrafficPhysicsShell? own) &&
            IsInstanceValid(own)) {
            query.Exclude = new Godot.Collections.Array<Rid> { own.GetRid() };
        }

        Godot.Collections.Array<Godot.Collections.Dictionary> hits = space.IntersectShape(query, 8);
        if (hits.Count == 0) {
            return true;
        }

        var builder = new System.Text.StringBuilder();
        int blocking = 0;
        for (int i = 0; i < hits.Count; i++) {
            Godot.Collections.Dictionary hit = hits[i];
            string colliderName = "?";
            uint layer = 0;
            if (hit.TryGetValue("collider", out Variant collider) &&
                collider.AsGodotObject() is CollisionObject3D body) {
                colliderName = body.Name.ToString();
                layer = body.CollisionLayer;
            }
            // 地面不是阻挡：路面层与 terrain_* 静态地形都允许接触。
            if (layer == WorldPhysicsLayers.Road) {
                continue;
            }
            if (layer == WorldPhysicsLayers.Terrain &&
                colliderName.StartsWith("terrain_", StringComparison.Ordinal)) {
                continue;
            }
            // StaticProp is always a blocker (buildings, shelters, signs) — never "ground".
            if (blocking > 0) {
                builder.Append(", ");
            }
            builder.Append("layer=").Append(layer)
                .Append(' ').Append(ClassifySpawnOverlap(layer, colliderName))
                .Append(" name=").Append(colliderName);
            blocking++;
        }

        if (blocking == 0) {
            return true;   // 只有地面接触
        }
        reason = $"{blocking} blocking overlap(s): {builder}";
        RecoveryPoseUnclearCount++;
        return false;
    }

    /// <summary>壳盒尺寸/中心（与 <see cref="SpawnShell"/> 使用同一套退化规则）。</summary>
    public static void ResolveShellBox(TrafficModelInfo info, out Vector3 size, out Vector3 center) {
        size = info.CollisionShellSize;
        if (size.X <= 0.05f || size.Y <= 0.05f || size.Z <= 0.05f) {
            size = info.BodySize;
        }
        if (size.X <= 0.05f || size.Y <= 0.05f || size.Z <= 0.05f) {
            size = new Vector3(1.9f, 1.4f, 4.6f);
        }
        center = info.HasCollisionShell ? info.CollisionShellCenter : Vector3.Zero;
    }

    /// <summary>回收壳（QueueFree，节点在本帧末释放）。必须在主线程非物理回调中调用。</summary>
    public bool DespawnShell(int id) {
        if (!_shells.TryGetValue(id, out TrafficPhysicsShell? shell)) {
            return false;
        }
        _shells.Remove(id);
        _shellIds.Remove(id);
        if (IsInstanceValid(shell)) {
            shell.QueueFree();
        }
        RecycledShellCount++;
        return true;
    }

    public void DespawnAll() {
        foreach (int id in _shellIds.ToArray()) {
            DespawnShell(id);
        }
    }

    // ------------------------------------------------------------------ commands

    /// <summary>
    /// 未锁存时下发给定的车道目标（位姿+速度）。返回 false = 命令被拒（壳不存在/代次过期/已物理接管），
    /// 此时调用方应停止驱动该车。旧 generation 的命令一律无效。
    /// </summary>
    public bool TryApplyPoseCommand(int id, int generation, in TrafficPoseSnapshot pose) {
        if (!_shells.TryGetValue(id, out TrafficPhysicsShell? shell) || !IsInstanceValid(shell)) {
            MissingShellCommandCount++;
            return false;
        }
        if (shell.Generation != generation) {
            RejectedStaleGenerationCount++;
            shell.NotifyRejected();
            return false;
        }
        if (shell.PhysicsOwned) {
            RejectedOwnedCommandCount++;
            shell.NotifyRejectedOwned();
            return false;
        }
        if (!shell.ApplyPoseCommand(generation, pose)) {
            RejectedOwnedCommandCount++;
            return false;
        }
        AcceptedCommandCount++;
        return true;
    }

    // ------------------------------------------------------------------ queries

    public TrafficPhysicsShell? GetShell(int id) => _shells.TryGetValue(id, out TrafficPhysicsShell? shell) ? shell : null;

    public TrafficShellPhase? GetPhase(int id) {
        if (!_shells.TryGetValue(id, out TrafficPhysicsShell? shell)) {
            return null;
        }
        return shell.PhysicsOwned ? TrafficShellPhase.PhysicsOwned : TrafficShellPhase.Kinematic;
    }

    public bool IsPhysicsOwned(int id) => _shells.TryGetValue(id, out TrafficPhysicsShell? shell) && shell.PhysicsOwned;

    /// <summary>读取壳当前物理状态（渲染池/诊断用）。</summary>
    public bool TryGetState(int id, out TrafficShellState state) {
        state = default;
        if (!_shells.TryGetValue(id, out TrafficPhysicsShell? shell) || !IsInstanceValid(shell)) {
            return false;
        }
        state = new TrafficShellState(
            shell.ShellId, shell.Generation,
            shell.PhysicsOwned ? TrafficShellPhase.PhysicsOwned : TrafficShellPhase.Kinematic,
            shell.VehicleName, shell.Mass,
            shell.GlobalPosition, shell.GlobalBasis.GetRotationQuaternion(),
            shell.LinearVelocity, shell.AngularVelocity,
            shell.ContactFrames, shell.LatchFrame, shell.WritesAfterLatch,
            shell.OwnedBlockedFrames, shell.LastOwnedBlockedFrame);
        return true;
    }

    /// <summary>壳的实际物理刚体（测试/诊断用；Director 一般只用 <see cref="TryGetState"/>）。</summary>
    public TrafficPhysicsShell? GetShellBody(int id) => GetShell(id);

    /// <summary>当前存活 RigidBody3D 数（含已被回收但尚未释放的节点；泄漏断言用）。</summary>
    public int LiveRigidBodyCount {
        get {
            int count = 0;
            foreach (TrafficPhysicsShell? shell in _shells.Values) {
                if (IsInstanceValid(shell)) {
                    count++;
                }
            }
            return count;
        }
    }

    // ------------------------------------------------------------------ incidents

    /// <summary>轮询式消费锁存事件（与 <see cref="ShellLatched"/> 事件等价，二选一）。</summary>
    public bool TryDequeueIncident(out TrafficIncidentRequest incident) => _pendingIncidents.TryDequeue(out incident);

    internal void OnShellLatched(TrafficPhysicsShell shell) {
        if (shell.PendingIncident is not { } incident) {
            return;
        }
        _pendingIncidents.Enqueue(incident);
        IncidentCount++;
    }

    internal void LogShellSignal(int shellId, Node body) {
        // 信号仅作诊断：P0 已证明"仅信号锁存"会损失首次冲量，生产路线禁止依赖它。
        // 只打印每个壳的第一条信号：事故车翻滚/滑行时每接触一个新碰撞体都会触发 BodyEntered，
        // 逐条打印会刷屏（一次碰撞几十行），而诊断价值只在"这个壳到底有没有收到信号"。
        if (!OS.IsDebugBuild()) {
            return;
        }
        if (_shells.TryGetValue(shellId, out TrafficPhysicsShell? shell) && shell.BodyEnteredSignals > 1) {
            return;
        }
        GD.Print($"[TrafficPhysics] shell#{shellId} body_entered={body?.Name} " +
                 "(diagnostic only, first signal per shell; latch is done in _IntegrateForces)");
    }

    public override void _PhysicsProcess(double delta) {
        while (_pendingIncidents.Count > 0) {
            TrafficIncidentRequest incident = _pendingIncidents.Dequeue();
            ShellLatched?.Invoke(incident);
        }
    }
}
