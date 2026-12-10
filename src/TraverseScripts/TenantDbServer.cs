using Microsoft.Data.SqlClient;

namespace TraverseScripts;

/// <summary>What the server says about itself - printed so a mistyped alias is visible.</summary>
internal sealed record ServerIdentity(string ServerName, string ProductVersion);

/// <summary>
/// What the deployment needs to know about the target before running anything.
/// </summary>
/// <param name="Exists">A database of that name is on the server.</param>
/// <param name="State">sys.databases.state_desc (ONLINE, RESTORING, ...).</param>
/// <param name="ReadOnly">sys.databases.is_read_only.</param>
/// <param name="ContextName">DB_NAME() after connecting to it - must equal the requested name.</param>
/// <param name="HasTenantDbChangeLog">[Tenant_Data].[SchemaChangeLog] exists. Account_Admin
/// keeps its log in [dbo] and SharedDB in [Shared], so this is what tells a tenant
/// database apart from the other two.</param>
/// <param name="MaxPatchNumber">MAX(PatchNumber) as an integer - exactly the number the runner's
/// ":EXIT(SELECT max([PatchNumber]) ...)" probe turns into its exit code. Null when the log is empty.</param>
/// <param name="Stamps">Every distinct PatchNumber recorded.</param>
internal sealed record DatabaseState(
    bool Exists,
    string? State,
    bool ReadOnly,
    string? ContextName,
    bool HasTenantDbChangeLog,
    int? MaxPatchNumber,
    IReadOnlySet<int> Stamps)
{
    public static DatabaseState Missing { get; } =
        new(false, null, false, null, false, null, new HashSet<int>());
}

internal interface ITenantDbServer
{
    ServerIdentity Identify();

    DatabaseState Probe(string database);

    /// <summary>The only write this tool issues itself. Everything else runs through sqlcmd.</summary>
    void CreateDatabase(string database);
}

/// <summary>
/// The tool's own SQL. Every query except <see cref="CreateDatabase"/> is a SELECT against sys.*
/// or SchemaChangeLog, on a connection opened with ApplicationIntent=ReadOnly. Release scripts are
/// never executed here - that is sqlcmd's job, exactly as in RunUpdates.bat.
/// </summary>
internal sealed class TenantDbServer(SqlLogin login) : ITenantDbServer
{
    public ServerIdentity Identify()
    {
        using var cn = Open("master", readOnly: true);
        using var cmd = Command(cn, "SELECT CAST(@@SERVERNAME AS nvarchar(256)), CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(64));");
        using var r = cmd.ExecuteReader();
        r.Read();

        return new ServerIdentity(r.IsDBNull(0) ? "(unknown)" : r.GetString(0), r.IsDBNull(1) ? "?" : r.GetString(1));
    }

    public DatabaseState Probe(string database)
    {
        string? state;
        bool readOnly;

        // Existence is checked from master, so probing never depends on the target accepting
        // connections and never creates anything by connecting.
        using (var cn = Open("master", readOnly: true))
        using (var cmd = Command(cn, "SELECT state_desc, is_read_only FROM sys.databases WHERE name = @db;"))
        {
            cmd.Parameters.AddWithValue("@db", database);
            using var r = cmd.ExecuteReader();

            if (!r.Read())
                return DatabaseState.Missing;

            state = r.GetString(0);
            readOnly = r.GetBoolean(1);
        }

        if (!state.Equals("ONLINE", StringComparison.OrdinalIgnoreCase))
            return new DatabaseState(true, state, readOnly, null, false, null, new HashSet<int>());

        using var db = Open(database, readOnly: true);

        string context;
        bool hasLog;

        using (var cmd = Command(db, "SELECT DB_NAME(), CASE WHEN OBJECT_ID(N'[Tenant_Data].[SchemaChangeLog]', N'U') IS NULL THEN 0 ELSE 1 END;"))
        using (var r = cmd.ExecuteReader())
        {
            r.Read();
            context = r.GetString(0);
            hasLog = r.GetInt32(1) == 1;
        }

        var stamps = new HashSet<int>();
        int? max = null;

        if (hasLog)
        {
            // PatchNumber is varchar(4), zero-padded ('0003'), so the string MAX the runner takes
            // and the numeric max agree. Anything non-numeric is reported, never guessed around.
            using var cmd = Command(db, "SELECT DISTINCT PatchNumber FROM [Tenant_Data].[SchemaChangeLog];");
            using var r = cmd.ExecuteReader();

            while (r.Read())
            {
                string raw = r.GetString(0).Trim();

                if (!int.TryParse(raw, out int fix))
                    throw new InvalidOperationException(
                        $"[Tenant_Data].[SchemaChangeLog] holds a non-numeric PatchNumber '{raw}'. "
                        + "The runner's version probe would misread it too; fix the log before deploying.");

                stamps.Add(fix);
            }

            if (stamps.Count > 0)
                max = stamps.Max();
        }

        return new DatabaseState(true, state, readOnly, context, hasLog, max, stamps);
    }

    public void CreateDatabase(string database)
    {
        // The name has already been validated as a plain identifier (letters, digits, '_'), so the
        // bracket-quoting here is belt and braces rather than the only defence.
        using var cn = Open("master", readOnly: false);
        using var cmd = Command(cn, $"CREATE DATABASE [{database.Replace("]", "]]")}];");
        cmd.ExecuteNonQuery();
    }

    private SqlConnection Open(string database, bool readOnly)
    {
        var cn = new SqlConnection(login.ConnectionString(database, readOnly));
        cn.Open();
        return cn;
    }

    private static SqlCommand Command(SqlConnection cn, string sql)
    {
        var cmd = cn.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 120;
        return cmd;
    }
}
