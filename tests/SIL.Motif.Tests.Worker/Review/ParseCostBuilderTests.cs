using SIL.Motif.Contract.Review;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Runtime.Review;
using Xunit;

namespace SIL.Motif.Tests.Worker.Review;

public sealed class ParseCostBuilderTests
{
    private const long Cap = 20_000_000;

    private static (FrozenReviewInputs Inputs, ReviewWorkInputs Work) Scenario(
        (string Word, long? Before, long? After)[] words, long? cap = Cap)
    {
        var cases = words.Select(item => new ReviewPlannedCase("k-" + item.Word, "native-" + item.Word, item.Word, "ws", null, [], [])).ToArray();
        var inputs = new FrozenReviewInputs("project", "proposal", "scope", "manifest", null, [], [], cases);
        var scope = new ReviewWorkScope("scope", "baseline", "assessor", "parser", "counter", "settings", "tokeniser") { WorkCap = cap };
        var work = new ReviewWorkInputs(scope, scope, cases.Select(item => item.CaseKey).ToArray(),
            words.Select(item => new ReviewWorkCase("k-" + item.Word, true, item.Before)).ToArray(),
            words.Select(item => new ReviewWorkCase("k-" + item.Word, true, item.After)).ToArray());
        return (inputs, work);
    }

    private static ParseCostSummary Build((string, long?, long?)[] words, long? cap = Cap,
        IReadOnlyDictionary<string, TrialReviewObservation>? after = null)
    {
        var (inputs, work) = Scenario(words, cap);
        return ParseCostBuilder.Build(inputs, new Dictionary<string, TrialReviewObservation>(),
            after ?? new Dictionary<string, TrialReviewObservation>(), work);
    }

    [Fact]
    public void AWordHeldByTwoCasesIsCountedOnceAtItsHeaviest()
    {
        var cases = new[] { "k-1", "k-2" }.Select(key => new ReviewPlannedCase(key, key, "cat", "ws", null, [], [])).ToArray();
        var inputs = new FrozenReviewInputs("project", "proposal", "scope", "manifest", null, [], [], cases);
        var scope = new ReviewWorkScope("scope", "baseline", "assessor", "parser", "counter", "settings", "tokeniser") { WorkCap = Cap };
        var work = new ReviewWorkInputs(scope, scope, ["k-1", "k-2"],
            [new("k-1", true, 100), new("k-2", true, 100)], [new("k-1", true, 100), new("k-2", true, Cap)]);

        var cost = ParseCostBuilder.Build(inputs, new Dictionary<string, TrialReviewObservation>(),
            new Dictionary<string, TrialReviewObservation>(), work);

        Assert.Equal((1, 1, 1, 1), (cost.PairedWords, cost.WordsWithIncrease, cost.WordsOver50Percent, cost.WordsAtLimit));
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
        var after = new Dictionary<string, TrialReviewObservation>
        {
            ["k-stuck"] = new("k-stuck", "stuck", "capped", null),
        };
        var cost = Build([("stuck", 8_520_000, 20_220_000)], after: after);
        var row = Assert.Single(cost.Rows);
        Assert.True(row.AtLimit);
        Assert.True(row.OverHalfCap);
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
        var (inputs, work) = Scenario([("w", 5_000_000, 15_000_000)]);
        work = work with { BeforeScope = work.BeforeScope with { WorkCap = 10_000_000 } };
        var cost = ParseCostBuilder.Build(inputs, new Dictionary<string, TrialReviewObservation>(),
            new Dictionary<string, TrialReviewObservation>(), work);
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
