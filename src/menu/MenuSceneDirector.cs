using System;
using System.Linq;
using BusDriver.Core.menu;
using Godot;

namespace BusDriver.Menu;

/// <summary>
/// Drives the menu background loop: pick a scene and one of its vehicles, spawn the recorded
/// vehicle, fade in, replay the recording, fade out when the recording is about to end, then pick
/// the next random scene. The map itself stays loaded for the whole session.
/// </summary>
public partial class MenuSceneDirector : Node {
    public enum Phase {
        Idle,
        Playing,
        FadingOut,
    }

    /// <summary>Minimum fade duration used when the data declares none, so swaps never pop.</summary>
    public const float MinFadeSeconds = 0.2f;

    readonly MenuBackgroundView _view;
    MenuSceneSelector _selector = null!;

    MenuSceneDefinition? _scene;
    RecordedVehicle? _vehicle;
    string _bus = "";
    float _sceneElapsed;
    float _fadeInRemaining;
    float _fadeDuration;
    float _fadeRemaining;
    int _failedSpawns;

    public MenuSceneDirector(MenuBackgroundView view) {
        _view = view ?? throw new ArgumentNullException(nameof(view));
    }

    public Phase CurrentPhase { get; private set; } = Phase.Idle;

    /// <summary>0 = transparent, 1 = full black. The view draws this as an overlay.</summary>
    public float FadeAlpha { get; private set; } = 1f;

    public MenuSceneDefinition? CurrentScene => _scene;
    public string CurrentBus => _bus;
    public RecordedVehicle? Vehicle => _vehicle;
    public float SceneElapsed => _sceneElapsed;

    /// <summary>Number of completed scene swaps (used by tests).</summary>
    public int Transitions { get; private set; }

    public string LastError { get; private set; } = "";

    /// <summary>Starts the loop with a deterministic (or seeded) scene/vehicle sequence.</summary>
    public void Start(uint seed) {
        MenuSceneCatalog? catalog = _view.Catalog;
        if (catalog == null || catalog.PlayableScenes.Count == 0) {
            LastError = "没有可播放的菜单场景";
            return;
        }
        _selector = new MenuSceneSelector(catalog.PlayableScenes, seed);
        BeginScene(_selector.PickScene());
    }

    /// <summary>Starts a specific scene (screenshots/tests); the next swap still uses the seed order.</summary>
    public bool ForceScene(string unitNameOrRecordSuffix, uint seed) {
        MenuSceneCatalog? catalog = _view.Catalog;
        if (catalog == null || catalog.PlayableScenes.Count == 0) {
            LastError = "没有可播放的菜单场景";
            return false;
        }
        MenuSceneDefinition? scene = _view.FindScene(unitNameOrRecordSuffix);
        if (scene == null || !scene.IsPlayable) {
            LastError = $"找不到可播放场景: {unitNameOrRecordSuffix}";
            return false;
        }
        _selector = new MenuSceneSelector(catalog.PlayableScenes, seed);
        BeginScene(scene);
        return true;
    }

    /// <summary>Per-frame update; the view calls this from <c>_Process</c>.</summary>
    public void Tick(float deltaSeconds) {
        if (!(deltaSeconds > 0f) || !float.IsFinite(deltaSeconds)) {
            return;
        }

        switch (CurrentPhase) {
            case Phase.Playing:
                TickPlaying(deltaSeconds);
                break;
            case Phase.FadingOut:
                TickFadingOut(deltaSeconds);
                break;
        }
    }

    void TickPlaying(float deltaSeconds) {
        _sceneElapsed += deltaSeconds;
        if (_scene is not { UseFollowCamera: true }) {
            _view.CameraRig?.Tick(deltaSeconds);
        }

        if (_fadeInRemaining > 0f) {
            _fadeInRemaining = Mathf.Max(0f, _fadeInRemaining - deltaSeconds);
            FadeAlpha = _scene is { FadeInSeconds: > 0f }
                ? Mathf.Clamp(_fadeInRemaining / _scene.FadeInSeconds, 0f, 1f)
                : 0f;
            _view.SetFadeAlpha(FadeAlpha);
        } else {
            FadeAlpha = 0f;
        }

        if (_vehicle == null) {
            return;
        }

        _vehicle.Tick(deltaSeconds);
        if (_scene is { UseFollowCamera: true }) {
            _view.CameraRig?.FollowTick(deltaSeconds, _vehicle);
        }

        float fadeOut = _scene?.FadeOutSeconds ?? 1f;
        if (_vehicle.Finished || _vehicle.Player.RemainingSeconds <= fadeOut) {
            BeginFadeOut(Mathf.Max(MinFadeSeconds, fadeOut));
        }
    }

    void TickFadingOut(float deltaSeconds) {
        _fadeRemaining = Mathf.Max(0f, _fadeRemaining - deltaSeconds);
        FadeAlpha = 1f - _fadeRemaining / Mathf.Max(MinFadeSeconds, _fadeDuration);
        _view.SetFadeAlpha(Mathf.Clamp(FadeAlpha, 0f, 1f));

        if (_fadeRemaining <= 0f) {
            FadeAlpha = 1f;
            _view.SetFadeAlpha(1f);
            BeginScene(_selector.PickScene());
        }
    }

    void BeginFadeOut(float duration) {
        CurrentPhase = Phase.FadingOut;
        _fadeDuration = duration;
        _fadeRemaining = duration;
    }

    void BeginScene(MenuSceneDefinition scene) {
        DisposeVehicle();
        _scene = scene;
        _bus = _selector.PickBus(scene);
        _sceneElapsed = 0f;
        _failedSpawns = 0;

        RecordedVehicle? vehicle = RecordedVehicle.Spawn(_bus, scene.RecordedDrivePath,
            _view.WorldRoot!, out string error);
        while (vehicle == null && _failedSpawns < 3) {
            LastError = error;
            GD.PushWarning($"MenuSceneDirector: 场景 {scene.UnitName} 车辆创建失败（{error}），改选下一个场景");
            _failedSpawns++;
            scene = _selector.PickScene();
            _scene = scene;
            _bus = _selector.PickBus(scene);
            vehicle = RecordedVehicle.Spawn(_bus, scene.RecordedDrivePath, _view.WorldRoot!, out error);
        }
        if (vehicle == null) {
            CurrentPhase = Phase.Idle;
            LastError = $"连续 3 个场景无法创建车辆: {error}";
            GD.PushError($"MenuSceneDirector: {LastError}");
            return;
        }

        _vehicle = vehicle;
        _view.ApplyScene(scene);
        _view.CameraRig?.SetFollowCamera(scene.UseFollowCamera ? vehicle.CameraBehind : null);
        _view.CameraRig?.SetFollowTarget(scene.UseFollowCamera ? vehicle : null);

        FadeAlpha = 1f;
        _view.SetFadeAlpha(1f);
        _fadeInRemaining = Mathf.Max(0f, scene.FadeInSeconds);
        CurrentPhase = Phase.Playing;
        Transitions++;
    }

    void DisposeVehicle() {
        if (_vehicle != null && IsInstanceValid(_vehicle)) {
            _vehicle.QueueFree();
        }
        _vehicle = null;
        _view.CameraRig?.SetFollowTarget(null);
        _view.CameraRig?.SetFollowCamera(null);
    }
}

