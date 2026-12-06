using System;
using System.Threading.Tasks;
using BusDriver.Game;
using BusDriver.UI.Classic;
using Godot;

namespace BusDriver.UI.Loading;

/// <summary>
/// Persistent loading overlay for the menu → route-scene transition (docs/ui-development-plan.md §5 M2).
///
/// <para>The overlay lives in a high <see cref="CanvasLayer"/> mounted on the <b>scene tree root</b>, not on
/// the current scene: <see cref="Ensure"/> appends it to <c>SceneTree.Root</c> through
/// <see cref="Engine.GetMainLoop"/>, so it survives the <c>ChangeSceneTo…</c> swap that happens while the
/// route scene loads. The main menu calls <see cref="ShowOverlay"/> right before switching scenes and the
/// overlay hides itself when <see cref="LoadingProgressHub.Completed"/> fires (0.2 s later) or keeps the
/// failure block up until the player presses retry / <see cref="HideOverlay"/> is called.</para>
///
/// <para>Progress and text come only from <see cref="LoadingProgressHub"/>; the hub carries no localized
/// strings, so this class maps stages to <see cref="UiL10n"/> keys through <see cref="LoadingView"/>.
/// The overlay never edits <c>project.godot</c>, never creates a global theme (its local theme comes from
/// <see cref="UiThemeFactory"/>) and never touches the router.</para>
/// </summary>
public partial class LoadingOverlay : CanvasLayer {
    /// <summary>Canvas layer used for the overlay (above the debug console's 100).</summary>
    public const int OverlayLayer = 120;

    /// <summary>Seconds the 100% state stays visible after <see cref="LoadingProgressHub.Completed"/>.</summary>
    public const double HideDelaySeconds = 0.2d;

    /// <summary>Live overlay instance (<c>null</c> until <see cref="Ensure"/> ran / after the tree exited).</summary>
    public static LoadingOverlay? Instance { get; private set; }

    /// <summary>Raised when the player activates the failure block's retry button (before the overlay hides).</summary>
    public static event Action? RetryRequested;

    readonly UiMetrics _metrics = new();

    Control? _root;
    LoadingView? _view;
    ClassicLoadingSequenceView? _classic;
    bool _classicActive;
    bool _subscribed;
    bool _localeListenerAdded;
    int _hideGeneration;

    /// <summary>Child view (null until <c>_Ready</c> built it).</summary>
    public LoadingView? View => _view;

    /// <summary>
    /// The original <c>/ui/loading.sii</c> sequence used for the mission transition (null when the
    /// data is unavailable). It renders the random splash + hint, the 0.7 s slide-in/out and the
    /// blinking "press any key" prompt exactly like the source game.
    /// </summary>
    public ClassicLoadingSequenceView? ClassicView => _classic;

    /// <summary>True while the original sequence (not the modern loading view) is on screen.</summary>
    public bool IsClassicActive => _classicActive && _classic != null;

    /// <summary>
    /// Test/capture seam: <c>true</c> forces the original <c>/ui/loading.sii</c> sequence,
    /// <c>false</c> forces the modern <see cref="LoadingView"/>, <c>null</c> (default) picks the
    /// original when the shipped data is available. The dev preview uses this to keep testing the
    /// modern view; <c>ClassicSequenceTest</c> covers the original one.
    /// </summary>
    public static bool? ClassicModeOverride { get; set; }

    /// <summary>True while the overlay is on screen (the root control is visible).</summary>
    public bool IsOverlayVisible => _root?.Visible == true;

    /// <summary>Responsive metrics owned by the overlay.</summary>
    public UiMetrics Metrics => _metrics;

    /// <summary>True while subscribed to the progress hub (exposed for the self-test).</summary>
    public bool IsSubscribed => _subscribed;

    /// <summary>
    /// Returns the live overlay, creating (and mounting under <c>SceneTree.Root</c>) one when needed.
    /// Safe to call outside <c>_Ready</c>; returns <c>null</c> only when there is no live scene tree.
    /// </summary>
    public static LoadingOverlay? Ensure() {
        if (Instance != null && GodotObject.IsInstanceValid(Instance)) {
            return Instance;
        }
        SceneTree? tree = Engine.GetMainLoop() as SceneTree;
        if (tree?.Root == null) {
            GD.PushWarning("[loading] LoadingOverlay.Ensure() called without a live SceneTree.");
            return null;
        }
        var overlay = new LoadingOverlay {
            Name = "LoadingOverlay",
            Layer = OverlayLayer,
            ProcessMode = ProcessModeEnum.Always,
        };
        tree.Root.AddChild(overlay);
        return Instance;
    }

    /// <summary>
    /// Resets the hub, makes sure the overlay exists and shows it from 0 %. Subscribes to the hub events
    /// for the duration of the launch (re-subscribing is a no-op).
    /// </summary>
    public static void ShowOverlay() {
        LoadingOverlay? overlay = Ensure();
        if (overlay == null) {
            return;
        }
        overlay.ShowInternal();
    }

    /// <summary>Unsubscribes from the hub and hides the overlay (call from retry/back paths).</summary>
    public static void HideOverlay() {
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
        _metrics.Changed += OnMetricsChanged;
        try {
            Viewport? viewport = GetViewport();
            if (viewport != null) {
                viewport.SizeChanged += OnViewportSizeChanged;
            }
        } catch (ObjectDisposedException) {
            // No viewport yet (headless early boot); the metrics then stay at the design baseline.
        }
        if (UiL10n.Ready) {
            try {
                UiL10n.AddListener(OnLocaleChanged);
                _localeListenerAdded = true;
            } catch (Exception e) {
                GD.PushWarning($"[loading] overlay could not subscribe to LocaleChanged: {e.Message}");
            }
        }
    }

    public override void _ExitTree() {
        Unsubscribe();
        _metrics.Changed -= OnMetricsChanged;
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
            // Shutting down; nothing to unregister.
        }
        if (Instance == this) {
            Instance = null;
        }
    }

    // ---------------------------------------------------------------- build

    void Build() {
        RefreshMetrics();

        _root = new Control {
            Name = "LoadingOverlayRoot",
            MouseFilter = Control.MouseFilterEnum.Stop,
            Theme = UiThemeFactory.Build(_metrics),
            Visible = false,
        };
        _root.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        AddChild(_root);

        _view = new LoadingView(_metrics, UiRoot.Instance?.Textures, withBackdrop: true);
        _view.RetryRequested += OnRetryPressed;
        _root.AddChild(_view);

        // The original loading window sits above the modern fallback (which is only used when the
        // shipped data is missing, or for the failure/retry block). Its canvas is the original
        // 1024×768 UI space and it consumes input only while "press any key" is up.
        _classic = ClassicLoadingSequenceView.TryCreate();
        if (_classic != null) {
            _classic.Visible = false;
            _classic.Dismissed += OnClassicDismissed;
            _root.AddChild(_classic);
            _classic.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        }
    }

    // ---------------------------------------------------------------- show / hide

    void ShowInternal() {
        RefreshMetrics();
        _hideGeneration++;
        LoadingProgressHub.Reset();
        Subscribe();

        _classicActive = _classic != null &&
                         (ClassicModeOverride ??
                          System.Environment.GetEnvironmentVariable("BUSDRIVER_LOADING_CLASSIC") != "0");
        if (_classicActive && _classic != null) {
            _view?.Reset();
            if (_view != null) {
                _view.Visible = false;
            }

            _classic.AutoDismissSeconds = AutoDismiss ? 0.9f : 0f;
            _classic.Begin();
            _classic.Visible = true;
        } else {
            if (_classic != null) {
                _classic.Visible = false;
            }

            if (_view != null) {
                _view.Visible = true;
                _view.Reset();
                _view.Apply(LoadingProgressHub.CurrentStage, LoadingProgressHub.Progress,
                    LoadingProgressHub.Detail);
            }
        }

        if (_root != null) {
            _root.Visible = true;
        }
    }

    void HideInternal() {
        _hideGeneration++;
        Unsubscribe();
        _classicActive = false;
        if (_classic != null) {
            _classic.Visible = false;
        }

        if (_root != null) {
            _root.Visible = false;
        }
    }

    /// <summary>
    /// The original mode-1 loading screen waits for a key after the world is ready; headless
    /// self-tests and explicit overrides dismiss it automatically instead.
    /// </summary>
    static bool AutoDismiss =>
        DisplayServer.GetName().Equals("headless", StringComparison.OrdinalIgnoreCase) ||
        System.Environment.GetEnvironmentVariable("BUSDRIVER_LOADING_AUTO") == "1" ||
        !UiSettings.GetBool("g_loading_press_key", true);

    void Subscribe() {
        if (_subscribed) {
            return;
        }
        LoadingProgressHub.Changed += OnProgressChanged;
        LoadingProgressHub.Completed += OnCompleted;
        LoadingProgressHub.FailedEvent += OnFailed;
        _subscribed = true;
    }

    void Unsubscribe() {
        if (!_subscribed) {
            return;
        }
        LoadingProgressHub.Changed -= OnProgressChanged;
        LoadingProgressHub.Completed -= OnCompleted;
        LoadingProgressHub.FailedEvent -= OnFailed;
        _subscribed = false;
    }

    // ---------------------------------------------------------------- hub events

    void OnProgressChanged(LoadingProgressHub.Stage stage, float progress) {
        if (!IsOverlayVisible || _classicActive) {
            return;
        }
        _view?.Apply(stage, progress, LoadingProgressHub.Detail);
    }

    void OnCompleted() {
        if (!IsOverlayVisible) {
            return;
        }

        if (_classicActive && _classic != null) {
            // Original behaviour: the "Loading…" label changes to the blinking "press any key"
            // prompt; the slide-out (0.7 s) starts on the key press (or on the auto-dismiss timer).
            _classic.SetReady();
            return;
        }

        _view?.SetReady();
        _ = HideAfterDelayAsync();
    }

    void OnFailed(string message) {
        _hideGeneration++;
        if (_classicActive && _classic != null) {
            _classic.Visible = true;
            _classic.SetFailed(message);
            if (_root != null) {
                _root.Visible = true;
            }

            return;
        }

        if (_view != null) {
            _view.SetFailed(message);
        }
        if (_root != null) {
            _root.Visible = true;
        }
    }

    void OnClassicDismissed() {
        if (!_classicActive) {
            return;
        }

        _classicActive = false;
        HideInternal();
    }

    void OnRetryPressed() {
        try {
            RetryRequested?.Invoke();
        } catch (Exception e) {
            GD.PushWarning($"[loading] retry subscriber threw: {e.Message}");
        }
        HideInternal();
        LoadingProgressHub.Reset();
    }

    async Task HideAfterDelayAsync() {
        int generation = ++_hideGeneration;
        SceneTree? tree = Engine.GetMainLoop() as SceneTree;
        if (tree == null) {
            HideInternal();
            return;
        }
        SceneTreeTimer timer = tree.CreateTimer(HideDelaySeconds, processAlways: true);
        await tree.ToSignal(timer, SceneTreeTimer.SignalName.Timeout);
        if (!GodotObject.IsInstanceValid(this) || generation != _hideGeneration) {
            return;
        }
        HideInternal();
    }

    // ---------------------------------------------------------------- viewport / locale

    void RefreshMetrics() {
        // LoadingOverlay is a CanvasLayer, not a Control: read the visible rect from the viewport
        // (Node.GetViewport() exists on every node; it can be null while headless/early boot).
        try {
            Viewport? viewport = GetViewport();
            if (viewport != null && GodotObject.IsInstanceValid(viewport)) {
                _metrics.Update(viewport.GetVisibleRect().Size);
            }
        } catch (ObjectDisposedException) {
            // The viewport is gone (shutdown); keep the design baseline.
        }
    }

    void OnViewportSizeChanged() {
        RefreshMetrics();
    }

    void OnMetricsChanged() {
        if (_root != null) {
            _root.Theme = UiThemeFactory.Build(_metrics);
        }
        _view?.RefreshLocale();
    }

    void OnLocaleChanged() {
        _view?.RefreshLocale();
    }
}
