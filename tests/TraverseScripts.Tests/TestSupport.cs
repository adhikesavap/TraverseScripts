using System.Text;

namespace TraverseScripts.Tests;

/// <summary>
/// A throwaway SQL root: release folders, scripts, and a RunUpdates.bat written in the exact
/// section shape the runner parser expects. Deleted on Dispose.
/// </summary>
internal sealed class TempSqlRoot : IDisposable
{
    public TempSqlRoot()
    {
        Root = Path.Combine(Path.GetTempPath(), "TraverseScriptsTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
    }

    public string Root { get; }

    public string RunnerPath => Path.Combine(Root, "RunUpdates.bat");

    public TempSqlRoot File(string release, string name, string content)
    {
        string dir = Path.Combine(Root, release);
        Directory.CreateDirectory(dir);
        System.IO.File.WriteAllText(Path.Combine(dir, name), content, SqlScanner.SqlFileEncoding);
        return this;
    }

    /// <summary>
    /// Writes a runner whose sections follow the supported bat shape. <paramref name="sections"/> maps a release
    /// number to its folder (null = a section that runs nothing) and <paramref name="jumps"/> maps a
    /// PatchNumber to the release to start at. Sections chain in ascending order; the last goes to end.
    /// </summary>
    public TempSqlRoot Runner(IReadOnlyList<(int Release, string? Folder)> sections, IReadOnlyDictionary<int, int> jumps)
    {
        var sb = new StringBuilder();
        sb.AppendLine("@echo off");
        sb.AppendLine(":check_version");
        sb.AppendLine("sqlcmd -E -S %SERVERNAME% -Q \":EXIT(SELECT max([PatchNumber]) FROM [%DBNAME%].[%SCHEMANAME%].[SchemaChangeLog])\"");

        foreach (var (fix, release) in jumps)
            sb.AppendLine($"if %ERRORLEVEL%=={fix} goto {Label(release)}");

        sb.AppendLine("goto exit");

        for (int i = 0; i < sections.Count; i++)
        {
            var (release, folder) = sections[i];
            string next = i + 1 < sections.Count ? Label(sections[i + 1].Release) : "end";

            sb.AppendLine();
            sb.AppendLine($":{Label(release)}");

            if (folder is null)
            {
                sb.AppendLine($"echo Version {release} is not yet ready");
            }
            else
            {
                sb.AppendLine($"echo installing {folder}");
                sb.AppendLine($"cd .\\{folder}");
                sb.AppendLine("for /f %%F in ('dir %FILENAME%.sql /b /o:-n') do (");
                sb.AppendLine("    echo %%F");
                sb.AppendLine("    if     \"%tdbName%\"==\"NotApplicable\" sqlcmd -E -S %SERVERNAME% -i%%F -b ");
                sb.AppendLine("    if not \"%tdbName%\"==\"NotApplicable\" sqlcmd -E -S %SERVERNAME% -i%%F -b  -v tdbName =%tdbName%");
                sb.AppendLine(")");
                sb.AppendLine("cd ..");
            }

            sb.AppendLine($"goto {next}");
        }

        sb.AppendLine();
        sb.AppendLine(":exit");
        sb.AppendLine("echo == An error occurred, exiting.");
        sb.AppendLine(":end");

        System.IO.File.WriteAllText(RunnerPath, sb.ToString(), SqlScanner.SqlFileEncoding);
        return this;
    }

    public static string Label(int release) => $"install_v0100{release:0000}";

    public static string Folder(int release) => $"v01.00.{release:0000}";

    /// <summary>A minimal release: Tables, Procs, and a Data script that stamps the release.</summary>
    public TempSqlRoot Release(int release)
    {
        string folder = Folder(release);
        File(folder, "TenantDB_Tables.sql", $"USE $(tdbName)\r\nGO\r\nPRINT 'tables {release}'\r\nGO\r\n");
        File(folder, "TenantDB_Procs.sql", $"USE $(tdbName)\r\nGO\r\nPRINT 'procs {release}'\r\nGO\r\n");
        File(folder, "TenantDB_Data.sql",
            $"USE $(tdbName)\r\nGO\r\nINSERT INTO [Tenant_Data].[SchemaChangeLog]\r\nVALUES ('01','00','{release:0000}','comment','Fix {release:0000}','t',GETUTCDATE())\r\nGO\r\n");
        return this;
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
            // Best effort: a locked temp folder is not a test failure.
        }
    }
}

/// <summary>Locates samples/releases by walking up from the test binaries.</summary>
internal static class SampleTree
{
    public static string? Root
    {
        get
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            {
                string candidate = Path.Combine(dir.FullName, "samples", "releases");

                if (Directory.Exists(candidate))
                    return candidate;
            }

            return null;
        }
    }
}

/// <summary>Records every sqlcmd invocation; fails the one it is told to.</summary>
internal sealed class FakeSqlcmd : ISqlcmdExecutor
{
    public List<SqlcmdRequest> Calls { get; } = [];

    public Func<SqlcmdRequest, bool> Fails { get; set; } = _ => false;

    /// <summary>Called after each successful script, so a test can move the "database" forward.</summary>
    public Action<SqlcmdRequest>? OnSuccess { get; set; }

    public SqlcmdResult Run(SqlcmdRequest request, Action<string, bool> output)
    {
        Calls.Add(request);

        if (Fails(request))
        {
            output("Msg 2714, Level 16, State 6, Server TEST, Line 3", true);
            output("There is already an object named 'X' in the database.", true);
            return new SqlcmdResult(1, TimeSpan.FromSeconds(1), ["Msg 2714, Level 16, State 6, Server TEST, Line 3",
                "There is already an object named 'X' in the database."]);
        }

        output("(1 rows affected)", false);
        OnSuccess?.Invoke(request);
        return new SqlcmdResult(0, TimeSpan.FromSeconds(1), []);
    }
}

/// <summary>A server holding one tenant database whose SchemaChangeLog the test controls.</summary>
internal sealed class FakeServer : ITenantDbServer
{
    public DatabaseState State { get; set; } = DatabaseState.Missing;

    public List<string> Created { get; } = [];

    public ServerIdentity Identify() => new("TESTSERVER", "15.0.0.0");

    public DatabaseState Probe(string database) => State;

    public void CreateDatabase(string database)
    {
        Created.Add(database);
        State = TenantDb(database, null);
    }

    public static DatabaseState TenantDb(string name, int? maxFix, bool hasLog = true) =>
        new(true, "ONLINE", false, name, hasLog, maxFix,
            maxFix is { } m ? Enumerable.Range(0, m + 1).ToHashSet() : new HashSet<int>());

    /// <summary>Stamp a release the way TenantDB_Data.sql does.</summary>
    public void Stamp(int fix)
    {
        var stamps = State.Stamps.ToHashSet();
        stamps.Add(fix);
        State = State with { HasTenantDbChangeLog = true, MaxPatchNumber = stamps.Max(), Stamps = stamps };
    }
}

internal sealed class FakeConsole : IOperatorConsole
{
    public List<string> Lines { get; } = [];

    public List<string> Errors { get; } = [];

    public bool IsInteractive { get; set; } = true;

    public string? Answer { get; set; }

    public int Prompts { get; private set; }

    public string All => string.Join(Environment.NewLine, Lines.Concat(Errors));

    public void Line(string text = "") => Lines.Add(text);

    public void Error(string text) => Errors.Add(text);

    public string? Prompt(string text)
    {
        Prompts++;
        Lines.Add(text);
        return Answer;
    }
}
