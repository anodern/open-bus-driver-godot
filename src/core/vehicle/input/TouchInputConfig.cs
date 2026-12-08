using System;

namespace BusDriver.Core.Vehicle.Input;

/// <summary>Steering model used by the touch driving controls.</summary>
public enum TouchSteerMode {
    /// <summary>Left/right hold buttons; the steering controller runs its ETS-style keyboard model.</summary>
    Buttons = 0,

    /// <summary>Draggable virtual steering wheel (multi-turn analog angle).</summary>
    Wheel = 1,

    /// <summary>Device tilt / gravity steering.</summary>
    Tilt = 2,
}

/// <summary>Pedal model used by the touch driving controls.</summary>
public enum TouchPedalMode {
    /// <summary>Vertical slider: the finger position maps directly to pedal travel.</summary>
    Slider = 0,

    /// <summary>
    /// Hold button through <see cref="KeyboardPedalRamp"/>: the default W/S-like feel — hold to build
    /// travel, release to let it return, a tap is never a full slam.
    /// </summary>
    Buttons = 1,
}

/// <summary>
/// Engine-independent configuration for the mobile touch controls (docs/mobile-input-design.md §9).
///
/// <para>Values come from the <c>g_touch_*</c> console cvars but keep their clamps here so a bad
/// config file can never produce a 0-size overlay or an unusable steering range. Pure C# (no Godot
/// dependency) so the smoke tool can exercise the parsing and the maths.</para>
/// </summary>
public sealed class TouchInputConfig {
    /// <summary>cvar: <c>auto</c> / <c>on</c> / <c>off</c>.</summary>
    public const string CvarMode = "g_touch_mode";

    /// <summary>cvar: <c>buttons</c> / <c>wheel</c> / <c>tilt</c>.</summary>
    public const string CvarSteerMode = "g_touch_steer";

    /// <summary>cvar: <c>slider</c> / <c>buttons</c>.</summary>
    public const string CvarPedalMode = "g_touch_pedal";

    /// <summary>cvar: steering / look drag sensitivity multiplier.</summary>
    public const string CvarSensitivity = "g_touch_sensitivity";

    /// <summary>cvar: virtual widget opacity.</summary>
    public const string CvarOpacity = "g_touch_opacity";

    /// <summary>cvar: virtual widget size multiplier.</summary>
    public const string CvarScale = "g_touch_scale";

    /// <summary>cvar: haptic feedback on/off.</summary>
    public const string CvarHaptics = "g_touch_haptics";

    public const float MinSensitivity = 0.5f;
    public const float MaxSensitivity = 2.0f;
    public const float MinOpacity = 0.25f;
    public const float MaxOpacity = 1.0f;
    public const float MinScale = 0.75f;
    public const float MaxScale = 1.35f;

    /// <summary>Steering mode.</summary>
    public TouchSteerMode SteerMode { get; set; } = TouchSteerMode.Buttons;

    /// <summary>Pedal mode (default: keyboard-like hold buttons).</summary>
    public TouchPedalMode PedalMode { get; set; } = TouchPedalMode.Buttons;

    /// <summary>Steering / look sensitivity multiplier (0.5 … 2.0).</summary>
    public float Sensitivity { get; set; } = 1f;

    /// <summary>Widget opacity (0.25 … 1.0).</summary>
    public float Opacity { get; set; } = 0.7f;

    /// <summary>Widget size multiplier (0.75 … 1.35).</summary>
    public float Scale { get; set; } = 1f;

    /// <summary>Haptic feedback enabled.</summary>
    public bool Haptics { get; set; } = true;

    /// <summary>Full virtual-wheel lock in degrees (one side).</summary>
    public float WheelLockDegrees { get; set; } = 450f;

    /// <summary>Virtual wheel return-to-centre time constant while released (seconds).</summary>
    public float WheelReturnTimeConstant { get; set; } = 0.28f;

    /// <summary>Tilt gravity low-pass time constant (seconds).</summary>
    public float TiltFilterTimeConstant { get; set; } = 0.09f;

    /// <summary>Tilt dead zone in degrees.</summary>
    public float TiltDeadzoneDegrees { get; set; } = 3.5f;

    /// <summary>Tilt angle that reaches full steering lock (degrees).</summary>
    public float TiltMaxDegrees { get; set; } = 26f;

    /// <summary>Pedal slider dead zone in normalized travel.</summary>
    public float PedalDeadzone { get; set; } = 0.03f;

    /// <summary>Pedal slider response curve exponent (&gt;1 = finer control near the rest position).</summary>
    public float PedalCurveExponent { get; set; } = 1.35f;

    /// <summary>Clamps every numeric field into its documented range.</summary>
    public TouchInputConfig Clamped() {
        var config = new TouchInputConfig {
            SteerMode = SteerMode,
            PedalMode = PedalMode,
            Sensitivity = ClampFinite(Sensitivity, MinSensitivity, MaxSensitivity, 1f),
            Opacity = ClampFinite(Opacity, MinOpacity, MaxOpacity, 0.7f),
            Scale = ClampFinite(Scale, MinScale, MaxScale, 1f),
            Haptics = Haptics,
            WheelLockDegrees = ClampFinite(WheelLockDegrees, 90f, 900f, 450f),
            WheelReturnTimeConstant = ClampFinite(WheelReturnTimeConstant, 0.05f, 3f, 0.28f),
            TiltFilterTimeConstant = ClampFinite(TiltFilterTimeConstant, 0.01f, 1f, 0.09f),
            TiltDeadzoneDegrees = ClampFinite(TiltDeadzoneDegrees, 0f, 25f, 3.5f),
            TiltMaxDegrees = ClampFinite(TiltMaxDegrees, 8f, 70f, 26f),
            PedalDeadzone = ClampFinite(PedalDeadzone, 0f, 0.4f, 0.03f),
            PedalCurveExponent = ClampFinite(PedalCurveExponent, 0.4f, 3f, 1.35f),
        };
        if (config.TiltMaxDegrees <= config.TiltDeadzoneDegrees) {
            config.TiltMaxDegrees = config.TiltDeadzoneDegrees + 8f;
        }
        return config;
    }

    /// <summary>Maps the <c>g_touch_steer</c> cvar text to a mode (unknown values fall back to buttons).</summary>
    public static TouchSteerMode ParseSteerMode(string? value) => value?.Trim().ToLowerInvariant() switch {
        "wheel" or "steering_wheel" => TouchSteerMode.Wheel,
        "tilt" or "gravity" => TouchSteerMode.Tilt,
        _ => TouchSteerMode.Buttons,
    };

    /// <summary>
    /// Maps the <c>g_touch_pedal</c> cvar text to a mode. Only an explicit <c>slider</c> selects the
    /// analog finger-position model; empty/unknown values use the keyboard-like hold buttons.
    /// </summary>
    public static TouchPedalMode ParsePedalMode(string? value) => value?.Trim().ToLowerInvariant() switch {
        "slider" or "analog" => TouchPedalMode.Slider,
        _ => TouchPedalMode.Buttons,
    };

    /// <summary>cvar spelling of a steering mode.</summary>
    public static string SteerModeValue(TouchSteerMode mode) => mode switch {
        TouchSteerMode.Wheel => "wheel",
        TouchSteerMode.Tilt => "tilt",
        _ => "buttons",
    };

    /// <summary>cvar spelling of a pedal mode.</summary>
    public static string PedalModeValue(TouchPedalMode mode) => mode == TouchPedalMode.Buttons ? "buttons" : "slider";

    /// <summary>Builds a clamped config from raw cvar values (missing/NaN values keep the defaults).</summary>
    public static TouchInputConfig FromCvarValues(
        string? steerMode,
        string? pedalMode,
        float sensitivity,
        float opacity,
        float scale,
        bool haptics) {
        return new TouchInputConfig {
            SteerMode = ParseSteerMode(steerMode),
            PedalMode = ParsePedalMode(pedalMode),
            Sensitivity = sensitivity,
            Opacity = opacity,
            Scale = scale,
            Haptics = haptics,
        }.Clamped();
    }

    static float ClampFinite(float value, float min, float max, float fallback) {
        if (!float.IsFinite(value)) {
            return fallback;
        }
        return Math.Clamp(value, min, max);
    }
}
