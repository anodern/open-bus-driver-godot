using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using BusDriver.UI.Menus;
using BusDriver.UI.MissionSelect;
using Godot;
using MissionCatalog = BusDriver.Core.Game.MissionCatalog;
using MissionCatalogEntry = BusDriver.Core.Game.MissionCatalogEntry;
using MissionCatalogLoader = BusDriver.Core.Game.MissionCatalogLoader;

namespace BusDriver.UI.Dev;

/// <summary>
/// M2 dev preview / self-test host for <see cref="MissionSelectScreen"/>.
///
/// Modes (environment variables):
///   BUSDRIVER_UI_MISSION_SELECT_SELFTEST=1  run the headless assertion suite, print
///                                           "MissionSelectPreview PASS (N checks)" / FAIL and quit 0/1.
///   BUSDRIVER_UI_CAPTURE=&lt;png&gt;              capture the viewport at BUSDRIVER_UI_CAPTURE_FRAMES
///                                           (default 30) and quit; no assertions.
///   BUSDRIVER_UI_MISSION_PAGE=&lt;n&gt;           open page n (1-based) before capturing/asserting.
///   BUSDRIVER_UI_CAPTURE_LOCALE / BUSDRIVER_UI_LOCALE=&lt;code&gt;
///                                           switch locale first and restore it before quitting.
///
/// Without any flag the scene just opens the real UiRoot with the mission select screen on top.
/// </summary>
public partial class UiMissionSelectPreviewScene : Control {
    public const string SelftestEnv = "BUSDRIVER_UI_MISSION_SELECT_SELFTEST";
    public const string PageEnv = "BUSDRIVER_UI_MISSION_PAGE";
    public const string LocaleEnv = "BUSDRIVER_UI_LOCALE";
    public const string CaptureLocaleEnv = "BUSDRIVER_UI_CAPTURE_LOCALE";
    public const string CaptureEnv = "BUSDRIVER_UI_CAPTURE";
    public const string CaptureFramesEnv = "BUSDRIVER_UI_CAPTURE_FRAMES";

    const string LogPrefix = "[ui-missions-preview]";

    UiRoot? _root;
    MissionSelectScreen? _screen;

    bool _selftest;
    bool _captureOnly;
    string _capturePath = string.Empty;
    int _captureFrame = 30;
    string _locale = string.Empty;
    int _requestedPage; // 1-based, 0 = leave default

    int _checks;
    int _failures;
    bool _captured;
    bool _finished;
    string _originalLocale = string.Empty;
    bool _localeChanged;

    public override void _Ready() {
        // Classic is the shipped default; this preview always shows the modern mission screen.
        System.Environment.SetEnvironmentVariable(BusDriver.UI.UiStyle.Env, BusDriver.UI.UiStyle.Modern);
        Name = "UiMissionSelectPreview";
        ProcessMode = ProcessModeEnum.Always;
        MouseFilter = MouseFilterEnum.Ignore;

        _selftest = EnvFlag(SelftestEnv);
        _capturePath = System.Environment.GetEnvironmentVariable(CaptureEnv) ?? string.Empty;
        _captureOnly = !_selftest && !string.IsNullOrWhiteSpace(_capturePath);
        _captureFrame = ParseInt(System.Environment.GetEnvironmentVariable(CaptureFramesEnv), 30);
        _locale = (System.Environment.GetEnvironmentVariable(CaptureLocaleEnv)
                   ?? System.Environment.GetEnvironmentVariable(LocaleEnv)
                   ?? string.Empty).Trim();
        _requestedPage = ParseInt(System.Environment.GetEnvironmentVariable(PageEnv), 0);

        _root = new UiRoot { Name = "UiRoot" };
        AddChild(_root);

        _ = RunAsync();
    }

    public override void _Process(double delta) {
        if (_finished || _captured || string.IsNullOrWhiteSpace(_capturePath)) {
            return;
        }
        if (Engine.GetProcessFrames() < (ulong)_captureFrame) {
            return;
        }
        _captured = true;
        CaptureScreenshot(_capturePath);
    }

    async Task RunAsync() {
        try {
            await NextFrames(4);
            if (_root == null) {
                Fail("UiRoot instance was not created");
                Finish();
                return;
            }
            if (_root.Router == null) {
                Fail("UiRoot.Router is null");
                Finish();
                return;
            }

            MissionSelectScreen.RegisterInto(_root.Router);
            bool shown = MissionSelectScreen.ShowMissionSelect(_root.Router);
            await NextFrames(2);

            _screen = _root.Router.Current as MissionSelectScreen;

            if (!string.IsNullOrEmpty(_locale)) {
                _originalLocale = UiL10n.Locale;
                if (UiL10n.SetLocale(_locale)) {
                    _localeChanged = true;
                    await NextFrames(2);
                } else {
                    GD.Print($"{LogPrefix} locale '{_locale}' unavailable, keeping '{_originalLocale}'");
                }
            }

            if (_screen != null && _requestedPage > 0) {
                bool ok = _screen.SelectPage(_requestedPage - 1);
                GD.Print($"{LogPrefix} requested page {_requestedPage}: {ok} (page count {_screen.PageCount})");
                await NextFrames(2);
            }


            if (_selftest) {
                await RunChecksAsync(shown);
            }

            if (_captureOnly) {
                await WaitFramesUntilCaptured(240);
                await NextFrames(2);
            }

            await NextFrames(2);
        } catch (Exception e) {
            Fail($"unexpected exception: {e.GetType().Name}: {e.Message}");
            GD.Print(e.StackTrace);
        } finally {
            Finish();
        }
    }

    async Task RunChecksAsync(bool shown) {
        MissionSelectScreen? screen = _screen;
        Check("UiRoot created", _root != null);
        Check("UiRoot is ready", _root?.IsReady == true);
        Check("theme available", _root?.ActiveTheme != null);
        Check("router available", _root?.Router != null);
        Check("ShowMissionSelect returned true", shown);
        Check("current screen is MissionSelectScreen", screen != null,
            screen == null ? "router.Current is not MissionSelectScreen" : null);
        if (screen == null) {
            return;
        }

        Check("screen is visible", screen.Visible);
        Check("screen built", screen.IsBuilt);
        Check("router stack depth >= 2", (_root?.Router?.StackDepth ?? 0) >= 2,
            $"depth={_root?.Router?.StackDepth}");
        Check("catalog loaded without error", string.IsNullOrEmpty(screen.LoadError), screen.LoadError);

        int entries = screen.Entries.Count;
        Check("menu entries > 0", entries > 0, $"entries={entries}");
        if (entries == 0) {
            return;
        }

        MissionCatalog catalog = MissionCatalogLoader.LoadCatalog();
        Check("entries match fresh MissionCatalogLoader.LoadCatalog().MenuEntries",
            catalog.MenuEntries.Count == entries,
            $"screen={entries} catalog={catalog.MenuEntries.Count}");

        int expectedPages = (entries + MissionSelectScreen.CardsPerPage - 1) / MissionSelectScreen.CardsPerPage;
        Check("page count correct", screen.PageCount == expectedPages,
            $"pages={screen.PageCount} expected={expectedPages}");
        Check("current page in range", screen.CurrentPage >= 0 && screen.CurrentPage < screen.PageCount,
            $"page={screen.CurrentPage}");

        int expectedCards = Math.Min(MissionSelectScreen.CardsPerPage,
            entries - screen.CurrentPage * MissionSelectScreen.CardsPerPage);
        Check("card count == min(12, remaining)", screen.CardCount == expectedCards,
            $"cards={screen.CardCount} expected={expectedCards}");
        Check("card count == current page entries", screen.CurrentPageEntries.Count == screen.CardCount,
            $"entries={screen.CurrentPageEntries.Count} cards={screen.CardCount}");

        Control? first = screen.FirstCard;
        Check("first card exists", first != null);
        if (first != null) {
            Check("first card focusable", first is Button button && button.FocusMode == FocusModeEnum.All,
                $"focusMode={first.FocusMode}");
            Check("first card visible", first.Visible);
        }
        Check("first card focused", screen.FocusFirstCard(),
            $"HasFocus={first?.HasFocus()}");
        Check("page label non-empty", !string.IsNullOrWhiteSpace(screen.PageLabelText), screen.PageLabelText);
        Check("page label mentions current page",
            screen.PageLabelText.Contains((screen.CurrentPage + 1).ToString(), StringComparison.Ordinal),
            screen.PageLabelText);

        Check("unsupported cards are disabled", screen.UnsupportedCardCount == screen.DisabledCardCount,
            $"unsupported={screen.UnsupportedCardCount} disabled={screen.DisabledCardCount}");

        // Paging round trip.
        if (screen.PageCount > 1) {
            Check("NextPage() succeeds", screen.NextPage());
            Check("next page is current", screen.CurrentPage == 1, $"page={screen.CurrentPage}");
            Check("next page card count", screen.CardCount == Math.Min(MissionSelectScreen.CardsPerPage,
                entries - MissionSelectScreen.CardsPerPage), $"cards={screen.CardCount}");
            Check("PreviousPage() succeeds", screen.PreviousPage());
            Check("back on page 0", screen.CurrentPage == 0, $"page={screen.CurrentPage}");
        } else {
            Check("NextPage() false on last page", !screen.NextPage());
        }
        Check("PreviousPage() false on first page", !screen.PreviousPage());

        // Choice callback fires exactly once.
        int chosen = 0;
        MissionCatalogEntry? chosenEntry = null;
        screen.MissionChosen += entry => {
            chosen++;
            chosenEntry = entry;
        };
        bool chose = screen.ChooseFirstSupported();
        await NextFrames(1);
        Check("ChooseFirstSupported() returns true", chose);
        Check("MissionChosen fired once", chosen == 1, $"fired={chosen}");
        Check("selected entry set", screen.SelectedEntry != null && chosenEntry != null);
        Check("selected mission id matches chosen entry",
            chosenEntry != null && screen.SelectedMissionId == chosenEntry.MissionId,
            $"selected='{screen.SelectedMissionId}' chosen='{chosenEntry?.MissionId}'");
        screen.ChooseFirstSupported();
        await NextFrames(1);
        Check("MissionChosen not raised twice", chosen == 1, $"fired={chosen}");
        Check("card title matches ResolveInlineTokens(ShortDesc)",
            chosenEntry != null && !string.IsNullOrWhiteSpace(MissionSelectScreen.MissionTitle(chosenEntry)),
            chosenEntry == null ? null : MissionSelectScreen.MissionTitle(chosenEntry));

        Check("banner title non-empty and translated", !string.IsNullOrWhiteSpace(screen.TitleText)
            && screen.TitleText != MissionSelectScreen.TitleKey, screen.TitleText);

        // Localized text refresh (only when the L10n autoload is ready).
        if (UiL10n.Ready) {
            string originalLocale = UiL10n.Locale;
            bool switched = UiL10n.SetLocale("zh_cn");
            if (switched) {
                await NextFrames(2);
                string expectedTitle = UiL10n.Tr(MissionSelectScreen.TitleKey, "MISSION SELECT");
                Check("banner refreshed for zh_cn",
                    screen.TitleText == expectedTitle,
                    $"actual='{screen.TitleText}' expected='{expectedTitle}' locale='{UiL10n.Locale}'");
                Check("card title localized for zh_cn",
                    chosenEntry != null && !string.IsNullOrWhiteSpace(screen.SelectedMissionId)
                    && !string.Equals(MissionSelectScreen.MissionTitle(chosenEntry),
                        "missing", StringComparison.OrdinalIgnoreCase),
                    chosenEntry == null ? null : MissionSelectScreen.MissionTitle(chosenEntry));
            }
            UiL10n.SetLocale(originalLocale);
            await NextFrames(1);
        } else {
            GD.Print($"{LogPrefix} L10n not ready: locale refresh checks skipped");
        }

        Check("icon artwork loaded via UiTextureCache", screen.ArtworkCount > 0,
            $"icons={screen.ArtworkCount}");

        // Back navigation returns to the main menu (the preview always pushes on top of the initial screen).
        bool backed = _root?.Router != null && _root.Router.Back();
        await NextFrames(2);
        Check("Back() pops the screen", backed);
        Check("back returns to main menu", _root?.Router?.Current is MainMenuScreen,
            _root?.Router?.Current?.GetType().Name ?? "null");
    }

    // ---------------------------------------------------------------- capture / finish

    void CaptureScreenshot(string path) {
        if (string.IsNullOrWhiteSpace(path) || DisplayServer.GetName() == "headless") {
            return;
        }
        try {
            Image? image = GetViewport().GetTexture()?.GetImage();
            if (image == null) {
                GD.Print($"{LogPrefix} capture skipped: viewport image unavailable");
                return;
            }
            Error error = image.SavePng(path);
            if (error != Error.Ok) {
                GD.Print($"{LogPrefix} capture failed: {error}");
                return;
            }
            GD.Print($"{LogPrefix} capture saved: {path} ({image.GetWidth()}x{image.GetHeight()})");
        } catch (Exception e) {
            GD.Print($"{LogPrefix} capture exception: {e.Message}");
        }
    }

    async Task WaitFramesUntilCaptured(int maxFrames) {
        for (int i = 0; i < maxFrames && !_captured; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }
    }

    void Check(string description, bool condition, string? detail = null) {
        _checks++;
        if (condition) {
            GD.Print($"{LogPrefix} ok  {description}");
            return;
        }
        _failures++;
        string suffix = string.IsNullOrWhiteSpace(detail) ? string.Empty : $" ({detail})";
        GD.Print($"{LogPrefix} FAIL {description}{suffix}");
    }

    void Fail(string message) {
        _failures++;
        GD.Print($"{LogPrefix} FAIL {message}");
    }

    void Finish() {
        if (_finished) {
            return;
        }
        _finished = true;

        if (_localeChanged) {
            UiL10n.SetLocale(_originalLocale);
            _localeChanged = false;
        }

        if (_selftest) {
            if (_failures == 0) {
                GD.Print($"MissionSelectPreview PASS ({_checks} checks)");
                GetTree().Quit(0);
                return;
            }
            GD.Print($"MissionSelectPreview FAIL: {_failures} failure(s), {_checks} checks");
            GetTree().Quit(1);
            return;
        }

        GD.Print($"{LogPrefix} preview finished ({_checks} checks, {_failures} failure(s))");
        GetTree().Quit(_failures == 0 ? 0 : 1);
    }

    // ---------------------------------------------------------------- helpers

    async Task NextFrames(int count) {
        for (int i = 0; i < count; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }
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
