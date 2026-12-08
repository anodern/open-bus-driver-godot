using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using BusDriver.Core.Game;
using BusDriver.Vehicle;
using Godot;

namespace BusDriver.UI.Hud.Dev;

/// <summary>
/// Self-test/preview scene for <see cref="GameHudView"/> (M3).
///
/// <code>
/// BUSDRIVER_UI_HUD_SELFTEST=1  godot --headless --fixed-fps 60 scenes/dev/UiGameHudTest.tscn
/// BUSDRIVER_UI_CAPTURE=recon/ui-notes/out/m3-game-hud.png godot --resolution 1920x1080 scenes/dev/UiGameHudTest.tscn
/// </code>
///
/// The HUD is driven by fabricated <see cref="GameHudSnapshot"/> view models, so no map, vehicle or
/// route data has to be loaded to exercise every state.
/// </summary>
public partial class UiGameHudTestScene : Control {
    private const string SelftestEnv = "BUSDRIVER_UI_HUD_SELFTEST";
    private const string CaptureEnv = "BUSDRIVER_UI_CAPTURE";
    private const string CaptureFramesEnv = "BUSDRIVER_UI_CAPTURE_FRAMES";
    private const string CaptureLocaleEnv = "BUSDRIVER_UI_CAPTURE_LOCALE";
    private const string SnapshotEnv = "BUSDRIVER_UI_HUD_SNAPSHOT";
    private const int DefaultCaptureFrame = 30;

    private GameHudView? _hud;
    private bool _selftest;
    private bool _capture;
    private string _capturePath = string.Empty;
    private int _captureFrame = DefaultCaptureFrame;
    private bool _captureSaved;
    private bool _captureFinish;
    private int _frame;
    private string _originalLocale = string.Empty;
    private int _checks;
    private bool _finished;
    private readonly List<string> _failures = new();

    public override void _Ready() {
        ProcessMode = ProcessModeEnum.Always;
        SetAnchorsPreset(Control.LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Ignore;

        _selftest = EnvFlag(SelftestEnv);
        _capturePath = System.Environment.GetEnvironmentVariable(CaptureEnv) ?? string.Empty;
        _capture = !string.IsNullOrWhiteSpace(_capturePath);
        _captureFrame = ParseInt(System.Environment.GetEnvironmentVariable(CaptureFramesEnv), DefaultCaptureFrame);
        _captureFinish = string.Equals(
            System.Environment.GetEnvironmentVariable(SnapshotEnv), "finish", StringComparison.OrdinalIgnoreCase);

        BuildBackdrop();

        _hud = new GameHudView { Name = "GameHudView" };
        AddChild(_hud);

        if (_selftest || _capture) {
            _ = RunAsync();
        }
    }

    public override void _Process(double delta) {
        _frame++;
        if (_capture && !_captureSaved && _hud is not null && _frame >= _captureFrame) {
            _captureSaved = SaveScreenshot();
        }
    }

    private void BuildBackdrop() {
        // Fake "game view" so the transparent HUD is legible on captures: sky above, road below.
        var sky = new ColorRect {
            Name = "FakeSky",
            Color = new Color(0.29f, 0.36f, 0.42f),
            MouseFilter = MouseFilterEnum.Ignore,
        };
        sky.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        AddChild(sky);

        var road = new ColorRect {
            Name = "FakeRoad",
            Color = new Color(0.20f, 0.22f, 0.24f),
            MouseFilter = MouseFilterEnum.Ignore,
        };
        road.AnchorLeft = 0f;
        road.AnchorTop = 0.55f;
        road.AnchorRight = 1f;
        road.AnchorBottom = 1f;
        AddChild(road);
    }

    private async Task RunAsync() {
        await NextFrames(4);

        // Checks below expect en_us text. Pin the locale for the self-test only, so the result does
        // not depend on the user's persisted g_lang in config.cfg; Finish() restores it. Capture mode
        // keeps the user's locale.
        if (_selftest) {
            _originalLocale = UiL10n.Locale;
            UiL10n.SetLocale("en_us");
        }
        else {
            // Capture mode honours BUSDRIVER_UI_CAPTURE_LOCALE (like the other UI preview scenes);
            // without it the user's persisted g_lang is used.
            string captureLocale = System.Environment.GetEnvironmentVariable(CaptureLocaleEnv) ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(captureLocale)) {
                _originalLocale = UiL10n.Locale;
                UiL10n.SetLocale(captureLocale.Trim());
            }
        }

        if (_hud is null) {
            Fail("GameHudView was not created.");
            return;
        }

        // Wait until _Ready has built the root/theme (bounded, never hangs).
        for (int i = 0; i < 120 && (_hud.HudRoot is null || _hud.HudTheme is null); i++) {
            await NextFrames(1);
        }

        if (_captureFinish) {
            _hud.ApplySnapshot(MakeFinishSnapshot());
        }
        else {
            _hud.ApplySnapshot(MakeDriveSnapshot());
        }

        if (_selftest) {
            await RunChecksAsync();
        }

        if (_capture) {
            while (!_captureSaved && _frame < _captureFrame + 240) {
                await NextFrames(1);
            }
            if (!_captureSaved) {
                Fail("Screenshot capture did not run (viewport image unavailable?).");
            }
        }

        if (_selftest) {
            Finish();
        }
        else {
            GD.Print($"[ui-hud-test] capture complete ({_checks} checks, {_failures.Count} failures)");
            GetTree().Quit(0);
        }
    }

    private async Task RunChecksAsync() {
        GameHudView hud = _hud!;

        Check("hud root created", hud.HudRoot is not null);
        Check("hud theme assigned", hud.HudTheme is not null && hud.HudRoot?.Theme == hud.HudTheme);
        Check("hud theme has default font", hud.HudTheme?.DefaultFont is not null);
        Check("route advisor created", hud.Advisor is not null);
        Check("advisor minimap created", hud.Advisor?.MiniMap is not null);
        Check("advisor card uses compact size",
            hud.Advisor is not null &&
            Mathf.IsEqualApprox(hud.Advisor.Size.X, hud.Metrics.Px(GameHudView.AdvisorDesignWidth)) &&
            Mathf.IsEqualApprox(hud.Advisor.Size.Y, hud.Metrics.Px(GameHudView.AdvisorDesignHeight)),
            $"size={hud.Advisor?.Size}");

        // Modern G ring: joystick-style body acceleration + satisfaction arc.
        RideComfortRing? ring = hud.ComfortRing;
        Check("ride comfort ring created", ring is not null);
        if (ring is not null) {
            Check("ride comfort ring follows snapshot",
                Mathf.Abs(ring.LongitudinalG + 0.18f) < 0.01f &&
                Mathf.Abs(ring.LateralG - 0.07f) < 0.01f &&
                Mathf.Abs(ring.JerkMs3 - 1.2f) < 0.1f &&
                Mathf.Abs(ring.Satisfaction - 88f) < 0.1f,
                $"G=({ring.LongitudinalG:0.00},{ring.LateralG:0.00}) J={ring.JerkMs3:0.0} sat={ring.Satisfaction:0.0}");
            Check("ride comfort dot stays inside ring",
                ring.DotOffsetDesign.Length() <= RideComfortRing.RingRadius - 6f,
                $"offset={ring.DotOffsetDesign}");
            Check("ride comfort ring visible while driving", ring.Visible);
        }

        float expectedScale = Mathf.Clamp(GetViewport().GetVisibleRect().Size.Y / UiMetrics.DesignHeight,
            UiMetrics.MinScale, UiMetrics.MaxScale);
        Check("metrics scale matches viewport",
            Mathf.Abs(hud.Metrics.Scale - expectedScale) < 0.001f,
            $"scale={hud.Metrics.Scale:0.0000} expected={expectedScale:0.0000}");
        Check("metrics viewport size matches viewport",
            hud.Metrics.ViewportSize.DistanceTo(GetViewport().GetVisibleRect().Size) < 1f,
            $"metrics={hud.Metrics.ViewportSize} viewport={GetViewport().GetVisibleRect().Size}");

        Check("eight hud lines", hud.LineCount == 8, $"count={hud.LineCount}");
        Check("legacy line column hidden",
            hud.HudRoot?.GetNodeOrNull<Control>("LineColumn")?.Visible == false);

        string[] names = {
            "Route", "NextStop", "Parking", "ParkingDetail", "Schedule", "Passengers", "Doors", "Score",
        };
        foreach (string name in names) {
            string text = hud.GetLineText(name);
            Check($"line '{name}' has text", !string.IsNullOrEmpty(text), $"'{text}'");
        }

        string routeText = hud.GetLineText("Route");
        Check("route line shows mission id", routeText.Contains("schoolbus2", StringComparison.Ordinal), routeText);
        Check("route line is localized", !routeText.Contains("ui_hud_route", StringComparison.Ordinal), routeText);

        string nextStopText = hud.GetLineText("NextStop");
        Check("next stop line shows stop index", nextStopText.Contains("#1", StringComparison.Ordinal), nextStopText);
        Check("next stop line is localized", !nextStopText.Contains("ui_hud_next_stop", StringComparison.Ordinal), nextStopText);

        string doorsText = hud.GetLineText("Doors");
        Check("doors line reports door state", doorsText.Contains("Closed", StringComparison.Ordinal), doorsText);

        string scoreText = hud.GetLineText("Score");
        Check("score line shows percentages", scoreText.Contains("87%", StringComparison.Ordinal), scoreText);

        // Parking color variants: docking-ready = green, in-range = yellow, approach = neutral.
        Color dockingColor = ApplyAndReadParkingColor(MakeDriveSnapshot(dockingReady: true, distance: 8f));
        Color inRangeColor = ApplyAndReadParkingColor(MakeDriveSnapshot(dockingReady: false, distance: 8f));
        Color neutralColor = ApplyAndReadParkingColor(MakeDriveSnapshot(dockingReady: false, distance: 42.5f));

        Check("docking-ready parking is green",
            dockingColor.G > 0.5f && dockingColor.G > dockingColor.R, dockingColor.ToString());
        Check("in-range parking is yellow",
            inRangeColor.R > 0.7f && inRangeColor.G > 0.5f && inRangeColor.B < 0.6f, inRangeColor.ToString());
        Check("approach parking is neutral", !neutralColor.IsEqualApprox(dockingColor),
            $"{neutralColor} vs {dockingColor}");
        Check("parking detail line mirrors parking color",
            hud.GetLineColor("ParkingDetail").IsEqualApprox(hud.GetLineColor("Parking")));

        // Message line.
        hud.ApplySnapshot(MakeDriveSnapshot());
        Check("message text applied",
            hud.MessageText.Contains("Approach the stop", StringComparison.Ordinal), hud.MessageText);
        Check("message color is gold",
            hud.MessageColor.R > 0.8f && hud.MessageColor.G > 0.7f && hud.MessageColor.B < 0.6f,
            hud.MessageColor.ToString());

        // Finish block is hidden while driving.
        Check("finish block hidden while en route", !hud.FinishVisible);

        // Finish block with debriefing + high scores + name prompt.
        hud.ApplySnapshot(MakeFinishSnapshot());
        Check("finish block visible after mission", hud.FinishVisible);
        Check("ride comfort ring hidden after mission", hud.ComfortRing?.Visible == false);
        string finishText = hud.FinishText;
        Check("finish text contains debriefing line",
            finishText.Contains("Arrived at 4 stops", StringComparison.Ordinal), finishText);
        Check("finish text contains high score rows",
            finishText.Contains("#1", StringComparison.Ordinal), finishText);
        Check("finish text is localized",
            !finishText.Contains("ui_hud_", StringComparison.Ordinal), finishText);
        Check("name prompt visible while awaiting name", hud.NamePromptVisible);

        GameHudSnapshot named = MakeFinishSnapshot();
        named.AwaitingPlayerName = false;
        hud.ApplySnapshot(named);
        Check("name prompt hidden when name submitted", !hud.NamePromptVisible);
        Check("finish still visible after name submitted", hud.FinishVisible);

        // Localization contract: missing keys fall back to the provided English text.
        Check("l10n missing-key fallback",
            UiL10n.Tr("ui_hud_selftest_missing_key", "Fallback") == "Fallback",
            UiL10n.Tr("ui_hud_selftest_missing_key", "Fallback"));

        // Snapshot idempotence: applying the same model twice must not rewrite any label.
        GameHudSnapshot steady = MakeDriveSnapshot();
        hud.ApplySnapshot(steady);
        int before = hud.TextSetCount;
        hud.ApplySnapshot(steady);
        Check("unchanged snapshot writes no text", hud.TextSetCount == before,
            $"writes {before} -> {hud.TextSetCount}");

        GameHudSnapshot changed = MakeDriveSnapshot();
        changed.Message = "Complete the stop.";
        changed.DistanceToNextStop = 30f;
        hud.ApplySnapshot(changed);
        Check("changed snapshot rewrites text", hud.TextSetCount > before,
            $"writes {before} -> {hud.TextSetCount}");

        // Null controller must be harmless (no session, no snapshot churn).
        int applied = hud.SnapshotApplyCount;
        hud.Controller = null;
        await NextFrames(4);
        hud.ApplySnapshot(steady);
        Check("no controller leaves hud stable", hud.SnapshotApplyCount == applied + 1,
            $"applied {applied} -> {hud.SnapshotApplyCount}");

        // Locale switch must force a text refresh (when the L10n autoload is ready).
        bool l10nReady = await WaitForL10nReady(240);
        Check("l10n autoload ready", l10nReady, $"ready={UiL10n.Ready} locale='{UiL10n.Locale}'");
        if (l10nReady) {
            string originalLocale = UiL10n.Locale;
            int beforeLocale = hud.TextSetCount;
            bool switched = UiL10n.SetLocale("zh_cn");
            hud.RefreshLocalizedText();
            Check("locale switch refreshes hud text",
                switched && UiL10n.Locale == "zh_cn" && hud.TextSetCount > beforeLocale,
                $"switched={switched} locale='{UiL10n.Locale}' writes {beforeLocale} -> {hud.TextSetCount}");
            Check("localized hud text is not a raw key",
                !hud.GetLineText("Route").Contains("ui_hud_", StringComparison.Ordinal),
                hud.GetLineText("Route"));
            if (!string.IsNullOrEmpty(originalLocale)) {
                UiL10n.SetLocale(originalLocale);
                hud.RefreshLocalizedText();
            }
        }

        // Restore a drive snapshot so captures always show a driving HUD.
        hud.ApplySnapshot(_captureFinish ? MakeFinishSnapshot() : MakeDriveSnapshot());
    }

    private Color ApplyAndReadParkingColor(GameHudSnapshot snapshot) {
        _hud!.ApplySnapshot(snapshot);
        return _hud.GetLineColor("Parking");
    }

    private async Task<bool> WaitForL10nReady(int maxFrames) {
        for (int i = 0; i < maxFrames; i++) {
            if (UiL10n.Ready) {
                return true;
            }
            await NextFrames(1);
        }
        return UiL10n.Ready;
    }

    private static GameHudSnapshot MakeDriveSnapshot(bool dockingReady = false, float distance = 42.5f) {
        return new GameHudSnapshot {
            HasSession = true,
            MissionId = "schoolbus2",
            Phase = RouteSessionPhase.EnRoute,
            NextStopIndex = 1,
            NextStopLabel = "12 (bus stop)",
            DistanceToNextStop = distance,
            ArrivalRadius = 12f,
            StopAngleSignedDegrees = -3.2f,
            StopAligned = false,
            HeadingToleranceDegrees = 20f,
            Finished = false,
            Dwelling = false,
            DwellRemainingSeconds = 0f,
            TimetableAvailable = true,
            SegmentRemainingSeconds = 37.4f,
            SegmentLate = false,
            HasScheduleDelta = true,
            ScheduleDeltaSeconds = -2.5f,
            DoorsState = DoorState.Closed,
            DoorOpenFraction = 0f,
            DoorsInterlockDisabled = false,
            HandbrakeEngaged = true,
            DockingReady = dockingReady,
            SpeedMs = 6.3f,
            StoppedSpeedMs = 0.5f,
            StopHoldSeconds = 0.2f,
            RequiredStoppedSeconds = 0.5f,
            LongitudinalG = -0.18f,
            LateralG = 0.07f,
            JerkMs3 = 1.2f,
            RideSatisfaction = 88f,
            HarshBrakingCount = 1,
            PassengersOnBoard = 7,
            PassengerCapacity = 39,
            PassengersTransported = 3,
            DisplayedScorePercent = 87,
            BonusPoints = 120,
            PenaltyPoints = 15,
            FinalScore = 105,
            Message = "Approach the stop and open the doors.",
        };
    }

    private static GameHudSnapshot MakeFinishSnapshot() {
        return new GameHudSnapshot {
            HasSession = true,
            MissionId = "schoolbus2",
            Phase = RouteSessionPhase.Finished,
            NextStopIndex = 3,
            NextStopLabel = "-",
            DistanceToNextStop = -1f,
            ArrivalRadius = 12f,
            Finished = true,
            TimetableAvailable = true,
            SegmentRemainingSeconds = -1f,
            DoorsState = DoorState.Closed,
            HandbrakeEngaged = true,
            SpeedMs = 0f,
            StoppedSpeedMs = 0.5f,
            PassengersOnBoard = 11,
            PassengerCapacity = 39,
            PassengersTransported = 11,
            DisplayedScorePercent = 87,
            BonusPoints = 120,
            PenaltyPoints = 15,
            FinalScore = 105,
            Message = string.Empty,
            HasDebriefing = true,
            DebriefingLines = new[] { "Arrived at 4 stops", "Passengers: 11 transported" },
            HasSave = true,
            SaveRank = 1,
            HighScoreRows = new[] { "#1  TW  150", "#2  AB  120" },
            AwaitingPlayerName = true,
        };
    }

    private void Check(string description, bool condition, string? detail = null) {
        _checks++;
        if (condition) {
            GD.Print($"[ui-hud-selftest] ok   {description}");
            return;
        }
        string message = detail is null ? description : $"{description} ({detail})";
        _failures.Add(message);
        GD.PrintErr($"[ui-hud-selftest] FAIL {message}");
    }

    private void Fail(string description) {
        _checks++;
        _failures.Add(description);
        GD.PrintErr($"[ui-hud-selftest] FAIL {description}");
    }

    private void Finish() {
        if (_finished) {
            return;
        }
        _finished = true;
        if (!string.IsNullOrEmpty(_originalLocale) &&
            !string.Equals(UiL10n.Locale, _originalLocale, StringComparison.OrdinalIgnoreCase)) {
            UiL10n.SetLocale(_originalLocale);
        }
        if (_failures.Count == 0) {
            GD.Print($"UiGameHudTest PASS ({_checks} checks)");
            GetTree().Quit(0);
            return;
        }
        GD.PrintErr($"UiGameHudTest FAIL: {_failures.Count} failure(s), {_checks} checks — {_failures[0]}");
        foreach (string failure in _failures) {
            GD.PrintErr($"[ui-hud-selftest] failed: {failure}");
        }
        GetTree().Quit(1);
    }

    private bool SaveScreenshot() {
        if (string.IsNullOrWhiteSpace(_capturePath)) {
            return false;
        }
        if (DisplayServer.GetName() == "headless") {
            GD.Print("[ui-hud-test] capture skipped: headless rendering is unavailable");
            return true;
        }
        Image? image = GetViewport().GetTexture()?.GetImage();
        if (image is null) {
            GD.PushWarning("[ui-hud-test] viewport image unavailable");
            return false;
        }
        Error error = image.SavePng(_capturePath);
        if (error != Error.Ok) {
            GD.PushWarning($"[ui-hud-test] SavePng('{_capturePath}') failed: {error}");
            return false;
        }
        GD.Print($"[ui-hud-test] capture saved: {_capturePath} ({image.GetWidth()}x{image.GetHeight()})");
        return true;
    }

    private async Task NextFrames(int count) {
        for (int i = 0; i < count; i++) {
            if (!IsInsideTree()) {
                return;
            }
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }
    }

    private static bool EnvFlag(string name) {
        string? value = System.Environment.GetEnvironmentVariable(name);
        return !string.IsNullOrWhiteSpace(value) &&
               !string.Equals(value, "0", StringComparison.OrdinalIgnoreCase) &&
               !string.Equals(value, "false", StringComparison.OrdinalIgnoreCase);
    }

    private static int ParseInt(string? text, int fallback) {
        return int.TryParse(text, out int value) && value > 0 ? value : fallback;
    }
}
