using System.Text.RegularExpressions;

namespace TraverseScripts;

internal interface IDependencyDetector
{
    IReadOnlyList<DependencyRef> Detect(string procedureBody);
}

/// <summary>
/// Finds object references in a procedure body by pattern matching, then subtracts the
/// things that look like references but are not: T-SQL keywords, CTE names declared in the
/// same body, and table aliases. #temp tables and @variables are excluded structurally,
/// because every name pattern requires a leading letter or underscore.
///
/// This is deliberately approximate. Dynamic SQL is invisible to it, and exotic formatting
/// can be missed. Swapping in Microsoft.SqlServer.TransactSql.ScriptDom behind
/// IDependencyDetector is the accuracy upgrade path.
/// </summary>
internal sealed class RegexDependencyDetector : IDependencyDetector
{
    // One to three dot-separated parts, each optionally bracketed. A properly bracketed part may
    // hold any character but ']', exactly as SqlScanner's NameFragment allows - the two must agree
    // or a reference stops matching its own definition. A procedure can reference a
    // bracketed name containing a hyphen, e.g. [Account_Admin].[dbo].[Order-Archive].
    private const string Part = @"(?:\[[^\]\r\n]+\]|\[?[A-Za-z_]\w*\]?)";

    private const string Obj =
        @"(?<p1>" + Part + @")(?:\s*\.\s*(?<p2>" + Part + @"))?(?:\s*\.\s*(?<p3>" + Part + @"))?";

    private const RegexOptions Opts = RegexOptions.IgnoreCase | RegexOptions.Compiled;

    private static readonly Regex TableRefs = new(
        @"\b(?:FROM|JOIN|INSERT\s+INTO|MERGE\s+INTO|MERGE|DELETE\s+FROM|UPDATE)\s+" + Obj, Opts);

    private static readonly Regex ProcRefs = new(
        @"\bEXEC(?:UTE)?\s+" + Obj, Opts);

    // Table-valued parameters: @Codes As Reports.CodeList readonly
    private static readonly Regex TvpRefs = new(
        @"@\w+\s+(?:AS\s+)?" + Obj + @"\s+READONLY\b", Opts);

    private static readonly Regex CteNames = new(
        @"(?:\bWITH\s+|,\s*)(?<cte>[A-Za-z_]\w*)\s+AS\s*\(", Opts);

    private static readonly Regex Aliases = new(
        @"\b(?:FROM|JOIN)\s+" + Obj + @"\s+(?:AS\s+)?(?<alias>[A-Za-z_]\w*)", Opts);

    /// <summary>
    /// Words that can legally follow FROM/JOIN/UPDATE etc. but never name a real object.
    /// Anything landing here is dropped rather than reported as a dependency.
    /// </summary>
    private static readonly HashSet<string> Noise = new(StringComparer.OrdinalIgnoreCase)
    {
        "SELECT", "WHERE", "ORDER", "GROUP", "HAVING", "ON", "AS", "SET", "VALUES",
        "INNER", "LEFT", "RIGHT", "OUTER", "FULL", "CROSS", "APPLY", "UNION",
        "INTERSECT", "EXCEPT", "WITH", "OPTION", "INTO", "TOP", "DISTINCT", "CASE",
        "WHEN", "THEN", "ELSE", "END", "BEGIN", "IF", "DECLARE", "EXISTS", "NOT",
        "AND", "OR", "IN", "IS", "NULL", "OPENJSON", "OPENXML", "OPENROWSET",
        "STRING_SPLIT", "CONTAINSTABLE", "FREETEXTTABLE", "PIVOT", "UNPIVOT",
        "OUTPUT", "OFFSET",
    };

    /// <summary>Schemas whose contents are system-owned and never worth extracting.</summary>
    private static readonly HashSet<string> SystemSchemas = new(StringComparer.OrdinalIgnoreCase)
    {
        "sys", "INFORMATION_SCHEMA",
    };

    public IReadOnlyList<DependencyRef> Detect(string procedureBody)
    {
        string sql = StripNonCode(procedureBody);

        var excluded = BuildExclusions(sql);
        var results = new Dictionary<string, DependencyRef>(StringComparer.OrdinalIgnoreCase);

        Collect(TableRefs, sql, DependencyKind.TableOrView, excluded, results);
        Collect(ProcRefs, sql, DependencyKind.Procedure, excluded, results);
        Collect(TvpRefs, sql, DependencyKind.TableType, excluded, results);

        return [.. results.Values.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>
    /// Blanks comments and string-literal contents so English prose inside them cannot be
    /// mistaken for object references.
    ///
    /// One lexical pass, not three regexes in sequence. The regex version took the "--" inside
    /// print 'Step 3 -- ' + @SQL  for a comment, deleted the closing quote
    /// with it, and inverted quote pairing for the rest of the body: real references such as
    /// Tenant_Data.OrderLine vanished while dynamic-SQL text and its aliases surfaced as
    /// dependencies.
    /// </summary>
    private static string StripNonCode(string body) => SqlLexer.Mask(body, blankStrings: true);

    /// <summary>CTE names and table aliases declared in this body - never real objects.</summary>
    private static HashSet<string> BuildExclusions(string body)
    {
        var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (Match m in CteNames.Matches(body))
            excluded.Add(m.Groups["cte"].Value);

        foreach (Match m in Aliases.Matches(body))
        {
            string alias = m.Groups["alias"].Value;

            // "FROM Customers WHERE" - WHERE is a keyword, not an alias declaration.
            if (!Noise.Contains(alias))
                excluded.Add(alias);
        }

        return excluded;
    }

    private static void Collect(
        Regex pattern,
        string body,
        DependencyKind kind,
        HashSet<string> excluded,
        Dictionary<string, DependencyRef> results)
    {
        foreach (Match m in pattern.Matches(body))
        {
            var reference = Resolve(m, kind);

            if (reference is null)
                continue;

            if (Noise.Contains(reference.Name) || excluded.Contains(reference.Name))
                continue;

            if (SystemSchemas.Contains(reference.Schema))
                continue;

            // sp_executesql and friends are engine built-ins.
            if (kind == DependencyKind.Procedure && reference.Name.StartsWith("sp_", StringComparison.OrdinalIgnoreCase))
                continue;

            results.TryAdd(reference.ToString(), reference);
        }
    }

    /// <summary>Maps the captured 1/2/3-part name onto database, schema and object name.</summary>
    private static DependencyRef? Resolve(Match m, DependencyKind kind)
    {
        string p1 = Trim(m.Groups["p1"].Value);
        string p2 = Trim(m.Groups["p2"].Value);
        string p3 = Trim(m.Groups["p3"].Value);

        if (p1.Length == 0)
            return null;

        // db.schema.name / schema.name / name (schema unknown - resolved by name later).
        return p3.Length > 0
            ? new DependencyRef(p1, p2, p3, kind)
            : p2.Length > 0
                ? new DependencyRef(null, p1, p2, kind)
                : new DependencyRef(null, string.Empty, p1, kind);
    }

    private static string Trim(string value) => value.Trim('[', ']', ' ');
}
