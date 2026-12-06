using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using BusDriver.Core.Ui.Classic;
using BusDriver.UI.Hud;
using Godot;

namespace BusDriver.UI.Classic {
    /// <summary>
    /// Classic in-game HUD driven by the shared <see cref="GameHudSnapshot"/>. The original
    /// <c>ghud.sii</c> names the dynamic slots (<c>TimeLeft</c>, <c>TimeTable0..6</c>,
    /// <c>NumSit/NumStand/NumWait</c>, <c>Speed10/Speed1</c>, <c>TotalScore</c>, …); this adapter
    /// only supplies their text and hides the 2020 enhanced panels that belong to later phases.
    ///
    /// <para>It is a pure presentation view: no gameplay logic is duplicated here. Route sessions,
    /// scoring and save data stay in the shared layer.</para>
    /// </summary>
    public sealed class ClassicHudView {
        readonly ClassicUiDocument _document;
        readonly ClassicUiTemplateSet _templates;
        readonly ClassicUiTokens _tokens;
        readonly ClassicUiAssets _assets;
        readonly HashSet<ClassicUiEntity> _hidden = new();
        ClassicWindowView _view;
        GameHudSnapshot _snapshot;
        bool _hasSnapshot;

        public ClassicHudView(ClassicUiTemplateSet templates, ClassicUiTokens tokens,
            ClassicUiAssets assets) {
            _templates = templates;
            _tokens = tokens;
            _assets = assets;
            _document = ClassicUiDocument.Load(ClassicUiScreens.GameHud);
            _view = BuildView();
        }

        public GameHudSnapshot Snapshot => _snapshot;
        public bool HasSnapshot => _hasSnapshot;
        public bool Dirty => _view.Dirty;

        public void Apply(GameHudSnapshot snapshot) {
            _snapshot = snapshot;
            _hasSnapshot = true;
            _view = BuildView();
        }

        public List<ClassicDrawCommand> BuildCommands() => _view.BuildCommands();

        /// <summary>Test helper: the resolved text for a named ghud slot.</summary>
        public string? TextFor(string name) {
            foreach (ClassicUiEntity entity in _document.Units.Values) {
                if (string.Equals(entity.Get("name"), name, StringComparison.Ordinal)) {
                    return ResolveValue(entity);
                }
            }

            return null;
        }

        ClassicWindowView BuildView() {
            _hidden.Clear();
            HideTreeNamed("MissionEnd");
            HideTreeNamed("HiScore");
            HideTreeNamed("map");
            HideTreeNamed("PIP-left");
            HideTreeNamed("PIP-right");
            HideTreeNamed("BusStop");
            // The original runtime modulates FaceOverlay to tint the driver-face icon; the raw data
            // is an opaque black 64×64 quad. Without the handler it paints a black square over the
            // face, so the static classic HUD hides it and keeps the face texture visible.
            HideTreeNamed("FaceOverlay");
            HideMessagesExceptScaledMessage();

            var view = new ClassicWindowView(new[] { _document }, _templates, _tokens, _assets,
                entity => !_hidden.Contains(entity)) {
                ValueOverride = ResolveValue,
            };
            foreach (ClassicUiEntity entity in _hidden) {
                view.HiddenEntities.Add(entity);
            }

            return view;
        }

        void HideMessagesExceptScaledMessage() {
            ClassicUiEntity? messages = _document.Units.Values.FirstOrDefault(entity =>
                string.Equals(entity.Get("name"), "Messages", StringComparison.Ordinal));
            ClassicUiEntity? scaled = _document.Units.Values.FirstOrDefault(entity =>
                string.Equals(entity.Get("name"), "ScaledMessage", StringComparison.Ordinal));
            if (messages == null || scaled == null) {
                return;
            }

            var keep = new HashSet<ClassicUiEntity>();
            for (ClassicUiEntity? current = scaled; current != null && current != messages;
                 current = current.Parent) {
                keep.Add(current);
            }

            foreach (ClassicUiEntity child in messages.Children) {
                if (!keep.Contains(child)) {
                    HideTree(child);
                }
            }
        }

        void HideTreeNamed(string name) {
            foreach (ClassicUiEntity entity in _document.Units.Values) {
                if (string.Equals(entity.Get("name"), name, StringComparison.OrdinalIgnoreCase)) {
                    HideTree(entity);
                }
            }
        }

        void HideTree(ClassicUiEntity entity) {
            if (!_hidden.Add(entity)) {
                return;
            }

            foreach (ClassicUiEntity child in entity.Children) {
                HideTree(child);
            }
        }

        string? ResolveValue(ClassicUiEntity entity) {
            string name = entity.Get("name");
            if (name == "TimeLeft") {
                return FormatRemaining() + "|led";
            }

            if (name == "Time") {
                return FormatElapsed();
            }

            if (name == "TimeTable0") {
                return $"FFFFFFFF|{_snapshot.NextStopLabel}|{FormatClock(_snapshot.ElapsedSeconds)}";
            }

            if (name.StartsWith("TimeTable", StringComparison.Ordinal) && name.Length == 10) {
                return "FFFFFFFF| | ";
            }

            if (name == "NumSit") {
                return _snapshot.PassengersOnBoard.ToString(CultureInfo.InvariantCulture);
            }

            if (name == "NumStand") {
                return Math.Max(0, _snapshot.PassengersOnBoard - _snapshot.PassengerCapacity)
                    .ToString(CultureInfo.InvariantCulture);
            }

            if (name == "NumWait") {
                return "0";
            }

            if (name == "ProgressNum") {
                return (_snapshot.NextStopIndex + 1).ToString(CultureInfo.InvariantCulture);
            }

            if (name == "TotalScore") {
                return Math.Max(0, _snapshot.DisplayedScorePercent)
                    .ToString(CultureInfo.InvariantCulture);
            }

            if (name == "Speed10" || name == "Speed1") {
                int speed = (int)MathF.Round(_snapshot.SpeedMs * 3.6f);
                int digit = name == "Speed10" ? (speed / 10) % 10 : speed % 10;
                return digit.ToString(CultureInfo.InvariantCulture);
            }

            if (name == "ScaledMessage" && !string.IsNullOrWhiteSpace(_snapshot.Message)) {
                return "1|FFFFFFFF|" + _snapshot.Message;
            }

            return null;
        }

        string FormatRemaining() {
            int seconds = Math.Max(0, _snapshot.TimeLimit - (int)MathF.Round(_snapshot.ElapsedSeconds));
            return $"-{seconds / 60:00}:{seconds % 60:00}";
        }

        string FormatElapsed() => FormatClock(_snapshot.ElapsedSeconds);

        static string FormatClock(float seconds) {
            int value = Math.Max(0, (int)MathF.Round(seconds));
            return $"{value / 60:00}:{value % 60:00}";
        }
    }
}
