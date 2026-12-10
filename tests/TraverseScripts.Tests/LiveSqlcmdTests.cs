using NUnit.Framework;

namespace TraverseScripts.Tests;

/// <summary>
/// The real SqlcmdExecutor against a real server. EXPLICIT: run with
///     dotnet test --filter TestCategory=LiveSql
/// Needs sqlcmd on PATH, Windows authentication to TRAVERSE_SERVER (default localhost), and an
/// existing tenant database TRAVERSE_DB (default AcmeTenant).
///
/// Every script here is harmless: USE, SELECT DB_NAME(), PRINT, RAISERROR. Nothing is written.
/// </summary>
[TestFixture]
[Explicit("Needs a live SQL Server - dotnet test --filter TestCategory=LiveSql")]
[Category("LiveSql")]
public class LiveSqlcmdTests
{
    private static readonly string Server = Environment.GetEnvironmentVariable("TRAVERSE_SERVER") ?? "localhost";
    private static readonly string Database = Environment.GetEnvironmentVariable("TRAVERSE_DB") ?? "AcmeTenant";

    private TempSqlRoot _root = null!;
    private readonly List<(string Line, bool IsError)> _output = [];

    [SetUp]
    public void SetUp()
    {
        _root = new TempSqlRoot();
        _output.Clear();
    }

    [TearDown]
    public void TearDown() => _root.Dispose();

    private SqlcmdResult Run(string script, string database)
    {
        _root.File("v01.00.9999", "TenantDB_Test.sql", script);
        var executor = new SqlcmdExecutor(SqlLogin.Windows(Server));

        return executor.Run(
            new SqlcmdRequest(Path.Combine(_root.Root, "v01.00.9999"), "TenantDB_Test.sql", database),
            (line, isError) => _output.Add((line, isError)));
    }

    [Test]
    public void TdbNameVariable_IsSubstituted_AsTheReleaseScriptsExpect()
    {
        var result = Run("USE $(tdbName)\r\nGO\r\nSELECT 'context=' + DB_NAME()\r\nGO\r\n", Database);

        Assert.That(result.ExitCode, Is.Zero, string.Join(Environment.NewLine, _output.Select(o => o.Line)));
        Assert.That(_output.Select(o => o.Line), Has.Some.Contains($"context={Database}"));
    }

    [Test]
    public void UndefinedVariable_FailsTheFile_WithANonZeroExit()
    {
        // A script needing a variable the runner does not pass - the "missing database variable" case.
        var result = Run("USE $(dbName)\r\nGO\r\nPRINT 'must not run'\r\nGO\r\n", Database);

        Assert.That(result.Succeeded, Is.False);
        Assert.That(_output.Select(o => o.Line), Has.None.Contains("must not run"));
    }

    [Test]
    public void GeneratedPreamble_WithoutDbName_RefusesBeforeAnyBatch()
    {
        var target = new DatabaseTarget("TenantDB", [], [], [], "hint") { SweepPattern = "x", AlsoDefines = "tdbName" };
        string script = string.Join("\r\n", target.Preamble()) + "\r\nPRINT 'must not run'\r\nGO\r\n";

        // The executor passes tdbName but not dbName: the bundle's preamble must stop, not guess.
        var result = Run(script, Database);

        Assert.That(result.Succeeded, Is.False);
        Assert.That(_output.Select(o => o.Line), Has.None.Contains("must not run"));
    }

    [Test]
    public void WrongDatabaseContext_Fails_BeforeAnyBatchRunsAnywhereElse()
    {
        var result = Run("USE $(tdbName)\r\nGO\r\nPRINT 'must not run'\r\nGO\r\n", "TraverseScripts_NoSuchDb");

        Assert.That(result.Succeeded, Is.False);
        Assert.That(_output.Select(o => o.Line), Has.None.Contains("must not run"));
    }

    [Test]
    public void SqlError_ExitsNonZero_StopsTheFile_AndArrivesOnStderr()
    {
        var result = Run(
            "USE $(tdbName)\r\nGO\r\nPRINT 'before'\r\nGO\r\nRAISERROR('deliberate test failure', 16, 1)\r\nGO\r\nPRINT 'after'\r\nGO\r\n",
            Database);

        Assert.That(result.ExitCode, Is.EqualTo(1));
        Assert.That(result.ErrorLines, Has.Some.Contains("deliberate test failure"));
        Assert.That(_output.Where(o => !o.IsError).Select(o => o.Line), Has.Some.Contains("before"));
        Assert.That(_output.Select(o => o.Line), Has.None.Contains("after"), "-b stops the file at the failing batch");
    }
}
