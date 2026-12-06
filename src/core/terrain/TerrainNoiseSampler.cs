using System;
using BusDriver.Core;
using BusDriver.Core.fs;

namespace BusDriver.Core.terrain;

/// <summary>
/// 该侧地形噪声档位（flag 低 2 位）。命名沿用既有 Percent100/50/0，但倍率不是百分比线性值，
/// 而是原版常量：未置位 = 1.5f、置位「50%」= 0.85f、置位「00%」= 0.0f。
/// </summary>
public enum TerrainNoiseLevel {
    Percent100 = 100,
    Percent50 = 50,
    Percent0 = 0,
}

/// <summary>
/// 原版地形噪声采样：256×256 float 表，建地形条带时按顶点**世界坐标取整查表**、乘该侧倍率、加到顶点 Y 上。
/// <para>
/// 2026-11-29 用原版内存 dump + T2 用例逐顶点验证：<c>ΔY = tableA[round(X)&amp;0xFF, round(Z)&amp;0xFF] × 1.5/0.85</c>
/// 对 168/168 个受噪声顶点**精确命中**（残差 0，float32）；前两行（row 0/1）不施加；表值域 ≈ [-0.713, 0.756]，
/// 均值≈0、std≈0.209（signed）。原版生成器的八度频率/权重也已解出：1/2/4 与 1/0.25/0.0625。
/// </para>
/// <para>
/// 默认表仍是同分布重建（原版基础噪声场的插值核尚未逐指令复原），所以**位置级对拍**要用
/// <see cref="TrySetTableA"/> 装载本地 dump 的原版表（同 vegetation pattern 的本地校准约定，不入库）。
/// </para>
/// </summary>
public static class TerrainNoiseSampler {
    /// <summary>表边长（原版 256×256 float = 0x40000 字节）。</summary>
    public const int TableSize = 256;

    /// <summary>倍率常量：原版未置位 = 1.5f、置位「50%」= 0.85f、置位「00%」= 0.0f。</summary>
    public const float Scale100 = 1.5f;
    public const float Scale50 = 0.85f;
    public const float Scale0 = 0.0f;

    const int TableMask = TableSize - 1;

    /// <summary>原版索引 = (round(X) &amp; 0xFF) * 0x100 + (round(Z) &amp; 0xFF)：X 为主序、Z 为列。</summary>
    const int TableRowStride = TableSize;

    /// <summary>
    /// 八度频率（单位：表格）/ 权重。原版常量池含 2.0 / 0.3 等但配对未解出（§5.7），
    /// 这里取基础格宽 8 格、逐级减半、权重递减的常用 fBm 组合；每个八度的晶格周期
    /// 恰为 TableSize * frequency 的整数倍 → 表在 256 格上无缝平铺。
    /// </summary>
    static readonly float[] OctaveFrequencies = [0.125f, 0.25f, 0.5f];
    static readonly float[] OctaveWeights = [1f, 0.5f, 0.25f];

    /// <summary>
    /// 原版 3 八度 value noise 的**频率/权重**已确认（2026-11-29）：
    /// pow(2,0..2) = 1/2/4，权重 pow(0.25,0..2) = 1/0.25/0.0625（不归一化）。
    /// 剩下的只差基础噪声场的插值核（3×3 邻域哈希 + 二次插值），尚未逐指令复原；
    /// 因此默认表仍是同分布重建，**精确对拍请用校准文件**（见 <see cref="TrySetTableA"/>）。
    /// </summary>
    static float[] TableA = BuildTable();

    /// <summary>当前是否使用外部校准表（原版 dump）。</summary>
    public static bool IsCalibrated { get; private set; }

    /// <summary>表的 float 项数（256×256）。</summary>
    public const int TableEntryCount = TableSize * TableSize;

    /// <summary>flag 低 2 位 → 该侧噪声档位（MbdFile.Road.Flag.LeftNoise50/00、RightNoise50/00）。</summary>
    public static TerrainNoiseLevel Resolve(uint roadFlag, bool isLeft) {
        bool noise00 = GameFlags.GetFlag(roadFlag, isLeft
            ? (uint)MbdFile.Road.Flag.LeftNoise00
            : (uint)MbdFile.Road.Flag.RightNoise00);
        bool noise50 = GameFlags.GetFlag(roadFlag, isLeft
            ? (uint)MbdFile.Road.Flag.LeftNoise50
            : (uint)MbdFile.Road.Flag.RightNoise50);

        // 注意：两位同时置位时这里按既有顺序取 00%（MBD 实测分布中从不出现该组合，§1.7）；
        // 编辑器对话框证据（§1.5，flag 0x03 与 0x01 都映射到控件 0x443）显示原版会按 50% 处理。
        // TODO: 待与过渡列数（0x10 优先于 0x20）统一后决定是否调整为 50% 优先。
        if (noise00) {
            return TerrainNoiseLevel.Percent0;
        }

        if (noise50) {
            return TerrainNoiseLevel.Percent50;
        }

        return TerrainNoiseLevel.Percent100;
    }

    /// <summary>档位 → 原版倍率（1.5f / 0.85f / 0f）。</summary>
    public static float GetScale(TerrainNoiseLevel level) => level switch {
        TerrainNoiseLevel.Percent50 => Scale50,
        TerrainNoiseLevel.Percent0 => Scale0,
        _ => Scale100,
    };

    /// <summary>
    /// 原版查表：索引 = (round(X) &amp; 0xFF) * 0x100 + (round(Z) &amp; 0xFF)，每 256 世界单位平铺、不插值。
    /// 同一世界坐标（含跨 tile 边界）恒取到同一个值，故相邻道路/路口接缝两侧不会出现噪声错位（§5.6）。
    /// </summary>
    public static float SampleTable(float worldX, float worldZ) {
        int x = ToCellIndex(worldX);
        int z = ToCellIndex(worldZ);
        return TableA[x * TableRowStride + z];
    }

    /// <summary>
    /// 装载原版噪声表（256×256 个 little-endian float32，即 `noise_table_a.bin` 的原始字节）。
    /// 用于原版对拍；表由本地 dump 提供，不进仓库（同 vegetation pattern 的约定）。
    /// </summary>
    public static bool TrySetTableA(ReadOnlySpan<byte> bytes) {
        if (bytes.Length != TableEntryCount * sizeof(float)) {
            return false;
        }

        var table = new float[TableEntryCount];
        for (int i = 0; i < table.Length; i++) {
            table[i] = BitConverter.ToSingle(bytes.Slice(i * sizeof(float), sizeof(float)));
            if (!float.IsFinite(table[i])) {
                return false;
            }
        }

        TableA = table;
        IsCalibrated = true;
        return true;
    }

    /// <summary>恢复默认的重建表（测试用）。</summary>
    public static void ResetCalibration() {
        TableA = BuildTable();
        IsCalibrated = false;
    }

    /// <summary>顶点位移 = 查表值 × 该侧倍率（00% 档恒为 0）。</summary>
    public static float Sample(TerrainNoiseLevel level, float worldX, float worldZ) {
        float scale = GetScale(level);
        return scale == 0f ? 0f : SampleTable(worldX, worldZ) * scale;
    }

    /// <summary>世界坐标取整后取低 8 位（负数按二进制补码回绕，与原版 and 0xFF 一致）。</summary>
    static int ToCellIndex(float world) => (int)MathF.Round(world) & TableMask;

    static float[] BuildTable() {
        var table = new float[TableSize * TableSize];
        float weightSum = 0f;
        foreach (float weight in OctaveWeights) {
            weightSum += weight;
        }

        for (int x = 0; x < TableSize; x++) {
            for (int z = 0; z < TableSize; z++) {
                float sum = 0f;
                for (int k = 0; k < OctaveFrequencies.Length; k++) {
                    float frequency = OctaveFrequencies[k];
                    sum += OctaveWeights[k] * ValueNoise(
                        x * frequency, z * frequency, (int)(TableSize * frequency));
                }

                table[x * TableRowStride + z] = sum / weightSum;
            }
        }

        return table;
    }

    /// <summary>
    /// 周期化双线性 value noise（格点值域 [-1,1)，平滑插值）。
    /// 晶格坐标按 <paramref name="latticePeriod"/> 回绕 → 场以该周期无缝重复。
    /// </summary>
    static float ValueNoise(float x, float y, int latticePeriod) {
        int x0 = (int)MathF.Floor(x);
        int y0 = (int)MathF.Floor(y);
        float fx = SmoothStep(x - x0);
        float fy = SmoothStep(y - y0);

        float v00 = LatticeValue(x0, y0, latticePeriod);
        float v10 = LatticeValue(x0 + 1, y0, latticePeriod);
        float v01 = LatticeValue(x0, y0 + 1, latticePeriod);
        float v11 = LatticeValue(x0 + 1, y0 + 1, latticePeriod);

        float near = v00 + (v10 - v00) * fx;
        float far = v01 + (v11 - v01) * fx;
        return near + (far - near) * fy;
    }

    /// <summary>
    /// 晶格点值：两个坐标各自按周期回绕（保证 256 格平铺无缝），并**按有序对** (x, y) 哈希。
    /// 注意不要用无序对 (min, max)：那会让场在 X/Z 对角线上镜像对称，而原版为表 A 另存了一份
    /// **转置表 B**，说明 A ≠ Aᵀ。
    /// </summary>
    static float LatticeValue(int x, int y, int latticePeriod) {
        int wx = Wrap(x, latticePeriod);
        int wy = Wrap(y, latticePeriod);

        ulong hash = (uint)wx * 0x9E3779B97F4A7C15UL;
        hash ^= (uint)wy * 0xC2B2AE3D27D4EB4FUL;
        hash ^= (uint)latticePeriod * 0x165667B19E3779F9UL;
        hash ^= hash >> 29;
        hash *= 0xBF58476D1CE4E5B9UL;
        hash ^= hash >> 32;
        return ((hash >> 40) & 0xFFFFFFu) * (1f / 0x800000) - 1f;
    }

    static int Wrap(int value, int period) => (value % period + period) % period;

    static float SmoothStep(float t) => t * t * (3f - 2f * t);
}
