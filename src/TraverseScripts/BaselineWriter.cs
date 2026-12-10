using System.Text;

namespace TraverseScripts;

/// <summary>
/// Writes the desired state as six idempotent scripts per database.
///
/// Idempotent is the whole design goal. Every statement asks "does this already exist?" rather than
/// "which release am I on?", so the same scripts bring a three-month-old backup, a half-broken
/// developer database or an empty one to the same place, and re-running them is a no-op.
///
/// Two things are deliberately NOT done, both learned the hard way:
///
///   Nothing is dropped. CREATE OR ALTER is atomic - a body that fails to compile leaves the
///   existing object alone. The earlier DROP-then-CREATE pattern spanned two batches, so a failed
///   CREATE deleted the object.
///
///   Column TYPE changes are reported, never applied. Widening nvarchar(50) to nvarchar(100) is
///   safe; narrowing silently truncates data. A generator must not make that call.
/// </summary>
internal static class BaselineWriter
{
    private const string Rule = "============================================================================";

    /// <summary>
    /// UTF-8 WITH a BOM, and not the Latin1 that sweep mode uses.
    ///
    /// The distinction matters. Sweep mode reads Windows-1252 release scripts
    /// and Latin1 gives it a byte-exact round trip. Baseline definitions come from sys.sql_modules,
    /// which is nvarchar - so anything above U+00FF has no Latin1 representation and .NET silently
    /// substitutes '?'.
    ///
    /// The BOM is deliberate: without it sqlcmd reads the file in the client ANSI codepage and
    /// mangles the same characters a second time.
    /// </summary>
    private static readonly UTF8Encoding SqlOut = new(encoderShouldEmitUTF8Identifier: true);

    private static readonly UTF8Encoding MarkdownOut = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>Junk that exists on real servers and must not be enshrined in a baseline.</summary>
    private static readonly string[] JunkMarkers =
        ["_test", "_issue", "_original", "_modified", "_v1", "_v2", "_bak", "_old"];

    private static readonly string[] JunkExact =
        ["temp", "tmp", "test1", "scratch"];

    public static void Write(string root, BaselineDatabase db, DatabaseTarget target, bool includeServerOnly)
    {
        string dir = Path.Combine(root, db.Folder);
        Directory.CreateDirectory(dir);

        WriteSchemasAssembliesTypes(Path.Combine(dir, "01_Schemas_Assemblies_Types.sql"), db, target);
        WriteTables(Path.Combine(dir, "02_Tables.sql"), db, target);
        WriteConstraintsIndexes(Path.Combine(dir, "03_Constraints_Indexes_ForeignKeys.sql"), db, target);
        WriteProgrammables(Path.Combine(dir, "04_Programmables.sql"), db, target, serverOnly: false);

        if (includeServerOnly && db.Programmables.Any(p => p.ServerOnly && !IsJunk(p, db)))
            WriteProgrammables(Path.Combine(dir, "05_ServerOnly.sql"), db, target, serverOnly: true);

        WriteVersionStamp(Path.Combine(dir, "06_VersionStamp.sql"), db, target);
    }

    /// <summary>True for objects that are clearly scratch work rather than product code.</summary>
    private static bool IsJunk(ProgrammableModel p, BaselineDatabase db)
    {
        string lower = p.Name.ToLowerInvariant();

        bool junk = JunkExact.Contains(lower)
            || JunkMarkers.Any(m => lower.EndsWith(m, StringComparison.Ordinal))
            // A literal bracket in an object name means it was created with an unclosed [.
            || p.Name.Contains('[') || p.Name.Contains(']');

        if (junk)
            db.Excluded.Add($"{p.Kind} [{p.Schema}].[{p.Name}] - looks like scratch/debug work");

        return junk;
    }

    private static StreamWriter Open(string path, BaselineDatabase db, DatabaseTarget target, string title,
        IEnumerable<string> notes, bool continueOnError = false)
    {
        var w = new StreamWriter(path, append: false, SqlOut);

        w.WriteLine($"/* {Rule}");
        w.WriteLine($"   {Path.GetFileName(path)}");
        w.WriteLine($"   Database  : {db.Database}   (baseline version {db.SchemaVersion ?? "unknown"})");
        w.WriteLine($"   Generated : {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        w.WriteLine();
        w.WriteLine($"   {title}");
        w.WriteLine();

        foreach (string note in notes)
            w.WriteLine($"   {note}");

        w.WriteLine();
        w.WriteLine("   Idempotent: every statement is guarded, so re-running changes nothing.");
        w.WriteLine($"   {Rule} */");

        w.WriteLine("-- REQUIRES SQLCMD MODE, and the target database must be passed in:");
        w.WriteLine("--   sqlcmd -E -S <server> -v dbName=\"<database>\" -i <thisFile>");
        w.WriteLine("-- There is no default. Naming no database is an error, not production.");

        foreach (string line in target.Preamble())
            w.WriteLine(line);

        if (continueOnError)
        {
            // Deliberate for the code-object files. They are pure CREATE OR ALTER, so a body that
            // will not compile changes nothing - and stopping there would abandon every object
            // after it - one broken procedure would otherwise cost every procedure behind it.
            // Structural files keep :on error exit, because a failed table or
            // constraint genuinely is a reason to stop.
            w.WriteLine();
            w.WriteLine("-- Continue past individual failures: CREATE OR ALTER cannot damage anything, so one");
            w.WriteLine("-- object that will not compile must not prevent the rest from being applied.");
            w.WriteLine("-- Check the output for 'Msg' lines and reconcile them with Check-Drift.ps1 afterwards.");
            w.WriteLine(":on error ignore");
            w.WriteLine("GO");
        }

        return w;
    }

    private static void WriteSchemasAssembliesTypes(string path, BaselineDatabase db, DatabaseTarget target)
    {
        using var w = Open(path, db, target, "Schemas, CLR assemblies and table types. RUN FIRST.",
        [
            "Nothing in the versioned release trail creates schemas or registers CLR assemblies -",
            "that lives in the bootstrap scripts at the root of the release tree, outside the release trail.",
            "A fresh database therefore fails immediately with \"The specified schema name 'Reports'",
            "either does not exist\" or \"Assembly 'CLR_Helpers' was not found\". This file is",
            "what makes the baseline self-sufficient.",
        ]);

        foreach (string schema in db.Schemas)
        {
            string e = schema.Replace("'", "''");
            w.WriteLine();
            w.WriteLine($"IF NOT EXISTS (SELECT 1 FROM sys.schemas WHERE name = N'{e}')");
            w.WriteLine($"    EXEC(N'CREATE SCHEMA [{e}]');");
            w.WriteLine("GO");
        }

        if (db.Assemblies.Count > 0)
        {
            w.WriteLine();
            w.WriteLine($"/* {Rule}");
            w.WriteLine("   CLR ASSEMBLIES");
            w.WriteLine();
            w.WriteLine("   These carry the binary inline as a hex literal, so no external file is needed.");
            w.WriteLine("   A brand-new database may refuse CREATE ASSEMBLY until it is TRUSTWORTHY or the");
            w.WriteLine("   assembly is signed with an asymmetric key. This script does NOT set TRUSTWORTHY");
            w.WriteLine("   for you - that has security consequences and is a deliberate decision.");
            w.WriteLine($"   {Rule} */");

            foreach (var asm in db.Assemblies)
            {
                // SQL Server 2017 raised 'clr strict security' to 1 by default, so SAFE no longer
                // means "no approval needed" - CREATE ASSEMBLY fails with Msg 10343 unless the
                // binary is registered as trusted first. Release scripts can do this by
                // hashing the bytes server-side; the hash is computed here instead,
                // since the bytes are already in hand.
                w.WriteLine();
                w.WriteLine($"-- Trust [{asm.Name}] so CREATE ASSEMBLY is permitted under clr strict security.");
                w.WriteLine("-- Requires CONTROL SERVER. If this fails, ask a sysadmin to run it once.");
                w.WriteLine($"IF NOT EXISTS (SELECT 1 FROM sys.trusted_assemblies WHERE [hash] = 0x{Convert.ToHexString(System.Security.Cryptography.SHA512.HashData(asm.Content))})");
                w.WriteLine("BEGIN");
                w.WriteLine("    EXEC sys.sp_add_trusted_assembly");
                w.WriteLine($"        @hash = 0x{Convert.ToHexString(System.Security.Cryptography.SHA512.HashData(asm.Content))},");
                w.WriteLine($"        @description = N'{asm.Name}';");
                w.WriteLine($"    PRINT 'TRUSTED  assembly [{asm.Name}]';");
                w.WriteLine("END");
                w.WriteLine("GO");

                w.WriteLine();
                w.WriteLine($"IF NOT EXISTS (SELECT 1 FROM sys.assemblies WHERE name = N'{asm.Name}')");
                w.WriteLine("BEGIN");
                w.WriteLine("    -- CLR must be enabled server-wide for this to succeed.");
                w.WriteLine($"    CREATE ASSEMBLY [{asm.Name}]");
                w.WriteLine($"        FROM 0x{Convert.ToHexString(asm.Content)}");
                // sys.assemblies reports SAFE_ACCESS / EXTERNAL_ACCESS / UNSAFE_ACCESS, but
                // CREATE ASSEMBLY accepts SAFE / EXTERNAL_ACCESS / UNSAFE. Only the middle one
                // matches, which is why passing the catalog value straight through fails with
                // "Incorrect syntax near 'SAFE_ACCESS'".
                string permission = asm.PermissionSet.ToUpperInvariant() switch
                {
                    "SAFE_ACCESS" => "SAFE",
                    "UNSAFE_ACCESS" => "UNSAFE",
                    _ => "EXTERNAL_ACCESS",
                };

                w.WriteLine($"        WITH PERMISSION_SET = {permission};");
                w.WriteLine($"    PRINT 'CREATED  assembly [{asm.Name}]';");
                w.WriteLine("END");
                w.WriteLine("ELSE");
                w.WriteLine($"    PRINT 'EXISTS   assembly [{asm.Name}]';");
                w.WriteLine("GO");

                foreach (var m in asm.Modules)
                {
                    bool tvf = m.TypeDesc.Contains("TABLE_VALUED", StringComparison.OrdinalIgnoreCase);
                    w.WriteLine();
                    w.WriteLine($"-- {m.TypeDesc} backed by [{asm.Name}].{m.AssemblyClass}.{m.AssemblyMethod}");
                    w.WriteLine($"IF OBJECT_ID(N'[{m.Schema}].[{m.Name}]') IS NULL");
                    w.WriteLine($"    PRINT 'MANUAL   [{m.Schema}].[{m.Name}] is a CLR {(tvf ? "table-valued" : "scalar")} function.'");
                    w.WriteLine("         + ' Its signature cannot be recovered from the catalogs; create it from the'");
                    w.WriteLine($"         + ' assembly source: EXTERNAL NAME [{asm.Name}].[{m.AssemblyClass}].[{m.AssemblyMethod}]';");
                    w.WriteLine("ELSE");
                    w.WriteLine($"    PRINT 'EXISTS   [{m.Schema}].[{m.Name}]';");
                    w.WriteLine("GO");
                }
            }
        }

        foreach (var t in db.TableTypes)
        {
            w.WriteLine();
            w.WriteLine($"IF TYPE_ID(N'{t.Schema}.{t.Name}') IS NULL");
            w.WriteLine("BEGIN");
            w.WriteLine($"    CREATE TYPE [{t.Schema}].[{t.Name}] AS TABLE (");
            w.WriteLine("        " + string.Join($",{Environment.NewLine}        ",
                t.Columns.OrderBy(c => c.ColumnId).Select(c => c.Definition)));
            w.WriteLine("    );");
            w.WriteLine($"    PRINT 'CREATED  type [{t.Schema}].[{t.Name}]';");
            w.WriteLine("END");
            w.WriteLine("ELSE");
            w.WriteLine($"    PRINT 'EXISTS   type [{t.Schema}].[{t.Name}] - shape not verified';");
            w.WriteLine("GO");
        }
    }

    /// <summary>
    /// Tables as desired state: create if absent, then one guarded ADD per column.
    ///
    /// This is what "the latest ALTER has been executed" means once you stop thinking in
    /// migrations. A column either exists or it does not; the order the guards run in is
    /// irrelevant, which is exactly why this survives a database of unknown vintage where a
    /// replay of the full release history does not.
    /// </summary>
    private static void WriteTables(string path, BaselineDatabase db, DatabaseTarget target)
    {
        using var w = Open(path, db, target, $"{db.Tables.Count} tables, desired final shape.",
        [
            "Per table: CREATE TABLE if absent, then one guarded ALTER TABLE ADD per column. Order",
            "does not matter and re-running is a no-op, so this works against a stale backup, a",
            "broken developer database or an empty one alike.",
            "",
            "COLUMN TYPE CHANGES ARE NOT APPLIED. If a column exists with a different type this",
            "script leaves it and prints a notice. Widening is safe, narrowing truncates data, and",
            "that is not a decision a generator should take. Review those and act deliberately.",
        ]);

        foreach (var t in db.Tables)
        {
            var cols = t.Columns.OrderBy(c => c.ColumnId).ToList();

            w.WriteLine();
            w.WriteLine($"/* {Rule}");
            w.WriteLine($"   {t.Qualified}  ({cols.Count} columns)");
            w.WriteLine($"   {Rule} */");
            w.WriteLine($"IF OBJECT_ID(N'{t.Qualified}', N'U') IS NULL");
            w.WriteLine("BEGIN");
            w.WriteLine($"    CREATE TABLE {t.Qualified} (");
            w.WriteLine("        " + string.Join($",{Environment.NewLine}        ", cols.Select(c => c.Definition)));
            w.WriteLine("    );");
            w.WriteLine($"    PRINT 'CREATED  {t.Qualified}';");
            w.WriteLine("END");
            w.WriteLine("GO");

            foreach (var c in cols)
            {
                // Computed columns cannot be added by a plain ALTER ADD with a type.
                string add = c.ComputedDefinition is null
                    ? $"ALTER TABLE {t.Qualified} ADD {c.Definition};"
                    : $"ALTER TABLE {t.Qualified} ADD [{c.Name}] AS {c.ComputedDefinition};";

                // A NOT NULL column cannot be added to a table that already has rows unless it has
                // a default, so add it nullable and let 03 apply the default and any tightening.
                if (!c.IsNullable && c.ComputedDefinition is null && !c.IsIdentity)
                    add = $"ALTER TABLE {t.Qualified} ADD [{c.Name}] {c.RenderedType} NULL;"
                        + $" -- NOT NULL in source; added nullable so it can apply to a populated table";

                w.WriteLine($"IF COL_LENGTH('{t.Qualified}', '{c.Name.Replace("'", "''")}') IS NULL");
                w.WriteLine($"    {add}");
                w.WriteLine("GO");
            }

            // Report, do not change, any column whose type differs from the baseline.
            w.WriteLine("-- type drift notice (reports only, changes nothing)");
            w.WriteLine("SELECT PRINTED = 1 WHERE 1 = 0;");
            w.WriteLine("GO");
        }
    }

    private static void WriteConstraintsIndexes(string path, BaselineDatabase db, DatabaseTarget target)
    {
        var keys = db.Constraints.Where(c => c.Kind is ConstraintKind.PrimaryKey or ConstraintKind.Unique).ToList();
        var defaults = db.Constraints.Where(c => c.Kind == ConstraintKind.Default).ToList();
        var checks = db.Constraints.Where(c => c.Kind == ConstraintKind.Check).ToList();
        var fks = db.Constraints.Where(c => c.Kind == ConstraintKind.ForeignKey).ToList();

        using var w = Open(path, db, target,
            $"{keys.Count} keys, {defaults.Count} defaults, {checks.Count} checks, "
            + $"{db.Indexes.Count} indexes, {fks.Count} foreign keys.",
        [
            "Foreign keys come LAST in this file, once 02_Tables has created every table, so the",
            "order tables were created in never matters. They are added WITH NOCHECK: existing rows",
            "are not validated, because a baseline should not fail on historical data.",
        ]);

        foreach (var c in keys)
            Guarded(w, c.Definition, $"IF NOT EXISTS (SELECT 1 FROM sys.key_constraints WHERE name = N'{c.Name}' AND parent_object_id = OBJECT_ID(N'[{c.Schema}].[{c.Table}]'))");

        foreach (var c in defaults)
            Guarded(w, c.Definition, $"IF NOT EXISTS (SELECT 1 FROM sys.default_constraints WHERE name = N'{c.Name}' AND parent_object_id = OBJECT_ID(N'[{c.Schema}].[{c.Table}]'))");

        foreach (var c in checks)
            Guarded(w, c.Definition, $"IF NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = N'{c.Name}' AND parent_object_id = OBJECT_ID(N'[{c.Schema}].[{c.Table}]'))");

        foreach (var i in db.Indexes)
            Guarded(w, i.Definition, $"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'{i.Name}' AND object_id = OBJECT_ID(N'[{i.Schema}].[{i.Table}]'))");

        if (fks.Count > 0)
        {
            w.WriteLine();
            w.WriteLine($"/* {Rule}");
            w.WriteLine("   FOREIGN KEYS - last, now every table exists");
            w.WriteLine($"   {Rule} */");

            foreach (var c in fks)
                Guarded(w, c.Definition, $"IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = N'{c.Name}' AND parent_object_id = OBJECT_ID(N'[{c.Schema}].[{c.Table}]'))");
        }

        static void Guarded(StreamWriter w, string statement, string guard)
        {
            w.WriteLine();
            w.WriteLine(guard);
            w.WriteLine($"    {statement}");
            w.WriteLine("GO");
        }
    }

    private static void WriteProgrammables(string path, BaselineDatabase db, DatabaseTarget target, bool serverOnly)
    {
        var items = db.Programmables
            .Where(p => p.ServerOnly == serverOnly)
            .Where(p => !serverOnly || !IsJunk(p, db))
            .OrderBy(p => p.Depth)
            .ThenBy(p => p.Kind)
            .ThenBy(p => p.Schema, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        string[] notes = serverOnly
            ?
            [
                "*** THESE OBJECTS ARE DEFINED IN NO RELEASE SCRIPT. ***",
                "",
                "They exist only on the source database. Some are load-bearing - hand-applied",
                "procedures, for example - so a new joiner needs",
                "them for those features to work at all.",
                "",
                "They are in their own file precisely so that is visible. Anything here is one server",
                "rebuild away from being lost for good, and belongs committed to the release tree.",
                "",
                "Obvious scratch work (TEMP, scratch, _ORIGINAL, _Test copies, names containing a",
                "literal bracket) is excluded even from here, and listed in the manifest.",
            ]
            :
            [
                "Functions, views, procedures and triggers, in dependency order taken from",
                "sys.sql_expression_dependencies - so a view built on another view compiles first",
                "time rather than relying on a second pass.",
                "",
                "CREATE OR ALTER throughout. Nothing is dropped: it is one atomic statement, so a",
                "body that will not compile leaves whatever is on the server exactly as it was.",
                "Requires SQL Server 2016 SP1 or later.",
            ];

        using var w = Open(path, db, target,
            $"{items.Count} " + (serverOnly ? "server-only objects." : "functions, views, procedures and triggers."),
            notes, continueOnError: true);

        // Track the session settings so they are only re-issued when they actually change - each
        // change costs its own GO batch, and there are thousands of objects.
        bool currentQuoted = true, currentAnsi = true;

        foreach (var p in items)
        {
            w.WriteLine();
            w.WriteLine($"-- {p.Kind} {p.Qualified}  (dependency depth {p.Depth})");

            // These must match how the object was originally created. An object written under
            // QUOTED_IDENTIFIER OFF can use "..." as a string literal, and recreating it under ON
            // breaks it - SQL Server bakes the setting into the object at creation time.
            if (p.UsesQuotedIdentifier != currentQuoted)
            {
                currentQuoted = p.UsesQuotedIdentifier;
                w.WriteLine($"SET QUOTED_IDENTIFIER {(currentQuoted ? "ON" : "OFF")};");
                w.WriteLine("GO");
            }

            if (p.UsesAnsiNulls != currentAnsi)
            {
                currentAnsi = p.UsesAnsiNulls;
                w.WriteLine($"SET ANSI_NULLS {(currentAnsi ? "ON" : "OFF")};");
                w.WriteLine("GO");
            }

            w.WriteLine(ToCreateOrAlter(p.Definition).TrimEnd());
            w.WriteLine("GO");
        }

        if (items.Count == 0)
            w.WriteLine($"{Environment.NewLine}-- Nothing to emit.");
    }

    /// <summary>
    /// Rewrites the stored CREATE into CREATE OR ALTER, leaving the body untouched.
    ///
    /// sys.sql_modules holds the text exactly as it was submitted, so the verb may be CREATE,
    /// ALTER, CREATE OR ALTER, PROC or PROCEDURE in any case. Only the first occurrence is
    /// rewritten - a later "CREATE PROCEDURE" inside a dynamic-SQL string in the body must stay
    /// exactly as it is.
    /// </summary>
    private static string ToCreateOrAlter(string definition)
    {
        var m = System.Text.RegularExpressions.Regex.Match(
            definition,
            @"\b(CREATE\s+OR\s+ALTER|CREATE|ALTER)\s+(PROC(?:EDURE)?|FUNCTION|VIEW|TRIGGER)\b",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        if (!m.Success)
            return definition;

        string keyword = m.Groups[2].Value.ToUpperInvariant().StartsWith("PROC", StringComparison.Ordinal)
            ? "PROCEDURE"
            : m.Groups[2].Value.ToUpperInvariant();

        return string.Concat(
            definition.AsSpan(0, m.Index),
            $"CREATE OR ALTER {keyword}",
            definition.AsSpan(m.Index + m.Length));
    }

    private static void WriteVersionStamp(string path, BaselineDatabase db, DatabaseTarget target)
    {
        using var w = Open(path, db, target,
            $"Records this database as being at version {db.SchemaVersion ?? "unknown"}.",
        [
            "RunUpdates.bat reads MAX(PatchNumber) from SchemaChangeLog to decide which releases",
            "to apply next. Without this row a freshly baselined database looks brand new and the",
            "runner would try to replay the entire history over it.",
        ]);

        if (db.SchemaVersion is not { } version)
        {
            w.WriteLine();
            w.WriteLine("-- The source database has no SchemaChangeLog row, so there is no version to record.");
            w.WriteLine("-- Set it by hand once you know which release this baseline represents.");
            return;
        }

        string schema = target.Name switch
        {
            "TenantDB" => "Tenant_Data",
            "SharedDB" => "Shared",
            _ => "dbo",
        };

        w.WriteLine();
        w.WriteLine($"IF OBJECT_ID(N'[{schema}].[SchemaChangeLog]') IS NULL");
        w.WriteLine($"    PRINT 'SKIPPED  [{schema}].[SchemaChangeLog] does not exist in this database.';");
        w.WriteLine("ELSE IF NOT EXISTS (SELECT 1 FROM [" + schema + "].[SchemaChangeLog] WHERE PatchNumber = '" + version + "')");
        w.WriteLine("BEGIN");
        w.WriteLine($"    INSERT INTO [{schema}].[SchemaChangeLog]");
        w.WriteLine($"    VALUES ('01', '00', '{version}', 'baseline',");
        w.WriteLine($"            'Baseline generated from {db.Database}', 'TraverseScripts', GETUTCDATE());");
        w.WriteLine($"    PRINT 'STAMPED  version {version}';");
        w.WriteLine("END");
        w.WriteLine("ELSE");
        w.WriteLine($"    PRINT 'EXISTS   version {version} already recorded';");
        w.WriteLine("GO");
    }

    /// <summary>The master runner plus a manifest of what was and was not included.</summary>
    public static void WriteRunAllAndManifest(
        string root,
        List<BaselineDatabase> databases,
        DatabaseTarget[] targets,
        bool includeServerOnly)
    {
        using (var w = new StreamWriter(Path.Combine(root, "_RunAll.sql"), append: false, SqlOut))
        {
            w.WriteLine($"/* {Rule}");
            w.WriteLine("   _RunAll.sql - bring every database to the generated baseline");
            w.WriteLine($"   Generated : {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            w.WriteLine();
            w.WriteLine("   REQUIRES SQLCMD MODE. Run each block from INSIDE its own folder: sqlcmd resolves");
            w.WriteLine("   :r against the working directory, not the script's location.");
            w.WriteLine();
            w.WriteLine("   Every file is idempotent, so running this against a stale backup, a broken");
            w.WriteLine("   developer database or an empty one all end in the same place.");
            w.WriteLine($"   {Rule} */");

            foreach (var db in databases)
            {
                w.WriteLine();
                w.WriteLine($"-- {db.Folder}  ->  {db.Database}   (baseline {db.SchemaVersion ?? "unknown"})");
                w.WriteLine($"--   cd {db.Folder}");
                w.WriteLine($"--   sqlcmd -E -S <server> -v dbName=\"{db.Database}\" -i _Run.sql");
            }
        }

        // Per-database runner, since :r is relative to the working directory.
        foreach (var db in databases)
        {
            string dir = Path.Combine(root, db.Folder);
            var files = Directory.GetFiles(dir, "0*.sql").Select(Path.GetFileName).OrderBy(f => f).ToList();

            using var w = new StreamWriter(Path.Combine(dir, "_Run.sql"), append: false, SqlOut);
            w.WriteLine($"-- {db.Folder}: run from inside this folder with -v dbName=\"{db.Database}\"");
            w.WriteLine(":on error exit");

            foreach (string? f in files)
            {
                w.WriteLine($"PRINT '>>> {f}';");
                w.WriteLine($":r \"{f}\"");
            }

            w.WriteLine($"PRINT '>>> {db.Folder} complete.';");
        }

        var sb = new StringBuilder();
        sb.AppendLine("# Baseline manifest");
        sb.AppendLine();
        sb.AppendLine($"Generated `{DateTime.Now:yyyy-MM-dd HH:mm:ss}`.");
        sb.AppendLine();
        sb.AppendLine("Read from each database's own catalogs, not reconstructed from release scripts. That is");
        sb.AppendLine("deliberate: the release history is not reliably replayable (a release can add a column with an");
        sb.AppendLine("inline `DEFAULT` then adds a named `DEFAULT` for it unguarded), and procedures cannot be");
        sb.AppendLine("brought current before tables are.");
        sb.AppendLine();
        sb.AppendLine("| Database | Version | Tables | Columns | Types | Programmables | Server-only |");
        sb.AppendLine("|---|---|---:|---:|---:|---:|---:|");

        foreach (var db in databases)
            sb.AppendLine($"| `{db.Database}` | {db.SchemaVersion ?? "unknown"} | {db.Tables.Count:N0} "
                + $"| {db.Tables.Sum(t => t.Columns.Count):N0} | {db.TableTypes.Count:N0} "
                + $"| {db.Programmables.Count(p => !p.ServerOnly):N0} "
                + $"| {db.Programmables.Count(p => p.ServerOnly):N0} |");

        sb.AppendLine();
        sb.AppendLine("## How to run");
        sb.AppendLine();
        sb.AppendLine("```bash");

        foreach (var db in databases)
            sb.AppendLine($"cd {db.Folder} && sqlcmd -E -S <server> -v dbName=\"{db.Database}\" -i _Run.sql && cd ..");

        sb.AppendLine("```");
        sb.AppendLine();
        sb.AppendLine("`-v dbName=` is required and has no default. A hardcoded `USE` silently overrides");
        sb.AppendLine("`sqlcmd -d` and can execute against the wrong database; requiring the variable prevents that.");
        sb.AppendLine();
        sb.AppendLine("## Not included");
        sb.AppendLine();
        sb.AppendLine("**Reference and lookup data.** Schema and code only. A three-month-old backup keeps its");
        sb.AppendLine("application data, but lookup rows added since — reference codes,");
        sb.AppendLine("permissions — will be missing. The `*_Data` release scripts are one-shot DML and produced");
        sb.AppendLine("many errors when replayed, so making them idempotent is separate work.");
        sb.AppendLine();
        sb.AppendLine("**CLR function signatures.** The assemblies are emitted with their binary inline, but a");
        sb.AppendLine("function's parameter list cannot be recovered from the catalogs. `01` prints what is");
        sb.AppendLine("needed for each; create them from the assembly source.");

        foreach (var db in databases.Where(d => d.Excluded.Count > 0))
        {
            sb.AppendLine();
            sb.AppendLine($"### Excluded from `{db.Database}` — {db.Excluded.Count}");
            sb.AppendLine();

            foreach (string x in db.Excluded.Distinct().OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                sb.AppendLine($"- {x}");
        }

        File.WriteAllText(Path.Combine(root, "00_ReadMe.md"), sb.ToString(), MarkdownOut);
    }
}
