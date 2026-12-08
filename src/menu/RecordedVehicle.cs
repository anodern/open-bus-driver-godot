using System;
using System.Collections.Generic;
using System.IO;
using BusDriver.Core;
using BusDriver.Core.fs;
using BusDriver.Core.fs.units;
using BusDriver.Core.menu;
using MenuPlacement = BusDriver.Core.Game.SiiPlacement;
using BusDriver.Vehicle;
using Godot;

namespace BusDriver.Menu;

/// <summary>
/// The recorded "demo" vehicle that drives across the menu background.
///
/// <para>It is deliberately not a <see cref="VehicleController"/>: the recording carries
/// world-space linear/angular velocities at a fixed 30 Hz, so the pose is integrated directly and
/// the body/wheels are pure visuals. That keeps the demo on the recorded line without depending on
/// tyre/suspension simulation or on the map's collision at the recorded position.</para>
///
/// <para>Per sample it also updates the light state: headlights toggle on the <c>flags</c> bit 0
/// event, brake lights follow the brake value, reverse lights follow the gear, and the left/right
/// indicators blink at 1 Hz with a 50% duty cycle.</para>
/// </summary>
public partial class RecordedVehicle : Node3D {
    /// <summary>Recording step; one sample is consumed per step.</summary>
    public const float StepSeconds = DriverRecording.TickSeconds;

    /// <summary>Visual steering limit (degrees) applied to the front axle.</summary>
    public const float MaxSteerDegrees = 40f;

    public string BusUnitName { get; private set; } = "";
    public string SourceSiiPath { get; private set; } = "";
    public DriverRecording Recording { get; private set; } = null!;
    public RecordedDrivePlayer Player { get; private set; } = null!;
    public AxleGeometry[] Axles { get; private set; } = [];
    public VehicleModelGeometry.LoadResult Geometry { get; private set; } = null!;

    /// <summary>Per-vehicle follow camera (<c>camera_behind</c> unit), used by follow scenes.</summary>
    public ActorBehindCamera? CameraBehind { get; private set; }

    /// <summary>Magnitude of the last recorded sample's linear velocity (m/s).</summary>
    public float Speed { get; private set; }

    public bool HeadlightsOn { get; private set; }
    public bool BrakeLightsOn { get; private set; }
    public bool ReverseLightsOn { get; private set; }
    public bool LeftIndicatorOn { get; private set; }
    public bool RightIndicatorOn { get; private set; }

    /// <summary>Current blinking phase for the indicator lights (1 Hz, 50% duty).</summary>
    public bool IndicatorBlinkOn { get; private set; }

    public float WheelSpinRadians { get; private set; }

    /// <summary>Accumulated fractional time not yet converted into a fixed step.</summary>
    public double PendingSeconds { get; private set; }

    public bool Finished => Player.Finished;

    /// <summary>Number of visual wheel pivots created from the model's locators.</summary>
    public int GetWheelCount() => _wheels.Count;

    readonly List<WheelPivot> _wheels = [];
    Node3D _lightsRoot = null!;
    SpotLight3D? _headlightLeft;
    SpotLight3D? _headlightRight;
    OmniLight3D? _brakeLeft;
    OmniLight3D? _brakeRight;
    OmniLight3D? _indicatorLeft;
    OmniLight3D? _indicatorRight;
    float _indicatorTimer;
    float _wheelRadius = 0.48f;
    float _steerRadians;

    sealed class WheelPivot {
        public Node3D Pivot = null!;
        public bool IsSteering;
        public float Radius;
    }

    /// <summary>
    /// Builds the visual vehicle and its recording. <paramref name="busUnitName"/> is the SII unit
    /// name used by the scene data (<c>vehicle.generic1</c> …) and is mapped to
    /// <c>/vehicle/driveable/&lt;name&gt;.sii</c>; a path starting with <c>/</c> is used verbatim.
    /// </summary>
    public static RecordedVehicle? Spawn(string busUnitName, string recordingPath, Node3D parent,
        out string error) {
        error = "";
        string siiPath = ResolveSiiPath(busUnitName, out string resolveError);
        if (siiPath.Length == 0) {
            error = resolveError;
            return null;
        }

        VehiclePaths paths;
        try {
            paths = LoadVehiclePaths(siiPath);
        } catch (Exception e) {
            error = $"车辆定义加载失败 {siiPath}: {e.Message}";
            return null;
        }
        if (string.IsNullOrWhiteSpace(paths.Model)) {
            error = $"车辆定义缺少 model: {siiPath}";
            return null;
        }

        DriverRecording recording;
        try {
            recording = DriverRecording.Load(recordingPath);
        } catch (Exception e) {
            error = $"录像加载失败 {recordingPath}: {e.Message}";
            return null;
        }
        if (!recording.IsValid) {
            error = $"录像不可用 {recordingPath}: {string.Join(" | ", recording.Errors)}";
            return null;
        }

        VehicleModelGeometry.LoadResult geometry;
        try {
            geometry = VehicleModelGeometry.LoadBody(paths.Model, paths.AnimatedModel);
        } catch (Exception e) {
            error = $"车身模型加载失败 {paths.Model}: {e.Message}";
            return null;
        }
        if (geometry.BodyVisual == null || geometry.MeshInstanceCount == 0) {
            error = $"车身模型没有网格: {paths.Model}";
            return null;
        }

        var vehicle = new RecordedVehicle {
            Name = "RecordedVehicle",
            BusUnitName = busUnitName,
            SourceSiiPath = siiPath,
            Recording = recording,
            Player = new RecordedDrivePlayer(recording),
            Geometry = geometry,
            Axles = geometry.Axles,
        };
        parent.AddChild(vehicle);
        vehicle.BuildVisual(paths);
        vehicle.CameraBehind = ResolveBehindCamera(paths.CameraBehind);
        vehicle.SnapToInitialPose();
        return vehicle;
    }

    static ActorBehindCamera? ResolveBehindCamera(string unitName) {
        if (string.IsNullOrWhiteSpace(unitName)) {
            return null;
        }
        try {
            return SiiCameraUnitResolver.TryGet<ActorBehindCamera>(unitName);
        } catch (Exception e) {
            GD.PushWarning($"RecordedVehicle: 追车相机 '{unitName}' 解析失败: {e.Message}");
            return null;
        }
    }

    /// <summary>Maps <c>vehicle.generic1</c> to <c>vehicle/driveable/generic1.sii</c>.</summary>
    public static string ResolveSiiPath(string busUnitName, out string error) {
        error = "";
        string name = (busUnitName ?? "").Trim();
        if (name.Length == 0) {
            error = "车辆单元名为空";
            return "";
        }
        if (name.StartsWith('/')) {
            return name;
        }
        const string prefix = "vehicle.";
        if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) {
            name = name[prefix.Length..];
        }
        return $"/vehicle/driveable/{name}.sii";
    }

    sealed class VehiclePaths {
        public string Model = "";
        public string AnimatedModel = "";
        public string FrontWheel = "";
        public string RearWheel = "";
        public string CameraBehind = "";
        public float WheelRadius;
    }

    /// <summary>
    /// Reads only the model paths from the vehicle SII. A plain <see cref="SiiNunit"/> scan with
    /// the core factory is enough here; the runtime unit classes would also resolve cameras/sounds
    /// that the menu demo does not need.
    /// </summary>
    static VehiclePaths LoadVehiclePaths(string siiPath) {
        var document = new SiiNunit(siiPath, CoreUnitFactory.Instance);
        foreach (Unit unit in document.unitMap.Values) {
            if (!string.Equals(unit.ClassName, "driveable_vehicle_data", StringComparison.Ordinal)) {
                continue;
            }
            var paths = new VehiclePaths {
                Model = SiiValueText.Unquote(unit.GetOptionalString("model")),
                AnimatedModel = SiiValueText.Unquote(unit.GetOptionalString("animated_model")),
                FrontWheel = SiiValueText.Unquote(unit.GetOptionalString("fwheel_model")),
                RearWheel = SiiValueText.Unquote(unit.GetOptionalString("rwheel_model")),
                CameraBehind = SiiValueText.Unquote(unit.GetOptionalString("camera_behind")),
            };
            if (SiiValueText.TryFloat(unit.GetOptionalString("wheel_radius"), out float radius) && radius > 0f) {
                paths.WheelRadius = radius;
            }
            return paths;
        }
        throw new InvalidDataException($"没有 driveable_vehicle_data 单元: {siiPath}");
    }

    void BuildVisual(VehiclePaths paths) {
        // Body: the model loader already applies the Y π correction so this node's space is the
        // project vehicle space (+Z forward, +X named "right" but physically left; see AGENTS.md).
        Node3D body = Geometry.BodyVisual;
        body.Name = "VisualBody";
        AddChild(body);

        _wheelRadius = paths.WheelRadius > 0f
            ? paths.WheelRadius
            : VehicleModelGeometry.EstimateWheelRadius(
                string.IsNullOrWhiteSpace(paths.FrontWheel) ? paths.Model : paths.FrontWheel);

        BuildWheels(paths);
        BuildLights(body);
        UpdateLightsVisible();
    }

    void BuildWheels(VehiclePaths paths) {
        if (Axles.Length == 0) {
            return;
        }

        for (int axleIndex = 0; axleIndex < Axles.Length; axleIndex++) {
            AxleGeometry axle = Axles[axleIndex];
            string pmd = axleIndex == 0 ? paths.FrontWheel : paths.RearWheel;
            if (string.IsNullOrWhiteSpace(pmd)) {
                continue;
            }
            AddWheel(axle.LeftPosition, pmd, isLeft: true, axle.IsSteering);
            AddWheel(axle.RightPosition, pmd, isLeft: false, axle.IsSteering);
        }
    }

    void AddWheel(Vector3 position, string pmd, bool isLeft, bool isSteering) {
        var pivot = new Node3D { Name = $"Wheel_{(isLeft ? "L" : "R")}_{_wheels.Count}" };
        pivot.Position = position;
        AddChild(pivot);
        try {
            Node3D visual = VehicleWheelVisualBuilder.BuildWheelVisual(pmd, isLeft);
            pivot.AddChild(visual);
        } catch (Exception e) {
            GD.PushWarning($"RecordedVehicle: 车轮模型加载失败 {pmd}: {e.Message}");
            return;
        }
        _wheels.Add(new WheelPivot {
            Pivot = pivot,
            IsSteering = isSteering,
            Radius = VehicleModelGeometry.EstimateWheelRadius(pmd, _wheelRadius),
        });
    }

    void BuildLights(Node3D body) {
        _lightsRoot = new Node3D { Name = "RecordedLights" };
        AddChild(_lightsRoot);

        Aabb bounds = ComputeBodyBounds(body);
        Vector3 center = bounds.GetCenter();
        float halfWidth = Mathf.Max(0.6f, bounds.Size.X * 0.5f);
        float frontZ = bounds.End.Z;
        float rearZ = bounds.Position.Z;
        float lightY = Mathf.Clamp(center.Y - bounds.Size.Y * 0.15f, bounds.Position.Y + 0.3f, bounds.End.Y);

        _headlightLeft = CreateSpotLight(new Vector3(-halfWidth * 0.7f, lightY, frontZ), facingForward: true);
        _headlightRight = CreateSpotLight(new Vector3(halfWidth * 0.7f, lightY, frontZ), facingForward: true);

        _brakeLeft = CreateTailLight("BrakeLeft", new Vector3(-halfWidth * 0.8f, lightY, rearZ + 0.05f),
            new Color(0.9f, 0.06f, 0.04f));
        _brakeRight = CreateTailLight("BrakeRight", new Vector3(halfWidth * 0.8f, lightY, rearZ + 0.05f),
            new Color(0.9f, 0.06f, 0.04f));

        _indicatorLeft = CreateTailLight("IndicatorLeft", new Vector3(-halfWidth, lightY - 0.15f, rearZ + 0.05f),
            new Color(1f, 0.55f, 0.05f));
        _indicatorRight = CreateTailLight("IndicatorRight", new Vector3(halfWidth, lightY - 0.15f, rearZ + 0.05f),
            new Color(1f, 0.55f, 0.05f));
    }

    static Aabb ComputeBodyBounds(Node3D body) {
        if (VehicleWheelVisualBuilder.TryComputeMeshAabbInRootSpace(body, out Aabb aabb)
            && aabb.Size.LengthSquared() > 0.01f) {
            return aabb;
        }
        // Bus-sized fallback so the lights still have a sensible frame.
        return new Aabb(new Vector3(-1.2f, 0f, -6f), new Vector3(2.4f, 3f, 12f));
    }

    SpotLight3D CreateSpotLight(Vector3 position, bool facingForward) {
        var light = new SpotLight3D {
            Name = facingForward ? "Headlight" : "Spot",
            Position = position,
            LightColor = new Color(1f, 0.97f, 0.9f),
            LightEnergy = 4f,
            SpotRange = 60f,
            SpotAngle = 30f,
            ShadowEnabled = false,
        };
        // Godot spot lights emit along -Z; the vehicle's front is +Z.
        light.Rotation = new Vector3(0f, Mathf.Pi, 0f);
        _lightsRoot.AddChild(light);
        return light;
    }

    OmniLight3D CreateTailLight(string name, Vector3 position, Color color) {
        var light = new OmniLight3D {
            Name = name,
            Position = position,
            LightColor = color,
            LightEnergy = 1.2f,
            OmniRange = 5f,
            ShadowEnabled = false,
        };
        _lightsRoot.AddChild(light);
        return light;
    }

    /// <summary>Places the vehicle at the recording's initial placement.</summary>
    public void SnapToInitialPose() {
        MenuPlacement placement = Recording.InitialPlacement;
        Position = new Vector3(placement.Position.x, placement.Position.y, placement.Position.z);

        // The engine's vehicle forward is -Z (its models face -Z), while the project vehicle space
        // is +Z forward after the model's own Y-π correction. Compose the recorded orientation with
        // a local Y-π so the visual front points along the recorded travel direction instead of
        // driving tail-first.
        var engineRotation = new Quaternion(placement.Rotation.x, placement.Rotation.y,
            placement.Rotation.z, placement.Rotation.w).Normalized();
        Quaternion = (engineRotation * new Quaternion(Vector3.Up, Mathf.Pi)).Normalized();

        Player.Reset();
        WheelSpinRadians = 0f;
        PendingSeconds = 0;
        Speed = 0f;
    }

    /// <summary>Visual/model forward in world space (project convention: +Z).</summary>
    public Vector3 Forward => Quaternion * Vector3.Back;

    /// <summary>
    /// Advances by real frame time, consuming the elapsed fixed steps (capped by the player) and
    /// updating the light blink phase. Returns the number of samples consumed.
    /// </summary>
    public int Tick(float deltaSeconds) {
        int steps = 0;
        if (float.IsFinite(deltaSeconds) && deltaSeconds > 0f) {
            PendingSeconds += deltaSeconds;
            while (PendingSeconds >= StepSeconds && steps < RecordedDrivePlayer.MaxStepsPerAdvance) {
                if (!StepOnce()) {
                    break;
                }
                PendingSeconds -= StepSeconds;
                steps++;
            }
            if (PendingSeconds >= StepSeconds) {
                PendingSeconds = 0;
            }
        }
        UpdateBlink(deltaSeconds);
        return steps;
    }

    /// <summary>Consumes exactly one recording sample (used by tests and by <see cref="Tick"/>).</summary>
    public bool StepOnce() {
        if (!Player.Step(out DriverRecorderEntry entry)) {
            return false;
        }
        ApplyEntry(entry);
        return true;
    }

    void ApplyEntry(DriverRecorderEntry entry) {
        // Velocity is world-space; integrate the pose directly (recording has no positions).
        var velocity = new Vector3(entry.LinearVelocity.x, entry.LinearVelocity.y, entry.LinearVelocity.z);
        Speed = velocity.Length();
        Vector3 forward = Forward;
        Position += velocity * StepSeconds;

        var angular = new Vector3(entry.AngularVelocity.x, entry.AngularVelocity.y, entry.AngularVelocity.z);
        float angle = angular.Length() * StepSeconds;
        if (angle > 1e-6f) {
            Quaternion = (new Quaternion(angular.Normalized(), angle) * Quaternion).Normalized();
        }

        // Wheels: rolling spin from the signed forward speed, steering on the front axle.
        float speed = velocity.Dot(forward);
        WheelSpinRadians += speed / Mathf.Max(0.1f, _wheelRadius) * StepSeconds;
        _steerRadians = Mathf.DegToRad(entry.Steering * MaxSteerDegrees);
        ApplyWheelTransforms();

        // Discrete light events.
        if ((entry.Flags & 1) != 0) {
            HeadlightsOn = !HeadlightsOn;
        }
        if ((entry.Flags & 2) != 0) {
            LeftIndicatorOn = !LeftIndicatorOn;
            RightIndicatorOn = false;
            _indicatorTimer = 0f;
        }
        if ((entry.Flags & 4) != 0) {
            RightIndicatorOn = !RightIndicatorOn;
            LeftIndicatorOn = false;
            _indicatorTimer = 0f;
        }

        // Continuous states come from the sample itself.
        BrakeLightsOn = entry.Brake > 0.1f;
        ReverseLightsOn = entry.Gear < 0;
        // A toggle reset the blink clock this sample, so the light is in the "on" phase here.
        IndicatorBlinkOn = _indicatorTimer < 0.5f;
        UpdateLightsVisible();
    }

    void ApplyWheelTransforms() {
        foreach (WheelPivot wheel in _wheels) {
            // Godot: wheel rolls around local X; steering turns around local Y (semantic right =
            // negative Y, matching the project's -SteerAngle convention).
            Basis steering = wheel.IsSteering ? Basis.FromEuler(new Vector3(0f, -_steerRadians, 0f)) : Basis.Identity;
            Basis rolling = new Basis(Vector3.Right, WheelSpinRadians);
            wheel.Pivot.Basis = steering * rolling;
        }
    }

    void UpdateBlink(float deltaSeconds) {
        if (float.IsFinite(deltaSeconds) && deltaSeconds > 0f) {
            _indicatorTimer = Mathf.PosMod(_indicatorTimer + deltaSeconds, 1f);
        }
        IndicatorBlinkOn = _indicatorTimer < 0.5f;
        UpdateLightsVisible();
    }

    void UpdateLightsVisible() {
        if (_headlightLeft != null) {
            _headlightLeft.Visible = HeadlightsOn;
        }
        if (_headlightRight != null) {
            _headlightRight.Visible = HeadlightsOn;
        }
        if (_brakeLeft != null) {
            _brakeLeft.Visible = BrakeLightsOn;
        }
        if (_brakeRight != null) {
            _brakeRight.Visible = BrakeLightsOn;
        }
        if (_indicatorLeft != null) {
            _indicatorLeft.Visible = LeftIndicatorOn && IndicatorBlinkOn;
        }
        if (_indicatorRight != null) {
            _indicatorRight.Visible = RightIndicatorOn && IndicatorBlinkOn;
        }
    }
}








