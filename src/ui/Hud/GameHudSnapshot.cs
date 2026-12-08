using System.Collections.Generic;
using BusDriver.Core.Game;
using BusDriver.Vehicle;

namespace BusDriver.UI.Hud;

/// <summary>
/// Immutable view-model snapshot of a bus route mission, consumed by <see cref="GameHudView"/>.
/// This is deliberately engine-agnostic data (no Godot types): the live controller fills it in
/// <c>GameHudView._Process</c>, while headless self-tests fabricate snapshots and call
/// <see cref="GameHudView.ApplySnapshot(in GameHudSnapshot)"/> directly.
/// </summary>
public struct GameHudSnapshot {
    /// <summary>True when a route session is available; otherwise all route fields are defaults.</summary>
    public bool HasSession;

    public string MissionId;
    public RouteSessionPhase Phase;
    public int StopCount;
    public float ElapsedSeconds;
    public int TimeLimit;
    public int NextStopIndex;
    public string NextStopLabel;
    public float DistanceToNextStop;
    public float ArrivalRadius;
    public float LegProgress;
    public float RemainingRouteDistance;
    public float StopAngleSignedDegrees;
    public bool StopAligned;
    public float HeadingToleranceDegrees;
    public bool Finished;

    public bool Dwelling;
    public float DwellRemainingSeconds;

    public bool TimetableAvailable;
    public float SegmentRemainingSeconds;
    public bool SegmentLate;
    public bool HasScheduleDelta;
    public float ScheduleDeltaSeconds;

    public DoorState DoorsState;
    public float DoorOpenFraction;
    public bool DoorsInterlockDisabled;
    public bool HandbrakeEngaged;

    public bool DockingReady;
    public float SpeedMs;
    public float StoppedSpeedMs;
    public float StopHoldSeconds;
    public float RequiredStoppedSeconds;

    /// <summary>Engine RPM shown by the classic tachometer (motor RPM on a battery-electric vehicle).</summary>
    public float EngineRpm;
    /// <summary>Display gear: -1 reverse, 0 neutral, 1..N forward (electrified vehicles: selector direction).</summary>
    public int Gear;
    /// <summary>Driver-facing gear label (N / R / 1..N; D/R/N selector on electrified vehicles).</summary>
    public string GearLabel;
    /// <summary>Service-brake application [0,1] (air-brake line pressure over the full-scale pressure).</summary>
    public float BrakeFraction;

    /// <summary>Filtered body longitudinal acceleration in g (positive = forward).</summary>
    public float LongitudinalG;
    /// <summary>Filtered body lateral acceleration in g (positive = vehicle right).</summary>
    public float LateralG;
    /// <summary>Filtered longitudinal jerk in m/s³.</summary>
    public float JerkMs3;
    /// <summary>Passenger satisfaction 0..100 (100 = comfortable ride).</summary>
    public float RideSatisfaction;
    /// <summary>Number of intensive-braking edges (original 0x0C) seen so far.</summary>
    public int HarshBrakingCount;

    public int PassengersOnBoard;
    public int PassengerCapacity;
    public int PassengersTransported;

    public int DisplayedScorePercent;
    public int BonusPoints;
    public int PenaltyPoints;
    public int FinalScore;
    /// <summary>Running driving points (bonuses minus penalties) shown by the classic HUD.</summary>
    public int ScorePoints;
    /// <summary>Running total score: passengers + punctuality + driving points.</summary>
    public int TotalScore;

    /// <summary>
    /// Score ledger dispatch log (accepted and filtered entries in order). The classic HUD reads
    /// newly accepted entries to play the original penalty/bonus popup and scrolling description.
    /// </summary>
    public IReadOnlyList<ScoreLogEntry> ScoreLog;
    /// <summary>Number of entries in <see cref="ScoreLog"/>; cheap change detector for the HUD.</summary>
    public int ScoreLogCount;

    public string Message;

    public bool HasDebriefing;
    public string[] DebriefingLines;

    public bool HasSave;
    public int SaveRank;
    public string[] HighScoreRows;
    public bool AwaitingPlayerName;
}
