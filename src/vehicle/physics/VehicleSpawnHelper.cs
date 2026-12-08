using Godot;
using BusDriver.World;

namespace BusDriver.Vehicle;

/// <summary>
/// Computes a body origin height so all wheels sit on the ground at a nominal compression,
/// avoiding a free-fall landing that excites the suspension and chassis collider.
/// </summary>
public static class VehicleSpawnHelper {
    /// <summary>Target suspension compression at rest [0..1].</summary>
    public const float RestCompression = 0.35f;

    /// <summary>
    /// Body origin Y so the lowest wheel contact sits on <paramref name="groundY"/>
    /// with every axle at <see cref="RestCompression"/> compression.
    /// </summary>
    public static float ComputeRestBodyY(VehiclePreset preset, float groundY = 0f) {
        if (preset?.Axles == null || preset.Axles.Count == 0) {
            return groundY + 0.45f;
        }

        float bodyY = groundY;
        foreach (AxlePreset axle in preset.Axles) {
            WheelPreset wheel = axle.Wheel ?? new WheelPreset();
            float travel = Mathf.Max(wheel.SuspensionTravel, 1e-3f);
            float springLength = travel * (1f - RestCompression);
            float axleBodyY = groundY + wheel.Radius + springLength - axle.MountHeight;
            if (axleBodyY > bodyY) {
                bodyY = axleBodyY;
            }
        }
        return bodyY;
    }

    /// <summary>
    /// Body origin Y from actual <see cref="WheelController"/> mount positions (after PMG align).
    /// Use this when front/rear axle mount heights differ — preset-only math can bury one axle.
    /// </summary>
    public static float ComputeRestBodyY(VehicleController vehicle, float groundY = 0f) {
        if (vehicle == null) {
            return groundY;
        }

        IReadOnlyList<WheelController> wheels = vehicle.GetWheels();
        if (wheels.Count > 0) {
            float bodyY = groundY;
            foreach (WheelController wheel in wheels) {
                WheelPreset preset = wheel.Preset ?? new WheelPreset();
                float travel = Mathf.Max(preset.SuspensionTravel, 1e-3f);
                float springLength = travel * (1f - RestCompression);
                float mountY = wheel.Position.Y;
                float needY = groundY + wheel.Radius + springLength - mountY;
                if (needY > bodyY) {
                    bodyY = needY;
                }
            }
            return bodyY;
        }

        return ComputeRestBodyY(vehicle.Preset, groundY);
    }

    /// <summary>Places the vehicle at rest on the ground and clears velocities.</summary>
    public static void PlaceAtRest(VehicleController vehicle, float groundY = 0f) {
        if (vehicle?.Preset == null) {
            return;
        }
        Vector3 pos = vehicle.Position;
        pos.Y = ComputeRestBodyY(vehicle, groundY);
        vehicle.Position = pos;
        vehicle.LinearVelocity = Vector3.Zero;
        vehicle.AngularVelocity = Vector3.Zero;
        foreach (WheelController wheel in vehicle.GetWheels()) {
            wheel.ResetRuntimeState(RestCompression);
        }
    }

    /// <summary>
    /// Places a replacement vehicle where the replaced one stands, but at the <b>replacement's own</b> rest
    /// height above the ground, with its yaw preserved and the body levelled.
    /// <para>
    /// Copying the old body-origin height is wrong whenever the two bodies use different origin heights:
    /// the XMQ6127 origin sits 0.245 m above the road while the ETS2 coach rig places its origin at 1.0 m.
    /// The old console switch assigned the coach's origin the XMQ's Y, burying its tyres ~0.75 m underground;
    /// the bottomed-out springs then launched the whole body several metres and the coach landed again.
    /// </para>
    /// <para>
    /// Ground height comes from a raycast under <paramref name="oldPosition"/> (road|terrain). When the ray
    /// misses, the vertical offset between the two rest heights is applied instead, which keeps the old
    /// clearance without needing world geometry.
    /// </para>
    /// </summary>
    public static void PlaceReplacementAt(VehicleController replaced, VehicleController replacement,
        Vector3 oldPosition) {
        if (replacement == null) {
            return;
        }

        float? ground = ResolveGroundY(replacement, oldPosition);
        float y;
        if (ground.HasValue) {
            y = ComputeRestBodyY(replacement, ground.Value);
        } else {
            float oldRest = replaced != null ? ComputeRestBodyY(replaced, 0f) : 0f;
            float newRest = ComputeRestBodyY(replacement, 0f);
            y = oldPosition.Y - oldRest + newRest;
        }

        // Level the body (keep yaw only): the old body may have braking pitch/roll, and its full rotation is
        // not meaningful for a different wheelbase/axle layout.
        Vector3 rotation = Vector3.Zero;
        if (replaced != null) {
            rotation.Y = replaced.Rotation.Y;
        }
        replacement.GlobalPosition = new Vector3(oldPosition.X, y, oldPosition.Z);
        replacement.Rotation = rotation;
        replacement.LinearVelocity = Vector3.Zero;
        replacement.AngularVelocity = Vector3.Zero;
        foreach (WheelController wheel in replacement.GetWheels()) {
            wheel.ResetRuntimeState(RestCompression);
        }
    }

    /// <summary>
    /// Ground height (road|terrain) under a world position, or null when the downward ray misses. Used by
    /// vehicle (re)placement so a body is put down at its own rest height instead of another body's origin.
    /// </summary>
    public static float? ResolveGroundY(Node3D context, Vector3 position, float probeHeight = 500f) {
        if (context == null || !context.IsInsideTree()) {
            return null;
        }
        PhysicsDirectSpaceState3D space = context.GetWorld3D()?.DirectSpaceState;
        if (space == null) {
            return null;
        }
        var query = PhysicsRayQueryParameters3D.Create(
            position + new Vector3(0f, probeHeight, 0f),
            position - new Vector3(0f, probeHeight, 0f),
            WorldPhysicsLayers.VehicleGroundMask);
        query.CollideWithAreas = false;
        Godot.Collections.Dictionary hit = space.IntersectRay(query);
        if (hit.Count == 0 || !hit.TryGetValue("position", out Variant hitPosition)) {
            return null;
        }
        return hitPosition.AsVector3().Y;
    }
}
