using System;
using System.Collections.Generic;
using System.Linq;
using BusDriver.Core.fs;
using BusDriver.Core.fs.units;
using BusDriver.Core.Vfs;

namespace BusDriver.Core.menu;

/// <summary>
/// Loads <c>/def/menu/scenes.sii</c> (including its <c>@include</c> chain) into the list of
/// playable menu background scenes.
///
/// <para>The catalog is engine-independent so the Smoke project can validate the shipped data.
/// Scenes are sorted by unit name to make iteration order deterministic; the original picks a
/// random scene, so ordering only affects reproducibility, not the distribution.</para>
/// </summary>
public sealed class MenuSceneCatalog {
    public const string ScenesPath = "/def/menu/scenes.sii";

    public IReadOnlyList<MenuSceneDefinition> Scenes { get; }
    public IReadOnlyList<string> Errors { get; }

    MenuSceneCatalog(IReadOnlyList<MenuSceneDefinition> scenes, IReadOnlyList<string> errors) {
        Scenes = scenes;
        Errors = errors;
    }

    /// <summary>Scenes that carry a recording path and at least one candidate vehicle.</summary>
    public IReadOnlyList<MenuSceneDefinition> PlayableScenes =>
        Scenes.Where(static scene => scene.IsPlayable).ToArray();

    /// <summary>Loads the catalog; throws only when the document itself cannot be read/parsed.</summary>
    public static MenuSceneCatalog Load(IVirtualFileSystem? fileSystem = null, IUnitFactory? unitFactory = null) {
        var document = new SiiNunit(ScenesPath, unitFactory ?? CoreUnitFactory.Instance, fileSystem);
        var errors = new List<string>();

        MenuSceneData[] units = document.unitMap.Values.OfType<MenuSceneData>()
            .OrderBy(static unit => unit.UnitName, StringComparer.Ordinal)
            .ToArray();

        var scenes = new List<MenuSceneDefinition>(units.Length);
        foreach (MenuSceneData unit in units) {
            var definition = MenuSceneDefinition.FromUnit(unit);
            if (unit.parseError.Length > 0) {
                errors.Add($"{definition.UnitName}: {unit.parseError}");
            }
            scenes.Add(definition);
        }

        if (scenes.Count == 0) {
            errors.Add($"{ScenesPath}: 没有任何 menu_scene_data 单元");
        }
        return new MenuSceneCatalog(scenes, errors);
    }
}
