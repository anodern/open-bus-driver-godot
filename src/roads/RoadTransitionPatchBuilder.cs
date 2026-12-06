using Godot;

namespace BusDriver;

/// <summary>
/// Builds the first-column replacement patch for a road material change. The source mesh already
/// contains four vertices per cross-section (left inner/outer, right inner/outer); the patch copies
/// the first two cross-sections and connects them as two half-width quads.
/// </summary>
public static class RoadTransitionPatchBuilder {
    /// <summary>Vertices per road cross-section in the unified road surface layout.</summary>
    public const int ColumnVertices = 4;

    /// <summary>Two cross-sections, four vertices each.</summary>
    public const int VertexCount = ColumnVertices * 2;

    /// <summary>Two quads, six indices each.</summary>
    public const int IndexCount = 12;

    /// <summary>
    /// Builds the patch from the first <see cref="VertexCount"/> vertices of <paramref name="source"/>.
    /// UV and normals are copied so the asphalt and the mask stay continuous with the road surface.
    /// </summary>
    public static MeshAccumulator? Build(MeshAccumulator source) {
        if (source.VertexCount < VertexCount) {
            return null;
        }

        var patch = new MeshAccumulator();
        for (int i = 0; i < VertexCount; i++) {
            patch.Add(source.GetVertex(i));
            patch.AddUv(source.GetUv(i));
            if (source.HasVertexColors) {
                patch.AddColor(source.GetColor(i));
            }
        }

        // Left half: column 0 (0,1) -> column 1 (4,5).
        patch.AddTriangle(4, 0, 1);
        patch.AddTriangle(4, 1, 5);
        // Right half: column 0 (2,3) -> column 1 (6,7).
        patch.AddTriangle(7, 3, 2);
        patch.AddTriangle(7, 2, 6);

        patch.EnsureNormals();
        for (int i = 0; i < VertexCount; i++) {
            patch.SetNormal(i, source.GetNormal(i));
        }

        return patch;
    }
}
