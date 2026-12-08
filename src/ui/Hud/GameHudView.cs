using System;
using System.Collections.Generic;
using System.Globalization;
using BusDriver.Core.Game;
using BusDriver.Core.Vehicle.Powertrain;
using BusDriver.Game;
using BusDriver.UI.Map;
using BusDriver.UI.Touch;
using BusDriver.Vehicle;
using Godot;

namespace BusDriver.UI.Hud;

/// <summary>
/// In-game route HUD (M3). Godot-native replacement for the legacy
/// <see cref="BusDriver.Game.RouteHud"/>: it renders the same information (route/next stop/parking
/// assist/schedule/passengers/doors/score/message/mission-finished block with high scores and the
/// player-name prompt) but is driven by a <see cref="GameHudSnapshot"/> view model and localizes all
/// visible text through <see cref="UiL10n"/>.
///
/// Usage in a gameplay scene:
/// <code>
/// var hud = new GameHudView();
/// AddChild(hud);
/// hud.Controller = routeController;
/// </code>
/// Gameplay code is never referenced from <c>src/ui/</c> framing code and the HUD never touches
/// project-wide theme settings: the theme lives on this instance's own root <see cref="Control"/>.
/// </summary>
public partial class GameHudView : CanvasLayer {
    public const int HudLayer = 10;
    public const int AdvisorDesignWidth = 300;
    public const int AdvisorDesignHeight = 336;

    // ---- i18n keys (English fallbacks are provided inline, see Check/Apply) --------------------
    public const string KeyRoute = "ui_hud_route";
    public const string KeyPhase = "ui_hud_phase";
    public const string KeyNextStop = "ui_hud_next_stop";
    public const string KeyParking = "ui_hud_parking";
    public const string KeySchedule = "ui_hud_schedule";
    public const string KeyPassengers = "ui_hud_passengers";
    public const string KeyDoors = "ui_hud_doors";
    public const string KeyScore = "ui_hud_score_label";
    public const string KeyDistance = "ui_hud_distance";
    public const string KeyAngle = "ui_hud_angle";
    public const string KeySpeed = "ui_hud_speed";
    public const string KeyHold = "ui_hud_hold";
    public const string KeyMeters = "ui_hud_meters";
    public const string KeySeconds = "ui_hud_seconds";
    public const string KeyMissionFinished = "ui_hud_mission_finished";
    public const string KeyServingStop = "ui_hud_serving";
    public const string KeyDwell = "ui_hud_dwell";
    public const string KeyHandbrake = "ui_hud_handbrake";
    public const string KeyHeld = "ui_hud_held";
    public const string KeyClosingDoors = "ui_hud_closing_doors";
    public const string KeyOpenBoard = "ui_hud_open_board";
    public const string KeyReady = "ui_hud_ready";
    public const string KeyAlignStop = "ui_hud_align_stop";
    public const string KeyApproach = "ui_hud_approach";
    public const string KeyNoTimetable = "ui_hud_no_timetable";
    public const string KeyLate = "ui_hud_late";
    public const string KeyToNextStop = "ui_hud_to_next_stop";
    public const string KeyVsPlan = "ui_hud_vs_plan";
    public const string KeyInBus = "ui_hud_in_bus";
    public const string KeyTransported = "ui_hud_transported";
    public const string KeyBonus = "ui_hud_bonus";
    public const string KeyPenalty = "ui_hud_penalty";
    public const string KeySaved = "ui_hud_saved";
    public const string KeyHighScores = "ui_hud_high_scores";
    public const string KeyNotRecorded = "ui_hud_not_recorded";
    public const string KeyTypeName = "ui_hud_type_name";
    public const string KeyNameHint = "ui_hud_name_hint";
    public const string KeyNamePlaceholder = "ui_hud_name_placeholder";
    public const string KeySaveScore = "ui_hud_save_score";
    public const string KeyDoorsClosed = "ui_hud_doors_closed";
    public const string KeyDoorsOpening = "ui_hud_doors_opening";
    public const string KeyDoorsOpen = "ui_hud_doors_open";
    public const string KeyDoorsClosing = "ui_hud_doors_closing";

    private static readonly string[] LineNames = {
        "Route", "NextStop", "Parking", "ParkingDetail", "Schedule", "Passengers", "Doors", "Score",
    };

    /// <summary>The route controller whose live state is rendered. Kept under the legacy name so
    /// <c>RouteHud</c> can wrap/subclass this view without touching its public surface.</summary>
    public RouteDriveController? Controller;

    public UiMetrics Metrics { get; } = new();

    public Theme? HudTheme { get; private set; }

    public Control? HudRoot { get; private set; }

    /// <summary>Number of times a <see cref="Label.Text"/> value was actually written. Used by the
    /// self-test to prove unchanged snapshots do not rebuild strings.</summary>
    public int TextSetCount { get; private set; }

    public int SnapshotApplyCount { get; private set; }

    public GameHudSnapshot LastSnapshot { get; private set; }

    public int LineCount => _lineLabels.Count;

    public bool FinishVisible => _finishPanel?.Visible == true;

    public string FinishText => _finishBody?.Text ?? string.Empty;

    public bool NamePromptVisible => _namePrompt?.Visible == true;

    /// <summary>
    /// When true the HUD stops drawing the mission-finish panel and the name prompt, because the
    /// dedicated M4 result overlay owns that content in gameplay. Default false keeps the M3 HUD
    /// self-test and any HUD-only usage unchanged.
    /// </summary>
    public bool SuppressFinishPanel { get; set; }

    public bool HasAppliedSnapshot => SnapshotApplyCount > 0;

    /// <summary>Visible compact route card (bottom-right); hidden line labels remain the test seam.</summary>
    public RouteAdvisorView? Advisor => _advisor;

    /// <summary>Top-left joystick-style body-acceleration ring (modern HUD only).</summary>
    public RideComfortRing? ComfortRing => _comfortRing;

    /// <summary>Assigns the road extract drawn behind the minimap stops (null falls back to the stop line).</summary>
    public void SetRoadMap(RoadMapData? roads) {
        _advisor?.SetRoadMap(roads);
    }

    // ---- read-back accessors (self-test seam) ------------------------------------------------

    public string MessageText => _messageLabel?.Text ?? string.Empty;

    public Color MessageColor => _messageLabel?.GetThemeColor("font_color") ?? UiPalette.AccentStrong;

    public string GetLineText(string name) =>
        _lineLabels.TryGetValue(name, out Label? label) ? label.Text : string.Empty;

    public Color GetLineColor(string name) =>
        _lineLabels.TryGetValue(name, out Label? label)
            ? label.GetThemeColor("font_color")
            : UiPalette.TextOnDark;

    private readonly Dictionary<string, PanelContainer> _linePanels = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Label> _lineLabels = new(StringComparer.Ordinal);
    private readonly Dictionary<Label, string> _textCache = new();

    private VBoxContainer? _lineColumn;
    private RouteAdvisorView? _advisor;
    private RideComfortRing? _comfortRing;
    private Panel? _messageBackdrop;
    private Label? _messageLabel;
    private PanelContainer? _finishPanel;
    private Control? _finishCenter;
    private Label? _finishTitle;
    private Label? _finishBody;
    private VBoxContainer? _namePrompt;
    private Label? _nameHint;
    private LineEdit? _nameInput;
    private Button? _nameConfirm;
    private bool _namePromptFocused;
    private bool _forceTextRefresh;

    private HighScoreTable? _resultBoard;
    private string _resultBoardKey = string.Empty;

    public override void _Ready() {
        Layer = HudLayer;
        Name = "GameHudView";
        ProcessMode = ProcessModeEnum.Always;

        Metrics.Update(GetViewport().GetVisibleRect().Size);
        RebuildTheme();
        BuildUi();

        GetViewport().SizeChanged += OnViewportSizeChanged;
        UiL10n.AddListener(OnLocaleChanged);
        Callable.From(DeferredStartup).CallDeferred();
    }

    public override void _ExitTree() {
        try {
            GetViewport().SizeChanged -= OnViewportSizeChanged;
        }
        catch (ObjectDisposedException) {
            // Viewport already torn down (headless quit); nothing to detach.
        }
        UiL10n.RemoveListener(OnLocaleChanged);
    }

    public override void _Process(double delta) {
        MobileKeyboardAvoidance.Apply(_finishCenter, _nameInput);
        if (Controller is not { } controller || controller.Session is null) {
            return;
        }
        ApplySnapshot(CaptureSnapshot(controller));
    }

    private void DeferredStartup() {
        Vector2 size = GetViewport().GetVisibleRect().Size;
        Metrics.Update(size);
        RebuildTheme();
        Relayout();
    }

    private void OnViewportSizeChanged() {
        Metrics.Update(GetViewport().GetVisibleRect().Size);
        RebuildTheme();
        Relayout();
    }

    private void OnLocaleChanged() {
        RefreshLocalizedText();
    }

    /// <summary>Forces a full text rebuild (locale/theme changes).</summary>
    public void RefreshLocalizedText() {
        _forceTextRefresh = true;
        if (HasAppliedSnapshot) {
            ApplySnapshot(LastSnapshot);
        }
    }

    // ---- live snapshot -----------------------------------------------------------------------

    /// <summary>Builds a snapshot from the live route controller.</summary>
    public GameHudSnapshot CaptureSnapshot(RouteDriveController controller) {
        var snapshot = new GameHudSnapshot {
            Message = controller.LastMessage ?? string.Empty,
        };

        RouteSession? session = controller.Session;
        if (session is null) {
            return snapshot;
        }

        snapshot.HasSession = true;
        snapshot.MissionId = controller.Route?.MissionId ?? string.Empty;
        snapshot.Phase = session.Phase;
        snapshot.StopCount = controller.Route?.Stops.Length ?? 0;
        snapshot.ElapsedSeconds = session.ElapsedSeconds;
        snapshot.TimeLimit = controller.Route?.TimeLimit ?? 0;
        snapshot.Finished = controller.Finished;
        snapshot.NextStopIndex = session.NextStopIndex;
        snapshot.NextStopLabel = controller.StopLabel(session.NextStopIndex) ?? "-";
        snapshot.DistanceToNextStop = controller.DistanceToNextStop;
        snapshot.ArrivalRadius = controller.ArrivalRadius;
        CaptureLegProgress(controller, session, ref snapshot);
        snapshot.StopAngleSignedDegrees = controller.StopAngleSignedDegrees;
        snapshot.StopAligned = controller.StopAligned;
        snapshot.HeadingToleranceDegrees = controller.HeadingToleranceDegrees;
        snapshot.DockingReady = controller.DockingReady;
        snapshot.Dwelling = controller.Dwelling;
        snapshot.DwellRemainingSeconds = controller.DwellRemainingSeconds;

        snapshot.TimetableAvailable = controller.Route?.TimetableAvailable == true;
        snapshot.SegmentRemainingSeconds = session.SegmentRemainingSeconds;
        snapshot.SegmentLate = session.SegmentLate;
        snapshot.ScheduleDeltaSeconds = session.ScheduleDeltaSeconds ?? 0f;
        snapshot.HasScheduleDelta = session.ScheduleDeltaSeconds.HasValue;

        snapshot.PassengersOnBoard = session.PassengersOnBoard;
        snapshot.PassengerCapacity = session.PassengerCapacity;
        snapshot.PassengersTransported = session.PassengersTransported;

        snapshot.DisplayedScorePercent = session.Score.DisplayedScorePercent;
        snapshot.BonusPoints = session.Score.BonusPoints;
        snapshot.PenaltyPoints = session.Score.PenaltyPoints;
        snapshot.FinalScore = session.Score.FinalScore;
        snapshot.ScorePoints = session.Score.FinalScore;
        snapshot.TotalScore = RunningTotalScore(session);
        snapshot.ScoreLog = session.Score.Log;
        snapshot.ScoreLogCount = session.Score.Log.Count;

        if (controller.Vehicle is { } vehicle) {
            snapshot.DoorsState = vehicle.Doors.State;
            snapshot.DoorOpenFraction = vehicle.Doors.OpenFraction;
            snapshot.DoorsInterlockDisabled = vehicle.Doors.InterlockDisabled;
            snapshot.HandbrakeEngaged = vehicle.Aids.ParkingBrakeEngaged;
            snapshot.SpeedMs = Mathf.Abs(vehicle.ForwardSpeed);

            // Classic HUD gauges: the same authoritative step-end values the modern dashboard reads.
            float rpm = vehicle.Powertrain?.EngineRpm ?? 0f;
            if (rpm <= 0.01f && vehicle.Electric is { } electric) {
                rpm = electric.MotorRpm;
            }
            snapshot.EngineRpm = rpm;
            (snapshot.Gear, snapshot.GearLabel) = ResolveGear(
                vehicle.Powertrain,
                vehicle.Electric != null || vehicle.Hybrid != null,
                vehicle.Selector);
            snapshot.BrakeFraction = Mathf.Clamp(vehicle.Brakes?.Pressure ?? 0f, 0f, 1f);
        }

        // The engine-independent sampler is the authoritative comfort view model: it filters the
        // physics accelerations, derives jerk and owns the satisfaction index.
        snapshot.LongitudinalG = session.Comfort.LongitudinalG;
        snapshot.LateralG = session.Comfort.LateralG;
        snapshot.JerkMs3 = session.Comfort.JerkMs3;
        snapshot.RideSatisfaction = session.Comfort.Satisfaction;
        snapshot.HarshBrakingCount = session.HarshBrakingCount;
        snapshot.StoppedSpeedMs = controller.StoppedSpeedMs;
        snapshot.StopHoldSeconds = controller.StopHoldSeconds;
        snapshot.RequiredStoppedSeconds = controller.StoppedSeconds;

        if (!controller.Finished) {
            return snapshot;
        }

        snapshot.AwaitingPlayerName = controller.AwaitingPlayerName;
        if (controller.Debriefing is { } debriefing) {
            snapshot.HasDebriefing = true;
            // The finish panel and the "Saved: … (score N)" line use the observed original
            // debriefing total, not the driving-only running score.
            snapshot.FinalScore = debriefing.TotalScore;
            snapshot.TotalScore = debriefing.TotalScore;
            // M5: localized lines from the structured fields (legacy English Lines only when empty).
            string[] lines = DebriefingText.BuildLines(debriefing, controller.Route);
            snapshot.DebriefingLines = lines.Length > 0 ? lines : debriefing.Lines ?? Array.Empty<string>();
        }
        if (controller.SavePath is not null) {
            snapshot.HasSave = true;
            snapshot.SaveRank = controller.SaveRank;
            snapshot.HighScoreRows = GetHighScoreRows(controller);
        }
        return snapshot;
    }

    /// <summary>
    /// Running total score shown while the mission is still being driven: passengers already
    /// transported plus the running driving points. The punctuality component only becomes part of
    /// the visible total at the debriefing (the original HUD starts both counters at zero), and the
    /// finished snapshot uses the debriefing total directly.
    /// </summary>
    private static int RunningTotalScore(RouteSession session) =>
        session.PassengersTransported * RouteSession.PassengerPointsEach + session.Score.FinalScore;

    /// <summary>
    /// Resolves the gear slot shown next to the classic speed digits. A vehicle with a diesel
    /// powertrain reports its engaged mechanical gear (N / R / 1..N). Battery-electric and
    /// parallel-hybrid vehicles have no diesel gearbox, so they mirror the driver's D/N/R selector
    /// (the same source the modern dashboard uses) instead of falling back to a permanent "N".
    /// </summary>
    internal static (int Gear, string Label) ResolveGear(
        Powertrain? powertrain, bool electrified, DriveSelector selector) {
        if (powertrain != null) {
            return (powertrain.Gear, FormatGear(powertrain.Gear));
        }
        if (electrified) {
            return selector switch {
                DriveSelector.Drive => (1, "D"),
                DriveSelector.Reverse => (-1, "R"),
                _ => (0, "N"),
            };
        }
        return (0, "N");
    }

    private static string FormatGear(int gear) => gear switch {
        < 0 => "R",
        0 => "N",
        _ => gear.ToString(CultureInfo.InvariantCulture),
    };

    private static void CaptureLegProgress(RouteDriveController controller, RouteSession session,
        ref GameHudSnapshot snapshot) {
        RouteDefinition? route = controller.Route;
        VehicleController? vehicle = controller.Vehicle;
        if (route == null || vehicle == null || route.Stops.Length == 0) {
            return;
        }
        int next = session.NextStopIndex;
        if (next < 0 || next >= route.Stops.Length) {
            return;
        }
        Vector3 vehiclePos = vehicle.GlobalPosition;
        Vector3 nextPos = RouteDriveController.ToGodot(route.Stops[next].Position);
        float remaining = vehiclePos.DistanceTo(nextPos);
        int previous = Mathf.Max(0, next - 1);
        float leg = RouteDriveController.ToGodot(route.Stops[previous].Position).DistanceTo(nextPos);
        snapshot.LegProgress = leg > 0.1f ? Mathf.Clamp(1f - remaining / leg, 0f, 1f) : 0f;
        for (int i = next; i < route.Stops.Length - 1; i++) {
            remaining += RouteDriveController.ToGodot(route.Stops[i].Position)
                .DistanceTo(RouteDriveController.ToGodot(route.Stops[i + 1].Position));
        }
        snapshot.RemainingRouteDistance = remaining;
    }

    private string[] GetHighScoreRows(RouteDriveController controller) {
        string key = $"{controller.SavePath}|{controller.SaveRank}";
        if (_resultBoard is not null && _resultBoardKey == key) {
            return HighScoreBoard.FormatRows(_resultBoard, controller.SaveRank);
        }
        try {
            string directory = MissionResultStore.ResolveSaveDirectory();
            HighScoreTable board = new MissionSaveStore(directory).Load(controller.Route.MissionId);
            _resultBoard = board;
            _resultBoardKey = key;
            return HighScoreBoard.FormatRows(board, controller.SaveRank);
        }
        catch (Exception exception) when (exception is SaveDataException or System.IO.IOException) {
            GD.PushWarning($"[ui-hud] failed to load high scores: {exception.Message}");
            return Array.Empty<string>();
        }
    }

    // ---- rendering ---------------------------------------------------------------------------

    /// <summary>Applies a view-model snapshot. Only changed labels are rewritten.</summary>
    public void ApplySnapshot(in GameHudSnapshot snapshot) {
        LastSnapshot = snapshot;
        SnapshotApplyCount++;

        if (HudRoot is null) {
            return;
        }
        if (_forceTextRefresh) {
            _textCache.Clear();
            _forceTextRefresh = false;
        }

        SetLine("Route", FormatRouteLine(snapshot));
        SetLine("NextStop", FormatNextStopLine(snapshot));
        SetLine("Parking", FormatParkingLine(snapshot));
        SetLine("ParkingDetail", FormatParkingDetailLine(snapshot));
        SetLine("Schedule", FormatScheduleLine(snapshot));
        SetLine("Passengers", FormatPassengersLine(snapshot));
        SetLine("Doors", FormatDoorsLine(snapshot));
        SetLine("Score", FormatScoreLine(snapshot));

        ApplyParkingColor(snapshot);
        ApplyMessage(snapshot);
        ApplyComfortRing(snapshot);
        ApplyFinish(snapshot);
        ApplyNamePrompt(snapshot);
        _advisor?.Apply(snapshot, Controller);
    }

    /// <summary>
    /// Feeds the G ring from the comfort sampler. The ring is a modern-HUD-only widget: it is hidden
    /// while the mission is finished (result overlays own the screen) and when no session exists.
    /// </summary>
    private void ApplyComfortRing(in GameHudSnapshot snapshot) {
        if (_comfortRing is null) {
            return;
        }

        bool visible = snapshot.HasSession && !snapshot.Finished;
        if (_comfortRing.Visible != visible) {
            _comfortRing.Visible = visible;
        }
        if (!visible) {
            return;
        }
        _comfortRing.SetSample(
            snapshot.LongitudinalG,
            snapshot.LateralG,
            snapshot.JerkMs3,
            snapshot.RideSatisfaction);
    }

    private void SetLine(string name, string text) {
        if (!_lineLabels.TryGetValue(name, out Label? label)) {
            return;
        }
        SetText(label, text);
    }

    private void SetText(Label label, string text) {
        if (_textCache.TryGetValue(label, out string? previous) && previous == text) {
            return;
        }
        label.Text = text;
        _textCache[label] = text;
        TextSetCount++;
    }

    private string FormatRouteLine(in GameHudSnapshot snapshot) {
        string mission = string.IsNullOrEmpty(snapshot.MissionId) ? "-" : snapshot.MissionId;
        return $"{Tr(KeyRoute, "Route")}: {mission}   {Tr(KeyPhase, "phase")}: {PhaseLabel(snapshot.Phase)}";
    }

    private string PhaseLabel(RouteSessionPhase phase) {
        return phase switch {
            RouteSessionPhase.Idle => Tr("ui_hud_phase_idle", "idle"),
            RouteSessionPhase.EnRoute => Tr("ui_hud_phase_enroute", "en route"),
            RouteSessionPhase.AtStop => Tr("ui_hud_phase_at_stop", "at stop"),
            RouteSessionPhase.Finished => Tr("ui_hud_phase_finished", "finished"),
            _ => phase.ToString(),
        };
    }

    private string FormatNextStopLine(in GameHudSnapshot snapshot) {
        string label = string.IsNullOrEmpty(snapshot.NextStopLabel) ? "-" : snapshot.NextStopLabel;
        return $"{Tr(KeyNextStop, "Next stop")}: #{snapshot.NextStopIndex}  {label}  " +
               $"{F0(snapshot.DistanceToNextStop)} {Tr(KeyMeters, "m")}";
    }

    private string FormatParkingLine(in GameHudSnapshot snapshot) {
        string parking = Tr(KeyParking, "Parking");
        if (snapshot.Finished) {
            return $"{parking}: {Tr(KeyMissionFinished, "mission finished")}";
        }
        if (snapshot.Phase != RouteSessionPhase.EnRoute) {
            string line = $"{parking}: {Tr(KeyServingStop, "serving stop")}   " +
                          $"{Tr(KeyDwell, "dwell")} {F1(snapshot.DwellRemainingSeconds)} {Tr(KeySeconds, "s")}   " +
                          $"{Tr(KeyHandbrake, "handbrake")} " +
                          (snapshot.HandbrakeEngaged ? Tr(KeyHeld, "held") : "--");
            if (snapshot.DoorsState == DoorState.Closing) {
                line += $"   {Tr(KeyClosingDoors, "closing doors")}";
            }
            return line;
        }

        float distance = snapshot.DistanceToNextStop;
        float radius = snapshot.ArrivalRadius;
        float angle = Mathf.Abs(snapshot.StopAngleSignedDegrees);
        string line2 = $"{parking}: {Tr(KeyDistance, "dist")} {F1(distance)} / {F1(radius)} " +
                       $"{Tr(KeyMeters, "m")} {Ok(distance >= 0f && distance <= radius)}   " +
                       $"{Tr(KeyAngle, "angle")} {F1(angle)}° / {F0(snapshot.HeadingToleranceDegrees)}° " +
                       $"{Ok(snapshot.StopAligned)}";
        return line2;
    }

    private string FormatParkingDetailLine(in GameHudSnapshot snapshot) {
        if (snapshot.Finished) {
            return string.Empty;
        }
        if (snapshot.Phase != RouteSessionPhase.EnRoute) {
            string tail = snapshot.DoorsState == DoorState.Closing
                ? Tr(KeyClosingDoors, "closing doors")
                : Tr(KeyOpenBoard, "open to board / close to depart");
            return $"         {Tr(KeyServingStop, "serving stop")}   {Tr(KeyDoors, "Doors")} {DoorLabel(snapshot)}   " +
                   $"{Tr(KeyHandbrake, "handbrake")} " +
                   (snapshot.HandbrakeEngaged ? Tr(KeyHeld, "held") : "--") + $"   {tail}";
        }

        bool stopped = Mathf.Abs(snapshot.SpeedMs) <= snapshot.StoppedSpeedMs;
        bool held = snapshot.StopHoldSeconds >= snapshot.RequiredStoppedSeconds;
        return $"         {Tr(KeySpeed, "speed")} {F1(snapshot.SpeedMs)} / {F1(snapshot.StoppedSpeedMs)} m/s " +
               $"{Ok(stopped)}   {Tr(KeyHold, "hold")} {F1(snapshot.StopHoldSeconds)} / " +
               $"{F1(snapshot.RequiredStoppedSeconds)} {Tr(KeySeconds, "s")} {Ok(held)}   {ParkingStateLabel(snapshot)}";
    }

    private string ParkingStateLabel(in GameHudSnapshot snapshot) {
        if (snapshot.DockingReady) {
            return Tr(KeyReady, "READY - open doors (door key)");
        }
        bool inRange = snapshot.DistanceToNextStop >= 0f &&
                       snapshot.DistanceToNextStop <= snapshot.ArrivalRadius;
        return inRange ? Tr(KeyAlignStop, "hold position, align and stop") : Tr(KeyApproach, "approach");
    }

    private string FormatScheduleLine(in GameHudSnapshot snapshot) {
        return $"{Tr(KeySchedule, "Schedule")}: {FormatScheduleText(snapshot)}";
    }

    private string FormatScheduleText(in GameHudSnapshot snapshot) {
        if (!snapshot.TimetableAvailable) {
            return Tr(KeyNoTimetable, "no timetable (no countdown)");
        }
        if (snapshot.SegmentLate) {
            return Tr(KeyLate, "LATE (segment timer expired)");
        }
        if (snapshot.SegmentRemainingSeconds < 0f) {
            return "-";
        }
        string text = string.Format(
            CultureInfo.InvariantCulture,
            Tr(KeyToNextStop, "{0} s to next stop"),
            F1(snapshot.SegmentRemainingSeconds));
        if (snapshot.HasScheduleDelta) {
            float delta = snapshot.ScheduleDeltaSeconds;
            string sign = delta >= 0f ? "+" : "-";
            text += $" ({sign}{F1(Mathf.Abs(delta))} {Tr(KeyVsPlan, "s vs plan")})";
        }
        return text;
    }

    private string FormatPassengersLine(in GameHudSnapshot snapshot) {
        return $"{Tr(KeyPassengers, "Passengers")}: {snapshot.PassengersOnBoard}/{snapshot.PassengerCapacity} " +
               $"{Tr(KeyInBus, "on board")}, {snapshot.PassengersTransported} {Tr(KeyTransported, "transported")}";
    }

    private string FormatDoorsLine(in GameHudSnapshot snapshot) {
        string line = $"{Tr(KeyDoors, "Doors")}: {DoorLabel(snapshot)}";
        if (snapshot.Dwelling) {
            line += $"   {Tr(KeyDwell, "dwell")} {F1(Mathf.Max(snapshot.DwellRemainingSeconds, 0f))} " +
                    Tr(KeySeconds, "s");
        }
        return line;
    }

    private string FormatScoreLine(in GameHudSnapshot snapshot) {
        return $"{Tr(KeyScore, "Score")}: {snapshot.DisplayedScorePercent}%   " +
               $"{Tr(KeyBonus, "bonus")} +{snapshot.BonusPoints}   " +
               $"{Tr(KeyPenalty, "penalty")} -{snapshot.PenaltyPoints}";
    }

    private string DoorLabel(in GameHudSnapshot snapshot) {
        string text = snapshot.DoorsState switch {
            DoorState.Closed => Tr(KeyDoorsClosed, "Closed"),
            DoorState.Opening => Tr(KeyDoorsOpening, "Opening"),
            DoorState.Open => Tr(KeyDoorsOpen, "Open"),
            DoorState.Closing => Tr(KeyDoorsClosing, "Closing"),
            _ => snapshot.DoorsState.ToString(),
        };
        if (snapshot.DoorsState is DoorState.Opening or DoorState.Closing) {
            text += $" {Mathf.RoundToInt(snapshot.DoorOpenFraction * 100f)}%";
        }
        if (snapshot.DoorsInterlockDisabled) {
            text += " [debug: no interlock]";
        }
        return text;
    }

    private void ApplyParkingColor(in GameHudSnapshot snapshot) {
        Color color = snapshot.DockingReady
            ? UiPalette.Success
            : snapshot.DistanceToNextStop >= 0f &&
              snapshot.DistanceToNextStop <= snapshot.ArrivalRadius
                ? UiPalette.AccentStrong
                : UiPalette.TextOnDark;
        SetLineColor("Parking", color);
        SetLineColor("ParkingDetail", color);
    }

    private void SetLineColor(string name, Color color) {
        if (_lineLabels.TryGetValue(name, out Label? label)) {
            label.AddThemeColorOverride("font_color", color);
        }
    }

    private void ApplyMessage(in GameHudSnapshot snapshot) {
        if (_messageLabel is null) {
            return;
        }
        SetText(_messageLabel, snapshot.Message ?? string.Empty);
        if (_messageBackdrop is not null) {
            _messageBackdrop.Visible = !string.IsNullOrEmpty(snapshot.Message);
        }
    }

    private void ApplyFinish(in GameHudSnapshot snapshot) {
        if (_finishPanel is null || _finishTitle is null || _finishBody is null) {
            return;
        }

        bool visible = !SuppressFinishPanel &&
                       (snapshot.HasDebriefing || snapshot.Finished || snapshot.AwaitingPlayerName);
        _finishPanel.Visible = visible;
        if (!visible) {
            return;
        }

        SetText(_finishTitle, Tr(KeyMissionFinished, "MISSION FINISHED"));
        var body = new List<string>();
        if (snapshot.HasDebriefing && snapshot.DebriefingLines is { Length: > 0 }) {
            body.AddRange(snapshot.DebriefingLines);
        }
        if (snapshot.HasSave) {
            body.Add(string.Format(
                CultureInfo.InvariantCulture,
                Tr(KeySaved, "Saved: high-score rank #{0} (score {1})"),
                snapshot.SaveRank + 1,
                snapshot.FinalScore));
            if (snapshot.HighScoreRows is { Length: > 0 }) {
                body.Add(string.Empty);
                body.Add(Tr(KeyHighScores, "HIGH SCORES"));
                body.AddRange(snapshot.HighScoreRows);
            }
        }
        else if (snapshot.Finished && !snapshot.AwaitingPlayerName) {
            body.Add(Tr(KeyNotRecorded, "Score not recorded (only positive scores are saved)"));
        }
        else if (snapshot.AwaitingPlayerName) {
            body.Add(Tr(KeyTypeName, "Type a name below and press Enter to save your score"));
        }
        SetText(_finishBody, string.Join("\n", body));
    }

    private void ApplyNamePrompt(in GameHudSnapshot snapshot) {
        if (_namePrompt is null) {
            return;
        }
        _namePrompt.Visible = !SuppressFinishPanel && snapshot.AwaitingPlayerName;
        if (_nameHint is not null) {
            _nameHint.Text = Tr(KeyNameHint, "Enter your name for the high-score list");
        }
        if (_nameInput is not null) {
            _nameInput.PlaceholderText = Tr(KeyNamePlaceholder, "player name (default NoName)");
        }
        if (_nameConfirm is not null) {
            _nameConfirm.Text = Tr(KeySaveScore, "Save score");
        }
        if (!SuppressFinishPanel && snapshot.AwaitingPlayerName && !_namePromptFocused) {
            _namePromptFocused = true;
            _nameInput?.GrabFocus();
        }
        else if (!snapshot.AwaitingPlayerName) {
            _namePromptFocused = false;
        }
    }

    /// <summary>Submits the entered name to the controller (legacy RouteHud behavior).</summary>
    public void SubmitPlayerName(string? playerName = null) {
        if (Controller is null) {
            return;
        }
        Controller.SubmitPlayerName(playerName ?? _nameInput?.Text ?? string.Empty);
        _nameInput?.ReleaseFocus();
        ApplySnapshot(CaptureSnapshot(Controller));
    }

    // ---- construction ------------------------------------------------------------------------

    private void RebuildTheme() {
        HudTheme = UiThemeFactory.Build(Metrics);
        if (HudRoot is not null) {
            HudRoot.Theme = HudTheme;
        }
    }

    private void Relayout() {
        if (_lineColumn is not null) {
            _lineColumn.Position = new Vector2(Metrics.Px(16f), Metrics.Px(16f));
            _lineColumn.Visible = false;
        }
        _advisor?.Layout(Metrics.ViewportSize);
        if (_comfortRing is not null) {
            _comfortRing.Size = Metrics.PxSize(RideComfortRing.DesignWidth, RideComfortRing.DesignHeight);
            _comfortRing.Position = new Vector2(
                Metrics.SafeMarginLeft + Metrics.Px(16f),
                Metrics.SafeMarginTop + Metrics.Px(16f));
            _comfortRing.QueueRedraw();
        }
        if (_finishPanel is not null) {
            float width = Mathf.Min(Metrics.Px(680f), Mathf.Max(Metrics.Px(320f), Metrics.ViewportSize.X - Metrics.Px(64f)));
            _finishPanel.CustomMinimumSize = new Vector2(width, 0f);
        }
    }

    private void BuildUi() {
        HudRoot = new Control {
            Name = "HudRoot",
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        HudRoot.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        if (HudTheme is not null) {
            HudRoot.Theme = HudTheme;
        }
        AddChild(HudRoot);

        _advisor = new RouteAdvisorView(Metrics) {
            Name = "RouteAdvisor",
        };
        HudRoot.AddChild(_advisor);

        _comfortRing = new RideComfortRing {
            Name = "RideComfortRing",
            Visible = false,
        };
        HudRoot.AddChild(_comfortRing);

        _lineColumn = new VBoxContainer {
            Name = "LineColumn",
            MouseFilter = Control.MouseFilterEnum.Ignore,
            Visible = false,
            Position = new Vector2(Metrics.Px(16f), Metrics.Px(16f)),
        };
        _lineColumn.AddThemeConstantOverride("separation", Metrics.Px(4f));
        HudRoot.AddChild(_lineColumn);

        foreach (string name in LineNames) {
            PanelContainer panel = new() {
                Name = name + "Panel",
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            panel.AddThemeStyleboxOverride("panel", new StyleBoxEmpty());
            Label label = new() {
                Name = name + "Label",
                Text = name,
                ThemeTypeVariation = "HudLabel",
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            ApplyHudTextStyle(label, UiPalette.TextOnDark);
            panel.AddChild(label);
            _lineColumn.AddChild(panel);
            _linePanels[name] = panel;
            _lineLabels[name] = label;
        }

        var toastStyle = new StyleBoxFlat {
            BgColor = UiPalette.SurfacePanel,
            BorderColor = UiPalette.Accent,
            BorderWidthLeft = Mathf.Max(3, Metrics.Px(3f)),
            BorderWidthTop = 1,
            BorderWidthRight = 1,
            BorderWidthBottom = 1,
            ShadowColor = UiPalette.Shadow,
            ShadowSize = Metrics.Px(14f),
            ShadowOffset = new Vector2(0, Metrics.Px(4f)),
        };
        toastStyle.SetCornerRadiusAll(Metrics.Px(6f));
        _messageBackdrop = new Panel {
            Name = "MessageBackdrop",
            Visible = false,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _messageBackdrop.AddThemeStyleboxOverride("panel", toastStyle);
        _messageBackdrop.AnchorLeft = 0.5f;
        _messageBackdrop.AnchorTop = 0f;
        _messageBackdrop.AnchorRight = 0.5f;
        _messageBackdrop.AnchorBottom = 0f;
        _messageBackdrop.OffsetLeft = -Metrics.Px(340f);
        _messageBackdrop.OffsetTop = Metrics.Px(26f);
        _messageBackdrop.OffsetRight = Metrics.Px(340f);
        _messageBackdrop.OffsetBottom = Metrics.Px(68f);
        HudRoot.AddChild(_messageBackdrop);

        _messageLabel = new Label {
            Name = "Message",
            ThemeTypeVariation = "HudLabel",
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            AutowrapMode = TextServer.AutowrapMode.Off,
        };
        ApplyHudTextStyle(_messageLabel, UiPalette.AccentStrong);
        _messageLabel.AddThemeFontOverride("font", UiThemeFactory.BoldFont);
        _messageLabel.AddThemeFontSizeOverride("font_size", Metrics.Px(16f));
        _messageLabel.AddThemeConstantOverride("outline_size", Metrics.Px(2f));
        _messageLabel.AnchorLeft = 0f;
        _messageLabel.AnchorTop = 0f;
        _messageLabel.AnchorRight = 1f;
        _messageLabel.AnchorBottom = 0f;
        _messageLabel.OffsetLeft = Metrics.Px(260f);
        _messageLabel.OffsetTop = Metrics.Px(28f);
        _messageLabel.OffsetRight = -Metrics.Px(260f);
        _messageLabel.OffsetBottom = Metrics.Px(66f);
        HudRoot.AddChild(_messageLabel);

        BuildFinishPanel();
        Relayout();
    }

    private void ApplyHudTextStyle(Label label, Color color) {
        label.AddThemeFontSizeOverride("font_size", Metrics.BodyFontSize);
        label.AddThemeColorOverride("font_color", color);
        label.AddThemeColorOverride("font_outline_color", UiPalette.HudBack);
        label.AddThemeConstantOverride("outline_size", Metrics.Px(5f));
    }

    private void BuildFinishPanel() {
        if (HudRoot is null) {
            return;
        }

        CenterContainer center = new() {
            Name = "FinishCenter",
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        center.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        _finishCenter = center;
        HudRoot.AddChild(center);

        _finishPanel = new PanelContainer {
            Name = "FinishPanel",
            Visible = false,
            CustomMinimumSize = new Vector2(Metrics.Px(680f), 0f),
        };
        var panelStyle = new StyleBoxFlat {
            BgColor = UiPalette.PanelBackground,
            BorderColor = UiPalette.PanelBorder,
        };
        panelStyle.SetBorderWidthAll(Metrics.Px(2f));
        panelStyle.SetCornerRadiusAll(Metrics.Px(4f));
        panelStyle.ContentMarginLeft = Metrics.Px(24f);
        panelStyle.ContentMarginRight = Metrics.Px(24f);
        panelStyle.ContentMarginTop = Metrics.Px(18f);
        panelStyle.ContentMarginBottom = Metrics.Px(18f);
        _finishPanel.AddThemeStyleboxOverride("panel", panelStyle);
        center.AddChild(_finishPanel);

        VBoxContainer body = new() { Name = "FinishBody" };
        body.AddThemeConstantOverride("separation", Metrics.Px(10f));
        _finishPanel.AddChild(body);

        _finishTitle = new Label {
            Name = "FinishTitle",
            Text = "MISSION FINISHED",
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        _finishTitle.AddThemeFontSizeOverride("font_size", Metrics.TitleFontSize);
        _finishTitle.AddThemeColorOverride("font_color", UiPalette.Success);
        body.AddChild(_finishTitle);

        _finishBody = new Label {
            Name = "FinishText",
            AutowrapMode = TextServer.AutowrapMode.Word,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        _finishBody.AddThemeFontSizeOverride("font_size", Metrics.SmallFontSize);
        _finishBody.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
        body.AddChild(_finishBody);

        _namePrompt = new VBoxContainer {
            Name = "NamePrompt",
            Visible = false,
        };
        _namePrompt.AddThemeConstantOverride("separation", Metrics.Px(8f));
        body.AddChild(_namePrompt);

        _nameHint = new Label {
            Name = "NameHint",
            AutowrapMode = TextServer.AutowrapMode.Word,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        _nameHint.AddThemeFontSizeOverride("font_size", Metrics.SmallFontSize);
        _nameHint.AddThemeColorOverride("font_color", UiPalette.TextMuted);
        _namePrompt.AddChild(_nameHint);

        _nameInput = new LineEdit {
            Name = "PlayerName",
            MaxLength = 24,
            CustomMinimumSize = new Vector2(Metrics.Px(420f), Metrics.Px(42f)),
        };
        _nameInput.TextSubmitted += _ => SubmitPlayerName();
        _namePrompt.AddChild(_nameInput);

        _nameConfirm = UiChrome.MakeButton(null, Metrics, Tr(KeySaveScore, "Save score"), primary: true);
        _nameConfirm.Name = "SaveScore";
        _nameConfirm.Pressed += () => SubmitPlayerName();
        _namePrompt.AddChild(_nameConfirm);
    }

    private static string F0(float value) => value.ToString("0", CultureInfo.InvariantCulture);

    private static string F1(float value) => value.ToString("0.0", CultureInfo.InvariantCulture);

    private static string Ok(bool value) => value ? "[ok]" : "[--]";

    private static string Tr(string key, string fallback) => UiL10n.Tr(key, fallback);
}
