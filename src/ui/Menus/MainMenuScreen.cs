using System;
using System.Collections.Generic;
using BusDriver.UI.Results;
using Godot;

namespace BusDriver.UI.Menus;

/// <summary>
/// Transit Cockpit main menu: atmospheric full-bleed backdrop with a left-aligned floating navigation
/// rail (PLAY / OPTIONS / HIGH SCORES / ABOUT / QUIT), compact bottom-right edition watermark and
/// keycap footer hints. Credits open cleanly in <see cref="CreditsOverlay"/> rather than occupying a
/// giant permanent right-hand box.
/// </summary>
public partial class MainMenuScreen : UiScreen {
    /// <summary>Stable screen id used by the router/console registry.</summary>
    public const string ScreenKey = "main";

    /// <summary>Registers the lazy factory with the shared router.</summary>
    public static void RegisterInto(UiRouter router) {
        ArgumentNullException.ThrowIfNull(router);
        router.Register(ScreenKey, static () => new MainMenuScreen());
    }

    const string KeyGameName = "game_name";
    const string KeyMainMenu = "ui_main_menu";
    const string KeyPlay = "ui_play";
    const string KeyOptions = "ui_options";
    const string KeyHighScores = "ui_highscore_title";
    const string KeyQuit = "ui_quit";
    const string KeyAbout = "ui_about";
    const string KeyCredits = "ui_credits";
    const string KeyCreatedBy = "ui_created_by";
    const string KeySoundMusic = "ui_sound_music";
    const string KeyCoverPhoto = "ui_cover_photo";
    const string KeyBack = "ui_back";
    const string KeyPressF1 = "ui_press_f1";
    const string KeyMissionHint = "ui_hint_mission_select_m2";
    const string KeyOptionsHint = "ui_hint_options_unavailable";

    const string FallbackGameName = "Bus Driver";
    const string FallbackMainMenu = "MAIN MENU";
    const string FallbackPlay = "PLAY";
    const string FallbackOptions = "OPTIONS";
    const string FallbackHighScores = "HIGH SCORES";
    const string FallbackQuit = "QUIT";
    const string FallbackAbout = "ABOUT";
    const string FallbackCredits = "CREDITS";
    const string FallbackCreatedBy = "Created by";
    const string FallbackSoundMusic = "Sound and Music";
    const string FallbackCoverPhoto = "Cover Photo";
    const string FallbackBack = "BACK";
    const string FallbackPressF1 = "PRESS F1 AT ANY TIME TO GET HELP";
    const string FallbackMissionHint = "Mission select is unavailable.";
    const string FallbackOptionsHint = "Options screen is not available yet.";

    const string BackgroundMaterial = "/material/ui/intro/background.mat";

    /// <summary>Scrim alpha: the live 3D background needs to show through the menu page.</summary>
    static float MenuBackdropOpacity() => UiRoot.Instance?.MenuBackground != null ? 0.45f : 1f;

    const int DesignMarginX = 64;
    const int DesignMarginY = 42;
    const int MenuPanelWidth = 420;

    readonly List<(Button Button, string Key, string Fallback)> _actionButtons = new();
    Label? _titleLabel;
    Label? _menuOverline;
    Label? _localeLabel;
    Panel? _menuPanel;
    Panel? _creditsPanel;
    RichTextLabel? _creditsText;
    Label? _statusLabel;
    Label? _footerHint;
    Label? _footerBack;
    Button? _playButton;
    CreditsOverlay? _creditsOverlay;
    string _statusKey = string.Empty;
    string _statusFallback = string.Empty;

    /// <inheritdoc />
    public override string ScreenName => ScreenKey;

    /// <inheritdoc />
    public override void BuildUi() {
        base.BuildUi();
        Name = "MainMenuScreen";

        UiChrome.AddBackdrop(this, Textures, BackgroundMaterial, artworkOpacity: 0.34f,
            opacity: MenuBackdropOpacity());

        var margin = new MarginContainer {
            Name = "PageMargin",
            MouseFilter = MouseFilterEnum.Pass,
        };
        margin.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        int padX = Metrics.Px(DesignMarginX);
        int padY = Metrics.Px(DesignMarginY);
        margin.AddThemeConstantOverride("margin_left", padX);
        margin.AddThemeConstantOverride("margin_right", padX);
        margin.AddThemeConstantOverride("margin_top", padY);
        margin.AddThemeConstantOverride("margin_bottom", padY);
        AddChild(margin);

        var page = new VBoxContainer { Name = "Page" };
        page.AddThemeConstantOverride("separation", Metrics.Px(20));
        margin.AddChild(page);

        page.AddChild(BuildHeader());

        var content = new HBoxContainer {
            Name = "Content",
            SizeFlagsVertical = SizeFlags.ExpandFill,
        };
        content.AddThemeConstantOverride("separation", Metrics.Px(32));
        page.AddChild(content);

        _menuPanel = BuildMenuPanel();
        content.AddChild(_menuPanel);

        content.AddChild(new Control {
            Name = "ContentSpacer",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        });

        _creditsPanel = BuildEditionBadgePanel();
        content.AddChild(_creditsPanel);

        page.AddChild(BuildFooter());

        _creditsOverlay = new CreditsOverlay { Name = "CreditsOverlay" };
        _creditsOverlay.Initialize(Metrics, Textures);
        AddChild(_creditsOverlay);

        RefreshTexts();
    }

    /// <inheritdoc />
    public override void OnShow() {
        if (_creditsOverlay != null && _creditsOverlay.Visible) {
            _creditsOverlay.Close();
        }
        UiChrome.AnimateFadeIn(this, 0.16f);
        _playButton?.GrabFocus();
    }

    /// <inheritdoc />
    public override void OnLocaleChanged() {
        RefreshTexts();
        _creditsOverlay?.RefreshTexts();
    }

    /// <inheritdoc />
    public override void OnThemeChanged(Theme theme) {
        RefreshTexts();
    }

    /// <inheritdoc />
    public override void _UnhandledKeyInput(InputEvent @event) {
        if (@event is not InputEventKey key || !key.Pressed || key.Echo) {
            return;
        }
        if (key.Keycode != Key.Escape) {
            return;
        }
        if (_creditsOverlay != null && _creditsOverlay.Visible) {
            _creditsOverlay.Close();
            GetViewport().SetInputAsHandled();
            return;
        }
        if (Router != null && Router.Back()) {
            GetViewport().SetInputAsHandled();
        }
    }

    // ---------------------------------------------------------------- layout

    Control BuildHeader() {
        var header = new HBoxContainer { Name = "Header" };
        header.AddThemeConstantOverride("separation", Metrics.Px(16));

        var brandRow = new HBoxContainer { Name = "BrandRow" };
        brandRow.AddThemeConstantOverride("separation", Metrics.Px(12));
        header.AddChild(brandRow);

        var accentPip = new ColorRect {
            Name = "BrandPip",
            Color = UiPalette.Accent,
            CustomMinimumSize = new Vector2(Metrics.Px(5), Metrics.Px(34)),
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        brandRow.AddChild(accentPip);

        _titleLabel = MakeLabel(UiL10n.Tr(KeyGameName, FallbackGameName), "MenuTitle", HorizontalAlignment.Left);
        _titleLabel.Name = "GameTitle";
        _titleLabel.AutowrapMode = TextServer.AutowrapMode.Off;
        _titleLabel.AddThemeFontOverride("font", UiThemeFactory.BoldFont);
        _titleLabel.AddThemeFontSizeOverride("font_size", Metrics.HeadingFontSize);
        _titleLabel.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
        _titleLabel.SizeFlagsVertical = SizeFlags.ShrinkCenter;
        brandRow.AddChild(_titleLabel);

        header.AddChild(new Control { SizeFlagsHorizontal = SizeFlags.ExpandFill, MouseFilter = MouseFilterEnum.Ignore });

        PanelContainer localePill = UiChrome.MakeBadge(Metrics, LocaleDisplay(), UiPalette.Accent, filled: false);
        localePill.Name = "LocalePill";
        _localeLabel = localePill.GetChildCount() > 0 ? localePill.GetChild<Label>(0) : null;
        if (_localeLabel != null) {
            _localeLabel.Name = "LocaleChip";
        }
        header.AddChild(localePill);
        return header;
    }

    Panel BuildMenuPanel() {
        Panel panel = UiChrome.MakePanel(Textures, Metrics, UiChromeFlavor.Menu);
        panel.Name = "MenuPanel";
        panel.CustomMinimumSize = new Vector2(Metrics.Px(MenuPanelWidth), 0);
        panel.SizeFlagsVertical = SizeFlags.ShrinkCenter;

        VBoxContainer body = UiChrome.MakePanelBody(Metrics, 28, 16);
        body.Name = "MenuContent";
        panel.AddChild(body);
        panel.CustomMinimumSize = new Vector2(Metrics.Px(MenuPanelWidth), Metrics.Px(416));

        // Slim top accent bar inside the card header.
        var headerBox = new VBoxContainer { Name = "MenuHeader" };
        headerBox.AddThemeConstantOverride("separation", Metrics.Px(6));
        body.AddChild(headerBox);

        _menuOverline = new Label {
            Name = "MenuOverline",
            Text = UiL10n.Tr(KeyMainMenu, FallbackMainMenu),
            AutowrapMode = TextServer.AutowrapMode.Off,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _menuOverline.AddThemeFontOverride("font", UiThemeFactory.BoldFont);
        _menuOverline.AddThemeFontSizeOverride("font_size", Metrics.SmallFontSize);
        _menuOverline.AddThemeColorOverride("font_color", UiPalette.Accent);
        headerBox.AddChild(_menuOverline);

        headerBox.AddChild(new HSeparator { Name = "MenuRule" });

        var buttons = new VBoxContainer { Name = "Actions" };
        buttons.AddThemeConstantOverride("separation", Metrics.Px(10));
        body.AddChild(buttons);

        // Node name Action0 is asserted by UiMenuPreviewScene.
        _playButton = AddActionButton(buttons, KeyPlay, FallbackPlay, StartMissionSelect, primary: true);
        AddActionButton(buttons, KeyOptions, FallbackOptions, OpenOptions, primary: false);
        AddActionButton(buttons, KeyHighScores, FallbackHighScores, OpenHighScores, primary: false);
        AddActionButton(buttons, KeyAbout, FallbackAbout, OpenCredits, primary: false);
        AddActionButton(buttons, KeyQuit, FallbackQuit, QuitGame, primary: false);

        body.AddChild(new Control { SizeFlagsVertical = SizeFlags.ExpandFill, MouseFilter = MouseFilterEnum.Ignore });

        _statusLabel = UiChrome.MakeCaption(Metrics, string.Empty);
        _statusLabel.Name = "Status";
        _statusLabel.CustomMinimumSize = new Vector2(0, Metrics.Px(26));
        _statusLabel.AutowrapMode = TextServer.AutowrapMode.Word;
        _statusLabel.AddThemeColorOverride("font_color", UiPalette.Warning);
        body.AddChild(_statusLabel);
        return panel;
    }

    /// <summary>
    /// Compact bottom-right edition watermark card. Keeps the <c>CreditsPanel/CreditsContent/CreditsText</c>
    /// node path expected by <c>UiMenuPreviewScene</c> while leaving the scenic backdrop open and clean.
    /// </summary>
    Panel BuildEditionBadgePanel() {
        Panel panel = UiChrome.MakePanel(Textures, Metrics, UiChromeFlavor.Menu, accentTop: false);
        panel.Name = "CreditsPanel";
        panel.CustomMinimumSize = new Vector2(Metrics.Px(310), Metrics.Px(112));
        panel.SizeFlagsVertical = SizeFlags.ShrinkEnd;
        panel.MouseFilter = MouseFilterEnum.Pass;

        VBoxContainer body = UiChrome.MakePanelBody(Metrics, 16, 4);
        body.Name = "CreditsContent";
        panel.AddChild(body);

        _creditsText = new RichTextLabel {
            Name = "CreditsText",
            BbcodeEnabled = false,
            FitContent = true,
            ScrollActive = false,
            SelectionEnabled = false,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _creditsText.AddThemeFontSizeOverride("normal_font_size", Metrics.MicroFontSize);
        _creditsText.AddThemeColorOverride("default_color", UiPalette.TextSecondary);
        body.AddChild(_creditsText);

        Label link = UiChrome.MakeCaption(Metrics, "Godot 4.8 · Transit Cockpit", strong: true);
        link.Name = "Link";
        link.AddThemeFontSizeOverride("font_size", Metrics.MicroFontSize);
        body.AddChild(link);
        return panel;
    }

    Control BuildFooter() {
        var footer = new HBoxContainer { Name = "Footer" };
        footer.AddThemeConstantOverride("separation", Metrics.Px(20));

        HBoxContainer f1Hint = UiChrome.MakeKeycapHint(Metrics, "F1", string.Empty, out _footerHint);
        f1Hint.Name = "HelpHintRow";
        _footerHint.Name = "HelpHint";
        footer.AddChild(f1Hint);

        footer.AddChild(new Control { SizeFlagsHorizontal = SizeFlags.ExpandFill, MouseFilter = MouseFilterEnum.Ignore });

        HBoxContainer escHint = UiChrome.MakeKeycapHint(Metrics, "ESC", string.Empty, out _footerBack);
        escHint.Name = "BackHintRow";
        _footerBack.Name = "BackHint";
        footer.AddChild(escHint);
        return footer;
    }

    Button AddActionButton(Container parent, string key, string fallback, Action onPressed, bool primary) {
        Button button = UiChrome.MakeNavButton(Metrics, UiL10n.Tr(key, fallback), primary);
        button.Name = "Action" + parent.GetChildCount();
        button.Pressed += onPressed;
        parent.AddChild(button);
        _actionButtons.Add((button, key, fallback));
        return button;
    }

    // ---------------------------------------------------------------- behaviour

    void StartMissionSelect() {
        if (Router != null && Router.ShowByName("mission_select")) {
            ClearStatus();
            return;
        }
        SetStatus(KeyMissionHint, FallbackMissionHint);
    }

    void OpenOptions() {
        if (Router != null && Router.ShowByName("options")) {
            ClearStatus();
            return;
        }
        SetStatus(KeyOptionsHint, FallbackOptionsHint);
    }

    void OpenHighScores() {
        ClearStatus();
        HighScoreOverlay.Show();
    }

    void QuitGame() {
        GetTree().Quit();
    }

    void OpenCredits() {
        _creditsOverlay?.Open();
    }

    /// <summary>Dev-preview hook: opens the About/Credits overlay without simulating a click.</summary>
    internal void ShowCreditsForPreview() => OpenCredits();

    void SetStatus(string key, string fallback) {
        _statusKey = key;
        _statusFallback = fallback;
        if (_statusLabel != null) {
            _statusLabel.Text = UiL10n.Tr(key, fallback);
        }
    }

    void ClearStatus() {
        _statusKey = string.Empty;
        _statusFallback = string.Empty;
        if (_statusLabel != null) {
            _statusLabel.Text = string.Empty;
        }
    }

    void RefreshTexts() {
        if (_titleLabel != null) {
            _titleLabel.Text = UiL10n.Tr(KeyGameName, FallbackGameName);
        }
        if (_localeLabel != null) {
            _localeLabel.Text = LocaleDisplay();
        }
        if (_menuOverline != null) {
            _menuOverline.Text = UiL10n.Tr(KeyMainMenu, FallbackMainMenu);
        }
        foreach ((Button button, string key, string fallback) in _actionButtons) {
            if (IsInstanceValid(button)) {
                button.Text = UiL10n.Tr(key, fallback);
            }
        }
        if (_statusLabel != null) {
            _statusLabel.Text = string.IsNullOrEmpty(_statusKey)
                ? string.Empty
                : UiL10n.Tr(_statusKey, _statusFallback);
        }
        if (_creditsText != null) {
            _creditsText.Text = BuildCreditsText(shortForm: true);
        }
        if (_footerHint != null) {
            _footerHint.Text = UiL10n.Tr(KeyPressF1, FallbackPressF1);
        }
        if (_footerBack != null) {
            _footerBack.Text = UiL10n.Tr(KeyBack, FallbackBack);
        }
    }

    static string BuildCreditsText(bool shortForm) {
        var lines = new List<string> { "Bus Driver (2007)" };
        lines.Add(UiL10n.Tr(KeyCreatedBy, FallbackCreatedBy) + ": SCS Software");
        if (!shortForm) {
            lines.Add(string.Empty);
            lines.Add(UiL10n.Tr(KeySoundMusic, FallbackSoundMusic));
            lines.Add(UiL10n.Tr(KeyCoverPhoto, FallbackCoverPhoto));
            lines.Add(string.Empty);
            lines.Add("www.busmu.cn");
            lines.Add(string.Empty);
            lines.Add("Godot 4.8 / C# Simulation Port");
        }
        return string.Join('\n', lines);
    }

    static string LocaleDisplay() {
        string locale = UiL10n.Locale;
        return string.IsNullOrEmpty(locale) ? "EN" : locale.Replace('_', '-').ToUpperInvariant();
    }

    /// <summary>Text used by the About overlay.</summary>
    internal static string CreditsBody() => BuildCreditsText(shortForm: false);
}

