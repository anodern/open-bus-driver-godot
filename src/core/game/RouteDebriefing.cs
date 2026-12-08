namespace BusDriver.Core.Game;

/// <summary>Mission-completion summary (debriefing screen data).</summary>
public sealed class RouteDebriefing {
    public string MissionId = "";
    public bool TimetableAvailable;
    public int PassengersTransported;
    public float MissionTimeSeconds;
    public int DrivingBonusPoints;
    public int DrivingPenaltyPoints;
    /// <summary>Accepted bonus events (observed original result row 3 left column, "7").</summary>
    public int DrivingBonusCount;
    /// <summary>Accepted penalty events (observed original result row 4 left column, "0").</summary>
    public int DrivingPenaltyCount;
    public int TimeLimitBonus;
    /// <summary>
    /// Running mission score (mission_data+0x68 semantics: Σbonus − Σpenalty clamped to
    /// [−9999, 100000]). The original top bar shows this value during the run ("总分 409" in the
    /// observed debriefing screenshot) and <see cref="TotalScore"/> adds the passengers and
    /// punctuality components on top of it at mission end.
    /// </summary>
    public int FinalScore;
    /// <summary>
    /// Passengers-transported points, observed original debriefing row 1: transported count × 50
    /// (20 passengers → 1000).
    /// </summary>
    public int PassengersPoints;
    /// <summary>
    /// Punctuality score 0..100 (the 0..100 time-limit score, shown as "97%" on the observed
    /// original debriefing row 2).
    /// </summary>
    public int PunctualityScore;
    /// <summary>Punctuality points, observed original debriefing row 2: score × 10 (97% → 970).</summary>
    public int PunctualityPoints;
    /// <summary>
    /// Observed original debriefing total (2379 in the screenshot): passengers points + punctuality
    /// points + driving bonus − driving penalty. This is the value saved in the high-score row and
    /// shown as the result score, not <see cref="FinalScore"/> (which only covers the driving part).
    /// </summary>
    public int TotalScore;
    public float DisplayedScore;
    public int DisplayedScorePercent;
    /// <summary>
    /// Controller family that produced this debriefing. Observed retail difference
    /// (docs/scoring-parity-report.md §6): the prison controller writes three result rows and omits
    /// the passengers row, so the port hides that row for prison routes.
    /// </summary>
    public MissionControllerKind ControllerKind;
    public int ArrivedStops;
    public int LateSegments;
    public int MileageBonusCount;

    // ---- S2 scoring breakdown (one row per source family on the result panel) -------------------
    /// <summary>Penalty rows for wrong-stop events (score event 0x00, each stop escalates).</summary>
    public int WrongStopCount;
    /// <summary>Signed points applied by wrong-stop events (negative, or 0 under the prison policy).</summary>
    public int WrongStopPoints;
    /// <summary>Accepted 0x0C events: contact collisions and measured intensive braking.</summary>
    public int CollisionCount;
    /// <summary>Signed points applied by 0x0C events (negative).</summary>
    public int CollisionPoints;
    /// <summary>Accepted traffic-violation events (score event 0x0E).</summary>
    public int ViolationCount;
    /// <summary>Signed points applied by traffic-violation events (negative).</summary>
    public int ViolationPoints;
    /// <summary>Signed points applied by late-segment events (score event 0x02).</summary>
    public int LateSegmentPoints;
    /// <summary>Signed points applied by mileage awards (score events 0x11–0x14).</summary>
    public int MileageBonusPoints;
    /// <summary>Stops the bus drove past without serving (project-defined skip trigger, 0x01 shape).</summary>
    public int SkippedStopCount;
    /// <summary>Signed points applied by skipped stops (negative, or 0 under the prison policy).</summary>
    public int SkippedStopPoints;
    /// <summary>Waiting passengers left at stops because the bus was full (0x01).</summary>
    public int LeftBehindPassengers;
    /// <summary>Signed points applied by left-behind passengers (negative, or 0 under the prison policy).</summary>
    public int LeftBehindPoints;

    // ---- P3 electrified energy summary (zero on diesel missions) --------------------------------
    /// <summary>True when the mission vehicle had an electrified powertrain (BEV or parallel hybrid).</summary>
    public bool Electrified;
    /// <summary>Battery SOC at the start of the tracked mission window, [0,1].</summary>
    public float EnergyStartSoc;
    /// <summary>Battery SOC at mission finish (before depot charging), [0,1].</summary>
    public float EnergyEndSoc;
    /// <summary>Battery terminal energy consumed while driving the mission, kWh.</summary>
    public float EnergyConsumedKwh;
    /// <summary>Regen mechanical work recovered at the motor shaft while driving, kWh.</summary>
    public float EnergyRegenKwh;
    /// <summary>Battery terminal energy charged (regen + charger) while driving, kWh.</summary>
    public float EnergyChargedKwh;
    /// <summary>Auxiliary load energy while driving, kWh.</summary>
    public float EnergyAuxKwh;
    /// <summary>Distance driven by the mission vehicle's electrified adapter, km (teleport-safe).</summary>
    public float EnergyDistanceKm;
    /// <summary>Average battery-terminal consumption per travelled km, kWh/km (0 when no travel).</summary>
    public float EnergyKwhPerKm;
    /// <summary>Energy accepted during the end-of-route depot charge, kWh (0 when not charged).</summary>
    public float DepotChargedKwh;
    /// <summary>True when the end-of-route depot charge completed.</summary>
    public bool DepotChargeCompleted;
    /// <summary>Sidecar session-save path written for this mission (empty when not saved).</summary>
    public string EnergySavePath = "";
    /// <summary>True when the mission restored energy from a previous session file.</summary>
    public bool EnergyRestored;

    public string[] Lines = [];
}
