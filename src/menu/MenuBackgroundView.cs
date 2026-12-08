using System;
using System.Threading.Tasks;
using BusDriver.Core.menu;
using BusDriver.World;
using Godot;

namespace BusDriver.Menu;

/// <summary>
/// Hosts the main-menu 3D background: a <see cref="SubViewport"/> with its own <c>World3D</c>
/// holding <c>/map/ui.mbd</c>, the environment presets, the recorded demo vehicle (later
/// milestones) and the authored camera rig.
///
/// <para>The node is a full-rect <see cref="SubViewportContainer"/> so it can sit at the bottom of
/// <c>UiRoot</c> while the menu screens draw above it. It is deliberately self-contained: the
/// viewport owns its world, so nothing here touches the gameplay scene or its environment.</para>
///
/// <para>Map loading is asynchronous; <see cref="ReadyTask"/> completes once every chunk of
/// <c>ui.mbd</c> has been spawned. Failures are reported through <see cref="LastError"/> instead of
/// throwing, so the menu can keep running with a black background.</para>
/// </summary>
public partial class MenuBackgroundView : SubViewportContainer {
    public const string NodeName = "MenuBackground";
    public const string DefaultMapPath = "/map/ui.mbd";

    /// <summary>Current catalog (18 scenes from <c>/def/menu/scenes.sii</c>).</summary>
    public MenuSceneCatalog? Catalog { get; private set; }

    /// <summary>Tuning loaded from <c>/config/menu/background.json</c>.</summary>
    public MenuBackgroundConfig Config { get; private set; } = new();

    public WorldChunkManager? ChunkManager { get; private set; }
    public Node3D? WorldRoot { get; private set; }
    public Node3D? MapRoot { get; private set; }
    public MenuCameraRig? CameraRig { get; private set; }

    /// <summary>Completes when the map finished loading (or failed; see <see cref="LastError"/>).</summary>
    public Task ReadyTask { get; private set; } = Task.CompletedTask;

    public bool IsMapLoaded { get; private set; }
    public string LastError { get; private set; } = "";

    /// <summary>The scene currently applied to camera/environment (null before the first pick).</summary>
    public MenuSceneDefinition? ActiveScene { get; private set; }

    /// <summary>Randomised scene/vehicle loop; null until <see cref="StartDirector"/> is called.</summary>
    public MenuSceneDirector? Director { get; private set; }

    /// <summary>Default scene used by tests/screenshots when no random pick happened yet.</summary>
    public static string DefaultSceneUnit => ".fsmile";

    SubViewport? _viewport;
    ColorRect? _fade;

    public override void _Ready() {
        Config = MenuBackgroundConfig.Load();
        Stretch = true;
        MouseFilter = MouseFilterEnum.Ignore;
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);

        _viewport = new SubViewport {
            Name = "Viewport",
            OwnWorld3D = true,
            RenderTargetUpdateMode = SubViewport.UpdateMode.Always,
            TransparentBg = false,
            Msaa3D = ProjectMsaa(),
        };
        AddChild(_viewport);
        ResizeViewport();

        // Black fade overlay above the 3D image; the director fades scenes in/out through it.
        _fade = new ColorRect {
            Name = "Fade",
            Color = new Color(0f, 0f, 0f, 1f),
            MouseFilter = MouseFilterEnum.Ignore,
        };
        AddChild(_fade);
        _fade.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);

        WorldRoot = new Node3D { Name = "World" };
        _viewport.AddChild(WorldRoot);

        MapRoot = new Node3D { Name = "MapRoot" };
        WorldRoot.AddChild(MapRoot);

        CameraRig = new MenuCameraRig { Name = "Camera3D", Current = true };
        WorldRoot.AddChild(CameraRig);
        CameraRig.FollowOffset = Config.FollowOffset;
        CameraRig.FollowLookAhead = Config.FollowLookAhead;
        CameraRig.FollowDamping = Config.FollowDamping;

        ChunkManager = new WorldChunkManager {
            Name = "Chunks",
            MapPath = DefaultMapPath,
            // ui.mbd is a small dedicated map; loading every chunk is simpler and makes scene
            // changes instantaneous (the original keeps the menu map resident too).
            SpawnAllChunksOnReady = true,
            PreloadMetadataOnReady = true,
            MapRootPath = new NodePath("../MapRoot"),
            CameraPath = new NodePath("../Camera3D"),
        };
        WorldRoot.AddChild(ChunkManager);

        // A neutral pose before the first scene so the viewport never renders from the origin
        // with a zero quaternion.
        CameraRig.Position = new Vector3(0f, 20f, 20f);
        CameraRig.LookAt(Vector3.Zero, Vector3.Up);

        ReadyTask = LoadAsync();
    }

    public override void _Process(double delta) {
        if (_viewport == null) {
            return;
        }
        ResizeViewport();
        if (Director != null) {
            Director.Tick((float)delta);
        } else {
            CameraRig?.Tick((float)delta);
        }
    }

    /// <summary>Creates the randomised scene/vehicle loop and starts the first scene.</summary>
    public void StartDirector(uint seed) {
        if (Director == null) {
            Director = new MenuSceneDirector(this) { Name = "Director" };
            AddChild(Director);
        }
        Director.Start(seed);
        SetFadeAlpha(Director.FadeAlpha);
    }

    /// <summary>0 = transparent, 1 = full black; drawn above the 3D image.</summary>
    public void SetFadeAlpha(float alpha) {
        if (_fade == null) {
            return;
        }
        float clamped = Math.Clamp(alpha, 0f, 1f);
        _fade.Color = new Color(0f, 0f, 0f, clamped);
        _fade.Visible = clamped > 0.001f;
    }

    public override void _ExitTree() {
        // The viewport and world are owned by this node; Godot frees them with the tree.
    }

    void ResizeViewport() {
        Vector2 size = GetViewportRect().Size * Mathf.Max(0.25f, Config.RenderScale);
        var pixelSize = new Vector2I(Math.Max(1, (int)size.X), Math.Max(1, (int)size.Y));
        if (_viewport != null && _viewport.Size != pixelSize) {
            _viewport.Size = pixelSize;
        }
    }

    static SubViewport.Msaa ProjectMsaa() {
        // Keep the background AA identical to the main game view. Project default is 2x (enum 1).
        Variant value = ProjectSettings.GetSetting("rendering/anti_aliasing/quality/msaa_3d", 1);
        return value.VariantType == Variant.Type.Int
            ? (SubViewport.Msaa)Math.Clamp(value.AsInt32(), 0, 3)
            : SubViewport.Msaa.Msaa2X;
    }

    async Task LoadAsync() {
        try {
            Catalog = MenuSceneCatalog.Load();
        } catch (Exception e) {
            LastError = $"scenes.sii 加载失败: {e.Message}";
            GD.PushError($"MenuBackgroundView: {LastError}");
            return;
        }

        try {
            if (ChunkManager == null) {
                LastError = "WorldChunkManager 未创建";
                return;
            }
            await ChunkManager.LoadAllChunksAsyncPublic();
            IsMapLoaded = ChunkManager.LoadedChunkCount == ChunkManager.TotalChunkCount
                          && ChunkManager.LoadedOriginCount > 0;
            if (!IsMapLoaded) {
                LastError = $"地图未完全加载: chunks={ChunkManager.LoadedChunkCount}/{ChunkManager.TotalChunkCount} " +
                            $"origins={ChunkManager.LoadedOriginCount}";
                GD.PushWarning($"MenuBackgroundView: {LastError}");
            }
        } catch (Exception e) {
            LastError = $"ui.mbd 加载失败: {e.Message}";
            GD.PushError($"MenuBackgroundView: {LastError}");
        }
    }

    /// <summary>
    /// Applies a scene to the runtime: camera move (or follow mode) and environment presets.
    /// The map and vehicle are not touched here; the director owns those transitions.
    /// </summary>
    public void ApplyScene(MenuSceneDefinition scene) {
        ArgumentNullException.ThrowIfNull(scene);
        ActiveScene = scene;

        if (WorldRoot != null && Config.SceneLighting) {
            int sun = scene.SunIndex >= 0 ? scene.SunIndex : 0;
            int sky = scene.SkyIndex >= 0 ? scene.SkyIndex : 0;
            EnvironmentLighting.Apply(WorldRoot, sun, sky);
        }
        CameraRig?.ApplyScene(scene);
    }

    /// <summary>Picks a deterministic scene by unit name (tests/screenshots); null when unknown.</summary>
    public MenuSceneDefinition? FindScene(string unitNameOrRecordSuffix) {
        if (Catalog == null || string.IsNullOrWhiteSpace(unitNameOrRecordSuffix)) {
            return null;
        }
        foreach (MenuSceneDefinition scene in Catalog.Scenes) {
            if (scene.UnitName.Equals(unitNameOrRecordSuffix, StringComparison.OrdinalIgnoreCase)
                || scene.RecordedDrivePath.EndsWith(unitNameOrRecordSuffix, StringComparison.OrdinalIgnoreCase)) {
                return scene;
            }
        }
        return null;
    }
}


