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
    public async Task BudgetStopKeepsFinishedWords()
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
        File.WriteAllText(release + ".0", string.Empty);
        AssessCommand.BudgetStopForTests.Value = stop.Token;
        try
        {
            var run = Task.Run(() => AssessCommand.Assess(
                new AssessRequest(project.FwDataPath,
                    new SelectionRequest(false, [], ["a-fast", "b-held"], false, null)),
                project.ManagedRoot, parser, progress =>
                {
                    if (progress is { Stage: AssessmentStage.Parsing, Completed: 1 })
                        secondStarted.TrySetResult();
                }, CancellationToken.None));
            await Wait.Bound(secondStarted.Task, "the first word's row", TimeSpan.FromSeconds(60));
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
    public async Task StoppedAssessResumesRemainingWords()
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
        File.WriteAllText(release + ".0", string.Empty);
        AssessCommand.BudgetStopForTests.Value = stop.Token;
        try
        {
            var firstRun = Task.Run(() => AssessCommand.Assess(
                new AssessRequest(project.FwDataPath,
                    new SelectionRequest(false, [], ["a-fast", "b-held"], false, null),
                    PerWordLimitMs: 700, PerWordParserWorkLimit: new SIL.Motif.Contract.Assess.ParserWorkLimit(500)),
                project.ManagedRoot, parser, progress =>
                {
                    if (progress is { Stage: AssessmentStage.Parsing, Completed: 1 })
                        secondStarted.TrySetResult();
                }, CancellationToken.None));
            await Wait.Bound(secondStarted.Task, "the first word's row", TimeSpan.FromSeconds(60));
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

    [Theory]
    [InlineData(5000, 500L, null, "capped,slow;capped", 5000)]
    [InlineData(3_600_000, 500L, null, "capped,slow;capped", 3_600_000)]
    [InlineData(5000, 500L, "unbounded", "capped,slow;capped", 5000)]
    [InlineData(5000, null, null, "capped,slow", null)]
    [InlineData(null, 500L, "unbounded", "capped,slow;capped,slow", -1)]
    public void ATimeLimitTheCallerSetsHoldsInBothPasses(int? timeMs, long? work, string? secondWork, string parsed,
        int? secondMs)
    {
        using var project = new WalkthroughProject(pristine);
        var parser = FakeParser.CopyRecordingInvocations(project.ManagedRoot);
        var log = Path.Combine(project.ManagedRoot, "parsed.log");
        if (secondWork is not null)
            File.WriteAllText(Path.ChangeExtension(project.FwDataPath, ".motif.toml"),
                $"[parser]\nsecond-pass-work-limit = {secondWork}\n");
        FakeParser.BehaveBesideExecutable(parser, new
        {
            batchWordsLogPath = log,
            words = new object[]
            {
                new { word = "capped", outcome = "capped", recoversAtWorkCap = 5000L },
                new { word = "slow", outcome = "timed-out", recoversAtTimeoutMs = 99_999_999 },
            },
        });

        var assess = AssessCommand.Assess(
            new AssessRequest(project.FwDataPath, new SelectionRequest(false, [], ["capped", "slow"], false, null),
                PerWordLimitMs: timeMs,
                PerWordParserWorkLimit: work is { } limit
                    ? new SIL.Motif.Contract.Assess.ParserWorkLimit(limit)
                    : SIL.Motif.Contract.Assess.ParserWorkLimit.Unbounded),
            project.ManagedRoot, parser, null, CancellationToken.None);

        Assert.True(assess.Succeeded, assess.Refusal?.Message);
        Assert.Equal(parsed.Split(';'), File.ReadAllLines(log));
        var second = AssessSummary.Full(assess.Value!)["secondPass"];
        if (secondMs is null) Assert.Null(second);
        else if (secondMs > 0) Assert.Equal(secondMs.Value, (long)second!["perWordTimeLimitMs"]!);
        else Assert.True((long)second!["perWordTimeLimitMs"]! > 0);
    }

    [Fact]
    public async Task AStoppedSecondPassKeepsItsFinishedWordsAndTheNextRunGoesOnFromThere()
    {
        using var project = new WalkthroughProject(pristine);
        var parser = FakeParser.CopyRecordingInvocations(project.ManagedRoot);
        var release = Path.Combine(project.ManagedRoot, "second-release");
        var log = Path.Combine(project.ManagedRoot, "parsed.log");
        object Behaviour(string? hold) => new
        {
            batchWordsLogPath = log,
            streamProgress = true,
            holdEachWordUntil = hold,
            words = new object[]
            {
                new { word = "a-capped", outcome = "capped", recoversAtWorkCap = 5000L },
                new { word = "b-capped", outcome = "capped", recoversAtWorkCap = 5000L },
            },
        };
        FakeParser.BehaveBesideExecutable(parser, Behaviour(release));
        AssessRequest Request() => new(project.FwDataPath,
            new SelectionRequest(false, [], ["a-capped", "b-capped"], false, null),
            PerWordParserWorkLimit: new SIL.Motif.Contract.Assess.ParserWorkLimit(500));
        File.WriteAllText(release + ".0", string.Empty);
        File.WriteAllText(release + ".1", string.Empty);
        using var stop = new CancellationTokenSource();
        var oneDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        AssessCommand.BudgetStopForTests.Value = stop.Token;
        try
        {
            var firstRun = Task.Run(() => AssessCommand.Assess(Request(), project.ManagedRoot, parser, progress =>
            {
                // Told before the second pass starts its parser, so its second word can still be held.
                if (progress.Message == "Second pass 0 of 2 words") File.Delete(release + ".1");
                if (progress.Message == "Second pass 1 of 2 words") oneDone.TrySetResult();
            }, CancellationToken.None));
            await Wait.ForAsync(() => oneDone.Task.IsCompleted || firstRun.IsCompleted, TimeSpan.FromSeconds(60));
            Assert.True(oneDone.Task.IsCompleted, "the run ended with no second-pass progress");
            stop.Cancel();
            var stopped = await Wait.Bound(firstRun, "the first assessment to stop", TimeSpan.FromSeconds(60));
            Assert.False(stopped.Succeeded);
            Assert.Equal("1", stopped.Refusal!.Facts["wordsDone"]);
            Assert.Equal("1", stopped.Refusal.Facts["wordsNotDone"]);
        }
        finally
        {
            AssessCommand.BudgetStopForTests.Value = null;
            File.WriteAllText(release + ".1", string.Empty);
        }
        File.Delete(log);
        FakeParser.BehaveBesideExecutable(parser, Behaviour(null));

        var again = AssessCommand.Assess(Request(), project.ManagedRoot, parser, null, CancellationToken.None);

        Assert.True(again.Succeeded, again.Refusal?.Message);
        Assert.Equal(["b-capped"], File.ReadAllLines(log));
        Assert.All(again.Value!.Words!, word => Assert.False(word.IsIncomplete));
        var second = AssessSummary.Full(again.Value)["secondPass"]!;
        Assert.Equal((2, 2, 0), ((int)second["words"]!, (int)second["completed"]!, (int)second["stopped"]!));
        Assert.False(Directory.Exists(MotifDataPaths.ParseResume(Path.ChangeExtension(project.FwDataPath, ".motif.db"))));
    }

    [Theory]
    [InlineData(100)]
    [InlineData(500)]
    public void ASecondPassLimitNoHigherThanTheFirstRunsNoneAndSaysSo(long declared)
    {
        using var project = new WalkthroughProject(pristine);
        var parser = FakeParser.CopyRecordingInvocations(project.ManagedRoot);
        var log = Path.Combine(project.ManagedRoot, "parsed.log");
        File.WriteAllText(Path.ChangeExtension(project.FwDataPath, ".motif.toml"),
            $"[parser]\nsecond-pass-work-limit = {declared}\n");
        FakeParser.BehaveBesideExecutable(parser, new
        {
            batchWordsLogPath = log,
            words = new object[] { new { word = "capped", outcome = "capped", recoversAtWorkCap = 5000L } },
        });

        var assess = AssessCommand.Assess(
            new AssessRequest(project.FwDataPath, new SelectionRequest(false, [], ["capped"], false, null),
                PerWordParserWorkLimit: new SIL.Motif.Contract.Assess.ParserWorkLimit(500)),
            project.ManagedRoot, parser, null, CancellationToken.None);

        Assert.True(assess.Succeeded, assess.Refusal?.Message);
        Assert.Equal(["capped"], File.ReadAllLines(log));
        Assert.Null(assess.Value!.SecondPass);
        Assert.Contains("second-pass-work-limit", assess.Value.CompletionSummary);
    }

    [Fact]
    public void SecondPassProgressNamesTheSecondPassLimits()
    {
        using var project = new WalkthroughProject(pristine);
        var parser = FakeParser.CopyRecordingInvocations(project.ManagedRoot);
        File.WriteAllText(Path.ChangeExtension(project.FwDataPath, ".motif.toml"),
            "[parser]\nsecond-pass-work-limit = 1000000000\n");
        FakeParser.BehaveBesideExecutable(parser, new
        {
            streamProgress = true,
            words = new object[] { new { word = "capped", outcome = "capped", recoversAtWorkCap = 1_000_000_000L } },
        });
        var seen = new System.Collections.Concurrent.ConcurrentQueue<AssessmentProgress>();

        var assess = AssessCommand.Assess(
            new AssessRequest(project.FwDataPath, new SelectionRequest(false, [], ["capped"], false, null),
                PerWordParserWorkLimit: new SIL.Motif.Contract.Assess.ParserWorkLimit(500)),
            project.ManagedRoot, parser, seen.Enqueue, CancellationToken.None);

        Assert.True(assess.Succeeded, assess.Refusal?.Message);
        var second = seen.Where(progress => progress.Message.StartsWith("Second pass", StringComparison.Ordinal)).ToArray();
        Assert.NotEmpty(second);
        Assert.All(second, progress =>
        {
            Assert.Equal((int?)assess.Value!.SecondPass!.PerWordTimeLimitMs, progress.PerWordLimitMs);
            Assert.Equal(new SIL.Motif.Contract.Assess.ParserWorkLimit(1_000_000_000), progress.PerWordParserWorkLimit);
        });
    }

    [Fact]
    public async Task ARerunParsesAWordTimeStoppedAgainAndKeepsTheFinishedOnes()
    {
        using var project = new WalkthroughProject(pristine);
        var parser = FakeParser.CopyRecordingInvocations(project.ManagedRoot);
        var release = Path.Combine(project.ManagedRoot, "rerun-release");
        var log = Path.Combine(project.ManagedRoot, "parsed.log");
        object Behaviour(string? hold) => new
        {
            batchWordsLogPath = log,
            streamProgress = true,
            holdEachWordUntil = hold,
            words = new object[]
            {
                new { word = "a-fast", outcome = "complete" },
                new { word = "b-slow", outcome = "timed-out", recoversAtTimeoutMs = 5000 },
                new { word = "c-held", outcome = "complete" },
            },
        };
        FakeParser.BehaveBesideExecutable(parser, Behaviour(release));
        AssessRequest Request(int timeMs) => new(project.FwDataPath,
            new SelectionRequest(false, [], ["a-fast", "b-slow", "c-held"], false, null), PerWordLimitMs: timeMs);
        File.WriteAllText(release + ".0", string.Empty);
        File.WriteAllText(release + ".1", string.Empty);
        using var stop = new CancellationTokenSource();
        var twoDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        AssessCommand.BudgetStopForTests.Value = stop.Token;
        try
        {
            var firstRun = Task.Run(() => AssessCommand.Assess(Request(500), project.ManagedRoot, parser, progress =>
            {
                if (progress is { Stage: AssessmentStage.Parsing, Completed: 2 }) twoDone.TrySetResult();
            }, CancellationToken.None));
            await Wait.ForAsync(() => twoDone.Task.IsCompleted || firstRun.IsCompleted, TimeSpan.FromSeconds(60));
            Assert.True(twoDone.Task.IsCompleted, "the run ended before two words were done");
            stop.Cancel();
            var stopped = await Wait.Bound(firstRun, "the first assessment to stop", TimeSpan.FromSeconds(60));
            Assert.False(stopped.Succeeded);
        }
        finally
        {
            AssessCommand.BudgetStopForTests.Value = null;
            File.WriteAllText(release + ".2", string.Empty);
        }
        File.Delete(log);
        FakeParser.BehaveBesideExecutable(parser, Behaviour(null));

        var again = AssessCommand.Assess(Request(5000), project.ManagedRoot, parser, null, CancellationToken.None);

        Assert.True(again.Succeeded, again.Refusal?.Message);
        Assert.Equal(["b-slow,c-held"], File.ReadAllLines(log));
        Assert.All(again.Value!.Words!, word => Assert.False(word.IsIncomplete));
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
            // The stop waits for the first word's row; the second word is still held.
            File.WriteAllText(release + ".0", string.Empty);
            await Wait.ForAsync(() => run.IsCompleted || HasRow(project.ManagedRoot, "0\ta-fast\t"), TimeSpan.FromSeconds(60));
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

    private static bool HasRow(string root, string row) =>
        Directory.EnumerateFiles(root, "out.tsv", SearchOption.AllDirectories).Any(path =>
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd().Contains(row, StringComparison.Ordinal);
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
        var firstCompleted = new TaskCompletionSource<AssessmentProgress>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stoppedRows = new TaskCompletionSource<AssessmentProgress>(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = Task.Run(() => AssessCommand.Assess(
            new AssessRequest(project.FwDataPath,
                new SelectionRequest(false, [], ["a-fast", "b-capped", "c-timed-out", "d-held"], false, null),
                PerWordLimitMs: 700, PerWordParserWorkLimit: new SIL.Motif.Contract.Assess.ParserWorkLimit(123)),
            project.ManagedRoot, parser, progress =>
            {
                if (progress is { Stage: AssessmentStage.Parsing, Completed: 1 })
                    firstCompleted.TrySetResult(progress);
                if (progress is { Stage: AssessmentStage.Parsing, Completed: 3 })
                    stoppedRows.TrySetResult(progress);
            }, CancellationToken.None));

        try
        {
            File.WriteAllText(release + ".0", string.Empty);
            var oneDone = await Wait.Bound(firstCompleted.Task, "the first word's row", TimeSpan.FromSeconds(20));
            Assert.Equal(1, oneDone.Completed);
            Assert.Equal(4, oneDone.Total);
            Assert.Equal(700, oneDone.PerWordLimitMs);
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
