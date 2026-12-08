using System;
using System.Collections.Generic;
using BusDriver.Core.Game;
using BusDriver.Core.Ui.Classic;
using Godot;

namespace BusDriver.UI.Classic {
    public enum ClassicScreenMode {
        MainMenu,
        MissionSelect,
        Options,
        Hud,
        Clock,
        Result,
        Intro,
        Loading,
        MessageBox,
    }

    /// <summary>
    /// Screen factory and navigation for the classic backend (docs/classic-ui-plan.md P4). It owns
    /// the original main menu, the options shell + one page, the intro/loading screens and the
    /// shared quit-confirmation dialog, and translates their data-defined button ids into a small
    /// set of navigation actions.
    ///
    /// <para>No gameplay state lives here: Play/Quit/Options are surfaced through
    /// <see cref="LastAction"/> so the future <c>g_ui_style</c> host can route them through the same
    /// <c>MissionLaunchFlow</c> as the modern UI.</para>
    /// </summary>
    public sealed class ClassicScreenHost {
        readonly ClassicUiTemplateSet _templates;
        readonly ClassicUiTokens _tokens;
        readonly ClassicUiAssets _assets;

        ClassicMainMenuView? _mainMenu;
        ClassicUiDocument? _mainMenuDocument;
        ClassicOptionsView? _options;
        ClassicMissionSelectView? _missionSelect;
        ClassicHudView? _hud;
        ClassicClockView? _clock;
        ClassicResultView? _result;
        ClassicWindowView? _simple;
        ClassicWindowView? _modal;
        string? _modalKind;
        ClassicScreenMode _modeBeforeModal = ClassicScreenMode.MainMenu;
        ClassicWindowView? _simpleBeforeModal;
        string _seenMainAction = string.Empty;
        string _seenSimpleAction = string.Empty;
        bool _mouseSliderDrag;

        public ClassicScreenHost(ClassicUiTemplateSet templates, ClassicUiTokens tokens,
            ClassicUiAssets assets) {
            _templates = templates;
            _tokens = tokens;
            _assets = assets;
            ShowMainMenu();
        }

        public ClassicScreenMode Mode { get; private set; } = ClassicScreenMode.MainMenu;
        public ClassicOptionsPage OptionsPage => _options?.Page ?? ClassicOptionsPage.Display;
        public string LastAction { get; private set; } = string.Empty;
        public bool Dirty { get; private set; } = true;

        public ClassicMainMenuView? MainMenu => _mainMenu;
        public ClassicMissionSelectView? MissionSelect => _missionSelect;
        public ClassicHudView? Hud => _hud;
        public ClassicResultView? Result => _result;
        public ClassicOptionsView? Options => _options;
        public ClassicWindowView? Window => _simple ?? _modal;

        public string ScreenName => Mode switch {
            ClassicScreenMode.MainMenu => "main",
            ClassicScreenMode.MissionSelect => "mission_select",
            ClassicScreenMode.Options => "options:" + OptionsPage.ToString().ToLowerInvariant(),
            ClassicScreenMode.Hud => "hud",
            ClassicScreenMode.Clock => "clock",
            ClassicScreenMode.Result => "result",
            ClassicScreenMode.Intro => "intro",
            ClassicScreenMode.Loading => "loading",
            ClassicScreenMode.MessageBox => "msgbox",
            _ => "main",
        };

        public event Action<string>? ActionInvoked;

        // ---------------------------------------------------------------- navigation

        public void ShowMainMenu() {
            if (_mainMenuDocument == null) {
                _mainMenuDocument = ClassicUiDocument.Load(ClassicUiScreens.MainMenu);
            }

            _mainMenu ??= new ClassicMainMenuView(_mainMenuDocument, _templates, _tokens, _assets);
            _mainMenu.ClearLastAction();
            // Entering the main menu always puts focus back on Play, matching the original menu.
            _mainMenu.FocusAction(ClassicMenuAction.Play);
            _seenMainAction = string.Empty;
            _options = null;
            _missionSelect = null;
            _simple = null;
            Mode = ClassicScreenMode.MainMenu;
            Dirty = true;
        }

        public void ShowMissionSelect() {
            _missionSelect ??= new ClassicMissionSelectView(_templates, _tokens, _assets);
            _missionSelect.Refresh();
            _missionSelect.MissionChosen -= OnMissionChosen;
            _missionSelect.MissionChosen += OnMissionChosen;
            _missionSelect.BackRequested -= OnMissionBack;
            _missionSelect.BackRequested += OnMissionBack;
            Mode = ClassicScreenMode.MissionSelect;
            Dirty = true;
        }

        void OnMissionChosen(BusDriver.Core.Game.MissionCatalogEntry entry) {
            Emit("mission:" + entry.MissionId);
        }

        void OnMissionBack() {
            ShowMainMenu();
        }

        public void ShowHud(BusDriver.UI.Hud.GameHudSnapshot snapshot) {
            _hud ??= new ClassicHudView(_templates, _tokens, _assets);
            _hud.Apply(snapshot);
            Mode = ClassicScreenMode.Hud;
            Dirty = true;
        }

        public void ShowClock(string time) {
            _clock ??= new ClassicClockView(_templates, _tokens, _assets);
            _clock.Time = time;
            Mode = ClassicScreenMode.Clock;
            Dirty = true;
        }

        /// <summary>
        /// Shows the original <c>ghud.sii</c> MissionEnd page (preview/self-test seam). Gameplay uses
        /// <see cref="ClassicResultOverlay"/> so the page survives scene swaps; both drive the same
        /// <see cref="ClassicResultView"/>.
        /// </summary>
        public void ShowResult(RouteDebriefing debriefing, int totalScore, bool awaitingName, int inputRank,
            string[] rows, string? typedName = null) {
            _result ??= new ClassicResultView(_templates, _tokens, _assets);
            _result.Apply(debriefing, totalScore, awaitingName, inputRank, rows, typedName);
            Mode = ClassicScreenMode.Result;
            Dirty = true;
        }

        public void ShowOptions(ClassicOptionsPage page = ClassicOptionsPage.Display) {
            if (_options == null) {
                _options = new ClassicOptionsView(_templates, _tokens, _assets, page);
            } else {
                _options.SetPage(page, focusPage: false);
            }

            Mode = ClassicScreenMode.Options;
            Dirty = true;
        }

        public void NextOptionsPage(int delta) {
            if (_options == null) {
                return;
            }

            ClassicOptionsPage page = ClassicUiScreens.NextPage(_options.Page, delta);
            _options.SetPage(page);
            Dirty = true;
        }

        public void ShowIntro() {
            ClassicUiDocument document = ClassicUiDocument.Load(ClassicUiScreens.Intro);
            ClassicWindowView view = NewWindowView(document);
            // The intro scripts start with a full-screen black fade layer that the runtime animates
            // away. A static preview/capture must hide it or the whole screen is black.
            foreach (ClassicUiEntity entity in document.Units.Values) {
                if (entity.ClassName != "ui::text") {
                    continue;
                }

                // "Fader" is the opaque full-screen copy used by the runtime's fade animation; the
                // "Bcg" group already provides the still. Keep Bcg and hide Fader in static views.
                if (string.Equals(entity.Get("name"), "Fader", StringComparison.OrdinalIgnoreCase)) {
                    view.HiddenNames.Add(entity.UnitName);
                    continue;
                }

                if (!entity.Get("text").Contains("color=FF000000", StringComparison.OrdinalIgnoreCase) ||
                    !entity.TryGetCoords(out ClassicUiRect area)) {
                    continue;
                }

                if (area.Width >= ClassicWindowCanvas.CanvasWidth - 2f &&
                    area.Height >= ClassicWindowCanvas.CanvasHeight - 2f) {
                    view.HiddenNames.Add(entity.UnitName);
                }
            }

            _simple = view;
            _seenSimpleAction = string.Empty;
            _modal = null;
            Mode = ClassicScreenMode.Intro;
            Dirty = true;
        }

        public void ShowLoading() => ShowSimple(ClassicUiScreens.Loading, ClassicScreenMode.Loading);

        /// <summary>
        /// Opens the shared quit-confirmation dialog over the current screen. The dialog's two
        /// buttons are the original <c>ui_kbd_button</c> units with ids 310 (yes) and 320 (no).
        /// </summary>
        public void ShowQuitConfirm() {
            if (_modal != null) {
                return;
            }

            _modal = NewWindowView(ClassicUiScreens.SharedMenu);
            _modalKind = "quit";
            Dirty = true;
        }

        /// <summary>
        /// Opens the original message-box script with supplied text. The script has three button
        /// slots (ids 10/20/30); empty labels hide that action by leaving the button text empty.
        /// </summary>
        public void ShowMessageBox(string title, string body, string yes = "Yes", string no = "No",
            string? third = null) {
            ClassicUiDocument document = ClassicUiDocument.Load(ClassicUiScreens.MessageBox);
            var view = new ClassicWindowView(new[] { document }, _templates, _tokens, _assets) {
                ValueOverride = entity => entity.GetInt("id", 0) switch {
                    100 => title,
                    110 => body,
                    10 => yes,
                    20 => no,
                    30 => third,
                    _ => null,
                },
            };
            _modeBeforeModal = Mode;
            _simpleBeforeModal = _simple;
            _modal = view;
            _modalKind = "message";
            _simple = null;
            Mode = ClassicScreenMode.MessageBox;
            Dirty = true;
        }

        public void CloseModal() {
            bool wasMessageBox = Mode == ClassicScreenMode.MessageBox;
            _modal = null;
            _modalKind = null;
            if (wasMessageBox) {
                Mode = _modeBeforeModal;
                _simple = _simpleBeforeModal;
                _simpleBeforeModal = null;
            }

            Dirty = true;
        }

        // ---------------------------------------------------------------- rendering

        /// <summary>Advances screen-local UI tweens; returns true when a redraw is needed.</summary>
        public bool Tick(float delta) {
            if (Mode == ClassicScreenMode.MissionSelect && _missionSelect != null) {
                return _missionSelect.Tick(delta);
            }

            return false;
        }

        public List<ClassicDrawCommand> BuildCommands() {
            var commands = new List<ClassicDrawCommand>();
            switch (Mode) {
                case ClassicScreenMode.MainMenu:
                    if (_mainMenu != null) {
                        commands.AddRange(_mainMenu.BuildCommands());
                    }

                    break;
                case ClassicScreenMode.MissionSelect:
                    if (_missionSelect != null) {
                        commands.AddRange(_missionSelect.BuildCommands());
                    }

                    break;
                case ClassicScreenMode.Hud:
                    if (_hud != null) {
                        commands.AddRange(_hud.BuildCommands());
                    }

                    break;
                case ClassicScreenMode.Clock:
                    if (_clock != null) {
                        commands.AddRange(_clock.BuildCommands());
                    }

                    break;
                case ClassicScreenMode.Result:
                    if (_result != null) {
                        commands.AddRange(_result.BuildCommands());
                    }

                    break;
                case ClassicScreenMode.Options:
                    if (_options != null) {
                        commands.AddRange(_options.BuildCommands());
                    }

                    break;
                case ClassicScreenMode.Intro:
                case ClassicScreenMode.Loading:
                case ClassicScreenMode.MessageBox:
                    if (_simple != null) {
                        commands.AddRange(_simple.BuildCommands());
                    }

                    break;
            }

            if (_modal != null) {
                commands.AddRange(_modal.BuildCommands());
            }

            Dirty = false;
            return commands;
        }

        // ---------------------------------------------------------------- input

        public bool HandleKey(Key key, bool shift) {
            if (_modal != null) {
                return HandleModalKey(key, shift);
            }

            switch (Mode) {
                case ClassicScreenMode.MainMenu:
                    return HandleMainKey(key, shift);
                case ClassicScreenMode.MissionSelect:
                    return _missionSelect?.HandleKey(key, shift) == true;
                case ClassicScreenMode.Hud:
                case ClassicScreenMode.Clock:
                case ClassicScreenMode.Result:
                    return false;
                case ClassicScreenMode.Options:
                    return HandleOptionsKey(key, shift);
                default:
                    return HandleSimpleKey(key);
            }
        }

        public bool HandleMouseMove(Vector2 position) {
            if (_modal != null) {
                return _modal.HandleMouseMove(position);
            }

            switch (Mode) {
                case ClassicScreenMode.MainMenu:
                    return _mainMenu?.HandleMouseMove(position) == true;
                case ClassicScreenMode.MissionSelect:
                    return _missionSelect?.HandleMouseMove(position) == true;
                case ClassicScreenMode.Hud:
                case ClassicScreenMode.Clock:
                case ClassicScreenMode.Result:
                    return false;
                case ClassicScreenMode.Options:
                    return _options?.HandleMouseMove(position) == true;
                default:
                    return _simple?.HandleMouseMove(position) == true;
            }
        }

        public bool HandleMouseButton(bool down, Vector2 position) {
            if (_modal != null) {
                bool handled = _modal.HandleMouseButton(down, position);
                if (!down) {
                    ProcessModalAction();
                }

                return handled;
            }

            switch (Mode) {
                case ClassicScreenMode.MainMenu:
                    if (_mainMenu == null) {
                        return false;
                    }

                    bool mainHandled = _mainMenu.HandleMouseButton(down, position);
                    if (!down) {
                        ProcessMainAction();
                    }

                    return mainHandled;
                case ClassicScreenMode.MissionSelect:
                    return _missionSelect?.HandleMouseButton(down, position) == true;
                case ClassicScreenMode.Hud:
                case ClassicScreenMode.Clock:
                case ClassicScreenMode.Result:
                    return false;
                case ClassicScreenMode.Options:
                    if (_options == null) {
                        return false;
                    }

                    bool optionHandled = _options.HandleMouseButton(down, position);
                    _mouseSliderDrag = down && optionHandled;
                    if (!down) {
                        ProcessOptionsAction();
                    }

                    return optionHandled;
                default:
                    return _simple?.HandleMouseButton(down, position) == true;
            }
        }

        public bool HandleMouseDrag(Vector2 position) {
            if (Mode == ClassicScreenMode.MissionSelect && _missionSelect != null) {
                return _missionSelect.HandleMouseDrag(position);
            }

            if (!_mouseSliderDrag || Mode != ClassicScreenMode.Options || _options == null) {
                return false;
            }

            return _options.HandleMouseDrag(position);
        }

        bool HandleMainKey(Key key, bool shift) {
            if (_mainMenu == null) {
                return false;
            }

            // The About/Credits modal in the main-menu view owns Escape while it is open.
            if (key == Key.Escape && !_mainMenu.CreditsVisible) {
                ShowQuitConfirm();
                return true;
            }

            bool handled = _mainMenu.HandleKey(key, shift);
            ProcessMainAction();
            return handled;
        }

        bool HandleOptionsKey(Key key, bool shift) {
            if (_options == null) {
                return false;
            }

            bool handled = _options.HandleKey(key, shift);
            ProcessOptionsAction();
            return handled;
        }

        bool HandleSimpleKey(Key key) {
            if (key is not (Key.Escape or Key.Enter or Key.KpEnter or Key.Space)) {
                return false;
            }

            if (Mode == ClassicScreenMode.MessageBox) {
                CloseModal();
                return true;
            }

            if (_simple == null) {
                return false;
            }

            bool handled = _simple.HandleKey(key, false);
            if (_simple.LastAction.Length > 0 && _simple.LastAction != _seenSimpleAction) {
                _seenSimpleAction = _simple.LastAction;
                Emit("screen:" + _simple.LastAction);
            }

            return handled;
        }

        bool HandleModalKey(Key key, bool shift) {
            if (_modal == null) {
                return false;
            }

            if (key == Key.Escape) {
                CloseModal();
                return true;
            }

            bool handled = _modal.HandleKey(key, shift);
            ProcessModalAction();
            return handled;
        }

        void ProcessMainAction() {
            if (_mainMenu == null || _mainMenu.LastAction == _seenMainAction) {
                return;
            }

            _seenMainAction = _mainMenu.LastAction;
            _mainMenu.ClearLastAction();
            switch (_seenMainAction) {
                case "options":
                    ShowOptions();
                    break;
                case "quit":
                    ShowQuitConfirm();
                    break;
                case "play":
                    ShowMissionSelect();
                    break;
                case "about":
                    // The main-menu view already shows the Credits group; no host action.
                    break;
            }

            _seenMainAction = string.Empty;
        }

        void ProcessOptionsAction() {
            if (_options == null) {
                return;
            }

            switch (_options.LastAction) {
                case "back":
                    ShowMainMenu();
                    break;
                case "start":
                    Emit("play");
                    ShowMainMenu();
                    break;
                case "apply":
                    Emit("options_apply");
                    break;
            }
        }

        void ProcessModalAction() {
            if (_modal == null) {
                return;
            }

            if (_modalKind == "quit") {
                string action = _modal.LastAction;
                if (action == "310") {
                    CloseModal();
                    Emit("quit");
                } else if (action == "320") {
                    CloseModal();
                }
            } else if (_modalKind == "message") {
                string action = _modal.LastAction;
                if (action.Length > 0) {
                    CloseModal();
                    Emit("msgbox:" + action);
                }
            }
        }

        void ShowSimple(string path, ClassicScreenMode mode) {
            _simple = NewWindowView(path);
            _seenSimpleAction = string.Empty;
            _modal = null;
            Mode = mode;
            Dirty = true;
        }

        ClassicWindowView NewWindowView(string path) =>
            NewWindowView(ClassicUiDocument.Load(path));

        ClassicWindowView NewWindowView(ClassicUiDocument document) =>
            new(new[] { document }, _templates, _tokens, _assets);

        void Emit(string action) {
            LastAction = action;
            ActionInvoked?.Invoke(action);
        }
    }
}
