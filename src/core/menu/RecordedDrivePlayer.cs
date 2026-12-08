using System;
using BusDriver.Core.fs.units;

namespace BusDriver.Core.menu;

/// <summary>
/// Advances a <see cref="DriverRecording"/> at the recording's fixed 30 Hz rate, independent of the
/// render frame rate, and exposes the remaining playback time used by the menu scene director.
///
/// <para>One step consumes exactly one sample. <see cref="Advance"/> accumulates fractional frame
/// time and consumes the whole number of elapsed steps, but never more than
/// <see cref="MaxStepsPerAdvance"/> per call so a long hitch cannot skip a large part of the drive.</para>
/// </summary>
public sealed class RecordedDrivePlayer {
    /// <summary>Upper bound of samples consumed by one <see cref="Advance"/> call.</summary>
    public const int MaxStepsPerAdvance = 4;

    readonly DriverRecording _recording;
    double _accumulator;
    int _cursor;

    public RecordedDrivePlayer(DriverRecording recording, float tickSeconds = DriverRecording.TickSeconds) {
        _recording = recording ?? throw new ArgumentNullException(nameof(recording));
        if (!(tickSeconds > 0f) || !float.IsFinite(tickSeconds)) {
            throw new ArgumentOutOfRangeException(nameof(tickSeconds), "步长必须为正数");
        }
        TickSeconds = tickSeconds;
    }

    public float TickSeconds { get; }
    public int Count => _recording.Count;
    public int Cursor => _cursor;

    public bool Finished => _cursor >= Count;

    /// <summary>Seconds of recording left, computed exactly like the original scene timer.</summary>
    public float RemainingSeconds => (Count - _cursor) * TickSeconds;

    /// <summary>Fractional time not yet converted into a step (0 … tick).</summary>
    public double PendingSeconds => _accumulator;

    public bool TryPeek(out DriverRecorderEntry entry) {
        if (_cursor >= Count) {
            entry = null!;
            return false;
        }
        entry = _recording.Entries[_cursor];
        return true;
    }

    /// <summary>Consumes exactly one sample.</summary>
    public bool Step(out DriverRecorderEntry entry) {
        if (_cursor >= Count) {
            entry = null!;
            return false;
        }
        entry = _recording.Entries[_cursor++];
        return true;
    }

    /// <summary>
    /// Advances by <paramref name="deltaSeconds"/> of real time. Returns the number of samples
    /// consumed (0 … <see cref="MaxStepsPerAdvance"/>); backlog beyond the cap is dropped.
    /// </summary>
    public int Advance(float deltaSeconds) {
        if (!float.IsFinite(deltaSeconds) || deltaSeconds <= 0f) {
            return 0;
        }

        _accumulator += deltaSeconds;
        int steps = 0;
        while (_accumulator >= TickSeconds && steps < MaxStepsPerAdvance) {
            _accumulator -= TickSeconds;
            steps++;
        }
        if (_accumulator >= TickSeconds) {
            // Too much backlog (long hitch): drop it instead of fast-forwarding the drive.
            _accumulator = 0;
        }

        int consumed = 0;
        while (consumed < steps && _cursor < Count) {
            _cursor++;
            consumed++;
        }
        return consumed;
    }

    public void Reset() {
        _cursor = 0;
        _accumulator = 0;
    }
}
