using System.Collections.Generic;
using BusDriver;
using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Estimates <see cref="VehiclePreset.CenterOfMass"/> from the visual body and wheel layout.
/// </summary>
public static class VehicleCenterOfMassEstimator {
    /// <summary>
    /// Sets preset + rigid-body CoM from <see cref="VisualBody"/> mesh bounds when available,
    /// otherwise from wheel mount positions (NWH-style average).
    /// </summary>
    public static bool TryApply(VehicleController vehicle, Aabb? visualBounds, VehiclePreset preset) {
        if (vehicle == null || preset == null) {
            return false;
        }

        if (visualBounds is Aabb aabb) {
            Vector3 com = FromVisualAabb(aabb, vehicle.GetWheels(), preset);
            Apply(vehicle, preset, com, "visual AABB", aabb.Size);
            return true;
        }

        if (TryFromWheels(vehicle.GetWheels(), preset, out Vector3 wheelCom)) {
            Apply(vehicle, preset, wheelCom, "wheel mounts");
            return true;
        }

        return false;
    }

    static Vector3 FromVisualAabb(Aabb aabb, IReadOnlyList<WheelController> wheels, VehiclePreset preset) {
        float heightRatio = Mathf.Clamp(preset.CenterOfMassHeightRatio, 0.15f, 0.85f);
        float z = EstimateLongitudinalPosition(aabb, wheels, preset.CenterOfMassLongitudinalRatio);

        return new Vector3(
            aabb.Position.X + aabb.Size.X * 0.5f,
            aabb.Position.Y + aabb.Size.Y * heightRatio,
            z);
    }

    static bool TryFromWheels(IReadOnlyList<WheelController> wheels, VehiclePreset preset, out Vector3 com) {
        com = default;
        if (wheels == null || wheels.Count == 0) {
            return false;
        }

        Vector3 sum = Vector3.Zero;
        foreach (WheelController wheel in wheels) {
            sum += wheel.Position;
        }
        com = sum / wheels.Count;

        // NWH setup wizard: slightly below the wheel plane.
        float avgTravel = AverageSuspensionTravel(wheels);
        com.Y -= avgTravel * 0.15f;

        if (TryGetAxleSpan(wheels, out float zFront, out float zRear)) {
            com.Z = Mathf.Lerp(zRear, zFront, Mathf.Clamp(preset.CenterOfMassLongitudinalRatio, 0f, 1f));
        }

        return true;
    }

    static float EstimateLongitudinalPosition(Aabb aabb, IReadOnlyList<WheelController> wheels, float lerpFromRear) {
        float t = Mathf.Clamp(lerpFromRear, 0f, 1f);
        if (TryGetAxleSpan(wheels, out float zFront, out float zRear)) {
            return Mathf.Lerp(zRear, zFront, t);
        }
        return aabb.Position.Z + aabb.Size.Z * t;
    }

    static bool TryGetAxleSpan(IReadOnlyList<WheelController> wheels, out float zFront, out float zRear) {
        zFront = float.NegativeInfinity;
        zRear = float.PositiveInfinity;
        foreach (WheelController wheel in wheels) {
            zFront = Mathf.Max(zFront, wheel.Position.Z);
            zRear = Mathf.Min(zRear, wheel.Position.Z);
        }
        if (zFront <= zRear || float.IsNegativeInfinity(zFront)) {
            return false;
        }
        return true;
    }

    static float AverageSuspensionTravel(IReadOnlyList<WheelController> wheels) {
        float sum = 0f;
        foreach (WheelController wheel in wheels) {
            sum += wheel.Preset?.SuspensionTravel ?? 0.32f;
        }
        return sum / wheels.Count;
    }

    static void Apply(VehicleController vehicle, VehiclePreset preset, Vector3 com, string source, Vector3? boundsSize = null) {
        preset.CenterOfMass = com;
        vehicle.ApplyCenterOfMass(com);
        if (boundsSize.HasValue) {
            Vector3 s = boundsSize.Value;
            VehicleLoadLog.Info(
                $"Center of mass from {source}: ({com.X:F3}, {com.Y:F3}, {com.Z:F3}), " +
                $"visual bounds {s.X:F3}×{s.Y:F3}×{s.Z:F3}");
        } else {
            VehicleLoadLog.Info($"Center of mass from {source}: ({com.X:F3}, {com.Y:F3}, {com.Z:F3})");
        }
    }
}
