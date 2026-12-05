using System;
using System.Collections.Generic;
using BusDriver.Core.fs;

namespace BusDriver.Smoke;

/// <summary>
/// Checks for <see cref="BuildingSchemeGenerator"/> / <see cref="BuildingSchemeBuilder"/>:
/// the deterministic piece list of one building edge (scheme pool + MT19937 seed + edge length),
/// its fill/overshoot rule, continuous start/center/end spans, No Acc layer trimming and the
/// first-piece override.
///
/// <para>The four fixed cases mirror the B3 parity map, which was authored in the original editor:
/// scheme 0 (<c>newyork2</c>, 50 m piece) with seeds 1-4 and lengths 20/40/60/80. The expected model/add
/// bytes below are exactly the ones the original editor saved, so they lock the RNG draw order, the
/// look/variant ranges and the first-piece rules.</para>
/// </summary>
internal static class BuildingSchemeTests {
    sealed class Checker {
        public int Checks;
        public int Failures;

        public void Check(bool ok, string message) {
            Checks++;
            if (!ok) {
                Failures++;
                Console.WriteLine($"  FAIL {message}");
            }
        }
    }

    public static int Run(MbdFile? map) {
        var checker = new Checker();
        RunSynthetic(checker);
        if (BuildingDefLoader.HasCatalog) {
            RunEditorAuthoredCases(checker);
        } else {
            Console.WriteLine("BuildingSchemeTest: building.def unavailable, editor-authored cases skipped");
        }

        if (map != null) {
            RunBus1Aggregate(checker, map);
        }

        Console.WriteLine($"BuildingSchemeTest checks={checker.Checks} failures={checker.Failures}" +
                          (map == null ? " (no map data)" : ""));
        return checker.Failures == 0 ? 0 : 1;
    }

    // ------------------------------------------------------------------ original editor output

    /// <summary>
    /// Four records copied byte-for-byte from the B3 map (authored with the original editor): scheme 0
    /// (<c>newyork2.pmd</c>, 50 m piece) with seeds 1-4 and lengths 20/40/60/80. They pin the whole
    /// pipeline down to the model look bytes and the base/top/acc variant bytes.
    /// </summary>
    static void RunEditorAuthoredCases(Checker checker) {
        (uint Seed, float Length, byte[][] Models, byte[][] Adds)[] cases = {
            (1u, 20f, new[] { new byte[] { 2, 3, 2, 3 } }, new[] { new byte[] { 0, 0, 1, 0 } }),
            (2u, 40f, new[] { new byte[] { 2, 0, 0, 3 } }, new[] { new byte[] { 2, 3, 2, 0 } }),
            (3u, 60f, new[] { new byte[] { 2, 2, 3, 1 } }, new[] { new byte[] { 0, 2, 2, 0 } }),
            (4u, 80f, new[]
            {
                new byte[] { 2, 2, 3, 2 },
                new byte[] { 2, 0, 3, 2 },
            }, new[]
            {
                new byte[] { 2, 0, 4, 0 },
                new byte[] { 2, 0, 1, 0 },
            }),
        };

        BuildingSchemeDef? scheme = BuildingDefLoader.GetScheme(0);
        checker.Check(scheme is { Enabled: true }, "B3: building.def scheme 0 is available");
        if (scheme == null) {
            return;
        }

        foreach (var (seed, length, expectedModels, expectedAdds) in cases) {
            bool ok = BuildingSchemeGenerator.TryGenerate(
                scheme, seed, length, -1, -1, noAcc: false, startCap: true, endCap: true,
                BuildingModelCatalog.Resolve, out BuildingSchemeResult result, out string error);
            checker.Check(ok, $"B3: seed {seed}, {length:F0} m generates ({error})");
            if (!ok) {
                continue;
            }

            BuildingSchemeBuilder.ToMbdArrays(result, out MbdFile.Building.ModelData[] models,
                out MbdFile.Building.AddData[] adds);
            checker.Check(models.Length == expectedModels.Length,
                $"B3: seed {seed}, {length:F0} m piece count {models.Length}/{expectedModels.Length}");
            checker.Check(adds.Length == expectedAdds.Length,
                $"B3: seed {seed}, {length:F0} m add count {adds.Length}/{expectedAdds.Length}");

            bool modelsMatch = models.Length == expectedModels.Length;
            for (int i = 0; modelsMatch && i < models.Length; i++) {
                modelsMatch = models[i].modelNum == expectedModels[i][0]
                    && models[i].baseLook == expectedModels[i][1]
                    && models[i].topLook == expectedModels[i][2]
                    && models[i].accLook == expectedModels[i][3];
            }

            checker.Check(modelsMatch,
                $"B3: seed {seed}, {length:F0} m model bytes match the editor map ({Describe(models)})");

            bool addsMatch = adds.Length == expectedAdds.Length;
            for (int i = 0; addsMatch && i < adds.Length; i++) {
                addsMatch = adds[i].baseModel == expectedAdds[i][0]
                    && adds[i].topModel == expectedAdds[i][1]
                    && adds[i].accModel == expectedAdds[i][2]
                    && adds[i].unbyte == expectedAdds[i][3];
            }

            checker.Check(addsMatch,
                $"B3: seed {seed}, {length:F0} m variant bytes match the editor map ({Describe(adds)})");
        }
    }

    static string Describe(MbdFile.Building.ModelData[] models) {
        var parts = new List<string>(models.Length);
        foreach (var model in models) {
            parts.Add($"[{model.modelNum},{model.baseLook},{model.topLook},{model.accLook}]");
        }

        return string.Join(" ", parts);
    }

    static string Describe(MbdFile.Building.AddData[] adds) {
        var parts = new List<string>(adds.Length);
        foreach (var add in adds) {
            parts.Add($"[{add.baseModel},{add.topModel},{add.accModel},{add.unbyte}]");
        }

        return string.Join(" ", parts);
    }

    // ------------------------------------------------------------------ synthetic rules

    static void RunSynthetic(Checker checker) {
        var models = new Dictionary<int, BuildingModelInfo> {
            [10] = Composite(10f, hasTop: true, lookCount: 4),
            [20] = Composite(10f, hasTop: true, lookCount: 4),
            [30] = Composite(10f, hasTop: false, lookCount: 3),
            [40] = Continuous(12f, 8f),
        };
        var compositeScheme = new BuildingSchemeDef { Name = "synthetic-composite", ModelIndices = new[] { 10, 20 } };
        var singleScheme = new BuildingSchemeDef { Name = "synthetic-single", ModelIndices = new[] { 10 } };
        var flatScheme = new BuildingSchemeDef { Name = "synthetic-flat", ModelIndices = new[] { 30 } };
        var continuousScheme = new BuildingSchemeDef { Name = "synthetic-continuous", ModelIndices = new[] { 40 } };
        var missingScheme = new BuildingSchemeDef { Name = "synthetic-missing", ModelIndices = new[] { 999 } };

        // Fill rule: pieces are kept while the accumulated natural length is below the edge length.
        checker.Check(Generate(singleScheme, 7u, 25f, models, out var filled, out string fillError),
            $"synthetic: 25 m over 10 m pieces generates ({fillError})");
        if (filled != null) {
            checker.Check(filled.Pieces.Length == 3, $"synthetic: 25 m = 3 pieces (got {filled.Pieces.Length})");
            checker.Check(Math.Abs(filled.TotalNaturalLength - 30f) < 1e-4f,
                $"synthetic: 3 pieces total 30 m (got {filled.TotalNaturalLength})");
            checker.Check(Math.Abs(filled.Ratio - 25f / 30f) < 1e-4f,
                $"synthetic: ratio = edge / total ({filled.Ratio})");
        }

        // Overshoot: 20.1 m over 30 m overshoots by 9.9 m > 65 % of a 10 m piece, so the last piece
        // is dropped and the run stretches the kept pieces instead.
        checker.Check(Generate(singleScheme, 7u, 20.1f, models, out var dropped, out string dropError),
            $"synthetic: 20.1 m generates ({dropError})");
        if (dropped != null) {
            checker.Check(dropped.Pieces.Length == 2,
                $"synthetic: the >65 % overshoot piece is dropped (got {dropped.Pieces.Length} pieces)");
            checker.Check(Math.Abs(dropped.Ratio - 1.005f) < 1e-3f,
                $"synthetic: dropped run stretches (ratio {dropped.Ratio})");
        }

        // A single 10 m piece cannot cover 0.5 m without overshooting by more than 65 %: no piece fits.
        checker.Check(!Generate(singleScheme, 7u, 0.5f, models, out var tiny, out _),
            "synthetic: an edge shorter than the piece is rejected (no piece fits)");
        checker.Check(tiny == null, "synthetic: rejected edge has no result");

        // Determinism: same scheme/seed/length -> identical bytes; a different seed changes them.
        Generate(compositeScheme, 11u, 65f, models, out var first, out _);
        Generate(compositeScheme, 11u, 65f, models, out var second, out _);
        checker.Check(first != null && second != null && SamePieces(first, second),
            "synthetic: generation is deterministic for one seed");
        Generate(compositeScheme, 12u, 65f, models, out var otherSeed, out _);
        checker.Check(first != null && otherSeed != null && !SamePieces(first, otherSeed),
            "synthetic: a different seed changes the sequence");

        // No Acc trims the accessory layer (3 -> 2); the accessory look and variant stay zero.
        bool withAccOk = Generate(compositeScheme, 11u, 65f, models, out var withAcc, out _);
        bool noAccOk = Generate(compositeScheme, 11u, 65f, models, out var trimmed, out _, noAcc: true);
        checker.Check(withAccOk && noAccOk, "synthetic: No Acc generation succeeds");
        if (withAccOk && noAccOk && withAcc != null && trimmed != null) {
            checker.Check(withAcc.Layers == 3 && trimmed.Layers == 2,
                $"synthetic: No Acc uses 2 layers ({withAcc.Layers} -> {trimmed.Layers})");
            checker.Check(HasNonZeroAcc(withAcc), "synthetic: the 3-layer sequence writes accessories");
            checker.Check(!HasNonZeroAcc(trimmed), "synthetic: No Acc zeroes accessory look/variant bytes");
        }

        // Models without top groups only receive the base layer.
        checker.Check(Generate(flatScheme, 5u, 25f, models, out var flat, out _), "synthetic: 1-layer model generates");
        if (flat != null) {
            checker.Check(flat.Layers == 1, $"synthetic: flat model has one layer (got {flat.Layers})");
            bool upperZero = true;
            foreach (var piece in flat.Pieces) {
                if (piece.TopLook != 0 || piece.AccLook != 0 || piece.TopVariant != 0 || piece.AccVariant != 0) {
                    upperZero = false;
                }
            }
            checker.Check(upperZero, "synthetic: flat model writes no top/acc bytes");
        }

        // First Building: composite override wins for piece 0 and its look fills all look bytes.
        checker.Check(Generate(compositeScheme, 11u, 15f, models, out var withFirst, out _,
                firstBuilding: 20, firstLook: 3),
            "synthetic: First Building generation succeeds");
        if (withFirst != null) {
            var piece = withFirst.Pieces[0];
            checker.Check(piece.ModelIndex == 20, $"synthetic: piece 0 uses the First Building (got {piece.ModelIndex})");
            checker.Check(piece.BaseLook == 3 && piece.TopLook == 3 && piece.AccLook == 3,
                $"synthetic: First Building look fills the look bytes ({piece.BaseLook}/{piece.TopLook}/{piece.AccLook})");
        }

        // A continuous First Building model is ignored (the original only overrides non-continuous ones).
        checker.Check(Generate(compositeScheme, 11u, 15f, models, out var continuousFirst, out _,
                firstBuilding: 40),
            "synthetic: continuous First Building does not break generation");
        if (continuousFirst != null) {
            checker.Check(continuousFirst.Pieces.Length > 0 && continuousFirst.Pieces[0].ModelIndex != 40,
                "synthetic: a continuous First Building is not used as the composite piece model");
        }

        // Continuous caps: first piece start vs center, last piece center-vs-start fit.
        checker.Check(Generate(continuousScheme, 1u, 20f, models, out var startCapped, out _,
                startCap: true, endCap: true),
            "synthetic: continuous start-capped run generates");
        if (startCapped != null) {
            // 20 m: 12 m start piece, then the last piece has no room for max(start, center) + 12 m
            // (needs 24 m), so it keeps the start span and ends the run.
            checker.Check(startCapped.Pieces.Length == 2
                          && Near(startCapped.Pieces[0].NaturalLength, 12f)
                          && Near(startCapped.Pieces[1].NaturalLength, 12f)
                          && Near(startCapped.Ratio, 20f / 24f),
                $"synthetic: start-capped spans are 12 + 12 with ratio 20/24 (got {Spans(startCapped)}, {startCapped.Ratio})");
        }

        checker.Check(Generate(continuousScheme, 1u, 15f, models, out var continued, out _,
                startCap: false, endCap: true),
            "synthetic: continuous continuation generates");
        if (continued != null) {
            checker.Check(continued.Pieces.Length == 2
                          && Near(continued.Pieces[0].NaturalLength, 8f)
                          && Near(continued.Pieces[1].NaturalLength, 12f),
                $"synthetic: continuation starts with the center span and ends with the start span (got {Spans(continued)})");
        }

        checker.Check(Generate(continuousScheme, 1u, 15f, models, out var openEnd, out _,
                startCap: true, endCap: false),
            "synthetic: continuous open-ended run generates");
        if (openEnd != null) {
            checker.Check(openEnd.Pieces.Length == 2
                          && Near(openEnd.Pieces[0].NaturalLength, 12f)
                          && Near(openEnd.Pieces[1].NaturalLength, 8f),
                $"synthetic: open-ended run starts with the start span then uses centers (got {Spans(openEnd)})");
        }

        // Invalid input.
        checker.Check(!Generate(null, 1u, 10f, models, out _, out _), "synthetic: a null scheme is rejected");
        checker.Check(!Generate(missingScheme, 1u, 10f, models, out _, out string missingError),
            "synthetic: an unavailable pool model is rejected");
        checker.Check(missingError.Contains("999", StringComparison.Ordinal),
            $"synthetic: the missing model is named ({missingError})");
        checker.Check(!Generate(singleScheme, 1u, 0f, models, out _, out _), "synthetic: a zero-length edge is rejected");
    }

    // ------------------------------------------------------------------ shipped data

    static void RunBus1Aggregate(Checker checker, MbdFile map) {
        int buildings = 0, singlePool = 0, generationFailures = 0, countMismatches = 0;
        int continuousChecked = 0, continuousModelMismatch = 0;

        for (int i = 0; i < map.origins.Length; i++) {
            if (map.origins[i] is not MbdFile.Building building || building.models.Length == 0) {
                continue;
            }

            buildings++;
            BuildingSchemeDef? scheme = building.buildingNum <= int.MaxValue
                ? BuildingDefLoader.GetScheme((int)building.buildingNum)
                : null;
            bool single = scheme is { ModelIndices.Length: 1 };
            if (!BuildingSchemeBuilder.TryGenerateFor(map, building, out BuildingSchemeResult result,
                    out _)) {
                generationFailures++;
                continue;
            }

            if (!single) {
                continue;
            }

            singlePool++;
            if (result.Pieces.Length != building.models.Length) {
                countMismatches++;
                continue;
            }

            if (!result.Continuous) {
                continue;
            }

            continuousChecked++;
            bool sameModels = true;
            for (int k = 0; k < result.Pieces.Length; k++) {
                var stored = building.models[k];
                var piece = result.Pieces[k];
                if (stored.modelNum != piece.ModelIndex || stored.baseLook != 0
                    || stored.topLook != 0 || stored.accLook != 0) {
                    sameModels = false;
                    break;
                }
            }

            if (!sameModels || building.adds.Length != 0) {
                continuousModelMismatch++;
            }
        }

        checker.Check(buildings > 3000, $"bus1: building records loaded ({buildings})");
        checker.Check(generationFailures == 0,
            $"bus1: every stored building generates a piece list (failures={generationFailures})");
        // A handful of shipped records carry a piece list from an older scheme/length (the map was
        // baked before the scheme field was finalised), so allow a small number of exceptions.
        checker.Check(countMismatches <= 20,
            $"bus1: single-model schemes reproduce the stored piece count (mismatches={countMismatches}/{singlePool})");
        checker.Check(continuousModelMismatch == 0,
            $"bus1: continuous piece lists carry no looks/adds (mismatches={continuousModelMismatch}/{continuousChecked})");
    }

    // ------------------------------------------------------------------ helpers

    static BuildingModelInfo Composite(float span, bool hasTop, int lookCount) =>
        new(false, hasTop, lookCount, -1, span, 0f, 0f);

    static BuildingModelInfo Continuous(float startSpan, float centerSpan) =>
        new(true, false, 1, -1, 0f, startSpan, centerSpan);

    static bool Generate(
        BuildingSchemeDef? scheme,
        uint seed,
        float length,
        Dictionary<int, BuildingModelInfo> models,
        out BuildingSchemeResult? result,
        out string error,
        bool noAcc = false,
        int firstBuilding = -1,
        int firstLook = -1,
        bool startCap = true,
        bool endCap = true) {
        bool ok = BuildingSchemeGenerator.TryGenerate(
            scheme, seed, length, firstBuilding, firstLook, noAcc, startCap, endCap,
            index => models.TryGetValue(index, out BuildingModelInfo info) ? info : null,
            out BuildingSchemeResult generated, out error);
        result = ok ? generated : null;
        return ok;
    }

    static bool SamePieces(BuildingSchemeResult a, BuildingSchemeResult b) {
        if (a.Pieces.Length != b.Pieces.Length) {
            return false;
        }

        for (int i = 0; i < a.Pieces.Length; i++) {
            var x = a.Pieces[i];
            var y = b.Pieces[i];
            if (x.ModelIndex != y.ModelIndex || x.BaseLook != y.BaseLook || x.TopLook != y.TopLook
                || x.AccLook != y.AccLook || x.BaseVariant != y.BaseVariant
                || x.TopVariant != y.TopVariant || x.AccVariant != y.AccVariant
                || !Near(x.NaturalLength, y.NaturalLength)) {
                return false;
            }
        }

        return true;
    }

    static bool HasNonZeroAcc(BuildingSchemeResult result) {
        foreach (var piece in result.Pieces) {
            if (piece.AccLook != 0 || piece.AccVariant != 0) {
                return true;
            }
        }

        return false;
    }

    static bool Near(float a, float b) => Math.Abs(a - b) < 1e-4f;

    static string Spans(BuildingSchemeResult result) {
        var parts = new List<string>(result.Pieces.Length);
        foreach (var piece in result.Pieces) {
            parts.Add(piece.NaturalLength.ToString("F1"));
        }

        return string.Join("+", parts);
    }
}
