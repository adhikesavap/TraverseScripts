using NUnit.Framework;

namespace TraverseScripts.Tests;

/// <summary>
/// The lexer decides what is live code versus comment or literal. Every rule here was checked
/// against SQL Server 2019 itself: block comments NEST, and a "/*" inside a "--"
/// comment is inert.
/// </summary>
[TestFixture]
public class SqlLexerTests
{
    [Test]
    public void Mask_KeepsLengthAndNewlines()
    {
        const string sql = "SELECT 1 -- note (x)\r\n/* a\r\n b */ SELECT 'it''s (y)'";

        string masked = SqlLexer.Mask(sql, blankStrings: true);

        Assert.That(masked, Has.Length.EqualTo(sql.Length));
        Assert.That(masked.Count(c => c == '\n'), Is.EqualTo(sql.Count(c => c == '\n')));
    }

    [Test]
    public void Mask_BlanksLineCommentToEndOfLineOnly()
    {
        string masked = SqlLexer.Mask("a INT -- (D = x))\r\n);", blankStrings: false);

        Assert.That(masked, Does.Not.Contain("(D"));
        Assert.That(masked.TrimEnd(), Does.EndWith(");"), "the code after the comment's line survives");
    }

    [Test]
    public void Mask_BlockCommentsNest_AsTheServerParsesThem()
    {
        string masked = SqlLexer.Mask("x /* outer /* inner */ still comment ) */ y", blankStrings: false);

        Assert.That(masked, Does.Not.Contain("still"));
        Assert.That(masked, Does.Not.Contain(")"));
        Assert.That(masked, Does.StartWith("x "));
        Assert.That(masked, Does.EndWith(" y"));
    }

    [Test]
    public void Mask_BlockCommentOpenerInsideLineCommentIsInert()
    {
        string masked = SqlLexer.Mask("-- old /* not a comment start\r\nCREATE TABLE t (a int)", blankStrings: false);

        Assert.That(masked, Does.Contain("CREATE TABLE t (a int)"));
    }

    [Test]
    public void Mask_CommentMarkersInsideStringsAreText()
    {
        const string sql = "SELECT '<!-- x -->', '/* y' FROM dbo.Real";

        string commentsOnly = SqlLexer.Mask(sql, blankStrings: false);

        Assert.That(commentsOnly, Is.EqualTo(sql), "nothing here is a comment");
        Assert.That(SqlLexer.Mask(sql, blankStrings: true), Does.Contain("FROM dbo.Real"));
    }

    [Test]
    public void Mask_BlankStrings_KeepsQuotesAndHandlesEscapes()
    {
        string masked = SqlLexer.Mask("N'it''s (x)' + 'b'", blankStrings: true);

        Assert.That(masked, Is.EqualTo("N'         ' + ' '"));
    }

    [Test]
    public void Mask_StringsSpanLines()
    {
        const string sql = "SET @s = 'line1 -- not a comment\r\nline2 )' SELECT 1";

        string masked = SqlLexer.Mask(sql, blankStrings: true);

        Assert.That(masked, Does.Not.Contain("line2"));
        Assert.That(masked, Does.EndWith("' SELECT 1"));
    }

    [Test]
    public void MatchingParen_IgnoresParensInCommentsStringsAndBrackets()
    {
        const string sql = "( a int -- x)\r\n , [b)] int /* ) */, c varchar(10) DEFAULT ')' )";

        int close = SqlLexer.MatchingParen(sql, 0);

        Assert.That(close, Is.EqualTo(sql.Length - 1));
    }

    [Test]
    public void MatchingParen_UnbalancedReturnsMinusOne()
    {
        Assert.That(SqlLexer.MatchingParen("( a int -- )", 0), Is.EqualTo(-1));
    }

    [Test]
    public void MatchingParen_RejectsAnOpenParenThatIsNotCode()
    {
        Assert.That(SqlLexer.MatchingParen("-- (\r\n)", 3), Is.EqualTo(-1));
    }
}
