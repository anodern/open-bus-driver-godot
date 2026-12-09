using System;
using System.Collections.Generic;
using Godot;

namespace BusDriver.Traffic;

/// <summary>
/// Builds the four shared wheel visuals of an AI car (<c>/vehicle/wheel/&lt;idx&gt;/wheel.pmd</c>, where the
/// index comes from <c>wheel_f</c>/<c>wheel_r</c> in <c>!desc.sii</c>) and attaches them to a rendered car.
///
/// <para><b>Why wheels must be loaded at all</b>: the high-detail car model (<c>&lt;name&gt;.pmd</c>) carries
/// no wheel geometry — its lowest vertex sits 0.12–0.45 m above the ground plane, i.e. the wheel wells are
/// empty. The low/LOD model (<c>lod.pmd</c>) has the wheels baked in for 18 of the 19 shipped cars (measured
/// in <see cref="TrafficAssetLibrary"/>: its lowest vertex drops to the ground plane), so the extra wheels
/// must only be shown while the high model is on screen — see <see cref="TrafficModelInfo.LowIncludesWheels"/>.</para>
///
/// <para><b>Prototypes</b> are built once per (wheel model path, side) and duplicated per car, so all cars
/// share the wheel Mesh resources. The prototype itself is hidden; but <see cref="Node.Duplicate"/> copies
/// <c>Visible</c>, so every duplicate is explicitly made visible. (Before 2026-10-25 the duplicates inherited
/// <c>Visible = false</c>, which made every AI car render wheel-less while the node counters still looked
/// healthy.)</para>
///
/// <para><b>Frames and inner/outer faces</b>: the asset library gives axle positions in vehicle space
/// (+Z front, +Y up, -X physical right). <see cref="Attach"/> inserts a holder rotated 180° about Y so its
/// children land in the render root's space (root -Z = forward, +X = physical right); without that rotation
/// the front wheels end up at the tail. The shared wheel model's rim/outer face points <b>+X in model
/// space</b> (verified against the LOD model, whose baked wheels show the rim outwards), and the holder
/// already flips X — so the wheel that lands on the root +X (physical right) side is the one that needs an
/// extra 180° yaw to keep the rim outwards. Getting this wrong shows the axle/hub side outwards on both
/// sides (user-reported 2026-10-25); the integration test asserts every wheel's world +X axis points away
/// from the car.</para>
/// </summary>
public sealed class TrafficWheelVisuals {
    /// <summary>One wheel node attached to a car, with the radius the asset library measured.</summary>
    public readonly record struct MountedWheel(Node3D Node, float Radius, bool IsLeft, bool IsFront,
        Quaternion BaseRotation);

    private readonly Node _prototypeOwner;
    private readonly Dictionary<string, Node3D> _prototypes = new(StringComparer.Ordinal);
    private readonly HashSet<string> _failures = new(StringComparer.Ordinal);

    /// <summary>Wheel PMD prototypes built (cache misses, per wheel model + side).</summary>
    public int PrototypeBuildCount { get; private set; }
    /// <summary>Wheel models that could not be built (visual only: the car still renders without that wheel).</summary>
    public int BuildErrors { get; private set; }

    public TrafficWheelVisuals(Node prototypeOwner) {
        _prototypeOwner = prototypeOwner;
    }

    /// <summary>True when the <c>!desc.sii</c> wheel models resolved to real files (wheels can be attached).</summary>
    public static bool CanAttach(TrafficModelInfo asset) =>
        asset.FrontWheel.ModelExists && asset.RearWheel.ModelExists;

    /// <summary>
    /// Builds (or reuses) the four wheel visuals under <paramref name="carRoot"/>. Returns the holder node
    /// (rotate/toggle it as a whole) or <c>null</c> when the car's wheel models are missing.
    /// </summary>
    public Node3D? Attach(Node3D carRoot, TrafficModelInfo asset, List<MountedWheel>? mounted = null) {
        if (!CanAttach(asset)) {
            return null;
        }
        var holder = new Node3D {
            Name = "Wheels",
            // Vehicle space (+Z front) → render-root space (-Z forward): (x, z) flip.
            RotationDegrees = new Vector3(0f, 180f, 0f),
        };
        carRoot.AddChild(holder);
        AddWheel(holder, asset.FrontWheel, asset.FrontAxleLeft, isLeft: true, isFront: true, mounted);
        AddWheel(holder, asset.FrontWheel, asset.FrontAxleRight, isLeft: false, isFront: true, mounted);
        AddWheel(holder, asset.RearWheel, asset.RearAxleLeft, isLeft: true, isFront: false, mounted);
        AddWheel(holder, asset.RearWheel, asset.RearAxleRight, isLeft: false, isFront: false, mounted);
        return holder;
    }

    public void Clear() {
        foreach (Node3D prototype in _prototypes.Values) {
            prototype.QueueFree();
        }
        _prototypes.Clear();
        _failures.Clear();
    }

    private void AddWheel(Node3D holder, TrafficWheelInfo wheel, Vector3 axlePosition, bool isLeft, bool isFront,
        List<MountedWheel>? mounted) {
        Node3D? prototype = GetPrototype(wheel.ModelPath, isLeft);
        if (prototype is null) {
            return;
        }
        var node = (Node3D)prototype.Duplicate();
        node.Name = isFront ? (isLeft ? "Wheel_FL" : "Wheel_FR") : (isLeft ? "Wheel_RL" : "Wheel_RR");
        // The prototype is hidden; Duplicate() copies Visible, so re-enable it explicitly.
        node.Visible = true;
        // Axle positions are vehicle space; the holder's Y-180° rotation moves them into root space.
        node.Position = axlePosition;
        holder.AddChild(node);
        // BaseRotation is the side mirror (0° or Y-180°) the duplicate inherited; spinning composes on top
        // of it (see TrafficRenderPool.UpdateWheelSpin) instead of overwriting it.
        mounted?.Add(new MountedWheel(node, wheel.Radius, isLeft, isFront, node.Quaternion));
    }

    private Node3D? GetPrototype(string modelPath, bool isLeft) {
        if (string.IsNullOrWhiteSpace(modelPath)) {
            return null;
        }
        string key = isLeft ? modelPath + "|L" : modelPath + "|R";
        if (_prototypes.TryGetValue(key, out Node3D? cached)) {
            return cached;
        }
        if (_failures.Contains(key)) {
            return null;
        }
        try {
            Node3D prototype = PmgMeshBuilder.BuildWithReport(modelPath, false, out PmgMeshBuilder.BuildReport report, 0, false);
            if (prototype is null || report.VisualMeshInstances == 0) {
                _failures.Add(key);
                BuildErrors++;
                return null;
            }
            // The shared wheel model's rim/outer face points +X in model space (verified against the LOD
            // model, whose baked wheels show the rim outwards). The "Wheels" holder already turns the car
            // 180° about Y (vehicle space -> render-root space, which flips X), so the wheel that ends up
            // on the root +X (physical right) side needs its own 180° yaw to put the rim outwards — that is
            // the `isLeft` entry of the asset table (AxlePreset naming: "Left" sits at vehicle -X).
            if (isLeft) {
                prototype.RotationDegrees = new Vector3(0f, 180f, 0f);
            }
            prototype.Name = key;
            prototype.Visible = false;
            _prototypeOwner.AddChild(prototype);
            // Dynamic traffic wheels must not contribute SDFGI: mark the built prototype exactly once
            // (duplicates inherit the disabled GI mode with the rest of the node state).
            DynamicGi.MarkDisabled(prototype);
            _prototypes[key] = prototype;
            PrototypeBuildCount++;
            return prototype;
        } catch (Exception e) {
            _failures.Add(key);
            BuildErrors++;
            GD.PushWarning($"TrafficWheelVisuals: wheel build failed {modelPath}: {e.Message}");
            return null;
        }
    }
}
