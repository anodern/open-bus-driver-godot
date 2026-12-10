using System;
using BusDriver.Core.traffic.graph;
using BusDriver.Core.traffic.jobs;

namespace BusDriver.Core.traffic.simulation;

/// <summary>
/// Engine-agnostic AI traffic core. One instance owns one lane graph version, one vehicle table and a
/// double-buffered pose snapshot. All state lives in flat arrays (SoA); a tick performs:
///
/// A. structure commit (incidents latch, despawns, pending spawns)
/// B. occupancy build (vehicle bodies + projected obstacle intervals, per-lane sorted CSR)
/// C. intent selection + per-junction request registration
/// D. junction arbitration (deterministic grant order, one holder per junction)
/// E. perception + IDM / barrier decision per vehicle (range-parallel capable, disjoint slot writes)
/// F. conservative safety commit (per lane, front to back, downstream lanes first)
/// G. sink recycling + pose snapshot publish (double buffered, epoch tagged)
///
/// Determinism: the same graph, tick inputs and seed produce identical state and identical event
/// order sequentially and with any number of workers. There is no shared RNG, no dictionary
/// iteration in decision order and no thread-id dependence.
///
/// Thread ownership: <see cref="Tick"/> and every mutating API run on the simulation thread only
/// (the Godot main thread in P4). <see cref="Poses"/> may be read on that same thread; the bridge
/// copies what it needs before the next tick. No locks are taken inside a tick.
/// </summary>
public sealed class TrafficWorld {
    private const float FixedDt = 1f / 30f;

    private readonly TrafficSimSettings _settings;
    private readonly LaneTable _lanes;
    private readonly VehicleStore _vehicles;
    private readonly LaneOccupancy _occupancy;
    /// <summary>Separate snapshot for <see cref="AuditOverlaps"/> so diagnostics never clobber the live occupancy.</summary>
    private readonly LaneOccupancy _auditOccupancy;
    private readonly ObstacleProjector _projector;
    private readonly JunctionArbiter _arbiter;
    private readonly ITrafficJobExecutor _executor;
    private readonly DecisionBody _decisionBody;
    private readonly IntentBody _intentBody;
    private readonly PublishBody _publishBody;

    private TrafficEvent[] _events;
    private int _eventCount;

    private PoseSnapshot[] _posesA;
    private PoseSnapshot[] _posesB;
    private PoseSnapshot[] _poseBuffer;
    private int _poseCount;
    private int _publishEpoch;
    private bool _hasPublished;

    // Commit scratch.
    private readonly int[] _bucketStart;
    private readonly int[] _bucketCount;
    private readonly int[] _bucketCursor;
    private readonly int[] _bucketSlots;
    private readonly float[] _limit;
    /// <summary>Lanes whose <see cref="_limit"/> entry was painted in the current/previous tick (dirty reset).</summary>
    private readonly int[] _dirtyStamp;
    private readonly List<int> _dirtyLanes = new();
    private readonly List<int> _bucketLanes = new();
    private int _dirtyStampValue = 1;

    // Red-light queue propagation scratch (capacity-sized, zero allocation per tick).
    private readonly byte[] _queueState;
    private readonly int[] _queueLeaderSlot;
    private readonly int[] _queuePath;
    /// <summary>Follower speed below which a blocked vehicle can inherit the stop-line wait flag.</summary>
    private const float SignalQueueSlowSpeed = 0.5f;
    private PoseSnapshot[] _publishTarget = Array.Empty<PoseSnapshot>();
    private int _intentTick;

    private TrafficTickStats _stats;
    private TrafficTickOutput _output;
    private TrafficStageTimes _times;
    private int _tickCounter;
    private int _committedCount;
    private float _lastStep = FixedDt;
    private Vec3 _playerPosition = new(0f, 0f, -1000000f);
    private float _viewDistance;
    private int _worldEpoch;
    private int _pendingSpawns;

    private TrafficId[] _pendingDespawns;
    private int _pendingDespawnCount;

    public TrafficWorld(ITrafficGraphSource source, TrafficSimSettings settings, ITrafficJobExecutor? executor = null) {
        if (source is null) {
            throw new ArgumentNullException(nameof(source));
        }
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _lanes = LaneTable.Build(source);
        _vehicles = new VehicleStore(Math.Max(1, settings.MaxVehicles));
        _occupancy = new LaneOccupancy(_lanes, settings);
        _auditOccupancy = new LaneOccupancy(_lanes, settings);
        _projector = new ObstacleProjector(_lanes, settings);
        _arbiter = new JunctionArbiter(_lanes, settings);
        _executor = executor ?? TrafficJobExecutors.Create(settings.Workers, settings.MinVehiclesForParallel);
        _decisionBody = new DecisionBody(this);
        _intentBody = new IntentBody(this);
        _publishBody = new PublishBody(this);

        // Sizing note: events/pending despawns are per-tick bounded by the vehicle capacity, so
        // preallocating them here keeps spawn/despawn churn at 0 B/tick in steady state.
        _events = new TrafficEvent[Math.Max(256, settings.MaxVehicles + 64)];
        _posesA = new PoseSnapshot[Math.Max(1, settings.MaxVehicles)];
        _posesB = new PoseSnapshot[Math.Max(1, settings.MaxVehicles)];
        _poseBuffer = _posesA;

        int laneCount = _lanes.LaneCount;
        _bucketStart = new int[laneCount + 1];
        _bucketCount = new int[laneCount];
        _bucketCursor = new int[laneCount];
        _bucketSlots = new int[Math.Max(1, settings.MaxVehicles)];
        _limit = new float[laneCount];
        // A freshly allocated array is 0, which would read as a hard "no advance" barrier. Every lane starts
        // unpainted (no accepted tail) and is reset back to this sentinel after each commit's dirty pass.
        Array.Fill(_limit, float.PositiveInfinity);
        _dirtyStamp = new int[laneCount];
        _queueState = new byte[Math.Max(1, settings.MaxVehicles)];
        _queueLeaderSlot = new int[Math.Max(1, settings.MaxVehicles)];
        _queuePath = new int[Math.Max(1, settings.MaxVehicles)];


        _pendingDespawns = new TrafficId[Math.Max(64, Math.Min(settings.MaxVehicles + 64, 8192))];
        _viewDistance = settings.ViewDistance;
    }

    /// <summary>
    /// Convenience overload for the baked graph: snapshots the graph into flat arrays through
    /// <see cref="TrafficLaneGraphSource"/>. The source keeps <see cref="ITrafficGraphSource.Version"/> equal
    /// to <see cref="graph.Version"/> so stale tick inputs are rejected.
    /// </summary>
    public TrafficWorld(TrafficLaneGraph graph, TrafficSimSettings settings, ITrafficJobExecutor? executor = null)
        : this(new TrafficLaneGraphSource(graph), settings, executor) {
    }

    public LaneTable Lanes => _lanes;

    public VehicleStore Vehicles => _vehicles;

    public int GraphVersion => _lanes.Version;

    public int WorldEpoch => _worldEpoch;

    public int VehicleCount => _vehicles.Count;

    public int PublishEpoch => _publishEpoch;

    public int ActiveVehicleCount {
        get {
            int count = 0;
            for (int i = 0; i < _vehicles.Count; i++) {
                if (_vehicles.State[i] == TrafficEntityState.Active) {
                    count++;
                }
            }
            return count;
        }
    }

    /// <summary>Published pose snapshot for the most recently completed tick (double buffered).</summary>
    public ReadOnlySpan<PoseSnapshot> Poses => new(_poseBuffer, 0, _poseCount);

    /// <summary>Events of the most recently completed tick.</summary>
    public ReadOnlySpan<TrafficEvent> Events => new(_events, 0, _eventCount);

    public ref readonly TrafficTickStats LastStats => ref _stats;

    /// <summary>Vehicle-ticks stopped at a green signal stop line in the last tick (diagnostic).</summary>
    public int GreenStopLineWaitTicks { get; private set; }

    /// <summary>Junction arbiter (read-only diagnostics: conflict table stats, holder counts).</summary>
    public JunctionArbiter Arbiter => _arbiter;

    /// <summary>Per-stage wall clock of the most recent tick (zeros unless stage timing is enabled).</summary>
    public ref readonly TrafficStageTimes LastStageTimes => ref _times;

    /// <summary>Effective executor worker count (1 = sequential reference path).</summary>
    public int WorkerCount => _executor.WorkerCount;

    public bool ParallelExecution => _executor.IsParallel;

    public TrafficTickOutput LastOutput => _output;

    // ------------------------------------------------------------------ lifetime

    /// <summary>
    /// Inserts one vehicle. Returns the serial id (&gt;= 0) or a negative rejection code:
    /// -1 no capacity, -2 invalid lane/geometry, -3 blocked by another body, -4 inside player view.
    /// Must be called on the simulation thread between ticks. The placement is validated against the
    /// most recently published occupancy (one tick stale), which is conservative for spawning.
    /// </summary>
    public int Spawn(in SpawnRequest request) {
        if (_vehicles.Count >= _settings.MaxVehicles || _vehicles.Count >= _vehicles.Capacity) {
            return -1;
        }
        int lane = request.LaneId;
        if (lane < 0 || lane >= _lanes.LaneCount || !_lanes.LaneUsable[lane]) {
            return -2;
        }
        float laneLength = _lanes.LaneLength[lane];
        float length = PositiveOr(request.Length, _settings.DefaultLength);
        if (!(laneLength > length)) {
            return -2;
        }
        float half = length * 0.5f;
        float centre = TrafficMath.Clamp(PositiveOr(request.S, half), half, laneLength - half);
        int frontLane = lane;
        float frontS = centre + half;
        float tail = centre - half;

        if (!request.SkipGapCheck && _hasPublished) {
            if (_occupancy.SpanBlocked(frontLane, tail, frontS, _settings.SafetyTolerance)) {
                return -3;
            }
            if (_occupancy.FindLeader(frontLane, frontS, -1, _settings.MaxSuccessorDepth, _settings.LookaheadDistance, out float leaderDist, out _, out _, out _, out _)
                && leaderDist < _settings.DefaultMinGap) {
                return -3;
            }
            float followerGap = _occupancy.FollowerGap(frontLane, tail);
            if (followerGap < _settings.DefaultMinGap) {
                return -3;
            }
            // Predecessor lane(s): a body shorter than the lane always has tail >= 0, but keep the seam
            // check for long-body / clamped requests: the car behind in *any* feeding predecessor would be
            // hit by the tail. A merge can have several predecessors, so the old single-pick check let a
            // car spawn on top of one that was not the lowest-id predecessor.
            if (tail < _settings.DefaultMinGap) {
                int predCount = _lanes.PredCount[frontLane];
                for (int p = 0; p < predCount; p++) {
                    int predecessor = _lanes.Pred(frontLane, p);
                    if (predecessor < 0 || _lanes.LaneLength[predecessor] <= 0f) {
                        continue;
                    }
                    float predecessorGap = _occupancy.FollowerGap(predecessor, _lanes.LaneLength[predecessor]);
                    if (predecessorGap < _settings.DefaultMinGap - tail) {
                        return -3;
                    }
                }
            }
        }
        // Same-tick placement guard: the occupancy snapshot is one tick old, so two Spawn calls between
        // ticks would not see each other. Scan the live table so a burst never places overlapping bodies.
        if (!request.SkipGapCheck && !SpawnSpanClear(frontLane, tail, frontS, length, _settings.DefaultMinGap)) {
            return -3;
        }

        if (!request.AllowVisible && _hasPublished) {
            if (_lanes.TryGetFrame(frontLane, centre, out Vec3 worldPos, out _)) {
                if (DistanceXZ(worldPos, _playerPosition) < _viewDistance) {
                    return -4;
                }
            }
        }

        int slot = _vehicles.Spawn(request, _settings, _settings.Seed);
        if (slot < 0) {
            return -1;
        }
        _vehicles.FrontLane[slot] = frontLane;
        _vehicles.FrontS[slot] = frontS;
        _vehicles.PrevLaneHint[slot] = -1;
        _vehicles.Speed[slot] = TrafficMath.SanitizeSpeed(request.Speed, _settings.MaxSpeed);
        _vehicles.IntentSuccessor[slot] = -1;   // first UpdateIntents draws a legal route from the per-car RNG
        _vehicles.JunctionHeld[slot] = -1;
        _vehicles.JunctionRequestTick[slot] = -1;
        _vehicles.CandidateJunction[slot] = -1;
        _pendingSpawns++;
        ComputePose(slot, out Vec3 position, out Vec3 forward, out int centreLane, out float centreS);
        _vehicles.CentreLane[slot] = centreLane;
        _vehicles.CentreS[slot] = centreS;
        _vehicles.Position[slot] = position;
        _vehicles.Forward[slot] = forward;
        return _vehicles.Id[slot];
    }

    /// <summary>
    /// Live-table spacing guard for back-to-back spawns between ticks. A Candidate whose [tail, front] span
    /// overlaps an Active body on the same lane (plus minGap) is rejected. The body is clamped into its lane
    /// at spawn, so the same-lane interval is the whole check.
    /// </summary>
    private bool SpawnSpanClear(int lane, float tail, float frontS, float length, float minGap) {
        for (int slot = 0; slot < _vehicles.Count; slot++) {
            if (_vehicles.State[slot] != TrafficEntityState.Active || _vehicles.FrontLane[slot] != lane) {
                continue;
            }
            float otherFront = _vehicles.FrontS[slot];
            float otherTail = otherFront - _vehicles.Length[slot];
            if (tail - minGap < otherFront && frontS + minGap > otherTail) {
                return false;
            }
        }
        return true;
    }

    /// <summary>Front-bumper lane of a live serial id (Director lane-occupancy bookkeeping).</summary>
    public bool TryGetFrontLane(int serialId, out int lane) {
        lane = -1;
        if (!_vehicles.TryFindSerial(serialId, out TrafficId id) || !_vehicles.TryFind(id, out int slot)) {
            return false;
        }
        lane = _vehicles.FrontLane[slot];
        return true;
    }

    /// <summary>Queues a despawn; it is applied at the start of the next tick (deterministic order).</summary>
    public bool RequestDespawn(in TrafficId id) {
        if (!_vehicles.TryFind(id, out _)) {
            return false;
        }
        if (_pendingDespawnCount >= _pendingDespawns.Length) {
            Array.Resize(ref _pendingDespawns, _pendingDespawns.Length * 2);
        }
        _pendingDespawns[_pendingDespawnCount++] = id;
        return true;
    }

    /// <summary>
    /// Route hint for the next lane choice (scene-bridge / bus route). Only accepted when
    /// <paramref name="successorLane"/> is actually a successor of the vehicle's current front lane.
    /// </summary>
    public bool SetIntent(in TrafficId id, int successorLane) {
        if (!_vehicles.TryFind(id, out int slot) || _vehicles.State[slot] != TrafficEntityState.Active) {
            return false;
        }
        int lane = _vehicles.FrontLane[slot];
        int count = _lanes.SuccCount[lane];
        for (int k = 0; k < count; k++) {
            if (_lanes.Succ(lane, k) == successorLane) {
                _vehicles.IntentSuccessor[slot] = successorLane;
                return true;
            }
        }
        return false;
    }

    /// <summary>Pose of one entity without waiting for the next publish (used for spawn replies).</summary>
    public bool TryGetPose(in TrafficId id, out PoseSnapshot pose) {
        if (!_vehicles.TryFind(id, out int slot)) {
            pose = default;
            return false;
        }
        FillPose(slot, out pose);
        return true;
    }

    /// <summary>Resolves a serial id returned by <see cref="Spawn"/> to the current handle.</summary>
    public bool TryGetId(int serialId, out TrafficId id) => _vehicles.TryFindSerial(serialId, out id);

    // ------------------------------------------------------------------ tick

    public TrafficTickOutput Tick(in TrafficTickInput input, float dt) {
        _stats.Reset();
        _eventCount = 0;
        _output = default;
        _times.Reset();

        bool timing = _settings.EnableStageTiming;
        long tickStart = timing ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        long mark = tickStart;

        int tick = input.TickId;
        if (tick < 0) {
            _tickCounter++;
            tick = _tickCounter;
        } else {
            _tickCounter = tick;
        }
        if (input.GraphVersion >= 0 && input.GraphVersion != _lanes.Version) {
            _stats.StaleRequests++;
            _times.Total = timing ? ToMs(System.Diagnostics.Stopwatch.GetTimestamp() - tickStart) : 0f;
            return Finish(tick, true);
        }
        if (_hasPublished && input.WorldEpoch < _worldEpoch) {
            _stats.StaleRequests++;
            _times.Total = timing ? ToMs(System.Diagnostics.Stopwatch.GetTimestamp() - tickStart) : 0f;
            return Finish(tick, true);
        }
        _worldEpoch = input.WorldEpoch;
        if (TrafficVec.IsFinite(input.PlayerPosition)) {
            _playerPosition = input.PlayerPosition;
        }
        if (input.ViewDistance > 0f && float.IsFinite(input.ViewDistance)) {
            _viewDistance = input.ViewDistance;
        }
        _lastStep = SanitizeDt(dt);

        ApplyStructure(input);
        mark = StageEnd(timing, mark, ref _times.Structure);
        BuildOccupancy(input, _lastStep);
        mark = StageEnd(timing, mark, ref _times.Occupancy);
        UpdateIntents(tick);
        mark = StageEnd(timing, mark, ref _times.Intents);
        _arbiter.BeginTick(input);
        _arbiter.ReleaseCleared(_vehicles, _occupancy);
        _arbiter.Arbitrate(_vehicles, _occupancy);
        mark = StageEnd(timing, mark, ref _times.Arbitration);
        DecideAll();
        mark = StageEnd(timing, mark, ref _times.Decisions);
        CommitCandidates();
        // Queue propagation reads the committed lane positions + this tick's leader links. It runs after
        // the (optionally parallel) decision stage, serially, so worker count and range order can never
        // change the published flag.
        UpdateSignalQueue();
        mark = StageEnd(timing, mark, ref _times.Commit);
        RecycleSink();
        mark = StageEnd(timing, mark, ref _times.Recycle);
        AccumulateStats();
        PublishPoses();
        mark = StageEnd(timing, mark, ref _times.Publish);
        _times.Total = timing ? ToMs(mark - tickStart) : 0f;
        return Finish(tick, false);
    }

    private static long StageEnd(bool timing, long mark, ref float destination) {
        if (!timing) {
            return mark;
        }
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        destination = ToMs(now - mark);
        return now;
    }

    private static float ToMs(long timestampDelta) =>
        (float)(timestampDelta * (1000.0 / System.Diagnostics.Stopwatch.Frequency));

    private static float SanitizeDt(float dt) {
        if (!(dt > 0f) || !float.IsFinite(dt)) {
            return FixedDt;
        }
        return TrafficMath.Clamp(dt, 1e-4f, 0.2f);
    }

    private static float PositiveOr(float value, float fallback) => value > 0f && float.IsFinite(value) ? value : fallback;

    private static float DistanceXZ(in Vec3 a, in Vec3 b) {
        float dx = a.x - b.x;
        float dz = a.z - b.z;
        return MathF.Sqrt(dx * dx + dz * dz);
    }

    private void Emit(TrafficEventKind kind, in TrafficId id, int lane, float s, int data) {
        if (_eventCount >= _events.Length) {
            Array.Resize(ref _events, _events.Length * 2);
        }
        _events[_eventCount++] = new TrafficEvent {
            Kind = kind,
            Id = id,
            LaneId = lane,
            S = s,
            Data = data,
        };
    }

    // ------------------------------------------------------------------ A structure

    private void ApplyStructure(in TrafficTickInput input) {
        // Incidents first: a latched body leaves integration for good (P4 takeover contract).
        if (input.Incidents is not null && input.IncidentCount > 0) {
            int count = Math.Min(input.IncidentCount, input.Incidents.Length);
            for (int i = 0; i < count; i++) {
                ref readonly IncidentRequest request = ref input.Incidents[i];
                if (!request.Id.IsValid) {
                    continue;
                }
                if (!_vehicles.TryFind(request.Id, out int slot)) {
                    _stats.StaleRequests++;
                    continue;
                }
                if (_vehicles.State[slot] != TrafficEntityState.Active) {
                    // Already latched (or retiring): duplicate requests are idempotent no-ops. Latching
                    // is permanent for the lifetime of this TrafficId; nothing ever returns to the sim.
                    continue;
                }
                _vehicles.State[slot] = TrafficEntityState.Incident;
                _vehicles.Flags[slot] |= TrafficPoseFlags.CollisionTakeover | TrafficPoseFlags.DynamicIncident;
                _vehicles.Speed[slot] = 0f;
                _vehicles.Accel[slot] = 0f;
                _vehicles.CandValid[slot] = false;
                _vehicles.WaitingAtSignal[slot] = false;
                _vehicles.LeaderSerial[slot] = -1;
                int junction = _vehicles.JunctionHeld[slot];
                if (junction >= 0) {
                    _vehicles.JunctionHeld[slot] = -1;
                }
                Emit(TrafficEventKind.IncidentTakeover, request.Id, _vehicles.FrontLane[slot], _vehicles.FrontS[slot],
                    (int)MathF.Round(TrafficMath.FiniteOr(request.ImpactSpeed, 0f) * 100f));
            }
        }

        // Rejoins: a latched incident that the Director's recovery maneuver brought back onto a lane
        // returns to normal integration. Only Incident vehicles qualify (duplicates are stale requests).
        // The core validates the requested pose itself now (finite values / junction-interior lane /
        // overlap or too-small gap with an Active body): a rejected request leaves the entity Incident.
        if (input.Rejoins is not null && input.RejoinCount > 0) {
            // Rejoin validation runs against the occupancy snapshot of the previous tick, but obstacle
            // snapshots may have moved since then (a wreck sliding to the target, the player driving onto
            // it). Project this tick's obstacles once so the validation sees their current poses; the
            // regular BuildOccupancy below re-collects the same input for the tick's main occupancy.
            _projector.Collect(in input, _lastStep, _vehicles);
            int rejoinCount = Math.Min(input.RejoinCount, input.Rejoins.Length);
            for (int i = 0; i < rejoinCount; i++) {
                ref readonly RejoinRequest request = ref input.Rejoins[i];
                if (!request.Id.IsValid) {
                    continue;
                }
                if (!_vehicles.TryFind(request.Id, out int slot)) {
                    _stats.StaleRequests++;
                    continue;
                }
                if (_vehicles.State[slot] != TrafficEntityState.Incident) {
                    // Already active/retiring: idempotent no-op (or a bogus request on a normal car).
                    _stats.StaleRequests++;
                    continue;
                }
                Rejoin(slot, request.LaneId, request.S, request.Speed);
            }
        }

        // Pending despawns queued through the API.
        for (int i = 0; i < _pendingDespawnCount; i++) {
            RetireIfPresent(_pendingDespawns[i], TrafficRecycleReason.DespawnRequest);
        }
        _pendingDespawnCount = 0;

        if (input.Despawns is not null && input.DespawnCount > 0) {
            int count = Math.Min(input.DespawnCount, input.Despawns.Length);
            for (int i = 0; i < count; i++) {
                RetireIfPresent(input.Despawns[i], TrafficRecycleReason.DespawnRequest);
            }
        }
        _stats.Spawned = _pendingSpawns;
        _pendingSpawns = 0;
    }

    /// <summary>
    /// 事故车回到车道模拟：恢复 Active 状态、清掉接管标志与候选/路口暂存，重算位姿并发 Rejoined 事件。
    /// 只改结构数据（不写快照），随后同一 tick 的 BuildOccupancy 会按新位置建立占用。
    /// </summary>
    /// <remarks>
    /// 安全校验（返回 false ⇒ 状态完全不变，车辆继续留在 Incident，Director 下个 tick 可重试）：
    /// 非有限 S/速度、lane 非法/不可用/太短、<b>路口内部 lane</b>（不能凭空出现在路口中间）、
    /// 以及与同车道现有 Active 车重叠或间距小于 minGap 的位置。
    /// </remarks>
    private bool Rejoin(int slot, int lane, float s, float speed) {
        if (!float.IsFinite(s) || !float.IsFinite(speed)) {
            _stats.StaleRequests++;
            return false;
        }
        if (lane < 0 || lane >= _lanes.LaneCount || !_lanes.LaneUsable[lane]) {
            _stats.StaleRequests++;
            return false;
        }
        if (_lanes.LaneJunction[lane] >= 0) {
            // 路口内部的 connector 不作为 rejoin 目标：车会直接出现在路口中央，绕过许可与冲突。
            _stats.StaleRequests++;
            return false;
        }
        float laneLength = _lanes.LaneLength[lane];
        float length = _vehicles.Length[slot];
        if (!(laneLength > length)) {
            _stats.StaleRequests++;
            return false;
        }
        float half = length * 0.5f;
        float centre = TrafficMath.Clamp(s, half, laneLength - half);
        float frontS = centre + half;
        float tail = centre - half;

        float minGap = PositiveOr(_vehicles.MinGap[slot], _settings.DefaultMinGap);
        TrafficId self = _vehicles.GetId(slot);
        if (_hasPublished) {
            // Only this vehicle's own wreck projection may be ignored: every other obstacle, active body
            // and minimum gap still has to clear (the wreck is being placed back onto shared road).
            if (_occupancy.SpanBlocked(lane, tail, frontS, _settings.SafetyTolerance, self)) {
                _stats.StaleRequests++;
                return false;
            }
            if (_occupancy.FindLeader(lane, frontS, -1, _settings.MaxSuccessorDepth,
                    MathF.Max(minGap, _settings.LookaheadDistance), out float leaderDistance, out _, out _, out _,
                    out _, self)
                && leaderDistance < minGap) {
                _stats.StaleRequests++;
                return false;
            }
            if (_occupancy.FollowerGap(lane, tail, self) < minGap) {
                _stats.StaleRequests++;
                return false;
            }
        }
        // Current-tick obstacles: the occupancy above is one tick old, so a body that just slid onto the
        // target point would otherwise be missed. Skip only the requesting wreck's own projection.
        for (int i = 0; i < _projector.IntervalCount; i++) {
            if (_projector.IntervalLane(i) != lane) {
                continue;
            }
            TrafficId owner = _projector.IntervalOwner(i);
            if (owner.IsOwner && owner.Equals(self)) {
                continue;
            }
            if (frontS + minGap > _projector.IntervalTail(i) && tail - minGap < _projector.IntervalFront(i)) {
                _stats.StaleRequests++;
                return false;
            }
        }
        // Same-tick guard: the occupancy snapshot is one tick old, so two rejoins submitted together (or a
        // rejoin onto a slot that just became Active) would not see each other. Scan the live table too.
        for (int other = 0; other < _vehicles.Count; other++) {
            if (other == slot || _vehicles.State[other] != TrafficEntityState.Active) {
                continue;
            }
            if (_vehicles.FrontLane[other] != lane) {
                continue;
            }
            float otherFront = _vehicles.FrontS[other];
            float otherTail = otherFront - _vehicles.Length[other];
            if (tail - minGap < otherFront && frontS + minGap > otherTail) {
                _stats.StaleRequests++;
                return false;
            }
        }

        _vehicles.State[slot] = TrafficEntityState.Active;
        _vehicles.Flags[slot] = TrafficPoseFlags.Lane;
        _vehicles.Speed[slot] = TrafficMath.SanitizeSpeed(speed, _settings.MaxSpeed);
        _vehicles.Accel[slot] = 0f;
        _vehicles.FrontLane[slot] = lane;
        _vehicles.FrontS[slot] = frontS;
        _vehicles.PrevLaneHint[slot] = -1;
        _vehicles.IntentSuccessor[slot] = -1;   // first UpdateIntents draws a legal route from the per-car RNG
        _vehicles.JunctionHeld[slot] = -1;
        _vehicles.JunctionRequestTick[slot] = -1;
        _vehicles.CandidateJunction[slot] = -1;
        _vehicles.CandLane[slot] = lane;
        _vehicles.CandFrontS[slot] = frontS;
        _vehicles.CandPrevLane[slot] = -1;
        _vehicles.CandSpeed[slot] = _vehicles.Speed[slot];
        _vehicles.CandAccel[slot] = 0f;
        _vehicles.CandAdvance[slot] = 0f;
        _vehicles.CandLeaderDist[slot] = float.PositiveInfinity;
        _vehicles.CandLeaderSpeed[slot] = 0f;
        _vehicles.CandBarrierDist[slot] = float.PositiveInfinity;
        _vehicles.CandReason[slot] = (byte)TrafficBlockReason.None;
        _vehicles.CandValid[slot] = true;
        _vehicles.WaitingAtSignal[slot] = false;
        _vehicles.LeaderSerial[slot] = -1;

        ComputePose(slot, out Vec3 position, out Vec3 forward, out int centreLane, out float centreS);
        _vehicles.CentreLane[slot] = centreLane;
        _vehicles.CentreS[slot] = centreS;
        _vehicles.Position[slot] = position;
        _vehicles.Forward[slot] = forward;

        Emit(TrafficEventKind.Rejoined, _vehicles.GetId(slot), lane, centre, 0);
        return true;
    }

    private void RetireIfPresent(in TrafficId id, TrafficRecycleReason reason) {
        if (!id.IsValid || !_vehicles.TryFind(id, out int slot)) {
            _stats.StaleRequests++;
            return;
        }
        _vehicles.State[slot] = TrafficEntityState.Retiring;
        Emit(TrafficEventKind.Retired, id, _vehicles.FrontLane[slot], _vehicles.FrontS[slot], (int)reason);
        _vehicles.RemoveAt(slot);
        _stats.Retired++;
    }

    // ------------------------------------------------------------------ B occupancy

    private void BuildOccupancy(in TrafficTickInput input, float dt) {
        _occupancy.BeginBuild();
        for (int slot = 0; slot < _vehicles.Count; slot++) {
            TrafficEntityState state = _vehicles.State[slot];
            // Only Active bodies occupy lanes. An Incident shell is owned by the physics bridge and has
            // been moved away from its pre-collision lane pose by the impact; keeping that frozen span
            // painted a ghost barrier where the car *used* to be (AI queued forever behind nothing).
            if (state == TrafficEntityState.Active) {
                _occupancy.CountVehicleSpan(_vehicles.FrontLane[slot], _vehicles.FrontS[slot], _vehicles.Length[slot],
                    _vehicles.PrevLaneHint[slot]);
            }
        }
        _projector.Collect(input, dt, _vehicles);
        _projector.CountInto(_occupancy);
        _occupancy.AllocateLanes(_projector.IntervalCount);
        for (int slot = 0; slot < _vehicles.Count; slot++) {
            TrafficEntityState state = _vehicles.State[slot];
            if (state == TrafficEntityState.Active) {
                _occupancy.EmitVehicleSpan(_vehicles.FrontLane[slot], _vehicles.FrontS[slot], _vehicles.Length[slot],
                    _vehicles.Speed[slot], _vehicles.Id[slot], _vehicles.PrevLaneHint[slot]);
            }
        }
        _projector.EmitInto(_occupancy);
        _occupancy.EndBuild();
    }

    // ------------------------------------------------------------------ C intents

    private void UpdateIntents(int tick) {
        _intentTick = tick;
        _executor.Range(_vehicles.Count, _intentBody);
    }

    private sealed class IntentBody : ITrafficRangeBody {
        public readonly TrafficWorld World;

        public IntentBody(TrafficWorld world) => World = world;

        public void Execute(int start, int end) => World.UpdateIntentRange(start, end);
    }

    /// <summary>
    /// Route-intent refresh for slots [start, end). Writes only per-slot columns and reads the immutable
    /// lane table, so it is safe to run range-parallel. The route draw uses the entity's own deterministic
    /// <see cref="TrafficRng"/> state, so the result does not depend on chunk ordering or worker count.
    /// </summary>
    private void UpdateIntentRange(int start, int end) {
        int tick = _intentTick;
        for (int slot = start; slot < end; slot++) {
            if (_vehicles.State[slot] != TrafficEntityState.Active) {
                continue;
            }
            int lane = _vehicles.FrontLane[slot];
            int intent = _vehicles.IntentSuccessor[slot];
            int successorCount = _lanes.SuccCount[lane];
            if (successorCount == 0) {
                _vehicles.IntentSuccessor[slot] = -1;
            } else if (intent < 0 || !IsSuccessor(lane, intent)) {
                // Per-entity RNG: deterministic across sequential/parallel runs and independent of the
                // order in which slots are visited.
                uint draw = TrafficRng.NextUInt(ref _vehicles.RngState[slot]);
                _vehicles.IntentSuccessor[slot] = _lanes.Succ(lane, (int)(draw % (uint)successorCount));
            }
            intent = _vehicles.IntentSuccessor[slot];

            int candidateJunction = -1;
            if (_lanes.LaneJunction[lane] < 0 && intent >= 0) {
                int junction = _lanes.LaneJunction[intent];
                if (junction >= 0) {
                    float distanceToEntry = _lanes.LaneLength[lane] - _vehicles.FrontS[slot];
                    if (distanceToEntry <= _settings.JunctionRequestDistance && _vehicles.JunctionHeld[slot] < 0) {
                        candidateJunction = junction;
                    }
                }
            }
            _vehicles.CandidateJunction[slot] = candidateJunction;
            if (candidateJunction >= 0) {
                if (_vehicles.JunctionRequestTick[slot] < 0) {
                    _vehicles.JunctionRequestTick[slot] = tick;
                }
            } else if (_vehicles.JunctionHeld[slot] < 0) {
                _vehicles.JunctionRequestTick[slot] = -1;
            }
        }
    }

    private bool IsSuccessor(int lane, int candidate) {
        int count = _lanes.SuccCount[lane];
        for (int k = 0; k < count; k++) {
            if (_lanes.Succ(lane, k) == candidate) {
                return true;
            }
        }
        return false;
    }

    // ------------------------------------------------------------------ E decisions

    /// <summary>Preallocated body so dispatching stage E never allocates; the world is the only state.</summary>
    private sealed class DecisionBody : ITrafficRangeBody {
        public readonly TrafficWorld World;

        public DecisionBody(TrafficWorld world) => World = world;

        public void Execute(int start, int end) => World.DecideRange(start, end);
    }

    private void DecideAll() {
        _executor.Range(_vehicles.Count, _decisionBody);
    }

    /// <summary>
    /// Perception + IDM + barrier decision for slots [start, end). Writes only per-slot staging
    /// columns, so it is safe to run in parallel; every read is of immutable pre-tick state or of
    /// read-only occupancy / arbiter tables.
    /// </summary>
    private void DecideRange(int start, int end) {
        for (int slot = start; slot < end; slot++) {
            if (_vehicles.State[slot] != TrafficEntityState.Active) {
                _vehicles.CandValid[slot] = false;
                continue;
            }
            int lane = _vehicles.FrontLane[slot];
            if (lane < 0 || lane >= _lanes.LaneCount) {
                _vehicles.CandValid[slot] = false;
                continue;
            }
            float s = _vehicles.FrontS[slot];
            float v = TrafficMath.SanitizeSpeed(_vehicles.Speed[slot], _settings.MaxSpeed);
            int intent = _vehicles.IntentSuccessor[slot];
            float step = _lastStep;

            float vDesired = ComputeDesiredSpeed(slot, lane, intent);
            bool found = _occupancy.FindLeader(lane, s, intent, _settings.MaxSuccessorDepth,
                _settings.LookaheadDistance, out float leaderDistance, out float leaderSpeed, out OccupancyKind leaderKind,
                out bool overlapping, out int leaderEntryId);
            // Keep the actual blocker identity: the red-light queue propagation follows this link instead of
            // guessing from distances or a previous tick's flag.
            _vehicles.LeaderSerial[slot] = found && leaderKind == OccupancyKind.Vehicle ? leaderEntryId : -1;

            float aMax = PositiveOr(_vehicles.MaxAccel[slot], _settings.DefaultMaxAccel);
            float comfort = PositiveOr(_vehicles.ComfortDecel[slot], _settings.DefaultComfortDecel);
            float emergency = PositiveOr(_vehicles.EmergencyDecel[slot], _settings.DefaultEmergencyDecel);
            float headway = PositiveOr(_vehicles.TimeHeadway[slot], _settings.DefaultTimeHeadway);
            float minGap = PositiveOr(_vehicles.MinGap[slot], _settings.DefaultMinGap);

            float aLeader;
            if (!found) {
                aLeader = TrafficMath.IdmAcceleration(v, vDesired, _settings.LookaheadDistance, v, aMax, comfort, headway, minGap);
            } else if (overlapping) {
                aLeader = -emergency;
            } else {
                aLeader = TrafficMath.IdmAcceleration(v, vDesired, leaderDistance, leaderSpeed, aMax, comfort, headway, minGap);
            }

            float barrier = ComputeBarrier(slot, lane, s, intent, out TrafficBlockReason barrierReason);
            float accel = aLeader;
            TrafficBlockReason reason = TrafficBlockReason.None;
            if (found) {
                reason = leaderKind == OccupancyKind.Obstacle ? TrafficBlockReason.Obstacle : TrafficBlockReason.Leader;
            }
            if (barrier < 1e29f) {
                float allowed = TrafficMath.SafeStopSpeed(MathF.Max(0f, barrier - _settings.SafetyTolerance), emergency);
                if (v > allowed) {
                    float barrierAccel = (allowed - v) / step;
                    if (barrierAccel < accel) {
                        accel = barrierAccel;
                        reason = barrierReason;
                    }
                } else if (v < 0.05f && barrier <= _settings.SafetyTolerance) {
                    // Already stopped on the barrier (the common red-light state): the allowed speed does not
                    // reduce a zero speed, so record the reason explicitly. The Director publishes it as
                    // WaitingAtSignal and excludes the wait from its stuck-recycle timer.
                    if (barrierReason == TrafficBlockReason.StopLine && reason != TrafficBlockReason.Obstacle) {
                        // The stop line is authoritative even when a leader waits on the far side of the
                        // junction: the old `reason == None` guard kept Leader here, so a red-light queue
                        // that had a car across the intersection was recycled as a stuck jam.
                        reason = TrafficBlockReason.StopLine;
                    } else if (reason == TrafficBlockReason.None) {
                        reason = barrierReason;
                    }
                }
            }
            accel = TrafficMath.Clamp(accel, -emergency, aMax);
            float maxAdvance = float.PositiveInfinity;
            if (found) {
                maxAdvance = MathF.Max(0f, leaderDistance - minGap);
            }
            if (barrier < 1e29f) {
                maxAdvance = MathF.Min(maxAdvance, MathF.Max(0f, barrier));
            }

            IntegrateMotion(v, accel, step, maxAdvance, _settings.MaxSpeed, out float newSpeed, out float advance);

            int candLane = lane;
            float candS = s;
            int candPrev = -1;
            if (advance > 0f) {
                if (!_lanes.Advance(lane, s, advance, intent, out candLane, out candS, out candPrev)) {
                    // Ran into the end of the network: clip the step to the sink end.
                    float sinkDistance = _lanes.FreeDistanceAhead(lane, s, _settings.LookaheadDistance, intent,
                        _settings.MaxSuccessorDepth);
                    advance = MathF.Min(advance, sinkDistance);
                    if (advance > 0f) {
                        _lanes.Advance(lane, s, advance, intent, out candLane, out candS, out candPrev);
                    } else {
                        candLane = lane;
                        candS = s;
                        candPrev = -1;
                    }
                    newSpeed = advance > 0f ? MathF.Min(newSpeed, 2f * advance / step) : 0f;
                }
            }

            _vehicles.CandLane[slot] = candLane;
            _vehicles.CandFrontS[slot] = candS;
            _vehicles.CandPrevLane[slot] = candPrev;
            _vehicles.CandSpeed[slot] = TrafficMath.SanitizeSpeed(newSpeed, _settings.MaxSpeed);
            _vehicles.CandAccel[slot] = accel;
            _vehicles.CandAdvance[slot] = advance;
            _vehicles.CandLeaderDist[slot] = found ? leaderDistance : float.PositiveInfinity;
            _vehicles.CandLeaderSpeed[slot] = leaderSpeed;
            _vehicles.CandBarrierDist[slot] = barrier;
            _vehicles.CandReason[slot] = (byte)reason;
            _vehicles.CandValid[slot] = true;
        }
    }

    private float ComputeDesiredSpeed(int slot, int lane, int intent) {
        float desired = _settings.MaxSpeed;
        float limit = _lanes.LaneSpeedLimit[lane];
        if (limit > 0f) {
            desired = MathF.Min(desired, limit);
        }
        float curvature = _lanes.LaneMaxAbsCurvature[lane];
        if (intent >= 0) {
            if (_lanes.LaneSpeedLimit[intent] > 0f) {
                desired = MathF.Min(desired, _lanes.LaneSpeedLimit[intent]);
            }
            curvature = MathF.Max(curvature, _lanes.LaneMaxAbsCurvature[intent]);
        }
        if (curvature > 1e-4f) {
            desired = MathF.Min(desired, TrafficMath.SafeSqrt(_settings.LateralAccelMax / curvature));
        }
        float factor = _vehicles.DesiredSpeedFactor[slot];
        if (factor > 0f && float.IsFinite(factor)) {
            desired *= TrafficMath.Clamp(factor, 0.05f, 2f);
        }
        return TrafficMath.Clamp(desired, 0.1f, _settings.MaxSpeed);
    }

    /// <summary>Hard stop distance ahead (stop line, junction entry, sink end); +inf when unobstructed.</summary>
    private float ComputeBarrier(int slot, int lane, float s, int intent, out TrafficBlockReason reason) {
        reason = TrafficBlockReason.None;
        float barrier = float.PositiveInfinity;
        if (_lanes.IsSink(lane)) {
            barrier = MathF.Max(0f, _lanes.LaneLength[lane] - s);
            reason = TrafficBlockReason.PathEnd;
        }
        if (_lanes.LaneJunction[lane] >= 0) {
            // Already inside the junction: keep going, junction capacity was granted on entry.
            return barrier;
        }
        if (intent < 0) {
            return barrier;
        }
        int junction = _lanes.LaneJunction[intent];
        if (junction < 0) {
            return barrier;
        }
        bool signalStop = _arbiter.IsStoppedBySignalLane(intent);
        bool holds = _arbiter.IsHolder(junction, _vehicles.GetId(slot));
        if (!signalStop && holds) {
            return barrier;
        }
        float stopLine = _lanes.LaneStopLineS[lane];
        // The stop line is authoritative even when the bumper is already exactly on it (within 10 cm):
        // `stopLine > s` used to fall back to "distance to lane end", so a car that stopped on the line
        // crept past it on the next tick before the junction check bit.
        float line = stopLine >= 0f && stopLine >= s - 0.1f
            ? MathF.Max(0f, stopLine - s)
            : _lanes.LaneLength[lane] - s;
        line = MathF.Max(0f, line);
        if (line < barrier) {
            barrier = line;
            reason = signalStop ? TrafficBlockReason.StopLine : TrafficBlockReason.Junction;
        }
        return barrier;
    }

    /// <summary>
    /// One-dimensional integration with a hard displacement cap. Stops analytically inside the step
    /// (never clamps a negative velocity and keeps moving) and keeps speed consistent with the
    /// distance actually travelled when the cap bites.
    /// </summary>
    private static void IntegrateMotion(float v, float a, float dt, float maxAdvance, float maxSpeed,
        out float newSpeed, out float advance) {
        if (!(v > 0f) || !float.IsFinite(v)) {
            v = 0f;
        }
        if (!float.IsFinite(a)) {
            a = 0f;
        }
        if (float.IsPositiveInfinity(maxAdvance)) {
            maxAdvance = float.MaxValue;
        }
        maxAdvance = MathF.Max(0f, maxAdvance);
        advance = 0f;
        newSpeed = 0f;

        if (a < 0f && v <= -a * dt) {
            // Stops inside this step: stop analytically instead of clamping a negative velocity.
            float stopTime = v / -a;
            float freeAdvance = 0.5f * v * stopTime;
            if (freeAdvance <= maxAdvance) {
                advance = freeAdvance;
                newSpeed = 0f;
            } else {
                advance = maxAdvance;
                float vSquared = v * v + 2f * a * maxAdvance;
                newSpeed = vSquared > 0f ? MathF.Sqrt(vSquared) : 0f;
                // The displacement cap is authoritative: never keep a residual speed that would carry
                // the body through the barrier next tick (2 * advance / dt is the mean speed bound).
                newSpeed = maxAdvance <= 0f ? 0f : MathF.Min(newSpeed, 2f * maxAdvance / dt);
            }
            return;
        }

        float vNext = v + a * dt;
        float ds = 0.5f * (v + vNext) * dt;
        if (ds > maxAdvance) {
            ds = maxAdvance;
            float vSquared = v * v + 2f * a * ds;
            newSpeed = vSquared > 0f ? MathF.Sqrt(vSquared) : 0f;
            newSpeed = maxAdvance <= 0f ? 0f : MathF.Min(newSpeed, 2f * maxAdvance / dt);
        } else {
            newSpeed = vNext;
        }
        newSpeed = TrafficMath.Clamp(newSpeed, 0f, maxSpeed);
        advance = MathF.Max(0f, ds);
    }

    // ------------------------------------------------------------------ F safety commit

    /// <summary>
    /// Conservative safety commit. Candidates are bucketed by the lane they are committed from
    /// (<c>FrontLane</c>) and each lane is processed successors-first, front-to-back by the
    /// <em>pre-commit</em> <c>FrontS</c>, so a car ahead is always accepted before the car behind it.
    /// The accepted front bumper is clamped to (accepted leader tail - minGap) painted by the entities
    /// already committed downstream. A candidate can never move backwards: an existing overlap is
    /// reported, never undone.
    /// </summary>
    private void CommitCandidates() {
        int laneCount = _lanes.LaneCount;
        _committedCount = 0;
        // Dirty reset: only lanes painted by the previous commit touched _limit, so the old full-array
        // Array.Fill no longer runs on every tick (5 779 lanes at 30 Hz).
        for (int i = 0; i < _dirtyLanes.Count; i++) {
            _limit[_dirtyLanes[i]] = float.PositiveInfinity;
        }
        _dirtyLanes.Clear();
        // New epoch: every lane may be marked dirty again this tick.
        if (++_dirtyStampValue == int.MaxValue) {
            Array.Clear(_dirtyStamp);
            _dirtyStampValue = 1;
        }

        for (int slot = 0; slot < _vehicles.Count; slot++) {
            if (_vehicles.State[slot] != TrafficEntityState.Active || !_vehicles.CandValid[slot]) {
                continue;
            }
            // Bucket by the pre-commit lane: candidate lanes may already be the downstream lane, which
            // would order two cars from the same lane independently of their real front-to-back order.
            int lane = _vehicles.FrontLane[slot];
            if (lane < 0 || lane >= laneCount) {
                continue;
            }
            if (_bucketCount[lane] == 0) {
                _bucketLanes.Add(lane);
            }
            _bucketCount[lane]++;
        }

        int cursor = 0;
        for (int i = 0; i < _bucketLanes.Count; i++) {
            int lane = _bucketLanes[i];
            _bucketStart[lane] = cursor;
            _bucketCursor[lane] = cursor;
            cursor += _bucketCount[lane];
        }

        for (int slot = 0; slot < _vehicles.Count; slot++) {
            if (_vehicles.State[slot] != TrafficEntityState.Active || !_vehicles.CandValid[slot]) {
                continue;
            }
            int lane = _vehicles.FrontLane[slot];
            if (lane < 0 || lane >= laneCount) {
                continue;
            }
            _bucketSlots[_bucketCursor[lane]++] = slot;
        }

        // Process the touched lanes in downstream-first order. Scanning the (cheap) ProcessOrder with a
        // zero-count skip beat sorting ~1k ranks by a measurable margin; the expensive full-lane work
        // (Array.Fill/Array.Clear of _limit and the bucket counts) is still limited to dirty lanes.
        for (int index = 0; index < laneCount; index++) {
            int lane = _lanes.ProcessOrder[index];
            int count = _bucketCount[lane];
            if (count <= 0) {
                continue;
            }
            int start = _bucketStart[lane];
            if (count > 1) {
                TrafficSort.SortByFrontDescThenId(_bucketSlots, start, count, _vehicles.FrontS, _vehicles.Id);
            }
            for (int k = start; k < start + count; k++) {
                CommitSlot(_bucketSlots[k]);
            }
            _bucketCount[lane] = 0;
        }
        _bucketLanes.Clear();
    }

    /// <summary>
    /// Publishes <see cref="PoseSnapshot.Flags"/> <c>WaitingAtSignal</c> for the whole blocked red-light
    /// queue, not only the car sitting on the stop line. A follower inherits the flag when it is slow
    /// (&lt; <see cref="SignalQueueSlowSpeed"/>) and its real leader chain (recorded from this tick's
    /// occupancy, across lane seams) ends at a car whose own candidate reason is <c>StopLine</c>. The
    /// chain is resolved once per tick with memoisation, so the result is independent of slot order and
    /// worker count and never reads the previous tick's flag. Non-signal queues (a parked body, a dead
    /// end, a green junction blocked by a downstream jam) have no stop-line termination and therefore
    /// keep the regular stuck-recycle behaviour.
    /// </summary>
    private void UpdateSignalQueue() {
        int count = _vehicles.Count;
        for (int slot = 0; slot < count; slot++) {
            _queueState[slot] = 0;
            _queueLeaderSlot[slot] = -1;
            _vehicles.WaitingAtSignal[slot] = false;
            if (_vehicles.State[slot] != TrafficEntityState.Active) {
                continue;
            }
            int leaderSerial = _vehicles.LeaderSerial[slot];
            if (leaderSerial >= 0 && _vehicles.TryFindSerial(leaderSerial, out TrafficId leaderId)
                && _vehicles.TryFind(leaderId, out int leaderSlot)
                && leaderSlot >= 0 && leaderSlot < count
                && _vehicles.State[leaderSlot] == TrafficEntityState.Active) {
                _queueLeaderSlot[slot] = leaderSlot;
            }
        }

        for (int start = 0; start < count; start++) {
            if (_vehicles.State[start] != TrafficEntityState.Active || _queueState[start] != 0) {
                continue;
            }
            int cur = start;
            int pathLength = 0;
            bool waiting = false;
            while (true) {
                if ((uint)cur >= (uint)count || _vehicles.State[cur] != TrafficEntityState.Active) {
                    waiting = false;
                    break;
                }
                byte state = _queueState[cur];
                if (state == 1) {
                    // Cycle (should not happen on a forward leader graph): treat as not waiting.
                    waiting = false;
                    break;
                }
                if (state == 2) {
                    waiting = true;
                    break;
                }
                if (state == 3) {
                    waiting = false;
                    break;
                }
                if (_vehicles.CandValid[cur]
                    && _vehicles.CandReason[cur] == (byte)TrafficBlockReason.StopLine) {
                    _queueState[cur] = 2;
                    waiting = true;
                    break;
                }
                if (_vehicles.Speed[cur] >= SignalQueueSlowSpeed) {
                    _queueState[cur] = 3;
                    waiting = false;
                    break;
                }
                int next = _queueLeaderSlot[cur];
                if (next < 0 || next == cur || pathLength >= _queuePath.Length) {
                    _queueState[cur] = 3;
                    waiting = false;
                    break;
                }
                _queueState[cur] = 1;
                _queuePath[pathLength++] = cur;
                cur = next;
            }
            byte final = waiting ? (byte)2 : (byte)3;
            for (int i = 0; i < pathLength; i++) {
                _queueState[_queuePath[i]] = final;
            }
        }

        for (int slot = 0; slot < count; slot++) {
            if (_vehicles.State[slot] == TrafficEntityState.Active && _queueState[slot] == 2) {
                _vehicles.WaitingAtSignal[slot] = true;
            }
        }
    }

    private void CommitSlot(int slot) {
        float budget = _vehicles.CandAdvance[slot];
        if (budget < 0f || !float.IsFinite(budget)) {
            budget = 0f;
        }
        if (TryLimitDistance(slot, out float limitAdvance) && budget > limitAdvance) {
            float correction = budget - MathF.Max(0f, limitAdvance);
            if (correction > _settings.SafetyTolerance) {
                _stats.SafetyCorrections++;
                if (correction > _stats.MaxCorrection) {
                    _stats.MaxCorrection = correction;
                }
            }
            budget = MathF.Max(0f, limitAdvance);
        }

        int oldLane = _vehicles.FrontLane[slot];
        float oldS = _vehicles.FrontS[slot];
        float oldSpeed = _vehicles.Speed[slot];
        float candSpeed = _vehicles.CandSpeed[slot];

        int newLane;
        float newS;
        int newPrev;
        if (budget <= 0f) {
            newLane = oldLane;
            newS = oldS;
            newPrev = _vehicles.PrevLaneHint[slot];
        } else if (!_lanes.Advance(oldLane, oldS, budget, _vehicles.IntentSuccessor[slot], out newLane, out newS, out newPrev)) {
            // End of network reached inside the step: keep the clamped lane end, never move backwards.
            if (newS < oldS && newLane == oldLane) {
                newS = oldS;
            }
            _stats.SafetyCorrections++;
            _committedCount++;
        } else {
            _committedCount++;
        }

        float committedSpeed;
        if (budget <= 0f) {
            committedSpeed = 0f;
        } else if (MathF.Abs(budget - _vehicles.CandAdvance[slot]) <= 1e-5f) {
            committedSpeed = candSpeed;
        } else {
            committedSpeed = 2f * budget / _lastStep - oldSpeed;
            committedSpeed = TrafficMath.Clamp(committedSpeed, 0f, candSpeed);
        }

        _vehicles.Speed[slot] = TrafficMath.SanitizeSpeed(committedSpeed, _settings.MaxSpeed);
        _vehicles.Accel[slot] = _vehicles.CandAccel[slot];
        _vehicles.FrontLane[slot] = newLane;
        _vehicles.FrontS[slot] = newS;
        _vehicles.PrevLaneHint[slot] = newPrev;
        _vehicles.Odometer[slot] += MathF.Max(0f, budget);
        PaintAccepted(newLane, newS, _vehicles.Length[slot], newPrev);
    }

    /// <summary>
    /// Distance budget from the candidate's <em>pre-commit</em> front position (FrontLane/FrontS) to the
    /// nearest already accepted tail along its future path, minus minGap, and to the nearest static
    /// obstacle tail ahead of it per lane. Returns false when nothing constrains it.
    /// </summary>
    private bool TryLimitDistance(int slot, out float limitAdvance) {
        limitAdvance = float.PositiveInfinity;
        float minGap = PositiveOr(_vehicles.MinGap[slot], _settings.DefaultMinGap);
        // Start from where the car actually is now, not from the candidate pose: the candidate advance is
        // measured from here, so starting at CandFrontS subtracted the step twice and could skip the
        // original lane's accepted/obstacle limits entirely when the candidate crossed a lane seam.
        int lane = _vehicles.FrontLane[slot];
        float s = _vehicles.FrontS[slot];
        int choice = _vehicles.IntentSuccessor[slot];
        float travelled = 0f;
        for (int depth = 0; depth < _settings.MaxSuccessorDepth; depth++) {
            if (lane < 0 || lane >= _lanes.LaneCount) {
                return false;
            }
            float best = float.PositiveInfinity;
            float limit = _limit[lane];
            if (!float.IsPositiveInfinity(limit)) {
                best = travelled + (limit - minGap) - s;
            }
            // Query the occupancy per lane instead of one per-lane scalar: an obstacle already behind the
            // bumper (e.g. the car passed it, or it is painted on the lane from an earlier tick) used to
            // mask a second obstacle further ahead.
            if (_occupancy.TryFindNextObstacleTail(lane, s, depth > 0, out float obstacleTail)) {
                float obstacleAdvance = travelled + (obstacleTail - minGap) - s;
                if (obstacleAdvance < best) {
                    best = obstacleAdvance;
                }
            }
            if (!float.IsPositiveInfinity(best)) {
                limitAdvance = best;
                return true;
            }
            float available = _lanes.LaneLength[lane] - s;
            travelled += available > 0f ? available : 0f;
            int next = _lanes.ChooseSuccessor(lane, choice);
            if (next < 0) {
                return false;
            }
            lane = next;
            s = 0f;
            choice = -1;
        }
        return false;
    }

    private void MarkLimitDirty(int lane) {
        if (_dirtyStamp[lane] == _dirtyStampValue) {
            return;
        }
        _dirtyStamp[lane] = _dirtyStampValue;
        _dirtyLanes.Add(lane);
    }

    /// <summary>Paints an accepted body's tail positions into every lane it spans (min wins).</summary>
    private void PaintAccepted(int lane, float front, float length, int prevHint) {
        float remaining = length;
        int current = lane;
        float currentFront = front;
        int hint = prevHint;
        for (int depth = 0; depth < 4; depth++) {
            float tail = currentFront - remaining;
            if (tail < _limit[current]) {
                _limit[current] = tail;
                MarkLimitDirty(current);
            }
            if (tail >= 0f) {
                return;
            }
            remaining = -tail;
            int previous = _lanes.ChoosePredecessor(current, hint);
            if (previous < 0) {
                return;
            }
            hint = current;
            current = previous;
            currentFront = _lanes.LaneLength[current];
            if (currentFront <= 0f) {
                return;
            }
        }
    }

    // ------------------------------------------------------------------ G recycle / poses

    private void RecycleSink() {
        if (!_settings.AutoRecycleSink) {
            return;
        }
        for (int slot = _vehicles.Count - 1; slot >= 0; slot--) {
            if (_vehicles.State[slot] != TrafficEntityState.Active) {
                continue;
            }
            int lane = _vehicles.FrontLane[slot];
            if (!_lanes.IsSink(lane)) {
                continue;
            }
            float laneLength = _lanes.LaneLength[lane];
            if (_vehicles.FrontS[slot] < laneLength - 0.1f) {
                continue;
            }
            _vehicles.State[slot] = TrafficEntityState.Retiring;
            Emit(TrafficEventKind.Retired, _vehicles.GetId(slot), lane, _vehicles.FrontS[slot], (int)TrafficRecycleReason.Sink);
            _vehicles.RemoveAt(slot);
            _stats.Retired++;
        }
    }

    private void AccumulateStats() {
        int greenWaits = 0;
        for (int slot = 0; slot < _vehicles.Count; slot++) {
            if (_vehicles.State[slot] != TrafficEntityState.Active) {
                continue;
            }
            int lane = _vehicles.FrontLane[slot];
            if (lane < 0 || lane >= _lanes.LaneCount || _lanes.LaneJunction[lane] >= 0) {
                continue;
            }
            int intent = _vehicles.IntentSuccessor[slot];
            if ((uint)intent >= (uint)_lanes.LaneCount) {
                continue;
            }
            int junction = _lanes.LaneJunction[intent];
            if (junction < 0 || !_arbiter.HasSignalLane(intent) || _arbiter.IsStoppedBySignalLane(intent)) {
                continue;
            }
            // LaneStopLineS is -1 on this graph (stop lines are the lane end); use the same fallback as
            // ComputeBarrier so the counter measures the actual stop line.
            float stopLine = _lanes.LaneStopLineS[lane];
            float lineS = stopLine >= 0f ? stopLine : _lanes.LaneLength[lane];
            float gap = lineS - _vehicles.FrontS[slot];
            if (gap > -0.5f && gap < 2.5f && _vehicles.Speed[slot] < 0.4f) {
                greenWaits++;
            }
        }
        GreenStopLineWaitTicks = greenWaits;
        _stats.GreenStopLineWaitTicks = greenWaits;
        int active = 0;
        int stopped = 0;
        int emergency = 0;
        float maxSpeed = 0f;
        double sumSpeed = 0d;
        int obstacleBlocks = 0;
        int obstacleOverlaps = 0;
        for (int slot = 0; slot < _vehicles.Count; slot++) {
            if (_vehicles.State[slot] != TrafficEntityState.Active) {
                continue;
            }
            active++;
            float speed = _vehicles.Speed[slot];
            if (speed > maxSpeed) {
                maxSpeed = speed;
            }
            sumSpeed += speed;
            if (speed < 0.05f) {
                stopped++;
            }
            if (_vehicles.CandValid[slot]) {
                float accel = _vehicles.CandAccel[slot];
                if (accel <= -_settings.DefaultEmergencyDecel * 0.8f) {
                    emergency++;
                }
                if (_vehicles.CandReason[slot] == (byte)TrafficBlockReason.Obstacle) {
                    obstacleBlocks++;
                    if (_vehicles.CandLeaderDist[slot] <= 0f) {
                        obstacleOverlaps++;
                    }
                }
            }
        }
        _stats.ActiveVehicles = active;
        _stats.IntegratedVehicles = _committedCount;
        // RecycleSink may remove integrated cars after the commit, so active can be below the commit count;
        // the diagnostic must not go negative (it used to report e.g. -1 on sink-heavy ticks).
        _stats.StaticVehicles = Math.Max(0, active - _committedCount);
        _stats.StoppedVehicles = stopped;
        _stats.EmergencyBrakes = emergency;
        _stats.ObstacleBlocks = obstacleBlocks;
        _stats.ObstacleOverlaps = obstacleOverlaps;
        _stats.MaxSpeed = maxSpeed;
        _stats.MeanSpeed = active > 0 ? (float)(sumSpeed / active) : 0f;
        _stats.JunctionGrants = _arbiter.GrantCount;
        _stats.JunctionDenials = _arbiter.DenialCount;
        _stats.JunctionsHeld = _arbiter.HeldCount;
        _stats.JunctionHolders = _arbiter.HolderTotal;
        _stats.JunctionMaxConcurrentHolders = _arbiter.MaxConcurrentHolders;
        _stats.JunctionConcurrentGrants = _arbiter.ConcurrentGrants;
        _stats.JunctionConflictDenials = _arbiter.ConflictDenials;
        _stats.JunctionBusyDenials = _arbiter.BusyDenials;
        _stats.JunctionExitDenials = _arbiter.ExitDenials;
        _stats.JunctionUnknownOccupantDenials = _arbiter.UnknownOccupantDenials;
        _stats.JunctionGreenConflictDenials = _arbiter.GreenConflictDenials;
        _stats.JunctionGreenBusyDenials = _arbiter.GreenBusyDenials;
        _stats.JunctionGreenExitDenials = _arbiter.GreenExitDenials;
        _stats.JunctionGreenUnknownOccupantDenials = _arbiter.GreenUnknownOccupantDenials;
        _stats.JunctionSameMovementConflictDenials = _arbiter.SameMovementConflictDenials;
        _stats.JunctionCrossMovementConflictDenials = _arbiter.CrossMovementConflictDenials;
    }

    private void PublishPoses() {
        int count = _vehicles.Count;
        if (count > _posesA.Length) {
            _posesA = new PoseSnapshot[count];
            _posesB = new PoseSnapshot[count];
            _poseBuffer = _posesA;
        }
        PoseSnapshot[] target = ReferenceEquals(_poseBuffer, _posesA) ? _posesB : _posesA;
        _publishTarget = target;
        _executor.Range(count, _publishBody);
        _poseBuffer = target;
        _poseCount = count;
        _publishEpoch++;
        _hasPublished = true;
    }

    private sealed class PublishBody : ITrafficRangeBody {
        public readonly TrafficWorld World;

        public PublishBody(TrafficWorld world) => World = world;

        public void Execute(int start, int end) => World.PublishPoseRange(start, end);
    }

    /// <summary>Pose publish for slots [start, end). Writes only per-slot columns / its own pose entry.</summary>
    private void PublishPoseRange(int start, int end) {
        PoseSnapshot[] target = _publishTarget;
        for (int slot = start; slot < end; slot++) {
            FillPose(slot, out PoseSnapshot pose);
            target[slot] = pose;
            _vehicles.CentreLane[slot] = pose.LaneId;
            _vehicles.CentreS[slot] = pose.S;
            _vehicles.Position[slot] = pose.Position;
            _vehicles.Forward[slot] = pose.Forward;
        }
    }

    private void FillPose(int slot, out PoseSnapshot pose) {
        ComputePose(slot, out Vec3 position, out Vec3 forward, out int centreLane, out float centreS);
        TrafficPoseFlags flags = _vehicles.Flags[slot];
        if (_vehicles.State[slot] == TrafficEntityState.Incident) {
            flags |= TrafficPoseFlags.CollisionTakeover;
        } else if (_vehicles.WaitingAtSignal[slot]) {
            // Stop-line car and every blocked low-speed follower (propagated by UpdateSignalQueue): the
            // Director must not count the red phase as a stuck jam for any of them.
            flags |= TrafficPoseFlags.WaitingAtSignal;
        }
        pose = new PoseSnapshot {
            Id = _vehicles.Id[slot],
            Generation = _vehicles.Generation[slot],
            Slot = slot,
            Position = position,
            Forward = forward,
            Up = TrafficVec.UpFromForwardRight(forward, TrafficVec.RightFromForward(forward, TrafficVec.WorldUp)),
            Speed = _vehicles.Speed[slot],
            S = centreS,
            LaneId = centreLane,
            Flags = flags,
            WheelAngleRad = _vehicles.WheelAngle[slot],
            Odometer = _vehicles.Odometer[slot],
        };
    }

    private void ComputePose(int slot, out Vec3 position, out Vec3 forward, out int centreLane, out float centreS) {
        int lane = _vehicles.FrontLane[slot];
        float half = _vehicles.Length[slot] * 0.5f;
        _lanes.Retreat(lane, _vehicles.FrontS[slot], half, _vehicles.PrevLaneHint[slot], out centreLane, out centreS);
        if (!_lanes.TryGetFrame(centreLane, centreS, out position, out forward)) {
            position = new Vec3(0f, 0f, 0f);
            forward = new Vec3(0f, 0f, 1f);
            centreLane = lane;
            centreS = TrafficMath.Clamp(_vehicles.FrontS[slot] - half, 0f, _lanes.LaneLength[lane]);
        }
    }

    private TrafficTickOutput Finish(int tick, bool stale) {
        _output = new TrafficTickOutput {
            TickId = tick,
            PublishEpoch = _publishEpoch,
            ActiveVehicles = _stats.ActiveVehicles,
            EventCount = _eventCount,
            StaleEpoch = stale,
            Stats = _stats,
            Times = _times,
        };
        return _output;
    }

    // ------------------------------------------------------------------ diagnostics

    /// <summary>
    /// Post-commit audit: rebuilds the occupancy from committed state and reports bodies whose
    /// footprints overlap along a lane. Must stay at 0 for the P2 gate; also returns the minimum
    /// bumper-to-tail gap observed (metres).
    /// </summary>
    public int AuditOverlaps(out float minGap) => AuditOverlaps(out minGap, null);

    /// <summary>
    /// Same audit, additionally collecting every bumper-to-tail gap observed along a lane (metres).
    /// Read-only diagnostic API used by the P4 real-map benchmark for its spacing distribution.
    /// </summary>
    public int AuditOverlaps(out float minGap, List<float>? gapSamples) {
        // Dedicated snapshot: the diagnostic must not clobber the live occupancy (which the next tick reads
        // only after a rebuild, but a mid-tick/editor inspection or a second audit would otherwise corrupt).
        LaneOccupancy occupancy = _auditOccupancy;
        occupancy.BeginBuild();
        for (int slot = 0; slot < _vehicles.Count; slot++) {
            TrafficEntityState state = _vehicles.State[slot];
            // Match BuildOccupancy: an Incident wreck is owned by the physics bridge and no longer sits at
            // its frozen pre-collision lane pose, so auditing it here reported phantom overlaps.
            if (state == TrafficEntityState.Active) {
                occupancy.CountVehicleSpan(_vehicles.FrontLane[slot], _vehicles.FrontS[slot], _vehicles.Length[slot],
                    _vehicles.PrevLaneHint[slot]);
            }
        }
        occupancy.AllocateLanes(0);
        for (int slot = 0; slot < _vehicles.Count; slot++) {
            TrafficEntityState state = _vehicles.State[slot];
            if (state == TrafficEntityState.Active) {
                occupancy.EmitVehicleSpan(_vehicles.FrontLane[slot], _vehicles.FrontS[slot], _vehicles.Length[slot],
                    _vehicles.Speed[slot], _vehicles.Id[slot], _vehicles.PrevLaneHint[slot]);
            }
        }
        occupancy.EndBuild();

        int violations = 0;
        minGap = float.PositiveInfinity;
        for (int lane = 0; lane < _lanes.LaneCount; lane++) {
            int count = occupancy.LaneEntryCount(lane);
            for (int k = 0; k + 1 < count; k++) {
                float frontBehind = occupancy.EntryFront(lane, k);
                float tailAhead = occupancy.EntryTail(lane, k + 1);
                float gap = tailAhead - frontBehind;
                gapSamples?.Add(gap);
                if (gap < minGap) {
                    minGap = gap;
                }
                if (gap < -1e-3f) {
                    violations++;
                }
            }
        }
        return violations;
    }

    /// <summary>Order-independent state hash (lane, position, speed, identity) for determinism tests.</summary>
    public ulong ComputeStateHash() {
        ulong hash = 14695981039346656037UL;
        for (int slot = 0; slot < _vehicles.Count; slot++) {
            hash = HashMix(hash, (ulong)_vehicles.Id[slot]);
            hash = HashMix(hash, (ulong)_vehicles.Generation[slot]);
            hash = HashMix(hash, (ulong)(uint)_vehicles.State[slot]);
            hash = HashMix(hash, (ulong)(uint)_vehicles.FrontLane[slot]);
            hash = HashMix(hash, (ulong)(long)MathF.Round(_vehicles.FrontS[slot] * 1000f));
            hash = HashMix(hash, (ulong)(long)MathF.Round(_vehicles.Speed[slot] * 1000f));
            hash = HashMix(hash, (ulong)(long)MathF.Round(_vehicles.CentreS[slot] * 1000f));
        }
        return hash;
    }

    private static ulong HashMix(ulong hash, ulong value) {
        hash ^= value;
        hash *= 1099511628211UL;
        return hash;
    }

    public void FillActiveIds(System.Collections.Generic.List<TrafficId> destination) {
        if (destination is null) {
            throw new ArgumentNullException(nameof(destination));
        }
        for (int slot = 0; slot < _vehicles.Count; slot++) {
            if (_vehicles.State[slot] == TrafficEntityState.Active) {
                destination.Add(_vehicles.GetId(slot));
            }
        }
    }
}
