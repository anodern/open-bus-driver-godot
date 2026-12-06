using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using BusDriver.Core;
using BusDriver.Core.Ui.Classic;
using Godot;

namespace BusDriver.UI.Classic {
    /// <summary>
    /// Resolves the <c>@@token@@</c> placeholders used by the original UI data:
    /// <c>@@menu_clr@@</c>-style colours come from <c>script/local_common.def</c>,
    /// <c>@@ui_play@@</c>-style strings go through <see cref="UiL10n"/>, and
    /// <c>@@encoding@@</c> becomes the current language's bitmap-font directory (for example
    /// <c>cp1252</c> or <c>bdmu</c>).
    /// </summary>
    public sealed class ClassicUiTokens {
        static readonly Regex TokenPattern = new("@@([A-Za-z0-9_]+)@@", RegexOptions.Compiled);
        static readonly Regex ColorPattern = new(
            @"^\s*([A-Za-z0-9_]+_clr[A-Za-z0-9_]*)\s*:\s*([0-9A-Fa-f]{6,8})\s*$",
            RegexOptions.Compiled | RegexOptions.Multiline);
        static readonly Regex EncodingPattern = new(
            "encoding\\s*:\\s*\"([^\"]+)\"", RegexOptions.Compiled);

        // A few original tokens are supplied by the game's window handlers rather than local.def
        // or the translated CSV catalog. English fallbacks keep classic screens readable instead of
        // rendering the raw token name.
        static readonly Dictionary<string, string> MissingTokenFallbacks = new(StringComparer.OrdinalIgnoreCase) {
            ["ui_nav_map"] = "Navigation Map",
            ["ui_speedomu"] = "Speedometer",
            ["ui_transmission"] = "Transmission",
            ["ui_view_dist"] = "View Distance",
            ["ui_clock"] = "Clock",
            ["ui_action"] = "Action",
            ["ui_primary"] = "Primary",
            ["ui_secondary"] = "Secondary",
            ["ui_enter_to_assign"] = "Press Enter to assign a new key or button.",
            ["ui_controls"] = "Controls",
        };

        readonly Dictionary<string, string> _colors = new(StringComparer.OrdinalIgnoreCase);
        readonly string _encoding;

        public ClassicUiTokens(string locale) {
            Locale = locale;
            LoadColors();
            _encoding = ReadEncoding(locale);
        }

        public string Locale { get; }
        public string Encoding => _encoding;
        public IReadOnlyDictionary<string, string> Colors => _colors;

        public string Resolve(string input) {
            if (string.IsNullOrEmpty(input) || input.IndexOf("@@", StringComparison.Ordinal) < 0) {
                return input;
            }

            return TokenPattern.Replace(input, match => ResolveToken(match.Groups[1].Value, match.Value));
        }

        /// <summary>
        /// The original focused main-menu button keeps its two white highlight bands but paints the
        /// background fill with the selection colour, producing the light blue focus stripes seen in
        /// the shipped menu. Only the first background token is replaced; the highlight bands and
        /// the label keep their normal colours.
        /// </summary>
        public string ApplySelectedBackground(string look) {
            const string normal = "@@menu_but_clr_n@@";
            const string selected = "@@menu_but_clr_s@@";
            int index = look.IndexOf(normal, StringComparison.Ordinal);
            if (index < 0) {
                return look;
            }

            // A mod may already ship an s_pml whose background uses the selection token; only
            // recolour the background when the normal token comes first.
            int selectedIndex = look.IndexOf(selected, StringComparison.Ordinal);
            if (selectedIndex >= 0 && selectedIndex < index) {
                return look;
            }

            return string.Concat(look.AsSpan(0, index), selected,
                look.AsSpan(index + normal.Length));
        }

        string ResolveToken(string token, string original) {
            if (token.Equals("encoding", StringComparison.OrdinalIgnoreCase)) {
                return _encoding;
            }

            if (_colors.TryGetValue(token, out string? color)) {
                return SwapRedBlue(color);
            }

            string translated = UiL10n.Tr(token, token);
            if (string.IsNullOrEmpty(translated) || translated == token) {
                // The original scripts are inconsistent about the case of handler tokens
                // (@@UI_hud_sitting@@ vs the CSV key ui_hud_sitting).
                string lower = token.ToLowerInvariant();
                if (lower != token) {
                    translated = UiL10n.Tr(lower, lower);
                }
            }

            if (string.IsNullOrEmpty(translated) || translated == token ||
                translated == token.ToLowerInvariant()) {
                return MissingTokenFallbacks.TryGetValue(token, out string? fallback) ? fallback : original;
            }

            return translated;
        }

        void LoadColors() {
            // Fallbacks matching the original local_common.def; the VFS document overrides them so
            // mods that change the look tokens are honoured.
            _colors["menu_clr"] = "FF82604C";
            _colors["menu_font_clr"] = "FF000000";
            _colors["menu_but_clr_n"] = "FFFFFFFF";
            _colors["menu_but_clr_n2"] = "FFE0E0E0";
            _colors["menu_but_clr_s"] = "FFE4C35E";
            _colors["hud_front_clr"] = "FF82604C";
            _colors["hud_barrel_clr"] = "FFFFFFFF";
            _colors["hud_emo_clr"] = "FF000000";
            _colors["hud_back_clr"] = "FF000000";
            _colors["hud_font_clr"] = "FF000000";
            _colors["hud_barrel_font_clr"] = "FF4B3C2A";
            _colors["hud_bar_clr"] = "FFE4C35E";
            _colors["hud_progress_clr"] = "FF009900";

            try {
                string path = "/script/local_common.def";
                if (!GamePaths.Vfs.Exists(path)) {
                    return;
                }

                using Stream stream = GamePaths.Vfs.OpenRead(path);
                using var reader = new StreamReader(stream);
                string text = reader.ReadToEnd();
                foreach (Match match in ColorPattern.Matches(text)) {
                    _colors[match.Groups[1].Value] = match.Groups[2].Value;
                }
            } catch (Exception e) {
                GD.PushWarning($"[classic-ui] failed to read local_common.def: {e.Message}");
            }
        }

        static string ReadEncoding(string locale) {
            if (string.IsNullOrEmpty(locale)) {
                return "cp1252";
            }

            try {
                string path = $"/script/{locale}/local.def";
                if (GamePaths.Vfs.Exists(path)) {
                    using Stream stream = GamePaths.Vfs.OpenRead(path);
                    using var reader = new StreamReader(stream);
                    string text = reader.ReadToEnd();
                    Match match = EncodingPattern.Match(text);
                    if (match.Success) {
                        return match.Groups[1].Value.Trim();
                    }
                }
            } catch (Exception e) {
                GD.PushWarning($"[classic-ui] failed to read encoding for '{locale}': {e.Message}");
            }

            return locale switch {
                "zh_cn" => "bdmu",
                "cs_cz" or "hu_hu" or "pl_pl" => "cp1250",
                "ru_ru" => "cp1251",
                _ => "cp1252",
            };
        }

        /// <summary>Convenience for tests/diagnostics: parse an AARRGGBB token value.</summary>
        public bool TryGetColor(string token, out ClassicUiColor color) =>
            ClassicUiColor.TryParse(
                _colors.TryGetValue(token, out string? value) ? SwapRedBlue(value) : null, out color);

        /// <summary>
        /// The original UI pipeline stores look colours as <c>0xAABBGGRR</c> (the D3D/UI colour
        /// order), so the token text has to be swapped before it can be used as a Godot
        /// <c>Color</c>. White/black are unaffected; the warm brown menu colour becomes the blue
        /// seen in the shipped screenshots.
        /// </summary>
        static string SwapRedBlue(string value) => ClassicUiColor.SwapRedBlueHex(value);
    }
}
