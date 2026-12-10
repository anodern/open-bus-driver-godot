using System;
using System.Collections.Generic;
using System.Diagnostics;
using BusDriver.Core;
using BusDriver.Core.fs;
using BusDriver.Core.traffic.graph;
using BusDriver.Core.traffic.recovery;
using BusDriver.Core.traffic.simulation;
using BusDriver.Vehicle;
using BusDriver.World;
using Godot;
using Vec3 = BusDriver.Core.Vec3;

namespace BusDriver.Traffic;

/// <summary>
/// P4 生产级 AI 交通导演：把 P2 的车道模拟（<see cref="TrafficWorld"/>）、P4 资产库
/// （<see cref="TrafficAssetLibrary"/>）、P4 渲染池（<see cref="TrafficRenderPool"/>）和
/// P4 物理壳桥接（<see cref="TrafficPhysicsBridge"/>，task-7 实现）串成一个可挂在场景里的节点。
///
/// <para><b>职责</b></para>
/// <list type="number">
/// <item><b>生成</b>：围绕玩家/相机在 <see cref="SpawnMinDistance"/>..<see cref="SpawnMaxDistance"/>
/// 的环带里按车道取值；<see cref="SpawnRequest.AllowVisible"/>=false 让核再挡一层（视距内不许生成）；
/// 世界区块未就绪（<see cref="WorldChunkManager.IsCollisionReady(Aabb)"/>）时跳过该候选。</item>
/// <item><b>驱动</b>：固定 <see cref="TickRate"/> Hz（默认 30）跑 <see cref="TrafficWorld.Tick"/>；
/// 车距/路口/安全都由 P2 核负责，本类只提供玩家位置、障碍（玩家车身）和生成/回收请求。</item>
/// <item><b>回收</b>：超出 <see cref="DespawnDistance"/>、卡死超时、区块卸载（
/// <see cref="WorldChunkManager.ChunkBeforeUnload"/>）、或核自己判定到达 sink 时回收；
/// 回收 = 释放渲染节点 + 释放物理壳 + 归还租约。</item>
/// <item><b>物理接管</b>：只有 <see cref="ShellEnterRadius"/>（默认 60 m）内的车才创建碰撞壳
/// （设计稿 §7.3 交互域）；<see cref="TrafficPhysicsBridge.ShellLatched"/> 一触发就把该车从
/// 车道模拟迁到 Jolt 动力学（核里标记 Incident），此后本类<b>不再</b>下发任何位姿命令。</item>
/// </list>
///
/// <para><b>线程</b>：全部主线程（场景树/物理步）。核的并行只在 <see cref="TrafficWorld.Tick"/> 内部。</para>
///
/// <para><b>开关</b>：默认 <see cref="Enabled"/> 由环境变量 <c>BUSDRIVER_TRAFFIC=1</c> 决定（MapDriveTest
/// 集成用）；数量上限 <c>BUSDRIVER_TRAFFIC_MAX</c>。测试场景直接程序化构造，不受环境变量影响。</para>
/// </summary>
public partial class TrafficDirector : Node3D {
    // ------------------------------------------------------------------ exports

    [Export] public bool Enabled = true;
    /// <summary>
    /// 是否生成/模拟 AI 车辆。false 时仍初始化车道图、红绿灯控制器、灯杆渲染与评分接口，
    /// 只是不生成车、不推进车流模拟（<c>BUSDRIVER_TRAFFIC=0</c> 的“只留红绿灯”模式）。
    /// </summary>
    [Export] public bool SpawnVehicles = true;

    [Export] public string MapPath = "/map/bus1.mbd";

    /// <summary>测试/基准用：不烘焙真实地图，改用 <see cref="SyntheticSegments"/> 段直链合成图。</summary>
    [Export] public bool UseSyntheticGraph = false;
    [Export] public int SyntheticSegments = 40;
    [Export] public float SyntheticSegmentLength = 100f;
    [Export] public float SyntheticSpeedLimit = 20f;
    /// <summary>
    /// 合成图拓扑：<c>chain</c>（默认直线链，见 <see cref="SyntheticGraphs.Chain"/>）或
    /// <c>junction</c>（四进口十字路口，junction id 为 <see cref="SyntheticJunctionId"/>；用于
    /// 无头路口/信号灯场景自检）。
    /// </summary>
    [Export] public string SyntheticLayout = "chain";
    /// <summary><c>SyntheticLayout=junction</c> 时使用的物理路口 id（与信号端口 id 相同）。</summary>
    [Export] public int SyntheticJunctionId = 900;

    [Export] public int MaxVehicles = 120;
    [Export] public float TickRate = 30f;
    [Export] public int SpawnsPerTick = 4;
    /// <summary>生成带内沿：必须 &gt; core 的 ViewDistance(150) 才能避开 "视野内不许生成(-4)"。policy=170。</summary>
    [Export] public float SpawnMinDistance = 170f;
    /// <summary>生成带外沿：与渲染"近/中"档边界对齐。policy=220。</summary>
    [Export] public float SpawnMaxDistance = 220f;
    /// <summary>回收距离：生成带外沿 + 80 m 回差。policy=300。</summary>
    [Export] public float DespawnDistance = 300f;
    /// <summary>玩家离开车道图覆盖范围时，生成带放宽到的半径（米）。见 <see cref="UpdatePlayerRoadAnchor"/>。</summary>
    [Export] public float OffGraphSpawnBandRadius = 1200f;
    /// <summary>核的"视距内不许生成"距离；比 <see cref="SpawnMinDistance"/> 小才有意义。</summary>
    [Export] public float PlayerVisibilityDistance = 150f;
    /// <summary>密度控制：每个 200 m 网格最多这么多辆（sim-core director-policy 推荐 200 m / 8 辆）。</summary>
    [Export] public float CellSizeMeters = 200f;
    [Export] public int CellLimit = 8;

    /// <summary>交互域：进入该半径的车创建碰撞壳。</summary>
    [Export] public float ShellEnterRadius = 60f;
    /// <summary>离开该半径且未锁存的车释放碰撞壳。</summary>
    [Export] public float ShellExitRadius = 90f;
    /// <summary>事故车离玩家超过该距离才回收（事故车不参与车道回收）。policy=650。</summary>
    [Export] public float IncidentDespawnDistance = 650f;

    [Export] public float StuckDespawnSeconds = 20f;
    [Export] public int Seed = 20251024;

    // ---------------------------------------------------------------- 事故车恢复（B 方案）

    /// <summary>
    /// 事故车恢复总开关：被撞锁存后若停稳、没被挡且仍直立，就把车（运动学壳）自主开/倒回最近车道，
    /// 再发 rejoin 交还给车道模拟（<c>BUSDRIVER_TRAFFIC_RECOVER=0</c> 可关闭）。
    /// </summary>
    [Export] public bool RecoveryEnabled = true;
    /// <summary>锁存后至少等这么久（秒）才开始尝试恢复（给残骸滑行/翻滚留出时间）。</summary>
    [Export] public float RecoverDelaySeconds = 4f;
    /// <summary>恢复判定前要求"最近这段时间没有非地面接触"（被别的车/建筑挡住时不起步）。</summary>
    [Export] public float RecoverClearSeconds = 1f;
    /// <summary>开始恢复的速度上限：壳线速度 &lt; 该值、角速度 &lt; <see cref="RecoverMaxAngularSpeed"/> 才起步。</summary>
    [Export] public float RecoverMaxSpeedMs = 0.5f;
    [Export] public float RecoverMaxAngularSpeed = 1.0f;
    /// <summary>回车道机动的巡航速度（米/秒）。</summary>
    [Export] public float RecoverManeuverSpeedMs = 2f;
    /// <summary>rejoin 后视觉从残骸位姿过渡到车道位姿的时长（秒）。</summary>
    [Export] public float RecoverBlendSeconds = 0.25f;
    /// <summary>每辆事故车最多尝试恢复的次数；超过后交给 <see cref="RecoverGiveUpDespawnSeconds"/> 兜底回收。</summary>
    [Export] public int RecoverMaxAttempts = 3;
    /// <summary>残骸离自己车道中心线的横向偏差超过该值就放弃恢复（被撞下路基/撞进建筑，交给最终回收）。</summary>
    [Export] public float RecoverMaxLateralMeters = 12f;
    /// <summary>恢复多次失败后，事故车在场上保留这么久（秒）就回收，避免永久堵住车道。</summary>
    [Export] public float RecoverGiveUpDespawnSeconds = 45f;

    [Export] public bool CreatePhysicsShells = true;
    /// <summary>把玩家车身作为障碍喂给核（AI 会为玩家刹车/停车）。</summary>
    [Export] public bool SpawnPlayerObstacle = true;
    [Export] public Vector3 PlayerHalfExtents = new(1.3f, 1.6f, 6f);

    [Export] public NodePath PlayerNodePath = new("");
    [Export] public NodePath ChunkManagerPath = new("");

    /// <summary>
    /// 红绿灯总开关：真实图上有 prefab 灯记录时自动生成信号计划并驱动模拟 + 场景灯杆。
    /// 关掉即回到"无信号路口按冲突让行"的行为（旧基线）。
    /// </summary>
    [Export] public bool EnableTrafficSignals = true;
    /// <summary>每相位组绿灯时长（秒）。原版取证默认 20 s（见 TrafficSignalController 注释）。</summary>
    [Export] public float SignalGreenSeconds = TrafficSignalController.DefaultGreenSeconds;
    /// <summary>每相位组黄灯时长（秒）。原版取证默认 2 s。</summary>
    [Export] public float SignalYellowSeconds = TrafficSignalController.DefaultYellowSeconds;
    /// <summary>相位组之间的全红清空时长（秒）。项目默认 1 s（原版常量未取证）。</summary>
    [Export] public float SignalAllRedSeconds = TrafficSignalController.DefaultAllRedSeconds;

    // ------------------------------------------------------------------ public state

    public TrafficWorld? World => _world;
    public TrafficPhysicsBridge? PhysicsBridge => _bridge;
    public TrafficRenderPool? RenderPool => _renderPool;
    public TrafficLaneGraph? LaneGraph => _laneGraph;
    /// <summary>信号周期控制器（真实图有 prefab 灯记录时非空；见 <see cref="EnableTrafficSignals"/>）。</summary>
    public TrafficSignalController? SignalController => _signalController;
    /// <summary>路口红绿灯渲染器（与控制器同时创建）。</summary>
    public TrafficSignalRenderer? SignalRenderer => _signalRenderer;
    /// <summary>信号计划数（每个带灯记录的 prefab placement 一个）。</summary>
    public int SignalPlanCount => _signalController?.PlanCount ?? 0;
    /// <summary>模拟时间（秒），信号相位与渲染共用。</summary>
    public float SimTime => _simTime;

    public int GraphLaneCount => _laneGraph?.LaneCount ?? _world?.Lanes.LaneCount ?? 0;
    public int GraphSampleCount => _laneGraph?.Samples.Length ?? 0;
    public float GraphBuildMs { get; private set; }
    public float WorldBuildMs { get; private set; }

    /// <summary>本次 tick 提交给核心的障碍数（玩家 + 挂车 + 测试障碍 + 事故残骸壳）。</summary>
    public int LastObstacleCount { get; private set; }
    /// <summary>本次 tick 由有效事故壳生成、已提交给核心的残骸障碍数（诊断/场景自检用）。</summary>
    public int IncidentObstacleCount { get; private set; }

    /// <summary>
    /// 场景自检用：没有 prefab 信号计划的合成图没有 <see cref="TrafficSignalController"/>，测试场景可
    /// 显式给一个路口持续喂绿灯/红灯。<see cref="SignalOverrideEnabled"/> 为 false 时不生效。
    /// </summary>
    public bool SignalOverrideEnabled { get; set; }
    /// <summary>被覆盖的信号端口/路口 id（合成图默认 <see cref="SyntheticJunctionId"/>）。</summary>
    public int SignalOverrideJunctionId { get; set; } = -1;
    /// <summary>覆盖的灯色。</summary>
    public JunctionSignalState SignalOverrideState { get; set; }

    public int VehicleCount => _world?.VehicleCount ?? 0;
    public int ActiveVehicleCount => _world?.ActiveVehicleCount ?? 0;
    public int SpawnedTotal { get; private set; }
    public int RetiredTotal { get; private set; }
    public int TakeoverTotal { get; private set; }
    public int ShellSpawnTotal { get; private set; }
    public int ShellDespawnTotal { get; private set; }
    /// <summary>出生位姿解算成功次数（<c>TrafficPhysicsBridge.TryResolveSpawnPose</c> 返回 true）。</summary>
    public int ShellResolveCount { get; private set; }
    /// <summary>出生位姿解算失败次数（拿不到地面法线/没有 Road|Terrain 命中，退回核心位姿）。</summary>
    public int ShellResolveFailures { get; private set; }
    /// <summary>出生位姿被碰撞体（建筑/车/已有交通壳）判定为穿透而拒绝建壳的次数。</summary>
    public int ShellUnclearRejects { get; private set; }
    public int CommandsAccepted { get; private set; }
    /// <summary>锁存后仍尝试下发位姿的次数；契约要求恒为 0。</summary>
    public int CommandsAfterLatch { get; private set; }
    public int SpawnRejectsNoSpace { get; private set; }
    public int SpawnRejectsVisible { get; private set; }
    public int SpawnRejectsChunk { get; private set; }
    /// <summary>本 tick 24 次环带采样都找不到合法车道/落在生成带外的次数（诊断生成卡住用）。</summary>
    public int SpawnPickFails { get; private set; }
    public int SpawnPickNoLane { get; private set; }
    public int SpawnPickLaneRejected { get; private set; }
    public int SpawnPickBandFails { get; private set; }
    public int DespawnRequests { get; private set; }
    /// <summary>事故车区块保留租约：已获取/已释放次数（用于验证租约不泄漏）。</summary>
    public int IncidentLeasesAcquired { get; private set; }
    public int IncidentLeasesReleased { get; private set; }
    /// <summary>当前仍持有租约的事故车数量。</summary>
    public int ActiveIncidentLeaseCount {
        get {
            int count = 0;
            foreach (KeyValuePair<int, CarState> pair in _cars) {
                if (pair.Value.Lease is not null) {
                    count++;
                }
            }
            return count;
        }
    }
    public int ChunkUnloadRecycles { get; private set; }
    public int StuckRecycles { get; private set; }

    // --- 事故恢复（B 方案）统计 ---
    /// <summary>成功规划出"回车道"机动的次数。</summary>
    public int RecoveryPlannedTotal { get; private set; }

    /// <summary>已下发机动的轨迹段总数（&gt;0 表示真的规划了"开/倒回车道"的路径，而不是原地 rejoin）。</summary>
    public int RecoveryManeuverSegments { get; private set; }
    /// <summary>规划失败（离车道太远/投不到本车道/次数用尽/位置被挡）的次数。</summary>
    public int RecoveryPlanFailures { get; private set; }
    /// <summary>机动被挡超过阈值的放弃次数。</summary>
    public int RecoveryBlockedAborts { get; private set; }
    /// <summary>完成机动并成功 rejoin 交还模拟的次数。</summary>
    public int RecoveryCompletedTotal { get; private set; }
    /// <summary>恢复失败多次后兜底回收的事故车数量。</summary>
    public int RecoveryGiveUpRecycles { get; private set; }
    /// <summary>当前正在执行恢复机动的车数。</summary>
    public int ActiveRecoveryCount {
        get {
            int count = 0;
            foreach (KeyValuePair<int, CarState> pair in _cars) {
                if (pair.Value.Recovery is not null) {
                    count++;
                }
            }
            return count;
        }
    }
    /// <summary>该 lane 上已有本 Director 生成的车，跳过（避免同一车道重复撒点）。</summary>
    public int SpawnRejectsLaneOccupied { get; private set; }
    /// <summary>出生点与已有车的 OBB 间距不足（纵向 &lt;6.5 m 且横向 &lt;2.4 m 才算冲突）。</summary>
    public int SpawnRejectsSpacing { get; private set; }
    /// <summary>被 200 m 网格密度上限（<see cref="CellLimit"/>）拒绝的生成次数。</summary>
    public int SpawnRejectsCellLimit { get; private set; }
    /// <summary>物理壳命令位姿与其它壳重叠而被跳过下发的次数（避免运动学壳互撞误锁存）。</summary>
    public int OverlapCommandSkips { get; private set; }
    /// <summary>玩家当前不在任何车道 60 m 内（离开路网）的 tick 数；此时按最后一次在路网的位置维持车流。</summary>
    public int PlayerOffGraphTicks { get; private set; }
    /// <summary>生成车道表大小与参与连通的弱连通分量数（真实图诊断用）。</summary>
    public int SpawnLaneComponentSize { get; private set; }
    public int SpawnLaneComponentCount { get; private set; }
    /// <summary>当前存活车占用的 lane 数（每 lane 最多 1 辆生成车，被后车自然驶入的除外）。</summary>
    public int LaneOccupantCount => LaneOccupants.Count;

    public int TickCount { get; private set; }
    public float LastTickMs { get; private set; }
    /// <summary>关掉后不再生成新车（回收测试/清场用；已存在的车继续跑）。</summary>
    public bool SpawnEnabled { get; set; } = true;
    public bool Initialized => _world is not null;

    /// <summary>玩家/相机参考点（世界坐标）。</summary>
    public Vector3 PlayerPosition => _playerNode is not null && IsInstanceValid(_playerNode)
        ? _playerNode.GlobalPosition
        : _camera is not null && IsInstanceValid(_camera) ? _camera.GlobalPosition : Vector3.Zero;

    // ------------------------------------------------------------------ internals

    private sealed class CarState {
        public TrafficId Id;
        public TrafficModelInfo Asset = null!;
        public int Lane = -1;
        public int ShellGeneration;
        public bool HasShell;
        public bool Incident;
        public float StuckSeconds;
        public float LastSpeed;
        public bool Released;
        /// <summary>事故车持有的区块保留租约（防止物理壳下方的区块被流式卸载，导致车辆掉进虚空）。</summary>
        public WorldChunkManager.PhysicsRegionLease? Lease;
        /// <summary>租约获取时的事故车位置；位移超过 <see cref="IncidentLeaseRefreshMeters"/> 时刷新租约。</summary>
        public Vector3 LeaseCenter;

        // --- 事故恢复状态机（B 方案：运动学回车道 → rejoin 交还模拟） ---
        /// <summary>锁存后经过的秒数（恢复延时/兜底回收用）。</summary>
        public float IncidentSeconds;
        /// <summary>锁存时所在车道（用冻结的 pose.LaneId 投影，避免投到对向/邻车道）。</summary>
        public int IncidentLane = -1;
        /// <summary>已尝试恢复的次数。</summary>
        public int RecoverAttempts;
        /// <summary>当前正在执行的机动轨迹（null = 还没规划/等待条件）。</summary>
        public RecoveryTrajectory? Recovery;
        /// <summary>已沿轨迹执行的里程（米）。</summary>
        public float RecoveryDistance;
        /// <summary>当前机动速度（米/秒，含起步/收尾限速）。</summary>
        public float RecoverySpeed;
        /// <summary>当前机动被挡累计秒数（超过 0.5 s 放弃本次尝试）。</summary>
        public float RecoveryBlockedSeconds;
        /// <summary>rejoin 已提交、等核在下一 tick 把实体改回 Active（期间保持 Incident 语义，避免视觉回跳）。</summary>
        public bool RejoinPending;
        /// <summary>rejoin 提交后等待核接受的 tick 数；超时说明请求被拒（NaN/路口内/重叠），必须重试。</summary>
        public int RejoinPendingTicks;
        /// <summary>恢复完成后的视觉混合剩余时间（秒）。</summary>
        public float RecoveryBlendRemaining;
        /// <summary>rejoin 交还后的车道 / 纵向位置（供断言/诊断）。</summary>
        public int RecoveryLane = -1;
        public float RecoveryS;

        // --- 30 Hz target → 60/120 Hz shell substep interpolation (shortest quaternion angular velocity) ---
        /// <summary>Last target rotation actually sent to the shell (false = never sent).</summary>
        public bool HasPrevTargetRotation;
        public Quaternion PrevTargetRotation = Quaternion.Identity;
    }

    private readonly Dictionary<int, CarState> _cars = new();
    private readonly List<int> _carScratch = new();
    /// <summary>lane → 生成该 lane 上车辆的 serial id（每 lane 只生成 1 辆）。</summary>
    private readonly Dictionary<int, int> LaneOccupants = new();
    /// <summary>最小纵向/横向间距余量（米）：动态车长/车宽之外再留的净空。</summary>
    private const float SpawnLongitudinalPadding = 0.35f;
    private const float SpawnLateralPadding = 0.15f;
    /// <summary>
    /// Extra longitudinal clearance used by the spawn picker so the core's <c>DefaultMinGap</c> (2 m) is
    /// already satisfied at candidate time. Without it a long bus could pass the OBB check with a 0.35 m
    /// gap and then be rejected by <see cref="TrafficWorld.Spawn"/> (counted as noSpace).
    /// </summary>
    private const float SpawnCoreGapPadding = 3.0f;
    /// <summary>事故车位移超过该距离就刷新区块保留租约（米）。</summary>
    private const float IncidentLeaseRefreshMeters = 32f;
    /// <summary>本 tick 所有活跃事故车的位置（建壳交互域 = 玩家 + 事故车并集）。</summary>
    private readonly List<Vector3> _incidentPositions = new();
    private int _spawnLaneRoot = -1;
    /// <summary>最后一次"玩家在路网上"的位置；玩家离开路网时用它维持车流（不把车全回收）。</summary>
    private Vector3 _lastRoadPlayerPosition;
    private bool _hasRoadAnchor;
    private bool _playerOnRoadThisTick;
    /// <summary>本 tick 的生成带半径（玩家在路网上 = 配置值；离开路网时放宽到 <see cref="OffGraphSpawnBandRadius"/>）。</summary>
    private float _bandMin = 120f;
    private float _bandMax = 280f;

    private TrafficWorld? _world;
    private TrafficLaneGraph? _laneGraph;
    private float _junctionConflictClearance = 2f;
    private TrafficPhysicsBridge? _bridge;
    private TrafficRenderPool? _renderPool;
    private TrafficSignalController? _signalController;
    private TrafficSignalRenderer? _signalRenderer;
    private float _simTime;
    private List<TrafficModelInfo> _assets = [];
    private TrafficModelInfo[] _assetByName = [];
    private int[] _assetWeightCumulative = [];
    private int _assetWeightTotal;

    private Node3D? _playerNode;
    private Camera3D? _camera;
    private Node3D? _playerBody;
    private WorldChunkManager? _chunks;

    private int[] _spawnLanes = [];
    private Random _random = new(20251024);

    private TrafficTickInput _input;
    private ObstacleSnapshot[] _obstacles = new ObstacleSnapshot[8];
    private readonly JunctionSignal[] _signalOverrideSignals = new JunctionSignal[1];
    private bool _hasTestObstacle;
    private ObstacleSnapshot _testObstacle;
    private readonly List<int> _incidentObstacleIds = new();
    private readonly IncidentRequest[] _incidents = new IncidentRequest[64];
    private readonly TrafficId[] _despawns = new TrafficId[64];
    private readonly RejoinRequest[] _rejoins = new RejoinRequest[16];
    private readonly List<TrafficId> _despawnQueue = new();
    private int _rejoinCount;
    /// <summary>本 tick 已尝试规划恢复机动的车数（限 1 辆/帧，避免连环事故同帧主线程尖峰）。</summary>
    private int _recoveryPlansThisTick;
    private readonly List<IncidentRequest> _pendingIncidents = new();

    private float _accumulator;
    private int _tickCounter;
    private bool _shutdown;
    private bool _envChecked;
    private bool _loggedDisabled;

    private readonly float[] _tickMsRing = new float[512];
    private int _tickMsCount;
    private int _tickMsNext;

    public TrafficDirector() {
        _input = TrafficTickInput.Create();
        _input.Obstacles = _obstacles;
        _input.Incidents = _incidents;
        _input.Despawns = _despawns;
        _input.Rejoins = _rejoins;
    }

    // ------------------------------------------------------------------ lifecycle

    public override void _Ready() {
        if (PlayerNodePath is { IsEmpty: false }) {
            _playerBody = GetNodeOrNull<Node3D>(PlayerNodePath);
            _playerNode = _playerBody;
        }
        if (ChunkManagerPath is { IsEmpty: false }) {
            _chunks = GetNodeOrNull<WorldChunkManager>(ChunkManagerPath);
        }
        if (_chunks is null) {
            _chunks = FindAncestorChunkManager();
        }
        if (!ApplyEnvironmentGates()) {
            SetProcess(false);
            return;
        }
        Initialize();
    }

    public override void _ExitTree() {
        // Scene reloads / mission switches used to leave the shell container, render nodes and chunk
        // subscriptions alive until process exit. Shutdown is idempotent.
        Shutdown();
    }

    /// <summary>
    /// Teleport / map switch hook: drop every retention lease (old ones become no-ops) so the streaming
    /// manager can unload the abandoned area, then re-lease the ground under still-live wrecks.
    /// </summary>
    public void NotifyTeleport() {
        if (_chunks is not null && IsInstanceValid(_chunks)) {
            _chunks.ResetTrafficStreaming();
        }
        foreach (KeyValuePair<int, CarState> pair in _cars) {
            CarState car = pair.Value;
            if (car.Lease is not null) {
                car.Lease = null;   // MarkStale already made Dispose a no-op
            }
        }
        if (_bridge is null) {
            return;
        }
        foreach (KeyValuePair<int, CarState> pair in _cars) {
            CarState car = pair.Value;
            if (car.Released || !car.Incident || !car.HasShell) {
                continue;
            }
            if (_bridge.TryGetState(car.Id.Id, out TrafficShellState state)) {
                AcquireIncidentLease(car, state.Position);
            }
        }
    }

    private bool ApplyEnvironmentGates() {
        if (_envChecked) {
            return Enabled;
        }
        _envChecked = true;
        string flag = OS.GetEnvironment("BUSDRIVER_TRAFFIC");
        if (!string.IsNullOrEmpty(flag)) {
            bool on = flag.Trim() == "1" || flag.Trim().Equals("true", StringComparison.OrdinalIgnoreCase);
            if (on) {
                Enabled = true;
                SpawnVehicles = true;
            } else {
                // Signals/renderer/rule tracking must survive BUSDRIVER_TRAFFIC=0: only the AI vehicles
                // (spawn + simulation) are switched off.
                Enabled = true;
                SpawnVehicles = false;
            }
        }
        string max = OS.GetEnvironment("BUSDRIVER_TRAFFIC_MAX");
        if (!string.IsNullOrEmpty(max) && int.TryParse(max, out int parsed) && parsed > 0) {
            MaxVehicles = parsed;
        }
        string recover = OS.GetEnvironment("BUSDRIVER_TRAFFIC_RECOVER");
        if (!string.IsNullOrEmpty(recover)) {
            RecoveryEnabled = recover.Trim() != "0" &&
                              !recover.Trim().Equals("false", StringComparison.OrdinalIgnoreCase);
        }
        if (!Enabled && !_loggedDisabled) {
            _loggedDisabled = true;
            GD.Print("TrafficDirector: disabled (Enabled=false); scene keeps its original behaviour");
        }
        return Enabled;
    }

    private WorldChunkManager? FindAncestorChunkManager() {
        Node? node = GetParent();
        while (node is not null) {
            if (node is WorldChunkManager manager) {
                return manager;
            }
            if (node.GetNodeOrNull<WorldChunkManager>("WorldChunkManager") is { } child) {
                return child;
            }
            node = node.GetParent();
        }
        return GetTree()?.Root?.FindChild("WorldChunkManager", true, false) as WorldChunkManager;
    }

    /// <summary>烘焙车道图 + 资产库 + 模拟核 + 渲染池 + 物理桥。可重复调用（幂等）。</summary>
    public bool Initialize() {
        if (_world is not null) {
            return true;
        }
        try {
            var buildWatch = Stopwatch.StartNew();
            ITrafficGraphSource source;
            if (UseSyntheticGraph) {
                source = string.Equals(SyntheticLayout, "junction", StringComparison.OrdinalIgnoreCase)
                    ? SyntheticGraphs.CrossJunction(120f, 14f, 200f, Math.Max(2f, SyntheticSpeedLimit),
                        SyntheticJunctionId)
                    : SyntheticGraphs.Chain(Math.Max(2, SyntheticSegments),
                        Math.Max(20f, SyntheticSegmentLength), Math.Max(2f, SyntheticSpeedLimit));
                _laneGraph = null;
            } else {
                GamePaths.MountGameData();
                if (!GamePaths.ValidateBase(out string baseMessage)) {
                    GD.PushError("TrafficDirector: base not mounted: " + baseMessage);
                    return false;
                }
                MbdFile mbd;
                if (_chunks is not null &&
                    string.Equals(_chunks.MapPath, MapPath, StringComparison.OrdinalIgnoreCase)) {
                    // Reuse the chunk manager's parsed map instead of reading/parsing the whole MBD twice.
                    _chunks.LoadMapMetadata();
                    mbd = _chunks.LoadedMbd ?? new MbdFile(MapPath);
                } else {
                    mbd = new MbdFile(MapPath);
                }
                RoadDefLoader.EnsureLoaded();
                Cache.PreLoadPrefabDef();
                TrafficGraphBuildResult result = TrafficGraphBuilder.Build(mbd);
                _laneGraph = result.Graph;
                source = new TrafficLaneGraphSource(_laneGraph);
            }
            GraphBuildMs = (float)buildWatch.Elapsed.TotalMilliseconds;

            // 资产库要先加载：路口冲突净距按车队最宽车体推导（见 ResolveJunctionConflictClearance）。
            _assets = TrafficAssetLibrary.LoadAll();
            if (_assets.Count == 0) {
                GD.PushError("TrafficDirector: no AI traffic assets (base/vehicle/ai/*/!desc.sii)");
                return false;
            }
            _assetByName = new TrafficModelInfo[_assets.Count];
            for (int i = 0; i < _assets.Count; i++) {
                _assetByName[i] = _assets[i];
            }
            BuildAssetWeightTable();

            var worldWatch = Stopwatch.StartNew();
            _junctionConflictClearance = ResolveJunctionConflictClearance();
            var settings = new TrafficSimSettings {
                Seed = Seed,
                MaxVehicles = Math.Max(8, MaxVehicles),
                ViewDistance = Math.Max(50f, PlayerVisibilityDistance),
                EnableStageTiming = true,
                AutoRecycleSink = true,
                JunctionConflictClearance = _junctionConflictClearance,
            };
            _world = new TrafficWorld(source, settings);
            WorldBuildMs = (float)worldWatch.Elapsed.TotalMilliseconds;

            // 红绿灯：prefab PDD 的灯记录 + 每入口 lightTime 相位组 → 模拟控制器 + 场景渲染器。
            if (EnableTrafficSignals && _laneGraph is not null && _laneGraph.SignalPlans.Length > 0) {
                _signalController = new TrafficSignalController(_laneGraph.SignalPlans,
                    SignalGreenSeconds, SignalYellowSeconds, SignalAllRedSeconds);
                if (_signalRenderer is null) {
                    _signalRenderer = new TrafficSignalRenderer { Name = "TrafficSignalRenderer" };
                    AddChild(_signalRenderer);
                    _signalRenderer.Configure(_signalController);
                }
                GD.Print($"TrafficDirector: signals plans={_signalController.PlanCount} " +
                         $"junctions={_signalController.SignalCount} " +
                         $"cycle(green/yellow/allRed)={SignalGreenSeconds}/{SignalYellowSeconds}/" +
                         $"{SignalAllRedSeconds}s");
            } else {
                _signalController = null;
            }

            _random = new Random(Seed);
            BuildSpawnLaneTable();

            if (_renderPool is null) {
                _renderPool = new TrafficRenderPool {
                    Name = "TrafficRenderPool",
                    // A/B knob for the prototype-sharing benchmark: 1 = old per-car PMD parse path.
                    ShareMeshPrototypes = OS.GetEnvironment("BUSDRIVER_TRAFFIC_NO_PROTOSHARE") != "1",
                };
                AddChild(_renderPool);
                _renderPool.Configure(_assets);
            }
            _renderPool.SetTickInterval(1f / Math.Max(1f, TickRate));

            if (CreatePhysicsShells && _bridge is null) {
                _bridge = new TrafficPhysicsBridge { Name = "TrafficPhysicsBridge" };
                AddChild(_bridge);
                _bridge.ShellLatched += OnShellLatched;
            }
            _renderPool.SetPhysicsBridge(_bridge);

            if (_chunks is not null) {
                _chunks.ChunkBeforeUnload += OnChunkBeforeUnload;
            }

            SetProcess(true);
            GD.Print($"TrafficDirector: init graph={GraphLaneCount} lanes samples={GraphSampleCount} " +
                     $"build={GraphBuildMs:F1}ms world={WorldBuildMs:F1}ms assets={_assets.Count} " +
                     $"spawnLanes={_spawnLanes.Length} max={MaxVehicles} tickRate={TickRate} " +
                     $"junctionClearance={_junctionConflictClearance:F2}m " +
                     $"synthetic={UseSyntheticGraph} chunks={(_chunks is null ? "none" : "yes")}");
            return true;
        } catch (Exception e) {
            GD.PushError("TrafficDirector: init failed: " + e);
            _world = null;
            return false;
        }
    }

    /// <summary>
    /// Spawn weight table from <see cref="TrafficModelInfo.AllowedCount"/> (the original data's per-model
    /// population cap). Models without the field get weight 1; an all-zero/invalid table falls back to a
    /// uniform draw. Selecting uniformly made rare models (ambulance, fire truck) as common as sedans.
    /// </summary>
    private void BuildAssetWeightTable() {
        _assetWeightCumulative = new int[_assets.Count];
        long total = 0;
        for (int i = 0; i < _assets.Count; i++) {
            TrafficModelInfo asset = _assets[i];
            int weight = asset.HasAllowedCount ? Math.Max(0, asset.AllowedCount) : 1;
            total += weight;
            _assetWeightCumulative[i] = total > int.MaxValue ? int.MaxValue : (int)total;
        }
        _assetWeightTotal = (int)Math.Min(total, int.MaxValue);
        if (_assetWeightTotal <= 0) {
            _assetWeightCumulative = new int[_assets.Count];
            for (int i = 0; i < _assets.Count; i++) {
                _assetWeightCumulative[i] = i + 1;
            }
            _assetWeightTotal = _assets.Count;
        }
    }

    private TrafficModelInfo PickAsset() {
        if (_assets.Count == 1 || _assetWeightTotal <= 0) {
            return _assets[Mathf.Clamp(_random.Next(Math.Max(1, _assets.Count)), 0, _assets.Count - 1)];
        }
        int roll = _random.Next(_assetWeightTotal);
        // First cumulative weight strictly greater than the roll (cumulative values are upper bounds).
        int lo = 0;
        int hi = _assetWeightCumulative.Length - 1;
        while (lo < hi) {
            int mid = (lo + hi) >> 1;
            if (_assetWeightCumulative[mid] <= roll) {
                lo = mid + 1;
            } else {
                hi = mid;
            }
        }
        return _assets[lo];
    }

    /// <summary>
    /// 路口冲突净距：两个 connector lane 的中心线最小距离小于它即判"轨迹冲突"、不得同时获准。
    /// 取车队最宽车体 + 0.1 m 余量（当前 19 款最宽是 fire_dep 2.71 m → 2.81 m），再夹到 [2.0, 3.0]。
    /// 本图实测 1.0/1.5/2.0/2.5/3.0 m 生成的冲突表几乎完全相同（2420–2421 对），
    /// 所以按宽车取更保守的净距几乎不损失吞吐，却能避免宽车在汇流/相邻转弯通道上视觉穿插。
    /// </summary>
    private float ResolveJunctionConflictClearance() {
        float widest = 0f;
        for (int i = 0; i < _assets.Count; i++) {
            Vector3 size = _assets[i].BoundingBox.Size;
            widest = Mathf.Max(widest, Mathf.Abs(size.X));
        }
        if (widest <= 0f) {
            widest = 2.0f;
        }
        return Mathf.Clamp(widest + 0.1f, 2f, 3f);
    }

    /// <summary>
    /// 生成用车道表：可用 / 非禁用 / 长度与限速达标 / 至少一侧有邻居，且**只保留最大弱连通分量**。
    /// 真实图 5779 条 lane 里有约 9% 的分量外车道易形成死胡同（车开进去出不来，只能等卡死回收），
    /// 高密度下会放大"停住/瞬移"观感，所以生成侧先把它们排掉。
    /// 同时排除路口内部 connector lane（`LaneJunction >= 0`）：那是"正穿过路口"的位置，
    /// 在路口中间凭空出现既不合逻辑也会放大路口互斥冲突（实测排除后 N=500 stopped 7.4%→5.2%）。
    /// </summary>
    private void BuildSpawnLaneTable() {
        LaneTable lanes = _world!.Lanes;
        int laneCount = lanes.LaneCount;
        int[] parent = new int[laneCount];
        int[] size = new int[laneCount];
        for (int i = 0; i < laneCount; i++) {
            parent[i] = i;
            size[i] = 1;
        }
        for (int lane = 0; lane < laneCount; lane++) {
            int start = lanes.SuccStart[lane];
            int count = lanes.SuccCount[lane];
            for (int i = 0; i < count; i++) {
                Union(parent, size, lane, lanes.Succ(lane, i));
            }
            start = lanes.PredStart[lane];
            count = lanes.PredCount[lane];
            for (int i = 0; i < count; i++) {
                Union(parent, size, lane, lanes.Pred(lane, i));
            }
        }

        var candidates = new List<int>(Math.Max(64, laneCount / 4));
        var perComponent = new Dictionary<int, int>();
        for (int lane = 0; lane < laneCount; lane++) {
            if (!lanes.LaneUsable[lane] || lanes.LaneAiForbidden[lane]) {
                continue;
            }
            if (lanes.LaneLength[lane] < 40f || lanes.LaneSpeedLimit[lane] < 3f) {
                continue;
            }
            if (lanes.LaneJunction[lane] >= 0) {
                // 不在路口内部生成：出生点应在正常路段，而不是正穿过路口。
                continue;
            }
            if (lanes.SuccCount[lane] == 0 && lanes.PredCount[lane] == 0) {
                continue;
            }
            int root = Find(parent, lane);
            perComponent.TryGetValue(root, out int seen);
            perComponent[root] = seen + 1;
            candidates.Add(lane);
        }

        int bestRoot = -1;
        int bestCount = 0;
        foreach (KeyValuePair<int, int> pair in perComponent) {
            if (pair.Value > bestCount) {
                bestCount = pair.Value;
                bestRoot = pair.Key;
            }
        }
        _spawnLaneRoot = bestRoot;
        var list = new List<int>(bestCount);
        for (int i = 0; i < candidates.Count; i++) {
            if (Find(parent, candidates[i]) == bestRoot) {
                list.Add(candidates[i]);
            }
        }
        _spawnLanes = list.ToArray();
        SpawnLaneComponentCount = perComponent.Count;
        SpawnLaneComponentSize = _spawnLanes.Length;
        LaneOccupants.Clear();
    }

    private static int Find(int[] parent, int x) {
        while (parent[x] != x) {
            parent[x] = parent[parent[x]];
            x = parent[x];
        }
        return x;
    }

    private static void Union(int[] parent, int[] size, int a, int b) {
        if (a < 0 || b < 0 || a >= parent.Length || b >= parent.Length) {
            return;
        }
        int ra = Find(parent, a);
        int rb = Find(parent, b);
        if (ra == rb) {
            return;
        }
        if (size[ra] < size[rb]) {
            (ra, rb) = (rb, ra);
        }
        parent[rb] = ra;
        size[ra] += size[rb];
    }

    public override void _Process(double delta) {
        if (_shutdown || _world is null) {
            return;
        }
        _accumulator += (float)delta;
        float step = 1f / Math.Max(1f, TickRate);
        int steps = 0;
        // Cap catch-up at 4 ticks: a long frame (chunk load, hitch) must not spiral into an unbounded
        // catch-up loop. The truncated remainder is dropped so the simulation stays real-time.
        while (_accumulator >= step && steps < 4) {
            _accumulator -= step;
            steps++;
            bool last = _accumulator < step || steps == 4;
            TickOnce(step, updateRender: last);
        }
        if (_accumulator > step) {
            _accumulator = step;
        }
    }

    /// <summary>显式推进一步（测试用；正常由 <see cref="_Process"/> 按 TickRate 驱动）。</summary>
    public void Advance(float dt) {
        if (_shutdown || _world is null) {
            return;
        }
        TickOnce(dt);
    }

    // ------------------------------------------------------------------ references

    public void SetPlayer(Node3D player) {
        _playerNode = player;
        _playerBody = player;
    }

    public void SetCamera(Camera3D camera) {
        _camera = camera;
        if (_playerNode is null) {
            _playerNode = camera;
        }
    }

    public void SetChunkManager(WorldChunkManager manager) {
        if (_chunks == manager) {
            return;
        }
        if (_chunks is not null && IsInstanceValid(_chunks)) {
            _chunks.ChunkBeforeUnload -= OnChunkBeforeUnload;
        }
        _chunks = manager;
        if (_chunks is not null) {
            _chunks.ChunkBeforeUnload += OnChunkBeforeUnload;
        }
    }

    private void OnChunkBeforeUnload(WorldChunk chunk) {
        // 渲染节点由 Director 自己持有（不是 chunk 子节点），所以区块卸载不会误删它们；
        // 但保险起见，落在该区块里的车立刻排入回收队列，避免"悬空车"留在卸载区域上空。
        (int cx, int cz) = chunk.Coord;
        _carScratch.Clear();
        foreach (KeyValuePair<int, CarState> pair in _cars) {
            if (pair.Value.Released) {
                continue;
            }
            Vector3 position = pair.Value.Id.Id >= 0
                ? _renderPool?.GetVisualPosition(pair.Key) ?? Vector3.Zero
                : Vector3.Zero;
            int carCx = Mathf.FloorToInt(position.X / Math.Max(1f, chunkChunkSize));
            int carCz = Mathf.FloorToInt(position.Z / Math.Max(1f, chunkChunkSize));
            if (carCx == cx && carCz == cz) {
                _carScratch.Add(pair.Key);
            }
        }
        for (int i = 0; i < _carScratch.Count; i++) {
            RequestRecycle(_carScratch[i], chunkUnload: true);
        }
    }

    private const float chunkChunkSize = 256f;

    // ------------------------------------------------------------------ tick

    private void TickOnce(float dt, bool updateRender = true) {
        TrafficWorld world = _world!;
        _tickCounter++;
        _recoveryPlansThisTick = 0;

        if (!SpawnVehicles) {
            // 红绿灯 / 灯杆渲染保留，AI 车辆生成与模拟停用。Rule tracker 读同一个 controller/SimTime。
            _input.SignalCount = 0;
            if (_signalController is { SignalCount: > 0 }) {
                _simTime += dt;
                _signalController.Update(_simTime);
            }
            _signalRenderer?.UpdateView(PlayerPosition, _simTime, dt);
            LastTickMs = 0f;
            TickCount++;
            return;
        }

        // 1) 聚合并下发事故锁存（桥接事件 → 核 IncidentRequest）。
        int incidentCount = FillIncidents();
        // 2) 距离/卡死回收队列。
        int despawnCount = FillDespawns();
        // 3) 输入。
        _input.TickId = _tickCounter;
        _input.GraphVersion = world.GraphVersion;
        _input.WorldEpoch = world.WorldEpoch;
        Vector3 player = PlayerPosition;
        UpdatePlayerRoadAnchor(player);
        _input.PlayerPosition = new Vec3(player.X, player.Y, player.Z);
        _input.ViewDistance = PlayerVisibilityDistance;
        _input.ObstacleCount = FillObstacles();
        _input.IncidentCount = incidentCount;
        _input.DespawnCount = despawnCount;
        _input.RejoinCount = _rejoinCount;
        if (_signalController is { SignalCount: > 0 }) {
            _simTime += dt;
            _signalController.Update(_simTime);
            _input.Signals = _signalController.SignalsArray;
            _input.SignalCount = _signalController.SignalCount;
        } else if (SignalOverrideEnabled && SignalOverrideJunctionId >= 0) {
            _signalOverrideSignals[0] = new JunctionSignal {
                JunctionId = SignalOverrideJunctionId,
                State = SignalOverrideState,
            };
            _input.Signals = _signalOverrideSignals;
            _input.SignalCount = 1;
        } else {
            _input.SignalCount = 0;
        }

        var watch = Stopwatch.StartNew();
        TrafficTickOutput output = world.Tick(_input, dt);
        watch.Stop();
        // rejoin 请求已在下发这一 tick 前写入核输入；清空计数，等 SyncCars 在下一 tick 重新提交。
        _rejoinCount = 0;
        LastTickMs = (float)watch.Elapsed.TotalMilliseconds;
        _tickMsRing[_tickMsNext] = LastTickMs;
        _tickMsNext = (_tickMsNext + 1) % _tickMsRing.Length;
        if (_tickMsCount < _tickMsRing.Length) {
            _tickMsCount++;
        }
        TickCount++;

        if (output.StaleEpoch) {
            GD.PushWarning($"TrafficDirector: stale tick input (graph={_input.GraphVersion}/{world.GraphVersion} " +
                           $"epoch={_input.WorldEpoch}/{world.WorldEpoch})");
        }

        // 4) 事件：回收的车从所有视图里移除。
        ReadOnlySpan<TrafficEvent> events = world.Events;
        for (int i = 0; i < events.Length; i++) {
            if (events[i].Kind == TrafficEventKind.Retired) {
                ReleaseCar(events[i].Id);
            }
        }

        // 5) 位姿 → 渲染池 + 壳命令 + 距离回收统计。
        SyncCars(dt, player, updateRender);
        _signalRenderer?.UpdateView(player, _simTime, dt);

        // 6) 生成。
        TrySpawn(player, dt);
    }

    /// <summary>
    /// 记录"玩家是否还在路网上"。MapDriveTest 这类直行场景里玩家会开出车道图覆盖范围
    /// （实测 z≈315 m 处最近车道已在 4.8 km 外），此时若继续按距离回收会把车流清空。
    /// 离开路网后按最后一次在路网的位置维持车流，并暂停距离回收，等玩家回到路上再恢复。
    /// </summary>
    /// <summary>
    /// Nearest-lane query for the current anchor. Vehicles use the default 4 m vertical filter (keeps an
    /// overpass and the road below apart); a free camera has no road height, so it searches the XZ plane
    /// without the vertical filter (MapTest/MapDriveTest camera fallback).
    /// </summary>
    private int FindNearestLaneForAnchor(in Vec3 position, float maxDistance) {
        if (_laneGraph is null) {
            return -1;
        }
        float verticalFilter = _playerBody is Camera3D ? 0f : 4f;
        return _laneGraph.FindNearestLane(position, maxDistance, verticalFilter);
    }

    private void UpdatePlayerRoadAnchor(Vector3 player) {
        if (_laneGraph is null) {
            _playerOnRoadThisTick = true;
            return;
        }
        var playerVec = new Vec3(player.X, player.Y, player.Z);
        int lane = FindNearestLaneForAnchor(playerVec, 60f);
        _playerOnRoadThisTick = lane >= 0;
        if (lane >= 0) {
            _lastRoadPlayerPosition = player;
            _hasRoadAnchor = true;
            return;
        }
        PlayerOffGraphTicks++;
        // 每 15 tick 尝试把"车流锚点"一次性挂到最近的路上（搜索半径放大到 2 km）：
        // MapDriveTest 的桥面本身不在车道图里，但旁边 ~111 m 处有路，把车流放在那里
        // 玩家仍然看得到；找不到路才真正退化为"维持原锚点"。
        if (!_hasRoadAnchor || (PlayerOffGraphTicks % 15) == 0) {
            int fallback = FindNearestLaneForAnchor(playerVec, 2000f);
            if (fallback >= 0) {
                LaneTable lanes = _world!.Lanes;
                float mid = lanes.LaneLength[fallback] * 0.5f;
                if (lanes.TryGetFrame(fallback, mid, out Vec3 p, out _)) {
                    _lastRoadPlayerPosition = new Vector3(p.x, p.y, p.z);
                    _hasRoadAnchor = true;
                }
            }
        }
    }

    /// <summary>生成带中心：玩家在路网上用玩家位置，否则退回最近一次锚定的路网位置。</summary>
    private Vector3 SpawnBandCenter(Vector3 player) {
        return _playerOnRoadThisTick || !_hasRoadAnchor ? player : _lastRoadPlayerPosition;
    }

    private int FillIncidents() {
        if (_pendingIncidents.Count == 0) {
            return 0;
        }
        int count = 0;
        for (int i = 0; i < _pendingIncidents.Count && count < _incidents.Length; i++) {
            IncidentRequest request = _pendingIncidents[i];
            if (_cars.TryGetValue(request.Id.Id, out CarState? car) && !car.Released && car.Incident) {
                _incidents[count++] = request;
            }
        }
        _pendingIncidents.Clear();
        return count;
    }

    private int FillDespawns() {
        int count = 0;
        while (_despawnQueue.Count > 0 && count < _despawns.Length) {
            TrafficId id = _despawnQueue[0];
            _despawnQueue.RemoveAt(0);
            if (!id.IsValid) {
                continue;
            }
            // 队列由 RequestRecycle 登记，而回收会立刻把车从 _cars/渲染池/壳里移除（视觉立即消失），
            // 所以这里不能再用 _cars 校验；核侧 RetireIfPresent 对失效 id 是幂等 no-op。
            _despawns[count++] = id;
            DespawnRequests++;
        }
        return count;
    }

    private int FillObstacles() {
        int count = 0;
        if (SpawnPlayerObstacle && _playerBody is PhysicsBody3D body && IsInstanceValid(body)) {
            count = WriteObstacle(body, 0, kind: 0);
            // An articulated trailer is its own rigid body: one OBB for the tractor alone leaves the trailer
            // invisible to the core, so AI drives through (or brakes far too late for) the towed unit.
            if (count > 0) {
                count += WriteAttachedTrailerObstacles(body, count);
            }
        }
        if (_hasTestObstacle) {
            EnsureObstacleCapacity(count + 1);
            _obstacles[count++] = _testObstacle;
        }
        // Incident wrecks are real obstacles too: the core removed their frozen lane span at takeover, so
        // without this snapshot AI would drive through the wreck lying next to them. The shell supplies the
        // real collision box, pose and velocity; stable order (serial ascending) keeps the tick input
        // deterministic when several wrecks are present.
        count += WriteIncidentObstacles(count);
        LastObstacleCount = count;
        return count;
    }

    /// <summary>Grows the reusable obstacle buffer and re-points the tick input at it.</summary>
    private void EnsureObstacleCapacity(int required) {
        if (_obstacles.Length >= required) {
            return;
        }
        int size = Math.Max(4, _obstacles.Length);
        while (size < required) {
            size *= 2;
        }
        Array.Resize(ref _obstacles, size);
        _input.Obstacles = _obstacles;
    }

    /// <summary>
    /// Appends one obstacle per live incident shell. Valid shells only (bridge state readable, generation
    /// matches the Director's shell handle): recovery manoeuvres, rejected rejoins and RejoinPending keep
    /// submitting the wrecks exactly where the physics body currently is.
    /// </summary>
    private int WriteIncidentObstacles(int index) {
        IncidentObstacleCount = 0;
        if (_bridge is null || _cars.Count == 0) {
            return 0;
        }
        _incidentObstacleIds.Clear();
        foreach (KeyValuePair<int, CarState> pair in _cars) {
            CarState car = pair.Value;
            if (!car.Released && car.Incident && car.HasShell) {
                _incidentObstacleIds.Add(pair.Key);
            }
        }
        if (_incidentObstacleIds.Count == 0) {
            return 0;
        }
        _incidentObstacleIds.Sort();
        int written = 0;
        for (int i = 0; i < _incidentObstacleIds.Count; i++) {
            int serial = _incidentObstacleIds[i];
            if (!_cars.TryGetValue(serial, out CarState? car) || car.Released || !car.Incident || !car.HasShell) {
                continue;
            }
            if (!_bridge.TryGetState(serial, out TrafficShellState state)
                || state.Generation != car.ShellGeneration) {
                continue;
            }
            EnsureObstacleCapacity(index + written + 1);
            if (WriteIncidentObstacle(car, state, index + written)) {
                written++;
            }
        }
        IncidentObstacleCount = written;
        return written;
    }

    /// <summary>
    /// Builds the obstacle from the incident shell's actual transform: collision-box centre transformed by
    /// the shell basis, horizontal support extents of the rotated box (so a rolled body still occupies its
    /// real footprint and height), and the shell's linear velocity. The AI shell's local -Z is its nose
    /// (the model/vehicle convention); when the body points straight up/down the nose is degenerate and a
    /// stable body axis is used for the horizontal heading.
    /// </summary>
    private bool WriteIncidentObstacle(CarState car, in TrafficShellState state, int index) {
        if (index < 0 || index >= _obstacles.Length) {
            return false;
        }
        TrafficPhysicsBridge.ResolveShellBox(car.Asset, out Vector3 size, out Vector3 boxCenter);
        Basis basis = QuaternionToBasis(state.Rotation);
        Vector3 worldCentre = state.Position + basis * boxCenter;
        Vector3 nose = -basis.Z;
        Vector3 forward = new(nose.X, 0f, nose.Z);
        if (forward.LengthSquared() < 1e-4f) {
            forward = new Vector3(basis.X.X, 0f, basis.X.Z);
        }
        if (forward.LengthSquared() < 1e-4f) {
            forward = new Vector3(basis.Y.X, 0f, basis.Y.Z);
        }
        if (forward.LengthSquared() < 1e-4f) {
            forward = new Vector3(0f, 0f, 1f);
        }
        forward = forward.Normalized();
        Vector3 right = new(-forward.Z, 0f, forward.X);
        Vector3 half = size * 0.5f;

        // Support function of the rotated OBB along one world axis (exact horizontal/vertical extent).
        float Support(Vector3 axis) =>
            Mathf.Abs(axis.Dot(basis.X)) * half.X
            + Mathf.Abs(axis.Dot(basis.Y)) * half.Y
            + Mathf.Abs(axis.Dot(basis.Z)) * half.Z;
        float halfLength = Mathf.Max(0.1f, Support(forward));
        float halfWidth = Mathf.Max(0.1f, Support(right));
        float halfHeight = Mathf.Max(0.1f, Support(Vector3.Up));

        ObstacleSnapshot obstacle = ObstacleSnapshot.Create(
            new Vec3(worldCentre.X, worldCentre.Y, worldCentre.Z),
            new Vec3(forward.X, forward.Y, forward.Z),
            halfLength, halfWidth, halfHeight,
            new Vec3(state.LinearVelocity.X, state.LinearVelocity.Y, state.LinearVelocity.Z));
        obstacle.Kind = 2;
        obstacle.ExternalId = car.Id.Id;
        obstacle.Owner = car.Id;
        _obstacles[index] = obstacle;
        return true;
    }

    /// <summary>
    /// Fills the obstacle entry for one physics body. A vehicle preset with zero (or degenerate) authored
    /// <see cref="VehiclePreset.BodyColliderExtents"/> falls back to <see cref="PlayerHalfExtents"/> instead
    /// of emitting a zero-size box (which the projector then cannot intersect).
    /// </summary>
    private int WriteObstacle(PhysicsBody3D body, int index, int kind) {
        if (index < 0 || !IsInstanceValid(body)) {
            return 0;
        }
        EnsureObstacleCapacity(index + 1);
        if (index >= _obstacles.Length) {
            return 0;
        }
        Vector3 position = body.GlobalPosition;
        Basis basis = body.GlobalBasis;
        // Vehicle local +Z is forward (AGENTS.md); using -Z pointed the obstacle box backwards, so AI
        // braked for the bus's tail as if it were its nose.
        Vector3 forward = basis.Z;
        Vector3 velocity = body is RigidBody3D rigid ? rigid.LinearVelocity : Vector3.Zero;
        Vector3 extents;
        Vector3 offset;
        if (body is VehicleController vehicle && vehicle.Preset != null) {
            Vector3 half = vehicle.Preset.BodyColliderExtents;
            if (Mathf.Abs(half.X) < 1e-3f || Mathf.Abs(half.Y) < 1e-3f || Mathf.Abs(half.Z) < 1e-3f) {
                extents = new(Mathf.Abs(PlayerHalfExtents.X), Mathf.Abs(PlayerHalfExtents.Y),
                    Mathf.Abs(PlayerHalfExtents.Z));
                offset = new Vector3(0f, extents.Y, 0f);
            } else {
                // Real body collider (ETS2 14 m coach included), not the scene's fallback numbers.
                extents = new(Mathf.Abs(half.X), Mathf.Abs(half.Y), Mathf.Abs(half.Z));
                offset = vehicle.Preset.BodyColliderOffset;
            }
        } else {
            extents = new(Mathf.Abs(PlayerHalfExtents.X), Mathf.Abs(PlayerHalfExtents.Y),
                Mathf.Abs(PlayerHalfExtents.Z));
            offset = new Vector3(0f, extents.Y, 0f);
        }
        Vector3 center = position + basis * offset;
        _obstacles[index] = ObstacleSnapshot.Create(
            new Vec3(center.X, center.Y, center.Z),
            new Vec3(forward.X, forward.Y, forward.Z),
            extents.Z, extents.X, extents.Y,
            new Vec3(velocity.X, velocity.Y, velocity.Z));
        _obstacles[index].Kind = kind;
        return 1;
    }

    /// <summary>Adds one obstacle per currently coupled trailer, scanning the tow vehicle's child tree.</summary>
    private int WriteAttachedTrailerObstacles(Node root, int index) {
        int count = 0;
        for (int i = 0; i < root.GetChildCount() && index + count < _obstacles.Length; i++) {
            Node child = root.GetChild(i);
            if (child is TrailerHitchModule { CoupledTrailer: { } trailer } && IsInstanceValid(trailer)) {
                count += WriteObstacle(trailer, index + count, kind: 1);
                continue;
            }
            if (child is VehicleController) {
                // Another vehicle's own subtree is not part of this tow unit.
                continue;
            }
            count += WriteAttachedTrailerObstacles(child, index + count);
        }
        return count;
    }

    /// <summary>Player body speed (m/s) used to widen the interaction domain while moving fast.</summary>
    private float PlayerLinearSpeed() {
        return _playerBody is RigidBody3D { } body && IsInstanceValid(body) ? body.LinearVelocity.Length() : 0f;
    }

    /// <summary>Live incident wreck positions (shell-owned) for the "player ∪ wrecks" interaction domain.</summary>
    private void CollectIncidentPositions() {
        _incidentPositions.Clear();
        if (_bridge is null) {
            return;
        }
        foreach (KeyValuePair<int, CarState> pair in _cars) {
            CarState car = pair.Value;
            if (car.Released || !car.Incident || !car.HasShell) {
                continue;
            }
            if (_bridge.TryGetState(car.Id.Id, out TrafficShellState state)) {
                _incidentPositions.Add(state.Position);
            }
        }
    }

    private float NearestIncidentDistance(Vector3 point) {
        float best = float.PositiveInfinity;
        for (int i = 0; i < _incidentPositions.Count; i++) {
            float distance = XzDistance(point, _incidentPositions[i]);
            if (distance < best) {
                best = distance;
            }
        }
        return best;
    }

    private void SyncCars(float dt, Vector3 player, bool updateRender = true) {
        ReadOnlySpan<PoseSnapshot> poses = _world!.Poses;
        // 回收参考点：玩家在路网上就是玩家；否则是"锚定到最近路网"的车流中心。
        // 这样玩家开出车道图覆盖范围时车流仍然正常回收/重生（而不是被冻结或清空）。
        Vector3 recycleCenter = SpawnBandCenter(player);
        // Interaction domain = union of the player and every active wreck, widened by a relative-speed
        // margin (a fast bus must get a shell on the car it is about to reach, not only at 60 m).
        float speedMargin = Mathf.Min(40f, PlayerLinearSpeed() * 0.8f);
        float shellEnterRadius = ShellEnterRadius + speedMargin;
        float shellExitRadius = ShellExitRadius + speedMargin;
        CollectIncidentPositions();
        for (int i = 0; i < poses.Length; i++) {
            PoseSnapshot pose = poses[i];
            if (!_cars.TryGetValue(pose.Id, out CarState? car) || car.Released) {
                continue;
            }
            Vector3 position = new(pose.Position.x, pose.Position.y, pose.Position.z);
            Vector3 forward = new(pose.Forward.x, pose.Forward.y, pose.Forward.z);
            Vector3 up = new(pose.Up.x, pose.Up.y, pose.Up.z);
            float distance = XzDistance(position, player);
            car.LastSpeed = pose.Speed;

            if (car.Incident) {
                if (car.IncidentLane < 0) {
                    car.IncidentLane = pose.LaneId;
                }
                car.IncidentSeconds += dt;
                // 事故车：位姿由物理壳决定，Director 不下发普通命令（恢复机动除外）。
                if (_bridge is not null && _bridge.TryGetState(pose.Id, out TrafficShellState state)) {
                    // A wreck can slide/tumble far from where it latched: refresh the chunk-retention lease
                    // every 32 m so the ground under its *current* position stays loaded.
                    if (car.Lease is not null
                        && (state.Position - car.LeaseCenter).LengthSquared() > IncidentLeaseRefreshMeters * IncidentLeaseRefreshMeters) {
                        RefreshIncidentLease(car, state.Position);
                    }
                    if (!car.RejoinPending) {
                        // 壳盒不含轮子，落地后刚体原点沉到路面下方一个轮腔；把探测到的地面交给渲染池，
                        // 由它把模型连续抬回轮平面（否则轮胎/车体陷进地面）。
                        if (updateRender) {
                            bool hasGround = _bridge.TryProbeWreckGround(state.Position, out float groundY);
                            _renderPool?.ApplyShellTransform(pose.Id,
                                new Transform3D(QuaternionToBasis(state.Rotation), state.Position), hasGround, groundY);
                        }
                    }
                    // rejoin 等待期间也要推进状态机：它负责 RejoinPending 超时重试与 45 s 兜底回收
                    // （旧写法在 pending 时整段跳过，核一旦拒收就永久卡死）。
                    UpdateIncidentRecovery(car, pose, state, dt);
                }
                // rejoin 已被核接受（flags 清掉 CollisionTakeover）→ 事故车回到普通车流。
                if (car.RejoinPending && (pose.Flags & TrafficPoseFlags.CollisionTakeover) == 0) {
                    car.Incident = false;
                    car.RejoinPending = false;
                    car.Lane = car.RecoveryLane;
                    if (car.Lane >= 0 && !LaneOccupants.ContainsKey(car.Lane)) {
                        LaneOccupants[car.Lane] = car.Id.Id;
                    }
                    ReleaseIncidentLease(car);
                    RecoveryCompletedTotal++;
                    GD.Print($"TrafficDirector: recovery complete id={pose.Id} lane={car.RecoveryLane} " +
                             $"s={car.RecoveryS:F1} attempts={car.RecoverAttempts} " +
                             $"(driver resumes lane simulation)");
                    continue;
                }
                if (car.Incident && distance > IncidentDespawnDistance) {
                    RequestRecycle(pose.Id, chunkUnload: false);
                }
                continue;
            }

            // Lane-occupant bookkeeping follows the committed front lane, not just the spawn lane: cars
            // cross seams all the time, and a stale owner entry both blocked valid spawns and let two cars
            // be spawned onto one lane.
            if (_world.TryGetFrontLane(pose.Id, out int frontLane) && frontLane != car.Lane) {
                if (car.Lane >= 0 && LaneOccupants.TryGetValue(car.Lane, out int oldOwner)
                    && oldOwner == car.Id.Id) {
                    LaneOccupants.Remove(car.Lane);
                }
                car.Lane = frontLane;
                if (frontLane >= 0 && !LaneOccupants.ContainsKey(frontLane)) {
                    LaneOccupants[frontLane] = car.Id.Id;
                }
            }

            if (updateRender) {
                _renderPool?.SyncPose(pose, car.Asset, distance);
            }

            // 物理壳：交互域内的车才有壳；未锁存时逐 tick 下发目标位姿。
            if (_bridge is not null && CreatePhysicsShells) {
                bool acquiredThisTick = false;
                float interactionDistance = Mathf.Min(distance, NearestIncidentDistance(position));
                if (!car.HasShell && interactionDistance <= shellEnterRadius
                    && IsSpacingClearAgainstCars(position, forward, pose.Id,
                        car.Asset.BodySize.Z, car.Asset.BodySize.X)) {
                    acquiredThisTick = AcquireShell(car, pose);
                } else if (car.HasShell && interactionDistance > shellExitRadius) {
                    ReleaseShell(car);
                }
                // 本 tick 刚建壳时不要再用车道位姿覆盖它：AcquireShell 已按地面解算把壳落位，
                // 同 tick 的 TryApplyPoseCommand 会把贴地结果覆盖回车道原点（沉地/悬空抖一下）。
                // 已持壳的车**绝不**因为间距检查而跳发命令：那会让壳停在旧位姿，形成一堵隐形墙。
                if (car.HasShell && !acquiredThisTick) {
                    Quaternion targetRotation = RotationFrom(forward, up).GetRotationQuaternion();
                    Vector3 angularVelocity = car.HasPrevTargetRotation
                        ? ShortestAngularVelocity(car.PrevTargetRotation, targetRotation, dt)
                        : Vector3.Zero;
                    var target = new TrafficPoseSnapshot(position, targetRotation,
                        forward * pose.Speed, angularVelocity, dt);
                    if (_bridge.TryApplyPoseCommand(pose.Id, car.ShellGeneration, target)) {
                        CommandsAccepted++;
                        car.PrevTargetRotation = targetRotation;
                        car.HasPrevTargetRotation = true;
                    } else if (_bridge.IsPhysicsOwned(pose.Id)) {
                        car.Incident = true;
                        // 壳已被物理接管但 ShellLatched 事件还没派发到（或只是命令被拒）：
                        // 这里兜底也拿租约，确保事故车脚下区块不会被卸载。
                        AcquireIncidentLease(car, position);
                    }
                }
            }

            // 回收判定：离回收参考点太远 / 卡死太久（参考点见 SyncCars 顶部）。
            float recycleDistance = XzDistance(position, recycleCenter);
            if (recycleDistance > DespawnDistance) {
                RequestRecycle(pose.Id, chunkUnload: false);
                continue;
            }
            if (pose.Speed < 0.2f) {
                // Waiting at a red signal is not a traffic jam: never count it toward the stuck recycle
                // (a 20 s red would otherwise recycle a queue that is behaving perfectly).
                if ((pose.Flags & TrafficPoseFlags.WaitingAtSignal) != 0) {
                    car.StuckSeconds = 0f;
                } else {
                    car.StuckSeconds += dt;
                }
                if (car.StuckSeconds > StuckDespawnSeconds && recycleDistance > ShellExitRadius) {
                    StuckRecycles++;
                    RequestRecycle(pose.Id, chunkUnload: false);
                }
            } else {
                car.StuckSeconds = 0f;
            }
        }
    }

    // ------------------------------------------------------------------ incident recovery

    /// <summary>
    /// 事故车恢复（B 方案）：锁存后若停稳、没被挡、仍直立，就在运动学壳上规划一段
    /// "开/倒回本车道"的机动，逐 tick 执行，到点后 <c>ExitPhysicsOwned</c> + 发 <see cref="RejoinRequest"/>
    /// 把同一辆车交还给车道模拟（不是回收重生，视觉上就是这辆车自己开回车道）。
    ///
    /// <para>起步门槛：距锁存 ≥ <see cref="RecoverDelaySeconds"/>、壳线速度/角速度足够小、
    /// 最近 <see cref="RecoverClearSeconds"/> 内没有非地面接触（被别的车/建筑挡住就等）、
    /// 车体近似直立、残骸投影到冻结车道的横向偏差 ≤ <see cref="RecoverMaxLateralMeters"/>。</para>
    /// </summary>
    private void UpdateIncidentRecovery(CarState car, in PoseSnapshot pose, in TrafficShellState state, float dt) {
        if (!RecoveryEnabled || _bridge is null || car.Released) {
            return;
        }
        if (car.RejoinPending) {
            // RejoinPending 防卡死：核侧对非法/重叠/路口内的请求会直接拒收（状态留在 Incident），
            // 旧实现只在 flags 被清时退出 pending，被拒就永远等下去。超过 2 tick 视为被拒并重试。
            car.RejoinPendingTicks++;
            if (car.RejoinPendingTicks > 2) {
                int waitedTicks = car.RejoinPendingTicks;
                car.RejoinPending = false;
                car.RejoinPendingTicks = 0;
                car.RecoverAttempts++;
                RecoveryPlanFailures++;
                // The manoeuvre exited physics takeover; if the rejoin was rejected the shell is still
                // kinematic with zero gravity and the last 2 m/s command. Re-enter the default integrator
                // or it hangs in place forever (the same zero-gravity statue as a failed abort).
                if (_bridge is not null && !_bridge.IsPhysicsOwned(pose.Id)
                    && _bridge.TryReenterPhysicsOwned(pose.Id, car.ShellGeneration)) {
                    GD.Print($"TrafficDirector: rejoin retry re-entered physics takeover id={pose.Id} " +
                             $"(velocities zeroed, gravity restored)");
                }
                GD.Print($"TrafficDirector: rejoin not accepted id={pose.Id} after " +
                         $"{waitedTicks} ticks -> retry (attempts={car.RecoverAttempts})");
            }
            return;   // 等核在下一 tick 接受 rejoin
        }

        // 兜底回收必须先于所有"条件不满足就 return"的门槛：翻车（up.Y < 0.85）以前在下面提前返回，
        // 永远到不了 attempts>=3 的分支，45 s 兜底对它完全失效（永久残骸）。
        bool rolledOver = (state.Rotation * Vector3.Up).Y < 0.85f;
        bool attemptsExhausted = car.RecoverAttempts >= RecoverMaxAttempts;
        float giveUpAfter = MathF.Max(0f, RecoverGiveUpDespawnSeconds);
        if (car.IncidentSeconds >= giveUpAfter
            && (attemptsExhausted || rolledOver || car.IncidentSeconds >= giveUpAfter * 1.5f)) {
            RecoveryGiveUpRecycles++;
            GD.Print($"TrafficDirector: recovery gave up id={pose.Id} attempts={car.RecoverAttempts} " +
                     $"incident={car.IncidentSeconds:F0}s rolledOver={rolledOver} " +
                     $"(limit={giveUpAfter:F0}s) -> recycle wreck");
            RequestRecycle(pose.Id, chunkUnload: false);
            return;
        }

        if (car.Recovery is not null && rolledOver) {
            // A plan may have been created on the tick before the rollover reached the shell's live basis.
            // Rolled wrecks are never auto-righted: abort and let the give-up timeout recycle it.
            AbortRecovery(car, pose.Id, "wreck rolled over before manoeuvre");
            return;
        }
        if (car.Recovery is not null) {
            ExecuteRecovery(car, pose, dt);
            return;
        }

        if (car.IncidentSeconds < RecoverDelaySeconds) {
            return;
        }
        if (state.LinearVelocity.Length() > RecoverMaxSpeedMs ||
            state.AngularVelocity.Length() > RecoverMaxAngularSpeed) {
            return;
        }
        int physicsFrame = (int)Engine.GetPhysicsFrames();
        int clearFrames = Mathf.RoundToInt(RecoverClearSeconds * 60f);
        if (state.LastOwnedBlockedFrame >= 0 && physicsFrame - state.LastOwnedBlockedFrame < clearFrames) {
            return;   // 最近还被别的车/建筑顶着，先等
        }
        if (rolledOver) {
            return;   // 翻车不自动扶正：等上面的兜底回收
        }
        if (_recoveryPlansThisTick >= 1) {
            return;   // 单帧最多规划 1 辆
        }
        TryBeginRecovery(car, pose, state);
    }

    private void TryBeginRecovery(CarState car, in PoseSnapshot pose, in TrafficShellState state) {
        _recoveryPlansThisTick++;
        int lane = car.IncidentLane >= 0 ? car.IncidentLane : pose.LaneId;
        if (lane < 0 || lane >= _world!.Lanes.LaneCount) {
            FailRecoveryAttempt(car, pose.Id, $"no usable incident lane (lane={lane})");
            return;
        }

        LaneTable lanes = _world!.Lanes;
        var wreck = new Vec3(state.Position.X, state.Position.Y, state.Position.Z);
        if (!lanes.TryProject(lane, wreck, out float s, out float lateral, out _)) {
            FailRecoveryAttempt(car, pose.Id, "wreck does not project onto incident lane");
            return;
        }
        if (Mathf.Abs(lateral) > RecoverMaxLateralMeters) {
            FailRecoveryAttempt(car, pose.Id, $"wreck {lateral:F1} m off its lane (limit {RecoverMaxLateralMeters:F1})");
            return;
        }

        float halfLength = Mathf.Max(1f, car.Asset.BodySize.Z * 0.5f);
        float laneLength = lanes.LaneLength[lane];
        float targetS = Mathf.Clamp(s, halfLength, Mathf.Max(halfLength, laneLength - halfLength));
        if (!lanes.TryGetFrame(lane, targetS, out Vec3 goalPosition, out Vec3 goalForward)) {
            FailRecoveryAttempt(car, pose.Id, "lane frame unavailable at target S");
            return;
        }

        // 计划在"轮平面"里做：残骸刚体原点沉在路面下 cavity，先抬回轮平面，机动结束交还时
        // 车道位姿也正好在这个平面，不会在 rejoin 瞬间跳一下。
        float cavity = TrafficRenderPool.WheelClearance(car.Asset);
        Vector3 startPosition = state.Position + Vector3.Up * cavity;
        Basis wreckBasis = QuaternionToBasis(state.Rotation);
        float startHeading = HeadingFromForward(-wreckBasis.Z);
        float goalHeading = HeadingFromForward(new Vector3(goalForward.x, goalForward.y, goalForward.z));
        var startPose = new RecoveryPose(new Vec3(startPosition.X, startPosition.Y, startPosition.Z), startHeading);
        var goalPose = new RecoveryPose(goalPosition, goalHeading);

        // 起步位姿本身不能嵌在建筑/别的车里（否则机动第一步就穿模）。
        var startSnapshot = new TrafficPoseSnapshot(startPosition,
            RotationFrom(-wreckBasis.Z, Vector3.Up).GetRotationQuaternion(), Vector3.Zero, Vector3.Zero);
        if (!_bridge!.IsRecoveryPoseClear(car.Asset, startSnapshot, pose.Id, out string startReason)) {
            FailRecoveryAttempt(car, pose.Id, $"wreck pose blocked ({startReason})");
            return;
        }

        float wheelbase = Mathf.Max(2f, car.Asset.BodySize.Z * 0.55f);
        // 障碍感知：把规划出的每个弧段中点/终点交给物理形状查询（复用 IsRecoveryPoseClear 的判据：
        // 建筑/车辆/其它交通壳算阻挡，路面与 terrain_* 地面不算）。按 (x,z,heading) 粗量化缓存，
        // 避免同一网格被不同父节点重复查询；真正执行时仍逐 tick 用完整位姿复核。
        Func<float, float, float, bool>? isPoseBlocked = BuildRecoveryObstacleCheck(
            car, pose.Id, startPosition, new Vector3(goalPosition.x, goalPosition.y, goalPosition.z));
        if (!TrafficRecoveryPlanner.TryPlan(startPose, goalPose, wheelbase,
                TrafficRecoveryPlanner.DefaultMaxSteerRadians, null, isPoseBlocked, out RecoveryTrajectory trajectory)) {
            FailRecoveryAttempt(car, pose.Id, "planner found no manoeuvre");
            return;
        }

        // 机动在运动学壳上执行：必须先退出物理接管，否则同一 generation 的位姿命令全被拒
        // （TryApplyPoseCommand 在 PhysicsOwned 时直接返回 false）。重试时壳可能已经退出过。
        if (_bridge!.IsPhysicsOwned(pose.Id) && !_bridge.TryExitPhysicsOwned(pose.Id, car.ShellGeneration)) {
            FailRecoveryAttempt(car, pose.Id, "wreck still physics-owned (cannot drive it)");
            return;
        }

        car.Recovery = trajectory;
        car.RecoveryDistance = 0f;
        car.RecoverySpeed = 0f;
        car.RecoveryBlockedSeconds = 0f;
        car.RecoverAttempts++;
        RecoveryPlannedTotal++;
        RecoveryManeuverSegments += trajectory.Count;
        GD.Print($"TrafficDirector: recovery planned id={pose.Id} {car.Asset.VehicleName} lane={lane} " +
                 $"lateral={lateral:F1} m distance={trajectory.TotalDistance:F1} m " +
                 $"segments={trajectory.Count} attempts={car.RecoverAttempts}");
    }

    /// <summary>
    /// 规划阶段的障碍回调：每个候选位姿用 <see cref="TrafficPhysicsBridge.IsRecoveryPoseClear"/> 判一次。
    /// 高程按候选点到目标的水平进度在起/终 Y 之间插值（与轨迹自身的高程插值一致），避免在 76 m 高架
    /// 上把形状查询放到 y=0 的地面层。返回 null 表示没有桥接（纯核心测试用）。
    /// </summary>
    private Func<float, float, float, bool>? BuildRecoveryObstacleCheck(CarState car, int shellId,
                                                                       Vector3 start, Vector3 goal) {
        if (_bridge is null) {
            return null;
        }
        float spanX = goal.X - start.X;
        float spanZ = goal.Z - start.Z;
        float spanSq = spanX * spanX + spanZ * spanZ;
        float startY = start.Y;
        float goalY = goal.Y;
        var cache = new Dictionary<long, bool>(256);
        return (x, z, heading) => {
            int cellX = Mathf.RoundToInt(x * 2f);
            int cellZ = Mathf.RoundToInt(z * 2f);
            int bin = Mathf.Clamp(Mathf.RoundToInt(heading / Mathf.Tau * 16f), -16, 16);
            long key = ((long)(cellX & 0x3FFFF) << 40) | ((long)(cellZ & 0x3FFFF) << 12) | (long)(bin + 32);
            if (cache.TryGetValue(key, out bool cached)) {
                return cached;
            }
            float t = 0f;
            if (spanSq > 1e-4f) {
                t = Mathf.Clamp(((x - start.X) * spanX + (z - start.Z) * spanZ) / spanSq, 0f, 1f);
            }
            float y = startY + (goalY - startY) * t;
            Vector3 forward = new(Mathf.Sin(heading), 0f, Mathf.Cos(heading));
            var snapshot = new TrafficPoseSnapshot(new Vector3(x, y, z),
                RotationFrom(forward, Vector3.Up).GetRotationQuaternion(), Vector3.Zero, Vector3.Zero);
            bool blocked = !_bridge.IsRecoveryPoseClear(car.Asset, snapshot, shellId, out _);
            cache[key] = blocked;
            return blocked;
        };
    }

    private void ExecuteRecovery(CarState car, in PoseSnapshot pose, float dt) {
        RecoveryTrajectory trajectory = car.Recovery!;
        float remaining = trajectory.TotalDistance - car.RecoveryDistance;
        if (remaining <= 0.02f) {
            CompleteRecovery(car, pose);
            return;
        }

        // 起步/收尾限速：不超过 RecoverManeuverSpeedMs，临近终点按减速度收油。
        const float accel = 2f;
        const float brake = 1.2f;
        float targetSpeed = Mathf.Min(RecoverManeuverSpeedMs, Mathf.Sqrt(2f * brake * remaining));
        if (car.RecoverySpeed < targetSpeed) {
            car.RecoverySpeed = Mathf.Min(targetSpeed, car.RecoverySpeed + accel * dt);
        } else {
            car.RecoverySpeed = Mathf.Max(targetSpeed, car.RecoverySpeed - accel * dt);
        }
        car.RecoverySpeed = Mathf.Max(0.3f, car.RecoverySpeed);
        car.RecoveryDistance = Mathf.Min(trajectory.TotalDistance,
            car.RecoveryDistance + car.RecoverySpeed * dt);

        trajectory.SampleAt(car.RecoveryDistance, out Vec3 samplePosition, out Vec3 sampleForward,
            out RecoveryGear gear);

        Vector3 forward = new(sampleForward.x, sampleForward.y, sampleForward.z);
        Vector3 position = new(samplePosition.x, stateGroundY(samplePosition, samplePosition.y),
            samplePosition.z);
        Vector3 signedVelocity = forward * (gear == RecoveryGear.Reverse ? -car.RecoverySpeed : car.RecoverySpeed);
        var target = new TrafficPoseSnapshot(position,
            RotationFrom(forward, Vector3.Up).GetRotationQuaternion(), signedVelocity, Vector3.Zero);

        if (!_bridge!.IsRecoveryPoseClear(car.Asset, target, pose.Id, out string reason)) {
            car.RecoveryBlockedSeconds += dt;
            if (car.RecoveryBlockedSeconds > 0.5f) {
                AbortRecovery(car, pose.Id, $"blocked ({reason})");
            }
            return;
        }
        car.RecoveryBlockedSeconds = 0f;

        if (!_bridge.TryApplyPoseCommand(pose.Id, car.ShellGeneration, target)) {
            AbortRecovery(car, pose.Id, "pose command rejected (shell lost or re-latched)");
            return;
        }
        // 运动学壳下一物理帧才到目标，渲染这一帧直接用计划位姿（同 tick 更跟手）；轮平面已贴地。
        _renderPool?.ApplyShellTransform(pose.Id,
            new Transform3D(RotationFrom(forward, Vector3.Up), position), true, position.Y);
    }

    /// <summary>
    /// 机动执行时采样点的地面高度（路平面）；探测失败退回计划平面高度（已含插值高程，不再写死 0）。
    /// </summary>
    private float stateGroundY(in Vec3 sample, float fallback) {
        if (_bridge is null) {
            return fallback;
        }
        // Probe from the planned plane itself: the explicit extents below already lift the ray by 1.5 m
        // and sweep 3.5 m down. Passing `fallback + 1.5f` here lifted it twice (3.0 m above the road, so
        // a low bridge or a sloped lane could miss the ground and fall back to the plan height).
        var probe = new Vector3(sample.x, fallback, sample.z);
        return _bridge.TryProbeWreckGround(probe, 1.5f, 3.5f, out float groundY) ? groundY : fallback;
    }

    private void CompleteRecovery(CarState car, in PoseSnapshot pose) {
        RecoveryTrajectory trajectory = car.Recovery!;
        int lane = car.IncidentLane >= 0 ? car.IncidentLane : pose.LaneId;
        if (lane < 0) {
            AbortRecovery(car, pose.Id, "lost incident lane before rejoin");
            return;
        }
        trajectory.SampleAt(trajectory.TotalDistance, out Vec3 endPosition, out _, out _);
        LaneTable lanes = _world!.Lanes;
        // 用贴地后的真实终点做投影：采样 Y 只是起点/目标之间的插值，实际路面可能有坡度。
        Vec3 endVec = endPosition;
        if (_bridge is not null) {
            // Same as stateGroundY: pass the planned plane and let the explicit up/down extents do the
            // lifting once (the old `endPosition.y + 1.5f` plus `upMeters: 1.5f` probed 3.0 m above).
            var probe = new Vector3(endPosition.x, endPosition.y, endPosition.z);
            if (_bridge.TryProbeWreckGround(probe, 1.5f, 3.5f, out float groundY)) {
                endVec = new Vec3(endPosition.x, groundY, endPosition.z);
            }
        }
        if (!lanes.TryProject(lane, endVec, out float s, out _, out _)) {
            AbortRecovery(car, pose.Id, "end pose does not project onto lane");
            return;
        }
        // 机动开始时已退出物理接管；这里兜底（例如刚起步就被 abort 的路径）。
        if (_bridge!.IsPhysicsOwned(pose.Id)) {
            _bridge.TryExitPhysicsOwned(pose.Id, car.ShellGeneration);
        }
        if (_rejoinCount >= _rejoins.Length) {
            // 请求缓冲已满：不清轨迹、不设 RejoinPending，保持机动完成态，下个 tick 再重发。
            // （旧实现会静默丢弃请求并进入 pending，永远等不到核接受。）
            GD.Print($"TrafficDirector: rejoin buffer full id={pose.Id}; retrying next tick " +
                     $"(capacity={_rejoins.Length})");
            return;
        }
        _rejoins[_rejoinCount++] = new RejoinRequest {
            Id = car.Id,
            LaneId = lane,
            S = s,
            Speed = 0f,
        };
        _renderPool?.ResumeLaneControl(pose.Id, RecoverBlendSeconds);
        car.RejoinPending = true;
        car.RejoinPendingTicks = 0;
        car.RecoveryLane = lane;
        car.RecoveryS = s;
        car.Recovery = null;
        car.RecoveryDistance = 0f;
        car.RecoverySpeed = 0f;
        car.RecoveryBlockedSeconds = 0f;
    }

    private void AbortRecovery(CarState car, int id, string reason) {
        RecoveryBlockedAborts++;
        car.RecoverAttempts++;
        GD.Print($"TrafficDirector: recovery aborted id={id} attempt={car.RecoverAttempts} reason={reason}");
        car.Recovery = null;
        car.RecoveryDistance = 0f;
        car.RecoverySpeed = 0f;
        car.RecoveryBlockedSeconds = 0f;
        // 关键止损：机动前已 TryExitPhysicsOwned（壳回到零重力运动学），中止后若不切回重力接管，
        // 壳会停在原地以最后一条 2 m/s 机动指令的速度"悬浮"，既不停也不掉 —— 永久死锁。
        if (_bridge is not null && !_bridge.IsPhysicsOwned(id)) {
            if (_bridge.TryReenterPhysicsOwned(id, car.ShellGeneration)) {
                GD.Print($"TrafficDirector: recovery abort re-entered physics takeover id={id} " +
                         $"(velocities zeroed, gravity restored)");
            }
        }
    }

    private void FailRecoveryAttempt(CarState car, int id, string reason) {
        RecoveryPlanFailures++;
        car.RecoverAttempts++;
        if (car.RecoverAttempts <= 3 || car.RecoverAttempts % 10 == 0) {
            GD.Print($"TrafficDirector: recovery check failed id={id} attempts={car.RecoverAttempts} reason={reason}");
        }
    }

    private static float HeadingFromForward(Vector3 forward) {
        if (forward.LengthSquared() < 1e-6f) {
            return 0f;
        }
        return Mathf.Atan2(forward.X, forward.Z);
    }

    /// <summary>
    /// 建壳三步（p0-collision task-13 API）：位姿解算（多点地面探测）→ 碰撞体不重叠检查 → 建壳。
    /// 失败只记计数并跳过本 tick（下一 tick 车已驶离，位姿会变），绝不带着穿透/悬空建壳。
    /// 返回 true 表示本 tick 建壳成功（调用方据此跳过同 tick 的车道位姿覆盖）。
    /// </summary>
    private bool AcquireShell(CarState car, in PoseSnapshot pose) {
        if (_bridge is null) {
            return false;
        }
        TrafficModelInfo asset = car.Asset;
        Vector3 position = new(pose.Position.x, pose.Position.y, pose.Position.z);
        Vector3 forward = new(pose.Forward.x, pose.Forward.y, pose.Forward.z);
        Vector3 up = new(pose.Up.x, pose.Up.y, pose.Up.z);
        var desired = new TrafficPoseSnapshot(position, RotationFrom(forward, up).GetRotationQuaternion(),
            forward * pose.Speed, Vector3.Zero);
        TrafficPoseSnapshot resolved = desired;
        if (!_bridge.TryResolveSpawnPose(asset, desired, out resolved, out string resolveReason)) {
            ShellResolveFailures++;
            if (ShellResolveFailures == 1 || ShellResolveFailures % 120 == 0) {
                GD.Print($"TrafficDirector: shell spawn pose unresolved id={pose.Id} {asset.VehicleName} " +
                         $"reason={resolveReason} failures={ShellResolveFailures} " +
                         $"requested=({position.X:F1},{position.Y:F2},{position.Z:F1})");
            }
            resolved = desired;
        } else {
            ShellResolveCount++;
            if (ShellResolveCount == 1) {
                GD.Print($"TrafficDirector: first shell spawn pose resolved id={pose.Id} {asset.VehicleName} " +
                         $"resolved=({resolved.Position.X:F2},{resolved.Position.Y:F3},{resolved.Position.Z:F2})");
            }
        }
        if (!_bridge.IsSpawnPoseClear(asset, resolved, out string clearReason)) {
            ShellUnclearRejects++;
            if (ShellUnclearRejects == 1 || ShellUnclearRejects % 120 == 0) {
                GD.Print($"TrafficDirector: shell spawn pose not clear id={pose.Id} {asset.VehicleName} " +
                         $"reason={clearReason} rejects={ShellUnclearRejects}");
            }
            return false;
        }
        car.ShellGeneration++;
        if (_bridge.SpawnShell(pose.Id, car.ShellGeneration, asset, resolved) is not null) {
            car.HasShell = true;
            car.PrevTargetRotation = resolved.Rotation;
            car.HasPrevTargetRotation = true;
            ShellSpawnTotal++;
            return true;
        }
        return false;
    }

    private void ReleaseShell(CarState car) {
        if (_bridge is null || !car.HasShell) {
            return;
        }
        if (_bridge.DespawnShell(car.Id.Id)) {
            ShellDespawnTotal++;
        }
        car.HasShell = false;
    }

    private void OnShellLatched(TrafficIncidentRequest incident) {
        if (!_cars.TryGetValue(incident.Id, out CarState? car) || car.Released) {
            return;
        }
        if (car.ShellGeneration != incident.Generation) {
            return;
        }
        if (car.Incident) {
            return;
        }
        car.Incident = true;
        TakeoverTotal++;
        AcquireIncidentLease(car, incident.Position);
        _pendingIncidents.Add(new IncidentRequest {
            Id = car.Id,
            ImpactSpeed = incident.LinearVelocity.Length(),
        });
        GD.Print($"TrafficDirector: takeover id={incident.Id} {incident.VehicleName} " +
                 $"frame={incident.Frame} contacts={incident.ContactCount} impulse={incident.Impulse.Length():F1} " +
                 $"speed={incident.LinearVelocity.Length():F2}");
    }

    private void RequestRecycle(int serialId, bool chunkUnload) {
        if (!_cars.TryGetValue(serialId, out CarState? car) || car.Released) {
            return;
        }
        if (chunkUnload) {
            ChunkUnloadRecycles++;
        }
        car.Released = true;
        _despawnQueue.Add(car.Id);
        // 立即释放壳/视觉/区块租约，避免等一个 tick；核的 Retired 事件再兜底一次（幂等）。
        // 事故车的租约必须在这里释放，否则车辆回收后区块会被永久保留（遇到过 early-return 泄漏）。
        ReleaseIncidentLease(car);
        ReleaseShell(car);
        _renderPool?.Release(serialId);
        if (car.Lane >= 0 && LaneOccupants.TryGetValue(car.Lane, out int laneOwner) && laneOwner == car.Id.Id) {
            LaneOccupants.Remove(car.Lane);
        }
        _cars.Remove(serialId);
    }

    private void ReleaseCar(TrafficId id) {
        if (_cars.TryGetValue(id.Id, out CarState? car) && car.Id.Equals(id)) {
            ReleaseIncidentLease(car);
            ReleaseShell(car);
            _renderPool?.Release(id.Id);
            _cars.Remove(id.Id);
            if (car.Lane >= 0 && LaneOccupants.TryGetValue(car.Lane, out int owner) && owner == id.Id) {
                LaneOccupants.Remove(car.Lane);
            }
        }
        RetiredTotal++;
        DespawnRequests = Math.Max(DespawnRequests, 0);
    }

    /// <summary>
    /// Dynamic OBB spacing check: two bodies clash when their centre distance projected on the candidate's
    /// forward is below <c>(lenA + lenB)/2 + 0.35 m</c> and the lateral distance is below
    /// <c>(widA + widB)/2 + 0.15 m</c>. The old fixed 6.5 m / 2.4 m pair was too short for 9 m vans and too
    /// conservative for 4 m sedans.
    /// </summary>
    private bool IsSpawnSpacingClear(Vector3 point, int lane, Vec3 laneFrameForward, float lengthA, float widthA,
        float longitudinalPadding = SpawnLongitudinalPadding) {
        Vector3 forward = new(laneFrameForward.x, laneFrameForward.y, laneFrameForward.z);
        if (forward.LengthSquared() < 1e-6f) {
            return true;
        }
        forward = forward.Normalized();
        return IsSpacingClearAgainstCars(point, forward, -1, lengthA, widthA, longitudinalPadding);
    }

    /// <summary>Given a body centre/heading, check dynamic OBB spacing against every live car except <paramref name="excludeSerial"/>.</summary>
    private bool IsSpacingClearAgainstCars(Vector3 point, Vector3 forward, int excludeSerial,
        float lengthA, float widthA, float longitudinalPadding = SpawnLongitudinalPadding) {
        TrafficWorld world = _world;
        if (world is null) {
            return true;
        }
        lengthA = Mathf.Max(1f, lengthA);
        widthA = Mathf.Max(0.5f, widthA);
        foreach (KeyValuePair<int, CarState> pair in _cars) {
            if (pair.Key == excludeSerial || pair.Value.Released) {
                continue;
            }
            if (!world.TryGetPose(pair.Value.Id, out PoseSnapshot pose)) {
                continue;
            }
            float lengthB = Mathf.Max(1f, pair.Value.Asset.BodySize.Z);
            float widthB = Mathf.Max(0.5f, pair.Value.Asset.BodySize.X);
            float minLong = (lengthA + lengthB) * 0.5f + longitudinalPadding;
            float minLat = (widthA + widthB) * 0.5f + SpawnLateralPadding;
            var other = new Vector3(pose.Position.x, pose.Position.y, pose.Position.z);
            Vector3 delta = other - point;
            float along = delta.Dot(forward);
            float lateral = (delta - forward * along).Length();
            if (Mathf.Abs(along) < minLong && lateral < minLat) {
                return false;
            }
        }
        return true;
    }

    /// <summary>事故车持有的区块保留租约：让物理壳所在区块在流式加载中不被卸载。</summary>
    private void AcquireIncidentLease(CarState car, Vector3 position) {
        if (_chunks is null || car.Lease is not null) {
            return;
        }
        const float half = 16f;
        var bounds = new Aabb(
            position - new Vector3(half, half, half),
            new Vector3(half * 2f, half * 2f, half * 2f));
        try {
            car.Lease = _chunks.AcquirePhysicsRegion($"traffic:incident:{car.Id.Id}", bounds);
            car.LeaseCenter = position;
            IncidentLeasesAcquired++;
        } catch (Exception e) {
            GD.PushWarning($"TrafficDirector: incident lease for #{car.Id.Id} failed: {e.Message}");
        }
    }

    /// <summary>Release + re-acquire the wreck's chunk-retention lease around its current position.</summary>
    private void RefreshIncidentLease(CarState car, Vector3 position) {
        ReleaseIncidentLease(car);
        AcquireIncidentLease(car, position);
    }

    /// <summary>
    /// World-space centre of the physics shell box of a live car. Used by the integration test to prove the
    /// PMC collision box and the rendered body AABB describe the same car (the old Y-π mirror put them
    /// 180° apart while every other assertion still passed).
    /// </summary>
    public bool TryGetCarShellBoxCenter(int serialId, out Vector3 center) {
        center = default;
        if (_bridge is null || !_cars.TryGetValue(serialId, out CarState? car)) {
            return false;
        }
        TrafficPhysicsShell? shell = _bridge.GetShellBody(serialId);
        if (shell is null || !IsInstanceValid(shell)) {
            return false;
        }
        center = shell.GlobalTransform * car.Asset.CollisionShellCenter;
        return true;
    }

    /// <summary>World-space centre of the rendered body AABB (model-space AABB through the visual root).</summary>
    public bool TryGetCarVisualBodyCenter(int serialId, out Vector3 center) {
        center = default;
        return _renderPool is not null && _renderPool.TryGetVisualBodyCenter(serialId, out center);
    }

    private void ReleaseIncidentLease(CarState car) {
        if (car.Lease is null) {
            return;
        }
        car.Lease.Dispose();
        car.Lease = null;
        IncidentLeasesReleased++;
    }

    // ------------------------------------------------------------------ spawning

    private void TrySpawn(Vector3 player, float dt) {
        if (!SpawnEnabled || _world is null || _spawnLanes.Length == 0) {
            return;
        }
        int budget = Math.Max(1, SpawnsPerTick);
        int live = _world.VehicleCount;
        // 生成带：玩家在路网上用配置的 [SpawnMin,SpawnMax]；玩家离开车道图覆盖范围时
        // 放宽到 OffGraphSpawnBandRadius，否则锚点周围的那几条短车道很快被占满 → 车流清零。
        _bandMin = Mathf.Max(20f, SpawnMinDistance);
        _bandMax = Mathf.Max(_bandMin + 20f, SpawnMaxDistance);
        if (!_playerOnRoadThisTick) {
            _bandMax = Mathf.Max(_bandMax, OffGraphSpawnBandRadius);
        }
        while (budget-- > 0 && live < MaxVehicles) {
            TrafficModelInfo asset = PickAsset();
            float length = Mathf.Max(2.5f, asset.BodySize.Z);
            float width = Mathf.Max(1.2f, asset.BodySize.X);
            float height = Mathf.Max(0.9f, asset.BodySize.Y);
            if (!TryPickSpawnPose(player, length, width, out int lane, out float s, out Vector3 point)) {
                SpawnPickFails++;
                if (SpawnPickFails % 240 == 1 && _laneGraph is not null) {
                    int nearest = FindNearestLaneForAnchor(new Vec3(player.X, player.Y, player.Z), 4000f);
                    GD.Print($"TrafficDirector: spawn pick stuck player=({player.X:F1},{player.Y:F1}," +
                             $"{player.Z:F1}) nearestLaneId={nearest} live={live} max={MaxVehicles}");
                }
                continue;
            }
            // 每 lane 最多生成 1 辆（后车驶入不算），避免同一车道叠点。
            if (LaneOccupants.ContainsKey(lane)) {
                SpawnRejectsLaneOccupied++;
                continue;
            }
            if (_chunks is not null) {
                var bounds = new Aabb(point - new Vector3(4f, 3f, 8f), new Vector3(8f, 6f, 16f));
                if (!_chunks.IsCollisionReady(bounds)) {
                    SpawnRejectsChunk++;
                    continue;
                }
            }
            float speedLimit = _world.Lanes.LaneSpeedLimit[lane];
            float speed = Mathf.Min(Mathf.Max(2f, asset.Speed), speedLimit) * 0.9f;
            // OBB 间距：与已有车按动态车长/车宽判冲突（见 IsSpacingClearAgainstCars）。
            // TryGetFrame 的第 4 个参数是前向向量；这里曾误把第 3 个参数（位置）当方向传给间距检查。
            Vec3 spawnForward = default;
            _world.Lanes.TryGetFrame(lane, s, out _, out spawnForward);
            if (!IsSpawnSpacingClear(point, lane, spawnForward, length, width, SpawnCoreGapPadding)) {
                SpawnRejectsSpacing++;
                continue;
            }
            var request = SpawnRequest.Create(lane, s, speed);
            request.Length = length;
            request.Width = width;
            request.Height = height;
            request.AllowVisible = false;
            request.DesiredSpeedFactor = 1f;
            int serial = _world.Spawn(request);
            if (serial < 0) {
                if (serial == -4) {
                    SpawnRejectsVisible++;
                } else if (serial == -3) {
                    SpawnRejectsNoSpace++;
                }
                continue;
            }
            if (!RegisterSpawnedCar(serial, asset, lane)) {
                continue;
            }
            live++;
        }
    }

    /// <summary>
    /// Adopts a serial already spawned in the core world (Directed car state + lane bookkeeping + render
    /// visual). Shared by the production spawner and the deterministic scene-test hook
    /// <see cref="SpawnCarAt"/>.
    /// </summary>
    private bool RegisterSpawnedCar(int serial, TrafficModelInfo asset, int lane) {
        if (_world is null || !_world.TryGetId(serial, out TrafficId id)
            || !_world.TryGetPose(id, out PoseSnapshot pose)) {
            return false;
        }
        var car = new CarState { Id = id, Asset = asset, Lane = lane };
        _cars[serial] = car;
        LaneOccupants[lane] = serial;
        SpawnedTotal++;
        Vector3 position = new(pose.Position.x, pose.Position.y, pose.Position.z);
        Vector3 forward = new(pose.Forward.x, pose.Forward.y, pose.Forward.z);
        Vector3 up = new(pose.Up.x, pose.Up.y, pose.Up.z);
        _renderPool?.Acquire(serial, asset, new Transform3D(RotationFrom(forward, up), position));
        return true;
    }

    /// <summary>
    /// 场景自检专用：在指定 lane/s 确定性生成一辆 Director 管理的车（绕过生成带/视距/间距规则）。
    /// 生产生成永远走 <see cref="TrySpawn"/>；这里只用于红灯队列/卡死回收等需要固定位置的场景测试。
    /// 返回 serial id，失败为负的 <see cref="TrafficWorld.Spawn"/> 拒绝码。
    /// </summary>
    public int SpawnCarAt(int lane, float s, float speed, float length = 0f, float width = 0f,
        float height = 0f) {
        if (_world is null || _spawnLanes.Length == 0) {
            return -1;
        }
        TrafficModelInfo asset = PickAsset();
        var request = SpawnRequest.Create(lane, s, speed);
        request.Length = length > 0f ? length : Mathf.Max(2.5f, asset.BodySize.Z);
        request.Width = width > 0f ? width : Mathf.Max(1.2f, asset.BodySize.X);
        request.Height = height > 0f ? height : Mathf.Max(0.9f, asset.BodySize.Y);
        request.AllowVisible = true;
        request.SkipGapCheck = true;
        int serial = _world.Spawn(request);
        if (serial < 0) {
            return serial;
        }
        return RegisterSpawnedCar(serial, asset, lane) ? serial : -2;
    }

    /// <summary>
    /// 场景自检专用：把一个固定障碍（例如卡死对照用的静止车体）追加到每 tick 的障碍输入。
    /// 传入 <see cref="ObstacleSnapshot.Create"/> 生成的快照；<see cref="ClearTestObstacle"/> 移除。
    /// </summary>
    public void SetTestObstacle(in ObstacleSnapshot obstacle) {
        _testObstacle = obstacle;
        _hasTestObstacle = true;
    }

    public void ClearTestObstacle() {
        _hasTestObstacle = false;
    }

    /// <summary>
    /// 从玩家所在车道沿后继链向前走（最多 8 段 / 覆盖数百米），在 [SpawnMin,SpawnMax] 环带里取点。
    /// 玩家始终在一条可行驶路上，因此这条链一定存在，生成点也一定落在玩家要开的路上；
    /// 相比"环带随机探点 + 最近车道 35 m"的写法，在桥梁/高架/稀疏路网不会因四周无路而完全饿死。
    /// </summary>
    private bool TryPickLaneAheadOfPlayer(Vector3 player, float min, float max, float lengthA, float widthA,
        out int lane, out float s, out Vector3 point) {
        lane = -1;
        s = 0f;
        point = default;
        var playerVec = new Vec3(player.X, player.Y, player.Z);
        int current = _laneGraph is null ? -1 : FindNearestLaneForAnchor(playerVec, 60f);
        if (current < 0) {
            SpawnPickNoLane++;
            return false;
        }
        LaneTable lanes = _world!.Lanes;
        float targetRadius = (min + max) * 0.5f;
        for (int depth = 0; depth < 8 && current >= 0; depth++) {
            if (IsSpawnLane(current)
                && TryPickLanePointInBand(current, player, targetRadius, out float candidateS, out Vector3 candidatePoint)
                && TryAcceptSpawnCandidate(current, candidateS, candidatePoint, lengthA, widthA)) {
                lane = current;
                s = candidateS;
                point = candidatePoint;
                return true;
            }
            int succCount = lanes.SuccCount[current];
            if (succCount <= 0) {
                break;
            }
            current = lanes.Succ(current, _random.Next(succCount));
        }
        return false;
    }

    /// <summary>
    /// 候选点验收：每 lane 最多 1 辆 + 与已有车的纵向 ≥6.5 m / 横向 ≥2.4 m。
    /// 放在拾取循环内部，被拒后才继续找下一个候选（否则同一 lane/同一点会被反复拾取，
    /// 生成预算全花在"被占"上，车流永远铺不满）。
    /// </summary>
    private bool TryAcceptSpawnCandidate(int lane, float s, Vector3 point, float lengthA, float widthA) {
        if (LaneOccupants.ContainsKey(lane)) {
            SpawnRejectsLaneOccupied++;
            return false;
        }
        Vec3 forward = default;
        // 第 4 个参数才是前向向量（第 3 个是帧位置）；旧写法把位置当方向算 OBB 间距。
        if (_world!.Lanes.TryGetFrame(lane, s, out _, out Vec3 laneForward)) {
            forward = laneForward;
        }
        if (!IsSpawnSpacingClear(point, lane, forward, lengthA, widthA, SpawnCoreGapPadding)) {
            SpawnRejectsSpacing++;
            return false;
        }
        if (CellLimit > 0 && CellSizeMeters > 1f && CountCarsInCell(point) >= CellLimit) {
            SpawnRejectsCellLimit++;
            return false;
        }
        return true;
    }

    /// <summary>落在同一 <see cref="CellSizeMeters"/> 网格里的存活车数（密度上限用；活动车上限 500 内直遍历即可）。</summary>
    private int CountCarsInCell(Vector3 point) {
        int cx = Mathf.FloorToInt(point.X / CellSizeMeters);
        int cz = Mathf.FloorToInt(point.Z / CellSizeMeters);
        int count = 0;
        foreach (KeyValuePair<int, CarState> pair in _cars) {
            if (pair.Value.Released || !_world!.TryGetPose(pair.Value.Id, out PoseSnapshot pose)) {
                continue;
            }
            if (Mathf.FloorToInt(pose.Position.x / CellSizeMeters) == cx
                && Mathf.FloorToInt(pose.Position.z / CellSizeMeters) == cz) {
                count++;
            }
        }
        return count;
    }

    private bool TryPickSpawnPose(Vector3 player, float lengthA, float widthA, out int lane, out float s,
        out Vector3 point) {
        lane = -1;
        s = 0f;
        point = default;
        float min = _bandMin;
        float max = _bandMax;
        // 生成带以"玩家在路网上的最后位置"为准：玩家开出车道图覆盖范围时不至于把车流清空。
        Vector3 center = SpawnBandCenter(player);
        // 真实地图首选：沿玩家所在车道的后继链取点。环带探点在桥/高架/稀疏路网会大面积失败
        // （玩家四周 120–280 m 内只有脚下这一条路），回收后车流补不回来。
        if (_laneGraph is not null && TryPickLaneAheadOfPlayer(center, min, max, lengthA, widthA, out lane, out s, out point)) {
            return true;
        }
        for (int attempt = 0; attempt < 24; attempt++) {
            int candidate;
            if (_laneGraph is not null) {
                // 真实地图：在玩家周围的环带里随机采点，用车道空间索引找最近车道，
                // 再在该车道的采样里挑"与玩家 XZ 距离落在生成带内"的点。
                // （直接沿整条车道随机取 s 会把点甩到几百米外，长车道上几乎必然被带外拒绝。）
                float angle = (float)(_random.NextDouble() * Math.PI * 2.0);
                float radius = min + (float)_random.NextDouble() * (max - min);
                var probe = new Vec3(center.X + Mathf.Cos(angle) * radius, center.Y,
                    center.Z + Mathf.Sin(angle) * radius);
                candidate = FindNearestLaneForAnchor(probe, 35f);
                if (candidate < 0) {
                    SpawnPickNoLane++;
                    continue;
                }
                if (!IsSpawnLane(candidate)) {
                    SpawnPickLaneRejected++;
                    continue;
                }
                if (!TryPickLanePointInBand(candidate, center, radius, out s, out point)) {
                    SpawnPickBandFails++;
                    continue;
                }
                if (!TryAcceptSpawnCandidate(candidate, s, point, lengthA, widthA)) {
                    continue;
                }
                lane = candidate;
                return true;
            }
            candidate = _spawnLanes[_random.Next(_spawnLanes.Length)];
            if (candidate < 0 || !IsSpawnLane(candidate)) {
                continue;
            }
            float laneLength = _world!.Lanes.LaneLength[candidate];
            float centre = 6f + (float)_random.NextDouble() * Mathf.Max(1f, laneLength - 12f);
            if (!_world.Lanes.TryGetFrame(candidate, centre, out Vec3 framePosition, out _)) {
                continue;
            }
            var world = new Vector3(framePosition.x, framePosition.y, framePosition.z);
            float distance = XzDistance(world, center);
            if (distance < min || distance > max) {
                continue;
            }
            if (!TryAcceptSpawnCandidate(candidate, centre, world, lengthA, widthA)) {
                continue;
            }
            lane = candidate;
            s = centre;
            point = world;
            return true;
        }

        if (_laneGraph is not null) {
            // 回退：稀疏路网（或玩家离路较远）时，环带里的随机点常常离任何车道都 >35 m。
            // 直接随机抽可用车道，再在它的采样里找落在生成带内的点。
            for (int attempt = 0; attempt < 64; attempt++) {
                int candidate = _spawnLanes[_random.Next(_spawnLanes.Length)];
                if (!TryPickLanePointInBand(candidate, center, (min + max) * 0.5f, out s, out point)) {
                    continue;
                }
                if (!TryAcceptSpawnCandidate(candidate, s, point, lengthA, widthA)) {
                    continue;
                }
                lane = candidate;
                return true;
            }
        }
        return false;
    }

    /// <summary>在指定车道的采样点里找与参考点 XZ 距离落在生成带 [<see cref="_bandMin"/>,<see cref="_bandMax"/>]
    /// 且最接近目标半径的点。</summary>
    private bool TryPickLanePointInBand(int lane, Vector3 player, float targetRadius, out float s, out Vector3 point) {
        s = 0f;
        point = default;
        LaneTable lanes = _world!.Lanes;
        int start = lanes.LaneSampleStart[lane];
        int count = lanes.LaneSampleCount[lane];
        float min = _bandMin;
        float max = _bandMax;
        float bestScore = float.MaxValue;
        bool found = false;
        for (int i = 0; i < count; i++) {
            int sample = start + i;
            Vec3 p = lanes.SamplePosition[sample];
            var world = new Vector3(p.x, p.y, p.z);
            float distance = XzDistance(world, player);
            if (distance < min || distance > max) {
                continue;
            }
            float score = Mathf.Abs(distance - targetRadius);
            if (score < bestScore) {
                bestScore = score;
                found = true;
                s = lanes.SampleS[sample];
                point = world;
            }
        }
        return found;
    }

    private bool IsSpawnLane(int lane) {
        if (lane < 0 || lane >= _world!.Lanes.LaneCount) {
            return false;
        }
        LaneTable lanes = _world!.Lanes;
        return lanes.LaneUsable[lane] && !lanes.LaneAiForbidden[lane]
               && lanes.LaneLength[lane] > 20f && lanes.LaneJunction[lane] < 0;
    }

    // ------------------------------------------------------------------ utilities

    /// <summary>
    /// 由核心前向/上向量构造 Godot 基：局部 **-Z** = 前进方向（与 SCS 模型 -Z 车头一致，故渲染池默认不额外旋转）。
    /// </summary>
    public static Basis BasisFrom(in PoseSnapshot pose) {
        Vector3 forward = new(pose.Forward.x, pose.Forward.y, pose.Forward.z);
        Vector3 up = new(pose.Up.x, pose.Up.y, pose.Up.z);
        return BasisFrom(forward, up);
    }

    public static Basis BasisFrom(Vector3 forward, Vector3 up) {
        Vector3 f = forward.Normalized();
        Vector3 u = up.Normalized();
        if (f.LengthSquared() < 0.5f) {
            f = Vector3.Forward;
        }
        if (u.LengthSquared() < 0.5f) {
            u = Vector3.Up;
        }
        return new Basis(f.Cross(u).Normalized(), u, -f);
    }

    private static Basis RotationFrom(Vector3 forward, Vector3 up) => BasisFrom(forward, up);

    /// <summary>
    /// Shortest-arc angular velocity (world, rad/s) that rotates <paramref name="from"/> to
    /// <paramref name="to"/> over <paramref name="dt"/>. The shell writes this into Jolt so a 30 Hz
    /// target still carries a physically consistent angular velocity at 60/120 Hz.
    /// </summary>
    private static Vector3 ShortestAngularVelocity(Quaternion from, Quaternion to, float dt) {
        if (!(dt > 1e-6f)) {
            return Vector3.Zero;
        }
        if (from.Dot(to) < 0f) {
            to = new Quaternion(-to.X, -to.Y, -to.Z, -to.W);
        }
        // World-space delta: Godot/quaternion multiplication applies the right operand first, so
        // `from.Inverse() * to` described the rotation in the body frame and wrote a body-axis angular
        // velocity into Jolt (which expects world axes). `to * from.Inverse()` is the world increment.
        Quaternion delta = to * from.Inverse();
        float w = Mathf.Clamp(delta.W, -1f, 1f);
        float angle = 2f * Mathf.Acos(w);
        float sinHalf = Mathf.Sqrt(Mathf.Max(0f, 1f - w * w));
        if (angle < 1e-5f || sinHalf < 1e-5f) {
            return Vector3.Zero;
        }
        var axis = new Vector3(delta.X / sinHalf, delta.Y / sinHalf, delta.Z / sinHalf);
        if (!axis.IsFinite()) {
            return Vector3.Zero;
        }
        return axis * (angle / dt);
    }

    /// <summary>四元数→基（Godot C# 没有 <c>Basis(Quaternion)</c> 构造，这里显式转）。</summary>
    public static Basis QuaternionToBasis(Quaternion q) {
        q = q.Normalized();
        float x = q.X;
        float y = q.Y;
        float z = q.Z;
        float w = q.W;
        float xx = x * x;
        float yy = y * y;
        float zz = z * z;
        float xy = x * y;
        float xz = x * z;
        float yz = y * z;
        float wx = w * x;
        float wy = w * y;
        float wz = w * z;
        var xAxis = new Vector3(1f - 2f * (yy + zz), 2f * (xy + wz), 2f * (xz - wy));
        var yAxis = new Vector3(2f * (xy - wz), 1f - 2f * (xx + zz), 2f * (yz + wx));
        var zAxis = new Vector3(2f * (xz + wy), 2f * (yz - wx), 1f - 2f * (xx + yy));
        return new Basis(xAxis, yAxis, zAxis);
    }

    public static float XzDistance(Vector3 a, Vector3 b) {
        float dx = a.X - b.X;
        float dz = a.Z - b.Z;
        return Mathf.Sqrt(dx * dx + dz * dz);
    }

    /// <summary>最近 <see cref="TrafficWorld.Tick"/> 的 p95（毫秒）。样本不足时返回最大值。</summary>
    public float GetTickP95Ms() {
        if (_tickMsCount == 0) {
            return 0f;
        }
        var copy = new float[_tickMsCount];
        Array.Copy(_tickMsRing, copy, _tickMsCount);
        Array.Sort(copy);
        int index = Mathf.Clamp(Mathf.CeilToInt(copy.Length * 0.95f) - 1, 0, copy.Length - 1);
        return copy[index];
    }

    public float GetTickMeanMs() {
        if (_tickMsCount == 0) {
            return 0f;
        }
        float sum = 0f;
        for (int i = 0; i < _tickMsCount; i++) {
            sum += _tickMsRing[i];
        }
        return sum / _tickMsCount;
    }

    /// <summary>清空所有车（测试收尾/场景切换）：请求核回收全部实体并释放壳与渲染节点。</summary>
    public void DespawnAllVehicles() {
        _carScratch.Clear();
        foreach (KeyValuePair<int, CarState> pair in _cars) {
            _carScratch.Add(pair.Key);
        }
        for (int i = 0; i < _carScratch.Count; i++) {
            RequestRecycle(_carScratch[i], chunkUnload: false);
        }
    }

    /// <summary>
    /// Debug/self-test isolation: recycle every live car except <paramref name="keepSerialId"/>. Used to
    /// make a staged recovery scenario deterministic (a shove must not knock an innocent neighbour into a
    /// second incident that then blocks the target's manoeuvre).
    /// </summary>
    public void DespawnVehiclesExcept(int keepSerialId) {
        _carScratch.Clear();
        foreach (KeyValuePair<int, CarState> pair in _cars) {
            if (pair.Key != keepSerialId) {
                _carScratch.Add(pair.Key);
            }
        }
        for (int i = 0; i < _carScratch.Count; i++) {
            RequestRecycle(_carScratch[i], chunkUnload: false);
        }
    }

    /// <summary>完全关闭：解绑事件、释放所有壳/渲染节点、置空核引用。</summary>
    public void Shutdown() {
        if (_shutdown) {
            return;
        }
        _shutdown = true;
        SetProcess(false);
        if (_chunks is not null && IsInstanceValid(_chunks)) {
            _chunks.ChunkBeforeUnload -= OnChunkBeforeUnload;
        }
        if (_bridge is not null) {
            _bridge.ShellLatched -= OnShellLatched;
            _bridge.DespawnAll();
        }
        _renderPool?.Clear();
        // Incident wrecks may still hold a physics-region lease. Release every one before dropping the car
        // table, otherwise Shutdown leaks the lease (the chunk stays pinned for the rest of the session).
        foreach (KeyValuePair<int, CarState> pair in _cars) {
            ReleaseIncidentLease(pair.Value);
        }
        _cars.Clear();
        _despawnQueue.Clear();
        _pendingIncidents.Clear();
        _world = null;
    }

    public void FillLiveCarIds(List<int> destination) {
        destination.Clear();
        foreach (KeyValuePair<int, CarState> pair in _cars) {
            destination.Add(pair.Key);
        }
        destination.Sort();
    }

    public bool TryGetCarInfo(int serialId, out string vehicleName, out bool incident, out bool hasShell) {
        vehicleName = "";
        incident = false;
        hasShell = false;
        if (!_cars.TryGetValue(serialId, out CarState? car)) {
            return false;
        }
        vehicleName = car.Asset.VehicleName;
        incident = car.Incident;
        hasShell = car.HasShell;
        return true;
    }

    /// <summary>当前视觉位姿（诊断/事故测试定位用）。</summary>
    public bool TryGetCarPose(int serialId, out Vector3 position, out Vector3 forward) {
        position = Vector3.Zero;
        forward = Vector3.Forward;
        if (_renderPool is null || !_cars.ContainsKey(serialId)) {
            return false;
        }
        if (_renderPool.GetVisualTransform(serialId) is not { } transform) {
            return false;
        }
        position = transform.Origin;
        forward = -transform.Basis.Z;
        return true;
    }

    /// <summary>车道语义的位姿（核心仿真侧）：位置 / 前向 / 上向 / 所在 lane（用于 yaw 硬断言）。</summary>
    public bool TryGetCarLanePose(int serialId, out Vector3 position, out Vector3 forward, out Vector3 up,
        out int laneId, out float speed) {
        position = Vector3.Zero;
        forward = Vector3.Forward;
        up = Vector3.Up;
        laneId = -1;
        speed = 0f;
        if (_world is null || !_cars.TryGetValue(serialId, out CarState? car)) {
            return false;
        }
        if (!_world.TryGetPose(car.Id, out PoseSnapshot pose)) {
            return false;
        }
        position = new Vector3(pose.Position.x, pose.Position.y, pose.Position.z);
        forward = new Vector3(pose.Forward.x, pose.Forward.y, pose.Forward.z);
        up = new Vector3(pose.Up.x, pose.Up.y, pose.Up.z);
        laneId = pose.LaneId;
        speed = pose.Speed;
        return true;
    }

    /// <summary>渲染节点（根 + 车体）基，用于把"实际画出来的车头朝向"与 lane 前向对比。</summary>
    public bool TryGetCarVisualBases(int serialId, out Basis rootBasis, out Basis bodyBasis) {
        rootBasis = Basis.Identity;
        bodyBasis = Basis.Identity;
        return _renderPool is not null && _cars.ContainsKey(serialId)
            && _renderPool.TryGetVisualBases(serialId, out rootBasis, out bodyBasis);
    }

    public int IncidentCarCount {
        get {
            int count = 0;
            foreach (KeyValuePair<int, CarState> pair in _cars) {
                if (pair.Value.Incident) {
                    count++;
                }
            }
            return count;
        }
    }

    public string Describe() {
        string pool = _renderPool?.Describe() ?? "renderPool=none";
        string bridge = _bridge is null
            ? "bridge=none"
            : $"bridge(spawned={_bridge.SpawnedShellCount} live={_bridge.LiveRigidBodyCount} " +
              $"cmd={_bridge.AcceptedCommandCount}/{_bridge.RejectedOwnedCommandCount} " +
              $"takeovers={_bridge.IncidentCount})";
        return $"director vehicles={VehicleCount} active={ActiveVehicleCount} incidents={IncidentCarCount} " +
               $"spawned={SpawnedTotal} retired={RetiredTotal} takeovers={TakeoverTotal} " +
               $"spawnRejects(noSpace={SpawnRejectsNoSpace} visible={SpawnRejectsVisible} " +
               $"chunk={SpawnRejectsChunk} pick={SpawnPickFails} laneOccupied={SpawnRejectsLaneOccupied} " +
               $"spacing={SpawnRejectsSpacing} cellLimit={SpawnRejectsCellLimit} " +
               $"pickDetail(noLane={SpawnPickNoLane} laneRej={SpawnPickLaneRejected} band={SpawnPickBandFails})) " +
               $"lanes(component={SpawnLaneComponentSize}/{SpawnLaneComponentCount} occupants={LaneOccupantCount} " +
               $"overlapSkips={OverlapCommandSkips} offGraphTicks={PlayerOffGraphTicks}) " +
               $"greenDenials(conflict={_world!.LastStats.JunctionGreenConflictDenials} " +
               $"busy={_world.LastStats.JunctionGreenBusyDenials} exit={_world.LastStats.JunctionGreenExitDenials} " +
               $"unknown={_world.LastStats.JunctionGreenUnknownOccupantDenials} " +
               $"denials={_world.LastStats.JunctionDenials}) " +
               $"incidentLeases(acquired={IncidentLeasesAcquired} released={IncidentLeasesReleased} " +
               $"active={ActiveIncidentLeaseCount} retainedChunks={(_chunks is null ? "none" : _chunks.RetainedChunkCount)}) " +
               $"shellSpawn(resolve={ShellResolveCount} resolveFail={ShellResolveFailures} " +
               $"unclear={ShellUnclearRejects} ok={ShellSpawnTotal}) " +
               $"ticks={TickCount} tickMs(mean/p95/last)={GetTickMeanMs():F3}/{GetTickP95Ms():F3}/{LastTickMs:F3} " +
               $"{bridge} {pool}";
    }
}
