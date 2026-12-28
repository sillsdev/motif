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

        Assert.Equal((2, 1, 200L, 300L, (double?)1.5, (bool?)null),
            (work.WordsCompared, work.WordsWithIncrease, work.WorkBefore, work.WorkAfter, work.Ratio, work.OverLimit));
        Assert.Equal(new ParserWorkLeftOut(1, 1, 0, 1, 1, 1), work.LeftOut);
        Assert.Equal(new ParserWorkWord("up", 100, 250), Assert.Single(work.LargestIncreases));
    }

    [Fact]
    public void AWordScreenedOutOnEitherSideIsNotInTheRatio()
    {
        ParserWorkSum.Side screened = new(0, false, Screened: true);

        var work = ParserWorkSum.Of([
            ("kept", Done(100), Done(100)),
            ("first-parsed", screened, Done(900)),
            ("now-rejected", Done(100), screened),
            ("first-stopped", screened, new(9, true)),
            ("never-parsed", screened, screened),
        ]);

        Assert.Equal((1, 100L, 100L, (bool?)false), (work.WordsCompared, work.WorkBefore, work.WorkAfter, work.OverLimit));
        Assert.Equal(new ParserWorkLeftOut(0, 0, 0, 0, 0, 0, Screened: 4), work.LeftOut);
    }

    [Fact]
    public void ARatioPastTheLimitSaysSoAndOnlyTheLargestIncreasesAreNamed()
    {
        var work = ParserWorkSum.Of(Enumerable.Range(1, 7)
            .Select(i => ("w" + i, (ParserWorkSum.Side?)Done(10), (ParserWorkSum.Side?)Done(10 + 10 * i))));

        Assert.True(work.OverLimit);
        Assert.Equal(["w7", "w6", "w5", "w4", "w3"], work.LargestIncreases.Select(word => word.Word));
    }

    [Theory]
    [InlineData(50, null)]
    [InlineData(400, true)]
    public void WordsStoppedOnlyAfterNeverLetARatioUnderTheLimitSayItPasses(long after, bool? over)
    {
        var work = ParserWorkSum.Of([("kept", Done(100), Done(after)), ("slower", Done(100), new(9, true))]);

        Assert.Equal((over, 1), (work.OverLimit, work.LeftOut.StoppedOnlyAfter));
    }

    [Fact]
    public void AWordStoppedBeforeAndNotAfterStillSaysWhetherTheLimitPasses()
    {
        var work = ParserWorkSum.Of([("kept", Done(100), Done(100)), ("faster", new(9, true), Done(5))]);

        Assert.Equal(((bool?)false, 1, 0), (work.OverLimit, work.LeftOut.Stopped, work.LeftOut.StoppedOnlyAfter));
    }

    [Fact]
    public void AWordWithoutAnAnswerKeepsItsOwnReasonAndAPartGrammarIsSaid()
    {
        var work = ParserWorkSum.Of([
            ("silent", Done(100), new(1, false, NoAnswer: true)),
            ("part", new(10, false, InPart: true), new(20, false, InPart: true)),
        ]);

        Assert.Equal((1, 1, 0, true),
            (work.WordsCompared, work.LeftOut.NoAnswer, work.LeftOut.Stopped, work.GrammarLoadedInPart));
    }

    [Fact]
    public void WithNothingComparedThereIsNoRatio()
    {
        var work = ParserWorkSum.Of([("new", null, Done(10))]);

        Assert.Equal((0, (double?)null, (bool?)null), (work.WordsCompared, work.Ratio, work.OverLimit));
    }
}
