using SIL.Motif.Cli;
using SIL.Motif.Contract.Review;
using Xunit;

namespace SIL.Motif.Tests.Cli;

public sealed class TrialCostCliTests
{
    private static ParseCostRow Row(string word, long increase) =>
        new(word, 1, 1 + increase, increase, null, null, false, false, false);

    [Fact]
    public void ANumberIsReadAndTheDefaultIsTwenty()
    {
        Assert.True(TrialCostCli.TryRead(new Dictionary<string, string> { ["cost-top"] = "3" }, out var top));
        Assert.Equal(3, top);
        Assert.True(TrialCostCli.TryRead(new Dictionary<string, string>(), out top));
        Assert.Equal(20, top);
    }

    [Theory]
    [InlineData("many")]
    [InlineData("-1")]
    [InlineData("true")]
    public void ANonNumberIsRefused(string value) =>
        Assert.False(TrialCostCli.TryRead(new Dictionary<string, string> { ["cost-top"] = value }, out _));

    [Fact]
    public void ANumberTrimsTheIncreaseRows()
    {
        var cost = new ParseCostSummary(null, null, [Row("a", 5), Row("b", 4), Row("c", 3)], 0, 0, 3, 3, 0, 0, 0);
        Assert.Equal(["a", "b"], cost.WithTop(2).Rows.Select(row => row.Word));
    }
}
