using NUnit.Framework;

namespace TraverseScripts.Tests;

/// <summary>
/// SqlScanner.ExtractCreateType lifts the CREATE TYPE statement out of its release batch so the
/// writers can wrap it in one consistent guard and append ";".
///
/// The regression these pin: it balanced parentheses character by character with no idea what
/// a comment was, so the unbalanced ")" in "--(surrogate key))" INSIDE a comment ended the
/// statement. The sweep then appended ";" on the same line - inside the comment - and emitted
///     ShipmentID int NOT NULL --(surrogate key));
///     PRINT 'CREATED ...';
/// which fails with "Incorrect syntax near PRINT" AND silently lost the remaining columns.
/// </summary>
[TestFixture]
public class ExtractCreateTypeTests
{
    // A toy type whose first comment has an unbalanced ")", tabs included.
    private const string ShipmentTypeBatch =
        "CREATE TYPE [Reports].[ShipmentType] AS TABLE(\r\n"
        + "\tShipmentID\t\tint\t\t\t\tNOT NULL\t--(surrogate key))\r\n"
        + "\t,Carrier\t\t\tnvarchar(20)\t\tNOT NULL\t\t\r\n"
        + "    ,Weight\t\t\tdecimal(9, 2)\t\tNULL\t\t--kg\t\r\n"
        + "\t,Notes\t\t\t\tnvarchar(max)\t\tNULL\t\r\n"
        + ")\r\n";

    [Test]
    public void CloseParenInsideAComment_KeepsAllFourColumnsAndEndsOnCode()
    {
        string? create = SqlScanner.ExtractCreateType(ShipmentTypeBatch);

        Assert.That(create, Is.Not.Null);
        Assert.That(create, Does.EndWith(")"));

        foreach (string column in new[] { "ShipmentID", "Carrier", "Weight", "Notes" })
            Assert.That(create, Does.Contain(column), column);

        // The comment is preserved, not stripped.
        Assert.That(create, Does.Contain("--(surrogate key))"));
    }

    [Test]
    public void CloseParenInsideAComment_AppendedTerminatorLandsOnALiveCodeLine()
    {
        string create = SqlScanner.ExtractCreateType(ShipmentTypeBatch)!;

        // Exactly what the writers do: append ";" to the extracted statement.
        string emitted = create + ";";
        string lastLine = emitted.Split('\n')[^1];

        Assert.That(SqlLexer.Mask(lastLine, blankStrings: false).TrimEnd(), Does.EndWith(");"));
    }

    [Test]
    public void InlineLineComment_ThenClosingParenOnNextLine()
    {
        const string batch = "CREATE TYPE dbo.T AS TABLE (\r\n    ColumnName varchar(100) NOT NULL -- comment\r\n);\r\n";

        Assert.That(SqlScanner.ExtractCreateType(batch),
            Is.EqualTo("CREATE TYPE dbo.T AS TABLE (\r\n    ColumnName varchar(100) NOT NULL -- comment\r\n)"));
    }

    [Test]
    public void InlineLineComment_FollowedByGoInSameText()
    {
        const string batch = "CREATE TYPE dbo.T AS TABLE (\r\n    ColumnName varchar(100) NOT NULL -- comment\r\n);\r\nGO\r\n";

        Assert.That(SqlScanner.ExtractCreateType(batch), Does.EndWith("-- comment\r\n)"));
    }

    [Test]
    public void MultilineCommentWithParentheses_IsSkippedAndPreserved()
    {
        const string batch =
            "CREATE TYPE dbo.T AS TABLE (\r\n"
            + "    /*\r\n       comment\r\n       with (parentheses) ) )\r\n    */\r\n"
            + "    A int,\r\n    B int\r\n)\r\n";

        string? create = SqlScanner.ExtractCreateType(batch);

        Assert.That(create, Does.Contain("B int"));
        Assert.That(create, Does.Contain("with (parentheses) ) )"));
        Assert.That(create, Does.EndWith(")"));
    }

    [Test]
    public void ParenthesisInsideStringDefault_DoesNotEndTheStatement()
    {
        const string batch = "CREATE TYPE dbo.T AS TABLE (A varchar(5) DEFAULT ')', B int)";

        Assert.That(SqlScanner.ExtractCreateType(batch), Is.EqualTo(batch));
    }

    [Test]
    public void CommentedOutOlderDefinitionBeforeTheLiveOne_IsNotExtracted()
    {
        const string batch =
            "/* CREATE TYPE dbo.T AS TABLE (Old int) */\r\n"
            + "-- CREATE TYPE dbo.T AS TABLE (Older int)\r\n"
            + "CREATE TYPE dbo.T AS TABLE (New int)\r\n";

        Assert.That(SqlScanner.ExtractCreateType(batch), Is.EqualTo("CREATE TYPE dbo.T AS TABLE (New int)"));
    }

    [Test]
    public void OpeningParenOnlyInsideAHeaderComment_IsNotTheColumnList()
    {
        const string batch = "CREATE TYPE dbo.T AS TABLE -- (legacy)\r\n(\r\n    A int\r\n)\r\n";

        Assert.That(SqlScanner.ExtractCreateType(batch), Does.EndWith("    A int\r\n)"));
    }

    [Test]
    public void NestedTypeParentheses_StillBalance()
    {
        const string batch = "CREATE TYPE dbo.T AS TABLE (A numeric(18, 2), B nvarchar(max), PRIMARY KEY (A))";

        Assert.That(SqlScanner.ExtractCreateType(batch), Is.EqualTo(batch));
    }

    [Test]
    public void UnterminatedColumnList_ReturnsNull()
    {
        Assert.That(SqlScanner.ExtractCreateType("CREATE TYPE dbo.T AS TABLE (A int -- )"), Is.Null);
    }
}
