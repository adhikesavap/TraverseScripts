using NUnit.Framework;

namespace TraverseScripts.Tests;

/// <summary>
/// Dependency detection blanks comments and string literals before pattern matching. It used to
/// do that with three regexes in sequence (block comments, then line comments, then strings),
/// which is the same comment/string-blind flaw as the CREATE TYPE bug: a "--" INSIDE a string was
/// taken for a comment, the closing quote went with it, and quote pairing inverted for the rest of
/// the body. Some procedure bodies came out with a different dependency set. The pattern below is the
/// shape that triggers it:
///   print 'Step 3 -- ' + @SQL
/// </summary>
[TestFixture]
public class DependencyDetectorTests
{
    private static IReadOnlyList<string> Names(string body) =>
        [.. new RegexDependencyDetector().Detect(body).Select(d => d.Name)];

    [Test]
    public void DoubleDashInsideAString_DoesNotInvertQuotePairing()
    {
        const string body =
            "CREATE PROCEDURE dbo.P AS\r\n"
            + "print 'Step 3 -- ' + @SQL\r\n"
            + "SET @SQL = N'select x from [Tenant_Data].[OrderHeader] OH ' +\r\n"
            + "  'where 1 = 1'\r\n"
            + "SELECT * FROM Tenant_Data.OrderLine\r\n";

        var names = Names(body);

        // Real static reference: was hidden when pairing inverted.
        Assert.That(names, Does.Contain("OrderLine"));

        // Inside dynamic SQL - invisible by design (the procedure is flagged as dynamic instead).
        Assert.That(names, Does.Not.Contain("OrderHeader"));
        Assert.That(names, Does.Not.Contain("OH"));
    }

    [Test]
    public void BlockCommentOpenerInsideALineComment_DoesNotHideCode()
    {
        const string body =
            "CREATE PROCEDURE dbo.P AS\r\n"
            + "-- was: /* old join\r\n"
            + "SELECT * FROM dbo.RealTable\r\n"
            + "/* unrelated */\r\n";

        Assert.That(Names(body), Does.Contain("RealTable"));
    }

    [Test]
    public void CommentedOutReferences_AreStillIgnored()
    {
        const string body =
            "CREATE PROCEDURE dbo.P AS\r\n"
            + "-- SELECT * FROM dbo.Gone\r\n"
            + "/* UPDATE dbo.AlsoGone /* nested */ SET x = 1 */\r\n"
            + "SELECT * FROM dbo.Kept\r\n";

        var names = Names(body);

        Assert.That(names, Does.Contain("Kept"));
        Assert.That(names, Does.Not.Contain("Gone"));
        Assert.That(names, Does.Not.Contain("AlsoGone"));
    }

    [Test]
    public void TableValuedParameterType_IsStillDetected()
    {
        const string body = "CREATE PROCEDURE dbo.P @Codes AS Reports.CodeList READONLY -- (list)\r\nAS SELECT 1";

        var tvp = new RegexDependencyDetector().Detect(body).Single(d => d.Kind == DependencyKind.TableType);

        Assert.That(tvp.Name, Is.EqualTo("CodeList"));
    }
}
