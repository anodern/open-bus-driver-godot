using System;
using System.Collections.Generic;
using BusDriver.Core;
using BusDriver.Core.Game;
using BusDriver.Core.Terminal;
using BusDriver.Game;
using BusDriver.Vehicle;
using Godot;

namespace BusDriver.UI.Map;

/// <summary>
/// In-mission 2D route map overlay (docs/ui-development-plan.md §5 M3: <c>UiMapOverlay</c>).
///
/// <para><b>What it draws</b> (one <c>CanvasLayer</c> at <see cref="OverlayLayer"/>, artwork inside a
/// single <see cref="Control"/> <c>_Draw</c>): a translucent map panel with the route polyline
/// (straight stop-to-stop segments — the M3 approximation of the original road-geometry line), one
/// dot + number per <see cref="RouteStopDefinition"/>, a larger gold highlight for the next stop
/// (<see cref="RouteSession.NextStopIndex"/>), a heading arrow for the player vehicle, the title and a
/// legend. The map uses <see cref="RouteMapProjection"/>: south-up (world +Z = screen down), uniform
/// scale, no distortion.</para>
///
/// <para><b>Visibility.</b> Mirrors the original <c>g_show_map</c> cvar (M3 parity: the original
/// <c>ui_map</c>/<c>ui_map_overlay</c> windows are toggled by that cvar and an input binding). The
/// overlay reads <c>g_show_map</c> from the debug-console cvar store, follows changes made elsewhere
/// (console <c>uset g_show_map 0</c>, config reload) via <see cref="ConsoleCvarStore.Changed"/>, and
/// <see cref="ToggleKey"/> (<c>M</c>) flips the overlay and writes the new value back to the cvar so
/// the choice is shared with the console/options instead of living in a private field. With no
/// controller assigned (menu, loading) nothing is drawn.</para>
/// </summary>
public partial class RouteMapOverlay : CanvasLayer {
    static Color DarkPanel => UiPalette.SurfacePanel;
    static Color DarkBorder => UiPalette.BorderStrong;
    static Color DarkInset => UiPalette.SurfaceInset;
    static Color DarkText => UiPalette.TextPrimary;
    static Color DarkMuted => UiPalette.TextSecondary;
    static Color DarkGold => UiPalette.Accent;

    static readonly Color CityAreaFill = new(0.098f, 0.125f, 0.160f, 0.72f);
    static readonly Color CityAreaBorder = new(0.22f, 0.27f, 0.32f, 0.85f);

    /// <summary>Canvas layer used by the overlay (the mission HUD is 10; the loading overlay is 120).</summary>
    public const int OverlayLayer = 20;

    /// <summary>Original cvar that toggles the in-mission map.</summary>
    public const string CvarName = "g_show_map";

    /// <summary>Key that toggles the map in game (M; the original has a <c>ui_map</c> binding).</summary>
    public const Key ToggleKey = Key.M;

    // i18n keys (fallbacks are the English text reported to the Lead; translations are a later task).
    /// <summary>Panel title.</summary>
    public const string TitleKey = "ui_map_title";
    public const string TitleFallback = "ROUTE MAP";
    /// <summary>Legend: a normal stop.</summary>
    public const string LegendStopKey = "ui_map_legend_stop";
    public const string LegendStopFallback = "stop";
    /// <summary>Legend: the next stop highlight.</summary>
    public const string LegendNextKey = "ui_map_legend_next";
    public const string LegendNextFallback = "next stop";
    /// <summary>Legend: the player vehicle.</summary>
    public const string LegendBusKey = "ui_map_legend_bus";
    public const string LegendBusFallback = "bus";

    const bool DefaultVisible = false;

    readonly UiMetrics _metrics = new();
    readonly List<Vector2> _stopMarkers = new();

    MapCanvas _canvas = null!;
    ConsoleCvarStore? _store;
    bool _cvarSubscribed;
    IDisposable? _backToken;

    RouteDriveController? _controller;
    RoadMapData? _roads;
    RouteDefinition? _projectionRoute;
    RouteDriveController? _projectionController;
    Rect2 _projectionMapRect;
    RouteMapProjection? _projection;
    bool _geometryValid;

    Rect2 _panelRect;
    Rect2 _headerRect;
    Rect2 _mapRect;
    Rect2 _legendRect;

    int _nextStopIndex = -1;
    int _polylineSegments;
    Vector2? _vehicleMarker;
    Vector2? _vehicleDirection;
    bool _visibleWanted = DefaultVisible;

    /// <summary>Controller whose route/vehicle the overlay mirrors; <c>null</c> hides the map.</summary>
    public RouteDriveController? Controller => _controller;

    /// <summary>The cvar store the overlay is bound to (null before autoloads are ready).</summary>
    public ConsoleCvarStore? CvarStore => _store;

    /// <summary>True when the cvar and controller both allow drawing.</summary>
    public bool IsOverlayVisible => _canvas != null && _canvas.Visible;

    /// <summary>Last known <c>g_show_map</c> state (before the "no controller" draw gate).</summary>
    public bool WantsVisible => _visibleWanted;

    /// <summary>Projection currently used for drawing (null until a controller with stops is assigned).</summary>
    public RouteMapProjection? Projection {
        get {
            TryBuildLayout();
            return _projection;
        }
    }

    /// <summary>Screen-space stop dots in route order.</summary>
    public IReadOnlyList<Vector2> StopMarkers {
        get {
            TryBuildLayout();
            return _stopMarkers;
        }
    }

    /// <summary>Screen-space position of the next stop highlight, or null when the route is finished.</summary>
    public Vector2? NextStopMarker {
        get {
            TryBuildLayout();
            return _nextStopIndex >= 0 && _nextStopIndex < _stopMarkers.Count ? _stopMarkers[_nextStopIndex] : null;
        }
    }

    /// <summary>Index the overlay highlights as the next stop, or -1 when the mission is finished.</summary>
    public int NextStopIndex {
        get {
            TryBuildLayout();
            return _nextStopIndex;
        }
    }

    /// <summary>Projected vehicle position, or null when there is no drawable route.</summary>
    public Vector2? VehicleMarker {
        get {
            TryBuildLayout();
            return _vehicleMarker;
        }
    }

    /// <summary>Unit screen direction of the vehicle's +Z forward axis, or null when unavailable.</summary>
    public Vector2? VehicleDirection {
        get {
            TryBuildLayout();
            return _vehicleDirection;
        }
    }

    /// <summary>Number of drawn polyline segments (stops − 1).</summary>
    public int PolylineSegmentCount {
        get {
            TryBuildLayout();
            return _polylineSegments;
        }
    }

    /// <summary>Screen-space panel rectangle.</summary>
    public Rect2 PanelRect {
        get {
            TryBuildLayout();
            return _panelRect;
        }
    }

    /// <summary>Screen-space drawing area for the route inside the panel (title/legend excluded).</summary>
    public Rect2 MapRect {
        get {
            TryBuildLayout();
            return _mapRect;
        }
    }

    /// <summary>Localized title currently shown.</summary>
    public static string TitleText => UiL10n.Tr(TitleKey, TitleFallback);

    /// <summary>Localized "next stop" legend text.</summary>
    public static string LegendNextText => UiL10n.Tr(LegendNextKey, LegendNextFallback);

    /// <summary>Localized "stop" legend text.</summary>
    public static string LegendStopText => UiL10n.Tr(LegendStopKey, LegendStopFallback);

    /// <summary>Localized "bus" legend text.</summary>
    public static string LegendBusText => UiL10n.Tr(LegendBusKey, LegendBusFallback);

    /// <inheritdoc />
    public override void _Ready() {
        Layer = OverlayLayer;
        ProcessMode = ProcessModeEnum.Always;

        Vector2 viewport = ReadViewportSize();
        _metrics.Update(viewport);

        _canvas = new MapCanvas {
            Name = "MapCanvas",
            OwnerOverlay = this,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        AddChild(_canvas);
        _canvas.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        _canvas.Theme = UiThemeFactory.Build(_metrics);

        _metrics.Changed += OnMetricsChanged;
        GetViewport().SizeChanged += OnViewportSizeChanged;

        TrySubscribeCvar();
        SyncFromCvar();
        _backToken = UiBackRouter.Register(this, 30, HandleBackRequest);
    }

    /// <summary>System back closes the route map before the pause menu opens.</summary>
    bool HandleBackRequest() {
        if (!WantsVisible) {
            return false;
        }
        ToggleVisible();
        return true;
    }

    public override void _Notification(int what) {
        if (what == UiBackRouter.GoBackNotification) {
            UiBackRouter.Dispatch();
        }
    }

    /// <inheritdoc />
    public override void _ExitTree() {
        _backToken?.Dispose();
        _backToken = null;
        if (_cvarSubscribed && _store != null) {
            _store.Changed -= OnCvarChanged;
        }
        _cvarSubscribed = false;
        _metrics.Changed -= OnMetricsChanged;
        Viewport? viewport = GetViewport();
        if (viewport != null) {
            viewport.SizeChanged -= OnViewportSizeChanged;
        }
    }

    /// <inheritdoc />
    public override void _Process(double delta) {
        // The console autoload can finish initializing after a dev scene (or be replaced by tests):
        // retry the cvar subscription cheaply instead of requiring a fixed boot order.
        if (!_cvarSubscribed) {
            TrySubscribeCvar();
            if (_cvarSubscribed) {
                SyncFromCvar();
            }
        }

        _metrics.Update(ReadViewportSize());
        if (_canvas != null && _canvas.Visible) {
            _canvas.QueueRedraw();
        }
    }

    /// <inheritdoc />
    public override void _UnhandledInput(InputEvent @event) {
        if (@event is not InputEventKey key || !key.Pressed || key.Echo) {
            return;
        }
        if (key.Keycode != ToggleKey && key.PhysicalKeycode != ToggleKey) {
            return;
        }
        ToggleVisible();
        GetViewport().SetInputAsHandled();
    }

    /// <summary>Assigns (or clears) the controller to mirror. Passing null hides the map without touching the cvar.</summary>
    public void SetController(RouteDriveController? controller) {
        _controller = controller;
        InvalidateGeometry();
        ApplyVisibility();
        _canvas?.QueueRedraw();
    }

    /// <summary>Assigns the road extract drawn under the route/stops (null keeps the plain stop line).</summary>
    public void SetRoadMap(RoadMapData? roads) {
        _roads = roads;
        _canvas?.QueueRedraw();
    }

    /// <summary>
    /// Flips the map and writes the new state back to <c>g_show_map</c> (the cvar stays the single
    /// source of truth; console/options changes are picked up through <see cref="ConsoleCvarStore.Changed"/>).
    /// </summary>
    /// <returns>The new <c>g_show_map</c> state.</returns>
    public bool ToggleVisible() {
        bool next = !_visibleWanted;
        SetVisibleWanted(next, writeCvar: true);
        return next;
    }

    // ---------------------------------------------------------------- cvar bridge

    void TrySubscribeCvar() {
        if (_cvarSubscribed) {
            return;
        }
        ConsoleCvarStore? store = TryGetCvarStore();
        if (store == null) {
            return;
        }
        _store = store;
        store.Changed += OnCvarChanged;
        _cvarSubscribed = true;
    }

    static ConsoleCvarStore? TryGetCvarStore() {
        try {
            DebugConsole? console = DebugConsole.Instance;
            if (console == null || !GodotObject.IsInstanceValid(console)) {
                return null;
            }
            return console.Session?.Cvars;
        } catch (Exception) {
            // The autoload may be mid-teardown: treat the cvar store as unavailable this frame.
            return null;
        }
    }

    void OnCvarChanged(ConsoleCvar cvar) {
        if (!string.Equals(cvar.Name, CvarName, StringComparison.Ordinal)) {
            return;
        }
        SetVisibleWanted(cvar.AsInt() != 0, writeCvar: false);
    }

    void SyncFromCvar() {
        int value = _store?.GetInt(CvarName) ?? (DefaultVisible ? 1 : 0);
        SetVisibleWanted(value != 0, writeCvar: false);
    }

    void SetVisibleWanted(bool visible, bool writeCvar) {
        _visibleWanted = visible;
        if (writeCvar && _store != null) {
            string text = visible ? "1" : "0";
            if (!_store.SetString(CvarName, text, out string error)) {
                GD.PushWarning($"[ui-map] could not write cvar '{CvarName}': {error}");
            }
        }
        ApplyVisibility();
        _canvas?.QueueRedraw();
    }

    void ApplyVisibility() {
        if (_canvas == null) {
            return;
        }
        _canvas.Visible = _visibleWanted && HasDrawableRoute();
    }

    bool HasDrawableRoute() => _controller?.Route is { Stops.Length: > 0 };

    void OnMetricsChanged() => InvalidateGeometry();

    void OnViewportSizeChanged() {
        _metrics.Update(ReadViewportSize());
        InvalidateGeometry();
        _canvas?.QueueRedraw();
    }

    void InvalidateGeometry() {
        _geometryValid = false;
        _projection = null;
        _projectionRoute = null;
        _projectionController = null;
        _stopMarkers.Clear();
        _vehicleMarker = null;
        _vehicleDirection = null;
        _nextStopIndex = -1;
        _polylineSegments = 0;
    }

    Vector2 ReadViewportSize() {
        Vector2 size = GetViewport()?.GetVisibleRect().Size ?? Vector2.Zero;
        if (size.X <= 1f || size.Y <= 1f || !float.IsFinite(size.X) || !float.IsFinite(size.Y)) {
            // Very early in startup the window may not be sized yet; the design baseline keeps the
            // first layout valid instead of drawing into a 0-sized rect.
            size = new Vector2(1920f, 1080f);
        }
        return size;
    }

    // ---------------------------------------------------------------- layout

    bool TryBuildLayout() {
        if (_canvas == null || _controller == null || _controller.Route == null ||
            _controller.Route.Stops.Length == 0) {
            return false;
        }
        if (!_geometryValid) {
            BuildGeometry();
        }
        if (_projection == null) {
            return false;
        }
        RefreshDynamicMarkers();
        return true;
    }

    void BuildGeometry() {
        RouteDefinition route = _controller!.Route!;
        Vector2 viewport = ReadViewportSize();
        _metrics.Update(viewport);
        float s = Mathf.Max(_metrics.Scale, 0.0001f);

        // Centered Transit Cockpit route map modal (880×560 design px, gracefully clamped).
        float margin = 36f * s;
        float panelWidth = Mathf.Min(880f * s, Mathf.Max(320f * s, viewport.X - margin * 2f));
        float panelHeight = Mathf.Min(560f * s, Mathf.Max(260f * s, viewport.Y - margin * 2f));
        float panelX = Mathf.Max(margin, (viewport.X - panelWidth) * 0.5f);
        float panelY = Mathf.Max(margin, (viewport.Y - panelHeight) * 0.46f);
        _panelRect = new Rect2(panelX, panelY, panelWidth, panelHeight);

        float headerHeight = 52f * s;
        _headerRect = new Rect2(_panelRect.Position, new Vector2(_panelRect.Size.X, headerHeight));
        float padX = 16f * s;
        float legendHeight = 40f * s;
        var mapPosition = _panelRect.Position + new Vector2(padX, headerHeight + 14f * s);
        var mapSize = new Vector2(
            Mathf.Max(1f, _panelRect.Size.X - padX * 2f),
            Mathf.Max(1f, _panelRect.Size.Y - headerHeight - 14f * s - legendHeight - padX));
        _mapRect = new Rect2(mapPosition, mapSize);
        _legendRect = new Rect2(
            new Vector2(_panelRect.Position.X, _panelRect.End.Y - legendHeight - padX * 0.4f),
            new Vector2(_panelRect.Size.X, legendHeight));

        bool reuse = _projection != null
                     && ReferenceEquals(_projectionRoute, route)
                     && ReferenceEquals(_projectionController, _controller)
                     && _projectionMapRect.IsEqualApprox(_mapRect);
        if (!reuse) {
            _projection = RouteMapProjection.FromRoute(route, _mapRect, 10f * s);
            _projectionRoute = route;
            _projectionController = _controller;
            _projectionMapRect = _mapRect;
            _stopMarkers.Clear();
            for (int i = 0; i < route.Stops.Length; i++) {
                _stopMarkers.Add(_projection.Project(route.Stops[i].Position));
            }
            _polylineSegments = Mathf.Max(0, route.Stops.Length - 1);
        }
        _geometryValid = true;
    }

    void RefreshDynamicMarkers() {
        RouteDriveController controller = _controller!;
        RouteDefinition route = controller.Route;
        int next = controller.Session?.NextStopIndex ?? -1;
        if (next < 0 || next >= route.Stops.Length || controller.Session?.Phase == RouteSessionPhase.Finished) {
            next = -1;
        }
        _nextStopIndex = next;

        VehicleController? vehicle = controller.Vehicle;
        if (vehicle == null || _projection == null) {
            _vehicleMarker = null;
            _vehicleDirection = null;
            return;
        }
        _vehicleMarker = _projection.Project(vehicle.GlobalPosition);
        // VehicleController local frame: +Z forward (AGENTS.md). Project that axis to screen space.
        Vector3 forward = vehicle.GlobalTransform.Basis.Z;
        var direction = new Vector2(forward.X, forward.Z);
        _vehicleDirection = direction.LengthSquared() > 0.000001f ? direction.Normalized() : new Vector2(0f, -1f);
    }

    // ---------------------------------------------------------------- drawing

    void DrawOverlay(CanvasItem canvas) {
        if (!TryBuildLayout()) {
            return;
        }
        RouteDefinition route = _controller!.Route!;
        Font font = _canvas.GetThemeDefaultFont() ?? ThemeDB.FallbackFont;
        float s = Mathf.Max(_metrics.Scale, 0.0001f);

        // Dark route-advisor skin: near-black panel, thin border, flat header with a hairline.
        canvas.DrawRect(new Rect2(_panelRect.Position + new Vector2(5f * s, 7f * s), _panelRect.Size),
            new Color(0f, 0f, 0f, 0.45f));
        canvas.DrawRect(_panelRect, DarkPanel);
        canvas.DrawRect(_panelRect, DarkBorder, false, Mathf.Max(1f, 1.2f * s));
        canvas.DrawRect(_headerRect, DarkPanel);
        canvas.DrawLine(new Vector2(_headerRect.Position.X, _headerRect.End.Y),
            new Vector2(_headerRect.End.X, _headerRect.End.Y), DarkBorder, Mathf.Max(1f, s), true);

        int titleSize = Mathf.Max(10, _metrics.Px(18f));
        DrawCenteredText(canvas, font, _headerRect, TitleText, titleSize, DarkText);
        string mission = route.MissionId;
        if (!string.IsNullOrEmpty(mission)) {
            int smallSize = Mathf.Max(9, _metrics.SmallFontSize - 6);
            float width = Measure(font, mission, smallSize).X;
            Vector2 topLeft = new(_headerRect.End.X - width - 10f * s,
                _headerRect.Position.Y + _headerRect.Size.Y - Measure(font, mission, smallSize).Y - 4f * s);
            DrawText(canvas, font, topLeft, mission, smallSize, new Color(DarkMuted.R, DarkMuted.G, DarkMuted.B, 0.9f));
        }

        // Map area: dark inset + hairline border.
        canvas.DrawRect(_mapRect, DarkInset);
        canvas.DrawRect(_mapRect, new Color(0.12f, 0.14f, 0.16f), false, Mathf.Max(1f, s));

        // City areas sit under the road layer: the original map screen fills the City rectangles and
        // omits the auto-derived intra-city road lines (see RoadPolyline.EndsInsideCity).
        DrawCityAreas(canvas, s);
        DrawRoads(canvas, s);

        // Route polyline: dark underlay + gold line (straight segments; M3 approximation).
        for (int i = 0; i < _stopMarkers.Count - 1; i++) {
            canvas.DrawLine(_stopMarkers[i], _stopMarkers[i + 1], new Color(0f, 0f, 0f, 0.30f),
                Mathf.Max(2f, 7f * s), true);
        }
        for (int i = 0; i < _stopMarkers.Count - 1; i++) {
            canvas.DrawLine(_stopMarkers[i], _stopMarkers[i + 1], DarkGold,
                Mathf.Max(1.5f, 4f * s), true);
        }

        DrawStops(canvas, font, s);
        DrawVehicle(canvas, s);
        DrawLegend(canvas, font, s);
        DrawNorthIndicator(canvas, font, s);
    }

    void DrawStops(CanvasItem canvas, Font font, float s) {
        int numberSize = Mathf.Max(9, _metrics.SmallFontSize - 6);
        for (int i = 0; i < _stopMarkers.Count; i++) {
            Vector2 marker = _stopMarkers[i];
            bool isNext = i == _nextStopIndex;
            if (isNext) {
                canvas.DrawCircle(marker, 9f * s, new Color(DarkGold.R, DarkGold.G, DarkGold.B, 0.25f), true, -1f, true);
                canvas.DrawCircle(marker, 7f * s, DarkGold, true, -1f, true);
                canvas.DrawCircle(marker, 2.5f * s, DarkInset, true, -1f, true);
            } else {
                canvas.DrawCircle(marker, 5f * s, new Color("eef3f8"), true, -1f, true);
                canvas.DrawCircle(marker, 1.8f * s, DarkInset, true, -1f, true);
            }
            string number = (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
            Vector2 numberTopLeft = marker + new Vector2(8f * s, -12f * s);
            DrawText(canvas, font, numberTopLeft, number, numberSize,
                isNext ? DarkGold : DarkMuted);
        }
    }

    void DrawVehicle(CanvasItem canvas, float s) {
        if (_vehicleMarker is not Vector2 marker || _vehicleDirection is not Vector2 direction) {
            return;
        }
        Vector2 position = ClampToRect(marker, _mapRect.Grow(-12f * s));
        Vector2 tip = position + direction * 13f * s;
        Vector2 back = position - direction * 9f * s;
        Vector2 side = new Vector2(-direction.Y, direction.X) * 6.5f * s;
        Vector2[] arrow = [tip, back + side, back - side];
        canvas.DrawColoredPolygon(arrow, new Color("f0f4f8"));
        canvas.DrawPolyline([tip, back + side, back - side, tip], new Color("080a0d"),
            Mathf.Max(1f, 1.5f * s), true);
    }

    void DrawLegend(CanvasItem canvas, Font font, float s) {
        int textSize = Mathf.Max(9, _metrics.SmallFontSize - 2);
        float centerY = _legendRect.Position.Y + _legendRect.Size.Y * 0.5f;
        float x = _legendRect.Position.X + 14f * s;

        // Next stop sample.
        canvas.DrawCircle(new Vector2(x + 7f * s, centerY), 7f * s, DarkGold, true, -1f, true);
        x += 7f * s * 2f + 8f * s;
        x = DrawLegendEntry(canvas, font, x, centerY, LegendNextText, textSize);

        // Normal stop sample.
        canvas.DrawCircle(new Vector2(x + 5f * s, centerY), 5f * s, new Color("eef3f8"), true, -1f, true);
        canvas.DrawCircle(new Vector2(x + 5f * s, centerY), 1.8f * s, DarkInset, true, -1f, true);
        x += 5f * s * 2f + 8f * s;
        x = DrawLegendEntry(canvas, font, x, centerY, LegendStopText, textSize);

        // Bus sample (same arrow shape as the live marker).
        Vector2 busCenter = new(x + 8f * s, centerY);
        Vector2[] arrow = [
            busCenter + new Vector2(0f, -8f * s),
            busCenter + new Vector2(-6f * s, 5f * s),
            busCenter + new Vector2(6f * s, 5f * s),
        ];
        canvas.DrawColoredPolygon(arrow, new Color("f0f4f8"));
        x += 8f * s * 2f + 8f * s;
        DrawLegendEntry(canvas, font, x, centerY, LegendBusText, textSize);
    }

    float DrawLegendEntry(CanvasItem canvas, Font font, float x, float centerY, string text, int size) {
        Vector2 measured = Measure(font, text, size);
        Vector2 topLeft = new(x, centerY - measured.Y * 0.5f);
        DrawText(canvas, font, topLeft, text, size, DarkText);
        return x + measured.X + 20f * _metrics.Scale;
    }

    void DrawNorthIndicator(CanvasItem canvas, Font font, float s) {
        float x = _mapRect.End.X - 18f * s;
        Vector2 top = new(x, _mapRect.Position.Y + 12f * s);
        Vector2 bottom = new(x, top.Y + 26f * s);
        canvas.DrawLine(bottom, top, DarkMuted, Mathf.Max(1f, 2f * s), true);
        canvas.DrawLine(top, top + new Vector2(-4f * s, 7f * s), DarkMuted, Mathf.Max(1f, 2f * s), true);
        canvas.DrawLine(top, top + new Vector2(4f * s, 7f * s), DarkMuted, Mathf.Max(1f, 2f * s), true);
        int size = Mathf.Max(9, _metrics.SmallFontSize - 8);
        Vector2 label = Measure(font, "N", size);
        DrawText(canvas, font, new Vector2(x - label.X * 0.5f, bottom.Y + 2f * s), "N", size, DarkMuted);
    }

    void DrawCityAreas(CanvasItem canvas, float s) {
        RoadMapData? roads = _roads;
        if (roads == null || _projection == null || roads.CityCount == 0) {
            return;
        }
        Rect2 clip = _mapRect.Grow(-2f * s);
        foreach (RoadMapCity city in roads.Cities) {
            Vector2 a = _projection.Project(new Vector3(city.WorldBounds.Position.X, 0,
                city.WorldBounds.Position.Y));
            Vector2 b = _projection.Project(new Vector3(city.WorldBounds.End.X, 0,
                city.WorldBounds.End.Y));
            var screen = new Rect2(
                Mathf.Min(a.X, b.X),
                Mathf.Min(a.Y, b.Y),
                Mathf.Abs(b.X - a.X),
                Mathf.Abs(b.Y - a.Y));
            Rect2 visible = screen.Intersection(clip);
            if (visible.Size.X <= 0f || visible.Size.Y <= 0f) {
                continue;
            }
            canvas.DrawRect(visible, CityAreaFill);
            canvas.DrawRect(visible, CityAreaBorder, false, Mathf.Max(1f, 1.1f * s));
        }
    }

    void DrawRoads(CanvasItem canvas, float s) {
        RoadMapData? roads = _roads;
        if (roads == null || _projection == null) {
            return;
        }
        Rect2 clip = _mapRect.Grow(-2f * s);
        foreach (RoadPolyline road in roads.Roads) {
            if (road.Points.Length < 2 || road.EndsInsideCity) {
                continue;
            }
            Vector2? previous = null;
            for (int i = 0; i < road.Points.Length; i++) {
                Vector2 point = _projection.Project(new Vector3(road.Points[i].X, 0, road.Points[i].Y));
                if (!clip.HasPoint(point)) {
                    previous = null;
                    continue;
                }
                if (previous is Vector2 from) {
                    float width = Mathf.Max(1.2f, road.WidthMeters * _projection.Scale * 0.55f);
                    canvas.DrawLine(from, point, new Color("111519"), width + 2f * s, true);
                    canvas.DrawLine(from, point, new Color("414b56"), width, true);
                }
                previous = point;
            }
        }
    }

    // ---------------------------------------------------------------- draw helpers

    static Vector2 ClampToRect(Vector2 point, Rect2 rect) => new(
        Mathf.Clamp(point.X, rect.Position.X, rect.End.X),
        Mathf.Clamp(point.Y, rect.Position.Y, rect.End.Y));

    static Vector2 Measure(Font font, string text, int fontSize) =>
        font.GetStringSize(text, HorizontalAlignment.Left, -1f, fontSize);

    static void DrawText(CanvasItem canvas, Font font, Vector2 topLeft, string text, int fontSize, Color color) {
        float baseline = topLeft.Y + font.GetAscent(fontSize);
        canvas.DrawString(font, new Vector2(topLeft.X, baseline), text, HorizontalAlignment.Left, -1f, fontSize, color);
    }

    static void DrawCenteredText(CanvasItem canvas, Font font, Rect2 rect, string text, int fontSize, Color color) {
        Vector2 measured = Measure(font, text, fontSize);
        Vector2 topLeft = new(
            rect.Position.X + (rect.Size.X - measured.X) * 0.5f,
            rect.Position.Y + (rect.Size.Y - measured.Y) * 0.5f);
        DrawText(canvas, font, topLeft, text, fontSize, color);
    }

    /// <summary>Drawing surface of the overlay; a single <see cref="Control"/> keeps antialiased 2D drawing cheap.</summary>
    sealed partial class MapCanvas : Control {
        internal RouteMapOverlay OwnerOverlay = null!;

        public override void _Draw() {
            if (OwnerOverlay == null || !IsInstanceValid(OwnerOverlay)) {
                return;
            }
            OwnerOverlay.DrawOverlay(this);
        }
    }
}
