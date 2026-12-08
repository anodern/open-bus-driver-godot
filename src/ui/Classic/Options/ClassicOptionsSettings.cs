using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using BusDriver.Core.Ui.Classic;
using Godot;

namespace BusDriver.UI.Classic {
    /// <summary>
    /// Connects the original options-page rows to the ported console variables. The row ids and
    /// labels come from <c>/ui/options/*.sii</c>; this class only owns the value semantics:
    /// a row's display string, what the arrows cycle through, and the cvar each change writes.
    ///
    /// <para>The original scripts decide the layout; the values were supplied by the game's window
    /// handler at runtime. Keeping the mapping here means the classic pages can round-trip the same
    /// <c>config.cfg</c> cvars as the modern options screen while remaining a pure display layer for
    /// layout. Values are written immediately, so reopening the screen reads the current cvar.</para>
    /// </summary>
    public sealed class ClassicOptionsSettings {
        static readonly (int Width, int Height)[] Resolutions = {
            (1024, 768), (1280, 720), (1280, 800), (1280, 1024), (1366, 768), (1440, 900),
            (1600, 900), (1680, 1050), (1600, 1200), (1920, 1080), (1920, 1200), (2560, 1440),
        };

        static readonly int[] RefreshRates = { 60, 75, 100, 120, 144, 165, 240 };
        static readonly int[] MsaaValues = { 0, 2, 4, 8 };
        static readonly float[] AnisotropyValues = { 0f, 0.25f, 0.5f, 1f };

        static readonly string[] Touched = {
            "r_mode", "r_fullscreen", "r_msaa", "g_quality", "g_reflection", "r_texture_detail",
            "r_anisotropy_factor", "s_music_enabled", "s_music_volume", "s_sfx_enabled",
            "s_sfx_volume", "s_reverse_stereo", "g_lang", "g_show_map_classic", "g_mph", "g_clock_24",
            "r_path", "i_feedback", "i_force_gain", "g_steering_func_param", "g_joy_axis_steer",
            "g_joy_axis_steer_dz", "g_joy_axis_throttle", "g_joy_axis_throttle_dz",
            "g_joy_axis_brake", "g_joy_axis_brake_dz",
        };

        readonly int _refreshIndex;
        bool _manualTransmission;

        public ClassicOptionsSettings() {
            _refreshIndex = NearestIndex(RefreshRates, DisplayRefreshRate());
            _manualTransmission = false;
        }

        public ClassicOptionsPage Page { get; set; } = ClassicOptionsPage.Display;

        /// <summary>True whenever a value was written; the owner can rebuild the draw list.</summary>
        public bool Changed { get; private set; }

        public static IReadOnlyList<string> TouchedCvars => Touched;

        public Dictionary<string, string> Snapshot() {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string name in Touched) {
                result[name] = UiSettings.GetString(name);
            }

            return result;
        }

        public void Restore(IReadOnlyDictionary<string, string> snapshot) {
            foreach (string name in Touched) {
                if (snapshot.TryGetValue(name, out string? value)) {
                    UiSettings.SetString(name, value);
                }
            }

            Changed = false;
        }

        public void ClearChanged() {
            Changed = false;
        }

        // ---------------------------------------------------------------- display

        public string? TextFor(ClassicUiEntity entity) {
            int id = entity.GetInt("id", 0);
            return Page switch {
                ClassicOptionsPage.Display => DisplayText(id),
                ClassicOptionsPage.Audio => AudioText(id),
                ClassicOptionsPage.Controller => ControllerText(id),
                ClassicOptionsPage.Gameplay => GameplayText(id),
                _ => null,
            };
        }

        string? ControllerText(int id) => id switch {
            130 => OnOff(UiSettings.GetBool("i_feedback", true)),
            230 => Percent(UiSettings.GetFloat("i_force_gain", 1f)),
            430 => Percent(UiSettings.GetFloat("g_steering_func_param", 0.1f)),
            530 => AxisName(UiSettings.GetInt("g_joy_axis_steer", 0)),
            630 => Percent(UiSettings.GetFloat("g_joy_axis_steer_dz", 0f)),
            730 => AxisName(UiSettings.GetInt("g_joy_axis_throttle", 0)),
            830 => Percent(UiSettings.GetFloat("g_joy_axis_throttle_dz", 0f)),
            930 => AxisName(UiSettings.GetInt("g_joy_axis_brake", 0)),
            1030 => Percent(UiSettings.GetFloat("g_joy_axis_brake_dz", 0f)),
            _ => null,
        };

        string? DisplayText(int id) => id switch {
            130 => FormatResolution(CurrentResolution()),
            230 => RefreshRates[_refreshIndex] + " Hz",
            330 => OnOff(UiSettings.GetBool("r_fullscreen", true)),
            430 => QualityLabel(UiSettings.GetInt("g_quality", 2)),
            530 => StepLabel(UiSettings.GetInt("g_reflection", 0), "OFF", "LOW", "MEDIUM", "HIGH"),
            630 => StepLabel(UiSettings.GetInt("r_texture_detail", 0), "LOW", "MEDIUM", "HIGH", "ORIGINAL"),
            730 => AnisotropyLabel(),
            830 => StepLabel(NearestIndex(MsaaValues, UiSettings.GetInt("r_msaa", 4)), "OFF", "2x", "4x", "8x"),
            _ => null,
        };

        string? AudioText(int id) => id switch {
            130 => Percent(UiSettings.GetFloat("s_sfx_volume", 1f)),
            230 => Percent(UiSettings.GetFloat("s_music_volume", 0.8f)),
            330 => OnOff(UiSettings.GetBool("s_reverse_stereo", false)),
            430 => OnOff(UiSettings.GetBool("s_sfx_enabled", true)),
            530 => OnOff(UiSettings.GetBool("s_music_enabled", true)),
            _ => null,
        };

        string? GameplayText(int id) => id switch {
            130 => LanguageName(UiSettings.GetString("g_lang", UiL10n.Locale)),
            230 => OnOff(UiSettings.GetBool("g_show_map_classic", true)),
            330 => UiSettings.GetBool("g_mph", true) ? "MPH" : "KM/H",
            430 => _manualTransmission ? "Manual" : "Auto",
            630 => UiSettings.GetBool("g_clock_24", false) ? "24H" : "12H",
            _ => null,
        };

        public float SliderFraction(int id) {
            if (Page != ClassicOptionsPage.Gameplay || id != 530) {
                return 0f;
            }

            int value = Math.Clamp(UiSettings.GetInt("r_path", 5), 1, 10);
            return (value - 1) / 9f;
        }

        // ---------------------------------------------------------------- activation

        /// <summary>
        /// Applies the arrow/value-button action for a page row. <paramref name="delta"/> is -1 for
        /// the left arrow, +1 for the right arrow or a click on the value button.
        /// </summary>
        public bool Activate(int id, int delta) {
            bool handled = Page switch {
                ClassicOptionsPage.Display => ActivateDisplay(id, delta),
                ClassicOptionsPage.Audio => ActivateAudio(id, delta),
                ClassicOptionsPage.Controller => ActivateController(id, delta),
                ClassicOptionsPage.Gameplay => ActivateGameplay(id, delta),
                _ => false,
            };

            Changed |= handled;
            return handled;
        }

        public bool DragSlider(int id, float fraction) {
            if (Page != ClassicOptionsPage.Gameplay || id != 530) {
                return false;
            }

            int value = Math.Clamp(1 + (int)MathF.Round(fraction * 9f), 1, 10);
            bool changed = UiSettings.SetInt("r_path", value);
            Changed |= changed;
            return changed;
        }

        bool ActivateDisplay(int id, int delta) {
            switch (id) {
                case 110:
                case 120:
                case 130:
                    return AdjustResolution(delta);
                case 210:
                case 220:
                case 230:
                    return AdjustRefresh(delta);
                case 310:
                case 320:
                case 330:
                    return UiSettings.SetBool("r_fullscreen", !UiSettings.GetBool("r_fullscreen", true));
                case 410:
                case 420:
                case 430:
                    return AdjustInt("g_quality", 0, 3, delta);
                case 510:
                case 520:
                case 530:
                    return AdjustInt("g_reflection", 0, 3, delta);
                case 610:
                case 620:
                case 630:
                    return AdjustInt("r_texture_detail", 0, 3, delta);
                case 710:
                case 720:
                case 730:
                    return AdjustAnisotropy(delta);
                case 810:
                case 820:
                case 830:
                    return AdjustChoice(MsaaValues, "r_msaa", delta);
                case 1000:
                    return Apply();
                default:
                    return false;
            }
        }

        bool ActivateAudio(int id, int delta) {
            switch (id) {
                case 110:
                case 120:
                case 130:
                    return AdjustFloat("s_sfx_volume", 0f, 1f, 0.1f * delta);
                case 210:
                case 220:
                case 230:
                    return AdjustFloat("s_music_volume", 0f, 1f, 0.1f * delta);
                case 310:
                case 320:
                case 330:
                    return UiSettings.SetBool("s_reverse_stereo", !UiSettings.GetBool("s_reverse_stereo"));
                case 410:
                case 420:
                case 430:
                    return UiSettings.SetBool("s_sfx_enabled", !UiSettings.GetBool("s_sfx_enabled", true));
                case 510:
                case 520:
                case 530:
                    return UiSettings.SetBool("s_music_enabled", !UiSettings.GetBool("s_music_enabled", true));
                default:
                    return false;
            }
        }

        bool ActivateController(int id, int delta) {
            switch (id) {
                case 110:
                case 120:
                case 130:
                    return UiSettings.SetBool("i_feedback", !UiSettings.GetBool("i_feedback", true));
                case 210:
                case 220:
                case 230:
                    return AdjustFloat("i_force_gain", 0f, 1f, 0.1f * delta);
                case 410:
                case 420:
                case 430:
                    return AdjustFloat("g_steering_func_param", 0f, 1f, 0.1f * delta);
                case 510:
                case 520:
                case 530:
                    return AdjustAxis("g_joy_axis_steer", delta);
                case 610:
                case 620:
                case 630:
                    return AdjustFloat("g_joy_axis_steer_dz", 0f, 1f, 0.1f * delta);
                case 710:
                case 720:
                case 730:
                    return AdjustAxis("g_joy_axis_throttle", delta);
                case 810:
                case 820:
                case 830:
                    return AdjustFloat("g_joy_axis_throttle_dz", 0f, 1f, 0.1f * delta);
                case 910:
                case 920:
                case 930:
                    return AdjustAxis("g_joy_axis_brake", delta);
                case 1010:
                case 1020:
                case 1030:
                    return AdjustFloat("g_joy_axis_brake_dz", 0f, 1f, 0.1f * delta);
                default:
                    return false;
            }
        }

        bool ActivateGameplay(int id, int delta) {
            switch (id) {
                case 110:
                case 120:
                case 130:
                    return AdjustLanguage(delta);
                case 210:
                case 220:
                case 230:
                    return UiSettings.SetBool("g_show_map_classic",
                        !UiSettings.GetBool("g_show_map_classic", true));
                case 310:
                case 320:
                case 330:
                    return UiSettings.SetBool("g_mph", !UiSettings.GetBool("g_mph", true));
                case 410:
                case 420:
                case 430:
                    _manualTransmission = !_manualTransmission;
                    return true;
                case 510:
                case 520:
                    return AdjustInt("r_path", 1, 10, delta);
                case 610:
                case 620:
                case 630:
                    return UiSettings.SetBool("g_clock_24", !UiSettings.GetBool("g_clock_24"));
                default:
                    return false;
            }
        }

        public bool Apply() {
            bool saved = UiSettings.Save();
            UiSettings.ApplyAudioFromCvars();
            return saved;
        }

        // ---------------------------------------------------------------- values

        bool AdjustResolution(int delta) {
            if (delta == 0) {
                return false;
            }

            (int width, int height) = CurrentResolution();
            int current = Array.FindIndex(Resolutions, size => size == (width, height));
            bool custom = current < 0;
            int count = Resolutions.Length + (custom ? 1 : 0);
            int slot = custom ? Resolutions.Length : current;
            int next = (slot + delta + count) % count;
            if (next == Resolutions.Length) {
                // The current mode is not in the preset list; keep it as the "custom" entry.
                return false;
            }

            (width, height) = Resolutions[next];
            return UiSettings.SetString("r_mode", $"{width}x{height}x32x0");
        }

        bool AdjustRefresh(int delta) {
            if (delta == 0) {
                return false;
            }

            // There is no refresh-rate cvar in the original config; the value is informational and
            // session-local, like the original handler's display-mode enumeration.
            _refreshIndexField = (_refreshIndexField + delta + RefreshRates.Length) % RefreshRates.Length;
            return true;
        }

        int _refreshIndexField {
            get => _refreshIndexOverride ?? _refreshIndex;
            set => _refreshIndexOverride = value;
        }

        int? _refreshIndexOverride;

        bool AdjustInt(string cvar, int min, int max, int delta) {
            if (delta == 0) {
                return false;
            }

            int value = Math.Clamp(UiSettings.GetInt(cvar, min) + delta, min, max);
            return UiSettings.SetInt(cvar, value);
        }

        bool AdjustFloat(string cvar, float min, float max, float delta) {
            if (Math.Abs(delta) < 0.0001f) {
                return false;
            }

            float value = Math.Clamp(UiSettings.GetFloat(cvar, min) + delta, min, max);
            value = MathF.Round(value * 10f) / 10f;
            if (Math.Abs(value - UiSettings.GetFloat(cvar, min)) < 0.0001f) {
                return false;
            }

            bool ok = UiSettings.SetFloat(cvar, value);
            if (ok) {
                UiSettings.ApplyAudioFromCvars();
            }

            return ok;
        }

        bool AdjustAxis(string cvar, int delta) {
            if (delta == 0) {
                return false;
            }

            int value = UiSettings.GetInt(cvar, 0);
            value = (value + delta) % 8;
            if (value < 0) {
                value += 8;
            }

            return UiSettings.SetInt(cvar, value);
        }

        bool AdjustChoice(int[] values, string cvar, int delta) {
            if (delta == 0) {
                return false;
            }

            int current = NearestIndex(values, UiSettings.GetInt(cvar, values[0]));
            current = (current + delta + values.Length) % values.Length;
            return UiSettings.SetInt(cvar, values[current]);
        }

        bool AdjustAnisotropy(int delta) {
            if (delta == 0) {
                return false;
            }

            float current = UiSettings.GetFloat("r_anisotropy_factor", 0.25f);
            int index = 0;
            float best = float.MaxValue;
            for (int i = 0; i < AnisotropyValues.Length; i++) {
                float distance = Math.Abs(AnisotropyValues[i] - current);
                if (distance < best) {
                    best = distance;
                    index = i;
                }
            }

            index = (index + delta + AnisotropyValues.Length) % AnisotropyValues.Length;
            return UiSettings.SetFloat("r_anisotropy_factor", AnisotropyValues[index]);
        }

        bool AdjustLanguage(int delta) {
            if (delta == 0) {
                return false;
            }

            IReadOnlyList<string> locales = UiL10n.SupportedLocales;
            if (locales.Count == 0) {
                return false;
            }

            string current = UiSettings.GetString("g_lang", UiL10n.Locale);
            int index = 0;
            for (int i = 0; i < locales.Count; i++) {
                if (string.Equals(locales[i], current, StringComparison.OrdinalIgnoreCase)) {
                    index = i;
                    break;
                }
            }

            index = (index + delta + locales.Count) % locales.Count;
            return UiSettings.SetString("g_lang", locales[index]);
        }

        (int Width, int Height) CurrentResolution() {
            string mode = UiSettings.GetString("r_mode", "800x600x32x0");
            string[] parts = mode.Split('x');
            if (parts.Length >= 2 &&
                int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int width) &&
                int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int height) &&
                width > 0 && height > 0) {
                return (width, height);
            }

            return (800, 600);
        }

        static string FormatResolution((int Width, int Height) size) =>
            $"{size.Width.ToString(CultureInfo.InvariantCulture)} x {size.Height.ToString(CultureInfo.InvariantCulture)}";

        static string AxisName(int axis) {
            string[] names = { "X Axis", "Y Axis", "Z Axis", "RX Axis", "RY Axis", "RZ Axis", "Slider 0", "Slider 1" };
            return names[Math.Clamp(axis, 0, names.Length - 1)];
        }

        static string Percent(float value) =>
            Math.Clamp((int)MathF.Round(value * 100f), 0, 100).ToString(CultureInfo.InvariantCulture) + "%";

        static string OnOff(bool value) => UiL10n.Tr(value ? "ui_on" : "ui_off", value ? "ON" : "OFF");

        static string QualityLabel(int value) => value switch {
            <= 0 => UiL10n.Tr("ui_low", "LOW"),
            1 => UiL10n.Tr("ui_medium", "MEDIUM"),
            2 => UiL10n.Tr("ui_high", "HIGH"),
            _ => "Custom",
        };

        static string StepLabel(int value, params string[] labels) =>
            UiL10n.Tr("ui_" + labels[Math.Clamp(value, 0, labels.Length - 1)].ToLowerInvariant(),
                labels[Math.Clamp(value, 0, labels.Length - 1)]);

        string AnisotropyLabel() {
            int index = 0;
            float best = float.MaxValue;
            float current = UiSettings.GetFloat("r_anisotropy_factor", 0.25f);
            for (int i = 0; i < AnisotropyValues.Length; i++) {
                float distance = Math.Abs(AnisotropyValues[i] - current);
                if (distance < best) {
                    best = distance;
                    index = i;
                }
            }

            string[] keys = { "ui_anisotropy_off", "ui_anisotropy_low", "ui_anisotropy_medium", "ui_anisotropy_high" };
            string[] fallback = { "OFF", "LOW", "MEDIUM", "HIGH" };
            return UiL10n.Tr(keys[index], fallback[index]);
        }

        static string LanguageName(string locale) => locale switch {
            "en_us" => "English",
            "en_gb" => "English (UK)",
            "de_de" => "Deutsch",
            "fr_fr" => "Français",
            "it_it" => "Italiano",
            "es_es" => "Español",
            "nl_nl" => "Nederlands",
            "pl_pl" => "Polski",
            "cs_cz" => "Čeština",
            "hu_hu" => "Magyar",
            "ru_ru" => "Русский",
            "zh_cn" => "简体中文",
            _ => locale,
        };

        static int DisplayRefreshRate() {
            try {
                float rate = DisplayServer.ScreenGetRefreshRate();
                if (rate >= 30f && rate <= 500f) {
                    return (int)MathF.Round(rate);
                }
            } catch (Exception) {
                // Headless servers do not expose a screen; fall back to the original 60 Hz.
            }

            return 60;
        }

        static int NearestIndex(int[] values, int target) {
            int best = 0;
            int distance = int.MaxValue;
            for (int i = 0; i < values.Length; i++) {
                int current = Math.Abs(values[i] - target);
                if (current < distance) {
                    distance = current;
                    best = i;
                }
            }

            return best;
        }

        static int NearestIndex(float[] values, float target) {
            int best = 0;
            float distance = float.MaxValue;
            for (int i = 0; i < values.Length; i++) {
                float current = Math.Abs(values[i] - target);
                if (current < distance) {
                    distance = current;
                    best = i;
                }
            }

            return best;
        }
    }
}
