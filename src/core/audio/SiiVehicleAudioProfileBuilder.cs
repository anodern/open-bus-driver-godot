using System;
using System.Collections.Generic;
using BusDriver.Core.Vfs;

namespace BusDriver.Core.Audio;

/// <summary>
/// One legacy SII sound sample. <see cref="VfsPath"/> is already normalized for
/// <see cref="IVirtualFileSystem"/> (game-relative, no leading slash).
/// </summary>
public sealed class SiiAudioSampleDefinition {
    public string VfsPath { get; init; } = "";
    public bool Looped { get; init; } = true;
    /// <summary>SII <c>is_2d</c>: true = non-positional playback.</summary>
    public bool Is2D { get; init; }
    public float GainDb { get; init; }
}

/// <summary>
/// One engine loop from a legacy <c>sound_group_data</c> (<c>idle</c>/<c>low_freq</c>/
/// <c>high_freq</c>/<c>tick</c>) with its SII rpm window and pitch (playback-rate) window.
/// </summary>
public sealed class SiiEngineLayerDefinition {
    /// <summary>Compiled layer id ("idle", "combustion_low", "combustion_high", "mechanical_tick").</summary>
    public string Id { get; init; } = "";
    public EngineAudioLayerKind Kind { get; init; }
    public SiiAudioSampleDefinition? Sample { get; init; }
    public float MinRpm { get; init; }
    public float MaxRpm { get; init; }
    /// <summary>SII <c>min_frequency</c> = lower playback-rate multiplier (pitch).</summary>
    public float MinFrequency { get; init; } = 1f;
    /// <summary>SII <c>max_frequency</c> = upper playback-rate multiplier (pitch).</summary>
    public float MaxFrequency { get; init; } = 1f;
    public EngineAudioPitchMode PitchMode { get; init; } = EngineAudioPitchMode.RpmMapped;
    public EngineAudioGainMode GainMode { get; init; } = EngineAudioGainMode.Constant;
    public float GainRpmWeight { get; init; }
    public float GainLoadWeight { get; init; }
}

/// <summary>
/// Plain-data projection of one vehicle's <c>sound_group_data</c>. The SII unit reader in
/// <c>src/vehicle/audio/</c> fills this; <see cref="SiiVehicleAudioProfileBuilder"/> is pure C# so
/// the mapping is testable without Godot.
/// </summary>
public sealed class SiiVehicleSoundDefinition {
    /// <summary>SII group name, e.g. <c>sound.xmq.ext</c>.</summary>
    public string GroupUnit { get; init; } = "";
    /// <summary>Definition document, e.g. <c>def/vehicle/sound/xmq-ext.sii</c> (diagnostics only).</summary>
    public string SourceFile { get; init; } = "";
    public IReadOnlyList<SiiEngineLayerDefinition> EngineLayers { get; init; } =
        Array.Empty<SiiEngineLayerDefinition>();
    public SiiAudioSampleDefinition? DoorOpen { get; init; }
    public SiiAudioSampleDefinition? DoorClose { get; init; }
    public SiiAudioSampleDefinition? Horn { get; init; }

    // Legacy body/event slots. Arrays keep the SII order (air_brake[0..5], crash_* variants ...).
    public IReadOnlyList<SiiAudioSampleDefinition> AirBrake { get; init; } =
        Array.Empty<SiiAudioSampleDefinition>();
    public SiiAudioSampleDefinition? ChangeGear { get; init; }
    public SiiAudioSampleDefinition? Reverse { get; init; }
    public SiiAudioSampleDefinition? Blinker { get; init; }
    public SiiAudioSampleDefinition? StopRequest { get; init; }
    public SiiAudioSampleDefinition? NextStop { get; init; }
    public SiiAudioSampleDefinition? CurrentStop { get; init; }
    public SiiAudioSampleDefinition? Money { get; init; }
    public SiiAudioSampleDefinition? PlusBonus { get; init; }
    public SiiAudioSampleDefinition? MinusBonus { get; init; }
    public SiiAudioSampleDefinition? PassengerHappy { get; init; }
    public SiiAudioSampleDefinition? PassengerUnhappy { get; init; }
    public SiiAudioSampleDefinition? PassengerEnter { get; init; }
    public IReadOnlyList<SiiAudioSampleDefinition> CrashMetal { get; init; } =
        Array.Empty<SiiAudioSampleDefinition>();
    public IReadOnlyList<SiiAudioSampleDefinition> CrashSoft { get; init; } =
        Array.Empty<SiiAudioSampleDefinition>();
    public IReadOnlyList<SiiAudioSampleDefinition> CrashScratch { get; init; } =
        Array.Empty<SiiAudioSampleDefinition>();
    public IReadOnlyList<SiiAudioSampleDefinition> PassengerScream { get; init; } =
        Array.Empty<SiiAudioSampleDefinition>();
}

/// <summary>
/// Compiles a legacy SII vehicle sound group into the runtime <see cref="CompiledVehicleAudioProfile"/>
/// used by the vehicle audio controller.
///
/// <para><b>Mapping</b> (kept identical to the built-in <c>default_diesel</c> parity profile where the
/// original code hard-codes behavior; SII only supplies the sample, rpm window and frequency window):</para>
/// <list type="bullet">
/// <item><description><c>idle</c>: Idle + <c>RpmFadeOut</c> gain + <c>Natural</c> pitch (the original
/// engine never writes the idle layer pitch).</description></item>
/// <item><description><c>low_freq</c>: Combustion + <c>Constant</c> gain, pitch mapped by rpm window.</description></item>
/// <item><description><c>high_freq</c>: Combustion + <c>RpmLoadMix</c> (1.3 rpm / 0.5 load), pitch mapped.</description></item>
/// <item><description><c>tick</c>: Mechanical + <c>RpmLoadMix</c> (1.0 rpm / 0.3 load), pitch mapped.</description></item>
/// </list>
/// <para>All four layers share the original per-layer base gain (0.330 linear / -9.63 dB); the SII
/// data has no independent layer gain. Door/horn samples come from the same group.</para>
/// </summary>
public static class SiiVehicleAudioProfileBuilder {
    /// <summary>Original per-layer base gain (0.330 linear amplitude) used by the four engine layers.</summary>
    public const float LayerBaseGainDb = -9.63f;

    private const float DefaultResponseSeconds = 0.01f;
    private const float DefaultAudibleThreshold = 0.02f;
    private const float DefaultHornMaxHoldSeconds = 8f;

    /// <summary>
    /// Builds a profile from one SII sound group. Returns null (with a diagnostic) when there is no
    /// group or no usable engine loop; the caller then keeps the built-in default fallback.
    /// Never throws; malformed layers are skipped with a note in <paramref name="message"/>.
    /// </summary>
    public static CompiledVehicleAudioProfile? Build(
        SiiVehicleSoundDefinition? definition,
        IVirtualFileSystem? vfs,
        out string message) {
        if (definition == null) {
            message = "no SII sound group";
            return null;
        }

        var samples = new List<CompiledAudioSample>();
        var layers = new List<CompiledEngineAudioLayer>();
        var skipped = new List<string>();

        foreach (SiiEngineLayerDefinition layer in definition.EngineLayers) {
            if (layer == null || layer.Sample == null || string.IsNullOrWhiteSpace(layer.Sample.VfsPath)) {
                skipped.Add("empty sample");
                continue;
            }
            if (!(layer.MaxRpm > layer.MinRpm) || !float.IsFinite(layer.MaxRpm)
                || !float.IsFinite(layer.MinRpm) || layer.MinRpm < 0f) {
                skipped.Add($"{layer.Id}: invalid rpm window {layer.MinRpm}..{layer.MaxRpm}");
                continue;
            }

            string sampleId = "sii_engine_" + (string.IsNullOrWhiteSpace(layer.Id) ? layers.Count.ToString() : layer.Id);
            samples.Add(new CompiledAudioSample {
                Id = sampleId,
                VfsPath = layer.Sample.VfsPath,
                Looped = layer.Sample.Looped,
                Is2D = layer.Sample.Is2D,
                GainDb = layer.Sample.GainDb,
                Available = true,
            });

            layers.Add(new CompiledEngineAudioLayer {
                Id = string.IsNullOrWhiteSpace(layer.Id) ? sampleId : layer.Id,
                Kind = layer.Kind,
                SampleId = sampleId,
                MinRpm = layer.MinRpm,
                MaxRpm = layer.MaxRpm,
                MinPitch = SanitizeFrequency(layer.MinFrequency, layer.MaxFrequency, out float maxFrequency),
                MaxPitch = maxFrequency,
                PitchMode = layer.PitchMode,
                GainMode = layer.GainMode,
                GainDb = LayerBaseGainDb,
                GainRpmWeight = layer.GainRpmWeight,
                GainLoadWeight = layer.GainLoadWeight,
                LoadSensitivity = 0f,
                ResponseSeconds = DefaultResponseSeconds,
                AudibleThreshold = DefaultAudibleThreshold,
            });
        }

        if (layers.Count == 0) {
            message = $"SII sound group '{definition.GroupUnit}' has no usable engine loops"
                      + (skipped.Count > 0 ? $" ({string.Join("; ", skipped)})" : "");
            return null;
        }

        CompiledAudioSample? doorOpen = AddBodySample(samples, "sii_door_open", definition.DoorOpen);
        CompiledAudioSample? doorClose = AddBodySample(samples, "sii_door_close", definition.DoorClose);
        CompiledAudioSample? horn = AddBodySample(samples, "sii_horn", definition.Horn);

        // Every remaining legacy slot is a plain one-shot/loop instance in the original group.
        // The arrays are kept in SII order so random selection matches the shipped data.
        var body = new Dictionary<VehicleBodySoundKind, IReadOnlyList<CompiledBodySound>>();
        AddSingleBody(VehicleBodySoundKind.ChangeGear, "sii_change_gear", definition.ChangeGear);
        AddSingleBody(VehicleBodySoundKind.Reverse, "sii_reverse", definition.Reverse);
        AddSingleBody(VehicleBodySoundKind.Blinker, "sii_blinker", definition.Blinker);
        AddSingleBody(VehicleBodySoundKind.StopRequest, "sii_stop_request", definition.StopRequest);
        AddSingleBody(VehicleBodySoundKind.NextStop, "sii_next_stop", definition.NextStop);
        AddSingleBody(VehicleBodySoundKind.CurrentStop, "sii_current_stop", definition.CurrentStop);
        AddSingleBody(VehicleBodySoundKind.Money, "sii_money", definition.Money);
        AddSingleBody(VehicleBodySoundKind.PlusBonus, "sii_plus_bonus", definition.PlusBonus);
        AddSingleBody(VehicleBodySoundKind.MinusBonus, "sii_minus_bonus", definition.MinusBonus);
        AddSingleBody(VehicleBodySoundKind.PassengerHappy, "sii_passenger_happy", definition.PassengerHappy);
        AddSingleBody(VehicleBodySoundKind.PassengerUnhappy, "sii_passenger_unhappy", definition.PassengerUnhappy);
        AddSingleBody(VehicleBodySoundKind.PassengerEnter, "sii_passenger_enter", definition.PassengerEnter);
        AddBodyArray(VehicleBodySoundKind.AirBrake, "sii_air_brake", definition.AirBrake);
        AddBodyArray(VehicleBodySoundKind.CrashMetal, "sii_crash_metal", definition.CrashMetal);
        AddBodyArray(VehicleBodySoundKind.CrashSoft, "sii_crash_soft", definition.CrashSoft);
        AddBodyArray(VehicleBodySoundKind.CrashScratch, "sii_crash_scratch", definition.CrashScratch);
        AddBodyArray(VehicleBodySoundKind.PassengerScream, "sii_passenger_scream", definition.PassengerScream);

        void AddSingleBody(VehicleBodySoundKind kind, string id, SiiAudioSampleDefinition? source) {
            CompiledAudioSample? sample = AddBodySample(samples, id, source);
            if (sample == null) {
                return;
            }
            body[kind] = new[] {
                new CompiledBodySound {
                    SampleId = sample.Id,
                    Is2D = sample.Is2D,
                    Looped = sample.Looped,
                },
            };
        }

        void AddBodyArray(
            VehicleBodySoundKind kind,
            string idPrefix,
            IReadOnlyList<SiiAudioSampleDefinition> sources) {
            if (sources == null || sources.Count == 0) {
                return;
            }
            var list = new List<CompiledBodySound>(sources.Count);
            for (int i = 0; i < sources.Count; i++) {
                CompiledAudioSample? sample = AddBodySample(samples, $"{idPrefix}_{i}", sources[i]);
                if (sample == null) {
                    continue;
                }
                list.Add(new CompiledBodySound {
                    SampleId = sample.Id,
                    Is2D = sample.Is2D,
                    Looped = sample.Looped,
                });
            }
            if (list.Count > 0) {
                body[kind] = list;
            }
        }

        SiiEngineLayerDefinition? idle = FindLayer(definition, "idle");
        SiiEngineLayerDefinition? high = FindLayer(definition, "combustion_high");

        var profile = new CompiledVehicleAudioProfile {
            SchemaVersion = VehicleAudioProfile.CurrentSchemaVersion,
            ProfileId = "sii:" + (string.IsNullOrWhiteSpace(definition.GroupUnit) ? "vehicle" : definition.GroupUnit),
            Fidelity = "sii",
            Samples = VehicleAudioProfile.MarkAvailability(samples, vfs),
            Engine = new CompiledEngineAudioProfile {
                IdleRpmReference = idle is { MinRpm: > 0f } ? idle.MinRpm : 600f,
                MaxRpmReference = high is { MaxRpm: > 0f } ? high.MaxRpm : 2200f,
                DragTorqueReferenceNm = 300f,
                ExhaustBrakeReferenceNm = 420f,
                NormalizeLayerGains = false,
                RpmScale = 0.63f,
                RpmSlewUpPerSecond = 800f,
                RpmSlewDownPerSecond = 400f,
                LoadSlewUpPerSecond = 1.7f,
                LoadSlewDownPerSecond = 1.8f,
                UseThrottleLoad = true,
                Layers = layers,
            },
            Door = new CompiledDoorAudioProfile {
                OpenSampleId = doorOpen?.Id ?? "",
                CloseSampleId = doorClose?.Id ?? "",
                GainDb = 0f,
            },
            Horn = new CompiledHornAudioProfile {
                SampleId = horn?.Id ?? "",
                GainDb = 0f,
                MaxHoldSeconds = DefaultHornMaxHoldSeconds,
            },
            Body = new CompiledBodyAudioProfile { Sounds = body },
            Mix = new CompiledMixProfile {
                MasterGainDb = 0f,
                EngineGainDb = 0f,
                LayerFadeSeconds = 0.12f,
            },
            AllowGenericEngineFallback = false,
        };

        message = $"loaded SII sound group '{definition.GroupUnit}'"
                  + (string.IsNullOrWhiteSpace(definition.SourceFile) ? "" : $" from '{definition.SourceFile}'")
                  + $" ({layers.Count} engine layer(s), {profile.Samples.Count} sample(s))"
                  + (skipped.Count > 0 ? $"; skipped {string.Join("; ", skipped)}" : "");
        return profile;
    }

    private static CompiledAudioSample? AddBodySample(
        List<CompiledAudioSample> samples,
        string id,
        SiiAudioSampleDefinition? definition) {
        if (definition == null || string.IsNullOrWhiteSpace(definition.VfsPath)) {
            return null;
        }
        var sample = new CompiledAudioSample {
            Id = id,
            VfsPath = definition.VfsPath,
            Looped = definition.Looped,
            Is2D = definition.Is2D,
            GainDb = definition.GainDb,
            Available = true,
        };
        samples.Add(sample);
        return sample;
    }

    private static SiiEngineLayerDefinition? FindLayer(SiiVehicleSoundDefinition definition, string id) {
        foreach (SiiEngineLayerDefinition layer in definition.EngineLayers) {
            if (layer != null && string.Equals(layer.Id, id, StringComparison.Ordinal)) {
                return layer;
            }
        }
        return null;
    }

    /// <summary>
    /// Sanitizes the SII frequency window. Invalid/absent values fall back to 1.0 (natural pitch);
    /// a reversed window is swapped. Returns the lower bound and outputs the upper bound.
    /// </summary>
    private static float SanitizeFrequency(float min, float max, out float maxOut) {
        bool minValid = float.IsFinite(min) && min > 0f;
        bool maxValid = float.IsFinite(max) && max > 0f;
        if (!minValid && !maxValid) {
            maxOut = 1f;
            return 1f;
        }
        if (!minValid) {
            min = max;
        }
        if (!maxValid) {
            max = min;
        }
        if (max < min) {
            (min, max) = (max, min);
        }
        maxOut = max;
        return min;
    }
}
