using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Timing;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.PanGloss;

public sealed class ParseRunStatusTests
{
    [Fact]
    public async Task ALineIsSaidAtMostOnceAnIntervalAndAgainOnlyAfterALongSilence()
    {
        using var clock = new SteppedLane(DateTimeOffset.UnixEpoch);
        var said = new List<ParseStatusLine>();
        using var status = ParseRunStatus.Begin(said.Add, clock);

        await Step(clock, status);
        Assert.Empty(said);
        status.Words(1, 4);
        status.Words(2, 4);
        await Step(clock, status);
        Assert.Equal(new ParseStatusLine("motif: 2 of 4 words parsed.", "parsing ", 2, 4, false), Assert.Single(said));

        for (var i = 1; i < ParseRunStatus.IntervalsBeforeRepeat; i++) await Step(clock, status);
        Assert.Single(said);
        await Step(clock, status);
        Assert.True(said[^1].Repeated);
        Assert.Equal(said[0].Text, said[^1].Text);
    }

    [Fact]
    public async Task WaitingAndStandingAsideAreSaidInPlaceOfTheWords()
    {
        using var clock = new SteppedLane(DateTimeOffset.UnixEpoch);
        var said = new List<string>();
        using var status = ParseRunStatus.Begin(line => said.Add(line.Text), clock);

        status.Waiting(2);
        await Step(clock, status);
        status.Admitted();
        await Step(clock, status);
        PanGlossSlotWait.GiveWayObserver()!(true);
        // The wait to get the slot back is part of standing aside.
        status.Waiting(0);
        await Step(clock, status);
        PanGlossSlotWait.GiveWayObserver()!(false);
        status.Words(3, 4);
        await Step(clock, status);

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

    [Fact]
    public async Task TheLineNamesTheSideOfTheTrialBeingParsed()
    {
        using var clock = new SteppedLane(DateTimeOffset.UnixEpoch);
        var said = new List<ParseStatusLine>();
        using var status = ParseRunStatus.Begin(said.Add, clock);

        status.Words(4_200, 9_800, ParseRunStatus.SideOf("trial before-assess"));
        await Step(clock, status);
        status.Words(1, 9_800, ParseRunStatus.SideOf("trial after-assess"));
        await Step(clock, status);

        Assert.Equal(["motif: Before: 4,200 of 9,800 words parsed.", "motif: After: 1 of 9,800 words parsed."],
            said.Select(line => line.Text));
        Assert.NotEqual(said[0].State, said[1].State);
        Assert.Null(ParseRunStatus.SideOf("assess"));
    }

    [Fact]
    public async Task RedirectedStandardErrorGetsAChangeAtOnceAndElseALineEveryTwoMinutes()
    {
        using var clock = new SteppedLane(DateTimeOffset.UnixEpoch);
        var written = new List<string>();
        using var status = ParseRunStatus.Begin(
            ParseRunStatus.CommandLineSink(written.Add, terminal: false, clock.Clock), clock);
        var done = 0;
        async Task Parse(TimeSpan time)
        {
            for (var passed = TimeSpan.Zero; passed < time; passed += ParseRunStatus.Interval)
            {
                status.Words(++done, 1_000, "Before");
                await Step(clock, status);
            }
        }

        await Parse(ParseRunStatus.RedirectedInterval);
        Assert.Equal(["motif: Before: 1 of 1,000 words parsed."], written);
        await Parse(ParseRunStatus.Interval);
        Assert.Equal(2, written.Count);
        status.Waiting(1);
        await Step(clock, status);

        Assert.Equal("motif: waiting for the parser, 1 ahead.", written[^1]);
        Assert.Equal(3, written.Count);
    }

    [Fact]
    public async Task ATerminalGetsEveryNewLine()
    {
        using var clock = new SteppedLane(DateTimeOffset.UnixEpoch);
        var written = new List<string>();
        using var status = ParseRunStatus.Begin(
            ParseRunStatus.CommandLineSink(written.Add, terminal: true, clock.Clock), clock);

        status.Words(1, 4);
        await Step(clock, status);
        status.Words(2, 4);
        await Step(clock, status);
        for (var i = 0; i < ParseRunStatus.IntervalsBeforeRepeat; i++) await Step(clock, status);

        Assert.Equal(["motif: 1 of 4 words parsed.", "motif: 2 of 4 words parsed."], written);
    }

    [Fact]
    public async Task ABlockedSinkHoldsUpNeitherTheTimersNorDisposal()
    {
        using var clock = new SteppedLane(DateTimeOffset.UnixEpoch);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var calls = 0;
        var status = ParseRunStatus.Begin(_ =>
        {
            Interlocked.Increment(ref calls);
            entered.Set();
            Wait.Bound(release, "the test to let the blocked write go");
        }, clock);
        using var deadline = new Deadline(clock, ParseRunStatus.Interval * 2);

        status.Words(1, 4);
        clock.Advance(ParseRunStatus.Interval);
        Wait.Bound(entered, "the first line reaching the sink");
        status.Words(2, 4);
        clock.Advance(ParseRunStatus.Interval);

        Assert.True(deadline.IsCancellationRequested);
        status.Dispose();
        var saying = status.Saying;
        Assert.False(saying.IsCompleted);
        Assert.Equal(1, Volatile.Read(ref calls));

        release.Set();
        await Wait.Bound(saying, "the blocked write ending");
    }

    [Fact]
    public async Task AThrowingSinkIsNotCalledAgain()
    {
        using var clock = new SteppedLane(DateTimeOffset.UnixEpoch);
        var calls = 0;
        using var status = ParseRunStatus.Begin(_ =>
        {
            calls++;
            throw new IOException("closed terminal");
        }, clock);

        status.Words(1, 4);
        await Step(clock, status);
        status.Words(2, 4);
        await Step(clock, status);

        Assert.Equal(1, calls);
    }

    // The sink runs off the timer thread, so a step ends once it has returned.
    private static async Task Step(SteppedLane clock, ParseRunStatus status)
    {
        clock.Advance(ParseRunStatus.Interval);
        await Wait.Bound(status.Saying, "the status line being written");
    }
}
