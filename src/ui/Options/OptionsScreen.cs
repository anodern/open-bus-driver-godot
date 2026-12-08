using System;
using System.Collections.Generic;
using System.Globalization;
using BusDriver.Core.I18n;
using BusDriver.Core.Vehicle.Input;
using BusDriver.UI.Touch;
using Godot;

namespace BusDriver.UI.Options;

/// <summary>
/// M1 options screen (docs/ui-development-plan.md §5): Display / Audio / Language / Controls tabs that
/// edit the ported Prism3D console variables through <see cref="UiSettings"/>.
///
/// <para><b>Structure.</b> The original game renders the four menus of
/// <c>base/ui/options/*.sii</c> as separate windows with <c>Left arrow / label / Right arrow</c> rows
/// (Display: resolution, fullscreen, anti-aliasing, anisotropy, texture quality, gamma, VSync; Audio:
/// music/sound toggles and volumes; Gameplay: language; Controls: action ↔ binding list). This screen
/// keeps that information and the title conventions but merges the four menus into one page with a tab
/// bar, which matches the plan's M1 mock rather than the 2007 window stack.</para>
///
/// <para><b>Apply model.</b> Display options are staged in a draft and committed by <c>APPLY</c> (the
/// original <c>ui_apply</c>); audio is live-applied through the audio-bus bridge; language switches
/// immediately through <see cref="UiL10n.SetLocale"/> (the original gameplay menu applied it on
/// click). <c>DEFAULT</c> restores the cvar defaults (<c>ui_default</c>).</para>
///
/// <para><b>Wiring.</b> The router owns screen factories, so the main menu (M1 task owner) registers
/// this screen with <see cref="RegisterInto"/> and opens it with <see cref="ShowOptions"/>, or pushes
/// <c>new OptionsScreen()</c> directly. The console alias is the router's <c>ui options</c> command.</para>
/// </summary>
public partial class OptionsScreen : UiScreen {
    /// <summary>Stable router id (also used by <c>ui options</c>).</summary>
    public const string ScreenKey = "options";

    // Console variable names owned by this screen (src/core/console/ConsoleCvarDefaults.cs).
    const string CvarGamma = "r_gamma";
    const string CvarMsaa = "r_msaa";
    const string CvarFullscreen = "r_fullscreen";
    const string CvarMode = "r_mode";
    const string CvarVsync = "r_vsync";
    const string CvarAnisotropy = "r_anisotropy_factor";
    const string CvarTextureDetail = "r_texture_detail";
    const string CvarMusicEnabled = "s_music_enabled";
    const string CvarMusicVolume = "s_music_volume";
    const string CvarSfxEnabled = "s_sfx_enabled";
    const string CvarSfxVolume = "s_sfx_volume";

    static readonly string[] DisplayCvars = {
        CvarGamma, CvarMsaa, CvarFullscreen, CvarMode, CvarVsync, CvarAnisotropy, CvarTextureDetail,
        UiStyle.Cvar,
    };

    static readonly string[] AudioCvars = {
        CvarMusicEnabled, CvarMusicVolume, CvarSfxEnabled, CvarSfxVolume,
    };

    static readonly string[] TouchCvars = {
        TouchInputConfig.CvarMode, TouchInputConfig.CvarSteerMode, TouchInputConfig.CvarPedalMode,
        TouchInputConfig.CvarSensitivity, TouchInputConfig.CvarOpacity, TouchInputConfig.CvarScale,
        TouchInputConfig.CvarHaptics,
    };

    static readonly int[] MsaaValues = { 0, 2, 4, 8 };
    static readonly float[] AnisotropyValues = { 0f, 0.25f, 0.5f, 1f };
    static readonly Vector2I[] StandardResolutions = {
        new(640, 480), new(800, 600), new(1024, 768), new(1152, 864), new(1280, 720),
        new(1280, 800), new(1280, 1024), new(1366, 768), new(1440, 900), new(1600, 900),
        new(1680, 1050), new(1920, 1080), new(1920, 1200), new(2560, 1440),
    };

    /// <summary>Read-only controls list: (input action, translation key, English fallback).</summary>
    static readonly (string Action, string Key, string Fallback)[] ControlActions = {
        ("throttle", "ui.controls.throttle", "Throttle"),
        ("brake", "ui.controls.brake", "Brake"),
        ("clutch", "ui.controls.clutch", "Clutch"),
        ("steer_left", "ui.controls.steer_left", "Steer Left"),
        ("steer_right", "ui.controls.steer_right", "Steer Right"),
        ("handbrake", "ui.controls.handbrake", "Handbrake"),
        ("parking_brake_toggle", "ui.controls.parking_brake", "Parking Brake"),
        ("gear_up", "ui.controls.gear_up", "Shift Up"),
        ("gear_down", "ui.controls.gear_down", "Shift Down"),
        ("engine_start", "ui.controls.engine_start", "Engine Start"),
        ("engine_brake_toggle", "ui.controls.engine_brake", "Engine Brake"),
        ("retarder_up", "ui.controls.retarder_up", "Retarder Up"),
        ("retarder_down", "ui.controls.retarder_down", "Retarder Down"),
        ("horn", "ui.controls.horn", "Horn"),
        ("door_toggle", "ui.controls.doors", "Doors"),
        ("lights_cycle", "ui.controls.lights", "Lights"),
        ("indicator_left", "ui.controls.indicator_left", "Left Indicator"),
        ("indicator_right", "ui.controls.indicator_right", "Right Indicator"),
        ("hazard_lights", "ui.controls.hazard_lights", "Hazard Lights"),
        ("wiper_cycle", "ui.controls.wipers", "Wipers"),
        ("rapid_action", "ui.controls.trailer", "Trailer Coupling"),
        ("pedal_boost", "ui.controls.pedal_boost", "Pedal Boost"),
        ("console_toggle", "ui.controls.console", "Debug Console"),
    };

    /// <summary>Options tab ids; order matches the original menu order (Display/Audio/Gameplay/Controls).</summary>
    public enum OptionsTab {
        /// <summary>Graphics / display menu (<c>base/ui/options/display_menu.sii</c>).</summary>
        Display = 0,

        /// <summary>Audio menu (<c>base/ui/options/audio_menu.sii</c>).</summary>
        Audio = 1,

        /// <summary>Gameplay menu language section (<c>base/ui/options/gameplay_menu.sii</c>).</summary>
        Language = 2,

        /// <summary>Keyboard/controller bindings (<c>base/ui/options/controls_kbd.sii</c>).</summary>
        Controls = 3,
    }

    readonly List<Vector2I> _resolutions = new(StandardResolutions);
    readonly Button?[] _tabButtons = new Button?[4];

    VBoxContainer? _content;
    Label? _status;
    Label? _titleLabel;
    Label? _captionLabel;
    Button? _backButton;
    Button? _defaultButton;
    Button? _applyButton;
    OptionsTab _activeTab = OptionsTab.Display;

    // Display draft (committed by APPLY).
    int _resolutionIndex;
    bool _fullscreen;
    bool _vsync;
    int _msaa;
    float _gamma;
    int _textureDetail;
    float _anisotropy;
    bool _displayDirty;

    string _statusKey = string.Empty;
    string _statusFallback = string.Empty;

    /// <inheritdoc />
    public override string ScreenName => ScreenKey;

    /// <summary>Currently visible tab.</summary>
    public OptionsTab ActiveTab => _activeTab;

    /// <summary>True when the display draft differs from the persisted cvars.</summary>
    public bool IsDisplayDirty => _displayDirty;

    /// <summary>Current footer status message (already localized).</summary>
    public string StatusText => _status?.Text ?? string.Empty;

    /// <summary>Tab content container (rows are rebuilt when the tab or locale changes).</summary>
    public VBoxContainer? ContentRoot => _content;

    /// <summary>Registers this screen's factory on <paramref name="router"/> (idempotent per router).</summary>
    public static void RegisterInto(UiRouter? router) {
        router?.Register(ScreenKey, static () => new OptionsScreen());
    }

    /// <summary>
    /// Convenience for the main menu: registers (if needed) and pushes the options screen.
    /// Returns false when the router is not initialized.
    /// </summary>
    public static bool ShowOptions(UiRouter? router) {
        if (router == null) {
            return false;
        }
        RegisterInto(router);
        return router.ShowByName(ScreenKey);
    }

    /// <summary>Maps a tab id/console alias (<c>display</c>, <c>audio</c>, <c>language</c>, <c>controls</c>).</summary>
    public static OptionsTab ParseTab(string? name) {
        if (string.IsNullOrWhiteSpace(name)) {
            return OptionsTab.Display;
        }
        string normalized = name.Trim().ToLowerInvariant();
        return normalized switch {
            "audio" or "sound" => OptionsTab.Audio,
            "language" or "lang" or "gameplay" => OptionsTab.Language,
            "controls" or "keys" or "bindings" => OptionsTab.Controls,
            _ => OptionsTab.Display,
        };
    }

    // ------------------------------------------------------------------ build

    /// <inheritdoc />
    public override void BuildUi() {
        base.BuildUi();
        Name = "OptionsScreen";

        UiChrome.AddBackdrop(this, Textures);

        var outer = new MarginContainer { Name = "OuterMargin" };
        outer.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        float designWidth = Metrics.ViewportSize.X / Mathf.Max(Metrics.Scale, 0.01f);
        int sideMargin = designWidth < 1500f ? 48 : 96;
        outer.AddThemeConstantOverride("margin_left", Metrics.Px(sideMargin));
        outer.AddThemeConstantOverride("margin_right", Metrics.Px(sideMargin));
        outer.AddThemeConstantOverride("margin_top", Metrics.Px(36f));
        outer.AddThemeConstantOverride("margin_bottom", Metrics.Px(32f));
        AddChild(outer);

        var column = new VBoxContainer {
            Name = "OptionsColumn",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
        };
        column.AddThemeConstantOverride("separation", Metrics.Px(16f));
        outer.AddChild(column);

        BuildHeader(column);
        BuildTabBar(column);
        BuildBody(column);
        BuildFooter(column);

        LoadDisplayDraft();
        RefreshChrome();
    }

    void BuildHeader(Container parent) {
        var header = new HBoxContainer { Name = "Header" };
        header.AddThemeConstantOverride("separation", Metrics.Px(14));

        var pip = new ColorRect {
            Name = "TitlePip",
            Color = UiPalette.Accent,
            CustomMinimumSize = new Vector2(Metrics.Px(4), Metrics.Px(28)),
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        header.AddChild(pip);

        Label title = MakeLabel(UiL10n.Tr("ui_options", "OPTIONS"), "MenuTitle");
        title.Name = "Title";
        title.AutowrapMode = TextServer.AutowrapMode.Off;
        title.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
        _titleLabel = title;
        header.AddChild(title);
        var spacer = new Control { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        header.AddChild(spacer);
        Label caption = MakeLabel(UiL10n.Tr("ui_settings", "SETTINGS"), "SmallLabel",
            HorizontalAlignment.Right);
        caption.Name = "Caption";
        caption.AutowrapMode = TextServer.AutowrapMode.Off;
        caption.AddThemeColorOverride("font_color", UiPalette.TextMuted);
        _captionLabel = caption;
        header.AddChild(caption);
        parent.AddChild(header);
    }

    void BuildTabBar(Container parent) {
        var tabBar = new HBoxContainer { Name = "TabBar" };
        tabBar.AddThemeConstantOverride("separation", Metrics.Px(6f));
        var group = new ButtonGroup();
        for (int i = 0; i < _tabButtons.Length; i++) {
            var tab = (OptionsTab)i;
            Button button = UiChrome.MakeTabButton(Metrics, string.Empty, group);
            button.Name = $"Tab{tab}";
            button.Pressed += () => SelectTab(tab);
            tabBar.AddChild(button);
            _tabButtons[i] = button;
        }
        parent.AddChild(tabBar);
    }

    void BuildBody(Container parent) {
        var panel = new PanelContainer {
            Name = "BodyPanel",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
        };
        parent.AddChild(panel);

        var scroll = new ScrollContainer {
            Name = "Scroll",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
        };
        scroll.AddThemeConstantOverride("separation", Metrics.Px(8f));
        panel.AddChild(scroll);

        _content = new VBoxContainer {
            Name = "OptionsContent",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
        };
        _content.AddThemeConstantOverride("separation", Metrics.Px(8f));
        scroll.AddChild(_content);
    }

    void BuildFooter(Container parent) {
        var footer = new HBoxContainer { Name = "Footer" };
        footer.AddThemeConstantOverride("separation", Metrics.Px(12f));
        parent.AddChild(footer);

        _backButton = UiChrome.MakeGhostButton(Metrics, UiL10n.Tr("ui_back", "BACK"));
        _backButton.Name = "BackButton";
        _backButton.CustomMinimumSize = new Vector2(Metrics.Px(150f), Metrics.Px(48f));
        _backButton.Pressed += OnBackPressed;
        footer.AddChild(_backButton);

        _status = MakeLabel(string.Empty, "SmallLabel", HorizontalAlignment.Center);
        _status.Name = "StatusLabel";
        _status.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        _status.AddThemeColorOverride("font_color", UiPalette.Accent);
        footer.AddChild(_status);

        _defaultButton = UiChrome.MakeButton(Textures, Metrics, UiL10n.Tr("ui_default", "DEFAULT"), primary: false);
        _defaultButton.Name = "DefaultButton";
        _defaultButton.CustomMinimumSize = new Vector2(Metrics.Px(160f), Metrics.Px(48f));
        _defaultButton.Pressed += OnDefaultPressed;
        footer.AddChild(_defaultButton);

        _applyButton = UiChrome.MakeButton(Textures, Metrics, UiL10n.Tr("ui_apply", "APPLY"), primary: true);
        _applyButton.Name = "ApplyButton";
        _applyButton.CustomMinimumSize = new Vector2(Metrics.Px(170f), Metrics.Px(48f));
        _applyButton.Pressed += OnApplyPressed;
        footer.AddChild(_applyButton);
    }

    // ------------------------------------------------------------------ lifecycle

    /// <inheritdoc />
    public override void OnShow() {
        LoadDisplayDraft();
        RefreshTabBar();
        RebuildTab();
        ClearStatus();
    }

    /// <inheritdoc />
    public override void OnThemeChanged(Theme theme) {
        RefreshChrome();
        RefreshTabBar();
        RebuildTab();
    }

    /// <inheritdoc />
    public override void OnLocaleChanged() {
        RefreshChrome();
        RefreshTabBar();
        RebuildTab();
    }

    /// <inheritdoc />
    public override void _UnhandledInput(InputEvent @event) {
        if (@event == null || !@event.IsActionPressed("ui_cancel")) {
            return;
        }
        // The debug console owns input while open.
        if (DebugConsole.Instance?.IsOpen == true) {
            return;
        }
        if (Router != null) {
            Router.Back();
        }
        GetViewport()?.SetInputAsHandled();
    }

    // ------------------------------------------------------------------ chrome / localization

    void RefreshChrome() {
        RefreshTabBar();
        if (_titleLabel != null) {
            _titleLabel.Text = UiL10n.Tr("ui_options", "OPTIONS");
        }
        if (_captionLabel != null) {
            _captionLabel.Text = UiL10n.Tr("ui_settings", "SETTINGS");
        }
        if (_backButton != null) {
            _backButton.Text = UiL10n.Tr("ui_back", "BACK");
        }
        if (_defaultButton != null) {
            _defaultButton.Text = UiL10n.Tr("ui_default", "DEFAULT");
        }
        if (_applyButton != null) {
            _applyButton.Text = UiL10n.Tr("ui_apply", "APPLY");
        }
        if (_status != null) {
            _status.Text = _statusKey.Length == 0 ? string.Empty : UiL10n.Tr(_statusKey, _statusFallback);
        }
    }

    void RefreshTabBar() {
        for (int i = 0; i < _tabButtons.Length; i++) {
            Button? button = _tabButtons[i];
            if (button == null) {
                continue;
            }
            button.Text = TabTitle((OptionsTab)i);
            button.SetPressedNoSignal((OptionsTab)i == _activeTab);
        }
    }

    static string TabTitle(OptionsTab tab) => tab switch {
        OptionsTab.Audio => UiL10n.Tr("ui_audio", "AUDIO"),
        OptionsTab.Language => UiL10n.Tr("ui_language", "LANGUAGE"),
        OptionsTab.Controls => UiL10n.Tr("ui_controls", "CONTROLS"),
        _ => UiL10n.Tr("ui_display", "DISPLAY"),
    };

    void SetStatus(string key, string fallback) {
        _statusKey = key;
        _statusFallback = fallback;
        if (_status != null) {
            _status.Text = UiL10n.Tr(key, fallback);
        }
    }

    void ClearStatus() => SetStatus(string.Empty, string.Empty);

    // ------------------------------------------------------------------ tab selection / content

    /// <summary>Switches to <paramref name="tab"/> and rebuilds the content column.</summary>
    public void SelectTab(OptionsTab tab) {
        if (tab == _activeTab && _content != null && _content.GetChildCount() > 0) {
            return;
        }
        _activeTab = tab;
        RefreshTabBar();
        RebuildTab();
    }

    void RebuildTab() {
        if (_content == null) {
            return;
        }
        foreach (Node child in _content.GetChildren()) {
            _content.RemoveChild(child);
            child.QueueFree();
        }
        switch (_activeTab) {
            case OptionsTab.Audio:
                BuildAudioTab(_content);
                break;
            case OptionsTab.Language:
                BuildLanguageTab(_content);
                break;
            case OptionsTab.Controls:
                BuildControlsTab(_content);
                break;
            default:
                BuildDisplayTab(_content);
                break;
        }
        if (IsInsideTree()) {
            // OptionButton has no entry in UiThemeFactory's theme; copy the Button skin from the tree.
            OptionsRow.SkinDropdowns(_content);
        }
    }

    void BuildDisplayTab(Container parent) {
        parent.AddChild(OptionsRow.Hint(Metrics, "ui.settings.display_hint",
            "Display mode changes are applied immediately. Quality options take effect after a restart."));

        parent.AddChild(OptionsRow.Choice(Metrics, "ui_interface_style", "INTERFACE STYLE",
            new[] { "Modern", "Classic" }, UiStyle.Requested == UiStyle.Classic ? 1 : 0, index => {
                UiStyle.Set(index == 1 ? UiStyle.Classic : UiStyle.Modern);
            }, "ui_restart_required", "Requires a scene restart"));

        parent.AddChild(OptionsRow.Dropdown(Metrics, "ui_resolution", "RESOLUTION",
            ResolutionLabels(), _resolutionIndex, index => {
                _resolutionIndex = index;
                _displayDirty = true;
            }));

        parent.AddChild(OptionsRow.Toggle(Metrics, "ui_fullscreen", "FULLSCREEN", _fullscreen, value => {
            _fullscreen = value;
            _displayDirty = true;
        }));

        parent.AddChild(OptionsRow.Toggle(Metrics, "ui_vsync", "V-SYNC", _vsync, value => {
            _vsync = value;
            _displayDirty = true;
        }));

        parent.AddChild(OptionsRow.Choice(Metrics, "ui_aa_mode", "ANTIALIASING MODE",
            MsaaLabels(), MsaaIndex(_msaa), index => {
                _msaa = MsaaValues[Math.Clamp(index, 0, MsaaValues.Length - 1)];
                _displayDirty = true;
            }, "ui_restart_required", "Requires restart"));

        parent.AddChild(OptionsRow.Choice(Metrics, "ui_anisotrop", "ANISOTROPIC FILTERING",
            AnisotropyLabels(), AnisotropyIndex(_anisotropy), index => {
                _anisotropy = AnisotropyValues[Math.Clamp(index, 0, AnisotropyValues.Length - 1)];
                _displayDirty = true;
            }, "ui_restart_required", "Requires restart"));

        parent.AddChild(OptionsRow.Choice(Metrics, "ui_texture_quality", "TEXTURE QUALITY",
            TextureDetailLabels(), Math.Clamp(_textureDetail, 0, 2), index => {
                _textureDetail = Math.Clamp(index, 0, 2);
                _displayDirty = true;
            }, "ui_restart_required", "Requires restart"));

        parent.AddChild(OptionsRow.Slider(Metrics, "ui_gamma", "GAMMA",
            0.5d, 2.0d, 0.05d, _gamma, value => {
                _gamma = (float)value;
                _displayDirty = true;
            }, value => value.ToString("0.00", CultureInfo.InvariantCulture),
            _ => { }, "ui_restart_required", "Requires restart"));
    }

    void BuildAudioTab(Container parent) {
        parent.AddChild(OptionsRow.Hint(Metrics, "ui.settings.audio_hint",
            "Audio options are applied immediately; the volumes are saved when you release the slider."));

        parent.AddChild(OptionsRow.Toggle(Metrics, "ui_music", "MUSIC",
            UiSettings.GetBool(CvarMusicEnabled, true), value => {
                UiSettings.SetBool(CvarMusicEnabled, value);
                ApplyAudioAndSave();
            }));

        parent.AddChild(OptionsRow.Slider(Metrics, "ui_music_volume", "MUSIC VOLUME",
            0d, 1d, 0.05d, UiSettings.GetFloat(CvarMusicVolume, 0.8f), value => {
                UiSettings.SetFloat(CvarMusicVolume, (float)value);
                UiSettings.ApplyAudioFromCvars();
            }, Percent,
            _ => ApplyAudioAndSave()));

        parent.AddChild(OptionsRow.Toggle(Metrics, "ui_sound", "SOUND EFFECTS",
            UiSettings.GetBool(CvarSfxEnabled, true), value => {
                UiSettings.SetBool(CvarSfxEnabled, value);
                ApplyAudioAndSave();
            }));

        parent.AddChild(OptionsRow.Slider(Metrics, "ui_sound_volume", "SOUND VOLUME",
            0d, 1d, 0.05d, UiSettings.GetFloat(CvarSfxVolume, 1f), value => {
                UiSettings.SetFloat(CvarSfxVolume, (float)value);
                UiSettings.ApplyAudioFromCvars();
            }, Percent,
            _ => ApplyAudioAndSave()));
    }

    void BuildLanguageTab(Container parent) {
        parent.AddChild(OptionsRow.Hint(Metrics, "ui.settings.language_hint",
            "Changing the language updates the interface immediately and remembers the choice."));

        var grid = new GridContainer {
            Name = "LanguageGrid",
            Columns = 3,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        grid.AddThemeConstantOverride("h_separation", Metrics.Px(10f));
        grid.AddThemeConstantOverride("v_separation", Metrics.Px(10f));
        parent.AddChild(grid);

        string current = UiLocales.Normalize(UiL10n.Locale);
        var group = new ButtonGroup();
        foreach (string locale in UiLocales.All) {
            string code = locale;
            bool selected = string.Equals(code, current, StringComparison.OrdinalIgnoreCase);
            var button = new Button {
                Name = $"Locale_{code}",
                Text = selected ? $"\u25CF {UiLocales.DisplayName(code)}" : UiLocales.DisplayName(code),
                ToggleMode = true,
                ButtonGroup = group,
                ButtonPressed = selected,
                Alignment = HorizontalAlignment.Left,
                SizeFlagsHorizontal = SizeFlags.ExpandFill,
                CustomMinimumSize = new Vector2(0f, Metrics.Px(50f)),
                FocusMode = FocusModeEnum.All,
                MouseDefaultCursorShape = CursorShape.PointingHand,
            };
            button.Pressed += () => OnLanguageSelected(code);
            grid.AddChild(button);
        }

        parent.AddChild(MakeLabel(
            UiL10n.Tr("ui_language_name", "The original game shipped these 12 interface languages."),
            "SmallLabel"));
    }

    void BuildControlsTab(Container parent) {
        parent.AddChild(OptionsRow.Hint(Metrics, "ui.controls.hint",
            "Key bindings are read-only in this build. Rebinding arrives with the M3 controls editor."));

        TouchOptionsSection.Add(parent, Metrics);

        foreach ((string action, string key, string fallback) in ControlActions) {
            parent.AddChild(OptionsRow.Value(Metrics, key, fallback, FormatBindings(action), keycap: true));
        }
    }

    // ------------------------------------------------------------------ language

    void OnLanguageSelected(string locale) {
        if (string.Equals(UiLocales.Normalize(UiL10n.Locale), UiLocales.Normalize(locale),
                StringComparison.OrdinalIgnoreCase)) {
            return;
        }
        if (UiL10n.SetLocale(locale)) {
            SetStatus("ui.settings.language_applied", "Language applied.");
        } else {
            SetStatus("ui.settings.language_unavailable",
                "The language catalog is not available in this build.");
            RefreshTabBar();
            RebuildTab();
        }
    }

    // ------------------------------------------------------------------ display apply

    void LoadDisplayDraft() {
        string mode = UiSettings.GetString(CvarMode, UiSettings.DefaultString(CvarMode) ?? "800x600x32x0");
        Vector2I size = ParseMode(mode);
        int index = _resolutions.IndexOf(size);
        if (index < 0 && size.X > 0 && size.Y > 0) {
            _resolutions.Add(size);
            index = _resolutions.Count - 1;
        }
        _resolutionIndex = index < 0 ? 1 : index;
        _fullscreen = UiSettings.GetBool(CvarFullscreen, UiSettings.DefaultInt(CvarFullscreen) != 0);
        _vsync = UiSettings.GetBool(CvarVsync, UiSettings.DefaultInt(CvarVsync) != 0);
        _msaa = UiSettings.GetInt(CvarMsaa, UiSettings.DefaultInt(CvarMsaa));
        _gamma = UiSettings.GetFloat(CvarGamma, UiSettings.DefaultFloat(CvarGamma));
        _textureDetail = UiSettings.GetInt(CvarTextureDetail, UiSettings.DefaultInt(CvarTextureDetail));
        _anisotropy = UiSettings.GetFloat(CvarAnisotropy, UiSettings.DefaultFloat(CvarAnisotropy));
        _displayDirty = false;
    }

    /// <summary>Writes the display draft to the cvars and applies the window mode (no config save).</summary>
    bool ApplyDisplayDraft() {
        bool ok = UiSettings.SetString(CvarMode, FormatMode(_resolutions[_resolutionIndex]));
        ok &= UiSettings.SetBool(CvarFullscreen, _fullscreen);
        ok &= UiSettings.SetBool(CvarVsync, _vsync);
        ok &= UiSettings.SetInt(CvarMsaa, _msaa);
        ok &= UiSettings.SetFloat(CvarGamma, _gamma);
        ok &= UiSettings.SetInt(CvarTextureDetail, _textureDetail);
        ok &= UiSettings.SetFloat(CvarAnisotropy, _anisotropy);
        ApplyWindowSettings();
        _displayDirty = false;
        return ok;
    }

    void ApplyWindowSettings() {
        string driver = DisplayServer.GetName();
        if (string.IsNullOrEmpty(driver) ||
            driver.Equals("headless", StringComparison.OrdinalIgnoreCase)) {
            // Headless smoke tests / servers have no real window: keep the cvars only.
            return;
        }
        try {
            DisplayServer.WindowSetVsyncMode(_vsync
                ? DisplayServer.VSyncMode.Enabled
                : DisplayServer.VSyncMode.Disabled);
            DisplayServer.WindowSetMode(_fullscreen
                ? DisplayServer.WindowMode.Fullscreen
                : DisplayServer.WindowMode.Windowed);
            if (!_fullscreen) {
                Vector2I size = _resolutions[_resolutionIndex];
                DisplayServer.WindowSetSize(new Vector2I(size.X, size.Y));
            }
        } catch (Exception e) {
            GD.PushWarning($"[ui] OptionsScreen: display mode could not be applied: {e.Message}");
        }
    }

    // ------------------------------------------------------------------ footer actions

    void OnBackPressed() {
        Router?.Back();
    }

    void OnDefaultPressed() {
        foreach (string name in DisplayCvars) {
            UiSettings.ResetToDefault(name);
        }
        foreach (string name in AudioCvars) {
            UiSettings.ResetToDefault(name);
        }
        foreach (string name in TouchCvars) {
            UiSettings.ResetToDefault(name);
        }
        UiSettings.ResetToDefault(L10n.LocaleCvar);
        TouchControlsState.Refresh();
        LoadDisplayDraft();
        RefreshTabBar();
        RebuildTab();
        ApplyDisplayDraft();
        UiSettings.ApplyAudioFromCvars();
        UiL10n.SetLocale(UiLocales.Default);
        bool saved = UiSettings.Save();
        SetStatus(saved ? "ui.settings.defaults_restored" : "ui.settings.defaults_not_saved",
            saved ? "Defaults restored." : "Defaults restored, but the config file could not be written.");
    }

    void OnApplyPressed() => ApplySettings();

    /// <summary>
    /// Commits the current tab (the footer APPLY button): display draft, audio re-apply, then persists the
    /// console config. Returns true when the cvar write succeeded (config saving is reported separately in
    /// <see cref="StatusText"/> because a headless build has no config file).
    /// </summary>
    public bool ApplySettings() {
        bool applied = true;
        // APPLY commits the display draft even when the user changed it on the Display tab and then
        // switched tabs before pressing the footer button (the draft is page-wide, not tab-local).
        if (_displayDirty) {
            applied &= ApplyDisplayDraft();
        }
        if (_activeTab == OptionsTab.Audio) {
            applied &= UiSettings.ApplyAudioFromCvars();
        } else if (_activeTab == OptionsTab.Controls) {
            SetStatus("ui.settings.controls_readonly",
                "Key bindings are read-only in this build.");
            return true;
        }
        bool saved = UiSettings.Save();
        if (_activeTab == OptionsTab.Language) {
            SetStatus("ui.settings.language_applied", "Language applied.");
        } else if (!saved) {
            SetStatus("ui.settings.not_saved",
                "Settings applied, but the config file could not be written.");
        } else if (!applied) {
            SetStatus("ui.settings.apply_failed", "Some settings could not be applied.");
        } else {
            SetStatus("ui.settings.applied", "Settings applied and saved.");
        }
        return applied;
    }

    void ApplyAudioAndSave() {
        UiSettings.ApplyAudioFromCvars();
        bool saved = UiSettings.Save();
        if (!saved) {
            SetStatus("ui.settings.not_saved",
                "Settings applied, but the config file could not be written.");
        } else {
            ClearStatus();
        }
    }

    // ------------------------------------------------------------------ label helpers

    string[] ResolutionLabels() {
        var labels = new string[_resolutions.Count];
        for (int i = 0; i < _resolutions.Count; i++) {
            labels[i] = $"{_resolutions[i].X}x{_resolutions[i].Y}";
        }
        return labels;
    }

    static string[] MsaaLabels() => new[] {
        UiL10n.Tr("ui_off", "OFF"), "2x", "4x", "8x",
    };

    static string[] AnisotropyLabels() => new[] {
        UiL10n.Tr("ui_off", "OFF"), "2x", "4x", "8x",
    };

    static string[] TextureDetailLabels() => new[] {
        UiL10n.Tr("ui_low", "LOW"), UiL10n.Tr("ui_medium", "MEDIUM"), UiL10n.Tr("ui_high", "HIGH"),
    };

    static int MsaaIndex(int value) {
        int best = 0;
        for (int i = 1; i < MsaaValues.Length; i++) {
            if (Math.Abs(MsaaValues[i] - value) < Math.Abs(MsaaValues[best] - value)) {
                best = i;
            }
        }
        return best;
    }

    static int AnisotropyIndex(float value) {
        int best = 0;
        for (int i = 1; i < AnisotropyValues.Length; i++) {
            if (Math.Abs(AnisotropyValues[i] - value) < Math.Abs(AnisotropyValues[best] - value)) {
                best = i;
            }
        }
        return best;
    }

    static string Percent(double value) => $"{value * 100d:0}%";

    // ------------------------------------------------------------------ r_mode / bindings helpers

    /// <summary>Parses the original <c>WxHx32xR</c> mode string; returns zero when unreadable.</summary>
    public static Vector2I ParseMode(string mode) {
        if (string.IsNullOrWhiteSpace(mode)) {
            return Vector2I.Zero;
        }
        string[] parts = mode.Split('x', 'X');
        if (parts.Length < 2 ||
            !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int width) ||
            !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int height)) {
            return Vector2I.Zero;
        }
        return width <= 0 || height <= 0 ? Vector2I.Zero : new Vector2I(width, height);
    }

    /// <summary>Formats a window size in the original cvar layout (<c>800x600x32x0</c>).</summary>
    public static string FormatMode(Vector2I size) =>
        string.Create(CultureInfo.InvariantCulture, $"{size.X}x{size.Y}x32x0");

    /// <summary>Formats the current input bindings of <paramref name="action"/> ("W", "W / Up", "-").</summary>
    public static string FormatBindings(string action) {
        if (!InputMap.HasAction(action)) {
            return "-";
        }
        Godot.Collections.Array<InputEvent> events = InputMap.ActionGetEvents(action);
        var parts = new List<string>();
        foreach (InputEvent inputEvent in events) {
            string? text = inputEvent switch {
                InputEventKey key => FormatKey(key),
                InputEventJoypadButton button => $"Pad {button.ButtonIndex}",
                InputEventJoypadMotion motion => $"Axis {motion.Axis}{(motion.AxisValue >= 0f ? "+" : "-")}",
                InputEventMouseButton mouse => $"Mouse {mouse.ButtonIndex}",
                _ => null,
            };
            if (!string.IsNullOrEmpty(text) && !parts.Contains(text)) {
                parts.Add(text!);
            }
        }
        return parts.Count == 0 ? "-" : string.Join(" / ", parts);
    }

    static string FormatKey(InputEventKey key) {
        Key code = key.Keycode != Key.None ? key.Keycode : key.PhysicalKeycode;
        string label = OS.GetKeycodeString(code);
        return string.IsNullOrEmpty(label) ? code.ToString() : label;
    }
}
