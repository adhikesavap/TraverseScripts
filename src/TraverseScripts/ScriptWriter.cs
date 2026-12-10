using System.Text;

namespace TraverseScripts;

/// <summary>
/// Emits the .sql artifacts.
///
/// Code objects are written with CREATE OR ALTER and NOTHING IS EVER DROPPED. That is a hard
/// rule, learned the hard way: the earlier "DROP ... GO ... CREATE" pattern spans two batches,
/// so a body that failed to compile left the object deleted from the server. It could leave
/// an object deleted on a live database. CREATE OR ALTER is one atomic statement - a compile
/// failure leaves whatever is already there untouched. Requires SQL Server 2016 SP1+.
///
/// Table types are the exception: CREATE OR ALTER does not apply to them, so they are created
/// only if missing and never altered, because SQL Server blocks dropping a type that any
/// procedure references.
///
/// The schema reference file is NOT runnable. A DROP TABLE in a one-click script destroys data,
/// so table DDL is written for reading only, with the original IF-guards preserved.
/// </summary>
internal static class ScriptWriter
{
    private const string Rule = "============================================================================";

    public static void WriteProcedures(string path, DatabaseTarget target, ModuleResult module)
    {
        var procs = module.ProceduresFor(target.Name).ToList();
        var sb = new StringBuilder();

        sb.AppendLine($"/* {Rule}");
        sb.AppendLine($"   {Path.GetFileName(path)}");
        sb.AppendLine($"   Module    : {module.ModuleName}");
        sb.AppendLine($"   Database  : {target.Name}");
        sb.AppendLine($"   Procedures: {procs.Count}");
        sb.AppendLine($"   Generated : {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"   Run       : {target.RunHint}.");
        sb.AppendLine("   Uses CREATE OR ALTER - nothing is dropped, so this script is safe to re-run and");
        sb.AppendLine("   a procedure whose body no longer compiles is left as-is rather than deleted.");
        sb.AppendLine("   Requires SQL Server 2016 SP1 or later.");

        if (module.RequiredTypesFor(target.Name).Any())
            sb.AppendLine($"   FIRST     : run {module.ModuleName}_{target.Name}_Prerequisites.sql - procedures"
                + " below take table-valued parameters and will not compile without those types.");

        sb.AppendLine($"   {Rule} */");
        sb.AppendLine("SET ANSI_NULLS ON;");
        sb.AppendLine("GO");
        sb.AppendLine("SET QUOTED_IDENTIFIER ON;");
        sb.AppendLine("GO");

        foreach (var proc in procs)
        {
            sb.AppendLine();
            sb.AppendLine($"/* {Rule}");
            sb.AppendLine($"   Procedure : {proc.Ref.Qualified}");
            sb.AppendLine($"   Source    : {proc.Version}  ({proc.SourceFile})");

            if (proc.Database == SupplementalSources.Name)
            {
                sb.AppendLine(proc.UseDatabase is null
                    ? "   Database  : not stated - the source file has no USE before this definition."
                    : $"   Database  : USE {proc.UseDatabase} in the source.");

                foreach (string other in proc.AlsoDefinedIn)
                    sb.AppendLine($"   Also in   : {other}");
            }

            if (proc.WasAlter)
                sb.AppendLine("   Note      : newest definition was an ALTER PROCEDURE patch.");

            if (proc.UsesDynamicSql)
                sb.AppendLine("   Note      : builds SQL dynamically - its dependency list is incomplete.");

            if (proc.Tickets.Count > 0)
                sb.AppendLine($"   Tickets   : {string.Join(", ", proc.Tickets)}");

            sb.AppendLine($"   {Rule} */");

            if (proc.Provenance is { } why)
            {
                // The release note explaining WHY this version exists. Lives on the DROP-guard
                // batch in the source, which is why it has to be carried across explicitly.
                sb.AppendLine("/* --- release note from the source script ---");
                sb.AppendLine(why.Replace("*/", "* /"));
                sb.AppendLine("*/");
            }
            // CREATE OR ALTER, never DROP: one atomic statement, so a body that fails to compile
            // leaves the procedure already on the server intact rather than deleting it.
            sb.Append(SqlScanner.NormalizeProcedure(proc.Text).TrimEnd());
            sb.AppendLine();
            sb.AppendLine("GO");
        }

        if (procs.Count == 0)
            sb.AppendLine($"{Environment.NewLine}-- No procedures for this module resolved to {target.Name}.");

        File.WriteAllText(path, sb.ToString(), SqlOut);
    }

    /// <summary>
    /// Table types the procedures take as parameters, emitted RUNNABLE and meant to execute
    /// before the procs file.
    ///
    /// Without this the procs file is not actually runnable. A procedure declaring
    /// "@x AS Reports.CodeList READONLY" cannot be created unless that type exists, and
    /// types previously went only into the reference file marked DO NOT EXECUTE. Worse than
    /// the outright failure: if the database holds an OLDER shape of the type, CREATE
    /// PROCEDURE succeeds and silently binds the procedure to the wrong columns.
    ///
    /// Types are CREATED ONLY IF MISSING - never dropped. SQL Server refuses to drop a type
    /// while any object references it, and on a real database these types are usually referenced by
    /// procedures outside the extracted module. Dropping would either fail outright or require dropping unrelated
    /// procedures - not a decision this tool can make.
    ///
    /// That leaves the stale-shape risk this file exists to address, so the script ends with a
    /// drift report: it prints the live columns of every type it did not create, for comparison
    /// against the definitions above.
    /// </summary>
    public static void WritePrerequisites(string path, DatabaseTarget target, ModuleResult module)
    {
        var types = module.RequiredTypesFor(target.Name)
            .OrderBy(h => h.Ref.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var sb = new StringBuilder();

        sb.AppendLine($"/* {Rule}");
        sb.AppendLine($"   {Path.GetFileName(path)}");
        sb.AppendLine($"   Module    : {module.ModuleName}");
        sb.AppendLine($"   Database  : {target.Name}");
        sb.AppendLine($"   Types     : {types.Count}");
        sb.AppendLine($"   Generated : {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"   Run       : {target.RunHint}.");
        sb.AppendLine();
        sb.AppendLine($"   RUN THIS BEFORE {module.ModuleName}_{target.Name}_Procs.sql.");
        sb.AppendLine("   These table types are parameters of the procedures in that file; without");
        sb.AppendLine("   them CREATE PROCEDURE fails.");
        sb.AppendLine();
        sb.AppendLine("   Types are created ONLY IF MISSING. Nothing is dropped: SQL Server blocks");
        sb.AppendLine("   dropping a type while any procedure references it, and on a live database");
        sb.AppendLine("   these types are used by many procedures outside this module.");
        sb.AppendLine();
        sb.AppendLine("   If a type already exists with an OLDER shape, this script leaves it alone and");
        sb.AppendLine("   says so. The drift report at the end prints the live columns of every such");
        sb.AppendLine("   type - compare them with the definitions below.");
        sb.AppendLine($"   {Rule} */");
        sb.AppendLine("SET ANSI_NULLS ON;");
        sb.AppendLine("GO");
        sb.AppendLine("SET QUOTED_IDENTIFIER ON;");
        sb.AppendLine("GO");

        var emitted = new List<SqlObjectRef>();

        foreach (var type in types)
        {
            var definition = type.Create;

            // Only the CREATE statement: the source's own guards are inconsistent and
            // re-emitting them caused double-drops and "already exists" failures.
            string? create = definition is null ? null : SqlScanner.ExtractCreateType(definition.Text);

            if (definition is null || create is null)
                continue;

            emitted.Add(type.Ref);

            sb.AppendLine();
            sb.AppendLine($"/* {Rule}");
            sb.AppendLine($"   Table type: {type.Ref.Qualified}");
            sb.AppendLine($"   Source    : {definition.Version}  ({definition.SourceFile})");
            sb.AppendLine($"   {Rule} */");
            // Unbracketed two-part name: the form the release scripts themselves use with
            // TYPE_ID, so it is known to resolve correctly.
            sb.AppendLine($"IF TYPE_ID(N'{type.Ref.Schema}.{type.Ref.Name}') IS NULL");
            sb.AppendLine("BEGIN");
            sb.AppendLine(Indent(create) + ";");
            sb.AppendLine($"    PRINT 'CREATED  {type.Ref.Qualified}';");
            sb.AppendLine("END");
            sb.AppendLine("ELSE");
            sb.AppendLine($"    PRINT 'EXISTS   {type.Ref.Qualified} - left unchanged, see drift report';");
            sb.AppendLine("GO");
        }

        AppendDriftReport(sb, emitted);

        File.WriteAllText(path, sb.ToString(), SqlOut);
    }

    /// <summary>
    /// Prints the live column list of each pre-existing type so a stale shape is visible.
    /// This is the honest substitute for dropping and recreating: the tool cannot safely
    /// refresh a type that other procedures depend on, but it can show what is actually there.
    /// </summary>
    private static void AppendDriftReport(StringBuilder sb, List<SqlObjectRef> types)
    {
        if (types.Count == 0)
            return;

        sb.AppendLine();
        sb.AppendLine($"/* {Rule}");
        sb.AppendLine("   DRIFT REPORT - live shape of the types above.");
        sb.AppendLine("   Compare with the CREATE statements. A mismatch means procedures in the");
        sb.AppendLine("   accompanying file will bind to columns that differ from the release they");
        sb.AppendLine("   came from. Refreshing a type means dropping every procedure that uses it");
        sb.AppendLine("   first - a deliberate act, so this script does not attempt it.");
        sb.AppendLine($"   {Rule} */");

        string list = string.Join(", ", types.Select(t => $"N'{t.Schema}.{t.Name}'"));

        sb.AppendLine("PRINT '';");
        sb.AppendLine("PRINT '--- live table type columns ---';");
        sb.AppendLine("GO");
        sb.AppendLine("SELECT");
        sb.AppendLine("    TableType = SCHEMA_NAME(t.schema_id) + '.' + t.name,");
        sb.AppendLine("    ColumnOrder = c.column_id,");
        sb.AppendLine("    ColumnName = c.name,");
        sb.AppendLine("    DataType = TYPE_NAME(c.user_type_id)");
        sb.AppendLine("        + CASE WHEN TYPE_NAME(c.user_type_id) IN ('nvarchar','varchar','char','nchar')");
        sb.AppendLine("               THEN '(' + IIF(c.max_length = -1, 'max', CAST(c.max_length AS varchar(10))) + ')'");
        sb.AppendLine("               ELSE '' END,");
        sb.AppendLine("    Nullable = c.is_nullable");
        sb.AppendLine("FROM sys.table_types t");
        sb.AppendLine("JOIN sys.columns c ON c.object_id = t.type_table_object_id");
        sb.AppendLine($"WHERE SCHEMA_NAME(t.schema_id) + '.' + t.name IN ({list})");
        sb.AppendLine("ORDER BY TableType, c.column_id;");
        sb.AppendLine("GO");
    }

    private static string Indent(string text) =>
        string.Join(Environment.NewLine, text.Split('\n').Select(l => "    " + l.TrimEnd('\r')));

    /// <summary>
    /// Reconstructed table/type schema: the original CREATE followed by every later ALTER,
    /// in release order. Reference only - see the banner.
    /// </summary>
    public static void WriteSchemaReference(string path, ModuleResult module)
    {
        var sb = new StringBuilder();

        sb.AppendLine($"/* {Rule}");
        sb.AppendLine($"   {Path.GetFileName(path)}");
        sb.AppendLine($"   Module    : {module.ModuleName}");
        sb.AppendLine($"   Objects   : {module.Schema.Count}");
        sb.AppendLine($"   Generated : {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine();
        sb.AppendLine("   *** DO NOT EXECUTE. REFERENCE ONLY. ***");
        sb.AppendLine();
        sb.AppendLine("   This is a RECONSTRUCTION of each object's history. Tables: the original CREATE");
        sb.AppendLine("   plus every ALTER found in later releases, in order - read top-to-bottom for the");
        sb.AppendLine("   current shape. Views and triggers: the newest full definition only, because each");
        sb.AppendLine("   release restates them wholesale. Indexes are listed under their table. It is not");
        sb.AppendLine("   a migration script and may not match a database with out-of-band changes.");
        sb.AppendLine($"   {Rule} */");

        foreach (var history in module.Schema.Values.OrderBy(h => h.Ref.Name, StringComparer.OrdinalIgnoreCase))
        {
            var batches = history.InOrder().ToList();

            sb.AppendLine();
            sb.AppendLine($"/* {Rule}");
            sb.AppendLine($"   Object  : {history.Ref.Qualified}  ({history.Kind})");
            sb.AppendLine($"   History : {batches.Count} batch(es)"
                + (history.Create is null ? " - NO CREATE FOUND, amendments only" : string.Empty));

            foreach (var b in batches)
                sb.AppendLine($"             {BatchLabel(b),-8} {b.Version}  ({b.SourceFile})");

            sb.AppendLine($"   {Rule} */");

            foreach (var b in batches)
            {
                sb.AppendLine($"-- {BatchLabel(b)} from {b.Version} ({b.SourceFile})");

                if (ContainsDestructiveDrop(b.Text))
                {
                    // Release batches often append an unrelated DROP after the DDL we wanted
                    // (e.g. ALTER TABLE Customers ... followed by DROP VIEW V_GetCustomers).
                    // The whole batch is commented rather than the DROP line alone: commenting
                    // one line would leave its IF/BEGIN guard dangling, and a partial transform
                    // could miss a shape. Fully readable, cannot possibly execute.
                    sb.AppendLine("-- !! NEUTRALISED - this release batch also contained a DROP of a real");
                    sb.AppendLine("-- !! object. Commented in full so it can be read but never executed.");

                    foreach (var line in b.Text.TrimEnd().Split('\n'))
                        sb.AppendLine("-- " + line.TrimEnd('\r'));
                }
                else
                {
                    sb.Append(b.Text.TrimEnd());
                    sb.AppendLine();
                    sb.AppendLine("GO");
                }

                sb.AppendLine();
            }
        }

        if (module.Schema.Count == 0)
            sb.AppendLine($"{Environment.NewLine}-- No dependent tables or types were resolved.");

        File.WriteAllText(path, sb.ToString(), SqlOut);
    }

    /// <summary>
    /// A DROP of a real (non-temp) object. Temp tables are excluded: "DROP TABLE #x" only
    /// ever runs inside a procedure and destroys nothing.
    /// </summary>
    private static readonly System.Text.RegularExpressions.Regex DestructiveDrop = new(
        @"^\s*DROP\s+(TABLE|VIEW|TRIGGER|INDEX|PROCEDURE|PROC)\b(?<rest>[^\r\n]*)",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase
        | System.Text.RegularExpressions.RegexOptions.Multiline
        | System.Text.RegularExpressions.RegexOptions.Compiled);

    // Comment-stripped: release scripts comment out whole superseded drop-and-recreate blocks,
    // and treating a DROP inside one as real neutralises the live DDL sitting beside it.
    private static bool ContainsDestructiveDrop(string batchText) =>
        DestructiveDrop.Matches(SqlScanner.StripComments(batchText))
            .Any(m => !m.Groups["rest"].Value.Contains('#'));

    /// <summary>Human-readable label for one batch: what kind of statement it carries.</summary>
    private static string BatchLabel(ExtractedBatch b) => b.Kind switch
    {
        SqlObjectKind.Index => "INDEX",
        SqlObjectKind.Trigger => "TRIGGER",
        SqlObjectKind.View => b.WasAlter ? "ALTER VIEW" : "VIEW",
        SqlObjectKind.TableType => "TYPE",
        SqlObjectKind.Function => b.WasAlter ? "ALTER FN" : "FUNCTION",
        _ => b.WasAlter ? "ALTER" : "CREATE",
    };

    // ---------------------------------------------------------------------------------------
    // Sweep mode (Mode 2)
    // ---------------------------------------------------------------------------------------

    // Byte-exact with the source scripts (Windows-1252, not UTF-8) - see SqlScanner.SqlFileEncoding.
    private static readonly Encoding SqlOut = SqlScanner.SqlFileEncoding;

    // Markdown is read by humans and editors, so UTF-8 without a BOM is right there.
    private static readonly UTF8Encoding MarkdownOut = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// Writes the collapsed (code-object) categories for one database: the newest definition of
    /// every procedure, function, view, trigger and table type.
    ///
    /// Safe to collapse because every release restates these in full behind a DROP guard, so the
    /// newest copy is the whole object. Emitted alphabetically rather than in discovery order -
    /// these are order-independent (CREATE PROCEDURE uses deferred name resolution), and a stable
    /// sort makes two runs diffable.
    /// </summary>
    /// <summary>
    /// Synthesized, not extracted: creates every schema the bundle puts an object into.
    ///
    /// The versioned release folders never create schemas - that happens in the bootstrap scripts
    /// at the root of the release tree (a CreateDatabases.sql, say), which sit outside
    /// the versioned trail and so are not swept. Without this file a fresh database fails on the
    /// first batch with "The specified schema name 'Reports' either does not exist".
    ///
    /// CREATE SCHEMA must be the only statement in its batch, hence EXEC around it.
    /// </summary>
    public static void WriteSchemas(string root, DatabaseTarget target, DatabaseSweep sweep)
    {
        if (sweep.Schemas.Count == 0)
            return;

        string dir = Path.Combine(root, target.Name);
        Directory.CreateDirectory(dir);

        using var writer = new StreamWriter(
            Path.Combine(dir, SweepRouting.FileName(SweepCategory.Schemas)), append: false, SqlOut);

        writer.WriteLine($"/* {Rule}");
        writer.WriteLine($"   {SweepRouting.FileName(SweepCategory.Schemas)}");
        writer.WriteLine($"   Database  : {target.Name}");
        writer.WriteLine($"   Schemas   : {sweep.Schemas.Count}");
        writer.WriteLine($"   Generated : {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        writer.WriteLine();
        writer.WriteLine("   RUN FIRST. Every schema the objects in this bundle live in, created only if");
        writer.WriteLine("   missing - so this is safe against an existing database.");
        writer.WriteLine();
        writer.WriteLine("   These are not extracted from the release folders: those never create schemas.");
        writer.WriteLine("   Schema creation lives in the bootstrap scripts at the root of the release tree, outside the");
        writer.WriteLine("   versioned trail. This file stands in for them so the bundle is self-sufficient.");
        writer.WriteLine($"   {Rule} */");

        SweepStreams.WritePreamble(writer, target);

        foreach (string schema in sweep.Schemas)
        {
            // dbo always exists and cannot be created.
            if (schema.Equals("dbo", StringComparison.OrdinalIgnoreCase))
                continue;

            string escaped = schema.Replace("'", "''");

            writer.WriteLine();
            writer.WriteLine($"IF NOT EXISTS (SELECT 1 FROM sys.schemas WHERE name = N'{escaped}')");
            writer.WriteLine($"BEGIN");
            writer.WriteLine($"    EXEC(N'CREATE SCHEMA [{escaped}]');");
            writer.WriteLine($"    PRINT 'CREATED  schema [{escaped}]';");
            writer.WriteLine($"END");
            writer.WriteLine("ELSE");
            writer.WriteLine($"    PRINT 'EXISTS   schema [{escaped}]';");
            writer.WriteLine("GO");
        }
    }

    public static void WriteCollapsedCategories(string root, DatabaseTarget target, DatabaseSweep sweep)
    {
        foreach (var category in SweepRouting.InRunOrder)
        {
            var objects = sweep.CollapsedIn(category).ToList();

            if (objects.Count == 0)
                continue;

            string dir = Path.Combine(root, target.Name);
            Directory.CreateDirectory(dir);

            using var writer = new StreamWriter(
                Path.Combine(dir, SweepRouting.FileName(category)), append: false, SqlOut);

            WriteSweepHeader(writer, target, category, objects.Count);

            foreach (var obj in objects)
                WriteCollapsedObject(writer, obj);

            if (category == SweepCategory.TableTypes)
                AppendTypeDriftNote(writer);
        }
    }

    private static void WriteSweepHeader(
        StreamWriter writer,
        DatabaseTarget target,
        SweepCategory category,
        int count)
    {
        writer.WriteLine($"/* {Rule}");
        writer.WriteLine($"   {SweepRouting.FileName(category)}");
        writer.WriteLine($"   Database  : {target.Name}");
        writer.WriteLine($"   Objects   : {count}");
        writer.WriteLine($"   Generated : {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        writer.WriteLine($"   Run       : {target.RunHint}.");
        writer.WriteLine();

        if (category == SweepCategory.TableTypes)
        {
            writer.WriteLine("   Newest definition of each table type, CREATED ONLY IF MISSING.");
            writer.WriteLine();
            writer.WriteLine("   Nothing is dropped: SQL Server blocks dropping a type while any procedure");
            writer.WriteLine("   references it, and on a live database these are used by many procedures. If a");
            writer.WriteLine("   type already exists with an OLDER shape it is left alone - see the note at the");
            writer.WriteLine("   end of this file, because that case silently binds procedures to wrong columns.");
        }
        else
        {
            writer.WriteLine("   Newest definition of each object, via CREATE OR ALTER - safe to re-run.");
            writer.WriteLine();
            writer.WriteLine("   Collapsed to one definition each: every release restates these in full, so");
            writer.WriteLine("   the newest copy is the whole object. Ordered alphabetically, which is safe");
            writer.WriteLine("   because name resolution inside these bodies is deferred until execution.");
            writer.WriteLine();
            writer.WriteLine("   NOTHING IS DROPPED. CREATE OR ALTER is atomic, so an object whose body no");
            writer.WriteLine("   longer compiles against this database is left exactly as it is. Requires");
            writer.WriteLine("   SQL Server 2016 SP1 or later.");
        }

        writer.WriteLine($"   {Rule} */");

        SweepStreams.WritePreamble(writer, target);
    }

    private static void WriteCollapsedObject(StreamWriter writer, ExtractedBatch obj)
    {
        string q = obj.Ref.Qualified;

        writer.WriteLine();
        writer.WriteLine($"/* {Rule}");
        writer.WriteLine($"   {obj.Kind,-10}: {q}");
        writer.WriteLine($"   Source    : {obj.Version}  ({obj.SourceFile})");

        if (obj.WasAlter)
            writer.WriteLine($"   Note      : newest definition was an ALTER, rewritten to CREATE.");

        if (obj.UsesDynamicSql)
            writer.WriteLine("   Note      : builds SQL dynamically.");

        writer.WriteLine($"   {Rule} */");

        // Nothing is dropped. CREATE OR ALTER is one atomic statement: a body that fails to
        // compile leaves whatever is on the server untouched. The old DROP-then-CREATE pattern
        // spanned two GO batches, so a failed CREATE left the object deleted on a live database.
        switch (obj.Kind)
        {
            case SqlObjectKind.Procedure:
                writer.WriteLine(SqlScanner.NormalizeProcedure(obj.Text).TrimEnd());
                writer.WriteLine("GO");
                break;

            case SqlObjectKind.Function:
                writer.WriteLine(SqlScanner.NormalizeFunction(obj.Text).TrimEnd());
                writer.WriteLine("GO");
                break;

            case SqlObjectKind.View:
                writer.WriteLine(SqlScanner.NormalizeView(obj.Text).TrimEnd());
                writer.WriteLine("GO");
                break;

            case SqlObjectKind.Trigger:
                writer.WriteLine(SqlScanner.NormalizeTrigger(obj.Text).TrimEnd());
                writer.WriteLine("GO");
                break;

            case SqlObjectKind.TableType:
                // Only the CREATE: the source guards are inconsistent and re-emitting them
                // produced double-drops and "already exists" failures.
                string? create = SqlScanner.ExtractCreateType(obj.Text);

                if (create is null)
                {
                    writer.WriteLine($"-- !! Could not isolate the CREATE TYPE statement for {q}.");
                    writer.WriteLine($"-- !! Source: {obj.Version} ({obj.SourceFile}). Add it by hand.");
                    break;
                }

                writer.WriteLine($"IF TYPE_ID(N'{obj.Ref.Schema}.{obj.Ref.Name}') IS NULL");
                writer.WriteLine("BEGIN");
                writer.WriteLine(Indent(create) + ";");
                writer.WriteLine($"    PRINT 'CREATED  {q}';");
                writer.WriteLine("END");
                writer.WriteLine("ELSE");
                writer.WriteLine($"    PRINT 'EXISTS   {q} - left unchanged, shape not verified';");
                writer.WriteLine("GO");
                break;
        }
    }

    private static void AppendTypeDriftNote(StreamWriter writer)
    {
        writer.WriteLine();
        writer.WriteLine($"/* {Rule}");
        writer.WriteLine("   TYPES THAT ALREADY EXISTED WERE NOT TOUCHED.");
        writer.WriteLine();
        writer.WriteLine("   If one is present with an older shape, CREATE PROCEDURE still succeeds and");
        writer.WriteLine("   binds silently to the wrong columns - worse than an outright failure. The query");
        writer.WriteLine("   below prints the live shape of every table type so it can be compared with the");
        writer.WriteLine("   definitions above. Refreshing a type means dropping every procedure that uses");
        writer.WriteLine("   it first, which is a deliberate act this script does not attempt.");
        writer.WriteLine($"   {Rule} */");
        writer.WriteLine("PRINT '';");
        writer.WriteLine("PRINT '--- live table type columns ---';");
        writer.WriteLine("GO");
        writer.WriteLine("SELECT");
        writer.WriteLine("    TableType = SCHEMA_NAME(t.schema_id) + '.' + t.name,");
        writer.WriteLine("    ColumnOrder = c.column_id,");
        writer.WriteLine("    ColumnName = c.name,");
        writer.WriteLine("    DataType = TYPE_NAME(c.user_type_id)");
        writer.WriteLine("        + CASE WHEN TYPE_NAME(c.user_type_id) IN ('nvarchar','varchar','char','nchar')");
        writer.WriteLine("               THEN '(' + IIF(c.max_length = -1, 'max', CAST(c.max_length AS varchar(10))) + ')'");
        writer.WriteLine("               ELSE '' END,");
        writer.WriteLine("    Nullable = c.is_nullable");
        writer.WriteLine("FROM sys.table_types t");
        writer.WriteLine("JOIN sys.columns c ON c.object_id = t.type_table_object_id");
        writer.WriteLine("ORDER BY TableType, c.column_id;");
        writer.WriteLine("GO");
    }

    /// <summary>
    /// One _RunAll.sql per database: SQLCMD :r includes in numeric order, stopping on the first
    /// error. Deliberately NOT wrapped in a transaction - the source scripts contain their own GO
    /// batches and interleave DDL with SchemaChangeLog stamping, so a wrapper would be false
    /// comfort rather than real atomicity.
    /// </summary>
    public static void WriteRunAllScripts(string root, DatabaseTarget[] targets, SweepResult result)
    {
        foreach (var target in targets)
        {
            string dir = Path.Combine(root, target.Name);

            if (!Directory.Exists(dir))
                continue;

            var present = SweepRouting.Runnable
                .Select(SweepRouting.FileName)
                .Where(f => File.Exists(Path.Combine(dir, f)))
                .ToList();

            if (present.Count == 0)
                continue;

            using var writer = new StreamWriter(Path.Combine(dir, "_RunAll.sql"), append: false, SqlOut);

            writer.WriteLine($"/* {Rule}");
            writer.WriteLine($"   _RunAll.sql - {target.Name}");
            writer.WriteLine($"   Generated : {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            writer.WriteLine($"   Releases  : {result.FirstVersion} -> {result.LastVersion}");
            writer.WriteLine();
            writer.WriteLine("   REQUIRES SQLCMD MODE. In SSMS: Query > SQLCMD Mode.");
            writer.WriteLine();
            writer.WriteLine("   The target database is a REQUIRED parameter - there is no default, so this");
            writer.WriteLine("   cannot run against production by accident. Also run from INSIDE this folder:");
            writer.WriteLine("   sqlcmd resolves :r against the working directory, not the script's location.");
            writer.WriteLine();
            writer.WriteLine($"     cd {target.Name}");
            writer.WriteLine("     sqlcmd -E -S <server> -v dbName=\"<database>\" -i _RunAll.sql");

            if (target.Name == "TenantDB")
            {
                writer.WriteLine();
                writer.WriteLine("   TenantDB is multi-tenant - one database per tenant - so dbName is the");
                writer.WriteLine("   tenant database (e.g. AcmeTenant). $(tdbName) is aliased to it");
                writer.WriteLine("   automatically for the release batches that reference it directly.");
            }

            writer.WriteLine();
            writer.WriteLine("   Files run in the numeric order below: types and tables before the code that");
            writer.WriteLine("   binds to them, data last. Execution stops at the first error.");
            writer.WriteLine();
            writer.WriteLine("   08_Data.sql is NOT idempotent - one-shot migration DML. Run it once per");
            writer.WriteLine("   database. Re-running the rest is safe; they are DROP-guarded.");
            writer.WriteLine();
            writer.WriteLine("   DELIBERATELY EXCLUDED from this runner, though present in the folder:");
            writer.WriteLine("     98_Superseded.sql   - the release scripts' own DROP guards and USE/SET");
            writer.WriteLine("                           preambles. Running them would drop the procedures");
            writer.WriteLine("                           created above. Audit only.");
            writer.WriteLine("     99_Unclassified.sql - batches that could not be classified. Review and");
            writer.WriteLine("                           run by hand if a release needs them.");
            writer.WriteLine($"   {Rule} */");
            writer.WriteLine(":on error exit");
            writer.WriteLine();

            foreach (string file in present)
            {
                writer.WriteLine($"PRINT '>>> {file}';");
                writer.WriteLine($":r \"{file}\"");
                writer.WriteLine();
            }

            writer.WriteLine($"PRINT '>>> {target.Name} complete.';");
        }
    }

    /// <summary>The bundle's front page: what it is, how to run it, and what it cannot promise.</summary>
    public static void WriteSweepReadMe(string root, DatabaseTarget[] targets, SweepResult result)
    {
        var sb = new StringBuilder();

        sb.AppendLine("# Latest runnable SQL bundle");
        sb.AppendLine();
        sb.AppendLine($"Generated `{DateTime.Now:yyyy-MM-dd HH:mm:ss}` by `TraverseScripts --sweep`.");
        sb.AppendLine($"Swept **{result.VersionsScanned} releases**, `{result.FirstVersion}` to `{result.LastVersion}`.");
        sb.AppendLine();
        sb.AppendLine("Read `Sweep_Manifest.md` first. Its coverage table must balance; if it does not,");
        sb.AppendLine("batches were dropped and this bundle should not be deployed.");
        sb.AppendLine();
        sb.AppendLine("## Run order");
        sb.AppendLine();
        sb.AppendLine("One folder per database, files numbered in dependency order. Each folder has a");
        sb.AppendLine("`_RunAll.sql` that includes them all and stops on the first error:");
        sb.AppendLine();

        foreach (var target in targets)
        {
            if (Directory.Exists(Path.Combine(root, target.Name)))
                sb.AppendLine($"- **{target.Name}/** — {target.RunHint}");
        }

        sb.AppendLine();
        sb.AppendLine("Two things are **required**, both on purpose:");
        sb.AppendLine();
        sb.AppendLine("1. **`-v dbName=`** — the target database. There is no default. Every file opens with");
        sb.AppendLine("   `USE [$(dbName)]` and refuses to run if it is not supplied, so this bundle cannot");
        sb.AppendLine("   reach production by accident. A hardcoded database name would silently");
        sb.AppendLine("   override `sqlcmd -d` and run against the wrong database.");
        sb.AppendLine("2. **`cd` into the folder first** — `sqlcmd` resolves `:r` includes against the working");
        sb.AppendLine("   directory, not the script's own location.");
        sb.AppendLine();
        sb.AppendLine("```bash");
        sb.AppendLine("cd Account_Admin && sqlcmd -E -S <server> -v dbName=\"Account_Admin\" -i _RunAll.sql && cd ..");
        sb.AppendLine("cd SharedDB    && sqlcmd -E -S <server> -v dbName=\"SharedDB\"     -i _RunAll.sql && cd ..");
        sb.AppendLine("cd TenantDB         && sqlcmd -E -S <server> -v dbName=\"<tenantDb>\"        -i _RunAll.sql && cd ..");
        sb.AppendLine("```");
        sb.AppendLine();
        sb.AppendLine("TenantDB is multi-tenant — one physical database per tenant — so `dbName` there is");
        sb.AppendLine("the tenant database (`AcmeTenant` locally, something else per environment).");
        sb.AppendLine("`$(tdbName)` is aliased to it automatically for the release batches that use it directly.");
        sb.AppendLine();
        sb.AppendLine("**Point this at a scratch copy first.** `02_Tables.sql` replays migration history from");
        sb.AppendLine("`v01.00.0000`, which includes drop-and-recreate batches and constraint additions. On a");
        sb.AppendLine("database already at a later version those are mostly no-ops, but not all of them —");
        sb.AppendLine("running it against a real database can add missing foreign keys.");
        sb.AppendLine();
        sb.AppendLine("## What is collapsed and what is replayed");
        sb.AppendLine();
        sb.AppendLine("| Files | Treatment | Why |");
        sb.AppendLine("|---|---|---|");
        sb.AppendLine("| `01_TableTypes`, `04_Functions`, `05_Views`, `06_Procedures`, `07_Triggers` "
            + "| Newest definition only | Every release restates these in full behind a DROP guard, "
            + "so the newest copy is the whole object. Re-runnable. |");
        sb.AppendLine("| `02_Tables`, `03_Indexes`, `08_Data` "
            + "| Every batch, every release, in order | These are incremental migrations. TenantDB "
            + "accumulates many `ALTER TABLE`s; the newest `CREATE TABLE` alone would be missing every "
            + "column added since. |");
        sb.AppendLine("| `98_Superseded` | **Not run** | The release scripts' own DROP guards and `USE`/`SET` "
            + "preambles. The collapsed files emit their own, and replaying these would drop the procedures "
            + "just created. On disk for audit so the coverage count balances. |");
        sb.AppendLine("| `99_Unclassified` | **Not run** | Batches the scanner could not name an object for "
            + "— mostly DML inside `*_Procs*.sql`. Review and run by hand if needed. Any `DROP TABLE` here "
            + "is commented out. |");
        sb.AppendLine();
        sb.AppendLine("`_RunAll.sql` includes files `01`–`08` only. `98` and `99` are excluded on purpose: a");
        sb.AppendLine("one-click runner should contain only statements the tool can vouch for.");
        sb.AppendLine();
        sb.AppendLine("## Limits — read before trusting this for a from-scratch build");
        sb.AppendLine();
        sb.AppendLine("**1. Ordering is category-major, not release-major.** The real deployment runner");
        sb.AppendLine("(`RunUpdates.bat`) executes *per release*: Tables → Procs → Data, then the");
        sb.AppendLine("next release. This bundle runs *all* tables (every release), then all code, then all");
        sb.AppendLine("data. For code objects that is equivalent. For `02_Tables` versus `08_Data` it is not:");
        sb.AppendLine("a data script that depended on a table's shape *as it was at its own release* may now");
        sb.AppendLine("meet a later shape. `RunUpdates.bat` remains the authority for building a");
        sb.AppendLine("database from nothing; this bundle is for reviewing and refreshing code objects.");
        sb.AppendLine();
        sb.AppendLine("**2. `08_Data.sql` is not idempotent.** One-shot migration DML. Run once per database.");
        sb.AppendLine();
        sb.AppendLine("**3. Release history is not production truth.** These are the scripts that were");
        sb.AppendLine("*shipped*. Hotfixes applied out of band, and anything changed directly on a server,");
        sb.AppendLine("will not appear here. `sys.sql_modules` on the server is the authority for what a");
        sb.AppendLine("procedure's body actually is today.");
        sb.AppendLine();
        sb.AppendLine("**4. Excluded by design.** Files a release folder contains but the runner never");
        sb.AppendLine("executes — anything not matching `<Database>_*.sql`, so `_TenantDB_*` or a");
        sb.AppendLine("stand-alone `Extras.sql` — are listed in the");
        sb.AppendLine("manifest rather than included. Loose scripts at the root of the release tree are also outside");
        sb.AppendLine("the versioned trail and are not swept.");
        sb.AppendLine();
        sb.AppendLine("The **procedures** in all of those — plus the non-release folders such as `Report");
        sb.AppendLine("Scripts\\` — are collected in `Supplemental/` for reference: `Supplemental_Index.md` lists");
        sb.AppendLine("each one with every file that defines it and the database that file `USE`s. Nothing there");
        sb.AppendLine("is collapsed or included in a `_RunAll.sql`.");

        File.WriteAllText(Path.Combine(root, "00_ReadMe.md"), sb.ToString(), MarkdownOut);
    }
}
