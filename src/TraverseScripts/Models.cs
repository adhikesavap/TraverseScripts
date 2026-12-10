namespace TraverseScripts;

internal enum SqlObjectKind
{
    Procedure,
    Function,
    Table,
    TableType,
    View,
    Trigger,
    Index,
}

/// <summary>
/// Schema-qualified identity of a SQL object. Comparison is case-insensitive because
/// SQL Server object names are case-insensitive under the default collation, so this
/// works directly as a dictionary/set key without callers normalising first.
/// </summary>
internal sealed record SqlObjectRef(string Schema, string Name)
{
    public string Qualified => $"[{Schema}].[{Name}]";

    public bool Equals(SqlObjectRef? other) =>
        other is not null
        && string.Equals(Schema, other.Schema, StringComparison.OrdinalIgnoreCase)
        && string.Equals(Name, other.Name, StringComparison.OrdinalIgnoreCase);

    public override int GetHashCode() => HashCode.Combine(
        Schema.ToLowerInvariant(),
        Name.ToLowerInvariant());

    public override string ToString() => Qualified;
}

/// <summary>
/// One database's release-script family. Proc scripts are searched newest-first with an
/// early exit; schema scripts are swept oldest-first because a table's shape is its
/// CREATE plus every later ALTER.
/// </summary>
internal sealed record DatabaseTarget(
    string Name,
    string[] ProcPatterns,
    string[] SchemaPatterns,
    string[] DatabaseAliases,
    string RunHint)
{
    /// <summary>True if a three-part name's database part belongs to this target.</summary>
    public bool Owns(string databaseName) =>
        DatabaseAliases.Contains(databaseName, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The single glob covering every release file for this database - deliberately the same
    /// shape RunUpdates.bat uses ("set FILENAME=%DBNAME%_*"), so sweep mode inherits the
    /// runner's own definition of what belongs to a database and what it never executes.
    /// Files prefixed "_" fall outside it exactly as they do for the runner.
    /// </summary>
    public required string SweepPattern { get; init; }

    /// <summary>
    /// An extra SQLCMD variable to alias to $(dbName), or null. TenantDB needs "tdbName":
    /// replayed batches reference $(tdbName) directly, inherited from the release scripts.
    /// </summary>
    public string? AlsoDefines { get; init; }

    /// <summary>
    /// The SQLCMD preamble every sweep output file opens with.
    ///
    /// The database is a REQUIRED variable, never a literal. A hardcoded
    /// "USE [Account_Admin]" silently overrides sqlcmd's -d and would execute against
    /// the live database when the intent was a scratch copy. There is deliberately no default:
    /// a default that resolves to production is exactly the failure worth preventing.
    ///
    /// ":on error exit" is load-bearing. Without it an undefined $(dbName) only warns, the USE
    /// fails, and sqlcmd carries on running every remaining batch against whatever database the
    /// connection happened to open - then exits 0.
    /// </summary>
    public IEnumerable<string> Preamble()
    {
        yield return ":on error exit";

        if (AlsoDefines is { } alias)
            yield return $":setvar {alias} \"$(dbName)\"";

        yield return "USE [$(dbName)]";
        yield return "GO";

        // Belt and braces: proves the context is what was asked for before any DDL runs.
        yield return "IF DB_NAME() <> N'$(dbName)'";
        yield return "    RAISERROR(N'Refusing to run: database context is not $(dbName).', 16, 1);";
        yield return "GO";
        yield return "SET ANSI_NULLS ON;";
        yield return "GO";
        yield return "SET QUOTED_IDENTIFIER ON;";
        yield return "GO";
    }
}

/// <summary>
/// A sweep output file. The numeric prefix is dependency order: types and tables must exist
/// before the code that binds to them, and data goes last.
/// </summary>
internal enum SweepCategory
{
    /// <summary>
    /// Synthesized, not extracted. Every schema the bundle puts an object into, created if
    /// missing. The release folders never create schemas - that happens in the bootstrap
    /// scripts at the root of the release tree (a CreateDatabases.sql, say), which
    /// are outside the versioned trail. Without this a fresh database fails immediately with
    /// "The specified schema name 'Reports' either does not exist".
    /// </summary>
    Schemas = 0,

    TableTypes = 1,
    Tables = 2,
    Indexes = 3,
    Functions = 4,
    Views = 5,
    Procedures = 6,
    Triggers = 7,
    Data = 8,

    /// <summary>
    /// Batches the sweep replaces with its own equivalents: per-file USE/SET preambles, and the
    /// DROP guards that precede each CREATE PROCEDURE. Written for audit but deliberately kept
    /// out of _RunAll.sql - replaying the guards would drop the procedures just created.
    /// </summary>
    Superseded = 98,

    Unclassified = 99,
}

/// <summary>
/// Identity of a collapsed object. The database is part of the key on purpose: the same
/// procedure name can exist in several databases (a shared lookup procedure, say). Keying on schema+name alone silently merges two databases and drops one definition.
/// </summary>
internal readonly record struct CollapseKey(string Database, string Schema, string Name)
{
    public bool Equals(CollapseKey other) =>
        string.Equals(Database, other.Database, StringComparison.OrdinalIgnoreCase)
        && string.Equals(Schema, other.Schema, StringComparison.OrdinalIgnoreCase)
        && string.Equals(Name, other.Name, StringComparison.OrdinalIgnoreCase);

    public override int GetHashCode() => HashCode.Combine(
        Database.ToLowerInvariant(),
        Schema.ToLowerInvariant(),
        Name.ToLowerInvariant());

    public override string ToString() => $"[{Schema}].[{Name}]";
}

/// <summary>One release file the sweep visited, for the manifest's coverage table.</summary>
internal sealed record SweepFile(
    string Database,
    string Version,
    string FileName,
    long Bytes,
    string? FirstUseLine,
    bool UseAgreesWithFilename);

/// <summary>Everything the sweep found for one database.</summary>
internal sealed class DatabaseSweep(string name)
{
    public string Name { get; } = name;

    /// <summary>
    /// Latest definition per object. Populated oldest-release-first with last-write-wins,
    /// which reproduces the runner's final state: within a version the runner executes files
    /// in descending name order, so the last write really is the definition that survives.
    /// </summary>
    public Dictionary<CollapseKey, ExtractedBatch> Collapsed { get; } = [];

    /// <summary>Batches streamed straight out, per replay category.</summary>
    public Dictionary<SweepCategory, int> ReplayCounts { get; } = [];

    /// <summary>Total batches read from this database's files - the left side of the coverage check.</summary>
    public int BatchesRead { get; set; }

    /// <summary>Batches that produced at least one classified object, or landed in a bucket.</summary>
    public int BatchesAccounted { get; set; }

    /// <summary>
    /// Collapsed definitions replaced by a newer release. These are NOT written out - that is
    /// the whole point of collapsing - so they are counted separately rather than being folded
    /// into "written", which would overstate what the bundle contains.
    /// </summary>
    public int SupersededByNewerRelease { get; set; }

    /// <summary>Objects whose schema was assumed to be dbo because the DDL header omitted it.</summary>
    public SortedSet<string> InferredSchema { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Source files that contributed at least one unclassified batch.</summary>
    public SortedSet<string> UnclassifiedSources { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Batches left runnable that drop a real table before redefining it. Data-destroying if
    /// replayed onto a database that already holds rows there, so they are reported explicitly.
    /// </summary>
    public SortedSet<string> TableDrops { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Every schema this database's emitted objects live in, so 00_Schemas can create them.</summary>
    public SortedSet<string> Schemas { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Self-referential database qualifiers removed so statements obey USE. A three-part name
    /// binds to the database it names, so leaving these in lets a bundle pointed at a scratch
    /// copy modify the real database instead.
    /// </summary>
    public int SelfQualifiersStripped { get; set; }

    /// <summary>
    /// Definitions recovered from inside EXEC('...') wrappers. Without the unwrap these were
    /// emitted as escaped text that could not compile.
    /// </summary>
    public int UnwrappedDynamicDefinitions { get; set; }

    /// <summary>Source files that contained at least one self-referential qualifier.</summary>
    public SortedSet<string> SelfQualifierSources { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Genuine references to one of the OTHER configured databases, left exactly as written.
    /// Rewriting one would silently repoint it, so they are reported for a human to judge.
    /// </summary>
    public SortedSet<string> CrossDatabaseRefs { get; } = new(StringComparer.OrdinalIgnoreCase);

    public IEnumerable<ExtractedBatch> CollapsedIn(SweepCategory category) =>
        Collapsed.Values
            .Where(b => SweepRouting.CategoryOf(b.Kind) == category)
            .OrderBy(b => b.Ref.Schema, StringComparer.OrdinalIgnoreCase)
            .ThenBy(b => b.Ref.Name, StringComparer.OrdinalIgnoreCase);

    public int Count(SweepCategory category) => category switch
    {
        SweepCategory.Schemas => Schemas.Count,
        _ => ReplayCounts.TryGetValue(category, out int n)
            ? n
            : Collapsed.Values.Count(b => SweepRouting.CategoryOf(b.Kind) == category),
    };
}

/// <summary>Which output file each object kind belongs in, and how it is treated.</summary>
internal static class SweepRouting
{
    public static SweepCategory CategoryOf(SqlObjectKind kind) => kind switch
    {
        SqlObjectKind.TableType => SweepCategory.TableTypes,
        SqlObjectKind.Table => SweepCategory.Tables,
        SqlObjectKind.Index => SweepCategory.Indexes,
        SqlObjectKind.Function => SweepCategory.Functions,
        SqlObjectKind.View => SweepCategory.Views,
        SqlObjectKind.Procedure => SweepCategory.Procedures,
        SqlObjectKind.Trigger => SweepCategory.Triggers,
        _ => SweepCategory.Unclassified,
    };

    /// <summary>
    /// True when an object kind can be reduced to its newest definition.
    ///
    /// Safe for code objects: every release restates them in full behind a DROP guard, so the
    /// newest copy is the whole truth. NOT safe for tables, indexes or data - those are
    /// incremental migrations (a long-lived table accumulates many cumulative ALTERs), so keeping
    /// only the newest CREATE would produce a schema missing every column added since.
    /// </summary>
    public static bool IsCollapsible(SqlObjectKind kind) => kind switch
    {
        SqlObjectKind.Procedure or SqlObjectKind.Function or SqlObjectKind.View
            or SqlObjectKind.Trigger or SqlObjectKind.TableType => true,
        _ => false,
    };

    public static string FileName(SweepCategory category) => $"{(int)category:00}_{category}.sql";

    /// <summary>Categories in run order.</summary>
    public static readonly SweepCategory[] InRunOrder =
    [
        SweepCategory.Schemas,
        SweepCategory.TableTypes,
        SweepCategory.Tables,
        SweepCategory.Indexes,
        SweepCategory.Functions,
        SweepCategory.Views,
        SweepCategory.Procedures,
        SweepCategory.Triggers,
        SweepCategory.Data,
        SweepCategory.Superseded,
        SweepCategory.Unclassified,
    ];

    /// <summary>
    /// Categories _RunAll.sql includes. Superseded is excluded because replaying DROP guards
    /// would undo the collapsed definitions; Unclassified is excluded because it is by
    /// definition the SQL the tool could not reason about, and a one-click runner should only
    /// contain statements it can vouch for. Both are on disk to be read and run deliberately.
    /// </summary>
    public static readonly SweepCategory[] Runnable =
    [
        SweepCategory.Schemas,
        SweepCategory.TableTypes,
        SweepCategory.Tables,
        SweepCategory.Indexes,
        SweepCategory.Functions,
        SweepCategory.Views,
        SweepCategory.Procedures,
        SweepCategory.Triggers,
        SweepCategory.Data,
    ];
}

/// <summary>The whole sweep, ready to be written and reported.</summary>
internal sealed class SweepResult
{
    public List<DatabaseSweep> Databases { get; } = [];
    public List<SweepFile> Files { get; } = [];

    /// <summary>Files in a release folder that match no database glob - the runner skips these too.</summary>
    public SortedSet<string> UnmatchedFiles { get; } = new(StringComparer.OrdinalIgnoreCase);

    public int VersionsScanned { get; set; }
    public string? FirstVersion { get; set; }
    public string? LastVersion { get; set; }

    public DatabaseSweep For(string database) =>
        Databases.First(d => d.Name == database);
}

/// <summary>A single GO-delimited batch lifted verbatim out of a release script.</summary>
internal sealed record ExtractedBatch(
    SqlObjectRef Ref,
    SqlObjectKind Kind,
    string Database,
    string Version,
    string SourceFile,
    bool WasAlter,
    string Text)
{
    /// <summary>
    /// Comment lines harvested from the DROP-guard batch that precedes this definition.
    /// Release scripts put the change rationale and ticket numbers there, not on the CREATE,
    /// so without this the "why" behind every procedure is lost.
    /// </summary>
    public string? Provenance { get; init; }

    /// <summary>
    /// True when the body builds SQL as strings. Dependency detection strips string
    /// literals, so for these procedures the dependency list is badly incomplete and must
    /// be labelled rather than silently trusted.
    /// </summary>
    public bool UsesDynamicSql { get; init; }

    /// <summary>Ticket numbers (#NNNNN) mentioned in the provenance comment.</summary>
    public IReadOnlyList<string> Tickets { get; init; } = [];

    /// <summary>
    /// Supplemental procedures only (see SupplementalSources): the database the source file had
    /// switched to with USE at this definition, or null when the file never says. Release scripts
    /// are routed by filename instead, so this stays null for them.
    /// </summary>
    public string? UseDatabase { get; init; }

    /// <summary>
    /// Supplemental procedures only: every other place the same procedure is defined. Files
    /// outside the release folders carry no release order, so the extracted copy is not provably
    /// the newest - the alternatives are listed rather than silently dropped.
    /// </summary>
    public List<string> AlsoDefinedIn { get; } = [];
}

/// <summary>
/// An object's reconstructed definition, assembled by sweeping releases oldest-first.
///
/// Two kinds of object need opposite treatment, and getting it backwards produces output
/// that is actively misleading:
///
///   Tables are AMENDED  - shape is the CREATE plus every later ALTER, so accumulate all.
///   Views and triggers are RESTATED - each release that changes one drops and redefines it
///   in full, so keeping every copy would emit the same object many times over with no way
///   to tell which is current. Keep only the newest.
///
/// Indexes accumulate: they are additive, guarded, and the history shows when each appeared.
/// </summary>
internal sealed class ObjectHistory(SqlObjectRef objectRef, SqlObjectKind kind)
{
    public SqlObjectRef Ref { get; } = objectRef;

    /// <summary>What this object is. Index/trigger batches are filed under their table.</summary>
    public SqlObjectKind Kind { get; private set; } = kind;

    /// <summary>Every retained batch, oldest release first.</summary>
    public List<ExtractedBatch> Batches { get; } = [];

    /// <summary>The defining CREATE. Never an index or trigger batch filed under this table.</summary>
    public ExtractedBatch? Create => Batches.FirstOrDefault(b =>
        !b.WasAlter && (b.Kind == Kind || b.Kind is SqlObjectKind.Table or SqlObjectKind.View));

    /// <summary>Table amendments only - an ALTER TRIGGER filed under this table is not one.</summary>
    public int AlterCount => Batches.Count(b => b.WasAlter && b.Kind == SqlObjectKind.Table);

    public int IndexCount => Batches.Count(b => b.Kind == SqlObjectKind.Index);

    public int TriggerCount => Batches.Count(b => b.Kind == SqlObjectKind.Trigger);

    /// <summary>
    /// Applies the per-kind rule. Callers must add in release order (oldest first) so
    /// "newest wins" for restated objects falls out of last-write-wins.
    /// </summary>
    public void Add(ExtractedBatch batch)
    {
        switch (batch.Kind)
        {
            case SqlObjectKind.View:
                // Redefined wholesale each release: keep only the newest definition.
                Batches.RemoveAll(b => b.Kind == SqlObjectKind.View);
                Kind = SqlObjectKind.View;
                break;

            case SqlObjectKind.Trigger:
                // Also restated wholesale, but PER TRIGGER NAME - one table can carry
                // several distinct triggers (insert + update), which must all survive.
                string? name = SqlScanner.TriggerName(batch.Text);
                Batches.RemoveAll(b =>
                    b.Kind == SqlObjectKind.Trigger
                    && string.Equals(SqlScanner.TriggerName(b.Text), name, StringComparison.OrdinalIgnoreCase));
                break;

            case SqlObjectKind.Table:
                // A real table batch decides the object's identity, e.g. when a trigger
                // batch happened to be encountered before the table's own DDL.
                Kind = SqlObjectKind.Table;
                break;
        }

        Batches.Add(batch);
    }

    /// <summary>Definition + amendments first, then indexes, then triggers - each in release order.</summary>
    public IEnumerable<ExtractedBatch> InOrder()
    {
        foreach (var b in Batches.Where(b => b.Kind is not (SqlObjectKind.Index or SqlObjectKind.Trigger)))
            yield return b;

        foreach (var b in Batches.Where(b => b.Kind == SqlObjectKind.Index))
            yield return b;

        foreach (var b in Batches.Where(b => b.Kind == SqlObjectKind.Trigger))
            yield return b;
    }
}

internal enum DependencyKind
{
    TableOrView,
    Procedure,
    TableType,
}

/// <summary>
/// An object reference found inside a procedure body. <paramref name="Database"/> is set
/// only for three-part names (e.g. Account_Admin.dbo.Users).
/// </summary>
internal sealed record DependencyRef(string? Database, string Schema, string Name, DependencyKind Kind)
{
    public SqlObjectRef ToObjectRef() => new(Schema, Name);

    /// <summary>Schema is empty when the reference was unqualified in the body.</summary>
    public override string ToString() => (Database, Schema) switch
    {
        (null, "") => $"[{Name}]",
        (null, _) => $"[{Schema}].[{Name}]",
        (_, "") => $"[{Database}]..[{Name}]",
        _ => $"[{Database}].[{Schema}].[{Name}]",
    };
}

/// <summary>
/// A schema/table/view dependency wanted by a module's procedures, plus the database it was
/// qualified to when the reference said so explicitly. Database is null for the common case -
/// an unqualified two-part reference inside a procedure body genuinely doesn't say which target
/// database it means, and ReplaySchema does not guess: it keeps searching every target for those,
/// exactly as before.
///
/// When a reference WAS qualified to one of the configured targets, keeping that here is what
/// lets ReplaySchema tell apart two same-named objects that live in different databases.
/// The same bare name can be a genuinely different table, with a different shape, in TenantDB
/// (TenantDB_Tables.sql) and in Account_Admin (Account_Admin_Tables.sql). Before this type
/// existed, both were spliced into one ObjectHistory with no warning - see ReplaySchema in
/// Program.cs.
/// </summary>
internal readonly record struct WantedSchemaObject(string? Database, string Name)
{
    public bool Equals(WantedSchemaObject other) =>
        string.Equals(Database, other.Database, StringComparison.OrdinalIgnoreCase)
        && string.Equals(Name, other.Name, StringComparison.OrdinalIgnoreCase);

    public override int GetHashCode() => HashCode.Combine(
        Database?.ToLowerInvariant(),
        Name.ToLowerInvariant());
}

/// <summary>Everything discovered for one module, ready to be written out.</summary>
internal sealed class ModuleResult(string moduleName)
{
    public string ModuleName { get; } = moduleName;

    /// <summary>Procedures in discovery order (newest release first).</summary>
    public List<ExtractedBatch> Procedures { get; } = [];

    /// <summary>Requested names that were not found in any release script.</summary>
    public List<string> Missing { get; } = [];

    /// <summary>Procedure -> the objects its body references.</summary>
    public Dictionary<SqlObjectRef, List<DependencyRef>> Dependencies { get; } = [];

    /// <summary>Reconstructed definition for every dependency we could resolve.</summary>
    public Dictionary<SqlObjectRef, ObjectHistory> Schema { get; } = [];

    /// <summary>Three-part references pointing at a database outside the configured targets.</summary>
    public HashSet<string> UnresolvedCrossDatabase { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// A bare object name that resolved to a real definition in more than one configured
    /// database while replaying schema history - e.g. [dbo].[Settings] can be a genuinely
    /// different table, with a different shape, in TenantDB and in Account_Admin.
    /// Unqualified references can't say which database they mean, so the first database found
    /// wins (see ReplaySchema) and the collision is recorded here instead of silently splicing
    /// two unrelated databases' histories into one object.
    /// </summary>
    public SortedSet<string> CrossDatabaseNameCollisions { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Table types a procedure takes as a parameter but whose definition was not found.
    /// These make the procs file un-runnable on a database that lacks them, so they are
    /// surfaced rather than left to fail at execution time.
    /// </summary>
    public HashSet<string> UnresolvedTypes { get; } = new(StringComparer.OrdinalIgnoreCase);

    public IEnumerable<ExtractedBatch> ProceduresFor(string database) =>
        Procedures.Where(p => p.Database == database);

    /// <summary>
    /// Table types named as READONLY parameters by this database's procedures. These must be
    /// created before the procedures, so they are emitted as a runnable prerequisites file
    /// rather than left in the reference-only schema dump.
    /// </summary>
    public IEnumerable<ObjectHistory> RequiredTypesFor(string database)
    {
        var needed = ProceduresFor(database)
            .SelectMany(p => Dependencies.TryGetValue(p.Ref, out var deps) ? deps : [])
            .Where(d => d.Kind == DependencyKind.TableType)
            .Select(d => d.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return Schema.Values.Where(h =>
            h.Kind == SqlObjectKind.TableType
            && h.Create is not null
            && h.Create.Database == database
            && needed.Contains(h.Ref.Name));
    }
}
