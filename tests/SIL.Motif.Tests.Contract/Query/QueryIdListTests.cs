using SIL.Motif.Contract.Query;
using Xunit;

namespace SIL.Motif.Tests.Contract.Query;

/// <summary>An id list is <c>id in a,b,c</c>; a bracketed or parenthesised list is refused with the right spelling.</summary>
public sealed class QueryIdListTests
{
    [Fact]
    public void AnIdListIsInWithCommaSeparatedIds()
    {
        var field = Assert.IsType<QueryField>(QueryExprText.Parse("id in a, b,c"));
        Assert.Equal(QueryOps.In, field.Op);
        Assert.Equal(["a", "b", "c"], Assert.IsAssignableFrom<IReadOnlyList<string>>(field.Value));
        Assert.Equal("id in a,b,c", QueryExprText.Print(field));
    }

    [Theory]
    [InlineData("id in (a, b)")]
    [InlineData("id in [a, b]")]
    [InlineData("id not in (a, b)")]
    public void AParenthesisedOrBracketedListIsRefusedNamingTheRightSpelling(string text)
    {
        var refusal = Assert.Throws<QueryRefusalException>(() => QueryExprText.Parse(text));
        Assert.Contains("write id in a,b,c", refusal.Refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void GroupingParenthesesAroundAnInExpressionAreNotRefused()
    {
        var and = Assert.IsType<QueryAnd>(QueryExprText.Parse("morph-type is suffix and (id in a,b)"));
        var field = Assert.IsType<QueryField>(and.Items[1]);
        Assert.Equal(["a", "b"], Assert.IsAssignableFrom<IReadOnlyList<string>>(field.Value));
        Assert.IsType<QueryField>(QueryExprText.Parse("(id in a,b)"));
    }
}
