using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Store;
using SIL.Motif.Host.Timing;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Collection(LcmCacheTestCollection.Name)]
[Trait("MotifTestLevel", "Integration")]
public sealed class AssessParseWaitTests(PristineProjectFixture pristine)
{
    private static AssessRequest OneWord(WalkthroughProject project) =>
        new(project.FwDataPath, new SelectionRequest(false, [], ["a-fast"], false, null));

    private static string Parser(WalkthroughProject project)
    {
        var parser = FakeParser.CopyRecordingInvocations(project.ManagedRoot);
        FakeParser.BehaveBesideExecutable(parser, new
        {
            streamProgress = true,
            words = new[] { new { word = "a-fast", outcome = "complete", elapsedMs = 10 } },
        });
        return parser;
    }

    [Fact]
    public async Task ASecondAssessWaitsForTheRunningParseThenSucceedsAndSaysItWaited()
    {
        using var project = new WalkthroughProject(pristine);
        var parser = Parser(project);
        using var database = ProjectMotifDatabase.Open(project.FwDataPath);
        using var held = ProjectParseLease.TryAcquire(database)!;
        var messages = new List<string>();
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var clock = new SteppedClock(DateTimeOffset.UtcNow);
        using var lane = new SteppedLane(clock);
        using var installed = TimingLanes.Use(lane);
        // A dedicated thread, so a saturated thread pool cannot delay the Assess past the moment the hold is released.
        var run = Task.Factory.StartNew(() => AssessCommand.Assess(OneWord(project), project.ManagedRoot, parser,
            progress =>
            {
                lock (messages) messages.Add(progress.Message);
                if (progress.Message.Contains("waiting for it to finish")) waiting.TrySetResult();
            }, CancellationToken.None), TaskCreationOptions.LongRunning);
        // Release once it has said it is waiting, after stepping the clock past the measurable wait threshold.
        await Wait.Bound(waiting.Task, "Assess said it is waiting for the running parse");
        await Wait.Bound(clock.WaitForTimersAsync(1), "Assess armed the first parse-lease poll timer");
        for (var step = 1; step <= 8; step++)
        {
            lane.Advance(Contention.Budgets.ProjectParsePollInterval);
            await Wait.Bound(clock.WaitForTimersAsync(step + 1), $"Assess armed poll timer {step + 1}");
        }
        Assert.False(run.IsCompleted);
        held.Dispose();
        lane.Advance(Contention.Budgets.ProjectParsePollInterval);
        await Wait.UntilAsync(() =>
        {
            if (!run.IsCompleted) lane.Advance(TimeSpan.FromMilliseconds(10));
            return run.IsCompleted;
        }, "Assess finished after the running parse released");

        var outcome = await run;

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.True(outcome.Value!.WaitedMs >= 300);
        Assert.StartsWith("Waited ", outcome.Value.CompletionSummary);
        lock (messages) Assert.Contains(messages, message => message.Contains("waiting for it to finish"));
    }

    [Fact]
    public void AnAssessThatWaitsPastThePatienceRefusesBusyNamingTheCallToCheck()
    {
        using var project = new WalkthroughProject(pristine);
        var parser = Parser(project);
        using var database = ProjectMotifDatabase.Open(project.FwDataPath);
        using var held = ProjectParseLease.TryAcquire(database)!;
        using var _hook1 = Contention.OverrideBudget(Contention.Budgets.ProjectParseQueued(TimeSpan.FromMilliseconds(300)));
        {
            var outcome = AssessCommand.Assess(OneWord(project), project.ManagedRoot, parser, null, CancellationToken.None);

            Assert.False(outcome.Succeeded);
            Assert.Equal(RefusalCodes.ParseAlreadyRunning, outcome.Refusal!.Code);
            Assert.Equal(FailureReason.Busy, outcome.Refusal.Reason);
            Assert.Contains("Run this again when that one ends.", outcome.Refusal.Message);
        }
    }

    [Fact]
    public void ATrialThatWaitsPastThePatienceSaysToRunTheTrialAgain()
    {
        using var project = new WalkthroughProject(pristine);
        using var database = ProjectMotifDatabase.Open(project.FwDataPath);
        using var held = ProjectParseLease.TryAcquire(database)!;
        using var budget = Contention.OverrideBudget(Contention.Budgets.ProjectParseQueued(TimeSpan.FromMilliseconds(300)));

        var outcome = TrialBaselines.WithAdmission<object>(
            new EnqueueTrialRequest(project.FwDataPath, MotifProductVersion.CurrentText, "proposal/one"),
            (_, _) => throw new InvalidOperationException("must not be admitted"));

        Assert.Equal(RefusalCodes.ParseAlreadyRunning, outcome.Refusal!.Code);
        Assert.Contains("Run the Trial again when that one ends.", outcome.Refusal.Message);
        Assert.DoesNotContain("jobs list", outcome.Refusal.Message);
    }

    [Fact]
    public void ACancelledAssessStopsWaitingAtOnceAndRefusesAsCancelled()
    {
        using var project = new WalkthroughProject(pristine);
        var parser = Parser(project);
        using var database = ProjectMotifDatabase.Open(project.FwDataPath);
        using var held = ProjectParseLease.TryAcquire(database)!;
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        var clock = System.Diagnostics.Stopwatch.StartNew();

        var outcome = AssessCommand.Assess(OneWord(project), project.ManagedRoot, parser, null, cancel.Token);

        Assert.False(outcome.Succeeded);
        Assert.Equal(FailureReason.Cancelled, outcome.Refusal!.Reason);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20));
    }

    [Fact]
    public void ProjectParseQueuedDefaultTimeoutStaysBoundedAndHonorsExplicitWaitTimeout()
    {
        Assert.Equal(PanGlossSlotWait.CommandPatience, Contention.Budgets.ProjectParseQueuedDefaultTimeout);

        using (PanGlossSlotWait.WaitAsMcpCall())
            Assert.Equal(PanGlossSlotWait.McpPatience, Contention.Budgets.ProjectParseQueuedDefaultTimeout);

        // In-command Trials set WaitAsJob() for parser slots; parse-lease queueing stays at 30 minutes, not 6 hours.
        using (PanGlossSlotWait.WaitAsJob())
            Assert.Equal(PanGlossSlotWait.CommandPatience, Contention.Budgets.ProjectParseQueuedDefaultTimeout);

        var explicitTimeout = TimeSpan.FromSeconds(45);
        using (PanGlossSlotWait.Begin("trial before-assess", "/work/sample.fwdata", explicitTimeout))
            Assert.Equal(explicitTimeout, Contention.Budgets.ProjectParseQueuedDefaultTimeout);
    }
}
