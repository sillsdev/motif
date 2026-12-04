using SIL.Motif.Contract.Query;
using Xunit;

namespace SIL.Motif.Tests.Contract.Query;

/// <summary>A double-quoted value holds any class, entry or feature name; a single-quoted one is refused, and an apostrophe is a letter.</summary>
public sealed class QueryQuotedValueTests
{
    [Theory]
    [InlineData("class is \"G1/2 wa-V\"", "G1/2 wa-V")]
    [InlineData("class ~ \"G1/2\"", "G1/2")]
    [InlineData("headword is \"wa-\"", "wa-")]
    [InlineData("headword is 'ana", "'ana")]
    [InlineData("headword is ka'a", "ka'a")]
    [InlineData("headword is ana'", "ana'")]
    public void ADoubleQuotedValueKeepsEveryCharacterAndAnApostropheIsLiteral(string text, string value)
    {
        Assert.Equal(value, Assert.IsType<QueryField>(QueryExprText.Parse(text)).Value);
    }

    [Theory]
    [InlineData("class is 'G1/2 wa-V'", "G1/2 wa-V")]
    [InlineData("class is 'G1/2'", "G1/2")]
    [InlineData("class in 'a b',c", "a b")]
    public void ASingleQuotedValueIsRefusedNamingDoubleQuotes(string text, string inner)
    {
        var refusal = Assert.Throws<QueryRefusalException>(() => QueryExprText.Parse(text));
        Assert.Contains($"Quote values with double quotes: \"{inner}\"; for a form that starts and ends with an apostrophe, write \"'{inner}'\"", refusal.Refusal.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("G1/2 wa-V")]
    [InlineData("'ana")]
    [InlineData("a\"b")]
    public void APrintedValueReadsBackAsItself(string value)
    {
        var printed = QueryExprText.Print(new QueryField("class", QueryOps.Eq, value));
        Assert.Equal(value, Assert.IsType<QueryField>(QueryExprText.Parse(printed)).Value);
    }

    [Fact]
    public void AFormThatStartsAndEndsWithAnApostropheIsWrittenInDoubleQuotes()
    {
        Assert.Equal("'a'", Assert.IsType<QueryField>(QueryExprText.Parse("headword is \"'a'\"")).Value);
    }

    [Fact]
    public void AnUnclosedQuoteSaysHowToQuote()
    {
        var refusal = Assert.Throws<QueryRefusalException>(() => QueryExprText.Parse("class is \"G1/2 wa-V"));
        Assert.Contains("double quotes", refusal.Refusal.Message, StringComparison.Ordinal);
    }
}
