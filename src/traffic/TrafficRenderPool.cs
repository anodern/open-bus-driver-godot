using System;
using System.Collections.Generic;
using System.Diagnostics;
using BusDriver.Core.traffic.simulation;
using Godot;

namespace BusDriver.Traffic;

/// <summary>
/// P4 交通渲染池：把 <see cref="TrafficWorld"/> 发布的 <see cref="PoseSnapshot"/> 双缓冲
/// 映射成场景节点，并按距离做三级 LOD（设计稿 §8.3）。
///
/// <list type="bullet">
/// <item>近（≤ <see cref="NearDistance"/>，默认 70 m）：真实 mesh（<see cref="TrafficModelInfo.HighModelPath"/>）。</item>
/// <item>中（≤ <see cref="FarDistance"/>，默认 220 m）：低模（<see cref="TrafficModelInfo.LowModelPath"/>）。</item>
/// <item>远：隐藏两个 mesh，保留根节点（O(1) 复位，不销毁节点）。</item>
/// </list>
///
/// <para><b>节点复用</b>：车回收时根节点按车款进空闲栈（上限 <see cref="MaxFreePerModel"/>），
/// 下次同款车生成直接复用，重命名/复位而不是重新构建 mesh。mesh 只在首次进入对应档位时懒构建。</para>
///
/// <para><b>插值</b>：核 30 Hz 发布目标位姿，渲染在 <see cref="_Process"/> 里按"上一帧→本帧"插值，
/// 插值系数 = 距上次发布的时长 / tick 间隔，上限 <see cref="MaxExtrapolationSeconds"/>（默认 2 tick），
/// 避免停顿后瞬移。</para>
///
/// <para><b>事故车</b>：锁存后位姿由物理壳决定，Director 调 <see cref="ApplyShellTransform"/> 直写，
/// 本类不再插值（避免与 Jolt 结果抖动/撕裂）。壳盒来自 PMC 车体、不含轮子，落地后刚体原点比模型原点
/// 低一个"轮腔"；Director 会传入探测到的地面高度，本类据此把模型抬回轮平面（见
/// <see cref="ComputeWreckLift"/>），否则轮胎会陷进地面。</para>
///
/// <para><b>车轮</b>：近档车体不含轮子，轮子按 <c>!desc.sii</c> 加载并挂到车辆空间标记点；
/// 滚动是纯表现层的 θ = 位移/半径（见 <see cref="UpdateWheelSpin"/>），只对可见轮子计算。</para>
///
/// <para><b>线程</b>：全部主线程。</para>
/// </summary>
public partial class TrafficRenderPool : Node3D {
    /// <summary>近档距离（真实 mesh）。</summary>
    [Export] public float NearDistance = 70f;
    /// <summary>中档距离（低模）；超过即隐藏 mesh。</summary>
    [Export] public float FarDistance = 220f;
    /// <summary>每个车款最多缓存多少个空闲根节点。</summary>
    [Export] public int MaxFreePerModel = 8;
    /// <summary>插值外推上限（秒）；超过就停在最后目标。</summary>
    [Export] public float MaxExtrapolationSeconds = 0.15f;
    /// <summary>
    /// 模型朝向修正（度，绕 Y）。SCS 的 PMD/PMG 原始模型**车头朝 -Z**（玩家车加载时
    /// <c>VehicleCoordinateFix.ModelYawCorrection=π</c> 才把它转到 +Z 前），而渲染根节点的局部 **-Z**
    /// 才是前进方向（<see cref="TrafficDirector.BasisFrom"/> 的约定）——原始模型本来就已经对齐，
    /// 所以默认 **0°**。保留 export 供个别反向建模的车款覆盖。
    /// </summary>
    [Export] public float ModelYawDegrees = 0f;
    [Export] public bool BuildHighDetail = true;
    [Export] public bool BuildLowDetail = true;
    /// <summary>
    /// 是否给 AI 车挂轮子。车体 PMG 不含轮子（轮子是 /vehicle/wheel/&lt;idx&gt; 的独立模型，
    /// 由 <c>!desc.sii</c> 的 <c>wheel_f</c>/<c>wheel_r</c> 指定），不挂轮子车会"浮"在路面上方一个
    /// 轮腔的高度（实测 0.12–0.45 m）。轮子只在**高模**（近档）显示；低模（LOD）自带烘进网格的轮子，
    /// 见 <see cref="TrafficModelInfo.LowIncludesWheels"/>，否则会出现八个轮子。
    /// </summary>
    [Export] public bool BuildWheels = true;
    /// <summary>
    /// Share one body mesh/material prototype per (model, LOD) and duplicate the node per car. Disable for
    /// the A/B benchmark that measures the per-car PMD parse/material cost this replaces.
    /// </summary>
    [Export] public bool ShareMeshPrototypes = true;
    /// <summary>调试：所有车强制显示近档高模（忽略距离分级），供取证截图拍摄"正常模型 + 车轮"。</summary>
    [Export] public bool ForceNearTier;

    // ------------------------------------------------------------------ public counters

    public int ActiveVisualCount => _visuals.Count;
    public int NearCount { get; private set; }
    public int MidCount { get; private set; }
    public int HiddenCount { get; private set; }
    /// <summary>创建的根节点数（不含复用）。</summary>
    public int CreatedNodeCount { get; private set; }
    public int ReusedNodeCount { get; private set; }
    public int ReleasedNodeCount { get; private set; }
    public int HighMeshBuildCount { get; private set; }
    public int LowMeshBuildCount { get; private set; }
    public int MeshBuildErrors { get; private set; }
    /// <summary>Shared mesh prototypes built per (model path, high/low); one per model, not one per car.</summary>
    public int MeshPrototypeCount { get; private set; }
    /// <summary>Car body nodes created by duplicating an existing shared prototype.</summary>
    public int MeshPrototypeReuseCount { get; private set; }
    /// <summary>Number of PMD/PMG body parses (prototype builds, or one per car when sharing is disabled).</summary>
    public int BodyMeshParseCount { get; private set; }
    /// <summary>Wall time spent parsing body PMD/PMG files and compiling their materials.</summary>
    public float BodyMeshParseMs { get; private set; }
    /// <summary>已挂到车上的轮子节点总数。</summary>
    public int WheelNodeCount { get; private set; }
    /// <summary>轮子 PMD 原型构建次数（按 轮模型+左右 缓存）。</summary>
    public int WheelPrototypeBuildCount => _wheels.PrototypeBuildCount;
    public int WheelBuildErrors => _wheels.BuildErrors;
    /// <summary>上一帧因车速滚动而更新的轮子节点数（诊断/性能观察用；中远档为 0）。</summary>
    public int WheelSpinNodeUpdates { get; private set; }
    public float LastUpdateMs { get; private set; }

    public IReadOnlyDictionary<string, TrafficModelInfo> Models => _modelByName;

    /// <summary>LOD 档位序号（与 <see cref="GetTierIndex"/> 一致）：隐藏。</summary>
    public const int TierHidden = 0;
    /// <summary>LOD 档位序号：低模（自带轮子）。</summary>
    public const int TierMid = 1;
    /// <summary>LOD 档位序号：高模（车体不含轮子，轮子由 <c>!desc.sii</c> 单独加载）。</summary>
    public const int TierNear = 2;

    // ------------------------------------------------------------------ internals

    private enum Tier : byte {
        Hidden = 0,
        Mid = 1,
        Near = 2,
    }

    private sealed class CarVisual {
        public int SerialId;
        public string ModelName = "";
        public Node3D Root = null!;
        public Node3D? HighNode;
        public Node3D? LowNode;
        public Node3D? WheelsRoot;
        public readonly List<TrafficWheelVisuals.MountedWheel> Wheels = [];
        /// <summary>Accumulated roll angle (rad) of the front/rear axle, wrapped to [0, 2π).</summary>
        public float FrontWheelAngle;
        public float RearWheelAngle;
        public float FrontWheelRadius = TrafficAssetLibrary.DefaultWheelRadius;
        public float RearWheelRadius = TrafficAssetLibrary.DefaultWheelRadius;
        public Vector3 LastWheelPosition;
        public bool HasLastWheelPosition;
        public Tier Tier;
        public bool DrivenByPhysics;
        public bool HasPose;
        public Vector3 PrevPosition;
        public Vector3 TargetPosition;
        public Quaternion PrevRotation;
        public Quaternion TargetRotation;
        public float PoseAge;
        public float TickInterval = 1f / 30f;

        /// <summary>恢复接管后从残骸位姿平滑过渡回车道位姿（<see cref="ResumeLaneControl"/>）。</summary>
        public bool BlendActive;
        public Vector3 BlendFromPosition;
        public Quaternion BlendFromRotation;
        public float BlendRemaining;
        public float BlendTotal;
    }

    private readonly Dictionary<int, CarVisual> _visuals = new();
    private readonly Dictionary<string, Stack<CarVisual>> _freeByModel = new();
    private readonly Dictionary<string, TrafficModelInfo> _modelByName = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>
    /// Shared body prototypes keyed by "modelPath|high": built once with <see cref="PmgMeshBuilder"/> and
    /// duplicated per car. <see cref="Node.Duplicate"/> shares the ArrayMesh and Material resources, so a
    /// 120-car pool no longer re-parses the PMD/PMG or recompiles one material set per car.
    /// </summary>
    private readonly Dictionary<string, Node3D> _meshPrototypes = new(StringComparer.Ordinal);
    private readonly HashSet<string> _meshPrototypeFailures = new(StringComparer.Ordinal);
    private readonly TrafficWheelVisuals _wheels;
    private readonly List<CarVisual> _updateScratch = new();
    private readonly float[] _updateMsRing = new float[256];
    private int _updateMsCount;
    private int _updateMsNext;
    private bool _configured;
    private float _tickInterval = 1f / 30f;
    private TrafficPhysicsBridge? _physicsBridge;

    public TrafficRenderPool() {
        _wheels = new TrafficWheelVisuals(this);
    }

    /// <summary>
    /// 同步渲染插值间隔与 Director 的 tick 率（默认 30 Hz）。所有已存在/新建车都使用同一个值。
    /// </summary>
    public void SetTickInterval(float seconds) {
        _tickInterval = Mathf.Clamp(seconds, 0.005f, 0.5f);
        foreach (CarVisual visual in _visuals.Values) {
            visual.TickInterval = _tickInterval;
        }
    }

    /// <summary>
    /// 事故车在渲染帧里直接读取物理壳的实时位姿（60/120 Hz），不再等 Director 的 30 Hz 直写，
    /// 消除残骸视觉撕裂；贴地抬升按每帧探测到的地面高度重算。
    /// </summary>
    public void SetPhysicsBridge(TrafficPhysicsBridge? bridge) => _physicsBridge = bridge;

    public void Configure(IReadOnlyList<TrafficModelInfo> models) {
        _modelByName.Clear();
        for (int i = 0; i < models.Count; i++) {
            TrafficModelInfo info = models[i];
            if (!string.IsNullOrEmpty(info.VehicleName)) {
                _modelByName[info.VehicleName] = info;
            }
        }
        _configured = true;
    }

    // ------------------------------------------------------------------ acquire / release

    /// <summary>车生成时调用：取/复用根节点并放到初始位姿。</summary>
    public void Acquire(int serialId, TrafficModelInfo asset, Transform3D transform) {
        if (!_configured) {
            GD.PushWarning("TrafficRenderPool.Acquire: pool not configured");
            return;
        }
        if (_visuals.ContainsKey(serialId)) {
            GD.PushWarning($"TrafficRenderPool.Acquire: visual#{serialId} already exists");
            return;
        }
        CarVisual visual = TakeFromFreePool(asset.VehicleName) ?? CreateVisual(asset.VehicleName);
        visual.SerialId = serialId;
        visual.ModelName = asset.VehicleName;
        visual.Root.Name = $"Traffic_{serialId}_{asset.VehicleName}";
        visual.Root.Visible = true;
        visual.Root.Transform = transform;
        visual.HasPose = false;
        visual.DrivenByPhysics = false;
        visual.PrevPosition = transform.Origin;
        visual.TargetPosition = transform.Origin;
        visual.PrevRotation = transform.Basis.GetRotationQuaternion();
        visual.TargetRotation = visual.PrevRotation;
        visual.PoseAge = 0f;
        visual.TickInterval = _tickInterval;
        visual.BlendActive = false;
        visual.BlendRemaining = 0f;
        visual.FrontWheelAngle = 0f;
        visual.RearWheelAngle = 0f;
        visual.HasLastWheelPosition = false;
        // 池化复用：累计角归零后，轮节点四元数也必须回到 BaseRotation（上一辆车最后一次滚动角
        // 残留在节点上，会让复用后的第一帧轮圈朝向错误，也会干扰滚动方向/轴向诊断）。
        for (int i = 0; i < visual.Wheels.Count; i++) {
            TrafficWheelVisuals.MountedWheel wheel = visual.Wheels[i];
            if (IsInstanceValid(wheel.Node)) {
                wheel.Node.Quaternion = wheel.BaseRotation;
            }
        }
        // Wheels are attached lazily when the car first enters the near tier (see SetTier): only near cars
        // show the high model, and only the high model needs the separately loaded wheel visuals.
        SetTier(visual, Tier.Hidden, asset);
        _visuals[serialId] = visual;
    }

    /// <summary>
    /// 恢复：把视觉从"物理残骸直写"切回车道插值。记录当前（残骸）位姿为过渡起点，
    /// 用 <paramref name="blendSeconds"/> 平滑滑到下一 tick 的车道目标，避免视觉瞬间跳回车道。
    /// 物理侧必须已经 <see cref="TrafficPhysicsBridge.TryExitPhysicsOwned"/>，否则下一 tick 会被再次直写。
    /// </summary>
    public bool ResumeLaneControl(int serialId, float blendSeconds = 0.25f) {
        if (!_visuals.TryGetValue(serialId, out CarVisual? visual) || !visual.DrivenByPhysics) {
            return false;
        }
        visual.DrivenByPhysics = false;
        visual.BlendFromPosition = visual.Root.GlobalPosition;
        visual.BlendFromRotation = visual.Root.GlobalBasis.GetRotationQuaternion();
        visual.BlendTotal = Mathf.Max(0f, blendSeconds);
        visual.BlendRemaining = visual.BlendTotal;
        visual.BlendActive = visual.BlendTotal > 0f;
        // 下一 tick 的 SyncPose 直接以车道位姿为起点，过渡由 BlendFrom → 插值目标完成。
        visual.HasPose = false;
        return true;
    }

    /// <summary>车回收时调用：节点进空闲栈（同款复用）。</summary>
    public void Release(int serialId) {
        if (!_visuals.TryGetValue(serialId, out CarVisual? visual)) {
            return;
        }
        _visuals.Remove(serialId);
        visual.DrivenByPhysics = false;
        visual.BlendActive = false;
        visual.BlendRemaining = 0f;
        visual.Root.Visible = false;
        // 回收到空闲栈前先归零档位，否则 Near/Mid/Hidden 计数会滞留（Describe()/调试统计失真）。
        SetTier(visual, Tier.Hidden);
        ReleasedNodeCount++;
        Stack<CarVisual> stack = GetFreeStack(visual.ModelName);
        if (stack.Count >= Math.Max(0, MaxFreePerModel)) {
            // The visual is leaving the pool for good: the wheel nodes (4 per near car) go with it, so the
            // accounting must drop them too. Only zeroing on Clear() leaked WheelNodeCount in long runs.
            WheelNodeCount = Math.Max(0, WheelNodeCount - visual.Wheels.Count);
            visual.Wheels.Clear();
            visual.WheelsRoot = null;
            visual.HighNode = null;
            visual.LowNode = null;
            visual.Root.QueueFree();
            return;
        }
        stack.Push(visual);
    }

    public void Clear() {
        foreach (CarVisual visual in _visuals.Values) {
            visual.Root.QueueFree();
        }
        _visuals.Clear();
        foreach (Stack<CarVisual> stack in _freeByModel.Values) {
            while (stack.Count > 0) {
                stack.Pop().Root.QueueFree();
            }
        }
        _freeByModel.Clear();
        foreach (Node3D prototype in _meshPrototypes.Values) {
            prototype.QueueFree();
        }
        _meshPrototypes.Clear();
        _meshPrototypeFailures.Clear();
        _wheels.Clear();
        WheelNodeCount = 0;
        WheelSpinNodeUpdates = 0;
        NearCount = 0;
        MidCount = 0;
        HiddenCount = 0;
    }

    private Stack<CarVisual> GetFreeStack(string modelName) {
        if (!_freeByModel.TryGetValue(modelName, out Stack<CarVisual>? stack)) {
            stack = new Stack<CarVisual>();
            _freeByModel[modelName] = stack;
        }
        return stack;
    }

    private CarVisual? TakeFromFreePool(string modelName) {
        if (!_freeByModel.TryGetValue(modelName, out Stack<CarVisual>? stack) || stack.Count == 0) {
            return null;
        }
        CarVisual visual = stack.Pop();
        ReusedNodeCount++;
        return visual;
    }

    private CarVisual CreateVisual(string modelName) {
        var root = new Node3D { Name = $"Traffic_{modelName}" };
        AddChild(root);
        CreatedNodeCount++;
        // Do not mark this empty root: MarkDisabled only affects GeometryInstance3D descendants that exist
        // at call time. The body/wheel prototypes mark their own built nodes once (see BuildMeshDirect /
        // GetMeshPrototype and TrafficWheelVisuals.GetPrototype).
        return new CarVisual { ModelName = modelName, Root = root };
    }

    // ------------------------------------------------------------------ per-tick sync

    /// <summary>每 tick 由 Director 对活动车调用一次。只登记目标位姿，插值发生在 <see cref="_Process"/>。</summary>
    public void SyncPose(in PoseSnapshot pose, TrafficModelInfo asset, float distanceToPlayer) {
        if (!_visuals.TryGetValue(pose.Id, out CarVisual? visual)) {
            return;
        }
        if (visual.DrivenByPhysics) {
            // 已锁存：位姿由物理壳决定，别再插值覆盖。
            return;
        }
        Vector3 position = new(pose.Position.x, pose.Position.y, pose.Position.z);
        Quaternion rotation = TrafficDirector.BasisFrom(
            new Vector3(pose.Forward.x, pose.Forward.y, pose.Forward.z),
            new Vector3(pose.Up.x, pose.Up.y, pose.Up.z)).GetRotationQuaternion();
        visual.PrevPosition = visual.HasPose ? visual.TargetPosition : position;
        visual.PrevRotation = visual.HasPose ? visual.TargetRotation : rotation;
        visual.TargetPosition = position;
        visual.TargetRotation = rotation;
        visual.HasPose = true;
        visual.PoseAge = 0f;
        visual.TickInterval = _tickInterval;
        UpdateTierByDistance(visual, asset, distanceToPlayer);
    }

    /// <summary>事故锁存后由物理壳位姿直写（不做插值）。</summary>
    /// <param name="serialId">车 id（与 Director 的 pose.Id 相同）。</param>
    /// <param name="transform">物理壳刚体位姿。</param>
    /// <param name="hasGround">是否探测到了壳体下方的地面高度（见
    /// <see cref="TrafficPhysicsBridge.TryProbeWreckGround"/>）；false 时不做贴地补偿。</param>
    /// <param name="groundY">壳体下方地面高度（世界 Y，米）。</param>
    public void ApplyShellTransform(int serialId, Transform3D transform, bool hasGround = false,
                                    float groundY = 0f) {
        if (!_visuals.TryGetValue(serialId, out CarVisual? visual)) {
            return;
        }
        visual.DrivenByPhysics = true;
        visual.Root.Transform = hasGround ? LiftWreckToWheelPlane(visual, transform, groundY) : transform;
        if (visual.Tier == Tier.Hidden) {
            SetTier(visual, Tier.Near);
        }
    }

    /// <summary>
    /// 把"壳刚体原点"换算成"模型原点"：壳盒来自 PMC 车体（不含轮子），盒底比模型原点（轮平面）高
    /// <see cref="WheelClearance"/>。壳盒落到路面后刚体原点会沉到路面下方这么多，若直接按刚体原点渲染，
    /// 玩家看到的就是轮胎/车体陷进地面。
    ///
    /// <para>抬升量 = clamp(地面 Y − 刚体原点 Y, 0, 轮腔)：壳体还悬空或翻滚到原点高于地面时位移为 0，
    /// 落地的过程里连续抬升到轮平面，所以不会在锁存瞬间跳一下。</para>
    /// </summary>
    private Transform3D LiftWreckToWheelPlane(CarVisual visual, Transform3D transform, float groundY) {
        if (!_modelByName.TryGetValue(visual.ModelName, out TrafficModelInfo asset)) {
            return transform;
        }
        float lift = ComputeWreckLift(asset, transform.Origin.Y, groundY);
        if (lift <= 0f) {
            return transform;
        }
        return new Transform3D(transform.Basis, transform.Origin + Vector3.Up * lift);
    }

    /// <summary>事故车视觉抬升量（米，沿世界 +Y）。纯函数，回归测试直接断言。</summary>
    public static float ComputeWreckLift(TrafficModelInfo asset, float shellOriginY, float groundY) {
        float clearance = WheelClearance(asset);
        if (clearance <= 0f) {
            return 0f;
        }
        return Mathf.Clamp(groundY - shellOriginY, 0f, clearance);
    }

    /// <summary>车体碰撞盒底到模型原点（轮平面）的高度，即"轮腔"（米）；退化盒同样走桥接的规则。</summary>
    public static float WheelClearance(TrafficModelInfo asset) {
        TrafficPhysicsBridge.ResolveShellBox(asset, out Vector3 size, out Vector3 center);
        return Mathf.Max(0f, center.Y - size.Y * 0.5f);
    }

    public Vector3 GetVisualPosition(int serialId) {
        return _visuals.TryGetValue(serialId, out CarVisual? visual) ? visual.Root.GlobalPosition : Vector3.Zero;
    }

    public Transform3D? GetVisualTransform(int serialId) {
        return _visuals.TryGetValue(serialId, out CarVisual? visual) ? visual.Root.GlobalTransform : null;
    }

    /// <summary>
    /// 取"渲染出的车身基"与根节点基。渲染根节点局部 **-Z** 是 Director 下发的世界前向；
    /// 车体节点带 <see cref="ModelYawDegrees"/> 修正（默认 0，因为 SCS 模型本身 -Z 就是车头），
    /// 所以车头世界方向 = 车体节点 global basis 的 **-Z**（不是 +Z）。
    /// </summary>
    public bool TryGetVisualBases(int serialId, out Basis rootBasis, out Basis bodyBasis) {
        rootBasis = Basis.Identity;
        bodyBasis = Basis.Identity;
        if (!_visuals.TryGetValue(serialId, out CarVisual? visual)) {
            return false;
        }
        rootBasis = visual.Root.GlobalBasis;
        Node3D? body = visual.Tier == Tier.Mid ? visual.LowNode : visual.HighNode;
        body ??= visual.HighNode ?? visual.LowNode;
        if (body is null) {
            return false;
        }
        bodyBasis = body.GlobalBasis;
        return true;
    }

    public int GetTierIndex(int serialId) {
        if (!_visuals.TryGetValue(serialId, out CarVisual? visual)) {
            return -1;
        }
        return (int)visual.Tier;
    }

    private void UpdateTierByDistance(CarVisual visual, TrafficModelInfo asset, float distance) {
        Tier wanted = ForceNearTier
            ? Tier.Near
            : distance <= NearDistance ? Tier.Near : distance <= FarDistance ? Tier.Mid : Tier.Hidden;
        if (wanted == visual.Tier) {
            return;
        }
        SetTier(visual, wanted, asset);
    }

    private void SetTier(CarVisual visual, Tier tier, TrafficModelInfo? asset = null) {
        if (visual.Tier == Tier.Near) {
            NearCount = Math.Max(0, NearCount - 1);
        } else if (visual.Tier == Tier.Mid) {
            MidCount = Math.Max(0, MidCount - 1);
        } else if (visual.Tier == Tier.Hidden) {
            HiddenCount = Math.Max(0, HiddenCount - 1);
        }
        visual.Tier = tier;
        if (tier == Tier.Near) {
            NearCount++;
        } else if (tier == Tier.Mid) {
            MidCount++;
        } else {
            HiddenCount++;
        }

        if (tier == Tier.Near && BuildHighDetail) {
            visual.HighNode ??= BuildMesh(visual, asset, high: true);
        }
        if (tier == Tier.Mid && BuildLowDetail) {
            visual.LowNode ??= BuildMesh(visual, asset, high: false);
        }
        bool showHigh = tier == Tier.Near && visual.HighNode is not null;
        bool showLow = tier == Tier.Mid && visual.LowNode is not null;
        if (visual.HighNode is not null) {
            visual.HighNode.Visible = showHigh;
        }
        if (visual.LowNode is not null) {
            visual.LowNode.Visible = showLow;
        }
        // 临时降级：近档但还没有高模节点时先显示低模，避免空车。
        if (tier == Tier.Near && visual.HighNode is null && visual.LowNode is not null) {
            visual.LowNode.Visible = true;
        }

        // 轮子：高模车体不含轮子，必须用 !desc.sii 的 wheel_f/wheel_r 单独加载；高模显示时挂并显示。
        // 低模（LOD）自带烘进网格的轮子（18/19 款），此时必须隐藏额外轮子，否则一辆车八个轮子。
        TrafficModelInfo? info = asset ?? ResolveModel(visual.ModelName);
        bool showWheels = BuildWheels && info is not null && (tier == Tier.Near || (tier == Tier.Mid && !info.LowIncludesWheels));
        if (showWheels) {
            EnsureWheels(visual, info!);
        }
        if (visual.WheelsRoot is not null) {
            visual.WheelsRoot.Visible = showWheels;
        }

        // Traffic cars are dynamic: the SDFGI marking happened once when the root / prototype was created,
        // not on every tier transition.

    }

    private TrafficModelInfo? ResolveModel(string modelName) =>
        _modelByName.TryGetValue(modelName, out TrafficModelInfo? info) ? info : null;

    // ------------------------------------------------------------------ wheels

    /// <summary>
    /// 懒挂载 4 个轮子（前/后 × 左/右，见 <see cref="TrafficWheelVisuals"/>）。只在车第一次进入
    /// **近档（高模）** 或低模本身不带轮子时调用——高模车体不含轮子，而低模（18/19 款）自带轮子。
    /// </summary>
    private void EnsureWheels(CarVisual visual, TrafficModelInfo asset) {
        if (visual.WheelsRoot is not null || !TrafficWheelVisuals.CanAttach(asset)) {
            return;
        }
        Node3D? holder = _wheels.Attach(visual.Root, asset, visual.Wheels);
        if (holder is null) {
            return;
        }
        visual.WheelsRoot = holder;
        visual.FrontWheelRadius = Mathf.Max(0.05f, asset.FrontWheel.Radius);
        visual.RearWheelRadius = Mathf.Max(0.05f, asset.RearWheel.Radius);
        visual.HasLastWheelPosition = false;
        WheelNodeCount += visual.Wheels.Count;
    }

    /// <summary>
    /// 轮子诊断（回归测试用）：挂点可见性、轮子数量、各轮心世界坐标、最低轮底世界 Y。
    /// <c>centers</c> 顺序固定为 左前、右前、左后、右后。
    /// </summary>
    public bool TryGetWheelDebug(int serialId, out bool visible, out int count, out Vector3[] centers, out float minBottomY) {
        visible = false;
        count = 0;
        centers = [];
        minBottomY = 0f;
        if (!_visuals.TryGetValue(serialId, out CarVisual? visual) || visual.WheelsRoot is null) {
            return false;
        }
        visible = visual.WheelsRoot.Visible;
        count = visual.Wheels.Count;
        centers = new Vector3[count];
        float bottom = float.MaxValue;
        for (int i = 0; i < count; i++) {
            TrafficWheelVisuals.MountedWheel wheel = visual.Wheels[i];
            Vector3 position = wheel.Node.GlobalPosition;
            centers[i] = position;
            bottom = Mathf.Min(bottom, position.Y - wheel.Radius);
        }
        if (count > 0) {
            minBottomY = bottom;
        }
        return true;
    }

    /// <summary>
    /// 车轮滚动诊断：前/后轴累计转角（rad，已 wrap 到 [0, 2π)）。回归测试用它与位移/半径对照。
    /// </summary>
    public bool TryGetWheelSpin(int serialId, out float frontAngle, out float rearAngle) {
        frontAngle = 0f;
        rearAngle = 0f;
        if (!_visuals.TryGetValue(serialId, out CarVisual? visual) || visual.WheelsRoot is null) {
            return false;
        }
        frontAngle = visual.FrontWheelAngle;
        rearAngle = visual.RearWheelAngle;
        return true;
    }

    /// <summary>每个轮子节点的世界旋转四元数（顺序同 <see cref="TryGetWheelDebug"/>；回归测试算角速度轴用）。</summary>
    public bool TryGetWheelRotations(int serialId, out Quaternion[] worldRotations) {
        worldRotations = [];
        if (!_visuals.TryGetValue(serialId, out CarVisual? visual) || visual.WheelsRoot is null) {
            return false;
        }
        worldRotations = new Quaternion[visual.Wheels.Count];
        for (int i = 0; i < worldRotations.Length; i++) {
            worldRotations[i] = visual.Wheels[i].Node.GlobalBasis.GetRotationQuaternion();
        }
        return true;
    }

    /// <summary>
    /// 每个轮子节点的世界 **+X** 轴（顺序同 <see cref="TryGetWheelDebug"/>）。共享轮模型的轮辋/外侧面
    /// 朝模型空间 +X，所以这个轴应指向车外；回归测试用它防止内外侧再被翻反。
    /// </summary>
    public bool TryGetWheelAxes(int serialId, out Vector3[] worldXAxes) {
        worldXAxes = [];
        if (!_visuals.TryGetValue(serialId, out CarVisual? visual) || visual.WheelsRoot is null) {
            return false;
        }
        worldXAxes = new Vector3[visual.Wheels.Count];
        for (int i = 0; i < worldXAxes.Length; i++) {
            worldXAxes[i] = visual.Wheels[i].Node.GlobalBasis.X.Normalized();
        }
        return true;
    }

    private Node3D? BuildMesh(CarVisual visual, TrafficModelInfo? asset, bool high) {
        TrafficModelInfo? info = asset ?? (_modelByName.TryGetValue(visual.ModelName, out TrafficModelInfo? byName) ? byName : null);
        if (info is null) {
            return null;
        }
        string path = high
            ? (info.HighModelPath.Length > 0 ? info.HighModelPath : info.LowModelPath)
            : (info.LowModelPath.Length > 0 ? info.LowModelPath : info.HighModelPath);
        if (string.IsNullOrEmpty(path)) {
            return null;
        }

        Node3D? node;
        if (ShareMeshPrototypes) {
            Node3D? prototype = GetMeshPrototype(path, high);
            if (prototype is null) {
                return null;
            }
            // Duplicate reuses the prototype's ArrayMesh and every Material resource; only the scene nodes
            // are instance state. This is the whole point of the prototype: 120 cars -> 2 PMD parses/model.
            node = (Node3D)prototype.Duplicate();
            MeshPrototypeReuseCount++;
        } else {
            node = BuildMeshDirect(path, out PmgMeshBuilder.BuildReport report);
            if (node is null) {
                return null;
            }
            if (report.MeshBuildErrors > 0) {
                MeshBuildErrors += report.MeshBuildErrors;
            }
        }
        node.Name = high ? "High" : "Low";
        node.RotationDegrees = new Vector3(0f, ModelYawDegrees, 0f);
        node.Visible = true;
        visual.Root.AddChild(node);
        if (high) {
            HighMeshBuildCount++;
        } else {
            LowMeshBuildCount++;
        }
        return node;
    }

    /// <summary>Per-car PMD parse path for the A/B benchmark (no shared prototype).</summary>
    private Node3D? BuildMeshDirect(string path, out PmgMeshBuilder.BuildReport report) {
        report = default;
        var watch = Stopwatch.StartNew();
        Node3D? node;
        try {
            node = PmgMeshBuilder.BuildWithReport(path, false, out report, 0, false);
        } catch (Exception e) {
            watch.Stop();
            BodyMeshParseMs += (float)watch.Elapsed.TotalMilliseconds;
            BodyMeshParseCount++;
            MeshBuildErrors++;
            GD.PushWarning($"TrafficRenderPool: mesh build failed {path}: {e.Message}");
            return null;
        }
        watch.Stop();
        BodyMeshParseMs += (float)watch.Elapsed.TotalMilliseconds;
        BodyMeshParseCount++;
        if (node is null || report.VisualMeshInstances == 0) {
            MeshBuildErrors++;
            return null;
        }
        // Dynamic traffic leaves a moving SDF ghost; mark the built body node exactly once. The shared
        // prototype path marks its prototype once in GetMeshPrototype.
        DynamicGi.MarkDisabled(node);
        return node;
    }

    /// <summary>
    /// Builds (once) the shared hidden body prototype for one (model path, LOD) pair. The prototype stays a
    /// child of the pool; every car receives a <see cref="Node.Duplicate"/> whose Mesh/Material references
    /// point at the same resources.
    /// </summary>
    private Node3D? GetMeshPrototype(string path, bool high) {
        string key = high ? path + "|H" : path + "|L";
        if (_meshPrototypes.TryGetValue(key, out Node3D? cached)) {
            return cached;
        }
        if (_meshPrototypeFailures.Contains(key)) {
            return null;
        }
        try {
            var watch = Stopwatch.StartNew();
            Node3D? node = PmgMeshBuilder.BuildWithReport(path, false, out PmgMeshBuilder.BuildReport report, 0, false);
            watch.Stop();
            BodyMeshParseMs += (float)watch.Elapsed.TotalMilliseconds;
            BodyMeshParseCount++;
            if (node is null || report.VisualMeshInstances == 0) {
                MeshBuildErrors++;
                _meshPrototypeFailures.Add(key);
                return null;
            }
            if (report.MeshBuildErrors > 0) {
                MeshBuildErrors += report.MeshBuildErrors;
            }
            node.Name = key;
            node.Visible = false;
            AddChild(node);
            DynamicGi.MarkDisabled(node);
            _meshPrototypes[key] = node;
            MeshPrototypeCount++;
            return node;
        } catch (Exception e) {
            MeshBuildErrors++;
            _meshPrototypeFailures.Add(key);
            GD.PushWarning($"TrafficRenderPool: mesh prototype failed {path}: {e.Message}");
            return null;
        }
    }

    /// <summary>
    /// World-space centre of the <b>actually rendered</b> body geometry AABB (union of every
    /// <see cref="MeshInstance3D"/> in the body node). Using the rendered meshes instead of the asset
    /// metadata is what makes this assertion catch a model→shell 180° mirror: metadata alone mirrors with
    /// the shell and would still look consistent.
    /// </summary>
    public bool TryGetVisualBodyCenter(int serialId, out Vector3 center) {
        center = default;
        if (!TryGetVisualBodyNode(serialId, out Node3D? body)) {
            return false;
        }
        bool hasPoint = false;
        Vector3 min = Vector3.Zero;
        Vector3 max = Vector3.Zero;
        AccumulateMeshBounds(body!, body!.GlobalTransform, ref hasPoint, ref min, ref max);
        if (!hasPoint) {
            return false;
        }
        center = (min + max) * 0.5f;
        return true;
    }

    private bool TryGetVisualBodyNode(int serialId, out Node3D? body) {
        body = null;
        if (!_visuals.TryGetValue(serialId, out CarVisual? visual)) {
            return false;
        }
        body = visual.Tier == Tier.Mid ? visual.LowNode : visual.HighNode;
        body ??= visual.HighNode ?? visual.LowNode;
        return body is not null && IsInstanceValid(body);
    }

    private static void AccumulateMeshBounds(Node node, Transform3D world, ref bool hasPoint,
        ref Vector3 min, ref Vector3 max) {
        if (node is MeshInstance3D { Mesh: not null } mesh) {
            Aabb aabb = mesh.Mesh.GetAabb();
            for (int sx = -1; sx <= 1; sx += 2) {
                for (int sy = -1; sy <= 1; sy += 2) {
                    for (int sz = -1; sz <= 1; sz += 2) {
                        var corner = new Vector3(
                            sx < 0 ? aabb.Position.X : aabb.End.X,
                            sy < 0 ? aabb.Position.Y : aabb.End.Y,
                            sz < 0 ? aabb.Position.Z : aabb.End.Z);
                        Vector3 point = world * corner;
                        if (!hasPoint) {
                            min = point;
                            max = point;
                            hasPoint = true;
                        } else {
                            min = new Vector3(Mathf.Min(min.X, point.X), Mathf.Min(min.Y, point.Y), Mathf.Min(min.Z, point.Z));
                            max = new Vector3(Mathf.Max(max.X, point.X), Mathf.Max(max.Y, point.Y), Mathf.Max(max.Z, point.Z));
                        }
                    }
                }
            }
        }
        foreach (Node child in node.GetChildren()) {
            Transform3D childWorld = child is Node3D child3D ? world * child3D.Transform : world;
            AccumulateMeshBounds(child, childWorld, ref hasPoint, ref min, ref max);
        }
    }

    // ------------------------------------------------------------------ interpolation

    public override void _Process(double delta) {
        if (_visuals.Count == 0) {
            return;
        }
        var watch = Stopwatch.StartNew();
        float dt = (float)delta;
        WheelSpinNodeUpdates = 0;
        _updateScratch.Clear();
        foreach (CarVisual visual in _visuals.Values) {
            _updateScratch.Add(visual);
        }
        for (int i = 0; i < _updateScratch.Count; i++) {
            CarVisual visual = _updateScratch[i];
            if (visual.DrivenByPhysics) {
                // Accident shell: read the live physics transform every render frame (60/120 Hz), not the
                // 30 Hz Director write. This removes the visible half-rate tearing while sliding/tumbling.
                if (_physicsBridge is not null && _physicsBridge.TryGetState(visual.SerialId, out TrafficShellState state)) {
                    var live = new Transform3D(TrafficDirector.QuaternionToBasis(state.Rotation), state.Position);
                    bool hasGround = _physicsBridge.TryProbeWreckGround(state.Position, out float groundY);
                    visual.Root.GlobalTransform = hasGround ? LiftWreckToWheelPlane(visual, live, groundY) : live;
                }
                continue;
            }
            if (!visual.HasPose) {
                continue;
            }
            visual.PoseAge += dt;
            float interval = Mathf.Max(0.005f, visual.TickInterval);
            // Extrapolate at most one extra interval when a 30 Hz pose arrives late; the old clamp to 1
            // made the whole maxAlpha branch dead code (alpha could never exceed 1).
            float maxAlpha = Mathf.Clamp(MaxExtrapolationSeconds / interval + 1f, 1f, 2f);
            float alpha = Mathf.Clamp(visual.PoseAge / interval, 0f, maxAlpha);
            Vector3 position = visual.PrevPosition.Lerp(visual.TargetPosition, alpha);
            Quaternion rotation = visual.PrevRotation.Slerp(visual.TargetRotation, alpha);
            if (visual.BlendActive) {
                visual.BlendRemaining -= dt;
                float t = visual.BlendTotal <= 0.0001f
                    ? 1f
                    : Mathf.Clamp(1f - visual.BlendRemaining / visual.BlendTotal, 0f, 1f);
                float smooth = t * t * (3f - 2f * t);   // smoothstep：起止都无速度跳变
                position = visual.BlendFromPosition.Lerp(position, smooth);
                rotation = visual.BlendFromRotation.Slerp(rotation, smooth);
                if (visual.BlendRemaining <= 0f) {
                    visual.BlendActive = false;
                }
            }
            var basis = new Basis(rotation);
            visual.Root.GlobalTransform = new Transform3D(basis, position);
            UpdateWheelSpin(visual, basis, position);
        }
        watch.Stop();
        LastUpdateMs = (float)watch.Elapsed.TotalMilliseconds;
        _updateMsRing[_updateMsNext] = LastUpdateMs;
        _updateMsNext = (_updateMsNext + 1) % _updateMsRing.Length;
        if (_updateMsCount < _updateMsRing.Length) {
            _updateMsCount++;
        }
    }

    /// <summary>
    /// 车轮滚动（纯表现层，不进模拟）：按**本帧实际位移沿车头方向的分量**推进转角 θ = s / r，
    /// 所以倒车/被推着走时方向也自动正确，且与插值后的可见位移严格一致。
    ///
    /// <para><b>方向</b>：渲染根 -Z 是车头；轮子挂在绕 Y 180° 的 <c>Wheels</c> 节点下，该节点局部 +X
    /// 对应渲染根 -X。车前进时轮子角速度 ω 指向渲染根 -X，也就是 holder 局部 **+X**——所以前进位移
    /// 对应**正**的 holder-X 转角（从车外看，轮子顶部朝车头方向转）。</para>
    ///
    /// <para><b>成本</b>：只在轮子可见（近档）时计算；每辆车每帧最多 2 个四元数构造（前/后轴，半径
    /// 可能不同）+ 4 次节点旋转赋值，无分配、无查找。中/远档（LOD 自带轮子）只做一次 null/Visible 检查。
    /// 低速（&lt;0.1 mm/帧）与瞬移（&gt;1.5 m/帧，回收复用/事故接管）不推进。</para>
    /// </summary>
    private void UpdateWheelSpin(CarVisual visual, Basis rootBasis, Vector3 position) {
        if (visual.WheelsRoot is null || !visual.WheelsRoot.Visible) {
            visual.HasLastWheelPosition = false;
            return;
        }
        if (!visual.HasLastWheelPosition) {
            visual.LastWheelPosition = position;
            visual.HasLastWheelPosition = true;
            return;
        }
        Vector3 forward = -rootBasis.Z; // render-root -Z is forward
        float moved = (position - visual.LastWheelPosition).Dot(forward);
        visual.LastWheelPosition = position;
        if (Mathf.Abs(moved) < 1e-4f || Mathf.Abs(moved) > 1.5f) {
            return;
        }
        visual.FrontWheelAngle = Mathf.Wrap(visual.FrontWheelAngle + moved / visual.FrontWheelRadius, 0f, Mathf.Tau);
        visual.RearWheelAngle = Mathf.Wrap(visual.RearWheelAngle + moved / visual.RearWheelRadius, 0f, Mathf.Tau);
        // Spin about the holder's local X (the axle): left-multiplying the parent-space rotation keeps the
        // side mirror (BaseRotation) intact.
        Quaternion frontSpin = new(Vector3.Right, visual.FrontWheelAngle);
        Quaternion rearSpin = new(Vector3.Right, visual.RearWheelAngle);
        for (int i = 0; i < visual.Wheels.Count; i++) {
            TrafficWheelVisuals.MountedWheel wheel = visual.Wheels[i];
            if (!IsInstanceValid(wheel.Node)) {
                continue;
            }
            wheel.Node.Quaternion = (wheel.IsFront ? frontSpin : rearSpin) * wheel.BaseRotation;
            WheelSpinNodeUpdates++;
        }
    }

    /// <summary>渲染池更新耗时的 p95（毫秒，非 headless 有意义）。</summary>
    public float GetUpdateP95Ms() {
        if (_updateMsCount == 0) {
            return 0f;
        }
        var copy = new float[_updateMsCount];
        Array.Copy(_updateMsRing, copy, _updateMsCount);
        Array.Sort(copy);
        int index = Mathf.Clamp(Mathf.CeilToInt(copy.Length * 0.95f) - 1, 0, copy.Length - 1);
        return copy[index];
    }

    public string Describe() {
        return $"render(active={ActiveVisualCount} near={NearCount} mid={MidCount} hidden={HiddenCount} " +
               $"created={CreatedNodeCount} reused={ReusedNodeCount} released={ReleasedNodeCount} " +
               $"meshes=h{HighMeshBuildCount}/l{LowMeshBuildCount} " +
               $"protos={MeshPrototypeCount}/reuse={MeshPrototypeReuseCount} " +
               $"parse={BodyMeshParseCount}/{BodyMeshParseMs:F2}ms errors={MeshBuildErrors} " +
               $"wheels(nodes={WheelNodeCount} protos={WheelPrototypeBuildCount} errors={WheelBuildErrors} " +
               $"spinNodes={WheelSpinNodeUpdates}) " +
               $"updateMs(p95/last)={GetUpdateP95Ms():F3}/{LastUpdateMs:F3})";
    }
}
