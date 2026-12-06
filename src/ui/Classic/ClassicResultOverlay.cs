using System;
using BusDriver.Core.Game;
using BusDriver.Core.Ui.Classic;
using BusDriver.Game;
using BusDriver.UI.Pause;
using Godot;

namespace BusDriver.UI.Classic {
    /// <summary>
    /// Gameplay host for the classic mission-result page. The panel itself is the original
    /// <c>ghud.sii</c> <c>MissionEnd</c> subtree (see <see cref="ClassicResultView"/>); this layer only
    /// mounts it above the scene, supplies the debriefing/high-score data and owns the name entry
    /// keyboard loop.
    ///
    /// <para>Save rules stay in the controller (<see cref="RouteDriveController.SubmitPlayerName"/>):
    /// only positive scores are recorded and an empty name becomes <c>NoName</c>. The overlay closes
    /// on Enter/Esc once the name has been submitted (or immediately when there was no name prompt).</para>
    /// </summary>
    public partial class ClassicResultOverlay : CanvasLayer {
        /// <summary>Same layer as the modern result overlay (above pause/loading/console).</summary>
        public const int OverlayLayer = 140;

        public const string MainMenuScenePath = "res://scenes/ui/UiRoot.tscn";

        /// <summary>Scene swap hook for self-tests / headless runs.</summary>
        public static Action<string>? SceneChangeOverride;

        public static ClassicResultOverlay? Instance { get; private set; }

        ClassicUiAssets? _assets;
        ClassicResultView? _view;
        ClassicWindowCanvas? _canvas;
        RouteDriveController? _controller;
        RouteDebriefing? _debriefing;
        int _score;
        string[] _rows = Array.Empty<string>();
        int _pendingRank = -1;
        bool _awaitingName;
        string _name = string.Empty;

        public bool IsOpen => Visible;

        public ClassicResultView? View => _view;

        public event Action? MainMenuRequested;

        public static ClassicResultOverlay? Ensure() {
            if (Instance != null && GodotObject.IsInstanceValid(Instance)) {
                return Instance;
            }

            SceneTree? tree = Engine.GetMainLoop() as SceneTree;
            if (tree?.Root == null) {
                GD.PushWarning("[classic-ui] ClassicResultOverlay.Ensure() without a live SceneTree.");
                return null;
            }

            var overlay = new ClassicResultOverlay {
                Name = "ClassicResultOverlay",
                Layer = OverlayLayer,
                ProcessMode = ProcessModeEnum.Always,
            };
            tree.Root.AddChild(overlay);
            return Instance;
        }

        public static void Hide() {
            if (Instance != null && GodotObject.IsInstanceValid(Instance)) {
                Instance.HideResult();
            }
        }

        public override void _Ready() {
            Instance = this;
            Layer = OverlayLayer;
            ProcessMode = ProcessModeEnum.Always;
            Visible = false;

            _assets = new ClassicUiAssets();
            try {
                var templates = ClassicUiTemplateSet.LoadDefaults();
                var tokens = new ClassicUiTokens(UiL10n.Locale);
                _view = new ClassicResultView(templates, tokens, _assets);
            } catch (Exception e) {
                GD.PushWarning($"[classic-ui] classic result page unavailable: {e.Message}");
                QueueFree();
                return;
            }

            _canvas = new ClassicWindowCanvas {
                Name = "ClassicResultCanvas",
                Assets = _assets,
                Background = new Color(0, 0, 0, 0),
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            _canvas.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
            AddChild(_canvas);
        }

        public override void _ExitTree() {
            if (Instance == this) {
                Instance = null;
            }
        }

        /// <summary>Shows the finished mission result for a live controller.</summary>
        public void ShowFor(RouteDriveController controller) {
            ArgumentNullException.ThrowIfNull(controller);
            _controller = controller;
            _debriefing = controller.Debriefing;
            _score = controller.Debriefing?.TotalScore ?? 0;
            _name = string.Empty;
            _awaitingName = controller.AwaitingPlayerName;
            _rows = LoadRows(_debriefing?.MissionId);
            _pendingRank = _awaitingName ? ClassicResultView.PendingRank(LoadTable(_debriefing?.MissionId), _score) : -1;
            Rebuild();
            Visible = true;
        }

        /// <summary>Shows synthetic data (preview / self-test) without a controller.</summary>
        public void ShowPreview(RouteDebriefing debriefing, int score, int pendingRank, string[] rows,
            bool awaitingName) {
            _controller = null;
            _debriefing = debriefing;
            _score = score;
            _name = string.Empty;
            _awaitingName = awaitingName;
            _rows = rows;
            _pendingRank = pendingRank;
            Rebuild();
            Visible = true;
        }

        public void HideResult() {
            Visible = false;
            _controller = null;
            _debriefing = null;
        }

        void Rebuild() {
            if (_view == null || _canvas == null) {
                return;
            }

            int inputRank = _pendingRank >= 0 ? _pendingRank : 5;
            _view.Apply(_debriefing, _score, _awaitingName, inputRank, _rows, _name);
            _canvas.SetCommands(_view.BuildCommands());
        }

        public override void _UnhandledKeyInput(InputEvent @event) {
            if (!Visible || @event is not InputEventKey key || !key.Pressed || key.Echo ||
                _view == null) {
                return;
            }

            if (PauseMenuOverlay.ConsoleOwnsInput()) {
                return;
            }

            bool handled = true;
            Key code = key.Keycode != Key.None ? key.Keycode : key.PhysicalKeycode;
            if (_awaitingName) {
                switch (code) {
                    case Key.Backspace:
                        _view.Backspace();
                        break;
                    case Key.Enter:
                    case Key.KpEnter:
                        Submit();
                        break;
                    case Key.Escape:
                        Leave();
                        break;
                    default:
                        long unicode = key.Unicode;
                        if (unicode >= 32 && unicode != 127) {
                            _view.Append((char)unicode);
                        } else {
                            handled = false;
                        }

                        break;
                }
            } else if (code is Key.Enter or Key.KpEnter or Key.Escape) {
                Leave();
            } else {
                handled = false;
            }

            if (_view != null && _canvas != null) {
                _name = _view.Name;
                if (handled && code is not (Key.Enter or Key.KpEnter or Key.Escape)) {
                    _canvas.SetCommands(_view.BuildCommands());
                }
            }

            if (handled) {
                GetViewport()?.SetInputAsHandled();
            }
        }

        void Submit() {
            if (_view == null) {
                return;
            }

            _name = _view.Name;
            if (_controller != null && GodotObject.IsInstanceValid(_controller)) {
                _controller.SubmitPlayerName(_name);
                _debriefing = _controller.Debriefing;
                _awaitingName = _controller.AwaitingPlayerName;
                _rows = LoadRows(_debriefing?.MissionId);
                _pendingRank = _awaitingName
                    ? ClassicResultView.PendingRank(LoadTable(_debriefing?.MissionId), _score)
                    : -1;
            } else {
                // Preview: show the submitted state without touching a save directory.
                _awaitingName = false;
            }

            Rebuild();
        }

        void Leave() {
            MainMenuRequested?.Invoke();
            HideResult();
            try {
                if (SceneChangeOverride != null) {
                    SceneChangeOverride(MainMenuScenePath);
                    return;
                }

                Error error = GetTree().ChangeSceneToFile(MainMenuScenePath);
                if (error != Error.Ok) {
                    GD.PushWarning($"[classic-ui] could not change scene to {MainMenuScenePath}: {error}");
                }
            } catch (Exception e) {
                GD.PushWarning($"[classic-ui] main-menu switch failed: {e.Message}");
            }
        }

        static string[] LoadRows(string? missionId) {
            try {
                return ClassicResultView.FormatRows(LoadTable(missionId));
            } catch (Exception e) {
                GD.PushWarning($"[classic-ui] high-score rows unavailable: {e.Message}");
                return ClassicResultView.FormatRows(HighScoreTable.CreateEmpty());
            }
        }

        static HighScoreTable LoadTable(string? missionId) {
            if (string.IsNullOrWhiteSpace(missionId)) {
                return HighScoreTable.CreateEmpty();
            }

            try {
                var store = new MissionSaveStore(MissionResultStore.ResolveSaveDirectory());
                return store.Load(missionId);
            } catch (Exception) {
                return HighScoreTable.CreateEmpty();
            }
        }
    }
}
