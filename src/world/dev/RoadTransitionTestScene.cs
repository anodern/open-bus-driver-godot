using System;
using BusDriver.Core;
using BusDriver.Core.fs;
using BusDriver.Core.world;
using Godot;

namespace BusDriver.World.Dev;

/// <summary>
/// Headless/visual probe for the road material transition. It finds a backward material change in
/// bus1, builds the segment with the feature on and off, and checks the replacement patch, its
/// material/textures, UV2 and collision.
/// </summary>
public partial class RoadTransitionTestScene : Node3D {
    bool _selfTest;
    Node3D? _roadRoot;
    Camera3D? _camera;
    int _captureFrames = -1;
    string _capturePath = "";

    public override void _Ready() {
        _selfTest = OS.GetEnvironment("BUSDRIVER_ROAD_TRANSITION_SELFTEST").Trim() is "1" or "true" or "yes";

        if (!GamePaths.Vfs.Exists("map/bus1.mbd")) {
            GamePaths.MountGameData();
        }

        if (!GamePaths.ValidateBase(out _)) {
            GD.PrintErr("RoadTransitionTest: base data is not mounted");
            Finish(false);
            return;
        }

        var mbd = new MbdFile("/map/bus1.mbd");
        if (!TryResolveBoundary(mbd, out uint originIndex, out MbdFile.Road? road) || road == null) {
            GD.PrintErr("RoadTransitionTest: no material boundary found");
            Finish(false);
            return;
        }

        GD.Print($"RoadTransitionTest: origin={originIndex} roadNum={road.roadNum} mat={road.matNum} " +
                 $"start={road.startIndex} end={road.endIndex}");

        OS.SetEnvironment("BUSDRIVER_ROAD_TRANSITION", "1");
        _roadRoot = RoadMeshGenerator.BuildRoadSegment(mbd, road, originIndex);
        if (_roadRoot == null) {
            GD.PrintErr("RoadTransitionTest: road build returned null");
            Finish(false);
            return;
        }

        AddChild(_roadRoot);

        bool ok = true;
        void Check(bool condition, string message) {
            if (condition) {
                GD.Print($"[ok] {message}");
            } else {
                ok = false;
                GD.PrintErr($"[FAIL] {message}");
            }
        }

        var main = _roadRoot.GetNodeOrNull<MeshInstance3D>("road_mesh");
        var patch = _roadRoot.GetNodeOrNull<MeshInstance3D>("road_transition");
        Check(main != null, "main road surface exists");
        Check(patch != null, "road_transition surface exists");

        if (main?.Mesh is ArrayMesh mainMesh && patch?.Mesh is ArrayMesh patchMesh) {
            var mainArrays = mainMesh.SurfaceGetArrays(0);
            var patchArrays = patchMesh.SurfaceGetArrays(0);
            var mainVertices = mainArrays[(int)Mesh.ArrayType.Vertex].AsVector3Array();
            var patchVertices = patchArrays[(int)Mesh.ArrayType.Vertex].AsVector3Array();
            var patchIndices = patchArrays[(int)Mesh.ArrayType.Index].AsInt32Array();
            var patchUvs = patchArrays[(int)Mesh.ArrayType.TexUV].AsVector2Array();

            Check(patchVertices.Length == 8, $"patch has 8 vertices (actual {patchVertices.Length})");
            Check(patchIndices.Length == 12, $"patch has 12 indices (actual {patchIndices.Length})");
            Check(mainVertices.Length >= 8, "main surface still keeps the source cross-sections");

            float maxDelta = 0f;
            for (int i = 0; i < Math.Min(8, Math.Min(mainVertices.Length, patchVertices.Length)); i++) {
                maxDelta = Math.Max(maxDelta, mainVertices[i].DistanceTo(patchVertices[i]));
            }
            Check(maxDelta < 1e-5f, $"patch vertices match the main surface (max delta {maxDelta:E2})");

            float expectedVStep = GameFlags.GetFlag(road.flag, (uint)MbdFile.Road.Flag.HalfRoadStep) ? 1f : 3f;
            Check(Math.Abs(patchUvs[0].Y) < 1e-5f && Math.Abs(patchUvs[4].Y - expectedVStep) < 1e-5f,
                $"patch UV uses per-column V step {expectedVStep} (actual {patchUvs[0].Y:F3}->{patchUvs[4].Y:F3})");

            if (patch.MaterialOverride is ShaderMaterial material) {
                Check(material.Shader != null, "patch uses a ShaderMaterial");
                Check(material.GetShaderParameter("use_over_texture").AsBool(), "over texture is enabled");
                Check(material.GetShaderParameter("use_mask_texture").AsBool(), "mask texture is enabled");
                Check(material.GetShaderParameter("albedo_texture").As<Texture2D>() != null,
                    "base asphalt texture is bound");
                Check(material.GetShaderParameter("over_texture").As<Texture2D>() != null,
                    "over asphalt texture is bound");
                Check(material.GetShaderParameter("mask_texture").As<Texture2D>() != null,
                    "transition mask is bound");
            } else {
                Check(false, "patch uses a ShaderMaterial");
            }

            var collision = _roadRoot.GetNodeOrNull<StaticBody3D>("road_transition_col");
            Check(collision != null && collision.GetChildCount() > 0, "patch collision shape exists");

            var centerInstance = _roadRoot.GetNodeOrNull<MeshInstance3D>("center");
            if (centerInstance?.Mesh is ArrayMesh centerMesh) {
                var centerVertices = centerMesh.SurfaceGetArrays(0)[(int)Mesh.ArrayType.Vertex].AsVector3Array();
                bool centerMatches = centerVertices.Length >= 4 && mainVertices.Length >= 8;
                if (centerMatches) {
                    for (int col = 0; col < 2; col++) {
                        centerMatches &= centerVertices[col * 2].DistanceTo(mainVertices[col * 4]) < 1e-5f;
                        centerMatches &= centerVertices[col * 2 + 1].DistanceTo(mainVertices[col * 4 + 2]) < 1e-5f;
                    }
                }
                Check(centerMatches, "center median inner edges match the carriageways");
            }

            // Rebuild without the feature: the main surface must gain back the first-column quad.
            OS.SetEnvironment("BUSDRIVER_ROAD_TRANSITION", "0");
            var baselineRoot = RoadMeshGenerator.BuildRoadSegment(mbd, road, originIndex);
            var baseline = baselineRoot?.GetNodeOrNull<MeshInstance3D>("road_mesh");
            if (baseline?.Mesh is ArrayMesh baselineMesh) {
                int baselineIndices = baselineMesh.SurfaceGetArrays(0)[(int)Mesh.ArrayType.Index].AsInt32Array().Length;
                int patchedIndices = mainArrays[(int)Mesh.ArrayType.Index].AsInt32Array().Length;
                Check(baselineIndices == patchedIndices + 12,
                    $"main surface drops exactly 12 indices (baseline {baselineIndices}, patched {patchedIndices})");
            }
            baselineRoot?.Free();
            OS.SetEnvironment("BUSDRIVER_ROAD_TRANSITION", "1");
        } else {
            Check(false, "main/patch meshes are ArrayMesh instances");
        }

        if (!_selfTest) {
            // The probe builds the whole road segment (terrain, kerbs, railings). For a readable
            // screenshot keep only the two surfaces under test.
            foreach (string name in new[] {
                         "terrainL", "terrainR", "side", "sidewalkL", "sidewalkR",
                         "railLeft", "railRight", "road_lines",
                     }) {
                _roadRoot.GetNodeOrNull<Node3D>(name)?.SetVisible(false);
            }

            if (OS.GetEnvironment("BUSDRIVER_ROAD_TRANSITION_DEBUG").Trim() is "1" or "true" or "yes") {
                foreach (Node child in _roadRoot.GetChildren()) {
                    GD.Print($"RoadTransitionTest child: {child.Name} ({(child is Node3D n3 ? n3.Visible : true)})");
                }
            }

            AddCameraAndLight(patch, mbd, road);
            string path = OS.GetEnvironment("BUSDRIVER_ROAD_TRANSITION_CAPTURE").Trim();
            if (!string.IsNullOrEmpty(path)) {
                _capturePath = path;
                _captureFrames = 30;
                string framesValue = OS.GetEnvironment("BUSDRIVER_ROAD_TRANSITION_CAPTURE_FRAMES").Trim();
                if (int.TryParse(framesValue, out int parsed) && parsed > 0) {
                    _captureFrames = parsed;
                }
            }
        } else {
            Finish(ok);
        }
    }

    public override void _Process(double delta) {
        if (_captureFrames < 0) {
            return;
        }

        _captureFrames--;
        if (_captureFrames > 0) {
            return;
        }

        _captureFrames = -1;
        var image = GetViewport().GetTexture().GetImage();
        image.SavePng(_capturePath);
        GD.Print($"RoadTransitionTest: captured {_capturePath}");
        Finish(true);
    }

    static bool TryResolveBoundary(MbdFile mbd, out uint originIndex, out MbdFile.Road? road) {
        string overrideValue = OS.GetEnvironment("BUSDRIVER_ROAD_TRANSITION_ORIGIN").Trim();
        if (uint.TryParse(overrideValue, out uint requested) && requested < mbd.originCount
            && mbd.origins[requested] is MbdFile.Road requestedRoad) {
            originIndex = requested;
            road = requestedRoad;
            return true;
        }

        for (uint i = 0; i < mbd.originCount; i++) {
            if (mbd.origins[i] is not MbdFile.Road current || current.startIndex >= mbd.nodes.Length) {
                continue;
            }

            var node = mbd.nodes[current.startIndex];
            uint candidate = node.backOrigin;
            if (candidate == uint.MaxValue || candidate >= mbd.originCount
                || mbd.origins[candidate] is not MbdFile.Road previous
                || previous.endIndex != current.startIndex
                || !RoadMaterialTransition.ShouldBuild(current, previous)) {
                continue;
            }

            // Prefer a regular road (not terrain-only) so the surface patch actually exists.
            if (GameFlags.GetFlag(current.flag, (uint)MbdFile.Road.Flag.Terrain)) {
                continue;
            }

            originIndex = i;
            road = current;
            return true;
        }

        originIndex = 0;
        road = null;
        return false;
    }

    void AddCameraAndLight(MeshInstance3D? patch, MbdFile mbd, MbdFile.Road road) {
        _camera = new Camera3D { Name = "Camera3D", Current = true, Fov = 60 };

        Vector3 start = FsVec.ToGodot(mbd.nodes[road.startIndex].position);
        Vector3 end = FsVec.ToGodot(mbd.nodes[road.endIndex].position);
        Vector3 forward = end - start;
        forward.Y = 0f;
        forward = forward.LengthSquared() > 1e-6f ? forward.Normalized() : Vector3.Forward;
        Vector3 side = forward.Cross(Vector3.Up).Normalized();
        Vector3 target = start + forward * 3f;
        Vector3 position = start - forward * 6f + side * 6f + Vector3.Up * 5f;
        _camera.LookAtFromPosition(position, target);
        AddChild(_camera);

        var light = new DirectionalLight3D {
            Name = "Sun",
            LightEnergy = 1.2f,
            ShadowEnabled = true,
        };
        light.RotationDegrees = new Vector3(-55, -35, 0);
        AddChild(light);

        var environment = new Godot.Environment {
            BackgroundMode = Godot.Environment.BGMode.Sky,
            Sky = new Sky { SkyMaterial = new ProceduralSkyMaterial() },
            AmbientLightSource = Godot.Environment.AmbientSource.Sky,
        };
        var world = new WorldEnvironment { Environment = environment };
        AddChild(world);
    }

    void Finish(bool ok) {
        GD.Print(ok ? "RoadTransitionTest PASS" : "RoadTransitionTest FAIL");
        GetTree().Quit(ok ? 0 : 1);
    }
}
