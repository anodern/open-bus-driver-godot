using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace BusDriver.Core.Ui.Classic {
    /// <summary>
    /// A rectangle used by the original UI layout: <c>coords_l/r/t/b</c> or <c>area_l/r/t/b</c>.
    /// The original coordinate system has its origin at the bottom-left and y grows upwards.
    /// </summary>
    public readonly struct ClassicUiRect {
        public ClassicUiRect(float left, float right, float top, float bottom) {
            Left = left;
            Right = right;
            Top = top;
            Bottom = bottom;
        }

        public float Left { get; }
        public float Right { get; }
        public float Top { get; }
        public float Bottom { get; }
        public float Width => Right - Left;
        public float Height => Top - Bottom;

        public override string ToString() =>
            string.Create(CultureInfo.InvariantCulture, $"({Left:0.###},{Bottom:0.###})-({Right:0.###},{Top:0.###})");
    }

    /// <summary>
    /// Helpers for the scalar values found in UI SII documents. Values are kept as text by
    /// <see cref="BusDriver.Core.fs.SiiNunit"/>; the original UI uses plain decimals and the SII
    /// <c>&amp;HEX</c> IEEE-754 form (for example <c>&amp;4327fffc</c> = 167.99998). <c>area_*</c>
    /// fields in <c>ghud.sii</c> can also be NaN (<c>&amp;ff7d87d7</c>) meaning "not set".
    /// </summary>
    public static class ClassicUiValue {
        /// <summary>Parses a decimal or <c>&amp;HEX</c> float. NaN/Infinity are returned as parsed.</summary>
        public static bool TryParseFloat(string? text, out float value) {
            value = 0f;
            if (string.IsNullOrWhiteSpace(text)) {
                return false;
            }

            string trimmed = text.Trim();
            if (trimmed[0] == '&' && trimmed.Length > 1) {
                if (uint.TryParse(trimmed.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint bits)) {
                    value = BitConverter.Int32BitsToSingle(unchecked((int)bits));
                    return true;
                }

                return false;
            }

            return float.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
        }

        /// <summary>True for the NaN/Infinity markers the original layout uses for "no rectangle".</summary>
        public static bool IsUnset(float value) => float.IsNaN(value) || float.IsInfinity(value);

        /// <summary>Strips the SII string quotes from a raw attribute value.</summary>
        public static string Unquote(string? raw) {
            if (string.IsNullOrEmpty(raw)) {
                return string.Empty;
            }

            string text = raw.Trim();
            if (text.Length >= 2 && text[0] == '"' && text[^1] == '"') {
                text = text[1..^1];
                // SII strings escape quotes with a backslash; the UI catalog never contains a
                // literal backslash-quote, but unescaping keeps names with quotes usable.
                text = text.Replace("\\\"", "\"", StringComparison.Ordinal);
            }

            return text;
        }

        /// <summary>
        /// Splits an original UI <c>value</c> attribute into template arguments. The value uses
        /// <c>|</c> as the separator and empty fields are significant (<c>a||b</c> has three
        /// arguments), so <see cref="StringSplitOptions.None"/> is intentional.
        /// </summary>
        public static IReadOnlyList<string> SplitArgs(string? value) {
            if (value == null) {
                return Array.Empty<string>();
            }

            if (value.Length == 0) {
                return new[] { string.Empty };
            }

            return value.Split('|');
        }
    }

    /// <summary>
    /// Template placeholder substitution. The original runtime formats each argument as
    /// <c>%0</c>, <c>%1</c>, … and replaces those tokens in the look PML; this helper reproduces the
    /// observable part of that behaviour (multi-digit indices included). <c>%%</c> escapes a literal
    /// percent sign and non-numeric placeholders such as <c>%s</c> are left untouched.
    /// </summary>
    public static class ClassicUiText {
        public static string ApplyTemplate(string? template, IReadOnlyList<string>? args) {
            if (string.IsNullOrEmpty(template)) {
                return string.Empty;
            }

            if (args == null || args.Count == 0) {
                args = Array.Empty<string>();
            }

            var sb = new StringBuilder(template.Length + 16);
            for (int i = 0; i < template.Length; i++) {
                char c = template[i];
                if (c != '%' || i + 1 >= template.Length) {
                    sb.Append(c);
                    continue;
                }

                if (template[i + 1] == '%') {
                    sb.Append('%');
                    i++;
                    continue;
                }

                int j = i + 1;
                int index = 0;
                bool hasDigits = false;
                while (j < template.Length && template[j] >= '0' && template[j] <= '9') {
                    // A runaway index would overflow; clamp at a generous limit and treat the rest
                    // as literal text. Real templates only use %0..%9.
                    if (index < 100000) {
                        index = index * 10 + (template[j] - '0');
                    }

                    hasDigits = true;
                    j++;
                }

                if (!hasDigits) {
                    sb.Append(c);
                    continue;
                }

                if (index < args.Count) {
                    sb.Append(args[index]);
                }

                i = j - 1;
            }

            return sb.ToString();
        }
    }
}
