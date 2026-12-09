using System;
using System.Linq;
using BusDriver.Core;
using BusDriver.Core.Game;
using BusDriver.Core.traffic.graph;
using BusDriver.Core.traffic.simulation;

namespace BusDriver.Smoke;

/// <summary>
/// Headless tests for the S0 scoring engine: the recovered original add_score table (0x00–0x16,
/// see <see cref="ScoreEventCatalog"/>), the <see cref="ScoreLedger"/> dispatch rules (fixed and
/// variable points, quality-meter ratios, 0x07 dispatch, one-shot guards, conditions, unknown ids),
/// the per-controller <see cref="MissionScoringPolicies"/> filter (bus-lane vs prison), the
/// route-session wiring, final-score clamping, the mileage tick, the event log, and the
/// time-limit score regression.
/// </summary>
internal static class ScoringTests {
    static int _checks;
    static int _failures;

    public static int Run() {
        _checks = 0;
        _failures = 0;
        Console.WriteLine("=== ScoringTests ===");
        Checked("catalog integrity", CatalogIntegrity);
        Checked("fixed point values", FixedPointValues);
        Checked("variable point values", VariablePointValues);
        Checked("quality ratios", QualityRatios);
        Checked("traffic light dispatch", TrafficLightDispatch);
        Checked("retail hook event stream", RetailHookStream);
        Checked("retail counter cross-check", RetailCounterCrossCheck);
        Checked("once-per-mission guards", OncePerMissionGuards);
        Checked("conditional events", ConditionalEvents);
        Checked("prison policy filter", PrisonPolicy);
        Checked("route session wiring", RouteSessionWiring);
        Checked("event sources: wrong stop", EventSourcesWrongStop);
        Checked("event sources: collision", EventSourcesCollision);
        Checked("settlement breakdown", SettlementBreakdown);
        Checked("mission rating: observed thresholds, unknown mapping", RatingThresholds);
        Checked("retail debrief panel sample", RetailPanelSample);
        Checked("traffic rule: junction approach detection", TrafficRuleGeometry);
        Checked("traffic rule: first frame / multilane / six lane", TrafficRuleRegressions);
        Checked("traffic rule: session wiring", TrafficRuleSession);
        Checked("traffic light approach: 0x07/0x09 detection", TrafficLightApproachGeometry);
        Checked("stop precision reward", StopPrecisionReward);
        Checked("prison off-route penalty", PrisonOffRoutePenalty);
        Checked("prison quest marker", PrisonQuestMarker);
        Checked("impact accumulator", ImpactAccumulator);
        Checked("final score and clamp", FinalScoreAndClamp);
        Checked("mileage tick", MileageTick);
        Checked("log timestamps and order", LogTimestampsAndOrder);
        Checked("unknown event id", UnknownEventId);
        Checked("time limit score regression", TimeLimitScoreRegression);

        Console.WriteLine($"checks={_checks}, failures={_failures}");
        if (_failures == 0) {
            Console.WriteLine("ScoringTests PASS");
            return 0;
        }
        Console.Error.WriteLine($"ScoringTests FAIL ({_failures})");
        return 1;
    }

    // ---------------------------------------------------------------- 1. catalog

    static void CatalogIntegrity() {
        System.Collections.Generic.IReadOnlyCollection<ScoreEventRule> rules = ScoreEventCatalog.Rules;
        Check("rule count is 23", rules.Count == 23, $"{rules.Count}");
        Check("min event id is 0x00", ScoreEventCatalog.MinEventId == 0x00, $"{ScoreEventCatalog.MinEventId:X2}");
        Check("max event id is 0x16", ScoreEventCatalog.MaxEventId == 0x16, $"{ScoreEventCatalog.MaxEventId:X2}");

        int[] ids = rules.Select(static rule => rule.EventId).ToArray();
        Check("event ids are unique", ids.Distinct().Count() == ids.Length,
            string.Join(",", ids.OrderBy(static id => id)));
        int[] sorted = ids.OrderBy(static id => id).ToArray();
        Check("event ids are contiguous 0x00..0x16",
            sorted.SequenceEqual(Enumerable.Range(ScoreEventCatalog.MinEventId, 23)),
            string.Join(",", sorted.Select(static id => id.ToString("X2"))));

        ScoreEvent[] members = Enum.GetValues<ScoreEvent>();
        Check("enum member count is 23", members.Length == 23, $"{members.Length}");

        int unresolved = 0;
        foreach (ScoreEvent scoreEvent in members) {
            if (!ScoreEventCatalog.TryGet(scoreEvent, out ScoreEventRule rule)
                || rule.Event != scoreEvent
                || rule.EventId != (int)scoreEvent) {
                unresolved++;
            }
        }
        Check("TryGet resolves every enum member", unresolved == 0, $"{unresolved} unresolved");

        int getFailures = 0;
        foreach (ScoreEvent scoreEvent in members) {
            try {
                ScoreEventRule rule = ScoreEventCatalog.Get(scoreEvent);
                if (rule.Event != scoreEvent) {
                    getFailures++;
                }
            } catch (ArgumentOutOfRangeException) {
                getFailures++;
            }
        }
        Check("Get resolves every enum member", getFailures == 0, $"{getFailures} missing");

        Check("IsKnownId rejects -1", !ScoreEventCatalog.IsKnownId(-1));
        Check("IsKnownId rejects 0x17", !ScoreEventCatalog.IsKnownId(0x17));
        Check("IsKnownId accepts 0x00 and 0x16",
            ScoreEventCatalog.IsKnownId(0x00) && ScoreEventCatalog.IsKnownId(0x16));
    }

    // ---------------------------------------------------------------- 2. fixed points

    static void FixedPointValues() {
        // (event, expected signed points); 0x03 is Conditional (dispatch with conditionMet: true),
        // 0x16 is the original no-op (door hint only, 0 points). 0x01 is variable (see section 3).
        (ScoreEvent Event, int Points)[] expected = [
            (ScoreEvent.LateSegment, -80),
            (ScoreEvent.SchedulePressure, -40),
            (ScoreEvent.ArrivalRewardUnexposed, 100),
            (ScoreEvent.StopArrived, 100),
            (ScoreEvent.StopArrivedAlt, 100),
            (ScoreEvent.TrafficLightPenalty, -10),
            (ScoreEvent.ActorReward, 20),
            (ScoreEvent.TrafficReward, 10),
            (ScoreEvent.TrafficManeuverPenalty, -10),
            (ScoreEvent.MinorPenalty, -5),
            (ScoreEvent.Collision, -100),
            (ScoreEvent.TrafficViolation, -200),
            (ScoreEvent.TrafficRuleObeyed, 30),
            (ScoreEvent.MileageNoCrash, 15),
            (ScoreEvent.MileageNoOffence, 40),
            (ScoreEvent.MileageNoUnhappy, 90),
            (ScoreEvent.Mileage, 170),
            (ScoreEvent.OpenDoorHint, 0),
        ];
        Check("fixed event case count", expected.Length == 18, $"{expected.Length}");

        foreach ((ScoreEvent scoreEvent, int points) in expected) {
            var ledger = new ScoreLedger();
            bool accepted = ledger.AddEvent(scoreEvent, 0f, conditionMet: true);
            Check($"{scoreEvent} accepted", accepted);
            Check($"{scoreEvent} points == {points}",
                ledger.GetEventPoints(scoreEvent) == points, $"{ledger.GetEventPoints(scoreEvent)}");
            Check($"{scoreEvent} count == 1", ledger.GetEventCount(scoreEvent) == 1,
                $"{ledger.GetEventCount(scoreEvent)}");
            int bonus = points > 0 ? points : 0;
            int penalty = points < 0 ? -points : 0;
            Check($"{scoreEvent} accumulators",
                ledger.BonusPoints == bonus && ledger.PenaltyPoints == penalty,
                $"bonus={ledger.BonusPoints}, penalty={ledger.PenaltyPoints}");
            Check($"{scoreEvent} log entry accepted",
                ledger.Log.Count == 1 && ledger.Log[^1].Accepted && ledger.Log[^1].Points == points,
                $"log={ledger.Log.Count}");
        }
    }

    // ---------------------------------------------------------------- 3. variable points

    static void VariablePointValues() {
        var stopPenalty = new ScoreLedger();
        Check("0x00 value 2.4 accepted", stopPenalty.AddEvent(ScoreEvent.VariableStopPenalty, 2.4f));
        Check("0x00 value 2.4 points -240",
            stopPenalty.GetEventPoints(ScoreEvent.VariableStopPenalty) == -240,
            $"{stopPenalty.GetEventPoints(ScoreEvent.VariableStopPenalty)}");
        Check("0x00 value 2.4 penalty 240", stopPenalty.PenaltyPoints == 240, $"{stopPenalty.PenaltyPoints}");
        Check("0x00 value 2.4 bonus 0", stopPenalty.BonusPoints == 0, $"{stopPenalty.BonusPoints}");
        Check("0x00 rule is variable", ScoreEventCatalog.Get(ScoreEvent.VariableStopPenalty).Variable);

        var rulePenalty = new ScoreLedger();
        Check("0x0D value -7 accepted", rulePenalty.AddEvent(ScoreEvent.VariableRulePenalty, -7f));
        Check("0x0D value -7 points -7",
            rulePenalty.GetEventPoints(ScoreEvent.VariableRulePenalty) == -7,
            $"{rulePenalty.GetEventPoints(ScoreEvent.VariableRulePenalty)}");
        Check("0x0D value -7 penalty 7", rulePenalty.PenaltyPoints == 7, $"{rulePenalty.PenaltyPoints}");

        var ruleReward = new ScoreLedger();
        Check("0x10 value 12 accepted", ruleReward.AddEvent(ScoreEvent.VariableRuleReward, 12f));
        Check("0x10 value 12 points +12",
            ruleReward.GetEventPoints(ScoreEvent.VariableRuleReward) == 12,
            $"{ruleReward.GetEventPoints(ScoreEvent.VariableRuleReward)}");
        Check("0x10 value 12 bonus 12", ruleReward.BonusPoints == 12, $"{ruleReward.BonusPoints}");

        var unexposed = new ScoreLedger();
        Check("0x15 value 3 accepted", unexposed.AddEvent(ScoreEvent.VariableRewardUnexposed, 3f));
        Check("0x15 value 3 points +3",
            unexposed.GetEventPoints(ScoreEvent.VariableRewardUnexposed) == 3,
            $"{unexposed.GetEventPoints(ScoreEvent.VariableRewardUnexposed)}");

        var rounded = new ScoreLedger();
        Check("0x00 value 0.4 accepted", rounded.AddEvent(ScoreEvent.VariableStopPenalty, 0.4f));
        Check("0x00 value 0.4 rounds away from zero to -40",
            rounded.GetEventPoints(ScoreEvent.VariableStopPenalty) == -40,
            $"{rounded.GetEventPoints(ScoreEvent.VariableStopPenalty)}");
        Check("0x00 value 0.4 penalty 40", rounded.PenaltyPoints == 40, $"{rounded.PenaltyPoints}");

        // Runtime hook (2026-11-14): retail add_score(0x01, value) scales the per-stop counter by
        // the -90.0 constant at 0x6AB7F0, so 0x01 is a variable event, not a fixed -90.
        var checkpoint = new ScoreLedger();
        Check("0x01 value 1.0 accepted", checkpoint.AddEvent(ScoreEvent.MissedCheckpoint, 1f));
        Check("0x01 value 1.0 points -90",
            checkpoint.GetEventPoints(ScoreEvent.MissedCheckpoint) == -90,
            $"{checkpoint.GetEventPoints(ScoreEvent.MissedCheckpoint)}");
        Check("0x01 rule is variable", ScoreEventCatalog.Get(ScoreEvent.MissedCheckpoint).Variable);
        Check("0x01 variable scale -90",
            MathF.Abs(ScoreEventCatalog.Get(ScoreEvent.MissedCheckpoint).VariableScale + 90f) < 1e-4f,
            $"{ScoreEventCatalog.Get(ScoreEvent.MissedCheckpoint).VariableScale}");
    }

    // ---------------------------------------------------------------- 4. quality ratios

    static void QualityRatios() {
        var ledger = new ScoreLedger();
        ledger.Tick(1000f, 0f);
        CheckNear("quality A clamped to 1", 1f, ledger.QualityA, 1e-5f);
        CheckNear("quality B clamped to 1", 1f, ledger.QualityB, 1e-5f);

        ledger.AddEvent(ScoreEvent.Collision, 0f);
        CheckNear("collision subtracts 0.2 from A", 0.8f, ledger.QualityA, 1e-5f);
        CheckNear("collision subtracts 0.4 from B", 0.6f, ledger.QualityB, 1e-5f);

        ledger.AddEvent(ScoreEvent.TrafficViolation, 0f);
        CheckNear("traffic violation subtracts 0.1 from A", 0.7f, ledger.QualityA, 1e-5f);
        CheckNear("traffic violation subtracts 0.05 from B", 0.55f, ledger.QualityB, 1e-5f);

        ledger.AddEvent(ScoreEvent.VariableRulePenalty, -7f);
        CheckNear("variable rule penalty subtracts 0.3 from A", 0.4f, ledger.QualityA, 1e-5f);
        CheckNear("variable rule penalty subtracts 0.5 from B", 0.05f, ledger.QualityB, 1e-5f);
    }

    // ---------------------------------------------------------------- 5. cooldown

    static void TrafficLightDispatch() {
        // Runtime hook (2026-11-14): 0x07 fired at t=41.356 s and t=42.254 s, i.e. 0.9 s apart,
        // so the runtime does NOT gate it with a 5 s cooldown. The recon note about ctrl+0x6C
        // being checked/set to 5.0 remains unexplained and is not modeled here.
        var ledger = new ScoreLedger();
        Check("0x07 first dispatch accepted", ledger.AddEvent(ScoreEvent.TrafficLightPenalty, 0f));
        Check("0x07 first penalty 10", ledger.PenaltyPoints == 10, $"{ledger.PenaltyPoints}");
        Check("0x07 immediate repeat accepted (observed 0.9 s apart)",
            ledger.AddEvent(ScoreEvent.TrafficLightPenalty, 0f));
        Check("0x07 penalty now 20", ledger.PenaltyPoints == 20, $"{ledger.PenaltyPoints}");
        Check("0x07 accepted count 2", ledger.GetEventCount(ScoreEvent.TrafficLightPenalty) == 2,
            $"{ledger.GetEventCount(ScoreEvent.TrafficLightPenalty)}");

        int cooldownRules = ScoreEventCatalog.Rules.Count(static rule => rule.CooldownSeconds > 0f);
        Check("no rule enforces a cooldown", cooldownRules == 0, $"{cooldownRules}");
        Check("0x07 cooldown is zero",
            ScoreEventCatalog.Get(ScoreEvent.TrafficLightPenalty).CooldownSeconds == 0f,
            $"{ScoreEventCatalog.Get(ScoreEvent.TrafficLightPenalty).CooldownSeconds}");
    }

    // ---------------------------------------------------------------- 5b. retail hook replay

    static void RetailHookStream() {
        // Event stream captured with the in-process add_score hook from a schoolbus2 auto-demo
        // (2026-11-14, recon/hook_events2.csv, 32 rows). The CSV stores decimal ids; an earlier
        // transcription misread "21"/"22" as hex 0x21/0x22 - they are 0x15/0x16, and the nine
        // -100 dispatches are 0x10 crash-severity reports, not 0x16. Replays the corrected
        // ids/values through the ledger and locks the scoring consequences.
        (float T, int Event, float Value)[] rows = [
            (33.197f, 0x09, 0f), (35.453f, 0x03, 0f),
            (35.658f, 0x10, -100f), (35.698f, 0x10, -100f), (35.718f, 0x10, -100f),
            (35.759f, 0x10, -100f), (35.820f, 0x10, -100f), (35.861f, 0x10, -100f),
            (35.881f, 0x10, -100f), (35.922f, 0x10, -100f), (35.963f, 0x10, -100f),
            (39.973f, 0x03, 0f), (41.356f, 0x07, 0f), (42.254f, 0x07, 0f),
            (48.273f, 0x16, 0f), (48.456f, 0x15, 58.475975036621094f),
            (48.619f, 0x01, 8.668822288513184f), (48.619f, 0x02, 1f),
            (48.783f, 0x11, 0f), (53.625f, 0x05, 0f), (62.977f, 0x14, 0f),
            (68.847f, 0x11, 0f), (69.599f, 0x11, 0f), (72.097f, 0x16, 0f),
            (72.261f, 0x15, 52.48130798339844f), (72.444f, 0x01, 10.627416610717773f),
            (72.444f, 0x02, 1f), (77.445f, 0x05, 0f), (79.236f, 0x07, 0f),
            (82.430f, 0x07, 0f), (88.761f, 0x12, 0f), (88.761f, 0x0C, 0f),
            (90.470f, 0x16, 0f),
        ];

        var ledger = new ScoreLedger();
        float previous = 0f;
        foreach ((float t, int eventId, float value) in rows) {
            ledger.Tick(t - previous, 0f);
            previous = t;
            ledger.AddEvent((ScoreEvent)eventId, value, conditionMet: true);
        }

        int rejected = ledger.Log.Count(static entry => !entry.Accepted);
        Check("retail hook: all ids accepted", rejected == 0, $"{rejected}");
        Check("retail hook: 0x10 severity reports x9",
            ledger.GetEventCount(ScoreEvent.VariableRuleReward) == 9 &&
            ledger.GetEventPoints(ScoreEvent.VariableRuleReward) == -900,
            $"{ledger.GetEventCount(ScoreEvent.VariableRuleReward)}/{ledger.GetEventPoints(ScoreEvent.VariableRuleReward)}");
        Check("retail hook: 0x15 variable rewards 58 + 52",
            ledger.GetEventCount(ScoreEvent.VariableRewardUnexposed) == 2 &&
            ledger.GetEventPoints(ScoreEvent.VariableRewardUnexposed) == 110,
            $"{ledger.GetEventCount(ScoreEvent.VariableRewardUnexposed)}/{ledger.GetEventPoints(ScoreEvent.VariableRewardUnexposed)}");
        Check("retail hook: 0x16 accepted as a no-op",
            ledger.GetEventCount(ScoreEvent.OpenDoorHint) == 3 &&
            ledger.GetEventPoints(ScoreEvent.OpenDoorHint) == 0,
            $"{ledger.GetEventCount(ScoreEvent.OpenDoorHint)}/{ledger.GetEventPoints(ScoreEvent.OpenDoorHint)}");
        Check("retail hook: bonus points 575", ledger.BonusPoints == 575, $"{ledger.BonusPoints}");
        Check("retail hook: bonus count 10", ledger.BonusCount == 10, $"{ledger.BonusCount}");
        Check("retail hook: penalty points 3016", ledger.PenaltyPoints == 3016, $"{ledger.PenaltyPoints}");
        Check("retail hook: penalty count 20", ledger.PenaltyCount == 20, $"{ledger.PenaltyCount}");
        Check("retail hook: 0x01 contributes -780 and -956",
            ledger.GetEventPoints(ScoreEvent.MissedCheckpoint) == -1736,
            $"{ledger.GetEventPoints(ScoreEvent.MissedCheckpoint)}");
        Check("retail hook: final score -2441", ledger.FinalScore == -2441, $"{ledger.FinalScore}");
    }

    // ---------------------------------------------------------------- 5c. retail counter cross-check

    static void RetailCounterCrossCheck() {
        // Same-run validation: recon/hook_events3.csv holds the 12 add_score calls of one
        // schoolbus2 auto-demo (2026-11-14), and recon/hook_samples3.csv samples the retail
        // controller accumulators of that same process. Final retail counters:
        //   bonus 406.40228271484375 (count 8), penalty -50 (count 1), quality A/B 1.0.
        // The ledger keeps penalty as a positive magnitude, so -50 on the retail side must
        // replay as PenaltyPoints 50.
        (float T, int Event, float Value)[] rows = [
            (35.643f, 0x10, -50f), (48.150f, 0x09, 0f), (55.835f, 0x16, 0f),
            (56.283f, 0x15, 60f), (65.932f, 0x05, 0f), (80.142f, 0x0F, 0f),
            (88.723f, 0x16, 0f), (89.843f, 0x15, 60f), (100.409f, 0x05, 0f),
            (101.038f, 0x09, 0f), (116.513f, 0x16, 0f),
            (116.779f, 0x15, 36.40228271484375f),
        ];

        var ledger = new ScoreLedger();
        // Fill both quality meters first so a ratio subtraction would be visible. The retail
        // session's meters were still at 1.0 after the 0x10 -50 report.
        ledger.Tick(600f, 0f);
        CheckNear("retail counters: quality starts full", 1f, ledger.QualityA, 1e-5f);
        float previous = 0f;
        foreach ((float t, int eventId, float value) in rows) {
            ledger.Tick(t - previous, 0f);
            previous = t;
            ledger.AddEvent((ScoreEvent)eventId, value, conditionMet: true);
        }

        // The ledger keeps integer points, so the retail float bonus 406.40228271484375
        // replays as 406: every component is exact except the 0x15 value 36.402, which rounds
        // to 36 (the two 60.0 stop-precision awards are exact).
        Check("retail counters: bonus points 406", ledger.BonusPoints == 406, $"{ledger.BonusPoints}");
        Check("retail counters: bonus count 8", ledger.BonusCount == 8, $"{ledger.BonusCount}");
        Check("retail counters: penalty points 50", ledger.PenaltyPoints == 50, $"{ledger.PenaltyPoints}");
        Check("retail counters: penalty count 1", ledger.PenaltyCount == 1, $"{ledger.PenaltyCount}");
        Check("retail counters: final score 356", ledger.FinalScore == 356, $"{ledger.FinalScore}");
        CheckNear("retail counters: quality A untouched", 1f, ledger.QualityA, 1e-5f);
        CheckNear("retail counters: quality B untouched", 1f, ledger.QualityB, 1e-5f);
        // The run's only penalty was a 0x10 -50 report and the retail quality meters stayed at
        // 1.0 for the whole session, so the 0x10 rule must not subtract quality.
        Check("retail counters: 0x10 has no quality ratio",
            ScoreEventCatalog.Get(ScoreEvent.VariableRuleReward).QualityRatioA == 0f &&
            ScoreEventCatalog.Get(ScoreEvent.VariableRuleReward).QualityRatioB == 0f);
    }

    // ---------------------------------------------------------------- 6. once per mission

    static void OncePerMissionGuards() {
        var actor = new ScoreLedger();
        Check("0x08 first dispatch accepted", actor.AddEvent(ScoreEvent.ActorReward, 0f));
        Check("0x08 second dispatch rejected", !actor.AddEvent(ScoreEvent.ActorReward, 0f));
        Check("0x08 rejection reason once", actor.Log[^1].Reason == "once", actor.Log[^1].Reason);
        Check("0x08 bonus counted once", actor.BonusPoints == 20 && actor.BonusCount == 1,
            $"{actor.BonusPoints}/{actor.BonusCount}");
        Check("0x08 has exactly one accepted log entry",
            actor.Log.Count(static entry =>
                entry.Event == ScoreEvent.ActorReward && entry.Accepted) == 1);
        Check("0x08 two log entries", actor.Log.Count == 2, $"{actor.Log.Count}");

        var checkpoint = new ScoreLedger();
        // Retail evidence: 0x01 reads mission_data+0xC8[currentStop], zeroes that per-stop entry
        // after emitting, and runs on every normal stop, so the guard is per stop at the source
        // (the ledger itself must accept more than one emission per mission). The value is the
        // per-stop counter and the switch scales it by -90 (constant 0x6AB7F0).
        Check("0x01 first dispatch accepted", checkpoint.AddEvent(ScoreEvent.MissedCheckpoint, 1f));
        Check("0x01 second dispatch accepted", checkpoint.AddEvent(ScoreEvent.MissedCheckpoint, 1f));
        Check("0x01 penalty counted twice", checkpoint.PenaltyPoints == 180, $"{checkpoint.PenaltyPoints}");
        Check("0x01 is not a once-per-mission rule",
            !ScoreEventCatalog.Get(ScoreEvent.MissedCheckpoint).OncePerMission);

        int onceRules = ScoreEventCatalog.Rules.Count(static rule => rule.OncePerMission);
        Check("exactly one once-per-mission rule", onceRules == 1, $"{onceRules}");
    }

    // ---------------------------------------------------------------- 7. conditional

    static void ConditionalEvents() {
        var ledger = new ScoreLedger();
        Check("0x03 condition false rejected",
            !ledger.AddEvent(ScoreEvent.SchedulePressure, 0f, conditionMet: false));
        Check("0x03 condition rejection reason", ledger.Log[^1].Reason == "condition", ledger.Log[^1].Reason);
        Check("0x03 rejected entry has 0 points", ledger.Log[^1].Points == 0, $"{ledger.Log[^1].Points}");
        Check("0x03 condition false scores nothing",
            ledger.PenaltyPoints == 0 && ledger.GetEventCount(ScoreEvent.SchedulePressure) == 0,
            $"penalty={ledger.PenaltyPoints}, count={ledger.GetEventCount(ScoreEvent.SchedulePressure)}");

        Check("0x03 condition true accepted",
            ledger.AddEvent(ScoreEvent.SchedulePressure, 0f, conditionMet: true));
        Check("0x03 condition true awards -40", ledger.PenaltyPoints == 40, $"{ledger.PenaltyPoints}");
    }

    // ---------------------------------------------------------------- 8. prison policy

    static void PrisonPolicy() {
        var prison = new ScoreLedger(MissionScoringPolicy.Prison);
        Check("prison ledger policy", prison.Policy == MissionScoringPolicy.Prison);
        Check("prison filters 0x05", !prison.AddEvent(ScoreEvent.StopArrived, 0f));
        Check("prison 0x05 reason policy", prison.Log[^1].Reason == "policy", prison.Log[^1].Reason);
        Check("prison forwards 0x06", prison.AddEvent(ScoreEvent.StopArrivedAlt, 0f));
        Check("prison 0x06 awards +100", prison.BonusPoints == 100, $"{prison.BonusPoints}");
        Check("prison forwards 0x0A", prison.AddEvent(ScoreEvent.TrafficManeuverPenalty, 0f));
        Check("prison 0x0A awards -10", prison.PenaltyPoints == 10, $"{prison.PenaltyPoints}");
        Check("prison forwards 0x0D", prison.AddEvent(ScoreEvent.VariableRulePenalty, -4f));
        Check("prison 0x0D value -4 awards -4", prison.PenaltyPoints == 14, $"{prison.PenaltyPoints}");
        Check("prison forwards 0x10", prison.AddEvent(ScoreEvent.VariableRuleReward, 6f));
        Check("prison 0x10 value 6 awards +6", prison.BonusPoints == 106, $"{prison.BonusPoints}");
        Check("prison filters 0x02", !prison.AddEvent(ScoreEvent.LateSegment, 0f));
        Check("prison 0x02 reason policy", prison.Log[^1].Reason == "policy", prison.Log[^1].Reason);
        Check("prison filters 0x0E", !prison.AddEvent(ScoreEvent.TrafficViolation, 0f));
        Check("prison 0x0E reason policy", prison.Log[^1].Reason == "policy", prison.Log[^1].Reason);
        Check("prison forwards 0x16", prison.AddEvent(ScoreEvent.OpenDoorHint, 0f));
        Check("prison 0x16 is accepted with 0 points",
            prison.Log[^1].Accepted && prison.Log[^1].Points == 0
            && prison.GetEventPoints(ScoreEvent.OpenDoorHint) == 0,
            $"accepted={prison.Log[^1].Accepted}, points={prison.Log[^1].Points}");

        int acceptedBusLane = 0;
        foreach (ScoreEventRule rule in ScoreEventCatalog.Rules) {
            var busLane = new ScoreLedger();
            if (busLane.AddEvent(rule.Event, 0f, conditionMet: true)) {
                acceptedBusLane++;
            }
        }
        Check("bus-lane ledger allows all 23 events", acceptedBusLane == 23, $"{acceptedBusLane}");

        // S4 acceptance: on a fresh ledger every id 0x00-0x16 is accepted iff the prison wrapper
        // forwards it; collect the accepted ids and compare with the observed whitelist {0x06,0x0A,0x0D,0x10}
        // plus the >0x15 pass-through (0x16 no-op), matching 0x4E2FC0.
        var prisonSweep = new ScoreLedger(MissionScoringPolicy.Prison);
        var acceptedPrison = new List<int>();
        int mismatches = 0;
        foreach (ScoreEventRule rule in ScoreEventCatalog.Rules) {
            bool expected = MissionScoringPolicies.IsPrisonForwarded(rule.Event);
            bool actual = prisonSweep.AddEvent(rule.Event, 0f);
            if (actual != expected) {
                mismatches++;
                Console.WriteLine($"  prison sweep mismatch 0x{rule.EventId:X2}: expected {expected}, actual {actual}");
            }
            if (actual) {
                acceptedPrison.Add(rule.EventId);
            }
        }
        Check("prison sweep matches forwarded table", mismatches == 0, $"{mismatches} mismatches");
        Check("prison accepted ids", acceptedPrison.SequenceEqual(new[] { 0x06, 0x0A, 0x0D, 0x10, 0x16 }),
            string.Join(",", acceptedPrison.Select(id => $"0x{id:X2}")));

        Check("IsPrisonForwarded 0x06", MissionScoringPolicies.IsPrisonForwarded(ScoreEvent.StopArrivedAlt));
        Check("IsPrisonForwarded 0x0A", MissionScoringPolicies.IsPrisonForwarded(ScoreEvent.TrafficManeuverPenalty));
        Check("IsPrisonForwarded 0x0D", MissionScoringPolicies.IsPrisonForwarded(ScoreEvent.VariableRulePenalty));
        Check("IsPrisonForwarded 0x10", MissionScoringPolicies.IsPrisonForwarded(ScoreEvent.VariableRuleReward));
        Check("IsPrisonForwarded >0x15 (0x16)", MissionScoringPolicies.IsPrisonForwarded(ScoreEvent.OpenDoorHint));
        Check("IsPrisonForwarded drops 0x00", !MissionScoringPolicies.IsPrisonForwarded(ScoreEvent.VariableStopPenalty));
        Check("IsPrisonForwarded drops 0x05", !MissionScoringPolicies.IsPrisonForwarded(ScoreEvent.StopArrived));
        Check("IsPrisonForwarded drops 0x0E", !MissionScoringPolicies.IsPrisonForwarded(ScoreEvent.TrafficViolation));
        Check("PrisonIndexTableLastEventId is 0x15",
            MissionScoringPolicies.PrisonIndexTableLastEventId == 0x15,
            $"{MissionScoringPolicies.PrisonIndexTableLastEventId:X2}");
        Check("FromControllerKind maps Prison",
            MissionScoringPolicies.FromControllerKind(MissionControllerKind.Prison) == MissionScoringPolicy.Prison);
        Check("FromControllerKind maps BusLane",
            MissionScoringPolicies.FromControllerKind(MissionControllerKind.BusLane) == MissionScoringPolicy.BusLine);
        Check("FromControllerKind maps Unknown to BusLine",
            MissionScoringPolicies.FromControllerKind(MissionControllerKind.Unknown) == MissionScoringPolicy.BusLine);
    }

    // ---------------------------------------------------------------- 9. route session wiring

    static void RouteSessionWiring() {
        RouteDefinition prisonRoute = SyntheticRoute(MissionControllerKind.Prison, drive: [5, 5], dwell: [0, 0]);
        var prisonSession = new RouteSession(prisonRoute, passengerCapacity: 10);
        Check("prison session selects prison policy",
            prisonSession.Score.Policy == MissionScoringPolicy.Prison,
            $"{prisonSession.Score.Policy}");
        Check("prison session has 2 stops", prisonRoute.StopCount == 2, $"{prisonRoute.StopCount}");

        prisonSession.Start();
        Check("prison session en route", prisonSession.Phase == RouteSessionPhase.EnRoute,
            $"{prisonSession.Phase}");
        prisonSession.Tick(6f, 10f); // first segment countdown is 5 s
        CheckNear("prison countdown expires", 0f, prisonSession.SegmentRemainingSeconds, 1e-3f);
        Check("prison late flag", prisonSession.SegmentLate);
        Check("prison late penalty filtered", prisonSession.Score.PenaltyPoints == 0,
            $"{prisonSession.Score.PenaltyPoints}");
        Check("prison late event not recorded",
            prisonSession.Score.GetEventCount(ScoreEvent.LateSegment) == 0,
            $"{prisonSession.Score.GetEventCount(ScoreEvent.LateSegment)}");
        Check("prison late segment counter 0", prisonSession.Score.LateSegmentCount == 0,
            $"{prisonSession.Score.LateSegmentCount}");

        StopArrivalResult prisonArrival = prisonSession.ArriveAtStop(1);
        Check("prison arrival accepted", prisonArrival.Accepted, prisonArrival.RejectReason);
        Check("prison arrival bonus +100", prisonSession.Score.BonusPoints == 100,
            $"{prisonSession.Score.BonusPoints}");
        Check("prison arrival uses 0x06",
            prisonSession.Score.GetEventCount(ScoreEvent.StopArrivedAlt) == 1,
            $"{prisonSession.Score.GetEventCount(ScoreEvent.StopArrivedAlt)}");
        Check("prison arrival does not use 0x05",
            prisonSession.Score.GetEventCount(ScoreEvent.StopArrived) == 0,
            $"{prisonSession.Score.GetEventCount(ScoreEvent.StopArrived)}");
        RouteDebriefing prisonDebriefing = prisonSession.GetDebriefing();
        Check("prison debriefing final score 100", prisonDebriefing.FinalScore == 100,
            $"{prisonDebriefing.FinalScore}");
        Check("prison debriefing bonus 100", prisonDebriefing.DrivingBonusPoints == 100,
            $"{prisonDebriefing.DrivingBonusPoints}");
        Check("prison debriefing arrived stops 1", prisonDebriefing.ArrivedStops == 1,
            $"{prisonDebriefing.ArrivedStops}");

        RouteDefinition busRoute = SyntheticRoute(MissionControllerKind.BusLane, drive: [5, 5], dwell: [0, 0]);
        var busSession = new RouteSession(busRoute, passengerCapacity: 10);
        Check("bus-lane session selects bus-lane policy",
            busSession.Score.Policy == MissionScoringPolicy.BusLine,
            $"{busSession.Score.Policy}");
        busSession.Start();
        StopArrivalResult busArrival = busSession.ArriveAtStop(1);
        Check("bus-lane arrival accepted", busArrival.Accepted, busArrival.RejectReason);
        Check("bus-lane arrival uses 0x05 +100",
            busSession.Score.BonusPoints == 100
            && busSession.Score.GetEventCount(ScoreEvent.StopArrived) == 1,
            $"bonus={busSession.Score.BonusPoints}, count={busSession.Score.GetEventCount(ScoreEvent.StopArrived)}");
        Check("bus-lane arrival does not use 0x06",
            busSession.Score.GetEventCount(ScoreEvent.StopArrivedAlt) == 0,
            $"{busSession.Score.GetEventCount(ScoreEvent.StopArrivedAlt)}");
        Check("bus-lane debriefing final score 100", busSession.GetDebriefing().FinalScore == 100,
            $"{busSession.GetDebriefing().FinalScore}");
    }

    // ---------------------------------------------------------------- 9b. event sources (S1)

    static void EventSourcesWrongStop() {
        RouteDefinition route = SyntheticRoute(MissionControllerKind.BusLane, drive: [10, 10, 10], dwell: [0, 0, 0]);
        var session = new RouteSession(route, passengerCapacity: 10);
        session.Start();
        StopArrivalResult wrong = session.ArriveAtStop(2);
        Check("wrong stop rejected", !wrong.Accepted);
        Check("wrong stop penalty -100", session.Score.PenaltyPoints == 100,
            $"{session.Score.PenaltyPoints}");
        Check("wrong stop uses 0x00", session.Score.GetEventCount(ScoreEvent.VariableStopPenalty) == 1,
            $"{session.Score.GetEventCount(ScoreEvent.VariableStopPenalty)}");
        CheckContains("wrong stop reason carries penalty", wrong.RejectReason, "误停罚分 -100");
        Check("wrong stop does not advance", session.NextStopIndex == 1 && session.Phase == RouteSessionPhase.EnRoute,
            $"next={session.NextStopIndex}, phase={session.Phase}");
        Check("wrong stop raises session event",
            session.Events.Any(e => e.Type == RouteSessionEventType.WrongStop));

        // The per-stop counter escalates: the same stop reported again scores -200 (total -300).
        session.ArriveAtStop(2);
        Check("second wrong stop escalates to -200", session.Score.PenaltyPoints == 300,
            $"{session.Score.PenaltyPoints}");
        // A different stop has its own counter (-100, total -400).
        session.ArriveAtStop(0);
        Check("other stop has independent counter", session.Score.PenaltyPoints == 400,
            $"{session.Score.PenaltyPoints}");
        Check("wrong stop final score", session.Score.FinalScore == -400, $"{session.Score.FinalScore}");

        RouteDefinition prisonRoute = SyntheticRoute(MissionControllerKind.Prison, drive: [10, 10, 10], dwell: [0, 0, 0]);
        var prison = new RouteSession(prisonRoute, passengerCapacity: 10);
        prison.Start();
        prison.ArriveAtStop(2);
        Check("prison wrong stop filtered by policy", prison.Score.PenaltyPoints == 0,
            $"{prison.Score.PenaltyPoints}");
        Check("prison still reports wrong stop",
            prison.Events.Any(e => e.Type == RouteSessionEventType.WrongStop));
    }

    static void EventSourcesCollision() {
        RouteDefinition route = SyntheticRoute(MissionControllerKind.BusLane, drive: [1000, 1000], dwell: [0, 0]);
        var session = new RouteSession(route, passengerCapacity: 10);
        session.Start();
        // Fill both quality meters (they grow +0.002/s and start empty) without ever expiring the
        // segment countdown (1000 s legs) or covering mileage (speed 0).
        session.Tick(600f, 0f);

        Check("collision below threshold ignored", !session.ReportCollision(RouteSession.MinCollisionImpactSpeedMs * 0.5f));
        Check("collision accepted", session.ReportCollision(5f));
        Check("collision penalty -100", session.Score.PenaltyPoints == 100, $"{session.Score.PenaltyPoints}");
        Check("collision uses 0x0C", session.Score.GetEventCount(ScoreEvent.Collision) == 1,
            $"{session.Score.GetEventCount(ScoreEvent.Collision)}");
        CheckNear("collision arms 5 s lock", RouteSession.CollisionLockSeconds,
            session.CollisionLockRemainingSeconds, 1e-3f);
        Check("collision within lock rejected", !session.ReportCollision(8f));
        Check("collision penalty unchanged in lock", session.Score.PenaltyPoints == 100,
            $"{session.Score.PenaltyPoints}");

        session.Tick(4.9f, 0f);
        Check("collision lock still armed at 4.9 s", session.CollisionLockRemainingSeconds > 0f,
            $"{session.CollisionLockRemainingSeconds}");
        Check("collision rejected at 4.9 s", !session.ReportCollision(8f));
        session.Tick(0.2f, 0f);
        Check("collision lock expired after 5.1 s", session.CollisionLockRemainingSeconds == 0f,
            $"{session.CollisionLockRemainingSeconds}");
        Check("collision accepted after lock", session.ReportCollision(8f));
        Check("second collision penalty -200", session.Score.PenaltyPoints == 200,
            $"{session.Score.PenaltyPoints}");
        Check("two collision session events",
            session.Events.Count(e => e.Type == RouteSessionEventType.Collision) == 2,
            $"{session.Events.Count(e => e.Type == RouteSessionEventType.Collision)}");
        // Quality ratios come from the 0x0C rule (0.2 on A, 0.4 on B); the 5.1 s tick also grows both
        // quality meters by 0.002/s, hence the 1e-2 tolerance.
        CheckNear("collision quality A 0.61", 0.61f, session.Score.QualityA, 1e-2f);
        CheckNear("collision quality B 0.21", 0.21f, session.Score.QualityB, 1e-2f);

        // Finished sessions ignore further collisions.
        session.ArriveAtStop(1);
        session.CompleteStop();
        Check("collision session finished", session.Phase == RouteSessionPhase.Finished,
            $"{session.Phase}");
        Check("collision ignored after finish", !session.ReportCollision(9f));

        RouteDefinition prisonRoute = SyntheticRoute(MissionControllerKind.Prison, drive: [10, 10], dwell: [0, 0]);
        var prison = new RouteSession(prisonRoute, passengerCapacity: 10);
        prison.Start();
        Check("prison collision filtered", !prison.ReportCollision(5f));
        Check("prison collision no penalty", prison.Score.PenaltyPoints == 0,
            $"{prison.Score.PenaltyPoints}");
        Check("prison collision does not arm lock", prison.CollisionLockRemainingSeconds == 0f);
        Check("prison collision event reported",
            prison.Events.Any(e => e.Type == RouteSessionEventType.Collision));
    }

    // ---------------------------------------------------------------- 9b. settlement breakdown

    static void SettlementBreakdown() {
        RouteDefinition route = SyntheticRoute(MissionControllerKind.BusLane, drive: [10, 10, 10], dwell: [0, 0, 0]);
        var session = new RouteSession(route, passengerCapacity: 20);
        session.Start();
        session.ArriveAtStop(2); // wrong stop: 0x00 -100
        session.ReportCollision(5f); // collision: 0x0C -100
        RouteDebriefing debriefing = session.GetDebriefing();

        Check("breakdown wrong-stop count", debriefing.WrongStopCount == 1,
            $"{debriefing.WrongStopCount}");
        Check("breakdown wrong-stop points", debriefing.WrongStopPoints == -100,
            $"{debriefing.WrongStopPoints}");
        Check("breakdown collision count", debriefing.CollisionCount == 1,
            $"{debriefing.CollisionCount}");
        Check("breakdown collision points", debriefing.CollisionPoints == -100,
            $"{debriefing.CollisionPoints}");
        Check("breakdown violation empty", debriefing.ViolationCount == 0 && debriefing.ViolationPoints == 0,
            $"{debriefing.ViolationCount}/{debriefing.ViolationPoints}");
        Check("breakdown late empty", debriefing.LateSegmentPoints == 0,
            $"{debriefing.LateSegmentPoints}");
        Check("breakdown mileage empty", debriefing.MileageBonusPoints == 0,
            $"{debriefing.MileageBonusPoints}");
        Check("breakdown final score -200", debriefing.FinalScore == -200, $"{debriefing.FinalScore}");
        Check("bus debriefing rows", debriefing.Lines.Length == 5, $"{debriefing.Lines.Length}");
        Check("breakdown total uses observed formula",
            debriefing.TotalScore == debriefing.PassengersPoints + debriefing.PunctualityPoints + debriefing.FinalScore,
            $"{debriefing.TotalScore}");

        // Observed retail result panel (docs/scoring-parity-report.md §6): 20 transported passengers
        // are worth 20×50 = 1000 points and a 100% punctuality row is worth 100×10 = 1000 points;
        // the total adds those to the driving score.
        RouteDefinition passengerRoute = SyntheticRoute(MissionControllerKind.BusLane,
            drive: [10, 10, 10], dwell: [0, 0, 0]);
        passengerRoute.Stops[1].EnteringPassengers = 20;
        passengerRoute.Stops[2].MaxLeavingPassengers = 20;
        var passengerSession = new RouteSession(passengerRoute, passengerCapacity: 20);
        passengerSession.Start();
        passengerSession.ArriveAtStop(1);
        passengerSession.CompleteStop();
        passengerSession.ArriveAtStop(2);
        RouteDebriefing passengerDebriefing = passengerSession.GetDebriefing();
        Check("debriefing passengers points 20 x 50", passengerDebriefing.PassengersPoints == 1000,
            $"{passengerDebriefing.PassengersPoints}");
        Check("debriefing punctuality score 100", passengerDebriefing.PunctualityScore == 100,
            $"{passengerDebriefing.PunctualityScore}");
        Check("debriefing punctuality points 100 x 10", passengerDebriefing.PunctualityPoints == 1000,
            $"{passengerDebriefing.PunctualityPoints}");
        Check("debriefing stop-arrival bonus 200", passengerDebriefing.FinalScore == 200,
            $"{passengerDebriefing.FinalScore}");
        Check("debriefing total 1000 + 1000 + 200", passengerDebriefing.TotalScore == 2200,
            $"{passengerDebriefing.TotalScore}");

        RouteDefinition lateRoute = SyntheticRoute(MissionControllerKind.BusLane, drive: [5, 5], dwell: [0, 0]);
        var lateSession = new RouteSession(lateRoute, passengerCapacity: 10);
        lateSession.Start();
        lateSession.Tick(6f, 0f); // 5 s first segment expires -> 0x02 -80
        RouteDebriefing lateDebriefing = lateSession.GetDebriefing();
        Check("breakdown late count", lateDebriefing.LateSegments == 1, $"{lateDebriefing.LateSegments}");
        Check("breakdown late points", lateDebriefing.LateSegmentPoints == -80,
            $"{lateDebriefing.LateSegmentPoints}");

        RouteDefinition mileageRoute = SyntheticRoute(MissionControllerKind.BusLane, drive: [10, 10], dwell: [0, 0]);
        var mileageSession = new RouteSession(mileageRoute, passengerCapacity: 10);
        mileageSession.Start();
        mileageSession.Tick(1f, 1609.345f); // first mileage award 0x14 +170
        RouteDebriefing mileageDebriefing = mileageSession.GetDebriefing();
        Check("breakdown mileage count", mileageDebriefing.MileageBonusCount == 1,
            $"{mileageDebriefing.MileageBonusCount}");
        Check("breakdown mileage points", mileageDebriefing.MileageBonusPoints == 170,
            $"{mileageDebriefing.MileageBonusPoints}");

        RouteDefinition prisonRoute = SyntheticRoute(MissionControllerKind.Prison, drive: [10, 10, 10], dwell: [0, 0, 0]);
        var prison = new RouteSession(prisonRoute, passengerCapacity: 10);
        prison.Start();
        prison.ArriveAtStop(2);
        RouteDebriefing prisonDebriefing = prison.GetDebriefing();
        Check("prison breakdown filters wrong-stop points",
            prisonDebriefing.WrongStopCount == 0 && prisonDebriefing.WrongStopPoints == 0,
            $"{prisonDebriefing.WrongStopCount}/{prisonDebriefing.WrongStopPoints}");
        Check("prison wrong-stop event still reported",
            prison.Events.Any(e => e.Type == RouteSessionEventType.WrongStop));
        Check("prison debriefing rows omit passengers", prisonDebriefing.Lines.Length == 4,
            $"{prisonDebriefing.Lines.Length}");
        Check("prison debriefing controller kept",
            prisonDebriefing.ControllerKind == MissionControllerKind.Prison);
        Check("prison debriefing first row punctuality",
            prisonDebriefing.Lines.Length > 0
            && prisonDebriefing.Lines[0].StartsWith("punctuality", StringComparison.OrdinalIgnoreCase),
            prisonDebriefing.Lines.Length > 0 ? prisonDebriefing.Lines[0] : "<empty>");
    }

    // ---------------------------------------------------------------- 9c. retail panel sample

    static void RetailPanelSample() {
        // Observed retail result panel (docs/scoring-parity-report.md §6, screenshot m02237/m02238):
        // 20 transported passengers -> 1000 points, 97% punctuality -> 970 points, driving bonus 409
        // with no penalty, total 2379. This pins the observed arithmetic to an executable assertion.
        Check("retail passenger row 20 x 50", 20 * RouteSession.PassengerPointsEach == 1000,
            $"{20 * RouteSession.PassengerPointsEach}");
        Check("retail punctuality row 97 x 10", 97 * RouteSession.PunctualityPointsPerPercent == 970,
            $"{97 * RouteSession.PunctualityPointsPerPercent}");
        Check("retail total 2379", RouteSession.ComputeTotalScore(20, 97, 409) == 2379,
            $"{RouteSession.ComputeTotalScore(20, 97, 409)}");
        // Our prison1 end-to-end run: 0 passengers, 100% punctuality, +1200 checkpoints.
        Check("prison sample total 2200", RouteSession.ComputeTotalScore(0, 100, 1200) == 2200,
            $"{RouteSession.ComputeTotalScore(0, 100, 1200)}");
    }

    // ---------------------------------------------------------------- 10. final score

    static void FinalScoreAndClamp() {
        var ledger = new ScoreLedger();
        Check("0x14 mileage +170 accepted", ledger.AddEvent(ScoreEvent.Mileage, 0f));
        Check("0x0E violation -200 accepted", ledger.AddEvent(ScoreEvent.TrafficViolation, 0f));
        Check("final score is -30", ledger.FinalScore == -30, $"{ledger.FinalScore}");
        Check("final bonus 170", ledger.BonusPoints == 170, $"{ledger.BonusPoints}");
        Check("final penalty 200", ledger.PenaltyPoints == 200, $"{ledger.PenaltyPoints}");

        var clamped = new ScoreLedger();
        for (int i = 0; i < 60; i++) {
            clamped.AddEvent(ScoreEvent.TrafficViolation, 0f);
        }
        Check("clamped penalty 12000", clamped.PenaltyPoints == 12000, $"{clamped.PenaltyPoints}");
        Check("final score clamps to -9999", clamped.FinalScore == -9999, $"{clamped.FinalScore}");
    }

    // ---------------------------------------------------------------- 11. mileage

    static void MileageTick() {
        var ledger = new ScoreLedger();
        ledger.Tick(1f, 1609.344f);
        CheckNear("distance after first tick", 1609.344f, ledger.DistanceMeters, 1e-2f);
        Check("exactly one tick distance grants no mileage", ledger.MileageBonusCount == 0,
            $"{ledger.MileageBonusCount}");

        ledger.Tick(1f, 1609.345f);
        CheckNear("distance after second tick", 3218.689f, ledger.DistanceMeters, 1e-2f);
        Check("mileage granted once", ledger.MileageBonusCount == 1, $"{ledger.MileageBonusCount}");
        Check("mileage awarded event is 0x14", ledger.MileageAwardedEvent == 0x14,
            $"0x{ledger.MileageAwardedEvent:X2}");
        Check("mileage awards +170", ledger.GetEventPoints(ScoreEvent.Mileage) == 170,
            $"{ledger.GetEventPoints(ScoreEvent.Mileage)}");
        Check("mileage bonus points 170", ledger.BonusPoints == 170, $"{ledger.BonusPoints}");
        Check("mileage count for 0x14 is 1", ledger.GetEventCount(ScoreEvent.Mileage) == 1,
            $"{ledger.GetEventCount(ScoreEvent.Mileage)}");

        ledger.Tick(1f, 2000f);
        Check("mileage still one award", ledger.MileageBonusCount == 1, $"{ledger.MileageBonusCount}");
        Check("mileage bonus unchanged", ledger.BonusPoints == 170, $"{ledger.BonusPoints}");

        var quality = new ScoreLedger();
        quality.Tick(10f, 0f);
        CheckNear("quality before zero tick", 0.02f, quality.QualityA, 1e-5f);
        float distanceBefore = quality.DistanceMeters;
        quality.Tick(0f, 100f);
        CheckNear("zero tick keeps quality", 0.02f, quality.QualityA, 1e-5f);
        CheckNear("zero tick keeps distance", distanceBefore, quality.DistanceMeters, 1e-5f);
        CheckNear("zero tick keeps elapsed clock", 10f, quality.ElapsedSeconds, 1e-5f);
    }

    // ---------------------------------------------------------------- 12. log

    static void LogTimestampsAndOrder() {
        var ledger = new ScoreLedger();
        ledger.Tick(10f, 0f);
        ledger.AddEvent(ScoreEvent.StopArrived, 0f);
        Check("log has one entry after arrival", ledger.Log.Count == 1, $"{ledger.Log.Count}");
        CheckNear("log elapsed is 10 s", 10f, ledger.Log[0].ElapsedSeconds, 1e-4f);

        ledger.AddEvent(ScoreEvent.TrafficLightPenalty, 0f);
        Check("accepted 0x07 entry points -10", ledger.Log[^1].Accepted && ledger.Log[^1].Points == -10,
            $"accepted={ledger.Log[^1].Accepted}, points={ledger.Log[^1].Points}");
        ledger.AddEvent(ScoreEvent.ActorReward, 0f);
        Check("accepted 0x08 entry points +20", ledger.Log[^1].Accepted && ledger.Log[^1].Points == 20,
            $"accepted={ledger.Log[^1].Accepted}, points={ledger.Log[^1].Points}");
        ledger.AddEvent(ScoreEvent.ActorReward, 0f);
        Check("rejected entry logged", !ledger.Log[^1].Accepted);
        Check("rejected entry has 0 points", ledger.Log[^1].Points == 0, $"{ledger.Log[^1].Points}");
        Check("log has four entries", ledger.Log.Count == 4, $"{ledger.Log.Count}");
        Check("log order [0] = stop arrived", ledger.Log[0].Event == ScoreEvent.StopArrived);
        Check("log order [1] = accepted 0x07",
            ledger.Log[1].Event == ScoreEvent.TrafficLightPenalty && ledger.Log[1].Accepted);
        Check("log order [2] = accepted 0x08",
            ledger.Log[2].Event == ScoreEvent.ActorReward && ledger.Log[2].Accepted);
        Check("log order [3] = rejected 0x08",
            ledger.Log[3].Event == ScoreEvent.ActorReward && !ledger.Log[3].Accepted);
    }

    // ---------------------------------------------------------------- 13. unknown ids

    static void UnknownEventId() {
        var ledger = new ScoreLedger();
        bool accepted = ledger.AddEvent((ScoreEvent)0x20, 0f);
        Check("unknown new API returns false", !accepted);
        Check("unknown id is logged", ledger.Log.Count == 1, $"{ledger.Log.Count}");
        Check("unknown id reason", ledger.Log[^1].Reason == "unknown event id", ledger.Log[^1].Reason);
        Check("unknown id has 0 points", ledger.Log[^1].Points == 0, $"{ledger.Log[^1].Points}");
        Check("unknown id not counted", ledger.GetEventCount((ScoreEvent)0x20) == 0,
            $"{ledger.GetEventCount((ScoreEvent)0x20)}");

        bool threw = false;
        try {
            ledger.AddEvent((ScoreEvent)0x20);
        } catch (ArgumentOutOfRangeException) {
            threw = true;
        }
        Check("legacy API throws on unknown id", threw);
    }

    // ---------------------------------------------------------------- 14. time limit regression

    static void TimeLimitScoreRegression() {
        Check("time limit: no bonus window", ScoreLedger.TimeLimitScore(10f, 250, 0) == 0);
        Check("time limit: at time_limit", ScoreLedger.TimeLimitScore(250f, 250, 100) == 100,
            $"{ScoreLedger.TimeLimitScore(250f, 250, 100)}");
        // q = 0.25 -> floor(100 * 0.75^1.5 + 0.5) = 65.
        Check("time limit: quarter bonus window", ScoreLedger.TimeLimitScore(275f, 250, 100) == 65,
            $"{ScoreLedger.TimeLimitScore(275f, 250, 100)}");
        // q = 0.5 -> floor(100 * 0.5^1.5 + 0.5) = 35.
        Check("time limit: mid bonus window", ScoreLedger.TimeLimitScore(300f, 250, 100) == 35,
            $"{ScoreLedger.TimeLimitScore(300f, 250, 100)}");
        Check("time limit: bonus exhausted", ScoreLedger.TimeLimitScore(350f, 250, 100) == 0,
            $"{ScoreLedger.TimeLimitScore(350f, 250, 100)}");
        Check("time limit: over total", ScoreLedger.TimeLimitScore(400f, 250, 100) == 0);

        Check("time limit: missing time_limit", ScoreLedger.TimeLimitScore(10f, 0, 100) == 0);
        Check("time limit: missing bonus_time_limit", ScoreLedger.TimeLimitScore(10f, 100, 0) == 0);
    }

    // ---------------------------------------------------------------- traffic rule events

    /// <summary>
    /// F12 regressions: (a) the first observed frame must not count as a crossing (NaN seed),
    /// (b) a teleport from far behind the approach cannot be scored, (c) several lanes of one signal port
    /// score once, and (d) an outer lane of a six-lane approach still arms.
    /// </summary>
    static void TrafficRuleRegressions() {
        var approach = new TrafficRuleApproach(11, 0, 0, new Vec3(0f, 0f, 0f), new Vec3(0f, 0f, 1f),
            SignalPortId: 11, RoadLaneId: 0);
        Vec3 north = new(0f, 0f, 1f);

        var firstFrame = new TrafficRuleTracker(new[] { approach });
        Check("traffic rule: first frame past line is silent",
            firstFrame.Observe(new Vec3(0f, 0f, 0.5f), north, static (_, _) => TrafficLightState.Red).Outcome ==
            TrafficRuleOutcome.None);

        var teleport = new TrafficRuleTracker(new[] { approach });
        _ = teleport.Observe(new Vec3(0f, 0f, -100f), north, static (_, _) => TrafficLightState.Red);
        _ = teleport.Observe(new Vec3(0f, 0f, -80f), north, static (_, _) => TrafficLightState.Red);
        Check("traffic rule: far-behind seed cannot be a crossing",
            teleport.Observe(new Vec3(0f, 0f, 0.5f), north, static (_, _) => TrafficLightState.Red).Outcome ==
            TrafficRuleOutcome.None);

        var multiLane = new TrafficRuleTracker(new[] {
            new TrafficRuleApproach(11, 0, 0, new Vec3(0f, 0f, 0f), north, SignalPortId: 11, RoadLaneId: 0),
            new TrafficRuleApproach(11, 0, 0, new Vec3(3.5f, 0f, 0f), north, SignalPortId: 11, RoadLaneId: 1),
        });
        _ = multiLane.Observe(new Vec3(0f, 0f, -20f), north, static (_, _) => TrafficLightState.Red);
        TrafficRuleResult crossed = multiLane.Observe(new Vec3(0f, 0f, 0.5f), north,
            static (_, _) => TrafficLightState.Red);
        TrafficRuleResult second = multiLane.Observe(new Vec3(0f, 0f, 0.6f), north,
            static (_, _) => TrafficLightState.Red);
        Check("traffic rule: two lanes score once",
            crossed.Outcome == TrafficRuleOutcome.Violated && second.Outcome == TrafficRuleOutcome.None,
            $"first={crossed.Outcome} second={second.Outcome}");

        // Six-lane approach, player on the outer (bus) lane. The old table kept one lane per port, so a
        // player 17.5 m sideways from that representative line never armed.
        var six = new TrafficRuleApproach[6];
        for (int i = 0; i < six.Length; i++) {
            six[i] = new TrafficRuleApproach(20 + i, 0, 0, new Vec3(-8.75f + i * 3.5f, 0f, 0f), north,
                SignalPortId: 42, RoadLaneId: i);
        }
        var outer = new TrafficLightApproachTracker(six);
        Check("light approach: six lanes kept", outer.ApproachGroupCount == 6,
            $"entries={outer.ApproachGroupCount}");
        TrafficLightApproachResult outerFire = outer.Observe(new Vec3(8.75f, 0f, -1f), north,
            static (_, _) => TrafficLightState.Green);
        Check("light approach: outer bus lane fires", outerFire.Fired,
            $"fired={outerFire.Fired} state={outerFire.State}");
        Check("light approach: shared port fires once",
            !outer.Observe(new Vec3(8.75f, 0f, 0.5f), north, static (_, _) => TrafficLightState.Green).Fired);
    }

    static void TrafficRuleGeometry() {
        var approach = new TrafficRuleApproach(11, 0, 0, new Vec3(0f, 0f, 0f), new Vec3(0f, 0f, 1f));
        var tracker = new TrafficRuleTracker(new[] { approach });
        Check("traffic rule: approach table exposed", tracker.ApproachCount == 1);

        bool green = false;
        TrafficLightState State(int plan, int group) {
            Check("traffic rule: state resolver plan", plan == 0);
            Check("traffic rule: state resolver group", group == 0);
            return green ? TrafficLightState.Green : TrafficLightState.Red;
        }

        Vec3 north = new(0f, 0f, 1f);
        Check("traffic rule: far approach is silent",
            tracker.Observe(new Vec3(0f, 0f, -20f), north, State).Outcome == TrafficRuleOutcome.None);
        Check("traffic rule: before line is silent",
            tracker.Observe(new Vec3(0f, 0f, -1f), north, State).Outcome == TrafficRuleOutcome.None);

        green = true;
        TrafficRuleResult obeyed = tracker.Observe(new Vec3(0f, 0f, 0.5f), north, State);
        Check("traffic rule: green crossing obeyed", obeyed.Outcome == TrafficRuleOutcome.Obeyed);
        Check("traffic rule: obeyed junction", obeyed.JunctionId == 11);
        Check("traffic rule: obeyed plan", obeyed.PlanIndex == 0);
        Check("traffic rule: obeyed group", obeyed.Group == 0);
        Check("traffic rule: crossing is consumed once",
            tracker.Observe(new Vec3(0f, 0f, 5f), north, State).Outcome == TrafficRuleOutcome.None);

        Check("traffic rule: rearm is silent",
            tracker.Observe(new Vec3(0f, 0f, -15f), north, State).Outcome == TrafficRuleOutcome.None);
        green = false;
        Check("traffic rule: red crossing violated",
            tracker.Observe(new Vec3(0f, 0f, 0.2f), north, State).Outcome == TrafficRuleOutcome.Violated);

        var yellowTracker = new TrafficRuleTracker(new[] { approach });
        _ = yellowTracker.Observe(new Vec3(0f, 0f, -1f), north, (_, _) => TrafficLightState.Yellow);
        Check("traffic rule: yellow crossing is not scored",
            yellowTracker.Observe(new Vec3(0f, 0f, 0.1f), north, (_, _) => TrafficLightState.Yellow).Outcome ==
            TrafficRuleOutcome.None);

        var headingTracker = new TrafficRuleTracker(new[] { approach });
        Vec3 south = new(0f, 0f, -1f);
        _ = headingTracker.Observe(new Vec3(0f, 0f, -1f), south, (_, _) => TrafficLightState.Green);
        Check("traffic rule: wrong heading is not scored",
            headingTracker.Observe(new Vec3(0f, 0f, 0.5f), south, (_, _) => TrafficLightState.Green).Outcome ==
            TrafficRuleOutcome.None);

        var lateralTracker = new TrafficRuleTracker(new[] { approach });
        _ = lateralTracker.Observe(new Vec3(20f, 0f, -1f), north, (_, _) => TrafficLightState.Green);
        Check("traffic rule: lateral offset is not scored",
            lateralTracker.Observe(new Vec3(20f, 0f, 0.5f), north, (_, _) => TrafficLightState.Green).Outcome ==
            TrafficRuleOutcome.None);

        // A far-along pass on an adjacent road (large lateral offset) or an elevated road must not disarm
        // the approach; after returning to the line the crossing must still be judged.
        var adjacent = new TrafficRuleTracker(new[] { approach });
        _ = adjacent.Observe(new Vec3(0f, 0f, -1f), north, static (_, _) => TrafficLightState.Red);
        _ = adjacent.Observe(new Vec3(40f, 0f, 70f), north, static (_, _) => TrafficLightState.Red);
        _ = adjacent.Observe(new Vec3(0f, 0f, -1f), north, static (_, _) => TrafficLightState.Red);
        Check("traffic rule: adjacent-road pass keeps armed",
            adjacent.Observe(new Vec3(0f, 0f, 0.5f), north, static (_, _) => TrafficLightState.Red).Outcome ==
            TrafficRuleOutcome.Violated);

        var elevated = new TrafficRuleTracker(new[] { approach });
        _ = elevated.Observe(new Vec3(0f, 0f, -1f), north, static (_, _) => TrafficLightState.Red);
        _ = elevated.Observe(new Vec3(0f, 10f, 70f), north, static (_, _) => TrafficLightState.Red);
        _ = elevated.Observe(new Vec3(0f, 0f, -1f), north, static (_, _) => TrafficLightState.Red);
        Check("traffic rule: elevated pass keeps armed",
            elevated.Observe(new Vec3(0f, 0f, 0.5f), north, static (_, _) => TrafficLightState.Red).Outcome ==
            TrafficRuleOutcome.Violated);

        // A real drive past the line on the same lane still disarms, and only backing away re-arms.
        var passed = new TrafficRuleTracker(new[] { approach });
        _ = passed.Observe(new Vec3(0f, 0f, -1f), north, static (_, _) => TrafficLightState.Red);
        _ = passed.Observe(new Vec3(0f, 0f, 70f), north, static (_, _) => TrafficLightState.Red);
        Check("traffic rule: same-lane pass disarms",
            passed.Observe(new Vec3(0f, 0f, 0.5f), north, static (_, _) => TrafficLightState.Red).Outcome ==
            TrafficRuleOutcome.None);
        _ = passed.Observe(new Vec3(0f, 0f, -20f), north, static (_, _) => TrafficLightState.Red);
        Check("traffic rule: backing away re-arms after a real pass",
            passed.Observe(new Vec3(0f, 0f, 0.5f), north, static (_, _) => TrafficLightState.Red).Outcome ==
            TrafficRuleOutcome.Violated);

        var signalPlan = new TrafficSignalPlan {
            JunctionIds = new[] { 1, 2 },
            JunctionGroups = new[] { 0, 1 },
            GroupCount = 2,
        };
        var controller = new TrafficSignalController(new[] { signalPlan }, 20f, 2f, 1f);
        Check("traffic rule: group 0 green at cycle start",
            controller.GetGroupState(0, 0, 0f) == TrafficLightState.Green);
        Check("traffic rule: group 1 red at cycle start",
            controller.GetGroupState(0, 1, 0f) == TrafficLightState.Red);
        Check("traffic rule: group 0 yellow after green",
            controller.GetGroupState(0, 0, 21f) == TrafficLightState.Yellow);
        Check("traffic rule: group 1 green in second slot",
            controller.GetGroupState(0, 1, 23.5f) == TrafficLightState.Green);
        Check("traffic rule: unknown group is red",
            controller.GetGroupState(0, 9, 0f) == TrafficLightState.Red);

        var headPlan = new TrafficSignalPlan {
            JunctionIds = new[] { 1, 2 },
            JunctionGroups = new[] { 0, 1 },
            GroupCount = 2,
            Lights = new[] { new TrafficSignalLight { Group = 1 } },
        };
        var headController = new TrafficSignalController(new[] { headPlan }, 20f, 2f, 1f);
        Check("traffic rule: light head delegates to group state",
            headController.GetLightState(0, 0, 23.5f) == headController.GetGroupState(0, 1, 23.5f)
            && headController.GetLightState(0, 0, 23.5f) == TrafficLightState.Green,
            $"head={headController.GetLightState(0, 0, 23.5f)} " +
            $"group={headController.GetGroupState(0, 1, 23.5f)}");
        Check("traffic rule: invalid light head is red",
            headController.GetLightState(0, 9, 0f) == TrafficLightState.Red);
    }

    static void StopPrecisionReward() {
        // Original 0x15 falloff (docs/scoring-parity-report.md §2, FUN_004e2150 / FUN_004e20f0):
        // three terms of up to 20 points; lateral 0.25→0.5 m, longitudinal 1.0→2.5 m,
        // heading 11→23°.
        CheckNear("stop precision perfect", 60f,
            RouteSession.ComputeStopPrecisionValue(0f, 0f, 0f), 1e-4f);
        CheckNear("stop precision at every full threshold", 60f,
            RouteSession.ComputeStopPrecisionValue(
                RouteSession.StopPrecisionLateralFullMeters,
                RouteSession.StopPrecisionLongitudinalFullMeters,
                RouteSession.StopPrecisionHeadingFullDegrees), 1e-4f);
        CheckNear("stop precision at every zero threshold", 0f,
            RouteSession.ComputeStopPrecisionValue(
                RouteSession.StopPrecisionLateralZeroMeters,
                RouteSession.StopPrecisionLongitudinalZeroMeters,
                RouteSession.StopPrecisionHeadingZeroDegrees), 1e-4f);
        CheckNear("stop precision midpoint terms", 30f,
            RouteSession.ComputeStopPrecisionValue(0.375f, 1.75f, 17f), 1e-3f);
        CheckNear("stop precision lateral only", 40f,
            RouteSession.ComputeStopPrecisionValue(0.5f, 0f, 0f), 1e-4f);
        CheckNear("stop precision longitudinal only", 40f,
            RouteSession.ComputeStopPrecisionValue(0f, 2.5f, 0f), 1e-4f);
        CheckNear("stop precision heading only", 40f,
            RouteSession.ComputeStopPrecisionValue(0f, 0f, 23f), 1e-4f);
        CheckNear("stop precision term full", 20f,
            RouteSession.ComputeStopPrecisionTerm(0.1f,
                RouteSession.StopPrecisionLateralFullMeters, RouteSession.StopPrecisionLateralZeroMeters), 1e-4f);

        // Bus-lane session wiring: a perfect stop adds +60 (0x15).
        RouteDefinition route = SyntheticRoute(MissionControllerKind.BusLane, drive: [10, 10], dwell: [0, 0]);
        var session = new RouteSession(route);
        session.Start();
        int points = session.ReportStopPrecision(0f, 0f, 0f);
        Check("stop precision bus points", points == 60, $"{points}");
        Check("stop precision bonus points", session.Score.BonusPoints == 60, $"{session.Score.BonusPoints}");
        Check("stop precision uses 0x15",
            session.Score.GetEventCount(ScoreEvent.VariableRewardUnexposed) == 1,
            $"{session.Score.GetEventCount(ScoreEvent.VariableRewardUnexposed)}");
        Check("stop precision raises session event",
            session.Events.Any(e => e.Type == RouteSessionEventType.StopPrecision),
            $"{session.Events.Count} events");

        StopArrivalResult arrival = session.ArriveAtStop(1);
        Check("stop precision arrival accepted", arrival.Accepted, arrival.RejectReason);
        session.CompleteStop();
        Check("stop precision finished", session.Phase == RouteSessionPhase.Finished, $"{session.Phase}");
        Check("stop precision ignored when finished", session.ReportStopPrecision(0f, 0f, 0f) == 0);

        // Outside the precision window nothing is scored.
        var outside = new RouteSession(SyntheticRoute(MissionControllerKind.BusLane, drive: [10, 10], dwell: [0, 0]));
        outside.Start();
        Check("stop precision outside window", outside.ReportStopPrecision(1f, 5f, 40f) == 0);
        Check("stop precision outside window no event",
            outside.Score.GetEventCount(ScoreEvent.VariableRewardUnexposed) == 0);

        // Prison policy drops 0x15 but the session event is still observable.
        var prison = new RouteSession(SyntheticRoute(MissionControllerKind.Prison, drive: [10, 10], dwell: [0, 0]));
        prison.Start();
        Check("stop precision prison filtered", prison.ReportStopPrecision(0f, 0f, 0f) == 0);
        Check("stop precision prison no 0x15",
            prison.Score.GetEventCount(ScoreEvent.VariableRewardUnexposed) == 0,
            $"{prison.Score.GetEventCount(ScoreEvent.VariableRewardUnexposed)}");
        Check("stop precision prison still raises event",
            prison.Events.Any(e => e.Type == RouteSessionEventType.StopPrecision),
            $"{prison.Events.Count} events");
    }

    static void PrisonOffRoutePenalty() {
        // Original 0x0A (docs/scoring-parity-report.md §2, FUN_004e35d0 called from the prison tick
        // FUN_004e3e00): squared waypoint distance vs 40000.0 (200 m), timer ctrl+0x140 resets to
        // -10.0 (10 s), accumulator ctrl+0x128 moves ±5/s capped at 25.
        Check("off-route radius constant",
            MathF.Abs(RouteSession.PrisonOffRouteRadiusMeters - 200f) < 1e-4f,
            $"{RouteSession.PrisonOffRouteRadiusMeters}");
        Check("off-route penalty seconds constant",
            MathF.Abs(RouteSession.PrisonOffRoutePenaltySeconds - 10f) < 1e-4f,
            $"{RouteSession.PrisonOffRoutePenaltySeconds}");

        var prison = new RouteSession(SyntheticRoute(MissionControllerKind.Prison, drive: [10, 10, 10], dwell: [0, 0, 0]));
        prison.Start();

        for (int i = 0; i < 3; i++) {
            prison.TickPrisonOffRoute(0.5f, 12f);
        }
        CheckNear("off-route timer armed by proximity", -10f, prison.OffRouteTimerSeconds, 1e-4f);
        CheckNear("off-route accumulator grows near waypoint", 7.5f, prison.OffRouteAccumulator, 1e-4f);
        Check("off-route no penalty near waypoint",
            prison.Score.GetEventCount(ScoreEvent.TrafficManeuverPenalty) == 0,
            $"{prison.Score.GetEventCount(ScoreEvent.TrafficManeuverPenalty)}");

        for (int i = 0; i < 19; i++) {
            Check("off-route not yet penalized", !prison.TickPrisonOffRoute(0.5f, 250f));
        }
        Check("off-route no penalty before 10 s",
            prison.Score.GetEventCount(ScoreEvent.TrafficManeuverPenalty) == 0,
            $"{prison.Score.GetEventCount(ScoreEvent.TrafficManeuverPenalty)}");
        CheckNear("off-route accumulator decays far from waypoint", 0f, prison.OffRouteAccumulator, 1e-4f);
        CheckNear("off-route timer reaches zero", -0.5f, prison.OffRouteTimerSeconds, 1e-4f);

        // Timer is checked before dt is added: the boundary frame arms the next frame.
        Check("off-route boundary frame not penalized", !prison.TickPrisonOffRoute(0.5f, 250f));
        CheckNear("off-route timer at boundary", 0f, prison.OffRouteTimerSeconds, 1e-4f);
        Check("off-route penalized after boundary", prison.TickPrisonOffRoute(0.5f, 250f));
        Check("off-route event count", prison.Score.GetEventCount(ScoreEvent.TrafficManeuverPenalty) == 1,
            $"{prison.Score.GetEventCount(ScoreEvent.TrafficManeuverPenalty)}");
        Check("off-route penalty points", prison.Score.PenaltyPoints == 10, $"{prison.Score.PenaltyPoints}");
        CheckNear("off-route timer reset after penalty", -9.5f, prison.OffRouteTimerSeconds, 1e-4f);

        prison.TickPrisonOffRoute(0.5f, 5f);
        CheckNear("off-route timer reset by proximity", -10f, prison.OffRouteTimerSeconds, 1e-4f);

        for (int i = 0; i < 10; i++) {
            prison.TickPrisonOffRoute(1f, 5f);
        }
        CheckNear("off-route accumulator cap", 25f, prison.OffRouteAccumulator, 1e-4f);

        // The bus-lane controller has no call site for FUN_004e35d0: the rule is prison-only.
        var bus = new RouteSession(SyntheticRoute(MissionControllerKind.BusLane, drive: [10, 10], dwell: [0, 0]));
        bus.Start();
        Check("off-route ignored on bus lane", !bus.TickPrisonOffRoute(1f, 250f));
        Check("off-route no bus-lane event",
            bus.Score.GetEventCount(ScoreEvent.TrafficManeuverPenalty) == 0);
        CheckNear("off-route bus-lane timer untouched", -10f, bus.OffRouteTimerSeconds, 1e-4f);

        // A finished prison mission no longer accumulates off-route risk.
        Check("off-route stop accepted", prison.ArriveAtStop(1).Accepted);
        prison.CompleteStop();
        Check("off-route second stop accepted", prison.ArriveAtStop(2).Accepted);
        prison.CompleteStop();
        Check("off-route finished", prison.Phase == RouteSessionPhase.Finished);
        Check("off-route ignored when finished", !prison.TickPrisonOffRoute(1f, 250f));
    }

    static void PrisonQuestMarker() {
        // FUN_004e3730 (prison quest handler): the helicopter waypoint advances along the
        // quest_point_item polyline at ctrl+0x128; FUN_004e35d0 ramps that speed ±5 m/s (cap 25)
        // depending on whether the player is within the 200 m off-route radius. 0x0A measures the
        // player against this marker (ctrl+0xDC..0xE4), so the marker is the prison waypoint.
        Check("quest marker speed ramp constant",
            MathF.Abs(RouteSession.PrisonQuestMarkerSpeedRamp - 5f) < 1e-4f,
            $"{RouteSession.PrisonQuestMarkerSpeedRamp}");
        Check("quest marker speed cap constant",
            MathF.Abs(RouteSession.PrisonQuestMarkerSpeedMax - 25f) < 1e-4f,
            $"{RouteSession.PrisonQuestMarkerSpeedMax}");

        var route = SyntheticRoute(MissionControllerKind.Prison, drive: [1000, 1000], dwell: [0, 0]);
        route.QuestPointPositions.Add(new Vec3(0, 0, 0));
        route.QuestPointPositions.Add(new Vec3(100, 0, 0));
        route.QuestPointPositions.Add(new Vec3(100, 100, 0));
        var session = new RouteSession(route);
        session.Start();

        Check("quest marker seeds from the first point", session.TickPrisonQuestPath(1f, new Vec3(0, 0, 0)));
        CheckNear("quest marker speed after 1 s", 5f, session.PrisonQuestMarkerSpeed, 1e-4f);
        CheckNear("quest marker x after 1 s", 5f, session.PrisonQuestMarkerPosition.x, 1e-4f);
        CheckNear("quest marker y after 1 s", 0f, session.PrisonQuestMarkerPosition.y, 1e-4f);

        Check("quest marker ignores non-positive dt", !session.TickPrisonQuestPath(0f, new Vec3(0, 0, 0)));

        // Stay on the marker: speed ramps to the 25 m/s cap and the marker traverses both segments.
        for (int i = 0; i < 40; i++) {
            session.TickPrisonQuestPath(1f, session.PrisonQuestMarkerPosition);
        }
        Check("quest marker reaches the last segment",
            session.PrisonQuestSegmentIndex == route.QuestPointPositions.Count - 1,
            $"{session.PrisonQuestSegmentIndex}");
        CheckNear("quest marker speed capped", 25f, session.PrisonQuestMarkerSpeed, 1e-4f);
        CheckNear("quest marker clamps at last point x", 100f, session.PrisonQuestMarkerPosition.x, 0.01f);
        CheckNear("quest marker clamps at last point y", 100f, session.PrisonQuestMarkerPosition.y, 0.01f);
        Check("quest marker stops moving at the end", !session.TickPrisonQuestPath(1f, new Vec3(100, 100, 0)));
        CheckNear("quest marker distance helper", 0f,
            session.DistanceToPrisonQuestMarker(new Vec3(100, 100, 0)), 0.01f);

        var busRoute = SyntheticRoute(MissionControllerKind.BusLane, drive: [10, 10], dwell: [0, 0]);
        busRoute.QuestPointPositions.Add(new Vec3(0, 0, 0));
        var bus = new RouteSession(busRoute);
        bus.Start();
        Check("quest marker inert on bus lanes", !bus.TickPrisonQuestPath(1f, new Vec3(0, 0, 0)));
        Check("quest marker not initialised on bus lanes", !bus.PrisonQuestMarkerInitialized);
    }

    static void ImpactAccumulator() {
        // Original 0x03 (FUN_004f7290): the contact solver adds squared contact magnitudes to a
        // damage accumulator; only a sum above 0.5 scores -40 and resets the accumulator to -10.0.
        CheckNear("impact threshold", 0.5f, RouteSession.ImpactPenaltyThreshold, 1e-6f);
        CheckNear("impact reset value", -10f, RouteSession.ImpactPenaltyReset, 1e-6f);

        var route = SyntheticRoute(MissionControllerKind.BusLane, drive: [1000, 1000], dwell: [0, 0]);
        var session = new RouteSession(route);
        session.Start();
        CheckNear("impact accumulator starts at zero", 0f, session.ImpactAccumulator, 1e-6f);
        Check("impact below threshold is ignored", !session.ReportImpact(0.25f));
        CheckNear("impact below threshold accumulates", 0.25f, session.ImpactAccumulator, 1e-6f);
        Check("impact crossing the threshold scores", session.ReportImpact(0.3f));
        Check("impact penalty is -40", session.Score.PenaltyPoints == 40 && session.Score.PenaltyCount == 1);
        Check("impact records 0x03 once", session.Score.GetEventCount(ScoreEvent.SchedulePressure) == 1);
        CheckNear("impact accumulator resets to -10", -10f, session.ImpactAccumulator, 1e-6f);
        Check("impact event raised", session.Events.Any(e => e.Type == RouteSessionEventType.Impact));
        Check("negative impact is ignored", !session.ReportImpact(-1f));
        Check("accumulator unchanged by negative impact", session.ImpactAccumulator < 0f);

        var prisonRoute = SyntheticRoute(MissionControllerKind.Prison, drive: [1000, 1000], dwell: [0, 0]);
        var prison = new RouteSession(prisonRoute);
        prison.Start();
        Check("prison impact not scored", !prison.ReportImpact(1f) && prison.Score.PenaltyPoints == 0);
        // The damage accumulator resets on every emission even when the controller policy filters
        // the score event (the filter lives in the controller, not in the contact solver).
        CheckNear("prison impact accumulator resets", -10f, prison.ImpactAccumulator, 1e-6f);
    }

    static void TrafficRuleSession() {
        // Long legs avoid the synthetic timetable expiring while the quality meter fills.
        var route = SyntheticRoute(MissionControllerKind.BusLane, new[] { 1000, 1000 }, new[] { 0, 0 });
        var session = new RouteSession(route);
        session.Start();
        session.Tick(600f, 0f);

        Check("traffic rule session: none is ignored", !session.ReportTrafficRule(TrafficRuleOutcome.None));
        Check("traffic rule session: obeyed scored", session.ReportTrafficRule(TrafficRuleOutcome.Obeyed));
        Check("traffic rule session: obeyed points", session.Score.BonusPoints == 30, $"{session.Score.BonusPoints}");
        Check("traffic rule session: obeyed event count",
            session.Score.GetEventCount(ScoreEvent.TrafficRuleObeyed) == 1);
        Check("traffic rule session: obeyed session event",
            session.Events.Any(e => e.Type == RouteSessionEventType.TrafficRuleObeyed));

        Check("traffic rule session: violated scored", session.ReportTrafficRule(TrafficRuleOutcome.Violated));
        Check("traffic rule session: violated points", session.Score.PenaltyPoints == 200,
            $"{session.Score.PenaltyPoints}");
        Check("traffic rule session: violated event count",
            session.Score.GetEventCount(ScoreEvent.TrafficViolation) == 1);
        CheckNear("traffic rule session: violated quality A", 0.9f, session.Score.QualityA, 1e-4f);
        CheckNear("traffic rule session: violated quality B", 0.95f, session.Score.QualityB, 1e-4f);
        Check("traffic rule session: violated session event",
            session.Events.Any(e => e.Type == RouteSessionEventType.TrafficRuleViolated));

        // The session starts parked at stop 0, so stop 1 is the first target.
        Check("traffic rule session: stop 1 accepted", session.ArriveAtStop(1).Accepted);
        session.CompleteStop();
        Check("traffic rule session: finished", session.Phase == RouteSessionPhase.Finished);
        Check("traffic rule session: finished rejects obeyed",
            !session.ReportTrafficRule(TrafficRuleOutcome.Obeyed));
        Check("traffic rule session: finished rejects violated",
            !session.ReportTrafficRule(TrafficRuleOutcome.Violated));

        var prison = new RouteSession(SyntheticRoute(MissionControllerKind.Prison, new[] { 1000, 1000 }, new[] { 0, 0 }));
        prison.Start();
        Check("traffic rule session: prison filters obeyed", !prison.ReportTrafficRule(TrafficRuleOutcome.Obeyed));
        Check("traffic rule session: prison filters violated", !prison.ReportTrafficRule(TrafficRuleOutcome.Violated));
        Check("traffic rule session: prison has no points", prison.Score.BonusPoints == 0 && prison.Score.PenaltyPoints == 0);
        Check("traffic rule session: prison still raises events",
            prison.Events.Any(e => e.Type == RouteSessionEventType.TrafficRuleObeyed) &&
            prison.Events.Any(e => e.Type == RouteSessionEventType.TrafficRuleViolated));
    }

    static void TrafficLightApproachGeometry() {
        // Two lanes of the same signalised port (junction 7 / plan 0 / group 0) and one unrelated
        // port: the tracker dedupes to two approach groups.
        var approaches = new[] {
            new TrafficRuleApproach(7, 0, 0, new Vec3(0f, 0f, 0f), new Vec3(0f, 0f, 1f), RoadLaneId: 0),
            new TrafficRuleApproach(7, 0, 0, new Vec3(5f, 0f, 0f), new Vec3(0f, 0f, 1f), RoadLaneId: 1),
            new TrafficRuleApproach(8, 1, 1, new Vec3(100f, 0f, 0f), new Vec3(1f, 0f, 0f), RoadLaneId: 2),
        };
        var tracker = new TrafficLightApproachTracker(approaches);
        Check("approach tracker keeps every lane entry", tracker.ApproachGroupCount == 3,
            $"{tracker.ApproachGroupCount}");

        Vec3 heading = new(0f, 0f, 1f);
        TrafficLightApproachResult first = tracker.Observe(
            new Vec3(0f, 0f, -20f), heading, static (_, _) => TrafficLightState.Red);
        Check("approach first entry fires", first.Fired);
        Check("approach red state", first.State == TrafficLightState.Red, $"{first.State}");
        Check("approach junction id", first.JunctionId == 7, $"{first.JunctionId}");
        Check("approach dedupe: same zone fires once",
            !tracker.Observe(new Vec3(0f, 0f, -15f), heading, static (_, _) => TrafficLightState.Green).Fired);

        // Leaving the approach (far behind or past the line) re-arms it.
        Check("approach: far behind does not fire",
            !tracker.Observe(new Vec3(0f, 0f, -100f), heading, static (_, _) => TrafficLightState.Green).Fired);
        TrafficLightApproachResult second = tracker.Observe(
            new Vec3(0f, 0f, -20f), heading, static (_, _) => TrafficLightState.Green);
        Check("approach re-arms and fires green", second.Fired && second.State == TrafficLightState.Green,
            $"{second.Fired}/{second.State}");

        // After a left/right turn `along` stays near the line but the car is far off to the side; the old
        // `&& nearLane` guard never re-armed such an approach (it could never score that port again).
        var turnTracker = new TrafficLightApproachTracker(approaches);
        TrafficLightApproachResult turnFirst = turnTracker.Observe(
            new Vec3(0f, 0f, -20f), heading, static (_, _) => TrafficLightState.Green);
        Check("approach-turn first fires", turnFirst.Fired);
        Check("approach-turn far aside does not fire",
            !turnTracker.Observe(new Vec3(60f, 0f, 20f), heading,
                static (_, _) => TrafficLightState.Green).Fired);
        TrafficLightApproachResult turnSecond = turnTracker.Observe(
            new Vec3(0f, 0f, -20f), heading, static (_, _) => TrafficLightState.Green);
        Check("approach re-arms after a sideways turn", turnSecond.Fired,
            $"fired={turnSecond.Fired} state={turnSecond.State}");

        // Lateral offset beyond the lane tolerance and opposite heading are ignored.
        var sideTracker = new TrafficLightApproachTracker(approaches);
        Check("approach: too far laterally ignored",
            !sideTracker.Observe(new Vec3(20f, 0f, -20f), heading,
                static (_, _) => TrafficLightState.Red).Fired);
        Check("approach: wrong heading ignored",
            !sideTracker.Observe(new Vec3(0f, 0f, -20f), new Vec3(0f, 0f, -1f),
                static (_, _) => TrafficLightState.Red).Fired);

        // Yellow is reported but the session ignores it (retail transition slot emits nothing).
        var yellowTracker = new TrafficLightApproachTracker(approaches);
        TrafficLightApproachResult yellow = yellowTracker.Observe(
            new Vec3(0f, 0f, -20f), heading, static (_, _) => TrafficLightState.Yellow);
        Check("approach yellow reported", yellow.Fired && yellow.State == TrafficLightState.Yellow,
            $"{yellow.Fired}/{yellow.State}");
    }

    static void RatingThresholds() {
        Check("rating: four observed thresholds", MissionRating.ObservedThresholds.SequenceEqual([2, 20, 200, 2000]),
            string.Join(",", MissionRating.ObservedThresholds));
        Check("rating: mapping stays unknown", !MissionRating.MappingKnown);
        bool mapped = MissionRating.TryEvaluate(9999, out int rating);
        Check("rating: no fabricated evaluation", !mapped && rating == MissionRating.Unknown,
            $"mapped={mapped} rating={rating}");
        Check("rating: unknown sentinel is -1", MissionRating.Unknown == -1, $"{MissionRating.Unknown}");
    }

    // ---------------------------------------------------------------- builders
    static RouteDefinition SyntheticRoute(MissionControllerKind kind, int[] drive, int[] dwell) {
        int count = drive.Length;
        var stops = new RouteStopDefinition[count];
        for (int i = 0; i < count; i++) {
            stops[i] = new RouteStopDefinition {
                Order = i,
                StopId = (uint)(100 + i),
                StopNum = (ushort)i,
                PlannedDriveSeconds = drive[i],
                PlannedDwellSeconds = dwell[i],
                PlannedArrivalSeconds = 0,
                PlannedDepartureSeconds = 0,
                EnteringPassengers = 0,
                MaxLeavingPassengers = 0,
            };
        }
        return new RouteDefinition {
            MissionId = kind == MissionControllerKind.Prison ? "synthetic-prison" : "synthetic-buslane",
            ControllerType = MissionControllerTypes.ToText(kind),
            ControllerKind = kind,
            TimetableAvailable = true,
            TimeLimit = 100,
            BonusTimeLimit = 10,
            Stops = stops,
            VehicleCapacitySitting = 20,
        };
    }

    // ---------------------------------------------------------------- assertions

    static void Checked(string name, Action test) {
        try {
            test();
        } catch (Exception ex) {
            _failures++;
            Console.Error.WriteLine($"  FAIL [{name}] unexpected {ex.GetType().Name}: {ex.Message}");
        }
    }

    static void Check(string label, bool condition, string detail = null) {
        _checks++;
        if (!condition) {
            _failures++;
            Console.Error.WriteLine($"  FAIL {label}{(detail == null ? "" : $": {detail}")}");
        }
    }

    static void CheckContains(string label, string actual, string expected) {
        _checks++;
        if (actual == null || !actual.Contains(expected, StringComparison.Ordinal)) {
            _failures++;
            Console.Error.WriteLine($"  FAIL {label}: '{actual}' does not contain '{expected}'");
        }
    }

    static void CheckNear(string label, float expected, float actual, float tolerance) {
        _checks++;
        if (Math.Abs(expected - actual) > tolerance) {
            _failures++;
            Console.Error.WriteLine($"  FAIL {label}: expected {expected}, actual {actual}");
        }
    }
}
