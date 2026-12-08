using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Runtime pairing of an <see cref="AxlePreset"/> with its two instantiated wheel controllers.
/// Acts as the NWH "WheelGroup": the unit of steering, braking and differential distribution.
/// </summary>
public sealed class VehicleAxle {
    public AxlePreset Preset;
    public WheelController Left;
    public WheelController Right;

    public VehicleAxle(AxlePreset preset, WheelController left, WheelController right) {
        Preset = preset;
        Left = left;
        Right = right;
    }

    /// <summary>Combined suspension load of both wheels, Newtons.</summary>
    public float Load => Left.Load + Right.Load;

    /// <summary>Average driven angular velocity of the axle, rad/s.</summary>
    public float AverageAngularVelocity => 0.5f * (Left.AngularVelocity + Right.AngularVelocity);

    /// <summary>
    /// Applies an anti-roll bar force: transfers vertical load between left and right wheels based
    /// on the spring compression difference (in metres) to resist body roll, and updates each
    /// grounded wheel's <see cref="WheelController.Load"/> so tyre load sensitivity reflects the
    /// roll-stiffness balance in the same step.
    ///
    /// <para>In a right turn the body rolls to the outside (left), so the left spring compresses
    /// (shorter length) and the bar pushes the compressed side UP (+load on its tyre) and the
    /// extended side DOWN (-load on its tyre).</para>
    /// </summary>
    public void ApplyAntiRollBar(RigidBody3D body) {
        if (Preset.AntiRollBarForce <= 0f || (!Left.IsGrounded && !Right.IsGrounded)) {
            return;
        }
        // True spring length difference in metres (matches AxlePreset.AntiRollBarForce in N/m).
        float maxTravel = Mathf.Max(
            Mathf.Max(Left.Preset?.SuspensionTravel ?? 0.3f, Right.Preset?.SuspensionTravel ?? 0.3f),
            0.05f);
        // diff > 0 means the right spring is longer (right extended, left compressed).
        float diff = Mathf.Clamp(Right.SpringLength - Left.SpringLength, -maxTravel, maxTravel);
        float force = diff * Preset.AntiRollBarForce;

        WheelController compressed = force >= 0f ? Left : Right;
        WheelController extended = force >= 0f ? Right : Left;
        (float push, float unload) = ResolveBarLoads(Mathf.Abs(force), compressed.Load, extended.Load);
        Vector3 up = Left.GlobalTransform.Basis.Y.Normalized();
        if (push > 0f) {
            body.ApplyForce(up * push, compressed.GlobalPosition - body.GlobalPosition);
            compressed.ApplyAntiRollBarLoadDelta(push);
        }
        if (unload > 0f) {
            body.ApplyForce(-up * unload, extended.GlobalPosition - body.GlobalPosition);
            extended.ApplyAntiRollBarLoadDelta(-unload);
        }
    }

    internal static (float Push, float Unload) ResolveBarLoads(float requested, float compressedLoad, float extendedLoad) {
        // Transfer the supported part as a force pair. As the extended side unloads, the unsupported
        // portion contributes half force through the compressed side, all the way down to zero load.
        float transfer = Mathf.Min(requested, Mathf.Min(compressedLoad, extendedLoad));
        float droop = Mathf.Min(requested - transfer, compressedLoad - transfer) * 0.5f;
        return (transfer + droop, transfer);
    }
}
