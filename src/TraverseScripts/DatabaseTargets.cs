namespace TraverseScripts;

/// <summary>
/// The three databases the release tree targets, and how each one's scripts are recognised: which
/// file globs hold procedures, which hold schema, what the scripts call the database, and the
/// glob the deployment runner uses. Extracted from Program.cs so the tests can use the same table.
/// </summary>
internal static class DatabaseTargets
{
    public static DatabaseTarget[] Default { get; } =
    [
        new("TenantDB",
            ProcPatterns: ["TenantDB_Procs*.sql", "TenantDB_Data*.sql"],
            SchemaPatterns: ["TenantDB_Tables*.sql", "TenantDB_Table_Types*.sql"],
            DatabaseAliases: ["TenantDB"],
            RunHint: "run against the target Tenant database (USE <TenantDB>)")
        {
            SweepPattern = "TenantDB_*.sql",
            // Replayed TenantDB batches reference $(tdbName) directly, so it must stay defined
            // even though the sweep's own USE goes through the uniform $(dbName).
            AlsoDefines = "tdbName",
        },

        new("AccountAdmin",
            ProcPatterns: ["Account_Admin_Procs*.sql", "Account_Admin_Data*.sql"],
            SchemaPatterns: ["Account_Admin_Tables*.sql"],
            DatabaseAliases: ["Account_Admin", "AccountAdmin"],
            RunHint: "run against the account administration database (USE Account_Admin)")
        {
            SweepPattern = "Account_Admin_*.sql",
        },

        new("SharedDB",
            ProcPatterns: ["SharedDB_Procs*.sql", "SharedDB_Data*.sql"],
            SchemaPatterns: ["SharedDB_Tables*.sql"],
            DatabaseAliases: ["SharedDB"],
            RunHint: "run against the shared database (USE SharedDB)")
        {
            SweepPattern = "SharedDB_*.sql",
        },
    ];
}
