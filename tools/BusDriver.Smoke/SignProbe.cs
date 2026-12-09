using System;
using System.Collections.Generic;
using System.Linq;
using BusDriver.Core;
using BusDriver.Core.fs;
using BusDriver.Core.world;

namespace BusDriver.Smoke;

/// <summary>
/// MBD road-sign data probe: statistics over every <c>Road.signs[]</c> record, per-origin dumps and
/// PMD/PMG structure dumps for the sign models.
/// Usage: <c>--sign-probe [stats|all|&lt;originIndex&gt;|pmd &lt;path&gt;]</c>
/// </summary>
internal static class SignProbe {
    public static int Run(string[] args) {
        GamePaths.MountGameData();
        if (!GamePaths.ValidateBase(out _)) {
            return 1;
        }

        var mbd = new MbdFile("/map/bus1.mbd");
        string mode = args.Length > 1 ? args[1] : "stats";

        if (mode == "pmd") {
            DumpPmd(args.Length > 2 ? args[2] : "/model/sign/traffic/big_road9.pmd");
            return 0;
        }

        if (mode == "all") {
            for (uint i = 0; i < mbd.originCount; i++) {
                if (mbd.origins[i] is MbdFile.Road road && road.signCount > 0) {
                    DumpRoad(mbd, i, road);
                }
            }
            return 0;
        }

        if (uint.TryParse(mode, out uint originIndex)) {
            if (originIndex >= mbd.originCount || mbd.origins[originIndex] is not MbdFile.Road road) {
                Console.WriteLine($"origin {originIndex}: not a road");
                return 2;
            }
            DumpRoad(mbd, originIndex, road);
            return 0;
        }

        if (mode == "anomalies") {
            DumpAnomalies(mbd);
            return 0;
        }

        if (mode == "models") {
            DumpSignModels();
            return 0;
        }

        if (mode == "offsets") {
            DumpOffsetOutliers(mbd);
            return 0;
        }

        if (mode == "roadsides") {
            DumpRoadSideModels(mbd);
            return 0;
        }

        if (mode == "furniture") {
            DumpRandomFurniture(mbd);
            return 0;
        }

        if (mode == "tangents") {
            DumpTangentStats(mbd);
            return 0;
        }

        if (mode == "place") {
            DumpPlacements(mbd);
            return 0;
        }

        if (mode == "overlay") {
            DumpOverlayResolution(mbd);
            return 0;
        }

        if (mode == "slope") {
            DumpSlopeSigns(mbd);
            return 0;
        }

        if (mode == "stats") {
            DumpStats(mbd);
            return 0;
        }

        Console.WriteLine("usage: --sign-probe [stats|all|models|anomalies|place|overlay|roadsides|furniture|tangents|slope|<originIndex>|pmd <path>]");
        return 2;
    }

    /// <summary>
    /// Every sign.def model plus the four overlay models: PMD look/material chain down to the texture,
    /// PMG locator names/positions, mesh AABBs and per-look material override table.
    /// </summary>
    static void DumpSignModels() {
        SignDefLoader.EnsureLoaded();
        for (int i = 0; i < SignDefLoader.Count; i++) {
            var entry = SignDefLoader.GetSign((uint)i);
            if (entry == null || string.IsNullOrWhiteSpace(entry.ModelPath)) {
                continue;
            }
            Console.WriteLine($"sign{i,2} board={entry.BoardKind,2} fall={(entry.Fall ? "T" : "F")} short={(entry.Short ? "T" : "F")} " +
                              $"nocollide={(entry.NoCollide ? "T" : "F")} decal={OrDefault(entry.DecalMaterial)} " +
                              $"size=[{string.Join(",", entry.DecalSize)}] off=[{string.Join(",", entry.DecalOffset)}] " +
                              $"model={entry.ModelPath}");
            if (!GamePaths.Vfs.Exists(entry.ModelPath)) {
                Console.WriteLine("  MISSING PMD");
                continue;
            }
            DumpPmdSummary(entry.ModelPath);
        }
        foreach (string overlay in new[] { "/model/sign/overlay/city.pmd", "/model/sign/overlay/road.pmd", "/model/sign/overlay/dir.pmd", "/model/sign/overlay/arrow.pmd" }) {
            Console.WriteLine($"overlay {overlay}");
            DumpPmdSummary(overlay, dumpAllLooks: true);
        }
    }

    static string OrDefault(string text) => string.IsNullOrEmpty(text) ? "-" : text;

    static void DumpPmdSummary(string path, bool dumpAllLooks = false) {
        PmdFile pmd;
        try {
            pmd = Cache.LoadPmd(path);
        } catch (Exception e) {
            Console.WriteLine($"  load failed: {e.Message}");
            return;
        }
        var groups = pmd.pmgFile.groups ?? [];
        var locators = pmd.pmgFile.locators ?? [];
        Console.WriteLine($"  looks={pmd.lookCount} mats={pmd.materialCount} meshes={pmd.pmgFile.meshes.Length} " +
                          $"groups=[{string.Join(",", groups.Select(g => Token.GetString(g.name.Value)))}]");
        if (locators.Length > 0) {
            Console.Write("  locators:");
            foreach (var locator in locators) {
                Console.Write($" {Token.GetString(locator.name.Value)}@({locator.position.x:F2},{locator.position.y:F2},{locator.position.z:F2})");
            }
            Console.WriteLine();
        }
        for (int m = 0; m < pmd.pmgFile.meshes.Length; m++) {
            var mesh = pmd.pmgFile.meshes[m];
            var min = new Vec3(float.MaxValue, float.MaxValue, float.MaxValue);
            var max = new Vec3(float.MinValue, float.MinValue, float.MinValue);
            foreach (var v in mesh.vertex) {
                min.x = MathF.Min(min.x, v.x); min.y = MathF.Min(min.y, v.y); min.z = MathF.Min(min.z, v.z);
                max.x = MathF.Max(max.x, v.x); max.y = MathF.Max(max.y, v.y); max.z = MathF.Max(max.z, v.z);
            }
            Console.WriteLine($"    mesh{m} matSlot={mesh.material} tris={mesh.triangleCount} " +
                              $"aabb=({min.x:F2},{min.y:F2},{min.z:F2})..({max.x:F2},{max.y:F2},{max.z:F2}) " +
                              $"size=({max.x - min.x:F2},{max.y - min.y:F2},{max.z - min.z:F2})");
        }
        int lookLimit = dumpAllLooks ? (int)pmd.lookCount : Math.Min(2, (int)pmd.lookCount);
        for (uint look = 0; look < lookLimit; look++) {
            string lookName = Token.GetString(pmd.looks[look].Value);
            Console.Write($"    look{look} '{lookName}':");
            for (uint mat = 0; mat < pmd.materialCount; mat++) {
                var matPath = PmdMatPath(pmd, pmd.matrialOffsets[look * pmd.materialCount + mat]);
                Console.Write($" [{mat}]'{matPath}'");
                if (dumpAllLooks && matPath.EndsWith(".mat")) {
                    Console.Write($"->texture{{{ResolveMatTexture(matPath)}}}");
                }
            }
            Console.WriteLine();
        }
        if (dumpAllLooks && pmd.pmgFile.meshes.Length > 0) {
            var mesh = pmd.pmgFile.meshes[0];
            Console.Write("    quadVertices:");
            foreach (var v in mesh.vertex) {
                Console.Write($" ({v.x:F2},{v.y:F2},{v.z:F2})");
            }
            Console.WriteLine();
        }
    }

    static string ResolveMatTexture(string matPath) {
        try {
            using var stream = GamePaths.Vfs.OpenRead(matPath);
            using var reader = new System.IO.StreamReader(stream);
            string text = reader.ReadToEnd();
            foreach (string line in text.Split('\n')) {
                string trimmed = line.Trim();
                if (trimmed.StartsWith("texture[0]")) {
                    int firstQuote = trimmed.IndexOf('"');
                    int lastQuote = trimmed.LastIndexOf('"');
                    if (firstQuote >= 0 && lastQuote > firstQuote) {
                        return trimmed.Substring(firstQuote + 1, lastQuote - firstQuote - 1);
                    }
                }
            }
        } catch {
            return "?";
        }
        return "?";
    }

    sealed class SignTypeStats {
        public int Count;
        public SignDefEntry? Def;
        public readonly SortedSet<uint> Flags = [];
        public readonly SortedDictionary<uint, int> FlagCounts = [];
        public float OffsetMin = float.MaxValue, OffsetMax = float.MinValue;
        public float PosCoefMin = float.MaxValue, PosCoefMax = float.MinValue;
        public int HeightNonZero, RotationNonZero;
        public readonly float[] HeightValues = [0, 0, 0, 0, 0];
        public readonly float[] RotationValues = [0, 0, 0, 0, 0];
        public readonly int[] NonZeroSub = new int[9]; // [board*3 + field], fields: road,text1,text2
        public readonly SortedDictionary<string, int> Tokens = [];
    }

    /// <summary>
    /// Flags sign records that contradict <c>sign.def</c>'s board-count column: text tokens on boards
    /// beyond the declared count, or missing tokens inside it. Also prints the flag set per case so
    /// board/flag semantics can be checked against a small, reviewable list.
    /// </summary>
    static void DumpAnomalies(MbdFile mbd) {
        int flagged = 0;
        for (uint i = 0; i < mbd.originCount; i++) {
            if (mbd.origins[i] is not MbdFile.Road road || road.signs == null) {
                continue;
            }
            foreach (var sign in road.signs) {
                var def = SignDefLoader.GetSign(sign.signNum);
                if (def == null) {
                    continue;
                }
                var subs = new[] { sign.data1, sign.data2, sign.data3 };
                int declared = def.BoardKind;
                int withCity = 0;
                for (int b = 0; b < 3; b++) {
                    if (subs[b].text1.Value != 0) {
                        withCity++;
                    }
                }
                bool unexpected = declared switch {
                    > 0 => withCity != declared,
                    _ => withCity != 0,
                };
                if (!unexpected) {
                    continue;
                }
                flagged++;
                Console.WriteLine($"origin {i} signNum={sign.signNum} board={declared} flag=0x{sign.flag:X8} " +
                                  $"withCity={withCity} offset={sign.offset:F2} posCoef={sign.posCoef:F3} " +
                                  $"tokens=[{string.Join(",", subs.Select(s => s.text1.Value == 0 ? "-" : Token.GetString(s.text1.Value)))}]");
            }
        }
        Console.WriteLine($"anomalies={flagged}");
    }

    /// <summary>
    /// Compares every sign's lateral <c>offset</c> against the owning road's geometric half width
    /// (roadSize + roadOffset) and its outer edge (plus sidewalk width on CityRoad). Prints the
    /// outlier table (offset beyond the outer edge) so the offset unit/side convention can be judged.
    /// </summary>
    static void DumpOffsetOutliers(MbdFile mbd) {
        var inPavement = 0;
        var onSidewalk = 0;
        var beyondOuter = 0;
        var outliers = new List<string>();
        for (uint i = 0; i < mbd.originCount; i++) {
            if (mbd.origins[i] is not MbdFile.Road road || road.signs == null) {
                continue;
            }
            var look = RoadDefLoader.GetLook(road.roadNum);
            float halfWidth = look.roadSize + look.roadOffset;
            bool city = GameFlags.GetFlag(road.flag, (uint)MbdFile.Road.Flag.CityRoad);
            float sidewalk = city ? MathF.Max(0f, MathF.Max(road.SidewalkWidthL, road.SidewalkWidthR)) : 0f;
            float outer = halfWidth + sidewalk;
            var start = road.startIndex < mbd.nodeCount ? mbd.nodes[road.startIndex] : null;
            var end = road.endIndex < mbd.nodeCount ? mbd.nodes[road.endIndex] : null;
            float length = start != null && end != null
                ? MathF.Sqrt(
                    (start.position.x - end.position.x) * (start.position.x - end.position.x) +
                    (start.position.y - end.position.y) * (start.position.y - end.position.y) +
                    (start.position.z - end.position.z) * (start.position.z - end.position.z))
                : 0f;
            foreach (var sign in road.signs) {
                float absOffset = MathF.Abs(sign.offset);
                if (absOffset <= halfWidth) {
                    inPavement++;
                } else if (absOffset <= outer) {
                    onSidewalk++;
                } else {
                    beyondOuter++;
                    var entry = SignDefLoader.GetSign(sign.signNum);
                    outliers.Add($"origin={i,5} sign{sign.signNum,2} look={look.name,-24} half={halfWidth,5:F1} " +
                                 $"outer={outer,5:F1} offset={sign.offset,8:F2} posCoef={sign.posCoef:F3} len={length,7:F1} " +
                                 $"flag=0x{sign.flag:X8} model={entry?.ModelPath}");
                }
            }
        }
        Console.WriteLine($"signs in pavement={inPavement} sidewalk={onSidewalk} beyond outer edge={beyondOuter}");
        Console.WriteLine("outliers (|offset| > halfWidth + sidewalk):");
        foreach (string line in outliers) {
            Console.WriteLine("  " + line);
        }
    }

    /// <summary>
    /// Road-side model spec stored in every road record (<c>RoadData.modelNum/modelOffset/modelDistance</c>
    /// on both sides). The engine turns these into extra sign instances at load time.
    /// </summary>
    static void DumpRoadSideModels(MbdFile mbd) {
        var modelNumHist = new SortedDictionary<ushort, int>();
        var distanceHist = new SortedDictionary<ushort, int>();
        var offsetValues = new SortedDictionary<short, int>();
        var byLook = new SortedDictionary<string, SortedDictionary<string, int>>();
        int roads = 0, sidesWithModel = 0, sidesNone = 0;
        var samples = new List<string>();
        for (uint i = 0; i < mbd.originCount; i++) {
            if (mbd.origins[i] is not MbdFile.Road road) {
                continue;
            }
            roads++;
            var look = RoadDefLoader.GetLook(road.roadNum);
            DumpSide(i, "L", road.dataLeft);
            DumpSide(i, "R", road.dataRight);
            AddLook(look.name, "L", road.dataLeft);
            AddLook(look.name, "R", road.dataRight);
        }
        Console.WriteLine($"roads={roads} sidesWithModel={sidesWithModel} sidesNone={sidesNone}");
        Console.WriteLine("modelNum histogram:");
        foreach (var (num, count) in modelNumHist) {
            var entry = SignDefLoader.GetSign(num);
            Console.WriteLine($"  modelNum={num,3} x{count,4} '{(entry?.ModelPath ?? "?")}'");
        }
        Console.WriteLine("modelDistance histogram:");
        foreach (var (distance, count) in distanceHist) {
            Console.WriteLine($"  modelDistance={distance} x{count}");
        }
        Console.WriteLine("modelOffset values (top 30):");
        foreach (var (offset, count) in offsetValues.Take(30)) {
            Console.WriteLine($"  modelOffset={offset} x{count}");
        }
        Console.WriteLine($"samples (first {samples.Count}):");
        foreach (string sample in samples) {
            Console.WriteLine("  " + sample);
        }
        Console.WriteLine("per look (modelNum/offsetCm/distanceCm):");
        foreach (var (lookName, sides) in byLook) {
            Console.WriteLine($"  {lookName}: {string.Join(", ", sides.Select(kv => $"{kv.Key} x{kv.Value}"))}");
        }

        void AddLook(string lookName, string side, MbdFile.RoadData data) {
            if (data.modelNum == 0xFFFF) {
                return;
            }
            if (!byLook.TryGetValue(lookName, out var sides)) {
                sides = new SortedDictionary<string, int>();
                byLook[lookName] = sides;
            }
            string key = $"{side}:m{data.modelNum}/o{data.modelOffset}/d{data.modelDistance}";
            sides[key] = sides.GetValueOrDefault(key) + 1;
        }

        void DumpSide(uint origin, string side, MbdFile.RoadData data) {
            if (data.modelNum == 0xFFFF) {
                sidesNone++;
                return;
            }
            sidesWithModel++;
            modelNumHist[data.modelNum] = modelNumHist.GetValueOrDefault(data.modelNum) + 1;
            distanceHist[data.modelDistance] = distanceHist.GetValueOrDefault(data.modelDistance) + 1;
            offsetValues[data.modelOffset] = offsetValues.GetValueOrDefault(data.modelOffset) + 1;
            if (samples.Count < 40) {
                samples.Add($"origin={origin,5} side={side} modelNum={data.modelNum,3} " +
                            $"offset={data.modelOffset,6} distance={data.modelDistance} " +
                            $"terrType={data.terrType} sidewalk={data.sidewalk}");
            }
        }
    }

    /// <summary>
    /// Checks whether the stored <c>road.tangent</c> (used as the Bezier control length) equals the
    /// straight node distance, which decides the road-curve parameterisation used for sign placement.
    /// </summary>
    static void DumpTangentStats(MbdFile mbd) {
        int count = 0;
        int equal = 0;
        float worstRel = 0f;
        var buckets = new SortedDictionary<int, int>();
        for (uint i = 0; i < mbd.originCount; i++) {
            if (mbd.origins[i] is not MbdFile.Road road) {
                continue;
            }
            if (road.startIndex >= mbd.nodeCount || road.endIndex >= mbd.nodeCount) {
                continue;
            }
            var a = mbd.nodes[road.startIndex].position;
            var b = mbd.nodes[road.endIndex].position;
            float dx = b.x - a.x, dy = b.y - a.y, dz = b.z - a.z;
            float distance = MathF.Sqrt(dx * dx + dy * dy + dz * dz);
            if (distance < 1e-3f) {
                continue;
            }
            count++;
            float rel = MathF.Abs(road.tangent - distance) / distance;
            if (rel < 1e-5f) {
                equal++;
            }
            worstRel = MathF.Max(worstRel, rel);
            int bucket = Math.Min(20, (int)MathF.Floor(rel * 100f));
            buckets[bucket] = buckets.GetValueOrDefault(bucket) + 1;
        }
        Console.WriteLine($"roads={count} tangent==distance: {equal} worstRel={worstRel:F5}");
        foreach (var (bucket, n) in buckets) {
            Console.WriteLine($"  rel [{bucket}%,{bucket + 1}%) x{n}");
        }
    }

    /// <summary>
    /// Resolves every sign through <see cref="SignPlacement"/> and prints tolerance checks plus the
    /// placements of the two reference roads (origin 18 gantry, origin 26 lamp/boards/barrels).
    /// </summary>
    static void DumpPlacements(MbdFile mbd) {
        int count = 0, invalid = 0;
        float minY = float.MaxValue, maxY = float.MinValue;
        for (uint i = 0; i < mbd.originCount; i++) {
            if (mbd.origins[i] is not MbdFile.Road road || road.signs == null) {
                continue;
            }
            try {
                foreach (var sign in road.signs) {
                    var frame = SignPlacement.ResolveSignFrame(mbd, road, sign);
                    var start = mbd.nodes[road.startIndex].position;
                    var end = mbd.nodes[road.endIndex].position;
                    float minNodeY = MathF.Min(start.y, end.y);
                    float maxNodeY = MathF.Max(start.y, end.y);
                    // Ground height must stay inside the segment's vertical span (height is usually 0).
                    if (frame.Position.y < minNodeY - 5f || frame.Position.y > maxNodeY + 5f) {
                        invalid++;
                    }
                    minY = MathF.Min(minY, frame.Position.y);
                    maxY = MathF.Max(maxY, frame.Position.y);
                    count++;
                }
            } catch (Exception e) {
                Console.WriteLine($"origin {i}: placement failed: {e.Message}");
            }
        }
        Console.WriteLine($"placed={count} verticalOutliers={invalid} yRange=[{minY:F2},{maxY:F2}]");

        foreach (uint origin in new uint[] { 18, 26 }) {
            if (mbd.origins[origin] is not MbdFile.Road road || road.signs == null) {
                continue;
            }
            Console.WriteLine($"--- origin {origin} roadNum={road.roadNum} ---");
            foreach (var sign in road.signs) {
                var frame = SignPlacement.ResolveSignFrame(mbd, road, sign);
                float yaw = SignPlacement.ResolveSignYaw(mbd, road, sign);
                var entry = SignDefLoader.GetSign(sign.signNum);
                Console.WriteLine($"  sign{sign.signNum,2} pos=({frame.Position.x,8:F2},{frame.Position.y,7:F2},{frame.Position.z,8:F2}) " +
                                  $"yaw={yaw,7:F2} forward=({frame.Forward.x:F2},{frame.Forward.y:F2},{frame.Forward.z:F2}) " +
                                  $"right=({frame.Right.x:F2},{frame.Right.z:F2}) offset={sign.offset:F2} " +
                                  $"model={entry?.ModelPath}");
            }
        }
    }

    /// <summary>
    /// Resolves the overlay plates of every sign on the reference roads (origin 18/26) through the
    /// PMG locator name block + sign_overlay naming rule, and reports the selected PMD look.
    /// </summary>
    static void DumpOverlayResolution(MbdFile mbd) {
        foreach (uint origin in new uint[] { 18, 26 }) {
            if (mbd.origins[origin] is not MbdFile.Road road || road.signs == null) {
                continue;
            }
            Console.WriteLine($"--- origin {origin} roadNum={road.roadNum} ---");
            foreach (var sign in road.signs) {
                var entry = SignDefLoader.GetSign(sign.signNum);
                if (entry == null || string.IsNullOrEmpty(entry.ModelPath)) {
                    continue;
                }
                PmdFile basePmd;
                try {
                    basePmd = Cache.LoadPmd(entry.ModelPath);
                } catch (Exception e) {
                    Console.WriteLine($"  sign{sign.signNum}: base pmd load failed: {e.Message}");
                    continue;
                }
                foreach (var locator in basePmd.pmgFile.locators ?? []) {
                    if (!SignOverlay.TryParseLocatorName(locator.Name, out var kind, out int board)) {
                        continue;
                    }
                    string overlayPath = SignOverlay.PmdPathFor(kind);
                    PmdFile overlayPmd;
                    try {
                        overlayPmd = Cache.LoadPmd(overlayPath);
                    } catch (Exception e) {
                        Console.WriteLine($"    {locator.Name}: overlay load failed: {e.Message}");
                        continue;
                    }
                    string detail;
                    if (kind == SignOverlayKind.Arrow) {
                        int arrowLook = SignOverlay.ArrowLook(sign, board);
                        detail = arrowLook < 0
                            ? "arrow=none"
                            : $"arrowLook={arrowLook} '{Token.GetString(overlayPmd.looks[arrowLook].Value)}' " +
                              $"(code={SignOverlay.ArrowCode(sign, board)})";
                    } else {
                        ulong token = SignOverlay.ContentTokenFor(kind, sign, board);
                        int look = SignOverlay.FindLookByToken(overlayPmd, token);
                        detail = look < 0
                            ? $"token={(token == 0 ? "0" : Token.GetString(token))} -> NO LOOK"
                            : $"token='{Token.GetString(token)}' look={look}";
                    }
                    Console.WriteLine($"    {locator.Name,-14} kind={kind,-6} board={board} {detail} " +
                                      $"pos=({locator.position.x:F2},{locator.position.y:F2},{locator.position.z:F2})");
                }
            }
        }

        // Also summarize which sign models reference overlay slots at all.
        Console.WriteLine("--- models with overlay locators ---");
        SignDefLoader.EnsureLoaded();
        for (int i = 0; i < SignDefLoader.Count; i++) {
            var entry = SignDefLoader.GetSign((uint)i);
            if (entry == null || string.IsNullOrEmpty(entry.ModelPath) || !GamePaths.Vfs.Exists(entry.ModelPath)) {
                continue;
            }
            try {
                var pmd = Cache.LoadPmd(entry.ModelPath);
                var slots = (pmd.pmgFile.locators ?? [])
                    .Select(l => l.Name)
                    .Where(n => n.StartsWith("sign.", StringComparison.Ordinal))
                    .ToArray();
                if (slots.Length > 0) {
                    Console.WriteLine($"  sign{i}: [{string.Join(", ", slots)}]");
                }
            } catch {
                // ignore unreadable models
            }
        }
    }

    /// <summary>Roads that receive random street furniture, with the world position of every item.</summary>
    static void DumpRandomFurniture(MbdFile mbd) {
        int roads = 0, items = 0;
        for (uint i = 0; i < mbd.originCount; i++) {
            if (mbd.origins[i] is not MbdFile.Road road || !RoadRandomSigns.Applies(road)) {
                continue;
            }
            roads++;
            var look = RoadDefLoader.GetLook(road.roadNum);
            Console.WriteLine($"road origin={i} roadNum={road.roadNum} look='{look.name}' flag=0x{road.flag:X8}");
            foreach (var instance in RoadRandomSigns.Enumerate(road, i)) {
                items++;
                var frame = SignPlacement.ResolveSignFrame(mbd, road, instance);
                var entry = SignDefLoader.GetSign(instance.SignNum);
                Console.WriteLine($"  sign{instance.SignNum,2} {entry?.ModelPath} " +
                                  $"offset={instance.Offset:F2} posCoef={instance.PosCoef:F3} " +
                                  $"pos=({frame.Position.x:F2},{frame.Position.y:F2},{frame.Position.z:F2})");
            }
        }
        Console.WriteLine($"furniture roads={roads} items={items}");
    }

    /// <summary>
    /// Slope-following instances (flag 0x01000000): reports the road grade, the record rotation and how
    /// far the model's board face is out of the road plane. A nonzero tilt on a turned-around arrow
    /// (record rotation ~180 degrees) means the record rotation was composed after the pitch.
    /// </summary>
    static void DumpSlopeSigns(MbdFile mbd) {
        int count = 0;
        for (uint i = 0; i < mbd.originCount; i++) {
            if (mbd.origins[i] is not MbdFile.Road road || road.signs == null) {
                continue;
            }
            foreach (var sign in road.signs) {
                var entry = SignDefLoader.GetSign(sign.signNum);
                bool groundArrow = entry?.ModelPath != null
                    && entry.ModelPath.Contains("city_arrows", StringComparison.OrdinalIgnoreCase);
                if (SignPlacement.FlattenForward(sign.flag) && !groundArrow) {
                    continue;
                }
                // Use the true road plane even for flattened instances, so the report shows how far a
                // slope-dropping sign is out of plane instead of comparing it with a horizontal frame.
                var frame = SignPlacement.ResolveFrame(
                    mbd, road, sign.posCoef, sign.offset, sign.height, flattenForward: false);
                var orientation = SignPlacement.ResolveSignOrientation(mbd, road, sign);
                var basis = SignPlacement.ResolveSignBasis(orientation);
                float horizontal = MathF.Sqrt(frame.Forward.x * frame.Forward.x + frame.Forward.z * frame.Forward.z);
                float slope = MathF.Atan2(frame.Forward.y, horizontal) * (180f / MathF.PI);
                Vec3 normal = Normalize(Cross(frame.Right, frame.Forward));
                float faceTilt = MathF.Asin(Math.Clamp(Dot(basis.Forward, normal), -1f, 1f)) * (180f / MathF.PI);
                count++;
                if (!groundArrow && MathF.Abs(slope) < 0.25f && MathF.Abs(sign.rotation) < 1f) {
                    continue;
                }
                Console.WriteLine($"origin={i,5} sign{sign.signNum,2} flatten={SignPlacement.FlattenForward(sign.flag)} " +
                                  $"slope={slope,6:F2}deg rot={sign.rotation,7:F1} " +
                                  $"pitch={orientation.PitchDegrees,6:F2} faceTilt={faceTilt,7:F3}deg " +
                                  $"pos=({frame.Position.x:F2},{frame.Position.y:F2},{frame.Position.z:F2})");
            }
        }
        Console.WriteLine($"slope signs={count}");
    }

    static Vec3 Cross(Vec3 a, Vec3 b) =>
        new(a.y * b.z - a.z * b.y, a.z * b.x - a.x * b.z, a.x * b.y - a.y * b.x);

    static float Dot(Vec3 a, Vec3 b) => a.x * b.x + a.y * b.y + a.z * b.z;

    static Vec3 Normalize(Vec3 value) {
        float lengthSquared = Dot(value, value);
        if (lengthSquared < 1e-12f) {
            return new Vec3(0f, 1f, 0f);
        }
        float inverse = 1f / MathF.Sqrt(lengthSquared);
        return new Vec3(value.x * inverse, value.y * inverse, value.z * inverse);
    }

    static void DumpStats(MbdFile mbd) {
        int roadCount = 0, roadsWithSigns = 0, totalSigns = 0;
        var types = new SortedDictionary<uint, SignTypeStats>();
        var flagBitCounts = new long[32];
        var flagCounts = new SortedDictionary<uint, int>();
        var roadTokenCounts = new SortedDictionary<string, int>();
        var textTokenCounts = new SortedDictionary<string, int>();
        var text2TokenCounts = new SortedDictionary<string, int>();
        var signsPerRoad = new SortedDictionary<int, int>();
        var offsetAbsBuckets = new SortedDictionary<int, int>();
        var posCoefBuckets = new SortedDictionary<int, int>();
        float offsetAbsMax = 0, posCoefMin = float.MaxValue, posCoefMax = float.MinValue;

        foreach (var origin in mbd.origins) {
            if (origin is not MbdFile.Road road) {
                continue;
            }
            roadCount++;
            signsPerRoad[road.signCount > 0 ? 1 : 0] = signsPerRoad.GetValueOrDefault(road.signCount > 0 ? 1 : 0) + 1;
            if (road.signCount == 0) {
                continue;
            }
            roadsWithSigns++;
            foreach (var sign in road.signs) {
                totalSigns++;
                if (!types.TryGetValue(sign.signNum, out var stats)) {
                    stats = new SignTypeStats();
                    types[sign.signNum] = stats;
                }
                stats.Count++;
                stats.Flags.Add(sign.flag);
                stats.FlagCounts[sign.flag] = stats.FlagCounts.GetValueOrDefault(sign.flag) + 1;
                float absOffset = MathF.Abs(sign.offset);
                stats.OffsetMin = MathF.Min(stats.OffsetMin, sign.offset);
                stats.OffsetMax = MathF.Max(stats.OffsetMax, sign.offset);
                stats.PosCoefMin = MathF.Min(stats.PosCoefMin, sign.posCoef);
                stats.PosCoefMax = MathF.Max(stats.PosCoefMax, sign.posCoef);
                if (sign.height != 0f) {
                    stats.HeightNonZero++;
                    stats.HeightValues[Math.Min(4, (int)MathF.Floor(MathF.Abs(sign.height)))]++;
                }
                if (sign.rotation != 0f) {
                    stats.RotationNonZero++;
                    stats.RotationValues[Math.Min(4, (int)MathF.Floor(MathF.Abs(sign.rotation)))]++;
                }
                flagCounts[sign.flag] = flagCounts.GetValueOrDefault(sign.flag) + 1;
                for (int bit = 0; bit < 32; bit++) {
                    if ((sign.flag & (1u << bit)) != 0) {
                        flagBitCounts[bit]++;
                    }
                }
                offsetAbsMax = MathF.Max(offsetAbsMax, absOffset);
                offsetAbsBuckets[Math.Min(30, (int)MathF.Floor(absOffset))] =
                    offsetAbsBuckets.GetValueOrDefault(Math.Min(30, (int)MathF.Floor(absOffset))) + 1;
                posCoefMin = MathF.Min(posCoefMin, sign.posCoef);
                posCoefMax = MathF.Max(posCoefMax, sign.posCoef);
                posCoefBuckets[Math.Clamp((int)MathF.Floor(sign.posCoef * 10f), 0, 10)] =
                    posCoefBuckets.GetValueOrDefault(Math.Clamp((int)MathF.Floor(sign.posCoef * 10f), 0, 10)) + 1;

                for (int board = 0; board < 3; board++) {
                    var sub = board switch { 0 => sign.data1, 1 => sign.data2, _ => sign.data3 };
                    if (sub.road != 0) {
                        stats.NonZeroSub[board * 3 + 0]++;
                        string text = Token.GetString(sub.road);
                        roadTokenCounts[text] = roadTokenCounts.GetValueOrDefault(text) + 1;
                        stats.Tokens["road:" + text] = stats.Tokens.GetValueOrDefault("road:" + text) + 1;
                    }
                    if (sub.text1.Value != 0) {
                        stats.NonZeroSub[board * 3 + 1]++;
                        string text = Token.GetString(sub.text1.Value);
                        textTokenCounts[text] = textTokenCounts.GetValueOrDefault(text) + 1;
                        stats.Tokens["text1:" + text] = stats.Tokens.GetValueOrDefault("text1:" + text) + 1;
                    }
                    if (sub.text2.Value != 0) {
                        stats.NonZeroSub[board * 3 + 2]++;
                        string text = Token.GetString(sub.text2.Value);
                        text2TokenCounts[text] = text2TokenCounts.GetValueOrDefault(text) + 1;
                        stats.Tokens["text2:" + text] = stats.Tokens.GetValueOrDefault("text2:" + text) + 1;
                    }
                }
            }
        }

        Console.WriteLine($"roads={roadCount} roadsWithSigns={roadsWithSigns} totalSigns={totalSigns}");
        Console.WriteLine($"offsetAbsMax={offsetAbsMax:F3} posCoef=[{posCoefMin:F4},{posCoefMax:F4}]");
        Console.WriteLine("signs-per-road (0 = no signs):");
        foreach (var (bucket, count) in signsPerRoad) {
            Console.WriteLine($"  {(bucket == 0 ? "0" : ">=1")} x{count}");
        }
        Console.WriteLine("offset |value| 1m buckets:");
        foreach (var (bucket, count) in offsetAbsBuckets) {
            Console.WriteLine($"  [{bucket,2},{(bucket == 30 ? "∞" : bucket + 1),2}) x{count}");
        }
        Console.WriteLine("posCoef 0.1 buckets:");
        foreach (var (bucket, count) in posCoefBuckets) {
            Console.WriteLine($"  [{bucket * 0.1:F1},{(bucket + 1) * 0.1:F1}) x{count}");
        }
        Console.WriteLine("flag values:");
        foreach (var (flag, count) in flagCounts) {
            Console.WriteLine($"  0x{flag:X8} x{count}");
        }
        Console.WriteLine("flag bits:");
        for (int bit = 0; bit < 32; bit++) {
            if (flagBitCounts[bit] > 0) {
                Console.WriteLine($"  bit {bit,2} (0x1<<{bit,2} = 0x{1u << bit:X8}) x{flagBitCounts[bit]}");
            }
        }
        Console.WriteLine("sub-record non-zero counts (data1/data2/data3 × road/text1/text2):");
        foreach (var (signNum, stats) in types) {
            Console.WriteLine($"  {signNum}: " + string.Join(", ", Enumerable.Range(0, 9).Select(i => $"{i / 3 + 1}.{new[] { "road", "text1", "text2" }[i % 3]}={stats.NonZeroSub[i]}")));
        }
        Console.WriteLine("sub board tokens:");
        foreach (var (text, count) in textTokenCounts) {
            Console.WriteLine($"  text1 '{text}' x{count}");
        }
        foreach (var (text, count) in roadTokenCounts) {
            Console.WriteLine($"  road  '{text}' x{count}");
        }
        foreach (var (text, count) in text2TokenCounts) {
            Console.WriteLine($"  text2 '{text}' x{count}");
        }

        Console.WriteLine("per sign type:");
        foreach (var (signNum, stats) in types) {
            stats.Def ??= SignDefLoader.GetSign(signNum);
            var def = stats.Def;
            string flagSet = string.Join("/", stats.Flags.Select(f => $"0x{f:X}"));
            string tokens = stats.Tokens.Count == 0
                ? "-"
                : string.Join(",", stats.Tokens.Select(kv => $"{kv.Key}×{kv.Value}"));
            Console.WriteLine($"  sign{signNum,2} x{stats.Count,3} board={def?.BoardKind,2} fall={(def?.Fall == true ? "T" : "F")} " +
                              $"short={(def?.Short == true ? "T" : "F")} model={def?.ModelPath} " +
                              $"flags=[{flagSet}] offset=[{stats.OffsetMin:F2},{stats.OffsetMax:F2}] " +
                              $"posCoef=[{stats.PosCoefMin:F3},{stats.PosCoefMax:F3}] " +
                              $"height!=0:{stats.HeightNonZero} rot!=0:{stats.RotationNonZero} tokens={tokens}");
        }
    }

    static void DumpPmd(string path) {
        var pmd = Cache.LoadPmd(path);
        Console.WriteLine($"PMD {path} version={pmd.version} looks={pmd.lookCount} variants={pmd.variantCount} " +
                          $"materials={pmd.materialCount} meshes={pmd.meshCount} groups={pmd.groupCount}");
        Console.Write("looks:");
        foreach (var look in pmd.looks) {
            Console.Write($" '{Token.GetString(look.Value)}'");
        }
        Console.WriteLine();
        Console.Write("variants:");
        foreach (var variant in pmd.variants) {
            Console.Write($" '{Token.GetString(variant.Value)}'");
        }
        Console.WriteLine();
        for (uint look = 0; look < pmd.lookCount; look++) {
            Console.Write($"look {look}:");
            for (uint mat = 0; mat < pmd.materialCount; mat++) {
                uint offset = pmd.matrialOffsets[look * pmd.materialCount + mat];
                Console.Write($" [{mat}]@0x{offset:X}'{PmdMatPath(pmd, offset)}'");
            }
            Console.WriteLine();
        }
        Console.WriteLine($"matPath array({pmd.matPath.Length}): " + string.Join("|", pmd.matPath));
        Console.WriteLine($"PMG meshes={pmd.pmgFile.meshes.Length} groups={pmd.pmgFile.groups.Length} " +
                          $"locators={pmd.pmgFile.locators?.Length ?? 0} bones={pmd.pmgFile.bones?.Length ?? 0}");
        for (int g = 0; g < (pmd.pmgFile.groups?.Length ?? 0); g++) {
            var group = pmd.pmgFile.groups[g];
            Console.WriteLine($"  group[{g}] '{Token.GetString(group.name.Value)}' meshCount={group.meshCount} " +
                              $"meshID={group.meshID} locators={group.locatorCount}@{group.locatorID}");
        }
        for (int l = 0; l < (pmd.pmgFile.locators?.Length ?? 0); l++) {
            var locator = pmd.pmgFile.locators[l];
            Console.WriteLine($"  locator[{l}] '{Token.GetString(locator.name.Value)}' " +
                              $"pos=({locator.position.x:F2},{locator.position.y:F2},{locator.position.z:F2}) " +
                              $"scale={locator.scale:F2} " +
                              $"quat(w,x,y,z)=({locator.rotation.w:F3},{locator.rotation.x:F3},{locator.rotation.y:F3},{locator.rotation.z:F3})");
        }
        for (int m = 0; m < pmd.pmgFile.meshes.Length; m++) {
            var mesh = pmd.pmgFile.meshes[m];
            var min = new Vec3(float.MaxValue, float.MaxValue, float.MaxValue);
            var max = new Vec3(float.MinValue, float.MinValue, float.MinValue);
            foreach (var v in mesh.vertex) {
                min.x = MathF.Min(min.x, v.x); min.y = MathF.Min(min.y, v.y); min.z = MathF.Min(min.z, v.z);
                max.x = MathF.Max(max.x, v.x); max.y = MathF.Max(max.y, v.y); max.z = MathF.Max(max.z, v.z);
            }
            Console.WriteLine($"  mesh[{m}] tris={mesh.triangleCount} verts={mesh.vertsCount} material={mesh.material} " +
                              $"aabb=({min.x:F2},{min.y:F2},{min.z:F2})..({max.x:F2},{max.y:F2},{max.z:F2}) " +
                              $"size=({max.x - min.x:F2},{max.y - min.y:F2},{max.z - min.z:F2})");
        }
    }

    static string PmdMatPath(PmdFile pmd, uint offset) {
        if (offset >= pmd.materialPaths.Length) {
            return "<out of range>";
        }
        int end = (int)offset;
        while (end < pmd.materialPaths.Length && pmd.materialPaths[end] != 0) {
            end++;
        }
        return System.Text.Encoding.ASCII.GetString(pmd.materialPaths, (int)offset, end - (int)offset);
    }

    static void DumpRoad(MbdFile mbd, uint originIndex, MbdFile.Road road) {
        var look = RoadDefLoader.GetLook(road.roadNum);
        float halfWidth = look.roadSize + look.roadOffset;
        Console.WriteLine($"=== origin {originIndex} roadNum={road.roadNum} look='{look.name}' halfWidth={halfWidth:F2} " +
                          $"signs={road.signCount} nodes={road.startIndex}-{road.endIndex} flag=0x{road.flag:X8} ===");
        for (int i = 0; i < road.signs.Length; i++) {
            var sign = road.signs[i];
            var entry = SignDefLoader.GetSign(sign.signNum);
            Console.WriteLine($"  [{i}] signNum={sign.signNum} {entry?.ModelPath ?? "<missing>"} " +
                              $"board={entry?.BoardKind} fall={entry?.Fall} short={entry?.Short} nocollide={entry?.NoCollide} " +
                              $"decal={entry?.DecalMaterial} flag=0x{sign.flag:X8} offset={sign.offset:F3} " +
                              $"posCoef={sign.posCoef:F3} height={sign.height:F3} rotation={sign.rotation:F3}");
            int subIndex = 0;
            foreach (var sub in new[] { sign.data1, sign.data2, sign.data3 }) {
                Console.WriteLine($"      sub{subIndex++}: road={sub.road} '{(sub.road == 0 ? "" : Token.GetString(sub.road))}' " +
                                  $"text1={sub.text1.Value} '{(sub.text1.Value == 0 ? "" : Token.GetString(sub.text1.Value))}' " +
                                  $"text2={sub.text2.Value} '{(sub.text2.Value == 0 ? "" : Token.GetString(sub.text2.Value))}'");
            }
            Console.WriteLine($"      candidate lateral={sign.offset:+0.000;-0.000} (halfWidth={halfWidth:F2}) " +
                              $"deltaFromHalfWidth={MathF.Abs(sign.offset) - halfWidth:+0.00;-0.00}");
        }
    }
}


