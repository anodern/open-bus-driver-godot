using System;
using BusDriver.Core;
using BusDriver.Core.Ui.Classic;
using BusDriver.Game;
using BusDriver.UI.Hud;
using BusDriver.UI.Map;
using Godot;

namespace BusDriver.UI.Classic {
    /// <summary>
    /// Draws the classic HUD over a gameplay scene and follows a <see cref="GameHudView"/>'s last
    /// snapshot. This keeps the classic backend presentation-only: the modern HUD stays the snapshot
    /// producer (route/scoring/door state) and is hidden while this layer is active.
    /// </summary>
    public partial class ClassicHudOverlay : CanvasLayer {
        ClassicUiAssets? _assets;
        ClassicHudView? _view;
        ClassicWindowCanvas? _canvas;
        GameHudSnapshot _last;
        bool _hasLast;
        bool _showMap;

        public GameHudView? Source { get; set; }

        /// <summary>Route/vehicle source for the original bottom-left minimap.</summary>
        public RouteDriveController? Controller { get; set; }

        /// <summary>Road extract drawn by the minimap; null keeps the authored stop line.</summary>
        public RoadMapData? RoadMap { get; set; }

        /// <summary>Classic-HUD option that reveals the authored map group (default on).</summary>
        public const string ShowMapCvar = "g_show_map_classic";

        public bool MapVisible => _showMap;

        public override void _Ready() {
            Layer = 10;
            ProcessMode = ProcessModeEnum.Always;

            if (!GamePaths.Vfs.Exists(ClassicUiScreens.GameHud)) {
                GD.PushWarning("[classic-ui] ghud.sii missing; classic HUD disabled");
                QueueFree();
                return;
            }

            try {
                _assets = new ClassicUiAssets();
                var tokens = new ClassicUiTokens(UiL10n.Locale);
                ClassicUiTemplateSet templates = ClassicUiTemplateSet.LoadDefaults();
                _view = new ClassicHudView(templates, tokens, _assets);
                _view.SetMapSource(Controller, RoadMap);
                _showMap = UiSettings.GetBool(ShowMapCvar, true);
                _view.SetShowMap(_showMap);
                _canvas = new ClassicWindowCanvas {
                    Name = "ClassicHudCanvas",
                    Assets = _assets,
                    Background = new Color(0, 0, 0, 0),
                    MouseFilter = Control.MouseFilterEnum.Ignore,
                    MiniMapPainter = _view.MiniMap,
                    ScrollTextPainter = _view.ScrollPainter,
                };
                _canvas.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
                AddChild(_canvas);
                if (Source != null) {
                    Apply(Source.LastSnapshot);
                }
            } catch (Exception e) {
                GD.PushWarning($"[classic-ui] classic HUD unavailable: {e.Message}");
                QueueFree();
            }
        }

        public override void _Process(double delta) {
            if (_view == null || _canvas == null || Source == null) {
                return;
            }

            bool showMap = UiSettings.GetBool(ShowMapCvar, true);
            if (showMap != _showMap) {
                _showMap = showMap;
                if (_view.SetShowMap(showMap)) {
                    _canvas.SetCommands(_view.BuildCommands());
                }
            }

            GameHudSnapshot snapshot = Source.LastSnapshot;
            _view.MiniMap.UpdateView(delta, snapshot.SpeedMs);
            if (!_hasLast || Changed(_last, snapshot)) {
                Apply(snapshot);
            } else if (_showMap) {
                // The route/vehicle moves continuously; the map command resolves that state at draw
                // time, so only a redraw (not a full command rebuild) is needed.
                _canvas.QueueRedraw();
            }
        }

        void Apply(GameHudSnapshot snapshot) {
            if (_view == null || _canvas == null) {
                return;
            }

            _last = snapshot;
            _hasLast = true;
            _view.Apply(snapshot);
            _canvas.SetCommands(_view.BuildCommands());
        }

        static bool Changed(GameHudSnapshot a, GameHudSnapshot b) =>
            a.MissionId != b.MissionId || a.NextStopIndex != b.NextStopIndex ||
            a.NextStopLabel != b.NextStopLabel || a.PassengersOnBoard != b.PassengersOnBoard ||
            a.SpeedMs != b.SpeedMs || a.ElapsedSeconds != b.ElapsedSeconds ||
            a.TimeLimit != b.TimeLimit || a.DisplayedScorePercent != b.DisplayedScorePercent ||
            a.ScorePoints != b.ScorePoints || a.TotalScore != b.TotalScore ||
            a.ScoreLogCount != b.ScoreLogCount ||
            a.EngineRpm != b.EngineRpm || a.Gear != b.Gear ||
            a.BrakeFraction != b.BrakeFraction || a.LongitudinalG != b.LongitudinalG ||
            a.DistanceToNextStop != b.DistanceToNextStop ||
            a.Message != b.Message || a.Finished != b.Finished;
    }
}
