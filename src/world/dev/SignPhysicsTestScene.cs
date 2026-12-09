using System;
using System.Collections.Generic;
using Godot;
using BusDriver.Core;
using BusDriver.Core.fs;
using BusDriver.Core.world;
using BusDriver.World;

namespace BusDriver;

/// <summary>
/// Headless validation of the sign physics: loads a few roads with their signs, lets the
/// <c>fall = true</c> rigid bodies settle, asserts they stand still, then drives a heavy box into a
/// knock-down barrel and asserts it moves.
///
/// Run with: <c>godot --headless scenes/dev/SignPhysicsTest.tscn</c>. Exits with code 0 on PASS.
/// </summary>
public partial class SignPhysicsTestScene : Node3D {
    [Export] public string MapPath = "/map/bus1.mbd";

    MbdFile? _mbd;
    readonly List<(Node3D Node, Transform3D Initial, bool IsLamp)> _bodies = [];

    public override async void _Ready() {
        try {
            _mbd = new MbdFile(MapPath);
        } catch (Exception e) {
            GD.PrintErr($"SignPhysicsTest: map load failed: {e.Message}");
            GetTree().Quit(2);
            return;
        }

        var road26 = SpawnRoad(26);
        SpawnRoad(18);
        if (road26 == null) {
            GD.PrintErr("SignPhysicsTest: road 26 did not spawn");
            GetTree().Quit(2);
            return;
        }

        // Static (non-fall) signs must land on the dedicated StaticProp layer with no outgoing mask, so the
        // AI shell/player see them as obstacles while Road|Terrain wheel/ground probes ignore them.
        int staticColliders = 0;
        int badStaticLayer = 0;
        foreach (Node child in GetChildren()) {
            CountStaticSignColliders(child, ref staticColliders, ref badStaticLayer);
        }
        GD.Print($"SignPhysicsTest: staticColliders={staticColliders} badStaticLayer={badStaticLayer}");
        if (staticColliders == 0 || badStaticLayer > 0) {
            GD.PrintErr($"SignPhysicsTest: static sign collision layer/mask wrong " +
                        $"(colliders={staticColliders} bad={badStaticLayer}, expected layer=" +
                        $"{WorldPhysicsLayers.StaticProp} mask=0)");
            GetTree().Quit(1);
            return;
        }

        // Let the rigid bodies settle on the road surface.
        for (int i = 0; i < 90; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }

        int dynamicBodies = 0;
        int sleepingBodies = 0;
        bool expectSleep = System.Environment.GetEnvironmentVariable("BUSDRIVER_SIGN_SLEEP") != "0";
        foreach (var child in GetChildren()) {
            CountRigidBodies(child, ref dynamicBodies, ref sleepingBodies);
        }
        GD.Print($"SignPhysicsTest: rigidBodies={dynamicBodies} sleeping={sleepingBodies}");
        if (dynamicBodies == 0) {
            GD.PrintErr("SignPhysicsTest: no fall sign became a rigid body");
            GetTree().Quit(1);
            return;
        }
        if (expectSleep && sleepingBodies != dynamicBodies) {
            GD.PrintErr($"SignPhysicsTest: only {sleepingBodies}/{dynamicBodies} fall bodies are asleep " +
                        "— spawn sleep is not holding");
            GetTree().Quit(1);
            return;
        }

        for (int i = 0; i < _bodies.Count; i++) {
            var entry = _bodies[i];
            if (GodotObject.IsInstanceValid(entry.Node)) {
                _bodies[i] = (entry.Node, entry.Node.Transform, entry.IsLamp);
            }
        }

        for (int i = 0; i < 180; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }

        int failed = 0;
        float worstDrift = 0f;
        float worstTilt = 0f;
        foreach (var (node, initial, isLamp) in _bodies) {
            if (!GodotObject.IsInstanceValid(node)) {
                GD.PrintErr($"SignPhysicsTest: body '{initial.Origin}' disappeared");
                failed++;
                continue;
            }
            float drift = node.Position.DistanceTo(initial.Origin);
            worstDrift = Mathf.Max(worstDrift, drift);
            if (drift > 0.25f) {
                GD.PrintErr($"SignPhysicsTest: '{node.Name}' drifted {drift:F3} m while idle");
                failed++;
            }
            if (isLamp) {
                var up = node.Transform.Basis.Y.Normalized();
                float tilt = Mathf.RadToDeg(Mathf.Acos(Mathf.Clamp(up.Dot(Vector3.Up), -1f, 1f)));
                worstTilt = Mathf.Max(worstTilt, tilt);
                if (tilt > 10f) {
                    GD.PrintErr($"SignPhysicsTest: lamp '{node.Name}' leaned {tilt:F1} deg while idle");
                    failed++;
                }
            }
        }
        GD.Print($"SignPhysicsTest: bodies={_bodies.Count} worstDrift={worstDrift:F3} " +
                 $"worstLampTilt={worstTilt:F1}deg");

        // Knock-down test: drive a heavy box into one of origin 26's barrels.
        var barrel = FindDeep(this, "sign_26_m3") as Node3D;
        if (barrel == null) {
            GD.PrintErr("SignPhysicsTest: knock-down barrel not found");
            GetTree().Quit(1);
            return;
        }

        bool barrelSleepingBefore = barrel is RigidBody3D sleepingBarrel && sleepingBarrel.Sleeping;
        GD.Print($"SignPhysicsTest: barrel sleeping before impact={barrelSleepingBefore}");
        if (expectSleep && !barrelSleepingBefore) {
            GD.PrintErr("SignPhysicsTest: knock-down barrel is not asleep before impact");
            GetTree().Quit(1);
            return;
        }

        var road = (MbdFile.Road)_mbd.origins[26];
        var barrelSign = road.signs[3];
        var frame = SignPlacement.ResolveSignFrame(_mbd, road, barrelSign);
        var forward = FsVec.ToGodot(FrameForward(_mbd, road, barrelSign.posCoef));
        var start = FsVec.ToGodot(frame.Position)
                    - forward * 10f
                    + new Vector3(0f, 1.2f, 0f);
        var projectile = new RigidBody3D {
            Name = "physics_projectile",
            Mass = 13500f,
            Position = start,
            LinearVelocity = forward * 16f,
            ContinuousCd = true,
            GravityScale = 0f,
            PhysicsMaterialOverride = new PhysicsMaterial { Friction = 0.05f, Bounce = 0f },
        };
        projectile.AddChild(new CollisionShape3D {
            Shape = new BoxShape3D { Size = new Vector3(2.5f, 3.0f, 12f) },
        });
        AddChild(projectile);

        var barrelBefore = barrel.Position;
        GD.Print($"SignPhysicsTest: projectile start={start} barrel={barrel.GlobalPosition}");
        for (int i = 0; i < 150; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            if (i is 30 or 60 or 90 or 120) {
                GD.Print($"SignPhysicsTest: t={i} projectile={projectile.Position} " +
                         $"barrel={barrel.GlobalPosition} dist={projectile.Position.DistanceTo(barrel.GlobalPosition):F2}");
            }
        }

        if (!GodotObject.IsInstanceValid(barrel)) {
            GD.Print("SignPhysicsTest: barrel was destroyed by the impact (counts as knocked down)");
        } else {
            float moved = barrel.Position.DistanceTo(barrelBefore);
            GD.Print($"SignPhysicsTest: barrel displacement={moved:F3} m");
            if (moved < 0.2f) {
                GD.PrintErr("SignPhysicsTest: barrel was not knocked down");
                failed++;
            }
        }

        GD.Print(failed == 0 ? "SignPhysicsTest PASS" : $"SignPhysicsTest FAIL ({failed})");
        GetTree().Quit(failed == 0 ? 0 : 1);
    }

    Node3D? SpawnRoad(uint originIndex) {
        if (_mbd == null || originIndex >= _mbd.originCount || _mbd.origins[originIndex] is not MbdFile.Road road) {
            return null;
        }
        var roadNode = RoadMeshGenerator.BuildRoadSegment(_mbd, road, originIndex);
        if (roadNode == null) {
            return null;
        }
        AddChild(roadNode);
        var signs = SignSpawner.SpawnForRoad(_mbd, road, originIndex, roadNode.Transform);
        if (signs == null) {
            return roadNode;
        }
        roadNode.AddChild(signs);
        foreach (var child in signs.GetChildren()) {
            if (child is Node3D holder) {
                bool isLamp = holder.Name.ToString().Contains("_r");
                _bodies.Add((holder, holder.Transform, isLamp));
            }
        }
        return roadNode;
    }

    static Vec3 FrameForward(MbdFile mbd, MbdFile.Road road, float posCoef) {
        var facing = SignPlacement.FacingForward(mbd, road, posCoef, 0f, true);
        return facing;
    }

    static void CountRigidBodies(Node node, ref int count, ref int sleeping) {
        if (node is RigidBody3D body) {
            count++;
            if (body.Sleeping) {
                sleeping++;
            }
        }
        foreach (var child in node.GetChildren()) {
            CountRigidBodies(child, ref count, ref sleeping);
        }
    }

    static void CountStaticSignColliders(Node node, ref int count, ref int badLayer) {
        if (node is StaticBody3D body && node.Name.ToString().StartsWith("collision_", StringComparison.Ordinal)) {
            count++;
            if (body.CollisionLayer != WorldPhysicsLayers.StaticProp || body.CollisionMask != 0) {
                badLayer++;
            }
        }
        foreach (var child in node.GetChildren()) {
            CountStaticSignColliders(child, ref count, ref badLayer);
        }
    }

    static Node? FindDeep(Node root, string name) {
        if (root.Name == name) {
            return root;
        }
        foreach (var child in root.GetChildren()) {
            var found = FindDeep(child, name);
            if (found != null) {
                return found;
            }
        }
        return null;
    }
}
