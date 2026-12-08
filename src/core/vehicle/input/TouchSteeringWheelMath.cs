using System;

namespace BusDriver.Core.Vehicle.Input;

/// <summary>
/// Virtual steering-wheel integrator: multi-turn angle state, lock limits and released-wheel
/// follow / self-centring.
///
/// <para>The widget feeds angular drag deltas (radians around the wheel centre); this class keeps
/// the absolute wheel angle, clamps it to the configured lock, and exposes the normalized steering
/// axis for <c>VehicleInputState.Steer</c>. When the player lets go, the angle follows the vehicle's
/// actual steering position (visual feedback loop) if one is supplied, otherwise it eases back to
/// centre. Pure logic, so the smoke tool can verify the integration and limits without Godot.</para>
/// </summary>
public sealed class TouchSteeringWheelMath {
    readonly float _lockDegrees;
    readonly float _returnTimeConstant;
    bool _touched;

    /// <summary>Creates a wheel with a lock (degrees to one side) and a released return time constant.</summary>
    public TouchSteeringWheelMath(float lockDegrees = 450f, float returnTimeConstant = 0.28f) {
        _lockDegrees = Math.Clamp(float.IsFinite(lockDegrees) ? lockDegrees : 450f, 90f, 900f);
        _returnTimeConstant = Math.Clamp(
            float.IsFinite(returnTimeConstant) ? returnTimeConstant : 0.28f, 0.02f, 3f);
    }

    /// <summary>Wheel lock in degrees to one side.</summary>
    public float LockDegrees => _lockDegrees;

    /// <summary>Current wheel angle in degrees, positive = right.</summary>
    public float AngleDegrees { get; private set; }

    /// <summary>True while a finger owns the wheel.</summary>
    public bool IsTouched => _touched;

    /// <summary>Normalized steering axis in [-1, 1], positive = right.</summary>
    public float Steer => Math.Clamp(AngleDegrees / _lockDegrees, -1f, 1f);

    /// <summary>Begins a touch gesture (resets nothing; the wheel keeps its angle).</summary>
    public void BeginTouch() => _touched = true;

    /// <summary>Ends a touch gesture; <see cref="UpdateReleased"/> now drives the wheel.</summary>
    public void EndTouch() => _touched = false;

    /// <summary>
    /// Adds a drag delta. <paramref name="deltaRadians"/> is the angular change of the finger
    /// around the wheel centre in screen space (y down), so a clockwise drag is a right turn.
    /// <paramref name="sensitivity"/> scales the movement (0.5 … 2.0).
    /// </summary>
    public float AddDrag(float deltaRadians, float sensitivity = 1f) {
        if (!float.IsFinite(deltaRadians)) {
            return Steer;
        }
        float gain = float.IsFinite(sensitivity) ? Math.Clamp(sensitivity, 0.1f, 4f) : 1f;
        float deltaDegrees = deltaRadians * (180f / MathF.PI) * gain;
        SetAngle(AngleDegrees + deltaDegrees);
        return Steer;
    }

    /// <summary>Adds a raw angle delta in degrees (tests / non-circular gestures).</summary>
    public float AddAngleDegrees(float deltaDegrees) {
        if (float.IsFinite(deltaDegrees)) {
            SetAngle(AngleDegrees + deltaDegrees);
        }
        return Steer;
    }

    /// <summary>
    /// Updates the wheel while released. With <paramref name="vehicleSteer"/> supplied the wheel
    /// mirrors the actual (speed-limited) steering position, which gives the player a true visual
    /// feedback loop; without it the wheel eases to straight ahead.
    /// </summary>
    public float UpdateReleased(float deltaSeconds, float? vehicleSteer = null) {
        if (_touched || deltaSeconds <= 0f) {
            return Steer;
        }
        float target = Math.Clamp(vehicleSteer ?? 0f, -1f, 1f) * _lockDegrees;
        float alpha = 1f - MathF.Exp(-deltaSeconds / _returnTimeConstant);
        float next = AngleDegrees + (target - AngleDegrees) * alpha;
        if (Math.Abs(next - target) < 0.05f) {
            next = target;
        }
        AngleDegrees = Math.Clamp(next, -_lockDegrees, _lockDegrees);
        return Steer;
    }

    /// <summary>Sets the normalized steering axis directly (clamped).</summary>
    public void SetSteer(float steer) => AngleDegrees = Math.Clamp(float.IsFinite(steer) ? steer : 0f, -1f, 1f) * _lockDegrees;

    /// <summary>Centres the wheel and releases it.</summary>
    public void Reset() {
        AngleDegrees = 0f;
        _touched = false;
    }

    void SetAngle(float degrees) {
        if (!float.IsFinite(degrees)) {
            return;
        }
        AngleDegrees = Math.Clamp(degrees, -_lockDegrees, _lockDegrees);
    }

    /// <summary>
    /// Converts two finger positions around a centre into the shortest angular delta in radians
    /// (screen coordinates, y down). Returns 0 for a degenerate centre/zero-length vector.
    /// </summary>
    public static float AngleDeltaRadians(
        float previousX, float previousY, float currentX, float currentY, float centerX, float centerY) {
        float px = previousX - centerX;
        float py = previousY - centerY;
        float cx = currentX - centerX;
        float cy = currentY - centerY;
        if (px * px + py * py < 1e-6f || cx * cx + cy * cy < 1e-6f) {
            return 0f;
        }
        float delta = MathF.Atan2(cy, cx) - MathF.Atan2(py, px);
        while (delta > MathF.PI) {
            delta -= MathF.Tau;
        }
        while (delta < -MathF.PI) {
            delta += MathF.Tau;
        }
        return delta;
    }
}
