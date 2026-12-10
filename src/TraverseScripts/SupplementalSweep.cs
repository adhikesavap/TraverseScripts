using System.Text;

namespace TraverseScripts;

/// <summary>
/// Sweep mode's Supplemental/ folder: every procedure defined in SQL the three release globs never
/// reach (see SupplementalSources). REFERENCE ONLY and never included in a _RunAll.sql - these
/// files target many different databases (reporting, interfaces, ...)
/// or none that they state, and carry no release order.
///
/// Because there is no release order, nothing is collapsed: every definition is kept, grouped by
/// procedure, in SupplementalSources search order - so the first copy listed is the one module
/// mode extracts.
/// </summary>
internal static class SupplementalSweep
{
    private const string Rule = "============================================================================";

    private sealed record Definition(SqlObjectRef Ref, SupplementalFile File, string? UseDatabase, bool WasAlter, string Text);

    public static void Write(string root, IReadOnlyList<SupplementalFile> files)
    {
        var definitions = new List<Definition>();

        foreach (var file in files)
        {
            string? use = null;

            foreach (var batch in SqlScanner.ReadBatches(file.Path))
            {
                use = SupplementalSources.UseDatabaseIn(batch) ?? use;

                if (SqlScanner.Identify(batch) is { Kind: SqlObjectKind.Procedure } identity)
                    definitions.Add(new Definition(identity.Refs[0], file, use, identity.WasAlter, batch));
            }
        }

        string dir = Path.Combine(root, SupplementalSources.Name);
        Directory.CreateDirectory(dir);

        // GroupBy keeps first-appearance order within each group, which is the search order.
        var byProcedure = definitions
            .GroupBy(d => d.Ref)
            .OrderBy(g => g.Key.Schema, StringComparer.OrdinalIgnoreCase)
            .ThenBy(g => g.Key.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        WriteProcedures(Path.Combine(dir, "Supplemental_Procedures.sql"), byProcedure, files.Count);
        WriteIndex(Path.Combine(dir, "Supplemental_Index.md"), byProcedure, definitions, files.Count);

        Console.WriteLine();
        Console.WriteLine($"Supplemental: {byProcedure.Count:N0} procedure(s), {definitions.Count:N0} definition(s)"
            + $" in {files.Count:N0} file(s) outside the release scripts -> {dir}");
    }

    private static void WriteProcedures(string path, List<IGrouping<SqlObjectRef, Definition>> byProcedure, int fileCount)
    {
        using var writer = new StreamWriter(path, append: false, SqlScanner.SqlFileEncoding);

        writer.WriteLine($"/* {Rule}");
        writer.WriteLine("   Supplemental_Procedures.sql");
        writer.WriteLine($"   Generated : {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        writer.WriteLine($"   Procedures: {byProcedure.Count}  ({byProcedure.Sum(g => g.Count())} definitions, {fileCount} files searched)");
        writer.WriteLine();
        writer.WriteLine("   *** REFERENCE ONLY. DO NOT RUN THIS FILE AS A WHOLE. NOT PART OF ANY _RunAll.sql. ***");
        writer.WriteLine();
        writer.WriteLine("   Every procedure defined OUTSIDE the TenantDB / Account_Admin / SharedDB");
        writer.WriteLine("   release scripts: root-level scripts, the");
        writer.WriteLine("   non-release folders (Report Scripts, ...), and release-folder");
        writer.WriteLine("   files no database glob claims (a stand-alone Extras.sql, _*.sql).");
        writer.WriteLine();
        writer.WriteLine("   These target different databases - each banner names the database its source file");
        writer.WriteLine("   USEs - and carry no release order, so NOTHING IS COLLAPSED: every definition is kept,");
        writer.WriteLine("   grouped by procedure. Within a group the order is the search order (versioned files");
        writer.WriteLine("   newest release first, then the SQL root, then non-release folders); it is not proof of");
        writer.WriteLine("   which copy is live. Bodies are verbatim from the source.");
        writer.WriteLine($"   {Rule} */");

        foreach (var group in byProcedure)
        {
            var copies = group.ToList();

            for (int i = 0; i < copies.Count; i++)
            {
                var d = copies[i];

                writer.WriteLine();
                writer.WriteLine($"/* {Rule}");
                writer.WriteLine($"   Procedure : {d.Ref.Qualified}"
                    + (copies.Count > 1 ? $"   (definition {i + 1} of {copies.Count})" : string.Empty));
                writer.WriteLine($"   Source    : {d.File.Display}");
                writer.WriteLine($"   Database  : {(d.UseDatabase is null ? "not stated - the source file has no USE before this point" : $"USE {d.UseDatabase} in the source")}");

                if (d.WasAlter)
                    writer.WriteLine("   Note      : an ALTER PROCEDURE in the source.");

                writer.WriteLine($"   {Rule} */");
                writer.WriteLine(d.Text.TrimEnd());
                writer.WriteLine("GO");
            }
        }
    }

    private static void WriteIndex(
        string path,
        List<IGrouping<SqlObjectRef, Definition>> byProcedure,
        List<Definition> definitions,
        int fileCount)
    {
        var sb = new StringBuilder();

        sb.AppendLine("# Supplemental procedures — outside the release scripts");
        sb.AppendLine();
        sb.AppendLine($"Generated `{DateTime.Now:yyyy-MM-dd HH:mm:ss}` by `TraverseScripts --sweep`.");
        sb.AppendLine();
        sb.AppendLine("Every procedure defined in SQL the three databases' release globs never reach. Bodies are in");
        sb.AppendLine("`Supplemental_Procedures.sql` — **reference only**, not part of any `_RunAll.sql`. These files");
        sb.AppendLine("carry no release order, so every definition is kept and none is claimed to be the live one.");
        sb.AppendLine();
        sb.AppendLine("| | Count |");
        sb.AppendLine("|---|---|");
        sb.AppendLine($"| Files searched | {fileCount:N0} |");
        sb.AppendLine($"| Procedures | {byProcedure.Count:N0} |");
        sb.AppendLine($"| Definitions | {definitions.Count:N0} |");
        sb.AppendLine($"| Procedures with more than one definition | {byProcedure.Count(g => g.Count() > 1):N0} |");
        sb.AppendLine();

        sb.AppendLine("## By database the source file USEs");
        sb.AppendLine();
        sb.AppendLine("| Database | Procedures |");
        sb.AppendLine("|---|---|");

        foreach (var db in byProcedure
            .GroupBy(g => g.First().UseDatabase ?? "(not stated)", StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count()))
            sb.AppendLine($"| {db.Key} | {db.Count():N0} |");

        sb.AppendLine();
        sb.AppendLine("## Procedures");
        sb.AppendLine();
        sb.AppendLine("| Procedure | Definitions | Where (search order) |");
        sb.AppendLine("|---|---|---|");

        foreach (var group in byProcedure)
        {
            string where = string.Join("<br>", group.Select(d =>
                $"`{d.File.Display}`" + (d.UseDatabase is null ? string.Empty : $" (USE {d.UseDatabase})")));

            sb.AppendLine($"| `{group.Key.Qualified}` | {group.Count()} | {where} |");
        }

        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }
}
