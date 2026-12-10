using System.Text.RegularExpressions;

namespace TraverseScripts;

internal sealed class CliOptions
{
    public string SqlRoot { get; private init; } = "./releases";
    public string OutputRoot { get; private init; } = string.Empty;
    public string ModulesDirectory { get; private init; } = string.Empty;
    public List<string> Modules { get; } = [];
    public bool ExtractDependencies { get; private init; } = true;
    public bool ShowHelp { get; private init; }

    /// <summary>
    /// Sweep mode: ignore the module lists and extract every object in every release, per
    /// database. Produces the "latest runnable scripts" bundle rather than a module extract.
    /// </summary>
    public bool SweepMode { get; private init; }

    /// <summary>True when parsing failed, so the caller exits non-zero after printing usage.</summary>
    public bool ArgumentError { get; private init; }

    /// <summary>
    /// Baseline mode: read the desired state from a live database's catalogs and emit idempotent
    /// scripts that bring any other database to it. The only mode that connects to a server, and
    /// it does so read-only.
    /// </summary>
    public bool BaselineMode { get; private init; }

    public string BaselineServer { get; private init; } = string.Empty;

    /// <summary>Bundle folder -> database name, e.g. TenantDB=AcmeTenant.</summary>
    public Dictionary<string, string> BaselineMap { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Emit 05_ServerOnly.sql for objects no release script defines.</summary>
    public bool IncludeServerOnly { get; private init; } = true;

    /// <summary>
    /// Refuse to generate unless the source reports this SchemaChangeLog version. Turns "remember
    /// to apply the latest release first" into something the tool enforces, so a stale baseline
    /// cannot be silently baked into an artifact every future joiner inherits.
    /// </summary>
    public string? RequireVersion { get; private init; }

    /// <summary>
    /// Deploy mode: bring one tenant database up to the newest release, with RunUpdates.bat's
    /// order and start point, stopping at the first error. Executes SQL - see TenantDbDeployer.
    /// </summary>
    public bool DeployTenantDb { get; private init; }

    /// <summary>Verify mode: compare a live tenant database with a sweep bundle. Read-only.</summary>
    public bool VerifyTenantDb { get; private init; }

    /// <summary>--server for deploy/verify. No default: naming no server is an error, not production.</summary>
    public string? Server { get; private init; }

    /// <summary>--db for deploy/verify. No default, for the same reason.</summary>
    public string? Database { get; private init; }

    /// <summary>SQL login; null means Windows authentication, as RunUpdates.bat uses.</summary>
    public string? User { get; private init; }

    public bool DryRun { get; private init; }

    public bool AssumeYes { get; private init; }

    public bool CreateNew { get; private init; }

    /// <summary>The runner the deployment order is read from. Default: &lt;root&gt;\RunUpdates.bat.</summary>
    public string RunnerPath { get; private init; } = string.Empty;

    /// <summary>The sweep bundle verify compares against. Default: the newest Output\Latest_*.</summary>
    public string? Bundle { get; private init; }

    public static CliOptions Parse(string[] args)
    {
        string sqlRoot = "./releases";
        string? outputRoot = null;
        string? modulesDir = null;
        bool deps = true;
        bool help = false;
        bool sweep = false;
        bool error = false;
        bool baseline = false;
        string baselineServer = string.Empty;
        var baselineMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        bool includeServerOnly = true;
        string? requireVersion = null;
        var modules = new List<string>();
        bool deploy = false;
        bool verify = false;
        string? server = null;
        string? database = null;
        string? user = null;
        bool dryRun = false;
        bool yes = false;
        bool create = false;
        string? runner = null;
        string? bundle = null;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];

            try
            {
                switch (arg.ToLowerInvariant())
                {
                    case "-h" or "--help":
                        help = true;
                        break;

                    case "--no-deps":
                        deps = false;
                        break;

                    case "--sweep":
                        sweep = true;
                        break;

                    case "--baseline":
                        baseline = true;
                        break;

                    case "--baseline-server":
                        baselineServer = Next(args, ref i, arg);
                        break;

                    case "--baseline-map":
                        // "TenantDB=AcmeTenant,AccountAdmin=Account_Admin"
                        foreach (string pair in Next(args, ref i, arg)
                            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        {
                            string[] kv = pair.Split('=', 2);

                            if (kv.Length == 2)
                                baselineMap[kv[0].Trim()] = kv[1].Trim();
                        }

                        break;

                    case "--no-server-only":
                        includeServerOnly = false;
                        break;

                    case "--require-version":
                        requireVersion = Next(args, ref i, arg);
                        break;

                    case "--root":
                        sqlRoot = Next(args, ref i, arg);
                        break;

                    case "--out":
                        outputRoot = Next(args, ref i, arg);
                        break;

                    case "--modules-dir":
                        modulesDir = Next(args, ref i, arg);
                        break;

                    case "--module":
                        // Accepts "Orders" or "Orders,Billing".
                        modules.AddRange(Next(args, ref i, arg)
                            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                        break;

                    case "--deploy-tenant-db":
                        deploy = true;
                        break;

                    case "--verify-tenant-db":
                        verify = true;
                        break;

                    case "--server":
                        server = Next(args, ref i, arg);
                        break;

                    case "--db":
                        database = Next(args, ref i, arg);
                        break;

                    case "--user":
                        user = Next(args, ref i, arg);
                        break;

                    case "--dry-run":
                        dryRun = true;
                        break;

                    case "--yes":
                        yes = true;
                        break;

                    case "--create":
                        create = true;
                        break;

                    case "--runner":
                        runner = Next(args, ref i, arg);
                        break;

                    case "--bundle":
                        bundle = Next(args, ref i, arg);
                        break;

                    default:
                        Console.Error.WriteLine($"Unknown argument: {arg}");
                        help = true;
                        error = true;
                        break;
                }
            }
            catch (ArgumentException ex)
            {
                // A flag given without a value. A sweep is a long run to lose to a stack trace.
                Console.Error.WriteLine(ex.Message);
                help = true;
                error = true;
            }
        }

        foreach (string problem in DatabaseModeProblems(sweep, baseline, deploy, verify, server, database,
                     user, dryRun, yes, create, runner, bundle))
        {
            Console.Error.WriteLine(problem);
            help = true;
            error = true;
        }

        var options = new CliOptions
        {
            SqlRoot = sqlRoot,
            OutputRoot = outputRoot ?? Path.Combine(BaseDirectory(), "Output"),
            ModulesDirectory = modulesDir ?? Path.Combine(BaseDirectory(), "Modules"),
            ExtractDependencies = deps,
            ShowHelp = help,
            SweepMode = sweep,
            ArgumentError = error,
            BaselineMode = baseline,
            BaselineServer = baselineServer,
            IncludeServerOnly = includeServerOnly,
            RequireVersion = requireVersion,
            DeployTenantDb = deploy,
            VerifyTenantDb = verify,
            Server = server,
            Database = database,
            User = user,
            DryRun = dryRun,
            AssumeYes = yes,
            CreateNew = create,
            RunnerPath = runner ?? Path.Combine(sqlRoot, "RunUpdates.bat"),
            Bundle = bundle,
        };

        foreach (var (k, v) in baselineMap)
            options.BaselineMap[k] = v;

        options.Modules.AddRange(modules);
        return options;
    }

    /// <summary>
    /// Prefer the working directory when it looks like the project folder (dotnet run), so
    /// Output/ and Modules/ sit beside the source rather than under bin/Debug/net8.0.
    /// </summary>
    private static string BaseDirectory()
    {
        string cwd = Directory.GetCurrentDirectory();

        return Directory.GetFiles(cwd, "*.csproj").Length > 0
            ? cwd
            : AppContext.BaseDirectory;
    }

    /// <summary>
    /// Flag combinations that are refused outright. The point is that a database-touching run is
    /// only ever the one explicitly asked for: "--db X" on its own must not quietly fall through to
    /// module mode, and deploy must never pick a server or database by default.
    /// </summary>
    private static IEnumerable<string> DatabaseModeProblems(
        bool sweep, bool baseline, bool deploy, bool verify,
        string? server, string? database, string? user,
        bool dryRun, bool yes, bool create, string? runner, string? bundle)
    {
        if (new[] { sweep, baseline, deploy, verify }.Count(m => m) > 1)
            yield return "Choose one of --sweep, --baseline, --deploy-tenant-db, --verify-tenant-db.";

        if (deploy || verify)
        {
            if (string.IsNullOrWhiteSpace(server))
                yield return "--server is required. There is no default server.";

            if (string.IsNullOrWhiteSpace(database))
                yield return "--db is required. There is no default database.";
        }
        else if (server is not null || database is not null || user is not null)
        {
            yield return "--server, --db and --user only apply to --deploy-tenant-db and --verify-tenant-db.";
        }

        if (!deploy && (dryRun || yes || create || runner is not null))
            yield return "--dry-run, --yes, --create and --runner only apply to --deploy-tenant-db.";

        if (!verify && bundle is not null)
            yield return "--bundle only applies to --verify-tenant-db.";
    }

    private static string Next(string[] args, ref int i, string flag)
    {
        if (i + 1 >= args.Length)
            throw new ArgumentException($"{flag} requires a value.");

        return args[++i];
    }

    public static void PrintUsage()
    {
        Console.WriteLine("""
            TraverseScripts - extract, replay and deploy SQL from a versioned release tree.

            Usage:
              dotnet run -- [options]

            Mode 1 - module-scoped (default): extract the procedures you name.
              --module <names>     Comma-separated module names (default: every list found)
              --modules-dir <path> Module list folder          (default: ./Modules)
              --no-deps            Procedures only; skip dependency + schema passes

            Mode 2 - full sweep: every object in every release, per database.
              --sweep              Ignore module lists; build the latest runnable bundle

            Mode 3 - baseline from live catalogs (read-only): see README.
              --baseline --baseline-server <name> [--baseline-map TenantDB=<db>]

            Mode 4 - deploy one tenant database (EXECUTES SQL):
              --deploy-tenant-db Bring --db up to the newest release, in RunUpdates.bat's
                                   order and from its start point; stop at the first error
              --server <name>      SQL Server instance                     (required)
              --db <name>          Tenant database                       (required)
              --user <login>       SQL login; password from SQLCMDPASSWORD or a hidden prompt.
                                   Omit for Windows authentication, as RunUpdates.bat uses
              --dry-run            Print version, plan and files; execute nothing
              --yes                Skip the type-the-database-name confirmation (CI)
              --create             Create --db (must not exist) and build it from v01.00.0000
              --runner <path>      Runner to read the order from (default: <root>\RunUpdates.bat)

            Mode 5 - verify one tenant database against a sweep bundle (read-only):
              --verify-tenant-db --server <name> --db <name> [--user <login>]
              --bundle <path>      Sweep bundle to compare with (default: newest Output\Latest_*)

            Common:
              --root <path>        SQL release root            (default: ./releases)
              --out <path>         Output root                 (default: ./Output)
              -h, --help           Show this help

            Module lists are <Name>.txt files, one procedure name per line, # for comments.
            A name may be bare (GetX) or schema-qualified (Reports.GetX, [Reports].[GetX]).
            Names the release scripts do not define are then looked for in every other .sql
            file under the SQL root and written to <Module>_Supplemental_Procs.sql.

            Sweep mode writes Output/Latest_<timestamp>/<Database>/ with numbered files in
            run order, plus _RunAll.sql and a manifest whose coverage table must balance.
            Procedures outside the release scripts go to Supplemental/, reference only.

            Examples:
              dotnet run -- --module Orders
              dotnet run -- --module Orders,Billing --no-deps
              dotnet run -- --sweep
              dotnet run -- --deploy-tenant-db --server localhost --db AcmeTenant --dry-run
              dotnet run -- --deploy-tenant-db --server localhost --db AcmeTenant
              dotnet run -- --verify-tenant-db --server localhost --db AcmeTenant
            """);
    }
}

internal sealed record ModuleList(string Name, IReadOnlyList<string> ProcedureNames)
{
    /// <summary>
    /// Loads <Name>.txt files. When <paramref name="requested"/> is empty every list in the
    /// folder is used, so a bare run refreshes all modules at once.
    /// </summary>
    public static List<ModuleList> Discover(string modulesDirectory, IReadOnlyList<string> requested)
    {
        if (!Directory.Exists(modulesDirectory))
            return [];

        var modules = new List<ModuleList>();

        foreach (var file in Directory.GetFiles(modulesDirectory, "*.txt").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            string name = Path.GetFileNameWithoutExtension(file);

            if (requested.Count > 0 && !requested.Contains(name, StringComparer.OrdinalIgnoreCase))
                continue;

            // A HashSet dedups repeated names, so pasted-together lists cost nothing.
            var names = new HashSet<string>(
                File.ReadAllLines(file)
                    .Select(l => l.Trim())
                    .Where(l => l.Length > 0 && !l.StartsWith('#')),
                StringComparer.OrdinalIgnoreCase);

            if (names.Count > 0)
                modules.Add(new ModuleList(name, [.. names]));
        }

        return modules;
    }
}

/// <summary>
/// One line of a module list. The bare name the lists were designed for still works, and a
/// schema-qualified one - "Reports.GetOrderSummary" or "[Reports].[...]", the form
/// names take at the DTO call sites they are copied from - now works too.
///
/// The bug this fixes: names written as Schema.Name all came back "not found" although the
/// release scripts defined them, because each line was compared as literal text against the bare
/// name of every definition, so a qualified line could never match anything.
///
/// A given schema is honoured: the definition must be in that schema. A line that does not parse
/// as schema.name is kept whole - GetSummary.2 is a procedure whose NAME contains a
/// dot - and the literal line still matches a bare name exactly as before, so nothing that matched
/// previously stops matching.
/// </summary>
internal sealed partial record ProcedureRequest(string Text, string? Schema, string Name)
{
    public static ProcedureRequest Parse(string line)
    {
        var m = QualifiedName().Match(line);

        if (!m.Success)
            return new(line, null, line);

        return new(line, m.Groups["schema"].Success ? m.Groups["schema"].Value : null, m.Groups["name"].Value);
    }

    public bool Matches(SqlObjectRef definition) =>
        definition.Name.Equals(Text, StringComparison.OrdinalIgnoreCase)
        || (definition.Name.Equals(Name, StringComparison.OrdinalIgnoreCase)
            && (Schema is null || definition.Schema.Equals(Schema, StringComparison.OrdinalIgnoreCase)));

    // Each part bracketed (anything but ']') or a plain identifier. An unbracketed part must start
    // with a letter or underscore, which is what keeps "GetSummary.2" from parsing as
    // schema "GetSummary", name "2".
    [GeneratedRegex(@"^(?:(?:\[(?<schema>[^\]]+)\]|(?<schema>[A-Za-z_]\w*))\s*\.\s*)?(?:\[(?<name>[^\]]+)\]|(?<name>[A-Za-z_]\w*))$")]
    private static partial Regex QualifiedName();
}
