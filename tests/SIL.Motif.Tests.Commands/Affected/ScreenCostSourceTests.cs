using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using SIL.Motif.Commands.Affected;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Model;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands.Affected;

/// <summary>Pins the time limits the screen test, the sample parse and a capped screen give the parser.</summary>
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class ScreenCostSourceTests(PristineProjectFixture pristine)
{
    private static readonly string[] Words = ["alpha", "beta"];

    private sealed class Fake(Func<PanGlossRequest, TimeSpan?, CancellationToken, PanGlossOutcome> run) : IPanGlossInvoker
    {
        public List<(PanGlossRequest Request, TimeSpan? Cap)> Calls { get; } = [];

        public Task<PanGlossOutcome> RunAsync(PanGlossRequest request, string label, CancellationToken cancellationToken,
            TimeSpan? wallClockCap = null)
        {
            Calls.Add((request, wallClockCap));
            return Task.FromResult(run(request, wallClockCap, cancellationToken));
        }
    }

    private AffectedMarks Marks()
    {
        using var cache = pristine.NewScratch();
        return AffectedMarks.Compute([new OperationEnvelope(CanonicalId.Mint("op/"), "grammar/moForm/setForm",
            target: CanonicalId.FromGuid(pristine.Seed.FirstLexemeFormId), after: JsonSerializer.SerializeToElement(new { ws = "x", text = "y" }))], cache, cache);
    }

    private T WithInput<T>(AffectedBudget budget, TimeSpan? costCap, Func<MarkedScreenInput, T> use)
    {
        using var temp = TestTempDirectory.Create("motif-screen-cost-");
        var grammar = temp.Combine("grammar.fwdata");
        File.WriteAllBytes(grammar, []);
        return use(new MarkedScreenInput(grammar, grammar, Marks(), Words, "project.fwdata") { Budget = budget, CostCap = costCap });
    }

    private static PanGlossOutcome Done(PanGlossRequest.Screen screen, string? stopReason = null)
    {
        File.WriteAllLines(screen.RowsPath, Words.Select((word, index) => JsonSerializer.Serialize(new Dictionary<string, object?>
            { ["type"] = "screen-row", ["index"] = index, ["wordform"] = word, ["outcome"] = "no", ["affected"] = "no" })));
        var summary = new Dictionary<string, object?>
        {
            ["build"] = new Dictionary<string, object?> { ["status"] = "built" }, ["runSeconds"] = 2.5, ["buildSeconds"] = 9,
            ["queries"] = new Dictionary<string, object?>
            {
                ["a"] = new Dictionary<string, object?> { ["status"] = "followed", ["buildSeconds"] = 0.5 },
                ["b"] = new Dictionary<string, object?> { ["status"] = "followed", ["buildSeconds"] = 0.25 },
            },
        };
        if (stopReason is not null) summary["stopReason"] = stopReason;
        File.WriteAllText(screen.SummaryPath, JsonSerializer.Serialize(summary));
        return new PanGlossOutcome.Completed("", "", TimeSpan.Zero);
    }

    [Fact]
    public void TheSecondSideGetsWhatTheFirstLeftOfTheCapAndRunningOutIsNotTheBudget()
    {
        using var clock = new SteppedClock(DateTimeOffset.UnixEpoch);
        using var budget = new AffectedBudget(TimeSpan.FromMinutes(30), clock);
        var sides = 0;
        var invoker = new Fake((request, cap, _) =>
        {
            if (++sides == 1)
            {
                clock.Advance(TimeSpan.FromSeconds(8));
                return Done((PanGlossRequest.Screen)request);
            }
            return new PanGlossOutcome.TimedOut(cap!.Value, "stopped");
        });

        var run = WithInput(budget, TimeSpan.FromSeconds(10), input => new MarkedScreenSource(invoker).Screen(input, _ => { }, CancellationToken.None));

        Assert.Equal([TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(2)], invoker.Calls.Select(call => call.Cap!.Value));
        Assert.Equal("screen-stopped:cost", run.WholeCorpusReason);
        Assert.False(budget.Exceeded);
    }

    [Fact]
    public void AScreenThatStopsItselfAtTheCapIsStoppedForCost()
    {
        using var budget = new AffectedBudget(TimeSpan.FromMinutes(30), new SteppedClock(DateTimeOffset.UnixEpoch));
        var invoker = new Fake((request, _, _) => Done((PanGlossRequest.Screen)request, "deadline"));

        var run = WithInput(budget, TimeSpan.FromSeconds(10), input => new MarkedScreenSource(invoker).Screen(input, _ => { }, CancellationToken.None));

        Assert.Equal("screen-stopped:cost", run.WholeCorpusReason);
        Assert.Single(invoker.Calls);
    }

    [Fact]
    public void ATestScreenIsGivenItsLimitAndOneThatAnswersNothingIsNoAnswer()
    {
        using var clock = new SteppedClock(DateTimeOffset.UnixEpoch);
        using var budget = new AffectedBudget(TimeSpan.FromMinutes(30), clock);
        var invoker = new Fake((_, cap, _) =>
        {
            clock.Advance(cap!.Value);
            return new PanGlossOutcome.TimedOut(cap.Value, "stopped");
        });

        var probe = WithInput(budget, null, input => new MarkedScreenSource(invoker).Probe(input, TimeSpan.FromSeconds(20), CancellationToken.None));

        var call = Assert.Single(invoker.Calls);
        Assert.Equal(TimeSpan.FromSeconds(20), call.Cap);
        Assert.Equal(18_000, ((PanGlossRequest.Screen)call.Request).DeadlineMs);
        Assert.False(probe.Answered);
        Assert.Null(probe.Failed);
        Assert.False(budget.Exceeded);
    }

    [Fact]
    public void ATestScreensQueryBuildIsTheSumOverItsQueriesNotTheSummaryBuild()
    {
        using var budget = new AffectedBudget(TimeSpan.FromMinutes(30), new SteppedClock(DateTimeOffset.UnixEpoch));
        var invoker = new Fake((request, _, _) => Done((PanGlossRequest.Screen)request));

        var probe = WithInput(budget, null, input => new MarkedScreenSource(invoker).Probe(input, TimeSpan.FromSeconds(20), CancellationToken.None));

        Assert.Equal((true, 2.5, 0.75), (probe.Answered, probe.RunSeconds, probe.BuildSeconds));
    }

    [Fact]
    public async Task AScreenPastItsCapIsKilledThoughItIgnoresThePoliteStop()
    {
        using var temp = TestTempDirectory.Create("motif-screen-kill-");
        var grammar = temp.Combine("grammar.fwdata");
        File.WriteAllBytes(grammar, []);
        var heartbeat = temp.Combine("heartbeat.txt");
        var processIdPath = temp.Combine("parser.pid");
        FakeParser.Behave(Path.GetDirectoryName(grammar)!, new { heartbeatPath = heartbeat, processIdPath, ignoreTermination = true });
        using var invoker = new PanGlossInvoker(FakeParser.ExecutablePath);

        // A loaded host may start the parser later than a short cap, so the cap grows until it has started.
        foreach (var cap in new[] { 3, 15, 60 })
        {
            using var budget = new AffectedBudget(TimeSpan.FromMinutes(5), TimeProvider.System);
            var run = new MarkedScreenSource(invoker).Screen(
                new MarkedScreenInput(grammar, grammar, Marks(), Words, null) { Budget = budget, CostCap = TimeSpan.FromSeconds(cap) },
                _ => { }, CancellationToken.None);
            Assert.Equal("screen-stopped:cost", run.WholeCorpusReason);
            if (File.Exists(processIdPath)) break;
        }

        using var parser = FindProcess(int.Parse(File.ReadAllText(processIdPath), CultureInfo.InvariantCulture));
        if (parser is not null) await Wait.Bound(parser.WaitForExitAsync(), "the screen past its cap exited");
    }

    private static Process? FindProcess(int id)
    {
        try { return Process.GetProcessById(id); }
        catch (ArgumentException) { return null; }
    }

    [Fact]
    public void ASampleParseCountsOneSecondFromTheFirstWordStartedAndNotTheLoad()
    {
        using var clock = new SteppedClock(DateTimeOffset.UnixEpoch);
        using var budget = new AffectedBudget(TimeSpan.FromMinutes(30), clock);
        var invoker = new Fake((request, _, token) =>
        {
            var batch = (PanGlossRequest.Batch)request;
            clock.Advance(TimeSpan.FromSeconds(40));
            batch.OnProgress!(new TrialWordProgress(0, 2, "alpha"));
            clock.Advance(TimeSpan.FromMilliseconds(600));
            batch.OnProgress!(new TrialWordProgress(1, 2, "beta"));
            Assert.False(token.IsCancellationRequested);
            clock.Advance(TimeSpan.FromMilliseconds(600));
            Assert.True(token.IsCancellationRequested);
            return new PanGlossOutcome.Cancelled();
        });

        var sample = WithInput(budget, null, input => new MarkedScreenSource(invoker)
            .SampleParse(input, null, ScreenCostRule.ParseSampleWindow, CancellationToken.None));

        Assert.Equal(new ParseSample(1, TimeSpan.FromSeconds(1)), sample);
    }
}
