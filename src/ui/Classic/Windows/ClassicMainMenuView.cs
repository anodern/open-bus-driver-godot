using System;
using System.Collections.Generic;
using System.Linq;
using BusDriver.Core.Ui.Classic;
using Godot;

namespace BusDriver.UI.Classic {
    /// <summary>
    /// Controller + renderer for the classic main menu. It owns the original window tree, collects
    /// the four menu buttons, keeps focus/pressed state and produces the flat draw list used by
    /// <see cref="ClassicWindowCanvas"/>.
    ///
    /// <para>P3 scope: keyboard (arrows/Tab/Enter/Esc) and mouse focus/press; the About button opens
    /// the originally-hidden Credits group as a modal layer. Play/Options only record an action for
    /// the preview scene; wiring them to the game router comes with the screen factory in P4.</para>
    /// </summary>
    public sealed class ClassicMainMenuView {
        static readonly HashSet<string> HiddenNames = new(StringComparer.OrdinalIgnoreCase) {
            // The banner shadow is a set of 8 repeating h01 strips. The DDS path used by the world
            // decodes those alpha-only strips as white, painting bright lines over the logo; the
            // original shadow is a subtle dark inset and is not needed for the menu slice.
            "Shadow",
        };

        readonly ClassicUiDocument _document;
        readonly ClassicUiTemplateSet _templates;
        readonly ClassicUiTokens _tokens;
        readonly ClassicUiAssets _assets;
        readonly List<ClassicMenuButton> _buttons = new();
        readonly Dictionary<string, ClassicMenuButton> _buttonsByUnit = new(StringComparer.Ordinal);

        public ClassicMainMenuView(ClassicUiDocument document, ClassicUiTemplateSet templates,
            ClassicUiTokens tokens, ClassicUiAssets assets) {
            _document = document;
            _templates = templates;
            _tokens = tokens;
            _assets = assets;

            ClassicUiEntity? window = document.Windows.FirstOrDefault();
            if (window != null) {
                CollectButtons(window);
            }

            _buttons.Sort((a, b) => a.Id.CompareTo(b.Id));
            FocusIndex = IndexOfAction(ClassicMenuAction.Play);
            if (FocusIndex < 0 && _buttons.Count > 0) {
                FocusIndex = 0;
            }

            RefreshStates();
        }

        public IReadOnlyList<ClassicMenuButton> Buttons => _buttons;
        public int FocusIndex { get; private set; } = -1;
        public int PressedIndex { get; private set; } = -1;
        public bool CreditsVisible { get; private set; }
        public string LastAction { get; private set; } = string.Empty;

        /// <summary>Consumes the last semantic action so the host can react to repeated clicks.</summary>
        public void ClearLastAction() => LastAction = string.Empty;

        /// <summary>Set whenever focus/press/visibility changed and the draw list must be rebuilt.</summary>
        public bool Dirty { get; private set; } = true;

        public ClassicMenuButton? FocusedButton =>
            FocusIndex >= 0 && FocusIndex < _buttons.Count ? _buttons[FocusIndex] : null;

        public List<ClassicDrawCommand> BuildCommands() {
            var commands = new List<ClassicDrawCommand>();
            ClassicUiEntity? window = _document.Windows.FirstOrDefault();
            if (window == null) {
                return commands;
            }

            Walk(window, commands, skipCredits: true);

            if (CreditsVisible) {
                ClassicUiEntity? credits = FindByName(window, "Credits");
                if (credits != null) {
                    Walk(credits, commands, skipCredits: false);
                }
            }

            Dirty = false;
            return commands;
        }

        // ---------------------------------------------------------------- input

        public bool HandleKey(Key key, bool shift) {
            if (CreditsVisible) {
                if (key == Key.Escape) {
                    CreditsVisible = false;
                    RefreshStates();
                    return true;
                }

                return false;
            }

            switch (key) {
                case Key.Tab:
                    MoveFocusLinear(shift ? -1 : 1);
                    return true;
                case Key.Up:
                    MoveFocusDirectional(0, 1);
                    return true;
                case Key.Down:
                    MoveFocusDirectional(0, -1);
                    return true;
                case Key.Left:
                    MoveFocusDirectional(-1, 0);
                    return true;
                case Key.Right:
                    MoveFocusDirectional(1, 0);
                    return true;
                case Key.Enter:
                case Key.KpEnter:
                case Key.Space:
                    ActivateFocused();
                    return true;
                case Key.Escape:
                    return false;
                default:
                    return false;
            }
        }

        public bool HandleMouseMove(Vector2 virtualPosition) {
            if (CreditsVisible) {
                return false;
            }

            int hit = HitTest(virtualPosition);
            if (hit < 0 || hit == FocusIndex) {
                return false;
            }

            FocusIndex = hit;
            RefreshStates();
            return true;
        }

        public bool HandleMouseButton(bool down, Vector2 virtualPosition) {
            if (CreditsVisible) {
                if (down) {
                    return false;
                }

                return true;
            }

            int hit = HitTest(virtualPosition);
            if (down) {
                if (hit < 0) {
                    return false;
                }

                PressedIndex = hit;
                FocusIndex = hit;
                RefreshStates();
                return true;
            }

            if (PressedIndex < 0) {
                return false;
            }

            int pressed = PressedIndex;
            PressedIndex = -1;
            if (hit == pressed) {
                Activate(pressed);
            } else {
                RefreshStates();
            }

            return true;
        }

        public void ActivateFocused() => Activate(FocusIndex);

        /// <summary>Opens the Credits group directly (dev capture/self-test).</summary>
        public void ShowCredits() {
            CreditsVisible = true;
            RefreshStates();
        }

        /// <summary>Focuses a semantic button (dev capture). Returns false when it is absent.</summary>
        public bool FocusAction(ClassicMenuAction action) {
            int index = IndexOfAction(action);
            if (index < 0) {
                return false;
            }

            FocusIndex = index;
            RefreshStates();
            return true;
        }

        // ---------------------------------------------------------------- state

        void Activate(int index) {
            if (index < 0 || index >= _buttons.Count || _buttons[index].State == ClassicButtonState.Disabled) {
                RefreshStates();
                return;
            }

            ClassicMenuButton button = _buttons[index];
            switch (button.Action) {
                case ClassicMenuAction.About:
                    CreditsVisible = true;
                    LastAction = "about";
                    break;
                case ClassicMenuAction.Play:
                    LastAction = "play";
                    break;
                case ClassicMenuAction.Options:
                    LastAction = "options";
                    break;
                case ClassicMenuAction.Quit:
                    LastAction = "quit";
                    break;
                default:
                    LastAction = "unknown:" + button.Id;
                    break;
            }

            RefreshStates();
        }

        void MoveFocusLinear(int delta) {
            if (_buttons.Count == 0) {
                return;
            }

            int index = FocusIndex < 0 ? 0 : (FocusIndex + delta + _buttons.Count) % _buttons.Count;
            FocusIndex = index;
            RefreshStates();
        }

        void MoveFocusDirectional(int dx, int dy) {
            if (_buttons.Count == 0) {
                return;
            }

            // The original menu is a 2x2 grid plus the banner detector. Within the four buttons,
            // left/right join the top pair and up/down join both columns; edges don't wrap.
            ClassicMenuAction current = FocusedButton?.Action ?? ClassicMenuAction.None;
            ClassicMenuAction target = current switch {
                ClassicMenuAction.Play when dx < 0 => ClassicMenuAction.Quit,
                ClassicMenuAction.Quit when dx > 0 => ClassicMenuAction.Play,
                ClassicMenuAction.Play when dy < 0 => ClassicMenuAction.Options,
                ClassicMenuAction.Options when dy > 0 => ClassicMenuAction.Play,
                ClassicMenuAction.Quit when dy < 0 => ClassicMenuAction.About,
                ClassicMenuAction.About when dy > 0 => ClassicMenuAction.Quit,
                _ => current,
            };

            if (target == current) {
                return;
            }

            int index = IndexOfAction(target);
            if (index < 0) {
                return;
            }

            FocusIndex = index;
            RefreshStates();
        }

        void RefreshStates() {
            for (int i = 0; i < _buttons.Count; i++) {
                ClassicMenuButton button = _buttons[i];
                button.State = CreditsVisible
                    ? ClassicButtonState.Disabled
                    : i == PressedIndex
                        ? ClassicButtonState.Pressed
                        : i == FocusIndex
                            ? ClassicButtonState.Focused
                            : ClassicButtonState.Normal;
            }

            Dirty = true;
        }

        int IndexOfAction(ClassicMenuAction action) {
            for (int i = 0; i < _buttons.Count; i++) {
                if (_buttons[i].Action == action) {
                    return i;
                }
            }

            return -1;
        }

        int HitTest(Vector2 point) {
            for (int i = 0; i < _buttons.Count; i++) {
                ClassicMenuButton button = _buttons[i];
                float top = ClassicWindowCanvas.CanvasHeight - button.Area.Top;
                if (point.X >= button.Area.Left && point.X <= button.Area.Right &&
                    point.Y >= top && point.Y <= top + button.Area.Height) {
                    return i;
                }
            }

            return -1;
        }

        // ---------------------------------------------------------------- collection

        void CollectButtons(ClassicUiEntity entity) {
            if (entity.ClassName.Contains("button", StringComparison.Ordinal) &&
                entity.TryGetCoords(out ClassicUiRect area)) {
                string name = entity.Get("name");
                int id = entity.GetInt("id", 0);
                ClassicMenuAction action = ActionFor(name, id);
                // The banner also declares a full-size "Detector" button (id 1100) with no look or
                // value; it is a hit area, not a menu entry, and must not join the focus ring.
                if (action != ClassicMenuAction.None) {
                    var button = new ClassicMenuButton(name, id, area, action);
                    _buttons.Add(button);
                    _buttonsByUnit[entity.UnitName] = button;
                }
            }

            foreach (ClassicUiEntity child in entity.Children) {
                CollectButtons(child);
            }
        }

        static ClassicMenuAction ActionFor(string name, int id) {
            if (id == 100 || name.Equals("Play", StringComparison.OrdinalIgnoreCase)) {
                return ClassicMenuAction.Play;
            }

            if (id == 110 || name.Equals("Options", StringComparison.OrdinalIgnoreCase)) {
                return ClassicMenuAction.Options;
            }

            if (id == 120 || name.Equals("Quit", StringComparison.OrdinalIgnoreCase)) {
                return ClassicMenuAction.Quit;
            }

            if (id == 130 || name.Equals("About", StringComparison.OrdinalIgnoreCase)) {
                return ClassicMenuAction.About;
            }

            return ClassicMenuAction.None;
        }

        static ClassicUiEntity? FindByName(ClassicUiEntity entity, string name) {
            if (string.Equals(entity.Get("name"), name, StringComparison.OrdinalIgnoreCase)) {
                return entity;
            }

            foreach (ClassicUiEntity child in entity.Children) {
                ClassicUiEntity? found = FindByName(child, name);
                if (found != null) {
                    return found;
                }
            }

            return null;
        }

        // ---------------------------------------------------------------- rendering

        void Walk(ClassicUiEntity entity, List<ClassicDrawCommand> commands, bool skipCredits) {
            if (HiddenNames.Contains(entity.Get("name"))) {
                return;
            }

            if (skipCredits && string.Equals(entity.Get("name"), "Credits", StringComparison.OrdinalIgnoreCase)) {
                return;
            }

            string className = entity.ClassName;
            if (className == "ui::window" || className == "ui::group") {
                foreach (ClassicUiEntity child in SortByLayer(entity.Children)) {
                    Walk(child, commands, skipCredits);
                }

                return;
            }

            if (className == "ui::portal" || className == "ui::frame_common") {
                return;
            }

            ClassicUiRect area = ResolveArea(entity);
            if (className == "ui::text") {
                string pml = _tokens.Resolve(entity.Get("text"));
                if (pml.Length > 0) {
                    AddLayout(commands, pml, area);
                }

                return;
            }

            if (className.Contains("button", StringComparison.Ordinal)) {
                AddButton(commands, entity, area);
                return;
            }

            if (className == "ui::text_common" || className == "ui::inputline_common") {
                AddTextCommon(commands, entity, area);
            }
        }

        void AddTextCommon(List<ClassicDrawCommand> commands, ClassicUiEntity entity, ClassicUiRect area) {
            string look = entity.Get("look_template");
            ClassicUiTemplate? template = _templates.Get(look);
            string? pml = null;
            if (template != null && template.Has("text")) {
                string value = _tokens.Resolve(entity.Get("value"));
                IReadOnlyList<string> args = ClassicUiValue.SplitArgs(value);
                pml = _tokens.Resolve(ClassicUiText.ApplyTemplate(template.Get("text"), args));
            }

            if (string.IsNullOrEmpty(pml)) {
                pml = _tokens.Resolve(entity.Get("value"));
            }

            if (!string.IsNullOrEmpty(pml)) {
                AddLayout(commands, pml, area);
            }
        }

        void AddButton(List<ClassicDrawCommand> commands, ClassicUiEntity entity, ClassicUiRect area) {
            if (!_buttonsByUnit.TryGetValue(entity.UnitName, out ClassicMenuButton? button)) {
                return;
            }

            ClassicUiTemplate? template = _templates.Get(entity.Get("look_template"));
            if (template == null) {
                return;
            }

            string field = FirstNonEmpty(template, button.LookField, "n_pml", "s_pml", "p_pml");
            if (field.Length == 0) {
                return;
            }

            string value = _tokens.Resolve(entity.Get("value"));
            IReadOnlyList<string> args = ClassicUiValue.SplitArgs(value);
            string look = ClassicUiText.ApplyTemplate(template.Get(field), args);
            if (button.State is ClassicButtonState.Focused or ClassicButtonState.Pressed) {
                look = _tokens.ApplySelectedBackground(look);
            }

            string pml = _tokens.Resolve(look);
            if (pml.Length > 0) {
                AddLayout(commands, pml, area);
            }
        }

        void AddLayout(List<ClassicDrawCommand> commands, string pml, ClassicUiRect area) {
            List<ClassicDrawCommand> block = ClassicPmlLayout.Build(new ClassicPmlRequest {
                Pml = pml,
                Area = area,
                DefaultFontPath = $"/font/{_tokens.Encoding}/middle.font",
                Textures = _assets,
                Fonts = _assets,
            });

            foreach (ClassicDrawCommand command in block) {
                // ban_edge is a black alpha strip; the DDS path used by the world decodes it as
                // white, which paints bright lines across the banner. It is a 1px trim and can be
                // omitted until the UI texture decoder handles alpha-only DDS explicitly.
                if (command.Kind == ClassicDrawKind.Image &&
                    command.TexturePath.EndsWith("/ban_edge.mat", StringComparison.OrdinalIgnoreCase)) {
                    continue;
                }

                commands.Add(command);
            }
        }

        static ClassicUiRect ResolveArea(ClassicUiEntity entity) {
            if (entity.TryGetArea(out ClassicUiRect area)) {
                return area;
            }

            if (entity.TryGetCoords(out ClassicUiRect coords)) {
                return coords;
            }

            return new ClassicUiRect(0, 1024, 768, 0);
        }

        static IEnumerable<ClassicUiEntity> SortByLayer(IReadOnlyList<ClassicUiEntity> children) =>
            children.OrderBy(EffectiveLayer);

        static int EffectiveLayer(ClassicUiEntity entity) {
            if (string.Equals(entity.Get("name"), "Shadow", StringComparison.OrdinalIgnoreCase)) {
                return 0;
            }

            int own = entity.GetInt("layer", -1);
            if (own >= 0) {
                return own;
            }

            int best = -1;
            foreach (ClassicUiEntity child in entity.Children) {
                best = Math.Max(best, EffectiveLayer(child));
            }

            return best;
        }

        static string FirstNonEmpty(ClassicUiTemplate template, params string[] fields) {
            foreach (string field in fields) {
                string value = template.Get(field);
                if (!string.IsNullOrWhiteSpace(value)) {
                    return field;
                }
            }

            return string.Empty;
        }
    }
}
