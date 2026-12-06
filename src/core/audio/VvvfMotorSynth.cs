using System;
using System.Collections.Generic;
using BusDriver.Core.Vehicle.Powertrain;

namespace BusDriver.Core.Audio;

/// <summary>
/// VVVF（异步/感应电机 + 平均 V/f）声音后端：由 <see cref="MotorSynthControl"/> 驱动，
/// 只用<b>平均模型</b>的电气量（<c>f_e</c>、转差、载波），<b>绝不使用 PWM 电压波形</b>。
///
/// <para><b>声学模型</b>（全部参数来自 <see cref="VvvfAudioProfile"/>）：</para>
/// <list type="bullet">
/// <item><description><b>电磁阶次族</b>：围绕定子电气频率 <c>f_e</c> 的谐波族 <c>order × f_e</c>
/// （默认 1/2/3/6/12，权重按 profile 归一化）；转差边带 <c>f_e × (1 ± |slip|)</c> 的
/// <c>slip_sideband_orders</c> 阶（仅当 |slip| &gt; 0 时出现）。</description></item>
/// <item><description><b>载波频带</b>：围绕实际载波 <c>f_c</c> 的离散边带 <c>f_c ± k·f_e</c>
/// （k=0,1,2）与围绕 <c>f_c</c> 的带限噪声（噪声经一阶低通后乘 <c>sin(φ_c)</c> 搬到载波附近，
/// 双边带宽约 2×<c>carrier_band.noise_bw_hz</c>）。</description></item>
/// <item><description><b>结构共振</b>：<c>resonances[]</c> 指定的 2–4 个双二阶带通（biquad band-pass），
/// 由对应电磁阶次信号激励（相位连续；系数在构造时预计算）。</description></item>
/// <item><description><b>宽带纹理</b>：一阶低通白噪声（固定种子），幅度 <c>texture.noise_gain</c>，
/// 速度包络淡入。</description></item>
/// <item><description><b>工况</b>：驱动/滑行/回收使用 <c>traction.drive_gain/coast_gain/regen_gain</c>；
/// 驱动时电磁阶次族随负载按 <c>drive_order_boost</c> 提升，回收时转差边带与载波边带乘
/// <c>regen_sideband_boost</c>（因此牵引与回收的频谱形状可测不同，而不只是响度不同）。</description></item>
/// <item><description><b>零速</b>：<c>Enabled &amp;&amp; ExcitationEnabled &amp;&amp; rpm≈0</c> 时输出
/// <c>zero_speed.excitation_hum_hz</c> 的低电平励磁嗡鸣（平滑淡入）；<c>!Enabled</c> 或未励磁时
/// 该嗡鸣淡出，并在 Enable 包络吸附到 0 后输出<b>精确静音</b>（不会留下常驻蜂鸣）。</description></item>
/// </list>
///
/// <para><b>载波选择</b>：优先遵从控制里的 <see cref="MotorSynthControl.Modulation"/> +
/// <see cref="MotorSynthControl.CarrierFrequencyHz"/>（物理模型已用滞回决定）；当载波不可用/为 0 时，
/// 后端按 profile 的三种模式自行推导：fixed = <c>carrier.fixed_hz</c>；
/// synchronous = <c>sync_pulse_ratio × f_e</c>；segmented = 按 <c>carrier.segmented</c> 频段选择。
/// segmented 的频段切换由后端自己实现<b>滞回状态机</b>（阈值 = 段边界 ± <c>hysteresis_hz</c>），
/// 边界附近的小幅振荡不会产生抖动。载波中心频率再按 <c>slew_hz_per_second</c> 做斜率限制
/// （0 = 立即跳变）。</para>
///
/// <para><b>物理权威 vs 预听回退</b>：控制里的 <see cref="MotorSynthControl.StateAuthority"/> 表示物理层
/// 已发布权威调制状态（im_vvvf 电驱快照）。此时载波<b>只</b>取 <see cref="MotorSynthControl.CarrierFrequencyHz"/>；
/// <see cref="MotorSynthControl.CarrierAvailable"/> = false 表示“合法无载波”（例如程序的安全阶段），
/// 目标载波为 0 Hz，<b>绝不</b>回退成 profile 的 4000 Hz 预听值。只有 <c>!StateAuthority</c>（无电气快照、
/// 纯预听/Fixture）时才按下面的 profile 模式推导，使 diesel/generic 与旧 VVVF 行为完全不变。</para>
///
/// <para><b>阶段音色（stage_maps）</b>：<see cref="MotorSynthControl.AcousticMapId"/> 只映射到
/// <see cref="VvvfAudioProfile.StageMaps"/> 里的音色 bank（阶次权重、转差/载波边带、纹理、共振增益、
/// drive/coast/regen 增益），<b>不参与实车阶段/载波选择</b>。映射变化时在采样域做交叉淡化
/// （时长优先级：map <c>transition_seconds</c> → 程序声明的 AudioTransitionSeconds → 0.08 s 默认值），
/// 从不调用 <see cref="Reset"/>、不重启相位；缺失映射回退公共音色并给出一次性诊断
/// （<see cref="MissingStageMap"/> / <see cref="LastMissingAcousticMapId"/>），不抛异常。</para>
///
/// <para><b>参考调制图案（TP4-TP7）</b>：<see cref="MotorSynthControl.Pattern"/> 有效时按实际执行的
/// 模式渲染——单脉冲/六步与折角<b>没有三角载波</b>（目标载波 0 Hz，绝不回退 4000 Hz），改由图案的
/// 线电压谐波对映射成感应电机声学力波阶次（5/7→6、11/13→12、17/19→18、23/25→24、29/31→30、
/// 35/37→36，成对取幅度并做轻微滚降；电压基波不参与，避免低频嗡鸣）从共享电气相位合成，折角
/// beta 变化在采样域连续插值（不是一个固定 EQ 开关）；同步 PWM 的载波相位直接取 <c>q·φ_e</c>
/// （共享相位锚定），不再各自平滑 fe 与 fc；异步阶段 <see cref="MotorSynthControl.CarrierStep"/>
/// 令载波在 block 边界直接跳变（程序 B 500→175 Hz 不被 slew 抹平）。参考阶段 map 的
/// <c>order_family_gain</c> 把电磁力波族压在开关载波之下，让载波成为主要音调。音频按仿真时钟自行
/// 积分相位，只做每样本有界的相位修正（<see cref="PhaseAnchorCorrections"/>），图案/阶段切换只做
/// 采样域交叉淡化，<b>从不</b>调用 <see cref="Reset"/>。</para>
///
/// <para><b>健康性</b>：任何高于 <c>0.45 × Fs</c> 的分量都不生成（抗混叠）；输出经 profile 的
/// soft-knee 软限幅 + 硬限幅；所有控制量都做有限性/范围消毒；增益/频率/负载/Enable/嗡鸣包络
/// 在采样域一阶平滑（约 15–30 ms），block 边界改控制值不产生阶跃。所有状态在构造时预分配，
/// <see cref="Render"/> 不分配托管内存；相同采样率 + 相同控制序列 → 逐样本一致（确定性）。
/// 相位累加器为 double 且对 2π 取模。</para>
///
/// <para><b>实现细节（可测口径）</b>：<see cref="SmoothedElectricalHz"/>、
/// <see cref="SmoothedCarrierHz"/>、<see cref="CarrierBandIndex"/>、<see cref="EnableEnvelope"/>、
/// <see cref="HumEnvelope"/>、<see cref="GainEnvelope"/>、<see cref="ActiveAcousticMapId"/>、
/// <see cref="AcousticMapBlend01"/>、<see cref="AcousticMapSwitchCount"/>、<see cref="MissingStageMap"/>、
/// <see cref="LastMissingAcousticMapId"/> 是只读调试/验收探针，不参与控制回路。</para>
/// </summary>
public sealed class VvvfMotorSynth : IMotorSynth {
    /// <summary>未提供极对数时用于由 |rpm| 推导 <c>f_e</c> 的默认值（4 极异步牵引电机）。</summary>
    public const int DefaultPolePairs = 2;

    /// <summary>额定定子电压参考（V RMS 线电压；仅用于把 StatorVoltageV 归一化成激励因子）。</summary>
    public const float NominalStatorVoltageV = 400f;

    /// <summary>转速接近 0 的判定窗口（rpm，幅值）；用于零速励磁嗡鸣。</summary>
    public const float HumRpmWindow = 20f;

    /// <summary>电气频率接近 0 的判定窗口（Hz）；用于零速励磁嗡鸣。</summary>
    public const float HumElectricalHzWindow = 0.5f;

    /// <summary>总电平预算（把归一化的分音和压到软限幅拐点以下，留动态余量）。</summary>
    private const float MasterGain = 0.30f;

    /// <summary>电气频率平滑时间常数（秒）。</summary>
    private const float ElectricalResponseSeconds = 0.02f;

    /// <summary>负载平滑时间常数（秒）。</summary>
    private const float LoadResponseSeconds = 0.03f;

    /// <summary>工况增益平滑时间常数（秒）。</summary>
    private const float GainResponseSeconds = 0.02f;

    /// <summary>Enable 淡入淡出时间常数（秒）。</summary>
    private const float EnableResponseSeconds = 0.02f;

    /// <summary>零速嗡鸣淡入淡出时间常数（秒）。</summary>
    private const float HumResponseSeconds = 0.03f;

    /// <summary>Enable 包络低于该值吸附到 0 → 精确静音。</summary>
    private const float EnableSilenceThreshold = 1e-4f;

    /// <summary>速度包络淡入的电气频率宽度（Hz）。</summary>
    private const float SpeedEnvelopeHz = 1.5f;

    /// <summary>载波频带在载波频率很低时的淡入宽度（Hz），避免 0 Hz 产生直流。</summary>
    private const float CarrierGateHz = 20f;

    /// <summary>声学映射未声明交叉时长且没有程序转换声明时使用的默认交叉时长（秒）。</summary>
    public const float DefaultAcousticMapTransitionSeconds = 0.08f;

    /// <summary>接受的 <c>AcousticMapId</c> 最大长度（更长的输入按“未知/缺失”处理，不分配/不抛异常）。</summary>
    private const int MaxAcousticMapIdLength = 64;

    private const double TwoPi = 2.0 * Math.PI;
    private const float TwoPiFloat = 2f * MathF.PI;

    private const uint TextureSeedL = 0xA17E_55D3u;
    private const uint TextureSeedR = 0x5B2C_9E11u;
    private const uint CarrierNoiseSeedL = 0x3C6E_F372u;
    private const uint CarrierNoiseSeedR = 0x91D4_A80Bu;

    // ---- immutable configuration / precomputed coefficients ----
    private readonly int _sampleRate;
    private readonly float _invSampleRate;
    private readonly VvvfAudioProfile _profile;
    private readonly float _softKnee;
    private readonly float _hardLimit;
    private readonly float _softWidth;

    // Order union: the common profile orders first (identical values/indices as before, so the legacy
    // path stays bit-for-bit unchanged) followed by map-only orders in ascending order. Per-order
    // weights are timbre state (crossfade source/target), not constants.
    private readonly int[] _order;
    private readonly float[] _orderStereoOffset;
    private readonly float[] _commonOrderWeights;
    private readonly float[] _timbreOrderWeights;
    private readonly float[] _fromOrderWeights;

    private readonly int[] _slipOrder;
    private readonly float[] _slipStereoOffset;

    private readonly float _carrierNoiseNormalization;
    private readonly float _carrierNoiseBwHz;

    private readonly Biquad[] _resonanceCoefficients;
    private readonly bool[] _resonanceUsable;
    private readonly int[] _resonanceDriveOrder;
    private readonly float[] _commonResonanceGain;
    private readonly float[] _timbreResonanceGain;
    private readonly float[] _fromResonanceGain;

    private readonly float _textureGain;
    private readonly float _textureNormalization;

    private readonly float _driveOrderBoost;
    private readonly float _regenSidebandBoost;

    private readonly float _humHz;
    private readonly float _humGain;

    private readonly float _fixedCarrierHz;
    private readonly float _syncPulseRatio;
    private readonly float _hysteresisHz;
    private readonly float _slewPerSample;
    private readonly VvvfCarrierMode _profileCarrierMode;
    private readonly int _segmentCount;
    private readonly float[] _segmentMaxElectricalHz = Array.Empty<float>();
    private readonly float[] _segmentCarrierHz = Array.Empty<float>();

    // ---- acoustic-map timbre banks (compiled once; every transition allocates nothing) ----
    private readonly CompiledAcousticMap _commonTimbre;
    private readonly Dictionary<string, CompiledAcousticMap> _compiledMaps;
    private CompiledAcousticMap _targetTimbre;

    // Current timbre state (equal to the target bank outside a crossfade) and its per-sample source.
    private float _timbreSlipWeight;
    private float _timbreCarrierSidebandWeight;
    private float _timbreCarrierNoiseWeight;
    private float _timbreTextureScale;
    private float _timbreDriveGain;
    private float _timbreCoastGain;
    private float _timbreRegenGain;
    private float _timbreOrderFamilyGain;
    private float _fromSlipWeight;
    private float _fromCarrierSidebandWeight;
    private float _fromCarrierNoiseWeight;
    private float _fromTextureScale;
    private float _fromDriveGain;
    private float _fromCoastGain;
    private float _fromRegenGain;
    private float _fromOrderFamilyGain;

    // ---- acoustic-map crossfade / diagnostics ----
    private bool _crossfadeActive;
    private float _mapBlend;
    private float _crossfadeStep;
    private string? _requestedAcousticMapId;
    private string? _activeAcousticMapId;
    private int _acousticMapSwitchCount;
    private bool _missingStageMap;
    private string? _lastMissingAcousticMapId;

    // ---- TP4-TP7 reference modulation: pattern banks, shared-phase anchor, carrier step ----
    /// <summary>Harmonic slots of the reference pattern acoustic family (acoustic force-wave orders).</summary>
    private const int PatternHarmonicSlots = ModulationPattern.MaxHarmonics;

    /// <summary>
    /// Acoustic force-wave orders of the pattern family: the pattern's line-voltage harmonic pairs
    /// (5,7) / (11,13) / (17,19) / (23,25) / (29,31) / (35,37) map to the induction-motor force-wave
    /// orders 6 / 12 / 18 / 24 / 30 / 36 (a pair is one acoustic order, not two voltage lines).
    /// </summary>
    /// <summary>Odd line-voltage harmonics kept in the reconstructed switched waveform.</summary>
    private static readonly int[] PatternWaveformOrders = { 5, 7, 11, 13, 17, 19, 23, 25 };

    /// <summary>Motor force orders blended under the waveform (6/12/18 × f_e).</summary>
    private static readonly int[] PatternForceOrders = { 6, 12, 18 };

    /// <summary>Fundamental gain of the reconstructed switched waveform.</summary>
    private const float PatternWaveformFundamentalGain = 0.45f;

    /// <summary>Harmonic gain of the reconstructed switched waveform (relative to the fundamental).</summary>
    private const float PatternWaveformHarmonicGain = 0.45f;

    /// <summary>Scale of the low-level motor force family (kept below the waveform fundamental).</summary>
    private const float PatternForceScale = 0.4f;

    /// <summary>Time constant of the bounded shared-phase correction (s).</summary>
    private const float PhaseAnchorTimeConstantSeconds = 0.05f;

    /// <summary>Per-sample cap of the shared-phase correction, rad (bounded, never a phase jump).</summary>
    private const float PhaseAnchorMaxCorrectionRad = 0.002f;

    /// <summary>Residual phase error below which the bounded anchor stops correcting (rad).</summary>
    private const float PhaseAnchorCorrectionEpsilon = 2e-6f;

    /// <summary>Time constant used to fade the legacy order family in/out around pattern modes (s).</summary>
    private const float OrderFamilyBlendSeconds = 0.04f;

    /// <summary>Time constant of the per-slot pattern harmonic weight smoothing (s).</summary>
    private const float PatternWeightSeconds = 0.02f;

    /// <summary>One-pole acoustic low-pass cutoff for the switched-waveform pattern family (Hz).</summary>
    private const float PatternLowPassHz = 1800f;

    private ModulationPattern? _pattern;
    private ModulationPattern? _bankPattern;
    private ModulationKind _modulationKind = ModulationKind.LegacyCarrier;
    private bool _patternFamilyActive;
    private bool _patternPhaseAnchored;
    private bool _patternSyncLocked;
    private int _patternSyncPulseNumber;
    private float _patternFoldAngleRad;
    private float _patternPhaseErrorRad;
    private float _phaseAnchorCoefficient;
    private int _phaseAnchorCorrections;
    private int _carrierStepAppliedCount;
    private bool _carrierStepRequested;
    private float _orderFamilyBlendSmoothed = 1f;
    private float _orderFamilyBlendTarget = 1f;
    private float _orderFamilyBlendCoefficient;
    private float _patternWeightCoefficient;
    private float _patternLowPassCoeff;
    private float _patternLowPassL;
    private float _patternLowPassR;
    private int _patternHarmonicCount;
    private int _patternSwitchDeclickSamples;
    private int _patternSwitchDeclickTotal;
    private double _syncCarrierLockDecay;
    private bool _wasSyncCarrierLocked;
    private double _syncCarrierPhaseOffset;
    private bool _legacyHasRendered;
    private float _outputWarmthCoeff;
    private float _outputWarmthL;
    private float _outputWarmthR;
    private double _legacyAudioTime;
    private double _legacyLastControlTime = -1.0;
    private bool _legacyClockInitialized;

    private readonly int[] _patternOrders = new int[PatternHarmonicSlots];
    private readonly float[] _patternWeights = new float[PatternHarmonicSlots];
    private readonly float[] _patternPhases = new float[PatternHarmonicSlots];
    private readonly int[] _patternTargetOrders = new int[PatternHarmonicSlots];
    private readonly float[] _patternTargetWeights = new float[PatternHarmonicSlots];
    private readonly float[] _patternTargetPhases = new float[PatternHarmonicSlots];
    private readonly int[] _patternFromOrders = new int[PatternHarmonicSlots];
    private readonly float[] _patternFromWeights = new float[PatternHarmonicSlots];
    private readonly float[] _patternFromPhases = new float[PatternHarmonicSlots];
    private bool _patternBankBlendActive;
    private float _patternBankBlend;
    private float _patternBankBlendStep;

    // ---- smoothing coefficients ----
    private readonly float _electricalCoeff;
    private readonly float _loadCoeff;
    private readonly float _gainCoeff;
    private readonly float _enableCoeff;
    private readonly float _humCoeff;
    private readonly float _textureCoeff;
    private readonly float _carrierNoiseCoeff;

    // ---- control targets (per block) ----
    private float _targetElectricalHz;
    private float _targetLoad;
    private float _targetSlipMagnitude;
    private float _targetCarrierHz;
    private float _targetHum;
    private float _targetTextureGain;
    private float _audioTransitionSeconds;
    private float _fluxFactor = 1f;
    private float _voltageFactor = 1f;
    private float _rpm;
    private int _polePairs = DefaultPolePairs;
    private bool _enabled;
    private bool _excitationEnabled;
    private bool _driving;
    private bool _regenerating;

    // ---- smoothed state ----
    private float _electricalHz;
    private float _load;
    private float _slip;
    private float _carrierHz;
    private float _modeGain;
    private float _enableGain;
    private float _humEnvelope;
    private float _textureGainSmoothed;

    // ---- oscillator phases (double, modulo 2π) ----
    private double _phaseElectrical;
    private double _phaseCarrier;
    private double _phaseSlipPlus;
    private double _phaseSlipMinus;
    private double _phaseHum;

    // ---- noise / filter state ----
    private uint _textureStateL = TextureSeedL;
    private uint _textureStateR = TextureSeedR;
    private uint _carrierNoiseStateL = CarrierNoiseSeedL;
    private uint _carrierNoiseStateR = CarrierNoiseSeedR;
    private float _textureLowPassL;
    private float _textureLowPassR;
    private float _carrierNoiseLowPassL;
    private float _carrierNoiseLowPassR;
    private readonly BiquadState[] _resonanceStateL;
    private readonly BiquadState[] _resonanceStateR;

    private int _carrierBandIndex;
    private bool _carrierBandInitialized;

    // VA1-VA4 force-response backend (reference programs only; legacy path remains bit-identical).
    private readonly MotorAcousticForceModel _forceModel;
    private bool _forceResponseActive;

    // Video-reference PWM audition backend (line-to-line switching waveform + optional actuator layer).
    private readonly VvvfPwmLineSynth _pwm;
    private VvvfAcousticModel _acousticBackend;

    public VvvfMotorSynth(int sampleRate, VvvfAudioProfile? profile = null) {
        if (sampleRate <= 0) {
            throw new ArgumentOutOfRangeException(nameof(sampleRate), "sample rate must be positive");
        }
        _sampleRate = sampleRate;
        _invSampleRate = 1f / sampleRate;
        _profile = profile ?? VvvfAudioProfile.Default;
        _forceModel = new MotorAcousticForceModel(sampleRate, _profile.ForceResponse);
        _pwm = new VvvfPwmLineSynth(sampleRate, _profile.PwmLine);
        _acousticBackend = _profile.AcousticModel;

        _softKnee = _profile.Output.SoftKnee;
        _hardLimit = _profile.Output.HardLimit;
        _softWidth = MathF.Max(_hardLimit - _softKnee, 1e-4f);

        // ---- electromagnetic orders: common bank first (identical to the legacy layout), then any
        // map-only orders appended in ascending order so legacy sample values never shift. ----
        VvvfHarmonicSettings harmonics = _profile.Harmonics;
        int[] orderUnion = BuildOrderUnion(harmonics, _profile.StageMaps, out int commonOrderCount);
        _order = orderUnion;
        int orderCount = orderUnion.Length;
        _orderStereoOffset = new float[orderCount];
        _commonOrderWeights = new float[orderCount];
        _timbreOrderWeights = new float[orderCount];
        _fromOrderWeights = new float[orderCount];
        float weightSum = 0f;
        for (int i = 0; i < commonOrderCount; i++) {
            float weight = MathF.Max(harmonics.Weights[i], 0f);
            _commonOrderWeights[i] = weight;
            weightSum += weight;
        }
        if (weightSum > 1e-6f) {
            for (int i = 0; i < commonOrderCount; i++) {
                _commonOrderWeights[i] /= weightSum;
            }
        }
        for (int i = 0; i < orderCount; i++) {
            _orderStereoOffset[i] = 0.06f * i;
        }
        Array.Copy(_commonOrderWeights, _timbreOrderWeights, orderCount);
        Array.Copy(_commonOrderWeights, _fromOrderWeights, orderCount);

        int slipCount = harmonics.SlipSidebandOrders.Count;
        _slipOrder = new int[slipCount];
        _slipStereoOffset = new float[slipCount];
        for (int i = 0; i < slipCount; i++) {
            _slipOrder[i] = Math.Clamp(harmonics.SlipSidebandOrders[i], 1, 64);
            _slipStereoOffset[i] = 0.045f * (i + 1);
        }

        // ---- carrier band ----
        _carrierNoiseBwHz = MathF.Max(_profile.CarrierBand.NoiseBwHz, 1f);
        _carrierNoiseCoeff = OnePoleCoefficient(_profile.CarrierBand.NoiseBwHz, sampleRate);
        _carrierNoiseNormalization = OnePoleNoiseNormalization(_carrierNoiseCoeff);

        // ---- resonances (biquad band-pass driven by an electromagnetic order) ----
        // Coefficients are built for every usable resonance; the timbre gain (common or stage map)
        // decides whether it contributes, so a stage map may raise a gain the common bank leaves at 0.
        int resonanceCount = _profile.Resonances.Count;
        _resonanceCoefficients = new Biquad[resonanceCount];
        _resonanceUsable = new bool[resonanceCount];
        _resonanceDriveOrder = new int[resonanceCount];
        _commonResonanceGain = new float[resonanceCount];
        _timbreResonanceGain = new float[resonanceCount];
        _fromResonanceGain = new float[resonanceCount];
        _resonanceStateL = new BiquadState[resonanceCount];
        _resonanceStateR = new BiquadState[resonanceCount];
        for (int i = 0; i < resonanceCount; i++) {
            VvvfResonanceSettings resonance = _profile.Resonances[i];
            float gain = float.IsFinite(resonance.Gain) ? MathF.Max(resonance.Gain, 0f) : 0f;
            _commonResonanceGain[i] = gain;
            _resonanceDriveOrder[i] = Math.Clamp(resonance.DriveOrder, 1, 64);
            bool usable = float.IsFinite(resonance.FreqHz) && resonance.FreqHz > 0f
                          && resonance.FreqHz < 0.45f * sampleRate
                          && float.IsFinite(resonance.Q) && resonance.Q > 0f;
            _resonanceUsable[i] = usable;
            _resonanceCoefficients[i] = Biquad.BandPass(
                resonance.FreqHz, resonance.Q, sampleRate, usable);
        }
        Array.Copy(_commonResonanceGain, _timbreResonanceGain, resonanceCount);
        Array.Copy(_commonResonanceGain, _fromResonanceGain, resonanceCount);

        // ---- texture ----
        _textureGain = MathF.Max(_profile.Texture.NoiseGain, 0f);
        _textureCoeff = OnePoleCoefficient(_profile.Texture.NoiseHz, sampleRate);
        _textureNormalization = OnePoleNoiseNormalization(_textureCoeff);

        // ---- traction / zero speed ----
        _driveOrderBoost = MathF.Max(_profile.Traction.DriveOrderBoost, 0f);
        _regenSidebandBoost = MathF.Max(_profile.Traction.RegenSidebandBoost, 0f);
        _humHz = Math.Clamp(_profile.ZeroSpeed.ExcitationHumHz, 0.1f, 0.45f * sampleRate);
        _humGain = MathF.Max(_profile.ZeroSpeed.ExcitationHumGain, 0f);

        // ---- carrier selection ----
        VvvfCarrierSettings carrier = _profile.Carrier;
        _profileCarrierMode = carrier.Mode;
        _fixedCarrierHz = Math.Clamp(carrier.FixedHz, 0f, 0.45f * sampleRate);
        _syncPulseRatio = MathF.Max(carrier.SyncPulseRatio, 1f);
        _hysteresisHz = MathF.Max(carrier.HysteresisHz, 0f);
        _slewPerSample = carrier.SlewHzPerSecond > 0f
            ? carrier.SlewHzPerSecond * _invSampleRate
            : 0f;
        _segmentCount = carrier.Segmented.Count;
        if (_segmentCount > 0) {
            _segmentMaxElectricalHz = new float[_segmentCount];
            _segmentCarrierHz = new float[_segmentCount];
            for (int i = 0; i < _segmentCount; i++) {
                _segmentMaxElectricalHz[i] = MathF.Max(carrier.Segmented[i].MaxElectricalHz, 0f);
                _segmentCarrierHz[i] = Math.Clamp(carrier.Segmented[i].CarrierHz, 0f, 0.45f * sampleRate);
            }
        }

        // ---- smoothing ----
        _electricalCoeff = SmoothingCoefficient(ElectricalResponseSeconds, sampleRate);
        _loadCoeff = SmoothingCoefficient(LoadResponseSeconds, sampleRate);
        _gainCoeff = SmoothingCoefficient(GainResponseSeconds, sampleRate);
        _enableCoeff = SmoothingCoefficient(EnableResponseSeconds, sampleRate);
        _humCoeff = SmoothingCoefficient(HumResponseSeconds, sampleRate);

        // ---- stage acoustic-map timbre banks (compiled once; SetControl/Render allocate nothing) ----
        var orderIndex = new Dictionary<int, int>(orderCount);
        for (int i = 0; i < orderCount; i++) {
            orderIndex.TryAdd(_order[i], i);
        }
        _commonTimbre = new CompiledAcousticMap {
            Id = null,
            OrderWeights = (float[])_commonOrderWeights.Clone(),
            SlipSidebandWeight = MathF.Max(harmonics.SlipSidebandWeight, 0f),
            CarrierSidebandWeight = MathF.Max(_profile.CarrierBand.SidebandWeight, 0f),
            CarrierNoiseWeight = MathF.Max(_profile.CarrierBand.NoiseWeight, 0f),
            TextureGain = 1f,
            ResonanceGains = (float[])_commonResonanceGain.Clone(),
            DriveGain = MathF.Max(_profile.Traction.DriveGain, 0f),
            CoastGain = MathF.Max(_profile.Traction.CoastGain, 0f),
            RegenGain = MathF.Max(_profile.Traction.RegenGain, 0f),
            TransitionSeconds = -1f,
        };
        _compiledMaps = new Dictionary<string, CompiledAcousticMap>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, VvvfAcousticMapSettings> entry in _profile.StageMaps) {
            _compiledMaps[entry.Key] = CompileAcousticMap(entry.Value, orderIndex);
        }
        _targetTimbre = _commonTimbre;
        CopyTimbre(_commonTimbre, _timbreOrderWeights, _timbreResonanceGain);
        CopyTimbre(_commonTimbre, _fromOrderWeights, _fromResonanceGain);
        _timbreSlipWeight = _commonTimbre.SlipSidebandWeight;
        _fromSlipWeight = _timbreSlipWeight;
        _timbreCarrierSidebandWeight = _commonTimbre.CarrierSidebandWeight;
        _fromCarrierSidebandWeight = _timbreCarrierSidebandWeight;
        _timbreCarrierNoiseWeight = _commonTimbre.CarrierNoiseWeight;
        _fromCarrierNoiseWeight = _timbreCarrierNoiseWeight;
        _timbreTextureScale = 1f;
        _fromTextureScale = 1f;
        _timbreDriveGain = _commonTimbre.DriveGain;
        _fromDriveGain = _timbreDriveGain;
        _timbreCoastGain = _commonTimbre.CoastGain;
        _fromCoastGain = _timbreCoastGain;
        _timbreRegenGain = _commonTimbre.RegenGain;
        _fromRegenGain = _timbreRegenGain;
        _timbreOrderFamilyGain = _commonTimbre.OrderFamilyGain;
        _fromOrderFamilyGain = _timbreOrderFamilyGain;
        _crossfadeStep = 1f;
        _mapBlend = 0f;

        // ---- TP4-TP7 pattern / phase-anchor / carrier-step coefficients ----
        _phaseAnchorCoefficient = SmoothingCoefficient(PhaseAnchorTimeConstantSeconds, sampleRate);
        _patternWeightCoefficient = SmoothingCoefficient(PatternWeightSeconds, sampleRate);
        _patternLowPassCoeff = 1f - MathF.Exp(-2f * MathF.PI * PatternLowPassHz / sampleRate);
        _orderFamilyBlendCoefficient = SmoothingCoefficient(OrderFamilyBlendSeconds, sampleRate);
        _syncCarrierLockDecay = Math.Exp(-1.0 / (0.025 * sampleRate));
        _outputWarmthCoeff = OnePoleCoefficient(6500f, sampleRate);
        _patternBankBlendStep = 1f;

        Reset();
    }

    /// <summary>使用的采样率（Hz）。</summary>
    public int SampleRate => _sampleRate;

    /// <summary>使用的参数配置（只读；构造后不变）。</summary>
    public VvvfAudioProfile Profile => _profile;

    /// <summary>平滑后的定子电气频率（Hz），调试/验收探针。</summary>
    public float SmoothedElectricalHz => _electricalHz;

    /// <summary>平滑后的载波/开关频率（Hz），调试/验收探针。</summary>
    public float SmoothedCarrierHz => _carrierHz;

    /// <summary>平滑后的负载（0..1），调试/验收探针。</summary>
    public float SmoothedLoad01 => _load;

    /// <summary>当前工况增益包络（drive/coast/regen 平滑值），调试/验收探针。</summary>
    public float GainEnvelope => _modeGain;

    /// <summary>Enable 淡入淡出包络（0..1）；0 = 精确静音，调试/验收探针。</summary>
    public float EnableEnvelope => _enableGain;

    /// <summary>零速励磁嗡鸣包络（0..1），调试/验收探针。</summary>
    public float HumEnvelope => _humEnvelope;

    /// <summary>
    /// 当前分段载波频段索引（profile <c>carrier.segmented</c> 的下标）；无分段表时为 -1。
    /// 该状态机带滞回，供载波抖动验收读取。
    /// </summary>
    public int CarrierBandIndex => _segmentCount > 0 ? _carrierBandIndex : -1;

    /// <summary>本 block 期望的载波频率（Hz，未平滑；物理命令或后端模式推导值）。</summary>
    public float TargetCarrierHz => _targetCarrierHz;

    /// <summary>
    /// 当前实际应用的阶段声学映射 id（共享不可变字符串；null = 公共音色 —— 未请求映射、映射缺失
    /// 或回到 legacy 路径）。只反映音色选择，不代表实车阶段。
    /// </summary>
    public string? ActiveAcousticMapId => _activeAcousticMapId;

    /// <summary>
    /// 阶段音色交叉进度：交叉中 = 归一化时间 [0,1)（单调递增），完成后 = 1（应用了映射）或
    /// 0（公共音色）。调试/验收探针。
    /// </summary>
    public float AcousticMapBlend01 => _crossfadeActive
        ? _mapBlend
        : (_targetTimbre != null && _targetTimbre.Id != null ? 1f : 0f);

    /// <summary>已应用的阶段音色切换次数（含切回公共音色；调试/验收探针）。</summary>
    public int AcousticMapSwitchCount => _acousticMapSwitchCount;

    /// <summary>
    /// 是否曾收到一个在 Profile <c>stage_maps</c> 中不存在的 <c>AcousticMapId</c>（一次性诊断；
    /// 回退公共音色，绝不抛异常，也不改变电驱状态）。
    /// </summary>
    public bool MissingStageMap => _missingStageMap;

    /// <summary>最近一次缺失的声学映射 id（共享字符串；从未缺失时为 null）。</summary>
    public string? LastMissingAcousticMapId => _lastMissingAcousticMapId;

    /// <summary>
    /// 当前渲染的参考调制图案 id（共享字符串；legacy 载波 / 无图案时为 null）。这是合成器实际
    /// 使用的图案，不参与物理选择。
    /// </summary>
    public string? PatternIdInUse => _pattern?.PatternId ?? _bankPattern?.PatternId;

    /// <summary>
    /// 当前图案声学族的有界力波阶次数（6/12/18/24/30/36；0 = 非图案模式）。线电压谐波对已映射为
    /// 声学力波阶次，电压基波（1 阶）不参与，避免低频嗡鸣。
    /// </summary>
    public int PatternHarmonicCount => _patternHarmonicCount;

    /// <summary>最近一次应用的折角（rad；非折角模式为 0），调试/验收探针。</summary>
    public float LastAppliedFoldAngleRad => _patternFamilyActive || _patternBankBlendActive
        ? _patternFoldAngleRad
        : 0f;

    /// <summary>合成立即应用的有意载波跳变次数（程序 B 500→175 Hz；不经过 slew）。</summary>
    public int CarrierStepAppliedCount => _carrierStepAppliedCount;

    /// <summary>
    /// 有界共享相位修正次数。音频按仿真时钟自行积分相位，只按有界速率向共享相位锚点修正；
    /// 该计数用于验收“相位对齐发生过，但没有 Reset/跳变”。
    /// </summary>
    public int PhaseAnchorCorrections => _phaseAnchorCorrections;

    /// <summary>
    /// 写入本 block 的控制量。可在任意 block 边界调用；内部只记录目标值，平滑在采样域进行。
    /// </summary>
    public void SetControl(in MotorSynthControl control) {
        float rpm = FiniteOr(control.Rpm, 0f);
        _rpm = Math.Clamp(rpm, -30000f, 30000f);
        _polePairs = control.PolePairs > 0 ? Math.Clamp(control.PolePairs, 1, 16) : DefaultPolePairs;

        float electricalHz = FiniteOr(control.ElectricalFrequencyHz, 0f);
        if (electricalHz <= 0f) {
            // 只有转速时按 f_e = |rpm| / 60 × pole pairs 推导（含转差的近似在物理侧完成）。
            electricalHz = MathF.Abs(_rpm) / 60f * _polePairs;
        }
        _targetElectricalHz = Math.Clamp(electricalHz, 0f, 0.45f * _sampleRate);

        _targetLoad = Math.Clamp(FiniteOr(control.Load01, 0f), 0f, 1f);
        _targetSlipMagnitude = Math.Clamp(MathF.Abs(FiniteOr(control.Slip, 0f)), 0f, 0.5f);

        _enabled = control.Enabled;
        _excitationEnabled = control.ExcitationEnabled;
        _driving = control.Enabled && control.Driving;
        _regenerating = control.Enabled && control.Regenerating;

        // 磁通/电压只做有界激励因子；不可用（0/非有限）时视为额定 1.0。
        float flux = FiniteOr(control.FluxPerUnit, 0f);
        _fluxFactor = flux > 0f ? Math.Clamp(flux, 0.25f, 1.5f) : 1f;
        float voltage = FiniteOr(control.StatorVoltageV, 0f);
        _voltageFactor = voltage > 0f ? Math.Clamp(voltage / NominalStatorVoltageV, 0.25f, 1.5f) : 1f;

        bool atZeroSpeed = MathF.Abs(_rpm) < HumRpmWindow && _targetElectricalHz < HumElectricalHzWindow;
        _targetHum = _enabled && _excitationEnabled && atZeroSpeed ? 1f : 0f;
        _targetTextureGain = _targetLoad;

        float transitionSeconds = FiniteOr(control.AudioTransitionSeconds, 0f);
        _audioTransitionSeconds = Math.Clamp(transitionSeconds, 0f, 1f);
        ApplyAcousticMap(control.AcousticMapId);
        UpdatePattern(control);

        UpdateCarrierTarget(control);

        _acousticBackend = ResolveAcousticBackend(control.AcousticMapId);
        _forceResponseActive = _acousticBackend == VvvfAcousticModel.ForceResponseV1;
        if (_forceResponseActive) {
            _forceModel.Update(control);
            if (System.Environment.GetEnvironmentVariable("BUSDRIVER_FORCE_DEBUG") == "1") {
                Console.Error.WriteLine($"[force] map={control.AcousticMapId} fe={control.ElectricalFrequencyHz:F2} " +
                    $"fields={_forceModel.FieldCount} forces={_forceModel.ForceCount} note={_forceModel.SourceNote} " +
                    $"enabled={_enabled} drive={_driving} regen={_regenerating} mode={_timbreDriveGain:F2}");
            }
        } else if (_acousticBackend is VvvfAcousticModel.ReferencePwmLine
                   or VvvfAcousticModel.ReferencePwmActuator) {
            ResolvePwmMapGains(in control, out float inverterGain, out float actuatorGain);
            _pwm.SetActuatorInputs(control.SpeedKph, control.Load01);
            _pwm.Update(control, _acousticBackend, inverterGain, actuatorGain);
        }
    }

    private VvvfAcousticModel ResolveAcousticBackend(string? acousticMapId) {
        if (_profile.TryGetStageMap(acousticMapId, out VvvfAcousticMapSettings map)) {
            if (map.Backend is { } explicitBackend) {
                return explicitBackend;
            }

            if (map.PwmInverterGain >= 0f || map.PwmActuatorGain >= 0f) {
                return VvvfAcousticModel.ReferencePwmLine;
            }
        }

        if (_profile.AcousticModel == VvvfAcousticModel.ForceResponseV1
            && _profile.ForceResponse.MatchesReferenceMap(acousticMapId)) {
            return VvvfAcousticModel.ForceResponseV1;
        }

        return _profile.AcousticModel;
    }

    private void ResolvePwmMapGains(in MotorSynthControl control, out float inverterGain, out float actuatorGain) {
        inverterGain = 1f;
        actuatorGain = 1f;
        if (!_profile.TryGetStageMap(control.AcousticMapId, out VvvfAcousticMapSettings map)) {
            return;
        }

        if (map.PwmInverterGain >= 0f) {
            inverterGain = Math.Clamp(map.PwmInverterGain, 0f, 2f);
        }

        if (map.PwmActuatorGain >= 0f) {
            actuatorGain = Math.Clamp(map.PwmActuatorGain, 0f, 2f);
        }

        // Coasting regenerative deceleration (throttle released with active coast-regen torque, e.g.
        // bydbus5's 700 Nm coast regen): physical branch stays Coasting (ref_b_coast has
        // PwmInverterGain=0 for true zero-torque coast / <3.3 km/h brake-Off), so blend in a
        // moderate load-scaled regen inverter layer while genuine regenerative power is flowing
        // above the low-speed cutoff, alongside the mechanical/gear actuator layer.
        if (inverterGain <= 0f
            && _regenerating
            && control.OperatingMode == ElectricOperatingMode.Coasting
            && control.SpeedKph >= 3.3f) {
            inverterGain = Math.Clamp(0.52f + 0.38f * _targetLoad, 0.52f, 0.90f);
        }
    }

    /// <summary>渲染 2 声道交错样本（长度必须是偶数）。不分配托管内存、不加锁。</summary>
    public void Render(Span<float> interleavedStereo) {
        if ((interleavedStereo.Length & 1) != 0) {
            throw new ArgumentException(
                "stereo interleaved buffer length must be even", nameof(interleavedStereo));
        }
        int frames = interleavedStereo.Length / 2;
        if (frames == 0) {
            return;
        }

        if (_forceResponseActive) {
            RenderForceResponse(interleavedStereo, frames);
            return;
        }

        if (_acousticBackend is VvvfAcousticModel.ReferencePwmLine
            or VvvfAcousticModel.ReferencePwmActuator) {
            RenderPwm(interleavedStereo, frames);
            return;
        }

        float nyquistGuard = 0.45f * _sampleRate;
        float slew = _slewPerSample;

        for (int frame = 0; frame < frames; frame++) {
            // ---- acoustic-map timbre crossfade (sample domain, monotonic, never resets phases) ----
            float blendT = 1f;
            if (_crossfadeActive) {
                _mapBlend += _crossfadeStep;
                if (_mapBlend >= 1f) {
                    _mapBlend = 1f;
                    _crossfadeActive = false;
                }
                blendT = SmoothStep01(_mapBlend);
            }
            bool blending = blendT < 1f;
            float currentSlipWeight = blending
                ? _fromSlipWeight + (_timbreSlipWeight - _fromSlipWeight) * blendT
                : _timbreSlipWeight;
            float currentCarrierSidebandWeight = blending
                ? _fromCarrierSidebandWeight + (_timbreCarrierSidebandWeight - _fromCarrierSidebandWeight) * blendT
                : _timbreCarrierSidebandWeight;
            float currentCarrierNoiseWeight = blending
                ? _fromCarrierNoiseWeight + (_timbreCarrierNoiseWeight - _fromCarrierNoiseWeight) * blendT
                : _timbreCarrierNoiseWeight;
            float currentTextureScale = blending
                ? _fromTextureScale + (_timbreTextureScale - _fromTextureScale) * blendT
                : _timbreTextureScale;
            float currentModeGainTarget = _driving
                ? (blending ? _fromDriveGain + (_timbreDriveGain - _fromDriveGain) * blendT : _timbreDriveGain)
                : _regenerating
                    ? (blending ? _fromRegenGain + (_timbreRegenGain - _fromRegenGain) * blendT : _timbreRegenGain)
                    : (blending ? _fromCoastGain + (_timbreCoastGain - _fromCoastGain) * blendT : _timbreCoastGain);
            // Electromagnetic force-wave family level relative to the switching carrier band. Reference
            // program maps lower it so the carrier dominates; legacy maps inherit 1.0 (bit-identical).
            float currentOrderFamilyGain = blending
                ? _fromOrderFamilyGain + (_timbreOrderFamilyGain - _fromOrderFamilyGain) * blendT
                : _timbreOrderFamilyGain;

            // ---- smoothing (sampledomain one-pole, all targets are sanitized) ----
            _electricalHz += (_targetElectricalHz - _electricalHz) * _electricalCoeff;
            _load += (_targetLoad - _load) * _loadCoeff;
            _slip += (_targetSlipMagnitude - _slip) * _loadCoeff;
            _modeGain += (currentModeGainTarget - _modeGain) * _gainCoeff;
            _enableGain += ((_enabled ? 1f : 0f) - _enableGain) * _enableCoeff;
            _humEnvelope += (_targetHum - _humEnvelope) * _humCoeff;
            _textureGainSmoothed += (_targetTextureGain - _textureGainSmoothed) * _loadCoeff;
            if (!float.IsFinite(_electricalHz)) _electricalHz = _targetElectricalHz;
            if (!float.IsFinite(_load)) _load = _targetLoad;
            if (!float.IsFinite(_slip)) _slip = _targetSlipMagnitude;
            if (!float.IsFinite(_modeGain)) _modeGain = currentModeGainTarget;
            if (!float.IsFinite(_enableGain)) _enableGain = _enabled ? 1f : 0f;
            if (!float.IsFinite(_humEnvelope)) _humEnvelope = _targetHum;
            if (!float.IsFinite(_textureGainSmoothed)) _textureGainSmoothed = _targetTextureGain;
            if (_enableGain < EnableSilenceThreshold) {
                _enableGain = 0f;
            }

            // ---- reference pattern banks: crossfade on pattern change, smooth fold-beta target ----
            float patternBlendT = 1f;
            if (_patternBankBlendActive) {
                _patternBankBlend += _patternBankBlendStep;
                if (_patternBankBlend >= 1f) {
                    _patternBankBlend = 1f;
                    _patternBankBlendActive = false;
                    Array.Copy(_patternTargetOrders, _patternOrders, PatternHarmonicSlots);
                    Array.Copy(_patternTargetWeights, _patternWeights, PatternHarmonicSlots);
                }
                patternBlendT = SmoothStep01(_patternBankBlend);
            } else if (_patternFamilyActive) {
                // Fold beta / harmonic capability changes per control block: smooth each slot toward
                // the new target so the spectrum morphs continuously instead of switching an EQ.
                for (int i = 0; i < PatternHarmonicSlots; i++) {
                    _patternWeights[i] += (_patternTargetWeights[i] - _patternWeights[i])
                                          * _patternWeightCoefficient;
                }
            }
            _orderFamilyBlendSmoothed += (_orderFamilyBlendTarget - _orderFamilyBlendSmoothed)
                                         * _orderFamilyBlendCoefficient;
            if (!float.IsFinite(_orderFamilyBlendSmoothed)) {
                _orderFamilyBlendSmoothed = _orderFamilyBlendTarget;
            }

            // ---- bounded shared-phase anchor correction (never a Reset / never a phase jump) ----
            if (_patternPhaseAnchored && _patternPhaseErrorRad != 0f) {
                float correction = _patternPhaseErrorRad * _phaseAnchorCoefficient;
                if (correction > PhaseAnchorMaxCorrectionRad) {
                    correction = PhaseAnchorMaxCorrectionRad;
                } else if (correction < -PhaseAnchorMaxCorrectionRad) {
                    correction = -PhaseAnchorMaxCorrectionRad;
                }
                if (correction != 0f) {
                    if (MathF.Abs(correction) <= PhaseAnchorCorrectionEpsilon) {
                        // Alignment is close enough: snap the residual error away instead of counting a
                        // perpetual sub-threshold correction every sample.
                        _patternPhaseErrorRad = 0f;
                    } else {
                        _phaseElectrical += correction;
                        if (_phaseElectrical >= TwoPi || _phaseElectrical < 0.0) {
                            _phaseElectrical %= TwoPi;
                            if (_phaseElectrical < 0.0) {
                                _phaseElectrical += TwoPi;
                            }
                        }
                        _patternPhaseErrorRad -= correction;
                        _phaseAnchorCorrections++;
                    }
                }
            }

            // ---- carrier slew / intentional step (program B 500 → 175 Hz must stay visible) ----
            if (_carrierStepRequested) {
                if (MathF.Abs(_targetCarrierHz - _carrierHz) > 0.5f) {
                    _carrierHz = _targetCarrierHz;
                    _carrierStepAppliedCount++;
                }
            } else if (slew <= 0f) {
                _carrierHz = _targetCarrierHz;
            } else {
                float delta = _targetCarrierHz - _carrierHz;
                if (delta > slew) {
                    _carrierHz += slew;
                } else if (delta < -slew) {
                    _carrierHz -= slew;
                } else {
                    _carrierHz = _targetCarrierHz;
                }
            }
            _carrierHz = Math.Clamp(_carrierHz, 0f, nyquistGuard);

            float electricalHz = Math.Clamp(_electricalHz, 0f, nyquistGuard);
            float speedEnvelope = SmoothStep01(electricalHz / SpeedEnvelopeHz);
            float excitation = Math.Clamp(_fluxFactor * _voltageFactor, 0.3f, 1.8f);

            float amp = MasterGain * _modeGain * excitation;
            float orderAmp = amp * (1f + (_driving ? _driveOrderBoost * _load : 0f))
                             * currentOrderFamilyGain;
            // Reference pattern family (six-step / corner-fold): fundamental + measured harmonics.
            // It replaces the legacy carrier order family inside these modes but still follows load,
            // flux and the stage-map gains; no fake carrier is added.
            float patternAmp = amp * (0.60f + 0.40f * _load);
            float sidebandBoost = _regenerating ? _regenSidebandBoost : 1f;
            float slipWeightPerOrder = _slipOrder.Length > 0 ? currentSlipWeight / _slipOrder.Length : 0f;
            float sideAmp = amp * slipWeightPerOrder * sidebandBoost * (0.55f + 0.45f * _load);
            float carrierGate = SmoothStep01(_carrierHz / CarrierGateHz);
            float carrierMod = carrierGate * (0.40f + 0.60f * _load);
            float carrierAmp = amp * currentCarrierSidebandWeight * sidebandBoost * carrierMod;
            float carrierNoiseAmp = amp * currentCarrierNoiseWeight * sidebandBoost * carrierMod;
            float noiseBandGate = Math.Clamp(
                (nyquistGuard - _carrierHz) / _carrierNoiseBwHz, 0f, 1f);
            float textureAmp = MasterGain * _textureGain * currentTextureScale * _textureNormalization
                               * (0.5f + 0.5f * _textureGainSmoothed);

            // ---- phase increments (modulo 2π, double accumulators) ----
            AdvancePhase(ref _phaseElectrical, electricalHz, nyquistGuard);
            float phaseE = (float)_phaseElectrical;
            float phaseC;
            // Strict synchronous PWM: the carrier phase is derived from the same electrical phase
            // (φ_c = q·φ_e) with smooth capture on entry and continuous tracking into _phaseCarrier
            // so entering/leaving synchronous mode never jumps carrier phase.
            bool syncCarrierLocked = _patternSyncLocked && _patternSyncPulseNumber > 0
                                     && electricalHz * _patternSyncPulseNumber < nyquistGuard;
            if (syncCarrierLocked) {
                double lockedTarget = WrapPositiveDouble(_phaseElectrical * _patternSyncPulseNumber);
                if (!_wasSyncCarrierLocked && _legacyHasRendered) {
                    _syncCarrierPhaseOffset = WrapSignedDouble(_phaseCarrier - lockedTarget);
                }
                _syncCarrierPhaseOffset *= _syncCarrierLockDecay;
                if (Math.Abs(_syncCarrierPhaseOffset) < 1e-6) {
                    _syncCarrierPhaseOffset = 0.0;
                }
                _phaseCarrier = WrapPositiveDouble(lockedTarget + _syncCarrierPhaseOffset);
                phaseC = (float)_phaseCarrier;
            } else {
                _syncCarrierPhaseOffset = 0.0;
                AdvancePhase(ref _phaseCarrier, _carrierHz, nyquistGuard);
                phaseC = (float)_phaseCarrier;
            }
            _wasSyncCarrierLocked = syncCarrierLocked;
            _legacyHasRendered = true;
            float slipPlusHz = Math.Clamp(electricalHz * (1f + _slip), 0f, nyquistGuard);
            float slipMinusHz = Math.Clamp(electricalHz * (1f - _slip), 0f, nyquistGuard);
            AdvancePhase(ref _phaseSlipPlus, slipPlusHz, nyquistGuard);
            AdvancePhase(ref _phaseSlipMinus, slipMinusHz, nyquistGuard);
            AdvancePhase(ref _phaseHum, _humHz, nyquistGuard);

            float phaseSP = (float)_phaseSlipPlus;
            float phaseSM = (float)_phaseSlipMinus;
            float phaseHum = (float)_phaseHum;

            // ---- electromagnetic order family (per channel, fixed stereo offsets) ----
            float orderSumL = 0f;
            float orderSumR = 0f;
            for (int i = 0; i < _order.Length; i++) {
                float frequency = electricalHz * _order[i];
                if (frequency >= nyquistGuard || frequency <= 0f) {
                    continue;
                }
                float weight = blending
                    ? _fromOrderWeights[i] + (_timbreOrderWeights[i] - _fromOrderWeights[i]) * blendT
                    : _timbreOrderWeights[i];
                if (weight == 0f) {
                    continue;
                }
                // Phase continuity: every order is an integer multiple of the same electrical phase.
                float radians = phaseE * _order[i];
                orderSumL += weight * MathF.Sin(radians);
                orderSumR += weight * MathF.Sin(radians + _orderStereoOffset[i]);
            }
            // The legacy carrier order family fades out while a reference pattern family is active
            // (and back in when leaving it), so pattern/stage switches never step the output level.
            orderSumL *= _orderFamilyBlendSmoothed;
            orderSumR *= _orderFamilyBlendSmoothed;

            // ---- reference pattern harmonic family (six-step / corner-fold) ----
            // The pattern's own measured harmonic family (relative to the fundamental) is rendered from
            // the shared/native electrical phase; a pattern change crossfades the two banks sample-wise.
            float patternSumL = 0f;
            float patternSumR = 0f;
            if (_patternFamilyActive || _patternBankBlendActive) {
                if (_patternBankBlendActive) {
                    float fromGain = 1f - patternBlendT;
                    for (int i = 0; i < PatternHarmonicSlots; i++) {
                        AccumulatePatternHarmonic(
                            _patternFromOrders[i], _patternFromWeights[i] * fromGain,
                            _patternFromPhases[i], i, phaseE, electricalHz, nyquistGuard,
                            ref patternSumL, ref patternSumR);
                    }
                    for (int i = 0; i < PatternHarmonicSlots; i++) {
                        AccumulatePatternHarmonic(
                            _patternTargetOrders[i], _patternTargetWeights[i] * patternBlendT,
                            _patternTargetPhases[i], i, phaseE, electricalHz, nyquistGuard,
                            ref patternSumL, ref patternSumR);
                    }
                } else {
                    for (int i = 0; i < PatternHarmonicSlots; i++) {
                        AccumulatePatternHarmonic(
                            _patternOrders[i], _patternWeights[i], _patternPhases[i], i,
                            phaseE, electricalHz, nyquistGuard, ref patternSumL, ref patternSumR);
                    }
                }
            }

            // Speaker/motor acoustic rolloff: a raw switched waveform has many high odd harmonics;
            // a gentle low-pass removes the piercing edge while keeping the f_e + 5/7 character.
            _patternLowPassL += _patternLowPassCoeff * (patternSumL - _patternLowPassL);
            _patternLowPassR += _patternLowPassCoeff * (patternSumR - _patternLowPassR);
            patternSumL = _patternLowPassL;
            patternSumR = _patternLowPassR;

            // ---- slip sidebands (f_e × (1 ± |slip|)), only when a slip is present ----
            float slipSumL = 0f;
            float slipSumR = 0f;
            if (_slip > 1e-5f) {
                for (int i = 0; i < _slipOrder.Length; i++) {
                    int order = _slipOrder[i];
                    if (slipPlusHz * order < nyquistGuard) {
                        float radians = phaseSP * order;
                        slipSumL += MathF.Sin(radians);
                        slipSumR += MathF.Sin(radians + _slipStereoOffset[i]);
                    }
                    if (slipMinusHz * order < nyquistGuard) {
                        float radians = phaseSM * order;
                        slipSumL += MathF.Sin(radians);
                        slipSumR += MathF.Sin(radians + _slipStereoOffset[i]);
                    }
                }
            }

            // ---- carrier band: discrete f_c ± k·f_e and 2·f_c ± f_e sidebands (anti-aliased) ----
            // Balanced three-phase sideband weighting: suppresses harsh >100% AM tremolo on f_c
            // while emphasizing the characteristic f_c ± 2·f_e and 2·f_c ± f_e switching families.
            float carrierSumL = 0f;
            float carrierSumR = 0f;
            if (carrierAmp > 0f) {
                carrierSumL += 0.48f * MathF.Sin(phaseC);
                carrierSumR += 0.48f * MathF.Sin(phaseC + 0.09f);
                if (_carrierHz + electricalHz < nyquistGuard) {
                    carrierSumL += 0.16f * MathF.Sin(phaseC + phaseE);
                    carrierSumR += 0.16f * MathF.Sin(phaseC + phaseE + 0.09f);
                }
                if (_carrierHz - electricalHz > 0f && _carrierHz - electricalHz < nyquistGuard) {
                    carrierSumL += 0.16f * MathF.Sin(phaseC - phaseE);
                    carrierSumR += 0.16f * MathF.Sin(phaseC - phaseE + 0.09f);
                }
                if (_carrierHz + 2f * electricalHz < nyquistGuard) {
                    carrierSumL += 0.32f * MathF.Sin(phaseC + 2f * phaseE);
                    carrierSumR += 0.32f * MathF.Sin(phaseC + 2f * phaseE + 0.09f);
                }
                if (_carrierHz - 2f * electricalHz > 0f && _carrierHz - 2f * electricalHz < nyquistGuard) {
                    carrierSumL += 0.32f * MathF.Sin(phaseC - 2f * phaseE);
                    carrierSumR += 0.32f * MathF.Sin(phaseC - 2f * phaseE + 0.09f);
                }
                float doubleCarrierHz = 2f * _carrierHz;
                if (doubleCarrierHz + electricalHz < nyquistGuard) {
                    float twoC = 2f * phaseC;
                    carrierSumL += 0.16f * MathF.Sin(twoC + phaseE);
                    carrierSumR += 0.16f * MathF.Sin(twoC + phaseE + 0.09f);
                }
                if (doubleCarrierHz - electricalHz > 0f && doubleCarrierHz - electricalHz < nyquistGuard) {
                    float twoC = 2f * phaseC;
                    carrierSumL += 0.16f * MathF.Sin(twoC - phaseE);
                    carrierSumR += 0.16f * MathF.Sin(twoC - phaseE + 0.09f);
                }
            }

            // ---- band-limited noise around f_c: low-passed noise × sin(φ_c) ----
            float carrierNoiseL = 0f;
            float carrierNoiseR = 0f;
            float carrierNoiseAmpEffective = carrierNoiseAmp * noiseBandGate;
            if (carrierNoiseAmpEffective > 0f) {
                float noiseL = NextNoise(ref _carrierNoiseStateL);
                float noiseR = NextNoise(ref _carrierNoiseStateR);
                _carrierNoiseLowPassL += _carrierNoiseCoeff * (noiseL - _carrierNoiseLowPassL);
                _carrierNoiseLowPassR += _carrierNoiseCoeff * (noiseR - _carrierNoiseLowPassR);
                carrierNoiseL = _carrierNoiseLowPassL * _carrierNoiseNormalization * MathF.Sin(phaseC);
                carrierNoiseR = _carrierNoiseLowPassR * _carrierNoiseNormalization * MathF.Sin(phaseC + 0.11f);
            }

            // ---- structural resonances: each biquad band-pass is driven by its configured DriveOrder ----
            float resonanceSumL = 0f;
            float resonanceSumR = 0f;
            for (int i = 0; i < _resonanceCoefficients.Length; i++) {
                if (!_resonanceUsable[i]) {
                    continue;
                }
                float gain = blending
                    ? _fromResonanceGain[i] + (_timbreResonanceGain[i] - _fromResonanceGain[i]) * blendT
                    : _timbreResonanceGain[i];
                if (gain <= 0f) {
                    continue;
                }
                int driveOrder = _resonanceDriveOrder[i];
                float driveL = patternSumL;
                float driveR = patternSumR;
                if (_orderFamilyBlendSmoothed > 0f
                    && electricalHz > 0f
                    && electricalHz * driveOrder < nyquistGuard) {
                    float radians = phaseE * driveOrder;
                    driveL += _orderFamilyBlendSmoothed * MathF.Sin(radians);
                    driveR += _orderFamilyBlendSmoothed * MathF.Sin(radians + 0.05f * (i + 1));
                }
                resonanceSumL += gain * Biquad.Process(
                    in _resonanceCoefficients[i], ref _resonanceStateL[i], driveL);
                resonanceSumR += gain * Biquad.Process(
                    in _resonanceCoefficients[i], ref _resonanceStateR[i], driveR);
            }

            // ---- broadband texture (low-passed seeded noise) ----
            float textureL = 0f;
            float textureR = 0f;
            if (textureAmp > 0f) {
                float noiseL = NextNoise(ref _textureStateL);
                float noiseR = NextNoise(ref _textureStateR);
                _textureLowPassL += _textureCoeff * (noiseL - _textureLowPassL);
                _textureLowPassR += _textureCoeff * (noiseR - _textureLowPassR);
                textureL = _textureLowPassL * _textureNormalization;
                textureR = _textureLowPassR * _textureNormalization;
            }

            float hum = _humGain * _humEnvelope * MathF.Sin(phaseHum);

            float tonalRawL = orderAmp * orderSumL
                              + patternAmp * patternSumL
                              + sideAmp * slipSumL
                              + carrierAmp * carrierSumL
                              + carrierNoiseAmpEffective * carrierNoiseL
                              + resonanceSumL * orderAmp
                              + textureAmp * textureL;
            float tonalRawR = orderAmp * orderSumR
                              + patternAmp * patternSumR
                              + sideAmp * slipSumR
                              + carrierAmp * carrierSumR
                              + carrierNoiseAmpEffective * carrierNoiseR
                              + resonanceSumR * orderAmp
                              + textureAmp * textureR;

            // Gentle high-frequency warmth rolloff (6.5 kHz) placed before the enable gate so
            // disabling still reaches exact bit-zero silence.
            _outputWarmthL += _outputWarmthCoeff * (tonalRawL - _outputWarmthL);
            _outputWarmthR += _outputWarmthCoeff * (tonalRawR - _outputWarmthR);
            float tonalL = _outputWarmthL;
            float tonalR = _outputWarmthR;

            float declick = AdvanceDeclick();
            float enable = _enableGain;
            interleavedStereo[frame * 2] = SoftLimit((speedEnvelope * tonalL + hum) * enable * declick);
            interleavedStereo[frame * 2 + 1] = SoftLimit((speedEnvelope * tonalR + hum) * enable * declick);
            _legacyAudioTime += _invSampleRate;
        }
    }

    /// <summary>VA1-VA4 force-response output: fixed structural modes, no legacy voltage/order mix.</summary>
    private void RenderForceResponse(Span<float> interleavedStereo, int frames) {
        _forceModel.Render(interleavedStereo);
        float targetModeGain = _driving
            ? _timbreDriveGain
            : _regenerating
                ? _timbreRegenGain
                : _timbreCoastGain;
        for (int frame = 0; frame < frames; frame++) {
            // Keep the same carrier/map diagnostics and transitions as the legacy path even though
            // the acoustic source is the field/force chain. The force model has no triangular carrier,
            // but the physical authority still reports the stage's carrier for HUD/tests and for the
            // next block's gain/envelope bookkeeping.
            if (_crossfadeActive) {
                _mapBlend += _crossfadeStep;
                if (_mapBlend >= 1f) {
                    _mapBlend = 1f;
                    _crossfadeActive = false;
                }
            }
            if (_carrierStepRequested) {
                if (_carrierHz != _targetCarrierHz) {
                    _carrierHz = _targetCarrierHz;
                    _carrierStepAppliedCount++;
                }
            } else if (_carrierHz < _targetCarrierHz) {
                _carrierHz = MathF.Min(_targetCarrierHz, _carrierHz + _slewPerSample);
            } else if (_carrierHz > _targetCarrierHz) {
                _carrierHz = MathF.Max(_targetCarrierHz, _carrierHz - _slewPerSample);
            }

            float declick = AdvanceDeclick();

            _enableGain += ((_enabled ? 1f : 0f) - _enableGain) * _enableCoeff;
            if (_enableGain < EnableSilenceThreshold) {
                _enableGain = 0f;
            }
            _modeGain += (targetModeGain - _modeGain) * _gainCoeff;
            float gain = _enableGain * _modeGain * declick;
            interleavedStereo[frame * 2] = SoftLimit(interleavedStereo[frame * 2] * gain);
            interleavedStereo[frame * 2 + 1] = SoftLimit(interleavedStereo[frame * 2 + 1] * gain);
        }
    }

    /// <summary>Video-reference PWM output: line-to-line switching waveform + optional actuator layer.</summary>
    private void RenderPwm(Span<float> interleavedStereo, int frames) {
        _pwm.Render(interleavedStereo);
        float targetModeGain = _driving
            ? _timbreDriveGain
            : _regenerating
                ? _timbreRegenGain
                : _timbreCoastGain;
        for (int frame = 0; frame < frames; frame++) {
            if (_crossfadeActive) {
                _mapBlend += _crossfadeStep;
                if (_mapBlend >= 1f) {
                    _mapBlend = 1f;
                    _crossfadeActive = false;
                }
            }
            if (_carrierStepRequested) {
                if (_carrierHz != _targetCarrierHz) {
                    _carrierHz = _targetCarrierHz;
                    _carrierStepAppliedCount++;
                }
            } else if (_carrierHz < _targetCarrierHz) {
                _carrierHz = MathF.Min(_targetCarrierHz, _carrierHz + _slewPerSample);
            } else if (_carrierHz > _targetCarrierHz) {
                _carrierHz = MathF.Max(_targetCarrierHz, _carrierHz - _slewPerSample);
            }

            float declick = AdvanceDeclick();

            _enableGain += ((_enabled ? 1f : 0f) - _enableGain) * _enableCoeff;
            if (_enableGain < EnableSilenceThreshold) {
                _enableGain = 0f;
            }
            _modeGain += (targetModeGain - _modeGain) * _gainCoeff;
            float gain = _enableGain * _modeGain * declick;
            interleavedStereo[frame * 2] = SoftLimit(interleavedStereo[frame * 2] * gain);
            interleavedStereo[frame * 2 + 1] = SoftLimit(interleavedStereo[frame * 2 + 1] * gain);
        }
    }

    /// <summary>
    /// Smooth C1-continuous raised-cosine soft dip (1.0 -> 0.88 -> 1.0) on stage/map transitions.
    /// Never steps discontinuously to 0.
    /// </summary>
    private float AdvanceDeclick() {
        if (_patternSwitchDeclickSamples <= 0) {
            return 1f;
        }
        _patternSwitchDeclickSamples--;
        float progress = 1f - _patternSwitchDeclickSamples /
            (float)Math.Max(1, _patternSwitchDeclickTotal);
        float dip = 0.5f * (1f - MathF.Cos(TwoPiFloat * Math.Clamp(progress, 0f, 1f)));
        return 1f - 0.12f * dip;
    }

    /// <summary>
    /// 清空相位/滤波器/噪声状态（重生、传送、恢复播放时用）。相位归零、谐振状态与噪声种子复位；
    /// 载波/电气频率/负载/Enable/嗡鸣包络<b>吸附到当前控制目标</b>（避免重生后载波从 0 扫到工作点）。
    /// </summary>
    public void Reset() {
        _forceModel.Reset();
        _pwm.Reset();
        _forceResponseActive = false;
        _acousticBackend = _profile.AcousticModel;
        _phaseElectrical = 0.0;
        _phaseCarrier = 0.0;
        _phaseSlipPlus = 0.0;
        _phaseSlipMinus = 0.0;
        _phaseHum = 0.0;

        _textureStateL = TextureSeedL;
        _textureStateR = TextureSeedR;
        _carrierNoiseStateL = CarrierNoiseSeedL;
        _carrierNoiseStateR = CarrierNoiseSeedR;
        _textureLowPassL = 0f;
        _textureLowPassR = 0f;
        _carrierNoiseLowPassL = 0f;
        _carrierNoiseLowPassR = 0f;
        _outputWarmthL = 0f;
        _outputWarmthR = 0f;
        _wasSyncCarrierLocked = false;
        _syncCarrierPhaseOffset = 0.0;
        _legacyHasRendered = false;
        _legacyAudioTime = 0.0;
        _legacyLastControlTime = -1.0;
        _legacyClockInitialized = false;
        _patternSwitchDeclickSamples = 0;

        Array.Clear(_resonanceStateL);
        Array.Clear(_resonanceStateR);

        _electricalHz = _targetElectricalHz;
        _load = _targetLoad;
        _slip = _targetSlipMagnitude;
        _carrierHz = _targetCarrierHz;
        _modeGain = _driving ? _timbreDriveGain : _regenerating ? _timbreRegenGain : _timbreCoastGain;
        _enableGain = _enabled ? 1f : 0f;
        _humEnvelope = _targetHum;
        _textureGainSmoothed = _targetTextureGain;

        // Snap an in-flight timbre crossfade to its target: a respawn/seek must not replay a timbre
        // sweep, and Reset is never used for ordinary stage changes (those crossfade continuously).
        if (_crossfadeActive) {
            Array.Copy(_timbreOrderWeights, _fromOrderWeights, _fromOrderWeights.Length);
            Array.Copy(_timbreResonanceGain, _fromResonanceGain, _fromResonanceGain.Length);
            _fromSlipWeight = _timbreSlipWeight;
            _fromCarrierSidebandWeight = _timbreCarrierSidebandWeight;
            _fromCarrierNoiseWeight = _timbreCarrierNoiseWeight;
            _fromTextureScale = _timbreTextureScale;
            _fromDriveGain = _timbreDriveGain;
            _fromCoastGain = _timbreCoastGain;
            _fromRegenGain = _timbreRegenGain;
            _fromOrderFamilyGain = _timbreOrderFamilyGain;
            _crossfadeActive = false;
            _mapBlend = _targetTimbre.Id != null ? 1f : 0f;
        }

        // Pattern state is snapped to the already-selected target: a respawn/seek must not replay a
        // pattern-bank sweep or a phase-anchor capture. Ordinary stage changes never call Reset.
        _patternPhaseErrorRad = 0f;
        _orderFamilyBlendSmoothed = _orderFamilyBlendTarget;
        Array.Copy(_patternTargetOrders, _patternOrders, PatternHarmonicSlots);
        Array.Copy(_patternTargetWeights, _patternWeights, PatternHarmonicSlots);
        Array.Copy(_patternTargetPhases, _patternPhases, PatternHarmonicSlots);
        _patternBankBlendActive = false;
        _patternBankBlend = _bankPattern != null && _patternFamilyActive ? 1f : 0f;
        _patternBankBlendStep = 1f;
        _carrierStepRequested = false;

        _carrierBandInitialized = false;
        RecomputeCarrierBand(force: true);
    }

    // ---------------------------------------------------------------------------------------------
    // Carrier mode / hysteresis state machine
    // ---------------------------------------------------------------------------------------------

    private void UpdateCarrierTarget(in MotorSynthControl control) {
        // Six-step / corner-fold have no triangular carrier. They must sound from the pattern family
        // without a carrier and must never fall back to the configured 4000 Hz audition value — this
        // holds even for an audition fixture that passes a pattern without physical authority.
        if (_patternFamilyActive
            || _modulationKind is ModulationKind.SixStep or ModulationKind.CornerFold
            || control.Modulation is MotorModulationMode.SixStep or MotorModulationMode.CornerFold) {
            _targetCarrierHz = 0f;
            return;
        }

        // Physical authority wins: with an authoritative modulation state the audio layer must NOT run
        // the legacy profile fallback. A missing/absent carrier is reported as 0 Hz (legal no-modulation
        // program stage) instead of the configured 4000 Hz audition fallback.
        if (control.StateAuthority) {
            if (!control.CarrierAvailable) {
                _targetCarrierHz = 0f;
                return;
            }
            float authoritativeCarrier = FiniteOr(control.CarrierFrequencyHz, 0f);
            _targetCarrierHz = Math.Clamp(authoritativeCarrier, 0f, 0.45f * _sampleRate);
            return;
        }

        RecomputeCarrierBand(force: false);

        float profileCarrier;
        switch (_profileCarrierMode) {
            case VvvfCarrierMode.Synchronous:
                profileCarrier = _syncPulseRatio * MathF.Max(_targetElectricalHz, 0.5f);
                break;
            case VvvfCarrierMode.Segmented:
                profileCarrier = _segmentCount > 0 ? _segmentCarrierHz[_carrierBandIndex] : _fixedCarrierHz;
                break;
            default:
                profileCarrier = _fixedCarrierHz;
                break;
        }

        float commandedCarrier = FiniteOr(control.CarrierFrequencyHz, 0f);
        float target;
        switch (control.Modulation) {
            case MotorModulationMode.FixedCarrier:
                target = commandedCarrier > 0f ? commandedCarrier : _fixedCarrierHz;
                break;
            case MotorModulationMode.SynchronousPwm:
                target = commandedCarrier > 0f
                    ? commandedCarrier
                    : _syncPulseRatio * MathF.Max(_targetElectricalHz, 0.5f);
                break;
            case MotorModulationMode.SegmentedCarrier:
                target = commandedCarrier > 0f
                    ? commandedCarrier
                    : (_segmentCount > 0 ? _segmentCarrierHz[_carrierBandIndex] : _fixedCarrierHz);
                break;
            default:
                // No modulation model published: fall back to the configured profile mode.
                target = profileCarrier;
                break;
        }

        _targetCarrierHz = Math.Clamp(target, 0f, 0.45f * _sampleRate);
    }

    /// <summary>
    /// 分段载波频段状态机（自身带滞回）：向上越过「当前段上界 + hysteresis」才升段，
    /// 向下越过「下一段上界 - hysteresis」才降段；边界附近的小幅 f_e 振荡不会换段。
    /// </summary>
    private void RecomputeCarrierBand(bool force) {
        if (_segmentCount <= 0) {
            _carrierBandIndex = 0;
            _carrierBandInitialized = true;
            return;
        }

        if (force || !_carrierBandInitialized) {
            _carrierBandIndex = 0;
            while (_carrierBandIndex < _segmentCount - 1
                   && _targetElectricalHz > _segmentMaxElectricalHz[_carrierBandIndex]) {
                _carrierBandIndex++;
            }
            _carrierBandInitialized = true;
            return;
        }

        while (_carrierBandIndex < _segmentCount - 1
               && _targetElectricalHz > _segmentMaxElectricalHz[_carrierBandIndex] + _hysteresisHz) {
            _carrierBandIndex++;
        }
        while (_carrierBandIndex > 0
               && _targetElectricalHz < _segmentMaxElectricalHz[_carrierBandIndex - 1] - _hysteresisHz) {
            _carrierBandIndex--;
        }
    }

    // ---------------------------------------------------------------------------------------------
    // Stage acoustic maps: compile-once timbre banks + sample-domain crossfade
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Order union for the timbre bank: the common profile orders first (so the legacy layout and
    /// sample values are preserved), then any map-only orders appended in ascending order.
    /// </summary>
    private static int[] BuildOrderUnion(
        VvvfHarmonicSettings harmonics,
        IReadOnlyDictionary<string, VvvfAcousticMapSettings> maps,
        out int commonCount) {
        commonCount = harmonics.ElectromagneticOrders.Count;
        var union = new List<int>(commonCount + 8);
        for (int i = 0; i < commonCount; i++) {
            union.Add(Math.Clamp(harmonics.ElectromagneticOrders[i], 1, 64));
        }

        var extras = new List<int>(8);
        foreach (VvvfAcousticMapSettings map in maps.Values) {
            foreach (int order in map.ElectromagneticOrders) {
                int clamped = Math.Clamp(order, 1, 64);
                if (!union.Contains(clamped) && !extras.Contains(clamped)) {
                    extras.Add(clamped);
                }
            }
        }
        extras.Sort();
        union.AddRange(extras);
        return union.ToArray();
    }

    /// <summary>
    /// Compile one <c>stage_maps</c> entry into a flat, union-indexed timbre bank. Every optional field
    /// inherits the common profile value when unset (negative sentinel / empty list); values are
    /// re-clamped defensively even though the parser already validated them.
    /// </summary>
    private CompiledAcousticMap CompileAcousticMap(
        VvvfAcousticMapSettings map,
        Dictionary<int, int> orderIndex) {
        var compiled = new CompiledAcousticMap { Id = map.Id };

        bool hasOrders = map.ElectromagneticOrders.Count > 0
                         && map.Weights.Count == map.ElectromagneticOrders.Count;
        if (hasOrders) {
            var weights = new float[_order.Length];
            float sum = 0f;
            for (int i = 0; i < map.ElectromagneticOrders.Count; i++) {
                int order = Math.Clamp(map.ElectromagneticOrders[i], 1, 64);
                if (!orderIndex.TryGetValue(order, out int index)) {
                    continue;
                }
                float weight = float.IsFinite(map.Weights[i]) ? MathF.Max(map.Weights[i], 0f) : 0f;
                weights[index] += weight;
                sum += weight;
            }
            if (sum > 1e-6f) {
                for (int i = 0; i < weights.Length; i++) {
                    weights[i] /= sum;
                }
            } else {
                Array.Copy(_commonOrderWeights, weights, weights.Length);
            }
            compiled.OrderWeights = weights;
        } else {
            compiled.OrderWeights = (float[])_commonOrderWeights.Clone();
        }

        compiled.SlipSidebandWeight = ResolveTimbreValue(
            map.SlipSidebandWeight, _commonTimbre.SlipSidebandWeight);
        compiled.CarrierSidebandWeight = ResolveTimbreValue(
            map.CarrierSidebandWeight, _commonTimbre.CarrierSidebandWeight);
        compiled.CarrierNoiseWeight = ResolveTimbreValue(
            map.CarrierNoiseWeight, _commonTimbre.CarrierNoiseWeight);
        compiled.TextureGain = float.IsFinite(map.TextureGain) && map.TextureGain >= 0f
            ? Math.Clamp(map.TextureGain, 0f, 1f)
            : 1f;
        compiled.DriveGain = ResolveTimbreValue(map.DriveGain, _commonTimbre.DriveGain);
        compiled.CoastGain = ResolveTimbreValue(map.CoastGain, _commonTimbre.CoastGain);
        compiled.RegenGain = ResolveTimbreValue(map.RegenGain, _commonTimbre.RegenGain);
        compiled.OrderFamilyGain = float.IsFinite(map.OrderFamilyGain) && map.OrderFamilyGain >= 0f
            ? Math.Clamp(map.OrderFamilyGain, 0f, 1f)
            : 1f;

        if (map.ResonanceGains.Count == _commonResonanceGain.Length && map.ResonanceGains.Count > 0) {
            compiled.ResonanceGains = new float[map.ResonanceGains.Count];
            for (int i = 0; i < map.ResonanceGains.Count; i++) {
                float gain = map.ResonanceGains[i];
                compiled.ResonanceGains[i] = float.IsFinite(gain) && gain >= 0f
                    ? Math.Clamp(gain, 0f, 2f)
                    : _commonResonanceGain[i];
            }
        } else {
            compiled.ResonanceGains = (float[])_commonResonanceGain.Clone();
        }

        compiled.TransitionSeconds = map.HasTransitionSeconds && float.IsFinite(map.TransitionSeconds)
            ? Math.Clamp(map.TransitionSeconds, 0f, 1f)
            : -1f;
        return compiled;
    }

    private static float ResolveTimbreValue(float configured, float common) =>
        float.IsFinite(configured) && configured >= 0f ? Math.Clamp(configured, 0f, 4f) : common;

    /// <summary>Copy a compiled bank into a mutable timbre array pair (no allocation).</summary>
    private static void CopyTimbre(
        CompiledAcousticMap timbre,
        float[] orderWeights,
        float[] resonanceGains) {
        Array.Copy(timbre.OrderWeights, orderWeights, orderWeights.Length);
        Array.Copy(timbre.ResonanceGains, resonanceGains, resonanceGains.Length);
    }

    /// <summary>
    /// Select the timbre bank for <paramref name="acousticMapId"/>. The id is only ever mapped to a
    /// timbre; it never selects a physical stage, and a missing map falls back to the common timbre with
    /// a one-time diagnostic instead of throwing (sound must never fail the drive).
    /// </summary>
    private void ApplyAcousticMap(string? acousticMapId) {
        string? requested = SanitizeAcousticMapId(acousticMapId);
        if (string.Equals(requested, _requestedAcousticMapId, StringComparison.Ordinal)) {
            return;
        }
        _requestedAcousticMapId = requested;
        _acousticMapSwitchCount++;

        CompiledAcousticMap target = _commonTimbre;
        string? appliedId = null;
        if (requested != null) {
            if (_compiledMaps.TryGetValue(requested, out CompiledAcousticMap? map)) {
                target = map;
                appliedId = requested;
            } else {
                _missingStageMap = true;
                _lastMissingAcousticMapId = requested;
            }
        }
        _activeAcousticMapId = appliedId;
        BeginTimbreCrossfade(target);
    }

    /// <summary>
    /// Start (or restart) a sample-domain crossfade from the *currently rendered* timbre to
    /// <paramref name="target"/>. Restarting during an in-flight crossfade snaps the source to the
    /// interpolated values, so timbre changes stay continuous even when stages change back-to-back.
    /// </summary>
    private void BeginTimbreCrossfade(CompiledAcousticMap target) {
        float currentBlend = _crossfadeActive ? SmoothStep01(_mapBlend) : 1f;
        if (currentBlend < 1f) {
            for (int i = 0; i < _fromOrderWeights.Length; i++) {
                _fromOrderWeights[i] += (_timbreOrderWeights[i] - _fromOrderWeights[i]) * currentBlend;
            }
            for (int i = 0; i < _fromResonanceGain.Length; i++) {
                _fromResonanceGain[i] += (_timbreResonanceGain[i] - _fromResonanceGain[i]) * currentBlend;
            }
            _fromSlipWeight += (_timbreSlipWeight - _fromSlipWeight) * currentBlend;
            _fromCarrierSidebandWeight +=
                (_timbreCarrierSidebandWeight - _fromCarrierSidebandWeight) * currentBlend;
            _fromCarrierNoiseWeight +=
                (_timbreCarrierNoiseWeight - _fromCarrierNoiseWeight) * currentBlend;
            _fromTextureScale += (_timbreTextureScale - _fromTextureScale) * currentBlend;
            _fromDriveGain += (_timbreDriveGain - _fromDriveGain) * currentBlend;
            _fromCoastGain += (_timbreCoastGain - _fromCoastGain) * currentBlend;
            _fromRegenGain += (_timbreRegenGain - _fromRegenGain) * currentBlend;
            _fromOrderFamilyGain += (_timbreOrderFamilyGain - _fromOrderFamilyGain) * currentBlend;
        } else {
            Array.Copy(_timbreOrderWeights, _fromOrderWeights, _fromOrderWeights.Length);
            Array.Copy(_timbreResonanceGain, _fromResonanceGain, _fromResonanceGain.Length);
            _fromSlipWeight = _timbreSlipWeight;
            _fromCarrierSidebandWeight = _timbreCarrierSidebandWeight;
            _fromCarrierNoiseWeight = _timbreCarrierNoiseWeight;
            _fromTextureScale = _timbreTextureScale;
            _fromDriveGain = _timbreDriveGain;
            _fromCoastGain = _timbreCoastGain;
            _fromRegenGain = _timbreRegenGain;
            _fromOrderFamilyGain = _timbreOrderFamilyGain;
        }

        CopyTimbre(target, _timbreOrderWeights, _timbreResonanceGain);
        _timbreSlipWeight = target.SlipSidebandWeight;
        _timbreCarrierSidebandWeight = target.CarrierSidebandWeight;
        _timbreCarrierNoiseWeight = target.CarrierNoiseWeight;
        _timbreTextureScale = target.TextureGain;
        _timbreDriveGain = target.DriveGain;
        _timbreCoastGain = target.CoastGain;
        _timbreRegenGain = target.RegenGain;
        _timbreOrderFamilyGain = target.OrderFamilyGain;
        if (!ReferenceEquals(_targetTimbre, target)) {
            TriggerDeclick();
        }
        _targetTimbre = target;

        // Duration priority: map transition_seconds > program-declared audio_transition_seconds > default.
        float duration = target.TransitionSeconds >= 0f
            ? target.TransitionSeconds
            : (_audioTransitionSeconds > 0f
                ? _audioTransitionSeconds
                : DefaultAcousticMapTransitionSeconds);
        if (duration > 0f) {
            _mapBlend = 0f;
            _crossfadeStep = 1f / (duration * _sampleRate);
            _crossfadeActive = true;
        } else {
            _mapBlend = target.Id != null ? 1f : 0f;
            _crossfadeActive = false;
        }
    }

    /// <summary>
    /// Null/empty/hostile map id sanitization: trims without allocating in the common case and treats
    /// over-long ids as "no map" (never throws, never allocates per sample).
    /// </summary>
    private static string? SanitizeAcousticMapId(string? acousticMapId) {
        if (acousticMapId == null || acousticMapId.Length == 0) {
            return null;
        }
        int start = 0;
        int end = acousticMapId.Length;
        while (start < end && char.IsWhiteSpace(acousticMapId[start])) {
            start++;
        }
        while (end > start && char.IsWhiteSpace(acousticMapId[end - 1])) {
            end--;
        }
        if (start == end) {
            return null;
        }
        string trimmed = start == 0 && end == acousticMapId.Length
            ? acousticMapId
            : acousticMapId.Substring(start, end - start);
        return trimmed.Length <= MaxAcousticMapIdLength ? trimmed : null;
    }

    // ---------------------------------------------------------------------------------------------
    // TP4-TP7 reference modulation: pattern selection, phase anchor and pattern harmonic banks
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Consume the reference modulation snapshot of this block: select the pattern family, rebuild the
    /// harmonic target bank (fold beta included), and capture the shared-phase anchor error for bounded
    /// correction. Never allocates and never changes any physical state.
    /// </summary>
    private void UpdatePattern(in MotorSynthControl control) {
        ModulationPattern? pattern = control.Pattern;
        ModulationKind kind = pattern != null
            ? SanitizeModulationKind(pattern.Kind)
            : SanitizeModulationKind(control.ModulationKind);
        bool patternFamily = pattern != null
                             && kind is ModulationKind.SixStep or ModulationKind.CornerFold;
        float fold = 0f;
        if (patternFamily) {
            fold = Math.Clamp(FiniteOr(control.FoldAngleRad, 0f),
                0f, ModulationReference.MaxCornerFoldAngleRad);
            if (!float.IsFinite(fold)) {
                fold = 0f;
            }
        }
        // Pulse number: for synchronous PWM the phase-locked carrier must use the *commanded* ratio q
        // (RequestedPulseRatio / the pattern's nominal pulse number) rather than the measured pulse
        // count, so φ_c = q·φ_e stays exactly the physical average relation.
        int pulse;
        if (pattern == null) {
            pulse = 0;
        } else if (kind == ModulationKind.SynchronousPwm) {
            float requestedRatio = FiniteOr(control.RequestedPulseRatio, 0f);
            if (requestedRatio >= 1f && requestedRatio <= 2000f) {
                pulse = (int)MathF.Round(requestedRatio);
            } else if (pattern.PulseNumberNominal > 0) {
                pulse = pattern.PulseNumberNominal;
            } else {
                pulse = control.PulseNumber > 0 ? Math.Clamp(control.PulseNumber, 1, 2000) : 0;
            }
        } else {
            pulse = control.PulseNumber > 0
                ? Math.Clamp(control.PulseNumber, 0, 2000)
                : Math.Clamp(pattern.PulseNumberNominal, 0, 2000);
        }

        _modulationKind = kind;
        _pattern = pattern;
        _patternFamilyActive = patternFamily;
        _patternFoldAngleRad = fold;
        _patternSyncPulseNumber = kind == ModulationKind.SynchronousPwm && pattern != null ? pulse : 0;
        _patternSyncLocked = _patternSyncPulseNumber > 0;
        _patternPhaseAnchored = control.PhaseAnchored && pattern != null
                                && kind is ModulationKind.SynchronousPwm
                                    or ModulationKind.CornerFold or ModulationKind.SixStep;
        _orderFamilyBlendTarget = patternFamily ? 0f : 1f;
        // Intentional asynchronous carrier steps only (the pattern family has no triangular carrier).
        _carrierStepRequested = control.CarrierStep && !patternFamily;

        if (patternFamily) {
            if (!ReferenceEquals(pattern, _bankPattern)) {
                BeginPatternBankSwitch(pattern, fold);
            } else {
                RebuildPatternBankTarget(pattern, fold);
            }
        } else if (_bankPattern != null) {
            BeginPatternBankSwitch(null, 0f);
        }

        if (_patternPhaseAnchored) {
            float shared = WrapTwoPi(FiniteOr(control.ElectricalPhaseRad, 0f));
            // The physical phase is signed by rotation direction; the audio oscillator is always
            // positive (|f_e|), so compare magnitudes. When a live advancing ControlTimeSeconds is
            // present (real gameplay / clocked simulation), predict the audio oscillator at that
            // exact timestamp instead of dragging the pitch back by the audio buffer latency.
            float sign = _rpm < 0f ? -1f : 1f;
            float controlTime = control.ControlTimeSeconds;
            bool hasPositiveTime = float.IsFinite(controlTime) && controlTime > 0f;
            if (hasPositiveTime) {
                if (!_legacyClockInitialized) {
                    _legacyAudioTime = controlTime;
                    _legacyLastControlTime = controlTime;
                    _legacyClockInitialized = true;
                    _patternPhaseErrorRad = 0f;
                } else {
                    double clockDelta = controlTime - _legacyAudioTime;
                    if (Math.Abs(clockDelta) > 0.25) {
                        _legacyAudioTime = controlTime;
                        _legacyLastControlTime = controlTime;
                        _patternPhaseErrorRad = 0f;
                    } else if (controlTime > _legacyLastControlTime + 1e-6) {
                        _legacyLastControlTime = controlTime;
                        double predicted = _phaseElectrical + TwoPi * _electricalHz * clockDelta;
                        _patternPhaseErrorRad = WrapPi(sign * shared - WrapFloat(predicted));
                    }
                }
            } else {
                // Static/unclocked fixtures keep direct bounded phase-anchor tracking.
                _patternPhaseErrorRad = WrapPi(sign * shared - (float)_phaseElectrical);
            }
        } else {
            _patternPhaseErrorRad = 0f;
        }
    }

    private static ModulationKind SanitizeModulationKind(ModulationKind kind) => kind switch {
        ModulationKind.AsynchronousPwm or ModulationKind.SynchronousPwm
            or ModulationKind.CornerFold or ModulationKind.SixStep => kind,
        _ => ModulationKind.LegacyCarrier,
    };

    /// <summary>Start (or restart) a sample-domain crossfade between two pattern harmonic banks.</summary>
    /// <summary>Short bounded output fade used when switching timbre banks/maps (not a phase reset).</summary>
    private void TriggerDeclick() {
        _patternSwitchDeclickTotal = Math.Max(1, (int)(0.012f * _sampleRate));
        _patternSwitchDeclickSamples = _patternSwitchDeclickTotal;
    }

    private void BeginPatternBankSwitch(ModulationPattern? pattern, float foldAngle) {
        // A short (<=12 ms) gain dip lets the two phase-shifted harmonic banks crossfade without a
        // transient click at a single-pulse / fold entry. It is not a phase reset.
        TriggerDeclick();
        // Finalize an in-flight blend onto its target first: that target is what currently sounds.
        if (_patternBankBlendActive) {
            Array.Copy(_patternTargetOrders, _patternOrders, PatternHarmonicSlots);
            Array.Copy(_patternTargetWeights, _patternWeights, PatternHarmonicSlots);
            Array.Copy(_patternTargetPhases, _patternPhases, PatternHarmonicSlots);
            _patternBankBlendActive = false;
        }
        Array.Copy(_patternOrders, _patternFromOrders, PatternHarmonicSlots);
        Array.Copy(_patternWeights, _patternFromWeights, PatternHarmonicSlots);
        Array.Copy(_patternPhases, _patternFromPhases, PatternHarmonicSlots);
        RebuildPatternBankTarget(pattern, foldAngle);
        _bankPattern = pattern;

        float duration = _audioTransitionSeconds > 0f
            ? _audioTransitionSeconds
            : DefaultAcousticMapTransitionSeconds;
        if (duration > 0f) {
            _patternBankBlend = 0f;
            _patternBankBlendStep = 1f / (duration * _sampleRate);
            _patternBankBlendActive = true;
        } else {
            Array.Copy(_patternTargetOrders, _patternOrders, PatternHarmonicSlots);
            Array.Copy(_patternTargetWeights, _patternWeights, PatternHarmonicSlots);
            Array.Copy(_patternTargetPhases, _patternPhases, PatternHarmonicSlots);
            _patternBankBlend = pattern != null ? 1f : 0f;
            _patternBankBlendActive = false;
        }
    }

    /// <summary>
    /// Rebuild the pattern target bank from the immutable reference waveform. The switched line-to-line
    /// waveform is reconstructed from its Fourier series (fundamental + odd harmonics with phases); this
    /// keeps the real electrical pitch (f_e) and the edge character of PWM/single-pulse instead of
    /// emitting only a single force-wave tone. A low-level 6/12/18 force family is blended in because a
    /// real induction motor emphasises the torque-ripple orders, not the raw voltage spectrum.
    /// </summary>
    private void RebuildPatternBankTarget(ModulationPattern? pattern, float foldAngle) {
        int count = 0;
        int harmonicCount = 0;
        if (pattern != null) {
            // Fundamental of the actual switched waveform: the dominant low-pitch component.
            _patternTargetOrders[count] = 1;
            _patternTargetWeights[count] = PatternWaveformFundamentalGain;
            _patternTargetPhases[count] = pattern.FundamentalPhaseAt(foldAngle);
            harmonicCount++;
            count++;

            // Odd line-voltage harmonics (5,7,11,...): these make the waveform buzzy/rough instead of a
            // pure sine. Amplitudes are relative to the fundamental, already folded continuously.
            int[] waveformOrders = PatternWaveformOrders;
            for (int i = 0; i < waveformOrders.Length && count < PatternHarmonicSlots; i++) {
                int order = waveformOrders[i];
                float amplitude = VoltageHarmonicAmplitude(pattern, foldAngle, order);
                if (!(amplitude > 0f)) {
                    continue;
                }

                float phase = VoltageHarmonicPhase(pattern, foldAngle, order);
                _patternTargetOrders[count] = order;
                _patternTargetWeights[count] = Math.Clamp(
                    amplitude * PatternWaveformHarmonicGain, 0f, 1f);
                _patternTargetPhases[count] = phase;
                harmonicCount++;
                count++;
            }

            // Low-level motor force family (6/12/18 * f_e), derived from the (5,7), (11,13), (17,19)
            // voltage harmonic pairs with a phase difference; kept below the waveform fundamental.
            int[] forceOrders = PatternForceOrders;
            for (int i = 0; i < forceOrders.Length && count < PatternHarmonicSlots; i++) {
                int forceOrder = forceOrders[i];
                float low = VoltageHarmonicAmplitude(pattern, foldAngle, forceOrder - 1);
                float high = VoltageHarmonicAmplitude(pattern, foldAngle, forceOrder + 1);
                if (!(low > 0f) && !(high > 0f)) {
                    continue;
                }

                float amplitude;
                float phase;
                if (low > 0f && high > 0f) {
                    amplitude = MathF.Sqrt(low * high);
                    phase = VoltageHarmonicPhase(pattern, foldAngle, forceOrder - 1)
                            - VoltageHarmonicPhase(pattern, foldAngle, forceOrder + 1);
                } else if (low > 0f) {
                    amplitude = low;
                    phase = VoltageHarmonicPhase(pattern, foldAngle, forceOrder - 1);
                } else {
                    amplitude = high;
                    phase = VoltageHarmonicPhase(pattern, foldAngle, forceOrder + 1);
                }

                _patternTargetOrders[count] = forceOrder;
                _patternTargetWeights[count] = Math.Clamp(
                    amplitude * PatternForceScale, 0f, 1f);
                _patternTargetPhases[count] = phase;
                harmonicCount++;
                count++;
            }
        }
        for (int i = count; i < PatternHarmonicSlots; i++) {
            _patternTargetOrders[i] = 0;
            _patternTargetWeights[i] = 0f;
            _patternTargetPhases[i] = 0f;
        }
        _patternHarmonicCount = harmonicCount;
    }

    /// <summary>Voltage-harmonic amplitude of one order relative to the fundamental at the fold angle.</summary>
    private static float VoltageHarmonicAmplitude(
        ModulationPattern pattern,
        float foldAngle,
        int order) {
        int[] orders = pattern.HarmonicOrders;
        for (int i = 0; i < orders.Length; i++) {
            if (orders[i] == order) {
                float amplitude = pattern.HarmonicAmplitudeAt(i, foldAngle);
                return float.IsFinite(amplitude) && amplitude > 0f ? amplitude : 0f;
            }
        }
        return 0f;
    }

    /// <summary>Voltage-harmonic Fourier phase of one order at the fold angle (rad).</summary>
    private static float VoltageHarmonicPhase(
        ModulationPattern pattern,
        float foldAngle,
        int order) {
        int[] orders = pattern.HarmonicOrders;
        for (int i = 0; i < orders.Length; i++) {
            if (orders[i] == order) {
                float phase = pattern.HarmonicPhaseAt(i, foldAngle);
                return float.IsFinite(phase) ? phase : 0f;
            }
        }
        return 0f;
    }

    private static void AccumulatePatternHarmonic(
        int order,
        float weight,
        float phaseOffset,
        int slot,
        float phaseE,
        float electricalHz,
        float nyquistGuard,
        ref float sumL,
        ref float sumR) {
        if (order <= 0 || weight <= 0f) {
            return;
        }
        if (order > 1 && order * electricalHz >= nyquistGuard) {
            return;
        }
        float radians = phaseE * order + phaseOffset;
        sumL += weight * MathF.Sin(radians);
        sumR += weight * MathF.Sin(radians + 0.05f * slot);
    }

    private static float WrapTwoPi(float angle) {
        float wrapped = angle % TwoPiFloat;
        if (wrapped < 0f) {
            wrapped += TwoPiFloat;
        }
        return wrapped;
    }

    private static float WrapPi(float angle) {
        float wrapped = angle % TwoPiFloat;
        if (wrapped > MathF.PI) {
            wrapped -= TwoPiFloat;
        } else if (wrapped < -MathF.PI) {
            wrapped += TwoPiFloat;
        }
        return wrapped;
    }

    private static float WrapFloat(double angle) {
        return (float)WrapPositiveDouble(angle);
    }

    private static double WrapPositiveDouble(double angle) {
        double wrapped = angle % TwoPi;
        if (wrapped < 0.0) {
            wrapped += TwoPi;
        }
        return wrapped;
    }

    private static double WrapSignedDouble(double angle) {
        double wrapped = angle % TwoPi;
        if (wrapped > Math.PI) {
            wrapped -= TwoPi;
        } else if (wrapped < -Math.PI) {
            wrapped += TwoPi;
        }
        return wrapped;
    }

    // ---------------------------------------------------------------------------------------------
    // DSP helpers
    // ---------------------------------------------------------------------------------------------

    private void AdvancePhase(ref double phase, float frequencyHz, float nyquistGuard) {
        if (!float.IsFinite(frequencyHz) || frequencyHz <= 0f) {
            return;
        }
        double increment = TwoPi * Math.Clamp(frequencyHz, 0f, nyquistGuard) * _invSampleRate;
        phase += increment;
        if (phase >= TwoPi) {
            phase %= TwoPi;
        }
    }

    /// <summary>knee 以下线性，以上 tanh 平滑压缩；硬限幅 ±hard_limit；非有限值视为静音。</summary>
    private float SoftLimit(float sample) {
        if (!float.IsFinite(sample)) {
            return 0f;
        }
        if (sample > _softKnee) {
            sample = _softKnee + _softWidth * MathF.Tanh((sample - _softKnee) / _softWidth);
        } else if (sample < -_softKnee) {
            sample = -_softKnee - _softWidth * MathF.Tanh((-sample - _softKnee) / _softWidth);
        }
        return Math.Clamp(sample, -_hardLimit, _hardLimit);
    }

    private static float SmoothStep01(float value) {
        float t = Math.Clamp(value, 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private static float SmoothingCoefficient(float seconds, int sampleRate) {
        if (!(seconds > 0f)) {
            return 1f;
        }
        return 1f - MathF.Exp(-1f / (sampleRate * seconds));
    }

    private static float OnePoleCoefficient(float cutoffHz, int sampleRate) {
        float cutoff = Math.Clamp(cutoffHz, 1e-4f, 0.45f * sampleRate);
        return 1f - MathF.Exp(-TwoPiFloat * cutoff / sampleRate);
    }

    /// <summary>
    /// 一阶低通后的白噪声 RMS 会被带宽压低（RMS ≈ (1/√3)·√(α/(2-α))）；这里给出归一化系数，
    /// 让不同 noise_hz / noise_bw_hz 的噪声层在合成里都是可比的 RMS 0.5。
    /// </summary>
    private static float OnePoleNoiseNormalization(float alpha) {
        float a = Math.Clamp(alpha, 1e-6f, 0.999999f);
        float rms = (1f / MathF.Sqrt(3f)) * MathF.Sqrt(a / (2f - a));
        return rms > 1e-6f ? 0.5f / rms : 0f;
    }

    private static float FiniteOr(float value, float fallback) =>
        float.IsFinite(value) ? value : fallback;

    /// <summary>xorshift32 → [-1, 1) 的确定性白噪声（每声道一条独立状态）。</summary>
    private static float NextNoise(ref uint state) {
        uint value = state;
        value ^= value << 13;
        value ^= value >> 17;
        value ^= value << 5;
        state = value;
        return (value >> 8) * (1f / 8_388_608f) - 1f;
    }

    /// <summary>归一化的双二阶带通（0 dB 峰值版本；DF-II transposed，单采样处理）。</summary>
    private readonly struct Biquad {
        public readonly float B0;
        public readonly float B1;
        public readonly float B2;
        public readonly float A1;
        public readonly float A2;

        private Biquad(float b0, float b1, float b2, float a1, float a2) {
            B0 = b0;
            B1 = b1;
            B2 = b2;
            A1 = a1;
            A2 = a2;
        }

        /// <summary>RBJ band-pass（constant 0 dB peak gain）；中心/带宽不合法或 active=false 时返回全零。</summary>
        public static Biquad BandPass(float centerHz, float q, int sampleRate, bool active) {
            if (!active || !(centerHz > 0f) || centerHz >= 0.45f * sampleRate || !(q > 0f)) {
                return default;
            }
            float w0 = TwoPiFloat * centerHz / sampleRate;
            float cosW0 = MathF.Cos(w0);
            float alpha = MathF.Sin(w0) / (2f * q);
            float a0 = 1f + alpha;
            float invA0 = 1f / a0;
            return new Biquad(
                alpha * invA0,
                0f,
                -alpha * invA0,
                -2f * cosW0 * invA0,
                (1f - alpha) * invA0);
        }

        public static float Process(in Biquad coefficients, ref BiquadState state, float input) {
            float output = coefficients.B0 * input + state.Z1;
            state.Z1 = coefficients.B1 * input - coefficients.A1 * output + state.Z2;
            state.Z2 = coefficients.B2 * input - coefficients.A2 * output;
            return output;
        }
    }

    private struct BiquadState {
        public float Z1;
        public float Z2;
    }

    /// <summary>
    /// 编译后的阶段音色 bank（构造时一次性分配；切换/渲染只读，不再分配）。数组按阶次并集索引，
    /// 权重已归一化；标量字段为最终音色值（已解析继承）。
    /// </summary>
    private sealed class CompiledAcousticMap {
        /// <summary>映射 id（null = 公共音色 bank）。</summary>
        public string? Id;

        /// <summary>按阶次并集归一化的权重。</summary>
        public float[] OrderWeights = Array.Empty<float>();

        /// <summary>转差边带总权重。</summary>
        public float SlipSidebandWeight;

        /// <summary>载波离散边带权重。</summary>
        public float CarrierSidebandWeight;

        /// <summary>载波带限噪声权重。</summary>
        public float CarrierNoiseWeight;

        /// <summary>纹理增益缩放（相对公共 <c>texture.noise_gain</c>）。</summary>
        public float TextureGain = 1f;

        /// <summary>各结构共振的增益（与公共共振等长）。</summary>
        public float[] ResonanceGains = Array.Empty<float>();

        public float DriveGain;
        public float CoastGain;
        public float RegenGain;

        /// <summary>电磁阶次族相对载波带的混音增益（1 = 继承公共行为）。</summary>
        public float OrderFamilyGain = 1f;

        /// <summary>交叉时长（秒；-1 = 未声明，由转换声明或合成器默认值决定）。</summary>
        public float TransitionSeconds = -1f;
    }
}
