using NUnit.Framework;

namespace TraverseScripts.Tests;

/// <summary>
/// The deployment orchestration, against a fake server and a fake sqlcmd. Nothing here touches a
/// real database; the fakes record what WOULD have run.
/// </summary>
[TestFixture]
public class TenantDbDeployerTests
{
    private const string Db = "Tenant001";

    private TempSqlRoot _root = null!;
    private FakeServer _server = null!;
    private FakeSqlcmd _sqlcmd = null!;
    private FakeConsole _console = null!;

    [SetUp]
    public void SetUp()
    {
        _root = new TempSqlRoot();

        foreach (int r in new[] { 0, 1, 2, 3, 4 })
            _root.Release(r);

        _root.Runner(
            [(0, "v01.00.0000"), (1, "v01.00.0001"), (2, "v01.00.0002"), (3, "v01.00.0003"), (4, "v01.00.0004"), (5, null)],
            new Dictionary<int, int> { [0] = 1, [1] = 2, [2] = 2, [3] = 3, [4] = 4, [5] = 5 });

        _server = new FakeServer { State = FakeServer.TenantDb(Db, 2) };
        _sqlcmd = new FakeSqlcmd();
        _console = new FakeConsole { Answer = Db };

        // A release's Data script stamps it - that is how the fake database moves forward.
        _sqlcmd.OnSuccess = r =>
        {
            if (r.File == "TenantDB_Data.sql")
                _server.Stamp(int.Parse(Path.GetFileName(r.WorkingDirectory)[^4..]));
        };
    }

    [TearDown]
    public void TearDown() => _root.Dispose();

    private int Deploy(string db = Db, bool dryRun = false, bool yes = false, bool create = false,
        CancellationToken interrupted = default)
    {
        var request = new DeployRequest("TESTSERVER", db, _root.Root, _root.RunnerPath,
            Path.Combine(_root.Root, "Output"), dryRun, yes, create);

        return new TenantDbDeployer(request, SqlLogin.Windows("TESTSERVER"), _server, _sqlcmd, _console).Run(interrupted);
    }

    [Test]
    public void InterruptedBetweenFiles_StopsBeforeTheNextFile_AndSaysSo()
    {
        using var ctrlC = new CancellationTokenSource();
        _sqlcmd.OnSuccess = _ => ctrlC.Cancel();

        int exit = Deploy(interrupted: ctrlC.Token);

        Assert.That(exit, Is.EqualTo(TenantDbDeployer.Failed));
        Assert.That(_sqlcmd.Calls, Has.Count.EqualTo(1));
        Assert.That(_console.All, Does.Contain("DEPLOYMENT INTERRUPTED")
            .And.Contain("before v01.00.0002 \\ TenantDB_Procs.sql"));
    }

    [Test]
    public void ExistingDatabase_AppliesOnlyMissingReleases_InRunnerOrder_ToThatDatabase()
    {
        int exit = Deploy();

        Assert.That(exit, Is.EqualTo(TenantDbDeployer.Success), _console.All);
        Assert.That(_sqlcmd.Calls.Select(c => $"{Path.GetFileName(c.WorkingDirectory)}/{c.File}"), Is.EqualTo(new[]
        {
            // Re-applies 2 (the jump table maps 2 -> 2), then 3 and 4. Never 0 or 1.
            "v01.00.0002/TenantDB_Tables.sql", "v01.00.0002/TenantDB_Procs.sql", "v01.00.0002/TenantDB_Data.sql",
            "v01.00.0003/TenantDB_Tables.sql", "v01.00.0003/TenantDB_Procs.sql", "v01.00.0003/TenantDB_Data.sql",
            "v01.00.0004/TenantDB_Tables.sql", "v01.00.0004/TenantDB_Procs.sql", "v01.00.0004/TenantDB_Data.sql",
        }));
        Assert.That(_sqlcmd.Calls.Select(c => c.Database), Is.All.EqualTo(Db));
        Assert.That(_server.State.MaxPatchNumber, Is.EqualTo(4));
        Assert.That(_console.All, Does.Contain("Deployment complete").And.Contain("Final version: 0004"));
    }

    [Test]
    public void FailedScript_StopsImmediately_AndReportsWhereAndHowToResume()
    {
        _sqlcmd.Fails = r => r.WorkingDirectory.EndsWith("v01.00.0003") && r.File == "TenantDB_Procs.sql";

        int exit = Deploy();

        Assert.That(exit, Is.EqualTo(TenantDbDeployer.Failed));

        // Nothing after the failing file ran - not the rest of 3, not 4.
        Assert.That(_sqlcmd.Calls[^1].File, Is.EqualTo("TenantDB_Procs.sql"));
        Assert.That(_sqlcmd.Calls.Any(c => c.WorkingDirectory.EndsWith("v01.00.0004")), Is.False);

        Assert.That(_console.All, Does.Contain("DEPLOYMENT FAILED")
            .And.Contain("Failed at    : v01.00.0003 \\ TenantDB_Procs.sql")
            .And.Contain("Completed    : v01.00.0002")
            .And.Contain("Not run      : rest of v01.00.0003, then v01.00.0004")
            .And.Contain("There is already an object named 'X'")
            .And.Contain("Next run     : starts at install_v01000002"));

        string log = Directory.GetFiles(Path.Combine(_root.Root, "Output"), "deploy.log", SearchOption.AllDirectories).Single();
        Assert.That(File.ReadAllText(log), Does.Contain("FAILED at v01.00.0003\\TenantDB_Procs.sql"));
    }

    [Test]
    public void ResumeAfterFailure_DoesNotRerunReleasesTheLogAlreadyRecords()
    {
        _sqlcmd.Fails = r => r.WorkingDirectory.EndsWith("v01.00.0004") && r.File == "TenantDB_Tables.sql";
        Deploy();

        // Operator fixes the cause and re-runs.
        _sqlcmd.Calls.Clear();
        _sqlcmd.Fails = _ => false;
        int exit = Deploy();

        Assert.That(exit, Is.EqualTo(TenantDbDeployer.Success), _console.All);

        // The log said 3, the runner maps 3 -> 3: re-apply 3, then 4. Never 2 again.
        Assert.That(_sqlcmd.Calls.Select(c => Path.GetFileName(c.WorkingDirectory)).Distinct(),
            Is.EqualTo(new[] { "v01.00.0003", "v01.00.0004" }));
    }

    [Test]
    public void DatabaseWithoutATenantDbChangeLog_IsRefused_NothingRuns()
    {
        // e.g. pointed at Account_Admin under another name, or an empty database.
        _server.State = FakeServer.TenantDb(Db, null, hasLog: false);

        Assert.That(Deploy(), Is.EqualTo(TenantDbDeployer.Refused));
        Assert.That(_sqlcmd.Calls, Is.Empty);
        Assert.That(_console.All, Does.Contain("[Tenant_Data].[SchemaChangeLog]"));
    }

    [Test]
    public void ConnectedToADifferentDatabaseThanRequested_IsRefused()
    {
        _server.State = FakeServer.TenantDb("master", 2);

        Assert.That(Deploy(), Is.EqualTo(TenantDbDeployer.Refused));
        Assert.That(_sqlcmd.Calls, Is.Empty);
        Assert.That(_console.All, Does.Contain("Connected to 'master'"));
    }

    [TestCase("")]
    [TestCase("my tenant")]
    [TestCase("x];DROP DATABASE y;--")]
    [TestCase("master")]
    [TestCase("Account_Admin")]
    public void DatabaseNameThatIsMissingOrNotATenantDb_IsRefused(string name)
    {
        Assert.That(Deploy(db: name), Is.EqualTo(TenantDbDeployer.Refused));
        Assert.That(_sqlcmd.Calls, Is.Empty);
    }

    [Test]
    public void DatabaseThatDoesNotExist_IsRefused_WithoutCreate()
    {
        _server.State = DatabaseState.Missing;

        Assert.That(Deploy(), Is.EqualTo(TenantDbDeployer.Refused));
        Assert.That(_server.Created, Is.Empty);
        Assert.That(_console.All, Does.Contain("add --create"));
    }

    [Test]
    public void WrongConfirmation_Cancels_NothingRuns()
    {
        _console.Answer = "y";

        Assert.That(Deploy(), Is.EqualTo(TenantDbDeployer.Cancelled));
        Assert.That(_sqlcmd.Calls, Is.Empty);
    }

    [Test]
    public void NonInteractiveWithoutYes_Cancels_AndNeverPrompts()
    {
        _console.IsInteractive = false;

        Assert.That(Deploy(), Is.EqualTo(TenantDbDeployer.Cancelled));
        Assert.That(_console.Prompts, Is.Zero);
        Assert.That(_sqlcmd.Calls, Is.Empty);
    }

    [Test]
    public void Yes_SkipsThePrompt()
    {
        _console.IsInteractive = false;

        Assert.That(Deploy(yes: true), Is.EqualTo(TenantDbDeployer.Success));
        Assert.That(_console.Prompts, Is.Zero);
    }

    [Test]
    public void DryRun_ExecutesNothing_AndListsEveryFile()
    {
        Assert.That(Deploy(dryRun: true), Is.EqualTo(TenantDbDeployer.Success));
        Assert.That(_sqlcmd.Calls, Is.Empty);
        Assert.That(_console.Prompts, Is.Zero);
        Assert.That(_console.All, Does.Contain("DRY RUN").And.Contain("TenantDB_Data.sql")
            .And.Contain("v01.00.0005   no scripts"));
    }

    [Test]
    public void Create_OnAnExistingDatabase_IsRefused()
    {
        Assert.That(Deploy(create: true), Is.EqualTo(TenantDbDeployer.Refused));
        Assert.That(_server.Created, Is.Empty);
        Assert.That(_sqlcmd.Calls, Is.Empty);
    }

    [Test]
    public void Create_OnANewName_CreatesThenBuildsFromTheFirstRelease()
    {
        _server.State = DatabaseState.Missing;

        int exit = Deploy(create: true);

        Assert.That(exit, Is.EqualTo(TenantDbDeployer.Success), _console.All);
        Assert.That(_server.Created, Is.EqualTo(new[] { Db }));
        Assert.That(Path.GetFileName(_sqlcmd.Calls[0].WorkingDirectory), Is.EqualTo("v01.00.0000"));
        Assert.That(_sqlcmd.Calls.Select(c => Path.GetFileName(c.WorkingDirectory)).Distinct().Count(), Is.EqualTo(5));
    }

    [Test]
    public void ScriptThatSwitchesToAnotherDatabase_IsRefusedBeforeAnythingRuns()
    {
        _root.File("v01.00.0003", "TenantDB_Procs.sql",
            "USE $(tdbName)\r\nGO\r\nSELECT 'Use of the warehouse'\r\nGO\r\nUSE Account_Admin\r\nGO\r\n");

        Assert.That(Deploy(), Is.EqualTo(TenantDbDeployer.Refused));
        Assert.That(_sqlcmd.Calls, Is.Empty);
        Assert.That(_console.All, Does.Contain("USE Account_Admin"));
    }

    [Test]
    public void SameBundleServesAnyTenant_TheNameOnlyTravelsAsAnArgument()
    {
        _server.State = FakeServer.TenantDb("Tenant002", 2);
        _console.Answer = "Tenant002";

        Assert.That(Deploy(db: "Tenant002"), Is.EqualTo(TenantDbDeployer.Success));
        Assert.That(_sqlcmd.Calls.Select(c => c.Database), Is.All.EqualTo("Tenant002"));
    }
}

[TestFixture]
public class SqlcmdArgumentTests
{
    [Test]
    public void WindowsLogin_PassesDatabaseAsBothDashDAndTdbName_WithRunnerFlags()
    {
        var args = SqlcmdExecutor.Arguments(SqlLogin.Windows("localhost"),
            new SqlcmdRequest(@"C:\releases\v01.00.0004", "TenantDB_Tables.sql", "AcmeTenant"));

        Assert.That(args, Is.EqualTo(new[]
        {
            "-S", "localhost", "-E", "-d", "AcmeTenant", "-b", "-r0",
            "-i", "TenantDB_Tables.sql", "-v", "tdbName=AcmeTenant",
        }));
    }

    [Test]
    public void SqlLogin_PasswordNeverAppearsInArguments_OnlyInTheChildEnvironment()
    {
        var login = SqlLogin.Sql("localhost", "sa", () => "s3cret!", () => null);

        var args = SqlcmdExecutor.Arguments(login, new SqlcmdRequest(".", "x.sql", "Tenant001"));

        Assert.That(args, Does.Contain("-U").And.Contain("sa"));
        Assert.That(string.Join(" ", args), Does.Not.Contain("s3cret!"));
        Assert.That(login.SqlcmdEnvironment()[SqlLogin.PasswordVariable], Is.EqualTo("s3cret!"));
        Assert.That(login.Describe(), Does.Not.Contain("s3cret!"));
    }

    [Test]
    public void SqlLogin_WithNoPasswordAvailable_IsRefused()
    {
        Assert.That(() => SqlLogin.Sql("localhost", "sa", () => null, () => null),
            Throws.InvalidOperationException.With.Message.Contains("SQLCMDPASSWORD"));
    }
}

[TestFixture]
public class CliOptionsTests
{
    [Test]
    public void Deploy_WithoutServerOrDb_IsAnArgumentError()
    {
        var options = CliOptions.Parse(["--deploy-tenant-db"]);

        Assert.That(options.ArgumentError, Is.True);
    }

    [Test]
    public void DbWithoutADatabaseMode_IsAnArgumentError_NotASilentModuleRun()
    {
        var options = CliOptions.Parse(["--db", "AcmeTenant"]);

        Assert.That(options.ArgumentError, Is.True);
    }

    [Test]
    public void Deploy_DefaultsTheRunnerToTheSqlRoot()
    {
        var options = CliOptions.Parse(["--deploy-tenant-db", "--server", "S", "--db", "D", "--root", @"X:\releases"]);

        Assert.That(options.ArgumentError, Is.False);
        Assert.That(options.RunnerPath, Is.EqualTo(@"X:\releases\RunUpdates.bat"));
    }

    [Test]
    public void ExistingFlags_StillParse()
    {
        Assert.That(CliOptions.Parse(["--sweep"]).SweepMode, Is.True);
        Assert.That(CliOptions.Parse(["--module", "Orders", "--no-deps"]).ExtractDependencies, Is.False);
        Assert.That(CliOptions.Parse(["--sweep", "--deploy-tenant-db", "--server", "S", "--db", "D"]).ArgumentError, Is.True);
    }
}
