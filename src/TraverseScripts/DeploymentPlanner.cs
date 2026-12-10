namespace TraverseScripts;

/// <summary>One release script in run order.</summary>
internal sealed record PlannedFile(string Name, string FullPath, long Bytes);

/// <summary>
/// One runner section on the plan. <paramref name="FolderPath"/> is null for a section that runs
/// nothing - still listed, so no release is ever skipped silently.
/// </summary>
internal sealed record PlannedRelease(RunnerStep Step, string? FolderPath, IReadOnlyList<PlannedFile> Files)
{
    public string Release => Step.Release;

    public bool RunsScripts => Files.Count > 0;
}

/// <summary>What will run, from where, and why it starts there.</summary>
/// <param name="CurrentFix">MAX(PatchNumber) now, or null for a new database.</param>
/// <param name="StartLabel">The runner section the plan starts at.</param>
/// <param name="StartReason">Why - quoted from the runner's own logic.</param>
/// <param name="Releases">Every section from the start to the runner's "goto end", in order.</param>
internal sealed record DeploymentPlan(
    int? CurrentFix,
    string StartLabel,
    string StartReason,
    IReadOnlyList<PlannedRelease> Releases)
{
    public IEnumerable<PlannedFile> Files => Releases.SelectMany(r => r.Files);

    /// <summary>The last release that runs scripts - what the database should be at afterwards.</summary>
    public PlannedRelease? Target => Releases.LastOrDefault(r => r.RunsScripts);
}

internal sealed class DeploymentPlanException(string message) : Exception(message);

/// <summary>
/// Turns (RunUpdates.bat, the release tree, the database's current PatchNumber) into the exact
/// list of scripts the bat would run, in the order it would run them.
///
/// Nothing is invented here. The start comes from the bat's jump table, the sequence from its
/// section chain, the files from "dir TenantDB_*.sql /b /o:-n". Where the bat's behaviour cannot
/// be reproduced, the planner refuses instead of guessing.
/// </summary>
internal static class DeploymentPlanner
{
    /// <summary>The runner's TenantDB glob: "set FILENAME=TenantDB_*" then "dir %FILENAME%.sql".</summary>
    public const string FilePattern = "TenantDB_*.sql";

    /// <param name="currentFix">MAX(PatchNumber); ignored when <paramref name="fromEmpty"/>.</param>
    /// <param name="fromEmpty">Build a new database from the runner's first section.</param>
    public static DeploymentPlan Plan(RunnerScript runner, string sqlRoot, int? currentFix, bool fromEmpty)
    {
        string start;
        string reason;

        if (fromEmpty)
        {
            if (!runner.Steps.ContainsKey(RunnerScript.FirstLabel))
                throw new DeploymentPlanException($"{runner.Path} has no {RunnerScript.FirstLabel} section to build from.");

            start = RunnerScript.FirstLabel;
            reason = "new database: the runner's own chain from its first section. RunUpdates.bat "
                + "itself never starts here - its version probe fails on an empty database (exit -100), "
                + "matches no jump, and the runner exits with an error instead of building one.";
        }
        else
        {
            if (currentFix is not { } fix)
                throw new DeploymentPlanException(
                    "[Tenant_Data].[SchemaChangeLog] is empty, so the runner's version probe has nothing to "
                    + "read and RunUpdates.bat would exit without applying anything. Refusing to guess a "
                    + "starting release.");

            if (!runner.Jumps.TryGetValue(fix, out string? label))
                throw new DeploymentPlanException(
                    $"MAX(PatchNumber) is {fix}, and RunUpdates.bat has no \"if %ERRORLEVEL%=={fix}\" entry, "
                    + "so it would exit without applying anything. The runner does not know this version yet.");

            start = label;
            reason = $"RunUpdates.bat: if %ERRORLEVEL%=={fix} goto {label}"
                + (RunnerStepRelease(label) == fix
                    ? $" - re-applies v01.00.{fix:0000}, the current release (its stamp is written before it finishes)"
                    : string.Empty);
        }

        var releases = new List<PlannedRelease>();

        foreach (var step in runner.ChainFrom(start))
        {
            if (step.Folder is null)
            {
                releases.Add(new PlannedRelease(step, null, []));
                continue;
            }

            string folder = Path.Combine(sqlRoot, step.Folder);

            // The bat would "cd" into a missing folder, fail, and then run "dir" in the SQL root -
            // executing whatever TenantDB_*.sql happened to be there. Never reproduce that.
            if (!Directory.Exists(folder))
                throw new DeploymentPlanException(
                    $"{step.Label} runs release folder {step.Folder}, which does not exist under {sqlRoot}.");

            var files = RunnerFileOrder.Files(folder, FilePattern)
                .Select(f => new PlannedFile(Path.GetFileName(f), f, new FileInfo(f).Length))
                .ToList();

            releases.Add(new PlannedRelease(step, folder, files));
        }

        return new DeploymentPlan(fromEmpty ? null : currentFix, start, reason, releases);
    }

    /// <summary>install_v01000003 -> 3.</summary>
    private static int RunnerStepRelease(string label) =>
        int.TryParse(label[^4..], out int n) ? n : -1;
}
