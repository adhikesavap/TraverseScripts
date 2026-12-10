using System.Text.RegularExpressions;

namespace TraverseScripts;

/// <summary>
/// Read-only facts about release scripts, taken from live code only (SqlLexer masks comments and
/// string literals first - scripts that embed HTML or prose in literals contain phrases such as
/// "Use of the warehouse" that a line-based scan would mistake for USE statements).
/// </summary>
internal static partial class ReleaseScripts
{
    // INSERT INTO [Tenant_Data].[SchemaChangeLog] VALUES ('01','00','0003', ...) - the stamp every
    // release writes at the top of TenantDB_Data.sql. Matched on the MASKED text for the INSERT
    // and on the original for the literal, which masking blanks.
    [GeneratedRegex(@"INSERT\s+(?:INTO\s+)?\[?Tenant_Data\]?\s*\.\s*\[?SchemaChangeLog\]?[^;]*?VALUES\s*\(\s*'[^']*'\s*,\s*'[^']*'\s*,\s*'",
        RegexOptions.IgnoreCase)]
    private static partial Regex StampInsert();

    [GeneratedRegex(@"^[ \t]*USE[ \t]+(?<target>[^\s;]+)", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex UseStatement();

    /// <summary>
    /// The PatchNumbers a script stamps into [Tenant_Data].[SchemaChangeLog]. Not every release
    /// stamps, and one can stamp the wrong number
    /// (a release that inserts the previous number), which is why "which releases have run" cannot simply assume
    /// release N wrote N.
    /// </summary>
    public static IReadOnlySet<int> Stamps(string text)
    {
        var stamps = new HashSet<int>();

        if (text.IndexOf("SchemaChangeLog", StringComparison.OrdinalIgnoreCase) < 0)
            return stamps;

        string code = SqlLexer.Mask(text, blankStrings: true);

        foreach (Match m in StampInsert().Matches(code))
        {
            // m ends just after the opening quote of the third literal; read it from the original.
            int start = m.Index + m.Length;
            int end = text.IndexOf('\'', start);

            if (end > start && int.TryParse(text[start..end], out int fix))
                stamps.Add(fix);
        }

        return stamps;
    }

    /// <summary>
    /// Every live USE in a TenantDB script that does not target $(tdbName). Such a statement would
    /// move the rest of the file onto another database, which -d and $(tdbName) cannot prevent, so
    /// the deployment refuses to start while one is in the plan. None are expected in a well-formed tree;
    /// this guards against the first one.
    /// </summary>
    public static IReadOnlyList<string> ForeignUseTargets(string text)
    {
        string code = SqlLexer.Mask(text, blankStrings: true);

        return
        [
            .. UseStatement().Matches(code)
                .Select(m => text.Substring(m.Groups["target"].Index, m.Groups["target"].Length))
                .Where(t => !t.Trim('[', ']').Equals("$(tdbName)", StringComparison.OrdinalIgnoreCase)),
        ];
    }

    /// <summary>
    /// Reads a release script the way sqlcmd does without -f: a UTF-8 byte-order mark means UTF-8,
    /// otherwise single-byte (see SqlScanner.SqlFileEncoding). Only used for these read-only checks.
    /// </summary>
    public static string Read(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);

        return bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF
            ? System.Text.Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3)
            : SqlScanner.SqlFileEncoding.GetString(bytes);
    }
}
