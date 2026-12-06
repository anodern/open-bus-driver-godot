using System;
using System.Collections.Generic;

namespace BusDriver.Core.Ui.Classic {
    /// <summary>
    /// One view unit from an original UI script: <c>ui::window</c>, <c>ui::group</c>,
    /// <c>ui::text_common</c>, <c>ui_blinking_button</c>, … Keeps the raw attribute text so the
    /// renderer can decide how to interpret each class; only the common layout fields are exposed.
    /// </summary>
    public sealed class ClassicUiEntity {
        readonly Dictionary<string, string> _fields;
        readonly List<ClassicUiEntity> _children = new();
        internal ClassicUiEntity(string className, string name, Dictionary<string, string> fields,
            List<string> childNames) {
            ClassName = className;
            UnitName = name;
            _fields = fields;
            ChildNames = childNames;
        }

        public string ClassName { get; }
        public string UnitName { get; }
        public string Name => UnitName;
        public ClassicUiEntity? Parent { get; internal set; }
        public IReadOnlyList<ClassicUiEntity> Children => _children;
        public IReadOnlyDictionary<string, string> Fields => _fields;

        /// <summary>Child unit names exactly as listed by <c>my_children[i]</c> (unresolved).</summary>
        public IReadOnlyList<string> ChildNames { get; }

        public bool Has(string key) => _fields.ContainsKey(key);

        public string Get(string key, string fallback = "") =>
            _fields.TryGetValue(key, out string? value) ? value : fallback;

        public bool TryGet(string key, out string value) => _fields.TryGetValue(key, out value!);

        public float GetFloat(string key, float fallback = 0f) =>
            ClassicUiValue.TryParseFloat(Get(key), out float value) ? value : fallback;

        public int GetInt(string key, int fallback = 0) {
            string text = Get(key);
            return int.TryParse(text, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out int value) ? value : fallback;
        }

        public bool GetBool(string key, bool fallback = false) {
            string text = Get(key).Trim();
            if (text.Equals("true", StringComparison.OrdinalIgnoreCase) ||
                text.Equals("yes", StringComparison.OrdinalIgnoreCase) || text == "1") {
                return true;
            }

            if (text.Equals("false", StringComparison.OrdinalIgnoreCase) ||
                text.Equals("no", StringComparison.OrdinalIgnoreCase) || text == "0") {
                return false;
            }

            return fallback;
        }

        public bool IsWindow => string.Equals(ClassName, "ui::window", StringComparison.Ordinal);

        /// <summary>
        /// The <c>coords_*</c> rectangle. The original scripts always provide all four fields; a
        /// missing or non-finite value invalidates the rectangle instead of silently becoming zero.
        /// </summary>
        public bool TryGetCoords(out ClassicUiRect rect) => TryGetRect("coords", out rect);

        /// <summary>
        /// The <c>area_*</c> rectangle. In <c>ghud.sii</c> the area is sometimes all zeros, NaN or
        /// the editor's <c>&amp;ff7d87d7</c> "unset" sentinel to mean "not set"; those cases return
        /// <c>false</c> so callers fall back to <c>coords</c>.
        /// </summary>
        public bool TryGetArea(out ClassicUiRect rect) {
            if (!TryGetRect("area", out rect)) {
                return false;
            }

            if (rect.Left == 0f && rect.Right == 0f && rect.Top == 0f && rect.Bottom == 0f) {
                rect = default;
                return false;
            }

            // Some buttons carry a degenerate area (for example left=right=0 with top=bottom=-64)
            // instead of the all-zero sentinel. A zero-width/height rectangle can never be the
            // intended on-screen area, so fall back to coords like the all-zero case.
            if (rect.Width <= 0f || rect.Height <= 0f) {
                rect = default;
                return false;
            }

            // The shipped scripts use the same finite garbage value for all four corners when the
            // author never set an area; treat equal corners and absurd magnitudes as "unset".
            if (rect.Left == rect.Right && rect.Left == rect.Top && rect.Left == rect.Bottom) {
                rect = default;
                return false;
            }

            const float saneLimit = 1e6f;
            if (Math.Abs(rect.Left) > saneLimit || Math.Abs(rect.Right) > saneLimit ||
                Math.Abs(rect.Top) > saneLimit || Math.Abs(rect.Bottom) > saneLimit) {
                rect = default;
                return false;
            }

            return true;
        }

        bool TryGetRect(string prefix, out ClassicUiRect rect) {
            rect = default;
            if (!ClassicUiValue.TryParseFloat(Get(prefix + "_l"), out float left) ||
                !ClassicUiValue.TryParseFloat(Get(prefix + "_r"), out float right) ||
                !ClassicUiValue.TryParseFloat(Get(prefix + "_t"), out float top) ||
                !ClassicUiValue.TryParseFloat(Get(prefix + "_b"), out float bottom)) {
                return false;
            }

            if (ClassicUiValue.IsUnset(left) || ClassicUiValue.IsUnset(right) ||
                ClassicUiValue.IsUnset(top) || ClassicUiValue.IsUnset(bottom)) {
                return false;
            }

            rect = new ClassicUiRect(left, right, top, bottom);
            return true;
        }

        internal void AddChild(ClassicUiEntity child) {
            _children.Add(child);
            child.Parent = this;
        }

        public override string ToString() => $"{ClassName}:{UnitName}";
    }
}
