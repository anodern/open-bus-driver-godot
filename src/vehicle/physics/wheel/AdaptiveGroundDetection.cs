using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Adaptive wheel-ground detection for large-volume tires.
///
/// Strategy (balances cost and quality, ported in spirit from NWH StandardGroundDetection):
///   1. Fast path: a single sphere sweep (radius == wheel radius). If the contact lands inside
///      the cylindrical tire envelope it is accepted (one query in the common flat-ground case).
///   2. Fallback: a multi-sample fan around the wheel circumference (and across the width for
///      wide tires). Each sample uses a small sphere sweep (wide tires) or a ray (narrow tires).
///      The deepest-compression sample wins. This covers edges, steps and kerbs where a single
///      sphere would miss or report a misleading point.
///
/// Contact depth is projected onto the tire circle via asin(z/r) so the suspension sees a true
/// cylindrical contact rather than a point contact.
/// </summary>
public sealed class AdaptiveGroundDetection : IGroundDetection {
    /// <summary>When true the multi-sample fan is always used (debug / rough terrain).</summary>
    public bool ForceMultisample;

    /// <summary>Number of circumferential samples in the fallback fan (odd keeps a centre sample).</summary>
    public int CircumferenceSamples = 11;

    private readonly SphereShape3D _sphere = new();
    private readonly PhysicsShapeQueryParameters3D _shapeParams = new();
    private readonly PhysicsRayQueryParameters3D _rayParams = new();

    public bool WheelCast(
        PhysicsDirectSpaceState3D space,
        Transform3D wheelTransform,
        Vector3 origin,
        Vector3 direction,
        float distance,
        float radius,
        float width,
        float steerAngleDeg,
        uint collisionMask,
        Godot.Collections.Array<Rid> exclude,
        ref WheelHit hit) {
        hit.Valid = false;

        bool found = false;

        if (!ForceMultisample) {
            if (WheelCastSingleSphere(space, origin, direction, distance, radius, collisionMask, exclude, ref hit)
                && IsInsideWheel(hit.Point, origin, wheelTransform, radius, width)) {
                found = true;
            }
        }

        if (!found) {
            found = WheelCastMultiSample(space, wheelTransform, origin, direction, distance, radius, width,
                steerAngleDeg, collisionMask, exclude, ref hit);
        }

        hit.Valid = found;
        return found;
    }

    private bool WheelCastSingleSphere(
        PhysicsDirectSpaceState3D space,
        Vector3 origin,
        Vector3 direction,
        float distance,
        float radius,
        uint collisionMask,
        Godot.Collections.Array<Rid> exclude,
        ref WheelHit hit) {
        _sphere.Radius = radius;
        return SphereSweep(space, _sphere, origin, direction, distance, collisionMask, exclude, ref hit);
    }

    private bool WheelCastMultiSample(
        PhysicsDirectSpaceState3D space,
        Transform3D wheelTransform,
        Vector3 origin,
        Vector3 direction,
        float distance,
        float radius,
        float width,
        float steerAngleDeg,
        uint collisionMask,
        Godot.Collections.Array<Rid> exclude,
        ref WheelHit hit) {
        Vector3 up = wheelTransform.Basis.Y.Normalized();
        Vector3 right = wheelTransform.Basis.X.Normalized();
        Vector3 forward = wheelTransform.Basis.Z.Normalized();

        // Wide tires use a small sphere swept across the contact patch; narrow tires use rays.
        float castRadius = width * 0.5f;
        bool useRay = width <= 1e-4f || width * 5f < radius;

        int zSteps = CircumferenceSamples;
        if (!useRay) {
            zSteps = Mathf.RoundToInt(radius / Mathf.Max(castRadius, 1e-3f) * 2f);
            zSteps = zSteps < 5 ? 5 : zSteps;
            if (zSteps % 2 == 0) {
                zSteps += 1;
            }
        }
        float stepAngle = 180f / (zSteps - 1);

        // Negate steer angle to match WheelController.GetSteeredBasis (+Z forward, -X right).
        Basis steerBasis = new(up, -Mathf.DegToRad(steerAngleDeg));
        // Keep swept spheres inside the tire's cylindrical envelope so wide dual tires do not
        // protrude past ±radius fore/aft and report prematurely raised contacts.
        float sampleRadius = useRay ? radius : Mathf.Max(radius - castRadius, 0f);
        Vector3 bottomOffsetBase = -up * sampleRadius;

        float nearestPotential = float.PositiveInfinity;
        bool any = false;
        WheelHit best = default;

        if (!useRay) {
            _sphere.Radius = castRadius;
        }

        for (int z = 0; z < zSteps; z++) {
            float angle = -90f + stepAngle * z;
            // Rotate bottom vector (-up) around local +X across [-90°, +90°]:
            // covers the entire lower semicircle from front (+Z) through bottom (-Y) to rear (-Z).
            Basis xRot = new(right, Mathf.DegToRad(angle));
            Vector3 rotated = xRot * bottomOffsetBase;
            // Shift only along the tire's fore-aft axis so every cast starts safely at `origin`.
            float foreAft = rotated.Dot(forward);
            Vector3 offset = steerBasis * (forward * foreAft);
            Vector3 castOrigin = origin + offset;

            WheelHit sample = default;
            bool hasHit = useRay
                ? RaySweep(space, castOrigin, direction, distance, collisionMask, exclude, ref sample)
                : SphereSweep(space, _sphere, castOrigin, direction, distance, collisionMask, exclude, ref sample);

            if (!hasHit) {
                continue;
            }

            // Project the hit onto the tire circle to obtain the would-be wheel centre height.
            Vector3 local = wheelTransform.AffineInverse() * sample.Point;
            float sine = Mathf.Clamp(local.Z / radius, -1f, 1f);
            float hitAngle = Mathf.Asin(sine);
            float potentialWheelPosition = local.Y + radius * Mathf.Cos(hitAngle);
            float potential = -potentialWheelPosition;

            if (potential < nearestPotential) {
                nearestPotential = potential;
                best = sample;
                any = true;
            }
        }

        if (any) {
            hit = best;
        }
        return any;
    }

    /// <summary>Sweeps a sphere and resolves the contact point + normal via rest info.</summary>
    private bool SphereSweep(
        PhysicsDirectSpaceState3D space,
        SphereShape3D shape,
        Vector3 origin,
        Vector3 direction,
        float distance,
        uint collisionMask,
        Godot.Collections.Array<Rid> exclude,
        ref WheelHit hit) {
        _shapeParams.Shape = shape;
        _shapeParams.Transform = new Transform3D(Basis.Identity, origin);
        _shapeParams.Motion = direction * distance;
        _shapeParams.CollisionMask = collisionMask;
        _shapeParams.CollideWithBodies = true;
        _shapeParams.CollideWithAreas = false;
        _shapeParams.Exclude = exclude;

        float[] motion = space.CastMotion(_shapeParams);
        if (motion == null || motion.Length < 2) {
            return false;
        }
        float safe = motion[0];
        if (safe >= 1f) {
            return false; // No collision along the sweep.
        }

        // Advance the shape to (just past) the contact and read rest info for point + normal.
        float advance = motion[1];
        _shapeParams.Transform = new Transform3D(Basis.Identity, origin + direction * distance * advance);
        _shapeParams.Motion = Vector3.Zero;

        Godot.Collections.Dictionary rest = space.GetRestInfo(_shapeParams);
        if (rest == null || rest.Count == 0) {
            return false;
        }

        hit.Point = rest["point"].AsVector3();
        hit.Normal = rest["normal"].AsVector3();
        hit.Collider = rest.ContainsKey("rid") ? rest["rid"].AsRid() : default;
        hit.ColliderId = rest.ContainsKey("collider_id") ? (ulong)rest["collider_id"].AsInt64() : 0UL;
        hit.Valid = true;
        return true;
    }

    private bool RaySweep(
        PhysicsDirectSpaceState3D space,
        Vector3 origin,
        Vector3 direction,
        float distance,
        uint collisionMask,
        Godot.Collections.Array<Rid> exclude,
        ref WheelHit hit) {
        _rayParams.From = origin;
        _rayParams.To = origin + direction * distance;
        _rayParams.CollisionMask = collisionMask;
        _rayParams.Exclude = exclude;
        _rayParams.CollideWithBodies = true;
        _rayParams.CollideWithAreas = false;

        Godot.Collections.Dictionary result = space.IntersectRay(_rayParams);
        if (result == null || result.Count == 0) {
            return false;
        }

        hit.Point = result["position"].AsVector3();
        hit.Normal = result["normal"].AsVector3();
        hit.Collider = result.ContainsKey("rid") ? result["rid"].AsRid() : default;
        hit.ColliderId = result.ContainsKey("collider_id") ? (ulong)result["collider_id"].AsInt64() : 0UL;
        hit.Valid = true;
        return true;
    }

    /// <summary>
    /// True when the contact point falls within the cylindrical tire envelope. Only the lateral
    /// (X, across the tread) and longitudinal (Z, fore/aft of the axle) extents are validated; the
    /// vertical offset (Y) is the suspension extension and is not a validity criterion.
    /// </summary>
    private static bool IsInsideWheel(Vector3 point, Vector3 origin, Transform3D wheelTransform, float radius, float width) {
        Vector3 local = wheelTransform.AffineInverse() * point;
        float halfWidth = width * 0.5f + 0.05f;
        if (local.X < -halfWidth || local.X > halfWidth) {
            return false;
        }
        // Contact must sit under the wheel disc (within the radius fore/aft of the axle line).
        return Mathf.Abs(local.Z) <= radius * 1.15f;
    }
}
