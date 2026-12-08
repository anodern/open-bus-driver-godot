using System.Collections.Generic;
using BusDriver.Core.Game;
using MenuPlacement = BusDriver.Core.Game.SiiPlacement;
using BusDriver.Core.fs;

namespace BusDriver.Core.fs.units {
    /// <summary>
    /// 驾驶录像（<c>driver_recorder</c>）：一组 30 Hz 采样 + 录像起点的车辆位姿。
    /// 主菜单背景把它当“电影回放”逐条喂给车辆。
    /// </summary>
    public class DriverRecorder: Unit {
        public override string ClassName => "driver_recorder";

        /// <summary>条目单元名（<c>entries[i]</c> 的值），与 <see cref="EntryUnits"/> 一一对应。</summary>
        public string[] entries = [];

        /// <summary>解析后的条目；缺失/类型不符的条目会被跳过并记入 <see cref="parseError"/>。</summary>
        public DriverRecorderEntry[] EntryUnits = [];

        /// <summary>录像起始位姿（位置 + 四元数，四元数分量序 x,y,z,w）。</summary>
        public MenuPlacement initialPlacement = SiiPlacementText.Identity;

        /// <summary><c>entries: N</c> 声明的条数；-1 表示文件没写。</summary>
        public int declaredEntryCount = -1;

        /// <summary>结构或字段问题；空表示录像可用。</summary>
        public string parseError = "";

        public override void Init(Dictionary<string, Unit> unit) {
            if (rawData == null) {
                return;
            }

            entries = GetStringArray("entries");
            declaredEntryCount = GetDeclaredCount("entries");

            if (entries.Length == 0) {
                parseError = "entries 为空";
                return;
            }
            if (declaredEntryCount >= 0 && declaredEntryCount != entries.Length) {
                parseError = $"entries 声明 {declaredEntryCount} 条，实际 {entries.Length} 条";
            }

            var resolved = new List<DriverRecorderEntry>(entries.Length);
            for (int i = 0; i < entries.Length; i++) {
                string name = SiiValueText.Unquote(entries[i]);
                if (!unit.TryGetValue(name, out Unit unitValue) || unitValue is not DriverRecorderEntry entry) {
                    AppendError($"entries[{i}] 引用的单元不存在: {name}");
                    continue;
                }
                if (entry.parseError.Length > 0) {
                    AppendError($"entries[{i}] 字段错误: {entry.parseError}");
                }
                resolved.Add(entry);
            }
            EntryUnits = resolved.ToArray();

            if (!SiiValueText.TryPlacement(GetOptionalString("initial_placement"), out MenuPlacement placement)) {
                AppendError("initial_placement 缺失或解析失败");
                initialPlacement = SiiPlacementText.Identity;
            } else {
                initialPlacement = placement;
            }
        }

        void AppendError(string message) {
            parseError = parseError.Length == 0 ? message : parseError + "; " + message;
        }
    }
}



