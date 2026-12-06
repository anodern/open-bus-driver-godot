using System;
using System.IO;
using BusDriver.Core.terrain;
using Godot;

namespace BusDriver.World;

/// <summary>
/// Optional positional-parity calibration for the terrain noise field: the original builds a
/// 256×256 float table at startup (see <see cref="TerrainNoiseSampler"/>), while the port recreates it
/// by default. A local dump of the original table can be installed at startup:
///
/// <code>
/// BUSDRIVER_TERRAIN_NOISE_TABLE=D:\path\to\noise_table_a.bin
/// </code>
///
/// The file is the raw 256×256 little-endian float32 table A (262,144 bytes).
/// Table B is only used by the original for other consumers and is not needed for terrain vertex
/// displacement. The override is local-only / parity equipment: the table is not stored in the repository.
/// </summary>
public static class TerrainNoiseCalibration {
    public const string TableFileEnvVar = "BUSDRIVER_TERRAIN_NOISE_TABLE";

    static bool _configured;

    /// <summary>Loads <see cref="TableFileEnvVar"/> when set and installs it as the active table.</summary>
    public static void EnsureConfigured() {
        if (_configured) {
            return;
        }

        _configured = true;
        string path = OS.GetEnvironment(TableFileEnvVar).Trim();
        if (path.Length == 0) {
            return;
        }

        try {
            byte[] bytes = File.ReadAllBytes(path);
            if (!TerrainNoiseSampler.TrySetTableA(bytes)) {
                GD.PushWarning($"TerrainNoiseCalibration: '{path}' is not a {TerrainNoiseSampler.TableEntryCount * 4}-byte " +
                               "float table; keeping the recreated noise table.");
                return;
            }

            GD.Print($"TerrainNoiseCalibration: active table from '{path}' ({bytes.Length} B)");
        } catch (Exception e) {
            GD.PushWarning($"TerrainNoiseCalibration: failed to load '{path}': {e.Message}; " +
                           "keeping the recreated noise table.");
        }
    }
}
