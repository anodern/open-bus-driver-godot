using System;
using BusDriver.ConsoleHosts;
using BusDriver.Core.Terminal;
using BusDriver.Core.Vehicle.Input;
using BusDriver.Core.Vehicle.Powertrain;
using BusDriver.Game;
using BusDriver.UI.Hud;
using BusDriver.UI.Map;
using BusDriver.UI.Pause;
using BusDriver.UI.Vehicle;
using BusDriver.Vehicle;
using Godot;

namespace BusDriver.UI.Touch;

/// <summary>
/// Mobile driving overlay (docs/mobile-input-design.md §3.2, Layer 15).
///
/// <para>Three-zone layout inside the display safe area: top toolbar (pause / camera / mirrors /
/// map / vehicle functions), bottom-left steering (buttons or wheel, or a tilt calibration button)
/// and bottom-right pedals + gear strip + parking / doors / indicators. The centre stays free so
/// unclaimed fingers can still drag the look camera. Every widget is a <see cref="TouchWidgetBase"/>
/// with its own finger capture, so steering, throttle and a function button can be held at once.</para>
///
/// <para>The overlay writes raw state into <see cref="TouchVehicleInputSource"/> and reads the
/// dashboard snapshot for highlights only; it never drives the vehicle directly except for the
/// documented automatic <c>DriveSelector</c> gear cells.</para>
/// </summary>
public partial class TouchControlsOverlay : CanvasLayer {
    /// <summary>Canvas layer of the driving controls (HUD is 10, map 20, pause 130).</summary>
    public const int OverlayLayer = 15;

    /// <summary>Live overlay instance (null until a gameplay scene creates it).</summary>
    public static TouchControlsOverlay? Instance { get; private set; }

    readonly UiMetrics _metrics = new();

    Control _root = null!;
    TouchButtonWidget _pauseButton = null!;
    TouchButtonWidget _cameraButton = null!;
    TouchButtonWidget _mirrorButton = null!;
    TouchButtonWidget _mapButton = null!;
    TouchButtonWidget _drawerButton = null!;
    TouchButtonWidget _parkingButton = null!;
    TouchButtonWidget _doorButton = null!;
    TouchButtonWidget _indicatorLeftButton = null!;
    TouchButtonWidget _indicatorRightButton = null!;
    TouchButtonWidget _calibrateTiltButton = null!;
    TouchSteerButtonsWidget _steerButtons = null!;
    TouchSteeringWheelWidget _steeringWheel = null!;
    TouchPedalWidget _brakePedal = null!;
    TouchPedalWidget _throttlePedal = null!;
    TouchGearStripWidget _gearStrip = null!;
    TouchActionDrawerWidget _actionDrawer = null!;

    TouchInputConfig _config = new TouchInputConfig().Clamped();
    float _configPollTimer;

    VehicleController? _vehicle;
    CompositeVehicleInputSource? _input;
    RouteDriveController? _controller;
    RouteMapOverlay? _map;
    VehicleMultiViewCamera? _camera;
    VehicleInfoCard? _infoCard;
    GameHudView? _hud;
    RouteAdvisorView? _advisor;

    Vector2 _lastViewport;
    bool _lastActive;
    bool _compactApplied;

    /// <summary>True when the overlay is visible and feeding the touch input source.</summary>
    public bool IsActive => _lastActive;

    /// <summary>Input source bound to this overlay (null before <see cref="BindVehicle"/>).</summary>
    public CompositeVehicleInputSource? InputSource => _input;

    /// <summary>Current parsed touch configuration.</summary>
    public TouchInputConfig Config => _config;

    /// <summary>Gear strip widget (exposed for tests).</summary>
    public TouchGearStripWidget GearStrip => _gearStrip;

    /// <summary>Action drawer widget (exposed for tests).</summary>
    public TouchActionDrawerWidget ActionDrawer => _actionDrawer;

    /// <summary>Steering buttons (exposed for tests).</summary>
    public TouchSteerButtonsWidget SteerButtons => _steerButtons;

    /// <summary>Throttle pedal widget (exposed for tests).</summary>
    public TouchPedalWidget ThrottlePedal => _throttlePedal;

    /// <summary>Brake pedal widget (exposed for tests).</summary>
    public TouchPedalWidget BrakePedal => _brakePedal;

    /// <summary>Virtual steering wheel widget (exposed for tests).</summary>
    public TouchSteeringWheelWidget SteeringWheel => _steeringWheel;

    /// <summary>True when the virtual wheel is the active steering control (tests).</summary>
    public bool SteeringWheelVisibleForTest => _steeringWheel.Visible;

    public override void _Ready() {
        Layer = OverlayLayer;
        Name = "TouchControlsOverlay";
        ProcessMode = ProcessModeEnum.Always;
        Instance = this;

        BuildUi();
        TouchControlsState.Changed += OnStateChanged;
        TouchControlsState.Refresh();
        _config = TouchControlsState.LoadConfig();
        ApplyConfigToWidgets();
        RefreshActive();
    }

    public override void _ExitTree() {
        TouchControlsState.Changed -= OnStateChanged;
        SetKeepScreenOn(false);
        if (_advisor != null && GodotObject.IsInstanceValid(_advisor)) {
            _advisor.MapRequested -= ToggleMap;
        }
        _input?.Reset();
        if (_infoCard != null && GodotObject.IsInstanceValid(_infoCard)) {
            _infoCard.MobileCompact = false;
        }
        if (_advisor != null && GodotObject.IsInstanceValid(_advisor)) {
            _advisor.MobileCompact = false;
        }
        if (Instance == this) {
            Instance = null;
        }
    }

    // ------------------------------------------------------------------ binding

    /// <summary>Binds the driven vehicle and the composite input source (called on spawn and on vehicle swap).</summary>
    public void BindVehicle(VehicleController? vehicle, CompositeVehicleInputSource? input) {
        if (ReferenceEquals(_vehicle, vehicle) && ReferenceEquals(_input, input)) {
            return;
        }
        _input?.Reset();
        _vehicle = vehicle;
        _input = input;
        if (_input != null) {
            _input.Touch.ApplyConfig(_config);
            _input.Touch.IsActive = _lastActive;
        }
        UpdateGearMode();
        UpdateWidgetStates();
    }

    /// <summary>Binds the mission controller (docking hints / route state).</summary>
    public void BindController(RouteDriveController? controller) => _controller = controller;

    /// <summary>Binds the map overlay so the toolbar map button toggles it.</summary>
    public void BindMap(RouteMapOverlay? map) => _map = map;

    /// <summary>Binds the camera for the view-cycle toolbar button.</summary>
    public void BindCamera(VehicleMultiViewCamera? camera) {
        _camera = camera;
        if (_camera != null) {
            _camera.TouchSensitivity = _config.Sensitivity;
        }
    }

    /// <summary>Binds the corner gauge so it can switch to its top compact layout.</summary>
    public void BindInfoCard(VehicleInfoCard? infoCard) {
        _infoCard = infoCard;
        _compactApplied = false;
        ApplyHudMode();
    }

    /// <summary>Binds the game HUD (route advisor compact layout + docking snapshot).</summary>
    public void BindHud(GameHudView? hud) {
        if (_advisor != null && GodotObject.IsInstanceValid(_advisor)) {
            _advisor.MapRequested -= ToggleMap;
        }
        _hud = hud;
        _advisor = hud?.Advisor;
        if (_advisor != null) {
            _advisor.MapRequested += ToggleMap;
        }
        _compactApplied = false;
        ApplyHudMode();
    }

    // ------------------------------------------------------------------ build

    void BuildUi() {
        _root = new Control {
            Name = "TouchRoot",
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _root.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);        AddChild(_root);

        _pauseButton = MakeButton("PauseButton", "||", "ui_touch_pause", "PAUSE", () => PauseMenuOverlay.Toggle());
        _cameraButton = MakeButton("CameraButton", "CAM", "ui_touch_camera", "CAM", CycleCamera);
        _mirrorButton = MakeButton("MirrorButton", "MIR", "ui_touch_mirrors", "MIR", ToggleMirrors);
        _mapButton = MakeButton("MapButton", "MAP", "ui_touch_map", "MAP", ToggleMap);
        _drawerButton = MakeButton("DrawerButton", "FUNC", "ui_touch_functions", "FUNC", ToggleDrawer);

        _parkingButton = MakeButton("ParkingButton", "P", "ui_touch_parking", "PARK", () => Press(TouchCommand.ParkingBrakeToggle));
        _doorButton = MakeButton("DoorButton", "门", "ui_touch_doors", "DOORS", () => Press(TouchCommand.DoorToggle));
        _indicatorLeftButton = MakeButton("IndicatorLeft", "<", "ui_touch_indicator_left", "L", () => Press(TouchCommand.IndicatorLeft));
        _indicatorRightButton = MakeButton("IndicatorRight", ">", "ui_touch_indicator_right", "R", () => Press(TouchCommand.IndicatorRight));
        _calibrateTiltButton = MakeButton("CalibrateTilt", "0°", "ui_touch_calibrate", "CALIBRATE", CalibrateTilt);

        _steerButtons = new TouchSteerButtonsWidget { Name = "SteerButtons" };
        _steerButtons.SteerChanged += (left, right) => _input?.Touch.SetSteerButtons(left, right);
        _root.AddChild(_steerButtons);

        _steeringWheel = new TouchSteeringWheelWidget { Name = "SteeringWheel" };
        _steeringWheel.WheelDragged += delta => _input?.Touch.AddWheelDrag(delta);
        _steeringWheel.SteeringTouched += touched => {
            if (touched) {
                _input?.Touch.AddWheelDrag(0f);
            } else {
                _input?.Touch.ReleaseWheel();
            }
        };
        _root.AddChild(_steeringWheel);

        _brakePedal = new TouchPedalWidget(TouchPedalAxis.Brake) { Name = "BrakePedal" };
        _throttlePedal = new TouchPedalWidget(TouchPedalAxis.Throttle) { Name = "ThrottlePedal" };
        _brakePedal.PedalChanged += OnPedalChanged;
        _throttlePedal.PedalChanged += OnPedalChanged;
        _root.AddChild(_brakePedal);
        _root.AddChild(_throttlePedal);

        _gearStrip = new TouchGearStripWidget { Name = "GearStrip" };
        _gearStrip.GearPressed += OnGearPressed;
        _root.AddChild(_gearStrip);

        _actionDrawer = new TouchActionDrawerWidget { Name = "ActionDrawer" };
        _actionDrawer.ActionTriggered += OnDrawerAction;
        _actionDrawer.Closed += () => _drawerButton.Highlighted = false;
        _root.AddChild(_actionDrawer);

        _brakePedal.Label = UiL10n.Tr("ui_touch_brake", "BRAKE");
        _throttlePedal.Label = UiL10n.Tr("ui_touch_throttle", "GAS");
        _pauseButton.Text = UiL10n.Tr("ui_touch_pause_short", "II");
        _drawerButton.Text = UiL10n.Tr("ui_touch_functions_short", "FUNC");
    }

    TouchButtonWidget MakeButton(string name, string text, string key, string fallback, Action pressed) {
        var button = new TouchButtonWidget {
            Name = name,
            Text = UiL10n.Tr(key, fallback),
            WidgetOpacity = _config.Opacity,
        };
        button.Pressed += () => {
            TouchFeedback.Pulse();
            pressed();
        };
        _root?.AddChild(button);
        return button;
    }

    // ------------------------------------------------------------------ process

    public override void _Process(double delta) {
        TouchControlsState.Refresh();
        RefreshActive();
        if (!_lastActive) {
            return;
        }

        Vector2 viewport = GetViewport().GetVisibleRect().Size;
        _metrics.Update(viewport);
        _configPollTimer += (float)delta;
        if (_configPollTimer >= 0.5f) {
            _configPollTimer = 0f;
            TouchInputConfig latest = TouchControlsState.LoadConfig();
            if (!ConfigEquals(latest, _config)) {
                _config = latest;
                ApplyConfigToWidgets();
                _lastViewport = Vector2.Zero;
            }
        }

        if (!viewport.IsEqualApprox(_lastViewport)) {
            Relayout(viewport);
        }

        if (_input != null) {
            _input.Touch.SetVehicleSteerFeedback(_vehicle?.Steering?.CurrentSteer ?? 0f);
            _input.Touch.IsActive = ShouldOwnDrivingInput();
        }
        UpdateWidgetStates();
    }

    bool ShouldOwnDrivingInput() {
        if (!_lastActive) {
            return false;
        }
        if (ConsoleInputLock.Active || ConsoleModalLock.Held) {
            return false;
        }
        try {
            if (GetTree().Paused) {
                return false;
            }
        } catch (ObjectDisposedException) {
            return false;
        }
        if (_actionDrawer?.Open == true) {
            return true;
        }
        return !(PauseMenuOverlay.Instance?.IsOpen ?? false);
    }

    void RefreshActive() {
        bool active = TouchControlsState.Active && IsInsideTree();
        if (active == _lastActive && _root.Visible == active) {
            return;
        }
        _lastActive = active;
        _root.Visible = active;
        SetKeepScreenOn(active);
        if (_input != null) {
            _input.Touch.IsActive = active && ShouldOwnDrivingInput();
        }
        if (!active) {
            _input?.Reset();
            CancelWidgetTouches();
            _actionDrawer.SetOpen(false);
        } else {
            _lastViewport = Vector2.Zero;
        }
        ApplyHudMode();
    }

    void OnStateChanged() {
        RefreshActive();
        _lastViewport = Vector2.Zero;
    }

    void ApplyConfigToWidgets() {
        TouchFeedback.Enabled = _config.Haptics;
        _steerButtons.WidgetOpacity = _config.Opacity;
        _steeringWheel.WidgetOpacity = _config.Opacity;
        _brakePedal.WidgetOpacity = _config.Opacity;
        _throttlePedal.WidgetOpacity = _config.Opacity;
        _gearStrip.WidgetOpacity = _config.Opacity;
        _actionDrawer.SetOpacity(_config.Opacity);
        foreach (TouchButtonWidget button in ToolbarButtons()) {
            button.WidgetOpacity = _config.Opacity;
        }
        _steerButtons.Visible = _config.SteerMode == TouchSteerMode.Buttons;
        _steeringWheel.Visible = _config.SteerMode == TouchSteerMode.Wheel;
        _calibrateTiltButton.Visible = _config.SteerMode == TouchSteerMode.Tilt;
        _brakePedal.SliderMode = _config.PedalMode == TouchPedalMode.Slider;
        _throttlePedal.SliderMode = _config.PedalMode == TouchPedalMode.Slider;
        _input?.Touch.ApplyConfig(_config);
        if (_camera != null && GodotObject.IsInstanceValid(_camera)) {
            _camera.TouchSensitivity = _config.Sensitivity;
        }
        _lastViewport = Vector2.Zero;
    }

    System.Collections.Generic.IEnumerable<TouchButtonWidget> ToolbarButtons() {
        yield return _pauseButton;
        yield return _cameraButton;
        yield return _mirrorButton;
        yield return _mapButton;
        yield return _drawerButton;
        yield return _parkingButton;
        yield return _doorButton;
        yield return _indicatorLeftButton;
        yield return _indicatorRightButton;
        yield return _calibrateTiltButton;
    }

    // ------------------------------------------------------------------ layout

    void Relayout(Vector2 viewport) {
        _lastViewport = viewport;
        _root.Size = viewport;
        float ui = _metrics.Scale;
        float scale = ui * _config.Scale;
        Rect2 safe = _metrics.SafeRect;
        float pad = _metrics.Px(10f) + Mathf.Min(_metrics.SafeMarginLeft, _metrics.SafeMarginRight) * 0.1f;
        float top = safe.Position.Y + pad;
        float left = safe.Position.X + pad;
        float right = safe.Position.X + safe.Size.X - pad;
        float bottom = safe.Position.Y + safe.Size.Y - pad;

        float barH = TouchSize(48f);
        float barW = TouchSize(64f);
        Place(_pauseButton, new Rect2(left, top, barW, barH));
        Place(_cameraButton, new Rect2(left + barW + pad * 0.5f, top, barW, barH));

        Place(_drawerButton, new Rect2(right - barW, top, barW, barH));
        Place(_mapButton, new Rect2(right - barW * 2f - pad * 0.5f, top, barW, barH));
        Place(_mirrorButton, new Rect2(right - barW * 3f - pad, top, barW, barH));

        // Bottom-left steering zone.
        float steerW = TouchSize(300f);
        float steerH = TouchSize(120f);
        Place(_steerButtons, new Rect2(left, bottom - steerH, steerW, steerH));
        Place(_steeringWheel, new Rect2(left, bottom - steerW * 0.72f, steerW * 0.72f, steerW * 0.72f));
        Place(_calibrateTiltButton, new Rect2(left, bottom - TouchSize(48f), TouchSize(150f), TouchSize(48f)));

        // Bottom-right pedals: gear | brake | throttle.
        float pedalW = TouchSize(88f);
        float pedalH = TouchSize(190f);
        float gearW = TouchSize(58f);
        float gap = pad * 0.6f;
        float pedalTop = bottom - pedalH;
        float throttleX = right - pedalW;
        float brakeX = throttleX - pedalW - gap;
        float gearX = brakeX - gearW - gap;
        Place(_throttlePedal, new Rect2(throttleX, pedalTop, pedalW, pedalH));
        Place(_brakePedal, new Rect2(brakeX, pedalTop, pedalW, pedalH));
        Place(_gearStrip, new Rect2(gearX, pedalTop, gearW, pedalH));

        float actionH = TouchSize(44f);
        float actionW = TouchSize(64f);
        float actionY = pedalTop - actionH - gap;
        Place(_parkingButton, new Rect2(right - actionW, actionY, actionW, actionH));
        Place(_doorButton, new Rect2(right - actionW * 2f - gap, actionY, actionW, actionH));
        Place(_indicatorLeftButton, new Rect2(left + steerW + pad, actionY, actionW, actionH));
        Place(_indicatorRightButton, new Rect2(left + steerW + pad + actionW + gap, actionY, actionW, actionH));

        _actionDrawer.Position = Vector2.Zero;
        _actionDrawer.Size = viewport;
        float drawerW = Mathf.Min(viewport.X * 0.46f, TouchSize(360f));
        float drawerH = Mathf.Min(viewport.Y * 0.44f, TouchSize(250f));
        _actionDrawer.Layout(new Rect2(right - drawerW, top + barH + pad, drawerW, drawerH));

        if (_infoCard != null && GodotObject.IsInstanceValid(_infoCard)) {
            _infoCard.MobileTopInset = top + barH + pad;
            _infoCard.MobileLeftInset = left;
        }
        if (_advisor != null && GodotObject.IsInstanceValid(_advisor)) {
            _advisor.MobileTopInset = top + barH + pad;
        }
        _compactApplied = false;
        ApplyHudMode();
    }

    void Place(Control control, Rect2 rect) {
        if (control == null) {
            return;
        }
        control.Position = rect.Position;
        control.Size = rect.Size;
    }

    float TouchSize(float designPx) => _metrics.TouchPx(designPx * _config.Scale);

    // ------------------------------------------------------------------ state / visual feedback

    void ApplyHudMode() {
        bool compact = _lastActive;
        if (_compactApplied && compact) {
            return;
        }
        _compactApplied = compact;
        if (_infoCard != null && GodotObject.IsInstanceValid(_infoCard)) {
            _infoCard.MobileCompact = compact;
        }
        if (_advisor != null && GodotObject.IsInstanceValid(_advisor)) {
            _advisor.MobileCompact = compact;
            _advisor.Layout(_metrics.ViewportSize);
        }
    }

    void UpdateGearMode() {
        bool manual = _vehicle?.Preset?.Transmission != null && !_vehicle.Preset.Transmission.Automatic;
        _gearStrip.ManualMode = manual;
        _gearStrip.CenterLabel = manual
            ? (_infoCard?.Data.GearLabel ?? "N")
            : "N";
    }

    void UpdateWidgetStates() {
        VehicleDashboardData data = _infoCard?.Data ?? new VehicleDashboardData();
        _input?.Touch.SetVehicleSteerFeedback(_vehicle?.Steering?.CurrentSteer ?? 0f);

        _steeringWheel.VisualAngleDegrees = _input?.Touch.WheelAngleDegrees ?? 0f;
        _brakePedal.Value = _input?.Touch.BrakeValue ?? 0f;
        _throttlePedal.Value = _input?.Touch.ThrottleValue ?? 0f;

        if (_vehicle != null) {
            DriveSelector selector = _vehicle.Selector;
            _gearStrip.Highlighted = selector switch {
                DriveSelector.Drive => TouchGearButton.Drive,
                DriveSelector.Reverse => TouchGearButton.Reverse,
                _ => TouchGearButton.Neutral,
            };
            if (_gearStrip.ManualMode) {
                _gearStrip.CenterLabel = data.GearLabel;
                _gearStrip.Highlighted = null;
            } else {
                _gearStrip.CenterLabel = "N";
            }
        }

        _parkingButton.Highlighted = data.ParkingBrake;
        bool dockingReady = _controller?.Session != null && _hud?.LastSnapshot.DockingReady == true;
        _parkingButton.Danger = dockingReady && !data.ParkingBrake;

        bool doorsOpen = data.Doors != DoorState.Closed;
        _doorButton.Highlighted = doorsOpen;
        _doorButton.Danger = data.DoorCanOpen && !data.ParkingBrake && dockingReady;
        _doorButton.StateText = doorsOpen ? "OPEN" : string.Empty;

        _indicatorLeftButton.Highlighted = data.IndicatorLeft;
        _indicatorRightButton.Highlighted = data.IndicatorRight;
        _mapButton.Highlighted = _map?.WantsVisible ?? false;
        _mirrorButton.Highlighted = UiSettings.GetBool("g_show_mirrors", false);
        _drawerButton.Highlighted = _actionDrawer.Open;
        _cameraButton.StateText = _camera?.ModeLabelText ?? string.Empty;

        _actionDrawer.SetState(TouchAction.Lights, data.HeadlightStatus, data.Headlights != HeadlightMode.Off);
        _actionDrawer.SetState(TouchAction.Hazard, data.Hazard ? "ON" : "OFF", data.Hazard);
        _actionDrawer.SetState(TouchAction.Wipers, data.WiperStatus, data.Wipers != WiperMode.Off);
        _actionDrawer.SetState(TouchAction.RetarderDown, $"L{data.RetarderLevel}", data.RetarderActive);
        _actionDrawer.SetState(TouchAction.RetarderUp, $"L{data.RetarderLevel}", data.RetarderActive);
        _actionDrawer.SetState(TouchAction.EngineBrake, data.EngineBrakeActive ? "ON" : "OFF", data.EngineBrakeActive);
        _actionDrawer.SetState(TouchAction.Horn, string.Empty, false);
        _actionDrawer.SetState(TouchAction.EngineStart, data.Ready ? "READY" : "START", !data.Ready);
    }

    // ------------------------------------------------------------------ widget callbacks

    void OnPedalChanged(TouchPedalAxis axis, float raw, bool held) {
        if (_config.PedalMode == TouchPedalMode.Buttons) {
            _input?.Touch.SetPedalButton(axis, held);
        } else {
            _input?.Touch.SetPedal(axis, raw, held);
        }
    }

    void OnGearPressed(TouchGearButton button) {
        TouchFeedback.Pulse();
        if (_gearStrip.ManualMode) {
            switch (button) {
                case TouchGearButton.ShiftUp:
                    _input?.Touch.Press(TouchCommand.ShiftUp);
                    break;
                case TouchGearButton.ShiftDown:
                    _input?.Touch.Press(TouchCommand.ShiftDown);
                    break;
            }
            return;
        }
        if (_vehicle == null) {
            return;
        }
        switch (button) {
            case TouchGearButton.Drive:
                _vehicle.Selector = DriveSelector.Drive;
                break;
            case TouchGearButton.Neutral:
                _vehicle.Selector = DriveSelector.Neutral;
                break;
            case TouchGearButton.Reverse:
                _vehicle.Selector = DriveSelector.Reverse;
                break;
        }
    }

    void OnDrawerAction(TouchAction action, bool held) {
        if (action == TouchAction.Horn) {
            _input?.Touch.SetHornHeld(held);
            return;
        }
        TouchCommand command = action switch {
            TouchAction.Lights => TouchCommand.LightsCycle,
            TouchAction.Hazard => TouchCommand.HazardToggle,
            TouchAction.Wipers => TouchCommand.WiperCycle,
            TouchAction.RetarderDown => TouchCommand.RetarderDown,
            TouchAction.RetarderUp => TouchCommand.RetarderUp,
            TouchAction.EngineBrake => TouchCommand.EngineBrakeToggle,
            TouchAction.EngineStart => TouchCommand.EngineStart,
            _ => TouchCommand.None,
        };
        if (command != TouchCommand.None) {
            _input?.Touch.Press(command);
        }
    }

    void Press(TouchCommand command) {
        TouchFeedback.Pulse();
        _input?.Touch.Press(command);
    }

    void CalibrateTilt() {
        if (_input?.Touch.CalibrateTilt() == true) {
            TouchFeedback.Pulse(20, 0.5f);
        }
    }

    void CycleCamera() {
        if (_camera == null) {
            return;
        }
        _camera.CycleDrivingMode();
        _cameraButton.StateText = _camera.ModeLabelText;
    }

    void ToggleMap() {
        _map?.ToggleVisible();
        _mapButton.Highlighted = _map?.WantsVisible ?? false;
    }

    void ToggleMirrors() {
        bool next = !UiSettings.GetBool("g_show_mirrors", false);
        UiSettings.SetBool("g_show_mirrors", next);
        _mirrorButton.Highlighted = next;
    }

    void ToggleDrawer() {
        _actionDrawer.SetOpen(!_actionDrawer.Open);
        _drawerButton.Highlighted = _actionDrawer.Open;
    }

    void CancelWidgetTouches() {
        _steerButtons.CancelTouch();
        _steeringWheel.CancelTouch();
        _brakePedal.CancelTouch();
        _throttlePedal.CancelTouch();
        _gearStrip.CancelTouch();
        _actionDrawer.CancelTouch();
        foreach (TouchButtonWidget button in ToolbarButtons()) {
            button.CancelTouch();
        }
        _input?.Touch.SetSteerButtons(false, false);
        _input?.Touch.SetPedal(TouchPedalAxis.Brake, 0f, false);
        _input?.Touch.SetPedal(TouchPedalAxis.Throttle, 0f, false);
        _input?.Touch.SetPedalButton(TouchPedalAxis.Brake, false);
        _input?.Touch.SetPedalButton(TouchPedalAxis.Throttle, false);
        _input?.Touch.SetHornHeld(false);
        _input?.Touch.ReleaseWheel();
    }

    static bool ConfigEquals(TouchInputConfig a, TouchInputConfig b) {
        return a.SteerMode == b.SteerMode && a.PedalMode == b.PedalMode &&
               Math.Abs(a.Sensitivity - b.Sensitivity) < 0.001f &&
               Math.Abs(a.Opacity - b.Opacity) < 0.001f &&
               Math.Abs(a.Scale - b.Scale) < 0.001f &&
               a.Haptics == b.Haptics;
    }

    /// <summary>
    /// Keeps the screen awake while the touch driving layout is visible (tilt steering never touches
    /// the screen, so the normal input-based sleep timer would black the game mid-route).
    /// </summary>
    static void SetKeepScreenOn(bool enabled) {
        try {
            DisplayServer.ScreenSetKeepOn(enabled);
        } catch (Exception) {
            // Platform without the API (desktop/headless).
        }
    }
}
