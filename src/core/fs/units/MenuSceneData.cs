using System.Collections.Generic;
using BusDriver.Core.Game;
using MenuPlacement = BusDriver.Core.Game.SiiPlacement;
using BusDriver.Core.fs;

namespace BusDriver.Core.fs.units {
    /// <summary>
    /// 主菜单背景场景（<c>/def/menu/scenes.sii</c> 及 <c>@include</c> 的 <c>*.sii</c>）。
    /// 一个场景描述：一段车辆录像、候选车型、黑场时长、作者机位（起/终 + 时间窗）、
    /// 是否使用追车镜头，以及天气/天空/太阳预设。
    /// </summary>
    public class MenuSceneData: Unit {
        public override string ClassName => "menu_scene_data";

        public Unit windowLink;

        /// <summary>录像文件（<c>/def/menu/**/*_record.sii</c>），空表示该场景不可用。</summary>
        public string recordedDriveData = "";

        /// <summary>候选车单元名（<c>vehicle.generic1</c> …），每次进场景随机取一个。</summary>
        public string[] feasibleBuses = [];

        public float fadeInTimer;
        public float fadeOutTimer;

        /// <summary>1 = 追车镜头（场景不提供机位）；0 = 使用作者机位。</summary>
        public bool useFollowCamera;

        public MenuPlacement cameraStartPlacement = SiiPlacementText.Identity;
        public MenuPlacement cameraEndPlacement = SiiPlacementText.Identity;

        /// <summary>机位视场角（数据默认 90；主菜单路径未使用，保留给表现层调试）。</summary>
        public float cameraStartFov = 90f;
        public float cameraEndFov = 90f;

        /// <summary>机位插值时间窗（秒）。</summary>
        public float cameraStartTimer;
        public float cameraEndTimer;

        /// <summary>环境/天空/太阳预设号，缺省 -1（数据里通常三者相同）。</summary>
        public int weatherIndex = -1;
        public int skyIndex = -1;
        public int sunIndex = -1;

        /// <summary>字段解析问题（缺失/非法）；空表示全部字段有效。</summary>
        public string parseError = "";

        public override void Init(Dictionary<string, Unit> unit) {
            if (rawData == null) {
                return;
            }
            if (rawData.HasKey("window_link")) {
                unit.TryGetValue(SiiValueText.Unquote(rawData["window_link"]), out windowLink);
            }
            LoadAll();
        }

        /// <summary>Reads every field; safe to call again after <see cref="Unit.rawData"/> was replaced.</summary>
        public void LoadAll() {
            if (rawData == null) {
                return;
            }

            recordedDriveData = SiiValueText.Unquote(GetOptionalString("recorded_drive_data"));

            string[] buses = GetStringArray("feasible_buses");
            feasibleBuses = new string[buses.Length];
            for (int i = 0; i < buses.Length; i++) {
                feasibleBuses[i] = SiiValueText.Unquote(buses[i]);
            }

            fadeInTimer = ReadFloat("fade_in_timer", 0f);
            fadeOutTimer = ReadFloat("fade_out_timer", 0f);
            useFollowCamera = SiiValueText.TryBool(GetOptionalString("use_follow_camera"), out bool follow) && follow;

            cameraStartPlacement = ReadPlacement("camera_start_placement");
            cameraEndPlacement = ReadPlacement("camera_end_placement");
            cameraStartFov = ReadFloat("camera_start_fov", 90f);
            cameraEndFov = ReadFloat("camera_end_fov", 90f);
            cameraStartTimer = ReadFloat("camera_start_timer", 0f);
            cameraEndTimer = ReadFloat("camera_end_timer", 0f);

            weatherIndex = GetOptionalInt("wather_idx") ?? -1;
            skyIndex = GetOptionalInt("sky_idx") ?? -1;
            sunIndex = GetOptionalInt("sun_idx") ?? -1;

            if (string.IsNullOrWhiteSpace(recordedDriveData)) {
                parseError = "recorded_drive_data 缺失";
            } else if (feasibleBuses.Length == 0) {
                parseError = "feasible_buses 为空";
            }
        }

        float ReadFloat(string key, float fallback) {
            return SiiValueText.TryFloat(GetOptionalString(key), out float value) && float.IsFinite(value)
                ? value
                : fallback;
        }

        MenuPlacement ReadPlacement(string key) {
            if (SiiValueText.TryPlacement(GetOptionalString(key), out MenuPlacement placement)) {
                return placement;
            }
            if (HasKey(key)) {
                parseError = string.IsNullOrEmpty(parseError) ? $"{key} 解析失败" : parseError;
            }
            return SiiPlacementText.Identity;
        }
    }
}



