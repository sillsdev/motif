using System.Text.Json;
using SIL.Motif.Commands.Affected;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands.Affected;

/// <summary>Pins that one budget ends every affected screen in a set or a labelled whole-corpus fallback, with no real parser and no long wait.</summary>
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class AffectedBudgetTests(PristineProjectFixture pristine)
{
    private static readonly string[] Words = ["alpha", "beta"];

    private sealed class Fake(Func<PanGlossRequest.Screen, string, TimeSpan?, CancellationToken, Task<PanGlossOutcome>> run) : IPanGlossInvoker
    {
        public List<(string Label, TimeSpan? Cap, TimeSpan? SlotWait)> Calls { get; } = [];
        public bool SawCancellation { get; private set; }

        public async Task<PanGlossOutcome> RunAsync(PanGlossRequest request, string label, CancellationToken cancellationToken, TimeSpan? wallClockCap = null)
        {
            Calls.Add((label, wallClockCap, PanGlossSlotWait.Current?.Timeout));
            try { return await run((PanGlossRequest.Screen)request, label, wallClockCap, cancellationToken); }
            catch (OperationCanceledException) { SawCancellation = true; return new PanGlossOutcome.Cancelled(); }
        }
    }

    private AffectedMarks Marks()
    {
        using var cache = pristine.NewScratch();
        return AffectedMarks.Compute([new OperationEnvelope(CanonicalId.Mint("op/"), "grammar/moForm/setForm",
            target: CanonicalId.FromGuid(pristine.Seed.FirstLexemeFormId), after: JsonSerializer.SerializeToElement(new { ws = "x", text = "y" }))], cache, cache);
    }

    private static MarkedScreenRun Screen(IPanGlossInvoker invoker, AffectedMarks marks, AffectedBudget budget,
        CancellationToken token = default, Action<string>? notice = null)
    {
        using var temp = TestTempDirectory.Create("motif-affected-budget-");
        var grammar = temp.Combine("grammar.fwdata");
        File.WriteAllBytes(grammar, []);
        return new MarkedScreenSource(invoker).Screen(
            new MarkedScreenInput(grammar, grammar, marks, Words, "project.fwdata") { Budget = budget }, notice ?? (_ => { }), token);
    }

    private static PanGlossOutcome Done(PanGlossRequest.Screen screen, string name, string[] rows)
    {
        File.WriteAllLines(screen.RowsPath, rows);
        File.WriteAllText(screen.SummaryPath, JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["build"] = new Dictionary<string, object?> { ["status"] = "built" },
            ["queries"] = new Dictionary<string, object?> { [name] = new Dictionary<string, object?> { ["status"] = "followed" } },
        }));
        return new PanGlossOutcome.Completed("", "", TimeSpan.Zero);
    }

    private static string[] NoRows() => [.. Words.Select((word, index) => JsonSerializer.Serialize(new Dictionary<string, object?>
        { ["type"] = "screen-row", ["index"] = index, ["wordform"] = word, ["outcome"] = "no", ["affected"] = "no" }))];

    [Fact]
    public void TheSlotWaitIsAThirdOfTheBudgetCountedOverBothSidesAndNeverMoreThanWhatIsLeft()
    {
        var clock = new SteppedClock(DateTimeOffset.UnixEpoch);
        using var budget = new AffectedBudget(TimeSpan.FromMinutes(30), clock);
        Assert.Equal(TimeSpan.FromMinutes(10), budget.SlotWaitAllowance);
        budget.AddSlotWait(TimeSpan.FromMinutes(4));
        Assert.Equal(TimeSpan.FromMinutes(6), budget.SlotWaitAllowance);
        clock.Advance(TimeSpan.FromMinutes(27));
        Assert.Equal(TimeSpan.FromMinutes(3), budget.SlotWaitAllowance);
        budget.AddSlotWait(TimeSpan.FromMinutes(6));
        Assert.Equal(TimeSpan.Zero, budget.SlotWaitAllowance);
        clock.Advance(TimeSpan.FromMinutes(5));
        Assert.True(budget.Exhausted);
        Assert.Equal(TimeSpan.Zero, budget.Remaining);
    }

    [Fact]
    public void TheDefaultIsThirtyMinutesAndAFlagOutranksTheProjectSetting()
    {
        using var none = AffectedBudget.Resolve(null, null);
        using var project = AffectedBudget.Resolve(null, 120_000);
        using var flag = AffectedBudget.Resolve(60_000, 120_000);
        Assert.Equal(TimeSpan.FromMinutes(30), none.Total);
        Assert.Equal(TimeSpan.FromMinutes(2), project.Total);
        Assert.Equal(TimeSpan.FromMinutes(1), flag.Total);
        Assert.Throws<ArgumentOutOfRangeException>(() => AffectedBudget.Resolve(0, null));
    }

    [Fact]
    public void ASideCapNeverOutlastsTheBudgetAndALongFormulaIsHeldToWhatIsLeft()
    {
        using var budget = new AffectedBudget(TimeSpan.FromMinutes(30), new SteppedClock(DateTimeOffset.UnixEpoch));
        Assert.Equal(TimeSpan.FromMinutes(30), budget.Cap(TimeSpan.FromHours(6), out var bound));
        Assert.True(bound);
        Assert.Equal(TimeSpan.FromMinutes(12), budget.Cap(TimeSpan.FromMinutes(12), out bound));
        Assert.False(bound);
        Assert.Equal(TimeSpan.FromMinutes(30), budget.Cap(Timeout.InfiniteTimeSpan, out bound));
        Assert.True(bound);
    }

    [Fact]
    public void ANormalRunEndsInASetWithinTheBudgetAndEachSideIsCappedAndBoundedInItsSlotWait()
    {
        var marks = Marks();
        var name = marks.Queries.Single().Name;
        var invoker = new Fake((screen, _, _, _) => Task.FromResult(Done(screen, name, NoRows())));
        using var budget = new AffectedBudget(TimeSpan.FromMinutes(30), new SteppedClock(DateTimeOffset.UnixEpoch));

        var run = Screen(invoker, marks, budget);

        Assert.Null(run.WholeCorpusReason);
        Assert.False(budget.Exceeded);
        Assert.Equal(2, invoker.Calls.Count);
        Assert.All(invoker.Calls, call =>
        {
            Assert.True(call.Cap <= TimeSpan.FromMinutes(30));
            Assert.True(call.SlotWait <= TimeSpan.FromMinutes(10));
        });
    }

    [Fact]
    public void ASlotWaitThatRunsOutIsTheWholeCorpusLabelledBudgetSlots()
    {
        var marks = Marks();
        var invoker = new Fake((_, _, _, _) => Task.FromResult<PanGlossOutcome>(
            new PanGlossOutcome.Unavailable("The machine's PanGloss parser slots stayed busy.") { SlotsBusy = true }));
        using var budget = new AffectedBudget(TimeSpan.FromMinutes(30), new SteppedClock(DateTimeOffset.UnixEpoch));

        var run = Screen(invoker, marks, budget);

        Assert.Equal("screen-unavailable:budget-slots", run.WholeCorpusReason);
        Assert.Single(invoker.Calls);
        Assert.Equal("slots", budget.ExceededDuring);
        Assert.Contains("slots stayed busy", run.FailureDetail);
    }

    [Fact]
    public void ASideThatNeverFinishesIsStoppedAtTheDeadlineAndTheWholeCorpusIsLabelledBudget()
    {
        var marks = Marks();
        var invoker = new Fake(async (_, _, _, token) => { await Task.Delay(Timeout.Infinite, token); return null!; });
        using var budget = new AffectedBudget(TimeSpan.FromMilliseconds(300));
        var clock = System.Diagnostics.Stopwatch.StartNew();

        var run = Screen(invoker, marks, budget);

        Assert.Equal("screen-unavailable:budget", run.WholeCorpusReason);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30), "The run did not end near its budget.");
        Assert.True(invoker.SawCancellation, "The parser run was not told to stop, so its child would be left running.");
        Assert.Equal("before", budget.ExceededDuring);
        Assert.Single(invoker.Calls);
    }

    [Fact]
    public void ASideTheParserTimesOutAtTheBudgetCapIsLabelledBudgetButAtItsOwnFormulaStaysATimeout()
    {
        var marks = Marks();
        using var bound = new AffectedBudget(TimeSpan.FromMinutes(2), new SteppedClock(DateTimeOffset.UnixEpoch));
        var capped = new Fake((_, _, cap, _) => Task.FromResult<PanGlossOutcome>(new PanGlossOutcome.TimedOut(cap!.Value, "stopped")));
        Assert.Equal("screen-unavailable:budget", Screen(capped, marks, bound).WholeCorpusReason);

        using var roomy = new AffectedBudget(TimeSpan.FromDays(10), new SteppedClock(DateTimeOffset.UnixEpoch));
        var own = new Fake((_, _, cap, _) => Task.FromResult<PanGlossOutcome>(new PanGlossOutcome.TimedOut(cap!.Value, "stopped")));
        Assert.Equal("screen-unavailable:before-timed-out", Screen(own, marks, roomy).WholeCorpusReason);
    }

    [Fact]
    public void ABudgetSpentByTheFirstSideLeavesTheSecondUnstartedAndTheRowReadStopsToo()
    {
        var marks = Marks();
        var name = marks.Queries.Single().Name;
        var clock = new SteppedClock(DateTimeOffset.UnixEpoch);
        using var budget = new AffectedBudget(TimeSpan.FromMinutes(5), clock);
        var invoker = new Fake((screen, _, _, _) =>
        {
            clock.Advance(TimeSpan.FromMinutes(6));
            return Task.FromResult(Done(screen, name, NoRows()));
        });

        var run = Screen(invoker, marks, budget);

        Assert.Equal("screen-unavailable:budget", run.WholeCorpusReason);
        Assert.Single(invoker.Calls);
        Assert.Equal("rows", budget.ExceededDuring);
    }

    private static PanGlossOutcome Stopped(PanGlossRequest.Screen screen, string name, string summaryJson)
    {
        File.WriteAllLines(screen.RowsPath, NoRows());
        File.WriteAllText(screen.SummaryPath, summaryJson);
        return new PanGlossOutcome.Completed("", "", TimeSpan.Zero);
    }

    [Theory]
    [InlineData("{\"build\":{\"status\":\"stopped\",\"reason\":\"cancelled\"},\"stopReason\":\"cancelled\",\"wordforms\":{\"rows\":2000,\"distinct\":0,\"done\":0}}")]
    [InlineData("{\"build\":{\"status\":\"built\"},\"stopReason\":\"cancelled\",\"wordforms\":{\"rows\":2000,\"done\":640}}")]
    public void AScreenThatStoppedEarlyIsNeverReadAsNoAndIsLabelledStopped(string summary)
    {
        var marks = Marks();
        var invoker = new Fake((screen, _, _, _) => Task.FromResult(Stopped(screen, "", summary)));
        using var budget = new AffectedBudget(TimeSpan.FromMinutes(30), new SteppedClock(DateTimeOffset.UnixEpoch));

        var run = Screen(invoker, marks, budget);

        Assert.Equal("screen-unavailable:before-stopped", run.WholeCorpusReason);
        Assert.Single(invoker.Calls);
        Assert.Empty(run.Words);
    }

    [Fact]
    public void AQueryBuildStopRefusesEveryQueryAndLandsInTheRefusedQueryFallback()
    {
        var marks = Marks();
        var name = marks.Queries.Single().Name;
        var invoker = new Fake((screen, _, _, _) => Task.FromResult(Stopped(screen, name,
            "{\"build\":{\"status\":\"built\"},\"stopReason\":\"cancelled\",\"wholeCorpus\":true,\"queries\":{\"" + name +
            "\":{\"status\":\"refused\",\"code\":\"stopped.cancelled\"}},\"wordforms\":{\"rows\":2000,\"distinct\":0,\"done\":0}}")));
        using var budget = new AffectedBudget(TimeSpan.FromMinutes(30), new SteppedClock(DateTimeOffset.UnixEpoch));

        var run = Screen(invoker, marks, budget);

        Assert.Null(run.WholeCorpusReason);
        Assert.Equal(new MarkedFallback(name, "before", "stopped.cancelled"), Assert.Single(run.Fallbacks));
        Assert.Empty(run.Words);
        Assert.False(budget.Exceeded);
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-5L)]
    [InlineData(86_400_001L)]
    [InlineData(long.MaxValue)]
    public void ABudgetOutsideOneMillisecondToADayIsRefusedNeverPassedToATimer(long budgetMs)
    {
        var outcome = SubjectQueryCommand.Run(new SubjectQueryRequest("project.fwdata", "affected", At: "proposal-1", BudgetMs: budgetMs), TestActors.Person);

        Assert.False(outcome.Succeeded);
        Assert.Contains("--budget-ms", outcome.Refusal!.Message);
        Assert.Equal("query.", outcome.Refusal.Code[..6]);
    }

    [Fact]
    public void AParserChildThatIsKilledMidScreenIsLabelledAndNeverReadAsNo()
    {
        var marks = Marks();
        var invoker = new Fake((_, _, _, _) => Task.FromResult<PanGlossOutcome>(new PanGlossOutcome.Refused(137, "Killed", "", "pangloss screen was killed")));
        using var budget = new AffectedBudget(TimeSpan.FromMinutes(30), new SteppedClock(DateTimeOffset.UnixEpoch));

        var run = Screen(invoker, marks, budget);

        Assert.StartsWith("screen-unavailable:before-", run.WholeCorpusReason);
        Assert.Empty(run.Words);
        Assert.Single(invoker.Calls);
    }

    [Fact]
    public void AStoppedScreenAfterTheBudgetRanOutIsLabelledBudget()
    {
        var marks = Marks();
        var clock = new SteppedClock(DateTimeOffset.UnixEpoch);
        using var budget = new AffectedBudget(TimeSpan.FromMinutes(5), clock);
        var invoker = new Fake((screen, _, _, _) =>
        {
            clock.Advance(TimeSpan.FromMinutes(6));
            return Task.FromResult(Stopped(screen, "", "{\"build\":{\"status\":\"built\"},\"stopReason\":\"deadline\"}"));
        });

        Assert.Equal("screen-unavailable:budget", Screen(invoker, marks, budget).WholeCorpusReason);
        Assert.Equal("before", budget.ExceededDuring);
    }

    [Fact]
    public void EachSideIsGivenTheBudgetsRemainingTimeLessAGraceAsItsOwnDeadline()
    {
        var marks = Marks();
        var clock = new SteppedClock(DateTimeOffset.UnixEpoch);
        using var budget = new AffectedBudget(TimeSpan.FromMinutes(5), clock);
        var deadlines = new List<long?>();
        var invoker = new Fake((screen, _, _, _) =>
        {
            deadlines.Add(screen.DeadlineMs);
            clock.Advance(TimeSpan.FromMinutes(2));
            return Task.FromResult(Done(screen, "x", NoRows()));
        });

        Screen(invoker, marks, budget);

        Assert.Equal(2, deadlines.Count);
        var total = (long)TimeSpan.FromMinutes(5).TotalMilliseconds;
        var grace = (long)MarkedScreenSource.DeadlineGrace(TimeSpan.FromMinutes(5)).TotalMilliseconds;
        Assert.Equal(total - grace, deadlines[0]);
        var secondGrace = (long)MarkedScreenSource.DeadlineGrace(TimeSpan.FromMinutes(3)).TotalMilliseconds;
        Assert.Equal(total - (long)TimeSpan.FromMinutes(2).TotalMilliseconds - secondGrace, deadlines[1]);
        Assert.True(grace > 0 && grace < total);
    }

    [Fact]
    public void ADeadlineGraceNeverLeavesLessThanOneMillisecond()
    {
        Assert.Equal(1, MarkedScreenSource.DeadlineMs(TimeSpan.FromMilliseconds(1)));
        Assert.Equal(1, MarkedScreenSource.DeadlineMs(TimeSpan.Zero));
        Assert.True(MarkedScreenSource.DeadlineMs(TimeSpan.FromSeconds(10)) is > 0 and < 10_000);
        Assert.Equal(60_000 - (long)MarkedScreenSource.DeadlineGrace(TimeSpan.FromMinutes(1)).TotalMilliseconds,
            MarkedScreenSource.DeadlineMs(TimeSpan.FromMinutes(1)));
    }

    // A screen that honours --deadline-ms: it answers the first two words, then stops and says so.
    private static PanGlossOutcome StopsAtItsDeadline(PanGlossRequest.Screen screen)
    {
        Assert.NotNull(screen.DeadlineMs);
        File.WriteAllLines(screen.RowsPath, NoRows().Take(2));
        File.WriteAllText(screen.SummaryPath, "{\"build\":{\"status\":\"built\"},\"stopReason\":\"deadline\"," +
            "\"wordforms\":{\"rows\":5,\"distinct\":5,\"done\":2}}");
        return new PanGlossOutcome.Completed("", "", TimeSpan.Zero);
    }

    [Fact]
    public void AScreenThatStopsAtItsDeadlineIsReportedAsPartialWithItsRowsDoneAndNeverAsComplete()
    {
        var marks = Marks();
        var invoker = new Fake((screen, _, _, _) => Task.FromResult(StopsAtItsDeadline(screen)));
        using var budget = new AffectedBudget(TimeSpan.FromMinutes(5), new SteppedClock(DateTimeOffset.UnixEpoch));

        var run = Screen(invoker, marks, budget);

        Assert.Equal(AffectedBudget.TotalReason, run.WholeCorpusReason);
        Assert.Empty(run.Words);
        Assert.Contains("2 of 5 words", run.FailureDetail);
        Assert.Equal("before", budget.ExceededDuring);
        Assert.Single(invoker.Calls);
    }

    [Fact]
    public void AScreenThatStopsAtAFormulaCapBelowTheBudgetIsLabelledTimedOutNotBudget()
    {
        var marks = Marks();
        var invoker = new Fake((screen, _, _, _) => Task.FromResult(StopsAtItsDeadline(screen)));
        using var budget = new AffectedBudget(TimeSpan.FromDays(10), new SteppedClock(DateTimeOffset.UnixEpoch));

        var run = Screen(invoker, marks, budget);

        Assert.Equal("screen-unavailable:before-timed-out", run.WholeCorpusReason);
        Assert.Contains("2 of 5 words", run.FailureDetail);
        Assert.False(budget.Exceeded);
    }

    [Fact]
    public void ACancelledPartialScreenNamesItsRowsDoneToo()
    {
        var marks = Marks();
        var invoker = new Fake((screen, _, _, _) =>
        {
            File.WriteAllLines(screen.RowsPath, NoRows().Take(1));
            File.WriteAllText(screen.SummaryPath, "{\"build\":{\"status\":\"built\"},\"stopReason\":\"cancelled\",\"wordforms\":{\"rows\":2,\"done\":1}}");
            return Task.FromResult<PanGlossOutcome>(new PanGlossOutcome.Completed("", "", TimeSpan.Zero));
        });
        using var budget = new AffectedBudget(TimeSpan.FromMinutes(30), new SteppedClock(DateTimeOffset.UnixEpoch));

        var run = Screen(invoker, marks, budget);

        Assert.Equal("screen-unavailable:before-stopped", run.WholeCorpusReason);
        Assert.Contains("1 of 2 words", run.FailureDetail);
    }

    [Fact]
    public void ACallerCancellationStillCancelsInsteadOfBecomingAFallback()
    {
        var marks = Marks();
        using var cancel = new CancellationTokenSource();
        var invoker = new Fake(async (_, _, _, token) => { cancel.Cancel(); await Task.Delay(Timeout.Infinite, token); return null!; });
        using var budget = new AffectedBudget(TimeSpan.FromMinutes(30));

        Assert.ThrowsAny<OperationCanceledException>(() => Screen(invoker, marks, budget, cancel.Token));
        Assert.False(budget.Exceeded);
    }

    [Fact]
    public void ATrialBudgetCountsOnlyActiveTimeAndNeverCapsTheSlotWait()
    {
        var clock = new SteppedClock(DateTimeOffset.UnixEpoch);
        using var budget = new AffectedBudget(TimeSpan.FromMinutes(30), clock, boundSlotWait: false);
        Assert.Null(budget.SlotWaitAllowance);
        Assert.False(budget.BoundSlotWait);

        clock.Advance(TimeSpan.FromMinutes(5));
        budget.BeginSlotWait();
        clock.Advance(TimeSpan.FromMinutes(45));
        Assert.False(budget.Token.IsCancellationRequested);
        Assert.False(budget.Exhausted);
        Assert.Equal(TimeSpan.FromMinutes(25), budget.Remaining);
        Assert.Equal(TimeSpan.FromMinutes(45), budget.SlotWait);

        budget.EndSlotWait();
        clock.Advance(TimeSpan.FromMinutes(24));
        Assert.False(budget.Token.IsCancellationRequested);
        Assert.Equal(TimeSpan.FromMinutes(1), budget.Remaining);
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.True(budget.Token.IsCancellationRequested);
        Assert.True(budget.Exhausted);
    }

    [Fact]
    public void ATrialSlotWaitLongerThanAThirdOrTotalBudgetStillProducesANarrowedRunAndReportsProgress()
    {
        var marks = Marks();
        var name = marks.Queries.Single().Name;
        var clock = new SteppedClock(DateTimeOffset.UnixEpoch);
        var notices = new List<string>();
        var first = true;
        var invoker = new Fake((screen, _, _, _) =>
        {
            if (first)
            {
                first = false;
                screen.OnAdmissionWait?.Invoke(true);
                clock.Advance(TimeSpan.FromMinutes(45));
                screen.OnAdmissionWait?.Invoke(false);
            }
            clock.Advance(TimeSpan.FromMinutes(1));
            return Task.FromResult(Done(screen, name, NoRows()));
        });
        using var budget = new AffectedBudget(TimeSpan.FromMinutes(30), clock, boundSlotWait: false);

        var run = Screen(invoker, marks, budget, notice: notices.Add);

        Assert.Null(run.WholeCorpusReason);
        Assert.False(budget.Exceeded);
        Assert.Equal(2, invoker.Calls.Count);
        Assert.All(invoker.Calls, call => Assert.Null(call.SlotWait));
        Assert.Equal(TimeSpan.FromMinutes(45), budget.SlotWait);
        Assert.Equal(TimeSpan.FromMinutes(28), budget.Remaining);
        Assert.Contains(notices, line => line.Contains("Waiting for a PanGloss parser slot", StringComparison.Ordinal));
    }

    [Fact]
    public void ATrialCancelledWhileWaitingForASlotStopsCleanly()
    {
        var marks = Marks();
        var clock = new SteppedClock(DateTimeOffset.UnixEpoch);
        using var cancel = new CancellationTokenSource();
        var invoker = new Fake(async (screen, _, _, token) =>
        {
            screen.OnAdmissionWait?.Invoke(true);
            clock.Advance(TimeSpan.FromMinutes(20));
            cancel.Cancel();
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { screen.OnAdmissionWait?.Invoke(false); }
            return null!;
        });
        using var budget = new AffectedBudget(TimeSpan.FromMinutes(30), clock, boundSlotWait: false);

        Assert.ThrowsAny<OperationCanceledException>(() => Screen(invoker, marks, budget, cancel.Token));
        Assert.True(invoker.SawCancellation);
        Assert.False(budget.Exceeded);
        Assert.Equal(TimeSpan.FromMinutes(20), budget.SlotWait);
        Assert.Equal(TimeSpan.FromMinutes(30), budget.Remaining);
    }

    [Fact]
    public void ATrialScreenDeadlineStillEndsASlowScreenOnceTheSlotIsGranted()
    {
        var marks = Marks();
        var clock = new SteppedClock(DateTimeOffset.UnixEpoch);
        var invoker = new Fake(async (screen, _, _, token) =>
        {
            screen.OnAdmissionWait?.Invoke(true);
            clock.Advance(TimeSpan.FromMinutes(45));
            Assert.False(token.IsCancellationRequested);
            screen.OnAdmissionWait?.Invoke(false);
            clock.Advance(TimeSpan.FromMinutes(30));
            await Task.Delay(Timeout.Infinite, token);
            return null!;
        });
        using var budget = new AffectedBudget(TimeSpan.FromMinutes(30), clock, boundSlotWait: false);

        var run = Screen(invoker, marks, budget);

        Assert.Equal(AffectedBudget.TotalReason, run.WholeCorpusReason);
        Assert.True(invoker.SawCancellation);
        Assert.Equal("before", budget.ExceededDuring);
        Assert.Equal(TimeSpan.FromMinutes(45), budget.SlotWait);
        Assert.Single(invoker.Calls);
    }

    [Fact]
    public void ATrialScreenPreservesAnExplicitAmbientWaitTimeout()
    {
        var marks = Marks();
        var name = marks.Queries.Single().Name;
        var clock = new SteppedClock(DateTimeOffset.UnixEpoch);
        var explicitTimeout = TimeSpan.FromSeconds(42);
        var invoker = new Fake((screen, _, _, _) => Task.FromResult(Done(screen, name, NoRows())));
        using var budget = new AffectedBudget(TimeSpan.FromMinutes(30), clock, boundSlotWait: false);

        using (PanGlossSlotWait.Begin("trial before-assess", "project.fwdata", explicitTimeout))
        {
            var run = Screen(invoker, marks, budget);
            Assert.Null(run.WholeCorpusReason);
        }

        Assert.Equal(2, invoker.Calls.Count);
        Assert.All(invoker.Calls, call => Assert.Equal(explicitTimeout, call.SlotWait));
    }
}
