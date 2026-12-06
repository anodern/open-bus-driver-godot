using System;
using System.Collections.Generic;
using System.Globalization;
using BusDriver.Core.Game;
using BusDriver.Core.Ui.Classic;

namespace BusDriver.UI.Classic {
    /// <summary>
    /// Classic mission-result page rendered from the original <c>/ui/ghud.sii</c>
    /// <c>MissionEnd</c> group. The group is part of the shipped HUD data (right-hand panel with the
    /// four scoring rows, the grand total and the six high-score rows); the normal driving HUD hides
    /// it, this view keeps only that subtree and supplies its runtime values.
    ///
    /// <para>Data stays presentation-only: the caller passes the debriefing, the pending high-score
    /// rank and the formatted board rows. Name entry reuses the original <c>inp.0</c> input lines;
    /// the overlay above owns the keyboard and calls <see cref="Append"/> / <see cref="Backspace"/>.</para>
    /// </summary>
    public sealed class ClassicResultView {
        // Original ghud.sii ids used by the result panel.
        public const int TitleId = 705;
        public const int TotalId = 3044;
        const int FirstRowLabelId = 3000;
        const int FirstRowCounterId = 3002;
        const int FirstRowAmountId = 3004;
        const int FirstRowEqualsId = 3006;
        const int RowStride = 10;
        const int FirstHighScoreRowId = 3100;
        const int HighScoreRowCount = 6;
        const int FirstInputGroupId = 3200;
        const int FirstInputLineId = 3201;

        /// <summary>Name length limit used by the original high-score prompt.</summary>
        public const int NameMaxLength = 24;

        readonly ClassicUiDocument _document;
        readonly ClassicWindowView _view;
        readonly HashSet<ClassicUiEntity> _hidden = new();
        readonly HashSet<ClassicUiEntity> _alwaysHidden = new();
        readonly Dictionary<int, string> _values = new();
        readonly Dictionary<int, ClassicUiEntity> _byId = new();
        readonly Dictionary<int, ClassicUiEntity> _inputGroups = new();
        readonly Dictionary<int, ClassicUiEntity> _inputLines = new();

        string[] _rows = Array.Empty<string>();
        string _name = string.Empty;
        bool _awaitingName;
        bool _prison;
        int _inputRank;

        public ClassicResultView(ClassicUiTemplateSet templates, ClassicUiTokens tokens, ClassicUiAssets assets) {
            _document = ClassicUiDocument.Load(ClassicUiScreens.GameHud);

            ClassicUiEntity? panel = FindByName("MissionEnd");
            if (panel == null) {
                throw new InvalidOperationException("ghud.sii has no MissionEnd group");
            }

            var keep = new HashSet<ClassicUiEntity>();
            for (ClassicUiEntity? current = panel; current != null; current = current.Parent) {
                keep.Add(current);
            }

            Collect(panel, keep);

            foreach (ClassicUiEntity entity in _document.Units.Values) {
                if (!keep.Contains(entity)) {
                    _alwaysHidden.Add(entity);
                }

                int id = entity.GetInt("id", 0);
                if (id == 0) {
                    continue;
                }

                _byId.TryAdd(id, entity);
                if (entity.ClassName == "ui::inputline_common") {
                    _inputLines.TryAdd(id, entity);
                } else if (entity.ClassName == "ui::group" &&
                           id >= FirstInputGroupId && id < FirstInputGroupId + HighScoreRowCount * 2) {
                    _inputGroups.TryAdd(id, entity);
                }
            }

            _view = new ClassicWindowView(new[] { _document }, templates, tokens, assets,
                entity => !_alwaysHidden.Contains(entity)) {
                ValueOverride = ResolveValue,
            };
        }

        /// <summary>Formatted board rows in the order the six <c>txt.20</c> slots expect.</summary>
        public string[] Rows => _rows;

        /// <summary>Current typed name (without the caret marker).</summary>
        public string Name => _name;

        /// <summary>True while the name row is being edited.</summary>
        public bool AwaitingName => _awaitingName;

        public int InputRank => _inputRank;

        /// <summary>Applies one debriefing snapshot and the current high-score board.</summary>
        public void Apply(RouteDebriefing? debriefing, int totalScore, bool awaitingName, int inputRank,
            string[]? rows, string? typedName) {
            _rows = rows is { Length: HighScoreRowCount } ? rows : EmptyRows();
            _awaitingName = awaitingName;
            _prison = debriefing?.ControllerKind == MissionControllerKind.Prison;
            _inputRank = Math.Clamp(inputRank, 0, HighScoreRowCount - 1);
            if (typedName != null) {
                _name = Normalize(typedName);
            }

            RebuildValues(debriefing, totalScore);
            RebuildHidden();
            _view.Invalidate();
        }

        public List<ClassicDrawCommand> BuildCommands() => _view.BuildCommands();

        public string? TextFor(int id) => _values.TryGetValue(id, out string? value) ? value : null;

        /// <summary>Appends one printable character to the pending name (no-op past the limit).</summary>
        public bool Append(char value) {
            if (!_awaitingName || char.IsControl(value) || value is '<' or '>' ||
                _name.Length >= NameMaxLength) {
                return false;
            }

            _name += value;
            RefreshInput();
            return true;
        }

        /// <summary>Removes the last character of the pending name.</summary>
        public bool Backspace() {
            if (!_awaitingName || _name.Length == 0) {
                return false;
            }

            _name = _name[..^1];
            RefreshInput();
            return true;
        }

        /// <summary>Replaces the pending name (values are sanitised the same way as typed input).</summary>
        public void SetName(string? value) {
            _name = Normalize(value ?? string.Empty);
            RefreshInput();
        }

        /// <summary>Builds the six <c>txt.20</c> argument strings for a save table.</summary>
        public static string[] FormatRows(HighScoreTable table) {
            var rows = new string[HighScoreRowCount];
            for (int i = 0; i < HighScoreRowCount; i++) {
                HighScoreEntry entry = i < table.Count ? table[i] : new HighScoreEntry();
                bool scored = entry.Score > 0;
                string player = scored && !string.IsNullOrWhiteSpace(entry.PlayerName)
                    ? entry.PlayerName
                    : MissionSaveStore.DefaultPlayerName;
                rows[i] = string.Create(CultureInfo.InvariantCulture,
                    $"{i + 1}|{player}|{entry.Score}");
            }

            return rows;
        }

        /// <summary>
        /// First table slot the pending score would occupy (0-based), or -1 when it is not inserted
        /// (non-positive score / below all six rows). Mirrors the original insertion rule.
        /// </summary>
        public static int PendingRank(HighScoreTable table, int score) {
            if (score <= 0) {
                return -1;
            }

            for (int i = 0; i < HighScoreRowCount; i++) {
                int existing = i < table.Count ? table[i].Score : 0;
                if (score >= existing) {
                    return i;
                }
            }

            return -1;
        }

        void RebuildValues(RouteDebriefing? debriefing, int totalScore) {
            _values.Clear();
            if (debriefing == null) {
                return;
            }

            // Row 1: passengers transported.
            _values[FirstRowLabelId] = "@@ui_passengers_transported@@";
            _values[FirstRowCounterId] = Integer(debriefing.PassengersTransported);
            _values[FirstRowAmountId] = Integer(debriefing.PassengersPoints);

            // Row 2: on-time bonus (percent on the left, points on the right).
            _values[FirstRowLabelId + RowStride] = "@@ui_mission_time@@";
            _values[FirstRowCounterId + RowStride] = Integer(debriefing.PunctualityScore) + "%";
            _values[FirstRowAmountId + RowStride] = Integer(debriefing.PunctualityPoints);

            // Row 3: driving bonus (event count / points).
            _values[FirstRowLabelId + RowStride * 2] = "@@ui_driving_bonus@@";
            _values[FirstRowCounterId + RowStride * 2] = Integer(debriefing.DrivingBonusCount);
            _values[FirstRowAmountId + RowStride * 2] = Integer(debriefing.DrivingBonusPoints);

            // Row 4: driving penalty (event count / signed points).
            _values[FirstRowLabelId + RowStride * 3] = "@@ui_driving_penalty@@";
            _values[FirstRowCounterId + RowStride * 3] = Integer(debriefing.DrivingPenaltyCount);
            _values[FirstRowAmountId + RowStride * 3] = Integer(-debriefing.DrivingPenaltyPoints);

            _values[TotalId] = Integer(totalScore);

            for (int i = 0; i < HighScoreRowCount; i++) {
                _values[FirstHighScoreRowId + i] = _rows[i];
            }

            RefreshInput();
        }

        void RefreshInput() {
            for (int i = 0; i < HighScoreRowCount; i++) {
                int lineId = FirstInputLineId + i * 2;
                _values[lineId] = _awaitingName && i == _inputRank
                    ? (_name.Length == 0 ? "_" : _name + "_")
                    : string.Empty;
            }

            _view.Invalidate();
        }

        void RebuildHidden() {
            _hidden.Clear();
            foreach (ClassicUiEntity entity in _alwaysHidden) {
                _hidden.Add(entity);
            }

            if (_prison) {
                HideId(FirstRowLabelId);
                HideId(FirstRowCounterId);
                HideId(FirstRowAmountId);
                HideId(FirstRowEqualsId);
            }

            for (int i = 0; i < HighScoreRowCount; i++) {
                int groupId = FirstInputGroupId + i * 2;
                if (_inputGroups.TryGetValue(groupId, out ClassicUiEntity? group) &&
                    !(_awaitingName && i == _inputRank)) {
                    _hidden.Add(group);
                }
            }

            _view.HiddenEntities.Clear();
            foreach (ClassicUiEntity entity in _hidden) {
                _view.HiddenEntities.Add(entity);
            }
        }

        string? ResolveValue(ClassicUiEntity entity) {
            int id = entity.GetInt("id", 0);
            return id != 0 && _values.TryGetValue(id, out string? value) ? value : null;
        }

        void HideId(int id) {
            if (_byId.TryGetValue(id, out ClassicUiEntity? entity)) {
                _hidden.Add(entity);
            }
        }

        static void Collect(ClassicUiEntity root, HashSet<ClassicUiEntity> keep) {
            keep.Add(root);
            foreach (ClassicUiEntity child in root.Children) {
                Collect(child, keep);
            }
        }

        ClassicUiEntity? FindByName(string name) {
            foreach (ClassicUiEntity entity in _document.Units.Values) {
                if (string.Equals(entity.Get("name"), name, StringComparison.Ordinal)) {
                    return entity;
                }
            }

            return null;
        }

        static string[] EmptyRows() {
            var rows = new string[HighScoreRowCount];
            for (int i = 0; i < HighScoreRowCount; i++) {
                rows[i] = string.Create(CultureInfo.InvariantCulture,
                    $"{i + 1}|{MissionSaveStore.DefaultPlayerName}|0");
            }

            return rows;
        }

        static string Normalize(string value) {
            var sb = new System.Text.StringBuilder(Math.Min(value.Length, NameMaxLength));
            foreach (char c in value) {
                if (sb.Length >= NameMaxLength) {
                    break;
                }

                if (!char.IsControl(c) && c is not '<' and not '>') {
                    sb.Append(c);
                }
            }

            return sb.ToString();
        }

        static string Integer(int value) => value.ToString(CultureInfo.InvariantCulture);
    }
}
