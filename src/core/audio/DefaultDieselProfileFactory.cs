using System;

namespace BusDriver.Core.Audio;

/// <summary>
/// 内置默认柴油配置的实现（由 core 音频实现填充）。公共入口在
/// <see cref="BuiltInVehicleAudioProfiles"/>。
///
/// <para><b>素材来源</b>：<c>base/def/vehicle/sound/old-ext.sii</c> 引用的
/// <c>/sound/vehicle/ext/*.ogg</c>，此处写成不带前导斜杠的游戏相对路径（VFS 口径）。
/// 这是原版遗留播放配置 + generic 音色，不是某车型的实测声纹。</para>
///
/// <para><b>映射口径</b>（待试听标定的起点，不是已测得声学参数）：</para>
/// <list type="bullet">
/// <item><description>idle: 100..1500 rpm → pitch 0.45..0.65（旧 min/max_frequency）。</description></item>
/// <item><description>low: 500..2200 rpm → pitch 0.50..1.50。</description></item>
/// <item><description>high: 600..3200 rpm → pitch 0.50..1.80。</description></item>
/// <item><description>tick（机械敲击）: 800..2800 rpm → pitch 0.50..1.40，不随燃烧负载静音。</description></item>
/// </list>
/// <para>负载只调制 Kind=Combustion 的层（LoadSensitivity / LoadGainFloorDb）；怠速调速器补偿算燃烧负载，
/// 因此零踏板怠速仍有燃烧层分量，怠速层始终可闻。</para>
/// </summary>
internal static class DefaultDieselProfileFactory {
    /// <summary>怠速/低转速主体燃烧循环（旧声组 <c>.idle</c>）。</summary>
    internal const string SampleIdle = "engine_idle";
    /// <summary>中低转速燃烧层（旧声组 <c>.low</c>）。</summary>
    internal const string SampleLow = "engine_low";
    /// <summary>高转速燃烧层（旧声组 <c>.high</c>）。</summary>
    internal const string SampleHigh = "engine_high";
    /// <summary>机械敲击/齿轮纹理层（旧声组 <c>.tick</c>）。</summary>
    internal const string SampleTick = "engine_tick";
    internal const string SampleDoorOpen = "door_open";
    internal const string SampleDoorClose = "door_close";
    internal const string SampleHorn = "horn";

    /// <summary>按旧声组素材与 generic 标定建立默认 idle/low/high/tick + 车门 + 喇叭配置。</summary>
    public static CompiledVehicleAudioProfile Create() {
        CompiledAudioSample[] samples = {
            new() {
                Id = SampleIdle,
                VfsPath = "sound/vehicle/ext/idle_old.ogg",
                Looped = true,
                GainDb = 0f,
                Available = true,
            },
            new() {
                Id = SampleLow,
                VfsPath = "sound/vehicle/ext/low_old.ogg",
                Looped = true,
                GainDb = 0f,
                Available = true,
            },
            new() {
                Id = SampleHigh,
                VfsPath = "sound/vehicle/ext/high_old.ogg",
                Looped = true,
                GainDb = 0f,
                Available = true,
            },
            new() {
                Id = SampleTick,
                VfsPath = "sound/vehicle/ext/tick_old.ogg",
                Looped = true,
                GainDb = 0f,
                Available = true,
            },
            new() {
                Id = SampleDoorOpen,
                VfsPath = "sound/vehicle/ext/door_open1.ogg",
                Looped = false,
                Is2D = true,
                GainDb = 0f,
                Available = true,
            },
            new() {
                Id = SampleDoorClose,
                VfsPath = "sound/vehicle/ext/door_close1.ogg",
                Looped = false,
                Is2D = true,
                GainDb = 0f,
                Available = true,
            },
            new() {
                Id = SampleHorn,
                VfsPath = "sound/vehicle/ext/bus_horn_v3.ogg",
                Looped = true,
                GainDb = -2f,
                Available = true,
            },
        };

        // 标定依据（2026-10-25 原版反汇编 + 运行时只读取证，见 recon §11.5）：
        // - 四层共用一个 base 增益（原版 owner+0xEC，实测 0.330；四层线性幅度都从它派生）：
        //     idle  = base × clamp(1 − rpm/max_rpm, 0, 1)        （FUN_00503a10；**从不写音高**，恒 1.0）
        //     low   = base                                        （FUN_00503cb0；实测恒 0.330）
        //     high  = base × clamp(1.3×clampx + 0.5×load, 0, 1)   （FUN_00503ba0；拟合 R²=1.000）
        //     tick  = base × clamp(1.0×clampx + 0.3×load, 0, 1)   （FUN_00503aa0；实测 0→0.099）
        //   其中 clampx = clamp((rpm−min_rpm)/(max_rpm−min_rpm))；
        //   load 是油门类信号，按斜率 1.7/s 升、1.8/s 降平滑（FUN_00504180，制动 >0.05 时释放）；
        //   rpm 先按 800/400 rpm/s 斜率平滑再乘 0.63（本移植沿用原版缩放，使 SII 窗口语义一致）。
        // - 音高：low/tick/high = lerp(minPitch,maxPitch,clampx)，clamp；idle 恒 1.0。
        // - 四层固定 base 增益直接混合，不做等功率归一化（峰值由 Vehicles 总线 limiter 兜底）。
        const float baseGainDb = -9.63f; // 0.330 线性幅度。
        CompiledEngineAudioLayer[] layers = {
            new() {
                Id = "idle",
                Kind = EngineAudioLayerKind.Idle,
                SampleId = SampleIdle,
                MinRpm = 100f,
                MaxRpm = 1500f,
                MinPitch = 0.45f,
                MaxPitch = 0.65f,
                PitchMode = EngineAudioPitchMode.Natural,
                GainMode = EngineAudioGainMode.RpmFadeOut,
                GainDb = baseGainDb,
                LoadSensitivity = 0f,
                ResponseSeconds = 0.01f,
                AudibleThreshold = 0.02f,
            },
            new() {
                Id = "combustion_low",
                Kind = EngineAudioLayerKind.Combustion,
                SampleId = SampleLow,
                MinRpm = 500f,
                MaxRpm = 2200f,
                MinPitch = 0.50f,
                MaxPitch = 1.50f,
                PitchMode = EngineAudioPitchMode.RpmMapped,
                GainMode = EngineAudioGainMode.Constant,
                GainDb = baseGainDb,
                LoadSensitivity = 0f,
                ResponseSeconds = 0.01f,
                AudibleThreshold = 0.02f,
            },
            new() {
                Id = "combustion_high",
                Kind = EngineAudioLayerKind.Combustion,
                SampleId = SampleHigh,
                MinRpm = 600f,
                MaxRpm = 3200f,
                MinPitch = 0.50f,
                MaxPitch = 1.80f,
                PitchMode = EngineAudioPitchMode.RpmMapped,
                GainMode = EngineAudioGainMode.RpmLoadMix,
                GainRpmWeight = 1.3f,
                GainLoadWeight = 0.5f,
                GainDb = baseGainDb,
                LoadSensitivity = 0f,
                ResponseSeconds = 0.01f,
                AudibleThreshold = 0.02f,
            },
            new() {
                Id = "mechanical_tick",
                Kind = EngineAudioLayerKind.Mechanical,
                SampleId = SampleTick,
                MinRpm = 800f,
                MaxRpm = 2800f,
                MinPitch = 0.50f,
                MaxPitch = 1.40f,
                PitchMode = EngineAudioPitchMode.RpmMapped,
                GainMode = EngineAudioGainMode.RpmLoadMix,
                GainRpmWeight = 1.0f,
                GainLoadWeight = 0.3f,
                GainDb = baseGainDb,
                LoadSensitivity = 0f,
                ResponseSeconds = 0.01f,
                AudibleThreshold = 0.02f,
            },
        };

        return new CompiledVehicleAudioProfile {
            SchemaVersion = VehicleAudioProfile.CurrentSchemaVersion,
            ProfileId = VehicleAudioProfile.DefaultProfileId,
            Fidelity = "generic",
            Samples = samples,
            Engine = new CompiledEngineAudioProfile {
                IdleRpmReference = 600f,
                MaxRpmReference = 2200f,
                DragTorqueReferenceNm = 300f,
                ExhaustBrakeReferenceNm = 420f,
                NormalizeLayerGains = false,
                RpmScale = 0.63f,
                RpmSlewUpPerSecond = 800f,
                RpmSlewDownPerSecond = 400f,
                LoadSlewUpPerSecond = 1.7f,
                LoadSlewDownPerSecond = 1.8f,
                UseThrottleLoad = true,
                Layers = layers,
            },
            Door = new CompiledDoorAudioProfile {
                OpenSampleId = SampleDoorOpen,
                CloseSampleId = SampleDoorClose,
                GainDb = 0f,
            },
            Horn = new CompiledHornAudioProfile {
                SampleId = SampleHorn,
                GainDb = -2f,
                MaxHoldSeconds = 8f,
            },
            Mix = new CompiledMixProfile {
                MasterGainDb = 0f,
                EngineGainDb = 0f,
                LayerFadeSeconds = 0.12f,
            },
            // 默认不允许通用合成回退：缺素材时发动机静音，门/喇叭继续工作（明确降级而非伪装声纹）。
            AllowGenericEngineFallback = false,
        };
    }
}
