using System;
using BusDriver.Core.Vehicle.Powertrain;

namespace BusDriver.Core.Audio;

/// <summary>
/// Video-reference PWM audition backends.
///
/// <para><b>reference_pwm_line</b> renders the line-to-line switching waveform with exact
/// sub-interval edge integration (anti-aliased duty cycle per audio sample) followed by a
/// DC blocker, second-order Butterworth low-pass plus gentle high-frequency rolloff and a
/// subtle stator-housing resonance so the switching harmonics stay clear without harsh digital
/// aliasing or buzzer fizz.</para>
///
/// <para><b>reference_pwm_actuator</b> adds a separate rotary/drive layer fitted to the public
/// video reference. It is independent of the inverter layer so an "Off" stage can silence the
/// inverter while the rotary layer continues. It gates cleanly to exact silence at 0 km/h.</para>
///
/// <para>All phase state is advanced by the audio sample clock. The electrical phase aligns
/// gently against timestamped physical snapshots (re-baselining large clock offsets instead of
/// snapping phase); the carrier phase advances at the true carrier rate and is never reset by
/// intentional carrier steps.</para>
/// </summary>
public sealed class VvvfPwmLineSynth {
    private const float TwoPi = 2f * MathF.PI;
    private const double TwoPiDouble = 2.0 * Math.PI;
    private const float TwoPiThirds = 2f * MathF.PI / 3f;
    private const double MaxClockDeltaSeconds = 0.25;
    private const double MaxPhaseCorrectionRad = 0.5;
    private const double MaxPhaseStepRad = 0.002;
    private const float ActuatorSpeedFadeKph = 3.0f;
    private const uint ActuatorNoiseSeed = 0x7A4B_91C5u;

    private readonly int _sampleRate;
    private readonly double _invSampleRate;
    private readonly VvvfPwmLineSettings _settings;

    // Electrical / carrier / actuator phases (free running on the audio sample clock).
    private double _electricalPhase;
    private double _carrierPhase;
    private double _actuatorPhase;
    private double _audioTime;
    private double _lastControlTime = -1.0;
    private bool _clockInitialized;
    private double _pendingPhaseCorrection;

    // Smoothed operating targets.
    private float _electricalHz;
    private float _appliedElectricalHz;
    private float _targetCarrierHz;
    private float _appliedCarrierHz;
    private float _targetModulation;
    private float _appliedModulation;
    private bool _controlValid;
    private bool _patternAnchored;
    private bool _inverterEnabled;
    private bool _isSyncPwm;
    private int _syncPulseNumber;
    private ModulationPattern? _pattern;
    private bool _actuatorEnabled;
    private float _targetSpeedKph;
    private float _appliedSpeedKph;
    private float _targetLoad01;
    private float _appliedLoad01;

    // Smoothed per-layer gains (a map's Off transition must not click).
    private float _targetInverterGain;
    private float _inverterGain;
    private float _actuatorGainTarget;
    private float _actuatorGain;
    private bool _gainsInitialized;

    // Precomputed smoothing & filter coefficients (zero per-sample allocation).
    private readonly float _freqSmoothCoeff;
    private readonly float _modSmoothCoeff;
    private readonly float _gainCoeff;
    private readonly double _phaseAnchorCoeff;
    private readonly float _dcCoeff;
    private readonly float _postRolloffCoeff;
    private readonly float _actuatorNoiseCoeff;
    private readonly Biquad _inverterLowPass;
    private readonly Biquad _housingResonance;
    private readonly Biquad _actuatorLowPass;
    private readonly Biquad _actuatorRollingBandPass;

    // Filter / noise state.
    private float _dcState;
    private float _postRolloffState;
    private BiquadState _inverterLowPassState;
    private BiquadState _housingResonanceState;
    private BiquadState _actuatorLowPassState;
    private BiquadState _actuatorRollingBandState;
    private uint _actuatorNoiseState = ActuatorNoiseSeed;
    private float _actuatorNoiseLowPass;

    public VvvfPwmLineSynth(int sampleRate, VvvfPwmLineSettings? settings = null) {
        if (sampleRate <= 0) {
            throw new ArgumentOutOfRangeException(nameof(sampleRate), "sample rate must be positive");
        }
        _sampleRate = sampleRate;
        _invSampleRate = 1.0 / sampleRate;
        _settings = settings ?? new VvvfPwmLineSettings();

        _freqSmoothCoeff = OnePole(20f, sampleRate);
        _modSmoothCoeff = OnePole(18f, sampleRate);
        _gainCoeff = OnePole(20f, sampleRate);
        _phaseAnchorCoeff = 1.0 - Math.Exp(-1.0 / (0.04 * sampleRate));
        _dcCoeff = OnePole(5f, sampleRate);

        float cutoffHz = Math.Clamp(_settings.FilterHz, 200f, 0.45f * sampleRate);
        _inverterLowPass = Biquad.LowPass(cutoffHz, 0.70710678f, sampleRate);
        _postRolloffCoeff = OnePole(MathF.Min(cutoffHz * 1.15f, 0.45f * sampleRate), sampleRate);
        // Subtle motor-housing formant around 1.1 kHz (low Q so it warms without ringing).
        float resonanceHz = MathF.Min(1100f, MathF.Max(300f, cutoffHz * 0.45f));
        _housingResonance = Biquad.BandPass(resonanceHz, 1.6f, sampleRate);

        float actuatorCutoffHz = Math.Clamp(_settings.ActuatorFilterHz, 100f, 0.45f * sampleRate);
        _actuatorLowPass = Biquad.LowPass(actuatorCutoffHz, 0.70710678f, sampleRate);
        _actuatorRollingBandPass = Biquad.BandPass(MathF.Min(920f, actuatorCutoffHz * 0.65f), 1.4f, sampleRate);
        _actuatorNoiseCoeff = OnePole(MathF.Min(1200f, actuatorCutoffHz), sampleRate);
    }

    /// <summary>Last applied backend (diagnostics).</summary>
    public VvvfAcousticModel Backend { get; private set; } = VvvfAcousticModel.LegacySpectral;

    /// <summary>Active inverter layer gain (post-smoothing; diagnostics).</summary>
    public float InverterGain => _inverterGain;

    /// <summary>Active actuator layer gain (post-smoothing; diagnostics).</summary>
    public float ActuatorGain => _actuatorGain;

    /// <summary>Actual carrier frequency applied inside the PWM comparator (diagnostics).</summary>
    public float AppliedCarrierHz => _appliedCarrierHz;

    /// <summary>Electrical phase used by the next rendered sample (rad).</summary>
    public float ElectricalPhaseRad {
        get {
            double wrapped = _electricalPhase % TwoPiDouble;
            if (wrapped < 0.0) {
                wrapped += TwoPiDouble;
            }
            return (float)wrapped;
        }
    }

    /// <summary>Apply one timestamped control snapshot. Only targets/phase corrections are applied here.</summary>
    public void Update(
        in MotorSynthControl control,
        VvvfAcousticModel backend,
        float inverterGain,
        float actuatorGain) {
        Backend = backend;
        _actuatorEnabled = backend == VvvfAcousticModel.ReferencePwmActuator;

        float fe = control.ElectricalFrequencyHz;
        if (!float.IsFinite(fe) || fe <= 0f) {
            fe = MathF.Abs(control.Rpm) / 60f * MathF.Max(1, control.PolePairs);
        }
        _electricalHz = Math.Clamp(float.IsFinite(fe) ? fe : 0f, 0f, 0.45f * _sampleRate);
        _inverterEnabled = control.Enabled
                           && (control.ExcitationEnabled || control.Driving || control.Regenerating
                               || _electricalHz > 0.05f);

        // Preserve legal 0 Hz (no carrier / standstill) instead of clamping 0 -> 1 Hz.
        float rawCarrier = control.CarrierFrequencyHz;
        if (control.StateAuthority && !control.CarrierAvailable) {
            _targetCarrierHz = 0f;
        } else if (float.IsFinite(rawCarrier) && rawCarrier > 0f) {
            _targetCarrierHz = Math.Clamp(rawCarrier, 1f, 0.45f * _sampleRate);
        } else {
            _targetCarrierHz = 0f;
        }

        float targetInverter = _inverterEnabled && float.IsFinite(inverterGain)
            ? Math.Clamp(inverterGain, 0f, 2f)
            : 0f;
        float targetActuator = _actuatorEnabled && control.Enabled && float.IsFinite(actuatorGain)
            ? Math.Clamp(actuatorGain, 0f, 2f)
            : 0f;
        if (!_gainsInitialized) {
            _inverterGain = targetInverter;
            _actuatorGain = targetActuator;
            _gainsInitialized = true;
        }
        _targetInverterGain = targetInverter;
        _actuatorGainTarget = targetActuator;

        _pattern = control.Pattern;
        _patternAnchored = control.PhaseAnchored;

        int pulse = ResolveSyncPulseNumber(in control);
        _isSyncPwm = control.ModulationKind == ModulationKind.SynchronousPwm && pulse >= 2;
        _syncPulseNumber = _isSyncPwm ? pulse : 0;

        float patternRatio = float.IsFinite(control.Pattern?.FundamentalRatio ?? 0f)
            ? MathF.Abs(control.Pattern!.FundamentalRatio)
            : 0f;
        if (float.IsFinite(control.ModulationIndex) && control.ModulationIndex > 0f) {
            _targetModulation = Math.Clamp(control.ModulationIndex, 0f, 1.15f);
        } else if (float.IsFinite(control.StatorVoltageV) && control.StatorVoltageV > 0f
                   && float.IsFinite(control.AvailableFundamentalV) && control.AvailableFundamentalV > 1f) {
            _targetModulation = Math.Clamp(control.StatorVoltageV / control.AvailableFundamentalV, 0f, 1.15f);
        } else {
            _targetModulation = _isSyncPwm
                ? MathF.Max(0.85f, patternRatio)
                : patternRatio;
        }

        if (!_controlValid) {
            _appliedElectricalHz = _electricalHz;
            _appliedCarrierHz = _targetCarrierHz;
            _appliedModulation = _targetModulation;
            _appliedSpeedKph = _targetSpeedKph;
            _appliedLoad01 = _targetLoad01;
        } else if (control.CarrierStep && !_isSyncPwm && !HasNonSyncSegments()) {
            // Honour intentional asynchronous carrier jumps (e.g. 500 -> 175 Hz) without resetting phase.
            _appliedCarrierHz = _targetCarrierHz;
        }

        UpdatePhaseAnchor(in control);
        _controlValid = true;
    }

    private void UpdatePhaseAnchor(in MotorSynthControl control) {
        float controlTime = control.ControlTimeSeconds;
        bool hasTime = float.IsFinite(controlTime) && controlTime >= 0f;
        if (!hasTime) {
            return;
        }

        if (!_clockInitialized) {
            _audioTime = controlTime;
            _lastControlTime = controlTime;
            _clockInitialized = true;
            _pendingPhaseCorrection = 0.0;
            return;
        }

        double clockDelta = controlTime - _audioTime;
        if (Math.Abs(clockDelta) > MaxClockDeltaSeconds) {
            // Re-baseline after vehicle swap / pause / delayed voice start instead of snapping phase.
            _audioTime = controlTime;
            _lastControlTime = controlTime;
            _pendingPhaseCorrection = 0.0;
            return;
        }

        // Only correct when a genuinely new physical timestamp arrives (ignore repeated snapshots at
        // high render FPS or static test fixtures that keep ControlTimeSeconds at 0).
        if (controlTime <= _lastControlTime + 1e-6) {
            return;
        }
        _lastControlTime = controlTime;

        if (!_patternAnchored || _electricalHz <= 1e-4f || !float.IsFinite(control.ElectricalPhaseRad)) {
            _pendingPhaseCorrection = 0.0;
            return;
        }

        double predicted = _electricalPhase + TwoPiDouble * _electricalHz * clockDelta;
        double desired = control.ElectricalPhaseRad;
        double error = WrapSignedDouble(predicted - desired);
        _pendingPhaseCorrection = Math.Clamp(-error, -MaxPhaseCorrectionRad, MaxPhaseCorrectionRad);
    }

    /// <summary>Render interleaved stereo. Must be called only after <see cref="Update"/>.</summary>
    public void Render(Span<float> interleavedStereo) {
        if ((interleavedStereo.Length & 1) != 0) {
            throw new ArgumentException("stereo interleaved buffer length must be even", nameof(interleavedStereo));
        }
        int frames = interleavedStereo.Length / 2;
        if (frames == 0) {
            return;
        }

        int subSteps = Math.Clamp(_settings.Oversample, 1, 8);
        if (subSteps < 4) {
            subSteps = 4;
        }
        float minMod = Math.Clamp(_settings.MinModulation, 0f, 0.5f);
        double carrierPhaseOffset = float.IsFinite(_settings.CarrierPhaseOffsetRad)
            ? _settings.CarrierPhaseOffsetRad
            : 0.0;
        bool hasNonSyncSegments = HasNonSyncSegments();

        for (int frame = 0; frame < frames; frame++) {
            _appliedElectricalHz += (_electricalHz - _appliedElectricalHz) * _freqSmoothCoeff;
            _appliedCarrierHz += (_targetCarrierHz - _appliedCarrierHz) * _freqSmoothCoeff;
            _appliedModulation += (_targetModulation - _appliedModulation) * _modSmoothCoeff;
            _appliedSpeedKph += (_targetSpeedKph - _appliedSpeedKph) * _freqSmoothCoeff;
            _appliedLoad01 += (_targetLoad01 - _appliedLoad01) * _freqSmoothCoeff;
            _inverterGain += (_targetInverterGain - _inverterGain) * _gainCoeff;
            _actuatorGain += (_actuatorGainTarget - _actuatorGain) * _gainCoeff;

            if (_pendingPhaseCorrection != 0.0) {
                double stepCorr = _pendingPhaseCorrection * _phaseAnchorCoeff;
                if (stepCorr > MaxPhaseStepRad) {
                    stepCorr = MaxPhaseStepRad;
                } else if (stepCorr < -MaxPhaseStepRad) {
                    stepCorr = -MaxPhaseStepRad;
                }
                if (Math.Abs(stepCorr) < 1e-7) {
                    _pendingPhaseCorrection = 0.0;
                } else {
                    _electricalPhase += stepCorr;
                    _pendingPhaseCorrection -= stepCorr;
                }
            }

            double phaseStart = WrapPositiveDouble(_electricalPhase);
            double dPhaseE = TwoPiDouble * _appliedElectricalHz * _invSampleRate;
            double dPhaseC = TwoPiDouble * _appliedCarrierHz * _invSampleRate;

            float line = 0f;
            if (_inverterGain > 1e-5f) {
                if (_isSyncPwm && _appliedElectricalHz > 0.05f) {
                    line = RenderSyncComparatorLine(
                        phaseStart, dPhaseE, _syncPulseNumber,
                        MathF.Max(_appliedModulation, minMod), carrierPhaseOffset, subSteps);
                } else if (hasNonSyncSegments) {
                    line = IntegratePatternLineVab(_pattern!, phaseStart, dPhaseE);
                } else if (_appliedCarrierHz > 0.5f) {
                    line = RenderAsyncComparatorLine(
                        phaseStart, dPhaseE, _carrierPhase + carrierPhaseOffset, dPhaseC,
                        MathF.Max(_appliedModulation, minMod), subSteps);
                }
            }

            // Output conditioning: 2nd-order Butterworth LPF + gentle post-rolloff + subtle housing
            // resonance + 5 Hz DC blocker.
            float lp = Biquad.Process(in _inverterLowPass, ref _inverterLowPassState, line);
            _postRolloffState += _postRolloffCoeff * (lp - _postRolloffState);
            float body = Biquad.Process(in _housingResonance, ref _housingResonanceState, _postRolloffState);
            float shaped = _postRolloffState + 0.18f * body;
            float dc = shaped - _dcState;
            _dcState += _dcCoeff * dc;

            float act = 0f;
            if (_actuatorEnabled && _actuatorGain > 1e-5f) {
                act = RenderActuator();
            }
            float sample = dc * _inverterGain * _settings.InverterGain
                           + act * _actuatorGain * _settings.ActuatorGain;

            interleavedStereo[frame * 2] = sample;
            interleavedStereo[frame * 2 + 1] = sample;

            _electricalPhase = WrapPositiveDouble(_electricalPhase + dPhaseE);
            if (_isSyncPwm) {
                // Keep free carrier phase coherent so leaving synchronous mode never jumps phase.
                _carrierPhase = WrapPositiveDouble(_electricalPhase * _syncPulseNumber);
            } else if (dPhaseC > 0.0) {
                _carrierPhase = WrapPositiveDouble(_carrierPhase + dPhaseC);
            }
            _audioTime += _invSampleRate;
        }
    }

    private bool HasNonSyncSegments() =>
        !_isSyncPwm && _pattern != null && _pattern.Segments.Length > 0;

    private static int ResolveSyncPulseNumber(in MotorSynthControl control) {
        if (control.ModulationKind != ModulationKind.SynchronousPwm) {
            return 0;
        }
        if (float.IsFinite(control.RequestedPulseRatio) && control.RequestedPulseRatio >= 2f) {
            return Math.Clamp((int)MathF.Round(control.RequestedPulseRatio), 2, 2000);
        }
        if (control.Pattern != null && control.Pattern.PulseNumberNominal >= 2) {
            return Math.Clamp(control.Pattern.PulseNumberNominal, 2, 2000);
        }
        if (control.PulseNumber >= 2) {
            return Math.Clamp(control.PulseNumber, 2, 2000);
        }
        return 0;
    }

    /// <summary>
    /// Exact sub-interval edge integration of a three-phase sine-triangle asynchronous comparator.
    /// Eliminates pulse-width quantization jitter and greatly suppresses aliasing.
    /// </summary>
    private static float RenderAsyncComparatorLine(
        double phaseStart,
        double dPhaseE,
        double carrierStart,
        double dPhaseC,
        float modulation,
        int subSteps) {
        double subE = dPhaseE / subSteps;
        double subC = dPhaseC / subSteps;

        double e0 = phaseStart;
        double c0 = carrierStart;
        float tri0 = TriangleWave(c0);
        float dA0 = modulation * MathF.Sin((float)e0) - tri0;
        float dB0 = modulation * MathF.Sin((float)e0 - TwoPiThirds) - tri0;

        float sum = 0f;
        for (int s = 1; s <= subSteps; s++) {
            double e1 = phaseStart + subE * s;
            double c1 = carrierStart + subC * s;
            float tri1 = TriangleWave(c1);
            float dA1 = modulation * MathF.Sin((float)e1) - tri1;
            float dB1 = modulation * MathF.Sin((float)e1 - TwoPiThirds) - tri1;

            sum += SubIntervalDuty(dA0, dA1) - SubIntervalDuty(dB0, dB1);

            dA0 = dA1;
            dB0 = dB1;
        }
        return sum / subSteps;
    }

    /// <summary>
    /// Exact sub-interval edge integration of a phase-locked synchronous PWM comparator
    /// (<c>q · θ_e</c> triangle vs dynamic <c>m · sin(θ_e)</c>). Matches ModulationReference's
    /// triangle polarity while allowing smooth modulation-index progression and anti-aliased edges.
    /// </summary>
    private static float RenderSyncComparatorLine(
        double phaseStart,
        double dPhaseE,
        int pulseNumber,
        float modulation,
        double carrierPhaseOffset,
        int subSteps) {
        double subE = dPhaseE / subSteps;

        double e0 = phaseStart;
        float tri0 = TriangleWave(e0 * pulseNumber + carrierPhaseOffset);
        float dA0 = modulation * MathF.Sin((float)e0) - tri0;
        float dB0 = modulation * MathF.Sin((float)e0 - TwoPiThirds) - tri0;

        float sum = 0f;
        for (int s = 1; s <= subSteps; s++) {
            double e1 = phaseStart + subE * s;
            float tri1 = TriangleWave(e1 * pulseNumber + carrierPhaseOffset);
            float dA1 = modulation * MathF.Sin((float)e1) - tri1;
            float dB1 = modulation * MathF.Sin((float)e1 - TwoPiThirds) - tri1;

            sum += SubIntervalDuty(dA0, dA1) - SubIntervalDuty(dB0, dB1);

            dA0 = dA1;
            dB0 = dB1;
        }
        return sum / subSteps;
    }

    /// <summary>
    /// Exact piecewise-constant average of <c>Vab(θ)</c> over one audio sample interval
    /// <c>[phaseStart, phaseStart + dPhaseE]</c> for six-step / corner-fold patterns.
    /// </summary>
    private static float IntegratePatternLineVab(
        ModulationPattern pattern,
        double phaseStart,
        double dPhaseE) {
        ModulationStateSegment[] segments = pattern.Segments;
        if (segments.Length == 0) {
            return 0f;
        }
        if (dPhaseE <= 1e-9) {
            return pattern.LineToLineVab((float)phaseStart);
        }

        double remaining = dPhaseE;
        double cursor = phaseStart;
        double area = 0.0;
        int guard = 0;
        while (remaining > 1e-10 && guard < 16) {
            guard++;
            float p = (float)cursor;
            int idx = FindSegmentIndex(segments, p);
            ModulationStateSegment seg = segments[idx];
            double segEnd = seg.EndRad;
            if (segEnd <= cursor) {
                segEnd = TwoPiDouble;
            }
            double step = Math.Min(remaining, Math.Max(segEnd - cursor, 1e-9));
            float vab = (seg.PhaseA ? 1f : 0f) - (seg.PhaseB ? 1f : 0f);
            area += vab * step;
            remaining -= step;
            cursor += step;
            if (cursor >= TwoPiDouble - 1e-9) {
                cursor -= TwoPiDouble;
                if (cursor < 0.0) {
                    cursor = 0.0;
                }
            }
        }
        return (float)(area / dPhaseE);
    }

    private static int FindSegmentIndex(ModulationStateSegment[] segments, float phase) {
        int low = 0;
        int high = segments.Length - 1;
        while (low < high) {
            int mid = (low + high + 1) >> 1;
            if (segments[mid].StartRad <= phase) {
                low = mid;
            } else {
                high = mid - 1;
            }
        }
        if (phase >= segments[low].EndRad && low < segments.Length - 1) {
            return low + 1;
        }
        return low;
    }

    /// <summary>Fraction of the sub-interval where the linearly interpolated comparator difference is positive.</summary>
    private static float SubIntervalDuty(float d0, float d1) {
        if (d0 >= 0f && d1 >= 0f) {
            return 1f;
        }
        if (d0 <= 0f && d1 <= 0f) {
            return 0f;
        }
        float denom = d0 - d1;
        if (MathF.Abs(denom) < 1e-12f) {
            return 0.5f;
        }
        float cross = Math.Clamp(d0 / denom, 0f, 1f);
        return d0 > 0f ? cross : 1f - cross;
    }

    /// <summary>Unit triangle wave in [-1, 1] with period 2π (matches ModulationReference.Triangle).</summary>
    private static float TriangleWave(double angle) {
        double frac = angle / TwoPiDouble;
        frac -= Math.Floor(frac);
        return frac < 0.5 ? (float)(-1.0 + 4.0 * frac) : (float)(3.0 - 4.0 * frac);
    }

    private float RenderActuator() {
        float speedKph = MathF.Max(0f, _appliedSpeedKph);
        float speedEnv = SmoothStep01(speedKph / ActuatorSpeedFadeKph);
        if (speedEnv <= 1e-5f) {
            return 0f;
        }

        float tone = MathF.Max(0f, _settings.ToneHzPerKph * speedKph);
        float nyquistGuard = 0.45f * _sampleRate;
        _actuatorPhase = WrapPositiveDouble(_actuatorPhase + TwoPiDouble * tone * _invSampleRate);
        float p = (float)_actuatorPhase;

        // Low-frequency shaft/rotor body (matches reference ToneHzPerKph fundamental; zero static DC).
        float shaft = 0.56f * MathF.Sin(p);
        if (2f * tone < nyquistGuard) {
            shaft += 0.22f * MathF.Sin(2f * p);
        }
        if (3f * tone < nyquistGuard) {
            shaft += 0.12f * MathF.Sin(3f * p);
        }

        // Audible reduction-gear mesh whine (6x / 11x / 17x shaft orders, ~200-1300 Hz at city speeds)
        // with gentle 1x shaft-eccentricity amplitude modulation so it sounds like real meshed gears
        // rather than a static electronic tone.
        float gearMod = 1f + 0.10f * MathF.Sin(p);
        float gear = 0f;
        if (6f * tone < nyquistGuard) {
            gear += 0.18f * MathF.Sin(6f * p);
        }
        if (11f * tone < nyquistGuard) {
            gear += 0.11f * MathF.Sin(11f * p);
        }
        if (17f * tone < nyquistGuard) {
            gear += 0.055f * MathF.Sin(17f * p);
        }
        gear *= gearMod;

        // Band-limited mechanical bearing/driveline rolling texture.
        float white = NextNoise(ref _actuatorNoiseState);
        _actuatorNoiseLowPass += _actuatorNoiseCoeff * (white - _actuatorNoiseLowPass);
        float rolling = Biquad.Process(in _actuatorRollingBandPass, ref _actuatorRollingBandState,
            _actuatorNoiseLowPass) * 0.22f;

        // Keep driveline/gear sound clearly audible while coasting (0.72 floor) and slightly firmer under torque.
        float loadScale = 0.72f + 0.28f * Math.Clamp(_appliedLoad01, 0f, 1f);
        float raw = (shaft + gear + rolling) * loadScale * speedEnv;
        return Biquad.Process(in _actuatorLowPass, ref _actuatorLowPassState, raw);
    }

    /// <summary>Per-block actuator inputs (called by the owner alongside <see cref="Update"/>).</summary>
    public void SetActuatorInputs(float speedKph, float load01) {
        _targetSpeedKph = float.IsFinite(speedKph) ? MathF.Max(0f, speedKph) : 0f;
        _targetLoad01 = float.IsFinite(load01) ? Math.Clamp(load01, 0f, 1f) : 0f;
    }

    /// <summary>Clear all phase/filter state. Called on respawn/seek, never on an ordinary stage change.</summary>
    public void Reset() {
        _electricalPhase = 0.0;
        _carrierPhase = 0.0;
        _actuatorPhase = 0.0;
        _audioTime = 0.0;
        _lastControlTime = -1.0;
        _clockInitialized = false;
        _pendingPhaseCorrection = 0.0;
        _electricalHz = 0f;
        _appliedElectricalHz = 0f;
        _targetCarrierHz = 0f;
        _appliedCarrierHz = 0f;
        _targetModulation = 0f;
        _appliedModulation = 0f;
        _controlValid = false;
        _pattern = null;
        _patternAnchored = false;
        _inverterEnabled = false;
        _isSyncPwm = false;
        _syncPulseNumber = 0;
        _dcState = 0f;
        _postRolloffState = 0f;
        _inverterLowPassState = default;
        _housingResonanceState = default;
        _actuatorLowPassState = default;
        _actuatorRollingBandState = default;
        _actuatorNoiseState = ActuatorNoiseSeed;
        _actuatorNoiseLowPass = 0f;
        _inverterGain = 0f;
        _actuatorGain = 0f;
        _actuatorGainTarget = 0f;
        _targetInverterGain = 0f;
        _gainsInitialized = false;
        _targetSpeedKph = 0f;
        _appliedSpeedKph = 0f;
        _targetLoad01 = 0f;
        _appliedLoad01 = 0f;
    }

    private static float OnePole(float cutoffHz, int sampleRate) {
        float c = Math.Clamp(cutoffHz, 0.1f, 0.49f * sampleRate);
        return 1f - MathF.Exp(-TwoPi * c / sampleRate);
    }

    private static float SmoothStep01(float value) {
        float t = Math.Clamp(value, 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private static double WrapPositiveDouble(double angle) {
        double wrapped = angle % TwoPiDouble;
        return wrapped < 0.0 ? wrapped + TwoPiDouble : wrapped;
    }

    private static double WrapSignedDouble(double angle) {
        double wrapped = angle % TwoPiDouble;
        if (wrapped > Math.PI) {
            wrapped -= TwoPiDouble;
        } else if (wrapped < -Math.PI) {
            wrapped += TwoPiDouble;
        }
        return wrapped;
    }

    private static float NextNoise(ref uint state) {
        uint value = state;
        value ^= value << 13;
        value ^= value >> 17;
        value ^= value << 5;
        state = value;
        return (value >> 8) * (1f / 8_388_608f) - 1f;
    }

    private readonly struct Biquad {
        public readonly float B0;
        public readonly float B1;
        public readonly float B2;
        public readonly float A1;
        public readonly float A2;

        private Biquad(float b0, float b1, float b2, float a1, float a2) {
            B0 = b0;
            B1 = b1;
            B2 = b2;
            A1 = a1;
            A2 = a2;
        }

        public static Biquad LowPass(float cutoffHz, float q, int sampleRate) {
            float fc = Math.Clamp(cutoffHz, 20f, 0.45f * sampleRate);
            float w0 = TwoPi * fc / sampleRate;
            float cosW0 = MathF.Cos(w0);
            float alpha = MathF.Sin(w0) / (2f * MathF.Max(q, 0.25f));
            float a0 = 1f + alpha;
            float invA0 = 1f / a0;
            float b1 = 1f - cosW0;
            float b0 = b1 * 0.5f;
            return new Biquad(
                b0 * invA0,
                b1 * invA0,
                b0 * invA0,
                -2f * cosW0 * invA0,
                (1f - alpha) * invA0);
        }

        public static Biquad BandPass(float centerHz, float q, int sampleRate) {
            float fc = Math.Clamp(centerHz, 20f, 0.45f * sampleRate);
            float w0 = TwoPi * fc / sampleRate;
            float cosW0 = MathF.Cos(w0);
            float alpha = MathF.Sin(w0) / (2f * MathF.Max(q, 0.25f));
            float a0 = 1f + alpha;
            float invA0 = 1f / a0;
            return new Biquad(
                alpha * invA0,
                0f,
                -alpha * invA0,
                -2f * cosW0 * invA0,
                (1f - alpha) * invA0);
        }

        public static float Process(in Biquad c, ref BiquadState s, float input) {
            float output = c.B0 * input + s.Z1;
            s.Z1 = c.B1 * input - c.A1 * output + s.Z2;
            s.Z2 = c.B2 * input - c.A2 * output;
            return output;
        }
    }

    private struct BiquadState {
        public float Z1;
        public float Z2;
    }
}
