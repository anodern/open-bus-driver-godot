using System;
using System.Linq;
using BusDriver;
using BusDriver.Core;
using BusDriver.Core.Audio;
using BusDriver.Core.Vehicle.Powertrain;
using BusDriver.Core.fs;
using BusDriver.Core.fs.units;
using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Dynamically loads a vehicle from SII <c>driveable_vehicle_data</c>: PMG body, PMC collider,
/// wheel visuals, and physics preset merged into a <see cref="VehicleController"/>.
/// </summary>
public static class VehicleLoader {
    public static VehicleController LoadFromSii(
        string siiPath,
        Node parent,
        float groundY = 2f,
        bool readPlayerInput = true,
        ElectrifiedPowertrainPreset? electrified = null) {
        VehicleLoadLog.Section($"LoadFromSii {siiPath}");

        // The same configuration stage that the vehicle-selection details use: SII merge -> powertrain
        // binding (explicit override, catalog, legacy diesel) -> profile validation/mass -> transmission
        // catalog. Keeping one resolver is what makes the window's parameters match the spawned vehicle.
        if (!VehicleConfigResolver.TryResolve(siiPath, electrified, loadGeometry: true,
                out ResolvedVehicleConfig config, out string configError)) {
            string message = configError;
            GD.PushError($"VehicleLoader: {message}");
            throw new InvalidOperationException(message);
        }

        DriveableVehicleData data = config.Data!;
        VehicleModelGeometry.LoadResult geometry = config.Geometry;
        VehiclePreset preset = config.Preset;

        VehicleLoadLog.Section("SII paths");
        VehicleLoadLog.Path("model", data.model);
        VehicleLoadLog.Path("animated_model", data.animatedModel);
        VehicleLoadLog.Path("collision", data.collision);
        VehicleLoadLog.Path("fwheel_model", data.fwheelModel);
        VehicleLoadLog.Path("rwheel_model", data.rwheelModel);
        VehicleLoadLog.Info(
            $"physics: wheel_mass={data.wheelMass} wheel_radius={data.wheelRadius} " +
            $"engine={data.engineData?.torque} brakes={data.brakesData?.torque}");

        VehicleLoadLog.Section("VehiclePreset");
        if (config.Electrified == null) {
            VehicleLoadLog.Info("powertrain profile: none bound -> legacy diesel chain (original logic).");
        }

        VehicleLoadLog.Info(
            $"preset '{preset.DisplayName}': mass={preset.Mass} axles={preset.Axles.Count} " +
            $"bodyCollider={preset.BodyColliderExtents}");

        var vehicle = new VehicleController {
            Name = preset.DisplayName,
            Preset = preset,
            ReadPlayerInput = readPlayerInput,
        };
        parent.AddChild(vehicle);
        VehicleLoadLog.Info($"VehicleController '{vehicle.Name}' added to '{parent.Name}'.");

        AttachBodyVisual(vehicle, geometry);
        VehicleLights.Attach(vehicle);
        AttachAnimations(vehicle, geometry, data);
        ApplyPmcCollider(vehicle, data.collision);

        AxleGeometry[] axles = VehicleModelGeometry.CollectAxlesInVehicleSpace(vehicle);
        if (axles.Length == 0) {
            VehicleLoadLog.Warn("Scene wheel collection empty; using pre-attach PMG estimate.");
            axles = geometry.Axles;
        }
        AlignWheels(vehicle, axles);
        AttachWheelVisuals(vehicle, data.fwheelModel, data.rwheelModel, axles);

        float[] referenceAxleLoads = VehiclePresetBuilder.EstimateAxleLoads(preset);
        Node3D visualBody = vehicle.GetNodeOrNull<Node3D>("VisualBody");
        Aabb? visualBounds = visualBody != null
            && VehicleWheelVisualBuilder.TryComputeMeshAabbInRootSpace(visualBody, out Aabb bounds)
            ? bounds
            : null;
        if (preset.AutoCenterOfMass) {
            VehicleLoadLog.Section("Center of mass");
            if (!VehicleCenterOfMassEstimator.TryApply(vehicle, visualBounds, preset)) {
                VehicleLoadLog.Warn(
                    $"Keeping preset CoM ({preset.CenterOfMass.X:F3}, {preset.CenterOfMass.Y:F3}, {preset.CenterOfMass.Z:F3})");
            }
        }
        Vector3 halfExtents = preset.BodyColliderExtents;
        vehicle.ApplyChassisInertia(visualBounds ?? new Aabb(preset.BodyColliderOffset - halfExtents, halfExtents * 2f));

        // Re-calibrate suspension spring/load ratings after actual wheel alignment & CoM estimation,
        // then push the updated WheelPreset values into each runtime WheelController.
        RecalibrateSuspensionAfterLoad(vehicle, preset, referenceAxleLoads);

        VehicleSpawnHelper.PlaceAtRest(vehicle, groundY);
        vehicle.CameraProfile = VehicleCameraProfile.FromSii(data);
        VehicleCameraProfile.LogFromSii(data, vehicle.CameraProfile);

        // Optional vehicle audio (P0/P3). Wrapped defensively: audio must never break vehicle loading,
        // and a failure leaves the vehicle completely silent instead of aborting the load. BEV/hybrid
        // profiles also get audio: the motor layer needs no profile samples, and a BEV must never fall
        // back to diesel engine sounds (that split is handled inside VehicleAudioController).
        //
        // The profile is compiled from this vehicle's own SII sound group (sdata_ext), so different
        // buses use their own samples/rpm windows. Missing/invalid groups fall back to the built-in
        // default diesel profile (the pre-existing behavior). BUSDRIVER_AUDIO_PROFILE still overrides
        // the SII group for debugging/tests.
        if (!preset.IsTrailer && (preset.Engine != null || preset.Electrified != null)) {
            try {
                CompiledVehicleAudioProfile? siiAudioProfile = null;
                string siiAudioMessage = "SII audio profile build skipped";
                try {
                    siiAudioProfile = SiiVehicleSoundProfileBuilder.TryBuild(
                        data, GamePaths.Vfs, out siiAudioMessage);
                } catch (Exception e) {
                    siiAudioMessage = $"SII audio profile build failed: {e.Message}";
                }

                VehicleAudioController.Attach(
                    vehicle,
                    siiProfile: siiAudioProfile,
                    siiProfileMessage: siiAudioMessage);
                VehicleLoadLog.Info(siiAudioProfile != null
                    ? $"Vehicle audio: {siiAudioMessage}"
                    : $"Vehicle audio: {siiAudioMessage}; using built-in default diesel profile");
            } catch (Exception e) {
                VehicleLoadLog.Warn($"Vehicle audio attach failed (audio disabled for this vehicle): {e.Message}");
            }
        }
        VehicleLoadLog.Info(
            $"Spawned at Y={vehicle.Position.Y:F3} (groundY={groundY}), wheels={vehicle.GetWheels().Count}");
        // SDFGI has no dynamic occluders: a vehicle left on GI mode Static leaves a ghost silhouette in
        // the cascade SDF after it moves (dark patches around the bus). Mark the whole vehicle dynamic
        // now that body, lights, doors and wheels are all attached.
        DynamicGi.MarkDisabled(vehicle);
        VehicleLoadLog.Section("Done");
        return vehicle;
    }

    /// <summary>
    /// Resolves the electrified profile for a vehicle: explicit caller profile (dev scene /
    /// <c>BUSDRIVER_POWERTRAIN</c> override) wins, then the data-driven catalog binding from
    /// <see cref="PowertrainProfileCatalogLoader"/>. A null profile means "no binding": the vehicle
    /// keeps the original diesel chain. Returns false only for a configuration error that must abort
    /// the load (invalid/ambiguous bound profile), never as a silent diesel fallback.
    /// </summary>
    /// <param name="siiPath">Vehicle SII path (any spelling; normalised for matching).</param>
    /// <param name="unitName">SII unit name, e.g. <c>vehicle.bydbus1</c> (may be null).</param>
    /// <param name="explicitProfile">Caller-supplied profile override, or null.</param>
    /// <param name="profile">Resolved profile, or null for the legacy diesel chain.</param>
    /// <param name="displayName">Optional display name from the catalog binding.</param>
    /// <param name="source">Human-readable profile source for logs.</param>
    /// <param name="error">Configuration error text when this returns false.</param>
    public static bool TryResolveElectrifiedProfile(
        string? siiPath,
        string? unitName,
        ElectrifiedPowertrainPreset? explicitProfile,
        out ElectrifiedPowertrainPreset? profile,
        out string? displayName,
        out string source,
        out string error) {
        profile = null;
        displayName = null;
        source = "";
        error = "";

        if (explicitProfile != null) {
            profile = explicitProfile;
            source = "explicit (scene/env override)";
            return true;
        }

        bool resolved = PowertrainProfileCatalogLoader.TryCreateProfile(
            siiPath, unitName, out profile, out displayName, out source, out error);
        if (!resolved) {
            // Surface the catalog-level problem too: an unreadable/invalid catalog is logged there
            // and leaves the vehicle on diesel, which is why the caller still loads.
            string catalogError = PowertrainProfileCatalogLoader.LastError;
            if (error.Length == 0 && catalogError.Length > 0) {
                error = catalogError;
            }
            return false;
        }

        if (profile == null) {
            source = "none (legacy diesel)";
        }
        return true;
    }

    /// <summary>
    /// Validates and binds an electrified powertrain profile to a preset built from SII data. Invalid
    /// profiles are configuration errors (logged and thrown), never a silent diesel fallback. A
    /// battery-electric profile removes the diesel engine/transmission; a parallel-hybrid profile keeps
    /// the engine and the AMT. The profile masses are added to the chassis mass exactly once by
    /// <see cref="VehiclePresetBuilder.ApplyElectrifiedProfile"/>.
    /// </summary>
    public static void ApplyElectrifiedProfile(
        VehiclePreset preset,
        ElectrifiedPowertrainPreset profile,
        string? displayNameOverride = null,
        string source = "") {
        if (!profile.Validate(out string error)) {
            string message =
                $"Invalid electrified profile '{profile.ProfileId}' for '{preset.DisplayName}': {error}";
            GD.PushError($"VehicleLoader: {message}");
            throw new InvalidOperationException(message);
        }

        if (!string.IsNullOrWhiteSpace(source)) {
            VehicleLoadLog.Info($"powertrain profile source: {source}");
        }

        float massBefore = preset.Mass;
        VehiclePresetBuilder.ApplyElectrifiedProfile(preset, profile);

        if (profile.Kind == PowertrainKind.BatteryElectric) {
            if (!preset.DisplayName.Contains("[BEV]", StringComparison.Ordinal)) {
                preset.DisplayName = $"{preset.DisplayName} [BEV]";
            }
            VehicleLoadLog.Info(
                $"electrified profile '{profile.ProfileId}' ({profile.Kind}): " +
                $"battery={profile.UsableCapacityKwh:0} kWh motor={profile.PeakPowerKw:0} kW " +
                $"reduction={profile.ReductionRatio:0.###}");
            VehicleLoadLog.Info(
                $"diesel chain removed: engine={(preset.Engine == null ? "none" : "SET")}, " +
                $"transmission={(preset.Transmission == null ? "none" : "SET")}");
            if (preset.Engine != null || preset.Transmission != null) {
                string message = $"Battery-electric profile '{profile.ProfileId}' still has a diesel " +
                                 "engine/transmission after assembly.";
                GD.PushError($"VehicleLoader: {message}");
                throw new InvalidOperationException(message);
            }
        } else if (profile.Kind == PowertrainKind.ParallelHybrid) {
            if (!preset.DisplayName.Contains("[HYBRID]", StringComparison.Ordinal)) {
                preset.DisplayName = $"{preset.DisplayName} [HYBRID]";
            }
            if (profile is not HybridPowertrainPreset hybridProfile) {
                string message = $"Parallel-hybrid profile '{profile.ProfileId}' must be a " +
                                 "HybridPowertrainPreset.";
                GD.PushError($"VehicleLoader: {message}");
                throw new InvalidOperationException(message);
            }
            if (preset.Engine == null) {
                string message = $"Parallel-hybrid profile '{profile.ProfileId}' requires the diesel " +
                                 "engine kept by the SII/base preset.";
                GD.PushError($"VehicleLoader: {message}");
                throw new InvalidOperationException(message);
            }
            if (preset.Transmission == null) {
                string message = $"Parallel-hybrid profile '{profile.ProfileId}' requires an AMT " +
                                 "transmission preset.";
                GD.PushError($"VehicleLoader: {message}");
                throw new InvalidOperationException(message);
            }
            VehicleLoadLog.Info(
                $"hybrid profile '{hybridProfile.ProfileId}' ({hybridProfile.Kind}): " +
                $"battery={hybridProfile.UsableCapacityKwh:0} kWh " +
                $"motor={hybridProfile.PeakPowerKw:0} kW C0={hybridProfile.C0CapacityNm:0} Nm " +
                $"engine kept ({preset.Engine.MaxTorque:0} Nm), " +
                $"{preset.Transmission.ForwardGearCount}-speed AMT, " +
                $"soc start/stop {hybridProfile.SocStartEngineBelow:0.00}/{hybridProfile.SocStopEngineAbove:0.00}");
        } else {
            string message = $"Unsupported electrified profile kind {profile.Kind} " +
                             $"('{profile.ProfileId}').";
            GD.PushError($"VehicleLoader: {message}");
            throw new InvalidOperationException(message);
        }

        // A catalog display name wins over the generated "[BEV]"/"[HYBRID]" suffix so configs can
        // present e.g. "BYD Bus 1 (BEV)" / "BYD Bus 2 (Parallel Hybrid)" without renaming the SII.
        if (!string.IsNullOrWhiteSpace(displayNameOverride)) {
            preset.DisplayName = displayNameOverride.Trim();
        }

        VehicleLoadLog.Info(
            $"mass accounting: {massBefore:0} kg + battery {profile.BatteryMassKg:0} kg " +
            $"+ motor {profile.MotorMassKg:0} kg = {preset.Mass:0} kg (added once)");
    }

    public static DriveableVehicleData ParseDriveableVehicle(string siiPath) {
        var doc = new SiiNunit(siiPath, GameUnitFactory.Instance);
        foreach (Unit unit in doc.unitMap.Values) {
            if (unit is DriveableVehicleData dvd) {
                return dvd;
            }
        }
        return null;
    }

    static VehicleModelGeometry.LoadResult LoadBodyGeometry(DriveableVehicleData data) {
        if (string.IsNullOrWhiteSpace(data.model)) {
            VehicleLoadLog.Warn("SII has no model path; using preset geometry only.");
            return new VehicleModelGeometry.LoadResult();
        }

        try {
            return VehicleModelGeometry.LoadBody(data.model, data.animatedModel);
        } catch (Exception e) {
            VehicleLoadLog.Warn($"model PMG failed ({data.model}): {e.Message}");
            VehicleLoadLog.Warn(e.StackTrace);
            return new VehicleModelGeometry.LoadResult();
        }
    }

    public static void ApplyWheelRadii(VehiclePreset preset, DriveableVehicleData data) {
        const float fallback = 0.48f;
        float siiRadius = data.wheelRadius;
        float frontRadius = VehicleModelGeometry.ResolveWheelRadius(siiRadius, data.fwheelModel, fallback, "front");
        float rearRadius = VehicleModelGeometry.ResolveWheelRadius(siiRadius, data.rwheelModel, fallback, "rear");

        for (int i = 0; i < preset.Axles.Count; i++) {
            if (preset.Axles[i].Wheel == null) {
                continue;
            }
            preset.Axles[i].Wheel.Radius = i == 0 ? frontRadius : rearRadius;
        }
    }

    static void AttachBodyVisual(VehicleController vehicle, VehicleModelGeometry.LoadResult geometry) {
        VehicleLoadLog.Section("Attach VisualBody");
        if (geometry.BodyVisual == null) {
            VehicleLoadLog.Warn("BodyVisual is null — no body mesh will be shown.");
            if (geometry.ModelReport != null && !geometry.ModelReport.PmdFileExists) {
                VehicleLoadLog.Warn("Likely cause: PMD file missing under GamePaths.BasePath.");
            } else if (geometry.MeshInstanceCount == 0) {
                VehicleLoadLog.Warn(
                    "Likely cause: PMG parsed but zero visual MeshInstance3D " +
                    "(all groups collider-only, or mesh build errors — see group log above).");
            }
            return;
        }

        geometry.BodyVisual.Name = "VisualBody";
        vehicle.AttachVisualBody(geometry.BodyVisual);
        VehicleLoadLog.Info(
            $"VisualBody attached: MeshInstance3D={geometry.MeshInstanceCount}, " +
            $"children={geometry.BodyVisual.GetChildCount()}");
        VehicleLoadLog.NodeTree(geometry.BodyVisual, maxDepth: 3);
    }

    /// <summary>
    /// Binds the vehicle's declared <c>.pma</c> animations (<c>door_open</c> / <c>door_close</c> /
    /// <c>wipers</c>) to the <c>animated_model</c> parts. The animations are attached to the mesh
    /// builder's own bone rig, so the bound tracks move the visible door/window geometry.
    /// Never throws: a failure leaves the vehicle static.
    /// </summary>
    static void AttachAnimations(VehicleController vehicle, VehicleModelGeometry.LoadResult geometry, DriveableVehicleData data) {
        if (geometry.BodyVisual == null) {
            VehicleLoadLog.Section("PMA animations");
            VehicleLoadLog.Warn("No body visual — vehicle animations skipped (doors stay static).");
            return;
        }

        if (string.IsNullOrWhiteSpace(data.doorOpen)
            && string.IsNullOrWhiteSpace(data.doorClose)
            && string.IsNullOrWhiteSpace(data.wipers)) {
            VehicleLoadLog.Section("PMA animations");
            VehicleLoadLog.Info("SII declares no door_open/door_close/wipers animations.");
            return;
        }

        Node3D? animatedParts = geometry.BodyVisual.GetNodeOrNull<Node3D>("AnimatedParts");
        if (animatedParts == null) {
            VehicleLoadLog.Section("PMA animations");
            VehicleLoadLog.Warn(
                "No AnimatedParts node (animated_model missing or failed); animations are skipped.");
            return;
        }

        try {
            vehicle.Animations = VehicleAnimationSet.Bind(animatedParts, data, data.animatedModel);
            VehicleLoadLog.Info(
                $"Animations bound: {vehicle.Animations.BoundCount} " +
                $"({string.Join(", ", vehicle.Animations.BoundKeys)})");
        } catch (Exception e) {
            VehicleLoadLog.Warn($"Animation binding failed: {e.Message}");
        }
    }

    static void ApplyPmcCollider(VehicleController vehicle, string pmcPath) {
        VehicleLoadLog.Section("PMC collider");
        if (string.IsNullOrWhiteSpace(pmcPath)) {
            VehicleLoadLog.Warn("No collision path in SII; using preset box collider.");
            return;
        }
        VehicleLoadLog.Path("collision", pmcPath);
        try {
            var pmc = new PmcFile(pmcPath);
            VehicleLoadLog.Info($"PMC v{pmc.Version}: box locators={pmc.Collisions.Length}");
            if (pmc.Collisions.Length == 0) {
                VehicleLoadLog.Warn("PMC has no collision blocks; keeping preset collider.");
                return;
            }
            var boxes = new System.Collections.Generic.List<(BoxShape3D Shape, Vector3 Position, Vector3 RotationRadians)>(pmc.Collisions.Length);
            for (int i = 0; i < pmc.Collisions.Length; i++) {
                PmcFile.PmcBlock block = pmc.Collisions[i];
                VehicleCoordinateFix.MapBoxToVehicle(
                    block.Center, block.Size, block.Rotation,
                    out Vector3 center, out Vector3 size, out Vector3 rotationRadians);
                if (size.X <= 1e-3f || size.Y <= 1e-3f || size.Z <= 1e-3f) {
                    continue;
                }
                if (i == 0) {
                    VehicleLoadLog.Info(
                        $"PMC box[0]: model center=({block.Center.x:F2},{block.Center.y:F2},{block.Center.z:F2}) " +
                        $"scale=({block.Size.x:F2},{block.Size.y:F2},{block.Size.z:F2})");
                    VehicleLoadLog.Info(
                        $"PMC box[0]: vehicle center=({center.X:F2},{center.Y:F2},{center.Z:F2}) " +
                        $"size=({size.X:F2},{size.Y:F2},{size.Z:F2})");
                }
                boxes.Add((new BoxShape3D { Size = size }, center, rotationRadians));
            }
            if (boxes.Count == 0) {
                VehicleLoadLog.Warn("PMC collision boxes had zero volume; keeping preset collider.");
                return;
            }
            vehicle.ApplyBodyColliders(boxes);
            VehicleLoadLog.Info($"PMC collider applied ({boxes.Count} box(es)).");
        } catch (Exception e) {
            VehicleLoadLog.Warn($"PMC collider failed ({pmcPath}): {e.Message}");
            VehicleLoadLog.Warn("Using preset BodyColliderExtents instead.");
        }
    }

    static void AlignWheels(VehicleController vehicle, AxleGeometry[] axles) {
        VehicleLoadLog.Section("Align wheels");
        if (axles == null || axles.Length == 0) {
            VehicleLoadLog.Warn("No axle geometry from locators; using preset wheel positions.");
            return;
        }

        var wheels = vehicle.GetWheels();
        int expected = axles.Length * 2;
        if (wheels.Count != expected) {
            VehicleLoadLog.Warn(
                $"Wheel count mismatch: built {wheels.Count}, locators imply {expected}; keeping preset positions.");
            return;
        }

        for (int i = 0; i < axles.Length; i++) {
            wheels[i * 2].Position = axles[i].LeftPosition;
            wheels[i * 2 + 1].Position = axles[i].RightPosition;
            VehicleLoadLog.Info(
                $"  axle {axles[i].Name}: L=({axles[i].LeftPosition.X:F3},{axles[i].LeftPosition.Y:F3},{axles[i].LeftPosition.Z:F3}) " +
                $"R=({axles[i].RightPosition.X:F3},{axles[i].RightPosition.Y:F3},{axles[i].RightPosition.Z:F3})");
            VehicleLoadLog.Info(
                $"    WheelController {wheels[i * 2].Name}=({wheels[i * 2].Position.X:F3},{wheels[i * 2].Position.Y:F3},{wheels[i * 2].Position.Z:F3}) " +
                $"{wheels[i * 2 + 1].Name}=({wheels[i * 2 + 1].Position.X:F3},{wheels[i * 2 + 1].Position.Y:F3},{wheels[i * 2 + 1].Position.Z:F3})");
        }
    }

    static void RecalibrateSuspensionAfterLoad(VehicleController vehicle, VehiclePreset preset, float[] referenceAxleLoads) {
        if (vehicle == null || preset == null) {
            return;
        }
        var axles = vehicle.Axles;
        for (int i = 0; i < axles.Count && i < preset.Axles.Count; i++) {
            Vector3 leftPos = axles[i].Left.Position;
            Vector3 rightPos = axles[i].Right.Position;
            preset.Axles[i].PositionZ = 0.5f * (leftPos.Z + rightPos.Z);
            preset.Axles[i].MountHeight = 0.5f * (leftPos.Y + rightPos.Y);
            float track = Mathf.Abs(leftPos.X - rightPos.X);
            if (track > 0.2f) {
                preset.Axles[i].TrackWidth = track;
            }
        }
        VehiclePresetBuilder.ScaleSuspensionForMass(preset, referenceAxleLoads);
        foreach (WheelController wheel in vehicle.GetWheels()) {
            wheel.ApplyPreset();
        }
    }

    static void AttachWheelVisuals(
        VehicleController vehicle,
        string frontPmd,
        string rearPmd,
        AxleGeometry[] axles) {
        VehicleLoadLog.Section("Wheel visuals");
        var wheels = vehicle.GetWheels();
        VehicleLoadLog.Info($"Logical wheels: {wheels.Count}");
        if (wheels.Count == 0) {
            return;
        }

        Node3D visualBody = vehicle.GetNodeOrNull<Node3D>("VisualBody");

        for (int i = 0; i < wheels.Count; i += 2) {
            string pmd = i == 0 ? frontPmd : rearPmd;
            string label = i == 0 ? "front" : "rear";
            if (string.IsNullOrWhiteSpace(pmd)) {
                VehicleLoadLog.Warn($"Wheel visual ({label}): path empty, keeping default cylinder.");
                continue;
            }
            VehicleLoadLog.Path($"wheel {label}", pmd);

            int axleIndex = i / 2;
            string leftLocator = axleIndex < axles?.Length ? axles[axleIndex].LeftLocatorName : "";
            string rightLocator = axleIndex < axles?.Length ? axles[axleIndex].RightLocatorName : "";

            try {
                AttachWheelVisualAtLocator(visualBody, wheels[i], leftLocator, pmd, label, "L");
                if (i + 1 < wheels.Count) {
                    AttachWheelVisualAtLocator(visualBody, wheels[i + 1], rightLocator, pmd, label, "R");
                }
            } catch (Exception e) {
                VehicleLoadLog.Warn($"Wheel visual ({label}) failed ({pmd}): {e.Message}");
            }
        }
    }

    static void AttachWheelVisualAtLocator(
        Node3D visualBody,
        WheelController wheel,
        string locatorName,
        string pmd,
        string axleLabel,
        string sideLabel) {
        // Mirror follows SCS locator suffix (_0 raw, _1 Y π), same as VehicleLoader.gd.
        bool isLeftSide = !string.IsNullOrEmpty(locatorName)
            ? VehicleModelGeometry.IsScsLeftWheelLocator(locatorName)
            : wheel.Name.ToString().EndsWith("_L", StringComparison.Ordinal);
        Node3D visual = VehicleWheelVisualBuilder.BuildWheelVisual(pmd, isLeftSide, out PmgMeshBuilder.BuildReport report);

        Node3D locator = null;
        if (visualBody != null && !string.IsNullOrEmpty(locatorName)) {
            locator = VehicleModelGeometry.FindWheelLocator(visualBody, locatorName);
        }

        if (locator != null) {
            VehicleModelGeometry.LogWheelLocatorRotation($"locator '{locatorName}' (scene)", locator);
            string visualMode = isLeftSide ? "raw PMG (_0)" : "Y π (_1 mirror)";
            VehicleLoadLog.Info(
                $"  {axleLabel} {sideLabel} {wheel.Name} ← '{locatorName}': PMG meshes={report.VisualMeshInstances}, " +
                $"visual={visualMode} (locator rot is mount frame only, not applied)");
        } else {
            VehicleLoadLog.Warn(
                $"  {axleLabel} {sideLabel} {wheel.Name}: locator '{locatorName}' not found; " +
                $"{(isLeftSide ? "raw PMG" : "Y π")}");
            VehicleLoadLog.Info($"  {axleLabel} {sideLabel}: PMG meshes={report.VisualMeshInstances}");
        }

        wheel.ReplaceVisualMesh(visual);
    }
}
