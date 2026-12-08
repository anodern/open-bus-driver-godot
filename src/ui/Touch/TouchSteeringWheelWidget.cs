using System;
using BusDriver.Core.Vehicle.Input;
using Godot;

namespace BusDriver.UI.Touch;

/// <summary>
/// Vector-drawn virtual steering wheel (docs/mobile-input-design.md §6.2.1). Drag deltas around the
/// widget centre are converted to the wheel integrator's angular input; the drawn wheel rotates to
/// the current angle so the player sees the same multi-turn position the physics uses.
/// </summary>
public partial class TouchSteeringWheelWidget : TouchWidgetBase {
    Vector2 _lastPosition;
    float _visualAngleDegrees;

    /// <summary>Receives the angular drag delta in radians (screen clockwise = right).</summary>
    public Action<float>? WheelDragged;

    /// <summary>Raised on press (true) and release/cancel (false).</summary>
    public Action<bool>? SteeringTouched;

    /// <summary>Current drawn wheel angle in degrees (positive = right).</summary>
    public float VisualAngleDegrees {
        get => _visualAngleDegrees;
        set {
            if (Mathf.Abs(_visualAngleDegrees - value) < 0.05f) {
                return;
            }
            _visualAngleDegrees = value;
            QueueRedraw();
        }
    }

    protected override void OnTouchPressed(Vector2 position) {
        _lastPosition = position;
        SteeringTouched?.Invoke(true);
        TouchFeedback.Pulse(8, 0.25f);
        QueueRedraw();
    }

    protected override void OnTouchMoved(Vector2 position, Vector2 relative) {
        Vector2 center = Size * 0.5f;
        float delta = TouchSteeringWheelMath.AngleDeltaRadians(
            _lastPosition.X, _lastPosition.Y, position.X, position.Y, center.X, center.Y);
        _lastPosition = position;
        if (Mathf.Abs(delta) < 1e-5f) {
            return;
        }
        WheelDragged?.Invoke(delta);
    }

    protected override void OnTouchReleased(Vector2 position) {
        SteeringTouched?.Invoke(false);
    }

    protected override void OnTouchCancelled() {
        SteeringTouched?.Invoke(false);
    }

    public override void _Draw() {
        float alpha = Mathf.Clamp(WidgetOpacity, 0.25f, 1f);
        Vector2 center = Size * 0.5f;
        float radius = Mathf.Min(Size.X, Size.Y) * 0.46f;
        float rim = Mathf.Max(4f, radius * 0.13f);
        bool held = IsCaptured;

        DrawCircle(center, radius + rim * 0.45f, UiPalette.WithAlpha(new Color(0f, 0f, 0f, 0.35f), alpha));
        DrawArc(center, radius, 0f, Mathf.Tau, 72,
            UiPalette.WithAlpha(UiPalette.SurfacePanel, 0.82f * alpha), rim, true);
        DrawArc(center, radius + rim * 0.5f, 0f, Mathf.Tau, 72,
            UiPalette.WithAlpha(held ? UiPalette.Accent : UiPalette.BorderStrong, (held ? 0.95f : 0.65f) * alpha),
            Mathf.Max(1f, rim * 0.18f), true);

        float angle = Mathf.DegToRad(_visualAngleDegrees);
        // Three spokes at 90° apart, with the top spoke marking "straight".
        for (int i = 0; i < 3; i++) {
            float spoke = angle + i * Mathf.Tau / 3f;
            var direction = new Vector2(Mathf.Sin(spoke), -Mathf.Cos(spoke));
            DrawLine(center + direction * radius * 0.32f, center + direction * radius * 0.86f,
                UiPalette.WithAlpha(UiPalette.TextSecondary, 0.75f * alpha), Mathf.Max(2f, radius * 0.07f), true);
        }
        DrawCircle(center, radius * 0.28f,
            UiPalette.WithAlpha(held ? UiPalette.Accent : UiPalette.SurfaceInset, 0.9f * alpha));
        DrawCircle(center, radius * 0.11f, UiPalette.WithAlpha(UiPalette.BorderStrong, 0.9f * alpha));

        var top = center + new Vector2(Mathf.Sin(angle), -Mathf.Cos(angle)) * radius * 0.7f;
        DrawCircle(top, Mathf.Max(3f, radius * 0.08f),
            UiPalette.WithAlpha(held ? UiPalette.AccentStrong : UiPalette.TextPrimary, 0.9f * alpha));
    }
}
