using System;
using BusDriver.Core.fs.units;
using BusDriver.Core.menu;
using Godot;

namespace BusDriver.Menu;

/// <summary>
/// Camera for the main-menu background. In the authored mode it samples
/// <see cref="MenuCameraTrack"/> (smoothstep lerp/slerp between the scene's start and end
/// placements); follow scenes chase the recorded vehicle with a damped offset.
/// </summary>
public partial class MenuCameraRig : Camera3D {
    public MenuSceneDefinition? Scene { get; private set; }

    /// <summary>Seconds since the scene was applied; drives the authored camera window.</summary>
    public float Elapsed { get; private set; }

    public bool IsFollow { get; private set; }

    /// <summary>Authored FOV override; 0 keeps the project default.</summary>
    public float AuthoredFov { get; private set; }

    /// <summary>Vehicle used by follow scenes (null until the director spawns it).</summary>
    public Node3D? FollowTarget { get; private set; }

    /// <summary>
    /// Per-vehicle follow camera (<c>camera_behind</c> unit). When present its close/far positions,
    /// view direction and speed range replace the generic config offset.
    /// </summary>
    public ActorBehindCamera? FollowCamera { get; private set; }

    /// <summary>0 = close camera (slow), 1 = far camera (fast); eased by the unit's speed range.</summary>
    public float FollowBlend { get; private set; }

    /// <summary>Chase offset in the vehicle frame: 9 m behind, 3.8 m above.</summary>
    public Vector3 FollowOffset { get; set; } = new(0f, 3.8f, -9f);

    /// <summary>Look-ahead distance along the vehicle's forward axis.</summary>
    public float FollowLookAhead { get; set; } = 2f;

    /// <summary>Damping rate (1/s) for the chase position; higher = stiffer.</summary>
    public float FollowDamping { get; set; } = 3f;

    /// <summary>Applies a scene and snaps to its first pose.</summary>
    public void ApplyScene(MenuSceneDefinition scene) {
        ArgumentNullException.ThrowIfNull(scene);
        Scene = scene;
        Elapsed = 0f;
        IsFollow = scene.UseFollowCamera;
        if (!IsFollow) {
            ApplyPose(MenuCameraTrack.Evaluate(scene, 0f));
        } else if (FollowTarget != null && IsInstanceValid(FollowTarget)) {
            FollowTick(0f, FollowTarget, snap: true);
        }
    }

    /// <summary>Binds the recorded vehicle for follow scenes and snaps behind it.</summary>
    public void SetFollowTarget(Node3D? target) {
        FollowTarget = target;
        FollowBlend = 0f;
        if (target != null && IsInstanceValid(target)) {
            FollowTick(0f, target, snap: true);
        }
    }

    /// <summary>Binds the vehicle's own <c>camera_behind</c> definition (null keeps the fallback).</summary>
    public void SetFollowCamera(ActorBehindCamera? camera) {
        FollowCamera = camera;
        FollowBlend = 0f;
    }

    /// <summary>Advances the authored camera by real frame time (follow scenes are driven by the director).</summary>
    public void Tick(float deltaSeconds) {
        if (Scene == null || IsFollow || !(deltaSeconds > 0f) || !float.IsFinite(deltaSeconds)) {
            return;
        }
        Elapsed += deltaSeconds;
        ApplyPose(MenuCameraTrack.Evaluate(Scene, Elapsed));
    }

    /// <summary>Damped chase update; called by the director after the vehicle moved.</summary>
    public void FollowTick(float deltaSeconds, Node3D target, bool snap = false) {
        if (target == null || !IsInstanceValid(target)) {
            return;
        }

        Vector3 desired;
        Vector3 lookDirection;
        ResolveFollowFrame(target, deltaSeconds, out desired, out lookDirection);

        if (snap || !(deltaSeconds > 0f)) {
            GlobalPosition = desired;
            LookAt(desired + lookDirection * 10f, Vector3.Up);
            return;
        }

        // Vehicle cameras carry their own smoothing rate (interpolation_speed, per 60 Hz frame);
        // fall back to the config damping when the unit does not define one.
        float damping = FollowCamera is { InterpolationSpeedValue: > 0f } camera
            ? camera.InterpolationSpeedValue * 60f
            : FollowDamping;
        float weight = 1f - MathF.Exp(-Mathf.Max(0.01f, damping) * deltaSeconds);
        GlobalPosition = GlobalPosition.Lerp(desired, weight);
        LookAt(GlobalPosition + lookDirection * 10f, Vector3.Up);
    }

    /// <summary>
    /// Resolves the chase position and view direction. With a vehicle camera unit the authored
    /// close/far placements are blended by speed; otherwise the config offset is used.
    /// </summary>
    void ResolveFollowFrame(Node3D target, float deltaSeconds, out Vector3 desired, out Vector3 lookDirection) {
        ActorBehindCamera? camera = FollowCamera;
        Vector3 localOffset;
        Vector3 localDirection;

        if (camera != null && camera.ClosePlacement is { } close) {
            Vector3 closePos = close.Position;
            Vector3 farPos = camera.FarPlacement?.Position ?? closePos;
            Vector3 closeDir = camera.HasDirectionClose ? camera.DirectionClose : new Vector3(0f, -0.2f, -1f);
            Vector3 farDir = camera.HasDirectionFar ? camera.DirectionFar : closeDir;

            float speed = target is RecordedVehicle vehicle ? vehicle.Speed : 0f;
            float range = camera.SpeedRangeValue > 0f ? camera.SpeedRangeValue : 40f;
            float targetBlend = Mathf.Clamp(speed / range, 0f, 1f);
            float rate = camera.InterpolationSpeedValue > 0f ? camera.InterpolationSpeedValue * 60f : 3f;
            FollowBlend = deltaSeconds > 0f
                ? Mathf.MoveToward(FollowBlend, targetBlend, Mathf.Max(0.01f, rate) * deltaSeconds)
                : targetBlend;

            // Camera units use engine vehicle space (forward = -Z); this rig's vehicle root has the
            // opposite Z (project +Z forward), so mirror X/Z when converting.
            localOffset = EngineToRoot(closePos.Lerp(farPos, FollowBlend));
            localDirection = EngineToRoot(closeDir.Lerp(farDir, FollowBlend)).Normalized();
        } else {
            localOffset = FollowOffset;
            localDirection = (Vector3.Back * FollowLookAhead + Vector3.Up * 1.2f).Normalized();
        }

        desired = target.GlobalTransform * localOffset;
        lookDirection = target.GlobalBasis * localDirection;
    }

    /// <summary>Engine vehicle space (forward -Z) → rig vehicle space (forward +Z).</summary>
    static Vector3 EngineToRoot(Vector3 value) => new(-value.X, value.Y, -value.Z);

    /// <summary>Overrides the clock (tests/screenshots); also re-applies the pose.</summary>
    public void SetElapsed(float seconds) {
        Elapsed = seconds;
        if (Scene != null && !IsFollow) {
            ApplyPose(MenuCameraTrack.Evaluate(Scene, Elapsed));
        }
    }

    /// <summary>Converts a core pose into this node's transform (SII quaternion is x, y, z, w).</summary>
    public void ApplyPose(MenuCameraPose pose) {
        Position = new Vector3(pose.Position.x, pose.Position.y, pose.Position.z);
        Quaternion = new Quaternion(pose.Rotation.x, pose.Rotation.y, pose.Rotation.z, pose.Rotation.w);
        if (AuthoredFov > 0f) {
            Fov = AuthoredFov;
        }
    }

    public void SetAuthoredFov(float fov) {
        AuthoredFov = fov;
        if (fov > 0f) {
            Fov = fov;
        }
    }
}
