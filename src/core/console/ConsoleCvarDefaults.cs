namespace BusDriver.Core.Terminal;

public readonly struct ConsoleCvarDefinition {
    public ConsoleCvarDefinition(string name, ConsoleCvarType type, string defaultValue, ConsoleCvarFlags flags) {
        Name = name;
        Type = type;
        DefaultValue = defaultValue;
        Flags = flags;
    }

    public string Name { get; }
    public ConsoleCvarType Type { get; }
    public string DefaultValue { get; }
    public ConsoleCvarFlags Flags { get; }
}

/// <summary>
/// The original 60 static cvars (exe .data objects, 0xD0 bytes each), verified against the user's
/// config.cfg in docs/debug-console-exe-recon.md §9. 56 are saved to config.cfg; <c>sys_info</c> is
/// read-only, <c>p_profile_draws</c>/<c>fx_flat_factor</c> are internal, and <c>g_show_mirrors</c> is
/// session-only (F9 shortcut, never persisted). Port-only UI cvars are appended (<c>g_intro</c>,
/// <c>g_loading_press_key</c> for the SII startup/loading screens, plus the <c>g_touch_*</c> mobile
/// controls from docs/mobile-input-design.md §9).
/// </summary>
public static class ConsoleCvarDefaults {
    const ConsoleCvarFlags S = ConsoleCvarFlags.Saved;
    const ConsoleCvarFlags R = ConsoleCvarFlags.ReadOnly;
    const ConsoleCvarFlags N = ConsoleCvarFlags.None;

    public static readonly ConsoleCvarDefinition[] All = {
        new("g_minicon", ConsoleCvarType.Int, "0", S),
        new("g_console", ConsoleCvarType.Int, "0", S),
        new("r_gamma", ConsoleCvarType.Float, "1.0", S),
        new("r_path", ConsoleCvarType.Int, "5", S),
        new("r_msaa", ConsoleCvarType.Int, "4", S),
        new("r_fullscreen", ConsoleCvarType.Int, "1", S),
        new("r_mode", ConsoleCvarType.String, "800x600x32x0", S),
        new("r_device", ConsoleCvarType.String, "gl", S),
        new("r_driver", ConsoleCvarType.String, "gl", S),
        new("g_steering_func_param", ConsoleCvarType.Float, "0.1", S),
        new("g_joy_axis_brake_dz", ConsoleCvarType.Float, "0.0", S),
        new("g_joy_axis_brake", ConsoleCvarType.Int, "7", S),
        new("g_joy_ff_gain", ConsoleCvarType.Float, "1.0", S),
        new("g_joy_axis_throttle_dz", ConsoleCvarType.Float, "0.0", S),
        new("g_joy_axis_throttle", ConsoleCvarType.Int, "7", S),
        new("g_joy_axis_ff", ConsoleCvarType.Int, "0", S),
        new("g_joy_axis_combine", ConsoleCvarType.Int, "0", S),
        new("g_joy_axis_steer_dz", ConsoleCvarType.Float, "0.0", S),
        new("g_joy_axis_steer", ConsoleCvarType.Int, "7", S),
        new("g_clock_24", ConsoleCvarType.Int, "0", S),
        new("g_quality", ConsoleCvarType.Int, "2", S),
        new("g_reflection", ConsoleCvarType.Int, "0", S),
        new("g_mph", ConsoleCvarType.Int, "1", S),
        new("g_show_map", ConsoleCvarType.Int, "0", S),
        // Classic backend's original bottom-left navigation map defaults on; the modern
        // full-screen route map keeps its own g_show_map default off.
        new("g_show_map_classic", ConsoleCvarType.Int, "1", S),
        // Port-only UI preferences (not part of the original 60): startup intro playback and the
        // original loading screen's "press any key" wait. Defaults match the source game.
        new("g_intro", ConsoleCvarType.Int, "1", S),
        new("g_loading_press_key", ConsoleCvarType.Int, "1", S),
        // Session-only (2026-11-29): F9 is a shortcut, not a persisted preference. Not loaded from
        // or written to config.cfg, so an old F9-written "1" is ignored and the default stays off.
        // An explicit `uset g_show_mirrors 1` still works for the current session only.
        new("g_show_mirrors", ConsoleCvarType.Int, "0", N),
        new("g_points", ConsoleCvarType.Float, "0.0", S),
        new("g_flyspeed", ConsoleCvarType.Float, "0.0", S),
        new("g_lang", ConsoleCvarType.String, "en_us", S),
        // Mobile touch controls (docs/mobile-input-design.md §9). Saved so a phone/tablet keeps the
        // chosen layout; `auto` enables them only when the display reports a touchscreen.
        new("g_touch_mode", ConsoleCvarType.String, "auto", S),
        new("g_touch_steer", ConsoleCvarType.String, "buttons", S),
        new("g_touch_pedal", ConsoleCvarType.String, "buttons", S),
        new("g_touch_sensitivity", ConsoleCvarType.Float, "1.0", S),
        new("g_touch_opacity", ConsoleCvarType.Float, "0.7", S),
        new("g_touch_scale", ConsoleCvarType.Float, "1.0", S),
        new("g_touch_haptics", ConsoleCvarType.Int, "1", S),
        // Original SII front end ships by default; the modern backend is opt-in through
        // ui.local.cfg (style=modern), BUSDRIVER_UI_STYLE or this cvar.
        new("g_ui_style", ConsoleCvarType.String, "classic", S),
        new("g_colbox", ConsoleCvarType.Int, "0", S),
        new("g_texture_usage_stats", ConsoleCvarType.Int, "0", S),
        new("g_fps", ConsoleCvarType.Int, "0", S),
        new("ds8_mix_channels", ConsoleCvarType.Int, "2", S),
        new("ds8_mix_depth", ConsoleCvarType.Int, "16", S),
        new("ds8_mix_rate", ConsoleCvarType.Int, "44100", S),
        new("ds8_reverse_stereo", ConsoleCvarType.Int, "0", S),
        new("s_acceleration", ConsoleCvarType.Int, "0", S),
        new("s_mix_channels", ConsoleCvarType.Int, "2", S),
        new("s_mix_depth", ConsoleCvarType.Int, "16", S),
        new("s_mix_rate", ConsoleCvarType.Int, "44100", S),
        new("s_sfx_enabled", ConsoleCvarType.Int, "1", S),
        new("s_music_enabled", ConsoleCvarType.Int, "1", S),
        new("s_sfx_volume", ConsoleCvarType.Float, "1.0", S),
        new("s_music_volume", ConsoleCvarType.Float, "0.8", S),
        new("s_reverse_stereo", ConsoleCvarType.Int, "0", S),
        new("s_device", ConsoleCvarType.String, "ds8", S),
        new("r_vsync", ConsoleCvarType.Int, "1", S),
        new("r_quirks", ConsoleCvarType.Int, "0", S),
        new("r_anisotropy_factor", ConsoleCvarType.Float, "0.25", S),
        new("r_texture_detail", ConsoleCvarType.Int, "0", S),
        new("i_force_gain", ConsoleCvarType.Float, "1.0", S),
        new("i_feedback", ConsoleCvarType.Int, "1", S),
        new("i_joystick2", ConsoleCvarType.Int, "-1", S),
        new("i_joystick1", ConsoleCvarType.Int, "-1", S),
        new("i_deadzone", ConsoleCvarType.Float, "0.0", S),
        new("i_device", ConsoleCvarType.String, "di8", S),
        new("m_invert", ConsoleCvarType.Int, "0", S),
        new("m_sensitivity", ConsoleCvarType.Float, "0.33", S),
        new("m_filter", ConsoleCvarType.Int, "0", S),
        new("sys_info", ConsoleCvarType.String, "<unknown>", R),
        new("p_profile_draws", ConsoleCvarType.Int, "0", N),
        new("fx_flat_factor", ConsoleCvarType.Float, "0.4", N),
    };
}
