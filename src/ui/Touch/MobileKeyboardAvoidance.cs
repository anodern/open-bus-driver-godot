using System;
using Godot;

namespace BusDriver.UI.Touch;

/// <summary>
/// Soft-keyboard avoidance for the mission-result / high-score name entry on phones
/// (docs/mobile-input-design.md §4.2). Android/iOS report the on-screen keyboard height; the input
/// container is lifted by half that height so the focused <see cref="LineEdit"/> stays visible.
/// Desktop and headless return zero and the container is left untouched.
/// </summary>
public static class MobileKeyboardAvoidance {
    /// <summary>Current on-screen keyboard height in pixels (0 when hidden/unsupported).</summary>
    public static float KeyboardHeightPixels() {
        try {
            int height = DisplayServer.VirtualKeyboardGetHeight();
            return height > 0 ? height : 0f;
        } catch (Exception) {
            return 0f;
        }
    }

    /// <summary>
    /// Shifts <paramref name="container"/> up while its <paramref name="field"/> has focus and the
    /// soft keyboard is visible. <paramref name="baselineY"/> is the container's resting offset.
    /// </summary>
    public static void Apply(Control? container, LineEdit? field, float baselineY = 0f) {
        if (container == null || !GodotObject.IsInstanceValid(container)) {
            return;
        }
        float offset = field != null && GodotObject.IsInstanceValid(field) && field.HasFocus()
            ? KeyboardHeightPixels() * 0.5f
            : 0f;
        float target = baselineY - offset;
        if (Mathf.Abs(container.Position.Y - target) < 0.5f) {
            return;
        }
        container.Position = new Vector2(container.Position.X, target);
    }
}
