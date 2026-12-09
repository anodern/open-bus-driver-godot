using System;
using System.Collections.Generic;
using BusDriver.Core;
using BusDriver.Core.fs;
using BusDriver.Core.world;
using Godot;

namespace BusDriver.World;

/// <summary>
/// Builds the sign objects attached to a road origin.
///
/// <para>Three sources feed the same pipeline:</para>
/// <list type="bullet">
/// <item>the map-authored list in <see cref="MbdFile.Road.signs"/> (what the original editor's
/// "Sign Add" tool writes),</item>
/// <item>the repeated road-side rows stored implicitly in each side's <c>modelNum / modelOffset /
/// modelDistance</c> fields (lamps, bridge pillars, ...), see <see cref="RoadSideSigns"/>,</item>
/// <item>the random street furniture on ordinary city roads (<see cref="RoadRandomSigns"/>).</item>
/// </list>
///
/// <para>Every instance is: base model from <c>sign.def</c> (cached template), navigation-board overlay
/// plates attached to the model's PMG locators, optional lamp ground decal, and box colliders from the
/// model's <c>.pmc</c> file (or a model AABB fallback). Entries with <c>fall = true</c> become
/// <see cref="RigidBody3D"/> instances so a vehicle can knock them over; the rest stay static.</para>
/// </summary>
public static class SignSpawner {
    static readonly Dictionary<string, Node3D> ModelTemplates = new();
    static readonly Dictionary<string, Node3D?> OverlayTemplates = new();
    static readonly Dictionary<string, Material?> DecalMaterials = new();
    static readonly Dictionary<string, Node3D> DecalTemplates = new();
    static readonly Dictionary<string, List<CollisionBox>> CollisionBoxes = new();

    /// <summary>
    /// 路灯光斑贴花的可见性覆盖：<c>BUSDRIVER_LAMP_DECALS=1</c> 强制常显、<c>=0</c> 强制隐藏
    /// （A/B 调试用）；未设置（<c>null</c>）时跟随 <see cref="MaterialGlobals.LampsOn"/>，白天
    /// 灯灭时不画贴花，避免与真实灯光/光晕叠加成双份亮度。
    /// </summary>
    static readonly bool? LampDecalVisibilityOverride =
        System.Environment.GetEnvironmentVariable("BUSDRIVER_LAMP_DECALS") switch {
            "1" => true,
            "0" => false,
            _ => null,
        };

    static readonly bool Trace = System.Environment.GetEnvironmentVariable("BUSDRIVER_SIGN_TRACE") == "1";

    /// <summary>
    /// Builds <c>fall = true</c> signs as dynamic rigid bodies (the original uses physics nodes for
    /// them). <c>BUSDRIVER_SIGN_PHYSICS=0</c> falls back to static collision for A/B debugging.
    /// </summary>
    static readonly bool PhysicsEnabled =
        System.Environment.GetEnvironmentVariable("BUSDRIVER_SIGN_PHYSICS") != "0";

    /// <summary>
    /// 出生即睡眠：<c>fall = true</c> 的刚体进入场景树后立刻置为睡眠，不计算重力/接触力，
    /// 因此保持数据里写好的初始姿态（不会因出生时与路面轻微穿透、悬空或位于高架边缘而自己
    /// 倒下/掉落），直到被车辆或其它运动物体碰撞唤醒。对应原版"物体一直立着，撞到才倒"的
    /// 可观察行为；<c>BUSDRIVER_SIGN_SLEEP=0</c> 可关闭（A/B 对照）。
    /// </summary>
    static readonly bool SleepOnSpawn =
        System.Environment.GetEnvironmentVariable("BUSDRIVER_SIGN_SLEEP") != "0";

    static readonly bool SleepTrace =
        System.Environment.GetEnvironmentVariable("BUSDRIVER_SIGN_SLEEP_TRACE") == "1";

    static int _sleepTraceBudget = 40;

    /// <summary>Collision primitive of a sign model (a box from the <c>.pmc</c> file or an AABB fallback).</summary>
    readonly struct CollisionBox {
        public readonly Vector3 Center;
        public readonly Vector3 Size;
        public readonly Quaternion Rotation;

        public CollisionBox(Vector3 center, Vector3 size, Quaternion rotation) {
            Center = center;
            Size = size;
            Rotation = rotation;
        }

        public float Volume => Mathf.Max(0.001f, Size.X) * Mathf.Max(0.001f, Size.Y) * Mathf.Max(0.001f, Size.Z);
    }

    /// <summary>
    /// Returns a node containing all signs of one road origin, or <c>null</c> when it has none.
    /// The caller parents the node to the road chunk so the whole set streams with its road.
    /// <paramref name="parentTransform"/> is the transform of the node the result will be parented to
    /// (the road mesh node is not at the world origin), so sign transforms can be made local to it.
    /// </summary>
    public static Node3D? SpawnForRoad(
        MbdFile mbd,
        MbdFile.Road road,
        uint originIndex,
        Transform3D parentTransform = default) {
        var root = new Node3D { Name = $"signs_{originIndex}" };
        int spawned = 0;

        if (road.signs != null) {
            for (int i = 0; i < road.signs.Length; i++) {
                var sign = road.signs[i];
                var instance = new SignInstance {
                    SignNum = sign.signNum,
                    Offset = sign.offset,
                    PosCoef = sign.posCoef,
                    Height = sign.height,
                    Rotation = sign.rotation,
                    Flag = sign.flag,
                    Data = sign,
                };
                if (TrySpawn(root, mbd, road, instance, $"m{i}", $"sign_{originIndex}_m{i}", parentTransform)) {
                    spawned++;
                }
            }
        }

        int generatedIndex = 0;
        foreach (var instance in RoadSideSigns.Enumerate(road)) {
            if (TrySpawn(root, mbd, road, instance, $"r{generatedIndex}", $"sign_{originIndex}_r{generatedIndex}", parentTransform)) {
                spawned++;
            }
            generatedIndex++;
        }

        int randomIndex = 0;
        foreach (var instance in RoadRandomSigns.Enumerate(road, originIndex)) {
            if (TrySpawn(root, mbd, road, instance, $"f{randomIndex}", $"sign_{originIndex}_f{randomIndex}", parentTransform)) {
                spawned++;
            }
            randomIndex++;
        }

        if (spawned == 0) {
            root.Free();
            return null;
        }
        if (Trace && (spawned > 0 || randomIndex > 0)) {
            GD.Print($"[sign] road {originIndex}: explicit={road.signs?.Length ?? 0} " +
                     $"generated={generatedIndex} furniture={randomIndex} spawned={spawned}");
        }
        return root;
    }

    public static void ClearTemplateCache() {
        ModelTemplates.Clear();
        OverlayTemplates.Clear();
        DecalMaterials.Clear();
        DecalTemplates.Clear();
        CollisionBoxes.Clear();
    }

    static bool TrySpawn(
        Node3D parent,
        MbdFile mbd,
        MbdFile.Road road,
        in SignInstance instance,
        string suffix,
        string nodeName,
        Transform3D parentTransform) {
        var entry = SignDefLoader.GetSign(instance.SignNum);
        if (entry == null || string.IsNullOrEmpty(entry.ModelPath)) {
            return false;
        }

        Node3D? baseTemplate = GetModelTemplate(entry.ModelPath);
        if (baseTemplate == null) {
            return false;
        }

        Node3D? model = baseTemplate.Duplicate() as Node3D;
        if (model == null) {
            return false;
        }

        var frame = SignPlacement.ResolveSignFrame(mbd, road, instance);
        var orientation = SignPlacement.ResolveSignOrientation(mbd, road, instance);
        var basis = SignPlacement.ResolveSignBasis(orientation);
        var world = new Transform3D(
            new Basis(
                FsVec.ToGodot(basis.Right),
                FsVec.ToGodot(basis.Up),
                FsVec.ToGodot(basis.Forward)),
            FsVec.ToGodot(frame.Position));

        var localTransform = parentTransform.AffineInverse() * world;
        var boxes = GetCollisionBoxes(entry);
        bool dynamicBody = PhysicsEnabled && entry.Fall && boxes.Count > 0;
        Node3D holder;
        int colliders;
        if (dynamicBody) {
            var body = new RigidBody3D {
                Name = nodeName,
                Transform = localTransform,
                Mass = ComputeMass(boxes),
                LinearDamp = 0.15f,
                AngularDamp = 0.35f,
                CanSleep = true,
                ContinuousCd = true,
                PhysicsMaterialOverride = new PhysicsMaterial { Friction = 0.9f, Bounce = 0.05f },
                CollisionLayer = WorldPhysicsLayers.StaticProp,
                CollisionMask = WorldPhysicsLayers.Road | WorldPhysicsLayers.Terrain | WorldPhysicsLayers.Vehicle
                                | WorldPhysicsLayers.Traffic | WorldPhysicsLayers.StaticProp,
            };
            // Keep the centre of mass low so lamps and bollards stand until a vehicle hits them.
            body.CenterOfMassMode = RigidBody3D.CenterOfMassModeEnum.Custom;
            body.CenterOfMass = new Vector3(0f, 0.35f, 0f);
            ArmSpawnSleep(body);
            colliders = AttachBodyCollision(body, boxes);
            holder = body;
        } else {
            var holderNode = new Node3D {
                Name = nodeName,
                Transform = localTransform,
            };
            colliders = AttachStaticCollision(holderNode, boxes, suffix);
            holder = holderNode;
        }

        holder.AddChild(model);
        // 夜景照明：路灯（sign0/sign6..13）在 lamps 预设开灯时补一盏真实 OmniLight3D。
        NightLighting.AttachToSign(holder, entry.ModelPath);
        model.Name = $"model_{suffix}";

        int overlays = AttachOverlays(holder, entry, instance, suffix);
        bool decal = AddLampDecal(holder, entry, instance.Offset, suffix);

        if (entry.Short) {
            ApplyDistanceCulling(holder, 250f);
        }

        if (Trace) {
            GD.Print($"[sign]  {nodeName} sign{instance.SignNum} {entry.ModelPath} " +
                     $"pos=({frame.Position.x:F2},{frame.Position.y:F2},{frame.Position.z:F2}) " +
                     $"rot=({orientation.PitchDegrees:F2},{orientation.BaseYawDegrees + orientation.YawOffsetDegrees:F2}) " +
                     $"offset={instance.Offset:F2} posCoef={instance.PosCoef:F3} " +
                     $"overlays={overlays} colliders={colliders} decal={decal} " +
                     $"fall={entry.Fall} body={dynamicBody} sleep={dynamicBody && SleepOnSpawn}");
        }

        parent.AddChild(holder);
        if (dynamicBody && SleepOnSpawn && holder is RigidBody3D sleepingBody && sleepingBody.IsInsideTree()) {
            // Re-assert after the node is in the physics space: on the first frame a freshly added body
            // can otherwise be woken by the initial contact with the static road.
            sleepingBody.Sleeping = true;
        }
        return true;
    }

    /// <summary>
    /// Puts a <c>fall = true</c> rigid body to sleep as soon as it enters the scene tree, so it keeps
    /// the authored pose (no gravity, no penetration resolution) until another body collides with it.
    /// </summary>
    static void ArmSpawnSleep(RigidBody3D body) {
        if (!SleepOnSpawn) {
            return;
        }
        // Jolt can reset the sleeping flag on the frame the body enters the physics space, so a
        // short-lived guard keeps re-asserting sleep for the first few physics frames.
        body.AddChild(new SignSleepGuard { Name = "spawn_sleep_guard", HoldFrames = 8 });
        body.TreeEntered += () => {
            if (!GodotObject.IsInstanceValid(body)) {
                return;
            }
            body.Sleeping = true;
            if (SleepTrace) {
                body.SetMeta("spawn_frame", (long)Engine.GetPhysicsFrames());
                body.ContactMonitor = true;
                body.MaxContactsReported = 8;
                if (!body.Sleeping && _sleepTraceBudget > 0) {
                    _sleepTraceBudget--;
                    GD.Print($"[signs] sleep did not stick on '{body.Name}' at {body.GlobalPosition}");
                }
                body.SleepingStateChanged += () => {
                    if (!GodotObject.IsInstanceValid(body) || body.Sleeping) {
                        return;
                    }
                    if (_sleepTraceBudget > 0) {
                        _sleepTraceBudget--;
                        long spawnFrame = body.HasMeta("spawn_frame") ? body.GetMeta("spawn_frame").AsInt64() : -1;
                        var names = new List<string>();
                        foreach (var colliding in body.GetCollidingBodies()) {
                            names.Add(colliding is Node n ? n.Name : colliding?.ToString() ?? "?");
                        }
                        GD.Print($"[signs] woke '{body.Name}' frame={Engine.GetPhysicsFrames()} " +
                                 $"spawnFrame={spawnFrame} contacts={body.GetContactCount()} " +
                                 $"bodies=[{string.Join(",", names)}] pos={body.GlobalPosition}");
                    }
                };
            }
        };
    }

    /// <summary>
    /// <c>sign.def</c> "short" entries are only drawn near the camera (the original culls them at
    /// 250 m). Applies a visibility range to every mesh of the instance.
    /// </summary>
    static void ApplyDistanceCulling(Node3D root, float distance) {
        var meshes = root.FindChildren("*", "MeshInstance3D", recursive: true, owned: false);
        foreach (var child in meshes) {
            if (child is MeshInstance3D mesh) {
                mesh.VisibilityRangeEnd = distance;
            }
        }
    }

    static Node3D? GetModelTemplate(string pmdPath) {
        if (ModelTemplates.TryGetValue(pmdPath, out var template)) {
            return template;
        }
        try {
            template = PmgMeshBuilder.BuildWithReport(pmdPath, false, out var report, 0, includeCollision: false);
            ModelTemplates[pmdPath] = template;
            if (Trace) {
                GD.Print($"[sign] template {pmdPath}: instances={report.VisualMeshInstances} " +
                         $"materials={report.MaterialsApplied}/{report.MaterialsMissing}missing errors={report.MeshBuildErrors}");
            }
            return template;
        } catch (Exception e) {
            CoreLog.Warn($"[sign] model build failed for {pmdPath}: {e.Message}");
            ModelTemplates[pmdPath] = null!;
            return null;
        }
    }

    /// <summary>
    /// Attaches the navigation-board plates. The base model's PMG locators carry the overlay slot names
    /// (<c>sign.city1_0</c>, <c>sign.arrow_1</c>, ...) in their name block; the slot selects which board
    /// sub-record supplies the plate and which look of the overlay model is used.
    /// </summary>
    static int AttachOverlays(Node3D holder, SignDefEntry entry, in SignInstance instance, string suffix) {
        PmdFile basePmd;
        try {
            basePmd = Cache.LoadPmd(entry.ModelPath);
        } catch {
            return 0;
        }

        var locators = basePmd.pmgFile.locators;
        if (locators == null || locators.Length == 0) {
            return 0;
        }

        int attached = 0;
        foreach (var locator in locators) {
            if (!SignOverlay.TryParseLocatorName(locator.Name, out var kind, out int boardIndex)) {
                continue;
            }
            int look = ResolveOverlayLook(kind, instance, boardIndex);
            if (look < 0) {
                continue;
            }
            Node3D? plate = GetOverlayTemplate(kind, look);
            if (plate == null) {
                continue;
            }
            Node3D instanceNode = plate.Duplicate() as Node3D ?? throw new InvalidOperationException("overlay duplicate failed");
            instanceNode.Name = $"{locator.Name}_{suffix}";
            instanceNode.Position = FsVec.ToGodot(locator.position);
            instanceNode.Quaternion = ToQuaternion(locator.rotation);
            instanceNode.Scale = Vector3.One * locator.scale;
            holder.AddChild(instanceNode);
            attached++;
        }
        return attached;
    }

    static int ResolveOverlayLook(SignOverlayKind kind, in SignInstance instance, int boardIndex) {
        if (instance.Data == null) {
            return -1;
        }
        if (kind == SignOverlayKind.Arrow) {
            return SignOverlay.ArrowLook(instance.Data, boardIndex);
        }
        if (kind == SignOverlayKind.Dir) {
            return SignOverlay.DirLook(instance.Data, boardIndex);
        }
        ulong token = SignOverlay.ContentTokenFor(kind, instance.Data, boardIndex);
        if (token == 0) {
            return -1;
        }
        try {
            var overlayPmd = Cache.LoadPmd(SignOverlay.PmdPathFor(kind));
            return SignOverlay.FindLookByToken(overlayPmd, token);
        } catch {
            return -1;
        }
    }

    static Node3D? GetOverlayTemplate(SignOverlayKind kind, int look) {
        string pmdPath = SignOverlay.PmdPathFor(kind);
        string cacheKey = $"{pmdPath}|{look}";
        if (OverlayTemplates.TryGetValue(cacheKey, out var cached)) {
            return cached;
        }
        Node3D? template = null;
        try {
            template = PmgMeshBuilder.Build(pmdPath, look, null, false, includeCollision: false);
        } catch (Exception e) {
            CoreLog.Warn($"[sign] overlay build failed for {pmdPath} look {look}: {e.Message}");
        }
        OverlayTemplates[cacheKey] = template;
        return template;
    }

    /// <summary>
    /// Collision primitives of a sign model: the boxes from its <c>.pmc</c> file, or — when the file is
    /// missing / has no box locator (some models ship a header-only <c>.pmc</c>) — one box from the
    /// model's visual AABB. <c>nocollide</c> entries never get any collider.
    /// </summary>
    static List<CollisionBox> GetCollisionBoxes(SignDefEntry entry) {
        string key = entry.ModelPath;
        if (CollisionBoxes.TryGetValue(key, out var cached)) {
            return cached;
        }

        var boxes = new List<CollisionBox>();
        if (!entry.NoCollide) {
            string pmcPath = entry.CollisionPath;
            if (!string.IsNullOrEmpty(pmcPath) && GamePaths.Vfs.Exists(pmcPath)) {
                try {
                    foreach (var block in new PmcFile(pmcPath).Collisions) {
                        boxes.Add(new CollisionBox(
                            FsVec.ToGodot(block.Center),
                            FsVec.ToGodot(block.Size),
                            ToQuaternion(block.Rotation)));
                    }
                } catch {
                    // Header-only .pmc: fall through to the AABB fallback below.
                }
            }

            if (boxes.Count == 0) {
                var bounds = GetModelBounds(entry.ModelPath);
                if (bounds is { } box) {
                    boxes.Add(box);
                }
            }
        }

        CollisionBoxes[key] = boxes;
        return boxes;
    }

    /// <summary>Single axis-aligned box around the whole model (used when there is no usable .pmc).</summary>
    static CollisionBox? GetModelBounds(string pmdPath) {
        try {
            var pmd = Cache.LoadPmd(pmdPath);
            var min = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
            var max = new Vector3(float.MinValue, float.MinValue, float.MinValue);
            foreach (var mesh in pmd.pmgFile.meshes) {
                foreach (var vertex in mesh.vertex) {
                    min = new Vector3(
                        Mathf.Min(min.X, vertex.x), Mathf.Min(min.Y, vertex.y), Mathf.Min(min.Z, vertex.z));
                    max = new Vector3(
                        Mathf.Max(max.X, vertex.x), Mathf.Max(max.Y, vertex.y), Mathf.Max(max.Z, vertex.z));
                }
            }
            if (min.X > max.X) {
                return null;
            }
            var size = max - min;
            if (size.X < 0.02f || size.Y < 0.02f || size.Z < 0.02f) {
                return null;
            }
            return new CollisionBox((min + max) * 0.5f, size, Quaternion.Identity);
        } catch {
            return null;
        }
    }

    static int AttachStaticCollision(Node3D holder, List<CollisionBox> boxes, string suffix) {
        if (boxes.Count == 0) {
            return 0;
        }
        var body = new StaticBody3D {
            Name = $"collision_{suffix}",
            // Static signs are decals/props, not ground: only the distinct StaticProp layer so the AI
            // shell and player body treat them as obstacles, while wheel/ground probes ignore them.
            CollisionLayer = WorldPhysicsLayers.StaticProp,
            CollisionMask = 0,
        };
        foreach (var box in boxes) {
            body.AddChild(CreateCollisionShape(box));
        }
        holder.AddChild(body);
        return boxes.Count;
    }

    static int AttachBodyCollision(RigidBody3D body, List<CollisionBox> boxes) {
        foreach (var box in boxes) {
            body.AddChild(CreateCollisionShape(box));
        }
        return boxes.Count;
    }

    static CollisionShape3D CreateCollisionShape(CollisionBox box) => new() {
        Shape = new BoxShape3D { Size = box.Size },
        Position = box.Center,
        Quaternion = box.Rotation,
    };

    static float ComputeMass(List<CollisionBox> boxes) {
        float volume = 0f;
        foreach (var box in boxes) {
            volume += box.Volume;
        }
        return Mathf.Clamp(volume * 80f, 15f, 2000f);
    }

    /// <summary>
    /// Ground light pool of a street lamp. The original projects a decal around the lamp; this port uses
    /// an additive horizontal quad with the decal texture and the size from <c>sign.def</c>.
    /// The exact lateral/along offset of the original decal is not reproduced yet (see docs).
    /// <para>可见性默认跟随 <see cref="MaterialGlobals.LampsOn"/>（白天灯灭时隐藏，避免与真实灯光/
    /// 光晕叠加成双份亮度）；<c>BUSDRIVER_LAMP_DECALS=1/0</c> 可强制常显/隐藏。位置/大小/材质不变。</para>
    /// </summary>
    static bool AddLampDecal(Node3D holder, SignDefEntry entry, float signOffset, string suffix) {
        if (System.Environment.GetEnvironmentVariable("BUSDRIVER_SIGN_DECALS") == "0") {
            return false;
        }
        if (string.IsNullOrEmpty(entry.DecalMatPath) || entry.DecalSize.Length < 2) {
            return false;
        }

        Node3D? template = GetDecalTemplate(entry);
        if (template == null) {
            return false;
        }
        Node3D decal = template.Duplicate() as Node3D ?? throw new InvalidOperationException("decal duplicate failed");
        decal.Name = $"decal_{suffix}";
        // The original decal is offset from the lamp base: first value laterally towards the road,
        // second value along the road. Local +X and +Z axes are the model's own, not the road's.
        float lateral = entry.DecalOffset.Length > 0 ? entry.DecalOffset[0] : 0f;
        float along = entry.DecalOffset.Length > 1 ? entry.DecalOffset[1] : 0f;
        float localX = signOffset > 0f ? lateral : -lateral;
        decal.Position = new Vector3(localX, 0.02f, -along);
        // 贴花与 lamps 开关联动：白天灯灭时隐藏，夜间与真实灯光/光晕同时出现。
        decal.Visible = LampDecalVisibilityOverride ?? MaterialGlobals.LampsOn;
        holder.AddChild(decal);
        return true;
    }

    static Node3D? GetDecalTemplate(SignDefEntry entry) {
        if (DecalTemplates.TryGetValue(entry.DecalMatPath, out var cached)) {
            return cached;
        }

        Material? material = GetDecalMaterial(entry.DecalMatPath);
        if (material == null) {
            DecalTemplates[entry.DecalMatPath] = null!;
            return null;
        }

        float width = entry.DecalSize[0];
        float depth = entry.DecalSize.Length >= 3 ? entry.DecalSize[2] : entry.DecalSize[1];
        if (width <= 0.01f || depth <= 0.01f) {
            DecalTemplates[entry.DecalMatPath] = null!;
            return null;
        }

        var mesh = new QuadMesh { Size = new Vector2(width, depth), Material = material };
        var node = new MeshInstance3D {
            Name = "decal",
            Mesh = mesh,
            Position = new Vector3(0f, 0.02f, 0f),
            // QuadMesh lies in the XY plane facing +Z; lay it flat, face up.
            RotationDegrees = new Vector3(-90f, 0f, 0f),
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            // The original fades the lamp decal out between 200 m and 300 m.
            VisibilityRangeBegin = 200f,
            VisibilityRangeEnd = 300f,
            VisibilityRangeFadeMode = GeometryInstance3D.VisibilityRangeFadeModeEnum.Self,
        };
        node.SetLayerMaskValue(1, true);
        DecalTemplates[entry.DecalMatPath] = node;
        return node;
    }

    static Material? GetDecalMaterial(string matPath) {
        if (DecalMaterials.TryGetValue(matPath, out var cached)) {
            return cached;
        }
        Material? material = null;
        try {
            var mat = Cache.LoadMat(matPath);
            ImageTexture? texture = null;
            if (mat.tobjs.Length > 0 && mat.tobjs[0].ImageData != null) {
                texture = DdsTextureFactory.CreateTexture(mat.tobjs[0].ImageData, mat.tobjs[0].tobjPath);
            }
            var standard = new StandardMaterial3D {
                ResourceName = matPath,
                ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
                Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
                BlendMode = BaseMaterial3D.BlendModeEnum.Add,
                AlbedoTexture = texture,
                AlbedoColor = Colors.White,
                CullMode = BaseMaterial3D.CullModeEnum.Disabled,
                DisableReceiveShadows = true,
                RenderPriority = 1,
            };
            material = standard;
        } catch (Exception e) {
            CoreLog.Warn($"[sign] decal material failed for {matPath}: {e.Message}");
        }
        DecalMaterials[matPath] = material;
        return material;
    }

    static Quaternion ToQuaternion(Vec4 prism) {
        // PMG/PMC store quaternions in (w, x, y, z) order.
        return new Quaternion(prism.y, prism.z, prism.w, prism.x);
    }
}
