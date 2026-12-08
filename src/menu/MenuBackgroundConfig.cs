using System;
using System.IO;
using BusDriver.Core;
using Godot;
using SimpleJSON;

namespace BusDriver.Menu;

/// <summary>
/// Tuning for the main-menu background, read from <c>/config/menu/background.json</c> through the
/// game VFS (the project's <c>config/</c> layer sits below base/mods, so a mod can override it).
///
/// <para>Missing/invalid data falls back to the defaults documented in the file; a malformed file
/// never prevents the menu from running.</para>
/// </summary>
public sealed class MenuBackgroundConfig {
    public const string VfsPath = "/config/menu/background.json";

    /// <summary>Chase camera offset in the vehicle frame (behind/above), metres.</summary>
    public Vector3 FollowOffset { get; private set; } = new(0f, 3.8f, -9f);

    /// <summary>Look-ahead along the vehicle's forward axis, metres.</summary>
    public float FollowLookAhead { get; private set; } = 2f;

    /// <summary>Chase position damping rate (1/s).</summary>
    public float FollowDamping { get; private set; } = 3f;

    /// <summary>Background render scale; the project keeps 1.0 (native pixels).</summary>
    public float RenderScale { get; private set; } = 1f;

    /// <summary>Apply the scene's <c>sun_idx</c>/<c>sky_idx</c> (data-authored lighting).</summary>
    public bool SceneLighting { get; private set; } = true;

    public string LastError { get; private set; } = "";

    public static MenuBackgroundConfig Load() {
        var config = new MenuBackgroundConfig();
        try {
            if (!GamePaths.Vfs.Exists(VfsPath)) {
                return config;
            }
            string text;
            using (var reader = new StreamReader(GamePaths.Vfs.OpenRead(VfsPath))) {
                text = reader.ReadToEnd();
            }
            JSONNode root = JSON.Parse(text);
            if (root == null) {
                config.LastError = $"{VfsPath}: 空文档";
                return config;
            }

            JSONNode follow = root["follow_camera"];
            if (follow != null) {
                config.FollowOffset = ReadVector(follow["offset"], config.FollowOffset);
                config.FollowLookAhead = ReadFloat(follow["look_ahead"], config.FollowLookAhead);
                config.FollowDamping = ReadFloat(follow["damping"], config.FollowDamping);
            }
            JSONNode render = root["render"];
            if (render != null) {
                config.RenderScale = Mathf.Clamp(ReadFloat(render["scale"], config.RenderScale), 0.25f, 2f);
            }
            JSONNode lighting = root["scene_lighting"];
            if (lighting != null) {
                config.SceneLighting = lighting.AsBool;
            }

            string env = (OS.GetEnvironment("BUSDRIVER_MENU_BG_SCENE_LIGHTING") ?? string.Empty).Trim();
            if (env == "0") {
                config.SceneLighting = false;
            } else if (env == "1") {
                config.SceneLighting = true;
            }
        } catch (Exception e) {
            config.LastError = $"{VfsPath}: {e.Message}";
        }
        return config;
    }

    static Vector3 ReadVector(JSONNode node, Vector3 fallback) {
        if (node is JSONArray array && array.Count >= 3) {
            return new Vector3(array[0].AsFloat, array[1].AsFloat, array[2].AsFloat);
        }
        return fallback;
    }

    static float ReadFloat(JSONNode node, float fallback) {
        if (node == null) {
            return fallback;
        }
        float value = node.AsFloat;
        return float.IsFinite(value) ? value : fallback;
    }
}
