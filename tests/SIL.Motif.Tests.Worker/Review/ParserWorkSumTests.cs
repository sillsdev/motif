using SIL.Motif.Contract.Review;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Worker.Review;

public sealed class ParserWorkSumTests
{
    private static ParserWorkSum.Side Done(long work) => new(work, false);

    [Fact]
    public void OnlyWordsFinishedOnBothSidesAreSummedAndTheRestAreCountedUnderWhy()
    {
        var work = ParserWorkSum.Of([
            ("up", Done(100), Done(250)),
            ("down", Done(100), Done(50)),
            ("stopped-after", Done(100), new(1, true)),
            ("stopped-before", new(1, true), Done(900)),
            ("new", null, Done(10)),
            ("unparsed", Done(10), null),
            ("uncounted", Done(10), new(null, false)),
        ]);

        Assert.Equal((2, 1, 200L, 300L, (double?)1.5, (bool?)false),
            (work.WordsCompared, work.WordsWithIncrease, work.WorkBefore, work.WorkAfter, work.Ratio, work.OverLimit));
        Assert.Equal(new ParserWorkLeftOut(2, 1, 1, 1), work.LeftOut);
        Assert.Equal(new ParserWorkWord("up", 100, 250), Assert.Single(work.LargestIncreases));
    }

    [Fact]
    public void ARatioPastTheLimitSaysSoAndOnlyTheLargestIncreasesAreNamed()
    {
        var work = ParserWorkSum.Of(Enumerable.Range(1, 7)
            .Select(i => ("w" + i, (ParserWorkSum.Side?)Done(10), (ParserWorkSum.Side?)Done(10 + 10 * i))));

        Assert.True(work.OverLimit);
        Assert.Equal(["w7", "w6", "w5", "w4", "w3"], work.LargestIncreases.Select(word => word.Word));
    }

    [Fact]
    public void WithNothingComparedThereIsNoRatio()
    {
        var work = ParserWorkSum.Of([("new", null, Done(10))]);

        Assert.Equal((0, (double?)null, (bool?)null), (work.WordsCompared, work.Ratio, work.OverLimit));
    }
}
