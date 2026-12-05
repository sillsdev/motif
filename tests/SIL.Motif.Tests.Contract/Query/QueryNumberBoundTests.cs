using SIL.Motif.Contract.Query;
using Xunit;

namespace SIL.Motif.Tests.Contract.Query;

/// <summary>Whole-number comparisons, including at zero and with the inclusive forms, in the text view.</summary>
public sealed class QueryNumberBoundTests
{
    [Theory]
    [InlineData("readings >= 0", "readings > -1")]
    [InlineData("readings>=0", "readings > -1")]
    [InlineData("readings >= 1", "readings > 0")]
    [InlineData("readings <= 0", "readings < 1")]
    [InlineData("readings <= 5", "readings < 6")]
    [InlineData("readings >= -3", "readings > -4")]
    [InlineData("readings > 0", "readings > 0")]
    [InlineData("readings < 0", "readings < 0")]
    [InlineData("readings > -1", "readings > -1")]
    [InlineData("readings < -0", "readings < 0")]
    [InlineData("readings >= 0 and kind is variant", "readings > -1 and kind is variant")]
    public void ComparisonsAtAndAroundZeroParseAndPrintAsStrictBounds(string text, string printed)
    {
        var reprinted = QueryExprText.Print(QueryExprText.Parse(text));
        Assert.Equal(QueryExprText.Print(QueryExprText.Parse(printed)), reprinted);
        Assert.Equal(reprinted, QueryExprText.Print(QueryExprText.Parse(reprinted)));
    }

    [Theory]
    [InlineData("readings is 0")]
    [InlineData("readings = 0")]
    [InlineData("readings not 0")]
    public void EqualityWithZeroParses(string text) => Assert.NotNull(QueryExprText.Parse(text));

    [Theory]
    [InlineData("readings >= x")]
    [InlineData("readings <= 1.5")]
    [InlineData("readings >=")]
    [InlineData("readings >= 9223372036854775807 and readings <= 9223372036854775807")]
    public void AnInclusiveBoundNeedsAWholeNumberItCanShift(string text)
        => Assert.ThrowsAny<Exception>(() => QueryExprText.Parse(text));

    [Fact]
    public void ALowerBoundAtTheLimitIsRefusedNotWrapped()
    {
        var failure = Assert.ThrowsAny<Exception>(() => QueryExprText.Parse("readings >= -9223372036854775808"));
        Assert.Contains("outside the whole numbers", failure.Message, StringComparison.Ordinal);
    }
}

/// <summary>The v1 selector path, which reads a single predicate first, takes the same inclusive bounds.</summary>
public sealed class QuerySelectorNumberBoundTests
{
    [Theory]
    [InlineData("readings >= 0", ">", "-1")]
    [InlineData("readings>=0", ">", "-1")]
    [InlineData("readings <= 0", "<", "1")]
    [InlineData("tokens >= 15", ">", "14")]
    [InlineData("readings > 0", ">", "0")]
    [InlineData("readings < 0", "<", "0")]
    public void ASingleBoundParsesAsOneSelector(string text, string op, string value)
    {
        Assert.True(QueryRunLine.TryParseSelector(text, out var condition, out var expression, out _));
        Assert.Null(expression);
        Assert.Equal(op, condition!.Op);
        Assert.Equal(value, condition.Value);
    }

    [Fact]
    public void ANonNumberAfterAnInclusiveBoundIsRefusedBothWays()
    {
        Assert.False(QueryRunLine.TryParseSelector("readings >= x", out _, out _, out var refusal));
        Assert.Contains("whole number", refusal!.Message, StringComparison.Ordinal);
    }
}
