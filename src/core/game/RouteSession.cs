using System;
using System.Collections.Generic;
using System.Linq;
using BusDriver.Core;
using BusDriver.Core.traffic.simulation;

namespace BusDriver.Core.Game;

public enum RouteSessionPhase {
    Idle,
    /// <summary>Driving towards <see cref="RouteSession.NextStopIndex"/>.</summary>
    EnRoute,
    /// <summary>Stopped at the next stop; boarding/alighting service in progress.</summary>
    AtStop,
    Finished,
}

public enum RouteSessionEventType {
    MissionStarted,
    StopArrived,
    StopCompleted,
    SegmentLate,
    WrongStop,
    MissionFinished,
    /// <summary>Collision/accident reported by the physics layer (original event 0x0C).</summary>
    Collision,
    /// <summary>
    /// Measured intensive braking (same original event 0x0C, whose HUD token is
    /// <c>@@ui_intensive_braking@@</c>). Raised when the passenger-comfort sampler's longitudinal
    /// deceleration crosses <see cref="RideComfortSampler.HarshBrakingThresholdG"/>.
    /// </summary>
    HarshBraking,
    /// <summary>Signalised junction crossed on the group's green phase (original event 0x0F, +30).</summary>
    TrafficRuleObeyed,
    /// <summary>Signalised junction crossed while the group was red (original event 0x0E, -200).</summary>
    TrafficRuleViolated,
    /// <summary>Stop-approach precision reward (original event 0x15).</summary>
    StopPrecision,
    /// <summary>Hard-impact accumulator crossed its threshold (original event 0x03, -40).</summary>
    Impact,
    /// <summary>
    /// The bus drove past its target stop without serving it. Project-defined trigger: the retail
    /// 0x01 emitter sits in the normal stop-service path, so a skipped stop is mapped onto the same
    /// per-stop counter (see <see cref="RouteSession.ReportStopSkipped"/>).
    /// </summary>
    StopSkipped,
    /// <summary>Waiting passengers could not board (capacity) and were left at the stop (0x01).</summary>
    PassengersLeftBehind,
    /// <summary>Signalised approach entered while the group was red (original event 0x07, -10).</summary>
    TrafficLightPenalty,
    /// <summary>Signalised approach entered while the group was green (original event 0x09, +10).</summary>
    TrafficLightReward,
}

public sealed class RouteSessionEvent {
    public RouteSessionEventType Type;
    public int StopIndex = -1;
    public float ElapsedSeconds;
    public string Message = "";
}

public sealed class StopArrivalResult {
    public bool Accepted;
    public int StopIndex;
    public int PassengersLeaving;
    public int PassengersBoarding;
    public int PassengersOnBoard;
    public int PassengersTransported;
    /// <summary>Waiting passengers that could not board because the bus was full (0x01).</summary>
    public int PassengersLeftBehind;
    public bool SegmentWasLate;
    public string RejectReason = "";
}

/// <summary>
/// Engine-independent bus-lane route runtime: ordered stop progression, segment countdown
/// (+0xe8 in the original), passenger exchange and score events. The Godot RouteDriveController
/// feeds it the vehicle position/speed and the stop-detection results; all rules live here so they
/// are covered by headless tests.
///
/// <para><b>Timetable semantics</b> (see docs/vehicle-route-driving-design.md §7.1 and the original
/// exe evidence): <c>driving_times[i]</c> is the travel time from stop i to stop i+1 and
/// <c>bus_stop_times[i]</c> is the dwell at stop i. For a route with a complete timetable the
/// segment countdown for leg i → i+1 starts at <c>driving_times[i] + bus_stop_times[i+1]</c> and
/// reaching 0 raises the original late event (0x02, -80). Routes whose data has
/// <c>driving_times: 0</c> / <c>bus_stop_times: 0</c> (city3r) run without any countdown, exactly
/// like the original.</para>
/// </summary>
public sealed class RouteSession {
    /// <summary>
    /// Collision lock (s) after an accepted 0x0C collision: the original sets
    /// <c>[actor+0x1A8] = -5.0</c> so the same actor cannot be scored again for 5 s.
    /// </summary>
    public const float CollisionLockSeconds = 5f;

    /// <summary>
    /// Minimum impact speed (m/s) for a physics contact to count as a collision. The original
    /// collision branch compares a 0.1 double (0x6AB188) whose unit is not proven; this project
    /// treats it as m/s (the physics bridge reports relative body speed).
    /// </summary>
    public const float MinCollisionImpactSpeedMs = 0.1f;

    /// <summary>
    /// Prison off-route radius (m). The original 0x0A branch (<c>FUN_004e35d0</c>, called from the
    /// prison controller tick <c>FUN_004e3e00</c>) compares the squared distance from the player to
    /// the current waypoint (<c>ctrl+0xDC..0xE4</c>) with 40000.0 (constant <c>0x6FE6E4</c>).
    /// </summary>
    public const float PrisonOffRouteRadiusMeters = 200f;

    /// <summary>
    /// Seconds between prison off-route penalties: the original timer (<c>ctrl+0x140</c>) resets to
    /// -10.0 (constant <c>0x66B9A8</c>) after every 0x0A emission.
    /// </summary>
    public const float PrisonOffRoutePenaltySeconds = 10f;

    /// <summary>Waypoint-proximity accumulator rate: <c>ctrl+0x128</c> moves ±5.0/s (0x6AB430).</summary>
    public const float PrisonOffRouteAccumulatorRate = 5f;

    /// <summary>Waypoint-proximity accumulator upper bound: 25.0 (0x6AB428).</summary>
    public const float PrisonOffRouteAccumulatorMax = 25f;

    /// <summary>
    /// Prison quest-marker speed ramp (m/s per second): the original quest handler
    /// <c>FUN_004e3730</c> advances the helicopter waypoint along the quest polyline at
    /// <c>ctrl+0x128</c>, which <c>FUN_004e35d0</c> moves by ±5.0/s (constant <c>0x6AB430</c>)
    /// depending on whether the player is within <see cref="PrisonOffRouteRadiusMeters"/> of it.
    /// </summary>
    public const float PrisonQuestMarkerSpeedRamp = 5f;

    /// <summary>Prison quest-marker speed cap: 25.0 m/s (constant <c>0x6AB428</c>).</summary>
    public const float PrisonQuestMarkerSpeedMax = 25f;

    /// <summary>
    /// Hard-impact accumulator threshold (original event 0x03): <c>FUN_004f7290</c> adds the squared
    /// contact magnitude to <c>[damage+0x20]</c> and emits <c>add_score(3, empty, 0)</c> once the sum
    /// exceeds 0.5, then resets the accumulator to -10.0.
    /// </summary>
    public const float ImpactPenaltyThreshold = 0.5f;

    /// <summary>Value the impact accumulator is reset to after an emission (constant <c>0xc1200000</c>, -10.0).</summary>
    public const float ImpactPenaltyReset = -10f;

    /// <summary>
    /// Segments shorter than this (0.0005, constant <c>0x6AB720</c>) are skipped by the original
    /// quest interpolation loop instead of producing a divide-by-zero progress step.
    /// </summary>
    public const float PrisonQuestSegmentEpsilonMeters = 0.0005f;

    /// <summary>
    /// Points per transported passenger in the debriefing total (observed original: 20 passengers →
    /// 1000 points, docs/scoring-parity-report.md §6).
    /// </summary>
    public const int PassengerPointsEach = 50;

    /// <summary>
    /// Points per punctuality percent in the debriefing total (observed original: 97% → 970 points).
    /// </summary>
    public const int PunctualityPointsPerPercent = 10;

    /// <summary>
    /// Stop-precision reward (original event 0x15) tuning, recovered from the decompiled
    /// <c>FUN_004e2150</c> and <c>FUN_004e20f0</c> (docs/scoring-parity-report.md §2/§10.6):
    /// each of the three falloff terms contributes 20 points and falls linearly from
    /// <c>…Full…</c> (full points) to <c>…Zero…</c> (zero points).
    /// </summary>
    public const float StopPrecisionMaxPerTerm = 20f;
    /// <summary>Lateral offset (m) still earning the full lateral term.</summary>
    public const float StopPrecisionLateralFullMeters = 0.25f;
    /// <summary>Lateral offset (m) at which the lateral term reaches zero.</summary>
    public const float StopPrecisionLateralZeroMeters = 0.5f;
    /// <summary>Longitudinal offset (m) still earning the full longitudinal term.</summary>
    public const float StopPrecisionLongitudinalFullMeters = 1f;
    /// <summary>Longitudinal offset (m) at which the longitudinal term reaches zero.</summary>
    public const float StopPrecisionLongitudinalZeroMeters = 2.5f;
    /// <summary>Heading error (deg) still earning the full heading term.</summary>
    public const float StopPrecisionHeadingFullDegrees = 11f;
    /// <summary>Heading error (deg) at which the heading term reaches zero.</summary>
    public const float StopPrecisionHeadingZeroDegrees = 23f;

    /// <summary>
    /// Arrival presentation window (seconds). Observed in the retail stop handler
    /// <c>FUN_004e1720</c>: <c>ctrl+0x90</c> is set to <c>6.0</c> on arrival and counts down every
    /// frame (<c>FUN_004e18b0</c>). Docs call the semantics "arrival stay timer" and note that the
    /// 6-second window plus the <c>ctrl+0x94</c> handle belong to the same arrival batch; whether it
    /// is exactly the boarding window remains an inference. This port uses it as the stop-camera /
    /// passenger-exchange presentation window (project-defined presentation, observed duration).
    /// </summary>
    public const float ArrivalPresentationSeconds = 6f;

    /// <summary>
    /// Debriefing total shown by the original result panel (observed sample:
    /// 20 passengers ×50 + 97% ×10 + (409 bonus − 0 penalty) = 2379). Kept as a public helper so
    /// the retail sample is covered by a direct assertion in the smoke tests.
    /// </summary>
    public static int ComputeTotalScore(int passengersTransported, int punctualityScore, int drivingScore) {
        return passengersTransported * PassengerPointsEach
               + punctualityScore * PunctualityPointsPerPercent
               + drivingScore;
    }

    /// <summary>
    /// One falloff term of the original 0x15 stop-precision reward: full <see cref="StopPrecisionMaxPerTerm"/>
    /// while <paramref name="value"/> stays inside <paramref name="full"/>, then linear down to 0 at
    /// <paramref name="zero"/>. Mirrors the decompiled <c>FUN_004e20f0</c>
    /// (<c>(1 - clamp((|x| - full) / (zero - full), 0, 1)) × max</c>).
    /// </summary>
    public static float ComputeStopPrecisionTerm(float value, float full, float zero) {
        float magnitude = MathF.Abs(value);
        float t = Math.Clamp((magnitude - full) / (zero - full), 0f, 1f);
        return StopPrecisionMaxPerTerm * (1f - t);
    }

    /// <summary>
    /// Value the original passes to <c>add_score(0x15, …)</c>: the sum of the lateral, longitudinal
    /// and heading falloff terms (each 0–20, so 0–60 total). Observed original values 52.48/55.91/
    /// 58.48/60.0 are consistent with this shape (docs/scoring-parity-report.md §2).
    /// </summary>
    public static float ComputeStopPrecisionValue(
        float lateralOffsetMeters,
        float longitudinalOffsetMeters,
        float headingErrorDegrees) {
        return ComputeStopPrecisionTerm(
                   lateralOffsetMeters, StopPrecisionLateralFullMeters, StopPrecisionLateralZeroMeters)
               + ComputeStopPrecisionTerm(
                   longitudinalOffsetMeters, StopPrecisionLongitudinalFullMeters, StopPrecisionLongitudinalZeroMeters)
               + ComputeStopPrecisionTerm(
                   headingErrorDegrees, StopPrecisionHeadingFullDegrees, StopPrecisionHeadingZeroDegrees);
    }

    readonly List<RouteSessionEvent> _events = [];
    /// <summary>Wrong-stop reports per stop index; 0x00 scores -100 × this count (per-stop counter).</summary>
    readonly int[] _wrongStopCounts;
    /// <summary>
    /// Per-stop waiting-passenger counter (<c>mission_data+0xC8[stop]</c>). The retail value equals
    /// <c>entering_passengers</c> and decreases while passengers board; a positive value left when
    /// the stop is closed out scores event 0x01 (value × −90) and is then cleared.
    /// </summary>
    readonly int[] _stopRemainingPassengers;
    /// <summary>Stops the bus drove past without serving (project-defined skip trigger).</summary>
    readonly bool[] _stopSkipped;
    float _collisionLockRemaining;
    float _offRouteTimerSeconds = -PrisonOffRoutePenaltySeconds;
    float _offRouteAccumulator;
    Vec3 _questMarkerPosition;
    int _questSegmentIndex;
    float _questSegmentProgress;
    float _questMarkerSpeed;
    bool _questMarkerInitialized;
    float _impactAccumulator;
    float _arrivalPresentationRemaining;
    int _leftBehindPassengers;
    int _leftBehindPoints;
    int _skippedStopCount;
    int _skippedStopPoints;

    public RouteDefinition Route { get; }
    public RouteSessionPhase Phase { get; private set; } = RouteSessionPhase.Idle;
    public float ElapsedSeconds { get; private set; }
    /// <summary>Index of the stop the bus is currently driving towards / serving.</summary>
    public int NextStopIndex { get; private set; }
    public int OriginStopIndex => 0;
    /// <summary>Seconds left in the current segment deadline; -1 when the route has no timetable.</summary>
    public float SegmentRemainingSeconds { get; private set; } = -1f;
    public bool TimetableActive => Route.TimetableAvailable;
    public bool SegmentLate { get; private set; }
    public int PassengersOnBoard { get; private set; }
    public int PassengersTransported { get; private set; }
    public int TotalBoarded { get; private set; }
    public int PassengerCapacity { get; }
    /// <summary>Mission score ledger, filtered by the route's controller type (bus-lane vs prison).</summary>
    public ScoreLedger Score { get; }

    /// <summary>
    /// Passenger-comfort sampler (longitudinal/lateral g and jerk). The scene feeds it the vehicle
    /// telemetry every physics step through <see cref="TickRideComfort"/>.
    /// </summary>
    public RideComfortSampler Comfort { get; } = new();

    /// <summary>Last comfort sample published by <see cref="TickRideComfort"/>.</summary>
    public RideComfortSample LatestComfort { get; private set; }

    /// <summary>Threshold edges seen by the sampler (including edges blocked by the 0x0C lock).</summary>
    public int HarshBrakingCount => Comfort.HarshBrakingCount;

    /// <summary>Intensive-braking edges that the ledger actually accepted (0x0C scored).</summary>
    public int HarshBrakingScoredCount { get; private set; }
    public IReadOnlyList<RouteSessionEvent> Events => _events;

    /// <summary>Seconds left before another 0x0C collision can be scored (0 = unlocked).</summary>
    public float CollisionLockRemainingSeconds => _collisionLockRemaining;

    /// <summary>
    /// Seconds left in the 6-second arrival presentation (observed <c>ctrl+0x90</c> = 6.0 at arrival,
    /// decremented every frame). 0 when not serving a stop or after the window.
    /// </summary>
    public float ArrivalPresentationRemainingSeconds => _arrivalPresentationRemaining;

    /// <summary>True while the 6-second arrival presentation window is running.</summary>
    public bool ArrivalPresentationActive =>
        Phase == RouteSessionPhase.AtStop && _arrivalPresentationRemaining > 0f;

    /// <summary>Passengers that could not board because the bus was full (capacity limit).</summary>
    public int LeftBehindPassengers => _leftBehindPassengers;

    /// <summary>Signed 0x01 points lost by capacity-limited passengers (negative, or 0 under prison policy).</summary>
    public int LeftBehindPoints => _leftBehindPoints;

    /// <summary>Number of stops the bus drove past without serving.</summary>
    public int SkippedStopCount => _skippedStopCount;

    /// <summary>Signed 0x01 points lost by skipped stops (negative, or 0 under prison policy).</summary>
    public int SkippedStopPoints => _skippedStopPoints;

    /// <summary>Waiting passengers still recorded for one stop (0 after service or skip).</summary>
    public int GetStopRemainingPassengers(int stopIndex) =>
        stopIndex >= 0 && stopIndex < _stopRemainingPassengers.Length
            ? _stopRemainingPassengers[stopIndex]
            : 0;

    /// <summary>
    /// Prison off-route timer (<c>ctrl+0x140</c>): starts at -10 s, advances while the player is more
    /// than <see cref="PrisonOffRouteRadiusMeters"/> away from the waypoint and resets on proximity.
    /// </summary>
    public float OffRouteTimerSeconds => _offRouteTimerSeconds;

    /// <summary>
    /// Prison waypoint-proximity accumulator (<c>ctrl+0x128</c>): +5/s within the radius (cap 25),
    /// -5/s beyond it (floor 0).
    /// </summary>
    public float OffRouteAccumulator => _offRouteAccumulator;

    /// <summary>
    /// Hard-impact accumulator (<c>[damage+0x20]</c>): every impact adds its squared magnitude and
    /// crossing <see cref="ImpactPenaltyThreshold"/> scores 0x03, resetting this to -10.
    /// </summary>
    public float ImpactAccumulator => _impactAccumulator;

    /// <summary>Current quest-marker segment index (prison routes; <c>ctrl+0x134</c> in the original).</summary>
    public int PrisonQuestSegmentIndex => _questSegmentIndex;

    /// <summary>Progress inside the current quest segment, 0..1 (<c>ctrl+0x12C</c>).</summary>
    public float PrisonQuestSegmentProgress => _questSegmentProgress;

    /// <summary>Current quest-marker speed in m/s (<c>ctrl+0x128</c>; ramps 5/s toward 25).</summary>
    public float PrisonQuestMarkerSpeed => _questMarkerSpeed;

    /// <summary>World position of the quest marker / current prison waypoint.</summary>
    public Vec3 PrisonQuestMarkerPosition => _questMarkerPosition;

    /// <summary>True once the marker was seeded from the first quest point.</summary>
    public bool PrisonQuestMarkerInitialized => _questMarkerInitialized;

    public bool IsFinished => Phase == RouteSessionPhase.Finished;
    public RouteStopDefinition? CurrentTargetStop =>
        NextStopIndex >= 0 && NextStopIndex < Route.Stops.Length ? Route.Stops[NextStopIndex] : null;

    /// <summary>Positive = behind the planned arrival time, negative = ahead. Null without timetable.</summary>
    public float? ScheduleDeltaSeconds {
        get {
            RouteStopDefinition? target = CurrentTargetStop;
            if (target == null || !TimetableActive || target.PlannedArrivalSeconds < 0) {
                return null;
            }
            return ElapsedSeconds - target.PlannedArrivalSeconds;
        }
    }

    public RouteSession(RouteDefinition route, int? passengerCapacity = null) {
        Route = route ?? throw new ArgumentNullException(nameof(route));
        if (route.Stops.Length == 0) {
            throw new MissionDataException(route.MissionId, "data_table", "线路没有站点，无法开始任务");
        }
        PassengerCapacity = passengerCapacity is > 0 ? passengerCapacity.Value : Math.Max(route.VehicleCapacity, 0);
        _wrongStopCounts = new int[route.Stops.Length];
        _stopRemainingPassengers = new int[route.Stops.Length];
        _stopSkipped = new bool[route.Stops.Length];
        for (int i = 0; i < route.Stops.Length; i++) {
            _stopRemainingPassengers[i] = Math.Max(route.Stops[i].EnteringPassengers, 0);
        }
        NextStopIndex = route.Stops.Length > 1 ? 1 : 0;
        // The original selects the add_score implementation from the mission controller type; the
        // prison controller filters most event ids before they reach the base dispatcher.
        Score = new ScoreLedger(MissionScoringPolicies.FromControllerKind(route.ControllerKind));
    }

    /// <summary>Begins the mission at the origin stop (stop 0).</summary>
    public void Start() {
        if (Phase != RouteSessionPhase.Idle) {
            throw new InvalidOperationException($"任务已开始（phase={Phase}）");
        }
        if (Route.Stops.Length <= 1) {
            FinishMission();
            return;
        }
        Phase = RouteSessionPhase.EnRoute;
        ResetSegmentCountdown(legFromStop: 0);
        Raise(RouteSessionEventType.MissionStarted, 0, "任务开始");
    }

    /// <summary>Advances clocks, countdown and score. <paramref name="speedMetersPerSecond"/> feeds the mileage score tick.</summary>
    public void Tick(float deltaSeconds, float speedMetersPerSecond) {
        if (deltaSeconds <= 0f || Phase == RouteSessionPhase.Finished) {
            return;
        }
        ElapsedSeconds += deltaSeconds;
        Score.Tick(deltaSeconds, speedMetersPerSecond);
        if (_collisionLockRemaining > 0f) {
            _collisionLockRemaining = MathF.Max(0f, _collisionLockRemaining - deltaSeconds);
        }
        if (_arrivalPresentationRemaining > 0f) {
            _arrivalPresentationRemaining = MathF.Max(0f, _arrivalPresentationRemaining - deltaSeconds);
        }

        if (Phase != RouteSessionPhase.EnRoute || !TimetableActive || SegmentRemainingSeconds <= 0f) {
            return;
        }

        SegmentRemainingSeconds -= deltaSeconds;
        if (SegmentRemainingSeconds > 0f) {
            return;
        }

        SegmentRemainingSeconds = 0f;
        if (SegmentLate) {
            return;
        }
        SegmentLate = true;
        Score.AddEvent(ScoreEvent.LateSegment);
        Raise(RouteSessionEventType.SegmentLate, NextStopIndex, "分段倒计时归零（晚点）");
    }

    /// <summary>
    /// Reports that the vehicle has arrived at <paramref name="stopIndex"/>. Only the expected next
    /// stop advances the session; a wrong stop is reported without score or progress (the original
    /// also only advances on the current target stop).
    /// </summary>
    public StopArrivalResult ArriveAtStop(int stopIndex) {
        var result = new StopArrivalResult {
            StopIndex = stopIndex,
            PassengersOnBoard = PassengersOnBoard,
            PassengersTransported = PassengersTransported,
        };

        if (Phase == RouteSessionPhase.Finished) {
            result.RejectReason = "任务已结束";
            return result;
        }
        if (Phase != RouteSessionPhase.EnRoute) {
            result.RejectReason = $"当前阶段 {Phase} 不接受到站";
            return result;
        }
        if (stopIndex != NextStopIndex) {
            result.RejectReason = $"不是当前目标站（目标 {NextStopIndex}）";
            int penalty = ReportWrongStop(stopIndex);
            if (penalty != 0) {
                result.RejectReason += $"；误停罚分 {penalty}";
            }
            Raise(RouteSessionEventType.WrongStop, stopIndex, result.RejectReason);
            return result;
        }

        RouteStopDefinition stop = Route.Stops[stopIndex];
        result.SegmentWasLate = SegmentLate;

        // Original passenger model: alight first (up to max_leaving_passengers) then board
        // entering_passengers, limited by the vehicle capacity (capacity_sitting + standing).
        int leaving = Math.Min(PassengersOnBoard, Math.Max(stop.MaxLeavingPassengers, 0));
        int remainingOnBoard = PassengersOnBoard - leaving;
        int capacity = PassengerCapacity > 0 ? PassengerCapacity : int.MaxValue;
        int waiting = Math.Max(_stopRemainingPassengers[stopIndex], 0);
        int boarding = Math.Clamp(waiting, 0, Math.Max(capacity - remainingOnBoard, 0));
        int leftWaiting = waiting - boarding;
        _stopRemainingPassengers[stopIndex] = leftWaiting;
        PassengersOnBoard = remainingOnBoard + boarding;
        PassengersTransported += leaving;
        TotalBoarded += boarding;

        // 0x01: the retail stop-service path emits the remaining per-stop counter (value × −90) and
        // then clears it. A capacity-limited stop leaves passengers behind and uses the same shape.
        ApplyLeftBehindPassengers(stopIndex, leftWaiting);

        result.Accepted = true;
        result.PassengersLeaving = leaving;
        result.PassengersBoarding = boarding;
        result.PassengersOnBoard = PassengersOnBoard;
        result.PassengersTransported = PassengersTransported;
        result.PassengersLeftBehind = leftWaiting;

        Phase = RouteSessionPhase.AtStop;
        _arrivalPresentationRemaining = ArrivalPresentationSeconds;
        // Bus-lane arrivals use 0x05; the prison controller's checkpoint path uses 0x06 (the only
        // arrival event its observed filter forwards).
        Score.AddEvent(Score.Policy == MissionScoringPolicy.Prison
            ? ScoreEvent.StopArrivedAlt
            : ScoreEvent.StopArrived);
        Raise(RouteSessionEventType.StopArrived, stopIndex,
            $"到达第 {stopIndex + 1}/{Route.StopCount} 站（{stop.StopId}）");
        return result;
    }

    /// <summary>
    /// Reports a physics collision with <paramref name="impactSpeedMetersPerSecond"/> and applies the
    /// original event 0x0C (-100, quality -0.2/-0.4). The original's 5 s actor lock
    /// (<c>[actor+0x1A8] = -5.0</c>) is modelled here: after an accepted hit no further collision is
    /// scored until <see cref="CollisionLockSeconds"/> elapse. The prison controller drops 0x0C, so the
    /// call returns false on those routes (the lock is only armed by an accepted event).
    /// <para>The lock is shared with <see cref="ReportHarshBraking"/> because both are the same
    /// original 0x0C event.</para>
    /// </summary>
    /// <returns>True when the collision was scored.</returns>
    public bool ReportCollision(float impactSpeedMetersPerSecond) {
        if (Phase == RouteSessionPhase.Finished) {
            return false;
        }
        if (_collisionLockRemaining > 0f) {
            return false;
        }
        if (impactSpeedMetersPerSecond < MinCollisionImpactSpeedMs) {
            return false;
        }

        bool accepted = Score.AddEvent(ScoreEvent.Collision, 0f);
        if (accepted) {
            _collisionLockRemaining = CollisionLockSeconds;
        }
        Raise(RouteSessionEventType.Collision, NextStopIndex,
            accepted
                ? $"碰撞（{impactSpeedMetersPerSecond:0.0} m/s）：事故罚分 -100"
                : $"碰撞（{impactSpeedMetersPerSecond:0.0} m/s）：本线路不计分");
        return accepted;
    }

    /// <summary>
    /// Scores one measured intensive-braking episode with the original 0x0C event (-100, quality
    /// -0.2/-0.4). The retail dispatcher's 0x0C description is <c>@@ui_intensive_braking@@</c>, so
    /// this shares <see cref="ReportCollision"/>'s 5 s actor lock: a collision and a braking episode
    /// cannot both score inside the same lock window. The prison controller filters 0x0C, so this
    /// returns false (and does not arm the lock) on prison routes.
    /// </summary>
    /// <param name="decelerationG">Measured braking deceleration in g (positive).</param>
    /// <param name="jerkMs3">Filtered longitudinal jerk at the edge, m/s³ (diagnostics only).</param>
    public bool ReportHarshBraking(float decelerationG, float jerkMs3) {
        if (Phase == RouteSessionPhase.Finished) {
            return false;
        }
        if (_collisionLockRemaining > 0f) {
            return false;
        }

        bool accepted = Score.AddEvent(ScoreEvent.Collision, 0f);
        if (accepted) {
            _collisionLockRemaining = CollisionLockSeconds;
            HarshBrakingScoredCount++;
        }
        Raise(RouteSessionEventType.HarshBraking, NextStopIndex,
            accepted
                ? $"急刹车（{decelerationG:0.00} g，jerk {jerkMs3:0.0} m/s³）：驾驶罚分 -100"
                : $"急刹车（{decelerationG:0.00} g）：本线路不计分");
        return accepted;
    }

    /// <summary>
    /// Feeds one physics step of vehicle telemetry to the passenger-comfort sampler and scores a
    /// threshold edge through <see cref="ReportHarshBraking"/>. Call once per physics step, after
    /// <see cref="Tick"/> so the 0x0C lock has already advanced. Returns true when the edge scored.
    /// </summary>
    public bool TickRideComfort(
        float deltaSeconds,
        float longitudinalAccelMs2,
        float lateralAccelMs2,
        float forwardSpeedMs,
        bool grounded = true) {
        if (deltaSeconds <= 0f || Phase == RouteSessionPhase.Finished) {
            return false;
        }

        RideComfortSample sample = Comfort.Sample(
            deltaSeconds, longitudinalAccelMs2, lateralAccelMs2, forwardSpeedMs, grounded);
        LatestComfort = sample;
        if (!sample.HarshBraking) {
            return false;
        }
        return ReportHarshBraking(decelerationG: -sample.LongitudinalG, jerkMs3: sample.JerkMs3);
    }

    /// <summary>
    /// Hard-impact accumulator (event 0x03, fixed -40). The original <c>FUN_004f7290</c> is called by
    /// the contact solver (<c>FUN_004801e0</c>) with the squared contact magnitude scaled by a global
    /// factor; it adds to <c>[damage+0x20]</c> and emits 0x03 only when the sum passes 0.5, resetting
    /// the accumulator to -10.0. The magnitude scale is a project-defined calibration because the
    /// original unit was not recovered (see parity report §10.7).
    /// </summary>
    public bool ReportImpact(float impactMagnitude) {
        if (Phase == RouteSessionPhase.Finished || impactMagnitude <= 0f) {
            return false;
        }

        _impactAccumulator += impactMagnitude;
        if (_impactAccumulator <= ImpactPenaltyThreshold) {
            return false;
        }

        _impactAccumulator = ImpactPenaltyReset;
        bool accepted = Score.AddEvent(ScoreEvent.SchedulePressure, 0f);
        Raise(RouteSessionEventType.Impact, NextStopIndex,
            accepted ? "撞击累积超限：撞击罚分 -40" : "撞击累积超限：本线路不计分");
        return accepted;
    }

    /// <summary>
    /// Prison-only off-route penalty (event 0x0A, fixed -10). The original call graph is
    /// <c>FUN_004e3e00</c> (prison controller tick) → <c>FUN_004e35d0</c>: it measures the player
    /// against the current waypoint (<c>ctrl+0xDC..0xE4</c>, seeded from a node position by the prison
    /// controller init and later updated by the quest handler). Within
    /// <see cref="PrisonOffRouteRadiusMeters"/> the timer resets to -10 s and the accumulator grows by
    /// 5/s (cap 25); beyond the radius the accumulator decays and the timer advances with dt, emitting
    /// 0x0A every <see cref="PrisonOffRoutePenaltySeconds"/>. The bus-lane controller has no call site
    /// for this function; this port feeds the distance to the next checkpoint as the waypoint proxy
    /// and treats the trigger as project-defined.
    /// </summary>
    /// <returns>True when this tick crossed the 10 s boundary and the ledger accepted 0x0A.</returns>
    public bool TickPrisonOffRoute(float deltaSeconds, float distanceToWaypointMeters) {
        if (Phase == RouteSessionPhase.Finished || Score.Policy != MissionScoringPolicy.Prison || deltaSeconds <= 0f) {
            return false;
        }

        if (distanceToWaypointMeters <= PrisonOffRouteRadiusMeters) {
            _offRouteAccumulator = MathF.Min(
                PrisonOffRouteAccumulatorMax,
                _offRouteAccumulator + deltaSeconds * PrisonOffRouteAccumulatorRate);
            _offRouteTimerSeconds = -PrisonOffRoutePenaltySeconds;
            return false;
        }

        _offRouteAccumulator = MathF.Max(
            0f, _offRouteAccumulator - deltaSeconds * PrisonOffRouteAccumulatorRate);
        // The original checks the timer before adding dt (0x4E36D8 compares 0.0 with ctrl+0x140, then
        // 0x4E3711 adds dt on the common tail), so the first 0x0A fires on the frame after the timer
        // reaches 0 and the reset -10.0 is followed by the same dt addition.
        bool penalized = false;
        if (_offRouteTimerSeconds >= 0f) {
            penalized = Score.AddEvent(ScoreEvent.TrafficManeuverPenalty, 0f);
            _offRouteTimerSeconds = -PrisonOffRoutePenaltySeconds;
        }
        _offRouteTimerSeconds += deltaSeconds;
        return penalized;
    }

    /// <summary>
    /// Advances the prison quest marker (the "helicopter" waypoint) along the quest polyline for this
    /// frame, mirroring <c>FUN_004e3730</c>: the marker speed (<c>ctrl+0x128</c>) ramps +5 m/s per
    /// second while the player stays within <see cref="PrisonOffRouteRadiusMeters"/> of the marker and
    /// decays -5 m/s otherwise (cap 25, floor 0); the marker then advances along the
    /// <c>quest_point_item</c> nodes and clamps at the last one. The 0x0A off-route check compares the
    /// player against this marker, matching the original where the prison tick writes the marker into
    /// <c>ctrl+0xDC..0xE4</c>.
    /// </summary>
    /// <returns>True when the marker exists and moved this frame.</returns>
    public bool TickPrisonQuestPath(float deltaSeconds, Vec3 playerPosition) {
        IReadOnlyList<Vec3> path = Route.QuestPointPositions;
        if (Score.Policy != MissionScoringPolicy.Prison || path.Count == 0 || deltaSeconds <= 0f ||
            Phase == RouteSessionPhase.Finished) {
            return false;
        }

        if (!_questMarkerInitialized) {
            _questMarkerPosition = path[0];
            _questSegmentIndex = 0;
            _questSegmentProgress = 0f;
            _questMarkerSpeed = 0f;
            _questMarkerInitialized = true;
        }

        float markerDistance = Distance(playerPosition, _questMarkerPosition);
        _questMarkerSpeed = markerDistance <= PrisonOffRouteRadiusMeters
            ? MathF.Min(PrisonQuestMarkerSpeedMax, _questMarkerSpeed + deltaSeconds * PrisonQuestMarkerSpeedRamp)
            : MathF.Max(0f, _questMarkerSpeed - deltaSeconds * PrisonQuestMarkerSpeedRamp);

        float travel = _questMarkerSpeed * deltaSeconds;
        bool moved = false;
        while (travel > 0f && _questSegmentIndex < path.Count - 1) {
            Vec3 from = path[_questSegmentIndex];
            Vec3 to = path[_questSegmentIndex + 1];
            float segmentLength = Distance(from, to);
            if (segmentLength < PrisonQuestSegmentEpsilonMeters) {
                _questSegmentIndex++;
                _questSegmentProgress = 0f;
                _questMarkerPosition = path[_questSegmentIndex];
                continue;
            }

            float remaining = (1f - _questSegmentProgress) * segmentLength;
            float step = MathF.Min(travel, remaining);
            _questSegmentProgress += step / segmentLength;
            travel -= step;
            if (_questSegmentProgress >= 1f - 1e-6f) {
                _questSegmentIndex++;
                _questSegmentProgress = 0f;
                _questMarkerPosition = path[_questSegmentIndex];
            } else {
                _questMarkerPosition = new Vec3(
                    from.x + (to.x - from.x) * _questSegmentProgress,
                    from.y + (to.y - from.y) * _questSegmentProgress,
                    from.z + (to.z - from.z) * _questSegmentProgress);
            }
            moved = true;
        }
        return moved;
    }

    /// <summary>Player distance to the prison quest marker (the original 0x0A waypoint).</summary>
    public float DistanceToPrisonQuestMarker(Vec3 playerPosition) =>
        Distance(playerPosition, _questMarkerPosition);

    static float Distance(Vec3 a, Vec3 b) {
        float dx = a.x - b.x;
        float dy = a.y - b.y;
        float dz = a.z - b.z;
        return MathF.Sqrt(dx * dx + dy * dy + dz * dz);
    }

    /// <summary>
    /// Reports a signalised-junction crossing detected by <see cref="TrafficRuleTracker"/>. A green
    /// crossing applies the original event 0x0F (<c>+30</c>); a red crossing applies 0x0E
    /// (<c>−200</c>, quality <c>0.1/0.05</c>). The original fires no event for the yellow/transition
    /// slot, which is why <see cref="TrafficRuleOutcome.None"/> is ignored here. Prison routes filter
    /// both events through the scoring policy; the session events are still raised.
    /// </summary>
    /// <returns>True when the crossing was scored by the ledger.</returns>
    public bool ReportTrafficRule(TrafficRuleOutcome outcome) {
        if (Phase == RouteSessionPhase.Finished || outcome == TrafficRuleOutcome.None) {
            return false;
        }

        if (outcome == TrafficRuleOutcome.Obeyed) {
            bool accepted = Score.AddEvent(ScoreEvent.TrafficRuleObeyed, 0f);
            Raise(RouteSessionEventType.TrafficRuleObeyed, NextStopIndex,
                accepted ? "通过信号路口：遵守规则 +30" : "通过信号路口：本线路不计分");
            return accepted;
        }

        bool scored = Score.AddEvent(ScoreEvent.TrafficViolation, 0f);
        Raise(RouteSessionEventType.TrafficRuleViolated, NextStopIndex,
            scored ? "信号灯违规：交通违规 -200" : "信号灯违规：本线路不计分");
        return scored;
    }

    /// <summary>
    /// Reports entering the approach of a signalised junction, before its stop line. The retail pair
    /// 0x07 (−10) / 0x09 (+10) is emitted from the traffic signal update: both read the same
    /// per-approach float (<c>+0xB0</c>/<c>+0xAC</c>) and dedupe by approach index; the float is
    /// exactly 0 → 0x07, &gt; 0 → 0x09 (docs/scoring-parity-report.md §10.7). The physical meaning of
    /// that float is still unknown, so this port maps the observed pair onto the light state at
    /// approach entry: red → 0x07, green → 0x09, yellow → no event (the retail transition slot emits
    /// nothing for the crossing rule either). Trigger is project-defined; points are observed.
    /// </summary>
    /// <returns>True when the ledger accepted the event.</returns>
    public bool ReportTrafficLightApproach(TrafficLightState state) {
        if (Phase == RouteSessionPhase.Finished) {
            return false;
        }

        if (state == TrafficLightState.Green) {
            bool accepted = Score.AddEvent(ScoreEvent.TrafficReward, 0f);
            Raise(RouteSessionEventType.TrafficLightReward, NextStopIndex,
                accepted ? "接近信号路口：绿灯 +10" : "接近信号路口：本线路不计分");
            return accepted;
        }
        if (state == TrafficLightState.Red) {
            bool accepted = Score.AddEvent(ScoreEvent.TrafficLightPenalty, 0f);
            Raise(RouteSessionEventType.TrafficLightPenalty, NextStopIndex,
                accepted ? "接近信号路口：红灯 -10" : "接近信号路口：本线路不计分");
            return accepted;
        }
        return false;
    }

    /// <summary>
    /// Reports that the bus drove past its current target stop without serving it ("冲站").
    /// The retail 0x01 emitter sits in the normal stop-service path and scores the remaining
    /// per-stop passenger counter (<c>mission_data+0xC8[stop]</c> × −90) before clearing it
    /// (docs/scoring-parity-report.md §2). The retail skip behaviour itself is not evidenced, so
    /// this trigger is project-defined: the stop's whole waiting count is scored with the observed
    /// 0x01 shape, the stop is marked skipped, and the session advances to the next stop (the +100
    /// arrival reward is forfeited).
    /// </summary>
    /// <returns>The signed 0x01 points applied (≤ 0; 0 under the prison policy).</returns>
    public int ReportStopSkipped(int stopIndex) {
        if (Phase != RouteSessionPhase.EnRoute || stopIndex != NextStopIndex ||
            stopIndex < 0 || stopIndex >= Route.Stops.Length ||
            Score.Policy == MissionScoringPolicy.Prison) {
            return 0;
        }

        int waiting = Math.Max(_stopRemainingPassengers[stopIndex], 0);
        int points = ApplyMissedStopCounter(stopIndex, waiting);
        _stopSkipped[stopIndex] = true;
        _skippedStopCount++;
        _skippedStopPoints += points;
        Raise(RouteSessionEventType.StopSkipped, stopIndex,
            points != 0
                ? $"冲站：未服务第 {stopIndex + 1}/{Route.StopCount} 站（遗留 {waiting} 人，{points} 分）"
                : $"冲站：未服务第 {stopIndex + 1}/{Route.StopCount} 站");

        if (stopIndex + 1 >= Route.Stops.Length) {
            FinishMission();
            return points;
        }

        NextStopIndex = stopIndex + 1;
        Phase = RouteSessionPhase.EnRoute;
        ResetSegmentCountdown(legFromStop: stopIndex);
        return points;
    }

    /// <summary>True when the bus skipped this stop without serving it.</summary>
    public bool IsStopSkipped(int stopIndex) =>
        stopIndex >= 0 && stopIndex < _stopSkipped.Length && _stopSkipped[stopIndex];

    /// <summary>
    /// Scores the leftover waiting passengers of one stop with the original 0x01 shape
    /// (per-stop counter × −90) and clears the counter. Returns the signed points (0 when the
    /// counter is empty or the policy filters 0x01, e.g. prison).
    /// </summary>
    int ApplyMissedStopCounter(int stopIndex, int count) {
        _stopRemainingPassengers[stopIndex] = 0;
        if (count <= 0 || !Score.AddEvent(ScoreEvent.MissedCheckpoint, (float)count)) {
            return 0;
        }
        return ScoreEventCatalog.Get(ScoreEvent.MissedCheckpoint).PointsFor(count);
    }

    /// <summary>Capacity-limited stop: passengers could not board and stay behind (0x01).</summary>
    void ApplyLeftBehindPassengers(int stopIndex, int count) {
        if (count <= 0) {
            return;
        }
        int points = ApplyMissedStopCounter(stopIndex, count);
        _leftBehindPassengers += count;
        _leftBehindPoints += points;
        Raise(RouteSessionEventType.PassengersLeftBehind, stopIndex,
            points != 0
                ? $"容量不足：{count} 名乘客未上车（{points} 分）"
                : $"容量不足：{count} 名乘客未上车");
    }

    /// <summary>
    /// Reports how precisely the bus stopped relative to the next stop and applies the original
    /// event 0x15 (<c>value</c> = lateral/longitudinal/heading falloff sum, 0–60). The original emits
    /// it from the per-frame approach guidance (<c>FUN_004e1de0</c> → <c>FUN_004e2150</c>) while the
    /// bus is being aligned; this port triggers it once at the accepted arrival (project-defined
    /// trigger, observed value shape).
    /// </summary>
    /// <returns>The points scored (0 when the precision is outside the window or the route's policy
    /// filters 0x15, e.g. prison).</returns>
    public int ReportStopPrecision(
        float lateralOffsetMeters,
        float longitudinalOffsetMeters,
        float headingErrorDegrees) {
        if (Phase == RouteSessionPhase.Finished) {
            return 0;
        }

        float value = ComputeStopPrecisionValue(lateralOffsetMeters, longitudinalOffsetMeters, headingErrorDegrees);
        int points = ScoreEventCatalog.Get(ScoreEvent.VariableRewardUnexposed).PointsFor(value);
        if (points <= 0) {
            return 0;
        }

        bool accepted = Score.AddEvent(ScoreEvent.VariableRewardUnexposed, value);
        Raise(RouteSessionEventType.StopPrecision, NextStopIndex,
            accepted ? $"停靠精度奖励 +{points}" : "停靠精度奖励：本线路不计分");
        return accepted ? points : 0;
    }

    /// <summary>
    /// Counts a wrong-stop report for <paramref name="stopIndex"/> and applies the variable stop
    /// penalty (0x00: -100 × the per-stop report count). Returns the applied points (≤ 0, 0 when
    /// the route's scoring policy filters the event, e.g. prison).
    /// <para>
    /// Project-defined trigger: decompiling `FUN_0049a240` (docs/scoring-parity-report.md §2) shows
    /// the retail 0x00 is emitted from the normal stop-service path, with the value read from the
    /// per-stop counter `f[ctrl+0x7C]`; the retail wrong-stop behavior is not evidenced. We reuse the
    /// same rule shape (per-stop counter × -100) for the wrong-stop report.
    /// </para>
    /// </summary>
    int ReportWrongStop(int stopIndex) {
        if (stopIndex < 0 || stopIndex >= _wrongStopCounts.Length) {
            return 0;
        }
        int count = ++_wrongStopCounts[stopIndex];
        bool accepted = Score.AddEvent(ScoreEvent.VariableStopPenalty, (float)count);
        return accepted ? ScoreEventCatalog.Get(ScoreEvent.VariableStopPenalty).PointsFor(count) : 0;
    }

    /// <summary>Completes the stop service; called by the controller when boarding/alighting is done
    /// (e.g. after the planned dwell finished). Advances to the next leg or finishes the mission.</summary>
    public void CompleteStop() {
        if (Phase != RouteSessionPhase.AtStop) {
            throw new InvalidOperationException($"当前阶段 {Phase} 没有可完成的停站服务");
        }

        int served = NextStopIndex;
        Raise(RouteSessionEventType.StopCompleted, served, $"第 {served + 1} 站服务完成");

        if (served + 1 >= Route.Stops.Length) {
            FinishMission();
            return;
        }

        NextStopIndex = served + 1;
        Phase = RouteSessionPhase.EnRoute;
        ResetSegmentCountdown(legFromStop: served);
    }

    RouteDebriefing CreateDebriefing() {
        // recon/runtime-recon.md Q5: an empty driving_times/bus_stop_times array only removes the
        // per-segment countdown; the time-limit score still uses time_limit/bonus_time_limit.
        int punctualityScore = ScoreLedger.TimeLimitScore(ElapsedSeconds, Route.TimeLimit, Route.BonusTimeLimit);
        bool timeLimitsAvailable = Route.TimeLimit > 0 && Route.BonusTimeLimit > 0;
        int passengersPoints = PassengersTransported * PassengerPointsEach;
        int punctualityPoints = punctualityScore * PunctualityPointsPerPercent;
        // Observed original total (docs/scoring-parity-report.md §6): the running score
        // (Σbonus − Σpenalty) plus the passengers and punctuality components.
        int totalScore = ComputeTotalScore(PassengersTransported, punctualityScore, Score.FinalScore);
        // Observed retail prison result panel omits the passengers row (the prison controller
        // writes only the punctuality/bonus/penalty rows); see docs/scoring-parity-report.md §6.
        bool prisonRows = Route.ControllerKind == MissionControllerKind.Prison;
        var debriefing = new RouteDebriefing {
            MissionId = Route.MissionId,
            ControllerKind = Route.ControllerKind,
            TimetableAvailable = TimetableActive,
            PassengersTransported = PassengersTransported,
            PassengersPoints = passengersPoints,
            PunctualityScore = punctualityScore,
            PunctualityPoints = punctualityPoints,
            TotalScore = totalScore,
            MissionTimeSeconds = ElapsedSeconds,
            DrivingBonusPoints = Score.BonusPoints,
            DrivingPenaltyPoints = Score.PenaltyPoints,
            DrivingBonusCount = Score.BonusCount,
            DrivingPenaltyCount = Score.PenaltyCount,
            TimeLimitBonus = punctualityScore,
            FinalScore = Score.FinalScore,
            DisplayedScore = Score.DisplayedScore,
            DisplayedScorePercent = Score.DisplayedScorePercent,
            ArrivedStops = Score.ArrivedStopCount,
            LateSegments = Score.LateSegmentCount,
            MileageBonusCount = Score.MileageBonusCount,
            // S2 breakdown: points per source family, read back from the ledger's event totals.
            WrongStopCount = Score.GetEventCount(ScoreEvent.VariableStopPenalty),
            WrongStopPoints = Score.GetEventPoints(ScoreEvent.VariableStopPenalty),
            CollisionCount = Score.GetEventCount(ScoreEvent.Collision),
            CollisionPoints = Score.GetEventPoints(ScoreEvent.Collision),
            ViolationCount = Score.GetEventCount(ScoreEvent.TrafficViolation),
            ViolationPoints = Score.GetEventPoints(ScoreEvent.TrafficViolation),
            LateSegmentPoints = Score.GetEventPoints(ScoreEvent.LateSegment),
            MileageBonusPoints = Score.GetEventPoints(ScoreEvent.MileageNoCrash)
                + Score.GetEventPoints(ScoreEvent.MileageNoOffence)
                + Score.GetEventPoints(ScoreEvent.MileageNoUnhappy)
                + Score.GetEventPoints(ScoreEvent.Mileage),
            SkippedStopCount = _skippedStopCount,
            SkippedStopPoints = _skippedStopPoints,
            LeftBehindPassengers = _leftBehindPassengers,
            LeftBehindPoints = _leftBehindPoints,
        };
        var lines = new List<string>();
        if (!prisonRows) {
            lines.Add($"passengers transported: {debriefing.PassengersTransported} ({debriefing.PassengersPoints} points)");
        }
        lines.AddRange(new[] {
            timeLimitsAvailable
                ? $"punctuality: {debriefing.PunctualityScore}% ({debriefing.PunctualityPoints} points)"
                : "punctuality: n/a (time_limit/bonus_time_limit missing)",
            $"driving bonus: {Score.BonusCount} events (+{debriefing.DrivingBonusPoints})",
            $"driving penalty: {Score.PenaltyCount} events (-{debriefing.DrivingPenaltyPoints})",
            $"total score: {debriefing.TotalScore}",
        });
        debriefing.Lines = lines.ToArray();
        return debriefing;
    }

    /// <summary>Summary for the debriefing screen (also callable after the mission finished).</summary>
    public RouteDebriefing GetDebriefing() => CreateDebriefing();

    void FinishMission() {
        Phase = RouteSessionPhase.Finished;
        Raise(RouteSessionEventType.MissionFinished, Route.StopCount - 1, "任务完成");
    }

    void ResetSegmentCountdown(int legFromStop) {
        if (!TimetableActive || legFromStop < 0 || legFromStop + 1 >= Route.Stops.Length) {
            SegmentRemainingSeconds = -1f;
            SegmentLate = false;
            return;
        }
        int drive = Math.Max(Route.Stops[legFromStop].PlannedDriveSeconds, 0);
        int nextDwell = Math.Max(Route.Stops[legFromStop + 1].PlannedDwellSeconds, 0);
        SegmentRemainingSeconds = drive + nextDwell;
        SegmentLate = false;
    }

    void Raise(RouteSessionEventType type, int stopIndex, string message) {
        _events.Add(new RouteSessionEvent {
            Type = type,
            StopIndex = stopIndex,
            ElapsedSeconds = ElapsedSeconds,
            Message = message,
        });
    }
}
