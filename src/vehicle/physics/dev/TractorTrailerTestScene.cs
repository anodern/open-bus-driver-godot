using System;
using System.Threading.Tasks;
using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Phase 3 dev harness: a 6x4 tractor coupled to a tri-axle semi-trailer via a fifth-wheel hitch.
/// The trailer is positioned so its kingpin aligns with the tractor's coupling and is auto-attached.
/// Press the trailer attach/detach input (rapid_action) to uncouple / recouple.
/// </summary>
public partial class TractorTrailerTestScene : Node3D {
    [Export] public Vector3 SpawnPosition = new(0f, 0f, 0f);

    public override async void _Ready() {
        bool selfTest = OS.GetEnvironment("BUSDRIVER_TRAILER_SELFTEST") == "1";
        VehicleTestWorld.BuildEnvironment(this);

        VehiclePreset tractorPreset = VehiclePresetFactory.Tractor6x4();
        var tractor = new VehicleController {
            Name = "Tractor",
            Preset = tractorPreset,
            ReadPlayerInput = !selfTest,
            Position = SpawnPosition,
        };
        AddChild(tractor);
        VehicleSpawnHelper.PlaceAtRest(tractor, SpawnPosition.Y);

        VehiclePreset trailerPreset = VehiclePresetFactory.SemiTrailer();
        var trailer = new VehicleController {
            Name = "Trailer",
            Preset = trailerPreset,
            ReadPlayerInput = false,
            Position = SpawnPosition + new Vector3(0f, 0f, -8.0f),
        };
        AddChild(trailer);
        VehicleSpawnHelper.PlaceAtRest(trailer, SpawnPosition.Y);

        var trailerModule = new TrailerModule { Name = "TrailerModule", KingpinOffset = new Vector3(0f, 1.05f, 5.5f) };
        trailer.AddChild(trailerModule);

        var hitch = new TrailerHitchModule {
            Name = "TrailerHitch",
            AttachmentOffset = new Vector3(0f, 1.05f, -2.5f),
            AttachOnReady = true,
        };
        tractor.AddChild(hitch);
        hitch.CoupleTo(trailerModule);

        var cam = new ChaseCamera { Name = "ChaseCamera", Target = tractor, Offset = new Vector3(0f, 8f, -18f), Current = true };
        AddChild(cam);

        var hud = new VehicleDebugHud { Name = "Hud", Target = tractor };
        AddChild(hud);

        if (selfTest) {
            try {
                await RunHitchSelfTest(tractor, trailerModule, hitch);
                GD.Print("TractorTrailerTest PASS");
                GetTree().Quit();
            } catch (Exception error) {
                GD.PrintErr($"TractorTrailerTest FAIL | {error.Message}");
                GetTree().Quit(1);
            }
        }
    }

    private async Task RunHitchSelfTest(VehicleController tractor, TrailerModule module, TrailerHitchModule hitch) {
        VehicleController trailer = module.Trailer;
        await StepFrames(10);
        Require(hitch.Attached && module.Attached, "assigned trailer did not auto-attach");
        Require(hitch.AttachmentGlobal.DistanceTo(module.KingpinGlobal) < 0.05f, "auto-attached kingpin is misaligned");

        tractor.SetParkingBrakeRequested(true);
        await StepFrames(65);
        Require(trailer.Brakes.ParkingBrakeEngaged, "tractor parking brake was not copied");
        tractor.SetParkingBrakeRequested(false);
        await StepFrames(90);
        Require(!trailer.Brakes.ParkingBrakeEngaged, "trailer parking brake did not release");
        hitch.Detach();
        await StepFrames(65);
        Require(!hitch.Attached && !module.Attached && trailer.Brakes.ParkingBrakeEngaged,
            "detaching did not apply the trailer's emergency brake");

        hitch.UseHingeJoint = true;
        void SetTrailerYaw(float yawDegrees) {
            Basis basis = tractor.GlobalBasis.Rotated(tractor.GlobalBasis.Y, Mathf.DegToRad(yawDegrees));
            trailer.GlobalTransform = new Transform3D(basis, hitch.AttachmentGlobal - basis * module.KingpinOffset);
            trailer.LinearVelocity = Vector3.Zero;
            trailer.AngularVelocity = Vector3.Zero;
        }
        SetTrailerYaw(65f);
        hitch.TryAttach();
        Require(!hitch.Attached, "accepted a trailer past the articulated yaw limit");
        SetTrailerYaw(25f);
        hitch.TryAttach();
        Require(hitch.Attached, "could not recouple an angled trailer inside the limit");
        // Move past the stop from a nonzero attachment angle. The joint must restore the absolute
        // chassis-to-chassis limit and keep the anchors together.
        SetTrailerYaw(65f);
        await StepFrames(120);
        Vector3 forward = tractor.GlobalBasis.Inverse() * trailer.GlobalBasis.Z;
        float yaw = Mathf.Abs(Mathf.Atan2(forward.X, forward.Z));
        Require(yaw <= hitch.ArticulatedYawLimit + 0.025f,
            $"articulated yaw exceeded the stop ({Mathf.RadToDeg(yaw):F2}°)");
        Require(hitch.AttachmentGlobal.DistanceTo(module.KingpinGlobal) < 0.05f,
            "kingpin separated during the articulated yaw check");
    }

    private async Task StepFrames(int count) {
        for (int i = 0; i < count; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame);
        }
    }

    private static void Require(bool condition, string message) {
        if (!condition) {
            throw new InvalidOperationException(message);
        }
    }
}
