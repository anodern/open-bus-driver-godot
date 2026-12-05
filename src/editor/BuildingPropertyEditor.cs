using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using BusDriver.Core;
using BusDriver.Core.Editor;
using BusDriver.Core.fs;
using Godot;

namespace BusDriver.Editor;

/// <summary>
/// Buildings Edge Properties dialog (original editor). Edits one <see cref="MbdFile.Building"/>
/// origin: the building scheme, the optional "First Building" override (model + material look), the
/// random seed, the "No Acc" flag and the distance type.
///
/// <para><b>Original field mapping</b> (see <c>docs/building-generation.md</c> §Data Sources, which
/// records the fields the original dialog exposes, and <c>src/world/BuildingSpawner.cs</c> for the
/// runtime consumers):</para>
/// <list type="bullet">
/// <item><c>buildingNum</c> — "Buildings scheme" (scheme/category id; also the chain-grouping key).</item>
/// <item><c>firstBuilding</c> — "First Building" model index into <c>building.def</c> (0xFFFFFFFF = none).
/// The spawner only honours values ≤ 255.</item>
/// <item><c>fbLook</c> — material look of that first-piece model (index into the PMD look table;
/// 0xFFFFFFFF = default 0).</item>
/// <item><c>seed</c> — "Rnd seed" (u32).</item>
/// <item><c>flag bit0</c> — "No Acc": disables the <c>accN</c> composites of composite buildings
/// (<c>BuildingSpawner</c>: <c>includeAcc = !GameFlags.GetFlag(flag, 1u)</c>).</item>
/// <item><c>distance</c> — "Distance type" (0..3).</item>
/// </list>
///
/// <para><b>Buildings scheme.</b> <c>building.def</c> carries <c>scheme_count:65</c> and
/// <c>scheme%d:"&lt;name&gt; | &lt;model_idx&gt;-&lt;model_idx&gt;…"</c> (parsed by
/// <see cref="BuildingDefLoader.Schemes"/>). The scheme row writes the origin's u32 scheme field
/// (<c>buildingNum</c>) and, because the piece list depends on the scheme, pressing OK after changing
/// it (or the Rnd seed) regenerates <c>models[]</c>/<c>adds[]</c>/<c>float1</c> with
/// <see cref="BuildingSchemeGenerator"/> (see <c>docs/building-generation.md</c> §3.2/§3.7).
/// Changing First Building / Look / No Acc does <b>not</b> regenerate: those fields are consumed by
/// the spawner directly, so the stored sequence stays untouched.</para>
///
/// <para><b>Editing model.</b> The window has OK / Use as defaults / Cancel. OK applies immediately
/// through <c>IMapEditorDocument.ApplyBuildingEdit</c> and closes on success; a validation failure keeps
/// the dialog open and reports the reason in the status line. <c>index0..3</c> / <c>length</c> are
/// structural and round-trip unchanged; <c>float1</c> is rewritten when the sequence is regenerated.</para>
/// </summary>
public sealed class BuildingPropertyEditor : IOriginPropertyPage {
    public const string Title = "Buildings Edge Properties";

    /// <summary>Sentinel stored in <c>firstBuilding</c>/<c>fbLook</c> meaning "none".</summary>
    public const uint NoneIndex = 0xFFFFFFFFu;

    /// <summary>Flag bit 0 = "No Acc" (see <c>BuildingSpawner</c>: <c>!GameFlags.GetFlag(flag, 1u)</c>).</summary>
    public const uint NoAccFlag = 0x00000001u;

    /// <summary>The spawner only honours <c>firstBuilding ≤ byte.MaxValue</c>; keep the dialog inside that range.</summary>
    public const int MaxFirstBuildingModel = byte.MaxValue;

    /// <summary>
    /// Combo id for "Generic / no explicit value" (maps to <see cref="NoneIndex"/> on apply).
    /// Godot's <c>OptionButton.AddItem(text, -1)</c> re-assigns the id to the item index, so the dialog
    /// uses explicit out-of-range ids for its "no value" entries instead of -1.
    /// </summary>
    const int NoneItemId = 1 << 20;

    /// <summary>Combo id for "value not in building.def — keep the raw uint when untouched".</summary>
    const int KeepRawItemId = (1 << 20) + 1;

    /// <summary>Combo id for the Look "Default" entry (writes <see cref="NoneIndex"/>).</summary>
    const int LookDefaultItemId = (1 << 20) + 2;

    static readonly (string Text, int Value)[] DistanceOptions = [
        ("Type 0", 0), ("Type 1", 1), ("Type 2", 2), ("Type 3", 3),
    ];

    // Static game-data tables (immutable for the whole session, like the other def loaders).
    static IReadOnlyList<BuildingSchemeDef>? _schemes;
    static List<FirstBuildingChoice>? _firstBuildingChoices;
    static readonly Dictionary<string, List<(string Name, int Index)>> LookNameCache = new(StringComparer.Ordinal);

    sealed class FirstBuildingChoice {
        public int ModelIndex;
        public BuildingDefEntry Entry = new();
    }

    readonly MapEditorController _controller;
    PropertyWindow? _window;
    IMapEditorDocument? _document;
    uint _originIndex;
    BuildingSnapshot? _snapshot;
    bool _suppressSignals;

    BuildingModelSnapshot[] _models = [];
    BuildingAddSnapshot[] _adds = [];
    string _rebuildNote = "";

    OptionButton? _schemeCombo;
    OptionButton? _firstBuildingCombo;
    OptionButton? _lookCombo;
    LineEdit? _seedEdit;
    CheckBox? _noAccCheck;
    OptionButton? _distanceCombo;
    Label? _edgeLabel;
    Label? _modelLabel;
    List<(string Name, int Index)> _lookChoices = [];

    public BuildingPropertyEditor(MapEditorController controller) {
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
    }

    public bool IsOpen => _window?.IsOpen == true;

    public PropertyWindow? Window => _window;

    public uint OriginIndex => _originIndex;

    public string LastStatus { get; private set; } = "";

    /// <summary>Session defaults stored by "Use as defaults" (consumed by future dialogs).</summary>
    public static BuildingSnapshot? SessionDefault { get; set; }

    // ------------------------------------------------------------------ diagnostics (self-test)

    public OptionButton? SchemeCombo => _schemeCombo;

    public OptionButton? FirstBuildingCombo => _firstBuildingCombo;

    public OptionButton? LookCombo => _lookCombo;

    public LineEdit? SeedEdit => _seedEdit;

    public CheckBox? NoAccCheck => _noAccCheck;

    public OptionButton? DistanceCombo => _distanceCombo;

    public Label? EdgeIndexLabel => _edgeLabel;

    public Label? ModelSequenceLabel => _modelLabel;

    /// <summary>Number of building schemes declared by <c>building.def</c> (0 when the def is unavailable).</summary>
    public int SchemeCount {
        get {
            EnsureSchemes();
            return _schemes?.Count ?? 0;
        }
    }

    /// <summary>Look option ids currently offered by the Look dropdown (-1 = default/none).</summary>
    public IReadOnlyList<int> LookOptionIds {
        get {
            if (_lookChoices.Count == 0) {
                return [];
            }

            return _lookChoices.Select(choice => choice.Index).ToArray();
        }
    }

    /// <summary>Selected material look id (-1 when the row sits on "Default"/"(no model)").</summary>
    public int SelectedLookId {
        get {
            if (_lookCombo == null) {
                return -1;
            }

            int id = _lookCombo.GetSelectedId();
            return id == LookDefaultItemId ? -1 : id;
        }
    }

    /// <summary>Selects a scheme by its def index (self-test; also triggers the model-sequence rewrite).</summary>
    public bool SelectScheme(int schemeIndex) {
        if (_schemeCombo == null) {
            return false;
        }

        int index = _schemeCombo.GetItemIndex(schemeIndex);
        if (index < 0) {
            return false;
        }

        _schemeCombo.Select(index);
        OnSchemeChanged();
        return true;
    }

    /// <summary>Selects a First Building model by its building.def index (-1 = "Generic", self-test).</summary>
    public bool SelectFirstBuilding(int modelIndex) {
        if (_firstBuildingCombo == null) {
            return false;
        }

        int comboId = modelIndex < 0 ? NoneItemId : modelIndex;
        int index = _firstBuildingCombo.GetItemIndex(comboId);
        if (index < 0) {
            return false;
        }

        _firstBuildingCombo.Select(index);
        OnFirstBuildingChanged();
        return true;
    }

    /// <summary>Selects a material look id (-1 = default) in the Look dropdown (self-test).</summary>
    public bool SelectLook(int lookId) {
        if (_lookCombo == null) {
            return false;
        }

        int comboId = lookId < 0 ? LookDefaultItemId : lookId;
        int index = _lookCombo.GetItemIndex(comboId);
        if (index < 0) {
            return false;
        }

        _lookCombo.Select(index);
        return true;
    }

    // ------------------------------------------------------------------ lifecycle

    /// <summary>Creates the floating window under the controller (idempotent).</summary>
    public void EnsureWindow(Node parent) {
        if (_window != null) {
            return;
        }

        _window = new PropertyWindow { Name = "BuildingPropertyWindow" };
        parent.AddChild(_window);
        _window.SetButtons(
            (PropertyWindow.OkLabel, () => Apply(out _), true),
            ("Use as defaults", () => UseAsDefault(out _), false),
            (PropertyWindow.CancelLabel, () => Cancel(), false));
        _window.Cancelled += OnCancelled;
    }

    void OnCancelled() => Cancel();

    public bool OpenForSelection(IMapEditorDocument? document, uint? originIndex, out string message) {
        EnsureWindow(_controller);
        if (document == null || originIndex is not uint index || document.GetOrigin(index) is not MbdFile.Building) {
            message = "properties: select a Building origin first";
            return false;
        }

        _document = document;
        _originIndex = index;
        BuildRows();
        _window!.Open();
        message = $"properties: editing Building origin {index}";
        SetStatus(message);
        return true;
    }

    public void RefreshForSelection(IMapEditorDocument? document, uint? originIndex) {
        if (!IsOpen) {
            return;
        }

        if (document == null || originIndex is not uint index || document.GetOrigin(index) is not MbdFile.Building) {
            Cancel();
            return;
        }

        _document = document;
        _originIndex = index;
        BuildRows();
    }

    public bool Cancel() {
        bool wasOpen = _window?.IsOpen == true;
        _window?.CloseSilently();
        if (wasOpen) {
            SetStatus("building: cancelled");
            _controller.SetStatus("building: cancelled", true);
        }

        return wasOpen;
    }

    // ------------------------------------------------------------------ schema

    void BuildRows() {
        if (_window == null || _document == null) {
            return;
        }

        ResetFieldRefs();
        _snapshot = null;
        _models = [];
        _adds = [];
        _window.ResetRows(Title);

        if (!_document.TryReadBuilding(_originIndex, out BuildingSnapshot snapshot)) {
            _window.AddTextRow("Building", "Building schema unavailable for this origin.");
            SetStatus($"building: origin {_originIndex} could not be read");
            return;
        }

        _snapshot = snapshot;
        _models = (BuildingModelSnapshot[])snapshot.Models.Clone();
        _adds = (BuildingAddSnapshot[])snapshot.Adds.Clone();

        EnsureSchemes();

        // Buildings scheme (building.def scheme%d) ↔ the origin's u32 scheme field (<c>buildingNum</c>).
        // OK regenerates models[]/adds[] when the scheme or the seed changes (the piece list is derived
        // from scheme + seed + length); the current sequence is only displayed here.
        List<(string Text, int Value)> schemeOptions = BuildSchemeOptions(snapshot.BuildingNum, out int selectedScheme);
        _schemeCombo = _window.AddComboRow("Buildings scheme", schemeOptions, selectedScheme);

        // First Building group: optional first-piece model override + its material look.
        VBoxContainer group = _window.AddGroupRow("First Building");
        List<(string Text, int Value)> firstBuildingOptions = BuildFirstBuildingOptions(snapshot.FirstBuilding,
            out int selectedFirstBuilding);
        _firstBuildingCombo = _window.AddComboRow(group, "First Building", firstBuildingOptions, selectedFirstBuilding);
        _firstBuildingCombo.ItemSelected += _ => OnFirstBuildingChanged();
        _schemeCombo.ItemSelected += _ => UpdateModelLabel();

        _lookCombo = _window.AddComboRow(group, "Look", [("Default", -1)], -1);
        RebuildLookOptions(snapshot.FbLook);

        // Rnd seed: keep the exact u32 text (AddNumberRow formats a float, which would lose large seeds).
        _seedEdit = _window.AddNumberRow("Rnd seed", 0f, 0);
        _seedEdit.Text = snapshot.Seed.ToString(CultureInfo.InvariantCulture);

        _noAccCheck = _window.AddCheckRow("No Acc", (snapshot.Flag & NoAccFlag) != 0);
        _distanceCombo = _window.AddComboRow("Distance type", DistanceOptions, snapshot.Distance);

        // UNKNOWN(recon U1): the original "Edge index" getter is not identified; buildingNum is the
        // closest authored edge id (index0 is the referenced node index, not an edge number).
        _edgeLabel = _window.AddTextRow("Edge index",
            string.Create(CultureInfo.InvariantCulture, $"{snapshot.BuildingNum}    length : {snapshot.Length:F2} m"));
        _modelLabel = _window.AddTextRow("Model sequence", DescribeModels());
        UpdateModelLabel();
    }

    void ResetFieldRefs() {
        _schemeCombo = null;
        _firstBuildingCombo = null;
        _lookCombo = null;
        _seedEdit = null;
        _noAccCheck = null;
        _distanceCombo = null;
        _edgeLabel = null;
        _modelLabel = null;
        _lookChoices = [];
    }

    void OnSchemeChanged() {
        if (_suppressSignals || _schemeCombo == null) {
            return;
        }

        // The scheme is written on OK; when it changed, OK also rebuilds the piece list from the
        // scheme + seed + edge length. The label keeps showing the stored sequence until then.
        UpdateModelLabel();
    }

    void OnFirstBuildingChanged() {
        if (_suppressSignals) {
            return;
        }

        // The look row lists the selected model's PMD looks; preselect the model's def default look.
        int defaultLook = -1;
        int firstBuildingId = _firstBuildingCombo?.GetSelectedId() ?? -1;
        if (firstBuildingId >= 0 && firstBuildingId <= MaxFirstBuildingModel) {
            BuildingDefEntry? entry = BuildingDefLoader.GetModel((byte)firstBuildingId);
            if (entry != null) {
                defaultLook = entry.LookIndex;
            }
        }

        RebuildLookOptions(defaultLook >= 0 ? (uint)defaultLook : NoneIndex);
    }

    void UpdateModelLabel() {
        if (_modelLabel != null) {
            _modelLabel.Text = DescribeModels();
        }
    }

    string DescribeModels() {
        if (_models.Length == 0) {
            return $"no models (0) · {_adds.Length} add(s)";
        }

        string sequence = string.Join(", ", _models.Select(model => model.ModelNum.ToString(CultureInfo.InvariantCulture)));
        return $"{_models.Length} model(s): {sequence} · {_adds.Length} add(s)";
    }

    // ------------------------------------------------------------------ game data tables

    static void EnsureSchemes() {
        if (_schemes != null) {
            return;
        }

        // Core parses building.def (model%d + schemeN, including "a-b" ranges); the dialog only reads it.
        _schemes = BuildingDefLoader.Schemes;
        _firstBuildingChoices = [];
        try {
            for (int i = 0; i <= MaxFirstBuildingModel; i++) {
                BuildingDefEntry? entry = BuildingDefLoader.GetModel((byte)i);
                if (entry != null) {
                    _firstBuildingChoices.Add(new FirstBuildingChoice { ModelIndex = i, Entry = entry });
                }
            }
        } catch (Exception e) {
            GD.PushWarning($"[map-editor] building.def model table failed: {e.Message}");
            _firstBuildingChoices = [];
        }
    }

    List<(string Text, int Value)> BuildSchemeOptions(uint buildingNum, out int selected) {
        var options = new List<(string Text, int Value)>();
        IReadOnlyList<BuildingSchemeDef> schemes = _schemes ?? [];
        selected = -1;
        if (buildingNum < (uint)schemes.Count) {
            selected = (int)buildingNum;
        } else {
            // Not a scheme index of this def (modded/unknown): keep the raw value visible and selected.
            options.Add(($"(current) scheme {buildingNum}  —  keep", -1));
        }

        for (int i = 0; i < schemes.Count; i++) {
            BuildingSchemeDef scheme = schemes[i];
            string name = string.IsNullOrEmpty(scheme.Name) ? "(unused)" : scheme.Name;
            string models = string.Join("-", scheme.ModelIndices);
            options.Add((string.Create(CultureInfo.InvariantCulture, $"{i,2}  {name,-22}  models: {models}"), i));
        }

        return options;
    }

    List<(string Text, int Value)> BuildFirstBuildingOptions(uint firstBuilding, out int selected) {
        // Original dialog label for "no explicit first-piece model" is "Generic" (recon: model index -1);
        // the MBD stores it as the 0xFFFFFFFF sentinel.
        var options = new List<(string Text, int Value)> { ("Generic", NoneItemId) };
        foreach (FirstBuildingChoice choice in _firstBuildingChoices ?? []) {
            options.Add(($"{choice.ModelIndex,3}  {choice.Entry.PmdPath}", choice.ModelIndex));
        }

        int target = (int)firstBuilding;
        if (firstBuilding == NoneIndex) {
            selected = NoneItemId;
            return options;
        }

        bool known = firstBuilding <= MaxFirstBuildingModel
            && options.Any(option => option.Value == target);
        if (known) {
            selected = target;
            return options;
        }

        // Not a building.def model (modded data / future value): keep the raw uint when the row is untouched.
        options.Add((string.Create(CultureInfo.InvariantCulture, $"(current) model {firstBuilding}  —  keep"), KeepRawItemId));
        selected = KeepRawItemId;
        return options;
    }

    void RebuildLookOptions(uint fbLook) {
        if (_lookCombo == null) {
            return;
        }

        _lookChoices = [];
        int firstBuildingId = _firstBuildingCombo?.GetSelectedId() ?? NoneItemId;
        if (firstBuildingId >= 0 && firstBuildingId <= MaxFirstBuildingModel) {
            BuildingDefEntry? entry = BuildingDefLoader.GetModel((byte)firstBuildingId);
            if (entry != null) {
                _lookChoices = LoadLookNames(entry.PmdPath);
            }
        }

        int selectedIndex = 0;
        int selectedId = _lookChoices.Count == 0
            ? LookDefaultItemId
            : (fbLook == NoneIndex ? LookDefaultItemId : (int)fbLook);
        bool suppress = _suppressSignals;
        _suppressSignals = true;
        _lookCombo.Clear();
        if (_lookChoices.Count == 0) {
            _lookCombo.AddItem("(no model)", LookDefaultItemId);
            _lookCombo.Disabled = true;
        } else {
            _lookCombo.Disabled = false;
            _lookCombo.AddItem("Default", LookDefaultItemId);
            foreach ((string name, int index) in _lookChoices) {
                _lookCombo.AddItem(string.Create(CultureInfo.InvariantCulture, $"{index}: {name}"), index);
            }

            int itemIndex = _lookCombo.GetItemIndex(selectedId);
            selectedIndex = itemIndex >= 0 ? itemIndex : 0;
        }

        _lookCombo.Select(selectedIndex);
        _suppressSignals = suppress;
    }

    static List<(string Name, int Index)> LoadLookNames(string pmdPath) {
        if (string.IsNullOrEmpty(pmdPath)) {
            return [];
        }

        if (LookNameCache.TryGetValue(pmdPath, out List<(string Name, int Index)>? cached)) {
            return cached;
        }

        var looks = new List<(string Name, int Index)>();
        try {
            PmdFile pmd = Cache.LoadPmd(pmdPath);
            if (pmd.looks is { Length: > 0 }) {
                for (int i = 0; i < pmd.looks.Length; i++) {
                    string name = pmd.looks[i].Text;
                    if (string.IsNullOrEmpty(name)) {
                        name = string.Create(CultureInfo.InvariantCulture, $"look {i}");
                    }

                    looks.Add((name, i));
                }
            }
        } catch (Exception e) {
            GD.PushWarning($"[map-editor] building look list for '{pmdPath}' failed: {e.Message}");
        }

        LookNameCache[pmdPath] = looks;
        return looks;
    }

    // ------------------------------------------------------------------ apply

    /// <summary>Applies the edited fields through <c>IMapEditorDocument.ApplyBuildingEdit</c> and closes on success.</summary>
    public bool Apply(out string message) {
        if (!IsOpen) {
            message = "properties: window is not open";
            return false;
        }

        if (_snapshot == null || _document == null) {
            message = "properties: not a Building origin";
            SetStatus(message);
            return false;
        }

        if (!TryBuildEdit(out BuildingEdit edit, out string error)) {
            message = error;
            SetStatus(error);
            _controller.SetStatus(error, false);
            return false;
        }

        try {
            bool applied = _document.ApplyBuildingEdit(_originIndex, edit);
            message = applied
                ? $"building: applied origin {_originIndex} (scheme {edit.BuildingNum}, " +
                  $"first {FormatIndex(edit.FirstBuilding)}, look {FormatIndex(edit.FbLook)}, " +
                  $"seed {edit.Seed}, flags 0x{edit.Flag:X8}, distance {edit.Distance}){_rebuildNote}"
                : $"building: origin {_originIndex} unchanged";
        } catch (Exception e) {
            message = $"building: apply failed: {e.Message}";
            SetStatus(message);
            _controller.SetStatus(message, false);
            return false;
        }

        SetStatus(message);
        _controller.SetStatus(message, true);
        _window?.CloseSilently();
        return true;
    }

    bool TryBuildEdit(out BuildingEdit edit, out string error) {
        edit = null!;
        error = "";
        if (_snapshot == null) {
            error = "building: no readable snapshot";
            return false;
        }

        // Rnd seed: strict u32 text (no float math: a large seed must round-trip exactly).
        if (_seedEdit == null
            || !uint.TryParse(_seedEdit.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture,
                out uint seed)) {
            error = $"building: Rnd seed must be an integer in 0..{uint.MaxValue} ('{_seedEdit?.Text}')";
            return false;
        }

        // First Building: "Generic" (combo id NoneItemId) = none (0xFFFFFFFF sentinel);
        // "keep" (KeepRawItemId) = round-trip a non building.def raw value; otherwise a
        // building.def model the spawner can actually use (≤ 255).
        int firstBuildingId = _firstBuildingCombo?.GetSelectedId() ?? NoneItemId;
        uint firstBuilding = NoneIndex;
        bool keepRawFirstBuilding = firstBuildingId == KeepRawItemId;
        if (keepRawFirstBuilding) {
            firstBuilding = _snapshot.FirstBuilding;
        } else if (firstBuildingId != NoneItemId) {
            if (firstBuildingId < 0 || firstBuildingId > MaxFirstBuildingModel
                || BuildingDefLoader.GetModel((byte)firstBuildingId) == null) {
                error = $"building: First Building {firstBuildingId} is not a valid building.def model (0..{MaxFirstBuildingModel})";
                return false;
            }

            firstBuilding = (uint)firstBuildingId;
        }

        // Look: only meaningful with a First Building; "Default" writes the 0xFFFFFFFF sentinel.
        int lookId = _lookCombo?.GetSelectedId() ?? LookDefaultItemId;
        uint fbLook = NoneIndex;
        if (lookId != LookDefaultItemId) {
            if (firstBuilding == NoneIndex) {
                error = "building: a First Building look requires a First Building model";
                return false;
            }

            if (lookId < 0 || lookId >= _lookChoices.Count) {
                error = $"building: look {lookId} is out of range (model has {_lookChoices.Count} look(s))";
                return false;
            }

            fbLook = (uint)lookId;
        } else if (keepRawFirstBuilding) {
            // Untouched "(current) … keep" row: round-trip the original look value as well.
            fbLook = _snapshot.FbLook;
        }

        int distance = _distanceCombo?.GetSelectedId() ?? -1;
        if (distance < 0 || distance > byte.MaxValue) {
            error = $"building: invalid Distance type ({distance})";
            return false;
        }

        int schemeId = _schemeCombo?.GetSelectedId() ?? -1;
        uint buildingNum = schemeId >= 0 ? (uint)schemeId : _snapshot.BuildingNum;

        uint flag = _noAccCheck?.ButtonPressed == true
            ? _snapshot.Flag | NoAccFlag
            : _snapshot.Flag & ~NoAccFlag;

        // The piece list is a function of scheme + seed + edge length. Rebuild it when either input
        // changed (otherwise the stored arrays would describe a different scheme/seed than the record).
        // First Building / Look / No Acc are consumed by the spawner directly, so they never rebuild.
        _rebuildNote = "";
        var models = (BuildingModelSnapshot[])_models.Clone();
        var adds = (BuildingAddSnapshot[])_adds.Clone();
        float float1 = _snapshot.Float1;

        bool rebuild = buildingNum != _snapshot.BuildingNum || seed != _snapshot.Seed;
        if (rebuild && (buildingNum > int.MaxValue
                        || BuildingDefLoader.GetScheme((int)buildingNum) is not { Enabled: true })) {
            // "(current) scheme … keep" rows (modded/unknown ids) cannot be regenerated; keep the
            // stored sequence instead of blocking an otherwise valid field edit.
            _rebuildNote = ", sequence not rebuilt (scheme unavailable)";
            rebuild = false;
        }

        if (rebuild) {
            if (_document?.Map is not MbdFile map) {
                error = "building: map data is unavailable, cannot regenerate the model sequence";
                return false;
            }

            if (!BuildingSchemeBuilder.TryGenerate(
                    map,
                    _snapshot.Index0,
                    _snapshot.Index1,
                    buildingNum,
                    _snapshot.Length,
                    seed,
                    firstBuilding,
                    fbLook,
                    (flag & NoAccFlag) != 0,
                    out BuildingSchemeResult generated,
                    out string regenerateError)) {
                error = $"building: cannot regenerate the model sequence: {regenerateError}";
                return false;
            }

            BuildingSchemeBuilder.ToMbdArrays(generated, out MbdFile.Building.ModelData[] modelData,
                out MbdFile.Building.AddData[] addData);
            models = new BuildingModelSnapshot[modelData.Length];
            for (int i = 0; i < modelData.Length; i++) {
                models[i] = new BuildingModelSnapshot(modelData[i].modelNum, modelData[i].baseLook,
                    modelData[i].topLook, modelData[i].accLook);
            }

            adds = new BuildingAddSnapshot[addData.Length];
            for (int i = 0; i < addData.Length; i++) {
                adds[i] = new BuildingAddSnapshot(addData[i].baseModel, addData[i].topModel,
                    addData[i].accModel, addData[i].unbyte);
            }

            float1 = generated.Ratio;
            _rebuildNote = string.Create(CultureInfo.InvariantCulture,
                $", sequence rebuilt: {models.Length} piece(s), ratio {generated.Ratio:F4}");
        }

        edit = new BuildingEdit {
            BuildingNum = buildingNum,
            FirstBuilding = firstBuilding,
            FbLook = fbLook,
            Seed = seed,
            Float1 = float1,
            Flag = flag,
            Distance = (byte)distance,
            Models = models,
            Adds = adds,
        };
        return true;
    }

    /// <summary>Stores the current fields as the session Building defaults (Use as defaults).</summary>
    public bool UseAsDefault(out string message) {
        if (!IsOpen || _snapshot == null) {
            message = "properties: Use as defaults is only available for a readable Building origin";
            SetStatus(message);
            return false;
        }

        if (!TryBuildEdit(out BuildingEdit edit, out string error)) {
            message = error;
            SetStatus(error);
            return false;
        }

        SessionDefault = new BuildingSnapshot(
            _snapshot.OriginIndex,
            _snapshot.NodeIndex,
            edit.BuildingNum,
            _snapshot.Index0,
            _snapshot.Index1,
            _snapshot.Index2,
            _snapshot.Index3,
            _snapshot.Length,
            edit.FirstBuilding,
            edit.FbLook,
            edit.Seed,
            edit.Float1,
            edit.Flag,
            edit.Distance,
            edit.Models,
            edit.Adds);
        message = "building defaults stored";
        SetStatus(message);
        _controller.SetStatus(message, true);
        return true;
    }

    static string FormatIndex(uint value) =>
        value == NoneIndex ? "none" : value.ToString(CultureInfo.InvariantCulture);

    void SetStatus(string text) {
        LastStatus = text;
        _window?.SetStatus(text);
    }
}
