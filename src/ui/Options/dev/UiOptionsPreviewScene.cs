using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Godot;
using BusDriver.Core.I18n;
using BusDriver.UI.Options;
using BusDriver.UI.Options.Dev;

namespace BusDriver.UI.Dev;

/// <summary>
/// Dev preview + self-test for the M1 options screen (<c>src/ui/Options/OptionsScreen.cs</c>).
///
/// <para>Run it without <c>--headless</c> to look at the screen, or headless to run the checks.</para>
/// <list type="bullet">
/// <item><c>BUSDRIVER_UI_OPTIONS_SELFTEST=1</c> — run the checks, print
/// <c>UiOptionsPreview PASS (N checks)</c> / <c>UiOptionsPreview FAIL: …</c> and exit 0/1.</item>
/// <item><c>BUSDRIVER_UI_OPTIONS_TAB=display|audio|language|controls</c> — tab to show (default
/// <c>display</c>).</item>
/// <item><c>BUSDRIVER_UI_LOCALE=&lt;code&gt;</c> — switch the interface locale before showing the
/// screen (e.g. <c>zh_cn</c>); the check run restores the original locale afterwards.</item>
/// <item><c>BUSDRIVER_UI_CAPTURE=&lt;png&gt;</c> + <c>BUSDRIVER_UI_CAPTURE_FRAMES</c> (default 30) —
/// save a viewport screenshot (needs rendering, i.e. no <c>--headless</c>).</item>
/// </list>
/// </summary>
public partial class UiOptionsPreviewScene : Control {
    public const string SelftestEnv = "BUSDRIVER_UI_OPTIONS_SELFTEST";
    public const string TabEnv = "BUSDRIVER_UI_OPTIONS_TAB";
    public const string LocaleEnv = "BUSDRIVER_UI_LOCALE";
    public const string CaptureEnv = "BUSDRIVER_UI_CAPTURE";
    public const string CaptureFramesEnv = "BUSDRIVER_UI_CAPTURE_FRAMES";
    public const string CaptureScreenEnv = "BUSDRIVER_UI_CAPTURE_SCREEN";
    public const string CaptureLocaleEnv = "BUSDRIVER_UI_CAPTURE_LOCALE";
    public const string AuditEnv = OptionsLayoutAudit.AuditEnv;

    readonly List<string> _failures = new();
    int _checks;
    int _frames;

    UiRoot? _root;
    OptionsScreen? _screen;
    bool _selftest;
    bool _audit;
    int _auditOverflows;
    bool _finished;
    string _capturePath = string.Empty;
    int _captureFrame = 30;
    bool _captured;
    OptionsScreen.OptionsTab _tab = OptionsScreen.OptionsTab.Display;
    string _locale = string.Empty;
    string _originalLocale = string.Empty;

    /// <inheritdoc />
    public override void _Ready() {
        // Classic is the shipped default; this preview always shows the modern options screen.
        System.Environment.SetEnvironmentVariable(BusDriver.UI.UiStyle.Env, BusDriver.UI.UiStyle.Modern);
        ProcessMode = ProcessModeEnum.Always;
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Ignore;

        _selftest = EnvFlag(SelftestEnv);
        _audit = EnvFlag(AuditEnv);
        _capturePath = (System.Environment.GetEnvironmentVariable(CaptureEnv) ?? string.Empty).Trim();
        _captureFrame = ParseInt(System.Environment.GetEnvironmentVariable(CaptureFramesEnv), 30);
        _tab = OptionsScreen.ParseTab(System.Environment.GetEnvironmentVariable(TabEnv));
        _locale = (System.Environment.GetEnvironmentVariable(LocaleEnv) ?? string.Empty).Trim();
        // Shared capture-party overrides: a shot of the options screen can be requested from a generic
        // runner (e.g. BUSDRIVER_UI_CAPTURE_SCREEN=options BUSDRIVER_UI_CAPTURE_LOCALE=zh_cn).
        string captureScreen = (System.Environment.GetEnvironmentVariable(CaptureScreenEnv) ?? string.Empty).Trim();
        if (captureScreen.Length > 0 && !captureScreen.Equals(OptionsScreen.ScreenKey, StringComparison.OrdinalIgnoreCase)) {
            GD.Print($"[ui-options] capture screen '{captureScreen}' is not this scene's screen " +
                     $"('{OptionsScreen.ScreenKey}'); ignoring.");
        }
        string captureLocale = (System.Environment.GetEnvironmentVariable(CaptureLocaleEnv) ?? string.Empty).Trim();
        if (captureLocale.Length > 0) {
            _locale = captureLocale;
        }

        GD.Print($"[ui-options] start selftest={_selftest} headless={DisplayServer.GetName()} " +
                 $"tab={_tab} locale={(_locale.Length == 0 ? "(current)" : _locale)} " +
                 $"capture={(string.IsNullOrEmpty(_capturePath) ? "(none)" : _capturePath)}");

        _root = new UiRoot { Name = "UiRoot" };
        AddChild(_root);

        if (!_selftest && !_audit && string.IsNullOrEmpty(_capturePath)) {
            return; // Interactive mode: show the options screen with no automation.
        }
        _ = RunAsync();
    }

    /// <inheritdoc />
    public override void _Process(double delta) {
        _frames++;
        if (!_captured && !string.IsNullOrEmpty(_capturePath) && _frames >= _captureFrame) {
            CaptureScreenshot();
        }
    }

    async Task RunAsync() {
        try {
            await NextFrames(4);
            if (_root?.Router == null) {
                _failures.Add("UiRoot/router not ready");
                Finish();
                return;
            }

            bool shown = OptionsScreen.ShowOptions(_root.Router);
            _screen = _root.Router.Current as OptionsScreen;
            GD.Print($"[ui-options] show={shown} current={_root.Router.Current?.ScreenName ?? "(none)"} " +
                     $"depth={_root.Router.StackDepth}");

            if (!string.IsNullOrEmpty(_locale)) {
                // Keep the player's locale: the switch persists g_lang, so capture-only runs
                // must put it back before quitting.
                _originalLocale = UiL10n.Locale;
                bool switched = UiL10n.SetLocale(_locale);
                GD.Print($"[ui-options] locale request '{_locale}' accepted={switched} " +
                         $"active={UiL10n.Locale} restore={_originalLocale}");
            }
            if (_screen != null) {
                _screen.SelectTab(_tab);
            }
            await NextFrames(2);

            if (_selftest) {
                await RunChecksAsync(shown);
            }

            if (_audit) {
                RunAudit();
            }

            if (!string.IsNullOrEmpty(_capturePath)) {
                int guard = 0;
                while (!_captured && guard++ < 900) {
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
            GD.PrintErr($"[ui-options] exception: {e}");
            Finish();
        }
    }

    // ---------------------------------------------------------------- checks

    async Task RunChecksAsync(bool shown) {
        UiRouter? router = _root?.Router;
        Check("OptionsScreen.ShowOptions() succeeded", shown);
        Check("options screen is routed and visible",
            _screen != null && router?.Current == _screen && _screen.Visible,
            _screen == null ? "(null)" : $"visible={_screen.Visible}");
        Check("options screen is built", _screen?.IsBuilt == true);
        Check("options screen is stacked above the root screen", router != null && router.StackDepth >= 2,
            router == null ? "(no router)" : $"depth={router.StackDepth}");

        if (_screen == null || _screen.ContentRoot == null) {
            _failures.Add("options content root missing");
            return;
        }

        // Every tab must build a non-empty page.
        foreach (OptionsScreen.OptionsTab tab in new[] { OptionsScreen.OptionsTab.Display, OptionsScreen.OptionsTab.Audio, OptionsScreen.OptionsTab.Language, OptionsScreen.OptionsTab.Controls }) {
            _screen.SelectTab(tab);
            await NextFrames(1);
            int children = _screen.ContentRoot.GetChildCount();
            Check($"tab {tab} builds widgets", children > 0, $"children={children}");
        }

        // Display page specifics: resolution dropdown + sliders + toggles.
        _screen.SelectTab(OptionsScreen.OptionsTab.Display);
        await NextFrames(1);
        Check("display tab has a resolution dropdown", FindFirst<OptionButton>(_screen) != null);
        Check("display tab has a gamma slider", CountAll<HSlider>(_screen) == 1,
            $"sliders={CountAll<HSlider>(_screen)}");
        Check("display tab has toggle buttons", CountAll<Button>(_screen) >= 6,
            $"buttons={CountAll<Button>(_screen)}");

        // Audio page: two volume sliders and two toggles.
        _screen.SelectTab(OptionsScreen.OptionsTab.Audio);
        await NextFrames(1);
        Check("audio tab has 2 volume sliders", CountAll<HSlider>(_screen) == 2,
            $"sliders={CountAll<HSlider>(_screen)}");

        // Language page: one button per supported locale.
        _screen.SelectTab(OptionsScreen.OptionsTab.Language);
        await NextFrames(1);
        int localeButtons = CountPrefixed<Button>(_screen, "Locale_");
        Check("language tab lists every supported locale",
            localeButtons == UiLocales.All.Count, $"buttons={localeButtons} expected={UiLocales.All.Count}");
        Check("language tab marks the active locale",
            FindButton(_screen, "Locale_" + UiL10n.Locale)?.ButtonPressed == true,
            $"active={UiL10n.Locale}");

        // Controls page: at least one read-only row per bound action.
        _screen.SelectTab(OptionsScreen.OptionsTab.Controls);
        await NextFrames(1);
        Check("controls tab shows binding rows", _screen.ContentRoot.GetChildCount() >= 20,
            $"rows={_screen.ContentRoot.GetChildCount()}");

        // UiSettings cvar bridge (read-only smoke: writes are restored immediately).
        Check("UiSettings sees the console cvar store", UiSettings.HasConsole);
        int vsync = UiSettings.GetInt("r_vsync", -1);
        Check("UiSettings reads a cvar", vsync >= 0, $"r_vsync={vsync}");
        bool set = UiSettings.SetInt("r_vsync", vsync == 1 ? 0 : 1);
        int after = UiSettings.GetInt("r_vsync", -1);
        Check("UiSettings writes a cvar", set && after != vsync, $"set={set} value={after}");
        UiSettings.SetInt("r_vsync", vsync);

        float volume = UiSettings.GetFloat("s_music_volume", -1f);
        bool setVolume = UiSettings.SetFloat("s_music_volume", volume > 0.5f ? 0.42f : 0.58f);
        float afterVolume = UiSettings.GetFloat("s_music_volume", -1f);
        Check("UiSettings writes a float cvar", setVolume && Mathf.Abs(afterVolume - volume) > 0.01f,
            $"set={setVolume} value={afterVolume:0.00} before={volume:0.00}");
        UiSettings.SetFloat("s_music_volume", volume);

        // Apply on headless must not throw (window calls are guarded).
        _screen.SelectTab(OptionsScreen.OptionsTab.Display);
        bool applied = _screen.ApplySettings();
        Check("ApplySettings() succeeds on headless", applied, $"status='{_screen.StatusText}'");
        Check("ApplySettings() reports a status", !string.IsNullOrEmpty(_screen.StatusText),
            $"status='{_screen.StatusText}'");

        // Display mode helpers.
        Vector2I parsed = OptionsScreen.ParseMode("1280x720x32x0");
        Check("ParseMode() reads WxH", parsed == new Vector2I(1280, 720), parsed.ToString());
        Check("FormatMode() round-trips", OptionsScreen.FormatMode(parsed) == "1280x720x32x0",
            OptionsScreen.FormatMode(parsed));

        // Locale switch must translate the chrome and rebuild the active page.
        string original = UiL10n.Locale;
        string probe = _locale.Length > 0 && UiLocales.IsSupported(_locale) ? _locale : "zh_cn";
        bool localeOk = UiL10n.SetLocale(probe);
        await NextFrames(1);
        Check($"UiL10n.SetLocale('{probe}')", localeOk && UiL10n.Locale == probe, $"active={UiL10n.Locale}");
        string optionsTitle = UiL10n.Tr("ui_options", "OPTIONS");
        Label? headerTitle = FindLabel(_screen, "Title");
        Check("options title is translated after a locale switch",
            headerTitle != null && headerTitle.Text == optionsTitle &&
            !string.IsNullOrWhiteSpace(optionsTitle) && optionsTitle != "OPTIONS",
            $"label='{headerTitle?.Text}' expected='{optionsTitle}'");
        Check("locale change rebuilt the active page", _screen.ContentRoot.GetChildCount() > 0,
            $"children={_screen.ContentRoot.GetChildCount()}");

        if (!string.IsNullOrEmpty(original)) {
            UiL10n.SetLocale(original);
            await NextFrames(1);
        }
    }

    // ---------------------------------------------------------------- layout audit

    /// <summary>Runs the dev-only overflow audit against the currently shown options page.</summary>
    void RunAudit() {
        if (_screen == null) {
            _failures.Add("options screen missing for layout audit");
            _auditOverflows = 1;
            return;
        }

        Vector2 viewport = GetViewport().GetVisibleRect().Size;
        GD.Print($"[ui-options-audit] viewport={viewport.X:0}x{viewport.Y:0} " +
                 $"tab={_tab} locale={UiL10n.Locale}");

        List<OptionsLayoutAudit.Finding> findings = OptionsLayoutAudit.Run(_screen);
        foreach (OptionsLayoutAudit.Finding finding in findings) {
            GD.Print($"[ui-options-audit] {finding.Kind} :: {finding.Path} :: {finding.Detail}");
        }

        _auditOverflows = findings.Count;
        GD.Print($"UiOptionsAudit {(_auditOverflows == 0 ? "PASS" : "FAIL")} ({_auditOverflows} overflows)");
    }

    // ---------------------------------------------------------------- capture / completion

    /// <summary>Puts the player's locale back after a capture-only run switched it for the screenshot.</summary>
    void RestoreOriginalLocale() {
        if (string.IsNullOrEmpty(_originalLocale) || _originalLocale == UiL10n.Locale) {
            return;
        }
        try {
            bool restored = UiL10n.SetLocale(_originalLocale);
            GD.Print($"[ui-options] locale restored to '{_originalLocale}' switched={restored} " +
                     $"active={UiL10n.Locale}");
        } catch (Exception e) {
            GD.PushWarning($"[ui-options] locale restore failed: {e.Message}");
        }
    }

    void CaptureScreenshot() {
        try {
            Texture2D? texture = GetViewport().GetTexture();
            Image? image = texture?.GetImage();
            if (image == null || image.IsEmpty()) {
                GD.PushWarning("[ui-options] capture: viewport image is empty (headless run?).");
                _captured = true;
                return;
            }
            Error error = image.SavePng(_capturePath);
            if (error == Error.Ok) {
                _captured = true;
                GD.Print($"[ui-options] capture saved: {_capturePath} " +
                         $"({image.GetWidth()}x{image.GetHeight()})");
            } else {
                GD.PushWarning($"[ui-options] capture failed: {error} ({_capturePath})");
            }
        } catch (Exception e) {
            GD.PushWarning($"[ui-options] capture threw: {e.Message}");
        }
    }

    void Finish() {
        if (_finished) {
            return;
        }
        _finished = true;

        if (_audit && !_selftest) {
            RestoreOriginalLocale();
            bool captured = string.IsNullOrEmpty(_capturePath) || _captured;
            GetTree().Quit(_auditOverflows == 0 && captured ? 0 : 1);
            return;
        }

        if (!_selftest) {
            RestoreOriginalLocale();
            GD.Print("[ui-options] capture-only run finished.");
            GetTree().Quit(0);
            return;
        }

        if (_failures.Count == 0) {
            GD.Print($"UiOptionsPreview PASS ({_checks} checks)");
            GetTree().Quit(0);
            return;
        }
        foreach (string failure in _failures) {
            GD.PrintErr($"[ui-options] FAILED: {failure}");
        }
        GD.Print($"UiOptionsPreview FAIL: {_failures.Count} failure(s), {_checks} checks — {_failures[0]}");
        GetTree().Quit(1);
    }

    // ---------------------------------------------------------------- helpers

    void Check(string description, bool condition, string detail = "") {
        _checks++;
        string suffix = string.IsNullOrEmpty(detail) ? string.Empty : $" ({detail})";
        if (condition) {
            GD.Print($"[ui-options] ok   {description}{suffix}");
        } else {
            _failures.Add(description + suffix);
            GD.Print($"[ui-options] FAIL {description}{suffix}");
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

    static int CountAll<T>(Node node) where T : Node {
        int count = node is T ? 1 : 0;
        foreach (Node child in node.GetChildren()) {
            count += CountAll<T>(child);
        }
        return count;
    }

    static int CountPrefixed<T>(Node node, string prefix) where T : Node {
        int count = node is T && node.Name.ToString().StartsWith(prefix, StringComparison.Ordinal) ? 1 : 0;
        foreach (Node child in node.GetChildren()) {
            count += CountPrefixed<T>(child, prefix);
        }
        return count;
    }

    static Button? FindButton(Node node, string name) {
        if (node is Button button && button.Name.ToString() == name) {
            return button;
        }
        foreach (Node child in node.GetChildren()) {
            Button? found = FindButton(child, name);
            if (found != null) {
                return found;
            }
        }
        return null;
    }

    static Label? FindLabel(Node node, string name) {
        if (node is Label label && label.Name.ToString() == name) {
            return label;
        }
        foreach (Node child in node.GetChildren()) {
            Label? found = FindLabel(child, name);
            if (found != null) {
                return found;
            }
        }
        return null;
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
