using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using BusDriver.Audio;
using BusDriver.Core;
using BusDriver.Core.Audio;
using BusDriver.Core.Vehicle.Powertrain;
using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// 一辆可发声车辆的声音组合器（P0）：读取 <see cref="PlayerVehicleAudioSource"/> 的步末快照，
/// 推进 <see cref="EngineAudioModel"/>，驱动发动机分层循环、喇叭持续声、开关门一次性声，并负责
/// Profile/素材/Voice 预算/暂停/销毁生命周期。
///
/// <para><b>状态机</b>：Unbound → Loading → Priming → Audible ↔ Virtualized → Releasing → Disposed。
/// 虚拟化时停止播放、释放主声部但仍低频跟踪当前状态；恢复时以当前状态淡入，不补播旧瞬态。</para>
///
/// <para><b>降级</b>：任何素材缺失/解码失败/voice 被拒都只让对应声部静音（记录在 debug 报告），
/// 绝不抛给车辆加载或物理。所有挂点/素材均为 P0 近似，不代表已验证车型声纹。</para>
/// </summary>
public partial class VehicleAudioController : Node3D {
    /// <summary>内部播放状态（对外用 <see cref="StateName"/> 字符串）。</summary>
    private enum PlaybackState {
        Unbound = 0,
        Loading = 1,
        Priming = 2,
        Audible = 3,
        Virtualized = 4,
        Releasing = 5,
        Disposed = 6,
    }

    private const int PrimaryVoicePriority = 20;
    private const int HornVoicePriority = 10;
    private const int DoorVoicePriority = 8;
    private const int BodyVoicePriority = 6;
    private const float VoiceRetrySeconds = 0.5f;
    private const float EngineStopGain = 0.002f;
    private const float EngineFadeSeconds = 0.5f;
    private const float HornFadeSeconds = 0.05f;
    private const float FastFadeSeconds = 0.04f;
    private const float AirBrakeReleaseSeconds = 1.0f;
    private const float CrashImpactThresholdMs = 4.17f;
    private const float CrashCooldownSeconds = 0.25f;
    private const int MaxDegradeReasons = 10;

    // P0 mount approximations on the vehicle-local frame (+Z forward, -X right). No verified locators
    // exist for these yet, so they are deliberately generic and documented in the debug report.
    private static readonly Vector3 EngineMountLocal = new(0f, 0.8f, -1.2f);
    private static readonly Vector3 HornMountLocal = new(0f, 0.95f, 2.4f);
    private static readonly Vector3 DoorMountLocal = new(-1.2f, 0.9f, 1.0f);
    private static readonly Vector3 BodyMountLocal = new(0f, 0.8f, 0f);
    // P3 generic motor mount (rear/under-floor axle area). Also a documented approximation.
    private static readonly Vector3 MotorMountLocal = new(0f, 0.45f, -2.0f);

    /// <summary>Generic motor-layer mix gain (the synth itself is not a vehicle-specific voice).</summary>
    private const float MotorGainDb = -2f;

    /// <summary>Generic load normalization for the motor synth: motor shaft torque / peak power.</summary>
    private const float MotorLoadReferenceTorqueNm = 2000f;
    private const float MotorLoadReferencePowerKw = 250f;

    private sealed class EngineLayerVoice {
        public CompiledEngineAudioLayer Config = null!;
        public AudioStreamPlayer3D Player = null!;
        public AudioStream? Stream;
        public float CurrentGain;
        public float CurrentPitch = 1f;

        public bool Available => Stream != null;
    }

    /// <summary>
    /// One legacy body/event sound instance. The original keeps one instance per SII slot and only
    /// starts/stops it; 2D slots use a non-positional player, 3D slots the positional one.
    /// </summary>
    private sealed class BodyVoice {
        public VehicleBodySoundKind Kind;
        public CompiledBodySound Sound = null!;
        public Node Player = null!;
        public AudioStream? Stream;
        public AudioVoiceTicket Ticket;

        public bool Is3D => Player is AudioStreamPlayer3D;
        public bool Available => Stream != null;
    }

    /// <summary>
    /// P3 电机层声部：<see cref="AudioStreamGenerator"/> + <see cref="AudioStreamPlayer3D"/> +
    /// 选定的 <see cref="IMotorSynth"/>（generic fallback 或 VVVF 异步电机后端），不需要任何 Profile
    /// 素材。只在帧里有权威电机数据时启动；BEV 只有这一层，混动与发动机层叠加。
    ///
    /// <para>与 <see cref="EngineGeneratorVoice"/> 相同的闭环补水策略（按真实容量水位 PushBuffer），
    /// 生成器 <c>PitchScale</c> 保持 1（转速/电气频率已进入 DSP），多普勒交给空间层。每 Tick 以
    /// <see cref="MotorSynthControl"/> 传入带符号 rpm、负载、电气量（f_e/slip/载波/励磁/电流）与
    /// 驱动/回收/滑行状态；具体后端在 block 边界平滑，不做每样本阶跃。</para>
    /// </summary>
    private sealed class MotorGeneratorVoice {
        private const int MaxBlocksPerTick = 4;

        private readonly Node3D _parent;
        private readonly string _bus;
        private readonly MotorAudioModel _backend;
        private readonly VvvfAudioProfile? _vvvfProfile;
        private readonly Vector3 _localPosition;
        private AudioStreamPlayer3D? _player;
        private AudioStreamGenerator? _generator;
        private AudioStreamGeneratorPlayback? _playback;
        private IMotorSynth? _synth;
        private VvvfMotorSynth? _vvvfSynth;
        private Vector2[] _block = Array.Empty<Vector2>();
        private int _capacityFrames;
        private int _targetQueuedFrames;
        private int _mixRate;
        private long _framesPushed;
        private double _renderedSeconds;

        public MotorGeneratorVoice(
            Node3D parent,
            string bus,
            MotorAudioModel backend,
            VvvfAudioProfile? vvvfProfile,
            Vector3 localPosition = default) {
            _parent = parent ?? throw new ArgumentNullException(nameof(parent));
            _bus = string.IsNullOrWhiteSpace(bus) ? "Master" : bus;
            _backend = backend;
            _vvvfProfile = vvvfProfile;
            _localPosition = localPosition;
        }

        public AudioStreamPlayer3D? Player => _player;
        public bool IsStarted { get; private set; }
        public bool IsPlaying => _player != null && GodotObject.IsInstanceValid(_player) && _player.Playing;
        public string LastError { get; private set; } = "";

        /// <summary>选定的合成后端（debug/测试用）。</summary>
        public string BackendName => _backend == MotorAudioModel.Vvvf ? "vvvf" : "generic";

        /// <summary>VVVF 后端实例（generic 后端时为 null，供调试读取实际载波/f_e）。</summary>
        public VvvfMotorSynth? VvvfSynth => _vvvfSynth;

        /// <summary>playback 就绪后测得的真实生成器容量帧。</summary>
        public int CapacityFrames => _capacityFrames;

        /// <summary>当前排队帧数近似（容量 − 空位）。</summary>
        public int QueuedFrames { get; private set; }

        /// <summary>生成器缓冲填充率 0..1。</summary>
        public float BufferFill01 =>
            _capacityFrames > 0 ? Math.Clamp(QueuedFrames / (float)_capacityFrames, 0f, 1f) : 0f;

        /// <summary><c>GetSkips()</c> 累计值（欠载次数）；取不到时保持上次值。</summary>
        public int SkipCount { get; private set; }

        /// <summary>上一次 Tick 观察到的 Skips 增量。</summary>
        public int SkipDelta { get; private set; }

        /// <summary>创建生成器并开始播放。失败返回 false（原因见 <see cref="LastError"/>），不抛异常。</summary>
        public bool Start(int mixRate, float bufferSeconds = 0.12f, int blockFrames = 512) {
            Stop();
            try {
                int rate = mixRate > 0 ? mixRate : 48000;
                rate = Math.Clamp(rate, 8000, 192000);
                int block = Math.Clamp(blockFrames, 64, 8192);

                _generator = new AudioStreamGenerator {
                    MixRateMode = AudioStreamGenerator.AudioStreamGeneratorMixRate.Custom,
                    MixRate = rate,
                    BufferLength = float.IsFinite(bufferSeconds)
                        ? Math.Clamp(bufferSeconds, 0.05f, 0.5f)
                        : 0.12f,
                };
                if (_backend == MotorAudioModel.Vvvf && _vvvfProfile != null) {
                    var vvvf = new VvvfMotorSynth(rate, _vvvfProfile);
                    _vvvfSynth = vvvf;
                    _synth = vvvf;
                } else {
                    _synth = new ElectricMotorFallbackSynth(rate);
                }
                _mixRate = rate;
                _block = new Vector2[block];

                _player ??= new AudioStreamPlayer3D {
                    Name = "MotorGenerator",
                    Position = _localPosition,
                    Bus = _bus,
                    MaxPolyphony = 1,
                    DopplerTracking = AudioStreamPlayer3D.DopplerTrackingEnum.Disabled,
                    UnitSize = 8f,
                    MaxDistance = 120f,
                    VolumeDb = -80f,
                };
                if (!_player.IsInsideTree()) {
                    _parent.AddChild(_player);
                }

                _player.Stop();
                _player.Stream = _generator;
                _playback = null;
                _capacityFrames = 0;
                _targetQueuedFrames = 0;
                IsStarted = true;
                LastError = "";
                _player.Play();
                return true;
            } catch (Exception e) {
                LastError = $"{e.GetType().Name}: {e.Message}";
                AudioWorld.WarnOnce("motorvoice-start:" + LastError,
                    $"{BackendName} motor generator failed to start: {LastError}");
                Stop();
                return false;
            }
        }

        /// <summary>
        /// 推进一个渲染帧：把控制量写入合成后端，再按容量水位补水；同时跟踪缓冲填充率与
        /// <c>GetSkips()</c> 欠载计数（取不到时静默保持上次值）。
        /// </summary>
        public void Tick(in MotorSynthControl control) {
            if (!IsStarted || _synth == null || _player == null || !GodotObject.IsInstanceValid(_player)) {
                return;
            }
            try {
                if (_playback == null) {
                    if (!_player.HasStreamPlayback()) {
                        if (!_player.Playing) {
                            LastError = "player stopped before playback was ready";
                            Stop();
                        }
                        return;
                    }
                    if (_player.GetStreamPlayback() is not AudioStreamGeneratorPlayback playback) {
                        LastError = "stream playback is not AudioStreamGeneratorPlayback";
                        Stop();
                        return;
                    }
                    _playback = playback;
                    _capacityFrames = Math.Max(0, playback.GetFramesAvailable());
                    _targetQueuedFrames = Math.Max(256, _capacityFrames / 2);
                }

                AudioStreamGeneratorPlayback? pb = _playback;
                if (pb == null || !GodotObject.IsInstanceValid(pb)) {
                    return;
                }

                _synth.SetControl(control);
                int capacity = _capacityFrames;
                int target = _targetQueuedFrames;
                int blockFrames = _block.Length;

                for (int i = 0; i < MaxBlocksPerTick; i++) {
                    int free = pb.GetFramesAvailable();
                    if (free <= 0) {
                        break;
                    }
                    int queued = capacity > 0 ? Math.Max(0, capacity - free) : 0;
                    QueuedFrames = queued;
                    if (queued >= target) {
                        break;
                    }
                    int frames = Math.Min(Math.Max(1, target - queued), Math.Min(blockFrames, free));
                    if (frames <= 0) {
                        break;
                    }
                    if (!pb.CanPushBuffer(frames)) {
                        break;
                    }
                    Span<float> interleaved = MemoryMarshal.Cast<Vector2, float>(_block.AsSpan(0, frames));
                    _synth.Render(interleaved);
                    if (!pb.PushBuffer(_block.AsSpan(0, frames))) {
                        break;
                    }
                    _framesPushed += frames;
                    if (_mixRate > 0) {
                        _renderedSeconds += frames / (double)_mixRate;
                    }
                }

                if (capacity > 0) {
                    QueuedFrames = Math.Clamp(capacity - Math.Max(0, pb.GetFramesAvailable()), 0, capacity);
                }
                UpdateSkipCounters(pb);
            } catch (Exception e) {
                LastError = $"{e.GetType().Name}: {e.Message}";
                AudioWorld.WarnOnce("motorvoice-tick:" + LastError,
                    $"{BackendName} motor generator tick failed: {LastError}");
                Stop();
            }
        }

        private void UpdateSkipCounters(AudioStreamGeneratorPlayback playback) {
            try {
                int skips = playback.GetSkips();
                SkipDelta = skips >= SkipCount ? skips - SkipCount : skips;
                SkipCount = skips;
            } catch {
                // GetSkips is diagnostic only; a failure must not stop the voice.
                SkipDelta = 0;
            }
        }

        /// <summary>停止、断开生成器流并丢弃 playback；可再次 Start。不抛异常。</summary>
        public void Stop() {
            IsStarted = false;
            try {
                if (_player != null && GodotObject.IsInstanceValid(_player)) {
                    _player.Stop();
                    _player.Stream = null;
                }
            } catch {
                // best effort teardown
            }
            _playback = null;
            _generator = null;
            _synth = null;
            _vvvfSynth = null;
            _capacityFrames = 0;
            _targetQueuedFrames = 0;
            QueuedFrames = 0;
            SkipDelta = 0;
        }

        /// <summary>清空合成器相位/滤波/噪声状态（重生/传送/恢复播放后调用）。不停止播放。</summary>
        public void ResetDsp() {
            _synth?.Reset();
            _renderedSeconds = 0.0;
        }

        public string BuildDebugLine() {
            int fillPct = (int)MathF.Round(BufferFill01 * 100f);
            return $"{BackendName}Motor started={IsStarted} playing={IsPlaying} cap={_capacityFrames}f" +
                   $" fill={fillPct}% pushed={_framesPushed}f rendered={_renderedSeconds:0.00}s" +
                   $" skips={SkipCount}(+{SkipDelta}) err='{LastError}'";
        }
    }

    private VehicleController? _vehicle;
    private AudioWorld? _world;
    private AudioWorld? _worldOverride;

    /// <summary>The world if it is still a valid Godot object (null during scene teardown).</summary>
    private AudioWorld? LiveWorld =>
        _world != null && GodotObject.IsInstanceValid(_world) ? _world : null;
    private CompiledVehicleAudioProfile? _profileOverride;
    private CompiledVehicleAudioProfile? _siiProfile;
    private string _siiProfileMessage = "";
    private CompiledVehicleAudioProfile? _profile;
    private PlayerVehicleAudioSource? _source;
    private EngineAudioModel? _engineModel;

    private readonly List<EngineLayerVoice> _layers = new();
    private readonly Dictionary<VehicleBodySoundKind, List<BodyVoice>> _bodyVoices = new();
    private readonly List<BodyVoice> _allBodyVoices = new();
    private readonly Random _random = new();
    private readonly List<string> _degradeReasons = new();
    private Node3D? _engineRoot;
    private AudioStreamPlayer3D? _hornPlayer;
    private AudioStream? _hornStream;
    private AudioStreamPlayer? _doorOpenPlayer;
    private AudioStreamPlayer? _doorClosePlayer;
    private AudioStream? _doorOpenStream;
    private AudioStream? _doorCloseStream;
    private EngineGeneratorVoice? _generatorVoice;
    private MotorGeneratorVoice? _motorVoice;
    private bool _motorCapable;
    private bool _motorOnly;
    private float _motorGain;
    private float _engineEnvelope;
    private bool _engineEnvelopeInitialized;
    private float _airBrakeDelay;
    private bool _airBrakeLatched;
    private float _crashCooldown;

    // P3.5 selectable motor sound backend (generic | vvvf). Resolution: BUSDRIVER_AUDIO_MODEL env
    // override > electrified definition/preset choice > Generic. Audio only: never feeds physics.
    private MotorAudioModel _motorBackend = MotorAudioModel.Generic;
    private string _motorBackendSource = "none";
    private string _motorBackendEnvValue = "";
    private VvvfAudioProfile? _vvvfProfile;
    private string _vvvfProfileStatus = "";
    private string _motorSynthStatus = "generic";

    private AudioVoiceTicket _primaryTicket;
    private AudioVoiceTicket _hornTicket;
    private AudioVoiceTicket _doorOpenTicket;
    private AudioVoiceTicket _doorCloseTicket;

    private PlaybackState _state = PlaybackState.Unbound;
    private string _stateReason = "";
    private VehicleAudioProfileLoadStatus _profileStatus;
    private string _profileMessage = "";
    private string _profileSource = "builtin";
    private VehicleAudioFrame _frame;
    private bool _hasFrame;
    private bool _initialized;
    private bool _disposed;
    private bool _muted;
    private bool _paused;
    private bool _pendingDiscontinuity;
    private float _hornGain;
    private float _hornHeldSeconds;
    private float _generatorGain;
    private float _voiceRetryTimer;
    private int _doorEventCount;
    private int _gearChangeEvents;
    private double _processSeconds;

    // ---------------------------------------------------------------- public API

    /// <summary>本车声音输入采集器（未初始化时为 null）。</summary>
    public PlayerVehicleAudioSource? Source => _source;

    /// <summary>当前编译后的声音配置（加载失败时仍是可用的内置回退配置）。</summary>
    public CompiledVehicleAudioProfile? Profile => _profile;

    /// <summary>配置来源状态。</summary>
    public VehicleAudioProfileLoadStatus ProfileStatus => _profileStatus;

    /// <summary>配置来源的一次性诊断文本。</summary>
    public string ProfileMessage => _profileMessage;

    /// <summary>配置来源："caller" / "env" / "sii" / "builtin"。</summary>
    public string ProfileSource => _profileSource;

    /// <summary>本车当前是否处于可听状态（headless 下不代表真的可听）。</summary>
    public bool IsAudible { get; private set; }

    /// <summary>状态机名称：Unbound/Loading/Priming/Audible/Virtualized/Releasing/Disposed。</summary>
    public string StateName => _state.ToString();

    /// <summary>当前状态的补充原因（空 = 正常）。</summary>
    public string StateReason => _stateReason;

    /// <summary>当前编译出的 legacy body/event 声部数量（SII 组预加载；无 body 组时为 0）。</summary>
    public int BodyVoiceCount => _allBodyVoices.Count;

    /// <summary>累计触发的 air-brake 一次性声次数（验收/诊断）。</summary>
    public int AirBrakePlayCount { get; private set; }

    /// <summary>某类 body/event 声部当前是否在播放（调试/验收）。</summary>
    public bool IsBodySoundPlaying(VehicleBodySoundKind kind) {        if (!_bodyVoices.TryGetValue(kind, out List<BodyVoice>? list)) {
            return false;
        }
        foreach (BodyVoice voice in list) {
            switch (voice.Player) {
                case AudioStreamPlayer player when player.Playing:
                    return true;
                case AudioStreamPlayer3D player3D when player3D.Playing:
                    return true;
            }
        }
        return false;
    }

    /// <summary>本控制器当前持有的声部数。</summary>
    public int ActiveVoiceCount {
        get {
            int count = 0;
            if (_primaryTicket.IsValid) {
                count++;
            }
            if (_hornTicket.IsValid) {
                count++;
            }
            if (_doorOpenTicket.IsValid) {
                count++;
            }
            if (_doorCloseTicket.IsValid) {
                count++;
            }
            foreach (BodyVoice voice in _allBodyVoices) {
                if (voice.Ticket.IsValid) {
                    count++;
                }
            }
            return count;
        }
    }

    /// <summary>模型平滑后的发动机转速（rpm）。</summary>
    public float EngineRpm { get; private set; }

    /// <summary>燃烧负载代理 0..1。</summary>
    public float CombustionLoad01 { get; private set; }

    /// <summary>发动机层最大线性增益（0..1，含淡入淡出）。</summary>
    public float LastEngineGain { get; private set; }

    /// <summary>发动机层音高倍率（1 = 原始）。</summary>
    public float LastEnginePitch { get; private set; } = 1f;

    /// <summary>P3 电机层：声学模型使用的电机转速（rpm，平滑前取步末权威值）。</summary>
    public float MotorRpm { get; private set; }

    /// <summary>P3 电机层：合成器负载代理 0..1（由 |扭矩|/|功率| 归一化，generic 口径）。</summary>
    public float MotorLoad01 { get; private set; }

    /// <summary>P3 电机层线性增益（0..1，含淡入淡出）。</summary>
    public float LastMotorGain => _motorGain;

    /// <summary>P3 电机层生成器是否已启动（BEV 在声音可用时应为 true）。</summary>
    public bool IsMotorVoiceStarted => _motorVoice is { IsStarted: true };

    /// <summary>P3 电机层播放器当前是否在播放。</summary>
    public bool IsMotorVoicePlaying => _motorVoice?.IsPlaying ?? false;

    /// <summary>P3 电机层是否可用（BEV/混动；柴油为 false，不创建电机声部）。</summary>
    public bool MotorLayerCapable => _motorCapable;

    /// <summary>
    /// 电机声音后端名（"generic" 或 "vvvf"）。柴油/无电机层时固定 generic。选择来源见
    /// <see cref="MotorAudioBackendSource"/>（env/definition/generic/none）。
    /// </summary>
    public string MotorAudioBackend => _motorBackend == MotorAudioModel.Vvvf ? "vvvf" : "generic";

    /// <summary>后端选择来源："env" | "definition" | "generic" | "none"（debug/测试）。</summary>
    public string MotorAudioBackendSource => _motorBackendSource;

    /// <summary>后端的合成器状态（generic / vvvf + profile 加载状态；失败原因也在其中）。</summary>
    public string MotorSynthStatus => _motorSynthStatus;

    /// <summary>当前驱动模型（Generic / ImVvvf），来自步末电机帧。</summary>
    public MotorDriveModel MotorDriveModelKind { get; private set; }

    /// <summary>定子电气频率（Hz）。VVVF 后端播放时取合成器平滑后的实际值，否则取控制量/回退估计。</summary>
    public float MotorElectricalFrequencyHz { get; private set; }

    /// <summary>载波/开关频率（Hz；0 = 无调制模型 / generic）。</summary>
    public float MotorCarrierFrequencyHz { get; private set; }

    /// <summary>调制方式（None/FixedCarrier/SynchronousPwm/SegmentedCarrier）。</summary>
    public MotorModulationMode MotorModulation { get; private set; }

    /// <summary>逆变器励磁/使能状态。</summary>
    public bool MotorExcitationEnabled { get; private set; }

    /// <summary>转差标幺（正 = 驱动，负 = 回收）。</summary>
    public float MotorSlip { get; private set; }

    /// <summary>磁通标幺（1 = 基速磁通）。</summary>
    public float MotorFluxPerUnit { get; private set; }

    /// <summary>定子电流估计（A RMS；仅 provenance 可用时有效，否则 0）。</summary>
    public float MotorStatorCurrentArms { get; private set; }

    /// <summary>该声部累计欠载次数（<c>AudioStreamGeneratorPlayback.GetSkips()</c>；取不到时保持上次值）。</summary>
    public int MotorVoiceUnderruns { get; private set; }

    /// <summary>电机生成器缓冲填充率 0..1（debug/HUD）。</summary>
    public float MotorBufferFill01 => _motorVoice?.BufferFill01 ?? 0f;

    /// <summary>
    /// VVVF 合成器的使能/励磁包络 0..1（generic 后端恒为 0）。用于验证零速励磁嗡鸣确实在合成，
    /// 而不只是播放器状态为 playing。
    /// </summary>
    public float MotorSynthEnvelope01 =>
        _motorVoice?.VvvfSynth is { } vvvfSynth
            ? MathF.Max(vvvfSynth.EnableEnvelope, vvvfSynth.HumEnvelope)
            : 0f;

    /// <summary>VVVF 配置加载状态（仅 vvvf 后端；未选择 vvvf 时为 "not selected"）。</summary>
    public string MotorVvvfProfileStatus => _vvvfProfile == null ? "not selected" : _vvvfProfileStatus;

    // ---------------------------------------------------------------------------------------------
    // TP3 drive-program / stage / acoustic-map telemetry (read-only; HUD and the program audio tests
    // read these). The physical layer is the authority; the audio layer only maps ids to timbres.
    // ---------------------------------------------------------------------------------------------

    /// <summary>本步可观察的驱动程序状态（Legacy / Loaded / InvalidFallback / Limited）。</summary>
    public DriveProgramStatus MotorProgramStatus { get; private set; }

    /// <summary>驱动程序 id（legacy 路径为 null）。</summary>
    public string? MotorProgramId { get; private set; }

    /// <summary>活动阶段 id（尚未分派 / legacy 路径为 null）。</summary>
    public string? MotorStageId { get; private set; }

    /// <summary>活动分支 id（尚未分派 / legacy 路径为 null）。</summary>
    public string? MotorBranchId { get; private set; }

    /// <summary>
    /// 声音层实际使用的声学映射 id：VVVF 合成器在播放时取合成器已应用的映射，否则取本步请求的映射
    /// （缺失映射时为请求 id；<see cref="MotorMissingStageMap"/> 标出回退）。
    /// </summary>
    public string? MotorAcousticMapId { get; private set; }

    /// <summary>活动阶段索引（无程序时为 0）。</summary>
    public int MotorStageIndex { get; private set; }

    /// <summary>是否有已加载的程序在执行（<see cref="MotorProgramStatus"/> == Loaded）。</summary>
    public bool MotorProgramActive { get; private set; }

    /// <summary>同步状态（Locked 才表示平均载波关系精确成立）。</summary>
    public SynchronizationState MotorSyncState { get; private set; }

    /// <summary>载波关系（异步 / 同步 / 不适用）。</summary>
    public MotorCarrierRelation MotorCarrierRelation { get; private set; }

    /// <summary>逆变器是否在合法调制（false 且 <see cref="MotorProgramActive"/> = 合法无载波阶段）。</summary>
    public bool MotorCarrierAvailable { get; private set; }

    /// <summary>请求载波是否被硬件范围钳位。</summary>
    public bool MotorCarrierLimited { get; private set; }

    /// <summary>请求的同步脉冲比 q（异步阶段为 0）。</summary>
    public float MotorRequestedPulseRatio { get; private set; }

    /// <summary>最近一次程序转换类型。</summary>
    public TractionTransitionKind MotorTransitionKind { get; private set; }

    /// <summary>最近一次程序转换进度 [0,1]。</summary>
    public float MotorTransitionProgress { get; private set; }

    /// <summary>有效运行工况（Disabled / ExcitedIdle / Motoring / Coasting / Regenerating / Faulted）。</summary>
    public ElectricOperatingMode MotorOperatingMode { get; private set; }

    /// <summary>电气工作区（由实现工作点判定）。</summary>
    public ElectricPowerRegion MotorPowerRegion { get; private set; }

    /// <summary>电压利用率（未限幅请求 / 可用电压；不可用时为 0，可大于 1）。</summary>
    public float MotorVoltageUtilization { get; private set; }

    /// <summary>阶段音色交叉进度（VVVF 合成器运行时；0 = 公共音色，1 = 映射完全生效）。</summary>
    public float MotorAcousticMapBlend01 { get; private set; }

    /// <summary>已应用的阶段音色切换次数（VVVF 合成器运行时）。</summary>
    public int MotorAcousticMapSwitchCount { get; private set; }

    /// <summary>是否发生过“请求的映射在 Profile 中不存在”的回退（一次性诊断，不影响物理）。</summary>
    public bool MotorMissingStageMap { get; private set; }

    /// <summary>最近一次缺失的声学映射 id（从未缺失时为 null）。</summary>
    public string? MotorMissingAcousticMapId { get; private set; }

    // ---------------------------------------------------------------------------------------------
    // TP4-TP7 reference modulation telemetry (read-only; HUD / VvvfProgramTest scene / smoke tests).
    // The physical layer owns pattern, phase anchor and voltage capability; the audio layer only
    // renders them (six-step/fold must sound without a carrier and never fabricate 4000 Hz).
    // ---------------------------------------------------------------------------------------------

    /// <summary>参考调制图案 id（legacy / 无图案时为 null）。</summary>
    public string? MotorPatternId { get; private set; }

    /// <summary>规范化调制种类（LegacyCarrier / AsynchronousPwm / SynchronousPwm / CornerFold / SixStep）。</summary>
    public ModulationKind MotorModulationKind { get; private set; }

    /// <summary>图案相位锁定证据（PhaseAnchored 才表示图案事件由共享电气相位导出）。</summary>
    public PatternLockState MotorPatternLock { get; private set; }

    /// <summary>每桥臂每电气周期高电平脉冲数（1 = 单脉冲/六步；0 = 异步载波）。</summary>
    public int MotorPulseNumber { get; private set; }

    /// <summary>每桥臂实际开关边沿率（Hz；六步为 2·|f_e|，不是三角载波）。</summary>
    public float MotorEdgesPerLegHz { get; private set; }

    /// <summary>实际折角（rad；非折角/六步终端为 0）。</summary>
    public float MotorFoldAngleRad { get; private set; }

    /// <summary>共享电气相位锚点（rad [0,2π)）。</summary>
    public float MotorElectricalPhaseRad { get; private set; }

    /// <summary>实际基波线间 RMS 电压（V；不可用时 0）。</summary>
    public float MotorActualFundamentalV { get; private set; }

    /// <summary>当前调制模式的基波线间 RMS 电压能力（V；不可用时 0）。</summary>
    public float MotorAvailableFundamentalV { get; private set; }

    /// <summary>未限幅基波线间 RMS 电压需求（V；不可用时 0）。</summary>
    public float MotorVoltageDemandV { get; private set; }

    /// <summary>调制限制原因位标志（0 = 精确执行）。</summary>
    public ModulationLimitReason MotorModulationLimit { get; private set; }

    /// <summary>固定幅值波形与电压需求/磁通不兼容（物理层会回退；声音只读取）。</summary>
    public bool MotorVoltageIncompatible { get; private set; }

    /// <summary>载波过渡策略（Slew / Step / PhaseBoundary）。</summary>
    public CarrierTransitionKind MotorCarrierTransition { get; private set; }

    /// <summary>合成立即应用的有意载波跳变次数（VVVF 合成器运行时；程序 B 500→175 Hz）。</summary>
    public int MotorCarrierStepAppliedCount { get; private set; }

    /// <summary>合成器有界相位锚点修正次数（只读诊断；从不 Reset 合成器）。</summary>
    public int MotorPhaseAnchorCorrections { get; private set; }

    /// <summary>合成器当前渲染的图案 id（以合成器实际状态为准；无图案时为 null）。</summary>
    public string? MotorPatternIdInUse { get; private set; }

    /// <summary>电机声音后端选择的环境变量名（显式调试/AB 覆盖）。</summary>
    public const string MotorAudioModelEnvVariable = "BUSDRIVER_AUDIO_MODEL";

    /// <summary>
    /// 纯函数形式的后端选择（可单测，不依赖场景/车辆）：环境变量（trim、大小写不敏感）
    /// <c>generic</c>/<c>vvvf</c> 优先；空值用已配置值；非法值告警一次并回退已配置值。
    /// </summary>
    public static MotorAudioModel ResolveMotorAudioModelForTest(MotorAudioModel configured, string? envValue) {
        if (string.IsNullOrWhiteSpace(envValue)) {
            return configured;
        }
        string trimmed = envValue.Trim();
        if (trimmed.Equals("vvvf", StringComparison.OrdinalIgnoreCase)) {
            return MotorAudioModel.Vvvf;
        }
        if (trimmed.Equals("generic", StringComparison.OrdinalIgnoreCase)) {
            return MotorAudioModel.Generic;
        }
        AudioWorld.WarnOnce("motor-audio-model-invalid:" + trimmed,
            $"BUSDRIVER_AUDIO_MODEL='{trimmed}' is not 'generic' or 'vvvf'; using configured '{configured}'");
        return configured;
    }

    /// <summary>
    /// 车辆配置里声明的电机声音后端：BEV/hybrid 的 <c>Definition.AudioModel</c>；若定义拷贝未透传该
    /// 字段（当前 hybrid <c>ToHybridDefinition</c> 与 BEV 侧 <c>ToDefinition</c> 都会丢 AudioModel），
    /// 回退到车辆 preset 的同一个配置项，保证 config 的 <c>audio_model=vvvf</c> 真正生效；柴油/无电机
    /// 层 = Generic。
    /// </summary>
    private static MotorAudioModel ResolveConfiguredMotorAudioModel(VehicleController vehicle) {
        ElectrifiedPowertrainPreset? preset = vehicle.Preset?.Electrified;
        ElectricPowertrain? electric = vehicle.Electric;
        if (electric != null) {
            MotorAudioModel model = electric.Definition.AudioModel;
            if (model == MotorAudioModel.Generic && preset != null) {
                return preset.AudioModel;
            }
            return model;
        }
        HybridPowertrain? hybrid = vehicle.Hybrid;
        if (hybrid != null) {
            MotorAudioModel model = hybrid.Definition.AudioModel;
            if (model == MotorAudioModel.Generic && preset != null) {
                return preset.AudioModel;
            }
            return model;
        }
        return preset?.AudioModel ?? MotorAudioModel.Generic;
    }

    private static string ReadMotorAudioModelEnv() {
        try {
            return System.Environment.GetEnvironmentVariable(MotorAudioModelEnvVariable) ?? "";
        } catch {
            return "";
        }
    }

    /// <summary>喇叭循环当前是否在播放。</summary>
    public bool IsHornPlaying { get; private set; }

    /// <summary>已消费的开关门事件数。</summary>
    public int DoorEventCount => _doorEventCount;

    /// <summary>已采集的物理步数（来自 source）。</summary>
    public int CaptureCount => _source != null ? (int)Math.Min(_source.CaptureCount, int.MaxValue) : 0;

    /// <summary>已消费的挡位变化事件数。</summary>
    public int GearChangeEventCount => _gearChangeEvents;

    /// <summary>发动机声音层数量（Profile 中的层数，含缺素材的层）。</summary>
    public int EngineLayerCount => _layers.Count;

    /// <summary>第 <paramref name="index"/> 层的配置 Id（越界返回空串）。</summary>
    public string GetEngineLayerId(int index) =>
        index >= 0 && index < _layers.Count ? _layers[index].Config.Id : "";

    /// <summary>第 <paramref name="index"/> 层当前线性增益（含播放层淡入淡出；越界 = 0）。</summary>
    public float GetEngineLayerGain(int index) =>
        index >= 0 && index < _layers.Count ? _layers[index].CurrentGain : 0f;

    /// <summary>第 <paramref name="index"/> 层当前播放音高倍率（越界 = 1）。</summary>
    public float GetEngineLayerPitch(int index) =>
        index >= 0 && index < _layers.Count ? _layers[index].CurrentPitch : 1f;

    /// <summary>第 <paramref name="index"/> 层素材是否可用（VFS 中存在且解码成功）。</summary>
    public bool IsEngineLayerAvailable(int index) =>
        index >= 0 && index < _layers.Count && _layers[index].Available;

    /// <summary>第 <paramref name="index"/> 层播放器当前是否在播放。</summary>
    public bool IsEngineLayerPlaying(int index) =>
        index >= 0 && index < _layers.Count
        && _layers[index].Player != null
        && GodotObject.IsInstanceValid(_layers[index].Player)
        && _layers[index].Player.Playing;

    /// <summary>发动机各层单行状态（值与 <see cref="BuildDebugReport"/> 的 engineLayers 段一致）。</summary>
    public string BuildLayerDebugLine() {
        var sb = new StringBuilder(160);
        for (int i = 0; i < _layers.Count; i++) {
            EngineLayerVoice voice = _layers[i];
            if (i > 0) {
                sb.Append(" | ");
            }
            sb.Append(voice.Config.Id.Length > 0 ? voice.Config.Id : $"layer{i}")
              .Append('(').Append(voice.Config.Kind).Append(')')
              .Append(voice.Available ? " ok" : " missing")
              .Append(" gain=").Append(voice.CurrentGain.ToString("0.000"))
              .Append(" pitch=").Append(voice.CurrentPitch.ToString("0.000"))
              .Append(IsEngineLayerPlaying(i) ? " PLAY" : " stop");
        }
        return sb.ToString();
    }

    /// <summary>
    /// 为一辆车创建并挂接声音控制器（幂等：已有则返回现有实例）。仅应在非挂车、有发动机的车辆上调用；
    /// 任何失败都由 <see cref="VehicleLoader"/> 外层 try/catch 兜底，不影响车辆加载。
    /// </summary>
    public static VehicleAudioController? Attach(
        VehicleController vehicle,
        AudioWorld? world = null,
        CompiledVehicleAudioProfile? profileOverride = null,
        CompiledVehicleAudioProfile? siiProfile = null,
        string siiProfileMessage = "") {
        if (vehicle == null || !GodotObject.IsInstanceValid(vehicle)) {
            return null;
        }
        VehicleAudioController? existing = Find(vehicle);
        if (existing != null) {
            if (world != null && existing._worldOverride == null) {
                existing._worldOverride = world;
            }
            return existing;
        }
        var controller = new VehicleAudioController {
            Name = "VehicleAudio",
            _vehicle = vehicle,
            _worldOverride = world,
            _profileOverride = profileOverride,
            _siiProfile = siiProfile,
            _siiProfileMessage = siiProfileMessage ?? "",
        };
        vehicle.AddChild(controller);
        return controller;
    }

    /// <summary>查找某车辆上的声音控制器。</summary>
    public static VehicleAudioController? Find(VehicleController vehicle) {
        if (vehicle == null || !GodotObject.IsInstanceValid(vehicle)) {
            return null;
        }
        foreach (Node child in vehicle.GetChildren()) {
            if (child is VehicleAudioController controller) {
                return controller;
            }
        }
        return null;
    }

    /// <summary>
    /// 世界纪元变化（世界重建/切换）：重建 source 实体键并标记不连续。由
    /// <see cref="AudioWorld.SetWorldEpoch"/> 广播，外部一般不需要直接调用。
    /// </summary>
    internal void OnWorldEpochChanged(int worldEpoch) {
        if (_disposed) {
            return;
        }
        try {
            if (_vehicle != null && GodotObject.IsInstanceValid(_vehicle) && _world != null) {
                _source?.Dispose();
                _source = new PlayerVehicleAudioSource(
                    _vehicle,
                    new AudioEntityKey(VehicleAudioSourceKind.PlayerVehicle, worldEpoch,
                        _world.AllocateEntityId(), 0));
            }
        } catch (Exception e) {
            AudioWorld.WarnOnce("ctrl-epoch:" + GetInstanceId(), $"audio source re-key failed: {e.Message}");
        }
        MarkDiscontinuity($"world epoch {worldEpoch}");
    }

    /// <summary>标记不连续（传送/重生/世界重建）：重建平滑基准、丢弃待播瞬态、按当前状态重定喇叭。</summary>
    public void MarkDiscontinuity(string reason) {
        if (_disposed) {
            return;
        }
        _pendingDiscontinuity = true;
        try {
            _source?.MarkDiscontinuity(reason);
        } catch (Exception e) {
            AudioWorld.WarnOnce("ctrl-disc:" + GetInstanceId(), $"MarkDiscontinuity failed: {e.Message}");
        }
    }

    /// <summary>
    /// Crash/impact sound. Mirrors the original threshold (15 km/h) and 0.25 s contact lock; the
    /// variant is picked from the three crash arrays. Called by the capture source on body contact.
    /// </summary>
    public void PlayCrash(float impactSpeedMs) {
        if (!float.IsFinite(impactSpeedMs) || impactSpeedMs < CrashImpactThresholdMs) {
            return;
        }
        if (_crashCooldown > 0f) {
            return;
        }
        _crashCooldown = CrashCooldownSeconds;
        VehicleBodySoundKind[] candidates = {
            VehicleBodySoundKind.CrashMetal,
            VehicleBodySoundKind.CrashSoft,
            VehicleBodySoundKind.CrashScratch,
        };
        VehicleBodySoundKind kind = candidates[_random.Next(candidates.Length)];
        TryPlayBody(kind);
        // The original collision path can fire a second array for a heavier hit.
        if (impactSpeedMs > 10f) {
            TryPlayBody(candidates[_random.Next(candidates.Length)]);
        }
    }

    /// <summary>Passenger stop-request bell (2D one-shot).</summary>
    public void PlayStopRequest() => TryPlayBody(VehicleBodySoundKind.StopRequest);

    /// <summary>Next-stop announcement (2D one-shot).</summary>
    public void PlayNextStop() => TryPlayBody(VehicleBodySoundKind.NextStop);

    /// <summary>Current-stop announcement (2D one-shot).</summary>
    public void PlayCurrentStop() => TryPlayBody(VehicleBodySoundKind.CurrentStop);

    /// <summary>Money/passenger-count jingle (2D one-shot).</summary>
    public void PlayMoney() => TryPlayBody(VehicleBodySoundKind.Money);

    /// <summary>Positive/negative score jingle (2D one-shot).</summary>
    public void PlayBonus(bool plus) =>
        TryPlayBody(plus ? VehicleBodySoundKind.PlusBonus : VehicleBodySoundKind.MinusBonus);

    /// <summary>Passenger boarding reaction (one-shot; the SII sample is looped in the original).</summary>
    public void PlayPassengerEnter() => TryPlayBody(VehicleBodySoundKind.PassengerEnter);

    /// <summary>Passenger happy/unhappy reaction (one-shot).</summary>
    public void PlayPassengerReaction(bool happy) =>
        TryPlayBody(happy ? VehicleBodySoundKind.PassengerHappy : VehicleBodySoundKind.PassengerUnhappy);

    /// <summary>Passenger scream (2D one-shot, used by accidents).</summary>
    public void PlayPassengerScream() => TryPlayBody(VehicleBodySoundKind.PassengerScream);

    /// <summary>静音/取消静音（与暂停独立；静音时释放播放并虚拟化）。</summary>
    public void SetMuted(bool muted) {
        if (_muted == muted) {
            return;
        }
        _muted = muted;
        if (muted) {
            IsAudible = false;
            SetState(PlaybackState.Virtualized, "muted");
            // Muting means silence: do not let a door/body one-shot keep sounding.
            StopDoorPlayback(true);
            StopBodyPlayback(true);
        } else {
            SetState(PlaybackState.Priming, "unmuted");
        }
    }

    /// <summary>多行调试报告：状态、profile、模型、各层播放器、喇叭/门/生成器、降级原因。</summary>
    public string BuildDebugReport() {
        var sb = new StringBuilder(384);
        string vehicleName = _vehicle != null && GodotObject.IsInstanceValid(_vehicle) ? _vehicle.Name : "<freed>";
        sb.Append("VehicleAudio[").Append(vehicleName).Append("] state=").Append(StateName);
        if (_stateReason.Length > 0) {
            sb.Append(" reason='").Append(_stateReason).Append('\'');
        }
        sb.Append(" audible=").Append(IsAudible)
          .Append(" muted=").Append(_muted)
          .Append(" paused=").Append(_paused)
          .Append(" voices=").Append(ActiveVoiceCount)
          .Append(" captures=").Append(CaptureCount)
          .Append(" doorEvents=").Append(_doorEventCount)
          .Append(" gearEvents=").Append(_gearChangeEvents)
          .Append(" t=").Append(_processSeconds.ToString("0.0")).Append('s')
          .AppendLine();

        CompiledVehicleAudioProfile? profile = _profile;
        if (profile != null) {
            sb.Append("  profile=").Append(profile.ProfileId)
              .Append(" status=").Append(_profileStatus)
              .Append(" source=").Append(_profileSource)
              .Append(" fidelity=").Append(profile.Fidelity)
              .Append(" layers=").Append(profile.Engine.Layers.Count)
              .Append(" fallback=").Append(profile.AllowGenericEngineFallback)
              .Append(" msg='").Append(_profileMessage).Append('\'').AppendLine();
        }

        sb.Append("  model: rpm=").Append(EngineRpm.ToString("0"))
          .Append(" load=").Append(CombustionLoad01.ToString("0.000"))
          .Append(" overrun=").Append(_engineModel?.OverrunLoad01.ToString("0.000") ?? "-")
          .Append(" exhaust=").Append(_engineModel?.ExhaustBrakeLoad01.ToString("0.000") ?? "-")
          .Append(" shaftW=").Append(_engineModel?.ShaftPowerW.ToString("0") ?? "-")
          .Append(" gain=").Append(LastEngineGain.ToString("0.000"))
          .Append(" pitch=").Append(LastEnginePitch.ToString("0.000")).AppendLine();

        sb.Append("  engineLayers: ");
        if (_layers.Count == 0) {
            sb.Append("(none)");
        }
        for (int i = 0; i < _layers.Count; i++) {
            EngineLayerVoice voice = _layers[i];
            if (i > 0) {
                sb.Append(" | ");
            }
            sb.Append(voice.Config.Id.Length > 0 ? voice.Config.Id : $"layer{i}")
                 .Append('(').Append(voice.Config.Kind).Append(')')
                 .Append(voice.Available ? " ok" : " missing")
                 .Append(" gain=").Append(voice.CurrentGain.ToString("0.000"))
                 .Append(" pitch=").Append(voice.CurrentPitch.ToString("0.000"))
                 .Append(voice.Player.Playing ? " PLAY" : " stop");
        }
        sb.AppendLine();

        sb.Append("  horn=").Append(IsHornPlaying)
          .Append(" held=").Append(_frame.HornHeld)
          .Append(" gain=").Append(_hornGain.ToString("0.000"))
          .Append(" stream=").Append(_hornStream != null ? "ok" : "missing")
          .Append(" holdTimer=").Append(_hornHeldSeconds.ToString("0.00"))
          .AppendLine();
        sb.Append("  doors: openEvents=").Append(_doorEventCount)
          .Append(" openStream=").Append(_doorOpenStream != null ? "ok" : "missing")
          .Append(" closeStream=").Append(_doorCloseStream != null ? "ok" : "missing")
          .Append(" openPlaying=").Append(_doorOpenPlayer?.Playing == true)
          .Append(" closePlaying=").Append(_doorClosePlayer?.Playing == true)
          .AppendLine();
        if (_generatorVoice != null) {
            sb.Append("  ").Append(_generatorVoice.BuildDebugLine()).AppendLine();
        }
        if (_motorCapable) {
            sb.Append("  motor: backend=").Append(MotorAudioBackend)
              .Append(" source=").Append(_motorBackendSource)
              .Append(" drive=").Append(MotorDriveModelKind)
              .Append(" rpm=").Append(MotorRpm.ToString("0"))
              .Append(" load=").Append(MotorLoad01.ToString("0.000"))
              .Append(" gain=").Append(_motorGain.ToString("0.000"))
              .Append(" f_e=").Append(MotorElectricalFrequencyHz.ToString("0.0")).Append("Hz")
              .Append(" carrier=").Append(MotorCarrierFrequencyHz.ToString("0")).Append("Hz")
              .Append(" mode=").Append(MotorModulation)
              .Append(" slip=").Append(MotorSlip.ToString("0.0000"))
              .Append(" flux=").Append(MotorFluxPerUnit.ToString("0.00"))
              .Append(" exc=").Append(MotorExcitationEnabled)
              .Append(" current=").Append(MotorStatorCurrentArms.ToString("0.0")).Append('A')
              .Append('(').Append(_frame.Motor.CurrentProvenance).Append(')')
              .Append(" underruns=").Append(MotorVoiceUnderruns)
              .Append(" fill=").Append((int)MathF.Round(MotorBufferFill01 * 100f)).Append('%')
              .Append(" frameAvailable=").Append(_frame.Motor.IsAvailable)
              .Append(" state=").Append(_frame.Motor.State)
              .Append(" playing=").Append(IsMotorVoicePlaying)
              .AppendLine();
            sb.Append("  motorProgram: status=").Append(MotorProgramStatus)
              .Append(" id=").Append(MotorProgramId ?? "-")
              .Append(" branch=").Append(MotorBranchId ?? "-")
              .Append(" stage=").Append(MotorStageId ?? "-")
              .Append(" stageIndex=").Append(MotorStageIndex)
              .Append(" active=").Append(MotorProgramActive)
              .Append(" mode=").Append(MotorOperatingMode)
              .Append(" region=").Append(MotorPowerRegion)
              .Append(" sync=").Append(MotorSyncState)
              .Append(" relation=").Append(MotorCarrierRelation)
              .Append(" carrierAvailable=").Append(MotorCarrierAvailable)
              .Append(" carrierLimited=").Append(MotorCarrierLimited)
              .Append(" q=").Append(MotorRequestedPulseRatio.ToString("0.###"))
              .Append(" transition=").Append(MotorTransitionKind)
              .Append('(').Append(MotorTransitionProgress.ToString("0.00")).Append(')')
              .Append(" vUtil=").Append(MotorVoltageUtilization.ToString("0.00"))
              .AppendLine();
            sb.Append("  motorAcousticMap: id=").Append(MotorAcousticMapId ?? "-")
              .Append(" blend=").Append(MotorAcousticMapBlend01.ToString("0.00"))
              .Append(" switches=").Append(MotorAcousticMapSwitchCount)
              .Append(" missing=").Append(MotorMissingStageMap)
              .Append(" missingId=").Append(MotorMissingAcousticMapId ?? "-")
              .AppendLine();
            sb.Append("  motorPattern: kind=").Append(MotorModulationKind)
              .Append(" id=").Append(MotorPatternIdInUse ?? MotorPatternId ?? "-")
              .Append(" lock=").Append(MotorPatternLock)
              .Append(" pulses=").Append(MotorPulseNumber)
              .Append(" edgesLeg=").Append(MotorEdgesPerLegHz.ToString("0")).Append("Hz")
              .Append(" fold=").Append((MotorFoldAngleRad * 180f / MathF.PI).ToString("0.0")).Append("deg")
              .Append(" phase=").Append(MotorElectricalPhaseRad.ToString("0.000"))
              .Append(" anchorCorr=").Append(MotorPhaseAnchorCorrections)
              .Append(" carrierStep=").Append(MotorCarrierStepAppliedCount)
              .Append(" Vfund=").Append(MotorActualFundamentalV.ToString("0")).Append('/')
              .Append(MotorAvailableFundamentalV.ToString("0")).Append('/')
              .Append(MotorVoltageDemandV.ToString("0")).Append('V')
              .Append(" vIncompat=").Append(MotorVoltageIncompatible)
              .Append(" limit=").Append(MotorModulationLimit)
              .Append(" transition=").Append(MotorCarrierTransition)
              .AppendLine();
            sb.Append("  motorSynth: '").Append(_motorSynthStatus).Append('\'');
            if (_vvvfProfile != null) {
                sb.Append(" vvvfProfile=").Append(MotorVvvfProfileStatus);
            }
            sb.AppendLine();
            if (_motorVoice != null) {
                sb.Append("  ").Append(_motorVoice.BuildDebugLine()).AppendLine();
            }
        }
        if (_degradeReasons.Count > 0) {
            sb.Append("  degraded: ").Append(string.Join("; ", _degradeReasons)).AppendLine();
        }
        sb.AppendLine("  limits: headless Dummy driver has no physical audio output (captured-PCM/mixing and " +
                      "continuous consumption were observed in this environment; real-device " +
                      "audibility/latency are unverified); 3D players need a current Camera3D listener " +
                      "(AudioListener3D-only produced silence); mount points are generic P0/P3 approximations " +
                      "(engine/horn/door/motor), not verified locators; the motor layer is a generic/VVVF " +
                      "project synth, not a vehicle-specific motor sound.");
        return sb.ToString();
    }

    // ---------------------------------------------------------------- lifecycle

    public override void _Ready() {
        ProcessMode = ProcessModeEnum.Always;
        Initialize();
    }

    public override void _Process(double delta) {
        if (_disposed || _state is PlaybackState.Disposed or PlaybackState.Releasing) {
            return;
        }
        float dt = (float)Math.Clamp(delta, 0.0005, 0.1);
        _processSeconds += dt;
        try {
            UpdatePause(dt);
            if (LiveWorld == null) {
                _world = _worldOverride ?? AudioWorld.EnsureFor(this);
            }
            DrainEvents();
            CaptureFrame();
            if (_state == PlaybackState.Loading) {
                return;
            }
            UpdateEngineModel(dt);
            UpdatePlaybackState(dt);
            bool allow = IsAudible && !_paused && !_muted && LiveWorld is { } liveWorld && liveWorld.IsUsable();
            UpdateEnginePlayers(dt, allow);
            UpdateHorn(dt, allow);
            UpdateBodyState(dt, allow);
            UpdateGenerator(dt, allow);
            UpdateMotor(dt, allow);
            MaybeReleasePrimaryVoice();
        } catch (Exception e) {
            AudioWorld.WarnOnce("ctrl-process:" + GetInstanceId(), $"audio controller process failed (vehicle muted): {e.Message}");
            IsAudible = false;
            SetState(PlaybackState.Virtualized, "process error");
            StopAllPlayback(true);
        }
    }

    public override void _ExitTree() {
        if (_disposed) {
            return;
        }
        _disposed = true;
        _state = PlaybackState.Releasing;
        try {
            StopAllPlayback(true);
            _source?.Dispose();
            _source = null;
            if (LiveWorld is { } world) {
                world.UnregisterController(this);
                world.ReleaseVoicesForOwner(this);
            }
            _world = null;
            _engineModel = null;
            _layers.Clear();
            _state = PlaybackState.Disposed;
        } catch (Exception e) {
            AudioWorld.WarnOnce("ctrl-exit:" + GetInstanceId(), $"audio controller teardown failed: {e.Message}");
            _state = PlaybackState.Disposed;
        }
    }

    private void Initialize() {
        if (_initialized) {
            return;
        }
        _initialized = true;
        try {
            _state = PlaybackState.Loading;
            _vehicle ??= GetParent() as VehicleController;
            if (_vehicle == null) {
                SetState(PlaybackState.Unbound, "not attached to a VehicleController");
                return;
            }

            // P3 capability: BEV/hybrid get the generic motor layer. A battery-electric profile is
            // motor-only: it must not build diesel layers or the generic diesel fallback.
            _motorOnly = IsBatteryElectricVehicle(_vehicle);
            _motorCapable = _motorOnly
                            || _vehicle.Electric != null
                            || _vehicle.Hybrid != null
                            || _vehicle.Preset?.Electrified != null;

            // P3.5 selectable motor sound backend: env override > configured definition/preset > generic.
            // The VVVF profile is loaded exactly once per controller (missing/invalid data falls back to
            // the built-in default and the loader status is kept for debug/HUD/tests).
            _motorBackendEnvValue = ReadMotorAudioModelEnv();
            if (_motorCapable) {
                MotorAudioModel configured = ResolveConfiguredMotorAudioModel(_vehicle);
                _motorBackend = ResolveMotorAudioModelForTest(configured, _motorBackendEnvValue);
                string trimmedEnv = _motorBackendEnvValue.Trim();
                bool envValid = trimmedEnv.Equals("generic", StringComparison.OrdinalIgnoreCase)
                                || trimmedEnv.Equals("vvvf", StringComparison.OrdinalIgnoreCase);
                _motorBackendSource = envValid
                    ? "env"
                    : configured == MotorAudioModel.Vvvf ? "definition" : "generic";
                if (_motorBackend == MotorAudioModel.Vvvf) {
                    _vvvfProfile = VvvfAudioProfileLoader.Load(
                        GamePaths.Vfs, VvvfAudioProfileLoader.DefaultVfsPath, out _vvvfProfileStatus);
                    _motorSynthStatus = $"vvvf ({_vvvfProfileStatus})";
                } else {
                    _motorSynthStatus = "generic";
                }
            } else {
                _motorBackend = MotorAudioModel.Generic;
                _motorBackendSource = "none";
                _motorSynthStatus = "generic (no motor layer)";
            }

            _world = _worldOverride ?? AudioWorld.EnsureFor(this);
            _world.RegisterController(this);
            ProcessMode = ProcessModeEnum.Always;

            VehicleAudioProfileLoadResult result = LoadProfile(out _profileSource);
            _profile = result.Profile;
            _profileStatus = result.Status;
            _profileMessage = result.Message;
            _source = new PlayerVehicleAudioSource(
                _vehicle,
                new AudioEntityKey(VehicleAudioSourceKind.PlayerVehicle, _world.WorldEpoch,
                    _world.AllocateEntityId(), 0));

            BuildVoices();
            SetState(PlaybackState.Priming, "");
            if (AudioWorld.LogEnabled) {
                GD.Print($"[VehicleAudio] {_vehicle.Name}: profile={_profile.ProfileId} status={_profileStatus} " +
                         $"profileSource={_profileSource} layers={_layers.Count} " +
                         $"audibleCapable={HasPlayableEngineSource()} " +
                         $"motorBackend={MotorAudioBackend} source={_motorBackendSource} " +
                         $"motorSynth='{_motorSynthStatus}' msg='{_profileMessage}'");
            }
        } catch (Exception e) {
            AudioWorld.WarnOnce("ctrl-init:" + GetInstanceId(), $"audio controller init failed (vehicle keeps loading): {e.Message}");
            SetState(PlaybackState.Virtualized, "init failed");
        }
    }

    private VehicleAudioProfileLoadResult LoadProfile(out string source) {
        if (_profileOverride != null) {
            source = "caller";
            return new VehicleAudioProfileLoadResult {
                Profile = _profileOverride,
                Status = VehicleAudioProfileLoadStatus.LoadedFromVfs,
                Message = "profile override supplied by caller",
                VfsPath = "",
            };
        }
        string? profileId = null;
        try {
            string? env = System.Environment.GetEnvironmentVariable("BUSDRIVER_AUDIO_PROFILE");
            if (!string.IsNullOrWhiteSpace(env)) {
                profileId = env.Trim();
            }
        } catch {
            profileId = null;
        }
        if (profileId != null) {
            // Explicit debug/test override always wins over the per-vehicle SII group.
            source = "env";
            return VehicleAudioProfile.Load(GamePaths.Vfs, profileId);
        }
        if (_siiProfile != null) {
            source = "sii";
            return new VehicleAudioProfileLoadResult {
                Profile = _siiProfile,
                Status = VehicleAudioProfileLoadStatus.LoadedFromSii,
                Message = string.IsNullOrWhiteSpace(_siiProfileMessage)
                    ? $"compiled from vehicle SII sound group '{_siiProfile.ProfileId}'"
                    : _siiProfileMessage,
                VfsPath = "",
            };
        }
        source = "builtin";
        return VehicleAudioProfile.Load(GamePaths.Vfs, null);
    }

    private void BuildVoices() {
        if (_profile == null || _world == null) {
            return;
        }
        CompiledVehicleAudioProfile profile = _profile;
        string bus = AudioWorld.VehiclesBusName;

        if (_motorOnly) {
            // Battery-electric: the diesel loop layers and the generic diesel fallback must not exist,
            // otherwise a BEV would fabricate a combustion idle (P1 rule). Only horn/door body sounds
            // and the P3 motor layer remain.
            AddDegradeReason("battery-electric powertrain: diesel engine layers/fallback disabled");
        } else {
            _engineModel = new EngineAudioModel(profile.Engine);
            _engineRoot = new Node3D { Name = "EngineMount", Position = EngineMountLocal };
            AddChild(_engineRoot);

            for (int i = 0; i < profile.Engine.Layers.Count; i++) {
                CompiledEngineAudioLayer layer = profile.Engine.Layers[i];
                AudioStream? stream = ResolveSampleStream(layer.SampleId, null, $"engine layer {layer.Id}");
                _engineModel.SetLayerAvailable(i, stream != null);
                var player = new AudioStreamPlayer3D {
                    Name = $"EngineLayer{i}",
                    Bus = bus,
                    Stream = stream,
                    VolumeDb = -80f,
                    PitchScale = 1f,
                    MaxPolyphony = 1,
                    DopplerTracking = AudioStreamPlayer3D.DopplerTrackingEnum.Disabled,
                    UnitSize = 20f,
                    MaxDistance = 40f,
                };
                _engineRoot.AddChild(player);
                _layers.Add(new EngineLayerVoice { Config = layer, Player = player, Stream = stream });
            }
        }

        // Horn sustain loop.
        if (!string.IsNullOrEmpty(profile.Horn.SampleId)) {
            _hornStream = ResolveSampleStream(profile.Horn.SampleId, true, "horn");
            if (_hornStream != null) {
                _hornPlayer = new AudioStreamPlayer3D {
                    Name = "Horn",
                    Position = HornMountLocal,
                    Bus = bus,
                    Stream = _hornStream,
                    VolumeDb = -80f,
                    PitchScale = 1f,
                    MaxPolyphony = 1,
                    DopplerTracking = AudioStreamPlayer3D.DopplerTrackingEnum.Disabled,
                    UnitSize = 20f,
                    MaxDistance = 40f,
                };
                AddChild(_hornPlayer);
            }
        }
        if (_hornStream == null) {
            AddDegradeReason("horn sample unavailable -> horn silent");
        }

        // Door one-shots (open/close).
        (_doorOpenStream, _doorOpenPlayer) = CreateDoorVoice(profile.Door.OpenSampleId, "DoorOpen");
        (_doorCloseStream, _doorClosePlayer) = CreateDoorVoice(profile.Door.CloseSampleId, "DoorClose");

        BuildBodyVoices();

        // Optional generic synth fallback when every engine loop sample is missing (diesel/hybrid
        // only; the BEV is handled exclusively by the motor layer).
        if (!_motorOnly) {
            bool anyEngineLayer = false;
            foreach (EngineLayerVoice voice in _layers) {
                anyEngineLayer |= voice.Stream != null;
            }
            if (!anyEngineLayer) {
                if (profile.AllowGenericEngineFallback) {
                    _generatorVoice = new EngineGeneratorVoice(this, bus, EngineMountLocal);
                    AddDegradeReason("no engine loop samples -> generic synth fallback (not a real engine voice)");
                } else if (_layers.Count > 0) {
                    AddDegradeReason("all engine loop samples missing -> engine silent");
                }
            }
        }
    }

    private (AudioStream? Stream, AudioStreamPlayer? Player) CreateDoorVoice(string sampleId, string name) {
        if (string.IsNullOrEmpty(sampleId) || _profile == null || _world == null) {
            AddDegradeReason($"{name} sample id missing in profile");
            return (null, null);
        }
        AudioStream? stream = ResolveSampleStream(sampleId, false, name);
        if (stream == null) {
            return (null, null);
        }
        // The original door slots are is_2d: open/close play without positional attenuation.
        var player = new AudioStreamPlayer {
            Name = name,
            Bus = AudioWorld.VehiclesBusName,
            Stream = stream,
            VolumeDb = -80f,
            PitchScale = 1f,
            MaxPolyphony = 1,
        };
        player.Finished += name == "DoorOpen" ? OnDoorOpenFinished : OnDoorCloseFinished;
        AddChild(player);
        return (stream, player);
    }

    /// <summary>
    /// Creates the legacy body/event voices. Every non-engine slot in the group gets one player
    /// (matching the original preload), but only reverse/blinker are started as loops; everything
    /// else is a one-shot. 2D slots use <see cref="AudioStreamPlayer"/>.
    /// </summary>
    private void BuildBodyVoices() {
        if (_profile == null) {
            return;
        }
        foreach (KeyValuePair<VehicleBodySoundKind, IReadOnlyList<CompiledBodySound>> pair in _profile.Body.Sounds) {
            VehicleBodySoundKind kind = pair.Key;
            foreach (CompiledBodySound sound in pair.Value) {
                if (sound == null || string.IsNullOrEmpty(sound.SampleId)) {
                    continue;
                }
                bool loop = kind is VehicleBodySoundKind.Reverse or VehicleBodySoundKind.Blinker
                            && sound.Looped;
                AudioStream? stream = ResolveSampleStream(sound.SampleId, loop, $"body {kind}");
                if (stream == null) {
                    continue;
                }
                var voice = new BodyVoice {
                    Kind = kind,
                    Sound = sound,
                    Stream = stream,
                };
                if (sound.Is2D) {
                    var player = new AudioStreamPlayer {
                        Name = $"Body{kind}",
                        Bus = AudioWorld.VehiclesBusName,
                        Stream = stream,
                        VolumeDb = -80f,
                        PitchScale = 1f,
                        MaxPolyphony = 1,
                    };
                    player.Finished += () => OnBodyFinished(voice);
                    AddChild(player);
                    voice.Player = player;
                } else {
                    var player = new AudioStreamPlayer3D {
                        Name = $"Body{kind}",
                        Position = BodyMountLocal,
                        Bus = AudioWorld.VehiclesBusName,
                        Stream = stream,
                        VolumeDb = -80f,
                        PitchScale = 1f,
                        MaxPolyphony = 1,
                        DopplerTracking = AudioStreamPlayer3D.DopplerTrackingEnum.Disabled,
                        UnitSize = 20f,
                        MaxDistance = 40f,
                    };
                    player.Finished += () => OnBodyFinished(voice);
                    AddChild(player);
                    voice.Player = player;
                }
                _allBodyVoices.Add(voice);
                if (!_bodyVoices.TryGetValue(kind, out List<BodyVoice>? list)) {
                    list = new List<BodyVoice>();
                    _bodyVoices[kind] = list;
                }
                list.Add(voice);
            }
        }
    }

    private void OnBodyFinished(BodyVoice voice) {
        if (voice.Ticket.IsValid) {
            LiveWorld?.ReleaseVoice(voice.Ticket);
            voice.Ticket = default;
        }
    }

    private bool CanPlayBody() {
        return !_paused && !_muted && _state == PlaybackState.Audible
               && LiveWorld is { } world && world.IsUsable();
    }

    private bool TryPlayBody(VehicleBodySoundKind kind, bool restart = false) {
        if (!CanPlayBody() || !_bodyVoices.TryGetValue(kind, out List<BodyVoice>? list) || list.Count == 0) {
            return false;
        }
        BodyVoice voice = list.Count == 1 ? list[0] : list[_random.Next(list.Count)];
        bool played = PlayBodyVoice(voice, restart);
        if (played && kind == VehicleBodySoundKind.AirBrake) {
            AirBrakePlayCount++;
        }
        return played;
    }

    private bool PlayBodyVoice(BodyVoice voice, bool restart) {
        if (voice.Stream == null || voice.Player == null || !GodotObject.IsInstanceValid(voice.Player)) {
            return false;
        }
        bool playing = voice.Player switch {
            AudioStreamPlayer player => player.Playing,
            AudioStreamPlayer3D player3D => player3D.Playing,
            _ => false,
        };
        if (playing) {
            if (!restart) {
                return false;
            }
            StopBodyVoice(voice);
        }
        if (!AcquireBodyTicket(voice)) {
            return false;
        }
        float volume = BodyVolumeDb(voice);
        switch (voice.Player) {
            case AudioStreamPlayer player:
                player.VolumeDb = volume;
                player.Play();
                return true;
            case AudioStreamPlayer3D player3D:
                player3D.VolumeDb = volume;
                player3D.Play();
                return true;
        }
        return false;
    }

    private bool AcquireBodyTicket(BodyVoice voice) {
        if (voice.Ticket.IsValid) {
            return true;
        }
        AudioWorld? world = LiveWorld;
        if (world == null || !world.IsUsable()) {
            return false;
        }
        voice.Ticket = world.AcquireVoice(this, BodyVoicePriority);
        if (!voice.Ticket.IsValid) {
            AddDegradeReasonOnce("body voice denied by global budget");
        }
        return voice.Ticket.IsValid;
    }

    private float BodyVolumeDb(BodyVoice voice) {
        float master = _profile?.Mix.MasterGainDb ?? 0f;
        CompiledAudioSample? sample = _profile?.FindSample(voice.Sound.SampleId);
        float gain = sample?.GainDb ?? 0f;
        return Math.Clamp(gain + master, -80f, 6f);
    }

    private void StopBodyVoice(BodyVoice voice) {
        if (voice.Player != null && GodotObject.IsInstanceValid(voice.Player)) {
            switch (voice.Player) {
                case AudioStreamPlayer player when player.Playing:
                    player.VolumeDb = -80f;
                    player.Stop();
                    break;
                case AudioStreamPlayer3D player3D when player3D.Playing:
                    player3D.VolumeDb = -80f;
                    player3D.Stop();
                    break;
            }
        }
        if (voice.Ticket.IsValid) {
            LiveWorld?.ReleaseVoice(voice.Ticket);
            voice.Ticket = default;
        }
    }

    private void SetBodyLoop(VehicleBodySoundKind kind, bool wanted, bool allow) {
        if (!allow || !wanted) {
            if (_bodyVoices.TryGetValue(kind, out List<BodyVoice>? list)) {
                foreach (BodyVoice voice in list) {
                    StopBodyVoice(voice);
                }
            }
            return;
        }
        TryPlayBody(kind);
    }

    private void UpdateBodyState(float dt, bool allow) {
        if (_crashCooldown > 0f) {
            _crashCooldown = MathF.Max(0f, _crashCooldown - dt);
        }
        if (dt <= 0f) {
            return;
        }

        // Reverse and turn-signal loops follow the authoritative vehicle state.
        SetBodyLoop(VehicleBodySoundKind.Reverse, _frame.Gear < 0, allow);
        SetBodyLoop(
            VehicleBodySoundKind.Blinker,
            _frame.IndicatorLeft || _frame.IndicatorRight || _frame.Hazard,
            allow);

        // Air-brake release: the original arms a 1 s countdown when the service brake is applied and
        // plays one random air_brake sample when it expires. Latch it per brake application: holding
        // the pedal must not re-arm the countdown, otherwise the 0.6–1.9 s one-shots overlap and sound
        // like a continuous hiss. A new press after release arms it again.
        float brake = _frame.ServiceBrake01.OrZero;
        bool braking = brake > 0.1f;
        if (!braking) {
            _airBrakeLatched = false;
        }
        if (allow && braking && !_airBrakeLatched) {
            _airBrakeLatched = true;
            _airBrakeDelay = AirBrakeReleaseSeconds;
        }
        if (_airBrakeDelay > 0f) {
            _airBrakeDelay -= dt;
            if (_airBrakeDelay <= 0f) {
                TryPlayBody(VehicleBodySoundKind.AirBrake);
            }
        }
    }

    private AudioStream? ResolveSampleStream(string sampleId, bool? looped, string context) {
        if (_profile == null || _world == null) {
            return null;
        }
        CompiledAudioSample? sample = _profile.FindSample(sampleId);
        if (sample == null) {
            AddDegradeReason($"{context}: sample id '{sampleId}' not in profile");
            return null;
        }
        if (!sample.Available) {
            AddDegradeReason($"{context}: sample missing in VFS ({sample.VfsPath})");
            return null;
        }
        bool useLoop = looped ?? sample.Looped;
        AudioStream? stream = _world.Assets.TryGet(sample.VfsPath, useLoop, out string error);
        if (stream == null) {
            AddDegradeReason($"{context}: {error}");
        }
        return stream;
    }

    // ---------------------------------------------------------------- per-frame

    private void UpdatePause(float dt) {
        bool paused = false;
        try {
            SceneTree? tree = GetTree();
            paused = tree != null && tree.Paused;
        } catch {
            paused = false;
        }
        if (paused == _paused) {
            return;
        }
        _paused = paused;
        if (paused) {
            IsAudible = false;
            SetState(PlaybackState.Virtualized, "paused");
            // Short one-shots must not keep playing while the simulation is paused.
            StopDoorPlayback(true);
            StopBodyPlayback(true);
        } else {
            SetState(PlaybackState.Priming, "unpaused");
        }
        if (AudioWorld.LogEnabled) {
            AudioWorld.LogOnce("pause:" + GetInstanceId() + paused,
                $"{_vehicle?.Name} audio {(paused ? "paused" : "resumed")}");
        }
    }

    private void CaptureFrame() {
        if (_source == null) {
            return;
        }
        VehicleAudioFrame frame = _frame;
        if (_source.TryCapture(ref frame)) {
            _frame = frame;
            _hasFrame = true;
        }
    }

    private void DrainEvents() {
        if (_source == null) {
            return;
        }
        Span<VehicleAudioEvent> buffer = stackalloc VehicleAudioEvent[16];
        while (true) {
            int drained = _source.DrainEvents(buffer);
            for (int i = 0; i < drained; i++) {
                HandleEvent(buffer[i]);
            }
            if (drained < buffer.Length) {
                return;
            }
        }
    }

    private void HandleEvent(in VehicleAudioEvent item) {
        switch (item.Kind) {
            case VehicleAudioEventKind.DoorOpening:
                _doorEventCount++;
                TryPlayDoor(_doorOpenPlayer, _doorOpenStream, ref _doorOpenTicket);
                break;
            case VehicleAudioEventKind.DoorClosing:
                _doorEventCount++;
                TryPlayDoor(_doorClosePlayer, _doorCloseStream, ref _doorCloseTicket);
                break;
            case VehicleAudioEventKind.GearChanged:
                _gearChangeEvents++;
                TryPlayBody(VehicleBodySoundKind.ChangeGear);
                break;
            case VehicleAudioEventKind.Crash:
                PlayCrash(item.FloatPayload);
                break;
            case VehicleAudioEventKind.Discontinuity:
                _pendingDiscontinuity = true;
                break;
            case VehicleAudioEventKind.HornStart:
            case VehicleAudioEventKind.HornEnd:
            default:
                // Horn level is authoritative from the snapshot; edges only improve timing.
                break;
        }
    }

    private void UpdateEngineModel(float dt) {
        if (_engineModel == null || !_hasFrame) {
            return;
        }
        if (_pendingDiscontinuity) {
            _pendingDiscontinuity = false;
            _engineModel.UpdateDiscontinuous(_frame.Engine, dt);
            HandleDiscontinuitySideEffects();
        } else {
            _engineModel.Update(_frame.Engine, dt);
        }
        EngineRpm = _engineModel.SmoothedRpm;
        CombustionLoad01 = _engineModel.CombustionLoad01;
    }

    private void HandleDiscontinuitySideEffects() {
        // Transients must not survive a teleport/respawn: no door ghost, no held horn ghost.
        StopDoorPlayback(true);
        StopBodyPlayback(true);
        _engineEnvelopeInitialized = false;
        _hornHeldSeconds = 0f;
        if (!_frame.HornHeld) {
            _hornGain = 0f;
            StopHornPlayback(true);
        }
        _generatorVoice?.ResetDsp();
        _motorVoice?.ResetDsp();
    }

    private void UpdatePlaybackState(float dt) {
        if (_disposed || _state is PlaybackState.Disposed or PlaybackState.Releasing) {
            return;
        }
        AudioWorld? world = LiveWorld;
        if (world == null) {
            SetState(PlaybackState.Virtualized, "no AudioWorld");
            return;
        }
        if (_source == null) {
            SetState(PlaybackState.Virtualized, "no capture source");
            return;
        }
        if (!world.IsUsable()) {
            SetState(PlaybackState.Virtualized, _muted ? "muted" : "audio disabled");
            return;
        }
        if (_paused) {
            SetState(PlaybackState.Virtualized, "paused");
            return;
        }
        if (_muted) {
            SetState(PlaybackState.Virtualized, "muted");
            return;
        }
        if (!HasPlayablePrimarySource()) {
            SetState(PlaybackState.Virtualized, _motorCapable
                ? "no playable motor source"
                : "no playable engine samples");
            return;
        }

        switch (_state) {
            case PlaybackState.Priming:
                if (_source.CaptureCount == 0) {
                    return;
                }
                if (AcquirePrimaryVoice()) {
                    SetState(PlaybackState.Audible, "");
                } else {
                    _voiceRetryTimer = VoiceRetrySeconds;
                    SetState(PlaybackState.Virtualized, "voice budget full");
                }
                break;
            case PlaybackState.Virtualized:
                _voiceRetryTimer -= dt;
                if (_voiceRetryTimer > 0f) {
                    return;
                }
                if (AcquirePrimaryVoice()) {
                    SetState(PlaybackState.Audible, "");
                } else {
                    _voiceRetryTimer = VoiceRetrySeconds;
                }
                break;
            case PlaybackState.Audible:
                if (!_primaryTicket.IsValid) {
                    SetState(PlaybackState.Priming, "primary voice released");
                }
                break;
        }
    }

    private void UpdateEnginePlayers(float dt, bool allow) {
        float fade = _profile != null ? MathF.Max(_profile.Mix.LayerFadeSeconds, 0.02f) : 0.12f;
        if (_paused || _muted) {
            // Pause/mute must actually stop playback, so use a fast fade instead of the mix fade.
            fade = MathF.Min(fade, FastFadeSeconds);
        }
        float engineGainDb = _profile?.Mix.EngineGainDb ?? 0f;
        float masterGainDb = _profile?.Mix.MasterGainDb ?? 0f;
        float maxGain = 0f;
        float pitch = 1f;

        // The original keeps all four loops running for the whole engine-on period and only writes
        // their gains; a layer at gain 0 must not be stopped (that would reset its loop phase).
        EngineOperatingState state = _hasFrame ? _frame.Engine.State : EngineOperatingState.Unknown;
        bool engineWanted = _layers.Count > 0
                            && state is EngineOperatingState.Running
                                or EngineOperatingState.Cranking
                                or EngineOperatingState.Stopping;
        bool engineRunning = allow && engineWanted;
        if (!_engineEnvelopeInitialized) {
            _engineEnvelope = engineRunning ? 1f : 0f;
            _engineEnvelopeInitialized = true;
        }
        float envelopeStep = dt > 0f ? dt / EngineFadeSeconds : 0f;
        _engineEnvelope = engineRunning
            ? MathF.Min(1f, _engineEnvelope + envelopeStep)
            : MathF.Max(0f, _engineEnvelope - envelopeStep);

        for (int i = 0; i < _layers.Count; i++) {
            EngineLayerVoice voice = _layers[i];
            EngineAudioLayerOutput output = _engineModel?.GetLayerOutput(i) ?? default;
            bool available = voice.Available && output.Available;
            float target = allow && available
                ? EngineAudioDerivation.Clamp01(output.Gain01) * _engineEnvelope
                : 0f;
            voice.CurrentGain = AudioSmoothing.Toward(voice.CurrentGain, target, dt, fade);
            voice.CurrentPitch = available ? AudioSmoothing.ClampPitch(output.PitchScale) : 1f;

            float db = AudioSmoothing.LinearToDbClamped(voice.CurrentGain) + engineGainDb + masterGainDb;
            voice.Player.VolumeDb = Math.Clamp(db, -80f, 6f);
            voice.Player.PitchScale = voice.CurrentPitch;

            bool shouldPlay = allow
                              && available
                              && _primaryTicket.IsValid
                              && (engineRunning || _engineEnvelope > 0.001f);
            if (shouldPlay) {
                if (!voice.Player.Playing) {
                    voice.Player.Play();
                }
            } else if (_engineEnvelope <= 0.001f && voice.Player.Playing) {
                voice.Player.VolumeDb = -80f;
                voice.Player.Stop();
            }

            if (voice.CurrentGain > maxGain) {
                maxGain = voice.CurrentGain;
                pitch = voice.CurrentPitch;
            }
        }

        LastEngineGain = maxGain;
        LastEnginePitch = pitch;
        if (_engineModel != null) {
            EngineRpm = _engineModel.SmoothedRpm;
            CombustionLoad01 = _engineModel.CombustionLoad01;
        }
    }

    private void UpdateHorn(float dt, bool allow) {
        if (_hornPlayer == null || _hornStream == null || _profile == null) {
            IsHornPlaying = false;
            return;
        }

        if (_frame.HornHeld) {
            _hornHeldSeconds += dt;
        } else {
            _hornHeldSeconds = 0f;
        }

        bool wanted = allow && _frame.HornHeld;
        float maxHold = _profile.Horn.MaxHoldSeconds;
        if (wanted && maxHold > 0f && _hornHeldSeconds > maxHold) {
            wanted = false;
            AudioWorld.LogOnce("horn-hold:" + GetInstanceId(),
                $"{_vehicle?.Name} horn hold limit {maxHold:0.0}s reached; stopping until released");
        }

        float hornLinear = AudioSmoothing.Finite(
            EngineAudioDerivation.DbToLinear(_profile.Horn.GainDb + _profile.Mix.MasterGainDb), 0.1f);
        float hornFade = _paused || _muted ? MathF.Min(HornFadeSeconds, FastFadeSeconds) : HornFadeSeconds;
        _hornGain = AudioSmoothing.Toward(_hornGain, wanted ? hornLinear : 0f, dt, hornFade);

        if (_hornGain > EngineStopGain && (wanted || _hornPlayer.Playing)) {
            if (!_hornTicket.IsValid && wanted && LiveWorld is { } hornWorld) {
                _hornTicket = hornWorld.AcquireVoice(this, HornVoicePriority);
                if (!_hornTicket.IsValid) {
                    AddDegradeReasonOnce("horn voice denied by global budget");
                }
            }
            if (wanted && _hornTicket.IsValid) {
                if (!_hornPlayer.Playing) {
                    _hornPlayer.Play();
                }
                _hornPlayer.VolumeDb = Math.Clamp(
                    AudioSmoothing.LinearToDbClamped(_hornGain), -80f, 6f);
            } else {
                // Releasing: fade current loop down, stop when inaudible.
                _hornPlayer.VolumeDb = Math.Clamp(
                    AudioSmoothing.LinearToDbClamped(_hornGain), -80f, 6f);
            }
        }

        if (!wanted && _hornGain <= EngineStopGain) {
            if (_hornPlayer.Playing) {
                _hornPlayer.Stop();
            }
            ReleaseHornVoice();
        }

        IsHornPlaying = _hornPlayer.Playing;
    }

    private void UpdateGenerator(float dt, bool allow) {
        if (_generatorVoice == null || _profile == null) {
            return;
        }
        float fade = MathF.Max(_profile.Mix.LayerFadeSeconds, 0.02f);
        float engineGainDb = _profile.Mix.EngineGainDb;
        float masterGainDb = _profile.Mix.MasterGainDb;
        bool wantRunning = allow && IsAudible;

        if (wantRunning) {
            if (!_generatorVoice.IsStarted) {
                int rate = (int)MathF.Round(AudioServer.GetMixRate());
                if (!_generatorVoice.Start(rate > 0 ? rate : 48000)) {
                    AddDegradeReasonOnce($"generic engine fallback failed: {_generatorVoice.LastError}");
                    return;
                }
                _generatorGain = 0f;
            }
            _generatorGain = AudioSmoothing.Toward(_generatorGain, 1f, dt, fade);
            _generatorVoice.Tick(EngineRpm, CombustionLoad01);
            AudioStreamPlayer3D? player = _generatorVoice.Player;
            if (player != null && GodotObject.IsInstanceValid(player)) {
                player.VolumeDb = Math.Clamp(
                    AudioSmoothing.LinearToDbClamped(_generatorGain) + engineGainDb + masterGainDb,
                    -80f, 6f);
            }
        } else {
            _generatorGain = AudioSmoothing.Toward(_generatorGain, 0f, dt, fade);
            AudioStreamPlayer3D? player = _generatorVoice.Player;
            if (player != null && GodotObject.IsInstanceValid(player)) {
                player.VolumeDb = Math.Clamp(
                    AudioSmoothing.LinearToDbClamped(_generatorGain) + engineGainDb + masterGainDb,
                    -80f, 6f);
            }
            if (_generatorGain <= EngineStopGain && _generatorVoice.IsStarted) {
                _generatorVoice.Stop();
            }
        }
    }

    /// <summary>
    /// P3 motor layer: own one <see cref="IMotorSynth"/> voice (generic fallback or VVVF induction
    /// backend) while the step-end frame carries authoritative motor data. Gain follows the load proxy
    /// and signed rpm; fade/pause/mute/virtualization follow the same conventions as the engine layers.
    /// The synth control is rebuilt every render frame from the step-end electrical snapshot. Failures
    /// degrade silently with a recorded reason.
    /// </summary>
    private void UpdateMotor(float dt, bool allow) {
        if (!_motorCapable) {
            _motorGain = 0f;
            return;
        }

        ElectricMotorAudioFrame motor = _frame.Motor;
        bool available = motor.IsAvailable;
        MotorRpm = available ? AudioSmoothing.Finite(motor.Rpm.OrZero, 0f) : 0f;
        MotorLoad01 = available ? MotorLoadFromFrame(motor) : 0f;
        MotorDriveModelKind = available ? motor.DriveModel : MotorDriveModel.Generic;
        MotorProgramId = available ? motor.ProgramId : null;
        MotorBranchId = available ? motor.BranchId : null;
        MotorVoltageUtilization = available && motor.VoltageUtilizationAvailable
            ? NonNegative(motor.VoltageUtilization)
            : 0f;
        MotorPatternId = available ? motor.PatternId : null;
        MotorModulationKind = available ? motor.ModulationKind : ModulationKind.LegacyCarrier;
        MotorPatternLock = available ? motor.PatternLock : PatternLockState.NotApplicable;
        MotorPulseNumber = available && motor.PulseNumber > 0 ? motor.PulseNumber : 0;
        MotorEdgesPerLegHz = available ? NonNegative(motor.EdgesPerLegHz) : 0f;
        MotorFoldAngleRad = available && float.IsFinite(motor.FoldAngleRad) ? motor.FoldAngleRad : 0f;
        MotorElectricalPhaseRad = available && float.IsFinite(motor.ElectricalPhaseRad)
            ? motor.ElectricalPhaseRad
            : 0f;
        MotorActualFundamentalV = available ? NonNegative(motor.ActualFundamentalV) : 0f;
        MotorAvailableFundamentalV = available ? NonNegative(motor.AvailableFundamentalV) : 0f;
        MotorVoltageDemandV = available ? NonNegative(motor.VoltageDemandV) : 0f;
        MotorModulationLimit = available ? motor.ModulationLimit : ModulationLimitReason.None;
        MotorVoltageIncompatible = available && motor.VoltageIncompatible;
        MotorCarrierTransition = available ? motor.CarrierTransition : CarrierTransitionKind.Slew;

        MotorSynthControl control = BuildMotorControl(motor);
        control.ControlTimeSeconds = float.IsFinite((float)_frame.SimulationTimeSeconds)
            ? (float)_frame.SimulationTimeSeconds
            : -1f;
        control.SpeedKph = _frame.SpeedKmh.IsAvailable
            ? MathF.Max(0f, AudioSmoothing.Finite(MathF.Abs(_frame.SpeedKmh.OrZero), 0f))
            : 0f;
        ApplyMotorControlDebug(control);

        float fade = _profile != null ? MathF.Max(_profile.Mix.LayerFadeSeconds, 0.02f) : 0.12f;
        if (_paused || _muted) {
            // Pause/mute must actually stop playback, so fade fast instead of the mix fade.
            fade = MathF.Min(fade, FastFadeSeconds);
        }
        float masterGainDb = _profile?.Mix.MasterGainDb ?? 0f;

        // Zero-speed behaviour follows the real inverter/excitation state instead of a blanket rpm
        // gate: an excited VVVF induction motor hums at standstill, so the voice may start/keep
        // running at rpm≈0. The generic backend must stay exactly silent at 0 rpm.
        bool vvvfExcitationAtStandstill = _motorBackend == MotorAudioModel.Vvvf
                                          && available
                                          && motor.State == ElectricMotorAudioState.Active
                                          && motor.ExcitationEnabled;
        bool want = allow
                    && IsAudible
                    && available
                    && _primaryTicket.IsValid
                    && (MathF.Abs(MotorRpm) > 0.5f || vvvfExcitationAtStandstill);

        if (want) {
            _motorVoice ??= new MotorGeneratorVoice(
                this, AudioWorld.VehiclesBusName, _motorBackend, _vvvfProfile, MotorMountLocal);
            if (!_motorVoice.IsStarted) {
                int rate = (int)MathF.Round(AudioServer.GetMixRate());
                if (!_motorVoice.Start(rate > 0 ? rate : 48000)) {
                    AddDegradeReasonOnce($"{MotorAudioBackend} motor synth failed: {_motorVoice.LastError}");
                    _motorGain = 0f;
                    return;
                }
                _motorGain = 0f;
            }
            _motorGain = AudioSmoothing.Toward(_motorGain, 1f, dt, fade);
            _motorVoice.Tick(control);
            if (_motorVoice.VvvfSynth is { } vvvfSynth) {
                // Report the actually smoothed values the synth is using, not just the target control.
                MotorElectricalFrequencyHz = vvvfSynth.SmoothedElectricalHz;
                MotorCarrierFrequencyHz = vvvfSynth.SmoothedCarrierHz;
                // Acoustic-map telemetry: what the synth actually applied (missing ids fall back).
                if (vvvfSynth.ActiveAcousticMapId is { } appliedMapId) {
                    MotorAcousticMapId = appliedMapId;
                }
                MotorAcousticMapBlend01 = vvvfSynth.AcousticMapBlend01;
                MotorAcousticMapSwitchCount = vvvfSynth.AcousticMapSwitchCount;
                MotorMissingStageMap = vvvfSynth.MissingStageMap;
                MotorMissingAcousticMapId = vvvfSynth.LastMissingAcousticMapId;
                // TP4-TP7: what the synth actually rendered (pattern bank / bounded phase anchor /
                // intentional carrier steps), not just the requested control snapshot.
                MotorPatternIdInUse = vvvfSynth.PatternIdInUse;
                MotorCarrierStepAppliedCount = vvvfSynth.CarrierStepAppliedCount;
                MotorPhaseAnchorCorrections = vvvfSynth.PhaseAnchorCorrections;
            }
            MotorVoiceUnderruns = _motorVoice.SkipCount;
            AudioStreamPlayer3D? player = _motorVoice.Player;
            if (player != null && GodotObject.IsInstanceValid(player)) {
                player.VolumeDb = Math.Clamp(
                    AudioSmoothing.LinearToDbClamped(_motorGain) + masterGainDb + MotorGainDb,
                    -80f, 6f);
            }
        } else {
            _motorGain = AudioSmoothing.Toward(_motorGain, 0f, dt, fade);
            AudioStreamPlayer3D? player = _motorVoice?.Player;
            if (player != null && GodotObject.IsInstanceValid(player)) {
                player.VolumeDb = Math.Clamp(
                    AudioSmoothing.LinearToDbClamped(_motorGain) + masterGainDb + MotorGainDb,
                    -80f, 6f);
            }
            if (_motorGain <= EngineStopGain && _motorVoice is { IsStarted: true }) {
                _motorVoice.Stop();
            }
            if (_motorVoice != null) {
                MotorVoiceUnderruns = _motorVoice.SkipCount;
            }
        }
    }

    /// <summary>
    /// Map one authoritative step-end motor frame into a synth control block. Electrical quantities come
    /// from <c>ElectricDriveState</c> (average model, Estimated provenance); a generic drive model
    /// publishes none of them, so conservative fallbacks are used: f_e = |rpm|/60 × polePairs, carrier 0,
    /// mode None, no excitation. The load proxy (frame <see cref="ElectricMotorAudioFrame.Load01"/> when
    /// the model publishes it, else the controller's normalization) is always available.
    /// </summary>
    private MotorSynthControl BuildMotorControl(in ElectricMotorAudioFrame motor) {
        bool available = motor.IsAvailable;
        MotorDriveModel driveModel = available ? motor.DriveModel : MotorDriveModel.Generic;
        int polePairs = motor.PolePairs > 0
            ? motor.PolePairs
            : (int)ElectricMotorFallbackSynth.PolePairs;
        float signedRpm = available ? AudioSmoothing.Finite(motor.Rpm.OrZero, 0f) : 0f;
        float absRpm = MathF.Abs(signedRpm);
        float powerKw = available ? AudioSmoothing.Finite(motor.PowerKw.OrZero, 0f) : 0f;

        // With physical authority the carrier command is the program/model-resolved value (a legal
        // 0 Hz stays 0); without it the legacy path keeps using the published carrier value unchanged.
        bool stateAuthority = available && motor.StateAuthority;
        float carrierHz = stateAuthority
            ? NonNegative(motor.TargetCarrierHz)
            : (motor.CarrierFrequencyHz.IsAvailable
                ? MathF.Max(0f, AudioSmoothing.Finite(motor.CarrierFrequencyHz.OrZero, 0f))
                : 0f);
        float electricalHz = motor.ElectricalFrequencyHz.IsAvailable
            ? MathF.Max(0f, AudioSmoothing.Finite(motor.ElectricalFrequencyHz.OrZero, 0f))
            : absRpm / 60f * polePairs;
        bool excitation = available && motor.ExcitationEnabled;
        // Generic drive models publish no inverter/excitation state; treat an active motor layer as
        // enabled so the generic synth keeps sounding (it gates on rpm/load itself). VVVF models gate on
        // the published excitation state (zero-speed magnetisation hum).
        bool enabled = available && (excitation || driveModel == MotorDriveModel.Generic);

        return new MotorSynthControl {
            Rpm = signedRpm,
            Load01 = MotorLoad01,
            ElectricalFrequencyHz = electricalHz,
            Slip = motor.Slip.IsAvailable ? AudioSmoothing.Finite(motor.Slip.OrZero, 0f) : 0f,
            StatorVoltageV = motor.StatorVoltageV.IsAvailable
                ? MathF.Max(0f, AudioSmoothing.Finite(motor.StatorVoltageV.OrZero, 0f))
                : 0f,
            FluxPerUnit = motor.FluxPerUnit.IsAvailable
                ? MathF.Max(0f, AudioSmoothing.Finite(motor.FluxPerUnit.OrZero, 0f))
                : 0f,
            CarrierFrequencyHz = carrierHz,
            Modulation = motor.Modulation,
            Enabled = enabled,
            ExcitationEnabled = excitation,
            Driving = available && powerKw > 0.05f,
            Regenerating = available && powerKw < -0.05f,
            Coasting = available && MathF.Abs(powerKw) <= 0.05f && absRpm > 0.5f,
            PolePairs = polePairs,
            CurrentProvenance = motor.CurrentProvenance,
            StatorCurrentArms = motor.CurrentProvenance != MotorCurrentProvenance.Unavailable
                ? MathF.Max(0f, AudioSmoothing.Finite(motor.StatorCurrentArms.OrZero, 0f))
                : 0f,

            // TP3 program / stage / carrier authority (only meaningful when the frame carries it).
            ProgramStatus = available ? motor.ProgramStatus : DriveProgramStatus.Legacy,
            StageId = available ? motor.StageId : null,
            AcousticMapId = available ? motor.AcousticMapId : null,
            StageIndex = available && motor.StageIndex > 0 ? motor.StageIndex : 0,
            ProgramActive = available && motor.ProgramActive,
            StateAuthority = stateAuthority,
            CarrierAvailable = available && motor.CarrierAvailable,
            CarrierRelation = available ? motor.CarrierRelation : MotorCarrierRelation.NotApplicable,
            SynchronizationState = available ? motor.SynchronizationState : SynchronizationState.NotApplicable,
            CarrierLimited = available && motor.CarrierLimited,
            RequestedCarrierHz = stateAuthority ? carrierHz : 0f,
            RequestedPulseRatio = available ? NonNegative(motor.RequestedPulseRatio) : 0f,
            ResolvedPulseRatio = available ? NonNegative(motor.ResolvedPulseRatio) : 0f,
            OperatingMode = available ? motor.OperatingMode : ElectricOperatingMode.Disabled,
            PowerRegion = available ? motor.PowerRegion : ElectricPowerRegion.Unknown,
            TransitionKind = available ? motor.TransitionKind : TractionTransitionKind.None,
            TransitionProgress = available ? Clamp01(motor.TransitionProgress) : 0f,
            AudioTransitionSeconds = available ? Math.Clamp(motor.AudioTransitionSeconds, 0f, 2f) : 0f,

            // TP4-TP7 reference modulation (six-step / fold / synchronous pattern and phase anchor).
            ModulationKind = available ? motor.ModulationKind : ModulationKind.LegacyCarrier,
            Pattern = available ? motor.Pattern : null,
            ElectricalPhaseRad = available && float.IsFinite(motor.ElectricalPhaseRad)
                ? motor.ElectricalPhaseRad
                : 0f,
            PhaseAnchored = available && motor.PhaseAnchored,
            FoldAngleRad = available ? NonNegative(motor.FoldAngleRad) : 0f,
            PulseNumber = available && motor.PulseNumber > 0 ? Math.Clamp(motor.PulseNumber, 1, 2000) : 0,
            EdgesPerLegHz = available ? NonNegative(motor.EdgesPerLegHz) : 0f,
            CarrierStep = available && motor.CarrierStep,
            ActualFundamentalV = available ? NonNegative(motor.ActualFundamentalV) : 0f,
            AvailableFundamentalV = available ? NonNegative(motor.AvailableFundamentalV) : 0f,
            VoltageDemandV = available ? NonNegative(motor.VoltageDemandV) : 0f,
            ModulationIndex = available && motor.AvailableFundamentalV > 1e-3f
                ? Math.Clamp(motor.ActualFundamentalV / motor.AvailableFundamentalV, 0f, 2f)
                : 0f,
            PatternLock = available ? motor.PatternLock : PatternLockState.NotApplicable,
        };
    }

    private static float NonNegative(float value) => float.IsFinite(value) && value >= 0f ? value : 0f;

    private static float Clamp01(float value) => float.IsFinite(value) ? Math.Clamp(value, 0f, 1f) : 0f;

    /// <summary>Expose the control values for debug/HUD before/without a running synth voice.</summary>
    private void ApplyMotorControlDebug(in MotorSynthControl control) {
        MotorElectricalFrequencyHz = control.ElectricalFrequencyHz;
        MotorCarrierFrequencyHz = control.CarrierFrequencyHz;
        MotorModulation = control.Modulation;
        MotorExcitationEnabled = control.ExcitationEnabled;
        MotorSlip = control.Slip;
        MotorFluxPerUnit = control.FluxPerUnit;
        MotorStatorCurrentArms = control.StatorCurrentArms;

        // Program / stage / carrier-authority telemetry (defaults are inert, so diesel/generic stays Legacy).
        MotorProgramStatus = control.ProgramStatus;
        MotorStageId = control.StageId;
        MotorStageIndex = control.StageIndex;
        MotorAcousticMapId = control.AcousticMapId;
        MotorProgramActive = control.ProgramActive;
        MotorSyncState = control.SynchronizationState;
        MotorCarrierRelation = control.CarrierRelation;
        MotorCarrierAvailable = control.CarrierAvailable;
        MotorCarrierLimited = control.CarrierLimited;
        MotorRequestedPulseRatio = control.RequestedPulseRatio;
        MotorTransitionKind = control.TransitionKind;
        MotorTransitionProgress = control.TransitionProgress;
        MotorOperatingMode = control.OperatingMode;
        MotorPowerRegion = control.PowerRegion;
        MotorAcousticMapBlend01 = 0f;
        MotorAcousticMapSwitchCount = 0;
        MotorMissingStageMap = false;
        MotorMissingAcousticMapId = null;

        // Reference modulation telemetry (mirrors the control; synth-only probes stay 0 without a voice).
        MotorPatternId = control.Pattern?.PatternId;
        MotorModulationKind = control.ModulationKind;
        MotorPatternLock = control.PatternLock;
        MotorPulseNumber = control.PulseNumber;
        MotorEdgesPerLegHz = control.EdgesPerLegHz;
        MotorFoldAngleRad = control.FoldAngleRad;
        MotorElectricalPhaseRad = control.ElectricalPhaseRad;
        MotorActualFundamentalV = control.ActualFundamentalV;
        MotorVoltageDemandV = control.VoltageDemandV;
        MotorCarrierStepAppliedCount = 0;
        MotorPhaseAnchorCorrections = 0;
        MotorPatternIdInUse = null;
    }

    /// <summary>
    /// Motor-load proxy for the synth: the drive model's own <see cref="ElectricMotorAudioFrame.Load01"/>
    /// when published, else <see cref="ComputeMotorLoad01"/>. The references are explicit synth
    /// calibration, not a vehicle specification.
    /// </summary>
    private static float MotorLoadFromFrame(in ElectricMotorAudioFrame motor) {
        if (motor.Load01.IsAvailable) {
            float modelLoad = motor.Load01.OrZero;
            if (float.IsFinite(modelLoad)) {
                return Math.Clamp(modelLoad, 0f, 1f);
            }
        }
        return ComputeMotorLoad01(motor);
    }

    /// <summary>
    /// Load normalization used when the drive model does not publish its own <c>Load01</c>:
    /// max(|torque| / generic torque ref, |power| / generic power ref), clamped 0..1. Shared with
    /// <see cref="PlayerVehicleAudioSource"/> so the captured frame and the synth use one calibration.
    /// </summary>
    internal static float ComputeMotorLoad01(in ElectricMotorAudioFrame motor) {
        float torqueLoad = MathF.Abs(motor.TorqueNm.OrZero) / MotorLoadReferenceTorqueNm;
        float powerLoad = MathF.Abs(motor.PowerKw.OrZero) / MotorLoadReferencePowerKw;
        float load = MathF.Max(torqueLoad, powerLoad);
        return float.IsFinite(load) ? Math.Clamp(load, 0f, 1f) : 0f;
    }

    /// <summary>BEV detection: no combustion engine at all, so only the motor layer may sound.</summary>
    private static bool IsBatteryElectricVehicle(VehicleController vehicle) {
        if (vehicle.Electric != null) {
            return true;
        }
        ElectrifiedPowertrainPreset? profile = vehicle.Preset?.Electrified;
        return profile != null && profile.Kind == PowertrainKind.BatteryElectric;
    }

    private void MaybeReleasePrimaryVoice() {
        if (!_primaryTicket.IsValid || _state == PlaybackState.Audible) {
            return;
        }
        bool engineLive = IsAudible && _hasFrame
                          && _frame.Engine.State is EngineOperatingState.Running
                              or EngineOperatingState.Cranking
                              or EngineOperatingState.Stopping;
        if (engineLive
            || AnyEngineGainAbove(EngineStopGain)
            || _generatorVoice is { IsStarted: true }
            || _motorGain > EngineStopGain
            || _motorVoice is { IsStarted: true }) {
            return;
        }
        ReleasePrimaryVoice();
    }

    // ---------------------------------------------------------------- helpers

    private bool HasPlayableEngineSource() {
        if (_generatorVoice != null) {
            return true;
        }
        foreach (EngineLayerVoice voice in _layers) {
            if (voice.Stream != null) {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// At least one primary source exists: diesel/hybrid engine layers (or the generic engine
    /// fallback), or an electrified motor layer. A BEV is audible through the motor layer alone.
    /// </summary>
    private bool HasPlayablePrimarySource() => HasPlayableEngineSource() || _motorCapable;

    private bool AnyEngineGainAbove(float threshold) {
        foreach (EngineLayerVoice voice in _layers) {
            if (voice.CurrentGain > threshold) {
                return true;
            }
        }
        return false;
    }

    private bool AcquirePrimaryVoice() {
        if (_primaryTicket.IsValid) {
            return true;
        }
        AudioWorld? world = LiveWorld;
        if (world == null || !world.IsUsable()) {
            return false;
        }
        _primaryTicket = world.AcquireVoice(this, PrimaryVoicePriority);
        if (!_primaryTicket.IsValid) {
            AddDegradeReasonOnce("primary engine voice denied by global budget");
        }
        return _primaryTicket.IsValid;
    }

    private void ReleasePrimaryVoice() {
        if (_primaryTicket.IsValid) {
            LiveWorld?.ReleaseVoice(_primaryTicket);
            _primaryTicket = default;
        }
    }

    private void SetState(PlaybackState next, string reason) {
        if (_disposed && next != PlaybackState.Disposed && next != PlaybackState.Releasing) {
            return;
        }
        PlaybackState previous = _state;
        bool changed = previous != next;
        _state = next;
        if (reason.Length > 0) {
            _stateReason = reason;
        } else if (changed) {
            _stateReason = "";
        }
        IsAudible = next == PlaybackState.Audible;
        if (changed && AudioWorld.LogEnabled) {
            AudioWorld.LogOnce("state:" + GetInstanceId() + ':' + next,
                $"{_vehicle?.Name} audio {previous} -> {next}" +
                (reason.Length > 0 ? $" ({reason})" : ""));
        }
        if (next != PlaybackState.Audible) {
            // Generator/motor voices only run while audible; engine/horn players fade then stop.
            if (next is PlaybackState.Disposed or PlaybackState.Releasing) {
                if (_generatorVoice is { IsStarted: true }) {
                    _generatorVoice.Stop();
                }
                if (_motorVoice is { IsStarted: true }) {
                    _motorVoice.Stop();
                }
            }
        }
    }

    private void TryPlayDoor(AudioStreamPlayer? player, AudioStream? stream, ref AudioVoiceTicket ticket) {
        AudioWorld? world = LiveWorld;
        if (player == null || stream == null || world == null || !world.IsUsable()) {
            return;
        }
        if (_paused || _muted || _state != PlaybackState.Audible) {
            return;
        }
        if (ticket.IsValid) {
            world.ReleaseVoice(ticket);
            ticket = default;
        }
        if (player.Playing) {
            player.Stop();
        }
        ticket = world.AcquireVoice(this, DoorVoicePriority);
        if (!ticket.IsValid) {
            AddDegradeReasonOnce("door voice denied by global budget");
            return;
        }
        if (_profile != null) {
            player.VolumeDb = Math.Clamp(
                _profile.Door.GainDb + _profile.Mix.MasterGainDb, -80f, 6f);
        }
        player.Play();
    }

    private void OnDoorOpenFinished() {
        if (LiveWorld is { } world && _doorOpenTicket.IsValid) {
            world.ReleaseVoice(_doorOpenTicket);
        }
        _doorOpenTicket = default;
    }

    private void OnDoorCloseFinished() {
        if (LiveWorld is { } world && _doorCloseTicket.IsValid) {
            world.ReleaseVoice(_doorCloseTicket);
        }
        _doorCloseTicket = default;
    }

    private void ReleaseHornVoice() {
        if (_hornTicket.IsValid) {
            LiveWorld?.ReleaseVoice(_hornTicket);
            _hornTicket = default;
        }
    }

    private void StopHornPlayback(bool releaseVoice) {
        if (_hornPlayer != null && GodotObject.IsInstanceValid(_hornPlayer) && _hornPlayer.Playing) {
            _hornPlayer.VolumeDb = -80f;
            _hornPlayer.Stop();
        }
        IsHornPlaying = false;
        if (releaseVoice) {
            ReleaseHornVoice();
        }
    }

    private void StopDoorPlayback(bool releaseVoices) {
        if (_doorOpenPlayer != null && GodotObject.IsInstanceValid(_doorOpenPlayer) && _doorOpenPlayer.Playing) {
            _doorOpenPlayer.Stop();
        }
        if (_doorClosePlayer != null && GodotObject.IsInstanceValid(_doorClosePlayer) && _doorClosePlayer.Playing) {
            _doorClosePlayer.Stop();
        }
        if (releaseVoices) {
            AudioWorld? world = LiveWorld;
            if (world != null) {
                world.ReleaseVoice(_doorOpenTicket);
                world.ReleaseVoice(_doorCloseTicket);
            }
            _doorOpenTicket = default;
            _doorCloseTicket = default;
        }
    }

    private void StopBodyPlayback(bool releaseVoices) {
        foreach (BodyVoice voice in _allBodyVoices) {
            if (voice.Player != null && GodotObject.IsInstanceValid(voice.Player)) {
                switch (voice.Player) {
                    case AudioStreamPlayer player when player.Playing:
                        player.VolumeDb = -80f;
                        player.Stop();
                        break;
                    case AudioStreamPlayer3D player3D when player3D.Playing:
                        player3D.VolumeDb = -80f;
                        player3D.Stop();
                        break;
                }
            }
            if (releaseVoices && voice.Ticket.IsValid) {
                LiveWorld?.ReleaseVoice(voice.Ticket);
                voice.Ticket = default;
            }
        }
        _airBrakeDelay = 0f;
        _airBrakeLatched = false;
    }

    private void StopAllPlayback(bool releaseVoices) {
        if (_engineRoot != null && GodotObject.IsInstanceValid(_engineRoot)) {
            foreach (EngineLayerVoice voice in _layers) {
                if (voice.Player != null && GodotObject.IsInstanceValid(voice.Player)) {
                    voice.Player.Stop();
                }
                voice.CurrentGain = 0f;
            }
        }
        StopHornPlayback(releaseVoices);
        StopDoorPlayback(releaseVoices);
        StopBodyPlayback(releaseVoices);
        _generatorVoice?.Stop();
        _motorVoice?.Stop();
        _motorGain = 0f;
        if (releaseVoices) {
            ReleasePrimaryVoice();
        }
        IsAudible = false;
    }

    private void AddDegradeReason(string reason) {
        if (string.IsNullOrEmpty(reason) || _degradeReasons.Contains(reason)) {
            return;
        }
        if (_degradeReasons.Count >= MaxDegradeReasons) {
            return;
        }
        _degradeReasons.Add(reason);
        AudioWorld.WarnOnce("degrade:" + _profile?.ProfileId + ':' + reason,
            $"{_vehicle?.Name} audio degraded: {reason}");
    }

    private void AddDegradeReasonOnce(string reason) => AddDegradeReason(reason);
}
