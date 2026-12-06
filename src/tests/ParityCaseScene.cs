using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using BusDriver.Core;
using BusDriver.Core.fs;
using BusDriver.World;
using Godot;

namespace BusDriver;

/// <summary>
/// Headless parity dump: loads one MBD file (physical path), spawns every origin through the normal
/// origin handlers without chunk streaming, and writes the generated world-space mesh vertices to a
/// JSON file. Used by manual/recon tooling to compare against an original-game d3d9 capture.
///
/// Environment:
///   BUSDRIVER_PARITY_MAP   = physical path to the .mbd file (required)
///   BUSDRIVER_PARITY_DUMP  = output JSON path (required)
///   BUSDRIVER_PARITY_SIGNS = 1 to spawn road signs too (default 0 = bare road/terrain geometry)
///   BUSDRIVER_PARITY_MAX_ORIGINS = optional cap for very large maps (0 = all)
///   BUSDRIVER_PARITY_ONLY_ORIGINS = optional "12,34,56" allow-list (chain heads still pull in their chain)
/// </summary>
public partial class ParityCaseScene : Node3D {
    public override void _Ready() {
        // Diagnostic mode: dump every railing template's local mesh (no map needed).
        string railTemplatePath = OS.GetEnvironment("BUSDRIVER_PARITY_RAIL_TEMPLATES").Trim();
        if (railTemplatePath.Length > 0) {
            DumpRailingTemplates(railTemplatePath);
            GetTree().Quit(0);
            return;
        }

        string mapPath = OS.GetEnvironment("BUSDRIVER_PARITY_MAP").Trim();
        string dumpPath = OS.GetEnvironment("BUSDRIVER_PARITY_DUMP").Trim();
        if (mapPath.Length == 0 || dumpPath.Length == 0) {
            GD.PrintErr("ParityCaseScene: set BUSDRIVER_PARITY_MAP and BUSDRIVER_PARITY_DUMP.");
            GetTree().Quit(2);
            return;
        }

        bool spawnSigns = OS.GetEnvironment("BUSDRIVER_PARITY_SIGNS").Trim() is "1" or "yes" or "true";
        int maxOrigins = ParseInt(OS.GetEnvironment("BUSDRIVER_PARITY_MAX_ORIGINS"), 0);
        var onlyOrigins = ParseOriginSet(OS.GetEnvironment("BUSDRIVER_PARITY_ONLY_ORIGINS"));

        MbdFile mbd;
        try {
            mbd = MbdFile.FromBytes(File.ReadAllBytes(mapPath));
        } catch (Exception e) {
            GD.PrintErr($"ParityCaseScene: failed to read '{mapPath}': {e.Message}");
            GetTree().Quit(2);
            return;
        }

        var root = new Node3D { Name = "ParityRoot" };
        AddChild(root);

        int spawnedOrigins = 0;
        int spawnedNodes = 0;
        int vertices = 0;
        var json = new StringBuilder(1 << 20);
        json.Append("{\"map\":\"").Append(Escape(mapPath)).Append("\",\"originCount\":").Append(mbd.originCount)
            .Append(",\"origins\":[");

        uint limit = maxOrigins > 0 ? (uint)Math.Min(maxOrigins, (int)mbd.originCount) : mbd.originCount;
        for (uint i = 0; i < limit; i++) {
            if (onlyOrigins != null && !onlyOrigins.Contains(i)) {
                continue;
            }
            Origin origin = mbd.origins[i];
            IOriginHandler? handler = OriginHandlerRegistry.Get(origin.nodeType);
            if (handler == null) {
                continue;
            }

            var holder = new Node3D { Name = $"O{i}" };
            root.AddChild(holder);
            var ctx = new OriginSpawnContext {
                Mbd = mbd,
                Parent = holder,
                OriginIndex = i,
                ShowDebugMarkers = false,
                SpawnSigns = spawnSigns,
                SpawnMovers = false,
            };

            Node3D? spawned = null;
            try {
                spawned = handler.Spawn(ctx, origin);
            } catch (Exception e) {
                GD.PushWarning($"ParityCaseScene: origin {i} ({origin.nodeType}) failed: {e.Message}");
            }

            if (spawned == null) {
                holder.QueueFree();
                continue;
            }

            holder.AddChild(spawned);
            var meshes = new List<(string Name, List<Vector3> Points)>();
            CollectMeshes(holder, meshes);

            if (spawnedOrigins > 0) {
                json.Append(',');
            }

            json.Append("{\"index\":").Append(i)
                .Append(",\"type\":\"").Append(origin.nodeType).Append('"')
                .Append(",\"vertexCount\":").Append(SumVertices(meshes))
                .Append(",\"meshes\":[");
            for (int m = 0; m < meshes.Count; m++) {
                if (m > 0) {
                    json.Append(',');
                }

                var (name, points) = meshes[m];
                json.Append("{\"name\":\"").Append(Escape(name)).Append('"')
                    .Append(",\"vertexCount\":").Append(points.Count)
                    .Append(",\"aabb\":");
                AppendAabb(json, points);
                json.Append(",\"positions\":[");
                for (int v = 0; v < points.Count; v++) {
                    if (v > 0) {
                        json.Append(',');
                    }

                    Vector3 p = points[v];
                    json.Append(Format(p.X)).Append(',').Append(Format(p.Y)).Append(',').Append(Format(p.Z));
                }

                json.Append("]}");
            }

            json.Append("]}");

            spawnedOrigins++;
            spawnedNodes++;
            vertices += SumVertices(meshes);
        }

        json.Append("],\"spawnedOrigins\":").Append(spawnedOrigins)
            .Append(",\"spawnedNodes\":").Append(spawnedNodes)
            .Append(",\"vertices\":").Append(vertices)
            .Append('}');

        try {
            string? dir = Path.GetDirectoryName(dumpPath);
            if (!string.IsNullOrEmpty(dir)) {
                Directory.CreateDirectory(dir);
            }

            File.WriteAllText(dumpPath, json.ToString());
        } catch (Exception e) {
            GD.PrintErr($"ParityCaseScene: failed to write '{dumpPath}': {e.Message}");
            GetTree().Quit(2);
            return;
        }

        GD.Print($"ParityCaseScene: map={mapPath} origins={spawnedOrigins}/{mbd.originCount} " +
                 $"vertices={vertices} -> {dumpPath}");
        GetTree().Quit(0);
    }

    static void DumpRailingTemplates(string path) {
        var json = new StringBuilder(1 << 18);
        json.Append("{\"templates\":[");
        int count = RailingDefLoader.TemplateCount;
        for (int i = 0; i < count; i++) {
            RailingTemplate? t = RailingDefLoader.GetTemplate((ushort)i);
            if (t == null) {
                continue;
            }

            if (i > 0 && json.Length > 13) {
                json.Append(',');
            }

            json.Append("{\"rail\":").Append(i).Append(",\"scales\":{");
            bool firstScale = true;
            foreach (var (suffix, scale) in new[] { ("5", t.Scale5), ("15", t.Scale15) }) {
                if (!firstScale) {
                    json.Append(',');
                }

                firstScale = false;
                json.Append('"').Append(suffix).Append("\":{");
                bool firstRole = true;
                foreach (var (role, mesh) in new[] {
                             ("start", scale.Start), ("center", scale.Center), ("end", scale.End),
                         }) {
                    if (mesh == null) {
                        continue;
                    }

                    if (!firstRole) {
                        json.Append(',');
                    }

                    firstRole = false;
                    json.Append('"').Append(role).Append("\":{\"minZ\":").Append(Format(mesh.MinZ))
                        .Append(",\"lengthZ\":").Append(Format(mesh.LengthZ))
                        .Append(",\"vertices\":[");
                    for (int v = 0; v < mesh.Vertices.Length; v++) {
                        if (v > 0) {
                            json.Append(',');
                        }

                        Vec3 p = mesh.Vertices[v];
                        json.Append(Format((float)p.x)).Append(',').Append(Format((float)p.y)).Append(',')
                            .Append(Format((float)p.z));
                    }

                    json.Append("],\"triangles\":[");
                    for (int v = 0; v < mesh.Triangles.Length; v++) {
                        if (v > 0) {
                            json.Append(',');
                        }

                        json.Append(mesh.Triangles[v]);
                    }

                    json.Append("]}");
                }

                json.Append('}');
            }

            json.Append("}}");
        }

        json.Append("]}");
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) {
            Directory.CreateDirectory(dir);
        }

        File.WriteAllText(path, json.ToString());
        GD.Print($"ParityCaseScene: dumped railing templates ({count} slots) -> {path}");
    }

    static void CollectMeshes(Node node, List<(string Name, List<Vector3> Points)> outMeshes) {
        if (node is MeshInstance3D { Mesh: not null } mesh) {
            Transform3D xform = mesh.GlobalTransform;
            var points = new List<Vector3>(1024);
            int surfaces = mesh.Mesh.GetSurfaceCount();
            for (int s = 0; s < surfaces; s++) {
                Godot.Collections.Array arrays = mesh.Mesh.SurfaceGetArrays(s);
                Variant vertexArray = arrays[(int)Mesh.ArrayType.Vertex];
                if (vertexArray.VariantType != Variant.Type.PackedVector3Array) {
                    continue;
                }

                foreach (Vector3 v in vertexArray.AsVector3Array()) {
                    points.Add(xform * v);
                }
            }

            if (points.Count > 0) {
                outMeshes.Add((mesh.Name.ToString(), points));
            }
        }

        foreach (Node child in node.GetChildren()) {
            CollectMeshes(child, outMeshes);
        }
    }

    static int SumVertices(List<(string Name, List<Vector3> Points)> meshes) {
        int total = 0;
        foreach (var (_, points) in meshes) {
            total += points.Count;
        }

        return total;
    }

    static void AppendAabb(StringBuilder json, List<Vector3> points) {
        if (points.Count == 0) {
            json.Append("null");
            return;
        }

        Vector3 min = points[0];
        Vector3 max = points[0];
        foreach (Vector3 p in points) {
            min = new Vector3(MathF.Min(min.X, p.X), MathF.Min(min.Y, p.Y), MathF.Min(min.Z, p.Z));
            max = new Vector3(MathF.Max(max.X, p.X), MathF.Max(max.Y, p.Y), MathF.Max(max.Z, p.Z));
        }

        json.Append('[').Append(Format(min.X)).Append(',').Append(Format(min.Y)).Append(',').Append(Format(min.Z))
            .Append(',').Append(Format(max.X)).Append(',').Append(Format(max.Y)).Append(',').Append(Format(max.Z))
            .Append(']');
    }

    static string Format(float value) => value.ToString("G9", CultureInfo.InvariantCulture);

    static int ParseInt(string text, int fallback) =>
        int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) ? value : fallback;

    /// <summary>Parses "12,34,56" into a set; null/empty means "spawn every origin".</summary>
    static HashSet<uint>? ParseOriginSet(string text) {
        if (string.IsNullOrWhiteSpace(text)) {
            return null;
        }

        var set = new HashSet<uint>();
        foreach (string part in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
            if (uint.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint value)) {
                set.Add(value);
            }
        }
        return set.Count > 0 ? set : null;
    }

    static string Escape(string text) => text.Replace("\\", "\\\\").Replace("\"", "\\\"");
}
