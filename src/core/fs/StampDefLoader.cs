using System;
using System.Collections.Generic;
using System.IO;

namespace BusDriver.Core.fs;

/// <summary>
/// 一块地形 stamp 模板（原版 <c>stamp.def</c> 的一条 + 对应 <c>.btf</c> 的网格）。
/// <para>每个格子的值：0 = 不画（保留基础地形）；15 = 实心格（四角都不做过渡）；
/// 1..14 = 四角过渡位掩码。</para>
/// </summary>
public sealed class StampTemplate {
    public string Name { get; init; } = "";
    public string SourcePath { get; init; } = "";
    public int Width { get; init; }
    public int Height { get; init; }
    public byte[] Cells { get; init; } = [];

    public byte GetCell(int x, int y) {
        if (x < 0 || y < 0 || x >= Width || y >= Height) {
            return 0;
        }

        int index = x + Width * y;
        return index >= 0 && index < Cells.Length ? Cells[index] : (byte)0;
    }

    public override string ToString() => $"{Name} {Width}x{Height} ({SourcePath})";
}

/// <summary>
/// 载入 <c>/def/world/stamp.def</c> 及其引用的 <c>.btf</c> 网格。
/// <para>数据只经 <see cref="GamePaths.Vfs"/> 读取；单条损坏只告警并留空，不让整图加载失败。</para>
/// </summary>
public static class StampDefLoader {
    const string DefPath = "def/world/stamp.def";

    static StampTemplate?[] _templates = [];
    static bool _loaded;
    static int _invalidTemplates;

    /// <summary>模板槽数（含空洞，等于 stamp_count）。未加载时为 0。</summary>
    public static int Count {
        get {
            EnsureLoaded();
            return _templates.Length;
        }
    }

    /// <summary>按 stampNum 索引的模板数组；损坏/缺失的槽为 null。</summary>
    public static IReadOnlyList<StampTemplate?> Templates {
        get {
            EnsureLoaded();
            return _templates;
        }
    }

    public static int InvalidTemplateCount {
        get {
            EnsureLoaded();
            return _invalidTemplates;
        }
    }

    public static bool TryGet(int index, out StampTemplate template) {
        EnsureLoaded();
        if (index >= 0 && index < _templates.Length && _templates[index] is { } found) {
            template = found;
            return true;
        }

        template = null!;
        return false;
    }

    public static void EnsureLoaded() {
        if (_loaded) {
            return;
        }

        _loaded = true;
        _templates = [];
        _invalidTemplates = 0;

        if (!GamePaths.Vfs.Exists(DefPath)) {
            return;
        }

        try {
            var def = new DefReader("/" + DefPath);
            if (!def.keys.TryGetValue("stamp_count", out string? countText)
                || !int.TryParse(countText.Trim(), out int count)
                || count <= 0) {
                CoreLog.Warn($"StampDefLoader: '{DefPath}' missing or invalid stamp_count");
                return;
            }

            var templates = new StampTemplate?[count];
            for (int i = 0; i < count; i++) {
                if (!def.keys.TryGetValue($"stamp{i}", out string? raw) || string.IsNullOrWhiteSpace(raw)) {
                    CoreLog.Warn($"StampDefLoader: stamp{i} missing; leaving slot empty");
                    continue;
                }

                if (!TryParseEntry(raw, i, out string name, out string path)) {
                    _invalidTemplates++;
                    continue;
                }

                if (!TryLoadTemplate(name, path, out StampTemplate? template, out string error)) {
                    _invalidTemplates++;
                    CoreLog.Warn($"StampDefLoader: stamp{i} '{name}' skipped: {error}");
                    continue;
                }

                templates[i] = template;
            }

            _templates = templates;
        } catch (Exception e) {
            CoreLog.Warn($"StampDefLoader: failed to load '{DefPath}': {e.Message}");
            _templates = [];
        }
    }

    /// <summary>测试用：允许在重新挂载 VFS 后重新解析。</summary>
    public static void ResetForTests() {
        _loaded = false;
        _templates = [];
        _invalidTemplates = 0;
    }

    static bool TryParseEntry(string raw, int index, out string name, out string path) {
        name = "";
        path = "";
        string value = raw.Trim();
        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"') {
            value = value[1..^1];
        }

        string[] parts = value.Split('|');
        if (parts.Length != 2) {
            CoreLog.Warn($"StampDefLoader: stamp{index} does not have 2 attribute fields; skipping");
            return false;
        }

        name = parts[0].Trim();
        path = GamePaths.NormalizeRelativePath(parts[1].Trim());
        if (name.Length == 0 || path.Length == 0) {
            CoreLog.Warn($"StampDefLoader: stamp{index} has an empty name or path; skipping");
            return false;
        }

        return true;
    }

    static bool TryLoadTemplate(string name, string path, out StampTemplate? template, out string error) {
        template = null;
        error = "";

        if (!GamePaths.Vfs.Exists(path)) {
            error = $"missing '{path}'";
            return false;
        }

        byte[] bytes;
        try {
            using Stream stream = GamePaths.Vfs.OpenRead(path);
            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            bytes = memory.ToArray();
        } catch (Exception e) {
            error = $"read '{path}' failed: {e.Message}";
            return false;
        }

        if (bytes.Length < 2) {
            error = $"'{path}' is shorter than 2 bytes";
            return false;
        }

        int width = bytes[0];
        int height = bytes[1];
        if (width <= 0 || height <= 0) {
            error = $"'{path}' has invalid size {width}x{height}";
            return false;
        }

        int cellCount = width * height;
        if (bytes.Length < 2 + cellCount) {
            error = $"'{path}' has {bytes.Length - 2} cells, expected {cellCount} ({width}x{height})";
            return false;
        }

        var cells = new byte[cellCount];
        Array.Copy(bytes, 2, cells, 0, cellCount);
        for (int i = 0; i < cells.Length; i++) {
            if (cells[i] <= 15) {
                continue;
            }

            error = $"'{path}' cell {i} = {cells[i]} outside 0..15";
            return false;
        }

        template = new StampTemplate {
            Name = name,
            SourcePath = path,
            Width = width,
            Height = height,
            Cells = cells,
        };
        return true;
    }
}
