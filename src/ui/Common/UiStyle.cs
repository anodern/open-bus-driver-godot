using System;
using System.IO;
using BusDriver.Core;
using BusDriver.Core.Ui.Classic;
using Godot;

namespace BusDriver.UI;

/// <summary>
/// Global interface-style switch. Classic (the original SII screens) is the default; the modern
/// backend is opt-in so the shipped game ships the original front end (docs/classic-ui-plan.md P7).
///
/// <para>Resolution order:</para>
/// <list type="number">
/// <item><c>BUSDRIVER_UI_STYLE</c> (development/headless override);</item>
/// <item><c>ui.local.cfg</c> (also <c>local.cfg</c>) — a machine-local file, git-ignored, with
/// <c>style=modern</c>; looked up in the project root, the executable directory, the current working
/// directory and <c>user://</c>;</item>
/// <item>the persistent <c>g_ui_style</c> cvar (default <c>classic</c>).</item>
/// </list>
///
/// <para>If the mounted base has no original UI scripts the switch degrades to modern instead of
/// leaving the player on an empty screen.</para>
/// </summary>
public static class UiStyle {
    public const string Cvar = "g_ui_style";
    public const string Modern = "modern";
    public const string Classic = "classic";
    public const string Env = "BUSDRIVER_UI_STYLE";

    /// <summary>Machine-local opt-in file; <c>style=modern</c> enables the modern backend.</summary>
    public const string LocalFileName = "ui.local.cfg";

    /// <summary>Accepted local file names, in lookup order.</summary>
    static readonly string[] LocalFileNames = { "ui.local.cfg", "local.cfg" };

    static bool _localLoaded;
    static string _localStyle = string.Empty;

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

            string local = LocalStyle;
            if (local.Length > 0) {
                return local;
            }

            return UiSettings.GetString(Cvar, Classic);
        }
    }

    /// <summary>Style read from the machine-local file; empty when absent or invalid.</summary>
    public static string LocalStyle {
        get {
            if (!_localLoaded) {
                _localLoaded = true;
                _localStyle = ReadLocalStyle();
            }

            return _localStyle;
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

    /// <summary>Drops the cached local-file result (tests after creating/removing the file).</summary>
    public static void ResetLocalCache() {
        _localLoaded = false;
        _localStyle = string.Empty;
    }

    static string ReadLocalStyle() {
        foreach (string directory in LocalDirectories()) {
            foreach (string name in LocalFileNames) {
                string path = Path.Combine(directory, name);
                try {
                    if (!File.Exists(path)) {
                        continue;
                    }

                    string? style = ParseStyle(File.ReadAllLines(path));
                    if (style != null) {
                        GD.Print($"[ui-style] {path}: style={style}");
                        return style;
                    }
                } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
                    GD.PushWarning($"[ui-style] could not read '{path}': {exception.Message}");
                }
            }
        }

        return string.Empty;
    }

    static string[] LocalDirectories() {
        var directories = new System.Collections.Generic.List<string>(4);
        try {
            directories.Add(ProjectSettings.GlobalizePath("res://"));
        } catch (Exception) {
            // ProjectSettings is unavailable in some tooling contexts; other roots still work.
        }

        try {
            string? executableDirectory = Path.GetDirectoryName(OS.GetExecutablePath());
            if (!string.IsNullOrEmpty(executableDirectory)) {
                directories.Add(executableDirectory);
            }
        } catch (Exception) {
            // Ignore unusual executable paths.
        }

        try {
            directories.Add(Directory.GetCurrentDirectory());
        } catch (Exception) {
            // Ignore.
        }

        try {
            directories.Add(ProjectSettings.GlobalizePath("user://"));
        } catch (Exception) {
            // Ignore.
        }

        return directories.ToArray();
    }

    /// <summary>Parses <c>style=modern</c> / <c>ui=modern</c> / a bare <c>modern</c> line.</summary>
    public static string? ParseStyle(System.Collections.Generic.IEnumerable<string> lines) {
        foreach (string rawLine in lines) {
            string line = rawLine.Trim();
            if (line.Length == 0 || line[0] == '#' || line[0] == ';') {
                continue;
            }

            string value;
            int equals = line.IndexOf('=');
            if (equals < 0) {
                value = line.Trim('"', '\'');
            } else {
                string key = line[..equals].Trim();
                if (!key.Equals("style", StringComparison.OrdinalIgnoreCase) &&
                    !key.Equals("ui", StringComparison.OrdinalIgnoreCase)) {
                    continue;
                }

                value = line[(equals + 1)..].Trim().Trim('"', '\'');
            }

            if (value.Equals(Modern, StringComparison.OrdinalIgnoreCase)) {
                return Modern;
            }

            if (value.Equals(Classic, StringComparison.OrdinalIgnoreCase)) {
                return Classic;
            }
        }

        return null;
    }
}
