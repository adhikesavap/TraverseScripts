using System.Text;

namespace TraverseScripts;

/// <summary>
/// Open output streams for the sweep's replay categories, one per (database, category).
///
/// Replay content is streamed rather than buffered because a release tree can be hundreds of MB - the
/// StringBuilder-then-WriteAllText approach the module writers use would exhaust memory. A
/// stream is created lazily on first write, so a category with nothing in it produces no file.
/// </summary>
internal sealed class SweepStreams(string outputDirectory, DatabaseTarget[] targets) : IDisposable
{
    private const string Rule = "============================================================================";

    // Byte-exact with the source scripts, and no BOM - sqlcmd mishandles a BOM mid-:r-include.
    // See SqlScanner.SqlFileEncoding: these files are Windows-1252, not UTF-8.
    private static readonly Encoding SqlOut = SqlScanner.SqlFileEncoding;

    private readonly Dictionary<(string Database, SweepCategory Category), StreamWriter> _open = [];

    public void Append(
        string database,
        SweepCategory category,
        string batch,
        string version,
        string sourceFile,
        SqlObjectRef? reference = null,
        bool warnDropsTable = false)
    {
        var writer = Writer(database, category);

        writer.WriteLine();
        writer.WriteLine(reference is null
            ? $"-- {version}  {sourceFile}"
            : $"-- {version}  {sourceFile}  {reference.Qualified}");

        if (warnDropsTable)
        {
            // Left executable on purpose: this batch drops AND redefines a table, so commenting
            // it out would remove the CREATE too and leave no table at all. The drop was correct
            // at its own release; it is only a hazard when replayed onto a database that already
            // holds data. Flagged here and listed in the manifest so it is never a surprise.
            writer.WriteLine("-- !! WARNING: this batch DROPs a real table before redefining it. Replaying it");
            writer.WriteLine("-- !! onto a database that already holds data in that table WILL DESTROY that");
            writer.WriteLine("-- !! data. Left runnable because commenting it out would remove the CREATE as");
            writer.WriteLine("-- !! well. See 'Batches that drop a real table' in Sweep_Manifest.md.");
        }

        // Verbatim. The release scripts' own IF NOT EXISTS / IF COL_LENGTH guards are what make
        // a replay survivable on a database that is already partway forward; rewriting them
        // would change semantics in ways this tool cannot verify.
        writer.WriteLine(batch.TrimEnd());
        writer.WriteLine("GO");
    }

    private StreamWriter Writer(string database, SweepCategory category)
    {
        if (_open.TryGetValue((database, category), out var existing))
            return existing;

        var target = targets.First(t => t.Name == database);
        string dir = Path.Combine(outputDirectory, database);
        Directory.CreateDirectory(dir);

        var writer = new StreamWriter(
            Path.Combine(dir, SweepRouting.FileName(category)), append: false, SqlOut);

        WriteHeader(writer, target, category);
        _open[(database, category)] = writer;

        return writer;
    }

    private static void WriteHeader(StreamWriter writer, DatabaseTarget target, SweepCategory category)
    {
        writer.WriteLine($"/* {Rule}");
        writer.WriteLine($"   {SweepRouting.FileName(category)}");
        writer.WriteLine($"   Database  : {target.Name}");
        writer.WriteLine($"   Generated : {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        writer.WriteLine($"   Run       : {target.RunHint}.");
        writer.WriteLine();

        foreach (var line in Explain(category))
            writer.WriteLine($"   {line}");

        writer.WriteLine($"   {Rule} */");

        WritePreamble(writer, target);
    }

    /// <summary>
    /// REQUIRES SQLCMD MODE, and requires -v dbName. Both are deliberate: the target database is
    /// never baked into the file, so the same bundle can be pointed at a scratch copy, and it
    /// refuses to run at all rather than guessing.
    /// </summary>
    internal static void WritePreamble(StreamWriter writer, DatabaseTarget target)
    {
        writer.WriteLine("-- REQUIRES SQLCMD MODE, and the target database must be passed in:");
        writer.WriteLine($"--   sqlcmd -E -S <server> -v dbName=\"<database>\" -i <thisFile>");
        writer.WriteLine("-- In SSMS: Query > SQLCMD Mode, then set dbName at the top.");
        writer.WriteLine("-- There is no default. Naming no database is an error, not production.");

        foreach (string line in target.Preamble())
            writer.WriteLine(line);
    }

    private static string[] Explain(SweepCategory category) => category switch
    {
        SweepCategory.Tables =>
        [
            "CUMULATIVE REPLAY - every CREATE TABLE and every later ALTER TABLE, in release",
            "order, oldest first. Read top-to-bottom for the current shape.",
            "",
            "These are NOT collapsed to one definition per table, and must not be. A busy database",
            "accumulates hundreds of ALTER TABLE statements across releases; the newest CREATE alone",
            "would be missing every column added since.",
        ],
        SweepCategory.Indexes =>
        [
            "CUMULATIVE REPLAY - index DDL in release order. Additive and guarded in the source.",
        ],
        SweepCategory.Data =>
        [
            "CUMULATIVE REPLAY of the *_Data*.sql release scripts - seed and migration DML,",
            "oldest release first.",
            "",
            "NOT idempotent. These are one-shot migration statements; re-running this file will",
            "produce duplicate-key and constraint errors. Run it once against a given database.",
        ],
        SweepCategory.Superseded =>
        [
            "*** NOT PART OF _RunAll.sql. FOR AUDIT ONLY. ***",
            "",
            "Batches this bundle replaces with its own equivalents:",
            "",
            "  - the DROP guard preceding each CREATE PROCEDURE in the release scripts. The",
            "    collapsed 04-07 files emit their own guard, so these are redundant - and",
            "    REPLAYING THEM WOULD BE DESTRUCTIVE, because they would land in the last file",
            "    to run and drop the procedures just created.",
            "  - per-file USE / SET ANSI_NULLS / SET QUOTED_IDENTIFIER preambles, which every",
            "    output file writes for itself.",
            "",
            "Kept on disk so the coverage count in Sweep_Manifest.md can balance: a batch",
            "silently discarded is a batch you would never know was missing.",
        ],
        SweepCategory.Unclassified =>
        [
            "*** NOT PART OF _RunAll.sql. REVIEW BEFORE RUNNING. ***",
            "",
            "Batches the scanner could not name an object for, emitted verbatim so nothing is",
            "lost. Mostly DML inside *_Procs*.sql and *_Tables*.sql - those files are catch-alls,",
            "holding thousands of INSERTs and UPDATEs alongside their procedures.",
            "",
            "Being here does not mean a batch is broken, only that it could not be routed. It is",
            "excluded from _RunAll.sql because a one-click runner should contain only statements",
            "the tool can vouch for. Any DROP TABLE found here has been commented out.",
        ],
        _ => ["Release batches in order."],
    };

    public void Dispose()
    {
        foreach (var writer in _open.Values)
        {
            writer.Flush();
            writer.Dispose();
        }

        _open.Clear();
    }
}
