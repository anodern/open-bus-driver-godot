using System;
using System.Collections.Generic;
using BusDriver.Core.fs;
using BusDriver.Core.fs.units;
using BusDriver.Core.Vfs;
using SimpleJSON;

namespace BusDriver.Core.Ui.Classic {
    /// <summary>
    /// One look template from <c>/ui/template/*.sii</c> (<c>txt.N</c>, <c>btn.N</c>, <c>frm.N</c>,
    /// <c>sld.N</c>, <c>inp.N</c>). The original runtime loads these files separately from the screen
    /// scripts; <c>look_template</c> on a view names one of them.
    /// </summary>
    public sealed class ClassicUiTemplate {
        readonly Dictionary<string, string> _fields;

        internal ClassicUiTemplate(string className, string key, Dictionary<string, string> fields) {
            ClassName = className;
            Key = key;
            _fields = fields;
        }

        public string ClassName { get; }

        /// <summary>Template unit name such as <c>txt.3</c> or <c>btn.0</c>.</summary>
        public string Key { get; }

        public string Get(string field, string fallback = "") =>
            _fields.TryGetValue(field, out string? value) ? value : fallback;

        public bool Has(string field) => _fields.ContainsKey(field);

        public int GetInt(string field, int fallback = 0) =>
            int.TryParse(Get(field), System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out int value) ? value : fallback;

        public IReadOnlyDictionary<string, string> Fields => _fields;
    }

    /// <summary>
    /// All look templates from the five original template scripts. Class names are
    /// <c>ui::text_template</c>, <c>ui::button_template</c>, <c>ui::frame_template</c>,
    /// <c>ui::slider_template</c> and <c>ui::inputline_template</c>.
    /// </summary>
    public sealed class ClassicUiTemplateSet {
        readonly Dictionary<string, ClassicUiTemplate> _templates = new(StringComparer.Ordinal);

        public IReadOnlyDictionary<string, ClassicUiTemplate> Templates => _templates;

        /// <summary>Template scripts the original runtime reads at boot, in load order.</summary>
        public static readonly string[] DefaultPaths = {
            "/ui/template/text.sii",
            "/ui/template/button.sii",
            "/ui/template/frame.sii",
            "/ui/template/slider.sii",
            "/ui/template/inputline.sii",
        };

        public ClassicUiTemplate? Get(string key) =>
            key != null && _templates.TryGetValue(key, out ClassicUiTemplate? template) ? template : null;

        /// <summary>Adds the templates of one <c>SiiNunit</c> document, replacing duplicate keys.</summary>
        public void AddDocument(string text) {
            SiiNunit sii = SiiNunit.ParseText(text, CoreUnitFactory.Instance);
            foreach (KeyValuePair<string, Unit> pair in sii.unitMap) {
                Unit unit = pair.Value;
                string className = unit.ClassName ?? string.Empty;
                if (!className.EndsWith("_template", StringComparison.Ordinal)) {
                    continue;
                }

                _templates[unit.UnitName] = new ClassicUiTemplate(className, unit.UnitName,
                    ReadScalarFields(unit.rawData));
            }
        }

        public static ClassicUiTemplateSet ParseText(string text) {
            var set = new ClassicUiTemplateSet();
            set.AddDocument(text);
            return set;
        }

        /// <summary>Loads all five default template scripts through the game VFS.</summary>
        public static ClassicUiTemplateSet LoadDefaults(IVirtualFileSystem? vfs = null) {
            IVirtualFileSystem fileSystem = vfs ?? GamePaths.Vfs;
            var set = new ClassicUiTemplateSet();
            foreach (string path in DefaultPaths) {
                set.AddDocument(ReadAllText(fileSystem, path));
            }

            return set;
        }

        /// <summary>
        /// Resolves a view's <c>look_template</c> plus its template arguments into a PML string.
        /// Returns <c>null</c> when the template or the requested field is missing, so the renderer
        /// can fall back to the class default instead of drawing an empty rectangle.
        /// </summary>
        public string? Resolve(string lookKey, string field, IReadOnlyList<string> args) {
            ClassicUiTemplate? template = Get(lookKey);
            if (template == null || !template.Has(field)) {
                return null;
            }

            return ClassicUiText.ApplyTemplate(template.Get(field), args);
        }

        static string ReadAllText(IVirtualFileSystem vfs, string path) {
            using System.IO.Stream stream = vfs.OpenRead(GamePaths.NormalizeRelativePath(path));
            using var reader = new System.IO.StreamReader(stream);
            return reader.ReadToEnd();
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
    }
}
