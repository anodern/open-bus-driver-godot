using System;
using System.Globalization;
using System.Text;

namespace BusDriver.Core.Ui.Classic {
    /// <summary>
    /// Builds the PML used by a <c>ui::frame_common</c> unit from an original
    /// <c>frm.N</c> template. The template stores only three tile materials (corner, horizontal
    /// line, vertical line) and a colour; the original runtime stretches those tiles around the
    /// unit's rectangle. This helper reproduces that composition so the same crop/mirror rules in
    /// <see cref="ClassicPmlLayout"/> apply to menu frames and dialogs.
    ///
    /// <para>The border is an <b>8 px band inside the rectangle</b>, composed exactly like the
    /// shipped <c>btn.N</c> borders: the 16×16 corner blob is cut to one quadrant per corner
    /// (<c>left/right/top/bottom = 0.5</c>) and the 16 px line textures are cut in half. The
    /// half-crop selects the band that starts at the panel edge and fades inward, so the darkest
    /// part of the shadow sits on the border and the corners stay rounded instead of painting the
    /// whole 16×16 blob inside the panel.</para>
    /// </summary>
    public static class ClassicUiFramePml {
        /// <summary>Visible thickness of the frame border (half of the 16 px corner texture).</summary>
        public const int BorderSize = 8;

        public static string Build(ClassicUiTemplate? template, float width, float height) {
            if (template == null || width <= 0f || height <= 0f) {
                return string.Empty;
            }

            string corner = template.Get("corner");
            string hline = template.Get("hline");
            string vline = template.Get("vline");
            if (corner.Length == 0 || hline.Length == 0 || vline.Length == 0) {
                return string.Empty;
            }

            var sb = new StringBuilder(512);
            string color = ClassicUiColor.SwapRedBlueHex(template.Get("color"));
            if (color.Length > 0) {
                sb.Append("<color value=").Append(color).Append('>');
            }

            float right = Math.Max(0f, width - BorderSize);
            float bottom = Math.Max(0f, height - BorderSize);

            // Same order as the button templates: four corners, then the two vertical strips,
            // then the two horizontal strips. The crops name the quadrant that touches the corner.
            Image(sb, corner, 0f, 0f, "left=0.5 top=0.5");
            Image(sb, corner, 0f, bottom, "left=0.5 bottom=0.5");
            Image(sb, corner, right, bottom, "right=0.5 bottom=0.5");
            Image(sb, corner, right, 0f, "right=0.5 top=0.5");

            if (width > BorderSize * 2f) {
                float lineWidth = width - BorderSize * 2f;
                Image(sb, hline, BorderSize, 0f, $"top=0.5 width={Num(lineWidth)}");
                Image(sb, hline, BorderSize, bottom, $"bottom=0.5 width={Num(lineWidth)}");
            }

            if (height > BorderSize * 2f) {
                float lineHeight = height - BorderSize * 2f;
                Image(sb, vline, 0f, BorderSize, $"left=0.5 height={Num(lineHeight)}");
                Image(sb, vline, right, BorderSize, $"right=0.5 height={Num(lineHeight)}");
            }

            return sb.ToString();
        }

        static void Image(StringBuilder sb, string src, float x, float y, string attributes) {
            sb.Append("<ret><offset hshift=").Append(Num(x)).Append(" vshift=").Append(Num(y))
                .Append("><img src=").Append(src);
            if (attributes.Length > 0) {
                sb.Append(' ').Append(attributes);
            }

            sb.Append('>');
        }

        static string Num(float value) => value.ToString("0.###", CultureInfo.InvariantCulture);
    }
}
