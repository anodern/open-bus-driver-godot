using System;
using System.Globalization;
using BusDriver.Core.Game;
using BusDriver.Game;
using BusDriver.UI.Map;
using Godot;

namespace BusDriver.UI.Hud;

/// <summary>
/// Compact bottom-right route advisor (300x336 design px): three stat cells, next stop / docking
/// block, one-line timetable strip and the road minimap. It is deliberately text-light: speed and
/// door state live in the vehicle gauge, and the verbose debug lines stay in the hidden
/// <see cref="GameHudView"/> labels used by the self-tests.
/// </summary>
public partial class RouteAdvisorView : Control {
    public const int DesignWidth = 300;
    public const int DesignHeight = 336;

    public const string StopsUnitKey = "ui_hud_stops_unit";
    public const string StopsUnitFallback = "stops";
    public const string SentKey = "ui_hud_sent_short";
    public const string SentFallback = "sent";
    public const string MissionKey = "ui_hud_mission_short";
    public const string MissionFallback = "mission";
    public const string RemainingKey = "ui_hud_remaining_short";
    public const string RemainingFallback = "left";
    public const string OnTimeKey = "ui_hud_on_time";
    public const string OnTimeFallback = "on time";
    public const string LateShortKey = "ui_hud_late_short";
    public const string LateShortFallback = "late";
    public const string CanOpenKey = "ui_hud_can_open_short";
    public const string CanOpenFallback = "can open";
    public const string AlignKey = "ui_hud_align_short";
    public const string AlignFallback = "align";

    static Color Panel => UiPalette.SurfacePanel;
    static Color Border => UiPalette.BorderSubtle;
    static Color Text => UiPalette.TextPrimary;
    static Color TextMuted => UiPalette.TextSecondary;
    static Color TextDim => UiPalette.TextMuted;
    static Color Gold => UiPalette.Accent;
    static Color Green => UiPalette.Success;
    static Color Red => UiPalette.Danger;
    static Color Track => UiPalette.Track;
    static Color White => UiPalette.TextPrimary;

    readonly UiMetrics _metrics;
    HudMiniMap _map = null!;
    StyleBoxFlat _panelStyle = null!;
    GameHudSnapshot _snapshot;
    RouteDriveController? _controller;
    bool _mobileCompact;
    float _mobileTopInset;

    public RouteAdvisorView(UiMetrics metrics) {
        _metrics = metrics;
        // Pass lets camera drags start over the panel; only the compact minimap tap is consumed.
        MouseFilter = MouseFilterEnum.Pass;
    }

    /// <summary>Raised when the compact minimap is tapped (the overlay opens the full route map).</summary>
    public event Action? MapRequested;

    /// <summary>
    /// Mobile layout: shrink the panel and pin it to the top-right below the touch toolbar so the
    /// bottom-right throttle/brake zone stays clear (docs/mobile-input-design.md §7).
    /// </summary>
    public bool MobileCompact {
        get => _mobileCompact;
        set {
            if (_mobileCompact == value) {
                return;
            }
            _mobileCompact = value;
            Layout(_metrics.ViewportSize);
        }
    }

    /// <summary>Top inset (real pixels) reserved by the touch toolbar in mobile compact mode.</summary>
    public float MobileTopInset {
        get => _mobileTopInset;
        set {
            if (Mathf.Abs(_mobileTopInset - value) < 0.5f) {
                return;
            }
            _mobileTopInset = value;
            if (_mobileCompact) {
                Layout(_metrics.ViewportSize);
            }
        }
    }

    /// <summary>Scale applied to the card in the mobile compact layout.</summary>
    public const float MobileCompactScale = 0.62f;

    public HudMiniMap MiniMap => _map;

    public void SetRoadMap(RoadMapData? roads) {
        _map?.SetRoadMap(roads);
    }

    public GameHudSnapshot Snapshot => _snapshot;

    public override void _Ready() {
        _panelStyle = new StyleBoxFlat {
            BgColor = Panel,
            BorderColor = Border,
            ShadowColor = UiPalette.Shadow,
            ShadowSize = _metrics.Px(14),
            ShadowOffset = new Vector2(0, _metrics.Px(4)),
        };
        _panelStyle.SetCornerRadiusAll(_metrics.Px(8));
        _panelStyle.SetBorderWidthAll(Mathf.Max(1, _metrics.Px(1)));

        _map = new HudMiniMap(_metrics) { Name = "MiniMap" };
        AddChild(_map);
        QueueRedraw();
    }

    public void Apply(in GameHudSnapshot snapshot, RouteDriveController? controller) {
        _snapshot = snapshot;
        _controller = controller;
        _map?.SetController(controller);
        QueueRedraw();
    }

    public void Layout(Vector2 viewport) {
        float s = _metrics.Scale;
        if (_mobileCompact) {
            s *= MobileCompactScale;
            Size = new Vector2(DesignWidth * s, DesignHeight * s);
            Position = new Vector2(
                viewport.X - _metrics.SafeMarginRight - _metrics.Px(12f) - Size.X,
                _mobileTopInset);
        } else {
            Size = new Vector2(DesignWidth * s, DesignHeight * s);
            Position = new Vector2(viewport.X - _metrics.Px(24) - Size.X, viewport.Y - _metrics.Px(24) - Size.Y);
        }
        if (_map != null) {
            _map.Position = new Vector2(12 * s, 148 * s);
            _map.Size = new Vector2(276 * s, 140 * s);
            _map.QueueRedraw();
        }
        QueueRedraw();
    }

    public override void _GuiInput(InputEvent @event) {
        if (!_mobileCompact) {
            return;
        }
        bool pressed = @event switch {
            InputEventScreenTouch touch => touch.Pressed,
            InputEventMouseButton { ButtonIndex: MouseButton.Left } button => button.Pressed,
            _ => false,
        };
        if (!pressed) {
            return;
        }
        Vector2 position = @event switch {
            InputEventScreenTouch touch => touch.Position,
            InputEventMouseButton button => button.Position,
            _ => Vector2.Zero,
        };
        Vector2 local = position;
        var mapRect = new Rect2(_map.Position, _map.Size);
        if (!mapRect.HasPoint(local)) {
            // Some Godot paths deliver viewport-space coordinates; accept both.
            local = position - GlobalPosition;
        }
        if (mapRect.HasPoint(local)) {
            AcceptEvent();
            MapRequested?.Invoke();
        }
    }

    public override void _Draw() {
        float s = Size.X / DesignWidth;
        if (s <= 0.001f) {
            return;
        }
        Font font = GetThemeDefaultFont() ?? ThemeDB.FallbackFont;
        DrawStyleBox(_panelStyle, new Rect2(0, 0, Size.X, Size.Y));

        if (!_snapshot.HasSession) {
            DrawCentered(font, new Vector2(Size.X * 0.5f, Size.Y * 0.42f),
                UiL10n.Tr("ui_hud_waiting", "waiting for route"), 12, TextMuted);
            return;
        }

        DrawStats(font, s);
        DrawNextStop(font, s);
        DrawSchedule(font, s);
        DrawFooter(font, s);
    }

    // ---------------------------------------------------------------- draw helpers

    void DrawStats(Font font, float s) {
        int valueSize = Font(s, 20);
        int unitSize = Font(s, 9);
        int subSize = Font(s, 9);

        // Score cell.
        DrawStar(new Vector2(20 * s, 24 * s), 5.6f * s, Gold);
        DrawText(font, new Vector2(33 * s, 31 * s), $"{_snapshot.DisplayedScorePercent}%", valueSize, Gold);
        DrawBar(16 * s, 38 * s, 76 * s, 2.5f * s, _snapshot.DisplayedScorePercent / 100f, White);
        string bonus = $"+{_snapshot.BonusPoints}";
        string penalty = $"-{_snapshot.PenaltyPoints}";
        DrawText(font, new Vector2(16 * s, 56 * s), bonus, subSize, Green);
        DrawText(font, new Vector2(48 * s, 56 * s), penalty, subSize, Red);

        // Route cell.
        DrawBus(new Vector2(112 * s, 24 * s), 5.6f * s, Text);
        int served = Mathf.Clamp(_snapshot.NextStopIndex, 0, Mathf.Max(_snapshot.StopCount, 0));
        int total = Mathf.Max(_snapshot.StopCount, 0);
        DrawText(font, new Vector2(125 * s, 31 * s), $"{served}/{total}", valueSize, Text);
        DrawPips(110 * s, 38 * s, total, served, s);

        // Passenger cell.
        DrawPerson(new Vector2(202 * s, 24 * s), 5.2f * s, TextMuted);
        string pax = $"{_snapshot.PassengersOnBoard}/{_snapshot.PassengerCapacity}";
        Vector2 paxSize = font.GetStringSize(pax, HorizontalAlignment.Left, -1, valueSize);
        DrawText(font, new Vector2(288 * s - paxSize.X, 31 * s), pax, valueSize, Text);
        DrawBar(200 * s, 38 * s, 88 * s, 2.5f * s,
            _snapshot.PassengerCapacity > 0 ? _snapshot.PassengersOnBoard / (float)_snapshot.PassengerCapacity : 0f,
            White);
        string sent = $"{UiL10n.Tr(SentKey, SentFallback)} {_snapshot.PassengersTransported}";
        Vector2 sentSize = font.GetStringSize(sent, HorizontalAlignment.Left, -1, subSize);
        DrawText(font, new Vector2(288 * s - sentSize.X, 56 * s), sent, subSize, TextDim);

        DrawLine(new Vector2(12 * s, 62 * s), new Vector2(288 * s, 62 * s), new Color("262c33"), 1);
    }

    void DrawNextStop(Font font, float s) {
        int caption = Font(s, 11);
        int value = Font(s, 17);
        int small = Font(s, 10);

        DrawPin(new Vector2(20 * s, 78 * s), 6.6f * s, Gold);
        DrawText(font, new Vector2(32 * s, 82 * s), UiL10n.Tr(GameHudView.KeyNextStop, "Next stop"), caption, TextMuted);
        string label = $"#{_snapshot.NextStopIndex + 1}  {CompactStopLabel(_snapshot.NextStopLabel)}";
        DrawText(font, new Vector2(96 * s, 85 * s), label, value, Text);
        string distance = $"{Mathf.RoundToInt(Mathf.Max(_snapshot.DistanceToNextStop, 0))} {UiL10n.Tr(GameHudView.KeyMeters, "m")}";
        Vector2 distSize = font.GetStringSize(distance, HorizontalAlignment.Left, -1, value);
        DrawText(font, new Vector2(288 * s - distSize.X, 85 * s), distance, value, Gold);

        string parking = $"{UiL10n.Tr(GameHudView.KeyParking, "Parking")} " +
            $"{Mathf.Max(_snapshot.DistanceToNextStop, 0):0.0} {UiL10n.Tr(GameHudView.KeyMeters, "m")} · " +
            $"{Mathf.Abs(_snapshot.StopAngleSignedDegrees):0.0}°";
        DrawText(font, new Vector2(32 * s, 106 * s), parking, caption, Text);
        string status = _snapshot.DockingReady
            ? UiL10n.Tr(CanOpenKey, CanOpenFallback)
            : _snapshot.DistanceToNextStop >= 0 && _snapshot.DistanceToNextStop <= _snapshot.ArrivalRadius
                ? UiL10n.Tr(AlignKey, AlignFallback)
                : UiL10n.Tr(GameHudView.KeyApproach, "approach");
        Color statusColor = _snapshot.DockingReady ? Green : Gold;
        Vector2 statusSize = font.GetStringSize(status, HorizontalAlignment.Left, -1, small);
        DrawText(font, new Vector2(288 * s - statusSize.X, 106 * s), status, small, statusColor);

        DrawBar(12 * s, 112 * s, 276 * s, 3 * s, Mathf.Clamp(_snapshot.LegProgress, 0f, 1f), White);
    }

    void DrawSchedule(Font font, float s) {
        int caption = Font(s, 11);
        int small = Font(s, 10);
        DrawClock(new Vector2(20 * s, 132 * s), 4.8f * s, TextDim);

        string timetable = _snapshot.TimetableAvailable
            ? $"{UiL10n.Tr(GameHudView.KeySchedule, "Schedule")} {Mathf.Max(_snapshot.SegmentRemainingSeconds, 0):0}s"
            : UiL10n.Tr(GameHudView.KeyNoTimetable, "no timetable");
        DrawText(font, new Vector2(32 * s, 136 * s), timetable, caption, Text);

        string delta;
        Color deltaColor;
        if (_snapshot.SegmentLate) {
            delta = UiL10n.Tr(LateShortKey, LateShortFallback);
            deltaColor = Red;
        } else if (_snapshot.HasScheduleDelta) {
            float d = _snapshot.ScheduleDeltaSeconds;
            delta = $"{(d >= 0 ? "+" : "-")}{Mathf.Abs(d):0.0}s";
            deltaColor = d >= 0 ? Green : Red;
        } else {
            delta = UiL10n.Tr(OnTimeKey, OnTimeFallback);
            deltaColor = Green;
        }
        DrawText(font, new Vector2(136 * s, 136 * s), delta, small, deltaColor);

        string mission = $"{UiL10n.Tr(MissionKey, MissionFallback)} {FormatClock(_snapshot.ElapsedSeconds)}";
        Vector2 missionSize = font.GetStringSize(mission, HorizontalAlignment.Left, -1, small);
        DrawText(font, new Vector2(288 * s - missionSize.X, 136 * s), mission, small, TextDim);
    }

    void DrawFooter(Font font, float s) {
        DrawLine(new Vector2(12 * s, 300 * s), new Vector2(288 * s, 300 * s), new Color("262c33"), 1);
        int small = Font(s, 9);
        DrawText(font, new Vector2(12 * s, 320 * s), _snapshot.MissionId, small, TextDim);

        float left = Mathf.Max(_snapshot.TimeLimit - _snapshot.ElapsedSeconds, 0);
        string remaining = $"{UiL10n.Tr(RemainingKey, RemainingFallback)} " +
            $"{_snapshot.RemainingRouteDistance / 1000f:0.0} km · {FormatClock(left)}";
        Vector2 size = font.GetStringSize(remaining, HorizontalAlignment.Left, -1, small);
        DrawText(font, new Vector2(288 * s - size.X, 320 * s), remaining, small, TextDim);
    }

    int Font(float s, int designSize) => Mathf.Max(9, Mathf.RoundToInt(designSize * s));

    void DrawText(Font font, Vector2 baselineLeft, string text, int size, Color color) {
        DrawString(font, baselineLeft, text, HorizontalAlignment.Left, -1, size, color);
    }

    void DrawCentered(Font font, Vector2 center, string text, int designSize, Color color) {
        int size = Font(Size.X / DesignWidth, designSize);
        Vector2 measured = font.GetStringSize(text, HorizontalAlignment.Left, -1, size);
        DrawString(font, center + new Vector2(-measured.X * 0.5f, measured.Y * 0.35f), text,
            HorizontalAlignment.Left, -1, size, color);
    }

    void DrawBar(float x, float y, float width, float height, float fraction, Color color) {
        DrawRect(new Rect2(x, y, width, height), Track);
        float filled = Mathf.Clamp(fraction, 0f, 1f) * width;
        if (filled > 0) {
            DrawRect(new Rect2(x, y, filled, height), color);
        }
    }

    void DrawPips(float x, float y, int total, int served, float s) {
        int count = Mathf.Clamp(total, 0, 8);
        if (count <= 0) {
            return;
        }
        for (int i = 0; i < count; i++) {
            float px = x + i * 17 * s;
            Color color = i < served ? Gold : new Color("3a424a");
            DrawRect(new Rect2(px, y, 12 * s, 3 * s), color);
        }
    }

    void DrawStar(Vector2 c, float r, Color color) {
        Vector2[] pts = new Vector2[10];
        for (int i = 0; i < 10; i++) {
            float radius = i % 2 == 0 ? r : r * 0.44f;
            float angle = Mathf.DegToRad(-90 + i * 36);
            pts[i] = c + new Vector2(Mathf.Cos(angle), Mathf.Sin(angle)) * radius;
        }
        DrawPolyline(new[] { pts[0], pts[1], pts[2], pts[3], pts[4], pts[5], pts[6], pts[7], pts[8], pts[9], pts[0] },
            color, 1.2f);
    }

    void DrawBus(Vector2 c, float r, Color color) {
        DrawRect(new Rect2(c.X - r, c.Y - r * 0.8f, r * 2, r * 1.3f), color, false, 1.2f);
        DrawRect(new Rect2(c.X - r * 0.55f, c.Y - r * 0.45f, r * 0.4f, r * 0.4f), color, false, 1f);
        DrawRect(new Rect2(c.X + r * 0.05f, c.Y - r * 0.45f, r * 0.4f, r * 0.4f), color, false, 1f);
        DrawCircle(new Vector2(c.X - r * 0.6f, c.Y + r * 0.62f), r * 0.2f, color);
        DrawCircle(new Vector2(c.X + r * 0.6f, c.Y + r * 0.62f), r * 0.2f, color);
    }

    void DrawPerson(Vector2 c, float r, Color color) {
        DrawCircle(new Vector2(c.X, c.Y - r * 0.65f), r * 0.32f, color);
        DrawArc(new Vector2(c.X, c.Y + r * 0.45f), r * 0.7f, Mathf.DegToRad(190), Mathf.DegToRad(350),
            16, color, 1.2f, true);
    }

    void DrawPin(Vector2 c, float r, Color color) {
        DrawArc(new Vector2(c.X, c.Y - r * 0.3f), r * 0.7f, 0, Mathf.Tau, 16, color, 1.2f, true);
        DrawColoredPolygon(new[] {
            new Vector2(c.X - r * 0.5f, c.Y + r * 0.1f),
            new Vector2(c.X + r * 0.5f, c.Y + r * 0.1f),
            new Vector2(c.X, c.Y + r),
        }, color);
    }

    void DrawClock(Vector2 c, float r, Color color) {
        DrawArc(c, r, 0, Mathf.Tau, 20, color, 1.2f, true);
        DrawLine(c, new Vector2(c.X, c.Y - r * 0.55f), color, 1.2f, true);
        DrawLine(new Vector2(c.X, c.Y), new Vector2(c.X + r * 0.5f, c.Y + r * 0.2f), color, 1.2f, true);
    }

    static string CompactStopLabel(string? label) {
        if (string.IsNullOrWhiteSpace(label)) {
            return "-";
        }
        string value = label.Trim();
        int paren = value.IndexOf('(');
        if (paren > 0) {
            value = value[..paren].Trim();
        }
        return value.Length <= 10 ? value : value[..10];
    }

    static string FormatClock(float seconds) {
        int total = Mathf.Max(0, Mathf.RoundToInt(seconds));
        return string.Format(CultureInfo.InvariantCulture, "{0:00}:{1:00}", total / 60, total % 60);
    }
}
