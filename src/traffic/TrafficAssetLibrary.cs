using System;
using System.Collections.Generic;
using System.IO;
using BusDriver.Core;
using BusDriver.Core.fs;
using BusDriver.Core.fs.units;
using Godot;

namespace BusDriver.Traffic;

/// <summary>
/// Cross-check: AI traffic car body style. Only used for documentation and conservative physics defaults
/// (mass / inertia); it is not an SII field — see <see cref="TrafficAssetLibrary"/> for what the original
/// data actually carries and what is a project default.
/// </summary>
public enum TrafficVehicleClass {
    Sedan,
    Sports,
    Suv,
    Van,
    LightTruck,
    HeavyTruck,
    Emergency,
    /// <summary>Drivable bus/coach (the <c>/vehicle/driveable</c> models also carry a <c>!desc.sii</c>).</summary>
    Bus,
}

/// <summary>One model file (.pmd/.pmg pair) measured without building a Godot node.</summary>
public sealed class TrafficMeshStats {
    public string Path = "";
    public bool Exists;
    /// <summary>Number of PMG meshes that ended up in the model (all meshes of the LOD).</summary>
    public int MeshCount;
    public int TriangleCount;
    public int VertexCount;
    /// <summary>AABB in <b>render-root/model space</b> (front = -Z, +X = physical right), i.e. the raw PMG
    /// model coordinates. The traffic render root's local -Z is forward and the body node is added without
    /// a model yaw correction, so this AABB is directly comparable with the physics shell box.</summary>
    public Aabb VehicleAabb;

    public bool IsValid => Exists && MeshCount > 0 && TriangleCount > 0 && VehicleAabb.Size.LengthSquared() > 0.01f;

    public Vector3 Size => VehicleAabb.Size;
    public Vector3 Center => VehicleAabb.Position + VehicleAabb.Size * 0.5f;
}

/// <summary>One dynamic collision box of a vehicle (from its <c>.pmc</c>), already mapped to vehicle space.</summary>
public sealed class TrafficCollisionBox {
    public string SourcePath = "";
    public int Index;
    /// <summary>Box centre in render-root/model space (front -Z), matching the rendered body mesh.</summary>
    public Vector3 Center;
    /// <summary>Full box extents in model space (rotation-preserving AABB union uses the same frame).</summary>
    public Vector3 Size;
    /// <summary>Box rotation in radians (Godot Euler XYZ), model space.</summary>
    public Vector3 RotationRadians;

    public BoxShape3D CreateShape() => new() { Size = Size };

    public override string ToString() =>
        $"box[{Index}] c=({Center.X:F2},{Center.Y:F2},{Center.Z:F2}) " +
        $"s=({Size.X:F2},{Size.Y:F2},{Size.Z:F2}) rot=({RotationRadians.X:F2},{RotationRadians.Y:F2},{RotationRadians.Z:F2})";
}

/// <summary>
/// One shared wheel model (<c>/vehicle/wheel/&lt;idx&gt;/wheel.pmd</c>) an AI car refers to via
/// <c>wheel_f</c>/<c>wheel_r</c>. The SII value is an <b>index</b>, so this only tells us which wheel
/// visual to use — not where the axle sits.
/// </summary>
public sealed class TrafficWheelInfo {
    /// <summary>Raw SII value, e.g. <c>"1"</c>, <c>"8r"</c>.</summary>
    public string ModelIndex = "";
    public string ModelPath = "";
    public bool ModelExists;
    /// <summary>Wheel AABB in vehicle space as parsed from the shared wheel PMD (diameter along Y).</summary>
    public Aabb MeshAabb;
    /// <summary>Radius from the wheel model's Y extent; project default 0.33 m when the model is missing.</summary>
    public float Radius = TrafficAssetLibrary.DefaultWheelRadius;

    public override string ToString() =>
        $"idx=\"{ModelIndex}\" path={ModelPath} exists={ModelExists} radius={Radius:F3}";
}

/// <summary>
/// Everything the P4 traffic renderer/physics bridge needs to know about one ambient AI car, plus an
/// explicit record of which fields are authored data and which are project defaults.
/// </summary>
public sealed class TrafficModelInfo {
    /// <summary>Vehicle folder name, e.g. <c>mustang</c>.</summary>
    public string VehicleName = "";
    /// <summary>Descriptor path, e.g. <c>/vehicle/ai/mustang/!desc.sii</c>.</summary>
    public string DescPath = "";
    /// <summary>Root the descriptor came from: <see cref="TrafficAssetLibrary.AiVehicleRoot"/> or
    /// <see cref="TrafficAssetLibrary.DriveableVehicleRoot"/>.</summary>
    public string SourceRoot = TrafficAssetLibrary.AiVehicleRoot;
    /// <summary>True for a drivable bus/coach descriptor from <c>/vehicle/driveable</c>.</summary>
    public bool IsDriveable => SourceRoot == TrafficAssetLibrary.DriveableVehicleRoot;
    /// <summary>SII unit name as authored — always <c>_nameless._</c> for traffic models.</summary>
    public string UnitName = "";

    /// <summary>High-detail model derived by convention (<c>/vehicle/ai/&lt;dir&gt;/&lt;dir&gt;.pmd</c>).</summary>
    public string HighModelPath = "";
    /// <summary>Low-detail model authored in <c>low_model_desc</c> (<c>.../lod.pmd</c>).</summary>
    public string LowModelPath = "";

    public float Speed;
    public int SpeedClass;
    public int AllowedCount;
    public bool HasAllowedCount;

    public TrafficMeshStats High = new();
    public TrafficMeshStats Low = new();

    /// <summary>Dynamic collision boxes from the high-detail PMC (falls back to <c>lod.pmc</c>).</summary>
    public TrafficCollisionBox[] CollisionBoxes = [];
    public string CollisionSourcePath = "";
    public bool CollisionSourceExists;

    public TrafficVehicleClass VehicleClass;
    /// <summary>Mass used by the traffic physics shell. Project default: the base files carry no mass.</summary>
    public float MassKg;
    /// <summary>Principal inertia (kg·m²) about X (pitch), Y (yaw), Z (roll), from a uniform box of the
    /// measured AABB — project default, replaced when a real vehicle tuning source exists.</summary>
    public Vector3 InertiaKgM2;

    public TrafficWheelInfo FrontWheel = new();
    public TrafficWheelInfo RearWheel = new();

    /// <summary>
    /// True when the low/LOD model (<c>lod.pmd</c>) has the wheels baked into its mesh. Measured, not authored:
    /// the high model's lowest vertex sits one wheel-well above the ground plane (0.12–0.45 m on the shipped
    /// cars), so if the low model's lowest vertex drops to (near) the ground plane it contains the wheels.
    /// 18 of the 19 shipped cars are true; <c>mustang</c>'s <c>lod.pmd</c> is a wheel-less low-poly body just
    /// like its high model. The render pool uses this to decide whether the extra wheel nodes stay visible
    /// while the LOD is on screen (otherwise a LOD car would show eight wheels).
    /// </summary>
    public bool LowIncludesWheels;

    /// <summary>
    /// Axle/wheel attachment points in vehicle space. Filled from the **wheel locators inside the PMG**
    /// (the original game's own wheel markers, see <see cref="TrafficAssetLibrary.ReadWheelMarkerPositions"/>)
    /// when the model has them — all 19 shipped cars do. Only falls back to the conservative defaults
    /// (29% of the body length / 82% of the width) when a mod car has no wheel markers.
    /// </summary>
    public Vector3 FrontAxleLeft;
    public Vector3 FrontAxleRight;
    public Vector3 RearAxleLeft;
    public Vector3 RearAxleRight;
    /// <summary>False when the four wheel positions came from the PMG wheel locators; true for the fallback.</summary>
    public bool AxlePositionsAreDefaults = true;
    /// <summary>Wheel locators found in the PMG (4 on every shipped car; 0 when the fallback is used).</summary>
    public int WheelMarkerCount;
    /// <summary>PMD whose PMG supplied the wheel locators (high model, low model as fallback).</summary>
    public string WheelMarkerSourcePath = "";

    /// <summary>Index into <see cref="CollisionBoxes"/> of the largest box — the one P4 uses as the AI
    /// car's physics shell (the remaining boxes are secondary contact volumes), or -1 when no PMC box
    /// was usable and callers must fall back to <see cref="BoundingBox"/>.</summary>
    public int PrimaryCollisionBoxIndex = -1;

    /// <summary>Model AABB in vehicle space (high model, low model as fallback). Public entry point for
    /// the P4 render pool + physics bridge: overall car extents and centre.</summary>
    public Aabb BoundingBox => High.IsValid ? High.VehicleAabb : Low.VehicleAabb;

    /// <summary>Overall car size (X width / Y height / Z length) in metres, vehicle space.</summary>
    public Vector3 BodySize => BoundingBox.Size;

    /// <summary>Primary physical shell box, or null when the car has no usable PMC box.</summary>
    public TrafficCollisionBox? PrimaryCollisionBox =>
        PrimaryCollisionBoxIndex >= 0 && PrimaryCollisionBoxIndex < CollisionBoxes.Length
            ? CollisionBoxes[PrimaryCollisionBoxIndex]
            : null;

    /// <summary>
    /// True when a usable one-box shell exists (<see cref="PrimaryCollisionBox"/>). All 19 shipped cars have PMC
    /// boxes; <see cref="CollisionShellAabb"/> additionally falls back to the model AABB when they would not.
    /// </summary>
    public bool HasCollisionShell => PrimaryCollisionBox != null;

    /// <summary>
    /// Axis-aligned shell AABB in render-root/model space covering <b>every</b> PMC box of the car, or the
    /// model AABB when the car has no usable PMC box. P4 takes one <see cref="BoxShape3D"/> per AI car, so a
    /// multi-box car (e.g. van body + cab, or a car with a hood box) is covered by this union instead of one
    /// segment.
    /// </summary>
    public Aabb CollisionShellAabb { get; internal set; }

    /// <summary>P4 physics-shell centre in model space.</summary>
    public Vector3 CollisionShellCenter => CollisionShellAabb.Position + CollisionShellAabb.Size * 0.5f;

    /// <summary>P4 physics-shell full extents (m).</summary>
    public Vector3 CollisionShellSize => CollisionShellAabb.Size;

    /// <summary>Half extents of <see cref="CollisionShellSize"/>.</summary>
    public Vector3 CollisionShellHalfExtents => CollisionShellAabb.Size * 0.5f;

    /// <summary>Shell is axis aligned (the union AABB absorbs per-box rotations) — always zero.</summary>
    public Vector3 CollisionShellRotationRadians => Vector3.Zero;

    /// <summary>Mass (kg) the P4 physics shell must use (project default, see <see cref="UnknownFields"/>).</summary>
    public float CollisionShellMassKg => MassKg;

    /// <summary>Convenience BoxShape3D for the P4 shell; null when even the AABB fallback is unusable.</summary>
    public BoxShape3D? CreateCollisionShellShape() {
        Vector3 size = CollisionShellSize;
        if (size.X <= 0.05f || size.Y <= 0.05f || size.Z <= 0.05f) {
            return null;
        }
        return new BoxShape3D { Size = size };
    }

    /// <summary>Fields the shipped data does not carry, so callers know what is a default.</summary>
    public readonly List<string> UnknownFields = [];
    /// <summary>Non-fatal parse problems (missing lod, PMC failure, ...).</summary>
    public readonly List<string> Warnings = [];

    /// <summary>High model usable for rendering.</summary>
    public bool HasHighModel => High.IsValid;
    /// <summary>Low model usable for distance rendering.</summary>
    public bool HasLowModel => Low.IsValid;

    public override string ToString() =>
        $"{VehicleName} speed={Speed:F1} class={SpeedClass} mass={MassKg:F0}kg " +
        $"size=({High.Size.X:F2},{High.Size.Y:F2},{High.Size.Z:F2}) tris={High.TriangleCount} " +
        $"coll={CollisionBoxes.Length} axles={(AxlePositionsAreDefaults ? "default" : $"{WheelMarkerCount} PMG markers")}";
}

/// <summary>
/// P4 AI traffic asset library: enumerates the ambient traffic cars under <c>/vehicle/ai/*/!desc.sii</c>
/// <b>and</b> the drivable buses/coaches under <c>/vehicle/driveable/*/!desc.sii</c> through the VFS (the only
/// legal data entry point). Both roots use the same <c>traffic_model</c> SII unit, so a drivable bus that the
/// player can drive is also a valid ambient vehicle. Parses the unit, measures the PMD/PMG geometry without
/// creating Godot nodes, reads the PMC collision box, and fills the physics fields the original data does not
/// have with documented conservative defaults.
///
/// <para><b>Authored by the game</b> (19 AI descriptors + 17 drivable descriptors shipped): low model path,
/// speed, speed class, wheel model indices, optional spawn cap. <b>Wheel/axle positions</b> are authored too,
/// but in the PMG rather than in SII: every wheel is an unnamed locator (see
/// <see cref="ReadWheelMarkerPositions"/>) and the library turns those markers into the four axle points; the
/// conservative "29% length / 82% width" numbers only remain as a fallback for mod vehicles without wheel
/// markers.</para>
///
/// <para><b>Project defaults</b> (recorded in <see cref="TrafficModelInfo.UnknownFields"/>): mass,
/// inertia, wheel radius fallback, and the high model path (derived by convention, since only
/// <c>lod.pmd</c> is named in SII). Defaults are intentionally conservative: a slightly heavier, wider
/// vehicle is safer for the interaction domain than a too-light one that gets shoved through terrain.
/// Bus masses are project defaults too; the base data carries no mass for either root.</para>
/// </summary>
public static class TrafficAssetLibrary {
    /// <summary>VFS root of the ambient traffic vehicles.</summary>
    public const string AiVehicleRoot = "/vehicle/ai";
    /// <summary>VFS root of the drivable (player) vehicles; their <c>!desc.sii</c> is a traffic descriptor too.</summary>
    public const string DriveableVehicleRoot = "/vehicle/driveable";
    /// <summary>Descriptor file name inside every vehicle folder.</summary>
    public const string DescriptorName = "!desc.sii";
    /// <summary>Shared wheel model root; <c>wheel_f</c>/<c>wheel_r</c> index into it.</summary>
    public const string WheelRoot = "/vehicle/wheel";

    /// <summary>Fallback wheel radius (m) when the shared wheel model cannot be read.</summary>
    public const float DefaultWheelRadius = 0.33f;

    /// <summary>Front/rear axle offset as a fraction of the body length (symmetric conservative default).</summary>
    public const float AxleOffsetLengthFraction = 0.29f;

    /// <summary>Track width as a fraction of body width (conservative: leaves a little body overhang).</summary>
    public const float TrackWidthFraction = 0.82f;

    /// <summary>
    /// Project-default mass per shipped vehicle, chosen from the real-world class of the car the model
    /// imitates (sedan/sports/SUV/van/light truck/emergency) or the bus/coach it represents. The base game
    /// data has no mass field, so these are tuning values like the design's "1,500 kg traffic shell"
    /// baseline, not extracted data.
    /// </summary>
    static readonly Dictionary<string, (TrafficVehicleClass Class, float MassKg)> Defaults = new() {
        ["ambulance"] = (TrafficVehicleClass.Emergency, 3500f),
        ["fire_dep"] = (TrafficVehicleClass.Emergency, 8000f),
        ["buick_century"] = (TrafficVehicleClass.Sedan, 1550f),
        ["chevrolet_metro"] = (TrafficVehicleClass.Sedan, 1150f),
        ["chevrolet_monte_carlo"] = (TrafficVehicleClass.Sedan, 1550f),
        ["ford_taurus"] = (TrafficVehicleClass.Sedan, 1500f),
        ["hyundai_accent"] = (TrafficVehicleClass.Sedan, 1250f),
        ["hyundai_sonata"] = (TrafficVehicleClass.Sedan, 1450f),
        ["oldsmobile_alero"] = (TrafficVehicleClass.Sedan, 1400f),
        ["mustang"] = (TrafficVehicleClass.Sports, 1500f),
        ["toyota_supra"] = (TrafficVehicleClass.Sports, 1450f),
        ["chevrolet_blazer"] = (TrafficVehicleClass.Suv, 2000f),
        ["ford_escape"] = (TrafficVehicleClass.Suv, 1700f),
        ["chevrolet_suburban"] = (TrafficVehicleClass.Suv, 2400f),
        ["ford_ranger"] = (TrafficVehicleClass.LightTruck, 1900f),
        ["gmc_10ft"] = (TrafficVehicleClass.LightTruck, 3000f),
        ["chevrolet_venture"] = (TrafficVehicleClass.Van, 1900f),
        ["ford_transit1"] = (TrafficVehicleClass.Van, 2200f),
        ["ford_transit2"] = (TrafficVehicleClass.Van, 2400f),

        // Drivable buses/coaches (/vehicle/driveable/*/!desc.sii). Empty weight class estimates; the
        // drivable SII (e.g. XMQ61271.sii) carries capacity but no mass, so these stay project defaults.
        ["avenue"] = (TrafficVehicleClass.Bus, 11000f),
        ["bydbus"] = (TrafficVehicleClass.Bus, 13500f),
        ["diamond"] = (TrafficVehicleClass.Bus, 11000f),
        ["generic1"] = (TrafficVehicleClass.Bus, 12000f),
        ["gryphon"] = (TrafficVehicleClass.Bus, 12500f),
        ["niva"] = (TrafficVehicleClass.Bus, 9000f),
        ["opalin"] = (TrafficVehicleClass.Bus, 11000f),
        ["remark"] = (TrafficVehicleClass.Bus, 12500f),
        ["safari"] = (TrafficVehicleClass.Bus, 9500f),
        ["schoolbus"] = (TrafficVehicleClass.Bus, 9000f),
        ["shutong"] = (TrafficVehicleClass.Bus, 11500f),
        ["sista"] = (TrafficVehicleClass.Bus, 11500f),
        ["SWB6116"] = (TrafficVehicleClass.Bus, 12500f),
        ["tourmalin"] = (TrafficVehicleClass.Bus, 10000f),
        ["velven"] = (TrafficVehicleClass.Bus, 11500f),
        ["XML6125"] = (TrafficVehicleClass.Bus, 13000f),
        ["XMQ6127"] = (TrafficVehicleClass.Bus, 13000f),
    };

    /// <summary>Fallback mass by speed class for a model a mod adds that is not in <see cref="Defaults"/>.</summary>
    static float FallbackMass(int speedClass) => speedClass switch {
        <= 0 => 1500f,
        1 => 2200f,
        2 => 1800f,
        3 => 1550f,
        _ => 1450f,
    };

    /// <summary>Fallback mass for an unlisted drivable bus (project default, no authored mass exists).</summary>
    const float FallbackBusMassKg = 12000f;

    /// <summary>Descriptor roots scanned by <see cref="LoadAll"/>; both use the <c>traffic_model</c> unit.</summary>
    static readonly string[] VehicleRoots = [AiVehicleRoot, DriveableVehicleRoot];

    /// <summary>
    /// Enumerates and parses every traffic descriptor in the mounted game data — the ambient
    /// <c>/vehicle/ai</c> cars and the drivable <c>/vehicle/driveable</c> buses/coaches, both of which carry a
    /// <c>!desc.sii</c> traffic_model unit. Files are sorted by path so callers get a stable order (the AI
    /// cars sort before the drivable buses, which keeps existing index-based test fixtures stable).
    /// </summary>
    public static List<TrafficModelInfo> LoadAll() {
        var descriptors = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string root in VehicleRoots) {
            foreach (string path in GamePaths.Vfs.EnumerateFiles(root, DescriptorName)) {
                if (string.IsNullOrWhiteSpace(path)) {
                    continue;
                }
                string normalized = GamePaths.NormalizeRelativePath(path);
                if (seen.Add(normalized)) {
                    descriptors.Add(normalized);
                }
            }
        }

        if (descriptors.Count == 0) {
            throw new InvalidOperationException(
                $"TrafficAssetLibrary: no '{DescriptorName}' under {AiVehicleRoot} or {DriveableVehicleRoot} " +
                "in the mounted game data (is base/ mounted? see GamePaths.MountGameData)");
        }

        descriptors.Sort(StringComparer.OrdinalIgnoreCase);
        var result = new List<TrafficModelInfo>(descriptors.Count);
        foreach (string descriptorPath in descriptors) {
            result.Add(Load(descriptorPath));
        }

        return result;
    }

    /// <summary>Parses a single <c>!desc.sii</c> from either vehicle root (accepts a folder path too:
    /// <c>/vehicle/ai/mustang</c> or <c>/vehicle/driveable/remark</c>).</summary>
    public static TrafficModelInfo Load(string descriptorPath) {
        string path = GamePaths.NormalizeRelativePath(descriptorPath);
        if (!path.EndsWith(DescriptorName, StringComparison.OrdinalIgnoreCase)) {
            path = $"{path.TrimEnd('/')}/{DescriptorName}";
        }

        var info = new TrafficModelInfo { DescPath = path };
        // Both roots ship the same traffic_model unit; remember where it came from for tests, mass defaults
        // and diagnostics (a drivable bus is an ambient vehicle too). NormalizeRelativePath strips the
        // leading slash, so compare against the slash-less prefix.
        string driveablePrefix = DriveableVehicleRoot.TrimStart('/') + "/";
        info.SourceRoot = path.StartsWith(driveablePrefix, StringComparison.OrdinalIgnoreCase)
            ? DriveableVehicleRoot
            : AiVehicleRoot;
        string directory = path[..path.LastIndexOf('/')];
        info.VehicleName = directory[(directory.LastIndexOf('/') + 1)..];

        if (!GamePaths.Vfs.Exists(path)) {
            throw new FileNotFoundException($"TrafficAssetLibrary: descriptor not found: {path}");
        }

        var document = new SiiNunit(path); // CoreUnitFactory → TrafficModelUnit
        TrafficModelUnit? unit = null;
        foreach (var pair in document.unitMap) {
            if (pair.Value is TrafficModelUnit modelUnit) {
                unit = modelUnit;
                info.UnitName = pair.Key;
                break;
            }
        }

        if (unit == null) {
            throw new InvalidDataException($"TrafficAssetLibrary: no traffic_model unit in {path}");
        }

        FillAuthoredFields(info, unit, directory);
        FillModelData(info, directory);
        FillPhysicsDefaults(info);
        FillWheelMarkers(info);
        info.LowIncludesWheels = ComputeLowIncludesWheels(info);

        info.UnknownFields.Add("mass and inertia (not in base data; project defaults)");
        info.UnknownFields.Add("high model path (derived: <dir>/<dir>.pmd; SII names only lod.pmd)");
        return info;
    }

    static void FillAuthoredFields(TrafficModelInfo info, TrafficModelUnit unit, string directory) {
        info.Speed = unit.Speed;
        info.SpeedClass = unit.SpeedClass;
        info.AllowedCount = unit.AllowedCount;
        info.HasAllowedCount = unit.HasAllowedCount;

        info.LowModelPath = string.IsNullOrEmpty(unit.LowModelDescriptor)
            ? $"{directory}/lod.pmd"
            : unit.LowModelDescriptor;
        info.HighModelPath = $"{directory}/{info.VehicleName}.pmd";
        if (string.IsNullOrEmpty(unit.LowModelDescriptor)) {
            info.Warnings.Add("low_model_desc missing; assumed <dir>/lod.pmd");
        }

        info.FrontWheel = MakeWheel(unit.WheelFrontModel);
        info.RearWheel = MakeWheel(unit.WheelRearModel);
        if (string.IsNullOrEmpty(info.FrontWheel.ModelIndex)) {
            info.Warnings.Add("wheel_f missing; front wheel model unknown");
        }
        if (string.IsNullOrEmpty(info.RearWheel.ModelIndex)) {
            info.Warnings.Add("wheel_r missing; rear wheel model unknown");
        }
    }

    static TrafficWheelInfo MakeWheel(string modelIndex) {
        var wheel = new TrafficWheelInfo { ModelIndex = modelIndex };
        if (string.IsNullOrEmpty(modelIndex)) {
            return wheel;
        }

        wheel.ModelPath = $"{WheelRoot}/{modelIndex}/wheel.pmd";
        wheel.ModelExists = GamePaths.Vfs.Exists(wheel.ModelPath);
        if (!wheel.ModelExists) {
            return wheel;
        }

        try {
            var stats = ReadMeshStats(wheel.ModelPath);
            wheel.MeshAabb = stats.VehicleAabb;
            float diameter = Mathf.Abs(stats.VehicleAabb.Size.Y);
            if (diameter > 0.1f) {
                wheel.Radius = diameter * 0.5f;
            }
        } catch (Exception e) {
            wheel.ModelExists = false;
            GD.PushWarning($"TrafficAssetLibrary: wheel model {wheel.ModelPath} failed to parse: {e.Message}");
        }

        return wheel;
    }

    static void FillModelData(TrafficModelInfo info, string directory) {
        info.High = ReadMeshStats(info.HighModelPath);
        if (!info.High.Exists) {
            info.Warnings.Add($"high model missing: {info.HighModelPath}");
        }

        info.Low = ReadMeshStats(info.LowModelPath);
        if (!info.Low.Exists) {
            info.Warnings.Add($"low model missing: {info.LowModelPath}");
        }

        // Prefer the high-detail PMC: its box is what the collision shape should match.
        string highPmc = $"{directory}/{info.VehicleName}.pmc";
        string lowPmc = $"{directory}/lod.pmc";
        if (GamePaths.Vfs.Exists(highPmc)) {
            info.CollisionSourcePath = highPmc;
        } else if (GamePaths.Vfs.Exists(lowPmc)) {
            info.CollisionSourcePath = lowPmc;
        }

        info.CollisionSourceExists = info.CollisionSourcePath.Length > 0;
        if (!info.CollisionSourceExists) {
            info.Warnings.Add("no .pmc collision box; fallback to model AABB");
            info.CollisionShellAabb = info.BoundingBox;
            return;
        }

        try {
            var pmc = new PmcFile(info.CollisionSourcePath);
            var boxes = new List<TrafficCollisionBox>(pmc.Collisions.Length);
            for (int i = 0; i < pmc.Collisions.Length; i++) {
                PmcFile.PmcBlock block = pmc.Collisions[i];
                if (!block.IsValid) {
                    continue;
                }

                // PMD/PMG model space is already the render-root space (front -Z): the traffic renderer adds
                // the body without a Y-π correction, so do NOT mirror X/Z here. The old Y-π negation moved
                // the measured centre 180° away from the mesh and the collision shell.
                var box = new TrafficCollisionBox {
                    SourcePath = info.CollisionSourcePath,
                    Index = i,
                    Center = new Vector3(block.Center.x, block.Center.y, block.Center.z),
                    Size = new Vector3(block.Size.x, block.Size.y, block.Size.z),
                    RotationRadians = Vector3.Zero,
                };
                if (block.Rotation.w != 0f || block.Rotation.x != 0f || block.Rotation.y != 0f || block.Rotation.z != 0f) {
                    var quaternion = new Quaternion(block.Rotation.x, block.Rotation.y, block.Rotation.z, block.Rotation.w);
                    box.RotationRadians = new Basis(quaternion).GetEuler();
                }

                boxes.Add(box);
            }

            info.CollisionBoxes = boxes.ToArray();
            if (info.CollisionBoxes.Length == 0) {
                info.Warnings.Add($"PMC {info.CollisionSourcePath} has no valid box; fallback to model AABB");
                info.CollisionShellAabb = info.BoundingBox;
            } else {
                info.PrimaryCollisionBoxIndex = FindLargestBox(info.CollisionBoxes);
                info.CollisionShellAabb = UnionCollisionBoxes(info.CollisionBoxes);
            }
        } catch (Exception e) {
            info.Warnings.Add($"PMC parse failed ({e.Message}); fallback to model AABB");
        }
    }

    /// <summary>Index of the largest-volume collision box (the P4 physics shell).</summary>
    static int FindLargestBox(TrafficCollisionBox[] boxes) {
        int best = 0;
        float bestVolume = -1f;
        for (int i = 0; i < boxes.Length; i++) {
            Vector3 size = boxes[i].Size;
            float volume = Mathf.Abs(size.X * size.Y * size.Z);
            if (volume > bestVolume) {
                bestVolume = volume;
                best = i;
            }
        }
        return best;
    }

    /// <summary>
    /// Axis-aligned union of the car's oriented PMC boxes in vehicle space. A single <see cref="BoxShape3D"/>
    /// must cover the whole car, so rotated/segmented boxes are folded into one AABB.
    /// </summary>
    static Aabb UnionCollisionBoxes(TrafficCollisionBox[] boxes) {
        float minX = float.MaxValue, minY = float.MaxValue, minZ = float.MaxValue;
        float maxX = float.MinValue, maxY = float.MinValue, maxZ = float.MinValue;

        foreach (TrafficCollisionBox box in boxes) {
            Basis basis = box.RotationRadians.LengthSquared() > 1e-8f
                ? new Basis(Quaternion.FromEuler(box.RotationRadians))
                : Basis.Identity;
            Vector3 half = box.Size * 0.5f;
            for (int sx = -1; sx <= 1; sx += 2) {
                for (int sy = -1; sy <= 1; sy += 2) {
                    for (int sz = -1; sz <= 1; sz += 2) {
                        Vector3 corner = box.Center + basis * new Vector3(half.X * sx, half.Y * sy, half.Z * sz);
                        if (corner.X < minX) { minX = corner.X; }
                        if (corner.Y < minY) { minY = corner.Y; }
                        if (corner.Z < minZ) { minZ = corner.Z; }
                        if (corner.X > maxX) { maxX = corner.X; }
                        if (corner.Y > maxY) { maxY = corner.Y; }
                        if (corner.Z > maxZ) { maxZ = corner.Z; }
                    }
                }
            }
        }

        return new Aabb(new Vector3(minX, minY, minZ), new Vector3(maxX - minX, maxY - minY, maxZ - minZ));
    }

    /// <summary>
    /// Detects whether the low model carries baked wheels: its lowest vertex must reach the ground plane
    /// instead of stopping at the high model's wheel-well height. The tolerance (5 cm) is well below the
    /// 0.12–0.45 m well height of the shipped cars and well above the sub-millimetre wobble between the
    /// high and low body shells (mustang: 4 mm difference, no baked wheels).
    /// </summary>
    static bool ComputeLowIncludesWheels(TrafficModelInfo info) {
        if (!info.High.IsValid || !info.Low.IsValid) {
            return false;
        }
        float highBottom = info.High.VehicleAabb.Position.Y;
        float lowBottom = info.Low.VehicleAabb.Position.Y;
        return lowBottom <= highBottom - 0.05f;
    }

    /// <summary>
    /// Fills the four AI-traffic axle positions from the wheel **locators** inside the PMG — the original
    /// game's own wheel markers. AI cars use anonymous locators whose rotation is the wheel frame (two ±0.707
    /// components on the X/Z diagonal, no Y/W part); drivable buses name theirs (<c>wheel_f_0</c>,
    /// <c>wheel_r_1</c>, …) and may carry six markers on a 3-axle bus. Model space is the SCS one
    /// (front = -Z), so the vehicle-space position is (-x, y, -z). The front pair and the rear-most pair are
    /// used by the four-wheel AI visual; the hub height is set to the shared wheel model radius so the tyre
    /// bottom is on the ground. Only when a mod vehicle has no usable wheel markers do the conservative
    /// <see cref="FillPhysicsDefaults"/> positions survive.
    /// </summary>
    static void FillWheelMarkers(TrafficModelInfo info) {
        foreach (string path in new[] { info.HighModelPath, info.LowModelPath }) {
            List<Vector3> markers = ReadWheelMarkerPositions(path, info.IsDriveable);
            // Drivable 3-axle buses carry six wheel locators (front + rear + tag); the AI traffic visual
            // mounts the front and rear-most pairs, so any even count >= 4 is enough. A single marker list
            // with an odd count is a parse/signature mismatch and keeps the conservative fallback.
            if (markers.Count < 4 || (markers.Count & 1) != 0) {
                continue;
            }
            var vehicle = new List<Vector3>(markers.Count);
            foreach (Vector3 marker in markers) {
                vehicle.Add(new Vector3(-marker.X, marker.Y, -marker.Z)); // Y-π model→vehicle yaw
            }
            vehicle.Sort((a, b) => b.Z.CompareTo(a.Z)); // front pair first (model front = -Z)
            Vector3 frontA = vehicle[0], frontB = vehicle[1];
            Vector3 rearA = vehicle[^2], rearB = vehicle[^1];
            float frontRadius = info.FrontWheel.ModelExists ? info.FrontWheel.Radius : DefaultWheelRadius;
            float rearRadius = info.RearWheel.ModelExists ? info.RearWheel.Radius : DefaultWheelRadius;
            // The authored locator height is the uncompressed drivable suspension mount. AI traffic has no
            // suspension, so place each hub at the wheel radius: the tyre bottom then sits on the road
            // instead of floating (mount > radius) or sinking (mount < radius). AI cars already have
            // markerY == radius, so this is a no-op for them.
            frontA.Y = frontRadius;
            frontB.Y = frontRadius;
            rearA.Y = rearRadius;
            rearB.Y = rearRadius;
            // Vehicle space: +Z front, -X is physical right; "Left" keeps the AxlePreset naming (L at -X).
            info.FrontAxleLeft = frontA.X <= frontB.X ? frontA : frontB;
            info.FrontAxleRight = frontA.X <= frontB.X ? frontB : frontA;
            info.RearAxleLeft = rearA.X <= rearB.X ? rearA : rearB;
            info.RearAxleRight = rearA.X <= rearB.X ? rearB : rearA;
            info.AxlePositionsAreDefaults = false;
            info.WheelMarkerCount = markers.Count;
            info.WheelMarkerSourcePath = path;
            return;
        }
        info.Warnings.Add("no usable wheel locators in the PMG; using default axle positions");
    }

    /// <summary>
    /// Wheel locator positions (model space) of a PMD/PMG pair; empty when the file is missing.
    /// </summary>
    /// <param name="relaxedDriveableStyle">
    /// Drivable buses name their wheel locators (<c>wheel_f_0</c>, <c>wheel_r_1</c>, …) and use a different
    /// marker rotation from the anonymous AI-car wheels, so include named <c>wheel_*</c> locators and accept
    /// anonymous ones by their plausible wheel position. AI cars keep the strict anonymous rotation signature
    /// (which also filters the ambulance's rear-door markers).
    /// </param>
    public static List<Vector3> ReadWheelMarkerPositions(string pmdPath, bool relaxedDriveableStyle = false) {
        var result = new List<Vector3>(4);
        if (string.IsNullOrEmpty(pmdPath) || !GamePaths.Vfs.Exists(pmdPath)) {
            return result;
        }
        try {
            PmgFile? pmg = new PmdFile(pmdPath).pmgFile;
            if (pmg?.locators == null) {
                return result;
            }
            foreach (PmgFile.Locator locator in pmg.locators) {
                bool isWheel = relaxedDriveableStyle
                    ? IsNamedWheelLocator(locator) || IsPlausibleWheelPosition(locator)
                    : IsWheelLocator(locator);
                if (isWheel) {
                    result.Add(new Vector3(locator.position.x, locator.position.y, locator.position.z));
                }
            }
        } catch (Exception e) {
            GD.PushWarning($"TrafficAssetLibrary: wheel locators of {pmdPath} failed to parse: {e.Message}");
        }
        return result;
    }

    /// <summary>Drivable wheel locators are named <c>wheel_*</c> (e.g. <c>wheel_f_0</c>, <c>wheel_r_2</c>).</summary>
    static bool IsNamedWheelLocator(PmgFile.Locator locator) =>
        !string.IsNullOrEmpty(locator.Name)
        && locator.Name.StartsWith("wheel_", StringComparison.OrdinalIgnoreCase);

    /// <summary>Plausible wheel position, regardless of the marker rotation (drivable models).</summary>
    static bool IsPlausibleWheelPosition(PmgFile.Locator locator) =>
        string.IsNullOrEmpty(locator.Name)
        && locator.position.y is > 0.05f and < 1.5f
        && Mathf.Abs(locator.position.x) is > 0.1f and < 2.5f
        && Mathf.Abs(locator.position.z) is > 0.3f and < 8f;

    /// <summary>
    /// Wheel-marker signature: an unnamed locator (no name-block entry) whose rotation is the wheel frame
    /// (two ~0.707 components on the X/Z diagonal, no Y/W part) at a plausible wheel height and lateral
    /// offset. Named locators are lights/smoke/flares; the only other unnamed locators in the shipped data
    /// are the ambulance's rear-door markers, whose rotation is (0, 0, 1, 0).
    /// </summary>
    static bool IsWheelLocator(PmgFile.Locator locator) {
        if (!string.IsNullOrEmpty(locator.Name)) {
            return false;
        }
        float ax = Mathf.Abs(locator.rotation.x);
        float ay = Mathf.Abs(locator.rotation.y);
        float az = Mathf.Abs(locator.rotation.z);
        float aw = Mathf.Abs(locator.rotation.w);
        if (!(ax is > 0.6f and < 0.8f && az is > 0.6f and < 0.8f && ay < 0.05f && aw < 0.05f)) {
            return false;
        }
        return locator.position.y is > 0.05f and < 1.5f
               && Mathf.Abs(locator.position.x) is > 0.1f and < 2.5f
               && Mathf.Abs(locator.position.z) is > 0.3f and < 8f;
    }

    /// <summary>Fills mass/inertia/axle defaults from the measured high model (low model as fallback).</summary>
    static void FillPhysicsDefaults(TrafficModelInfo info) {
        Vector3 size = info.High.Size;
        if (size.LengthSquared() < 0.01f) {
            size = info.Low.Size;
        }

        if (Defaults.TryGetValue(info.VehicleName, out var entry)) {
            info.VehicleClass = entry.Class;
            info.MassKg = entry.MassKg;
        } else if (info.IsDriveable) {
            // A mod bus descriptor with no entry: keep the bus class and a conservative empty-weight
            // default instead of the 1.4–2.2 t car table (a 12 m bus at car mass would be shoved through
            // traffic on the first touch).
            info.VehicleClass = TrafficVehicleClass.Bus;
            info.MassKg = FallbackBusMassKg;
            info.Warnings.Add($"mass default for unknown drivable '{info.VehicleName}' = {FallbackBusMassKg:F0} kg");
        } else {
            info.VehicleClass = TrafficVehicleClass.Sedan;
            info.MassKg = FallbackMass(info.SpeedClass);
            info.Warnings.Add($"mass default for unknown model '{info.VehicleName}' from speed_class={info.SpeedClass}");
        }

        float length = Mathf.Abs(size.Z);
        float width = Mathf.Abs(size.X);
        float height = Mathf.Abs(size.Y);
        if (length < 0.5f) {
            length = 4.5f;
            width = 1.8f;
            height = 1.5f;
            info.Warnings.Add("model AABB unusable; axle/inertia defaults assume a 4.5×1.8×1.5 m car");
        }

        // Uniform box inertia about the vehicle axes (X pitch, Y yaw, Z roll).
        float mass = info.MassKg;
        info.InertiaKgM2 = new Vector3(
            mass * (height * height + length * length) / 12f,
            mass * (width * width + length * length) / 12f,
            mass * (width * width + height * height) / 12f);

        float radius = info.FrontWheel.ModelExists ? info.FrontWheel.Radius : DefaultWheelRadius;
        if (!info.FrontWheel.ModelExists) {
            info.FrontWheel.Radius = radius;
        }
        if (!info.RearWheel.ModelExists) {
            info.RearWheel.Radius = radius;
        }

        // 模型原点落在接地平面：车体 PMG 不含轮子（轮子是 /vehicle/wheel/<idx> 的独立模型），
        // 车身最低顶点比原点高出一个"轮腔"（实测 0.12–0.37 m）。
        // 下面是**兜底**轮位：仅当模型里没有 wheel locator（mod 车）时使用；有标记点时
        // FillWheelMarkers 会用 PMG 内标记点的位置覆盖（19 款自带车都有）。
        Vector3 center = info.High.IsValid ? info.High.Center : Vector3.Zero;
        float halfTrack = width * TrackWidthFraction * 0.5f;
        float axleOffset = length * AxleOffsetLengthFraction;
        float groundY = radius;
        // Fallback axle positions are in vehicle space (+Z front), which the "Wheels" holder maps back to
        // render-root space with its Y-180° rotation. The model centre is -Z-front, so negate Z here.
        float frontZ = -center.Z + axleOffset;
        float rearZ = -center.Z - axleOffset;
        info.FrontAxleLeft = new Vector3(-halfTrack, groundY, frontZ);
        info.FrontAxleRight = new Vector3(halfTrack, groundY, frontZ);
        info.RearAxleLeft = new Vector3(-halfTrack, groundY, rearZ);
        info.RearAxleRight = new Vector3(halfTrack, groundY, rearZ);

        if (info.CollisionShellAabb.Size.LengthSquared() < 0.01f && info.BoundingBox.Size.LengthSquared() > 0.01f) {
            info.CollisionShellAabb = info.BoundingBox;
        }
    }

    /// <summary>
    /// Measures a PMD/PMG pair without creating nodes. Vertices are returned in vehicle space
    /// (X/Z negated, matching the Y-π model correction the loaders apply).
    /// </summary>
    public static TrafficMeshStats ReadMeshStats(string pmdPath) {
        var stats = new TrafficMeshStats { Path = pmdPath };
        if (string.IsNullOrEmpty(pmdPath) || !GamePaths.Vfs.Exists(pmdPath)) {
            return stats;
        }

        stats.Exists = true;
        try {
            var pmd = new PmdFile(pmdPath);
            PmgFile pmg = pmd.pmgFile;
            if (pmg?.meshes == null) {
                return stats;
            }

            float minX = float.MaxValue, minY = float.MaxValue, minZ = float.MaxValue;
            float maxX = float.MinValue, maxY = float.MinValue, maxZ = float.MinValue;
            bool anyVertex = false;

            foreach (PmgFile.Mesh mesh in pmg.meshes) {
                if (mesh == null) {
                    continue;
                }

                stats.MeshCount++;
                stats.TriangleCount += (int)mesh.triangleCount;
                stats.VertexCount += (int)mesh.vertsCount;
                if (mesh.vertex == null) {
                    continue;
                }

                foreach (Vec3 vertex in mesh.vertex) {
                    anyVertex = true;
                    if (vertex.x < minX) { minX = vertex.x; }
                    if (vertex.y < minY) { minY = vertex.y; }
                    if (vertex.z < minZ) { minZ = vertex.z; }
                    if (vertex.x > maxX) { maxX = vertex.x; }
                    if (vertex.y > maxY) { maxY = vertex.y; }
                    if (vertex.z > maxZ) { maxZ = vertex.z; }
                }
            }

            if (anyVertex) {
                stats.VehicleAabb = new Aabb(
                    new Vector3(minX, minY, minZ),
                    new Vector3(maxX - minX, maxY - minY, maxZ - minZ));
            }
        } catch (Exception e) {
            stats.Exists = false;
            GD.PushWarning($"TrafficAssetLibrary: model {pmdPath} failed to parse: {e.Message}");
        }

        return stats;
    }

    /// <summary>One-line-per-model table for logs (speed class, size, triangles, mass, collision boxes).</summary>
    public static string Describe(IReadOnlyList<TrafficModelInfo> models) {
        var builder = new System.Text.StringBuilder();
        foreach (TrafficModelInfo model in models) {
            builder.Append("  ").AppendLine(model.ToString());
        }
        return builder.ToString();
    }
}
