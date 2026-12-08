using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using BusDriver.Core;
using BusDriver.Core.Game;
using BusDriver.Core.Ui.Classic;
using BusDriver.Game;
using Godot;

namespace BusDriver.UI.Classic {
    /// <summary>
    /// Original mission-selection screen (<c>/ui/mission_selection.sii</c>). The script contains six
    /// tier columns with six mission-card slots each, a mission description panel, a route map and
    /// the start/back buttons. Classic mode fills the cards from the existing mission catalog by
    /// tier/rank, writes the selected mission's title, description, top-three scores and map into the
    /// data-defined text slots, and adds the six tier tabs the original handler animates along the
    /// bottom edge.
    ///
    /// <para><b>Transitions.</b> The mission column block (the Bottom group 10, which contains the
    /// tier columns and tab row) rises from below the bottom edge (screen Y 1070 → 692) while the
    /// mission details and map (Center1/Center2, groups 30/35) slide in from the left edge
    /// (screen X -400 → 0), matching the original 0.35 s show/hide and tier-switch transitions. The
    /// Top1/Top2 buttons stay static. Offsets are screen-space (<c>OffsetX/OffsetY</c>); the y-up
    /// script coordinates are converted where the tier overrides are built.</para>
    ///
    /// <para>This is a presentation adapter only: launching still goes through
    /// <see cref="MissionChosen"/>, so the shared mission/loading flow stays authoritative.</para>
    /// </summary>
    public sealed class ClassicMissionSelectView {
        const int TierCount = 6;
        // Six mission rows; the bottom row doubles as the column tab when the column is collapsed.
        const int SlotsPerTier = 6;
        const float TierTweenSeconds = 0.35f;
        const float PanelExitSeconds = 0.35f;
        const float TabLeft = 406f;
        const float TabRight = 1024f;
        const float TabTop = 72f;
        const float TabBottom = 8f;
        const float ExpandedTabWidth = 108f;
        const string MissionGroup = "mission-list";
        const string ActionGroup = "mission-actions";

        readonly ClassicUiDocument _document;
        readonly ClassicUiTemplateSet _templates;
        readonly ClassicUiTokens _tokens;
        readonly ClassicUiAssets _assets;
        readonly IReadOnlyDictionary<int, List<MissionCatalogEntry>> _tiers;
        readonly Dictionary<string, MissionCatalogEntry> _cardEntries = new(StringComparer.Ordinal);
        readonly HashSet<ClassicUiEntity> _hidden = new();
        readonly HashSet<ClassicUiEntity> _tierGroups = new();
        readonly List<ClassicDrawCommand> _tabCommands = new();
        readonly ClassicUiRect[] _tabRects = new ClassicUiRect[TierCount];
        readonly Dictionary<string, int> _bestScores = new(StringComparer.Ordinal);
        MissionSaveStore? _saveStore;
        bool _tierAnimating;
        float _tierProgress = 1f;
        float _columnOffsetY;
        float _detailsOffsetX;
        bool _mapAnimating;
        float _mapProgress = 1f;
        bool _hasMapCrop;
        MapCrop _lastMapCrop;
        MapCrop _mapFromCrop;

        readonly struct MapCrop {
            public MapCrop(float left, float right, float bottom, float top,
                float offsetX, float offsetY, float drawWidth, float drawHeight) {
                Left = left;
                Right = right;
                Bottom = bottom;
                Top = top;
                OffsetX = offsetX;
                OffsetY = offsetY;
                DrawWidth = drawWidth;
                DrawHeight = drawHeight;
            }

            public float Left { get; }
            public float Right { get; }
            public float Bottom { get; }
            public float Top { get; }
            public float OffsetX { get; }
            public float OffsetY { get; }
            public float DrawWidth { get; }
            public float DrawHeight { get; }

            public static MapCrop Lerp(MapCrop from, MapCrop to, float t) => new(
                from.Left + (to.Left - from.Left) * t,
                from.Right + (to.Right - from.Right) * t,
                from.Bottom + (to.Bottom - from.Bottom) * t,
                from.Top + (to.Top - from.Top) * t,
                from.OffsetX + (to.OffsetX - from.OffsetX) * t,
                from.OffsetY + (to.OffsetY - from.OffsetY) * t,
                from.DrawWidth + (to.DrawWidth - from.DrawWidth) * t,
                from.DrawHeight + (to.DrawHeight - from.DrawHeight) * t);
        }

        ClassicWindowView _view;
        int _tier = 1;
        int _tabPressed = -1;
        MissionCatalogEntry? _selected;

        sealed class PanelSlide {
            public ClassicUiEntity Entity = null!;
            public bool Vertical;
            public float From;
            public float To;
            public float Duration;
            public float Elapsed;
            public bool Done;
        }

        readonly List<PanelSlide> _panelSlides = new();
        bool _panelAnimating;
        int _panelExitReason;
        MissionCatalogEntry? _pendingChoice;

        public ClassicMissionSelectView(ClassicUiTemplateSet templates, ClassicUiTokens tokens,
            ClassicUiAssets assets) {
            _templates = templates;
            _tokens = tokens;
            _assets = assets;
            _document = ClassicUiDocument.Load(ClassicUiScreens.MissionSelection);
            _tiers = LoadTiers();
            _selected = Missions.FirstOrDefault();
            UpdateTabLayout();
            _view = BuildView();
            SelectTier(_tier, focusFirst: true);
        }

        public IReadOnlyList<MissionCatalogEntry> Missions =>
            _tiers.TryGetValue(_tier, out List<MissionCatalogEntry>? list)
                ? list
                : Array.Empty<MissionCatalogEntry>();

        public int Tier => _tier;
        public int TierCountValue => TierCount;
        public ClassicControl? FocusedControl => _view.FocusedControl;
        public IReadOnlyList<ClassicControl> Controls => _view.Controls;
        public bool FocusUnit(string unitName) => _view.FocusUnit(unitName);
        public MissionCatalogEntry? SelectedMission => _selected;
        public string LastAction { get; private set; } = string.Empty;
        public bool Dirty => _view.Dirty;

        /// <summary>True while the original enter/exit slide is playing (input is held).</summary>
        public bool IsPanelAnimating => _panelAnimating;

        /// <summary>
        /// Test/preview seam: <c>false</c> skips the slide and delivers start/back immediately. The
        /// pre-existing layout self-test drives many synchronous transitions and needs the old
        /// instant behaviour; the slide has its own deterministic test.
        /// </summary>
        public static bool PanelAnimationEnabled { get; set; } = true;

        /// <summary>Underlying window (runtime animation state is visible here for tests).</summary>
        public ClassicWindowView WindowView => _view;

        /// <summary>Parsed <c>/ui/mission_selection.sii</c> document (test/diagnostic hook).</summary>
        public ClassicUiDocument Document => _document;

        public event Action<MissionCatalogEntry>? MissionChosen;
        public event Action? BackRequested;

        /// <summary>Raised when the exit slide finished: 1 = back, 2 = start mission.</summary>
        public event Action<int>? ExitAnimationCompleted;

        public List<ClassicDrawCommand> BuildCommands() {
            // Tabs are the bottom layer; the selected column's cards/header draw over them. The
            // custom tier row is not a script entity, so it follows the bottom panel's vertical
            // enter/exit transition manually.
            float tabShiftY = CurrentPanelOffset(10, vertical: true);
            var commands = new List<ClassicDrawCommand>(_tabCommands.Count + 256);
            foreach (ClassicDrawCommand tab in _tabCommands) {
                commands.Add(Math.Abs(tabShiftY) > 0.01f ? tab.Translated(0f, tabShiftY) : tab);
            }

            commands.AddRange(_view.BuildCommands());
            // The map panel's frame is authored above the Icons row; draw the mission icon strip
            // explicitly last so it stays visible below the map like the original.
            ClassicUiEntity? icons = _document.Units.Values.FirstOrDefault(entity =>
                string.Equals(entity.Get("name"), "Icons", StringComparison.Ordinal) &&
                entity.TryGetCoords(out _));
            if (icons != null && icons.TryGetCoords(out ClassicUiRect iconsArea)) {
                string iconPml = MissionIconsPml();
                if (iconPml.Length > 0) {
                    AddLayout(commands, iconPml, iconsArea);
                }
            }

            return commands;
        }

        public bool HandleKey(Key key, bool shift) {
            if (_panelAnimating) {
                return true;
            }

            switch (key) {
                case Key.Pageup:
                case Key.Left:
                    SelectTier((_tier + TierCount - 1) % TierCount);
                    return true;
                case Key.Pagedown:
                case Key.Right:
                    SelectTier((_tier + 1) % TierCount);
                    return true;
                case Key.Enter:
                case Key.KpEnter:
                case Key.Space:
                    if (ActivateMissionFocus()) {
                        return true;
                    }

                    break;
            }

            bool handled = _view.HandleKey(key, shift);
            if (handled) {
                SyncSelection();
            }

            return handled;
        }

        /// <summary>
        /// The mission list and the header buttons are separate focus groups in the original: the
        /// mission list keeps its own selection index, and Enter starts the selected mission
        /// without moving focus to Start.
        /// </summary>
        bool ActivateMissionFocus() {
            ClassicControl? focused = _view.FocusedControl;
            if (focused == null) {
                return false;
            }

            if (focused.Id == 100) {
                ChooseSelected();
                return true;
            }

            if (focused.Id == 110) {
                OnBack();
                return true;
            }

            if (_cardEntries.TryGetValue(focused.Entity.UnitName, out MissionCatalogEntry? entry)) {
                _selected = entry;
                ApplySelectedFlags();
                ChooseSelected();
                return true;
            }

            return false;
        }

        public bool HandleMouseMove(Vector2 position) {
            if (_panelAnimating) {
                return true;
            }

            int tab = HitTab(position);
            if (tab >= 0) {
                // Hovering a collapsed tier tab focuses that column, expanding it and collapsing
                // the previous one; the mission details follow the first card of the tier. Also
                // consume the motion so cards underneath the tab row don't steal focus.
                if (tab != _tier) {
                    SelectTier(tab);
                }

                return true;
            }

            bool handled = _view.HandleMouseMove(position);
            SyncSelection();
            return handled;
        }

        public bool HandleMouseButton(bool down, Vector2 position) {
            if (_panelAnimating) {
                return true;
            }

            int tab = HitTab(position);
            if (tab >= 0) {
                if (down) {
                    _tabPressed = tab;
                } else if (_tabPressed == tab) {
                    _tabPressed = -1;
                    SelectTier(tab);
                } else {
                    _tabPressed = -1;
                }

                return true;
            }

            bool handled = _view.HandleMouseButton(down, position);
            if (!down) {
                SyncSelection();
            }

            return handled;
        }

        public bool HandleMouseDrag(Vector2 position) => false;

        public void SelectTier(int tier, bool focusFirst = true) {
            if (_panelAnimating) {
                return;
            }

            tier = Math.Clamp(tier, 0, TierCount - 1);
            if (tier == _tier && _view != null && focusFirst) {
                FocusFirstCard();
                return;
            }

            _tier = tier;
            _bestScores.Clear();
            _saveStore = null;
            _selected = Missions.FirstOrDefault();
            StartMapTransition();
            UpdateTabLayout();
            _tierProgress = 0f;
            _tierAnimating = true;
            _columnOffsetY = 532f;
            _detailsOffsetX = -400f;
            _view = BuildView();
            if (focusFirst) {
                FocusFirstCard();
            }

            LastAction = "tier:" + tier;
        }

        /// <summary>Advances the entry/exit slides (0.35 s) and the tier column/details + map crops.</summary>
        public bool Tick(float delta) {
            bool slideDirty = AdvancePanelSlides(delta);
            if (!_tierAnimating && !_mapAnimating) {
                return slideDirty;
            }

            if (_tierAnimating) {
                _tierProgress = Math.Min(1f, _tierProgress + delta / TierTweenSeconds);
                float eased = SmoothStep(_tierProgress);
                _columnOffsetY = 532f * (1f - eased);
                _detailsOffsetX = -400f * (1f - eased);
                string? focusedUnit = _view.FocusedControl?.Entity.UnitName;
                _view = BuildView();
                if (focusedUnit != null) {
                    _view.FocusUnit(focusedUnit);
                }

                if (_tierProgress >= 1f) {
                    _tierAnimating = false;
                    _columnOffsetY = 0f;
                    _detailsOffsetX = 0f;
                    _view = BuildView();
                    FocusFirstCard();
                } else {
                    _view.Invalidate();
                }
            }

            if (_mapAnimating) {
                _mapProgress = Math.Min(1f, _mapProgress + delta / TierTweenSeconds);
                _view.Invalidate();
                if (_mapProgress >= 1f) {
                    _mapAnimating = false;
                }
            }

            return true;
        }

        void StartMapTransition() {
            if (!_hasMapCrop) {
                return;
            }

            _mapFromCrop = _lastMapCrop;
            _mapProgress = 0f;
            _mapAnimating = true;
        }

        static float SmoothStep(float t) {
            t = Math.Clamp(t, 0f, 1f);
            return t * t * (3f - 2f * t);
        }

        /// <summary>Re-reads mission saves and rebuilds the current tier (stars/played state).</summary>
        public void Refresh() {
            string? selectedId = _selected?.MissionId;
            _saveStore = null;
            _bestScores.Clear();
            _selected = Missions.FirstOrDefault(entry =>
                            string.Equals(entry.MissionId, selectedId, StringComparison.Ordinal)) ??
                        Missions.FirstOrDefault();
            UpdateTabLayout();
            // Drop any column/details slide left over from tier switching before the enter slide starts.
            _tierAnimating = false;
            _mapAnimating = false;
            _columnOffsetY = 0f;
            _detailsOffsetX = 0f;
            _view = BuildView();
            FocusFirstCard();
            PlayEnterAnimation();
        }

        /// <summary>
        /// Plays the original enter transition: the mission column block (the Bottom group, which
        /// contains the tier columns and tab row) rises from below the bottom edge (screen Y 1070 →
        /// 692), while the mission details and map (Center1/Center2) slide in from the left edge
        /// (X -400 → 0), matching the original 0.35 s show transition. Top buttons stay in place.
        /// </summary>
        public void PlayEnterAnimation() {
            _panelSlides.Clear();
            _panelExitReason = 0;
            _pendingChoice = null;
            _tierAnimating = false;
            _mapAnimating = false;
            _columnOffsetY = 0f;
            _detailsOffsetX = 0f;
            if (!PanelAnimationEnabled) {
                _panelAnimating = false;
                _view.Invalidate();
                return;
            }

            AddPanelSlide(10, vertical: true, fromOffset: 378f, toOffset: 0f, duration: 0.35f);
            AddPanelSlide(30, vertical: false, fromOffset: -400f, toOffset: 0f, duration: 0.35f);
            AddPanelSlide(35, vertical: false, fromOffset: -400f, toOffset: 0f, duration: 0.35f);

            _panelAnimating = _panelSlides.Count > 0;
            foreach (PanelSlide slide in _panelSlides) {
                ApplyPanelOffset(slide, slide.From);
            }

            _view.Invalidate();
        }

        /// <summary>Plays the 0.35 s exit transition (column drops below; details slide left).</summary>
        public void PlayExitAnimation(int reason) {
            if (_panelAnimating) {
                return;
            }

            _panelSlides.Clear();
            _panelExitReason = reason;
            _pendingChoice = reason == 2 ? _selected : null;

            AddPanelSlide(10, vertical: true, fromOffset: 0f, toOffset: 378f, duration: PanelExitSeconds);
            AddPanelSlide(30, vertical: false, fromOffset: 0f, toOffset: -400f, duration: PanelExitSeconds);
            AddPanelSlide(35, vertical: false, fromOffset: 0f, toOffset: -400f, duration: PanelExitSeconds);

            _panelAnimating = _panelSlides.Count > 0;
            foreach (PanelSlide slide in _panelSlides) {
                ApplyPanelOffset(slide, slide.From);
            }

            _view.Invalidate();
        }

        void AddPanelSlide(int id, bool vertical, float fromOffset, float toOffset, float duration) {
            ClassicUiEntity? entity = ClassicSequenceSupport.FindById(_document, id);
            if (entity == null || !entity.TryGetCoords(out _)) {
                return;
            }

            _panelSlides.Add(new PanelSlide {
                Entity = entity,
                Vertical = vertical,
                From = fromOffset,
                To = toOffset,
                Duration = Math.Max(0.01f, duration),
            });
        }

        void ApplyPanelOffset(PanelSlide slide, float offset) {
            ClassicWindowView.ClassicEntityAnimation animation = _view.Animate(slide.Entity);
            if (slide.Vertical) {
                animation.OffsetY = offset;
            } else {
                animation.OffsetX = offset;
            }
        }

        float CurrentPanelOffset(int id, bool vertical) {
            ClassicUiEntity? entity = ClassicSequenceSupport.FindById(_document, id);
            if (entity == null || !_view.TryGetAnimation(entity, out var animation)) {
                return 0f;
            }

            return vertical ? animation.OffsetY : animation.OffsetX;
        }

        bool AdvancePanelSlides(float delta) {
            if (!_panelAnimating) {
                return false;
            }

            bool allDone = true;
            foreach (PanelSlide slide in _panelSlides) {
                if (slide.Done) {
                    continue;
                }

                slide.Elapsed += delta;
                float t = Math.Clamp(slide.Elapsed / slide.Duration, 0f, 1f);
                float eased = SmoothStep(t);
                ApplyPanelOffset(slide, slide.From + (slide.To - slide.From) * eased);
                if (t >= 1f) {
                    slide.Done = true;
                } else {
                    allDone = false;
                }
            }

            _view.Invalidate();
            if (!allDone) {
                return true;
            }

            _panelAnimating = false;
            int reason = _panelExitReason;
            _panelExitReason = 0;
            MissionCatalogEntry? pending = _pendingChoice;
            _pendingChoice = null;
            if (reason == 2 && pending != null) {
                MissionChosen?.Invoke(pending);
            } else if (reason == 1) {
                BackRequested?.Invoke();
            }

            if (reason != 0) {
                ExitAnimationCompleted?.Invoke(reason);
            }

            return true;
        }

        /// <summary>
        /// Selects a mission by id across all tiers (capture/diagnostic hook; keeps the current
        /// keyboard focus untouched). Returns false when the id is not in the catalog.
        /// </summary>
        public bool SelectMission(string missionId) {
            if (string.IsNullOrWhiteSpace(missionId)) {
                return false;
            }

            for (int tier = 0; tier < TierCount; tier++) {
                if (!_tiers.TryGetValue(tier, out List<MissionCatalogEntry>? list)) {
                    continue;
                }

                int index = list.FindIndex(entry =>
                    string.Equals(entry.MissionId, missionId, StringComparison.OrdinalIgnoreCase));
                if (index < 0) {
                    continue;
                }

                if (tier != _tier) {
                    SelectTier(tier, focusFirst: false);
                }

                _selected = list[index];
                ApplySelectedFlags();
                StartMapTransition();
                _view.Invalidate();
                LastAction = "select:" + missionId;
                return true;
            }

            return false;
        }

        public bool ChooseSelected() {
            if (_selected == null || _panelAnimating) {
                return false;
            }
            LastAction = "chosen:" + _selected.MissionId;
            if (!PanelAnimationEnabled) {
                MissionChosen?.Invoke(_selected);
                return true;
            }

            PlayExitAnimation(2);
            return true;
        }

        void BuildTabs() {
            _tabCommands.Clear();
            string[] keys = { "ui_tier_1", "ui_tier_2", "ui_tier_3", "ui_tier_4", "ui_tier_5", "ui_tier_6" };
            ClassicUiTemplate? frameTemplate = _templates.Get("frm.1");
            for (int i = 0; i < TierCount; i++) {
                ClassicUiRect area = _tabRects[i];
                bool selected = i == _tier;
                var background = new System.Text.StringBuilder();
                background.Append("<color value=")
                    .Append(selected ? "@@menu_but_clr_s@@" : "FFFFFFFF").Append('>')
                    .Append("<img src=/material/ui/white.mat xscale=stretch yscale=stretch></color>");
                AddLayout(_tabCommands, background.ToString(), area);
                string frame = ClassicUiFramePml.Build(frameTemplate, area.Width, area.Height);
                if (frame.Length > 0) {
                    AddLayout(_tabCommands, frame, area);
                }

                // The original tab ring is the blue front colour, not the grey/black frame shadow.
                AddTabBorder(area);

                if (selected && _selected != null) {
                    string icon = BusIcon(_selected);
                    AddLayout(_tabCommands,
                        "<align hstyle=center vstyle=center><img src=/material/ui/bus/busico_" + icon +
                        ".mat width=64 height=64></align>", area);
                    continue;
                }

                string label = _tokens.Resolve("@@" + keys[i] + "@@");
                string text = "<align hstyle=center vstyle=center><font face=/font/" + _tokens.Encoding +
                              "/middle.font><color value=FF000000>" + label + "</font></align>";
                AddLayout(_tabCommands, text, area);
            }
        }

        void AddTabBorder(ClassicUiRect area) {
            const float thickness = 4f;
            if (!_tokens.TryGetColor("hud_front_clr", out ClassicUiColor color)) {
                return;
            }

            var source = new ClassicDrawRect(0f, 0f, 1f, 1f);
            var colorValue = new ClassicUiColor(0xFF, color.R, color.G, color.B);
            float top = ClassicWindowCanvas.CanvasHeight - area.Top;
            float bottom = ClassicWindowCanvas.CanvasHeight - area.Bottom;
            float width = area.Width;
            float height = bottom - top;
            _tabCommands.Add(ClassicDrawCommand.Image(
                new ClassicDrawRect(area.Left, top, width, thickness), "/material/ui/white.mat",
                source, colorValue, tile: false));
            _tabCommands.Add(ClassicDrawCommand.Image(
                new ClassicDrawRect(area.Left, bottom - thickness, width, thickness),
                "/material/ui/white.mat", source, colorValue, tile: false));
            _tabCommands.Add(ClassicDrawCommand.Image(
                new ClassicDrawRect(area.Left, top, thickness, height), "/material/ui/white.mat",
                source, colorValue, tile: false));
            _tabCommands.Add(ClassicDrawCommand.Image(
                new ClassicDrawRect(area.Right - thickness, top, thickness, height),
                "/material/ui/white.mat", source, colorValue, tile: false));
        }

        void AddLayout(List<ClassicDrawCommand> commands, string pml, ClassicUiRect area) {
            List<ClassicDrawCommand> block = ClassicPmlLayout.Build(new ClassicPmlRequest {
                Pml = pml,
                Area = area,
                DefaultFontPath = $"/font/{_tokens.Encoding}/middle.font",
                Textures = _assets,
                Fonts = _assets,
            });
            commands.AddRange(block);
        }

        ClassicWindowView BuildView() {
            _hidden.Clear();
            _cardEntries.Clear();
            _tierGroups.Clear();

            foreach (ClassicUiEntity entity in _document.Units.Values) {
                string name = entity.Get("name");
                if (name == "ControlsInfo") {
                    HideTree(entity);
                }

                if (name == "Icons") {
                    // Drawn explicitly after the map panel so the authored frame cannot cover it.
                    _hidden.Add(entity);
                }

                if (name.StartsWith("Tier", StringComparison.OrdinalIgnoreCase) &&
                    entity.ClassName == "ui::group" && entity.GetInt("id", -1) >= 1000 &&
                    entity.GetInt("id", -1) <= 1500) {
                    _tierGroups.Add(entity);
                }
            }

            foreach (ClassicUiEntity group in _tierGroups) {
                if (!string.Equals(group.Get("name"), "Tier" + _tier, StringComparison.OrdinalIgnoreCase)) {
                    HideTree(group);
                }
            }

            foreach (ClassicUiEntity card in SelectedTierCards()) {
                int slot = SlotOf(card);
                if (slot < 0) {
                    _hidden.Add(card);
                    continue;
                }

                List<MissionCatalogEntry> missions = Missions.ToList();
                if (slot < missions.Count) {
                    _cardEntries[card.UnitName] = missions[slot];
                }
            }

            Dictionary<ClassicUiEntity, ClassicUiRect>? overrides = null;
            if (Math.Abs(_columnOffsetY) > 0.01f || Math.Abs(_detailsOffsetX) > 0.01f) {
                overrides = new Dictionary<ClassicUiEntity, ClassicUiRect>();
                if (Math.Abs(_columnOffsetY) > 0.01f) {
                    ClassicUiEntity? group = _tierGroups.FirstOrDefault(entity =>
                        string.Equals(entity.Get("name"), "Tier" + _tier, StringComparison.OrdinalIgnoreCase));
                    if (group != null) {
                        // Match the original tier transition: the column rises from below on screen,
                        // which is a negative coords_t shift in the y-up script space.
                        CollectSlideOverrides(group, overrides, 0f, -_columnOffsetY);
                    }
                }

                if (Math.Abs(_detailsOffsetX) > 0.01f) {
                    foreach (int id in new[] { 30, 35 }) {
                        ClassicUiEntity? details = ClassicSequenceSupport.FindById(_document, id);
                        if (details != null) {
                            CollectSlideOverrides(details, overrides, _detailsOffsetX, 0f);
                        }
                    }
                }
            }

            var view = new ClassicWindowView(new[] { _document }, _templates, _tokens, _assets,
                entity => !_hidden.Contains(entity), overrides) {
                ValueOverride = ResolveValue,
            };
            foreach (ClassicUiEntity hidden in _hidden) {
                view.HiddenEntities.Add(hidden);
            }

            view.Activated += OnActivated;
            view.BackRequested += OnBack;
            foreach (ClassicControl control in view.Controls) {
                if (_cardEntries.TryGetValue(control.Entity.UnitName, out MissionCatalogEntry? entry)) {
                    control.Selected = _selected != null &&
                                       _selected.MissionId == entry.MissionId;
                    control.NavigationGroup = MissionGroup;
                    control.LookTemplateOverride = MissionCardLook(entry);
                } else if (control.Entity.ClassName.Contains("button", StringComparison.Ordinal) &&
                           control.Entity.GetInt("id", 0) % 10 is >= 1 and <= 6) {
                    // Empty mission slot: keep the row, but use the no-star "not played" look.
                    control.NavigationGroup = MissionGroup;
                    control.LookTemplateOverride = "btn.14";
                } else if (control.NavigationGroup.Length == 0) {
                    control.NavigationGroup = ActionGroup;
                }
            }

            _tabCommands.Clear();
            BuildTabs();
            return view;
        }

        void CollectSlideOverrides(ClassicUiEntity entity,
            IDictionary<ClassicUiEntity, ClassicUiRect> overrides, float dx, float dy) {
            ClassicUiRect area;
            if (entity.TryGetArea(out area) || entity.TryGetCoords(out area)) {
                overrides[entity] = new ClassicUiRect(area.Left + dx, area.Right + dx,
                    area.Top + dy, area.Bottom + dy);
            }

            foreach (ClassicUiEntity child in entity.Children) {
                CollectSlideOverrides(child, overrides, dx, dy);
            }
        }

        void HideTree(ClassicUiEntity entity) {
            _hidden.Add(entity);
            foreach (ClassicUiEntity child in entity.Children) {
                HideTree(child);
            }
        }

        void OnActivated(ClassicControl control) {
            string name = control.Name;
            if (control.Id == 100 || string.Equals(name, "StartButton", StringComparison.OrdinalIgnoreCase)) {
                ChooseSelected();
                return;
            }

            if (control.Id == 110 || string.Equals(name, "Back", StringComparison.OrdinalIgnoreCase)) {
                OnBack();
                return;
            }

            if (_cardEntries.TryGetValue(control.Entity.UnitName, out MissionCatalogEntry? entry)) {
                _selected = entry;
                StartMapTransition();
                ApplySelectedFlags();
                LastAction = "select:" + entry.MissionId;
                _view.Invalidate();
            }
        }

        void OnBack() {
            if (_panelAnimating) {
                return;
            }

            LastAction = "back";
            if (!PanelAnimationEnabled) {
                BackRequested?.Invoke();
                return;
            }

            PlayExitAnimation(1);
        }

        void SyncSelection() {
            ClassicControl? focused = _view.FocusedControl;
            if (focused == null) {
                return;
            }

            if (_cardEntries.TryGetValue(focused.Entity.UnitName, out MissionCatalogEntry? entry) &&
                (_selected == null || _selected.MissionId != entry.MissionId)) {
                _selected = entry;
                StartMapTransition();
                ApplySelectedFlags();
                _view.Invalidate();
            }
        }

        void ApplySelectedFlags() {
            foreach (ClassicControl control in _view.Controls) {
                control.Selected = _selected != null &&
                                   _cardEntries.TryGetValue(control.Entity.UnitName, out MissionCatalogEntry? card) &&
                                   card.MissionId == _selected.MissionId;
            }
        }

        void FocusFirstCard() {
            ClassicUiEntity? card = SelectedTierCards()
                .FirstOrDefault(entity => _cardEntries.ContainsKey(entity.UnitName));
            if (card != null) {
                _view.FocusUnit(card.UnitName);
            }

            SyncSelection();
        }

        IEnumerable<ClassicUiEntity> SelectedTierCards() {
            ClassicUiEntity? group = _tierGroups.FirstOrDefault(entity =>
                string.Equals(entity.Get("name"), "Tier" + _tier, StringComparison.OrdinalIgnoreCase));
            if (group == null) {
                return Array.Empty<ClassicUiEntity>();
            }

            return group.Children
                .Where(entity => entity.ClassName.Contains("button", StringComparison.Ordinal) &&
                                 entity.Get("look_template") == "btn.2")
                .OrderBy(entity => entity.GetInt("id", 0));
        }

        int SlotOf(ClassicUiEntity card) {
            int id = card.GetInt("id", 0);
            // 1001..1006, 1101..1106, ...: the low digit is the slot index.
            int slot = id % 10;
            return slot >= 1 && slot <= SlotsPerTier ? slot - 1 : -1;
        }

        bool TryBuildMissionMapPml(ClassicUiRect area, out string pml) {
            pml = string.Empty;
            const string mapPath = "/material/ui/mission/map.mat";
            string overlay = $"/material/ui/mission/{_selected!.MissionId}.mat";
            if (!GamePaths.Vfs.Exists(overlay) ||
                !_assets.TryGetSize(overlay, out int overlayW, out int overlayH)) {
                return false;
            }

            // The original map screen crops the 1024x1024 route map to a square around the mission
            // overlay and positions that overlay with its authored pixel offsets.
            // The original never zooms tighter than a 512-pixel map window; the route overlay sits
            // near that window's top edge with a small margin, which keeps its markers and line
            // inside the MissionMap panel.
            float aspect = area.Width / Math.Max(1f, area.Height);
            float scale = Math.Min(1f,
                Math.Max(0.5f, Math.Max(overlayW, overlayH) / 1024f) * 1.11f);
            float cropHeight = scale;
            float cropWidth = Math.Min(1f, scale * aspect);
            float x = _selected.OverlayOffsetX / 1024f;
            float y = _selected.OverlayOffsetY / 1024f;
            float centerX = x + overlayW / 2048f;
            float left = Math.Clamp(centerX - cropWidth / 2f, 0f, 1f - cropWidth);
            float bottom = Math.Clamp(y, 0f, 1f - cropHeight);
            float right = left + cropWidth;
            float top = bottom + cropHeight;
            if (cropWidth <= 0.001f || cropHeight <= 0.001f) {
                return false;
            }

            var target = new MapCrop(left, right, bottom, top,
                area.Width / cropWidth * (x - left),
                area.Height / cropHeight * (y - bottom),
                area.Width * (overlayW / 1024f) / cropWidth,
                area.Height * (overlayH / 1024f) / cropHeight);
            MapCrop crop = target;
            if (_mapAnimating && _hasMapCrop) {
                crop = MapCrop.Lerp(_mapFromCrop, target, SmoothStep(_mapProgress));
            }

            _lastMapCrop = crop;
            _hasMapCrop = true;
            // PML treats the exact `top=1 bottom=0` pair as the "mirror this texture" request (the
            // corner textures use it). A full-height map crop would hit that sentinel and draw the
            // base map upside-down (long1..long6/schoolbus4 use a full 1024 overlay at offset 0),
            // so omit the vertical attributes for a full crop instead of sending the sentinel pair.
            string cropAttributes = $"left={F(crop.Left)} right={F(crop.Right)} ";
            if (!(crop.Bottom <= 0.0001f && crop.Top >= 0.9999f)) {
                cropAttributes += $"bottom={F(crop.Bottom)} top={F(crop.Top)} ";
            }

            pml = $"<img src={mapPath} {cropAttributes}xscale=stretch yscale=stretch>" +
                  $"<ret><offset hshift={F(crop.OffsetX)} vshift={F(crop.OffsetY)}>" +
                  $"<img src={overlay} width={F(crop.DrawWidth)} height={F(crop.DrawHeight)}>";
            return true;
        }

        static string F(float value) => value.ToString("0.######", CultureInfo.InvariantCulture);

        string? ResolveValue(ClassicUiEntity entity) {
            string name = entity.Get("name");
            if (name == "MissionName") {
                return _selected != null ? MissionTitle(_selected) : string.Empty;
            }

            if (name == "MissionDesc") {
                return _selected != null
                    ? WrapMissionBody(MissionBody(_selected), 374f)
                        .Replace("\n", "<br>", StringComparison.Ordinal)
                    : string.Empty;
            }

            if (name == "MissionMap") {
                if (_selected != null && entity.TryGetCoords(out ClassicUiRect mapArea) &&
                    TryBuildMissionMapPml(mapArea, out string mapPml)) {
                    return mapPml;
                }

                return "<img src=/material/ui/mission/map.mat xscale=stretch yscale=stretch>";
            }

            if (entity.GetInt("id", 0) is >= 210 and <= 212) {
                int row = entity.GetInt("id", 0) - 210;
                return HighScoreLine(row);
            }

            if (name == "Icons") {
                return MissionIconsPml();
            }

            if (_cardEntries.TryGetValue(entity.UnitName, out MissionCatalogEntry? entry)) {
                return BusIcon(entry);
            }

            if (entity.ClassName.Contains("button", StringComparison.Ordinal) &&
                entity.GetInt("id", 0) % 10 is >= 1 and <= 6) {
                return "generic1";
            }

            return null;
        }

        string MissionIconsPml() {
            if (_selected == null || _selected.Icons.Length == 0) {
                return string.Empty;
            }

            var builder = new StringBuilder();
            int written = 0;
            foreach (string icon in _selected.Icons) {
                if (string.IsNullOrWhiteSpace(icon)) {
                    continue;
                }

                string path = $"/material/ui/icon/{icon}.mat";
                if (!GamePaths.Vfs.Exists(path)) {
                    continue;
                }

                // One row of 64x32 icons with a 4 px gap, laid out absolutely because the classic
                // PML image cursor does not advance for unaligned images.
                builder.Append("<ret><offset hshift=").Append(8 + written * 68)
                    .Append("><img src=").Append(path).Append('>');
                written++;
            }

            return builder.ToString();
        }

        string MissionCardLook(MissionCatalogEntry entry) {
            // Not played: btn.14 has no star. Scores above 1111 are the original gold-score
            // threshold; lower positive scores use the normal grey-star card.
            int score = BestScore(entry.MissionId);
            if (score <= 0) {
                return "btn.14";
            }

            return score > 1111 ? "btn.15" : "btn.2";
        }

        int BestScore(string missionId) {
            if (_bestScores.TryGetValue(missionId, out int cached)) {
                return cached;
            }

            int best = 0;
            try {
                _saveStore ??= new MissionSaveStore(MissionResultStore.ResolveSaveDirectory());
                if (_saveStore.Exists(missionId)) {
                    HighScoreTable table = _saveStore.Load(missionId);
                    foreach (HighScoreEntry entry in table.Entries) {
                        if (entry.Score > best && !string.IsNullOrWhiteSpace(entry.PlayerName)) {
                            best = entry.Score;
                        }
                    }
                }
            } catch (Exception e) {
                GD.PushWarning($"[classic-ui] mission save read failed for {missionId}: {e.Message}");
            }

            _bestScores[missionId] = best;
            return best;
        }

        string HighScoreLine(int row) {
            if (_selected == null) {
                return $"{row + 1}| | ";
            }

            try {
                var board = new HighScoreBoard(new MissionSaveStore(MissionResultStore.ResolveSaveDirectory()));
                HighScoreTable table = board.Load(_selected.MissionId);
                if (row < table.Count && !string.IsNullOrWhiteSpace(table[row].PlayerName)) {
                    return $"{row + 1}|{table[row].PlayerName}|{table[row].Score}";
                }
            } catch (Exception e) {
                GD.PushWarning($"[classic-ui] high-score read failed for {_selected.MissionId}: {e.Message}");
            }

            return $"{row + 1}| | ";
        }

        static string BusIcon(MissionCatalogEntry entry) {
            string unit = entry.VehicleUnitName.Trim();
            int dot = unit.LastIndexOf('.');
            string name = dot >= 0 ? unit[(dot + 1)..] : unit;
            string path = $"/material/ui/bus/busico_{name}.mat";
            return GamePaths.Vfs.Exists(path) ? name : "generic1";
        }

        static string MissionTitle(MissionCatalogEntry entry) {
            string raw = entry.ShortDesc;
            string text = string.IsNullOrWhiteSpace(raw)
                ? entry.MissionId
                : UiL10n.ResolveInlineTokens(raw).Trim();
            return string.IsNullOrWhiteSpace(text) ? entry.MissionId : text;
        }

        string WrapMissionBody(string text, float maxWidth) {
            if (string.IsNullOrEmpty(text)) {
                return string.Empty;
            }

            ClassicFontInfo? font = null;
            if (_assets.TryGetFont($"/font/{_tokens.Encoding}/small.font", out ClassicFontInfo info)) {
                font = info;
            }

            var output = new StringBuilder(text.Length + 16);
            var line = new StringBuilder();
            float lineWidth = 0f;
            int paragraph = 0;
            foreach (string rawLine in text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n')) {
                if (paragraph++ > 0 && rawLine.Length == 0) {
                    output.Append('\n');
                }

                line.Clear();
                lineWidth = 0f;
                foreach (char c in rawLine) {
                    if (c == '\r') {
                        continue;
                    }

                    float advance = font?.AdvanceOf(c) ?? 7f;
                    if (lineWidth + advance > maxWidth && line.Length > 0) {
                        int breakAt = LastSpace(line);
                        if (breakAt > 0) {
                            string carry = line.ToString(breakAt + 1, line.Length - breakAt - 1);
                            output.Append(line.ToString(0, breakAt)).Append('\n');
                            line.Clear();
                            line.Append(carry);
                            lineWidth = Measure(font, carry);
                            if (c == ' ') {
                                continue;
                            }
                        } else {
                            output.Append(line).Append('\n');
                            line.Clear();
                            lineWidth = 0f;
                        }
                    }

                    if (line.Length == 0 && c == ' ') {
                        continue;
                    }

                    line.Append(c);
                    lineWidth += advance;
                }

                if (line.Length > 0) {
                    output.Append(line);
                }

                output.Append('\n');
            }

            return output.ToString().TrimEnd('\n');
        }

        static int LastSpace(StringBuilder line) {
            for (int i = line.Length - 1; i >= 0; i--) {
                if (line[i] == ' ') {
                    return i;
                }
            }

            return -1;
        }

        static float Measure(ClassicFontInfo? font, string text) {
            float width = 0f;
            foreach (char c in text) {
                width += font?.AdvanceOf(c) ?? 7f;
            }

            return width;
        }

        static string MissionBody(MissionCatalogEntry entry) {
            string raw = entry.LongDesc;
            if (string.IsNullOrWhiteSpace(raw)) {
                return string.Empty;
            }

            return UiL10n.ResolveInlineTokens(raw).Trim()
                .Replace("\r\n", "\n", StringComparison.Ordinal)
                .Replace('\r', '\n');
        }

        IReadOnlyDictionary<int, List<MissionCatalogEntry>> LoadTiers() {
            var result = new Dictionary<int, List<MissionCatalogEntry>>();
            for (int i = 0; i < TierCount; i++) {
                result[i] = new List<MissionCatalogEntry>();
            }

            try {
                MissionCatalog catalog = MissionCatalogLoader.LoadCatalog();
                foreach (MissionCatalogEntry entry in catalog.MenuEntries) {
                    if (entry.Tier is >= 0 and < TierCount && entry.Rank is >= 0 and < SlotsPerTier) {
                        result[entry.Tier].Add(entry);
                    }
                }
            } catch (Exception e) {
                GD.PushWarning($"[classic-ui] mission catalog unavailable: {e.Message}");
            }

            foreach (List<MissionCatalogEntry> list in result.Values) {
                list.Sort((a, b) => a.Rank.CompareTo(b.Rank));
            }

            return result;
        }

        void UpdateTabLayout() {
            float available = TabRight - TabLeft;
            float selectedWidth = TierCardWidth(_tier);
            float collapsed = (available - selectedWidth) / (TierCount - 1);
            float left = TabLeft;
            for (int i = 0; i < TierCount; i++) {
                float width = i == _tier ? selectedWidth : collapsed;
                _tabRects[i] = new ClassicUiRect(left, left + width, TabTop, TabBottom);
                left += width;
            }
        }

        float TierCardWidth(int tier) {
            ClassicUiEntity? group = _document.Units.Values.FirstOrDefault(entity =>
                entity.ClassName == "ui::group" &&
                string.Equals(entity.Get("name"), "Tier" + tier, StringComparison.OrdinalIgnoreCase));
            ClassicUiEntity? rowCard = group?.Children.FirstOrDefault(entity =>
                entity.ClassName.Contains("button", StringComparison.Ordinal) &&
                string.Equals(entity.Get("look_template"), "btn.2", StringComparison.OrdinalIgnoreCase) &&
                entity.GetInt("id", 0) % 10 == 1);
            return rowCard != null && rowCard.TryGetCoords(out ClassicUiRect area)
                ? area.Width
                : ExpandedTabWidth;
        }

        int HitTab(Vector2 position) {
            float top = ClassicWindowCanvas.CanvasHeight - TabTop;
            float height = TabTop - TabBottom;
            for (int i = 0; i < TierCount; i++) {
                ClassicUiRect rect = _tabRects[i];
                if (position.X >= rect.Left && position.X <= rect.Right &&
                    position.Y >= top && position.Y <= top + height) {
                    return i;
                }
            }

            return -1;
        }
    }
}
