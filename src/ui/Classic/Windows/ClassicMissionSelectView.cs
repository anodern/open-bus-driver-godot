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
    /// <para><b>Coordinates.</b> All panels are drawn at their authored <c>coords_*</c>; this view does
    /// not apply runtime offsets. The original handler also slides groups 10/15/20/25/30 in and out
    /// with absolute 1024-space targets (the tier row at x=406, for example); if that slide is wired
    /// here it must go through <see cref="ClassicSequenceSupport.AbsoluteLeftOffset"/> so the target
    /// is converted to a relative offset instead of being added verbatim.</para>
    ///
    /// <para>This is a presentation adapter only: launching still goes through
    /// <see cref="MissionChosen"/>, so the shared mission/loading flow stays authoritative.</para>
    /// </summary>
    public sealed class ClassicMissionSelectView {
        const int TierCount = 6;
        // Ranks 0..4 are the five mission rows; the sixth (id low digit 6) is the column tab.
        const int SlotsPerTier = 5;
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

        ClassicWindowView _view;
        int _tier = 1;
        int _tabPressed = -1;
        MissionCatalogEntry? _selected;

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

        public event Action<MissionCatalogEntry>? MissionChosen;
        public event Action? BackRequested;

        public List<ClassicDrawCommand> BuildCommands() {
            // Tabs are the bottom layer; the selected column's cards/header draw over them.
            var commands = new List<ClassicDrawCommand>(_tabCommands.Count + 256);
            commands.AddRange(_tabCommands);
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
                LastAction = "back";
                BackRequested?.Invoke();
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
            tier = Math.Clamp(tier, 0, TierCount - 1);
            if (tier == _tier && _view != null && focusFirst) {
                FocusFirstCard();
                return;
            }

            _tier = tier;
            _selected = Missions.FirstOrDefault();
            UpdateTabLayout();
            _view = BuildView();
            if (focusFirst) {
                FocusFirstCard();
            }

            LastAction = "tier:" + tier;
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
            _view = BuildView();
            FocusFirstCard();
        }

        public bool ChooseSelected() {
            if (_selected == null) {
                return false;
            }

            MissionChosen?.Invoke(_selected);
            LastAction = "chosen:" + _selected.MissionId;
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
            _bestScores.Clear();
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
                    // Low digit 6 is the tier's collapsed tab, not a mission row.
                    _hidden.Add(card);
                    continue;
                }

                List<MissionCatalogEntry> missions = Missions.ToList();
                if (slot < missions.Count) {
                    _cardEntries[card.UnitName] = missions[slot];
                }
                // A tier with fewer than five routes keeps the empty slot visible; it is drawn as
                // the "not played" card instead of leaving a hole in the column.
            }

            var view = new ClassicWindowView(new[] { _document }, _templates, _tokens, _assets,
                entity => !_hidden.Contains(entity)) {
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
                           control.Entity.GetInt("id", 0) % 10 is >= 1 and <= 5) {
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
                LastAction = "back";
                BackRequested?.Invoke();
                return;
            }

            if (_cardEntries.TryGetValue(control.Entity.UnitName, out MissionCatalogEntry? entry)) {
                _selected = entry;
                ApplySelectedFlags();
                LastAction = "select:" + entry.MissionId;
                _view.Invalidate();
            }
        }

        void OnBack() {
            LastAction = "back";
            BackRequested?.Invoke();
        }

        void SyncSelection() {
            ClassicControl? focused = _view.FocusedControl;
            if (focused == null) {
                return;
            }

            if (_cardEntries.TryGetValue(focused.Entity.UnitName, out MissionCatalogEntry? entry) &&
                (_selected == null || _selected.MissionId != entry.MissionId)) {
                _selected = entry;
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

            float offsetX = area.Width / cropWidth * (x - left);
            float offsetY = area.Height / cropHeight * (y - bottom);
            float drawWidth = area.Width * (overlayW / 1024f) / cropWidth;
            float drawHeight = area.Height * (overlayH / 1024f) / cropHeight;
            pml = $"<img src={mapPath} left={F(left)} right={F(right)} bottom={F(bottom)} " +
                  $"top={F(top)} xscale=stretch yscale=stretch>" +
                  $"<ret><offset hshift={F(offsetX)} vshift={F(offsetY)}>" +
                  $"<img src={overlay} width={F(drawWidth)} height={F(drawHeight)}>";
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
                    ? MissionBody(_selected).Replace("\n", "<br>", StringComparison.Ordinal)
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
                entity.GetInt("id", 0) % 10 is >= 1 and <= 5) {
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
