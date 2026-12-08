using System;
using BusDriver.Core.Terminal;
using BusDriver.Core.Vehicle.Input;
using Godot;

namespace BusDriver.UI.Touch;

/// <summary>
/// Single authority for "is the mobile touch layout active" (docs/mobile-input-design.md §9).
///
/// <para>Mode comes from the <c>g_touch_mode</c> cvar: <c>on</c> forces the touch controls (useful on
/// desktop with <c>emulate_touch_from_mouse</c>), <c>off</c> disables them, and <c>auto</c> enables
/// them when the display server reports a touchscreen / the build is mobile. All other
/// <c>g_touch_*</c> values are read here into an immutable <see cref="TouchInputConfig"/> so the
/// overlay and the input source share one parsed copy.</para>
///
/// <para>Changes to any <c>g_touch_*</c> cvar (console, options page) raise <see cref="Changed"/> so
/// the live overlay re-lays out / re-binds without reloading the mission.</para>
/// </summary>
public static class TouchControlsState {
    /// <summary>Environment override for preview/self-test scenes (same values as the cvar).</summary>
    public static string? ModeOverride;

    static bool s_active;
    static bool s_subscribed;
    static ConsoleCvarStore? s_store;
    static string s_mode = "auto";

    /// <summary>Raised when the active state or any touch setting changed.</summary>
    public static event Action? Changed;

    /// <summary>Raw <c>g_touch_mode</c> value in effect (<c>auto</c>/<c>on</c>/<c>off</c>).</summary>
    public static string Mode => s_mode;

    /// <summary>True when the touch driving layout is active.</summary>
    public static bool Active => s_active;

    /// <summary>True when the device exposes a touchscreen (or the build is mobile).</summary>
    public static bool TouchscreenAvailable {
        get {
            try {
                if (DisplayServer.IsTouchscreenAvailable()) {
                    return true;
                }
            } catch (Exception) {
                // Display server not available yet (headless startup).
            }
            return OS.HasFeature("mobile") || OS.HasFeature("android") || OS.HasFeature("ios");
        }
    }

    /// <summary>Re-evaluates the mode and raises <see cref="Changed"/> when the active state flipped.</summary>
    public static void Refresh() {
        EnsureSubscribed();
        string? environmentMode = System.Environment.GetEnvironmentVariable("BUSDRIVER_TOUCH_MODE");
        string mode = NormalizeMode(environmentMode ?? ModeOverride ??
                                    UiSettings.GetString(TouchInputConfig.CvarMode, "auto"));
        bool active = mode switch {
            "on" => true,
            "off" => false,
            _ => TouchscreenAvailable,
        };
        bool modeChanged = !string.Equals(mode, s_mode, StringComparison.Ordinal);
        bool activeChanged = active != s_active;
        s_mode = mode;
        s_active = active;
        if (modeChanged || activeChanged) {
            Changed?.Invoke();
        }
    }

    /// <summary>Forces the active flag for preview scenes / tests without touching the cvar store.</summary>
    public static void SetOverride(string? mode) {
        ModeOverride = mode;
        Refresh();
    }

    /// <summary>Reads the current <c>g_touch_*</c> cvars into a clamped config.</summary>
    public static TouchInputConfig LoadConfig() {
        return TouchInputConfig.FromCvarValues(
            UiSettings.GetString(TouchInputConfig.CvarSteerMode, "buttons"),
            UiSettings.GetString(TouchInputConfig.CvarPedalMode, "buttons"),
            UiSettings.GetFloat(TouchInputConfig.CvarSensitivity, 1f),
            UiSettings.GetFloat(TouchInputConfig.CvarOpacity, 0.7f),
            UiSettings.GetFloat(TouchInputConfig.CvarScale, 1f),
            UiSettings.GetBool(TouchInputConfig.CvarHaptics, true));
    }

    /// <summary>Writes one touch cvar and forces a refresh (options page / console helpers).</summary>
    public static bool SetConfigValue(string cvar, string value) {
        bool ok = UiSettings.SetString(cvar, value);
        Refresh();
        return ok;
    }

    static void EnsureSubscribed() {
        if (s_subscribed) {
            return;
        }
        try {
            DebugConsole? console = DebugConsole.Instance;
            ConsoleCvarStore? store = console != null && GodotObject.IsInstanceValid(console)
                ? console.Session?.Cvars
                : null;
            if (store == null) {
                return;
            }
            s_store = store;
            store.Changed += OnCvarChanged;
            s_subscribed = true;
        } catch (Exception) {
            // Autoload not ready yet; try again on the next Refresh.
        }
    }

    static void OnCvarChanged(ConsoleCvar cvar) {
        if (cvar?.Name == null || !cvar.Name.StartsWith("g_touch_", StringComparison.Ordinal)) {
            return;
        }
        Refresh();
    }

    static string NormalizeMode(string? mode) {
        string value = mode?.Trim().ToLowerInvariant() ?? "auto";
        return value switch {
            "on" or "1" or "true" => "on",
            "off" or "0" or "false" => "off",
            _ => "auto",
        };
    }

    /// <summary>Drops the cvar subscription (process teardown / tests).</summary>
    internal static void Shutdown() {
        if (s_store != null && s_subscribed) {
            s_store.Changed -= OnCvarChanged;
        }
        s_store = null;
        s_subscribed = false;
        s_active = false;
        s_mode = "auto";
        ModeOverride = null;
    }
}
