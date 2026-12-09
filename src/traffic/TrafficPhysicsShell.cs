using System;
using BusDriver.World;
using Godot;

namespace BusDriver.Traffic;

/// <summary>
/// 生产 AI 交通碰撞壳（有限质量 <see cref="RigidBody3D"/> + 单 <see cref="BoxShape3D"/>）。
///
/// <para><b>与 P0 定论一致的行为</b>（见 docs/ai-traffic-p0-collision.md §2 与
/// docs/ai-traffic-p4-physics.md）：</para>
/// <list type="number">
/// <item>车道运动学阶段：<c>CustomIntegrator=true</c>（屏蔽默认重力/阻尼），每个物理步在
/// <see cref="RigidBody3D._IntegrateForces"/> 内把外部下发的 <see cref="TrafficPoseSnapshot"/>
/// 写进 <see cref="PhysicsDirectBodyState3D"/>（位姿 + 线速度 + 角速度）。</item>
/// <item>同一回调里<b>先读接触</b>：<c>GetContactCount() &gt; 0</c> 或任一
/// <c>GetContactImpulse()</c> 非零 → 立即锁存 <see cref="PhysicsOwned"/>，本帧起绝不写位姿/速度。</item>
/// <item>锁存同时置 <c>CustomIntegrator=false</c>、<c>GravityScale=1</c>：同一 body / 同一 shape / 同一
/// mass / 同一惯量，之后完全由 Jolt 动力学接管（禁止删旧建新、禁止二次接管）。</item>
/// <item>锁存帧向桥接层提交一条 <see cref="TrafficIncidentRequest"/>；旧 generation 的命令被拒绝。</item>
/// <item>初始重叠（出生后前几个物理步就有接触）给出显式 <see cref="InitialOverlapDiagnostic"/>，不静默穿透。</item>
/// </list>
///
/// <para><b>禁用路线</b>：绝不在 <c>_PhysicsProcess</c> 里写目标速度；绝不只靠 <c>body_entered</c> 信号锁存
/// （P0 实测该组合损失首次冲量 15%）。</para>
///
/// <para><b>线程归属</b>：只在主线程（Godot 场景树/物理步）使用。</para>
/// </summary>
public partial class TrafficPhysicsShell : RigidBody3D {
    /// <summary>物理步内可见接触后立即锁存的标记；一旦为 true 本壳永久归 Jolt 所有。</summary>
    public bool PhysicsOwned { get; private set; }

    /// <summary>业务 ID（由 <see cref="TrafficPhysicsBridge"/> 分配，与 Director 的实体 ID 相同）。</summary>
    public int ShellId { get; private set; } = -1;

    /// <summary>生命周期代次：重建/回收后旧命令必须失效。</summary>
    public int Generation { get; private set; }

    public string VehicleName { get; private set; } = "";

    public TrafficPhysicsBridge? Owner { get; private set; }

    public int SpawnFrame { get; private set; } = -1;
    public int LatchFrame { get; private set; } = -1;
    public string LatchReason { get; private set; } = "";
    public int FirstContactCount { get; private set; }
    public int ContactFrames { get; private set; }
    public Vector3 FirstContactImpulse { get; private set; }
    public Vector3 LatchLinearVelocity { get; private set; }
    public Vector3 LatchPosition { get; private set; }

    /// <summary>出生后立即重叠（物理上不应发生，说明 spawn/route 分层有 bug）。</summary>
    public bool InitialOverlapDetected { get; private set; }
    public string InitialOverlapDiagnostic { get; private set; } = "";

    /// <summary>已接受的外部位姿命令次数（锁存后不再增长）。</summary>
    public int AppliedCommands { get; private set; }
    /// <summary>真正发生在锁存之后的位姿/速度写入次数。不变量：必须恒为 0
    /// （<c>_IntegrateForces</c> 一见接触就 lock 并 return，绝不写）。</summary>
    public int WritesAfterLatch { get; private set; }
    /// <summary>锁存后外部仍尝试写入命令的次数（被拒，不产生物理影响）。</summary>
    public int OwnedCommandAttempts { get; private set; }
    /// <summary>被拒绝的命令次数（代次过期 + 已锁存）。</summary>
    public int RejectedCommands { get; internal set; }

    /// <summary>
    /// 收到的 <c>BodyEntered</c> 信号数（诊断用）。锁存只由 <see cref="_IntegrateForces"/> 的接触驱动，
    /// 信号数量与锁存无关；这里计数只为让诊断日志每个壳只打印一次（翻滚/滑行时会有几十条）。
    /// </summary>
    public int BodyEnteredSignals { get; private set; }

    /// <summary>
    /// 物理接管期间（<see cref="PhysicsOwned"/>）检测到非地面接触的物理帧数。恢复逻辑用它判断
    /// "最近一段时间是否被别的车/建筑挡住"：只统计非地面接触，贴地滑行/贴地静止不会算作被挡。
    /// </summary>
    public int OwnedBlockedFrames { get; private set; }

    /// <summary>最近一次物理接管期间的非地面接触帧（-1 = 从未）。</summary>
    public int LastOwnedBlockedFrame { get; private set; } = -1;

    public float ShellMassKg { get; private set; }
    public Vector3 ShellHalfExtents { get; private set; }

    /// <summary>锁存那一帧的物理结果（供桥接层/测试读取）。</summary>
    public TrafficIncidentRequest? PendingIncident { get; private set; }

    private TrafficPoseSnapshot _targetPose;
    private bool _hasTarget;
    // 30 Hz 模拟目标在 60/120 Hz 物理步内的平滑子步：上一目标 → 本目标。
    private Vector3 _prevTargetPosition;
    private Quaternion _prevTargetRotation = Quaternion.Identity;
    private float _substepElapsed;
    private float _targetDuration = 1f / 60f;

    // ------------------------------------------------------------------ setup

    /// <summary>
    /// 配置物理壳。必须在加入场景树之前/之后均可调用（内部只做属性设置），
    /// 由 <see cref="TrafficPhysicsBridge.SpawnShell"/> 统一调用，外部不要直接 new。
    /// </summary>
    internal void Configure(TrafficPhysicsBridge owner, int shellId, int generation, string vehicleName,
                            float massKg, Vector3 shellSize, Vector3 shellCenter,
                            TrafficPoseSnapshot initialPose) {
        Owner = owner;
        ShellId = shellId;
        Generation = generation;
        VehicleName = vehicleName;
        ShellMassKg = massKg;
        ShellHalfExtents = shellSize * 0.5f;

        Name = $"TrafficShell_{shellId}";
        Mass = massKg;
        // 自定义惯量：优先级低于用户在壳内的显式设置；这里按均质盒的量级给 Z 轴（偏航）最小。
        Inertia = TrafficPhysicsBridge.BoxInertia(massKg, shellSize);
        CollisionLayer = WorldPhysicsLayers.Traffic;
        CollisionMask = WorldPhysicsLayers.Road | WorldPhysicsLayers.Terrain
                        | WorldPhysicsLayers.Traffic | WorldPhysicsLayers.Vehicle | WorldPhysicsLayers.StaticProp;
        Freeze = false;
        FreezeMode = FreezeModeEnum.Static;
        CanSleep = false;
        ContinuousCd = true;
        ContactMonitor = true;
        MaxContactsReported = TrafficPhysicsBridge.MaxContactsReported;
        CustomIntegrator = true;      // 车道运动学阶段
        GravityScale = 1f;            // custom integrator 开启时被屏蔽；锁存后生效
        LinearDamp = 0f;
        AngularDamp = 0f;
        LinearDampMode = DampMode.Replace;
        AngularDampMode = DampMode.Replace;
        CenterOfMassMode = CenterOfMassModeEnum.Custom;
        CenterOfMass = shellCenter;
        PhysicsMaterialOverride = new PhysicsMaterial { Friction = 0f, Bounce = 0f };

        var shape = new CollisionShape3D {
            Name = "ShellShape",
            Shape = new BoxShape3D { Size = shellSize },
            Position = shellCenter,
        };
        AddChild(shape);

        GlobalPosition = initialPose.Position;
        Quaternion rotation = initialPose.Rotation;
        GlobalBasis = new Basis(rotation);
        LinearVelocity = initialPose.LinearVelocity;
        AngularVelocity = initialPose.AngularVelocity;

        _targetPose = initialPose;
        _hasTarget = true;
        _prevTargetPosition = initialPose.Position;
        _prevTargetRotation = initialPose.Rotation;
        _substepElapsed = 0f;
        _targetDuration = initialPose.StepDuration > 1e-4f ? initialPose.StepDuration : 1f / 60f;
    }

    public override void _Ready() {
        // 注意：父节点先 AddChild 再 Configure（GlobalPosition 需要节点在树内），
        // 所以 _Ready 早于 Configure 执行，这里不要校验配置状态。
        SpawnFrame = (int)Engine.GetPhysicsFrames();
        BodyEntered += OnBodyEntered;
    }

    // ------------------------------------------------------------------ commands

    /// <summary>
    /// 外部（Director 的车道模拟）逐 tick 下发目标位姿。返回 false 表示命令被拒绝：
    /// generation 过期、壳已 <see cref="PhysicsOwned"/>、或壳不存在。同一 generation 内可反复调用。
    /// </summary>
    public bool ApplyPoseCommand(int generation, in TrafficPoseSnapshot pose) {
        if (PhysicsOwned) {
            RejectedCommands++;
            OwnedCommandAttempts++;
            return false;
        }
        if (generation != Generation) {
            RejectedCommands++;
            return false;
        }
        if (_hasTarget) {
            // New interval: start exactly at the previous target. Never rewind to the *older* substep t0
            // (that produced the visible 30 Hz/60 Hz saw-tooth), and never overwrite the first contact
            // impulse: this method only records a target, `_IntegrateForces` still latches before writing.
            _prevTargetPosition = _targetPose.Position;
            _prevTargetRotation = _targetPose.Rotation;
        } else {
            _prevTargetPosition = pose.Position;
            _prevTargetRotation = pose.Rotation;
        }
        _targetPose = pose;
        _hasTarget = true;
        _substepElapsed = 0f;
        _targetDuration = pose.StepDuration > 1e-4f ? pose.StepDuration : 1f / 60f;
        AppliedCommands++;
        return true;
    }

    // ------------------------------------------------------------------ callbacks

    private void OnBodyEntered(Node body) {
        // 仅用于诊断输出：锁存绝不能依赖这个信号（P0 §2 run3 的 15% 损失）。
        BodyEnteredSignals++;
        Owner?.LogShellSignal(ShellId, body);
    }

    public override void _PhysicsProcess(double delta) {
        // 本项目刻意不在 _PhysicsProcess 里写任何东西：目标速度/位姿只在 _IntegrateForces 写（P0 定论）。
        // 接触计数也只由 _IntegrateForces 维护（一个物理步一次）；此处若再累加会重复计数
        // （同一物理步 IF 与 PP 都会各跑一次）。
    }

    public override void _IntegrateForces(PhysicsDirectBodyState3D state) {
        int contacts = state.GetContactCount();
        Vector3 allImpulse = Vector3.Zero;
        int latchContacts = 0;
        int nonGroundContacts = 0;
        Vector3 latchImpulse = Vector3.Zero;
        for (int i = 0; i < contacts; i++) {
            Vector3 impulse = state.GetContactImpulse(i);
            allImpulse += impulse;
            if (IsGroundOnlyContact(state, i)) {
                continue;
            }
            nonGroundContacts++;
            if (PhysicsOwned) {
                // 接管期间只统计"被什么挡着"的帧（每物理帧最多记一次）；恢复逻辑读它判断能否起步。
                int frame = (int)Engine.GetPhysicsFrames();
                if (LastOwnedBlockedFrame != frame) {
                    OwnedBlockedFrames++;
                    LastOwnedBlockedFrame = frame;
                }
                continue;
            }
            latchContacts++;
            latchImpulse += impulse;
        }

        Vector3 entryPosition = state.Transform.Origin;
        Vector3 entryVelocity = state.LinearVelocity;

        if (contacts > 0) {
            ContactFrames++;
            if (FirstContactCount == 0) {
                FirstContactCount = contacts;
                FirstContactImpulse = allImpulse;
                DetectInitialOverlap((int)Engine.GetPhysicsFrames(), entryPosition, entryVelocity,
                    nonGroundContacts, allImpulse);
            }
        }

        if (PhysicsOwned) {
            return;
        }

        if (latchContacts > 0 || latchImpulse.LengthSquared() > 0f) {
            // 先读接触（排除"仅地面"接触）→ 立即锁存 → 本帧 return（绝不写位姿/速度）。
            EnterPhysicsOwned(latchContacts, latchImpulse, entryPosition, entryVelocity);
            return;
        }

        if (!_hasTarget) {
            return;
        }

        // 车道运动学：位姿 + 速度都由目标快照决定（P0 证明 IF 内写入作用于紧随其后的 Jolt 步）。
        // 30 Hz 目标在 60/120 Hz 物理步内按“上一目标 → 本目标”子步插值；角速度用 Director 计算好的
        // 最短四元数差/步长，绝不隔步回拉。首次接触已在上面 return（不写位姿/速度，保留首次冲量）。
        _substepElapsed += (float)state.Step;
        float duration = MathF.Max(_targetDuration, 1e-4f);
        float t = TrafficMathClamp01(_substepElapsed / duration);
        if (t >= 1f) {
            state.Transform = new Transform3D(new Basis(_targetPose.Rotation), _targetPose.Position);
        } else {
            Vector3 position = _prevTargetPosition.Lerp(_targetPose.Position, t);
            Quaternion rotation = _prevTargetRotation.Slerp(_targetPose.Rotation, t);
            state.Transform = new Transform3D(new Basis(rotation), position);
        }
        state.LinearVelocity = _targetPose.LinearVelocity;
        state.AngularVelocity = _targetPose.AngularVelocity;
        LastWrittenAngularVelocity = _targetPose.AngularVelocity;
    }

    /// <summary>
    /// Last angular velocity written into the body state by <c>_IntegrateForces</c> (world, rad/s).
    /// Jolt may zero the readable body angular velocity after a custom-integrator step, so tests and
    /// diagnostics use this recorded value to verify the 30 Hz→60 Hz substep contract.
    /// </summary>
    public Vector3 LastWrittenAngularVelocity { get; private set; }

    private static float TrafficMathClamp01(float value) => value < 0f ? 0f : (value > 1f ? 1f : value);

    /// <summary>
    /// 车道运动学阶段忽略"纯地面"接触：AI 车壳本来就贴着路面，若把地面接触当接管信号，
    /// 壳会在出生后第一个物理步就被误锁存成动力学体（P0 原型靠"悬空 0.2m"规避，生产不能靠这个）。
    /// 只有与 Traffic/Vehicle 层（或未知层）的接触才触发接管；锁存后不再过滤（地面碰撞恢复）。
    /// </summary>
    private static bool IsGroundOnlyContact(PhysicsDirectBodyState3D state, int index) {
        if (state.GetContactColliderObject(index) is not CollisionObject3D collision) {
            return false;
        }
        uint layer = collision.CollisionLayer;
        return (layer & TrafficPhysicsBridge.KinematicGroundContactLayers) != 0
               && (layer & ~TrafficPhysicsBridge.KinematicGroundContactLayers) == 0;
    }

    private void DetectInitialOverlap(int frame, Vector3 position, Vector3 velocity, int nonGroundContacts,
                                      Vector3 impulse) {
        if (SpawnFrame < 0 || frame > SpawnFrame + 2) {
            return;
        }

        // 出生即静止贴地是**正常停放**，不是穿透：车道运动学壳本来就落在 road/terrain 上，
        // 每个壳出生后第一步都会有地面接触（P0 原型靠悬空 0.2 m 掩盖了这一点，生产不能靠它）。
        // 只有"与非地面层（Vehicle/Traffic/未知）接触"或"地面接触冲量已超过停放级别"才算初始重叠。
        const float GroundRestingImpulseToleranceNsv = 75f;
        if (nonGroundContacts == 0 && impulse.Length() < GroundRestingImpulseToleranceNsv) {
            return;
        }

        InitialOverlapDetected = true;
        InitialOverlapDiagnostic =
            $"INITIAL_OVERLAP @f={frame} (spawn f={SpawnFrame}): contacts={FirstContactCount} " +
            $"nonGroundContacts={nonGroundContacts} impulse={impulse.Length():F1} N*s " +
            $"pos=({position.X:F2},{position.Y:F2},{position.Z:F2}) " +
            $"vel=({velocity.X:F2},{velocity.Y:F2},{velocity.Z:F2}) -- spawned intersecting another collider; " +
            "Jolt resolves it with penetration correction. Fix the spawn/route layering, do not ignore.";
        GD.PrintErr($"[TrafficPhysics] shell#{ShellId} {VehicleName} {InitialOverlapDiagnostic}");
    }

    /// <summary>锁存：同一 body/shape/mass/惯量，只切换积分模式并恢复重力（设计稿要求的安全点切换）。</summary>
    private void EnterPhysicsOwned(int contacts, Vector3 impulse, Vector3 position, Vector3 velocity) {
        PhysicsOwned = true;
        LatchFrame = (int)Engine.GetPhysicsFrames();
        LatchReason = $"if_contact(contacts={contacts}, impulse={impulse.Length():F1})";
        LatchPosition = position;
        LatchLinearVelocity = velocity;
        CustomIntegrator = false;
        GravityScale = 1f;
        // 锁存后同一 body/shape/mass 只换接触材质：运动学阶段的 friction=0 是必须的（位姿/速度每步
        // 由外部写入，地面摩擦只会与写入互斗），但动力学阶段如果仍是 0，Jolt 合成摩擦 sqrt(0×1)=0、
        // 阻尼也是 0，被撞飞的 AI 车会在地面上无限滑行（投诉：撞完在地面自由滑动）。换成生产摩擦，
        // 让事故车像被撞歪的车体一样滑几米后被路面刹住/停稳。
        PhysicsMaterialOverride = new PhysicsMaterial {
            Friction = TrafficPhysicsBridge.OwnedContactFriction,
            Bounce = 0f,
        };
        // 事故车停稳后允许 Jolt 休眠：避免残骸永久唤醒（残骸会保留到事故回收距离）持续耗物理步。
        CanSleep = true;

        PendingIncident = new TrafficIncidentRequest(
            ShellId, Generation, VehicleName, LatchFrame, contacts,
            impulse, position, velocity, AngularVelocity);

        GD.Print($"[TrafficPhysics] shell#{ShellId} {VehicleName} latch @f={LatchFrame} " +
                 $"contacts={contacts} impulse={impulse.Length():F1} N*s mass={Mass:F0} " +
                 $"vel=({velocity.X:F2},{velocity.Y:F2},{velocity.Z:F2}) -> physics takeover " +
                 "(custom_integrator=false, gravity=1, same body/shape)");

        Owner?.OnShellLatched(this);
    }

    /// <summary>
    /// 恢复：把壳从"事故刚体"切回"车道运动学"（与 <see cref="EnterPhysicsOwned"/> 反向的安全点切换）。
    /// 同一 body/shape/mass 只切积分模式/材质：<c>CustomIntegrator=true</c> 屏蔽重力、friction 归零、
    /// <c>CanSleep=false</c>，随后由 Director 逐 tick 重新下发车道位姿。物理位姿在切回后的第一帧
    /// 才被车道目标覆盖；调用方必须先确认车已停稳、且当前位姿不与其它碰撞体穿插。
    /// </summary>
    public void ExitPhysicsOwned() {
        if (!PhysicsOwned) {
            return;
        }
        PhysicsOwned = false;
        PendingIncident = null;
        _hasTarget = false;
        CustomIntegrator = true;
        GravityScale = 1f;
        PhysicsMaterialOverride = new PhysicsMaterial { Friction = 0f, Bounce = 0f };
        CanSleep = false;
        Sleeping = false;
        LinearVelocity = Vector3.Zero;
        AngularVelocity = Vector3.Zero;
        PhysOwnedExits++;
        GD.Print($"[TrafficPhysics] shell#{ShellId} {VehicleName} exit physics takeover @f=" +
                 $"{Engine.GetPhysicsFrames()} (custom_integrator=true, friction=0, kinematic lane control)");
    }

    /// <summary>切回车道运动学的次数（诊断/测试）。</summary>
    public int PhysOwnedExits { get; private set; }

    /// <summary>
    /// 恢复失败/中止：把"已退出物理接管、正在被运动学机动驱动"的壳切回<b>重力接管</b>。
    ///
    /// <para>为什么需要它：恢复机动前必须 <see cref="ExitPhysicsOwned"/>（否则位姿命令被拒），
    /// 但机动被挡/中止后如果只清状态而不切回，壳会停在 <c>CustomIntegrator=true</c> 的零重力车道控制
    /// 态、速度还是最后一条 2 m/s 机动指令——形成"零重力 2 m/s 雕像"永久死锁，既不会掉也不会停。</para>
    ///
    /// <para>切回后 <c>PhysicsOwned=true</c>、<c>CustomIntegrator=false</c>、重力 1、可休眠、恢复事故车
    /// 摩擦，并把线/角速度清零；壳从当前位置开始正常下落/停稳，下一次恢复会重新走
    /// <see cref="ExitPhysicsOwned"/> 或最终 45 s 兜底回收。</para>
    /// </summary>
    public void ReenterPhysicsOwnedFromRecovery() {
        PhysicsOwned = true;
        PendingIncident = null;
        _hasTarget = false;
        CustomIntegrator = false;
        GravityScale = 1f;
        PhysicsMaterialOverride = new PhysicsMaterial {
            Friction = TrafficPhysicsBridge.OwnedContactFriction,
            Bounce = 0f,
        };
        CanSleep = true;
        Sleeping = false;
        LinearVelocity = Vector3.Zero;
        AngularVelocity = Vector3.Zero;
        PhysOwnedReentries++;
        GD.Print($"[TrafficPhysics] shell#{ShellId} {VehicleName} re-enter physics takeover @f=" +
                 $"{Engine.GetPhysicsFrames()} after recovery abort (custom_integrator=false, gravity=1, " +
                 "velocities zeroed)");
    }

    /// <summary>从恢复机动切回物理接管的次数（诊断/测试）。</summary>
    public int PhysOwnedReentries { get; private set; }

    /// <summary>桥接层因代次过期拒绝一条命令（诊断计数）。</summary>
    internal void NotifyRejected() {
        RejectedCommands++;
    }

    /// <summary>桥接层因壳已物理接管拒绝一条命令：不产生任何物理影响，只计数。</summary>
    internal void NotifyRejectedOwned() {
        RejectedCommands++;
        OwnedCommandAttempts++;
    }
}
