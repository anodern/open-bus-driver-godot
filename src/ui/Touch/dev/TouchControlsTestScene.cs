using System;
using System.Threading.Tasks;
using BusDriver.Core.Vehicle.Input;
using BusDriver.UI.Hud;
using BusDriver.Vehicle;
using Godot;

namespace BusDriver.UI.Touch.dev;

/// <summary>
/// Headless self-test / screenshot host for the mobile touch layout
/// (docs/mobile-input-design.md §10 "桌面编辑器模拟验证").
///
/// <para><c>BUSDRIVER_TOUCH_SELFTEST=1</c> forces <c>g_touch_mode=on</c>, mounts a
/// <see cref="TouchControlsOverlay"/> with a <see cref="CompositeVehicleInputSource"/> (no vehicle
/// needed: gear/state feedback simply stays neutral), simulates multi-finger touches through the
/// widgets and polls the source into a scratch <see cref="VehicleInputState"/>. Checks: active state,
/// safe-area layout bounds, steering pass-by, slider throttle/brake, drawer edge commands, cvar
/// switching to the virtual wheel, camera cycle, and the Android back router. Prints
/// <c>TouchControlsTest PASS/FAIL</c> and exits 0/1.</para>
///
/// <para><c>BUSDRIVER_TOUCH_CAPTURE=&lt;png&gt;</c> (without <c>--headless</c>) saves a screenshot of
/// the overlay over a flat gameplay backdrop.</para>
/// </summary>
public partial class TouchControlsTestScene : Control {
    const string SelftestEnv = "BUSDRIVER_TOUCH_SELFTEST";
    const string CaptureEnv = "BUSDRIVER_TOUCH_CAPTURE";
    const string CaptureFramesEnv = "BUSDRIVER_TOUCH_CAPTURE_FRAMES";

    readonly VehicleInputState _input = new();
    readonly VehicleCommandState _commands = new();
    readonly VehicleInputState _touchOnly = new();
    readonly VehicleCommandState _touchCommands = new();

    TouchControlsOverlay _overlay = null!;
    CompositeVehicleInputSource _composite = null!;
    VehicleMultiViewCamera _camera = null!;
    int _checks;
    int _failures;

    public override void _Ready() {
        ProcessMode = ProcessModeEnum.Always;
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Ignore;
        // Headless runs default to a 64×64 window; the touch layout is designed for a 1920×1080
        // landscape phone, so the preview pins the window size explicitly.
        try {
            GetWindow().Size = new Vector2I(1920, 1080);
        } catch (Exception) {
            // No window (some headless servers); the checks fall back to the reported viewport.
        }

        var backdrop = new ColorRect {
            Name = "Backdrop",
            Color = new Color(0.12f, 0.16f, 0.20f),
            MouseFilter = MouseFilterEnum.Ignore,
        };
        backdrop.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(backdrop);

        bool selftest = System.Environment.GetEnvironmentVariable(SelftestEnv) == "1";
        string capture = System.Environment.GetEnvironmentVariable(CaptureEnv) ?? string.Empty;
        if (!selftest && string.IsNullOrEmpty(capture)) {
            return;
        }

        // Force the touch layout (desktop editors have no touchscreen) and remember the old cvar.
        TouchControlsState.ModeOverride = "on";
        TouchControlsState.Refresh();
        _composite = new CompositeVehicleInputSource();
        _overlay = new TouchControlsOverlay { Name = "TouchControlsTest" };
        AddChild(_overlay);
        _overlay.BindVehicle(null, _composite);

        _camera = new VehicleMultiViewCamera { Name = "TestCamera" };
        AddChild(_camera);

        _ = RunAsync(selftest, capture);
    }

    async Task RunAsync(bool selftest, string capturePath) {
        for (int i = 0; i < 4; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }

        if (selftest) {
            await RunChecksAsync();
            TouchControlsState.ModeOverride = null;
            TouchControlsState.Refresh();
            Console.WriteLine($"TouchControlsTest: {_checks} checks, {_failures} failure(s)");
            Console.WriteLine(_failures == 0 ? "TouchControlsTest PASS" : "TouchControlsTest FAIL");
            GetTree().Quit(_failures == 0 ? 0 : 1);
            return;
        }

        int frames = 30;
        if (int.TryParse(System.Environment.GetEnvironmentVariable(CaptureFramesEnv), out int parsed)) {
            frames = Math.Max(parsed, 2);
        }
        for (int i = 0; i < frames; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }
        await ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
        Image image = GetViewport().GetTexture().GetImage();
        image.SavePng(capturePath);
        Console.WriteLine($"TouchControlsTest: captured {capturePath}");
        TouchControlsState.ModeOverride = null;
        TouchControlsState.Refresh();
        GetTree().Quit(0);
    }

    async Task RunChecksAsync() {
        Check("touch layout active", TouchControlsState.Active && _overlay.IsActive &&
            _overlay.GetChildCount() > 0);
        Check("steer buttons visible (default mode)", _overlay.SteerButtons.Visible);
        Check("gear strip + pedals built", _overlay.GearStrip != null && _overlay.BrakePedal != null &&
            _overlay.ThrottlePedal != null);

        Vector2 viewport = GetViewport().GetVisibleRect().Size;
        Console.WriteLine($"TouchControlsTest bounds: viewport={viewport} root={_overlay.GetChildCount()} " +
            $"throttle={_overlay.ThrottlePedal.Position}/{_overlay.ThrottlePedal.Size} " +
            $"steer={_overlay.SteerButtons.Position}/{_overlay.SteerButtons.Size}");
        Rect2 safe = new(Vector2.Zero, viewport);
        Check("pedals inside viewport", safe.Encloses(new Rect2(_overlay.ThrottlePedal.Position,
            _overlay.ThrottlePedal.Size)));
        Check("steer buttons inside viewport", safe.Encloses(new Rect2(_overlay.SteerButtons.Position,
            _overlay.SteerButtons.Size)));
        Check("pedals hug the bottom edge", _overlay.ThrottlePedal.Position.Y +
            _overlay.ThrottlePedal.Size.Y <= viewport.Y &&
            _overlay.ThrottlePedal.Position.Y + _overlay.ThrottlePedal.Size.Y > viewport.Y * 0.8f);
        Check("throttle right of brake", _overlay.ThrottlePedal.Position.X > _overlay.BrakePedal.Position.X);

        // --- multi-finger steering pass-by ------------------------------------------------
        Vector2 steerSize = _overlay.SteerButtons.Size;
        _overlay.SteerButtons.SimulateTouch(true, new Vector2(steerSize.X * 0.25f, steerSize.Y * 0.5f));
        Check("left steering held", _overlay.SteerButtons.LeftHeld && !_overlay.SteerButtons.RightHeld);
        PollTouch();
        Check("left steer reaches input", _touchOnly.SteerLeft && !_touchOnly.SteerRight);
        _overlay.SteerButtons.SimulateTouch(true, new Vector2(steerSize.X * 0.75f, steerSize.Y * 0.5f),
            new Vector2(steerSize.X * 0.5f, 0f));
        Check("pass-by switches to right", _overlay.SteerButtons.RightHeld && !_overlay.SteerButtons.LeftHeld);
        _overlay.SteerButtons.SimulateTouch(false, new Vector2(steerSize.X * 0.75f, steerSize.Y * 0.5f));
        Check("steer release clears both", !_overlay.SteerButtons.LeftHeld && !_overlay.SteerButtons.RightHeld);

        // --- pedals default to keyboard-like hold buttons (W/S feel) ----------------------
        Vector2 pedalSize = _overlay.ThrottlePedal.Size;
        Check("default pedals are hold buttons", !_overlay.ThrottlePedal.SliderMode &&
            _overlay.Config.PedalMode == TouchPedalMode.Buttons);
        _overlay.ThrottlePedal.SimulateTouch(true, new Vector2(pedalSize.X * 0.5f, 0f));
        Check("throttle button pressed", _overlay.ThrottlePedal.Held);
        PollTouch(0.5f);
        Check("throttle ramps like W", _touchOnly.Throttle > 0.3f && _touchOnly.Throttle <= 0.8f);
        Check("brake stays released", _touchOnly.Brake < 0.01f);
        _overlay.ThrottlePedal.SimulateTouch(false, new Vector2(pedalSize.X * 0.5f, 0f));
        Check("throttle release clears held", !_overlay.ThrottlePedal.Held);
        for (int i = 0; i < 20; i++) {
            PollTouch(0.1f);
        }
        Check("throttle returns to rest", _touchOnly.Throttle < 0.05f);

        // --- brake column is independent --------------------------------------------------
        _overlay.BrakePedal.SimulateTouch(true, new Vector2(pedalSize.X * 0.5f, pedalSize.Y * 0.1f));
        PollTouch(0.5f);
        Check("brake ramps like S", _touchOnly.Brake > 0.3f && _touchOnly.Brake <= 0.65f);
        _overlay.BrakePedal.SimulateTouch(false, Vector2.Zero);
        for (int i = 0; i < 20; i++) {
            PollTouch(0.1f);
        }

        // --- hardware / touch arbitration ------------------------------------------------
        _overlay.ThrottlePedal.SimulateTouch(true, new Vector2(pedalSize.X * 0.5f, 0f));
        PollTouch(1f);
        Input.ActionPress("throttle");
        var arbInput = new VehicleInputState();
        var arbCommands = new VehicleCommandState();
        _composite.Poll(arbInput, arbCommands, 0.2f);
        Check("keyboard wins while hardware is active", _composite.HardwareActive && arbInput.Throttle > 0.1f);
        Input.ActionRelease("throttle");
        for (int i = 0; i < 5; i++) {
            _composite.Poll(arbInput, arbCommands, 0.1f);
        }
        Check("touch takes over after the hold window", _composite.TouchActive && arbInput.Throttle > 0.5f);
        _overlay.ThrottlePedal.SimulateTouch(false, Vector2.Zero);

        // --- optional analog slider mode still available ---------------------------------
        UiSettings.SetString(TouchInputConfig.CvarPedalMode, "slider");
        TouchControlsState.Refresh();
        await WaitFrames(40);
        Check("slider mode applies live", _overlay.ThrottlePedal.SliderMode &&
            _overlay.Config.PedalMode == TouchPedalMode.Slider);
        _overlay.ThrottlePedal.SimulateTouch(true, new Vector2(pedalSize.X * 0.5f, 0f));
        PollTouch();
        Check("slider reaches full travel", _touchOnly.Throttle > 0.9f);
        _overlay.ThrottlePedal.SimulateTouch(false, Vector2.Zero);
        UiSettings.SetString(TouchInputConfig.CvarPedalMode, "buttons");
        TouchControlsState.Refresh();
        await WaitFrames(40);
        Check("hold buttons restored", !_overlay.ThrottlePedal.SliderMode);

        // --- function drawer edge command -------------------------------------------------
        _overlay.ActionDrawer.SetOpen(true);
        Check("drawer opens", _overlay.ActionDrawer.Open);
        var lights = _overlay.ActionDrawer.GetNodeOrNull<TouchButtonWidget>("TouchActionLights");
        Check("drawer has lights cell", lights != null);
        lights?.SimulateTouch(true, lights.Size * 0.5f);
        lights?.SimulateTouch(false, lights.Size * 0.5f);
        PollTouch();
        Check("lights edge reaches commands", _touchCommands.LightsCycle);
        _overlay.ActionDrawer.SetOpen(false);
        Check("drawer closes", !_overlay.ActionDrawer.Open);

        // --- cvar: switch to virtual wheel ------------------------------------------------
        UiSettings.SetString(TouchInputConfig.CvarSteerMode, "wheel");
        TouchControlsState.Refresh();
        Check("steer cvar parses to wheel",
            TouchControlsState.LoadConfig().SteerMode == TouchSteerMode.Wheel);
        await WaitFrames(40);
        Check("wheel widget shown", _overlay.SteeringWheelVisibleForTest && !_overlay.SteerButtons.Visible);
        UiSettings.SetString(TouchInputConfig.CvarSteerMode, "buttons");
        TouchControlsState.Refresh();
        await WaitFrames(40);
        Check("buttons restored", _overlay.SteerButtons.Visible);

        // --- project setting --------------------------------------------------------------
        Variant orientation = ProjectSettings.GetSetting("display/window/handheld/orientation");
        Check("landscape sensor orientation configured", orientation.VariantType == Variant.Type.Int &&
            orientation.AsInt64() == 4);
        Check("emulate mouse from touch", ProjectSettings.GetSetting(
            "input_devices/pointing/emulate_mouse_from_touch", true).AsBool());

        // --- camera cycle + touch mouse mode ----------------------------------------------
        var modes = new System.Collections.Generic.HashSet<VehicleCameraMode>();
        for (int i = 0; i < 5; i++) {
            modes.Add(_camera.CycleDrivingMode());
        }
        Check("camera cycles five driving modes", modes.Count == 5 && !modes.Contains(VehicleCameraMode.Free));
        Check("touch keeps the mouse visible", Input.MouseMode == Input.MouseModeEnum.Visible);
        _camera.ResetTouchLook();

        // --- Android back router ----------------------------------------------------------
        int calls = 0;
        IDisposable token = UiBackRouter.Register(this, 999, () => {
            calls++;
            return true;
        });
        UiBackRouter.Dispatch();
        token.Dispose();
        Check("back router dispatches once", calls == 1);

        // --- safe area / minimum touch target --------------------------------------------
        var metrics = new UiMetrics();
        metrics.Update(new Vector2(2400f, 1080f));
        Check("safe rect inside viewport", metrics.SafeRect.Size.X <= 2400f && metrics.SafeRect.Size.Y <= 1080f);
        Check("touch target has a physical floor", metrics.TouchPx(8f) >= 8f);
    }

    async Task WaitFrames(int count) {
        for (int i = 0; i < count; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }
    }

    void PollTouch(float delta = 1f / 60f) {
        _touchCommands.ClearEdges();
        _touchCommands.Horn = false;
        _composite.Touch.Poll(_touchOnly, _touchCommands, delta);
    }

    void Check(string name, bool condition) {
        _checks++;
        if (condition) {
            return;
        }
        _failures++;
        Console.WriteLine($"  FAIL: {name}");
    }
}
