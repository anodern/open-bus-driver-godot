using System.Collections.Generic;
using SimpleJSON;

namespace BusDriver.Core.fs.units {
    /// <summary>
    /// SII <c>sound_group_data</c> unit: the legacy per-vehicle sound bundle referenced by
    /// <c>driveable_vehicle_data.sdata_ext</c> (exterior) / <c>sdata_int</c> (interior).
    ///
    /// <para>The engine sound needs the four <see cref="SoundEngineData"/> slots
    /// (<c>idle</c>/<c>tick</c>/<c>low_freq</c>/<c>high_freq</c>); body sounds such as horn and
    /// doors are plain <see cref="SoundData"/>. All nested references are relative unit names in the
    /// same document (e.g. <c>idle: .idle</c>), so <see cref="Init"/> resolves them from the
    /// document's unit map, exactly like other SII units with nested references.</para>
    /// </summary>
    public class SoundGroupData: Unit {
        public override string ClassName => "sound_group_data";

        [UnitValue("idle")]
        public SoundEngineData Idle { get; set; }

        [UnitValue("tick")]
        public SoundEngineData Tick { get; set; }

        [UnitValue("low_freq")]
        public SoundEngineData LowFreq { get; set; }

        [UnitValue("high_freq")]
        public SoundEngineData HighFreq { get; set; }

        [UnitValue("air_brake")]
        public SoundData[] AirBrake { get; set; }

        [UnitValue("horn")]
        public SoundData Horn { get; set; }

        [UnitValue("change_gear")]
        public SoundData ChangeGear { get; set; }

        [UnitValue("crash_metal")]
        public SoundData[] CrashMetal { get; set; }

        [UnitValue("crash_soft")]
        public SoundData[] CrashSoft { get; set; }

        [UnitValue("crash_scratch")]
        public SoundData[] CrashScratch { get; set; }

        [UnitValue("passenger_scream")]
        public SoundData[] PassengerScream { get; set; }

        [UnitValue("door_open")]
        public SoundData DoorOpen { get; set; }

        [UnitValue("door_close")]
        public SoundData DoorClose { get; set; }

        [UnitValue("exit_request")]
        public SoundData ExitRequest { get; set; }

        [UnitValue("money")]
        public SoundData Money { get; set; }

        [UnitValue("minus_bonus")]
        public SoundData MinusBonus { get; set; }

        [UnitValue("plus_bonus")]
        public SoundData PlusBonus { get; set; }

        [UnitValue("passenger_happy")]
        public SoundData PassengerHappy { get; set; }

        [UnitValue("passenger_unhappy")]
        public SoundData PassengerUnhappy { get; set; }

        [UnitValue("passenger_enter")]
        public SoundData PassengerEnter { get; set; }

        [UnitValue("next_stop")]
        public SoundData NextStop { get; set; }

        [UnitValue("current_stop")]
        public SoundData CurrentStop { get; set; }

        [UnitValue("reverse")]
        public SoundData Reverse { get; set; }

        [UnitValue("blinker")]
        public SoundData Blinker { get; set; }

        public override void Init(Dictionary<string, Unit> unit) {
            if (rawData == null) {
                return;
            }

            Idle = ResolveEngine("idle", unit);
            Tick = ResolveEngine("tick", unit);
            LowFreq = ResolveEngine("low_freq", unit);
            HighFreq = ResolveEngine("high_freq", unit);

            Horn = ResolveSound("horn", unit);
            DoorOpen = ResolveSound("door_open", unit);
            DoorClose = ResolveSound("door_close", unit);
            ChangeGear = ResolveSound("change_gear", unit);
            ExitRequest = ResolveSound("exit_request", unit);
            Money = ResolveSound("money", unit);
            MinusBonus = ResolveSound("minus_bonus", unit);
            PlusBonus = ResolveSound("plus_bonus", unit);
            PassengerHappy = ResolveSound("passenger_happy", unit);
            PassengerUnhappy = ResolveSound("passenger_unhappy", unit);
            PassengerEnter = ResolveSound("passenger_enter", unit);
            NextStop = ResolveSound("next_stop", unit);
            CurrentStop = ResolveSound("current_stop", unit);
            Reverse = ResolveSound("reverse", unit);
            Blinker = ResolveSound("blinker", unit);

            AirBrake = ResolveArray<SoundData>("air_brake", unit);
            CrashMetal = ResolveArray<SoundData>("crash_metal", unit);
            CrashSoft = ResolveArray<SoundData>("crash_soft", unit);
            CrashScratch = ResolveArray<SoundData>("crash_scratch", unit);
            PassengerScream = ResolveArray<SoundData>("passenger_scream", unit);
        }

        private SoundEngineData ResolveEngine(string key, Dictionary<string, Unit> unit) =>
            Resolve<SoundEngineData>(key, unit);

        private SoundData ResolveSound(string key, Dictionary<string, Unit> unit) =>
            Resolve<SoundData>(key, unit);

        /// <summary>
        /// Resolves one nested relative unit reference (e.g. <c>.idle</c>) from the same SII
        /// document. Missing/wrong-type references return null instead of throwing so a broken
        /// group only loses that voice.
        /// </summary>
        private T Resolve<T>(string key, Dictionary<string, Unit> unit) where T : Unit {
            if (!rawData.HasKey(key) || unit == null) {
                return null;
            }
            string name = rawData[key];
            if (string.IsNullOrWhiteSpace(name)) {
                return null;
            }
            name = name.Trim().Trim('"');
            if (unit.TryGetValue(name, out Unit resolved)) {
                return resolved as T;
            }
            return null;
        }

        /// <summary>
        /// Resolves an indexed SII array (<c>air_brake[0..]</c>) whose elements are relative unit
        /// names. Missing/invalid elements are skipped so one broken slot only loses that sound.
        /// </summary>
        private T[] ResolveArray<T>(string key, Dictionary<string, Unit> unit) where T : Unit {
            if (rawData == null || unit == null) {
                return null;
            }
            if (rawData[key] is not JSONArray array || array.Count == 0) {
                return null;
            }
            var resolved = new List<T>(array.Count);
            foreach (JSONNode node in array) {
                string name = node?.Value?.Trim().Trim('"');
                if (string.IsNullOrEmpty(name)) {
                    continue;
                }
                if (unit.TryGetValue(name, out Unit item) && item is T typed) {
                    resolved.Add(typed);
                }
            }
            return resolved.Count > 0 ? resolved.ToArray() : null;
        }
    }
}
