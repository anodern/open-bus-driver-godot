using System;
using System.Collections.Generic;
using System.Globalization;
using BusDriver.Core;

namespace BusDriver.Core.fs;

public sealed class BuildingDefEntry {
    public bool Enabled;
    public string PmdPath = "";
    public int LookIndex;

    /// <summary>
    /// True when <c>modelN</c> declared the look attribute (<c>"pmd | look | …"</c>). The engine then
    /// pins every piece to <see cref="LookIndex"/> instead of drawing a random look for that model.
    /// </summary>
    public bool HasFixedLook;

    /// <summary>Optional placement length along the edge in metres (0 = use the model's own Z span).</summary>
    public float PlacementLength;

    /// <summary>Optional collider length in metres (0 = use the model's own collider span).</summary>
    public float ColliderLength;
}

/// <summary>One <c>schemeN</c> entry of <c>building.def</c> (Buildings dialog scheme list).</summary>
public sealed class BuildingSchemeDef {
    /// <summary>Display name (e.g. <c>hotel02</c>).</summary>
    public string Name = "";

    /// <summary>Building model indices the scheme places along an edge (may be empty).</summary>
    public int[] ModelIndices = [];

    /// <summary>True when the shipped file declared this scheme.</summary>
    public bool Enabled => Name.Length > 0 && ModelIndices.Length > 0;
}

/// <summary>Maps building model indices to PMD paths from building.def.</summary>
public static class BuildingDefLoader {
    static BuildingDefEntry[] _models = [];
    static BuildingSchemeDef[] _schemes = [];
    static bool _loaded;

    public static bool HasCatalog {
        get {
            EnsureLoaded();
            foreach (var entry in _models) {
                if (entry.Enabled) {
                    return true;
                }
            }
            return false;
        }
    }

    public static void EnsureLoaded() {
        if (_loaded) {
            return;
        }
        _loaded = true;

        try {
            var def = new DefReader("/def/world/building.def");
            if (def.keys.TryGetValue("model_count", out var temp)) {
                LoadFromDef(def, int.Parse(temp), "model");
            }
            if (def.keys.TryGetValue("scheme_count", out var schemeCountText)) {
                LoadSchemes(def, int.Parse(schemeCountText));
            }
        } catch (Exception e) {
            CoreLog.Warn($"building.def load failed: {e.Message}");
        }
    }

    /// <summary>All <c>schemeN</c> entries (empty slots keep <see cref="BuildingSchemeDef.Enabled"/> false).</summary>
    public static IReadOnlyList<BuildingSchemeDef> Schemes {
        get {
            EnsureLoaded();
            return _schemes;
        }
    }

    public static BuildingSchemeDef? GetScheme(int index) {
        EnsureLoaded();
        if (index < 0 || index >= _schemes.Length) {
            return null;
        }
        return _schemes[index];
    }

    static void LoadSchemes(DefReader def, int count) {
        _schemes = new BuildingSchemeDef[count];
        for (int i = 0; i < count; i++) {
            if (!def.keys.TryGetValue("scheme" + i, out var temp) || temp.Trim() == "\"\"") {
                _schemes[i] = new BuildingSchemeDef();
                continue;
            }

            temp = temp.Trim().Trim('"').Trim();
            int bar = temp.IndexOf('|');
            string name = (bar >= 0 ? temp[..bar] : temp).Trim();
            string modelText = bar >= 0 ? temp[(bar + 1)..] : "";
            _schemes[i] = new BuildingSchemeDef {
                Name = name,
                ModelIndices = ParseSchemeModels(modelText),
            };
        }
    }

    /// <summary>
    /// Parses the model list of a <c>schemeN</c> row. The list is dash/space/comma separated model
    /// indices (e.g. <c>"2-6"</c> means models 2 and 6, not the range 2..6 — the def's model table has
    /// empty entries inside that range and the original generator's pool only contains the listed
    /// endpoints).
    /// </summary>
    static int[] ParseSchemeModels(string text) {
        var list = new List<int>();
        foreach (string token in text.Split(new[] { ' ', ',', '\t', ';', '-' }, StringSplitOptions.RemoveEmptyEntries)) {
            if (int.TryParse(token, out int single)) {
                list.Add(single);
            }
        }
        return list.ToArray();
    }

    static void LoadFromDef(DefReader def, int count, string prefix) {
        _models = new BuildingDefEntry[count];
        for (int i = 0; i < count; i++) {
            if (!def.keys.TryGetValue(prefix + i, out var temp) || temp == "\"\"") {
                _models[i] = new BuildingDefEntry();
                continue;
            }

            temp = temp.Trim().Trim('"').Trim();
            var parts = temp.Split('|');
            string pmd = parts[0].Trim();
            int look = 0;
            bool hasFixedLook = false;
            float placementLength = 0f;
            float colliderLength = 0f;
            if (parts.Length > 1) {
                hasFixedLook = true;
                if (int.TryParse(parts[1].Trim(), out int parsedLook)) {
                    look = parsedLook;
                }
            }
            if (parts.Length > 2) {
                _ = float.TryParse(parts[2].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out placementLength);
            }
            if (parts.Length > 3) {
                _ = float.TryParse(parts[3].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out colliderLength);
            }

            _models[i] = new BuildingDefEntry {
                Enabled = IsValidPmdPath(pmd),
                PmdPath = pmd,
                LookIndex = look,
                HasFixedLook = hasFixedLook,
                PlacementLength = placementLength,
                ColliderLength = colliderLength,
            };
        }
    }

    public static BuildingDefEntry? GetModel(byte modelNum) {
        EnsureLoaded();
        if (modelNum >= _models.Length) {
            return null;
        }

        var entry = _models[modelNum];
        if (!entry.Enabled) {
            return null;
        }
        return entry;
    }

    public static bool IsValidPmdPath(string? path) {
        if (string.IsNullOrWhiteSpace(path)) {
            return false;
        }
        return path.Contains('/') && path.EndsWith(".pmd", StringComparison.OrdinalIgnoreCase);
    }
}
