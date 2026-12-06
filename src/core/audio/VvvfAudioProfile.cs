using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using BusDriver.Core.Vehicle.Powertrain;
using BusDriver.Core.Vfs;

namespace BusDriver.Core.Audio;

/// <summary>载波/开关频率的选择方式（VVVF 音频后端自用；物理模型可覆盖）。</summary>
public enum VvvfCarrierMode : byte {
    /// <summary>固定开关频率（<see cref="VvvfCarrierSettings.FixedHz"/>）。</summary>
    Fixed = 0,

    /// <summary>同步 PWM：载波 = <see cref="VvvfCarrierSettings.SyncPulseRatio"/> × 定子电气频率。</summary>
    Synchronous = 1,

    /// <summary>分段载波：按定子电气频率在 <see cref="VvvfCarrierSettings.Segmented"/> 的离散带之间切换（带滞回）。</summary>
    Segmented = 2,
}

/// <summary>分段载波的一个频段：电气频率 ≤ <see cref="MaxElectricalHz"/> 时使用 <see cref="CarrierHz"/>。</summary>
public sealed record VvvfCarrierSegment {
    /// <summary>该频段适用的最高定子电气频率（Hz，含）。最后一段通常给一个很大的值（99999）。</summary>
    public float MaxElectricalHz { get; init; } = 99999f;

    /// <summary>该频段使用的载波/开关频率（Hz）。</summary>
    public float CarrierHz { get; init; } = 4000f;
}

/// <summary>载波配置：模式 + 固定值/同步比/分段表 + 滞回与斜率限制。</summary>
public sealed record VvvfCarrierSettings {
    public VvvfCarrierMode Mode { get; init; } = VvvfCarrierMode.Fixed;

    public float FixedHz { get; init; } = 4000f;

    public float SyncPulseRatio { get; init; } = 15f;

    /// <summary>分段表（按 <see cref="VvvfCarrierSegment.MaxElectricalHz"/> 升序；不可变共享实例）。</summary>
    public IReadOnlyList<VvvfCarrierSegment> Segmented { get; init; } = VvvfAudioProfile.DefaultCarrierSegments;

    /// <summary>分段切换滞回宽度（Hz）：越过边界 ± 该值才切换，防止边界抖动。</summary>
    public float HysteresisHz { get; init; } = 4f;

    /// <summary>载波中心频率平滑斜率上限（Hz/s）。≤0 = 立即跳变。</summary>
    public float SlewHzPerSecond { get; init; } = 8000f;
}

/// <summary>
/// 电磁阶次族：围绕定子电气频率 <c>f_e</c> 的谐波族（order × f_e）+ 转差边带（f_e × (1 ± |slip|)）。
/// </summary>
public sealed record VvvfHarmonicSettings {
    /// <summary>电磁阶次（相对 f_e 的倍数；1 = 基波）。</summary>
    public IReadOnlyList<int> ElectromagneticOrders { get; init; } =
        VvvfAudioProfile.DefaultElectromagneticOrders;

    /// <summary>与 <see cref="ElectromagneticOrders"/> 一一对应的权重（合成时按总和归一化）。</summary>
    public IReadOnlyList<float> Weights { get; init; } = VvvfAudioProfile.DefaultElectromagneticWeights;

    /// <summary>转差边带的相对阶次（f_e × (1 ± |slip|) 的整数倍）。</summary>
    public IReadOnlyList<int> SlipSidebandOrders { get; init; } =
        VvvfAudioProfile.DefaultSlipSidebandOrders;

    /// <summary>转差边带族的总权重（与 <see cref="Weights"/> 同量级；每个边带按阶次数量均分）。</summary>
    public float SlipSidebandWeight { get; init; } = 0.18f;
}

/// <summary>载波频带：f_c ± k·f_e 的离散边带 + 围绕 f_c 的带限噪声。</summary>
public sealed record VvvfCarrierBandSettings {
    /// <summary>载波离散边带权重（含 f_c 本身与 ±1/±2 阶电气调制的边带）。</summary>
    public float SidebandWeight { get; init; } = 0.22f;

    /// <summary>载波周围带限噪声权重。</summary>
    public float NoiseWeight { get; init; } = 0.05f;

    /// <summary>带限噪声的噪声带宽（Hz；一阶低通截止，双边展宽约 2×）。</summary>
    public float NoiseBwHz { get; init; } = 1200f;
}

/// <summary>结构共振：由某个电磁阶次信号驱动的双二阶带通（biquad band-pass）。</summary>
public sealed record VvvfResonanceSettings {
    /// <summary>共振中心频率（Hz）。高于 0.45×Fs 的共振在合成器内禁用。</summary>
    public float FreqHz { get; init; } = 320f;

    /// <summary>品质因数 Q（越大越窄）。</summary>
    public float Q { get; init; } = 6f;

    /// <summary>共振增益（线性；0 = 关闭）。</summary>
    public float Gain { get; init; } = 0.18f;

    /// <summary>激励该共振的电磁阶次（相对 f_e 的倍数）。</summary>
    public int DriveOrder { get; init; } = 2;
}

/// <summary>宽带纹理：低速也能听到的磁致伸缩/风噪类低电平底噪。</summary>
public sealed record VvvfTextureSettings {
    /// <summary>纹理噪声一阶低通截止（Hz）。</summary>
    public float NoiseHz { get; init; } = 900f;

    /// <summary>纹理噪声增益（线性）。</summary>
    public float NoiseGain { get; init; } = 0.05f;
}

/// <summary>牵引/滑行/回收三种工况的增益与阶次/边带加权。</summary>
public sealed record VvvfTractionSettings {
    /// <summary>驱动（正扭矩）工况基础增益。</summary>
    public float DriveGain { get; init; } = 1f;

    /// <summary>滑行（无驱动无回收但有转速）工况基础增益。</summary>
    public float CoastGain { get; init; } = 0.55f;

    /// <summary>回收（负扭矩）工况基础增益。</summary>
    public float RegenGain { get; init; } = 0.8f;

    /// <summary>驱动时电磁阶次族的负载加权提升（1.0 = 满负载时阶次族幅度 +100%）。</summary>
    public float DriveOrderBoost { get; init; } = 1f;

    /// <summary>回收时转差边带与载波边带的加权倍数（1.3 = +30%）。</summary>
    public float RegenSidebandBoost { get; init; } = 1.3f;
}

/// <summary>零速行为：逆变器使能且励磁时，0 rpm 仍有低电平励磁嗡鸣。</summary>
public sealed record VvvfZeroSpeedSettings {
    /// <summary>励磁嗡鸣频率（Hz）。</summary>
    public float ExcitationHumHz { get; init; } = 90f;

    /// <summary>励磁嗡鸣增益（线性；low = 只是可听的存在感）。</summary>
    public float ExcitationHumGain { get; init; } = 0.04f;
}

/// <summary>
/// 视频参照 PWM 后端参数：带限 PWM 线电压经抗混叠/低通后输出；Actuator 是独立的旋转/驱动声层。
/// 这些是参照拟合参数，不是厂商或实车标定。
/// </summary>
public sealed record VvvfPwmLineSettings {
    /// <summary>逆变器层最终增益（线性）。</summary>
    public float InverterGain { get; init; } = 0.18f;

    /// <summary>Actuator 层最终增益（线性；0 = 关闭）。</summary>
    public float ActuatorGain { get; init; } = 0.13f;

    /// <summary>输出低通（Hz；抗混叠后的听觉带限）。</summary>
    public float FilterHz { get; init; } = 2600f;

    /// <summary>Actuator 层低通（Hz）。</summary>
    public float ActuatorFilterHz { get; init; } = 1800f;

    /// <summary>Actuator 参照基频（Hz per km/h；视频坐标拟合，不是物理 fe）。</summary>
    public float ToneHzPerKph { get; init; } = 1.24f;

    /// <summary>低调制时用于保持逆变器可闻性的最小调制指数（工程假设，不是实车标定）。</summary>
    public float MinModulation { get; init; } = 0.012f;

    /// <summary>载波相位偏移（rad）。</summary>
    public float CarrierPhaseOffsetRad { get; init; } = 0f;

    /// <summary>载波过采样倍数（1..8；用于带限边沿）。</summary>
    public int Oversample { get; init; } = 4;
}

/// <summary>输出级：软限幅拐点与硬限幅（峰值预算）。</summary>
public sealed record VvvfOutputSettings {
    /// <summary>软限幅 knee（以下线性）。</summary>
    public float SoftKnee { get; init; } = 0.55f;

    /// <summary>硬限幅（|sample| ≤ 该值；必须大于 <see cref="SoftKnee"/>）。</summary>
    public float HardLimit { get; init; } = 0.6f;
}

/// <summary>
/// 单个声学映射（<c>stage_maps.&lt;id&gt;</c>）的局部音色覆盖：物理程序阶段只发布
/// <c>AcousticMapId</c>，声音层按 id 选择音色 bank，绝不反向选择实车阶段。
///
/// <para><b>全部字段可选</b>（JSON 缺省 = 继承公共 Profile 值）：浮点字段以 <b>负值</b> 表示“继承”
/// （<see cref="TransitionSeconds"/> = -1、<see cref="SlipSidebandWeight"/> = -1 等），空列表表示
/// 继承公共阶次/权重/共振增益。0 是合法的显式值，因此不能用 0 表示“未配置”。</para>
/// </summary>
public sealed record VvvfAcousticMapSettings {
    /// <summary>映射 id（字典键；受限标识符）。</summary>
    public string Id { get; init; } = "";

    /// <summary>音色交叉时长（秒；[0,1]；-1 = 未配置，由转换声明或合成器默认 0.08 s 决定）。</summary>
    public float TransitionSeconds { get; init; } = -1f;

    /// <summary>覆盖的电磁阶次（空 = 继承公共阶次）。</summary>
    public IReadOnlyList<int> ElectromagneticOrders { get; init; } = Array.Empty<int>();

    /// <summary>与 <see cref="ElectromagneticOrders"/> 一一对应的权重（空 = 继承公共权重）。</summary>
    public IReadOnlyList<float> Weights { get; init; } = Array.Empty<float>();

    /// <summary>转差边带总权重（-1 = 继承公共值；[0,2]）。</summary>
    public float SlipSidebandWeight { get; init; } = -1f;

    /// <summary>载波离散边带权重（-1 = 继承公共值；[0,2]）。</summary>
    public float CarrierSidebandWeight { get; init; } = -1f;

    /// <summary>载波带限噪声权重（-1 = 继承公共值；[0,2]）。</summary>
    public float CarrierNoiseWeight { get; init; } = -1f;

    /// <summary>纹理层增益缩放（相对公共 <c>texture.noise_gain</c>；-1 = 继承；[0,1]）。</summary>
    public float TextureGain { get; init; } = -1f;

    /// <summary>各结构共振的增益覆盖（空 = 继承；否则长度必须等于公共共振数量；每个 [0,2]）。</summary>
    public IReadOnlyList<float> ResonanceGains { get; init; } = Array.Empty<float>();

    /// <summary>驱动工况基础增益（-1 = 继承；[0,4]）。</summary>
    public float DriveGain { get; init; } = -1f;

    /// <summary>滑行工况基础增益（-1 = 继承；[0,4]）。</summary>
    public float CoastGain { get; init; } = -1f;

    /// <summary>回收工况基础增益（-1 = 继承；[0,4]）。</summary>
    public float RegenGain { get; init; } = -1f;

    /// <summary>
    /// 电磁阶次族相对载波带的混音增益（-1 = 继承默认 1.0；[0,1]）。真实 VVVF 公交的开关载波通常比
    /// 电磁力波更突出：参考程序 map 用 0.3 左右让载波主导，同时保留 6/12/18 阶结构声。该字段只影响
    /// 音色混音，不改变频率、相位或物理量。
    /// </summary>
    public float OrderFamilyGain { get; init; } = -1f;

    /// <summary>
    /// 该 map 的声学后端（null = 继承 Profile 的 <c>acoustic_model</c> 及参考前缀规则）。
    /// 显式后端让 A 视频 PWM、B PWM+Actuator 与折角实验力模型互不覆盖。
    /// </summary>
    public VvvfAcousticModel? Backend { get; init; }

    /// <summary>PWM map 的逆变器层增益（-1 = 继承 Profile 的 <c>pwm_line.inverter_gain</c>；[0,2]）。</summary>
    public float PwmInverterGain { get; init; } = -1f;

    /// <summary>PWM map 的 Actuator 层增益（-1 = 继承 Profile；0 = 仅逆变器；[0,2]）。</summary>
    public float PwmActuatorGain { get; init; } = -1f;

    /// <summary>是否显式配置了交叉时长。</summary>
    public bool HasTransitionSeconds => TransitionSeconds >= 0f;

    /// <summary>是否显式配置了阶次族混音增益。</summary>
    public bool HasOrderFamilyGain => OrderFamilyGain >= 0f;
}

/// <summary>
/// VVVF / 异步电机声音后端的参数配置（纯数据 record-class，不含播放状态）。
///
/// <para><b>来源</b>：<see cref="VvvfAudioProfileLoader.Load"/> 从 VFS 的 <c>audio/vvvf.json</c>
/// （项目 <c>config/audio/vvvf.json</c> 是最低优先级 VFS 层）读取并校验；缺失/损坏/无 VFS 时
/// 回退 <see cref="Default"/> 并给出状态字符串，绝不抛异常。<see cref="Default"/> 与
/// <c>config/audio/vvvf.json</c> 的默认 schema 逐字段一致（由 <c>--vvvf-audio-tests</c> 校验）。</para>
///
/// <para><b>JSON schema（schema_version = 1，snake_case；未知键忽略）</b>：</para>
/// <code>
/// {
///   "schema_version": 1,
///   "carrier": {
///     "mode": "fixed" | "synchronous" | "segmented",  // 缺省 "fixed"
///     "fixed_hz": 4000,                                // 缺省 4000; (0, 20000]
///     "sync_pulse_ratio": 15,                          // 缺省 15; [2, 2000]
///     "segmented": [                                   // mode=segmented 时使用；按 max_electrical_hz 严格升序，
///       {"max_electrical_hz": 45,    "carrier_hz": 2000},  // 1..8 段；max_electrical_hz (0, 1e6]；
///       {"max_electrical_hz": 110,   "carrier_hz": 3200},  // carrier_hz (0, 20000]
///       {"max_electrical_hz": 99999, "carrier_hz": 5000}
///     ],
///     "hysteresis_hz": 4,                              // 缺省 4; [0, 100]
///     "slew_hz_per_second": 8000                       // 缺省 8000; [0, 1e6]；0 = 立即跳变
///   },
///   "harmonics": {
///     "electromagnetic_orders": [1, 2, 3, 6, 12],      // 1..16 个; 每个 [1, 64]
///     "weights": [0.5, 0.2, 0.12, 0.1, 0.08],          // 与 orders 等长; 每个 [0, 2]; 总和 &gt; 0（内部归一化）
///     "slip_sideband_orders": [1, 2],                  // 0..8 个; 每个 [1, 64]
///     "slip_sideband_weight": 0.18                     // 缺省 0.18; [0, 2]
///   },
///   "carrier_band": {
///     "sideband_weight": 0.22,                         // 缺省 0.22; [0, 2]
///     "noise_weight": 0.05,                            // 缺省 0.05; [0, 2]
///     "noise_bw_hz": 1200                              // 缺省 1200; (0, 20000]
///   },
///   "resonances": [                                    // 0..8 个
///     {"freq_hz": 320, "q": 6.0, "gain": 0.18, "drive_order": 2},   // freq (0,24000]; q [0.2,40]; gain [0,2]; order [1,64]
///     {"freq_hz": 780, "q": 8.0, "gain": 0.12, "drive_order": 6}
///   ],
///   "texture": {"noise_hz": 900, "noise_gain": 0.05},  // noise_hz (0,20000]; noise_gain [0,1]
///   "traction": {
///     "drive_gain": 1.0, "coast_gain": 0.55, "regen_gain": 0.8,   // 每个 [0,4]
///     "drive_order_boost": 1.0, "regen_sideband_boost": 1.3       // 每个 [0,4]
///   },
///   "zero_speed": {"excitation_hum_hz": 90, "excitation_hum_gain": 0.04}, // (0,20000]; [0,1]
///   "output": {"soft_knee": 0.55, "hard_limit": 0.6},  // 0 &lt; knee &lt; hard ≤ 1
///   "stage_maps": {                                   // optional; ≤ 40 entries; key = AcousticMapId
///     "traction_sync15": {                            // id: [A-Za-z0-9_][A-Za-z0-9_.-]{0,63}
///       "transition_seconds": 0.06,                   // optional; [0,1]; default = transition declared by
///                                                     //   the program or 0.08 s
///       "orders": [1, 2, 6, 12],                      // optional; 1..16 entries, each [1,64]
///       "weights": [0.34, 0.18, 0.28, 0.20],          // optional with orders: same length, [0,2], sum > 0
///       "slip_sideband_weight": 0.16,                 // optional [0,2]
///       "carrier_sideband_weight": 0.38,              // optional [0,2]
///       "carrier_noise_weight": 0.09,                 // optional [0,2]
///       "texture_gain": 0.85,                         // optional [0,1]; scale on texture.noise_gain
///       "resonance_gains": [0.16, 0.20],              // optional; length == common resonances count; each [0,2]
///       "drive_gain": 1.05, "coast_gain": 0.50, "regen_gain": 0.78,  // optional; each [0,4]
///       "order_family_gain": 0.32                     // optional [0,1]; electromagnetic order family mix
///                                                     //   relative to the carrier band (default 1.0)
///     }
///   }
/// }
/// </code>
///
/// <para><b>非法输入</b>：<c>schema_version</c> 缺失/非 1、类型错误、数值非有限或越界、orders 与 weights
/// 长度不一致、分段表非升序、knee ≥ hard、<c>stage_maps</c> 超过 32 个/重复/非法 id/共振增益长度
/// 不匹配等均抛 <see cref="FormatException"/>（含 JSON 路径）；
/// <see cref="VvvfAudioProfileLoader"/> 捕获后回退 <see cref="Default"/> 并返回
/// <see cref="VvvfAudioProfileLoadStatus.InvalidFallback"/>。</para>
/// </summary>
public sealed record VvvfAudioProfile {
    public int SchemaVersion { get; init; } = 1;

    public VvvfCarrierSettings Carrier { get; init; } = new();

    public VvvfHarmonicSettings Harmonics { get; init; } = new();

    public VvvfCarrierBandSettings CarrierBand { get; init; } = new();

    public IReadOnlyList<VvvfResonanceSettings> Resonances { get; init; } = DefaultResonances;

    public VvvfTextureSettings Texture { get; init; } = new();

    public VvvfTractionSettings Traction { get; init; } = new();

    public VvvfZeroSpeedSettings ZeroSpeed { get; init; } = new();

    public VvvfOutputSettings Output { get; init; } = new();

    /// <summary>
    /// 声学后端选择。缺省 legacy_spectral；force_response_v1 只对
    /// <see cref="MotorAcousticForceSettings.ReferenceMapPrefixes"/> 命中的参考程序阶段启用，
    /// 旧 dev/legacy 阶段仍走旧音色。
    /// </summary>
    public VvvfAcousticModel AcousticModel { get; init; } = VvvfAcousticModel.LegacySpectral;

    /// <summary>参考电机/结构参数（相对声级；不是实车标定）。</summary>
    public MotorAcousticForceSettings ForceResponse { get; init; } = new();

    /// <summary>视频参照 PWM 线电压/Actuator 参数（工程拟合，不是厂商参数）。</summary>
    public VvvfPwmLineSettings PwmLine { get; init; } = new();

    /// <summary>
    /// 按 <c>AcousticMapId</c> 索引的阶段音色 bank（<c>stage_maps</c>；ordinal 只读字典，加载时编译，
    /// 热路径只做一次字典查找）。空字典 = 没有阶段音色，全部使用公共音色。映射只影响音色，
    /// 绝不参与实车阶段/载波选择。
    /// </summary>
    public IReadOnlyDictionary<string, VvvfAcousticMapSettings> StageMaps { get; init; } = DefaultStageMaps;

    /// <summary>
    /// 按 id 查阶段音色映射。<paramref name="acousticMapId"/> 为 null/空白时返回 false（= 使用公共
    /// 音色），缺失的 id 也返回 false，由合成器记录一次性诊断。
    /// </summary>
    public bool TryGetStageMap(string? acousticMapId, out VvvfAcousticMapSettings map) {
        if (string.IsNullOrWhiteSpace(acousticMapId) || StageMaps.Count == 0) {
            map = null!;
            return false;
        }
        return StageMaps.TryGetValue(acousticMapId!, out map!);
    }

    internal static readonly IReadOnlyList<int> DefaultElectromagneticOrders = Array.AsReadOnly(new[] { 1, 2, 3, 6, 12 });
    internal static readonly IReadOnlyList<float> DefaultElectromagneticWeights = Array.AsReadOnly(new[] { 0.50f, 0.20f, 0.12f, 0.10f, 0.08f });
    internal static readonly IReadOnlyList<int> DefaultSlipSidebandOrders = Array.AsReadOnly(new[] { 1, 2 });
    internal static readonly IReadOnlyList<VvvfCarrierSegment> DefaultCarrierSegments = Array.AsReadOnly(new[] {
        new VvvfCarrierSegment { MaxElectricalHz = 45f, CarrierHz = 2000f },
        new VvvfCarrierSegment { MaxElectricalHz = 110f, CarrierHz = 3200f },
        new VvvfCarrierSegment { MaxElectricalHz = 99999f, CarrierHz = 5000f },
    });
    internal static readonly IReadOnlyList<VvvfResonanceSettings> DefaultResonances = Array.AsReadOnly(new[] {
        new VvvfResonanceSettings { FreqHz = 320f, Q = 6f, Gain = 0.18f, DriveOrder = 2 },
        new VvvfResonanceSettings { FreqHz = 780f, Q = 8f, Gain = 0.12f, DriveOrder = 6 },
    });

    /// <summary>
    /// 内置 <c>stage_maps</c>（与 <c>config/audio/vvvf.json</c> 逐字段一致，由
    /// <c>--vvvf-program-audio-tests</c> 校验）。包含 TP1-TP3 的 dev 程序音色（程序 B 故意只保留
    /// 3 个，用于“缺映射 → 公共音色 + 一次性诊断”的回退路径）以及 TP4-TP7 两套参考程序的全部 19 个
    /// 声学映射 id（程序 A 多级同步/折角/单脉冲，程序 B 异步曲线/同步 5 脉冲/单脉冲）。
    /// </summary>
    internal static readonly IReadOnlyDictionary<string, VvvfAcousticMapSettings> DefaultStageMaps =
        BuildDefaultStageMaps();

    private static IReadOnlyDictionary<string, VvvfAcousticMapSettings> BuildDefaultStageMaps() {
        var maps = new Dictionary<string, VvvfAcousticMapSettings>(StringComparer.Ordinal);
        void Add(
            string id,
            float transitionSeconds,
            int[] orders,
            float[] weights,
            float slipSidebandWeight,
            float carrierSidebandWeight,
            float carrierNoiseWeight,
            float textureGain,
            float[] resonanceGains,
            float driveGain,
            float coastGain,
            float regenGain,
            float orderFamilyGain = -1f) {
            maps.Add(id, new VvvfAcousticMapSettings {
                Id = id,
                TransitionSeconds = transitionSeconds,
                ElectromagneticOrders = Array.AsReadOnly(orders),
                Weights = Array.AsReadOnly(weights),
                SlipSidebandWeight = slipSidebandWeight,
                CarrierSidebandWeight = carrierSidebandWeight,
                CarrierNoiseWeight = carrierNoiseWeight,
                TextureGain = textureGain,
                ResonanceGains = Array.AsReadOnly(resonanceGains),
                DriveGain = driveGain,
                CoastGain = coastGain,
                RegenGain = regenGain,
                OrderFamilyGain = orderFamilyGain,
            });
        }

        // Program A: asynchronous / synchronous 15 / synchronous 9 traction, async + sync 9 regen, coast.
        Add("traction_async", 0.08f, new[] { 1, 2, 3, 6, 12 }, new[] { 0.46f, 0.22f, 0.14f, 0.11f, 0.07f },
            0.20f, 0.24f, 0.06f, 0.90f, new[] { 0.20f, 0.13f }, 1.00f, 0.55f, 0.80f);
        Add("traction_sync15", 0.06f, new[] { 1, 2, 6, 12 }, new[] { 0.34f, 0.18f, 0.28f, 0.20f },
            0.16f, 0.38f, 0.09f, 0.85f, new[] { 0.16f, 0.20f }, 1.05f, 0.50f, 0.78f);
        Add("traction_sync9", 0.06f, new[] { 1, 3, 6, 9, 12 }, new[] { 0.30f, 0.16f, 0.24f, 0.14f, 0.16f },
            0.14f, 0.44f, 0.12f, 0.80f, new[] { 0.14f, 0.22f }, 1.10f, 0.50f, 0.76f);
        Add("regen_async", 0.10f, new[] { 1, 2, 3, 6 }, new[] { 0.42f, 0.24f, 0.18f, 0.16f },
            0.42f, 0.30f, 0.10f, 0.70f, new[] { 0.14f, 0.16f }, 0.85f, 0.50f, 0.95f);
        Add("regen_sync9", 0.09f, new[] { 1, 3, 6, 9, 12 }, new[] { 0.28f, 0.16f, 0.22f, 0.16f, 0.18f },
            0.34f, 0.48f, 0.14f, 0.65f, new[] { 0.12f, 0.24f }, 0.82f, 0.48f, 1.00f);
        Add("coast", 0.12f, new[] { 1, 2, 3 }, new[] { 0.55f, 0.28f, 0.17f },
            0.10f, 0.18f, 0.04f, 0.55f, new[] { 0.10f, 0.06f }, 0.45f, 0.60f, 0.55f);

        // Program B: deliberately only three maps exist (missing-map fallback is exercised).
        Add("b_traction_sync15", 0.07f, new[] { 1, 2, 6, 12 }, new[] { 0.30f, 0.16f, 0.30f, 0.24f },
            0.15f, 0.42f, 0.10f, 0.75f, new[] { 0.15f, 0.24f }, 1.08f, 0.48f, 0.75f);
        Add("b_traction_sync9", 0.05f, new[] { 1, 3, 6, 9, 12 }, new[] { 0.26f, 0.14f, 0.26f, 0.16f, 0.18f },
            0.12f, 0.50f, 0.13f, 0.70f, new[] { 0.13f, 0.26f }, 1.12f, 0.46f, 0.72f);
        Add("b_regen_sync9", 0.10f, new[] { 1, 3, 6, 9, 12 }, new[] { 0.24f, 0.13f, 0.24f, 0.18f, 0.21f },
            0.40f, 0.52f, 0.16f, 0.60f, new[] { 0.11f, 0.28f }, 0.80f, 0.45f, 1.05f);

        // ---- TP4-TP7 reference programs (docs/vvvf-modulation-development-plan.md §3, §8) ----
        // Reference acoustic mapping (audible-tuning revision): the electromagnetic family is the real
        // induction-motor force-wave family 6/12/18/24/30/36 × f_e (NO 1/2/3 low-order main tone), the
        // switching carrier band is raised to dominate, carrier noise/texture are reduced, and
        // order_family_gain (~0.32) mixes the force-wave family under the carrier. This is an acoustic
        // estimate, not a manufacturer sound measurement.
        //
        // Program A (`reference_multisync_fold`): async 300 Hz -> sync 21/15/9/5/3 -> corner-fold ->
        // six-step terminal, plus independent regen/coast async stages.
        Add("ref_a_async300", 0.08f, new[] { 6, 12, 18, 24, 30, 36 }, new[] { 0.50f, 0.22f, 0.12f, 0.08f, 0.05f, 0.03f },
            0.08f, 0.86f, 0.03f, 0.34f, new[] { 0.16f, 0.10f }, 1.00f, 0.55f, 0.80f, 0.32f);
        Add("ref_a_sync21", 0.07f, new[] { 6, 12, 18, 24, 30, 36 }, new[] { 0.52f, 0.22f, 0.12f, 0.07f, 0.04f, 0.03f },
            0.06f, 0.88f, 0.03f, 0.30f, new[] { 0.15f, 0.12f }, 1.03f, 0.50f, 0.78f, 0.32f);
        Add("ref_a_sync15", 0.07f, new[] { 6, 12, 18, 24, 30, 36 }, new[] { 0.50f, 0.23f, 0.12f, 0.08f, 0.04f, 0.03f },
            0.06f, 0.88f, 0.03f, 0.30f, new[] { 0.14f, 0.13f }, 1.05f, 0.50f, 0.77f, 0.32f);
        Add("ref_a_sync9", 0.06f, new[] { 6, 12, 18, 24, 30, 36 }, new[] { 0.48f, 0.24f, 0.13f, 0.08f, 0.04f, 0.03f },
            0.06f, 0.87f, 0.035f, 0.29f, new[] { 0.13f, 0.14f }, 1.07f, 0.49f, 0.76f, 0.32f);
        Add("ref_a_sync5", 0.05f, new[] { 6, 12, 18, 24, 30, 36 }, new[] { 0.44f, 0.26f, 0.14f, 0.09f, 0.04f, 0.03f },
            0.05f, 0.86f, 0.04f, 0.28f, new[] { 0.12f, 0.15f }, 1.09f, 0.48f, 0.75f, 0.32f);
        Add("ref_a_sync3", 0.05f, new[] { 6, 12, 18, 24, 30, 36 }, new[] { 0.40f, 0.28f, 0.15f, 0.09f, 0.05f, 0.03f },
            0.05f, 0.85f, 0.045f, 0.26f, new[] { 0.11f, 0.16f }, 1.10f, 0.47f, 0.74f, 0.32f);
        Add("ref_a_fold", 0.08f, new[] { 6, 12, 18, 24 }, new[] { 0.50f, 0.28f, 0.14f, 0.08f },
            0.04f, 0.02f, 0.01f, 0.22f, new[] { 0.10f, 0.14f }, 1.04f, 0.55f, 0.78f, 0.32f);
        Add("ref_a_sixstep", 0.06f, new[] { 6, 12, 18, 24 }, new[] { 0.50f, 0.28f, 0.14f, 0.08f },
            0.03f, 0.01f, 0.01f, 0.20f, new[] { 0.09f, 0.13f }, 1.05f, 0.58f, 0.80f, 0.32f);
        Add("ref_a_coast", 0.10f, new[] { 6, 12, 18 }, new[] { 0.58f, 0.28f, 0.14f },
            0.04f, 0.80f, 0.03f, 0.25f, new[] { 0.08f, 0.05f }, 0.45f, 0.60f, 0.55f, 0.32f);
        Add("ref_a_regen", 0.09f, new[] { 6, 12, 18, 24 }, new[] { 0.48f, 0.26f, 0.15f, 0.11f },
            0.12f, 0.84f, 0.035f, 0.32f, new[] { 0.12f, 0.13f }, 0.85f, 0.50f, 0.95f, 0.32f);

        // Program B (`reference_async_curve_onepulse`): async carrier curve (400/ramp/500/jump/taper),
        // sync 5 pulses, six-step terminal, plus independent regen/coast stages.
        Add("ref_b_async400", 0.08f, new[] { 6, 12, 18, 24, 30, 36 }, new[] { 0.50f, 0.22f, 0.12f, 0.08f, 0.05f, 0.03f },
            0.08f, 0.85f, 0.03f, 0.34f, new[] { 0.16f, 0.10f }, 1.00f, 0.55f, 0.80f, 0.32f);
        Add("ref_b_ramp", 0.05f, new[] { 6, 12, 18, 24, 30, 36 }, new[] { 0.50f, 0.22f, 0.12f, 0.08f, 0.05f, 0.03f },
            0.08f, 0.855f, 0.03f, 0.33f, new[] { 0.16f, 0.11f }, 1.01f, 0.54f, 0.80f, 0.32f);
        Add("ref_b_async500", 0.08f, new[] { 6, 12, 18, 24, 30, 36 }, new[] { 0.50f, 0.22f, 0.12f, 0.08f, 0.05f, 0.03f },
            0.09f, 0.86f, 0.03f, 0.32f, new[] { 0.16f, 0.11f }, 1.02f, 0.54f, 0.81f, 0.32f);
        Add("ref_b_jump", 0.04f, new[] { 6, 12, 18, 24, 30, 36 }, new[] { 0.48f, 0.23f, 0.13f, 0.08f, 0.05f, 0.03f },
            0.10f, 0.86f, 0.035f, 0.30f, new[] { 0.15f, 0.12f }, 1.02f, 0.53f, 0.81f, 0.32f);
        Add("ref_b_taper", 0.06f, new[] { 6, 12, 18, 24, 30, 36 }, new[] { 0.50f, 0.22f, 0.12f, 0.08f, 0.05f, 0.03f },
            0.08f, 0.85f, 0.03f, 0.32f, new[] { 0.16f, 0.11f }, 1.01f, 0.54f, 0.80f, 0.32f);
        Add("ref_b_sync5", 0.05f, new[] { 6, 12, 18, 24, 30, 36 }, new[] { 0.44f, 0.26f, 0.14f, 0.09f, 0.04f, 0.03f },
            0.05f, 0.86f, 0.04f, 0.28f, new[] { 0.12f, 0.15f }, 1.09f, 0.48f, 0.75f, 0.32f);
        Add("ref_b_sixstep", 0.06f, new[] { 6, 12, 18, 24 }, new[] { 0.50f, 0.28f, 0.14f, 0.08f },
            0.03f, 0.01f, 0.01f, 0.20f, new[] { 0.09f, 0.13f }, 1.05f, 0.58f, 0.80f, 0.32f);
        Add("ref_b_coast", 0.10f, new[] { 6, 12, 18 }, new[] { 0.58f, 0.28f, 0.14f },
            0.04f, 0.80f, 0.03f, 0.25f, new[] { 0.08f, 0.05f }, 0.45f, 0.60f, 0.55f, 0.32f);
        Add("ref_b_regen", 0.09f, new[] { 6, 12, 18, 24 }, new[] { 0.48f, 0.26f, 0.15f, 0.11f },
            0.12f, 0.84f, 0.035f, 0.30f, new[] { 0.12f, 0.13f }, 0.85f, 0.50f, 0.96f, 0.32f);

        // Program B is the video-reference PWM + independent Actuator audition path.
        foreach (string id in new[] {
                     "ref_b_async400", "ref_b_ramp", "ref_b_async500", "ref_b_jump", "ref_b_taper",
                     "ref_b_sync5", "ref_b_sixstep", "ref_b_coast", "ref_b_regen",
                 }) {
            maps[id] = maps[id] with { Backend = VvvfAcousticModel.ReferencePwmActuator };
        }
        maps["ref_b_coast"] = maps["ref_b_coast"] with { PwmInverterGain = 0f };

        void AddPwm(string id, VvvfAcousticModel backend, float inverterGain = -1f, float actuatorGain = -1f) {
            maps.Add(id, new VvvfAcousticMapSettings {
                Id = id,
                Backend = backend,
                PwmInverterGain = inverterGain,
                PwmActuatorGain = actuatorGain,
            });
        }

        // Video-reference audition maps: these are deliberately separate from ref_a_* (which inherits
        // global acoustic_model: legacy_spectral by default, or force_response_v1 when overridden).
        AddPwm("ref_va_async300", VvvfAcousticModel.ReferencePwmLine);
        AddPwm("ref_va_sync15", VvvfAcousticModel.ReferencePwmLine);
        AddPwm("ref_va_sync9", VvvfAcousticModel.ReferencePwmLine);
        AddPwm("ref_va_sync5", VvvfAcousticModel.ReferencePwmLine);
        AddPwm("ref_va_sync3", VvvfAcousticModel.ReferencePwmLine);
        AddPwm("ref_va_sixstep", VvvfAcousticModel.ReferencePwmLine);
        AddPwm("ref_va_coast", VvvfAcousticModel.ReferencePwmLine, inverterGain: 0f);
        AddPwm("ref_va_regen", VvvfAcousticModel.ReferencePwmLine);

        return new ReadOnlyDictionary<string, VvvfAcousticMapSettings>(maps);
    }

    /// <summary>内置默认配置（与 <c>config/audio/vvvf.json</c> 一致；共享不可变实例）。</summary>
    public static VvvfAudioProfile Default { get; } = new();
}

/// <summary>VFS 配置加载状态。</summary>
public enum VvvfAudioProfileLoadStatus : byte {
    /// <summary>从 VFS 的 <c>audio/vvvf.json</c> 成功加载并通过校验。</summary>
    LoadedFromVfs = 0,

    /// <summary>VFS 中没有该文件，使用 <see cref="VvvfAudioProfile.Default"/>。</summary>
    BuiltInDefault = 1,

    /// <summary>文件存在但 JSON/校验失败（或读取异常），回退默认并记录原因。</summary>
    InvalidFallback = 2,

    /// <summary>没有挂载 VFS（null 或 <see cref="NullVfs"/>），使用默认配置且不尝试打开文件。</summary>
    NoVfs = 3,
}

/// <summary>
/// <see cref="VvvfAudioProfile"/> 的 VFS 加载入口。只用 <see cref="IVirtualFileSystem"/>，
/// 不直接访问文件系统、不引用 Godot；任何缺失/损坏/权限问题都不抛异常。
/// </summary>
public static class VvvfAudioProfileLoader {
    /// <summary>VVVF 音频配置在 VFS 中的默认路径（项目 <c>config/audio/vvvf.json</c> 可覆盖）。</summary>
    public const string DefaultVfsPath = "audio/vvvf.json";

    /// <summary>配置读取上限；超过按无效回退，避免损坏文件拖垮启动。</summary>
    public const int MaxProfileBytes = 256 * 1024;

    /// <summary>
    /// 从 <paramref name="vfs"/> 的默认路径（<see cref="DefaultVfsPath"/>）读取并校验配置；
    /// 失败回退 <see cref="VvvfAudioProfile.Default"/>。
    /// <paramref name="status"/> 是人类可读的一次性诊断（包含状态与原因）。
    /// </summary>
    public static VvvfAudioProfile Load(IVirtualFileSystem? vfs, out string status) =>
        Load(vfs, DefaultVfsPath, out status);

    /// <summary>
    /// 从 <paramref name="vfs"/> 的指定路径读取并校验配置；失败回退
    /// <see cref="VvvfAudioProfile.Default"/>（<paramref name="path"/> 为 null/空 → 默认路径）。
    /// </summary>
    public static VvvfAudioProfile Load(
        IVirtualFileSystem? vfs,
        string path,
        out string status) {
        VvvfAudioProfile profile = Load(vfs, path, out VvvfAudioProfileLoadStatus loadStatus, out string message);
        status = $"{loadStatus}: {message}";
        return profile;
    }

    /// <summary>同 <see cref="Load"/>，但返回结构化状态与消息（便于测试与调试面板）。</summary>
    public static VvvfAudioProfile Load(
        IVirtualFileSystem? vfs,
        string path,
        out VvvfAudioProfileLoadStatus loadStatus,
        out string message) {
        string vfsPath = NormalizePath(path);
        if (vfs == null || ReferenceEquals(vfs, NullVfs.Instance)) {
            loadStatus = VvvfAudioProfileLoadStatus.NoVfs;
            message = $"no VFS mounted; using built-in default VVVF audio profile (path '{vfsPath}' not read)";
            return VvvfAudioProfile.Default;
        }

        try {
            if (!vfs.Exists(vfsPath)) {
                loadStatus = VvvfAudioProfileLoadStatus.BuiltInDefault;
                message = $"'{vfsPath}' not found in VFS; using built-in default VVVF audio profile";
                return VvvfAudioProfile.Default;
            }

            string json = ReadText(vfs, vfsPath);
            VvvfAudioProfile profile = VvvfAudioProfileJsonParser.Parse(json);
            loadStatus = VvvfAudioProfileLoadStatus.LoadedFromVfs;
            message = $"loaded '{vfsPath}' (schema_version {profile.SchemaVersion}, carrier mode {profile.Carrier.Mode})";
            return profile;
        } catch (FormatException exception) {
            loadStatus = VvvfAudioProfileLoadStatus.InvalidFallback;
            message = $"invalid '{vfsPath}': {exception.Message}; using built-in default VVVF audio profile";
            return VvvfAudioProfile.Default;
        } catch (Exception exception) {
            loadStatus = VvvfAudioProfileLoadStatus.InvalidFallback;
            message = $"failed to read '{vfsPath}': {exception.GetType().Name}: {exception.Message}; "
                      + "using built-in default VVVF audio profile";
            return VvvfAudioProfile.Default;
        }
    }

    private static string NormalizePath(string? path) {
        string trimmed = string.IsNullOrWhiteSpace(path) ? DefaultVfsPath : path!.Trim();
        return trimmed.Replace('\\', '/').TrimStart('/');
    }

    private static string ReadText(IVirtualFileSystem vfs, string vfsPath) {
        using Stream stream = vfs.OpenRead(vfsPath);
        using var memory = new MemoryStream();
        byte[] buffer = new byte[8192];
        int total = 0;
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0) {
            total += read;
            if (total > MaxProfileBytes) {
                throw new FormatException($"'{vfsPath}' exceeds the {MaxProfileBytes} byte read limit");
            }
            memory.Write(buffer, 0, read);
        }
        string json = Encoding.UTF8.GetString(memory.GetBuffer(), 0, (int)memory.Length);
        if (json.Length > 0 && json[0] == '\uFEFF') {
            json = json[1..];
        }
        return json;
    }
}

/// <summary>
/// <c>audio/vvvf.json</c> 的解析/校验（schema 见 <see cref="VvvfAudioProfile"/>）。
/// 失败抛 <see cref="FormatException"/>（消息带 JSON 路径），由 loader 统一回退。
/// </summary>
internal static class VvvfAudioProfileJsonParser {
    private const int MaxSegments = 8;
    private const int MaxResonances = 8;
    private const int MaxOrders = 16;
    private const int MaxSlipOrders = 8;
    private const int MaxStageMaps = 40;

    public static VvvfAudioProfile Parse(string jsonText) {
        if (string.IsNullOrWhiteSpace(jsonText)) {
            throw Error("$", "audio/vvvf.json content is empty");
        }

        JsonDocument document;
        try {
            document = JsonDocument.Parse(jsonText, new JsonDocumentOptions {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });
        } catch (JsonException exception) {
            throw new FormatException($"$: invalid JSON: {exception.Message}");
        }

        using (document) {
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) {
                throw Error("$", "root must be a JSON object");
            }

            if (!root.TryGetProperty("schema_version", out JsonElement schemaElement)) {
                throw Error("$.schema_version", "is required and must be 1");
            }
            int schemaVersion = ReadInt(schemaElement, "$.schema_version", 1, int.MaxValue);
            if (schemaVersion != 1) {
                throw Error("$.schema_version", $"unsupported schema version {schemaVersion} (expected 1)");
            }

            VvvfCarrierSettings carrier = ParseCarrier(root);
            VvvfHarmonicSettings harmonics = ParseHarmonics(root);
            VvvfCarrierBandSettings carrierBand = ParseCarrierBand(root);
            IReadOnlyList<VvvfResonanceSettings> resonances = ParseResonances(root);
            VvvfTextureSettings texture = ParseTexture(root);
            VvvfTractionSettings traction = ParseTraction(root);
            VvvfZeroSpeedSettings zeroSpeed = ParseZeroSpeed(root);
            VvvfOutputSettings output = ParseOutput(root);
            VvvfAcousticModel acousticModel = ParseAcousticModel(root);
            MotorAcousticForceSettings forceResponse = ParseForceResponse(root);
            IReadOnlyDictionary<string, VvvfAcousticMapSettings> stageMaps = ParseStageMaps(root, resonances.Count);

            return new VvvfAudioProfile {
                SchemaVersion = schemaVersion,
                Carrier = carrier,
                Harmonics = harmonics,
                CarrierBand = carrierBand,
                Resonances = resonances,
                Texture = texture,
                Traction = traction,
                ZeroSpeed = zeroSpeed,
                Output = output,
                AcousticModel = acousticModel,
                ForceResponse = forceResponse,
                PwmLine = ParsePwmLine(root),
                StageMaps = stageMaps,
            };
        }
    }

    private static VvvfPwmLineSettings ParsePwmLine(JsonElement root) {
        VvvfPwmLineSettings defaults = new();
        if (!TryOptionalObject(root, "pwm_line", "$.pwm_line", out JsonElement pwm)) {
            return defaults;
        }
        return new VvvfPwmLineSettings {
            InverterGain = ReadOptionalFloat(
                pwm, "inverter_gain", defaults.InverterGain, "$.pwm_line", 0f, 2f, defaults.InverterGain),
            ActuatorGain = ReadOptionalFloat(
                pwm, "actuator_gain", defaults.ActuatorGain, "$.pwm_line", 0f, 2f, defaults.ActuatorGain),
            FilterHz = ReadOptionalFloat(
                pwm, "filter_hz", defaults.FilterHz, "$.pwm_line", 200f, 12000f, defaults.FilterHz),
            ActuatorFilterHz = ReadOptionalFloat(
                pwm, "actuator_filter_hz", defaults.ActuatorFilterHz, "$.pwm_line", 100f, 8000f,
                defaults.ActuatorFilterHz),
            ToneHzPerKph = ReadOptionalFloat(
                pwm, "tone_hz_per_kph", defaults.ToneHzPerKph, "$.pwm_line", 0.1f, 20f,
                defaults.ToneHzPerKph),
            MinModulation = ReadOptionalFloat(
                pwm, "min_modulation", defaults.MinModulation, "$.pwm_line", 0f, 0.5f,
                defaults.MinModulation),
            CarrierPhaseOffsetRad = ReadOptionalFloat(
                pwm, "carrier_phase_offset_rad", defaults.CarrierPhaseOffsetRad, "$.pwm_line", -6.2832f,
                6.2832f, defaults.CarrierPhaseOffsetRad),
            Oversample = ReadOptionalInt(
                pwm, "oversample", defaults.Oversample, "$.pwm_line", 1, 8, defaults.Oversample),
        };
    }

    private static VvvfAcousticModel? ParseMapBackend(JsonElement map, string path) {
        if (!map.TryGetProperty("backend", out JsonElement element)) {
            return null;
        }
        if (element.ValueKind != JsonValueKind.String) {
            throw Error(path + ".backend", "must be a string");
        }
        return (element.GetString() ?? "") switch {
            "legacy_spectral" => VvvfAcousticModel.LegacySpectral,
            "force_response_v1" => VvvfAcousticModel.ForceResponseV1,
            "reference_pwm_line" => VvvfAcousticModel.ReferencePwmLine,
            "reference_pwm_actuator" => VvvfAcousticModel.ReferencePwmActuator,
            _ => throw Error(path + ".backend",
                "must be 'legacy_spectral', 'force_response_v1', 'reference_pwm_line' or 'reference_pwm_actuator'"),
        };
    }

    private static VvvfAcousticModel ParseAcousticModel(JsonElement root) {
        if (!root.TryGetProperty("acoustic_model", out JsonElement element)) {
            return VvvfAcousticModel.LegacySpectral;
        }
        if (element.ValueKind != JsonValueKind.String) {
            throw Error("$.acoustic_model", "must be a string");
        }
        string value = element.GetString() ?? "";
        return value switch {
            "legacy_spectral" => VvvfAcousticModel.LegacySpectral,
            "force_response_v1" => VvvfAcousticModel.ForceResponseV1,
            _ => throw Error("$.acoustic_model",
                "must be 'legacy_spectral' or 'force_response_v1'"),
        };
    }

    private static MotorAcousticForceSettings ParseForceResponse(JsonElement root) {
        MotorAcousticForceSettings defaults = new();
        if (!TryOptionalObject(root, "force_response", "$.force_response", out JsonElement force)) {
            return defaults;
        }

        var prefixes = new List<string>();
        if (force.TryGetProperty("reference_map_prefixes", out JsonElement prefixArray)) {
            if (prefixArray.ValueKind != JsonValueKind.Array) {
                throw Error("$.force_response.reference_map_prefixes", "must be an array of strings");
            }
            foreach (JsonElement item in prefixArray.EnumerateArray()) {
                if (item.ValueKind != JsonValueKind.String) {
                    throw Error("$.force_response.reference_map_prefixes", "must contain only strings");
                }
                string prefix = item.GetString() ?? "";
                if (prefix.Length == 0 || prefix.Length > 32) {
                    throw Error("$.force_response.reference_map_prefixes", "prefix length must be 1..32");
                }
                prefixes.Add(prefix);
            }
        }
        if (prefixes.Count == 0) {
            prefixes.AddRange(defaults.ReferenceMapPrefixes);
        }

        var modes = new List<MotorStructuralModeSettings>();
        if (force.TryGetProperty("structural_modes", out JsonElement modeArray)) {
            if (modeArray.ValueKind != JsonValueKind.Array) {
                throw Error("$.force_response.structural_modes", "must be an array");
            }
            if (modeArray.GetArrayLength() > 8) {
                throw Error("$.force_response.structural_modes", "must contain at most 8 entries");
            }
            foreach (JsonElement item in modeArray.EnumerateArray()) {
                if (item.ValueKind != JsonValueKind.Object) {
                    throw Error("$.force_response.structural_modes", "entries must be objects");
                }
                modes.Add(new MotorStructuralModeSettings {
                    SpatialOrder = ReadOptionalInt(item, "spatial_order", 0, "$.force_response.structural_modes", 0, 64, 0),
                    FrequencyHz = ReadOptionalFloat(item, "frequency_hz", 0f, "$.force_response.structural_modes", 20f, 8000f, 320f),
                    Q = ReadOptionalFloat(item, "q", 0f, "$.force_response.structural_modes", 0.25f, 80f, 4f),
                    Gain = ReadOptionalFloat(item, "gain", 0f, "$.force_response.structural_modes", 0f, 4f, 0.5f),
                    Radiation = ReadOptionalFloat(item, "radiation", 0f, "$.force_response.structural_modes", 0f, 2f, 0.5f),
                });
            }
        }
        if (modes.Count == 0) {
            modes.AddRange(defaults.Modes);
        }

        return new MotorAcousticForceSettings {
            ReferenceMapPrefixes = prefixes.AsReadOnly(),
            StatorResistanceOhm = ReadOptionalFloat(force, "stator_resistance_ohm", 0f, "$.force_response", 1e-5f, 10f, defaults.StatorResistanceOhm),
            RotorResistanceOhm = ReadOptionalFloat(force, "rotor_resistance_ohm", 0f, "$.force_response", 1e-5f, 10f, defaults.RotorResistanceOhm),
            StatorLeakageH = ReadOptionalFloat(force, "stator_leakage_h", 0f, "$.force_response", 1e-6f, 1f, defaults.StatorLeakageH),
            RotorLeakageH = ReadOptionalFloat(force, "rotor_leakage_h", 0f, "$.force_response", 1e-6f, 1f, defaults.RotorLeakageH),
            MagnetizingH = ReadOptionalFloat(force, "magnetizing_h", 0f, "$.force_response", 1e-5f, 1f, defaults.MagnetizingH),
            PolePairs = ReadOptionalInt(force, "pole_pairs", 0, "$.force_response", 1, 16, defaults.PolePairs),
            FieldScale = ReadOptionalFloat(force, "field_scale", 0f, "$.force_response", 0.01f, 1000f,
                defaults.FieldScale),
            ReferenceLineVoltageV = ReadOptionalFloat(force, "reference_line_voltage_v", 0f,
                "$.force_response", 50f, 2000f, defaults.ReferenceLineVoltageV),
            ForceGain = ReadOptionalFloat(force, "force_gain", 0f, "$.force_response", 0f, 64f, defaults.ForceGain),
            DirectGain = ReadOptionalFloat(force, "direct_gain", 0f, "$.force_response", 0f, 4f, defaults.DirectGain),
            MaxComponents = ReadOptionalInt(force, "max_components", 0, "$.force_response", 1, 48, defaults.MaxComponents),
            MinFrequencyHz = ReadOptionalFloat(force, "min_frequency_hz", 0f, "$.force_response", 1f, 500f, defaults.MinFrequencyHz),
            Modes = modes.AsReadOnly(),
        };
    }

    private static VvvfCarrierSettings ParseCarrier(JsonElement root) {
        VvvfCarrierSettings defaults = new();
        if (!TryOptionalObject(root, "carrier", "$.carrier", out JsonElement carrier)) {
            return defaults;
        }

        VvvfCarrierMode mode = defaults.Mode;
        if (carrier.TryGetProperty("mode", out JsonElement modeElement)) {
            mode = ReadMode(modeElement, "$.carrier.mode");
        }

        float fixedHz = ReadOptionalFloat(carrier, "fixed_hz", 4000f, "$.carrier", 0.0001f, 20000f, defaults.FixedHz);
        float ratio = ReadOptionalFloat(carrier, "sync_pulse_ratio", 15f, "$.carrier", 2f, 2000f, defaults.SyncPulseRatio);
        float hysteresis = ReadOptionalFloat(carrier, "hysteresis_hz", 4f, "$.carrier", 0f, 100f, defaults.HysteresisHz);
        float slew = ReadOptionalFloat(carrier, "slew_hz_per_second", 8000f, "$.carrier", 0f, 1_000_000f, defaults.SlewHzPerSecond);
        IReadOnlyList<VvvfCarrierSegment> segments = ParseSegments(carrier, defaults.Segmented);

        return new VvvfCarrierSettings {
            Mode = mode,
            FixedHz = fixedHz,
            SyncPulseRatio = ratio,
            Segmented = segments,
            HysteresisHz = hysteresis,
            SlewHzPerSecond = slew,
        };
    }

    private static IReadOnlyList<VvvfCarrierSegment> ParseSegments(
        JsonElement carrier,
        IReadOnlyList<VvvfCarrierSegment> defaults) {
        if (!carrier.TryGetProperty("segmented", out JsonElement array)) {
            return defaults;
        }
        if (array.ValueKind != JsonValueKind.Array) {
            throw Error("$.carrier.segmented", "must be an array of carrier segments");
        }
        int count = array.GetArrayLength();
        if (count == 0 || count > MaxSegments) {
            throw Error("$.carrier.segmented", $"must contain 1..{MaxSegments} segments (got {count})");
        }

        var segments = new VvvfCarrierSegment[count];
        float previousEdge = 0f;
        int index = 0;
        foreach (JsonElement element in array.EnumerateArray()) {
            string path = $"$.carrier.segmented[{index}]";
            if (element.ValueKind != JsonValueKind.Object) {
                throw Error(path, "must be a JSON object");
            }
            float edge = ReadRequiredFloat(element, "max_electrical_hz", path, 0.0001f, 1_000_000f);
            float carrierHz = ReadRequiredFloat(element, "carrier_hz", path, 0.0001f, 20000f);
            if (index > 0 && edge <= previousEdge) {
                throw Error(path + ".max_electrical_hz",
                    $"must be strictly ascending (previous segment ends at {previousEdge})");
            }
            previousEdge = edge;
            segments[index] = new VvvfCarrierSegment { MaxElectricalHz = edge, CarrierHz = carrierHz };
            index++;
        }
        return Array.AsReadOnly(segments);
    }

    private static VvvfHarmonicSettings ParseHarmonics(JsonElement root) {
        VvvfHarmonicSettings defaults = new();
        if (!TryOptionalObject(root, "harmonics", "$.harmonics", out JsonElement harmonics)) {
            return defaults;
        }

        IReadOnlyList<int> orders = ParseOrders(
            harmonics, "electromagnetic_orders", "$.harmonics", 1, 64, MaxOrders, defaults.ElectromagneticOrders,
            required: true);
        IReadOnlyList<float> weights = ParseWeights(harmonics, orders.Count, defaults.Weights);
        IReadOnlyList<int> slipOrders = ParseOrders(
            harmonics, "slip_sideband_orders", "$.harmonics", 1, 64, MaxSlipOrders, defaults.SlipSidebandOrders,
            required: false);
        float slipWeight = ReadOptionalFloat(
            harmonics, "slip_sideband_weight", 0.18f, "$.harmonics", 0f, 2f, defaults.SlipSidebandWeight);

        return new VvvfHarmonicSettings {
            ElectromagneticOrders = orders,
            Weights = weights,
            SlipSidebandOrders = slipOrders,
            SlipSidebandWeight = slipWeight,
        };
    }

    private static IReadOnlyList<int> ParseOrders(
        JsonElement parent,
        string name,
        string path,
        int min,
        int max,
        int maxCount,
        IReadOnlyList<int> defaults,
        bool required) {
        if (!parent.TryGetProperty(name, out JsonElement array)) {
            if (required && defaults.Count == 0) {
                throw Error($"{path}.{name}", "is required");
            }
            return defaults;
        }
        if (array.ValueKind != JsonValueKind.Array) {
            throw Error($"{path}.{name}", "must be an array of positive integers");
        }
        int count = array.GetArrayLength();
        if (count > maxCount) {
            throw Error($"{path}.{name}", $"must contain at most {maxCount} entries (got {count})");
        }

        var values = new int[count];
        int index = 0;
        foreach (JsonElement element in array.EnumerateArray()) {
            values[index] = ReadInt(element, $"{path}.{name}[{index}]", min, max);
            index++;
        }
        return Array.AsReadOnly(values);
    }

    private static IReadOnlyList<float> ParseWeights(
        JsonElement harmonics,
        int expectedCount,
        IReadOnlyList<float> defaults) {
        if (!harmonics.TryGetProperty("weights", out JsonElement array)) {
            return defaults;
        }
        if (array.ValueKind != JsonValueKind.Array) {
            throw Error("$.harmonics.weights", "must be an array of numbers");
        }
        int count = array.GetArrayLength();
        if (count != expectedCount) {
            throw Error("$.harmonics.weights",
                $"must have the same length as electromagnetic_orders ({expectedCount}), got {count}");
        }

        var weights = new float[count];
        float sum = 0f;
        int index = 0;
        foreach (JsonElement element in array.EnumerateArray()) {
            float value = ReadFloat(element, $"$.harmonics.weights[{index}]", 0f, 2f);
            weights[index] = value;
            sum += value;
            index++;
        }
        if (!(sum > 0f)) {
            throw Error("$.harmonics.weights", "weights must not all be zero");
        }
        return Array.AsReadOnly(weights);
    }

    private static VvvfCarrierBandSettings ParseCarrierBand(JsonElement root) {
        VvvfCarrierBandSettings defaults = new();
        if (!TryOptionalObject(root, "carrier_band", "$.carrier_band", out JsonElement band)) {
            return defaults;
        }
        return new VvvfCarrierBandSettings {
            SidebandWeight = ReadOptionalFloat(
                band, "sideband_weight", 0.22f, "$.carrier_band", 0f, 2f, defaults.SidebandWeight),
            NoiseWeight = ReadOptionalFloat(
                band, "noise_weight", 0.05f, "$.carrier_band", 0f, 2f, defaults.NoiseWeight),
            NoiseBwHz = ReadOptionalFloat(
                band, "noise_bw_hz", 1200f, "$.carrier_band", 0.0001f, 20000f, defaults.NoiseBwHz),
        };
    }

    private static IReadOnlyList<VvvfResonanceSettings> ParseResonances(JsonElement root) {
        if (!root.TryGetProperty("resonances", out JsonElement array)) {
            return VvvfAudioProfile.DefaultResonances;
        }
        if (array.ValueKind != JsonValueKind.Array) {
            throw Error("$.resonances", "must be an array of resonance objects");
        }
        int count = array.GetArrayLength();
        if (count > MaxResonances) {
            throw Error("$.resonances", $"must contain at most {MaxResonances} entries (got {count})");
        }

        var resonances = new VvvfResonanceSettings[count];
        int index = 0;
        foreach (JsonElement element in array.EnumerateArray()) {
            string path = $"$.resonances[{index}]";
            if (element.ValueKind != JsonValueKind.Object) {
                throw Error(path, "must be a JSON object");
            }
            resonances[index] = new VvvfResonanceSettings {
                FreqHz = ReadRequiredFloat(element, "freq_hz", path, 0.0001f, 24000f),
                Q = ReadOptionalFloat(element, "q", 6f, path, 0.2f, 40f, 6f),
                Gain = ReadOptionalFloat(element, "gain", 0.18f, path, 0f, 2f, 0.18f),
                DriveOrder = ReadOptionalInt(element, "drive_order", 2, path, 1, 64, 2),
            };
            index++;
        }
        return Array.AsReadOnly(resonances);
    }

    private static VvvfTextureSettings ParseTexture(JsonElement root) {
        VvvfTextureSettings defaults = new();
        if (!TryOptionalObject(root, "texture", "$.texture", out JsonElement texture)) {
            return defaults;
        }
        return new VvvfTextureSettings {
            NoiseHz = ReadOptionalFloat(
                texture, "noise_hz", 900f, "$.texture", 0.0001f, 20000f, defaults.NoiseHz),
            NoiseGain = ReadOptionalFloat(
                texture, "noise_gain", 0.05f, "$.texture", 0f, 1f, defaults.NoiseGain),
        };
    }

    private static VvvfTractionSettings ParseTraction(JsonElement root) {
        VvvfTractionSettings defaults = new();
        if (!TryOptionalObject(root, "traction", "$.traction", out JsonElement traction)) {
            return defaults;
        }
        return new VvvfTractionSettings {
            DriveGain = ReadOptionalFloat(traction, "drive_gain", 1f, "$.traction", 0f, 4f, defaults.DriveGain),
            CoastGain = ReadOptionalFloat(traction, "coast_gain", 0.55f, "$.traction", 0f, 4f, defaults.CoastGain),
            RegenGain = ReadOptionalFloat(traction, "regen_gain", 0.8f, "$.traction", 0f, 4f, defaults.RegenGain),
            DriveOrderBoost = ReadOptionalFloat(
                traction, "drive_order_boost", 1f, "$.traction", 0f, 4f, defaults.DriveOrderBoost),
            RegenSidebandBoost = ReadOptionalFloat(
                traction, "regen_sideband_boost", 1.3f, "$.traction", 0f, 4f, defaults.RegenSidebandBoost),
        };
    }

    private static VvvfZeroSpeedSettings ParseZeroSpeed(JsonElement root) {
        VvvfZeroSpeedSettings defaults = new();
        if (!TryOptionalObject(root, "zero_speed", "$.zero_speed", out JsonElement zeroSpeed)) {
            return defaults;
        }
        return new VvvfZeroSpeedSettings {
            ExcitationHumHz = ReadOptionalFloat(
                zeroSpeed, "excitation_hum_hz", 90f, "$.zero_speed", 0.0001f, 20000f, defaults.ExcitationHumHz),
            ExcitationHumGain = ReadOptionalFloat(
                zeroSpeed, "excitation_hum_gain", 0.04f, "$.zero_speed", 0f, 1f, defaults.ExcitationHumGain),
        };
    }

    private static VvvfOutputSettings ParseOutput(JsonElement root) {
        VvvfOutputSettings defaults = new();
        if (!TryOptionalObject(root, "output", "$.output", out JsonElement output)) {
            return defaults;
        }
        float knee = ReadOptionalFloat(output, "soft_knee", 0.55f, "$.output", 0.0001f, 0.95f, defaults.SoftKnee);
        float hard = ReadOptionalFloat(output, "hard_limit", 0.6f, "$.output", 0.0001f, 1f, defaults.HardLimit);
        if (hard <= knee) {
            throw Error("$.output.hard_limit", $"must be greater than soft_knee ({knee}); got {hard}");
        }
        return new VvvfOutputSettings { SoftKnee = knee, HardLimit = hard };
    }

    // ---------------------------------------------------------------------------------------------
    // stage_maps: per-AcousticMapId timbre banks. Every key is optional and inherits the common
    // profile value; a negative sentinel means "not configured" so 0 stays a legal explicit value.
    // ---------------------------------------------------------------------------------------------

    private static IReadOnlyDictionary<string, VvvfAcousticMapSettings> ParseStageMaps(
        JsonElement root,
        int resonanceCount) {
        var maps = new Dictionary<string, VvvfAcousticMapSettings>(StringComparer.Ordinal);
        if (!root.TryGetProperty("stage_maps", out JsonElement stageMaps)) {
            return new ReadOnlyDictionary<string, VvvfAcousticMapSettings>(maps);
        }
        if (stageMaps.ValueKind != JsonValueKind.Object) {
            throw Error("$.stage_maps", "must be a JSON object keyed by acoustic map id");
        }

        int count = 0;
        foreach (JsonProperty _ in stageMaps.EnumerateObject()) {
            count++;
        }
        if (count > MaxStageMaps) {
            throw Error("$.stage_maps", $"must contain at most {MaxStageMaps} entries (got {count})");
        }

        foreach (JsonProperty property in stageMaps.EnumerateObject()) {
            string id = property.Name.Trim();
            string path = $"$.stage_maps.{property.Name}";
            if (!TractionProgramIdentifier.IsValid(id)) {
                throw Error(path, "invalid acoustic map id: restricted identifiers only "
                                  + "([A-Za-z0-9_][A-Za-z0-9_.-]{0,63}, no path separators, URL schemes or '..')");
            }
            if (maps.ContainsKey(id)) {
                throw Error(path, $"duplicate acoustic map id '{id}'");
            }
            if (property.Value.ValueKind != JsonValueKind.Object) {
                throw Error(path, "must be a JSON object");
            }
            maps.Add(id, ParseAcousticMap(property.Value, id, path, resonanceCount));
        }

        return new ReadOnlyDictionary<string, VvvfAcousticMapSettings>(maps);
    }

    private static VvvfAcousticMapSettings ParseAcousticMap(
        JsonElement map,
        string id,
        string path,
        int resonanceCount) {
        float transitionSeconds = ReadOptionalFloat(map, "transition_seconds", -1f, path, 0f, 1f, -1f);

        bool hasOrders = map.TryGetProperty("orders", out JsonElement ordersElement);
        bool hasWeights = map.TryGetProperty("weights", out JsonElement weightsElement);
        if (hasOrders != hasWeights) {
            throw Error(path, "orders and weights must be provided together");
        }
        IReadOnlyList<int> orders = Array.Empty<int>();
        IReadOnlyList<float> weights = Array.Empty<float>();
        if (hasOrders) {
            orders = ParseOrders(map, "orders", path, 1, 64, MaxOrders, Array.Empty<int>(), required: true);
            weights = ParseAcousticMapWeights(map, orders.Count, path);
        }

        float slipSidebandWeight = ReadOptionalFloat(map, "slip_sideband_weight", -1f, path, 0f, 2f, -1f);
        float carrierSidebandWeight = ReadOptionalFloat(map, "carrier_sideband_weight", -1f, path, 0f, 2f, -1f);
        float carrierNoiseWeight = ReadOptionalFloat(map, "carrier_noise_weight", -1f, path, 0f, 2f, -1f);
        float textureGain = ReadOptionalFloat(map, "texture_gain", -1f, path, 0f, 1f, -1f);
        float driveGain = ReadOptionalFloat(map, "drive_gain", -1f, path, 0f, 4f, -1f);
        float coastGain = ReadOptionalFloat(map, "coast_gain", -1f, path, 0f, 4f, -1f);
        float regenGain = ReadOptionalFloat(map, "regen_gain", -1f, path, 0f, 4f, -1f);
        float orderFamilyGain = ReadOptionalFloat(map, "order_family_gain", -1f, path, 0f, 1f, -1f);
        IReadOnlyList<float> resonanceGains = ParseAcousticMapResonanceGains(map, path, resonanceCount);
        VvvfAcousticModel? backend = ParseMapBackend(map, path);
        float pwmInverterGain = ReadOptionalFloat(map, "pwm_inverter_gain", -1f, path, 0f, 2f, -1f);
        float pwmActuatorGain = ReadOptionalFloat(map, "pwm_actuator_gain", -1f, path, 0f, 2f, -1f);

        return new VvvfAcousticMapSettings {
            Id = id,
            TransitionSeconds = transitionSeconds,
            Backend = backend,
            PwmInverterGain = pwmInverterGain,
            PwmActuatorGain = pwmActuatorGain,
            ElectromagneticOrders = orders,
            Weights = weights,
            SlipSidebandWeight = slipSidebandWeight,
            CarrierSidebandWeight = carrierSidebandWeight,
            CarrierNoiseWeight = carrierNoiseWeight,
            TextureGain = textureGain,
            ResonanceGains = resonanceGains,
            DriveGain = driveGain,
            CoastGain = coastGain,
            RegenGain = regenGain,
            OrderFamilyGain = orderFamilyGain,
        };
    }

    private static IReadOnlyList<float> ParseAcousticMapWeights(JsonElement map, int expectedCount, string path) {
        if (!map.TryGetProperty("weights", out JsonElement array)) {
            throw Error(path + ".weights", "is required when orders is provided");
        }
        if (array.ValueKind != JsonValueKind.Array) {
            throw Error(path + ".weights", "must be an array of numbers");
        }
        int count = array.GetArrayLength();
        if (count != expectedCount) {
            throw Error(path + ".weights",
                $"must have the same length as orders ({expectedCount}), got {count}");
        }

        var weights = new float[count];
        float sum = 0f;
        int index = 0;
        foreach (JsonElement element in array.EnumerateArray()) {
            float value = ReadFloat(element, $"{path}.weights[{index}]", 0f, 2f);
            weights[index] = value;
            sum += value;
            index++;
        }
        if (!(sum > 0f)) {
            throw Error(path + ".weights", "weights must not all be zero");
        }
        return Array.AsReadOnly(weights);
    }

    private static IReadOnlyList<float> ParseAcousticMapResonanceGains(
        JsonElement map,
        string path,
        int resonanceCount) {
        if (!map.TryGetProperty("resonance_gains", out JsonElement array)) {
            return Array.Empty<float>();
        }
        if (array.ValueKind != JsonValueKind.Array) {
            throw Error(path + ".resonance_gains", "must be an array of numbers");
        }
        int count = array.GetArrayLength();
        if (count != resonanceCount) {
            throw Error(path + ".resonance_gains",
                $"must have the same length as the common resonances array ({resonanceCount}), got {count}");
        }

        var gains = new float[count];
        int index = 0;
        foreach (JsonElement element in array.EnumerateArray()) {
            gains[index] = ReadFloat(element, $"{path}.resonance_gains[{index}]", 0f, 2f);
            index++;
        }
        return Array.AsReadOnly(gains);
    }

    // ---------------------------------------------------------------------------------------------
    // JSON helpers: strict finite numbers, explicit ranges and JSON paths in every error message.
    // ---------------------------------------------------------------------------------------------

    private static bool TryOptionalObject(
        JsonElement parent,
        string name,
        string path,
        out JsonElement value) {
        if (!parent.TryGetProperty(name, out value)) {
            return false;
        }
        if (value.ValueKind != JsonValueKind.Object) {
            throw Error(path, "must be a JSON object");
        }
        return true;
    }

    private static VvvfCarrierMode ReadMode(JsonElement element, string path) {
        if (element.ValueKind != JsonValueKind.String) {
            throw Error(path, "must be one of \"fixed\", \"synchronous\" or \"segmented\"");
        }
        string text = (element.GetString() ?? "").Trim();
        if (text.Equals("fixed", StringComparison.OrdinalIgnoreCase)) {
            return VvvfCarrierMode.Fixed;
        }
        if (text.Equals("synchronous", StringComparison.OrdinalIgnoreCase)) {
            return VvvfCarrierMode.Synchronous;
        }
        if (text.Equals("segmented", StringComparison.OrdinalIgnoreCase)) {
            return VvvfCarrierMode.Segmented;
        }
        throw Error(path, $"unknown carrier mode '{text}' (expected \"fixed\", \"synchronous\" or \"segmented\")");
    }

    private static float ReadRequiredFloat(
        JsonElement parent,
        string name,
        string path,
        float min,
        float max) {
        if (!parent.TryGetProperty(name, out JsonElement element)) {
            throw Error($"{path}.{name}", "is required");
        }
        return ReadFloat(element, $"{path}.{name}", min, max);
    }

    private static float ReadOptionalFloat(
        JsonElement parent,
        string name,
        float fallback,
        string path,
        float min,
        float max,
        float defaultValue) {
        if (!parent.TryGetProperty(name, out JsonElement element)) {
            return defaultValue;
        }
        _ = fallback;
        return ReadFloat(element, $"{path}.{name}", min, max);
    }

    private static int ReadOptionalInt(
        JsonElement parent,
        string name,
        int fallback,
        string path,
        int min,
        int max,
        int defaultValue) {
        if (!parent.TryGetProperty(name, out JsonElement element)) {
            return defaultValue;
        }
        _ = fallback;
        return ReadInt(element, $"{path}.{name}", min, max);
    }    private static float ReadFloat(JsonElement element, string path, float min, float max) {
        if (element.ValueKind != JsonValueKind.Number || !element.TryGetDouble(out double value)) {
            throw Error(path, "must be a finite JSON number");
        }
        float result = (float)value;
        if (!float.IsFinite(result)) {
            throw Error(path, "must be a finite number");
        }
        if (result < min || result > max) {
            throw Error(path, FormattableString.Invariant(
                $"must be in [{min}, {max}], got {result.ToString("G9", CultureInfo.InvariantCulture)}"));
        }
        return result;
    }

    private static int ReadInt(JsonElement element, string path, int min, int max) {
        if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt32(out int value)) {
            throw Error(path, "must be a JSON integer");
        }
        if (value < min || value > max) {
            throw Error(path, $"must be in [{min}, {max}], got {value}");
        }
        return value;
    }

    private static FormatException Error(string path, string message) =>
        new($"{path}: {message}");
}
