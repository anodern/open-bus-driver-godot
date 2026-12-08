using System;
using BusDriver.Audio;
using BusDriver.Menu;
using BusDriver.UI.Classic;
using Godot;

namespace BusDriver.UI;

/// <summary>
/// Root of the port's menu/HUD UI (docs/ui-development-plan.md §5 M0). One full-rect
/// <see cref="Control"/> that owns the responsive metrics, the local <see cref="Theme"/>, the
/// <see cref="UiRouter"/> screen stack and the <see cref="UiTextureCache"/>.
///
/// <para><b>Scoping.</b> The theme is assigned to this node only, so it is inherited by the UI tree
/// while the debug console, editor and vehicle dashboard keep their own look. Nothing here writes
/// <c>gui/theme/custom</c> or any other ProjectSettings entry.</para>
///
/// <para>The node is scene-agnostic: it can be dropped into the menu scene, a dev scene or
/// instantiated from the smoke test. The main scene is switched by the Lead once the menu work
/// starts, so this class never touches <c>project.godot</c>.</para>
/// </summary>
public partial class UiRoot : Control {
    /// <summary>Most recently created root (null once freed); handy for debug commands/tests.</summary>
    public static UiRoot? Instance { get; private set; }

    /// <summary>
    /// True once the startup sequence played (or was skipped) in this process. The result screen
    /// returns to the menu by reloading <c>UiRoot.tscn</c>; the intro must not replay there.
    /// </summary>
    public static bool StartupIntroCompleted { get; private set; }

    readonly UiMetrics _metrics = new();

    ColorRect? _backdrop;
    MenuBackgroundView? _menuBackground;
    bool _menuBackgroundStarted;
    Control? _screenLayer;
    Control? _introLayer;
    ClassicIntroSequenceView? _introSequence;
    UiRouter? _router;
    Theme? _activeTheme;
    bool _readyDone;
    bool _consoleCommandRequested;
    bool _introChecked;
    bool _l10nListenerAdded;
    bool _l10nListenerAttempted;

    /// <summary>Responsive metrics (design 1920×1080, scale clamp 0.75 … 2.0).</summary>
    public UiMetrics Metrics => _metrics;

    /// <summary>Screen stack; <c>null</c> until <c>_Ready</c> finished.</summary>
    public UiRouter? Router => _router;

    /// <summary>DDS/skin cache shared by screens.</summary>
    public UiTextureCache Textures { get; } = new();

    /// <summary>The theme currently assigned to this node (rebuilt when the viewport scale changes).</summary>
    public Theme? ActiveTheme => _activeTheme;

    /// <summary>Container the router mounts screens into.</summary>
    public Control? ScreenLayer => _screenLayer;

    /// <summary>Live 3D menu background, when this UiRoot runs as the real main scene.</summary>
    public MenuBackgroundView? MenuBackground => _menuBackground;

    /// <summary>
    /// The original startup sequence (<c>/ui/intro.sii</c>) while it plays, or <c>null</c> once it
    /// finished / when it is disabled. It sits above the router screens and is fully data-driven.
    /// </summary>
    public ClassicIntroSequenceView? IntroSequence => _introSequence;

    /// <summary>True while the intro overlay owns input and hides the menu underneath it.</summary>
    public bool IsIntroActive => _introSequence != null && GodotObject.IsInstanceValid(_introSequence) &&
                                 _introSequence.Visible && _introLayer?.Visible == true;

    /// <summary>Skips the startup sequence (debug console/screenshot hooks/tests).</summary>
    public void SkipIntro() => _introSequence?.Skip();

    /// <summary>Raised whenever the theme was rebuilt (font scale or fallback change).</summary>
    public event Action<Theme>? ThemeRebuilt;

    /// <summary>True when <c>_Ready</c> finished wiring the layers/router.</summary>
    public bool IsReady => _readyDone;

    /// <summary>
    /// Optional startup-screen override (tests/dev scenes). Defaults to the registry initial screen,
    /// which is the main menu from M1 on (<see cref="UiScreenRegistry.CreateInitialScreen"/>).
    /// </summary>
    public Func<UiScreen>? InitialScreenFactory { get; set; }

    /// <summary>
    /// Test/capture seam: treat the current scene as the real <c>UiRoot.tscn</c> main scene for the
    /// intro/music decisions. <c>null</c> (default) checks the current scene path.
    /// </summary>
    internal static bool? MainUiSceneOverride { get; set; }

    public override void _Ready() {
        Instance = this;
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        // The UI text is translated explicitly through UiL10n; node auto-translation is off
        // (§6: every string is looked up by key so the catalogs stay the single source of truth).
        AutoTranslateMode = AutoTranslateModeEnum.Disabled;
        MouseFilter = MouseFilterEnum.Stop;
        ProcessMode = ProcessModeEnum.Always;

        BuildLayers();

        // Viewport size is often (0, 0) during _Ready; Metrics.Update clamps to the design baseline
        // and the deferred refresh picks up the real size as soon as the window is sized.
        _metrics.Update(GetViewportRect().Size);
        RebuildTheme();

        _router = new UiRouter { Name = "UiRouter", ProcessMode = ProcessModeEnum.Always };
        AddChild(_router);
        _router.Initialize(_screenLayer!, _metrics, Textures);

        // Register every screen factory first so the console (`ui <screen>`) and menu navigation can
        // resolve screens by name, then mount the milestone's initial screen (M1: main menu).
        UiScreenRegistry.RegisterInto(_router);

        _metrics.Changed += OnMetricsChanged;
        GetViewport().SizeChanged += OnViewportSizeChanged;

        UiScreen initial = InitialScreenFactory?.Invoke() ??
                           (UiStyle.IsClassic
                               ? new ClassicUiScreen()
                               : UiScreenRegistry.CreateInitialScreen());
        GD.Print($"[ui] initial screen: {initial.GetType().Name} " +
                 $"(style={(UiStyle.IsClassic ? UiStyle.Classic : UiStyle.Modern)})");
        _router.Show(initial);
        _readyDone = true;

        // Start the original intro in the same frame the menu is built, so the menu is never
        // visible for a frame before the intro's black first state covers it.
        TryStartIntro();

        CallDeferred(nameof(DeferredStartup));
    }

    void DeferredStartup() {
        if (!IsInsideTree()) {
            return;
        }
        _metrics.Update(GetViewportRect().Size);
        RebuildTheme();
        TryRegisterConsoleCommand();
        TryAddLocaleListener();
        TryInitAudio();
    }

    /// <summary>
    /// Plays the original startup sequence (<c>/ui/intro.sii</c>) over the menu, matching the source
    /// game: the menu is built underneath while the intro covers it with its black/white fade and
    /// the title slides, then fades the menu in. Disabled for headless runs, dev preview scenes,
    /// explicit initial-screen overrides and <c>g_intro 0</c>; <c>BUSDRIVER_UI_INTRO=1</c> forces it
    /// on (useful for screenshots).
    /// </summary>
    void TryStartIntro() {
        if (_introChecked) {
            return;
        }

        _introChecked = true;
        if (!ShouldPlayStartupIntro()) {
            // A normal menu start without the intro (disabled by cvar/env, or returning from a
            // route) still plays the original menu cue.
            if (IsRealMainUiScene()) {
                UiMusic.PlayMenu();
            }

            return;
        }

        ClassicIntroSequenceView? intro = ClassicIntroSequenceView.TryCreate();
        if (intro == null) {
            StartupIntroCompleted = true;
            if (IsRealMainUiScene()) {
                UiMusic.PlayMenu();
            }

            GD.Print("[ui] startup intro skipped: /ui/intro.sii is unavailable");
            return;
        }

        _introSequence = intro;
        intro.Finished += OnIntroFinished;
        intro.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        _introLayer!.AddChild(intro);
        _introLayer!.Visible = true;
        intro.Start();
        // The intro cue itself starts with the SCS splash (see ClassicIntroSequenceView), matching
        // the original state machine; the rating/brand cards are silent there.
        GD.Print("[ui] classic startup intro started (Escape skips)");
    }

    bool ShouldPlayStartupIntro() {
        if (StartupIntroCompleted) {
            return false;
        }

        string env = (System.Environment.GetEnvironmentVariable("BUSDRIVER_UI_INTRO") ?? string.Empty).Trim();
        if (env == "1") {
            return true;
        }

        if (env == "0" || InitialScreenFactory != null) {
            return false;
        }

        if (DisplayServer.GetName().Equals("headless", StringComparison.OrdinalIgnoreCase)) {
            return false;
        }

        if (!UiSettings.GetBool("g_intro", true)) {
            return false;
        }

        // Dev preview/self-test scenes start on a deterministic frame; only the real UI main scene
        // (and a forced BUSDRIVER_UI_INTRO=1) plays the sequence.
        return IsRealMainUiScene();
    }

    bool IsRealMainUiScene() {
        if (MainUiSceneOverride.HasValue) {
            return MainUiSceneOverride.Value;
        }

        string scenePath = GetTree()?.CurrentScene?.SceneFilePath ?? string.Empty;
        return scenePath.EndsWith("scenes/ui/UiRoot.tscn", StringComparison.OrdinalIgnoreCase);
    }

    void OnIntroFinished() {
        StartupIntroCompleted = true;
        if (_introSequence != null) {
            _introSequence.Finished -= OnIntroFinished;
            _introSequence.QueueFree();
            _introSequence = null;
        }

        if (_introLayer != null) {
            _introLayer.Visible = false;
        }

        // First boot: the intro cue carries the front end (menu + mission select) until a mission
        // launch; the menu cue is reserved for returning from a route (a reloaded UiRoot sees
        // StartupIntroCompleted and starts it in TryStartIntro).
        UiMusic.ContinueFirstBootMusic();
        GD.Print("[ui] classic startup intro finished");
    }

    /// <summary>
    /// Applies the persisted audio cvars once the debug console (and its <c>config.cfg</c>) is up, so
    /// the <c>s_music_volume</c>/<c>s_sfx_volume</c> defaults do not overwrite the player's saved
    /// levels. Also hosts the (silent until M5) music player under this node. Failures are warnings.
    /// </summary>
    void TryInitAudio() {
        try {
            AudioBusService.ApplyFromCvars();
            MusicPlayer.EnsureFor(this);
        } catch (Exception e) {
            GD.PushWarning($"[ui] audio bus init failed: {e.Message}");
        }
    }

    public override void _ExitTree() {
        _metrics.Changed -= OnMetricsChanged;
        try {
            Viewport? viewport = GetViewport();
            if (viewport != null && IsInstanceValid(viewport)) {
                viewport.SizeChanged -= OnViewportSizeChanged;
            }
        } catch (ObjectDisposedException) {
            // The viewport is already gone; nothing to unregister.
        }
        if (_l10nListenerAdded) {
            UiL10n.RemoveListener(OnLocaleChanged);
            _l10nListenerAdded = false;
        }
        if (Instance == this) {
            Instance = null;
        }
    }

    public override void _Process(double delta) {
        // One-shot deferred work that can only succeed once the autoloads/fonts exist.
        if (!_consoleCommandRequested) {
            TryRegisterConsoleCommand();
        }
        if (!_l10nListenerAdded && !_l10nListenerAttempted) {
            TryAddLocaleListener();
        }
        TryStartMenuBackground();
    }

    /// <summary>
    /// Starts the 3D background loop once the map/catalog finished loading and the startup intro
    /// released the screen (the original also loads ui.mbd behind the intro).
    /// </summary>
    void TryStartMenuBackground() {
        if (_menuBackgroundStarted || _menuBackground == null || IsIntroActive) {
            return;
        }
        if (!_menuBackground.ReadyTask.IsCompleted) {
            return;
        }
        _menuBackgroundStarted = true;
        _menuBackground.StartDirector(ResolveMenuBackgroundSeed());
    }

    static uint ResolveMenuBackgroundSeed() {
        string env = (OS.GetEnvironment("BUSDRIVER_MENU_BG_SEED") ?? string.Empty).Trim();
        if (uint.TryParse(env, out uint seed)) {
            return seed;
        }
        return (uint)(Godot.Time.GetTicksUsec() & 0xFFFFFFFFUL);
    }

    /// <summary>
    /// The 3D background is on for the real main scene; dev previews/smoke keep it off so their
    /// screenshots and layout checks stay deterministic. <c>BUSDRIVER_MENU_BG=1/0</c> overrides.
    /// </summary>
    bool ShouldShowMenuBackground() {
        string env = (OS.GetEnvironment("BUSDRIVER_MENU_BG") ?? string.Empty).Trim();
        if (env == "0") {
            return false;
        }
        if (env == "1") {
            return true;
        }
        return IsRealMainUiScene();
    }

    // ---------------------------------------------------------------- layers

    void BuildLayers() {
        if (ShouldShowMenuBackground()) {
            _menuBackground = new MenuBackgroundView { Name = MenuBackgroundView.NodeName };
            AddChild(_menuBackground);
            _menuBackground.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
            _menuBackground.SetFadeAlpha(1f);
        }

        _backdrop = new ColorRect {
            Name = "Backdrop",
            Color = UiPalette.Backdrop,
            MouseFilter = MouseFilterEnum.Ignore,
            Visible = _menuBackground == null,
        };
        _backdrop.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(_backdrop);

        _screenLayer = new Control {
            Name = "ScreenLayer",
            MouseFilter = MouseFilterEnum.Pass,
        };
        _screenLayer.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(_screenLayer);

        // The original intro window is a separate layer above the menu: the menu scene is already
        // built behind it while the intro fades/slides in, so the first menu frame is never flashed.
        _introLayer = new Control {
            Name = "IntroLayer",
            MouseFilter = MouseFilterEnum.Stop,
            ProcessMode = ProcessModeEnum.Always,
            Visible = false,
        };
        _introLayer.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(_introLayer);
    }

    // ---------------------------------------------------------------- metrics / theme

    void OnViewportSizeChanged() {
        if (IsInstanceValid(GetViewport())) {
            _metrics.Update(GetViewport().GetVisibleRect().Size);
        }
    }

    void OnMetricsChanged() {
        RebuildTheme();
    }

    /// <summary>Rebuilds the local theme from the current metrics and pushes it to live screens.</summary>
    public void RebuildTheme() {
        Theme theme = UiThemeFactory.Build(_metrics);
        _activeTheme = theme;
        Theme = theme;
        _router?.NotifyThemeChanged(theme);
        ThemeRebuilt?.Invoke(theme);
    }

    // ---------------------------------------------------------------- console / locale hooks

    void TryRegisterConsoleCommand() {
        if (_consoleCommandRequested || _router == null) {
            return;
        }
        try {
            _router.TryRegisterConsoleCommands();
            if (DebugConsole.Instance != null) {
                _consoleCommandRequested = true;
            }
        } catch (Exception e) {
            GD.PushWarning($"[ui] UiRoot could not register the console command: {e.Message}");
            _consoleCommandRequested = true;
        }
    }

    void TryAddLocaleListener() {
        _l10nListenerAttempted = true;
        if (!UiL10n.Ready) {
            // Try again on the next frame while the autoload is still initializing.
            _l10nListenerAttempted = false;
            return;
        }
        try {
            UiL10n.AddListener(OnLocaleChanged);
            _l10nListenerAdded = true;
        } catch (Exception e) {
            GD.PushWarning($"[ui] UiRoot could not subscribe to LocaleChanged: {e.Message}");
        }
    }

    void OnLocaleChanged() {
        _router?.NotifyLocaleChanged();
    }
}

