using System;
using System.Collections.Generic;
using System.Linq;
using BusDriver.Core.Ui.Classic;
using Godot;

namespace BusDriver.UI.Classic {
    /// <summary>
    /// The original options screen: the shared <c>options_menu.sii</c> shell (back/start buttons and
    /// the four tab buttons) rendered together with one page script from <c>/ui/options/</c>.
    /// Values are bound to the ported console variables by <see cref="ClassicOptionsSettings"/>.
    ///
    /// <para>Layout is entirely data-driven; this class only maps tab names to pages and row ids to
    /// settings. Changing a page rebuilds the composed view but keeps the same shell document so the
    /// original positions never drift.</para>
    /// </summary>
    public sealed class ClassicOptionsView {
        readonly ClassicUiTemplateSet _templates;
        readonly ClassicUiTokens _tokens;
        readonly ClassicUiAssets _assets;
        readonly ClassicOptionsSettings _settings;
        readonly List<ClassicUiDocument> _pages = new();
        readonly Dictionary<string, string> _bindingOverrides = new(StringComparer.Ordinal);

        // The original controls page has 13 unlabeled rows; the window handler filled them from its
        // own action table. Classic mode uses the ported input actions so the rows are at least
        // readable; binding edits remain read-only until the rebinding UI lands.
        static readonly (string Action, string Key, string Fallback)[] KeyboardActions = {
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
        };

        ClassicUiDocument _shell;
        ClassicUiDocument _pageDocument;
        ClassicWindowView _view;

        public ClassicOptionsView(ClassicUiTemplateSet templates, ClassicUiTokens tokens,
            ClassicUiAssets assets, ClassicOptionsPage page = ClassicOptionsPage.Display) {
            _templates = templates;
            _tokens = tokens;
            _assets = assets;
            _settings = new ClassicOptionsSettings { Page = page };
            Page = page;
            _shell = ClassicUiDocument.Load(ClassicUiScreens.OptionsShell);
            _pageDocument = ClassicUiDocument.Load(ClassicUiScreens.PathOf(page));
            _pages.Add(_pageDocument);
            _view = BuildView();
        }

        public ClassicOptionsPage Page { get; private set; }
        public ClassicOptionsSettings Settings => _settings;
        public ClassicWindowView View => _view;
        public bool Dirty => _view.Dirty || _settings.Changed;
        public string LastAction { get; private set; } = string.Empty;

        public event Action<string>? ActionInvoked;

        public List<ClassicDrawCommand> BuildCommands() => _view.BuildCommands();

        public void SetPage(ClassicOptionsPage page, bool focusPage = true) {
            if (page == Page && _view != null) {
                return;
            }

            Page = page;
            _pageDocument = GetPageDocument(page);
            _settings.Page = page;
            _view = BuildView();
            if (focusPage) {
                FocusFirstPageControl();
            }

            LastAction = "page:" + page.ToString().ToLowerInvariant();
        }

        public bool HandleKey(Key key, bool shift) => _view.HandleKey(key, shift);

        public bool HandleMouseMove(Vector2 position) => _view.HandleMouseMove(position);

        public bool HandleMouseButton(bool down, Vector2 position) => _view.HandleMouseButton(down, position);

        public bool HandleMouseDrag(Vector2 position) => _view.HandleMouseDrag(position);

        public bool FocusUnit(string unitName) => _view.FocusUnit(unitName);

        /// <summary>Finds a page entity by its original id (used by self-tests and adapters).</summary>
        public ClassicUiEntity? FindPageEntity(int id, string? className = null) {
            foreach (ClassicUiEntity entity in _pageDocument.Units.Values) {
                if (entity.GetInt("id", 0) == id &&
                    (className == null || string.Equals(entity.ClassName, className, StringComparison.Ordinal))) {
                    return entity;
                }
            }

            return null;
        }

        public void FocusFirstPageControl() {
            foreach (ClassicControl control in _view.ControlsOf(_pageDocument).OrderBy(c => c.Id)) {
                if (control.Focusable && _view.FocusUnit(control.Entity.UnitName)) {
                    return;
                }
            }
        }

        ClassicUiDocument GetPageDocument(ClassicOptionsPage page) {
            foreach (ClassicUiDocument cached in _pages) {
                // The page scripts are small; reloading after a page switch would also reset any
                // document-level edits. Keep one instance per page and reuse it.
                string path = page switch {
                    ClassicOptionsPage.Display => "/ui/options/display_menu.sii",
                    ClassicOptionsPage.Keyboard => "/ui/options/controls_kbd_menu.sii",
                    ClassicOptionsPage.Controller => "/ui/options/controls_joy_menu.sii",
                    ClassicOptionsPage.Audio => "/ui/options/audio_menu.sii",
                    ClassicOptionsPage.Gameplay => "/ui/options/gameplay_menu.sii",
                    _ => "/ui/options/display_menu.sii",
                };
                if (string.Equals(cached.SourceName, path, StringComparison.OrdinalIgnoreCase)) {
                    return cached;
                }
            }

            ClassicUiDocument document = ClassicUiDocument.Load(ClassicUiScreens.PathOf(page));
            _pages.Add(document);
            return document;
        }

        void BuildBindingOverrides() {
            _bindingOverrides.Clear();
            if (Page != ClassicOptionsPage.Keyboard) {
                return;
            }

            List<ClassicUiEntity> labels = _pageDocument.Units.Values
                .Where(entity => entity.ClassName == "ui::text_common" &&
                                 entity.Parent?.Get("name") == "Labels" && entity.TryGetCoords(out _))
                .OrderByDescending(entity => entity.GetFloat("coords_t"))
                .ThenBy(entity => entity.GetFloat("coords_l"))
                .ToList();
            List<ClassicUiEntity> buttons = _pageDocument.Units.Values
                .Where(entity => entity.ClassName == "ui_kbd_button" &&
                                 entity.Parent?.Get("name") == "Buttons" && entity.TryGetCoords(out _))
                .OrderByDescending(entity => entity.GetFloat("coords_t"))
                .ThenBy(entity => entity.GetFloat("coords_l"))
                .ToList();
            if (labels.Count != KeyboardActions.Length || buttons.Count < KeyboardActions.Length * 2) {
                return;
            }

            for (int row = 0; row < KeyboardActions.Length; row++) {
                (string action, string key, string fallback) = KeyboardActions[row];
                _bindingOverrides[labels[row].UnitName] = UiL10n.Tr(key, fallback);
                _bindingOverrides[buttons[row * 2].UnitName] = KeyLabel(action, 0);
                _bindingOverrides[buttons[row * 2 + 1].UnitName] = KeyLabel(action, 1);
            }
        }

        static string KeyLabel(string action, int slot) {
            int seen = 0;
            foreach (InputEvent @event in InputMap.ActionGetEvents(action)) {
                if (@event is not InputEventKey key) {
                    continue;
                }

                if (seen++ != slot) {
                    continue;
                }

                Key code = key.PhysicalKeycode != Key.None ? key.PhysicalKeycode : key.Keycode;
                return OS.GetKeycodeString(code);
            }

            return string.Empty;
        }

        ClassicWindowView BuildView() {
            // Render the page first and the shell last: the original options screen keeps the
            // shell's tab row and top buttons above the page panel (the page's hidden Apply
            // button ends up behind the tabs).
            // Page scripts and the shell both use .entityN unit names, so membership must be by
            // entity reference. Only page entities are value rows; the shell's tab buttons also
            // use ids 100/110/120/130 and must keep their token labels.
            var pageEntities = new HashSet<ClassicUiEntity>(_pageDocument.Units.Values);
            BuildBindingOverrides();
            var view = new ClassicWindowView(new[] { _pageDocument, _shell }, _templates, _tokens, _assets) {
                ValueOverride = entity => {
                    if (_bindingOverrides.TryGetValue(entity.UnitName, out string? binding)) {
                        return binding;
                    }

                    return pageEntities.Contains(entity) ? _settings.TextFor(entity) : null;
                },
            };
            foreach (ClassicControl control in view.Controls) {
                control.Selected = string.Equals(control.Name, Page.ToString(), StringComparison.OrdinalIgnoreCase);
            }

            ClassicUiEntity? apply = FindPageEntity(1000);
            if (apply != null) {
                view.HiddenEntities.Add(apply);
            }

            view.Activated += OnActivated;
            view.SliderDragged += OnSliderDragged;
            view.BackRequested += OnBackRequested;
            foreach (ClassicControl control in view.Controls) {
                if (control.IsSlider) {
                    control.SliderFraction = _settings.SliderFraction(control.Id);
                }
            }

            return view;
        }

        void OnSliderDragged(ClassicControl control, float fraction) {
            if (Page != ClassicOptionsPage.Gameplay || control.Id != 530) {
                return;
            }

            control.SliderFraction = fraction;
            if (_settings.DragSlider(control.Id, fraction)) {
                _view.Invalidate();
            }
        }

        void OnBackRequested() {
            _settings.Apply();
            LastAction = "back";
            ActionInvoked?.Invoke(LastAction);
        }

        void OnActivated(ClassicControl control) {
            string name = control.Name;
            if (ClassicUiScreens.TryParsePage(name, out ClassicOptionsPage page)) {
                SetPage(page);
                return;
            }

            if (string.Equals(name, "Quit", StringComparison.OrdinalIgnoreCase) || control.Id == 200) {
                _settings.Apply();
                LastAction = "back";
                ActionInvoked?.Invoke(LastAction);
                return;
            }

            if (string.Equals(name, "Play", StringComparison.OrdinalIgnoreCase) || control.Id == 210) {
                _settings.Apply();
                LastAction = "start";
                ActionInvoked?.Invoke(LastAction);
                return;
            }

            if (control.Id == 1000) {
                _settings.Apply();
                LastAction = "apply";
                ActionInvoked?.Invoke(LastAction);
                return;
            }

            int delta = name.Contains("Left", StringComparison.OrdinalIgnoreCase) ? -1 : 1;
            if (_settings.Activate(control.Id, delta)) {
                _view.Invalidate();
                LastAction = "change:" + control.Id;
                ActionInvoked?.Invoke(LastAction);
            }
        }

    }
}
