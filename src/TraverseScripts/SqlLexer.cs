namespace TraverseScripts;

/// <summary>
/// A minimal T-SQL lexer: it knows only what is live code and what is not - comments, string
/// literals and delimited identifiers. Structural scans (parenthesis matching, "is this header
/// real") must go through it; a character scan that does not know it is inside a comment is what
/// cut a CREATE TYPE off at a ")" inside "--(surrogate key))".
///
/// The rules follow SQL Server itself, verified on SQL Server 2019:
///   - "--" runs to the end of the line; a "/*" inside it is inert.
///   - Block comments NEST: "/* a /* b */ c */" is one comment.
///   - '...' literals span lines and escape a quote by doubling it. N'...' is N plus a literal.
///   - [...] and "..." are delimited identifiers (or, with QUOTED_IDENTIFIER OFF, "..." is a
///     literal) - either way nothing inside them is structure.
///
/// Deliberately NOT used by SqlScanner.ReadBatches, which splits files on GO with its own
/// per-line string state for reasons documented there.
/// </summary>
internal static class SqlLexer
{
    internal enum Region
    {
        Code,
        LineComment,
        BlockComment,
        String,
        Bracket,
        DoubleQuote,
    }

    /// <summary>
    /// Returns text of the same length with every comment character replaced by a space (line
    /// breaks kept, so offsets and line numbers still line up with the original). When
    /// <paramref name="blankStrings"/> is set, the CONTENTS of string literals are blanked too,
    /// quotes kept. Delimited identifiers are never blanked.
    /// </summary>
    public static string Mask(string text, bool blankStrings)
    {
        var chars = text.ToCharArray();

        Walk(text, (i, region, delimiter) =>
        {
            bool blank = region is Region.LineComment or Region.BlockComment
                || (blankStrings && region == Region.String && !delimiter);

            if (blank && chars[i] != '\r' && chars[i] != '\n')
                chars[i] = ' ';
        });

        return new string(chars);
    }

    /// <summary>
    /// The index of the ')' that closes the '(' at <paramref name="openIndex"/>, counting only
    /// parentheses that are live code. -1 when the '(' is not live code or is never closed.
    /// </summary>
    public static int MatchingParen(string text, int openIndex)
    {
        if (openIndex < 0 || openIndex >= text.Length || text[openIndex] != '(')
            return -1;

        var regions = Regions(text);

        if (regions[openIndex] != Region.Code)
            return -1;

        int depth = 0;

        for (int i = openIndex; i < text.Length; i++)
        {
            if (regions[i] != Region.Code)
                continue;

            if (text[i] == '(')
                depth++;
            else if (text[i] == ')' && --depth == 0)
                return i;
        }

        return -1;
    }

    /// <summary>The region every character belongs to.</summary>
    public static Region[] Regions(string text)
    {
        var regions = new Region[text.Length];
        Walk(text, (i, region, _) => regions[i] = region);
        return regions;
    }

    /// <summary>
    /// Visits every character with the region it belongs to. Delimiters belong to the region they
    /// open or close, so "--", "/*", "*/", quotes and brackets are never Code; for quoted regions
    /// the opening and closing delimiters are flagged, an escaped (doubled) closer is not.
    /// </summary>
    private static void Walk(string text, Action<int, Region, bool> visit)
    {
        var region = Region.Code;
        int blockDepth = 0;

        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            char next = i + 1 < text.Length ? text[i + 1] : '\0';

            switch (region)
            {
                case Region.Code:
                    if (c == '-' && next == '-')
                    {
                        region = Region.LineComment;
                        visit(i, region, true);
                    }
                    else if (c == '/' && next == '*')
                    {
                        region = Region.BlockComment;
                        blockDepth = 1;
                        visit(i, region, true);
                        visit(++i, region, true);
                    }
                    else if (OpenerOf(c) is { } quoted)
                    {
                        region = quoted;
                        visit(i, region, true);
                    }
                    else
                    {
                        visit(i, region, false);
                    }

                    break;

                case Region.LineComment:
                    if (c == '\r' || c == '\n')
                    {
                        region = Region.Code;
                        visit(i, region, false);
                    }
                    else
                    {
                        visit(i, region, false);
                    }

                    break;

                case Region.BlockComment:
                    if (c == '/' && next == '*')
                    {
                        blockDepth++;
                        visit(i, region, true);
                        visit(++i, region, true);
                    }
                    else if (c == '*' && next == '/')
                    {
                        visit(i, region, true);
                        visit(++i, region, true);

                        if (--blockDepth == 0)
                            region = Region.Code;
                    }
                    else
                    {
                        visit(i, region, false);
                    }

                    break;

                default:
                    char closer = CloserOf(region);

                    if (c != closer)
                    {
                        visit(i, region, false);
                    }
                    else if (next == closer)
                    {
                        // Doubled closer: an escaped character, still inside.
                        visit(i, region, false);
                        visit(++i, region, false);
                    }
                    else
                    {
                        visit(i, region, true);
                        region = Region.Code;
                    }

                    break;
            }
        }
    }

    private static Region? OpenerOf(char c) => c switch
    {
        '\'' => Region.String,
        '[' => Region.Bracket,
        '"' => Region.DoubleQuote,
        _ => null,
    };

    private static char CloserOf(Region region) => region switch
    {
        Region.String => '\'',
        Region.Bracket => ']',
        _ => '"',
    };
}
