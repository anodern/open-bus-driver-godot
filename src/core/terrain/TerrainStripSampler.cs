using BusDriver.Core;
using BusDriver.Core.fs;

namespace BusDriver.Core.terrain;

public readonly struct TerrainCrossSectionRow {
    public float LateralDistance { get; init; }
    public float HeightY { get; init; }
}

/// <summary>
/// 地形横断面顶点的世界坐标框架（core 世界坐标类型 <see cref="Vec3"/>，只使用 x/z）。core 层不持有
/// Godot 变换，因此由调用方（拥有世界坐标的一侧）提供：顶点世界 XZ = 基准点 + LateralSign · lateral · 横向单位向量。
/// 原版按顶点世界坐标取整查噪声表，所以必须传真实世界坐标。
/// </summary>
public readonly struct TerrainCrossSectionFrame {
    /// <summary>横向距离 0 处（横断面基准点，即路缘/人行道外缘）的世界坐标（只用 x/z）。</summary>
    public Vec3 Anchor { get; init; }

    /// <summary>横向单位向量的世界坐标（只用 x/z）。</summary>
    public Vec3 LateralDir { get; init; }

    /// <summary>横向符号（该侧向外为正）。</summary>
    public float LateralSign { get; init; }

    /// <summary>无世界坐标信息（噪声档位为 00% 或该路径不加噪声时使用）。</summary>
    public static TerrainCrossSectionFrame None => default;

    /// <summary>解析某一横断面行的顶点世界 XZ。</summary>
    public void ResolveVertexXz(float lateralDistance, out float worldX, out float worldZ) {
        float lateral = LateralSign * lateralDistance;
        worldX = Anchor.x + lateral * LateralDir.x;
        worldZ = Anchor.z + lateral * LateralDir.z;
    }
}

public static class TerrainStripSampler {
    /// <summary>
    /// 采样一条地形横断面。噪声按顶点世界坐标查表（<paramref name="noiseFrame"/>），
    /// 且只对横断面**顶点索引 &gt; 1** 的行生效：索引 0 是道路边缘锚点、索引 1 是第一行地形，
    /// 因此<b>只有第一条显式横断面行不加噪声</b>（rowOneBased = 1）。
    /// **过渡混合期间同样加噪声**（原版无条件施加）。
    /// </summary>
    public static TerrainCrossSectionRow[] SampleCrossSection(
        TerrainProfile profile,
        float terrCoef,
        int rowCount,
        float sideHeightOffsetMeters = 0f,
        TerrainNoiseLevel noise = TerrainNoiseLevel.Percent0,
        TerrainCrossSectionFrame noiseFrame = default,
        TerrainProfile? blendProfile = null,
        float blendCoef = 0f,
        float blendHeightFactor = 1f,
        float blendLateralFactor = 1f,
        float blendHeightOffsetMeters = 0f,
        int blendTerrQuad = -1,
        int currentTerrQuad = -1) {
        bool inTransition = blendProfile != null
            && (blendHeightFactor < 1f || blendLateralFactor < 1f);
        var rows = new TerrainCrossSectionRow[rowCount];
        for (int j = 0; j < rowCount; j++) {
            int rowOneBased = j + 1;
            var current = TerrainTransitionBlend.SampleProfileRow(
                profile, terrCoef, rowOneBased, sideHeightOffsetMeters);

            float lateral = current.Lateral;
            float height = current.Height;

            if (inTransition) {
                var blend = TerrainTransitionBlend.SampleProfileRow(
                    blendProfile!, blendCoef, rowOneBased, blendHeightOffsetMeters);
                var interpolated = TerrainTransitionBlend.LerpRows(
                    blend, current, blendHeightFactor, blendLateralFactor);
                lateral = interpolated.Lateral;
                height = interpolated.Height;
            }

            // 原版条件为「横断面顶点索引 > 1」：索引 0 = 道路边缘锚点，索引 1 = 第一行地形。
            // 本方法只采样显式地形行（rowOneBased = 1 起），因此仅第 1 行不加噪声。
            // 噪声在剖面过渡混合之后累加，过渡期间同样施加。
            if (rowOneBased > 1) {
                noiseFrame.ResolveVertexXz(lateral, out float worldX, out float worldZ);
                height += TerrainNoiseSampler.Sample(noise, worldX, worldZ);
            }

            rows[j] = new TerrainCrossSectionRow {
                LateralDistance = lateral,
                HeightY = height,
            };
        }

        return rows;
    }
}
