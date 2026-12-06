using System;
using System.Collections.Generic;
using BusDriver.Core.fs;
using BusDriver.Core.fs.units;
using BusDriver.Core.Vfs;
using SimpleJSON;

namespace BusDriver.Core.Ui.Classic {
    /// <summary>
    /// Parsed original UI script (<c>/ui/main_menu.sii</c>, <c>/ui/ghud.sii</c>, …): the view
    /// entity tree plus the handler units that are not part of the tree. Parsing reuses the generic
    /// <see cref="SiiNunit"/> reader; only classes that look like UI views are materialised and all
    /// attributes stay as text until the renderer needs them.
    ///
    /// <para>The original files use absolute screen coordinates on a 1024×768 canvas with the
    /// origin at the bottom-left. This type deliberately does not convert coordinates; that belongs
    /// to the layout/render stage.</para>
    /// </summary>
    public sealed class ClassicUiDocument {
        readonly Dictionary<string, ClassicUiEntity> _units;
        readonly List<ClassicUiEntity> _windows = new();
        readonly List<ClassicUiEntity> _roots = new();
        readonly Dictionary<string, string> _handlers;
        readonly List<string> _missingReferences;

        ClassicUiDocument(string sourceName,
            Dictionary<string, ClassicUiEntity> units,
            List<ClassicUiEntity> windows,
            List<ClassicUiEntity> roots,
            Dictionary<string, string> handlers,
            List<string> missingReferences) {
            SourceName = sourceName;
            _units = units;
            _windows = windows;
            _roots = roots;
            _handlers = handlers;
            _missingReferences = missingReferences;
        }

        public string SourceName { get; }

        /// <summary>All view units keyed by SII unit name (including the leading dot when present).</summary>
        public IReadOnlyDictionary<string, ClassicUiEntity> Units => _units;

        /// <summary>Top-level <c>ui::window</c> units in declaration order.</summary>
        public IReadOnlyList<ClassicUiEntity> Windows => _windows;

        /// <summary>All parentless view units; normally identical to <see cref="Windows"/>.</summary>
        public IReadOnlyList<ClassicUiEntity> Roots => _roots;

        /// <summary>Non-view units such as <c>main_menu</c> or <c>game_hud</c>, keyed by unit name.</summary>
        public IReadOnlyDictionary<string, string> Handlers => _handlers;

        /// <summary>Child references that did not resolve to a unit in this document.</summary>
        public IReadOnlyList<string> MissingReferences => _missingReferences;

        public ClassicUiEntity? Find(string unitName) =>
            _units.TryGetValue(unitName, out ClassicUiEntity? entity) ? entity : null;

        public static ClassicUiDocument ParseText(string text, string sourceName = "<memory>") =>
            Build(SiiNunit.ParseText(text, CoreUnitFactory.Instance), sourceName);

        /// <summary>Reads and parses a UI script through the game VFS.</summary>
        public static ClassicUiDocument Load(string path, IVirtualFileSystem? vfs = null) {
            IVirtualFileSystem fileSystem = vfs ?? GamePaths.Vfs;
            return Build(new SiiNunit(path, CoreUnitFactory.Instance, fileSystem), path);
        }

        static ClassicUiDocument Build(SiiNunit sii, string sourceName) {
            var units = new Dictionary<string, ClassicUiEntity>(StringComparer.Ordinal);
            var handlers = new Dictionary<string, string>(StringComparer.Ordinal);
            var missing = new List<string>();

            // Materialise view units and remember handler units by class. The generic parser stores
            // every unit in unitMap, including the named handler elements.
            foreach (KeyValuePair<string, Unit> pair in sii.unitMap) {
                Unit unit = pair.Value;
                string className = unit.ClassName ?? string.Empty;
                if (!IsViewClass(className)) {
                    handlers[unit.UnitName] = className;
                    continue;
                }

                Dictionary<string, string> fields = ReadScalarFields(unit.rawData);
                List<string> children = ReadChildReferences(unit.rawData);
                units[unit.UnitName] = new ClassicUiEntity(className, unit.UnitName, fields, children);
            }

            // Link the tree. A view can be referenced by exactly one parent; the first reference
            // wins so a malformed file cannot corrupt an already linked subtree.
            foreach (ClassicUiEntity entity in units.Values) {
                foreach (string childName in entity.ChildNames) {
                    if (!units.TryGetValue(childName, out ClassicUiEntity? child)) {
                        missing.Add($"{entity.UnitName} -> {childName}");
                        continue;
                    }

                    if (child.Parent == null) {
                        entity.AddChild(child);
                    }
                }
            }

            var roots = new List<ClassicUiEntity>();
            var windows = new List<ClassicUiEntity>();
            foreach (ClassicUiEntity entity in units.Values) {
                if (entity.Parent != null) {
                    continue;
                }

                roots.Add(entity);
                if (entity.IsWindow) {
                    windows.Add(entity);
                }
            }

            // unitMap is a Dictionary, so restore declaration order for deterministic tests: the
            // SII parser assigns names in file order; sorting by name would be wrong for windows.
            roots.Sort((a, b) => CompareDeclarationOrder(a, b));
            windows.Sort((a, b) => CompareDeclarationOrder(a, b));

            return new ClassicUiDocument(sourceName, units, windows, roots, handlers, missing);
        }

        static int CompareDeclarationOrder(ClassicUiEntity a, ClassicUiEntity b) {
            // The original files name entities .entity0, .entity1, … or _nameless.*; keeping a
            // stable string order is enough for determinism and matches the declaration order for
            // the .entityN convention.
            return string.CompareOrdinal(a.UnitName, b.UnitName);
        }

        static Dictionary<string, string> ReadScalarFields(JSONObject? rawData) {
            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            if (rawData is null) {
                return fields;
            }

            foreach (KeyValuePair<string, JSONNode> pair in rawData.Linq) {
                if (pair.Value is null || pair.Value.IsArray) {
                    continue;
                }

                fields[pair.Key] = ClassicUiValue.Unquote(pair.Value.Value);
            }

            return fields;
        }

        static List<string> ReadChildReferences(JSONObject? rawData) {
            var children = new List<string>();
            if (rawData is null) {
                return children;
            }

            JSONNode? node = rawData["my_children"];
            if (node is null) {
                return children;
            }

            if (node.IsArray) {
                for (int i = 0; i < node.Count; i++) {
                    JSONNode? child = node[i];
                    if (child is not null) {
                        children.Add(ClassicUiValue.Unquote(child.Value));
                    }
                }

                return children;
            }

            string single = ClassicUiValue.Unquote(node.Value);
            // A bare "my_children: 0" is the declared count, not a reference. Real references are
            // unit names (".entity1", "_nameless.x") and never pure digits.
            if (single.Length > 0 && !IsAllDigits(single)) {
                children.Add(single);
            }

            return children;
        }

        static bool IsAllDigits(string text) {
            foreach (char c in text) {
                if (c < '0' || c > '9') {
                    return false;
                }
            }

            return text.Length > 0;
        }

        /// <summary>
        /// True for units that are view nodes. The original scripts use <c>ui::window</c>-style names
        /// and legacy underscore classes such as <c>ui_blinking_button</c>; handler units are named
        /// after the screen (<c>main_menu</c>, <c>game_hud</c>) and are not views.
        /// </summary>
        public static bool IsViewClass(string className) {
            if (string.IsNullOrEmpty(className)) {
                return false;
            }

            if (className.StartsWith("ui.handler", StringComparison.Ordinal) ||
                className.StartsWith("ui::handler", StringComparison.Ordinal)) {
                return false;
            }

            return className.StartsWith("ui::", StringComparison.Ordinal) ||
                   className.StartsWith("ui_", StringComparison.Ordinal) ||
                   className.StartsWith("ui.", StringComparison.Ordinal);
        }
    }
}
