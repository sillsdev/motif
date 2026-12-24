using SIL.Motif.Contract.Review;
using SIL.Motif.Worker.Runtime.Review;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Worker.Review;

public sealed class ParseCostBuilderTests
{
    private const long Cap = 20_000_000;

    private static ParseCostSummary Build((string Word, long? Before, long? After)[] words, long? cap = Cap,
        long? beforeCap = null, string? stoppedAtLimit = null)
    {
        var sides = words.ToDictionary(item => ((string?)"ws", item.Word), item =>
            ((ParserWorkSum.Side?)new ParserWorkSum.Side(item.Before, false),
                (ParserWorkSum.Side?)new ParserWorkSum.Side(item.After, item.Word == stoppedAtLimit, item.Word == stoppedAtLimit)));
        return Build(sides, beforeCap ?? cap, cap);
    }

    private static ParseCostSummary Build(
        Dictionary<(string? WritingSystemId, string Word), (ParserWorkSum.Side? Before, ParserWorkSum.Side? After)> sides,
        long? beforeCap, long? cap) => ParseCostBuilder.Build(
            ParserWorkSum.Of(sides.Select(pair => (pair.Key.Word, pair.Value.Before, pair.Value.After))), sides, beforeCap, cap);

    [Fact]
    public void AWordInTwoWritingSystemsIsListedOnceAtItsHeaviest()
    {
        var cost = Build(new()
        {
            [("a", "cat")] = (new(100, false), new(100, false)),
            [("b", "cat")] = (new(100, false), new(Cap, false)),
        }, Cap, Cap);

        Assert.Equal((2, 1, 1, 1), (cost.PairedWords, cost.WordsWithIncrease, cost.WordsOver50Percent, cost.WordsAtLimit));
        Assert.Equal((long)Cap, Assert.Single(cost.Rows).AfterWork);
    }

    [Fact]
    public void AWordWhoseWorkRoseIsListedWithBothSidesAndPercentages()
    {
        var cost = Build([("calm", 100, 100), ("hot", 1_000, 5_000)]);
        var row = Assert.Single(cost.Rows);
        Assert.Equal(("hot", 1_000L, 5_000L, 4_000L), (row.Word, row.BeforeWork, row.AfterWork, row.Increase));
        Assert.Equal(1_000 * 100.0 / Cap, row.BeforePercentOfCap);
        Assert.Equal(5_000 * 100.0 / Cap, row.AfterPercentOfCap);
        Assert.Equal((1_100L, 5_100L, 2, 1), (cost.SumBefore, cost.SumAfter, cost.PairedWords, cost.WordsWithIncrease));
    }

    [Fact]
    public void AWordPastHalfTheLimitIsListedEvenWhenItsWorkFell()
    {
        var cost = Build([("heavy", 15_000_000, 11_000_000), ("light", 10, 10)]);
        var row = Assert.Single(cost.Rows);
        Assert.Equal("heavy", row.Word);
        Assert.True(row.OverHalfCap);
        Assert.False(row.AtLimit);
        Assert.Equal(1, cost.WordsOver50Percent);
    }

    [Fact]
    public void AWordThatStoppedAtTheWorkLimitIsMarkedAtLimit()
    {
        var cost = Build([("stuck", 8_520_000, 20_220_000)], stoppedAtLimit: "stuck");
        var row = Assert.Single(cost.Rows);
        Assert.True(row.AtLimit);
        Assert.True(row.OverHalfCap);
        Assert.Null(row.Increase);
        Assert.Equal(0, cost.PairedWords);
        Assert.Equal(101.1, Math.Round(row.AfterPercentOfCap!.Value, 1));
        Assert.Equal(1, cost.WordsAtLimit);
    }

    [Fact]
    public void AReusedBeforeSideWordKeepsItsStoredCostWithoutAnObservation()
    {
        // A before-side word served from an earlier Assessment has no observation in this run, only its stored work.
        var cost = Build([("reused", 12_000_000, 13_000_000)]);
        var row = Assert.Single(cost.Rows);
        Assert.Equal(12_000_000L, row.BeforeWork);
        Assert.Equal(1_000_000L, row.Increase);
        Assert.Equal(0, cost.WordsBeforeCostNotRecorded);
    }

    [Fact]
    public void AWordWithNoBeforeCostIsCountedAndListedPastHalfTheLimit()
    {
        var cost = Build([("old", null, 15_000_000), ("small", null, 5)]);
        var row = Assert.Single(cost.Rows);
        Assert.Equal(("old", (long?)null, (long?)15_000_000L, (long?)null), (row.Word, row.BeforeWork, row.AfterWork, row.Increase));
        Assert.Equal(2, cost.WordsBeforeCostNotRecorded);
        Assert.Equal(0, cost.PairedWords);
    }

    [Fact]
    public void WithTopKeepsTheLargestIncreasesAndEveryWordPastHalfTheLimit()
    {
        var words = Enumerable.Range(1, 30).Select(i => ("w" + i, (long?)100, (long?)(100 + i))).Append(("big", 100, 15_000_000)).ToArray();
        var cost = Build(words);
        var top = cost.WithTop(3);
        Assert.Equal(["big", "w30", "w29", "w28"], top.Rows.Select(row => row.Word));
        Assert.Equal(cost.SumAfter, top.SumAfter);
        Assert.Equal(["big"], cost.WithTop(0).Rows.Select(row => row.Word));
    }

    [Fact]
    public void NoWorkLimitLeavesPercentagesOut()
    {
        var cost = Build([("a", 1, 9)], cap: null);
        var row = Assert.Single(cost.Rows);
        Assert.Null(cost.AfterWorkCap);
        Assert.Null(row.AfterPercentOfCap);
    }

    [Fact]
    public void DifferentCapsKeepTheHalfLimitGuardAndPercentOfEachOwnCap()
    {
        var cost = Build([("w", 5_000_000, 15_000_000)], beforeCap: 10_000_000);
        var row = Assert.Single(cost.Rows);
        Assert.Equal((10_000_000L, Cap), (cost.BeforeWorkCap, cost.AfterWorkCap));
        Assert.Equal(50, row.BeforePercentOfCap);
        Assert.Equal(75, row.AfterPercentOfCap);
        Assert.True(row.OverHalfCap);
        Assert.Equal(1, cost.WordsOver50Percent);
    }

    [Fact]
    public void HeavyRowsAreBoundedAndTheOverflowIsCountedWhileTotalsCoverEveryWord()
    {
        var count = ParseCostSummary.StoredHeavyRows + 30;
        var cost = Build(Enumerable.Range(0, count).Select(i => ("h" + i, (long?)1, (long?)(15_000_000 + i))).ToArray());
        Assert.Equal(ParseCostSummary.StoredHeavyRows, cost.Rows.Count);
        Assert.Equal(30, cost.TruncatedOverHalf);
        Assert.Equal(count, cost.WordsOver50Percent);
        Assert.Equal(count, cost.PairedWords);
    }
}
