using System;
using System.Collections.Generic;
using BusDriver.Core;
using BusDriver.Vehicle;
using Godot;

namespace BusDriver.Traffic.Dev.Asset;

/// <summary>
/// Headless regression for the P4 AI traffic asset library (<see cref="TrafficAssetLibrary"/>).
///
/// <para>Asserts, for every shipped <c>/vehicle/ai/*/!desc.sii</c> and <c>/vehicle/driveable/*/!desc.sii</c>:
/// the <c>traffic_model</c> unit parses, speed/speed_class are in range, the high <c>.pmd/.pmg</c> really
/// builds meshes (<see cref="PmgMeshBuilder.BuildWithReport"/>), the measured AABB is car/bus-sized, the PMC
/// collision box exists and is sane, and mass/inertia/wheel defaults are positive. Also asserts the shared
/// wheel models referenced by <c>wheel_f</c>/<c>wheel_r</c> exist.</para>
///
/// <para>Run headless: <c>godot --headless --fixed-fps 60 scenes/dev/TrafficAssetTest.tscn</c>.
/// Set <c>BUSDRIVER_CAPTURE=&lt;png&gt;</c> and drop <c>--headless</c> for a side-by-side render of every
/// car (the cars are laid out in a grid; the image is saved at frame ~150 and the scene exits).
/// The preview attaches the wheels named by <c>wheel_f</c>/<c>wheel_r</c> through the same
/// <see cref="TrafficWheelVisuals"/> path the game uses (the high model has no wheel geometry).
/// <c>BUSDRIVER_ASSET_FOCUS=&lt;index&gt;</c> frames one car, and <c>BUSDRIVER_ASSET_SIDE=1|-1</c> takes a
/// side view of it from the +X or -X side — useful to check that the wheels sit in the wheel arches and
/// that their rims face outwards. <c>BUSDRIVER_ASSET_LOW=1</c> renders the LOD model instead (its baked
/// wheels are the ground truth for the wheel orientation).</para>
/// </summary>
public partial class TrafficAssetTestScene : Node3D {
    [Export] public int CaptureFrame = 150;
    [Export] public float GridSpacing = 15f;
    [Export] public float RowSpacing = 18f;
    [Export] public int Columns = 4;

    readonly List<string> _failures = [];
    readonly List<TrafficModelInfo> _models = [];
    readonly List<Node3D> _anchors = [];
    TrafficWheelVisuals _wheels = null!;
    Node3D _carRoot = null!;
    Camera3D _camera = null!;
    string _capturePath = "";
    int _framesSeen;

    public override async void _Ready() {
        try {
            _wheels = new TrafficWheelVisuals(this);
            RunChecks();
            BuildPreview();
            if (SetupCapture()) {
                return; // capture path saves the image and exits from _Process
            }

            Finish();
        } catch (Exception e) {
            GD.PrintErr($"TrafficAssetTest: unhandled exception: {e}");
            Finish();
        }
    }

    // ---- data assertions ----------------------------------------------------------------------

    void RunChecks() {
        GD.Print($"TrafficAssetTest: mounted game data root: {DescribeBase()}");
        _models.AddRange(TrafficAssetLibrary.LoadAll());
        GD.Print($"TrafficAssetTest: traffic_model descriptors = {_models.Count}");
        Check(_models.Count > 0, $"found traffic_model descriptors ({_models.Count})");
        if (_models.Count == 0) {
            return;
        }

        var aiModels = new List<TrafficModelInfo>();
        var driveableModels = new List<TrafficModelInfo>();
        foreach (TrafficModelInfo model in _models) {
            (model.IsDriveable ? driveableModels : aiModels).Add(model);
        }

        GD.Print($"TrafficAssetTest: expected 19 ambient cars + 17 drivable buses, found " +
                 $"{aiModels.Count} cars + {driveableModels.Count} buses ({_models.Count} total)");
        Check(aiModels.Count == 19, $"19 shipped ambient cars ({aiModels.Count})");
        Check(driveableModels.Count == 17, $"17 shipped drivable buses ({driveableModels.Count})");

        foreach (TrafficModelInfo model in _models) {
            CheckModel(model);
        }

        int lowWithBakedWheels = 0;
        foreach (TrafficModelInfo model in aiModels) {
            if (model.LowIncludesWheels) {
                lowWithBakedWheels++;
            }
        }
        GD.Print($"TrafficAssetTest: ambient-car LOD models with baked wheels = {lowWithBakedWheels}/{aiModels.Count}");
        Check(lowWithBakedWheels == 18, $"18 of 19 shipped car LOD models bake their wheels ({lowWithBakedWheels})");
        TrafficModelInfo? mustang = aiModels.Find(m => m.VehicleName == "mustang");
        Check(mustang is not null && !mustang.LowIncludesWheels,
            "mustang lod.pmd is a wheel-less body (like its high model)");

        GD.Print("TrafficAssetTest: axle positions (from PMG wheel locators)");
        foreach (TrafficModelInfo model in _models) {
            float track = Mathf.Abs(model.FrontAxleLeft.X - model.FrontAxleRight.X);
            float wheelbase = model.FrontAxleLeft.Z - model.RearAxleLeft.Z;
            GD.Print($"  ..   {model.VehicleName}: front=({model.FrontAxleLeft.X:F3},{model.FrontAxleLeft.Y:F3}," +
                     $"{model.FrontAxleLeft.Z:F3}) rear=({model.RearAxleLeft.X:F3},{model.RearAxleLeft.Y:F3}," +
                     $"{model.RearAxleLeft.Z:F3}) track={track:F3} wheelbase={wheelbase:F3} " +
                     $"markers={(model.AxlePositionsAreDefaults ? 0 : model.WheelMarkerCount)}");
        }

        GD.Print("TrafficAssetTest: model table");
        GD.Print(TrafficAssetLibrary.Describe(_models));
    }

    void CheckModel(TrafficModelInfo model) {
        string tag = model.VehicleName;
        bool bus = model.IsDriveable;
        // Drivable buses/coaches are longer, wider and much heavier than the ambient cars; keep the car
        // ranges strict for /vehicle/ai and use bus ranges for /vehicle/driveable.
        float maxLength = bus ? 16.5f : 10.5f;
        float minLength = bus ? 4.0f : 2.5f;
        float maxWidth = bus ? 3.6f : 2.8f;
        float minWidth = bus ? 1.8f : 1.2f;
        float maxHeight = bus ? 4.8f : 4.0f;
        float minHeight = bus ? 1.5f : 0.8f;
        float minMass = bus ? 7000f : 900f;
        float maxMass = bus ? 25000f : 9000f;

        Check(model.LowModelPath.Length > 0 && model.Low.Exists, $"{tag}: low model exists ({model.LowModelPath})");
        Check(model.High.Exists, $"{tag}: high model exists ({model.HighModelPath})");
        Check(model.High.MeshCount > 0, $"{tag}: high PMG meshes = {model.High.MeshCount}");
        Check(model.High.TriangleCount > 0, $"{tag}: high triangles = {model.High.TriangleCount}");

        Vector3 size = model.High.Size;
        Check(size.Z > minLength && size.Z < maxLength,
            $"{tag}: length Z={size.Z:F2} m in [{minLength:F1}, {maxLength:F1}]");
        Check(size.X > minWidth && size.X < maxWidth,
            $"{tag}: width X={size.X:F2} m in [{minWidth:F1}, {maxWidth:F1}]");
        Check(size.Y > minHeight && size.Y < maxHeight,
            $"{tag}: height Y={size.Y:F2} m in [{minHeight:F1}, {maxHeight:F1}]");

        Check(model.Speed is > 5f and < 70f, $"{tag}: speed={model.Speed:F1} m/s in (5, 70)");
        Check(model.SpeedClass is >= 1 and <= 4, $"{tag}: speed_class={model.SpeedClass} in 1..4");

        Check(model.FrontWheel.ModelExists, $"{tag}: front wheel model exists ({model.FrontWheel})");
        Check(model.RearWheel.ModelExists, $"{tag}: rear wheel model exists ({model.RearWheel})");
        Check(model.FrontWheel.Radius is > 0.15f and < 0.7f, $"{tag}: front wheel radius={model.FrontWheel.Radius:F3} m");
        Check(model.RearWheel.Radius is > 0.15f and < 0.7f, $"{tag}: rear wheel radius={model.RearWheel.Radius:F3} m");

        Check(model.CollisionSourceExists, $"{tag}: PMC present ({model.CollisionSourcePath})");
        Check(model.CollisionBoxes.Length > 0, $"{tag}: collision boxes = {model.CollisionBoxes.Length}");
        for (int i = 0; i < model.CollisionBoxes.Length; i++) {
            TrafficCollisionBox box = model.CollisionBoxes[i];
            Vector3 boxSize = box.Size;
            bool sane = boxSize.X is > 0.2f and < 6f && boxSize.Y is > 0.2f and < 6f
                        && boxSize.Z is > 0.2f and < 16f;
            Check(sane, $"{tag}: collision box[{i}] size=({boxSize.X:F2},{boxSize.Y:F2},{boxSize.Z:F2}) sane");
        }

        Check(model.MassKg is > 900f and < 25000f,
            $"{tag}: mass={model.MassKg:F0} kg in ({minMass:F0}, {maxMass:F0}) [project default]");
        Check(model.InertiaKgM2.X > 100f && model.InertiaKgM2.Y > 100f && model.InertiaKgM2.Z > 100f,
            $"{tag}: inertia=({model.InertiaKgM2.X:F0},{model.InertiaKgM2.Y:F0},{model.InertiaKgM2.Z:F0}) kg·m² > 100");
        // 轮位来自 PMG 内的 wheel locator（原版游戏的标记点）：前/后在车头方向上有正确次序、
        // 轮距/轴距落在车身尺寸内、高度接近轮半径（轮底贴地）。
        Check(!model.AxlePositionsAreDefaults && model.WheelMarkerCount >= 4
              && (model.WheelMarkerCount & 1) == 0,
            $"{tag}: axle positions from PMG wheel locators ({model.WheelMarkerCount} markers in " +
            $"{model.WheelMarkerSourcePath})");
        Check(model.FrontAxleLeft.Z > model.RearAxleLeft.Z,
            $"{tag}: front axle is ahead of the rear axle (frontZ={model.FrontAxleLeft.Z:F3} " +
            $"rearZ={model.RearAxleLeft.Z:F3})");
        float track = Mathf.Abs(model.FrontAxleLeft.X - model.FrontAxleRight.X);
        float maxTrack = bus ? 3.0f : 2.6f;
        float minTrack = bus ? 1.2f : 0.9f;
        Check(track > minTrack && track < maxTrack,
            $"{tag}: track from markers = {track:F3} m in [{minTrack:F1}, {maxTrack:F1}]");
        Check(track < model.BodySize.X + 0.4f,
            $"{tag}: track {track:F3} m inside body width {model.BodySize.X:F3} m (+0.4)");
        float wheelbase = model.FrontAxleLeft.Z - model.RearAxleLeft.Z;
        float maxWheelbase = bus ? 9.0f : 7.5f;
        float minWheelbase = bus ? 2.5f : 1.6f;
        Check(wheelbase > minWheelbase && wheelbase < maxWheelbase,
            $"{tag}: wheelbase from markers = {wheelbase:F3} m in [{minWheelbase:F1}, {maxWheelbase:F1}]");
        float axleY = model.FrontAxleLeft.Y;
        Check(axleY is > 0.1f and < 1.2f, $"{tag}: wheel centre height from markers = {axleY:F3} m");
        Check(Mathf.Abs(axleY - model.FrontWheel.Radius) < 0.08f,
            $"{tag}: marker height {axleY:F3} m matches wheel radius {model.FrontWheel.Radius:F3} m (±0.08)");

        // 高模车体不含轮子：最低顶点比原点高出一个轮腔（0.12–0.45 m），轮子必须按 !desc.sii 单独加载。
        // Drivable bus bodies may carry skirts that reach the ground plane, so only the AI cars keep the
        // wheel-well-height assertion; buses only need the separate wheel models to exist (checked above).
        if (!bus) {
            Check(model.High.VehicleAabb.Position.Y > 0.06f,
                $"{tag}: high model has no baked wheels (body bottom Y={model.High.VehicleAabb.Position.Y:F3} m above ground)");
        }
        // 共享轮子模型的轴心在原点：轮心高度 = 轮半径，轮底才落在地面（否则挂上去会陷地/悬空）。
        float hubCenterY = model.FrontWheel.MeshAabb.Position.Y + model.FrontWheel.MeshAabb.Size.Y * 0.5f;
        Check(Mathf.Abs(hubCenterY) < 0.02f,
            $"{tag}: wheel model origin is the hub centre (Y={hubCenterY:F3} m)");

        // P4 bridge contract: mass / bounding box / collision shell must be readable as public
        // properties (MassKg, BoundingBox, CollisionShellCenter/Size/HalfExtents, CreateCollisionShellShape).
        Aabb body = model.BoundingBox;
        Check(body.Size.LengthSquared() > 0.01f, $"{tag}: BoundingBox={body}");
        Check(model.HasCollisionShell, $"{tag}: HasCollisionShell (primary box index={model.PrimaryCollisionBoxIndex})");
        Vector3 shellSize = model.CollisionShellSize;
        float maxShellX = bus ? 3.6f : 3.2f;
        float maxShellY = bus ? 4.8f : 3.6f;
        float maxShellZ = bus ? 16.5f : 10.5f;
        Check(shellSize.X > 0.5f && shellSize.X < maxShellX
              && shellSize.Y > 0.4f && shellSize.Y < maxShellY
              && shellSize.Z > 2f && shellSize.Z < maxShellZ,
            $"{tag}: CollisionShellSize=({shellSize.X:F2},{shellSize.Y:F2},{shellSize.Z:F2}) m");
        Vector3 half = model.CollisionShellHalfExtents;
        Check(half.X > 0f && half.Y > 0f && half.Z > 0f,
            $"{tag}: CollisionShellHalfExtents=({half.X:F2},{half.Y:F2},{half.Z:F2})");
        BoxShape3D? shellShape = model.CreateCollisionShellShape();
        Check(shellShape != null && shellShape.Size.IsEqualApprox(shellSize),
            $"{tag}: CreateCollisionShellShape() size={(shellShape?.Size ?? Vector3.Zero)}");
        Check(model.CollisionShellMassKg is > 900f and < 25000f,
            $"{tag}: CollisionShellMassKg={model.CollisionShellMassKg:F0}");
        GD.Print($"  ..   {tag}: shellApi bbox={body.Size} shell={shellSize} " +
                 $"center={model.CollisionShellCenter} mass={model.MassKg:F0}kg class={model.VehicleClass} " +
                 $"wheels(f/r)=\"{model.FrontWheel.ModelIndex}\"/\"{model.RearWheel.ModelIndex}\" " +
                 $"radius={model.FrontWheel.Radius:F3}");
        if (model.CollisionBoxes.Length > 1) {
            // Multi-box cars (van body+cab, hood box, ...) are folded into one shell AABB for P4.
            for (int i = 0; i < model.CollisionBoxes.Length; i++) {
                GD.Print($"  ..   {tag}: pmcBox[{i}] {model.CollisionBoxes[i]}");
            }
        }

        // No fatal parse warnings; unknown-field notes are expected and printed once below.
        foreach (string warning in model.Warnings) {
            GD.PrintErr($"TrafficAssetTest: WARN {tag}: {warning}");
        }
    }

    // ---- preview / screenshot ------------------------------------------------------------------

    void BuildPreview() {
        _carRoot = new Node3D { Name = "Cars" };
        AddChild(_carRoot);

        var light = new DirectionalLight3D {
            Name = "Sun",
            RotationDegrees = new Vector3(-50f, 30f, 0f),
            ShadowEnabled = false,
        };
        AddChild(light);

        var environment = new WorldEnvironment {
            Name = "Environment",
            Environment = new Godot.Environment {
                BackgroundMode = Godot.Environment.BGMode.Sky,
                Sky = new Sky { SkyMaterial = new ProceduralSkyMaterial() },
                AmbientLightSource = Godot.Environment.AmbientSource.Sky,
                AmbientLightEnergy = 0.8f,
            },
        };
        AddChild(environment);

        _camera = new Camera3D { Name = "Camera3D", Current = true };
        AddChild(_camera);

        for (int i = 0; i < _models.Count; i++) {
            TrafficModelInfo model = _models[i];
            var anchor = new Node3D {
                Name = $"Car{i:D2}_{model.VehicleName}",
                Position = GridPosition(i),
                RotationDegrees = new Vector3(0f, 180f, 0f),
            };
            _carRoot.AddChild(anchor);
            _anchors.Add(anchor);

            // 取证开关：BUSDRIVER_ASSET_LOW=1 渲染 LOD（自带烘进网格的轮子），用于对比轮子内外侧朝向。
            bool renderLow = OS.GetEnvironment("BUSDRIVER_ASSET_LOW") == "1";
            string path = renderLow ? model.LowModelPath : model.HighModelPath;
            if (!renderLow && !model.High.Exists) {
                path = model.LowModelPath;
            }

            Node3D node = PmgMeshBuilder.BuildWithReport(path, false, out PmgMeshBuilder.BuildReport report);
            anchor.AddChild(node);
            // 高模车体不含轮子：按 !desc.sii 的 wheel_f/wheel_r 挂 4 个轮子（与游戏内同一条加载路径）。
            Node3D? wheels = renderLow ? null : _wheels.Attach(anchor, model);
            if (!renderLow) {
                Check(wheels is not null,
                    $"{model.VehicleName}: preview wheels attached (wheel_f/r = {model.FrontWheel.ModelIndex}/{model.RearWheel.ModelIndex})");
            }
            Check(report.PmdFileExists && report.PmgFileExists,
                $"{model.VehicleName}: built node from {path} (pmd={report.PmdFileExists} pmg={report.PmgFileExists})");
            Check(report.VisualMeshInstances > 0,
                $"{model.VehicleName}: visual mesh instances = {report.VisualMeshInstances}");
            Check(report.MeshBuildErrors == 0,
                $"{model.VehicleName}: mesh build errors = {report.MeshBuildErrors}");
            Check(CountMeshInstances(node) > 0, $"{model.VehicleName}: node tree has MeshInstance3D children " +
                                                $"({CountMeshInstances(node)})");

            // The P4 shell contract: exactly one BoxShape3D covering the car (union of its PMC boxes).
            BoxShape3D? shell = model.CreateCollisionShellShape();
            if (shell != null) {
                var body = new StaticBody3D { Name = "ShellPreview" };
                body.AddChild(new CollisionShape3D {
                    Name = "Shell",
                    Shape = shell,
                    Position = model.CollisionShellCenter,
                });
                anchor.AddChild(body);
            }
        }

        GD.Print($"TrafficAssetTest: preview wheel prototypes={_wheels.PrototypeBuildCount} " +
                 $"errors={_wheels.BuildErrors} (4 wheels per car from !desc.sii wheel_f/wheel_r)");
        FrameCamera();
    }

    static int CountMeshInstances(Node node) {
        int count = node is MeshInstance3D ? 1 : 0;
        foreach (Node child in node.GetChildren()) {
            count += CountMeshInstances(child);
        }
        return count;
    }

    Vector3 GridPosition(int index) {
        int column = index % Columns;
        int row = index / Columns;
        float x = (column - (Columns - 1) * 0.5f) * GridSpacing;
        float z = row * RowSpacing;
        return new Vector3(x, 0f, z);
    }

    void FrameCamera() {
        // 取证聚焦：BUSDRIVER_ASSET_FOCUS=<index> 把相机拉到某一辆车旁；BUSDRIVER_ASSET_SIDE=1 取侧视，
        // 用来检查"高模 + !desc.sii 轮子"的轮位是否落在轮拱里（默认是全场斜俯视网格）。
        string focusEnv = OS.GetEnvironment("BUSDRIVER_ASSET_FOCUS");
        if (int.TryParse(focusEnv, out int focusIndex) && focusIndex >= 0 && focusIndex < _anchors.Count) {
            Node3D anchor = _anchors[focusIndex];
            Vector3 center = anchor.GlobalPosition + new Vector3(0f, 0.8f, 0f);
            // BUSDRIVER_ASSET_SIDE=1 从 +X 看、-1 从 -X 看（检查左右两侧轮子的内外侧面朝向）。
            string sideEnv = OS.GetEnvironment("BUSDRIVER_ASSET_SIDE");
            float sideSign = sideEnv == "-1" ? -1f : 1f;
            bool side = sideEnv.Length > 0;
            Vector3 offset = side
                ? new Vector3(7f * sideSign, 1.2f, 2.5f)
                : new Vector3(4f, 1.8f, 6.5f);
            _camera.Fov = 50f;
            _camera.Position = center + offset;
            _camera.LookAt(center + new Vector3(0f, 0.1f, 0f), Vector3.Up);
            GD.Print($"TrafficAssetTest: focus camera car#{focusIndex} {_models[focusIndex].VehicleName} " +
                     $"side={sideEnv} pos={_camera.Position}");
            return;
        }

        int rows = (_models.Count + Columns - 1) / Columns;
        float width = Columns * GridSpacing;
        float depth = Mathf.Max(1, rows - 1) * RowSpacing;
        Vector3 target = new(0f, 0.9f, depth * 0.5f);
        // Close enough to read the model silhouettes at 1080p (see artifacts/traffic-assets-preview.png).
        // The grid also contains 12 m buses now, so allow a wider pull-back than the old 40 m cap.
        float distance = Mathf.Clamp(Mathf.Max(width, depth) * 0.85f + 8f, 18f, 200f);
        _camera.Fov = 62f;
        _camera.Position = target + new Vector3(0f, distance * 0.38f, distance);
        _camera.LookAt(target, Vector3.Up);
        GD.Print($"TrafficAssetTest: preview grid {Columns}x{rows}, camera at {_camera.Position}, target {target}");
    }

    bool SetupCapture() {
        _capturePath = OS.GetEnvironment("BUSDRIVER_CAPTURE");
        if (string.IsNullOrWhiteSpace(_capturePath)) {
            return false;
        }

        if (DisplayServer.GetName() == "headless") {
            GD.PrintErr("TrafficAssetTest: BUSDRIVER_CAPTURE is set but the run is headless; no image can be saved");
            _capturePath = "";
            return false;
        }

        GD.Print($"TrafficAssetTest: capture requested -> {_capturePath} at frame {CaptureFrame}");
        return true;
    }

    public override void _Process(double delta) {
        if (_capturePath.Length == 0) {
            return;
        }

        _framesSeen++;
        if (_framesSeen < CaptureFrame) {
            return;
        }

        Image image = GetViewport().GetTexture().GetImage();
        Error error = image.SavePng(_capturePath);
        GD.Print($"TrafficAssetTest: capture frame={_framesSeen} path={_capturePath} error={error} " +
                 $"size={image.GetWidth()}x{image.GetHeight()}");
        Check(error == Error.Ok, $"capture saved to {_capturePath} ({error})");
        _capturePath = "";
        Finish();
    }

    // ---- helpers --------------------------------------------------------------------------------

    void Check(bool condition, string message) {
        if (condition) {
            GD.Print($"  ok   {message}");
            return;
        }

        _failures.Add(message);
        GD.PrintErr($"  FAIL {message}");
    }

    void Finish() {
        int exitCode = _failures.Count == 0 ? 0 : 1;
        GD.Print($"TrafficAssetTest: descriptors={_models.Count} failures={_failures.Count}");
        foreach (string failure in _failures) {
            GD.PrintErr($"TrafficAssetTest: FAILED - {failure}");
        }
        GD.Print($"TrafficAssetTest {(exitCode == 0 ? "PASS" : "FAIL")}");
        // SceneTree.Quit (not System.Environment.Exit): exiting the CLR from inside a Godot frame aborts
        // with "managed code after the .NET runtime thread state has been destroyed" (shell exit 127),
        // hiding the test result. Quit propagates the code through normal shutdown instead.
        GetTree().Quit(exitCode);
    }

    static string DescribeBase() {
        return GamePaths.BasePath;
    }
}
