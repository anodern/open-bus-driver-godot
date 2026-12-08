using System;
using Godot;

namespace BusDriver.UI.Results;

/// <summary>
/// Full-screen high-score overlay (M4, docs/ui-development-plan.md §5): hosts one
/// <see cref="HighScoreView"/> on a <see cref="CanvasLayer"/> above the game scene so the result screen
/// and the main menu can show the board without owning their own copy.
///
/// <para>The overlay lives under <see cref="SceneTree.Root"/> (<see cref="Ensure"/>) and keeps
/// <see cref="Node.ProcessModeEnum.Always"/> so it still works when the game tree is paused. It never
/// pauses the tree itself, never writes save data and only takes input while open (the root control is
/// hidden when closed). Repeated <see cref="Show"/> calls reuse the same instance.</para>
/// </summary>
public partial class HighScoreOverlay : CanvasLayer {
    /// <summary>Layer above the pause menu (130) and the loading overlay (120).</summary>
    public const int OverlayLayer = 150;

    public static HighScoreOverlay? Instance { get; private set; }

    /// <summary>Raised when the player closes the board with Esc or the Back button.</summary>
    public event Action? BackRequested;

    public HighScoreView? View => _view;
    public Control? Root => _root;

    public bool IsOpen => _root?.Visible == true;

    Control? _root;
    HighScoreView? _view;
    IDisposable? _backToken;

    public override void _Ready() {
        Instance = this;
        Layer = OverlayLayer;
        ProcessMode = ProcessModeEnum.Always;
        Build();
        UiL10n.AddListener(OnLocaleChanged);
        _backToken = UiBackRouter.Register(this, 70, HandleBackRequest);
    }

    /// <summary>System back closes the high-score board first (above result/picker/map/pause).</summary>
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

    void Build() {
        _root = new Control {
            Name = "HighScoreOverlayRoot",
            MouseFilter = Control.MouseFilterEnum.Stop,
            Visible = false,
        };
        _root.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        AddChild(_root);

        _view = new HighScoreView { Name = "HighScoreView" };
        _view.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        _view.BackRequested += OnViewBackRequested;
        _root.AddChild(_view);
    }

    /// <summary>
    /// Returns the overlay, creating and mounting it under <see cref="SceneTree.Root"/> on first use.
    /// Safe to call before any scene has attached a <c>UiRoot</c>; returns <c>null</c> only when there is
    /// no usable scene tree (headless tooling without a tree).
    /// </summary>
    public static HighScoreOverlay? Ensure() {
        if (Instance != null && GodotObject.IsInstanceValid(Instance)) {
            return Instance;
        }

        SceneTree? tree = Engine.GetMainLoop() as SceneTree;
        if (tree?.Root == null) {
            GD.PushWarning("[ui] HighScoreOverlay.Ensure(): no scene tree available.");
            return null;
        }

        var overlay = new HighScoreOverlay {
            Name = "HighScoreOverlay",
            Layer = OverlayLayer,
            ProcessMode = ProcessModeEnum.Always,
        };
        tree.Root.AddChild(overlay);
        return Instance;
    }

    /// <summary>
    /// Shows the board. <paramref name="missionId"/> is the mission to select (null = first saved) and
    /// <paramref name="highlightRow"/> marks the row the player just saved (-1 = none).
    /// </summary>
    public static void Show(string? missionId = null, int highlightRow = -1) {
        HighScoreOverlay? overlay = Ensure();
        overlay?.ShowInternal(missionId, highlightRow);
    }

    /// <summary>Hides the overlay without destroying it (the view is reused by the next Show).</summary>
    public static new void Hide() {
        if (Instance != null && GodotObject.IsInstanceValid(Instance)) {
            Instance.HideInternal();
        }
    }

    void ShowInternal(string? missionId, int highlightRow) {
        _view?.ShowBoard(missionId, highlightRow);
        if (_root != null) {
            _root.Visible = true;
        }
    }

    void HideInternal() {
        if (_root != null) {
            _root.Visible = false;
        }
    }

    void OnViewBackRequested() {
        BackRequested?.Invoke();
        HideInternal();
    }

    void OnLocaleChanged() {
        _view?.RefreshLocale();
    }

    public override void _ExitTree() {
        _backToken?.Dispose();
        _backToken = null;
        UiL10n.RemoveListener(OnLocaleChanged);
        if (Instance == this) {
            Instance = null;
        }
    }
}
