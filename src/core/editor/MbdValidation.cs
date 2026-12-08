using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using BusDriver.Core.fs;

namespace BusDriver.Core.Editor;

public enum MbdIssueSeverity {
    Info,
    Warning,
    Error,
}

/// <summary>一条校验诊断。Code 为稳定机器可读标识（测试断言用），Message 为中文人读信息。</summary>
public sealed class MbdIssue {
    public MbdIssue(MbdIssueSeverity severity, string code, string message,
        uint? originIndex = null, uint? nodeIndex = null) {
        Severity = severity;
        Code = code;
        Message = message;
        OriginIndex = originIndex;
        NodeIndex = nodeIndex;
    }

    public MbdIssueSeverity Severity { get; }
    public string Code { get; }
    public string Message { get; }
    public uint? OriginIndex { get; }
    public uint? NodeIndex { get; }

    public override string ToString() {
        string where = OriginIndex is uint oi
            ? (NodeIndex is uint ni ? $" [origin {oi}/node {ni}]" : $" [origin {oi}]")
            : (NodeIndex is uint n ? $" [node {n}]" : "");
        return $"{Severity.ToString().ToLowerInvariant()} {Code}{where}: {Message}";
    }
}

/// <summary>校验结果：保存前只允许 <see cref="HasErrors"/> 为 false 时落盘。</summary>
public sealed class MbdValidationReport {
    readonly List<MbdIssue> _issues = [];

    public IReadOnlyList<MbdIssue> Issues => _issues;

    public int ErrorCount => _issues.Count(issue => issue.Severity == MbdIssueSeverity.Error);
    public int WarningCount => _issues.Count(issue => issue.Severity == MbdIssueSeverity.Warning);
    public int InfoCount => _issues.Count(issue => issue.Severity == MbdIssueSeverity.Info);
    public bool HasErrors => ErrorCount > 0;
    public bool HasWarnings => WarningCount > 0;

    public IEnumerable<MbdIssue> Errors => _issues.Where(issue => issue.Severity == MbdIssueSeverity.Error);
    public IEnumerable<MbdIssue> Warnings => _issues.Where(issue => issue.Severity == MbdIssueSeverity.Warning);

    internal void Add(MbdIssueSeverity severity, string code, string message,
        uint? originIndex = null, uint? nodeIndex = null) {
        _issues.Add(new MbdIssue(severity, code, message, originIndex, nodeIndex));
    }

    internal void Error(string code, string message, uint? originIndex = null, uint? nodeIndex = null) =>
        Add(MbdIssueSeverity.Error, code, message, originIndex, nodeIndex);

    internal void Warning(string code, string message, uint? originIndex = null, uint? nodeIndex = null) =>
        Add(MbdIssueSeverity.Warning, code, message, originIndex, nodeIndex);

    internal void Info(string code, string message, uint? originIndex = null, uint? nodeIndex = null) =>
        Add(MbdIssueSeverity.Info, code, message, originIndex, nodeIndex);

    public MbdIssue? Find(string code) => _issues.FirstOrDefault(issue => issue.Code == code);
    public bool HasCode(string code) => _issues.Any(issue => issue.Code == code);

    public string Summary() {
        if (_issues.Count == 0) {
            return "validation: OK (0 issues)";
        }
        var sb = new StringBuilder();
        sb.Append($"validation: {ErrorCount} error(s), {WarningCount} warning(s), {InfoCount} info(s)");
        foreach (MbdIssue issue in _issues.Where(i => i.Severity == MbdIssueSeverity.Error).Take(10)) {
            sb.Append("\n  ").Append(issue);
        }
        return sb.ToString();
    }

    public override string ToString() => Summary();
}

/// <summary>保存前校验失败（含逐条诊断），<see cref="Report"/> 可直接展示给用户。</summary>
public sealed class MbdValidationException : InvalidOperationException {
    public MbdValidationException(MbdValidationReport report, string? context = null)
        : base(BuildMessage(report, context)) {
        Report = report;
    }

    public MbdValidationReport Report { get; }

    static string BuildMessage(MbdValidationReport report, string? context) {
        string prefix = string.IsNullOrEmpty(context) ? "MBD 校验失败" : $"MBD 校验失败（{context}）";
        return $"{prefix}：{report.ErrorCount} 个错误\n{report.Summary()}";
    }
}

/// <summary>
/// MBD 保存前校验：结构/计数、引用完整性（origin↔node 两套索引）、节点方向、变长数组长度、
/// Prefab↔PDD 节点数、40 B 尾块长度与口令、序列化长度恒等式。
/// 只产出诊断，不改文档；Error 非空时 <see cref="MbdDocument.SaveAtomic"/> 拒绝落盘。
/// 真实 base 的 13 张可解析地图 + opalin/new1.mbd 在该校验下 0 error（2026-10-29 实测）。
/// </summary>
public static class MbdValidation {
    public const int NodeRecordSize = 37;
    public const int HeaderSize = 12;

    public static MbdValidationReport Validate(MbdFile mbd, MbdTailBlock? tail = null,
        int? expectedFileLength = null) {
        ArgumentNullException.ThrowIfNull(mbd);
        var report = new MbdValidationReport();
        ValidateStructure(mbd, report);
        ValidateTail(mbd, tail, report);
        ValidateNodes(mbd, report);
        ValidateOriginReferences(mbd, report);
        ValidateVariableArrays(mbd, report);
        ValidatePrefabs(mbd, report);
        ValidateSerializedShape(mbd, expectedFileLength, report);
        return report;
    }

    /// <summary>保存前校验：有 Error 直接抛 <see cref="MbdValidationException"/>。</summary>
    public static MbdValidationReport EnsureSavable(MbdFile mbd, MbdTailBlock? tail = null,
        int? expectedFileLength = null, string? context = null) {
        MbdValidationReport report = Validate(mbd, tail, expectedFileLength);
        if (report.HasErrors) {
            throw new MbdValidationException(report, context);
        }
        return report;
    }

    static void ValidateStructure(MbdFile mbd, MbdValidationReport report) {
        if (mbd.origins == null) {
            report.Error("structure.origins-null", "origins 数组为 null");
            return;
        }
        if (mbd.nodes == null) {
            report.Error("structure.nodes-null", "nodes 数组为 null");
            return;
        }
        if (mbd.origins.Length != mbd.originCount) {
            report.Error("structure.origin-count-mismatch",
                $"origins.Length={mbd.origins.Length} ≠ originCount={mbd.originCount}");
        }
        if (mbd.nodes.Length != mbd.nodeCount) {
            report.Error("structure.node-count-mismatch",
                $"nodes.Length={mbd.nodes.Length} ≠ nodeCount={mbd.nodeCount}");
        }
        for (int i = 0; i < mbd.origins.Length; i++) {
            if (mbd.origins[i] == null) {
                report.Error("structure.origin-null", "origin 元素为 null（写出会错位）", originIndex: (uint)i);
            }
        }
        for (int i = 0; i < mbd.nodes.Length; i++) {
            if (mbd.nodes[i] == null) {
                report.Error("structure.node-null", "node 元素为 null（写出会错位）", nodeIndex: (uint)i);
            }
        }
    }

    static void ValidateTail(MbdFile mbd, MbdTailBlock? tail, MbdValidationReport report) {
        MbdTailBlock? effective = tail ?? MbdTailBlock.FromMbd(mbd);
        if (mbd.editorTail != null && mbd.editorTail.Length != MbdFile.EditorTailSize) {
            report.Error("tail.length-invalid",
                $"尾块长度 {mbd.editorTail.Length} B（期望 {MbdFile.EditorTailSize} B）");
        }
        if (effective == null) {
            report.Warning("tail.missing",
                "文档无 40 B 编辑器尾块（旧格式/新建内存文档）；保存不会写尾块，起点/相机不可编辑");
            return;
        }
        if (!effective.HasValidMarker) {
            report.Error("tail.marker-invalid",
                $"尾块口令为 \"{effective.Marker}\"（期望 \"{MbdTailBlock.MarkerText}\"）；编辑器不重写口令，拒绝保存");
        }
        // V7 = top_camera 高度参数，cameraY = V7×10250−250（原版公式，15/15 地图实测 err≈0）。
        // 只有本移植版写侧才保证同步；外部保存的样本也可能出现不一致 → 只告警不阻止保存。
        Vec3 camera = effective.EditorCamera;
        float cameraHeightFromV7 = MbdTailBlock.CameraHeightForParam(effective.CameraParam);
        if (MathF.Abs(cameraHeightFromV7 - camera.y) > 0.05f) {
            report.Warning("tail.v7-camera-mismatch",
                $"V7={effective.CameraParam:F6} 反推相机高度 {cameraHeightFromV7:F3} ≠ 尾块相机 Y {camera.y:F3}" +
                "（V7 应为 (cameraY+250)/10250；编辑器写相机时会自动重算）");
        }
        if (effective.CameraParam < 0f || effective.CameraParam > 1f) {
            report.Warning("tail.v7-out-of-range",
                $"V7={effective.CameraParam:F6} 不在 [0,1]（原版 top_camera 缩放范围；下限为项目假设）");
        }
    }

    static void ValidateNodes(MbdFile mbd, MbdValidationReport report) {
        if (mbd.nodes == null || mbd.origins == null) {
            return;
        }
        for (int i = 0; i < mbd.nodes.Length; i++) {
            MbdNode? node = mbd.nodes[i];
            if (node == null) {
                continue;
            }
            uint nodeIndex = (uint)i;
            // origin 引用：真实 base 数据存在 thisOrigin/backOrigin = 0xFFFFFFFF 的孤立节点/链首，视为合法哨兵。
            if (node.thisOrigin != MbdIndexRemap.None && node.thisOrigin >= mbd.originCount) {
                report.Error("node.this-origin-out-of-range",
                    $"thisOrigin={node.thisOrigin} 越界（originCount={mbd.originCount}）", nodeIndex: nodeIndex);
            }
            if (node.backOrigin != MbdIndexRemap.None && node.backOrigin >= mbd.originCount) {
                report.Error("node.back-origin-out-of-range",
                    $"backOrigin={node.backOrigin} 越界（originCount={mbd.originCount}）", nodeIndex: nodeIndex);
            }
            Vec3 position = node.position;
            if (!float.IsFinite(position.x) || !float.IsFinite(position.y) || !float.IsFinite(position.z)) {
                report.Error("node.position-non-finite",
                    $"position=({position.x},{position.y},{position.z}) 含 NaN/Inf", nodeIndex: nodeIndex);
            }
            Vec3 direction = node.direction;
            if (!float.IsFinite(direction.x) || !float.IsFinite(direction.y) || !float.IsFinite(direction.z)) {
                report.Error("node.direction-non-finite",
                    $"direction=({direction.x},{direction.y},{direction.z}) 含 NaN/Inf", nodeIndex: nodeIndex);
            } else {
                float length = MathF.Sqrt(direction.x * direction.x + direction.y * direction.y +
                    direction.z * direction.z);
                if (length < 1e-6f) {
                    report.Warning("node.direction-zero", "direction 为零向量（非单位方向）", nodeIndex: nodeIndex);
                } else if (MathF.Abs(length - 1f) > 1e-3f) {
                    report.Warning("node.direction-not-unit",
                        $"direction 长度 {length:F6} ≠ 1（不静默修改，仅提示）", nodeIndex: nodeIndex);
                }
            }
        }
    }

    static void ValidateOriginReferences(MbdFile mbd, MbdValidationReport report) {
        if (mbd.origins == null || mbd.nodes == null) {
            return;
        }
        for (int i = 0; i < mbd.origins.Length; i++) {
            Origin? origin = mbd.origins[i];
            if (origin == null) {
                continue;
            }
            foreach ((string field, uint value) in MbdIndexRemap.EnumerateNodeReferences(origin)) {
                if (value == MbdIndexRemap.None) {
                    report.Warning("origin.node-ref-none",
                        $"{field} = 0xFFFFFFFF（无节点引用；编辑器编辑不会产生该值，请确认来源）", originIndex: (uint)i);
                } else if (value >= mbd.nodeCount) {
                    report.Error("origin.node-ref-out-of-range",
                        $"{field}={value} 越界（nodeCount={mbd.nodeCount}）", originIndex: (uint)i);
                }
            }
        }
    }

    static void ValidateRoadBrushes(MbdFile.Road road, MbdValidationReport report, uint originIndex) {
        if (road.brushs == null || road.brushs.Length == 0) {
            return;
        }

        int stampCount = StampDefLoader.Count;
        int materialCount = TerrainDefLoader.MaterialCount;
        for (int i = 0; i < road.brushs.Length; i++) {
            MbdFile.BrushData brush = road.brushs[i];
            if (stampCount > 0 && !StampDefLoader.TryGet((int)brush.stampNum, out _)) {
                report.Warning("origin.brush-stamp-out-of-range",
                    $"brush[{i}].stampNum={brush.stampNum} 超出 stamp.def 条目数 {stampCount}",
                    originIndex: originIndex);
            }

            if (materialCount > 0 && (long)brush.matNum >= materialCount) {
                report.Warning("origin.brush-material-out-of-range",
                    $"brush[{i}].matNum={brush.matNum} 超出 terrain.def 材质数 {materialCount}",
                    originIndex: originIndex);
            }
        }
    }

    static void ValidateVariableArrays(MbdFile mbd, MbdValidationReport report) {
        if (mbd.origins == null) {
            return;
        }
        for (int i = 0; i < mbd.origins.Length; i++) {
            Origin? origin = mbd.origins[i];
            if (origin == null) {
                continue;
            }
            uint originIndex = (uint)i;
            switch (origin) {
                case MbdFile.Road road:
                    CheckCount(road.signCount, road.signs?.Length ?? 0, "signCount", report, originIndex);
                    CheckCount(road.brushCount, road.brushs?.Length ?? 0, "brushCount", report, originIndex);
                    ValidateRoadBrushes(road, report, originIndex);
                    break;
                case MbdFile.Prefab prefab:
                    CheckCount((uint)(prefab.indexs?.Length ?? 0), prefab.terrain?.Length ?? 0,
                        "indexs/terrain", report, originIndex);
                    break;
                case MbdFile.Building building:
                    CheckCount(building.modelCount, building.models?.Length ?? 0, "modelCount", report, originIndex);
                    CheckCount(building.addCount, building.adds?.Length ?? 0, "addCount", report, originIndex);
                    break;
                case MbdFile.Mover mover:
                    CheckCount(mover.nodeCount, mover.nodeIndexs?.Length ?? 0, "nodeCount", report, originIndex);
                    CheckCount(mover.tangentCount, mover.tangents?.Length ?? 0, "tangentCount", report, originIndex);
                    break;
                case MbdFile.QuestPoint questPoint:
                    CheckCount(questPoint.nodeCount, questPoint.nodeIndexs?.Length ?? 0, "nodeCount", report, originIndex);
                    break;
                case MbdFile.MissionPoint missionPoint:
                    if (missionPoint.nodeIndexs == null || missionPoint.nodeIndexs.Length != MbdFile.MissionPoint.NodeCount) {
                        report.Error("origin.missionpoint-node-count",
                            $"nodeIndexs 长度 {missionPoint.nodeIndexs?.Length ?? 0} ≠ {MbdFile.MissionPoint.NodeCount}",
                            originIndex: originIndex);
                    }
                    break;
                case MbdFile.MissionModel missionModel:
                    CheckCount(missionModel.missionCount, missionModel.missionName?.Length ?? 0,
                        "missionCount", report, originIndex);
                    break;
            }
        }
    }

    static void CheckCount(uint declared, int actual, string field, MbdValidationReport report, uint originIndex) {
        if (declared != (uint)actual) {
            report.Error("origin.array-length-mismatch",
                $"{field} 声明 {declared} ≠ 数组长度 {actual}", originIndex: originIndex);
        }
    }

    static void ValidatePrefabs(MbdFile mbd, MbdValidationReport report) {
        if (mbd.origins == null) {
            return;
        }
        int pddCount;
        try {
            pddCount = Cache.GetPddCount();
        } catch (Exception) {
            pddCount = 0;
        }
        for (int i = 0; i < mbd.origins.Length; i++) {
            if (mbd.origins[i] is not MbdFile.Prefab prefab) {
                continue;
            }
            uint originIndex = (uint)i;
            if (pddCount <= 0) {
                // 未挂 base（纯内存 fixture）：Prefab 记录长度无法反查 PDD，跳过并说明。
                report.Info("prefab.pdd-unavailable",
                    $"prefab #{prefab.prefabNum}：prefab.def/PDD 未加载，跳过节点数校验", originIndex: originIndex);
                continue;
            }
            if (prefab.prefabNum >= (uint)pddCount) {
                report.Error("prefab.def-missing",
                    $"prefabNum={prefab.prefabNum} 不在当前 prefab.def（count={pddCount}）",
                    originIndex: originIndex);
                continue;
            }
            PddFile? pdd;
            try {
                pdd = Cache.GetPdd(prefab.prefabNum);
            } catch (Exception e) {
                report.Error("prefab.pdd-load-failed",
                    $"PDD #{prefab.prefabNum} 加载失败：{e.Message}", originIndex: originIndex);
                continue;
            }
            if (pdd == null) {
                report.Warning("prefab.pdd-empty",
                    $"prefab #{prefab.prefabNum} 在 prefab.def 中为空条目", originIndex: originIndex);
                continue;
            }
            int expected = pdd.nodeCount;
            int actual = prefab.indexs?.Length ?? 0;
            if (actual != expected) {
                report.Error("prefab.pdd-node-count-mismatch",
                    $"Prefab #{prefab.prefabNum} 的 indexs 长度 {actual} ≠ PDD nodeCount {expected}",
                    originIndex: originIndex);
            }
        }
    }

    static void ValidateSerializedShape(MbdFile mbd, int? expectedFileLength, MbdValidationReport report) {
        byte[]? bytes = null;
        try {
            bytes = mbd.ToBytes();
        } catch (Exception e) {
            report.Error("file.serialize-failed", $"序列化失败：{e.GetType().Name}: {e.Message}");
            return;
        }
        int nodeBytes = NodeRecordSize * (mbd.nodes?.Length ?? 0);
        int tailBytes = mbd.editorTail?.Length ?? 0;
        int minimum = HeaderSize + nodeBytes + tailBytes;
        if (bytes.Length < minimum) {
            report.Error("file.length-identity",
                $"文件长度 {bytes.Length} B < 12 + 37×{mbd.nodes?.Length ?? 0} + {tailBytes} = {minimum} B");
        }
        if (expectedFileLength is int expected && bytes.Length != expected) {
            report.Error("file.length-mismatch",
                $"序列化长度 {bytes.Length} B ≠ 期望 {expected} B（长度恒等式不成立）");
        }
    }
}
