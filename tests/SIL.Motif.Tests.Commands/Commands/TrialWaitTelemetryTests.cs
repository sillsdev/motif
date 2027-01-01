using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.PanGloss;
using Xunit;

namespace SIL.Motif.Tests.Commands;

public sealed class TrialWaitTelemetryTests
{
    private sealed class ManualClock : TimeProvider
    {
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _ticks;

        public void Advance(TimeSpan delta) => _ticks += delta.Ticks;
    }

    [Fact]
    public void SlotWaitTimerDeduplicatesNestedWaitsAndIgnoresGiveWay()
    {
        var clock = new ManualClock();
        var givingWay = false;
        var timer = new SlotWaitTimer(() => givingWay, clock);

        // Two overlapping observers report the same wait once.
        timer.Observe(true);
        timer.Observe(true);
        clock.Advance(TimeSpan.FromSeconds(309.3));
        timer.Observe(false);
        timer.Observe(false);
        var waitBeforeDispatch = timer.ElapsedSeconds;

        // Work time does not advance the wait timer.
        clock.Advance(TimeSpan.FromSeconds(12));

        // Give-way wait stays excluded even when the stop flag clears before the false event.
        givingWay = true;
        timer.Observe(true);
        clock.Advance(TimeSpan.FromSeconds(50));
        givingWay = false;
        timer.Observe(false);

        // Second non-give-way wait accumulates cleanly after dispatch.
        timer.Observe(true);
        clock.Advance(TimeSpan.FromSeconds(293.6));
        timer.Observe(false);

        Assert.Equal(309.3, waitBeforeDispatch, precision: 3);
        Assert.Equal(602.9, timer.ElapsedSeconds, precision: 3);
        Assert.Equal(293.6, timer.ElapsedSeconds - waitBeforeDispatch, precision: 3);
    }

    [Fact]
    public void TrialTimesSeparatesParserWaitAndKeepsExclusiveSumWithinTotal()
    {
        var phases = new[]
        {
            new TrialPhase(TrialPhaseNames.CliPrequeue, 10),
            new TrialPhase(TrialPhaseNames.ParseBefore, 5),
            new TrialPhase(TrialPhaseNames.Export, 1.2),
            new TrialPhase(TrialPhaseNames.ParseAfter, 137.6),
            new TrialPhase(TrialPhaseNames.ParserSlotWait, 602.9),
            new TrialPhase(TrialPhaseNames.ParserOverlap, 40),
        };

        var timing = TrialTimes.Totalled(phases, totalSeconds: 760, parsedAgain: null);

        Assert.Equal(602.9, timing.ParserWaitSeconds);
        var additiveSum = timing.Phases
            .Where(phase => !TrialPhaseNames.IsPartOfAnother(phase.Name))
            .Sum(phase => phase.Seconds);
        Assert.True(additiveSum <= timing.TotalSeconds + 0.001,
            $"Expected additive phases ({additiveSum}) <= totalSeconds ({timing.TotalSeconds}).");
    }

    [Fact]
    public void TrialTimesOfIncludesBeforeSlotWaitFromCliPhasesInTotal()
    {
        var inputJson = JsonSerializer.Serialize(new
        {
            cliPhases = new[]
            {
                new { name = TrialPhaseNames.CliPrequeue, seconds = 15.0 },
                new { name = TrialPhaseNames.ParseBefore, seconds = 2.2 },
                new { name = TrialPhaseNames.ParserSlotWait, seconds = 406.8 },
            },
        });
        var resultJson = JsonSerializer.Serialize(new
        {
            phases = new[]
            {
                new { name = TrialPhaseNames.CliPrequeue, seconds = 15.0 },
                new { name = TrialPhaseNames.ParseBefore, seconds = 2.2 },
                new { name = TrialPhaseNames.ParserSlotWait, seconds = 406.8 },
                new { name = TrialPhaseNames.ParseAfter, seconds = 10.0 },
            },
        });
        var job = new JobRecord(
            JobId: "job/test", ProjectKey: "proj", Kind: "trial", Status: JobStatus.Completed,
            Attempt: 1, InputJson: inputJson, ResultJson: resultJson,
            CreatedUtc: "2026-12-29T00:00:00.0000000Z", UpdatedUtc: "2026-12-29T00:00:10.0000000Z");

        var timing = TrialTimes.Of(job)!;

        Assert.Equal(434.0, timing.TotalSeconds, precision: 3);
        Assert.Equal(406.8, timing.ParserWaitSeconds);
        Assert.Equal(0, timing.NotNamedSeconds);
        Assert.DoesNotContain(timing.Phases, phase => TrialPhaseNames.IsResidual(phase.Name));
    }

    [Fact]
    public void TrialTimesSurfacesUnaccountedTimeAsNotNamedAndClampsNegativeResidualToZero()
    {
        var phases = new[]
        {
            new TrialPhase(TrialPhaseNames.Setup, 2.5),
            new TrialPhase(TrialPhaseNames.ReuseCheck, 1.5),
            new TrialPhase(TrialPhaseNames.ParseAfter, 20.0),
            new TrialPhase(TrialPhaseNames.Commit, 3.0),
            new TrialPhase(TrialPhaseNames.ParserOverlap, 5.0),
        };

        var withGap = TrialTimes.Totalled(phases, totalSeconds: 30.2, parsedAgain: null);
        Assert.Equal(3.2, withGap.NotNamedSeconds, precision: 3);
        var residual = Assert.Single(withGap.Phases, phase => phase.Name == TrialPhaseNames.NotNamed);
        Assert.Equal(3.2, residual.Seconds, precision: 3);
        Assert.Equal("Took 30 s: after parse 20 s, not named 3 s",
            TrialTimes.Line(withGap.TotalSeconds, withGap.Phases, parsedAgain: null));

        var table = TrialPhaseTable.Render(withGap.Phases);
        Assert.Contains("not named", table, StringComparison.Ordinal);
        Assert.Contains("setup", table, StringComparison.Ordinal);
        Assert.Contains("reuse-check", table, StringComparison.Ordinal);
        Assert.Contains("commit", table, StringComparison.Ordinal);

        var clamped = TrialTimes.Totalled(phases, totalSeconds: 25.0, parsedAgain: null);
        Assert.Equal(0, clamped.NotNamedSeconds);
        Assert.DoesNotContain(clamped.Phases, phase => TrialPhaseNames.IsResidual(phase.Name));

        var legacyOther = TrialTimes.Line(30, [new TrialPhase(TrialPhaseNames.Other, 4)], parsedAgain: null);
        Assert.Equal("Took 30 s: not named 4 s", legacyOther);
    }

    [Fact]
    public void TrialTimesSerializesNotNamedPhaseInJson()
    {
        var timing = TrialTimes.Totalled([new TrialPhase(TrialPhaseNames.ParseAfter, 10)], 14.5, null);
        var json = JsonSerializer.Serialize(timing.Phases);
        using var document = JsonDocument.Parse(json);
        var notNamed = document.RootElement.EnumerateArray()
            .Single(phase => phase.GetProperty("name").GetString() == TrialPhaseNames.NotNamed);
        Assert.Equal(4.5, notNamed.GetProperty("seconds").GetDouble(), precision: 3);
    }
}
