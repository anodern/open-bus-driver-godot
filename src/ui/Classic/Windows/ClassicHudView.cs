using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using BusDriver.Core.Game;
using BusDriver.Core.Ui.Classic;
using BusDriver.Game;
using BusDriver.UI.Hud;
using BusDriver.UI.Map;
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
        readonly ClassicMiniMapPainter _miniMap = new();
        readonly ClassicMessageScrollPainter _scrollPainter = new();
        readonly Queue<HudScoreMessage> _pendingMessages = new();
        ClassicWindowView _view;
        GameHudSnapshot _snapshot;
        bool _hasSnapshot;
        bool _showMap;
        int _scoreLogSeen;
        HudScoreMessage? _activePopup;
        float _popupStartedAt;
        HudScoreMessage? _activeScroll;
        float _scrollStartedAt;
        float _scrollDuration;
        float _scrollStartX;
        float _scrollWindowWidth = 586f;
        string _faceValue = "0";
        int _realtimeScorePoints;
        float _faceResetAt;

        const float PopupDurationSeconds = 1f;
        const float PopupMaxScale = 1.8f;
        const float ScrollPixelsPerSecond = 100f;
        const float ScrollMinimumSeconds = 5.86f;

        /// <summary>Braking deceleration mapped to the right end of the original brake bar (g).</summary>
        public const float ClassicBrakeFullScaleG = 0.4f;
        const float ScrollStaleSeconds = 5f;

        sealed class HudScoreMessage {
            public string ScrollText = string.Empty;
            public string PopupText = string.Empty;
            public int PopupPriority;
            public float EnqueuedAt;
        }

        public ClassicHudView(ClassicUiTemplateSet templates, ClassicUiTokens tokens,
            ClassicUiAssets assets) {
            _templates = templates;
            _tokens = tokens;
            _assets = assets;
            _document = ClassicUiDocument.Load(ClassicUiScreens.GameHud);
            ClassicUiEntity? scrollPortal = _document.Units.Values.FirstOrDefault(entity =>
                entity.ClassName == "ui::portal" && entity.GetInt("id", 0) == 350);
            if (scrollPortal != null && scrollPortal.TryGetCoords(out ClassicUiRect portalRect) &&
                portalRect.Width > 0f) {
                _scrollWindowWidth = portalRect.Width;
            }

            _view = BuildView();
        }

        public GameHudSnapshot Snapshot => _snapshot;
        public bool HasSnapshot => _hasSnapshot;

        /// <summary>The live minimap painter bound to the HUD canvas.</summary>
        public ClassicMiniMapPainter MiniMap => _miniMap;

        /// <summary>The live LED description painter bound to the HUD canvas.</summary>
        public ClassicMessageScrollPainter ScrollPainter => _scrollPainter;

        /// <summary>Whether the original <c>map</c> group (classic navigation-map option) is visible.</summary>
        public bool ShowMap => _showMap;
        public bool Dirty => _view.Dirty;

        public void Apply(GameHudSnapshot snapshot) {
            bool first = !_hasSnapshot;
            _snapshot = snapshot;
            _hasSnapshot = true;
            if (first) {
                // Switching to the classic HUD mid-mission must not replay the whole ledger.
                _scoreLogSeen = snapshot.ScoreLogCount;
            } else {
                ConsumeScoreLog(snapshot);
            }

            UpdateMessageTimers(snapshot.ElapsedSeconds);
            _view = BuildView();
        }

        /// <summary>
        /// Binds the route/road data used by the original minimap. The classic HUD is presentation
        /// only: the controller and the extracted road network stay owned by the gameplay scene.
        /// </summary>
        public void SetMapSource(RouteDriveController? controller, RoadMapData? roads) {
            _miniMap.Controller = controller;
            _miniMap.Roads = roads;
        }

        /// <summary>Shows/hides the authored <c>map</c> group (classic navigation-map option, default on).</summary>
        public bool SetShowMap(bool visible) {
            if (_showMap == visible) {
                return false;
            }

            _showMap = visible;
            _view = BuildView();
            return true;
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

        /// <summary>Test helper: the resolved value of a ghud slot by numeric id.</summary>
        public string? TextForId(int id) {
            foreach (ClassicUiEntity entity in _document.Units.Values) {
                if (entity.GetInt("id", 0) == id) {
                    return ResolveValue(entity);
                }
            }

            return null;
        }

        ClassicWindowView BuildView() {
            _hidden.Clear();
            HideTreeNamed("MissionEnd");
            HideTreeNamed("HiScore");
            if (!_showMap) {
                HideTreeNamed("map");
            }

            HideTreeNamed("PIP-left");
            HideTreeNamed("PIP-right");
            HideTreeNamed("BusStop");
            // The original runtime modulates FaceOverlay to tint the driver-face icon; the raw data
            // is an opaque black 64×64 quad. Without the handler it paints a black square over the
            // face, so the static classic HUD hides it and keeps the face texture visible.
            HideTreeNamed("FaceOverlay");
            PrepareMessages();

            var view = new ClassicWindowView(new[] { _document }, _templates, _tokens, _assets,
                entity => !_hidden.Contains(entity)) {
                ValueOverride = ResolveValue,
            };
            foreach (ClassicUiEntity entity in _hidden) {
                view.HiddenEntities.Add(entity);
            }

            ApplyBrakeIndicator(view);
            ApplyScoreLabelOrder(view);
            ApplyFaceOrder(view);
            ApplyMessageScreenOffset(view);
            return view;
        }

        /// <summary>
        /// The original <c>TextOverlay</c> group paints the panel fill and barrel cells in one
        /// subtree whose highest child layer sorts after the authored "points"/"total score"
        /// labels, hiding them behind the fill. Keep both labels above that subtree.
        /// </summary>
        void ApplyScoreLabelOrder(ClassicWindowView view) {
            foreach (ClassicUiEntity entity in _document.Units.Values) {
                string value = entity.Get("value");
                if (value.Contains("@@ui_hud_score@@", StringComparison.Ordinal) ||
                    value.Contains("@@ui_hud_total_score@@", StringComparison.Ordinal)) {
                    view.Animate(entity).LayerOverride = 3;
                }
            }
        }

        /// <summary>
        /// The driver-face emoticon (id 2150) is a sibling of the score TextOverlay group and
        /// otherwise sits under that group's opaque panel fill. Raise it so the grey/red/green
        /// face is visible; the face texture itself is selected by <see cref="ResolveValue"/>.
        /// </summary>
        void ApplyFaceOrder(ClassicWindowView view) {
            ClassicUiEntity? face = _document.Units.Values.FirstOrDefault(entity =>
                entity.GetInt("id", 0) == 2150);
            if (face != null) {
                view.Animate(face).LayerOverride = 3;
            }
        }

        /// <summary>
        /// Moves the authored <c>Jerk</c> needle (id 210) along its brake scale. The original data
        /// stores only the neutral position; the runtime offset is now driven by the measured body
        /// longitudinal deceleration (g), so the needle travels left (no braking) to right (0.4 g
        /// and above) along the green→red brake gradient.
        /// </summary>
        void ApplyBrakeIndicator(ClassicWindowView view) {
            ClassicUiEntity? marker = _document.Units.Values.FirstOrDefault(entity =>
                entity.GetInt("id", 0) == 210);
            if (marker?.Parent == null || !marker.Parent.TryGetCoords(out ClassicUiRect bar) ||
                !marker.TryGetCoords(out ClassicUiRect markerArea)) {
                return;
            }

            // Negative longitudinal g is braking. The classic brake bar is a 0..full-scale
            // deceleration gauge: left = coasting, right = at/above the full-scale deceleration.
            float decelerationG = Math.Max(0f, -_snapshot.LongitudinalG);
            float fraction = Math.Clamp(decelerationG / ClassicBrakeFullScaleG, 0f, 1f);
            const float inset = 4f;
            float travel = Math.Max(0f, bar.Width - inset * 2f - markerArea.Width);
            float targetLeft = bar.Left + inset + fraction * travel;
            view.Animate(marker).OffsetX = targetLeft - markerArea.Left;
        }

        /// <summary>
        /// Keeps the message LED screen the original gameplay path uses: the 592x64 light
        /// background/grid/frame around <c>ScaledMessage</c>, the scaled popup text and the
        /// <c>scroll.sii</c> portal. The large top panel, cancel text and Yes/No buttons belong to
        /// the mission-cancel confirmation and stay hidden.
        /// </summary>
        void PrepareMessages() {
            ClassicUiEntity? messages = _document.Units.Values.FirstOrDefault(entity =>
                string.Equals(entity.Get("name"), "Messages", StringComparison.Ordinal));
            if (messages == null) {
                return;
            }

            foreach (ClassicUiEntity child in messages.Children) {
                bool keep = child.ClassName == "ui::portal" ||
                            string.Equals(child.Get("name"), "ScaledMessage", StringComparison.Ordinal) ||
                            IsSmallMessageLedUnit(child);
                if (!keep) {
                    HideTree(child);
                }
            }
        }

        /// <summary>
        /// The authored driving message strip sits at screen y 234 in the 2020 data. The original
        /// runtime slides the whole <c>Messages</c> group up by 226 px while driving, putting the
        /// LED strip at the very top (8..72). The authored 466..768 group is the mid/low position
        /// used while the mission-cancel dialog is up; this port has no classic cancel dialog, so
        /// the driving position is always the top one.
        /// </summary>
        void ApplyMessageScreenOffset(ClassicWindowView view) {
            ClassicUiEntity? messages = _document.Units.Values.FirstOrDefault(entity =>
                string.Equals(entity.Get("name"), "Messages", StringComparison.Ordinal));
            if (messages != null) {
                view.Animate(messages).OffsetY = -226f;
            }
        }

        static bool IsSmallMessageLedUnit(ClassicUiEntity entity) {
            // The confirmation dialog reuses the same Light bcg/Light mask/frame names at the top
            // of the Messages group; the normal message strip is the lower 64 px unit.
            if (entity.GetFloat("coords_t", 0f) > 600f) {
                return false;
            }

            string name = entity.Get("name");
            if (string.Equals(name, "Light bcg", StringComparison.Ordinal) ||
                string.Equals(name, "Light mask", StringComparison.Ordinal)) {
                return true;
            }

            return entity.ClassName == "ui::frame_common";
        }

        void ConsumeScoreLog(in GameHudSnapshot snapshot) {
            int count = snapshot.ScoreLogCount;
            if (count <= 0) {
                _scoreLogSeen = 0;
                return;
            }

            if (_scoreLogSeen > count || snapshot.ScoreLog == null) {
                _scoreLogSeen = count;
                return;
            }

            for (int i = _scoreLogSeen; i < count; i++) {
                ScoreLogEntry entry = snapshot.ScoreLog[i];
                if (!entry.Accepted) {
                    continue;
                }

                string description = DescribeEvent(entry.Event, snapshot);
                if (description.Length == 0) {
                    continue;
                }

                int points = entry.Points;
                UpdateFace(points, snapshot.ElapsedSeconds);
                string scrollText = points == 0
                    ? description
                    : description + " " + FormatSigned(points);
                string popupText = points == 0 ? string.Empty : FormatPopup(points);
                (_, int priority) = MessageInfo(entry.Event);
                var message = new HudScoreMessage {
                    ScrollText = scrollText,
                    PopupText = popupText,
                    PopupPriority = priority,
                    EnqueuedAt = snapshot.ElapsedSeconds,
                };
                _pendingMessages.Enqueue(message);

                if (popupText.Length > 0 &&
                    (_activePopup == null || PopupExpired(snapshot.ElapsedSeconds) ||
                     priority > _activePopup.PopupPriority)) {
                    _activePopup = message;
                    _popupStartedAt = snapshot.ElapsedSeconds;
                }
            }

            _scoreLogSeen = count;
        }

        /// <summary>
        /// Driver-face state from the original score dispatcher: grey neutral (0), green bonus (1),
        /// red penalty (2). A non-zero event keeps its colour for three seconds, then the face
        /// returns to grey.
        /// </summary>
        void UpdateFace(int points, float now) {
            _realtimeScorePoints = points;
            if (points > 0) {
                _faceValue = "1";
                _faceResetAt = now + 3f;
            } else if (points < 0) {
                _faceValue = "2";
                _faceResetAt = now + 3f;
            } else {
                _faceValue = "0";
                _faceResetAt = 0f;
            }
        }

        static string DescribeEvent(ScoreEvent scoreEvent, in GameHudSnapshot snapshot) {
            (string key, _) = MessageInfo(scoreEvent);
            string text = string.IsNullOrEmpty(key) ? string.Empty : UiL10n.Tr(key);
            if (scoreEvent == ScoreEvent.StopArrived &&
                !string.IsNullOrWhiteSpace(snapshot.NextStopLabel)) {
                text = text.Length > 0
                    ? text + " " + snapshot.NextStopLabel
                    : snapshot.NextStopLabel;
            }

            return text.Trim();
        }

        static string FormatPopup(int points) {
            string label = UiL10n.Tr(points > 0 ? "ui_bonus" : "ui_penalty");
            return label + " " + FormatSigned(points);
        }

        static string FormatSigned(int points) =>
            points.ToString("+0;-0;0", CultureInfo.InvariantCulture);

        /// <summary>
        /// Event id → original description token and popup priority from the score dispatcher
        /// switch. Priorities 0/1/2 match the retail popup replacement rule: a higher-priority
        /// event may replace the currently visible popup, a lower one only adds a scroll line.
        /// </summary>
        static (string Key, int PopupPriority) MessageInfo(ScoreEvent scoreEvent) => scoreEvent switch {
            ScoreEvent.VariableStopPenalty => ("ui_passengers_leave_penalty", 1),
            ScoreEvent.MissedCheckpoint => ("ui_passengers_enter_penalty", 1),
            ScoreEvent.LateSegment => ("ui_follow_time_table", 2),
            ScoreEvent.SchedulePressure => ("ui_driving_offence", 2),
            ScoreEvent.ArrivalRewardUnexposed => ("ui_great_next_stop", 0),
            ScoreEvent.StopArrived => ("ui_great_next_stop_name", 0),
            ScoreEvent.StopArrivedAlt => ("ui_great_next_checkpoint", 0),
            ScoreEvent.TrafficLightPenalty => ("ui_use_blinkers", 0),
            ScoreEvent.ActorReward => ("ui_great_blinkers", 0),
            ScoreEvent.TrafficReward => ("ui_great_blinkers_road", 0),
            ScoreEvent.TrafficManeuverPenalty => ("ui_follow_chopper", 0),
            ScoreEvent.MinorPenalty => ("ui_open_door_penalty", 0),
            ScoreEvent.Collision => ("ui_intensive_braking", 1),
            ScoreEvent.VariableRulePenalty => ("ui_driving_offence", 1),
            ScoreEvent.TrafficViolation => ("ui_red_light_offence", 2),
            ScoreEvent.TrafficRuleObeyed => ("ui_green_light_bonus", 1),
            ScoreEvent.VariableRuleReward => ("ui_bonus", 2),
            ScoreEvent.MileageNoCrash => ("ui_mile_without_crash", 0),
            ScoreEvent.MileageNoOffence => ("ui_mile_without_offence", 0),
            ScoreEvent.MileageNoUnhappy => ("ui_mile_without_unhappy", 0),
            ScoreEvent.Mileage => ("ui_mile_without_any", 1),
            ScoreEvent.VariableRewardUnexposed => ("ui_perfect_stop_bonus", 0),
            ScoreEvent.OpenDoorHint => ("ui_open_door_penalty", 2),
            _ => (string.Empty, 0),
        };

        bool PopupExpired(float now) =>
            _activePopup == null || now - _popupStartedAt >= PopupDurationSeconds;

        void UpdateMessageTimers(float now) {
            if (_faceResetAt > 0f && now >= _faceResetAt) {
                _faceValue = "0";
                _realtimeScorePoints = 0;
                _faceResetAt = 0f;
            }

            if (_activePopup != null && now - _popupStartedAt >= PopupDurationSeconds) {
                _activePopup = null;
            }

            if (_activeScroll == null) {
                DropStaleMessages(now);
                if (_pendingMessages.Count > 0) {
                    StartScroll(_pendingMessages.Dequeue(), now);
                }
            } else if (now - _scrollStartedAt >= _scrollDuration) {
                _activeScroll = null;
                DropStaleMessages(now);
                if (_pendingMessages.Count > 0) {
                    StartScroll(_pendingMessages.Dequeue(), now);
                }
            }

            UpdateScrollPainter(now);
        }

        void DropStaleMessages(float now) {
            while (_pendingMessages.Count > 0 &&
                   now - _pendingMessages.Peek().EnqueuedAt > ScrollStaleSeconds) {
                _pendingMessages.Dequeue();
            }
        }

        void StartScroll(HudScoreMessage message, float now) {
            float width = MeasureScrollText(message.ScrollText);
            _activeScroll = message;
            _scrollStartedAt = now;
            _scrollDuration = MathF.Max(width / ScrollPixelsPerSecond, ScrollMinimumSeconds);
            _scrollStartX = -width;
            _scrollPainter.Color = new ClassicUiColor(255, 255, 255, 255);
        }

        float MeasureScrollText(string text) {
            ClassicFontFace? face = _assets.GetFace(ClassicMessageScrollPainter.FontPath);
            if (face != null && !string.IsNullOrEmpty(text)) {
                return face.Info.MeasureText(text, 1);
            }

            return Math.Max(0, text.Length * 25);
        }

        void UpdateScrollPainter(float now) {
            if (_activeScroll == null) {
                _scrollPainter.Text = string.Empty;
                _scrollPainter.OffsetX = 0f;
                return;
            }

            float progress = _scrollDuration > 0f
                ? Math.Clamp((now - _scrollStartedAt) / _scrollDuration, 0f, 1f)
                : 1f;
            float endX = _scrollWindowWidth;
            _scrollPainter.Text = _activeScroll.ScrollText;
            _scrollPainter.OffsetX = _scrollStartX + (endX - _scrollStartX) * progress;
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
            int id = entity.GetInt("id", 0);

            // Top-left "points" shows the latest score event for three seconds (like the face),
            // then returns to 0000; the top-right total score keeps the running mission total.
            if (id is >= 2100 and <= 2130 && (id - 2100) % 10 == 0) {
                char[] digits = FormatBarrelValue(_realtimeScorePoints, 4);
                return digits[3 - (id - 2100) / 10].ToString();
            }

            if (id is >= 2200 and <= 2240 && (id - 2200) % 10 == 0) {
                char[] digits = FormatBarrelValue(_snapshot.TotalScore, 5);
                return digits[4 - (id - 2200) / 10].ToString();
            }

            // Gear slot next to the speed digits (led_inv font: N / R / 1..N).
            if (id == 250) {
                return string.IsNullOrEmpty(_snapshot.GearLabel) ? "N" : _snapshot.GearLabel;
            }

            // Tachometer needle. ClassicWindowView turns this value into the authored angle.
            if (id == 220) {
                return _snapshot.EngineRpm.ToString("0", CultureInfo.InvariantCulture);
            }

            // Driver-face emoticon: 0 grey / 1 green bonus / 2 red penalty.
            if (id == 2150) {
                return _faceValue;
            }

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

            if (name == "ScaledMessage") {
                string? popup = ResolvePopupValue();
                if (popup != null) {
                    return popup;
                }

                if (!string.IsNullOrWhiteSpace(_snapshot.Message)) {
                    return "1|FFFFFFFF|" + _snapshot.Message;
                }

                return null;
            }

            if (id is 2000 or 2010 or 2020) {
                // The original distance readout is split across three barrel digit slots:
                // 2020 = whole km, 2010 = tenths, 2000 = hundredths; the authored decimal dot is a
                // separate 4×4 white.mat element in the map group.
                int meters = Math.Max(0, (int)MathF.Round(
                    _hasSnapshot ? _snapshot.DistanceToNextStop : 0f));
                int hundredths = Math.Clamp((meters + 5) / 10, 0, 9999);
                return id switch {
                    2020 => (hundredths / 100).ToString(CultureInfo.InvariantCulture),
                    2010 => ((hundredths / 10) % 10).ToString(CultureInfo.InvariantCulture),
                    2000 => (hundredths % 10).ToString(CultureInfo.InvariantCulture),
                    _ => null,
                };
            }

            return null;
        }

        /// <summary>
        /// The original popup grows from scale 1 to 1.8 over 1 s and fades out in the second half.
        /// It is written as the <c>txt.16</c> argument triplet (<c>scale|AARRGGBB|text</c>).
        /// </summary>
        string? ResolvePopupValue() {
            if (_activePopup == null || _activePopup.PopupText.Length == 0) {
                return null;
            }

            float progress = Math.Clamp(
                (_snapshot.ElapsedSeconds - _popupStartedAt) / PopupDurationSeconds, 0f, 1f);
            float scale = 1f + (PopupMaxScale - 1f) * progress;
            float alpha = progress < 0.5f ? 1f : MathF.Max(0f, 1f - (progress - 0.5f) * 2f);
            int alphaByte = Math.Clamp((int)MathF.Round(alpha * 255f), 0, 255);
            string color = alphaByte.ToString("X2", CultureInfo.InvariantCulture) + "FFFFFF";
            return scale.ToString("0.###", CultureInfo.InvariantCulture) + "|" + color + "|" +
                   _activePopup.PopupText;
        }

        /// <summary>
        /// Formats a signed score into fixed-width barrel slots. Non-negative values keep leading
        /// zeros (matching the original 0000 display); a negative value uses the '-' glyph of the
        /// barrel font and clamps its magnitude to the remaining slots.
        /// </summary>
        static char[] FormatBarrelValue(int value, int width) {
            if (value >= 0) {
                int max = width >= 9 ? int.MaxValue : (int)MathF.Pow(10f, width) - 1;
                int clamped = Math.Min(value, max);
                return clamped.ToString("D" + width, CultureInfo.InvariantCulture).ToCharArray();
            }

            int limit = (int)MathF.Pow(10f, width - 1) - 1;
            int magnitude = Math.Min(-value, limit);
            return ("-" + magnitude.ToString("D" + (width - 1), CultureInfo.InvariantCulture)).ToCharArray();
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
