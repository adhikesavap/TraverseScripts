using System.Text;

namespace TraverseScripts;

/// <summary>
/// Answers "which releases have already run?" honestly - which is not the same as "every release
/// below MAX(PatchNumber)".
///
/// The runner itself only ever reads MAX(PatchNumber). This compares what each release's own scripts
/// stamp (see ReleaseScripts.Stamps) with what the log actually holds, and separates:
///   confirmed        the release's stamp is in the log
///   unconfirmable    the release writes no TenantDB stamp (some early releases, say), so
///                    the log cannot say either way
///   stamp missing    the release writes a stamp that is NOT in the log - skipped, or the log was
///                    edited; either way worth knowing before trusting the database
///   never run        a release folder no runner section executes (e.g. a section whose goto
///                    skips it) - listed so it is not silently dropped
/// Informational only: the plan is still exactly the runner's.
/// </summary>
internal sealed class ReleaseHistory
{
    private ReleaseHistory()
    {
    }

    public string? FirstPrior { get; private init; }

    public string? LastPrior { get; private init; }

    public int PriorCount { get; private init; }

    public List<string> Confirmed { get; } = [];

    public List<string> Unconfirmable { get; } = [];

    public List<string> StampMissing { get; } = [];

    public List<string> NeverRun { get; } = [];

    public static ReleaseHistory Build(RunnerScript runner, string sqlRoot, DeploymentPlan plan, DatabaseState state)
    {
        var fullChain = runner.ChainFrom(RunnerScript.FirstLabel);

        var prior = plan.CurrentFix is null
            ? []
            : fullChain
                .TakeWhile(s => !s.Label.Equals(plan.StartLabel, StringComparison.OrdinalIgnoreCase))
                .Where(s => s.Folder is not null)
                .ToList();

        var history = new ReleaseHistory
        {
            FirstPrior = prior.FirstOrDefault()?.Release,
            LastPrior = prior.LastOrDefault()?.Release,
            PriorCount = prior.Count,
        };

        foreach (var step in prior)
        {
            string folder = Path.Combine(sqlRoot, step.Folder!);

            if (!Directory.Exists(folder))
                continue;

            var stamps = RunnerFileOrder.Files(folder, DeploymentPlanner.FilePattern)
                .SelectMany(f => ReleaseScripts.Stamps(ReleaseScripts.Read(f)))
                .ToHashSet();

            if (stamps.Count == 0)
                history.Unconfirmable.Add(step.Release);
            else if (stamps.All(state.Stamps.Contains))
                history.Confirmed.Add(step.Release);
            else
                history.StampMissing.Add($"{step.Release} (writes {string.Join("/", stamps.Order().Select(s => s.ToString("0000")))})");
        }

        var executed = fullChain
            .Where(s => s.Folder is not null)
            .Select(s => s.Folder!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        history.NeverRun.AddRange(VersionCatalog.Load(sqlRoot)
            .Where(v => v.Version > new Version(0, 0) && !executed.Contains(v.Name))
            .Where(v => RunnerFileOrder.Files(v.Path, DeploymentPlanner.FilePattern).Count > 0)
            .OrderBy(v => v.Version)
            .Select(v => v.Name));

        return history;
    }

    public IEnumerable<string> Describe()
    {
        if (PriorCount > 0)
        {
            yield return $"Already run  : {FirstPrior} .. {LastPrior} per the runner ({PriorCount} release folders before the start)";
            yield return $"               stamp present in SchemaChangeLog : {Confirmed.Count}";

            if (Unconfirmable.Count > 0)
                yield return $"               write no stamp, cannot confirm  : {string.Join(", ", Unconfirmable)}";

            if (StampMissing.Count > 0)
                yield return $"               STAMP ABSENT from the log       : {string.Join(", ", StampMissing)}";
        }

        if (NeverRun.Count > 0)
            yield return $"Never run    : {string.Join(", ", NeverRun)} - folder has TenantDB scripts, no runner section executes it";
    }
}

/// <summary>
/// The deployment log: every sqlcmd output line, every decision, timestamps. Written beside the
/// other generated output (Output/, which .gitignore excludes).
///
/// It records script OUTPUT verbatim, and a release script can SELECT rows. Keep it local; do not
/// attach it to tickets or commit it. It never contains the password - that only ever lives in the
/// sqlcmd child's environment.
/// </summary>
internal sealed class DeployLog : IDisposable
{
    private readonly StreamWriter _writer;

    private DeployLog(string path)
    {
        Path = path;
        _writer = new StreamWriter(path, append: false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
        {
            AutoFlush = true,
        };
    }

    public string Path { get; }

    public static DeployLog Open(string outputRoot, string database)
    {
        string dir = System.IO.Path.Combine(outputRoot, $"Deploy_{database}_{DateTime.Now:yyyy-MM-dd_HHmmss}");
        Directory.CreateDirectory(dir);
        return new DeployLog(System.IO.Path.Combine(dir, "deploy.log"));
    }

    public void Header(DeployRequest request, SqlLogin login, ServerIdentity identity, DeploymentPlan plan, DatabaseState state)
    {
        _writer.WriteLine("TenantDB deployment log - TraverseScripts --deploy-tenant-db");
        _writer.WriteLine("Contains sqlcmd output verbatim, which can include rows a script SELECTs. Keep it local.");
        _writer.WriteLine($"Started      : {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        _writer.WriteLine($"Server       : {request.Server} (reports {identity.ServerName}, {identity.ProductVersion})");
        _writer.WriteLine($"Database     : {request.Database}");
        _writer.WriteLine($"Login        : {login.Describe()}");
        _writer.WriteLine($"Source       : {request.SqlRoot}");
        _writer.WriteLine($"Runner       : {request.RunnerPath}");
        _writer.WriteLine($"Mode         : {(request.CreateNew ? "CREATE" : "UPDATE")}");
        _writer.WriteLine($"MAX(PatchNumber) before: {(state.MaxPatchNumber is { } n ? n.ToString("0000") : "(none)")}");
        _writer.WriteLine($"Start        : {plan.StartLabel} - {plan.StartReason}");
        _writer.WriteLine("Plan:");

        foreach (var release in plan.Releases)
        {
            _writer.WriteLine(release.RunsScripts
                ? $"  {release.Release}: {string.Join(", ", release.Files.Select(f => f.Name))}"
                : $"  {release.Release}: no scripts");
        }

        _writer.WriteLine();
    }

    public void Note(string text) => _writer.WriteLine($"[{DateTime.Now:HH:mm:ss}] {text}");

    public void Output(string line, bool isError) => _writer.WriteLine((isError ? "  ! " : "  | ") + line);

    public void Dispose() => _writer.Dispose();
}
