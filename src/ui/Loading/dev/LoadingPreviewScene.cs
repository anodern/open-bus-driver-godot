using System;
using System.Threading.Tasks;
using BusDriver.Game;
using Godot;

namespace BusDriver.UI.Loading;

/// <summary>
/// Dev preview host for the M2 loading screen (<c>scenes/dev/UiLoadingPreview.tscn</c>). Boots a
/// <see cref="UiRoot"/> whose initial page is <see cref="LoadingScreen"/> and drives
/// <see cref="LoadingProgressHub"/> so the loading/failed states can be inspected without the route
/// scene.
///
/// <para>Environment flags:</para>
/// <list type="bullet">
///   <item><c>BUSDRIVER_UI_LOADING_SELFTEST=1</c> — asserts the three states, progress monotonicity and the
///   overlay lifecycle, prints <c>LoadingPreview PASS (N checks)</c> and exits 0/1.</item>
///   <item><c>BUSDRIVER_UI_CAPTURE=&lt;png&gt;</c> — windowed runs only; saves a 1920×1080 screenshot.</item>
///   <item><c>BUSDRIVER_UI_LOADING_STAGE=chunks|ready|failed</c> — state to present for the screenshot.</item>
///   <item><c>BUSDRIVER_UI_CAPTURE_LOCALE=&lt;code&gt;</c> — locale for the screenshot (restored before exit).</item>
///   <item><c>BUSDRIVER_UI_CAPTURE_FRAMES=&lt;n&gt;</c> — capture frame (default 60).</item>
/// </list>
/// </summary>
public partial class LoadingPreviewScene : Control {
    const string EnvSelftest = "BUSDRIVER_UI_LOADING_SELFTEST";
    const string EnvCapture = "BUSDRIVER_UI_CAPTURE";
    const string EnvCaptureLocale = "BUSDRIVER_UI_CAPTURE_LOCALE";
    const string EnvStage = "BUSDRIVER_UI_LOADING_STAGE";
    const string EnvCaptureFrames = "BUSDRIVER_UI_CAPTURE_FRAMES";

    UiRoot? _root;
    LoadingScreen? _screen;
    bool _selftestRunning;
    string _stage = "chunks";
    string? _capturePath;
    string? _captureLocale;
    string _originalLocale = "en_us";
    int _captureFrame = 60;
    int _frames;
    bool _captureShot;
    bool _finished;
    int _checks;
    int _failures;

    /// <inheritdoc />
    public override void _Ready() {
        ProcessMode = ProcessModeEnum.Always;
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Ignore;

        // This preview/self-test asserts the modern LoadingView internals (progress labels, retry,
        // delayed hide). The original /ui/loading.sii sequence has its own deterministic test
        // (ClassicSequenceTest); force the modern overlay so the existing checks stay meaningful.
        LoadingOverlay.ClassicModeOverride = false;

        _selftestRunning = System.Environment.GetEnvironmentVariable(EnvSelftest) == "1";
        _capturePath = Trimmed(EnvCapture);
        _captureLocale = Trimmed(EnvCaptureLocale);
        _stage = (Trimmed(EnvStage) ?? "chunks").ToLowerInvariant();
        if (int.TryParse(Trimmed(EnvCaptureFrames), out int frames) && frames > 0) {
            _captureFrame = frames;
        }

        _root = new UiRoot {
            Name = "UiRoot",
            InitialScreenFactory = static () => new LoadingScreen(),
        };
        AddChild(_root);

        if (_selftestRunning || _capturePath != null) {
            _ = RunAsync();
        }
    }

    async Task RunAsync() {
        await NextFramesAsync(4);
        _screen = _root?.Router?.Current as LoadingScreen;
        if (_screen == null) {
            Fail("LoadingScreen is the router's initial screen");
            Finish();
            return;
        }

        if (_capturePath != null) {
            await CaptureAsync();
            return;
        }

        await RunSelftestAsync();
        Finish();
    }

    async Task RunSelftestAsync() {
        _originalLocale = UiL10n.Locale;
        Check(_root != null, "UiRoot created");
        Check(_root?.IsReady == true, "UiRoot ready");
        Check(_root?.Theme != null, "local theme assigned");
        Check(_root?.Router != null, "router available");
        Check(_screen != null, "loading screen is current");
        Check(_screen?.IsBuilt == true, "loading screen built");
        LoadingView? screenView = _screen?.View;
        Check(screenView != null, "router screen hosts a LoadingView");
        Check(_screen?.ScreenName == LoadingScreen.ScreenKey, "screen key is 'loading'");
        Check(UiL10n.Tr("ui_loading", "LOADING ...").Length > 0, "ui_loading key resolves");

        // --- overlay creation / lifecycle -------------------------------------
        LoadingOverlay? overlay = LoadingOverlay.Ensure();
        Check(overlay != null, "LoadingOverlay.Ensure() returns an instance");
        Check(overlay?.GetParent() == GetTree().Root, "overlay lives under SceneTree.Root (survives scene swaps)");
        Check(overlay?.Layer == LoadingOverlay.OverlayLayer, "overlay uses the high canvas layer");
        Check(overlay?.IsOverlayVisible == false, "overlay starts hidden");

        LoadingOverlay.ShowOverlay();
        overlay = LoadingOverlay.Instance;
        Check(overlay != null && overlay.IsOverlayVisible, "ShowOverlay makes the overlay visible");
        Check(overlay?.IsSubscribed == true, "overlay subscribes to the progress hub");
        Check(LoadingProgressHub.CurrentStage == LoadingProgressHub.Stage.Idle, "ShowOverlay resets the hub");
        Check(overlay?.View?.State == LoadingViewState.Loading, "overlay starts in the Loading state");
        Check(overlay?.View?.ProgressPercent == 0d, "overlay starts at 0%");

        // --- progress reports (monotonic) -------------------------------------
        LoadingProgressHub.Report(LoadingProgressHub.Stage.Route, 0.05f, "route catalog");
        Check(overlay?.View?.ProgressPercent == 5d, "Route report renders 5%");
        Check(!string.IsNullOrEmpty(overlay?.View?.StageText), "stage line is localized");
        Check(overlay?.View?.DetailText == "route catalog", "runtime detail is rendered");

        LoadingProgressHub.Report(LoadingProgressHub.Stage.Map, 0.12f);
        Check(overlay?.View?.ProgressPercent == 12d, "Map report renders 12%");

        LoadingProgressHub.Report(LoadingProgressHub.Stage.Chunks, 0.25f, "3/12 chunks");
        Check(overlay?.View?.ProgressPercent == 25d, "Chunks report renders 25%");
        Check(overlay?.View?.DetailText == "3/12 chunks", "chunk detail text is rendered");
        Check(LoadingProgressHub.Progress >= 0.25f, "hub progress is monotonic");

        LoadingProgressHub.Report(LoadingProgressHub.Stage.Chunks, 0.10f, "3/12 chunks");
        Check(LoadingProgressHub.Progress >= 0.25f, "regressing report is clamped by the hub");
        Check(overlay?.View?.ProgressPercent == 25d, "view keeps the clamped progress");

        LoadingProgressHub.Report(LoadingProgressHub.Stage.Vehicle, 0.6f);
        LoadingProgressHub.Report(LoadingProgressHub.Stage.Settling, 0.9f);
        Check(overlay?.View?.ProgressPercent == 90d, "Settling report renders 90%");

        // --- completion: Ready then delayed hide ------------------------------
        LoadingProgressHub.Complete();
        Check(overlay?.View?.State == LoadingViewState.Ready, "Complete switches the view to Ready");
        Check(overlay?.View?.ProgressPercent == 100d, "Ready shows 100%");
        Check(overlay?.IsOverlayVisible == true, "Ready keeps the overlay up during the hide delay");
        await WaitSecondsAsync(LoadingOverlay.HideDelaySeconds + 0.1d);
        Check(LoadingOverlay.Instance?.IsOverlayVisible == false, "overlay hides after the delay");
        Check(LoadingOverlay.Instance?.IsSubscribed == false, "overlay unsubscribes when hidden");

        // --- failure: keeps the message and offers retry ----------------------
        LoadingOverlay.ShowOverlay();
        overlay = LoadingOverlay.Instance;
        LoadingProgressHub.Report(LoadingProgressHub.Stage.Chunks, 0.4f, "6/15 chunks");
        LoadingProgressHub.Fail("test failure");
        Check(overlay?.View?.State == LoadingViewState.Failed, "Fail switches the view to Failed");
        Check(overlay?.View?.IsFailureVisible == true, "failure block is visible");
        Check(overlay?.View?.FailureMessage == "test failure", "failure message is rendered");
        Check(overlay?.View?.IsRetryVisible == true, "retry button is visible");
        Check(overlay?.IsOverlayVisible == true, "failure keeps the overlay visible");

        int retryCalls = 0;
        Action retryHandler = () => retryCalls++;
        LoadingOverlay.RetryRequested += retryHandler;
        Button? retry = overlay?.View?.GetNodeOrNull<Button>("LoadingCenter/LoadingPanel/LoadingBody/FailedBox/RetryCenter/RetryButton");
        Check(retry != null, "retry button node exists");
        retry?.EmitSignal(BaseButton.SignalName.Pressed);
        Check(retryCalls == 1, "retry press raises LoadingOverlay.RetryRequested");
        Check(LoadingOverlay.Instance?.IsOverlayVisible == false, "retry hides the overlay");
        Check(LoadingProgressHub.CurrentStage == LoadingProgressHub.Stage.Idle, "retry resets the hub");
        LoadingOverlay.RetryRequested -= retryHandler;

        // --- router screen mirrors the hub ------------------------------------
        await NextFramesAsync(2);
        Check(_screen?.View?.State == LoadingViewState.Loading, "router screen returns to Loading after retry");
        LoadingProgressHub.Report(LoadingProgressHub.Stage.Map, 0.3f);
        Check(_screen?.View?.ProgressPercent == 30d, "router screen mirrors hub progress");
        LoadingProgressHub.Reset();
        Check(_screen?.View?.ProgressPercent == 0d, "router screen resets with the hub");

        // --- locale switching while the overlay is up -------------------------
        LoadingOverlay.ShowOverlay();
        LoadingProgressHub.Report(LoadingProgressHub.Stage.Chunks, 0.25f, "3/12 chunks");
        bool zhSet = UiL10n.SetLocale("zh_cn");
        if (zhSet) {
            Check(LoadingOverlay.Instance?.View?.TitleText.Contains("正在加载") == true,
                "zh_cn re-localizes the loading title");
        } else {
            Check(true, "zh_cn catalog unavailable in this build (skipped)");
        }
        bool restored = UiL10n.SetLocale(_originalLocale);
        Check(restored || _originalLocale == UiL10n.Locale, "original locale restored");
        Check(LoadingOverlay.Instance?.View?.TitleText.Length > 0, "title is re-localized back");

        LoadingOverlay.HideOverlay();
        LoadingProgressHub.Reset();
        Check(LoadingOverlay.Instance?.IsOverlayVisible == false, "HideOverlay hides the overlay");
        Check(LoadingProgressHub.CurrentStage == LoadingProgressHub.Stage.Idle, "HideOverlay leaves the hub idle");

        // --- stage mapping ----------------------------------------------------
        Check(LoadingView.StageKey(LoadingProgressHub.Stage.Route) == "ui_loading_route", "Route maps to ui_loading_route");
        Check(LoadingView.StageFallback(LoadingProgressHub.Stage.Map).Length > 0, "stage fallbacks are non-empty");
    }

    async Task CaptureAsync() {
        _originalLocale = UiL10n.Locale;
        if (!string.IsNullOrEmpty(_captureLocale)) {
            if (!UiL10n.SetLocale(_captureLocale!)) {
                GD.PushWarning($"[ui-loading-preview] locale '{_captureLocale}' unavailable");
            }
        }

        LoadingOverlay.ShowOverlay();
        LoadingOverlay? overlay = LoadingOverlay.Instance;
        switch (_stage) {
            case "failed":
                LoadingProgressHub.Report(LoadingProgressHub.Stage.Chunks, 0.6f, "9/15 chunks");
                LoadingProgressHub.Fail("Unable to load route 'schoolbus2': map header is missing.");
                break;
            case "ready":
                LoadingProgressHub.Report(LoadingProgressHub.Stage.Chunks, 0.95f, "15/15 chunks");
                overlay?.View?.SetReady();
                break;
            default:
                LoadingProgressHub.Report(LoadingProgressHub.Stage.Route, 0.05f, "reading route catalog");
                LoadingProgressHub.Report(LoadingProgressHub.Stage.Map, 0.12f, "loading bus1");
                LoadingProgressHub.Report(LoadingProgressHub.Stage.Chunks, 0.25f, "3/12 chunks");
                break;
        }
        overlay?.View?.RefreshLocale();
        GD.Print($"[ui-loading-preview] presenting stage={_stage} locale={UiL10n.Locale}");
    }

    /// <inheritdoc />
    public override void _ExitTree() {
        LoadingOverlay.ClassicModeOverride = null;
    }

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
                GD.Print($"[ui-loading-preview] capture saved: {_capturePath} ({image.GetWidth()}x{image.GetHeight()})");
            } else {
                GD.PushWarning($"[ui-loading-preview] saving screenshot failed: {error}");
            }
        } catch (Exception e) {
            GD.PushWarning($"[ui-loading-preview] screenshot failed: {e.Message}");
        }
        // Restore the review locale only after the PNG was written so the capture keeps the requested
        // language (the run itself must not leave the player locale changed).
        RestoreLocale();
        _finished = true;
        GetTree().Quit(0);
    }

    void RestoreLocale() {
        if (UiL10n.Locale != _originalLocale) {
            UiL10n.SetLocale(_originalLocale);
        }
    }

    void Check(bool condition, string label) {
        _checks++;
        if (condition) {
            GD.Print($"[ui-loading-preview] ok: {label}");
        } else {
            Fail(label);
        }
    }

    void Fail(string label) {
        if (_checks == 0 || _checks == _failures) {
            _checks++;
        }
        _failures++;
        GD.PrintErr($"[ui-loading-preview] FAIL: {label}");
    }

    void Finish() {
        if (_finished) {
            return;
        }
        _finished = true;
        LoadingOverlay.HideOverlay();
        LoadingProgressHub.Reset();
        RestoreLocale();
        if (_failures == 0) {
            GD.Print($"UiLoadingPreview PASS ({_checks} checks)");
            GetTree().Quit(0);
        } else {
            GD.Print($"UiLoadingPreview FAIL: {_failures} of {_checks} checks failed");
            GetTree().Quit(1);
        }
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

    static async Task WaitSecondsAsync(double seconds) {
        SceneTree tree = Engine.GetMainLoop() as SceneTree ?? throw new InvalidOperationException("no SceneTree");
        SceneTreeTimer timer = tree.CreateTimer(seconds, processAlways: true);
        await tree.ToSignal(timer, SceneTreeTimer.SignalName.Timeout);
    }
}
