namespace TraverseScripts;

/// <summary>
/// The DESIRED STATE of one database, read from its catalogs rather than reconstructed from
/// migration scripts.
///
/// This is the whole point of baseline mode. Sweep mode replays the full release history, which
/// can fail: one release adds a column with an inline DEFAULT and then adds a named DEFAULT for
/// the same column unguarded, so a replay onto a database that lacks the column dies on
/// Msg 1781. Worse, procedures cannot be brought current before tables are - most errors in a
/// clone run were "Invalid column name" for columns that arrive in a later release.
///
/// Reading the final shape from sys.* sidesteps all of it, and also every static-analysis bug the
/// script scanner accumulated: comment-blind GO splitting, definitions buried in
/// EXEC dbo.sp_executesql, three-part ALTER TABLE names, Windows-1252 read as UTF-8.
/// </summary>
internal sealed class BaselineDatabase(string folder, string database)
{
    /// <summary>Bundle folder name, e.g. "TenantDB".</summary>
    public string Folder { get; } = folder;

    /// <summary>Actual database read, e.g. "AcmeTenant".</summary>
    public string Database { get; } = database;

    /// <summary>Version from SchemaChangeLog, or null when the table is absent.</summary>
    public string? SchemaVersion { get; set; }

    public List<string> Schemas { get; } = [];
    public List<AssemblyModel> Assemblies { get; } = [];
    public List<TableTypeModel> TableTypes { get; } = [];
    public List<TableModel> Tables { get; } = [];
    public List<ConstraintModel> Constraints { get; } = [];
    public List<IndexModel> Indexes { get; } = [];
    public List<ProgrammableModel> Programmables { get; } = [];

    /// <summary>Objects the tool chose not to emit at all, with the reason. Never silent.</summary>
    public List<string> Excluded { get; } = [];
}

/// <summary>A CLR assembly plus the functions it backs. Nothing in the release trail registers
/// these, which is why a fresh database fails with "Assembly 'CLR_Helpers' was not found".</summary>
internal sealed record AssemblyModel(
    string Name,
    string PermissionSet,
    byte[] Content,
    List<ClrModuleModel> Modules);

internal sealed record ClrModuleModel(
    string Schema,
    string Name,
    string TypeDesc,
    string AssemblyName,
    string AssemblyClass,
    string AssemblyMethod,
    string? ReturnsTable);

internal sealed record TableTypeModel(string Schema, string Name, List<ColumnModel> Columns);

internal sealed record TableModel(string Schema, string Name, List<ColumnModel> Columns)
{
    public string Qualified => $"[{Schema}].[{Name}]";
}

/// <summary>
/// One column's desired shape. <see cref="Definition"/> is the rendered T-SQL fragment, e.g.
/// "[IsArchived] [bit] NULL".
/// </summary>
internal sealed record ColumnModel(
    string Name,
    string TypeName,
    short MaxLength,
    byte Precision,
    byte Scale,
    bool IsNullable,
    bool IsIdentity,
    string? IdentitySeedIncrement,
    string? ComputedDefinition,
    string? Collation,
    int ColumnId)
{
    /// <summary>
    /// The type as written in DDL, with length/precision restored. sys.columns stores max_length in
    /// BYTES, so an nvarchar(50) reports 100 and must be halved; -1 means MAX.
    /// </summary>
    public string RenderedType => TypeName.ToLowerInvariant() switch
    {
        "nvarchar" or "nchar" => $"[{TypeName}]({(MaxLength == -1 ? "max" : (MaxLength / 2).ToString())})",
        "varchar" or "char" or "varbinary" or "binary" =>
            $"[{TypeName}]({(MaxLength == -1 ? "max" : MaxLength.ToString())})",
        "decimal" or "numeric" => $"[{TypeName}]({Precision}, {Scale})",
        "datetime2" or "datetimeoffset" or "time" => $"[{TypeName}]({Scale})",
        _ => $"[{TypeName}]",
    };

    /// <summary>The full column definition for a CREATE TABLE or ALTER TABLE ADD.</summary>
    public string Definition
    {
        get
        {
            if (ComputedDefinition is { } computed)
                return $"[{Name}] AS {computed}";

            string sql = $"[{Name}] {RenderedType}";

            if (Collation is { } collation && TypeName.Contains("char", StringComparison.OrdinalIgnoreCase))
                sql += $" COLLATE {collation}";

            if (IsIdentity)
                sql += $" IDENTITY{IdentitySeedIncrement}";

            return sql + (IsNullable ? " NULL" : " NOT NULL");
        }
    }

    /// <summary>Shape only, for comparing against what a target database already has.</summary>
    public string ShapeKey => $"{TypeName}|{MaxLength}|{Precision}|{Scale}|{IsNullable}";
}

internal enum ConstraintKind { PrimaryKey, Unique, Default, Check, ForeignKey }

internal sealed record ConstraintModel(
    ConstraintKind Kind,
    string Schema,
    string Table,
    string Name,
    string Definition);

internal sealed record IndexModel(
    string Schema,
    string Table,
    string Name,
    string Definition);

/// <summary>
/// A procedure, function, view or trigger with the exact text SQL Server holds.
///
/// <see cref="Depth"/> is its position in the dependency graph, from
/// sys.sql_expression_dependencies. Emitting in depth order means a view built on another view
/// compiles first time rather than relying on a second pass.
/// </summary>
internal sealed record ProgrammableModel(
    SqlObjectKind Kind,
    string Schema,
    string Name,
    string Definition,
    int Depth,
    bool UsesQuotedIdentifier = true,
    bool UsesAnsiNulls = true)
{
    public string Qualified => $"[{Schema}].[{Name}]";

    /// <summary>True when no release script defines this object - a hotfix or an orphan.</summary>
    public bool ServerOnly { get; set; }
}
