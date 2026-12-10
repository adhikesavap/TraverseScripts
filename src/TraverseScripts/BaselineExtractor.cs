using System.Diagnostics;

namespace TraverseScripts;

/// <summary>
/// Mode 3: read the desired state from live catalogs and emit idempotent scripts that bring any
/// database to it, whatever state it starts in.
///
/// This exists because the other two modes cannot solve the problem they were pointed at. Sweep
/// mode replays the whole release history; that can fail outright (a release adds a column with an
/// inline DEFAULT then adds a named DEFAULT for it unguarded), and it cannot bring procedures
/// current before tables are - most errors in a clone run were "Invalid column name" for columns
/// that arrive in a later release.
///
/// Reading sys.* instead removes the entire class of problem, including every static-analysis bug
/// the script scanner accumulated along the way.
/// </summary>
internal static class BaselineExtractor
{
    public static int Run(CliOptions options, DatabaseTarget[] targets)
    {
        if (string.IsNullOrWhiteSpace(options.BaselineServer))
        {
            Console.Error.WriteLine("--baseline requires --baseline-server <name>.");
            return 1;
        }

        // Default mapping is a convention; the tenant database name differs per
        // environment, so --baseline-map overrides it.
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["AccountAdmin"] = "Account_Admin",
            ["SharedDB"] = "SharedDB",
        };

        foreach (var (k, v) in options.BaselineMap)
            map[k] = v;

        if (!map.ContainsKey("TenantDB"))
            Console.WriteLine("Note: no TenantDB mapping given; pass --baseline-map TenantDB=<database> to include it.");

        string dir = Path.Combine(options.OutputRoot, $"Baseline_{DateTime.Now:yyyy-MM-dd_HHmmss}");
        var stopwatch = Stopwatch.StartNew();

        Console.WriteLine();
        Console.WriteLine("=================================================");
        Console.WriteLine("SQL Baseline - desired state from live catalogs");
        Console.WriteLine($"Server    : {options.BaselineServer}   (READ-ONLY: SELECT against sys.* only)");
        Console.WriteLine($"Databases : {string.Join(", ", map.Select(kv => $"{kv.Key}->{kv.Value}"))}");
        Console.WriteLine($"Output    : {dir}");
        Console.WriteLine("=================================================");

        var reader = new BaselineReader(options.BaselineServer);
        var releaseObjects = ReadReleaseObjectNames(options.SqlRoot, targets);
        var results = new List<BaselineDatabase>();

        foreach (var target in targets)
        {
            if (!map.TryGetValue(target.Name, out string? database))
                continue;

            Console.WriteLine();
            Console.WriteLine($"--- {target.Name} -> {database} ---");

            BaselineDatabase db;

            try
            {
                db = reader.Read(target.Name, database);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"  FAILED to read {database}: {ex.Message}");
                return 1;
            }

            Console.WriteLine($"  version       : {db.SchemaVersion ?? "unknown"}");

            // The guard that stops a stale baseline being baked into the artifact.
            if (options.RequireVersion is { } required
                && !string.Equals(db.SchemaVersion?.TrimStart('0'), required.TrimStart('0'), StringComparison.OrdinalIgnoreCase))
            {
                Console.Error.WriteLine();
                Console.Error.WriteLine($"  REFUSING TO GENERATE: {database} reports version "
                    + $"'{db.SchemaVersion ?? "unknown"}' but --require-version {required} was given.");
                Console.Error.WriteLine("  Apply the outstanding release first (RunUpdates.bat), then re-run.");
                Console.Error.WriteLine("  Generating now would bake a stale baseline into an artifact others inherit.");
                return 1;
            }

            // Classify each object as release-backed or server-only, so the 05 file can carry the
            // ones no release defines without them being mistaken for product code.
            if (releaseObjects.TryGetValue(target.Name, out var known))
            {
                foreach (var p in db.Programmables)
                    p.ServerOnly = !known.Contains($"{p.Schema}.{p.Name}");
            }

            Console.WriteLine($"  schemas       : {db.Schemas.Count}");
            Console.WriteLine($"  assemblies    : {db.Assemblies.Count}");
            Console.WriteLine($"  table types   : {db.TableTypes.Count:N0}");
            Console.WriteLine($"  tables        : {db.Tables.Count:N0}  ({db.Tables.Sum(t => t.Columns.Count):N0} columns)");
            Console.WriteLine($"  constraints   : {db.Constraints.Count:N0}");
            Console.WriteLine($"  indexes       : {db.Indexes.Count:N0}");
            Console.WriteLine($"  programmables : {db.Programmables.Count(p => !p.ServerOnly):N0} release-backed, "
                + $"{db.Programmables.Count(p => p.ServerOnly):N0} server-only");

            BaselineWriter.Write(dir, db, target, options.IncludeServerOnly);
            results.Add(db);
        }

        if (results.Count == 0)
        {
            Console.Error.WriteLine("Nothing read - check --baseline-map.");
            return 1;
        }

        BaselineWriter.WriteRunAllAndManifest(dir, results, targets, options.IncludeServerOnly);
        stopwatch.Stop();

        int files = Directory.GetFiles(dir, "*.*", SearchOption.AllDirectories).Length;

        Console.WriteLine();
        Console.WriteLine("=================================================");
        Console.WriteLine($"Done in {stopwatch.Elapsed.TotalSeconds:F1}s. {files} file(s) in {dir}");
        Console.WriteLine("Every file is idempotent: re-running changes nothing.");
        Console.WriteLine("Nothing was written to any database - this mode only reads sys.* catalogs.");
        Console.WriteLine("=================================================");

        return 0;
    }

    /// <summary>
    /// Every object name any release script defines, per database. Used only to label objects as
    /// release-backed or server-only; the definitions themselves come from the catalogs.
    ///
    /// Deliberately cheap and name-only. Getting the definition right from scripts is the hard
    /// problem this mode exists to avoid.
    /// </summary>
    private static Dictionary<string, HashSet<string>> ReadReleaseObjectNames(
        string sqlRoot, DatabaseTarget[] targets)
    {
        var result = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

        if (!Directory.Exists(sqlRoot))
            return result;

        var versions = VersionCatalog.Load(sqlRoot)
            .Where(v => v.Version > new Version(0, 0))
            .ToList();

        foreach (var target in targets)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var folder in versions)
            {
                foreach (string file in Directory.GetFiles(folder.Path, target.SweepPattern))
                {
                    foreach (string batch in SqlScanner.ReadBatches(file))
                    {
                        foreach (var obj in SqlScanner.IdentifyAll(batch))
                            names.Add($"{obj.Ref.Schema}.{obj.Ref.Name}");
                    }
                }
            }

            result[target.Name] = names;
            Console.WriteLine($"  {target.Name,-16} {names.Count,6:N0} object name(s) defined by release scripts");
        }

        return result;
    }
}
