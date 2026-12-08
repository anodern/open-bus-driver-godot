using System;
using System.Collections.Generic;

namespace BusDriver.Core.Game;

/// <summary>
/// All original <c>add_score</c> event ids (dispatcher vtable +0x60 → FUN_004e0b70; the prison
/// controller wraps it with the filtering FUN_004e2fc0). Values are the ids the original dispatcher
/// receives; the names are descriptive and never claim more semantics than the recon evidence
/// supports. Per-event evidence and point tables live in docs/scoring-events-exe-recon.md.
/// </summary>
public enum ScoreEvent {
    /// <summary>0x00: value × −100; small per-stop counter branch (inference).</summary>
    VariableStopPenalty = 0x00,
    /// <summary>0x01: per-stop counter × −90; the counter is cleared after emission (runtime observed).</summary>
    MissedCheckpoint = 0x01,
    /// <summary>0x02: −80, segment countdown (ctrl+0xE8) reached 0.</summary>
    LateSegment = 0x02,
    /// <summary>0x03: −40, only when the segment index is ≥ 1; quality ratios 0.1/0.1 (inference, low).</summary>
    SchedulePressure = 0x03,
    /// <summary>0x04: +100, no emitter was found in the original (unknown).</summary>
    ArrivalRewardUnexposed = 0x04,
    /// <summary>0x05: +100, arrival reward (<c>@@ui_great_next_stop_name@@</c>).</summary>
    StopArrived = 0x05,
    /// <summary>0x06: +100, stop change / checkpoint reached (normalizes the stop progress first).</summary>
    StopArrivedAlt = 0x06,
    /// <summary>0x07: −10, 5 s cooldown (traffic.cpp; inference, low).</summary>
    TrafficLightPenalty = 0x07,
    /// <summary>0x08: +20, once per actor state (guard at actor+0x1A4).</summary>
    ActorReward = 0x08,
    /// <summary>0x09: +10, traffic.cpp state comparison (inference, low).</summary>
    TrafficReward = 0x09,
    /// <summary>0x0A: −10, prison off-route timer (observed emit site 0x4E36F3).</summary>
    TrafficManeuverPenalty = 0x0A,
    /// <summary>0x0B: −5, light penalty (inference, medium).</summary>
    MinorPenalty = 0x0B,
    /// <summary>
    /// 0x0C: −100, collision/accident or measured intensive braking (the HUD token is
    /// <c>@@ui_intensive_braking@@</c>); quality ratios 0.2/0.4; 5 s actor lock.
    /// </summary>
    Collision = 0x0C,
    /// <summary>0x0D: value, quality ratios 0.3/0.5; emitter at 0x4DF596, semantics unknown.</summary>
    VariableRulePenalty = 0x0D,
    /// <summary>0x0E: −200, traffic signal / road rule violation; quality ratios 0.1/0.05.</summary>
    TrafficViolation = 0x0E,
    /// <summary>0x0F: +30, traffic rule obeyed.</summary>
    TrafficRuleObeyed = 0x0F,
    /// <summary>0x10: vehicle crash severity, value -50/-100/-200 by impact speed; quality ratios 0.4/0.8 (observed).</summary>
    VariableRuleReward = 0x10,
    /// <summary>0x11: +15, first mileage dimension (mile_no_crash).</summary>
    MileageNoCrash = 0x11,
    /// <summary>0x12: +40, mileage dimension (mile_no_offence).</summary>
    MileageNoOffence = 0x12,
    /// <summary>0x13: +90, mileage dimension (mile_no_unhappy).</summary>
    MileageNoUnhappy = 0x13,
    /// <summary>0x14: +170, mileage dimension (mile_no_any; granted first by dimension order).</summary>
    Mileage = 0x14,
    /// <summary>
    /// 0x15: variable reward. Emit site 0x4E231A (<c>FUN_004e2150</c>) passes the sum of two
    /// curve outputs; runtime hook observed 52.48, 55.91, 58.48 and 60.0. The gameplay meaning
    /// of the summed quantity is still unknown.
    /// </summary>
    VariableRewardUnexposed = 0x15,
    /// <summary>
    /// 0x16: constant 0.0 no-op. Emit site 0x4E241E inside <c>FUN_004e2340</c>, the door-prompt
    /// function that formats <c>@@ui_open_door_prefix@@</c>/<c>@@ui_open_door_suffix@@</c>
    /// (observed 2026-11-14).
    /// </summary>
    OpenDoorHint = 0x16,
}

/// <summary>How well the original behaviour of a <see cref="ScoreEventRule"/> is evidenced.</summary>
public enum ScoreEventEvidence {
    /// <summary>Directly visible in the original binary (event id and point value).</summary>
    Observed,
    /// <summary>Structure inferred from the dispatcher/emitter; the confidence is on the rule.</summary>
    Inference,
    /// <summary>Event id exists in the dispatcher but no reliable semantics were recovered.</summary>
    Unknown,
}

/// <summary>
/// One row of the original <c>add_score</c> point table. Fixed-point events carry
/// <see cref="FixedPoints"/>; variable events (<see cref="Variable"/>) compute
/// <c>value × VariableScale</c> at dispatch time. Quality ratios subtract from the two 0..1 quality
/// meters exactly like FUN_004e1200/FUN_004e1390. Rules marked <see cref="Conditional"/> only apply
/// when the caller reports its condition met; <see cref="OncePerMission"/> and
/// <see cref="CooldownSeconds"/> guard repeated dispatches.
/// </summary>
public sealed class ScoreEventRule {
    public ScoreEventRule(
        ScoreEvent scoreEvent,
        int? fixedPoints,
        float variableScale = 1f,
        float qualityRatioA = 0f,
        float qualityRatioB = 0f,
        float cooldownSeconds = 0f,
        bool conditional = false,
        bool oncePerMission = false,
        bool noOp = false,
        ScoreEventEvidence evidence = ScoreEventEvidence.Inference,
        string semantics = "") {
        Event = scoreEvent;
        FixedPoints = fixedPoints;
        VariableScale = variableScale;
        QualityRatioA = qualityRatioA;
        QualityRatioB = qualityRatioB;
        CooldownSeconds = cooldownSeconds;
        Conditional = conditional;
        OncePerMission = oncePerMission;
        NoOp = noOp;
        Evidence = evidence;
        Semantics = semantics;
    }

    public ScoreEvent Event { get; }
    public int EventId => (int)Event;
    /// <summary>Signed point value, or <c>null</c> for variable events.</summary>
    public int? FixedPoints { get; }
    /// <summary>Multiplier applied to the caller-supplied value for variable events (e.g. −100 for 0x00).</summary>
    public float VariableScale { get; }
    public bool Variable => FixedPoints is null;
    public float QualityRatioA { get; }
    public float QualityRatioB { get; }
    /// <summary>Minimum seconds between two accepted dispatches (0 = no cooldown).</summary>
    public float CooldownSeconds { get; }
    /// <summary>True when the emitter must report <c>conditionMet</c> for the event to score.</summary>
    public bool Conditional { get; }
    /// <summary>True when only the first accepted dispatch in a mission scores.</summary>
    public bool OncePerMission { get; }
    /// <summary>True for the original no-op event 0x16 (door hint only).</summary>
    public bool NoOp { get; }
    public ScoreEventEvidence Evidence { get; }
    /// <summary>One-line recon semantics (English, mirrors docs/scoring-events-exe-recon.md).</summary>
    public string Semantics { get; }

    /// <summary>
    /// Signed points for one dispatch. Variable events round <c>value × VariableScale</c> to the
    /// nearest integer (away from zero), matching the original integer accumulators.
    /// </summary>
    public int PointsFor(float value) =>
        NoOp ? 0 : FixedPoints ?? (int)MathF.Round(value * VariableScale, MidpointRounding.AwayFromZero);
}

/// <summary>
/// The complete original <c>add_score</c> table (all ids 0x00–0x16), plus the prison-line filter
/// helper. Unknown ids above <see cref="MaxEventId"/> are not part of the table and are rejected.
/// </summary>
public static class ScoreEventCatalog {
    public const int MinEventId = 0x00;
    public const int MaxEventId = 0x16;

    static readonly Dictionary<ScoreEvent, ScoreEventRule> s_rules = Build();

    /// <summary>All known rules ordered by event id.</summary>
    public static IReadOnlyCollection<ScoreEventRule> Rules => s_rules.Values;

    /// <summary>True when <paramref name="rawId"/> is inside the recovered table range.</summary>
    public static bool IsKnownId(int rawId) => rawId is >= MinEventId and <= MaxEventId;

    public static bool TryGet(ScoreEvent scoreEvent, out ScoreEventRule rule) =>
        s_rules.TryGetValue(scoreEvent, out rule!);

    public static ScoreEventRule Get(ScoreEvent scoreEvent) =>
        s_rules.TryGetValue(scoreEvent, out ScoreEventRule? rule)
            ? rule
            : throw new ArgumentOutOfRangeException(nameof(scoreEvent), scoreEvent,
                "event is outside the original add_score table (0x00-0x16)");

    static Dictionary<ScoreEvent, ScoreEventRule> Build() {
        var rules = new[] {
            new ScoreEventRule(ScoreEvent.VariableStopPenalty, null, variableScale: -100f,
                evidence: ScoreEventEvidence.Inference,
                semantics: "per-stop counter × -100"),
            new ScoreEventRule(ScoreEvent.MissedCheckpoint, null, variableScale: -90f,
                evidence: ScoreEventEvidence.Observed,
                semantics: "per-stop counter (mission_data+0xC8[stop]) × -90 (constant 0x6AB7F0); " +
                           "counter zeroed after emission; runtime observed value 8.67 and 10.63"),
            new ScoreEventRule(ScoreEvent.LateSegment, -80,
                evidence: ScoreEventEvidence.Observed,
                semantics: "segment countdown expired; retail passes 1.0 and the switch scales it by " +
                           "-80 (constant 0x6AB7E8), so the fixed -80 is equivalent (runtime observed)"),
            new ScoreEventRule(ScoreEvent.SchedulePressure, -40, qualityRatioA: 0.1f, qualityRatioB: 0.1f,
                conditional: true, evidence: ScoreEventEvidence.Observed,
                semantics: "fixed -40 while ctrl+0x40 >= 1 (constant 0x66B9F0); retail passes value 0.0; " +
                           "quality ratios 0.1/0.1 remain inference"),
            new ScoreEventRule(ScoreEvent.ArrivalRewardUnexposed, 100,
                evidence: ScoreEventEvidence.Unknown, semantics: "arrival reward, no emitter found"),
            new ScoreEventRule(ScoreEvent.StopArrived, 100,
                evidence: ScoreEventEvidence.Observed, semantics: "great next stop name"),
            new ScoreEventRule(ScoreEvent.StopArrivedAlt, 100,
                evidence: ScoreEventEvidence.Observed, semantics: "checkpoint / stop change"),
            new ScoreEventRule(ScoreEvent.TrafficLightPenalty, -10,
                evidence: ScoreEventEvidence.Observed,
                semantics: "traffic light penalty -10; runtime hook observed four emissions, " +
                            "including a pair 0.9 s apart, so no 5 s cooldown is enforced here"),
            new ScoreEventRule(ScoreEvent.ActorReward, 20, oncePerMission: true,
                evidence: ScoreEventEvidence.Observed, semantics: "one-shot actor reward"),
            new ScoreEventRule(ScoreEvent.TrafficReward, 10,
                evidence: ScoreEventEvidence.Observed,
                semantics: "traffic state reward (+10, runtime observed)"),
            new ScoreEventRule(ScoreEvent.TrafficManeuverPenalty, -10,
                evidence: ScoreEventEvidence.Observed,
                semantics: "prison off-route penalty: waypoint distance > 200 m (0x6FE6E4 = 40000.0 squared) " +
                           "for 10 s (timer ctrl+0x140 resets to -10.0) scores -10; emit site 0x4E36F3 (FUN_004e35d0), " +
                           "called from the prison controller tick FUN_004e3e00"),
            new ScoreEventRule(ScoreEvent.MinorPenalty, -5,
                evidence: ScoreEventEvidence.Inference, semantics: "light penalty"),
            new ScoreEventRule(ScoreEvent.Collision, -100, qualityRatioA: 0.2f, qualityRatioB: 0.4f,
                evidence: ScoreEventEvidence.Observed,
                semantics: "collision / accident (-100, quality 0.2/0.4 runtime observed)"),
            new ScoreEventRule(ScoreEvent.VariableRulePenalty, null, qualityRatioA: 0.3f, qualityRatioB: 0.5f,
                evidence: ScoreEventEvidence.Observed,
                semantics: "variable rule penalty; runtime observed value -50 (semantics still unknown)"),
            new ScoreEventRule(ScoreEvent.TrafficViolation, -200, qualityRatioA: 0.1f, qualityRatioB: 0.05f,
                evidence: ScoreEventEvidence.Observed, semantics: "red light / road rule violation"),
            new ScoreEventRule(ScoreEvent.TrafficRuleObeyed, 30,
                evidence: ScoreEventEvidence.Observed, semantics: "green light / rule obeyed"),
            new ScoreEventRule(ScoreEvent.VariableRuleReward, null,
                evidence: ScoreEventEvidence.Observed,
                semantics: "vehicle crash severity: points = value (-50/-100/-200 by impact speed; runtime counters show -50 -> penalty -50). A single 0x10 at -50 left both quality meters at 1.0, so the earlier 0.4/0.8 ratio inference is dropped."),
            new ScoreEventRule(ScoreEvent.MileageNoCrash, 15,
                evidence: ScoreEventEvidence.Observed, semantics: "mile_no_crash"),
            new ScoreEventRule(ScoreEvent.MileageNoOffence, 40,
                evidence: ScoreEventEvidence.Observed, semantics: "mile_no_offence"),
            new ScoreEventRule(ScoreEvent.MileageNoUnhappy, 90,
                evidence: ScoreEventEvidence.Observed, semantics: "mile_no_unhappy"),
            new ScoreEventRule(ScoreEvent.Mileage, 170,
                evidence: ScoreEventEvidence.Observed, semantics: "mile_no_any"),
            new ScoreEventRule(ScoreEvent.VariableRewardUnexposed, null,
                evidence: ScoreEventEvidence.Observed,
                semantics: "stop precision reward, emit site 0x4E231A (FUN_004e2150): sum of lateral/" +
                           "longitudinal/heading falloff terms (0.25-0.5 m, 1.0-2.5 m, 11-23 deg, 20 pts each); " +
                           "observed values 52.48-60.0"),
            new ScoreEventRule(ScoreEvent.OpenDoorHint, 0, noOp: true,
                evidence: ScoreEventEvidence.Observed, semantics: "open-door hint, no score change"),
        };

        var table = new Dictionary<ScoreEvent, ScoreEventRule>(rules.Length);
        foreach (ScoreEventRule rule in rules) {
            table.Add(rule.Event, rule);
        }
        return table;
    }
}
