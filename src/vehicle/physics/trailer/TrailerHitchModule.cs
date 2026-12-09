using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Fifth-wheel hitch for a towing vehicle. Attach as a child of the tractor's
/// <see cref="VehicleController"/>. Creates a 6DOF joint with fixed anchors in both body frames,
/// limits relative rotation and slaves the trailer's brake input to the tractor.
///
/// Ported in spirit from NWH TrailerHitchModule.
/// </summary>
[GlobalClass]
public partial class TrailerHitchModule : Node {
    /// <summary>Fifth-wheel position in the tractor's local frame (+Z forward, +Y up).</summary>
    [Export] public Vector3 AttachmentOffset = new(0f, 1.05f, -2.5f);

    /// <summary>Optional pre-assigned trailer to couple with.</summary>
    [Export] public NodePath TrailerModulePath = new();

    /// <summary>Distance within which a trailer kingpin can be coupled, metres.</summary>
    [Export] public float AttachRange = 0.7f;

    /// <summary>Couple the assigned trailer automatically when the scene starts.</summary>
    [Export] public bool AttachOnReady = true;

    /// <summary>Articulated-bus yaw hinge mode (uses tighter <see cref="ArticulatedYawLimit"/> instead of semi-trailer yaw).</summary>
    [Export] public bool UseHingeJoint;

    /// <summary>Maximum trailer pitch relative to the tractor, radians.</summary>
    [Export] public float PitchLimit = 0.18f;

    /// <summary>Maximum semi-trailer yaw angle before mechanical stop (prevents 180° jackknife clipping), radians (~83°).</summary>
    [Export] public float YawLimit = 1.45f;

    /// <summary>Maximum articulated-bus yaw angle when <see cref="UseHingeJoint"/> is true, radians (~50°).</summary>
    [Export] public float ArticulatedYawLimit = 0.87f;

    /// <summary>Small roll compliance so tractor/trailer suspensions do not fight an over-constrained rigid roll lock, radians (~4.6°).</summary>
    [Export] public float RollLimit = 0.08f;

    private VehicleController? _tractor;
    private TrailerModule? _trailer;
    private Rid _joint;
    private Rid _coupledBody;

    public bool Attached => _joint.IsValid;

    /// <summary>
    /// Currently coupled trailer body, or <c>null</c> when nothing is hitched. Used by systems that must
    /// treat the articulated unit as a second body (e.g. the traffic obstacle projection).
    /// </summary>
    public VehicleController? CoupledTrailer =>
        Attached && _trailer is { Attached: true, Trailer: { } trailer } && IsInstanceValid(trailer)
            ? trailer
            : null;

    public Vector3 AttachmentGlobal => _tractor != null ? _tractor.GlobalTransform * AttachmentOffset : Vector3.Zero;

    public override void _Ready() {
        _tractor = GetParent() as VehicleController;
        if (_tractor == null) {
            GD.PushError($"{Name}: TrailerHitchModule must be a child of a VehicleController.");
            return;
        }
        bool explicitlyAssigned = _trailer != null;
        if (!explicitlyAssigned && !TrailerModulePath.IsEmpty) {
            _trailer = GetNodeOrNull<TrailerModule>(TrailerModulePath);
        }
        if (_trailer != null && (AttachOnReady || explicitlyAssigned)) {
            CallDeferred(nameof(TryAssignedAttach));
        }
    }

    public override void _ExitTree() {
        Detach();
    }

    public override void _PhysicsProcess(double delta) {
        if (_tractor == null) {
            return;
        }

        // Toggle on driver request.
        if (_tractor.Input.TrailerAttachDetach) {
            _tractor.Input.TrailerAttachDetach = false;
            if (Attached) {
                Detach();
            } else {
                TryAttach();
            }
        }

        if (Attached) {
            if (_trailer is { } module && IsInstanceValid(module)
                && IsInstanceValid(module.Trailer) && module.Trailer.IsInsideTree()) {
                SlaveTrailerInput(_tractor, module.Trailer);
            } else {
                Detach();
            }
        }
    }

    private static void SlaveTrailerInput(VehicleController tractor, VehicleController trailer) {
        VehicleInputState trailerInput = trailer.Input;
        trailerInput.Throttle = 0f;
        trailerInput.Brake = tractor.Input.Brake;
        trailerInput.Handbrake = tractor.Input.Handbrake;
        // Mirror the tractor's pneumatic spring parking-brake request so M-key parking locks the trailer too.
        trailer.SetParkingBrakeRequested(tractor.DrivingSystems?.ParkingBrakeRequested ?? false);
    }

    /// <summary>Assigns a specific trailer and tries to couple after both bodies are ready.</summary>
    public void CoupleTo(TrailerModule module) {
        if (Attached) {
            return;
        }
        _trailer = module;
        if (IsNodeReady()) {
            CallDeferred(nameof(TryAssignedAttach));
        }
    }

    private void TryAssignedAttach() => TryAttach(AttachOnReady);

    /// <summary>Attempts to couple with the assigned (or nearest in-range) trailer.</summary>
    public void TryAttach() => TryAttach(false);

    private void TryAttach(bool snapAssignedTrailer) {
        if (Attached || _tractor == null || !IsInsideTree()) {
            return;
        }
        if (_trailer == null || !IsInstanceValid(_trailer)
            || (!snapAssignedTrailer && (_trailer.Attached || _trailer.KingpinGlobal.DistanceTo(AttachmentGlobal) > AttachRange))) {
            TrailerModule? nearby = FindTrailerInRange();
            if (nearby != null) {
                _trailer = nearby;
            }
        }
        if (_trailer is not { Attached: false, Trailer: { } trailer }
            || !IsInstanceValid(trailer) || !trailer.IsInsideTree() || trailer == _tractor) {
            return;
        }

        float distance = _trailer.KingpinGlobal.DistanceTo(AttachmentGlobal);
        float yawLimit = Mathf.Clamp(UseHingeJoint ? ArticulatedYawLimit : YawLimit, 0.1f, Mathf.Pi);
        Vector3 trailerForward = _tractor.GlobalBasis.Orthonormalized().Inverse() * trailer.GlobalBasis.Z;
        float yaw = Mathf.Atan2(trailerForward.X, trailerForward.Z);
        if ((!snapAssignedTrailer && distance > AttachRange) || Mathf.Abs(yaw) > yawLimit) {
            return;
        }

        Attach(_tractor, _trailer, trailer, yawLimit);
    }

    private TrailerModule? FindTrailerInRange() {
        Node? scene = GetTree().CurrentScene ?? _tractor?.GetParent();
        if (scene == null) {
            return null;
        }
        TrailerModule? best = null;
        float bestDist = AttachRange;
        FindTrailerRecursive(scene, ref best, ref bestDist);
        return best;
    }

    private void FindTrailerRecursive(Node node, ref TrailerModule? best, ref float bestDist) {
        if (node is TrailerModule tm && tm.Trailer != null && !tm.Attached) {
            float d = tm.KingpinGlobal.DistanceTo(AttachmentGlobal);
            if (d < bestDist) {
                bestDist = d;
                best = tm;
            }
        }
        foreach (Node child in node.GetChildren()) {
            FindTrailerRecursive(child, ref best, ref bestDist);
        }
    }

    private void Attach(VehicleController tractor, TrailerModule module, VehicleController trailer, float yawLimit) {
        // Snap the trailer so its kingpin meets the fifth wheel, preserving orientation.
        trailer.GlobalPosition += AttachmentGlobal - module.KingpinGlobal;

        // Match the velocities of the two anchors to avoid an impulse when coupling while moving.
        Vector3 tractorCom = tractor.GlobalTransform * tractor.CenterOfMass;
        Vector3 trailerCom = trailer.GlobalTransform * trailer.CenterOfMass;
        trailer.AngularVelocity = tractor.AngularVelocity;
        trailer.LinearVelocity = tractor.LinearVelocity + tractor.AngularVelocity.Cross(trailerCom - tractorCom);

        Rid tractorBody = tractor.GetRid();
        Rid trailerBody = trailer.GetRid();
        _coupledBody = trailerBody;
        _joint = PhysicsServer3D.JointCreate();
        // Both frames use their own chassis axes. Zero joint yaw always means straight, even when
        // the kingpin is coupled while the trailer is already turning.
        PhysicsServer3D.JointMakeGeneric6Dof(_joint,
            tractorBody, new Transform3D(Basis.Identity, AttachmentOffset),
            trailerBody, new Transform3D(Basis.Identity, module.KingpinOffset));
        ConfigureJointAxis(Vector3.Axis.X, Mathf.Max(PitchLimit, 0f));
        ConfigureJointAxis(Vector3.Axis.Y, yawLimit);
        ConfigureJointAxis(Vector3.Axis.Z, Mathf.Max(RollLimit, 0f));
        PhysicsServer3D.JointDisableCollisionsBetweenBodies(_joint, true);

        tractor.AddExclusion(trailerBody);
        trailer.AddExclusion(tractorBody);
        module.OnAttach();
        SlaveTrailerInput(tractor, trailer);
    }

    private void ConfigureJointAxis(Vector3.Axis axis, float angularLimit) {
        PhysicsServer3D.Generic6DofJointSetFlag(_joint, axis, PhysicsServer3D.G6DofJointAxisFlag.EnableLinearLimit, true);
        PhysicsServer3D.Generic6DofJointSetParam(_joint, axis, PhysicsServer3D.G6DofJointAxisParam.LinearLowerLimit, 0f);
        PhysicsServer3D.Generic6DofJointSetParam(_joint, axis, PhysicsServer3D.G6DofJointAxisParam.LinearUpperLimit, 0f);
        PhysicsServer3D.Generic6DofJointSetFlag(_joint, axis, PhysicsServer3D.G6DofJointAxisFlag.EnableAngularLimit, true);
        PhysicsServer3D.Generic6DofJointSetParam(_joint, axis, PhysicsServer3D.G6DofJointAxisParam.AngularLowerLimit, -angularLimit);
        PhysicsServer3D.Generic6DofJointSetParam(_joint, axis, PhysicsServer3D.G6DofJointAxisParam.AngularUpperLimit, angularLimit);
    }

    public void Detach() {
        if (!Attached) {
            return;
        }
        PhysicsServer3D.FreeRid(_joint);
        _joint = default;
        if (_tractor is { } tractor && IsInstanceValid(tractor)) {
            tractor.RemoveExclusion(_coupledBody);
        }
        _coupledBody = default;
        if (_trailer is { } module && IsInstanceValid(module) && IsInstanceValid(module.Trailer)) {
            VehicleController trailer = module.Trailer;
            if (_tractor is { } towingVehicle && IsInstanceValid(towingVehicle)) {
                trailer.RemoveExclusion(towingVehicle.GetRid());
            }
            trailer.Input.Brake = 0f;
            trailer.Input.Handbrake = 0f;
            // Losing the supply line requests the trailer's fail-safe spring brakes.
            trailer.SetParkingBrakeRequested(true);
            module.OnDetach();
        }
    }
}
