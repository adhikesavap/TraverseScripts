using System.Text.RegularExpressions;

namespace TraverseScripts;

/// <summary>A .sql file outside the three databases' release scripts, and where it sits.</summary>
internal sealed record SupplementalFile(string Path, string Location, string FileName)
{
    public string Display => $"{Location}\\{FileName}";
}

/// <summary>
/// The SQL the three release globs never reach:
///
///   1. release-folder files no database glob claims (a stand-alone Extras.sql,
///      variants with a leading underscore the runner skips),
///   2. root-level scripts,
///   3. the non-release folders, recursively (Report Scripts, ...).
///
/// Procedures requested by a module list and reported "not found" are often defined here and
/// nowhere else - for example report procedures kept in a root-level script or in a
/// Report Scripts\ folder.
///
/// None of this is release-ordered, so "newest wins" has no meaning across it. Discover returns a
/// fixed search order instead - versioned files newest release first, then the root, then the
/// non-release folders, each by name descending as the runner lists files - and callers report
/// every other definition beside the one they take.
/// </summary>
internal static partial class SupplementalSources
{
    public const string Name = "Supplemental";

    /// <summary>
    /// Module mode's output target for these procedures. Its patterns are empty, so every pass
    /// that walks the release folders by target skips it; only WriteOutputs and the manifest
    /// see it.
    /// </summary>
    public static readonly DatabaseTarget Target = new(
        Name,
        ProcPatterns: [],
        SchemaPatterns: [],
        DatabaseAliases: [],
        RunHint: "NOT from a release script - review before running. Each procedure's banner names its"
            + " source file and the database that file USEs; run it against that database")
    {
        // Never swept as a database: sweep mode writes these through SupplementalSweep instead.
        SweepPattern = string.Empty,
    };

    public static IReadOnlyList<SupplementalFile> Discover(
        string sqlRoot,
        IReadOnlyList<VersionFolder> catalog,
        DatabaseTarget[] targets)
    {
        var files = new List<SupplementalFile>();
        var releases = catalog.Where(v => v.Version > new Version(0, 0)).OrderByDescending(v => v.Version);

        foreach (var folder in releases)
        {
            var claimed = targets
                .Where(t => t.SweepPattern.Length > 0)
                .SelectMany(t => Directory.GetFiles(folder.Path, t.SweepPattern))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var file in ByNameDescending(Directory.GetFiles(folder.Path, "*.sql")))
            {
                if (!claimed.Contains(file))
                    files.Add(new SupplementalFile(file, folder.Name, System.IO.Path.GetFileName(file)));
            }
        }

        foreach (var file in ByNameDescending(Directory.GetFiles(sqlRoot, "*.sql")))
            files.Add(new SupplementalFile(file, "(SQL root)", System.IO.Path.GetFileName(file)));

        foreach (var folder in catalog.Where(v => v.Version == new Version(0, 0)).OrderBy(v => v.Name, StringComparer.OrdinalIgnoreCase))
        {
            foreach (var file in ByNameDescending(Directory.GetFiles(folder.Path, "*.sql", SearchOption.AllDirectories)))
            {
                files.Add(new SupplementalFile(
                    file,
                    System.IO.Path.GetRelativePath(sqlRoot, System.IO.Path.GetDirectoryName(file)!),
                    System.IO.Path.GetFileName(file)));
            }
        }

        return files;
    }

    /// <summary>
    /// The database the last USE statement in this batch switches to, or null if it has none.
    /// Procedure bodies cannot contain USE, so a match is always a real switch for what follows.
    /// </summary>
    public static string? UseDatabaseIn(string batch)
    {
        var matches = UseStatement().Matches(SqlScanner.StripComments(batch));

        return matches.Count > 0 ? matches[^1].Groups["db"].Value : null;
    }

    private static IEnumerable<string> ByNameDescending(IEnumerable<string> files) =>
        files.OrderByDescending(f => f, StringComparer.OrdinalIgnoreCase);

    [GeneratedRegex(@"^[ \t]*USE\s+\[?(?<db>[^\]\s;]+)", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex UseStatement();
}
