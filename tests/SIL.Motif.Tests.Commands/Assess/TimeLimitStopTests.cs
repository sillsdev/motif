using SIL.Motif.Host.Assess;
using Xunit;

namespace SIL.Motif.Tests.Assess;

public sealed class TimeLimitStopTests
{
    private const string NoFigure = "motif trial --max-seconds <seconds>";

    [Fact]
    public void AStopAfterTheFirstPassGivesNoFigure()
    {
        var message = TimeLimitStop.Message(TimeSpan.FromSeconds(3600), 500, 500, TimeSpan.FromSeconds(3500),
            pastFirstPass: true, secondPass: true);

        Assert.Equal("Parsing stopped at the time limit of 3600 seconds: 500 words done, 0 not done. No Assessment was saved. " +
            "The first pass had finished when the time ran out, and the work after it has no measured rate, so there is no estimate. " +
            "Run it again with a larger `motif trial --max-seconds <seconds>`.", message);
    }

    [Theory]
    [InlineData(1, 180000, false)]
    [InlineData(99, 180000, false)]
    [InlineData(100, 5000, true)]
    [InlineData(4, 50, false)]
    [InlineData(5, 50, true)]
    public void TooFewFinishedWordsGiveNoFigure(int done, int total, bool figure)
    {
        var message = TimeLimitStop.Message(TimeSpan.FromSeconds(3600), done, total, TimeSpan.FromSeconds(1),
            pastFirstPass: false, secondPass: false);

        Assert.Equal(!figure, message.Contains(NoFigure, StringComparison.Ordinal));
        if (!figure) Assert.Contains("Too few words were done to measure a rate", message);
    }

    [Fact]
    public void AListThatWouldTakeMoreThanADayIsCalledTooLargeForOneRun()
    {
        var message = TimeLimitStop.Message(TimeSpan.FromSeconds(3600), 1000, 100000, TimeSpan.FromSeconds(3000),
            pastFirstPass: false, secondPass: false);

        Assert.EndsWith("No Assessment was saved. At the measured rate the whole run would need a limit over 24 hours: " +
            "the word list is too large for one run, so parse fewer words.", message);
        Assert.DoesNotContain("--max-seconds", message);
    }

    [Fact]
    public void AStopBeforeTheParserStartedCountsNoWords()
    {
        var message = TimeLimitStop.Message(TimeSpan.FromSeconds(60), 0, 3, null, pastFirstPass: false, secondPass: false);

        Assert.Equal("Parsing stopped at the time limit of 60 seconds: parsing had not started. No Assessment was saved. " +
            "Run it again with a larger `motif trial --max-seconds <seconds>`.", message);
    }
}
