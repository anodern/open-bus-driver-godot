using System;
using BusDriver.Core;
using BusDriver.Core.Ui.Classic;
using Godot;

namespace BusDriver.UI;

/// <summary>
/// Global interface-style switch. Modern is the default; classic selects the original-data
/// backend (docs/classic-ui-plan.md P7). The preference is the persistent <c>g_ui_style</c> cvar;
/// <c>BUSDRIVER_UI_STYLE</c> overrides it for development and headless captures.
///
/// <para>If the mounted base has no original UI scripts the switch degrades to modern instead of
/// leaving the player on an empty screen.</para>
/// </summary>
public static class UiStyle {
    public const string Cvar = "g_ui_style";
    public const string Modern = "modern";
    public const string Classic = "classic";
    public const string Env = "BUSDRIVER_UI_STYLE";

    public static bool IsClassic {
        get {
            string requested = Requested;
            return string.Equals(requested, Classic, StringComparison.OrdinalIgnoreCase) &&
                   HasClassicData;
        }
    }

    public static string Requested {
        get {
            string? env = System.Environment.GetEnvironmentVariable(Env);
            if (!string.IsNullOrWhiteSpace(env)) {
                return env.Trim();
            }

            return UiSettings.GetString(Cvar, Modern);
        }
    }

    public static bool HasClassicData => GamePaths.Vfs.Exists(ClassicUiScreens.MainMenu);

    public static bool Set(string style) {
        string normalized = string.Equals(style, Classic, StringComparison.OrdinalIgnoreCase)
            ? Classic
            : Modern;
        return UiSettings.SetString(Cvar, normalized);
    }

    public static void Toggle() {
        Set(IsClassic ? Modern : Classic);
    }
}
