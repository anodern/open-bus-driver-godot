using System;

namespace BusDriver.Core.Game;

/// <summary>
/// One end-of-step passenger-comfort sample. Accelerations are in g (1 g = 9.80665 m/s²),
/// longitudinal positive = forward, lateral positive = vehicle right; <see cref="JerkMs3"/> is the
/// filtered derivative of the longitudinal acceleration in m/s³.
/// </summary>
public struct RideComfortSample {
    /// <summary>Filtered longitudinal acceleration in g (positive = accelerating forward).</summary>
    public float LongitudinalG;
    /// <summary>Filtered lateral acceleration in g (positive = vehicle right).</summary>
    public float LateralG;
    /// <summary>Filtered longitudinal jerk in m/s³.</summary>
    public float JerkMs3;
    /// <summary>Passenger satisfaction, 0..100 (100 = perfectly comfortable ride).</summary>
    public float Satisfaction;
    /// <summary>
    /// True on the one sample where a braking episode first crosses
    /// <see cref="RideComfortSampler.HarshBrakingThresholdG"/>. Sustained braking keeps the latch set
    /// (one original 0x0C event per braking episode); the latch releases below
    /// <see cref="RideComfortSampler.HarshBrakingReleaseG"/>.
    /// </summary>
    public bool HarshBraking;
    /// <summary>True while the filtered lateral acceleration is above the comfort threshold.</summary>
    public bool LateralThresholdExceeded;
    /// <summary>True while the filtered longitudinal jerk is above the comfort threshold.</summary>
    public bool JerkThresholdExceeded;
    /// <summary>True when a teleport/impact-scale acceleration spike was discarded for this sample.</summary>
    public bool DiscontinuityIgnored;
}

/// <summary>
/// Engine-independent passenger-comfort sampler for the driven bus body. It converts the physics
/// layer's per-step longitudinal/lateral acceleration into filtered g values, derives the
/// longitudinal jerk, and maintains a 0..100 passenger-satisfaction index.
///
/// <para><b>Harsh braking.</b> The original score dispatcher maps event 0x0C to
/// <c>@@ui_intensive_braking@@</c> (−100, quality meters −0.2/−0.4). The project has until now only
/// used 0x0C for contact collisions; this sampler feeds the same event from measured braking so a
/// passenger-comfort violation scores exactly like the original intensive-braking event. The route
/// session owns the 5 s 0x0C lock, so this class only reports the threshold edge.</para>
///
/// <para><b>Discontinuities.</b> The physics telemetry differences the body velocity, so a teleport
/// (route self-test stop jump, vehicle swap) produces a single enormous acceleration. Samples above
/// <see cref="MaxPlausibleAccelerationMs2"/> or from an airborne body reset the filters instead of
/// scoring, which also keeps crash impulses in the dedicated collision/impact channels.</para>
/// </summary>
public sealed class RideComfortSampler {
    /// <summary>Standard gravity used for the g conversion.</summary>
    public const float GravityMs2 = 9.80665f;

    /// <summary>
    /// Longitudinal deceleration that counts as intensive braking (0.35 g ≈ 3.43 m/s²). Normal bus
    /// service braking stays below it; a full-pedal stop crosses it.
    /// </summary>
    public const float HarshBrakingThresholdG = 0.35f;

    /// <summary>Latch release threshold for a braking episode (0.22 g ≈ 2.16 m/s²).</summary>
    public const float HarshBrakingReleaseG = 0.22f;

    /// <summary>Lateral acceleration above which passengers are treated as uncomfortable (0.25 g).</summary>
    public const float LateralComfortThresholdG = 0.25f;

    /// <summary>Filtered longitudinal jerk above which passengers are treated as uncomfortable (m/s³).</summary>
    public const float JerkComfortThresholdMs3 = 2.5f;

    /// <summary>Braking below this forward speed (m/s) never counts as intensive braking (≈7 km/h).</summary>
    public const float MinHarshBrakingSpeedMs = 2f;

    /// <summary>
    /// Hard rejection bound for a single-step acceleration (3 g). Teleports and solver impulses above
    /// it are discarded instead of being mistaken for braking.
    /// </summary>
    public const float MaxPlausibleAccelerationMs2 = 3f * GravityMs2;

    /// <summary>Low-pass time constant applied to the raw body accelerations (s).</summary>
    public const float AccelFilterTauSeconds = 0.08f;

    /// <summary>Low-pass time constant applied to the derived jerk (s).</summary>
    public const float JerkFilterTauSeconds = 0.12f;

    /// <summary>Satisfaction recovered per second while the ride stays inside the comfort envelope.</summary>
    public const float SatisfactionRecoveryPerSecond = 1.5f;

    /// <summary>Satisfaction lost by one accepted harsh-braking episode.</summary>
    public const float HarshBrakingSatisfactionDrop = 10f;

    /// <summary>Satisfaction lost per second for each g above the lateral comfort threshold.</summary>
    public const float LateralSatisfactionDropPerGSecond = 40f;

    /// <summary>Satisfaction lost per second for each m/s³ above the jerk comfort threshold.</summary>
    public const float JerkSatisfactionDropPerUnitSecond = 2f;

    float _filteredLongAccel;
    float _filteredLatAccel;
    float _filteredJerk;
    float _prevFilteredLongAccel;
    float _satisfaction = 100f;
    bool _harshLatched;

    /// <summary>Filtered longitudinal acceleration in g (positive = forward).</summary>
    public float LongitudinalG { get; private set; }

    /// <summary>Filtered lateral acceleration in g (positive = vehicle right).</summary>
    public float LateralG { get; private set; }

    /// <summary>Filtered longitudinal jerk in m/s³.</summary>
    public float JerkMs3 { get; private set; }

    /// <summary>Passenger satisfaction in 0..100; starts at 100.</summary>
    public float Satisfaction => _satisfaction;

    /// <summary>Number of breaking-episode edges that crossed the harsh-braking threshold.</summary>
    public int HarshBrakingCount { get; private set; }

    /// <summary>Largest braking deceleration observed, in g (0 when never above the threshold direction).</summary>
    public float PeakBrakingG { get; private set; }

    /// <summary>Largest absolute lateral acceleration observed, in g.</summary>
    public float PeakLateralG { get; private set; }

    /// <summary>Largest absolute filtered jerk observed, in m/s³.</summary>
    public float PeakJerkMs3 { get; private set; }

    /// <summary>True while a braking episode is above the threshold (until it releases).</summary>
    public bool HarshBrakingLatched => _harshLatched;

    /// <summary>Clears all filters, peaks, the latch and the satisfaction index back to 100.</summary>
    public void Reset() {
        _filteredLongAccel = 0f;
        _filteredLatAccel = 0f;
        _filteredJerk = 0f;
        _prevFilteredLongAccel = 0f;
        _satisfaction = 100f;
        _harshLatched = false;
        LongitudinalG = 0f;
        LateralG = 0f;
        JerkMs3 = 0f;
        HarshBrakingCount = 0;
        PeakBrakingG = 0f;
        PeakLateralG = 0f;
        PeakJerkMs3 = 0f;
    }

    /// <summary>
    /// Feeds one physics step of body telemetry. <paramref name="longitudinalAccelMs2"/> and
    /// <paramref name="lateralAccelMs2"/> come from the vehicle telemetry (positive forward / right),
    /// <paramref name="forwardSpeedMs"/> is the signed forward speed and <paramref name="grounded"/>
    /// is false while the body is airborne.
    /// </summary>
    public RideComfortSample Sample(
        float deltaSeconds,
        float longitudinalAccelMs2,
        float lateralAccelMs2,
        float forwardSpeedMs,
        bool grounded = true) {
        if (!float.IsFinite(deltaSeconds) || deltaSeconds <= 0f) {
            return CurrentSample(discontinuity: false);
        }

        // A teleport or a crash impulse is not passenger braking. Reset the state so the next step
        // starts clean; the dedicated collision/impact paths own those events. An airborne frame keeps
        // the braking latch so a bumpy stop cannot re-arm the same episode through a wheel hop.
        bool invalid = !float.IsFinite(longitudinalAccelMs2) ||
                       !float.IsFinite(lateralAccelMs2) ||
                       MathF.Abs(longitudinalAccelMs2) > MaxPlausibleAccelerationMs2 ||
                       MathF.Abs(lateralAccelMs2) > MaxPlausibleAccelerationMs2;
        if (invalid || !grounded) {
            _filteredLongAccel = 0f;
            _filteredLatAccel = 0f;
            _filteredJerk = 0f;
            _prevFilteredLongAccel = 0f;
            if (invalid) {
                _harshLatched = false;
            }
            LongitudinalG = 0f;
            LateralG = 0f;
            JerkMs3 = 0f;
            return CurrentSample(discontinuity: true);
        }

        float dt = MathF.Min(deltaSeconds, 0.25f);
        float accelAlpha = 1f - MathF.Exp(-dt / AccelFilterTauSeconds);
        _filteredLongAccel += (longitudinalAccelMs2 - _filteredLongAccel) * accelAlpha;
        _filteredLatAccel += (lateralAccelMs2 - _filteredLatAccel) * accelAlpha;

        float rawJerk = (_filteredLongAccel - _prevFilteredLongAccel) / dt;
        _prevFilteredLongAccel = _filteredLongAccel;
        float jerkAlpha = 1f - MathF.Exp(-dt / JerkFilterTauSeconds);
        _filteredJerk += (rawJerk - _filteredJerk) * jerkAlpha;

        LongitudinalG = _filteredLongAccel / GravityMs2;
        LateralG = _filteredLatAccel / GravityMs2;
        JerkMs3 = _filteredJerk;

        float brakingG = -LongitudinalG;
        if (brakingG > PeakBrakingG) {
            PeakBrakingG = brakingG;
        }
        float absLateralG = MathF.Abs(LateralG);
        if (absLateralG > PeakLateralG) {
            PeakLateralG = absLateralG;
        }
        float absJerk = MathF.Abs(JerkMs3);
        if (absJerk > PeakJerkMs3) {
            PeakJerkMs3 = absJerk;
        }

        // Edge with hysteresis: one harsh-braking event per episode, not one per physics step.
        bool fastEnough = forwardSpeedMs >= MinHarshBrakingSpeedMs;
        bool overThreshold = fastEnough && brakingG >= HarshBrakingThresholdG;
        bool harshBraking = false;
        if (overThreshold && !_harshLatched) {
            _harshLatched = true;
            harshBraking = true;
            HarshBrakingCount++;
        } else if (!overThreshold && brakingG <= HarshBrakingReleaseG) {
            _harshLatched = false;
        }

        bool lateralExceeded = absLateralG >= LateralComfortThresholdG;
        bool jerkExceeded = absJerk >= JerkComfortThresholdMs3;

        float loss = 0f;
        if (harshBraking) {
            loss += HarshBrakingSatisfactionDrop;
        }
        if (lateralExceeded) {
            loss += (absLateralG - LateralComfortThresholdG) * LateralSatisfactionDropPerGSecond * dt;
        }
        if (jerkExceeded) {
            loss += (absJerk - JerkComfortThresholdMs3) * JerkSatisfactionDropPerUnitSecond * dt;
        }
        if (loss > 0f) {
            _satisfaction = MathF.Max(0f, _satisfaction - loss);
        } else {
            _satisfaction = MathF.Min(100f, _satisfaction + SatisfactionRecoveryPerSecond * dt);
        }

        return new RideComfortSample {
            LongitudinalG = LongitudinalG,
            LateralG = LateralG,
            JerkMs3 = JerkMs3,
            Satisfaction = _satisfaction,
            HarshBraking = harshBraking,
            LateralThresholdExceeded = lateralExceeded,
            JerkThresholdExceeded = jerkExceeded,
        };
    }

    RideComfortSample CurrentSample(bool discontinuity) => new() {
        LongitudinalG = LongitudinalG,
        LateralG = LateralG,
        JerkMs3 = JerkMs3,
        Satisfaction = _satisfaction,
        HarshBraking = false,
        LateralThresholdExceeded = MathF.Abs(LateralG) >= LateralComfortThresholdG,
        JerkThresholdExceeded = MathF.Abs(JerkMs3) >= JerkComfortThresholdMs3,
        DiscontinuityIgnored = discontinuity,
    };
}
