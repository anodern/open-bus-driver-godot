using System;
using System.Collections.Generic;
using BusDriver.ConsoleHosts;
using BusDriver.ConsoleUI;
using BusDriver.Core;
using BusDriver.Core.Terminal;
using Godot;

namespace BusDriver;

/// <summary>
/// Godot autoload that owns the ported Prism3D debug console (original: <c>g_console</c> cvar +
/// <c>grave</c> binding → <c>ui t console:system_02</c>, see
/// <c>docs/debug-console-exe-recon.md</c> / <c>docs/debug-console.md</c>).
///
/// <para><b>Lifecycle.</b> On <c>_Ready</c> it creates a <see cref="ConsoleHostAdapter"/>, loads the
/// user console data (<c>/home/config.cfg</c>, <c>.history.sii</c>, <c>controls.def</c>), executes
/// <c>autoexec.cfg</c>, registers the vehicle command module and builds the panel/minibar. The panel
/// is <b>pre-created and hidden</b> when <c>g_console != 0</c>, and the <c>console:system_02</c> /
/// <c>minicon:system_03</c> windows are registered with the core <see cref="ConsoleWindows"/> registry
/// so <c>ui t console:system_02</c> toggles exactly like the original. With <c>g_console = 0</c> the
/// window does not exist and <see cref="Toggle"/> prints the original
/// <c>[ui] (t) console:system_02 could not be created/found</c> line instead of opening.</para>
///
/// <para><b>Input.</b> The <c>console_toggle</c> input action (grave) toggles the panel. While the
/// console is open the panel owns text input and the global <see cref="ConsoleInputLock"/> is held so
/// the vehicle ignores keys; while it is closed this autoload dispatches the user command/impulse
/// bindings from <c>controls.def</c>. <c>_ExitTree</c> / window-close requests save config, history
/// and bindings and release the lock.</para>
///
/// <para><b>Environment.</b> <c>BUSDRIVER_CONSOLE=1/0</c> forces the startup gate, <c>=0</c> also
/// disables the dev-scene / exported-build auto-enable; <c>BUSDRIVER_CONSOLE_OPEN=1</c> opens after
/// startup; <c>BUSDRIVER_CONSOLE_HOME</c> overrides the user data directory (original <c>/home</c>).
/// Dev scenes (<c>res://scenes/dev/…</c>) and exported builds (<c>OS.HasFeature("template")</c>)
/// enable <c>g_console</c> in memory by default, but the panel starts hidden — the grave key opens it.
/// A real scene launched from the editor keeps the original <c>g_console=0</c> default /
/// <c>config.cfg</c> value.</para>
/// </summary>
public partial class DebugConsole : CanvasLayer {
    public const int PanelLayer = 100;
    public const string ConsoleMissingText = "[ui] (t) console:system_02 could not be created/found";
    const string ConsoleWindowName = "console";
    const string ConsoleWindowClass = "system_02";
    const string MiniBarWindowName = "minicon";
    const string MiniBarWindowClass = "system_03";

    /// <summary>The running autoload singleton (null before <c>_EnterTree</c> / after <c>_ExitTree</c>).</summary>
    public static DebugConsole? Instance { get; private set; }

    /// <summary>Console state aggregate owned by this autoload.</summary>
    public ConsoleSession Session { get; private set; } = null!;

    /// <summary>Active vehicle provider registered by a drivable dev scene (null when none).</summary>
    public IVehicleConsoleHost? VehicleHost { get; private set; }

    /// <summary>Active world provider registered by a scene (null when none).</summary>
    public IWorldConsoleHost? WorldHost { get; private set; }

    /// <summary>Active route/mission provider registered by a drivable route scene (null when none).</summary>
    public IRouteConsoleHost? RouteHost { get; private set; }

    /// <summary>Active map-editor provider registered by the editor scene (null when none).</summary>
    public IMapEditorConsoleHost? MapEditorHost { get; private set; }

    /// <summary>True while the full console panel is visible.</summary>
    public bool IsOpen { get; private set; }

    /// <summary>True while the console owns the keyboard (mirrors <see cref="ConsoleInputLock.Active"/>).</summary>
    public bool InputLocked { get; private set; }

    /// <summary>True while the g_minicon strip is visible (exposed for the self-test scene).</summary>
    public bool MiniBarVisible =>
        _miniBar != null && GodotObject.IsInstanceValid(_miniBar) && _miniBar.Visible;

    /// <summary>True once the <c>console:system_02</c>/<c>minicon:system_03</c> windows are registered.</summary>
    public bool ConsoleWindowCreated => _consoleWindowCreated;

    /// <summary>The console panel control (null when UI construction failed).</summary>
    public ConsolePanel? Panel => _panel;

    ConsoleHostAdapter? _adapter;
    ConsoleUserBindings? _userBindings;
    ConsolePanel? _panel;
    ConsoleMiniBar? _miniBar;
    ConsolePanelWindow? _consoleWindow;
    MiniBarWindow? _miniBarWindow;
    bool _uiBuilt;
    bool _consoleWindowCreated;
    bool _saveDone;
    bool? _envConsole;

    // ------------------------------------------------------------------ lifecycle

    public override void _EnterTree() {
        Instance = this;
        Layer = PanelLayer;
        ProcessMode = ProcessModeEnum.Always;
    }

    public override void _Ready() {
        Instance = this;
        Layer = PanelLayer;
        ProcessMode = ProcessModeEnum.Always;
        try {
            Initialize();
        } catch (Exception e) {
            GD.PushError($"[console] initialization failed: {e}");
        }
        // The main scene is not the current scene yet during autoload _Ready; the dev-scene
        // auto-enable and BUSDRIVER_CONSOLE_OPEN must run after it is available.
        CallDeferred(nameof(ApplyDeferredStartup));
    }

    void Initialize() {
        string? homeOverride = System.Environment.GetEnvironmentVariable("BUSDRIVER_CONSOLE_HOME");
        string dataDirectory = string.IsNullOrWhiteSpace(homeOverride)
            ? GamePaths.DataPath
            : homeOverride.Trim();

        _adapter = new ConsoleHostAdapter(this);
        Session = new ConsoleSession(_adapter);
        Session.Load(dataDirectory, GamePaths.BasePath);

        _envConsole = ParseToggle(System.Environment.GetEnvironmentVariable("BUSDRIVER_CONSOLE"));
        ApplyConsoleEnvOverride();

        _userBindings = new ConsoleUserBindings(Session);
        Session.InputBindings = _userBindings;
        Session.Register(new VehicleConsoleCommands());
        Session.Register(new RouteConsoleCommands());
        Session.Register(new MapEditorConsoleCommands());

        // Original order: /autoexec.cfg runs before the console window is created (recon §4.5/§5.4).
        Session.ExecuteAutoExec();

        // Global fallback for `edit` outside the editor scene: the console is an autoload, but the editor
        // state lives in a scene, so the command switches to that scene (map argument carried across).
        MapEditorLauncherBridge.Current = new MapEditorSceneLauncher(this);

        BuildUi();

        Session.Cvars.Changed += OnCvarChanged;
        if (IsConsoleEnabled()) {
            EnsureConsoleWindow();
        }
        UpdateMiniBarVisibility();
    }

    void ApplyDeferredStartup() {
        if (Session == null) {
            return;
        }

        bool exportedBuild = OS.HasFeature("template");

        // Dev scenes default to g_console=1 (user decision): they are meant for debugging. Exported
        // builds also default to 1 so the grave key can open the panel, but the window stays hidden
        // until the player asks for it. A real scene launched from the editor keeps the original
        // g_console=0 default. BUSDRIVER_CONSOLE=0 disables all of this.
        if (_envConsole != false && Session.Cvars.GetInt("g_console") == 0 && (IsDevScene() || exportedBuild)) {
            Session.Cvars.SetString("g_console", "1", out string error);
            if (string.IsNullOrEmpty(error)) {
                string line = exportedBuild
                    ? "[console] g_console=1 (exported build)"
                    : "[console] g_console=1 (dev scene)";
                Session.Log.Add(line);
                GD.Print(line);
            }
        }

        bool? openOverride = ParseToggle(System.Environment.GetEnvironmentVariable("BUSDRIVER_CONSOLE_OPEN"));
        if (openOverride == true) {
            Open();
        }
        UpdateMiniBarVisibility();
    }

    public override void _Notification(int what) {
        if (what == NotificationWMCloseRequest) {
            SaveSession();
        }
    }

    public override void _ExitTree() {
        SaveSession();
        ConsoleInputLock.Release();
        InputLocked = false;
        if (Session != null) {
            Session.Cvars.Changed -= OnCvarChanged;
        }
        if (ReferenceEquals(Instance, this)) {
            Instance = null;
        }
    }

    void SaveSession() {
        if (_saveDone || Session == null) {
            return;
        }
        _saveDone = true;
        try {
            Session.SaveAll();
        } catch (Exception e) {
            GD.PushWarning($"[console] failed to save console state: {e.Message}");
        }
    }

    // ------------------------------------------------------------------ public API

    /// <summary>Opens the console; when <c>g_console = 0</c> it logs the original failure text.</summary>
    public void Open() {
        if (OpenInternal(out string message)) {
            return;
        }
        Session?.Log.Add(message, ConsoleLineType.Error);
        GD.Print(message);
    }

    /// <summary>Closes the console and releases the input lock (no-op when already closed).</summary>
    public void Close() {
        if (!IsOpen) {
            SetInputLock(false);
            UpdateMiniBarVisibility();
            return;
        }
        IsOpen = false;
        SetInputLock(false);
        _panel?.SetOpen(false);
        Session?.History.ResetCursor();
        UpdateMiniBarVisibility();
    }

    /// <summary>Grave/`console_toggle` semantics: show when hidden, hide when shown.</summary>
    public void Toggle() {
        if (IsOpen) {
            Close();
        } else {
            Open();
        }
    }

    /// <summary>Writes one line to the console log (does not print when the console is closed).</summary>
    public void Log(string text) => Session?.Log.Add(text);

    /// <summary>Executes one console line programmatically (privileged, like the input line).</summary>
    public int Execute(string line) =>
        Session?.Execute(line, ConsoleSource.Programmatic) ?? -3;

    /// <summary>Registers a runtime extension command (port extension, first-registration wins).</summary>
    public void RegisterCommand(string name, Func<ConsoleCommandContext, int> handler, string help = "",
        string usage = "", bool privileged = false) {
        if (Session == null || handler == null || string.IsNullOrWhiteSpace(name)) {
            return;
        }
        ConsoleCommandHandler delegateHandler = context => handler(context);
        Session.Commands.Register(new ConsoleCommandDefinition(name, delegateHandler) {
            Help = help,
            Usage = usage,
            Privileged = privileged,
            PortExtension = true,
        });
    }

    /// <summary>Registers a batch command module.</summary>
    public void RegisterModule(IConsoleCommandModule module) => Session?.Register(module);

    /// <summary>Registers the scene's vehicle provider (last registration wins).</summary>
    public void RegisterVehicleHost(IVehicleConsoleHost host) {
        if (host == null) {
            return;
        }
        VehicleHost = host;
        ConsoleHostRegistry.VehicleHost = host;
    }

    /// <summary>Unregisters the vehicle provider; with null clears the active host.</summary>
    public void UnregisterVehicleHost(IVehicleConsoleHost? host = null) {
        if (host != null && !ReferenceEquals(VehicleHost, host) &&
            !ReferenceEquals(ConsoleHostRegistry.VehicleHost, host)) {
            return;
        }
        VehicleHost = null;
        ConsoleHostRegistry.VehicleHost = null;
    }

    /// <summary>Registers the scene's world provider (last registration wins).</summary>
    public void RegisterWorldHost(IWorldConsoleHost host) {
        if (host == null) {
            return;
        }
        WorldHost = host;
        ConsoleHostRegistry.WorldHost = host;
        if (_adapter != null) {
            _adapter.WorldHost = host;
        }
    }

    /// <summary>Unregisters the world provider; with null clears the active host.</summary>
    public void UnregisterWorldHost(IWorldConsoleHost? host = null) {
        if (host != null && !ReferenceEquals(WorldHost, host) &&
            !ReferenceEquals(ConsoleHostRegistry.WorldHost, host)) {
            return;
        }
        WorldHost = null;
        ConsoleHostRegistry.WorldHost = null;
        if (_adapter != null &&
            (host == null || ReferenceEquals(_adapter.WorldHost, host))) {
            _adapter.WorldHost = null;
        }
    }

    /// <summary>Registers the scene's route/mission provider (last registration wins).</summary>
    public void RegisterRouteHost(IRouteConsoleHost host) {
        if (host == null) {
            return;
        }
        RouteHost = host;
        ConsoleHostRegistry.RouteHost = host;
    }

    /// <summary>Unregisters the route provider; with null clears the active host.</summary>
    public void UnregisterRouteHost(IRouteConsoleHost? host = null) {
        if (host != null && !ReferenceEquals(RouteHost, host) &&
            !ReferenceEquals(ConsoleHostRegistry.RouteHost, host)) {
            return;
        }
        RouteHost = null;
        ConsoleHostRegistry.RouteHost = null;
    }

    /// <summary>
    /// Registers the scene's map-editor provider (last registration wins). The <c>edit</c> command and
    /// the port-extension <c>editor</c> command module reach it through
    /// <see cref="MapEditorConsoleBridge"/>, so no Godot type leaks into <c>src/core/console</c>.
    /// </summary>
    public void RegisterMapEditorHost(IMapEditorConsoleHost host) {
        if (host == null) {
            return;
        }
        MapEditorHost = host;
        MapEditorConsoleBridge.Current = host;
    }

    /// <summary>Unregisters the map-editor provider; with null clears the active host.</summary>
    public void UnregisterMapEditorHost(IMapEditorConsoleHost? host = null) {
        if (host != null && !ReferenceEquals(MapEditorHost, host) &&
            !ReferenceEquals(MapEditorConsoleBridge.Current, host)) {
            return;
        }
        MapEditorHost = null;
        if (host == null || ReferenceEquals(MapEditorConsoleBridge.Current, host)) {
            MapEditorConsoleBridge.Current = null;
        }
    }

    /// <summary>
    /// Rebuilds font/background resources and layout (called by <c>g_ui_recache</c> through the host
    /// adapter). Safe before/during initialization and in headless mode.
    /// </summary>
    public void RebuildUi() {
        if (Session == null) {
            return;
        }
        try {
            _panel?.Rebuild();
            _miniBar?.Rebuild();
            if (EnsureConsoleWindow()) {
                _panel?.Relayout();
                _miniBar?.Relayout();
            }
        } catch (Exception e) {
            GD.PushWarning($"[console] UI rebuild failed: {e.Message}");
        }
    }

    /// <summary>True when the current cvar value allows the console window to exist.</summary>
    public bool IsConsoleEnabled() => Session != null && Session.Cvars.GetInt("g_console") != 0;

    /// <summary>Shows/hides the g_minicon strip explicitly (used by the minicon window adapter).</summary>
    public void SetMiniBarVisible(bool visible) {
        if (_miniBar == null) {
            return;
        }
        _miniBar.Visible = visible && _consoleWindowCreated;
    }

    // ------------------------------------------------------------------ input

    public override void _Input(InputEvent @event) {
        if (Session == null) {
            return;
        }
        // A full-screen modal (vehicle selection) owns the keyboard: do not let backtick open a second
        // input surface behind it. The modal closes itself with Esc/its own buttons.
        if (ConsoleModalLock.Held) {
            return;
        }

        if (@event.IsActionPressed("console_toggle")) {
            Toggle();
            MarkInputHandled();
            return;
        }

        if (IsOpen) {
            // While the panel is open the LineEdit owns text input; only handle close as a safety net
            // when focus was lost (the input line handles Escape itself).
            if (@event.IsActionPressed("console_close") && _panel != null && !_panel.InputHasFocus) {
                Close();
                MarkInputHandled();
            }
            return;
        }

        if (_userBindings != null && _userBindings.HandleEvent(@event)) {
            MarkInputHandled();
        }
    }

    void MarkInputHandled() {
        Viewport? viewport = GetViewport();
        viewport?.SetInputAsHandled();
    }

    // ------------------------------------------------------------------ internals

    void SetInputLock(bool active) {
        InputLocked = active;
        ConsoleInputLock.Active = active;
        if (!active) {
            ConsoleInputLock.Release();
        }
    }

    bool OpenInternal(out string message) {
        message = "";
        if (Session == null) {
            message = ConsoleMissingText;
            return false;
        }
        if (!IsConsoleEnabled() || !EnsureConsoleWindow()) {
            message = ConsoleMissingText;
            return false;
        }
        if (IsOpen) {
            return true;
        }
        IsOpen = true;
        SetInputLock(true);
        _panel?.SetOpen(true);
        UpdateMiniBarVisibility();
        return true;
    }

    bool EnsureConsoleWindow() {
        if (_consoleWindowCreated) {
            return true;
        }
        if (Session == null || !IsConsoleEnabled()) {
            return false;
        }
        if (_panel == null) {
            BuildUi();
        }
        if (_panel == null) {
            return false;
        }
        _consoleWindow = new ConsolePanelWindow(this);
        _miniBarWindow = new MiniBarWindow(this);
        Session.Windows.Add(_consoleWindow);
        Session.Windows.Add(_miniBarWindow);
        _consoleWindowCreated = true;
        return true;
    }

    void BuildUi() {
        if (_uiBuilt) {
            return;
        }
        try {
            _panel = new ConsolePanel {
                Name = "ConsolePanel",
                Session = Session,
                Console = this,
                Visible = false,
            };
            AddChild(_panel);

            _miniBar = new ConsoleMiniBar {
                Name = "ConsoleMiniBar",
                Session = Session,
                Visible = false,
            };
            AddChild(_miniBar);

            _uiBuilt = true;
        } catch (Exception e) {
            GD.PushWarning($"[console] UI construction failed: {e.Message}");
            _panel = null;
            _miniBar = null;
            _uiBuilt = false;
        }
    }

    void UpdateMiniBarVisibility() {
        if (_miniBar == null) {
            return;
        }
        bool visible = Session != null &&
                       _consoleWindowCreated &&
                       !IsOpen &&
                       Session.Cvars.GetInt("g_minicon") != 0;
        _miniBar.Visible = visible;
    }

    void OnCvarChanged(ConsoleCvar cvar) {
        if (cvar == null) {
            return;
        }
        switch (cvar.Name) {
            case "g_console":
                if (cvar.AsInt() != 0) {
                    EnsureConsoleWindow();
                } else if (IsOpen) {
                    Close();
                }
                UpdateMiniBarVisibility();
                break;
            case "g_minicon":
                UpdateMiniBarVisibility();
                break;
        }
    }

    void ApplyConsoleEnvOverride() {
        if (_envConsole == null || Session == null) {
            return;
        }
        Session.Cvars.SetString("g_console", _envConsole == true ? "1" : "0", out string error);
        if (!string.IsNullOrEmpty(error)) {
            GD.PushWarning($"[console] BUSDRIVER_CONSOLE override failed: {error}");
        }
        // Forced gate values are runtime-only: SetString does not mark the session dirty, so
        // config.cfg is only rewritten when a command explicitly changes a saved cvar.
    }

    bool IsDevScene() {
        SceneTree? tree = GetTree();
        string path = tree?.CurrentScene?.SceneFilePath ?? "";
        if (path.Length == 0) {
            return false;
        }
        return path.StartsWith("res://scenes/dev/", StringComparison.OrdinalIgnoreCase) ||
               path.Contains("/dev/", StringComparison.OrdinalIgnoreCase);
    }

    static bool? ParseToggle(string? value) {
        if (string.IsNullOrWhiteSpace(value)) {
            return null;
        }
        return value.Trim().ToLowerInvariant() switch {
            "1" or "true" or "yes" or "on" => true,
            "0" or "false" or "no" or "off" => false,
            _ => null,
        };
    }

    // ------------------------------------------------------------------ console window adapters

    sealed class ConsolePanelWindow : IConsoleWindow {
        readonly DebugConsole _console;

        public ConsolePanelWindow(DebugConsole console) => _console = console;

        public string Name => ConsoleWindowName;
        public string ClassName => ConsoleWindowClass;
        public bool Exists => _console._consoleWindowCreated && _console._panel != null;
        public bool Visible => _console.IsOpen;

        public bool Create(string uiScript, out string message) {
            if (!_console.IsConsoleEnabled()) {
                message = ConsoleMissingText;
                return false;
            }
            _console.EnsureConsoleWindow();
            message = "";
            return Exists;
        }

        public bool Show(out string message) {
            if (_console.OpenInternal(out message)) {
                message = "";
                return true;
            }
            return false;
        }

        public bool Hide(out string message) {
            _console.Close();
            message = "";
            return true;
        }

        public bool Command(string component, IReadOnlyList<string> arguments, out string message) {
            ConsoleSession? session = _console.Session;
            if (session == null) {
                message = $"[ui] (c) {ConsoleWindowName}:{ConsoleWindowClass} does not exist";
                return false;
            }
            string name = (component ?? "").Trim().ToLowerInvariant();
            string first = arguments.Count > 0 ? arguments[0] : "";
            switch (name) {
                case "logview": {
                    ConsoleLogView? view = _console._panel?.LogView;
                    if (view == null) {
                        message = $"[ui] (c) {ConsoleWindowName}:{ConsoleWindowClass} has no logview";
                        return false;
                    }
                    switch (first.ToLowerInvariant()) {
                        case "":
                        case "reset":
                            view.ResetScroll();
                            message = "";
                            return true;
                        case "clear":
                            session.Log.Clear();
                            message = "";
                            return true;
                        case "up":
                            view.ScrollRows(arguments.Count > 1 && int.TryParse(arguments[1], out int up) ? up : 2);
                            message = "";
                            return true;
                        case "down":
                            view.ScrollRows(arguments.Count > 1 && int.TryParse(arguments[1], out int down) ? -down : -2);
                            message = "";
                            return true;
                        case "page":
                            view.ScrollPage(arguments.Count > 1 && int.TryParse(arguments[1], out int page) ? page : 1);
                            message = "";
                            return true;
                    }
                    message = $"[ui] (c) logview: unknown command '{first}'";
                    return false;
                }
                case "historyline": {
                    ConsoleInputLine? input = _console._panel?.InputLine;
                    if (input == null) {
                        message = $"[ui] (c) {ConsoleWindowName}:{ConsoleWindowClass} has no historyline";
                        return false;
                    }
                    switch (first.ToLowerInvariant()) {
                        case "":
                            message = "";
                            return true;
                        case "clear":
                            input.Text = "";
                            input.CaretColumn = 0;
                            message = "";
                            return true;
                        case "focus":
                            input.GrabFocus();
                            message = "";
                            return true;
                    }
                    message = $"[ui] (c) historyline: unknown command '{first}'";
                    return false;
                }
                case "version":
                    message = "";
                    return true;
                case "consolehdl":
                case "":
                    message = "";
                    return true;
                default:
                    message = $"[ui] (c) {ConsoleWindowName}:{ConsoleWindowClass}: " +
                              $"unknown component '{component}'";
                    return false;
            }
        }
    }

    sealed class MiniBarWindow : IConsoleWindow {
        readonly DebugConsole _console;

        public MiniBarWindow(DebugConsole console) => _console = console;

        public string Name => MiniBarWindowName;
        public string ClassName => MiniBarWindowClass;
        public bool Exists => _console._consoleWindowCreated && _console._miniBar != null;
        public bool Visible => _console.MiniBarVisible;

        public bool Create(string uiScript, out string message) {
            if (!_console._consoleWindowCreated) {
                // The original creates the minicon from the console window's show callback; without
                // the console window object (g_console = 0) it cannot exist.
                message = $"[ui] (i) {MiniBarWindowName}:{MiniBarWindowClass} could not be created/found";
                return false;
            }
            message = "";
            return true;
        }

        public bool Show(out string message) {
            if (!_console._consoleWindowCreated) {
                message = $"[ui] (s) {MiniBarWindowName}:{MiniBarWindowClass} could not be created/found";
                return false;
            }
            _console.SetMiniBarVisible(true);
            message = "";
            return true;
        }

        public bool Hide(out string message) {
            _console.SetMiniBarVisible(false);
            message = "";
            return true;
        }

        public bool Command(string component, IReadOnlyList<string> arguments, out string message) {
            message = $"[ui] (c) {MiniBarWindowName}:{MiniBarWindowClass}: component commands are not supported";
            return false;
        }
    }
}
