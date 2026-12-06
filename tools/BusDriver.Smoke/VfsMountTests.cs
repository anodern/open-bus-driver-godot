using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using BusDriver.Core;
using BusDriver.Core.Vfs;

namespace BusDriver.Smoke;

/// <summary>
/// Headless tests for game-data mounting, in particular the legacy Bus Driver layout: an incomplete
/// <c>base/</c> directory next to a ZIP-based <c>base.scs</c> (and the HashFS v1 variant) must be
/// mounted <b>together</b> — loose files win, archive files fill the gaps.
/// </summary>
internal static class VfsMountTests {
    static int _checks;
    static int _failures;

    public static int Run() {
        _checks = 0;
        _failures = 0;

        LayerDirectoryOverArchive();
        ExplicitBaseDirectoryOverride();
        ExplicitArchiveOverride();
        ArchiveOnlyInstall();
        PlatformBaseSearchRoot();
        UnreadableArchiveIsReported();

        Console.WriteLine($"VfsMountTests: {_checks} checks, {_failures} failed");
        return _failures;
    }

    /// <summary>Install root: <c>base/</c> (partial) + <c>base.scs</c> (ZIP) → both mounted, dir wins.</summary>
    static void LayerDirectoryOverArchive() {
        string root = NewTempDirectory();
        try {
            WriteFile(Path.Combine(root, "base", "def", "world", "prefab.def"), "from-dir");
            WriteFile(Path.Combine(root, "base", "model", "only_dir.pmg"), "dir-only");
            WriteZip(Path.Combine(root, "base.scs"), new Dictionary<string, string> {
                ["def/world/prefab.def"] = "from-zip",
                ["model/only_dir.pmg"] = "zip-shadowed",
                ["model/only_zip.pmg"] = "zip-only",
                ["def/mission/m1.sii"] = "zip-mission",
            });

            GamePaths.MountGameData(root);
            var mount = GameDataMount.Describe();

            Check(mount.LayerDescriptions.Count >= 2, $"install root mounts {mount.LayerDescriptions.Count} base/config layers");
            Check(mount.LayerDescriptions[0].StartsWith("base dir:", StringComparison.Ordinal), $"first base layer is the directory: {mount.LayerDescriptions[0]}");
            Check(mount.LayerDescriptions[1].StartsWith("base scs (zip):", StringComparison.Ordinal), $"second base layer is the legacy ZIP archive: {mount.LayerDescriptions[1]}");
            Check(mount.Warnings.Count == 0, "no mount warnings for a valid install");
            Check(ReadText("def/world/prefab.def") == "from-dir", "loose file shadows the archived copy");
            Check(ReadText("model/only_dir.pmg") == "dir-only", "directory-only file resolves");
            Check(ReadText("model/only_zip.pmg") == "zip-only", "archive-only file resolves through the fallback layer");
            Check(ReadText("def/mission/m1.sii") == "zip-mission", "archive-only definition file resolves");
            Check(GamePaths.ValidateBase(out _), "ValidateBase finds prefab.def across the layers");
            Check(mount.Vfs.Exists("model/only_zip.pmg"), "Exists() consults the archive layer");
            Check(mount.Vfs.EnumerateFiles("", "*").Count() >= 4, "EnumerateFiles unions directory and archive entries");
        } finally {
            DeleteDirectory(root);
        }
    }

    /// <summary>Explicit override of the extracted <c>base/</c> directory still picks up the sibling archive.</summary>
    static void ExplicitBaseDirectoryOverride() {
        string root = NewTempDirectory();
        string baseDir = Path.Combine(root, "base");
        try {
            WriteFile(Path.Combine(baseDir, "def", "world", "prefab.def"), "from-dir");
            WriteZip(baseDir + ".scs", new Dictionary<string, string> {
                ["def/world/prefab.def"] = "from-zip",
                ["model/only_zip.pmg"] = "zip-only",
            });

            var locations = new List<(string? Directory, string? Archive)>(GameDataMount.EnumerateBaseLocations(baseDir));
            Check(locations.Count == 1 && locations[0].Directory == baseDir && locations[0].Archive == baseDir + ".scs",
                "base dir override also exposes its sibling .scs archive");

            GamePaths.MountGameData(baseDir);
            Check(ReadText("def/world/prefab.def") == "from-dir", "override dir wins over sibling archive");
            Check(ReadText("model/only_zip.pmg") == "zip-only", "sibling archive fills the gap");
        } finally {
            DeleteDirectory(root);
            if (File.Exists(baseDir + ".scs")) {
                File.Delete(baseDir + ".scs");
            }
        }
    }

    /// <summary>Explicit override of the archive file mounts just that archive.</summary>
    static void ExplicitArchiveOverride() {
        string root = NewTempDirectory();
        try {
            string archive = Path.Combine(root, "base.scs");
            WriteZip(archive, new Dictionary<string, string> {
                ["def/world/prefab.def"] = "from-zip",
                ["model/only_zip.pmg"] = "zip-only",
            });

            GamePaths.MountGameData(archive);
            var mount = GameDataMount.Describe();
            Check(mount.PhysicalBasePath == Path.GetFullPath(archive), "archive override becomes the physical base path");
            Check(ReadText("def/world/prefab.def") == "from-zip", "archive override serves its own files");
            Check(!mount.Vfs.Exists("model/only_dir.pmg"), "archive override has no directory layer");
        } finally {
            DeleteDirectory(root);
        }
    }

    /// <summary>Install root with only <c>base.scs</c> (no extracted directory).</summary>
    static void ArchiveOnlyInstall() {
        string root = NewTempDirectory();
        try {
            WriteZip(Path.Combine(root, "base.scs"), new Dictionary<string, string> {
                ["def/world/prefab.def"] = "from-zip",
            });

            var locations = new List<(string? Directory, string? Archive)>(GameDataMount.EnumerateBaseLocations(root));
            Check(locations.Count == 1 && locations[0].Directory == null && locations[0].Archive != null,
                "archive-only install yields a single archive location");

            GamePaths.MountGameData(root);
            Check(ReadText("def/world/prefab.def") == "from-zip", "archive-only install mounts and reads");
        } finally {
            DeleteDirectory(root);
        }
    }

    static void PlatformBaseSearchRoot() {
        string root = NewTempDirectory();
        string? previousRoot = GamePaths.DefaultBaseSearchRoot;
        string? previousBase = Environment.GetEnvironmentVariable("BUS_DRIVER_BASE");
        try {
            Environment.SetEnvironmentVariable("BUS_DRIVER_BASE", null);
            var locations = GameDataMount.EnumerateBaseLocations().ToArray();
            string files = Path.Combine(root, "files");
            Directory.CreateDirectory(files);
            GamePaths.DefaultBaseSearchRoot = files;
            Check(GameDataMount.EnumerateBaseLocations().SequenceEqual(locations),
                "empty platform files directory leaves regular discovery available");

            string archive = Path.Combine(files, "base.scs");
            WriteZip(archive, new Dictionary<string, string> {
                ["def/world/prefab.def"] = "from-platform-archive",
            });
            GamePaths.MountGameData();
            Check(GamePaths.BasePath == archive, "platform files directory takes priority in automatic discovery");
            Check(ReadText("def/world/prefab.def") == "from-platform-archive", "platform archive serves game data through the VFS");

            string overrideArchive = Path.Combine(root, "override.scs");
            WriteZip(overrideArchive, new Dictionary<string, string> {
                ["def/world/prefab.def"] = "from-override",
            });
            Environment.SetEnvironmentVariable("BUS_DRIVER_BASE", overrideArchive);
            GamePaths.MountGameData();
            Check(GamePaths.BasePath == overrideArchive, "BUS_DRIVER_BASE takes priority over platform discovery");
        } finally {
            GamePaths.DefaultBaseSearchRoot = previousRoot;
            Environment.SetEnvironmentVariable("BUS_DRIVER_BASE", previousBase);
            DeleteDirectory(root);
        }
    }

    /// <summary>Corrupt archive is reported as a warning instead of aborting the mount.</summary>
    static void UnreadableArchiveIsReported() {
        string root = NewTempDirectory();
        try {
            File.WriteAllText(Path.Combine(root, "base.scs"), "this is not a zip archive");

            GamePaths.MountGameData(root);
            var mount = GameDataMount.Describe();
            Check(Array.Exists(mount.Warnings.ToArray(), w => w.Contains("base archive ignored", StringComparison.Ordinal)),
                $"corrupt base.scs produces a mount warning: {string.Join(" | ", mount.Warnings)}");
        } finally {
            DeleteDirectory(root);
        }
    }

    static string ReadText(string path) {
        using var stream = GamePaths.Vfs.OpenRead(path);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    static void WriteFile(string path, string content) {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content, new UTF8Encoding(false));
    }

    static void WriteZip(string path, IReadOnlyDictionary<string, string> files) {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Create);
        foreach (var (name, content) in files) {
            var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
            using var entryStream = entry.Open();
            byte[] bytes = Encoding.UTF8.GetBytes(content);
            entryStream.Write(bytes, 0, bytes.Length);
        }
    }

    static string NewTempDirectory() {
        string path = Path.Combine(Path.GetTempPath(), $"busdriver-vfsmount-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    static void DeleteDirectory(string path) {
        try {
            if (Directory.Exists(path)) {
                Directory.Delete(path, recursive: true);
            }
        } catch (IOException) {
            // Temp cleanup is best-effort.
        }
    }

    static void Check(bool condition, string message) {
        _checks++;
        if (!condition) {
            _failures++;
            Console.WriteLine($"  FAIL {message}");
        }
    }
}
