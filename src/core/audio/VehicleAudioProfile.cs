using System;
using System.Collections.Generic;
using BusDriver.Core.Vfs;

namespace BusDriver.Core.Audio;

/// <summary>
/// 声音配置的运行时形态：由 VFS 中的 <c>profile.json</c>（或内置默认配置）解析、校验、编译而来。
///
/// <para>作者侧配置可来自编辑器 Resource；运行链只有一条：<c>GamePaths.Vfs</c> 读取 JSON →
/// 校验 → 编译成这里的不含可变播放状态的数值配置。纯 DSP/声学模型只读它，不读 Godot 资源。</para>
/// </summary>
public sealed class CompiledAudioSample {
    public string Id { get; init; } = "";
    /// <summary>规范化后的游戏相对路径（不带前导斜杠），用于 <c>IVirtualFileSystem</c>。</summary>
    public string VfsPath { get; init; } = "";
    public bool Looped { get; init; } = true;
    /// <summary>
    /// 原版 <c>sound_data.is_2d</c>：true = 2D 播放（不做距离衰减/定位），false = 3D。
    /// </summary>
    public bool Is2D { get; init; }
    public float GainDb { get; init; }
    /// <summary>VFS 中是否存在该素材；缺失时对应声部静音降级，而不是崩溃或整车上静音。</summary>
    public bool Available { get; init; }
    public string MissingReason { get; init; } = "";

    public override string ToString() => $"{Id} -> {VfsPath}{(Available ? "" : " (missing)")}";
}

/// <summary>发动机声音层的角色。负载只调制标为 Combustion 的层，机械层随转速保留。</summary>
public enum EngineAudioLayerKind : byte {
    /// <summary>怠速/低转速主体燃烧循环。</summary>
    Idle = 0,

    /// <summary>中/高转速燃烧层，随燃烧负载增减。</summary>
    Combustion = 1,

    /// <summary>机械敲击/齿轮纹理层，随转速保留，不随收油静音。</summary>
    Mechanical = 2,
}

/// <summary>发动机层音高映射方式（原版实测语义）。</summary>
public enum EngineAudioPitchMode : byte {
    /// <summary>
    /// 按 <see cref="CompiledEngineAudioLayer.MinRpm"/>..<see cref="CompiledEngineAudioLayer.MaxRpm"/>
    /// 在 <see cref="CompiledEngineAudioLayer.MinPitch"/>..<see cref="CompiledEngineAudioLayer.MaxPitch"/>
    /// 间线性映射（钳位）。原版实测：low/high 两层用此规则，且两层反推 RPM 一致（平均差 4.5 rpm）。
    /// </summary>
    RpmMapped = 0,

    /// <summary>
    /// 固定 1.0（自然速率，不做变调）。原版实测：idle 层在 500–2200 rpm 全程 pitch=1.0，
    /// 并不按其自身 min/max_frequency 变化；配置里的频率字段仅作记录/兼容。
    /// </summary>
    Natural = 1,
}

/// <summary>发动机层增益包络的来源（与音高窗口解耦；原版实测两者窗口不同）。</summary>
public enum EngineAudioGainMode : byte {
    /// <summary>沿用音高窗口 [MinRpm..MaxRpm]（旧行为，兼容既有 profile）。</summary>
    PitchWindow = 0,

    /// <summary>
    /// 独立增益窗口 [GainMinRpm..GainMaxRpm] + GainEdgeFadeRpm 平滑边缘
    /// （原版：idle 随转速淡出、high/tick 随转速淡入）。
    /// </summary>
    Custom = 1,

    /// <summary>全工况恒定增益（原版实测 low 层恒为 0.330 线性幅度）。</summary>
    Constant = 2,

    /// <summary>
    /// 原版 idle 层实测公式：<c>gain = base × clamp(1 − rpm/MaxRpm, 0, 1)</c>（只随转速线性淡出，
    /// 且该层从不写音高，保持 1.0）。取自 <c>FUN_00503a10</c>。
    /// </summary>
    RpmFadeOut = 3,

    /// <summary>
    /// 原版 high/tick 层实测公式：<c>gain = base × clamp(GainRpmWeight × clampx + GainLoadWeight × load, 0, 1)</c>，
    /// 其中 clampx = clamp((rpm−MinRpm)/(MaxRpm−MinRpm))，load 为平滑后的油门类负载。
    /// 实测 high=1.3/0.5、tick=1.0/0.3（<c>FUN_00503ba0</c>/<c>FUN_00503aa0</c>，拟合 R²=1.000）。
    /// </summary>
    RpmLoadMix = 4,
}

/// <summary>
/// 一个采样循环层的转速映射配置。音高按 <see cref="MinRpm"/>..<see cref="MaxRpm"/> 线性映射到
/// <see cref="MinPitch"/>..<see cref="MaxPitch"/>（参考旧声组 <c>min_frequency/max_frequency</c>
/// 的语义，属于待试听标定的配置，不是已测声学参数）。
/// </summary>
public sealed class CompiledEngineAudioLayer {
    public string Id { get; init; } = "";
    public EngineAudioLayerKind Kind { get; init; }
    public string SampleId { get; init; } = "";
    public float MinRpm { get; init; }
    public float MaxRpm { get; init; }
    public float MinPitch { get; init; } = 1f;
    public float MaxPitch { get; init; } = 1f;
    /// <summary>音高映射方式（原版实测 idle=Natural，其余层=RpmMapped）。</summary>
    public EngineAudioPitchMode PitchMode { get; init; } = EngineAudioPitchMode.RpmMapped;
    /// <summary>该层独立标定增益（dB，线性幅度 = 10^(dB/20)）。</summary>
    public float GainDb { get; init; }
    /// <summary>增益包络来源。</summary>
    public EngineAudioGainMode GainMode { get; init; } = EngineAudioGainMode.PitchWindow;
    /// <summary>GainMode=Custom 时的增益窗口下界（rpm）。</summary>
    public float GainMinRpm { get; init; }
    /// <summary>GainMode=Custom 时的增益窗口上界（rpm）。</summary>
    public float GainMaxRpm { get; init; }
    /// <summary>GainMode=Custom 时增益窗口两端的平滑宽度（rpm）；0 = 硬边。</summary>
    public float GainEdgeFadeRpm { get; init; }
    /// <summary>GainMode=RpmLoadMix 时 clampx 的系数（原版 high=1.3、tick=1.0）。</summary>
    public float GainRpmWeight { get; init; }
    /// <summary>GainMode=RpmLoadMix 时负载的系数（原版 high=0.5、tick=0.3）。</summary>
    public float GainLoadWeight { get; init; }
    /// <summary>旧字段：音高窗口边缘淡入/淡出宽度（rpm）；GainMode=PitchWindow 时作为增益边缘。</summary>
    public float EdgeFadeRpm { get; init; }
    /// <summary>负载灵敏度 0..1：0 = 纯转速层，1 = 负载层（无负载时降到 LoadGainFloorDb）。</summary>
    public float LoadSensitivity { get; init; }
    /// <summary>零燃烧负载时相对增益（dB，≤0）。</summary>
    public float LoadGainFloorDb { get; init; }
    /// <summary>增益平滑时间常数（秒）；P0 每音频 block 更新一次。</summary>
    public float ResponseSeconds { get; init; } = 0.08f;
    /// <summary>低于该线性增益视为不可听，可停止播放器。</summary>
    public float AudibleThreshold { get; init; } = 0.02f;
}

/// <summary>发动机声学模型的编译配置。P0 单发动机；多发动机/电机后续按组件扩展。</summary>
public sealed class CompiledEngineAudioProfile {
    public float IdleRpmReference { get; init; } = 600f;
    public float MaxRpmReference { get; init; } = 2200f;
    /// <summary>反拖负载归一化参考扭矩（N·m）。</summary>
    public float DragTorqueReferenceNm { get; init; } = 300f;
    /// <summary>排气制动归一化参考扭矩（N·m）。</summary>
    public float ExhaustBrakeReferenceNm { get; init; } = 420f;
    /// <summary>
    /// 原版转速缩放：平滑后的 rpm 先乘该系数再进入 SII 窗口（原版 0.63）。默认 0.63，
    /// 使内置配置与按车型 SII 配置使用同一套窗口语义。
    /// </summary>
    public float RpmScale { get; init; } = 0.63f;
    /// <summary>转速上升斜率（rpm/s）。原版 800。</summary>
    public float RpmSlewUpPerSecond { get; init; } = 800f;
    /// <summary>转速下降斜率（rpm/s）。原版 400。</summary>
    public float RpmSlewDownPerSecond { get; init; } = 400f;
    /// <summary>负载上升速率（1/s）。原版 1.7。</summary>
    public float LoadSlewUpPerSecond { get; init; } = 1.7f;
    /// <summary>负载下降速率（1/s）。原版 1.8。</summary>
    public float LoadSlewDownPerSecond { get; init; } = 1.8f;
    /// <summary>
    /// 负载目标是否取油门（原版语义：目标=油门，制动&gt;0.05 时强制释放）。false 时用扭矩推导的
    /// CombustionLoad01（旧行为）。
    /// </summary>
    public bool UseThrottleLoad { get; init; } = true;
    /// <summary>
    /// 是否按各层线性增益的平方和做等功率余量归一化。原版为各层固定增益直接混合
    /// （实测 low=0.330、idle=0.2053、high=0.330、tick=0.099，和约 0.96），parity profile 应设
    /// <c>false</c>，由总线 limiter 兜底峰值。
    /// </summary>
    public bool NormalizeLayerGains { get; init; } = true;
    public IReadOnlyList<CompiledEngineAudioLayer> Layers { get; init; } =
        Array.Empty<CompiledEngineAudioLayer>();
}

public sealed class CompiledDoorAudioProfile {
    /// <summary>开门一次性声音采样 Id（缺失时静音）。</summary>
    public string OpenSampleId { get; init; } = "";
    /// <summary>关门一次性声音采样 Id（缺失时静音）。</summary>
    public string CloseSampleId { get; init; } = "";
    public float GainDb { get; init; }
}

public sealed class CompiledHornAudioProfile {
    /// <summary>持续喇叭循环采样 Id（缺失时静音）。</summary>
    public string SampleId { get; init; } = "";
    public float GainDb { get; init; }
    /// <summary>单次按住的最长播放时间（秒，≤0 = 不限制）。</summary>
    public float MaxHoldSeconds { get; init; }
}

/// <summary>
/// Legacy vehicle body/event sound slots. The original game keeps one instance per slot in the
/// per-vehicle <c>sound_group_data</c>; the runtime only starts/stops them, it does not resample
/// them (except the four engine loops). <see cref="CompiledBodySound.Looped"/> and
/// <see cref="CompiledBodySound.Is2D"/> come from SII.
/// </summary>
public enum VehicleBodySoundKind : byte {
    AirBrake = 0,
    ChangeGear,
    DoorOpen,
    DoorClose,
    Horn,
    Reverse,
    Blinker,
    StopRequest,
    NextStop,
    CurrentStop,
    Money,
    PlusBonus,
    MinusBonus,
    PassengerHappy,
    PassengerUnhappy,
    PassengerEnter,
    CrashMetal,
    CrashSoft,
    CrashScratch,
    PassengerScream,
}

/// <summary>One body/event sound reference (sample plus its SII playback flags).</summary>
public sealed class CompiledBodySound {
    public string SampleId { get; init; } = "";
    public bool Is2D { get; init; }
    public bool Looped { get; init; }
}

/// <summary>
/// The non-engine part of a legacy sound group: air-brake variants, gear-change click, doors,
/// reverse/blinker loops, stop announcements, score jingles, passenger reactions and crash
/// variants. Arrays keep the original SII order so random selection matches the group.
/// </summary>
public sealed class CompiledBodyAudioProfile {
    public static readonly CompiledBodyAudioProfile Empty = new();

    public IReadOnlyDictionary<VehicleBodySoundKind, IReadOnlyList<CompiledBodySound>> Sounds { get; init; } =
        new Dictionary<VehicleBodySoundKind, IReadOnlyList<CompiledBodySound>>();

    public IReadOnlyList<CompiledBodySound> Get(VehicleBodySoundKind kind) =>
        Sounds.TryGetValue(kind, out IReadOnlyList<CompiledBodySound>? list)
            ? list
            : Array.Empty<CompiledBodySound>();

    public CompiledBodySound? First(VehicleBodySoundKind kind) {
        IReadOnlyList<CompiledBodySound> list = Get(kind);
        return list.Count > 0 ? list[0] : null;
    }
}

public sealed class CompiledMixProfile {
    /// <summary>整车声部总增益（dB）。</summary>
    public float MasterGainDb { get; init; }
    /// <summary>发动机分组相对增益（dB）。</summary>
    public float EngineGainDb { get; init; }
    /// <summary>层启停淡入淡出时间（秒）。</summary>
    public float LayerFadeSeconds { get; init; } = 0.12f;
}

/// <summary>编译后的整车声音配置（不可变；无 per-vehicle 播放状态）。</summary>
public sealed class CompiledVehicleAudioProfile {
    public int SchemaVersion { get; init; } = 1;
    public string ProfileId { get; init; } = "";
    /// <summary>通用/拟合级别标签，用于调试与素材来源登记（例如 generic/fitted）。</summary>
    public string Fidelity { get; init; } = "generic";
    public IReadOnlyList<CompiledAudioSample> Samples { get; init; } =
        Array.Empty<CompiledAudioSample>();
    public CompiledEngineAudioProfile Engine { get; init; } = new();
    public CompiledDoorAudioProfile Door { get; init; } = new();
    public CompiledHornAudioProfile Horn { get; init; } = new();
    public CompiledBodyAudioProfile Body { get; init; } = CompiledBodyAudioProfile.Empty;
    public CompiledMixProfile Mix { get; init; } = new();
    /// <summary>
    /// 主循环素材全部缺失时是否允许启用通用合成引擎声（明确标 generic）。默认 false：缺素材时
    /// 静音发动机，门/喇叭继续工作。
    /// </summary>
    public bool AllowGenericEngineFallback { get; init; }

    public CompiledAudioSample? FindSample(string? sampleId) {
        if (string.IsNullOrEmpty(sampleId)) {
            return null;
        }
        foreach (CompiledAudioSample sample in Samples) {
            if (string.Equals(sample.Id, sampleId, StringComparison.OrdinalIgnoreCase)) {
                return sample;
            }
        }
        return null;
    }

    /// <summary>某个采样 Id 是否已在 VFS 中找到（找不到的声部必须静音降级）。</summary>
    public bool IsSampleAvailable(string? sampleId) {
        CompiledAudioSample? sample = FindSample(sampleId);
        return sample != null && sample.Available;
    }
}

/// <summary>配置加载结果状态。</summary>
public enum VehicleAudioProfileLoadStatus : byte {
    /// <summary>从 VFS 的 <c>audio/vehicles/&lt;id&gt;/profile.json</c> 成功加载。</summary>
    LoadedFromVfs = 0,

    /// <summary>VFS 中没有该配置文件，使用内置默认柴油配置（素材仍按 VFS 实际存在性降级）。</summary>
    BuiltInDefault = 1,

    /// <summary>VFS 配置文件存在但无效：保留明确降级到内置默认，并记录一次诊断。</summary>
    InvalidFallback = 2,

    /// <summary>没有挂载 VFS（<see cref="NullVfs"/>），只使用内置配置且全部素材视为缺失。</summary>
    NoVfs = 3,

    /// <summary>
    /// 从车辆 SII 的 <c>sdata_ext</c> 声组（<c>sound_group_data</c>）编译出的按车型配置。
    /// 这是当前车辆加载的默认来源；缺少声组或声组无可用引擎层时才回退内置默认。
    /// </summary>
    LoadedFromSii = 4,
}

/// <summary>配置加载结果（含可显示给调试面板的一次性诊断信息）。</summary>
public sealed class VehicleAudioProfileLoadResult {
    public CompiledVehicleAudioProfile Profile { get; init; } = new();
    public VehicleAudioProfileLoadStatus Status { get; init; }
    public string Message { get; init; } = "";
    /// <summary>实际尝试过的 VFS 路径（内置回退时为空）。</summary>
    public string VfsPath { get; init; } = "";
}

/// <summary>
/// 车辆声音配置的解析、校验与加载入口。JSON 解析在 <see cref="VehicleAudioProfileJson"/> 中实现，
/// 引擎无关；素材存在性通过注入的 <see cref="IVirtualFileSystem"/> 判断（缺素材 = 声部静音降级）。
/// </summary>
public static class VehicleAudioProfile {
    public const int CurrentSchemaVersion = 1;

    private const string DefaultId = "default_diesel";

    public static string DefaultProfileId => DefaultId;

    /// <summary>VFS 中车辆声音配置的固定位置（mod/数据包可覆盖）。</summary>
    public static string ProfileVfsPath(string profileId) => $"audio/vehicles/{profileId}/profile.json";

    /// <summary>
    /// 解析并编译内置默认柴油配置，再用 <paramref name="vfs"/> 标记素材是否实际存在。
    /// 用于没有配置文件、或配置文件损坏时的确定性回退。
    /// </summary>
    public static CompiledVehicleAudioProfile CreateBuiltInDefault(IVirtualFileSystem? vfs) {
        CompiledVehicleAudioProfile profile = BuiltInVehicleAudioProfiles.CreateDefaultDiesel();
        return new CompiledVehicleAudioProfile {
            SchemaVersion = profile.SchemaVersion,
            ProfileId = profile.ProfileId,
            Fidelity = profile.Fidelity,
            Samples = MarkAvailability(profile.Samples, vfs),
            Engine = profile.Engine,
            Door = profile.Door,
            Horn = profile.Horn,
            Body = profile.Body,
            Mix = profile.Mix,
            AllowGenericEngineFallback = profile.AllowGenericEngineFallback,
        };
    }

    /// <summary>
    /// 从 VFS 加载 <c>audio/vehicles/&lt;profileId&gt;/profile.json</c>；缺失/无效时回退内置默认。
    /// 缺素材只会让对应声部静音（记录在 <see cref="CompiledAudioSample.Available"/>），不会抛异常。
    /// </summary>
    public static VehicleAudioProfileLoadResult Load(
        IVirtualFileSystem? vfs,
        string? profileId = null) {
        return VehicleAudioProfileLoaderCore.Load(vfs, profileId);
    }

    /// <summary>
    /// 用 <paramref name="sampleExists"/> 重新标记素材可用性。音频层在挂载/热更后可用它刷新缓存，
    /// 避免把旧挂载的素材存在性带到新挂载。
    /// </summary>
    public static CompiledVehicleAudioProfile WithSampleAvailability(
        CompiledVehicleAudioProfile profile,
        Func<string, bool> sampleExists) {
        var samples = new CompiledAudioSample[profile.Samples.Count];
        for (int i = 0; i < samples.Length; i++) {
            CompiledAudioSample sample = profile.Samples[i];
            bool exists = sampleExists(sample.VfsPath);
            samples[i] = new CompiledAudioSample {
                Id = sample.Id,
                VfsPath = sample.VfsPath,
                Looped = sample.Looped,
                Is2D = sample.Is2D,
                GainDb = sample.GainDb,
                Available = exists,
                MissingReason = exists ? "" : "missing in VFS",
            };
        }
        return new CompiledVehicleAudioProfile {
            SchemaVersion = profile.SchemaVersion,
            ProfileId = profile.ProfileId,
            Fidelity = profile.Fidelity,
            Samples = samples,
            Engine = profile.Engine,
            Door = profile.Door,
            Horn = profile.Horn,
            Body = profile.Body,
            Mix = profile.Mix,
            AllowGenericEngineFallback = profile.AllowGenericEngineFallback,
        };
    }

    internal static IReadOnlyList<CompiledAudioSample> MarkAvailability(
        IReadOnlyList<CompiledAudioSample> samples,
        IVirtualFileSystem? vfs) {
        var marked = new CompiledAudioSample[samples.Count];
        for (int i = 0; i < samples.Count; i++) {
            CompiledAudioSample sample = samples[i];
            bool exists = vfs != null && SafeExists(vfs, sample.VfsPath);
            marked[i] = new CompiledAudioSample {
                Id = sample.Id,
                VfsPath = sample.VfsPath,
                Looped = sample.Looped,
                Is2D = sample.Is2D,
                GainDb = sample.GainDb,
                Available = exists,
                MissingReason = exists ? "" : (vfs == null ? "no VFS mounted" : "missing in VFS"),
            };
        }
        return marked;
    }

    internal static bool SafeExists(IVirtualFileSystem vfs, string path) {
        try {
            return !string.IsNullOrWhiteSpace(path) && vfs.Exists(path);
        } catch {
            return false;
        }
    }

}

/// <summary>
/// <c>profile.json</c> 的解析、校验和编译。协议见 docs/vehicle_audio_system_design.md F.3；
/// P0 只支持一条运行链（VFS JSON），作者侧 Resource 界面留待后续。
/// </summary>
public static class VehicleAudioProfileJson {
    /// <summary>
    /// 解析并校验 JSON。返回编译后的配置；素材存在性标记为 true（由调用方按 VFS 重新标记）。
    /// 校验失败抛出 <see cref="FormatException"/>（含具体字段/原因），调用方负责回退与限频日志。
    /// </summary>
    public static CompiledVehicleAudioProfile Parse(string jsonText) =>
        VehicleAudioProfileJsonParser.Parse(jsonText);
}

/// <summary>内置默认柴油配置（引用当前工作区实际存在的旧版声音素材；音色属 generic 级别）。</summary>
public static class BuiltInVehicleAudioProfiles {
    /// <summary>
    /// 默认 6 缸柴油城市客车配置。素材来自 <c>base/def/vehicle/sound/old-ext.sii</c> 引用的
    /// <c>/sound/vehicle/ext/*.ogg</c>；转速/音高映射沿用旧声组的 min/max 频率作为**待试听标定**的
    /// 起点，不宣称已测得某车型声纹。
    /// </summary>
    public static CompiledVehicleAudioProfile CreateDefaultDiesel() =>
        DefaultDieselProfileFactory.Create();
}

