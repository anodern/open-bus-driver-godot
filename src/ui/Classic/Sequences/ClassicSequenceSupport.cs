using System;
using System.Globalization;
using System.Text.RegularExpressions;
using BusDriver.Core.Ui.Classic;
using Godot;

namespace BusDriver.UI.Classic {
    /// <summary>
    /// Small helpers shared by the two original screen animations (intro and loading).
    ///
    /// <para>The original runtime animated <c>.sii</c> view entities in place: a full-screen fade
    /// image got a new <c>AARRGGBB</c> colour, a group got a horizontal offset, and the per-frame
    /// update walked a timer through a small state machine. The helpers here reproduce exactly those
    /// primitives so both sequences stay data-driven (the layout/text still comes from the script).
    /// </para>
    /// </summary>
    internal static class ClassicSequenceSupport {
        public const float SmoothStepSeconds = 0.7f;

        static readonly Regex ColorAttribute = new("color=[0-9A-Fa-f]{8}", RegexOptions.Compiled);

        /// <summary>Smoothstep easing used by the original moving-group interpolation (<c>3t²−2t³</c>).</summary>
        public static float Smooth(float t) {
            float clamped = Math.Clamp(t, 0f, 1f);
            return clamped * clamped * (3f - 2f * clamped);
        }

        public static byte AlphaByte(float alpha) =>
            (byte)Math.Clamp((int)MathF.Round(Math.Clamp(alpha, 0f, 1f) * 255f), 0, 255);

        /// <summary>
        /// Replaces the eight-digit colour of a PML image with <c>alpha + rgb</c>. The original intro
        /// and loading screens build their fade layers exactly this way (white/black tinted copies of
        /// <c>white.mat</c> and <c>background.mat</c>).
        /// </summary>
        public static string TintImage(string text, float alpha, string rgb) {
            if (string.IsNullOrEmpty(text)) {
                return text;
            }

            string colour = AlphaByte(alpha).ToString("X2", CultureInfo.InvariantCulture) + rgb;
            return ColorAttribute.Replace(text, "color=" + colour, 1);
        }

        /// <summary>First view entity with the given original <c>id</c>, or <c>null</c>.</summary>
        public static ClassicUiEntity? FindById(ClassicUiDocument document, int id) {
            foreach (ClassicUiEntity entity in document.Units.Values) {
                if (entity.GetInt("id", int.MinValue) == id) {
                    return entity;
                }
            }

            return null;
        }

        /// <summary>First view entity with the given original <c>name</c>, or <c>null</c>.</summary>
        public static ClassicUiEntity? FindByName(ClassicUiDocument document, string name) {
            foreach (ClassicUiEntity entity in document.Units.Values) {
                if (string.Equals(entity.Get("name"), name, StringComparison.OrdinalIgnoreCase)) {
                    return entity;
                }
            }

            return null;
        }

        /// <summary>Hides a set of entities through the view's runtime animation map.</summary>
        public static void Hide(ClassicWindowView view, params ClassicUiEntity?[] entities) {
            foreach (ClassicUiEntity? entity in entities) {
                if (entity != null) {
                    view.Animate(entity).Hidden = true;
                }
            }
        }

        /// <summary>
        /// Converts an absolute 1024-space target coordinate into the <c>OffsetX</c> the view expects:
        /// the runtime offset is relative to the authored <c>coords_l</c>. Panels whose authored left
        /// is not zero (for example the mission-select bottom tier row at x=406) would be misplaced if
        /// the original moving-group target were assigned to <c>OffsetX</c> directly.
        /// </summary>
        public static float AbsoluteLeftOffset(ClassicUiEntity entity, float absoluteLeft) {
            float designLeft = entity.TryGetCoords(out ClassicUiRect coords) ? coords.Left : 0f;
            return absoluteLeft - designLeft;
        }

        /// <summary>
        /// Converts a y-up absolute top coordinate into the top-down <c>OffsetY</c> the view expects.
        /// The original scripts store <c>coords_t</c> with y growing upwards, while the draw list uses
        /// screen space, so the delta is negated.
        /// </summary>
        public static float AbsoluteTopOffset(ClassicUiEntity entity, float absoluteTop) {
            float designTop = entity.TryGetCoords(out ClassicUiRect coords) ? coords.Top : 0f;
            return -(absoluteTop - designTop);
        }

        /// <summary>Shows a set of entities (clears <c>Hidden</c> only, keeps offsets/alpha).</summary>
        public static void Show(ClassicWindowView view, params ClassicUiEntity?[] entities) {
            foreach (ClassicUiEntity? entity in entities) {
                if (entity != null) {
                    view.Animate(entity).Hidden = false;
                }
            }
        }

        /// <summary>Creates the shared classic asset/template/token context, or <c>null</c> when the data is absent.</summary>
        public static bool TryCreateContext(out ClassicUiTemplateSet templates, out ClassicUiTokens tokens,
            out ClassicUiAssets assets) {
            templates = null!;
            tokens = null!;
            assets = null!;
            try {
                templates = ClassicUiTemplateSet.LoadDefaults();
                tokens = new ClassicUiTokens(UiL10n.Locale);
                assets = new ClassicUiAssets();
                return true;
            } catch (Exception e) {
                GD.PushWarning($"[classic-sequence] UI template/token setup failed: {e.Message}");
                return false;
            }
        }
    }
}
