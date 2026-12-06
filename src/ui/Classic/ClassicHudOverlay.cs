using System;
using BusDriver.Core;
using BusDriver.Core.Ui.Classic;
using BusDriver.UI.Hud;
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

        public GameHudView? Source { get; set; }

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
                _canvas = new ClassicWindowCanvas {
                    Name = "ClassicHudCanvas",
                    Assets = _assets,
                    Background = new Color(0, 0, 0, 0),
                    MouseFilter = Control.MouseFilterEnum.Ignore,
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

            GameHudSnapshot snapshot = Source.LastSnapshot;
            if (!_hasLast || Changed(_last, snapshot)) {
                Apply(snapshot);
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
            a.Message != b.Message || a.Finished != b.Finished;
    }
}
