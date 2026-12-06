using System.Collections.Generic;
using System.Text;
using BusDriver.Core;
using BusDriver.Core.Vfs;
using BusDriver.World;
using Godot;

namespace BusDriver;

public partial class GameBootstrap : Node {
    [Export] public string BasePathOverride = "";
    [Export] public string DataPathOverride = "";
    /// <summary>Euro Truck Simulator 2 install root to mount instead of a Bus Driver base (same as BUS_DRIVER_ETS2).</summary>
    [Export] public string Ets2InstallOverride = "";
    /// <summary>Which ETS2 DLC archives to mount: "all" (default), "none", or stems like "bus,iceland" (same as BUS_DRIVER_ETS2_DLC).</summary>
    [Export] public string Ets2DlcOverride = "";
    /// <summary>
    /// ETS2 install root mounted <b>additively</b> below the Bus Driver base layers (same as
    /// BUS_DRIVER_ETS2_EXTRA): the Bus Driver map/vehicles stay mounted while coach definitions and
    /// models resolve from ETS2. This is what the drivable-coach mod uses.
    /// </summary>
    [Export] public string Ets2ExtraOverride = "";
    /// <summary>How ETS2 is mounted: empty/"replace" (default) or "extra"/"additive" (same as BUS_DRIVER_ETS2_MODE).</summary>
    [Export] public string Ets2ModeOverride = "";

    public override void _Ready() {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        if (!string.IsNullOrWhiteSpace(DataPathOverride)) {
            GamePaths.DataPath = DataPathOverride;
        }

        // Debug/A-B switch: BUSDRIVER_GRAPHICS_PROFILE=classic runs the legacy heuristic materials.
        string? profile = System.Environment.GetEnvironmentVariable("BUSDRIVER_GRAPHICS_PROFILE");
        if (!string.IsNullOrWhiteSpace(profile) &&
            profile.Trim().Equals("classic", System.StringComparison.OrdinalIgnoreCase)) {
            GraphicsSettings.Profile = GraphicsProfile.Classic;
        }

        var baseOverride = string.IsNullOrWhiteSpace(BasePathOverride) ? null : BasePathOverride;

        // ETS2 install overrides: the mount layer resolves the whole install (base_*.scs + def.scs +
        // enabled dlc_*.scs) when it sees BUS_DRIVER_ETS2 or the inspector fields below.
        if (!string.IsNullOrWhiteSpace(Ets2InstallOverride)) {
            System.Environment.SetEnvironmentVariable(
                BusDriver.Core.Vfs.GameDataMount.Ets2InstallVariable, Ets2InstallOverride);
        }
        if (!string.IsNullOrWhiteSpace(Ets2DlcOverride)) {
            System.Environment.SetEnvironmentVariable(
                BusDriver.Core.Vfs.GameDataMount.Ets2DlcVariable, Ets2DlcOverride);
        }
        if (!string.IsNullOrWhiteSpace(Ets2ModeOverride)) {
            System.Environment.SetEnvironmentVariable(
                BusDriver.Core.Vfs.GameDataMount.Ets2ModeVariable, Ets2ModeOverride);
        }
        if (!string.IsNullOrWhiteSpace(Ets2ExtraOverride)) {
            System.Environment.SetEnvironmentVariable(
                BusDriver.Core.Vfs.GameDataMount.Ets2ExtraVariable, Ets2ExtraOverride);
            // An exported BUS_DRIVER_ETS2 would win (replace mode); the inspector field is explicit
            // intent for an additive mount, so clear the replace variable unless it was also set above.
            if (string.IsNullOrWhiteSpace(Ets2InstallOverride)) {
                System.Environment.SetEnvironmentVariable(
                    BusDriver.Core.Vfs.GameDataMount.Ets2InstallVariable, null);
            }
        }

        // Project configuration overlay: mounted read-only as the lowest-priority VFS layer. It adds
        // the data-driven powertrain profile catalog and optional vehicle-definition overlays without
        // touching base game data (see docs/electrified-powertrain-impl.md §5.8).
        if (string.IsNullOrWhiteSpace(Core.GamePaths.ConfigPathOverride)) {
            string projectConfig = ProjectSettings.GlobalizePath("res://config");
            if (!string.IsNullOrWhiteSpace(projectConfig)) {
                Core.GamePaths.ConfigPathOverride = projectConfig;
            }
        }

        // ets2.local.cfg fallback: the Godot editor does not inherit the shell environment, so a
        // developer can pin the ETS2 install in a git-ignored file and press F6 on a scene. Values are
        // applied only where the environment variable is still unset (env > inspector > file).
        string? localBase = ApplyLocalEts2Config(baseOverride);

        if (OS.HasFeature("android")) {
            // On Android this maps to Context.getExternalFilesDir(null).
            string externalFilesDir = OS.GetSystemDir(OS.SystemDir.Desktop, sharedStorage: false);
            if (System.IO.Path.IsPathFullyQualified(externalFilesDir)) {
                GamePaths.DefaultBaseSearchRoot = externalFilesDir;
            }
        }

        GamePaths.MountGameData(baseOverride ?? localBase);

        if (!GamePaths.ValidateBase(out var message)) {
            GD.PushError(message);
            GD.PushWarning(GamePaths.DefaultBaseSearchRoot is { } root
                ? $"Place base.scs in {root}."
                : "Place a base/ folder next to the executable, set BUS_DRIVER_BASE, or BasePathOverride on GameBootstrap.");
        } else {
            GD.Print(message);
        }

        // Optional positional-parity calibration: install the exact vegetation pattern table from a
        // local text file (BUSDRIVER_VEG_PATTERN_FILE). No-op by default (recreated pattern is kept).
        VegetationPatternCalibration.EnsureConfigured();

        // Same idea for the 256x256 terrain noise table dumped from the original at runtime
        // (BUSDRIVER_TERRAIN_NOISE_TABLE). No-op by default (recreated table is kept).
        TerrainNoiseCalibration.EnsureConfigured();
    }

    /// <summary>
    /// Reads <c>ets2.local.cfg</c> and fills the ETS2 mount environment variables that are still unset.
    /// Lookup order: project root (editor/F6), executable directory (exported build), current working
    /// directory, then the Godot user-data directory. Returns the Bus Driver base override declared in
    /// the file (or null).
    /// </summary>
    string? ApplyLocalEts2Config(string? baseOverride) {
        string? configPath = FindLocalConfigPath();
        if (configPath == null) {
            return null;
        }

        var warnings = new List<string>();
        Ets2LocalConfig? config = Ets2LocalConfig.Load(configPath, warnings);
        foreach (string warning in warnings) {
            GD.PushWarning("[bootstrap] " + warning);
        }
        if (config == null) {
            return null;
        }

        ApplyIfEmpty(GameDataMount.Ets2InstallVariable, config.Install);
        ApplyIfEmpty(GameDataMount.Ets2ExtraVariable, config.Extra);
        ApplyIfEmpty(GameDataMount.Ets2ModeVariable, config.Mode);
        ApplyIfEmpty(GameDataMount.Ets2DlcVariable, config.Dlc);
        ApplyIfEmpty("BUS_DRIVER_BASE", config.Base);

        GD.Print(
            $"[bootstrap] ETS2 mount from {configPath}: " +
            $"install={Show(System.Environment.GetEnvironmentVariable(GameDataMount.Ets2InstallVariable))} " +
            $"extra={Show(System.Environment.GetEnvironmentVariable(GameDataMount.Ets2ExtraVariable))} " +
            $"mode={Show(System.Environment.GetEnvironmentVariable(GameDataMount.Ets2ModeVariable))} " +
            $"dlc={Show(System.Environment.GetEnvironmentVariable(GameDataMount.Ets2DlcVariable))}");

        // The file's base only matters when neither the inspector nor the shell selected one.
        if (baseOverride != null ||
            !string.IsNullOrWhiteSpace(System.Environment.GetEnvironmentVariable("BUS_DRIVER_BASE"))) {
            return null;
        }
        return config.Base;
    }

    /// <summary>
    /// Locates <c>ets2.local.cfg</c>. In the editor <c>res://</c> is the project root; in an exported
    /// build it resolves into the PCK/exe path, so the executable directory is checked explicitly.
    /// </summary>
    static string? FindLocalConfigPath() {
        var candidates = new List<string>();
        AddCandidate(ProjectSettings.GlobalizePath("res://"));
        AddCandidate(System.AppContext.BaseDirectory);
        AddCandidate(System.Environment.CurrentDirectory);
        try {
            AddCandidate(OS.GetUserDataDir());
        } catch (Exception) {
            // User-data path unavailable: the other candidates still work.
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string candidate in candidates) {
            if (!seen.Add(candidate)) {
                continue;
            }
            try {
                if (System.IO.File.Exists(candidate)) {
                    return candidate;
                }
            } catch (Exception) {
                // Invalid path (bad characters, too long): try the next candidate.
            }
        }
        return null;

        void AddCandidate(string? directory) {
            if (string.IsNullOrWhiteSpace(directory)) {
                return;
            }
            try {
                string path = System.IO.Path.Combine(directory, Ets2LocalConfig.FileName);
                candidates.Add(System.IO.Path.GetFullPath(path));
            } catch (Exception) {
                // Ignore malformed directory values.
            }
        }
    }

    static void ApplyIfEmpty(string variable, string? value) {
        if (string.IsNullOrWhiteSpace(value)) {
            return;
        }
        if (!string.IsNullOrWhiteSpace(System.Environment.GetEnvironmentVariable(variable))) {
            return;
        }
        System.Environment.SetEnvironmentVariable(variable, value);
    }

    static string Show(string? value) => string.IsNullOrWhiteSpace(value) ? "-" : value;
}
