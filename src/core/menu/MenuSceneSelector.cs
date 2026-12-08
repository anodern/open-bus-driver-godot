using System;
using System.Collections.Generic;
using System.Linq;
using BusDriver.Core.world;

namespace BusDriver.Core.menu;

/// <summary>
/// Picks the menu background scene and one of its candidate vehicles with the engine's MT19937,
/// using the same <c>(range * random) &gt;&gt; 32</c> mapping as the original menu.
///
/// <para>Seeding is injectable so tests and screenshots can reproduce a sequence; the runtime seeds
/// from the clock by default.</para>
/// </summary>
public sealed class MenuSceneSelector {
    readonly IReadOnlyList<MenuSceneDefinition> _scenes;
    readonly Mt19937 _random;

    public MenuSceneSelector(IEnumerable<MenuSceneDefinition> scenes, uint seed) {
        _scenes = (scenes ?? throw new ArgumentNullException(nameof(scenes)))
            .Where(static scene => scene.IsPlayable)
            .ToArray();
        if (_scenes.Count == 0) {
            throw new ArgumentException("没有可播放的菜单场景", nameof(scenes));
        }
        Seed = seed;
        _random = new Mt19937(seed);
    }

    public uint Seed { get; }
    public int SceneCount => _scenes.Count;

    /// <summary>Uniformly picks one playable scene.</summary>
    public MenuSceneDefinition PickScene() {
        return _scenes[(int)_random.NextBelow((uint)_scenes.Count)];
    }

    /// <summary>Uniformly picks one vehicle unit name from the scene's <c>feasible_buses</c>.</summary>
    public string PickBus(MenuSceneDefinition scene) {
        ArgumentNullException.ThrowIfNull(scene);
        if (scene.FeasibleBuses.Length == 0) {
            return "";
        }
        return scene.FeasibleBuses[(int)_random.NextBelow((uint)scene.FeasibleBuses.Length)];
    }
}
