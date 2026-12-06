using System;
using System.Collections.Generic;
using Godot;

namespace BusDriver;

/// <summary>Collects triangle mesh data for road/world procedural geometry.</summary>
public sealed class MeshAccumulator {
    readonly List<Vector3> _vertices = [];
    readonly List<Vector2> _uvs = [];
    readonly List<Color> _colors = [];
    readonly List<int> _indices = [];
    Vector3[]? _normals;

    public int VertexCount => _vertices.Count;
    public int IndexCount => _indices.Count;
    public bool HasVertexColors => _colors.Count > 0;

    public void Add(Vector3 vertex) => _vertices.Add(vertex);

    public void AddUv(Vector2 uv) => _uvs.Add(uv);

    public void AddColor(Color color) => _colors.Add(color);

    public void AddTriangle(int a, int b, int c) {
        _indices.Add(a);
        _indices.Add(b);
        _indices.Add(c);
    }

    public Vector3 GetVertex(int index) => _vertices[index];

    public Vector2 GetUv(int index) => index >= 0 && index < _uvs.Count ? _uvs[index] : Vector2.Zero;

    public Color GetColor(int index) => index >= 0 && index < _colors.Count ? _colors[index] : Colors.White;

    public Vector3 GetNormal(int index) {
        if (_normals == null) {
            EnsureNormals();
        }

        return _normals != null && index >= 0 && index < _normals.Length ? _normals[index] : Vector3.Up;
    }

    /// <summary>Removes the first <paramref name="count"/> indices (road transition column replacement).</summary>
    public void TrimFirstIndices(int count) {
        if (count <= 0) {
            return;
        }

        _indices.RemoveRange(0, Math.Min(count, _indices.Count));
    }

    /// <summary>Computes the default per-vertex normals and stores them for later overrides.</summary>
    public void EnsureNormals() {
        _normals = BuildNormals();
    }

    /// <summary>Overrides one vertex normal (call <see cref="EnsureNormals"/> first).</summary>
    public void SetNormal(int index, Vector3 normal) {
        if (_normals == null || index < 0 || index >= _normals.Length) {
            return;
        }

        _normals[index] = normal.LengthSquared() > 1e-10f ? normal.Normalized() : Vector3.Up;
    }

    public ArrayMesh BuildArrayMesh() {
        while (_uvs.Count < _vertices.Count) {
            _uvs.Add(Vector2.Zero);
        }

        if (_colors.Count > 0) {
            while (_colors.Count < _vertices.Count) {
                _colors.Add(Colors.White);
            }
        }

        if (_normals == null) { _normals = BuildNormals(); }

        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = _vertices.ToArray();
        arrays[(int)Mesh.ArrayType.Normal] = _normals!;
        arrays[(int)Mesh.ArrayType.TexUV] = _uvs.ToArray();
        if (_colors.Count > 0) {
            arrays[(int)Mesh.ArrayType.Color] = _colors.ToArray();
        }
        arrays[(int)Mesh.ArrayType.Index] = _indices.ToArray();
        var mesh = new ArrayMesh();
        mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
        return mesh;
    }

    Vector3[] BuildNormals() {
        var normals = new Vector3[_vertices.Count];
        for (int i = 0; i + 2 < _indices.Count; i += 3) {
            int ia = _indices[i];
            int ib = _indices[i + 1];
            int ic = _indices[i + 2];
            if (ia < 0 || ia >= _vertices.Count
                || ib < 0 || ib >= _vertices.Count
                || ic < 0 || ic >= _vertices.Count) {
                continue;
            }

            var a = _vertices[ia];
            var b = _vertices[ib];
            var c = _vertices[ic];
            var normal = (c - a).Cross(b - a);
            if (normal.LengthSquared() < 1e-10f) {
                continue;
            }

            normals[ia] += normal;
            normals[ib] += normal;
            normals[ic] += normal;
        }

        for (int i = 0; i < normals.Length; i++) {
            normals[i] = normals[i].LengthSquared() > 1e-10f
                ? normals[i].Normalized()
                : Vector3.Up;
        }

        return normals;
    }
}
