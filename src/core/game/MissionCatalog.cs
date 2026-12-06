using System.Collections.Generic;

namespace BusDriver.Core.Game;

/// <summary>A route file that could not be catalogued (parse error, missing map, missing timetable).</summary>
public sealed class MissionCatalogError {
    public string RoutePath = "";
    public string Message = "";
}

/// <summary>
/// Result of scanning <c>def/route/*.sii</c> through the VFS. Entries are valid catalog rows; files
/// that failed are reported in <see cref="Errors"/> with the concrete mission/field/reason message.
/// </summary>
public sealed class MissionCatalog {
    readonly List<MissionCatalogEntry> _entries = [];
    readonly List<MissionCatalogError> _errors = [];

    public string RouteDirectory = MissionCatalogLoader.RouteDirectory;
    public IReadOnlyList<MissionCatalogEntry> Entries => _entries;
    public IReadOnlyList<MissionCatalogError> Errors => _errors;

    /// <summary>
    /// Entries the original route list page lists. Every parsed route is listed; a route without
    /// icon slots (shipped data: city3r, or custom routes without <c>icons[]</c>) simply draws no
    /// icon artwork on its card.
    /// </summary>
    public IReadOnlyList<MissionCatalogEntry> MenuEntries => _entries;

    internal void AddEntry(MissionCatalogEntry entry) => _entries.Add(entry);
    internal void AddError(string routePath, string message) => _errors.Add(new MissionCatalogError {
        RoutePath = routePath,
        Message = message,
    });
}
