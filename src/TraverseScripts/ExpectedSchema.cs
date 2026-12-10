using System.Text.RegularExpressions;

namespace TraverseScripts;

/// <summary>A schema-qualified name as a case-insensitive key: "Tenant_Data.Orders".</summary>
internal static class ObjectKey
{
    public static string Of(string schema, string name) => $"{schema}.{name}";

    public static readonly StringComparer Comparer = StringComparer.OrdinalIgnoreCase;
}

/// <summary>The newest release definition of one code object, as the sweep bundle holds it.</summary>
internal sealed record ExpectedModule(string Kind, string Schema, string Name, string Release, string Normalized);

/// <summary>
/// What the release history says a tenant database should contain, read from a sweep bundle's
/// TenantDB folder. Code objects and table types are exact (the newest release definition);
/// tables and columns are a static REPLAY of every CREATE/ALTER/DROP TABLE in 02_Tables.sql and
/// are approximate - see <see cref="TableReplay"/>.
/// </summary>
internal sealed partial class ExpectedSchema
{
    public Dictionary<string, ExpectedModule> Modules { get; } = new(ObjectKey.Comparer);

    /// <summary>Type -> column names in order. Null columns = the CREATE TYPE could not be isolated.</summary>
    public Dictionary<string, (string Release, List<string>? Columns)> TableTypes { get; } = new(ObjectKey.Comparer);

    public TableReplay Tables { get; } = new();

    /// <summary>
    /// Code objects and types whose newest definition was followed by a DROP in a LATER release -
    /// e.g. a procedure created in v01.00.0002 and dropped in v01.00.0003.
    /// The sweep collapses to the newest definition and keeps them; the release history says they
    /// should be gone. Key -> the release that dropped it.
    /// </summary>
    public Dictionary<string, string> DroppedLater { get; } = new(ObjectKey.Comparer);

    // The per-batch header SweepStreams writes: "-- v01.00.0003  TenantDB_Procs.sql".
    [GeneratedRegex(@"^-- (?<ver>v\d{2}\.\d{2}\.\d{4})  ", RegexOptions.Multiline)]
    private static partial Regex StreamHeader();

    [GeneratedRegex(@"\bDROP\s+(?:PROC(?:EDURE)?|FUNCTION|VIEW|TRIGGER|TYPE)\s+(?:IF\s+EXISTS\s+)?(?<name>(?:\[[^\]\r\n]+\]|[A-Za-z_][\w$#@]*)(?:\s*\.\s*(?:\[[^\]\r\n]+\]|[A-Za-z_][\w$#@]*))?)",
        RegexOptions.IgnoreCase)]
    private static partial Regex DropCodeObject();

    // The banner every collapsed object in 01/04-07 is written with (ScriptWriter.WriteCollapsedObject):
    //   /* =====...
    //      Procedure : [schema].[name]
    //      Source    : v01.00.0003  (TenantDB_Procs.sql)
    [GeneratedRegex(@"^/\* =+\r?\n   (?<kind>\w+)\s*:\s*\[(?<schema>[^\]]+)\]\.\[(?<name>[^\]]+)\]\r?\n   Source\s*:\s*(?<ver>\S+)",
        RegexOptions.Multiline)]
    private static partial Regex Banner();

    public static ExpectedSchema FromBundle(string tenantDbFolder, IReadOnlyList<string> ownDatabaseNames)
    {
        var expected = new ExpectedSchema();

        foreach (string file in (string[])["04_Functions.sql", "05_Views.sql", "06_Procedures.sql", "07_Triggers.sql"])
        {
            string path = Path.Combine(tenantDbFolder, file);

            if (!File.Exists(path))
                continue;

            foreach (var (kind, schema, name, release, body) in Objects(File.ReadAllText(path, SqlScanner.SqlFileEncoding)))
            {
                expected.Modules[ObjectKey.Of(schema, name)] = new ExpectedModule(
                    kind, schema, name, release, DefinitionNormalizer.Normalize(body, ownDatabaseNames));
            }
        }

        string types = Path.Combine(tenantDbFolder, "01_TableTypes.sql");

        if (File.Exists(types))
        {
            foreach (var (_, schema, name, release, body) in Objects(File.ReadAllText(types, SqlScanner.SqlFileEncoding)))
            {
                string? create = SqlScanner.ExtractCreateType(body);
                expected.TableTypes[ObjectKey.Of(schema, name)] = (release, create is null ? null : ColumnList.OfCreateType(create));
            }
        }

        string tables = Path.Combine(tenantDbFolder, "02_Tables.sql");

        if (File.Exists(tables))
        {
            foreach (string batch in SqlScanner.ReadBatches(tables))
                expected.Tables.Apply(batch);
        }

        expected.RemoveObjectsDroppedLater(tenantDbFolder);
        return expected;
    }

    /// <summary>
    /// Standalone DROPs land in 98_Superseded.sql (procedure/function/view/trigger guards and
    /// removals) or 99_Unclassified.sql (DROP TYPE), each batch headed by its release. An object
    /// dropped in a release STRICTLY LATER than its newest definition is not expected to exist; a
    /// drop in the same release is the guard in front of that very definition.
    /// </summary>
    private void RemoveObjectsDroppedLater(string tenantDbFolder)
    {
        var lastDrop = new Dictionary<string, string>(ObjectKey.Comparer);

        foreach (string file in (string[])["98_Superseded.sql", "99_Unclassified.sql"])
        {
            string path = Path.Combine(tenantDbFolder, file);

            if (!File.Exists(path))
                continue;

            foreach (string batch in SqlScanner.ReadBatches(path))
            {
                if (StreamHeader().Match(batch) is not { Success: true } header)
                    continue;

                string release = header.Groups["ver"].Value;
                string code = SqlLexer.Mask(batch, blankStrings: true);

                foreach (Match m in DropCodeObject().Matches(code))
                {
                    string[] parts = Regex.Split(batch.Substring(m.Groups["name"].Index, m.Groups["name"].Length), @"\s*\.\s*")
                        .Select(p => p.Trim('[', ']'))
                        .ToArray();
                    string key = parts.Length == 2 ? ObjectKey.Of(parts[0], parts[1]) : ObjectKey.Of("dbo", parts[0]);

                    if (!lastDrop.TryGetValue(key, out string? known) || string.CompareOrdinal(release, known) > 0)
                        lastDrop[key] = release;
                }
            }
        }

        foreach (var (key, module) in Modules.ToList())
        {
            if (lastDrop.TryGetValue(key, out string? dropped) && string.CompareOrdinal(dropped, module.Release) > 0)
            {
                Modules.Remove(key);
                DroppedLater[key] = dropped;
            }
        }

        foreach (var (key, (release, _)) in TableTypes.ToList())
        {
            if (lastDrop.TryGetValue(key, out string? dropped) && string.CompareOrdinal(dropped, release) > 0)
            {
                TableTypes.Remove(key);
                DroppedLater[key] = dropped;
            }
        }
    }

    private static IEnumerable<(string Kind, string Schema, string Name, string Release, string Body)> Objects(string text)
    {
        var banners = Banner().Matches(text);

        for (int i = 0; i < banners.Count; i++)
        {
            var m = banners[i];
            int end = i + 1 < banners.Count ? banners[i + 1].Index : text.Length;

            yield return (m.Groups["kind"].Value, m.Groups["schema"].Value, m.Groups["name"].Value,
                m.Groups["ver"].Value, text[m.Index..end]);
        }
    }
}

/// <summary>
/// Normalises a module definition so a bundle copy and sys.sql_modules can be compared. The SAME
/// rules as Check-Drift.ps1's Get-NormalizedDefinition - both tools must agree on what "different"
/// means, and those rules were tuned against real drift:
///   - strip self-referential database qualifiers (the sweep strips them; the server kept them)
///   - start at the first CREATE/ALTER header, dropping banners and leading ticket comments
///   - canonical verb and keyword: CREATE OR ALTER / ALTER -> CREATE, PROC -> PROCEDURE
///   - drop [ ] and collapse whitespace; drop a trailing GO; compare upper-cased
/// </summary>
internal static partial class DefinitionNormalizer
{
    [GeneratedRegex(@"\b(CREATE\s+OR\s+ALTER|CREATE|ALTER)\s+(PROC(?:EDURE)?|FUNCTION|VIEW|TRIGGER)\b",
        RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Verb();

    [GeneratedRegex(@"\bCREATE\s+PROC\b(?!EDURE)", RegexOptions.IgnoreCase)]
    private static partial Regex ShortProc();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"\s*\bGO\b\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex TrailingGo();

    public static string Normalize(string? text, IReadOnlyList<string> ownDatabaseNames)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;

        text = SqlScanner.StripSelfDatabaseQualifier(text, ownDatabaseNames, out _);

        var header = Verb().Match(text);

        if (header.Success)
            text = text[header.Index..];

        text = Verb().Replace(text, "CREATE $2");
        text = ShortProc().Replace(text, "CREATE PROCEDURE");
        text = text.Replace("[", string.Empty).Replace("]", string.Empty);
        text = Whitespace().Replace(text, " ");
        text = TrailingGo().Replace(text.Trim(), string.Empty);

        return text.Trim().ToUpperInvariant();
    }
}

/// <summary>Column names out of a parenthesised column list, using live code only.</summary>
internal static class ColumnList
{
    // Items in a CREATE TABLE / CREATE TYPE list that are not columns.
    private static readonly HashSet<string> NotColumns = new(StringComparer.OrdinalIgnoreCase)
    {
        "CONSTRAINT", "PRIMARY", "UNIQUE", "FOREIGN", "CHECK", "INDEX", "PERIOD",
    };

    public static List<string>? OfCreateType(string createStatement)
    {
        string code = SqlLexer.Mask(createStatement, blankStrings: true);
        int open = code.IndexOf('(');
        return open < 0 ? null : Between(createStatement, code, open);
    }

    /// <summary>Column names in the list opened at <paramref name="open"/>; null if it never closes.</summary>
    public static List<string>? Between(string text, string code, int open)
    {
        int close = SqlLexer.MatchingParen(text, open);

        if (close < 0)
            return null;

        var names = new List<string>();
        int depth = 0;
        int itemStart = open + 1;

        for (int i = open + 1; i <= close; i++)
        {
            char c = code[i];

            if (c == '(')
            {
                depth++;
            }
            else if (c == ')' && depth > 0)
            {
                depth--;
            }
            else if ((c == ',' && depth == 0) || i == close)
            {
                if (FirstIdentifier(text, code, itemStart, i) is { } name && !NotColumns.Contains(name))
                    names.Add(name);

                itemStart = i + 1;
            }
        }

        return names;
    }

    /// <summary>The first identifier in [start, end): a [bracketed] name or a plain word.</summary>
    public static string? FirstIdentifier(string text, string code, int start, int end)
    {
        int i = start;

        while (i < end && char.IsWhiteSpace(code[i]))
            i++;

        if (i >= end)
            return null;

        if (text[i] == '[')
        {
            int close = text.IndexOf(']', i + 1);
            return close > i && close < end ? text[(i + 1)..close] : null;
        }

        int j = i;

        while (j < end && (char.IsLetterOrDigit(code[j]) || code[j] is '_' or '@' or '#' or '$'))
            j++;

        return j > i ? text[i..j] : null;
    }
}

/// <summary>
/// Replays table DDL statically, oldest first, into schema.table -> columns:
///   CREATE TABLE t (...)          adds t with its columns, unless t already exists (a guarded
///                                 CREATE on an existing table does nothing; an unguarded one fails)
///   DROP TABLE t                  removes t
///   ALTER TABLE t ADD c ..., d    adds columns (constraints are not columns)
///   ALTER TABLE t DROP COLUMN c   removes columns
///   EXEC sp_rename 't.c','d','COLUMN' / sp_rename 's.t','u'   renames
/// in the order they appear in each batch.
///
/// APPROXIMATE, and reported as such. It cannot see DDL built in dynamic SQL, SELECT ... INTO,
/// or IF branches that did not run on a given database; it treats every statement as executed.
/// It is good at the question that matters after a deployment - "is a column some release adds
/// missing here?" - and will over-report EXTRA columns wherever a column was added out of band.
/// </summary>
internal sealed partial class TableReplay
{
    private const string Name =
        @"(?:\[[^\]\r\n]+\]|[A-Za-z_#@][\w#@$]*)(?:\s*\.\s*(?:\[[^\]\r\n]+\]|[A-Za-z_][\w@$#]*)){0,2}";

    public Dictionary<string, List<string>> Tables { get; } = new(ObjectKey.Comparer);

    [GeneratedRegex(@"\bCREATE\s+TABLE\s+(?<name>" + Name + @")\s*\(", RegexOptions.IgnoreCase)]
    private static partial Regex CreateTable();

    [GeneratedRegex(@"\bDROP\s+TABLE\s+(?:IF\s+EXISTS\s+)?(?<name>" + Name + @")", RegexOptions.IgnoreCase)]
    private static partial Regex DropTable();

    [GeneratedRegex(@"\bALTER\s+TABLE\s+(?<name>" + Name + @")\s+(?:WITH\s+(?:NO)?CHECK\s+)?ADD\b", RegexOptions.IgnoreCase)]
    private static partial Regex AlterAdd();

    [GeneratedRegex(@"\bALTER\s+TABLE\s+(?<name>" + Name + @")\s+DROP\s+COLUMN\s+(?:IF\s+EXISTS\s+)?", RegexOptions.IgnoreCase)]
    private static partial Regex AlterDropColumn();

    [GeneratedRegex(@"\bsp_rename\s+(?:@objname\s*=\s*)?N?'(?<old>[^']+)'\s*,\s*(?:@newname\s*=\s*)?N?'(?<new>[^']+)'(?:\s*,\s*(?:@objtype\s*=\s*)?N?'(?<type>[^']+)')?",
        RegexOptions.IgnoreCase)]
    private static partial Regex Rename();

    // A word at depth 0 that starts a new statement ends an ALTER TABLE ... ADD list.
    private static readonly HashSet<string> StatementStart = new(StringComparer.OrdinalIgnoreCase)
    {
        "IF", "ELSE", "BEGIN", "END", "ALTER", "CREATE", "DROP", "INSERT", "UPDATE", "DELETE", "SELECT",
        "EXEC", "EXECUTE", "PRINT", "SET", "DECLARE", "WHILE", "RETURN", "MERGE", "TRUNCATE", "GRANT", "GO",
    };

    public void Apply(string batch)
    {
        string code = SqlLexer.Mask(batch, blankStrings: true);
        string noComments = SqlLexer.Mask(batch, blankStrings: false);

        var events = new List<(int Position, Action Apply)>();

        foreach (Match m in CreateTable().Matches(code))
        {
            if (Key(batch, m.Groups["name"]) is not { } key)
                continue;

            int open = m.Index + m.Length - 1;
            events.Add((m.Index, () =>
            {
                if (!Tables.ContainsKey(key) && ColumnList.Between(batch, code, open) is { } columns)
                    Tables[key] = columns;
            }));
        }

        foreach (Match m in DropTable().Matches(code))
        {
            if (Key(batch, m.Groups["name"]) is { } key)
                events.Add((m.Index, () => Tables.Remove(key)));
        }

        foreach (Match m in AlterAdd().Matches(code))
        {
            if (Key(batch, m.Groups["name"]) is not { } key)
                continue;

            var added = AddedColumns(batch, code, m.Index + m.Length);
            events.Add((m.Index, () =>
            {
                if (Tables.TryGetValue(key, out var columns))
                    columns.AddRange(added.Where(a => !columns.Contains(a, StringComparer.OrdinalIgnoreCase)));
            }));
        }

        foreach (Match m in AlterDropColumn().Matches(code))
        {
            if (Key(batch, m.Groups["name"]) is not { } key)
                continue;

            var dropped = DroppedColumns(batch, code, m.Index + m.Length);
            events.Add((m.Index, () =>
            {
                if (Tables.TryGetValue(key, out var columns))
                    columns.RemoveAll(c => dropped.Contains(c, StringComparer.OrdinalIgnoreCase));
            }));
        }

        foreach (Match m in Rename().Matches(noComments))
            events.Add((m.Index, () => ApplyRename(m.Groups["old"].Value, m.Groups["new"].Value, m.Groups["type"].Value)));

        foreach (var (_, apply) in events.OrderBy(e => e.Position))
            apply();
    }

    private void ApplyRename(string oldName, string newName, string type)
    {
        string[] parts = oldName.Replace("[", string.Empty).Replace("]", string.Empty).Split('.');

        if (type.Equals("COLUMN", StringComparison.OrdinalIgnoreCase) && parts.Length >= 2)
        {
            string table = parts.Length >= 3 ? ObjectKey.Of(parts[^3], parts[^2]) : ObjectKey.Of("dbo", parts[^2]);

            if (Tables.TryGetValue(table, out var columns))
            {
                int i = columns.FindIndex(c => c.Equals(parts[^1], StringComparison.OrdinalIgnoreCase));

                if (i >= 0)
                    columns[i] = newName.Trim('[', ']');
            }

            return;
        }

        if (type.Length == 0 || type.Equals("OBJECT", StringComparison.OrdinalIgnoreCase))
        {
            string schema = parts.Length >= 2 ? parts[^2] : "dbo";
            string from = ObjectKey.Of(schema, parts[^1]);

            // Only when it names a table we know - sp_rename also renames constraints and indexes.
            if (Tables.Remove(from, out var columns))
                Tables[ObjectKey.Of(schema, newName.Trim('[', ']'))] = columns;
        }
    }

    private static List<string> AddedColumns(string text, string code, int start) =>
        [.. ListItems(text, code, start).Where(name => !IsConstraintItem(name))];

    private static List<string> DroppedColumns(string text, string code, int start) =>
        [.. ListItems(text, code, start)];

    /// <summary>
    /// The first identifier of each depth-0, comma-separated item from <paramref name="start"/>
    /// until the statement ends: a ';', an unmatched ')', the end of the batch, or a word that
    /// starts a new statement (any word of an item but its first).
    /// </summary>
    private static List<string> ListItems(string text, string code, int start)
    {
        var names = new List<string>();
        int depth = 0;
        int itemStart = start;

        for (int i = start; i <= code.Length; i++)
        {
            char c = i < code.Length ? code[i] : ';';

            if (c == '(')
            {
                depth++;
                continue;
            }

            if (c == ')' && --depth >= 0)
                continue;

            bool end = c is ';' or ')'
                || (depth == 0 && i > itemStart && StartsStatement(code, i) && !IsFirstWord(code, itemStart, i));

            if (end || (depth == 0 && c == ','))
            {
                if (ColumnList.FirstIdentifier(text, code, itemStart, i) is { } name)
                    names.Add(name);

                if (end)
                    break;

                itemStart = i + 1;
            }
        }

        return names;
    }

    private static bool IsConstraintItem(string first) =>
        first.Equals("CONSTRAINT", StringComparison.OrdinalIgnoreCase)
        || first.Equals("PRIMARY", StringComparison.OrdinalIgnoreCase)
        || first.Equals("FOREIGN", StringComparison.OrdinalIgnoreCase)
        || first.Equals("UNIQUE", StringComparison.OrdinalIgnoreCase)
        || first.Equals("CHECK", StringComparison.OrdinalIgnoreCase)
        || first.Equals("DEFAULT", StringComparison.OrdinalIgnoreCase)
        || first.Equals("INDEX", StringComparison.OrdinalIgnoreCase);

    /// <summary>True when a whole word starting at <paramref name="i"/> begins a new statement.</summary>
    private static bool StartsStatement(string code, int i)
    {
        if (!char.IsLetter(code[i]) || (i > 0 && (char.IsLetterOrDigit(code[i - 1]) || code[i - 1] is '_' or '@' or '#' or '.')))
            return false;

        int j = i;

        while (j < code.Length && (char.IsLetterOrDigit(code[j]) || code[j] == '_'))
            j++;

        return StatementStart.Contains(code[i..j]);
    }

    private static bool IsFirstWord(string code, int itemStart, int i) =>
        string.IsNullOrWhiteSpace(code[itemStart..i]);

    /// <summary>schema.table key for a matched name; null for #temp tables and @table variables.</summary>
    private static string? Key(string text, Group name)
    {
        string raw = text.Substring(name.Index, name.Length);
        var parts = Regex.Split(raw, @"\s*\.\s*").Select(p => p.Trim('[', ']')).ToArray();

        if (parts[^1].StartsWith('#') || parts[^1].StartsWith('@') || parts[0].StartsWith('#') || parts[0].StartsWith('@'))
            return null;

        return parts.Length >= 2 ? ObjectKey.Of(parts[^2], parts[^1]) : ObjectKey.Of("dbo", parts[0]);
    }
}
