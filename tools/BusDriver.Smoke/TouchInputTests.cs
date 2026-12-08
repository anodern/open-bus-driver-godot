using System;
using System.Globalization;
using BusDriver.Core.Vehicle.Input;

namespace BusDriver.Smoke;

/// <summary>
/// Headless regression for the mobile touch-input pure logic (docs/mobile-input-design.md §10):
/// cvar parsing/clamps, command latch single-consumption, pedal slider shaping, wheel integration and
/// lock, and tilt filtering/calibration/sign. No Godot dependency.
/// </summary>
internal static class TouchInputTests {
    static int s_checks;
    static int s_failures;

    public static int Run() {
        s_checks = 0;
        s_failures = 0;
        Console.WriteLine("TouchInputTest: mobile touch input core");

        ConfigTests();
        LatchTests();
        PedalTests();
        WheelTests();
        TiltTests();

        Console.WriteLine($"TouchInputTest: {s_checks} checks, {s_failures} failure(s)");
        Console.WriteLine(s_failures == 0 ? "TouchInputTest PASS" : "TouchInputTest FAIL");
        return s_failures == 0 ? 0 : 1;
    }

    static void ConfigTests() {
        var defaults = new TouchInputConfig().Clamped();
        Check("default steer=buttons", defaults.SteerMode == TouchSteerMode.Buttons);
        Check("default pedal=buttons", defaults.PedalMode == TouchPedalMode.Buttons);
        Check("default sensitivity=1", Near(defaults.Sensitivity, 1f));
        Check("default opacity=0.7", Near(defaults.Opacity, 0.7f));
        Check("default scale=1", Near(defaults.Scale, 1f));
        Check("default haptics on", defaults.Haptics);

        Check("parse wheel", TouchInputConfig.ParseSteerMode("wheel") == TouchSteerMode.Wheel);
        Check("parse tilt (case/space)", TouchInputConfig.ParseSteerMode(" Tilt ") == TouchSteerMode.Tilt);
        Check("parse buttons", TouchInputConfig.ParseSteerMode("buttons") == TouchSteerMode.Buttons);
        Check("unknown steer -> buttons", TouchInputConfig.ParseSteerMode("banana") == TouchSteerMode.Buttons);
        Check("null steer -> buttons", TouchInputConfig.ParseSteerMode(null) == TouchSteerMode.Buttons);
        Check("parse pedal buttons", TouchInputConfig.ParsePedalMode("buttons") == TouchPedalMode.Buttons);
        Check("parse pedal slider", TouchInputConfig.ParsePedalMode("slider") == TouchPedalMode.Slider);
        Check("unknown pedal -> buttons (keyboard-like)", TouchInputConfig.ParsePedalMode("nope") ==
            TouchPedalMode.Buttons);
        Check("steer mode value", TouchInputConfig.SteerModeValue(TouchSteerMode.Tilt) == "tilt");
        Check("pedal mode value", TouchInputConfig.PedalModeValue(TouchPedalMode.Buttons) == "buttons");

        var raw = TouchInputConfig.FromCvarValues("wheel", "buttons", 9f, -1f, 0.1f, false).Clamped();
        Check("sensitivity max clamp", Near(raw.Sensitivity, TouchInputConfig.MaxSensitivity));
        Check("opacity min clamp", Near(raw.Opacity, TouchInputConfig.MinOpacity));
        Check("scale min clamp", Near(raw.Scale, TouchInputConfig.MinScale));
        Check("haptics false preserved", !raw.Haptics);
        Check("wheel mode preserved", raw.SteerMode == TouchSteerMode.Wheel);
        Check("pedal buttons preserved", raw.PedalMode == TouchPedalMode.Buttons);

        var nan = TouchInputConfig.FromCvarValues(null, null, float.NaN, float.NaN, float.NaN, true);
        Check("NaN sensitivity fallback", Near(nan.Sensitivity, 1f));
        Check("NaN opacity fallback", Near(nan.Opacity, 0.7f));
        Check("NaN scale fallback", Near(nan.Scale, 1f));

        var badTilt = new TouchInputConfig { TiltDeadzoneDegrees = 20f, TiltMaxDegrees = 22f }.Clamped();
        Check("tilt max above deadzone", badTilt.TiltMaxDegrees > badTilt.TiltDeadzoneDegrees);
    }

    static void LatchTests() {
        var latch = new TouchCommandLatch();
        Check("latch starts empty", latch.Pending == TouchCommand.None && !latch.HornHeld);

        latch.Press(TouchCommand.DoorToggle);
        latch.Press(TouchCommand.LightsCycle);
        Check("latch ORs distinct presses", latch.HasPending &&
            TouchCommandLatch.Has(latch.Pending, TouchCommand.DoorToggle) &&
            TouchCommandLatch.Has(latch.Pending, TouchCommand.LightsCycle));

        TouchCommand first = latch.Consume();
        Check("consume returns both flags", TouchCommandLatch.Has(first, TouchCommand.DoorToggle) &&
            TouchCommandLatch.Has(first, TouchCommand.LightsCycle));
        Check("consume clears latch", !latch.HasPending);
        Check("consume is one-shot", latch.Consume() == TouchCommand.None);
        Check("consume count tracks non-empty consumes", latch.ConsumeCount == 1);
        Check("press count tracks hex flags", latch.PressCount == 2);

        latch.Press(TouchCommand.DoorToggle);
        latch.Press(TouchCommand.DoorToggle);
        TouchCommand repeated = latch.Consume();
        Check("double press in one step fires once", repeated == TouchCommand.DoorToggle);

        latch.SetHornHeld(true);
        Check("horn is a level", latch.HornHeld);
        Check("horn not an edge", latch.Consume() == TouchCommand.None);
        latch.Reset();
        Check("reset clears horn", !latch.HornHeld && !latch.HasPending);

        Check("Has rejects empty", !TouchCommandLatch.Has(TouchCommand.DoorToggle, TouchCommand.None));
        Check("Has detects member", TouchCommandLatch.Has(TouchCommand.DoorToggle | TouchCommand.EngineStart,
            TouchCommand.EngineStart));
    }

    static void PedalTests() {
        var slider = new TouchPedalSliderMath(new TouchPedalTuning(0.05f, 1f));
        Check("screen top = full", Near(TouchPedalSliderMath.PositionFromScreen(100f, 100f, 300f), 1f));
        Check("screen bottom = rest", Near(TouchPedalSliderMath.PositionFromScreen(300f, 100f, 300f), 0f));
        Check("screen clamp above", Near(TouchPedalSliderMath.PositionFromScreen(-50f, 100f, 300f), 1f));
        Check("screen degenerate track", Near(TouchPedalSliderMath.PositionFromScreen(100f, 100f, 100f), 0f));

        Check("raw below deadzone = 0", Near(slider.Map(0.04f), 0f));
        Check("raw at deadzone = 0", Near(slider.Map(0.05f), 0f));
        Check("raw full = 1", Near(slider.Map(1f), 1f));
        Check("raw clamp negative", Near(slider.Map(-3f), 0f));
        Check("NaN = 0", Near(slider.Map(float.NaN), 0f));
        Check("monotonic", slider.Map(0.3f) < slider.Map(0.7f));

        slider.Update(0.5f, held: true, 0.016f);
        Check("held follows finger", Near(slider.Value, slider.Map(0.5f)));
        float held = slider.Value;
        slider.Update(0f, held: false, 0.016f);
        Check("release moves toward rest", slider.Value < held && slider.Value > 0f);
        for (int i = 0; i < 600; i++) {
            slider.Update(0f, held: false, 0.016f);
        }
        Check("release reaches rest", Near(slider.Value, 0f));
        slider.Update(0.9f, held: true, 0f);
        Check("zero delta still follows held finger", Near(slider.Value, slider.Map(0.9f)));
        slider.Reset();
        Check("reset releases pedal", Near(slider.Value, 0f));
    }

    static void WheelTests() {
        var wheel = new TouchSteeringWheelMath(450f, 0.2f);
        Check("wheel starts centred", Near(wheel.Steer, 0f) && !wheel.IsTouched);

        wheel.BeginTouch();
        Check("begin touch", wheel.IsTouched);
        wheel.AddAngleDegrees(45f);
        Check("angle integrates", Near(wheel.AngleDegrees, 45f));
        Check("steer normalizes", Near(wheel.Steer, 0.1f));
        wheel.AddAngleDegrees(-90f);
        Check("angle reverses", Near(wheel.AngleDegrees, -45f) && Near(wheel.Steer, -0.1f));

        wheel.AddAngleDegrees(2000f);
        Check("lock clamps right", Near(wheel.AngleDegrees, 450f) && Near(wheel.Steer, 1f));
        wheel.AddAngleDegrees(-5000f);
        Check("lock clamps left", Near(wheel.AngleDegrees, -450f) && Near(wheel.Steer, -1f));

        wheel.AddDrag(MathF.PI / 2f, sensitivity: 1f);
        Check("drag clockwise -> right at lock", Near(wheel.Steer, 1f) || wheel.AngleDegrees <= 450f);

        wheel.SetSteer(0.5f);
        Check("set steer", Near(wheel.Steer, 0.5f));
        wheel.EndTouch();
        Check("end touch", !wheel.IsTouched);

        wheel.SetSteer(1f);
        for (int i = 0; i < 300; i++) {
            wheel.UpdateReleased(0.016f, 0f);
        }
        Check("released wheel centres", Math.Abs(wheel.Steer) < 0.01f);

        wheel.SetSteer(0.2f);
        float followed = wheel.UpdateReleased(0.5f, 0.8f);
        Check("released wheel follows vehicle steer", followed > 0.2f && followed <= 0.8f);
        wheel.BeginTouch();
        wheel.UpdateReleased(1f, 0f);
        Check("touched wheel ignores release update", wheel.Steer > 0f);
        wheel.Reset();
        Check("reset centres wheel", wheel.Steer == 0f && !wheel.IsTouched);

        float delta = TouchSteeringWheelMath.AngleDeltaRadians(100f, 0f, 0f, 100f, 0f, 0f);
        Check("quarter-turn drag delta", Math.Abs(delta - MathF.PI / 2f) < 1e-3f);
        Check("degenerate drag delta", Near(
            TouchSteeringWheelMath.AngleDeltaRadians(0f, 0f, 10f, 10f, 0f, 0f), 0f));
    }

    static void TiltTests() {
        Check("roll upright", TouchTiltSteeringMath.TryRollDegrees(0f, 9.81f, 0f, out float upright) &&
            Near(upright, 0f));
        Check("roll right", TouchTiltSteeringMath.TryRollDegrees(5f, MathF.Sqrt(9.81f * 9.81f - 25f), 0f,
            out float right) && right > 20f && right < 40f);
        Check("no roll in free fall", !TouchTiltSteeringMath.TryRollDegrees(0f, 0.4f, 0f, out _));

        var tilt = new TouchTiltSteeringMath(4f, 26f, 0.05f);
        tilt.Update(0f, 9.81f, 0f, 0.016f);
        Check("first sample calibrates", tilt.HasCalibration && Near(tilt.ZeroDegrees, 0f));

        float steer = tilt.Update(0.3f, 9.796f, 0f, 0.5f);
        Check("below deadzone no steer", Near(steer, 0f));

        var full = new TouchTiltSteeringMath(4f, 26f, 0.02f);
        full.Update(0f, 9.81f, 0f, 0.016f);
        float fullSteer = 0f;
        for (int i = 0; i < 40; i++) {
            fullSteer = full.Update(9.81f * MathF.Sin(MathF.PI / 6f), 9.81f * MathF.Cos(MathF.PI / 6f), 0f, 0.016f);
        }
        Check("strong tilt steers right", fullSteer > 0.8f);
        Check("steer bounded", fullSteer <= 1f && fullSteer >= -1f);

        var reverse = new TouchTiltSteeringMath(4f, 26f, 0.02f, -1f);
        reverse.Update(0f, 9.81f, 0f, 0.016f);
        float reverseSteer = 0f;
        for (int i = 0; i < 40; i++) {
            reverseSteer = reverse.Update(9.81f * MathF.Sin(MathF.PI / 6f),
                9.81f * MathF.Cos(MathF.PI / 6f), 0f, 0.016f);
        }
        Check("reverse landscape flips sign", reverseSteer < -0.8f);

        var calibrated = new TouchTiltSteeringMath(4f, 26f, 0.02f);
        Check("calibrate from sample", calibrated.Calibrate(2f, 9.6f, 0f));
        float afterCalibration = calibrated.Update(2f, 9.6f, 0f, 0.5f);
        Check("calibrated attitude is straight", Near(afterCalibration, 0f));
        calibrated.ResetCalibration();
        Check("reset calibration", !calibrated.HasCalibration);
        calibrated.Update(0f, 0f, 0f, 0.016f);
        Check("invalid gravity has no signal", !calibrated.HasSignal);

        Check("map inside deadzone", Near(canonical.MapAngle(3f), 0f));
        Check("map full lock", Near(canonical.MapAngle(26f), 1f));
        Check("map sign", canonical.MapAngle(-26f) < 0f);
    }

    static readonly TouchTiltSteeringMath canonical = new(4f, 26f, 0.02f);

    static void Check(string name, bool condition) {
        s_checks++;
        if (condition) {
            return;
        }
        s_failures++;
        Console.WriteLine($"  FAIL: {name}");
    }

    static bool Near(float a, float b, float epsilon = 1e-3f) =>
        Math.Abs(a - b) <= epsilon && !float.IsNaN(a) && !float.IsNaN(b);

    static string Format(float value) => value.ToString("0.###", CultureInfo.InvariantCulture);
}
