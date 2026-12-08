using System;
using System.Collections.Generic;
using BusDriver.Core.I18n;
using BusDriver.Core.Terminal;
using Godot;

namespace BusDriver.UI;

/// <summary>
/// Screen stack for the port's menu/HUD UI (docs/ui-development-plan.md §5). Screens are mounted as
/// children of the <see cref="UiRoot"/> screen layer; <see cref="Show"/> pushes, <see cref="Back"/>
/// pops. Instances are kept alive after being hidden so returning to a screen is cheap, and the
/// router only ever touches the UI layer — it never changes the current scene or the project theme.
/// </summary>
public partial class UiRouter : Node {
    /// <summary>Optional debug-console command name (<c>ui [screen]</c>).</summary>
    public const string ConsoleCommandName = "ui";

    Control? _layer;
    UiMetrics _metrics = new();
    UiTextureCache _textures = new();
    readonly List<UiScreen> _stack = new();
    readonly Dictionary<string, Func<UiScreen>> _factories = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, UiScreen> _live = new(StringComparer.OrdinalIgnoreCase);
    // Keep delegates rooted so Godot/C# do not collect them between calls.
    Func<ConsoleCommandContext, int>? _consoleHandler;
    bool _consoleRegistered;
    IDisposable? _backToken;

    /// <summary>Raised after the visible screen changed (<c>null</c> when the stack became empty).</summary>
    public event Action<UiScreen?>? ScreenChanged;

    /// <summary>Currently visible screen, or <c>null</c>.</summary>
    public UiScreen? Current => _stack.Count > 0 ? _stack[^1] : null;

    /// <summary>Number of screens on the stack.</summary>
    public int StackDepth => _stack.Count;

    /// <summary>Snapshot of the stack (bottom → top).</summary>
    public IReadOnlyList<UiScreen> Stack => _stack;

    /// <summary>Container that hosts the screens (owned by <see cref="UiRoot"/>).</summary>
    public Control? Layer => _layer;

    /// <summary>The metrics snapshot shared with all screens.</summary>
    public UiMetrics Metrics => _metrics;

    /// <summary>The texture/skin cache shared with all screens.</summary>
    public UiTextureCache Textures => _textures;

    /// <summary>True once the <c>ui</c> debug command was registered successfully.</summary>
    public bool IsConsoleRegistered => _consoleRegistered;

    /// <summary>Wires the router to its hosting layer; called once by <see cref="UiRoot"/>.</summary>
    internal void Initialize(Control layer, UiMetrics metrics, UiTextureCache textures) {
        ArgumentNullException.ThrowIfNull(layer);
        _layer = layer;
        _metrics = metrics ?? throw new ArgumentNullException(nameof(metrics));
        _textures = textures ?? throw new ArgumentNullException(nameof(textures));
        _backToken ??= UiBackRouter.Register(this, 10, HandleBackRequest);
    }

    /// <summary>Android system back pops one menu screen (lowest gameplay priority).</summary>
    bool HandleBackRequest() {
        if (_stack.Count == 0) {
            return false;
        }
        Back();
        return true;
    }

    public override void _Notification(int what) {
        if (what == UiBackRouter.GoBackNotification) {
            UiBackRouter.Dispatch();
        }
    }

    public override void _ExitTree() {
        _backToken?.Dispose();
        _backToken = null;
    }

    /// <summary>Registers a lazy factory for a named screen (used by the console command and later menus).</summary>
    public void Register(string screenName, Func<UiScreen> factory) {
        if (string.IsNullOrWhiteSpace(screenName) || factory == null) {
            return;
        }
        _factories[screenName] = factory;
    }

    /// <summary>Pushes <paramref name="screen"/> and makes it the visible screen.</summary>
    public void Show(UiScreen screen) {
        if (screen == null || !IsInstanceValid(screen)) {
            return;
        }
        if (_layer == null || !IsInstanceValid(_layer)) {
            GD.PushWarning($"[ui] UiRouter.Show('{ScreenLabel(screen)}') called before Initialize(); ignored.");
            return;
        }

        UiScreen? previous = Current;
        if (previous != null && !ReferenceEquals(previous, screen)) {
            previous.OnHide();
            previous.Visible = false;
        }

        // Re-showing a screen moves it to the top instead of stacking a duplicate.
        int existing = _stack.IndexOf(screen);
        if (existing >= 0) {
            _stack.RemoveAt(existing);
        }

        screen.Attach(_metrics, this, _textures);
        screen.EnsureBuilt();
        if (screen.GetParent() == null) {
            _layer.AddChild(screen);
        }
        screen.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        screen.Visible = true;
        _layer.MoveChild(screen, -1);
        _stack.Add(screen);

        if (!string.IsNullOrEmpty(screen.ScreenName)) {
            _live[screen.ScreenName] = screen;
        }
        screen.OnShow();
        ScreenChanged?.Invoke(screen);
    }

    /// <summary>Shows a registered screen by name; returns false when no factory is registered.</summary>
    public bool ShowByName(string screenName) {
        if (string.IsNullOrWhiteSpace(screenName)) {
            return false;
        }
        if (_live.TryGetValue(screenName, out UiScreen? live) && IsInstanceValid(live)) {
            Show(live);
            return true;
        }
        if (!_factories.TryGetValue(screenName, out Func<UiScreen>? factory)) {
            return false;
        }
        UiScreen created = factory();
        if (created == null) {
            return false;
        }
        created.Name = string.IsNullOrEmpty(created.Name) ? screenName : created.Name;
        Show(created);
        return true;
    }

    /// <summary>
    /// Pops the top screen and re-shows the one below. Returns <c>false</c> when there is nothing to
    /// go back to (root screen / empty stack), so callers can decide to quit or close a menu instead.
    /// </summary>
    public bool Back() {
        if (_stack.Count <= 1) {
            return false;
        }
        UiScreen top = _stack[^1];
        _stack.RemoveAt(_stack.Count - 1);
        top.OnHide();
        top.Visible = false;

        UiScreen now = _stack[^1];
        now.Visible = true;
        if (_layer != null && IsInstanceValid(_layer)) {
            _layer.MoveChild(now, -1);
        }
        now.OnShow();
        ScreenChanged?.Invoke(now);
        return true;
    }

    /// <summary>Hides and forgets every screen (used when leaving to gameplay/editor).</summary>
    public void Clear() {
        for (int i = _stack.Count - 1; i >= 0; i--) {
            UiScreen screen = _stack[i];
            if (IsInstanceValid(screen)) {
                screen.OnHide();
                screen.Visible = false;
            }
        }
        _stack.Clear();
        ScreenChanged?.Invoke(null);
    }

    /// <summary>Forwards a rebuilt theme to every live screen so they can refresh cached widget metrics.</summary>
    internal void NotifyThemeChanged(Theme theme) {
        foreach (KeyValuePair<string, UiScreen> pair in _live) {
            if (IsInstanceValid(pair.Value) && pair.Value.IsBuilt) {
                pair.Value.OnThemeChanged(theme);
            }
        }
    }

    /// <summary>Forwards a locale change to every live screen so they can re-localise their texts.</summary>
    internal void NotifyLocaleChanged() {
        foreach (KeyValuePair<string, UiScreen> pair in _live) {
            if (IsInstanceValid(pair.Value)) {
                pair.Value.OnLocaleChanged();
            }
        }
    }

    /// <summary>
    /// Registers the <c>ui [screen]</c> debug command when <see cref="DebugConsole"/> is available.
    /// Safe to call repeatedly; failures are warnings, never exceptions.
    /// </summary>
    public void TryRegisterConsoleCommands() {
        if (_consoleRegistered) {
            return;
        }
        try {
            DebugConsole? console = DebugConsole.Instance;
            if (console == null) {
                return; // Autoload not up yet; UiRoot retries next frame.
            }
            _consoleHandler ??= HandleConsoleCommand;
            console.RegisterCommand(ConsoleCommandName, _consoleHandler,
                "List UI screens or switch to one, or list/set the UI locale (port extension).",
                "ui [screen] | ui locale [code]");
            _consoleRegistered = true;
        } catch (Exception e) {
            GD.PushWarning($"[ui] Could not register the '{ConsoleCommandName}' console command: {e.Message}");
        }
    }

    int HandleConsoleCommand(ConsoleCommandContext context) {
        string requested = context.Arg(1).Trim();
        if (requested.Equals("locale", StringComparison.OrdinalIgnoreCase)) {
            return HandleLocaleCommand(context);
        }
        if (string.IsNullOrEmpty(requested)) {
            var names = new List<string>();
            foreach (KeyValuePair<string, UiScreen> pair in _live) {
                names.Add(pair.Key);
            }
            foreach (string name in _factories.Keys) {
                if (!names.Contains(name)) {
                    names.Add(name);
                }
            }
            string current = Current?.ScreenName ?? "(none)";
            context.Session.Log.Add($"ui: current={current} stack={_stack.Count} screens=[{string.Join(", ", names)}]");
            return 0;
        }

        if (ShowByName(requested)) {
            context.Session.Log.Add($"ui: switched to '{Current?.ScreenName ?? requested}'");
            return 0;
        }
        context.Session.Log.Add($"ui: unknown screen '{requested}'", ConsoleLineType.Error);
        return 1;
    }

    /// <summary>
    /// <c>ui locale</c> lists the shipped locales and the active one; <c>ui locale &lt;code&gt;</c>
    /// switches through <see cref="UiL10n.SetLocale"/> (which also persists <c>g_lang</c> and saves
    /// the console config).
    /// </summary>
    int HandleLocaleCommand(ConsoleCommandContext context) {
        L10n? l10n = L10n.Instance;
        if (l10n == null || !l10n.Ready) {
            context.Session.Log.Add("ui: localization is not ready", ConsoleLineType.Error);
            return 1;
        }

        string requested = context.Arg(2).Trim();
        if (string.IsNullOrEmpty(requested)) {
            var entries = new List<string>();
            foreach (string code in l10n.SupportedLocales) {
                string mark = string.Equals(code, l10n.Locale, StringComparison.OrdinalIgnoreCase)
                    ? "*"
                    : string.Empty;
                entries.Add($"{mark}{code}={UiLocales.DisplayName(code)}");
            }
            context.Session.Log.Add($"ui: locale={l10n.Locale} locales=[{string.Join(", ", entries)}]");
            return 0;
        }

        if (!UiL10n.SetLocale(requested)) {
            context.Session.Log.Add($"ui: unknown or unsupported locale '{requested}'",
                ConsoleLineType.Error);
            return 1;
        }
        context.Session.Log.Add($"ui: locale -> {UiL10n.Locale}");
        return 0;
    }

    static string ScreenLabel(UiScreen screen) {
        try {
            return string.IsNullOrEmpty(screen.ScreenName) ? screen.Name : screen.ScreenName;
        } catch (ObjectDisposedException) {
            return "(disposed)";
        }
    }
}
