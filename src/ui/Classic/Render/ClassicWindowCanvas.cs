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

                    DrawFallback(text[runStart..index], runX, penY, face.Info.VertSpan, scaleX, scaleY, color);
                    penX += (index - runStart) * face.Info.VertSpan * scaleX;
                    continue;
                }

                float sourceY = glyph.Y;
                var source = new Rect2(glyph.X, sourceY, glyph.Width, glyph.Height);
                var destination = new Rect2(
                    penX + glyph.OffsetX * scaleX,
                    penY + glyph.OffsetY * scaleY,
                    glyph.Width * scaleX,
                    glyph.Height * scaleY);
                DrawTextureRectRegion(face.Atlas, destination, source, color);
                penX += (glyph.Advance + spacing) * scaleX;
                index++;
            }
        }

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
