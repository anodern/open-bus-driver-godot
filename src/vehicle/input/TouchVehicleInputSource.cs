using System;
using BusDriver.ConsoleHosts;
using BusDriver.Core.Vehicle.Input;
using Godot;

namespace BusDriver.Vehicle;

/// <summary>Pedal axis pushed by <c>TouchPedalWidget</c>.</summary>
public enum TouchPedalAxis {
    Throttle = 0,
    Brake = 1,
}

/// <summary>
/// Touch-screen driving input source (docs/mobile-input-design.md §5.1).
///
/// <para>The visual overlay (<c>TouchControlsOverlay</c>) only writes raw control state here: held
/// steering buttons, virtual-wheel drag, slider pedal positions, level horn and edge commands through
/// <see cref="TouchCommandLatch"/>. This class owns the engine-independent maths (wheel integrator,
/// tilt filter, pedal shaping, keyboard pedal ramp) and translates it to one
/// <see cref="VehicleInputState"/> per physics step, exactly like
/// <see cref="GodotVehicleInputSource"/> does for keyboard/gamepad.</para>
///
/// <para><b>Never stuck.</b> When the overlay is hidden, the console owns the keyboard, or the
/// vehicle is swapped, <see cref="Reset"/> clears the latch and pedals; <see cref="Poll"/> also zeroes
/// every output whenever <see cref="IsActive"/> is false, so a finger lost during a scene transition
/// cannot leave the bus on full throttle.</para>
/// </summary>
public sealed class TouchVehicleInputSource : IVehicleInputSource {
    readonly KeyboardPedalRamp _touchButtonPedals = KeyboardPedalRamp.CreateDefault();
    readonly TouchPedalSliderMath _throttle = new();
    readonly TouchPedalSliderMath _brake = new();
    readonly TouchSteeringWheelMath _wheel = new();
    readonly TouchTiltSteeringMath _tilt = new();
    readonly TouchCommandLatch _latch = new();

    bool _left;
    bool _right;
    bool _throttleHeld;
    bool _brakeHeld;
    bool _throttleButtonHeld;
    bool _brakeButtonHeld;
    float _throttleRaw;
    float _brakeRaw;
    float _vehicleSteerFeedback;

    /// <summary>Live configuration owned by the overlay (never null).</summary>
    public TouchInputConfig Config { get; set; } = new TouchInputConfig().Clamped();

    /// <summary>True while the touch overlay is visible and owns driving controls.</summary>
    public bool IsActive { get; set; }

    /// <summary>Latest virtual-wheel angle in degrees (HUD/tests).</summary>
    public float WheelAngleDegrees => _wheel.AngleDegrees;

    /// <summary>Latest tilt steering axis (tests).</summary>
    public float TiltSteer => _tilt.Steer;

    /// <summary>Current slider throttle travel.</summary>
    public float ThrottleValue => _throttle.Value;

    /// <summary>Current slider brake travel.</summary>
    public float BrakeValue => _brake.Value;

    /// <summary>Command latch shared with the overlay widgets.</summary>
    public TouchCommandLatch Commands => _latch;

    public string Name => "Touch";

    public bool ProvidesAnalogSteering { get; private set; }

    /// <summary>Sets the held state of the two steering buttons (Buttons mode).</summary>
    public void SetSteerButtons(bool left, bool right) {
        _left = left;
        _right = right;
    }

    /// <summary>Adds a virtual-wheel drag delta in radians (screen clockwise = right).</summary>
    public void AddWheelDrag(float deltaRadians) {
        _wheel.BeginTouch();
        _wheel.AddDrag(deltaRadians, Config.Sensitivity);
    }

    /// <summary>Marks the virtual wheel as released so it can follow the vehicle / centre.</summary>
    public void ReleaseWheel() => _wheel.EndTouch();

    /// <summary>Vehicle steering position fed back into the released wheel's visual angle.</summary>
    public void SetVehicleSteerFeedback(float steer) => _vehicleSteerFeedback = steer;

    /// <summary>Sets a slider pedal position (0 = rest, 1 = full travel) and whether a finger holds it.</summary>
    public void SetPedal(TouchPedalAxis axis, float rawPosition, bool held) {
        if (axis == TouchPedalAxis.Throttle) {
            _throttleRaw = rawPosition;
            _throttleHeld = held;
        } else {
            _brakeRaw = rawPosition;
            _brakeHeld = held;
        }
    }

    /// <summary>Sets the held state of a progressive pedal button (Buttons pedal mode).</summary>
    public void SetPedalButton(TouchPedalAxis axis, bool held) {
        if (axis == TouchPedalAxis.Throttle) {
            _throttleButtonHeld = held;
        } else {
            _brakeButtonHeld = held;
        }
    }

    /// <summary>Raises one edge command (or a combination).</summary>
    public void Press(TouchCommand command) => _latch.Press(command);

    /// <summary>Sets the held horn level.</summary>
    public void SetHornHeld(bool held) => _latch.SetHornHeld(held);

    /// <summary>Calibrates the tilt zero from the current device gravity.</summary>
    public bool CalibrateTilt() {
        Vector3 gravity = ReadGravity();
        return _tilt.Calibrate(gravity.X, gravity.Y, gravity.Z);
    }

    /// <summary>Re-applies a new configuration (cvar change) without touching the vehicle.</summary>
    public void ApplyConfig(TouchInputConfig config) {
        Config = (config ?? new TouchInputConfig()).Clamped();
        _tilt.SetAxisSign(LandscapeAxisSign());
    }

    /// <summary>Clears every held control and latched edge (overlay hidden / console / vehicle swap).</summary>
    public void Reset() {
        _left = false;
        _right = false;
        _throttleHeld = false;
        _brakeHeld = false;
        _throttleButtonHeld = false;
        _brakeButtonHeld = false;
        _throttleRaw = 0f;
        _brakeRaw = 0f;
        _throttle.Reset();
        _brake.Reset();
        _touchButtonPedals.Reset();
        _latch.Reset();
        _wheel.Reset();
        _tilt.ResetCalibration();
        ProvidesAnalogSteering = false;
    }

    public void Poll(VehicleInputState input, VehicleCommandState commands, float delta) {
        if (ConsoleInputLock.Active || !IsActive) {
            input.Throttle = 0f;
            input.Brake = 0f;
            input.Clutch = 0f;
            input.Handbrake = 0f;
            input.Steer = 0f;
            input.SteerLeft = false;
            input.SteerRight = false;
            input.ShiftUp = false;
            input.ShiftDown = false;
            input.TrailerAttachDetach = false;
            commands.ClearEdges();
            commands.Horn = false;
            ProvidesAnalogSteering = false;
            _left = false;
            _right = false;
            _throttleHeld = false;
            _brakeHeld = false;
            _throttleButtonHeld = false;
            _brakeButtonHeld = false;
            _throttle.Reset();
            _brake.Reset();
            _touchButtonPedals.Reset();
            _latch.Reset();
            _wheel.EndTouch();
            return;
        }

        PollSteering(input, delta);
        PollPedals(input, delta);
        PollCommands(input, commands);
    }

    void PollSteering(VehicleInputState input, float delta) {
        switch (Config.SteerMode) {
            case TouchSteerMode.Wheel:
                ProvidesAnalogSteering = true;
                input.SteerLeft = false;
                input.SteerRight = false;
                if (_wheel.IsTouched) {
                    input.Steer = _wheel.Steer;
                } else {
                    input.Steer = _wheel.UpdateReleased(delta, _vehicleSteerFeedback);
                }
                break;
            case TouchSteerMode.Tilt:
                ProvidesAnalogSteering = true;
                input.SteerLeft = false;
                input.SteerRight = false;
                input.Steer = ReadTiltSteer(delta);
                break;
            default:
                ProvidesAnalogSteering = false;
                input.SteerLeft = _left;
                input.SteerRight = _right;
                input.Steer = (_right ? 1f : 0f) - (_left ? 1f : 0f);
                break;
        }
    }

    float ReadTiltSteer(float delta) {
        Vector3 gravity = ReadGravity();
        if (gravity.LengthSquared() < 4f) {
            Vector3 accelerometer = Input.GetAccelerometer();
            if (accelerometer.LengthSquared() > gravity.LengthSquared()) {
                gravity = accelerometer;
            }
        }
        float sign = LandscapeAxisSign();
        // The tilt filter runs at physics rate; clamp the step so a hitch cannot jump the wheel.
        return _tilt.Update(gravity.X, gravity.Y, gravity.Z, Mathf.Min(delta, 0.1f), sign);
    }

    static Vector3 ReadGravity() {
        try {
            return Input.GetGravity();
        } catch (Exception) {
            return Vector3.Zero;
        }
    }

    static float LandscapeAxisSign() {
        try {
            DisplayServer.ScreenOrientation orientation = DisplayServer.ScreenGetOrientation();
            return orientation == DisplayServer.ScreenOrientation.ReverseLandscape ? -1f : 1f;
        } catch (Exception) {
            return 1f;
        }
    }

    void PollPedals(VehicleInputState input, float delta) {
        if (Config.PedalMode == TouchPedalMode.Buttons) {
            float throttle = _touchButtonPedals.Step(PedalAxis.Throttle, _throttleButtonHeld, boost: false, delta);
            float brake = _touchButtonPedals.Step(PedalAxis.Brake, _brakeButtonHeld, boost: false, delta);
            input.Throttle = throttle;
            input.Brake = brake;
            // Slider values are ignored in button mode but kept in sync for a mode switch mid-drive.
            _throttle.SetValue(throttle);
            _brake.SetValue(brake);
            return;
        }

        input.Throttle = _throttle.Update(_throttleRaw, _throttleHeld, delta);
        input.Brake = _brake.Update(_brakeRaw, _brakeHeld, delta);
        _touchButtonPedals.TrackAnalog(PedalAxis.Throttle, input.Throttle);
        _touchButtonPedals.TrackAnalog(PedalAxis.Brake, input.Brake);
    }

    void PollCommands(VehicleInputState input, VehicleCommandState commands) {
        TouchCommand pending = _latch.Consume();
        commands.DoorToggle |= pending.HasFlag(TouchCommand.DoorToggle);
        commands.LightsCycle |= pending.HasFlag(TouchCommand.LightsCycle);
        commands.IndicatorLeft |= pending.HasFlag(TouchCommand.IndicatorLeft);
        commands.IndicatorRight |= pending.HasFlag(TouchCommand.IndicatorRight);
        commands.HazardToggle |= pending.HasFlag(TouchCommand.HazardToggle);
        commands.WiperCycle |= pending.HasFlag(TouchCommand.WiperCycle);
        commands.RetarderUp |= pending.HasFlag(TouchCommand.RetarderUp);
        commands.RetarderDown |= pending.HasFlag(TouchCommand.RetarderDown);
        commands.EngineBrakeToggle |= pending.HasFlag(TouchCommand.EngineBrakeToggle);
        commands.ParkingBrakeToggle |= pending.HasFlag(TouchCommand.ParkingBrakeToggle);
        commands.EngineStart |= pending.HasFlag(TouchCommand.EngineStart);
        input.ShiftUp |= pending.HasFlag(TouchCommand.ShiftUp);
        input.ShiftDown |= pending.HasFlag(TouchCommand.ShiftDown);
        input.TrailerAttachDetach |= pending.HasFlag(TouchCommand.TrailerAttachDetach);
        commands.Horn |= _latch.HornHeld;
    }
}
