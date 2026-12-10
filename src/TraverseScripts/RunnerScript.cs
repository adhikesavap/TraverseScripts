using System.Text.RegularExpressions;

namespace TraverseScripts;

/// <summary>
/// One ":install_vNNNNNNNN" section of RunUpdates.bat.
/// </summary>
/// <param name="Label">The label, e.g. install_v01000003.</param>
/// <param name="Folder">The release folder the section cd's into, or null when it runs nothing
/// (a section that only echoes "There are no updates", an empty section, or one that echoes "not yet ready").</param>
/// <param name="Next">The label the section falls through to, or "end" / "exit".</param>
/// <param name="Messages">What the section echoes, for steps that run nothing.</param>
internal sealed record RunnerStep(string Label, string? Folder, string Next, IReadOnlyList<string> Messages)
{
    /// <summary>"v01.00.0003" for install_v01000003.</summary>
    public string Release => $"v{Label[9..11]}.{Label[11..13]}.{Label[13..17]}";
}

/// <summary>
/// RunUpdates.bat, read as data. The deployment mode takes its ORDER and its START POINT
/// from here rather than from a second, hand-written definition, so the two cannot drift apart:
///
///   version probe   sqlcmd ... ":EXIT(SELECT max([PatchNumber]) FROM [db].[Tenant_Data].[SchemaChangeLog])"
///   jump table      if %ERRORLEVEL%==3 goto install_v01000003            (3 is the probe's exit code)
///   chain           each :install_ section cd's into one release folder, runs its files, then
///                   "goto" the next section, until one says "goto end".
///
/// The jump table is irregular on purpose and must be honoured as written: in some ranges it
/// maps N to the NEXT release, in others to release N itself - the
/// current release is re-applied, because its SchemaChangeLog stamp is written at the TOP of
/// TenantDB_Data.sql, before the rest of that release has run. A chain may skip a folder
/// entirely (a section whose goto names a later one, say), and an empty database - where the probe fails with
/// exit code -100 - matches no entry at all, so the bat exits with an error rather than
/// building a database from nothing.
/// </summary>
internal sealed partial class RunnerScript
{
    public const string FirstLabel = "install_v01000000";

    private RunnerScript(string path, Dictionary<int, string> jumps, Dictionary<string, RunnerStep> steps)
    {
        Path = path;
        Jumps = jumps;
        Steps = steps;
    }

    public string Path { get; }

    /// <summary>MAX(PatchNumber) as the probe returns it -> the label the bat jumps to.</summary>
    public IReadOnlyDictionary<int, string> Jumps { get; }

    public IReadOnlyDictionary<string, RunnerStep> Steps { get; }

    [GeneratedRegex(@"^\s*if\s+%ERRORLEVEL%\s*==\s*(?<n>-?\d+)\s+goto\s+(?<label>\S+)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex JumpLine();

    [GeneratedRegex(@"^\s*:(?<label>install_v\d{8})\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex InstallLabel();

    [GeneratedRegex(@"^\s*:\S+")]
    private static partial Regex AnyLabel();

    [GeneratedRegex(@"^\s*cd\s+\.[\\/](?<folder>[^\s\\/]+)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex CdIntoFolder();

    [GeneratedRegex(@"^\s*goto\s+(?<label>\S+)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex GotoLine();

    [GeneratedRegex(@"^\s*echo\s+(?<text>.*)$", RegexOptions.IgnoreCase)]
    private static partial Regex EchoLine();

    // The per-folder loop every section that cd's must contain. Anything else is a section shape
    // this tool cannot reproduce, and it refuses rather than guess.
    [GeneratedRegex(@"dir\s+%FILENAME%\.sql\s+/b\s+/o:-n", RegexOptions.IgnoreCase)]
    private static partial Regex DescendingDirLoop();

    [GeneratedRegex(@"\bsqlcmd\b.*\s-b\b.*-v\s+tdbName\s*=", RegexOptions.IgnoreCase)]
    private static partial Regex SqlcmdWithPdbName();

    public static RunnerScript Load(string path) =>
        Parse(path, File.ReadAllLines(path, SqlScanner.SqlFileEncoding));

    public static RunnerScript Parse(string path, IEnumerable<string> lines)
    {
        var jumps = new Dictionary<int, string>();
        var steps = new Dictionary<string, RunnerStep>(StringComparer.OrdinalIgnoreCase);

        string? label = null;
        string? folder = null;
        string? next = null;
        var messages = new List<string>();
        bool hasLoop = false;
        bool hasSqlcmd = false;

        void Close()
        {
            if (label is null)
                return;

            if (next is null)
                throw new RunnerScriptException($"{label} has no goto - cannot tell what the bat runs after it.");

            if (folder is not null && !(hasLoop && hasSqlcmd))
                throw new RunnerScriptException(
                    $"{label} cd's into {folder} but does not run the standard "
                    + "'dir %FILENAME%.sql /b /o:-n' + 'sqlcmd -b -v tdbName=' loop. This tool only "
                    + "reproduces that shape; refusing rather than guessing what the bat does there.");

            steps[label] = new RunnerStep(label, folder, next, [.. messages]);
        }

        foreach (string raw in lines)
        {
            string line = raw.TrimEnd();

            if (JumpLine().Match(line) is { Success: true } jump)
            {
                jumps[int.Parse(jump.Groups["n"].Value)] = jump.Groups["label"].Value;
                continue;
            }

            if (InstallLabel().Match(line) is { Success: true } start)
            {
                Close();
                label = start.Groups["label"].Value;
                folder = null;
                next = null;
                messages.Clear();
                hasLoop = hasSqlcmd = false;
                continue;
            }

            if (AnyLabel().IsMatch(line))
            {
                // A check_/exit/end label ends the install section.
                Close();
                label = null;
                continue;
            }

            if (label is null)
                continue;

            if (CdIntoFolder().Match(line) is { Success: true } cd)
                folder ??= cd.Groups["folder"].Value;
            else if (next is null && GotoLine().Match(line) is { Success: true } go)
                next = go.Groups["label"].Value;
            else if (EchoLine().Match(line) is { Success: true } echo && !echo.Groups["text"].Value.Contains("%%F"))
                messages.Add(echo.Groups["text"].Value.Trim());

            hasLoop |= DescendingDirLoop().IsMatch(line);
            hasSqlcmd |= SqlcmdWithPdbName().IsMatch(line);
        }

        Close();

        if (jumps.Count == 0 || steps.Count == 0)
            throw new RunnerScriptException(
                $"{path} does not look like RunUpdates.bat: found {jumps.Count} version jump(s) and "
                + $"{steps.Count} install section(s).");

        return new RunnerScript(path, jumps, steps);
    }

    /// <summary>
    /// The sections the bat walks from <paramref name="label"/> until it reaches "goto end" or
    /// "goto exit", in order. Every section is returned, including those that run nothing, so a
    /// caller can show them rather than skip them silently.
    /// </summary>
    public IReadOnlyList<RunnerStep> ChainFrom(string label)
    {
        var chain = new List<RunnerStep>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string current = label;

        while (!IsTerminal(current))
        {
            if (!Steps.TryGetValue(current, out var step))
                throw new RunnerScriptException($"The bat jumps to '{current}', which is not an install section.");

            if (!seen.Add(current))
                throw new RunnerScriptException($"The bat's chain loops back to {current}.");

            chain.Add(step);
            current = step.Next;
        }

        return chain;
    }

    private static bool IsTerminal(string label) =>
        label.Equals("end", StringComparison.OrdinalIgnoreCase)
        || label.Equals("exit", StringComparison.OrdinalIgnoreCase);
}

internal sealed class RunnerScriptException(string message) : Exception(message);

/// <summary>
/// The order "dir /b /o:-n" lists files in - the order RunUpdates.bat executes a release
/// folder's scripts. Descending, case-insensitive, with "_" sorting BEFORE letters.
///
/// That last point is why this is not simply OrdinalIgnoreCase, which upper-cases and so puts "_"
/// (0x5F) AFTER letters. The difference is real: the runner executes
/// TenantDB_Tables.sql BEFORE TenantDB_Table_Types.sql, and OrdinalIgnoreCase gets that
/// backwards. Comparing lower-cased names ordinally was checked against "dir /o:-n" itself for
/// every (folder, database glob) combination in a large release tree, with no mismatch.
/// </summary>
internal sealed class RunnerFileOrder : IComparer<string>
{
    public static readonly RunnerFileOrder Descending = new();

    public int Compare(string? x, string? y) =>
        string.CompareOrdinal(
            System.IO.Path.GetFileName(y)?.ToLowerInvariant(),
            System.IO.Path.GetFileName(x)?.ToLowerInvariant());

    /// <summary>
    /// The files "dir &lt;pattern&gt; /b /o:-n" would list: runner order, no hidden or system files
    /// (dir omits them without /a), extension exactly as given.
    /// </summary>
    public static IReadOnlyList<string> Files(string folder, string pattern)
    {
        string extension = System.IO.Path.GetExtension(pattern);

        return
        [
            .. Directory.GetFiles(folder, pattern)
                .Where(f => System.IO.Path.GetExtension(f).Equals(extension, StringComparison.OrdinalIgnoreCase))
                .Where(f => (File.GetAttributes(f) & (FileAttributes.Hidden | FileAttributes.System)) == 0)
                .Order(Descending),
        ];
    }
}
