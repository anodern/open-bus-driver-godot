using BusDriver.Core.Game;
using BusDriver.Core.fs.units;

namespace BusDriver.Core.menu;

/// <summary>
/// One playable main-menu background scene: the recorded drive, the candidate vehicles, the
/// fade timings, the authored camera move (or the follow-camera flag) and the environment indices.
/// Immutable snapshot of a <see cref="MenuSceneData"/> unit; selection and playback work on this
/// instead of the mutable SII unit.
/// </summary>
public sealed class MenuSceneDefinition {
    /// <summary>Scene unit name from the SII document (<c>.fsmile</c> …).</summary>
    public string UnitName { get; init; } = "";

    /// <summary>Recording path (<c>/def/menu/**/*_record.sii</c>); empty when the scene is unusable.</summary>
    public string RecordedDrivePath { get; init; } = "";

    /// <summary>Vehicle unit names (<c>vehicle.generic1</c> …); one is drawn per scene.</summary>
    public string[] FeasibleBuses { get; init; } = [];

    public float FadeInSeconds { get; init; }
    public float FadeOutSeconds { get; init; }

    /// <summary>True for the "follow" scenes: a chase camera instead of the authored placements.</summary>
    public bool UseFollowCamera { get; init; }

    public SiiPlacement CameraStart { get; init; } = SiiPlacementText.Identity;
    public SiiPlacement CameraEnd { get; init; } = SiiPlacementText.Identity;

    /// <summary>Authored FOV values; the original menu path never applied them (kept for reference).</summary>
    public float CameraStartFov { get; init; } = 90f;
    public float CameraEndFov { get; init; } = 90f;

    /// <summary>Camera move window in seconds; outside it the pose is clamped to start/end.</summary>
    public float CameraStartSeconds { get; init; }
    public float CameraEndSeconds { get; init; }

    /// <summary>Environment presets; -1 means "not specified".</summary>
    public int WeatherIndex { get; init; } = -1;
    public int SkyIndex { get; init; } = -1;
    public int SunIndex { get; init; } = -1;

    /// <summary>True when the scene can actually be played (a recording path is present).</summary>
    public bool IsPlayable => !string.IsNullOrWhiteSpace(RecordedDrivePath) && FeasibleBuses.Length > 0;

    public static MenuSceneDefinition FromUnit(MenuSceneData data) {
        return new MenuSceneDefinition {
            UnitName = data.UnitName ?? "",
            RecordedDrivePath = data.recordedDriveData ?? "",
            FeasibleBuses = data.feasibleBuses.Length == 0 ? [] : (string[])data.feasibleBuses.Clone(),
            FadeInSeconds = data.fadeInTimer,
            FadeOutSeconds = data.fadeOutTimer,
            UseFollowCamera = data.useFollowCamera,
            CameraStart = data.cameraStartPlacement,
            CameraEnd = data.cameraEndPlacement,
            CameraStartFov = data.cameraStartFov,
            CameraEndFov = data.cameraEndFov,
            CameraStartSeconds = data.cameraStartTimer,
            CameraEndSeconds = data.cameraEndTimer,
            WeatherIndex = data.weatherIndex,
            SkyIndex = data.skyIndex,
            SunIndex = data.sunIndex,
        };
    }

    public override string ToString() => $"MenuScene({UnitName})";
}
