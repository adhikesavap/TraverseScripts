using System.Diagnostics;
using NUnit.Framework;

namespace TraverseScripts.Tests;

[TestFixture]
public class RunnerScriptTests
{
    [Test]
    [Category("Sample")]
    public void SampleRunner_JumpTableAndChain_AreReadAsWritten()
    {
        string? root = SampleTree.Root;

        if (root is null)
            Assert.Ignore("samples/releases not found next to the test binaries.");

        var runner = RunnerScript.Load(Path.Combine(root, "RunUpdates.bat"));

        Assert.Multiple(() =>
        {
            // Older range: the next release. Newer range: re-apply the current one.
            Assert.That(runner.Jumps[0], Is.EqualTo("install_v01000001"));
            Assert.That(runner.Jumps[1], Is.EqualTo("install_v01000002"));
            Assert.That(runner.Jumps[2], Is.EqualTo("install_v01000002"));
            Assert.That(runner.Jumps[3], Is.EqualTo("install_v01000003"));

            // An empty database's probe exits -100: no entry, so the bat exits.
            Assert.That(runner.Jumps.ContainsKey(-100), Is.False);
        });

        var chain = runner.ChainFrom("install_v01000000");

        Assert.That(chain.Select(s => s.Release), Is.EqualTo(new[]
        {
            "v01.00.0000", "v01.00.0001", "v01.00.0002", "v01.00.0003", "v01.00.0004",
        }));
        Assert.That(chain[^1].Folder, Is.Null, "0004 is 'not yet ready' and runs nothing");
        Assert.That(chain[^1].Messages, Has.Some.Contains("not yet ready"));
    }

    [Test]
    public void SectionThatDoesNotRunTheStandardLoop_IsRefused()
    {
        string[] bat =
        [
            "if %ERRORLEVEL%==1 goto install_v01000002",
            ":install_v01000002",
            "cd .\\v01.00.0002",
            "sqlcmd -E -S %SERVERNAME% -i SomethingElse.sql",
            "goto end",
        ];

        Assert.That(() => RunnerScript.Parse("test.bat", bat),
            Throws.TypeOf<RunnerScriptException>().With.Message.Contains("does not run the standard"));
    }

    [Test]
    public void ChainThatLoops_IsRefused()
    {
        string[] bat =
        [
            "if %ERRORLEVEL%==1 goto install_v01000001",
            ":install_v01000001",
            "goto install_v01000002",
            ":install_v01000002",
            "goto install_v01000001",
        ];

        var runner = RunnerScript.Parse("test.bat", bat);

        Assert.That(() => runner.ChainFrom("install_v01000001"),
            Throws.TypeOf<RunnerScriptException>().With.Message.Contains("loops"));
    }
}

[TestFixture]
public class RunnerFileOrderTests
{
    [Test]
    public void MatchesDirSlashOMinusN_UnderscoreSortsBeforeLetters()
    {
        string[] names =
        [
            "TenantDB_Data.sql", "TenantDB_Table_Types.sql", "TenantDB_Procs_Extra.sql",
            "TenantDB_Tables.sql", "TenantDb_Procs_Update.sql", "TenantDB_Tables_Extra.sql",
            "TenantDB_Procs.sql", "TenantDB_Procs_Extra2.sql", "TenantDB_Data_Seed.sql",
        ];

        var ordered = names.Order(RunnerFileOrder.Descending).ToList();

        // Captured from "dir /b /o:-n" semantics: Tables BEFORE Table_Types,
        // feature suffixes before the base file, Tables -> Procs -> Data.
        Assert.That(ordered, Is.EqualTo(new[]
        {
            "TenantDB_Tables_Extra.sql", "TenantDB_Tables.sql", "TenantDB_Table_Types.sql",
            "TenantDb_Procs_Update.sql", "TenantDB_Procs_Extra2.sql", "TenantDB_Procs_Extra.sql",
            "TenantDB_Procs.sql", "TenantDB_Data_Seed.sql", "TenantDB_Data.sql",
        }));
    }

    [Test]
    [Category("Sample")]
    public void EverySampleReleaseFolder_MatchesTheOrderDirPrints()
    {
        string? root = SampleTree.Root;

        if (!OperatingSystem.IsWindows() || root is null)
            Assert.Ignore("Needs Windows cmd.exe and the samples/releases tree.");

        var mismatches = new List<string>();
        int folders = 0;

        foreach (string folder in Directory.GetDirectories(root, "v01.00.*"))
        {
            folders++;
            var dir = Dir(folder, DeploymentPlanner.FilePattern);
            var ours = RunnerFileOrder.Files(folder, DeploymentPlanner.FilePattern).Select(Path.GetFileName).ToList();

            if (!dir.SequenceEqual(ours, StringComparer.OrdinalIgnoreCase))
                mismatches.Add($"{Path.GetFileName(folder)}: dir=[{string.Join(", ", dir)}] ours=[{string.Join(", ", ours)}]");
        }

        Assert.That(folders, Is.GreaterThan(3));
        Assert.That(mismatches, Is.Empty);
    }

    private static List<string> Dir(string folder, string pattern)
    {
        var start = new ProcessStartInfo("cmd.exe", $"/c dir {pattern} /b /o:-n")
        {
            WorkingDirectory = folder,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };

        using var process = Process.Start(start)!;
        var lines = process.StandardOutput.ReadToEnd()
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
        process.WaitForExit();
        return lines;
    }
}

[TestFixture]
public class DeploymentPlannerTests
{
    private TempSqlRoot _root = null!;

    [SetUp]
    public void SetUp()
    {
        _root = new TempSqlRoot();

        foreach (int r in new[] { 0, 1, 2, 3 })
            _root.Release(r);

        // Runner shape: 0 -> next release; 2 and 3 -> re-apply themselves. 4 is "not yet ready".
        _root.Runner(
            [(0, "v01.00.0000"), (1, "v01.00.0001"), (2, "v01.00.0002"), (3, "v01.00.0003"), (4, null)],
            new Dictionary<int, int> { [0] = 1, [1] = 2, [2] = 2, [3] = 3, [4] = 4 });
    }

    [TearDown]
    public void TearDown() => _root.Dispose();

    private DeploymentPlan Plan(int? current, bool fromEmpty = false) =>
        DeploymentPlanner.Plan(RunnerScript.Load(_root.RunnerPath), _root.Root, current, fromEmpty);

    [Test]
    public void ExistingDatabase_StartsWhereTheJumpTableSays_AndSkipsEarlierReleases()
    {
        var plan = Plan(current: 2);

        Assert.That(plan.StartLabel, Is.EqualTo("install_v01000002"));
        Assert.That(plan.Releases.Select(r => r.Release), Is.EqualTo(new[] { "v01.00.0002", "v01.00.0003", "v01.00.0004" }));

        // Data migrations of releases already applied are never on the plan.
        Assert.That(plan.Files.Select(f => f.FullPath), Has.None.Contains("v01.00.0000").And.None.Contains("v01.00.0001"));
        Assert.That(plan.Target!.Release, Is.EqualTo("v01.00.0003"));
    }

    [Test]
    public void FilesWithinARelease_RunInRunnerOrder_TablesProcsData()
    {
        var files = Plan(current: 3).Releases[0].Files.Select(f => f.Name);

        Assert.That(files, Is.EqualTo(new[] { "TenantDB_Tables.sql", "TenantDB_Procs.sql", "TenantDB_Data.sql" }));
    }

    [Test]
    public void SectionThatRunsNothing_IsListed_NotSkipped()
    {
        var last = Plan(current: 3).Releases[^1];

        Assert.That(last.Release, Is.EqualTo("v01.00.0004"));
        Assert.That(last.RunsScripts, Is.False);
        Assert.That(last.Step.Messages, Has.Some.Contains("not yet ready"));
    }

    [Test]
    public void PatchNumberTheRunnerDoesNotKnow_IsRefused()
    {
        Assert.That(() => Plan(current: 99),
            Throws.TypeOf<DeploymentPlanException>().With.Message.Contains("no \"if %ERRORLEVEL%==99\""));
    }

    [Test]
    public void EmptySchemaChangeLog_IsRefused_NotGuessed()
    {
        Assert.That(() => Plan(current: null), Throws.TypeOf<DeploymentPlanException>().With.Message.Contains("empty"));
    }

    [Test]
    public void FromEmpty_StartsAtTheRunnersFirstSection()
    {
        var plan = Plan(current: null, fromEmpty: true);

        Assert.That(plan.StartLabel, Is.EqualTo(RunnerScript.FirstLabel));
        Assert.That(plan.Releases.First().Release, Is.EqualTo("v01.00.0000"));
        Assert.That(plan.Releases.Count(r => r.RunsScripts), Is.EqualTo(4));
    }

    [Test]
    public void ReleaseFolderTheRunnerNamesButIsMissing_IsRefused()
    {
        Directory.Delete(Path.Combine(_root.Root, "v01.00.0003"), recursive: true);

        Assert.That(() => Plan(current: 2),
            Throws.TypeOf<DeploymentPlanException>().With.Message.Contains("does not exist"));
    }
}
