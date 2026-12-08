using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using BusDriver.Core;
using BusDriver.Core.Audio;
using BusDriver.Core.Vehicle.Powertrain;
using BusDriver.World;
using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Headless acceptance harness for the P1 battery-electric vehicle (BEV) powertrain
/// (<c>docs/electrified-powertrain-impl.md</c> §6.2, cases E1–E9).
///
/// <para>It builds the shared dev proving ground (enlarged to 4 km), spawns the code-built
/// <see cref="VehiclePresetFactory.BatteryElectricCityBus2Axle"/> bus and drives it through the
/// public scripted input contract (<see cref="ScriptedInputSource"/>, <c>VehicleController.Selector</c>,
/// <c>SetChargePlugInserted</c>, <c>SetPowertrainPowerRequested</c>) plus the read-only adapter
/// surface <see cref="ElectricPowertrain"/> (§5.6). E1–E8 need no <c>base/</c> game data; E9 loads a
/// real SII vehicle through <see cref="VehicleLoader"/> and is skipped (explicit "skipped: no base
/// data" line, not a failure) when the VFS has no mounted game data.</para>
///
/// <para>Every case starts from a hard reset: teleport back to the origin (or the tail slope),
/// zero velocities, reset air/HV/SOC timers, clear analog inputs and command edges, select Neutral
/// and let one second of simulated time settle. The run is deterministic under
/// <c>--fixed-fps 60</c>.</para>
///
/// <code>
/// &amp; 'D:\Application\Godot_v4.8-beta1_mono_win64\Godot_v4.8-beta1_mono_win64_console.exe' ^
///     --path . --headless --fixed-fps 60 scenes/dev/ElectrifiedPowertrainTest.tscn
/// </code>
///
/// <list type="bullet">
/// <item><c>BUSDRIVER_ELECTRIC_TESTS=E1,E2</c> — run a subset. BEV cases are <c>E1..E9</c> (or bare
/// <c>1..9</c>), P2 hybrid cases are <c>H1..H6</c>; a mixed list such as <c>E1,H3</c> is accepted.
/// Unset (or <c>ALL</c>) runs E1–E9 then H1–H6.</item>
/// <item><c>BUSDRIVER_ELECTRIC_JSON=&lt;path&gt;</c> / <c>BUSDRIVER_ELECTRIC_CSV=&lt;path&gt;</c> —
/// dump the per-frame EV/hybrid samples and the per-case measurements (own writers; the dynamics
/// scene's <c>BUSDRIVER_DYNAMICS_*</c> variables are deliberately not hijacked).</item>
/// <item><c>BUSDRIVER_ELECTRIC_LOG=1</c> — one line per simulated second (speed/SOC/HV/powers; on the
/// hybrid it also prints mode/engine rpm/C0/generator/crank).</item>
/// </list>
///
/// <para><b>P2 hybrid cases H1–H6</b> run on a second, code-built
/// <see cref="VehiclePresetFactory.ParallelHybridCityBus2Axle"/> vehicle spawned next to the BEV bus
/// and drive it through the <see cref="HybridPowertrain"/> API (§5.6): supervisor mode, engine run
/// state/rpm, C0 engagement/slip, AMT mechanical gear, generator/crank powers, plus the
/// <c>SetBatterySoc</c>/<c>SetMechanicalGear</c> test hooks. They need no <c>base/</c> data either.</para>
///
/// <para><b>E12/E13 data-driven binding</b> load real SII vehicles through <see cref="VehicleLoader"/> with
/// <c>electrified: null</c> and no <c>BUSDRIVER_POWERTRAIN</c> override, so the only possible source is the
/// project config overlay (<c>config/powertrain/profiles.json</c>): bydbus1 must bind to the battery-electric
/// profile, bydbus2 (config SII overlay) to the parallel-hybrid profile, while an unbound vehicle (remark1)
/// must keep the original diesel chain. Both cases skip with an explicit "skipped: no base data" line
/// (counted as PASS) when no game data is mounted, and free every extra vehicle afterwards.</para>
///
/// <para>Prints one <c>[E#]</c>/<c>[H#]</c> <c>&lt;name&gt; actual=key=value ... PASS/FAIL</c> line per case, a summary,
/// then <c>ElectrifiedPowertrainTest PASS/FAIL</c> and exits 0/1. The exit path forces a GC first
/// (quitting with pending Godot.Collections native finalizers can crash the process on shutdown and
/// mask the verdict). A simulated-time watchdog fails the run if a hung await would otherwise block
/// CI forever.</para>
/// </summary>
public partial class ElectrifiedPowertrainTestScene : Node3D {
    // =============================================================================================
    // Layout / reset
    // =============================================================================================

    /// <summary>
    /// The shared dev pad is enlarged from 400 m to 4 km: the 0→50 km/h run plus the brake/ABS
    /// manoeuvres and the mode changes would otherwise fall off the edge of the 400 m box.
    /// </summary>
    private const float GroundSize = 4000f;

    /// <summary>Settling time after every hard reset before measurement starts.</summary>
    private const float SettleSeconds = 1.0f;

    /// <summary>Bounded wait for HV precharge+READY after a power-on reset (precharge 0.7 + ready 1.0 s).</summary>
    private const float ReadyTimeoutSeconds = 6.0f;

    /// <summary>
    /// Simulated-time watchdog. The P1 BEV suite needs ~171 s; the P2 hybrid cases add engine
    /// start/stop hysteresis windows driven by the profile's MinEngineRunSeconds/MinEngineOffSeconds
    /// (H5 alone can need ~85 s with the core defaults), so the cap is widened conservatively.
    /// </summary>
    private const float SuiteTimeoutSeconds = 620f;

    /// <summary>Second (hybrid) test vehicle spawn point, well clear of the BEV bus at the origin.</summary>
    private static readonly Vector3 HybridSpawn = new(0f, 0f, 320f);

    /// <summary>Slope used by the parking-brake hold test; 6° is a realistic steep urban grade.</summary>
    private const float SlopeDegrees = 6f;

    /// <summary>The slope is built far from the origin so it cannot disturb the flat-pad manoeuvres.</summary>
    private static readonly Vector3 SlopeCenter = new(600f, 0f, 900f);

    // =============================================================================================
    // Acceptance thresholds. Each band is justified where it is declared; every measured value is
    // printed on the [E#] line so a failure is actionable. The bands are intentionally wide enough
    // to survive small integration changes but tight enough to fail a genuinely broken powertrain
    // (no-torque, no-regen, no-interlock, no-compressor, fake-HUD cases).
    // =============================================================================================

    // ---- E1: forward acceleration / reverse / D↔R direction gate ---------------------------------
    /// <summary>0→50 km/h. A 250 kW / ~15.5 t bus needs ~6–9 s; the diesel baseline is 10.8 s.
    /// Band 5–18 s accepts the whole plausible BEV range and fails "no drive" or "wrong power".</summary>
    private const float E1MinT50 = 5f;
    private const float E1MaxT50 = 18f;
    /// <summary>Distance covered while reaching 50 km/h; consistent with the time band above.</summary>
    private const float E1MinDist50 = 15f;
    private const float E1MaxDist50 = 160f;
    /// <summary>Motor shaft power must actually be produced (even a broken derate keeps ~20 kW).</summary>
    private const float E1MinDrivePowerKw = 20f;
    /// <summary>Reverse from standstill must move the bus backwards (negative forward speed).</summary>
    private const float E1ReverseSpeedMs = -0.8f;
    /// <summary>Above the configured direction-change speed, a D→R request must not slam the bus:
    /// 1.2 s of coasting at 30 km/h loses ~1.5 km/h; 8 km/h allows drag/regen noise but fails
    /// "reverse torque applied at speed".</summary>
    private const float E1GateMaxSpeedDropKmh = 8f;
    private const float E1GateSeconds = 1.2f;
    /// <summary>After braking below the direction-change speed, reverse drive must work again.</summary>
    private const float E1GateRecoverySpeedMs = -0.8f;

    // ---- E2: service braking + regen blend + ABS regen exit --------------------------------------
    private const float E2TargetKmh = 50f;
    private const float E2MinBrakeDistance = 10f;
    private const float E2MaxBrakeDistance = 45f;
    private const float E2MinMeanDecel = 1.0f;          // m/s²
    private const float E2MaxMeanDecel = 7.0f;          // m/s²
    /// <summary>Recovered energy must be a meaningful fraction of the stop's kinetic energy
    /// (0.42 kWh at 50 km/h / 15.5 t); 2% is far above noise and far below "all of it".</summary>
    private const float E2MinRegenShare = 0.02f;
    private const float E2MaxRegenShare = 0.90f;
    /// <summary>Friction+regen(+parking/rolling) work vs. kinetic energy: a physically coherent
    /// stop must attribute most of the energy; residual/slip accounting covers the rest.</summary>
    private const float E2MinWorkRatio = 0.45f;
    private const float E2MaxWorkRatio = 1.60f;
    /// <summary>Battery terminal power must go negative (charging) during regen braking.</summary>
    private const float E2MinChargePowerKw = -5f;
    /// <summary>Takeover/ABS modulation must stay bounded; a single-step torque snap shows up as a
    /// huge acceleration delta. 60 m/s³ is well above real brake apply rates (~10 m/s³) for the
    /// regen→friction takeover; ABS cycling is measured separately with a wider explosion guard
    /// (400 m/s³) because a modulation valve step is not the blending takeover under test.</summary>
    private const float E2MaxJerk = 60f;
    private const float E2MaxJerkAbs = 400f;
    /// <summary>ABS evidence: the low-friction stop must modulate the driven wheel for at least this
    /// many frames, and the modulated wheel must have exited regen (0 Nm + tolerance).</summary>
    private const int E2MinAbsFrames = 3;
    private const int E2MinModulatedDrivenFrames = 3;
    private const float E2RegenExitTorqueToleranceNm = 5f;
    /// <summary>A modulated driven wheel is detected from wheel-vs-ground slip during ABS.</summary>
    private const float E2AbsModulatedSlip = 0.15f;

    // ---- E3: low-speed regen exit / reverse regen / no cross-zero acceleration -------------------
    /// <summary>Above ~80% of RegenFadeSpeedMs the regen torque must still be meaningfully applied.</summary>
    private const float E3FadeEvidenceTorqueNm = 30f;
    /// <summary>Below 60% of RegenMinSpeedMs the regen torque must have faded out (5 Nm tolerance at
    /// the wheel is ~noise on a 13.5 t bus).</summary>
    private const float E3FadedTorqueNm = 5f;
    private const float E3StoppedTorqueNm = 1f;
    /// <summary>Friction/handbrake torque at standstill (Nm at the wheels) must hold the bus.</summary>
    private const float E3MinHoldTorqueNm = 500f;
    private const float E3StandstillSpeedKmh = 0.5f;
    private const float E3StandstillDriftM = 0.15f;
    /// <summary>Reverse entry speed for the reverse-regen case: high enough that the gentle 0.2 pedal
    /// keeps the rear wheels rolling (the 0.5 pedal at 2.5 m/s locks them below AbsMinSpeedMs and the
    /// bus then slides to a stop on friction only, which cannot exercise regen).</summary>
    private const float E3ReverseEntrySpeedMs = -4.5f;
    private const float E3ReverseBrakePedal = 0.2f;
    /// <summary>Reverse regen must slow the reverse motion (speed becomes less negative) without
    /// crossing zero into forward drive.</summary>
    private const float E3CrossZeroToleranceMs = 0.15f;
    private const float E3MinReverseRegenPowerKw = 0.5f;
    private const float E3ReverseBrakeSeconds = 2.5f;

    // ---- E4: airborne gating ---------------------------------------------------------------------
    /// <summary>Lift height: at 30 km/h this gives ~1.1 s of free flight, plenty of gated frames.</summary>
    private const float E4LiftHeightM = 7f;
    private const float E4ZeroPowerToleranceKw = 1.0f;
    private const float E4ZeroTorqueToleranceNm = 1.0f;
    /// <summary>Regen work must not increase at all while airborne (no proposal-only charging).</summary>
    private const float E4RegenWorkToleranceKwh = 1e-6f;
    /// <summary>After landing, full throttle must restore drive (speed delta over 1.5 s).</summary>
    private const float E4LandingSpeedGainKmh = 1.5f;
    private const float E4LandingDrivePowerKw = 5f;

    // ---- E5: HV / charge plug / door / parking interlocks ----------------------------------------
    private const float E5NoDriveSpeedKmh = 0.5f;
    private const float E5NoDrivePowerKw = 0.5f;
    private const float E5DriveWorksSpeedKmh = 2.0f;
    private const float E5DriveWindowSeconds = 2.0f;
    private const float E5PlugEngageSeconds = 2.5f;      // PlugEngageSeconds 1.5 s + margin
    private const float E5DoorThrottleCut = 0.01f;
    /// <summary>Parking brake on the 6° slope: 1.5 m of creep over 3 s is already a failed hold.</summary>
    private const float E5SlopeHoldSeconds = 3f;
    private const float E5SlopeMaxRollM = 1.5f;
    /// <summary>Releasing the park brake on the same slope must roll away (proves the slope is real).</summary>
    private const float E5SlopeRollEvidenceM = 0.4f;
    private const float E5SlopePitchMinDeg = 2f;
    private const float E5SlopePitchMaxDeg = 12f;

    // ---- E6: low air pressure + electric compressor ----------------------------------------------
    private const float E6BaselineSeconds = 2f;
    private const float E6CompressorWindowSeconds = 3f;
    /// <summary>Draining ~4 bar below the on-threshold makes the compressor run; it refills at the
    /// pneumatic model's rate (≈0.1–0.5 bar/s), so >0.1 bar in 3 s is unambiguous refill evidence.</summary>
    private const float E6MinRefillBar = 0.1f;
    /// <summary>The 3.5 kW compressor must raise the DC drain measurably above the idle baseline
    /// (≈3.9 kW without HVAC); 1.15x is a conservative "strictly faster" bound.</summary>
    private const float E6DrainRatio = 1.15f;
    private const float E6CompressorPowerBandLow = 0.5f;   // × profile AirCompressorKw
    private const float E6CompressorPowerBandHigh = 1.5f;
    /// <summary>With HV off the compressor must stop: no refill (0.05 bar is sensor/float noise).</summary>
    private const float E6NoRefillToleranceBar = 0.05f;
    /// <summary>A full service-brake application must consume stored air (fail-safe evidence).</summary>
    private const float E6ServiceAirConsumptionBar = 0.1f;

    // ---- E7: accessory loads ---------------------------------------------------------------------
    private const float E7MeasureSeconds = 3f;
    private const float E7AuxAverageSeconds = 1f;
    /// <summary>HVAC adds ~5 kW; require at least 60% of the declared HvacKw and no more than 160%
    /// so a mis-scaled/absent HVAC load is caught without pinning the exact policy.</summary>
    private const float E7HvacAddLow = 0.6f;
    private const float E7HvacAddHigh = 1.6f;
    /// <summary>Energy accounting: measured battery drain vs. reported aux load (+ electronics); the
    /// window allows loss/derate bookkeeping but catches "aux not actually drawn".</summary>
    private const float E7EnergyRatioLow = 0.50f;
    private const float E7EnergyRatioHigh = 1.60f;
    /// <summary>Power steering is at most ~2.2 kW; measured aux at speed must not exceed standstill
    /// aux + all declared accessory loads (sanity upper bound).</summary>
    private const float E7SpeedAuxExtraSlackKw = 3f;
    /// <summary>Compressor contributes ~3.5 kW to the aux load while refilling.</summary>
    private const float E7CompressorAuxLow = 0.5f;

    // ---- E8: HUD / lamps / audio read one snapshot ------------------------------------------------
    private const float E8SocTolerance = 1e-3f;
    private const float E8RpmTolerance = 1f;
    private const float E8PowerToleranceKw = 0.5f;
    private const float E8EnergyToleranceKwh = 0.01f;
    /// <summary>Coasting regen at 25 km/h produces tens of kW; the lamp policy must ignore it.</summary>
    private const float E8CoastRegenEvidenceKw = 5f;

    // ---- E12/E13: data-driven profile binding (config/powertrain/profiles.json) -------------------
    private const string E12BevSii = "/vehicle/driveable/bydbus1.sii";
    private const string E12ExpectedName = "BYD Bus 1 (Battery Electric)";
    private const string E13HybridSii = "/vehicle/driveable/bydbus2.sii";
    private const string E13ExpectedName = "BYD Bus 2 (Parallel Hybrid)";
    private const string E14VvvfSii = "/vehicle/driveable/bydbus3.sii";
    private const string E14ExpectedName = "BYD Bus 3 (VVVF Induction)";
    /// <summary>Unbound vehicle for the original-chain control (catalog has no profile for it).</summary>
    private const string E13DieselSii = "/vehicle/driveable/remark1.sii";
    private const float E12ParkZ = 650f;
    private const float E13HybridParkZ = 700f;
    private const float E14VvvfParkZ = 800f;
    private const float E13DieselParkZ = 750f;

    // ---- E9: loader assembly path -----------------------------------------------------------------
    private const string E9DefaultSii = "/vehicle/driveable/remark1.sii";
    private const float E9ReadyTimeoutSeconds = 10f;

    // ---- E10: charging energy / plug interlock / taper --------------------------------------------
    /// <summary>Seeded mid SOC so the CC phase has headroom; ~150 kW into a 350 kWh pack for 6 s is
    /// ~0.25 kWh (ΔSOC ~7e-4), far above float noise.</summary>
    private const float E10SocSeed = 0.50f;
    private const float E10MeasureSeconds = 6f;
    private const float E10MinChargerPowerKw = 5f;
    /// <summary>Charged energy that must be visible over the window (a broken ApplyExternalCharging
    /// path reports charger power but never increases the battery energy).</summary>
    private const float E10MinChargedEnergyKwh = 0.02f;
    /// <summary>Battery-energy gain vs the integrated charger DC power: the charge efficiency plus
    /// taper bookkeeping; a duplicate settlement would push the ratio well above 1.</summary>
    private const float E10EnergyRatioLow = 0.55f;
    private const float E10EnergyRatioHigh = 1.15f;
    private const float E10MaxChargeSpeedKmh = 0.5f;
    private const float E10MaxChargeDrivePowerKw = 0.5f;
    private const float E10MinTerminalChargeKw = -5f;
    /// <summary>Taper check: CutoffSoc = 0.98 and TaperExponent = 1.6, so at 0.96 SOC the CC-CV
    /// charger may only deliver ((0.98-0.96)/(0.98-0.80))^1.6 ≈ 3% of its peak; 20% is a robust cap
    /// that still fails a charger which keeps the full CC power up to the cutoff.</summary>
    private const float E10TaperSoc = 0.96f;
    private const float E10TaperMaxFraction = 0.20f;
    private const float E10TaperSeconds = 2.5f;
    private const float E10UnplugDriveKmh = 2f;

    // ---- E11: ambient temperature / thermal derate and heating loads -------------------------------
    private const float E11AmbientNormal = 25f;
    /// <summary>Cold ambient: Cabin heater (HvacHeatingKw 4.0 instead of HvacKw 5.0) plus battery
    /// heater (BatteryHeaterKw 1.5) ⇒ the declared accessory ledger must grow by ~0.5 kW vs 25 °C.</summary>
    private const float E11AmbientCold = -5f;
    private const float E11AmbientHot = 55f;
    private const float E11MeasureSeconds = 2f;
    private const float E11MinColdAuxDeltaKw = 0.3f;
    private const float E11MinColdDrainRatio = 1.03f;
    /// <summary>Battery discharge derate runs 45→60 °C, so at 55 °C the available drive power should be
    /// roughly a third; 0.75× still catches an absent derate while tolerating model slack.</summary>
    private const float E11MaxHotPowerFraction = 0.75f;
    private const float E11HotTempMin = 40f;
    private const float E11HotTempMax = 60f;
    private const float E11ColdTempMax = 20f;
    private const float E11WarmupSeconds = 2f;

    // ---- H1: electric launch → engine start → C0 engagement ---------------------------------------
    /// <summary>At least half a second of engine-off electric launch must be observable before the
    /// engine start request is honoured. The supervisor's load-start trigger fires immediately at
    /// throttle >= 0.75 (and once moving at >= 0.35), and Reset seeds the off-timer, so the EV launch
    /// is measured at a 0.30 pedal: it keeps the engine off while still delivering useful torque.</summary>
    private const float H1MinLaunchSeconds = 0.5f;
    private const float H1LaunchThrottle = 0.30f;
    private const float H1LaunchSeconds = 1.2f;
    private const float H1MinLaunchPowerKw = 5f;
    /// <summary>Crank power must be visible while the motor drags the engine (the 700 Nm crank torque
    /// at a rising 0..500 rpm is several kW of shaft work).</summary>
    private const float H1MinCrankPowerKw = 0.1f;
    private const float H1MinCrankRpm = 100f;
    /// <summary>C0 is considered engaged/slipping-closed below 5% slip (the profile ramps over
    /// AmtTorqueRampSeconds = 0.6 s and then locks).</summary>
    private const float H1MaxC0Slip = 0.05f;
    /// <summary>Engagement/takeover jerk cap. The C0 ramp is 0.6 s, but the engine torque itself steps
    /// when the engine transitions Cranking→Running, so a per-frame acceleration step of up to
    /// ~2.5 m/s² (150 m/s³ at 60 Hz) is legitimate engagement behaviour; measured ~115 m/s³. Anything
    /// above this is a hard torque snap rather than the documented ramp.</summary>
    private const float H1MaxJerk = 150f;
    private const float H1PostEngagePowerKw = 20f;
    private const float H1TimeoutSlackSeconds = 10f;

    // ---- H2: engine start reaction torque / energy ------------------------------------------------
    private const float H2MinCrankPowerKw = 0.2f;
    /// <summary>700 Nm over the ~0.7 s crank to 500 rpm is ~3 kJ shaft work (0.0008 kWh) plus motor/
    /// inverter losses; 5e-4 kWh is well above float noise and well below a free start.</summary>
    private const float H2MinCrankEnergyKwh = 5e-4f;
    /// <summary>Battery energy drop must cover a meaningful share of the integrated crank power (the
    /// rest is inverter loss/aux and SOC-window bookkeeping). 30% catches "rpm without energy".</summary>
    private const float H2MinEnergyRatio = 0.30f;
    private const float H2MaxStandstillWheelDriveKw = 2f;
    /// <summary>Sum of |wheel MotorTorque| that still counts as "no drive torque at the wheels"
    /// while the motor is cranking the engine through C0 (or while Kgear is neutral).</summary>
    private const float H2MaxZeroDriveNm = 50f;
    private const float H2MinEngineRpmRatio = 0.8f;
    private const float H2MaxSpeedKmh = 0.5f;

    // ---- H3: charge / assist ----------------------------------------------------------------------
    private const float H3MinGeneratorKw = 0.5f;
    /// <summary>During charge mode the SOC must not keep falling beyond float noise: the generator
    /// covers the drive+aux demand, so the net SOC change over a 3 s window is ~0 or positive.</summary>
    private const float H3MaxSocFallDuringCharge = 2e-4f;
    private const float H3MinAssistExtraKw = 10f;
    private const float H3MinAssistMotorKw = 20f;
    private const float H3MaxGeneratorKwInAssist = 0.5f;

    // ---- H4: AMT shift torque interrupt -----------------------------------------------------------
    private const float H4MaxShiftDriveKw = 5f;
    private const float H4PostShiftPowerKw = 20f;
    private const float H4ShiftTimeoutSeconds = 30f;
    private const float H4ResumeSeconds = 1.5f;
    private const float H4MaxJerk = 200f;

    // ---- H5: SOC hysteresis (no chatter) ----------------------------------------------------------
    private const float H5MinWindowSeconds = 30f;
    private const int H5MinTransitions = 2;
    private const int H5MaxTransitionsAbsolute = 12;
    /// <summary>Measured dwell time must be at least 75% of the profile's MinEngineRunSeconds /
    /// MinEngineOffSeconds (one frame of timer/bookkeeping slack).</summary>
    private const float H5TimerTolerance = 0.75f;

    // ---- H6: C0 / Kgear mechanical-path semantics -------------------------------------------------
    private const float H6MinEvDriveKw = 10f;
    /// <summary>Pedal used for the engine-off EV drive: below the supervisor's 0.35 moving / 0.75
    /// load start triggers, so the engine stays off and C0 stays open (the point of the case).</summary>
    private const float H6EvThrottle = 0.30f;
    private const float H6MaxZeroDriveNm = 50f;        // sum |wheel MotorTorque| with Kgear neutral
    private const float H6MaxZeroRegenNm = 1f;
    private const float H6MaxZeroPowerKw = 0.5f;
    private const float H6RestoreDriveKw = 5f;

    // =============================================================================================
    // State
    // =============================================================================================

    private VehicleController _vehicle = null!;
    private ScriptedInputSource _input = null!;
    private VehicleController _bevVehicle = null!;
    private ScriptedInputSource _bevInput = null!;
    private VehicleController? _hybridVehicle;
    private ScriptedInputSource? _hybridInput;
    private VehicleDashboardHud? _hud;
    private readonly List<WheelController> _drivenWheels = new();
    private Vector3 _slopeNormal = Vector3.Up;
    private Vector3 _slopeSurfacePoint = Vector3.Zero;
    private Basis _slopeBasis = Basis.Identity;

    private HashSet<string>? _onlyTests;
    private float _dt = 1f / 60f;
    private float _simTime;
    private float _lastLogTime = -10f;
    private bool _logPerSecond;

    private double _watchdog;
    private bool _finished;

    private readonly List<CaseResult> _results = new();
    private readonly List<EvSample> _samples = new();

    // =============================================================================================
    // Lifecycle
    // =============================================================================================

    public override async void _Ready() {
        try {
            await RunAllAsync();
        } catch (Exception e) {
            GD.PrintErr($"ElectrifiedPowertrainTest: unhandled exception: {e}");
            RecordSuiteFailure($"unhandled exception: {e.Message}");
            FinishAfterFatal();
        }
    }

    public override void _Process(double delta) {
        if (_finished) {
            return;
        }

        _watchdog += delta;
        if (_watchdog > SuiteTimeoutSeconds) {
            RecordSuiteFailure($"watchdog timeout ({_watchdog:F1} s simulated) — a hung await would block CI");
            FinishAfterFatal();
        }
    }

    /// <summary>
    /// Fails the run after an unhandled exception or the watchdog. Before the vehicle exists there is
    /// nothing to export, so print the verdict directly; otherwise reuse the normal summary path.
    /// </summary>
    private void FinishAfterFatal() {
        if (_finished) {
            return;
        }
        if (_vehicle == null) {
            GD.Print("ElectrifiedPowertrainTest FAIL");
            Finish(2);
            return;
        }
        FinishRun();
    }

    private async Task RunAllAsync() {
        _dt = 1f / Mathf.Max(Engine.PhysicsTicksPerSecond, 1);
        _logPerSecond = ReadBoolEnv("BUSDRIVER_ELECTRIC_LOG");

        GD.Print("==================================================");
        GD.Print("ElectrifiedPowertrainTest: P1 BEV acceptance (E1–E9)");

        BuildWorld();
        await RawFrames(1); // let the QueueFree()'d props disappear before spawning the bus
        CreateVehicle();
        CacheDrivenWheels();

        _hud = new VehicleDashboardHud { Name = "ElectrifiedDashboard", Target = _vehicle };
        AddChild(_hud);
        await RawFrames(2);

        _onlyTests = ParseTestFilter();
        VehiclePreset preset = _vehicle.Preset;
        if (_vehicle.Electric == null) {
            // The preset claims electrification but no adapter exists: fail loudly instead of running
            // the whole suite against a null surface.
            GD.PrintErr("ElectrifiedPowertrainTest: BatteryElectricCityBus2Axle() produced no Electric "
                        + "adapter (Preset.Electrified missing or rejected); cannot run E1–E9.");
            GD.Print("ElectrifiedPowertrainTest FAIL");
            Finish(2);
            return;
        }
        ElectricPowertrain ev = _vehicle.Electric;
        ev.Reset();
        GD.Print($"ElectrifiedPowertrainTest: preset=\"{preset.DisplayName}\" mass={preset.Mass:F0}kg "
                 + $"wheels={_vehicle.GetWheels().Count} driven={_drivenWheels.Count} "
                 + $"physics=1/{Engine.PhysicsTicksPerSecond}s ground={GroundSize:F0}m "
                 + $"hvac={preset.Electrified?.HvacKw:F1}kW traction=EV kind={ev.Definition.Kind}");
        GD.Print(_onlyTests == null
            ? "ElectrifiedPowertrainTest: running E1..E14 (BEV/config) then H1..H6 (P2 hybrid)"
            : $"ElectrifiedPowertrainTest: running selected tests {FormatSelectedTests(_onlyTests)}");
        GD.Print("==================================================");

        if (Wanted("E1")) {
            await RunE1Async();
        }
        if (Wanted("E2")) {
            await RunE2Async();
        }
        if (Wanted("E3")) {
            await RunE3Async();
        }
        if (Wanted("E4")) {
            await RunE4Async();
        }
        if (Wanted("E5")) {
            await RunE5Async();
        }
        if (Wanted("E6")) {
            await RunE6Async();
        }
        if (Wanted("E7")) {
            await RunE7Async();
        }
        if (Wanted("E8")) {
            await RunE8Async();
        }
        if (Wanted("E9")) {
            await RunE9Async();
        }
        // P3 cases: charging energy / plug interlock (E10) and ambient/thermal derate (E11). They run
        // on the BEV bus before the hybrid vehicle is spawned.
        if (Wanted("E10")) {
            await RunE10Async();
        }
        if (Wanted("E11")) {
            await RunE11Async();
        }
        // P3+: data-driven config binding (bydbus1 BEV / bydbus2 hybrid) + original diesel control.
        if (Wanted("E12")) {
            await RunE12Async();
        }
        if (Wanted("E13")) {
            await RunE13Async();
        }
        if (Wanted("E14")) {
            await RunE14Async();
        }

        // P2 hybrid cases run on a second, code-built hybrid vehicle (the BEV bus stays parked at the
        // origin). Running them last keeps the E cases' single-vehicle assumptions untouched.
        if (Wanted("H1") || Wanted("H2") || Wanted("H3") || Wanted("H4") || Wanted("H5") || Wanted("H6")) {
            await RunHybridCasesAsync();
        }

        FinishRun();
    }

    /// <summary>
    /// Spawns the code-built parallel-hybrid bus, switches the shared harness helpers to it, runs the
    /// requested H cases and restores the BEV bus as the active vehicle afterwards.
    /// </summary>
    private async Task RunHybridCasesAsync() {
        if (!await SwitchToHybridVehicleAsync()) {
            return;
        }

        if (Wanted("H1")) {
            await RunH1Async();
        }
        if (Wanted("H2")) {
            await RunH2Async();
        }
        if (Wanted("H3")) {
            await RunH3Async();
        }
        if (Wanted("H4")) {
            await RunH4Async();
        }
        if (Wanted("H5")) {
            await RunH5Async();
        }
        if (Wanted("H6")) {
            await RunH6Async();
        }

        // Restore the BEV vehicle for the report/summary path (HUD target and preset metadata).
        _vehicle = _bevVehicle;
        _input = _bevInput;
        CacheDrivenWheels();
        if (_hud != null) {
            _hud.Target = _bevVehicle;
        }
    }

    /// <summary>
    /// Creates the hybrid vehicle and makes it the active vehicle for the shared reset/step helpers.
    /// Returns false (and records a failure for every requested H case) when the preset or adapter is
    /// missing, so the summary reports an actionable failure instead of silently skipping cases.
    /// </summary>
    private async Task<bool> SwitchToHybridVehicleAsync() {
        try {
            _hybridInput = new ScriptedInputSource();
            _hybridVehicle = new VehicleController {
                Name = "HybridBus",
                Preset = VehiclePresetFactory.ParallelHybridCityBus2Axle(),
                ReadPlayerInput = true,
                AutoBuild = true,
                InputSource = _hybridInput,
            };
            AddChild(_hybridVehicle);
            _hybridVehicle.GlobalTransform = new Transform3D(Basis.Identity, HybridSpawn);
            VehicleSpawnHelper.PlaceAtRest(_hybridVehicle, 0f);
            await RawFrames(2);

            HybridPowertrain? hybrid = _hybridVehicle.Hybrid;
            if (hybrid == null) {
                FailHybridCases("ParallelHybridCityBus2Axle() produced no Hybrid adapter "
                                + "(Preset.Electrified missing/rejected or Kind != ParallelHybrid)");
                return false;
            }

            _vehicle = _hybridVehicle;
            _input = _hybridInput;
            CacheDrivenWheels();
            // Consumers must read the hybrid snapshot while the H cases run (E8 analog: task-8 acceptance).
            if (_hud != null) {
                _hud.Target = _hybridVehicle;
            }
            VehiclePreset preset = _vehicle.Preset;
            GD.Print($"ElectrifiedPowertrainTest: hybrid preset=\"{preset.DisplayName}\" mass={preset.Mass:F0}kg "
                     + $"wheels={_vehicle.GetWheels().Count} driven={_drivenWheels.Count} "
                     + $"kind={hybrid.Definition.Kind} engine={preset.Engine?.MaxRpm:F0}rpm "
                     + $"startSoc={hybrid.Definition.SocStartEngineBelow:F2} stopSoc={hybrid.Definition.SocStopEngineAbove:F2} "
                     + $"minRun={hybrid.Definition.MinEngineRunSeconds:F1}s minOff={hybrid.Definition.MinEngineOffSeconds:F1}s");
            return true;
        } catch (Exception e) {
            FailHybridCases($"hybrid vehicle setup threw: {e.Message}");
            return false;
        }
    }

    private void FailHybridCases(string reason) {
        GD.PrintErr($"ElectrifiedPowertrainTest: {reason}");
        for (int index = 1; index <= 6; index++) {
            string id = $"H{index}";
            if (!Wanted(id)) {
                continue;
            }
            CaseResult result = Begin(100 + index, $"hybrid-case-not-runnable-{id}");
            result.Actual("setup_failed", true);
            result.Fail(reason);
            FinishTest(result, 0);
        }
    }

    // =============================================================================================
    // World / vehicle / reset
    // =============================================================================================

    /// <summary>
    /// Shared dev environment, flattened like the dynamics scene (the ramp/kerb/bumps would excite the
    /// suspension and pollute the straight-line measurements) and enlarged to 4 km. A 6° tail slope is
    /// added far away for the parking-brake hold test.
    /// </summary>
    private void BuildWorld() {
        VehicleTestWorld.BuildEnvironment(this);

        foreach (string name in new[] { "Ramp", "Kerb", "Bump0", "Bump1", "Bump2", "Bump3" }) {
            GetNodeOrNull<Node>(name)?.QueueFree();
        }

        var ground = GetNodeOrNull<Node>("Ground");
        if (ground != null) {
            foreach (Node child in ground.GetChildren()) {
                if (child is CollisionShape3D { Shape: BoxShape3D box }) {
                    box.Size = new Vector3(GroundSize, 1f, GroundSize);
                }
            }
        }

        BuildSlope();
    }

    private void BuildSlope() {
        float radians = Mathf.DegToRad(-SlopeDegrees);
        _slopeBasis = new Basis(Vector3.Right, radians);
        _slopeNormal = _slopeBasis * Vector3.Up;
        _slopeSurfacePoint = SlopeCenter + _slopeNormal * 0.5f;

        var slope = new StaticBody3D {
            Name = "Slope",
            Position = SlopeCenter,
            Rotation = new Vector3(radians, 0f, 0f),
            CollisionLayer = WorldPhysicsLayers.Road,
            CollisionMask = 0,
        };
        AddChild(slope);
        slope.AddChild(new CollisionShape3D { Shape = new BoxShape3D { Size = new Vector3(80f, 1f, 400f) } });
    }

    private void CreateVehicle() {
        _input = new ScriptedInputSource();
        _vehicle = new VehicleController {
            Name = "ElectricBus",
            Preset = VehiclePresetFactory.BatteryElectricCityBus2Axle(),
            ReadPlayerInput = true,
            AutoBuild = true,
            InputSource = _input,
        };
        AddChild(_vehicle);
        _bevVehicle = _vehicle;
        _bevInput = _input;
        TeleportToOrigin();
    }

    private void CacheDrivenWheels() {
        _drivenWheels.Clear();
        foreach (VehicleAxle axle in _vehicle.Axles) {
            if (!axle.Preset.IsPowered) {
                continue;
            }
            _drivenWheels.Add(axle.Left);
            _drivenWheels.Add(axle.Right);
        }
    }

    /// <summary>Places the bus at the origin with zero velocity and identity heading (+Z forward).</summary>
    private void TeleportToOrigin() {
        _vehicle.GlobalTransform = new Transform3D(Basis.Identity, Vector3.Zero);
        ClearMotionAndTorques();
    }

    /// <summary>Places the bus on the tail slope, aligned with the incline (nose pointing uphill).</summary>
    private void PlaceOnSlope() {
        // Clear velocities/torques first (that helper parks the body on flat ground), then override the
        // transform: the slope surface is 0.5 m above the pad at its centre and tilted by 6 degrees.
        ClearMotionAndTorques();
        _vehicle.GlobalTransform = new Transform3D(_slopeBasis, _slopeSurfacePoint + _slopeNormal * 1.2f);
        _vehicle.LinearVelocity = Vector3.Zero;
        _vehicle.AngularVelocity = Vector3.Zero;
        _vehicle.Sleeping = false;
    }

    private void ClearMotionAndTorques() {
        _vehicle.LinearVelocity = Vector3.Zero;
        _vehicle.AngularVelocity = Vector3.Zero;
        _vehicle.Sleeping = false;
        VehicleSpawnHelper.PlaceAtRest(_vehicle, 0f);
        foreach (WheelController wheel in _vehicle.GetWheels()) {
            wheel.MotorTorque = 0f;
            wheel.BrakeTorque = 0f;
            wheel.RegenTorque = 0f;
        }
    }

    /// <summary>
    /// Full hard reset between cases: clear inputs/edges, Neutral, HVAC off, release the park brake,
    /// refill the air reservoir, reset the EV runtime state (SOC/temperatures/HV timers), unplug the
    /// charge connector, request power, teleport to the origin and settle. Waits for READY unless
    /// <paramref name="powerOn"/> is false (E5's "before READY" sub-case).
    /// </summary>
    private async Task ResetAsync(bool powerOn = true) {
        ClearInputs();
        _vehicle.Selector = DriveSelector.Neutral;
        _vehicle.HvacOn = false;
        _vehicle.DrivingSystems.SetParkingBrakeRequested(false);
        _vehicle.Brakes.ParkingBrakeRequested = false;
        _vehicle.Brakes.ResetAirSystem();
        // Single electrified reset hook: resets both the BEV adapter and the P2 hybrid (supervisor,
        // engine run state, C0, timers) so every case starts from a clean engine-off state.
        _vehicle.ResetElectrifiedState();
        _vehicle.SetChargePlugInserted(false);
        _vehicle.SetPowertrainPowerRequested(powerOn);
        TeleportToActiveSpawn();
        await StepSeconds(SettleSeconds);
        if (powerOn) {
            await WaitReadyAsync(ReadyTimeoutSeconds);
        }
    }

    /// <summary>Hard reset onto the tail slope, optionally with the parking brake applied.</summary>
    private async Task ResetOnSlopeAsync(bool park) {
        ClearInputs();
        _vehicle.Selector = DriveSelector.Neutral;
        _vehicle.HvacOn = false;
        _vehicle.Brakes.ResetAirSystem();
        _vehicle.ResetElectrifiedState();
        _vehicle.SetChargePlugInserted(false);
        _vehicle.SetPowertrainPowerRequested(true);
        _vehicle.DrivingSystems.SetParkingBrakeRequested(park);
        _vehicle.Brakes.ParkingBrakeRequested = park;
        PlaceOnSlope();
        await StepSeconds(2f);
        await WaitReadyAsync(ReadyTimeoutSeconds);
    }

    /// <summary>Teleports the active vehicle to its own spawn (BEV at the origin, hybrid at +Z 320 m).</summary>
    private void TeleportToActiveSpawn() {
        Vector3 spawn = ReferenceEquals(_vehicle, _hybridVehicle) ? HybridSpawn : Vector3.Zero;
        _vehicle.GlobalTransform = new Transform3D(Basis.Identity, spawn);
        ClearMotionAndTorques();
    }

    private void ClearInputs() {
        _input.Throttle = 0f;
        _input.Brake = 0f;
        _input.Steer = 0f;
        _input.Clutch = 0f;
        _input.Handbrake = 0f;
        _vehicle.Commands.ClearEdges();
    }

    private async Task<bool> WaitReadyAsync(float timeoutSeconds) {
        int limit = MaxFrames(timeoutSeconds);
        for (int i = 0; i < limit; i++) {
            if (ActiveReady) {
                return true;
            }
            await StepFrames(1);
        }
        return ActiveReady;
    }

    /// <summary>READY of whichever electrified adapter the active vehicle owns (BEV or P2 hybrid).</summary>
    private bool ActiveReady => _vehicle.Electric is { Ready: true } || _vehicle.Hybrid is { Ready: true };

    // =============================================================================================
    // Frame helpers / telemetry sampling
    // =============================================================================================

    private async Task RawFrames(int count) {
        for (int i = 0; i < count; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame);
        }
    }

    /// <summary>Advances one physics frame and records one EV sample (used by the JSON/CSV dumps).</summary>
    private async Task StepFrames(int count) {
        for (int i = 0; i < count; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame);
            _simTime += _dt;
            EvSample sample = CaptureSample();
            _samples.Add(sample);
            if (_logPerSecond && _simTime - _lastLogTime >= 1f) {
                _lastLogTime = _simTime;
                LogSample(sample);
            }
        }
    }

    private Task StepSeconds(float seconds) => StepFrames(MaxFrames(seconds));

    private int MaxFrames(float seconds) => Mathf.Max(1, Mathf.CeilToInt(seconds / _dt));

    private EvSample CaptureSample() {
        ElectricPowertrain? ev = _vehicle.Electric;
        HybridPowertrain? hybrid = _vehicle.Hybrid;
        PowertrainStepResult? snap = ev?.Snapshot ?? hybrid?.Snapshot;
        var sample = new EvSample {
            Test = _results.Count > 0 ? _results[^1].Index : 0,
            Time = _simTime,
            SpeedKmh = _vehicle.SpeedKmh,
            ForwardSpeed = _vehicle.ForwardSpeed,
            Throttle = _vehicle.Input.Throttle,
            Brake = _vehicle.Input.Brake,
            Selector = (int)_vehicle.Selector,
            Soc = ev?.Soc ?? hybrid?.Soc ?? 0f,
            EnergyKwh = ev?.EnergyKwh ?? hybrid?.EnergyKwh ?? 0f,
            HvState = (int)(ev?.HvState ?? hybrid?.HvState ?? HighVoltageState.Off),
            Ready = ev?.Ready ?? hybrid?.Ready ?? false,
            Charging = ev?.Charging ?? hybrid?.Charging ?? false,
            MotorRpm = ev?.MotorRpm ?? hybrid?.MotorRpm ?? 0f,
            MotorTorqueNm = ev?.MotorTorqueNm ?? hybrid?.MotorTorqueNm ?? 0f,
            DrivePowerKw = ev?.DrivePowerKw ?? hybrid?.DrivePowerKw ?? 0f,
            RegenPowerKw = ev?.RegenPowerKw ?? hybrid?.RegenPowerKw ?? 0f,
            AuxPowerKw = ev?.AuxPowerKw ?? hybrid?.AuxPowerKw ?? 0f,
            CompressorPowerKw = ev?.CompressorPowerKw ?? hybrid?.CompressorPowerKw ?? 0f,
            TerminalPowerKw = snap?.TerminalPowerKw ?? 0f,
            RegenBrakeTorqueNm = ev?.RegenBrakeTorqueNm ?? hybrid?.RegenBrakeTorqueNm ?? 0f,
            BrakeLamp = _vehicle.Lights?.BrakeLightOn ?? false,
            AbsActive = _vehicle.Aids.AbsActive,
            CompressorRunning = ev?.CompressorRunning ?? hybrid?.CompressorRunning ?? false,
            GroundedWheels = _vehicle.GroundedWheelCount,
            // ---- P2 hybrid live state (zeros/defaults on the BEV) ----
            HybridMode = (int)(hybrid?.Mode ?? HybridMode.Ready),
            EngineState = (int)(hybrid?.EngineState ?? EngineRunState.Off),
            EngineRpm = hybrid?.EngineRpm ?? 0f,
            EngineRunning = hybrid?.EngineRunning ?? false,
            C0Engaged = hybrid?.C0Engaged ?? false,
            C0Slip = hybrid?.C0Slip ?? 0f,
            GeneratorPowerKw = hybrid?.GeneratorPowerKw ?? 0f,
            CrankPowerKw = hybrid?.CrankPowerKw ?? 0f,
            MechanicalGear = hybrid?.MechanicalGear ?? 0,
        };
        return sample;
    }

    private void LogSample(EvSample sample) {
        string hybridInfo = sample.EngineRunning || sample.EngineRpm > 0.5f || sample.C0Engaged
                            || sample.GeneratorPowerKw > 0.1f || sample.CrankPowerKw > 0.1f
                            || sample.MechanicalGear != 0
            ? $" hmode={sample.HybridMode} eng={sample.EngineRpm:F0}rpm run={sample.EngineRunning} "
              + $"c0={sample.C0Engaged}/{sample.C0Slip:F2} gen={sample.GeneratorPowerKw:F1}kW "
              + $"crank={sample.CrankPowerKw:F1}kW gear={sample.MechanicalGear}"
            : string.Empty;
        GD.Print($"[EVlog] t={sample.Time:F1}s speed={sample.SpeedKmh:F1}km/h sel={sample.Selector} "
                 + $"soc={sample.Soc:F4} hv={sample.HvState} ready={sample.Ready} "
                 + $"rpm={sample.MotorRpm:F0} drive={sample.DrivePowerKw:F1}kW regen={sample.RegenPowerKw:F1}kW "
                 + $"aux={sample.AuxPowerKw:F1}kW comp={sample.CompressorRunning} "
                 + $"terminal={sample.TerminalPowerKw:F1}kW grounded={sample.GroundedWheels}{hybridInfo}");
    }

    // =============================================================================================
    // E1 — forward acceleration, reverse from standstill, D/R direction gate
    // =============================================================================================

    private async Task RunE1Async() {
        CaseResult result = Begin(1, "forward-acceleration-reverse-direction-gate");

        // ---- (a) 0→50 km/h from standstill in Drive -------------------------------------------
        await ResetAsync();
        _vehicle.Selector = DriveSelector.Drive;
        float socStart = Soc();
        float energyStart = EnergyKwh();
        Vector3 startPosition = _vehicle.GlobalPosition;

        bool finite = true;
        float t50 = -1f;
        float dist50 = 0f;
        float maxSpeedKmh = 0f;
        float maxDrivePowerKw = 0f;
        float maxMotorRpm = 0f;
        int frames = 0;
        int limit = MaxFrames(30f);
        _input.Throttle = 1f;
        while (frames < limit) {
            await StepFrames(1);
            frames++;
            maxSpeedKmh = Mathf.Max(maxSpeedKmh, _vehicle.SpeedKmh);
            maxDrivePowerKw = Mathf.Max(maxDrivePowerKw, _vehicle.Electric?.DrivePowerKw ?? 0f);
            maxMotorRpm = Mathf.Max(maxMotorRpm, _vehicle.Electric?.MotorRpm ?? 0f);
            finite &= FiniteAll();
            if (t50 < 0f && _vehicle.SpeedKmh >= 50f) {
                t50 = frames * _dt;
                dist50 = FlatDistance(startPosition, _vehicle.GlobalPosition);
                break;
            }
        }
        _input.Throttle = 0f;
        float socEnd = Soc();
        float energyDrop = energyStart - EnergyKwh();

        result.Actual("t50_s", t50);
        result.Actual("dist50_m", dist50);
        result.Actual("max_speed_kmh", maxSpeedKmh);
        result.Actual("max_drive_power_kw", maxDrivePowerKw);
        result.Actual("max_motor_rpm", maxMotorRpm);
        result.Actual("soc_start", socStart, "F5");
        result.Actual("soc_end", socEnd, "F5");
        result.Actual("energy_drop_kwh", energyDrop, "F5");
        result.Actual("finite", finite);

        if (!finite) {
            result.Fail("non-finite value during acceleration");
        }
        if (t50 < 0f) {
            result.Fail($"did not reach 50 km/h within 30 s (max {maxSpeedKmh:F1} km/h, "
                        + $"max drive {maxDrivePowerKw:F1} kW)");
        } else if (t50 < E1MinT50 || t50 > E1MaxT50) {
            result.Fail($"0–50 km/h took {t50:F2} s, expected {E1MinT50:F0}–{E1MaxT50:F0} s");
        }
        if (dist50 < E1MinDist50 || dist50 > E1MaxDist50) {
            result.Fail($"distance to 50 km/h {dist50:F1} m, expected {E1MinDist50:F0}–{E1MaxDist50:F0} m");
        }
        if (maxDrivePowerKw < E1MinDrivePowerKw) {
            result.Fail($"peak motor drive power {maxDrivePowerKw:F1} kW < {E1MinDrivePowerKw:F0} kW");
        }
        if (maxSpeedKmh <= 0.1f) {
            result.Fail("speed never rose while full throttle was applied");
        }
        // Driving only: the battery must be drawn down (no free motion, no regen-to-SOC gain).
        if (!(socEnd < socStart - 1e-5f)) {
            result.Fail($"SOC did not decrease while driving ({socStart:F5} -> {socEnd:F5})");
        }

        // ---- (b) reverse from standstill ------------------------------------------------------
        await ResetAsync();
        _vehicle.Selector = DriveSelector.Reverse;
        float reverseSocStart = Soc();
        float reverseEnergyStart = EnergyKwh();
        float minReverseSpeed = 0f;
        float maxRegenWhileDrivingReverse = 0f;
        finite = true;
        frames = 0;
        limit = MaxFrames(4f);
        _input.Throttle = 1f;
        while (frames < limit) {
            await StepFrames(1);
            frames++;
            minReverseSpeed = Mathf.Min(minReverseSpeed, _vehicle.ForwardSpeed);
            maxRegenWhileDrivingReverse = Mathf.Max(maxRegenWhileDrivingReverse, _vehicle.Electric?.RegenPowerKw ?? 0f);
            finite &= FiniteAll();
        }
        _input.Throttle = 0f;
        float reverseSocEnd = Soc();
        float reverseEnergyDrop = reverseEnergyStart - EnergyKwh();
        bool reverseMoved = minReverseSpeed <= E1ReverseSpeedMs;

        result.Actual("reverse_min_speed_ms", minReverseSpeed);
        result.Actual("reverse_energy_drop_kwh", reverseEnergyDrop, "F5");
        result.Actual("reverse_soc_start", reverseSocStart, "F5");
        result.Actual("reverse_soc_end", reverseSocEnd, "F5");
        result.Actual("reverse_regen_power_kw", maxRegenWhileDrivingReverse, "F2");
        if (!finite) {
            result.Fail("non-finite value during reverse acceleration");
        }
        if (!reverseMoved) {
            result.Fail($"reverse from standstill did not move backwards "
                        + $"(min forward speed {minReverseSpeed:F2} m/s)");
        }
        if (!(reverseSocEnd < reverseSocStart - 1e-5f)) {
            result.Fail($"SOC did not decrease while reversing ({reverseSocStart:F5} -> {reverseSocEnd:F5})");
        }
        if (maxRegenWhileDrivingReverse > 5f) {
            result.Fail($"regen produced {maxRegenWhileDrivingReverse:F1} kW while the throttle was applied in reverse");
        }

        // ---- (c) D/R direction gate above the configured direction-change speed ---------------
        await ResetAsync();
        _vehicle.Selector = DriveSelector.Drive;
        bool accelerated = await AccelerateToAsync(30f, 20f);
        float gateEntryKmh = _vehicle.SpeedKmh;
        float directionChangeMaxMs = _vehicle.Electric?.Definition.Traction.DirectionChangeMaxSpeedMs ?? 0.5f;
        _vehicle.Selector = DriveSelector.Reverse;
        _input.Throttle = 1f;
        float gateMinKmh = gateEntryKmh;
        bool gateFlagSeen = false;
        float gateMaxDrivePowerKw = 0f;
        frames = 0;
        limit = MaxFrames(E1GateSeconds);
        while (frames < limit) {
            await StepFrames(1);
            frames++;
            gateMinKmh = Mathf.Min(gateMinKmh, _vehicle.SpeedKmh);
            PowertrainStepResult? snap = _vehicle.Electric?.Snapshot;
            if (snap != null) {
                gateFlagSeen |= (snap.DriveLimit & TorqueLimitReason.DirectionGate) != TorqueLimitReason.None;
            }
            gateMaxDrivePowerKw = Mathf.Max(gateMaxDrivePowerKw, _vehicle.Electric?.DrivePowerKw ?? 0f);
        }
        _input.Throttle = 0f;
        float gateSpeedDropKmh = gateEntryKmh - gateMinKmh;

        // Then brake below the direction-change speed: reverse drive must be available again.
        _input.Brake = 1f;
        await WaitUntilAsync(() => _vehicle.SpeedKmh < directionChangeMaxMs * 3.6f * 0.6f, MaxFrames(15f));
        _input.Brake = 0f;
        await StepSeconds(0.3f);
        float recoveryStartSpeed = _vehicle.ForwardSpeed;
        _input.Throttle = 1f;
        float recoveryMinSpeed = recoveryStartSpeed;
        frames = 0;
        limit = MaxFrames(3f);
        while (frames < limit) {
            await StepFrames(1);
            frames++;
            recoveryMinSpeed = Mathf.Min(recoveryMinSpeed, _vehicle.ForwardSpeed);
        }
        _input.Throttle = 0f;

        result.Actual("gate_entry_kmh", gateEntryKmh);
        result.Actual("gate_speed_drop_kmh", gateSpeedDropKmh);
        result.Actual("gate_direction_change_max_ms", directionChangeMaxMs);
        result.Actual("gate_limit_flag_seen", gateFlagSeen);
        result.Actual("gate_max_drive_power_kw", gateMaxDrivePowerKw);
        result.Actual("gate_recovery_min_speed_ms", recoveryMinSpeed);

        if (!accelerated) {
            result.Fail("could not reach 30 km/h before the D/R direction-gate test");
        }
        if (gateSpeedDropKmh > E1GateMaxSpeedDropKmh) {
            result.Fail($"speed dropped {gateSpeedDropKmh:F1} km/h in {E1GateSeconds:F1} s after a D→R "
                        + $"request at {gateEntryKmh:F1} km/h (> {directionChangeMaxMs:F2} m/s); "
                        + $"reverse torque was applied above the direction-change speed "
                        + $"(max reverse-side drive power {gateMaxDrivePowerKw:F1} kW)");
        }
        if (!gateFlagSeen) {
            result.Fail("a D→R request above the direction-change speed did not report "
                        + "TorqueLimitReason.DirectionGate");
        }
        if (recoveryMinSpeed > E1GateRecoverySpeedMs) {
            result.Fail($"reverse drive did not resume below the direction-change speed "
                        + $"(min forward speed {recoveryMinSpeed:F2} m/s)");
        }

        FinishTest(result, _samples.Count);
    }

    // =============================================================================================
    // E2 — service braking, regen/friction blend, takeover jerk, ABS regen exit
    // =============================================================================================

    private async Task RunE2Async() {
        CaseResult result = Begin(2, "service-braking-regen-blend-abs-exit");

        // ---- (a) 50→0 km/h with full service brake on dry tarmac ------------------------------
        await ResetAsync();
        _vehicle.Selector = DriveSelector.Drive;
        bool accelerated = await AccelerateToAsync(E2TargetKmh, 25f);
        float entrySpeedMs = Mathf.Max(_vehicle.ForwardSpeed, 0.1f);
        float entrySpeedKmh = _vehicle.SpeedKmh;
        float socAtBrake = Soc();
        float kineticKwh = 0.5f * _vehicle.Preset.Mass * entrySpeedMs * entrySpeedMs / 3.6e6f;
        Vector3 brakeStart = _vehicle.GlobalPosition;

        float brakeWorkJ = 0f;
        float regenWorkJ = 0f;
        float minTerminalKw = float.MaxValue;
        float minStoreKw = float.MaxValue;
        float maxRegenPowerKw = 0f;
        float recoveredKwh = 0f;            // integral of negative battery terminal power (charging)
        float regenLedgerKwh = 0f;          // sum of the per-step RegenBrakeWorkKwh ledger values
        float maxJerkTakeover = 0f;
        float maxJerkAbs = 0f;
        float maxJerkLockup = 0f;
        float jerkContextSpeedKmh = 0f;
        float jerkContextTime = 0f;
        float absJerkContextSpeedKmh = 0f;
        float absJerkContextTime = 0f;
        float lockupJerkContextSpeedKmh = 0f;
        bool previousAbs = false;
        int framesSinceAbsChange = 999;
        // Below AbsMinSpeedMs the ABS can no longer modulate: the full service brake then locks the
        // wheels and the wheel solver's low-speed lockup produces a one-frame decel step. That is the
        // pre-existing diesel friction-brake behaviour (VehicleDynamicsTest T3 does not assert jerk),
        // not the regen→friction takeover, so it is classified and bounded separately.
        float absMinSpeedMs = _vehicle.Preset.DrivingAids?.AbsMinSpeedMs ?? 2.0f;
        float lockupSpeedMs = absMinSpeedMs + 0.3f;
        float previousAccel = _vehicle.LongitudinalAcceleration;
        bool finite = true;
        bool absSeen = false;
        int frames = 0;
        int limit = MaxFrames(25f);
        _input.Throttle = 0f;
        _input.Brake = 1f;
        while (frames < limit) {
            previousAccel = _vehicle.LongitudinalAcceleration;
            await StepFrames(1);
            frames++;
            PowertrainStepResult? snap = _vehicle.Electric?.Snapshot;
            if (snap != null) {
                minTerminalKw = Mathf.Min(minTerminalKw, snap.TerminalPowerKw);
                minStoreKw = Mathf.Min(minStoreKw, snap.BatteryStorePowerKw);
                if (snap.TerminalPowerKw < 0f) {
                    recoveredKwh += -snap.TerminalPowerKw * _dt / 3600f;
                }
                // RegenBrakeWorkKwh is the energy of THIS physics step (kWh), not an odometer: sum it.
                regenLedgerKwh += Mathf.Max(snap.RegenBrakeWorkKwh, 0f);
            }
            maxRegenPowerKw = Mathf.Max(maxRegenPowerKw, _vehicle.Electric?.RegenPowerKw ?? 0f);
            bool absNow = _vehicle.Aids.AbsActive;
            absSeen |= absNow;
            framesSinceAbsChange = absNow != previousAbs ? 0 : framesSinceAbsChange + 1;
            previousAbs = absNow;
            if (_dt > 1e-6f && frames > 1) {
                float jerk = Mathf.Abs(_vehicle.LongitudinalAcceleration - previousAccel) / _dt;
                float speedAbsNow = Mathf.Abs(_vehicle.ForwardSpeed);
                // Three regimes: (a) ABS-active/ABS-transition frames = valve modulation events;
                // (b) below AbsMinSpeedMs the ABS is not eligible and the full service brake locks the
                // wheels (pre-existing friction/wheel-solver lockup, same as the diesel baseline);
                // (c) everything else is the regen→friction takeover being asserted here.
                bool absRelated = absNow || framesSinceAbsChange <= 2;
                if (absRelated) {
                    if (jerk > maxJerkAbs) {
                        maxJerkAbs = jerk;
                        absJerkContextTime = frames * _dt;
                        absJerkContextSpeedKmh = _vehicle.SpeedKmh;
                    }
                } else if (speedAbsNow <= lockupSpeedMs) {
                    if (jerk > maxJerkLockup) {
                        maxJerkLockup = jerk;
                        lockupJerkContextSpeedKmh = _vehicle.SpeedKmh;
                    }
                } else if (jerk > maxJerkTakeover) {
                    maxJerkTakeover = jerk;
                    jerkContextSpeedKmh = _vehicle.SpeedKmh;
                    jerkContextTime = frames * _dt;
                }
            }
            foreach (WheelController wheel in _vehicle.GetWheels()) {
                brakeWorkJ += wheel.FrictionBrakeWorkJ + wheel.ParkingBrakeWorkJ + wheel.RollingResistanceWorkJ;
                regenWorkJ += wheel.RegenWorkJ;
            }
            finite &= FiniteAll();
            if (_vehicle.SpeedKmh <= 0.5f) {
                break;
            }
        }
        _input.Brake = 0f;
        float brakeEndSpeed = Mathf.Max(_vehicle.ForwardSpeed, 0f);
        float socAfterBrake = Soc();
        float brakeDistance = FlatDistance(brakeStart, _vehicle.GlobalPosition);
        float elapsed = Mathf.Max(frames * _dt, 1e-3f);
        float meanDecel = (entrySpeedMs - brakeEndSpeed) / elapsed;
        // The snapshot ledger field is per-step, so regenLedgerKwh is its integral over the stop.
        // The wheel RegenWorkJ sum and the negative-terminal-power integral are independent evidence.
        float regenWheelWorkKwh = regenWorkJ / 3.6e6f;
        float recoveredTotalKwh = Mathf.Max(Mathf.Max(regenLedgerKwh, regenWheelWorkKwh), recoveredKwh);
        float regenShare = kineticKwh > 1e-6f ? recoveredTotalKwh / kineticKwh : 0f;
        float workJ = brakeWorkJ + regenWorkJ;
        float workRatio = kineticKwh > 1e-6f ? workJ / (kineticKwh * 3.6e6f) : 0f;
        bool brakeLampOn = _vehicle.Lights.BrakeLightOn;

        result.Actual("entry_speed_kmh", entrySpeedKmh);
        result.Actual("brake_distance_m", brakeDistance);
        result.Actual("mean_decel_ms2", meanDecel);
        result.Actual("elapsed_s", elapsed);
        result.Actual("kinetic_kwh", kineticKwh, "F4");
        result.Actual("regen_work_kwh", regenLedgerKwh, "F5");
        result.Actual("regen_wheel_work_kwh", regenWheelWorkKwh, "F5");
        result.Actual("regen_charge_integral_kwh", recoveredKwh, "F5");
        result.Actual("regen_share", regenShare, "F4");
        result.Actual("friction_regen_work_ratio", workRatio, "F3");
        result.Actual("max_jerk_ms3", Mathf.Max(Mathf.Max(maxJerkTakeover, maxJerkAbs), maxJerkLockup), "F2");
        result.Actual("max_jerk_takeover_ms3", maxJerkTakeover, "F2");
        result.Actual("max_jerk_takeover_at", $"{jerkContextTime:F2}s@{jerkContextSpeedKmh:F1}km/h");
        result.Actual("max_jerk_abs_event_ms3", maxJerkAbs, "F2");
        result.Actual("max_jerk_abs_event_at", $"{absJerkContextTime:F2}s@{absJerkContextSpeedKmh:F1}km/h");
        result.Actual("max_jerk_lowspeed_lockup_ms3", maxJerkLockup, "F2");
        result.Actual("max_jerk_lockup_below_kmh", lockupSpeedMs * 3.6f, "F2");
        result.Actual("max_jerk_lockup_at_kmh", lockupJerkContextSpeedKmh, "F2");
        result.Actual("abs_min_speed_ms", absMinSpeedMs, "F2");
        result.Actual("max_regen_power_kw", maxRegenPowerKw, "F2");
        result.Actual("min_terminal_power_kw", minTerminalKw == float.MaxValue ? 0f : minTerminalKw, "F2");
        result.Actual("min_battery_store_kw", minStoreKw == float.MaxValue ? 0f : minStoreKw, "F2");
        result.Actual("soc_at_brake", socAtBrake, "F5");
        result.Actual("soc_after_brake", socAfterBrake, "F5");
        result.Actual("brake_lamp_on", brakeLampOn);
        result.Actual("abs_seen_on_tarmac", absSeen);
        result.Actual("finite", finite);

        if (!accelerated) {
            result.Fail($"could not reach {E2TargetKmh:F0} km/h before braking");
        }
        if (!finite) {
            result.Fail("non-finite value during braking");
        }
        if (brakeDistance < E2MinBrakeDistance || brakeDistance > E2MaxBrakeDistance) {
            result.Fail($"braking distance {brakeDistance:F1} m, expected "
                        + $"{E2MinBrakeDistance:F0}–{E2MaxBrakeDistance:F0} m");
        }
        if (meanDecel < E2MinMeanDecel || meanDecel > E2MaxMeanDecel) {
            result.Fail($"mean deceleration {meanDecel:F2} m/s², expected "
                        + $"{E2MinMeanDecel:F1}–{E2MaxMeanDecel:F1} m/s²");
        }
        if (recoveredTotalKwh <= 0.005f) {
            result.Fail($"regen produced no measurable recovered energy "
                        + $"(ledger {regenLedgerKwh:F5} kWh, wheel work {regenWheelWorkKwh:F5} kWh, "
                        + $"charge integral {recoveredKwh:F5} kWh; max regen power {maxRegenPowerKw:F1} kW)");
        }
        if (regenShare < E2MinRegenShare || regenShare > E2MaxRegenShare) {
            result.Fail($"regen share {regenShare:F3} of kinetic energy, expected "
                        + $"{E2MinRegenShare:F2}–{E2MaxRegenShare:F2}");
        }
        if (workRatio < E2MinWorkRatio || workRatio > E2MaxWorkRatio) {
            result.Fail($"friction+regen work / kinetic energy = {workRatio:F2}, expected "
                        + $"{E2MinWorkRatio:F2}–{E2MaxWorkRatio:F2} (wheel work ledger incoherent)");
        }
        if (maxJerkTakeover > E2MaxJerk) {
            result.Fail($"regen→friction takeover jerk {maxJerkTakeover:F1} m/s³ > {E2MaxJerk:F0} m/s³ at "
                        + $"{jerkContextTime:F2} s / {jerkContextSpeedKmh:F1} km/h; the blend must stay bounded");
        }
        if (maxJerkAbs > E2MaxJerkAbs) {
            result.Fail($"jerk around ABS modulation {maxJerkAbs:F0} m/s³ > {E2MaxJerkAbs:F0} m/s³ at "
                        + $"{absJerkContextTime:F2} s / {absJerkContextSpeedKmh:F1} km/h "
                        + "(ABS cycling must not produce unbounded wheel impulse steps)");
        }
        if (!(minTerminalKw <= E2MinChargePowerKw)) {
            result.Fail($"battery terminal power never went negative during regen braking "
                        + $"(min {minTerminalKw:F1} kW, expected <= {E2MinChargePowerKw:F0} kW)");
        }
        if (!(minStoreKw < 0f)) {
            result.Fail($"battery was never charged during braking (min store power {minStoreKw:F1} kW)");
        }
        if (!(socAfterBrake >= socAtBrake - 0.005f)) {
            result.Fail($"SOC dropped {socAtBrake - socAfterBrake:F5} during regen braking "
                        + $"(aux load cannot explain more than ~0.005)");
        }
        if (!brakeLampOn) {
            result.Fail("brake lamps were not on at the end of a full service-brake application");
        }

        // ---- (b) ABS intervention: the modulated driven wheel must exit regen ------------------
        await ResetAsync();
        _vehicle.Selector = DriveSelector.Drive;
        bool absAccelerated = await AccelerateToAsync(E2TargetKmh, 25f);
        // Low friction on every wheel: full brake from 50 km/h then locks the wheels and ABS
        // modulates. This is switched in after the acceleration run so the run itself is not
        // traction-limited.
        SetWheelFriction(FrictionPreset.Ice());
        await StepSeconds(0.2f);

        int absFrames = 0;
        int modulatedDrivenFrames = 0;
        float maxRegenOnModulatedNm = 0f;
        float maxRegenBeforeAbsNm = 0f;
        bool absFinite = true;
        frames = 0;
        limit = MaxFrames(25f);
        _input.Throttle = 0f;
        _input.Brake = 1f;
        bool absActive = false;
        while (frames < limit) {
            await StepFrames(1);
            frames++;
            absActive |= _vehicle.Aids.AbsActive;
            float speedAbs = Mathf.Abs(_vehicle.ForwardSpeed);
            foreach (WheelController wheel in _drivenWheels) {
                float wheelSurface = Mathf.Abs(wheel.AngularVelocity) * wheel.Radius;
                float slip = speedAbs > 1e-3f ? 1f - wheelSurface / speedAbs : 0f;
                bool modulated = _vehicle.Aids.AbsActive
                                 && speedAbs > 2f
                                 && wheel.BrakeTorque > 500f
                                 && slip > E2AbsModulatedSlip;
                if (modulated) {
                    modulatedDrivenFrames++;
                    maxRegenOnModulatedNm = Mathf.Max(maxRegenOnModulatedNm, wheel.RegenTorque);
                } else if (!_vehicle.Aids.AbsActive) {
                    maxRegenBeforeAbsNm = Mathf.Max(maxRegenBeforeAbsNm, wheel.RegenTorque);
                }
            }
            if (_vehicle.Aids.AbsActive) {
                absFrames++;
            }
            absFinite &= FiniteAll();
            if (_vehicle.SpeedKmh <= 0.5f) {
                break;
            }
        }
        _input.Brake = 0f;
        SetWheelFriction(FrictionPreset.Tarmac());
        await StepSeconds(0.2f);

        result.Actual("abs_low_mu_frames", absFrames);
        result.Actual("abs_modulated_driven_frames", modulatedDrivenFrames);
        result.Actual("abs_regen_before_nm", maxRegenBeforeAbsNm, "F1");
        result.Actual("abs_regen_on_modulated_nm", maxRegenOnModulatedNm, "F1");
        result.Actual("abs_finite", absFinite);

        if (!absAccelerated) {
            result.Fail("could not reach 50 km/h before the ABS regen-exit run");
        }
        if (!absFinite) {
            result.Fail("non-finite value during the ABS run");
        }
        if (absFrames < E2MinAbsFrames) {
            result.Fail($"ABS did not intervene on the low-friction stop ({absFrames} frames with "
                        + $"Aids.AbsActive); cannot verify the regen exit");
        }
        if (modulatedDrivenFrames < E2MinModulatedDrivenFrames) {
            result.Fail($"no driven wheel was observed modulating under ABS "
                        + $"({modulatedDrivenFrames} frames); cannot verify the regen exit");
        }
        if (maxRegenOnModulatedNm > E2RegenExitTorqueToleranceNm) {
            result.Fail($"regen torque stayed at {maxRegenOnModulatedNm:F1} Nm on an ABS-modulated driven "
                        + $"wheel (limit {E2RegenExitTorqueToleranceNm:F0} Nm): regen must exit and leave "
                        + $"modulation to the friction channel");
        }
        if (maxRegenBeforeAbsNm <= 0f) {
            result.Fail("regen was never applied on the driven wheels before ABS intervened");
        }

        FinishTest(result, _samples.Count);
    }

    // =============================================================================================
    // E3 — low-speed regen exit, reverse regen sign, no cross-zero acceleration
    // =============================================================================================

    private async Task RunE3Async() {
        CaseResult result = Begin(3, "low-speed-regen-exit-reverse-sign");

        // ---- (a) regen fades out below RegenMinSpeedMs and friction/park holds the bus ---------
        await ResetAsync();
        _vehicle.Selector = DriveSelector.Drive;
        bool accelerated = await AccelerateToAsync(30f, 20f);
        float fadeSpeedMs = _vehicle.Electric?.Definition.Traction.RegenFadeSpeedMs ?? 4f;
        float minSpeedMs = _vehicle.Electric?.Definition.Traction.RegenMinSpeedMs ?? 1.5f;

        float regenTorqueAtFadeNm = 0f;
        float regenTorqueBelowMinNm = 0f;
        float regenTorqueAtStopNm = 0f;
        bool finite = true;
        int frames = 0;
        int limit = MaxFrames(20f);
        _input.Throttle = 0f;
        _input.Brake = 0.55f;
        while (frames < limit) {
            await StepFrames(1);
            frames++;
            float speedMs = Mathf.Abs(_vehicle.ForwardSpeed);
            float regenNm = _vehicle.Electric?.RegenBrakeTorqueNm ?? 0f;
            if (speedMs >= fadeSpeedMs * 0.8f) {
                regenTorqueAtFadeNm = Mathf.Max(regenTorqueAtFadeNm, regenNm);
            }
            if (speedMs < minSpeedMs * 0.6f) {
                regenTorqueBelowMinNm = Mathf.Max(regenTorqueBelowMinNm, regenNm);
            }
            if (speedMs < 0.3f) {
                regenTorqueAtStopNm = Mathf.Max(regenTorqueAtStopNm, regenNm);
            }
            finite &= FiniteAll();
            if (speedMs < 0.2f) {
                break;
            }
        }
        // Hold still with the service brake for one second.
        Vector3 holdPosition = _vehicle.GlobalPosition;
        float holdDrift = 0f;
        float holdBrakeTorqueNm = 0f;
        frames = 0;
        limit = MaxFrames(1f);
        while (frames < limit) {
            await StepFrames(1);
            frames++;
            holdDrift = Mathf.Max(holdDrift, FlatDistance(holdPosition, _vehicle.GlobalPosition));
            holdBrakeTorqueNm = Mathf.Max(holdBrakeTorqueNm, SumWheelBrakeTorque());
            finite &= FiniteAll();
        }
        _input.Brake = 0f;
        // The parking brake must then hold it without the service brake.
        _vehicle.DrivingSystems.SetParkingBrakeRequested(true);
        holdPosition = _vehicle.GlobalPosition;
        float parkDrift = 0f;
        float parkSpeedKmh = 0f;
        frames = 0;
        limit = MaxFrames(1.5f);
        while (frames < limit) {
            await StepFrames(1);
            frames++;
            parkDrift = Mathf.Max(parkDrift, FlatDistance(holdPosition, _vehicle.GlobalPosition));
            parkSpeedKmh = Mathf.Max(parkSpeedKmh, _vehicle.SpeedKmh);
            finite &= FiniteAll();
        }
        _vehicle.DrivingSystems.SetParkingBrakeRequested(false);

        result.Actual("fade_speed_ms", fadeSpeedMs);
        result.Actual("regen_min_speed_ms", minSpeedMs);
        result.Actual("regen_torque_at_fade_nm", regenTorqueAtFadeNm, "F1");
        result.Actual("regen_torque_below_min_nm", regenTorqueBelowMinNm, "F1");
        result.Actual("regen_torque_at_stop_nm", regenTorqueAtStopNm, "F2");
        result.Actual("hold_brake_torque_nm", holdBrakeTorqueNm, "F0");
        result.Actual("hold_drift_m", holdDrift, "F3");
        result.Actual("park_drift_m", parkDrift, "F3");
        result.Actual("park_speed_kmh", parkSpeedKmh, "F2");
        result.Actual("finite", finite);

        if (!accelerated) {
            result.Fail("could not reach 30 km/h before the low-speed regen fade test");
        }
        if (!finite) {
            result.Fail("non-finite value during the low-speed regen fade test");
        }
        if (regenTorqueAtFadeNm < E3FadeEvidenceTorqueNm) {
            result.Fail($"regen was not active above the fade speed ({regenTorqueAtFadeNm:F1} Nm at the "
                        + $"driven axle while |v| >= {fadeSpeedMs * 0.8f:F2} m/s)");
        }
        if (regenTorqueBelowMinNm > E3FadedTorqueNm) {
            result.Fail($"regen torque {regenTorqueBelowMinNm:F2} Nm did not fade out below "
                        + $"{minSpeedMs * 0.6f:F2} m/s (limit {E3FadedTorqueNm:F0} Nm)");
        }
        if (regenTorqueAtStopNm > E3StoppedTorqueNm) {
            result.Fail($"regen torque {regenTorqueAtStopNm:F2} Nm at standstill (limit "
                        + $"{E3StoppedTorqueNm:F1} Nm): regen must be zero before the friction/park takeover");
        }
        if (holdBrakeTorqueNm < E3MinHoldTorqueNm) {
            result.Fail($"friction brake torque {holdBrakeTorqueNm:F0} Nm at standstill "
                        + $"(< {E3MinHoldTorqueNm:F0} Nm): no friction takeover");
        }
        if (holdDrift > E3StandstillDriftM || parkSpeedKmh > E3StandstillSpeedKmh) {
            result.Fail($"bus moved with the brake applied (drift {holdDrift:F3} m, "
                        + $"park speed {parkSpeedKmh:F2} km/h)");
        }
        if (parkDrift > E3StandstillDriftM * 2f) {
            result.Fail($"parking brake did not hold the bus (drift {parkDrift:F3} m)");
        }

        // ---- (b) reverse regen: braking a reverse roll must not cross zero into forward drive --
        await ResetAsync();
        _vehicle.Selector = DriveSelector.Reverse;
        _input.Throttle = 1f;
        // Hold reverse until the bus is clearly rolling: at ~4.5 m/s a gentle 0.2 pedal leaves the
        // rear wheels rolling (at 2.5 m/s / 0.5 pedal they lock instantly below AbsMinSpeedMs and the
        // bus slides to a stop on friction, which cannot exercise regen at all).
        await WaitUntilAsync(() => _vehicle.ForwardSpeed <= E3ReverseEntrySpeedMs, MaxFrames(8f));
        _input.Throttle = 0f;
        // Coast briefly before braking so the reverse wheelspin from the full-throttle pull decays and
        // the driven wheels are actually rolling when the service brake (and hence regen) applies.
        await StepSeconds(0.4f);
        float reverseEntrySpeed = _vehicle.ForwardSpeed;
        _input.Brake = E3ReverseBrakePedal;

        float maxForwardSpeed = float.MinValue;
        float maxRegenPowerKw = 0f;
        float minMotorMechanicalKw = float.MaxValue;
        float maxRegenAxleTorqueNm = 0f;
        float reverseStartSpeed = _vehicle.ForwardSpeed;
        bool reverseFinite = true;
        frames = 0;
        limit = MaxFrames(E3ReverseBrakeSeconds);
        while (frames < limit) {
            await StepFrames(1);
            frames++;
            maxForwardSpeed = Mathf.Max(maxForwardSpeed, _vehicle.ForwardSpeed);
            maxRegenPowerKw = Mathf.Max(maxRegenPowerKw, _vehicle.Electric?.RegenPowerKw ?? 0f);
            minMotorMechanicalKw = Mathf.Min(minMotorMechanicalKw,
                _vehicle.Electric?.Snapshot?.MotorMechanicalPowerKw ?? 0f);
            maxRegenAxleTorqueNm = Mathf.Max(maxRegenAxleTorqueNm, _vehicle.Electric?.RegenBrakeTorqueNm ?? 0f);
            reverseFinite &= FiniteAll();
        }
        float reverseEndSpeed = _vehicle.ForwardSpeed;
        _input.Brake = 0f;

        result.Actual("reverse_entry_speed_ms", reverseEntrySpeed);
        result.Actual("reverse_end_speed_ms", reverseEndSpeed);
        result.Actual("reverse_brake_pedal", E3ReverseBrakePedal, "F2");
        result.Actual("reverse_max_forward_speed_ms", maxForwardSpeed, "F3");
        result.Actual("reverse_max_regen_power_kw", maxRegenPowerKw, "F2");
        result.Actual("reverse_min_motor_mech_kw", minMotorMechanicalKw == float.MaxValue ? 0f : minMotorMechanicalKw, "F2");
        result.Actual("reverse_regen_axle_torque_nm", maxRegenAxleTorqueNm, "F1");
        result.Actual("reverse_finite", reverseFinite);

        if (!reverseFinite) {
            result.Fail("non-finite value during reverse regen");
        }
        if (reverseEntrySpeed > -3f) {
            result.Fail($"reverse speed before the regen test was only {reverseEntrySpeed:F2} m/s "
                        + $"(expected <= {E3ReverseEntrySpeedMs:F1} m/s)");
        }
        if (maxRegenAxleTorqueNm <= 0f || maxRegenPowerKw < E3MinReverseRegenPowerKw) {
            result.Fail($"no reverse regen: axle torque {maxRegenAxleTorqueNm:F1} Nm, "
                        + $"regen power {maxRegenPowerKw:F1} kW");
        }
        if (!(reverseEndSpeed > reverseStartSpeed + 0.5f)) {
            result.Fail($"reverse regen did not slow the reverse motion "
                        + $"({reverseStartSpeed:F2} -> {reverseEndSpeed:F2} m/s)");
        }
        if (maxForwardSpeed > E3CrossZeroToleranceMs) {
            result.Fail($"regen accelerated the bus across zero speed into forward motion "
                        + $"(max forward speed {maxForwardSpeed:F3} m/s)");
        }
        if (!(minMotorMechanicalKw < -1f)) {
            result.Fail($"motor mechanical power did not go negative while recovering in reverse "
                        + $"(min {minMotorMechanicalKw:F2} kW)");
        }

        FinishTest(result, _samples.Count);
    }

    // =============================================================================================
    // E4 — airborne gating (no drive/regen torque, no proposal-only SOC gain, drive returns)
    // =============================================================================================

    private async Task RunE4Async() {
        CaseResult result = Begin(4, "airborne-drive-regen-gating");

        await ResetAsync();
        _vehicle.Selector = DriveSelector.Drive;
        bool accelerated = await AccelerateToAsync(30f, 20f);
        float socBeforeFlight = Soc();
        float regenWorkBeforeFlight = _vehicle.Electric?.Snapshot?.RegenBrakeWorkKwh ?? 0f;

        // Lift the bus straight up while keeping its forward velocity: ~1.1 s of free flight.
        _vehicle.GlobalPosition += Vector3.Up * E4LiftHeightM;
        _vehicle.Sleeping = false;
        _input.Throttle = 1f;
        _input.Brake = 0f;

        bool airborneSeen = false;
        float maxDrivePowerKw = 0f;
        float maxRegenPowerKw = 0f;
        float maxWheelMotorTorqueNm = 0f;
        float maxWheelRegenTorqueNm = 0f;
        float socMaxDuringFlight = socBeforeFlight;
        float regenGainDuringFlight = 0f;
        bool flightFinite = true;
        int airFrames = 0;
        int limit = MaxFrames(3f);
        while (airFrames < limit) {
            if (airFrames == 0) {
                // Wait for the previous step's contact state to be replaced by a real airborne cast.
                await StepFrames(1);
                airFrames++;
                airborneSeen |= _vehicle.GroundedWheelCount == 0;
                flightFinite &= FiniteAll();
                continue;
            }
            if (_vehicle.GroundedWheelCount > 0) {
                break;
            }
            // First half: drive request; second half: regen request. Neither may reach the wheels.
            bool drivePhase = airFrames < limit / 2;
            _input.Throttle = drivePhase ? 1f : 0f;
            _input.Brake = drivePhase ? 0f : 1f;
            await StepFrames(1);
            airFrames++;
            airborneSeen = true;
            maxDrivePowerKw = Mathf.Max(maxDrivePowerKw, _vehicle.Electric?.DrivePowerKw ?? 0f);
            maxRegenPowerKw = Mathf.Max(maxRegenPowerKw, _vehicle.Electric?.RegenPowerKw ?? 0f);
            foreach (WheelController wheel in _vehicle.GetWheels()) {
                maxWheelMotorTorqueNm = Mathf.Max(maxWheelMotorTorqueNm, Mathf.Abs(wheel.MotorTorque));
                maxWheelRegenTorqueNm = Mathf.Max(maxWheelRegenTorqueNm, wheel.RegenTorque);
            }
            socMaxDuringFlight = Mathf.Max(socMaxDuringFlight, Soc());
            regenGainDuringFlight = Mathf.Max(regenGainDuringFlight,
                (_vehicle.Electric?.Snapshot?.RegenBrakeWorkKwh ?? 0f) - regenWorkBeforeFlight);
            flightFinite &= FiniteAll();
        }
        _input.Throttle = 0f;
        _input.Brake = 0f;
        int flownFrames = airFrames;

        // Land, let the suspension settle and then prove drive is available again.
        bool landed = await WaitUntilAsync(() => _vehicle.GroundedWheelCount > 0, MaxFrames(2f));
        await StepSeconds(0.5f);
        _input.Throttle = 0f;
        _input.Brake = 0f;
        await StepSeconds(0.2f);
        float landingSpeedStartKmh = _vehicle.SpeedKmh;
        float landingMaxDriveKw = 0f;
        _input.Throttle = 1f;
        int frames = 0;
        limit = MaxFrames(1.5f);
        while (frames < limit) {
            await StepFrames(1);
            frames++;
            landingMaxDriveKw = Mathf.Max(landingMaxDriveKw, _vehicle.Electric?.DrivePowerKw ?? 0f);
        }
        _input.Throttle = 0f;
        float landingSpeedGainKmh = _vehicle.SpeedKmh - landingSpeedStartKmh;
        bool driveBackAfterLanding = landingSpeedGainKmh >= E4LandingSpeedGainKmh
                                     && landingMaxDriveKw >= E4LandingDrivePowerKw;

        result.Actual("lift_height_m", E4LiftHeightM);
        result.Actual("airborne_frames", flownFrames);
        result.Actual("airborne_seen", airborneSeen);
        result.Actual("air_max_drive_power_kw", maxDrivePowerKw, "F2");
        result.Actual("air_max_regen_power_kw", maxRegenPowerKw, "F2");
        result.Actual("air_max_wheel_motor_torque_nm", maxWheelMotorTorqueNm, "F2");
        result.Actual("air_max_wheel_regen_torque_nm", maxWheelRegenTorqueNm, "F2");
        result.Actual("air_regen_work_gain_kwh", regenGainDuringFlight, "F6");
        result.Actual("air_soc_gain", socMaxDuringFlight - socBeforeFlight, "F6");
        result.Actual("landed", landed);
        result.Actual("landing_speed_gain_kmh", landingSpeedGainKmh, "F2");
        result.Actual("landing_max_drive_kw", landingMaxDriveKw, "F1");
        result.Actual("drive_back_after_landing", driveBackAfterLanding);
        result.Actual("finite", flightFinite);

        if (!accelerated) {
            result.Fail("could not reach 30 km/h before the airborne test");
        }
        if (!flightFinite) {
            result.Fail("non-finite value while airborne");
        }
        if (!airborneSeen || flownFrames < 10) {
            result.Fail($"the bus was not airborne long enough to test the gate "
                        + $"({flownFrames} frames, airborne={airborneSeen})");
        }
        if (maxDrivePowerKw > E4ZeroPowerToleranceKw) {
            result.Fail($"drive power {maxDrivePowerKw:F2} kW while fully airborne (limit "
                        + $"{E4ZeroPowerToleranceKw:F1} kW)");
        }
        if (maxRegenPowerKw > E4ZeroPowerToleranceKw) {
            result.Fail($"regen power {maxRegenPowerKw:F2} kW while fully airborne (limit "
                        + $"{E4ZeroPowerToleranceKw:F1} kW)");
        }
        if (maxWheelMotorTorqueNm > E4ZeroTorqueToleranceNm || maxWheelRegenTorqueNm > E4ZeroTorqueToleranceNm) {
            result.Fail($"wheel torque applied while airborne (motor {maxWheelMotorTorqueNm:F2} Nm, "
                        + $"regen {maxWheelRegenTorqueNm:F2} Nm)");
        }
        if (regenGainDuringFlight > E4RegenWorkToleranceKwh) {
            result.Fail($"regen energy was accounted while airborne "
                        + $"(+{regenGainDuringFlight:F6} kWh): proposals must not charge the battery");
        }
        if (socMaxDuringFlight > socBeforeFlight + 1e-5f) {
            result.Fail($"SOC rose while airborne ({socBeforeFlight:F6} -> {socMaxDuringFlight:F6})");
        }
        if (!landed) {
            result.Fail("the bus never landed");
        }
        if (!driveBackAfterLanding) {
            result.Fail($"drive did not return after landing (speed gain {landingSpeedGainKmh:F2} km/h, "
                        + $"max drive {landingMaxDriveKw:F1} kW)");
        }

        FinishTest(result, _samples.Count);
    }

    // =============================================================================================
    // E5 — HV / charge-plug / door / parking-brake interlocks
    // =============================================================================================

    private async Task RunE5Async() {
        CaseResult result = Begin(5, "hv-charge-door-park-interlocks");

        // ---- (a) before READY there must be no drive torque -----------------------------------
        await ResetAsync(powerOn: false);
        await StepSeconds(0.3f);
        _vehicle.Selector = DriveSelector.Drive;
        bool readyBeforePowerOn = _vehicle.Electric?.Ready ?? true;
        _input.Throttle = 1f;
        float noDriveMaxSpeed = 0f;
        float noDriveMaxPower = 0f;
        bool preReadyFinite = true;
        int frames = 0;
        int limit = MaxFrames(E5DriveWindowSeconds);
        while (frames < limit) {
            await StepFrames(1);
            frames++;
            noDriveMaxSpeed = Mathf.Max(noDriveMaxSpeed, _vehicle.SpeedKmh);
            noDriveMaxPower = Mathf.Max(noDriveMaxPower, _vehicle.Electric?.DrivePowerKw ?? 0f);
            preReadyFinite &= FiniteAll();
        }
        _input.Throttle = 0f;
        float preReadyDrivePermitted = (_vehicle.Electric?.Snapshot?.DrivePermitted ?? false) ? 1f : 0f;

        // Power on → READY and drive.
        _vehicle.SetPowertrainPowerRequested(true);
        bool becameReady = await WaitReadyAsync(ReadyTimeoutSeconds);
        _vehicle.Selector = DriveSelector.Drive;
        _input.Throttle = 1f;
        await StepSeconds(E5DriveWindowSeconds);
        float readyDriveSpeed = _vehicle.SpeedKmh;
        _input.Throttle = 0f;

        result.Actual("ready_before_power_on", readyBeforePowerOn);
        result.Actual("no_drive_max_speed_kmh", noDriveMaxSpeed);
        result.Actual("no_drive_max_power_kw", noDriveMaxPower, "F2");
        result.Actual("pre_ready_drive_permitted", preReadyDrivePermitted > 0.5f);
        result.Actual("became_ready", becameReady);
        result.Actual("ready_drive_speed_kmh", readyDriveSpeed, "F2");

        if (readyBeforePowerOn) {
            result.Fail("HV was already READY before power-on was requested");
        }
        if (noDriveMaxSpeed > E5NoDriveSpeedKmh || noDriveMaxPower > E5NoDrivePowerKw) {
            result.Fail($"drive torque before READY: speed {noDriveMaxSpeed:F2} km/h, "
                        + $"power {noDriveMaxPower:F2} kW (throttle was 1.0)");
        }
        if (!preReadyFinite) {
            result.Fail("non-finite value during the pre-READY throttle test");
        }
        if (!becameReady) {
            result.Fail($"HV did not reach READY within {ReadyTimeoutSeconds:F0} s after power-on");
        }
        if (readyDriveSpeed < E5DriveWorksSpeedKmh) {
            result.Fail($"bus did not drive after READY (speed {readyDriveSpeed:F2} km/h "
                        + $"after {E5DriveWindowSeconds:F0} s of full throttle)");
        }

        // ---- (b) charging plug inserted: drive forbidden --------------------------------------
        _input.Throttle = 0f;
        _input.Brake = 1f;
        await WaitUntilAsync(() => _vehicle.SpeedKmh < 0.5f, MaxFrames(15f));
        _input.Brake = 0f;
        _vehicle.Selector = DriveSelector.Neutral;
        _vehicle.SetChargePlugInserted(true);
        await StepSeconds(E5PlugEngageSeconds);
        bool plugInserted = _vehicle.Electric?.ChargePlugInserted ?? false;
        bool hvNotReadyWhilePlugged = !(_vehicle.Electric?.Ready ?? true);
        _vehicle.Selector = DriveSelector.Drive;
        _input.Throttle = 1f;
        float pluggedMaxSpeed = 0f;
        float pluggedMaxPower = 0f;
        frames = 0;
        limit = MaxFrames(E5DriveWindowSeconds);
        while (frames < limit) {
            await StepFrames(1);
            frames++;
            pluggedMaxSpeed = Mathf.Max(pluggedMaxSpeed, _vehicle.SpeedKmh);
            pluggedMaxPower = Mathf.Max(pluggedMaxPower, _vehicle.Electric?.DrivePowerKw ?? 0f);
        }
        _input.Throttle = 0f;
        // Unplug → precharge → READY → drive again.
        _vehicle.SetChargePlugInserted(false);
        bool readyAfterUnplug = await WaitReadyAsync(ReadyTimeoutSeconds + 2f);
        _vehicle.Selector = DriveSelector.Drive;
        _input.Throttle = 1f;
        await StepSeconds(E5DriveWindowSeconds);
        float unpluggedDriveSpeed = _vehicle.SpeedKmh;
        _input.Throttle = 0f;

        result.Actual("plug_inserted", plugInserted);
        result.Actual("plugged_hv_not_ready", hvNotReadyWhilePlugged);
        result.Actual("plugged_max_speed_kmh", pluggedMaxSpeed);
        result.Actual("plugged_max_power_kw", pluggedMaxPower, "F2");
        result.Actual("ready_after_unplug", readyAfterUnplug);
        result.Actual("unplugged_drive_speed_kmh", unpluggedDriveSpeed, "F2");
        if (!plugInserted) {
            result.Fail("SetChargePlugInserted(true) was not reflected by Electric.ChargePlugInserted");
        }
        if (pluggedMaxSpeed > E5NoDriveSpeedKmh || pluggedMaxPower > E5NoDrivePowerKw) {
            result.Fail($"drive torque with the charge plug inserted: speed {pluggedMaxSpeed:F2} km/h, "
                        + $"power {pluggedMaxPower:F2} kW");
        }
        if (!readyAfterUnplug) {
            result.Fail("HV did not return to READY after unplugging the charge connector");
        }
        if (unpluggedDriveSpeed < E5DriveWorksSpeedKmh) {
            result.Fail($"bus did not drive after unplugging (speed {unpluggedDriveSpeed:F2} km/h)");
        }

        // ---- (c) open doors cut the throttle (existing behaviour through the new path) --------
        _input.Brake = 1f;
        await WaitUntilAsync(() => _vehicle.SpeedKmh < 0.2f, MaxFrames(15f));
        _input.Brake = 0f;
        _vehicle.Selector = DriveSelector.Neutral;
        _vehicle.DrivingSystems.SetParkingBrakeRequested(true);
        await StepSeconds(0.6f);
        bool opened = _vehicle.Doors.TryOpen();
        bool doorsOpen = await WaitUntilAsync(() => _vehicle.Doors.State == DoorState.Open, MaxFrames(3f));
        _vehicle.Selector = DriveSelector.Drive;
        _input.Throttle = 1f;
        await StepSeconds(0.3f);
        float doorCutThrottle = _vehicle.Input.Throttle;
        float doorStartSpeed = _vehicle.SpeedKmh;
        await StepSeconds(1f);
        float doorSpeedGain = _vehicle.SpeedKmh - doorStartSpeed;
        _input.Throttle = 0f;
        _vehicle.Doors.TryClose();
        bool doorsClosed = await WaitUntilAsync(() => _vehicle.Doors.State == DoorState.Closed, MaxFrames(3f));
        _vehicle.SetParkingBrakeRequested(false);
        _input.Throttle = 1f;
        await StepSeconds(E5DriveWindowSeconds);
        float closedDoorDriveSpeed = _vehicle.SpeedKmh;
        _input.Throttle = 0f;

        result.Actual("doors_opened", opened && doorsOpen);
        result.Actual("door_cut_throttle", doorCutThrottle, "F3");
        result.Actual("door_speed_gain_kmh", doorSpeedGain, "F2");
        result.Actual("doors_closed", doorsClosed);
        result.Actual("closed_door_drive_speed_kmh", closedDoorDriveSpeed, "F2");
        if (!(opened && doorsOpen)) {
            result.Fail($"could not open the service doors at rest with the parking brake "
                        + $"(state={_vehicle.Doors.State}, reason=\"{_vehicle.Doors.LastDeniedReason}\")");
        }
        if (doorCutThrottle > E5DoorThrottleCut) {
            result.Fail($"open doors did not cut the throttle (Input.Throttle={doorCutThrottle:F3})");
        }
        if (doorSpeedGain > 1f) {
            result.Fail($"bus accelerated with the doors open (+{doorSpeedGain:F2} km/h)");
        }
        if (!doorsClosed) {
            result.Fail("doors did not close again");
        }
        if (closedDoorDriveSpeed < E5DriveWorksSpeedKmh) {
            result.Fail($"bus did not drive after the doors closed (speed {closedDoorDriveSpeed:F2} km/h)");
        }

        // ---- (d) parking brake holds on a 6° slope -------------------------------------------
        await ResetOnSlopeAsync(park: true);
        float pitchDeg = _vehicle.PitchAngleDegrees;
        Vector3 slopeHoldPosition = _vehicle.GlobalPosition;
        float slopeDrift = 0f;
        float slopeMaxSpeed = 0f;
        bool slopeFinite = true;
        frames = 0;
        limit = MaxFrames(E5SlopeHoldSeconds);
        while (frames < limit) {
            await StepFrames(1);
            frames++;
            slopeDrift = Mathf.Max(slopeDrift, FlatDistance(slopeHoldPosition, _vehicle.GlobalPosition));
            slopeMaxSpeed = Mathf.Max(slopeMaxSpeed, _vehicle.SpeedKmh);
            slopeFinite &= FiniteAll();
        }
        bool parkEngaged = _vehicle.Brakes.ParkingBrakeEngaged;
        // Release the park brake: the same slope must now roll the bus (proves the slope is real).
        Vector3 releasePosition = _vehicle.GlobalPosition;
        _vehicle.DrivingSystems.SetParkingBrakeRequested(false);
        _vehicle.Brakes.ParkingBrakeRequested = false;
        frames = 0;
        limit = MaxFrames(2.5f);
        while (frames < limit) {
            await StepFrames(1);
            frames++;
            slopeFinite &= FiniteAll();
        }
        float rollDistance = FlatDistance(releasePosition, _vehicle.GlobalPosition);

        result.Actual("slope_deg", SlopeDegrees);
        result.Actual("slope_pitch_deg", pitchDeg, "F2");
        result.Actual("slope_park_drift_m", slopeDrift, "F3");
        result.Actual("slope_park_max_speed_kmh", slopeMaxSpeed, "F3");
        result.Actual("slope_park_engaged", parkEngaged);
        result.Actual("slope_roll_after_release_m", rollDistance, "F3");
        result.Actual("slope_finite", slopeFinite);
        if (!slopeFinite) {
            result.Fail("non-finite value during the slope parking test");
        }
        if (Mathf.Abs(pitchDeg) < E5SlopePitchMinDeg || Mathf.Abs(pitchDeg) > E5SlopePitchMaxDeg) {
            result.Fail($"bus pitch {pitchDeg:F2}° does not match a {SlopeDegrees:F0}° slope "
                        + $"(expected |pitch| {E5SlopePitchMinDeg:F0}–{E5SlopePitchMaxDeg:F0}°)");
        }
        if (!parkEngaged) {
            result.Fail("parking brake did not engage on the slope");
        }
        if (slopeDrift > E5SlopeMaxRollM || slopeMaxSpeed > E5NoDriveSpeedKmh) {
            result.Fail($"parking brake did not hold on the {SlopeDegrees:F0}° slope "
                        + $"(drift {slopeDrift:F2} m, speed {slopeMaxSpeed:F2} km/h)");
        }
        if (rollDistance < E5SlopeRollEvidenceM) {
            result.Fail($"after releasing the park brake the bus did not roll down the slope "
                        + $"({rollDistance:F2} m) — the slope test did not exercise gravity");
        }

        FinishTest(result, _samples.Count);
    }

    // =============================================================================================
    // E6 — low air pressure, electric compressor, HV-off behaviour, spring brake
    // =============================================================================================

    private async Task RunE6Async() {
        CaseResult result = Begin(6, "low-air-pressure-electric-compressor");

        await ResetAsync();
        _vehicle.Selector = DriveSelector.Neutral;
        AirCompressorFacts facts = AirCompressorFacts.From(_vehicle);
        float nominalBar = _vehicle.Brakes.ReservoirPressureBar;

        // ---- (a) idle baseline drain (no compressor, no HVAC) ---------------------------------
        float baselineEnergyStart = EnergyKwh();
        float baselineAuxKw = 0f;
        float baselineTerminalKw = 0f;
        int baselineFrames = MaxFrames(E6BaselineSeconds);
        int baselineSamples = 0;
        bool finite = true;
        for (int i = 0; i < baselineFrames; i++) {
            await StepFrames(1);
            baselineSamples++;
            baselineAuxKw += _vehicle.Electric?.AuxPowerKw ?? 0f;
            baselineTerminalKw += _vehicle.Electric?.Snapshot?.TerminalPowerKw ?? 0f;
            finite &= FiniteAll();
        }
        baselineAuxKw /= Mathf.Max(baselineSamples, 1);
        baselineTerminalKw /= Mathf.Max(baselineSamples, 1);
        // NOTE: energy deltas are kWh (Definition.Battery window), not SOC fractions.
        float baselineDropKwh = baselineEnergyStart - EnergyKwh();
        float baselineKw = baselineDropKwh * 3600f / Mathf.Max(E6BaselineSeconds, 1e-3f);

        // ---- (b) drain the reservoir: the compressor must run, refill and raise the DC drain --
        _vehicle.Brakes.DrainReservoir(4f);
        float drainStartBar = _vehicle.Brakes.ReservoirPressureBar;
        float compressorEnergyStart = EnergyKwh();
        bool compressorSeen = false;
        float maxCompressorPowerKw = 0f;
        float maxCompressorAuxKw = 0f;
        float maxTerminalKw = 0f;
        int compressorFrames = MaxFrames(E6CompressorWindowSeconds);
        for (int i = 0; i < compressorFrames; i++) {
            await StepFrames(1);
            compressorSeen |= (_vehicle.Electric?.CompressorRunning ?? false) || _vehicle.Brakes.CompressorActive;
            maxCompressorPowerKw = Mathf.Max(maxCompressorPowerKw, _vehicle.Electric?.CompressorPowerKw ?? 0f);
            maxCompressorAuxKw = Mathf.Max(maxCompressorAuxKw, _vehicle.Electric?.AuxPowerKw ?? 0f);
            maxTerminalKw = Mathf.Max(maxTerminalKw, _vehicle.Electric?.Snapshot?.TerminalPowerKw ?? 0f);
            finite &= FiniteAll();
        }
        float refillBar = _vehicle.Brakes.ReservoirPressureBar - drainStartBar;
        float drainDropKwh = compressorEnergyStart - EnergyKwh();
        float drainKw = drainDropKwh * 3600f / Mathf.Max(E6CompressorWindowSeconds, 1e-3f);
        float drainRatio = baselineKw > 1e-4f ? drainKw / baselineKw : 0f;

        result.Actual("nominal_bar", nominalBar, "F2");
        result.Actual("baseline_idle_kw", baselineKw, "F2");
        result.Actual("baseline_aux_kw", baselineAuxKw, "F2");
        result.Actual("baseline_terminal_kw", baselineTerminalKw, "F2");
        result.Actual("drain_start_bar", drainStartBar, "F2");
        result.Actual("refill_bar", refillBar, "F3");
        result.Actual("compressor_seen", compressorSeen);
        result.Actual("compressor_power_kw", maxCompressorPowerKw, "F2");
        result.Actual("compressor_aux_kw", maxCompressorAuxKw, "F2");
        result.Actual("compressor_terminal_kw", maxTerminalKw, "F2");
        result.Actual("compressor_drain_kw", drainKw, "F2");
        result.Actual("compressor_drain_ratio", drainRatio, "F3");
        result.Actual("compressor_on_bar", facts.OnBar, "F2");
        result.Actual("compressor_off_bar", facts.OffBar, "F2");
        result.Actual("compressor_declared_kw", facts.DeclaredKw, "F2");

        if (!finite) {
            result.Fail("non-finite value during the compressor test");
        }
        if (!compressorSeen) {
            result.Fail($"the electric compressor never ran after draining the reservoir to "
                        + $"{drainStartBar:F2} bar (on threshold {facts.OnBar:F2} bar)");
        }
        if (refillBar < E6MinRefillBar) {
            result.Fail($"reservoir did not refill while the compressor ran (+{refillBar:F3} bar in "
                        + $"{E6CompressorWindowSeconds:F0} s)");
        }
        if (facts.DeclaredKw > 0f
            && (maxCompressorPowerKw < facts.DeclaredKw * E6CompressorPowerBandLow
                || maxCompressorPowerKw > facts.DeclaredKw * E6CompressorPowerBandHigh)) {
            result.Fail($"compressor power {maxCompressorPowerKw:F2} kW is not near the declared "
                        + $"{facts.DeclaredKw:F2} kW accessory load");
        }
        // The DC bus must show the compressor load (independent of the SOC bookkeeping path).
        if (facts.DeclaredKw > 0f
            && maxTerminalKw < baselineTerminalKw + facts.DeclaredKw * E6CompressorPowerBandLow) {
            result.Fail($"terminal DC power during refill ({maxTerminalKw:F2} kW) is not above the idle "
                        + $"baseline ({baselineTerminalKw:F2} kW) by the compressor load "
                        + $"({facts.DeclaredKw:F2} kW): the compressor is not drawn from the bus");
        }
        if (drainRatio < E6DrainRatio) {
            result.Fail($"drain while refilling ({drainKw:F2} kW-equivalent) was not faster than the idle "
                        + $"baseline ({baselineKw:F2} kW); ratio {drainRatio:F2} < {E6DrainRatio:F2}: "
                        + $"compressor energy is not accounted (only refilling)");
        }

        // ---- (c) HV off: the compressor must stop and the reservoir must stop recovering ------
        _vehicle.SetPowertrainPowerRequested(false);
        await StepSeconds(1.5f);
        bool hvReadyAfterOff = _vehicle.Electric?.Ready ?? true;
        _vehicle.Brakes.SetReservoirPressureBar(Mathf.Max(facts.OnBar - 2f, 1f));
        float offStartBar = _vehicle.Brakes.ReservoirPressureBar;
        bool compressorWhileOff = false;
        float compressorPowerWhileOff = 0f;
        int offFrames = MaxFrames(2f);
        for (int i = 0; i < offFrames; i++) {
            await StepFrames(1);
            compressorWhileOff |= (_vehicle.Electric?.CompressorRunning ?? false) || _vehicle.Brakes.CompressorActive;
            compressorPowerWhileOff = Mathf.Max(compressorPowerWhileOff, _vehicle.Electric?.CompressorPowerKw ?? 0f);
            finite &= FiniteAll();
        }
        float offRefillBar = _vehicle.Brakes.ReservoirPressureBar - offStartBar;

        // Service brake still consumes stored air after HV is off.
        _input.Brake = 1f;
        float serviceStartBar = _vehicle.Brakes.ReservoirPressureBar;
        await StepSeconds(1.5f);
        float serviceDropBar = serviceStartBar - _vehicle.Brakes.ReservoirPressureBar;
        _input.Brake = 0f;

        // Drain further: the spring parking brake must engage as the fail-safe.
        _vehicle.Brakes.DrainReservoir(10f);
        await StepSeconds(1.5f);
        bool springEngaged = _vehicle.Brakes.ParkingBrakeEngaged;
        float heldSpeedKmh = _vehicle.SpeedKmh;

        result.Actual("hv_ready_after_power_off", hvReadyAfterOff);
        result.Actual("compressor_while_hv_off", compressorWhileOff);
        result.Actual("compressor_power_while_off_kw", compressorPowerWhileOff, "F2");
        result.Actual("refill_while_off_bar", offRefillBar, "F3");
        result.Actual("service_air_drop_bar", serviceDropBar, "F3");
        result.Actual("spring_brake_engaged", springEngaged);
        result.Actual("held_speed_kmh", heldSpeedKmh, "F3");

        if (hvReadyAfterOff) {
            result.Fail("HV stayed READY after SetPowertrainPowerRequested(false)");
        }
        if (compressorWhileOff || compressorPowerWhileOff > E4ZeroPowerToleranceKw) {
            result.Fail($"compressor kept running/powered with HV off "
                        + $"(running={compressorWhileOff}, power {compressorPowerWhileOff:F2} kW)");
        }
        if (offRefillBar > E6NoRefillToleranceBar) {
            result.Fail($"reservoir kept recovering with HV off (+{offRefillBar:F3} bar)");
        }
        if (serviceDropBar < E6ServiceAirConsumptionBar) {
            result.Fail($"the service brake did not consume stored air with HV off "
                        + $"(drop {serviceDropBar:F3} bar)");
        }
        if (!springEngaged) {
            result.Fail("the spring parking brake did not engage at zero reservoir pressure");
        }
        if (heldSpeedKmh > E5NoDriveSpeedKmh) {
            result.Fail($"bus moved at zero air pressure / no HV ({heldSpeedKmh:F2} km/h)");
        }

        FinishTest(result, _samples.Count);
    }

    // =============================================================================================
    // E7 — accessory loads: HVAC A/B, energy accounting, power steering, compressor in aux
    // =============================================================================================

    private async Task RunE7Async() {
        CaseResult result = Begin(7, "accessory-load-soc-and-aux");

        await ResetAsync();
        _vehicle.Selector = DriveSelector.Neutral;
        _vehicle.HvacOn = false;
        AccessoryDefinition accessories = _vehicle.Electric?.Definition.Accessories ?? new AccessoryDefinition();
        float hvacKw = accessories.HvacKw;
        bool hvacAlwaysOn = accessories.HvacAlwaysOn;

        // ---- (a) standstill baseline: aux power and the energy it actually draws --------------
        float auxOff = await AverageAuxAsync(E7AuxAverageSeconds);
        float offEnergyStart = EnergyKwh();
        float offTime = 0f;
        int frames = 0;
        int limit = MaxFrames(E7MeasureSeconds);
        while (frames < limit) {
            await StepFrames(1);
            frames++;
            offTime += _dt;
        }
        // NOTE: energy deltas are kWh in the usable battery window (not SOC fractions).
        float offDropKwh = offEnergyStart - EnergyKwh();
        float offDrainKw = offDropKwh * 3600f / Mathf.Max(offTime, 1e-3f);
        float expectedKw = auxOff;
        float energyRatio = expectedKw > 1e-3f ? offDrainKw / expectedKw : 0f;

        // ---- (b) HVAC on: aux must grow by ~HvacKw and the drain must grow --------------------
        _vehicle.HvacOn = true;
        await StepSeconds(0.5f); // let the accessory load settle
        float auxOn = await AverageAuxAsync(E7AuxAverageSeconds);
        float onEnergyStart = EnergyKwh();
        float onTime = 0f;
        frames = 0;
        limit = MaxFrames(E7MeasureSeconds);
        while (frames < limit) {
            await StepFrames(1);
            frames++;
            onTime += _dt;
        }
        float onDropKwh = onEnergyStart - EnergyKwh();
        float onDrainKw = onDropKwh * 3600f / Mathf.Max(onTime, 1e-3f);
        float hvacDeltaKw = auxOn - auxOff;
        bool hvacDrainFaster = onDrainKw > offDrainKw * 1.05f;
        _vehicle.HvacOn = false;

        // ---- (c) power steering at speed: aux must include the steering load ------------------
        _vehicle.Selector = DriveSelector.Drive;
        await AccelerateToAsync(25f, 20f);
        _input.Throttle = 0f;
        await StepSeconds(0.5f);
        float auxAtSpeed = await AverageAuxAsync(E7AuxAverageSeconds);
        float auxSteer = 0f;
        _input.Steer = 0.5f;
        await StepSeconds(0.5f);
        auxSteer = await AverageAuxAsync(0.5f);
        _input.Steer = 0f;
        await BrakeToStopAsync();

        // ---- (d) compressor power is part of the accessory ledger while it refills ------------
        await ResetAsync();
        _vehicle.Selector = DriveSelector.Neutral;
        _vehicle.Brakes.DrainReservoir(4f);
        float auxCompressor = 0f;
        float compressorKw = 0f;
        float terminalCompressor = 0f;
        bool compressorRunning = false;
        frames = 0;
        limit = MaxFrames(2.5f);
        while (frames < limit) {
            await StepFrames(1);
            frames++;
            if ((_vehicle.Electric?.CompressorRunning ?? false) || _vehicle.Brakes.CompressorActive) {
                compressorRunning = true;
                auxCompressor = Mathf.Max(auxCompressor, _vehicle.Electric?.AuxPowerKw ?? 0f);
                compressorKw = Mathf.Max(compressorKw, _vehicle.Electric?.CompressorPowerKw ?? 0f);
                terminalCompressor = Mathf.Max(terminalCompressor,
                    _vehicle.Electric?.Snapshot?.TerminalPowerKw ?? 0f);
            }
        }
        AirCompressorFacts compressorFacts = AirCompressorFacts.From(_vehicle);
        // §5.4: the compressor power is part of the accessory ledger and deducted from the bus. It may
        // be reported as its own line (CompressorPowerKw) — accept either combined or included.
        float accessoryLedgerKw = auxCompressor + compressorKw;
        bool compressorInAux = !compressorRunning
                               || accessoryLedgerKw >= auxOff + compressorFacts.DeclaredKw * E7CompressorAuxLow
                               || terminalCompressor >= auxOff + compressorFacts.DeclaredKw * E7CompressorAuxLow;

        result.Actual("hvac_declared_kw", hvacKw, "F2");
        result.Actual("hvac_always_on", hvacAlwaysOn);
        result.Actual("aux_off_kw", auxOff, "F2");
        result.Actual("aux_on_kw", auxOn, "F2");
        result.Actual("hvac_delta_kw", hvacDeltaKw, "F2");
        result.Actual("off_drain_kw", offDrainKw, "F2");
        result.Actual("on_drain_kw", onDrainKw, "F2");
        result.Actual("energy_ratio_measured_vs_aux", energyRatio, "F3");
        result.Actual("aux_at_speed_kw", auxAtSpeed, "F2");
        result.Actual("aux_steering_kw", auxSteer, "F2");
        result.Actual("compressor_running", compressorRunning);
        result.Actual("compressor_kw", compressorKw, "F2");
        result.Actual("aux_while_compressor_kw", auxCompressor, "F2");
        result.Actual("accessory_ledger_while_compressor_kw", accessoryLedgerKw, "F2");
        result.Actual("terminal_while_compressor_kw", terminalCompressor, "F2");

        if (auxOff <= 0f) {
            result.Fail($"accessory load reported as {auxOff:F2} kW at standstill (must be > 0)");
        }
        if (energyRatio < E7EnergyRatioLow || energyRatio > E7EnergyRatioHigh) {
            result.Fail($"battery drain {offDrainKw:F2} kW does not match the reported auxiliary load "
                        + $"{auxOff:F2} kW (ratio {energyRatio:F2}, expected "
                        + $"{E7EnergyRatioLow:F2}–{E7EnergyRatioHigh:F2})");
        }
        if (hvacAlwaysOn) {
            result.Actual("hvac_always_on_note", "profile forces HVAC on; A/B delta not asserted");
        } else if (hvacKw > 0f) {
            if (hvacDeltaKw < hvacKw * E7HvacAddLow || hvacDeltaKw > hvacKw * E7HvacAddHigh) {
                result.Fail($"HVAC changed the auxiliary load by {hvacDeltaKw:F2} kW, expected about "
                            + $"{hvacKw:F2} kW ({E7HvacAddLow:F2}–{E7HvacAddHigh:F2}×)");
            }
            if (!hvacDrainFaster) {
                result.Fail($"HVAC did not change the SOC drain direction/magnitude "
                            + $"({offDrainKw:F2} -> {onDrainKw:F2} kW)");
            }
        }
        float maxSpeedAux = auxOff + (accessories.PowerSteeringKw + accessories.HvacKw
                                      + accessories.AirCompressorKw + accessories.CoolingFanBaseKw
                                      + accessories.SteadyLowVoltageKw + E7SpeedAuxExtraSlackKw);
        if (auxAtSpeed < 0f || auxAtSpeed > maxSpeedAux) {
            result.Fail($"aux load at 25 km/h ({auxAtSpeed:F2} kW) is outside [0, "
                        + $"{maxSpeedAux:F2}] kW");
        }
        if (auxSteer < auxAtSpeed - 1f) {
            result.Fail($"steering input reduced the aux load ({auxAtSpeed:F2} -> {auxSteer:F2} kW)");
        }
        if (compressorRunning && !compressorInAux) {
            result.Fail($"compressor power is not included in the aux load "
                        + $"(aux {auxCompressor:F2} kW, compressor {compressorKw:F2} kW, "
                        + $"standstill aux {auxOff:F2} kW)");
        }

        FinishTest(result, _samples.Count);
    }

    // =============================================================================================
    // E8 — HUD / lamp / audio consumers read one authoritative snapshot, no diesel engine
    // =============================================================================================

    private async Task RunE8Async() {
        CaseResult result = Begin(8, "hud-lamps-audio-single-snapshot");

        // Reverse gear slot: the dashboard contract stores -1 for R while the physics enum stores
        // Reverse = 2. Before the 2026-11-01 fix the raw enum value reached the HUD and every
        // physical mechanism (including this BEV single-speed) displayed "D" while reversing.
        await ResetAsync();
        _vehicle.Selector = DriveSelector.Reverse;
        await StepSeconds(0.5f);
        VehicleDashboardData reverseData = _hud!.Refresh();
        bool reverseGearSlot = reverseData.GearLabel == "R" && reverseData.Gear == -1;
        result.Actual("hud_reverse_gear_label", reverseData.GearLabel);
        result.Actual("hud_reverse_gear", reverseData.Gear);
        if (!reverseGearSlot) {
            result.Fail($"reverse gear slot shows '{reverseData.GearLabel}' (gear {reverseData.Gear}), "
                        + "expected 'R' (-1)");
        }

        await ResetAsync();
        _vehicle.Selector = DriveSelector.Drive;
        bool accelerated = await AccelerateToAsync(25f, 20f);
        // While driving (not braking) with a non-trivial motor state.
        VehicleDashboardData data = _hud!.Refresh();
        ElectricPowertrain ev = _vehicle.Electric!;
        bool hudMatchesDrive = HudMatches(ev, data);

        // During regen braking: power values and the brake lamp must follow the applied regen.
        // The throttle must be released first: the core proposes drive torque from the throttle
        // independently of the brake pedal, so a held throttle would mask the regen blend entirely.
        _input.Throttle = 0f;
        _input.Brake = 0.5f;
        await StepSeconds(0.6f);
        VehicleDashboardData brakingData = _hud.Refresh();
        bool lampFromRegen = ev.BrakeLampActive && brakingData.BrakeLightOn && _vehicle.Lights.BrakeLightOn;
        float regenPowerDuringBraking = ev.RegenPowerKw;
        bool hudMatchesBraking = HudMatches(ev, brakingData);
        _input.Brake = 0f;

        // Mere coasting must not light the brake lamps even though coast regen is decelerating.
        await StepSeconds(0.3f);
        float coastRegenKw = 0f;
        bool coastLampSeen = false;
        int frames = 0;
        int limit = MaxFrames(0.8f);
        while (frames < limit) {
            await StepFrames(1);
            frames++;
            coastRegenKw = Mathf.Max(coastRegenKw, ev.RegenPowerKw);
            coastLampSeen |= _vehicle.Lights.BrakeLightOn;
        }
        bool coastLampOff = !coastLampSeen && !ev.BrakeLampActive;
        _input.Throttle = 1f; // keep some speed for the remaining checks
        await StepSeconds(0.4f);

        // Motor/engine audio during a drive window: the BEV motor frame must be authoritative and the
        // engine frame must stay Unknown (no fabricated diesel idle).
        var driveAudio = new PlayerVehicleAudioSource(
            _vehicle, new AudioEntityKey(VehicleAudioSourceKind.PlayerVehicle, 0, 1, 0));
        await StepFrames(1);
        VehicleAudioFrame driveAudioFrame = default;
        bool audioCaptured = driveAudio.TryCapture(ref driveAudioFrame);
        bool noDieselAudio = audioCaptured
                             && driveAudioFrame.Engine.State != EngineOperatingState.Running
                             && !driveAudioFrame.Engine.Rpm.IsAvailable;
        bool motorDriveFrameOk = audioCaptured
                                 && driveAudioFrame.Motor.State == ElectricMotorAudioState.Active
                                 && driveAudioFrame.Motor.Rpm.IsAvailable
                                 && driveAudioFrame.Motor.TorqueNm.IsAvailable
                                 && driveAudioFrame.Motor.PowerKw.IsAvailable
                                 && driveAudioFrame.Motor.IsDriving
                                 && driveAudioFrame.Motor.PowerKw.Value > 0f;
        driveAudio.Dispose();
        _input.Throttle = 0f;
        await StepSeconds(0.4f);

        // Coast/regen window: the same motor frame must report negative power (regenerating).
        var regenAudio = new PlayerVehicleAudioSource(
            _vehicle, new AudioEntityKey(VehicleAudioSourceKind.PlayerVehicle, 0, 4, 0));
        await StepFrames(1);
        VehicleAudioFrame regenAudioFrame = default;
        bool regenAudioCaptured = regenAudio.TryCapture(ref regenAudioFrame);
        bool motorRegenFrameOk = regenAudioCaptured
                                 && regenAudioFrame.Motor.State == ElectricMotorAudioState.Active
                                 && regenAudioFrame.Motor.Rpm.IsAvailable
                                 && regenAudioFrame.Motor.PowerKw.IsAvailable
                                 && regenAudioFrame.Motor.IsRegenerating
                                 && regenAudioFrame.Motor.PowerKw.Value < 0f;
        regenAudio.Dispose();

        // No diesel engine: no powertrain object, no engine preset, dashboard reports none.
        VehicleDashboardData finalData = _hud.Refresh();
        bool noDiesel = _vehicle.Powertrain == null
                        && _vehicle.Preset.Engine == null
                        && _vehicle.IsElectrified
                        && finalData.EngineRpm <= 0.01f
                        && finalData.PowertrainKind == PowertrainKind.BatteryElectric;

        // The HUD must be stable across refreshes in the same frame (one authoritative snapshot).
        VehicleDashboardData refreshAgain = _hud.Refresh();
        bool hudStable = Mathf.Abs(refreshAgain.Soc - finalData.Soc) < 1e-6f
                         && refreshAgain.Ready == finalData.Ready
                         && Mathf.Abs(refreshAgain.MotorRpm - finalData.MotorRpm) < 1e-3f;

        result.Actual("hud_matches_drive", hudMatchesDrive);
        result.Actual("hud_matches_braking", hudMatchesBraking);
        result.Actual("regen_power_braking_kw", regenPowerDuringBraking, "F2");
        result.Actual("brake_lamp_from_regen", lampFromRegen);
        result.Actual("coast_regen_kw", coastRegenKw, "F2");
        result.Actual("coast_lamp_off", coastLampOff);
        result.Actual("no_diesel", noDiesel);
        result.Actual("no_diesel_audio", noDieselAudio);
        result.Actual("audio_captured", audioCaptured);
        result.Actual("audio_engine_state", (int)driveAudioFrame.Engine.State);
        result.Actual("motor_audio_state", (int)driveAudioFrame.Motor.State);
        result.Actual("motor_audio_rpm", driveAudioFrame.Motor.Rpm.OrZero, "F1");
        result.Actual("motor_audio_power_kw", driveAudioFrame.Motor.PowerKw.OrZero, "F2");
        result.Actual("motor_audio_drive_frame_ok", motorDriveFrameOk);
        result.Actual("motor_audio_regen_captured", regenAudioCaptured);
        result.Actual("motor_audio_regen_power_kw", regenAudioFrame.Motor.PowerKw.OrZero, "F2");
        result.Actual("motor_audio_regen_frame_ok", motorRegenFrameOk);
        // A frame with no authoritative motor source (diesel / default) must not advertise a motor.
        result.Actual("default_frame_motor_unavailable", !default(VehicleAudioFrame).Motor.IsAvailable);
        result.Actual("hud_stable", hudStable);
        result.Actual("hud_soc", finalData.Soc, "F5");
        result.Actual("electric_soc", ev.Soc, "F5");
        result.Actual("hud_motor_rpm", finalData.MotorRpm, "F1");
        result.Actual("electric_motor_rpm", ev.MotorRpm, "F1");
        result.Actual("hud_drive_kw", finalData.DrivePowerKw, "F2");
        result.Actual("electric_drive_kw", ev.DrivePowerKw, "F2");
        result.Actual("hud_aux_kw", finalData.AuxPowerKw, "F2");
        result.Actual("electric_aux_kw", ev.AuxPowerKw, "F2");
        result.Actual("hud_range_km", finalData.RangeKmEstimate, "F1");
        result.Actual("electric_range_km", ev.RangeKmEstimate, "F1");

        if (!accelerated) {
            result.Fail("could not reach 25 km/h for the HUD consistency checks");
        }
        if (!hudMatchesDrive || !hudMatchesBraking) {
            result.Fail("the dashboard snapshot does not match the live Electric state "
                        + "(SOC/READY/charge/motor rpm/powers must come from the same authoritative snapshot)");
        }
        if (regenPowerDuringBraking < 1f) {
            result.Fail($"no regen power during the brake-pedal check ({regenPowerDuringBraking:F2} kW)");
        }
        if (!lampFromRegen) {
            result.Fail($"brake lamps did not come on from actual regen braking "
                        + $"(BrakeLampActive={ev.BrakeLampActive}, Lights.BrakeLightOn={_vehicle.Lights.BrakeLightOn})");
        }
        if (coastRegenKw < E8CoastRegenEvidenceKw) {
            result.Fail($"coasting regen power was only {coastRegenKw:F2} kW; the coasting lamp policy "
                        + "could not be evaluated");
        }
        if (!coastLampOff) {
            result.Fail($"brake lamps came on while merely coasting (regen {coastRegenKw:F1} kW, "
                        + $"BrakeLampActive={ev.BrakeLampActive}) — natural deceleration must not light them");
        }
        if (!noDiesel) {
            result.Fail($"BEV still reports a diesel engine (Powertrain={_vehicle.Powertrain != null}, "
                        + $"Preset.Engine={_vehicle.Preset.Engine != null}, dashboard rpm {finalData.EngineRpm:F1})");
        }
        if (!audioCaptured) {
            result.Fail("the audio source did not capture a physics-step frame for the BEV");
        }
        if (!noDieselAudio) {
            result.Fail($"audio fabricated a running diesel engine for the BEV "
                        + $"(state={driveAudioFrame.Engine.State}, "
                        + $"rpm available={driveAudioFrame.Engine.Rpm.IsAvailable})");
        }
        if (!motorDriveFrameOk) {
            result.Fail("BEV motor audio frame is not Active/driving with authoritative rpm/torque/power "
                        + $"(state={driveAudioFrame.Motor.State}, rpm={driveAudioFrame.Motor.Rpm.OrZero:F0}, "
                        + $"power={driveAudioFrame.Motor.PowerKw.OrZero:F1})");
        }
        if (!motorRegenFrameOk) {
            result.Fail("BEV motor audio frame does not report regeneration (negative power) while "
                        + $"coasting (captured={regenAudioCaptured}, state={regenAudioFrame.Motor.State}, "
                        + $"power={regenAudioFrame.Motor.PowerKw.OrZero:F1} kW)");
        }
        if (default(VehicleAudioFrame).Motor.IsAvailable) {
            result.Fail("a default (no powertrain) audio frame advertises an available motor frame");
        }
        if (!hudStable) {
            result.Fail("the dashboard snapshot changed between two refreshes in the same frame");
        }

        FinishTest(result, _samples.Count);
    }

    /// <summary>Compares every HUD EV field against the live adapter surface (§5.6).</summary>
    private static bool HudMatches(ElectricPowertrain ev, VehicleDashboardData data) {
        bool ok = data.PowertrainKind == ev.Definition.Kind
                  && data.Ready == ev.Ready
                  && data.HighVoltageState == ev.HvState
                  && data.Charging == ev.Charging
                  && Mathf.Abs(data.Soc - ev.Soc) <= E8SocTolerance
                  && Mathf.Abs(data.BatteryEnergyKwh - ev.EnergyKwh) <= E8EnergyToleranceKwh
                  && Mathf.Abs(data.MotorRpm - ev.MotorRpm) <= E8RpmTolerance
                  && Mathf.Abs(data.MotorTorqueNm - ev.MotorTorqueNm) <= 1f
                  && Mathf.Abs(data.DrivePowerKw - ev.DrivePowerKw) <= E8PowerToleranceKw
                  && Mathf.Abs(data.RegenPowerKw - ev.RegenPowerKw) <= E8PowerToleranceKw
                  && Mathf.Abs(data.AuxPowerKw - ev.AuxPowerKw) <= E8PowerToleranceKw
                  && Mathf.Abs(data.ChargerPowerKw - ev.ChargerPowerKw) <= E8PowerToleranceKw
                  && Mathf.Abs(data.AvailableDrivePowerKw - ev.AvailableDrivePowerKw) <= 1f
                  && data.DriveLimitReason == ev.DriveLimit
                  && data.RegenLimitReason == ev.RegenLimit
                  && Mathf.Abs(data.UnfulfilledDriveTorqueNm - ev.UnfulfilledDriveTorqueNm) <= 1f
                  && Mathf.Abs(data.RangeKmEstimate - ev.RangeKmEstimate) <= 0.5f
                  && float.IsFinite(data.Soc)
                  && float.IsFinite(data.MotorRpm);
        return ok;
    }

    /// <summary>
    /// Compares the dashboard hybrid snapshot against the live <see cref="HybridPowertrain"/> surface
    /// (task-8 acceptance: every consumer reads the same end-of-step snapshot). Returns a comma-joined
    /// list of mismatching field names (empty when the snapshot matches).
    /// </summary>
    private static string HybridHudMismatch(HybridPowertrain hybrid, VehicleDashboardData data) {
        var mismatches = new List<string>();
        void Check(string name, bool ok) {
            if (!ok) {
                mismatches.Add(name);
            }
        }

        Check("powertrain_kind", data.PowertrainKind == PowertrainKind.ParallelHybrid && data.IsHybrid);
        Check("electrified", data.Electrified);
        Check("ready", data.Ready == hybrid.Ready);
        Check("hv_state", data.HighVoltageState == hybrid.HvState);
        Check("charging", data.Charging == hybrid.Charging);
        Check("soc", Mathf.Abs(data.Soc - hybrid.Soc) <= E8SocTolerance);
        Check("energy", Mathf.Abs(data.BatteryEnergyKwh - hybrid.EnergyKwh) <= E8EnergyToleranceKwh);
        Check("motor_rpm", Mathf.Abs(data.MotorRpm - hybrid.MotorRpm) <= E8RpmTolerance);
        Check("motor_torque", Mathf.Abs(data.MotorTorqueNm - hybrid.MotorTorqueNm) <= 1f);
        Check("drive_kw", Mathf.Abs(data.DrivePowerKw - hybrid.DrivePowerKw) <= E8PowerToleranceKw);
        Check("regen_kw", Mathf.Abs(data.RegenPowerKw - hybrid.RegenPowerKw) <= E8PowerToleranceKw);
        Check("aux_kw", Mathf.Abs(data.AuxPowerKw - hybrid.AuxPowerKw) <= E8PowerToleranceKw);
        Check("charger_kw", Mathf.Abs(data.ChargerPowerKw - hybrid.ChargerPowerKw) <= E8PowerToleranceKw);
        Check("available_drive_kw", Mathf.Abs(data.AvailableDrivePowerKw - hybrid.AvailableDrivePowerKw) <= 1f);
        Check("drive_limit", data.DriveLimitReason == hybrid.DriveLimit);
        Check("regen_limit", data.RegenLimitReason == hybrid.RegenLimit);
        Check("unfulfilled_drive", Mathf.Abs(data.UnfulfilledDriveTorqueNm - hybrid.UnfulfilledDriveTorqueNm) <= 1f);
        Check("range_km", Mathf.Abs(data.RangeKmEstimate - hybrid.RangeKmEstimate) <= 0.5f);
        // NOTE: VehicleDashboardData.DistanceTravelledM is filled from the per-step
        // PowertrainStepResult.DistanceTravelledM (step distance), so it is not comparable with the
        // adapter's cumulative DistanceTravelledM; it is reported for information, not asserted.
        Check("hybrid_mode", data.HybridMode == hybrid.Mode);
        Check("engine_state", data.EngineRunState == hybrid.EngineState);
        Check("engine_rpm", Mathf.Abs(data.EngineRpm - hybrid.EngineRpm) <= E8RpmTolerance);
        Check("engine_torque", Mathf.Abs(data.EngineTorqueNm - hybrid.EngineTorqueNm) <= 1f);
        Check("engine_power", Mathf.Abs(data.EnginePowerKw - hybrid.EnginePowerKw) <= E8PowerToleranceKw);
        Check("mech_gear", data.MechanicalGear == hybrid.MechanicalGear);
        Check("c0_engaged", data.C0Engaged == hybrid.C0Engaged);
        Check("c0_slip", Mathf.Abs(data.C0Slip - hybrid.C0Slip) <= 1e-3f);
        Check("generator_kw", Mathf.Abs(data.GeneratorPowerKw - hybrid.GeneratorPowerKw) <= E8PowerToleranceKw);
        Check("crank_kw", Mathf.Abs(data.CrankPowerKw - hybrid.CrankPowerKw) <= E8PowerToleranceKw);
        Check("finite", float.IsFinite(data.Soc) && float.IsFinite(data.EngineRpm));
        return string.Join("+", mismatches);
    }

    private static bool HybridHudMatches(HybridPowertrain hybrid, VehicleDashboardData data) {
        return HybridHudMismatch(hybrid, data).Length == 0;
    }

    /// <summary>Mirror of the audio producer's <see cref="EngineRunState"/> → audio state mapping.</summary>
    private static EngineOperatingState MapAudioEngineState(EngineRunState state) => state switch {
        EngineRunState.Cranking => EngineOperatingState.Cranking,
        EngineRunState.Running => EngineOperatingState.Running,
        EngineRunState.Stopping => EngineOperatingState.Stopping,
        EngineRunState.Off => EngineOperatingState.Off,
        EngineRunState.Stalled => EngineOperatingState.Off,
        _ => EngineOperatingState.Unknown,
    };

    // =============================================================================================
    // E9 — loader assembly path (guarded by GamePaths.ValidateBase; skipped without base data)
    // =============================================================================================

    private async Task RunE9Async() {
        CaseResult result = Begin(9, "loader-bev-assembly-path");

        if (!GamePaths.ValidateBase(out string baseMessage)) {
            GD.Print($"[E9] loader-bev-assembly-path skipped: no base data ({baseMessage})");
            result.Actual("skipped", true);
            result.Actual("base", baseMessage);
            FinishTest(result, 0);
            return;
        }

        string? sii = System.Environment.GetEnvironmentVariable("BUSDRIVER_ELECTRIC_SII");
        if (string.IsNullOrWhiteSpace(sii)) {
            sii = E9DefaultSii;
        }
        string? previousPowertrain = System.Environment.GetEnvironmentVariable("BUSDRIVER_POWERTRAIN");
        System.Environment.SetEnvironmentVariable("BUSDRIVER_POWERTRAIN", "bev");

        VehicleController? loaded = null;
        try {
            VehiclePreset factoryPreset = VehiclePresetFactory.BatteryElectricCityBus2Axle();
            ElectrifiedPowertrainPreset? profile = factoryPreset.Electrified;
            bool profileValid = false;
            string profileError = "BatteryElectricCityBus2Axle() has no Electrified profile";
            if (profile != null) {
                profileValid = profile.Validate(out profileError);
            }
            loaded = VehicleLoader.LoadFromSii(sii, this, groundY: 0f, readPlayerInput: false,
                electrified: profile);
            if (loaded != null) {
                loaded.Position = new Vector3(0f, loaded.Position.Y, 420f);
                VehicleSpawnHelper.PlaceAtRest(loaded, 0f);
            }
            result.Actual("profile_valid", profileValid);
            if (!profileValid) {
                result.Fail($"BatteryElectricCityBus2Axle().Electrified is invalid: {profileError}");
            }
        } catch (Exception e) {
            result.Fail($"VehicleLoader.LoadFromSii(\"{sii}\", electrified: BEV) threw: {e.Message}");
        } finally {
            System.Environment.SetEnvironmentVariable("BUSDRIVER_POWERTRAIN", previousPowertrain);
        }

        if (loaded == null) {
            result.Actual("loaded", false);
            FinishTest(result, 0);
            return;
        }

        float socStart = loaded.Electric?.Soc ?? -1f;
        loaded.SetPowertrainPowerRequested(true);
        bool ready = false;
        int limit = MaxFrames(E9ReadyTimeoutSeconds);
        for (int i = 0; i < limit; i++) {
            await StepFrames(1);
            if (loaded.Electric is { Ready: true }) {
                ready = true;
                break;
            }
        }
        // Let one more frame settle so the snapshot/telemetry reflect READY.
        await StepFrames(2);

        bool hasElectric = loaded.Electric != null;
        bool noDieselPowertrain = loaded.Powertrain == null;
        bool noEnginePreset = loaded.Preset.Engine == null;
        bool isElectrified = loaded.IsElectrified;
        // Loader assembly must attach the vehicle audio for an electrified profile even though the BEV
        // has no diesel engine (Preset.Engine == null), and the controller must be motor-layer capable.
        VehicleAudioController? audioController = VehicleAudioController.Find(loaded);
        bool audioAttached = audioController != null;
        bool motorLayerCapable = audioController?.MotorLayerCapable ?? false;

        result.Actual("sii", sii);
        result.Actual("loaded", true);
        result.Actual("has_electric", hasElectric);
        result.Actual("no_diesel_powertrain", noDieselPowertrain);
        result.Actual("no_engine_preset", noEnginePreset);
        result.Actual("is_electrified", isElectrified);
        result.Actual("ready", ready);
        result.Actual("soc_start", socStart, "F4");
        result.Actual("soc_end", loaded.Electric?.Soc ?? -1f, "F4");
        result.Actual("hv_state", (int)(loaded.Electric?.HvState ?? HighVoltageState.Off));
        result.Actual("audio_attached", audioAttached);
        result.Actual("motor_layer_capable", motorLayerCapable);
        result.Actual("base", baseMessage);
        Vector3 inertia = loaded.Inertia;
        result.Actual("explicit_chassis_inertia", inertia.IsFinite() && inertia.X > 0f && inertia.Y > 0f && inertia.Z > 0f);
        if (!inertia.IsFinite() || inertia.X <= 0f || inertia.Y <= 0f || inertia.Z <= 0f) {
            result.Fail($"the loaded chassis did not receive explicit inertia ({inertia})");
        }

        if (!audioAttached) {
            result.Fail($"the loader did not attach a VehicleAudioController to the BEV (sii=\"{sii}\")");
        }
        if (!motorLayerCapable) {
            result.Fail("the loaded BEV audio controller is not motor-layer capable "
                        + "(electric motor synth must replace the missing diesel layers)");
        }

        if (!hasElectric) {
            result.Fail($"loaded vehicle has no Electric adapter (sii=\"{sii}\")");
        }
        if (!noDieselPowertrain) {
            result.Fail($"loaded BEV still created a diesel Powertrain (sii=\"{sii}\")");
        }
        if (!noEnginePreset) {
            result.Fail($"loaded BEV preset still has an Engine (sii=\"{sii}\")");
        }
        if (!isElectrified) {
            result.Fail("loaded vehicle reports IsElectrified == false");
        }
        if (!ready) {
            result.Fail($"loaded BEV did not reach READY within {E9ReadyTimeoutSeconds:F0} s after power-on");
        }

        loaded.QueueFree();
        await StepFrames(3);
        FinishTest(result, limit);
    }

    // =============================================================================================
    // P3 cases: E10 charging energy / taper / plug interlock, E11 ambient thermal derate
    // =============================================================================================

    private async Task RunE10Async() {
        CaseResult result = Begin(10, "charging-energy-taper-plug-interlock");

        await ResetAsync();
        ElectricPowertrain? maybeElectric = _vehicle.Electric;
        if (maybeElectric == null) {
            result.Fail("BEV adapter missing");
            FinishTest(result, 0);
            return;
        }
        ElectricPowertrain ev = maybeElectric;
        float plugEngage = ev.Definition.HighVoltage.PlugEngageSeconds;
        float plugIn = ev.Definition.Charging.PlugInSeconds;
        float cutoffSoc = ev.Definition.Charging.CutoffSoc;
        float maxChargeKw = ev.Definition.Charging.MaxChargePowerKw;

        // ---- (a) plug in at mid SOC and let the charger session come up ------------------------
        ev.SetBatterySoc(E10SocSeed);
        await StepFrames(1); // refresh the published snapshot with the seeded SOC
        float seededSoc = ev.Soc;
        _vehicle.SetChargePlugInserted(true);
        bool chargingSeen = await WaitUntilAsync(
            () => ev.Charging || ev.HvState == HighVoltageState.Charging,
            MaxFrames(plugEngage + 5f));
        // ChargingModel requires PlugInSeconds of connected session time before the CC phase starts.
        await StepSeconds(Mathf.Max(plugIn, 0f) + 0.5f);

        // ---- (b) measure the charge window ----------------------------------------------------
        float socStart = ev.Soc;
        float energyStart = ev.EnergyKwh;
        float chargerIntegralKwh = 0f;
        float chargerMaxKw = 0f;
        float minTerminalKw = float.MaxValue;
        float chargeWindowMaxSpeedKmh = 0f;
        float chargeWindowMaxDriveKw = 0f;
        bool finite = true;
        int frames = 0;
        int limit = MaxFrames(E10MeasureSeconds);
        _vehicle.Selector = DriveSelector.Neutral;
        _input.Throttle = 0f;
        while (frames < limit) {
            await StepFrames(1);
            frames++;
            chargerIntegralKwh += Mathf.Max(ev.ChargerPowerKw, 0f) * _dt / 3600f;
            chargerMaxKw = Mathf.Max(chargerMaxKw, ev.ChargerPowerKw);
            PowertrainStepResult? snap = ev.Snapshot;
            if (snap != null) {
                minTerminalKw = Mathf.Min(minTerminalKw, snap.TerminalPowerKw);
            }
            // Drive must stay blocked while the plug is in: request full throttle in the middle of
            // the window and require the bus to stay still.
            if (frames == limit / 2) {
                _vehicle.Selector = DriveSelector.Drive;
                _input.Throttle = 1f;
            }
            chargeWindowMaxSpeedKmh = Mathf.Max(chargeWindowMaxSpeedKmh, _vehicle.SpeedKmh);
            chargeWindowMaxDriveKw = Mathf.Max(chargeWindowMaxDriveKw, ev.DrivePowerKw);
            finite &= FiniteAll();
        }
        _vehicle.Selector = DriveSelector.Neutral;
        _input.Throttle = 0f;
        float socAfterCharge = ev.Soc;
        float energyGainKwh = ev.EnergyKwh - energyStart;
        float energyRatio = chargerIntegralKwh > 1e-6f ? energyGainKwh / chargerIntegralKwh : 0f;

        // ---- (c) high SOC: the CC-CV charger must taper toward the cutoff ----------------------
        ev.SetBatterySoc(E10TaperSoc);
        await StepFrames(1);
        float taperSocStart = ev.Soc;
        float taperPowerMaxKw = 0f;
        float taperPowerEndKw = 0f;
        frames = 0;
        limit = MaxFrames(E10TaperSeconds);
        while (frames < limit) {
            await StepFrames(1);
            frames++;
            taperPowerMaxKw = Mathf.Max(taperPowerMaxKw, ev.ChargerPowerKw);
            taperPowerEndKw = ev.ChargerPowerKw;
            finite &= FiniteAll();
        }

        // ---- (d) unplug: charging must stop and driving must return ----------------------------
        _vehicle.SetChargePlugInserted(false);
        bool chargingStopped = await WaitUntilAsync(() => !ev.Charging, MaxFrames(plugEngage + 5f));
        bool readyAfterUnplug = await WaitReadyAsync(ReadyTimeoutSeconds);
        _vehicle.Selector = DriveSelector.Drive;
        _input.Throttle = 1f;
        await StepSeconds(2f);
        float unpluggedDriveSpeedKmh = _vehicle.SpeedKmh;
        _input.Throttle = 0f;
        _vehicle.Selector = DriveSelector.Neutral;

        result.Actual("soc_seeded", seededSoc, "F4");
        result.Actual("charging_seen", chargingSeen);
        result.Actual("plug_in_seconds", plugIn, "F2");
        result.Actual("soc_start", socStart, "F5");
        result.Actual("soc_after_charge", socAfterCharge, "F5");
        result.Actual("soc_gain", socAfterCharge - socStart, "F5");
        result.Actual("energy_gain_kwh", energyGainKwh, "F5");
        result.Actual("charger_integral_kwh", chargerIntegralKwh, "F5");
        result.Actual("energy_ratio", energyRatio, "F3");
        result.Actual("charger_max_kw", chargerMaxKw, "F2");
        result.Actual("charger_peak_kw", maxChargeKw, "F2");
        result.Actual("min_terminal_kw", minTerminalKw == float.MaxValue ? 0f : minTerminalKw, "F2");
        result.Actual("charge_max_speed_kmh", chargeWindowMaxSpeedKmh, "F3");
        result.Actual("charge_max_drive_kw", chargeWindowMaxDriveKw, "F2");
        result.Actual("taper_soc", taperSocStart, "F4");
        result.Actual("taper_charger_kw", taperPowerEndKw, "F2");
        result.Actual("taper_charger_max_kw", taperPowerMaxKw, "F2");
        result.Actual("taper_fraction", chargerMaxKw > 1e-3f ? taperPowerMaxKw / chargerMaxKw : 0f, "F3");
        result.Actual("cutoff_soc", cutoffSoc, "F3");
        result.Actual("charging_stopped_after_unplug", chargingStopped);
        result.Actual("ready_after_unplug", readyAfterUnplug);
        result.Actual("unplugged_drive_speed_kmh", unpluggedDriveSpeedKmh, "F2");
        result.Actual("finite", finite);

        if (!finite) {
            result.Fail("non-finite value during the charging case");
        }
        if (!chargingSeen) {
            result.Fail("HV never entered the Charging state after inserting the plug");
        }
        if (chargerMaxKw < E10MinChargerPowerKw) {
            result.Fail($"charger never delivered power (peak {chargerMaxKw:F2} kW, "
                        + $"profile max {maxChargeKw:F0} kW)");
        }
        if (energyGainKwh < E10MinChargedEnergyKwh) {
            result.Fail($"battery gained only {energyGainKwh:F5} kWh over {E10MeasureSeconds:F0} s "
                        + $"of charging (charger integral {chargerIntegralKwh:F5} kWh): "
                        + "charging power is not settled into the battery");
        }
        if (!(socAfterCharge > socStart + 1e-4f)) {
            result.Fail($"SOC did not rise while charging ({socStart:F5} -> {socAfterCharge:F5})");
        }
        if (energyRatio < E10EnergyRatioLow || energyRatio > E10EnergyRatioHigh) {
            result.Fail($"battery energy gain / charger integral = {energyRatio:F2}, expected "
                        + $"{E10EnergyRatioLow:F2}–{E10EnergyRatioHigh:F2} (double settlement or lost energy)");
        }
        if (minTerminalKw > E10MinTerminalChargeKw) {
            result.Fail($"battery terminal power never went negative while charging "
                        + $"(min {minTerminalKw:F2} kW, expected <= {E10MinTerminalChargeKw:F0} kW)");
        }
        if (chargeWindowMaxSpeedKmh > E10MaxChargeSpeedKmh
            || chargeWindowMaxDriveKw > E10MaxChargeDrivePowerKw) {
            result.Fail($"drive was not blocked while plugged in (speed {chargeWindowMaxSpeedKmh:F2} km/h, "
                        + $"drive power {chargeWindowMaxDriveKw:F2} kW)");
        }
        if (chargerMaxKw > 1e-3f && taperPowerMaxKw > chargerMaxKw * E10TaperMaxFraction) {
            result.Fail($"charger did not taper near the cutoff: {taperPowerMaxKw:F2} kW at SOC "
                        + $"{taperSocStart:F3} ({taperPowerMaxKw / chargerMaxKw:P0} of the CC peak, cap "
                        + $"{E10TaperMaxFraction:P0}; CutoffSoc {cutoffSoc:F2})");
        }
        if (!chargingStopped) {
            result.Fail("charging did not stop after unplugging the charge connector");
        }
        if (!readyAfterUnplug) {
            result.Fail("HV did not return to READY after unplugging");
        }
        if (unpluggedDriveSpeedKmh < E10UnplugDriveKmh) {
            result.Fail($"bus did not drive after unplugging (speed {unpluggedDriveSpeedKmh:F2} km/h)");
        }

        FinishTest(result, frames);
    }

    private async Task RunE11Async() {
        CaseResult result = Begin(11, "ambient-thermal-heating-and-derate");

        await ResetAsync();
        ElectricPowertrain? maybeElectric = _vehicle.Electric;
        if (maybeElectric == null) {
            result.Fail("BEV adapter missing");
            FinishTest(result, 0);
            return;
        }
        ElectricPowertrain ev = maybeElectric;
        AccessoryDefinition accessories = ev.Definition.Accessories;
        float heaterDeltaKw = accessories.HvacHeatingKw + accessories.BatteryHeaterKw - accessories.HvacKw;
        _vehicle.Selector = DriveSelector.Neutral;
        _vehicle.HvacOn = true;
        bool finite = true;

        // ---- (a) 25 °C baseline with HVAC on ---------------------------------------------------
        ev.SetAmbientTemperature(E11AmbientNormal);
        await StepSeconds(E11WarmupSeconds);
        (float auxNormalKw, float drainNormalKw) = await MeasureStandstillLoadAsync(E11MeasureSeconds);
        float batteryTempNormal = ev.BatteryTempC;
        float availableNormalKw = ev.AvailableDrivePowerKw;

        // ---- (b) cold ambient: heating loads and faster drain ----------------------------------
        ev.SetAmbientTemperature(E11AmbientCold);
        // The ambient hook changes the bus load request; the 2000 kJ/K pack cannot cool down within a
        // test window, so seed the exposed core battery model's temperature to the ambient value (the
        // documented checkpoint API) to exercise the cold-band heater/derate behaviour.
        ev.Battery.Reset(ev.Soc, E11AmbientCold);
        await StepSeconds(E11WarmupSeconds);
        (float auxColdKw, float drainColdKw) = await MeasureStandstillLoadAsync(E11MeasureSeconds);
        float batteryTempCold = ev.BatteryTempC;
        bool coldAuxHigher = auxColdKw >= auxNormalKw + E11MinColdAuxDeltaKw;
        bool coldDrainFaster = drainColdKw > drainNormalKw * E11MinColdDrainRatio;

        // ---- (c) hot ambient: discharge derate + temperature band ------------------------------
        ev.SetAmbientTemperature(E11AmbientHot);
        ev.Battery.Reset(ev.Soc, E11AmbientHot);
        await StepSeconds(E11WarmupSeconds);
        float batteryTempHot = ev.BatteryTempC;
        float availableHotKw = ev.AvailableDrivePowerKw;
        TorqueLimitReason hotDriveLimit = ev.DriveLimit;
        bool hotLimitFlag = (hotDriveLimit & TorqueLimitReason.Hot) != TorqueLimitReason.None;
        bool powerDerated = availableHotKw <= availableNormalKw * E11MaxHotPowerFraction;
        bool finiteHot = FiniteAll();

        // ---- (d) restore normal ambient --------------------------------------------------------
        ev.SetAmbientTemperature(E11AmbientNormal);
        ev.Battery.Reset(ev.Soc, E11AmbientNormal);
        await StepFrames(2);
        float batteryTempRestored = ev.BatteryTempC;
        bool finiteRestored = FiniteAll();
        finite = finiteHot && finiteRestored;

        result.Actual("ambient_normal_c", E11AmbientNormal, "F1");
        result.Actual("ambient_cold_c", E11AmbientCold, "F1");
        result.Actual("ambient_hot_c", E11AmbientHot, "F1");
        result.Actual("aux_normal_kw", auxNormalKw, "F2");
        result.Actual("aux_cold_kw", auxColdKw, "F2");
        result.Actual("aux_cold_delta_kw", auxColdKw - auxNormalKw, "F2");
        result.Actual("declared_heater_delta_kw", heaterDeltaKw, "F2");
        result.Actual("drain_normal_kw", drainNormalKw, "F2");
        result.Actual("drain_cold_kw", drainColdKw, "F2");
        result.Actual("drain_cold_ratio", drainNormalKw > 1e-4f ? drainColdKw / drainNormalKw : 0f, "F3");
        result.Actual("battery_temp_normal_c", batteryTempNormal, "F2");
        result.Actual("battery_temp_cold_c", batteryTempCold, "F2");
        result.Actual("battery_temp_hot_c", batteryTempHot, "F2");
        result.Actual("battery_temp_restored_c", batteryTempRestored, "F2");
        result.Actual("available_normal_kw", availableNormalKw, "F2");
        result.Actual("available_hot_kw", availableHotKw, "F2");
        result.Actual("drive_limit_hot", hotLimitFlag);
        result.Actual("drive_limit_raw", (int)hotDriveLimit);
        result.Actual("finite", finite);

        if (!finite) {
            result.Fail("non-finite value during the ambient/thermal case");
        }
        if (!coldAuxHigher) {
            result.Fail($"cold ambient did not raise the aux load by at least "
                        + $"{E11MinColdAuxDeltaKw:F1} kW ({auxNormalKw:F2} -> {auxColdKw:F2} kW; "
                        + $"declared heater delta {heaterDeltaKw:F2} kW)");
        }
        if (!coldDrainFaster) {
            result.Fail($"cold ambient did not drain the battery faster ({drainNormalKw:F2} -> "
                        + $"{drainColdKw:F2} kW)");
        }
        if (batteryTempCold > E11ColdTempMax) {
            result.Fail($"battery temperature {batteryTempCold:F1} °C is not in the cold band at "
                        + $"{E11AmbientCold:F0} °C ambient (expected <= {E11ColdTempMax:F0})");
        }
        if (batteryTempHot < E11HotTempMin || batteryTempHot > E11HotTempMax) {
            result.Fail($"battery temperature {batteryTempHot:F1} °C is outside the hot band "
                        + $"[{E11HotTempMin:F0}, {E11HotTempMax:F0}] at {E11AmbientHot:F0} °C ambient");
        }
        if (!powerDerated && !hotLimitFlag) {
            result.Fail($"no hot derate at {E11AmbientHot:F0} °C ambient / {batteryTempHot:F1} °C battery: "
                        + $"available drive power {availableNormalKw:F1} -> {availableHotKw:F1} kW, "
                        + $"DriveLimit={hotDriveLimit}");
        }
        if (batteryTempRestored < E11AmbientNormal - 1f) {
            result.Fail($"ambient restore did not warm the battery back "
                        + $"({batteryTempRestored:F1} °C, expected ~{E11AmbientNormal:F0})");
        }

        FinishTest(result, 0);
    }

    /// <summary>Measures the standstill accessory load and the battery-drain rate over a window.</summary>
    private async Task<(float auxAvgKw, float drainKw)> MeasureStandstillLoadAsync(float seconds) {
        float energyStart = EnergyKwh();
        float auxSum = 0f;
        int frames = MaxFrames(seconds);
        for (int i = 0; i < frames; i++) {
            await StepFrames(1);
            auxSum += _vehicle.Electric?.AuxPowerKw ?? 0f;
        }
        float dropKwh = energyStart - EnergyKwh();
        float drainKw = dropKwh * 3600f / Mathf.Max(seconds, 1e-3f);
        return (auxSum / Mathf.Max(frames, 1), drainKw);
    }

    // =============================================================================================
    // P3+ cases: E12/E13 data-driven profile binding from config/powertrain/profiles.json
    // =============================================================================================

    /// <summary>
    /// Config-bound battery-electric vehicle: the project config layer must bind bydbus1 to the
    /// "BYD Bus 1 (Battery Electric)" profile through the real loader chain with NO env override, and
    /// the loaded bus must READY + drive. Skipped (still PASS) when no game data is mounted.
    /// </summary>
    private async Task RunE12Async() {
        CaseResult result = Begin(12, "config-bound-bev-vehicle");

        if (!GamePaths.ValidateBase(out string baseMessage)) {
            GD.Print($"[E12] config-bound-bev-vehicle skipped: no base data ({baseMessage})");
            result.Actual("skipped", true);
            result.Actual("base", baseMessage);
            FinishTest(result, 0);
            return;
        }

        string? previousPowertrain = System.Environment.GetEnvironmentVariable("BUSDRIVER_POWERTRAIN");
        System.Environment.SetEnvironmentVariable("BUSDRIVER_POWERTRAIN", null);
        VehicleController? vehicle = null;
        bool finite = true;
        try {
            PowertrainProfileCatalogLoader.Reload();
            PowertrainProfileCatalog? catalog = PowertrainProfileCatalogLoader.Catalog;
            bool catalogOk = catalog != null;
            bool catalogCountOk = catalog != null && catalog.Profiles.Count == 5;
            bool catalogSourceOk = PowertrainProfileCatalogLoader.SourceDescription.Contains("profiles.json");
            string catalogError = PowertrainProfileCatalogLoader.LastError;
            string catalogSource = PowertrainProfileCatalogLoader.SourceDescription;

            vehicle = VehicleLoader.LoadFromSii(E12BevSii, this, groundY: 0f, readPlayerInput: false,
                electrified: null);
            ParkLoadedVehicle(vehicle, E12ParkZ);
            if (vehicle != null) {
                vehicle.ReadPlayerInput = true;
                vehicle.InputSource = new ScriptedInputSource();
                vehicle.SetPowertrainPowerRequested(true);
            }

            bool hasElectric = vehicle?.Electric != null;
            bool noDieselPowertrain = vehicle?.Powertrain == null;
            bool noEnginePreset = vehicle?.Preset.Engine == null;
            bool noTransmission = vehicle?.Preset.Transmission == null;
            bool nameOk = vehicle?.Preset.DisplayName == E12ExpectedName;
            bool kindOk = vehicle?.Electric?.Definition.Kind == PowertrainKind.BatteryElectric;
            string profileId = vehicle?.Preset.Electrified?.ProfileId ?? "";
            int wheelCount = vehicle?.GetWheels().Count ?? 0;

            // READY (HV precharge 0.7 + ready 1.0) then a short drive on the flat pad.
            bool ready = vehicle != null && await WaitVehicleReadyAsync(vehicle, 12f);
            float speedStartKmh = vehicle?.SpeedKmh ?? 0f;
            float socStart = vehicle?.Electric?.Soc ?? float.NaN;
            float maxDriveKw = 0f;
            float maxSpeedKmh = speedStartKmh;
            if (vehicle != null) {
                vehicle.Selector = DriveSelector.Drive;
                var input = (ScriptedInputSource)vehicle.InputSource;
                input.Throttle = 1f;
                int frames = 0;
                int limit = MaxFrames(3f);
                while (frames < limit) {
                    await StepFrames(1);
                    frames++;
                    maxDriveKw = Mathf.Max(maxDriveKw, vehicle.Electric?.DrivePowerKw ?? 0f);
                    maxSpeedKmh = Mathf.Max(maxSpeedKmh, vehicle.SpeedKmh);
                    finite &= VehicleStateFinite(vehicle);
                }
                input.Throttle = 0f;
            }
            float socEnd = vehicle?.Electric?.Soc ?? float.NaN;

            result.Actual("catalog_loaded", catalogOk);
            result.Actual("catalog_profiles", catalog?.Profiles.Count ?? -1);
            result.Actual("catalog_source", catalogSource);
            result.Actual("catalog_error", catalogError.Length == 0 ? "none" : catalogError);
            result.Actual("sii", E12BevSii);
            result.Actual("loaded", vehicle != null);
            result.Actual("display_name", vehicle?.Preset.DisplayName ?? "missing");
            result.Actual("profile_id", profileId.Length == 0 ? "none" : profileId);
            result.Actual("has_electric", hasElectric);
            result.Actual("no_diesel_powertrain", noDieselPowertrain);
            result.Actual("no_engine_preset", noEnginePreset);
            result.Actual("no_transmission", noTransmission);
            result.Actual("kind_battery_electric", kindOk);
            result.Actual("wheels", wheelCount);
            result.Actual("ready", ready);
            result.Actual("drive_power_max_kw", maxDriveKw, "F2");
            result.Actual("speed_start_kmh", speedStartKmh, "F2");
            result.Actual("speed_max_kmh", maxSpeedKmh, "F2");
            result.Actual("soc_start", socStart, "F5");
            result.Actual("soc_end", socEnd, "F5");
            result.Actual("finite", finite);
            result.Actual("base", baseMessage);

            if (!finite) {
                result.Fail("non-finite value while driving the config-bound BEV");
            }
            if (!catalogOk) {
                result.Fail($"powertrain profile catalog not loaded ({catalogError})");
            }
            if (!catalogCountOk) {
                result.Fail($"catalog has {catalog?.Profiles.Count ?? -1} profiles, expected 3 "
                            + "(bydbus1 BEV + bydbus2 hybrid + bydbus3 VVVF)");
            }
            if (!catalogSourceOk) {
                result.Fail($"catalog source description '{catalogSource}' does not reference profiles.json");
            }
            if (vehicle == null) {
                result.Fail($"VehicleLoader.LoadFromSii(\"{E12BevSii}\", electrified: null) failed");
            } else {
                if (!hasElectric) {
                    result.Fail("bydbus1 loaded without an Electric adapter (catalog binding not applied)");
                }
                if (!noDieselPowertrain) {
                    result.Fail("config-bound BEV still created a diesel Powertrain");
                }
                if (!noEnginePreset) {
                    result.Fail("config-bound BEV preset still has an Engine");
                }
                if (!noTransmission) {
                    result.Fail("config-bound BEV preset still has a Transmission");
                }
                if (!nameOk) {
                    result.Fail($"display name '{vehicle.Preset.DisplayName}' != '{E12ExpectedName}'");
                }
                if (!kindOk) {
                    result.Fail("bound profile kind is not BatteryElectric");
                }
                if (wheelCount == 0) {
                    result.Fail("loaded BEV has no wheel controllers");
                }
                if (!ready) {
                    result.Fail("config-bound BEV never reached READY");
                }
                if (maxDriveKw <= 0f || maxSpeedKmh - speedStartKmh < 1f) {
                    result.Fail($"config-bound BEV did not drive (drive {maxDriveKw:F2} kW, "
                                + $"speed {speedStartKmh:F2} -> {maxSpeedKmh:F2} km/h)");
                }
                if (!(socEnd < socStart - 1e-6f)) {
                    result.Fail($"SOC did not decrease while driving ({socStart:F5} -> {socEnd:F5})");
                }
            }
        } catch (Exception e) {
            result.Fail($"config-bound BEV load/drive threw: {e.Message}");
        } finally {
            System.Environment.SetEnvironmentVariable("BUSDRIVER_POWERTRAIN", previousPowertrain);
        }

        if (vehicle != null) {
            vehicle.QueueFree();
            await RawFrames(2);
        }
        FinishTest(result, 0);
    }

    /// <summary>
    /// Config-bound parallel-hybrid vehicle (bydbus2 overlay) plus the original-chain control: a
    /// vehicle with no catalog binding (remark1) must still load the legacy diesel chain. Skipped
    /// (still PASS) when no game data is mounted.
    /// </summary>
    private async Task RunE13Async() {
        CaseResult result = Begin(13, "config-bound-hybrid-and-diesel-control");

        if (!GamePaths.ValidateBase(out string baseMessage)) {
            GD.Print($"[E13] config-bound-hybrid-and-diesel-control skipped: no base data ({baseMessage})");
            result.Actual("skipped", true);
            result.Actual("base", baseMessage);
            FinishTest(result, 0);
            return;
        }

        string? previousPowertrain = System.Environment.GetEnvironmentVariable("BUSDRIVER_POWERTRAIN");
        System.Environment.SetEnvironmentVariable("BUSDRIVER_POWERTRAIN", null);
        VehicleController? hybridVehicle = null;
        VehicleController? dieselVehicle = null;
        bool finite = true;
        try {
            // ---- config overlay + SII library visibility (the config layer is the lowest VFS layer) --
            IReadOnlyList<string> driveables = BusDriver.ConsoleHosts.VehicleSiiLibrary.ListDriveableSii();
            bool listHasBev = driveables.Contains("vehicle/driveable/bydbus1.sii", StringComparer.OrdinalIgnoreCase);
            bool listHasHybrid = driveables.Contains("vehicle/driveable/bydbus2.sii", StringComparer.OrdinalIgnoreCase);
            bool resolveHybrid = BusDriver.ConsoleHosts.VehicleSiiLibrary.TryResolve("bydbus2", out string resolvedHybrid);

            // ---- E13a: config-bound parallel hybrid ------------------------------------------------
            PowertrainProfileCatalogLoader.Reload();
            hybridVehicle = VehicleLoader.LoadFromSii(E13HybridSii, this, groundY: 0f, readPlayerInput: false,
                electrified: null);
            ParkLoadedVehicle(hybridVehicle, E13HybridParkZ);
            ScriptedInputSource? hybridInput = null;
            if (hybridVehicle != null) {
                hybridInput = new ScriptedInputSource();
                hybridVehicle.ReadPlayerInput = true;
                hybridVehicle.InputSource = hybridInput;
                hybridVehicle.SetPowertrainPowerRequested(true);
            }

            bool hasHybrid = hybridVehicle?.Hybrid != null;
            bool noElectric = hybridVehicle?.Electric == null;
            bool noDieselPowertrain = hybridVehicle?.Powertrain == null;
            bool hasEnginePreset = hybridVehicle?.Preset.Engine != null;
            int forwardGears = hybridVehicle?.Preset.Transmission?.ForwardGearCount ?? 0;
            bool hasAmt = hybridVehicle?.Preset.Transmission != null && forwardGears >= 2;
            bool hybridNameOk = hybridVehicle?.Preset.DisplayName == E13ExpectedName;
            bool hybridKindOk = hybridVehicle?.Hybrid?.Definition.Kind == PowertrainKind.ParallelHybrid;
            float engineTorqueNm = hybridVehicle?.Preset.Engine?.MaxTorque ?? 0f;
            string hybridDisplayName = hybridVehicle?.Preset.DisplayName ?? "missing";

            bool hybridReady = hybridVehicle != null && await WaitVehicleReadyAsync(hybridVehicle, 12f);
            bool evLaunchFinite = true;
            float evDriveMaxKw = 0f;
            float hybridSpeedStartKmh = hybridVehicle?.SpeedKmh ?? 0f;
            if (hybridVehicle != null && hybridInput != null) {
                hybridVehicle.Selector = DriveSelector.Drive;
                // Low-load EV launch below the supervisor's load-start threshold, then full throttle
                // to trigger the engine start (bounded, no NaN allowed in either phase).
                hybridInput.Throttle = 0.3f;
                int frames = 0;
                int limit = MaxFrames(0.8f);
                while (frames < limit) {
                    await StepFrames(1);
                    frames++;
                    evDriveMaxKw = Mathf.Max(evDriveMaxKw, hybridVehicle.Hybrid?.DrivePowerKw ?? 0f);
                    evLaunchFinite &= VehicleStateFinite(hybridVehicle);
                }
                hybridInput.Throttle = 1f;
            }
            bool engineStarted = false;
            float engineRpmMax = 0f;
            float hybridDriveMaxKw = 0f;
            if (hybridVehicle != null) {
                int frames = 0;
                int limit = MaxFrames(10f);
                while (frames < limit) {
                    await StepFrames(1);
                    frames++;
                    HybridPowertrain? hybrid = hybridVehicle.Hybrid;
                    engineRpmMax = Mathf.Max(engineRpmMax, hybrid?.EngineRpm ?? 0f);
                    hybridDriveMaxKw = Mathf.Max(hybridDriveMaxKw, hybrid?.DrivePowerKw ?? 0f);
                    finite &= VehicleStateFinite(hybridVehicle);
                    if (hybrid is { EngineRunning: true } && hybrid.EngineRpm > 100f) {
                        engineStarted = true;
                        break;
                    }
                }
                if (hybridInput != null) {
                    hybridInput.Throttle = 0f;
                }
            }
            float hybridSpeedEndKmh = hybridVehicle?.SpeedKmh ?? 0f;

            hybridVehicle?.QueueFree();
            hybridVehicle = null;
            await RawFrames(2);

            // ---- E13b: original-chain control (no catalog binding -> legacy diesel) ----------------
            dieselVehicle = VehicleLoader.LoadFromSii(E13DieselSii, this, groundY: 0f, readPlayerInput: false,
                electrified: null);
            ParkLoadedVehicle(dieselVehicle, E13DieselParkZ);
            bool dieselPowertrain = dieselVehicle?.Powertrain != null;
            bool dieselNoElectric = dieselVehicle?.Electric == null;
            bool dieselNoHybrid = dieselVehicle?.Hybrid == null;
            bool dieselEnginePreset = dieselVehicle?.Preset.Engine != null;
            bool dieselNoElectrifiedPreset = dieselVehicle?.Preset.Electrified == null;
            float dieselIdleRpm = dieselVehicle?.Powertrain?.EngineRpm ?? 0f;

            result.Actual("sii", E13HybridSii);
            result.Actual("display_name", hybridDisplayName);
            result.Actual("has_hybrid", hasHybrid);
            result.Actual("no_electric", noElectric);
            result.Actual("no_diesel_powertrain", noDieselPowertrain);
            result.Actual("engine_preset_max_torque_nm", engineTorqueNm, "F1");
            result.Actual("transmission_gears", forwardGears);
            result.Actual("amt_multigear", hasAmt);
            result.Actual("kind_parallel_hybrid", hybridKindOk);
            result.Actual("ready", hybridReady);
            result.Actual("ev_drive_max_kw", evDriveMaxKw, "F2");
            result.Actual("engine_started", engineStarted);
            result.Actual("engine_rpm_max", engineRpmMax, "F0");
            result.Actual("hybrid_drive_max_kw", hybridDriveMaxKw, "F2");
            result.Actual("speed_start_kmh", hybridSpeedStartKmh, "F2");
            result.Actual("speed_end_kmh", hybridSpeedEndKmh, "F2");
            result.Actual("ev_launch_finite", evLaunchFinite);
            result.Actual("finite", finite);
            result.Actual("sii_library_has_bydbus1", listHasBev);
            result.Actual("sii_library_has_bydbus2", listHasHybrid);
            result.Actual("sii_resolve_bydbus2", resolveHybrid);
            result.Actual("resolved_bydbus2", resolvedHybrid);
            result.Actual("control_sii", E13DieselSii);
            result.Actual("control_powertrain", dieselPowertrain);
            result.Actual("control_no_electric", dieselNoElectric);
            result.Actual("control_no_hybrid", dieselNoHybrid);
            result.Actual("control_engine_preset", dieselEnginePreset);
            result.Actual("control_no_electrified_preset", dieselNoElectrifiedPreset);
            result.Actual("control_engine_rpm", dieselIdleRpm, "F0");
            result.Actual("base", baseMessage);

            if (!finite || !evLaunchFinite) {
                result.Fail("non-finite value while driving the config-bound hybrid");
            }
            if (!listHasBev || !listHasHybrid) {
                result.Fail("VehicleSiiLibrary.ListDriveableSii() does not expose both byd vehicles "
                            + "(config overlay not visible through the VFS)");
            }
            if (!resolveHybrid || resolvedHybrid != "vehicle/driveable/bydbus2.sii") {
                result.Fail($"VehicleSiiLibrary.TryResolve(\"bydbus2\") -> {resolveHybrid} "
                            + $"('{resolvedHybrid}', expected 'vehicle/driveable/bydbus2.sii')");
            }
            if (!hasHybrid) {
                result.Fail("bydbus2 loaded without a Hybrid adapter (catalog binding not applied)");
            }
            if (!noElectric) {
                result.Fail("config-bound hybrid also created an Electric adapter");
            }
            if (!noDieselPowertrain) {
                result.Fail("config-bound hybrid still created the diesel Powertrain chain");
            }
            if (!hasEnginePreset) {
                result.Fail("config-bound hybrid has no Engine preset (engine kept by the hybrid profile)");
            }
            if (!hasAmt) {
                result.Fail($"config-bound hybrid transmission is not a multi-gear AMT "
                            + $"({forwardGears} forward gears)");
            }
            if (!hybridNameOk) {
                result.Fail($"display name '{hybridDisplayName}' != '{E13ExpectedName}'");
            }
            if (engineTorqueNm <= 0f) {
                result.Fail("config-bound hybrid engine preset has no MaxTorque calibration");
            }
            if (!hybridKindOk) {
                result.Fail("bound hybrid profile kind is not ParallelHybrid");
            }
            if (!hybridReady) {
                result.Fail("config-bound hybrid never reached READY");
            }
            if (evDriveMaxKw <= 0f) {
                result.Fail("engine-off EV launch produced no drive power");
            }
            if (!engineStarted) {
                result.Fail($"engine did not start under full throttle (max rpm {engineRpmMax:F0})");
            }
            if (hybridSpeedEndKmh - hybridSpeedStartKmh < 1f) {
                result.Fail($"config-bound hybrid did not move (speed {hybridSpeedStartKmh:F2} -> "
                            + $"{hybridSpeedEndKmh:F2} km/h)");
            }
            if (!dieselPowertrain || !dieselNoElectric || !dieselNoHybrid) {
                result.Fail("original-chain control failed: remark1 is not running the legacy diesel chain "
                            + $"(Powertrain={dieselPowertrain}, Electric={!dieselNoElectric}, "
                            + $"Hybrid={!dieselNoHybrid})");
            }
            if (!dieselEnginePreset || !dieselNoElectrifiedPreset) {
                result.Fail("original-chain control preset is not the unmodified diesel preset");
            }
            if (!(dieselIdleRpm > 100f)) {
                result.Fail($"original-chain control engine is not idling ({dieselIdleRpm:F0} rpm)");
            }
        } catch (Exception e) {
            result.Fail($"config-bound vehicle/control load threw: {e.Message}");
        } finally {
            System.Environment.SetEnvironmentVariable("BUSDRIVER_POWERTRAIN", previousPowertrain);
        }

        hybridVehicle?.QueueFree();
        dieselVehicle?.QueueFree();
        await RawFrames(2);
        FinishTest(result, 0);
    }

    /// <summary>
    /// Parks a freshly loaded extra vehicle far from the active test bus and zeroes its motion so it
    /// cannot interact with the BEV/hybrid cases that run in the same scene.
    /// </summary>
    private static void ParkLoadedVehicle(VehicleController? vehicle, float z) {
        if (vehicle == null) {
            return;
        }
        vehicle.Position = new Vector3(0f, vehicle.Position.Y, z);
        vehicle.LinearVelocity = Vector3.Zero;
        vehicle.AngularVelocity = Vector3.Zero;
        vehicle.Sleeping = false;
        VehicleSpawnHelper.PlaceAtRest(vehicle, 0f);
    }

    /// <summary>Waits for an arbitrary (extra) vehicle's electrified adapter to reach READY.</summary>
    private async Task<bool> WaitVehicleReadyAsync(VehicleController vehicle, float timeoutSeconds) {
        int frames = 0;
        int limit = MaxFrames(timeoutSeconds);
        while (frames < limit) {
            if (vehicle.Electric is { Ready: true } || vehicle.Hybrid is { Ready: true }) {
                return true;
            }
            await StepFrames(1);
            frames++;
        }
        return vehicle.Electric is { Ready: true } || vehicle.Hybrid is { Ready: true };
    }

    /// <summary>Finite-state check for an arbitrary vehicle (extra loaded vehicles are not the active one).</summary>
    private static bool VehicleStateFinite(VehicleController vehicle) {
        if (!IsFinite(vehicle.GlobalPosition) || !IsFinite(vehicle.LinearVelocity)
            || !IsFinite(vehicle.AngularVelocity) || !IsFinite(vehicle.SpeedKmh)
            || !IsFinite(vehicle.ForwardSpeed)) {
            return false;
        }
        if (vehicle.Electric != null) {
            ElectricPowertrain electric = vehicle.Electric;
            if (!IsFinite(electric.Soc) || !IsFinite(electric.MotorRpm)
                || !IsFinite(electric.DrivePowerKw) || !IsFinite(electric.RegenPowerKw)
                || !IsFinite(electric.AuxPowerKw)) {
                return false;
            }
        }
        if (vehicle.Hybrid != null) {
            HybridPowertrain hybrid = vehicle.Hybrid;
            if (!IsFinite(hybrid.Soc) || !IsFinite(hybrid.EngineRpm) || !IsFinite(hybrid.EngineTorqueNm)
                || !IsFinite(hybrid.MotorRpm) || !IsFinite(hybrid.DrivePowerKw)
                || !IsFinite(hybrid.C0Slip) || !IsFinite(hybrid.GeneratorPowerKw)
                || !IsFinite(hybrid.CrankPowerKw)) {
                return false;
            }
        }
        foreach (WheelController wheel in vehicle.GetWheels()) {
            if (!IsFinite(wheel.Load) || !IsFinite(wheel.AngularVelocity) || !IsFinite(wheel.ForwardSlip)) {
                return false;
            }
        }
        return true;
    }

    // =============================================================================================
    // P2 hybrid cases H1–H6 (docs/electrified-powertrain-impl.md §6.3)
    // =============================================================================================

    /// <summary>The active vehicle's hybrid adapter; throws when a H case ran without a hybrid setup.</summary>
    private HybridPowertrain Hybrid => _vehicle.Hybrid
        ?? throw new InvalidOperationException("hybrid adapter missing on the active vehicle");

    /// <summary>Resets on the hybrid and optionally seeds SOC/selector through the §5.6 test hooks.</summary>
    private async Task<HybridPowertrain?> ResetHybridAsync(float? soc = null,
        DriveSelector selector = DriveSelector.Neutral) {
        await ResetAsync();
        HybridPowertrain? hybrid = _vehicle.Hybrid;
        if (hybrid == null) {
            return null;
        }
        if (soc.HasValue) {
            hybrid.SetBatterySoc(soc.Value);
        }
        _vehicle.Selector = selector;
        // One short settle so the supervisor/traction controller sees the seeded SOC and selector.
        await StepSeconds(0.2f);
        return hybrid;
    }

    private Task<bool> WaitEngineRunningAsync(bool running, float timeoutSeconds) {
        return WaitUntilAsync(() => _vehicle.Hybrid is HybridPowertrain h && h.EngineRunning == running,
            MaxFrames(timeoutSeconds));
    }

    /// <summary>Sum of |wheel MotorTorque| (drive torque actually delivered to the wheels).</summary>
    private float SumAbsWheelMotorTorqueNm() {
        float sum = 0f;
        foreach (WheelController wheel in _vehicle.GetWheels()) {
            sum += Mathf.Abs(wheel.MotorTorque);
        }
        return sum;
    }

    /// <summary>Sum of the applied regen torque amplitude at the wheels.</summary>
    private float SumWheelRegenTorqueNm() {
        float sum = 0f;
        foreach (WheelController wheel in _vehicle.GetWheels()) {
            sum += Mathf.Abs(wheel.RegenTorque);
        }
        return sum;
    }

    /// <summary>
    /// Config-bound VVVF induction BEV (bydbus3 overlay + profile bydbus3-vvvf): the loader must bind
    /// battery_electric + drive_model=im_vvvf + audio_model=vvvf, the vehicle must drive, the step
    /// snapshot must publish the electrical state, and the audio frame must select the VVVF backend.
    /// Skipped (still PASS) when no game data is mounted.
    /// </summary>
    private async Task RunE14Async() {
        CaseResult result = Begin(14, "config-bound-vvvf-induction-vehicle");

        if (!GamePaths.ValidateBase(out string baseMessage)) {
            GD.Print($"[E14] config-bound-vvvf-induction-vehicle skipped: no base data ({baseMessage})");
            result.Actual("skipped", true);
            result.Actual("base", baseMessage);
            FinishTest(result, 0);
            return;
        }

        string? previousPowertrain = System.Environment.GetEnvironmentVariable("BUSDRIVER_POWERTRAIN");
        System.Environment.SetEnvironmentVariable("BUSDRIVER_POWERTRAIN", null);
        VehicleController? vehicle = null;
        bool finite = true;
        try {
            PowertrainProfileCatalogLoader.Reload();
            PowertrainProfileCatalog? catalog = PowertrainProfileCatalogLoader.Catalog;
            bool catalogOk = catalog != null && catalog.Profiles.Count == 5;
            PowertrainProfileBinding? binding = catalog?.Profiles.FirstOrDefault(p => p.Id == "bydbus3-vvvf");
            bool catalogVvvfOk = binding != null
                                 && binding.Definition.Motor.DriveModel == MotorDriveModel.ImVvvf
                                 && binding.Definition.AudioModel == MotorAudioModel.Vvvf;

            vehicle = VehicleLoader.LoadFromSii(E14VvvfSii, this, groundY: 0f, readPlayerInput: false,
                electrified: null);
            ParkLoadedVehicle(vehicle, E14VvvfParkZ);
            if (vehicle != null) {
                vehicle.ReadPlayerInput = true;
                vehicle.InputSource = new ScriptedInputSource();
                vehicle.SetPowertrainPowerRequested(true);
            }

            bool hasElectric = vehicle?.Electric != null;
            bool noDieselPowertrain = vehicle?.Powertrain == null;
            bool noEnginePreset = vehicle?.Preset.Engine == null;
            bool nameOk = vehicle?.Preset.DisplayName == E14ExpectedName;
            ElectrifiedPowertrainPreset? preset = vehicle?.Preset.Electrified;
            bool driveModelOk = preset?.DriveModel == MotorDriveModel.ImVvvf;
            bool audioModelOk = preset?.AudioModel == MotorAudioModel.Vvvf;
            bool programLoadedOk = preset?.TractionProgramStatus == DriveProgramStatus.Loaded
                                   && preset.TractionProgram != null
                                   && !string.IsNullOrWhiteSpace(preset.DriveProgramId);
            bool inductionOk = preset != null && preset.InductionPolePairs == 4
                               && preset.InductionBaseFrequencyHz > 1f;
            int wheelCount = vehicle?.GetWheels().Count ?? 0;

            bool ready = vehicle != null && await WaitVehicleReadyAsync(vehicle, 12f);
            float speedStartKmh = vehicle?.SpeedKmh ?? 0f;
            float maxDriveKw = 0f;
            float maxSpeedKmh = speedStartKmh;
            ElectricDriveState drive = default;
            if (vehicle != null) {
                vehicle.Selector = DriveSelector.Drive;
                var input = (ScriptedInputSource)vehicle.InputSource;
                input.Throttle = 1f;
                int frames = 0;
                int limit = MaxFrames(3f);
                while (frames < limit) {
                    await StepFrames(1);
                    frames++;
                    maxDriveKw = Mathf.Max(maxDriveKw, vehicle.Electric?.DrivePowerKw ?? 0f);
                    maxSpeedKmh = Mathf.Max(maxSpeedKmh, vehicle.SpeedKmh);
                    ElectricDriveState snapshotDrive = vehicle.Electric?.Snapshot?.Drive ?? default;
                    if (snapshotDrive.Available && snapshotDrive.ElectricalFrequencyHz > 0f) {
                        drive = snapshotDrive;
                    }

                    finite &= VehicleStateFinite(vehicle);
                }
                input.Throttle = 0f;
            }

            // Audio frame contract: the extended motor frame must select VVVF and publish the
            // electrical/audio-side quantities from the authoritative snapshot.
            bool audioFrameOk = false;
            bool audioElectricsOk = false;
            VehicleAudioFrame audioFrame = default;
            if (vehicle != null) {
                var audio = new PlayerVehicleAudioSource(
                    vehicle, new AudioEntityKey(VehicleAudioSourceKind.PlayerVehicle, 0, 77, 0));
                try {
                    // The capture source publishes on the end-of-step event: advance one physics step
                    // after subscribing before reading the frame (same pattern as E8).
                    await StepFrames(1);
                    if (audio.TryCapture(ref audioFrame)) {
                        audioFrameOk = audioFrame.Motor.State == ElectricMotorAudioState.Active
                                       && audioFrame.Motor.DriveModel == MotorDriveModel.ImVvvf;
                        audioElectricsOk = audioFrame.Motor.ElectricalFrequencyHz.IsAvailable
                                           && audioFrame.Motor.ElectricalFrequencyHz.Value > 0f
                                           && audioFrame.Motor.CarrierFrequencyHz.IsAvailable
                                           && audioFrame.Motor.CarrierFrequencyHz.Value > 0f
                                           && audioFrame.Motor.Modulation is MotorModulationMode.FixedCarrier
                                               or MotorModulationMode.AsynchronousCurve
                                               or MotorModulationMode.SynchronousPwm
                                               or MotorModulationMode.SegmentedCarrier
                                           && audioFrame.Motor.ProgramStatus == DriveProgramStatus.Loaded
                                           && !string.IsNullOrWhiteSpace(audioFrame.Motor.StageId)
                                           && audioFrame.Motor.StateAuthority
                                           && audioFrame.Motor.CarrierAvailable;
                    }
                } finally {
                    audio.Dispose();
                }
            }

            bool driveStateOk = drive.Available
                                && drive.Model == MotorDriveModel.ImVvvf
                                && drive.PolePairs == 4
                                && drive.ElectricalFrequencyHz > 1f
                                && drive.CarrierFrequencyHz >= 2000f - 1f
                                && drive.CarrierFrequencyHz <= 6000f + 1f
                                && drive.Modulation is MotorModulationMode.FixedCarrier
                                    or MotorModulationMode.AsynchronousCurve
                                    or MotorModulationMode.SynchronousPwm
                                    or MotorModulationMode.SegmentedCarrier
                                && drive.Program.Status == DriveProgramStatus.Loaded
                                && !string.IsNullOrWhiteSpace(drive.Program.StageId)
                                && drive.ExcitationEnabled
                                && drive.Load01 > 0f
                                && drive.CurrentProvenance == MotorCurrentProvenance.Estimated;

            result.Actual("catalog_loaded", catalogOk);
            result.Actual("catalog_vvvf", catalogVvvfOk);
            result.Actual("sii", E14VvvfSii);
            result.Actual("loaded", vehicle != null);
            result.Actual("display_name", vehicle?.Preset.DisplayName ?? "missing");
            result.Actual("has_electric", hasElectric);
            result.Actual("no_diesel_powertrain", noDieselPowertrain);
            result.Actual("no_engine_preset", noEnginePreset);
            result.Actual("drive_model_im_vvvf", driveModelOk);
            result.Actual("audio_model_vvvf", audioModelOk);
            result.Actual("drive_program_loaded", programLoadedOk);
            result.Actual("drive_program_id", preset?.DriveProgramId ?? "missing");
            result.Actual("drive_program_stage", drive.Program.StageId ?? "missing");
            result.Actual("induction_params", inductionOk);
            result.Actual("wheels", wheelCount);
            result.Actual("ready", ready);
            result.Actual("drive_power_max_kw", maxDriveKw, "F2");
            result.Actual("speed_start_kmh", speedStartKmh, "F2");
            result.Actual("speed_max_kmh", maxSpeedKmh, "F2");
            result.Actual("drive_state", driveStateOk);
            result.Actual("drive_electrical_hz", drive.ElectricalFrequencyHz, "F2");
            result.Actual("drive_carrier_hz", drive.CarrierFrequencyHz, "F1");
            result.Actual("drive_slip", drive.Slip, "F4");
            result.Actual("audio_frame", audioFrameOk);
            result.Actual("audio_electrics", audioElectricsOk);
            result.Actual("finite", finite);

            if (!finite) {
                result.Fail("non-finite value while driving the config-bound VVVF BEV");
            }
            if (!catalogOk) {
                result.Fail($"powertrain catalog not loaded or profile count != 3 "
                            + $"({PowertrainProfileCatalogLoader.LastError})");
            }
            if (!catalogVvvfOk) {
                result.Fail("catalog profile bydbus3-vvvf is missing im_vvvf/vvvf");
            }
            if (vehicle == null) {
                result.Fail($"VehicleLoader.LoadFromSii(\"{E14VvvfSii}\", electrified: null) failed");
            } else {
                if (!hasElectric) {
                    result.Fail("bydbus3 loaded without an Electric adapter (VVVF binding not applied)");
                }
                if (!noDieselPowertrain || !noEnginePreset) {
                    result.Fail("config-bound VVVF BEV still carries a diesel engine/transmission");
                }
                if (!nameOk) {
                    result.Fail($"display name '{vehicle.Preset.DisplayName}' != '{E14ExpectedName}'");
                }
                if (!driveModelOk) {
                    result.Fail("preset DriveModel is not ImVvvf");
                }
                if (!audioModelOk) {
                    result.Fail("preset AudioModel is not Vvvf");
                }
                if (!programLoadedOk) {
                    result.Fail("preset drive program is not loaded (status="
                                + $"{preset?.TractionProgramStatus}, id='{preset?.DriveProgramId}', "
                                + $"message='{preset?.TractionProgramStatusMessage}')");
                }
                if (!inductionOk) {
                    result.Fail("induction parameters were not copied into the preset");
                }
                if (wheelCount == 0) {
                    result.Fail("loaded VVVF BEV has no wheel controllers");
                }
                if (!ready) {
                    result.Fail("config-bound VVVF BEV never reached READY");
                }
                if (maxDriveKw <= 0f || maxSpeedKmh - speedStartKmh < 1f) {
                    result.Fail($"config-bound VVVF BEV did not drive (drive {maxDriveKw:F2} kW, "
                                + $"speed {speedStartKmh:F2} -> {maxSpeedKmh:F2} km/h)");
                }
                if (!driveStateOk) {
                    result.Fail("electric drive snapshot did not publish the VVVF electrical state");
                }
                if (!audioFrameOk || !audioElectricsOk) {
                    result.Fail("audio motor frame did not select VVVF / publish electrical quantities");
                }
            }
        } catch (Exception e) {
            result.Fail($"config-bound VVVF load/drive threw: {e.Message}");
        } finally {
            System.Environment.SetEnvironmentVariable("BUSDRIVER_POWERTRAIN", previousPowertrain);
        }

        if (vehicle != null) {
            vehicle.QueueFree();
            await RawFrames(2);
        }
        FinishTest(result, 0);
    }

    // ---- H1: electric launch → engine start → C0 engagement -------------------------------------


    private async Task RunH1Async() {
        CaseResult result = Begin(101, "electric-launch-engine-start-c0-engagement");

        HybridPowertrain? maybeHybrid = await ResetHybridAsync(soc: 0.9f, selector: DriveSelector.Drive);
        if (maybeHybrid == null) {
            result.Fail("hybrid adapter missing");
            FinishTest(result, 0);
            return;
        }
        HybridPowertrain hybrid = maybeHybrid;
        HybridDefinition def = hybrid.Definition;

        float socStart = hybrid.Soc;
        float startSpeed = _vehicle.ForwardSpeed;

        // ---- Phase A: engine-off electric launch ---------------------------------------------
        // The supervisor starts the engine on a load request at throttle >= 0.75, and once moving at
        // >= 0.35, so a pure full-throttle launch would go straight to EngineStarting and could not
        // exhibit a measurable EV-only phase. A 0.30 pedal keeps the engine off while the motor still
        // delivers useful torque; the launch window is measured here, then the pedal is floored.
        _input.Throttle = H1LaunchThrottle;
        _input.Brake = 0f;
        int launchFrames = 0;        // frames with the engine OFF (EV-only launch)
        int launchModeFrames = 0;    // subset in supervisor mode ElectricLaunch (traction demand)
        float launchPowerMax = 0f;
        float launchSpeedKmh = 0f;
        bool finite = true;
        int launchLimit = MaxFrames(H1LaunchSeconds);
        for (int i = 0; i < launchLimit; i++) {
            await StepFrames(1);
            if (hybrid.EngineRunning || hybrid.EngineState != EngineRunState.Off) {
                break;
            }
            launchFrames++;
            if (hybrid.Mode == HybridMode.ElectricLaunch) {
                launchModeFrames++;
            }
            launchPowerMax = Mathf.Max(launchPowerMax, hybrid.DrivePowerKw);
            launchSpeedKmh = _vehicle.SpeedKmh;
            finite &= FiniteAll();
        }

        bool crankSeen = false;
        float crankPowerMax = 0f;
        float crankRpmMax = 0f;
        bool runningSeen = false;
        float timeToRun = -1f;
        bool c0Seen = false;
        float c0SlipMin = 1f;
        float postEngagePowerMax = 0f;
        float speedAtEngage = 0f;
        float maxJerk = 0f;
        float jerkAtTime = -1f;
        float jerkAtSpeedKmh = 0f;
        string jerkAtPhase = "none";
        float tStart = _simTime;
        bool completed = false;

        // ---- Phase B: full throttle → load-triggered engine start → C0 engagement --------------
        _input.Throttle = 1f;
        int limit = MaxFrames(H1TimeoutSlackSeconds + 15f);
        int frames = 0;
        while (frames < limit) {
            float accelBefore = _vehicle.LongitudinalAcceleration;
            await StepFrames(1);
            frames++;
            float elapsed = _simTime - tStart;

            if (!crankSeen
                && (hybrid.EngineState == EngineRunState.Cranking || hybrid.Mode == HybridMode.EngineStarting)) {
                crankSeen = true;
            }
            if (crankSeen && !runningSeen) {
                crankPowerMax = Mathf.Max(crankPowerMax, hybrid.CrankPowerKw);
                crankRpmMax = Mathf.Max(crankRpmMax, hybrid.EngineRpm);
                if (hybrid.EngineRunning && hybrid.EngineRpm >= def.EngineIdleRpm * 0.8f) {
                    runningSeen = true;
                    timeToRun = elapsed;
                }
            }
            if (runningSeen) {
                c0SlipMin = Mathf.Min(c0SlipMin, Mathf.Max(hybrid.C0Slip, 0f));
                if (!c0Seen && hybrid.C0Engaged) {
                    c0Seen = true;
                    speedAtEngage = _vehicle.SpeedKmh;
                }
                if (c0Seen) {
                    postEngagePowerMax = Mathf.Max(postEngagePowerMax, hybrid.DrivePowerKw);
                }
            }
            if (_dt > 1e-6f) {
                float jerk = Mathf.Abs(_vehicle.LongitudinalAcceleration - accelBefore) / _dt;
                if (jerk > maxJerk) {
                    maxJerk = jerk;
                    jerkAtTime = elapsed;
                    jerkAtSpeedKmh = _vehicle.SpeedKmh;
                    jerkAtPhase = c0Seen ? "post-c0" : runningSeen ? "c0-engage" : crankSeen ? "crank" : "throttle-step";
                }
            }
            finite &= FiniteAll();

            if (c0Seen && timeToRun >= 0f && elapsed >= timeToRun + 2f) {
                completed = true;
                break;
            }
        }
        _input.Throttle = 0f;

        float finalEngineRpm = hybrid.EngineRpm;
        float speedGainAfterEngageKmh = _vehicle.SpeedKmh - speedAtEngage;
        HybridMode finalMode = hybrid.Mode;
        float socDrop = socStart - hybrid.Soc;

        result.Actual("launch_seconds", launchFrames * _dt, "F2");
        result.Actual("launch_mode_frames", launchModeFrames);
        result.Actual("launch_speed_kmh", launchSpeedKmh, "F2");
        result.Actual("launch_power_kw", launchPowerMax, "F2");
        result.Actual("launch_throttle", H1LaunchThrottle, "F2");
        result.Actual("start_speed_ms", startSpeed, "F3");
        result.Actual("crank_seen", crankSeen);
        result.Actual("crank_power_kw", crankPowerMax, "F2");
        result.Actual("crank_rpm_max", crankRpmMax, "F0");
        result.Actual("engine_running_seen", runningSeen);
        result.Actual("time_to_run_s", timeToRun, "F2");
        result.Actual("final_engine_rpm", finalEngineRpm, "F0");
        result.Actual("c0_engaged", c0Seen);
        result.Actual("c0_slip_min", c0SlipMin, "F3");
        result.Actual("post_engage_power_kw", postEngagePowerMax, "F2");
        result.Actual("speed_at_engage_kmh", speedAtEngage, "F2");
        result.Actual("speed_gain_after_engage_kmh", speedGainAfterEngageKmh, "F2");
        result.Actual("final_mode", finalMode.ToString());
        result.Actual("soc_drop", socDrop, "F5");
        result.Actual("max_jerk_ms3", maxJerk, "F1");
        result.Actual("max_jerk_at", $"{jerkAtTime:F2}s@{jerkAtSpeedKmh:F1}km/h");
        result.Actual("max_jerk_phase", jerkAtPhase);
        result.Actual("min_engine_off_s", def.MinEngineOffSeconds, "F1");
        result.Actual("finite", finite);

        if (!finite) {
            result.Fail("non-finite value during the launch/start/engage sequence");
        }
        if (launchFrames * _dt < H1MinLaunchSeconds) {
            result.Fail($"engine-off electric-launch window too short ({launchFrames} frames / "
                        + $"{launchFrames * _dt:F2} s, expected >= {H1MinLaunchSeconds:F1} s)");
        }
        if (launchModeFrames < 10) {
            result.Fail($"supervisor mode ElectricLaunch was only seen for {launchModeFrames} frames "
                        + "during the engine-off launch");
        }
        if (launchSpeedKmh < 1f) {
            result.Fail($"the bus did not move during the electric launch ({launchSpeedKmh:F2} km/h)");
        }
        if (launchPowerMax < H1MinLaunchPowerKw) {
            result.Fail($"no electric launch torque: peak drive power {launchPowerMax:F1} kW");
        }
        if (!crankSeen) {
            result.Fail("the engine never showed a crank/EngineStarting phase after the launch window");
        }
        if (crankPowerMax < H1MinCrankPowerKw) {
            result.Fail($"crank power never rose above {H1MinCrankPowerKw:F2} kW "
                        + $"(motor must drag the engine)");
        }
        if (crankRpmMax < H1MinCrankRpm) {
            result.Fail($"engine rpm only reached {crankRpmMax:F0} during cranking "
                        + $"(expected >= {H1MinCrankRpm:F0})");
        }
        if (!runningSeen) {
            result.Fail("the engine never reached running speed/idle");
        }
        if (!c0Seen) {
            result.Fail("C0 never engaged after the engine started");
        }
        if (c0SlipMin > H1MaxC0Slip) {
            result.Fail($"C0 slip stayed at {c0SlipMin:F2} (expected <= {H1MaxC0Slip:F2} when engaged)");
        }
        if (postEngagePowerMax < H1PostEngagePowerKw) {
            result.Fail($"drive power after C0 engagement only {postEngagePowerMax:F1} kW "
                        + $"(expected >= {H1PostEngagePowerKw:F0})");
        }
        if (speedGainAfterEngageKmh < 2f) {
            result.Fail($"bus stopped accelerating after the engine engaged "
                        + $"(speed gain {speedGainAfterEngageKmh:F2} km/h)");
        }
        if (finalEngineRpm < def.EngineIdleRpm * 0.8f) {
            result.Fail($"engine rpm {finalEngineRpm:F0} is below the idle band");
        }
        if (!(socDrop > 0f)) {
            result.Fail("SOC did not drop during the electric launch (no energy consumed)");
        }
        if (maxJerk > H1MaxJerk) {
            result.Fail($"torque discontinuity during start/engagement: {maxJerk:F0} m/s³ > "
                        + $"{H1MaxJerk:F0} m/s³");
        }
        if (!completed) {
            result.Fail("the launch→start→engage sequence did not complete within the timeout");
        }

        FinishTest(result, frames);
    }

    // ---- H2: crank reaction torque / energy -----------------------------------------------------

    private async Task RunH2Async() {
        CaseResult result = Begin(102, "engine-crank-reaction-torque-energy");

        HybridPowertrain? maybeHybrid = await ResetHybridAsync();
        if (maybeHybrid == null) {
            result.Fail("hybrid adapter missing");
            FinishTest(result, 0);
            return;
        }
        HybridPowertrain hybrid = maybeHybrid;
        HybridDefinition def = hybrid.Definition;

        _vehicle.Selector = DriveSelector.Neutral;
        _input.Throttle = 0f;
        _input.Brake = 0f;
        // Below SocForceStartBelow: the forced start bypasses MinEngineOffSeconds, so the crank
        // happens immediately at standstill. Step one frame after seeding so the published snapshot
        // reflects the new SOC before it is used as the energy baseline (the adapter's Soc/EnergyKwh
        // read the last snapshot first, which would otherwise still hold the pre-seed value).
        hybrid.SetBatterySoc(0.2f);
        await StepFrames(1);
        float socStart = hybrid.Soc;
        float energyStart = hybrid.EnergyKwh;

        bool crankSeen = false;
        float crankPowerMax = 0f;
        float crankEnergyKwh = 0f;
        float engineRpmMax = 0f;
        float wheelTorqueMax = 0f;
        float speedMax = 0f;
        bool running = false;
        bool finite = true;

        int frames = 0;
        int limit = MaxFrames(8f);
        while (frames < limit) {
            await StepFrames(1);
            frames++;
            float crankKw = hybrid.CrankPowerKw;
            if (crankKw > 0.01f || hybrid.EngineState == EngineRunState.Cranking
                || hybrid.Mode == HybridMode.EngineStarting) {
                crankSeen = true;
            }
            crankPowerMax = Mathf.Max(crankPowerMax, crankKw);
            crankEnergyKwh += Mathf.Max(crankKw, 0f) * _dt / 3600f;
            engineRpmMax = Mathf.Max(engineRpmMax, hybrid.EngineRpm);
            wheelTorqueMax = Mathf.Max(wheelTorqueMax, SumAbsWheelMotorTorqueNm());
            speedMax = Mathf.Max(speedMax, _vehicle.SpeedKmh);
            finite &= FiniteAll();
            if (hybrid.EngineRunning && hybrid.EngineRpm >= def.EngineIdleRpm * 0.8f
                && hybrid.Mode != HybridMode.EngineStarting) {
                running = true;
                break;
            }
        }
        await StepSeconds(1f); // let the running/charging mode settle

        float energyDrop = energyStart - hybrid.EnergyKwh;
        float socEnd = hybrid.Soc;
        float energyRatio = crankEnergyKwh > 1e-6f ? energyDrop / crankEnergyKwh : 0f;
        HybridMode finalMode = hybrid.Mode;
        float finalRpm = hybrid.EngineRpm;

        result.Actual("crank_seen", crankSeen);
        result.Actual("crank_power_kw", crankPowerMax, "F2");
        result.Actual("crank_energy_kwh", crankEnergyKwh, "F6");
        result.Actual("engine_rpm_max", engineRpmMax, "F0");
        result.Actual("engine_idle_rpm", def.EngineIdleRpm, "F0");
        result.Actual("engine_running", running);
        result.Actual("final_engine_rpm", finalRpm, "F0");
        result.Actual("final_mode", finalMode.ToString());
        result.Actual("wheel_torque_max_nm", wheelTorqueMax, "F1");
        result.Actual("speed_max_kmh", speedMax, "F3");
        result.Actual("soc_start", socStart, "F5");
        result.Actual("soc_end", socEnd, "F5");
        result.Actual("energy_drop_kwh", energyDrop, "F6");
        result.Actual("energy_ratio", energyRatio, "F3");
        result.Actual("finite", finite);

        if (!finite) {
            result.Fail("non-finite value during the crank sequence");
        }
        if (!crankSeen) {
            result.Fail("no crank phase observed after forcing a low-SOC start");
        }
        if (crankPowerMax < H2MinCrankPowerKw) {
            result.Fail($"crank power never exceeded {H2MinCrankPowerKw:F2} kW");
        }
        if (crankEnergyKwh < H2MinCrankEnergyKwh) {
            result.Fail($"integrated crank energy {crankEnergyKwh:F6} kWh is below "
                        + $"{H2MinCrankEnergyKwh:F6} kWh (free rpm?)");
        }
        if (!running) {
            result.Fail("the engine never reached running/idle after the forced start");
        }
        if (engineRpmMax < def.EngineIdleRpm * H2MinEngineRpmRatio) {
            result.Fail($"engine rpm peaked at {engineRpmMax:F0}, below "
                        + $"{H2MinEngineRpmRatio:P0} of idle ({def.EngineIdleRpm:F0})");
        }
        if (wheelTorqueMax > H2MaxZeroDriveNm) {
            result.Fail($"wheel drive torque {wheelTorqueMax:F1} Nm reached the wheels during the crank "
                        + $"(expected <= {H2MaxZeroDriveNm:F0} Nm: crank reaction only)");
        }
        if (speedMax > H2MaxSpeedKmh) {
            result.Fail($"bus moved during the standstill crank ({speedMax:F2} km/h)");
        }
        if (!(socEnd < socStart - 1e-6f)) {
            result.Fail($"SOC did not drop during cranking ({socStart:F5} -> {socEnd:F5}): no free rpm");
        }
        if (energyRatio < H2MinEnergyRatio) {
            result.Fail($"battery energy drop {energyDrop:F6} kWh covers only {energyRatio:P0} of the "
                        + $"crank work ({crankEnergyKwh:F6} kWh); expected >= {H2MinEnergyRatio:P0}");
        }

        FinishTest(result, frames);
    }

    // ---- H3: charge (EngineDriveCharge) and assist (EngineAssist) -------------------------------

    private async Task RunH3Async() {
        CaseResult result = Begin(103, "engine-drive-charge-and-assist");

        // ---- (a) charge window: low SOC, engine running, medium load --------------------------
        HybridPowertrain? maybeHybrid = await ResetHybridAsync();
        if (maybeHybrid == null) {
            result.Fail("hybrid adapter missing");
            FinishTest(result, 0);
            return;
        }
        HybridPowertrain hybrid = maybeHybrid;
        HybridDefinition def = hybrid.Definition;

        _vehicle.Selector = DriveSelector.Neutral;
        hybrid.SetBatterySoc(0.2f);
        bool started = await WaitEngineRunningAsync(true, 6f);
        if (!started) {
            result.Fail("engine did not start for the charge window (forced low-SOC start)");
            FinishTest(result, 0);
            return;
        }
        hybrid.SetBatterySoc(0.35f); // inside the charge band (force-start .. stop threshold)
        _vehicle.Selector = DriveSelector.Drive;
        _input.Throttle = 0.5f;
        await StepSeconds(0.5f);

        float chargeSocStart = hybrid.Soc;
        float chargeSpeedStart = _vehicle.SpeedKmh;
        int chargeFrames = 0;
        int chargeSamples = 0;
        float generatorMaxKw = 0f;
        float chargeMotorSumKw = 0f;
        float chargeMotorMaxKw = 0f;
        bool chargeFinite = true;
        int frames = 0;
        int limit = MaxFrames(3f);
        while (frames < limit) {
            await StepFrames(1);
            frames++;
            chargeSamples++;
            if (hybrid.Mode == HybridMode.EngineDriveCharge) {
                chargeFrames++;
            }
            generatorMaxKw = Mathf.Max(generatorMaxKw, hybrid.GeneratorPowerKw);
            chargeMotorSumKw += hybrid.DrivePowerKw;
            chargeMotorMaxKw = Mathf.Max(chargeMotorMaxKw, hybrid.DrivePowerKw);
            chargeFinite &= FiniteAll();
        }
        _input.Throttle = 0f;
        float chargeSocEnd = hybrid.Soc;
        float chargeTime = Mathf.Max(frames * _dt, 1e-3f);
        float chargeSpeedGain = _vehicle.SpeedKmh - chargeSpeedStart;
        float chargeAccel = chargeSpeedGain / chargeTime;
        float chargeMotorAvgKw = chargeMotorSumKw / Mathf.Max(chargeSamples, 1);

        // ---- (b) assist window: high SOC, engine running, full throttle -----------------------
        HybridPowertrain? maybeAssist = await ResetHybridAsync();
        if (maybeAssist == null) {
            result.Fail("hybrid adapter missing for the assist window");
            FinishTest(result, 0);
            return;
        }
        hybrid = maybeAssist;
        _vehicle.Selector = DriveSelector.Neutral;
        hybrid.SetBatterySoc(0.2f);
        started = await WaitEngineRunningAsync(true, 6f);
        if (!started) {
            result.Fail("engine did not start for the assist window (forced low-SOC start)");
            FinishTest(result, 0);
            return;
        }
        hybrid.SetBatterySoc(0.8f); // above the charge ceiling band -> assist, not charge
        _vehicle.Selector = DriveSelector.Drive;
        _input.Throttle = 1f;
        await StepSeconds(0.4f);

        float assistSocStart = hybrid.Soc;
        float assistSpeedStart = _vehicle.SpeedKmh;
        int assistFrames = 0;
        int assistSamples = 0;
        float assistMotorSumKw = 0f;
        float assistMotorMaxKw = 0f;
        float generatorInAssistMaxKw = 0f;
        bool assistFinite = true;
        frames = 0;
        limit = MaxFrames(2.5f);
        while (frames < limit) {
            await StepFrames(1);
            frames++;
            assistSamples++;
            if (hybrid.Mode == HybridMode.EngineAssist) {
                assistFrames++;
            }
            assistMotorSumKw += hybrid.DrivePowerKw;
            assistMotorMaxKw = Mathf.Max(assistMotorMaxKw, hybrid.DrivePowerKw);
            generatorInAssistMaxKw = Mathf.Max(generatorInAssistMaxKw, hybrid.GeneratorPowerKw);
            assistFinite &= FiniteAll();
        }
        _input.Throttle = 0f;
        float assistSocEnd = hybrid.Soc;
        float assistTime = Mathf.Max(frames * _dt, 1e-3f);
        float assistSpeedGain = _vehicle.SpeedKmh - assistSpeedStart;
        float assistAccel = assistSpeedGain / assistTime;
        float assistMotorAvgKw = assistMotorSumKw / Mathf.Max(assistSamples, 1);

        // ---- (c) hybrid consumers read the one authoritative snapshot (task-8 acceptance) ------
        // Motor + engine audio during a drive window: engine running, motor assisting (positive
        // mechanical power), so the motor frame must be Active/driving and the engine frame Running.
        _input.Throttle = 0.4f;
        await StepSeconds(0.3f);
        var audioSource = new PlayerVehicleAudioSource(
            _vehicle, new AudioEntityKey(VehicleAudioSourceKind.PlayerVehicle, 0, 2, 0));
        await StepFrames(1);
        VehicleAudioFrame audioFrame = default;
        bool audioCaptured = audioSource.TryCapture(ref audioFrame);
        EngineRunState audioEngineState = hybrid.EngineState;
        bool audioStateOk = audioCaptured
                            && audioFrame.Engine.State == MapAudioEngineState(audioEngineState);
        if (audioStateOk && audioEngineState == EngineRunState.Running) {
            audioStateOk = audioFrame.Engine.Rpm.IsAvailable
                           && Mathf.Abs(audioFrame.Engine.Rpm.Value - hybrid.EngineRpm) <= 100f;
        }
        bool motorAudioOk = audioCaptured
                            && audioFrame.Motor.State == ElectricMotorAudioState.Active
                            && audioFrame.Motor.Rpm.IsAvailable
                            && audioFrame.Motor.PowerKw.IsAvailable
                            && audioFrame.Motor.IsDriving
                            && audioFrame.Motor.PowerKw.Value > 0f;
        audioSource.Dispose();

        _input.Throttle = 0f;
        VehicleDashboardData hudAssist = _hud!.Refresh();
        string hudMismatchAssist = HybridHudMismatch(hybrid, hudAssist);
        bool hudMatchesAssist = hudMismatchAssist.Length == 0;
        _input.Brake = 0.6f;
        // The regen brake lamp is only meaningful while regen is actually being applied to the driven
        // wheels; the hybrid can legitimately report NoMechanicalPath for a few frames during a gear
        // shift (the regen path is interrupted). Sample the lamp every frame of the same 0.5 s braking
        // window and require that it follows regen on the frames where regen is realized.
        float brakeLampRegenNm = 0f;
        bool brakeLampFollowsRegen = false;
        int lampSamples = 0;
        for (int i = 0; i < MaxFrames(0.5f); i++) {
            await StepFrames(1);
            float regenNm = hybrid.RegenBrakeTorqueNm;
            if (regenNm <= 1000f) {
                continue;
            }
            lampSamples++;
            brakeLampRegenNm = regenNm;
            if (hybrid.BrakeLampActive && _vehicle.Lights.BrakeLightOn) {
                brakeLampFollowsRegen = true;
            }
        }
        VehicleDashboardData hudBraking = _hud.Refresh();
        string hudMismatchBraking = HybridHudMismatch(hybrid, hudBraking);
        bool hudMatchesBraking = hudMismatchBraking.Length == 0 && hudBraking.BrakeLightOn;
        _input.Brake = 0f;
        await StepSeconds(0.2f);
        float coastRegenKw = 0f;
        bool coastLampSeen = false;
        bool coastBrakeLampSeen = false;
        int coastFrames = 0;
        int coastLimit = MaxFrames(0.6f);
        while (coastFrames < coastLimit) {
            await StepFrames(1);
            coastFrames++;
            coastRegenKw = Mathf.Max(coastRegenKw, hybrid.RegenPowerKw);
            coastLampSeen |= _vehicle.Lights.BrakeLightOn;
            coastBrakeLampSeen |= hybrid.BrakeLampActive;
        }
        bool coastLampOff = !coastLampSeen && !coastBrakeLampSeen;

        // Telemetry: the generic vehicle telemetry sample must carry the same hybrid state.
        var telemetry = new VehicleTelemetry(_vehicle, Engine.PhysicsTicksPerSecond);
        VehicleTelemetry.VehicleSample telemetrySample = telemetry.Record();
        bool telemetryOk = telemetrySample.Electrified
                           && telemetrySample.PowertrainKind == PowertrainKind.ParallelHybrid
                           && telemetrySample.HybridMode == hybrid.Mode
                           && telemetrySample.EngineRunState == hybrid.EngineState
                           && telemetrySample.MechanicalGear == hybrid.MechanicalGear
                           && Mathf.Abs(telemetrySample.EngineTorqueNm - hybrid.EngineTorqueNm) <= 1f
                           && Mathf.Abs(telemetrySample.EnginePowerKw - hybrid.EnginePowerKw) <= 1f
                           && telemetrySample.C0Engaged == hybrid.C0Engaged
                           && Mathf.Abs(telemetrySample.C0Slip - hybrid.C0Slip) <= 1e-3f
                           && Mathf.Abs(telemetrySample.GeneratorPowerKw - hybrid.GeneratorPowerKw) <= 0.5f
                           && Mathf.Abs(telemetrySample.CrankPowerKw - hybrid.CrankPowerKw) <= 0.5f;

        result.Actual("hud_matches_assist", hudMatchesAssist);
        result.Actual("hud_mismatch_assist", hudMismatchAssist.Length == 0 ? "none" : hudMismatchAssist);
        result.Actual("hud_matches_braking", hudMatchesBraking);
        result.Actual("hud_mismatch_braking", hudMismatchBraking.Length == 0 ? "none" : hudMismatchBraking);
        result.Actual("hud_hybrid_mode", (int)hudAssist.HybridMode);
        result.Actual("hybrid_mode", (int)hybrid.Mode);
        result.Actual("hud_engine_state", (int)hudAssist.EngineRunState);
        result.Actual("hybrid_engine_state", (int)hybrid.EngineState);
        result.Actual("hud_engine_rpm", hudAssist.EngineRpm, "F1");
        result.Actual("hybrid_engine_rpm", hybrid.EngineRpm, "F1");
        result.Actual("hud_mech_gear", hudAssist.MechanicalGear);
        result.Actual("hybrid_mech_gear", hybrid.MechanicalGear);
        result.Actual("hud_soc", hudAssist.Soc, "F5");
        result.Actual("hybrid_soc", hybrid.Soc, "F5");
        result.Actual("hud_motor_rpm", hudAssist.MotorRpm, "F1");
        result.Actual("hybrid_motor_rpm", hybrid.MotorRpm, "F1");
        result.Actual("hud_drive_kw", hudAssist.DrivePowerKw, "F2");
        result.Actual("hybrid_drive_kw", hybrid.DrivePowerKw, "F2");
        result.Actual("hud_c0_engaged", hudAssist.C0Engaged);
        result.Actual("hybrid_c0_engaged", hybrid.C0Engaged);
        result.Actual("brake_lamp_from_hybrid_regen", brakeLampFollowsRegen);
        result.Actual("brake_lamp_regen_nm", brakeLampRegenNm, "F0");
        result.Actual("brake_lamp_regen_samples", lampSamples);
        result.Actual("coast_regen_kw", coastRegenKw, "F2");
        result.Actual("coast_lamp_off", coastLampOff);
        result.Actual("hybrid_audio_captured", audioCaptured);
        result.Actual("hybrid_audio_state", (int)audioFrame.Engine.State);
        result.Actual("hybrid_audio_ok", audioStateOk);
        result.Actual("hybrid_motor_audio_state", (int)audioFrame.Motor.State);
        result.Actual("hybrid_motor_audio_power_kw", audioFrame.Motor.PowerKw.OrZero, "F2");
        result.Actual("hybrid_motor_audio_ok", motorAudioOk);
        result.Actual("hybrid_telemetry_ok", telemetryOk);
        result.Actual("hybrid_telemetry_mode", (int)telemetrySample.HybridMode);
        result.Actual("hybrid_telemetry_engine_rpm", telemetrySample.EngineRpm, "F1");

        result.Actual("charge_frames", chargeFrames);
        result.Actual("charge_samples", chargeSamples);
        result.Actual("generator_max_kw", generatorMaxKw, "F2");
        result.Actual("charge_motor_avg_kw", chargeMotorAvgKw, "F2");
        result.Actual("charge_motor_max_kw", chargeMotorMaxKw, "F2");
        result.Actual("charge_soc_start", chargeSocStart, "F5");
        result.Actual("charge_soc_end", chargeSocEnd, "F5");
        result.Actual("charge_soc_delta", chargeSocEnd - chargeSocStart, "F5");
        result.Actual("charge_accel_ms2", chargeAccel, "F2");
        result.Actual("assist_frames", assistFrames);
        result.Actual("assist_samples", assistSamples);
        result.Actual("assist_motor_avg_kw", assistMotorAvgKw, "F2");
        result.Actual("assist_motor_max_kw", assistMotorMaxKw, "F2");
        result.Actual("assist_generator_max_kw", generatorInAssistMaxKw, "F2");
        result.Actual("assist_soc_start", assistSocStart, "F5");
        result.Actual("assist_soc_end", assistSocEnd, "F5");
        result.Actual("assist_accel_ms2", assistAccel, "F2");
        result.Actual("charge_finite", chargeFinite);
        result.Actual("assist_finite", assistFinite);

        if (!chargeFinite || !assistFinite) {
            result.Fail("non-finite value during the charge/assist windows");
        }
        if (chargeFrames < chargeSamples * 0.6f) {
            result.Fail($"engine did not stay in EngineDriveCharge at SOC 0.35 / pedal 0.5 "
                        + $"({chargeFrames}/{chargeSamples} frames)");
        }
        if (generatorMaxKw < H3MinGeneratorKw) {
            result.Fail($"generator power stayed at {generatorMaxKw:F2} kW during the charge window "
                        + $"(expected > {H3MinGeneratorKw:F1} kW)");
        }
        if (chargeSocEnd < chargeSocStart - H3MaxSocFallDuringCharge) {
            result.Fail($"SOC kept falling during generation ({chargeSocStart:F5} -> {chargeSocEnd:F5}): "
                        + "the generator load is not covering the demand");
        }
        if (assistFrames < assistSamples * 0.5f) {
            result.Fail($"engine did not enter EngineAssist at SOC 0.8 / full throttle "
                        + $"({assistFrames}/{assistSamples} frames)");
        }
        if (assistMotorMaxKw < H3MinAssistMotorKw
            || assistMotorMaxKw < chargeMotorAvgKw + H3MinAssistExtraKw) {
            result.Fail($"assist motor power {assistMotorMaxKw:F1} kW does not exceed the charge window "
                        + $"({chargeMotorAvgKw:F1} kW) by {H3MinAssistExtraKw:F0} kW "
                        + $"(and must be >= {H3MinAssistMotorKw:F0} kW)");
        }
        if (generatorInAssistMaxKw > H3MaxGeneratorKwInAssist) {
            result.Fail($"generator still loaded {generatorInAssistMaxKw:F2} kW in EngineAssist");
        }
        if (!(assistAccel > chargeAccel * 1.1f)) {
            result.Fail($"assist acceleration {assistAccel:F2} m/s² is not clearly above the charge "
                        + $"window {chargeAccel:F2} m/s²");
        }
        // ---- hybrid consumer consistency (HUD / lamps / audio / telemetry) ---------------------
        if (!hudMatchesAssist || !hudMatchesBraking) {
            result.Fail("the dashboard hybrid snapshot does not match the live HybridPowertrain state "
                        + "(mode/engine state/rpm/mech gear/C0/SOC/powers/limits)");
        }
        if (!brakeLampFollowsRegen) {
            result.Fail($"brake lamps did not follow the hybrid regen braking "
                        + $"(realized regen {brakeLampRegenNm:F0} Nm over {lampSamples} sampled frames, "
                        + $"BrakeLampActive={hybrid.BrakeLampActive}, "
                        + $"Lights.BrakeLightOn={_vehicle.Lights.BrakeLightOn})");
        }
        if (coastRegenKw < 1f) {
            result.Fail($"coasting hybrid regen was only {coastRegenKw:F2} kW; the coasting-lamp policy "
                        + "could not be evaluated");
        }
        if (!coastLampOff) {
            result.Fail($"brake lamps came on while merely coasting on the hybrid "
                        + $"(regen {coastRegenKw:F1} kW, BrakeLampActive={hybrid.BrakeLampActive})");
        }
        if (!audioCaptured) {
            result.Fail("the hybrid audio source did not capture a physics-step frame");
        }
        if (!audioStateOk) {
            result.Fail($"hybrid audio engine state does not match the adapter "
                        + $"(frame={audioFrame.Engine.State}, adapter={audioEngineState}, "
                        + $"rpm available={audioFrame.Engine.Rpm.IsAvailable})");
        }
        if (!motorAudioOk) {
            result.Fail("hybrid motor audio frame is not Active/driving with authoritative power "
                        + $"(state={audioFrame.Motor.State}, "
                        + $"power={audioFrame.Motor.PowerKw.OrZero:F1} kW)");
        }
        if (!telemetryOk) {
            result.Fail("VehicleTelemetry hybrid sample does not match the live adapter state");
        }

        FinishTest(result, frames);
    }

    // ---- H4: AMT shift torque interrupt ---------------------------------------------------------

    private async Task RunH4Async() {
        CaseResult result = Begin(104, "amt-shift-torque-interrupt");

        HybridPowertrain? maybeHybrid = await ResetHybridAsync();
        if (maybeHybrid == null) {
            result.Fail("hybrid adapter missing");
            FinishTest(result, 0);
            return;
        }
        HybridPowertrain hybrid = maybeHybrid;
        HybridDefinition def = hybrid.Definition;

        _vehicle.Selector = DriveSelector.Neutral;
        hybrid.SetBatterySoc(0.2f);
        bool started = await WaitEngineRunningAsync(true, 6f);
        if (!started) {
            result.Fail("engine did not start for the AMT shift case");
            FinishTest(result, 0);
            return;
        }
        hybrid.SetBatterySoc(0.5f); // mid SOC: stays running, no charge/stop interference
        _vehicle.Selector = DriveSelector.Drive;
        _input.Throttle = 1f;

        int gearBefore = hybrid.MechanicalGear;
        bool shiftSeen = false;
        float shiftStarted = -1f;
        int shiftFrames = 0;
        float shiftMaxDriveKw = 0f;
        float shiftMaxWheelTorqueNm = 0f;
        float shiftEntrySpeedKmh = 0f;
        float shiftDuration = 0f;
        bool resumed = false;
        float resumePowerMax = 0f;
        float maxJerk = 0f;
        bool finite = true;
        int frames = 0;
        int limit = MaxFrames(H4ShiftTimeoutSeconds);
        while (frames < limit) {
            float accelBefore = _vehicle.LongitudinalAcceleration;
            await StepFrames(1);
            frames++;
            if (!shiftSeen && hybrid.Mode == HybridMode.AmtShift) {
                shiftSeen = true;
                shiftStarted = _simTime;
                shiftEntrySpeedKmh = _vehicle.SpeedKmh;
                gearBefore = hybrid.MechanicalGear;
            }
            if (shiftSeen && hybrid.Mode == HybridMode.AmtShift) {
                shiftFrames++;
                shiftMaxDriveKw = Mathf.Max(shiftMaxDriveKw, Mathf.Abs(hybrid.DrivePowerKw));
                shiftMaxWheelTorqueNm = Mathf.Max(shiftMaxWheelTorqueNm, SumAbsWheelMotorTorqueNm());
            } else if (shiftSeen) {
                shiftDuration = _simTime - shiftStarted;
                // Torque must come back after the interrupt window.
                int resumeFrames = 0;
                int resumeLimit = MaxFrames(H4ResumeSeconds);
                while (resumeFrames < resumeLimit) {
                    await StepFrames(1);
                    resumeFrames++;
                    resumePowerMax = Mathf.Max(resumePowerMax, hybrid.DrivePowerKw);
                }
                resumed = resumePowerMax >= H4PostShiftPowerKw;
                break;
            }
            if (_dt > 1e-6f && frames > 1) {
                maxJerk = Mathf.Max(maxJerk, Mathf.Abs(_vehicle.LongitudinalAcceleration - accelBefore) / _dt);
            }
            finite &= FiniteAll();
        }
        _input.Throttle = 0f;
        int gearAfter = hybrid.MechanicalGear;
        HybridMode finalMode = hybrid.Mode;

        result.Actual("shift_seen", shiftSeen);
        result.Actual("shift_entry_speed_kmh", shiftEntrySpeedKmh, "F2");
        result.Actual("shift_frames", shiftFrames);
        result.Actual("shift_duration_s", shiftDuration, "F2");
        result.Actual("shift_max_drive_kw", shiftMaxDriveKw, "F2");
        result.Actual("shift_max_wheel_torque_nm", shiftMaxWheelTorqueNm, "F1");
        result.Actual("gear_before", gearBefore);
        result.Actual("gear_after", gearAfter);
        result.Actual("resumed", resumed);
        result.Actual("resume_power_kw", resumePowerMax, "F2");
        result.Actual("amt_shift_seconds", def.AmtShiftSeconds, "F2");
        result.Actual("final_mode", finalMode.ToString());
        result.Actual("max_jerk_ms3", maxJerk, "F1");
        result.Actual("finite", finite);

        if (!finite) {
            result.Fail("non-finite value during the AMT shift case");
        }
        if (!shiftSeen) {
            result.Fail($"no AMT shift occurred within {H4ShiftTimeoutSeconds:F0} s of full-throttle "
                        + $"acceleration (mode={finalMode}, gear={hybrid.MechanicalGear}, "
                        + $"speed={_vehicle.SpeedKmh:F1} km/h)");
        }
        if (shiftMaxDriveKw > H4MaxShiftDriveKw) {
            result.Fail($"drive power {shiftMaxDriveKw:F2} kW was not interrupted during AmtShift "
                        + $"(expected <= {H4MaxShiftDriveKw:F0} kW)");
        }
        if (shiftMaxWheelTorqueNm > H2MaxZeroDriveNm) {
            result.Fail($"wheel drive torque {shiftMaxWheelTorqueNm:F1} Nm during AmtShift "
                        + $"(expected <= {H2MaxZeroDriveNm:F0} Nm torque interrupt)");
        }
        if (shiftDuration > def.AmtShiftSeconds + 0.3f) {
            result.Fail($"AMT interrupt lasted {shiftDuration:F2} s, beyond the profile's "
                        + $"{def.AmtShiftSeconds:F2} s + 0.3 s");
        }
        if (!resumed) {
            result.Fail($"drive torque did not resume after the shift (peak {resumePowerMax:F1} kW "
                        + $"in {H4ResumeSeconds:F1} s)");
        }
        if (gearAfter <= gearBefore) {
            result.Fail($"mechanical gear did not advance across the shift ({gearBefore} -> {gearAfter})");
        }
        if (maxJerk > H4MaxJerk) {
            result.Fail($"shift torque interrupt produced {maxJerk:F0} m/s³ jerk > {H4MaxJerk:F0}");
        }

        FinishTest(result, frames);
    }

    // ---- H5: SOC hysteresis, no engine start/stop chatter ---------------------------------------

    private async Task RunH5Async() {
        CaseResult result = Begin(105, "soc-hysteresis-no-chatter");

        HybridPowertrain? maybeHybrid = await ResetHybridAsync();
        if (maybeHybrid == null) {
            result.Fail("hybrid adapter missing");
            FinishTest(result, 0);
            return;
        }
        HybridPowertrain hybrid = maybeHybrid;
        HybridDefinition def = hybrid.Definition;
        float minRun = Mathf.Max(def.MinEngineRunSeconds, 0f);
        float minOff = Mathf.Max(def.MinEngineOffSeconds, 0f);
        float window = Mathf.Max(H5MinWindowSeconds, minRun + minOff + 15f);
        int maxTransitions = Mathf.Clamp(
            Mathf.CeilToInt(window / Mathf.Max(minRun + minOff, 1f)) + 2, 3, H5MaxTransitionsAbsolute);

        _vehicle.Selector = DriveSelector.Neutral;
        _input.Throttle = 0f;
        _input.Brake = 0f;
        hybrid.SetBatterySoc(0.2f);
        bool started = await WaitEngineRunningAsync(true, 8f);
        bool finite = started;
        float t0 = _simTime;
        int transitions = 0;
        float lastTransition = t0;
        float minDwellObserved = float.MaxValue;
        bool timerViolation = false;
        bool stopSeen = false;
        bool restartSeen = false;

        while (_simTime - t0 < window) {
            if (stopSeen && restartSeen && _simTime - t0 >= H5MinWindowSeconds) {
                break;
            }
            if (hybrid.EngineRunning) {
                // Above the stop threshold with low demand: the supervisor may stop after MinEngineRun.
                hybrid.SetBatterySoc(0.75f);
                _input.Throttle = 0f;
                _input.Brake = 0f;
                bool stopped = await WaitUntilAsync(() => !hybrid.EngineRunning, MaxFrames(minRun + 8f));
                if (!stopped) {
                    break;
                }
                float dwell = _simTime - lastTransition;
                if (dwell < minRun * H5TimerTolerance) {
                    timerViolation = true;
                }
                minDwellObserved = Mathf.Min(minDwellObserved, dwell);
                transitions++;
                lastTransition = _simTime;
                stopSeen = true;
            } else {
                // Below the start threshold with a load request: restart gated by MinEngineOff.
                hybrid.SetBatterySoc(0.5f);
                _input.Throttle = 0.9f;
                bool restarted = await WaitUntilAsync(() => hybrid.EngineRunning, MaxFrames(minOff + 8f));
                _input.Throttle = 0f;
                if (!restarted) {
                    break;
                }
                float dwell = _simTime - lastTransition;
                if (dwell < minOff * H5TimerTolerance) {
                    timerViolation = true;
                }
                minDwellObserved = Mathf.Min(minDwellObserved, dwell);
                transitions++;
                lastTransition = _simTime;
                restartSeen = true;
            }
            finite &= FiniteAll();
            if (transitions >= maxTransitions) {
                break;
            }
        }
        // Always observe at least the required 30 s window (idle in neutral afterwards).
        float elapsed = _simTime - t0;
        if (elapsed < H5MinWindowSeconds) {
            await StepSeconds(H5MinWindowSeconds - elapsed);
        }
        _input.Throttle = 0f;

        result.Actual("window_s", Mathf.Max(elapsed, H5MinWindowSeconds), "F1");
        result.Actual("transitions", transitions);
        result.Actual("max_transitions", maxTransitions);
        result.Actual("stop_seen", stopSeen);
        result.Actual("restart_seen", restartSeen);
        result.Actual("min_dwell_s", minDwellObserved == float.MaxValue ? 0f : minDwellObserved, "F2");
        result.Actual("min_engine_run_s", minRun, "F1");
        result.Actual("min_engine_off_s", minOff, "F1");
        result.Actual("timer_violation", timerViolation);
        result.Actual("finite", finite);

        if (!started) {
            result.Fail("engine did not start (forced low-SOC start) before the hysteresis window");
        }
        if (!finite) {
            result.Fail("non-finite value during the hysteresis window");
        }
        if (!stopSeen || !restartSeen) {
            result.Fail($"hysteresis not exercised: stop={stopSeen}, restart={restartSeen} "
                        + $"(window {window:F0} s, minRun {minRun:F1} s, minOff {minOff:F1} s)");
        }
        if (transitions < H5MinTransitions) {
            result.Fail($"only {transitions} engine start/stop transitions observed");
        }
        if (transitions > maxTransitions) {
            result.Fail($"{transitions} engine start/stop transitions > {maxTransitions} (chatter)");
        }
        if (timerViolation) {
            result.Fail($"an engine start/stop happened before the profile's minimum run/off timer "
                        + $"(min dwell {minDwellObserved:F2} s; minRun {minRun:F1} s, minOff {minOff:F1} s)");
        }

        FinishTest(result, 0);
    }

    // ---- H6: C0 / Kgear mechanical-path semantics ----------------------------------------------

    private async Task RunH6Async() {
        CaseResult result = Begin(106, "c0-kgear-mechanical-path-semantics");

        HybridPowertrain? maybeHybrid = await ResetHybridAsync(soc: 0.8f);
        if (maybeHybrid == null) {
            result.Fail("hybrid adapter missing");
            FinishTest(result, 0);
            return;
        }
        HybridPowertrain hybrid = maybeHybrid;
        HybridDefinition def = hybrid.Definition;

        _vehicle.Selector = DriveSelector.Neutral;
        await StepSeconds(0.5f);
        bool engineOffAtStart = !hybrid.EngineRunning;

        // ---- (a) Kgear engaged (gear 1), engine off: EV drive with C0 open --------------------
        hybrid.SetMechanicalGear(1);
        _vehicle.Selector = DriveSelector.Drive;
        // 0.30 pedal: below the supervisor's 0.35 moving / 0.75 load start triggers, so the engine
        // stays off and C0 open while the motor drives the wheels (the point of the case).
        _input.Throttle = H6EvThrottle;
        int launchFrames = 0;
        float evDriveMaxKw = 0f;
        float engineRpmMax = 0f;
        bool c0EngagedSeen = false;
        bool evFinite = true;
        bool engineOffDuringEv = true;
        float speedBeforeNeutral = 0f;
        int frames = 0;
        int limit = MaxFrames(1.5f);
        while (frames < limit) {
            await StepFrames(1);
            frames++;
            if (hybrid.Mode == HybridMode.ElectricLaunch) {
                launchFrames++;
            }
            engineOffDuringEv &= !hybrid.EngineRunning;
            evDriveMaxKw = Mathf.Max(evDriveMaxKw, hybrid.DrivePowerKw);
            engineRpmMax = Mathf.Max(engineRpmMax, hybrid.EngineRpm);
            c0EngagedSeen |= hybrid.C0Engaged;
            evFinite &= FiniteAll();
        }
        speedBeforeNeutral = _vehicle.SpeedKmh;
        // Audio: with the engine off the hybrid audio frame must report Off with no fabricated idle.
        var evAudio = new PlayerVehicleAudioSource(
            _vehicle, new AudioEntityKey(VehicleAudioSourceKind.PlayerVehicle, 0, 3, 0));
        await StepFrames(1);
        VehicleAudioFrame evAudioFrame = default;
        bool evAudioCaptured = evAudio.TryCapture(ref evAudioFrame);
        bool evAudioOk = evAudioCaptured
                         && hybrid.EngineState == EngineRunState.Off
                         && evAudioFrame.Engine.State == EngineOperatingState.Off
                         && evAudioFrame.Engine.Rpm.Value <= 0.1f;
        evAudio.Dispose();

        // ---- (b) Kgear neutral: no drive and no regen at the wheels, motor may spin ------------
        hybrid.SetMechanicalGear(0);
        _input.Throttle = 0f;
        _input.Brake = 0.5f;
        float maxWheelDriveTorqueNm = 0f;
        float maxWheelRegenTorqueNm = 0f;
        float maxDrivePowerKw = 0f;
        float maxRegenPowerKw = 0f;
        float motorRpmMax = 0f;
        bool neutralFinite = true;
        frames = 0;
        limit = MaxFrames(0.8f);
        while (frames < limit) {
            await StepFrames(1);
            frames++;
            maxWheelDriveTorqueNm = Mathf.Max(maxWheelDriveTorqueNm, SumAbsWheelMotorTorqueNm());
            maxWheelRegenTorqueNm = Mathf.Max(maxWheelRegenTorqueNm, SumWheelRegenTorqueNm());
            maxDrivePowerKw = Mathf.Max(maxDrivePowerKw, hybrid.DrivePowerKw);
            maxRegenPowerKw = Mathf.Max(maxRegenPowerKw, hybrid.RegenPowerKw);
            motorRpmMax = Mathf.Max(motorRpmMax, Mathf.Abs(hybrid.MotorRpm));
            neutralFinite &= FiniteAll();
        }

        // ---- (c) mechanical path restored: drive returns ---------------------------------------
        hybrid.SetMechanicalGear(1);
        _input.Brake = 0f;
        _vehicle.Selector = DriveSelector.Drive;
        _input.Throttle = H6EvThrottle;
        float restoreSpeedStartKmh = _vehicle.SpeedKmh;
        float restoredDriveMaxKw = 0f;
        bool restoreFinite = true;
        frames = 0;
        limit = MaxFrames(1.5f);
        while (frames < limit) {
            await StepFrames(1);
            frames++;
            restoredDriveMaxKw = Mathf.Max(restoredDriveMaxKw, hybrid.DrivePowerKw);
            restoreFinite &= FiniteAll();
        }
        _input.Throttle = 0f;
        float restoreSpeedGainKmh = _vehicle.SpeedKmh - restoreSpeedStartKmh;

        result.Actual("engine_off_at_start", engineOffAtStart);
        result.Actual("launch_frames", launchFrames);
        result.Actual("engine_off_during_ev", engineOffDuringEv);
        result.Actual("ev_throttle", H6EvThrottle, "F2");
        result.Actual("ev_drive_max_kw", evDriveMaxKw, "F2");
        result.Actual("engine_rpm_max", engineRpmMax, "F1");
        result.Actual("c0_engaged_seen", c0EngagedSeen);
        result.Actual("ev_audio_captured", evAudioCaptured);
        result.Actual("ev_audio_ok", evAudioOk);
        result.Actual("speed_before_neutral_kmh", speedBeforeNeutral, "F2");
        result.Actual("neutral_wheel_drive_torque_nm", maxWheelDriveTorqueNm, "F1");
        result.Actual("neutral_wheel_regen_torque_nm", maxWheelRegenTorqueNm, "F2");
        result.Actual("neutral_drive_kw", maxDrivePowerKw, "F2");
        result.Actual("neutral_regen_kw", maxRegenPowerKw, "F2");
        result.Actual("neutral_motor_rpm", motorRpmMax, "F0");
        result.Actual("restored_drive_kw", restoredDriveMaxKw, "F2");
        result.Actual("restored_speed_gain_kmh", restoreSpeedGainKmh, "F2");
        result.Actual("ev_finite", evFinite);
        result.Actual("neutral_finite", neutralFinite);
        result.Actual("restore_finite", restoreFinite);

        if (!evFinite || !neutralFinite || !restoreFinite) {
            result.Fail("non-finite value during the C0/Kgear case");
        }
        if (!engineOffAtStart) {
            result.Fail("the engine was already running at high SOC/low load; the EV launch could not "
                        + "be exercised with C0 open");
        }
        if (launchFrames < 20) {
            result.Fail($"EV launch with C0 open was too short ({launchFrames} frames in ElectricLaunch)");
        }
        if (!engineOffDuringEv) {
            result.Fail("the engine started during the C0-open EV drive (operating point above the "
                        + "supervisor's load/start trigger)");
        }
        if (!evAudioOk) {
            result.Fail($"hybrid audio frame is not Off/0 rpm with the engine off "
                        + $"(captured={evAudioCaptured}, state={evAudioFrame.Engine.State}, "
                        + $"rpm={evAudioFrame.Engine.Rpm.Value:F0}, engine={hybrid.EngineState})");
        }
        if (evDriveMaxKw < H6MinEvDriveKw) {
            result.Fail($"EV drive power only {evDriveMaxKw:F1} kW with Kgear engaged");
        }
        if (engineRpmMax > 5f) {
            result.Fail($"engine turned {engineRpmMax:F0} rpm during the C0-open EV launch (expected 0)");
        }
        if (c0EngagedSeen) {
            result.Fail("C0 reported engaged during the engine-off EV launch");
        }
        if (maxWheelDriveTorqueNm > H6MaxZeroDriveNm) {
            result.Fail($"wheel drive torque {maxWheelDriveTorqueNm:F1} Nm with Kgear neutral "
                        + $"(expected <= {H6MaxZeroDriveNm:F0} Nm)");
        }
        if (maxWheelRegenTorqueNm > H6MaxZeroRegenNm) {
            result.Fail($"wheel regen torque {maxWheelRegenTorqueNm:F2} Nm with Kgear neutral "
                        + $"(expected <= {H6MaxZeroRegenNm:F1} Nm)");
        }
        if (maxDrivePowerKw > H6MaxZeroPowerKw || maxRegenPowerKw > H6MaxZeroPowerKw) {
            result.Fail($"motor power with Kgear neutral: drive {maxDrivePowerKw:F2} kW / regen "
                        + $"{maxRegenPowerKw:F2} kW (expected no wheel path)");
        }
        if (restoredDriveMaxKw < H6RestoreDriveKw || restoreSpeedGainKmh < 1f) {
            result.Fail($"mechanical path did not restore drive (peak {restoredDriveMaxKw:F1} kW, "
                        + $"speed gain {restoreSpeedGainKmh:F2} km/h)");
        }

        FinishTest(result, frames);
    }

    // =============================================================================================
    // Shared measurement helpers
    // =============================================================================================

    private async Task<bool> AccelerateToAsync(float targetKmh, float timeoutSeconds) {
        _input.Throttle = 1f;
        _input.Brake = 0f;
        _input.Steer = 0f;
        _input.Handbrake = 0f;
        int frames = 0;
        int limit = MaxFrames(timeoutSeconds);
        while (frames < limit) {
            await StepFrames(1);
            frames++;
            if (_vehicle.SpeedKmh >= targetKmh) {
                return true;
            }
        }
        return _vehicle.SpeedKmh >= targetKmh;
    }

    private async Task<bool> BrakeToStopAsync(float brakePedal = 1f, float timeoutSeconds = 20f) {
        _input.Throttle = 0f;
        _input.Brake = brakePedal;
        bool stopped = await WaitUntilAsync(() => _vehicle.SpeedKmh < 0.5f, MaxFrames(timeoutSeconds));
        _input.Brake = 0f;
        return stopped;
    }

    private async Task<bool> WaitUntilAsync(Func<bool> condition, int maxFrames) {
        for (int i = 0; i < maxFrames; i++) {
            await StepFrames(1);
            if (condition()) {
                return true;
            }
        }
        return condition();
    }

    private async Task<float> AverageAuxAsync(float seconds) {
        int frames = MaxFrames(seconds);
        float sum = 0f;
        for (int i = 0; i < frames; i++) {
            await StepFrames(1);
            sum += _vehicle.Electric?.AuxPowerKw ?? 0f;
        }
        return sum / Mathf.Max(frames, 1);
    }

    private void SetWheelFriction(FrictionPreset preset) {
        foreach (WheelController wheel in _vehicle.GetWheels()) {
            wheel.SetFrictionPreset(preset);
        }
    }

    private float Soc() => _vehicle.Electric?.Soc ?? float.NaN;
    private float EnergyKwh() => _vehicle.Electric?.EnergyKwh ?? float.NaN;

    private float SumWheelBrakeTorque() {
        float sum = 0f;
        foreach (WheelController wheel in _vehicle.GetWheels()) {
            sum += wheel.BrakeTorque;
        }
        return sum;
    }

    private static float FlatDistance(Vector3 a, Vector3 b) {
        return new Vector2(a.X - b.X, a.Z - b.Z).Length();
    }

    private bool FiniteAll() {
        if (!IsFinite(_vehicle.GlobalPosition) || !IsFinite(_vehicle.LinearVelocity)
            || !IsFinite(_vehicle.AngularVelocity) || !IsFinite(_vehicle.SpeedKmh)
            || !IsFinite(_vehicle.ForwardSpeed) || !IsFinite(_vehicle.LongitudinalAcceleration)
            || !IsFinite(_vehicle.YawRate)) {
            return false;
        }
        ElectricPowertrain? ev = _vehicle.Electric;
        HybridPowertrain? hybrid = _vehicle.Hybrid;
        if (ev == null && hybrid == null) {
            return false;
        }
        if (ev != null) {
            if (!IsFinite(ev.Soc) || !IsFinite(ev.EnergyKwh) || !IsFinite(ev.MotorRpm)
                || !IsFinite(ev.MotorTorqueNm) || !IsFinite(ev.DrivePowerKw) || !IsFinite(ev.RegenPowerKw)
                || !IsFinite(ev.AuxPowerKw) || !IsFinite(ev.AvailableDrivePowerKw)
                || !IsFinite(ev.RegenBrakeTorqueNm) || !IsFinite(ev.RangeKmEstimate)) {
                return false;
            }
        }
        if (hybrid != null) {
            // Hybrid-specific live state must stay finite too (an engine/C0 model that divides by zero
            // or leaks a NaN must fail the case, not silently pass the comparison assertions).
            if (!IsFinite(hybrid.Soc) || !IsFinite(hybrid.EnergyKwh) || !IsFinite(hybrid.MotorRpm)
                || !IsFinite(hybrid.MotorTorqueNm) || !IsFinite(hybrid.DrivePowerKw)
                || !IsFinite(hybrid.RegenPowerKw) || !IsFinite(hybrid.AuxPowerKw)
                || !IsFinite(hybrid.AvailableDrivePowerKw) || !IsFinite(hybrid.RegenBrakeTorqueNm)
                || !IsFinite(hybrid.EngineRpm) || !IsFinite(hybrid.EngineTorqueNm)
                || !IsFinite(hybrid.EnginePowerKw) || !IsFinite(hybrid.C0Slip)
                || !IsFinite(hybrid.GeneratorPowerKw) || !IsFinite(hybrid.CrankPowerKw)
                || !IsFinite(hybrid.RangeKmEstimate)) {
                return false;
            }
        }
        PowertrainStepResult? snap = ev?.Snapshot ?? hybrid?.Snapshot;
        if (snap != null) {
            if (!IsFinite(snap.BatterySoc) || !IsFinite(snap.TerminalPowerKw)
                || !IsFinite(snap.BatteryStorePowerKw) || !IsFinite(snap.MotorMechanicalPowerKw)
                || !IsFinite(snap.RegenBrakeWorkKwh) || !IsFinite(snap.EnergyResidualKwh)
                || !IsFinite(snap.MotorTorqueNm) || !IsFinite(snap.MotorRpm)
                || !IsFinite(snap.GeneratorPowerKw) || !IsFinite(snap.CrankPowerKw)) {
                return false;
            }
        }
        foreach (WheelController wheel in _vehicle.GetWheels()) {
            if (!IsFinite(wheel.Load) || !IsFinite(wheel.AngularVelocity) || !IsFinite(wheel.ForwardSlip)
                || !IsFinite(wheel.SlipRatio) || !IsFinite(wheel.BrakeTorque) || !IsFinite(wheel.RegenTorque)) {
                return false;
            }
        }
        return true;
    }

    private static bool IsFinite(float value) => float.IsFinite(value);

    private static bool IsFinite(Vector3 value) {
        return float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);
    }

    /// <summary>Compressor/accessory profile values snapshot for the E6/E7 evidence lines.</summary>
    private readonly struct AirCompressorFacts {
        public readonly float OnBar;
        public readonly float OffBar;
        public readonly float DeclaredKw;

        private AirCompressorFacts(float onBar, float offBar, float declaredKw) {
            OnBar = onBar;
            OffBar = offBar;
            DeclaredKw = declaredKw;
        }

        public static AirCompressorFacts From(VehicleController vehicle) {
            AccessoryDefinition accessories = vehicle.Electric?.Definition.Accessories ?? new AccessoryDefinition();
            return new AirCompressorFacts(accessories.CompressorOnPressureBar,
                accessories.CompressorOffPressureBar, accessories.AirCompressorKw);
        }
    }

    // =============================================================================================
    // Result bookkeeping / reporting
    // =============================================================================================

    private sealed class CaseResult {
        public int Index;
        public string Id = string.Empty;
        public string Name = string.Empty;
        public bool Passed = true;
        public int Frames;
        public int StartSample;
        public float Duration;
        public float StartTime;
        public readonly List<KeyValuePair<string, string>> Actuals = new();
        public readonly List<string> Failures = new();

        public void Actual(string key, string value) => Actuals.Add(new KeyValuePair<string, string>(key, value));
        public void Actual(string key, float value, string format = "F3") =>
            Actual(key, value.ToString(format, CultureInfo.InvariantCulture));
        public void Actual(string key, int value) => Actual(key, value.ToString(CultureInfo.InvariantCulture));
        public void Actual(string key, bool value) => Actual(key, value ? "true" : "false");

        public void Fail(string reason) {
            Passed = false;
            Failures.Add(reason);
        }
    }

    private sealed class EvSample {
        public int Test;
        public float Time;
        public float SpeedKmh;
        public float ForwardSpeed;
        public float Throttle;
        public float Brake;
        public int Selector;
        public float Soc;
        public float EnergyKwh;
        public int HvState;
        public bool Ready;
        public bool Charging;
        public float MotorRpm;
        public float MotorTorqueNm;
        public float DrivePowerKw;
        public float RegenPowerKw;
        public float AuxPowerKw;
        public float CompressorPowerKw;
        public float TerminalPowerKw;
        public float RegenBrakeTorqueNm;
        public bool BrakeLamp;
        public bool AbsActive;
        public bool CompressorRunning;
        public int GroundedWheels;
        // ---- P2 hybrid live state (defaults on the BEV) ----
        public int HybridMode;
        public int EngineState;
        public float EngineRpm;
        public bool EngineRunning;
        public bool C0Engaged;
        public float C0Slip;
        public float GeneratorPowerKw;
        public float CrankPowerKw;
        public int MechanicalGear;
    }

    private CaseResult Begin(int index, string name) {
        var result = new CaseResult {
            Index = index,
            // P2 hybrid cases use indices 101..106 so their sample tags stay distinct from E1..E9.
            Id = index >= 100 ? $"H{index - 100}" : $"E{index}",
            Name = name,
            StartTime = _simTime,
            StartSample = _samples.Count,
        };
        _results.Add(result);
        return result;
    }

    private void FinishTest(CaseResult result, int measuredFrames) {
        // Frames/sim time are attributed from the sampled window of this case only; the argument is
        // kept for readability at the call sites (some cases step outside the sampling loop).
        int sampled = Mathf.Max(_samples.Count - result.StartSample, 0);
        result.Frames = sampled > 0 ? sampled : Mathf.Max(measuredFrames, 0);
        result.Duration = _simTime - result.StartTime;
        string actual = string.Join(" ", result.Actuals.Select(kv => $"{kv.Key}={kv.Value}"));
        GD.Print($"[{result.Id}] {result.Name} actual={actual} {(result.Passed ? "PASS" : "FAIL")}");
        if (!result.Passed) {
            foreach (string failure in result.Failures) {
                GD.PrintErr($"[{result.Id}] FAIL: {failure}");
            }
        }
    }

    private void RecordSuiteFailure(string message) {
        var result = _results.Count > 0 && _results[^1].Id == "SUITE"
            ? _results[^1]
            : null;
        if (result == null) {
            result = Begin(0, "suite");
            result.Id = "SUITE";
        }
        result.Fail(message);
        GD.PrintErr($"[SUITE] {message}");
    }

    private void FinishRun() {
        int passed = _results.Count(result => result.Passed);
        int total = _results.Count;
        GD.Print("--------------------------------------------------");
        GD.Print($"ElectrifiedPowertrainTest: {passed}/{total} cases passed "
                 + $"({_samples.Count} EV samples, {_simTime:F1} s simulated)");
        foreach (CaseResult result in _results) {
            GD.Print($"  [{result.Id}] {result.Name}: {(result.Passed ? "PASS" : "FAIL")} "
                     + $"({result.Duration:F2} s)");
        }
        foreach (CaseResult result in _results.Where(r => !r.Passed)) {
            foreach (string failure in result.Failures) {
                GD.PrintErr($"  FAILED [{result.Id}] {failure}");
            }
        }

        WriteElectricReports();

        bool allPassed = total > 0 && passed == total;
        GD.Print(allPassed ? "ElectrifiedPowertrainTest PASS" : "ElectrifiedPowertrainTest FAIL");
        Finish(allPassed ? 0 : 1);
    }

    private void Finish(int exitCode) {
        if (_finished) {
            return;
        }
        _finished = true;
        // Quitting while native Godot.Collections finalizers are still pending can crash the process
        // on shutdown and corrupt the exit code, so force a GC first (as in the other dev scenes).
        System.GC.Collect();
        System.GC.WaitForPendingFinalizers();
        GetTree().Quit(exitCode);
    }

    // ---- env switches -------------------------------------------------------------------------

    private bool Wanted(string id) => _onlyTests == null || _onlyTests.Contains(id);

    /// <summary>
    /// Optional subset selection via <c>BUSDRIVER_ELECTRIC_TESTS</c>. Accepts BEV ids
    /// (<c>E1..E14</c>, or a bare <c>1..13</c> meaning E#), P2 hybrid ids (<c>H1..H6</c>) and mixed
    /// lists such as <c>E1,H3</c>. <c>ALL</c>/<c>*</c>/unset runs everything.
    /// </summary>
    private static HashSet<string>? ParseTestFilter() {
        string? raw = System.Environment.GetEnvironmentVariable("BUSDRIVER_ELECTRIC_TESTS");
        if (string.IsNullOrWhiteSpace(raw)) {
            return null;
        }
        var selected = new HashSet<string>(StringComparer.Ordinal);
        foreach (string part in raw.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries)) {
            string token = part.Trim().ToUpperInvariant();
            if (token is "ALL" or "*") {
                return null;
            }
            if (token.Length >= 2 && token[0] is 'E' or 'H'
                && int.TryParse(token[1..], out int number)) {
                if (token[0] == 'E' && number >= 1 && number <= 13) {
                    selected.Add($"E{number}");
                } else if (token[0] == 'H' && number >= 1 && number <= 6) {
                    selected.Add($"H{number}");
                }
            } else if (int.TryParse(token, out int bevNumber) && bevNumber >= 1 && bevNumber <= 13) {
                selected.Add($"E{bevNumber}");
            }
        }
        return selected.Count > 0 ? selected : null;
    }

    /// <summary>Formats the subset in natural category+number order (E1..E11, then H1..H6).</summary>
    private static string FormatSelectedTests(HashSet<string> ids) {
        return string.Join(",", ids
            .OrderBy(id => id[0] == 'E' ? 0 : 1)
            .ThenBy(id => int.Parse(id[1..])));
    }

    private static bool ReadBoolEnv(string name) {
        string? raw = System.Environment.GetEnvironmentVariable(name);
        return raw == "1" || string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase);
    }

    // ---- optional JSON / CSV dumps ------------------------------------------------------------

    /// <summary>
    /// Writes the per-frame EV samples and per-case measurements when
    /// <c>BUSDRIVER_ELECTRIC_JSON</c> / <c>BUSDRIVER_ELECTRIC_CSV</c> are set. Export failures are
    /// reported but never change the test verdict (same policy as the dynamics telemetry).
    /// </summary>
    private void WriteElectricReports() {
        string? jsonPath = System.Environment.GetEnvironmentVariable("BUSDRIVER_ELECTRIC_JSON");
        if (!string.IsNullOrWhiteSpace(jsonPath)) {
            try {
                WriteJson(jsonPath);
            } catch (Exception e) {
                GD.PrintErr($"ElectrifiedPowertrainTest: JSON export to '{jsonPath}' failed: {e.Message}");
            }
        }

        string? csvPath = System.Environment.GetEnvironmentVariable("BUSDRIVER_ELECTRIC_CSV");
        if (!string.IsNullOrWhiteSpace(csvPath)) {
            try {
                WriteCsv(csvPath);
            } catch (Exception e) {
                GD.PrintErr($"ElectrifiedPowertrainTest: CSV export to '{csvPath}' failed: {e.Message}");
            }
        }
    }

    private void WriteJson(string rawPath) {
        string path = System.IO.Path.GetFullPath(rawPath);
        string? directory = System.IO.Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory)) {
            Directory.CreateDirectory(directory);
        }

        using FileStream stream = File.Create(path);
        using var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = false });
        writer.WriteStartObject();
        writer.WriteString("scene", "ElectrifiedPowertrainTest");
        writer.WriteString("generatedAt", DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture));
        writer.WriteNumber("physicsTicksPerSecond", Engine.PhysicsTicksPerSecond);
        writer.WriteString("preset", _vehicle.Preset.DisplayName);
        writer.WriteNumber("massKg", _vehicle.Preset.Mass);
        writer.WriteBoolean("passed", _results.Count > 0 && _results.All(r => r.Passed));
        writer.WriteNumber("sampleCount", _samples.Count);
        writer.WriteNumber("simulatedSeconds", _simTime);

        writer.WriteStartArray("cases");
        foreach (CaseResult result in _results) {
            writer.WriteStartObject();
            writer.WriteString("id", result.Id);
            writer.WriteString("name", result.Name);
            writer.WriteBoolean("passed", result.Passed);
            writer.WriteNumber("frames", result.Frames);
            writer.WriteNumber("durationSeconds", result.Duration);
            writer.WriteStartObject("metrics");
            foreach (KeyValuePair<string, string> actual in result.Actuals) {
                writer.WriteString(actual.Key, actual.Value);
            }
            writer.WriteEndObject();
            writer.WriteStartArray("failures");
            foreach (string failure in result.Failures) {
                writer.WriteStringValue(failure);
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        writer.WriteEndArray();

        writer.WriteStartArray("samples");
        foreach (EvSample sample in _samples) {
            writer.WriteStartObject();
            writer.WriteNumber("test", sample.Test);
            WriteNumber(writer, "t", sample.Time);
            WriteNumber(writer, "speedKmh", sample.SpeedKmh);
            WriteNumber(writer, "forwardSpeedMs", sample.ForwardSpeed);
            WriteNumber(writer, "throttle", sample.Throttle);
            WriteNumber(writer, "brake", sample.Brake);
            writer.WriteNumber("selector", sample.Selector);
            WriteNumber(writer, "soc", sample.Soc);
            WriteNumber(writer, "energyKwh", sample.EnergyKwh);
            writer.WriteNumber("hvState", sample.HvState);
            writer.WriteBoolean("ready", sample.Ready);
            writer.WriteBoolean("charging", sample.Charging);
            WriteNumber(writer, "motorRpm", sample.MotorRpm);
            WriteNumber(writer, "motorTorqueNm", sample.MotorTorqueNm);
            WriteNumber(writer, "drivePowerKw", sample.DrivePowerKw);
            WriteNumber(writer, "regenPowerKw", sample.RegenPowerKw);
            WriteNumber(writer, "auxPowerKw", sample.AuxPowerKw);
            WriteNumber(writer, "compressorPowerKw", sample.CompressorPowerKw);
            WriteNumber(writer, "terminalPowerKw", sample.TerminalPowerKw);
            WriteNumber(writer, "regenBrakeTorqueNm", sample.RegenBrakeTorqueNm);
            writer.WriteBoolean("brakeLamp", sample.BrakeLamp);
            writer.WriteBoolean("abs", sample.AbsActive);
            writer.WriteBoolean("compressorRunning", sample.CompressorRunning);
            writer.WriteNumber("groundedWheels", sample.GroundedWheels);
            // ---- P2 hybrid live state ----
            writer.WriteNumber("hybridMode", sample.HybridMode);
            writer.WriteNumber("engineState", sample.EngineState);
            WriteNumber(writer, "engineRpm", sample.EngineRpm);
            writer.WriteBoolean("engineRunning", sample.EngineRunning);
            writer.WriteBoolean("c0Engaged", sample.C0Engaged);
            WriteNumber(writer, "c0Slip", sample.C0Slip);
            WriteNumber(writer, "generatorPowerKw", sample.GeneratorPowerKw);
            WriteNumber(writer, "crankPowerKw", sample.CrankPowerKw);
            writer.WriteNumber("mechanicalGear", sample.MechanicalGear);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        writer.WriteEndObject();
        writer.Flush();
        GD.Print($"ElectrifiedPowertrainTest: wrote {_samples.Count} EV samples / {_results.Count} cases to {path}");
    }

    private void WriteCsv(string rawPath) {
        string path = System.IO.Path.GetFullPath(rawPath);
        string? directory = System.IO.Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory)) {
            Directory.CreateDirectory(directory);
        }

        using var writer = new StreamWriter(path, false, new UTF8Encoding(false));
        writer.WriteLine("test,t,speed_kmh,forward_speed_ms,throttle,brake,selector,soc,energy_kwh,hv_state,ready,"
                         + "charging,motor_rpm,motor_torque_nm,drive_kw,regen_kw,aux_kw,compressor_kw,"
                         + "terminal_kw,regen_brake_nm,brake_lamp,abs,compressor_running,grounded_wheels,"
                         + "hybrid_mode,engine_state,engine_rpm,engine_running,c0_engaged,c0_slip,"
                         + "generator_kw,crank_kw,mechanical_gear");
        var line = new StringBuilder(512);
        foreach (EvSample sample in _samples) {
            line.Clear();
            line.Append(sample.Test).Append(',');
            line.Append(CsvFloat(sample.Time)).Append(',');
            line.Append(CsvFloat(sample.SpeedKmh)).Append(',');
            line.Append(CsvFloat(sample.ForwardSpeed)).Append(',');
            line.Append(CsvFloat(sample.Throttle)).Append(',');
            line.Append(CsvFloat(sample.Brake)).Append(',');
            line.Append(sample.Selector).Append(',');
            line.Append(CsvFloat(sample.Soc)).Append(',');
            line.Append(CsvFloat(sample.EnergyKwh)).Append(',');
            line.Append(sample.HvState).Append(',');
            line.Append(sample.Ready ? '1' : '0').Append(',');
            line.Append(sample.Charging ? '1' : '0').Append(',');
            line.Append(CsvFloat(sample.MotorRpm)).Append(',');
            line.Append(CsvFloat(sample.MotorTorqueNm)).Append(',');
            line.Append(CsvFloat(sample.DrivePowerKw)).Append(',');
            line.Append(CsvFloat(sample.RegenPowerKw)).Append(',');
            line.Append(CsvFloat(sample.AuxPowerKw)).Append(',');
            line.Append(CsvFloat(sample.CompressorPowerKw)).Append(',');
            line.Append(CsvFloat(sample.TerminalPowerKw)).Append(',');
            line.Append(CsvFloat(sample.RegenBrakeTorqueNm)).Append(',');
            line.Append(sample.BrakeLamp ? '1' : '0').Append(',');
            line.Append(sample.AbsActive ? '1' : '0').Append(',');
            line.Append(sample.CompressorRunning ? '1' : '0').Append(',');
            line.Append(sample.GroundedWheels).Append(',');
            line.Append(sample.HybridMode).Append(',');
            line.Append(sample.EngineState).Append(',');
            line.Append(CsvFloat(sample.EngineRpm)).Append(',');
            line.Append(sample.EngineRunning ? '1' : '0').Append(',');
            line.Append(sample.C0Engaged ? '1' : '0').Append(',');
            line.Append(CsvFloat(sample.C0Slip)).Append(',');
            line.Append(CsvFloat(sample.GeneratorPowerKw)).Append(',');
            line.Append(CsvFloat(sample.CrankPowerKw)).Append(',');
            line.Append(sample.MechanicalGear);
            writer.WriteLine(line.ToString());
        }
        GD.Print($"ElectrifiedPowertrainTest: wrote {_samples.Count} EV samples to {path} (CSV)");
    }

    private static void WriteNumber(Utf8JsonWriter writer, string name, float value) {
        if (float.IsFinite(value)) {
            writer.WriteNumber(name, value);
        } else {
            // NaN/Infinity cannot be encoded as JSON numbers; the verdict already flags the value.
            writer.WriteNull(name);
        }
    }

    private static string CsvFloat(float value) {
        return float.IsFinite(value) ? value.ToString("R", CultureInfo.InvariantCulture) : "nan";
    }
}
