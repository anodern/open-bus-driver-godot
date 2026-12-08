using System;

namespace BusDriver.Core.Vehicle.Input;

/// <summary>
/// Gravity/tilt steering: projects the device gravity vector to a roll angle, low-pass filters it,
/// applies a calibrated zero, a dead zone and a non-linear response, and produces the normalized
/// steering axis.
///
/// <para>Holding the phone like a steering wheel rotates gravity in the screen plane; the roll angle
/// is derived from the device x axis and the remaining in-plane magnitude, so tilting the phone
/// forwards/backwards does not steer. The first non-degenerate sample (or an explicit
/// <see cref="Calibrate"/>) becomes the zero point, and <see cref="AxisSign"/> flips the direction
/// for reverse landscape. Pure logic: the Godot layer passes <c>Input.GetGravity()</c> and the
/// display orientation sign.</para>
/// </summary>
public sealed class TouchTiltSteeringMath {
    readonly float _deadzoneDegrees;
    readonly float _maxDegrees;
    readonly float _filterTimeConstant;

    float _zeroDegrees;
    float _filteredDegrees;
    bool _hasZero;
    bool _hasSample;

    /// <summary>Creates a filter with the documented dead zone / full-lock angle.</summary>
    public TouchTiltSteeringMath(float deadzoneDegrees = 3.5f, float maxDegrees = 26f,
                                 float filterTimeConstant = 0.09f, float axisSign = 1f) {
        _deadzoneDegrees = Math.Clamp(float.IsFinite(deadzoneDegrees) ? deadzoneDegrees : 3.5f, 0f, 25f);
        _maxDegrees = Math.Clamp(float.IsFinite(maxDegrees) ? maxDegrees : 26f, 8f, 70f);
        if (_maxDegrees <= _deadzoneDegrees) {
            _maxDegrees = _deadzoneDegrees + 8f;
        }
        _filterTimeConstant = Math.Clamp(
            float.IsFinite(filterTimeConstant) ? filterTimeConstant : 0.09f, 0.01f, 1f);
        AxisSign = float.IsFinite(axisSign) && axisSign < 0f ? -1f : 1f;
    }

    /// <summary>+1 for normal landscape, −1 for reverse landscape (see <see cref="SetAxisSign"/>).</summary>
    public float AxisSign { get; private set; }

    /// <summary>Filtered, calibrated tilt angle in degrees (positive = steer right).</summary>
    public float AngleDegrees => _filteredDegrees;

    /// <summary>Zero point captured by calibration, in degrees.</summary>
    public float ZeroDegrees => _zeroDegrees;

    /// <summary>True once a zero point is available.</summary>
    public bool HasCalibration => _hasZero;

    /// <summary>True when the latest gravity sample had a usable magnitude.</summary>
    public bool HasSignal => _hasSample;

    /// <summary>Normalized steering axis in [-1, 1], positive = right.</summary>
    public float Steer { get; private set; }

    /// <summary>Sets the landscape orientation sign (+1 normal, −1 reverse).</summary>
    public void SetAxisSign(float sign) => AxisSign = float.IsFinite(sign) && sign < 0f ? -1f : 1f;

    /// <summary>
    /// Captures the current device gravity as the new straight-ahead zero. Returns false when the
    /// sample is degenerate (free fall / sensor not ready).
    /// </summary>
    public bool Calibrate(float gravityX, float gravityY, float gravityZ) {
        if (!TryRollDegrees(gravityX, gravityY, gravityZ, out float roll)) {
            return false;
        }
        _zeroDegrees = roll;
        _filteredDegrees = 0f;
        Steer = 0f;
        _hasZero = true;
        _hasSample = true;
        return true;
    }

    /// <summary>Clears calibration; the next sample becomes the zero point.</summary>
    public void ResetCalibration() {
        _hasZero = false;
        _filteredDegrees = 0f;
        Steer = 0f;
    }

    /// <summary>
    /// Feeds one device gravity sample and advances the low-pass filter. On the very first usable
    /// sample the current attitude becomes the zero point, so starting the game with the phone
    /// already tilted does not steer the bus by itself.
    /// </summary>
    public float Update(float gravityX, float gravityY, float gravityZ, float deltaSeconds,
                        float axisSign = 0f) {
        if (axisSign != 0f) {
            SetAxisSign(axisSign);
        }
        if (!TryRollDegrees(gravityX, gravityY, gravityZ, out float roll)) {
            _hasSample = false;
            return Steer;
        }
        _hasSample = true;
        if (!_hasZero) {
            _zeroDegrees = roll;
            _hasZero = true;
        }

        float relative = RollDifference(roll, _zeroDegrees) * AxisSign;
        float alpha = deltaSeconds <= 0f
            ? 1f
            : 1f - MathF.Exp(-deltaSeconds / _filterTimeConstant);
        _filteredDegrees += (relative - _filteredDegrees) * alpha;
        if (Math.Abs(_filteredDegrees) < 0.01f) {
            _filteredDegrees = 0f;
        }
        Steer = MapAngle(_filteredDegrees);
        return Steer;
    }

    /// <summary>Maps a calibrated tilt angle to the steering axis (exposed for tests).</summary>
    public float MapAngle(float angleDegrees) {
        float magnitude = Math.Abs(angleDegrees);
        if (magnitude <= _deadzoneDegrees) {
            return 0f;
        }
        float normalized = (magnitude - _deadzoneDegrees) / Math.Max(_maxDegrees - _deadzoneDegrees, 1e-3f);
        // Mild curve: fine corrections near straight ahead, full lock at the outer angle.
        normalized = MathF.Pow(Math.Clamp(normalized, 0f, 1f), 1.15f);
        return angleDegrees < 0f ? -normalized : normalized;
    }

    /// <summary>Roll angle of the device around the screen normal, in degrees.</summary>
    public static bool TryRollDegrees(float gravityX, float gravityY, float gravityZ, out float degrees) {
        degrees = 0f;
        float magnitude = MathF.Sqrt(gravityX * gravityX + gravityY * gravityY + gravityZ * gravityZ);
        if (!float.IsFinite(magnitude) || magnitude < 2f) {
            return false;
        }
        float inPlane = MathF.Sqrt(gravityY * gravityY + gravityZ * gravityZ);
        degrees = MathF.Atan2(gravityX, inPlane) * (180f / MathF.PI);
        return true;
    }

    static float RollDifference(float a, float b) {
        float difference = a - b;
        while (difference > 180f) {
            difference -= 360f;
        }
        while (difference < -180f) {
            difference += 360f;
        }
        return difference;
    }
}
