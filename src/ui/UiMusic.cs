using System;
using System.IO;
using BusDriver.Core;
using Godot;

namespace BusDriver.UI;

/// <summary>
/// The two original music cues of the menu front end: <c>/sound/music/intro_music.ogg</c> while the
/// startup sequence plays and <c>/sound/music/menu_music.ogg</c> for the main menu (including the
/// return from a route). Both are read through <see cref="GamePaths.Vfs"/> and played on the shared
/// <see cref="BusDriver.Audio.MusicPlayer"/> (which routes to the <c>Music</c> bus, so the
/// <c>s_music_*</c> settings apply).
///
/// <para>Missing data or a headless audio driver makes every call a safe no-op. The track is cached
/// after the first load, and switching cues reuses the same player (short fade-in; the old cue is
/// replaced at the scene transition).</para>
/// </summary>
public static class UiMusic {
    public const string IntroPath = "/sound/music/intro_music.ogg";
    public const string MenuPath = "/sound/music/menu_music.ogg";

    static AudioStream? _intro;
    static AudioStream? _menu;
    static bool _introTried;
    static bool _menuTried;

    /// <summary>Current logical cue: <c>""</c>, <c>"intro"</c> or <c>"menu"</c> (test/diagnostic hook).</summary>
    public static string CurrentTrack { get; private set; } = string.Empty;

    /// <summary>True once the intro cue was requested successfully.</summary>
    public static bool IsIntroLoaded => _intro != null;

    /// <summary>True once the menu cue was requested successfully.</summary>
    public static bool IsMenuLoaded => _menu != null;

    /// <summary>Starts (or keeps) the original intro music, with the player's fade-in.</summary>
    public static bool PlayIntro() => Play(IntroPath, ref _intro, ref _introTried, "intro");

    /// <summary>Starts (or keeps) the original menu music.</summary>
    public static bool PlayMenu() => Play(MenuPath, ref _menu, ref _menuTried, "menu");

    /// <summary>
    /// First-boot front end: the intro cue keeps playing through the main menu and mission select
    /// until a mission launch. If the intro was skipped before the splash (or its data is missing)
    /// this starts the cue here so the first front end is never silent.
    /// </summary>
    public static bool ContinueFirstBootMusic() => CurrentTrack == "intro" || PlayIntro();

    /// <summary>Stops the current music (default: short fade-out).</summary>
    public static void Stop(bool fade = true) {
        CurrentTrack = string.Empty;
        BusDriver.Audio.MusicPlayer? player = BusDriver.Audio.MusicPlayer.Instance;
        if (player != null && GodotObject.IsInstanceValid(player)) {
            player.StopMusic(fade);
        }
    }

    /// <summary>Drops the cached streams (tests/remount).</summary>
    public static void ResetCache() {
        _intro = null;
        _menu = null;
        _introTried = false;
        _menuTried = false;
        CurrentTrack = string.Empty;
    }

    static bool Play(string path, ref AudioStream? cache, ref bool tried, string track) {
        BusDriver.Audio.MusicPlayer? player = BusDriver.Audio.MusicPlayer.Instance;
        if (player == null || !GodotObject.IsInstanceValid(player)) {
            player = BusDriver.Audio.MusicPlayer.EnsureFor(UiRoot.Instance);
        }

        if (player == null || !GodotObject.IsInstanceValid(player)) {
            return false;
        }

        if (cache == null && !tried) {
            tried = true;
            cache = Load(path);
        }

        if (cache == null) {
            return false;
        }

        player.SetMusic(cache, fade: true);
        CurrentTrack = track;
        return true;
    }

    static AudioStream? Load(string path) {
        try {
            if (!GamePaths.Vfs.Exists(path)) {
                GD.PushWarning($"[ui-music] '{path}' is not mounted; cue skipped.");
                return null;
            }

            using Stream stream = GamePaths.Vfs.OpenRead(path);
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            AudioStreamOggVorbis ogg = AudioStreamOggVorbis.LoadFromBuffer(buffer.ToArray());
            // The front-end cues are ambient loops: the intro track carries the first front end
            // (menu + mission select) until a mission starts, and the menu track carries returns.
            ogg.Loop = true;
            return ogg;
        } catch (Exception e) {
            GD.PushWarning($"[ui-music] failed to load '{path}': {e.Message}");
            return null;
        }
    }
}
