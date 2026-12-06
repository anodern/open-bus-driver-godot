using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Reflection;
using BusDriver.Core.Audio;
using BusDriver.Core.Vehicle.Powertrain;

namespace BusDriver.Smoke;

/// <summary>
/// VA1-VA4 regression suite built from the independent review counterexamples. The three-phase DFT,
/// two-dimensional force projection, common-base equivalent circuit and structural-filter probe below
/// are written independently of the production solver; they are not a copy of <c>MotorAcousticForceModel</c>.
/// </summary>
internal static class VvvfAcousticForceTests {
    const int SampleRate = 48000;
    const int BlockFrames = 256;
    static int _checks;
    static int _failures;

    public static int Run() {
        _checks = 0;
        _failures = 0;
        TestConfigModelSelection();
        TestThreePhaseQ5Sequence();
        TestSourceSpatialOrders();
        TestSignedForceProjection();
        TestCommonFluxBase();
        TestDeExcitationStopsNewForce();
        TestSharedPhaseAndStableLines();
        TestComplexCancellationBeforeCapacity();
        TestZeroOrderBreathingMode();
        TestModeFrequencyResponse();
        TestAsyncTwoFrequencySource();
        TestLowSpeedAsyncCarrierLine();
        TestStartupAsyncCarrierLine();
        TestContinuousPhaseClocking();
        TestPwmLineBackend();
        TestPwmActuatorBackend();
        TestPwmAudioQualityRegressions();
        TestSweepDoesNotRestartEnvelope();
        TestSixStepHighSpeedHasMidHighContent();
        TestForceRenderFiniteLimitedAndAllocationFree();
        TestDynamicBlockConsistency();
        TestLegacyPathStillSelectable();
        ExportArtifactsIfRequested();

        Console.WriteLine($"VvvfAcousticForceTests: {_checks} checks, {_failures} failures");
        if (_failures == 0) {
            Console.WriteLine("VvvfAcousticForceTests PASS");
            return 0;
        }

        Console.WriteLine("VvvfAcousticForceTests FAIL");
        return 1;
    }

    static void TestConfigModelSelection() {
        Check(VvvfAudioProfile.Default.AcousticModel == VvvfAcousticModel.LegacySpectral,
            "built-in default profile stays legacy_spectral");
        VvvfAudioProfile force = ForceProfile();
        Check(force.AcousticModel == VvvfAcousticModel.ForceResponseV1,
            "force-response profile selects force_response_v1");
        Check(force.ForceResponse.MatchesReferenceMap("ref_a_sync3")
              && force.ForceResponse.MatchesReferenceMap("ref_b_sixstep"),
            "reference map prefixes cover both reference programs");
        Check(!force.ForceResponse.MatchesReferenceMap("traction_sync9")
              && !force.ForceResponse.MatchesReferenceMap("b_traction_sync15"),
            "legacy dev maps remain on the legacy backend");
        Check(force.ForceResponse.StatorResistanceOhm > 0
              && force.ForceResponse.PolePairs == 4
              && force.ForceResponse.ReferenceLineVoltageV >= 50
              && force.ForceResponse.Modes.Count >= 2,
            "reference motor/modal parameters are bounded and present");
        Check(force.ForceResponse.Modes[0].SpatialOrder == 0,
            "structural configuration includes a zero-order breathing mode");
    }

    // ---------------------------------------------------------------------------------------------
    // Fixtures
    // ---------------------------------------------------------------------------------------------
    static VvvfAudioProfile ForceProfile() => VvvfAudioProfile.Default with {
        AcousticModel = VvvfAcousticModel.ForceResponseV1,
        ForceResponse = new MotorAcousticForceSettings(),
    };

    static MotorSynthControl Base(
        ModulationPattern? pattern = null,
        float fe = 100f,
        float rpm = 1470f,
        MotorModulationMode modulation = MotorModulationMode.SixStep,
        ModulationKind kind = ModulationKind.SixStep,
        string map = "ref_a_sixstep",
        float carrier = 0f) => new() {
        Rpm = rpm,
        Load01 = 0.8f,
        ElectricalFrequencyHz = fe,
        Slip = 0.02f,
        StatorVoltageV = 400f,
        FluxPerUnit = 1f,
        CarrierFrequencyHz = carrier,
        Modulation = modulation,
        Enabled = true,
        ExcitationEnabled = true,
        Driving = true,
        PolePairs = 4,
        CurrentProvenance = MotorCurrentProvenance.Estimated,
        StatorCurrentArms = 120f,
        ProgramStatus = DriveProgramStatus.Loaded,
        StageId = map,
        AcousticMapId = map,
        StageIndex = 0,
        ProgramActive = true,
        StateAuthority = true,
        CarrierAvailable = carrier > 0f,
        CarrierRelation = MotorCarrierRelation.Asynchronous,
        SynchronizationState = SynchronizationState.NotApplicable,
        OperatingMode = ElectricOperatingMode.Motoring,
        ModulationKind = kind,
        Pattern = pattern ?? ModulationReference.BuildSixStep(),
        PatternLock = PatternLockState.NotApplicable,
        ElectricalPhaseRad = 0.2f,
        FoldAngleRad = 0f,
        CarrierStep = false,
    };

    static MotorSynthControl Sync5Control() => Base(
        ModulationReference.BuildSynchronousPwm(5), fe: 100f,
        modulation: MotorModulationMode.SynchronousPwm,
        kind: ModulationKind.SynchronousPwm, map: "ref_a_sync5", carrier: 500f);

    static MotorSynthControl FoldControl(float beta = 20f * MathF.PI / 180f) => Base(
        ModulationReference.BuildCornerFoldAt(beta), fe: 100f,
        modulation: MotorModulationMode.CornerFold,
        kind: ModulationKind.CornerFold, map: "ref_a_fold");

    static MotorSynthControl AsyncControl(float fe = 50f, float carrier = 400f) => Base(
        ModulationReference.BuildAsynchronousPwm(), fe: fe, rpm: 1000f,
        modulation: MotorModulationMode.AsynchronousCurve,
        kind: ModulationKind.AsynchronousPwm, map: "ref_a_async300", carrier: carrier);

    static float[] RenderModel(MotorAcousticForceModel model, MotorSynthControl control,
        int frames = 8192) {
        model.Update(control);
        var buffer = new float[frames * 2];
        model.Render(buffer);
        return buffer;
    }

    static double Rms(float[] stereo) {
        double sum = 0;
        for (int i = 0; i < stereo.Length; i++) {
            sum += stereo[i] * (double)stereo[i];
        }
        return Math.Sqrt(sum / Math.Max(1, stereo.Length));
    }

    static double Delta(float[] a, float[] b) {
        double maximum = 0;
        int count = Math.Min(a.Length, b.Length);
        for (int i = 0; i < count; i++) {
            maximum = Math.Max(maximum, Math.Abs(a[i] - b[i]));
        }
        return maximum;
    }

    // ---------------------------------------------------------------------------------------------
    // R1: q=5 positive/negative sequence and p*h spatial order from real switch segments
    // ---------------------------------------------------------------------------------------------
    static void TestThreePhaseQ5Sequence() {
        var pattern = ModulationReference.BuildSynchronousPwm(5);
        var model = new MotorAcousticForceModel(SampleRate);
        model.Update(Sync5Control());
        Check(model.FieldCount > 4, $"sync-5 source has fields (fields={model.FieldCount})");

        (double pos1, double neg1) = SegmentSequence(pattern, 1);
        (double pos5, double neg5) = SegmentSequence(pattern, 5);
        (double pos7, double neg7) = SegmentSequence(pattern, 7);
        (double pos3, double neg3) = SegmentSequence(pattern, 3);
        Check(Math.Abs(pos7 - 0.00752) < 0.01 && Math.Abs(neg7 - 0.32277) < 0.02,
            $"independent sync-5 DFT: h7 positive≈0.00752, negative≈0.32277 "
            + $"(pos={pos7:F5}, neg={neg7:F5})");
        Check(neg7 > 10.0 * pos7,
            $"sync-5 h7 is predominantly negative-sequence (pos={pos7:F5}, neg={neg7:F5})");
        Check(pos3 > 0.2,
            $"sync-5 h3 has a non-zero rotating component (positive={pos3:F5}, negative={neg3:F5})");

        MotorAcousticField? h7Negative = null;
        MotorAcousticField? h7Positive = null;
        MotorAcousticField? h1Positive = null;
        bool h1HasPoleOrder = false;
        for (int i = 0; i < model.FieldCount; i++) {
            MotorAcousticField field = model.GetField(i);
            if (field.Order == 1 && field.Sequence > 0) {
                h1Positive = field;
                if (field.SpatialOrder == 4) h1HasPoleOrder = true;
            }
            if (field.Order == 7 && field.Sequence < 0) h7Negative = field;
            if (field.Order == 7 && field.Sequence > 0) h7Positive = field;
        }
        Check(h1HasPoleOrder,
            "q5 fundamental keeps the p=4 winding-bank slot, not time harmonic index 1");
        Check(h7Negative.HasValue && Math.Abs(h7Negative.Value.SpatialOrder) == 28,
            $"q5 h7 negative-sequence source can use signed -28 winding slot "
            + $"(space={h7Negative?.SpatialOrder})");
        Check(!h7Positive.HasValue || h7Positive.Value.Amplitude < 0.1f * Math.Max(1e-9f, h7Negative?.Amplitude ?? 0f),
            "q5 h7 is not forced into positive sequence by h mod 6");
        Check(h7Negative.HasValue
              && Math.Abs(h7Negative.Value.VoltageAmplitude / Math.Max(1e-9f, h1Positive?.VoltageAmplitude ?? 1f)
                          - neg7 / Math.Max(1e-9, pos1)) < 0.03,
            "q5 h7 sequence amplitude matches independent three-phase DFT");
    }

    static (double Positive, double Negative) SegmentSequence(ModulationPattern pattern, int harmonic) {
        const int n = 16384;
        Complex va = 0, vb = 0, vc = 0;
        Complex a = Complex.FromPolarCoordinates(1.0, 2.0 * Math.PI / 3.0);
        for (int i = 0; i < n; i++) {
            double theta = 2.0 * Math.PI * (i + 0.5) / n;
            (bool pA, bool pB, bool pC) = SampleStates(pattern, theta);
            double sa = pA ? 1.0 : -1.0;
            double sb = pB ? 1.0 : -1.0;
            double sc = pC ? 1.0 : -1.0;
            double common = (sa + sb + sc) / 3.0;
            Complex e = Complex.FromPolarCoordinates(2.0 / n, -harmonic * theta);
            va += (sa - common) * e;
            vb += (sb - common) * e;
            vc += (sc - common) * e;
        }
        return (((va + a * vb + a * a * vc) / 3.0).Magnitude,
            ((va + a * a * vb + a * vc) / 3.0).Magnitude);
    }

    static (bool A, bool B, bool C) SampleStates(ModulationPattern pattern, double theta) {
        theta %= 2.0 * Math.PI;
        if (theta < 0) theta += 2.0 * Math.PI;
        foreach (ModulationStateSegment segment in pattern.Segments) {
            double end = segment.EndRad;
            if (end <= segment.StartRad) end += 2.0 * Math.PI;
            double t = theta < segment.StartRad ? theta + 2.0 * Math.PI : theta;
            if (t >= segment.StartRad && t < end) {
                return (segment.PhaseA, segment.PhaseB, segment.PhaseC);
            }
        }
        return (false, false, false);
    }

    static void TestSourceSpatialOrders() {
        var model = new MotorAcousticForceModel(SampleRate);
        model.Update(Base());
        bool fundamental = false;
        bool fifthBank = false;
        bool seventhBank = false;
        bool highOrderMainSlot = false;
        bool pTimesH = false;
        for (int i = 0; i < model.FieldCount; i++) {
            MotorAcousticField field = model.GetField(i);
            int spatial = Math.Abs(field.SignedSpatialOrder != 0
                ? field.SignedSpatialOrder
                : field.SpatialOrder);
            fundamental |= field.Order == 1 && field.Sequence > 0 && spatial == 4;
            fifthBank |= field.Order == 5 && field.Sequence < 0
                         && (spatial == 4 || spatial == 20 || spatial == 28);
            seventhBank |= field.Order == 7 && field.Sequence > 0
                           && (spatial == 4 || spatial == 20 || spatial == 28);
            // h11 is not in the low-order winding bank retained for h<=7; its only winding
            // slot is p (4), so a spatial order of p*h=44 here would be the old p*h mapping.
            highOrderMainSlot |= field.Order == 11 && spatial == 4;
            pTimesH |= field.Order >= 9 && spatial == 4 * field.Order;
        }
        Check(fundamental, "SixStep fundamental source uses the +p winding slot");
        Check(fifthBank, "SixStep 5th source negative sequence uses winding-bank slots, not p*h");
        Check(seventhBank, "SixStep 7th source positive sequence uses winding-bank slots, not p*h");
        Check(highOrderMainSlot, "time harmonic 11 maps to the main winding slot p=4");
        Check(!pTimesH, "high-order time harmonics are not directly used as spatial orders");
    }

    // ---------------------------------------------------------------------------------------------
    // R2: independent angle x time projection of B^2
    // ---------------------------------------------------------------------------------------------
    static void TestSignedForceProjection() {
        var model = new MotorAcousticForceModel(SampleRate);
        MotorSynthControl control = Base();
        InjectFields(model, new[] {
            new MotorAcousticField {
                Order = 1, SpatialOrder = 4, SignedSpatialOrder = 4, Sequence = 1,
                FrequencyHz = 100f, SignedFrequencyHz = -100f, SourceA = 0, SourceB = 1,
                Amplitude = 1f, PhaseRad = 0f,
            },
            new MotorAcousticField {
                Order = 5, SpatialOrder = 4, SignedSpatialOrder = -4, Sequence = -1,
                FrequencyHz = 500f, SignedFrequencyHz = -500f, SourceA = 0, SourceB = 5,
                Amplitude = 0.2f, PhaseRad = 0f,
            },
        });
        BuildForces(model, control);

        double m0f6 = 0, m8f4 = 0, m0f4 = 0, m8f6 = 0;
        for (int i = 0; i < model.ForceCount; i++) {
            MotorAcousticForce force = model.GetForce(i);
            if (MathF.Abs(force.FrequencyHz - 600f) < 1f && force.SpatialOrder == 0) m0f6 = force.Amplitude;
            if (MathF.Abs(force.FrequencyHz - 400f) < 1f && force.SpatialOrder == 8) m8f4 = force.Amplitude;
            if (MathF.Abs(force.FrequencyHz - 400f) < 1f && force.SpatialOrder == 0) m0f4 = force.Amplitude;
            if (MathF.Abs(force.FrequencyHz - 600f) < 1f && force.SpatialOrder == 8) m8f6 = force.Amplitude;
        }

        double projection06 = Projection(space: 0, time: 6);
        double projection84 = Projection(space: 8, time: 4);
        double projection04 = Projection(space: 0, time: 4);
        double projection86 = Projection(space: 8, time: 6);
        Check(Math.Abs(projection06 - 0.2) < 1e-6 && Math.Abs(projection84 - 0.2) < 1e-6,
            $"independent B² projection gives (m0,f6)=0.2 and (m8,f4)=0.2 "
            + $"(got {projection06:F6}, {projection84:F6})");
        Check(Math.Abs(projection04) < 1e-9 && Math.Abs(projection86) < 1e-9,
            "independent projection has no (m0,f4)/(m8,f6) counterparts");
        Check(m0f6 > 0.19 && m8f4 > 0.19 && m0f4 < 1e-3 && m8f6 < 1e-3,
            $"model follows signed spatio-temporal products, not positive-only pairs "
            + $"(m0f6={m0f6:F4}, m8f4={m8f4:F4}, m0f4={m0f4:F4}, m8f6={m8f6:F4})");
    }

    static double Projection(int space, int time) {
        const int ns = 64;
        const int nt = 1024;
        double sum = 0;
        for (int i = 0; i < ns; i++) {
            double theta = 2.0 * Math.PI * i / ns;
            for (int j = 0; j < nt; j++) {
                double t = 2.0 * Math.PI * j / nt;
                double b = Math.Cos(4 * theta - t) + 0.2 * Math.Cos(4 * theta + 5 * t);
                sum += b * b * Math.Cos(space * theta + time * t);
            }
        }
        return 2.0 * sum / (ns * nt);
    }

    static void InjectFields(MotorAcousticForceModel model, MotorAcousticField[] fields) {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var target = (MotorAcousticField[])typeof(MotorAcousticForceModel)
            .GetField("_fields", flags)!.GetValue(model)!;
        Array.Copy(fields, target, fields.Length);
        typeof(MotorAcousticForceModel).GetProperty(nameof(MotorAcousticForceModel.FieldCount))!
            .SetValue(model, fields.Length);
        typeof(MotorAcousticForceModel).GetProperty(nameof(MotorAcousticForceModel.ForceCount))!
            .SetValue(model, 0);
    }

    static void BuildForces(MotorAcousticForceModel model, MotorSynthControl control) {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(MotorAcousticForceModel).GetMethod("BuildForces", flags)!
            .Invoke(model, new object[] { control, false });
    }

    // ---------------------------------------------------------------------------------------------
    // R3: common flux base, no per-harmonic cancellation
    // ---------------------------------------------------------------------------------------------
    static void TestCommonFluxBase() {
        var settings = new MotorAcousticForceSettings();
        var model = new MotorAcousticForceModel(SampleRate, settings);
        model.Update(Base());
        MotorAcousticField? h5 = null, h7 = null;
        for (int i = 0; i < model.FieldCount; i++) {
            MotorAcousticField field = model.GetField(i);
            if (field.Order == 5) h5 = field;
            if (field.Order == 7) h7 = field;
        }
        Check(h5.HasValue && h7.HasValue, "B5/B7 fields are present");
        if (!h5.HasValue || !h7.HasValue) return;

        double expected = FluxMagnitude(settings, 500f, -1, 1470f)
                          / FluxMagnitude(settings, 700f, 1, 1470f)
                          * (h5.Value.VoltageAmplitude / Math.Max(1e-9f, h7.Value.VoltageAmplitude));
        double measured = h5.Value.Amplitude / Math.Max(1e-9f, h7.Value.Amplitude);
        Check(Math.Abs(measured - expected) < 0.01,
            $"B5/B7 uses one common flux base (model={measured:F5}, independent={expected:F5})");

        var lowVoltage = Base();
        lowVoltage.StatorVoltageV = 100f;
        model.Update(lowVoltage);
        bool lower = true;
        for (int i = 0; i < model.FieldCount; i++) {
            if (model.GetField(i).Order == 5) {
                lower = model.GetField(i).Amplitude < h5.Value.Amplitude * 0.4f;
            }
        }
        Check(lower, "reducing stator voltage reduces field magnitude (no voltage cancellation)");
    }

    static double FluxMagnitude(MotorAcousticForceSettings settings, double frequency, int sequence,
        double controlRpm) {
        double w = 2.0 * Math.PI * frequency;
        double rotorHz = controlRpm * settings.PolePairs / 60.0;
        double slip = sequence > 0 ? (frequency - rotorHz) / frequency
            : (frequency + rotorHz) / frequency;
        if (Math.Abs(slip) < 0.02) slip = slip < 0 ? -0.02 : 0.02;
        slip = Math.Clamp(slip, -8.0, 8.0);
        Complex zs = new(settings.StatorResistanceOhm, w * settings.StatorLeakageH);
        Complex zm = new(0, w * settings.MagnetizingH);
        Complex zr = new(settings.RotorResistanceOhm / slip, w * settings.RotorLeakageH);
        Complex parallel = zm * zr / (zm + zr);
        Complex z = zs + parallel;
        Complex flux = (Complex.One / z) * parallel / new Complex(0, w);
        return flux.Magnitude;
    }

    // ---------------------------------------------------------------------------------------------
    // R4: de-excitation / valid zero flux stops new electromagnetic force; modes may decay
    // ---------------------------------------------------------------------------------------------
    static void TestDeExcitationStopsNewForce() {
        var model = new MotorAcousticForceModel(SampleRate);
        MotorSynthControl on = Base();
        model.Update(on);
        Check(model.FieldCount > 0 && model.ForceCount > 0,
            "enabled/excited model builds source and force");
        var before = new float[4096 * 2];
        model.Render(before);

        MotorSynthControl off = on;
        off.ExcitationEnabled = false;
        off.FluxPerUnit = 0f;
        off.StatorVoltageV = 0f;
        model.Update(off);
        Check(model.FieldCount == 0 && model.ForceCount == 0,
            "de-excited + zero-flux input builds no new field/force");

        var tail = new float[4096 * 2];
        double firstTail = 0;
        for (int block = 0; block < 24; block++) {
            Array.Clear(tail);
            model.Render(tail);
            if (block == 0) firstTail = Rms(tail);
        }
        Check(firstTail > 0, "structural tail is still present immediately after de-excitation");
        Check(Rms(tail) < 0.01, $"structural tail decays without new electromagnetic excitation (rms={Rms(tail):F5})");

        MotorSynthControl missingFlux = on;
        missingFlux.FluxPerUnit = float.NaN;
        model.Update(missingFlux);
        Check(model.FieldCount > 0, "missing flux is not interpreted as a valid zero value");
    }

    // ---------------------------------------------------------------------------------------------
    // R5: shared electrical phase and stable spectral identity
    // ---------------------------------------------------------------------------------------------
    static void TestSharedPhaseAndStableLines() {
        MotorSynthControl control = FoldControl();
        var continuous = new MotorAcousticForceModel(SampleRate, ForceProfile().ForceResponse);
        var reupdated = new MotorAcousticForceModel(SampleRate, ForceProfile().ForceResponse);
        continuous.Update(control);
        reupdated.Update(control);
        var warm = new float[4096 * 2];
        continuous.Render(warm);
        reupdated.Render(warm);
        reupdated.Update(control);
        var a = new float[4096 * 2];
        var b = new float[4096 * 2];
        continuous.Render(a);
        reupdated.Render(b);
        Check(Delta(a, b) < 1e-4,
            $"same control keeps stable spectral line phases across update (delta={Delta(a, b):E2})");

        MotorSynthControl shifted = control;
        shifted.PhaseAnchored = true;
        shifted.ElectricalPhaseRad = MathF.PI / 4f;
        continuous.Update(shifted);
        var phaseShifted = new float[4096 * 2];
        continuous.Render(phaseShifted);
        Check(Delta(a, phaseShifted) > 0.005,
            $"shared electrical phase changes the force-response output (delta={Delta(a, phaseShifted):E2})");

        // Dynamic block sizes: same control timeline, no discontinuity when one block is split.
        var da = new MotorAcousticForceModel(SampleRate, ForceProfile().ForceResponse);
        var db = new MotorAcousticForceModel(SampleRate, ForceProfile().ForceResponse);
        var small = new float[128 * 2];
        var large = new float[512 * 2];
        var combined = new float[512 * 2];
        da.Update(control);
        db.Update(control);
        for (int i = 0; i < 4; i++) {
            da.Render(small);
            Array.Copy(small, 0, combined, i * small.Length, small.Length);
        }
        db.Render(large);
        Check(Delta(combined, large) < 1e-4,
            $"dynamic 128/512 block timeline is sample-identical (delta={Delta(combined, large):E2})");
    }

    // ---------------------------------------------------------------------------------------------
    // R6: complex merge before capacity, preserving cancellation
    // ---------------------------------------------------------------------------------------------
    static void TestComplexCancellationBeforeCapacity() {
        var settings = new MotorAcousticForceSettings { MaxComponents = 1 };
        var model = new MotorAcousticForceModel(SampleRate, settings);
        MotorSynthControl control = Base();
        InjectFields(model, new[] {
            new MotorAcousticField { Order = 1, SpatialOrder = 4, Sequence = 1, FrequencyHz = 100f, Amplitude = 1f, PhaseRad = 0f },
            new MotorAcousticField { Order = 1, SpatialOrder = 4, Sequence = 1, FrequencyHz = 100f, Amplitude = 1f, PhaseRad = MathF.PI },
        });
        BuildForces(model, control);
        var buffer = new float[4096 * 2];
        model.Render(buffer);
        Check(model.ForceCount == 0, $"opposite complex lines merge to zero before cap (forces={model.ForceCount})");
        Check(Rms(buffer) < 1e-6, $"opposite-field cancellation yields zero output (rms={Rms(buffer):E2})");
    }

    // ---------------------------------------------------------------------------------------------
    // R7: asynchronous source is an actual three-phase comparator grid, not five fixed bands
    // ---------------------------------------------------------------------------------------------
    static void TestAsyncTwoFrequencySource() {
        var model = new MotorAcousticForceModel(SampleRate);
        model.Update(AsyncControl(fe: 30f, carrier: 300f));
        Check(model.FieldCount > 5,
            $"async source has more than five two-frequency components (fields={model.FieldCount})");
        var frequencies = new List<float>();
        for (int i = 0; i < model.FieldCount; i++) {
            frequencies.Add(model.GetField(i).FrequencyHz);
        }
        Check(frequencies.Exists(f => MathF.Abs(f - 300f) < 5f),
            "async source contains the carrier-region component");
        Check(frequencies.Exists(f => MathF.Abs(f - (300f + 30f)) < 8f)
              || frequencies.Exists(f => MathF.Abs(f - (300f - 30f)) < 8f),
            "async source contains a carrier±electrical sideband");

        var changed = new MotorAcousticForceModel(SampleRate);
        changed.Update(AsyncControl(fe: 60f, carrier: 600f));
        bool has600 = false;
        for (int i = 0; i < changed.FieldCount; i++) {
            if (MathF.Abs(changed.GetField(i).FrequencyHz - 600f) < 10f) has600 = true;
        }
        Check(has600, "async source frequencies follow the actual fc/fe operating point");
        Check(model.FieldCount != changed.FieldCount || model.GetField(0).FrequencyHz != changed.GetField(0).FrequencyHz,
            "async source is not the old fixed five-band recipe");
    }

    // ---------------------------------------------------------------------------------------------
    // Regression: low-speed PWM must retain a carrier-region line instead of only <100 Hz rumble
    // ---------------------------------------------------------------------------------------------
    static void TestLowSpeedAsyncCarrierLine() {
        var control = AsyncControl(fe: 2f, carrier: 300f);
        control.StatorVoltageV = 9.4f;
        control.AvailableFundamentalV = 0.6123724f * 600f;
        control.ModulationIndex = control.StatorVoltageV / control.AvailableFundamentalV;
        control.Rpm = 2f * 60f / 4f * 0.98f;

        var model = new MotorAcousticForceModel(SampleRate);
        float[] buffer = RenderModel(model, control, 16384);
        double rms = Rms(buffer);
        double carrier = MaxLine(buffer, 250.0, 900.0, 5.0);
        Check(rms > 5e-4,
            $"low-speed async is audible (rms={rms:G5}, forces={model.ForceCount})");
        Check(carrier > 2e-5,
            $"low-speed async retains a carrier-region line (carrier={carrier:G5}, rms={rms:G5})");
    }

    // Regression: reference B starts at ~1 km/h (fe≈0.2 Hz) and must not be silent before the
    // electrical frequency rises; the 400 Hz carrier must remain represented above the rumble.
    static void TestStartupAsyncCarrierLine() {
        var control = AsyncControl(fe: 0.2f, carrier: 400f);
        control.StatorVoltageV = 5.8f;
        control.AvailableFundamentalV = 0.6123724f * 600f;
        control.ModulationIndex = control.StatorVoltageV / control.AvailableFundamentalV;
        control.Rpm = 31.6f;

        var model = new MotorAcousticForceModel(SampleRate);
        float[] buffer = RenderModel(model, control, 16384);
        double rms = Rms(buffer);
        double carrier = MaxLine(buffer, 300.0, 900.0, 5.0);
        Check(rms > 1e-3,
            $"startup async is audible (rms={rms:G5}, forces={model.ForceCount})");
        Check(carrier > 1e-4,
            $"startup async retains a carrier-region line (carrier={carrier:G5}, rms={rms:G5})");
    }

    // Regression: the physical phase is sampled at a control timestamp, not added again on top of
    // the already integrated oscillator. Continuous control updates must therefore keep the AC
    // level, avoid a DC component and must not lock the main line to the control rate.
    static void TestContinuousPhaseClocking() {
        (double ac, double dcRatio, double controlLine, double peak, double dominant) at120 =
            RenderClocked(Base(fe: 10f), controlHz: 120f, fe: 10f);
        Check(at120.ac > 5e-3,
            $"continuous SixStep fe=10 keeps AC level (ac={at120.ac:G5}, dc={at120.dcRatio:G3})");
        Check(at120.dcRatio < 0.25,
            $"continuous SixStep fe=10 has no dominant DC offset (dc/rms={at120.dcRatio:G3})");
        Check(at120.controlLine < 0.35 * at120.peak,
            $"continuous SixStep fe=10 does not lock to the 120 Hz control rate "
            + $"(line120={at120.controlLine:G5}, peak={at120.peak:G5}, dominant={at120.dominant:F1}Hz)");

        (double ac100, double dc100, double line100, double peak100, double dominant100) =
            RenderClocked(Base(fe: 100f), controlHz: 120f, fe: 100f);
        Check(ac100 > 5e-3,
            $"continuous SixStep fe=100 keeps AC level (ac={ac100:G5}, dc={dc100:G3})");
        Check(dc100 < 0.25,
            $"continuous SixStep fe=100 has no dominant DC offset (dc/rms={dc100:G3})");
        Check(line100 < 0.35 * peak100 && Math.Abs(dominant100 - 120.0) > 10.0,
            $"continuous SixStep fe=100 keeps its electrochemical line, not the control rate "
            + $"(line120={line100:G5}, peak={peak100:G5}, dominant={dominant100:F1}Hz)");

        MotorSynthControl sync5 = Sync5Control();
        sync5.ElectricalFrequencyHz = 16f;
        sync5.Rpm = 16f * 60f / 4f * 0.98f;
        (double acSync, double dcSync, double lineSync, double peakSync, double dominantSync) =
            RenderClocked(sync5, controlHz: 120f, fe: 16f);
        Check(acSync > 5e-3,
            $"continuous sync-5 fe=16 keeps AC level (ac={acSync:G5}, dc={dcSync:G3})");
        Check(dcSync < 0.25,
            $"continuous sync-5 fe=16 has no dominant DC offset (dc/rms={dcSync:G3})");
        Check(lineSync < 0.35 * peakSync,
            $"continuous sync-5 fe=16 does not lock to the control rate "
            + $"(line120={lineSync:G5}, peak={peakSync:G5}, dominant={dominantSync:F1}Hz)");

        var at60 = RenderClocked(Base(fe: 100f), controlHz: 60f, fe: 100f);
        Check(at60.Ac > ac100 * 0.5 && at60.Ac < ac100 * 2.0,
            $"60 Hz and 120 Hz control updates agree in level (ac60={at60.Ac:G5}, ac120={ac100:G5})");
        Check(at60.ControlLine < 0.35 * at60.Peak,
            $"60 Hz control does not create a control-rate line (line60={at60.ControlLine:G5}, peak={at60.Peak:G5})");
    }

    static (double Ac, double DcRatio, double ControlLine, double Peak, double Dominant)
        RenderClocked(MotorSynthControl control, float controlHz, float fe) {
        const float seconds = 1.0f;
        int controlFrames = Math.Max(64, (int)MathF.Round(SampleRate / controlHz));
        int totalFrames = (int)(SampleRate * seconds);
        var output = new float[totalFrames * 2];
        var block = new float[controlFrames * 2];
        var model = new MotorAcousticForceModel(SampleRate);
        int writtenFrames = 0;
        while (writtenFrames < totalFrames) {
            int frames = Math.Min(controlFrames, totalFrames - writtenFrames);
            if (frames != controlFrames) {
                block = new float[frames * 2];
            }
            float time = (float)writtenFrames / SampleRate;
            control.ControlTimeSeconds = time;
            control.ElectricalPhaseRad = WrapPhase(2f * MathF.PI * fe * time + 0.2f);
            model.Update(control);
            model.Render(block);
            Array.Copy(block, 0, output, writtenFrames * 2, frames * 2);
            writtenFrames += frames;
        }

        int skip = totalFrames / 4;
        double sum = 0;
        double sumSquares = 0;
        for (int i = skip; i < totalFrames; i++) {
            double mono = 0.5 * (output[i * 2] + output[i * 2 + 1]);
            sum += mono;
            sumSquares += mono * mono;
        }
        int count = Math.Max(1, totalFrames - skip);
        double mean = sum / count;
        double ac = Math.Sqrt(Math.Max(0.0, sumSquares / count - mean * mean));
        double peak = Math.Max(ac, MaxLine(output, 20.0, 2000.0, 1.0));
        (double dominant, _) = DominantLine(output, 20.0, 2000.0, 2.0);
        double controlLine = MaxLine(output, Math.Max(20.0, controlHz - 2.0),
            controlHz + 2.0, 0.5);
        return (ac, Math.Abs(mean) / Math.Max(1e-9, ac), controlLine, peak, dominant);
    }

    static float WrapPhase(float phase) {
        float wrapped = phase % (2f * MathF.PI);
        return wrapped < 0f ? wrapped + 2f * MathF.PI : wrapped;
    }

    static (double Frequency, double Magnitude) DominantLine(float[] stereo,
        double lowHz, double highHz, double stepHz) {
        double bestFrequency = lowHz;
        double bestMagnitude = 0;
        for (double frequency = lowHz; frequency <= highHz; frequency += stepHz) {
            double magnitude = GoertzelWindowed(stereo, frequency);
            if (magnitude > bestMagnitude) {
                bestMagnitude = magnitude;
                bestFrequency = frequency;
            }
        }
        return (bestFrequency, bestMagnitude);
    }

    static double GoertzelWindowed(float[] stereo, double frequency) {
        int frames = stereo.Length / 2;
        int skip = frames / 4;
        int count = frames - skip;
        if (count <= 1) {
            return 0;
        }
        double w = 2.0 * Math.PI * frequency / SampleRate;
        double re = 0;
        double im = 0;
        for (int i = 0; i < count; i++) {
            double mono = 0.5 * (stereo[(skip + i) * 2] + stereo[(skip + i) * 2 + 1]);
            double window = 0.5 - 0.5 * Math.Cos(2.0 * Math.PI * i / (count - 1));
            double sample = mono * window;
            re += sample * Math.Cos(w * i);
            im -= sample * Math.Sin(w * i);
        }
        return Math.Sqrt(re * re + im * im) / count;
    }

    // ---------------------------------------------------------------------------------------------
    // Video-reference PWM backends: explicit routing, line-to-line waveform, actuator layer,
    // inverter Off without muting the rotary layer.
    // ---------------------------------------------------------------------------------------------
    static void TestPwmLineBackend() {
        VvvfAudioProfile profile = VvvfAudioProfile.Default;
        Check(profile.TryGetStageMap("ref_va_sync5", out VvvfAcousticMapSettings vaMap)
              && vaMap.Backend == VvvfAcousticModel.ReferencePwmLine,
            "A video stage maps route to reference_pwm_line");
        Check(profile.TryGetStageMap("ref_b_async500", out VvvfAcousticMapSettings bMap)
              && bMap.Backend == VvvfAcousticModel.ReferencePwmActuator,
            "B video stage maps route to reference_pwm_actuator");

        var synth = new VvvfMotorSynth(SampleRate, profile);
        var buffer = new float[BlockFrames * 2];
        var control = Sync5Control();
        control.AcousticMapId = "ref_va_sync5";
        control.CarrierFrequencyHz = 500f;
        control.PhaseAnchored = true;
        control.ControlTimeSeconds = 0f;
        synth.SetControl(control);
        for (int i = 0; i < 8; i++) {
            synth.Render(buffer);
        }
        Check(Rms(buffer) > 1e-3, $"PWM line backend is audible (rms={Rms(buffer):F5})");
        Check(Peak(buffer) <= 0.6f + 1e-6f,
            $"PWM line backend stays inside the hard limiter (peak={Peak(buffer):F4})");
        var longBuffer = new float[16384 * 2];
        synth.Render(longBuffer);
        Check(DcRatio(longBuffer) < 0.15,
            $"PWM line backend has no DC offset over a full electrical window (dc/rms={DcRatio(longBuffer):F4})");

        var asyncControl = AsyncControl(fe: 2f, carrier: 300f);
        asyncControl.AcousticMapId = "ref_va_async300";
        asyncControl.StatorVoltageV = 9.4f;
        asyncControl.ModulationIndex = 0.02f;
        asyncControl.SpeedKph = 2f;
        var asyncSynth = new VvvfMotorSynth(SampleRate, profile);
        var asyncBuffer = new float[16384 * 2];
        asyncSynth.SetControl(asyncControl);
        asyncSynth.Render(asyncBuffer);
        // Three-phase line-to-line SPWM cancels 1*fc at low modulation; the audible switching
        // family sits at 2*fc ± fe (598/602 Hz), and must NOT collapse to fc/4 (75 Hz) or 2*(fc/4) (150 Hz).
        double carrierLine = MaxLine(asyncBuffer, 580, 620, 1);
        double quarterCarrierBugLine = MaxLine(asyncBuffer, 65, 165, 2);
        Check(Rms(asyncBuffer) > 1e-3,
            $"low-speed PWM line backend is audible (rms={Rms(asyncBuffer):F5})");
        Check(carrierLine > 3e-4,
            $"low-speed PWM line backend retains the true 2*fc±fe switching family around 600 Hz (carrier={carrierLine:E3})");
        Check(carrierLine > 5.0 * Math.Max(quarterCarrierBugLine, 1e-9),
            $"low-speed PWM carrier advances at true fc, not fc/oversample (600Hz={carrierLine:E3}, sub={quarterCarrierBugLine:E3})");

        for (int i = 0; i < 8; i++) {
            synth.SetControl(control);
            synth.Render(buffer);
        }
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 32; i++) {
            synth.SetControl(control);
            synth.Render(buffer);
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Check(allocated <= 64, $"PWM line backend is allocation-free (allocated={allocated} bytes)");
    }

    static void TestPwmActuatorBackend() {
        VvvfAudioProfile profile = VvvfAudioProfile.Default;
        var synth = new VvvfMotorSynth(SampleRate, profile);
        var buffer = new float[16384 * 2];
        var control = AsyncControl(fe: 50f, carrier: 500f);
        control.AcousticMapId = "ref_b_async500";
        control.SpeedKph = 50f;
        control.Load01 = 0.8f;
        synth.SetControl(control);
        synth.Render(buffer);
        double actuatorLine = MaxLine(buffer, 55, 70, 1);
        Check(Rms(buffer) > 2e-3,
            $"PWM actuator backend is audible (rms={Rms(buffer):F5})");
        Check(actuatorLine > 1e-4,
            $"PWM actuator layer exposes the video reference tone (line={actuatorLine:E3})");

        var offControl = AsyncControl(fe: 50f, carrier: 500f);
        offControl.AcousticMapId = "ref_b_coast";
        offControl.SpeedKph = 50f;
        offControl.Load01 = 0.2f;
        var offSynth = new VvvfMotorSynth(SampleRate, profile);
        var offBuffer = new float[16384 * 2];
        offSynth.SetControl(offControl);
        offSynth.Render(offBuffer);
        double offActuator = MaxLine(offBuffer, 55, 70, 1);
        double offCarrier = MaxLine(offBuffer, 450, 550, 2);
        Check(Rms(offBuffer) > 0,
            $"inverter Off keeps the rotary actuator audible (rms={Rms(offBuffer):F5})");
        Check(offCarrier < 0.05 * Math.Max(1e-9, offActuator),
            $"inverter Off suppresses the carrier region (carrier={offCarrier:E3}, actuator={offActuator:E3})");
    }

    // ---------------------------------------------------------------------------------------------
    // P0/P1 audio quality regressions: true carrier rate (no fc/oversample divide), clock-offset
    // phase stability, zero-speed actuator DC silence, CarrierStep immediacy and click-free declick.
    // ---------------------------------------------------------------------------------------------
    static void TestPwmAudioQualityRegressions() {
        VvvfAudioProfile profile = VvvfAudioProfile.Default;

        // 1. True async carrier rate with oversample=4: fc=500 Hz, fe=20 Hz -> 2*fc±fe (980/1020 Hz)
        //    must dominate over the buggy fc/4 (125 Hz) and 2*(fc/4) (250 Hz) bins.
        var carrierSynth = new VvvfMotorSynth(SampleRate, profile);
        var async500 = AsyncControl(fe: 20f, carrier: 500f);
        async500.AcousticMapId = "ref_va_async300";
        async500.CarrierFrequencyHz = 500f;
        async500.ModulationIndex = 0.25f;
        var asyncBuf = new float[24000 * 2];
        carrierSynth.SetControl(async500);
        carrierSynth.Render(asyncBuf);
        double true2Fc = MaxLine(asyncBuf, 960, 1040, 2);
        double bugQuarter = MaxLine(asyncBuf, 110, 270, 2);
        Check(true2Fc > 5e-3,
            $"PWM async 500 Hz renders strong 2*fc±fe (980/1020 Hz) sidebands (mag={true2Fc:E3})");
        Check(true2Fc > 8.0 * Math.Max(bugQuarter, 1e-9),
            $"PWM async 500 Hz has no fc/4 sub-harmonic bug (1kHz={true2Fc:E3}, sub={bugQuarter:E3})");

        // 2. Large simulation-clock offset (e.g. voice started at t=42.5 s) + 120 Hz repeated
        //    snapshots must NOT snap electrical phase or inject 60 Hz buzz into sync-5 output.
        var offsetSynth = new VvvfMotorSynth(SampleRate, profile);
        var syncCtrl = Sync5Control();
        syncCtrl.AcousticMapId = "ref_va_sync5";
        syncCtrl.ElectricalFrequencyHz = 70f;
        syncCtrl.CarrierFrequencyHz = 350f;
        syncCtrl.ModulationIndex = 0.85f;
        syncCtrl.PhaseAnchored = true;
        const int blockFrames = 400; // 120 Hz render blocks reading 60 Hz physics snapshots
        var block = new float[blockFrames * 2];
        var clockedOut = new float[48000 * 2];
        int written = 0;
        float baseSimTime = 42.5f;
        int tick = 0;
        while (written < 48000) {
            int frames = Math.Min(blockFrames, 48000 - written);
            int physStep = tick / 2; // repeat each 60 Hz snapshot across two 120 Hz render ticks
            float physTime = baseSimTime + physStep / 60f;
            syncCtrl.ControlTimeSeconds = physTime;
            syncCtrl.ElectricalPhaseRad = WrapPhase(2f * MathF.PI * 70f * physTime);
            offsetSynth.SetControl(syncCtrl);
            offsetSynth.Render(block.AsSpan(0, frames * 2));
            Array.Copy(block, 0, clockedOut, written * 2, frames * 2);
            written += frames;
            tick++;
        }
        double syncFundamental = MaxLine(clockedOut, 65, 75, 1);
        double buzz60 = MaxLine(clockedOut, 58, 62, 0.5);
        double maxClockedStep = MaxConsecutiveDiff(clockedOut, 8000);
        Check(syncFundamental > 1e-2,
            $"clock-offset sync-5 keeps clear fundamental (mag={syncFundamental:E3})");
        Check(buzz60 < 0.15 * Math.Max(syncFundamental, 1e-9),
            $"clock-offset sync-5 has no 60 Hz phase-snap buzz (60Hz={buzz60:E3}, fund={syncFundamental:E3})");
        Check(maxClockedStep < 0.08,
            $"clock-offset sync-5 stays smooth without phase-jump clicks (maxStep={maxClockedStep:F4})");

        // 3. Actuator at 0 km/h produces exact silence (no static phase-offset DC step).
        var idleActSynth = new VvvfMotorSynth(SampleRate, profile);
        var idleCoast = AsyncControl(fe: 0f, carrier: 0f);
        idleCoast.AcousticMapId = "ref_b_coast";
        idleCoast.SpeedKph = 0f;
        idleCoast.Rpm = 0f;
        idleCoast.CarrierAvailable = false;
        var idleBuf = new float[4096 * 2];
        idleActSynth.SetControl(idleCoast);
        idleActSynth.Render(idleBuf);
        Check(Peak(idleBuf) < 1e-5,
            $"standstill actuator/coast emits no DC offset or residual buzz (peak={Peak(idleBuf):E3})");

        // 4. Stage/map switch declick must be C1-smooth (never the inverted sawtooth 1->0 cliff).
        //    Test both LegacySpectral and ReferencePwmActuator across a stage switch.
        var legSynth = new VvvfMotorSynth(SampleRate, profile);
        var legA = AsyncControl(fe: 60f, carrier: 3000f);
        legA.AcousticMapId = "traction_async";
        legA.ModulationKind = ModulationKind.LegacyCarrier;
        legA.Pattern = null;
        var legB = legA with { AcousticMapId = "traction_sync15", CarrierFrequencyHz = 900f };
        var legWarm = new float[12000 * 2];
        legSynth.SetControl(legA);
        legSynth.Render(legWarm);
        double legSteadyStep = MaxConsecutiveDiff(legWarm, 4000);
        var legSwitch = new float[2048 * 2];
        legSynth.SetControl(legB);
        legSynth.Render(legSwitch);
        // Check seam between last sample of legWarm and first sample of legSwitch plus full switch window.
        double legSeamDiff = Math.Abs(legSwitch[0] - legWarm[^2]);
        double legSwitchStep = Math.Max(legSeamDiff, MaxConsecutiveDiff(legSwitch, 0));
        Check(legSwitchStep <= Math.Max(2.5 * legSteadyStep, 0.08),
            $"legacy stage switch has no declick cliff (switchStep={legSwitchStep:F4}, steady={legSteadyStep:F4})");

        var pwmSwitchSynth = new VvvfMotorSynth(SampleRate, profile);
        var pwmA = AsyncControl(fe: 70f, carrier: 350f);
        pwmA.AcousticMapId = "ref_b_taper";
        pwmA.SpeedKph = 32.9f;
        pwmA.ModulationIndex = 0.8f;
        var pwmB = Sync5Control();
        pwmB.AcousticMapId = "ref_b_sync5";
        pwmB.ElectricalFrequencyHz = 70f;
        pwmB.CarrierFrequencyHz = 350f;
        pwmB.SpeedKph = 33.1f;
        pwmB.ModulationIndex = 0.8f;
        var pwmWarm = new float[12000 * 2];
        pwmSwitchSynth.SetControl(pwmA);
        pwmSwitchSynth.Render(pwmWarm);
        double pwmSteadyStep = MaxConsecutiveDiff(pwmWarm, 4000);
        var pwmSwitch = new float[2048 * 2];
        pwmSwitchSynth.SetControl(pwmB);
        pwmSwitchSynth.Render(pwmSwitch);
        double pwmSeamDiff = Math.Abs(pwmSwitch[0] - pwmWarm[^2]);
        double pwmSwitchStep = Math.Max(pwmSeamDiff, MaxConsecutiveDiff(pwmSwitch, 0));
        Check(pwmSwitchStep <= Math.Max(2.5 * pwmSteadyStep, 0.08),
            $"PWM stage switch has no declick cliff (switchStep={pwmSwitchStep:F4}, steady={pwmSteadyStep:F4})");

        // 5. Coasting with active coast-regen torque (bydbus5 throttle released at speed):
        //    must produce both audible mid-band mechanical/gear whine AND a moderate regen VVVF
        //    inverter switching layer (around 2*fc = 800 Hz), while staying quiet at <3.3 km/h Off.
        var coastRegenSynth = new VvvfMotorSynth(SampleRate, profile);
        var coastRegen = AsyncControl(fe: 70f, carrier: 400f);
        coastRegen.AcousticMapId = "ref_b_coast";
        coastRegen.OperatingMode = ElectricOperatingMode.Coasting;
        coastRegen.Driving = false;
        coastRegen.Regenerating = true;
        coastRegen.Coasting = true;
        coastRegen.Slip = -0.02f;
        coastRegen.Load01 = 0.32f;
        coastRegen.SpeedKph = 35f;
        coastRegen.ModulationIndex = 0.65f;
        var coastRegenBuf = new float[24000 * 2];
        coastRegenSynth.SetControl(coastRegen);
        coastRegenSynth.Render(coastRegenBuf);
        double gearMidBand = MaxLine(coastRegenBuf, 240, 520, 2); // 6x/11x gear mesh (~260 / 477 Hz)
        double coastRegenInverter = MaxLine(coastRegenBuf, 710, 890, 2); // 2*fc ± fe (730 / 870 Hz)
        Check(Rms(coastRegenBuf) > 0.02,
            $"bydbus5 coast-regen stays clearly audible (rms={Rms(coastRegenBuf):F4})");
        Check(gearMidBand > 1e-3,
            $"bydbus5 coast-regen has audible mid-band mechanical/gear whine (gear={gearMidBand:E3})");
        Check(coastRegenInverter > 2e-3,
            $"bydbus5 coast-regen retains a moderate regen VVVF switching sound (inv={coastRegenInverter:E3})");
    }

    static double MaxConsecutiveDiff(float[] stereo, int startFrame) {
        int frames = stereo.Length / 2;
        double max = 0.0;
        for (int f = Math.Max(1, startFrame); f < frames; f++) {
            double dL = Math.Abs(stereo[f * 2] - stereo[(f - 1) * 2]);
            double dR = Math.Abs(stereo[f * 2 + 1] - stereo[(f - 1) * 2 + 1]);
            if (dL > max) max = dL;
            if (dR > max) max = dR;
        }
        return max;
    }

    static double Peak(float[] stereo) {
        double peak = 0;
        for (int i = 0; i < stereo.Length; i++) {
            peak = Math.Max(peak, Math.Abs(stereo[i]));
        }
        return peak;
    }

    static double DcRatio(float[] stereo) {
        double sum = 0;
        for (int i = 0; i < stereo.Length; i++) {
            sum += stereo[i];
        }
        double mean = sum / Math.Max(1, stereo.Length);
        return Math.Abs(mean) / Math.Max(1e-12, Rms(stereo));
    }

    // ---------------------------------------------------------------------------------------------
    // Regression: a changing fe with the same stable source identity must not restart the envelope
    // ---------------------------------------------------------------------------------------------
    static void TestSweepDoesNotRestartEnvelope() {
        var model = new MotorAcousticForceModel(SampleRate);
        var control = Base(fe: 100f);
        var block = new float[1024 * 2];
        double first = 0;
        for (int i = 0; i < 40; i++) {
            control.ElectricalFrequencyHz = 100f + i * 0.05f;
            control.Rpm = control.ElectricalFrequencyHz * 60f / 4f * 0.98f;
            model.Update(control);
            model.Render(block);
            if (i == 20) {
                first = Rms(block);
            }
        }
        double last = Rms(block);
        Check(first > 1e-5 && last > first * 0.5,
            $"slow fe sweep keeps the force envelope (first={first:G5}, last={last:G5})");
    }

    // ---------------------------------------------------------------------------------------------
    // Regression: high-speed SixStep must not collapse to a single low-frequency rumble
    // ---------------------------------------------------------------------------------------------
    static void TestSixStepHighSpeedHasMidHighContent() {
        var model = new MotorAcousticForceModel(SampleRate);
        float[] buffer = RenderModel(model, Base(fe: 100f), 16384);
        double fundamental = MaxLine(buffer, 90.0, 110.0, 1.0);
        double midHigh = MaxLine(buffer, 500.0, 2000.0, 10.0);
        Check(midHigh > fundamental * 0.02,
            $"SixStep has mid/high force content (midHigh={midHigh:G5}, fundamental={fundamental:G5})");
    }

    // ---------------------------------------------------------------------------------------------
    // R2/R8: zero-order breathing mode and modal frequency response
    // ---------------------------------------------------------------------------------------------
    static void TestZeroOrderBreathingMode() {
        var settings = new MotorAcousticForceSettings {
            Modes = Array.AsReadOnly(new[] {
                new MotorStructuralModeSettings { SpatialOrder = 0, FrequencyHz = 200f, Q = 3f, Gain = 0.7f, Radiation = 0.6f },
                new MotorStructuralModeSettings { SpatialOrder = 8, FrequencyHz = 320f, Q = 4f, Gain = 0.5f, Radiation = 0.5f },
            }),
        };
        var model = new MotorAcousticForceModel(SampleRate, settings);
        InjectFields(model, new[] {
            new MotorAcousticField { Order = 1, SpatialOrder = 4, Sequence = 1, FrequencyHz = 100f, Amplitude = 1f, PhaseRad = 0f },
            new MotorAcousticField { Order = 5, SpatialOrder = 4, Sequence = -1, FrequencyHz = 500f, Amplitude = 0.2f, PhaseRad = 0f },
        });
        BuildForces(model, Base());
        bool zero = false;
        for (int i = 0; i < model.ForceCount; i++) {
            MotorAcousticForce force = model.GetForce(i);
            zero |= force.SpatialOrder == 0;
        }
        Check(zero, "force spectrum includes a spatial-order-zero breathing component");
        Check(model.GetMode(0).SpatialOrder == 0, "structural configuration accepts spatial order 0");
    }

    static void TestModeFrequencyResponse() {
        var model = new MotorAcousticForceModel(SampleRate);
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        object[] modes = (object[])typeof(MotorAcousticForceModel).GetField("_modes", flags)!
            .GetValue(model)!;
        Check(modes.Length >= 1, "modal filter array is present");
        object mode = modes[0];
        float frequency = model.GetMode(0).FrequencyHz;
        MethodInfo process = mode.GetType().GetMethod("Process")!;
        double center = MeasureMode(process, mode, frequency);
        double off = MeasureMode(process, mode, Math.Min(frequency * 2f, 8000f));
        Check(center > off * 1.2,
            $"fixed modal filter peaks at its configured frequency (center={center:F5}, off={off:F5})");
    }

    static double MeasureMode(MethodInfo process, object mode, float frequency) {
        double sum = 0;
        const int samples = 8192;
        for (int i = 0; i < samples; i++) {
            double input = Math.Sin(2.0 * Math.PI * frequency * i / SampleRate);
            double output = (double)process.Invoke(mode, new object[] { input })!;
            if (i > samples / 2) sum += output * output;
        }
        return Math.Sqrt(sum / (samples / 2.0));
    }

    // ---------------------------------------------------------------------------------------------
    // Output/real-time requirements
    // ---------------------------------------------------------------------------------------------
    static void TestForceRenderFiniteLimitedAndAllocationFree() {
        var synth = new VvvfMotorSynth(SampleRate, ForceProfile());
        MotorSynthControl control = Base();
        var buffer = new float[BlockFrames * 2];
        double sum = 0;
        float peak = 0;
        for (int block = 0; block < 64; block++) {
            synth.SetControl(control);
            synth.Render(buffer);
            for (int i = 0; i < buffer.Length; i++) {
                sum += buffer[i] * (double)buffer[i];
                peak = MathF.Max(peak, MathF.Abs(buffer[i]));
                if (!float.IsFinite(buffer[i])) {
                    Check(false, $"force-response sample at block {block} is finite");
                    return;
                }
            }
        }
        Check(Math.Sqrt(sum / (64.0 * buffer.Length)) > 1e-3, "force-response output is audible");
        Check(peak <= 0.6f + 1e-6f, $"force-response output stays in the hard limiter (peak={peak:F4})");

        for (int i = 0; i < 8; i++) {
            synth.SetControl(control);
            synth.Render(buffer);
        }
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 32; i++) {
            synth.SetControl(control);
            synth.Render(buffer);
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Check(allocated <= 64,
            $"force-response SetControl/Render is allocation-free (allocated={allocated} bytes)");
    }

    static void TestDynamicBlockConsistency() {
        var controlA = Base();
        var controlB = FoldControl();
        var synth = new VvvfMotorSynth(SampleRate, ForceProfile());
        var small = new float[128 * 2];
        var large = new float[512 * 2];
        synth.SetControl(controlA);
        synth.Render(small);
        synth.SetControl(controlB);
        synth.Render(small);
        var tail = new float[256 * 2];
        synth.Render(tail);
        bool finite = true;
        for (int i = 0; i < tail.Length; i++) finite &= float.IsFinite(tail[i]);
        Check(finite, "dynamic SixStep→fold control produces finite samples");
        Check(Rms(tail) > 0, "dynamic pattern transition keeps an audible structural tail");

        var legacy = new VvvfMotorSynth(SampleRate, VvvfAudioProfile.Default with {
            AcousticModel = VvvfAcousticModel.LegacySpectral,
        });
        legacy.SetControl(controlA);
        legacy.Render(large);
        Check(Rms(large) > 0, "legacy_spectral remains selectable and audible");
    }

    static void TestLegacyPathStillSelectable() {
        VvvfAudioProfile profile = VvvfAudioProfile.Default with {
            AcousticModel = VvvfAcousticModel.LegacySpectral,
        };
        var synth = new VvvfMotorSynth(SampleRate, profile);
        var buffer = new float[BlockFrames * 2];
        synth.SetControl(Base());
        synth.Render(buffer);
        Check(Rms(buffer) > 0, "legacy spectral backend remains intact");
    }

    // ---------------------------------------------------------------------------------------------
    // Artifacts: fixtures, old/new matched loudness, layered spectra
    // ---------------------------------------------------------------------------------------------
    static void ExportArtifactsIfRequested() {
        if (Environment.GetEnvironmentVariable("BUSDRIVER_VVVF_FORCE_EXPORT") != "1") {
            Console.WriteLine("[force-audio] artifact export disabled "
                              + "(set BUSDRIVER_VVVF_FORCE_EXPORT=1 to write WAV/CSV)");
            return;
        }
        string directory = Path.Combine("artifacts", "vvvf-acoustic");
        Directory.CreateDirectory(directory);
        var fixtures = new (string Name, MotorSynthControl Control)[] {
            ("async", AsyncControl()),
            ("sync3", Base(ModulationReference.BuildSynchronousPwm(3), 50f, 1000f,
                MotorModulationMode.SynchronousPwm, ModulationKind.SynchronousPwm,
                "ref_a_sync3", 150f)),
            ("fold", FoldControl(20f * MathF.PI / 180f)),
            ("sixstep", Base()),
        };
        foreach ((string name, MotorSynthControl control) in fixtures) {
            float[] legacy = RenderFixture(VvvfAudioProfile.Default, control);
            float[] force = RenderFixture(ForceProfile(), control);
            double legacyRms = Rms(legacy);
            double forceRms = Rms(force);
            float gain = (float)(forceRms > 1e-9 ? legacyRms / forceRms : 0.0);
            var matched = new float[force.Length];
            for (int i = 0; i < force.Length; i++) matched[i] = force[i] * gain;
            WriteWav(Path.Combine(directory, $"{name}_legacy.wav"), legacy);
            WriteWav(Path.Combine(directory, $"{name}_force_raw.wav"), force);
            WriteWav(Path.Combine(directory, $"{name}_force_matched.wav"), matched);
            WriteLayers(Path.Combine(directory, $"{name}_layers.csv"), control, legacy, matched);
            Console.WriteLine($"[force-audio] {name}: legacy rms={legacyRms:F5}, force rms={forceRms:F5}, "
                              + $"matched gain={gain:F3}");
        }
    }

    static float[] RenderFixture(VvvfAudioProfile profile, MotorSynthControl control) {
        const int seconds = 2;
        var synth = new VvvfMotorSynth(SampleRate, profile);
        var output = new float[SampleRate * seconds * 2];
        var block = new float[BlockFrames * 2];
        int written = 0;
        while (written < output.Length) {
            synth.SetControl(control);
            synth.Render(block);
            Array.Copy(block, 0, output, written, block.Length);
            written += block.Length;
        }
        return output;
    }

    static void WriteLayers(string path, MotorSynthControl control, float[] legacy, float[] force) {
        var model = new MotorAcousticForceModel(SampleRate);
        model.Update(control);
        using var writer = new StreamWriter(path);
        writer.WriteLine("layer,index,order,spatial,sequence,frequency_hz,voltage_amp,current_amp,field_amp,phase_rad");
        for (int i = 0; i < model.FieldCount; i++) {
            MotorAcousticField field = model.GetField(i);
            writer.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"field,{i},{field.Order},{field.SpatialOrder},{field.Sequence},{field.FrequencyHz:F4},"
                + $"{field.VoltageAmplitude:F6},{field.CurrentAmplitude:F6},{field.Amplitude:F6},{field.PhaseRad:F6}"));
        }
        for (int i = 0; i < model.ForceCount; i++) {
            MotorAcousticForce forcePoint = model.GetForce(i);
            writer.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"force,{i},0,{forcePoint.SpatialOrder},0,{forcePoint.FrequencyHz:F4},"
                + $"0,0,{forcePoint.Amplitude:F6},{forcePoint.PhaseRad:F6}"));
        }
        writer.WriteLine("layer,index,order,spatial,sequence,frequency_hz,voltage_amp,current_amp,field_amp,phase_rad");
        for (int hz = 20; hz <= 2000; hz += 10) {
            writer.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"spectrum,{hz},0,0,0,{hz},{Goertzel(legacy, hz):F6},0,{Goertzel(force, hz):F6},0"));
        }
    }

    static double MaxLine(float[] stereo, double lowHz, double highHz, double stepHz) {
        int frames = stereo.Length / 2;
        int skip = Math.Min(frames / 4, 2048);
        int count = frames - skip;
        if (count <= 1) {
            return 0;
        }

        double best = 0;
        for (double frequency = lowHz; frequency <= highHz; frequency += stepHz) {
            double w = 2.0 * Math.PI * frequency / SampleRate;
            double re = 0;
            double im = 0;
            for (int i = 0; i < count; i++) {
                double mono = 0.5 * (stereo[(skip + i) * 2] + stereo[(skip + i) * 2 + 1]);
                double window = 0.5 - 0.5 * Math.Cos(2.0 * Math.PI * i / (count - 1));
                double sample = mono * window;
                re += sample * Math.Cos(w * i);
                im -= sample * Math.Sin(w * i);
            }
            best = Math.Max(best, Math.Sqrt(re * re + im * im) / count);
        }
        return best;
    }

    static double Goertzel(float[] stereo, double frequency) {
        double w = 2.0 * Math.PI * frequency / SampleRate;
        double coefficient = 2.0 * Math.Cos(w);
        double s0 = 0, s1 = 0, s2 = 0;
        int frames = stereo.Length / 2;
        for (int i = 0; i < frames; i++) {
            s0 = stereo[i * 2] + coefficient * s1 - s2;
            s2 = s1;
            s1 = s0;
        }
        return Math.Sqrt(Math.Max(0, s1 * s1 + s2 * s2 - coefficient * s1 * s2)) / frames;
    }

    static void WriteWav(string path, float[] stereo) {
        int frames = stereo.Length / 2;
        using var stream = File.Create(path);
        using var writer = new BinaryWriter(stream);
        int dataBytes = frames * 2 * 2;
        writer.Write(new[] { (byte)'R', (byte)'I', (byte)'F', (byte)'F' });
        writer.Write(36 + dataBytes);
        writer.Write(new[] { (byte)'W', (byte)'A', (byte)'V', (byte)'E' });
        writer.Write(new[] { (byte)'f', (byte)'m', (byte)'t', (byte)' ' });
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)2);
        writer.Write(SampleRate);
        writer.Write(SampleRate * 2 * 2);
        writer.Write((short)4);
        writer.Write((short)16);
        writer.Write(new[] { (byte)'d', (byte)'a', (byte)'t', (byte)'a' });
        writer.Write(dataBytes);
        for (int i = 0; i < stereo.Length; i++) {
            writer.Write((short)MathF.Round(Math.Clamp(stereo[i], -1f, 1f) * 32767f));
        }
    }

    static void Check(bool condition, string message) {
        _checks++;
        if (condition) {
            Console.WriteLine($"check {message}: PASS");
            return;
        }
        _failures++;
        Console.WriteLine($"VvvfAcousticForceTests CHECK FAILED: {message}");
    }
}
