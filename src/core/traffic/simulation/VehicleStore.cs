using System;

namespace BusDriver.Core.traffic.simulation;

/// <summary>Why a vehicle's candidate speed was constrained (diagnostics only).</summary>
public enum TrafficBlockReason : byte {
    None = 0,
    Leader = 1,
    StopLine = 2,
    Junction = 3,
    Obstacle = 4,
    PathEnd = 5,
    Stopped = 6,
}

/// <summary>
/// Struct-of-arrays entity table. Slots are dense in [0, Count) and swap-remove keeps them dense, so
/// removing an entity moves the last entity into the hole: consumers must hold
/// <see cref="TrafficId"/> (serial + generation), never slots.
///
/// The id index is an open-addressing table with tombstones; it is rebuilt in place (no per-tick
/// allocation) when tombstones accumulate.
/// </summary>
public sealed class VehicleStore {
    public readonly int Capacity;

    public int Count;

    // Identity / lifecycle.
    public readonly int[] Id;
    public readonly int[] Generation;
    public readonly TrafficEntityState[] State;
    public readonly TrafficPoseFlags[] Flags;

    // Vehicle parameters.
    public readonly float[] Length;
    public readonly float[] Width;
    public readonly float[] Height;
    public readonly float[] MaxAccel;
    public readonly float[] ComfortDecel;
    public readonly float[] EmergencyDecel;
    public readonly float[] TimeHeadway;
    public readonly float[] MinGap;
    public readonly float[] DesiredSpeedFactor;

    // Committed longitudinal state (frame: FrontLane / FrontS = front bumper).
    public readonly float[] Speed;
    public readonly float[] Accel;
    public readonly int[] FrontLane;
    public readonly float[] FrontS;
    /// <summary>Lane preceding <see cref="FrontLane"/> when the vehicle straddles a boundary, else -1.</summary>
    public readonly int[] PrevLaneHint;
    /// <summary>Successor lane the vehicle will take at the next boundary (deterministic route choice).</summary>
    public readonly int[] IntentSuccessor;
    public readonly int[] CentreLane;
    public readonly float[] CentreS;
    public readonly Vec3[] Position;
    public readonly Vec3[] Forward;
    public readonly float[] Odometer;
    public readonly float[] WheelAngle;

    // Staging for the current tick (written by decision, consumed by integrate/commit).
    public readonly int[] CandLane;
    public readonly float[] CandFrontS;
    public readonly int[] CandPrevLane;
    public readonly float[] CandSpeed;
    public readonly float[] CandAccel;
    public readonly float[] CandAdvance;
    /// <summary>Distance from the old front bumper to the leader's tail along the chosen path (inf = none).</summary>
    public readonly float[] CandLeaderDist;
    public readonly float[] CandLeaderSpeed;
    /// <summary>Distance to the hard barrier (stop line / junction end / path end), inf = none.</summary>
    public readonly float[] CandBarrierDist;
    public readonly byte[] CandReason;
    public readonly bool[] CandValid;
    /// <summary>
    /// Published red-light queue membership for the last decision/commit tick. It is true for the car on
    /// the stop line and for every low-speed follower whose leader chain terminates at that car; the
    /// Director uses it to keep a waiting queue out of the stuck-recycle timer.
    /// </summary>
    public readonly bool[] WaitingAtSignal;
    /// <summary>
    /// Vehicle serial of the nearest actual blocking leader seen by the last decision (obstacles and
    /// no-leader are -1). Used to propagate <see cref="WaitingAtSignal"/> down the real queue.
    /// </summary>
    public readonly int[] LeaderSerial;

    // Junction bookkeeping.
    public readonly int[] JunctionHeld;
    public readonly int[] JunctionRequestTick;
    public readonly int[] CandidateJunction;

    // Per-entity deterministic RNG state.
    public readonly ulong[] RngState;

    private readonly int[] _slotGeneration;

    // id -> slot open-addressing map.
    private int[] _mapKey;
    private int[] _mapSlot;
    private int _mapMask;
    private int _tombstones;

    public VehicleStore(int capacity) {
        if (capacity <= 0) {
            throw new ArgumentOutOfRangeException(nameof(capacity));
        }
        Capacity = capacity;
        Id = new int[capacity];
        Generation = new int[capacity];
        State = new TrafficEntityState[capacity];
        Flags = new TrafficPoseFlags[capacity];
        Length = new float[capacity];
        Width = new float[capacity];
        Height = new float[capacity];
        MaxAccel = new float[capacity];
        ComfortDecel = new float[capacity];
        EmergencyDecel = new float[capacity];
        TimeHeadway = new float[capacity];
        MinGap = new float[capacity];
        DesiredSpeedFactor = new float[capacity];
        Speed = new float[capacity];
        Accel = new float[capacity];
        FrontLane = new int[capacity];
        FrontS = new float[capacity];
        PrevLaneHint = new int[capacity];
        IntentSuccessor = new int[capacity];
        CentreLane = new int[capacity];
        CentreS = new float[capacity];
        Position = new Vec3[capacity];
        Forward = new Vec3[capacity];
        Odometer = new float[capacity];
        WheelAngle = new float[capacity];
        CandLane = new int[capacity];
        CandFrontS = new float[capacity];
        CandPrevLane = new int[capacity];
        CandSpeed = new float[capacity];
        CandAccel = new float[capacity];
        CandAdvance = new float[capacity];
        CandLeaderDist = new float[capacity];
        CandLeaderSpeed = new float[capacity];
        CandBarrierDist = new float[capacity];
        CandReason = new byte[capacity];
        CandValid = new bool[capacity];
        WaitingAtSignal = new bool[capacity];
        LeaderSerial = new int[capacity];
        JunctionHeld = new int[capacity];
        JunctionRequestTick = new int[capacity];
        CandidateJunction = new int[capacity];
        RngState = new ulong[capacity];
        _slotGeneration = new int[capacity];

        int size = 8;
        while (size < capacity * 2) {
            size <<= 1;
        }
        _mapKey = new int[size];
        _mapSlot = new int[size];
        _mapMask = size - 1;
        Array.Fill(_mapKey, -1);
    }

    private int NextSerial = 0;

    public int SerialCount => NextSerial;

    /// <summary>Allocates a slot and fills every column from the (already validated) request.</summary>
    public int Spawn(in SpawnRequest request, TrafficSimSettings settings, int worldSeed) {
        if (Count >= Capacity) {
            return -1;
        }
        int slot = Count++;
        int id = NextSerial++;
        int generation = _slotGeneration[slot] + 1;
        _slotGeneration[slot] = generation;

        Id[slot] = id;
        Generation[slot] = generation;
        State[slot] = TrafficEntityState.Active;
        Flags[slot] = TrafficPoseFlags.Lane;

        Length[slot] = PositiveOr(request.Length, settings.DefaultLength);
        Width[slot] = PositiveOr(request.Width, settings.DefaultWidth);
        Height[slot] = PositiveOr(request.Height, settings.DefaultHeight);
        MaxAccel[slot] = PositiveOr(request.MaxAccel, settings.DefaultMaxAccel);
        ComfortDecel[slot] = PositiveOr(request.ComfortDecel, settings.DefaultComfortDecel);
        EmergencyDecel[slot] = PositiveOr(request.EmergencyDecel, settings.DefaultEmergencyDecel);
        TimeHeadway[slot] = PositiveOr(request.TimeHeadway, settings.DefaultTimeHeadway);
        MinGap[slot] = request.MinGap > 0f ? request.MinGap : settings.DefaultMinGap;
        DesiredSpeedFactor[slot] = request.DesiredSpeedFactor > 0f ? request.DesiredSpeedFactor : 1f;

        Speed[slot] = TrafficMath.SanitizeSpeed(request.Speed, settings.MaxSpeed);
        Accel[slot] = 0f;
        FrontLane[slot] = request.LaneId;
        FrontS[slot] = request.S;
        PrevLaneHint[slot] = -1;
        IntentSuccessor[slot] = -1;
        CentreLane[slot] = request.LaneId;
        CentreS[slot] = request.S;
        Position[slot] = default;
        Forward[slot] = new Vec3(0f, 0f, 1f);
        Odometer[slot] = settings.InitialOdometer;
        WheelAngle[slot] = 0f;
        CandLane[slot] = request.LaneId;
        CandFrontS[slot] = request.S;
        CandPrevLane[slot] = -1;
        CandSpeed[slot] = Speed[slot];
        CandAccel[slot] = 0f;
        CandAdvance[slot] = 0f;
        CandLeaderDist[slot] = float.PositiveInfinity;
        CandLeaderSpeed[slot] = 0f;
        CandBarrierDist[slot] = float.PositiveInfinity;
        CandReason[slot] = (byte)TrafficBlockReason.None;
        CandValid[slot] = true;
        WaitingAtSignal[slot] = false;
        LeaderSerial[slot] = -1;
        JunctionHeld[slot] = -1;
        JunctionRequestTick[slot] = -1;
        CandidateJunction[slot] = -1;
        RngState[slot] = TrafficRng.Seed(worldSeed, id, generation);

        MapInsert(id, slot);
        return slot;
    }

    private static float PositiveOr(float v, float fallback) =>
        float.IsFinite(v) && v > 0f ? v : fallback;

    public TrafficId GetId(int slot) => new(Id[slot], Generation[slot]);

    public bool TryFind(in TrafficId id, out int slot) {
        slot = -1;
        if (!id.IsValid) {
            return false;
        }
        int mask = _mapMask;
        int i = Hash(id.Id) & mask;
        while (true) {
            int key = _mapKey[i];
            if (key == -1) {
                return false;
            }
            if (key == id.Id) {
                int candidate = _mapSlot[i];
                if (candidate >= 0 && candidate < Count
                    && Id[candidate] == id.Id
                    && Generation[candidate] == id.Generation) {
                    slot = candidate;
                    return true;
                }
                return false;
            }
            i = (i + 1) & mask;
        }
    }

    /// <summary>Resolves a serial id (as returned by <see cref="Spawn"/>) to the live handle.</summary>
    public bool TryFindSerial(int serialId, out TrafficId id) {
        id = TrafficId.None;
        int mask = _mapMask;
        int i = Hash(serialId) & mask;
        while (true) {
            int key = _mapKey[i];
            if (key == -1) {
                return false;
            }
            if (key == serialId) {
                int slot = _mapSlot[i];
                if ((uint)slot < (uint)Count && Id[slot] == serialId) {
                    id = GetId(slot);
                    return true;
                }
                return false;
            }
            i = (i + 1) & mask;
        }
    }

    /// <summary>
    /// Swap-removes <paramref name="slot"/>. Returns the id of the entity that was moved into the hole
    /// (so the caller can keep auxiliary per-slot structures in sync) or <see cref="TrafficId.None"/>.
    /// </summary>
    public TrafficId RemoveAt(int slot) {
        if ((uint)slot >= (uint)Count) {
            return TrafficId.None;
        }
        // Order matters: decrement + move the last entity into the hole *before* touching the id map. The
        // old order called MapRemove first; when that triggered RebuildMap it iterated [0, Count) while the
        // removed slot was still inside the range and re-inserted the deleted id.
        int removedId = Id[slot];
        int last = --Count;
        if (slot != last) {
            MoveSlot(last, slot);
            // The moved entity keeps its identity; its new slot must point at it in the map.
            MapUpdateSlot(Id[slot], slot);
        }
        MapRemove(removedId);
        return slot != last ? GetId(slot) : TrafficId.None;
    }

    private void MoveSlot(int from, int to) {
        Id[to] = Id[from];
        Generation[to] = Generation[from];
        State[to] = State[from];
        Flags[to] = Flags[from];
        Length[to] = Length[from];
        Width[to] = Width[from];
        Height[to] = Height[from];
        MaxAccel[to] = MaxAccel[from];
        ComfortDecel[to] = ComfortDecel[from];
        EmergencyDecel[to] = EmergencyDecel[from];
        TimeHeadway[to] = TimeHeadway[from];
        MinGap[to] = MinGap[from];
        DesiredSpeedFactor[to] = DesiredSpeedFactor[from];
        Speed[to] = Speed[from];
        Accel[to] = Accel[from];
        FrontLane[to] = FrontLane[from];
        FrontS[to] = FrontS[from];
        PrevLaneHint[to] = PrevLaneHint[from];
        IntentSuccessor[to] = IntentSuccessor[from];
        CentreLane[to] = CentreLane[from];
        CentreS[to] = CentreS[from];
        Position[to] = Position[from];
        Forward[to] = Forward[from];
        Odometer[to] = Odometer[from];
        WheelAngle[to] = WheelAngle[from];
        CandLane[to] = CandLane[from];
        CandFrontS[to] = CandFrontS[from];
        CandPrevLane[to] = CandPrevLane[from];
        CandSpeed[to] = CandSpeed[from];
        CandAccel[to] = CandAccel[from];
        CandAdvance[to] = CandAdvance[from];
        CandLeaderDist[to] = CandLeaderDist[from];
        CandLeaderSpeed[to] = CandLeaderSpeed[from];
        CandBarrierDist[to] = CandBarrierDist[from];
        CandReason[to] = CandReason[from];
        CandValid[to] = CandValid[from];
        WaitingAtSignal[to] = WaitingAtSignal[from];
        LeaderSerial[to] = LeaderSerial[from];
        JunctionHeld[to] = JunctionHeld[from];
        JunctionRequestTick[to] = JunctionRequestTick[from];
        CandidateJunction[to] = CandidateJunction[from];
        RngState[to] = RngState[from];
        // Do NOT copy _slotGeneration[from] over _slotGeneration[to]: the destination slot's own generation
        // counter is the one a future spawn there must continue (copying mixed the two slots' histories).
    }

    private static int Hash(int id) => (int)((uint)id * 2654435761u);

    private void MapInsert(int id, int slot) {
        int mask = _mapMask;
        int i = Hash(id) & mask;
        int firstTombstone = -1;
        while (true) {
            int key = _mapKey[i];
            if (key == -1) {
                if (firstTombstone >= 0) {
                    _mapKey[firstTombstone] = id;
                    _mapSlot[firstTombstone] = slot;
                    _tombstones--;
                } else {
                    _mapKey[i] = id;
                    _mapSlot[i] = slot;
                }
                return;
            }
            if (key == -2) {
                if (firstTombstone < 0) {
                    firstTombstone = i;
                }
            } else if (key == id) {
                _mapSlot[i] = slot;
                return;
            }
            i = (i + 1) & mask;
        }
    }

    private void MapRemove(int id) {
        int mask = _mapMask;
        int i = Hash(id) & mask;
        while (true) {
            int key = _mapKey[i];
            if (key == -1) {
                return;
            }
            if (key == id) {
                _mapKey[i] = -2;
                _mapSlot[i] = -1;
                _tombstones++;
                if (_tombstones > Count + (mask >> 4)) {
                    RebuildMap();
                }
                return;
            }
            i = (i + 1) & mask;
        }
    }

    private void MapUpdateSlot(int id, int slot) {
        int mask = _mapMask;
        int i = Hash(id) & mask;
        while (true) {
            int key = _mapKey[i];
            if (key == id) {
                _mapSlot[i] = slot;
                return;
            }
            if (key == -1) {
                MapInsert(id, slot);
                return;
            }
            i = (i + 1) & mask;
        }
    }

    private void RebuildMap() {
        Array.Fill(_mapKey, -1);
        Array.Fill(_mapSlot, -1);
        _tombstones = 0;
        for (int slot = 0; slot < Count; slot++) {
            MapInsert(Id[slot], slot);
        }
    }

    /// <summary>Deterministic slot ordering by serial id (used to break ties independent of swap order).</summary>
    public int CompareSlotById(int a, int b) => Id[a].CompareTo(Id[b]);
}
