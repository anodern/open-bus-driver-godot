using System;
using System.Collections.Generic;
using BusDriver.Core.Ui.Classic;
using Godot;

namespace BusDriver.UI.Classic {
    /// <summary>
    /// Draws a flat list of <see cref="ClassicDrawCommand"/> on a 1024×768 virtual canvas that is
    /// stretched to the viewport (the user-selected classic scaling mode). Image commands are
    /// material paths resolved through <see cref="ClassicUiAssets"/>; text commands are rendered as
    /// bitmap glyph quads, not through TextServer, so the original 8×9/middle fonts keep their
    /// pixel shape.
    /// </summary>
    public partial class ClassicWindowCanvas : Control {
        List<ClassicDrawCommand> _commands = new();
        Font? _fallbackFont;

        public const int CanvasWidth = 1024;
        public const int CanvasHeight = 768;

        public ClassicUiAssets? Assets { get; set; }

        /// <summary>
        /// Optional live minimap painter. The HUD's authored <c>ui_map_overlay</c> rectangle becomes a
        /// <see cref="ClassicDrawKind.MiniMap"/> command; at draw time the painter resolves the
        /// current route and vehicle position without rebuilding the rest of the window.
        /// </summary>
        public ClassicMiniMapPainter? MiniMapPainter { get; set; }

        /// <summary>
        /// Optional scrolling LED text painter. The HUD's authored <c>ui::portal</c> rectangle
        /// becomes a <see cref="ClassicDrawKind.ScrollText"/> command and the painter clips the
        /// current message glyphs to that rectangle.
        /// </summary>
        public ClassicMessageScrollPainter? ScrollTextPainter { get; set; }

        /// <summary>Solid backdrop behind the window (the game scene supplies the 3D view otherwise).</summary>
        public Color Background { get; set; } = new(0.04f, 0.05f, 0.07f, 1f);

        /// <summary>
        /// The shared <see cref="UiTextureCache"/> already flips every DDS vertically, while the
        /// original UI script crops/places the frame edge textures (c01/h01/v01) in the authored
        /// top-down orientation. One more vertical flip of the source rectangle restores that
        /// orientation for buttons and panel frames alike (the menu button borders were verified
        /// pixel-for-pixel). Kept as a switch for A/B captures.
        /// </summary>
        public bool FlipCornerMaterials { get; set; } = true;

        public IReadOnlyList<ClassicDrawCommand> Commands => _commands;

        public override void _Ready() {
            MouseFilter = MouseFilterEnum.Ignore;
            TextureFilter = TextureFilterEnum.Nearest;
            SetProcess(false);
        }

        public void SetCommands(List<ClassicDrawCommand> commands) {
            _commands = commands ?? new List<ClassicDrawCommand>();
            QueueRedraw();
        }

        public override void _Draw() {
            Vector2 viewport = GetViewportRect().Size;
            if (viewport.X <= 0 || viewport.Y <= 0) {
                return;
            }

            float scaleX = viewport.X / CanvasWidth;
            float scaleY = viewport.Y / CanvasHeight;
            DrawSetTransform(Vector2.Zero, 0f, new Vector2(scaleX, scaleY));

            if (Background.A > 0f) {
                DrawRect(new Rect2(0, 0, CanvasWidth, CanvasHeight), Background);
            }

            foreach (ClassicDrawCommand command in _commands) {
                switch (command.Kind) {
                    case ClassicDrawKind.Image:
                        DrawImage(command);
                        break;
                    case ClassicDrawKind.Text:
                        DrawText(command);
                        break;
                    case ClassicDrawKind.MiniMap:
                        MiniMapPainter?.Draw(this, command.Rect);
                        break;
                    case ClassicDrawKind.ScrollText:
                        ScrollTextPainter?.Draw(this, command.Rect);
                        break;
                }
            }
        }

        void DrawImage(ClassicDrawCommand command) {
            if (Assets == null) {
                return;
            }

            Texture2D? texture = Assets.GetTexture(command.TexturePath, command.FlipX, command.FlipY);
            if (texture == null) {
                return;
            }

            // Route-map art is photographic and is minified heavily in the mission panel; keep it
            // smooth while the rest of the classic UI (fonts, frames) stays pixel-nearest.
            bool smooth = command.TexturePath.StartsWith("/material/ui/mission/",
                StringComparison.OrdinalIgnoreCase);
            TextureFilterEnum filter = TextureFilter;
            if (smooth) {
                TextureFilter = TextureFilterEnum.Linear;
            }

            var destination = new Rect2(command.Rect.Left, command.Rect.Top, command.Rect.Width, command.Rect.Height);
            var source = new Rect2(command.Source.Left, command.Source.Top, command.Source.Width, command.Source.Height);
            if (Math.Abs(command.AngleDegrees) > 0.001f) {
                DrawRotatedImage(command, texture, destination, source, ToColor(command.Color));
                return;
            }
            if (IsFrameMaterial(command.TexturePath) &&
                (FlipCornerMaterials || !IsCornerMaterial(command.TexturePath))) {
                // The frame edge textures (c01/h01/v01) are authored top-down while the shared
                // UiTextureCache flips every DDS once; their alpha gradients therefore need a
                // second vertical flip to match the original button borders.
                float textureHeight = texture.GetHeight();
                source = new Rect2(source.Position.X, textureHeight - source.Position.Y - source.Size.Y,
                    source.Size.X, source.Size.Y);
            }

            Color color = ToColor(command.Color);
            if (!command.Tile && command.Clip is { } imageClip) {
                var clip = new Rect2(imageClip.Left, imageClip.Top, imageClip.Width, imageClip.Height);
                Rect2 visible = destination.Intersection(clip);
                if (visible.Size.X <= 0f || visible.Size.Y <= 0f) {
                    return;
                }

                if (!visible.IsEqualApprox(destination)) {
                    float sx = source.Size.X / Math.Max(1f, destination.Size.X);
                    float sy = source.Size.Y / Math.Max(1f, destination.Size.Y);
                    source = new Rect2(
                        source.Position.X + (visible.Position.X - destination.Position.X) * sx,
                        source.Position.Y + (visible.Position.Y - destination.Position.Y) * sy,
                        visible.Size.X * sx, visible.Size.Y * sy);
                    destination = visible;
                }
            }

            if (command.Tile) {
                DrawTiled(texture, destination, source, color);
            } else {
                DrawTextureRectRegion(texture, destination, source, color);
            }

            if (smooth) {
                TextureFilter = filter;
            }
        }

        /// <summary>
        /// Draws a needle/indicator image rotated around <see cref="ClassicDrawCommand.PivotX"/>/
        /// <see cref="ClassicDrawCommand.PivotY"/>. A primitive keeps the rotation in virtual canvas
        /// space, so a non-uniform viewport stretch still shears the whole HUD consistently.
        /// </summary>
        void DrawRotatedImage(ClassicDrawCommand command, Texture2D texture, Rect2 destination,
            Rect2 source, Color color) {
            float radians = Mathf.DegToRad(command.AngleDegrees);
            float cos = Mathf.Cos(radians);
            float sin = Mathf.Sin(radians);
            var pivot = new Vector2(command.PivotX, command.PivotY);
            Vector2 Rotate(Vector2 point) {
                Vector2 local = point - pivot;
                return new Vector2(
                    pivot.X + local.X * cos - local.Y * sin,
                    pivot.Y + local.X * sin + local.Y * cos);
            }

            Vector2[] points = {
                Rotate(new Vector2(destination.Position.X, destination.Position.Y)),
                Rotate(new Vector2(destination.End.X, destination.Position.Y)),
                Rotate(new Vector2(destination.Position.X, destination.End.Y)),
                Rotate(new Vector2(destination.End.X, destination.End.Y)),
            };
            float textureWidth = Math.Max(1f, texture.GetWidth());
            float textureHeight = Math.Max(1f, texture.GetHeight());
            Vector2 uv0 = new(source.Position.X / textureWidth, source.Position.Y / textureHeight);
            Vector2 uv1 = new(source.End.X / textureWidth, source.Position.Y / textureHeight);
            Vector2 uv2 = new(source.Position.X / textureWidth, source.End.Y / textureHeight);
            Vector2 uv3 = new(source.End.X / textureWidth, source.End.Y / textureHeight);
            Vector2[] uvs = { uv0, uv1, uv2, uv3 };
            if (command.Clip is { } clipRect) {
                var polygon = new List<(Vector2 Point, Vector2 Uv)>(4);
                for (int i = 0; i < points.Length; i++) {
                    polygon.Add((points[i], uvs[i]));
                }

                var clip = new Rect2(clipRect.Left, clipRect.Top, clipRect.Width, clipRect.Height);
                polygon = ClipPolygon(polygon, clip);
                if (polygon.Count < 3) {
                    return;
                }

                Color[] triColors = { color, color, color };
                for (int i = 1; i < polygon.Count - 1; i++) {
                    Vector2[] triPoints = { polygon[0].Point, polygon[i].Point, polygon[i + 1].Point };
                    Vector2[] triUvs = { polygon[0].Uv, polygon[i].Uv, polygon[i + 1].Uv };
                    DrawPrimitive(triPoints, triColors, triUvs, texture);
                }

                return;
            }

            Color[] colors = { color, color, color, color };
            DrawPrimitive(points, colors, uvs, texture);
        }

        /// <summary>
        /// Sutherland–Hodgman clip of the rotated needle quad against the gauge face rectangle.
        /// UV coordinates are interpolated at every cut so a needle that swings past the dial edge
        /// is cut off by the frame instead of painting over the surrounding HUD.
        /// </summary>
        static List<(Vector2 Point, Vector2 Uv)> ClipPolygon(
            List<(Vector2 Point, Vector2 Uv)> polygon, Rect2 clip) {
            polygon = ClipPolygonEdge(polygon, true, clip.Position.X, true);
            polygon = ClipPolygonEdge(polygon, true, clip.End.X, false);
            polygon = ClipPolygonEdge(polygon, false, clip.Position.Y, true);
            polygon = ClipPolygonEdge(polygon, false, clip.End.Y, false);
            return polygon;
        }

        static List<(Vector2 Point, Vector2 Uv)> ClipPolygonEdge(
            List<(Vector2 Point, Vector2 Uv)> polygon, bool vertical, float edge, bool keepGreater) {
            var output = new List<(Vector2 Point, Vector2 Uv)>(polygon.Count + 2);
            for (int i = 0; i < polygon.Count; i++) {
                (Vector2 Point, Vector2 Uv) current = polygon[i];
                (Vector2 Point, Vector2 Uv) previous = polygon[(i + polygon.Count - 1) % polygon.Count];
                bool currentInside = vertical
                    ? (keepGreater ? current.Point.X >= edge : current.Point.X <= edge)
                    : (keepGreater ? current.Point.Y >= edge : current.Point.Y <= edge);
                bool previousInside = vertical
                    ? (keepGreater ? previous.Point.X >= edge : previous.Point.X <= edge)
                    : (keepGreater ? previous.Point.Y >= edge : previous.Point.Y <= edge);

                if (currentInside != previousInside) {
                    float from = vertical ? previous.Point.X : previous.Point.Y;
                    float to = vertical ? current.Point.X : current.Point.Y;
                    float denominator = to - from;
                    float t = Math.Abs(denominator) < 0.0001f ? 0f : (edge - from) / denominator;
                    output.Add((previous.Point + (current.Point - previous.Point) * t,
                        previous.Uv + (current.Uv - previous.Uv) * t));
                }

                if (currentInside) {
                    output.Add(current);
                }
            }

            return output;
        }

        /// <summary>
        /// Repeats a source region across the destination by hand. The original PML's
        /// <c>xscale=repeat</c>/<c>yscale=repeat</c> is used for the LED masks (<c>grid.mat</c>),
        /// dotted separators and repeated <c>h01</c> strips. Godot's <c>DrawTextureRect(tile:true)</c>
        /// samples the atlas with wrapping disabled, which clamps an 8×8 mask region into long
        /// bands instead of tiling it; drawing the tiles explicitly keeps the dot pattern intact.
        /// </summary>
        void DrawTiled(Texture2D texture, Rect2 destination, Rect2 source, Color color) {
            float tileWidth = source.Size.X;
            float tileHeight = source.Size.Y;
            if (tileWidth <= 0f || tileHeight <= 0f) {
                return;
            }

            for (float y = destination.Position.Y; y < destination.End.Y; y += tileHeight) {
                float height = Math.Min(tileHeight, destination.End.Y - y);
                for (float x = destination.Position.X; x < destination.End.X; x += tileWidth) {
                    float width = Math.Min(tileWidth, destination.End.X - x);
                    var tileSource = new Rect2(source.Position.X, source.Position.Y, width, height);
                    var tileDestination = new Rect2(x, y, width, height);
                    DrawTextureRectRegion(texture, tileDestination, tileSource, color);
                }
            }
        }

        void DrawText(ClassicDrawCommand command) {
            if (Assets == null || string.IsNullOrEmpty(command.Text) || string.IsNullOrEmpty(command.FontPath)) {
                return;
            }

            ClassicFontFace? face = Assets.GetFace(command.FontPath);
            if (face == null) {
                return;
            }

            Color color = ToColor(command.Color);
            float penX = command.Rect.Left;
            float penY = command.Rect.Top;
            float scaleX = command.ScaleX > 0f ? command.ScaleX : 1f;
            float scaleY = command.ScaleY > 0f ? command.ScaleY : 1f;
            int spacing = command.Spacing;
            Rect2? clip = command.Clip is { } clipRect
                ? new Rect2(clipRect.Left, clipRect.Top, clipRect.Width, clipRect.Height)
                : null;

            int index = 0;
            string text = command.Text;
            while (index < text.Length) {
                char c = text[index];
                if (!face.Info.Glyphs.TryGetValue(c, out ClassicGlyph glyph)) {
                    // Characters missing from the bitmap font (Chinese in the retail data, rare
                    // symbols in cp1252) fall back to the bundled Noto font so a localized label is
                    // still readable; the bitmap glyphs keep their original pixel shape.
                    int runStart = index;
                    float runX = penX;
                    while (index < text.Length && !face.Info.Glyphs.ContainsKey(text[index])) {
                        index++;
                    }

                    if (clip is not { } runClip ||
                        (runX >= runClip.Position.X && runX < runClip.End.X)) {
                        DrawFallback(text[runStart..index], runX, penY, face.Info.VertSpan, scaleX,
                            scaleY, color);
                    }

                    penX += (index - runStart) * face.Info.VertSpan * scaleX;
                    continue;
                }

                var destination = new Rect2(
                    penX + glyph.OffsetX * scaleX,
                    penY + glyph.OffsetY * scaleY,
                    glyph.Width * scaleX,
                    glyph.Height * scaleY);
                var source = new Rect2(glyph.X, glyph.Y, glyph.Width, glyph.Height);
                if (clip is { } glyphClip) {
                    float left = Math.Max(destination.Position.X, glyphClip.Position.X);
                    float right = Math.Min(destination.End.X, glyphClip.End.X);
                    float top = Math.Max(destination.Position.Y, glyphClip.Position.Y);
                    float bottom = Math.Min(destination.End.Y, glyphClip.End.Y);
                    if (right <= left || bottom <= top) {
                        penX += (glyph.Advance + spacing) * scaleX;
                        index++;
                        continue;
                    }

                    float sourceLeft = glyph.X + (left - destination.Position.X) / scaleX;
                    float sourceTop = glyph.Y + (top - destination.Position.Y) / scaleY;
                    source = new Rect2(sourceLeft, sourceTop,
                        (right - left) / scaleX, (bottom - top) / scaleY);
                    destination = new Rect2(left, top, right - left, bottom - top);
                }

                DrawTextureRectRegion(face.Atlas, destination, source, color);
                penX += (glyph.Advance + spacing) * scaleX;
                index++;
            }
        }

        /// <summary>Fallback glyph run for the scrolling LED text painter (same Noto fallback as
        /// <see cref="DrawText"/>).</summary>
        internal void DrawScrollFallback(string text, float x, float top, int pixelSize, Color color) =>
            DrawFallback(text, x, top, pixelSize, 1f, 1f, color);

        void DrawFallback(string text, float x, float top, int pixelSize, float scaleX, float scaleY, Color color) {
            Font? font = GetFallbackFont();
            if (font == null || text.Length == 0) {
                return;
            }

            float size = Math.Max(8f, pixelSize * scaleY);
            // DrawString positions the baseline; the bitmap run's top is the command's top.
            var position = new Vector2(x, top + size * 0.85f);
            DrawString(font, position, text, HorizontalAlignment.Left, -1, (int)Math.Round(size), color);
        }

        Font? GetFallbackFont() {
            if (_fallbackFont != null) {
                return _fallbackFont;
            }

            const string path = "res://assets/ui/fonts/NotoSansSC-Regular.otf";
            if (ResourceLoader.Exists(path)) {
                _fallbackFont = ResourceLoader.Load<FontFile>(path);
            }

            _fallbackFont ??= ThemeDB.FallbackFont;
            return _fallbackFont;
        }

        static Color ToColor(ClassicUiColor color) => new(color.R / 255f, color.G / 255f, color.B / 255f, color.A / 255f);

        static bool IsFrameMaterial(string path) =>
            path.EndsWith("/frame/c01.mat", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith("/frame/h01.mat", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith("/frame/v01.mat", StringComparison.OrdinalIgnoreCase);

        static bool IsCornerMaterial(string path) =>
            path.EndsWith("/frame/c01.mat", StringComparison.OrdinalIgnoreCase);
    }
}
