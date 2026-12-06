using System.Text;

namespace BusDriver.Core.Vfs;

/// <summary>
/// Builds the composite game-data VFS. Layers are ordered highest-priority first:
/// <list type="number">
///   <item>mods — every enabled entry of the <c>mods/</c> directory (loose folders and <c>.scs</c>/<c>.zip</c> archives)</item>
///   <item>base directory (<c>base/</c>) — extracted or patched files</item>
///   <item>definition archive (<c>def.scs</c>) — sibling of <c>base.scs</c> in SCS titles that keep
///   vehicle/mission definitions in a separate archive (Scania TDS, ETS2-style installs)</item>
///   <item>base archive (<c>base.scs</c>) — legacy ZIP (Bus Driver 2007) or HashFS v1 (later SCS titles)</item>
///   <item>the project <c>config/</c> overlay</item>
/// </list>
/// The legacy Bus Driver install ships an <b>incomplete</b> <c>base/</c> next to its <c>base.scs</c>;
/// both are mounted so files missing from the extracted tree still resolve from the archive, while
/// loose/patched files on disk keep winning over archived copies.
/// </summary>
/// <remarks>
/// Mods use the same containers the era SCS titles accepted: HashFS v1 <c>.scs</c> archives (18 Wheels
/// of Steel / Euro Truck Simulator 1 and later), legacy ZIP <c>.scs</c>/<c>.zip</c> archives, and
/// extracted folders. Load order is deterministic — entries are compared by name (ordinal, case
/// insensitive) and the alphabetically-later entry wins, matching the historical "last mod loaded wins"
/// behaviour while staying reproducible. Entries whose name starts with <c>.</c> or ends with
/// <c>.disabled</c>/<c>.off</c> are ignored, so a mod can be switched off by renaming it.
/// </remarks>
public static class GameDataMount {
    static MountResult? _lastResult;

    public static MountResult Resolve(string? baseOverride = null, string? modsOverride = null) {
        _lastResult = BuildMount(baseOverride, modsOverride);
        return _lastResult;
    }

    public static MountResult Describe() {
        if (_lastResult == null) {
            return Resolve();
        }
        return _lastResult;
    }

    /// <summary>
    /// Base data locations in priority order. Each location is a (directory, archive) pair —
    /// <c>base/</c> plus <c>base.scs</c> from one install root, an extracted base directory plus its
    /// sibling <c>&lt;dir&gt;.scs</c>, or just one of the two. Only the first location that has data is mounted.
    /// </summary>
    public static IEnumerable<(string? Directory, string? Archive)> EnumerateBaseLocations(string? baseOverride = null) {
        if (!string.IsNullOrWhiteSpace(baseOverride)) {
            foreach (var location in InterpretPath(Path.GetFullPath(baseOverride.Trim()))) {
                yield return location;
            }
            yield break;
        }

        string? env = Environment.GetEnvironmentVariable("BUS_DRIVER_BASE");
        if (!string.IsNullOrWhiteSpace(env)) {
            foreach (var location in InterpretPath(Path.GetFullPath(env.Trim()))) {
                yield return location;
            }
            yield break;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in DiscoveryRoots()) {
            if (!seen.Add(Path.GetFullPath(root))) {
                continue;
            }

            string directory = Path.GetFullPath(Path.Combine(root, "base"));
            string archive = Path.GetFullPath(Path.Combine(root, "base.scs"));
            bool hasDirectory = Directory.Exists(directory);
            bool hasArchive = File.Exists(archive);
            if (hasDirectory || hasArchive) {
                yield return (hasDirectory ? directory : null, hasArchive ? archive : null);
            }
        }
    }

    /// <summary>
    /// Environment variable that points at a Euro Truck Simulator 2 (or American Truck Simulator)
    /// install root — a directory that owns <c>base.scs</c> and <c>def.scs</c>. When set (or when the
    /// base override looks like such an install), <see cref="Resolve"/> mounts the full 1.50+ archive
    /// stack instead of a single <c>base/</c> directory.
    /// </summary>
    public const string Ets2InstallVariable = "BUS_DRIVER_ETS2";

    /// <summary>
    /// Environment variable that limits which <c>dlc_*.scs</c> archives are mounted when an ETS2
    /// install is resolved: <c>all</c> (default), <c>none</c>, or a comma/semicolon separated list of
    /// DLC stems (<c>bus</c>, <c>dlc_bus</c>, <c>dlc_bus.scs</c> all match <c>dlc_bus.scs</c>).
    /// </summary>
    public const string Ets2DlcVariable = "BUS_DRIVER_ETS2_DLC";

    /// <summary>
    /// Environment variable that points at an ETS2/ATS install whose archive stack is mounted
    /// <b>additively</b>: the Bus Driver base layers (map, <c>prefab.def</c>, vehicles) stay mounted at
    /// higher priority and the ETS2 stack is appended below them, so ETS2 definitions and assets resolve
    /// without replacing the Bus Driver game data. The value is an install root (a directory that owns
    /// <c>base.scs</c> and <c>def.scs</c>) or a path to one of its <c>.scs</c> archives.
    /// </summary>
    public const string Ets2ExtraVariable = "BUS_DRIVER_ETS2_EXTRA";

    /// <summary>
    /// Environment variable that flips how <see cref="Ets2InstallVariable"/> is interpreted:
    /// <c>replace</c> (default — the ETS2 stack replaces the Bus Driver base layers) or
    /// <c>extra</c>/<c>additive</c> (the same install is mounted below the Bus Driver base layers).
    /// </summary>
    public const string Ets2ModeVariable = "BUS_DRIVER_ETS2_MODE";

    /// <summary>
    /// Resolves a Euro Truck Simulator 2 install root: an explicit override, <c>BUS_DRIVER_ETS2</c> or
    /// <c>BUS_DRIVER_BASE</c> value that is a directory containing both <c>base.scs</c> and
    /// <c>def.scs</c>. Paths to an archive inside the install (for example <c>base.scs</c>) resolve
    /// through their parent directory. Returns null when the path does not look like such an install.
    /// This ignores <see cref="Ets2ExtraVariable"/>; use <see cref="Resolve"/> or <see cref="Describe"/>
    /// for the full mount modes.
    /// </summary>
    public static string? ResolveEts2InstallRoot(string? installOverride = null) {
        string?[] candidates = {
            installOverride,
            Environment.GetEnvironmentVariable(Ets2InstallVariable),
            Environment.GetEnvironmentVariable("BUS_DRIVER_BASE"),
        };

        foreach (string? candidate in candidates) {
            if (ResolveInstallPath(candidate) is { } root) {
                return root;
            }
        }

        return null;
    }

    /// <summary>
    /// Resolves the additive ETS2 root (see <see cref="Ets2ExtraVariable"/>), or null when ETS2 should
    /// replace the Bus Driver base layers / not be mounted at all. <paramref name="warnings"/> receives
    /// a note when both environments are set and replace mode wins.
    /// </summary>
    public static string? ResolveEts2AdditiveRoot(List<string>? warnings = null) {
        string mode = (Environment.GetEnvironmentVariable(Ets2ModeVariable) ?? "").Trim();
        bool forceAdditive = mode.Equals("extra", StringComparison.OrdinalIgnoreCase)
                          || mode.Equals("additive", StringComparison.OrdinalIgnoreCase)
                          || mode.Equals("layers", StringComparison.OrdinalIgnoreCase);

        string? extraRoot = ResolveInstallPath(Environment.GetEnvironmentVariable(Ets2ExtraVariable));
        string? replaceRoot = ResolveInstallPath(Environment.GetEnvironmentVariable(Ets2InstallVariable));

        if (extraRoot != null) {
            if (replaceRoot != null && !forceAdditive) {
                warnings?.Add(
                    $"{Ets2InstallVariable} (replace mode) takes precedence over {Ets2ExtraVariable}; " +
                    $"unset {Ets2InstallVariable} or set {Ets2ModeVariable}=extra to mount ETS2 additively");
                return null;
            }
            return extraRoot;
        }

        if (replaceRoot != null && forceAdditive) {
            return replaceRoot;
        }

        return null;
    }

    /// <summary>
    /// Normalizes a user-supplied install path: accepts an install root directory or a single
    /// <c>.scs</c> archive inside it, and returns the root only when it owns <c>base.scs</c> and
    /// <c>def.scs</c>. Returns null for anything else.
    /// </summary>
    static string? ResolveInstallPath(string? candidate) {
        if (string.IsNullOrWhiteSpace(candidate)) {
            return null;
        }

        string path;
        try {
            path = Path.GetFullPath(candidate.Trim());
        } catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException) {
            return null;
        }

        if (File.Exists(path) && path.EndsWith(".scs", StringComparison.OrdinalIgnoreCase)) {
            string? directory = Path.GetDirectoryName(path);
            if (string.IsNullOrEmpty(directory)) {
                return null;
            }
            path = directory;
        }

        if (Directory.Exists(path) &&
            File.Exists(Path.Combine(path, "base.scs")) &&
            File.Exists(Path.Combine(path, "def.scs"))) {
            return path;
        }

        return null;
    }

    /// <summary>
    /// Discovers mountable mods, highest priority first. A <c>mods/</c> folder next to the executable,
    /// next to its parent directory, and in the current working directory is scanned; all matches are
    /// combined. <c>BUS_DRIVER_MODS</c> (or <paramref name="modsOverride"/>) replaces discovery with a
    /// single directory. Folders, <c>.scs</c> and <c>.zip</c> files are accepted; other archive
    /// containers (<c>.rar</c>, <c>.7z</c>, …) are reported as warnings instead of being ignored silently.
    /// </summary>
    public static ModScan EnumerateMods(string? modsOverride = null) {
        var warnings = new List<string>();
        var found = new List<ModLocation>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        bool explicitRoot = false;
        IEnumerable<string> roots;
        if (!string.IsNullOrWhiteSpace(modsOverride)) {
            explicitRoot = true;
            roots = new[] { modsOverride.Trim() };
        } else {
            string? env = Environment.GetEnvironmentVariable("BUS_DRIVER_MODS");
            if (!string.IsNullOrWhiteSpace(env)) {
                explicitRoot = true;
                roots = new[] { env.Trim() };
            } else {
                roots = ModRoots();
            }
        }

        foreach (string root in roots) {
            string fullRoot;
            try {
                fullRoot = Path.GetFullPath(root);
            } catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException) {
                warnings.Add($"mods directory ignored ({exception.GetType().Name}: {exception.Message}): {root}");
                continue;
            }

            if (!Directory.Exists(fullRoot)) {
                if (explicitRoot) {
                    warnings.Add($"mods directory not found: {fullRoot}");
                }
                continue;
            }

            foreach (string directory in Directory.GetDirectories(fullRoot)) {
                if (!seen.Add(directory)) {
                    continue;
                }
                if (IsDisabledEntry(Path.GetFileName(directory))) {
                    continue;
                }
                found.Add(new ModLocation(directory, ModKind.Directory));
            }

            foreach (string file in Directory.GetFiles(fullRoot)) {
                if (!seen.Add(file)) {
                    continue;
                }
                string name = Path.GetFileName(file);
                if (IsDisabledEntry(name)) {
                    continue;
                }

                string extension = Path.GetExtension(file);
                if (extension.Equals(".scs", StringComparison.OrdinalIgnoreCase) ||
                    extension.Equals(".zip", StringComparison.OrdinalIgnoreCase)) {
                    found.Add(new ModLocation(file, ModKind.Archive));
                } else if (IsForeignArchiveExtension(extension)) {
                    warnings.Add($"unsupported mod archive (extract it, or repack as .scs/.zip): {file}");
                }
            }
        }

        // Deterministic load order: names ascending, then the list is reversed so the alphabetically
        // last entry is mounted first (highest priority).
        found.Sort(static (left, right) => {
            int byName = StringComparer.OrdinalIgnoreCase.Compare(
                Path.GetFileName(left.Path), Path.GetFileName(right.Path));
            return byName != 0 ? byName : StringComparer.OrdinalIgnoreCase.Compare(left.Path, right.Path);
        });
        found.Reverse();

        return new ModScan(found, warnings);
    }

    static MountResult BuildMount(string? baseOverride, string? modsOverride) {
        var layers = new List<IVirtualFileSystem>();
        var layerDescriptions = new List<string>();
        var warnings = new List<string>();

        ModScan modScan = EnumerateMods(modsOverride);
        warnings.AddRange(modScan.Warnings);
        foreach (ModLocation mod in modScan.Mods) {
            MountMod(mod, layers, layerDescriptions, warnings);
        }

        // ETS2/ATS support has two modes. Replace mode (BUS_DRIVER_ETS2) swaps the Bus Driver base
        // layers for the ETS2 archive stack; additive mode (BUS_DRIVER_ETS2_EXTRA or
        // BUS_DRIVER_ETS2_MODE=extra) keeps the Bus Driver base mounted and appends the ETS2 stack
        // below it, which is what the drivable-coach mod uses: the bus1 map still comes from the Bus
        // Driver installation while coach definitions/models resolve from ETS2.
        string? ets2AdditiveRoot = ResolveEts2AdditiveRoot(warnings);
        string? ets2ReplaceRoot = ets2AdditiveRoot == null ? ResolveEts2InstallRoot(baseOverride) : null;

        List<BaseLayer> baseLayers = ets2AdditiveRoot == null && ets2ReplaceRoot != null
            ? ResolveEts2Layers(ets2ReplaceRoot, warnings)
            : ResolveBaseLayers(baseOverride, warnings);
        foreach (var baseLayer in baseLayers) {
            layers.Add(baseLayer.Vfs);
            layerDescriptions.Add(baseLayer.Description);
        }

        if (ets2AdditiveRoot != null) {
            foreach (var ets2Layer in ResolveEts2Layers(ets2AdditiveRoot, warnings)) {
                layers.Add(ets2Layer.Vfs);
                layerDescriptions.Add($"ets2 (additive): {ets2Layer.Description}");
            }
        }

        string physicalBasePath;
        if (ets2ReplaceRoot != null) {
            physicalBasePath = ets2ReplaceRoot;
        } else if (baseLayers.Count > 0) {
            physicalBasePath = baseLayers[0].PhysicalPath;
        } else {
            physicalBasePath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "base"));
            layers.Add(new DirectoryFs(physicalBasePath));
            layerDescriptions.Add($"base dir (fallback): {physicalBasePath}");
        }

        // Project configuration overlay (additive data only): mounted as the LOWEST-priority layer so
        // game data/mods always win on path collisions. It carries the data-driven powertrain profile
        // catalog and optional vehicle-definition overlays; it never replaces base resources.
        string? configDirectory = DiscoverConfigDirectory();
        if (configDirectory != null) {
            layers.Add(new DirectoryFs(configDirectory));
            layerDescriptions.Add($"config dir: {configDirectory}");
        }

        var composite = layers.Count == 1 ? layers[0] : new CompositeFs(layers);
        var layerRecords = new List<MountLayer>(layers.Count);
        for (int i = 0; i < layers.Count; i++) {
            layerRecords.Add(new MountLayer(layers[i],
                i < layerDescriptions.Count ? layerDescriptions[i] : layers[i].GetType().Name));
        }
        return new MountResult {
            Vfs = composite,
            PhysicalBasePath = physicalBasePath,
            LayerDescriptions = layerDescriptions,
            Layers = layerRecords,
            ConfigDirectory = configDirectory,
            Warnings = warnings,
            Mods = modScan.Mods,
            Ets2InstallRoot = ets2ReplaceRoot ?? ets2AdditiveRoot,
            Ets2Additive = ets2AdditiveRoot != null,
        };
    }

    static void MountMod(ModLocation mod, List<IVirtualFileSystem> layers,
                         List<string> layerDescriptions, List<string> warnings) {
        if (mod.Kind == ModKind.Directory) {
            string root = ResolveModDirectory(mod.Path, warnings);
            layers.Add(new DirectoryFs(root));
            layerDescriptions.Add(string.Equals(root, mod.Path, StringComparison.OrdinalIgnoreCase)
                ? $"mod dir: {mod.Path}"
                : $"mod dir: {mod.Path} (root: {root})");
            return;
        }

        if (!TryOpenArchive(mod.Path, out IVirtualFileSystem? archive, out string? error)) {
            warnings.Add($"mod archive ignored ({error}): {mod.Path}");
            return;
        }

        string container = archive is ScsArchiveFs scs ? scs.Container : "archive";
        IVirtualFileSystem mounted = StripArchiveWrapper(archive!, out string? strippedRoot);
        layers.Add(mounted);
        layerDescriptions.Add(strippedRoot == null
            ? $"mod {container}: {mod.Path}"
            : $"mod {container} (wrapper '{strippedRoot}' stripped): {mod.Path}");
    }

    /// <summary>
    /// Resolves the actual data root inside a mod folder: the folder itself, a nested <c>base/</c>
    /// (mods packaged like a game install), or the single wrapper folder such mods are often zipped in.
    /// </summary>
    static string ResolveModDirectory(string path, List<string> warnings) {
        // A mod packaged like a game install keeps the data in a nested base/ directory; prefer that
        // over the generic "contains a known root" test, because 'base' itself is a known root name.
        string nestedBase = Path.Combine(path, "base");
        if (Directory.Exists(nestedBase) && ScsDataRoots.ContainsKnownRoot(nestedBase)) {
            return nestedBase;
        }

        if (ScsDataRoots.ContainsKnownRoot(path)) {
            return path;
        }

        try {
            string[] children = Directory.GetDirectories(path);
            int files = Directory.GetFiles(path).Length;

            if (children.Length == 1 && files == 0) {
                string child = children[0];
                if (!ScsDataRoots.IsKnownTopLevelRoot(Path.GetFileName(child)) &&
                    ScsDataRoots.ContainsKnownRoot(child)) {
                    return child;
                }
            }

            if (children.Length == 0 && files == 0) {
                warnings.Add($"mod directory is empty: {path}");
            }
        } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
            warnings.Add($"mod directory unreadable ({exception.GetType().Name}: {exception.Message}): {path}");
        }

        return path;
    }

    /// <summary>
    /// Strips a single wrapper folder from an archive when every entry lives below
    /// <c>&lt;wrapper&gt;/&lt;known data root&gt;/…</c> and the wrapper itself is not a data root.
    /// Archives that already expose <c>def/</c>, <c>model/</c>… at the top, or that keep root-level
    /// files, are mounted unchanged.
    /// </summary>
    static IVirtualFileSystem StripArchiveWrapper(IVirtualFileSystem archive, out string? strippedRoot) {
        strippedRoot = null;

        List<string> names;
        try {
            names = archive.EnumerateFiles("", "*").ToList();
        } catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException) {
            return archive;
        }
        if (names.Count == 0) {
            return archive;
        }

        var tops = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string name in names) {
            int slash = name.IndexOf('/');
            if (slash <= 0) {
                // A root-level file means the archive is already aligned at the data root.
                return archive;
            }
            tops.Add(name[..slash]);
        }
        if (tops.Count != 1) {
            return archive;
        }

        string wrapper = tops.First();
        if (ScsDataRoots.IsKnownTopLevelRoot(wrapper)) {
            return archive;
        }

        bool containsKnownRoot = false;
        foreach (string name in names) {
            string[] parts = name.Split('/');
            if (parts.Length >= 3 && ScsDataRoots.IsKnownTopLevelRoot(parts[1])) {
                containsKnownRoot = true;
                break;
            }
        }
        if (!containsKnownRoot) {
            return archive;
        }

        strippedRoot = wrapper;
        return new PrefixedFs(archive, wrapper);
    }

    /// <summary>
    /// Mount layers for a Euro Truck Simulator 2 / American Truck Simulator 1.50+ install, highest
    /// priority first: <c>dlc_*.scs</c> ordered by the <c>relative_priority</c> of their manifest,
    /// then <c>def.scs</c>, the split base archives and the small support archives. Every archive is
    /// optional — an unreadable one only contributes a warning.
    /// </summary>
    static List<BaseLayer> ResolveEts2Layers(string installRoot, List<string> warnings) {
        var result = new List<BaseLayer>();
        result.AddRange(ResolveEts2DlcArchives(installRoot, warnings));

        // Definition and split base archives, highest priority first. In practice these carry
        // disjoint subtrees; the order keeps definitions and vehicles above the bulk base archive.
        string[] baseArchives = {
            "def.scs",
            "base_vehicle.scs",
            "base_share.scs",
            "base_map.scs",
            "base.scs",
            "effect.scs",
            "locale.scs",
            "core.scs",
            "version.scs",
            "base_cfg.scs",
        };
        foreach (string name in baseArchives) {
            string path = Path.Combine(installRoot, name);
            if (!File.Exists(path)) {
                continue;
            }

            if (TryOpenArchive(path, out IVirtualFileSystem? vfs, out string? error)) {
                string container = vfs is ScsArchiveFs scs ? scs.Container : "archive";
                result.Add(new BaseLayer(vfs!, path, $"{name} ({container}): {path}"));
            } else {
                warnings.Add($"{name} ignored ({error}): {path}");
            }
        }

        if (result.Count == 0) {
            warnings.Add($"ETS2 install has no readable .scs archives: {installRoot}");
        }
        return result;
    }

    /// <summary>
    /// Mounts the installed DLC archives in game order: higher manifest <c>relative_priority</c> wins,
    /// ties broken by archive name (later alphabetically wins, matching the mod convention).
    /// <c>BUS_DRIVER_ETS2_DLC</c> can restrict the set to <c>all</c>, <c>none</c>, or a stem list.
    /// </summary>
    static List<BaseLayer> ResolveEts2DlcArchives(string installRoot, List<string> warnings) {
        var result = new List<BaseLayer>();

        string trimmed = Environment.GetEnvironmentVariable(Ets2DlcVariable)?.Trim() ?? "";
        bool includeAll = trimmed.Length == 0 || trimmed.Equals("all", StringComparison.OrdinalIgnoreCase);
        bool includeNone = trimmed.Equals("none", StringComparison.OrdinalIgnoreCase) || trimmed == "-";
        var wanted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!includeAll && !includeNone) {
            foreach (string part in trimmed.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries)) {
                wanted.Add(part);
            }
        }

        string[] files;
        try {
            files = Directory.GetFiles(installRoot, "dlc_*.scs");
        } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
            warnings.Add($"DLC archives not scanned ({exception.GetType().Name}: {exception.Message}): {installRoot}");
            return result;
        }

        Array.Sort(files, StringComparer.OrdinalIgnoreCase);
        var archives = new List<(int Priority, string Stem, string Path, IVirtualFileSystem Vfs)>();
        foreach (string path in files) {
            string stem = Path.GetFileNameWithoutExtension(path);
            if (!includeAll) {
                if (includeNone) {
                    continue;
                }
                bool requested = wanted.Contains(stem) ||
                                 (stem.Length > 4 && wanted.Contains(stem[4..])) ||
                                 wanted.Contains(Path.GetFileName(path));
                if (!requested) {
                    continue;
                }
            }

            if (!TryOpenArchive(path, out IVirtualFileSystem? vfs, out string? error)) {
                warnings.Add($"DLC archive ignored ({error}): {path}");
                continue;
            }

            archives.Add((ReadDlcPriority(vfs!, stem), stem, path, vfs!));
        }

        archives.Sort(static (left, right) => {
            int byPriority = right.Priority.CompareTo(left.Priority);
            return byPriority != 0
                ? byPriority
                : StringComparer.OrdinalIgnoreCase.Compare(right.Stem, left.Stem);
        });

        foreach (var archive in archives) {
            string container = archive.Vfs is ScsArchiveFs scs ? scs.Container : "archive";
            result.Add(new BaseLayer(archive.Vfs, archive.Path,
                $"{archive.Stem}.scs ({container}, priority {archive.Priority}): {archive.Path}"));
        }
        return result;
    }

    /// <summary>
    /// Reads <c>relative_priority</c> from the DLC manifest that sits at the archive root
    /// (<c>dlc_bus.scs</c> → <c>dlc_bus.manifest.sii</c>); returns 0 when the manifest is absent or
    /// unparsable.
    /// </summary>
    static int ReadDlcPriority(IVirtualFileSystem archive, string stem) {
        string manifestPath = stem + ".manifest.sii";
        try {
            if (!archive.Exists(manifestPath)) {
                return 0;
            }

            string text;
            using (Stream stream = archive.OpenRead(manifestPath))
            using (var reader = new StreamReader(stream, Encoding.UTF8)) {
                text = reader.ReadToEnd();
            }

            int index = text.IndexOf("relative_priority", StringComparison.Ordinal);
            if (index < 0) {
                return 0;
            }
            int colon = text.IndexOf(':', index);
            if (colon < 0) {
                return 0;
            }

            int i = colon + 1;
            while (i < text.Length && char.IsWhiteSpace(text[i])) {
                i++;
            }
            int start = i;
            if (i < text.Length && (text[i] == '-' || text[i] == '+')) {
                i++;
            }
            while (i < text.Length && char.IsDigit(text[i])) {
                i++;
            }
            if (i == start) {
                return 0;
            }
            return int.TryParse(text.AsSpan(start, i - start), out int value) ? value : 0;
        } catch (Exception exception) when (exception is IOException or InvalidDataException or NotSupportedException or UnauthorizedAccessException or DecoderFallbackException) {
            return 0;
        }
    }

    static List<BaseLayer> ResolveBaseLayers(string? baseOverride, List<string> warnings) {
        var result = new List<BaseLayer>();

        foreach (var (directory, archive) in EnumerateBaseLocations(baseOverride)) {
            bool added = false;

            if (directory != null && Directory.Exists(directory)) {
                result.Add(new BaseLayer(new DirectoryFs(directory), directory, $"base dir: {directory}"));
                added = true;
            }

            // SCS titles that split definitions out of base.scs keep them in a sibling def.scs
            // (Scania TDS / ETS2-style installs). Mount it above base.scs so def/ SII resolves while
            // extracted base/ files still win.
            if (TryResolveDefArchive(directory, archive, out string? defArchive)) {
                if (TryOpenArchive(defArchive!, out IVirtualFileSystem? defVfs, out string? defError)) {
                    string defContainer = defVfs is ScsArchiveFs defScs ? defScs.Container : "archive";
                    result.Add(new BaseLayer(defVfs!, defArchive!, $"def scs ({defContainer}): {defArchive}"));
                    added = true;
                } else {
                    warnings.Add($"def archive ignored ({defError}): {defArchive}");
                }
            }

            if (archive != null && File.Exists(archive)) {
                if (TryOpenArchive(archive, out IVirtualFileSystem? archiveVfs, out string? error)) {
                    string container = archiveVfs is ScsArchiveFs scs ? scs.Container : "archive";
                    result.Add(new BaseLayer(archiveVfs!, archive, $"base scs ({container}): {archive}"));
                    added = true;
                } else {
                    warnings.Add($"base archive ignored ({error}): {archive}");
                }
            }

            if (added) {
                return result;
            }
        }

        return result;
    }

    /// <summary>
    /// Finds the <c>def.scs</c> that sits next to the mounted <c>base/</c>/<c>base.scs</c> (the same
    /// directory), if any. The archive itself is never used as the definition archive.
    /// </summary>
    static bool TryResolveDefArchive(string? directory, string? archive, out string? defArchive) {
        defArchive = null;

        string? root = null;
        if (archive != null) {
            root = Path.GetDirectoryName(archive);
        } else if (directory != null) {
            root = Path.GetDirectoryName(directory);
        }
        if (string.IsNullOrEmpty(root)) {
            return false;
        }

        string candidate = Path.Combine(root, "def.scs");
        if (!File.Exists(candidate)) {
            return false;
        }
        if (archive != null && string.Equals(candidate, archive, StringComparison.OrdinalIgnoreCase)) {
            return false;
        }

        defArchive = candidate;
        return true;
    }

    /// <summary>
    /// Interprets an explicit override/environment path as one location:
    /// an <c>.scs</c> file, an install root that contains <c>base/</c> and/or <c>base.scs</c>,
    /// or an extracted base directory (then <c>&lt;dir&gt;.scs</c> next to it is the fallback archive).
    /// </summary>
    static IEnumerable<(string? Directory, string? Archive)> InterpretPath(string path) {
        if (File.Exists(path) && path.EndsWith(".scs", StringComparison.OrdinalIgnoreCase)) {
            yield return (null, path);
            yield break;
        }

        if (Directory.Exists(path)) {
            string nestedDirectory = Path.Combine(path, "base");
            string nestedArchive = Path.Combine(path, "base.scs");
            bool hasNestedDirectory = Directory.Exists(nestedDirectory);
            bool hasNestedArchive = File.Exists(nestedArchive);

            if ((hasNestedDirectory || hasNestedArchive) && !LooksLikeBaseDataDirectory(path)) {
                yield return (hasNestedDirectory ? nestedDirectory : null,
                              hasNestedArchive ? nestedArchive : null);
                yield break;
            }

            string siblingArchive = path + ".scs";
            yield return (path, File.Exists(siblingArchive) ? siblingArchive : null);
            yield break;
        }

        // Missing path: keep the pre-existing behaviour (a DirectoryFs that simply answers nothing).
        yield return (path, null);
    }

    static bool LooksLikeBaseDataDirectory(string directory) => ScsDataRoots.ContainsKnownRootExceptBase(directory);

    static IEnumerable<string> ModRoots() {
        yield return Path.Combine(AppContext.BaseDirectory, "mods");
        yield return Path.Combine(AppContext.BaseDirectory, "..", "mods");
        yield return Path.Combine(Environment.CurrentDirectory, "mods");
    }

    static bool IsDisabledEntry(string name) {
        if (name.StartsWith('.')) {
            return true;
        }
        return name.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith(".off", StringComparison.OrdinalIgnoreCase);
    }

    static bool IsForeignArchiveExtension(string extension) {
        return extension.Equals(".rar", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".7z", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".zipx", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".tar", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".gz", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".bz2", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".xz", StringComparison.OrdinalIgnoreCase);
    }

    static IEnumerable<string> DiscoveryRoots() {
        if (GamePaths.DefaultBaseSearchRoot is { } root) {
            yield return root;
        }
        yield return AppContext.BaseDirectory;
        yield return Path.Combine(AppContext.BaseDirectory, "..");
        yield return Path.Combine(AppContext.BaseDirectory, "..", "..");
        yield return Environment.CurrentDirectory;
    }

    static bool TryOpenArchive(string archivePath, out IVirtualFileSystem? vfs, out string? error) {
        try {
            vfs = new ScsArchiveFs(archivePath);
            error = null;
            return true;
        } catch (Exception exception) when (exception is IOException or InvalidDataException or NotSupportedException or UnauthorizedAccessException) {
            vfs = null;
            error = $"{exception.GetType().Name}: {exception.Message}";
            return false;
        }
    }

    static string? DiscoverConfigDirectory() {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(GamePaths.ConfigPathOverride)) {
            candidates.Add(GamePaths.ConfigPathOverride.Trim());
        }

        var env = Environment.GetEnvironmentVariable("BUS_DRIVER_CONFIG");
        if (!string.IsNullOrWhiteSpace(env)) {
            candidates.Add(env.Trim());
        }

        candidates.Add(Path.Combine(Environment.CurrentDirectory, "config"));
        candidates.Add(Path.Combine(AppContext.BaseDirectory, "config"));
        candidates.Add(Path.Combine(AppContext.BaseDirectory, "..", "config"));

        foreach (var candidate in candidates) {
            if (string.IsNullOrWhiteSpace(candidate)) {
                continue;
            }

            try {
                string full = Path.GetFullPath(candidate);
                if (Directory.Exists(full)) {
                    return full;
                }
            } catch (Exception) {
                // Invalid path (bad characters etc.) is not fatal: try the next candidate.
            }
        }

        return null;
    }

    readonly record struct BaseLayer(IVirtualFileSystem Vfs, string PhysicalPath, string Description);
}

/// <summary>Container kind of one discovered mod.</summary>
public enum ModKind {
    /// <summary>Loose folder (optionally with a wrapper folder or a nested <c>base/</c>).</summary>
    Directory,

    /// <summary><c>.scs</c> (ZIP or HashFS v1) or <c>.zip</c> archive.</summary>
    Archive,
}

/// <summary>One discovered mod, in deterministic load order (highest priority first in <see cref="ModScan.Mods"/>).</summary>
public sealed record ModLocation(string Path, ModKind Kind);

/// <summary>Result of <see cref="GameDataMount.EnumerateMods"/>; <see cref="Mods"/> are highest priority first.</summary>
public sealed record ModScan(IReadOnlyList<ModLocation> Mods, IReadOnlyList<string> Warnings);
