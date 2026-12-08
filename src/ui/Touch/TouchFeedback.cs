using System;
using Godot;

namespace BusDriver.UI.Touch;

/// <summary>
/// Low-amplitude haptic feedback for the touch driving controls (docs/mobile-input-design.md §4.2).
/// Never throws: desktops and headless servers simply have no vibration motor. The overlay sets
/// <see cref="Enabled"/> from <c>g_touch_haptics</c>.
/// </summary>
public static class TouchFeedback {
    /// <summary>Global gate from the <c>g_touch_haptics</c> cvar.</summary>
    public static bool Enabled { get; set; } = true;

    static long s_lastPulseMs;

    /// <summary>Short confirmation pulse for a button/gear/state action.</summary>
    public static void Pulse(int durationMs = 12, float amplitude = 0.35f) {
        if (!Enabled || durationMs <= 0) {
            return;
        }
        long now = (long)Time.GetTicksMsec();
        if (now - s_lastPulseMs < 35) {
            // Do not machine-gun the motor when a drawer slides over several cells.
            return;
        }
        s_lastPulseMs = now;
        try {
            Input.VibrateHandheld(durationMs, Mathf.Clamp(amplitude, 0f, 1f));
        } catch (Exception) {
            // No vibration motor (desktop / headless).
        }
    }
}
