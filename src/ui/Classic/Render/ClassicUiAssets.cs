using System;
using System.Collections.Generic;
using BusDriver.Core.fs;
using BusDriver.Core.Ui.Classic;
using Godot;

namespace BusDriver.UI.Classic {
    /// <summary>A loaded bitmap font plus its decoded atlas texture.</summary>
    public sealed class ClassicFontFace {
        public ClassicFontFace(ClassicFontInfo info, Texture2D atlas) {
            Info = info;
            Atlas = atlas;
        }

        public ClassicFontInfo Info { get; }
        public Texture2D Atlas { get; }
        public int AtlasHeight => Atlas.GetHeight();
    }

    /// <summary>
    /// Texture/font cache for the classic UI. All assets are read through the VFS with the original
    /// material paths (<c>/material/ui/...</c>, <c>/font/...</c>); nothing is unpacked into the repo.
    /// Missing assets return <c>null</c>/<c>false</c> so one bad texture cannot break a whole screen.
    /// </summary>
    public sealed class ClassicUiAssets : IClassicTextureSizeProvider, IClassicFontProvider {
        readonly UiTextureCache _textures = new();
        readonly Dictionary<string, Texture2D?> _materialCache = new(StringComparer.Ordinal);
        readonly Dictionary<string, ClassicFontFace?> _faceCache = new(StringComparer.Ordinal);

        public Texture2D? GetTexture(string materialPath) => GetTexture(materialPath, false, false);

        public Texture2D? GetTexture(string materialPath, bool flipX, bool flipY) {
            if (string.IsNullOrEmpty(materialPath)) {
                return null;
            }

            if (!flipX && !flipY) {
                if (_materialCache.TryGetValue(materialPath, out Texture2D? cached)) {
                    return cached;
                }

                Texture2D? loaded = _textures.LoadMaterialTexture(materialPath);
                _materialCache[materialPath] = loaded;
                return loaded;
            }

            string key = materialPath + (flipX ? "#x" : string.Empty) + (flipY ? "#y" : string.Empty);
            if (_materialCache.TryGetValue(key, out Texture2D? flipped)) {
                return flipped;
            }

            Texture2D? source = GetTexture(materialPath);
            if (source == null) {
                _materialCache[key] = null;
                return null;
            }

            Image image = source.GetImage();
            if (flipX) {
                image.FlipX();
            }

            if (flipY) {
                image.FlipY();
            }

            var texture = ImageTexture.CreateFromImage(image);
            _materialCache[key] = texture;
            return texture;
        }

        public bool TryGetSize(string materialPath, out int width, out int height) {
            Texture2D? texture = GetTexture(materialPath);
            if (texture == null) {
                width = 0;
                height = 0;
                return false;
            }

            width = texture.GetWidth();
            height = texture.GetHeight();
            return width > 0 && height > 0;
        }

        public bool TryGetFont(string fontPath, out ClassicFontInfo font) {
            ClassicFontFace? face = GetFace(fontPath);
            if (face == null) {
                font = null!;
                return false;
            }

            font = face.Info;
            return true;
        }

        public ClassicFontFace? GetFace(string fontPath) {
            if (string.IsNullOrEmpty(fontPath)) {
                return null;
            }

            if (_faceCache.TryGetValue(fontPath, out ClassicFontFace? cached)) {
                return cached;
            }

            ClassicFontFace? face = null;
            try {
                PrismBitmapFont? parsed = PrismBitmapFont.Load(fontPath);
                if (parsed != null) {
                    Texture2D? atlas = GetTexture(parsed.MaterialPath);
                    if (atlas != null) {
                        var glyphs = new Dictionary<int, ClassicGlyph>(parsed.Glyphs.Count);
                        foreach (KeyValuePair<int, PrismGlyph> pair in parsed.Glyphs) {
                            PrismGlyph glyph = pair.Value;
                            glyphs[pair.Key] = new ClassicGlyph(glyph.X, glyph.Y, glyph.Width, glyph.Height,
                                glyph.OffsetX, glyph.OffsetY, glyph.Advance);
                        }

                        face = new ClassicFontFace(
                            new ClassicFontInfo(parsed.VertSpan, parsed.LineSpacing, glyphs), atlas);
                    }
                }
            } catch (Exception e) {
                GD.PushWarning($"[classic-ui] failed to load font '{fontPath}': {e.Message}");
            }

            _faceCache[fontPath] = face;
            return face;
        }

        /// <summary>Clears the caches (used when the game data is remounted in tests).</summary>
        public void Clear() {
            _materialCache.Clear();
            _faceCache.Clear();
        }
    }
}
