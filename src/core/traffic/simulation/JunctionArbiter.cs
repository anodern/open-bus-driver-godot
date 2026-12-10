using System;

namespace BusDriver.Core.traffic.simulation;

/// <summary>
/// Per-junction arbiter. By default it grants several <b>conflict-free</b> movements at the same time
/// (up to <see cref="TrafficSimSettings.JunctionMaxHolders"/>) and only serialises movements whose paths
/// physically cross or merge — see <see cref="JunctionConflicts"/> for the conflict table.
///
/// <para><b>Why not a whole-junction mutex</b>: the first milestone used one holder per junction. The
/// baked map carries no signal-phase data (<c>lightTime</c> semantics were never established, so
/// <see cref="TrafficTickInput.Signals"/> is empty), which made every junction behave like an all-way
/// stop: traffic queued and stopped even when paths never crossed. When a signal <i>is</i> supplied
/// (<see cref="JunctionSignalState.Stop"/>) the junction is still fully red for that tick.</para>
///
/// <para><b>Determinism</b>: requests are ordered by request tick then vehicle id; grants walk that order
/// and test against the holders already in the junction (including grants made earlier in the same tick).
/// The sequential and the parallel executor therefore produce the same permit order.</para>
///
/// <para><b>Deadlock guard</b>: a grant still requires the exit lane to offer room for the whole vehicle
/// plus <see cref="TrafficSimSettings.JunctionExitMargin"/>. A junction whose lanes hold a vehicle that
/// is not an arbiter holder (e.g. one committed by a spawn inside the junction) is treated as blocked for
/// the tick, which keeps the safety argument simple.</para>
///
/// <para><b>A/B switch</b>: <see cref="TrafficSimSettings.WholeJunctionMutex"/> = <c>true</c> restores the
/// old single-holder behaviour for regression comparisons.</para>
/// </summary>
public sealed class JunctionArbiter {
    private readonly LaneTable _lanes;
    private readonly TrafficSimSettings _settings;
    private readonly JunctionConflicts _conflicts;
    private readonly int _maxHolders;

    // Per junction holder slots: holder ids + the local movement (junction lane index) they entered by.
    private readonly int[] _holderCount;
    private readonly TrafficId[] _holderIds;
    private readonly int[] _holderMovements;
    /// <summary>Signal port each holder entered by (two different ports of one junction always conflict).</summary>
    private readonly int[] _holderPorts;
    /// <summary>
    /// Per holder: true once the holder's body actually entered the junction. A freshly granted holder
    /// that is still approaching the entry lane is retained across ticks (see <see cref="ReleaseCleared"/>);
    /// treating "not touching yet" as "cleared" released the permit on the next tick and made the car
    /// brake/re-grant every 2 ticks.
    /// </summary>
    private readonly bool[] _holderEntered;
    /// <summary>Exit road lane that the holder's still-unreached body will occupy (the cross-tick reservation key).</summary>
    private readonly int[] _holderExitLanes;
    private readonly bool[] _unknownOccupant;
    /// <summary>Signal state per dense signal port (traffic lights key on ports, not physical junctions).</summary>
    private readonly bool[] _portSignalStop;
    private readonly bool[] _portSignalKnown;
    private readonly int[] _requestCount;
    private readonly int[] _requestStart;
    private int[] _requestSlots;
    /// <summary>
    /// Exit-lane metres reserved by live holders whose body has not reached that exit lane yet. The ledger
    /// is rebuilt from the current holders at the start of every <see cref="Arbitrate"/> pass (so a
    /// released/removed holder frees its space immediately) and shared by all competing requests, not just
    /// the grants of one pass. Once the holder's body is on the exit lane the occupancy snapshot represents
    /// it and the reservation is dropped, so every metre is counted exactly once.
    /// </summary>
    private readonly float[] _exitReservedMeters;
    private readonly int[] _exitReservedStamp;
    private int _exitStamp;
    private int[] _obstacleOccupantScratch = Array.Empty<int>();

    public int JunctionCount => _lanes.JunctionCount;

    /// <summary>Conflict table used for the multi-holder grants (read-only diagnostics use).</summary>
    public JunctionConflicts Conflicts => _conflicts;

    public int GrantCount { get; private set; }

    public int DenialCount { get; private set; }

    /// <summary>Junctions that currently hold at least one vehicle.</summary>
    public int HeldCount { get; private set; }

    /// <summary>Total holders across all junctions (>= <see cref="HeldCount"/>).</summary>
    public int HolderTotal { get; private set; }

    /// <summary>Largest number of concurrent holders observed in a single junction during the last tick.</summary>
    public int MaxConcurrentHolders { get; private set; }

    /// <summary>Grants that joined a junction already holding another vehicle in the same tick.</summary>
    public int ConcurrentGrants { get; private set; }

    /// <summary>Denials caused by a movement conflict with an existing holder or a same-tick grant.</summary>
    public int ConflictDenials { get; private set; }

    /// <summary>Denials because the junction already had the maximum number of holders.</summary>
    public int BusyDenials { get; private set; }

    /// <summary>Denials because the exit lane did not offer room for the whole vehicle + margin.</summary>
    public int ExitDenials { get; private set; }

    /// <summary>Denials because a junction lane held a body that is not an arbiter holder (conservative).</summary>
    public int UnknownOccupantDenials { get; private set; }

    /// <summary>Denials of requests whose junction is signalised and currently GREEN (allow).</summary>
    public int GreenConflictDenials { get; private set; }
    /// <summary>Green-junction denials because the junction already had the maximum holders.</summary>
    public int GreenBusyDenials { get; private set; }
    /// <summary>Green-junction denials because the exit lane lacked room.</summary>
    public int GreenExitDenials { get; private set; }
    /// <summary>Green-junction denials because a non-holder body occupied the junction.</summary>
    public int GreenUnknownOccupantDenials { get; private set; }
    /// <summary>Conflict denials where every conflicting holder used the same movement (pure following).</summary>
    public int SameMovementConflictDenials { get; private set; }
    /// <summary>Conflict denials caused by at least one holder with a different (crossing/merging) movement.</summary>
    public int CrossMovementConflictDenials { get; private set; }

    public int MaxHoldersPerJunction => _maxHolders;

    public JunctionArbiter(LaneTable lanes, TrafficSimSettings settings) {
        _lanes = lanes;
        _settings = settings;
        int count = Math.Max(1, lanes.JunctionCount);
        _maxHolders = settings.WholeJunctionMutex
            ? 1
            : Math.Max(1, Math.Min(conflictHolderCap, settings.JunctionMaxHolders));
        _conflicts = JunctionConflicts.Build(lanes, settings.JunctionConflictClearance,
            settings.JunctionConflictUsesLaneWidths);
        _holderCount = new int[count];
        _holderIds = new TrafficId[count * _maxHolders];
        _holderMovements = new int[count * _maxHolders];
        _holderPorts = new int[count * _maxHolders];
        _holderEntered = new bool[count * _maxHolders];
        _holderExitLanes = new int[count * _maxHolders];
        _unknownOccupant = new bool[count];
        int portCount = Math.Max(1, lanes.SignalPortCount);
        _portSignalStop = new bool[portCount];
        _portSignalKnown = new bool[portCount];
        _requestCount = new int[count];
        _requestStart = new int[count + 1];
        _requestSlots = new int[Math.Max(256, Math.Min(lanes.LaneCount, 4096))];
        _exitReservedMeters = new float[Math.Max(1, lanes.LaneCount)];
        _exitReservedStamp = new int[Math.Max(1, lanes.LaneCount)];
        for (int i = 0; i < _holderIds.Length; i++) {
            _holderIds[i] = TrafficId.None;
            _holderPorts[i] = -1;
            _holderExitLanes[i] = -1;
        }
    }

    private const int conflictHolderCap = 32;

    public void Reset() {
        Array.Fill(_holderIds, TrafficId.None);
        Array.Clear(_holderMovements);
        Array.Fill(_holderPorts, -1);
        Array.Clear(_holderEntered);
        Array.Fill(_holderExitLanes, -1);
        Array.Clear(_holderCount);
        Array.Clear(_portSignalStop);
        Array.Clear(_portSignalKnown);
        Array.Clear(_unknownOccupant);
        Array.Clear(_exitReservedMeters);
        Array.Clear(_exitReservedStamp);
        _exitStamp = 0;
        GrantCount = 0;
        DenialCount = 0;
        HeldCount = 0;
        HolderTotal = 0;
        MaxConcurrentHolders = 0;
        ConcurrentGrants = 0;
        ConflictDenials = 0;
        BusyDenials = 0;
        ExitDenials = 0;
        UnknownOccupantDenials = 0;
        GreenConflictDenials = 0;
        GreenBusyDenials = 0;
        GreenExitDenials = 0;
        GreenUnknownOccupantDenials = 0;
        SameMovementConflictDenials = 0;
        CrossMovementConflictDenials = 0;
    }

    public bool IsOccupied(int junction) =>
        junction >= 0 && junction < JunctionCount && _holderCount[junction] > 0;

    /// <summary>First holder of the junction (backwards-compatible accessor).</summary>
    public TrafficId Holder(int junction) {
        if (junction < 0 || junction >= JunctionCount || _holderCount[junction] == 0) {
            return TrafficId.None;
        }
        return _holderIds[junction * _maxHolders];
    }

    public int HolderCount(int junction) =>
        junction >= 0 && junction < JunctionCount ? _holderCount[junction] : 0;

    public TrafficId HolderAt(int junction, int index) {
        if (junction < 0 || junction >= JunctionCount || index < 0 || index >= _holderCount[junction]) {
            return TrafficId.None;
        }
        return _holderIds[junction * _maxHolders + index];
    }

    public bool IsHolder(int junction, in TrafficId id) {
        if (junction < 0 || junction >= JunctionCount) {
            return false;
        }
        int baseIndex = junction * _maxHolders;
        int count = _holderCount[junction];
        for (int i = 0; i < count; i++) {
            if (_holderIds[baseIndex + i].Equals(id)) {
                return true;
            }
        }
        return false;
    }

    /// <summary>Reads the red/green state for every junction touched by <paramref name="input"/>.</summary>
    public void BeginTick(in TrafficTickInput input) {
        Array.Clear(_portSignalStop);
        Array.Clear(_portSignalKnown);
        GrantCount = 0;
        DenialCount = 0;
        MaxConcurrentHolders = 0;
        ConcurrentGrants = 0;
        ConflictDenials = 0;
        BusyDenials = 0;
        ExitDenials = 0;
        UnknownOccupantDenials = 0;
        GreenConflictDenials = 0;
        GreenBusyDenials = 0;
        GreenExitDenials = 0;
        GreenUnknownOccupantDenials = 0;
        SameMovementConflictDenials = 0;
        CrossMovementConflictDenials = 0;
        if (input.Signals is null || input.SignalCount <= 0) {
            return;
        }
        int count = Math.Min(input.SignalCount, input.Signals.Length);
        for (int i = 0; i < count; i++) {
            ref readonly JunctionSignal signal = ref input.Signals[i];
            int port = _lanes.FindSignalPort(signal.JunctionId);
            if (port < 0) {
                continue;
            }
            _portSignalStop[port] = signal.State == JunctionSignalState.Stop;
            _portSignalKnown[port] = true;
        }
    }

    private int FindJunction(int sourceJunctionId) {
        if (_lanes.JunctionCount == 0) {
            return -1;
        }
        int index = Array.BinarySearch(_lanes.JunctionSourceId, 0, _lanes.JunctionCount, sourceJunctionId);
        return index >= 0 ? index : -1;
    }

    /// <summary>True when the lane departs a signal port that received a signal entry this tick.</summary>
    public bool HasSignalLane(int lane) {
        if ((uint)lane >= (uint)_lanes.LaneCount) {
            return false;
        }
        int port = _lanes.LaneSignalPort[lane];
        return port >= 0 && _portSignalKnown[port];
    }

    /// <summary>True when the lane's signal port is red (stop).</summary>
    public bool IsStoppedBySignalLane(int lane) {
        if ((uint)lane >= (uint)_lanes.LaneCount) {
            return false;
        }
        int port = _lanes.LaneSignalPort[lane];
        return port >= 0 && _portSignalKnown[port] && _portSignalStop[port];
    }

    /// <summary>True when any signal port of the physical junction received state this tick.</summary>
    public bool HasSignal(int junction) {
        if (junction < 0 || junction >= JunctionCount) {
            return false;
        }
        for (int port = 0; port < _lanes.SignalPortCount; port++) {
            if (_lanes.SignalPortJunction[port] == junction && _portSignalKnown[port]) {
                return true;
            }
        }
        return false;
    }

    /// <summary>True when any signal port of the physical junction is red (conservative diagnostic).</summary>
    public bool IsStoppedBySignal(int junction) {
        if (junction < 0 || junction >= JunctionCount) {
            return false;
        }
        for (int port = 0; port < _lanes.SignalPortCount; port++) {
            if (_lanes.SignalPortJunction[port] == junction && _portSignalKnown[port] && _portSignalStop[port]) {
                return true;
            }
        }
        return false;
    }

    private bool IsRequestStopped(in VehicleStore store, int slot) {
        int intent = store.IntentSuccessor[slot];
        return IsStoppedBySignalLane(intent);
    }

    /// <summary>
    /// Drops permits whose holder has been removed, latched as an incident, or cleared the junction.
    /// Each holder is released independently, so one movement leaving never releases another.
    /// Must run before <see cref="Arbitrate"/> so vacated capacity can be granted in the same tick.
    ///
    /// <para><b>Approach retention</b>: a permit is granted up to
    /// <see cref="TrafficSimSettings.JunctionRequestDistance"/> metres before the entry, so a holder is
    /// normally granted while still on the approach lane. Releasing on "does not touch the junction yet"
    /// dropped the permit on the very next tick (the car re-requested/got re-granted every 2 ticks,
    /// braking between grants and breaking FIFO). A holder that has not entered is therefore retained
    /// while its intent still points into this junction, it is within the request window and its port is
    /// not red. Once it entered (<see cref="_holderEntered"/>) the old clear-on-leave rule applies.</para>
    /// </summary>
    public void ReleaseCleared(VehicleStore store, LaneOccupancy occupancy) {
        _ = occupancy;
        for (int j = 0; j < JunctionCount; j++) {
            int baseIndex = j * _maxHolders;
            int count = _holderCount[j];
            int write = 0;
            for (int i = 0; i < count; i++) {
                TrafficId id = _holderIds[baseIndex + i];
                if (!id.IsValid) {
                    _holderPorts[baseIndex + i] = -1;
                    _holderEntered[baseIndex + i] = false;
                    _holderExitLanes[baseIndex + i] = -1;
                    continue;
                }
                bool exists = store.TryFind(id, out int slot) && store.State[slot] == TrafficEntityState.Active;
                bool keep = false;
                bool entered = _holderEntered[baseIndex + i];
                if (exists) {
                    if (TouchesJunction(store, slot, j)) {
                        entered = true;
                        keep = true;
                    } else if (entered) {
                        // Already inside and now fully cleared: release.
                        keep = false;
                        entered = false;
                    } else {
                        keep = ShouldRetainApproachingHolder(store, slot, j);
                    }
                }
                if (keep) {
                    _holderIds[baseIndex + write] = id;
                    _holderMovements[baseIndex + write] = _holderMovements[baseIndex + i];
                    // Compaction must move every per-holder column together. Leaving the port behind gave
                    // the compacted holder its predecessor's port, so a same-port follower looked like a
                    // cross-port movement and was denied as a conflict.
                    _holderPorts[baseIndex + write] = _holderPorts[baseIndex + i];
                    _holderEntered[baseIndex + write] = entered;
                    _holderExitLanes[baseIndex + write] = _holderExitLanes[baseIndex + i];
                    write++;
                } else {
                    _holderEntered[baseIndex + i] = false;
                    _holderExitLanes[baseIndex + i] = -1;
                    if (exists && store.JunctionHeld[slot] == j) {
                        store.JunctionHeld[slot] = -1;
                        store.JunctionRequestTick[slot] = -1;
                    }
                }
            }
            for (int i = write; i < count; i++) {
                _holderIds[baseIndex + i] = TrafficId.None;
                _holderPorts[baseIndex + i] = -1;
                _holderEntered[baseIndex + i] = false;
                _holderExitLanes[baseIndex + i] = -1;
            }
            _holderCount[j] = write;
        }
        RecountHolders();
    }

    /// <summary>
    /// A granted holder that has not reached the junction keeps its permit while it is still committed to
    /// this junction (intent successor points at it), inside the request window and not held at a red
    /// stop line. Anything else (intent changed, drove away, red light) releases as before.
    /// </summary>
    private bool ShouldRetainApproachingHolder(VehicleStore store, int slot, int junction) {
        int lane = store.FrontLane[slot];
        if (lane < 0 || lane >= _lanes.LaneCount || _lanes.LaneJunction[lane] >= 0) {
            return false;
        }
        int intent = store.IntentSuccessor[slot];
        if (intent < 0 || intent >= _lanes.LaneCount || _lanes.LaneJunction[intent] != junction) {
            return false;
        }
        if (IsStoppedBySignalLane(intent)) {
            return false;
        }
        float remaining = _lanes.LaneLength[lane] - store.FrontS[slot];
        return remaining <= _settings.JunctionRequestDistance + 2f;
    }

    private int[] _occupancyScratch = Array.Empty<int>();

    private int[] _occupantScratch() {
        if (_occupancyScratch.Length != Math.Max(1, _lanes.JunctionCount)) {
            _occupancyScratch = new int[Math.Max(1, _lanes.JunctionCount)];
        }
        return _occupancyScratch;
    }

    private void RecountHolders() {
        int total = 0;
        int held = 0;
        int maxConcurrent = 0;
        for (int j = 0; j < JunctionCount; j++) {
            int count = _holderCount[j];
            total += count;
            if (count > 0) {
                held++;
            }
            if (count > maxConcurrent) {
                maxConcurrent = count;
            }
        }
        HolderTotal = total;
        HeldCount = held;
        // Also fold retained (approach) holders into the observed maximum: a permit kept while the car is
        // still before the stop line is a live concurrent holder even on a tick that granted nothing new.
        if (maxConcurrent > MaxConcurrentHolders) {
            MaxConcurrentHolders = maxConcurrent;
        }
    }

    /// <summary>True when the vehicle body currently covers at least one lane that belongs to the junction.</summary>
    public bool TouchesJunction(VehicleStore store, int slot, int junction) {
        int lane = store.FrontLane[slot];
        float front = store.FrontS[slot];
        float remaining = store.Length[slot];
        int hint = store.PrevLaneHint[slot];
        for (int depth = 0; depth < 4; depth++) {
            if (lane < 0 || lane >= _lanes.LaneCount) {
                return false;
            }
            if (_lanes.LaneJunction[lane] == junction) {
                return true;
            }
            float tail = front - remaining;
            if (tail >= 0f) {
                return false;
            }
            remaining = -tail;
            int previous = _lanes.ChoosePredecessor(lane, hint);
            if (previous < 0) {
                return false;
            }
            hint = lane;
            lane = previous;
            front = _lanes.LaneLength[lane];
            if (front <= 0f) {
                return false;
            }
        }
        return false;
    }

    /// <summary>
    /// Registers entry requests for this tick and grants every request that does not conflict with the
    /// junction's existing holders (deterministic order). The world must have filled
    /// <see cref="VehicleStore.CandidateJunction"/> and <see cref="VehicleStore.JunctionRequestTick"/>
    /// before calling.
    /// </summary>
    public void Arbitrate(VehicleStore store, LaneOccupancy occupancy) {
        if (JunctionCount == 0) {
            return;
        }
        occupancy.ComputeJunctionOccupancy(_occupantScratch());
        if (_obstacleOccupantScratch.Length != Math.Max(1, JunctionCount)) {
            _obstacleOccupantScratch = new int[Math.Max(1, JunctionCount)];
        }
        occupancy.ComputeJunctionObstacleOccupancy(_obstacleOccupantScratch);

        // Occupants that are not arbiter holders (e.g. a body committed by a spawn inside the junction)
        // cannot be reasoned about with the movement table, so the junction is blocked for this tick.
        // Projected obstacles (player / wreck) inside the junction are equally invisible to the movement
        // table: a car would otherwise be granted while the player sits in the middle of the crossing.
        Array.Clear(_unknownOccupant);
        for (int j = 0; j < JunctionCount; j++) {
            if (_obstacleOccupantScratch[j] > 0) {
                _unknownOccupant[j] = true;
            }
        }
        for (int slot = 0; slot < store.Count; slot++) {
            if (store.State[slot] != TrafficEntityState.Active || store.JunctionHeld[slot] >= 0) {
                continue;
            }
            int lane = store.FrontLane[slot];
            if (lane < 0 || lane >= _lanes.LaneCount) {
                continue;
            }
            int junction = _lanes.LaneJunction[lane];
            if (junction >= 0 && junction < JunctionCount) {
                _unknownOccupant[junction] = true;
            }
        }

        // Counting pass over candidate requests.
        Array.Clear(_requestCount, 0, JunctionCount);
        int total = 0;
        for (int slot = 0; slot < store.Count; slot++) {
            int junction = store.CandidateJunction[slot];
            if (junction < 0 || junction >= JunctionCount) {
                continue;
            }
            if (store.State[slot] != TrafficEntityState.Active || store.JunctionHeld[slot] >= 0) {
                continue;
            }
            if (IsRequestStopped(store, slot)) {
                continue;
            }
            _requestCount[junction]++;
            total++;
        }
        if (total > _requestSlots.Length) {
            Array.Resize(ref _requestSlots, Math.Max(total, _requestSlots.Length * 2));
        }
        int cursor = 0;
        for (int j = 0; j < JunctionCount; j++) {
            _requestStart[j] = cursor;
            cursor += _requestCount[j];
        }
        _requestStart[JunctionCount] = cursor;
        Array.Clear(_requestCount, 0, JunctionCount);
        for (int slot = 0; slot < store.Count; slot++) {
            int junction = store.CandidateJunction[slot];
            if (junction < 0 || junction >= JunctionCount) {
                continue;
            }
            if (store.State[slot] != TrafficEntityState.Active || store.JunctionHeld[slot] >= 0) {
                continue;
            }
            if (IsRequestStopped(store, slot)) {
                continue;
            }
            _requestSlots[_requestStart[junction] + _requestCount[junction]] = slot;
            _requestCount[junction]++;
        }

        // Capacity already committed to live holders (across ticks) must be visible before any new request
        // is judged; grants made below add to the same ledger.
        BeginReservationLedger(store, occupancy);

        for (int j = 0; j < JunctionCount; j++) {
            int start = _requestStart[j];
            int count = _requestCount[j];
            if (count == 0) {
                continue;
            }
            int holders = _holderCount[j];
            int baseIndex = j * _maxHolders;
            if (holders >= _maxHolders) {
                DenialCount += count;
                BusyDenials += count;
                for (int k = 0; k < count; k++) {
                    int slot = _requestSlots[start + k];
                    if (HasSignalLane(store.IntentSuccessor[slot])) {
                        GreenBusyDenials++;
                    }
                }
                continue;
            }
            if (_unknownOccupant[j]) {
                DenialCount += count;
                UnknownOccupantDenials += count;
                for (int k = 0; k < count; k++) {
                    int slot = _requestSlots[start + k];
                    if (HasSignalLane(store.IntentSuccessor[slot])) {
                        GreenUnknownOccupantDenials++;
                    }
                }
                continue;
            }
            SortRequests(store, start, count);
            for (int k = 0; k < count; k++) {
                if (holders >= _maxHolders) {
                    int remaining = count - k;
                    DenialCount += remaining;
                    BusyDenials += remaining;
                    continue;
                }
                int slot = _requestSlots[start + k];
                int intent = store.IntentSuccessor[slot];
                bool green = HasSignalLane(intent);
                if (!HasExitRoom(store, occupancy, slot, j, out int exitLane)) {
                    DenialCount++;
                    ExitDenials++;
                    if (green) {
                        GreenExitDenials++;
                    }
                    continue;
                }
                int movement = -1;
                int port = -1;
                if (!_settings.WholeJunctionMutex) {
                    if ((uint)intent < (uint)_lanes.LaneCount && _lanes.LaneJunction[intent] == j) {
                        movement = _conflicts.LaneLocal[intent];
                        port = _lanes.LaneSignalPort[intent];
                    }
                    if (movement < 0) {
                        // No movement table entry: conservatively treat the request as conflicting with
                        // everything (the junction is serialised for this request).
                        ConflictDenials++;
                        DenialCount++;
                        if (green) {
                            GreenConflictDenials++;
                        }
                        continue;
                    }
                    if (ConflictsWithHolders(baseIndex, holders, movement, port, out bool crossMovement)) {
                        ConflictDenials++;
                        DenialCount++;
                        if (green) {
                            GreenConflictDenials++;
                        }
                        if (crossMovement) {
                            CrossMovementConflictDenials++;
                        } else {
                            SameMovementConflictDenials++;
                        }
                        continue;
                    }
                }
                TrafficId id = store.GetId(slot);
                _holderIds[baseIndex + holders] = id;
                _holderMovements[baseIndex + holders] = movement;
                _holderPorts[baseIndex + holders] = port;
                _holderEntered[baseIndex + holders] = false;
                _holderExitLanes[baseIndex + holders] = exitLane;
                holders++;
                store.JunctionHeld[slot] = j;
                store.JunctionRequestTick[slot] = -1;
                GrantCount++;
                if (holders > 1) {
                    ConcurrentGrants++;
                }
                ReserveExit(exitLane, store.Length[slot] + Math.Max(0f, _settings.JunctionExitMargin));
            }
            _holderCount[j] = holders;
            if (holders > MaxConcurrentHolders) {
                MaxConcurrentHolders = holders;
            }
        }
        RecountHolders();
    }

    private bool ConflictsWithHolders(int baseIndex, int holders, int movement, int port, out bool crossMovement) {
        int junction = baseIndex / _maxHolders;
        crossMovement = false;
        bool conflict = false;
        for (int i = 0; i < holders; i++) {
            int holderMovement = _holderMovements[baseIndex + i];
            int holderPort = _holderPorts[baseIndex + i];
            // Same entry movement + same signal port = the holder is the vehicle directly ahead on this
            // path. Following is governed by the leader/occupancy constraint (and the exit-room check),
            // not by the crossing conflict table. A different port (even with the same local lane index
            // in another prefab) is never exempt: opposite approaches must mutually exclude.
            if (holderMovement == movement && holderPort == port) {
                continue;
            }

            if (_conflicts.Conflicts(junction, movement, holderMovement)) {
                conflict = true;
                crossMovement = true;
            }
        }
        return conflict;
    }

    /// <summary>Deterministic ordering: earlier request tick first, then lower vehicle id (insertion sort).</summary>
    private void SortRequests(VehicleStore store, int start, int count) {
        for (int i = start + 1; i < start + count; i++) {
            int slot = _requestSlots[i];
            int j = i - 1;
            while (j >= start && Precedes(store, slot, _requestSlots[j])) {
                _requestSlots[j + 1] = _requestSlots[j];
                j--;
            }
            _requestSlots[j + 1] = slot;
        }
    }

    private static bool Precedes(VehicleStore store, int a, int b) {
        int tickA = store.JunctionRequestTick[a];
        int tickB = store.JunctionRequestTick[b];
        if (tickA < 0) {
            tickA = int.MaxValue;
        }
        if (tickB < 0) {
            tickB = int.MaxValue;
        }
        if (tickA != tickB) {
            return tickA < tickB;
        }
        return store.Id[a] < store.Id[b];
    }

    /// <summary>
    /// Rebuilds the exit-capacity ledger from the live holders. A holder still reserves its full vehicle
    /// length (plus <see cref="TrafficSimSettings.JunctionExitMargin"/>) on the exit lane until the
    /// occupancy snapshot actually contains its body on that lane; from then on the body span represents it
    /// and the reservation is dropped, so downstream capacity is never counted twice.
    /// </summary>
    private void BeginReservationLedger(VehicleStore store, LaneOccupancy occupancy) {
        _exitStamp++;
        if (_exitStamp == int.MaxValue) {
            Array.Clear(_exitReservedStamp);
            _exitStamp = 1;
        }
        float margin = Math.Max(0f, _settings.JunctionExitMargin);
        for (int j = 0; j < JunctionCount; j++) {
            int baseIndex = j * _maxHolders;
            int count = _holderCount[j];
            for (int i = 0; i < count; i++) {
                int exitLane = _holderExitLanes[baseIndex + i];
                if (exitLane < 0) {
                    continue;
                }
                TrafficId id = _holderIds[baseIndex + i];
                if (!id.IsValid || !store.TryFind(id, out int slot)
                    || store.State[slot] != TrafficEntityState.Active) {
                    continue;
                }
                // The body is already painted on the exit lane: occupancy owns that capacity from now on.
                if (occupancy.HasVehicleEntry(exitLane, id.Id)) {
                    continue;
                }
                ReserveExit(exitLane, store.Length[slot] + margin);
            }
        }
    }

    private float ReservedMeters(int lane) =>
        _exitReservedStamp[lane] == _exitStamp ? _exitReservedMeters[lane] : 0f;

    /// <summary>
    /// Full-vehicle + margin room on the road lane after the junction connector. The connector chain is
    /// followed until a lane that leaves the physical junction (<c>LaneJunction != j</c>), because the
    /// prefab may have several connector segments before the actual exit.
    /// </summary>
    private bool HasExitRoom(VehicleStore store, LaneOccupancy occupancy, int slot, int junction,
        out int exitLane) {
        exitLane = -1;
        int connector = store.IntentSuccessor[slot];
        if (connector < 0) {
            return false;
        }
        int cur = connector;
        for (int depth = 0; depth < Math.Max(1, _settings.MaxSuccessorDepth); depth++) {
            if (cur < 0 || cur >= _lanes.LaneCount) {
                return false;
            }
            if (_lanes.LaneJunction[cur] != junction) {
                exitLane = cur;
                break;
            }
            int next = _lanes.ChooseSuccessor(cur, -1);
            if (next < 0) {
                // Connector chain ends at a sink: no road exit to protect.
                return _lanes.IsSink(cur);
            }
            cur = next;
        }
        if (exitLane < 0) {
            return false;
        }
        float required = store.Length[slot] + Math.Max(0f, _settings.JunctionExitMargin);
        float reserved = ReservedMeters(exitLane);
        float probe = required + reserved;
        float free = occupancy.FreeDistanceAhead(
            exitLane,
            0f,
            -1,
            Math.Max(1, _settings.MaxSuccessorDepth),
            probe);
        return free - reserved >= required - 1e-3f;
    }

    private void ReserveExit(int exitLane, float meters) {
        if ((uint)exitLane >= (uint)_exitReservedMeters.Length) {
            return;
        }
        if (_exitReservedStamp[exitLane] != _exitStamp) {
            _exitReservedStamp[exitLane] = _exitStamp;
            _exitReservedMeters[exitLane] = 0f;
        }
        _exitReservedMeters[exitLane] += MathF.Max(0f, meters);
    }
}
