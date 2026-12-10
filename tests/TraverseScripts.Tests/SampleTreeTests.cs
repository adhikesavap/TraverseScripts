using System.Diagnostics;
using NUnit.Framework;

namespace TraverseScripts.Tests;

/// <summary>
/// End to end on the checked-in sample release tree (samples/releases): four releases, three
/// databases, a retired procedure, a table type, a view, dynamic SQL, and SQL outside the release
/// folders. Everything is written to a temp folder; the sample tree is only read.
/// </summary>
[TestFixture]
[Category("Sample")]
public class SampleTreeTests
{
    private string _root = null!;
    private string _out = null!;
    private string _bundle = null!;

    [OneTimeSetUp]
    public void Sweep()
    {
        _root = SampleTree.Root ?? string.Empty;

        if (_root.Length == 0)
            Assert.Ignore("samples/releases not found next to the test binaries.");

        _out = Path.Combine(Path.GetTempPath(), "TraverseScriptsSample_" + Guid.NewGuid().ToString("N"));

        var options = CliOptions.Parse(["--sweep", "--root", _root, "--out", _out]);
        SweepExtractor.Run(options, DatabaseTargets.Default, VersionCatalog.Load(_root));

        _bundle = Directory.GetDirectories(_out, "Latest_*").Single();
    }

    [OneTimeTearDown]
    public void TearDown()
    {
        try
        {
            if (_out is not null && Directory.Exists(_out))
                Directory.Delete(_out, recursive: true);
        }
        catch (IOException)
        {
            // Best effort.
        }
    }

    private string Read(string relative) =>
        File.ReadAllText(Path.Combine(_bundle, relative), SqlScanner.SqlFileEncoding);

    [Test]
    public void EveryDatabaseGetsItsOwnFolder_AndTheCoverageGateBalances()
    {
        foreach (string db in new[] { "TenantDB", "AccountAdmin", "SharedDB" })
            Assert.That(Directory.Exists(Path.Combine(_bundle, db)), Is.True, db);

        Assert.That(Read("Sweep_Manifest.md"), Does.Contain("Coverage balances."));
    }

    [Test]
    public void ProcedureRedefinedAcrossReleases_KeepsOnlyTheNewestBody()
    {
        string procs = Read(Path.Combine("TenantDB", "06_Procedures.sql"));

        Assert.That(procs, Does.Contain("o.ShippedAt"), "GetOrders comes from v01.00.0003");
        Assert.That(procs, Does.Contain("Source    : v01.00.0003"));
    }

    [Test]
    public void SameProcedureNameInThreeDatabases_IsKeptThreeTimes()
    {
        foreach (string db in new[] { "TenantDB", "AccountAdmin", "SharedDB" })
            Assert.That(Read(Path.Combine(db, "06_Procedures.sql")), Does.Contain("[GetAllLookups]"), db);
    }

    [Test]
    public void TablesAreReplayedNotCollapsed_ColumnsAddedLaterSurvive()
    {
        string tables = Read(Path.Combine("TenantDB", "02_Tables.sql"));

        Assert.That(tables, Does.Contain("TotalAmount").And.Contain("ShippedAt").And.Contain("Phone"));
        Assert.That(tables.IndexOf("CREATE TABLE [Tenant_Data].[Orders]", StringComparison.Ordinal),
            Is.LessThan(tables.IndexOf("ADD ShippedAt", StringComparison.Ordinal)));
    }

    [Test]
    public void SqlOutsideTheReleaseFolders_GoesToTheSupplementalFolder()
    {
        string supplemental = Read(Path.Combine("Supplemental", "Supplemental_Procedures.sql"));

        Assert.That(supplemental, Does.Contain("GetReportsQueue").And.Contain("GetMonthlySales"));
    }

    [Test]
    public void ModuleMode_ExtractsNewestBodies_FindsSupplemental_AndReportsTheMissing()
    {
        string dll = typeof(CliOptions).Assembly.Location;
        string modules = Path.Combine(_out, "modules");
        string moduleOut = Path.Combine(_out, "module-out");
        Directory.CreateDirectory(modules);
        File.WriteAllText(Path.Combine(modules, "Orders.txt"),
            "# sample\nGetOrders\nSaveOrder\nReports.GetReportsQueue\nNoSuchProcedure\n");

        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };

        foreach (string arg in new[] { dll, "--root", _root, "--modules-dir", modules, "--out", moduleOut, "--module", "Orders" })
            start.ArgumentList.Add(arg);

        using var process = Process.Start(start)!;
        string output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();

        Assert.That(process.ExitCode, Is.Zero, output);
        Assert.That(output, Does.Contain("3 found, 1 missing"));

        string manifest = File.ReadAllText(Directory.GetFiles(moduleOut, "Orders_Manifest.md", SearchOption.AllDirectories).Single());
        Assert.That(manifest, Does.Contain("NoSuchProcedure"));
        Assert.That(manifest, Does.Contain("#1077"), "ticket numbers are harvested from the provenance comments");
        Assert.That(manifest, Does.Contain("Procedures using dynamic SQL"));
    }
}
