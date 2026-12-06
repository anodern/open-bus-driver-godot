using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;

namespace BusDriver.Core.Audio;

/// <summary>
/// <c>profile.json</c> 解析器的实现（由 core 音频实现填充）。公共 API 在
/// <see cref="VehicleAudioProfileJson"/>。
///
/// <para><b>运行链</b>：<c>GamePaths.Vfs</c> 读取 <c>audio/vehicles/&lt;profileId&gt;/profile.json</c>
/// → 本解析器（语法 + 语义校验 + 编译）→ <see cref="CompiledVehicleAudioProfile"/> → 素材存在性由
/// <c>VehicleAudioProfile.MarkAvailability</c> 用 VFS 重新标记。本解析器不访问 VFS、不含播放状态。</para>
///
/// <para><b>Schema（schemaVersion = 1）</b>。未知属性被忽略（向前兼容），已识别属性按下列规则严格校验。
/// 所有数值必须是有限 JSON number；所有字符串不得为空。</para>
/// <code>
/// {
///   "schemaVersion": 1,
///   "id": "default_diesel",                    // 可选；缺省 = "default_diesel"；[A-Za-z0-9_.-]{1,64}
///   "fidelity": "generic",                     // 可选；缺省 "generic"；调试/素材来源标签
///   "allowGenericEngineFallback": false,       // 可选；缺省 false。主循环素材全缺失时才允许合成回退
///   "samples": {                               // 可选；采样 Id → 定义（Id 忽略大小写唯一）
///     "engine_idle": {
///       "path": "sound/vehicle/ext/idle_old.ogg", // 必需；游戏相对 VFS 路径（可带前导 /，会被规范化掉）
///       "looped": true,                           // 可选；缺省 true
///       "gainDb": 0.0                             // 可选；缺省 0；[-96, +24]
///     }
///   },
///   "engine": {                                // 可选；缺省为空（发动机静音）
///     "idleRpmReference": 600,                 // 可选；缺省 600；(0, 20000]
///     "maxRpmReference": 2200,                 // 可选；缺省 2200；必须 &gt; idleRpmReference 且 &lt;= 20000
///     "dragTorqueReferenceNm": 300,            // 可选；缺省 300；(0, 1e6]
///     "exhaustBrakeReferenceNm": 420,          // 可选；缺省 420；(0, 1e6]
///     "normalizeLayerGains": true,             // 可选；缺省 true（等功率余量）；原版 parity 配置应为 false
///     "rpmScale": 0.63,                        // 可选；缺省 0.63；(0, 16]；SII 窗口前的转速缩放
///     "rpmSlewUpPerSecond": 800,               // 可选；缺省 800；> 0
///     "rpmSlewDownPerSecond": 400,             // 可选；缺省 400；> 0
///     "loadSlewUpPerSecond": 1.7,              // 可选；缺省 1.7；> 0
///     "loadSlewDownPerSecond": 1.8,            // 可选；缺省 1.8；> 0
///     "useThrottleLoad": true,                 // 可选；缺省 true；false = 用扭矩推导负载（旧行为）
///     "layers": [                              // 可选；缺省 []；最多 32 层；layer id 忽略大小写唯一
///       {
///         "id": "idle",                        // 必需；非空且唯一
///         "kind": "Idle",                      // 必需；"Idle" | "Combustion" | "Mechanical"（忽略大小写）
///         "sample": "engine_idle",             // 必需；必须引用 samples{} 中已有的 Id
///         "minRpm": 100,                       // 必需；(0, 20000]
///         "maxRpm": 1500,                      // 必需；&gt; minRpm，&lt;= 20000
///         "minPitch": 0.45,                    // 可选；缺省 1；(0, 4]
///         "maxPitch": 0.65,                    // 可选；缺省 1；&gt;= minPitch，&lt;= 4
///         "pitchMode": "RpmMapped",            // 可选；缺省 "RpmMapped"；"Natural" = 固定 1.0（原版 idle）
///         "gainDb": 0,                         // 可选；缺省 0；[-96, +24]
///         "gainMode": "PitchWindow",           // 可选；"PitchWindow" | "Custom" | "Constant" | "RpmFadeOut" | "RpmLoadMix"
///         "gainMinRpm": 100,                   // gainMode=Custom 时必需；(0, 20000]
///         "gainMaxRpm": 2200,                  // gainMode=Custom 时必需；&gt; gainMinRpm
///         "gainEdgeFadeRpm": 250,              // 可选；缺省 0；[0, gainMaxRpm-gainMinRpm]
///         "gainRpmWeight": 1.3,                // 可选；缺省 0；[0, 8]；gainMode=RpmLoadMix 时 clampx 的系数
///         "gainLoadWeight": 0.5,               // 可选；缺省 0；[0, 8]；gainMode=RpmLoadMix 时 load 的系数
///         "edgeFadeRpm": 150,                  // 可选；缺省 0；[0, maxRpm-minRpm]（PitchWindow 时的增益边缘）
///         "loadSensitivity": 0,                // 可选；缺省 0；[0, 1]（旧窗口模式的额外负载项）
///         "loadGainFloorDb": 0,                // 可选；缺省 0；[-96, 0]
///         "responseSeconds": 0.08,             // 可选；缺省 0.08；[0.001, 1]
///         "audibleThreshold": 0.02             // 可选；缺省 0.02；[0, 1]
///       }
///     ]
///   },
///   "door": {                                  // 可选
///     "openSample": "door_open",               // 可选；必须引用已有 sample Id
///     "closeSample": "door_close",             // 可选；必须引用已有 sample Id
///     "gainDb": 0                              // 可选；[-96, +24]
///   },
///   "horn": {                                  // 可选
///     "sample": "horn",                        // 可选；必须引用已有 sample Id
///     "gainDb": 0,                             // 可选；[-96, +24]
///     "maxHoldSeconds": 8                      // 可选；缺省 0 = 不限；[0, 3600]
///   },
///   "mix": {                                   // 可选
///     "masterGainDb": 0,                       // 可选；[-96, +24]
///     "engineGainDb": 0,                       // 可选；[-96, +24]
///     "layerFadeSeconds": 0.12                 // 可选；缺省 0.12；[0.001, 2]
///   }
/// }
/// </code>
///
/// <para><b>非法输入的拒绝规则</b>（全部抛 <see cref="FormatException"/>，消息包含 JSON 路径和原因）：
/// 语法错误；根不是对象；schemaVersion 缺失/非整数/非 1；<c>id</c> 非法/为空；samples 重复 Id（忽略大小写）、
/// 路径为空/含 URL/盘符/<c>.</c>/<c>..</c> 段；engine.layers 的 id 为空/重复、kind 未知、sample 未定义、
/// minRpm &lt;= 0 或 minRpm &gt;= maxRpm、pitch &lt;= 0 或 minPitch &gt; maxPitch 或 &gt; 4、
/// gainDb 越界、loadSensitivity 不在 [0,1]、responseSeconds 越界、edgeFadeRpm 越界；door/horn 引用未定义
/// sample；任一数值不是有限 number。未知属性不报错（便于后续 schema 扩展）。</para>
/// </summary>
internal static class VehicleAudioProfileJsonParser {
    private const int MaxSamples = 64;
    private const int MaxLayers = 32;
    private const float MinGainDb = -96f;
    private const float MaxGainDb = 24f;
    private const float MaxPitch = 4f;
    private const float MinResponseSeconds = 0.001f;
    private const float MaxResponseSeconds = 1f;
    private const float MinLayerFadeSeconds = 0.001f;
    private const float MaxLayerFadeSeconds = 2f;
    private const float MaxRpmValue = 20000f;
    private const float MaxTorqueReferenceNm = 1_000_000f;
    private const int MaxProfileIdLength = 64;
    private const int MaxFidelityLength = 64;
    private const int MaxSamplePathLength = 512;

    /// <summary>JSON → 校验 → 编译配置；无效时抛 <see cref="FormatException"/>。</summary>
    public static CompiledVehicleAudioProfile Parse(string jsonText) {
        if (string.IsNullOrWhiteSpace(jsonText)) {
            throw Error("$", "profile.json content is empty");
        }

        JsonDocument document;
        try {
            document = JsonDocument.Parse(jsonText, new JsonDocumentOptions {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });
        } catch (JsonException exception) {
            throw new FormatException(
                $"profile.json: $: invalid JSON syntax ({exception.Message})", exception);
        }

        using (document) {
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) {
                throw Error("$", "root must be a JSON object");
            }

            int schemaVersion = ReadSchemaVersion(root);
            string profileId = ReadOptionalProfileId(root);
            string fidelity = ReadOptionalFidelity(root);
            bool allowGenericEngineFallback = ReadBool(
                root, "allowGenericEngineFallback", "$", fallback: false);

            List<CompiledAudioSample> samples = ReadSamples(root);
            Dictionary<string, string> sampleIds = IndexSamples(samples);

            CompiledEngineAudioProfile engine = ReadEngine(root, sampleIds);
            CompiledDoorAudioProfile door = ReadDoor(root, sampleIds);
            CompiledHornAudioProfile horn = ReadHorn(root, sampleIds);
            CompiledMixProfile mix = ReadMix(root);

            return new CompiledVehicleAudioProfile {
                SchemaVersion = schemaVersion,
                ProfileId = profileId,
                Fidelity = fidelity,
                Samples = samples,
                Engine = engine,
                Door = door,
                Horn = horn,
                Mix = mix,
                AllowGenericEngineFallback = allowGenericEngineFallback,
            };
        }
    }

    private static int ReadSchemaVersion(JsonElement root) {
        if (!TryGetProperty(root, "schemaVersion", "$", out JsonElement element)) {
            throw Error("schemaVersion", "required integer");
        }
        if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt32(out int version)) {
            throw Error("schemaVersion", "must be an integer");
        }
        if (version != VehicleAudioProfile.CurrentSchemaVersion) {
            throw Error("schemaVersion",
                $"unsupported schema version {version}; only {VehicleAudioProfile.CurrentSchemaVersion} is supported");
        }
        return version;
    }

    private static string ReadOptionalProfileId(JsonElement root) {
        if (!TryGetProperty(root, "id", "$", out JsonElement element)) {
            return VehicleAudioProfile.DefaultProfileId;
        }
        string id = ReadStringValue(element, "id");
        if (id.Length > MaxProfileIdLength) {
            throw Error("id", $"must be at most {MaxProfileIdLength} characters");
        }
        foreach (char character in id) {
            if (!char.IsAsciiLetterOrDigit(character) && character is not ('_' or '-' or '.')) {
                throw Error("id",
                    $"invalid character '{character}'; allowed are letters, digits, '_', '-' and '.'");
            }
        }
        return id;
    }

    private static string ReadOptionalFidelity(JsonElement root) {
        if (!TryGetProperty(root, "fidelity", "$", out JsonElement element)) {
            return "generic";
        }
        string fidelity = ReadStringValue(element, "fidelity");
        if (fidelity.Length > MaxFidelityLength) {
            throw Error("fidelity", $"must be at most {MaxFidelityLength} characters");
        }
        return fidelity;
    }

    private static List<CompiledAudioSample> ReadSamples(JsonElement root) {
        var samples = new List<CompiledAudioSample>();
        if (!TryGetProperty(root, "samples", "$", out JsonElement samplesElement)) {
            return samples;
        }
        if (samplesElement.ValueKind != JsonValueKind.Object) {
            throw Error("samples", "must be a JSON object mapping sample ids to definitions");
        }

        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (JsonProperty property in samplesElement.EnumerateObject()) {
            string samplePath = $"samples.{property.Name}";
            string id = property.Name.Trim();
            if (id.Length == 0) {
                throw Error("samples", "sample id must not be empty");
            }
            if (!seenIds.Add(id)) {
                throw Error(samplePath, $"duplicate sample id '{id}' (sample ids are case-insensitive)");
            }
            if (samples.Count >= MaxSamples) {
                throw Error("samples", $"too many samples (maximum {MaxSamples})");
            }
            if (property.Value.ValueKind != JsonValueKind.Object) {
                throw Error(samplePath, "sample definition must be a JSON object");
            }

            if (!TryGetProperty(property.Value, "path", samplePath, out JsonElement pathElement)) {
                throw Error($"{samplePath}.path", "required string");
            }
            string vfsPath = NormalizeSamplePath(
                ReadStringValue(pathElement, $"{samplePath}.path"), $"{samplePath}.path");
            bool looped = ReadBool(property.Value, "looped", samplePath, fallback: true);
            float gainDb = ReadFloat(property.Value, "gainDb", samplePath, fallback: 0f);
            ValidateGain(gainDb, $"{samplePath}.gainDb");

            samples.Add(new CompiledAudioSample {
                Id = id,
                VfsPath = vfsPath,
                Looped = looped,
                GainDb = gainDb,
                Available = true,
                MissingReason = "",
            });
        }
        return samples;
    }

    private static Dictionary<string, string> IndexSamples(IReadOnlyList<CompiledAudioSample> samples) {
        var index = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (CompiledAudioSample sample in samples) {
            index[sample.Id] = sample.Id;
        }
        return index;
    }

    private static CompiledEngineAudioProfile ReadEngine(
        JsonElement root,
        IReadOnlyDictionary<string, string> sampleIds) {
        if (!TryGetProperty(root, "engine", "$", out JsonElement engineElement)) {
            return new CompiledEngineAudioProfile { Layers = Array.Empty<CompiledEngineAudioLayer>() };
        }
        if (engineElement.ValueKind != JsonValueKind.Object) {
            throw Error("engine", "must be a JSON object");
        }

        float idleRpmReference = ReadFloat(
            engineElement, "idleRpmReference", "engine", fallback: 600f);
        ValidatePositiveRpm(idleRpmReference, "engine.idleRpmReference");

        float maxRpmReference = ReadFloat(
            engineElement, "maxRpmReference", "engine", fallback: 2200f);
        ValidatePositiveRpm(maxRpmReference, "engine.maxRpmReference");
        if (maxRpmReference <= idleRpmReference) {
            throw Error("engine.maxRpmReference",
                $"must be greater than engine.idleRpmReference ({idleRpmReference})");
        }

        float dragTorqueReferenceNm = ReadFloat(
            engineElement, "dragTorqueReferenceNm", "engine", fallback: 300f);
        ValidatePositiveTorque(dragTorqueReferenceNm, "engine.dragTorqueReferenceNm");

        float exhaustBrakeReferenceNm = ReadFloat(
            engineElement, "exhaustBrakeReferenceNm", "engine", fallback: 420f);
        ValidatePositiveTorque(exhaustBrakeReferenceNm, "engine.exhaustBrakeReferenceNm");

        bool normalizeLayerGains = ReadBool(
            engineElement, "normalizeLayerGains", "engine", fallback: true);

        float rpmScale = ReadFloat(engineElement, "rpmScale", "engine", fallback: 0.63f);
        if (!float.IsFinite(rpmScale) || rpmScale <= 0f || rpmScale > 16f) {
            throw Error("engine.rpmScale", "must be within (0, 16]");
        }
        float rpmSlewUp = ReadFloat(engineElement, "rpmSlewUpPerSecond", "engine", fallback: 800f);
        float rpmSlewDown = ReadFloat(engineElement, "rpmSlewDownPerSecond", "engine", fallback: 400f);
        ValidateSlewRate(rpmSlewUp, "engine.rpmSlewUpPerSecond");
        ValidateSlewRate(rpmSlewDown, "engine.rpmSlewDownPerSecond");
        float loadSlewUp = ReadFloat(engineElement, "loadSlewUpPerSecond", "engine", fallback: 1.7f);
        float loadSlewDown = ReadFloat(engineElement, "loadSlewDownPerSecond", "engine", fallback: 1.8f);
        ValidateSlewRate(loadSlewUp, "engine.loadSlewUpPerSecond");
        ValidateSlewRate(loadSlewDown, "engine.loadSlewDownPerSecond");
        bool useThrottleLoad = ReadBool(
            engineElement, "useThrottleLoad", "engine", fallback: true);

        return new CompiledEngineAudioProfile {
            IdleRpmReference = idleRpmReference,
            MaxRpmReference = maxRpmReference,
            DragTorqueReferenceNm = dragTorqueReferenceNm,
            ExhaustBrakeReferenceNm = exhaustBrakeReferenceNm,
            NormalizeLayerGains = normalizeLayerGains,
            RpmScale = rpmScale,
            RpmSlewUpPerSecond = rpmSlewUp,
            RpmSlewDownPerSecond = rpmSlewDown,
            LoadSlewUpPerSecond = loadSlewUp,
            LoadSlewDownPerSecond = loadSlewDown,
            UseThrottleLoad = useThrottleLoad,
            Layers = ReadEngineLayers(engineElement, sampleIds),
        };
    }

    private static List<CompiledEngineAudioLayer> ReadEngineLayers(
        JsonElement engineElement,
        IReadOnlyDictionary<string, string> sampleIds) {
        var layers = new List<CompiledEngineAudioLayer>();
        if (!TryGetProperty(engineElement, "layers", "engine", out JsonElement layersElement)) {
            return layers;
        }
        if (layersElement.ValueKind != JsonValueKind.Array) {
            throw Error("engine.layers", "must be a JSON array");
        }

        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int index = 0;
        foreach (JsonElement layerElement in layersElement.EnumerateArray()) {
            string layerPath = $"engine.layers[{index}]";
            index++;
            if (layers.Count >= MaxLayers) {
                throw Error("engine.layers", $"too many layers (maximum {MaxLayers})");
            }
            if (layerElement.ValueKind != JsonValueKind.Object) {
                throw Error(layerPath, "layer must be a JSON object");
            }

            if (!TryGetProperty(layerElement, "id", layerPath, out JsonElement idElement)) {
                throw Error($"{layerPath}.id", "required string");
            }
            string id = ReadStringValue(idElement, $"{layerPath}.id");
            if (!seenIds.Add(id)) {
                throw Error($"{layerPath}.id", $"duplicate layer id '{id}' (layer ids are case-insensitive)");
            }

            if (!TryGetProperty(layerElement, "kind", layerPath, out JsonElement kindElement)) {
                throw Error($"{layerPath}.kind", "required string: \"Idle\", \"Combustion\" or \"Mechanical\"");
            }
            EngineAudioLayerKind kind = ParseLayerKind(kindElement, $"{layerPath}.kind");

            if (!TryGetProperty(layerElement, "sample", layerPath, out JsonElement sampleElement)) {
                throw Error($"{layerPath}.sample", "required sample id");
            }
            string sampleRef = ReadStringValue(sampleElement, $"{layerPath}.sample");
            if (!sampleIds.TryGetValue(sampleRef, out string? sampleId)) {
                throw Error($"{layerPath}.sample",
                    $"references unknown sample '{sampleRef}'; define it under samples{{}}");
            }

            float minRpm = ReadFloat(layerElement, "minRpm", layerPath, fallback: 0f, required: true);
            float maxRpm = ReadFloat(layerElement, "maxRpm", layerPath, fallback: 0f, required: true);
            ValidateLayerRpm(minRpm, maxRpm, layerPath);

            float minPitch = ReadFloat(layerElement, "minPitch", layerPath, fallback: 1f);
            float maxPitch = ReadFloat(layerElement, "maxPitch", layerPath, fallback: 1f);
            ValidateLayerPitch(minPitch, maxPitch, layerPath);

            float gainDb = ReadFloat(layerElement, "gainDb", layerPath, fallback: 0f);
            ValidateGain(gainDb, $"{layerPath}.gainDb");

            float edgeFadeRpm = ReadFloat(layerElement, "edgeFadeRpm", layerPath, fallback: 0f);
            if (!float.IsFinite(edgeFadeRpm) || edgeFadeRpm < 0f || edgeFadeRpm > maxRpm - minRpm) {
                throw Error($"{layerPath}.edgeFadeRpm",
                    $"must be within [0, maxRpm - minRpm = {maxRpm - minRpm}]");
            }

            float loadSensitivity = ReadFloat(
                layerElement, "loadSensitivity", layerPath, fallback: 0f);
            if (!float.IsFinite(loadSensitivity) || loadSensitivity < 0f || loadSensitivity > 1f) {
                throw Error($"{layerPath}.loadSensitivity", "must be within [0, 1]");
            }

            float loadGainFloorDb = ReadFloat(
                layerElement, "loadGainFloorDb", layerPath, fallback: 0f);
            if (!float.IsFinite(loadGainFloorDb) || loadGainFloorDb < MinGainDb || loadGainFloorDb > 0f) {
                throw Error($"{layerPath}.loadGainFloorDb", $"must be within [{MinGainDb}, 0]");
            }

            float responseSeconds = ReadFloat(
                layerElement, "responseSeconds", layerPath, fallback: 0.08f);
            if (!float.IsFinite(responseSeconds)
                || responseSeconds < MinResponseSeconds
                || responseSeconds > MaxResponseSeconds) {
                throw Error($"{layerPath}.responseSeconds",
                    $"must be within [{MinResponseSeconds}, {MaxResponseSeconds}]");
            }

            float audibleThreshold = ReadFloat(
                layerElement, "audibleThreshold", layerPath, fallback: 0.02f);
            if (!float.IsFinite(audibleThreshold) || audibleThreshold < 0f || audibleThreshold > 1f) {
                throw Error($"{layerPath}.audibleThreshold", "must be within [0, 1]");
            }

            EngineAudioPitchMode pitchMode = ParsePitchMode(layerElement, layerPath);
            EngineAudioGainMode gainMode = ParseGainMode(layerElement, layerPath);
            float gainMinRpm = 0f;
            float gainMaxRpm = 0f;
            float gainEdgeFadeRpm = 0f;
            if (gainMode == EngineAudioGainMode.Custom) {
                gainMinRpm = ReadFloat(
                    layerElement, "gainMinRpm", layerPath, fallback: 0f, required: true);
                gainMaxRpm = ReadFloat(
                    layerElement, "gainMaxRpm", layerPath, fallback: 0f, required: true);
                ValidateLayerRpm(gainMinRpm, gainMaxRpm, layerPath + ".gain");
                gainEdgeFadeRpm = ReadFloat(
                    layerElement, "gainEdgeFadeRpm", layerPath, fallback: 0f);
                if (!float.IsFinite(gainEdgeFadeRpm)
                    || gainEdgeFadeRpm < 0f
                    || gainEdgeFadeRpm > gainMaxRpm - gainMinRpm) {
                    throw Error($"{layerPath}.gainEdgeFadeRpm",
                        $"must be within [0, gainMaxRpm - gainMinRpm = {gainMaxRpm - gainMinRpm}]");
                }
            }

            float gainRpmWeight = ReadFloat(
                layerElement, "gainRpmWeight", layerPath, fallback: 0f);
            if (!float.IsFinite(gainRpmWeight) || gainRpmWeight < 0f || gainRpmWeight > 8f) {
                throw Error($"{layerPath}.gainRpmWeight", "must be within [0, 8]");
            }
            float gainLoadWeight = ReadFloat(
                layerElement, "gainLoadWeight", layerPath, fallback: 0f);
            if (!float.IsFinite(gainLoadWeight) || gainLoadWeight < 0f || gainLoadWeight > 8f) {
                throw Error($"{layerPath}.gainLoadWeight", "must be within [0, 8]");
            }

            layers.Add(new CompiledEngineAudioLayer {
                Id = id,
                Kind = kind,
                SampleId = sampleId,
                MinRpm = minRpm,
                MaxRpm = maxRpm,
                MinPitch = minPitch,
                MaxPitch = maxPitch,
                PitchMode = pitchMode,
                GainDb = gainDb,
                GainMode = gainMode,
                GainMinRpm = gainMinRpm,
                GainMaxRpm = gainMaxRpm,
                GainEdgeFadeRpm = gainEdgeFadeRpm,
                GainRpmWeight = gainRpmWeight,
                GainLoadWeight = gainLoadWeight,
                EdgeFadeRpm = edgeFadeRpm,
                LoadSensitivity = loadSensitivity,
                LoadGainFloorDb = loadGainFloorDb,
                ResponseSeconds = responseSeconds,
                AudibleThreshold = audibleThreshold,
            });
        }
        return layers;
    }

    private static CompiledDoorAudioProfile ReadDoor(
        JsonElement root,
        IReadOnlyDictionary<string, string> sampleIds) {
        if (!TryGetProperty(root, "door", "$", out JsonElement doorElement)) {
            return new CompiledDoorAudioProfile();
        }
        if (doorElement.ValueKind != JsonValueKind.Object) {
            throw Error("door", "must be a JSON object");
        }

        string openSampleId = ReadOptionalSampleReference(
            doorElement, "openSample", "door", sampleIds);
        string closeSampleId = ReadOptionalSampleReference(
            doorElement, "closeSample", "door", sampleIds);
        float gainDb = ReadFloat(doorElement, "gainDb", "door", fallback: 0f);
        ValidateGain(gainDb, "door.gainDb");

        return new CompiledDoorAudioProfile {
            OpenSampleId = openSampleId,
            CloseSampleId = closeSampleId,
            GainDb = gainDb,
        };
    }

    private static CompiledHornAudioProfile ReadHorn(
        JsonElement root,
        IReadOnlyDictionary<string, string> sampleIds) {
        if (!TryGetProperty(root, "horn", "$", out JsonElement hornElement)) {
            return new CompiledHornAudioProfile();
        }
        if (hornElement.ValueKind != JsonValueKind.Object) {
            throw Error("horn", "must be a JSON object");
        }

        string sampleId = ReadOptionalSampleReference(hornElement, "sample", "horn", sampleIds);
        float gainDb = ReadFloat(hornElement, "gainDb", "horn", fallback: 0f);
        ValidateGain(gainDb, "horn.gainDb");

        float maxHoldSeconds = ReadFloat(hornElement, "maxHoldSeconds", "horn", fallback: 0f);
        if (!float.IsFinite(maxHoldSeconds) || maxHoldSeconds < 0f || maxHoldSeconds > 3600f) {
            throw Error("horn.maxHoldSeconds", "must be within [0, 3600] (0 = unlimited)");
        }

        return new CompiledHornAudioProfile {
            SampleId = sampleId,
            GainDb = gainDb,
            MaxHoldSeconds = maxHoldSeconds,
        };
    }

    private static CompiledMixProfile ReadMix(JsonElement root) {
        if (!TryGetProperty(root, "mix", "$", out JsonElement mixElement)) {
            return new CompiledMixProfile();
        }
        if (mixElement.ValueKind != JsonValueKind.Object) {
            throw Error("mix", "must be a JSON object");
        }

        float masterGainDb = ReadFloat(mixElement, "masterGainDb", "mix", fallback: 0f);
        ValidateGain(masterGainDb, "mix.masterGainDb");

        float engineGainDb = ReadFloat(mixElement, "engineGainDb", "mix", fallback: 0f);
        ValidateGain(engineGainDb, "mix.engineGainDb");

        float layerFadeSeconds = ReadFloat(
            mixElement, "layerFadeSeconds", "mix", fallback: 0.12f);
        if (!float.IsFinite(layerFadeSeconds)
            || layerFadeSeconds < MinLayerFadeSeconds
            || layerFadeSeconds > MaxLayerFadeSeconds) {
            throw Error("mix.layerFadeSeconds",
                $"must be within [{MinLayerFadeSeconds}, {MaxLayerFadeSeconds}]");
        }

        return new CompiledMixProfile {
            MasterGainDb = masterGainDb,
            EngineGainDb = engineGainDb,
            LayerFadeSeconds = layerFadeSeconds,
        };
    }

    private static string ReadOptionalSampleReference(
        JsonElement parent,
        string propertyName,
        string parentPath,
        IReadOnlyDictionary<string, string> sampleIds) {
        if (!TryGetProperty(parent, propertyName, parentPath, out JsonElement element)) {
            return "";
        }
        string reference = ReadStringValue(element, $"{parentPath}.{propertyName}");
        if (!sampleIds.TryGetValue(reference, out string? sampleId)) {
            throw Error($"{parentPath}.{propertyName}",
                $"references unknown sample '{reference}'; define it under samples{{}}");
        }
        return sampleId;
    }

    private static EngineAudioLayerKind ParseLayerKind(JsonElement element, string path) {
        if (element.ValueKind != JsonValueKind.String) {
            throw Error(path,
                "must be a string: \"Idle\", \"Combustion\" or \"Mechanical\"");
        }
        string text = element.GetString()?.Trim() ?? "";
        if (string.Equals(text, "Idle", StringComparison.OrdinalIgnoreCase)) {
            return EngineAudioLayerKind.Idle;
        }
        if (string.Equals(text, "Combustion", StringComparison.OrdinalIgnoreCase)) {
            return EngineAudioLayerKind.Combustion;
        }
        if (string.Equals(text, "Mechanical", StringComparison.OrdinalIgnoreCase)) {
            return EngineAudioLayerKind.Mechanical;
        }
        throw Error(path,
            $"unknown engine layer kind '{text}'; allowed values are \"Idle\", \"Combustion\", \"Mechanical\"");
    }

    private static EngineAudioPitchMode ParsePitchMode(JsonElement layer, string layerPath) {
        if (!TryGetProperty(layer, "pitchMode", layerPath, out JsonElement element)) {
            return EngineAudioPitchMode.RpmMapped;
        }
        if (element.ValueKind != JsonValueKind.String) {
            throw Error($"{layerPath}.pitchMode", "must be a string: \"RpmMapped\" or \"Natural\"");
        }
        string text = element.GetString()?.Trim() ?? "";
        if (string.Equals(text, "RpmMapped", StringComparison.OrdinalIgnoreCase)) {
            return EngineAudioPitchMode.RpmMapped;
        }
        if (string.Equals(text, "Natural", StringComparison.OrdinalIgnoreCase)) {
            return EngineAudioPitchMode.Natural;
        }
        throw Error($"{layerPath}.pitchMode",
            $"unknown pitch mode '{text}'; allowed values are \"RpmMapped\", \"Natural\"");
    }

    private static EngineAudioGainMode ParseGainMode(JsonElement layer, string layerPath) {
        if (!TryGetProperty(layer, "gainMode", layerPath, out JsonElement element)) {
            return EngineAudioGainMode.PitchWindow;
        }
        if (element.ValueKind != JsonValueKind.String) {
            throw Error($"{layerPath}.gainMode",
                "must be a string: \"PitchWindow\", \"Custom\", \"Constant\", \"RpmFadeOut\" or \"RpmLoadMix\"");
        }
        string text = element.GetString()?.Trim() ?? "";
        if (string.Equals(text, "PitchWindow", StringComparison.OrdinalIgnoreCase)) {
            return EngineAudioGainMode.PitchWindow;
        }
        if (string.Equals(text, "Custom", StringComparison.OrdinalIgnoreCase)) {
            return EngineAudioGainMode.Custom;
        }
        if (string.Equals(text, "Constant", StringComparison.OrdinalIgnoreCase)) {
            return EngineAudioGainMode.Constant;
        }
        if (string.Equals(text, "RpmFadeOut", StringComparison.OrdinalIgnoreCase)) {
            return EngineAudioGainMode.RpmFadeOut;
        }
        if (string.Equals(text, "RpmLoadMix", StringComparison.OrdinalIgnoreCase)) {
            return EngineAudioGainMode.RpmLoadMix;
        }
        throw Error($"{layerPath}.gainMode",
            $"unknown gain mode '{text}'; allowed values are \"PitchWindow\", \"Custom\", \"Constant\", \"RpmFadeOut\", \"RpmLoadMix\"");
    }

    private static void ValidateLayerRpm(float minRpm, float maxRpm, string layerPath) {
        ValidatePositiveRpm(minRpm, $"{layerPath}.minRpm");
        ValidatePositiveRpm(maxRpm, $"{layerPath}.maxRpm");
        if (minRpm >= maxRpm) {
            throw Error(layerPath, $"minRpm ({minRpm}) must be less than maxRpm ({maxRpm})");
        }
    }

    private static void ValidatePositiveRpm(float value, string path) {
        if (!float.IsFinite(value) || value <= 0f || value > MaxRpmValue) {
            throw Error(path, $"must be within (0, {MaxRpmValue}]");
        }
    }

    private static void ValidatePositiveTorque(float value, string path) {
        if (!float.IsFinite(value) || value <= 0f || value > MaxTorqueReferenceNm) {
            throw Error(path, $"must be within (0, {MaxTorqueReferenceNm}]");
        }
    }

    private static void ValidateLayerPitch(float minPitch, float maxPitch, string layerPath) {
        if (!float.IsFinite(minPitch) || minPitch <= 0f || minPitch > MaxPitch) {
            throw Error($"{layerPath}.minPitch", $"must be within (0, {MaxPitch}]");
        }
        if (!float.IsFinite(maxPitch) || maxPitch <= 0f || maxPitch > MaxPitch) {
            throw Error($"{layerPath}.maxPitch", $"must be within (0, {MaxPitch}]");
        }
        if (minPitch > maxPitch) {
            throw Error(layerPath,
                $"minPitch ({minPitch}) must be less than or equal to maxPitch ({maxPitch})");
        }
    }

    private static void ValidateGain(float gainDb, string path) {
        if (!float.IsFinite(gainDb) || gainDb < MinGainDb || gainDb > MaxGainDb) {
            throw Error(path, $"must be within [{MinGainDb}, {MaxGainDb}] dB");
        }
    }

    private static void ValidateSlewRate(float rate, string path) {
        if (!float.IsFinite(rate) || rate <= 0f || rate > 100000f) {
            throw Error(path, "must be within (0, 100000]");
        }
    }

    private static string NormalizeSamplePath(string rawPath, string path) {
        string value = rawPath.Trim().Replace('\\', '/');
        while (value.StartsWith('/')) {
            value = value[1..];
        }
        if (value.Length == 0) {
            throw Error(path, "must be a non-empty game-relative VFS path");
        }
        if (value.Length > MaxSamplePathLength) {
            throw Error(path, $"must be at most {MaxSamplePathLength} characters");
        }
        if (value.Contains("://", StringComparison.Ordinal) || value.Contains(':')) {
            throw Error(path, "must be a game-relative VFS path (no URL scheme and no drive letter)");
        }
        string[] segments = value.Split('/');
        foreach (string segment in segments) {
            if (segment.Length == 0) {
                throw Error(path, "must not contain empty path segments ('//')");
            }
            if (segment == "." || segment == "..") {
                throw Error(path, "must not contain '.' or '..' path segments");
            }
        }
        return value;
    }

    private static float ReadFloat(
        JsonElement parent,
        string propertyName,
        string parentPath,
        float fallback,
        bool required = false) {
        if (!TryGetProperty(parent, propertyName, parentPath, out JsonElement element)) {
            if (required) {
                throw Error($"{parentPath}.{propertyName}", "required number");
            }
            return fallback;
        }
        return ReadFloatValue(element, $"{parentPath}.{propertyName}");
    }

    private static float ReadFloatValue(JsonElement element, string path) {
        if (element.ValueKind != JsonValueKind.Number) {
            throw Error(path, "must be a JSON number");
        }
        if (!element.TryGetDouble(out double value) || !double.IsFinite(value)) {
            throw Error(path, "must be a finite number");
        }
        if (value > float.MaxValue || value < -float.MaxValue) {
            throw Error(path, "number is outside the supported float range");
        }
        return (float)value;
    }

    private static bool ReadBool(
        JsonElement parent,
        string propertyName,
        string parentPath,
        bool fallback) {
        if (!TryGetProperty(parent, propertyName, parentPath, out JsonElement element)) {
            return fallback;
        }
        return element.ValueKind switch {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw Error($"{parentPath}.{propertyName}", "must be a JSON boolean"),
        };
    }

    private static string ReadStringValue(JsonElement element, string path) {
        if (element.ValueKind != JsonValueKind.String) {
            throw Error(path, "must be a JSON string");
        }
        string? value = element.GetString();
        if (string.IsNullOrWhiteSpace(value)) {
            throw Error(path, "must not be empty");
        }
        return value.Trim();
    }

    /// <summary>读取唯一属性；同一对象内重复定义同一属性视为非法（避免静默取其一）。</summary>
    private static bool TryGetProperty(
        JsonElement parent,
        string propertyName,
        string parentPath,
        out JsonElement value) {
        value = default;
        bool found = false;
        foreach (JsonProperty property in parent.EnumerateObject()) {
            if (!string.Equals(property.Name, propertyName, StringComparison.Ordinal)) {
                continue;
            }
            if (found) {
                throw Error($"{parentPath}.{propertyName}", "property is defined more than once");
            }
            value = property.Value;
            found = true;
        }
        return found;
    }

    private static FormatException Error(string path, string message) =>
        new(string.Create(CultureInfo.InvariantCulture, $"profile.json: {path}: {message}"));
}
