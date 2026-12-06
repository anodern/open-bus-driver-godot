using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using BusDriver.Core.Editor;
using BusDriver.Core.fs;
using BusDriver.Core.world;
using Godot;

namespace BusDriver.Editor;

/// <summary>
/// Road Edge Properties dialog (original editor). Edits one <see cref="MbdFile.Road"/> origin through
/// <see cref="IMapEditorDocument.TryReadRoad"/> / <see cref="IMapEditorDocument.ApplyRoadEdit"/>:
/// road type / road shader / center shader / distance type selects, the origin flag radios + checkboxes
/// and the Left/Right <c>RoadData</c> groups. "Edit Signs" opens <see cref="SignPropertyEditor"/> for
/// the same road; "Use as defaults" stores the current values in <see cref="SessionDefault"/>.
///
/// <para><b>flag ↔ 控件映射</b>（见 <c>recon/map-editor-notes/property-dialogs-2026-11-04.md</c> 与原版
/// <c>FUN_005184d0</c> / <c>FUN_00514df0</c>）：Road/City road/Terrain 三态 = 0x080000 与
/// 0x010000；每侧噪声 0%/50%/100% = 位对 00/01/10（0x03 也当作 50%）；过渡列数 4/8/16 = 0x20/0x10/无
/// （右侧 0x80/0x40）；人行道宽度 0/2/8/12 m = 两侧位都置/0x0200/无/0x0100（右侧 0x0800/0x0400）。
/// "Show in ui map" 是反相语义：勾选 = 清位（见 <see cref="ShowInUiMapBit"/>）。右列 Quad Count /
/// Profile coef 只在 Road type = Terrain 时可编辑，且右列 Quad Count 在写回时钳到 64（原版 1002 处理）。</para>
/// </summary>
public sealed class RoadPropertyEditor : IOriginPropertyPage {
    public const string Title = "Road Edge Properties";

    // ---- origin flag bits (kept local so the mapping is readable next to the widgets).
    const uint FlagCityRoad = (uint)MbdFile.Road.Flag.CityRoad; // 0x080000
    const uint FlagTerrain = (uint)MbdFile.Road.Flag.Terrain; // 0x010000
    const uint FlagHalfRoadStep = (uint)MbdFile.Road.Flag.HalfRoadStep; // 0x01000000
    const uint FlagNoSpeedSigns = (uint)MbdFile.Road.Flag.NoSpeedSigns; // 0x04000000
    const uint FlagShowInUiMap = (uint)MbdFile.Road.Flag.ShowInUiMap; // 0x02000000
    const uint FlagNoTraffic = (uint)MbdFile.Road.Flag.NoTraffic; // 0x00400000
    const uint FlagNoBoundary = (uint)MbdFile.Road.Flag.NoBoundary; // 0x08000000
    const uint FlagNoRandomSign = (uint)MbdFile.Road.Flag.NoRandomSign; // 0x00002000
    const uint FlagCracks = (uint)MbdFile.Road.Flag.Cracks; // 0x00004000
    const uint FlagLeftShiftModels = (uint)MbdFile.Road.Flag.LeftShiftModels;
    const uint FlagRightShiftModels = (uint)MbdFile.Road.Flag.RightShiftModels;
    const uint FlagLeftInvertRailing = (uint)MbdFile.Road.Flag.LeftInvertRailing;
    const uint FlagRightInvertRailing = (uint)MbdFile.Road.Flag.RightInvertRailing;
    const uint FlagLeftNoise50 = (uint)MbdFile.Road.Flag.LeftNoise50; // 0x01
    const uint FlagLeftNoise00 = (uint)MbdFile.Road.Flag.LeftNoise00; // 0x02
    const uint FlagRightNoise50 = (uint)MbdFile.Road.Flag.RightNoise50; // 0x04
    const uint FlagRightNoise00 = (uint)MbdFile.Road.Flag.RightNoise00; // 0x08
    const uint FlagLeftTrans8 = (uint)MbdFile.Road.Flag.LeftTrans8; // 0x10 = 8 columns
    const uint FlagLeftTrans4 = (uint)MbdFile.Road.Flag.LeftTrans4; // 0x20 = 4 columns
    const uint FlagRightTrans8 = (uint)MbdFile.Road.Flag.RightTrans8; // 0x40 = 8 columns
    const uint FlagRightTrans4 = (uint)MbdFile.Road.Flag.RightTrans4; // 0x80 = 4 columns
    const uint FlagLeftSidewalk12 = (uint)MbdFile.Road.Flag.LeftSidewalk12; // 0x0100 = 12 m
    const uint FlagLeftSidewalk02 = (uint)MbdFile.Road.Flag.LeftSidewalk02; // 0x0200 = 2 m
    const uint FlagRightSidewalk12 = (uint)MbdFile.Road.Flag.RightSidewalk12; // 0x0400 = 12 m
    const uint FlagRightSidewalk02 = (uint)MbdFile.Road.Flag.RightSidewalk02; // 0x0800 = 2 m

    const uint MaskType = FlagCityRoad | FlagTerrain;

    static readonly (string Text, int Value)[] RoadTypeRadios = [("Road", 0), ("City road", 1), ("Terrain", 2)];
    static readonly (string Text, int Value)[] NoiseRadios = [("0%", 0), ("50%", 50), ("100%", 100)];
    static readonly (string Text, int Value)[] TransitionRadios = [("4", 4), ("8", 8), ("16", 16)];
    static readonly (string Text, int Value)[] SidewalkSizeRadios =
        [("0 m", 0), ("2 m", 2), ("8 m", 8), ("12 m", 12)];

    static readonly (string Text, uint Value)[] GlobalFlagOptions = [
        ("Half road step", FlagHalfRoadStep),
        ("No speed signs", FlagNoSpeedSigns),
        ("Show in ui map", FlagShowInUiMap),
        ("No Traffic", FlagNoTraffic),
        ("No Boundary", FlagNoBoundary),
        ("No random sign", FlagNoRandomSign),
        ("Cracks", FlagCracks),
    ];

    /// <summary>Flag bits exposed by the global checkbox grid (self-test: which bits the grid toggles).</summary>
    public static readonly uint[] GlobalCheckboxBits = GlobalFlagOptions.Select(option => option.Value).ToArray();

    /// <summary>
    /// "Show in ui map" 在原版对话框里是反相语义：**勾选 = 清除该位**（未勾选 = 置位）。
    /// 网格显示用 <c>flag ^ ShowInUiMapBit</c>，Apply 时按勾选状态取反写回。
    /// </summary>
    public const uint ShowInUiMapBit = FlagShowInUiMap;

    /// <summary>右列 Quad Count 上限（原版 1002 处理：<c>&gt;0x40 → 0x40</c>；左列不钳）。</summary>
    const int RightQuadCountMax = 64;

    readonly MapEditorController _controller;
    PropertyWindow? _window;
    IMapEditorDocument? _document;
    uint _originIndex;
    RoadSnapshot? _snapshot;

    OptionButton? _roadTypeCombo;
    OptionButton? _roadShaderCombo;
    OptionButton? _centerShaderCombo;
    OptionButton? _distanceCombo;
    CheckBox[] _typeRadios = [];
    CheckBox[] _globalChecks = [];
    SideWidgets _left = new();
    SideWidgets _right = new();

    /// <summary>Flag checkboxes kept in build order (global bits first, then the per-side bits).</summary>
    readonly List<(uint Bit, CheckBox Box)> _flagChecks = [];

    /// <summary>"Use as defaults" storage for the current session (per spec, kept on this class).</summary>
    public static RoadSnapshot? SessionDefault { get; set; }

    public RoadPropertyEditor(MapEditorController controller) {
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
    }

    /// <summary>Signs sub-dialog used by "Edit Signs" (wired by the controller).</summary>
    public SignPropertyEditor? Signs { get; set; }

    public bool IsOpen => _window?.IsOpen == true;

    public PropertyWindow? Window => _window;

    public uint OriginIndex => _originIndex;

    /// <summary>Snapshot read when the rows were last built (null when the origin is not editable).</summary>
    public RoadSnapshot? Snapshot => _snapshot;

    public string LastStatus { get; private set; } = "";

    /// <summary>Selected road type value in the "Road type" dropdown (-1 when no window).</summary>
    public int SelectedRoadNum => _roadTypeCombo?.GetSelectedId() ?? -1;

    /// <summary>Self-test: right column Quad Count is editable only when RoadType = Terrain.</summary>
    public bool RightQuadEditable => _right.QuadCount?.Editable == true;

    /// <summary>Self-test: right column Profile coef is editable only when RoadType = Terrain.</summary>
    public bool RightProfileCoefEditable => _right.ProfileCoef?.Editable == true;

    sealed class SideWidgets {
        public LineEdit? Height;
        public LineEdit? ModelDistance;
        public LineEdit? ModelOffset;
        public LineEdit? RailOffset;
        public LineEdit? QuadCount;
        public LineEdit? ProfileCoef;
        public CheckBox? ShiftModels;
        public CheckBox? InvertRailing;
        public OptionButton? ModelCombo;
        public OptionButton? RailingCombo;
        public OptionButton? TerrainShaderCombo;
        public OptionButton? ProfileCombo;
        public OptionButton? VegetationCombo;
        public OptionButton? SidewalkCombo;
        public CheckBox[] NoiseRadios = [];
        public CheckBox[] TransitionRadios = [];
        public CheckBox[] SidewalkSizeRadios = [];
    }

    // ------------------------------------------------------------------ window lifecycle

    /// <summary>Creates the floating window under the controller (idempotent).</summary>
    public void EnsureWindow(Node parent) {
        if (_window != null) {
            return;
        }

        _window = new PropertyWindow { Name = "RoadPropertyWindow" };
        parent.AddChild(_window);
        _window.SetButtons(
            (PropertyWindow.OkLabel, () => Apply(out _), true),
            ("Use as defaults", () => UseAsDefault(out _), false),
            ("Reset Stamps", () => ResetStamps(out _), false),
            ("Edit Signs", () => OpenSigns(out _), false),
            (PropertyWindow.CancelLabel, () => Cancel(), false));
        _window.Cancelled += () => Cancel();
    }

    public bool OpenForSelection(IMapEditorDocument? document, uint? originIndex, out string message) {
        EnsureWindow(_controller);
        if (document == null || originIndex is not uint index || document.GetOrigin(index) is not MbdFile.Road) {
            message = "properties: select a Road origin first";
            return false;
        }

        _document = document;
        _originIndex = index;
        BuildRows();
        _window!.Open();
        message = _snapshot != null
            ? $"properties: editing Road origin {index} (road {_snapshot.RoadNum}, flags 0x{_snapshot.Flag:X8})"
            : $"properties: Road origin {index} has no readable geometry (startIndex/endIndex invalid)";
        SetStatus(message);
        return true;
    }

    public void RefreshForSelection(IMapEditorDocument? document, uint? originIndex) {
        if (!IsOpen) {
            return;
        }

        if (document == null || originIndex is not uint index || document.GetOrigin(index) is not MbdFile.Road) {
            Cancel();
            return;
        }

        _document = document;
        _originIndex = index;
        BuildRows();
    }

    void BuildRows() {
        if (_window == null) {
            return;
        }

        _roadTypeCombo = null;
        _roadShaderCombo = null;
        _centerShaderCombo = null;
        _distanceCombo = null;
        _typeRadios = [];
        _globalChecks = [];
        _flagChecks.Clear();
        _left = new SideWidgets();
        _right = new SideWidgets();
        _snapshot = null;

        if (_document == null || !_document.TryReadRoad(_originIndex, out RoadSnapshot snapshot)) {
            _window.ResetRows(Title);
            _window.AddTextRow("Road", "Road origin is not readable (startIndex/endIndex invalid).");
            SetStatus($"road: origin {_originIndex} is not a readable Road");
            return;
        }

        _snapshot = snapshot;
        _window.ResetRows(Title);

        _roadTypeCombo = _window.AddComboRow("Road type", BuildRoadTypeOptions(snapshot.RoadNum), snapshot.RoadNum);
        _roadShaderCombo = _window.AddComboRow("Road shader", BuildMaterialOptions(DefMaterialOptions("/def/world/road.def", "material_count", i => RoadDefLoader.GetRoadMaterialPath(i)), snapshot.MatNum), snapshot.MatNum);
        // TODO(recon): 原版把中心带材质存在 road.centerNum；运行时唯一消费者是
        // RoadMeshGenerator.cs:382 → TerrainDefLoader.GetMaterialPath(centerNum)，因此这里列 terrain.def
        // 的 materialN 而不是 road.def 的 sideMat（road.def material 表只有 14 条，实测 bus1 有
        // centerNum=14，超出该表范围）。
        _centerShaderCombo = _window.AddComboRow("Center shader", BuildMaterialOptions(DefMaterialOptions("/def/world/terrain.def", "material_count", TerrainDefLoader.GetMaterialPath), snapshot.CenterNum), snapshot.CenterNum);
        _distanceCombo = _window.AddComboRow("Distance type", BuildDistanceOptions(snapshot.Distance), snapshot.Distance);

        _typeRadios = _window.AddRadioRow("Type", RoadTypeRadios, DecodeRoadType(snapshot.Flag));
        foreach (CheckBox radio in _typeRadios) {
            // 右列 Quad/Profile coef 只在 RoadType = Terrain 时可编辑（原版 0x51AAF0 三态切换）。
            radio.Toggled += pressed => {
                if (pressed) {
                    UpdateRightTerrainRowsEnabled();
                }
            };
        }

        // "Show in ui map" 反相：把该位在传入的显示 flag 里翻过来，勾选 = 位清零。
        _globalChecks = _window.AddCheckGrid(GlobalFlagOptions, snapshot.Flag ^ FlagShowInUiMap, 3);
        for (int i = 0; i < _globalChecks.Length; i++) {
            _flagChecks.Add((GlobalFlagOptions[i].Value, _globalChecks[i]));
        }

        VBoxContainer[] columns = _window.AddColumns("Left", "Right");
        BuildSide(columns[0], _left, snapshot.Left, snapshot.Flag, isLeft: true);
        BuildSide(columns[1], _right, snapshot.Right, snapshot.Flag, isLeft: false);
        UpdateRightTerrainRowsEnabled();

        SetStatus($"Road origin {_originIndex}: road {snapshot.RoadNum} " +
                  $"({RoadDefLoader.GetLook((uint)Math.Max(0, snapshot.RoadNum)).name}), " +
                  $"material {snapshot.MatNum}, center {snapshot.CenterNum}, flags 0x{snapshot.Flag:X8}");
    }

    void BuildSide(VBoxContainer column, SideWidgets widgets, RoadSideSnapshot side, uint flag, bool isLeft) {
        if (_window == null) {
            return;
        }

        // TODO(recon): 数值单位/显示格式未取证 —— recon 显示 height 是厘米，rail/model offset 与
        // model dist 内部是 0.01 m；原版对话框的显示格式还没确认，这里先按原始数值直接显示/写回。
        widgets.Height = _window.AddNumberRow(column, "Road height offset", side.Height, 0);
        widgets.ShiftModels = _window.AddCheckRow(column, "Shift models", HasFlag(flag, isLeft ? FlagLeftShiftModels : FlagRightShiftModels));
        _flagChecks.Add((isLeft ? FlagLeftShiftModels : FlagRightShiftModels, widgets.ShiftModels));
        widgets.ModelDistance = _window.AddNumberRow(column, "Model dist", side.ModelDistance, 5);
        widgets.ModelOffset = _window.AddNumberRow(column, "Model offset", side.ModelOffset, 5);
        widgets.ModelCombo = _window.AddComboRow(column, "Model", BuildModelOptions(side.ModelNum), side.ModelNum);
        widgets.InvertRailing = _window.AddCheckRow(column, "Invert railing", HasFlag(flag, isLeft ? FlagLeftInvertRailing : FlagRightInvertRailing));
        _flagChecks.Add((isLeft ? FlagLeftInvertRailing : FlagRightInvertRailing, widgets.InvertRailing));
        widgets.RailOffset = _window.AddNumberRow(column, "Railing offset", side.RailOffset, 5);
        widgets.RailingCombo = _window.AddComboRow(column, "Railing", BuildRailingOptions(side.RailNum), side.RailNum);
        widgets.TerrainShaderCombo = _window.AddComboRow(column, "Terrain shader", BuildMaterialOptions(DefMaterialOptions("/def/world/terrain.def", "material_count", TerrainDefLoader.GetMaterialPath), side.TerrMatNum), side.TerrMatNum);
        widgets.QuadCount = _window.AddNumberRow(column, "Quad Count", side.TerrQuad, 0);
        widgets.ProfileCoef = _window.AddNumberRow(column, "Profile coef", side.TerrCoef, 5);
        widgets.ProfileCombo = _window.AddComboRow(column, "Terrain profile", BuildProfileOptions(side.TerrType), side.TerrType);
        widgets.VegetationCombo = _window.AddComboRow(column, "Vegetation", BuildVegetationOptions(side.Tree), side.Tree);

        // 原版人行道下拉旁边会按当前选择置灰；这里沿用：sidewalk = 0xFFFF 时下拉禁用，Apply 保留原值。
        widgets.SidewalkCombo = _window.AddComboRow(column, "Sidewalk", BuildSidewalkOptions(side.Sidewalk), side.Sidewalk);
        if (widgets.SidewalkCombo != null) {
            widgets.SidewalkCombo.Disabled = side.Sidewalk == 0xFFFF;
        }

        widgets.NoiseRadios = _window.AddRadioRow(column, "Noise power", NoiseRadios, DecodeNoisePercent(flag, isLeft));
        widgets.TransitionRadios = _window.AddRadioRow(column, "Transition", TransitionRadios, DecodeTransitionColumns(flag, isLeft));
        widgets.SidewalkSizeRadios = _window.AddRadioRow(column, "Sidewalk size", SidewalkSizeRadios, DecodeSidewalkSize(flag, isLeft));
    }

    /// <summary>RoadType 三态单选当前值是否为 Terrain（无单选时回退到快照 flag）。</summary>
    bool IsTerrainSelected() =>
        SelectedRadioValue(_typeRadios, RoadTypeRadios, _snapshot != null ? DecodeRoadType(_snapshot.Flag) : 0) == 2;

    /// <summary>
    /// 右列 Quad Count / Profile coef 仅在 RoadType = Terrain 时可编辑（原版 0x51AAF0 按 1102/1103/1104
    /// 三态切换控件可用性）；非 Terrain 时置灰，Apply 时保留原值。
    /// </summary>
    void UpdateRightTerrainRowsEnabled() {
        bool enabled = IsTerrainSelected();
        SetRightTerrainRowEnabled(_right.QuadCount, enabled);
        SetRightTerrainRowEnabled(_right.ProfileCoef, enabled);
    }

    static void SetRightTerrainRowEnabled(LineEdit? edit, bool enabled) {
        if (edit == null) {
            return;
        }

        edit.Editable = enabled;
        edit.TooltipText = enabled ? "" : "Only editable when Road type = Terrain";
    }

    // ------------------------------------------------------------------ dropdown data

    delegate string? MaterialPathGetter(ushort matNum);

    static List<(string Text, int Value)> BuildMaterialOptions(List<(string Text, int Value)> options, int current) {
        if (options.Count == 0 || options.All(o => o.Value != current)) {
            options.Insert(0, ($"(missing) material {current}", current));
        }

        return options;
    }

    /// <summary>Lists <c>def</c> material paths (<c>material_count</c>/<c>materialN</c>) by index.</summary>
    static List<(string Text, int Value)> DefMaterialOptions(string defPath, string countKey,
        MaterialPathGetter getPath) {
        var options = new List<(string Text, int Value)>();
        int count = ReadDefCount(defPath, countKey);
        for (int i = 0; i < count; i++) {
            string? path = getPath((ushort)i);
            if (!string.IsNullOrEmpty(path)) {
                options.Add((path!, i));
            }
        }

        return options;
    }

    static List<(string Text, int Value)> BuildRoadTypeOptions(int current) {
        var options = new List<(string Text, int Value)>();
        try {
            RoadDefLoader.EnsureLoaded();
            int count = RoadDefLoader.GetLookCount();
            for (int i = 0; i < count; i++) {
                RoadLookData look = RoadDefLoader.GetLook((uint)i);
                string name = string.IsNullOrWhiteSpace(look.name) ? $"look {i}" : look.name;
                options.Add((name, i));
            }
        } catch (Exception e) {
            GD.PushWarning($"[map-editor] road look list failed: {e.Message}");
        }

        if (options.Count == 0 || options.All(o => o.Value != current)) {
            options.Insert(0, ($"(missing) road {current}", current));
        }

        return options;
    }

    static List<(string Text, int Value)> BuildModelOptions(ushort current) {
        var options = new List<(string Text, int Value)> { ("(none)", 0xFFFF) };
        try {
            ModelDefLoader.EnsureLoaded();
            for (int i = 0; i < ModelDefLoader.Count; i++) {
                ModelDefEntry? entry = ModelDefLoader.GetEntry(i);
                if (entry == null || string.IsNullOrEmpty(entry.PmdPath)) {
                    continue;
                }

                options.Add((entry.PmdPath, (int)entry.ModelNum));
            }
        } catch (Exception e) {
            GD.PushWarning($"[map-editor] model list failed: {e.Message}");
        }

        if (options.All(o => o.Value != current)) {
            options.Insert(0, ($"(missing) model {current}", current));
        }

        return options;
    }

    static List<(string Text, int Value)> BuildRailingOptions(ushort current) {
        var options = new List<(string Text, int Value)> { ("(none)", 0xFFFF) };
        int count = ReadDefCount("/def/world/railing.def", "model_count");
        try {
            var def = new DefReader("/def/world/railing.def");
            for (int i = 0; i < count; i++) {
                if (!def.keys.TryGetValue("model" + i, out string? value) || string.IsNullOrWhiteSpace(value)) {
                    continue;
                }

                string path = value.Trim().Trim('"').Trim();
                if (path.Length > 0) {
                    options.Add((path, i));
                }
            }
        } catch (Exception e) {
            GD.PushWarning($"[map-editor] railing list failed: {e.Message}");
        }

        if (options.All(o => o.Value != current)) {
            options.Insert(0, ($"(missing) railing {current}", current));
        }

        return options;
    }

    static List<(string Text, int Value)> BuildProfileOptions(ushort current) {
        var options = new List<(string Text, int Value)>();
        int count = ReadDefCount("/def/world/terrain.def", "profile_count");
        for (int i = 0; i < count; i++) {
            string name = TerrainDefLoader.GetProfile((ushort)i).name;
            options.Add((string.IsNullOrWhiteSpace(name) ? $"profile {i}" : name, i));
        }

        if (options.All(o => o.Value != current)) {
            options.Insert(0, ($"(missing) profile {current}", current));
        }

        return options;
    }

    static List<(string Text, int Value)> BuildVegetationOptions(ushort current) {
        var options = new List<(string Text, int Value)> { ("(none)", 0xFFFF) };
        try {
            VegetationScheme[] schemes = VegetationDefLoader.Def.Schemes;
            for (int i = 0; i < schemes.Length; i++) {
                VegetationScheme? scheme = schemes[i];
                if (scheme == null) {
                    continue;
                }

                string name = string.IsNullOrWhiteSpace(scheme.Name) ? $"scheme {i}" : scheme.Name;
                options.Add((name, i));
            }
        } catch (Exception e) {
            GD.PushWarning($"[map-editor] vegetation list failed: {e.Message}");
        }

        if (options.All(o => o.Value != current)) {
            options.Insert(0, ($"(missing) vegetation {current}", current));
        }

        return options;
    }

    static List<(string Text, int Value)> BuildSidewalkOptions(ushort current) {
        var options = new List<(string Text, int Value)> { ("(none)", 0xFFFF) };
        int count = ReadDefCount("/def/world/road.def", "sidewalk_material_count");
        for (int i = 0; i < count; i++) {
            string? path = RoadDefLoader.GetSidewalkMaterialPath((ushort)i);
            if (!string.IsNullOrEmpty(path)) {
                options.Add((path!, i));
            }
        }

        if (options.All(o => o.Value != current)) {
            options.Insert(0, ($"(missing) sidewalk {current}", current));
        }

        return options;
    }

    static List<(string Text, int Value)> BuildDistanceOptions(byte distance) {
        var options = new List<(string Text, int Value)> {
            ("Near", 1), ("Medium", 2), ("Far", 3),
        };
        if (options.All(o => o.Value != distance)) {
            options.Insert(0, ($"(unset) {distance}", distance));
        }

        return options;
    }

    static int ReadDefCount(string defPath, string countKey) {
        try {
            var def = new DefReader(defPath);
            if (def.keys.TryGetValue(countKey, out string? text)
                && int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int count)) {
                return Math.Max(0, count);
            }
        } catch (Exception e) {
            GD.PushWarning($"[map-editor] {defPath} {countKey} failed: {e.Message}");
        }

        return 0;
    }

    // ------------------------------------------------------------------ flag decoding / encoding

    static bool HasFlag(uint flag, uint bit) => (flag & bit) != 0;

    static int DecodeRoadType(uint flag) {
        if (HasFlag(flag, FlagCityRoad)) {
            return 1;
        }

        return HasFlag(flag, FlagTerrain) ? 2 : 0;
    }

    /// <summary>0 = 0%, 50 = 50%, 100 = 100% (原版：00% = 只置 0x02，50% = 只置 0x01，100% = 位对清零)。</summary>
    static int DecodeNoisePercent(uint flag, bool isLeft) {
        uint bits = isLeft ? flag & 0x03u : flag & 0x0Cu;
        if (bits == 0) {
            return 100;
        }

        uint zero = isLeft ? FlagLeftNoise00 : FlagRightNoise00;
        return (bits & zero) != 0 ? 0 : 50;
    }

    static uint EncodeNoisePercent(int percent, bool isLeft) => percent switch {
        0 => isLeft ? FlagLeftNoise00 : FlagRightNoise00,
        50 => isLeft ? FlagLeftNoise50 : FlagRightNoise50,
        _ => 0u,
    };

    /// <summary>过渡列数：4 / 8 / 16（16 = 两位都清零）。</summary>
    static int DecodeTransitionColumns(uint flag, bool isLeft) {
        if (isLeft) {
            return HasFlag(flag, FlagLeftTrans8) ? 8 : HasFlag(flag, FlagLeftTrans4) ? 4 : 16;
        }

        return HasFlag(flag, FlagRightTrans8) ? 8 : HasFlag(flag, FlagRightTrans4) ? 4 : 16;
    }

    static uint EncodeTransitionColumns(int columns, bool isLeft) => columns switch {
        4 => isLeft ? FlagLeftTrans4 : FlagRightTrans4,
        8 => isLeft ? FlagLeftTrans8 : FlagRightTrans8,
        _ => 0u,
    };

    /// <summary>
    /// 人行道宽度：0 / 2 / 8 / 12 m。原版只有 2m/8m/12m 三个静态标签，但 4 个状态里两位都置 =
    /// 0 m（<c>Road.SidewalkWidthL/R</c> 按两侧位都置返回 0），因此这里第 4 个选项补 0 m。
    /// </summary>
    static int DecodeSidewalkSize(uint flag, bool isLeft) {
        uint bits = isLeft ? flag & 0x0300u : flag & 0x0C00u;
        if (bits == 0) {
            return 8;
        }

        if (isLeft) {
            if (bits == 0x0300u) {
                return 0;
            }

            return HasFlag(flag, FlagLeftSidewalk12) ? 12 : 2;
        }

        if (bits == 0x0C00u) {
            return 0;
        }

        return HasFlag(flag, FlagRightSidewalk12) ? 12 : 2;
    }

    static uint EncodeSidewalkSize(int meters, bool isLeft) => isLeft ? meters switch {
        0 => FlagLeftSidewalk02 | FlagLeftSidewalk12,
        2 => FlagLeftSidewalk02,
        12 => FlagLeftSidewalk12,
        _ => 0u,
    } : meters switch {
        0 => FlagRightSidewalk02 | FlagRightSidewalk12,
        2 => FlagRightSidewalk02,
        12 => FlagRightSidewalk12,
        _ => 0u,
    };

    // ------------------------------------------------------------------ edits

    /// <summary>Reads the widgets into a <see cref="RoadEdit"/> (finite/range checked locally).</summary>
    public bool TryBuildEdit(out RoadEdit edit, out string error) {
        edit = new RoadEdit();
        error = "";
        if (_snapshot == null) {
            error = "road: not a readable Road origin";
            return false;
        }

        if (!TryReadSide(_left, _snapshot.Left, isLeft: true, out RoadSideEdit left, out error)
            || !TryReadSide(_right, _snapshot.Right, isLeft: false, out RoadSideEdit right, out error)) {
            return false;
        }

        uint flag = _snapshot.Flag;
        int type = SelectedRadioValue(_typeRadios, RoadTypeRadios, DecodeRoadType(flag));
        flag = (flag & ~MaskType) | type switch {
            1 => FlagCityRoad,
            2 => FlagTerrain,
            _ => 0u,
        };

        for (int i = 0; i < _globalChecks.Length; i++) {
            uint bit = GlobalFlagOptions[i].Value;
            bool pressed = _globalChecks[i].ButtonPressed;
            // "Show in ui map" 反相：勾选 = 清位，未勾选 = 置位（其余复选正常）。
            bool bitSet = bit == FlagShowInUiMap ? !pressed : pressed;
            flag = bitSet ? flag | bit : flag & ~bit;
        }

        flag = (_left.ShiftModels?.ButtonPressed == true ? flag | FlagLeftShiftModels : flag & ~FlagLeftShiftModels);
        flag = (_right.ShiftModels?.ButtonPressed == true ? flag | FlagRightShiftModels : flag & ~FlagRightShiftModels);
        flag = (_left.InvertRailing?.ButtonPressed == true
            ? flag | FlagLeftInvertRailing
            : flag & ~FlagLeftInvertRailing);
        flag = (_right.InvertRailing?.ButtonPressed == true
            ? flag | FlagRightInvertRailing
            : flag & ~FlagRightInvertRailing);
        flag = (flag & ~0x03u) | EncodeNoisePercent(SelectedRadioValue(_left.NoiseRadios, NoiseRadios, 100), true);
        flag = (flag & ~0x0Cu) | EncodeNoisePercent(SelectedRadioValue(_right.NoiseRadios, NoiseRadios, 100), false);
        flag = (flag & ~0x30u) | EncodeTransitionColumns(SelectedRadioValue(_left.TransitionRadios, TransitionRadios, 16), true);
        flag = (flag & ~0xC0u) | EncodeTransitionColumns(SelectedRadioValue(_right.TransitionRadios, TransitionRadios, 16), false);
        flag = (flag & ~0x0300u) | EncodeSidewalkSize(SelectedRadioValue(_left.SidewalkSizeRadios, SidewalkSizeRadios, 8), true);
        flag = (flag & ~0x0C00u) | EncodeSidewalkSize(SelectedRadioValue(_right.SidewalkSizeRadios, SidewalkSizeRadios, 8), false);

        edit = new RoadEdit {
            RoadNum = _roadTypeCombo?.GetSelectedId() ?? _snapshot.RoadNum,
            MatNum = _roadShaderCombo?.GetSelectedId() ?? _snapshot.MatNum,
            CenterNum = (ushort)Math.Clamp(_centerShaderCombo?.GetSelectedId() ?? _snapshot.CenterNum, 0, ushort.MaxValue),
            Flag = flag,
            Distance = (byte)Math.Clamp(_distanceCombo?.GetSelectedId() ?? _snapshot.Distance, 0, byte.MaxValue),
            Left = left,
            Right = right,
        };
        return true;
    }

    bool TryReadSide(SideWidgets widgets, RoadSideSnapshot original, bool isLeft, out RoadSideEdit side,
        out string error) {
        side = new RoadSideEdit();
        error = "";
        string label = isLeft ? "Left" : "Right";
        if (!TryParseUInt32(widgets.Height, $"{label} Road height offset", out uint height, out error)
            || !TryParseUInt16(widgets.ModelDistance, $"{label} Model dist", out ushort modelDistance, out error)
            || !TryParseInt16(widgets.ModelOffset, $"{label} Model offset", out short modelOffset, out error)
            || !TryParseInt16(widgets.RailOffset, $"{label} Railing offset", out short railOffset, out error)
            || !TryParseUInt16(widgets.QuadCount, $"{label} Quad Count", out ushort quadCount, out error)
            || !TryParseFloat(widgets.ProfileCoef, $"{label} Profile coef", out float coef, out error)) {
            return false;
        }

        // 未改动的数值行必须原样写回：5 位小数的显示文本会截断 float 尾数（Profile coef 常见
        // 2.0000002 → "2.00000"），所以当文本框仍等于加载值的渲染结果时沿用快照原值。
        height = PreserveUInt(widgets.Height, original.Height, 0, height);
        coef = PreserveFloat(widgets.ProfileCoef, original.TerrCoef, 5, coef);
        quadCount = (ushort)PreserveUInt(widgets.QuadCount, original.TerrQuad, 0, quadCount);

        // 右列 Quad Count / Profile coef 只在 RoadType = Terrain 时可编辑（原版 1102/1103/1104 三态
        // 切换控件可用性）；非 Terrain 时即使文本框被改过也不写，保留快照原值。
        if (!isLeft && !IsTerrainSelected()) {
            quadCount = original.TerrQuad;
            coef = original.TerrCoef;
        }

        // 右列 Quad Count 上限 64（原版 1002 EN_CHANGE 处理：> 0x40 → 0x40；左列不钳）。
        if (!isLeft && quadCount > RightQuadCountMax) {
            quadCount = RightQuadCountMax;
        }

        if (!TryComboId(widgets.ModelCombo, out int modelNum, out error)
            || !TryComboId(widgets.RailingCombo, out int railNum, out error)
            || !TryComboId(widgets.TerrainShaderCombo, out int terrMat, out error)
            || !TryComboId(widgets.ProfileCombo, out int terrType, out error)
            || !TryComboId(widgets.VegetationCombo, out int tree, out error)) {
            error = $"road: {label} {error}";
            return false;
        }

        // Sidewalk combo 在 0xFFFF（无）时按原版置灰，Apply 不写该字段（保留原值）。
        ushort sidewalk = original.Sidewalk;
        if (widgets.SidewalkCombo?.Disabled != true && TryComboId(widgets.SidewalkCombo, out int sidewalkNum, out error)) {
            sidewalk = (ushort)Math.Clamp(sidewalkNum, 0, ushort.MaxValue);
        }

        side = new RoadSideEdit {
            RailNum = (ushort)Math.Clamp(railNum, 0, ushort.MaxValue),
            RailOffset = railOffset,
            ModelNum = (ushort)Math.Clamp(modelNum, 0, ushort.MaxValue),
            ModelOffset = modelOffset,
            ModelDistance = modelDistance,
            TerrMatNum = (ushort)Math.Clamp(terrMat, 0, ushort.MaxValue),
            TerrQuad = quadCount,
            TerrType = (ushort)Math.Clamp(terrType, 0, ushort.MaxValue),
            TerrCoef = coef,
            Tree = (ushort)Math.Clamp(tree, 0, ushort.MaxValue),
            Sidewalk = sidewalk,
            Height = height,
        };
        return true;
    }

    static bool TryComboId(OptionButton? combo, out int value, out string error) {
        error = "";
        if (combo == null) {
            value = -1;
            error = "dropdown missing";
            return false;
        }

        value = combo.GetSelectedId();
        return true;
    }

    static string FormatNumber(float value, int decimals) =>
        value.ToString("F" + decimals, CultureInfo.InvariantCulture);

    static bool IsUnchangedText(LineEdit? edit, float original, int decimals) =>
        edit != null && string.Equals(edit.Text.Trim(), FormatNumber(original, decimals), StringComparison.Ordinal);

    static float PreserveFloat(LineEdit? edit, float original, int decimals, float parsed) =>
        IsUnchangedText(edit, original, decimals) ? original : parsed;

    static uint PreserveUInt(LineEdit? edit, uint original, int decimals, uint parsed) =>
        IsUnchangedText(edit, (float)original, decimals) ? original : parsed;

    static int SelectedRadioValue(CheckBox[] boxes, (string Text, int Value)[] options, int fallback) {        for (int i = 0; i < boxes.Length && i < options.Length; i++) {
            if (boxes[i].ButtonPressed) {
                return options[i].Value;
            }
        }

        return fallback;
    }

    static bool TryParseUInt32(LineEdit? edit, string field, out uint value, out string error) {
        value = 0;
        error = "";
        if (!TryParseNumber(edit, field, out float number, out error)) {
            return false;
        }

        if (number < 0f || number > uint.MaxValue) {
            error = $"road: {field} out of range 0..{uint.MaxValue} ('{edit?.Text}')";
            return false;
        }

        value = (uint)Math.Round(number);
        return true;
    }

    static bool TryParseUInt16(LineEdit? edit, string field, out ushort value, out string error) {
        value = 0;
        error = "";
        if (!TryParseNumber(edit, field, out float number, out error)) {
            return false;
        }

        if (number < 0f || number > ushort.MaxValue) {
            error = $"road: {field} out of range 0..{ushort.MaxValue} ('{edit?.Text}')";
            return false;
        }

        value = (ushort)Math.Round(number);
        return true;
    }

    static bool TryParseInt16(LineEdit? edit, string field, out short value, out string error) {
        value = 0;
        error = "";
        if (!TryParseNumber(edit, field, out float number, out error)) {
            return false;
        }

        if (number < short.MinValue || number > short.MaxValue) {
            error = $"road: {field} out of range {short.MinValue}..{short.MaxValue} ('{edit?.Text}')";
            return false;
        }

        value = (short)Math.Round(number);
        return true;
    }

    static bool TryParseFloat(LineEdit? edit, string field, out float value, out string error) {
        value = 0f;
        return TryParseNumber(edit, field, out value, out error);
    }

    static bool TryParseNumber(LineEdit? edit, string field, out float value, out string error) {
        value = 0f;
        error = "";
        string text = edit?.Text.Trim() ?? "";
        if (!float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value)) {
            error = $"road: {field} is not a number ('{text}')";
            return false;
        }

        if (!float.IsFinite(value)) {
            error = $"road: {field} is not finite ('{text}')";
            return false;
        }

        return true;
    }

    // ------------------------------------------------------------------ actions

    /// <summary>Applies the edited fields through <see cref="IMapEditorDocument.ApplyRoadEdit"/> and closes the dialog.</summary>
    public bool Apply(out string message) {
        if (!IsOpen) {
            message = "properties: window is not open";
            return false;
        }

        if (_snapshot == null || _document == null) {
            message = "properties: not a readable Road origin";
            SetStatus(message);
            return false;
        }

        if (!TryBuildEdit(out RoadEdit edit, out string error)) {
            message = error;
            SetStatus(error);
            _controller.SetStatus(error, false);
            return false;
        }

        bool applied;
        try {
            applied = _document.ApplyRoadEdit(_originIndex, edit);
        } catch (Exception e) {
            message = $"road: apply failed: {e.Message}";
            SetStatus(message);
            _controller.SetStatus(message, false);
            return false;
        }

        if (!applied) {
            message = "road: no changes to apply";
            SetStatus(message);
            _window?.CloseSilently();
            return true;
        }

        message = $"road: applied origin {_originIndex} (road {edit.RoadNum}, material {edit.MatNum}, " +
                  $"center {edit.CenterNum}, flags 0x{edit.Flag:X8})";
        LastStatus = message;
        _controller.SetStatus(message, true);
        _window?.CloseSilently();
        return true;
    }

    /// <summary>Stores the current fields as this session's Road defaults (Use as defaults).</summary>
    public bool UseAsDefault(out string message) {
        if (!IsOpen || _snapshot == null) {
            message = "properties: Use as defaults is only available for a readable Road origin";
            SetStatus(message);
            return false;
        }

        if (!TryBuildEdit(out RoadEdit edit, out string error)) {
            message = error;
            SetStatus(error);
            return false;
        }

        SessionDefault = new RoadSnapshot {
            OriginIndex = _snapshot.OriginIndex,
            NodeIndex = _snapshot.NodeIndex,
            RoadNum = edit.RoadNum,
            MatNum = edit.MatNum,
            CenterNum = edit.CenterNum,
            Flag = edit.Flag,
            Distance = edit.Distance,
            StartIndex = _snapshot.StartIndex,
            EndIndex = _snapshot.EndIndex,
            Tangent = _snapshot.Tangent,
            Unknown = _snapshot.Unknown,
            Left = ToSnapshot(edit.Left),
            Right = ToSnapshot(edit.Right),
            Signs = _snapshot.Signs,
        };
        message = "road defaults stored";
        SetStatus(message);
        _controller.SetStatus(message, true);
        return true;
    }

    static RoadSideSnapshot ToSnapshot(RoadSideEdit edit) => new() {
        RailNum = edit.RailNum,
        RailOffset = edit.RailOffset,
        ModelNum = edit.ModelNum,
        ModelOffset = edit.ModelOffset,
        ModelDistance = edit.ModelDistance,
        TerrMatNum = edit.TerrMatNum,
        TerrQuad = edit.TerrQuad,
        TerrType = edit.TerrType,
        TerrCoef = edit.TerrCoef,
        Tree = edit.Tree,
        Sidewalk = edit.Sidewalk,
        Height = edit.Height,
    };

    /// <summary>Resets the road brush/stamp data (original "Reset Stamps").</summary>
    public bool ResetStamps(out string message) {
        // Brush records are {material, stamp template, t column, signed n row}; the document model
        // already round-trips them, but there is no bulk clear/write API for the brush list yet.
        // Keep the document unchanged and surface the reason instead of swallowing the click.
        message = "road: Reset Stamps is not implemented yet (Road.brushs clear/write API missing)";
        SetStatus(message);
        _controller.SetStatus(message, false);
        return false;
    }

    /// <summary>Opens the Signs dialog for this road.</summary>
    public bool OpenSigns(out string message) {
        if (Signs == null) {
            message = "signs: sign editor unavailable";
            SetStatus(message);
            return false;
        }

        bool opened = Signs.OpenForSelection(_document, _originIndex, out message);
        if (opened) {
            message = $"signs: editing road origin {_originIndex}";
        }

        SetStatus(message);
        return opened;
    }

    /// <summary>Closes the dialog without touching the document (Cancel/Esc/close button).</summary>
    public bool Cancel() {
        if (!IsOpen) {
            return false;
        }

        _window?.CloseSilently();
        SetStatus("properties: cancelled");
        _controller.SetStatus("properties: cancelled", true);
        return true;
    }

    void SetStatus(string text) {
        LastStatus = text;
        _window?.SetStatus(text);
    }

    // ------------------------------------------------------------------ self-test helpers

    /// <summary>Self-test: selects a road type value in the "Road type" dropdown (false when not present).</summary>
    public bool SetRoadNumForTest(int roadNum) => SelectComboValue(_roadTypeCombo, roadNum);

    /// <summary>Self-test: sets one of the flag checkboxes by flag bit (global or per-side).</summary>
    public bool SetFlagCheckForTest(uint bit, bool pressed) {
        foreach ((uint flagBit, CheckBox box) in _flagChecks) {
            if (flagBit == bit) {
                box.ButtonPressed = pressed;
                return true;
            }
        }

        return false;
    }

    static bool SelectComboValue(OptionButton? combo, int value) {
        if (combo == null) {
            return false;
        }

        for (int i = 0; i < combo.ItemCount; i++) {
            if (combo.GetItemId(i) == value) {
                combo.Select(i);
                return true;
            }
        }

        return false;
    }

    /// <summary>Self-test: current pressed state of a global flag checkbox ("Show in ui map" is inverted).</summary>
    public bool GlobalCheckboxPressedForTest(uint bit) {
        for (int i = 0; i < _globalChecks.Length && i < GlobalFlagOptions.Length; i++) {
            if (GlobalFlagOptions[i].Value == bit) {
                return _globalChecks[i].ButtonPressed;
            }
        }

        return false;
    }

    /// <summary>Self-test: selects a "Type" radio value (Road=0 / City road=1 / Terrain=2).</summary>
    public bool SetRoadTypeForTest(int roadType) {
        int target = -1;
        for (int i = 0; i < _typeRadios.Length && i < RoadTypeRadios.Length; i++) {
            if (RoadTypeRadios[i].Value == roadType) {
                target = i;
                break;
            }
        }

        if (target < 0) {
            return false;
        }

        // ButtonGroup 在程序化赋值时不一定自动弹起其它按钮，先逐个清空再按下目标。
        foreach (CheckBox radio in _typeRadios) {
            radio.ButtonPressed = false;
        }

        _typeRadios[target].ButtonPressed = true;
        return true;
    }

    /// <summary>Self-test: writes a raw "Quad Count" value into one side (used for the 64 clamp check).</summary>
    public bool SetSideQuadCountForTest(bool left, int value) {
        LineEdit? edit = left ? _left.QuadCount : _right.QuadCount;
        if (edit == null) {
            return false;
        }

        edit.Text = value.ToString(CultureInfo.InvariantCulture);
        return true;
    }
}
