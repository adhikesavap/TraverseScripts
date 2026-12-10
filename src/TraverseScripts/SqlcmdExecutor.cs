using System.Diagnostics;

namespace TraverseScripts;

/// <summary>One release script to run.</summary>
/// <param name="WorkingDirectory">The release folder - the bat cd's into it before running sqlcmd.</param>
/// <param name="File">The script, as a path relative to <paramref name="WorkingDirectory"/>.</param>
/// <param name="Database">The tenant database. Passed as -d AND as $(tdbName).</param>
internal sealed record SqlcmdRequest(string WorkingDirectory, string File, string Database);

/// <param name="ExitCode">sqlcmd's exit code; with -b, 1 means a batch raised an error.</param>
/// <param name="ErrorLines">stderr - SQL errors of severity 11 and above (-r0), and sqlcmd's own.</param>
internal sealed record SqlcmdResult(int ExitCode, TimeSpan Elapsed, IReadOnlyList<string> ErrorLines)
{
    public bool Succeeded => ExitCode == 0;
}

internal interface ISqlcmdExecutor
{
    /// <summary>Runs one script. Every output line is passed to <paramref name="output"/>; the bool is true for stderr.</summary>
    SqlcmdResult Run(SqlcmdRequest request, Action<string, bool> output);
}

/// <summary>
/// Runs release scripts through sqlcmd, the way RunUpdates.bat does:
///
///     bat : sqlcmd -E -S %SERVERNAME% -i%%F -b -v tdbName =%tdbName%      (cwd = release folder)
///     here: sqlcmd -S server -E|-U user -d db -b -r0 -i file -v tdbName=db   (cwd = release folder)
///
/// Using sqlcmd rather than executing batches from C# is deliberate: GO splitting, :setvar, $(var)
/// substitution, QUOTED_IDENTIFIER defaults (sqlcmd leaves it OFF without -I) and how a file with or
/// without a byte-order mark is decoded all stay exactly what they are for the batch runner. A
/// second SQL engine would be a second, subtly different definition of "deploying a release".
///
/// The two additions change no script's behaviour:
///   -d db  every TenantDB release file already opens with USE $(tdbName) (checked across a large release tree),
///          so this only matters for a future file that forgets it - it would then run in the
///          tenant database instead of the login's default database (master).
///   -r0    SQL errors (severity 11+) go to stderr, so they can be reported apart from PRINT output.
/// -I (QUOTED_IDENTIFIER ON) and -f (codepage) are deliberately NOT passed: the bat passes neither.
/// </summary>
internal sealed class SqlcmdExecutor(SqlLogin login, string sqlcmdPath = "sqlcmd") : ISqlcmdExecutor
{
    public SqlcmdResult Run(SqlcmdRequest request, Action<string, bool> output)
    {
        var start = new ProcessStartInfo(sqlcmdPath)
        {
            WorkingDirectory = request.WorkingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        foreach (string arg in Arguments(login, request))
            start.ArgumentList.Add(arg);

        foreach (var (name, value) in login.SqlcmdEnvironment())
            start.Environment[name] = value;

        var errors = new List<string>();
        var gate = new object();
        var stopwatch = Stopwatch.StartNew();

        using var process = new Process { StartInfo = start };

        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null)
                return;

            lock (gate)
                output(e.Data, false);
        };

        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null)
                return;

            lock (gate)
            {
                errors.Add(e.Data);
                output(e.Data, true);
            }
        };

        try
        {
            process.Start();
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            return new SqlcmdResult(-1, stopwatch.Elapsed, [$"Could not start sqlcmd ({sqlcmdPath}): {ex.Message}"]);
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        process.WaitForExit();

        return new SqlcmdResult(process.ExitCode, stopwatch.Elapsed, errors);
    }

    /// <summary>sqlcmd's full path from PATH, or null - checked before anything is confirmed or run.</summary>
    public static string? Locate() =>
        (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(dir => Path.Combine(dir.Trim('"'), "sqlcmd.exe"))
            .FirstOrDefault(File.Exists);

    /// <summary>The sqlcmd argument list. No password: that travels in the environment.</summary>
    public static IReadOnlyList<string> Arguments(SqlLogin login, SqlcmdRequest request) =>
    [
        "-S", login.Server,
        .. login.SqlcmdArguments(),
        "-d", request.Database,
        "-b",
        "-r0",
        "-i", request.File,
        "-v", $"tdbName={request.Database}",
    ];
}
