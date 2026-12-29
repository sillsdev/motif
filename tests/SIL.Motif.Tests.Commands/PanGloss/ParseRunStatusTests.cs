using SIL.Motif.Host.PanGloss;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.PanGloss;

public sealed class ParseRunStatusTests
{
    [Fact]
    public void ALineIsSaidAtMostOnceAnIntervalAndAgainOnlyAfterALongSilence()
    {
        using var clock = new SteppedLane(DateTimeOffset.UnixEpoch);
        var said = new List<ParseStatusLine>();
        using var status = ParseRunStatus.Begin(said.Add, clock);

        clock.Advance(ParseRunStatus.Interval);
        Assert.Empty(said);
        status.Words(1, 4);
        status.Words(2, 4);
        clock.Advance(ParseRunStatus.Interval);
        Assert.Equal(new ParseStatusLine("motif: 2 of 4 words parsed.", 2, 4, false), Assert.Single(said));

        for (var i = 1; i < ParseRunStatus.IntervalsBeforeRepeat; i++) clock.Advance(ParseRunStatus.Interval);
        Assert.Single(said);
        clock.Advance(ParseRunStatus.Interval);
        Assert.True(said[^1].Repeated);
        Assert.Equal(said[0].Text, said[^1].Text);
    }

    [Fact]
    public void WaitingAndStandingAsideAreSaidInPlaceOfTheWords()
    {
        using var clock = new SteppedLane(DateTimeOffset.UnixEpoch);
        var said = new List<string>();
        using var status = ParseRunStatus.Begin(line => said.Add(line.Text), clock);

        status.Waiting(2);
        clock.Advance(ParseRunStatus.Interval);
        status.Admitted();
        clock.Advance(ParseRunStatus.Interval);
        PanGlossSlotWait.GiveWayObserver()!(true);
        // The wait to get the slot back is part of standing aside.
        status.Waiting(0);
        clock.Advance(ParseRunStatus.Interval);
        PanGlossSlotWait.GiveWayObserver()!(false);
        status.Words(3, 4);
        clock.Advance(ParseRunStatus.Interval);

        Assert.Equal(["motif: waiting for the parser, 2 ahead.", "motif: parsing.",
            "motif: standing aside for a short run.", "motif: 3 of 4 words parsed."], said);
    }

    [Fact]
    public void NothingIsSaidOnceTheRunHasEnded()
    {
        using var clock = new SteppedLane(DateTimeOffset.UnixEpoch);
        var said = new List<ParseStatusLine>();
        using (var status = ParseRunStatus.Begin(said.Add, clock)) status.Words(1, 4);

        clock.Advance(ParseRunStatus.Interval);

        Assert.Empty(said);
        Assert.Null(ParseRunStatus.Current);
    }
}
