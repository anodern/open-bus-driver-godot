using System;
using BusDriver.Core.Game;
using BusDriver.Game;
using Godot;

namespace BusDriver.UI.Results;

/// <summary>
/// Scene-independent host for the M4 mission-result screen (docs/ui-development-plan.md §5).
///
/// <para>Gameplay scenes (e.g. <c>RouteDriveTestScene</c>) do not host <see cref="UiRoot"/>, so the
/// result overlay is mounted on <c>SceneTree.Root</c> like <see cref="BusDriver.UI.Loading.LoadingOverlay"/>
/// and the pause menu. <see cref="Ensure"/> keeps a single live instance, so calling
/// <see cref="ShowFor"/> twice never stacks two panels.</para>
///
/// <para><b>Save</b> is delegated to the controller (<see cref="RouteDriveController.SubmitPlayerName"/>),
/// which keeps the original <c>NoName</c> default and "only positive scores are saved" rules in one
/// place; the view is refreshed afterwards. <b>High scores</b> is only an event: the host wires it to the
/// high-score overlay. <b>Main menu</b> uses <see cref="SceneChangeOverride"/> when installed (self-tests /
/// headless) and <see cref="SceneTree.ChangeSceneToFile"/> otherwise.</para>
/// </summary>
public partial class ResultOverlay : CanvasLayer {
    /// <summary>Canvas layer above the pause menu (130), loading (120) and console (100).</summary>
    public const int OverlayLayer = 140;

    /// <summary>Main-menu scene opened by the MAIN MENU button / Esc.</summary>
    public const string MainMenuScenePath = "res://scenes/ui/UiRoot.tscn";

    /// <summary>Scene swapped to when leaving the result screen; self-tests install a capture delegate.</summary>
    public static Action<string>? SceneChangeOverride;

    /// <summary>Live overlay (<c>null</c> until <see cref="Ensure"/> ran / after the tree exited).</summary>
    public static ResultOverlay? Instance { get; private set; }

    ResultView? _view;
    IDisposable? _backToken;
    RouteDriveController? _controller;

    /// <summary>True while the result panel is on screen.</summary>
    public bool IsOpen => _view?.Visible == true;

    /// <summary>Embedded result view (exposed for wiring and the self-test).</summary>
    public ResultView? View => _view;

    /// <summary>Controller currently shown (null in preview mode).</summary>
    public RouteDriveController? Controller => _controller;

    /// <summary>Raised when the player presses SAVE (forwarded before the controller save runs).</summary>
    public event Action<string>? SaveRequested;

    /// <summary>Raised when the player asks for the high-score board (host wires it).</summary>
    public event Action? HighScoresRequested;

    /// <summary>Raised when the player leaves the result screen (button or Esc).</summary>
    public event Action? MainMenuRequested;

    // ---------------------------------------------------------------- static entry points

    /// <summary>
    /// Returns the live overlay, creating and mounting one under <c>SceneTree.Root</c> when needed.
    /// Returns <c>null</c> only when there is no live scene tree.
    /// </summary>
    public static ResultOverlay? Ensure() {
        if (Instance != null && GodotObject.IsInstanceValid(Instance)) {
            return Instance;
        }

        SceneTree? tree = Engine.GetMainLoop() as SceneTree;
        if (tree?.Root == null) {
            GD.PushWarning("[ui-result] ResultOverlay.Ensure() called without a live SceneTree.");
            return null;
        }

        var overlay = new ResultOverlay {
            Name = "ResultOverlay",
            Layer = OverlayLayer,
            ProcessMode = ProcessModeEnum.Always,
        };
        tree.Root.AddChild(overlay);
        return Instance;
    }

    /// <summary>Shows the overlay panel (no-op when there is nothing to show).</summary>
    public new static void Show() {
        ResultOverlay? overlay = Ensure();
        overlay?.ShowInternal();
    }

    /// <summary>Hides the overlay panel; the node stays mounted for reuse.</summary>
    public new static void Hide() {
        if (Instance != null && GodotObject.IsInstanceValid(Instance)) {
            Instance.HideInternal();
        }
    }

    // ---------------------------------------------------------------- lifecycle

    public override void _Ready() {
        Instance = this;
        Layer = OverlayLayer;
        ProcessMode = ProcessModeEnum.Always;
        Build();
        _backToken = UiBackRouter.Register(this, 60, HandleBackRequest);
    }

    /// <summary>System back closes the result panel (above picker/map/pause).</summary>
    bool HandleBackRequest() {
        if (!IsOpen) {
            return false;
        }
        HideInternal();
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
        if (Instance == this) {
            Instance = null;
        }
    }

    // ---------------------------------------------------------------- show / hide

    /// <summary>Shows the finished mission result for a live controller.</summary>
    public void ShowFor(RouteDriveController controller) {
        ArgumentNullException.ThrowIfNull(controller);
        _controller = controller;
        ShowInternal();
        _view?.ShowResult(controller);
    }

    /// <summary>Shows synthetic result data (preview scene / self-test).</summary>
    public void ShowPreview(string missionId, RouteDebriefing debriefing, int finalScore, int rank,
        string[] highScoreRows, bool awaitingName) {
        _controller = null;
        ShowInternal();
        _view?.ShowPreview(missionId, debriefing, finalScore, rank, highScoreRows, awaitingName);
    }

    /// <summary>Hides the result panel.</summary>
    public void HideResult() {
        HideInternal();
    }

    /// <summary>Re-reads the shown result (e.g. after a locale change or a save).</summary>
    public void Refresh() {
        _view?.Refresh();
    }

    void ShowInternal() {
        if (_view == null) {
            return;
        }

        _view.Visible = true;
    }

    void HideInternal() {
        if (_view != null) {
            _view.Visible = false;
        }

        _controller = null;
    }

    // ---------------------------------------------------------------- build / wiring

    void Build() {
        _view = new ResultView {
            Name = "ResultView",
            Visible = false,
        };
        AddChild(_view);
        _view.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);

        _view.SaveRequested += OnSaveRequested;
        _view.HighScoresRequested += OnHighScoresRequested;
        _view.MainMenuRequested += OnMainMenuRequested;
    }

    void OnSaveRequested(string playerName) {
        SaveRequested?.Invoke(playerName);
        if (_view == null) {
            return;
        }

        if (_controller == null || !GodotObject.IsInstanceValid(_controller)) {
            // Preview mode: the host handles the save through SaveRequested and calls ApplySaveOutcome.
            return;
        }

        bool saved = _controller.SubmitPlayerName(playerName);
        _view.Refresh();
        if (!saved) {
            _view.MarkSaveFailed();
        }
    }

    void OnHighScoresRequested() {
        HighScoresRequested?.Invoke();
    }

    void OnMainMenuRequested() {
        MainMenuRequested?.Invoke();
        HideInternal();
        ChangeToMainMenu();
    }

    void ChangeToMainMenu() {
        try {
            if (SceneChangeOverride != null) {
                SceneChangeOverride(MainMenuScenePath);
                return;
            }

            SceneTree? tree = GetTree();
            if (tree == null) {
                return;
            }

            Error error = tree.ChangeSceneToFile(MainMenuScenePath);
            if (error != Error.Ok) {
                GD.PushWarning($"[ui-result] could not change scene to {MainMenuScenePath}: {error}");
            }
        } catch (Exception e) {
            GD.PushWarning($"[ui-result] main-menu switch failed: {e.Message}");
        }
    }
}
