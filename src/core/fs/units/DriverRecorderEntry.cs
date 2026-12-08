using System.Collections.Generic;
using BusDriver.Core;
using BusDriver.Core.fs;

namespace BusDriver.Core.fs.units {
    /// <summary>
    /// 一条驾驶录像采样（30 Hz）。车的位置不存，只存世界系线/角速度，由回放端按固定步长积分；
    /// 油门/刹车/转向/挡位用于动力与表现，<c>flags</c> 是离散的灯光/操作事件。
    /// </summary>
    public class DriverRecorderEntry: Unit {
        public override string ClassName => "driver_recorder_entry";

        [UnitValue("linear_velocity")]
        public string linearVelocity = "";

        [UnitValue("angular_velocity")]
        public string angularVelocity = "";

        [UnitValue("throttle")]
        public string throttle = "";

        [UnitValue("brake")]
        public string brake = "";

        [UnitValue("steering")]
        public string steering = "";

        [UnitValue("gear")]
        public string gear = "";

        [UnitValue("flags")]
        public string flags = "";

        /// <summary>World-space linear velocity, m/s.</summary>
        public Vec3 LinearVelocity;

        /// <summary>World-space angular velocity, rad/s.</summary>
        public Vec3 AngularVelocity;

        public float Throttle;
        public float Brake;
        public float Steering;
        public int Gear;

        /// <summary>离散事件位：1 = 前照灯开关，2 = 左转向灯，4 = 右转向灯。</summary>
        public int Flags;

        /// <summary>字段解析问题；空表示这一条有效。</summary>
        public string parseError = "";

        public override void Init(Dictionary<string, Unit> unit) {
            LoadAll();
        }

        /// <summary>Reads every field; malformed values keep 0 and set <see cref="parseError"/>.</summary>
        public void LoadAll() {
            if (rawData == null) {
                return;
            }

            linearVelocity = GetOptionalString("linear_velocity") ?? "";
            angularVelocity = GetOptionalString("angular_velocity") ?? "";
            throttle = GetOptionalString("throttle") ?? "";
            brake = GetOptionalString("brake") ?? "";
            steering = GetOptionalString("steering") ?? "";
            gear = GetOptionalString("gear") ?? "";
            flags = GetOptionalString("flags") ?? "";

            LinearVelocity = ReadVector("linear_velocity", linearVelocity);
            AngularVelocity = ReadVector("angular_velocity", angularVelocity);
            Throttle = ReadFloat("throttle", throttle);
            Brake = ReadFloat("brake", brake);
            Steering = ReadFloat("steering", steering);
            Gear = ReadInt("gear", gear);
            Flags = ReadInt("flags", flags);
        }

        Vec3 ReadVector(string key, string raw) {
            if (!Float3Tuple.TryVector(raw, out Vec3 value)) {
                AppendError($"{key} 解析失败");
                return Vec3.Zero;
            }
            return value;
        }

        float ReadFloat(string key, string raw) {
            if (!SiiValueText.TryFloat(raw, out float value) || !float.IsFinite(value)) {
                AppendError($"{key} 解析失败");
                return 0f;
            }
            return value;
        }

        int ReadInt(string key, string raw) {
            // The shipped recordings use "nil" for "no explicit value" (e.g. gear in garage/out).
            string text = SiiValueText.Unquote(raw);
            if (text.Equals("nil", System.StringComparison.OrdinalIgnoreCase)
                || text.Equals("null", System.StringComparison.OrdinalIgnoreCase)) {
                return 0;
            }
            if (!SiiValueText.TryInt(raw, out int value)) {
                AppendError($"{key} 解析失败");
                return 0;
            }
            return value;
        }

        void AppendError(string message) {
            parseError = parseError.Length == 0 ? message : parseError + "; " + message;
        }

        /// <summary>Parses the <c>(x, y, z)</c> tuple used by the velocity fields.</summary>
        static class Float3Tuple {
            public static bool TryVector(string raw, out Vec3 value) {
                value = Vec3.Zero;
                if (string.IsNullOrWhiteSpace(raw)) {
                    return false;
                }
                string text = raw.Trim();
                int open = text.IndexOf('(');
                int close = text.IndexOf(')', open + 1);
                if (open < 0 || close < 0) {
                    return false;
                }
                string[] parts = text[(open + 1)..close].Split(',');
                if (parts.Length != 3) {
                    return false;
                }
                if (!SiiValueText.TryFloat(parts[0], out float x)
                    || !SiiValueText.TryFloat(parts[1], out float y)
                    || !SiiValueText.TryFloat(parts[2], out float z)) {
                    return false;
                }
                if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z)) {
                    return false;
                }
                value = new Vec3(x, y, z);
                return true;
            }
        }
    }
}

