using System;
using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Merges the hardware input source (keyboard + gamepad) with the mobile touch source
/// (docs/mobile-input-design.md §5.1).
///
/// <para><b>Arbitration.</b> Both sources are polled every physics step. Hardware wins while any
/// keyboard/gamepad axis, button or command is active, and keeps priority for
/// <see cref="HardwareHoldSeconds"/> after the last hardware activity so a Bluetooth pad connecting
/// mid-drive does not fight the touch overlay. Otherwise the touch overlay drives steering and pedals.
/// Discrete edge commands are OR-ed from both sources, so a pad button and a touch button can both
/// open the doors, and a hardware horn still works while the touch throttle is held.</para>
///
/// <para><b>ProvidesAnalogSteering</b> follows the dominant source: touch buttons keep the ETS-style
/// keyboard steering model, wheel/tilt are direct analog axes.</para>
/// </summary>
public sealed class CompositeVehicleInputSource : IVehicleInputSource {
    readonly VehicleInputState _primaryInput = new();
    readonly VehicleCommandState _primaryCommands = new();
    readonly VehicleInputState _touchInput = new();
    readonly VehicleCommandState _touchCommands = new();

    /// <summary>Keyboard + gamepad source (the default desktop source).</summary>
    public GodotVehicleInputSource Primary { get; } = new();

    /// <summary>Touch-screen source owned by <c>TouchControlsOverlay</c>.</summary>
    public TouchVehicleInputSource Touch { get; } = new();

    /// <summary>Seconds hardware input keeps priority after its last activity.</summary>
    public float HardwareHoldSeconds { get; set; } = 0.3f;

    /// <summary>True when the last poll was dominated by hardware (diagnostics/tests).</summary>
    public bool HardwareActive { get; private set; }

    /// <summary>True when the last poll was dominated by touch (diagnostics/tests).</summary>
    public bool TouchActive { get; private set; }

    float _hardwareHold;

    public string Name => Touch.IsActive ? "Keyboard + Gamepad + Touch" : Primary.Name;

    public bool ProvidesAnalogSteering { get; private set; }

    public void Poll(VehicleInputState input, VehicleCommandState commands, float delta) {
        ResetBuffer(_primaryCommands);
        ResetBuffer(_touchCommands);
        Primary.Poll(_primaryInput, _primaryCommands, delta);
        Touch.Poll(_touchInput, _touchCommands, delta);

        bool hardwareNow = HasHardwareActivity(_primaryInput, _primaryCommands);
        if (hardwareNow) {
            _hardwareHold = Math.Max(HardwareHoldSeconds, 0f);
        } else if (_hardwareHold > 0f) {
            _hardwareHold = Math.Max(0f, _hardwareHold - Math.Max(delta, 0f));
        }

        bool touchDominant = Touch.IsActive && _hardwareHold <= 0f;
        HardwareActive = !touchDominant;
        TouchActive = touchDominant;

        CopyAnalog(touchDominant ? _touchInput : _primaryInput, input);
        ProvidesAnalogSteering = touchDominant ? Touch.ProvidesAnalogSteering : Primary.ProvidesAnalogSteering;

        // Edges are merged: a hardware button never blocks a touch button (and vice versa).
        commands.DoorToggle = _primaryCommands.DoorToggle | _touchCommands.DoorToggle;
        commands.LightsCycle = _primaryCommands.LightsCycle | _touchCommands.LightsCycle;
        commands.IndicatorLeft = _primaryCommands.IndicatorLeft | _touchCommands.IndicatorLeft;
        commands.IndicatorRight = _primaryCommands.IndicatorRight | _touchCommands.IndicatorRight;
        commands.HazardToggle = _primaryCommands.HazardToggle | _touchCommands.HazardToggle;
        commands.WiperCycle = _primaryCommands.WiperCycle | _touchCommands.WiperCycle;
        commands.RetarderUp = _primaryCommands.RetarderUp | _touchCommands.RetarderUp;
        commands.RetarderDown = _primaryCommands.RetarderDown | _touchCommands.RetarderDown;
        commands.EngineBrakeToggle = _primaryCommands.EngineBrakeToggle | _touchCommands.EngineBrakeToggle;
        commands.ParkingBrakeToggle = _primaryCommands.ParkingBrakeToggle | _touchCommands.ParkingBrakeToggle;
        commands.EngineStart = _primaryCommands.EngineStart | _touchCommands.EngineStart;
        commands.Horn = _primaryCommands.Horn | _touchCommands.Horn;
    }

    /// <summary>Clears both source latches (console opened, scene teardown, vehicle swap).</summary>
    public void Reset() {
        Touch.Reset();
        _hardwareHold = 0f;
        HardwareActive = false;
        TouchActive = false;
    }

    /// <summary>True when the hardware source shows any activity worth keeping priority for.</summary>
    static bool HasHardwareActivity(VehicleInputState input, VehicleCommandState commands) {
        return Math.Abs(input.Steer) > 0.05f
            || input.SteerLeft || input.SteerRight
            || input.Throttle > 0.02f || input.Brake > 0.02f || input.Clutch > 0.02f
            || input.Handbrake > 0.02f
            || input.ShiftUp || input.ShiftDown || input.TrailerAttachDetach
            || commands.DoorToggle || commands.LightsCycle
            || commands.IndicatorLeft || commands.IndicatorRight || commands.HazardToggle
            || commands.WiperCycle || commands.RetarderUp || commands.RetarderDown
            || commands.EngineBrakeToggle || commands.ParkingBrakeToggle || commands.EngineStart
            || commands.Horn;
    }

    static void CopyAnalog(VehicleInputState from, VehicleInputState to) {
        to.Throttle = from.Throttle;
        to.Brake = from.Brake;
        to.Clutch = from.Clutch;
        to.Steer = from.Steer;
        to.Handbrake = from.Handbrake;
        to.SteerLeft = from.SteerLeft;
        to.SteerRight = from.SteerRight;
        to.ShiftUp = from.ShiftUp;
        to.ShiftDown = from.ShiftDown;
        to.TrailerAttachDetach = from.TrailerAttachDetach;
    }

    static void ResetBuffer(VehicleCommandState commands) {
        commands.ClearEdges();
        commands.Horn = false;
    }
}
