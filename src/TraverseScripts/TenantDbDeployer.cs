using System.Text.RegularExpressions;

namespace TraverseScripts;

/// <summary>Everything a deployment run was asked to do.</summary>
/// <param name="CreateNew">Mode A: create the database (it must not exist) and build it from the
/// runner's first section. Otherwise Mode B: bring an existing database forward.</param>
internal sealed record DeployRequest(
    string Server,
    string Database,
    string SqlRoot,
    string RunnerPath,
    string OutputRoot,
    bool DryRun,
    bool AssumeYes,
    bool CreateNew);

/// <summary>The operator's console. Abstracted so the refusal and failure paths are testable.</summary>
internal interface IOperatorConsole
{
    void Line(string text = "");

    void Error(string text);

    /// <summary>False when input is redirected - a prompt could not be answered by a person.</summary>
    bool IsInteractive { get; }

    string? Prompt(string text);
}

internal sealed class SystemConsole : IOperatorConsole
{
    public void Line(string text = "") => Console.WriteLine(text);

    public void Error(string text) => Console.Error.WriteLine(text);

    public bool IsInteractive => !Console.IsInputRedirected;

    public string? Prompt(string text)
    {
        Console.Write(text);
        return Console.ReadLine();
    }
}

/// <summary>
/// Mode 4: bring ONE tenant database up to the newest release the repository's runner knows,
/// with the runner's own semantics - and stop at the first error, which the runner does not.
///
///   version  : MAX(PatchNumber) in [Tenant_Data].[SchemaChangeLog]          (as RunUpdates.bat)
///   start    : the bat's "if %ERRORLEVEL%==N goto install_..." jump table   (as RunUpdates.bat)
///   order    : the bat's section chain; within a release "dir /o:-n"        (as RunUpdates.bat)
///   execution: sqlcmd -b -v tdbName=db, one file at a time, cwd = release  (as RunUpdates.bat)
///   on error : STOP. The bat's for-loop ignores sqlcmd's exit code and carries on with the next
///              file and the next release; this does not.
///
/// The same code serves every tenant database: the name is an argument, never baked into SQL,
/// and reaches the scripts only as $(tdbName) - exactly how the release scripts already expect it.
/// </summary>
internal sealed partial class TenantDbDeployer(
    DeployRequest request,
    SqlLogin login,
    ITenantDbServer server,
    ISqlcmdExecutor sqlcmd,
    IOperatorConsole console)
{
    public const int Success = 0;

    /// <summary>Refused before anything was executed: bad arguments, wrong database, no plan.</summary>
    public const int Refused = 1;

    /// <summary>A script failed (or was interrupted). The database may be partly updated.</summary>
    public const int Failed = 2;

    /// <summary>The operator declined at the confirmation prompt. Nothing was executed.</summary>
    public const int Cancelled = 3;

    private const string Rule = "============================================================";

    // Letters, digits and underscore. Stricter than SQL Server allows, deliberately: the release
    // scripts say "USE $(tdbName)" UNBRACKETED, so a name with a space or hyphen breaks them, and a
    // plain identifier cannot smuggle anything into the sqlcmd -v argument.
    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]{0,127}$")]
    private static partial Regex PlainIdentifier();

    private static readonly HashSet<string> NotTenantDatabases = new(StringComparer.OrdinalIgnoreCase)
    {
        "master", "model", "msdb", "tempdb", "Account_Admin", "SharedDB",
    };

    private DeployLog? _log;
    private RunnerScript? _runner;

    /// <summary>Entry point from the command line: real console, real server, real sqlcmd.</summary>
    public static int Run(CliOptions options)
    {
        var console = new SystemConsole();

        if (SqlcmdExecutor.Locate() is not { } sqlcmdPath)
        {
            console.Error("REFUSED: sqlcmd.exe is not on PATH. The release scripts run through sqlcmd, exactly as");
            console.Error("RunUpdates.bat runs them; install the SQL Server command line tools. Nothing was executed.");
            return Refused;
        }

        if (!TryLogin(options, console, out var login))
            return Refused;

        var request = new DeployRequest(
            options.Server!, options.Database!, options.SqlRoot, options.RunnerPath, options.OutputRoot,
            options.DryRun, options.AssumeYes, options.CreateNew);

        // Ctrl+C reaches sqlcmd too and ends the running script; this process stays up long enough
        // to record where it stopped instead of vanishing mid-report.
        using var interrupted = new CancellationTokenSource();

        ConsoleCancelEventHandler onCancel = (_, e) =>
        {
            e.Cancel = true;
            interrupted.Cancel();
        };

        Console.CancelKeyPress += onCancel;

        try
        {
            return new TenantDbDeployer(request, login, new TenantDbServer(login), new SqlcmdExecutor(login, sqlcmdPath), console)
                .Run(interrupted.Token);
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
        }
    }

    /// <summary>Windows authentication unless --user; a SQL login's password never touches argv.</summary>
    internal static bool TryLogin(CliOptions options, IOperatorConsole console, out SqlLogin login)
    {
        if (options.User is null)
        {
            login = SqlLogin.Windows(options.Server!);
            return true;
        }

        try
        {
            login = SqlLogin.Sql(
                options.Server!,
                options.User,
                () => Environment.GetEnvironmentVariable(SqlLogin.PasswordVariable),
                () => SqlLogin.PromptHidden($"Password for {options.User}@{options.Server}: "));
            return true;
        }
        catch (InvalidOperationException ex)
        {
            console.Error($"REFUSED: {ex.Message}");
            login = null!;
            return false;
        }
    }

    public int Run(CancellationToken interrupted = default)
    {
        try
        {
            return Execute(interrupted);
        }
        catch (Exception ex) when (ex is RunnerScriptException or DeploymentPlanException)
        {
            console.Error($"REFUSED: {ex.Message}");
            console.Error("Nothing was executed.");
            return Refused;
        }
        catch (Microsoft.Data.SqlClient.SqlException ex)
        {
            console.Error($"SQL Server error: {ex.Message}");
            console.Error(_log is null ? "Nothing was executed." : $"See the log: {_log.Path}");
            return _log is null ? Refused : Failed;
        }
        finally
        {
            _log?.Dispose();
        }
    }

    private int Execute(CancellationToken interrupted)
    {
        string db = request.Database;

        if (!PlainIdentifier().IsMatch(db))
            return Refuse($"'{db}' is not a plain identifier (letters, digits, '_'). The release scripts "
                + "say USE $(tdbName) unbracketed, so such a name cannot be deployed to.");

        if (NotTenantDatabases.Contains(db))
            return Refuse($"'{db}' is not a tenant database. This mode only deploys TenantDB_*.sql scripts.");

        if (!Directory.Exists(request.SqlRoot))
            return Refuse($"SQL root not found: {request.SqlRoot}");

        if (!File.Exists(request.RunnerPath))
            return Refuse($"Runner not found: {request.RunnerPath}. The deployment order is read from it; "
                + "without it there is no authoritative order to follow.");

        var runner = _runner = RunnerScript.Load(request.RunnerPath);
        var identity = server.Identify();
        var state = server.Probe(db);

        if (request.CreateNew && state.Exists)
            return Refuse($"'{db}' already exists on {identity.ServerName}. --create only builds a database "
                + "that does not exist yet; omit --create to bring this one up to date.");

        if (!request.CreateNew)
        {
            if (!state.Exists)
                return Refuse($"'{db}' does not exist on {identity.ServerName}. To build a new tenant "
                    + "database from the release history, add --create.");

            if (!"ONLINE".Equals(state.State, StringComparison.OrdinalIgnoreCase))
                return Refuse($"'{db}' is {state.State}, not ONLINE.");

            if (state.ReadOnly)
                return Refuse($"'{db}' is read-only.");

            if (!db.Equals(state.ContextName, StringComparison.OrdinalIgnoreCase))
                return Refuse($"Connected to '{state.ContextName}' when '{db}' was asked for.");

            if (!state.HasTenantDbChangeLog)
                return Refuse($"'{db}' has no [Tenant_Data].[SchemaChangeLog], so it is not a tenant "
                    + "database (Account_Admin keeps its log in [dbo], SharedDB in [Shared]) - "
                    + "or it is an empty database, for which use --create against a new name.");
        }

        var plan = DeploymentPlanner.Plan(runner, request.SqlRoot, state.MaxPatchNumber, request.CreateNew);

        if (plan.Target is null)
            return Refuse($"Nothing to run: the runner's chain from {plan.StartLabel} contains no release scripts.");

        var foreignUse = plan.Files
            .SelectMany(f => ReleaseScripts.ForeignUseTargets(ReleaseScripts.Read(f.FullPath))
                .Select(t => $"{Path.GetFileName(Path.GetDirectoryName(f.FullPath))}\\{f.Name}: USE {t}"))
            .ToList();

        if (foreignUse.Count > 0)
            return Refuse("These scripts switch to another database with USE, which -d and $(tdbName) cannot "
                + "prevent:" + Environment.NewLine + string.Join(Environment.NewLine, foreignUse.Select(u => "    " + u)));

        var history = ReleaseHistory.Build(runner, request.SqlRoot, plan, state);

        PrintBanner(identity, state, runner, plan, history);
        PrintPlan(plan);

        if (request.DryRun)
        {
            console.Line();
            console.Line("DRY RUN - nothing was executed. The only statements issued were SELECTs against");
            console.Line("sys.databases and [Tenant_Data].[SchemaChangeLog], on a read-only connection.");
            return Success;
        }

        if (!Confirm(identity, plan))
        {
            console.Line("Cancelled. Nothing was executed.");
            return Cancelled;
        }

        _log = DeployLog.Open(request.OutputRoot, db);
        _log.Header(request, login, identity, plan, state);
        console.Line($"Log          : {_log.Path}");

        if (request.CreateNew)
        {
            console.Line();
            console.Line($"Creating database [{db}] ...");
            server.CreateDatabase(db);
            _log.Note($"CREATE DATABASE [{db}] - done.");
        }

        return Deploy(plan, interrupted);
    }

    private int Deploy(DeploymentPlan plan, CancellationToken interrupted)
    {
        var completed = new List<string>();

        foreach (var (release, index) in plan.Releases.Select((r, i) => (r, i)))
        {
            console.Line();

            if (!release.RunsScripts)
            {
                string why = release.FolderPath is null
                    ? "runner section runs no scripts" + Quote(release.Step.Messages)
                    : $"no {DeploymentPlanner.FilePattern} in {release.Step.Folder}";

                console.Line($"{release.Release}  - {why}");
                _log!.Note($"{release.Release}: {why}");
                continue;
            }

            console.Line($"Applying {release.Release} ...");
            _log!.Note($"=== Applying {release.Release} ({release.Files.Count} file(s)) ===");

            foreach (var file in release.Files)
            {
                // Ctrl+C between files: stop cleanly before the next one rather than starting it.
                if (interrupted.IsCancellationRequested)
                    return ReportFailure(plan, index, file, result: null, completed, wasInterrupted: true);

                _log.Note($"--- {release.Release}\\{file.Name} ---");

                var result = sqlcmd.Run(
                    new SqlcmdRequest(release.FolderPath!, file.Name, request.Database),
                    (line, isError) => _log.Output(line, isError));

                string status = result.Succeeded ? "SUCCESS" : interrupted.IsCancellationRequested ? "INTERRUPTED" : "FAILED";

                console.Line($"    {file.Name,-44} {status,-11} {Elapsed(result.Elapsed)}");
                _log.Note($"{release.Release}\\{file.Name}: {status} (sqlcmd exit {result.ExitCode}, {Elapsed(result.Elapsed)})");

                if (result.Succeeded)
                    continue;

                foreach (string error in result.ErrorLines.Take(25))
                    console.Error($"        {error}");

                if (result.ErrorLines.Count > 25)
                    console.Error($"        ... {result.ErrorLines.Count - 25} more line(s) in the log");

                return ReportFailure(plan, index, file, result, completed, interrupted.IsCancellationRequested);
            }

            completed.Add(release.Release);
            console.Line($"    SchemaChangeLog MAX(PatchNumber) now {FormatFix(server.Probe(request.Database).MaxPatchNumber)}");
        }

        var final = server.Probe(request.Database);

        console.Line();
        console.Line(Rule);
        console.Line("Deployment complete");
        console.Line($"Database     : {request.Database}");
        console.Line($"Final version: {FormatFix(final.MaxPatchNumber)}   (MAX(PatchNumber) in [Tenant_Data].[SchemaChangeLog])");
        console.Line($"Applied      : {string.Join(", ", completed)}");
        console.Line($"Log          : {_log!.Path}");
        console.Line("Verify with  : dotnet run -- --verify-tenant-db --server <server> --db <database>");
        console.Line(Rule);

        _log.Note($"Deployment complete. MAX(PatchNumber) = {FormatFix(final.MaxPatchNumber)}.");
        return Success;
    }

    /// <param name="result">The failed file's result, or null when interrupted before it started.</param>
    private int ReportFailure(
        DeploymentPlan plan,
        int failedIndex,
        PlannedFile file,
        SqlcmdResult? result,
        List<string> completed,
        bool wasInterrupted)
    {
        var failed = plan.Releases[failedIndex];
        var notRun = plan.Releases.Skip(failedIndex + 1).Where(r => r.RunsScripts).Select(r => r.Release).ToList();
        var ranInRelease = failed.Files.TakeWhile(f => f != file).Select(f => f.Name).ToList();

        DatabaseState? now = null;

        try
        {
            now = server.Probe(request.Database);
        }
        catch (Microsoft.Data.SqlClient.SqlException)
        {
            // Reported below as unknown; the failure itself is what matters.
        }

        console.Line();
        console.Line(Rule);
        console.Line(wasInterrupted ? "DEPLOYMENT INTERRUPTED" : "DEPLOYMENT FAILED - stopped at the first error");
        console.Line($"Database     : {request.Database}");
        console.Line(result is null
            ? $"Stopped      : before {failed.Release} \\ {file.Name}   (interrupted; that file did not start)"
            : $"Failed at    : {failed.Release} \\ {file.Name}   (sqlcmd exit {result.ExitCode})");
        console.Line($"Completed    : {(completed.Count == 0 ? "no release completed" : string.Join(", ", completed))}");

        if (ranInRelease.Count > 0)
            console.Line($"In {failed.Release}  : ran {string.Join(", ", ranInRelease)} before the failure");

        console.Line($"Not run      : rest of {failed.Release}"
            + (notRun.Count > 0 ? $", then {string.Join(", ", notRun)}" : string.Empty));
        console.Line($"Database now : MAX(PatchNumber) = {(now is null ? "unknown (probe failed)" : FormatFix(now.MaxPatchNumber))}");

        if (now?.MaxPatchNumber is { } fix && _runner!.Jumps.TryGetValue(fix, out string? label))
            console.Line($"Next run     : starts at {label}, per the runner's jump table for {fix}");

        console.Line();
        console.Line("Recovery - how the repository expects it to work:");
        console.Line("  * Nothing is rolled back. Each GO batch that completed before the error is committed;");
        console.Line("    the runner has no transaction around a file or a release, and neither does this.");
        console.Line("  * A release stamps SchemaChangeLog at the TOP of TenantDB_Data.sql, its last file. The");
        console.Line("    runner therefore re-applies the current release on every run, and the release scripts");
        console.Line("    are written to tolerate that (DROP/IF-EXISTS guards). Fix the cause, then re-run the");
        console.Line("    same command: it resumes from the stamp, re-applying at most the release that failed.");
        console.Line("  * Before re-running, read the failed file's DATA batches: re-application relies on them");
        console.Line("    being guarded. If one is not, restore the database from a backup instead.");
        console.Line($"Log          : {_log!.Path}");
        console.Line(Rule);

        _log.Note(result is null
            ? $"INTERRUPTED before {failed.Release}\\{file.Name}. Deployment stopped."
            : $"FAILED at {failed.Release}\\{file.Name}, sqlcmd exit {result.ExitCode}. Deployment stopped.");
        return Failed;
    }

    private bool Confirm(ServerIdentity identity, DeploymentPlan plan)
    {
        console.Line();
        console.Line($"This will execute {plan.Files.Count()} SQL release script(s) against:");
        console.Line($"    Server   : {request.Server}   (reports itself as {identity.ServerName})");
        console.Line($"    Database : {request.Database}");
        console.Line("TenantDB_Data*.sql scripts are one-shot migrations that change data.");

        if (request.AssumeYes)
        {
            console.Line("--yes given: proceeding without a prompt.");
            return true;
        }

        if (!console.IsInteractive)
        {
            console.Error("Input is redirected, so nobody can confirm. Pass --yes to run non-interactively.");
            return false;
        }

        // Typing the name, not "y": a reflexive "y" is exactly how the wrong database gets hit.
        string? answer = console.Prompt($"Type the database name ({request.Database}) to continue, anything else cancels: ");

        return string.Equals(answer?.Trim(), request.Database, StringComparison.Ordinal);
    }

    private void PrintBanner(
        ServerIdentity identity,
        DatabaseState state,
        RunnerScript runner,
        DeploymentPlan plan,
        ReleaseHistory history)
    {
        var target = plan.Target!;
        long bytes = plan.Files.Sum(f => f.Bytes);
        int runs = plan.Releases.Count(r => r.RunsScripts);

        console.Line();
        console.Line(Rule);
        console.Line("TenantDB Deployment" + (request.DryRun ? "  (DRY RUN)" : string.Empty));
        console.Line(Rule);
        console.Line($"Server       : {request.Server}   (connected: {identity.ServerName}, SQL Server {identity.ProductVersion})");
        console.Line($"Database     : {request.Database}");
        console.Line($"Login        : {login.Describe()}");
        console.Line($"Source       : {request.SqlRoot}");
        console.Line($"Runner       : {runner.Path}   ({runner.Steps.Count} sections, {runner.Jumps.Count} version jumps)");
        console.Line(request.CreateNew
            ? "Mode         : CREATE a new database, then build it from the runner's first section"
            : "Mode         : UPDATE an existing database from its SchemaChangeLog version");
        console.Line("Execution    : sqlcmd -b per file, runner order, STOP at the first error");
        console.Line(Rule);
        console.Line($"Current DB   : {(request.CreateNew ? "(new database - does not exist yet)" : $"v01.00.{state.MaxPatchNumber:0000}   (MAX(PatchNumber) = {FormatFix(state.MaxPatchNumber)})")}");
        console.Line($"Target       : {target.Release}   (last release the runner's chain runs"
            + TailNote(plan) + ")");
        console.Line($"Start        : {plan.StartLabel}");
        console.Line($"               {plan.StartReason}");
        console.Line($"To run       : {runs} release(s), {plan.Files.Count()} file(s), {bytes / 1024.0 / 1024.0:F1} MB");

        foreach (string line in history.Describe())
            console.Line(line);

        console.Line(Rule);
    }

    private void PrintPlan(DeploymentPlan plan)
    {
        console.Line();
        console.Line("Plan (runner order):");

        foreach (var release in plan.Releases)
        {
            if (!release.RunsScripts)
            {
                console.Line($"  {release.Release}   no scripts"
                    + (release.FolderPath is null ? Quote(release.Step.Messages) : $" - no {DeploymentPlanner.FilePattern}"));
                continue;
            }

            bool current = plan.CurrentFix is { } fix && release.Release == $"v01.00.{fix:0000}";
            console.Line($"  {release.Release}   {release.Files.Count} file(s)"
                + (current ? "   (re-applied: this is the database's current release)" : string.Empty));

            if (request.DryRun)
            {
                foreach (var file in release.Files)
                    console.Line($"      {file.Name,-44} {file.Bytes,12:N0} bytes");
            }
        }
    }

    private int Refuse(string message)
    {
        console.Error($"REFUSED: {message}");
        console.Error("Nothing was executed.");
        return Refused;
    }

    private static string TailNote(DeploymentPlan plan)
    {
        var last = plan.Releases[^1];
        return last.RunsScripts ? string.Empty : $"; then {last.Step.Label}{Quote(last.Step.Messages)}";
    }

    private static string Quote(IReadOnlyList<string> messages) =>
        messages.Count == 0 ? string.Empty : $" - \"{string.Join(" ", messages)}\"";

    private static string FormatFix(int? fix) => fix is { } n ? n.ToString("0000") : "(none)";

    private static string Elapsed(TimeSpan t) => t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"m\:ss");
}
