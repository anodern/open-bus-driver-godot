using System;
using System.Collections.Generic;
using BusDriver.Core.world;

namespace BusDriver.Core.fs;

/// <summary>
/// Piece layout of one <c>building.def</c> model as the scheme generator consumes it. All lengths are
/// metres in model space; the builder decides which length field applies for the current mode.
/// </summary>
public readonly struct BuildingModelInfo {
    /// <summary>
    /// Continuous layout (<c>start</c>/<c>center</c>/<c>end</c>, resource type 6). Continuous
    /// buildings ignore <c>firstBuilding</c> and use the per-position group lengths below.
    /// </summary>
    public bool Continuous { get; }

    /// <summary>
    /// Composite model that has <c>top*</c> groups. It receives the full three look/variant layers
    /// (<c>base</c>/<c>top</c>/<c>acc</c>); a composite model without <c>top*</c> groups (city trees,
    /// single-variant façades) only receives the base layer.
    /// </summary>
    public bool HasTopGroups { get; }

    /// <summary>Number of looks declared by the model's PMD (used only when <see cref="FixedLook"/> is -1).</summary>
    public int LookCount { get; }

    /// <summary>Look pinned by <c>building.def</c>, or -1 when the model draws a random look per piece.</summary>
    public int FixedLook { get; }

    /// <summary>Natural piece length of a composite model (placement override or model Z span).</summary>
    public float CompositeSpan { get; }

    /// <summary>Z span of the continuous <c>start</c> group (falls back to <see cref="CenterSpan"/>).</summary>
    public float StartSpan { get; }

    /// <summary>Z span of the continuous <c>center</c> group (falls back to <see cref="StartSpan"/>).</summary>
    public float CenterSpan { get; }

    public BuildingModelInfo(
        bool continuous,
        bool hasTopGroups,
        int lookCount,
        int fixedLook,
        float compositeSpan,
        float startSpan,
        float centerSpan) {
        Continuous = continuous;
        HasTopGroups = hasTopGroups;
        LookCount = lookCount;
        FixedLook = fixedLook;
        CompositeSpan = compositeSpan;
        StartSpan = startSpan;
        CenterSpan = centerSpan;
    }

    /// <summary>Look/variant layers the original generator writes for this model (before No Acc).</summary>
    public int LookLayers => Continuous ? 3 : HasTopGroups ? 3 : 1;
}

/// <summary>One generated piece: model index, material looks, group variants and natural length.</summary>
public readonly struct BuildingSchemePiece {
    public int ModelIndex { get; }
    public byte BaseLook { get; }
    public byte TopLook { get; }
    public byte AccLook { get; }
    public byte BaseVariant { get; }
    public byte TopVariant { get; }
    public byte AccVariant { get; }
    public float NaturalLength { get; }

    public BuildingSchemePiece(
        int modelIndex,
        byte baseLook,
        byte topLook,
        byte accLook,
        byte baseVariant,
        byte topVariant,
        byte accVariant,
        float naturalLength) {
        ModelIndex = modelIndex;
        BaseLook = baseLook;
        TopLook = topLook;
        AccLook = accLook;
        BaseVariant = baseVariant;
        TopVariant = topVariant;
        AccVariant = accVariant;
        NaturalLength = naturalLength;
    }
}

/// <summary>Result of <see cref="BuildingSchemeGenerator.TryGenerate"/>.</summary>
public sealed class BuildingSchemeResult {
    public static readonly BuildingSchemeResult Empty =
        new([], 0f, 0f, false, 0);

    public BuildingSchemePiece[] Pieces { get; }

    /// <summary>Sum of the generated piece lengths (the denominator of <see cref="Ratio"/>).</summary>
    public float TotalNaturalLength { get; }

    /// <summary>Stretch ratio stored next to the piece list: edge length / <see cref="TotalNaturalLength"/>.</summary>
    public float Ratio { get; }

    public bool Continuous { get; }

    /// <summary>Look/variant layers actually written (3, 2 with No Acc, or 1 for single-layer models).</summary>
    public int Layers { get; }

    public BuildingSchemeResult(
        BuildingSchemePiece[] pieces,
        float totalNaturalLength,
        float ratio,
        bool continuous,
        int layers) {
        Pieces = pieces;
        TotalNaturalLength = totalNaturalLength;
        Ratio = ratio;
        Continuous = continuous;
        Layers = layers;
    }
}

/// <summary>
/// Deterministic piece-list generator for a building edge (scheme + seed + edge length).
///
/// <para>The scheme's model pool and the edge length drive how many pieces the edge receives; the
/// seed picks the model for every piece and, in composite mode, each piece's material look and
/// <c>base/top/acc</c> variant. The edge is filled until the accumulated natural length reaches the
/// edge length; a final piece whose overshoot exceeds 65 % of its own length is dropped, which is why
/// a stored stretch ratio can be greater than 1.</para>
///
/// <para><b>Continuous layouts</b> use the <c>start</c> span for the first piece of a run and the
/// <c>center</c> span for interior pieces. The last piece uses the center span when the remaining edge
/// has room for the larger of the two, otherwise it keeps the start span and ends the run.
/// <b>Composite layouts</b> always use the model's natural piece length. <c>firstBuilding</c> only
/// applies to a composite scheme (a continuous first model is ignored, as in the original).</para>
/// </summary>
public static class BuildingSchemeGenerator {
    /// <summary>Safety cap so a corrupt model length cannot hang the editor.</summary>
    const int MaxPieces = 4096;

    /// <summary>Share of a piece the run may overshoot before the piece is dropped.</summary>
    const float OvershootFraction = 0.65f;

    /// <summary>
    /// Generates one building edge.
    /// </summary>
    /// <param name="scheme">Selected <c>schemeN</c> (its model-index list is the candidate pool).</param>
    /// <param name="seed">MT19937 seed stored on the building origin.</param>
    /// <param name="edgeLength">Edge length in metres (the arc length stored on the origin).</param>
    /// <param name="firstBuilding">First-piece model override, or -1 for none.</param>
    /// <param name="firstLook">Material look of the first piece, or -1 for the default.</param>
    /// <param name="noAcc"><c>No Acc</c> (flag bit0): drop the accessory layer.</param>
    /// <param name="startCap">False when the edge continues a run at its first node.</param>
    /// <param name="endCap">False when the edge continues a run at its second node.</param>
    /// <param name="resolveModel">Model metadata lookup; null means the model is unavailable.</param>
    public static bool TryGenerate(
        BuildingSchemeDef? scheme,
        uint seed,
        float edgeLength,
        int firstBuilding,
        int firstLook,
        bool noAcc,
        bool startCap,
        bool endCap,
        Func<int, BuildingModelInfo?> resolveModel,
        out BuildingSchemeResult result,
        out string error) {
        result = BuildingSchemeResult.Empty;
        error = "";
        ArgumentNullException.ThrowIfNull(resolveModel);

        if (scheme == null || scheme.ModelIndices.Length == 0) {
            error = "building scheme has no models";
            return false;
        }

        int[] pool = scheme.ModelIndices;
        BuildingModelInfo? firstInfo = resolveModel(pool[0]);
        if (firstInfo == null) {
            error = $"scheme {scheme.Name}: model {pool[0]} is not available";
            return false;
        }

        bool continuous = firstInfo.Value.Continuous;
        int baseLayers = continuous ? 3 : firstInfo.Value.LookLayers;
        int layers = baseLayers > 1 && noAcc ? 2 : baseLayers;

        if (!(edgeLength > 0f)) {
            error = "building edge has no length";
            return false;
        }

        var rng = new Mt19937(seed);
        var pieces = new List<BuildingSchemePiece>();
        float accumulated = 0f;
        bool forceStop = false;

        while (true) {
            if (pieces.Count >= MaxPieces) {
                error = $"scheme {scheme.Name}: piece generation did not terminate";
                return false;
            }

            int modelIndex = -1;
            bool firstPiece = pieces.Count == 0;
            if (firstPiece && !continuous && firstBuilding >= 0) {
                BuildingModelInfo? overrideInfo = resolveModel(firstBuilding);
                if (overrideInfo is { Continuous: false }) {
                    modelIndex = firstBuilding;
                }
            }
            if (modelIndex < 0) {
                modelIndex = pool[(int)rng.NextBelow((uint)pool.Length)];
            }

            BuildingModelInfo? info = resolveModel(modelIndex);
            if (info == null) {
                error = $"scheme {scheme.Name}: model {modelIndex} is not available";
                return false;
            }

            float span;
            if (!continuous) {
                span = info.Value.CompositeSpan;
            } else if (firstPiece) {
                span = startCap ? info.Value.StartSpan : info.Value.CenterSpan;
            } else if (!endCap) {
                span = info.Value.CenterSpan;
            } else {
                float larger = MathF.Max(info.Value.StartSpan, info.Value.CenterSpan);
                if (edgeLength >= larger + accumulated) {
                    span = info.Value.CenterSpan;
                } else {
                    span = info.Value.StartSpan;
                    forceStop = true;
                }
            }

            if (!(span > 1e-4f)) {
                error = $"scheme {scheme.Name}: model {modelIndex} has no usable length";
                return false;
            }

            accumulated += span;
            if (edgeLength < accumulated
                && span * OvershootFraction < accumulated - edgeLength) {
                // The last piece overshoots too much: drop it and stretch the kept run instead.
                accumulated -= span;
                break;
            }

            pieces.Add(new BuildingSchemePiece(modelIndex, 0, 0, 0, 0, 0, 0, span));
            if (forceStop || edgeLength <= accumulated) {
                break;
            }
        }

        if (pieces.Count == 0) {
            error = $"scheme {scheme.Name}: no piece fits the edge length";
            return false;
        }

        if (!continuous) {
            ApplyCompositeLooksAndVariants(pieces, layers, firstBuilding, firstLook, rng, resolveModel);
        }

        var pieceArray = pieces.ToArray();
        float ratio = accumulated > 0f ? edgeLength / accumulated : 0f;
        result = new BuildingSchemeResult(pieceArray, accumulated, ratio, continuous, layers);
        return true;
    }

    /// <summary>
    /// Fills the composite look and variant bytes. The draw order matters: all looks are drawn
    /// layer-by-layer across the pieces first, then the variants, so changing one layer shifts the
    /// rest of the sequence exactly like the original generator.
    /// </summary>
    static void ApplyCompositeLooksAndVariants(
        List<BuildingSchemePiece> pieces,
        int layers,
        int firstBuilding,
        int firstLook,
        Mt19937 rng,
        Func<int, BuildingModelInfo?> resolveModel) {
        var looks = new byte[pieces.Count, 3];
        var variants = new byte[pieces.Count, 3];

        for (int layer = 0; layer < layers; layer++) {
            for (int i = 0; i < pieces.Count; i++) {
                int look;
                if (i == 0 && firstBuilding >= 0) {
                    // The authored first-piece look wins even when piece 0 fell back to a random model.
                    look = firstLook < 0 ? 0 : firstLook;
                } else {
                    BuildingModelInfo? info = resolveModel(pieces[i].ModelIndex);
                    if (info == null) {
                        look = 0;
                    } else if (info.Value.FixedLook >= 0) {
                        look = info.Value.FixedLook;
                    } else if (info.Value.LookCount > 0) {
                        look = (int)rng.NextBelow((uint)info.Value.LookCount);
                    } else {
                        look = 0;
                    }
                }

                looks[i, layer] = (byte)Math.Clamp(look, 0, byte.MaxValue);
            }
        }

        for (int layer = 0; layer < layers; layer++) {
            uint range = layer switch { 0 => 4u, 1 => 4u, _ => 5u };
            for (int i = 0; i < pieces.Count; i++) {
                variants[i, layer] = (byte)rng.NextBelow(range);
            }
        }

        for (int i = 0; i < pieces.Count; i++) {
            BuildingSchemePiece piece = pieces[i];
            pieces[i] = new BuildingSchemePiece(
                piece.ModelIndex,
                looks[i, 0],
                looks[i, 1],
                looks[i, 2],
                variants[i, 0],
                variants[i, 1],
                variants[i, 2],
                piece.NaturalLength);
        }
    }
}
