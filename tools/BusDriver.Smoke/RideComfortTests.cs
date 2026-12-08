using System;
using BusDriver.Core.Game;

namespace BusDriver.Smoke;

/// <summary>
/// Headless tests for the passenger-comfort channel: the g/jerk filtering and satisfaction index in
/// <see cref="RideComfortSampler"/>, its discontinuity (teleport/impact) rejection, and the route
/// session wiring that turns a measured intensive-braking edge into the original 0x0C event (-100)
/// under the shared 5 s lock.
/// </summary>
internal static class RideComfortTests {
    const float Dt = 1f / 60f;
    static int _checks;
    static int _failures;

    public static int Run() {
        _checks = 0;
        _failures = 0;
        Console.WriteLine("=== RideComfortTests ===");
        Checked("g conversion and low-pass", GConversion);
        Checked("jerk derivation", JerkDerivation);
        Checked("harsh braking edge and hysteresis", HarshBrakingEdge);
        Checked("discontinuity rejection", DiscontinuityRejection);
        Checked("lateral and jerk satisfaction", LateralAndJerkSatisfaction);
        Checked("session intensive-braking 0x0C", SessionHarshBraking);
        Checked("prison policy rejects 0x0C", PrisonRejection);
        Checked("session stops after finish", SessionFinished);
        Checked("sampler reset", Reset);

        Console.WriteLine($"checks={_checks}, failures={_failures}");
        if (_failures == 0) {
            Console.WriteLine("RideComfortTests PASS");
            return 0;
        }
        Console.Error.WriteLine($"RideComfortTests FAIL ({_failures})");
        return 1;
    }

    static void GConversion() {
        var sampler = new RideComfortSampler();
        RideComfortSample sample = default;
        for (int i = 0; i < 120; i++) {
            sample = sampler.Sample(Dt, -4f, 1f, 10f);
        }
        CheckNear("longitudinal g", -4f / RideComfortSampler.GravityMs2, sample.LongitudinalG, 0.01f);
        CheckNear("lateral g", 1f / RideComfortSampler.GravityMs2, sample.LateralG, 0.01f);
        Check("satisfaction below 100 after hard braking", sampler.Satisfaction < 100f,
            $"{sampler.Satisfaction:0.00}");
        Check("satisfaction stays in range",
            sampler.Satisfaction >= 0f && sampler.Satisfaction <= 100f, $"{sampler.Satisfaction:0.00}");
        Check("peak braking recorded", sampler.PeakBrakingG > 0.35f, $"{sampler.PeakBrakingG:0.000}");
    }

    static void JerkDerivation() {
        var sampler = new RideComfortSampler();
        float peak = 0f;
        for (int i = 0; i < 300; i++) {
            sampler.Sample(Dt, -4f, 0f, 10f);
            peak = MathF.Max(peak, MathF.Abs(sampler.JerkMs3));
        }
        Check("onset produces measurable jerk", peak > RideComfortSampler.JerkComfortThresholdMs3,
            $"{peak:0.0} m/s³");
        Check("jerk settles at constant deceleration", MathF.Abs(sampler.JerkMs3) < 0.25f,
            $"{sampler.JerkMs3:0.000} m/s³");
        Check("peak jerk mirrored", sampler.PeakJerkMs3 >= peak - 1e-4f, $"{sampler.PeakJerkMs3:0.0}");
    }

    static void HarshBrakingEdge() {
        var sampler = new RideComfortSampler();
        int edges = 0;
        for (int i = 0; i < 90; i++) {
            if (sampler.Sample(Dt, -4f, 0f, 10f).HarshBraking) {
                edges++;
            }
        }
        Check("one edge per braking episode", edges == 1 && sampler.HarshBrakingCount == 1,
            $"edges={edges} count={sampler.HarshBrakingCount}");

        for (int i = 0; i < 90; i++) {
            sampler.Sample(Dt, -4f, 0f, 10f);
        }
        Check("sustained braking does not re-score", sampler.HarshBrakingCount == 1,
            $"{sampler.HarshBrakingCount}");

        // Below the release threshold the latch clears, so a second stop can score again.
        for (int i = 0; i < 45; i++) {
            sampler.Sample(Dt, -1f, 0f, 10f);
        }
        Check("latch released", !sampler.HarshBrakingLatched);
        bool second = false;
        for (int i = 0; i < 90 && !second; i++) {
            second = sampler.Sample(Dt, -4f, 0f, 10f).HarshBraking;
        }
        Check("second braking episode scores again", second && sampler.HarshBrakingCount == 2,
            $"second={second} count={sampler.HarshBrakingCount}");

        // Too slow to count: crawling to a stop is not intensive braking.
        var slow = new RideComfortSampler();
        for (int i = 0; i < 90; i++) {
            slow.Sample(Dt, -4f, 0f, 0.5f);
        }
        Check("low-speed braking never scores", slow.HarshBrakingCount == 0,
            $"{slow.HarshBrakingCount}");
    }

    static void DiscontinuityRejection() {
        var sampler = new RideComfortSampler();
        RideComfortSample spike = sampler.Sample(Dt, -500f, 0f, 10f);
        Check("teleport spike discarded", spike.DiscontinuityIgnored && !spike.HarshBraking &&
              sampler.HarshBrakingCount == 0, $"{spike.DiscontinuityIgnored}");
        CheckNear("spike leaves filters clear", 0f, sampler.LongitudinalG, 1e-4f);

        RideComfortSample airborne = sampler.Sample(Dt, -4f, 0f, 10f, grounded: false);
        Check("airborne sample ignored", airborne.DiscontinuityIgnored && !airborne.HarshBraking);
        for (int i = 0; i < 90; i++) {
            sampler.Sample(Dt, -4f, 0f, 10f);
        }
        Check("grounded braking still scores after spike", sampler.HarshBrakingCount == 1,
            $"{sampler.HarshBrakingCount}");
    }

    static void LateralAndJerkSatisfaction() {
        var sampler = new RideComfortSampler();
        for (int i = 0; i < 120; i++) {
            sampler.Sample(Dt, 0f, 5f, 10f);
        }
        Check("lateral acceleration drops satisfaction", sampler.Satisfaction < 100f,
            $"{sampler.Satisfaction:0.00}");
        Check("lateral acceleration is not intensive braking", sampler.HarshBrakingCount == 0,
            $"{sampler.HarshBrakingCount}");
        float before = sampler.Satisfaction;
        for (int i = 0; i < 600; i++) {
            sampler.Sample(Dt, 0f, 0f, 10f);
        }
        Check("satisfaction recovers when comfortable", sampler.Satisfaction > before,
            $"{before:0.00} -> {sampler.Satisfaction:0.00}");
    }

    static void SessionHarshBraking() {
        RouteSession session = SyntheticSession(MissionControllerKind.BusLane);
        session.Start();
        for (int i = 0; i < 60; i++) {
            session.Tick(Dt, 10f);
            session.TickRideComfort(Dt, -4f, 0f, 10f);
        }

        Check("session scores -100", session.Score.PenaltyPoints == 100,
            $"{session.Score.PenaltyPoints}");
        Check("final score is -100", session.Score.FinalScore == -100, $"{session.Score.FinalScore}");
        Check("0x0C counted once", session.Score.GetEventCount(ScoreEvent.Collision) == 1,
            $"{session.Score.GetEventCount(ScoreEvent.Collision)}");
        Check("scored edge counted", session.HarshBrakingScoredCount == 1,
            $"{session.HarshBrakingScoredCount}");
        Check("event raised", HasEvent(session, RouteSessionEventType.HarshBraking));
        Check("0x0C lock armed", session.CollisionLockRemainingSeconds > 4f,
            $"{session.CollisionLockRemainingSeconds:0.00}");

        // Second episode inside the shared lock: the sampler sees a new edge but the ledger does not.
        for (int i = 0; i < 45; i++) {
            session.Tick(Dt, 10f);
            session.TickRideComfort(Dt, -1f, 0f, 10f);
        }
        for (int i = 0; i < 60; i++) {
            session.Tick(Dt, 10f);
            session.TickRideComfort(Dt, -4f, 0f, 10f);
        }
        Check("sampler edge seen inside lock", session.HarshBrakingCount == 2,
            $"{session.HarshBrakingCount}");
        Check("lock blocks second 0x0C", session.HarshBrakingScoredCount == 1 &&
              session.Score.PenaltyPoints == 100, $"scored={session.HarshBrakingScoredCount} " +
              $"penalty={session.Score.PenaltyPoints}");

        // Expire the lock, release the latch, brake again: the next episode scores.
        session.Tick(5.2f, 0f);
        for (int i = 0; i < 45; i++) {
            session.Tick(Dt, 10f);
            session.TickRideComfort(Dt, -1f, 0f, 10f);
        }
        for (int i = 0; i < 90; i++) {
            session.Tick(Dt, 10f);
            session.TickRideComfort(Dt, -4f, 0f, 10f);
        }
        Check("expired lock allows another 0x0C", session.HarshBrakingScoredCount == 2 &&
              session.Score.PenaltyPoints == 200, $"scored={session.HarshBrakingScoredCount} " +
              $"penalty={session.Score.PenaltyPoints}");
    }

    static void PrisonRejection() {
        RouteSession session = SyntheticSession(MissionControllerKind.Prison);
        session.Start();
        for (int i = 0; i < 60; i++) {
            session.TickRideComfort(Dt, -4f, 0f, 10f);
        }
        Check("prison route filters 0x0C", session.Score.PenaltyPoints == 0 &&
              session.HarshBrakingScoredCount == 0,
            $"penalty={session.Score.PenaltyPoints} scored={session.HarshBrakingScoredCount}");
        Check("prison filter does not arm the lock", session.CollisionLockRemainingSeconds == 0f,
            $"{session.CollisionLockRemainingSeconds}");
    }

    static void SessionFinished() {
        RouteSession session = SyntheticSession(MissionControllerKind.BusLane);
        session.Start();
        session.Tick(1f, 10f);
        // Serve the two remaining stops; the last CompleteStop finishes the mission.
        session.ArriveAtStop(1);
        session.CompleteStop();
        session.ArriveAtStop(2);
        session.CompleteStop();
        Check("session finished", session.Phase == RouteSessionPhase.Finished, $"{session.Phase}");
        int penaltyBefore = session.Score.PenaltyPoints;
        bool scored = session.TickRideComfort(Dt, -6f, 0f, 10f);
        Check("no comfort scoring after finish", !scored && session.Score.PenaltyPoints == penaltyBefore,
            $"scored={scored} penalty={session.Score.PenaltyPoints}");
    }

    static void Reset() {
        var sampler = new RideComfortSampler();
        for (int i = 0; i < 60; i++) {
            sampler.Sample(Dt, -4f, 0f, 10f);
        }
        sampler.Reset();
        Check("reset restores satisfaction", sampler.Satisfaction == 100f, $"{sampler.Satisfaction}");
        Check("reset clears edges", sampler.HarshBrakingCount == 0, $"{sampler.HarshBrakingCount}");
        Check("reset clears peaks", sampler.PeakBrakingG == 0f && sampler.PeakLateralG == 0f &&
              sampler.PeakJerkMs3 == 0f, $"{sampler.PeakBrakingG}/{sampler.PeakLateralG}/{sampler.PeakJerkMs3}");
    }

    // ---------------------------------------------------------------- helpers

    static RouteSession SyntheticSession(MissionControllerKind kind) {
        var stops = new RouteStopDefinition[3];
        for (int i = 0; i < stops.Length; i++) {
            stops[i] = new RouteStopDefinition {
                Order = i,
                StopId = (uint)(100 + i),
                StopNum = (ushort)i,
                PlannedDriveSeconds = -1,
                PlannedDwellSeconds = -1,
                PlannedArrivalSeconds = -1,
                PlannedDepartureSeconds = -1,
            };
        }
        var route = new RouteDefinition {
            MissionId = "synthetic-comfort",
            ControllerType = kind == MissionControllerKind.Prison
                ? MissionControllerTypes.Prison
                : MissionControllerTypes.BusLane,
            ControllerKind = kind,
            TimetableAvailable = false,
            TimeLimit = 100,
            BonusTimeLimit = 10,
            Stops = stops,
            VehicleCapacitySitting = 20,
        };
        return new RouteSession(route, passengerCapacity: 20);
    }

    static bool HasEvent(RouteSession session, RouteSessionEventType type) {
        foreach (RouteSessionEvent item in session.Events) {
            if (item.Type == type) {
                return true;
            }
        }
        return false;
    }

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
            Console.Error.WriteLine($"  FAIL {label}{(detail == null ? string.Empty : $": {detail}")}");
        }
    }

    static void CheckNear(string label, float expected, float actual, float tolerance) {
        _checks++;
        if (MathF.Abs(expected - actual) > tolerance) {
            _failures++;
            Console.Error.WriteLine($"  FAIL {label}: expected {expected}, actual {actual}");
        }
    }
}
