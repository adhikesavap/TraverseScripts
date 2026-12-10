using NUnit.Framework;

namespace TraverseScripts.Tests;

/// <summary>
/// The sweep, end to end on a small synthetic release tree: what the bundle writes for objects
/// redefined across releases, tables altered across releases, and a CREATE TYPE whose column
/// comments contain parentheses.
/// </summary>
[TestFixture]
public class SweepBundleTests
{
    private TempSqlRoot _root = null!;
    private string _tenantDb = null!;

    private static readonly DatabaseTarget TenantDb = new(
        "TenantDB",
        ProcPatterns: ["TenantDB_Procs*.sql", "TenantDB_Data*.sql"],
        SchemaPatterns: ["TenantDB_Tables*.sql", "TenantDB_Table_Types*.sql"],
        DatabaseAliases: ["TenantDB"],
        RunHint: "run against the target Tenant database")
    {
        SweepPattern = "TenantDB_*.sql",
        AlsoDefines = "tdbName",
    };

    [OneTimeSetUp]
    public void Sweep()
    {
        _root = new TempSqlRoot();

        _root.File("v01.00.0001", "TenantDB_Tables.sql",
            "USE $(tdbName)\r\nGO\r\nCREATE TABLE [Tenant_Data].[Order] (\r\n  OrderID int NOT NULL, -- key (surrogate)\r\n  Notes nvarchar(100) NULL /* free text ) */\r\n)\r\nGO\r\n");
        _root.File("v01.00.0001", "TenantDB_Procs.sql",
            "USE $(tdbName)\r\nGO\r\n"
            + "CREATE TYPE [Reports].[KindType] AS TABLE(\r\n\tKind\tnvarchar(1)\tNOT NULL\t--(on/off))\r\n\t,SeqNo\tsmallint\tNOT NULL\r\n)\r\nGO\r\n"
            + "CREATE PROCEDURE dbo.GetOrders AS SELECT 'v1' AS Version\r\nGO\r\n"
            + "CREATE PROCEDURE dbo.Retired AS SELECT 1\r\nGO\r\n"
            + "CREATE VIEW dbo.V_Orders AS SELECT OrderID FROM Tenant_Data.Order -- v1 (old)\r\nGO\r\n");
        _root.File("v01.00.0001", "TenantDB_Data.sql",
            "USE $(tdbName)\r\nGO\r\nINSERT INTO [Tenant_Data].[SchemaChangeLog] VALUES ('01','00','0001','c','d','t',GETUTCDATE())\r\nGO\r\n");

        _root.File("v01.00.0002", "TenantDB_Tables.sql",
            "USE $(tdbName)\r\nGO\r\nIF COL_LENGTH('Tenant_Data.Order','LocationID') IS NULL\r\n"
            + "    ALTER TABLE [Tenant_Data].[Order] ADD LocationID int NULL -- added in 2 (see #123)\r\nGO\r\n");
        _root.File("v01.00.0002", "TenantDB_Procs.sql",
            "USE $(tdbName)\r\nGO\r\n"
            + "IF OBJECT_ID('dbo.GetOrders') IS NOT NULL\r\n    DROP PROCEDURE dbo.GetOrders\r\nGO\r\n"  // guard, same release
            + "ALTER PROCEDURE dbo.GetOrders AS SELECT 'v2' AS Version\r\nGO\r\n"
            + "IF OBJECT_ID('dbo.Retired') IS NOT NULL\r\n    DROP PROCEDURE dbo.Retired\r\nGO\r\n"); // removal

        var options = CliOptions.Parse(["--sweep", "--root", _root.Root, "--out", Path.Combine(_root.Root, "Out")]);
        SweepExtractor.Run(options, [TenantDb], VersionCatalog.Load(_root.Root));

        string bundle = Directory.GetDirectories(Path.Combine(_root.Root, "Out"), "Latest_*").Single();
        _tenantDb = Path.Combine(bundle, "TenantDB");
    }

    [OneTimeTearDown]
    public void TearDown() => _root.Dispose();

    private string Read(string file) => File.ReadAllText(Path.Combine(_tenantDb, file), SqlScanner.SqlFileEncoding);

    [Test]
    public void ProcedureDefinedInTwoReleases_OnlyTheNewestSurvives_AsCreateOrAlter()
    {
        string procs = Read("06_Procedures.sql");

        Assert.That(procs, Does.Contain("'v2'").And.Not.Contain("'v1'"));
        Assert.That(procs, Does.Contain("CREATE OR ALTER PROCEDURE [dbo].[GetOrders]"));
    }

    [Test]
    public void ViewWithACommentAfterItsBody_IsEmittedWithTheCommentIntact()
    {
        Assert.That(Read("05_Views.sql"), Does.Contain("CREATE OR ALTER VIEW [dbo].[V_Orders]").And.Contain("-- v1 (old)"));
    }

    [Test]
    public void TableChangedInTwoReleases_KeepsCreateThenAlter_InReleaseOrder()
    {
        string tables = Read("02_Tables.sql");
        int create = tables.IndexOf("CREATE TABLE [Tenant_Data].[Order]", StringComparison.Ordinal);
        int alter = tables.IndexOf("ADD LocationID", StringComparison.Ordinal);

        Assert.That(create, Is.GreaterThan(0));
        Assert.That(alter, Is.GreaterThan(create));
        Assert.That(tables, Does.Contain("-- key (surrogate)"), "comments are preserved, not stripped");
    }

    [Test]
    public void TableTypeWithParenthesesInAComment_IsWholeAndTerminatedOnCode()
    {
        string types = Read("01_TableTypes.sql");
        string block = types[types.IndexOf("TableType : [Reports].[KindType]", StringComparison.Ordinal)..];
        block = block[..block.IndexOf("\nGO", StringComparison.Ordinal)];

        Assert.That(block, Does.Contain("SeqNo"));

        // Every line of live code: the terminator must not be swallowed by the comment.
        string code = SqlLexer.Mask(block, blankStrings: false);
        Assert.That(code, Does.Contain(");"));
        Assert.That(code, Does.Contain("PRINT 'CREATED"));
    }

    [Test]
    public void DataFile_IsFlaggedNotIdempotent_AndRunAllRequiresDbName()
    {
        Assert.That(Read("08_Data.sql"), Does.Contain("NOT idempotent"));

        string runAll = Read("_RunAll.sql");
        Assert.That(runAll, Does.Contain(":on error exit").And.Contain("-v dbName="));
        Assert.That(runAll, Does.Not.Contain("98_Superseded.sql\""));
    }

    [Test]
    public void EveryFile_UsesTheDbNameVariable_NeverALiteralDatabase()
    {
        foreach (string file in Directory.GetFiles(_tenantDb, "0*.sql"))
        {
            string text = File.ReadAllText(file, SqlScanner.SqlFileEncoding);

            Assert.That(text, Does.Contain(":setvar tdbName \"$(dbName)\"").And.Contain("USE [$(dbName)]"), file);
            Assert.That(text, Does.Contain("IF DB_NAME() <> N'$(dbName)'"), file);
        }
    }

    [Test]
    public void VerifyModel_ReplaysTheTableAcrossReleases_AndReadsTheTypeColumns()
    {
        var expected = ExpectedSchema.FromBundle(_tenantDb, ["Tenant001"]);

        Assert.That(expected.Tables.Tables["Tenant_Data.Order"], Is.EqualTo(new[] { "OrderID", "Notes", "LocationID" }));
        Assert.That(expected.TableTypes["Reports.KindType"].Columns, Is.EqualTo(new[] { "Kind", "SeqNo" }));
        Assert.That(expected.Modules["dbo.GetOrders"].Release, Is.EqualTo("v01.00.0002"));
    }

    [Test]
    public void VerifyModel_ObjectDroppedByALaterRelease_IsNotExpected_ButAGuardIsNotADrop()
    {
        var expected = ExpectedSchema.FromBundle(_tenantDb, ["Tenant001"]);

        Assert.That(expected.Modules.ContainsKey("dbo.Retired"), Is.False);
        Assert.That(expected.DroppedLater["dbo.Retired"], Is.EqualTo("v01.00.0002"));
        Assert.That(expected.Modules.ContainsKey("dbo.GetOrders"), Is.True, "its guard is in the same release as its definition");
    }
}

[TestFixture]
public class SqlcmdPreambleTests
{
    [Test]
    public void TenantDbPreamble_RequiresDbName_AliasesTdbName_AndChecksContext()
    {
        var target = new DatabaseTarget("TenantDB", [], [], [], "hint") { SweepPattern = "x", AlsoDefines = "tdbName" };

        var lines = target.Preamble().ToList();

        Assert.That(lines, Is.EqualTo(new[]
        {
            ":on error exit",
            ":setvar tdbName \"$(dbName)\"",
            "USE [$(dbName)]",
            "GO",
            "IF DB_NAME() <> N'$(dbName)'",
            "    RAISERROR(N'Refusing to run: database context is not $(dbName).', 16, 1);",
            "GO",
            "SET ANSI_NULLS ON;",
            "GO",
            "SET QUOTED_IDENTIFIER ON;",
            "GO",
        }));

        // No default: nothing ever sets dbName itself.
        Assert.That(lines, Has.None.StartsWith(":setvar dbName"));
    }
}

[TestFixture]
public class ReleaseScriptsTests
{
    [Test]
    public void Stamps_LiveInsertCounts_CommentedOutDoesNot()
    {
        // A shape that occurs: the Data stamp is commented out, the live one is in Tables and says 0017.
        const string text =
            "-- INSERT INTO [Tenant_Data].[SchemaChangeLog]\r\n"
            + "--   VALUES ('01','00','0018','x','y','z',GETUTCDATE())\r\n"
            + "INSERT INTO [Tenant_Data].[SchemaChangeLog]\r\n"
            + "([VersionNumber],[ReleaseNumber],[PatchNumber],[ScriptName],[ScriptDesc],[AppliedBy],[AppliedDate])\r\n"
            + "VALUES\r\n('01','00','0017','script',\r\n'desc','ci',@appliedDate)\r\n";

        Assert.That(ReleaseScripts.Stamps(text), Is.EquivalentTo(new[] { 17 }));
    }

    [Test]
    public void Stamps_AStampForAnotherDatabaseIsIgnored()
    {
        Assert.That(ReleaseScripts.Stamps("INSERT INTO [Shared].[SchemaChangeLog] VALUES ('01','00','0004','c')"), Is.Empty);
    }

    [Test]
    public void ForeignUse_ProseInStringsAndCommentsIsNotAUseStatement()
    {
        const string text =
            "USE $(tdbName)\r\nGO\r\n"
            + "INSERT INTO t VALUES ('<label>\r\nUse of the warehouse</label>')\r\n"
            + "-- USE master\r\n/*\r\nUSE msdb\r\n*/\r\nuse [$(tdbName)];\r\n";

        Assert.That(ReleaseScripts.ForeignUseTargets(text), Is.Empty);
    }

    [Test]
    public void ForeignUse_ALiveUseOfAnotherDatabaseIsReported()
    {
        Assert.That(ReleaseScripts.ForeignUseTargets("USE $(tdbName)\r\nGO\r\nUSE [Account_Admin];\r\n"),
            Is.EqualTo(new[] { "[Account_Admin]" }));
    }
}

[TestFixture]
public class VerifyComparisonTests
{
    private static readonly string[] Own = ["Tenant001", "TenantDB"];

    [Test]
    public void Normalizer_TreatsTheBundleAndServerSpellingsAsEqual()
    {
        string bundle = "/* banner */\r\nCREATE OR ALTER PROCEDURE [dbo].[GetX]\r\nAS\r\n    SELECT *   FROM [Tenant001].[dbo].[T]\r\nGO";
        string server = "-- ticket #1\r\nCREATE PROC dbo.GetX AS SELECT * FROM dbo.T";

        Assert.That(DefinitionNormalizer.Normalize(server, Own), Is.EqualTo(DefinitionNormalizer.Normalize(bundle, Own)));
    }

    [Test]
    public void Compare_ReportsEveryKindOfDifference()
    {
        var expected = new ExpectedSchema();
        Module(expected, "Procedure", "dbo.GetX", "CREATE PROCEDURE dbo.GetX AS SELECT 2");
        Module(expected, "View", "dbo.V1", "CREATE VIEW dbo.V1 AS SELECT 1 AS A");
        Module(expected, "Trigger", "dbo.TR_T", "CREATE TRIGGER dbo.TR_T ON dbo.T AFTER INSERT AS SELECT 1");
        Module(expected, "Function", "dbo.FnMissing", "CREATE FUNCTION dbo.FnMissing() RETURNS int AS BEGIN RETURN 1 END");
        expected.TableTypes["dbo.TT"] = ("v01.00.0003", ["ItemID", "ExtStatus"]);
        expected.Tables.Apply("CREATE TABLE dbo.T (A int, B int)");
        expected.Tables.Apply("CREATE TABLE dbo.Gone (A int)");

        var live = new LiveSchema();
        live.Modules["dbo.GetX"] = ("P", "CREATE PROCEDURE dbo.GetX AS SELECT 1");
        live.Modules["dbo.V1"] = ("V", "CREATE VIEW dbo.V1 AS SELECT 2 AS A");
        live.Modules["dbo.TR_T"] = ("TR", "CREATE TRIGGER dbo.TR_T ON dbo.T AFTER UPDATE AS SELECT 1");
        live.Modules["dbo.Hotfix"] = ("P", "CREATE PROCEDURE dbo.Hotfix AS SELECT 1");
        live.TableTypes["dbo.TT"] = ["ItemID", "ItemStatus"];
        live.Tables["dbo.T"] = ["A", "C"];
        live.Tables["dbo.Extra"] = ["X"];

        var categories = TenantDbVerifier.Compare(expected, live, Own)
            .Select(f => $"{f.Category}: {f.Object}")
            .ToList();

        Assert.That(categories, Is.EquivalentTo(new[]
        {
            "Different procedure definition: dbo.GetX",
            "Different view definition: dbo.V1",
            "Different trigger definition: dbo.TR_T",
            "Missing function: dbo.FnMissing",
            "Extra procedure: dbo.Hotfix",
            "Different type definition: dbo.TT",
            "Missing column: dbo.T.B",
            "Extra column: dbo.T.C",
            "Missing table: dbo.Gone",
            "Extra table: dbo.Extra",
        }));
    }

    [Test]
    public void Compare_IdenticalStateHasNoFindings()
    {
        var expected = new ExpectedSchema();
        Module(expected, "Procedure", "dbo.GetX", "CREATE OR ALTER PROCEDURE [dbo].[GetX] AS SELECT 1");
        expected.Tables.Apply("CREATE TABLE dbo.T (A int)");

        var live = new LiveSchema();
        live.Modules["dbo.GetX"] = ("P", "CREATE PROCEDURE dbo.GetX\r\nAS\r\nSELECT 1");
        live.Tables["dbo.T"] = ["A"];

        Assert.That(TenantDbVerifier.Compare(expected, live, Own), Is.Empty);
    }

    [Test]
    public void TableReplay_FollowsDropRecreateRenameAndDropColumn()
    {
        var replay = new TableReplay();
        replay.Apply("CREATE TABLE dbo.T (A int, B int, CONSTRAINT PK_T PRIMARY KEY (A))");
        replay.Apply("IF NOT EXISTS (SELECT 1) CREATE TABLE dbo.T (Z int)");                  // guarded: no-op
        replay.Apply("ALTER TABLE dbo.T ADD C varchar(10) NULL, D int NULL\r\nUPDATE dbo.T SET C = 'x'");
        replay.Apply("ALTER TABLE dbo.T ADD CONSTRAINT DF_T_D DEFAULT (0) FOR D");            // not a column
        replay.Apply("ALTER TABLE dbo.T DROP COLUMN B");
        replay.Apply("EXEC sp_rename 'dbo.T.C', 'C2', 'COLUMN'");
        replay.Apply("CREATE TABLE #tmp (Q int)\r\nDROP TABLE #tmp");                         // temp: ignored
        replay.Apply("IF OBJECT_ID('dbo.U') IS NOT NULL DROP TABLE dbo.U\r\nCREATE TABLE dbo.U (N int)");

        Assert.That(replay.Tables["dbo.T"], Is.EqualTo(new[] { "A", "C2", "D" }));
        Assert.That(replay.Tables["dbo.U"], Is.EqualTo(new[] { "N" }));
        Assert.That(replay.Tables.ContainsKey("dbo.#tmp"), Is.False);
    }

    private static void Module(ExpectedSchema expected, string kind, string key, string definition)
    {
        string[] parts = key.Split('.');
        expected.Modules[key] = new ExpectedModule(kind, parts[0], parts[1], "v01.00.0003",
            DefinitionNormalizer.Normalize(definition, Own));
    }
}
