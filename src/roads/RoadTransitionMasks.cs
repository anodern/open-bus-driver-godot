using System;
using BusDriver.Core;
using BusDriver.Core.fs;
using Godot;

namespace BusDriver;

/// <summary>
/// Lazily loads the three road-transition alpha masks shipped with the game
/// (<c>/material/road/trans0..2.tobj</c>) and caches the decoded textures.
/// The masks are 8-bit alpha DDS images; the DDS decoder expands them to RGBA8.
/// </summary>
public static class RoadTransitionMasks {
    public const int Count = 3;

    static readonly Texture2D?[] Textures = new Texture2D?[Count];
    static readonly bool[] Attempted = new bool[Count];

    public static Texture2D? Get(int index) {
        if (index < 0 || index >= Count) {
            return null;
        }

        if (!Attempted[index]) {
            Attempted[index] = true;
            Textures[index] = Load(index);
        }

        return Textures[index];
    }

    static Texture2D? Load(int index) {
        string tobjPath = $"/material/road/trans{index}.tobj";
        try {
            var tobj = new TobjFile(tobjPath);
            if (tobj.ImageData == null) {
                CoreLog.Warn($"road transition mask {index}: no image data in {tobjPath}");
                return null;
            }

            var texture = DdsTextureFactory.CreateTexture(tobj.ImageData, tobjPath);
            if (texture == null) {
                CoreLog.Warn($"road transition mask {index}: texture creation failed for {tobjPath}");
            }

            return texture;
        } catch (Exception e) {
            CoreLog.Warn($"road transition mask {index}: load failed ({tobjPath}): {e.Message}");
            return null;
        }
    }
}
