using System.Text;
using Microsoft.Data.SqlClient;

namespace TraverseScripts;

/// <summary>What a tenant database actually holds, from its catalogs.</summary>
internal sealed class LiveSchema
{
    /// <summary>schema.name -> (sys.objects.type, sys.sql_modules.definition).</summary>
    public Dictionary<string, (string Type, string Definition)> Modules { get; } = new(ObjectKey.Comparer);

    /// <summary>CLR procedures/functions/triggers: compiled, no T-SQL body to compare.</summary>
    public HashSet<string> ClrObjects { get; } = new(ObjectKey.Comparer);

    public Dictionary<string, List<string>> TableTypes { get; } = new(ObjectKey.Comparer);

    public Dictionary<string, List<string>> Tables { get; } = new(ObjectKey.Comparer);

    public int? MaxPatchNumber { get; set; }

    /// <summary>
    /// SELECTs against sys.* and SchemaChangeLog only, on an ApplicationIntent=ReadOnly connection.
    /// </summary>
    public static LiveSchema Read(SqlLogin login, string database)
    {
        var live = new LiveSchema();
        using var cn = new SqlConnection(login.ConnectionString(database, readOnly: true));
        cn.Open();

        foreach (var row in Rows(cn, """
            SELECT SCHEMA_NAME(o.schema_id), o.name, o.type, m.definition
            FROM sys.sql_modules m
            JOIN sys.objects o ON o.object_id = m.object_id
            WHERE o.type IN ('P','FN','IF','TF','V','TR') AND o.is_ms_shipped = 0;
            """))
            live.Modules[ObjectKey.Of(row[0], row[1])] = (row[2].Trim(), row[3]);

        foreach (var row in Rows(cn, "SELECT SCHEMA_NAME(schema_id), name FROM sys.objects WHERE type IN ('PC','FS','FT','TA','AF');"))
            live.ClrObjects.Add(ObjectKey.Of(row[0], row[1]));

        foreach (var row in Rows(cn, """
            SELECT SCHEMA_NAME(tt.schema_id), tt.name, c.name
            FROM sys.table_types tt
            JOIN sys.columns c ON c.object_id = tt.type_table_object_id
            WHERE tt.is_user_defined = 1
            ORDER BY 1, 2, c.column_id;
            """))
            Add(live.TableTypes, ObjectKey.Of(row[0], row[1]), row[2]);

        foreach (var row in Rows(cn, """
            SELECT SCHEMA_NAME(t.schema_id), t.name, c.name
            FROM sys.tables t
            JOIN sys.columns c ON c.object_id = t.object_id
            WHERE t.is_ms_shipped = 0
            ORDER BY 1, 2, c.column_id;
            """))
            Add(live.Tables, ObjectKey.Of(row[0], row[1]), row[2]);

        foreach (var row in Rows(cn, """
            IF OBJECT_ID(N'[Tenant_Data].[SchemaChangeLog]', N'U') IS NOT NULL
                SELECT MAX(PatchNumber) FROM [Tenant_Data].[SchemaChangeLog];
            """))
            live.MaxPatchNumber = int.TryParse(row[0], out int fix) ? fix : null;

        return live;
    }

    private static void Add(Dictionary<string, List<string>> map, string key, string column)
    {
        if (!map.TryGetValue(key, out var columns))
            map[key] = columns = [];

        columns.Add(column);
    }

    private static IEnumerable<string[]> Rows(SqlConnection cn, string sql)
    {
        using var cmd = cn.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 600;
        using var r = cmd.ExecuteReader();

        while (r.Read())
        {
            var row = new string[r.FieldCount];

            for (int i = 0; i < r.FieldCount; i++)
                row[i] = r.IsDBNull(i) ? string.Empty : Convert.ToString(r.GetValue(i))!;

            yield return row;
        }
    }
}

/// <summary>One difference between release history and the live database.</summary>
internal sealed record VerifyFinding(string Category, string Object, string Detail);

/// <summary>
/// Mode 5: compare one live tenant database with the newest release definitions in a sweep
/// bundle. READ-ONLY - see <see cref="LiveSchema.Read"/>.
///
/// Exact where the bundle is exact: procedure, function, view and trigger definitions (normalised
/// as Check-Drift.ps1 does) and table-type column lists. Approximate for tables and columns, which
/// come from a static replay of 02_Tables.sql (see TableReplay) - that part is labelled as such in
/// every report, and never presented as proof of equivalence.
/// </summary>
internal static class TenantDbVerifier
{
    public const int Clean = 0;
    public const int CouldNotRun = 1;
    public const int Differences = 2;

    private const string Rule = "============================================================";

    public static int Run(CliOptions options)
    {
        var console = new SystemConsole();

        if (!TenantDbDeployer.TryLogin(options, console, out var login))
            return CouldNotRun;

        string? bundle = options.Bundle ?? NewestBundle(options.OutputRoot);

        if (bundle is null || !Directory.Exists(Path.Combine(bundle, "TenantDB")))
        {
            console.Error($"No sweep bundle with a TenantDB folder found{(bundle is null ? $" under {options.OutputRoot}" : $" at {bundle}")}.");
            console.Error("Run: dotnet run -- --sweep   (or pass --bundle <path>)");
            return CouldNotRun;
        }

        string db = options.Database!;
        string[] own = [db, "TenantDB"];

        console.Line();
        console.Line(Rule);
        console.Line("TenantDB Verification - READ ONLY");
        console.Line(Rule);
        console.Line($"Server       : {options.Server}");
        console.Line($"Database     : {db}");
        console.Line($"Bundle       : {bundle}");
        console.Line($"Bundle spans : {BundleReleases(bundle) ?? "(unknown - no _RunAll.sql header)"}");

        ExpectedSchema expected;
        LiveSchema live;

        try
        {
            expected = ExpectedSchema.FromBundle(Path.Combine(bundle, "TenantDB"), own);
            live = LiveSchema.Read(login, db);
        }
        catch (SqlException ex)
        {
            console.Error($"Could not read {db}: {ex.Message}");
            return CouldNotRun;
        }

        console.Line($"DB version   : {(live.MaxPatchNumber is { } fix ? $"v01.00.{fix:0000}" : "(no [Tenant_Data].[SchemaChangeLog])")}");
        console.Line(Rule);

        if (live.MaxPatchNumber is { } current && BundleLast(bundle) is { } last && current < last)
        {
            console.Line($"NOTE: the database is at v01.00.{current:0000}, the bundle at v01.00.{last:0000}. Differences are");
            console.Line("      expected until the missing releases are deployed.");
        }

        var findings = Compare(expected, live, own);

        PrintSummary(console, expected, live, findings);

        string report = WriteReport(options.OutputRoot, db, options.Server!, bundle, live, findings);
        console.Line($"Full report  : {report}");
        console.Line(Rule);

        return findings.Count == 0 ? Clean : Differences;
    }

    internal static List<VerifyFinding> Compare(ExpectedSchema expected, LiveSchema live, IReadOnlyList<string> own)
    {
        var findings = new List<VerifyFinding>();

        foreach (var (key, module) in expected.Modules.OrderBy(k => k.Key, ObjectKey.Comparer))
        {
            if (live.ClrObjects.Contains(key))
                continue;

            if (!live.Modules.TryGetValue(key, out var actual))
                findings.Add(new($"Missing {module.Kind.ToLowerInvariant()}", key, $"defined by {module.Release}"));
            else if (DefinitionNormalizer.Normalize(actual.Definition, own) != module.Normalized)
                findings.Add(new($"Different {module.Kind.ToLowerInvariant()} definition", key, $"newest release definition is {module.Release}"));
        }

        foreach (var (key, actual) in live.Modules.OrderBy(k => k.Key, ObjectKey.Comparer))
        {
            if (!expected.Modules.ContainsKey(key))
                findings.Add(new($"Extra {KindOf(actual.Type)}", key, NotExpected(expected, key)));
        }

        foreach (var (key, (release, columns)) in expected.TableTypes.OrderBy(k => k.Key, ObjectKey.Comparer))
        {
            if (!live.TableTypes.TryGetValue(key, out var actual))
                findings.Add(new("Missing type", key, $"defined by {release}"));
            else if (columns is null)
                findings.Add(new("Type not verified", key, $"the {release} CREATE TYPE could not be isolated"));
            else if (!columns.SequenceEqual(actual, StringComparer.OrdinalIgnoreCase))
                findings.Add(new("Different type definition", key,
                    $"{release} has ({string.Join(", ", columns)}); live has ({string.Join(", ", actual)})"));
        }

        foreach (var key in live.TableTypes.Keys.Where(k => !expected.TableTypes.ContainsKey(k)).Order(ObjectKey.Comparer))
            findings.Add(new("Extra type", key, NotExpected(expected, key)));

        foreach (var (key, columns) in expected.Tables.Tables.OrderBy(k => k.Key, ObjectKey.Comparer))
        {
            if (!live.Tables.TryGetValue(key, out var actual))
            {
                findings.Add(new("Missing table", key, "created by the release history (approximate replay)"));
                continue;
            }

            foreach (string column in columns.Where(c => !actual.Contains(c, StringComparer.OrdinalIgnoreCase)))
                findings.Add(new("Missing column", $"{key}.{column}", "added by the release history (approximate replay)"));

            foreach (string column in actual.Where(c => !columns.Contains(c, StringComparer.OrdinalIgnoreCase)))
                findings.Add(new("Extra column", $"{key}.{column}", "not in the replayed release DDL"));
        }

        foreach (var key in live.Tables.Keys.Where(k => !expected.Tables.Tables.ContainsKey(k)).Order(ObjectKey.Comparer))
            findings.Add(new("Extra table", key, "not created by the replayed release DDL"));

        return findings;
    }

    private static string NotExpected(ExpectedSchema expected, string key) =>
        expected.DroppedLater.TryGetValue(key, out string? release)
            ? $"on the server, but {release} dropped it"
            : "on the server, no release defines it";

    private static string KindOf(string type) => type switch
    {
        "P" => "procedure",
        "V" => "view",
        "TR" => "trigger",
        _ => "function",
    };

    private static void PrintSummary(IOperatorConsole console, ExpectedSchema expected, LiveSchema live, List<VerifyFinding> findings)
    {
        console.Line();
        console.Line($"Compared     : {expected.Modules.Count:N0} code objects, {expected.TableTypes.Count:N0} table types (exact);");
        console.Line($"               {expected.Tables.Tables.Count:N0} tables replayed from 02_Tables.sql vs {live.Tables.Count:N0} live (approximate)");
        console.Line();

        if (findings.Count == 0)
        {
            console.Line("No differences found in what this check covers (see Limitations in the report).");
            return;
        }

        foreach (var group in findings.GroupBy(f => f.Category).OrderBy(g => g.Key))
        {
            console.Line($"  {group.Key,-36} {group.Count(),6:N0}");

            foreach (var f in group.Take(5))
                console.Line($"      {f.Object}  - {f.Detail}");

            if (group.Count() > 5)
                console.Line($"      ... {group.Count() - 5:N0} more in the report");
        }
    }

    private static string WriteReport(
        string outputRoot, string db, string server, string bundle, LiveSchema live, List<VerifyFinding> findings)
    {
        Directory.CreateDirectory(outputRoot);
        string path = Path.Combine(outputRoot, $"Verify_{db}_{DateTime.Now:yyyy-MM-dd_HHmmss}.md");
        var sb = new StringBuilder();

        sb.AppendLine($"# TenantDB verification - {db}");
        sb.AppendLine();
        sb.AppendLine($"- Server: `{server}`  ");
        sb.AppendLine($"- Database version: `{(live.MaxPatchNumber is { } fix ? $"v01.00.{fix:0000}" : "unknown")}`  ");
        sb.AppendLine($"- Bundle: `{bundle}`  ");
        sb.AppendLine($"- Generated: `{DateTime.Now:yyyy-MM-dd HH:mm:ss}` - read-only; nothing was changed");
        sb.AppendLine();
        sb.AppendLine("## Limitations");
        sb.AppendLine();
        sb.AppendLine("- **Code objects and table types are exact** comparisons against the newest release definition,");
        sb.AppendLine("  normalised as `Check-Drift.ps1` does (verb, brackets, whitespace, self-qualifiers).");
        sb.AppendLine("- **Tables and columns are approximate.** They come from replaying every CREATE/ALTER/DROP TABLE");
        sb.AppendLine("  in `02_Tables.sql` as if each ran. DDL inside dynamic SQL, `SELECT ... INTO`, and IF branches");
        sb.AppendLine("  that did not run are not modelled, so a MISSING/EXTRA table or column is a lead to check, not proof.");
        sb.AppendLine("- Indexes, constraints, permissions and data are **not** compared.");
        sb.AppendLine("- EXTRA objects are hotfixes applied out of band, dead objects, or objects created outside the");
        sb.AppendLine("  release scripts. DIFFERENT means a release not yet applied **or** a server-side change.");
        sb.AppendLine("- No difference found is not proof of equivalence - only of agreement on what was compared.");
        sb.AppendLine();
        sb.AppendLine("## Findings");
        sb.AppendLine();

        if (findings.Count == 0)
            sb.AppendLine("None.");

        foreach (var group in findings.GroupBy(f => f.Category).OrderBy(g => g.Key))
        {
            sb.AppendLine($"### {group.Key} ({group.Count():N0})");
            sb.AppendLine();
            sb.AppendLine("| Object | Detail |");
            sb.AppendLine("|---|---|");

            foreach (var f in group)
                sb.AppendLine($"| `{f.Object}` | {f.Detail} |");

            sb.AppendLine();
        }

        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return path;
    }

    private static string? NewestBundle(string outputRoot) =>
        Directory.Exists(outputRoot)
            ? Directory.GetDirectories(outputRoot, "Latest_*").Order(StringComparer.OrdinalIgnoreCase).LastOrDefault()
            : null;

    /// <summary>"v01.00.0000 -> v01.00.0003" from the bundle's _RunAll.sql header.</summary>
    private static string? BundleReleases(string bundle)
    {
        string runAll = Path.Combine(bundle, "TenantDB", "_RunAll.sql");

        return File.Exists(runAll)
            ? File.ReadLines(runAll).FirstOrDefault(l => l.TrimStart().StartsWith("Releases"))?.Split(':', 2)[1].Trim()
            : null;
    }

    private static int? BundleLast(string bundle) =>
        BundleReleases(bundle) is { } span && int.TryParse(span[^4..], out int last) ? last : null;
}
