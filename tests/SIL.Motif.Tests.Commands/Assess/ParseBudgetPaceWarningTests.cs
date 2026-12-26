using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Output;
using Xunit;

namespace SIL.Motif.Tests.Assess;

public sealed class ParseBudgetPaceWarningTests
{
    private sealed class ManualClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Advance(TimeSpan by) => _ticks += by.Ticks;
    }

    [Fact]
    public void BelowWordOrElapsedThresholdDoesNotWarn()
    {
        var clock = new ManualClock();
        var warning = new ParseBudgetPaceWarning(
            TimeSpan.FromSeconds(100), clock,
            minimumWords: 20, minimumElapsed: TimeSpan.FromSeconds(10));

        // First observation establishes baseline.
        Assert.Null(warning.Observe(0, 200));

        // Enough elapsed time (15s), too few words (19 < 20).
        clock.Advance(TimeSpan.FromSeconds(15));
        Assert.Null(warning.Observe(19, 200));

        // Reset with a fresh tracker: enough words (25 >= 20), too little elapsed time (5s < 10s).
        var fastSampleClock = new ManualClock();
        var fastSample = new ParseBudgetPaceWarning(
            TimeSpan.FromSeconds(100), fastSampleClock,
            minimumWords: 20, minimumElapsed: TimeSpan.FromSeconds(10));
        Assert.Null(fastSample.Observe(0, 2000));
        fastSampleClock.Advance(TimeSpan.FromSeconds(5));
        Assert.Null(fastSample.Observe(25, 2000));
    }

    [Fact]
    public void OnPaceAndBorderlineRunsDoNotWarn()
    {
        var clock = new ManualClock();
        var warning = new ParseBudgetPaceWarning(
            TimeSpan.FromSeconds(120), clock,
            minimumWords: 20, minimumElapsed: TimeSpan.FromSeconds(10), margin: 1.15);

        Assert.Null(warning.Observe(0, 100));
        clock.Advance(TimeSpan.FromSeconds(20));
        // Rate: 1 word/s -> 80 remaining = 80s projected remaining vs 100s remaining budget.
        Assert.Null(warning.Observe(20, 100));

        // Borderline: 1 word/s, elapsed 20s, 130 total -> 110s remaining vs 100s budget (1.10x <= 1.15x margin).
        var borderline = ParseBudgetPaceWarning.Evaluate(
            limit: TimeSpan.FromSeconds(120), completed: 20, total: 130,
            parsingElapsed: TimeSpan.FromSeconds(20), totalElapsed: TimeSpan.FromSeconds(20),
            minimumWords: 20, minimumElapsed: TimeSpan.FromSeconds(10), margin: 1.15);
        Assert.Null(borderline);
    }

    [Fact]
    public void SlowRunExceedingLimitWarnsOnceWithRateProjectionAndGuidance()
    {
        var clock = new ManualClock();
        var warning = new ParseBudgetPaceWarning(
            TimeSpan.FromSeconds(120), clock,
            retryCommand: "motif assess --max-seconds",
            minimumWords: 10, minimumElapsed: TimeSpan.FromSeconds(5), margin: 1.15);

        Assert.Null(warning.Observe(0, 200));
        clock.Advance(TimeSpan.FromSeconds(20));

        // 10 words in 20s = 0.5 words/s; 190 remaining = 380s -> projected total ~400s vs 120s limit.
        var message = warning.Observe(10, 200);
        Assert.NotNull(message);
        Assert.Contains("0.5 words/s", message);
        Assert.Contains("10 done", message);
        Assert.Contains("190 remaining", message);
        Assert.Contains("~400s", message);
        Assert.Contains("120s limit", message);
        Assert.Contains("motif assess --max-seconds 600", message);
        Assert.Contains("inspect slow rules", message);

        // Subsequent observations must never emit a second warning.
        clock.Advance(TimeSpan.FromSeconds(20));
        Assert.Null(warning.Observe(20, 200));
        clock.Advance(TimeSpan.FromSeconds(20));
        Assert.Null(warning.Observe(30, 200));
    }

    [Fact]
    public void AlreadyResumedRunMeasuresPostResumeRateAndProjectsOnlyRemainingWords()
    {
        var clock = new ManualClock();
        var warning = new ParseBudgetPaceWarning(
            TimeSpan.FromSeconds(120), clock,
            minimumWords: 10, minimumElapsed: TimeSpan.FromSeconds(5), margin: 1.15);

        // 800 words were already resumed before parsing started.
        Assert.Null(warning.Observe(800, 900));
        clock.Advance(TimeSpan.FromSeconds(10));

        // Only 10 newly parsed words (810 - 800): rate is 1 word/s, so 90 remaining fits in 110s.
        Assert.Null(warning.Observe(810, 900));

        // 10 new words in 20s = 0.5 words/s; 190 remaining = 380s -> projected total ~400s vs 120s limit.
        var slowClock = new ManualClock();
        var slowResumed = new ParseBudgetPaceWarning(
            TimeSpan.FromSeconds(120), slowClock,
            minimumWords: 10, minimumElapsed: TimeSpan.FromSeconds(5), margin: 1.15);
        Assert.Null(slowResumed.Observe(800, 1000));
        slowClock.Advance(TimeSpan.FromSeconds(20));
        var message = slowResumed.Observe(810, 1000);
        Assert.NotNull(message);
        Assert.Contains("0.5 words/s", message);
        Assert.Contains("810 done", message);
        Assert.Contains("190 remaining", message);
        Assert.Contains("~400s", message);
    }

    [Fact]
    public void RunProjectedOverTwentyFourHoursSuggestsSplittingWords()
    {
        var message = ParseBudgetPaceWarning.Evaluate(
            limit: TimeSpan.FromSeconds(3600), completed: 100, total: 100000,
            parsingElapsed: TimeSpan.FromSeconds(100), totalElapsed: TimeSpan.FromSeconds(100),
            minimumWords: 20, minimumElapsed: TimeSpan.FromSeconds(10));

        Assert.NotNull(message);
        Assert.Contains("exceeds 24 hours", message);
        Assert.DoesNotContain("--max-seconds", message);
    }

    [Fact]
    public void CompleteOrExpiredBudgetDoesNotWarn()
    {
        Assert.Null(ParseBudgetPaceWarning.Evaluate(
            limit: TimeSpan.FromSeconds(100), completed: 200, total: 200,
            parsingElapsed: TimeSpan.FromSeconds(50), totalElapsed: TimeSpan.FromSeconds(50)));

        Assert.Null(ParseBudgetPaceWarning.Evaluate(
            limit: TimeSpan.FromSeconds(100), completed: 20, total: 200,
            parsingElapsed: TimeSpan.FromSeconds(100), totalElapsed: TimeSpan.FromSeconds(100)));
    }

    [Fact]
    public void ObserveAndNoticeCollectsSingleWarningWithoutWritingToStdout()
    {
        var clock = new ManualClock();
        var warning = new ParseBudgetPaceWarning(
            TimeSpan.FromSeconds(60), clock,
            minimumWords: 5, minimumElapsed: TimeSpan.FromSeconds(5), margin: 1.15);

        using var scope = InvocationOutput.Begin(standardError: null, NoticeMode.Collect);
        Assert.False(warning.ObserveAndNotice(0, 100));
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.True(warning.ObserveAndNotice(5, 100));
        Assert.False(warning.ObserveAndNotice(10, 100));

        var notice = Assert.Single(scope.Notices);
        Assert.Equal(NoticeKinds.Warning, notice.Kind);
        Assert.Contains("0.5 words/s", notice.Text);
        Assert.Contains("motif trial --max-seconds", notice.Text);
    }

    [Fact]
    public void ExcludedSlotWaitPreventsFalsePaceWarning()
    {
        var clock = new ManualClock();
        var slotWait = TimeSpan.Zero;
        var warning = new ParseBudgetPaceWarning(
            TimeSpan.FromSeconds(60), clock,
            minimumWords: 5, minimumElapsed: TimeSpan.FromSeconds(5), margin: 1.15,
            excludedWait: () => slotWait);

        slotWait = TimeSpan.FromSeconds(50);
        clock.Advance(TimeSpan.FromSeconds(50));
        Assert.Null(warning.Observe(0, 45));
        clock.Advance(TimeSpan.FromSeconds(5));
        // 20 words in 5s projects 6.25s left; without excluding 50s wait only 5s remain.
        Assert.Null(warning.Observe(20, 45));
    }

    [Fact]
    public void SlotWaitAfterParseStartDoesNotTriggerFalsePaceWarning()
    {
        var clock = new ManualClock();
        var slotWait = TimeSpan.FromSeconds(30);
        var warning = new ParseBudgetPaceWarning(
            TimeSpan.FromSeconds(60), clock, elapsedBeforeStart: TimeSpan.FromSeconds(5),
            minimumWords: 5, minimumElapsed: TimeSpan.FromSeconds(5), margin: 1.15,
            excludedWait: () => slotWait);

        // First progress sets parse start and baseline wait (30s).
        Assert.Null(warning.Observe(1, 45));
        // Simulate a 100s slot wait between partitions after parsing started.
        slotWait += TimeSpan.FromSeconds(100);
        clock.Advance(TimeSpan.FromSeconds(100));
        // Parse 20 more words in 5s of active time (4 words/s, ~11s active remaining << 50s left).
        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Null(warning.Observe(21, 45));
    }
}
