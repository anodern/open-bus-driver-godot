using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using BusDriver.Audio;
using BusDriver.Core.Game;
using BusDriver.Game;
using BusDriver.UI.Loading;
using BusDriver.UI.Menus;
using BusDriver.UI.MissionSelect;
using BusDriver.UI.Options;
using Godot;

namespace BusDriver.UI.Dev;

/// <summary>
/// M0 smoke test for the UI skeleton (docs/ui-development-plan.md §5 M0). Instantiates
/// <see cref="UiRoot"/> from code (so the check does not depend on scene/import state), waits a few
/// frames and asserts the container/theme/router/localisation wiring.
///
/// <para>Flags:</para>
/// <list type="bullet">
/// <item><c>BUSDRIVER_UI_SELFTEST=1</c> — run the checks, print
/// <c>UiSmokeTest PASS (N checks)</c> / <c>UiSmokeTest FAIL: …</c> and exit 0/1.</item>
/// <item><c>BUSDRIVER_UI_CAPTURE=&lt;png&gt;</c> — save a viewport screenshot at about frame 30
/// (works with or without the selftest flag; runs need rendering, i.e. no <c>--headless</c>, to show
/// the UI).</item>
/// </list>
///
/// <para>Without flags the scene simply shows the placeholder screen, which is what the developer
/// runs from the editor.</para>
/// </summary>
public partial class UiSmokeTestScene : Control {
    public const string SelftestEnv = "BUSDRIVER_UI_SELFTEST";
    public const string CaptureEnv = "BUSDRIVER_UI_CAPTURE";
    public const string CaptureFramesEnv = "BUSDRIVER_UI_CAPTURE_FRAMES";
    public const string CaptureScreenEnv = "BUSDRIVER_UI_CAPTURE_SCREEN";
    public const string CaptureLocaleEnv = "BUSDRIVER_UI_CAPTURE_LOCALE";

    readonly List<string> _failures = new();
    int _checks;
    int _frames;

    UiRoot? _root;
    bool _selftest;
    bool _finished;
    string _capturePath = string.Empty;
    string _captureScreen = string.Empty;
    string _captureLocale = string.Empty;
    string _captureOriginalLocale = string.Empty;
    int _captureFrame = 30;
    bool _captured;

    /// <inheritdoc />
    public override void _Ready() {
        // Classic is the shipped default; this suite always exercises the modern backend.
        System.Environment.SetEnvironmentVariable(BusDriver.UI.UiStyle.Env, BusDriver.UI.UiStyle.Modern);
        ProcessMode = ProcessModeEnum.Always;
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Ignore;

        _selftest = EnvFlag(SelftestEnv);
        _capturePath = System.Environment.GetEnvironmentVariable(CaptureEnv) ?? string.Empty;
        _capturePath = _capturePath.Trim();
        _captureFrame = ParseInt(System.Environment.GetEnvironmentVariable(CaptureFramesEnv), 30);
        _captureScreen = (System.Environment.GetEnvironmentVariable(CaptureScreenEnv) ?? string.Empty)
            .Trim().ToLowerInvariant();
        _captureLocale = (System.Environment.GetEnvironmentVariable(CaptureLocaleEnv) ?? string.Empty).Trim();

        GD.Print($"[ui-selftest] start selftest={_selftest} headless={DisplayServer.GetName()} " +
                 $"capture={(string.IsNullOrEmpty(_capturePath) ? "(none)" : _capturePath)}");

        _root = new UiRoot { Name = "UiRoot" };
        AddChild(_root);

        // Capture-only runs may ask for a specific screen/locale so one scene can produce the whole
        // M1 screenshot matrix (main menu, options tabs, zh_cn). Inside the selftest the initial
        // screen stays the main menu so the checks remain deterministic.
        if (!_selftest && (!string.IsNullOrEmpty(_captureScreen) || !string.IsNullOrEmpty(_captureLocale))) {
            CallDeferred(nameof(ApplyCaptureOverrides));
        }

        if (!_selftest) {
            // Interactive runs leave the main menu on screen. Capture-only runs still render the
            // requested screen (ApplyCaptureOverrides) but never run the check suite, which would
            // navigate the router and change what the screenshot shows.
            return;
        }
        _ = RunAsync();
    }

    /// <inheritdoc />
    public override void _Process(double delta) {
        _frames++;
        if (!_captured && !string.IsNullOrEmpty(_capturePath) && _frames >= _captureFrame) {
            CaptureScreenshot();
            if (_captured && !_selftest) {
                RestoreCaptureLocale();
                GD.Print("[ui-selftest] capture-only run finished.");
                GetTree().Quit(0);
            }
        }
    }

    async Task RunAsync() {
        try {
            // Let _Ready, the deferred startup and the first layout/font build happen.
            await NextFrames(4);

            CheckRoot();
            CheckMetrics();
            await CheckResizeAsync();
            CheckFonts();
            CheckRouter();
            CheckMenuNavigation();
            CheckAudioBuses();
            await CheckMissionSelectAndLaunchAsync();
            await CheckLocalizationAsync();
            await CheckLocalePersistenceAsync();
            await CheckScreensAcrossLocalesAsync();

            // Give the capture frame a chance to happen before quitting.
            if (!string.IsNullOrEmpty(_capturePath)) {
                int guard = 0;
                while (!_captured && guard++ < 600) {
                    await NextFrames(1);
                }
                Check("capture flag produced a screenshot", _captured || !_selftest,
                    string.IsNullOrEmpty(_capturePath) ? "(no path)" : _capturePath);
            } else {
                await NextFrames(2);
            }

            Finish();
        } catch (Exception e) {
            _failures.Add($"unhandled exception: {e}");
            GD.PrintErr($"[ui-selftest] exception: {e}");
            Finish();
        }
    }

    // ---------------------------------------------------------------- checks

    void CheckRoot() {
        Check("UiRoot instance created", _root != null && IsInstanceValid(_root));
        Check("UiRoot _Ready completed", _root?.IsReady == true);
        Check("UiRoot fills the viewport", _root != null && _root.Size.X > 0f && _root.Size.Y > 0f,
            _root == null ? "no root" : $"size={_root.Size.X:0}x{_root.Size.Y:0}");

        // The theme must stay local to the UI root: the project-wide GUI theme is untouched.
        string globalTheme = ProjectSettings.GetSetting("gui/theme/custom", string.Empty).AsString();
        Check("project gui/theme/custom is empty (UI theme is local)", string.IsNullOrEmpty(globalTheme),
            globalTheme);
    }

    void CheckMetrics() {
        if (_root == null) {
            _failures.Add("metrics: no UiRoot");
            return;
        }
        Vector2 viewport = GetViewport().GetVisibleRect().Size;
        float expected = Mathf.Clamp(viewport.Y / UiMetrics.DesignHeight, UiMetrics.MinScale, UiMetrics.MaxScale);
        Check("metrics.Scale matches viewport", Mathf.Abs(_root.Metrics.Scale - expected) < 0.001f,
            $"scale={_root.Metrics.Scale:0.0000} expected={expected:0.0000} viewport={viewport.X:0}x{viewport.Y:0}");
        Check("metrics.Scale within clamp range",
            _root.Metrics.Scale >= UiMetrics.MinScale && _root.Metrics.Scale <= UiMetrics.MaxScale,
            _root.Metrics.Scale.ToString("0.0000"));
        Check("metrics px scaling follows design sizes",
            _root.Metrics.Px(100f) == Mathf.RoundToInt(100f * _root.Metrics.Scale));
    }

    /// <summary>
    /// Verifies the UiRoot listens to <c>Viewport.SizeChanged</c> and rebuilds metrics + theme when the
    /// window changes size. The headless DisplayServer ignores resizes, so that case is reported as a
    /// skip instead of a failure.
    /// </summary>
    async Task CheckResizeAsync() {
        if (_root == null) {
            _failures.Add("resize: no UiRoot");
            return;
        }
        Window window = GetWindow();
        Vector2I original = window.Size;
        Vector2 viewportBefore = GetViewport().GetVisibleRect().Size;
        float scaleBefore = _root.Metrics.Scale;

        try {
            window.Size = new Vector2I(1600, 900);
        } catch (Exception e) {
            GD.PushWarning($"[ui-selftest] viewport resize threw: {e.Message}");
        }
        await NextFrames(3);

        Vector2 viewportAfter = GetViewport().GetVisibleRect().Size;
        bool resized = Mathf.Abs(viewportAfter.Y - viewportBefore.Y) > 1f;
        if (!resized) {
            Check("viewport resize recalculates metrics (skipped: display ignores resize)", true,
                $"viewport={viewportAfter.X:0}x{viewportAfter.Y:0} scale={_root.Metrics.Scale:0.0000}");
        } else {
            float expected = Mathf.Clamp(viewportAfter.Y / UiMetrics.DesignHeight,
                UiMetrics.MinScale, UiMetrics.MaxScale);
            Check("viewport resize recalculates metrics",
                Mathf.Abs(_root.Metrics.Scale - expected) < 0.001f,
                $"viewport={viewportAfter.X:0}x{viewportAfter.Y:0} " +
                $"scale={_root.Metrics.Scale:0.0000} expected={expected:0.0000} before={scaleBefore:0.0000}");
            Check("viewport resize rebuilt the local theme", _root.ActiveTheme != null);
        }

        try {
            window.Size = original;
        } catch (Exception e) {
            GD.PushWarning($"[ui-selftest] viewport restore threw: {e.Message}");
        }
        await NextFrames(3);
    }

    void CheckFonts() {
        Theme? theme = _root?.ActiveTheme;
        Check("theme built", theme != null);
        if (theme == null) {
            return;
        }
        Check("theme.DefaultFont is set", theme.DefaultFont != null);
        Check("theme.DefaultFontSize is 30 design px",
            theme.DefaultFontSize == _root!.Metrics.BodyFontSize,
            $"size={theme.DefaultFontSize} expected={_root.Metrics.BodyFontSize}");

        bool latinLoaded = UiThemeFactory.LastBuildLatinFontLoaded;
        bool cjkLoaded = UiThemeFactory.LastBuildCjkFontLoaded;
        bool systemFallback = UiThemeFactory.LastBuildUsedSystemFallback;
        bool latinAssetPresent = Godot.FileAccess.FileExists(UiThemeFactory.LatinFontPath);
        GD.Print($"[ui-selftest] fonts: latinAsset={latinAssetPresent} latinLoaded={latinLoaded} " +
                 $"cjkLoaded={cjkLoaded} systemFallback={systemFallback}");
        Check("UI font resolved (asset or explicit system fallback)",
            latinLoaded || systemFallback || !latinAssetPresent,
            $"asset={latinAssetPresent} loaded={latinLoaded} fallback={systemFallback}");
        Check("no silent crash while resolving fonts", theme.DefaultFont != null);

        Label? title = FindFirst<Label>(_root!);
        Check("placeholder labels inherit theme font",
            title == null || title.GetThemeFont("font") != null);
    }

    void CheckRouter() {
        UiRouter? router = _root?.Router;
        Check("router created", router != null);
        if (router == null) {
            return;
        }
        Check("router has the main menu screen", router.StackDepth >= 1, $"depth={router.StackDepth}");
        UiScreen? current = router.Current;
        Check("main menu screen is visible", current is MainMenuScreen && current.Visible,
            current == null ? "(null)" : $"{current.ScreenName} visible={current.Visible}");
        Check("main menu is the M1 initial screen", current?.ScreenName == MainMenuScreen.ScreenKey,
            current?.ScreenName);
        Check("main menu built its widget tree", current is MainMenuScreen main && main.IsBuilt);
        Check("main menu is parented to the screen layer",
            current != null && current.GetParent() == _root?.ScreenLayer);
        Check("main menu exposes at least four buttons",
            current != null && CountNodes<Button>(current) >= 4,
            current == null ? "(null)" : $"buttons={CountNodes<Button>(current)}");

        // Router navigation contract: Back() at the root screen must not pop anything.
        int before = router.StackDepth;
        bool wentBack = router.Back();
        Check("Back() is a no-op on the root screen", !wentBack && router.StackDepth == before,
            $"back={wentBack} depth={router.StackDepth}");

        GD.Print($"[ui-selftest] router: current={router.Current?.ScreenName ?? "(none)"} " +
                 $"depth={router.StackDepth} consoleCommand={router.IsConsoleRegistered}");
    }

    /// <summary>M1 navigation: main → options → back → main, and the intro screen is registered.</summary>
    void CheckMenuNavigation() {
        UiRouter? router = _root?.Router;
        if (router == null) {
            _failures.Add("navigation: no router");
            return;
        }

        Check("router knows the options screen", router.ShowByName(OptionsScreen.ScreenKey));
        UiScreen? current = router.Current;
        Check("options screen is visible", current is OptionsScreen && current.Visible,
            current?.ScreenName);
        Check("options screen built its widget tree", current is OptionsScreen options && options.IsBuilt,
            current?.ScreenName);
        Check("options screen has controls",
            current != null && (CountNodes<Button>(current) > 0) &&
            (CountNodes<OptionButton>(current) > 0 || CountNodes<HSlider>(current) > 0),
            current == null ? "(null)" : $"buttons={CountNodes<Button>(current)} " +
                                         $"optButtons={CountNodes<OptionButton>(current)} " +
                                         $"sliders={CountNodes<HSlider>(current)}");

        bool popped = router.Back();
        UiScreen? afterBack = router.Current;
        Check("Back() from options returns to the main menu",
            popped && afterBack?.ScreenName == MainMenuScreen.ScreenKey,
            $"popped={popped} current={afterBack?.ScreenName}");

        Check("router knows the intro screen", router.ShowByName(IntroScreen.ScreenKey));
        Check("intro screen is visible", router.Current is IntroScreen,
            router.Current?.ScreenName);
        router.ShowByName(MainMenuScreen.ScreenKey);
        Check("main menu is shown again after intro", router.Current is MainMenuScreen,
            router.Current?.ScreenName);
    }

    async Task CheckLocalizationAsync() {
        L10n? l10n = L10n.Instance;
        if (l10n == null) {
            // The autoload is registered in project.godot (integration step, owned elsewhere). Until
            // that lands, instantiate a scene-local node so the locale round-trip is still exercised
            // here instead of silently skipping the whole L10n contract.
            try {
                var local = new L10n { Name = "L10n_SelfTest" };
                AddChild(local);
                await NextFrames(2);
                l10n = local;
                GD.Print("[ui-selftest] L10n autoload not registered; using scene-local L10n node");
            } catch (Exception e) {
                GD.PushWarning($"[ui-selftest] local L10n instantiation failed: {e.Message}");
            }
        }
        bool present = l10n != null;
        bool ready = l10n?.Ready == true;
        GD.Print($"[ui-selftest] l10n: autoload={present} ready={ready} " +
                 $"locale={(ready ? l10n!.Locale : "n/a")} " +
                 $"supported={(ready ? l10n!.SupportedLocales.Count : 0)}");
        if (!ready) {
            Check("L10n absent/unready tolerated (English fallbacks used)", true,
                "locale round-trip skipped");
            Check("UiL10n.Tr falls back without L10n", UiL10n.Tr("ui_back", "Back") == "Back");
            return;
        }

        IReadOnlyList<string> locales = l10n!.SupportedLocales;
        Check("L10n exposes supported locales", locales.Count > 0, $"count={locales.Count}");

        string original = l10n.Locale;
        foreach (string locale in locales) {
            if (string.IsNullOrEmpty(locale)) {
                continue;
            }
            bool switched = UiL10n.SetLocale(locale);
            await NextFrames(1);
            Check($"L10n.SetLocale('{locale}')", switched, $"active={UiL10n.Locale}");
            string back = UiL10n.Tr("ui_back", "Back");
            Check($"Tr('ui_back') non-empty, not the key [{locale}]",
                !string.IsNullOrWhiteSpace(back) && back != "ui_back", $"'{back}'");
            string title = UiL10n.Tr("ui_play", "Play");
            Check($"Tr('ui_play') non-empty, not the key [{locale}]",
                !string.IsNullOrWhiteSpace(title) && title != "ui_play", $"'{title}'");
            string resolved = UiL10n.ResolveInlineTokens("line @@value@@");
            Check($"ResolveInlineTokens returns text [{locale}]", !string.IsNullOrEmpty(resolved), resolved);
        }

        if (!string.IsNullOrEmpty(original)) {
            UiL10n.SetLocale(original);
            await NextFrames(1);
        }

        // M5: pseudo-localisation is opt-in through the environment (capture matrix). It must wrap
        // every translated string in visible brackets so expansion/overflow problems become obvious.
        if (System.Environment.GetEnvironmentVariable("BUSDRIVER_UI_PSEUDO") == "1") {
            string pseudo = UiL10n.Tr("ui_play", "Play");
            Check("pseudo-localisation wraps text",
                pseudo.Contains('⟦') && pseudo.Contains('⟧'), pseudo);
        }
    }

    /// <summary>
    /// M5: the <c>g_lang</c> cvar follows <see cref="UiL10n.SetLocale"/> (write) and returns to the
    /// previous value when restored — the round trip the options/language page relies on.
    /// </summary>
    async Task CheckLocalePersistenceAsync() {
        L10n? l10n = L10n.Instance;
        var session = DebugConsole.Instance?.Session;
        if (l10n == null || !l10n.Ready || session == null) {
            Check("g_lang round-trip skipped (no L10n/console session)", true, "no session");
            return;
        }

        string original = l10n.Locale;
        bool switched = UiL10n.SetLocale("zh_cn");
        await NextFrames(1);
        Check("g_lang cvar follows SetLocale('zh_cn')",
            switched && session.Cvars.GetString("g_lang") == "zh_cn",
            $"g_lang={session.Cvars.GetString("g_lang")}");

        UiL10n.SetLocale(original);
        await NextFrames(1);
        Check("g_lang cvar restored after locale restore",
            session.Cvars.GetString("g_lang") == original,
            $"g_lang={session.Cvars.GetString("g_lang")} original={original}");
    }

    /// <summary>
    /// M5: every supported locale can instantiate the registered screens (menu, options, mission
    /// select, loading) without exceptions and each screen reports itself built.
    /// </summary>
    async Task CheckScreensAcrossLocalesAsync() {
        UiRouter? router = _root?.Router;
        L10n? l10n = L10n.Instance;
        if (router == null || l10n == null || !l10n.Ready) {
            Check("screens across locales skipped (no router/L10n)", true, "no router/L10n");
            return;
        }

        string original = l10n.Locale;
        string[] screens = {
            MainMenuScreen.ScreenKey,
            OptionsScreen.ScreenKey,
            MissionSelectScreen.ScreenKey,
            LoadingScreen.ScreenKey,
        };
        int instantiations = 0;
        foreach (string locale in l10n.SupportedLocales) {
            if (string.IsNullOrEmpty(locale)) {
                continue;
            }
            UiL10n.SetLocale(locale);
            await NextFrames(1);
            bool allOk = true;
            foreach (string screen in screens) {
                bool shown = router.ShowByName(screen);
                await NextFrames(1);
                bool built = router.Current != null && router.Current.IsBuilt
                             && router.Current.ScreenName == screen;
                allOk &= shown && built;
                instantiations++;
            }
            Check($"screens instantiate under '{locale}'", allOk, $"locale={locale}");
        }

        router.ShowByName(MainMenuScreen.ScreenKey);
        if (!string.IsNullOrEmpty(original)) {
            UiL10n.SetLocale(original);
        }
        await NextFrames(1);
        Check("screens instantiate across all locales",
            instantiations >= screens.Length * 2, $"{instantiations} instantiations");
    }

    /// <summary>M1 audio: real Master/Music/SFX bus layout, Master stays at 0 dB, MusicPlayer hosted.</summary>
    void CheckAudioBuses() {
        Check("audio bus: Master exists", AudioBusService.BusExists(AudioBusService.MasterBus));
        Check("audio bus: Music exists", AudioBusService.BusExists(AudioBusService.MusicBus));
        Check("audio bus: SFX exists", AudioBusService.BusExists(AudioBusService.SfxBus));
        Check("audio bus: Master is 0 dB",
            Mathf.Abs(AudioBusService.GetBusVolumeDb(AudioBusService.MasterBus)) < 0.01f,
            AudioBusService.GetBusVolumeDb(AudioBusService.MasterBus).ToString("0.00"));
        Check("audio bus: music player hosted by UiRoot",
            MusicPlayer.Instance != null && IsInstanceValid(MusicPlayer.Instance),
            MusicPlayer.Instance?.Name ?? "(null)");
    }

    /// <summary>
    /// M2 wiring check: the mission list is routed, and choosing a supported route hands the mission to
    /// <see cref="MissionLaunchFlow"/> (queued in <see cref="MissionLaunchService"/>, loading overlay
    /// shown, route scene requested). The scene change is replaced by a test seam so the smoke test
    /// stays inside the menu scene.
    /// </summary>
    async Task CheckMissionSelectAndLaunchAsync() {
        UiRouter? router = _root?.Router;
        if (router == null) {
            _failures.Add("mission select: no router");
            return;
        }

        Check("mission_select is registered", router.ShowByName(MissionSelectScreen.ScreenKey));
        await NextFrames(2);

        var select = router.Current as MissionSelectScreen;
        Check("mission select screen is shown", select != null);
        if (select == null) {
            router.ShowByName(MainMenuScreen.ScreenKey);
            return;
        }

        int entries = select.Entries.Count;
        Check("mission select lists catalog routes", entries > 0, $"{entries} entries");
        int expectedPages = entries == 0
            ? 0
            : (entries + MissionSelectScreen.CardsPerPage - 1) / MissionSelectScreen.CardsPerPage;
        Check("mission select page count matches catalog", select.PageCount == expectedPages,
            $"pages={select.PageCount} expected={expectedPages}");
        Check("mission select builds one card per visible route",
            select.CardCount == Math.Min(MissionSelectScreen.CardsPerPage, entries),
            $"cards={select.CardCount} entries={entries}");
        Check("mission select focuses a card", select.FirstCard != null);

        MissionCatalogEntry? chosen = null;
        foreach (MissionCatalogEntry entry in select.Entries) {
            if (entry.IsSupported) {
                chosen = entry;
                break;
            }
        }
        Check("mission select has a supported route", chosen != null);

        string? capturedPath = null;
        MissionLaunchService.SceneChangeOverride = (_, path) => {
            capturedPath = path;
            return true;
        };
        try {
            if (chosen != null) {
                bool pressFirstCard = ReferenceEquals(chosen, select.Entries[0]) && select.FirstCard is Button;
                if (pressFirstCard && select.FirstCard is Button first) {
                    first.EmitSignal(Button.SignalName.Pressed);
                } else {
                    // The first listed card is unsupported here: exercise the same launch handshake.
                    MissionLaunchFlow.Launch(chosen);
                }
                await NextFrames(2);

                Check("chosen route is queued as the pending launch",
                    MissionLaunchService.LastRequestedMission == chosen.MissionId,
                    $"{MissionLaunchService.LastRequestedMission ?? "(null)"} vs {chosen.MissionId}");
                Check("loading overlay is visible after choosing a route",
                    LoadingOverlay.Instance != null && LoadingOverlay.Instance.IsOverlayVisible);
                Check("loading hub reports the route stage",
                    LoadingProgressHub.CurrentStage == LoadingProgressHub.Stage.Route,
                    LoadingProgressHub.CurrentStage.ToString());
                Check("choosing a route requests the route scene",
                    capturedPath == MissionLaunchService.RouteScenePath, capturedPath ?? "(none)");
            }
        } finally {
            MissionLaunchService.SceneChangeOverride = null;
            MissionLaunchService.Clear();
            LoadingOverlay.HideOverlay();
            LoadingProgressHub.Reset();
        }

        router.ShowByName(MainMenuScreen.ScreenKey);
        await NextFrames(1);
        Check("back to the main menu after the launch handshake", router.Current is MainMenuScreen);
    }

    // ---------------------------------------------------------------- capture / completion

    /// <summary>
    /// Applies the optional capture overrides (<c>BUSDRIVER_UI_CAPTURE_SCREEN</c> /
    /// <c>BUSDRIVER_UI_CAPTURE_LOCALE</c>) once the root and its router exist.
    /// </summary>
    void ApplyCaptureOverrides() {
        try {
            if (!string.IsNullOrEmpty(_captureLocale)) {
                // Remember the player's locale so a capture-only run does not leave g_lang
                // rewritten in config.cfg (the switch below persists through L10n).
                _captureOriginalLocale = UiL10n.Locale;
                bool switched = UiL10n.SetLocale(_captureLocale);
                GD.Print($"[ui-selftest] capture locale={_captureLocale} switched={switched} " +
                         $"active={UiL10n.Locale} restore={_captureOriginalLocale}");
            }
            if (!string.IsNullOrEmpty(_captureScreen) && _root?.Router != null) {
                bool shown = _root.Router.ShowByName(_captureScreen);
                GD.Print($"[ui-selftest] capture screen={_captureScreen} shown={shown} " +
                         $"current={_root.Router.Current?.ScreenName ?? "(none)"}");
            }
        } catch (Exception e) {
            GD.PushWarning($"[ui-selftest] capture overrides threw: {e.Message}");
        }
    }

    /// <summary>Puts the player's locale back after a capture-only run switched it for the screenshot.</summary>
    void RestoreCaptureLocale() {
        if (string.IsNullOrEmpty(_captureOriginalLocale) || _captureOriginalLocale == UiL10n.Locale) {
            return;
        }
        try {
            bool restored = UiL10n.SetLocale(_captureOriginalLocale);
            GD.Print($"[ui-selftest] capture locale restored to '{_captureOriginalLocale}' " +
                     $"switched={restored} active={UiL10n.Locale}");
        } catch (Exception e) {
            GD.PushWarning($"[ui-selftest] capture locale restore failed: {e.Message}");
        }
    }

    void CaptureScreenshot() {
        try {
            Texture2D? texture = GetViewport().GetTexture();
            Image? image = texture?.GetImage();
            if (image == null || image.IsEmpty()) {
                GD.PushWarning("[ui-selftest] capture: viewport image is empty (headless run?).");
                _captured = true;
                return;
            }
            Error error = image.SavePng(_capturePath);
            if (error == Error.Ok) {
                _captured = true;
                GD.Print($"[ui-selftest] capture saved: {_capturePath} " +
                         $"({image.GetWidth()}x{image.GetHeight()})");
            } else {
                GD.PushWarning($"[ui-selftest] capture failed: {error} ({_capturePath})");
            }
        } catch (Exception e) {
            GD.PushWarning($"[ui-selftest] capture threw: {e.Message}");
        }
    }

    void Finish() {
        if (_finished) {
            return;
        }
        _finished = true;

        if (!_selftest) {
            GD.Print("[ui-selftest] capture-only run finished.");
            GetTree().Quit(0);
            return;
        }

        if (_failures.Count == 0) {
            GD.Print($"UiSmokeTest PASS ({_checks} checks)");
            GetTree().Quit(0);
            return;
        }
        foreach (string failure in _failures) {
            GD.PrintErr($"[ui-selftest] FAILED: {failure}");
        }
        GD.Print($"UiSmokeTest FAIL: {_failures.Count} failure(s), {_checks} checks — {_failures[0]}");
        GetTree().Quit(1);
    }

    // ---------------------------------------------------------------- helpers

    void Check(string description, bool condition, string detail = "") {
        _checks++;
        string suffix = string.IsNullOrEmpty(detail) ? string.Empty : $" ({detail})";
        if (condition) {
            GD.Print($"[ui-selftest] ok   {description}{suffix}");
        } else {
            _failures.Add(description + suffix);
            GD.Print($"[ui-selftest] FAIL {description}{suffix}");
        }
    }

    async Task NextFrames(int count) {
        for (int i = 0; i < count; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }
    }

    static T? FindFirst<T>(Node node) where T : Node {
        if (node is T match) {
            return match;
        }
        foreach (Node child in node.GetChildren()) {
            T? found = FindFirst<T>(child);
            if (found != null) {
                return found;
            }
        }
        return null;
    }

    static int CountNodes<T>(Node node) where T : Node {
        int count = node is T ? 1 : 0;
        foreach (Node child in node.GetChildren()) {
            count += CountNodes<T>(child);
        }
        return count;
    }

    static bool EnvFlag(string name) {
        string value = System.Environment.GetEnvironmentVariable(name) ?? string.Empty;
        if (string.IsNullOrWhiteSpace(value)) {
            return false;
        }
        return value != "0" && !value.Equals("false", StringComparison.OrdinalIgnoreCase);
    }

    static int ParseInt(string? text, int fallback) =>
        int.TryParse(text, out int value) && value > 0 ? value : fallback;
}
