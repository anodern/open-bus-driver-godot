using System;
using BusDriver.Core.Game;
using BusDriver.Core.Terminal;
using BusDriver.Core.Ui.Classic;
using BusDriver.Game;
using Godot;

namespace BusDriver.UI.Classic {
    /// <summary>
    /// Router screen that hosts the classic data-driven menu stack when <c>g_ui_style=classic</c>.
    /// It is a thin Godot shell around <see cref="ClassicScreenHost"/>: no gameplay logic lives here,
    /// and mission launches go through the same <see cref="MissionLaunchFlow"/> as the modern UI.
    /// </summary>
    public sealed partial class ClassicUiScreen : UiScreen {
        public const string ScreenKey = "classic";

        ClassicUiAssets? _assets;
        ClassicScreenHost? _host;
        ClassicWindowCanvas? _canvas;
        bool _built;

        public override string ScreenName => ScreenKey;

        public override void BuildUi() {
            if (_built) {
                return;
            }

            _built = true;
            SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
            // The classic canvas draws everything itself; it has no child widgets that need the
            // GUI mouse. Keep the screen as the mouse target so hover focus works in _GuiInput.
            MouseFilter = MouseFilterEnum.Stop;
            _assets = new ClassicUiAssets();
            var templates = ClassicUiTemplateSet.LoadDefaults();
            var tokens = new ClassicUiTokens(UiL10n.Locale);
            _host = new ClassicScreenHost(templates, tokens, _assets);
            _host.ActionInvoked += OnAction;

            _canvas = new ClassicWindowCanvas {
                Name = "ClassicCanvas",
                Assets = _assets,
                // Original behaviour: the menu window has no full-screen fill, the live 3D menu
                // scene shows through. Without the background layer keep the opaque fallback.
                Background = UiRoot.Instance?.MenuBackground != null
                    ? new Color(0f, 0f, 0f, 0f)
                    : new Color(0.07f, 0.08f, 0.10f, 1f),
                MouseFilter = MouseFilterEnum.Ignore,
            };
            _canvas.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
            AddChild(_canvas);
            _canvas.SetCommands(_host.BuildCommands());
            SetProcess(true);
            GD.Print($"[classic-ui] classic menu screen ready (screen={_host.ScreenName})");
        }

        public override void _Process(double delta) {
            if (_host == null || _canvas == null) {
                return;
            }

            if (_host.Tick((float)delta)) {
                _canvas.SetCommands(_host.BuildCommands());
            }
        }

        public override void OnShow() {
            if (_host == null) {
                return;
            }

            // Re-showing the classic root screen starts on the main menu with Play focused.
            _host.ShowMainMenu();
            _canvas?.SetCommands(_host.BuildCommands());
        }

        public override void _UnhandledInput(InputEvent @event) {
            if (_host == null || DebugConsole.Instance?.IsOpen == true) {
                return;
            }

            if (@event is not InputEventKey key || !key.Pressed || key.Echo) {
                return;
            }

            Key code = key.Keycode != Key.None ? key.Keycode : key.PhysicalKeycode;
            if (!_host.HandleKey(code, key.ShiftPressed)) {
                return;
            }

            _canvas?.SetCommands(_host.BuildCommands());
            GetViewport().SetInputAsHandled();
        }

        public override void _GuiInput(InputEvent @event) {
            if (_host == null || DebugConsole.Instance?.IsOpen == true) {
                return;
            }

            bool handled;
            if (@event is InputEventMouseMotion motion) {
                handled = _host.HandleMouseMove(Virtual(motion.Position));
            } else if (@event is InputEventMouseButton button && button.ButtonIndex == MouseButton.Left) {
                handled = _host.HandleMouseButton(button.Pressed, Virtual(button.Position));
            } else {
                return;
            }

            if (!handled) {
                return;
            }

            _canvas?.SetCommands(_host.BuildCommands());
            AcceptEvent();
        }

        Vector2 Virtual(Vector2 position) {
            Vector2 viewport = GetViewportRect().Size;
            if (viewport.X <= 0 || viewport.Y <= 0) {
                return Vector2.Zero;
            }

            return new Vector2(position.X / viewport.X * ClassicWindowCanvas.CanvasWidth,
                position.Y / viewport.Y * ClassicWindowCanvas.CanvasHeight);
        }

        void OnAction(string action) {
            if (action.StartsWith("mission:", StringComparison.Ordinal)) {
                string id = action["mission:".Length..];
                try {
                    MissionCatalog catalog = MissionCatalogLoader.LoadCatalog();
                    MissionCatalogEntry entry = MissionCatalogLoader.FindEntry(catalog, id);
                    if (!MissionLaunchFlow.Launch(entry)) {
                        GD.PushWarning($"[classic-ui] mission '{id}' could not be launched");
                    }
                } catch (Exception e) {
                    GD.PushWarning($"[classic-ui] mission '{id}' launch failed: {e.Message}");
                }

                return;
            }

            if (action == "quit") {
                GetTree().Quit();
            }
        }
    }
}
