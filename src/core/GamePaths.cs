using BusDriver.Core.Vfs;

namespace BusDriver.Core;

/// <summary>Replaces Unity GamePaths.BasePath / G.DataPath for fs and game data.</summary>
public static class GamePaths {
    public static IVirtualFileSystem Vfs { get; private set; } = NullVfs.Instance;

    /// <summary>
    /// Mount table of the active <see cref="Vfs"/> (null before <see cref="MountGameData"/> runs).
    /// Used for diagnostics/source tracking only; reads always go through <see cref="Vfs"/>.
    /// </summary>
    public static MountResult? MountInfo { get; private set; }

    public static string BasePath {
        get => _basePath ?? ResolveBasePath();
        set => _basePath = Normalize(value);
    }

    public static string DataPath {
        get => _dataPath ??= Normalize(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "Bus Driver"));
        set => _dataPath = Normalize(value);
    }

    static string? _basePath;
    static string? _dataPath;

    /// <summary>Platform-provided install root searched before the executable and working directories.</summary>
    internal static string? DefaultBaseSearchRoot { get; set; }

    /// <summary>
    /// Optional project/tool configuration directory mounted read-only into the VFS as the
    /// **lowest-priority** layer (game data and mods always win). It carries additive data such as
    /// the data-driven powertrain profile catalog (<c>powertrain/profiles.json</c>) and the
    /// <c>bydbus2</c> vehicle-definition overlay. The Godot bootstrap sets this to
    /// <c>res://config</c>; headless tools may set it or use <c>BUS_DRIVER_CONFIG</c> / <c>./config</c>.
    /// </summary>
    public static string? ConfigPathOverride { get; set; }

    /// <summary>
    /// Mounts game data (mods → base directory → base archive → config overlay).
    /// <paramref name="overridePath"/> selects the base location; <paramref name="modsOverride"/>
    /// overrides mod discovery (otherwise <c>mods/</c> next to the executable/parent/cwd is scanned,
    /// and <c>BUS_DRIVER_MODS</c> is honoured).
    /// </summary>
    public static void MountGameData(string? overridePath = null, string? modsOverride = null) {
        var mount = GameDataMount.Resolve(overridePath, modsOverride);
        Vfs = mount.Vfs;
        MountInfo = mount;
        BasePath = mount.PhysicalBasePath;
    }

    [Obsolete("Use GamePaths.Vfs.OpenRead with a game-relative path.")]
    public static string CombineBase(string relativePath) => CombineUnder(BasePath, relativePath);

    /// <summary>Joins a base directory with a game-relative path (quotes and leading slashes stripped).</summary>
    public static string CombineUnder(string baseDirectory, string relativePath) {
        if (string.IsNullOrWhiteSpace(relativePath)) {
            return baseDirectory;
        }
        var p = NormalizeRelativePath(relativePath);
        if (p.Length == 0) {
            return baseDirectory;
        }
        return Path.Combine(baseDirectory, p.Replace('/', Path.DirectorySeparatorChar));
    }

    /// <summary>Strips SII quotes/whitespace and leading slashes from game-relative paths.</summary>
    public static string NormalizeRelativePath(string relativePath) {
        if (string.IsNullOrWhiteSpace(relativePath)) {
            return "";
        }
        var p = relativePath.Trim();
        if (p.Length >= 2 && p[0] == '"' && p[^1] == '"') {
            p = p[1..^1].Trim();
        }
        p = p.Replace('\\', '/');
        while (p.StartsWith('/')) {
            p = p[1..];
        }
        return p;
    }

    public static bool ValidateBase(out string message) {
        if (!Vfs.Exists("def/world/prefab.def")) {
            message = $"Missing prefab.def under mounted game data (base: {BasePath})";
            return false;
        }
        message = $"OK: {BasePath} ({string.Join(" -> ", GameDataMount.Describe().LayerDescriptions)})";
        return true;
    }

    static string ResolveBasePath() {
        foreach (var (directory, archive) in GameDataMount.EnumerateBaseLocations()) {
            if (directory != null && Directory.Exists(directory)) {
                return _basePath = Normalize(directory);
            }
            if (archive != null && File.Exists(archive)) {
                return _basePath = Normalize(archive);
            }
        }

        return _basePath = Normalize(Path.Combine(AppContext.BaseDirectory, "base"));
    }

    static string Normalize(string path) => Path.GetFullPath(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
}
