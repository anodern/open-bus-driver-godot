using System;
using System.Globalization;
using BusDriver.Core.Game;
using BusDriver.Game;
using BusDriver.UI.Touch;
using Godot;

namespace BusDriver.UI.Results;

/// <summary>
///Full-screen mission-result panel (M4, docs/ui-development-plan.md §5): the block M3 kept inside
/// <c>GameHudView</c> (MISSION FINISHED / score / rank / name input / save / high-score entry),
/// rebuilt as a standalone <see cref="Control"/> so a gameplay scene can show it without hosting
/// <see cref="UiRoot"/>.
///
/// <para><b>Data.</b> Either bound to a live <see cref="RouteDriveController"/>
/// (<see cref="ShowResult"/>) or fed synthetic values for previews/self-tests
/// (<see cref="ShowPreview"/>). The view never writes saves itself: pressing SAVE only raises
/// <see cref="SaveRequested"/>; <see cref="ResultOverlay"/> forwards it to the controller, which keeps
/// the "only positive scores are saved" / <c>NoName</c> rules in one place.</para>
///
/// <para><b>Look.</b> Own <see cref="UiMetrics"/> + local <see cref="UiThemeFactory"/> theme (never a
/// global theme or <see cref="ProjectSettings"/> entry), brown <see cref="UiChrome"/> panel with the
/// gold frame, white barrel buttons and the original look colours. All visible text goes through
/// <see cref="UiL10n.Tr"/> with English fallbacks.</para>
/// </summary>
public partial class ResultView : Control {
    // Translation keys supplied by the i18n data (English fallbacks keep a missing row harmless).
    public const string KeyFinished = "ui_result_finished";
    public const string KeyMission = "ui_result_mission";
    public const string KeyScore = "ui_result_score";
    public const string KeyRank = "ui_result_rank";
    public const string KeyNotRanked = "ui_result_not_ranked";
    public const string KeyNamePlaceholder = "ui_result_name_placeholder";
    public const string KeySave = "ui_result_save";
    public const string KeySaved = "ui_result_saved";
    public const string KeySaveFailed = "ui_result_save_failed";
    public const string KeyHighScores = "ui_result_high_scores";
    public const string KeyMainMenu = "ui_result_main_menu";
    public const string KeyEscHint = "ui_result_esc_hint";

    public const string FallbackFinished = "MISSION FINISHED";
    public const string FallbackMission = "Mission";
    public const string FallbackScore = "Score";
    public const string FallbackRank = "Rank #{0}";
    public const string FallbackNotRanked = "Not on the high-score board";
    public const string FallbackNamePlaceholder = "player name (default NoName)";
    public const string FallbackSave = "Save score";
    public const string FallbackSaved = "Saved: high-score rank #{0}";
    public const string FallbackSaveFailed = "Score not recorded (save failed)";
    public const string FallbackHighScores = "High scores";
    public const string FallbackMainMenu = "Main menu";
    public const string FallbackEscHint = "ESC: main menu";

    /// <summary>Name field limit inherited from the original high-score prompt.</summary>
    public const int NameMaxLength = 24;

    // Layout in 1920x1080 design pixels (§3.1); scaled through UiMetrics.Px.
    const float PanelWidthDesign = 1040f;
    const float PanelHeightDesign = 780f;
    const float ScrollHeightDesign = 340f;
    const float ButtonWidthDesign = 200f;

    readonly UiMetrics _metrics = new();

    Control? _backdrop;
    CenterContainer? _center;
    Panel? _panel;
    VBoxContainer? _body;
    Label? _titleLabel;
    Label? _missionLabel;
    Label? _linesLabel;
    Label? _breakdownLabel;
    ScrollContainer? _scroll;
    Label? _scoreLabel;
    Label? _rankLabel;
    Label? _scoresHeader;
    Label? _scoresLabel;
    HBoxContainer? _nameRow;
    LineEdit? _nameInput;
    Button? _saveButton;
    Button? _highScoresButton;
    Button? _mainMenuButton;
    Label? _statusLabel;
    Label? _escHint;

    RouteDebriefing? _previewDebriefing;
    string[] _debriefingLines = Array.Empty<string>();
    string[] _breakdownLines = Array.Empty<string>();
    string[] _highScoreRows = Array.Empty<string>();
    string _missionId = string.Empty;
    int _finalScore;
    int _rank;
    bool _awaitingName;
    bool _saved;
    bool _saveFailed;
    bool _previewMode;
    bool _built;
    bool _localeListenerAdded;

    /// <summary>Bound controller (null in preview mode).</summary>
    public RouteDriveController? Controller { get; private set; }

    /// <summary>Responsive metrics owned by the view (also used by the self-test).</summary>
    public UiMetrics Metrics => _metrics;

    /// <summary>True after the node tree has been built.</summary>
    public bool IsBuilt => _built;

    /// <summary>Panel currently centred on screen (exposed for layout self-checks).</summary>
    public Panel? ResultPanel => _panel;

    /// <summary>Name field (exposed for the self-test).</summary>
    public LineEdit? NameInput => _nameInput;

    /// <summary>SAVE button (exposed for the self-test).</summary>
    public Button? SaveButton => _saveButton;

    /// <summary>HIGH SCORES button (exposed for the self-test).</summary>
    public Button? HighScoresButton => _highScoresButton;

    /// <summary>MAIN MENU button (exposed for the self-test).</summary>
    public Button? MainMenuButton => _mainMenuButton;

    /// <summary>Status line under the buttons.</summary>
    public Label? StatusLabel => _statusLabel;

    /// <summary>Localized heading text (self-test seam).</summary>
    public string TitleText => _titleLabel?.Text ?? string.Empty;

    /// <summary>Localized mission line (self-test seam).</summary>
    public string MissionText => _missionLabel?.Text ?? string.Empty;

    /// <summary>Debriefing block text (self-test seam).</summary>
    public string DebriefingText => _linesLabel?.Text ?? string.Empty;

    /// <summary>Number of debriefing lines currently shown.</summary>
    public int DebriefingLineCount => _debriefingLines.Length;

    /// <summary>Scoring-breakdown block text (S2; self-test seam).</summary>
    public string BreakdownText => _breakdownLabel?.Text ?? string.Empty;

    /// <summary>Number of scoring-breakdown rows currently shown.</summary>
    public int BreakdownLineCount => _breakdownLines.Length;

    /// <summary>Localized score line (self-test seam).</summary>
    public string ScoreText => _scoreLabel?.Text ?? string.Empty;

    /// <summary>Localized rank line (self-test seam).</summary>
    public string RankText => _rankLabel?.Text ?? string.Empty;

    /// <summary>Footer hint that tells the player Esc leaves for the main menu.</summary>
    public string EscHintText => _escHint?.Text ?? string.Empty;

    /// <summary>Localized save status (empty until a save happened).</summary>
    public string SaveStatusText => _statusLabel?.Visible == true ? _statusLabel.Text : string.Empty;

    /// <summary>High-score rows currently shown (6 on a full board).</summary>
    public string[] HighScoreRows => _highScoreRows;

    /// <summary>True while the name prompt / SAVE button are shown.</summary>
    public bool AwaitingName => _awaitingName;

    /// <summary>Display rank (1-based; 0 = not ranked).</summary>
    public int RankValue => _rank;

    /// <summary>Final score shown on the panel.</summary>
    public int FinalScore => _finalScore;

    /// <summary>Raised when the player presses SAVE (name already trimmed; empty allowed).</summary>
    public event Action<string>? SaveRequested;

    /// <summary>Raised when the player wants to open the high-score board.</summary>
    public event Action? HighScoresRequested;

    /// <summary>Raised when the player wants to leave the result screen (button or Esc).</summary>
    public event Action? MainMenuRequested;

    // ---------------------------------------------------------------- public API

    /// <summary>Shows the result of a finished route and keeps re-reading the live controller.</summary>
    public void ShowResult(RouteDriveController controller) {
        ArgumentNullException.ThrowIfNull(controller);
        EnsureBuilt();
        Controller = controller;
        _previewMode = false;
        _saved = false;
        _saveFailed = false;
        Refresh();
        Visible = true;
        FocusAction();
    }

    /// <summary>Shows synthetic result data (preview scene / self-test).</summary>
    public void ShowPreview(string missionId, RouteDebriefing debriefing, int finalScore, int rank,
        string[] highScoreRows, bool awaitingName) {
        ArgumentNullException.ThrowIfNull(debriefing);
        ArgumentNullException.ThrowIfNull(highScoreRows);
        EnsureBuilt();
        Controller = null;
        _previewMode = true;
        _previewDebriefing = debriefing;
        _missionId = missionId ?? string.Empty;
        _debriefingLines = BuildDebriefingLines(debriefing, route: null);
        _breakdownLines = BusDriver.UI.DebriefingText.BuildBreakdownLines(debriefing);
        _finalScore = finalScore;
        _rank = Mathf.Max(0, rank);
        _highScoreRows = highScoreRows;
        _awaitingName = awaitingName;
        _saved = false;
        _saveFailed = false;
        if (_awaitingName && _nameInput != null) {
            _nameInput.Text = string.Empty;
        }

        Visible = true;
        RefreshTexts();
        FocusAction();
    }

    /// <summary>Re-reads the bound controller (or re-applies the preview data) and refreshes all texts.</summary>
    public void Refresh() {
        EnsureBuilt();
        if (Controller != null) {
            RefreshFromController(Controller);
        } else if (_previewMode) {
            _missionId = _previewDebriefing?.MissionId ?? _missionId;
            _debriefingLines = BuildDebriefingLines(_previewDebriefing, route: null);
            _breakdownLines = BusDriver.UI.DebriefingText.BuildBreakdownLines(_previewDebriefing);
        }

        RefreshTexts();
    }

    /// <summary>Updates the layout for an explicit viewport size (self-test / headless determinism).</summary>
    public void ApplyViewportSize(Vector2 viewportSize) {
        _metrics.Update(viewportSize);
        RebuildTheme();
        Relayout();
    }

    /// <summary>Marks the last save as failed (save path rejected / store error).</summary>
    public void MarkSaveFailed() {
        _saveFailed = true;
        _saved = false;
        _awaitingName = false;
        RefreshTexts();
    }

    /// <summary>Applies a save outcome without a controller (preview scene).</summary>
    public void ApplySaveOutcome(bool saved, int rank, string[]? highScoreRows) {
        _saved = saved;
        _saveFailed = !saved;
        _awaitingName = false;
        if (saved && rank > 0) {
            _rank = rank;
        }

        if (highScoreRows != null) {
            _highScoreRows = highScoreRows;
        }

        RefreshTexts();
        FocusAction();
    }

    // ---------------------------------------------------------------- lifecycle

    public override void _Process(double delta) {
        MobileKeyboardAvoidance.Apply(_center, _nameInput);
    }

    public override void _Ready() {
        EnsureBuilt();
        try {
            Viewport? viewport = GetViewport();
            if (viewport != null) {
                viewport.SizeChanged += OnViewportSizeChanged;
            }
        } catch (ObjectDisposedException) {
            // Headless early boot; the design baseline is used instead.
        }

        if (UiL10n.Ready) {
            try {
                UiL10n.AddListener(OnLocaleChanged);
                _localeListenerAdded = true;
            } catch (Exception e) {
                GD.PushWarning($"[ui-result] listener registration failed: {e.Message}");
            }
        }
    }

    public override void _ExitTree() {
        if (_localeListenerAdded) {
            UiL10n.RemoveListener(OnLocaleChanged);
            _localeListenerAdded = false;
        }

        try {
            Viewport? viewport = GetViewport();
            if (viewport != null && GodotObject.IsInstanceValid(viewport)) {
                viewport.SizeChanged -= OnViewportSizeChanged;
            }
        } catch (ObjectDisposedException) {
            // Shutting down.
        }
    }

    public override void _UnhandledKeyInput(InputEvent @event) {
        if (!Visible || @event == null) {
            return;
        }

        if (@event.IsActionPressed("ui_cancel")) {
            MainMenuRequested?.Invoke();
            try {
                GetViewport()?.SetInputAsHandled();
            } catch (ObjectDisposedException) {
                // No viewport.
            }
        }
    }

    // ---------------------------------------------------------------- build

    void EnsureBuilt() {
        if (_built) {
            return;
        }

        _built = true;
        if (IsInsideTree()) {
            try {
                _metrics.Update(GetViewportRect().Size);
            } catch (ObjectDisposedException) {
                // Keep the design baseline.
            }
        }

        Theme = UiThemeFactory.Build(_metrics);
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Stop;

        _backdrop = new ColorRect {
            Name = "ResultBackdrop",
            Color = UiPalette.Scrim,
            MouseFilter = MouseFilterEnum.Stop,
        };
        _backdrop.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(_backdrop);

        _center = new CenterContainer {
            Name = "ResultCenter",
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _center.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(_center);

        BuildPanel(_center);
        Relayout();
        RefreshTexts();
    }

    void BuildPanel(Container parent) {
        _panel = UiChrome.MakePanel(null, _metrics, UiChromeFlavor.Dialog, accentTop: true);
        _panel.Name = "ResultPanel";
        parent.AddChild(_panel);

        _body = UiChrome.MakePanelBody(_metrics, 28, 16);
        _body.Name = "ResultBody";
        _panel.AddChild(_body);

        // Hero header strip: mission finished + mission id on left, hero score + rank on right.
        PanelContainer heroCard = UiChrome.MakeCard(_metrics, 22, 16, inset: false);
        heroCard.Name = "ResultHeroCard";
        _body.AddChild(heroCard);

        var heroRow = new HBoxContainer { Name = "ResultHeroRow" };
        heroRow.AddThemeConstantOverride("separation", _metrics.Px(20));
        heroCard.AddChild(heroRow);

        var heroLeft = new VBoxContainer {
            Name = "ResultHeroLeft",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
        };
        heroLeft.AddThemeConstantOverride("separation", _metrics.Px(4));
        heroRow.AddChild(heroLeft);

        _titleLabel = MakeViewLabel("ResultTitle", _metrics.HeadingFontSize, HorizontalAlignment.Left);
        _titleLabel.AddThemeFontOverride("font", UiThemeFactory.BoldFont);
        _titleLabel.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
        heroLeft.AddChild(_titleLabel);

        _missionLabel = MakeViewLabel("ResultMission", _metrics.SmallFontSize, HorizontalAlignment.Left);
        _missionLabel.AddThemeColorOverride("font_color", UiPalette.TextSecondary);
        heroLeft.AddChild(_missionLabel);

        var heroRight = new VBoxContainer {
            Name = "ResultHeroRight",
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
        };
        heroRight.AddThemeConstantOverride("separation", _metrics.Px(2));
        heroRow.AddChild(heroRight);

        _scoreLabel = MakeViewLabel("ResultScore", _metrics.HeroFontSize, HorizontalAlignment.Right);
        _scoreLabel.AutowrapMode = TextServer.AutowrapMode.Off;
        _scoreLabel.AddThemeFontOverride("font", UiThemeFactory.BoldTabularFont);
        _scoreLabel.AddThemeColorOverride("font_color", UiPalette.Accent);
        heroRight.AddChild(_scoreLabel);

        _rankLabel = MakeViewLabel("ResultRank", _metrics.SmallFontSize, HorizontalAlignment.Right);
        _rankLabel.AutowrapMode = TextServer.AutowrapMode.Off;
        _rankLabel.AddThemeFontOverride("font", UiThemeFactory.BoldFont);
        _rankLabel.AddThemeColorOverride("font_color", UiPalette.Success);
        heroRight.AddChild(_rankLabel);

        var middle = new HBoxContainer {
            Name = "ResultMiddle",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
        };
        middle.AddThemeConstantOverride("separation", _metrics.Px(16));
        _body.AddChild(middle);

        PanelContainer debriefCard = UiChrome.MakeCard(_metrics, 18, 14, inset: true);
        debriefCard.Name = "ResultDebriefCard";
        debriefCard.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        debriefCard.SizeFlagsVertical = SizeFlags.ExpandFill;
        debriefCard.SizeFlagsStretchRatio = 1.45f;
        middle.AddChild(debriefCard);

        _scroll = new ScrollContainer {
            Name = "ResultScroll",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            VerticalScrollMode = ScrollContainer.ScrollMode.Auto,
        };
        debriefCard.AddChild(_scroll);

        var scrollBody = new VBoxContainer {
            Name = "ResultScrollBody",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        scrollBody.AddThemeConstantOverride("separation", _metrics.Px(10));
        _scroll.AddChild(scrollBody);

        _linesLabel = MakeViewLabel("ResultDebriefing", _metrics.BodyFontSize, HorizontalAlignment.Left);
        _linesLabel.AddThemeFontOverride("font", UiThemeFactory.TabularFont);
        _linesLabel.AutowrapMode = TextServer.AutowrapMode.Word;
        _linesLabel.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        scrollBody.AddChild(_linesLabel);

        scrollBody.AddChild(new HSeparator { Name = "BreakdownRule" });

        _breakdownLabel = MakeViewLabel("ResultBreakdown", _metrics.SmallFontSize, HorizontalAlignment.Left);
        _breakdownLabel.AddThemeFontOverride("font", UiThemeFactory.TabularFont);
        _breakdownLabel.AddThemeColorOverride("font_color", UiPalette.TextSecondary);
        _breakdownLabel.AutowrapMode = TextServer.AutowrapMode.Word;
        _breakdownLabel.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        scrollBody.AddChild(_breakdownLabel);

        PanelContainer scoresCard = UiChrome.MakeCard(_metrics, 18, 14, inset: true);
        scoresCard.Name = "ResultScoresCard";
        scoresCard.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        scoresCard.SizeFlagsVertical = SizeFlags.ExpandFill;
        scoresCard.SizeFlagsStretchRatio = 1f;
        middle.AddChild(scoresCard);

        var scoresColumn = new VBoxContainer {
            Name = "ResultScoresColumn",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
        };
        scoresColumn.AddThemeConstantOverride("separation", _metrics.Px(8));
        scoresCard.AddChild(scoresColumn);

        _scoresHeader = MakeViewLabel("ResultScoresHeader", _metrics.SmallFontSize, HorizontalAlignment.Left);
        _scoresHeader.AddThemeFontOverride("font", UiThemeFactory.BoldFont);
        _scoresHeader.AddThemeColorOverride("font_color", UiPalette.Accent);
        scoresColumn.AddChild(_scoresHeader);

        scoresColumn.AddChild(new HSeparator { Name = "ScoresRule" });

        _scoresLabel = MakeViewLabel("ResultScores", _metrics.SmallFontSize, HorizontalAlignment.Left);
        _scoresLabel.AddThemeFontOverride("font", UiThemeFactory.TabularFont);
        _scoresLabel.AutowrapMode = TextServer.AutowrapMode.Off;
        _scoresLabel.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        scoresColumn.AddChild(_scoresLabel);

        _nameRow = new HBoxContainer {
            Name = "ResultNameRow",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        _nameRow.AddThemeConstantOverride("separation", _metrics.Px(12));
        _body.AddChild(_nameRow);

        _nameInput = new LineEdit {
            Name = "ResultNameInput",
            MaxLength = NameMaxLength,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(0, _metrics.Px(48)),
            CaretBlink = true,
        };
        SkinLineEdit(_nameInput);
        _nameRow.AddChild(_nameInput);

        _saveButton = UiChrome.MakeButton(null, _metrics, Tr(KeySave, FallbackSave), primary: true);
        _saveButton.Name = "ResultSaveButton";
        _saveButton.CustomMinimumSize = new Vector2(_metrics.PxFloat(ButtonWidthDesign), _metrics.PxFloat(48));
        _saveButton.Pressed += OnSavePressed;
        _nameRow.AddChild(_saveButton);

        var buttons = new HBoxContainer {
            Name = "ResultButtons",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        buttons.AddThemeConstantOverride("separation", _metrics.Px(12));
        _body.AddChild(buttons);

        _highScoresButton = UiChrome.MakeButton(null, _metrics, Tr(KeyHighScores, FallbackHighScores));
        _highScoresButton.Name = "ResultHighScoresButton";
        _highScoresButton.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        _highScoresButton.Pressed += () => HighScoresRequested?.Invoke();
        buttons.AddChild(_highScoresButton);

        _mainMenuButton = UiChrome.MakeButton(null, _metrics, Tr(KeyMainMenu, FallbackMainMenu));
        _mainMenuButton.Name = "ResultMainMenuButton";
        _mainMenuButton.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        _mainMenuButton.Pressed += () => MainMenuRequested?.Invoke();
        buttons.AddChild(_mainMenuButton);

        _statusLabel = MakeViewLabel("ResultStatus", _metrics.SmallFontSize, HorizontalAlignment.Center);
        _statusLabel.AddThemeColorOverride("font_color", UiPalette.Success);
        _statusLabel.Visible = false;
        _body.AddChild(_statusLabel);

        _escHint = MakeViewLabel("ResultEscHint", _metrics.SmallFontSize, HorizontalAlignment.Center);
        _escHint.AddThemeColorOverride("font_color", UiPalette.TextMuted);
        _body.AddChild(_escHint);
    }

    Label MakeViewLabel(string name, int fontSize, HorizontalAlignment alignment) {
        var label = new Label {
            Name = name,
            HorizontalAlignment = alignment,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
            AutowrapMode = TextServer.AutowrapMode.Word,
        };
        label.AddThemeFontSizeOverride("font_size", fontSize);
        label.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
        return label;
    }

    void SkinLineEdit(LineEdit field) {
        var normal = new StyleBoxFlat {
            BgColor = UiPalette.SurfaceInset,
            BorderColor = UiPalette.BorderStrong,
            ContentMarginLeft = _metrics.Px(14),
            ContentMarginRight = _metrics.Px(14),
            ContentMarginTop = _metrics.Px(8),
            ContentMarginBottom = _metrics.Px(8),
        };
        normal.SetBorderWidthAll(Mathf.Max(1, _metrics.Px(1)));
        normal.SetCornerRadiusAll(_metrics.Px(6));

        var focus = (StyleBoxFlat)normal.Duplicate();
        focus.BorderColor = UiPalette.Accent;
        focus.SetBorderWidthAll(Mathf.Max(2, _metrics.Px(2)));

        field.AddThemeStyleboxOverride("normal", normal);
        field.AddThemeStyleboxOverride("focus", focus);
        field.AddThemeStyleboxOverride("read_only", normal);
        field.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
        field.AddThemeColorOverride("font_placeholder_color", UiPalette.TextMuted);
        field.AddThemeColorOverride("caret_color", UiPalette.Accent);
        field.AddThemeFontSizeOverride("font_size", _metrics.BodyFontSize);
    }

    // ---------------------------------------------------------------- texts

    void RefreshFromController(RouteDriveController controller) {
        RouteDebriefing? debriefing = controller.Debriefing;
        _missionId = debriefing?.MissionId ?? controller.Route?.MissionId ?? _missionId;
        _debriefingLines = BuildDebriefingLines(debriefing, controller.Route);
        _breakdownLines = BusDriver.UI.DebriefingText.BuildBreakdownLines(debriefing);
        if (debriefing != null) {
            // Observed original debriefing total (passengers×50 + punctuality×10 + bonus − penalty),
            // not the 0..1 quality score and not the driving-only running score.
            _finalScore = debriefing.TotalScore;
        }

        _rank = controller.SaveRank >= 0 ? controller.SaveRank + 1 : 0;
        _awaitingName = controller.AwaitingPlayerName;
        _saved = controller.SavePath != null;
        _highScoreRows = _rank > 0 ? LoadHighScoreRows(_missionId, _rank) : Array.Empty<string>();
    }

    void RefreshTexts() {
        if (!_built) {
            return;
        }

        SetLabel(_titleLabel, Tr(KeyFinished, FallbackFinished));
        SetLabel(_missionLabel, string.Format(CultureInfo.InvariantCulture, "{0}: {1}",
            Tr(KeyMission, FallbackMission), _missionId));
        SetLabel(_linesLabel, string.Join("\n", _debriefingLines));
        if (_breakdownLabel != null) {
            bool hasBreakdown = _breakdownLines.Length > 0;
            _breakdownLabel.Visible = hasBreakdown;
            SetLabel(_breakdownLabel, hasBreakdown ? string.Join("\n", _breakdownLines) : string.Empty);
        }
        SetLabel(_scoreLabel, string.Format(CultureInfo.InvariantCulture, "{0}: {1}",
            Tr(KeyScore, FallbackScore), _finalScore));
        SetLabel(_rankLabel, _rank > 0
            ? string.Format(CultureInfo.InvariantCulture, Tr(KeyRank, FallbackRank), _rank)
            : Tr(KeyNotRanked, FallbackNotRanked));

        bool hasRows = _highScoreRows.Length > 0;
        if (_scoresHeader != null) {
            _scoresHeader.Visible = hasRows;
            SetLabel(_scoresHeader, Tr(KeyHighScores, FallbackHighScores));
        }

        if (_scoresLabel != null) {
            _scoresLabel.Visible = hasRows;
            SetLabel(_scoresLabel, hasRows ? string.Join("\n", _highScoreRows) : string.Empty);
        }

        if (_nameInput != null) {
            _nameInput.Visible = _awaitingName;
            _nameInput.PlaceholderText = Tr(KeyNamePlaceholder, FallbackNamePlaceholder);
        }

        if (_saveButton != null) {
            _saveButton.Visible = _awaitingName;
            _saveButton.Disabled = !_awaitingName;
            _saveButton.Text = Tr(KeySave, FallbackSave);
        }

        if (_highScoresButton != null) {
            _highScoresButton.Text = Tr(KeyHighScores, FallbackHighScores);
        }

        if (_mainMenuButton != null) {
            _mainMenuButton.Text = Tr(KeyMainMenu, FallbackMainMenu);
        }

        SetLabel(_escHint, Tr(KeyEscHint, FallbackEscHint));

        if (_statusLabel != null) {
            string status = string.Empty;
            if (_saveFailed) {
                status = Tr(KeySaveFailed, FallbackSaveFailed);
            } else if (_saved && _rank > 0) {
                status = string.Format(CultureInfo.InvariantCulture, Tr(KeySaved, FallbackSaved), _rank);
            }

            _statusLabel.Text = status;
            _statusLabel.Visible = status.Length > 0;
        }
    }

    static void SetLabel(Label? label, string text) {
        if (label != null) {
            label.Text = text;
        }
    }

    // ---------------------------------------------------------------- events / layout

    void OnSavePressed() {
        string name = (_nameInput?.Text ?? string.Empty).Trim();
        _nameInput?.ReleaseFocus();
        SaveRequested?.Invoke(name);
    }

    void FocusAction() {
        try {
            if (_awaitingName && _nameInput != null && GodotObject.IsInstanceValid(_nameInput)) {
                _nameInput.GrabFocus();
            } else if (_mainMenuButton != null && GodotObject.IsInstanceValid(_mainMenuButton)) {
                _mainMenuButton.GrabFocus();
            }
        } catch (Exception) {
            // Focus is cosmetic; headless has no focus owner.
        }
    }

    void OnViewportSizeChanged() {
        try {
            ApplyViewportSize(GetViewportRect().Size);
        } catch (ObjectDisposedException) {
            // Tree is shutting down.
        }
    }

    void RebuildTheme() {
        Theme = UiThemeFactory.Build(_metrics);
    }

    void Relayout() {
        if (_panel != null) {
            // Keep the panel inside the viewport for 1280x720 / 1024x768 and for the wider text of
            // long locales (the scroll keeps the debriefing block readable when it has to shrink).
            Vector2 viewport = _metrics.ViewportSize;
            float inset = _metrics.PxFloat(48);
            float maxWidth = Mathf.Max(_metrics.PxFloat(480), viewport.X - inset);
            float maxHeight = Mathf.Max(_metrics.PxFloat(360), viewport.Y - inset);
            _panel.CustomMinimumSize = new Vector2(
                Mathf.Min(_metrics.PxFloat(PanelWidthDesign), maxWidth),
                Mathf.Min(_metrics.PxFloat(PanelHeightDesign), maxHeight));
        }

        if (_scroll != null) {
            _scroll.CustomMinimumSize = new Vector2(0, _metrics.PxFloat(ScrollHeightDesign));
        }

        if (_nameInput != null) {
            _nameInput.CustomMinimumSize = new Vector2(0, _metrics.PxFloat(48));
        }

        if (_saveButton != null) {
            _saveButton.CustomMinimumSize =
                new Vector2(_metrics.PxFloat(ButtonWidthDesign), _metrics.PxFloat(48));
        }
    }

    void OnLocaleChanged() {
        // The debriefing block is built from the structured fields, so a locale switch has to rebuild
        // the formatted lines (a plain RefreshTexts would keep the previous language).
        Refresh();
    }

    static string Tr(string key, string fallback) => UiL10n.Tr(key, fallback);

    /// <summary>
    /// Localized debriefing block (M5): the structured <c>ui_debrief_*</c> lines, falling back to the
    /// legacy English <see cref="RouteDebriefing.Lines"/> only when the structured build is empty.
    /// </summary>
    static string[] BuildDebriefingLines(RouteDebriefing? debriefing, RouteDefinition? route) {
        if (debriefing is null) {
            return Array.Empty<string>();
        }

        string[] built = BusDriver.UI.DebriefingText.BuildLines(debriefing, route);
        return built.Length > 0 ? built : debriefing.Lines ?? Array.Empty<string>();
    }

    static string[] LoadHighScoreRows(string missionId, int rank) {
        if (string.IsNullOrWhiteSpace(missionId) || rank <= 0) {
            return Array.Empty<string>();
        }

        try {
            var board = new MissionSaveStore(MissionResultStore.ResolveSaveDirectory()).Load(missionId);
            return HighScoreBoard.FormatRows(board, rank - 1);
        } catch (Exception e) {
            GD.PushWarning($"[ui-result] high scores for '{missionId}' unavailable: {e.Message}");
            return Array.Empty<string>();
        }
    }
}
