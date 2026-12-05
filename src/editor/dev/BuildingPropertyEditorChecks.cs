using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using BusDriver.Core.Editor;
using BusDriver.Core.fs;
using Godot;

namespace BusDriver.Editor;

/// <summary>
/// Self-test for the Buildings Edge Properties dialog.
///
/// <para>Runs against the map that is already open in the editor (the streaming self-test runs with
/// <c>bus1</c>). Every check is reported through the caller's <c>check</c> callback and nothing here
/// throws — a missing prerequisite (no document, no Building origin, no schema) is reported as a failed
/// check instead of an exception.</para>
///
/// <para>Covered: dialog title/rows/buttons, field values read from the origin (scheme, First Building +
/// Look, Rnd seed, No Acc, Distance type, read-only edge index/model sequence), strict seed validation
/// (invalid text keeps the dialog open and leaves the document untouched), OK → write-back of
/// Seed/FirstBuilding/FbLook/BuildingNum/Flag/Distance/Models, Undo restoring the previous data, the
/// "no First Building" boundary (Look disabled), Cancel leaving the document untouched, and the scheme
/// rebuild path (scheme change regenerates models[]/adds[]/ratio through
/// <see cref="BuildingSchemeBuilder"/> and Undo restores the previous sequence).</para>
/// </summary>
public static class BuildingPropertyEditorChecks {
    public static void Run(MapEditorController controller, Action<bool, string> check) {
        if (check == null) {
            return;
        }

        try {
            RunCore(controller, check);
        } catch (Exception ex) {
            check(false, $"buildings: checks threw {ex.GetType().Name}: {ex.Message}");
        }
    }

    static void RunCore(MapEditorController? controller, Action<bool, string> check) {
        if (controller == null) {
            check(false, "buildings: controller is null");
            return;
        }

        IMapEditorDocument? document = controller.Document;
        if (document == null) {
            check(false, "buildings: no map document is open");
            return;
        }

        BuildingPropertyEditor? editor = controller.BuildingEditor;
        if (editor == null) {
            check(false, "buildings: controller.BuildingEditor is not wired");
            return;
        }

        if (!FindBuilding(document, out uint origin, out BuildingSnapshot original)) {
            check(false, "buildings: the open map has no readable Building origin (dialog checks need bus1)");
            return;
        }

        check(true, $"buildings: Building origin {origin} has buildingNum={original.BuildingNum}, " +
                    $"seed={original.Seed}, {original.Models.Length} model(s)");

        // ---- open through the controller selection path --------------------------------------
        if (!controller.SelectOrigin(origin, out string selectMessage)) {
            check(false, $"buildings: SelectOrigin({origin}) failed: {selectMessage}");
            return;
        }

        check(controller.SelectedOrigin == origin, $"buildings: SelectOrigin selects Building origin {origin}");

        if (!Open(controller, document, editor, origin, check, "initial open")) {
            return;
        }

        PropertyWindow? window = editor.Window;
        check(editor.IsOpen, "buildings: the dialog opens for a Building origin");
        check(window != null, "buildings: the dialog window was created");
        if (window == null) {
            return;
        }

        check(window.Title == BuildingPropertyEditor.Title,
            $"buildings: dialog title is '{BuildingPropertyEditor.Title}' (got '{window.Title}')");
        check(editor.OriginIndex == origin, $"buildings: dialog tracks origin {origin} (got {editor.OriginIndex})");
        check(window.RowLabels.Contains("Buildings scheme"), "buildings: 'Buildings scheme' row is present");
        check(window.RowLabels.Contains("group:First Building"), "buildings: 'First Building' group is present");
        check(window.RowLabels.Contains("First Building") && window.RowLabels.Contains("Look"),
            "buildings: First Building model / Look rows are present");
        check(window.RowLabels.Contains("Rnd seed") && window.RowLabels.Contains("No Acc")
              && window.RowLabels.Contains("Distance type"),
            "buildings: Rnd seed / No Acc / Distance type rows are present");
        check(window.RowLabels.Contains("Edge index") && window.RowLabels.Contains("Model sequence"),
            "buildings: read-only Edge index / Model sequence rows are present");
        check(window.GetButton("OK") != null && window.IsPrimaryButton("OK"),
            "buildings: OK is present and is the primary button");
        check(window.GetButton("Use as defaults") != null && window.GetButton("Cancel") != null,
            "buildings: Use as defaults / Cancel buttons are present");

        // ---- fields reflect the authored origin ----------------------------------------------
        int schemeId = editor.SchemeCombo?.GetSelectedId() ?? int.MinValue;
        if (original.BuildingNum < (uint)editor.SchemeCount) {
            check(schemeId == (int)original.BuildingNum,
                $"buildings: scheme row shows buildingNum {original.BuildingNum} (got {schemeId})");
        } else {
            check(schemeId == -1,
                $"buildings: unknown buildingNum {original.BuildingNum} is kept selectable (got {schemeId})");
        }

        check(editor.SeedEdit != null && editor.SeedEdit.Text == original.Seed.ToString(CultureInfo.InvariantCulture),
            $"buildings: Rnd seed shows {original.Seed} (got '{editor.SeedEdit?.Text}')");
        check(editor.NoAccCheck != null && editor.NoAccCheck.ButtonPressed == ((original.Flag & 1u) != 0),
            "buildings: No Acc shows flag bit0");
        check((editor.DistanceCombo?.GetSelectedId() ?? -1) == original.Distance,
            $"buildings: Distance type shows {original.Distance} (got {editor.DistanceCombo?.GetSelectedId()})");
        check(editor.EdgeIndexLabel != null
              && editor.EdgeIndexLabel.Text.Contains(original.BuildingNum.ToString(CultureInfo.InvariantCulture),
                  StringComparison.Ordinal)
              && editor.EdgeIndexLabel.Text.Contains(original.Length.ToString("F2", CultureInfo.InvariantCulture),
                  StringComparison.Ordinal),
            $"buildings: Edge index shows buildingNum/length ('{editor.EdgeIndexLabel?.Text}')");
        string expectedModelText = original.Models.Length == 0
            ? "no models"
            : $"{original.Models.Length} model";
        check(editor.ModelSequenceLabel != null
              && editor.ModelSequenceLabel.Text.Contains(expectedModelText, StringComparison.Ordinal),
            $"buildings: Model sequence shows the model count ('{editor.ModelSequenceLabel?.Text}')");

        // ---- valid First Building models are offered ----------------------------------------
        bool hasFirstBuildingModels = TryPickFirstBuildingModel(out int firstBuildingModel);
        check(hasFirstBuildingModels,
            "buildings: building.def offers at least one First Building model (checks use it)");

        // ---- strict validation: an invalid seed must not write anything ----------------------
        if (!Open(controller, document, editor, origin, check, "invalid seed")) {
            return;
        }

        editor.SeedEdit!.Text = "4294967296"; // one past uint.MaxValue
        bool applied = editor.Window!.PressButton("OK");
        check(applied, "buildings: pressing OK reaches the Apply handler");
        check(editor.IsOpen, "buildings: an invalid Rnd seed keeps the dialog open");
        check(editor.LastStatus.Contains("Rnd seed", StringComparison.Ordinal),
            $"buildings: invalid seed is reported in the status line ('{editor.LastStatus}')");
        check(TryRead(document, origin, out BuildingSnapshot afterInvalid)
              && afterInvalid.Seed == original.Seed,
            "buildings: an invalid seed leaves the origin untouched");
        editor.Cancel();

        // ---- OK writes Seed / FirstBuilding / FbLook back, Undo restores ---------------------
        if (!Open(controller, document, editor, origin, check, "edit first building")) {
            return;
        }

        const uint newSeed = 1234567890u;
        editor.SeedEdit!.Text = newSeed.ToString(CultureInfo.InvariantCulture);
        uint expectedLook = BuildingPropertyEditor.NoneIndex;
        if (hasFirstBuildingModels) {
            check(editor.SelectFirstBuilding(firstBuildingModel),
                $"buildings: selecting First Building model {firstBuildingModel}");
            int lookId = editor.SelectedLookId;
            expectedLook = lookId < 0
                ? BuildingPropertyEditor.NoneIndex
                : (uint)lookId;
            check(editor.LookOptionIds.Count > 0 || editor.LookCombo?.Disabled == true,
                "buildings: the Look row lists the selected model's looks (or is disabled when it has none)");
        }

        editor.NoAccCheck!.ButtonPressed = true;
        editor.Window!.PressButton("OK");
        check(!editor.IsOpen, "buildings: OK closes the dialog after a successful apply");

        if (!TryRead(document, origin, out BuildingSnapshot edited)) {
            check(false, $"buildings: the edited Building origin {origin} is no longer readable");
            return;
        }

        check(edited.Seed == newSeed,
            $"buildings: Rnd seed is written back ({edited.Seed}/{newSeed})");
        if (hasFirstBuildingModels) {
            check(edited.FirstBuilding == (uint)firstBuildingModel,
                $"buildings: First Building is written back ({edited.FirstBuilding}/{firstBuildingModel})");
            check(edited.FbLook == expectedLook,
                $"buildings: First Building look is written back ({edited.FbLook}/{expectedLook})");
        }

        check((edited.Flag & 1u) != 0, "buildings: No Acc sets flag bit0");
        check(controller.Undo(out string undoMessage), $"buildings: Undo after the apply ({undoMessage})");
        check(TryRead(document, origin, out BuildingSnapshot undone)
              && undone.Seed == original.Seed
              && undone.FirstBuilding == original.FirstBuilding
              && undone.FbLook == original.FbLook
              && undone.Flag == original.Flag,
            "buildings: Undo restores seed / First Building / look / flag");

        // ---- scheme change writes the u32 scheme id and rebuilds the piece list ---------------
        if (TryPickScheme(editor, original.BuildingNum, out int scheme)) {
            if (!Open(controller, document, editor, origin, check, "scheme change")) {
                return;
            }

            check(editor.SelectScheme(scheme), $"buildings: selecting scheme {scheme}");
            check((editor.SchemeCombo?.GetSelectedId() ?? -1) == scheme,
                $"buildings: the scheme row shows the selected id ({editor.SchemeCombo?.GetSelectedId()}/{scheme})");

            bool generated = BuildingSchemeBuilder.TryGenerate(
                document.Map,
                original.Index0,
                original.Index1,
                (uint)scheme,
                original.Length,
                original.Seed,
                original.FirstBuilding,
                original.FbLook,
                (original.Flag & 1u) != 0,
                out BuildingSchemeResult expected,
                out string generateError);
            check(generated, $"buildings: scheme {scheme} generates a piece list ({generateError})");

            editor.Window!.PressButton("OK");

            check(TryRead(document, origin, out BuildingSnapshot withScheme)
                  && withScheme.BuildingNum == (uint)scheme,
                "buildings: the scheme change writes buildingNum");
            if (generated && withScheme != null) {
                BuildingSchemeBuilder.ToMbdArrays(expected, out MbdFile.Building.ModelData[] expectedModels,
                    out MbdFile.Building.AddData[] expectedAdds);
                check(withScheme.Models.Length == expectedModels.Length,
                    $"buildings: the scheme change rebuilds models[] ({withScheme.Models.Length}/{expectedModels.Length})");
                check(ModelArraysEqual(withScheme.Models, expectedModels),
                    "buildings: regenerated models[] match the scheme generator");
                check(withScheme.Adds.Length == expectedAdds.Length,
                    $"buildings: regenerated adds[] length follows the generator ({withScheme.Adds.Length}/{expectedAdds.Length})");
                check(AddArraysEqual(withScheme.Adds, expectedAdds),
                    "buildings: regenerated adds[] match the scheme generator");
                check(MathF.Abs(withScheme.Float1 - expected.Ratio) < 1e-4f,
                    $"buildings: the scheme change writes the generated ratio ({withScheme.Float1:F5}/{expected.Ratio:F5})");
                if (expected.Continuous) {
                    check(withScheme.Adds.Length == 0, "buildings: a continuous scheme writes no add list");
                }
            }

            check(controller.Undo(out string schemeUndoMessage),
                $"buildings: Undo after the scheme change ({schemeUndoMessage})");
            check(TryRead(document, origin, out BuildingSnapshot schemeUndone)
                  && schemeUndone.BuildingNum == original.BuildingNum,
                "buildings: Undo restores the previous scheme id");
            check(schemeUndone != null && schemeUndone.Models.Length == original.Models.Length,
                "buildings: Undo restores the previous piece count");
        } else {
            check(false, "buildings: building.def offers no alternative scheme (scheme checks skipped)");
        }

        // ---- "no First Building" boundary: the Look row is disabled ------------------------
        // Establish a non-Generic baseline first: clearing an origin that is already Generic would be a
        // no-op edit (ApplyBuildingEdit returns false), so there would be no undo step to check.
        int baselineModel = -1;
        if (!TryPickFirstBuildingModel(out baselineModel)) {
            check(false, "buildings: building.def offers no model for the 'no First Building' check");
        } else {
            if (!Open(controller, document, editor, origin, check, "first building baseline")) {
                return;
            }

            check(editor.SelectFirstBuilding(baselineModel),
                $"buildings: selecting model {baselineModel} as the First Building baseline");
            editor.Window!.PressButton("OK");
            check(TryRead(document, origin, out BuildingSnapshot withBaseline)
                  && withBaseline.FirstBuilding == (uint)baselineModel,
                $"buildings: the First Building baseline is written ({withBaseline?.FirstBuilding}/{baselineModel})");
        }

        if (!Open(controller, document, editor, origin, check, "no first building")) {
            return;
        }

        check(editor.SelectFirstBuilding(-1), "buildings: selecting 'Generic' for First Building");
        check(editor.LookCombo != null && editor.LookCombo.Disabled,
            "buildings: Look is disabled when there is no First Building");
        editor.Window!.PressButton("OK");
        check(TryRead(document, origin, out BuildingSnapshot noFirst)
              && noFirst.FirstBuilding == BuildingPropertyEditor.NoneIndex
              && noFirst.FbLook == BuildingPropertyEditor.NoneIndex,
            "buildings: applying 'Generic' writes the 0xFFFFFFFF sentinel for First Building and Look");
        check(controller.Undo(out string noneUndoMessage),
            $"buildings: Undo after clearing First Building ({noneUndoMessage})");
        check(TryRead(document, origin, out BuildingSnapshot noneUndone)
              && noneUndone.FirstBuilding == (uint)baselineModel,
            $"buildings: Undo restores the First Building baseline ({noneUndone?.FirstBuilding}/{baselineModel})");

        // ---- Cancel never writes ------------------------------------------------------------
        if (!Open(controller, document, editor, origin, check, "cancel")) {
            return;
        }

        editor.SeedEdit!.Text = "42";
        editor.Window!.CloseAsCancel();
        check(!editor.IsOpen, "buildings: Cancel closes the dialog");
        check(TryRead(document, origin, out BuildingSnapshot afterCancel)
              && afterCancel.Seed == original.Seed,
            "buildings: Cancel leaves the origin untouched");
        check(editor.LastStatus.Contains("cancel", StringComparison.OrdinalIgnoreCase),
            $"buildings: Cancel reports a status line ('{editor.LastStatus}')");
    }

    // ------------------------------------------------------------------ helpers

    static bool Open(MapEditorController controller, IMapEditorDocument document, BuildingPropertyEditor editor,
        uint origin, Action<bool, string> check, string stage) {
        if (!editor.OpenForSelection(document, origin, out string message)) {
            check(false, $"buildings: OpenForSelection failed ({stage}): {message}");
            return false;
        }

        check(editor.IsOpen, $"buildings: the dialog opens ({stage})");
        return editor.IsOpen;
    }

    static bool FindBuilding(IMapEditorDocument document, out uint origin, out BuildingSnapshot snapshot) {
        for (uint i = 0; i < document.OriginCount; i++) {
            if (document.GetOrigin(i) is not MbdFile.Building) {
                continue;
            }

            if (document.TryReadBuilding(i, out snapshot)) {
                origin = i;
                return true;
            }
        }

        origin = 0;
        snapshot = null!;
        return false;
    }

    static bool TryRead(IMapEditorDocument document, uint origin, out BuildingSnapshot snapshot) =>
        document.TryReadBuilding(origin, out snapshot);

    static bool ModelArraysEqual(BuildingModelSnapshot[] actual, MbdFile.Building.ModelData[] expected) {
        if (actual.Length != expected.Length) {
            return false;
        }

        for (int i = 0; i < expected.Length; i++) {
            if (actual[i].ModelNum != expected[i].modelNum
                || actual[i].BaseLook != expected[i].baseLook
                || actual[i].TopLook != expected[i].topLook
                || actual[i].AccLook != expected[i].accLook) {
                return false;
            }
        }

        return true;
    }

    static bool AddArraysEqual(BuildingAddSnapshot[] actual, MbdFile.Building.AddData[] expected) {
        if (actual.Length != expected.Length) {
            return false;
        }

        for (int i = 0; i < expected.Length; i++) {
            if (actual[i].BaseModel != expected[i].baseModel
                || actual[i].TopModel != expected[i].topModel
                || actual[i].AccModel != expected[i].accModel
                || actual[i].Unbyte != expected[i].unbyte) {
                return false;
            }
        }

        return true;
    }

    static bool TryPickFirstBuildingModel(out int modelIndex) {
        for (int i = 0; i <= byte.MaxValue; i++) {
            if (BuildingDefLoader.GetModel((byte)i) != null) {
                modelIndex = i;
                return true;
            }
        }

        modelIndex = -1;
        return false;
    }

    static bool TryPickScheme(BuildingPropertyEditor editor, uint current, out int scheme) {
        int count = editor.SchemeCount;
        for (int i = 0; i < count; i++) {
            if (i == (int)current) {
                continue;
            }

            BuildingSchemeDef? def = BuildingDefLoader.GetScheme(i);
            if (def is { Enabled: true }) {
                scheme = i;
                return true;
            }
        }

        scheme = -1;
        return false;
    }
}
