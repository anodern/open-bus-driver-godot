using System;
using System.Collections.Generic;
using BusDriver.Core.fs;

namespace BusDriver.Core.world;

/// <summary>
/// One sign instance to build: either a map-authored <c>Road.signs[]</c> record or an instance
/// repeated along the road side from the road's side data.
/// </summary>
public struct SignInstance {
    /// <summary>Index into <c>sign.def</c>.</summary>
    public uint SignNum;

    /// <summary>Lateral offset from the road centreline in metres (positive = right of travel).</summary>
    public float Offset;

    /// <summary>Position along the road segment (0 = start node, 1 = end node).</summary>
    public float PosCoef;

    /// <summary>Vertical offset in metres.</summary>
    public float Height;

    /// <summary>Extra rotation around the model's local up axis in degrees (applied before the slope pitch).</summary>
    public float Rotation;

    /// <summary>Per-board / facing flags (see <see cref="MbdFile.SignData.Flag"/>).</summary>
    public uint Flag;

    /// <summary>The map record for authored signs (null for generated road-side objects).</summary>
    public MbdFile.SignData? Data;
}

/// <summary>
/// Generates the road-side objects the map stores implicitly: every road side may carry
/// <c>modelNum / modelOffset / modelDistance</c> in its <see cref="MbdFile.RoadData"/>.
/// The engine repeats that <c>sign.def</c> model along the side, centred on the segment, every
/// <c>modelDistance</c> centimetres at <c>modelOffset</c> centimetres from the centreline.
///
/// Left-side objects use the stored offset as-is, right-side ones negate it; the engine uses the
/// road flag bit <c>0x00100000</c> (left) / <c>0x00200000</c> (right) to shift the whole row by half
/// a spacing.
/// </summary>
public static class RoadSideSigns {
    public const uint LeftRowInvertFlag = 0x00100000;
    public const uint RightRowInvertFlag = 0x00200000;

    /// <summary>Enumerates the implicit road-side objects of one road origin.</summary>
    public static IEnumerable<SignInstance> Enumerate(MbdFile.Road road) {
        float length = road.tangent;
        if (length <= 0.01f) {
            yield break;
        }

        foreach (var (data, isLeft) in new[] { (road.dataLeft, true), (road.dataRight, false) }) {
            if (data.modelNum == 0xFFFF) {
                continue;
            }
            float spacing = data.modelDistance * 0.01f;
            if (spacing <= 0.01f) {
                continue;
            }
            float offset = data.modelOffset * 0.01f * (isLeft ? 1f : -1f);
            uint invertFlag = isLeft ? LeftRowInvertFlag : RightRowInvertFlag;
            float start = length * 0.5f;
            if ((road.flag & invertFlag) != 0) {
                start -= spacing * 0.5f;
            }

            // Backwards from the middle: middle, middle - spacing, ... while > 0.
            for (float distance = start; distance > 0f; distance -= spacing) {
                yield return Create(data.modelNum, offset, distance, length);
            }

            // Forwards from the middle: middle + spacing, middle + 2 * spacing, ... while < length.
            for (float distance = start + spacing; distance < length; distance += spacing) {
                yield return Create(data.modelNum, offset, distance, length);
            }
        }
    }

    static SignInstance Create(ushort modelNum, float offset, float distance, float length) => new() {
        SignNum = modelNum,
        Offset = offset,
        PosCoef = distance / length,
        Height = 0f,
        Rotation = 0f,
        Flag = 0u,
        Data = null,
    };
}
