using System;

namespace BusDriver.Core.Vehicle.Input;

/// <summary>Shape of the touch pedal slider response.</summary>
public readonly struct TouchPedalTuning {
    public TouchPedalTuning(float deadzone, float curveExponent, float releaseTimeConstant = 0.03f) {
        Deadzone = Math.Clamp(deadzone, 0f, 0.4f);
        CurveExponent = Math.Clamp(curveExponent, 0.4f, 3f);
        ReleaseTimeConstant = Math.Clamp(releaseTimeConstant, 0.005f, 0.5f);
    }

    /// <summary>Normalized travel around the rest position that reads as zero.</summary>
    public float Deadzone { get; }

    /// <summary>Response curve exponent (&gt;1 = finer control at small travel).</summary>
    public float CurveExponent { get; }

    /// <summary>Time constant used when the finger lifts and the pedal returns to rest.</summary>
    public float ReleaseTimeConstant { get; }

    /// <summary>Throttle/brake default: 3% dead zone, slightly progressive, quick release.</summary>
    public static TouchPedalTuning Default => new(0.03f, 1.35f, 0.03f);
}

/// <summary>
/// Maps a vertical touch-slider position to normalized pedal travel and stores the current value.
///
/// <para>The touch pedal is a real pedal, not a switch: the finger position on the pedal column is
/// the requested travel (bottom = released, top = fully pressed), and lifting the finger returns the
/// pedal to rest with a short time constant instead of leaving it stuck at the last value. A small
/// dead zone keeps an accidental graze from applying the brakes; the curve keeps light pressure
/// usable for smooth bus stops. Pure logic, so the smoke tool can cover the clamps and dead zone.</para>
/// </summary>
public sealed class TouchPedalSliderMath {
    readonly TouchPedalTuning _tuning;

    /// <summary>Creates a slider with explicit tuning.</summary>
    public TouchPedalSliderMath(TouchPedalTuning? tuning = null) {
        _tuning = tuning ?? TouchPedalTuning.Default;
    }

    /// <summary>Current pedal travel in [0, 1].</summary>
    public float Value { get; private set; }

    /// <summary>Tuning used by this instance.</summary>
    public TouchPedalTuning Tuning => _tuning;

    /// <summary>
    /// Maps a normalized finger position (0 = rest/bottom, 1 = full/top) through the dead zone and
    /// the response curve. Values outside [0, 1] are clamped.
    /// </summary>
    public float Map(float rawPosition) {
        if (!float.IsFinite(rawPosition)) {
            return 0f;
        }
        float position = Math.Clamp(rawPosition, 0f, 1f);
        float deadzone = _tuning.Deadzone;
        if (position <= deadzone) {
            return 0f;
        }
        float normalized = (position - deadzone) / Math.Max(1f - deadzone, 1e-4f);
        return Math.Clamp(MathF.Pow(normalized, _tuning.CurveExponent), 0f, 1f);
    }

    /// <summary>
    /// Converts a screen-space y coordinate inside a vertical track to normalized travel:
    /// <paramref name="topY"/> is full travel, <paramref name="bottomY"/> is released.
    /// </summary>
    public static float PositionFromScreen(float y, float topY, float bottomY) {
        float span = bottomY - topY;
        if (!float.IsFinite(span) || Math.Abs(span) < 1e-3f) {
            return 0f;
        }
        return Math.Clamp((bottomY - y) / span, 0f, 1f);
    }

    /// <summary>
    /// Advances the stored pedal value towards <paramref name="rawPosition"/>. While held the pedal
    /// follows the finger directly; on release (<paramref name="held"/> false) it returns to rest at
    /// the tuning's release time constant.
    /// </summary>
    public float Update(float rawPosition, bool held, float deltaSeconds) {
        if (!held) {
            Value = MoveTowards(Value, 0f, _tuning.ReleaseTimeConstant, deltaSeconds);
            return Value;
        }
        float target = Map(rawPosition);
        // A held finger owns the pedal: no smoothing delay while the player slides.
        Value = target;
        return Value;
    }

    /// <summary>Sets the value directly (tests, calibration reset).</summary>
    public void SetValue(float value) => Value = Math.Clamp(float.IsFinite(value) ? value : 0f, 0f, 1f);

    /// <summary>Releases the pedal immediately (overlay hidden / console opened).</summary>
    public void Reset() => Value = 0f;

    static float MoveTowards(float current, float target, float timeConstant, float deltaSeconds) {
        if (deltaSeconds <= 0f) {
            return current;
        }
        float alpha = 1f - MathF.Exp(-deltaSeconds / Math.Max(timeConstant, 1e-4f));
        float next = current + (target - current) * alpha;
        return Math.Abs(next - target) < 1e-4f ? target : Math.Clamp(next, 0f, 1f);
    }
}
