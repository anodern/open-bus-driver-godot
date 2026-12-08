using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using BusDriver.ConsoleHosts;
using BusDriver.Core;
using BusDriver.Core.fs;
using BusDriver.Core.Vehicle.Catalog;
using BusDriver.Vehicle.Catalog;
using Godot;

namespace BusDriver.UI.VehicleSelect;

/// <summary>
/// Modal vehicle-selection window: searchable/filterable catalog on the left, static preview and the
/// overview/powertrain/source detail pages on the right, and the use/close transaction in the footer.
///
/// <para><b>Lifecycle.</b> Mounted on <c>SceneTree.Root</c> (gameplay scenes do not host UiRoot). Opening
/// records the previous pause state, pauses the tree, saves/restores the mouse mode and takes
/// <see cref="ConsoleModalLock"/> + <see cref="ConsoleInputLock"/>; closing restores all of them. The
/// overlay processes with <see cref="Node.ProcessModeEnum.Always"/> so it keeps working while paused,
/// and the debug console/pause menu yield their keys while the guard is held.</para>
///
/// <para><b>Switching.</b> "Use vehicle" is the only primary action. It reuses the host's
/// <see cref="IVehicleConsoleHost.SwitchVehicle"/> (the same spawn/placement path as the console
/// command), disables duplicate submits, keeps the old vehicle on failure and closes only after a
/// successful switch. The current vehicle row/button are clearly non-actionable.</para>
/// </summary>
public sealed partial class VehicleSelectionOverlay : CanvasLayer {
    /// <summary>Canvas layer above the pause (130), result (140) and high-score (150) overlays.</summary>
    public const int OverlayLayer = 160;

    /// <summary>Live overlay instance (null before <see cref="Ensure"/> / after the tree exits).</summary>
    public static VehicleSelectionOverlay? Instance { get; private set; }

    readonly UiMetrics _metrics = new();
    readonly Dictionary<string, RowWidgets> _rows = new(StringComparer.OrdinalIgnoreCase);

    VehicleCatalogService _catalog = VehicleCatalogService.Shared;
    VehiclePreviewController? _preview;
    IVehicleConsoleHost? _host;
    IReadOnlyList<VehicleCatalogEntry> _entries = Array.Empty<VehicleCatalogEntry>();
    List<VehicleCatalogEntry> _visible = new();
    VehicleDetailsSnapshot? _details;

    string _currentId = "";
    string _selectedId = "";
    VehicleDetailTab _tab = VehicleDetailTab.Overview;
    bool _isOpen;
    bool _switching;
    bool _suspendListRefresh;
    bool _built;
    IDisposable? _backToken;
    bool _wasPausedBefore;
    bool _localeSubscribed;
    Input.MouseModeEnum _savedMouseMode = Input.MouseModeEnum.Visible;

    Control? _root;
    Panel? _panel;
    VBoxContainer? _body;
    LineEdit? _search;
    OptionButton? _sourceFilter;
    OptionButton? _powerFilter;
    Label? _titleLabel;
    Label? _currentLabel;
    Label? _countLabel;
    Label? _hintLabel;
    Label? _statusLabel;
    Label? _previewLabel;
    Label? _previewCaption;
    Label? _detailsTitle;
    TextureRect? _previewTexture;
    VBoxContainer? _listBox;
    VBoxContainer? _detailBox;
    ScrollContainer? _listScroll;
    ScrollContainer? _detailScroll;
    Button? _useButton;
    Button? _closeButton;
    Button? _titleCloseButton;
    Button? _overviewTab;
    Button? _powertrainTab;
    Button? _sourceTab;
    readonly Button?[] _tabs = new Button?[3];

    sealed class RowWidgets {
        public PanelContainer Row = null!;
        public Label Name = null!;
        public Label Meta = null!;
        public Button Hit = null!;
    }

    /// <summary>True while the window is visible.</summary>
    public bool IsOpen => _isOpen && _root?.Visible == true;

    /// <summary>True while a switch is in flight (duplicate submits are disabled).</summary>
    public bool IsSwitching => _switching;

    /// <summary>Selected catalog entry, or null.</summary>
    public VehicleCatalogEntry? SelectedEntry {
        get {
            foreach (VehicleCatalogEntry entry in _entries) {
                if (string.Equals(entry.Id, _selectedId, StringComparison.OrdinalIgnoreCase)) {
                    return entry;
                }
            }
            return null;
        }
    }

    /// <summary>Visible (filtered) entries, exposed for the self-test.</summary>
    public IReadOnlyList<VehicleCatalogEntry> VisibleEntries => _visible;

    /// <summary>Current detail snapshot, exposed for the self-test.</summary>
    public VehicleDetailsSnapshot? Details => _details;

    /// <summary>Current detail tab.</summary>
    public VehicleDetailTab ActiveTab => _tab;

    /// <summary>Search box (exposed for the self-test).</summary>
    public LineEdit? SearchBox => _search;

    /// <summary>Use button (exposed for the self-test).</summary>
    public Button? UseButton => _useButton;

    /// <summary>Close button (exposed for the self-test).</summary>
    public Button? CloseButton => _closeButton;

    /// <summary>Footer status text (exposed for the self-test).</summary>
    public string StatusText => _statusLabel?.Text ?? "";

    /// <summary>Preview controller (exposed for the self-test).</summary>
    public VehiclePreviewController? Preview => _preview;

    /// <summary>Responsive metrics.</summary>
    public UiMetrics Metrics => _metrics;

    // ---------------------------------------------------------------- static entry points

    /// <summary>Returns the live overlay, creating/mounting one under <c>SceneTree.Root</c> when needed.</summary>
    public static VehicleSelectionOverlay? Ensure(SceneTree tree) {
        if (Instance != null && GodotObject.IsInstanceValid(Instance)) {
            return Instance;
        }
        if (tree?.Root == null) {
            GD.PushWarning("[ui-vehicle] VehicleSelectionOverlay.Ensure() called without a scene tree.");
            return null;
        }
        var overlay = new VehicleSelectionOverlay {
            Name = "VehicleSelectionOverlay",
            Layer = OverlayLayer,
            ProcessMode = ProcessModeEnum.Always,
        };
        tree.Root.AddChild(overlay);
        return Instance;
    }

    // ---------------------------------------------------------------- lifecycle

    public override void _Ready() {
        Instance = this;
        Layer = OverlayLayer;
        ProcessMode = ProcessModeEnum.Always;
        _metrics.Update(CurrentViewportSize());
        BuildUi();
        _metrics.Changed += OnMetricsChanged;
        try {
            Viewport? viewport = GetViewport();
            if (viewport != null) {
                viewport.SizeChanged += OnViewportSizeChanged;
            }
        } catch (ObjectDisposedException) {
            // Headless early boot: the design baseline is used.
        }
        if (UiL10n.Ready) {
            try {
                UiL10n.AddListener(OnLocaleChanged);
                _localeSubscribed = true;
            } catch (Exception e) {
                GD.PushWarning($"[ui-vehicle] could not subscribe to LocaleChanged: {e.Message}");
            }
        }
        _backToken = UiBackRouter.Register(this, 40, HandleBackRequest);
    }

    /// <summary>System back closes the vehicle picker (above map and pause).</summary>
    bool HandleBackRequest() {
        if (!IsOpen) {
            return false;
        }
        Close();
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
        if (_localeSubscribed) {
            UiL10n.RemoveListener(OnLocaleChanged);
            _localeSubscribed = false;
        }
        _metrics.Changed -= OnMetricsChanged;
        try {
            Viewport? viewport = GetViewport();
            if (viewport != null && GodotObject.IsInstanceValid(viewport)) {
                viewport.SizeChanged -= OnViewportSizeChanged;
            }
        } catch (ObjectDisposedException) {
            // Shutting down.
        }
        ForceClose();
        if (Instance == this) {
            Instance = null;
        }
    }

    public override void _UnhandledInput(InputEvent @event) {
        if (!IsOpen || @event == null) {
            return;
        }
        if (@event.IsActionPressed("ui_cancel")) {
            if (_switching) {
                return;
            }
            Close();
            GetViewport()?.SetInputAsHandled();
        }
    }

    // ---------------------------------------------------------------- open / close

    /// <summary>
    /// Opens the window for <paramref name="host"/>. Returns false with a reason when the catalog cannot
    /// be enumerated; the caller (console/service) keeps its own state untouched in that case.
    /// </summary>
    public bool Open(IVehicleConsoleHost host, out string message) {
        message = "";
        if (host == null) {
            message = "vehicle: no active vehicle host";
            return false;
        }
        if (IsOpen) {
            FocusWindow();
            message = "vehicle: vehicle selection window is already open";
            return true;
        }
        if (!_built) {
            BuildUi();
        }

        _metrics.Update(CurrentViewportSize());
        _host = host;
        try {
            _catalog.Invalidate();
            _entries = _catalog.BuildEntries();
        } catch (Exception e) {
            _host = null;
            message = $"vehicle: could not enumerate vehicles: {e.Message}";
            return false;
        }

        _currentId = ResolveCurrentId(host);
        _selectedId = _currentId;
        _details = null;
        _isOpen = true;
        if (_root != null) {
            _root.Visible = true;
        }

        SceneTree? tree = GetTree();
        _wasPausedBefore = tree?.Paused ?? false;
        if (tree != null) {
            tree.Paused = true;
        }
        _savedMouseMode = Input.MouseMode;
        Input.MouseMode = Input.MouseModeEnum.Visible;
        ConsoleModalLock.Acquire(this);

        ApplyPanelSize();
        RefreshStaticTexts();
        RefreshList();
        FocusWindow();
        if (_entries.Count == 0) {
            SetStatus(Tr("ui_vehicle_no_vehicles", "No drivable vehicles are available in the mounted data."), true);
        } else {
            ClearStatus();
        }
        message = "vehicle: opened the vehicle selection window";
        return true;
    }

    /// <summary>Closes the window and restores pause/mouse/input state (no-op when already closed).</summary>
    public void Close() {
        if (!_isOpen) {
            return;
        }
        if (_switching) {
            SetStatus(Tr("ui_vehicle_switching", "Switching vehicle…"), false);
            return;
        }
        CloseInternal();
    }

    /// <summary>Focuses the already-open window (repeat <c>vehicle</c> requests).</summary>
    public void FocusWindow() {
        if (!IsOpen) {
            return;
        }
        try {
            if (_rows.TryGetValue(_selectedId, out RowWidgets? row) && row.Hit != null &&
                GodotObject.IsInstanceValid(row.Hit)) {
                row.Hit.GrabFocus();
            } else {
                _search?.GrabFocus();
            }
        } catch (Exception) {
            // Focus is cosmetic; headless has no focus owner.
        }
    }

    void ForceClose() {
        if (!_isOpen) {
            _switching = false;
            return;
        }
        _switching = false;
        _isOpen = false;
        if (_root != null) {
            _root.Visible = false;
        }
        _preview?.Cancel();
        SceneTree? tree = GetTree();
        if (tree != null) {
            tree.Paused = _wasPausedBefore;
        }
        Input.MouseMode = _savedMouseMode;
        ConsoleModalLock.Release(this);
        _host = null;
    }

    void CloseInternal() {
        ForceClose();
        _selectedId = "";
        _details = null;
        ClearStatus();
    }

    // ---------------------------------------------------------------- catalog / selection

    string ResolveCurrentId(IVehicleConsoleHost host) {
        string path = host.CurrentVehiclePath;
        if (!string.IsNullOrWhiteSpace(path)) {
            return CanonicalId(path);
        }
        string name = host.CurrentVehicle;
        if (string.IsNullOrWhiteSpace(name)) {
            return "";
        }
        foreach (VehicleCatalogEntry entry in _entries) {
            if (string.Equals(entry.DisplayName, name, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(entry.Id, name, StringComparison.OrdinalIgnoreCase)) {
                return entry.Id;
            }
        }
        return "";
    }

    static string CanonicalId(string id) {
        string text = (id ?? "").Trim();
        if (text.Length == 0) {
            return "";
        }
        if (Ets2CoachCatalog.IsEntry(text)) {
            return Ets2CoachCatalog.EntryPrefix + Ets2CoachCatalog.DefinitionPath(text);
        }
        return GamePaths.NormalizeRelativePath(text);
    }

    static bool SameId(string a, string b) =>
        string.Equals(CanonicalId(a), CanonicalId(b), StringComparison.OrdinalIgnoreCase);

    VehicleSourceCategory? SelectedSourceFilter() {
        int id = _sourceFilter?.GetSelectedId() ?? 0;
        return id switch {
            1 => VehicleSourceCategory.BusDriver,
            2 => VehicleSourceCategory.ProjectConfig,
            3 => VehicleSourceCategory.Ets2,
            4 => VehicleSourceCategory.Mod,
            _ => null,
        };
    }

    VehiclePowertrainKind? SelectedPowerFilter() {
        int id = _powerFilter?.GetSelectedId() ?? 0;
        return id switch {
            1 => VehiclePowertrainKind.Diesel,
            2 => VehiclePowertrainKind.BatteryElectric,
            3 => VehiclePowertrainKind.Hybrid,
            4 => VehiclePowertrainKind.Unknown,
            _ => null,
        };
    }

    void RefreshList() {
        if (_suspendListRefresh || _listBox == null) {
            return;
        }
        _visible = VehicleCatalogFilter.Apply(_entries, _search?.Text, SelectedSourceFilter(),
            SelectedPowerFilter(), _currentId);
        RebuildListRows();
        if (_countLabel != null) {
            _countLabel.Text = Tr("ui_vehicle_count", "All vehicles") + $" ({_visible.Count})";
        }

        VehicleCatalogEntry? selection = VehicleCatalogFilter.ResolveSelection(_visible, _selectedId,
            _currentId);
        if (selection == null) {
            _selectedId = "";
            _details = null;
            _preview?.Cancel();
            RebuildDetails();
            UpdateUseButton();
            UpdateRowStyles();
            return;
        }
        if (!SameId(selection.Id, _selectedId) || _details == null) {
            SelectEntry(selection);
        } else {
            UpdateRowStyles();
            UpdateUseButton();
            RebuildDetails();
        }
    }

    void RebuildListRows() {
        foreach (Node child in _listBox!.GetChildren()) {
            child.QueueFree();
        }
        _rows.Clear();
        foreach (VehicleCatalogEntry entry in _visible) {
            BuildRow(entry);
        }
    }

    void BuildRow(VehicleCatalogEntry entry) {
        var row = new PanelContainer {
            Name = "VehicleRow_" + Sanitize(entry.Id),
            MouseFilter = Control.MouseFilterEnum.Pass,
            CustomMinimumSize = new Vector2(0f, _metrics.PxFloat(72f)),
        };
        row.AddThemeStyleboxOverride("panel", RowStyle(selected: false));
        var texts = new VBoxContainer {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        texts.AddThemeConstantOverride("separation", _metrics.Px(2));
        var name = new Label {
            Name = "Name",
            Text = EntryTitle(entry),
            AutowrapMode = TextServer.AutowrapMode.Word,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        var meta = new Label {
            Name = "Meta",
            Text = EntryMeta(entry),
            ThemeTypeVariation = "SmallLabel",
            AutowrapMode = TextServer.AutowrapMode.Word,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        texts.AddChild(name);
        texts.AddChild(meta);
        row.AddChild(texts);

        var hit = new Button {
            Name = "Hit",
            Text = "",
            Flat = true,
            FocusMode = Control.FocusModeEnum.All,
            MouseDefaultCursorShape = Control.CursorShape.PointingHand,
            TooltipText = entry.Id,
        };
        hit.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        ApplyRowButtonSkin(hit);
        hit.Pressed += () => SelectEntry(entry);
        row.AddChild(hit);

        _listBox!.AddChild(row);
        _rows[entry.Id] = new RowWidgets { Row = row, Name = name, Meta = meta, Hit = hit };
    }

    void SelectEntry(VehicleCatalogEntry entry) {
        _selectedId = entry.Id;
        UpdateRowStyles();
        _details = BuildDetailsSafe(entry);
        _preview?.Request(entry.Id);
        UpdateHeader();
        RebuildDetails();
        UpdateUseButton();
    }

    VehicleDetailsSnapshot BuildDetailsSafe(VehicleCatalogEntry entry) {
        try {
            return _catalog.BuildDetails(entry.Id, _host?.SelectionContext.ExplicitProfile);
        } catch (Exception e) {
            return VehicleDetailsSnapshot.Failed(entry.Id, $"{e.GetType().Name}: {e.Message}", entry.Loader);
        }
    }

    void UpdateRowStyles() {
        foreach (KeyValuePair<string, RowWidgets> pair in _rows) {
            bool selected = SameId(pair.Key, _selectedId);
            pair.Value.Row.AddThemeStyleboxOverride("panel", RowStyle(selected));
            bool current = SameId(pair.Key, _currentId);
            VehicleCatalogEntry? entry = FindEntry(pair.Key);
            if (entry == null) {
                continue;
            }
            pair.Value.Meta.Text = EntryMeta(entry);
            pair.Value.Name.Text = EntryTitle(entry);
            pair.Value.Row.Modulate = current ? new Color(1f, 0.97f, 0.82f) : Colors.White;
        }
    }

    VehicleCatalogEntry? FindEntry(string id) {
        foreach (VehicleCatalogEntry entry in _entries) {
            if (SameId(entry.Id, id)) {
                return entry;
            }
        }
        return null;
    }

    void UpdateUseButton() {
        VehicleCatalogEntry? entry = SelectedEntry;
        bool current = entry != null && SameId(entry.Id, _currentId);
        bool canUse = entry != null && entry.Availability == VehicleAvailability.Available &&
                      !current && !_switching && _host != null;
        if (_useButton != null) {
            _useButton.Disabled = !canUse;
            _useButton.Text = _switching
                ? Tr("ui_vehicle_switching", "Switching…")
                : current
                    ? Tr("ui_vehicle_current_use", "Currently in use")
                    : Tr("ui_vehicle_use", "Use vehicle");
        }
    }

    // ---------------------------------------------------------------- switching

    async Task UseSelectedAsync() {
        if (_switching || _host == null) {
            return;
        }
        VehicleCatalogEntry? entry = SelectedEntry;
        if (entry == null || entry.Availability != VehicleAvailability.Available ||
            SameId(entry.Id, _currentId)) {
            return;
        }

        _switching = true;
        SetStatus(Tr("ui_vehicle_switching", "Switching vehicle…"), false);
        UpdateUseButton();
        SceneTree? tree = GetTree();
        if (tree != null) {
            await ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        }
        if (!_isOpen) {
            _switching = false;
            return;
        }

        bool ok;
        string message;
        try {
            ok = _host.SwitchVehicle(entry.Id, out message);
        } catch (Exception e) {
            ok = false;
            message = $"vehicle: switch failed: {e.Message}";
        }
        _switching = false;
        if (ok) {
            _currentId = CanonicalId(entry.Id);
            UpdateUseButton();
            CloseInternal();
            return;
        }
        SetStatus(message.Length > 0 ? message : Tr("ui_vehicle_switch_failed", "Vehicle switch failed."), true);
        UpdateUseButton();
    }

    // ---------------------------------------------------------------- build: static chrome

    void BuildUi() {
        if (_built) {
            return;
        }
        _built = true;
        _metrics.Update(CurrentViewportSize());

        _root = new Control {
            Name = "VehicleSelectionRoot",
            Theme = UiThemeFactory.Build(_metrics),
            MouseFilter = Control.MouseFilterEnum.Stop,
            Visible = false,
            ProcessMode = ProcessModeEnum.Always,
        };
        _root.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        AddChild(_root);

        var backdrop = new ColorRect {
            Name = "VehicleSelectionBackdrop",
            Color = UiPalette.WithAlpha(UiPalette.Backdrop, 0.86f),
            MouseFilter = Control.MouseFilterEnum.Stop,
        };
        backdrop.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        _root.AddChild(backdrop);

        var center = new CenterContainer {
            Name = "VehicleSelectionCenter",
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        center.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        _root.AddChild(center);

        _panel = UiChrome.MakePanel(UiRoot.Instance?.Textures, _metrics, UiChromeFlavor.Dialog);
        _panel.Name = "VehicleSelectionPanel";
        _panel.MouseFilter = Control.MouseFilterEnum.Stop;
        center.AddChild(_panel);

        _body = UiChrome.MakePanelBody(_metrics, 24, 10);
        _body.Name = "VehicleSelectionBody";
        _panel.AddChild(_body);

        BuildTitleRow();
        _body.AddChild(new HSeparator { Name = "VehicleSelectionRule" });
        BuildMainColumns();
        BuildFooter();

        _preview = new VehiclePreviewController { Name = "VehiclePreviewController" };
        AddChild(_preview);
        _preview.Changed += OnPreviewChanged;
        if (_previewTexture != null) {
            _preview.Bind(_previewTexture);
        }

        ApplyPanelSize();
    }

    void BuildTitleRow() {
        var row = new HBoxContainer { Name = "VehicleSelectionTitleRow" };
        row.AddThemeConstantOverride("separation", _metrics.Px(12));

        var pip = new ColorRect {
            Name = "TitlePip",
            Color = UiPalette.Accent,
            CustomMinimumSize = new Vector2(_metrics.Px(4), _metrics.Px(26)),
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        row.AddChild(pip);

        _titleLabel = MakeLabel(Tr("ui_vehicle_select_title", "Select vehicle"), "MenuTitle");
        _titleLabel.Name = "VehicleSelectionTitle";
        _titleLabel.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        row.AddChild(_titleLabel);

        _currentLabel = MakeLabel("", "SmallLabel");
        _currentLabel.Name = "VehicleSelectionCurrent";
        _currentLabel.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        _currentLabel.HorizontalAlignment = HorizontalAlignment.Right;
        _currentLabel.VerticalAlignment = VerticalAlignment.Center;
        _currentLabel.AddThemeColorOverride("font_color", UiPalette.Accent);
        row.AddChild(_currentLabel);

        _titleCloseButton = UiChrome.MakeGhostButton(_metrics, "×");
        _titleCloseButton.Name = "VehicleSelectionClose";
        _titleCloseButton.CustomMinimumSize = new Vector2(_metrics.PxFloat(40f), _metrics.PxFloat(40f));
        _titleCloseButton.FocusMode = Control.FocusModeEnum.Click;
        _titleCloseButton.Pressed += Close;
        row.AddChild(_titleCloseButton);
        _body!.AddChild(row);
    }

    void BuildMainColumns() {
        var columns = new HBoxContainer {
            Name = "VehicleSelectionColumns",
            SizeFlagsVertical = Control.SizeFlags.ExpandFill,
        };
        columns.AddThemeConstantOverride("separation", _metrics.Px(14));
        _body!.AddChild(columns);

        var left = new VBoxContainer {
            Name = "VehicleSelectionListColumn",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill,
            SizeFlagsStretchRatio = 0.30f,
        };
        left.AddThemeConstantOverride("separation", _metrics.Px(8));
        columns.AddChild(left);

        _search = new LineEdit {
            Name = "VehicleSelectionSearch",
            PlaceholderText = Tr("ui_vehicle_search", "Search name or ID"),
            ClearButtonEnabled = true,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
        };
        _search.TextChanged += _ => RefreshList();
        left.AddChild(_search);

        var filters = new HBoxContainer { Name = "VehicleSelectionFilters" };
        filters.AddThemeConstantOverride("separation", _metrics.Px(8));
        left.AddChild(filters);

        _sourceFilter = new OptionButton {
            Name = "VehicleSelectionSourceFilter",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsStretchRatio = 1f,
        };
        _sourceFilter.ItemSelected += _ => RefreshList();
        filters.AddChild(_sourceFilter);

        _powerFilter = new OptionButton {
            Name = "VehicleSelectionPowerFilter",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsStretchRatio = 1f,
        };
        _powerFilter.ItemSelected += _ => RefreshList();
        filters.AddChild(_powerFilter);

        _countLabel = MakeLabel("", "SmallLabel");
        _countLabel.Name = "VehicleSelectionCount";
        left.AddChild(_countLabel);

        _listScroll = new ScrollContainer {
            Name = "VehicleSelectionListScroll",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill,
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
        };
        left.AddChild(_listScroll);
        _listBox = new VBoxContainer {
            Name = "VehicleSelectionList",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
        };
        _listBox.AddThemeConstantOverride("separation", _metrics.Px(4));
        _listScroll.AddChild(_listBox);

        var right = new VBoxContainer {
            Name = "VehicleSelectionDetailColumn",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill,
            SizeFlagsStretchRatio = 0.70f,
        };
        right.AddThemeConstantOverride("separation", _metrics.Px(10));
        columns.AddChild(right);

        BuildPreviewPanel(right);
        BuildDetailsPanel(right);
    }

    void BuildPreviewPanel(Container parent) {
        var panel = new PanelContainer {
            Name = "VehicleSelectionPreviewPanel",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill,
            SizeFlagsStretchRatio = 1.05f,
            CustomMinimumSize = new Vector2(0f, _metrics.PxFloat(290f)),
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        panel.AddThemeStyleboxOverride("panel", PreviewPanelStyle());
        parent.AddChild(panel);

        var area = new Control {
            Name = "VehicleSelectionPreviewArea",
            MouseFilter = Control.MouseFilterEnum.Ignore,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill,
        };
        panel.AddChild(area);

        _previewTexture = new TextureRect {
            Name = "VehicleSelectionPreviewTexture",
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _previewTexture.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        area.AddChild(_previewTexture);

        _previewLabel = MakeLabel(Tr("ui_vehicle_preview_waiting", "Select a vehicle to preview it."), "SmallLabel");
        _previewLabel.Name = "VehicleSelectionPreviewStatus";
        _previewLabel.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        _previewLabel.HorizontalAlignment = HorizontalAlignment.Center;
        _previewLabel.VerticalAlignment = VerticalAlignment.Center;
        _previewLabel.AutowrapMode = TextServer.AutowrapMode.Word;
        _previewLabel.AddThemeColorOverride("font_color", UiPalette.TextOnDark);
        _previewLabel.MouseFilter = Control.MouseFilterEnum.Ignore;
        area.AddChild(_previewLabel);

        _previewCaption = MakeLabel(Tr("ui_vehicle_preview", "Static preview"), "MicroLabel");
        _previewCaption.Name = "VehicleSelectionPreviewCaption";
        _previewCaption.Position = new Vector2(_metrics.PxFloat(14f), _metrics.PxFloat(10f));
        _previewCaption.AddThemeColorOverride("font_color", UiPalette.WithAlpha(UiPalette.TextSecondary, 0.72f));
        _previewCaption.MouseFilter = Control.MouseFilterEnum.Ignore;
        area.AddChild(_previewCaption);
    }

    void BuildDetailsPanel(Container parent) {
        var panel = new PanelContainer {
            Name = "VehicleSelectionDetailsPanel",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill,
            SizeFlagsStretchRatio = 1.0f,
            CustomMinimumSize = new Vector2(0f, _metrics.PxFloat(250f)),
            MouseFilter = Control.MouseFilterEnum.Stop,
        };
        panel.AddThemeStyleboxOverride("panel", DetailsPanelStyle());
        parent.AddChild(panel);

        var body = new VBoxContainer {
            Name = "VehicleSelectionDetailsBody",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill,
        };
        body.AddThemeConstantOverride("separation", _metrics.Px(8));
        panel.AddChild(body);

        var tabs = new HBoxContainer { Name = "VehicleSelectionTabs" };
        tabs.AddThemeConstantOverride("separation", _metrics.Px(6));
        body.AddChild(tabs);

        var group = new ButtonGroup();
        _overviewTab = MakeTab("OverviewTab", "ui_vehicle_tab_overview", "Overview",
            VehicleDetailTab.Overview, group);
        _powertrainTab = MakeTab("PowertrainTab", "ui_vehicle_tab_powertrain", "Powertrain",
            VehicleDetailTab.Powertrain, group);
        _sourceTab = MakeTab("SourceTab", "ui_vehicle_tab_source", "Source & notes",
            VehicleDetailTab.Source, group);
        _tabs[0] = _overviewTab;
        _tabs[1] = _powertrainTab;
        _tabs[2] = _sourceTab;
        tabs.AddChild(_overviewTab);
        tabs.AddChild(_powertrainTab);
        tabs.AddChild(_sourceTab);

        _detailScroll = new ScrollContainer {
            Name = "VehicleSelectionDetailScroll",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill,
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
        };
        body.AddChild(_detailScroll);
        _detailBox = new VBoxContainer {
            Name = "VehicleSelectionDetailContent",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
        };
        _detailBox.AddThemeConstantOverride("separation", _metrics.Px(8));
        _detailScroll.AddChild(_detailBox);
    }

    Button MakeTab(string name, string key, string fallback, VehicleDetailTab tab, ButtonGroup group) {
        Button button = UiChrome.MakeTabButton(_metrics, Tr(key, fallback), group);
        button.Name = name;
        button.Pressed += () => SelectTab(tab);
        return button;
    }

    void BuildFooter() {
        var footer = new HBoxContainer {
            Name = "VehicleSelectionFooter",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
        };
        footer.AddThemeConstantOverride("separation", _metrics.Px(12));
        _body!.AddChild(footer);

        var hints = new VBoxContainer {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        hints.AddThemeConstantOverride("separation", _metrics.Px(1));
        footer.AddChild(hints);

        _hintLabel = MakeLabel(Tr("ui_vehicle_hint_generic",
            "The vehicle is replaced at the current position; the route/session state is kept."), "SmallLabel");
        _hintLabel.Name = "VehicleSelectionHint";
        _hintLabel.AutowrapMode = TextServer.AutowrapMode.Word;
        hints.AddChild(_hintLabel);

        _statusLabel = MakeLabel("", "SmallLabel");
        _statusLabel.Name = "VehicleSelectionStatus";
        _statusLabel.AutowrapMode = TextServer.AutowrapMode.Word;
        hints.AddChild(_statusLabel);

        _closeButton = UiChrome.MakeButton(UiRoot.Instance?.Textures, _metrics,
            Tr("ui_vehicle_close", "Close"));
        _closeButton.Name = "VehicleSelectionCloseAction";
        _closeButton.Pressed += Close;
        footer.AddChild(_closeButton);

        _useButton = UiChrome.MakeButton(UiRoot.Instance?.Textures, _metrics,
            Tr("ui_vehicle_use", "Use vehicle"), primary: true);
        _useButton.Name = "VehicleSelectionUse";
        _useButton.Pressed += () => _ = UseSelectedAsync();
        footer.AddChild(_useButton);
    }

    // ---------------------------------------------------------------- build: dynamic content

    void RefreshStaticTexts() {
        if (_titleLabel != null) {
            _titleLabel.Text = Tr("ui_vehicle_select_title", "Select vehicle");
        }
        if (_search != null) {
            _search.PlaceholderText = Tr("ui_vehicle_search", "Search name or ID");
        }
        if (_hintLabel != null) {
            string key = _host?.SelectionContext.FooterHintKey ?? "ui_vehicle_hint_generic";
            _hintLabel.Text = Tr(key, key == "ui_vehicle_hint_route"
                ? "Replace the vehicle at the current position; route, score and passenger state are kept."
                : key == "ui_vehicle_hint_map"
                    ? "Replace the vehicle at the current position; the map session and streaming camera are kept."
                    : "The vehicle is replaced at the current position; the session state is kept.");
        }
        RefreshFilterItems();
        RefreshTabs();
        if (_closeButton != null) {
            _closeButton.Text = Tr("ui_vehicle_close", "Close");
        }
        if (_titleCloseButton != null) {
            _titleCloseButton.Text = "×";
        }
        UpdateHeader();
        if (_countLabel != null) {
            _countLabel.Text = Tr("ui_vehicle_count", "All vehicles") + $" ({_visible.Count})";
        }
    }

    void RefreshFilterItems() {
        _suspendListRefresh = true;
        try {
            RefreshFilterItemsCore();
        } finally {
            _suspendListRefresh = false;
        }
    }

    void RefreshFilterItemsCore() {
        if (_sourceFilter != null) {
            int selected = _sourceFilter.GetSelectedId();
            _sourceFilter.Clear();
            _sourceFilter.AddItem(Tr("ui_vehicle_filter_all", "All"), 0);
            _sourceFilter.AddItem(Tr("ui_vehicle_source_busdriver", "Bus Driver"), 1);
            _sourceFilter.AddItem(Tr("ui_vehicle_source_config", "Project extension"), 2);
            _sourceFilter.AddItem(Tr("ui_vehicle_source_ets2", "ETS2"), 3);
            _sourceFilter.AddItem(Tr("ui_vehicle_source_mod", "Mod"), 4);
            _sourceFilter.Select(Math.Clamp(selected, 0, 4));
        }
        if (_powerFilter != null) {
            int selected = _powerFilter.GetSelectedId();
            _powerFilter.Clear();
            _powerFilter.AddItem(Tr("ui_vehicle_filter_all", "All"), 0);
            _powerFilter.AddItem(Tr("ui_vehicle_power_diesel", "Diesel"), 1);
            _powerFilter.AddItem(Tr("ui_vehicle_power_bev", "Battery electric"), 2);
            _powerFilter.AddItem(Tr("ui_vehicle_power_hybrid", "Hybrid"), 3);
            _powerFilter.AddItem(Tr("ui_vehicle_power_unknown", "Unknown"), 4);
            _powerFilter.Select(Math.Clamp(selected, 0, 4));
        }
    }

    void RefreshTabs() {
        if (_overviewTab != null) {
            _overviewTab.Text = Tr("ui_vehicle_tab_overview", "Overview");
        }
        if (_powertrainTab != null) {
            _powertrainTab.Text = Tr("ui_vehicle_tab_powertrain", "Powertrain");
        }
        if (_sourceTab != null) {
            _sourceTab.Text = Tr("ui_vehicle_tab_source", "Source & notes");
        }
        for (int i = 0; i < _tabs.Length; i++) {
            if (_tabs[i] != null) {
                _tabs[i]!.ButtonPressed = (int)_tab == i;
            }
        }
    }

    /// <summary>Selects one detail page (used by the window and the dev preview scene).</summary>
    public void SelectTab(VehicleDetailTab tab) {
        _tab = tab;
        RefreshTabs();
        RebuildDetails();
    }

    /// <summary>Sets the search box and refreshes the filtered list (capture/self-test helper).</summary>
    public void SetSearchText(string text) {
        if (_search == null) {
            return;
        }
        _search.Text = text ?? "";
        RefreshList();
    }

    /// <summary>Selects a catalog entry by canonical id when it is present in the catalog.</summary>
    public bool SelectById(string id) {
        VehicleCatalogEntry? entry = FindEntry(id);
        if (entry == null) {
            return false;
        }
        _selectedId = entry.Id;
        SelectEntry(entry);
        return true;
    }

    /// <summary>Applies the source/powertrain filters (null = all) and refreshes the list.</summary>
    public void SetFilters(VehicleSourceCategory? source, VehiclePowertrainKind? power) {
        if (_sourceFilter != null) {
            _sourceFilter.Select(source switch {
                VehicleSourceCategory.BusDriver => 1,
                VehicleSourceCategory.ProjectConfig => 2,
                VehicleSourceCategory.Ets2 => 3,
                VehicleSourceCategory.Mod => 4,
                _ => 0,
            });
        }
        if (_powerFilter != null) {
            _powerFilter.Select(power switch {
                VehiclePowertrainKind.Diesel => 1,
                VehiclePowertrainKind.BatteryElectric => 2,
                VehiclePowertrainKind.Hybrid => 3,
                VehiclePowertrainKind.Unknown => 4,
                _ => 0,
            });
        }
        RefreshList();
    }

    void UpdateHeader() {
        if (_currentLabel == null) {
            return;
        }
        VehicleCatalogEntry? current = FindEntry(_currentId);
        string name = current != null ? EntryTitle(current) : _host?.CurrentVehicle ?? "";
        _currentLabel.Text = string.IsNullOrWhiteSpace(name)
            ? ""
            : Tr("ui_vehicle_current", "Current vehicle") + ": " + name;
    }

    void RebuildDetails() {
        if (_detailBox == null) {
            return;
        }
        foreach (Node child in _detailBox.GetChildren()) {
            child.QueueFree();
        }
        RefreshTabs();

        VehicleCatalogEntry? entry = SelectedEntry;
        if (entry == null) {
            _detailBox.AddChild(MakeLabel(Tr("ui_vehicle_select_prompt", "Select a vehicle to see its details."),
                "SmallLabel"));
            return;
        }

        _detailsTitle = MakeLabel(EntryTitle(entry), "MenuSubtitle");
        _detailsTitle.Name = "VehicleSelectionDetailTitle";
        _detailsTitle.AutowrapMode = TextServer.AutowrapMode.Word;
        _detailBox.AddChild(_detailsTitle);

        string summary = entry.SourceLabel;
        if (!string.IsNullOrWhiteSpace(entry.DefinitionPath)) {
            summary += " / " + entry.DefinitionPath;
        }
        var summaryLabel = MakeLabel(summary, "SmallLabel");
        summaryLabel.Name = "VehicleSelectionDetailSummary";
        summaryLabel.AutowrapMode = TextServer.AutowrapMode.Word;
        _detailBox.AddChild(summaryLabel);

        if (_details == null || _details.EntryId != entry.Id) {
            _detailBox.AddChild(MakeLabel(Tr("ui_vehicle_loading_details", "Loading configuration…"),
                "SmallLabel"));
            return;
        }
        if (_details.Status != VehicleDetailStatus.Ready) {
            var error = MakeLabel(_details.Error.Length > 0
                ? _details.Error
                : Tr("ui_vehicle_details_failed", "The vehicle configuration could not be resolved."),
                "DangerText");
            error.AutowrapMode = TextServer.AutowrapMode.Word;
            _detailBox.AddChild(error);
            return;
        }

        if (_details.DebugOverrideApplied) {
            var banner = MakeLabel(Tr("ui_vehicle_debug_override", "Debug powertrain override is active")
                + (_details.DebugOverrideNote.Length > 0 ? " — " + _details.DebugOverrideNote : ""),
                "SmallLabel");
            banner.AutowrapMode = TextServer.AutowrapMode.Word;
            banner.AddThemeColorOverride("font_color", UiPalette.Danger);
            _detailBox.AddChild(banner);
        }

        switch (_tab) {
            case VehicleDetailTab.Powertrain:
                BuildPowertrainPage();
                break;
            case VehicleDetailTab.Source:
                BuildSourcePage();
                break;
            default:
                BuildOverviewPage();
                break;
        }
    }

    void BuildOverviewPage() {
        if (_details == null) {
            return;
        }
        foreach (VehicleParameterGroup group in _details.Overview) {
            AddParameterGroup(group);
        }
        if (!string.IsNullOrWhiteSpace(_details.ConfigName)) {
            var config = MakeLabel(Tr("ui_vehicle_configuration", "Configuration") + ": " +
                                   MechanismText(_details.ConfigName), "SmallLabel");
            _detailBox!.AddChild(config);
        }
    }

    void BuildPowertrainPage() {
        if (_details == null) {
            return;
        }
        foreach (VehicleParameterGroup group in _details.PowertrainGroups) {
            AddParameterGroup(group);
        }
        if (_details.Topology.Count > 0) {
            AddGroupTitle(Tr("ui_vehicle_group_topology", "Power path"), "Power path");
            var flow = new HFlowContainer {
                Name = "VehicleSelectionTopology",
                SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            };
            flow.AddThemeConstantOverride("h_separation", _metrics.Px(6));
            flow.AddThemeConstantOverride("v_separation", _metrics.Px(4));
            for (int i = 0; i < _details.Topology.Count; i++) {
                VehicleTopologyNode node = _details.Topology[i];
                var label = MakeLabel(TopologyText(node), "SmallLabel");
                label.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
                flow.AddChild(label);
                if (i < _details.Topology.Count - 1) {
                    flow.AddChild(MakeLabel("→", "SmallLabel"));
                }
            }
            _detailBox!.AddChild(flow);
        }
    }

    void BuildSourcePage() {
        if (_details == null) {
            return;
        }
        AddGroupTitle(Tr("ui_vehicle_group_sources", "Sources"), "Sources");
        foreach (VehicleSourceRef source in _details.Sources) {
            AddSourceRow(source);
        }

        if (_details.Limitations.Count > 0) {
            AddGroupTitle(Tr("ui_vehicle_group_limitations", "Known limitations"), "Known limitations");
            foreach (VehicleLimitation limitation in _details.Limitations) {
                var text = limitation.Origin.Length > 0
                    ? $"{limitation.Text} ({limitation.Origin})"
                    : limitation.Text;
                var label = MakeLabel("• " + text, "SmallLabel");
                label.AutowrapMode = TextServer.AutowrapMode.Word;
                _detailBox!.AddChild(label);
            }
        }

        if (_details.Notes.Count > 0) {
            AddGroupTitle(Tr("ui_vehicle_group_notes", "Notes"), "Notes");
            foreach (string note in _details.Notes) {
                var label = MakeLabel("• " + note, "SmallLabel");
                label.AutowrapMode = TextServer.AutowrapMode.Word;
                _detailBox!.AddChild(label);
            }
        }
        if (_details.Sources.Count == 0) {
            _detailBox!.AddChild(MakeLabel(Tr("ui_vehicle_source_unknown", "Source not identified."),
                "SmallLabel"));
        }
    }

    void AddParameterGroup(VehicleParameterGroup group) {
        if (group == null || group.Parameters.Count == 0) {
            return;
        }
        AddGroupTitle(Tr(group.TitleKey, group.TitleFallback), group.TitleFallback);
        if (!string.IsNullOrWhiteSpace(group.Note)) {
            var note = MakeLabel(group.Note, "SmallLabel");
            note.AutowrapMode = TextServer.AutowrapMode.Word;
            _detailBox!.AddChild(note);
        }
        foreach (VehicleParameter parameter in group.Parameters) {
            AddParameterRow(parameter);
        }
    }

    void AddGroupTitle(string title, string fallback) {
        var label = MakeLabel(title.Length > 0 ? title : fallback, "SmallLabel");
        label.Name = "VehicleSelectionGroup";
        label.AddThemeFontOverride("font", UiThemeFactory.BoldFont);
        label.AddThemeFontSizeOverride("font_size", _metrics.SmallFontSize);
        label.AddThemeColorOverride("font_color", UiPalette.Accent);
        _detailBox!.AddChild(label);
    }

    void AddParameterRow(VehicleParameter parameter) {
        var row = new VBoxContainer {
            Name = "VehicleParam_" + parameter.Key,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
        };
        row.AddThemeConstantOverride("separation", _metrics.Px(2));

        var line = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        line.AddThemeConstantOverride("separation", _metrics.Px(10));
        var name = MakeLabel(Tr("vehicle_param_" + parameter.Key, parameter.Label), "SmallLabel");
        name.CustomMinimumSize = new Vector2(_metrics.PxFloat(210f), 0f);
        name.AutowrapMode = TextServer.AutowrapMode.Word;
        name.AddThemeColorOverride("font_color", UiPalette.TextSecondary);
        line.AddChild(name);

        var value = MakeLabel(FormatParameter(parameter));
        value.Name = "Value";
        value.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        value.AutowrapMode = TextServer.AutowrapMode.Word;
        value.AddThemeFontOverride("font", UiThemeFactory.BoldTabularFont);
        value.AddThemeFontSizeOverride("font_size", _metrics.SmallFontSize);
        value.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
        line.AddChild(value);

        string status = ParameterStatusText(parameter.Status);
        if (status.Length > 0) {
            Color pillColor = parameter.Status == VehicleParameterStatus.Error
                ? UiPalette.Danger
                : parameter.Status == VehicleParameterStatus.ProjectCalibration
                    ? UiPalette.Info
                    : UiPalette.TextMuted;
            PanelContainer statusPill = UiChrome.MakeBadge(_metrics, status, pillColor, filled: false);
            line.AddChild(statusPill);
        }
        row.AddChild(line);

        if (!string.IsNullOrWhiteSpace(parameter.Note)) {
            var note = MakeLabel(parameter.Note, "MicroLabel");
            note.AutowrapMode = TextServer.AutowrapMode.Word;
            note.AddThemeColorOverride("font_color", UiPalette.TextMuted);
            row.AddChild(note);
        }
        _detailBox!.AddChild(row);
    }

    void AddSourceRow(VehicleSourceRef source) {
        var row = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        row.AddThemeConstantOverride("separation", _metrics.Px(1));
        string header = SourceCategoryText(source.Category) +
                        (source.Tracked ? "" : " · " + Tr("ui_vehicle_source_unknown", "Source not identified"));
        var title = MakeLabel(header);
        row.AddChild(title);

        if (source.DisplayPath.Length > 0) {
            var path = MakeLabel(source.DisplayPath, "SmallLabel");
            path.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
            path.TooltipText = source.DisplayPath;
            row.AddChild(path);
        }
        if (source.LayerLabel.Length > 0) {
            string layerText = source.LayerLabel +
                               (source.Container.Length > 0 ? $" [{source.Container}]" : "");
            var layer = MakeLabel(layerText, "SmallLabel");
            layer.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
            layer.TooltipText = layerText;
            row.AddChild(layer);
        }
        if (source.ConfigId.Length > 0) {
            row.AddChild(MakeLabel(Tr("ui_vehicle_configuration", "Configuration") + ": " + source.ConfigId,
                "SmallLabel"));
        }
        _detailBox!.AddChild(row);
    }

    // ---------------------------------------------------------------- preview / status

    void OnPreviewChanged() {
        if (_preview == null) {
            return;
        }
        if (_previewTexture != null) {
            _previewTexture.Texture = _preview.Texture;
            _previewTexture.Visible = _preview.Texture != null;
        }
        if (_previewLabel != null) {
            switch (_preview.State) {
                case VehiclePreviewController.PreviewState.Loading:
                    _previewLabel.Text = Tr("ui_vehicle_preview_loading", "Loading preview…");
                    _previewLabel.Visible = true;
                    break;
                case VehiclePreviewController.PreviewState.Failed:
                    _previewLabel.Text = Tr("ui_vehicle_preview_failed", "Preview unavailable") +
                                         (_preview.Error.Length > 0 ? " — " + _preview.Error : "");
                    _previewLabel.Visible = true;
                    break;
                case VehiclePreviewController.PreviewState.Ready:
                    _previewLabel.Visible = false;
                    break;
                default:
                    _previewLabel.Text = Tr("ui_vehicle_preview_waiting", "Select a vehicle to preview it.");
                    _previewLabel.Visible = true;
                    break;
            }
        }
    }

    void SetStatus(string text, bool isError) {
        if (_statusLabel == null) {
            return;
        }
        _statusLabel.Text = text ?? "";
        _statusLabel.AddThemeColorOverride("font_color", isError ? UiPalette.Danger : UiPalette.TextMuted);
    }

    void ClearStatus() {
        if (_statusLabel != null) {
            _statusLabel.Text = "";
        }
    }

    // ---------------------------------------------------------------- layout / metrics / locale

    Vector2 CurrentViewportSize() {
        try {
            Viewport? viewport = GetViewport();
            if (viewport != null && GodotObject.IsInstanceValid(viewport)) {
                Vector2 size = viewport.GetVisibleRect().Size;
                if (size.X > 0f && size.Y > 0f) {
                    return size;
                }
            }
        } catch (ObjectDisposedException) {
            // Shutting down; use the metrics snapshot.
        }
        return _metrics.ViewportSize;
    }

    void ApplyPanelSize() {
        if (_panel == null) {
            return;
        }
        Vector2 viewport = CurrentViewportSize();
        if (viewport.X <= 0f || viewport.Y <= 0f) {
            viewport = _metrics.ViewportSize;
        }
        float margin = _metrics.PxFloat(24f);
        float width = Mathf.Min(_metrics.PxFloat(1440f), Mathf.Max(_metrics.PxFloat(720f), viewport.X - margin * 2f));
        float height = Mathf.Min(_metrics.PxFloat(900f), Mathf.Max(_metrics.PxFloat(480f), viewport.Y - margin * 2f));
        _panel.CustomMinimumSize = new Vector2(width, height);
    }

    void OnMetricsChanged() {
        if (_root != null) {
            _root.Theme = UiThemeFactory.Build(_metrics);
        }
        ApplyPanelSize();
        RefreshStaticTexts();
        RebuildListRows();
        UpdateRowStyles();
        RebuildDetails();
    }

    void OnViewportSizeChanged() {
        if (IsInstanceValid(GetViewport())) {
            _metrics.Update(GetViewport().GetVisibleRect().Size);
            ApplyPanelSize();
        }
    }

    void OnLocaleChanged() {
        RefreshStaticTexts();
        RebuildListRows();
        UpdateRowStyles();
        RebuildDetails();
    }

    // ---------------------------------------------------------------- formatting helpers

    string EntryTitle(VehicleCatalogEntry entry) {
        if (string.IsNullOrWhiteSpace(entry.ConfigName)) {
            return entry.DisplayName;
        }
        return entry.DisplayName + " · " + MechanismText(entry.ConfigName);
    }

    string EntryMeta(VehicleCatalogEntry entry) {
        string text = SourceCategoryText(entry.SourceCategory) + " · " + PowertrainText(entry.Powertrain);
        if (SameId(entry.Id, _currentId)) {
            text += " · " + Tr("ui_vehicle_current_tag", "Current");
        }
        if (entry.Availability != VehicleAvailability.Available) {
            text += " · " + Tr("ui_vehicle_error_tag", "Unavailable");
        }
        return text;
    }

    string FormatParameter(VehicleParameter parameter) {
        if (!parameter.HasValue) {
            return Tr("ui_vehicle_value_missing", "Not provided");
        }
        string text = parameter.Numeric.HasValue
            ? parameter.FormatNumeric(CultureInfo.CurrentCulture)
            : parameter.Text;
        return LocalizeValue(text);
    }

    static string LocalizeValue(string value) {
        if (string.Equals(value, "enabled", StringComparison.OrdinalIgnoreCase)) {
            return UiL10n.Tr("ui_vehicle_enabled", "Enabled");
        }
        if (string.Equals(value, "disabled", StringComparison.OrdinalIgnoreCase)) {
            return UiL10n.Tr("ui_vehicle_disabled", "Disabled");
        }
        if (string.Equals(value, "automatic", StringComparison.OrdinalIgnoreCase)) {
            return UiL10n.Tr("ui_vehicle_shift_automatic", "Automatic");
        }
        if (string.Equals(value, "manual", StringComparison.OrdinalIgnoreCase)) {
            return UiL10n.Tr("ui_vehicle_shift_manual", "Manual");
        }
        if (string.Equals(value, "diesel", StringComparison.OrdinalIgnoreCase)) {
            return UiL10n.Tr("ui_vehicle_power_diesel", "Diesel");
        }
        if (string.Equals(value, "battery_electric", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(value, "bev", StringComparison.OrdinalIgnoreCase)) {
            return UiL10n.Tr("ui_vehicle_power_bev", "Battery electric");
        }
        if (string.Equals(value, "parallel_hybrid", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(value, "hybrid", StringComparison.OrdinalIgnoreCase)) {
            return UiL10n.Tr("ui_vehicle_power_hybrid", "Hybrid");
        }
        if (string.Equals(value, "unknown", StringComparison.OrdinalIgnoreCase)) {
            return UiL10n.Tr("ui_vehicle_power_unknown", "Unknown");
        }
        if (value is "planetary_at" or "at" or "amt" or "dct" or "cvt" or "single_speed" or "manual") {
            return MechanismText(value);
        }
        return value;
    }

    string ParameterStatusText(VehicleParameterStatus status) => status switch {
        VehicleParameterStatus.Missing => Tr("ui_vehicle_status_missing", "Missing"),
        VehicleParameterStatus.Computed => Tr("ui_vehicle_status_computed", "Computed"),
        VehicleParameterStatus.ProjectCalibration => Tr("ui_vehicle_status_calibrated", "Project calibration"),
        VehicleParameterStatus.GameDefined => Tr("ui_vehicle_status_game", "Game data"),
        VehicleParameterStatus.Error => Tr("ui_vehicle_status_error", "Error"),
        _ => "",
    };

    static string MechanismText(string id) {
        if (string.IsNullOrWhiteSpace(id)) {
            return "";
        }
        string key = "ui_vehicle_config_" + id.Trim().ToLowerInvariant();
        string fallback = id.Trim().ToLowerInvariant() switch {
            "planetary_at" => "AT",
            "amt" => "AMT",
            "dct" => "DCT",
            "cvt" => "CVT",
            "single_speed" => "Single-speed",
            "manual" => "MT",
            _ => id,
        };
        return Tr(key, fallback);
    }

    static string PowertrainText(VehiclePowertrainKind kind) => kind switch {
        VehiclePowertrainKind.Diesel => Tr("ui_vehicle_power_diesel", "Diesel"),
        VehiclePowertrainKind.BatteryElectric => Tr("ui_vehicle_power_bev", "Battery electric"),
        VehiclePowertrainKind.Hybrid => Tr("ui_vehicle_power_hybrid", "Hybrid"),
        _ => Tr("ui_vehicle_power_unknown", "Unknown"),
    };

    static string SourceCategoryText(VehicleSourceCategory category) => category switch {
        VehicleSourceCategory.BusDriver => Tr("ui_vehicle_source_busdriver", "Bus Driver"),
        VehicleSourceCategory.ProjectConfig => Tr("ui_vehicle_source_config", "Project extension"),
        VehicleSourceCategory.Ets2 => Tr("ui_vehicle_source_ets2", "ETS2"),
        VehicleSourceCategory.Mod => Tr("ui_vehicle_source_mod", "Mod"),
        _ => Tr("ui_vehicle_source_unknown", "Source not identified"),
    };

    static string TopologyText(VehicleTopologyNode node) {
        string key = "vehicle_topology_" + node.Key;
        return Tr(key, node.Label);
    }

    // ---------------------------------------------------------------- small UI helpers

    static Label MakeLabel(string text, string? variation = null) {
        var label = new Label {
            Text = text,
            VerticalAlignment = VerticalAlignment.Center,
            AutowrapMode = TextServer.AutowrapMode.Off,
        };
        if (!string.IsNullOrEmpty(variation)) {
            label.ThemeTypeVariation = variation;
        }
        return label;
    }

    static string Tr(string key, string fallback) => UiL10n.Tr(key, fallback);

    static string Sanitize(string text) {
        string result = "";
        foreach (char c in text ?? "") {
            result += char.IsLetterOrDigit(c) ? c : '_';
        }
        return result;
    }

    StyleBoxFlat RowStyle(bool selected) {
        int b1 = Mathf.Max(1, _metrics.Px(1));
        var style = new StyleBoxFlat {
            BgColor = selected ? UiPalette.SurfaceCardHover : UiPalette.SurfaceCard,
            BorderColor = selected ? UiPalette.Accent : UiPalette.BorderSubtle,
            BorderWidthLeft = selected ? Mathf.Max(3, _metrics.Px(3)) : b1,
            BorderWidthTop = b1,
            BorderWidthRight = b1,
            BorderWidthBottom = b1,
            ContentMarginLeft = _metrics.Px(12),
            ContentMarginRight = _metrics.Px(10),
            ContentMarginTop = _metrics.Px(7),
            ContentMarginBottom = _metrics.Px(7),
        };
        style.SetCornerRadiusAll(_metrics.Px(6));
        return style;
    }

    void ApplyRowButtonSkin(Button button) {
        var empty = new StyleBoxEmpty();
        var hover = new StyleBoxFlat {
            BgColor = UiPalette.WithAlpha(UiPalette.Accent, 0.08f),
        };
        hover.SetCornerRadiusAll(_metrics.Px(6));
        var focus = new StyleBoxFlat {
            BgColor = UiPalette.WithAlpha(UiPalette.Accent, 0.06f),
            DrawCenter = true,
        };
        focus.SetCornerRadiusAll(_metrics.Px(6));
        button.AddThemeStyleboxOverride("normal", empty);
        button.AddThemeStyleboxOverride("pressed", empty);
        button.AddThemeStyleboxOverride("hover", hover);
        button.AddThemeStyleboxOverride("focus", focus);
        button.AddThemeStyleboxOverride("disabled", empty);
    }

    StyleBoxFlat PreviewPanelStyle() {
        var style = new StyleBoxFlat {
            BgColor = UiPalette.SurfaceInset,
            BorderColor = UiPalette.BorderSubtle,
            ContentMarginLeft = _metrics.Px(6),
            ContentMarginRight = _metrics.Px(6),
            ContentMarginTop = _metrics.Px(6),
            ContentMarginBottom = _metrics.Px(6),
        };
        style.SetBorderWidthAll(Mathf.Max(1, _metrics.Px(1)));
        style.SetCornerRadiusAll(_metrics.Px(8));
        return style;
    }

    StyleBoxFlat DetailsPanelStyle() {
        var style = new StyleBoxFlat {
            BgColor = UiPalette.SurfaceCard,
            BorderColor = UiPalette.BorderSubtle,
            ContentMarginLeft = _metrics.Px(16),
            ContentMarginRight = _metrics.Px(16),
            ContentMarginTop = _metrics.Px(12),
            ContentMarginBottom = _metrics.Px(12),
        };
        style.SetBorderWidthAll(Mathf.Max(1, _metrics.Px(1)));
        style.SetCornerRadiusAll(_metrics.Px(8));
        return style;
    }
}
