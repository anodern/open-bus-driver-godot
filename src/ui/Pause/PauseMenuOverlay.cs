using System;
using System.Collections.Generic;
using System.Globalization;
using BusDriver.ConsoleHosts;
using BusDriver.Core.I18n;
using BusDriver.UI.Options;
using BusDriver.UI.Touch;
using Godot;

namespace BusDriver.UI.Pause;

/// <summary>
/// In-game pause menu (docs/ui-development-plan.md §5 M3).
///
/// <para>Gameplay scenes do not host <see cref="UiRoot"/>, so the pause menu is a scene-independent
/// <see cref="CanvasLayer"/> mounted on <c>SceneTree.Root</c> (same lifetime strategy as
/// <see cref="BusDriver.UI.Loading.LoadingOverlay"/>). It pauses the tree while open, keeps the original
/// pause state (<c>_wasPausedBefore</c>) so a scene that was already paused — e.g. through the console's
/// <c>pause</c> command — is not silently resumed, and restores that state on close.</para>
///
/// <para><b>Input.</b> <c>Esc</c> (<c>ui_cancel</c>) is handled in <see cref="_UnhandledInput"/>: with the
/// console open the overlay yields (the console owns the keyboard, see <c>ConsoleInputLock</c>) and never
/// consumes the event; otherwise <c>Esc</c> opens the pause menu, closes the embedded options panel, or
/// resumes. The overlay runs in <see cref="Node.ProcessModeEnum.Always"/>, so it keeps receiving input
/// while the tree is paused.</para>
///
/// <para><b>Options.</b> The embedded options panel reuses <see cref="OptionsRow"/> and
/// <see cref="UiSettings"/>. Audio + language are live and persisted; display parameters and the key
/// bindings are read-only here (M1 already owns the editable display page in the main-menu options
/// screen, and the controls editor arrives later).</para>
///
/// <para><b>Quit.</b> <see cref="QuitToMainMenu"/> restores the pre-pause state and switches to the main
/// menu either through <see cref="SceneChangeOverride"/> (self-tests / headless) or through
/// <see cref="SceneTree.ChangeSceneToFile"/>. The overlay never edits <c>project.godot</c>.</para>
/// </summary>
public partial class PauseMenuOverlay : CanvasLayer {
    /// <summary>Canvas layer used for the pause overlay (above the debug console's 100 and the loading 120).</summary>
    public const int OverlayLayer = 130;

    /// <summary>Main-menu scene opened by <see cref="QuitToMainMenu"/>.</summary>
    public const string MainMenuScenePath = "res://scenes/ui/UiRoot.tscn";

    /// <summary>Scene swapped to when quitting; self-tests install a capture delegate instead.</summary>
    public static Action<string>? SceneChangeOverride;

    /// <summary>Live overlay (<c>null</c> until <see cref="Ensure"/> ran / after the tree exited).</summary>
    public static PauseMenuOverlay? Instance { get; private set; }

    /// <summary>Embedded options pages; order matches the M1 options screen.</summary>
    public enum PauseOptionsTab {
        /// <summary>Read-only view of the current display cvars.</summary>
        Display = 0,

        /// <summary>Music / sound effects volume and mute toggles.</summary>
        Audio = 1,

        /// <summary>Interface language picker (12 original locales).</summary>
        Language = 2,

        /// <summary>Read-only input binding list.</summary>
        Controls = 3,
    }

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

    static readonly int[] MsaaValues = { 0, 2, 4, 8 };
    static readonly float[] AnisotropyValues = { 0f, 0.25f, 0.5f, 1f };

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

    readonly UiMetrics _metrics = new();
    readonly Button?[] _tabButtons = new Button?[4];

    Control? _root;
    Panel? _pausePanel;
    Panel? _optionsPanel;
    VBoxContainer? _optionsContent;
    Label? _titleLabel;
    Label? _optionsTitleLabel;
    Label? _hintLabel;
    Label? _statusLabel;
    Button? _resumeButton;
    Button? _optionsButton;
    Button? _quitButton;
    Button? _optionsBackButton;

    PauseOptionsTab _activeTab = PauseOptionsTab.Display;
    bool _optionsOpen;
    bool _wasPausedBefore;
    bool _localeListenerAdded;
    IDisposable? _backToken;

    /// <summary>True while the overlay is on screen.</summary>
    public bool IsOpen => _root?.Visible == true;

    /// <summary>True while the embedded options page (not the pause buttons) is visible.</summary>
    public bool IsOptionsOpen => _optionsOpen && IsOpen;

    /// <summary>Currently selected embedded options page.</summary>
    public PauseOptionsTab ActiveTab => _activeTab;

    /// <summary>Root control owning the theme and the backdrop (exposed for the self-test).</summary>
    public Control? Root => _root;

    /// <summary>Responsive metrics owned by the overlay.</summary>
    public UiMetrics Metrics => _metrics;

    /// <summary>Raised after the player resumes through <see cref="Resume"/>.</summary>
    public event Action? Resumed;

    /// <summary>Resume button (exposed for the self-test).</summary>
    public Button? ResumeButton => _resumeButton;

    /// <summary>Options button (exposed for the self-test).</summary>
    public Button? OptionsButton => _optionsButton;

    /// <summary>Quit button (exposed for the self-test).</summary>
    public Button? QuitButton => _quitButton;

    /// <summary>Back button of the embedded options page (exposed for the self-test).</summary>
    public Button? OptionsBackButton => _optionsBackButton;

    /// <summary>Embedded options rows container (exposed for the self-test).</summary>
    public Container? OptionsContent => _optionsContent;

    /// <summary>Embedded options status line (exposed for the self-test).</summary>
    public Label? StatusLabel => _statusLabel;

    /// <summary>Current pause title banner text (exposed for the self-test).</summary>
    public string TitleText => _titleLabel?.Text ?? string.Empty;

    // ---------------------------------------------------------------- static entry points

    /// <summary>
    /// Returns the live overlay, creating (and mounting under <c>SceneTree.Root</c>) one when needed.
    /// Safe to call outside <c>_Ready</c>; returns <c>null</c> only when there is no live scene tree.
    /// </summary>
    public static PauseMenuOverlay? Ensure() {
        if (Instance != null && GodotObject.IsInstanceValid(Instance)) {
            return Instance;
        }
        SceneTree? tree = Engine.GetMainLoop() as SceneTree;
        if (tree?.Root == null) {
            GD.PushWarning("[pause] PauseMenuOverlay.Ensure() called without a live SceneTree.");
            return null;
        }
        var overlay = new PauseMenuOverlay {
            Name = "PauseMenuOverlay",
            Layer = OverlayLayer,
            ProcessMode = ProcessModeEnum.Always,
        };
        tree.Root.AddChild(overlay);
        return Instance;
    }

    /// <summary>Pauses the tree and shows the pause panel (no-op when already open).</summary>
    public new static void Show() {
        PauseMenuOverlay? overlay = Ensure();
        overlay?.ShowInternal();
    }

    /// <summary>Hides the overlay and restores the pause state captured when it opened.</summary>
    public new static void Hide() {
        if (Instance != null && GodotObject.IsInstanceValid(Instance)) {
            Instance.HideInternal();
        }
    }

    /// <summary>Opens the pause menu when closed, resumes when open.</summary>
    public static void Toggle() {
        PauseMenuOverlay? overlay = Ensure();
        if (overlay == null) {
            return;
        }
        if (overlay.IsOpen) {
            overlay.Resume();
        } else {
            overlay.ShowInternal();
        }
    }

    // ---------------------------------------------------------------- lifecycle

    public override void _Ready() {
        Instance = this;
        Layer = OverlayLayer;
        ProcessMode = ProcessModeEnum.Always;
        Build();
        _metrics.Changed += OnMetricsChanged;
        try {
            Viewport? viewport = GetViewport();
            if (viewport != null) {
                viewport.SizeChanged += OnViewportSizeChanged;
            }
        } catch (ObjectDisposedException) {
            // No viewport yet (headless early boot); the design baseline is used instead.
        }
        if (UiL10n.Ready) {
            try {
                UiL10n.AddListener(OnLocaleChanged);
                _localeListenerAdded = true;
            } catch (Exception e) {
                GD.PushWarning($"[pause] overlay could not subscribe to LocaleChanged: {e.Message}");
            }
        }
        _backToken = UiBackRouter.Register(this, 20, HandleBackRequest);
    }

    /// <summary>
    /// Android system back: the pause menu is the lowest-priority gameplay handler, so map / result /
    /// vehicle-picker overlays close first (they register at a higher priority).
    /// </summary>
    bool HandleBackRequest() {
        if (ConsoleOwnsInput() || ConsoleModalLock.Held) {
            return false;
        }
        if (!IsOpen) {
            if (!CanOpenFromCurrentScene()) {
                return false;
            }
            ShowInternal();
            return true;
        }
        if (_optionsOpen) {
            CloseOptions();
            return true;
        }
        Resume();
        return true;
    }

    public override void _Notification(int what) {
        if (what == UiBackRouter.GoBackNotification) {
            UiBackRouter.Dispatch();
        }
    }

    public override void _ExitTree() {
        _backToken?.Dispose();
        _backToken = null;
        if (_localeListenerAdded) {
            UiL10n.RemoveListener(OnLocaleChanged);
            _localeListenerAdded = false;
        }
        _metrics.Changed -= OnMetricsChanged;
        try {
            Viewport? viewport = GetViewport();
            if (viewport != null && GodotObject.IsInstanceValid(viewport)) {
                viewport.SizeChanged -= OnViewportSizeChanged;
            }
        } catch (ObjectDisposedException) {
            // Shutting down; nothing to unregister.
        }
        // Never leave the game world frozen because the overlay was destroyed mid-pause.
        RestorePauseState();
        if (Instance == this) {
            Instance = null;
        }
    }

    // ---------------------------------------------------------------- input

    public override void _UnhandledInput(InputEvent @event) {
        if (!IsInsideTree() || @event == null || !@event.IsActionPressed("ui_cancel")) {
            return;
        }
        // The debug console owns the keyboard while it is open (its InputLine also uses Esc/Backspace);
        // the pause menu must never steal the key from it. A vehicle-selection modal also owns Esc.
        if (ConsoleOwnsInput() || ConsoleModalLock.Held) {
            return;
        }
        if (!IsOpen) {
            if (!CanOpenFromCurrentScene()) {
                return;
            }
            ShowInternal();
        } else if (_optionsOpen) {
            CloseOptions();
        } else {
            Resume();
        }
        GetViewport()?.SetInputAsHandled();
    }

    /// <summary>
    /// True while the debug console is open or holds the process-wide input lock; the pause menu then
    /// lets <c>Esc</c> pass through to the console instead of consuming it.
    /// </summary>
    public static bool ConsoleOwnsInput() {
        try {
            DebugConsole? console = DebugConsole.Instance;
            if (console != null && GodotObject.IsInstanceValid(console) && (console.IsOpen || console.InputLocked)) {
                return true;
            }
        } catch (Exception) {
            // Autoload mid-teardown: treat as "no console".
        }
        return ConsoleInputLock.Active;
    }

    /// <summary>
    /// The overlay lives on <c>SceneTree.Root</c>, so it would also see <c>Esc</c> in the front-end scene.
    /// Only gameplay scenes open the pause menu; the menu scene and the UI smoke/preview scenes do not.
    /// </summary>
    static bool CanOpenFromCurrentScene() {
        SceneTree? tree = Engine.GetMainLoop() as SceneTree;
        string path = tree?.CurrentScene?.SceneFilePath ?? string.Empty;
        if (path.Length == 0) {
            return true;
        }
        return !string.Equals(path, MainMenuScenePath, StringComparison.OrdinalIgnoreCase);
    }

    // ---------------------------------------------------------------- show / hide / quit

    void ShowInternal() {
        if (IsOpen) {
            return;
        }
        RefreshMetrics();
        SceneTree? tree = GetTree();
        _wasPausedBefore = tree?.Paused ?? false;
        if (tree != null) {
            tree.Paused = true;
        }
        _optionsOpen = false;
        ApplyPanelState();
        if (_root != null) {
            _root.Visible = true;
        }
        FocusPauseButton();
    }

    void HideInternal() {
        // Already closed: never touch the pause flag — the state was restored when the overlay closed.
        if (!IsOpen) {
            _optionsOpen = false;
            return;
        }
        _optionsOpen = false;
        ApplyPanelState();
        if (_root != null) {
            _root.Visible = false;
        }
        RestorePauseState();
    }

    void RestorePauseState() {
        SceneTree? tree = GetTree();
        if (tree != null) {
            tree.Paused = _wasPausedBefore;
        }
    }

    /// <summary>Closes the overlay and raises <see cref="Resumed"/> (once per open/resume cycle).</summary>
    public void Resume() {
        if (!IsOpen) {
            return;
        }
        HideInternal();
        try {
            Resumed?.Invoke();
        } catch (Exception e) {
            GD.PushWarning($"[pause] Resumed subscriber threw: {e.Message}");
        }
    }

    /// <summary>Restores the pause state, closes the overlay and switches to the main menu.</summary>
    public void QuitToMainMenu() {
        HideInternal();
        string path = MainMenuScenePath;
        try {
            if (SceneChangeOverride != null) {
                SceneChangeOverride(path);
                return;
            }
            SceneTree? tree = GetTree();
            if (tree == null) {
                return;
            }
            Error error = tree.ChangeSceneToFile(path);
            if (error != Error.Ok) {
                GD.PushWarning($"[pause] could not change scene to {path}: {error}");
            }
        } catch (Exception e) {
            GD.PushWarning($"[pause] quit to main menu failed: {e.Message}");
        }
    }

    // ---------------------------------------------------------------- options panel

    /// <summary>Shows the embedded options pages; the tree stays paused.</summary>
    public void OpenOptions() {
        if (!IsOpen) {
            return;
        }
        _optionsOpen = true;
        ApplyPanelState();
        ClearStatus();
        FocusOptionsTab();
    }

    /// <summary>Closes the embedded options pages and returns to the pause buttons.</summary>
    public void CloseOptions() {
        if (!_optionsOpen) {
            return;
        }
        _optionsOpen = false;
        ApplyPanelState();
        FocusPauseButton();
    }

    /// <summary>Selects one embedded options page (rebuilds its rows).</summary>
    public void SelectTab(PauseOptionsTab tab) {
        _activeTab = tab;
        RefreshTabBar();
        RebuildOptionsContent();
    }

    void ApplyPanelState() {
        if (_pausePanel != null) {
            _pausePanel.Visible = !_optionsOpen;
        }
        if (_optionsPanel != null) {
            _optionsPanel.Visible = _optionsOpen;
        }
    }

    void FocusPauseButton() {
        try {
            if (_resumeButton != null && GodotObject.IsInstanceValid(_resumeButton)) {
                _resumeButton.GrabFocus();
            }
        } catch (Exception) {
            // Focus is cosmetic; headless has no focus owner.
        }
    }

    void FocusOptionsTab() {
        try {
            Button? first = _tabButtons[0];
            if (first != null && GodotObject.IsInstanceValid(first)) {
                first.GrabFocus();
            }
        } catch (Exception) {
            // See FocusPauseButton.
        }
    }

    // ---------------------------------------------------------------- build

    void Build() {
        RefreshMetrics();

        _root = new Control {
            Name = "PauseOverlayRoot",
            MouseFilter = Control.MouseFilterEnum.Stop,
            Theme = UiThemeFactory.Build(_metrics),
            Visible = false,
        };
        _root.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        AddChild(_root);

        var backdrop = new ColorRect {
            Name = "PauseBackdrop",
            Color = UiPalette.Scrim,
            MouseFilter = Control.MouseFilterEnum.Stop,
        };
        backdrop.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        _root.AddChild(backdrop);

        var center = new CenterContainer {
            Name = "PauseCenter",
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        center.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        _root.AddChild(center);

        BuildPausePanel(center);
        BuildOptionsPanel(center);
        RefreshStaticTexts();
        RefreshTabBar();
        RebuildOptionsContent();
        ApplyPanelState();
    }

    void BuildPausePanel(Container parent) {
        _pausePanel = UiChrome.MakePanel(UiRoot.Instance?.Textures, _metrics, UiChromeFlavor.Dialog, accentTop: true);
        _pausePanel.Name = "PausePanel";
        _pausePanel.CustomMinimumSize = _metrics.PxSize(460f, 380f);
        parent.AddChild(_pausePanel);

        VBoxContainer body = UiChrome.MakePanelBody(_metrics, 30, 18);
        body.Name = "PauseBody";
        _pausePanel.AddChild(body);

        PanelContainer banner = UiChrome.MakeBanner(_metrics, Tr("ui_pause_title", "PAUSED"),
            HorizontalAlignment.Left, primary: true);
        banner.Name = "PauseTitleBanner";
        _titleLabel = banner.GetChildCount() > 0 ? banner.GetChild(0) as Label : null;
        body.AddChild(banner);

        var buttons = new VBoxContainer {
            Name = "PauseButtons",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill,
            Alignment = BoxContainer.AlignmentMode.Center,
        };
        buttons.AddThemeConstantOverride("separation", _metrics.Px(12));
        body.AddChild(buttons);

        _resumeButton = MakeActionButton("ResumeButton", "ui_pause_resume", "RESUME", Resume, primary: true);
        buttons.AddChild(_resumeButton);

        _optionsButton = MakeActionButton("OptionsButton", "ui_pause_options", "OPTIONS", OpenOptions);
        buttons.AddChild(_optionsButton);

        _quitButton = MakeActionButton("QuitButton", "ui_pause_quit", "QUIT TO MAIN MENU", QuitToMainMenu);
        buttons.AddChild(_quitButton);

        body.AddChild(new HSeparator { Name = "PauseRule" });

        _hintLabel = UiChrome.MakeCaption(_metrics, Tr("ui_pause_hint", "Press Esc to resume"));
        _hintLabel.Name = "PauseHint";
        _hintLabel.HorizontalAlignment = HorizontalAlignment.Center;
        body.AddChild(_hintLabel);
    }

    void BuildOptionsPanel(Container parent) {
        _optionsPanel = UiChrome.MakePanel(UiRoot.Instance?.Textures, _metrics, UiChromeFlavor.Dialog, accentTop: true);
        _optionsPanel.Name = "PauseOptionsPanel";
        _optionsPanel.CustomMinimumSize = _metrics.PxSize(960f, 680f);
        _optionsPanel.Visible = false;
        parent.AddChild(_optionsPanel);

        VBoxContainer body = UiChrome.MakePanelBody(_metrics, 28, 14);
        body.Name = "PauseOptionsBody";
        _optionsPanel.AddChild(body);

        PanelContainer banner = UiChrome.MakeBanner(_metrics, Tr("ui_pause_options_title", "OPTIONS"),
            HorizontalAlignment.Left, primary: true);
        banner.Name = "PauseOptionsTitleBanner";
        _optionsTitleLabel = banner.GetChildCount() > 0 ? banner.GetChild(0) as Label : null;
        body.AddChild(banner);

        var tabBar = new HBoxContainer {
            Name = "PauseTabBar",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
        };
        tabBar.AddThemeConstantOverride("separation", _metrics.Px(6));
        body.AddChild(tabBar);

        var group = new ButtonGroup();
        string[] tabTexts = {
            Tr("ui_display", "DISPLAY"), Tr("ui_audio", "AUDIO"),
            Tr("ui_language", "LANGUAGE"), Tr("ui_controls", "CONTROLS"),
        };
        for (int i = 0; i < _tabButtons.Length; i++) {
            var tab = i;
            Button button = UiChrome.MakeTabButton(_metrics, tabTexts[i], group);
            button.Name = $"PauseTab{(PauseOptionsTab)tab}";
            button.ButtonPressed = tab == (int)_activeTab;
            button.Pressed += () => SelectTab((PauseOptionsTab)tab);
            _tabButtons[i] = button;
            tabBar.AddChild(button);
        }

        var scroll = new ScrollContainer {
            Name = "PauseOptionsScroll",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill,
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            VerticalScrollMode = ScrollContainer.ScrollMode.Auto,
        };
        body.AddChild(scroll);

        _optionsContent = new VBoxContainer {
            Name = "PauseOptionsContent",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
        };
        _optionsContent.AddThemeConstantOverride("separation", _metrics.Px(8));
        scroll.AddChild(_optionsContent);

        var footer = new HBoxContainer {
            Name = "PauseOptionsFooter",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
        };
        footer.AddThemeConstantOverride("separation", _metrics.Px(16));
        body.AddChild(footer);

        _optionsBackButton = UiChrome.MakeGhostButton(_metrics, Tr("ui_back", "BACK"));
        _optionsBackButton.Name = "OptionsBackButton";
        _optionsBackButton.CustomMinimumSize = new Vector2(_metrics.PxFloat(160f), _metrics.PxFloat(46f));
        _optionsBackButton.Pressed += CloseOptions;
        footer.AddChild(_optionsBackButton);

        _statusLabel = new Label {
            Name = "PauseOptionsStatus",
            ThemeTypeVariation = "SmallLabel",
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            Text = string.Empty,
        };
        _statusLabel.AddThemeColorOverride("font_color", UiPalette.Accent);
        footer.AddChild(_statusLabel);
    }

    Button MakeActionButton(string name, string key, string fallback, Action onPressed, bool primary = false) {
        Button button = UiChrome.MakeButton(UiRoot.Instance?.Textures, _metrics, Tr(key, fallback), primary);
        button.Name = name;
        button.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        button.CustomMinimumSize = new Vector2(0f, _metrics.Px(52f));
        button.Pressed += onPressed;
        return button;
    }

    // ---------------------------------------------------------------- options content

    void RebuildOptionsContent() {
        if (_optionsContent == null) {
            return;
        }
        foreach (Node child in _optionsContent.GetChildren()) {
            _optionsContent.RemoveChild(child);
            child.QueueFree();
        }
        switch (_activeTab) {
            case PauseOptionsTab.Audio:
                BuildAudioTab(_optionsContent);
                break;
            case PauseOptionsTab.Language:
                BuildLanguageTab(_optionsContent);
                break;
            case PauseOptionsTab.Controls:
                BuildControlsTab(_optionsContent);
                break;
            default:
                BuildDisplayTab(_optionsContent);
                break;
        }
        if (IsInsideTree()) {
            // OptionButton has no entry in UiThemeFactory's theme; copy the Button skin from the tree.
            OptionsRow.SkinDropdowns(_optionsContent);
        }
    }

    void BuildDisplayTab(Container parent) {
        parent.AddChild(OptionsRow.Hint(_metrics, "ui_pause_display_hint",
            "Display options are read-only here; change them from the options screen in the main menu."));

        Vector2I mode = OptionsScreen.ParseMode(UiSettings.GetString(CvarMode, "800x600x32x0"));
        string resolution = mode == Vector2I.Zero
            ? UiSettings.GetString(CvarMode, "-")
            : string.Create(CultureInfo.InvariantCulture, $"{mode.X}x{mode.Y}");

        parent.AddChild(OptionsRow.Value(_metrics, "ui_resolution", "RESOLUTION", resolution));
        parent.AddChild(OptionsRow.Value(_metrics, "ui_fullscreen", "FULLSCREEN", OnOff(CvarFullscreen)));
        parent.AddChild(OptionsRow.Value(_metrics, "ui_vsync", "V-SYNC", OnOff(CvarVsync)));
        parent.AddChild(OptionsRow.Value(_metrics, "ui_aa_mode", "ANTIALIASING MODE",
            MsaaLabel(UiSettings.GetInt(CvarMsaa, 4))));
        parent.AddChild(OptionsRow.Value(_metrics, "ui_anisotrop", "ANISOTROPIC FILTERING",
            AnisotropyLabel(UiSettings.GetFloat(CvarAnisotropy, 0.25f))));
        parent.AddChild(OptionsRow.Value(_metrics, "ui_texture_quality", "TEXTURE QUALITY",
            TextureDetailLabel(UiSettings.GetInt(CvarTextureDetail, 0))));
        parent.AddChild(OptionsRow.Value(_metrics, "ui_gamma", "GAMMA",
            UiSettings.GetFloat(CvarGamma, 1f).ToString("0.00", CultureInfo.InvariantCulture)));
    }

    void BuildAudioTab(Container parent) {
        parent.AddChild(OptionsRow.Hint(_metrics, "ui_pause_audio_hint",
            "Audio changes are applied immediately and saved when you release the slider."));

        parent.AddChild(OptionsRow.Toggle(_metrics, "ui_music", "MUSIC",
            UiSettings.GetBool(CvarMusicEnabled, true), value => {
                UiSettings.SetBool(CvarMusicEnabled, value);
                ApplyAudioAndSave();
            }));

        parent.AddChild(OptionsRow.Slider(_metrics, "ui_music_volume", "MUSIC VOLUME",
            0d, 1d, 0.05d, UiSettings.GetFloat(CvarMusicVolume, 0.8f), value => {
                UiSettings.SetFloat(CvarMusicVolume, (float)value);
                UiSettings.ApplyAudioFromCvars();
            }, Percent,
            _ => ApplyAudioAndSave()));

        parent.AddChild(OptionsRow.Toggle(_metrics, "ui_sound", "SOUND EFFECTS",
            UiSettings.GetBool(CvarSfxEnabled, true), value => {
                UiSettings.SetBool(CvarSfxEnabled, value);
                ApplyAudioAndSave();
            }));

        parent.AddChild(OptionsRow.Slider(_metrics, "ui_sound_volume", "SOUND VOLUME",
            0d, 1d, 0.05d, UiSettings.GetFloat(CvarSfxVolume, 1f), value => {
                UiSettings.SetFloat(CvarSfxVolume, (float)value);
                UiSettings.ApplyAudioFromCvars();
            }, Percent,
            _ => ApplyAudioAndSave()));
    }

    void BuildLanguageTab(Container parent) {
        parent.AddChild(OptionsRow.Hint(_metrics, "ui_pause_language_hint",
            "Changing the language updates the interface immediately."));

        var grid = new GridContainer {
            Name = "PauseLanguageGrid",
            Columns = 3,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
        };
        grid.AddThemeConstantOverride("h_separation", _metrics.Px(10));
        grid.AddThemeConstantOverride("v_separation", _metrics.Px(10));
        parent.AddChild(grid);

        string current = UiLocales.Normalize(UiL10n.Locale);
        var group = new ButtonGroup();
        foreach (string locale in UiLocales.All) {
            string code = locale;
            bool selected = string.Equals(code, current, StringComparison.OrdinalIgnoreCase);
            var button = new Button {
                Name = $"PauseLocale_{code}",
                Text = LocaleLabel(code, selected),
                ToggleMode = true,
                ButtonGroup = group,
                ButtonPressed = selected,
                Alignment = HorizontalAlignment.Left,
                SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
                CustomMinimumSize = new Vector2(0f, _metrics.Px(50f)),
                FocusMode = Control.FocusModeEnum.All,
                MouseDefaultCursorShape = Control.CursorShape.PointingHand,
            };
            button.Pressed += () => OnLanguageSelected(code);
            grid.AddChild(button);
        }

        parent.AddChild(new Label {
            Text = Tr("ui_language_name", "The original game shipped these 12 interface languages."),
            ThemeTypeVariation = "SmallLabel",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
        });
    }

    void BuildControlsTab(Container parent) {
        parent.AddChild(OptionsRow.Hint(_metrics, "ui_pause_controls_hint",
            "Key bindings are read-only here. Rebinding arrives with the controls editor."));

        TouchOptionsSection.Add(parent, _metrics);

        foreach ((string action, string key, string fallback) in ControlActions) {
            parent.AddChild(OptionsRow.Value(_metrics, key, fallback, OptionsScreen.FormatBindings(action), keycap: true));
        }
    }

    // ---------------------------------------------------------------- language

    void OnLanguageSelected(string locale) {
        string current = UiLocales.Normalize(UiL10n.Locale);
        string target = UiLocales.Normalize(locale);
        if (string.Equals(current, target, StringComparison.OrdinalIgnoreCase)) {
            return;
        }
        // L10n.SetLocale writes g_lang and persists config.cfg itself; a successful switch also raises
        // LocaleChanged, which rebuilds this tab through OnLocaleChanged.
        if (UiL10n.SetLocale(locale)) {
            SetStatus("ui_pause_language_applied", "Language applied.");
        } else {
            SetStatus("ui_pause_language_unavailable", "The language catalog is not available in this build.");
            RefreshTabBar();
            RebuildOptionsContent();
        }
    }

    static string LocaleLabel(string code, bool selected) {
        string name = UiLocales.DisplayName(code);
        return selected ? $"\u25CF {name}" : name;
    }

    // ---------------------------------------------------------------- audio

    void ApplyAudioAndSave() {
        UiSettings.ApplyAudioFromCvars();
        if (!UiSettings.Save()) {
            SetStatus("ui_pause_not_saved", "Applied, but the config file could not be written.");
        } else {
            ClearStatus();
        }
    }

    // ---------------------------------------------------------------- localized text

    void RefreshStaticTexts() {
        if (_titleLabel != null) {
            _titleLabel.Text = Tr("ui_pause_title", "PAUSED");
        }
        if (_optionsTitleLabel != null) {
            _optionsTitleLabel.Text = Tr("ui_pause_options_title", "OPTIONS");
        }
        if (_resumeButton != null) {
            _resumeButton.Text = Tr("ui_pause_resume", "RESUME");
        }
        if (_optionsButton != null) {
            _optionsButton.Text = Tr("ui_pause_options", "OPTIONS");
        }
        if (_quitButton != null) {
            _quitButton.Text = Tr("ui_pause_quit", "QUIT TO MAIN MENU");
        }
        if (_hintLabel != null) {
            _hintLabel.Text = Tr("ui_pause_hint", "Press Esc to resume");
        }
        if (_optionsBackButton != null) {
            _optionsBackButton.Text = Tr("ui_back", "BACK");
        }
    }

    void RefreshTabBar() {
        string[] texts = {
            Tr("ui_display", "DISPLAY"), Tr("ui_audio", "AUDIO"),
            Tr("ui_language", "LANGUAGE"), Tr("ui_controls", "CONTROLS"),
        };
        for (int i = 0; i < _tabButtons.Length; i++) {
            Button? button = _tabButtons[i];
            if (button == null) {
                continue;
            }
            button.Text = texts[i];
            button.ButtonPressed = i == (int)_activeTab;
        }
    }

    void SetStatus(string key, string fallback) {
        if (_statusLabel != null && GodotObject.IsInstanceValid(_statusLabel)) {
            _statusLabel.Text = Tr(key, fallback);
        }
    }

    void ClearStatus() {
        if (_statusLabel != null && GodotObject.IsInstanceValid(_statusLabel)) {
            _statusLabel.Text = string.Empty;
        }
    }

    // ---------------------------------------------------------------- label helpers

    static string OnOff(string cvar) =>
        UiSettings.GetBool(cvar, false) ? Tr("ui_on", "ON") : Tr("ui_off", "OFF");

    static string MsaaLabel(int value) {
        int best = 0;
        for (int i = 1; i < MsaaValues.Length; i++) {
            if (Math.Abs(MsaaValues[i] - value) < Math.Abs(MsaaValues[best] - value)) {
                best = i;
            }
        }
        return best == 0 ? Tr("ui_off", "OFF") : $"{MsaaValues[best]}x";
    }

    static string AnisotropyLabel(float value) {
        int best = 0;
        for (int i = 1; i < AnisotropyValues.Length; i++) {
            if (Math.Abs(AnisotropyValues[i] - value) < Math.Abs(AnisotropyValues[best] - value)) {
                best = i;
            }
        }
        return best == 0 ? Tr("ui_off", "OFF") : $"{Math.Round(AnisotropyValues[best] * 8f)}x";
    }

    static string TextureDetailLabel(int value) => Math.Clamp(value, 0, 2) switch {
        0 => Tr("ui_low", "LOW"),
        1 => Tr("ui_medium", "MEDIUM"),
        _ => Tr("ui_high", "HIGH"),
    };

    static string Percent(double value) => $"{value * 100d:0}%";

    static string Tr(string key, string fallback) => UiL10n.Tr(key, fallback);

    // ---------------------------------------------------------------- viewport / locale / metrics

    void OnLocaleChanged() {
        RefreshStaticTexts();
        RefreshTabBar();
        if (_optionsOpen) {
            RebuildOptionsContent();
        }
    }

    void OnMetricsChanged() {
        bool wasOpen = IsOpen;
        bool wasOptions = _optionsOpen;
        Rebuild();
        _optionsOpen = wasOptions;
        if (_optionsPanel != null) {
            ApplyPanelState();
        }
        if (wasOpen && _root != null) {
            _root.Visible = true;
            if (wasOptions) {
                FocusOptionsTab();
            } else {
                FocusPauseButton();
            }
        }
    }

    void Rebuild() {
        if (_root != null && GodotObject.IsInstanceValid(_root)) {
            _root.Visible = false;
            _root.QueueFree();
        }
        _root = null;
        _pausePanel = null;
        _optionsPanel = null;
        _optionsContent = null;
        _titleLabel = null;
        _optionsTitleLabel = null;
        _hintLabel = null;
        _statusLabel = null;
        _resumeButton = null;
        _optionsButton = null;
        _quitButton = null;
        _optionsBackButton = null;
        for (int i = 0; i < _tabButtons.Length; i++) {
            _tabButtons[i] = null;
        }
        Build();
    }

    void OnViewportSizeChanged() {
        RefreshMetrics();
    }

    void RefreshMetrics() {
        // The overlay is a CanvasLayer, not a Control: read the visible rect from the viewport.
        try {
            Viewport? viewport = GetViewport();
            if (viewport != null && GodotObject.IsInstanceValid(viewport)) {
                _metrics.Update(viewport.GetVisibleRect().Size);
            }
        } catch (ObjectDisposedException) {
            // The viewport is gone (shutdown); keep the design baseline.
        }
    }
}
