using BusDriver.Core.Vehicle.Powertrain;
using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Code-built default presets so the system is usable without authoring .tres files. Geometry uses
/// the +Z forward convention. Values are representative of a European 6x4 tractor and a tri-axle
/// semi-trailer and are intended as a tuning starting point.
/// </summary>
public static class VehiclePresetFactory {
    /// <summary>
    /// Attaches the realistic driving-system resources shared by every code-built preset: tyre model
    /// (load sensitivity, relaxation, rolling resistance), air-brake system and electronic aids.
    /// A .tres preset can still override any of these.
    /// </summary>
    private static void ApplySimulationPresets(VehiclePreset preset) {
        preset.TireModel ??= new TireModelPreset();
        preset.BrakeSystem ??= new BrakeSystemPreset();
        preset.DrivingAids ??= new DrivingAidsPreset();
    }

    private static WheelPreset SteerWheel() => new() {
        Radius = 0.52f,
        Width = 0.38f,
        Mass = 90f,
        SuspensionTravel = 0.35f,
        // ~2.2x static load per steer wheel (8000 kg / 2 axles share).
        SpringMaxForce = 48000f,
        DamperBumpSlow = 18000f,
        DamperBumpFast = 14000f,
        DamperReboundSlow = 20000f,
        DamperReboundFast = 16000f,
        LoadRating = 50000f,
        RollingResistanceTorque = 70f,
    };

    private static WheelPreset DriveWheel() => new() {
        Radius = 0.52f,
        Width = 0.60f, // dual tires combined
        Mass = 140f,
        SuspensionTravel = 0.32f,
        SpringMaxForce = 40000f,
        DamperBumpSlow = 26000f,
        DamperBumpFast = 20000f,
        DamperReboundSlow = 30000f,
        DamperReboundFast = 23000f,
        LoadRating = 90000f,
        RollingResistanceTorque = 95f,
    };

    private static WheelPreset TrailerWheel() => new() {
        Radius = 0.50f,
        Width = 0.55f,
        Mass = 120f,
        SuspensionTravel = 0.36f,
        SpringMaxForce = 55000f,
        DamperBumpSlow = 24000f,
        DamperBumpFast = 18000f,
        DamperReboundSlow = 28000f,
        DamperReboundFast = 21000f,
        LoadRating = 85000f,
        RollingResistanceTorque = 95f,
    };

    /// <summary>A 6x4 tractor unit: front steering axle, two driven rear axles with dual tires.</summary>
    public static VehiclePreset Tractor6x4() {
        var preset = new VehiclePreset {
            DisplayName = "6x4 Tractor",
            Mass = 8000f,
            CenterOfMass = new Vector3(0f, 0.2f, -0.6f),
            // Keep the box bottom above wheel contact so the chassis collider does not land first.
            BodyColliderExtents = new Vector3(1.25f, 0.75f, 3.1f),
            BodyColliderOffset = new Vector3(0f, 1.05f, 0f),
            DragArea = 6.5f,
            DefaultFriction = FrictionPreset.Tarmac(),
            Engine = new EnginePreset { MaxTorque = 2400f, IdleRpm = 600f, MaxRpm = 2200f, PeakTorqueRpm = 1150f },
            Transmission = new TransmissionPreset(),
            MaxSteerAngle = 38f,
        };
        ApplySimulationPresets(preset);

        preset.Axles.Add(new AxlePreset {
            Name = "Front",
            PositionZ = 1.9f,
            MountHeight = 0.30f,
            TrackWidth = 2.0f,
            Wheel = SteerWheel(),
            IsSteering = true,
            SteerCoefficient = 1f,
            BrakeCoefficient = 0.9f,
            HandbrakeCoefficient = 0f,
        });
        preset.Axles.Add(new AxlePreset {
            Name = "Drive1",
            PositionZ = -1.4f,
            MountHeight = 0.30f,
            TrackWidth = 1.85f,
            Wheel = DriveWheel(),
            IsPowered = true,
            PowerBias = 1f,
            Differential = DifferentialType.LimitedSlip,
            BrakeCoefficient = 1f,
            HandbrakeCoefficient = 1f,
        });
        preset.Axles.Add(new AxlePreset {
            Name = "Drive2",
            PositionZ = -2.75f,
            MountHeight = 0.30f,
            TrackWidth = 1.85f,
            Wheel = DriveWheel(),
            IsPowered = true,
            PowerBias = 1f,
            Differential = DifferentialType.LimitedSlip,
            BrakeCoefficient = 1f,
            HandbrakeCoefficient = 1f,
        });

        return preset;
    }

    /// <summary>A tri-axle semi-trailer: no drive, brakes slaved to the towing vehicle.</summary>
    public static VehiclePreset SemiTrailer() {
        var preset = new VehiclePreset {
            DisplayName = "Tri-axle Semi-trailer",
            IsTrailer = true,
            Mass = 15000f,
            CenterOfMass = new Vector3(0f, 0.3f, -1.0f),
            BodyColliderExtents = new Vector3(1.3f, 1.2f, 6.5f),
            BodyColliderOffset = new Vector3(0f, 1.75f, 0f),
            DragArea = 8.0f,
            DefaultFriction = FrictionPreset.Tarmac(),
            MaxSteerAngle = 0f,
            MaxBrakeTorque = 16000f,
            HandbrakeTorque = 18000f,
        };
        ApplySimulationPresets(preset);

        float[] axleZ = { -3.8f, -4.9f, -6.0f };
        for (int i = 0; i < axleZ.Length; i++) {
            preset.Axles.Add(new AxlePreset {
                Name = $"Trailer{i + 1}",
                PositionZ = axleZ[i],
                MountHeight = 0.30f,
                TrackWidth = 1.85f,
                Wheel = TrailerWheel(),
                IsSteering = false,
                IsPowered = false,
                BrakeCoefficient = 1f,
                HandbrakeCoefficient = 1f,
            });
        }

        return preset;
    }

    private static WheelPreset BusRearWheel() => new() {
        Radius = 0.52f,
        Width = 0.55f,
        Mass = 110f,
        SuspensionTravel = 0.34f,
        SpringMaxForce = 100000f,
        DamperBumpSlow = 28000f,
        DamperBumpFast = 22000f,
        DamperReboundSlow = 32000f,
        DamperReboundFast = 24000f,
        LoadRating = 95000f,
        RollingResistanceTorque = 85f,
    };

    /// <summary>Two-axle city bus: front steer, rear drive. Default geometry until PMG locators override.</summary>
    public static VehiclePreset CityBus2Axle() {
        var preset = new VehiclePreset {
            DisplayName = "City Bus",
            Mass = 13500f,
            // Body origin sits ~0.95 m above the ground at rest; the centre of mass is ~1.4 m above
            // the road (typical low-floor city bus), which keeps the rollover threshold realistic.
            CenterOfMass = new Vector3(0f, 0.45f, -0.3f),
            CenterOfMassHeightRatio = 0.42f,
            CenterOfMassLongitudinalRatio = 0.42f,
            AutoCenterOfMass = true,
            BodyColliderExtents = new Vector3(1.25f, 1.5f, 6.0f),
            BodyColliderOffset = new Vector3(0f, 0.9f, 0f),
            DragArea = 7.2f,
            DefaultFriction = FrictionPreset.Tarmac(),
            // A 12–13 t city bus: ~1600 Nm, governed to ~2200 rpm, 5-speed automatic with a
            // short final drive (top gear cruises at ~1500 rpm at 80 km/h).
            Engine = new EnginePreset {
                MaxTorque = 1600f,
                IdleRpm = 600f,
                MaxRpm = 2200f,
                PeakTorqueRpm = 1200f,
                EngineBrakingCoeff = 0.9f,
            },
            Transmission = new TransmissionPreset {
                ForwardGearRatios = new[] { 3.36f, 2.0f, 1.42f, 1.0f, 0.75f },
                FinalDriveRatio = 5.0f,
                Efficiency = 0.92f,
                UpshiftRpm = 1700f,
                DownshiftRpm = 1000f,
                ShiftTime = 0.55f,
                PostShiftBan = 1.0f,
                MinUpshiftSpeed = 2.0f,
                Automatic = true,
            },
            MaxSteerAngle = 45f,
            HighSpeedSteerFactor = 0.3f,
            SteerSpeedReference = 22f,
            SteerRate = 120f,
            SteerHighSpeedRate = 18f,
            SteerSpeedCurveExponent = 1.6f,
            MaxBrakeTorque = 16000f,
            HandbrakeTorque = 20000f,
        };
        ApplySimulationPresets(preset);
        preset.BrakeSystem.FrontBrakeShare = 0.58f;

        preset.Axles.Add(new AxlePreset {
            Name = "Front",
            PositionZ = 3.2f,
            // Wheel axle hangs ~0.20 m below the body origin; with a 0.52 m tyre + 35% spring
            // compression this puts the body origin ~0.95 m above the road at rest.
            MountHeight = -0.20f,
            TrackWidth = 2.06f,
            Wheel = SteerWheel(),
            IsSteering = true,
            SteerCoefficient = 1f,
            BrakeCoefficient = 0.85f,
            // A bus rolls visibly (but must not tip at 0.5–0.6 g): stiffer bars keep the body roll
            // under ~8° at the limit while the tyre load transfer still limits lateral grip.
            AntiRollBarForce = 42000f,
        });
        preset.Axles.Add(new AxlePreset {
            Name = "Rear",
            PositionZ = -2.8f,
            MountHeight = -0.21f,
            TrackWidth = 1.86f,
            // Bus rear axle carries most of the mass — use a stiffer wheel than the 6×4 drive tire.
            Wheel = BusRearWheel(),
            IsPowered = true,
            PowerBias = 1f,
            Differential = DifferentialType.Open,
            BrakeCoefficient = 1f,
            HandbrakeCoefficient = 1f,
            AntiRollBarForce = 38000f,
        });

        return preset;
    }

    // ------------------------------------------------------------------------------------------------
    // Electrified dev profiles (P1 BEV + P2 parallel hybrid).
    // ------------------------------------------------------------------------------------------------

    /// <summary>
    /// Fresh calibration for the development battery-electric substitute vehicle. Values are the
    /// project defaults (a city-bus-class central motor + fixed reduction); they are explicitly a
    /// dev calibration, not a manufacturer specification, and are copied per instance.
    /// </summary>
    public static ElectrifiedPowertrainPreset DevBevProfile() {
        return new ElectrifiedPowertrainPreset {
            Kind = PowertrainKind.BatteryElectric,
            ProfileId = "dev-bev-citybus",
            SourceNote = "project dev calibration (development substitute vehicle, not a manufacturer spec)",
        };
    }

    /// <summary>
    /// Fresh calibration for the development parallel-AMT hybrid substitute vehicle: a smaller
    /// traction battery than the BEV (the engine is the range extender), a city-bus-sized motor for
    /// electric launch / assist / regen, and C0 / SOC thresholds that allow a real EV launch before
    /// the engine starts.
    /// </summary>
    public static HybridPowertrainPreset DevHybridProfile() {
        return new HybridPowertrainPreset {
            Kind = PowertrainKind.ParallelHybrid,
            ProfileId = "dev-hybrid-citybus",
            SourceNote = "project dev calibration (development substitute parallel-hybrid vehicle, not a manufacturer spec)",
            UsableCapacityKwh = 60f,
            InitialSoc = 0.65f,
            MaxDischargePowerKw = 150f,
            MaxChargePowerKw = 120f,
            PeakTorqueNm = 1200f,
            ContinuousTorqueNm = 800f,
            PeakPowerKw = 150f,
            MaxSpeedRpm = 4000f,
            MaxRegenTorqueNm = 1200f,
            MaxRegenPowerKw = 120f,
            BatteryMassKg = 800f,
            MotorMassKg = 250f,
            RegenCoastTorqueNm = 250f,
            RegenPedalTorqueNm = 1200f,
            CreepTorqueNm = 0f,
        };
    }

    /// <summary>
    /// Development substitute battery-electric two-axle city bus: built from
    /// <see cref="CityBus2Axle"/> (geometry/brakes/aids unchanged), the diesel engine and
    /// transmission removed, and the dev BEV profile bound. The profile's battery + motor mass is
    /// added to <see cref="VehiclePreset.Mass"/> exactly once and the suspension is re-scaled.
    /// </summary>
    public static VehiclePreset BatteryElectricCityBus2Axle() {
        VehiclePreset preset = CityBus2Axle();
        preset.DisplayName = "BEV City Bus (dev)";
        ElectrifiedPowertrainPreset profile = DevBevProfile();
        RequireValidProfile(profile);
        VehiclePresetBuilder.ApplyElectrifiedProfile(preset, profile);
        return preset;
    }

    /// <summary>
    /// Development substitute parallel-AMT hybrid two-axle city bus: the city-bus chassis/brakes/aids
    /// with its diesel engine **kept**, a 6-speed automated-manual transmission (torque-interrupt
    /// shifts, no torque converter) and the dev hybrid profile bound. The profile's battery + motor
    /// mass is added to <see cref="VehiclePreset.Mass"/> exactly once and the suspension is re-scaled.
    /// </summary>
    public static VehiclePreset ParallelHybridCityBus2Axle() {
        VehiclePreset preset = CityBus2Axle();
        preset.DisplayName = "Hybrid City Bus (dev)";
        preset.Transmission = new TransmissionPreset {
            ForwardGearRatios = new[] { 6.0f, 3.6f, 2.35f, 1.6f, 1.12f, 0.78f },
            ReverseGearRatio = 5.5f,
            FinalDriveRatio = 4.6f,
            Efficiency = 0.92f,
            UpshiftRpm = 1700f,
            DownshiftRpm = 1000f,
            UpshiftThrottleBoostRpm = 400f,
            DownshiftThrottleBoostRpm = 300f,
            ShiftTime = 0.45f,
            PostShiftBan = 1.0f,
            MinUpshiftSpeed = 2.0f,
            Automatic = true,
            // AMT: the adapter owns the torque interrupt; there is no hydraulic torque converter.
            TorqueConverterEnabled = false,
        };
        HybridPowertrainPreset profile = DevHybridProfile();
        RequireValidProfile(profile);
        VehiclePresetBuilder.ApplyElectrifiedProfile(preset, profile);
        return preset;
    }

    /// <summary>
    /// Resolves the dev powertrain override selected by the <c>BUSDRIVER_POWERTRAIN</c> environment
    /// variable (<c>diesel</c>, <c>bev</c>, or <c>hybrid</c>). When the variable is unset this returns
    /// null so the loader can apply the data-driven catalog binding from
    /// <c>config/powertrain/profiles.json</c>; an explicit value always wins over the catalog. The
    /// returned profile is passed through the real loader assembly chain; <c>null</c> means "no
    /// explicit override". Unknown values are reported and fall back to the catalog/diesel path
    /// (never guessed silently).
    /// </summary>
    public static ElectrifiedPowertrainPreset? ResolveDevElectrifiedProfile() {
        string raw = System.Environment.GetEnvironmentVariable("BUSDRIVER_POWERTRAIN");
        string mode = string.IsNullOrWhiteSpace(raw) ? "" : raw.Trim().ToLowerInvariant();
        switch (mode) {
            case "":
                GD.Print("[Powertrain] BUSDRIVER_POWERTRAIN unset -> data-driven catalog binding " +
                         "(config/powertrain/profiles.json); unbound vehicles keep the diesel chain.");
                return null;

            case "diesel":
                GD.Print("[Powertrain] BUSDRIVER_POWERTRAIN=diesel -> explicit diesel (catalog ignored).");
                return null;

            case "bev":
            case "electric": {
                ElectrifiedPowertrainPreset profile = DevBevProfile();
                RequireValidProfile(profile);
                GD.Print($"[Powertrain] BUSDRIVER_POWERTRAIN={mode} -> dev BEV profile " +
                         $"'{profile.ProfileId}' (battery {profile.UsableCapacityKwh:0} kWh, " +
                         $"motor {profile.PeakPowerKw:0} kW).");
                return profile;
            }

            case "hybrid":
            case "phev": {
                HybridPowertrainPreset profile = DevHybridProfile();
                RequireValidProfile(profile);
                GD.Print($"[Powertrain] BUSDRIVER_POWERTRAIN={mode} -> dev parallel-hybrid profile " +
                         $"'{profile.ProfileId}' (battery {profile.UsableCapacityKwh:0} kWh, " +
                         $"motor {profile.PeakPowerKw:0} kW, C0 {profile.C0CapacityNm:0} Nm, " +
                         "engine kept).");
                return profile;
            }

            default:
                GD.PushError($"VehiclePresetFactory: unknown BUSDRIVER_POWERTRAIN='{raw}' " +
                             "(expected 'diesel', 'bev' or 'hybrid'); using the diesel chain.");
                return null;
        }
    }

    private static void RequireValidProfile(ElectrifiedPowertrainPreset profile) {
        if (profile == null) {
            const string nullMessage = "VehiclePresetFactory: null electrified profile; refusing to fall back to diesel.";
            GD.PushError(nullMessage);
            throw new System.InvalidOperationException(nullMessage);
        }
        if (profile.Validate(out string error)) {
            return;
        }
        string message = $"VehiclePresetFactory: invalid electrified profile " +
                         $"'{profile.ProfileId}': {error}; refusing to fall back to diesel.";
        GD.PushError(message);
        throw new System.InvalidOperationException(message);
    }
}
