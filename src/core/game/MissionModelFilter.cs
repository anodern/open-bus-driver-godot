using System;
using System.Collections.Generic;
using BusDriver.Core.fs;

namespace BusDriver.Core.Game;

/// <summary>
/// Selects the MBD <c>MissionModel</c> origins (0x10) that belong to one mission. Each record stores
/// its valid missions as base-38 <see cref="Token"/> values (e.g. <c>schoolbus2</c>), so the filter
/// reduces the route's mission identity to the same token and compares it against that list.
///
/// <para>Only the route-driving scene installs a filter. The map editor, the free-roam map scene and
/// the debug scenes leave it unset, so they keep spawning every mission model exactly as before.</para>
/// </summary>
public sealed class MissionModelFilter {
    readonly HashSet<ulong> _tokens = [];

    /// <summary>
    /// Builds a filter from mission names. Path prefixes (<c>def/mission/</c>), the <c>.sii</c>
    /// extension, a <c>mission.</c> unit prefix and letter case are ignored; anything that is not a
    /// valid mission token is skipped.
    /// </summary>
    public MissionModelFilter(IEnumerable<string>? missionNames) {
        if (missionNames == null) {
            return;
        }

        foreach (string? name in missionNames) {
            if (TryToken(name, out ulong token)) {
                _tokens.Add(token);
            }
        }
    }

    /// <summary>Filter matching the mission id and mission unit name assembled for <paramref name="route"/>.</summary>
    public static MissionModelFilter ForRoute(RouteDefinition route) {
        ArgumentNullException.ThrowIfNull(route);
        return new MissionModelFilter([route.MissionId, route.MissionUnitName]);
    }

    /// <summary>True when no mission name could be resolved; callers may treat that as "no filter".</summary>
    public bool IsEmpty => _tokens.Count == 0;

    /// <summary>Mission tokens this filter accepts (read-only view, useful for diagnostics/tests).</summary>
    public IReadOnlyCollection<ulong> Tokens => _tokens;

    /// <summary>True when the mission model lists at least one of this filter's missions.</summary>
    public bool IsVisible(MbdFile.MissionModel model) {
        if (model == null || model.missionName == null) {
            return false;
        }

        foreach (ulong mission in model.missionName) {
            if (_tokens.Contains(mission)) {
                return true;
            }
        }

        return false;
    }

    /// <summary>Converts a mission id / unit name (path, extension and case tolerated) into a token.</summary>
    public static bool TryToken(string? name, out ulong token) {
        token = 0;
        if (string.IsNullOrWhiteSpace(name)) {
            return false;
        }

        string text = name.Trim();
        int separator = Math.Max(text.LastIndexOf('/'), text.LastIndexOf('\\'));
        if (separator >= 0) {
            text = text[(separator + 1)..];
        }

        if (text.EndsWith(".sii", StringComparison.OrdinalIgnoreCase)) {
            text = text[..^4];
        }

        if (text.StartsWith("mission.", StringComparison.OrdinalIgnoreCase)) {
            text = text["mission.".Length..];
        }

        text = text.Trim().ToLowerInvariant();
        if (!Token.IsToken(text)) {
            return false;
        }

        token = Token.StringToToken(text);
        return true;
    }
}
