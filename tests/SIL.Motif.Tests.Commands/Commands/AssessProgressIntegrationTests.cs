using SIL.Motif.Host;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Store;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Collection(LcmCacheTestCollection.Name)]
[Trait("MotifTestLevel", "Integration")]
public sealed class AssessProgressIntegrationTests(PristineProjectFixture pristine)
{
    [Fact]
    public async Task BudgetStopsTheParserRecordsCountsAndPublishesNoAssessment()
    {
        using var project = new WalkthroughProject(pristine);
        var parser = FakeParser.CopyRecordingInvocations(project.ManagedRoot);
        var release = Path.Combine(project.ManagedRoot, "budget-release");
        FakeParser.BehaveBesideExecutable(parser, new
        {
            streamProgress = true,
            holdEachWordUntil = release,
            words = new[]
            {
                new { word = "a-fast", outcome = "complete", elapsedMs = 10 },
                new { word = "b-held", outcome = "complete", elapsedMs = 10 },
            },
        });
        using var stop = new CancellationTokenSource();
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        AssessCommand.BudgetStopForTests.Value = stop.Token;
        try
        {
            var run = Task.Run(() => AssessCommand.Assess(
                new AssessRequest(project.FwDataPath,
                    new SelectionRequest(false, [], ["a-fast", "b-held"], false, null)),
                project.ManagedRoot, parser, progress =>
                {
                    if (progress is { Stage: AssessmentStage.Parsing, CurrentWord: "a-fast" })
                        File.WriteAllText(release + ".0", string.Empty);
                    if (progress is { Stage: AssessmentStage.Parsing, Completed: 1, CurrentWord: "b-held" })
                        secondStarted.TrySetResult();
                }, CancellationToken.None));
            await Wait.Bound(secondStarted.Task, "the second word to start parsing", TimeSpan.FromSeconds(60));
            stop.Cancel();
            var outcome = await Wait.Bound(run, "the budget-stopped assessment to finish", TimeSpan.FromSeconds(60));
            Assert.False(outcome.Succeeded);
            Assert.Equal(RefusalCodes.AssessmentStoppedByBudget, outcome.Refusal!.Code);
            Assert.Equal("1", outcome.Refusal.Facts["wordsDone"]);
            Assert.Equal("1", outcome.Refusal.Facts["wordsNotDone"]);
            using var database = ProjectMotifDatabase.Open(project.FwDataPath);
            var job = new JobRepository(database).Get(outcome.Refusal.Facts["jobId"]);
            Assert.Equal(JobStatus.StoppedByBudget, job!.Status);
            Assert.Empty(new AssessmentRepository(database).ListByKind("Coverage"));
            var folder = MotifDataPaths.ParseResume(Path.ChangeExtension(project.FwDataPath, ".motif.db"));
            var file = Assert.Single(Directory.GetFiles(folder));
            var key = Path.GetFileName(file)[..^".jsonl.gz".Length];
            var kept = Assert.Single(ParseResumeStore.Read(folder, key));
            Assert.Equal("a-fast", kept.Word);
            Assert.Null(kept.StoppedBy);
        }
        finally
        {
            AssessCommand.BudgetStopForTests.Value = null;
            File.WriteAllText(release + ".0", string.Empty);
            File.WriteAllText(release + ".1", string.Empty);
        }
    }

    [Fact]
    public async Task StoppedAssessResumesOnlyRemainingWordsSavesCombinedAssessmentAndDeletesResumeFile()
    {
        using var project = new WalkthroughProject(pristine);
        var parser = FakeParser.CopyRecordingInvocations(project.ManagedRoot);
        var release = Path.Combine(project.ManagedRoot, "resume-release");
        var secondRelease = Path.Combine(project.ManagedRoot, "resume-release-second");
        var folder = MotifDataPaths.ParseResume(Path.ChangeExtension(project.FwDataPath, ".motif.db"));
        FakeParser.BehaveBesideExecutable(parser, new
        {
            streamProgress = true,
            holdEachWordUntil = release,
            words = new[]
            {
                new { word = "a-fast", outcome = "complete", elapsedMs = 10 },
                new { word = "b-held", outcome = "complete", elapsedMs = 15 },
            },
        });
        using var stop = new CancellationTokenSource();
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        AssessCommand.BudgetStopForTests.Value = stop.Token;
        try
        {
            var firstRun = Task.Run(() => AssessCommand.Assess(
                new AssessRequest(project.FwDataPath,
                    new SelectionRequest(false, [], ["a-fast", "b-held"], false, null),
                    PerWordLimitMs: 700, PerWordParserWorkLimit: new SIL.Motif.Contract.Assess.ParserWorkLimit(500)),
                project.ManagedRoot, parser, progress =>
                {
                    if (progress is { Stage: AssessmentStage.Parsing, CurrentWord: "a-fast" })
                        File.WriteAllText(release + ".0", string.Empty);
                    if (progress is { Stage: AssessmentStage.Parsing, Completed: 1, CurrentWord: "b-held" })
                        secondStarted.TrySetResult();
                }, CancellationToken.None));
            await Wait.Bound(secondStarted.Task, "the second word to start parsing", TimeSpan.FromSeconds(60));
            stop.Cancel();
            var stopped = await Wait.Bound(firstRun, "the first assessment to stop", TimeSpan.FromSeconds(60));
            Assert.False(stopped.Succeeded);
            Assert.Equal(RefusalCodes.AssessmentStoppedByBudget, stopped.Refusal!.Code);
            Assert.Equal("1", stopped.Refusal.Facts["wordsDone"]);
            Assert.True(Directory.Exists(folder));
            var resumeFile = Assert.Single(Directory.GetFiles(folder, "*.jsonl.gz"));
            using (var database = ProjectMotifDatabase.Open(project.FwDataPath))
                Assert.Empty(new AssessmentRepository(database).ListByKind("Coverage"));

            // Second attempt with the same grammar, parser, and work limit (and a different per-word time limit).
            AssessCommand.BudgetStopForTests.Value = null;
            FakeParser.BehaveBesideExecutable(parser, new
            {
                streamProgress = true,
                holdEachWordUntil = secondRelease,
                words = new[]
                {
                    new { word = "a-fast", outcome = "complete", elapsedMs = 999 },
                    new { word = "b-held", outcome = "complete", elapsedMs = 15 },
                },
            });
            File.WriteAllText(secondRelease + ".0", string.Empty);
            var secondRun = AssessCommand.Assess(
                new AssessRequest(project.FwDataPath,
                    new SelectionRequest(false, [], ["a-fast", "b-held"], false, null),
                    PerWordLimitMs: 1200, PerWordParserWorkLimit: new SIL.Motif.Contract.Assess.ParserWorkLimit(500)),
                project.ManagedRoot, parser, null, CancellationToken.None);

            Assert.True(secondRun.Succeeded, secondRun.Refusal?.Message);
            Assert.False(File.Exists(resumeFile));
            Assert.False(Directory.Exists(folder));

            using var verifyDb = ProjectMotifDatabase.Open(project.FwDataPath);
            var coverage = Assert.Single(new AssessmentRepository(verifyDb).ListBaselineAssessments("Coverage"));
            Assert.Equal(["a-fast", "b-held"], coverage.Words!.Select(w => w.Word));
            Assert.Equal(new int?[] { 10, 15 }, coverage.Words!.Select(w => w.ElapsedMs));
            var invocation = Assert.IsType<BatchInvocationEvidence>(coverage.Invocation);
            Assert.Equal(1, invocation.ResumedWords);
        }
        finally
        {
            AssessCommand.BudgetStopForTests.Value = null;
            File.WriteAllText(release + ".0", string.Empty);
            File.WriteAllText(release + ".1", string.Empty);
            File.WriteAllText(secondRelease + ".0", string.Empty);
            File.WriteAllText(secondRelease + ".1", string.Empty);
        }
    }

    [Fact]
    public async Task ATrialStoppedOnItsBeforeSideNamesTheQueuedLimitAndTheNextOne()
    {
        using var project = new WalkthroughProject(pristine);
        var parser = FakeParser.CopyRecordingInvocations(project.ManagedRoot);
        var release = Path.Combine(project.ManagedRoot, "before-side-release");
        FakeParser.BehaveBesideExecutable(parser, new
        {
            streamProgress = true,
            holdEachWordUntil = release,
            words = new[]
            {
                new { word = "a-fast", outcome = "complete", elapsedMs = 10 },
                new { word = "b-held", outcome = "complete", elapsedMs = 10 },
            },
        });
        var created = ProposalCommands.New(new NewDraftRequest(project.FwDataPath, "1.0", "stopped", null), TestActors.Person);
        Assert.True(created.Succeeded, created.Refusal?.Message);
        var edited = ProposalCommands.AddSetGloss(new AddSetGlossRequest(project.FwDataPath, "1.0", "stopped",
            SIL.Motif.Contract.Ids.CanonicalId.FromGuid(project.Seed.FirstSenseId).Value, "en", "changed gloss"),
            TestActors.Person);
        Assert.True(edited.Succeeded, edited.Refusal?.Message);
        var request = new EnqueueTrialRequest(project.FwDataPath, "1.0", created.Value!.ProposalId,
            Words: ["a-fast", "b-held"]) { BudgetSeconds = 600 };
        using var stop = new CancellationTokenSource();
        AssessCommand.BudgetStopForTests.Value = stop.Token;
        try
        {
            var run = Task.Run(() => TrialWorkflow.Enqueue(request, project.ManagedRoot, parser,
                BaselineMode.BestEffort, CancellationToken.None));
            // The first word's row is held back until released, and the stop waits for the second word to be reached.
            File.WriteAllText(release + ".0", string.Empty);
            await Wait.ForAsync(() => run.IsCompleted || HasStarted(project.ManagedRoot, "1\tb-held"), TimeSpan.FromSeconds(60));
            stop.Cancel();
            var queued = await Wait.Bound(run, "the budget-stopped before side to finish", TimeSpan.FromSeconds(60));

            Assert.True(queued.Succeeded, queued.Refusal?.Message);
            using var database = ProjectMotifDatabase.Open(project.FwDataPath);
            var job = new JobRepository(database).Get(queued.Value!.Job.JobId)!;
            Assert.Equal(JobStatus.StoppedByBudget, job.Status);
            Assert.Contains("time limit of 600 seconds: 1 words done, 1 not done.", job.ResultJson);
            Assert.Contains("motif trial --max-seconds 900", job.ResultJson);
        }
        finally
        {
            AssessCommand.BudgetStopForTests.Value = null;
            File.WriteAllText(release + ".1", string.Empty);
        }
    }

    private static bool HasStarted(string root, string row) =>
        Directory.EnumerateFiles(root, "out.tsv", SearchOption.AllDirectories).Any(path =>
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd().Contains(row + "\tSTARTED", StringComparison.Ordinal);
        });

    [Fact]
    public async Task PublicAssessForwardsFlushedRowsBeforeTheNextWordCompletes()
    {
        using var project = new WalkthroughProject(pristine);
        var parser = FakeParser.CopyRecordingInvocations(project.ManagedRoot);
        var release = Path.Combine(project.ManagedRoot, "assess-progress-release");
        FakeParser.BehaveBesideExecutable(parser, new
        {
            streamProgress = true,
            holdEachWordUntil = release,
            words = new[]
            {
                new { word = "a-fast", outcome = "complete", elapsedMs = 2500 },
                new { word = "b-capped", outcome = "capped", elapsedMs = 54000 },
                new { word = "c-timed-out", outcome = "timed-out", elapsedMs = 55000 },
                new { word = "d-held", outcome = "complete", elapsedMs = 12 },
            },
        });
        var firstStarted = new TaskCompletionSource<AssessmentProgress>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstCompleted = new TaskCompletionSource<AssessmentProgress>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stoppedRows = new TaskCompletionSource<AssessmentProgress>(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = Task.Run(() => AssessCommand.Assess(
            new AssessRequest(project.FwDataPath,
                new SelectionRequest(false, [], ["a-fast", "b-capped", "c-timed-out", "d-held"], false, null),
                PerWordLimitMs: 700, PerWordParserWorkLimit: new SIL.Motif.Contract.Assess.ParserWorkLimit(123)),
            project.ManagedRoot, parser, progress =>
            {
                if (progress is { Stage: AssessmentStage.Parsing, Completed: 0, CurrentWord: "a-fast" })
                    firstStarted.TrySetResult(progress);
                if (progress is { Stage: AssessmentStage.Parsing, Completed: 1, CurrentWord: "b-capped" })
                    firstCompleted.TrySetResult(progress);
                if (progress is { Stage: AssessmentStage.Parsing, Completed: 3, CurrentWord: "d-held" })
                    stoppedRows.TrySetResult(progress);
            }, CancellationToken.None));

        try
        {
            var started = await Wait.Bound(firstStarted.Task, "the first word to start parsing");
            Assert.Equal(4, started.Total);
            Assert.Equal(700, started.PerWordLimitMs);
            File.WriteAllText(release + ".0", string.Empty);
            var oneDone = await Wait.Bound(firstCompleted.Task, "the second word to start parsing", TimeSpan.FromSeconds(20));
            Assert.Equal(1, oneDone.Completed);
            Assert.Equal("b-capped", oneDone.CurrentWord);
            File.WriteAllText(release + ".1", string.Empty);
            File.WriteAllText(release + ".2", string.Empty);
            var threeDone = await Wait.Bound(stoppedRows.Task, "the stopped words to be reported", TimeSpan.FromSeconds(20));
            Assert.Equal(700, threeDone.PerWordLimitMs);
            Assert.Equal(new[]
            {
                new StoppedParseWord("b-capped", "CAP", 54000),
                new StoppedParseWord("c-timed-out", "TIMEOUT", 55000),
            }, threeDone.StoppedWords);
            Assert.Equal(new ParseWordTiming("c-timed-out", 55000), threeDone.SlowestWord);
            File.WriteAllText(release + ".3", string.Empty);
            var outcome = await Wait.Bound(run, "the assessment run to finish");
            Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
            Assert.Equal(2, FakeParser.Invocations(parser).Count(command => command == "batch")); // the stopped word reruns alone
        }
        finally
        {
            for (var index = 0; index < 4; index++) File.WriteAllText(release + "." + index, string.Empty);
            if (!run.IsCompleted) await Wait.Bound(run, "the assessment run to finish during cleanup");
        }
    }
}
