using System;
using System.Collections.Generic;
using System.IO;

namespace BusDriver.Core.Vfs;

/// <summary>
/// Machine-local ETS2 mount settings read from <c>ets2.local.cfg</c> (git-ignored).
/// <para>
/// The Godot editor is usually started from the desktop or the project manager, so the shell
/// environment variables (<c>BUS_DRIVER_ETS2</c>, <c>BUS_DRIVER_ETS2_EXTRA</c>, …) that normally select
/// an ETS2 install are <b>not</b> inherited by the editor process. Pressing <c>F6</c> on a scene then
/// mounts Bus Driver data only and every ETS2 scene skips itself. This file lets a developer pin the
/// install once so editor runs behave like the shell-driven runs, without touching the repository.
/// </para>
/// <para>
/// <see cref="GameBootstrap"/> also reads the file from the executable directory, the current working
/// directory and the Godot user-data directory, so an exported build can be configured by dropping
/// <c>ets2.local.cfg</c> next to <c>Bus Driver.exe</c>.
/// </para>
/// <para>
/// Accepted keys (case-insensitive, <c>#</c>/<c>;</c> start a comment, quotes are stripped):
/// </para>
/// <list type="bullet">
/// <item><c>install</c> — ETS2 install root mounted <b>instead of</b> the Bus Driver base (same as <c>BUS_DRIVER_ETS2</c>).</item>
/// <item><c>extra</c> — ETS2 install root mounted <b>additively</b> below the Bus Driver base (same as <c>BUS_DRIVER_ETS2_EXTRA</c>); implies <c>mode=extra</c> when <c>mode</c> is omitted.</item>
/// <item><c>mode</c> — <c>replace</c> (default) or <c>extra</c> (same as <c>BUS_DRIVER_ETS2_MODE</c>).</item>
/// <item><c>dlc</c> — <c>all</c> (default), <c>none</c>, or comma/semicolon separated stems like <c>bus,iceland</c> (same as <c>BUS_DRIVER_ETS2_DLC</c>).</item>
/// <item><c>base</c> — Bus Driver base path/directory/archive override (same as <c>BUS_DRIVER_BASE</c>).</item>
/// </list>
/// <para>
/// Precedence is always: process environment variable &gt; <c>GameBootstrap</c> inspector export &gt; this
/// file. The file is only a fallback, so an explicit exported run is never overridden.
/// </para>
/// </summary>
public sealed class Ets2LocalConfig {
    /// <summary>File name looked up in the project root (<c>res://ets2.local.cfg</c>).</summary>
    public const string FileName = "ets2.local.cfg";

    /// <summary>ETS2 install root to mount instead of the Bus Driver base layers.</summary>
    public string? Install { get; private init; }

    /// <summary>ETS2 install root to append below the Bus Driver base layers.</summary>
    public string? Extra { get; private init; }

    /// <summary><c>replace</c> or <c>extra</c>; derived to <c>extra</c> when only <see cref="Extra"/> is set.</summary>
    public string? Mode { get; private init; }

    /// <summary>DLC selection: <c>all</c>, <c>none</c>, or a stem list.</summary>
    public string? Dlc { get; private init; }

    /// <summary>Bus Driver base override.</summary>
    public string? Base { get; private init; }

    /// <summary>Absolute path the settings were read from (for diagnostics), or null.</summary>
    public string? SourcePath { get; private init; }

    /// <summary>
    /// Reads and validates <paramref name="path"/>. Returns null when the file does not exist (the
    /// normal case for a fresh clone). Problems are reported through <paramref name="warnings"/>
    /// rather than exceptions: a stale path still yields a config so the mount layer can produce its
    /// own diagnostics.
    /// </summary>
    public static Ets2LocalConfig? Load(string path, List<string> warnings) {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(warnings);

        string fullPath;
        try {
            fullPath = Path.GetFullPath(path);
        } catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException) {
            warnings.Add($"{FileName}: ignored invalid path '{path}' ({exception.GetType().Name}).");
            return null;
        }

        if (!File.Exists(fullPath)) {
            return null;
        }

        Ets2LocalConfig? config;
        try {
            config = Parse(File.ReadLines(fullPath), fullPath, warnings);
        } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
            warnings.Add($"{FileName}: could not read '{fullPath}' ({exception.Message}).");
            return null;
        }

        if (config == null) {
            return null;
        }

        ValidateInstall(config.Install, "install", fullPath, warnings);
        ValidateInstall(config.Extra, "extra", fullPath, warnings);
        if (!string.IsNullOrWhiteSpace(config.Base) && !Directory.Exists(config.Base) && !File.Exists(config.Base)) {
            warnings.Add($"{FileName}: base='{config.Base}' does not exist (line ignored value is still applied).");
        }
        return config;
    }

    /// <summary>
    /// Parses the key/value body. Exposed for tests so the grammar can be verified without touching the
    /// file system.
    /// </summary>
    public static Ets2LocalConfig? Parse(IEnumerable<string> lines, string? sourcePath, List<string> warnings) {
        ArgumentNullException.ThrowIfNull(lines);
        ArgumentNullException.ThrowIfNull(warnings);

        string? install = null;
        string? extra = null;
        string? mode = null;
        string? dlc = null;
        string? basePath = null;
        bool anyValue = false;
        int lineNumber = 0;

        foreach (string rawLine in lines) {
            lineNumber++;
            string line = rawLine.Trim();
            if (line.Length == 0 || line[0] == '#' || line[0] == ';') {
                continue;
            }

            int separator = line.IndexOf('=');
            if (separator < 0) {
                separator = line.IndexOf(':');
            }
            if (separator <= 0) {
                warnings.Add($"{FileName}:{lineNumber}: expected 'key = value', got '{line}'.");
                continue;
            }

            string key = line[..separator].Trim().ToLowerInvariant();
            string value = StripQuotes(line[(separator + 1)..].Trim());
            if (value.Length == 0) {
                warnings.Add($"{FileName}:{lineNumber}: '{key}' has an empty value; ignored.");
                continue;
            }

            switch (key) {
                case "install":
                case "ets2":
                case "root": {
                    install = value;
                    anyValue = true;
                    break;
                }
                case "extra":
                case "ets2_extra":
                case "additive": {
                    extra = value;
                    anyValue = true;
                    break;
                }
                case "mode": {
                    string normalized = value.ToLowerInvariant();
                    if (normalized is not ("replace" or "extra" or "additive" or "layers")) {
                        warnings.Add($"{FileName}:{lineNumber}: unknown mode '{value}' (expected replace or extra).");
                        break;
                    }
                    mode = normalized;
                    anyValue = true;
                    break;
                }
                case "dlc": {
                    dlc = value;
                    anyValue = true;
                    break;
                }
                case "base": {
                    basePath = value;
                    anyValue = true;
                    break;
                }
                default: {
                    warnings.Add($"{FileName}:{lineNumber}: unknown key '{key}' (expected install, extra, mode, dlc or base).");
                    break;
                }
            }
        }

        if (!anyValue) {
            return null;
        }

        if (install != null && extra != null) {
            warnings.Add(
                $"{FileName}: both 'install' and 'extra' are set; 'extra' (additive) wins. " +
                "Remove one of the two lines to silence this warning.");
            install = null;
        }

        // A lone `extra=` is the common case for the drivable-coach mod: derive the additive mode so the
        // file stays a single line. An explicit mode= still wins.
        if (extra != null && mode == null) {
            mode = "extra";
        }

        return new Ets2LocalConfig {
            Install = install,
            Extra = extra,
            Mode = mode,
            Dlc = dlc,
            Base = basePath,
            SourcePath = sourcePath,
        };
    }

    static string StripQuotes(string value) {
        if (value.Length >= 2) {
            char first = value[0];
            char last = value[^1];
            if ((first == '"' && last == '"') || (first == '\'' && last == '\'')) {
                return value[1..^1].Trim();
            }
        }
        return value;
    }

    static void ValidateInstall(string? path, string key, string sourcePath, List<string> warnings) {
        if (string.IsNullOrWhiteSpace(path)) {
            return;
        }
        if (!Directory.Exists(path)) {
            warnings.Add($"{FileName}: {key}='{path}' is not an existing directory.");
            return;
        }
        if (!File.Exists(Path.Combine(path, "base.scs")) || !File.Exists(Path.Combine(path, "def.scs"))) {
            warnings.Add(
                $"{FileName}: {key}='{path}' does not look like an ETS2 install " +
                "(base.scs and def.scs are required).");
        }
    }
}
