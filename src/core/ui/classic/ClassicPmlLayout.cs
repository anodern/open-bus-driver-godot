using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace BusDriver.Core.Ui.Classic {
    /// <summary>ARGB colour used by the original PML (<c>0xAARRGGBB</c>, six-digit RGB accepted).</summary>
    public readonly struct ClassicUiColor {
        public ClassicUiColor(byte a, byte r, byte g, byte b) {
            A = a;
            R = r;
            G = g;
            B = b;
        }

        public byte A { get; }
        public byte R { get; }
        public byte G { get; }
        public byte B { get; }

        public static ClassicUiColor White => new(255, 255, 255, 255);

        /// <summary>
        /// Swaps the red and blue bytes of an <c>AABBGGRR</c> token so it can be emitted as the
        /// <c>AARRGGBB</c> form that <see cref="TryParse"/> expects. The original UI data stores
        /// colours in the D3D/UI byte order; every colour that comes from <c>local_common.def</c>
        /// or a frame template has to pass through this swap. White/black are unaffected.
        /// </summary>
        public static string SwapRedBlueHex(string? value) {
            if (string.IsNullOrEmpty(value)) {
                return string.Empty;
            }

            string text = value.Trim().TrimStart('#');
            if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) {
                text = text[2..];
            }

            if (text.Length == 8) {
                return string.Concat(text.AsSpan(0, 2), text.AsSpan(6, 2), text.AsSpan(4, 2),
                    text.AsSpan(2, 2));
            }

            if (text.Length == 6) {
                return string.Concat(text.AsSpan(4, 2), text.AsSpan(2, 2), text.AsSpan(0, 2));
            }

            return text;
        }

        public static bool TryParse(string? text, out ClassicUiColor color) {
            color = White;
            if (string.IsNullOrWhiteSpace(text)) {
                return false;
            }

            string value = text.Trim().TrimStart('#');
            if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) {
                value = value[2..];
            }

            if (value.Length != 6 && value.Length != 8) {
                return false;
            }

            if (!uint.TryParse(value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint argb)) {
                return false;
            }

            if (value.Length == 6) {
                argb |= 0xFF000000u;
            }

            color = new ClassicUiColor((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);
            return true;
        }

        public override string ToString() => $"{A:X2}{R:X2}{G:X2}{B:X2}";
    }

    /// <summary>One glyph of a Prism3D bitmap font, in atlas pixels and pen offsets.</summary>
    public readonly struct ClassicGlyph {
        public ClassicGlyph(int x, int y, int width, int height, int offsetX, int offsetY, int advance) {
            X = x;
            Y = y;
            Width = width;
            Height = height;
            OffsetX = offsetX;
            OffsetY = offsetY;
            Advance = advance;
        }

        public int X { get; }
        public int Y { get; }
        public int Width { get; }
        public int Height { get; }
        public int OffsetX { get; }
        public int OffsetY { get; }
        public int Advance { get; }
    }

    /// <summary>Font metrics needed by the PML layout (no Godot types).</summary>
    public sealed class ClassicFontInfo {
        public ClassicFontInfo(int vertSpan, int lineSpacing, IReadOnlyDictionary<int, ClassicGlyph> glyphs) {
            VertSpan = vertSpan;
            LineSpacing = lineSpacing;
            Glyphs = glyphs;
        }

        public int VertSpan { get; }
        public int LineSpacing { get; }
        public IReadOnlyDictionary<int, ClassicGlyph> Glyphs { get; }
        public int LineHeight => VertSpan + LineSpacing;

        public int AdvanceOf(int code) =>
            Glyphs.TryGetValue(code, out ClassicGlyph glyph) ? glyph.Advance : VertSpan;

        public int MeasureText(string text, int spacing) {
            int width = 0;
            foreach (char c in text) {
                width += AdvanceOf(c) + spacing;
            }

            return width;
        }
    }

    public interface IClassicTextureSizeProvider {
        bool TryGetSize(string materialPath, out int width, out int height);
    }

    public interface IClassicFontProvider {
        bool TryGetFont(string fontPath, out ClassicFontInfo font);
    }

    public enum ClassicDrawKind {
        Image,
        Text,
        /// <summary>
        /// Dynamic minimap layer. The classic canvas resolves it through its
        /// <c>MiniMapPainter</c>; the original <c>ui_map_overlay</c> draws the live route/bus
        /// marker inside the authored rectangle.
        /// </summary>
        MiniMap,
        /// <summary>
        /// Live scrolling LED text. The original HUD's message strip is a <c>ui::portal</c> pointing
        /// at <c>/ui/scroll.sii</c>; the canvas resolves it through its <c>ScrollTextPainter</c>.
        /// </summary>
        ScrollText,
    }

    /// <summary>
    /// A draw rectangle in virtual screen pixels with the origin at the top-left and y growing
    /// downwards (the same convention as Godot's CanvasItem).
    /// </summary>
    public readonly struct ClassicDrawRect {
        public ClassicDrawRect(float left, float top, float width, float height) {
            Left = left;
            Top = top;
            Width = width;
            Height = height;
        }

        public float Left { get; }
        public float Top { get; }
        public float Width { get; }
        public float Height { get; }
        public float Right => Left + Width;
        public float Bottom => Top + Height;

        public override string ToString() =>
            string.Create(CultureInfo.InvariantCulture, $"({Left:0.###},{Top:0.###}) {Width:0.###}x{Height:0.###}");
    }

    /// <summary>
    /// One draw item produced by <see cref="ClassicPmlLayout"/>. Rectangles are in virtual screen
    /// pixels with the origin at the top-left (y grows downwards), because Godot's CanvasItem uses
    /// the same convention; the original <c>coords_*</c> are y-up and are flipped by the layout.
    /// </summary>
    public readonly struct ClassicDrawCommand {
        ClassicDrawCommand(ClassicDrawKind kind, ClassicDrawRect rect, ClassicUiColor color,
            string texturePath, ClassicDrawRect source, bool tile, bool flipX, bool flipY,
            string? text, string? fontPath, float scaleX, float scaleY, int spacing,
            float pivotX = 0f, float pivotY = 0f, float angleDegrees = 0f,
            ClassicDrawRect? clip = null) {
            Kind = kind;
            Rect = rect;
            Color = color;
            TexturePath = texturePath;
            Source = source;
            Tile = tile;
            FlipX = flipX;
            FlipY = flipY;
            Text = text;
            FontPath = fontPath;
            ScaleX = scaleX;
            ScaleY = scaleY;
            Spacing = spacing;
            PivotX = pivotX;
            PivotY = pivotY;
            AngleDegrees = angleDegrees;
            Clip = clip;
        }

        public ClassicDrawKind Kind { get; }
        public ClassicDrawRect Rect { get; }
        public ClassicUiColor Color { get; }
        public string TexturePath { get; }
        public ClassicDrawRect Source { get; }
        public bool Tile { get; }
        public bool FlipX { get; }
        public bool FlipY { get; }
        public string? Text { get; }
        public string? FontPath { get; }
        public float ScaleX { get; }
        public float ScaleY { get; }
        public int Spacing { get; }

        /// <summary>Rotation pivot (virtual screen pixels) for <see cref="RotatedImage"/>; otherwise 0.</summary>
        public float PivotX { get; }
        public float PivotY { get; }
        /// <summary>Clockwise rotation in degrees around the pivot; 0 for an axis-aligned image.</summary>
        public float AngleDegrees { get; }
        /// <summary>Optional screen-space clipping rectangle for text/image commands.</summary>
        public ClassicDrawRect? Clip { get; }

        public static ClassicDrawCommand Image(ClassicDrawRect rect, string texturePath, ClassicDrawRect source,
            ClassicUiColor color, bool tile, bool flipX = false, bool flipY = false) =>
            new(ClassicDrawKind.Image, rect, color, texturePath, source, tile, flipX, flipY, null, null, 1f, 1f, 0);

        /// <summary>
        /// Image rotated around an explicit pivot. The classic tachometer uses it for the needle:
        /// the authored <c>ui_gauge</c> maps its value to an angle and the canvas keeps the needle
        /// texture intact while rotating it.
        /// </summary>
        public static ClassicDrawCommand RotatedImage(ClassicDrawRect rect, string texturePath,
            ClassicDrawRect source, ClassicUiColor color, float pivotX, float pivotY, float angleDegrees) =>
            new(ClassicDrawKind.Image, rect, color, texturePath, source, false, false, false, null, null, 1f, 1f,
                0, pivotX, pivotY, angleDegrees);

        public static ClassicDrawCommand TextRun(ClassicDrawRect rect, string text, string fontPath,
            ClassicUiColor color, float scaleX, float scaleY, int spacing) =>
            new(ClassicDrawKind.Text, rect, color, string.Empty, default, false, false, false, text, fontPath,
                scaleX, scaleY, spacing);

        /// <summary>
        /// Placeholder for a live minimap layer. The draw list carries only the authored rectangle;
        /// the canvas asks its owner-supplied painter for the current route/vehicle geometry at draw
        /// time, so the map can move without rebuilding the whole classic window.
        /// </summary>
        public static ClassicDrawCommand MiniMap(ClassicDrawRect rect) =>
            new(ClassicDrawKind.MiniMap, rect, new ClassicUiColor(255, 255, 255, 255), string.Empty, default,
                false, false, false, null, null, 1f, 1f, 0);

        /// <summary>
        /// Placeholder for the original scrolling LED text. The canvas clips and draws the current
        /// message through its owner-supplied painter inside the authored portal rectangle.
        /// </summary>
        public static ClassicDrawCommand ScrollText(ClassicDrawRect rect) =>
            new(ClassicDrawKind.ScrollText, rect, new ClassicUiColor(255, 255, 255, 255), string.Empty, default,
                false, false, false, null, null, 1f, 1f, 0);

        /// <summary>
        /// Returns a copy shifted by (dx, dy) in virtual screen pixels. Runtime screen animation
        /// (the original intro/loading slide-ins) needs to move a whole view subtree without
        /// rebuilding the draw list from data.
        /// </summary>
        public ClassicDrawCommand Translated(float dx, float dy) =>
            Math.Abs(dx) < 0.01f && Math.Abs(dy) < 0.01f
                ? this
                : new ClassicDrawCommand(Kind, new ClassicDrawRect(Rect.Left + dx, Rect.Top + dy, Rect.Width,
                    Rect.Height), Color, TexturePath, Source, Tile, FlipX, FlipY, Text, FontPath, ScaleX,
                    ScaleY, Spacing, PivotX + dx, PivotY + dy, AngleDegrees,
                    Clip is { } clip
                        ? new ClassicDrawRect(clip.Left + dx, clip.Top + dy, clip.Width, clip.Height)
                        : null);

        /// <summary>Returns a copy clipped to <paramref name="clip"/> (screen-space rectangle).</summary>
        public ClassicDrawCommand WithClip(ClassicDrawRect clip) =>
            new(Kind, Rect, Color, TexturePath, Source, Tile, FlipX, FlipY, Text, FontPath, ScaleX, ScaleY,
                Spacing, PivotX, PivotY, AngleDegrees, clip);

        /// <summary>Returns a copy with the alpha channel scaled by <paramref name="alpha"/> (0..1).</summary>
        public ClassicDrawCommand WithAlpha(float alpha) {
            if (alpha >= 0.999f) {
                return this;
            }

            float clamped = Math.Clamp(alpha, 0f, 1f);
            byte a = (byte)Math.Clamp((int)MathF.Round(Color.A * clamped), 0, 255);
            return new ClassicDrawCommand(Kind, Rect, new ClassicUiColor(a, Color.R, Color.G, Color.B),
                TexturePath, Source, Tile, FlipX, FlipY, Text, FontPath, ScaleX, ScaleY, Spacing, PivotX,
                PivotY, AngleDegrees, Clip);
        }
    }

    /// <summary>Input for one PML block (a <c>ui::text</c> body or a resolved look template).</summary>
    public sealed class ClassicPmlRequest {
        public string Pml { get; init; } = string.Empty;
        public ClassicUiRect Area { get; init; }
        public float CanvasHeight { get; init; } = 768f;
        public string DefaultFontPath { get; init; } = string.Empty;
        public IClassicTextureSizeProvider? Textures { get; init; }
        public IClassicFontProvider? Fonts { get; init; }
    }

    /// <summary>
    /// Minimal PML interpreter for the classic UI look data. It supports the tags used by the shipped
    /// scripts (<c>img</c>, <c>ret</c>, <c>offset</c>, <c>align</c>, <c>font</c>, <c>color</c>,
    /// <c>br</c>) and produces flat draw commands. The original renderer measured and rasterised the
    /// text itself; this implementation emits text runs so the Godot layer can draw the same bitmap
    /// glyphs without TextServer.
    ///
    /// <para>Position model: the view rectangle is y-up (<c>coords_*</c>), while the PML cursor runs
    /// top-down inside it. <c>offset hshift/vshift</c> sets the cursor absolutely (the shipped data
    /// uses it that way), <c>ret</c> resets x and advances a line, and <c>br</c> advances a line plus
    /// the optional offset.</para>
    /// </summary>
    public static class ClassicPmlLayout {
        public static List<ClassicDrawCommand> Build(ClassicPmlRequest request) {
            var commands = new List<ClassicDrawCommand>();
            if (string.IsNullOrEmpty(request.Pml)) {
                return commands;
            }

            float areaW = request.Area.Width;
            float areaH = request.Area.Height;
            // Screen-space top of the y-up view rectangle.
            float baseX = request.Area.Left;
            float baseTop = request.CanvasHeight - request.Area.Top;

            float x = 0f;
            float y = 0f;
            float lineHeight = 0f;
            bool textBlockAnchored = false;
            string hAlign = "left";
            string vAlign = "top";
            ClassicUiColor color = ClassicUiColor.White;
            string fontPath = request.DefaultFontPath;
            float fontScaleX = 1f;
            float fontScaleY = 1f;
            int spacing = 0;

            string pml = request.Pml;
            int i = 0;
            while (i < pml.Length) {
                char c = pml[i];
                if (c != '<') {
                    int next = pml.IndexOf('<', i);
                    if (next < 0) {
                        next = pml.Length;
                    }

                    string text = pml.Substring(i, next - i);
                    if (text.Length > 0) {
                        if (!textBlockAnchored && (vAlign == "center" || vAlign == "bottom") &&
                            request.Fonts != null && request.Fonts.TryGetFont(fontPath, out ClassicFontInfo blockFont)) {
                            // The original aligns the whole text block, not every run. Estimate the
                            // block height from the number of <br> lines so the credits panel does
                            // not collapse all lines onto the same centered baseline.
                            int lineCount = 1 + CountLineBreaks(pml);
                            float blockHeight = lineCount * blockFont.LineHeight;
                            y = vAlign == "center" ? (areaH - blockHeight) / 2f : areaH - blockHeight;
                            vAlign = "top";
                            textBlockAnchored = true;
                        }

                        EmitText(commands, request, text, ref x, ref y, ref lineHeight, baseX, baseTop, areaW, areaH,
                            hAlign, vAlign, color, fontPath, fontScaleX, fontScaleY, spacing);
                    }

                    i = next;
                    continue;
                }

                int close = pml.IndexOf('>', i + 1);
                if (close < 0) {
                    // Unterminated tag: treat the rest as literal text.
                    string tail = pml[(i + 1)..];
                    EmitText(commands, request, tail, ref x, ref y, ref lineHeight, baseX, baseTop, areaW, areaH,
                        hAlign, vAlign, color, fontPath, fontScaleX, fontScaleY, spacing);
                    break;
                }

                string tag = pml.Substring(i + 1, close - i - 1);
                i = close + 1;

                if (tag.StartsWith("VERBATIM", StringComparison.OrdinalIgnoreCase)) {
                    int end = pml.IndexOf("</VERBATIM>", i, StringComparison.OrdinalIgnoreCase);
                    string inner = end < 0 ? pml[i..] : pml[i..end];
                    if (inner.Length > 0) {
                        EmitText(commands, request, inner, ref x, ref y, ref lineHeight, baseX, baseTop, areaW, areaH,
                            hAlign, vAlign, color, fontPath, fontScaleX, fontScaleY, spacing);
                    }

                    i = end < 0 ? pml.Length : end + "</VERBATIM>".Length;
                    continue;
                }

                ParseTag(tag, out string name, out Dictionary<string, string> attrs);
                if (name.StartsWith('/')) {
                    switch (name[1..].ToLowerInvariant()) {
                        case "align":
                            hAlign = "left";
                            vAlign = "top";
                            textBlockAnchored = false;
                            break;
                        case "font":
                            fontPath = request.DefaultFontPath;
                            spacing = 0;
                            fontScaleX = 1f;
                            fontScaleY = 1f;
                            break;
                        case "color":
                            color = ClassicUiColor.White;
                            break;
                    }

                    continue;
                }

                switch (name.ToLowerInvariant()) {
                    case "img":
                        EmitImage(commands, request, attrs, ref x, ref y, ref lineHeight, baseX, baseTop, areaW, areaH,
                            hAlign, vAlign, color);
                        break;
                    case "ret":
                        // In the original image-based PML, <ret> returns to the view origin (the
                        // following <offset> usually sets an absolute position); it is not a text
                        // line advance. Text lines use <br> instead.
                        x = 0f;
                        y = 0f;
                        lineHeight = 0f;
                        textBlockAnchored = false;
                        break;
                    case "offset":
                        x = AttrFloat(attrs, "hshift", 0f);
                        y = AttrFloat(attrs, "vshift", 0f);
                        lineHeight = 0f;
                        textBlockAnchored = false;
                        break;
                    case "align":
                        hAlign = Attr(attrs, "hstyle", "left").ToLowerInvariant();
                        vAlign = Attr(attrs, "vstyle", "top").ToLowerInvariant();
                        textBlockAnchored = false;
                        break;
                    case "font":
                        fontPath = NormalizeFontPath(Attr(attrs, "face", fontPath));
                        spacing = AttrInt(attrs, "spacing", 0);
                        fontScaleX = AttrFloat(attrs, "xscale", 1f);
                        fontScaleY = AttrFloat(attrs, "yscale", 1f);
                        break;
                    case "color":
                        if (ClassicUiColor.TryParse(Attr(attrs, "value", string.Empty), out ClassicUiColor parsed)) {
                            color = parsed;
                        }

                        break;
                    case "br":
                        x = 0f;
                        y += lineHeight + AttrFloat(attrs, "offset", 0f);
                        lineHeight = 0f;
                        break;
                    // Unknown tags are ignored; their text content (if any) still flows through.
                }
            }

            return commands;
        }

        static void EmitText(List<ClassicDrawCommand> commands, ClassicPmlRequest request, string text,
            ref float x, ref float y, ref float lineHeight,
            float baseX, float baseTop, float areaW, float areaH,
            string hAlign, string vAlign, ClassicUiColor color, string fontPath,
            float scaleX, float scaleY, int spacing) {
            if (request.Fonts == null || !request.Fonts.TryGetFont(fontPath, out ClassicFontInfo font)) {
                return;
            }

            int textWidth = font.MeasureText(text, spacing);
            float drawX = hAlign switch {
                "center" => (areaW - textWidth) / 2f,
                "right" => areaW - textWidth,
                _ => x,
            };
            float drawY = vAlign switch {
                "center" => (areaH - font.LineHeight) / 2f,
                "bottom" => areaH - font.LineHeight,
                _ => y,
            };
            float top = baseTop + drawY;
            float left = baseX + drawX;
            commands.Add(ClassicDrawCommand.TextRun(
                new ClassicDrawRect(left, top, textWidth, font.LineHeight),
                text, fontPath, color, scaleX, scaleY, spacing));

            if (vAlign == "top") {
                x += textWidth;
                lineHeight = Math.Max(lineHeight, font.LineHeight);
            }
        }

        static void EmitImage(List<ClassicDrawCommand> commands, ClassicPmlRequest request,
            Dictionary<string, string> attrs,
            ref float x, ref float y, ref float lineHeight,
            float baseX, float baseTop, float areaW, float areaH, string hAlign, string vAlign,
            ClassicUiColor color) {
            string src = Attr(attrs, "src", string.Empty);
            if (src.Length == 0 || request.Textures == null) {
                return;
            }

            if (!request.Textures.TryGetSize(src, out int texW, out int texH) || texW <= 0 || texH <= 0) {
                return;
            }

            // Crop attributes. With both edges given they are 0..1 positions (top=0 bottom=1 is
            // the whole texture, top=1 bottom=1 is empty). The extreme pair left=1/right=0 (and
            // the vertical equivalent) is the data's mirror request used by the corner textures.
            // A single horizontal edge is an inset amount: left=0.5 keeps the right half,
            // right=0.5 keeps the left half. A single vertical edge keeps that fraction from its
            // own side (top=0.5 keeps the top half, bottom=0.5 the bottom half); together with
            // the extra vertical flip of c01/h01/v01 in ClassicWindowCanvas this selects the
            // inner half of the authored DDS row space, matching the button borders.
            bool hasLeft = attrs.ContainsKey("left");
            bool hasRight = attrs.ContainsKey("right");
            bool hasTop = attrs.ContainsKey("top");
            bool hasBottom = attrs.ContainsKey("bottom");
            float l = AttrFloat(attrs, "left", 0f);
            float r = AttrFloat(attrs, "right", 0f);
            float t = AttrFloat(attrs, "top", 0f);
            float b = AttrFloat(attrs, "bottom", 0f);
            float sx0 = 0f, sx1 = texW, sy0 = 0f, sy1 = texH;
            bool flipX = hasLeft && hasRight && l >= 0.999f && r <= 0.001f;
            bool flipY = hasTop && hasBottom && t >= 0.999f && b <= 0.001f;

            // Crop values are either 0..1 fractions (menu frame tiles) or absolute source pixels
            // (the HUD barrel strips use `top=41 bottom=2`). Treat <=1 as a fraction of the texture
            // and larger values as pixels.
            float leftPx = Edge(l, texW);
            float rightPx = Edge(r, texW);
            float topPx = Edge(t, texH);
            float bottomPx = Edge(b, texH);
            if (flipX) {
                sx0 = 0f;
                sx1 = texW;
            } else if (hasLeft && hasRight) {
                sx0 = Math.Min(leftPx, rightPx);
                sx1 = Math.Max(leftPx, rightPx);
            } else if (hasLeft) {
                // A single edge is an inset amount: left=0.5 crops the left half.
                sx0 = leftPx;
                sx1 = texW;
            } else if (hasRight) {
                sx0 = 0f;
                sx1 = texW - rightPx;
            }

            if (flipY) {
                sy0 = 0f;
                sy1 = texH;
            } else if (hasTop && hasBottom) {
                sy0 = Math.Min(topPx, bottomPx);
                sy1 = Math.Max(topPx, bottomPx);
            } else if (hasTop) {
                sy0 = 0f;
                sy1 = topPx;
            } else if (hasBottom) {
                sy0 = texH - bottomPx;
                sy1 = texH;
            }

            sx0 = Math.Clamp(sx0, 0f, texW);
            sx1 = Math.Clamp(sx1, 0f, texW);
            sy0 = Math.Clamp(sy0, 0f, texH);
            sy1 = Math.Clamp(sy1, 0f, texH);

            float srcW = sx1 - sx0;
            float srcH = sy1 - sy0;
            if (srcW <= 0f || srcH <= 0f) {
                return;
            }
            string xscale = Attr(attrs, "xscale", string.Empty).ToLowerInvariant();
            string yscale = Attr(attrs, "yscale", string.Empty).ToLowerInvariant();
            float destW = ResolveSize(attrs, "width", xscale, srcW, areaW - x);
            float destH = ResolveSize(attrs, "height", yscale, srcH, areaH - y);
            if (destW <= 0f || destH <= 0f) {
                return;
            }

            float drawX = x;
            if (hAlign == "center") {
                drawX = (areaW - destW) / 2f;
            } else if (hAlign == "right") {
                drawX = areaW - destW;
            }

            float drawY = y;
            if (vAlign == "center") {
                drawY = (areaH - destH) / 2f;
            } else if (vAlign == "bottom") {
                drawY = areaH - destH;
            }

            ClassicUiColor imageColor = color;
            if (attrs.TryGetValue("color", out string? colorText) &&
                ClassicUiColor.TryParse(colorText, out ClassicUiColor parsedColor)) {
                imageColor = parsedColor;
            }

            float top = baseTop + drawY;
            float left = baseX + drawX;
            bool tile = xscale == "repeat" || yscale == "repeat";
            commands.Add(ClassicDrawCommand.Image(
                new ClassicDrawRect(left, top, destW, destH),
                src,
                new ClassicDrawRect(sx0, sy0, srcW, srcH),
                imageColor,
                tile,
                flipX,
                flipY));

            if (hAlign == "left") {
                x += destW;
            }

            lineHeight = Math.Max(lineHeight, destH);
        }

        static float Edge(float value, int textureSize) =>
            value <= 1f ? value * textureSize : value;

        static float ResolveSize(Dictionary<string, string> attrs, string key, string scale, float fallback,
            float remaining) {
            string raw = Attr(attrs, key, string.Empty);
            if (raw.Length > 0 && float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out float value)) {
                return value;
            }

            if (scale == "stretch" || scale == "repeat") {
                return Math.Max(0f, remaining);
            }

            return fallback;
        }

        static int CountLineBreaks(string pml) {
            int count = 0;
            int index = 0;
            while ((index = pml.IndexOf("<br", index, StringComparison.OrdinalIgnoreCase)) >= 0) {
                count++;
                index += 3;
            }

            return count;
        }

        static string NormalizeFontPath(string face) {            if (string.IsNullOrWhiteSpace(face)) {
                return string.Empty;
            }

            string value = face.Trim();
            if (value.StartsWith('/')) {
                return value;
            }

            return value.Contains('/') ? "/" + value : "/font/" + value;
        }

        static void ParseTag(string tag, out string name, out Dictionary<string, string> attributes) {
            attributes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            int i = 0;
            while (i < tag.Length && char.IsWhiteSpace(tag[i])) {
                i++;
            }

            int nameStart = i;
            while (i < tag.Length && !char.IsWhiteSpace(tag[i]) && tag[i] != '=') {
                i++;
            }

            name = tag[nameStart..i];
            while (i < tag.Length) {
                while (i < tag.Length && char.IsWhiteSpace(tag[i])) {
                    i++;
                }

                if (i >= tag.Length) {
                    break;
                }

                int keyStart = i;
                while (i < tag.Length && !char.IsWhiteSpace(tag[i]) && tag[i] != '=') {
                    i++;
                }

                string key = tag[keyStart..i];
                while (i < tag.Length && char.IsWhiteSpace(tag[i])) {
                    i++;
                }

                string value = string.Empty;
                if (i < tag.Length && tag[i] == '=') {
                    i++;
                    while (i < tag.Length && char.IsWhiteSpace(tag[i])) {
                        i++;
                    }

                    if (i < tag.Length && (tag[i] == '"' || tag[i] == '\'')) {
                        char quote = tag[i++];
                        int valueStart = i;
                        while (i < tag.Length && tag[i] != quote) {
                            i++;
                        }

                        value = tag[valueStart..i];
                        if (i < tag.Length) {
                            i++;
                        }
                    } else {
                        int valueStart = i;
                        while (i < tag.Length && !char.IsWhiteSpace(tag[i])) {
                            i++;
                        }

                        value = tag[valueStart..i];
                    }
                }

                if (key.Length > 0) {
                    attributes[key] = value;
                }
            }
        }

        static string Attr(Dictionary<string, string> attrs, string key, string fallback) =>
            attrs.TryGetValue(key, out string? value) ? value : fallback;

        static float AttrFloat(Dictionary<string, string> attrs, string key, float fallback) =>
            float.TryParse(Attr(attrs, key, string.Empty), NumberStyles.Float, CultureInfo.InvariantCulture,
                out float value) ? value : fallback;

        static int AttrInt(Dictionary<string, string> attrs, string key, int fallback) =>
            int.TryParse(Attr(attrs, key, string.Empty), NumberStyles.Integer, CultureInfo.InvariantCulture,
                out int value) ? value : fallback;
    }
}
