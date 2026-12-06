using BusDriver.Core.Game;
using BusDriver.Game;
using BusDriver.UI.Loading;
using BusDriver.UI.Menus;
using Godot;

namespace BusDriver.UI;

/// <summary>
/// App-level glue between the M2 mission-select screen and the existing route scene
/// (docs/ui-development-plan.md §5 M2): show the loading overlay, queue the mission through
/// <see cref="MissionLaunchService"/>, swap the scene, and route the overlay's retry button back to
/// the main menu.
///
/// <para>The loading screen itself only visualises <see cref="LoadingProgressHub"/>; the route scene
/// reports progress. Keeping the handshake here means neither the screen nor the game-side service has
/// to know about the other, and the smoke test can replace the scene change through
/// <see cref="MissionLaunchService.SceneChangeOverride"/>.</para>
/// </summary>
public static class MissionLaunchFlow {
    static bool _attached;
    static bool _launching;

    /// <summary>True while a launch handshake is in progress (guards double presses).</summary>
    public static bool IsLaunching => _launching;

    /// <summary>Subscribes the overlay retry button once (safe to call repeatedly).</summary>
    public static void Attach(UiRouter? router) {
        if (_attached) {
            return;
        }
        _attached = true;
        LoadingOverlay.RetryRequested += OnRetryRequested;
    }

    /// <summary>Returns to the main menu after a failed launch and clears the overlay/hub state.</summary>
    static void OnRetryRequested() {
        _launching = false;
        LoadingOverlay.HideOverlay();
        LoadingProgressHub.Reset();
        UiMusic.PlayMenu();

        UiRoot? root = UiRoot.Instance;
        if (root != null && GodotObject.IsInstanceValid(root)) {
            root.Router?.ShowByName(MainMenuScreen.ScreenKey);
        }
    }

    /// <summary>
    /// Queues <paramref name="entry"/> and starts the loading/route scene swap. Returns <c>false</c>
    /// when the mission is rejected or the scene change fails; the overlay then shows the failure
    /// state (hub <see cref="LoadingProgressHub.Fail"/>).
    /// </summary>
    public static bool Launch(MissionCatalogEntry? entry) {
        if (entry == null || string.IsNullOrWhiteSpace(entry.MissionId)) {
            return false;
        }
        if (_launching) {
            GD.PushWarning($"[launch] '{entry.MissionId}' ignored: another launch is in progress.");
            return false;
        }

        _launching = true;
        try {
            // The menu cue belongs to the front end; the loading screen/route replace it.
            UiMusic.Stop();
            LoadingOverlay.ShowOverlay();

            if (!MissionLaunchService.RequestLaunch(entry.MissionId)) {
                LoadingProgressHub.Fail($"Mission '{entry.MissionId}' cannot be launched.");
                return false;
            }

            SceneTree? tree = Engine.GetMainLoop() as SceneTree;
            if (tree == null) {
                LoadingProgressHub.Fail("No scene tree for the route launch.");
                return false;
            }
            if (!MissionLaunchService.StartRequestedLaunch(tree)) {
                LoadingProgressHub.Fail("The route scene could not be started.");
                return false;
            }
            return true;
        } finally {
            _launching = false;
        }
    }
}
