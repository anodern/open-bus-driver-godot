using BusDriver.Core.Ui.Classic;
using Godot;

namespace BusDriver.UI.Classic {
    /// <summary>
    /// Draws the classic HUD's scrolling LED description inside the authored
    /// <c>ui::portal</c> rectangle (<c>/ui/scroll.sii</c>). The original moves a single
    /// <c>txt.14</c> LED text line from the right of the text width to the far edge of the 586 px
    /// window; glyphs outside the portal are clipped here so the scrolling text cannot spill over
    /// the LED panel.
    /// </summary>
    public sealed class ClassicMessageScrollPainter {
        /// <summary>Font used by <c>scroll.sii</c> (<c>txt.14</c> - HUD LED left).</summary>
        public const string FontPath = "/font/led.font";
        const int Spacing = 1;

        /// <summary>Current scrolling message; an empty string draws nothing.</summary>
        public string Text { get; set; } = string.Empty;

        /// <summary>Horizontal offset in virtual canvas pixels relative to the portal left edge.</summary>
        public float OffsetX { get; set; }

        /// <summary>Draw color (white LED by default).</summary>
        public ClassicUiColor Color { get; set; } = new(255, 255, 255, 255);

        public bool HasText => !string.IsNullOrEmpty(Text);

        public void Draw(ClassicWindowCanvas canvas, ClassicDrawRect rect) {
            if (!HasText || canvas.Assets == null || rect.Width <= 0f || rect.Height <= 0f) {
                return;
            }

            ClassicFontFace? face = canvas.Assets.GetFace(FontPath);
            if (face == null) {
                return;
            }

            Color color = ToColor(Color);
            float penX = rect.Left + OffsetX;
            float top = rect.Top;
            foreach (char c in Text) {
                if (face.Info.Glyphs.TryGetValue(c, out ClassicGlyph glyph)) {
                    float advance = glyph.Advance + Spacing;
                    float glyphLeft = penX + glyph.OffsetX;
                    float visibleLeft = Math.Max(glyphLeft, rect.Left);
                    float visibleRight = Math.Min(glyphLeft + glyph.Width, rect.Right);
                    if (visibleRight > visibleLeft) {
                        float cropLeft = visibleLeft - glyphLeft;
                        var destination = new Rect2(
                            visibleLeft,
                            top + glyph.OffsetY,
                            visibleRight - visibleLeft,
                            glyph.Height);
                        var source = new Rect2(
                            glyph.X + cropLeft,
                            glyph.Y,
                            visibleRight - visibleLeft,
                            glyph.Height);
                        canvas.DrawTextureRectRegion(face.Atlas, destination, source, color);
                    }

                    penX += advance;
                    continue;
                }

                // The retail LED font is CP-1251 and has no CJK glyphs; the shared canvas falls
                // back to Noto for a localized description. Keep that fallback inside the portal by
                // drawing it only while its pen is visible, and advance by the font's pixel span.
                if (penX + face.Info.VertSpan >= rect.Left && penX <= rect.Right) {
                    canvas.DrawScrollFallback(c.ToString(), penX, top, face.Info.VertSpan, color);
                }

                penX += face.Info.VertSpan + Spacing;
            }
        }

        static Color ToColor(ClassicUiColor color) =>
            new(color.R / 255f, color.G / 255f, color.B / 255f, color.A / 255f);
    }
}
