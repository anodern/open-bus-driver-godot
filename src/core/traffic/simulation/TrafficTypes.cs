using System;

namespace BusDriver.Core.traffic.simulation;

/// <summary>
/// Stable reference to a simulated vehicle. <see cref="Id"/> is a monotonic serial that is never
/// reused; <see cref="Generation"/> additionally guards against a recycled slot. Slot indices must
/// never be stored by consumers — swap-remove moves them (design doc §3.1).
/// </summary>
public readonly struct TrafficId : IEquatable<TrafficId> {
    public readonly int Id;
    public readonly int Generation;

    public TrafficId(int id, int generation) {
        Id = id;
        Generation = generation;
    }

    public bool IsValid => Id >= 0;

    /// <summary>
    /// True for a real spawned entity handle (serial + nonzero generation). The struct's <c>default</c>
    /// value (0/0) is not a real handle: spawns start at generation 1, so it is used as the "no owner"
    /// sentinel for obstacle snapshots and occupancy entries.
    /// </summary>
    public bool IsOwner => Id >= 0 && Generation > 0;

    public static TrafficId None => new(-1, 0);

    public bool Equals(TrafficId other) => Id == other.Id && Generation == other.Generation;

    public override bool Equals(object? obj) => obj is TrafficId other && Equals(other);

    public override int GetHashCode() => unchecked(Id * 397 ^ Generation);

    public override string ToString() => $"#{Id}g{Generation}";
}

public enum TrafficLaneKind : byte {
    Road = 0,
    Connector = 1,
}

/// <summary>Lifecycle state of a simulated entity (stored as a byte column).</summary>
public enum TrafficEntityState : byte {
    Free = 0,
    /// <summary>Lane kinematics integrated every tick.</summary>
    Active = 1,
    /// <summary>Collision takeover latched: removed from integration, pose owned by the physics bridge.</summary>
    Incident = 2,
    /// <summary>Marked for removal at the next structure commit.</summary>
    Retiring = 3,
}

[Flags]
public enum TrafficPoseFlags : byte {
    None = 0,
    /// <summary>Normal lane-following vehicle.</summary>
    Lane = 0,
    /// <summary>Collision takeover latched (bridge owns the pose from now on).</summary>
    CollisionTakeover = 1,
    /// <summary>Post-collision dynamic body (P4 physics bridge).</summary>
    DynamicIncident = 2,
    /// <summary>Vehicle is pending recycle/despawn.</summary>
    RecyclePending = 4,
    /// <summary>
    /// The vehicle is stopped on a signal stop line (red light) this tick. The Director uses it to keep
    /// signal waits out of its stuck-recycle timer; a red phase must never look like a traffic jam.
    /// </summary>
    WaitingAtSignal = 8,
}

public enum TrafficRecycleReason : byte {
    None = 0,
    DespawnRequest = 1,
    Sink = 2,
    Stale = 3,
    WorldReset = 4,
}

public enum TrafficEventKind : byte {
    Spawned = 1,
    Retired = 2,
    IncidentTakeover = 3,
    SafetyCorrection = 4,
    BlockedByObstacle = 5,
    JunctionGranted = 6,
    JunctionDenied = 7,
    /// <summary>事故车恢复：车辆从 <see cref="TrafficEntityState.Incident"/> 回到 Active（具名恢复事件）。</summary>
    Rejoined = 8,
}

public enum JunctionSignalState : byte {
    Allow = 0,
    Stop = 1,
}

/// <summary>Per-tick published pose. One struct per vehicle, written into a double-buffered array.</summary>
public struct PoseSnapshot {
    public int Id;
    public int Generation;
    public int Slot;
    public Vec3 Position;
    public Vec3 Forward;
    public Vec3 Up;
    public float Speed;
    /// <summary>Centre offset along the current lane (m).</summary>
    public float S;
    public int LaneId;
    public TrafficPoseFlags Flags;
    public float WheelAngleRad;
    public float Odometer;
}

public struct TrafficEvent {
    public TrafficEventKind Kind;
    public TrafficId Id;
    public int LaneId;
    public float S;
    /// <summary>Small integer payload: recycle reason, junction id, correction centimetres, ...</summary>
    public int Data;
}

/// <summary>Counters for one logical tick. Pure diagnostics, no control flow depends on them.</summary>
public struct TrafficTickStats {
    public int ActiveVehicles;
    public int IntegratedVehicles;
    public int StaticVehicles;
    public int SafetyCorrections;
    /// <summary>Largest forward clamp applied by the safety commit, in metres.</summary>
    public float MaxCorrection;
    public int EmergencyBrakes;
    public int StoppedVehicles;
    public int JunctionGrants;
    public int JunctionDenials;
    /// <summary>Junctions that hold at least one permitted vehicle.</summary>
    public int JunctionsHeld;
    /// <summary>Total permitted holders across all junctions (>= <see cref="JunctionsHeld"/>).</summary>
    public int JunctionHolders;
    /// <summary>Largest number of concurrent holders inside one junction during the tick.</summary>
    public int JunctionMaxConcurrentHolders;
    /// <summary>Grants that joined a junction already holding another vehicle in the same tick.</summary>
    public int JunctionConcurrentGrants;
    /// <summary>Denials caused by a movement conflict (crossing / merging paths), not by exit capacity.</summary>
    public int JunctionConflictDenials;
    /// <summary>Denials because the junction already had its maximum number of concurrent holders.</summary>
    public int JunctionBusyDenials;
    /// <summary>Denials because the exit lane lacked room for the whole vehicle plus the exit margin.</summary>
    public int JunctionExitDenials;
    /// <summary>Denials because a junction lane carried a body that is not an arbiter holder (conservative).</summary>
    public int JunctionUnknownOccupantDenials;
    /// <summary>
    /// Vehicle-ticks spent stopped (or nearly) on the stop line of a GREEN signal junction — the
    /// user-visible "AI stops at a green light" counter (queue behind a leader is included).
    /// </summary>
    public int GreenStopLineWaitTicks;
    /// <summary>Denials of entry requests whose junction is signalised and currently green, by reason.</summary>
    public int JunctionGreenConflictDenials;
    public int JunctionGreenBusyDenials;
    public int JunctionGreenExitDenials;
    public int JunctionGreenUnknownOccupantDenials;
    /// <summary>Conflict denials where every conflicting holder used the same movement (pure following).</summary>
    public int JunctionSameMovementConflictDenials;
    /// <summary>Conflict denials caused by a crossing/merging holder movement.</summary>
    public int JunctionCrossMovementConflictDenials;
    public int ObstacleBlocks;
    /// <summary>Vehicles whose body already overlaps an obstacle interval (never clipped backwards).</summary>
    public int ObstacleOverlaps;
    public int LeaderSearches;
    public int Spawned;
    public int Retired;
    public int StaleRequests;
    /// <summary>Overlap violations found by the post-commit audit (must stay 0).</summary>
    public int OverlapViolations;
    public float MaxSpeed;
    public float MeanSpeed;

    public void Reset() => this = default;
}

/// <summary>
/// Wall-clock cost of each simulation stage for the most recent tick, in milliseconds. Filled only
/// when <see cref="TrafficSimSettings.EnableStageTiming"/> is set (the timestamps cost ~20 ns each);
/// the TrafficBench harness aggregates them into p50/p95/p99/max.
/// </summary>
public struct TrafficStageTimes {
    /// <summary>A: incidents latched, despawns and pending spawns committed.</summary>
    public float Structure;
    /// <summary>B: vehicle body spans + projected obstacle intervals, per-lane sorted CSR.</summary>
    public float Occupancy;
    /// <summary>C: intent refresh and per-junction request registration.</summary>
    public float Intents;
    /// <summary>D: junction arbitration (release + grants).</summary>
    public float Arbitration;
    /// <summary>E: perception + IDM / barrier decision (range parallel).</summary>
    public float Decisions;
    /// <summary>F: conservative safety commit (serial, downstream lanes first).</summary>
    public float Commit;
    /// <summary>G1: sink recycling.</summary>
    public float Recycle;
    /// <summary>G2: pose snapshot publish (double buffer + epoch bump).</summary>
    public float Publish;
    /// <summary>Whole tick, including input validation and stats accumulation.</summary>
    public float Total;

    public void Reset() => this = default;
}

/// <summary>
/// Read-only obstacle snapshot handed to the core each tick (player / incident bodies). The core
/// never sees Godot types; the bridge fills these structs on the main thread (impl-plan §4.5).
/// </summary>
public struct ObstacleSnapshot {
    public Vec3 Center;
    public Vec3 Forward;
    public Vec3 Right;
    public Vec3 Up;
    public float HalfLength;
    public float HalfWidth;
    public float HalfHeight;
    public Vec3 Velocity;
    /// <summary>0 = player, 1 = dynamic incident body, ...</summary>
    public int Kind;
    public int ExternalId;
    /// <summary>
    /// Owning traffic entity when the obstacle is an incident wreck (invalid for the player / trailer /
    /// static test bodies). The core uses it to (a) let a rejoin ignore its own projected wreck and
    /// (b) retire the projection in the same tick the vehicle returns to <see cref="TrafficEntityState.Active"/>.
    /// </summary>
    public TrafficId Owner;

    public static ObstacleSnapshot Create(
        Vec3 center,
        Vec3 forward,
        float halfLength,
        float halfWidth,
        float halfHeight,
        Vec3 velocity) {
        Vec3 f = TrafficVec.Normalize(forward);
        Vec3 right = TrafficVec.RightFromForward(f, TrafficVec.WorldUp);
        return new ObstacleSnapshot {
            Center = center,
            Forward = f,
            Right = right,
            Up = TrafficVec.UpFromForwardRight(f, right),
            HalfLength = halfLength > 0f ? halfLength : 0.1f,
            HalfWidth = halfWidth > 0f ? halfWidth : 0.1f,
            HalfHeight = halfHeight > 0f ? halfHeight : 0.1f,
            Velocity = velocity,
            Owner = TrafficId.None,
        };
    }
}

public struct IncidentRequest {
    public TrafficId Id;
    /// <summary>Relative impact speed (m/s) — informational, used by the P4 bridge.</summary>
    public float ImpactSpeed;
}

/// <summary>
/// 事故车恢复请求：把一辆已锁存（<see cref="TrafficEntityState.Incident"/>）的车辆放回车道模拟。
///
/// <para>由 Director 在运动学壳完成"回车道机动"后提交（见 docs/ai-traffic-p4-recovery.md）。
/// 核侧校验：lane 存在/可用/够长、<c>S</c> 与 <c>Speed</c> 有限、拒绝路口内部 lane、拒绝与同车道
/// 现有 Active 车重叠或间距小于 minGap 的位置；被拒的请求不改状态（车留在 Incident，调用方可重试）。</para>
/// </summary>
public struct RejoinRequest {
    public TrafficId Id;
    public int LaneId;
    /// <summary>车辆中心在 lane 上的纵向位置（米）；核侧夹取到 [半车长, laneLength − 半车长]。</summary>
    public float S;
    /// <summary>恢复瞬间的速度（m/s，通常为 0）；核侧按 <see cref="TrafficSimSettings.MaxSpeed"/> 清洗。</summary>
    public float Speed;
}

public struct JunctionSignal {
    public int JunctionId;
    public JunctionSignalState State;
}

/// <summary>
/// Everything the bridge/view layer feeds into one fixed tick. The struct is reused by the caller
/// (arrays are owned by the caller and only read); pass by <c>in</c>. All counts are authoritative:
/// array contents beyond a count are ignored.
/// </summary>
public struct TrafficTickInput {
    public int TickId;
    public int GraphVersion;
    public int WorldEpoch;
    public Vec3 PlayerPosition;
    public float ViewDistance;
    public ObstacleSnapshot[] Obstacles;
    public int ObstacleCount;
    public IncidentRequest[] Incidents;
    public int IncidentCount;
    /// <summary>事故车回车道请求（只接受 <see cref="TrafficEntityState.Incident"/> 的 id）。</summary>
    public RejoinRequest[] Rejoins;
    public int RejoinCount;
    public TrafficId[] Despawns;
    public int DespawnCount;
    public JunctionSignal[] Signals;
    public int SignalCount;

    /// <summary>
    /// Empty input: no player, no obstacles, no requests. The default player position is far outside
    /// any baked lane (the view check measures XZ distance, so a large negative Y alone would still
    /// sit on top of a lane running through the origin).
    /// </summary>
    public static TrafficTickInput Create() => new() {
        PlayerPosition = new Vec3(0f, 0f, -1000000f),
        Obstacles = Array.Empty<ObstacleSnapshot>(),
        Incidents = Array.Empty<IncidentRequest>(),
        Rejoins = Array.Empty<RejoinRequest>(),
        Despawns = Array.Empty<TrafficId>(),
        Signals = Array.Empty<JunctionSignal>(),
    };
}

public struct TrafficTickOutput {
    public int TickId;
    public int PublishEpoch;
    public int ActiveVehicles;
    public int EventCount;
    /// <summary>True when the input carried a graph/world epoch different from the simulation's.</summary>
    public bool StaleEpoch;
    public TrafficTickStats Stats;
    /// <summary>Per-stage wall clock; all zeros unless <see cref="TrafficSimSettings.EnableStageTiming"/>.</summary>
    public TrafficStageTimes Times;
}

/// <summary>Explicit spawn request. Zero-valued tuning fields fall back to <see cref="TrafficSimSettings"/>.</summary>
public struct SpawnRequest {
    public int LaneId;
    /// <summary>Centre position along the lane (m).</summary>
    public float S;
    public float Speed;
    public float Length;
    public float Width;
    public float Height;
    public float MaxAccel;
    public float ComfortDecel;
    public float EmergencyDecel;
    public float TimeHeadway;
    public float MinGap;
    public float DesiredSpeedFactor;
    /// <summary>When false the spawn is rejected if inside the player view radius (design doc §8.2).</summary>
    public bool AllowVisible;
    /// <summary>Skip the gap / overlap validation (used by benchmarks that pre-place a packed lane).</summary>
    public bool SkipGapCheck;

    public static SpawnRequest Create(int laneId, float s, float speed) => new() {
        LaneId = laneId,
        S = s,
        Speed = speed,
        DesiredSpeedFactor = 1f,
    };
}

/// <summary>Tunables. Defaults are the P2 values agreed in impl-plan §4.6 (16 logical cores -> 4 workers).</summary>
public sealed class TrafficSimSettings {
    public int Seed = 0x5EED_1234;

    public int MaxVehicles = 4096;

    // Vehicle defaults (compact car; the bridge overrides per vehicle class from P4 assets).
    public float DefaultLength = 4.5f;
    public float DefaultWidth = 1.9f;
    public float DefaultHeight = 1.5f;
    public float DefaultMaxAccel = 1.6f;
    public float DefaultComfortDecel = 1.8f;
    public float DefaultEmergencyDecel = 4.0f;
    public float DefaultTimeHeadway = 1.2f;
    public float DefaultMinGap = 2.0f;

    /// <summary>Absolute cap for MBD-driven speeds; also used to sanitize external snapshots.</summary>
    public float MaxSpeed = 55f;

    // Perception / decision.
    public float LookaheadDistance = 80f;
    public int MaxSuccessorDepth = 12;
    public float JunctionRequestDistance = 30f;
    public float JunctionExitMargin = 2f;
    public float LateralAccelMax = 2.5f;

    // Safety commit.
    public float SafetyTolerance = 0.01f;

    // Obstacles.
    public bool EnableObstacles = true;
    public float ObstacleLateralPadding = 0.25f;
    /// <summary>How many ticks of obstacle motion to sweep into the blocked interval.</summary>
    public int ObstaclePredictionTicks = 3;
    public float ObstacleLookahead = 70f;

    // Lifecycle / streaming.
    public float ViewDistance = 600f;
    public float RecycleStopSpeed = 0.15f;
    public bool AutoRecycleSink = true;

    // Output.
    public float WheelBase = 2.8f;
    public float InitialOdometer = 0f;

    // Junction policy. The baked map carries no signal-phase data (lightTime semantics were never
    // established, so TrafficTickInput.Signals is empty on the real map), so a one-vehicle-per-junction
    // holder made every intersection behave like an all-way stop. Default: several conflict-free
    // movements may be granted at the same time (see JunctionConflicts); only crossing / merging paths
    // serialise.
    /// <summary>Restores the old one-vehicle-per-junction mutex (A/B switch and regression diagnostics).</summary>
    public bool WholeJunctionMutex = false;

    /// <summary>Upper bound of concurrent holders inside a single junction (ignored by the mutex mode).</summary>
    public int JunctionMaxHolders = 8;

    /// <summary>
    /// Lateral clearance (metres) below which two junction centre lines are considered conflicting.
    /// Vehicle bodies are ~1.9 m wide, so ~2 m is the physical threshold; the old lane-width formula
    /// (sum of half widths * 0.9 ≈ 3.2 m for 3.5 m lanes) marks most parallel connectors of one prefab as
    /// conflicting and degenerates back to an almost junction-wide mutex.
    /// </summary>
    public float JunctionConflictClearance = 2f;

    /// <summary>Use the old lane-width-based threshold instead of <see cref="JunctionConflictClearance"/> (A/B).</summary>
    public bool JunctionConflictUsesLaneWidths = false;

    // Parallelism. Workers = 0 (or negative) means auto: min(4, max(1, ProcessorCount - 2)) — the
    // impl-plan §4.6 default (16 logical cores -> 4). Only Workers == 1 pins the sequential reference
    // executor, which stays the functional default for small scenarios and the fallback when benchmarking
    // shows no win. Phase 2 also runs intent selection and pose publishing on this executor (not only the
    // decision stage); every stage body writes disjoint slot ranges, so worker count can only change
    // timing, never results.
    public int Workers = 0;
    /// <summary>Below this live-vehicle count the executor runs the stage body sequentially.</summary>
    public int MinVehiclesForParallel = 256;
    /// <summary>Enables per-stage wall-clock sampling (adds ~10 timestamp reads per tick).</summary>
    public bool EnableStageTiming = false;
}
