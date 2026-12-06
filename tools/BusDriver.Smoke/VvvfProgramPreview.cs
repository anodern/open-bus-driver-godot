using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using BusDriver.Core.Audio;
using BusDriver.Core.Vehicle.Powertrain;
using BusDriver.Core.Vfs;

namespace BusDriver.Smoke;

/// <summary>
/// TP7 audition/evidence tool: runs a real committed reference program through the real
/// <see cref="ElectrifiedPowertrainController"/> (profile-selected motor, battery, drivetrain) and the
/// real <see cref="VvvfMotorSynth"/>, then exports deterministic artifacts under gitignored
/// <c>artifacts/vvvf-program/</c>:
/// <list type="bullet">
/// <item>48 kHz stereo 16-bit WAV of the motoring → coast → regenerating audition sequence,</item>
/// <item>audio spectrum CSV per stage window,</item>
/// <item>per-fixed-tick stage/limit timeline CSV (axis value, requested/effective stage, pattern,
/// pulses, edges, carrier, fold, voltage capability, limit reason, energy residual),</item>
/// <item>ideal three-phase waveform CSV (Sa/Sb/Sc/Vab/Vbc/Vca at high sample rate) for the selected
/// program's reference patterns,</item>
/// <item>ideal flux trajectory CSV (integrals of Vab/Vbc; explicitly no R/saturation model),</item>
/// <item>simple SVG line plots of the ideal waveform and flux trajectory.</item>
/// </list>
///
/// <para><b>Selection</b>: <c>--program &lt;id&gt;</c> or <c>BUSDRIVER_DRIVE_PROGRAM</c>; default
/// <c>reference_multisync_fold</c>. The motor/profile comes from the catalog binding that references
/// the program, so no demonstration carrier range, DC-bus voltage, base frequency or pole-pair
/// constants are hardcoded. Program B (<c>reference_async_curve_onepulse</c>) gets the screenshot
/// trajectory with the intentional 27.5 km/h 500→175 Hz carrier step; other (legacy dev) programs fall
/// back to a generic electrical-frequency sweep so they keep working.</para>
///
/// <para><b>Determinism</b>: physics advances on a fixed tick independent of the audio block; the tool
/// reruns the physics with a different audio block and asserts the stage timeline, carriers,
/// schedule/physics trajectory and transitions are unchanged. The WAV and CSV exports are
/// sample-deterministic for a given program.</para>
/// </summary>
internal static class VvvfProgramPreview {
    const int SampleRate = 48000;
    const float PhysicsDt = 1f / 120f;
    const int DefaultBlockFrames = 256;
    const int AlternateBlockFrames = 480;
    const float MaxStepBound = 0.5f;
    const float MinStageWindowSeconds = 0.15f;
    const int WaveformSamplesPerCycle = 1024;

    static int _checks;
    static int _failures;

    public static int Run(string[] args) {
        _checks = 0;
        _failures = 0;
        Console.WriteLine("== VVVF reference-program preview (TP7 audition/evidence) ==");

        DirectoryFs? vfs = ModulationTestSupport.ConfigVfs();
        Check(vfs != null, "repository config VFS is available");
        if (vfs == null) {
            return Finish();
        }

        string? programId = ResolveProgramSelection(args, out string selectionNote);
        if (programId == null) {
            return Finish();
        }

        Console.WriteLine($"program selection: {selectionNote}");
        CompiledTractionProgram? program = ModulationTestSupport.LoadProgram(programId,
            out DriveProgramStatus status, out string programMessage);
        Check(program != null && status == DriveProgramStatus.Loaded,
            $"selected program '{programId}' loads through the config VFS " +
            $"(status={status}, message='{programMessage}')");
        if (program == null) {
            return Finish();
        }

        ElectricPowertrainDefinition definition = ModulationTestSupport.DefinitionFor(programId, program,
            DriveProgramStatus.Loaded, programMessage);
        InductionMotorDefinition induction = definition.Motor.Induction ?? new InductionMotorDefinition();
        PowertrainProfileBinding? binding = ModulationTestSupport.BindingByProgram(programId);
        VvvfAudioProfile audioProfile = VvvfAudioProfileLoader.Load(vfs, out string audioStatus);
        string? modelOverride = Environment.GetEnvironmentVariable("BUSDRIVER_ACOUSTIC_MODEL_OVERRIDE");
        if (string.Equals(modelOverride, "legacy", StringComparison.OrdinalIgnoreCase)
            || string.Equals(modelOverride, "legacy_spectral", StringComparison.OrdinalIgnoreCase)) {
            audioProfile = audioProfile with { AcousticModel = VvvfAcousticModel.LegacySpectral };
        } else if (string.Equals(modelOverride, "force", StringComparison.OrdinalIgnoreCase)
                   || string.Equals(modelOverride, "force_response_v1", StringComparison.OrdinalIgnoreCase)) {
            audioProfile = audioProfile with { AcousticModel = VvvfAcousticModel.ForceResponseV1 };
        }

        Console.WriteLine($"profile: {(binding?.Id ?? "<fallback>")} " +
                          $"({binding?.VehicleStem ?? "n/a"}), program: {program.Id} " +
                          $"(revision {program.Revision:X8}, schema {program.SchemaVersion}, " +
                          $"{program.StageCount} stages)");
        Console.WriteLine($"hardware: pole pairs {induction.PolePairs}, base {induction.BaseFrequencyHz:F1} Hz, " +
                          $"base {induction.BaseVoltageV:F0} V, carrier " +
                          $"[{induction.CarrierMinHz:F0}, {induction.CarrierMaxHz:F0}] Hz, " +
                          $"dc bus nominal {induction.DcBusNominalV:F0} V");
        Console.WriteLine($"schedule axis: {program.ScheduleAxis} ({program.ScheduleUnit})");
        Console.WriteLine($"audio profile: {audioStatus} (stage maps: {audioProfile.StageMaps.Count})");

        List<PreviewTrajectorySegment> trajectory = BuildTrajectory(program, definition);
        float duration = trajectory.Sum(segment => segment.Seconds);
        Console.WriteLine($"trajectory: {duration:F2} s, fixed physics tick {PhysicsDt * 1000f:F2} ms, " +
                          $"audio block {DefaultBlockFrames} frames " +
                          $"(alternate {AlternateBlockFrames} frames for the block-independence check)");

        string artifactDirectory = ResolveArtifactDirectory(out string artifactSource);
        try {
            Directory.CreateDirectory(artifactDirectory);
        } catch (Exception exception) {
            Check(false, $"artifact directory creatable ('{artifactDirectory}'): " +
                         $"{exception.GetType().Name}: {exception.Message}");
            return Finish();
        }

        Console.WriteLine($"artifact dir ({artifactSource}): {artifactDirectory}");

        PreviewRun first;
        PreviewRun second;
        try {
            first = Simulate(program, definition, audioProfile, trajectory, DefaultBlockFrames,
                renderAudio: true);
            second = Simulate(program, definition, null, trajectory, AlternateBlockFrames,
                renderAudio: false);
        } catch (Exception exception) {
            Check(false, $"simulation/render completed: {exception.GetType().Name}: {exception.Message}");
            return Finish();
        }

        ValidateBlockIndependence(first, second);
        ValidateSignal(first, program);
        ValidateTimeline(first, program);

        string wavPath = ArtifactPath(artifactDirectory, program, "preview.wav");
        string spectrumPath = ArtifactPath(artifactDirectory, program, "spectrum.csv");
        string timelinePath = ArtifactPath(artifactDirectory, program, "timeline.csv");
        string waveformPath = ArtifactPath(artifactDirectory, program, "waveform.csv");
        string fluxPath = ArtifactPath(artifactDirectory, program, "flux.csv");
        string waveformSvgPath = ArtifactPath(artifactDirectory, program, "waveform.svg");
        string fluxSvgPath = ArtifactPath(artifactDirectory, program, "flux.svg");

        WriteWav(wavPath, first.Audio, out int framesWritten);
        WriteWavValidation(wavPath, framesWritten);
        WriteSpectrum(spectrumPath, first, program, audioProfile);
        WriteTimeline(timelinePath, first, program);
        List<ExportedPattern> exported = CollectExportPatterns(program);
        WriteWaveformCsv(waveformPath, exported);
        WriteFluxCsv(fluxPath, exported);
        WriteWaveformSvg(waveformSvgPath, exported);
        WriteFluxSvg(fluxSvgPath, exported);
        PrintStageWindows(first, program);
        PrintArtifacts(wavPath, spectrumPath, timelinePath, waveformPath, fluxPath, waveformSvgPath,
            fluxSvgPath);
        PrintRunSummary(first, second, program);

        Console.WriteLine("commands:");
        Console.WriteLine($"  dotnet run --project tools/BusDriver.Smoke -- --vvvf-program-preview " +
                          $"--program {program.Id}");
        Console.WriteLine($"  $env:BUSDRIVER_DRIVE_PROGRAM='{program.Id}'; " +
                          "dotnet run --project tools/BusDriver.Smoke -- --vvvf-program-preview");
        return Finish();
    }

    static int Finish() {
        Console.WriteLine($"VvvfProgramPreview: {_checks} checks, {_failures} failures");
        bool pass = _failures == 0;
        Console.WriteLine(pass ? "VvvfProgramPreview PASS" : "VvvfProgramPreview FAIL");
        return pass ? 0 : 1;
    }

    // ---------------------------------------------------------------------------------------------
    // Selection / trajectory
    // ---------------------------------------------------------------------------------------------

    static string? ResolveProgramSelection(string[] args, out string note) {
        string? argument = null;
        for (int i = 1; i < args.Length; i++) {
            if (args[i] == "--program" && i + 1 < args.Length) {
                argument = args[i + 1];
                break;
            }

            if (args[i].StartsWith("--program=", StringComparison.Ordinal)) {
                argument = args[i]["--program=".Length..];
                break;
            }
        }

        if (!string.IsNullOrWhiteSpace(argument)) {
            note = $"--program {argument.Trim()}";
            return argument.Trim();
        }

        string? env = Environment.GetEnvironmentVariable(
            TractionProgramLoader.ProgramOverrideEnvVariable);
        string resolved = TractionProgramLoader.ResolveProgramId(ModulationTestSupport.ProgramA, env,
            out bool disabled, out string envNote);
        if (disabled || resolved.Length == 0) {
            Check(false, $"a reference program is required for the preview (env '{env}'); " +
                         "pass --program <id>");
            note = envNote;
            return null;
        }

        note = string.IsNullOrEmpty(env)
            ? $"default reference program '{resolved}'"
            : $"{envNote} (resolved '{resolved}')";
        return resolved;
    }

    sealed class PreviewTrajectorySegment {
        public float Seconds;
        public float StartSpeedKph;
        public float EndSpeedKph;
        public float Throttle;
        public float Brake;
        public string Label = "";
    }

    static List<PreviewTrajectorySegment> BuildTrajectory(CompiledTractionProgram program,
                                                          ElectricPowertrainDefinition definition) {
        if (program.ScheduleAxis == TractionScheduleAxis.VehicleSpeedKphAbs) {
            return BuildSpeedScheduledTrajectory();
        }

        // Electrical-frequency scheduled programs (reference A and the legacy dev programs): sweep the
        // driven axle speed up to a point above the highest finite motoring threshold.
        float topSchedule = 0f;
        foreach (TractionEntryRegion region in program.GetBranch(TractionBranchKind.Motoring).EntryRegions) {
            if (float.IsFinite(region.MaxElectricalHz)) {
                topSchedule = MathF.Max(topSchedule, region.MaxElectricalHz);
            }
        }

        if (!(topSchedule > 0f)) {
            topSchedule = 120f;
        }

        InductionMotorDefinition induction = definition.Motor.Induction ?? new InductionMotorDefinition();
        int polePairs = Math.Max(1, induction.PolePairs);
        float reduction = definition.Drivetrain.ReductionRatio > 0f ? definition.Drivetrain.ReductionRatio : 1f;
        float wheelRadius = definition.Drivetrain.WheelRadiusM > 0f ? definition.Drivetrain.WheelRadiusM : 0.5f;
        float targetElectricalHz = topSchedule * 1.15f;
        float rotorHz = targetElectricalHz * 0.97f;
        float motorOmega = rotorHz * 2f * MathF.PI / polePairs;
        float speedMs = motorOmega / reduction * wheelRadius;
        float topSpeedKph = MathF.Max(5f, speedMs * 3.6f);

        return new List<PreviewTrajectorySegment> {
            new() {
                Seconds = 0.25f, StartSpeedKph = 1f, EndSpeedKph = 1f, Throttle = 0.4f,
                Label = "standstill/creep",
            },
            new() {
                Seconds = 6.0f, StartSpeedKph = 1f, EndSpeedKph = topSpeedKph, Throttle = 0.6f,
                Label = "motoring sweep",
            },
            new() {
                Seconds = 2.0f, StartSpeedKph = topSpeedKph, EndSpeedKph = topSpeedKph, Throttle = 0.6f,
                Label = "motoring hold",
            },
            new() {
                Seconds = 1.5f, StartSpeedKph = topSpeedKph, EndSpeedKph = topSpeedKph, Throttle = 0f,
                Label = "coast",
            },
            new() {
                Seconds = 2.5f, StartSpeedKph = topSpeedKph, EndSpeedKph = topSpeedKph * 0.45f,
                Throttle = 0f, Brake = 0.6f, Label = "regenerating",
            },
        };
    }

    /// <summary>
    /// Program-B screenshot fixture trajectory: key speeds dwell exactly where the reference table
    /// defines interesting carrier values (450 Hz at 3.4 km/h, 175 at 27.5, 281.5 at 27.65, 369 at
    /// 30.4, the 350 Hz taper end at 33), then the six-step terminal above 44 km/h.
    /// </summary>
    static List<PreviewTrajectorySegment> BuildSpeedScheduledTrajectory() => new() {
        new() { Seconds = 0.25f, StartSpeedKph = 0f, EndSpeedKph = 0f, Throttle = 0.35f, Label = "0 km/h" },
        new() { Seconds = 0.5f, StartSpeedKph = 0f, EndSpeedKph = 3.0f, Throttle = 0.35f, Label = "ramp up" },
        new() { Seconds = 0.25f, StartSpeedKph = 3.0f, EndSpeedKph = 3.3f, Throttle = 0.35f, Label = "3.3 boundary" },
        new() { Seconds = 0.2f, StartSpeedKph = 3.3f, EndSpeedKph = 3.4f, Throttle = 0.35f, Label = "3.4 (450 Hz)" },
        new() { Seconds = 0.2f, StartSpeedKph = 3.4f, EndSpeedKph = 3.4f, Throttle = 0.35f, Label = "3.4 dwell" },
        new() { Seconds = 0.2f, StartSpeedKph = 3.4f, EndSpeedKph = 3.5f, Throttle = 0.35f, Label = "3.5 (500 Hz)" },
        new() { Seconds = 3.5f, StartSpeedKph = 3.5f, EndSpeedKph = 27.49f, Throttle = 0.4f, Label = "500 Hz plateau" },
        new() { Seconds = 0.2f, StartSpeedKph = 27.49f, EndSpeedKph = 27.5f, Throttle = 0.4f, Label = "27.5 step (175 Hz)" },
        new() { Seconds = 0.2f, StartSpeedKph = 27.5f, EndSpeedKph = 27.5f, Throttle = 0.4f, Label = "27.5 dwell" },
        new() { Seconds = 0.2f, StartSpeedKph = 27.5f, EndSpeedKph = 27.65f, Throttle = 0.4f, Label = "27.65 (281.5 Hz)" },
        new() { Seconds = 0.2f, StartSpeedKph = 27.65f, EndSpeedKph = 27.65f, Throttle = 0.4f, Label = "27.65 dwell" },
        new() { Seconds = 0.2f, StartSpeedKph = 27.65f, EndSpeedKph = 27.8f, Throttle = 0.4f, Label = "27.8 (388 Hz)" },
        new() { Seconds = 0.6f, StartSpeedKph = 27.8f, EndSpeedKph = 30.4f, Throttle = 0.45f, Label = "30.4 (369 Hz)" },
        new() { Seconds = 0.2f, StartSpeedKph = 30.4f, EndSpeedKph = 30.4f, Throttle = 0.45f, Label = "30.4 dwell" },
        new() { Seconds = 0.6f, StartSpeedKph = 30.4f, EndSpeedKph = 32.99f, Throttle = 0.45f, Label = "32.99 (350 Hz)" },
        new() { Seconds = 0.2f, StartSpeedKph = 32.99f, EndSpeedKph = 32.99f, Throttle = 0.45f, Label = "32.99 dwell" },
        new() { Seconds = 0.2f, StartSpeedKph = 32.99f, EndSpeedKph = 33.0f, Throttle = 0.45f, Label = "33 boundary (sync5)" },
        new() { Seconds = 2.0f, StartSpeedKph = 33.0f, EndSpeedKph = 44.0f, Throttle = 0.5f, Label = "sync5 ramp" },
        new() { Seconds = 0.2f, StartSpeedKph = 44.0f, EndSpeedKph = 44.0f, Throttle = 0.5f, Label = "44 boundary (six-step)" },
        new() { Seconds = 1.5f, StartSpeedKph = 44.0f, EndSpeedKph = 62.0f, Throttle = 0.5f, Label = "six-step ramp" },
        new() { Seconds = 1.0f, StartSpeedKph = 62.0f, EndSpeedKph = 62.0f, Throttle = 0.5f, Label = "six-step hold" },
        new() { Seconds = 1.5f, StartSpeedKph = 62.0f, EndSpeedKph = 62.0f, Throttle = 0f, Brake = 0f, Label = "coast" },
        new() { Seconds = 2.5f, StartSpeedKph = 62.0f, EndSpeedKph = 20.0f, Throttle = 0f, Brake = 0.6f, Label = "regenerating" },
    };

    // ---------------------------------------------------------------------------------------------
    // Simulation
    // ---------------------------------------------------------------------------------------------

    sealed class TickSnapshot {
        public long Step;
        public float TimeSeconds;
        public float AxisValue;
        public float SpeedKph;
        public float ElectricalHz;
        public float Throttle;
        public float Brake;
        public float MotorTorqueNm;
        public float BatteryEnergyKwh;
        public float EnergyResidualKwh;
        public string? StageRequested;
        public string? StageEffective;
        public int StageIndex;
        public string? PatternId;
        public ModulationKind Kind;
        public ModulationAlgorithm Algorithm;
        public int Pulses;
        public int EdgesPerLegPerCycle;
        public float EdgesPerLegHz;
        public float TotalEdgesHz;
        public float CarrierHz;
        public float RequestedCarrierHz;
        public float RequestedCarrierLeftHz;
        public bool CarrierAvailable;
        public float FoldAngleDeg;
        public PatternLockState PatternLock;
        public SynchronizationState SynchronizationState;
        public float VoltageDemandV;
        public float AvailableFundamentalV;
        public float ActualFundamentalV;
        public float ModulationIndex;
        public float FluxPerUnit;
        public bool VoltageIncompatible;
        public ModulationLimitReason Limit;
        public string? DivergenceReason;
        public string? AcousticMapId;
        public ElectricOperatingMode OperatingMode;
    }

    sealed class TimelineTransition {
        public float TimeSeconds;
        public long Step;
        public float AxisValue;
        public string? FromStage;
        public string? ToStage;
        public TractionTransitionKind Kind;
        public TractionTransitionReason Reason;
        public string? PatternId;
        public float RequestedCarrierLeftHz;
    }

    sealed class PreviewRun {
        public List<TickSnapshot> Snapshots = new();
        public List<TimelineTransition> Transitions = new();
        public float[] Audio = Array.Empty<float>();
        public int AudioFrames;
        public int BlockFrames;
        public int AcousticMapSwitches;
        public bool MissingStageMap;
        public string? ActiveAcousticMapId;
        public float MaxPeak;
        public float Rms;
        public float MaxBoundaryStep;
        public int StageMapMissingStages;
    }

    static PreviewRun Simulate(CompiledTractionProgram program, ElectricPowertrainDefinition definition,
                               VvvfAudioProfile? audioProfile, List<PreviewTrajectorySegment> trajectory,
                               int blockFrames, bool renderAudio) {
        var run = new PreviewRun { BlockFrames = blockFrames };
        var controller = new ElectrifiedPowertrainController(definition);
        TractionProgramController? programController = controller.DriveProgram;
        VvvfMotorSynth? synth = renderAudio ? new VvvfMotorSynth(SampleRate, audioProfile) : null;
        int totalFrames = (int)MathF.Round(trajectory.Sum(segment => segment.Seconds) * SampleRate);
        var audio = renderAudio ? new float[totalFrames * 2] : Array.Empty<float>();
        var block = renderAudio ? new float[blockFrames * 2] : Array.Empty<float>();
        long step = 1;
        ElectricDriveState lastDrive = default;
        ProbeState lastProgram = default;
        float lastMotorRpm = 0f;
        float lastSpeedKph = 0f;

        // Warm-up: reach HV READY at standstill before the audible sequence begins.
        bool ready = false;
        for (int i = 0; i < 1200; i++) {
            PowertrainStepRequest warmup = Request(step, 0f, 0f, 0f);
            PowertrainProposal proposal = controller.BeginStep(warmup);
            controller.CommitStep(ExecutionFromProposal(step, proposal));
            step++;
            if (proposal.Ready) {
                ready = true;
                break;
            }
        }

        Check(ready, "the real controller reaches HV READY before the audition sequence");

        float physicsTime = 0f;
        int frame = 0;
        int previousStageIndex = -1;

        void AdvanceTick(PreviewTrajectorySegment segment, float segmentStart) {
            float progress = segment.Seconds > 1e-6f
                ? Math.Clamp((physicsTime - segmentStart) / segment.Seconds, 0f, 1f)
                : 0f;
            float speedKph = segment.StartSpeedKph + (segment.EndSpeedKph - segment.StartSpeedKph) * progress;
            PowertrainStepRequest request = Request(step, speedKph, segment.Throttle, segment.Brake);
            PowertrainProposal proposal = controller.BeginStep(request);
            ElectricDriveState drive = proposal.Drive;
            ProbeState state = ProbeState.Of(drive.Program);
            TickSnapshot snapshot = SnapshotOf(program, drive, proposal, step, physicsTime, speedKph,
                segment.Throttle, segment.Brake);
            while (programController != null && programController.TryDequeueTransition(
                       out TractionTransitionEvent transition)) {
                int fromIndex = program.FindStageIndex(transition.FromStageId);
                float leftCarrier = LeftLimitCarrier(program, fromIndex, snapshot.AxisValue,
                    snapshot.ElectricalHz);
                run.Transitions.Add(new TimelineTransition {
                    TimeSeconds = physicsTime,
                    Step = step,
                    AxisValue = snapshot.AxisValue,
                    FromStage = transition.FromStageId,
                    ToStage = transition.ToStageId,
                    Kind = transition.Kind,
                    Reason = transition.Reason,
                    PatternId = transition.PatternId,
                    RequestedCarrierLeftHz = leftCarrier,
                });
                if (leftCarrier > 0f) {
                    snapshot.RequestedCarrierLeftHz = leftCarrier;
                }
            }

            previousStageIndex = snapshot.StageIndex;
            PowertrainStepResult result = controller.CommitStep(ExecutionFromProposal(step, proposal));
            snapshot.EnergyResidualKwh = result.EnergyResidualKwh;
            snapshot.BatteryEnergyKwh = result.BatteryEnergyKwh;
            run.Snapshots.Add(snapshot);
            lastDrive = drive;
            lastProgram = state;
            lastMotorRpm = proposal.MotorRpm;
            lastSpeedKph = speedKph;
            step++;
            physicsTime += PhysicsDt;
        }

        float segmentStart = 0f;
        foreach (PreviewTrajectorySegment segment in trajectory) {
            float segmentEnd = segmentStart + segment.Seconds;
            int segmentFrames = (int)MathF.Round(segment.Seconds * SampleRate);
            int segmentWritten = 0;
            while (segmentWritten < segmentFrames) {
                int frames;
                if (renderAudio) {
                    if (frame >= totalFrames) {
                        break;
                    }

                    frames = Math.Min(blockFrames,
                        Math.Min(segmentFrames - segmentWritten, totalFrames - frame));
                } else {
                    frames = Math.Min(blockFrames, segmentFrames - segmentWritten);
                }

                if (frames <= 0) {
                    break;
                }

                float blockEndTime = segmentStart +
                                     segment.Seconds * ((segmentWritten + frames) /
                                                        (float)Math.Max(1, segmentFrames));
                while (physicsTime + PhysicsDt <= blockEndTime + 1e-7f) {
                    AdvanceTick(segment, segmentStart);
                }

                if (renderAudio && synth != null) {
                    var control = new MotorSynthControl {
                        Rpm = lastMotorRpm,
                        Load01 = lastDrive.Load01,
                        ElectricalFrequencyHz = lastDrive.ElectricalFrequencyHz,
                        Slip = lastDrive.Slip,
                        StatorVoltageV = lastDrive.StatorVoltageV,
                        FluxPerUnit = lastDrive.FluxPerUnit,
                        CarrierFrequencyHz = lastDrive.CarrierFrequencyHz,
                        Modulation = lastDrive.Modulation,
                        Enabled = true,
                        ExcitationEnabled = lastDrive.ExcitationEnabled,
                        Driving = lastProgram.OperatingMode == ElectricOperatingMode.Motoring,
                        Regenerating = lastProgram.OperatingMode == ElectricOperatingMode.Regenerating
                                       || (lastProgram.OperatingMode == ElectricOperatingMode.Coasting
                                           && lastDrive.Slip < -1e-4f),
                        Coasting = lastProgram.OperatingMode is ElectricOperatingMode.Coasting
                            or ElectricOperatingMode.ExcitedIdle,
                        PolePairs = lastDrive.PolePairs,
                        CurrentProvenance = lastDrive.CurrentProvenance,
                        StatorCurrentArms = lastDrive.StatorCurrentArms,
                        ProgramStatus = DriveProgramStatus.Loaded,
                        StageId = lastProgram.StageId,
                        AcousticMapId = lastProgram.AcousticMapId,
                        StageIndex = Math.Max(0, lastProgram.StageIndex),
                        ProgramActive = true,
                        StateAuthority = true,
                        CarrierAvailable = lastDrive.Modulation != MotorModulationMode.None,
                        CarrierRelation = lastProgram.CarrierRelation,
                        SynchronizationState = lastProgram.SynchronizationState,
                        CarrierLimited = lastProgram.CarrierLimited,
                        RequestedCarrierHz = lastProgram.RequestedCarrierHz,
                        RequestedPulseRatio = lastProgram.RequestedPulseRatio,
                        ResolvedPulseRatio = lastProgram.ResolvedPulseRatio,
                        OperatingMode = lastProgram.OperatingMode,
                        PowerRegion = lastProgram.PowerRegion,
                        TransitionKind = lastProgram.TransitionKind,
                        TransitionProgress = lastProgram.TransitionProgress,
                        AudioTransitionSeconds = lastProgram.AudioTransitionSeconds,
                        Pattern = lastProgram.Pattern,
                        FoldAngleRad = lastProgram.FoldAngleRad,
                        ModulationKind = lastProgram.ModulationKind,
                        PatternLock = lastProgram.PatternLock,
                        ElectricalPhaseRad = lastProgram.ElectricalPhaseRad,
                        PhaseAnchored = lastProgram.PatternLock == PatternLockState.PhaseAnchored,
                        CarrierStep = lastProgram.CarrierTransition == CarrierTransitionKind.Step,
                        PulseNumber = lastProgram.Pattern?.PulseNumberNominal ?? 0,
                        ActualFundamentalV = lastProgram.ActualFundamentalV,
                        AvailableFundamentalV = lastProgram.AvailableFundamentalV,
                        VoltageDemandV = lastProgram.VoltageDemandV,
                        ModulationIndex = lastProgram.ModulationIndex,
                        ControlTimeSeconds = physicsTime,
                        SpeedKph = lastSpeedKph,
                    };
                    synth.SetControl(control);
                    synth.Render(block.AsSpan(0, frames * 2));
                    Array.Copy(block, 0, audio, frame * 2, frames * 2);
                    frame += frames;
                }

                segmentWritten += frames;
            }

            segmentStart = segmentEnd;
            if (renderAudio && frame >= totalFrames) {
                break;
            }
        }

        // Flush the remaining fixed ticks so both block-size runs finish at the same physics time.
        float totalSeconds = trajectory.Sum(segment => segment.Seconds);
        PreviewTrajectorySegment tail = trajectory[^1];
        float tailStart = totalSeconds - tail.Seconds;
        while (physicsTime + PhysicsDt <= totalSeconds + 1e-7f) {
            AdvanceTick(tail, tailStart);
        }

        run.Audio = audio;
        run.AudioFrames = audio.Length / 2;
        run.StageMapMissingStages = 0;
        if (synth != null) {
            run.AcousticMapSwitches = synth.AcousticMapSwitchCount;
            run.MissingStageMap = synth.MissingStageMap;
            run.ActiveAcousticMapId = synth.ActiveAcousticMapId;
        }

        _ = previousStageIndex;
        return run;
    }

    /// <summary>Small plain mirror of the per-tick program state used for the audio control mapping.</summary>
    struct ProbeState {
        public string? StageId;
        public string? AcousticMapId;
        public int StageIndex;
        public ElectricOperatingMode OperatingMode;
        public MotorCarrierRelation CarrierRelation;
        public SynchronizationState SynchronizationState;
        public bool CarrierLimited;
        public float RequestedCarrierHz;
        public float RequestedPulseRatio;
        public float ResolvedPulseRatio;
        public ElectricPowerRegion PowerRegion;
        public TractionTransitionKind TransitionKind;
        public float TransitionProgress;
        public float AudioTransitionSeconds;
        public ModulationPattern? Pattern;
        public float FoldAngleRad;
        public ModulationKind ModulationKind;
        public PatternLockState PatternLock;
        public float ElectricalPhaseRad;
        public CarrierTransitionKind CarrierTransition;
        public float ActualFundamentalV;
        public float AvailableFundamentalV;
        public float VoltageDemandV;
        public float ModulationIndex;

        public static ProbeState Of(in DriveProgramState state) => new() {
            StageId = state.StageId,
            AcousticMapId = state.AcousticMapId,
            StageIndex = state.StageIndex,
            OperatingMode = state.OperatingMode,
            CarrierRelation = state.CarrierRelation,
            SynchronizationState = state.SynchronizationState,
            CarrierLimited = state.CarrierLimited,
            RequestedCarrierHz = state.RequestedCarrierHz,
            RequestedPulseRatio = state.RequestedPulseRatio,
            ResolvedPulseRatio = state.ResolvedPulseRatio,
            PowerRegion = state.PowerRegion,
            TransitionKind = state.TransitionKind,
            TransitionProgress = state.TransitionProgress,
            AudioTransitionSeconds = state.AudioTransitionSeconds,
            Pattern = state.Pattern,
            FoldAngleRad = state.FoldAngleRad,
            ModulationKind = state.ModulationKind,
            PatternLock = state.PatternLock,
            ElectricalPhaseRad = state.ElectricalPhaseRad,
            CarrierTransition = state.CarrierTransition,
            ActualFundamentalV = state.ActualFundamentalV,
            AvailableFundamentalV = state.AvailableFundamentalV,
            VoltageDemandV = state.VoltageDemandV,
            ModulationIndex = state.ModulationIndex,
        };
    }

    static TickSnapshot SnapshotOf(CompiledTractionProgram program, ElectricDriveState drive,
                                   PowertrainProposal proposal, long step, float time, float speedKph,
                                   float throttle, float brake) {
        DriveProgramState state = drive.Program;
        float axisValue = program.ScheduleAxis == TractionScheduleAxis.VehicleSpeedKphAbs
            ? state.ScheduleValue
            : drive.ElectricalFrequencyHz;
        return new TickSnapshot {
            Step = step,
            TimeSeconds = time,
            AxisValue = axisValue,
            SpeedKph = speedKph,
            ElectricalHz = drive.ElectricalFrequencyHz,
            Throttle = throttle,
            Brake = brake,
            MotorTorqueNm = proposal.MotorTorqueNm,
            StageRequested = state.RequestedStageId,
            StageEffective = state.StageId,
            StageIndex = state.StageIndex,
            PatternId = state.PatternId,
            Kind = state.ModulationKind,
            Algorithm = state.ModulationAlgorithm,
            Pulses = state.PulseNumber,
            EdgesPerLegPerCycle = state.EdgesPerLegPerCycle,
            EdgesPerLegHz = state.EdgesPerLegHz,
            TotalEdgesHz = state.TotalEdgesHz,
            CarrierHz = drive.CarrierFrequencyHz,
            RequestedCarrierHz = state.RequestedCarrierHz,
            CarrierAvailable = state.CarrierAvailable,
            FoldAngleDeg = state.FoldAngleRad * 180f / MathF.PI,
            PatternLock = state.PatternLock,
            SynchronizationState = state.SynchronizationState,
            VoltageDemandV = state.VoltageDemandV,
            AvailableFundamentalV = state.AvailableFundamentalV,
            ActualFundamentalV = state.ActualFundamentalV,
            ModulationIndex = state.ModulationIndex,
            FluxPerUnit = drive.FluxPerUnit,
            VoltageIncompatible = state.VoltageIncompatible,
            Limit = state.ModulationLimit,
            DivergenceReason = state.StageDivergenceReason,
            AcousticMapId = state.AcousticMapId,
            OperatingMode = state.OperatingMode,
        };
    }

    static float LeftLimitCarrier(CompiledTractionProgram program, int previousStageIndex,
                                  float axisValue, float electricalHz) {
        if (previousStageIndex < 0 || previousStageIndex >= program.Stages.Length) {
            return 0f;
        }

        TractionStage stage = program.Stages[previousStageIndex];
        if (stage.IsSixStep || stage.IsCornerFold) {
            return 0f;
        }

        if (stage.IsSynchronous) {
            return stage.PulseRatio * electricalHz;
        }

        float carrier = program.EvaluateAsyncCarrierTarget(previousStageIndex, axisValue);
        return float.IsFinite(carrier) ? carrier : 0f;
    }

    static PowertrainStepRequest Request(long step, float speedKph, float throttle, float brake) => new() {
        StepIndex = step,
        Dt = PhysicsDt,
        Throttle = throttle,
        BrakePedal = brake,
        Selector = DriveSelector.Drive,
        PowerOnRequested = true,
        Grounded = true,
        MechanicalPathEngaged = true,
        ForwardSpeedMs = speedKph / 3.6f,
        DrivenAxleAngularVelocityRadPerSec = speedKph / 3.6f / 0.52f,
        ReservoirPressureBar = 8f,
        CompressorPowerAvailable = true,
        AmbientTempC = 25f,
    };

    static PowertrainExecution ExecutionFromProposal(long step, PowertrainProposal proposal) {
        float omega = proposal.MotorAngularVelocityRadPerSec;
        float driveJ = proposal.MotorTorqueNm * omega * PhysicsDt;
        float regenJ = proposal.RegenTorqueNm * MathF.Abs(omega) * PhysicsDt;
        return new PowertrainExecution {
            StepIndex = step,
            MotorDriveWorkJ = MathF.Max(0f, driveJ),
            MotorRegenWorkJ = MathF.Max(0f, regenJ),
            MotorSpeedRadPerSec = omega,
            AverageMotorTorqueNm = driveJ >= 0f ? proposal.MotorTorqueNm : -proposal.RegenTorqueNm,
        };
    }

    // ---------------------------------------------------------------------------------------------
    // Validation
    // ---------------------------------------------------------------------------------------------

    static void ValidateBlockIndependence(PreviewRun first, PreviewRun second) {
        Check(first.Snapshots.Count == second.Snapshots.Count,
            $"physics tick count is independent of the audio block " +
            $"(block {first.BlockFrames}: {first.Snapshots.Count} ticks, " +
            $"block {second.BlockFrames}: {second.Snapshots.Count})");
        int count = Math.Min(first.Snapshots.Count, second.Snapshots.Count);
        int stageMismatches = 0;
        int carrierMismatches = 0;
        int axisMismatches = 0;
        int patternMismatches = 0;
        for (int i = 0; i < count; i++) {
            TickSnapshot a = first.Snapshots[i];
            TickSnapshot b = second.Snapshots[i];
            if (a.StageEffective != b.StageEffective || a.StageRequested != b.StageRequested ||
                a.Kind != b.Kind || a.Pulses != b.Pulses) {
                stageMismatches++;
            }

            if (!ProgramTestSupport.SameBits(a.CarrierHz, b.CarrierHz) ||
                a.CarrierAvailable != b.CarrierAvailable) {
                carrierMismatches++;
            }

            if (!ProgramTestSupport.SameBits(a.AxisValue, b.AxisValue) ||
                !ProgramTestSupport.SameBits(a.ElectricalHz, b.ElectricalHz)) {
                axisMismatches++;
            }

            if (a.PatternId != b.PatternId ||
                !ProgramTestSupport.SameBits(a.FoldAngleDeg, b.FoldAngleDeg)) {
                patternMismatches++;
            }
        }

        Check(stageMismatches == 0,
            $"the stage timeline is identical for both audio blocks (mismatches={stageMismatches})");
        Check(carrierMismatches == 0,
            $"the executed carrier sequence is identical for both audio blocks " +
            $"(mismatches={carrierMismatches})");
        Check(axisMismatches == 0,
            $"the schedule/electrical physics trajectory is identical for both audio blocks " +
            $"(mismatches={axisMismatches})");
        Check(patternMismatches == 0,
            $"the pattern/fold state is identical for both audio blocks (mismatches={patternMismatches})");
        Check(first.Transitions.Count == second.Transitions.Count,
            $"the stage transition timeline is independent of the audio block " +
            $"({first.Transitions.Count} vs {second.Transitions.Count} transitions)");
    }

    static void ValidateSignal(PreviewRun run, CompiledTractionProgram program) {
        float[] audio = run.Audio;
        Check(audio.Length > 0, "the preview renders a non-empty stereo signal");
        Check(audio.Length % 2 == 0, "the rendered signal is interleaved stereo");
        int frames = audio.Length / 2;
        bool finite = true;
        float peak = 0f;
        double sumSquares = 0.0;
        foreach (float sample in audio) {
            finite &= float.IsFinite(sample);
            peak = MathF.Max(peak, MathF.Abs(sample));
            sumSquares += (double)sample * sample;
        }

        run.MaxPeak = peak;
        run.Rms = (float)Math.Sqrt(sumSquares / Math.Max(1, audio.Length));
        Check(finite, "every rendered audio sample is finite (no NaN/Inf)");
        Check(peak <= 1f, $"max |audio sample| <= 1 (actual={peak:F4})");
        Check(peak <= 0.61f, $"the synthesizer stays under its documented hard limit (peak={peak:F4})");
        Check(run.Rms > 1e-3f, $"the overall audio signal is audible (rms={run.Rms:F5})");

        // Per-stage non-zero RMS (the audition must be meaningful, not one silent stage).
        var stageRms = new Dictionary<string, List<double>>(StringComparer.Ordinal);
        foreach (TickSnapshot snapshot in run.Snapshots) {
            int frameIndex = (int)MathF.Min(frames - 1, MathF.Round(snapshot.TimeSeconds * SampleRate));
            if (frameIndex < 0) {
                continue;
            }

            string key = snapshot.StageEffective ?? "<none>";
            double sum = 0.0;
            int step = Math.Max(1, frames / 4000);
            int end = Math.Min(frames, frameIndex + 480);
            for (int i = frameIndex; i < end; i += step) {
                double left = audio[i * 2];
                double right = audio[i * 2 + 1];
                sum += (left * left + right * right) * 0.5;
            }

            if (!stageRms.TryGetValue(key, out List<double>? values)) {
                values = new List<double>();
                stageRms[key] = values;
            }

            values.Add(sum);
        }

        int silentStages = 0;
        foreach (KeyValuePair<string, List<double>> entry in stageRms) {
            double average = entry.Value.Count > 0 ? entry.Value.Average() : 0.0;
            if (Math.Sqrt(Math.Max(0.0, average)) <= 1e-4) {
                silentStages++;
            }
        }

        Check(silentStages == 0,
            $"every dispatched stage has a non-zero audible window (silent={silentStages})");

        // No discontinuity spike around stage changes (crossfade/authority changes must not reset DSP).
        float maxStep = 0f;
        int checkedBoundaries = 0;
        foreach (TimelineTransition transition in run.Transitions) {
            int boundaryFrame = (int)MathF.Round(transition.TimeSeconds * SampleRate);
            int window = (int)(0.010f * SampleRate);
            int start = Math.Max(1, boundaryFrame - window);
            int end = Math.Min(frames - 1, boundaryFrame + window);
            if (end <= start) {
                continue;
            }

            checkedBoundaries++;
            for (int frame = start; frame < end; frame++) {
                float leftStep = MathF.Abs(audio[(frame + 1) * 2] - audio[frame * 2]);
                float rightStep = MathF.Abs(audio[(frame + 1) * 2 + 1] - audio[frame * 2 + 1]);
                maxStep = MathF.Max(maxStep, MathF.Max(leftStep, rightStep));
            }
        }

        run.MaxBoundaryStep = maxStep;
        Check(checkedBoundaries >= 4, $"stage-boundary windows checked (count={checkedBoundaries})");
        Check(maxStep <= MaxStepBound,
            $"no discontinuity spike at stage boundaries (max sample step={maxStep:F4}, " +
            $"bound={MaxStepBound:F3})");
        Check(program.ScheduleAxis is TractionScheduleAxis.VehicleSpeedKphAbs
                  or TractionScheduleAxis.ElectricalHzAbs,
            "the preview uses a supported schedule axis");
    }

    static void ValidateTimeline(PreviewRun run, CompiledTractionProgram program) {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        foreach (TickSnapshot snapshot in run.Snapshots) {
            if (!string.IsNullOrEmpty(snapshot.StageEffective)) {
                visited.Add(snapshot.StageEffective!);
            }
        }

        // Every stage configured in the motoring branch should be dispatched by the audition sequence.
        List<string> motoringStages = program.GetBranch(TractionBranchKind.Motoring).EntryRegions
            .Select(region => program.Stages[region.StageIndex].Id).Distinct().ToList();
        var missing = motoringStages.Where(stage => !visited.Contains(stage)).ToList();
        Check(missing.Count == 0,
            $"the motoring trajectory dispatches every configured stage " +
            $"(missing=[{string.Join(", ", missing)}], visited={visited.Count})");

        if (program.ScheduleAxis == TractionScheduleAxis.VehicleSpeedKphAbs) {
            ValidateProgramBScheduleEvidence(run, program);
        } else {
            Check(run.Snapshots.Any(snapshot => snapshot.ElectricalHz > 100f),
                "the A/electrical-frequency trajectory reaches high electrical frequency " +
                $"(max={run.Snapshots.Max(snapshot => snapshot.ElectricalHz):F1} Hz)");
            Check(run.Snapshots.Any(snapshot => snapshot.FoldAngleDeg > 1f) ||
                  !program.Stages.Any(stage => stage.IsCornerFold),
                "a corner-fold stage is reached with a non-zero fold angle");
            Check(run.Snapshots.Any(snapshot => snapshot.Kind == ModulationKind.SixStep) ||
                  !program.Stages.Any(stage => stage.IsSixStep),
                "the six-step terminal is reached by the A trajectory");
        }
    }

    static void ValidateProgramBScheduleEvidence(PreviewRun run, CompiledTractionProgram program) {
        (string Stage, float Carrier, string Label)[] required = {
            ("ref_b_async400", 400f, "400 Hz fixed"),
            ("ref_b_ramp_up", 450f, "450 Hz ramp"),
            ("ref_b_async500", 500f, "500 Hz fixed"),
            ("ref_b_jump", 175f, "175 Hz jump start"),
            ("ref_b_jump", 281.5f, "281.5 Hz linear ramp"),
            ("ref_b_taper", 369f, "369 Hz taper"),
            ("ref_b_taper", 350f, "350 Hz taper end"),
        };

        var carriers = new List<(string Stage, float Carrier)>();
        foreach (TickSnapshot snapshot in run.Snapshots) {
            if (snapshot.StageEffective == null) {
                continue;
            }

            if (snapshot.RequestedCarrierHz > 0.01f) {
                carriers.Add((snapshot.StageEffective, snapshot.RequestedCarrierHz));
            }

            if (snapshot.RequestedCarrierLeftHz > 0.01f) {
                carriers.Add((snapshot.StageEffective, snapshot.RequestedCarrierLeftHz));
            }
        }

        foreach ((string stage, float carrier, string label) in required) {
            bool present = carriers.Any(entry => entry.Stage == stage &&
                                                 MathF.Abs(entry.Carrier - carrier) <= 0.2f);
            Check(present, $"program B timeline contains {label} " +
                           $"(stage='{stage}', reference carrier={carrier:G6} Hz)");
        }

        Check(run.Snapshots.Any(snapshot => snapshot.StageEffective == "ref_b_sync5"),
            "program B reaches the 5-pulse synchronous stage");
        Check(run.Snapshots.Any(snapshot => snapshot.Kind == ModulationKind.SixStep),
            "program B reaches the single-pulse/six-step terminal");
        Check(run.Snapshots.Any(snapshot => snapshot.ElectricalHz > 100f),
            "program B reaches a high electrical frequency at the 60+ km/h end of the screenshot range");

        // The 27.5 km/h boundary must be a one-tick carrier step 500 -> 175, with no intermediate ramp.
        int indexOf500 = -1;
        int indexOf175 = -1;
        float axis500 = 0f;
        float axis175 = 0f;
        for (int i = 0; i < run.Snapshots.Count; i++) {
            TickSnapshot snapshot = run.Snapshots[i];
            if (snapshot.StageEffective == "ref_b_async500" &&
                MathF.Abs(snapshot.RequestedCarrierHz - 500f) <= 0.2f &&
                snapshot.AxisValue >= 27f) {
                indexOf500 = i;
                axis500 = snapshot.AxisValue;
            }

            if (indexOf500 >= 0 && snapshot.StageEffective == "ref_b_jump" &&
                MathF.Abs(snapshot.RequestedCarrierHz - 175f) <= 0.2f) {
                indexOf175 = i;
                axis175 = snapshot.AxisValue;
                break;
            }
        }

        Check(indexOf500 >= 0 && indexOf175 > indexOf500,
            "program B timeline shows the 500 Hz window immediately before the 175 Hz jump window " +
            $"({indexOf500} -> {indexOf175})");
        Check(indexOf175 == indexOf500 + 1,
            "the 27.5 km/h 500->175 Hz transition happens in a single fixed physics tick " +
            $"(ticks {indexOf500}->{indexOf175})");
        CheckNear(axis175, 27.5f, 0.02f,
            "the carrier step happens exactly at the 27.5 km/h half-open boundary");
        Check(axis500 >= 27.49f,
            $"the 500 Hz window ends at the 27.5 km/h boundary (axis={axis500:F3})");
        CheckNear(axis175 - axis500, 0.01f, 0.02f,
            "the trajectory crosses the boundary with the configured fine step");
        _ = program;
    }

    // ---------------------------------------------------------------------------------------------
    // Artifacts
    // ---------------------------------------------------------------------------------------------

    static string ArtifactPath(string directory, CompiledTractionProgram program, string suffix) =>
        Path.Combine(directory, $"vvvf_program_{program.Id}_{suffix}");

    static string ResolveArtifactDirectory(out string source) {
        string? overridden = Environment.GetEnvironmentVariable(
            "BUSDRIVER_VVVF_PROGRAM_ARTIFACT_DIR");
        if (!string.IsNullOrWhiteSpace(overridden)) {
            source = "BUSDRIVER_VVVF_PROGRAM_ARTIFACT_DIR";
            return overridden.Trim();
        }

        string? root = ProgramTestSupport.FindRepoRoot();
        if (root != null) {
            source = "repo/artifacts";
            return Path.Combine(root, "artifacts", "vvvf-program");
        }

        source = "build-output fallback";
        return Path.Combine(AppContext.BaseDirectory, "artifacts", "vvvf-program");
    }

    static void WriteWav(string path, float[] interleavedStereo, out int frames) {
        const short channels = 2;
        const short bitsPerSample = 16;
        frames = interleavedStereo.Length / 2;
        int dataBytes = interleavedStereo.Length * 2;
        using FileStream stream = File.Create(path);
        using var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: false);
        writer.Write(Encoding.ASCII.GetBytes("RIFF"));
        writer.Write(36 + dataBytes);
        writer.Write(Encoding.ASCII.GetBytes("WAVE"));
        writer.Write(Encoding.ASCII.GetBytes("fmt "));
        writer.Write(16);
        writer.Write((short)1); // PCM
        writer.Write(channels);
        writer.Write(SampleRate);
        writer.Write(SampleRate * channels * bitsPerSample / 8);
        writer.Write((short)(channels * bitsPerSample / 8));
        writer.Write(bitsPerSample);
        writer.Write(Encoding.ASCII.GetBytes("data"));
        writer.Write(dataBytes);
        foreach (float sample in interleavedStereo) {
            float clamped = Math.Clamp(float.IsFinite(sample) ? sample : 0f, -1f, 1f);
            writer.Write((short)Math.Round(clamped * 32767f));
        }
    }

    static void WriteWavValidation(string path, int frames) {
        byte[] bytes = File.ReadAllBytes(path);
        bool headerOk = bytes.Length >= 44 &&
                        Encoding.ASCII.GetString(bytes, 0, 4) == "RIFF" &&
                        Encoding.ASCII.GetString(bytes, 8, 4) == "WAVE" &&
                        Encoding.ASCII.GetString(bytes, 12, 4) == "fmt " &&
                        Encoding.ASCII.GetString(bytes, 36, 4) == "data";
        Check(headerOk, "the WAV file has RIFF/WAVE/fmt/data chunks");
        short format = BitConverter.ToInt16(bytes, 20);
        short channels = BitConverter.ToInt16(bytes, 22);
        int sampleRate = BitConverter.ToInt32(bytes, 24);
        short bits = BitConverter.ToInt16(bytes, 34);
        int dataBytes = BitConverter.ToInt32(bytes, 40);
        Check(format == 1 && channels == 2 && sampleRate == SampleRate && bits == 16,
            $"WAV format is PCM 2ch {SampleRate} Hz 16-bit " +
            $"(format={format}, channels={channels}, rate={sampleRate}, bits={bits})");
        Check(dataBytes == frames * 4 && bytes.Length == 44 + dataBytes,
            $"WAV data size matches the rendered frames (data={dataBytes}, frames={frames})");
        float duration = dataBytes / (float)(SampleRate * 4);
        Check(duration >= 5f && duration <= 120f,
            $"WAV duration is within the audition window (actual={duration:F3} s)");
        Console.WriteLine($"wav: {frames} frames, {duration:F3} s, {bytes.Length} bytes, " +
                          $"PCM 2ch {SampleRate} Hz 16-bit");
    }

    static void WriteSpectrum(string path, PreviewRun run, CompiledTractionProgram program,
                              VvvfAudioProfile profile) {
        int frames = run.Audio.Length / 2;
        var windowList = new List<(string Stage, string Map, float Start, float End, float Fe,
            float Carrier, SynchronizationState Sync, string PatternId, string Kind, float[] Mono)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int index = 0; index < run.Snapshots.Count; index++) {
            TickSnapshot snapshot = run.Snapshots[index];
            string stage = snapshot.StageEffective ?? "<none>";
            if (!seen.Add(stage)) {
                continue;
            }

            int startFrame = (int)MathF.Min(frames - 1, MathF.Round(snapshot.TimeSeconds * SampleRate));
            int endFrame = Math.Min(frames, startFrame + (int)(0.4f * SampleRate));
            // Do not let a short stage window bleed into the next stage.
            for (int next = index + 1; next < run.Snapshots.Count; next++) {
                if (run.Snapshots[next].StageEffective != snapshot.StageEffective) {
                    endFrame = Math.Min(endFrame,
                        (int)MathF.Round(run.Snapshots[next].TimeSeconds * SampleRate));
                    break;
                }
            }

            if (endFrame - startFrame < (int)(MinStageWindowSeconds * SampleRate)) {
                continue;
            }

            var mono = new float[endFrame - startFrame];
            for (int i = 0; i < mono.Length; i++) {
                mono[i] = (run.Audio[(startFrame + i) * 2] + run.Audio[(startFrame + i) * 2 + 1]) * 0.5f;
            }

            windowList.Add((stage, snapshot.AcousticMapId ?? "", snapshot.TimeSeconds,
                snapshot.TimeSeconds + mono.Length / (float)SampleRate, snapshot.ElectricalHz,
                snapshot.CarrierHz, snapshot.SynchronizationState, snapshot.PatternId ?? "",
                snapshot.Kind.ToString(), mono));
        }

        using var writer = new StreamWriter(path, false, new UTF8Encoding(false));
        writer.WriteLine("window,stage_id,acoustic_map,start_s,end_s,pattern_id,modulation_kind," +
                         "electrical_hz,carrier_hz,synchronization,peak_freq_hz,peak_magnitude,rms," +
                         "energy_fe,energy_carrier,energy_2fe,energy_3fe,energy_6fe," +
                         "program_id,program_revision");
        int windowIndex = 0;
        foreach ((string stage, string map, float start, float end, float fe, float carrier,
                  SynchronizationState sync, string patternId, string kind, float[] mono) in windowList) {
            double sumSquares = 0.0;
            float peak = 0f;
            foreach (float sample in mono) {
                sumSquares += (double)sample * sample;
                peak = MathF.Max(peak, MathF.Abs(sample));
            }

            float rms = (float)Math.Sqrt(sumSquares / Math.Max(1, mono.Length));
            writer.Write(windowIndex.ToString(CultureInfo.InvariantCulture));
            writer.Write(',');
            writer.Write(stage);
            writer.Write(',');
            writer.Write(map);
            writer.Write(',');
            writer.Write(start.ToString("F4", CultureInfo.InvariantCulture));
            writer.Write(',');
            writer.Write(end.ToString("F4", CultureInfo.InvariantCulture));
            writer.Write(',');
            writer.Write(patternId);
            writer.Write(',');
            writer.Write(kind);
            writer.Write(',');
            writer.Write(fe.ToString("F3", CultureInfo.InvariantCulture));
            writer.Write(',');
            writer.Write(carrier.ToString("F2", CultureInfo.InvariantCulture));
            writer.Write(',');
            writer.Write(sync.ToString());
            writer.Write(',');
            writer.Write(PeakFrequency(mono).ToString("F1", CultureInfo.InvariantCulture));
            writer.Write(',');
            writer.Write(peak.ToString("G5", CultureInfo.InvariantCulture));
            writer.Write(',');
            writer.Write(rms.ToString("G5", CultureInfo.InvariantCulture));
            WriteEnergy(writer, GoertzelMagnitude(mono, fe));
            WriteEnergy(writer, GoertzelMagnitude(mono, carrier));
            WriteEnergy(writer, GoertzelMagnitude(mono, fe * 2f));
            WriteEnergy(writer, GoertzelMagnitude(mono, fe * 3f));
            WriteEnergy(writer, GoertzelMagnitude(mono, fe * 6f));
            writer.Write(',');
            writer.Write(program.Id);
            writer.Write(',');
            writer.WriteLine(program.Revision.ToString("X8", CultureInfo.InvariantCulture));
            windowIndex++;
        }

        Check(windowIndex >= 4, $"spectrum CSV has per-stage windows (count={windowIndex})");
        _ = profile;
    }

    static void WriteEnergy(StreamWriter writer, double magnitude) {
        writer.Write(',');
        writer.Write(magnitude.ToString("G6", CultureInfo.InvariantCulture));
    }

    static void WriteTimeline(string path, PreviewRun run, CompiledTractionProgram program) {
        using var writer = new StreamWriter(path, false, new UTF8Encoding(false));
        writer.WriteLine("tick,step,time_s,schedule_axis,axis_value,speed_kph,electrical_hz,throttle,brake," +
                         "torque_nm,stage_requested,stage_effective,pattern_id,algorithm,modulation_kind," +
                         "pulses,edges_per_leg_cycle,edges_per_leg_hz,total_edges_hz,carrier_hz," +
                         "carrier_available,requested_carrier_hz,requested_carrier_left_hz,fold_deg," +
                         "pattern_lock,synchronization,voltage_demand_v,available_fundamental_v," +
                         "actual_fundamental_v,modulation_index,flux_pu,voltage_incompatible,limit," +
                         "divergence,acoustic_map,operating_mode,battery_kwh,energy_residual_kwh," +
                         "program_id,program_revision");
        int index = 0;
        foreach (TickSnapshot snapshot in run.Snapshots) {
            writer.Write(index.ToString(CultureInfo.InvariantCulture));
            writer.Write(',');
            writer.Write(snapshot.Step.ToString(CultureInfo.InvariantCulture));
            writer.Write(',');
            writer.Write(snapshot.TimeSeconds.ToString("F5", CultureInfo.InvariantCulture));
            writer.Write(',');
            writer.Write(program.ScheduleAxis.ToString());
            writer.Write(',');
            writer.Write(snapshot.AxisValue.ToString("F5", CultureInfo.InvariantCulture));
            writer.Write(',');
            writer.Write(snapshot.SpeedKph.ToString("F5", CultureInfo.InvariantCulture));
            writer.Write(',');
            writer.Write(snapshot.ElectricalHz.ToString("F4", CultureInfo.InvariantCulture));
            writer.Write(',');
            writer.Write(snapshot.Throttle.ToString("F3", CultureInfo.InvariantCulture));
            writer.Write(',');
            writer.Write(snapshot.Brake.ToString("F3", CultureInfo.InvariantCulture));
            writer.Write(',');
            writer.Write(snapshot.MotorTorqueNm.ToString("F3", CultureInfo.InvariantCulture));
            writer.Write(',');
            writer.Write(snapshot.StageRequested ?? "");
            writer.Write(',');
            writer.Write(snapshot.StageEffective ?? "");
            writer.Write(',');
            writer.Write(snapshot.PatternId ?? "");
            writer.Write(',');
            writer.Write(snapshot.Algorithm.ToString());
            writer.Write(',');
            writer.Write(snapshot.Kind.ToString());
            writer.Write(',');
            writer.Write(snapshot.Pulses.ToString(CultureInfo.InvariantCulture));
            writer.Write(',');
            writer.Write(snapshot.EdgesPerLegPerCycle.ToString(CultureInfo.InvariantCulture));
            writer.Write(',');
            writer.Write(snapshot.EdgesPerLegHz.ToString("F3", CultureInfo.InvariantCulture));
            writer.Write(',');
            writer.Write(snapshot.TotalEdgesHz.ToString("F3", CultureInfo.InvariantCulture));
            writer.Write(',');
            writer.Write(snapshot.CarrierHz.ToString("F3", CultureInfo.InvariantCulture));
            writer.Write(',');
            writer.Write(snapshot.CarrierAvailable ? "1" : "0");
            writer.Write(',');
            writer.Write(snapshot.RequestedCarrierHz.ToString("F3", CultureInfo.InvariantCulture));
            writer.Write(',');
            writer.Write(snapshot.RequestedCarrierLeftHz.ToString("F3", CultureInfo.InvariantCulture));
            writer.Write(',');
            writer.Write(snapshot.FoldAngleDeg.ToString("F4", CultureInfo.InvariantCulture));
            writer.Write(',');
            writer.Write(snapshot.PatternLock.ToString());
            writer.Write(',');
            writer.Write(snapshot.SynchronizationState.ToString());
            writer.Write(',');
            writer.Write(snapshot.VoltageDemandV.ToString("F3", CultureInfo.InvariantCulture));
            writer.Write(',');
            writer.Write(snapshot.AvailableFundamentalV.ToString("F3", CultureInfo.InvariantCulture));
            writer.Write(',');
            writer.Write(snapshot.ActualFundamentalV.ToString("F3", CultureInfo.InvariantCulture));
            writer.Write(',');
            writer.Write(snapshot.ModulationIndex.ToString("F5", CultureInfo.InvariantCulture));
            writer.Write(',');
            writer.Write(snapshot.FluxPerUnit.ToString("F5", CultureInfo.InvariantCulture));
            writer.Write(',');
            writer.Write(snapshot.VoltageIncompatible ? "1" : "0");
            writer.Write(',');
            writer.Write(snapshot.Limit.ToString());
            writer.Write(',');
            writer.Write(snapshot.DivergenceReason ?? "");
            writer.Write(',');
            writer.Write(snapshot.AcousticMapId ?? "");
            writer.Write(',');
            writer.Write(snapshot.OperatingMode.ToString());
            writer.Write(',');
            writer.Write(snapshot.BatteryEnergyKwh.ToString("F6", CultureInfo.InvariantCulture));
            writer.Write(',');
            writer.Write(snapshot.EnergyResidualKwh.ToString("G6", CultureInfo.InvariantCulture));
            writer.Write(',');
            writer.Write(program.Id);
            writer.Write(',');
            writer.WriteLine(program.Revision.ToString("X8", CultureInfo.InvariantCulture));
            index++;
        }

        Check(index > 100, $"timeline CSV has per-tick rows (count={index})");
    }

    // ---------------------------------------------------------------------------------------------
    // Ideal waveform / flux exports
    // ---------------------------------------------------------------------------------------------

    sealed class ExportedPattern {
        public string PatternId = "";
        public float BetaDeg;
        public ModulationPattern Pattern = null!;
    }

    static List<ExportedPattern> CollectExportPatterns(CompiledTractionProgram program) {
        var exported = new List<ExportedPattern>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (TractionStage stage in program.Stages) {
            ModulationPattern? pattern = stage.Pattern;
            if (pattern == null || pattern.Segments.Length == 0) {
                continue;
            }

            if (pattern.Kind == ModulationKind.CornerFold) {
                foreach (float betaDeg in new[] { 20f, 10f }) {
                    string key = $"fold{betaDeg:F0}";
                    if (!seen.Add(key)) {
                        continue;
                    }

                    exported.Add(new ExportedPattern {
                        PatternId = $"polar_zero_vector_corner_fold_beta{betaDeg:F0}",
                        BetaDeg = betaDeg,
                        Pattern = ModulationReference.BuildCornerFoldAt(betaDeg * MathF.PI / 180f),
                    });
                }

                continue;
            }

            if (seen.Add(pattern.PatternId)) {
                exported.Add(new ExportedPattern {
                    PatternId = pattern.PatternId,
                    BetaDeg = 0f,
                    Pattern = pattern,
                });
            }
        }

        if (exported.Count == 0) {
            // Schema-v1 legacy programs have no per-stage reference switching segments; still export
            // the canonical reference patterns so waveform/flux evidence is generated (clearly labelled
            // as reference fixtures, not the legacy average-carrier waveform).
            exported.Add(new ExportedPattern {
                PatternId = ModulationReference.SixStepPatternId,
                BetaDeg = 0f,
                Pattern = ModulationReference.BuildSixStep(),
            });
            exported.Add(new ExportedPattern {
                PatternId = "sine_triangle_sync5_v1_reference_fixture",
                BetaDeg = 0f,
                Pattern = ModulationReference.BuildSynchronousPwm(5),
            });
            exported.Add(new ExportedPattern {
                PatternId = "polar_zero_vector_corner_fold_beta20_reference_fixture",
                BetaDeg = 20f,
                Pattern = ModulationReference.BuildCornerFoldAt(20f * MathF.PI / 180f),
            });
        }

        Check(exported.Count >= 2,
            $"ideal waveform exports contain the program's reference patterns (count={exported.Count})");
        return exported;
    }

    static void WriteWaveformCsv(string path, List<ExportedPattern> patterns) {
        using var writer = new StreamWriter(path, false, new UTF8Encoding(false));
        writer.WriteLine("pattern_id,beta_deg,phase_rad,sa,sb,sc,vab,vbc,vca");
        foreach (ExportedPattern exported in patterns) {
            for (int i = 0; i < WaveformSamplesPerCycle; i++) {
                float phase = 2f * MathF.PI * i / WaveformSamplesPerCycle;
                exported.Pattern.GetLegStates(phase, out bool a, out bool b, out bool c);
                float vab = (a ? 1f : 0f) - (b ? 1f : 0f);
                float vbc = (b ? 1f : 0f) - (c ? 1f : 0f);
                float vca = (c ? 1f : 0f) - (a ? 1f : 0f);
                writer.Write(exported.PatternId);
                writer.Write(',');
                writer.Write(exported.BetaDeg.ToString("F1", CultureInfo.InvariantCulture));
                writer.Write(',');
                writer.Write(phase.ToString("F6", CultureInfo.InvariantCulture));
                writer.Write(',');
                writer.Write(a ? '1' : '0');
                writer.Write(',');
                writer.Write(b ? '1' : '0');
                writer.Write(',');
                writer.Write(c ? '1' : '0');
                writer.Write(',');
                writer.Write(vab.ToString("F1", CultureInfo.InvariantCulture));
                writer.Write(',');
                writer.Write(vbc.ToString("F1", CultureInfo.InvariantCulture));
                writer.Write(',');
                writer.WriteLine(vca.ToString("F1", CultureInfo.InvariantCulture));
            }
        }
    }

    static void WriteFluxCsv(string path, List<ExportedPattern> patterns) {
        using var writer = new StreamWriter(path, false, new UTF8Encoding(false));
        writer.WriteLine("pattern_id,beta_deg,phase_rad,psi_ab,psi_bc,flux_magnitude," +
                         "note: ideal integral of the normalised line-to-line voltage; no R/saturation");
        foreach (ExportedPattern exported in patterns) {
            for (int i = 0; i <= WaveformSamplesPerCycle; i++) {
                float phase = 2f * MathF.PI * i / WaveformSamplesPerCycle;
                (float psiAb, float psiBc) = ModulationTestSupport.FluxAtAngle(exported.Pattern, phase);
                float magnitude = MathF.Sqrt(psiAb * psiAb + psiBc * psiBc);
                writer.Write(exported.PatternId);
                writer.Write(',');
                writer.Write(exported.BetaDeg.ToString("F1", CultureInfo.InvariantCulture));
                writer.Write(',');
                writer.Write(phase.ToString("F6", CultureInfo.InvariantCulture));
                writer.Write(',');
                writer.Write(psiAb.ToString("F6", CultureInfo.InvariantCulture));
                writer.Write(',');
                writer.Write(psiBc.ToString("F6", CultureInfo.InvariantCulture));
                writer.Write(',');
                writer.WriteLine(magnitude.ToString("F6", CultureInfo.InvariantCulture));
            }
        }
    }

    static void WriteWaveformSvg(string path, List<ExportedPattern> patterns) {
        const int width = 960;
        const int height = 360;
        const float margin = 40f;
        var builder = new StringBuilder();
        builder.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
        builder.AppendLine($"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{width}\" " +
                           $"height=\"{height}\" viewBox=\"0 0 {width} {height}\">");
        builder.AppendLine("<rect width=\"100%\" height=\"100%\" fill=\"#101418\"/>");
        builder.AppendLine("<text x=\"16\" y=\"24\" fill=\"#e6edf3\" font-family=\"monospace\" " +
                           "font-size=\"14\">Ideal line-to-line waveform (normalised to Vdc)</text>");
        float plotWidth = width - 2f * margin;
        float plotHeight = height - 2f * margin;
        builder.AppendLine($"<line x1=\"{margin}\" y1=\"{margin + plotHeight / 2f}\" " +
                           $"x2=\"{margin + plotWidth}\" y2=\"{margin + plotHeight / 2f}\" " +
                           "stroke=\"#33404d\" stroke-width=\"1\"/>");
        string[] colors = { "#4fc3f7", "#ffb74d", "#81c784", "#e57373" };
        for (int index = 0; index < patterns.Count; index++) {
            ExportedPattern exported = patterns[index];
            var points = new StringBuilder();
            for (int i = 0; i <= WaveformSamplesPerCycle; i += 4) {
                float phase = 2f * MathF.PI * i / WaveformSamplesPerCycle;
                float value = exported.Pattern.LineToLineVab(phase);
                float x = margin + plotWidth * i / WaveformSamplesPerCycle;
                float y = margin + plotHeight / 2f - value * plotHeight * 0.4f;
                points.Append(x.ToString("F1", CultureInfo.InvariantCulture)).Append(',')
                    .Append(y.ToString("F1", CultureInfo.InvariantCulture)).Append(' ');
            }

            string color = colors[index % colors.Length];
            builder.AppendLine($"<polyline fill=\"none\" stroke=\"{color}\" stroke-width=\"1.5\" " +
                               $"points=\"{points}\"/>");
            builder.AppendLine($"<text x=\"{margin + 8}\" y=\"{margin + 18 + 18 * index}\" " +
                               $"fill=\"{color}\" font-family=\"monospace\" font-size=\"12\">" +
                               $"{exported.PatternId} / beta {exported.BetaDeg:F0} deg</text>");
        }

        builder.AppendLine("</svg>");
        File.WriteAllText(path, builder.ToString(), new UTF8Encoding(false));
    }

    static void WriteFluxSvg(string path, List<ExportedPattern> patterns) {
        const int width = 520;
        const int height = 520;
        const float margin = 40f;
        float plot = width - 2f * margin;
        var builder = new StringBuilder();
        builder.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
        builder.AppendLine($"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{width}\" " +
                           $"height=\"{height}\" viewBox=\"0 0 {width} {height}\">");
        builder.AppendLine("<rect width=\"100%\" height=\"100%\" fill=\"#101418\"/>");
        builder.AppendLine("<text x=\"16\" y=\"24\" fill=\"#e6edf3\" font-family=\"monospace\" " +
                           "font-size=\"14\">Ideal flux trajectory psi_ab / psi_bc " +
                           "(no R, no saturation)</text>");
        builder.AppendLine($"<line x1=\"{width / 2f}\" y1=\"{margin}\" x2=\"{width / 2f}\" " +
                           $"y2=\"{margin + plot}\" stroke=\"#33404d\" stroke-width=\"1\"/>");
        builder.AppendLine($"<line x1=\"{margin}\" y1=\"{height / 2f}\" x2=\"{margin + plot}\" " +
                           $"y2=\"{height / 2f}\" stroke=\"#33404d\" stroke-width=\"1\"/>");
        string[] colors = { "#4fc3f7", "#ffb74d", "#81c784", "#e57373" };
        float scale = plot * 0.35f;
        for (int index = 0; index < patterns.Count; index++) {
            ExportedPattern exported = patterns[index];
            var points = new StringBuilder();
            for (int i = 0; i <= WaveformSamplesPerCycle; i += 4) {
                float phase = 2f * MathF.PI * i / WaveformSamplesPerCycle;
                (float psiAb, float psiBc) = ModulationTestSupport.FluxAtAngle(exported.Pattern, phase);
                float x = width / 2f + psiAb * scale;
                float y = height / 2f - psiBc * scale;
                points.Append(x.ToString("F1", CultureInfo.InvariantCulture)).Append(',')
                    .Append(y.ToString("F1", CultureInfo.InvariantCulture)).Append(' ');
            }

            string color = colors[index % colors.Length];
            builder.AppendLine($"<polyline fill=\"none\" stroke=\"{color}\" stroke-width=\"1.5\" " +
                               $"points=\"{points}\"/>");
            builder.AppendLine($"<text x=\"{margin + 8}\" y=\"{height - 20 - 16 * index}\" " +
                               $"fill=\"{color}\" font-family=\"monospace\" font-size=\"12\">" +
                               $"{exported.PatternId} / beta {exported.BetaDeg:F0} deg</text>");
        }

        builder.AppendLine("</svg>");
        File.WriteAllText(path, builder.ToString(), new UTF8Encoding(false));
    }

    // ---------------------------------------------------------------------------------------------
    // Reporting
    // ---------------------------------------------------------------------------------------------

    static void PrintStageWindows(PreviewRun run, CompiledTractionProgram program) {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        Console.WriteLine($"stage windows (effective stage; first occurrence; {run.Snapshots.Count} ticks):");
        foreach (TickSnapshot snapshot in run.Snapshots) {
            string stage = snapshot.StageEffective ?? "<none>";
            if (!seen.Add(stage)) {
                continue;
            }

            Console.WriteLine($"  {stage,-20} t={snapshot.TimeSeconds,7:F3}s axis={snapshot.AxisValue,8:F3} " +
                              $"fe={snapshot.ElectricalHz,7:F2}Hz fc={snapshot.CarrierHz,7:F2}Hz " +
                              $"kind={snapshot.Kind} pattern={snapshot.PatternId} " +
                              $"pulses={snapshot.Pulses} edges={snapshot.EdgesPerLegPerCycle} " +
                              $"fold={snapshot.FoldAngleDeg:F3}deg demand={snapshot.VoltageDemandV:F1}V " +
                              $"actual={snapshot.ActualFundamentalV:F1}V limit={snapshot.Limit}");
        }

        Console.WriteLine($"timeline transitions ({run.Transitions.Count}):");
        foreach (TimelineTransition transition in run.Transitions) {
            Console.WriteLine($"  t={transition.TimeSeconds,7:F3}s axis={transition.AxisValue,8:F3} " +
                              $"{transition.FromStage ?? "<none>",-20} -> " +
                              $"{transition.ToStage ?? "<none>",-20} " +
                              $"left_carrier={transition.RequestedCarrierLeftHz:F2}Hz " +
                              $"pattern={transition.PatternId} kind={transition.Kind}/{transition.Reason}");
        }

        _ = program;
    }

    static void PrintArtifacts(params string[] paths) {
        Console.WriteLine("artifacts:");
        foreach (string path in paths) {
            Console.WriteLine($"  {path}");
        }
    }

    static void PrintRunSummary(PreviewRun first, PreviewRun second, CompiledTractionProgram program) {
        Console.WriteLine($"summary: program={program.Id} " +
                          $"max_fe={first.Snapshots.Max(s => s.ElectricalHz):F2}Hz " +
                          $"max_carrier={first.Snapshots.Max(s => s.CarrierHz):F1}Hz " +
                          $"audio_peak={first.MaxPeak:F4} rms={first.Rms:F5} " +
                          $"boundary_max_step={first.MaxBoundaryStep:F4} " +
                          $"stage_map_switches={first.AcousticMapSwitches} " +
                          $"missing_stage_map={first.MissingStageMap} " +
                          $"ticks(block {first.BlockFrames}/{second.BlockFrames})=" +
                          $"{first.Snapshots.Count}/{second.Snapshots.Count}");
        Check(first.Snapshots.Count > 0 && first.Snapshots.Count == second.Snapshots.Count,
            "both block-size runs produced the same physics tick count");
    }

    // ---------------------------------------------------------------------------------------------
    // Measurement helpers
    // ---------------------------------------------------------------------------------------------

    static double GoertzelMagnitude(ReadOnlySpan<float> samples, float frequencyHz) {
        int n = samples.Length;
        if (n == 0 || !(frequencyHz > 0f) || frequencyHz >= SampleRate * 0.5f) {
            return 0.0;
        }

        double omega = 2.0 * Math.PI * frequencyHz / SampleRate;
        double coeff = 2.0 * Math.Cos(omega);
        double s1 = 0.0;
        double s2 = 0.0;
        for (int i = 0; i < n; i++) {
            double s0 = samples[i] + coeff * s1 - s2;
            s2 = s1;
            s1 = s0;
        }

        double real = s1 - s2 * Math.Cos(omega);
        double imaginary = s2 * Math.Sin(omega);
        return Math.Sqrt(real * real + imaginary * imaginary) * (2.0 / n);
    }

    static float PeakFrequency(ReadOnlySpan<float> samples) {
        const int fftSize = 8192;
        int count = Math.Min(samples.Length, fftSize);
        if (count < 64) {
            return 0f;
        }

        var re = new double[fftSize];
        var im = new double[fftSize];
        for (int i = 0; i < count; i++) {
            double window = 0.5 - 0.5 * Math.Cos(2.0 * Math.PI * i / (count - 1));
            re[i] = samples[i] * window;
        }

        for (int i = 1, j = 0; i < fftSize; i++) {
            int bit = fftSize >> 1;
            for (; (j & bit) != 0; bit >>= 1) {
                j ^= bit;
            }

            j ^= bit;
            if (i < j) {
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
        }

        for (int length = 2; length <= fftSize; length <<= 1) {
            double angle = -2.0 * Math.PI / length;
            double wReal = Math.Cos(angle);
            double wImaginary = Math.Sin(angle);
            for (int start = 0; start < fftSize; start += length) {
                double curReal = 1.0;
                double curImaginary = 0.0;
                int half = length >> 1;
                for (int k = 0; k < half; k++) {
                    int even = start + k;
                    int odd = even + half;
                    double oddReal = re[odd] * curReal - im[odd] * curImaginary;
                    double oddImaginary = im[odd] * curImaginary + re[odd] * curReal;
                    re[odd] = re[even] - oddReal;
                    im[odd] = im[even] - oddImaginary;
                    re[even] += oddReal;
                    im[even] += oddImaginary;
                    double nextReal = curReal * wReal - curImaginary * wImaginary;
                    curImaginary = curReal * wImaginary + curImaginary * wReal;
                    curReal = nextReal;
                }
            }
        }

        int peakBin = 1;
        double peak = 0.0;
        int maxBin = (int)(20000.0 * fftSize / SampleRate);
        for (int bin = 1; bin < Math.Min(fftSize / 2, maxBin); bin++) {
            double magnitude = re[bin] * re[bin] + im[bin] * im[bin];
            if (magnitude > peak) {
                peak = magnitude;
                peakBin = bin;
            }
        }

        return (float)(peakBin * (double)SampleRate / fftSize);
    }

    static void Check(bool condition, string message) {
        _checks++;
        if (condition) {
            return;
        }

        _failures++;
        Console.WriteLine($"  FAIL {message}");
    }

    static void CheckNear(float actual, float expected, float tolerance, string message) {
        Check(float.IsFinite(actual) && MathF.Abs(actual - expected) <= tolerance,
            $"{message} (actual={actual:G9}, expected={expected:G9}, tol={tolerance:G3})");
    }
}
