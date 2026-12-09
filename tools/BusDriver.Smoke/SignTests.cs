using System;
using System.Collections.Generic;
using System.IO;
using BusDriver.Core;
using BusDriver.Core.fs;
using BusDriver.Core.world;

namespace BusDriver.Smoke;

/// <summary>
/// Regression tests for road-attached sign generation: map data statistics, placement frame maths,
/// overlay slot resolution and the implicit road-side object rows.
/// </summary>
internal static class SignTests {
    static int _failed;

    public static int Run() {
        _failed = 0;
        GamePaths.MountGameData();
        if (!GamePaths.ValidateBase(out _)) {
            Console.WriteLine("SignTests: base not found");
            return 1;
        }

        SignDefLoader.EnsureLoaded();
        RoadDefLoader.EnsureLoaded();
        var mbd = new MbdFile("/map/bus1.mbd");

        TestSignDefTable();
        TestMapStatistics(mbd);
        TestPlacementFrames(mbd);
        TestOverlaySlots();
        TestRoadSideRows(mbd);
        TestSignDataRoundTrip();
        TestSignBasisComposition();

        Console.WriteLine(_failed == 0 ? "SignTests PASS" : $"SignTests FAIL ({_failed})");
        return _failed == 0 ? 0 : 1;
    }

    static void Check(bool condition, string message) {
        if (condition) {
            return;
        }
        _failed++;
        Console.WriteLine("  FAIL: " + message);
    }

    static void TestSignDefTable() {
        Check(SignDefLoader.Count == 59, $"sign.def count = {SignDefLoader.Count}, expected 59");
        var gantry = SignDefLoader.GetSign(14);
        Check(gantry != null, "sign14 missing");
        Check(gantry?.BoardKind == 3, "sign14 board count must be 3");
        Check(gantry?.ModelPath == "/model/sign/traffic/big_road9.pmd", "sign14 model path");
        Check(gantry?.NoCollide == false, "sign14 must collide");
        var lamp = SignDefLoader.GetSign(13);
        Check(lamp?.Fall == true, "sign13 must be knock-downable");
        Check(lamp?.DecalMatPath == "/material/decal/lamp9.mat", "sign13 decal material");
        Check(lamp?.DecalSize.Length == 3, "sign13 decal size must have 3 components");
        var tunnel = SignDefLoader.GetSign(39);
        Check(tunnel?.NoCollide == true, "sign39 must be nocollide");
        Check(tunnel?.CollisionPath == "", "nocollide sign must not resolve a collision path");
        Check(SignDefLoader.RandomSigns.Count > 0, "random_signs pool missing");
    }

    static void TestMapStatistics(MbdFile mbd) {
        int roads = 0, roadsWithSigns = 0, signs = 0;
        foreach (var origin in mbd.origins) {
            if (origin is not MbdFile.Road road) {
                continue;
            }
            roads++;
            if (road.signCount > 0) {
                roadsWithSigns++;
                signs += (int)road.signCount;
            }
        }
        Check(roads == 1216, $"roads = {roads}, expected 1216");
        Check(roadsWithSigns == 237, $"roadsWithSigns = {roadsWithSigns}, expected 237");
        Check(signs == 890, $"signs = {signs}, expected 890");
    }

    static void TestPlacementFrames(MbdFile mbd) {
        // Every authored sign must resolve to a finite world position.
        int checkedSigns = 0;
        foreach (var origin in mbd.origins) {
            if (origin is not MbdFile.Road road || road.signs == null) {
                continue;
            }
            foreach (var sign in road.signs) {
                var frame = SignPlacement.ResolveSignFrame(mbd, road, sign);
                float yaw = SignPlacement.ResolveSignYaw(mbd, road, sign);
                var orientation = SignPlacement.ResolveSignOrientation(mbd, road, sign);
                Check(float.IsFinite(frame.Position.x) && float.IsFinite(frame.Position.y) &&
                      float.IsFinite(frame.Position.z) && float.IsFinite(yaw) &&
                      float.IsFinite(orientation.PitchDegrees) && float.IsFinite(orientation.BaseYawDegrees),
                    $"non-finite placement on road sign {sign.signNum}");
                Check(MathF.Abs(orientation.BaseYawDegrees + orientation.YawOffsetDegrees - yaw) < 1e-3f,
                    "orientation yaw must equal ResolveSignYaw");
                if (SignPlacement.FlattenForward(sign.flag)) {
                    Check(orientation.PitchDegrees == 0f, "flat signs must not get a pitch");
                } else {
                    CheckPlaneAligned(mbd, road, sign);
                }
                checkedSigns++;
            }
        }
        Check(checkedSigns == 890, $"placed signs = {checkedSigns}, expected 890");

        // Ground arrows whose record rotation turns them around (~180 degrees) must still lie in the
        // road plane: a flat XZ model that pitches the wrong way buries one end in a sloped road.
        int reversedArrows = 0;
        foreach (var origin in mbd.origins) {
            if (origin is not MbdFile.Road road || road.signs == null) {
                continue;
            }
            foreach (var sign in road.signs) {
                if (SignPlacement.FlattenForward(sign.flag) || MathF.Abs(sign.rotation) < 90f) {
                    continue;
                }
                CheckPlaneAligned(mbd, road, sign);
                reversedArrows++;
            }
        }
        Check(reversedArrows > 0, "no reversed slope signs found for the plane regression");

        // Origin 18: single 3-board gantry, centred on the carriageway.
        var road18 = mbd.origins[18] as MbdFile.Road;
        Check(road18 != null && road18.signCount == 1, "origin 18 must have exactly one sign");
        if (road18?.signs is { Length: 1 }) {
            var sign = road18.signs[0];
            Check(sign.signNum == 14, "origin 18 sign must be the big gantry (sign14)");
            Check(MathF.Abs(sign.offset) < 1f, "gantry must sit near the road centreline");
            var frame = SignPlacement.ResolveSignFrame(mbd, road18, sign);
            Check(frame.Position.y > 20f && frame.Position.y < 35f, "gantry height out of expected range");
            int cityBoards = 0;
            foreach (var sub in new[] { sign.data1, sign.data2, sign.data3 }) {
                if (sub.text1.Value != 0) {
                    cityBoards++;
                }
            }
            Check(cityBoards == 3, "gantry must carry three city boards");
        }

        // Origin 26: two lamps, one 2-board medium sign and four knock-down barrels.
        var road26 = mbd.origins[26] as MbdFile.Road;
        Check(road26 != null && road26.signCount == 7, "origin 26 must have seven authored signs");
        if (road26?.signs != null) {
            var counts = new Dictionary<uint, int>();
            foreach (var sign in road26.signs) {
                counts[sign.signNum] = counts.GetValueOrDefault(sign.signNum) + 1;
            }
            Check(counts.GetValueOrDefault(13u) == 2, "origin 26 must have two lamp9");
            Check(counts.GetValueOrDefault(17u) == 1, "origin 26 must have one medium sign");
            Check(counts.GetValueOrDefault(25u) == 4, "origin 26 must have four barrels");
        }

        // Facing rule: positive offset faces against the segment tangent, negative offset along it.
        if (road26?.signs != null && road26.signs.Length > 0) {
            var sign = road26.signs[0];
            var frame = SignPlacement.ResolveSignFrame(mbd, road26, sign);
            float yaw = SignPlacement.ResolveSignYaw(mbd, road26, sign);
            var facing = sign.offset > 0
                ? new Vec3(-frame.Forward.x, -frame.Forward.y, -frame.Forward.z)
                : frame.Forward;
            float expectedYaw = SignPlacement.YawDegrees(facing) + sign.rotation;
            Check(MathF.Abs(MathF.IEEERemainder(yaw - expectedYaw, 360f)) < 1e-3f,
                "sign yaw must follow the facing rule");
        }
    }

    /// <summary>
    /// A slope-following sign keeps its local XZ plane parallel to the road surface: both the lateral
    /// axis and the board face must be perpendicular to the road plane normal. This fails when the
    /// record's own yaw is added to the facing yaw instead of being applied before the slope pitch
    /// (a flat arrow turned by ~180 degrees then tilts into the road).
    /// </summary>
    static void CheckPlaneAligned(MbdFile mbd, MbdFile.Road road, MbdFile.SignData sign) {
        var frame = SignPlacement.ResolveSignFrame(mbd, road, sign);
        var orientation = SignPlacement.ResolveSignOrientation(mbd, road, sign);
        var basis = SignPlacement.ResolveSignBasis(orientation);
        Vec3 normal = Normalize(Cross(frame.Right, frame.Forward));
        string label = $"sign{sign.signNum} rotation={sign.rotation:F1} posCoef={sign.posCoef:F3}";
        Check(MathF.Abs(Dot(basis.Forward, normal)) < 1e-3f, $"{label}: board face must lie in the road plane");
        Check(MathF.Abs(Dot(basis.Right, normal)) < 1e-3f, $"{label}: lateral axis must lie in the road plane");
    }

    /// <summary>
    /// Direct check of the orientation composition: the record rotation turns the model around its own
    /// up axis before the slope pitch, so a decal rotated by 180 degrees is pitched in the opposite
    /// direction of the unrotated model and stays flush with a sloped road.
    /// </summary>
    static void TestSignBasisComposition() {
        const float pitch = 5f;
        const float d2r = MathF.PI / 180f;
        var turned = SignPlacement.ResolveSignBasis(new SignPlacement.SignOrientation(pitch, 0f, 180f));
        Check(MathF.Abs(turned.Forward.y - MathF.Sin(pitch * d2r)) < 1e-4f,
            "180-degree record rotation must flip the pitch");
        Check(MathF.Abs(turned.Forward.z + MathF.Cos(pitch * d2r)) < 1e-4f,
            "180-degree record rotation must reverse the horizontal heading");
        Check(MathF.Abs(turned.Forward.x) < 1e-4f, "turned-around arrow must stay on the road axis");

        var straight = SignPlacement.ResolveSignBasis(new SignPlacement.SignOrientation(pitch, 0f, 0f));
        Check(MathF.Abs(straight.Forward.y + MathF.Sin(pitch * d2r)) < 1e-4f,
            "unrotated model must pitch down along +Z for a positive slope pitch");
        Check(MathF.Abs(straight.Right.y) < 1e-4f, "road-plane alignment must keep the lateral axis horizontal");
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

    static void TestOverlaySlots() {
        // Only the six multi-board navigation models carry overlay locators.
        var expected = new Dictionary<string, (SignOverlayKind Kind, int Board)> {
            ["sign.city1_0"] = (SignOverlayKind.City, 0),
            ["sign.city1_2"] = (SignOverlayKind.City, 2),
            ["sign.arrow_1"] = (SignOverlayKind.Arrow, 1),
            ["sign.road_0"] = (SignOverlayKind.Road, 0),
            ["sign.dir_2"] = (SignOverlayKind.Dir, 2),
            ["sign.city2_1"] = (SignOverlayKind.City2, 1),
        };
        foreach (var (name, want) in expected) {
            Check(SignOverlay.TryParseLocatorName(name, out var kind, out int board),
                $"locator name not parsed: {name}");
            Check(kind == want.Kind && board == want.Board, $"locator parse mismatch: {name}");
        }
        Check(!SignOverlay.TryParseLocatorName("locator1", out _, out _), "plain locator must not parse");
        Check(!SignOverlay.TryParseLocatorName("sign.unknown_0", out _, out _), "unknown overlay kind must not parse");

        var cityPmd = Cache.LoadPmd(SignOverlay.CityPmd);
        var cbDistrict = Token.StringToToken("cb_district");
        Check(SignOverlay.FindLookByToken(cityPmd, cbDistrict) >= 0, "cb_district look missing from city.pmd");
        Check(SignOverlay.FindLookByToken(cityPmd, 0) < 0, "zero token must not resolve a look");

        var arrowPmd = Cache.LoadPmd(SignOverlay.ArrowPmd);
        var flag = (uint)(0x3F);      // board 0/1/2 arrow code 3
        var sign = new MbdFile.SignData { flag = flag };
        for (int board = 0; board < 3; board++) {
            Check(SignOverlay.ArrowLook(sign, board) == 2, $"arrow code 3 must be 'straight' on board {board}");
        }
        sign.flag = 0x2F;             // board 0/1 straight, board 2 right
        Check(SignOverlay.ArrowLook(sign, 2) == 1, "arrow code 2 must be 'right'");
        sign.flag = 0x0B;             // board 2 has no arrow code
        Check(SignOverlay.ArrowLook(sign, 2) == -1, "arrow code 0 must skip the plate");
        Check(arrowPmd.looks.Length == 3, "arrow.pmd must have three looks");
    }

    static void TestRoadSideRows(MbdFile mbd) {
        var road26 = mbd.origins[26] as MbdFile.Road;
        Check(road26 != null, "origin 26 missing");
        if (road26 == null) {
            return;
        }
        var row = new List<SignInstance>(RoadSideSigns.Enumerate(road26));
        // Only the right side carries a lamp row (lamp9 every 60 m); a 60.7 m segment gets one lamp.
        Check(row.Count == 1, $"origin 26 road-side rows = {row.Count}, expected 1");
        if (row.Count == 1) {
            Check(row[0].SignNum == 13, "origin 26 road-side row must be lamp9");
            Check(MathF.Abs(row[0].PosCoef - 0.5f) < 1e-3f, "road-side row must start at the segment middle");
            Check(MathF.Abs(row[0].Offset) < 1e-3f, "origin 26 side model offset is zero");
        }

        // Global sanity: rows reproduce the source fields and stay inside the segment.
        int total = 0;
        foreach (var origin in mbd.origins) {
            if (origin is not MbdFile.Road road) {
                continue;
            }
            foreach (var instance in RoadSideSigns.Enumerate(road)) {
                total++;
                Check(instance.PosCoef >= 0f && instance.PosCoef <= 1f, "row instance posCoef out of range");
                Check(instance.SignNum < SignDefLoader.Count, "row instance signNum out of sign.def range");
            }
        }
        Check(total > 0, "no implicit road-side rows generated");
        Console.WriteLine($"  road-side rows generated: {total}");

        // Random street furniture (third source): only paved city roads qualify.
        int furnitureRoads = 0, furniture = 0;
        for (uint i = 0; i < mbd.originCount; i++) {
            if (mbd.origins[i] is not MbdFile.Road road) {
                continue;
            }
            if (RoadRandomSigns.Applies(road)) {
                furnitureRoads++;
            }
            foreach (var instance in RoadRandomSigns.Enumerate(road, i)) {
                furniture++;
                Check(instance.PosCoef >= 0f && instance.PosCoef <= 1f, "furniture posCoef out of range");
                Check(instance.SignNum < SignDefLoader.Count, "furniture signNum out of sign.def range");
                Check(SignDefLoader.RandomSigns.Contains(instance.SignNum), "furniture sign must come from random_signs pool");
            }
        }
        Check(furnitureRoads > 0, "no road qualifies for random street furniture");
        Check(furniture >= furnitureRoads * 3, "each qualifying road should get 3-5 furniture items");
        Console.WriteLine($"  random furniture: roads={furnitureRoads} instances={furniture}");
    }

    static void TestSignDataRoundTrip() {
        var original = new MbdFile.SignData {
            signNum = 14,
            offset = -0.008f,
            flag = 0x3F,
            posCoef = 0.9375f,
            height = 1.25f,
            rotation = -12.5f,
        };
        original.data1 = new MbdFile.SignData.SignSubData {
            road = 0,
            text1 = new Token(Token.StringToToken("cb_district")),
            text2 = new Token(0),
        };
        original.data2 = new MbdFile.SignData.SignSubData {
            road = new Token(Token.StringToToken("i86")).Value,
            text1 = new Token(Token.StringToToken("airport")),
            text2 = new Token(Token.StringToToken("east")),
        };

        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true)) {
            original.Write(writer);
        }
        Check(stream.Length == 96, $"sign record size = {stream.Length}, expected 96 bytes");

        stream.Position = 0;
        using var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        var restored = new MbdFile.SignData(reader);
        Check(restored.signNum == original.signNum, "signNum round-trip");
        Check(restored.offset == original.offset, "offset round-trip");
        Check(restored.flag == original.flag, "flag round-trip");
        Check(restored.posCoef == original.posCoef, "posCoef round-trip");
        Check(restored.height == original.height, "height round-trip");
        Check(restored.rotation == original.rotation, "rotation round-trip");
        Check(restored.data2.text1.Value == original.data2.text1.Value, "board token round-trip");
        Check(restored.data2.text2.Value == original.data2.text2.Value, "direction token round-trip");
    }
}
