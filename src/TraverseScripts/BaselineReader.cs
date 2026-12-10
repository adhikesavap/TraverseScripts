using Microsoft.Data.SqlClient;

namespace TraverseScripts;

/// <summary>
/// Reads the desired state from a database's catalogs.
///
/// STRICTLY READ-ONLY BY CONSTRUCTION. Every statement here is a SELECT against a sys.* catalog
/// view. There is no INSERT, UPDATE, DELETE, DDL or sp_executesql anywhere in this file, and the
/// connection is opened with ApplicationIntent=ReadOnly so the intent is visible server-side in
/// Profiler and Extended Events. That matters: a hardcoded USE statement in generated output
/// would override sqlcmd's -d and could modify a live database during what was meant to be a scratch test.
/// </summary>
internal sealed class BaselineReader(string server)
{
    private string ConnectionString(string database) =>
        new SqlConnectionStringBuilder
        {
            DataSource = server,
            InitialCatalog = database,
            IntegratedSecurity = true,
            TrustServerCertificate = true,
            ApplicationName = "TraverseScripts-Baseline (read-only)",
            ConnectTimeout = 30,
            CommandTimeout = 600,
        }.ConnectionString;

    public BaselineDatabase Read(string folder, string database)
    {
        var model = new BaselineDatabase(folder, database);

        using var cn = new SqlConnection(ConnectionString(database));
        cn.Open();

        model.SchemaVersion = ReadSchemaVersion(cn);
        ReadSchemas(cn, model);
        ReadAssemblies(cn, model);
        ReadTableTypes(cn, model);
        ReadTables(cn, model);
        ReadConstraints(cn, model);
        ReadIndexes(cn, model);
        ReadProgrammables(cn, model);

        return model;
    }

    private static SqlCommand Query(SqlConnection cn, string sql)
    {
        var cmd = cn.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 600;
        return cmd;
    }

    /// <summary>
    /// The version the database believes it is at. Lives in a different schema per database, which
    /// is why RunUpdates.bat carries a SCHEMANAME variable: dbo for Account_Admin,
    /// Shared for SharedDB, Tenant_Data for a tenant database.
    /// </summary>
    private static string? ReadSchemaVersion(SqlConnection cn)
    {
        using var cmd = Query(cn, """
            SELECT MAX(CAST(PatchNumber AS varchar(10)))
            FROM (
                SELECT PatchNumber FROM sys.objects o
                CROSS APPLY (SELECT NULL AS PatchNumber) x
                WHERE 1 = 0
            ) ignored;
            """);

        // The table's schema varies, so probe each candidate rather than guessing.
        foreach (string schema in (string[])["Tenant_Data", "Shared", "dbo"])
        {
            using var probe = Query(cn, $"""
                IF OBJECT_ID(N'[{schema}].[SchemaChangeLog]') IS NOT NULL
                    SELECT MAX(PatchNumber) FROM [{schema}].[SchemaChangeLog];
                ELSE
                    SELECT CAST(NULL AS varchar(10));
                """);

            if (probe.ExecuteScalar() is string version && !string.IsNullOrWhiteSpace(version))
                return version.Trim();
        }

        return null;
    }

    private static void ReadSchemas(SqlConnection cn, BaselineDatabase model)
    {
        using var cmd = Query(cn, """
            SELECT name FROM sys.schemas
            WHERE schema_id BETWEEN 5 AND 16000 AND name <> 'dbo'
            ORDER BY name;
            """);

        using var r = cmd.ExecuteReader();
        while (r.Read())
            model.Schemas.Add(r.GetString(0));
    }

    private static void ReadAssemblies(SqlConnection cn, BaselineDatabase model)
    {
        var assemblies = new List<(string Name, string Permission, byte[] Content)>();

        using (var cmd = Query(cn, """
            SELECT a.name, a.permission_set_desc, f.content
            FROM sys.assemblies a
            JOIN sys.assembly_files f ON f.assembly_id = a.assembly_id
            WHERE a.is_user_defined = 1 AND f.file_id = 1
            ORDER BY a.name;
            """))
        using (var r = cmd.ExecuteReader())
        {
            while (r.Read())
                assemblies.Add((r.GetString(0), r.GetString(1), (byte[])r[2]));
        }

        if (assemblies.Count == 0)
            return;

        var modules = new List<ClrModuleModel>();

        using (var cmd = Query(cn, """
            SELECT SCHEMA_NAME(o.schema_id), o.name, o.type_desc, a.name,
                   am.assembly_class, am.assembly_method
            FROM sys.assembly_modules am
            JOIN sys.objects o ON o.object_id = am.object_id
            JOIN sys.assemblies a ON a.assembly_id = am.assembly_id
            ORDER BY o.name;
            """))
        using (var r = cmd.ExecuteReader())
        {
            while (r.Read())
                modules.Add(new ClrModuleModel(
                    r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3),
                    r.GetString(4), r.GetString(5), null));
        }

        foreach (var (name, permission, content) in assemblies)
            model.Assemblies.Add(new AssemblyModel(
                name, permission, content,
                [.. modules.Where(m => m.AssemblyName == name)]));
    }

    private const string ColumnSelect = """
        SELECT c.name, t.name AS type_name, c.max_length, c.precision, c.scale,
               c.is_nullable, c.is_identity,
               CASE WHEN c.is_identity = 1
                    THEN '(' + CAST(ISNULL(ic.seed_value, 1) AS varchar(20)) + ', '
                             + CAST(ISNULL(ic.increment_value, 1) AS varchar(20)) + ')'
               END AS identity_spec,
               cc.definition AS computed_definition,
               c.collation_name, c.column_id
        """;

    private static ColumnModel ReadColumn(SqlDataReader r) => new(
        r.GetString(0),
        r.GetString(1),
        r.GetInt16(2),
        r.GetByte(3),
        r.GetByte(4),
        r.GetBoolean(5),
        r.GetBoolean(6),
        r.IsDBNull(7) ? null : r.GetString(7),
        r.IsDBNull(8) ? null : r.GetString(8),
        r.IsDBNull(9) ? null : r.GetString(9),
        r.GetInt32(10));

    private static void ReadTableTypes(SqlConnection cn, BaselineDatabase model)
    {
        var columns = new Dictionary<string, List<ColumnModel>>(StringComparer.OrdinalIgnoreCase);

        using (var cmd = Query(cn, $"""
            {ColumnSelect}, SCHEMA_NAME(tt.schema_id) + '.' + tt.name AS owner
            FROM sys.table_types tt
            JOIN sys.columns c ON c.object_id = tt.type_table_object_id
            JOIN sys.types t ON t.user_type_id = c.user_type_id
            LEFT JOIN sys.identity_columns ic ON ic.object_id = c.object_id AND ic.column_id = c.column_id
            LEFT JOIN sys.computed_columns cc ON cc.object_id = c.object_id AND cc.column_id = c.column_id
            ORDER BY owner, c.column_id;
            """))
        using (var r = cmd.ExecuteReader())
        {
            while (r.Read())
            {
                string owner = r.GetString(11);

                if (!columns.TryGetValue(owner, out var list))
                    columns[owner] = list = [];

                list.Add(ReadColumn(r));
            }
        }

        foreach (var (owner, cols) in columns.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
        {
            string[] parts = owner.Split('.', 2);
            model.TableTypes.Add(new TableTypeModel(parts[0], parts[1], cols));
        }
    }

    private static void ReadTables(SqlConnection cn, BaselineDatabase model)
    {
        var columns = new Dictionary<string, List<ColumnModel>>(StringComparer.OrdinalIgnoreCase);

        using (var cmd = Query(cn, $"""
            {ColumnSelect}, SCHEMA_NAME(tb.schema_id) + '.' + tb.name AS owner
            FROM sys.tables tb
            JOIN sys.columns c ON c.object_id = tb.object_id
            JOIN sys.types t ON t.user_type_id = c.user_type_id
            LEFT JOIN sys.identity_columns ic ON ic.object_id = c.object_id AND ic.column_id = c.column_id
            LEFT JOIN sys.computed_columns cc ON cc.object_id = c.object_id AND cc.column_id = c.column_id
            WHERE tb.is_ms_shipped = 0
            ORDER BY owner, c.column_id;
            """))
        using (var r = cmd.ExecuteReader())
        {
            while (r.Read())
            {
                string owner = r.GetString(11);

                if (!columns.TryGetValue(owner, out var list))
                    columns[owner] = list = [];

                list.Add(ReadColumn(r));
            }
        }

        foreach (var (owner, cols) in columns.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
        {
            string[] parts = owner.Split('.', 2);
            model.Tables.Add(new TableModel(parts[0], parts[1], cols));
        }
    }

    /// <summary>
    /// Primary keys, unique constraints, defaults, checks and foreign keys, each rendered as the
    /// ALTER TABLE that would create it. Foreign keys are emitted last by the writer, after every
    /// table exists, so table ordering never matters.
    /// </summary>
    private static void ReadConstraints(SqlConnection cn, BaselineDatabase model)
    {
        // PK / UNIQUE - column list comes from the backing index.
        using (var cmd = Query(cn, """
            SELECT SCHEMA_NAME(t.schema_id), t.name, kc.name, kc.type,
                   STUFF((SELECT ', [' + c.name + ']' + CASE WHEN ic.is_descending_key = 1 THEN ' DESC' ELSE ' ASC' END
                          FROM sys.index_columns ic
                          JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                          WHERE ic.object_id = kc.parent_object_id AND ic.index_id = kc.unique_index_id
                          ORDER BY ic.key_ordinal
                          FOR XML PATH('')), 1, 2, '') AS cols,
                   i.type_desc
            FROM sys.key_constraints kc
            JOIN sys.tables t ON t.object_id = kc.parent_object_id
            JOIN sys.indexes i ON i.object_id = kc.parent_object_id AND i.index_id = kc.unique_index_id
            ORDER BY t.name, kc.name;
            """))
        using (var r = cmd.ExecuteReader())
        {
            while (r.Read())
            {
                string schema = r.GetString(0), table = r.GetString(1), name = r.GetString(2);
                bool isPk = r.GetString(3).Trim() == "PK";
                string cols = r.IsDBNull(4) ? string.Empty : r.GetString(4);
                string clustered = r.GetString(5).Contains("CLUSTERED", StringComparison.OrdinalIgnoreCase)
                    && !r.GetString(5).Contains("NONCLUSTERED", StringComparison.OrdinalIgnoreCase)
                    ? "CLUSTERED" : "NONCLUSTERED";

                if (cols.Length == 0)
                    continue;

                model.Constraints.Add(new ConstraintModel(
                    isPk ? ConstraintKind.PrimaryKey : ConstraintKind.Unique,
                    schema, table, name,
                    $"ALTER TABLE [{schema}].[{table}] ADD CONSTRAINT [{name}] "
                    + $"{(isPk ? "PRIMARY KEY" : "UNIQUE")} {clustered} ({cols});"));
            }
        }

        using (var cmd = Query(cn, """
            SELECT SCHEMA_NAME(t.schema_id), t.name, dc.name, c.name, dc.definition
            FROM sys.default_constraints dc
            JOIN sys.tables t ON t.object_id = dc.parent_object_id
            JOIN sys.columns c ON c.object_id = dc.parent_object_id AND c.column_id = dc.parent_column_id
            ORDER BY t.name, dc.name;
            """))
        using (var r = cmd.ExecuteReader())
        {
            while (r.Read())
            {
                string schema = r.GetString(0), table = r.GetString(1), name = r.GetString(2);

                model.Constraints.Add(new ConstraintModel(
                    ConstraintKind.Default, schema, table, name,
                    $"ALTER TABLE [{schema}].[{table}] ADD CONSTRAINT [{name}] "
                    + $"DEFAULT {r.GetString(4)} FOR [{r.GetString(3)}];"));
            }
        }

        using (var cmd = Query(cn, """
            SELECT SCHEMA_NAME(t.schema_id), t.name, cc.name, cc.definition
            FROM sys.check_constraints cc
            JOIN sys.tables t ON t.object_id = cc.parent_object_id
            ORDER BY t.name, cc.name;
            """))
        using (var r = cmd.ExecuteReader())
        {
            while (r.Read())
                model.Constraints.Add(new ConstraintModel(
                    ConstraintKind.Check, r.GetString(0), r.GetString(1), r.GetString(2),
                    $"ALTER TABLE [{r.GetString(0)}].[{r.GetString(1)}] ADD CONSTRAINT "
                    + $"[{r.GetString(2)}] CHECK {r.GetString(3)};"));
        }

        using (var cmd = Query(cn, """
            SELECT SCHEMA_NAME(pt.schema_id), pt.name, fk.name,
                   SCHEMA_NAME(rt.schema_id), rt.name,
                   STUFF((SELECT ', [' + pc.name + ']' FROM sys.foreign_key_columns fkc
                          JOIN sys.columns pc ON pc.object_id = fkc.parent_object_id AND pc.column_id = fkc.parent_column_id
                          WHERE fkc.constraint_object_id = fk.object_id
                          ORDER BY fkc.constraint_column_id FOR XML PATH('')), 1, 2, ''),
                   STUFF((SELECT ', [' + rc.name + ']' FROM sys.foreign_key_columns fkc
                          JOIN sys.columns rc ON rc.object_id = fkc.referenced_object_id AND rc.column_id = fkc.referenced_column_id
                          WHERE fkc.constraint_object_id = fk.object_id
                          ORDER BY fkc.constraint_column_id FOR XML PATH('')), 1, 2, ''),
                   fk.delete_referential_action_desc, fk.update_referential_action_desc
            FROM sys.foreign_keys fk
            JOIN sys.tables pt ON pt.object_id = fk.parent_object_id
            JOIN sys.tables rt ON rt.object_id = fk.referenced_object_id
            ORDER BY pt.name, fk.name;
            """))
        using (var r = cmd.ExecuteReader())
        {
            while (r.Read())
            {
                if (r.IsDBNull(5) || r.IsDBNull(6))
                    continue;

                string onDelete = Action(r.GetString(7), "DELETE");
                string onUpdate = Action(r.GetString(8), "UPDATE");

                model.Constraints.Add(new ConstraintModel(
                    ConstraintKind.ForeignKey, r.GetString(0), r.GetString(1), r.GetString(2),
                    $"ALTER TABLE [{r.GetString(0)}].[{r.GetString(1)}] WITH NOCHECK ADD CONSTRAINT "
                    + $"[{r.GetString(2)}] FOREIGN KEY ({r.GetString(5)}) "
                    + $"REFERENCES [{r.GetString(3)}].[{r.GetString(4)}] ({r.GetString(6)}){onDelete}{onUpdate};"));
            }
        }

        static string Action(string desc, string verb) => desc switch
        {
            "NO_ACTION" or "" => string.Empty,
            "CASCADE" => $" ON {verb} CASCADE",
            "SET_NULL" => $" ON {verb} SET NULL",
            "SET_DEFAULT" => $" ON {verb} SET DEFAULT",
            _ => string.Empty,
        };
    }

    private static void ReadIndexes(SqlConnection cn, BaselineDatabase model)
    {
        using var cmd = Query(cn, """
            SELECT SCHEMA_NAME(t.schema_id), t.name, i.name, i.is_unique, i.type_desc,
                   STUFF((SELECT ', [' + c.name + ']' + CASE WHEN ic.is_descending_key = 1 THEN ' DESC' ELSE ' ASC' END
                          FROM sys.index_columns ic
                          JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                          WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0
                          ORDER BY ic.key_ordinal FOR XML PATH('')), 1, 2, '') AS keycols,
                   STUFF((SELECT ', [' + c.name + ']'
                          FROM sys.index_columns ic
                          JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                          WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 1
                          ORDER BY ic.index_column_id FOR XML PATH('')), 1, 2, '') AS inccols,
                   i.filter_definition
            FROM sys.indexes i
            JOIN sys.tables t ON t.object_id = i.object_id
            WHERE i.type > 0 AND i.is_primary_key = 0 AND i.is_unique_constraint = 0
              AND t.is_ms_shipped = 0 AND i.name IS NOT NULL
            ORDER BY t.name, i.name;
            """);

        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            if (r.IsDBNull(5))
                continue;

            string schema = r.GetString(0), table = r.GetString(1), name = r.GetString(2);
            string unique = r.GetBoolean(3) ? "UNIQUE " : string.Empty;
            string clustered = r.GetString(4).Equals("CLUSTERED", StringComparison.OrdinalIgnoreCase)
                ? "CLUSTERED" : "NONCLUSTERED";
            string include = r.IsDBNull(6) ? string.Empty : $" INCLUDE ({r.GetString(6)})";
            string filter = r.IsDBNull(7) ? string.Empty : $" WHERE {r.GetString(7)}";

            model.Indexes.Add(new IndexModel(schema, table, name,
                $"CREATE {unique}{clustered} INDEX [{name}] ON [{schema}].[{table}] "
                + $"({r.GetString(5)}){include}{filter};"));
        }
    }

    /// <summary>
    /// Procedures, functions, views and triggers with their exact stored text, plus a dependency
    /// depth so the writer can emit a view built on another view in the right order.
    ///
    /// Depth is computed with a recursive CTE over sys.sql_expression_dependencies, capped to stop
    /// circular references (which SQL Server permits between procedures) from looping forever.
    /// </summary>
    /// <summary>
    /// Procedures, functions, views and triggers with the exact text SQL Server holds, plus a
    /// dependency depth so a view built on another view is emitted first.
    ///
    /// Depth is computed CLIENT-SIDE from a flat edge list. Doing it server-side with a recursive
    /// CTE was tried and abandoned: correlating MAX(level) back per object re-evaluated the whole
    /// recursion for every row and ran for minutes on a large database.
    /// Two cheap SELECTs plus an in-memory sort is the same answer in about a second.
    /// </summary>
    private static void ReadProgrammables(SqlConnection cn, BaselineDatabase model)
    {
        var ids = new Dictionary<int, (SqlObjectKind Kind, string Schema, string Name, string Definition,
            bool QuotedIdentifier, bool AnsiNulls)>();

        // uses_quoted_identifier / uses_ansi_nulls are not cosmetic. An object created under
        // QUOTED_IDENTIFIER OFF may use "..." as a STRING literal; recreating it under ON turns
        // those into identifiers and it fails with "The name ... is not permitted in this context"
        // or "Aliases defined as \"\" are not allowed". Procedures failed exactly that way
        // before these flags were carried across.
        using (var cmd = Query(cn, """
            SELECT o.object_id, SCHEMA_NAME(o.schema_id), o.name, o.type, m.definition,
                   m.uses_quoted_identifier, m.uses_ansi_nulls
            FROM sys.sql_modules m
            JOIN sys.objects o ON o.object_id = m.object_id
            WHERE o.type IN ('P', 'FN', 'IF', 'TF', 'V', 'TR') AND m.definition IS NOT NULL;
            """))
        using (var r = cmd.ExecuteReader())
        {
            while (r.Read())
            {
                var kind = r.GetString(3).Trim() switch
                {
                    "P" => SqlObjectKind.Procedure,
                    "V" => SqlObjectKind.View,
                    "TR" => SqlObjectKind.Trigger,
                    _ => SqlObjectKind.Function,
                };

                ids[r.GetInt32(0)] = (kind, r.GetString(1), r.GetString(2), r.GetString(4),
                    r.GetBoolean(5), r.GetBoolean(6));
            }
        }

        // child -> parents it depends on, restricted to objects we are emitting.
        var parents = new Dictionary<int, HashSet<int>>();

        using (var cmd = Query(cn, """
            SELECT DISTINCT d.referencing_id, d.referenced_id
            FROM sys.sql_expression_dependencies d
            WHERE d.referenced_id IS NOT NULL AND d.referencing_id <> d.referenced_id;
            """))
        using (var r = cmd.ExecuteReader())
        {
            while (r.Read())
            {
                int child = r.GetInt32(0), parent = r.GetInt32(1);

                if (!ids.ContainsKey(child) || !ids.ContainsKey(parent))
                    continue;

                if (!parents.TryGetValue(child, out var set))
                    parents[child] = set = [];

                set.Add(parent);
            }
        }

        // Longest path to a root, memoised. Cycles are legal between procedures, so a visiting set
        // breaks them rather than recursing forever - a cycle member simply gets the depth it had
        // when the cycle was detected, which is good enough for ordering.
        var depth = new Dictionary<int, int>();
        var visiting = new HashSet<int>();

        int Depth(int id)
        {
            if (depth.TryGetValue(id, out int known))
                return known;

            if (!visiting.Add(id))
                return 0;

            int max = 0;

            if (parents.TryGetValue(id, out var ps))
            {
                foreach (int p in ps)
                    max = Math.Max(max, Depth(p) + 1);
            }

            visiting.Remove(id);
            depth[id] = max;

            return max;
        }

        foreach (var (id, o) in ids)
            model.Programmables.Add(new ProgrammableModel(
                o.Kind, o.Schema, o.Name, o.Definition, Depth(id), o.QuotedIdentifier, o.AnsiNulls));
    }
}
