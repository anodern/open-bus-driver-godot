using BusDriver.Core.Vehicle.Input;
using BusDriver.UI.Options;
using Godot;

namespace BusDriver.UI.Touch;

/// <summary>
/// Shared touch-control option rows for the Options screen and the pause menu Controls tab
/// (docs/mobile-input-design.md §9). Every change is written straight to the <c>g_touch_*</c> cvars
/// and takes effect in the running mission through <see cref="TouchControlsState"/>.
/// </summary>
public static class TouchOptionsSection {
    /// <summary>Appends the touch section to an options content column.</summary>
    public static void Add(Container parent, UiMetrics metrics) {
        parent.AddChild(OptionsRow.Section(metrics, "ui_touch_section", "TOUCH CONTROLS"));
        parent.AddChild(OptionsRow.Hint(metrics, "ui_touch_hint",
            "Touch driving controls: steering, pedals, gear strip and the vehicle-function drawer. " +
            "Changes apply immediately."));

        parent.AddChild(OptionsRow.Choice(metrics, "ui_touch_mode", "TOUCH MODE",
            new[] { "Auto", "On", "Off" }, ModeIndex(TouchControlsState.Mode), index => {
                string value = index switch { 1 => "on", 2 => "off", _ => "auto" };
                TouchControlsState.SetConfigValue(TouchInputConfig.CvarMode, value);
                UiSettings.Save();
            }));

        parent.AddChild(OptionsRow.Choice(metrics, "ui_touch_steer", "STEERING",
            new[] { "Buttons", "Wheel", "Tilt" },
            (int)TouchInputConfig.ParseSteerMode(UiSettings.GetString(TouchInputConfig.CvarSteerMode, "buttons")),
            index => {
                TouchSteerMode mode = index switch {
                    1 => TouchSteerMode.Wheel,
                    2 => TouchSteerMode.Tilt,
                    _ => TouchSteerMode.Buttons,
                };
                TouchControlsState.SetConfigValue(TouchInputConfig.CvarSteerMode,
                    TouchInputConfig.SteerModeValue(mode));
                UiSettings.Save();
            }));

        parent.AddChild(OptionsRow.Choice(metrics, "ui_touch_pedal", "PEDALS",
            new[] { "Buttons", "Slider" },
            TouchInputConfig.ParsePedalMode(UiSettings.GetString(TouchInputConfig.CvarPedalMode, "buttons")) ==
            TouchPedalMode.Slider ? 1 : 0,
            index => {
                TouchPedalMode mode = index == 1 ? TouchPedalMode.Slider : TouchPedalMode.Buttons;
                TouchControlsState.SetConfigValue(TouchInputConfig.CvarPedalMode,
                    TouchInputConfig.PedalModeValue(mode));
                UiSettings.Save();
            }));

        parent.AddChild(OptionsRow.Slider(metrics, "ui_touch_sensitivity", "SENSITIVITY",
            TouchInputConfig.MinSensitivity, TouchInputConfig.MaxSensitivity, 0.05d,
            UiSettings.GetFloat(TouchInputConfig.CvarSensitivity, 1f), value => {
                TouchControlsState.SetConfigValue(TouchInputConfig.CvarSensitivity,
                    ((float)value).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture));
            }, value => $"{value:0.00}×", _ => UiSettings.Save()));

        parent.AddChild(OptionsRow.Slider(metrics, "ui_touch_opacity", "OPACITY",
            TouchInputConfig.MinOpacity, TouchInputConfig.MaxOpacity, 0.05d,
            UiSettings.GetFloat(TouchInputConfig.CvarOpacity, 0.7f), value => {
                TouchControlsState.SetConfigValue(TouchInputConfig.CvarOpacity,
                    ((float)value).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture));
            }, value => $"{value * 100d:0}%", _ => UiSettings.Save()));

        parent.AddChild(OptionsRow.Slider(metrics, "ui_touch_scale", "SIZE",
            TouchInputConfig.MinScale, TouchInputConfig.MaxScale, 0.05d,
            UiSettings.GetFloat(TouchInputConfig.CvarScale, 1f), value => {
                TouchControlsState.SetConfigValue(TouchInputConfig.CvarScale,
                    ((float)value).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture));
            }, value => $"{value:0.00}×", _ => UiSettings.Save()));

        parent.AddChild(OptionsRow.Toggle(metrics, "ui_touch_haptics", "VIBRATION",
            UiSettings.GetBool(TouchInputConfig.CvarHaptics, true), value => {
                TouchControlsState.SetConfigValue(TouchInputConfig.CvarHaptics, value ? "1" : "0");
                UiSettings.Save();
            }));
    }

    static int ModeIndex(string mode) => mode switch {
        "on" => 1,
        "off" => 2,
        _ => 0,
    };
}
