namespace BusDriver.Vehicle;

/// <summary>
/// Powertrain leaf that links to a physical <see cref="WheelController"/>. The differential writes
/// motor torque here and reads back the wheel's angular velocity to derive engine RPM.
/// </summary>
public sealed class WheelComponent : PowertrainComponent {
    public readonly WheelController Wheel;

    public WheelComponent(WheelController wheel) {
        Wheel = wheel;
        Name = wheel.Name;
    }

    public override float Inertia => Wheel.Inertia;

    /// <summary>Live angular velocity of the linked wheel, rad/s.</summary>
    public float WheelAngularVelocity => Wheel.AngularVelocity;

    /// <summary>Routes source and internal coupling torques independently for this step.</summary>
    public void ApplyMotorTorque(float torque, float couplingTorque = 0f) {
        Wheel.MotorTorque = torque;
        Wheel.DifferentialTorque = couplingTorque;
    }
}
