using System.Collections.Generic;
using BusDriver.Core;
using BusDriver.Core.Audio;
using BusDriver.Core.fs.units;
using BusDriver.Core.Vfs;

namespace BusDriver.Vehicle;

/// <summary>
/// SII-unit → <see cref="SiiVehicleSoundDefinition"/> adapter for the legacy per-vehicle sound group.
///
/// <para>Reads the <c>sound_group_data</c> resolved from <c>driveable_vehicle_data.sdata_ext</c>
/// (cross-file resolution is handled by <c>SiiSoundGroupResolver</c> during SII parsing) and hands a
/// plain data definition to the engine-independent <see cref="SiiVehicleAudioProfileBuilder"/>.</para>
///
/// <para>The original game has no separate layer gain in the SII data: the four engine loops share
/// the code-side base gain, while SII supplies the sample name, <c>looped</c>, the rpm window
/// (<c>min_rpm..max_rpm</c>) and the pitch window (<c>min_frequency..max_frequency</c>). Interior
/// group <c>sdata_int</c> is accepted by the parser but intentionally not used here yet (it is an
/// empty group in the shipped data and there is no cabin-transfer audio stage).</para>
/// </summary>
public static class SiiVehicleSoundProfileBuilder {
    /// <summary>
    /// Builds a per-vehicle profile from <paramref name="data"/>. Returns null (and a diagnostic)
    /// when the vehicle has no resolvable sound group / no usable engine loops; callers must keep
    /// the built-in default fallback.
    /// </summary>
    public static CompiledVehicleAudioProfile? TryBuild(
        DriveableVehicleData? data,
        IVirtualFileSystem? vfs,
        out string message) {
        if (data == null) {
            message = "no driveable vehicle data";
            return null;
        }

        SoundGroupData? group = data.sdataExt;
        if (group == null) {
            message = "vehicle SII has no resolvable sdata_ext sound group";
            return null;
        }

        var layers = new List<SiiEngineLayerDefinition>(4);
        AddEngineLayer(layers, group.Idle, "idle", EngineAudioLayerKind.Idle,
            EngineAudioPitchMode.Natural, EngineAudioGainMode.RpmFadeOut, 0f, 0f);
        AddEngineLayer(layers, group.LowFreq, "combustion_low", EngineAudioLayerKind.Combustion,
            EngineAudioPitchMode.RpmMapped, EngineAudioGainMode.Constant, 0f, 0f);
        AddEngineLayer(layers, group.HighFreq, "combustion_high", EngineAudioLayerKind.Combustion,
            EngineAudioPitchMode.RpmMapped, EngineAudioGainMode.RpmLoadMix, 1.3f, 0.5f);
        AddEngineLayer(layers, group.Tick, "mechanical_tick", EngineAudioLayerKind.Mechanical,
            EngineAudioPitchMode.RpmMapped, EngineAudioGainMode.RpmLoadMix, 1.0f, 0.3f);

        var definition = new SiiVehicleSoundDefinition {
            GroupUnit = group.UnitName ?? "",
            EngineLayers = layers,
            DoorOpen = ToSample(group.DoorOpen),
            DoorClose = ToSample(group.DoorClose),
            Horn = ToSample(group.Horn),
            AirBrake = ToSamples(group.AirBrake),
            ChangeGear = ToSample(group.ChangeGear),
            Reverse = ToSample(group.Reverse),
            Blinker = ToSample(group.Blinker),
            StopRequest = ToSample(group.ExitRequest),
            NextStop = ToSample(group.NextStop),
            CurrentStop = ToSample(group.CurrentStop),
            Money = ToSample(group.Money),
            PlusBonus = ToSample(group.PlusBonus),
            MinusBonus = ToSample(group.MinusBonus),
            PassengerHappy = ToSample(group.PassengerHappy),
            PassengerUnhappy = ToSample(group.PassengerUnhappy),
            PassengerEnter = ToSample(group.PassengerEnter),
            CrashMetal = ToSamples(group.CrashMetal),
            CrashSoft = ToSamples(group.CrashSoft),
            CrashScratch = ToSamples(group.CrashScratch),
            PassengerScream = ToSamples(group.PassengerScream),
        };

        return SiiVehicleAudioProfileBuilder.Build(definition, vfs, out message);
    }

    private static void AddEngineLayer(
        List<SiiEngineLayerDefinition> layers,
        SoundEngineData? unit,
        string id,
        EngineAudioLayerKind kind,
        EngineAudioPitchMode pitchMode,
        EngineAudioGainMode gainMode,
        float gainRpmWeight,
        float gainLoadWeight) {
        if (unit == null) {
            return;
        }
        SiiAudioSampleDefinition? sample = ToSample(unit);
        if (sample == null) {
            return;
        }
        layers.Add(new SiiEngineLayerDefinition {
            Id = id,
            Kind = kind,
            Sample = sample,
            MinRpm = unit.MinRpm,
            MaxRpm = unit.MaxRpm,
            MinFrequency = unit.MinFrequency,
            MaxFrequency = unit.MaxFrequency,
            PitchMode = pitchMode,
            GainMode = gainMode,
            GainRpmWeight = gainRpmWeight,
            GainLoadWeight = gainLoadWeight,
        });
    }

    private static SiiAudioSampleDefinition? ToSample(SoundData? unit) {
        if (unit == null) {
            return null;
        }
        string path = GamePaths.NormalizeRelativePath(unit.Name ?? "");
        if (path.Length == 0) {
            return null;
        }
        return new SiiAudioSampleDefinition {
            VfsPath = path,
            Looped = unit.Looped,
            Is2D = unit.Is2d,
        };
    }

    private static IReadOnlyList<SiiAudioSampleDefinition> ToSamples(SoundData[]? units) {
        if (units == null || units.Length == 0) {
            return System.Array.Empty<SiiAudioSampleDefinition>();
        }
        var list = new List<SiiAudioSampleDefinition>(units.Length);
        foreach (SoundData unit in units) {
            SiiAudioSampleDefinition? sample = ToSample(unit);
            if (sample != null) {
                list.Add(sample);
            }
        }
        return list;
    }
}
