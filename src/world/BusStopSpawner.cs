using System;
using System.Collections.Generic;
using BusDriver;
using BusDriver.Core;
using BusDriver.Core.fs;
using Godot;

namespace BusDriver.World;

/// <summary>Instantiates bus stop meshes and collision from bus_stop.def.</summary>
public static class BusStopSpawner {
    static readonly Dictionary<string, Node3D> Templates = new();
    static readonly Dictionary<string, Vector3> ShelterCenterCache = new();

    /// <summary>
    /// Local-space XZ centre of the shelter model's vertex bounds. Model origins are not centred
    /// (e.g. bus_stop_03a spans x -8.6..1.6), so a fixed offset leaves the crowd at one end of the
    /// canopy or outside it. Cached per PMD path; geometry is shared by all instantiations.
    /// </summary>
    static bool TryGetShelterCenter(string pmdPath, out Vector3 center) {
        center = Vector3.Zero;
        if (string.IsNullOrWhiteSpace(pmdPath)) {
            return false;
        }

        if (ShelterCenterCache.TryGetValue(pmdPath, out center)) {
            return true;
        }

        try {
            var pmg = new PmgFile(pmdPath);
            float minX = float.PositiveInfinity, minZ = float.PositiveInfinity;
            float maxX = float.NegativeInfinity, maxZ = float.NegativeInfinity;
            bool any = false;
            foreach (var mesh in pmg.meshes) {
                if (mesh?.vertex == null) {
                    continue;
                }

                foreach (var vertex in mesh.vertex) {
                    any = true;
                    minX = Mathf.Min(minX, vertex.x);
                    maxX = Mathf.Max(maxX, vertex.x);
                    minZ = Mathf.Min(minZ, vertex.z);
                    maxZ = Mathf.Max(maxZ, vertex.z);
                }
            }

            if (!any) {
                return false;
            }

            center = new Vector3((minX + maxX) * 0.5f, 0f, (minZ + maxZ) * 0.5f);
            ShelterCenterCache[pmdPath] = center;
            return true;
        } catch (Exception ex) {
            CoreLog.Warn($"BusStopSpawner: failed to read shelter bounds '{pmdPath}': {ex.Message}");
            return false;
        }
    }

    public static void AttachTo(Node3D root, ushort stopNum, uint originIndex) {
        root.SetMeta(StopNumMeta, stopNum);
        root.SetMeta(StopOriginMeta, (int)originIndex);

        var entry = BusStopDefLoader.GetModel(stopNum);
        if (entry == null || entry.IsInvisibleMarker) {
            return;
        }

        // Defs without an inactive plate ("NOPLATE-*", the invisible route markers) spawn with no
        // plate at all; the route scene attaches the active orange plate only while the stop is the
        // current target.
        if (!string.IsNullOrWhiteSpace(entry.ResolvePlatePmdPath(active: false))) {
            AttachPlate(root, entry, active: false);
        }

        if (!entry.HasModel) {
            return;
        }

        // Offset is along bus-stop local +Z (def "model offset"); negate to keep distance but place on road-right.
        var modelAnchor = new Node3D {
            Name = "model_anchor",
            Position = new Vector3(0f, 0f, -entry.ModelOffset),
        };
        root.AddChild(modelAnchor);

        bool usePmcCollision = entry.HasCollisionPmc;
        // The map spawner has no route context, so every stop starts with the original's gray
        // ("inactive") look; the route scene switches stops used by the current route to "active".
        if (TryAttachMesh(modelAnchor, entry.ModelPmdPath, lookIndex: ResolveLookIndex(entry.ModelPmdPath, active: false),
                includeCollision: !usePmcCollision, $"shelter_{originIndex}", out var modelInstance)) {
            modelAnchor.SetMeta(StopLookActiveMeta, false);
            if (!usePmcCollision) {
                ApplyStaticPropCollisionLayer(modelInstance);
            }
            if (usePmcCollision) {
                TryAttachPmcCollision(modelAnchor, entry.CollisionPmcPath, originIndex);
            }
        }
    }

    /// <summary>
    /// Switches a spawned bus stop between the original's two shelter material looks:
    /// <c>active</c> (green smiling faces, stops used by the current route) and
    /// <c>inactive</c> (gray crossed faces, all other stops). The look names come from the PMD
    /// (<c>lookNames: active / inactive</c>); the look order differs per model, so it is resolved
    /// by name instead of a fixed index.
    /// </summary>
    public static bool SetStopActive(Node3D stopRoot, bool active) {
        if (!GodotObject.IsInstanceValid(stopRoot) || !stopRoot.HasMeta(StopNumMeta)) {
            return false;
        }

        ushort stopNum = (ushort)stopRoot.GetMeta(StopNumMeta).AsInt32();
        var entry = BusStopDefLoader.GetModel(stopNum);
        if (entry == null || entry.IsInvisibleMarker || !entry.HasModel) {
            return false;
        }

        Node3D? modelAnchor = stopRoot.GetNodeOrNull<Node3D>("model_anchor");
        if (modelAnchor == null) {
            return false;
        }

        bool currentlyActive = modelAnchor.HasMeta(StopLookActiveMeta)
            && modelAnchor.GetMeta(StopLookActiveMeta).AsBool();
        if (FindShelterInstance(modelAnchor) != null && currentlyActive == active) {
            return true;
        }

        Node3D? existing = FindShelterInstance(modelAnchor);
        if (existing != null) {
            modelAnchor.RemoveChild(existing);
            existing.QueueFree();
        }

        int originIndex = stopRoot.HasMeta(StopOriginMeta) ? stopRoot.GetMeta(StopOriginMeta).AsInt32() : 0;
        bool usePmcCollision = entry.HasCollisionPmc;
        bool attached = TryAttachMesh(modelAnchor, entry.ModelPmdPath, lookIndex: ResolveLookIndex(entry.ModelPmdPath, active),
            includeCollision: !usePmcCollision, $"shelter_{originIndex}", out var modelInstance);
        if (!attached) {
            return false;
        }

        if (!usePmcCollision) {
            ApplyStaticPropCollisionLayer(modelInstance);
        }

        modelAnchor.SetMeta(StopLookActiveMeta, active);
        return true;
    }

    /// <summary>
    /// True when the stop's def has a shelter model whose material look can be switched.
    /// Invisible route markers (<c>A_invisible-route-start/end</c>) have no shelter.
    /// </summary>
    public static bool HasShelterModel(Node3D stopRoot) {
        if (!GodotObject.IsInstanceValid(stopRoot) || !stopRoot.HasMeta(StopNumMeta)) {
            return false;
        }

        ushort stopNum = (ushort)stopRoot.GetMeta(StopNumMeta).AsInt32();
        var entry = BusStopDefLoader.GetModel(stopNum);
        return entry != null && !entry.IsInvisibleMarker && entry.HasModel;
    }

    /// <summary>Returns true when the stop shelter currently shows the green "active" look.</summary>
    public static bool IsStopActive(Node3D stopRoot) {
        if (!GodotObject.IsInstanceValid(stopRoot)) {
            return false;
        }

        Node3D? modelAnchor = stopRoot.GetNodeOrNull<Node3D>("model_anchor");
        return modelAnchor != null && modelAnchor.HasMeta(StopLookActiveMeta)
            && modelAnchor.GetMeta(StopLookActiveMeta).AsBool();
    }

    /// <summary>
    /// Spawns the crowd model that the active route defines for this stop (mission
    /// <c>passengers[order]</c>) inside the stop shelter. Returns null for invisible route markers
    /// or when the model cannot be built. The node is a child of the stop root so it streams with
    /// the map chunk; the route scene removes it once the stop has been served.
    /// </summary>
    public static Node3D? AttachPassengers(Node3D stopRoot, string pmdPath) {
        if (!GodotObject.IsInstanceValid(stopRoot) || string.IsNullOrWhiteSpace(pmdPath)) {
            return null;
        }

        if (GetPassengers(stopRoot) != null) {
            return GetPassengers(stopRoot);
        }

        if (!stopRoot.HasMeta(StopNumMeta)) {
            return null;
        }

        ushort stopNum = (ushort)stopRoot.GetMeta(StopNumMeta).AsInt32();
        var entry = BusStopDefLoader.GetModel(stopNum);
        if (entry == null || entry.IsInvisibleMarker || !entry.HasModel) {
            return null;
        }

        // The shelter anchor sits at stop-local -ModelOffset (the def offset points from the stop
        // origin towards the station). Place the crowd under the canopy centre, with a small
        // road-side bias so they stand near the opening rather than against the back wall. Using
        // the shelter PMD bounds matters because model origins are not centred (an earlier fixed
        // 0.62*offset offset placed passengers about 3 m in front of the canopy, on the lane).
        float offset = entry.ModelOffset;
        Vector3 localPosition;
        if (TryGetShelterCenter(entry.ModelPmdPath, out Vector3 shelterCenter)) {
            float roadSideBias = Mathf.Min(0.35f, offset * 0.06f);
            localPosition = new Vector3(shelterCenter.X, 0f, -offset + shelterCenter.Z + roadSideBias);
        } else {
            localPosition = new Vector3(0f, 0f, -offset + Mathf.Clamp(offset * 0.15f, 0.3f, 0.8f));
        }

        var group = new Node3D {
            Name = PassengersNodeName,
            Position = localPosition,
        };
        stopRoot.AddChild(group);

        if (!TryAttachMesh(group, pmdPath, lookIndex: 0, includeCollision: false, CrowdMeshName, out var crowd)) {
            stopRoot.RemoveChild(group);
            group.QueueFree();
            return null;
        }

        // The handler builds the stop before it joins the tree, so the ground raycast has to wait
        // until the chunk is added (otherwise the crowd would stand on the raw node origin).
        Callable.From(() => AlignPassengersToGround(group)).CallDeferred();
        return group;
    }

    /// <summary>Returns the stop's crowd node, or null when no crowd is spawned at this stop.</summary>
    public static Node3D? GetPassengers(Node3D stopRoot) {
        if (!GodotObject.IsInstanceValid(stopRoot)) {
            return null;
        }

        foreach (Node child in stopRoot.GetChildren()) {
            if (child is Node3D child3D && child.Name.ToString().StartsWith(PassengersNodeName, StringComparison.Ordinal)) {
                return child3D;
            }
        }

        return null;
    }

    /// <summary>True when the stop currently has a crowd model spawned.</summary>
    public static bool HasPassengers(Node3D stopRoot) => GetPassengers(stopRoot) != null;

    /// <summary>Removes the stop's crowd (after the route served this stop).</summary>
    public static bool RemovePassengers(Node3D stopRoot) {
        Node3D? group = GetPassengers(stopRoot);
        if (group == null) {
            return false;
        }

        stopRoot.RemoveChild(group);
        group.QueueFree();
        return true;
    }

    static void AlignPassengersToGround(Node3D group) {
        if (!GodotObject.IsInstanceValid(group) || !group.IsInsideTree()) {
            return;
        }

        World3D? world = group.GetWorld3D();
        if (world == null) {
            return;
        }

        Vector3 origin = group.GlobalPosition + new Vector3(0f, 2f, 0f);
        var query = PhysicsRayQueryParameters3D.Create(
            origin, origin + new Vector3(0f, -6f, 0f), WorldPhysicsLayers.VehicleGroundMask);
        query.CollideWithAreas = false;
        Godot.Collections.Dictionary hit = world.DirectSpaceState.IntersectRay(query);
        if (hit.Count > 0 && hit.TryGetValue("position", out Variant hitPosition)) {
            Vector3 position = group.GlobalPosition;
            group.GlobalPosition = new Vector3(position.X, hitPosition.AsVector3().Y + 0.02f, position.Z);
        }
    }

    /// <summary>
    /// Switches the ground plate of an already spawned bus stop between its active (orange stop
    /// area) and inactive variants (or removes it when the def has no plate for the requested state).
    /// The original swaps these variants per target stop; the map spawner always builds the inactive
    /// one so the route scene can highlight the next stop.
    /// </summary>
    public static bool SetPlateActive(Node3D stopRoot, bool active) {
        if (!GodotObject.IsInstanceValid(stopRoot) || !stopRoot.HasMeta(StopNumMeta)) {
            return false;
        }

        ushort stopNum = (ushort)stopRoot.GetMeta(StopNumMeta).AsInt32();
        var entry = BusStopDefLoader.GetModel(stopNum);
        if (entry == null) {
            return false;
        }

        Node3D? platePivot = stopRoot.GetNodeOrNull<Node3D>("plate_pivot");
        bool hasInstance = platePivot != null && FindPlateInstance(platePivot) != null;
        bool currentlyActive = platePivot != null && platePivot.HasMeta(PlateActiveMeta)
            && platePivot.GetMeta(PlateActiveMeta).AsBool();
        // The state flag alone is not enough: a stale active mesh from an older fallback must still
        // be replaced even when the flag already says inactive.
        if (hasInstance && currentlyActive == active &&
            string.Equals(CurrentPlatePmdPath(stopRoot), entry.ResolvePlatePmdPath(active),
                StringComparison.Ordinal)) {
            return true;
        }

        // A def without the requested variant has no plate in that state (e.g. "NOPLATE-*" stops
        // only define the active plate). Remove any stale instance instead of reusing the other
        // variant: falling back to the active plate here would leave the orange stop area on a
        // stop that is no longer the target (and on every future NOPLATE stop at spawn time).
        if (string.IsNullOrWhiteSpace(entry.ResolvePlatePmdPath(active))) {
            if (platePivot != null) {
                RemovePlateInstance(platePivot, FindPlateInstance(platePivot));
                platePivot.SetMeta(PlateActiveMeta, false);
                if (platePivot.HasMeta(PlatePmdMeta)) {
                    platePivot.RemoveMeta(PlatePmdMeta);
                }
                platePivot.Position = Vector3.Zero;
            }
            return false;
        }

        return AttachPlate(stopRoot, entry, active);
    }

    /// <summary>Returns true when the stop currently shows its active (orange) plate.</summary>
    public static bool IsPlateActive(Node3D stopRoot) {
        if (!GodotObject.IsInstanceValid(stopRoot)) {
            return false;
        }

        Node3D? platePivot = stopRoot.GetNodeOrNull<Node3D>("plate_pivot");
        return platePivot != null && platePivot.HasMeta(PlateActiveMeta)
            && platePivot.GetMeta(PlateActiveMeta).AsBool();
    }

    /// <summary>
    /// PMD path of the ground plate currently attached to the stop (empty when the stop has no plate
    /// in its current state). The route self-test uses it to tell the active/inactive meshes apart
    /// instead of trusting the <c>plate_active</c> flag alone.
    /// </summary>
    public static string CurrentPlatePmdPath(Node3D stopRoot) {
        if (!GodotObject.IsInstanceValid(stopRoot)) {
            return "";
        }

        Node3D? platePivot = stopRoot.GetNodeOrNull<Node3D>("plate_pivot");
        if (platePivot == null || FindPlateInstance(platePivot) == null) {
            return "";
        }

        return platePivot.HasMeta(PlatePmdMeta) ? platePivot.GetMeta(PlatePmdMeta).AsString() : "";
    }

    const string StopNumMeta = "bus_stop_num";
    const string StopOriginMeta = "bus_stop_origin";
    const string StopLookActiveMeta = "stop_look_active";
    const string PlateActiveMeta = "plate_active";
    const string PlatePmdMeta = "plate_pmd";
    const string PlateInstanceName = "plate_instance";
    const string PassengersNodeName = "passengers";
    const string CrowdMeshName = "crowd_mesh";

    /// <summary>PMD material-look names used by the original bus stop models.</summary>
    const string ActiveLookName = "active";
    const string InactiveLookName = "inactive";

    static readonly Dictionary<string, (int active, int inactive)> LookIndexCache = new();

    /// <summary>
    /// Resolves the PMD material-look index by name. Defaults to the inactive (gray) look when the
    /// requested one is missing; falls back to look 0 only when the model has neither named look.
    /// </summary>
    static int ResolveLookIndex(string pmdPath, bool active) {
        if (!LookIndexCache.TryGetValue(pmdPath, out (int active, int inactive) looks)) {
            try {
                var pmd = new PmdFile(pmdPath);
                looks = (pmd.GetLookIndex(ActiveLookName), pmd.GetLookIndex(InactiveLookName));
            } catch (Exception e) {
                CoreLog.Warn($"BusStop pmd={pmdPath}: look lookup failed: {e.Message}");
                looks = (-1, -1);
            }

            LookIndexCache[pmdPath] = looks;
        }

        int index = active ? looks.active : looks.inactive;
        if (index < 0) {
            index = active ? looks.inactive : looks.active;
        }

        return index < 0 ? 0 : index;
    }

    static Node3D? FindShelterInstance(Node3D modelAnchor) {
        foreach (Node child in modelAnchor.GetChildren()) {
            if (child is Node3D child3D && child.Name.ToString().StartsWith("shelter", StringComparison.Ordinal)) {
                return child3D;
            }
        }
        return null;
    }

    static bool AttachPlate(Node3D root, BusStopDefEntry entry, bool active) {
        string platePath = entry.ResolvePlatePmdPath(active);
        Node3D? platePivot = root.GetNodeOrNull<Node3D>("plate_pivot");
        if (platePivot == null) {
            platePivot = new Node3D {
                Name = "plate_pivot",
                RotationDegrees = new Vector3(0f, MbdModelSpawner.BusStopPlateYawDegrees, 0f),
            };
            root.AddChild(platePivot);
        }

        Node3D? existing = FindPlateInstance(platePivot);
        if (string.IsNullOrWhiteSpace(platePath)) {
            RemovePlateInstance(platePivot, existing);
            platePivot.SetMeta(PlateActiveMeta, false);
            if (platePivot.HasMeta(PlatePmdMeta)) {
                platePivot.RemoveMeta(PlatePmdMeta);
            }
            platePivot.Position = Vector3.Zero;
            return false;
        }

        RemovePlateInstance(platePivot, existing);
        bool attached = TryAttachMesh(platePivot, platePath, lookIndex: 0, includeCollision: false,
            PlateInstanceName, out _);
        platePivot.SetMeta(PlateActiveMeta, attached && active);
        if (attached) {
            platePivot.SetMeta(PlatePmdMeta, platePath);
        } else if (platePivot.HasMeta(PlatePmdMeta)) {
            platePivot.RemoveMeta(PlatePmdMeta);
        }
        if (!attached) {
            platePivot.Position = Vector3.Zero;
            return false;
        }
        if (active) {
            // The stop node's stored Y is below the road surface (the original projects the plate as a
            // decal); lift the pivot onto the ground so the orange area is not hidden under the road.
            AlignPlateToGround(root, platePivot);
        } else {
            platePivot.Position = Vector3.Zero;
        }
        return true;
    }

    static void AlignPlateToGround(Node3D stopRoot, Node3D platePivot) {
        World3D? world = stopRoot.GetWorld3D();
        if (world == null) {
            platePivot.Position = new Vector3(platePivot.Position.X, 0.35f, platePivot.Position.Z);
            return;
        }

        Vector3 origin = stopRoot.GlobalPosition + new Vector3(0f, 3f, 0f);
        var query = PhysicsRayQueryParameters3D.Create(
            origin, origin + new Vector3(0f, -12f, 0f), WorldPhysicsLayers.VehicleGroundMask);
        query.CollideWithAreas = false;
        Godot.Collections.Dictionary hit = world.DirectSpaceState.IntersectRay(query);
        if (hit.Count > 0 && hit.TryGetValue("position", out Variant hitPosition)) {
            Vector3 position = platePivot.GlobalPosition;
            platePivot.GlobalPosition = new Vector3(position.X, hitPosition.AsVector3().Y + 0.02f, position.Z);
        } else {
            platePivot.Position = new Vector3(platePivot.Position.X, 0.35f, platePivot.Position.Z);
        }
    }

    static void RemovePlateInstance(Node3D platePivot, Node3D? instance) {
        if (instance == null) {
            return;
        }

        platePivot.RemoveChild(instance);
        instance.QueueFree();
    }

    static Node3D? FindPlateInstance(Node3D platePivot) {
        foreach (Node child in platePivot.GetChildren()) {
            if (child is Node3D child3D && child.Name.ToString().StartsWith("plate", StringComparison.Ordinal)) {
                return child3D;
            }
        }
        return null;
    }

    public static CollisionShape3D CreateTriggerShape(BusStopDefEntry? entry) {
        if (entry != null && entry.CheckpointRadius > 0.01f) {
            return new CollisionShape3D {
                Name = "checkpoint_shape",
                Shape = new CylinderShape3D {
                    Radius = entry.CheckpointRadius,
                    Height = 3f,
                },
                Position = new Vector3(0f, 1.5f, 0f),
            };
        }

        return new CollisionShape3D {
            Name = "stop_shape",
            Shape = new BoxShape3D { Size = new Vector3(4f, 2f, 8f) },
            Position = new Vector3(0f, 1f, 0f),
        };
    }

    public static void ClearTemplateCache() => Templates.Clear();

    static bool TryAttachMesh(
        Node3D parent,
        string pmdPath,
        int lookIndex,
        bool includeCollision,
        string instanceName,
        out Node3D instance) {
        instance = null!;
        string cacheKey = $"{pmdPath}|{lookIndex}|{(includeCollision ? 1 : 0)}";
        if (!Templates.TryGetValue(cacheKey, out var template)) {
            try {
                template = PmgMeshBuilder.Build(pmdPath, lookIndex, includeCollision: includeCollision);
                Templates[cacheKey] = template;
            } catch (Exception e) {
                CoreLog.Warn($"BusStop {instanceName} pmd={pmdPath}: {e.Message}");
                return false;
            }
        }

        instance = template.Duplicate() as Node3D;
        if (instance == null) {
            return false;
        }

        instance.Name = instanceName;
        parent.AddChild(instance);
        return true;
    }

    static void ApplyStaticPropCollisionLayer(Node3D node) {
        if (node is StaticBody3D body) {
            body.CollisionLayer = WorldPhysicsLayers.StaticProp;
            body.CollisionMask = 0;
        }

        foreach (Node child in node.GetChildren()) {
            if (child is Node3D child3D) {
                ApplyStaticPropCollisionLayer(child3D);
            }
        }
    }

    static void TryAttachPmcCollision(Node3D parent, string pmcPath, uint originIndex) {
        try {
            var body = CreatePmcStaticBody(pmcPath, $"shelter_col_{originIndex}");
            parent.AddChild(body);
        } catch (Exception e) {
            CoreLog.Warn($"BusStop {originIndex} pmc={pmcPath}: {e.Message}");
        }
    }

    static StaticBody3D CreatePmcStaticBody(string pmcPath, string name) {
        var pmc = new PmcFile(pmcPath);
        var body = new StaticBody3D {
            Name = name,
            CollisionLayer = WorldPhysicsLayers.StaticProp,
            CollisionMask = 0,
        };

        for (int i = 0; i < pmc.Collisions.Length; i++) {
            var block = pmc.Collisions[i];
            var rotation = block.Rotation;
            body.AddChild(new CollisionShape3D {
                Name = $"box_{i}",
                Shape = new BoxShape3D { Size = FsVec.ToGodot(block.Size) },
                Position = FsVec.ToGodot(block.Center),
                Quaternion = new Quaternion(rotation.x, rotation.y, rotation.z, rotation.w),
            });
        }

        return body;
    }
}
