using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using BusDriver.Core;
using BusDriver.Core.fs;
using BusDriver.Core.Game;
using BusDriver.Core.Terminal;
using BusDriver.Game;
using BusDriver.Vehicle;
using Godot;

namespace BusDriver.UI.Map;

/// <summary>
/// Dev preview / self-test host for the M3 route map overlay (<c>scenes/dev/UiMapPreview.tscn</c>).
///
/// <para>Builds a synthetic 5-stop <see cref="RouteDefinition"/> plus a pose-only
/// <see cref="VehicleController"/> (physics disabled: no <c>VehiclePreset</c>), wires a
/// <see cref="RouteDriveController"/> and a <see cref="RouteMapOverlay"/>, exactly like the route
/// scene will, so the projection, highlight, cvar visibility and the <c>M</c> toggle can be checked
/// headlessly without loading a map.</para>
///
/// <para>Environment flags:</para>
/// <list type="bullet">
///   <item><c>BUSDRIVER_UI_MAP_SELFTEST=1</c> — runs the assertions, prints
///   <c>UiMapPreview PASS (N checks)</c> and exits 0/1.</item>
///   <item><c>BUSDRIVER_UI_CAPTURE=&lt;png&gt;</c> — windowed runs only; saves a 1920×1080 screenshot.</item>
///   <item><c>BUSDRIVER_UI_CAPTURE_LOCALE=&lt;code&gt;</c> — locale for the screenshot (restored before exit).</item>
///   <item><c>BUSDRIVER_UI_CAPTURE_FRAMES=&lt;n&gt;</c> — capture frame (default 60).</item>
/// </list>
/// </summary>
public partial class UiMapPreviewScene : Control {
    const string EnvSelftest = "BUSDRIVER_UI_MAP_SELFTEST";
    const string EnvCapture = "BUSDRIVER_UI_CAPTURE";
    const string EnvCaptureLocale = "BUSDRIVER_UI_CAPTURE_LOCALE";
    const string EnvCaptureFrames = "BUSDRIVER_UI_CAPTURE_FRAMES";

    const string HintKey = "ui_map_hint";
    const string HintFallback = "M — toggle route map";

    RouteDriveController? _controller;
    RouteMapOverlay? _overlay;
    VehicleController? _vehicle;
    Label? _hint;
    ColorRect? _background;

    bool _selftest;
    string? _capturePath;
    string? _captureLocale;
    int _captureFrame = 60;
    int _frames;
    bool _captureShot;
    bool _finished;
    int _checks;
    int _failures;
    int _originalShowMap = 1;
    string _originalLocale = "en_us";

    /// <inheritdoc />
    public override void _Ready() {
        ProcessMode = ProcessModeEnum.Always;
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Ignore;

        _selftest = System.Environment.GetEnvironmentVariable(EnvSelftest) == "1";
        _capturePath = Trimmed(EnvCapture);
        _captureLocale = Trimmed(EnvCaptureLocale);
        if (int.TryParse(Trimmed(EnvCaptureFrames), out int frames) && frames > 0) {
            _captureFrame = frames;
        }

        // The overlay lays itself out against the viewport. Headless runs use a tiny dummy window
        // (64×64), so pin the window to the project's 1920×1080 design size before building the UI;
        // windowed capture runs keep whatever size the user launched with.
        if (DisplayServer.GetName() == "headless") {
            GetWindow().Size = new Vector2I(1920, 1080);
        }

        BuildScene();

        if (_selftest || _capturePath != null) {
            _ = RunAsync();
        }
    }

    void BuildScene() {
        _originalShowMap = ReadCvarInt();

        _background = new ColorRect {
            Name = "Backdrop",
            Color = UiPalette.Backdrop,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        AddChild(_background);
        _background.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);

        _hint = new Label {
            Name = "Hint",
            Text = UiL10n.Tr(HintKey, HintFallback),
            Position = new Vector2(48f, 40f),
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _hint.AddThemeColorOverride("font_color", UiPalette.TextOnDark);
        _hint.AddThemeFontSizeOverride("font_size", 26);
        AddChild(_hint);

        RouteDefinition route = SyntheticRoute();

        _vehicle = new VehicleController {
            Name = "PreviewVehicle",
            AutoBuild = false,
            ReadPlayerInput = false,
        };
        AddChild(_vehicle);
        _vehicle.GlobalPosition = new Vector3(340f, 0f, 230f);

        _controller = new RouteDriveController { Name = "RouteDriveController" };
        AddChild(_controller);
        _controller.Configure(route, _vehicle);

        _overlay = new RouteMapOverlay { Name = "RouteMapOverlay" };
        AddChild(_overlay);
        _overlay.SetController(_controller);
    }

    // ---------------------------------------------------------------- synthetic data

    /// <summary>
    /// Five stops on a bent north-east line. The shape is deliberately not square so the "south-up"
    /// and "east-right" tests are unambiguous: stop 0 is the south-west corner, stop 4 the far
    /// north-east one.
    /// </summary>
    static RouteDefinition SyntheticRoute() {
        var positions = new[] {
            new Vec3(0f, 0f, 0f),
            new Vec3(220f, 0f, 140f),
            new Vec3(480f, 0f, 320f),
            new Vec3(640f, 0f, 620f),
            new Vec3(700f, 0f, 960f),
        };
        var stops = new RouteStopDefinition[positions.Length];
        for (int i = 0; i < positions.Length; i++) {
            stops[i] = new RouteStopDefinition {
                Order = i,
                StopId = (uint)(i + 1),
                StopNum = (ushort)i,
                BusStopDefName = $"preview_stop_{i + 1}",
                Position = positions[i],
                // Straight north-facing stops: headings are not used by the map (only stop positions).
                Direction = new Vec3(0f, 0f, 1f),
                Forward = new Vec3(0f, 0f, 1f),
                HeadingDegrees = 0f,
                ApproachForward = new Vec3(0f, 0f, 1f),
                ApproachHeadingDegrees = 0f,
                PlannedDriveSeconds = 60,
                PlannedDwellSeconds = 10,
                PlannedArrivalSeconds = 60 * (i + 1) + 10 * i,
                PlannedDepartureSeconds = 60 * (i + 1) + 10 * (i + 1),
                EnteringPassengers = 3,
                MaxLeavingPassengers = 2,
            };
        }
        return new RouteDefinition {
            MissionId = "ui_map_preview",
            MissionUnitName = "ui_map_preview",
            RoutePath = "def/route/ui_map_preview.sii",
            ControllerType = "BusLane",
            ControllerKind = MissionControllerKind.BusLane,
            MapName = "bus1",
            MapPath = "maps/bus1.mbd",
            TimetableAvailable = false,
            VehicleCapacitySitting = 40,
            VehicleCapacityStanding = 20,
            Stops = stops,
            Spawn = new RouteSpawnPose {
                Position = positions[0],
                Forward = new Vec3(0f, 0f, 1f),
                HeadingDegrees = 0f,
            },
        };
    }

    // ---------------------------------------------------------------- async drivers

    async Task RunAsync() {
        await NextFramesAsync(4);
        if (_capturePath != null) {
            PrepareCapture();
            return;
        }
        await RunSelftestAsync();
        Finish();
    }

    void PrepareCapture() {
        _originalLocale = UiL10n.Locale;
        if (!string.IsNullOrEmpty(_captureLocale) && !UiL10n.SetLocale(_captureLocale!)) {
            GD.PushWarning($"[ui-map-preview] locale '{_captureLocale}' unavailable");
        }
        if (_hint != null) {
            _hint.Text = UiL10n.Tr(HintKey, HintFallback);
        }
        SetCvarInt(1);
        if (_vehicle != null) {
            // Show the bus on the second leg with a heading that is not axis-aligned.
            _vehicle.GlobalPosition = new Vector3(340f, 0f, 230f);
            _vehicle.Rotation = new Vector3(0f, Mathf.DegToRad(-35f), 0f);
        }
        GD.Print($"[ui-map-preview] presenting map locale={UiL10n.Locale}");
    }

    async Task RunSelftestAsync() {
        _originalLocale = UiL10n.Locale;
        SetCvarInt(1);
        await NextFramesAsync(2);

        Check(_controller != null, "synthetic RouteDriveController built");
        Check(_overlay != null, "RouteMapOverlay built");
        Check(_overlay?.GetParent() == this, "overlay is parented to the preview scene");
        Check(RouteMapOverlay.OverlayLayer == 20, "overlay layer constant is 20");
        Check(_overlay?.Layer == 20, "overlay CanvasLayer.Layer is 20");
        Check(_overlay?.Controller == _controller, "overlay mirrors the controller");

        RunProjectionChecks();
        RunOverlayChecks();
        RunRoadMapChecks();
        await RunVisibilityChecksAsync();

        Check(UiL10n.Tr(RouteMapOverlay.TitleKey, RouteMapOverlay.TitleFallback).Length > 0,
            "ui_map_title resolves");
        Check(RouteMapOverlay.LegendNextText.Length > 0 && RouteMapOverlay.LegendStopText.Length > 0 &&
              RouteMapOverlay.LegendBusText.Length > 0, "legend keys resolve");
        Check(_hint?.Text.Length > 0, "preview hint resolves");
    }

    void RunProjectionChecks() {
        RouteDefinition route = _controller!.Route;
        var area = new Rect2(0f, 0f, 800f, 600f);
        var projection = RouteMapProjection.FromRoute(route, area, 20f);

        Check(projection.ProjectedPoints.Count == 5, "one projected point per stop");
        Check(projection.Scale > 0f, "uniform scale is positive");
        Check(projection.WorldBounds.Size.X >= 700f - 0.01f && projection.WorldBounds.Size.Y >= 960f - 0.01f,
            "world AABB covers the synthetic route");
        Check(area.Grow(-20f).HasPoint(projection.Bounds.Position) &&
              area.Grow(-20f).End.X >= projection.Bounds.End.X - 0.01f &&
              area.Grow(-20f).End.Y >= projection.Bounds.End.Y - 0.01f,
            "projected bounds honour area minus padding");
        Check(projection.Scale > 0f &&
              Near(projection.Bounds.Size.X, projection.WorldBounds.Size.X * projection.Scale) &&
              Near(projection.Bounds.Size.Y, projection.WorldBounds.Size.Y * projection.Scale),
            "projection keeps an equal aspect ratio (uniform scale)");

        // South-up: the north-most stop (max Z) must have the largest screen Y (original map art).
        int north = 0, south = 0, east = 0, west = 0;
        for (int i = 1; i < route.Stops.Length; i++) {
            if (route.Stops[i].Position.z > route.Stops[north].Position.z) north = i;
            if (route.Stops[i].Position.z < route.Stops[south].Position.z) south = i;
            if (route.Stops[i].Position.x > route.Stops[east].Position.x) east = i;
            if (route.Stops[i].Position.x < route.Stops[west].Position.x) west = i;
        }
        Check(projection.ProjectedPoints[north].Y > projection.ProjectedPoints[south].Y,
            "south-up: larger world Z projects to a larger screen Y");
        Check(projection.ProjectedPoints[east].X > projection.ProjectedPoints[west].X,
            "east-right: larger world X projects to a larger screen X");
        Check(RouteMapProjection.HeadingToScreenDirection(0f).DistanceTo(new Vector2(0f, 1f)) < 0.001f,
            "heading 0° (+Z) points down on screen");
        Check(RouteMapProjection.HeadingToScreenDirection(90f).DistanceTo(new Vector2(1f, 0f)) < 0.001f,
            "heading 90° (+X) points right on screen");

        Vector2 worldCenter = projection.WorldBounds.GetCenter();
        Vector2 projectedCenter = projection.Project(new Vec2(worldCenter.X, worldCenter.Y));
        Check(projectedCenter.DistanceTo(projection.Bounds.GetCenter()) < 0.5f,
            "world AABB centre projects to the bounds centre");
        Check(projection.Unproject(projection.ProjectedPoints[2]).DistanceTo(new Vector2(
                  route.Stops[2].Position.x, route.Stops[2].Position.z)) < 0.5f,
            "unproject round-trips stop 3");

        // Degenerate: three identical stops (single point) must not divide by zero.
        var samePoint = new[] { new Vec3(10f, 0f, 20f), new Vec3(10f, 0f, 20f), new Vec3(10f, 0f, 20f) };
        var degenerate = new RouteMapProjection(samePoint, new Rect2(0f, 0f, 400f, 300f), 15f);
        Check(float.IsFinite(degenerate.Scale) && degenerate.Scale > 0f, "degenerate route keeps a finite scale");
        Check(degenerate.ProjectedPoints.Count == 3 &&
              degenerate.ProjectedPoints[0].DistanceTo(degenerate.ProjectedPoints[2]) < 0.001f,
            "degenerate route projects every point to the same spot");
        Check(new Rect2(0f, 0f, 400f, 300f).Grow(-15f).HasPoint(degenerate.ProjectedPoints[0]),
            "degenerate content stays inside the padded area");
        var empty = new RouteMapProjection(Array.Empty<Vec3>(), new Rect2(0f, 0f, 400f, 300f), 15f);
        Check(empty.ProjectedPoints.Count == 0 && empty.Scale == 0f, "empty route projects nothing");
    }

    void RunOverlayChecks() {
        RouteMapOverlay overlay = _overlay!;
        Check(overlay.StopMarkers.Count == 5, "overlay projects five stop markers");
        Check(overlay.PolylineSegmentCount == 4, "overlay draws four polyline segments");
        Check(overlay.NextStopIndex == _controller!.Session.NextStopIndex,
            "next-stop highlight follows RouteSession.NextStopIndex");
        Check(overlay.NextStopIndex == 1, "session starts at stop index 1");
        Check(overlay.NextStopMarker is Vector2 next && next.DistanceTo(overlay.StopMarkers[1]) < 0.001f,
            "next-stop marker is stop #2");
        Check(overlay.PanelRect.Size.X > 0f && overlay.PanelRect.Size.Y > 0f, "panel rect is non-empty");
        Check(overlay.PanelRect.End.X <= ReadViewportSize().X + 0.5f &&
              overlay.PanelRect.End.Y <= ReadViewportSize().Y + 0.5f, "panel fits inside the viewport");
        Check(overlay.MapRect.Size.X > 0f && overlay.MapRect.Size.Y > 0f &&
              overlay.PanelRect.Encloses(overlay.MapRect), "map drawing area is inside the panel");

        Check(overlay.VehicleMarker is Vector2 marker && overlay.Projection?.ContainsScreenPoint(marker) == true,
            "vehicle marker is projected inside the route bounds");
        Check(overlay.VehicleDirection is Vector2 down && down.DistanceTo(new Vector2(0f, 1f)) < 0.01f,
            "vehicle heading 0° points down on the south-up map");

        if (_vehicle != null) {
            _vehicle.Rotation = new Vector3(0f, Mathf.Pi * 0.5f, 0f);
            Vector2? rotated = overlay.VehicleDirection;
            Check(rotated is Vector2 right && right.DistanceTo(new Vector2(1f, 0f)) < 0.01f,
                "vehicle facing +X points right on the map");
            _vehicle.Rotation = Vector3.Zero;
        }

        Check(overlay.Projection != null && overlay.MapRect.HasPoint(overlay.StopMarkers[0]),
            "stop markers live inside the map drawing area");
        Check(RouteMapOverlay.TitleText.Length > 0, "title text is localized");
    }

    /// <summary>
    /// City-area map rule: the original map screen fills City rectangles and omits roads whose
    /// auto city-area bit is set and whose two end nodes are both city nodes. The predicate depends
    /// only on data, so it is checked against a synthetic MBD here.
    /// </summary>
    void RunRoadMapChecks() {
        MbdNode Node(float x, float z, uint flag) => new() {
            position = new Vec3(x, 0f, z),
            flag = flag,
        };

        const uint CityNode = RoadMapData.CityAreaNodeFlag;
        const uint AutoRoad = RoadMapData.CityAreaRoadFlag;
        MbdNode[] nodes = [
            Node(340f, 230f, CityNode),
            Node(300f, 200f, CityNode),
            Node(400f, 300f, CityNode),
            Node(900f, 900f, 0u),
            Node(320f, 250f, CityNode),
            Node(360f, 260f, 0u),
        ];

        static MbdFile.Road Road(uint start, uint end, uint flag) {
            var road = new MbdFile.Road(0) {
                startIndex = start,
                endIndex = end,
                flag = flag,
            };
            return road;
        }

        MbdFile map = new() {
            nodeCount = (uint)nodes.Length,
            originCount = 6,
            nodes = nodes,
            origins = [
                new MbdFile.City(0) {
                    nodeIndex = 0,
                    width = 500f,
                    height = 500f,
                    cityName = new Token("part1"),
                },
                Road(1, 2, AutoRoad | 0x2000u),  // both ends inside → hidden
                Road(1, 3, AutoRoad),            // one end outside → kept
                Road(2, 4, 0x2000u),             // both ends inside but no auto bit → kept
                Road(1, 5, AutoRoad),            // end node not a city node → kept
                // Unselected City item (no city_data token): the original map collects no rectangle.
                new MbdFile.City(1) {
                    nodeIndex = 0,
                    width = 500f,
                    height = 500f,
                    cityName = new Token(0),
                },
            ],
        };

        RoadMapData? data = RoadMapData.BuildForRoute(map, _controller!.Route, 800f);
        Check(data != null, "city-area: RoadMapData builds for a synthetic MBD");
        if (data == null) {
            return;
        }

        Check(data.CityCount == 1,
            "city-area: one selected City rectangle collected (unselected City item ignored)");
        Check(data.Cities.Count == 1 &&
              data.Cities[0].WorldBounds.IsEqualApprox(new Rect2(90f, -20f, 500f, 500f)),
            "city-area: rectangle is centred on the anchor node with width×height extents");
        Check(data.RoadCount == 4, "city-area: four synthetic roads collected");
        Check(data.Roads[0].EndsInsideCity, "city-area: both-ends-inside road is hidden");
        Check(!data.Roads[1].EndsInsideCity, "city-area: one-end-outside road stays visible");
        Check(!data.Roads[2].EndsInsideCity, "city-area: road without the auto bit stays visible");
        Check(!data.Roads[3].EndsInsideCity, "city-area: road with a non-city end node stays visible");
    }

    async Task RunVisibilityChecksAsync() {
        RouteMapOverlay overlay = _overlay!;

        SetCvarInt(0);
        await NextFramesAsync(2);
        Check(!overlay.IsOverlayVisible && !overlay.WantsVisible, "g_show_map=0 hides the overlay");

        SetCvarInt(1);
        await NextFramesAsync(2);
        Check(overlay.IsOverlayVisible && overlay.WantsVisible, "g_show_map=1 shows the overlay");

        Check(await PressMapKeyAsync(), "M key toggles the overlay");
        Check(ReadCvarInt() == 0, "M key writes g_show_map=0 back to the cvar");
        Check(await PressMapKeyAsync(), "M key toggles the overlay back");
        Check(ReadCvarInt() == 1, "M key writes g_show_map=1 back to the cvar");

        overlay.SetController(null);
        await NextFramesAsync(1);
        Check(!overlay.IsOverlayVisible && overlay.StopMarkers.Count == 0 && overlay.Projection == null,
            "no controller means nothing is drawn");
        overlay.SetController(_controller);
        await NextFramesAsync(1);
        Check(overlay.IsOverlayVisible, "re-assigning the controller restores the map");
        Check(overlay.StopMarkers.Count == 5, "re-assigning the controller rebuilds the markers");
    }

    async Task<bool> PressMapKeyAsync() {
        bool before = _overlay?.IsOverlayVisible ?? false;
        SendKey(RouteMapOverlay.ToggleKey, pressed: true);
        SendKey(RouteMapOverlay.ToggleKey, pressed: false);
        await NextFramesAsync(2);
        if ((_overlay?.IsOverlayVisible ?? false) == before) {
            // Headless runs have no OS input queue; feed the same event straight into the handler so the
            // toggle path (cvar write-back included) is still exercised. Windowed runs use the real queue.
            try {
                _overlay?._UnhandledInput(new InputEventKey {
                    Keycode = RouteMapOverlay.ToggleKey,
                    PhysicalKeycode = RouteMapOverlay.ToggleKey,
                    Pressed = true,
                });
            } catch (Exception e) {
                Fail($"map key handler threw: {e.Message}");
                return false;
            }
            await NextFramesAsync(1);
        }
        return (_overlay?.IsOverlayVisible ?? false) != before;
    }

    static void SendKey(Key key, bool pressed) {
        Input.ParseInputEvent(new InputEventKey {
            Keycode = key,
            PhysicalKeycode = key,
            Pressed = pressed,
            Echo = false,
        });
    }

    // ---------------------------------------------------------------- capture / lifecycle

    /// <inheritdoc />
    public override void _Process(double delta) {
        _frames++;
        if (_capturePath == null || _captureShot || _finished || _frames < _captureFrame) {
            return;
        }
        _captureShot = true;
        try {
            Image image = GetViewport().GetTexture().GetImage();
            Error error = image.SavePng(_capturePath);
            if (error == Error.Ok) {
                GD.Print($"[ui-map-preview] capture saved: {_capturePath} ({image.GetWidth()}x{image.GetHeight()})");
            } else {
                GD.PushWarning($"[ui-map-preview] saving screenshot failed: {error}");
            }
        } catch (Exception e) {
            GD.PushWarning($"[ui-map-preview] screenshot failed: {e.Message}");
        }
        RestoreState();
        _finished = true;
        GetTree().Quit(0);
    }

    void Finish() {
        if (_finished) {
            return;
        }
        _finished = true;
        RestoreState();
        if (_failures == 0) {
            GD.Print($"UiMapPreview PASS ({_checks} checks)");
            GetTree().Quit(0);
        } else {
            GD.Print($"UiMapPreview FAIL: {_failures} of {_checks} checks failed");
            GetTree().Quit(1);
        }
    }

    void RestoreState() {
        SetCvarInt(_originalShowMap);
        if (UiL10n.Locale != _originalLocale) {
            UiL10n.SetLocale(_originalLocale);
        }
    }

    void Check(bool condition, string label) {
        _checks++;
        if (condition) {
            GD.Print($"[ui-map-preview] ok: {label}");
        } else {
            Fail(label);
        }
    }

    void Fail(string label) {
        if (_checks == 0 || _checks == _failures) {
            _checks++;
        }
        _failures++;
        GD.PrintErr($"[ui-map-preview] FAIL: {label}");
    }

    // ---------------------------------------------------------------- cvar helpers

    static ConsoleCvarStore? Cvars() {
        try {
            DebugConsole? console = DebugConsole.Instance;
            if (console == null || !GodotObject.IsInstanceValid(console)) {
                return null;
            }
            return console.Session?.Cvars;
        } catch (Exception) {
            return null;
        }
    }

    static int ReadCvarInt() {
        ConsoleCvarStore? store = Cvars();
        return store?.GetInt(RouteMapOverlay.CvarName)
               ?? UiSettings.GetInt(RouteMapOverlay.CvarName, 1);
    }

    static void SetCvarInt(int value) {
        string text = value.ToString(CultureInfo.InvariantCulture);
        ConsoleCvarStore? store = Cvars();
        if (store != null) {
            if (!store.SetString(RouteMapOverlay.CvarName, text, out string error)) {
                GD.PushWarning($"[ui-map-preview] could not set {RouteMapOverlay.CvarName}: {error}");
            }
            return;
        }
        UiSettings.SetInt(RouteMapOverlay.CvarName, value);
    }

    // ---------------------------------------------------------------- misc helpers

    static bool Near(float a, float b, float epsilon = 0.01f) => Mathf.Abs(a - b) <= epsilon;

    Vector2 ReadViewportSize() {
        Vector2 size = GetViewport()?.GetVisibleRect().Size ?? Vector2.Zero;
        return size.X > 1f && size.Y > 1f ? size : new Vector2(1920f, 1080f);
    }

    static string? Trimmed(string name) {
        string? value = System.Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    static async Task NextFramesAsync(int count) {
        SceneTree tree = Engine.GetMainLoop() as SceneTree ?? throw new InvalidOperationException("no SceneTree");
        for (int i = 0; i < count; i++) {
            await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        }
    }
}
