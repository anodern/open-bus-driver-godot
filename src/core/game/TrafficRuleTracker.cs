using System;
using System.Collections.Generic;
using BusDriver.Core.traffic.graph;
using BusDriver.Core.traffic.simulation;

namespace BusDriver.Core.Game;

/// <summary>Outcome of one signalised-junction crossing, mapped to the original traffic-rule events.</summary>
public enum TrafficRuleOutcome {
    /// <summary>No crossing this frame (or a yellow/transition phase that the original does not score).</summary>
    None = 0,
    /// <summary>Crossed on the group's green phase → event <c>0x0F</c> (<c>+30</c>).</summary>
    Obeyed = 1,
    /// <summary>Crossed while the group was red → event <c>0x0E</c> (<c>−200</c>).</summary>
    Violated = 2,
}

/// <summary>
/// One signalised approach: the stop line where the original actor transitioned road objects, the
/// approach travel direction and the phase group the light plan assigns to that port.
/// </summary>
public readonly record struct TrafficRuleApproach(
    int JunctionId,
    int PlanIndex,
    int Group,
    Vec3 StopLinePosition,
    Vec3 Forward,
    int SignalPortId = -1,
    int RoadLaneId = -1);

/// <summary>Result of <see cref="TrafficRuleTracker.Observe"/>; <see cref="Outcome"/> is None when nothing fired.</summary>
public readonly record struct TrafficRuleResult(TrafficRuleOutcome Outcome, int JunctionId, int PlanIndex, int Group) {
    public static TrafficRuleResult None => new(TrafficRuleOutcome.None, -1, -1, -1);
}

/// <summary>
/// Engine-free detector for the original traffic-rule events <c>0x0E</c>/<c>0x0F</c>.
///
/// <para><b>Evidence</b>: <c>FUN_004df050</c> (recon/dec-4df050.json) fires only when the actor
/// transitions between two traffic-signal objects of the same intersection; it compares the state of
/// the signal group the actor is using with the expected phase:
/// <c>state == expected*2</c> (and <c>[[actor+0x28]+0x148] != -1</c>) → <c>0x0F +30</c>,
/// otherwise <c>state != expected*2+1</c> → <c>0x0E −200</c>; the yellow/transition slot
/// (<c>expected*2+1</c>) fires nothing.</para>
///
/// <para><b>Project mapping (inference)</b>: the original actor keeps a "current signal object";
/// this project's player vehicle has no lane-graph membership, so the equivalent trigger is derived
/// geometrically from the baked plan: each signalised port's approach lane contributes a stop line and
/// a travel direction (see <see cref="TrafficRuleApproachTable"/>). Crossing that line in the approach
/// direction consumes one crossing; the phase group's state at the crossing frame decides the event.
/// The mapping is documented as inference in docs/scoring-parity-report.md.</para>
/// </summary>
public sealed class TrafficRuleTracker {
    /// <summary>Distance before the stop line within which an approach counts as armed (m).</summary>
    public const float DefaultApproachRadius = 30f;

    /// <summary>Half-width around the approach centreline; wider than any lane so adjacent lanes still count (m).</summary>
    public const float DefaultLateralTolerance = 8f;

    /// <summary>Moving farther than this before the line re-arms the approach after a crossing (m).</summary>
    public const float DefaultRearmDistance = 10f;

    /// <summary>Minimum cosine between vehicle heading and approach direction for a crossing to count.</summary>
    public const float DefaultHeadingTolerance = 0.5f;

    /// <summary>Maximum |Δy| for a lane approach to matter (elevated roads must not score the road below).</summary>
    public const float DefaultVerticalTolerance = 3f;

    readonly TrafficRuleApproach[] _approaches;
    readonly float[] _lastDistance;
    readonly int[] _approachPort;
    readonly bool[] _portArmed;
    readonly float _approachRadius;
    readonly float _lateralTolerance;
    readonly float _rearmDistance;
    readonly float _headingTolerance;
    readonly float _verticalTolerance;

    public TrafficRuleTracker(
        IReadOnlyList<TrafficRuleApproach> approaches,
        float approachRadius = DefaultApproachRadius,
        float lateralTolerance = DefaultLateralTolerance,
        float rearmDistance = DefaultRearmDistance,
        float headingTolerance = DefaultHeadingTolerance,
        float verticalTolerance = DefaultVerticalTolerance) {
        _approaches = approaches is TrafficRuleApproach[] array ? array : [.. approaches];
        _lastDistance = new float[_approaches.Length];
        _approachPort = new int[_approaches.Length];
        var portKeys = new Dictionary<(int Plan, int Port), int>();
        var armed = new List<bool>();
        for (int i = 0; i < _approaches.Length; i++) {
            _lastDistance[i] = float.NaN;
            TrafficRuleApproach approach = _approaches[i];
            int port = approach.SignalPortId >= 0 ? approach.SignalPortId : approach.JunctionId;
            var key = (approach.PlanIndex, port);
            if (!portKeys.TryGetValue(key, out int portIndex)) {
                portIndex = portKeys.Count;
                portKeys[key] = portIndex;
                armed.Add(true);
            }
            _approachPort[i] = portIndex;
        }
        _portArmed = armed.ToArray();

        _approachRadius = MathF.Max(1f, approachRadius);
        _lateralTolerance = MathF.Max(1f, lateralTolerance);
        _rearmDistance = MathF.Max(1f, rearmDistance);
        _headingTolerance = Math.Clamp(headingTolerance, 0f, 1f);
        _verticalTolerance = MathF.Max(0f, verticalTolerance);
    }

    public int ApproachCount => _approaches.Length;

    public ReadOnlySpan<TrafficRuleApproach> Approaches => _approaches;

    /// <summary>
    /// Advances one observation. <paramref name="groupState"/> returns the current light state of the
    /// plan/group pair and is only called when a crossing is detected.
    /// </summary>
    public TrafficRuleResult Observe(Vec3 position, Vec3 heading, Func<int, int, TrafficLightState> groupState) {
        TrafficRuleResult result = TrafficRuleResult.None;
        Vec3 headingNormalized = GraphMath.NormalizeOr(heading, new Vec3(0f, 0f, 1f));
        for (int i = 0; i < _approaches.Length; i++) {
            TrafficRuleApproach approach = _approaches[i];
            int port = _approachPort[i];
            Vec3 relative = GraphMath.Sub(position, approach.StopLinePosition);
            float along = GraphMath.Dot(relative, approach.Forward);
            Vec3 horizontal = GraphMath.Sub(relative, GraphMath.Mul(approach.Forward, along));
            float lateralXZ = MathF.Sqrt(horizontal.x * horizontal.x + horizontal.z * horizontal.z);
            float vertical = MathF.Abs(relative.y);
            bool nearLane = lateralXZ <= _lateralTolerance && vertical <= _verticalTolerance;

            if (!_portArmed[port]) {
                if (along < -_rearmDistance && lateralXZ < _lateralTolerance * 2f &&
                    vertical <= _verticalTolerance) {
                    _portArmed[port] = true;
                }

                _lastDistance[i] = along;
                continue;
            }

            if (along > _approachRadius * 2f &&
                vertical <= _verticalTolerance && lateralXZ <= _lateralTolerance * 2f) {
                // Passed far beyond without being observed crossing (teleport / spawn past the line).
                // Skip elevated lanes and adjacent parallel roads: a bridge above this approach or the
                // neighbouring carriageway must not disarm the permit of a car still approaching.
                _portArmed[port] = false;
                _lastDistance[i] = along;
                continue;
            }

            bool crossing = float.IsFinite(_lastDistance[i]) &&
                            _lastDistance[i] >= -_approachRadius && _lastDistance[i] < 0f &&
                            along >= 0f && nearLane &&
                            GraphMath.Dot(headingNormalized, approach.Forward) >= _headingTolerance;
            _lastDistance[i] = along;
            if (!crossing) {
                continue;
            }

            _portArmed[port] = false;
            TrafficLightState state = groupState(approach.PlanIndex, approach.Group);
            TrafficRuleOutcome outcome = state switch {
                TrafficLightState.Green => TrafficRuleOutcome.Obeyed,
                TrafficLightState.Red => TrafficRuleOutcome.Violated,
                _ => TrafficRuleOutcome.None,
            };
            if (outcome != TrafficRuleOutcome.None && result.Outcome == TrafficRuleOutcome.None) {
                result = new TrafficRuleResult(outcome, approach.JunctionId, approach.PlanIndex, approach.Group);
            }
        }

        return result;
    }
}

/// <summary>Result of <see cref="TrafficLightApproachTracker.Observe"/>.</summary>
public readonly record struct TrafficLightApproachResult(
    bool Fired,
    TrafficLightState State,
    int JunctionId,
    int PlanIndex,
    int Group) {
    public static TrafficLightApproachResult None => new(false, TrafficLightState.Red, -1, -1, -1);
}

/// <summary>
/// Engine-free detector for the original traffic events <c>0x07</c> (−10) and <c>0x09</c> (+10).
///
/// <para><b>Evidence</b>: <c>FUN_00476d10</c> / <c>FUN_004770c0</c> (<c>traffic.cpp</c>) run one
/// per-approach comparison: the player's current signal object must be type 2, the distance to it is
/// quantised into an approach index, the same index/signal is not scored twice, and a per-approach
/// float at <c>+0xB0</c>/<c>+0xAC</c> decides the event — exactly <c>0.0</c> → 0x07, <c>&gt; 0</c> →
/// 0x09 (docs/scoring-parity-report.md §10.7). The float's physical meaning is still unknown.</para>
///
/// <para><b>Project mapping (inference)</b>: this tracker fires once when the player enters the
/// approach zone of a signalised port and passes the light state at that moment to the caller
/// (red → 0x07, green → 0x09, yellow ignored). The retail screenshot shows 0x07 at a red light
/// 0.9 s before the crossing 0x0E, which is consistent with this mapping; the trigger remains
/// project-defined until the per-approach float is identified.</para>
///
/// <para>Approaches are deduplicated by <see cref="TrafficRuleApproach.PlanIndex"/>,
/// <see cref="TrafficRuleApproach.JunctionId"/> and <see cref="TrafficRuleApproach.Group"/>, so the
/// several lanes of one signalised port score once, like the retail per-index dedupe.</para>
/// </summary>
public sealed class TrafficLightApproachTracker {
    /// <summary>Distance before the stop line that counts as "entering the approach" (m).</summary>
    public const float DefaultApproachRadius = 30f;
    /// <summary>Half-width around the approach centreline (m).</summary>
    public const float DefaultLateralTolerance = 8f;
    /// <summary>Minimum cosine between vehicle heading and approach direction.</summary>
    public const float DefaultHeadingTolerance = 0.5f;
    /// <summary>Maximum |Δy| for an approach to matter (m).</summary>
    public const float DefaultVerticalTolerance = 3f;

    readonly TrafficRuleApproach[] _approaches;
    readonly int[] _approachPort;
    readonly bool[] _portNotified;
    readonly float _approachRadius;
    readonly float _lateralTolerance;
    readonly float _headingTolerance;
    readonly float _verticalTolerance;

    public TrafficLightApproachTracker(
        IReadOnlyList<TrafficRuleApproach> approaches,
        float approachRadius = DefaultApproachRadius,
        float lateralTolerance = DefaultLateralTolerance,
        float headingTolerance = DefaultHeadingTolerance,
        float verticalTolerance = DefaultVerticalTolerance) {
        ArgumentNullException.ThrowIfNull(approaches);

        // Keep every lane of a signal port (an intersection can have six approach lanes; the outer bus
        // lane must still arm), but dedupe the exact same (plan, port, group, road lane) entry and share
        // one armed/notified state per (plan, signal port) so several lane centre lines cannot double-score.
        var unique = new List<TrafficRuleApproach>(approaches.Count);
        var seen = new HashSet<(int Plan, int Port, int Group, int Lane)>();
        var portKeys = new Dictionary<(int Plan, int Port), int>();
        var approachPorts = new List<int>();
        var portNotified = new List<bool>();
        foreach (TrafficRuleApproach approach in approaches) {
            int port = approach.SignalPortId >= 0 ? approach.SignalPortId : approach.JunctionId;
            if (!seen.Add((approach.PlanIndex, port, approach.Group, approach.RoadLaneId))) {
                continue;
            }
            var key = (approach.PlanIndex, port);
            if (!portKeys.TryGetValue(key, out int portIndex)) {
                portIndex = portKeys.Count;
                portKeys[key] = portIndex;
                portNotified.Add(false);
            }
            unique.Add(approach);
            approachPorts.Add(portIndex);
        }

        _approaches = [.. unique];
        _approachPort = [.. approachPorts];
        _portNotified = [.. portNotified];
        _approachRadius = MathF.Max(1f, approachRadius);
        _lateralTolerance = MathF.Max(1f, lateralTolerance);
        _headingTolerance = Math.Clamp(headingTolerance, 0f, 1f);
        _verticalTolerance = MathF.Max(0f, verticalTolerance);
    }

    /// <summary>Approach lane entries (all lanes of every signal port).</summary>
    public int ApproachGroupCount => _approaches.Length;

    /// <summary>
    /// Advances one observation. Returns the first approach group entered this frame (the caller
    /// scores red/green through <see cref="RouteSession.ReportTrafficLightApproach"/>).
    /// </summary>
    public TrafficLightApproachResult Observe(
        Vec3 position,
        Vec3 heading,
        Func<int, int, TrafficLightState> groupState) {
        ArgumentNullException.ThrowIfNull(groupState);
        Vec3 headingNormalized = GraphMath.NormalizeOr(heading, new Vec3(0f, 0f, 1f));

        for (int i = 0; i < _approaches.Length; i++) {
            TrafficRuleApproach approach = _approaches[i];
            int port = _approachPort[i];
            Vec3 relative = GraphMath.Sub(position, approach.StopLinePosition);
            float along = GraphMath.Dot(relative, approach.Forward);
            Vec3 horizontal = GraphMath.Sub(relative, GraphMath.Mul(approach.Forward, along));
            float lateralXZ = MathF.Sqrt(horizontal.x * horizontal.x + horizontal.z * horizontal.z);
            float vertical = MathF.Abs(relative.y);
            bool nearLane = lateralXZ <= _lateralTolerance && vertical <= _verticalTolerance;

            if (_portNotified[port]) {
                // Re-arm only after leaving the stop-line region. `along` alone never fires after a left
                // or right turn (the car drives sideways out of the approach), so also re-arm when the
                // horizontal distance from the stop line grows past the approach radius.
                if (along > _approachRadius || along < -_approachRadius * 2f
                    || (!nearLane && lateralXZ > _approachRadius)) {
                    _portNotified[port] = false;
                }
                continue;
            }

            if (along > 0f || along < -_approachRadius || !nearLane ||
                GraphMath.Dot(headingNormalized, approach.Forward) < _headingTolerance) {
                continue;
            }

            _portNotified[port] = true;
            TrafficLightState state = groupState(approach.PlanIndex, approach.Group);
            return new TrafficLightApproachResult(
                true, state, approach.JunctionId, approach.PlanIndex, approach.Group);
        }

        return TrafficLightApproachResult.None;
    }
}

/// <summary>
/// Builds the approach table for a baked lane graph: every signalised port of every
/// <see cref="TrafficSignalPlan"/> gets the stop line and direction of each road lane that feeds the
/// port's junction connector. Engine-free so it is exercised by the headless smoke tests.
/// </summary>
public static class TrafficRuleApproachTable {
    /// <summary>
    /// Returns one entry per (signalised port, approach lane). Plans without a matching junction or
    /// approach lane are skipped (the plan then never scores, which matches the original's
    /// "no transition, no event" behaviour).
    /// </summary>
    public static TrafficRuleApproach[] Build(TrafficLaneGraph graph) {
        ArgumentNullException.ThrowIfNull(graph);

        ReadOnlySpan<Lane> lanes = graph.Lanes;
        ReadOnlySpan<LaneSample> samples = graph.Samples;
        ReadOnlySpan<int> successors = graph.Successors;

        // Signal port -> every road lane that feeds a connector of that port. Keeping all lanes is what
        // lets a six-lane approach (including the outer bus lane) arm and be measured.
        var approachesByPort = new Dictionary<int, List<(Vec3 Position, Vec3 Forward, int LaneId)>>();
        for (int laneId = 0; laneId < lanes.Length; laneId++) {
            Lane lane = lanes[laneId];
            if (lane.JunctionId >= 0 || lane.SampleCount <= 0 || lane.SuccessorCount <= 0) {
                continue;
            }

            int lastSample = lane.FirstSample + lane.SampleCount - 1;
            LaneSample last = samples[lastSample];
            for (int s = 0; s < lane.SuccessorCount; s++) {
                int successor = successors[lane.SuccessorStart + s];
                if ((uint)successor >= (uint)lanes.Length) {
                    continue;
                }

                Lane successorLane = lanes[successor];
                int port = successorLane.SignalPortId >= 0 ? successorLane.SignalPortId : successorLane.JunctionId;
                if (port < 0) {
                    continue;
                }

                if (!approachesByPort.TryGetValue(port, out List<(Vec3, Vec3, int)>? list)) {
                    list = [];
                    approachesByPort.Add(port, list);
                }

                Vec3 forward = GraphMath.NormalizeOr(last.Forward, new Vec3(0f, 0f, 1f));
                list.Add((last.Position, forward, laneId));
            }
        }

        var result = new List<TrafficRuleApproach>();
        var seen = new HashSet<(int Plan, int Port, int Group, int Lane)>();
        ReadOnlySpan<TrafficSignalPlan> plans = graph.SignalPlans;
        for (int planIndex = 0; planIndex < plans.Length; planIndex++) {
            TrafficSignalPlan plan = plans[planIndex];
            for (int portIndex = 0; portIndex < plan.SignalPortIds.Length; portIndex++) {
                int port = plan.SignalPortIds[portIndex];
                int group = plan.JunctionGroups[portIndex];
                if (!approachesByPort.TryGetValue(port, out List<(Vec3 Position, Vec3 Forward, int LaneId)>? approaches)) {
                    continue;
                }

                foreach ((Vec3 position, Vec3 forward, int laneId) in approaches) {
                    if (!seen.Add((planIndex, port, group, laneId))) {
                        continue;
                    }
                    result.Add(new TrafficRuleApproach(port, planIndex, group, position, forward, port, laneId));
                }
            }
        }

        return [.. result];
    }
}
