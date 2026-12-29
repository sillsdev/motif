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
        Assert.DoesNotContain(timing.Phases, phase => phase.Name == TrialPhaseNames.Other);
    }
}
