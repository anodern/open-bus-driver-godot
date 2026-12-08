using System;
using System.Threading;

namespace BusDriver.Core.Vehicle.Input;

/// <summary>
/// Edge-triggered touch commands, one flag per discrete vehicle action. UI callbacks raise a flag
/// when a finger presses a control; the physics step consumes it exactly once.
/// </summary>
[Flags]
public enum TouchCommand {
    None = 0,
    DoorToggle = 1 << 0,
    LightsCycle = 1 << 1,
    IndicatorLeft = 1 << 2,
    IndicatorRight = 1 << 3,
    HazardToggle = 1 << 4,
    WiperCycle = 1 << 5,
    RetarderUp = 1 << 6,
    RetarderDown = 1 << 7,
    EngineBrakeToggle = 1 << 8,
    ParkingBrakeToggle = 1 << 9,
    EngineStart = 1 << 10,
    ShiftUp = 1 << 11,
    ShiftDown = 1 << 12,
    TrailerAttachDetach = 1 << 13,
}

/// <summary>
/// Latches touch-driven discrete commands between the UI/input events and the fixed physics step.
///
/// <para><b>Why a latch.</b> Godot delivers <c>InputEventScreenTouch</c> in the input/idle frame,
/// while <see cref="BusDriver.Vehicle.VehicleController"/> consumes commands in <c>_PhysicsProcess</c>.
/// Several taps can arrive between two physics steps, and a look-ahead physics step must not consume
/// the same tap twice. UI callbacks therefore only set a flag here; the input source calls
/// <see cref="Consume"/> once per physics step. Flags raised during the step are kept for the next
/// step, so no edge is lost, and a single press can never fire twice.</para>
///
/// <para>Pure logic (no Godot dependency), used by the headless smoke tests.</para>
/// </summary>
public sealed class TouchCommandLatch {
    readonly object _gate = new();
    TouchCommand _pending;
    bool _hornHeld;
    long _pressCount;
    long _consumeCount;

    /// <summary>Number of edge flags raised so far (diagnostics/tests).</summary>
    public long PressCount => Interlocked.Read(ref _pressCount);

    /// <summary>Number of consume calls that returned at least one flag (diagnostics/tests).</summary>
    public long ConsumeCount => Interlocked.Read(ref _consumeCount);

    /// <summary>True while the horn control is held.</summary>
    public bool HornHeld {
        get {
            lock (_gate) {
                return _hornHeld;
            }
        }
    }

    /// <summary>True when at least one edge is waiting for the next physics step.</summary>
    public bool HasPending {
        get {
            lock (_gate) {
                return _pending != TouchCommand.None;
            }
        }
    }

    /// <summary>Flags waiting to be consumed (without consuming them).</summary>
    public TouchCommand Pending {
        get {
            lock (_gate) {
                return _pending;
            }
        }
    }

    /// <summary>Raises one or more edge flags (safe to call from any thread).</summary>
    public void Press(TouchCommand command) {
        if (command == TouchCommand.None) {
            return;
        }
        lock (_gate) {
            _pending |= command;
        }
        Interlocked.Increment(ref _pressCount);
    }

    /// <summary>Sets the level-triggered horn state (held, not an edge).</summary>
    public void SetHornHeld(bool held) {
        lock (_gate) {
            _hornHeld = held;
        }
    }

    /// <summary>
    /// Takes every pending edge flag and clears the latch. The returned flags are an OR of all
    /// presses raised since the previous consume, so multiple distinct taps in one UI frame each
    /// produce their action once.
    /// </summary>
    public TouchCommand Consume() {
        lock (_gate) {
            TouchCommand pending = _pending;
            _pending = TouchCommand.None;
            if (pending != TouchCommand.None) {
                Interlocked.Increment(ref _consumeCount);
            }
            return pending;
        }
    }

    /// <summary>Clears pending edges and the horn level (overlay hidden, console open, vehicle swap).</summary>
    public void Reset() {
        lock (_gate) {
            _pending = TouchCommand.None;
            _hornHeld = false;
        }
    }

    /// <summary>
    /// Convenience predicate: true when <paramref name="command"/> contains a single-bit flag that is
    /// set in <paramref name="set"/> (helper for the smoke tests and the Godot adapter).
    /// </summary>
    public static bool Has(TouchCommand set, TouchCommand command) => (set & command) == command && command != 0;
}
