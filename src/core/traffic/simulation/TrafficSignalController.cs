using System;
using BusDriver.Core.traffic.graph;

namespace BusDriver.Core.traffic.simulation;

/// <summary>Colour shown by one traffic-light head.</summary>
public enum TrafficLightState : byte {
    Red = 0,
    Yellow = 1,
    Green = 2,
}

/// <summary>
/// Engine-free traffic-light cycle driver: turns the baked prefab signal plans
/// (<see cref="TrafficSignalPlan"/>, parsed from the PDD light records + per-approach <c>lightTime</c>)
/// into the per-junction <see cref="JunctionSignal"/> states the simulation already understands.
///
/// <para><b>Original behaviour recovered so far</b> (details and evidence in
/// <c>docs/ai-traffic-p4-signals.md</c>): the baked map does not store cycle durations; the original
/// <c>traffic_light_timer</c> class drives them. The class descriptor of <c>tr_light_item</c> in
/// <c>busdriver.exe</c> (.data 0x6FD2AC) holds the default phase constants <c>20,2,20 / 20,2,20 /
/// 15,2,18</c> — read here as green ≈ 20 s, yellow = 2 s, next green 20/18 s (a 15 s green for one
/// style) — with a second triple <c>7.5,0,0 / 12,0,0 / 12,0,0</c> whose semantics is still unresolved
/// (most likely a per-style offset, not used yet). An all-red clearance of 1 s is a project default
/// because the exact all-red constant was not recovered.</para>
///
/// <para><b>Cycle</b>: phase groups rotate in ascending id — group 0 green → yellow → all-red →
/// group 1 green → … → wrap. A plan with a single group is always green (nothing conflicts). Yellow is
/// modelled as "stop" for cars that have not entered yet; vehicles already inside the junction keep
/// their holders until they clear (the arbiter handles that).</para>
///
/// <para><b>Cost</b>: one <see cref="Update"/> per tick writes at most one <see cref="JunctionSignal"/>
/// per signalised junction; no allocation after construction. Rendering queries
/// <see cref="GetLightState"/> per visible head.</para>
/// </summary>
public sealed class TrafficSignalController {
    /// <summary>Recovered default green time per phase group (seconds).</summary>
    public const float DefaultGreenSeconds = 20f;
    /// <summary>Recovered default yellow time per phase group (seconds).</summary>
    public const float DefaultYellowSeconds = 2f;
    /// <summary>Project default all-red clearance between groups (seconds).</summary>
    public const float DefaultAllRedSeconds = 1f;

    readonly TrafficSignalPlan[] _plans = [];
    readonly float _greenSeconds = DefaultGreenSeconds;
    readonly float _yellowSeconds = DefaultYellowSeconds;
    readonly float _allRedSeconds = DefaultAllRedSeconds;
    readonly JunctionSignal[] _signals = [];
    readonly int[] _junctionCounts = [];

    /// <summary>Empty controller (no plans): <see cref="Signals"/> is empty and the sim stays unsignalised.</summary>
    public TrafficSignalController() {
    }

    public TrafficSignalController(ReadOnlySpan<TrafficSignalPlan> plans, float greenSeconds,
        float yellowSeconds, float allRedSeconds) {
        _greenSeconds = MathF.Max(0.5f, greenSeconds);
        _yellowSeconds = MathF.Max(0f, yellowSeconds);
        _allRedSeconds = MathF.Max(0f, allRedSeconds);
        _plans = plans.ToArray();
        _junctionCounts = new int[_plans.Length];
        int total = 0;
        for (int i = 0; i < _plans.Length; i++) {
            _junctionCounts[i] = _plans[i].JunctionIds.Length;
            total += _junctionCounts[i];
        }

        _signals = new JunctionSignal[total];
    }

    /// <summary>Number of prefab intersections with a signal plan.</summary>
    public int PlanCount => _plans.Length;

    /// <summary>Signalised junctions (one per prefab port) driven by this controller.</summary>
    public int SignalCount => _signals.Length;

    /// <summary>Current per-junction signal states (valid after <see cref="Update"/>).</summary>
    public ReadOnlySpan<JunctionSignal> Signals => _signals;

    /// <summary>Backing array for <see cref="TrafficTickInput.Signals"/> (valid after <see cref="Update"/>).</summary>
    public JunctionSignal[] SignalsArray => _signals;

    /// <summary>Green time per group (seconds).</summary>
    public float GreenSeconds => _greenSeconds;
    /// <summary>Yellow time per group (seconds).</summary>
    public float YellowSeconds => _yellowSeconds;
    /// <summary>All-red clearance per group (seconds).</summary>
    public float AllRedSeconds => _allRedSeconds;

    /// <summary>Cycle length for a plan with <paramref name="groupCount"/> groups (seconds).</summary>
    public float CycleSeconds(int groupCount) =>
        MathF.Max(0.001f, groupCount * (_greenSeconds + _yellowSeconds + _allRedSeconds));

    public bool TryGetPlan(int index, out TrafficSignalPlan plan) {
        if ((uint)index >= (uint)_plans.Length) {
            plan = null!;
            return false;
        }

        plan = _plans[index];
        return true;
    }

    /// <summary>Recomputes <see cref="Signals"/> for simulation time <paramref name="timeSeconds"/>.</summary>
    public void Update(float timeSeconds) {
        int cursor = 0;
        for (int p = 0; p < _plans.Length; p++) {
            TrafficSignalPlan plan = _plans[p];
            int groupCount = Math.Max(1, plan.GroupCount);
            int junctionCount = _junctionCounts[p];
            if (groupCount <= 1 || junctionCount == 0) {
                // A single approach group cannot conflict: keep the junction open (no pointless stops).
                for (int i = 0; i < junctionCount; i++) {
                    _signals[cursor + i] = new JunctionSignal {
                        JunctionId = plan.JunctionIds[i],
                        State = JunctionSignalState.Allow,
                    };
                }

                cursor += junctionCount;
                continue;
            }

            float slot = _greenSeconds + _yellowSeconds + _allRedSeconds;
            float cycle = slot * groupCount;
            float t = timeSeconds % cycle;
            if (t < 0f) {
                t += cycle;
            }

            int activeGroup = Math.Clamp((int)(t / slot), 0, groupCount - 1);
            float inSlot = t - activeGroup * slot;
            bool green = inSlot < _greenSeconds;
            for (int i = 0; i < junctionCount; i++) {
                bool open = green && plan.JunctionGroups[i] == activeGroup;
                _signals[cursor + i] = new JunctionSignal {
                    JunctionId = plan.JunctionIds[i],
                    State = open ? JunctionSignalState.Allow : JunctionSignalState.Stop,
                };
            }

            cursor += junctionCount;
        }
    }

    /// <summary>
    /// State one phase group shows at simulation time <paramref name="timeSeconds"/>, without needing a
    /// light head index. Plans with a single group are always green; groups outside
    /// <c>[0, GroupCount)</c> are red.
    /// </summary>
    public TrafficLightState GetGroupState(int planIndex, int group, float timeSeconds) {
        if ((uint)planIndex >= (uint)_plans.Length) {
            return TrafficLightState.Red;
        }

        TrafficSignalPlan plan = _plans[planIndex];
        int groupCount = Math.Max(1, plan.GroupCount);
        if (group < 0 || group >= groupCount) {
            return TrafficLightState.Red;
        }

        if (groupCount <= 1) {
            return TrafficLightState.Green;
        }

        float slot = _greenSeconds + _yellowSeconds + _allRedSeconds;
        float cycle = slot * groupCount;
        float t = timeSeconds % cycle;
        if (t < 0f) {
            t += cycle;
        }

        int activeGroup = Math.Clamp((int)(t / slot), 0, groupCount - 1);
        float inSlot = t - activeGroup * slot;
        if (group != activeGroup) {
            return TrafficLightState.Red;
        }

        if (inSlot < _greenSeconds) {
            return TrafficLightState.Green;
        }

        return inSlot < _greenSeconds + _yellowSeconds ? TrafficLightState.Yellow : TrafficLightState.Red;
    }

    /// <summary>State a light head shows at simulation time <paramref name="timeSeconds"/>.</summary>
    public TrafficLightState GetLightState(int planIndex, int lightIndex, float timeSeconds) {
        if ((uint)planIndex >= (uint)_plans.Length) {
            return TrafficLightState.Red;
        }

        TrafficSignalPlan plan = _plans[planIndex];
        if ((uint)lightIndex >= (uint)plan.Lights.Length) {
            return TrafficLightState.Red;
        }

        // Single source of truth: the head follows the state of its configured phase group.
        return GetGroupState(planIndex, plan.Lights[lightIndex].Group, timeSeconds);
    }
}
