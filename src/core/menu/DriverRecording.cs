using System;
using System.Collections.Generic;
using System.IO;
using BusDriver.Core.Game;
using MenuPlacement = BusDriver.Core.Game.SiiPlacement;
using BusDriver.Core.fs;
using BusDriver.Core.fs.units;
using BusDriver.Core.Vfs;

namespace BusDriver.Core.menu;

/// <summary>
/// A parsed <c>driver_recorder</c> document: the start pose plus the 30 Hz samples.
///
/// <para>Playback intentionally stores no positions: the recording only carries world-space linear
/// and angular velocities, so the vehicle pose is integrated from <see cref="InitialPlacement"/>.
/// That is what lets the menu replay a drive on the small <c>ui.mbd</c> map without animation data.</para>
/// </summary>
public sealed class DriverRecording {
    /// <summary>Fixed simulation step used by the recordings (30 Hz).</summary>
    public const float TickSeconds = 1f / 30f;

    public string SourcePath { get; }
    public MenuPlacement InitialPlacement { get; }
    public IReadOnlyList<DriverRecorderEntry> Entries { get; }
    public IReadOnlyList<string> Errors { get; }

    DriverRecording(string sourcePath, MenuPlacement initialPlacement,
        IReadOnlyList<DriverRecorderEntry> entries, IReadOnlyList<string> errors) {
        SourcePath = sourcePath;
        InitialPlacement = initialPlacement;
        Entries = entries;
        Errors = errors;
    }

    public int Count => Entries.Count;

    /// <summary>Playback length in seconds at the fixed 30 Hz step.</summary>
    public float DurationSeconds => Count * TickSeconds;

    public bool IsValid => Errors.Count == 0 && Count > 0;

    /// <summary>
    /// Loads and validates one recording. Throws <see cref="InvalidDataException"/> only for
    /// structural failures (missing document/recorder/entries); field problems are reported through
    /// <see cref="Errors"/> so the caller can refuse the scene without a crash.
    /// </summary>
    public static DriverRecording Load(string path, IVirtualFileSystem? fileSystem = null,
        IUnitFactory? unitFactory = null) {
        if (string.IsNullOrWhiteSpace(path)) {
            throw new ArgumentException("录像路径为空", nameof(path));
        }

        var document = new SiiNunit(path, unitFactory ?? CoreUnitFactory.Instance, fileSystem);

        DriverRecorder? recorder = null;
        foreach (Unit unit in document.unitMap.Values) {
            if (unit is DriverRecorder found) {
                recorder = found;
                break;
            }
        }
        if (recorder == null) {
            throw new InvalidDataException($"{path}: 缺少 driver_recorder 单元");
        }
        if (recorder.EntryUnits.Length == 0) {
            throw new InvalidDataException($"{path}: driver_recorder.entries 为空");
        }

        var errors = new List<string>();
        if (recorder.parseError.Length > 0) {
            errors.Add(recorder.parseError);
        }
        for (int i = 0; i < recorder.EntryUnits.Length; i++) {
            string entryError = recorder.EntryUnits[i].parseError;
            if (entryError.Length > 0) {
                errors.Add($"entries[{i}]: {entryError}");
            }
        }

        return new DriverRecording(path, recorder.initialPlacement, recorder.EntryUnits, errors);
    }
}



