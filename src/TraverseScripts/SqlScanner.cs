using System.Text;
using System.Text.RegularExpressions;

namespace TraverseScripts;

/// <summary>What a single GO-delimited batch defines.</summary>
internal sealed record BatchIdentity(SqlObjectKind Kind, IReadOnlyList<SqlObjectRef> Refs, bool WasAlter);

/// <summary>
/// Reads release scripts as GO-delimited batches and works out what each batch defines.
/// Batch-level (rather than line-level) capture matters for tables: it keeps the
/// surrounding "IF NOT EXISTS(...) BEGIN ... END" guard attached to the DDL.
/// </summary>
internal static partial class SqlScanner
{
    /// <summary>
    /// The encoding for ALL .sql I/O, read and written.
    ///
    /// Release scripts written in SSMS on Windows are typically Windows-1252, not UTF-8: a curly
    /// apostrophe in a string literal is the single byte 0x92. StreamReader's UTF-8 default turns
    /// such bytes into replacement characters, so the text is corrupted on the way in and written
    /// back mangled - which surfaces later as "Incorrect syntax near 'Â'".
    ///
    /// Latin1 is chosen over codepage 1252 deliberately: it maps bytes 0x00-0xFF one-to-one onto
    /// U+0000-U+00FF, so read-then-write is byte-exact whatever the true codepage was. That also
    /// matches the deployment runner, which invokes "sqlcmd -i" with no -f and so reads these files
    /// in the client ANSI codepage rather than as UTF-8.
    /// </summary>
    public static readonly Encoding SqlFileEncoding = Encoding.Latin1;

    // One to three dot-separated parts, each optionally bracketed. The first part must start with
    // a letter or underscore, which excludes #temp tables and @table variables for free.
    //
    // Three parts matter: "ALTER TABLE [tenantdb].[dbo].Orders" is legal and does turn up in
    // real scripts. A two-part-only pattern reads that as schema=tenantdb, name=dbo - inventing
    // an object called [tenantdb].[dbo] and a bogus schema to hold it. Parts are captured
    // positionally and mapped by how many appeared, the same approach DependencyDetector
    // already uses for references inside bodies.
    //
    // A properly bracketed part may hold any character but ']'. A word-only pattern truncated
    // [Tenant_Data].[Order-Archive] to "Order", so procedures with a hyphen in
    // their name were reported "not found" although they were defined in TenantDB_Procs.sql, and
    // a view named [Order Summary] was keyed as [Order]. The word-only form
    // stays as the fallback, so a stray unbalanced bracket still reads the way it did before.
    private const string NameFragment =
        @"(?:\[(?<p1>[^\]\r\n]+)\]|\[?(?<p1>[A-Za-z_]\w*)\]?)"
        + @"(?:\s*\.\s*(?:\[(?<p2>[^\]\r\n]+)\]|\[?(?<p2>[A-Za-z_]\w*)\]?))?"
        + @"(?:\s*\.\s*(?:\[(?<p3>[^\]\r\n]+)\]|\[?(?<p3>[A-Za-z_]\w*)\]?))?";

    [GeneratedRegex(@"^[ \t]*(?<verb>CREATE|ALTER)(\s+OR\s+ALTER)?\s+PROC(?:EDURE)?\s+" + NameFragment,
        RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex ProcedureHeader();

    [GeneratedRegex(@"^[ \t]*(?<verb>CREATE|ALTER)(\s+OR\s+ALTER)?\s+FUNCTION\s+" + NameFragment,
        RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex FunctionHeader();

    [GeneratedRegex(@"^[ \t]*CREATE\s+TYPE\s+" + NameFragment,
        RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex TypeHeader();

    [GeneratedRegex(@"^[ \t]*(?<verb>CREATE|ALTER)(\s+OR\s+ALTER)?\s+VIEW\s+" + NameFragment,
        RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex ViewHeader();

    // The object of interest is the table the trigger fires ON, not the trigger's own name,
    // so the trigger is filed under that table. The trigger's own name is still captured -
    // dedup keeps only the newest definition per trigger name.
    [GeneratedRegex(@"^[ \t]*(?<verb>CREATE|ALTER)(\s+OR\s+ALTER)?\s+TRIGGER\s+"
        + @"(?:\[?[A-Za-z_]\w*\]?\s*\.\s*)?\[?(?<trigname>[A-Za-z_]\w*)\]?\s+ON\s+" + NameFragment,
        RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex TriggerHeader();

    /// <summary>The trigger's own name from a trigger batch, or null for other batches.</summary>
    public static string? TriggerName(string batchText)
    {
        var m = TriggerHeader().Match(batchText);
        return m.Success ? m.Groups["trigname"].Value : null;
    }

    /// <summary>
    /// The table a trigger fires ON, or null. Needed because a trigger is keyed by its own name
    /// for collapsing, which loses the table association a table-scoped slice needs.
    /// </summary>
    public static SqlObjectRef? TriggerTable(string batchText)
    {
        var m = TriggerHeader().Match(StripComments(batchText));
        return m.Success ? RefFrom(m) : null;
    }

    // Likewise an index is filed under the table named after ON.
    [GeneratedRegex(@"^[ \t]*CREATE\s+(?:UNIQUE\s+)?(?:CLUSTERED\s+|NONCLUSTERED\s+)?INDEX\s+"
        + @"\[?[A-Za-z_]\w*\]?\s*(?:\r?\n)?\s*ON\s+" + NameFragment,
        RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex IndexHeader();

    [GeneratedRegex(@"^[ \t]*(?<verb>CREATE|ALTER)\s+TABLE\s+" + NameFragment,
        RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex TableHeader();

    [GeneratedRegex(@"^\s*GO\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex BatchSeparator();

    /// <summary>
    /// Yields each GO-delimited batch, without the GO line itself (writers re-add it).
    /// Streams line by line so multi-megabyte release scripts stay cheap.
    ///
    /// A lone GO only separates batches when it is real code. Release scripts routinely comment
    /// out an old drop-and-recreate block wholesale, GO lines and all:
    ///
    ///     /* IF EXISTS (...) DROP TABLE [audit].[OrderAudit]
    ///     GO                              &lt;-- inside the comment
    ///     CREATE TABLE ... */
    ///
    /// Splitting there cuts the comment in half, leaving one batch with an unterminated "/*" and
    /// a later one holding an orphaned "*/". Both then fail on the server with "Missing end
    /// comment mark", and the commented-out DROP looks live to every downstream check. So the
    /// scanner carries block-comment state across lines.
    /// </summary>
    public static IEnumerable<string> ReadBatches(string sqlFile)
    {
        var buffer = new StringBuilder();
        bool inBlockComment = false;

        using var reader = new StreamReader(sqlFile, SqlFileEncoding);

        while (reader.ReadLine() is { } line)
        {
            // A GO inside a block comment is text, not a separator.
            if (!inBlockComment && BatchSeparator().IsMatch(line))
            {
                if (buffer.Length > 0)
                    yield return buffer.ToString();

                buffer.Clear();
                continue;
            }

            TrackBlockComment(line, ref inBlockComment);
            buffer.AppendLine(line);
        }

        if (buffer.Length > 0)
            yield return buffer.ToString();
    }

    /// <summary>
    /// Advances block-comment state across one line.
    ///
    /// The asymmetry here is deliberate and both halves were learned from failures.
    ///
    /// Block-comment state PERSISTS across lines, because release scripts comment out whole
    /// superseded blocks including their GO lines. Without that, the comment gets cut in half and
    /// the server rejects both fragments with "Missing end comment mark".
    ///
    /// String state is tracked but RESET AT EACH LINE. Persisting it was tried first and was worse:
    /// one unbalanced apostrophe - and they are common in scripts - leaves the scanner stuck
    /// "inside a string" for the rest of the file, so nothing splits again and every later
    /// definition is swallowed into one giant batch. The symptom was a procedure resolving to
    /// an older release rather than its true newest one. Dropping string tracking altogether
    /// was worse still: a "/*" inside a string
    /// literal then opens a phantom block comment, which swallowed a whole procedure
    /// and left a live DROP PROCEDURE sitting in the output.
    ///
    /// Per-line tracking gets both: a "/*" inside a literal is ignored, and a stray quote cannot
    /// affect the next line. A genuine string literal spanning a lone GO line would still
    /// mis-split, but no release script does that.
    ///
    /// Nested "/*" is not counted: T-SQL supports nesting but these scripts do not use it, and
    /// treating the first "*/" as the terminator matches how the server parsed these files.
    /// </summary>
    private static void TrackBlockComment(string line, ref bool inBlockComment)
    {
        bool inString = false;

        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            char next = i + 1 < line.Length ? line[i + 1] : '\0';

            if (inBlockComment)
            {
                if (c == '*' && next == '/')
                {
                    inBlockComment = false;
                    i++;
                }

                continue;
            }

            if (inString)
            {
                if (c != '\'')
                    continue;

                // '' is an escaped quote, not the end of the literal.
                if (next == '\'')
                    i++;
                else
                    inString = false;

                continue;
            }

            if (c == '-' && next == '-')
                return;

            if (c == '/' && next == '*')
            {
                inBlockComment = true;
                i++;
            }
            else if (c == '\'')
            {
                inString = true;
            }
        }
    }

    /// <summary>
    /// Classifies a batch by its leading definition.
    ///
    /// Order is deliberate and load-bearing. Procedures come first so a "CREATE TABLE #x"
    /// inside a body is never mistaken for a table definition. Views and triggers come before
    /// tables because their bodies routinely contain FROM/UPDATE/INSERT against real tables,
    /// and indexes come before tables because an index batch names a table after ON.
    ///
    /// Table batches can name more than one object, so all of them are returned.
    /// </summary>
    public static BatchIdentity? Identify(string batchText)
    {
        // Classify on comment-stripped text, but callers still emit the ORIGINAL batch verbatim.
        // Release scripts comment out whole superseded definitions, and without this a
        // block-commented "CREATE VIEW" outranks the live "CREATE INDEX" further down the same
        // batch and the index is silently lost.
        string batch = StripComments(batchText);

        var proc = ProcedureHeader().Match(batch);

        if (proc.Success)
            return Single(SqlObjectKind.Procedure, proc);

        var function = FunctionHeader().Match(batch);

        if (function.Success)
            return Single(SqlObjectKind.Function, function);

        var view = ViewHeader().Match(batch);

        if (view.Success)
            return Single(SqlObjectKind.View, view);

        var trigger = TriggerHeader().Match(batch);

        if (trigger.Success)
            return Single(SqlObjectKind.Trigger, trigger);

        var indexes = IndexHeader().Matches(batch);

        if (indexes.Count > 0)
            return new BatchIdentity(SqlObjectKind.Index, [.. indexes.Select(RefFrom)], WasAlter: false);

        var types = TypeHeader().Matches(batch);

        if (types.Count > 0)
            return new BatchIdentity(SqlObjectKind.TableType, [.. types.Select(RefFrom)], WasAlter: false);

        var tables = TableHeader().Matches(batch);

        if (tables.Count > 0)
        {
            // A batch is treated as a fresh definition only if it contains a CREATE;
            // otherwise it is a modification to be replayed on top of one.
            bool anyCreate = tables.Any(m => m.Groups["verb"].Value.Equals("CREATE", StringComparison.OrdinalIgnoreCase));

            return new BatchIdentity(SqlObjectKind.Table, [.. tables.Select(RefFrom)], WasAlter: !anyCreate);
        }

        return null;
    }

    private static BatchIdentity Single(SqlObjectKind kind, Match m) => new(
        kind,
        [RefFrom(m)],
        m.Groups["verb"].Success
            && m.Groups["verb"].Value.Equals("ALTER", StringComparison.OrdinalIgnoreCase));

    [GeneratedRegex(@"/\*.*?\*/", RegexOptions.Singleline)]
    private static partial Regex BlockComment();

    [GeneratedRegex(@"--[^\r\n]*")]
    private static partial Regex LineComment();

    /// <summary>
    /// Blanks out comments so commented-out DDL is not mistaken for a real definition.
    ///
    /// Identify's regexes are Multiline with no comment awareness, so a block-commented
    /// "CREATE PROCEDURE Foo" whose CREATE sits at column 0 reads as a genuine definition.
    /// String literals are deliberately left alone: a CREATE inside a literal is vanishingly
    /// rare, and stripping literals across multi-megabyte INSERT batches is expensive and
    /// risks unbalancing them.
    /// </summary>
    public static string StripComments(string batchText) =>
        LineComment().Replace(BlockComment().Replace(batchText, " "), " ");

    /// <summary>
    /// Blanks the CONTENTS of string literals, keeping the quotes and the overall length so match
    /// offsets stay meaningful.
    ///
    /// Needed because older release scripts wrap a whole definition in dynamic SQL:
    ///
    ///     EXEC('CREATE PROCEDURE dbo.CloseOrder ... ''text'' ... END')
    ///
    /// Without blanking, the header regex matches the CREATE *inside the literal* and the escaped
    /// text is captured as if it were the definition - doubled quotes, trailing wrapper fragment
    /// and all. Objects emitted that way would not compile. <see cref="TryUnwrapDynamicDefinition"/> recovers the real definition instead.
    /// </summary>
    /// State is reset at every newline, for the same reason <see cref="TrackBlockComment"/> resets
    /// its string state: these scripts are full of unbalanced apostrophes, and a single stray one
    /// would otherwise blank the whole rest of the batch - hiding the real CREATE header and
    /// leaving the dynamic-SQL unwrap to grab unrelated text. That produced procedures whose
    /// captured body referenced parameters it no longer declared ("Must declare the scalar
    /// variable @OrderId"). Per-line scoping cannot propagate.
    public static string BlankStringLiterals(string text)
    {
        var sb = new StringBuilder(text);
        bool inString = false;

        for (int i = 0; i < sb.Length; i++)
        {
            char c = sb[i];

            if (c == '\r' || c == '\n')
            {
                inString = false;
                continue;
            }

            if (!inString)
            {
                if (c == '\'')
                    inString = true;

                continue;
            }

            if (c != '\'')
            {
                sb[i] = ' ';
                continue;
            }

            if (i + 1 < sb.Length && sb[i + 1] == '\'')
            {
                sb[i] = ' ';
                sb[i + 1] = ' ';
                i++;
            }
            else
            {
                inString = false;
            }
        }

        return sb.ToString();
    }

    // Both wrapper forms these scripts actually use:
    //     EXEC('CREATE PROCEDURE ...')
    //     EXEC dbo.sp_executesql @statement = N'CREATE PROCEDURE ...'
    // The second has no parenthesis, which an earlier "EXEC\s*\(" pattern missed entirely - so those
    // definitions silently vanished from the bundle instead of being recovered.
    [GeneratedRegex(@"\bEXEC(?:UTE)?\b[^'\r\n]*'", RegexOptions.IgnoreCase)]
    private static partial Regex DynamicExecOpen();

    /// <summary>
    /// Recovers a definition that the release script wrapped in EXEC('...').
    ///
    /// Returns the unescaped inner SQL when the batch is an EXEC whose literal contains a
    /// CREATE/ALTER of a procedure, function, view or trigger; null otherwise. Unescaping '' to '
    /// is what turns the captured text back into something that actually compiles.
    /// </summary>
    public static string? TryUnwrapDynamicDefinition(string batchText)
    {
        var open = DynamicExecOpen().Match(StripComments(batchText));

        if (!open.Success)
            return null;

        int start = batchText.IndexOf('\'', open.Index);

        if (start < 0)
            return null;

        // Walk to the matching close quote, honouring '' escapes.
        var inner = new StringBuilder();

        for (int i = start + 1; i < batchText.Length; i++)
        {
            if (batchText[i] != '\'')
            {
                inner.Append(batchText[i]);
                continue;
            }

            if (i + 1 < batchText.Length && batchText[i + 1] == '\'')
            {
                inner.Append('\'');
                i++;
                continue;
            }

            break;
        }

        string text = inner.ToString();

        // Only worth returning if it really is a definition.
        return BodyBearing.Any(b => b.Regex().IsMatch(StripComments(text))) ? text : null;
    }

    /// <summary>
    /// True when the batch's first definition header sits INSIDE a dynamic-SQL wrapper, i.e. the
    /// EXEC and its opening quote come before the CREATE.
    ///
    /// This positional test replaced an attempt to blank string literals before matching. Blanking
    /// could not be made to work either way: tracked across the whole batch, one stray apostrophe
    /// blanked everything after it and the real header vanished; reset per line, multi-line
    /// literals stopped being blanked and escaped text was captured again. Comparing two offsets
    /// has neither failure mode.
    /// </summary>
    public static bool DefinitionIsInsideDynamicSql(string batchText)
    {
        string text = StripComments(batchText);

        int header = BodyBearing
            .Select(b => b.Regex().Match(text))
            .Where(m => m.Success)
            .Select(m => m.Index)
            .DefaultIfEmpty(-1)
            .Min();

        if (header < 0)
            return false;

        var open = DynamicExecOpen().Match(text);

        return open.Success && open.Index < header;
    }

    /// <summary>One object a batch defines, for the sweep's per-category routing.</summary>
    public sealed record BatchObject(SqlObjectKind Kind, SqlObjectRef Ref, bool WasAlter);

    /// <summary>
    /// Every object a batch defines - the sweep's classifier, where losing a definition means
    /// losing it from the bundle entirely.
    ///
    /// Differs from <see cref="Identify"/> in two ways that only matter when sweeping
    /// everything rather than hunting named procedures:
    ///
    ///   1. Comments are stripped before matching, so commented-out DDL is not counted.
    ///   2. A batch can yield more than one object. Procedures, functions, views and triggers
    ///      carry BODIES, and a body routinely contains "CREATE TABLE #x" or "FROM Customers" -
    ///      so once such a header is seen, nothing after it is a definition. Anything defined
    ///      BEFORE it (e.g. a CREATE TYPE sharing the batch) is real and is kept. That is what
    ///      stops "CREATE TYPE ... CREATE PROCEDURE" in one batch from losing the type.
    /// </summary>
    public static IReadOnlyList<BatchObject> IdentifyAll(string batchText)
    {
        string text = StripComments(batchText);
        var found = new List<BatchObject>();

        // The first body-bearing definition; everything past it is body, not DDL.
        int bodyStart = int.MaxValue;

        foreach (var (kind, regex) in BodyBearing)
        {
            var m = regex().Match(text);

            if (!m.Success)
                continue;

            if (m.Index < bodyStart)
            {
                bodyStart = m.Index;
                found.Clear();
                found.Add(new BatchObject(kind, RefForSweep(kind, m), IsAlter(m)));
            }
        }

        // Bodyless DDL can legitimately appear several times in one batch.
        AddAll(found, TypeHeader().Matches(text), SqlObjectKind.TableType, bodyStart);
        AddAll(found, IndexHeader().Matches(text), SqlObjectKind.Index, bodyStart);
        AddAll(found, TableHeader().Matches(text), SqlObjectKind.Table, bodyStart);

        return found;
    }

    private static readonly (SqlObjectKind Kind, Func<Regex> Regex)[] BodyBearing =
    [
        (SqlObjectKind.Procedure, ProcedureHeader),
        (SqlObjectKind.Function, FunctionHeader),
        (SqlObjectKind.View, ViewHeader),
        (SqlObjectKind.Trigger, TriggerHeader),
    ];

    private static void AddAll(
        List<BatchObject> found,
        MatchCollection matches,
        SqlObjectKind kind,
        int bodyStart)
    {
        foreach (var m in matches.Cast<Match>().Where(m => m.Index < bodyStart))
            found.Add(new BatchObject(kind, RefFrom(m), IsAlter(m)));
    }

    /// <summary>
    /// The object a sweep should key on. Identical to <see cref="RefFrom"/> except for triggers:
    /// there, RefFrom deliberately returns the TABLE the trigger fires on, because module mode
    /// files triggers under their table. A sweep must key on the trigger's OWN name instead -
    /// one table can carry several triggers, and keying on the table would collapse them into
    /// one and lose the rest. The schema comes from the table, which is where triggers live.
    /// </summary>
    private static SqlObjectRef RefForSweep(SqlObjectKind kind, Match m) =>
        kind == SqlObjectKind.Trigger && m.Groups["trigname"].Success
            ? new(RefFrom(m).Schema, m.Groups["trigname"].Value)
            : RefFrom(m);

    private static bool IsAlter(Match m) =>
        m.Groups["verb"].Success
        && m.Groups["verb"].Value.Equals("ALTER", StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"\bDROP\s+(PROC(?:EDURE)?|FUNCTION|VIEW|TRIGGER)\b", RegexOptions.IgnoreCase)]
    private static partial Regex DropCodeObject();

    [GeneratedRegex(@"\b(INSERT|UPDATE|DELETE|MERGE|GRANT|REVOKE|DENY|EXEC(?:UTE)?|CREATE|ALTER|TRUNCATE)\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex ChangesSomething();

    [GeneratedRegex(@"^\s*(USE\s+\S+|SET\s+(ANSI_NULLS|QUOTED_IDENTIFIER)\s+(ON|OFF)\s*;?)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex SessionPreamble();

    [GeneratedRegex(@"^\s*DROP\s+TABLE\b(?<rest>[^\r\n]*)",
        RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex DropTable();

    /// <summary>
    /// True when a batch is made redundant by the sweep's own output and must NOT be replayed.
    ///
    /// Two shapes qualify:
    ///
    ///   The DROP guard that precedes almost every CREATE PROCEDURE in the release scripts.
    ///   These are the single largest group of unclassifiable batches, and replaying
    ///   them would be actively destructive: the guards land in the last file to run, so a
    ///   bundle would create every procedure and then drop most of them again. The collapsed
    ///   procedure/function/view/trigger files emit their own guard, so these are superseded.
    ///
    ///   Per-file USE / SET ANSI_NULLS / SET QUOTED_IDENTIFIER preambles, which every output
    ///   file already writes for itself. Only those two SET options are matched - SET
    ///   IDENTITY_INSERT and friends are real statements that INSERTs depend on.
    /// </summary>
    public static bool IsSupersededPreambleOrGuard(string batchText)
    {
        string text = StripComments(batchText);

        if (string.IsNullOrWhiteSpace(text))
            return true;

        // Strip the preamble lines, then see whether anything of substance is left.
        string rest = SessionPreamble().Replace(text, " ");

        if (string.IsNullOrWhiteSpace(rest))
            return true;

        // A guard drops a code object and changes nothing else. ChangesSomething covers
        // CREATE/ALTER too, so a batch that drops AND redefines is not treated as a guard.
        return DropCodeObject().IsMatch(rest) && !ChangesSomething().IsMatch(rest);
    }

    /// <summary>
    /// True when a batch drops a real table. Temp tables are excluded - "DROP TABLE #x" only
    /// runs inside a body and destroys nothing.
    ///
    /// These need neutralising in sweep output. A DROP TABLE was deliberate at the release that
    /// shipped it, but the sweep groups by category rather than by release, so it would execute
    /// after every table had been built - destroying data instead of migrating it.
    /// </summary>
    public static bool DropsRealTable(string batchText) =>
        DropTable().Matches(StripComments(batchText)).Any(m => !m.Groups["rest"].Value.Contains('#'));

    /// <summary>
    /// Removes a self-referential database qualifier so the statement obeys USE.
    ///
    /// This is the one place the sweep does NOT emit a batch verbatim, and it is a safety fix
    /// rather than a cosmetic one. Release scripts sometimes fully qualify their own objects:
    ///
    ///     alter table [tenantdb].[dbo].Orders alter column Status ...
    ///
    /// A three-part name binds to the database it names and ignores USE entirely, so a bundle
    /// pointed at a scratch copy would silently reach across and modify the real database - which
    /// is exactly the failure to avoid while testing: a live table can be altered by a run whose
    /// USE named a scratch database.
    ///
    /// Only the target's OWN database names are stripped. A qualifier naming a DIFFERENT database
    /// is a genuine cross-database reference and is left alone: rewriting it would silently
    /// repoint it at the wrong database, which is worse than the problem being solved.
    /// </summary>
    public static string StripSelfDatabaseQualifier(string batchText, IEnumerable<string> ownNames, out int stripped)
    {
        stripped = 0;

        foreach (string name in ownNames)
        {
            string escaped = Regex.Escape(name);

            // db..object  ->  object      (the "default schema" two-dot form)
            var twoDot = new Regex($@"\[?{escaped}\]?\s*\.\s*\.\s*(?=\[?[A-Za-z_])", RegexOptions.IgnoreCase);
            batchText = Count(twoDot, batchText, ref stripped);

            // db.schema.object  ->  schema.object
            var threePart = new Regex(
                $@"\[?{escaped}\]?\s*\.\s*(?=\[?[A-Za-z_]\w*\]?\s*\.\s*\[?[A-Za-z_])", RegexOptions.IgnoreCase);
            batchText = Count(threePart, batchText, ref stripped);
        }

        return batchText;

        static string Count(Regex re, string text, ref int total)
        {
            int n = re.Matches(text).Count;

            if (n == 0)
                return text;

            total += n;
            return re.Replace(text, string.Empty);
        }
    }

    /// <summary>
    /// Database qualifiers still present after self-references were stripped - genuine
    /// cross-database references, reported rather than rewritten.
    /// </summary>
    public static IEnumerable<string> ForeignDatabaseQualifiers(string batchText, IEnumerable<string> knownDatabases)
    {
        string text = StripComments(batchText);

        foreach (string name in knownDatabases)
        {
            var re = new Regex(
                $@"\[?{Regex.Escape(name)}\]?\s*\.\s*\.?\s*\[?[A-Za-z_]\w*\]?\s*\.?", RegexOptions.IgnoreCase);

            if (re.IsMatch(text))
                yield return name;
        }
    }

    /// <summary>True when the schema had to be guessed because the DDL header omitted it.</summary>
    public static bool SchemaWasInferred(SqlObjectRef reference, string batchText) =>
        reference.Schema.Equals("dbo", StringComparison.OrdinalIgnoreCase)
        && !StripComments(batchText).Contains("dbo", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Rewrites the leading CREATE / ALTER / CREATE OR ALTER of a definition to the verb the
    /// caller wants, normalising the object name to bracketed two-part form.
    ///
    /// Callers pass "CREATE OR ALTER". It is a single atomic statement: if the body fails to
    /// compile, the object already on the server is left exactly as it was. The previous approach
    /// emitted "DROP ... GO ... CREATE", which is two batches - so a CREATE that failed to compile
    /// left the object DELETED on a live database - which is why nothing here drops anything
    /// any more.
    ///
    /// Requires SQL Server 2016 SP1 or later.
    /// </summary>
    public static string NormalizeProcedure(string batchText, string verb = CreateOrAlter) =>
        ProcedureHeader().Replace(
            batchText,
            m => $"{verb} PROCEDURE " + RefFrom(m).Qualified,
            count: 1);

    /// <summary>The atomic, non-destructive form. See <see cref="NormalizeProcedure"/>.</summary>
    public const string CreateOrAlter = "CREATE OR ALTER";

    /// <summary>As <see cref="NormalizeProcedure"/>, for functions.</summary>
    public static string NormalizeFunction(string batchText, string verb = CreateOrAlter) =>
        FunctionHeader().Replace(
            batchText,
            m => $"{verb} FUNCTION " + RefFrom(m).Qualified,
            count: 1);

    /// <summary>
    /// As <see cref="NormalizeProcedure"/>, for triggers. The trigger header carries an ON clause,
    /// so only the leading verb is rewritten rather than the whole matched span.
    /// </summary>
    public static string NormalizeTrigger(string batchText, string verb = CreateOrAlter) =>
        TriggerHeader().Replace(
            batchText,
            m => Regex.Replace(
                m.Value,
                @"^[ \t]*(CREATE\s+OR\s+ALTER|CREATE|ALTER)",
                verb,
                RegexOptions.IgnoreCase),
            count: 1);

    /// <summary>As <see cref="NormalizeProcedure"/>, for views.</summary>
    public static string NormalizeView(string batchText, string verb = CreateOrAlter) =>
        ViewHeader().Replace(
            batchText,
            m => $"{verb} VIEW " + RefFrom(m).Qualified,
            count: 1);

    /// <summary>
    /// Maps the positional name parts onto schema + name.
    ///
    ///   db.schema.name -> schema, name   (the database part is dropped: these scripts only ever
    ///                                     qualify with their own database, and the batch text is
    ///                                     emitted verbatim so the qualification still executes)
    ///   schema.name    -> schema, name
    ///   name           -> dbo, name      (a guess - see SchemaWasInferred)
    /// </summary>
    private static SqlObjectRef RefFrom(Match m)
    {
        string p1 = m.Groups["p1"].Value;
        string p2 = m.Groups["p2"].Success ? m.Groups["p2"].Value : string.Empty;
        string p3 = m.Groups["p3"].Success ? m.Groups["p3"].Value : string.Empty;

        return p3.Length > 0 ? new(p2, p3)
            : p2.Length > 0 ? new(p1, p2)
            : new("dbo", p1);
    }

    // Bracketed parts may hold any character but ']', matching NameFragment - otherwise the guard
    // for a hyphenated procedure names a truncated one and its release note is never found.
    [GeneratedRegex(@"^[ \t]*DROP\s+PROC(?:EDURE)?\s+(?:(?:\[(?<schema>[^\]\r\n]+)\]|\[?(?<schema>[A-Za-z_]\w*)\]?)\s*\.\s*)?(?:\[(?<name>[^\]\r\n]+)\]|\[?(?<name>[A-Za-z_]\w*)\]?)",
        RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex DropProcedure();

    [GeneratedRegex(@"\bsp_executesql\b|\bEXEC(?:UTE)?\s*\(", RegexOptions.IgnoreCase)]
    private static partial Regex DynamicSql();

    [GeneratedRegex(@"#(?<num>\d{3,6})")]
    private static partial Regex TicketNumber();

    /// <summary>True if this batch drops the named procedure - i.e. it is that proc's guard.</summary>
    public static bool DropsProcedure(string batchText, string procName) =>
        DropProcedure().Matches(batchText)
            .Any(m => m.Groups["name"].Value.Equals(procName, StringComparison.OrdinalIgnoreCase));

    /// <summary>The body builds SQL as strings, so its dependency list cannot be trusted.</summary>
    public static bool UsesDynamicSql(string batchText) => DynamicSql().IsMatch(batchText);

    /// <summary>Distinct ticket numbers referenced in a comment block, in order.</summary>
    public static IReadOnlyList<string> Tickets(string text) =>
        [.. TicketNumber().Matches(text).Select(m => "#" + m.Groups["num"].Value).Distinct(StringComparer.Ordinal)];

    /// <summary>
    /// Pulls just the "CREATE TYPE ... AS TABLE ( ... )" statement out of a batch, discarding
    /// whatever guard the release script wrapped it in.
    ///
    /// Necessary because those guards are wildly inconsistent - some batches DROP the type
    /// first, some use IF NOT EXISTS, some wrap in BEGIN/END, some are bare. Re-emitting them
    /// verbatim produced double-drops and "type already exists" errors. The caller applies one
    /// consistent guard instead. Parentheses are balanced rather than regex-matched so nested
    /// "(max)" and "numeric(18, 2)" column types cannot terminate the match early.
    ///
    /// Only LIVE CODE counts, via SqlLexer - for the header, the opening "(" and every ")" after
    /// it. Counting raw characters let a ")" inside a "--" comment close the column list:
    /// a table type with "--(surrogate key))" as a trailing comment was cut there, losing
    /// most of its columns, and the ";" the writers append then landed inside the comment -
    /// "Incorrect syntax near PRINT". The returned text is still the original,
    /// comments included; it now always ends on the live ")".
    /// </summary>
    public static string? ExtractCreateType(string batchText)
    {
        string code = SqlLexer.Mask(batchText, blankStrings: false);
        var m = TypeHeader().Match(code);

        if (!m.Success)
            return null;

        int open = code.IndexOf('(', m.Index);

        if (open < 0)
            return null;

        int close = SqlLexer.MatchingParen(batchText, open);

        return close < 0 ? null : batchText[m.Index..(close + 1)].Trim();
    }

    /// <summary>
    /// The leading comment lines of a batch - the release note attached to a DROP guard.
    /// Stops at the first line of real SQL so guard code is not mistaken for prose.
    /// </summary>
    public static string? LeadingComments(string batchText)
    {
        var kept = new List<string>();

        foreach (var raw in batchText.Split('\n'))
        {
            string line = raw.TrimEnd('\r').TrimEnd();
            string trimmed = line.TrimStart();

            if (trimmed.Length == 0)
            {
                // Blank lines inside a comment block are kept; leading ones are not.
                if (kept.Count > 0)
                    kept.Add(string.Empty);

                continue;
            }

            if (!trimmed.StartsWith("--"))
                break;

            kept.Add(line);
        }

        while (kept.Count > 0 && kept[^1].Length == 0)
            kept.RemoveAt(kept.Count - 1);

        return kept.Count > 0 ? string.Join(Environment.NewLine, kept) : null;
    }
}
