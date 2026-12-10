namespace TraverseScripts;

internal sealed record VersionFolder(string Name, string Path, Version Version);

/// <summary>
/// The ordered list of vNN.NN.NNNN release folders under the SQL root.
/// Procedure extraction walks this newest-first (newest definition wins, then stops);
/// schema replay walks it oldest-first (accumulate CREATE then every ALTER).
/// </summary>
internal static class VersionCatalog
{
    public static IReadOnlyList<VersionFolder> Load(string rootFolder)
    {
        return Directory.GetDirectories(rootFolder)
            .Select(dir => new VersionFolder(System.IO.Path.GetFileName(dir), dir, ParseVersion(dir)))
            .OrderByDescending(v => v.Version)
            .ThenByDescending(v => v.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static Version ParseVersion(string folder)
    {
        string name = System.IO.Path.GetFileName(folder).TrimStart('v', 'V');

        return Version.TryParse(name, out var version)
            ? version
            : new Version(0, 0);
    }

    /// <summary>
    /// Files in one folder matching any of the patterns, de-duplicated and stably ordered
    /// so "first match in this folder wins" is deterministic across runs.
    /// </summary>
    public static IEnumerable<string> MatchingFiles(VersionFolder folder, string[] patterns)
    {
        return patterns
            .SelectMany(p => Directory.GetFiles(folder.Path, p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase);
    }
}
