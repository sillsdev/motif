using SIL.Motif.Commands.Assess;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Store;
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
        var held = ProjectParseLease.TryAcquire(database)!;
        var messages = new List<string>();
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // A dedicated thread, so a saturated thread pool cannot delay the Assess past the moment the hold is released.
        var run = Task.Factory.StartNew(() => AssessCommand.Assess(OneWord(project), project.ManagedRoot, parser,
            progress =>
            {
                lock (messages) messages.Add(progress.Message);
                if (progress.Message.Contains("waiting for it to finish")) waiting.TrySetResult();
            }, CancellationToken.None), TaskCreationOptions.LongRunning);
        // Release once it has said it is waiting, after a hold long enough to measure.
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(120));
        await Task.Delay(400);
        Assert.False(run.IsCompleted);
        held.Dispose();

        var outcome = await run.WaitAsync(TimeSpan.FromSeconds(60));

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
        var patience = ProjectParseLease.QueuePatience;
        ProjectParseLease.QueuePatience = TimeSpan.FromMilliseconds(300);
        try
        {
            var outcome = AssessCommand.Assess(OneWord(project), project.ManagedRoot, parser, null, CancellationToken.None);

            Assert.False(outcome.Succeeded);
            Assert.Equal(RefusalCodes.ParseAlreadyRunning, outcome.Refusal!.Code);
            Assert.Equal(FailureReason.Busy, outcome.Refusal.Reason);
            Assert.Contains("jobs list", outcome.Refusal.Message);
        }
        finally { ProjectParseLease.QueuePatience = patience; }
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
}
