using SIL.Motif.Contract.Assess;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Output;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Platform;
using SIL.Motif.Host.Timing;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Assess;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Assess;

[Collection(LcmCacheTestCollection.Name)]
public sealed class PanGlossAssessorTests : IDisposable
{
    private readonly PristineProjectFixture _pristine;
    private readonly string _root = MachineScope.UniqueScratch("motif-assessor-");
    private readonly string _candidate;
    private readonly AssessmentRunStore _paths;

    public PanGlossAssessorTests(PristineProjectFixture pristine)
    {
        _pristine = pristine;
        _candidate = Path.Combine(_root, "candidate");
        Directory.CreateDirectory(_candidate);
        File.WriteAllText(Path.Combine(_candidate, "project.fwdata"), "fake grammar bytes");
        _paths = new AssessmentRunStore(WorkspaceOwnership.Bootstrap(Path.Combine(_root, "worker")));
    }

    [Fact]
    public async Task GrowingSupportedKindsDoesNotRequestExamplesForTheWordDefaultCollection()
    {
        var invoker = new FakeInvoker { Respond = request =>
        {
            Assert.IsType<PanGlossRequest.Batch>(request);
            return new PanGlossOutcome.Unavailable("absent");
        } };
        var assessor = new PanGlossAssessor(_paths, invoker);
        Assert.Contains(AssessmentKind.PhonologyExamples, assessor.SupportedKinds);
        await Assert.ThrowsAsync<AssessorUnavailableException>(() => assessor.ProduceAsync(
            new AssessmentScope.Words(["word"], [], TimeSpan.FromSeconds(1)), _candidate, CancellationToken.None));
    }

    [Fact]
    public async Task DefaultCollectionSharesOneCapturedBatchWithoutInventedReportMetadata()
    {
        using var invoker = RealFakeInvoker();
        var assessor = new PanGlossAssessor(_paths, invoker);
        var produced = await assessor.ProduceAsync(Scope(), _candidate, CancellationToken.None);

        Assert.Equal(new[] { AssessmentKind.Coverage }, produced.Select(p => p.Kind));
        var timing = produced[0];
        var evidence = Assert.IsType<BatchInvocationEvidence>(timing.Invocation);
        Assert.Equal(BatchInvocationEvidence.DigestSource(evidence.SourcePath!), timing.GrammarSourceSha256);
        Assert.Equal(new SIL.Motif.Contract.Assess.ParserWorkLimit(123), evidence.PerWordParserWorkLimit);
        Assert.Equal(700, evidence.PerWordTimeoutMs);
        Assert.Equal(PanGlossCpuBudget.DefaultBatchThreadCount, evidence.Threads);
        Assert.All(produced, item =>
        {
            Assert.Null(item.OutcomeDigest);
            Assert.Null(item.SemanticDigest);
            Assert.Null(item.ModelFingerprint);
            Assert.Null(item.Pipeline);
            Assert.Null(item.DiagnosticCount);
        });
        var raw = Assert.IsType<AssessmentRaw.Batch>(timing.Raw);
        Assert.Equal("motifa", Assert.Single(raw.Analysis.Words).Word);
        Assert.Equal(_paths.SharedArtifactDirectory, Path.GetDirectoryName(Path.GetDirectoryName(evidence.SourcePath)));
    }

    [Fact]
    public async Task LazyAssessorForwardsTheStreamingCallback()
    {
        var expected = new TrialWordProgress(1, 2, "two")
        {
            StoppedWords = [new StoppedParseWord("one", "TIMEOUT", 700)],
            SlowestWord = new ParseWordTiming("one", 700),
        };
        var inner = new FakeAssessor("pangloss", [AssessmentKind.Coverage])
        {
            EmitProgress = publish => publish(expected),
        };
        var lazy = new LazyPanGlossAssessor(() => inner);
        TrialWordProgress? observed = null;

        await lazy.ProduceAsync(Scope(AssessmentKind.Coverage), _candidate,
            progress => observed = progress, CancellationToken.None);

        Assert.Equal(expected, observed);
    }

    [Fact]
    public async Task PanGlossAssessorForwardsAdmissionWaitAndEndCallbacks()
    {
        var events = new List<bool>();
        var invoker = new FakeInvoker
        {
            Respond = request =>
            {
                var batch = Assert.IsType<PanGlossRequest.Batch>(request);
                batch.OnAdmissionWait?.Invoke(true);
                batch.OnAdmissionWait?.Invoke(false);
                return new PanGlossOutcome.Unavailable("The test stops after observing admission callbacks.");
            },
        };
        var assessor = new PanGlossAssessor(_paths, invoker);

        await Assert.ThrowsAsync<AssessorUnavailableException>(() => assessor.ProduceAsync(
            Scope(AssessmentKind.Coverage), _candidate, _ => { }, events.Add, CancellationToken.None));

        Assert.Equal([true, false], events);
    }

    [Fact]
    public async Task SecondPassScreenerForwardsAdmissionWaitCallback()
    {
        var grammar = Path.Combine(_root, "screen.fwdata");
        File.WriteAllText(grammar, "grammar");
        var sha = BatchInvocationEvidence.DigestSource(grammar);
        var events = new List<bool>();
        var invoker = new FakeInvoker
        {
            Respond = request =>
            {
                var screen = Assert.IsType<PanGlossRequest.Screen>(request);
                screen.OnAdmissionWait?.Invoke(true);
                screen.OnAdmissionWait?.Invoke(false);
                return new PanGlossOutcome.Unavailable("stop after callback");
            },
        };

        await SecondPassScreener.RunAsync(invoker, _paths, grammar, sha, [(0, "slow")],
            new TrialLimits(TimeSpan.FromSeconds(10), ParserWorkLimit.Default), CancellationToken.None, events.Add);

        Assert.Equal([true, false], events);
    }

    [Fact]
    public async Task FlushedRowsReachTheAssessorBeforeTheNextWordIsReleased()
    {
        var release = Path.Combine(_root, "assessor-progress-release");
        var words = new[] { "fast", "capped", "timed-out", "held" };
        var parser = FakeParser.CopyRecordingInvocations(Path.Combine(_root, "progress-parser"));
        FakeParser.BehaveBesideExecutable(parser, new
        {
            streamProgress = true,
            holdEachWordUntil = release,
            words = new[]
            {
                new { word = "fast", outcome = "complete", elapsedMs = 2500 },
                new { word = "capped", outcome = "capped", elapsedMs = 54000 },
                new { word = "timed-out", outcome = "timed-out", elapsedMs = 55000 },
                new { word = "held", outcome = "complete", elapsedMs = 12 },
            },
        });
        using var invoker = RealFakeInvoker(parser);
        var assessor = new PanGlossAssessor(_paths, invoker);
        var scope = new AssessmentScope.Words(words, [AssessmentKind.Coverage],
            TimeSpan.FromMilliseconds(700), 123) { SecondPass = LongerTime };
        var firstFinished = new TaskCompletionSource<TrialWordProgress>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stoppedRows = new TaskCompletionSource<TrialWordProgress>(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = assessor.ProduceAsync(scope, _candidate, progress =>
        {
            if (progress is { Completed: 1 }) firstFinished.TrySetResult(progress);
            if (progress is { Completed: 3 }) stoppedRows.TrySetResult(progress);
        }, CancellationToken.None);

        try
        {
            File.WriteAllText(release + ".0", string.Empty);
            var afterFirst = await Wait.Bound(firstFinished.Task, "the first word's row", TimeSpan.FromSeconds(15));
            Assert.Equal(1, afterFirst.Completed);
            File.WriteAllText(release + ".1", string.Empty);
            File.WriteAllText(release + ".2", string.Empty);
            var afterStopped = await Wait.Bound(stoppedRows.Task, "the stopped words to be reported", TimeSpan.FromSeconds(15));
            Assert.Equal(new[]
            {
                new StoppedParseWord("capped", "CAP", 54000),
                new StoppedParseWord("timed-out", "TIMEOUT", 55000),
            }, afterStopped.StoppedWords);
            Assert.Equal(new ParseWordTiming("timed-out", 55000), afterStopped.SlowestWord);
            File.WriteAllText(release + ".3", string.Empty);
            await Wait.Bound(run, "the assessor run to finish");
            // The second pass runs the stopped words alone, so the batch ran twice.
            Assert.Equal(2, FakeParser.Invocations(parser).Count(command => command == "batch"));
        }
        finally
        {
            for (var index = 0; index < words.Length; index++) File.WriteAllText(release + "." + index, string.Empty);
            if (!run.IsCompleted)
                await Wait.Bound(run, "the assessor run to finish during cleanup", TimeSpan.FromSeconds(15));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AKilledRetryFailsTheAssessmentInsteadOfPublishingTheFirstPass(bool memory)
    {
        var parser = FakeParser.Copy(Path.Combine(_root, "killed-retry-parser"));
        FakeParser.BehaveInPhasesBesideExecutable(parser, "batch",
            new { words = new[] { new { word = "slow", outcome = "timed-out" } } },
            memory ? (object)new { mode = "fail", exitCode = 1, standardError = "memory allocation of 4096 bytes failed" }
                : new { mode = "killed" });
        using var invoker = RealFakeInvoker(parser);
        var assessor = new PanGlossAssessor(_paths, invoker);

        var failure = await Assert.ThrowsAsync<AssessorUnavailableException>(() => assessor.ProduceAsync(
            new AssessmentScope.Words(["slow"], [AssessmentKind.Coverage], TimeSpan.FromMilliseconds(700), 123) { SecondPass = LongerTime },
            _candidate, CancellationToken.None));

        Assert.Equal(memory ? JobFailureCategory.OutOfMemory : JobFailureCategory.ParserKilled,
            failure.ParserRefusal!.FailureCategory);
    }

    [Fact]
    public async Task WordsStoppedOnlyByTheMachineBeingBusyAreRetriedAloneAndTheRetryIsRecorded()
    {
        var parser = FakeParser.CopyRecordingInvocations(Path.Combine(_root, "retry-parser"));
        FakeParser.BehaveBesideExecutable(parser, new
        {
            words = new object[]
            {
                new
                {
                    word = "slow", outcome = "timed-out", recoversAtTimeoutMs = 5000, elapsedMs = 900,
                    attempts = 11, parserWork = 777,
                    recoveredAttempts = 29, recoveredParserWork = 2900,
                },
                new { word = "quick", outcome = "complete" },
            },
        });
        using var invoker = RealFakeInvoker(parser);
        var assessor = new PanGlossAssessor(_paths, invoker);

        var produced = await assessor.ProduceAsync(
            new AssessmentScope.Words(["slow", "quick"], [AssessmentKind.Coverage],
                TimeSpan.FromMilliseconds(700), 123) { SecondPass = LongerTime },
            _candidate, CancellationToken.None);

        var timing = Assert.Single(produced, item => item.Kind == AssessmentKind.Coverage);
        var evidence = Assert.IsType<BatchInvocationEvidence>(timing.Invocation);
        var analysis = Assert.IsType<AssessmentRaw.Batch>(timing.Raw).Analysis;
        Assert.False(analysis.IsIncomplete);
        Assert.All(analysis.Words, word => Assert.Equal(WordOutcome.Analysed, word.Outcome));
        Assert.All(analysis.Words, word => Assert.False(word.Morphology!.TimedOut));
        var recovered = Assert.Single(analysis.Words, word => word.Word == "slow");
        Assert.True(recovered.WasRetried);
        Assert.Equal(2900L, recovered.ParserWork);
        Assert.Equal(700, evidence.PerWordTimeoutMs);
        var retry = Assert.IsType<StoppedWordRetry>(evidence.StoppedWordRetry);
        Assert.Equal(7000, retry.LimitMs);
        Assert.Equal((1, 1, 1, 0), (retry.Stopped, retry.Retried, retry.Recovered, retry.StillStopped));
        Assert.Equal("0\tslow\t900\t900\trecovered", retry.Words);
        var directory = Path.GetDirectoryName(evidence.TsvPath!)!;
        Assert.False(File.Exists(Path.Combine(directory, "first-pass.tsv")));
        Assert.False(File.Exists(Path.Combine(directory, "first-pass-analyses.jsonl")));
        Assert.False(File.Exists(Path.Combine(directory, "retry.tsv")));
        Assert.False(File.Exists(Path.Combine(directory, "retry-analyses.jsonl")));
        Assert.StartsWith("sha256:", retry.FirstPassTsvSha256, StringComparison.Ordinal);
        Assert.StartsWith("sha256:", retry.RetryTsvSha256, StringComparison.Ordinal);
        Assert.Equal(BatchInvocationEvidence.DigestFile(evidence.TsvPath!), evidence.TsvSha256);
        Assert.Equal(BatchInvocationEvidence.DigestFile(evidence.AnalysesPath!), evidence.AnalysesSha256);
        Assert.DoesNotContain("TIMEOUT", File.ReadAllText(evidence.TsvPath!));
        Assert.Equal(["batch", "batch"], FakeParser.Invocations(parser).Where(command => command == "batch"));
    }

    private static readonly TrialLimits LongerTime = new(TimeSpan.FromSeconds(7), 123);

    private static readonly TrialLimits RaisedLimits = new(null, ParserWorkLimit.Unbounded);

    [Fact]
    public async Task ASecondPassMeasuresEveryUnfinishedWordAgainUnderTheRaisedLimitAndRecordsIt()
    {
        var parser = FakeParser.CopyRecordingInvocations(Path.Combine(_root, "second-pass-parser"));
        FakeParser.BehaveBesideExecutable(parser, new
        {
            words = new object[]
            {
                new { word = "compound", outcome = "capped", recoversAtWorkCap = 50_000_000 },
                new { word = "slow", outcome = "timed-out", recoversAtTimeoutMs = 99_999_999 },
                new { word = "runaway", outcome = "capped" },
                new { word = "quick", outcome = "complete" },
            },
        });
        using var invoker = RealFakeInvoker(parser);
        var assessor = new PanGlossAssessor(_paths, invoker);

        var produced = await assessor.ProduceAsync(
            new AssessmentScope.Words(["compound", "slow", "runaway", "quick"], [AssessmentKind.Coverage],
                TimeSpan.FromMilliseconds(700), 20_000_000) { SecondPass = RaisedLimits },
            _candidate, CancellationToken.None);

        var evidence = Assert.IsType<BatchInvocationEvidence>(produced.Single().Invocation);
        var analysis = Assert.IsType<AssessmentRaw.Batch>(produced.Single().Raw).Analysis;
        Assert.Equal(WordOutcome.Analysed, analysis.Words.Single(word => word.Word == "compound").Outcome);
        Assert.Equal(WordOutcome.Capped, analysis.Words.Single(word => word.Word == "runaway").Outcome);
        Assert.Equal(WordOutcome.TimedOut, analysis.Words.Single(word => word.Word == "slow").Outcome);
        var retry = Assert.IsType<StoppedWordRetry>(evidence.StoppedWordRetry);
        Assert.True(retry.SecondPassWorkLimit!.IsUnbounded);
        Assert.NotNull(retry.SecondPassSeconds);
        Assert.Equal((3, 3, 1, 2), (retry.Stopped, retry.Retried, retry.Recovered, retry.StillStopped));
        Assert.Contains("compound", retry.ReplacedWords());
        Assert.Equal(20_000_000, evidence.PerWordParserWorkLimit.Work);
        Assert.Equal(["batch", "batch"], FakeParser.Invocations(parser).Where(command => command == "batch"));
    }

    private static readonly string[] SecondPassWords = ["compound", "slow", "runaway", "quick"];

    private async Task<(IReadOnlyList<ProducedAssessment> Produced, string Parser)> SecondPassWithScreen(string name, object screenBehaviour)
    {
        var parser = FakeParser.CopyRecordingInvocations(Path.Combine(_root, name));
        var words = new object[]
        {
            new { word = "compound", outcome = "capped", recoversAtWorkCap = 50_000_000 },
            new { word = "slow", outcome = "timed-out", recoversAtTimeoutMs = 99_999_999 },
            new { word = "runaway", outcome = "capped" },
            new { word = "quick", outcome = "complete" },
        };
        var merged = System.Text.Json.JsonSerializer.SerializeToNode(screenBehaviour)!.AsObject();
        merged["words"] = System.Text.Json.JsonSerializer.SerializeToNode(words);
        FakeParser.BehaveBesideExecutable(parser, merged);
        using var invoker = RealFakeInvoker(parser);
        var assessor = new PanGlossAssessor(_paths, invoker);
        var produced = await assessor.ProduceAsync(
            new AssessmentScope.Words(SecondPassWords, [AssessmentKind.Coverage], TimeSpan.FromMilliseconds(700), 20_000_000)
                { SecondPass = RaisedLimits },
            _candidate, CancellationToken.None);
        return (produced, parser);
    }

    [Fact]
    public async Task ASecondPassSettlesAWordTheScreenAnswersNoAsNoParseAndParsesOnlyTheRest()
    {
        var (produced, parser) = await SecondPassWithScreen("second-pass-screen-parser", new
        {
            screenAnswers = new Dictionary<string, string> { ["compound"] = "no", ["slow"] = "yes", ["runaway"] = "undecided" },
        });

        var evidence = Assert.IsType<BatchInvocationEvidence>(produced.Single().Invocation);
        var analysis = Assert.IsType<AssessmentRaw.Batch>(produced.Single().Raw).Analysis;
        // compound would recover if parsed again; the screen's no settled it as no parse instead.
        var compound = analysis.Words.Single(word => word.Word == "compound");
        Assert.Equal(WordOutcome.NoAnalysis, compound.Outcome);
        Assert.True(compound.WasRetried);
        Assert.Equal(WordOutcome.TimedOut, analysis.Words.Single(word => word.Word == "slow").Outcome);
        Assert.Equal(WordOutcome.Capped, analysis.Words.Single(word => word.Word == "runaway").Outcome);
        var screen = Assert.IsType<SecondPassScreen>(evidence.SecondPassScreen);
        Assert.Equal((3, 1, 1, 1), (screen.Words, screen.Settled, screen.Yes, screen.Undecided));
        Assert.Null(screen.Failure);
        Assert.True(screen.WorkLimit!.IsUnbounded);
        Assert.Equal(["compound"], screen.SettledForms());
        var retry = Assert.IsType<StoppedWordRetry>(evidence.StoppedWordRetry);
        Assert.Equal((3, 2, 0, 2), (retry.Stopped, retry.Retried, retry.Recovered, retry.StillStopped));
        Assert.DoesNotContain("compound", retry.ReplacedWords());
        Assert.Equal(evidence.TsvSha256, BatchInvocationEvidence.DigestFile(evidence.TsvPath!));
        Assert.Equal(evidence.AnalysesSha256, BatchInvocationEvidence.DigestFile(evidence.AnalysesPath!));
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(evidence.TsvPath!)!, "first-pass.tsv")));
        Assert.StartsWith("sha256:", retry.FirstPassTsvSha256, StringComparison.Ordinal);
        Assert.Equal(["batch", "screen", "batch"], FakeParser.Invocations(parser).Where(command => command is "screen" or "batch"));
    }

    [Fact]
    public async Task ASecondPassWhoseWordsTheScreenSettledRunsNoRetryBatch()
    {
        var (produced, parser) = await SecondPassWithScreen("second-pass-all-no-parser", new
        {
            screenAnswers = new Dictionary<string, string> { ["compound"] = "no", ["slow"] = "no", ["runaway"] = "no" },
        });

        var evidence = Assert.IsType<BatchInvocationEvidence>(produced.Single().Invocation);
        var analysis = Assert.IsType<AssessmentRaw.Batch>(produced.Single().Raw).Analysis;
        Assert.All(analysis.Words.Where(word => word.Word != "quick"), word => Assert.Equal(WordOutcome.NoAnalysis, word.Outcome));
        Assert.False(analysis.IsIncomplete);
        Assert.Null(evidence.StoppedWordRetry);
        Assert.Equal(3, evidence.SecondPassScreen!.Settled);
        Assert.True(evidence.SecondPassWorkLimit!.IsUnbounded);
        Assert.Equal(["batch"], FakeParser.Invocations(parser).Where(command => command == "batch"));
        Assert.Equal(evidence.TsvSha256, BatchInvocationEvidence.DigestFile(evidence.TsvPath!));
    }

    [Fact]
    public async Task ANoThatOnlyMeansTheWordCannotBeSegmentedSettlesNothing()
    {
        var (produced, _) = await SecondPassWithScreen("second-pass-shape-parser", new
        {
            screenAnswers = new Dictionary<string, string> { ["compound"] = "no:shape.invalid" },
        });

        var evidence = Assert.IsType<BatchInvocationEvidence>(produced.Single().Invocation);
        Assert.Equal((3, 0, 0, 3), (evidence.SecondPassScreen!.Words, evidence.SecondPassScreen.Settled,
            evidence.SecondPassScreen.Yes, evidence.SecondPassScreen.Undecided));
        Assert.Equal(WordOutcome.Analysed, Assert.IsType<AssessmentRaw.Batch>(produced.Single().Raw).Analysis.Words
            .Single(word => word.Word == "compound").Outcome);
    }

    [Theory]
    [InlineData("screenBuild", "refused", "screen-build-refused:fake")]
    public async Task AScreenThatRefusesTheGrammarSettlesNothingAndSaysWhyAndEveryWordIsParsedAgain(string property, object value, string failure)
    {
        var (produced, parser) = await SecondPassWithScreen("second-pass-refused-" + property, new Dictionary<string, object>
        {
            [property] = value,
            ["screenAnswers"] = new Dictionary<string, string> { ["compound"] = "no" },
        });

        var evidence = Assert.IsType<BatchInvocationEvidence>(produced.Single().Invocation);
        Assert.Equal(failure, evidence.SecondPassScreen!.Failure);
        Assert.Equal((3, 0), (evidence.SecondPassScreen.Words, evidence.SecondPassScreen.Settled));
        Assert.Equal(WordOutcome.Analysed, Assert.IsType<AssessmentRaw.Batch>(produced.Single().Raw).Analysis.Words
            .Single(word => word.Word == "compound").Outcome);
        Assert.Equal((3, 3), (evidence.StoppedWordRetry!.Stopped, evidence.StoppedWordRetry.Retried));
        Assert.Equal(["batch", "batch"], FakeParser.Invocations(parser).Where(command => command == "batch"));
    }

    [Fact]
    public async Task ASecondPassDoesNotRunWhenNoWordIsUnfinished()
    {
        var parser = FakeParser.CopyRecordingInvocations(Path.Combine(_root, "second-pass-none-parser"));
        FakeParser.BehaveBesideExecutable(parser, new { words = new object[] { new { word = "quick", outcome = "complete" } } });
        using var invoker = RealFakeInvoker(parser);
        var assessor = new PanGlossAssessor(_paths, invoker);

        var produced = await assessor.ProduceAsync(
            new AssessmentScope.Words(["quick"], [AssessmentKind.Coverage], TimeSpan.FromMilliseconds(700), 20_000_000)
                { SecondPass = RaisedLimits },
            _candidate, CancellationToken.None);

        Assert.Null(Assert.IsType<BatchInvocationEvidence>(produced.Single().Invocation).StoppedWordRetry);
        Assert.Equal(["batch"], FakeParser.Invocations(parser).Where(command => command == "batch"));
    }

    [Fact]
    public async Task WithoutASecondPassAWorkCappedWordIsNotMeasuredAgain()
    {
        var parser = FakeParser.CopyRecordingInvocations(Path.Combine(_root, "second-pass-off-parser"));
        FakeParser.BehaveBesideExecutable(parser, new
        {
            words = new object[] { new { word = "compound", outcome = "capped", recoversAtWorkCap = 50_000_000 } },
        });
        using var invoker = RealFakeInvoker(parser);
        var assessor = new PanGlossAssessor(_paths, invoker);

        var produced = await assessor.ProduceAsync(
            new AssessmentScope.Words(["compound"], [AssessmentKind.Coverage], TimeSpan.FromMilliseconds(700), 20_000_000),
            _candidate, CancellationToken.None);

        Assert.Null(Assert.IsType<BatchInvocationEvidence>(produced.Single().Invocation).StoppedWordRetry);
        Assert.True(Assert.IsType<AssessmentRaw.Batch>(produced.Single().Raw).Analysis.IsIncomplete);
        Assert.Null(Assert.IsType<BatchInvocationEvidence>(produced.Single().Invocation).SecondPassScreen);
        Assert.DoesNotContain("screen", FakeParser.Invocations(parser));
    }

    [Fact]
    public async Task ARunawayWordStillStopsUnderTheLongerLimitAndKeepsTheEvidenceIncomplete()
    {
        var parser = FakeParser.CopyRecordingInvocations(Path.Combine(_root, "runaway-parser"));
        FakeParser.BehaveBesideExecutable(parser, new
        {
            words = new object[]
            {
                new { word = "runaway", outcome = "timed-out", elapsedMs = 700 },
                new { word = "slow", outcome = "timed-out", recoversAtTimeoutMs = 5000 },
                new { word = "capped", outcome = "capped" },
                new { word = "memory", outcome = "memory-capped" },
            },
        });
        using var invoker = RealFakeInvoker(parser);
        var assessor = new PanGlossAssessor(_paths, invoker);

        var produced = await assessor.ProduceAsync(
            new AssessmentScope.Words(["runaway", "slow", "capped", "memory"], [AssessmentKind.Coverage],
                TimeSpan.FromMilliseconds(700), 123) { SecondPass = LongerTime }, _candidate, CancellationToken.None);

        var evidence = Assert.IsType<BatchInvocationEvidence>(produced.Single().Invocation);
        var analysis = Assert.IsType<AssessmentRaw.Batch>(produced.Single().Raw).Analysis;
        Assert.True(analysis.IsIncomplete);
        Assert.Equal(WordOutcome.TimedOut, analysis.Words[0].Outcome);
        Assert.True(analysis.Words[0].Morphology!.TimedOut);
        Assert.Equal(WordOutcome.Analysed, analysis.Words[1].Outcome);
        Assert.Equal(WordOutcome.Capped, analysis.Words[2].Outcome);
        Assert.Equal(WordOutcome.MemoryCapped, analysis.Words[3].Outcome);
        Assert.True(analysis.Words[3].Morphology!.Capped);
        Assert.Equal(2, analysis.Capped);
        var retry = Assert.IsType<StoppedWordRetry>(evidence.StoppedWordRetry);
        Assert.Equal((3, 3, 1, 2), (retry.Stopped, retry.Retried, retry.Recovered, retry.StillStopped));
        Assert.Contains("0\trunaway\t700\t700\tstill-stopped", retry.Words);
        Assert.Equal(2, FakeParser.Invocations(parser).Count(command => command == "batch"));
    }

    [Fact]
    public async Task AFinishedFirstPassIsKeptWhenTheRetrysRowsCannotBeWritten()
    {
        var parser = FakeParser.CopyRecordingInvocations(Path.Combine(_root, "unwritable-retry"));
        FakeParser.BehaveBesideExecutable(parser, new
        {
            words = new object[]
            {
                new { word = "slow", outcome = "timed-out", recoversAtTimeoutMs = 5000, elapsedMs = 900 },
                new { word = "quick", outcome = "complete" },
            },
        });
        using var invoker = RealFakeInvoker(parser);
        var assessor = new PanGlossAssessor(_paths, new BlockedRetryDiagnostics(invoker));

        var produced = await assessor.ProduceAsync(
            new AssessmentScope.Words(["slow", "quick"], [AssessmentKind.Coverage],
                TimeSpan.FromMilliseconds(700), 123) { SecondPass = LongerTime },
            _candidate, CancellationToken.None);

        var timing = Assert.Single(produced, item => item.Kind == AssessmentKind.Coverage);
        var analysis = Assert.IsType<AssessmentRaw.Batch>(timing.Raw).Analysis;
        Assert.Equal([WordOutcome.TimedOut, WordOutcome.Analysed], analysis.Words.Select(word => word.Outcome));
        var retry = Assert.IsType<StoppedWordRetry>(
            Assert.IsType<BatchInvocationEvidence>(timing.Invocation).StoppedWordRetry);
        Assert.StartsWith("the retry rows could not be written", retry.Failure, StringComparison.Ordinal);
    }

    // Puts a folder where the retry's diagnostics are copied, so that write fails after the first pass finished.
    private sealed class BlockedRetryDiagnostics(IPanGlossInvoker inner) : IPanGlossInvoker
    {
        public async Task<PanGlossOutcome> RunAsync(PanGlossRequest request, string label,
            CancellationToken cancellationToken, TimeSpan? wallClockCap = null)
        {
            var outcome = await inner.RunAsync(request, label, cancellationToken, wallClockCap);
            if (label != "assess:retry-stopped" &&
                outcome is PanGlossOutcome.Completed { BatchEvidence: { } evidence })
                Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(evidence.TsvPath!)!,
                    StoppedWordRetry.StandardErrorFileName));
            return outcome;
        }
    }

    [Theory]
    [InlineData("crash")]
    [InlineData("empty")]
    [InlineData("mismatch")]
    public async Task AFailedRetryIsRecordedWithItsReasonAndTheStoppedRowsStayStopped(string failure)
    {
        var parser = FakeParser.CopyRecordingInvocations(Path.Combine(_root, "failed-retry-" + failure));
        FakeParser.BehaveBesideExecutable(parser, new
        {
            words = new object[] { new { word = "slow", outcome = "timed-out", recoversAtTimeoutMs = 5000 } },
        });
        using var invoker = RealFakeInvoker(parser);
        var assessor = new PanGlossAssessor(_paths, new FailingRetryInvoker(invoker, failure));

        var produced = await assessor.ProduceAsync(
            new AssessmentScope.Words(["slow"], [AssessmentKind.Coverage], TimeSpan.FromMilliseconds(700), 123) { SecondPass = LongerTime },
            _candidate, CancellationToken.None);

        var evidence = Assert.IsType<BatchInvocationEvidence>(produced.Single().Invocation);
        var analysis = Assert.IsType<AssessmentRaw.Batch>(produced.Single().Raw).Analysis;
        Assert.True(analysis.IsIncomplete);
        Assert.Equal(WordOutcome.TimedOut, analysis.Words.Single().Outcome);
        var retry = Assert.IsType<StoppedWordRetry>(evidence.StoppedWordRetry);
        Assert.False(string.IsNullOrWhiteSpace(retry.Failure));
        Assert.Equal((1, 1, 0, 1), (retry.Stopped, retry.Retried, retry.Recovered, retry.StillStopped));
        Assert.Equal("0\tslow\t900\t-\tretry-failed", retry.Words.Replace("\t3\t", "\t900\t"));
        Assert.Equal(BatchInvocationEvidence.DigestFile(evidence.TsvPath!), evidence.TsvSha256);
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(evidence.TsvPath)!, "first-pass.tsv")));
    }

    [Fact]
    public async Task ARetryLeftWaitingByBusySlotsFailsTheRunInsteadOfLeavingTheWordsStopped()
    {
        var parser = FakeParser.CopyRecordingInvocations(Path.Combine(_root, "busy-retry"));
        FakeParser.BehaveBesideExecutable(parser, new
        {
            words = new object[] { new { word = "slow", outcome = "timed-out", recoversAtTimeoutMs = 5000 } },
        });
        using var invoker = RealFakeInvoker(parser);
        var assessor = new PanGlossAssessor(_paths, new FailingRetryInvoker(invoker, "busy"));

        var busy = await Assert.ThrowsAsync<AssessorUnavailableException>(() => assessor.ProduceAsync(
            new AssessmentScope.Words(["slow"], [AssessmentKind.Coverage], TimeSpan.FromMilliseconds(700), 123) { SecondPass = LongerTime },
            _candidate, CancellationToken.None));

        Assert.Equal("The slots stayed busy.", busy.SlotsBusyDetail);
    }

    [Fact]
    public async Task FrozenLimitsWithNoSecondPassMeasureNoStoppedWordAgain()
    {
        var parser = FakeParser.CopyRecordingInvocations(Path.Combine(_root, "no-second-pass-parser"));
        FakeParser.BehaveBesideExecutable(parser, new
        {
            words = new object[] { new { word = "slow", outcome = "timed-out", recoversAtTimeoutMs = 5000 } },
        });
        using var invoker = RealFakeInvoker(parser);
        var assessor = new PanGlossAssessor(_paths, invoker);

        var produced = await assessor.ProduceAsync(
            new AssessmentScope.Words(["slow"], [AssessmentKind.Coverage], TimeSpan.FromMilliseconds(700), 123),
            _candidate, CancellationToken.None);

        Assert.Null(Assert.IsType<BatchInvocationEvidence>(produced.Single().Invocation).StoppedWordRetry);
        Assert.Equal(["batch"], FakeParser.Invocations(parser).Where(command => command == "batch"));
    }

    private sealed class FailingRetryInvoker(IPanGlossInvoker inner, string failure) : IPanGlossInvoker
    {
        public async Task<PanGlossOutcome> RunAsync(PanGlossRequest request, string label,
            CancellationToken cancellationToken, TimeSpan? wallClockCap = null)
        {
            if (label != "assess:retry-stopped") return await inner.RunAsync(request, label, cancellationToken, wallClockCap);
            if (failure == "crash") return new PanGlossOutcome.Unavailable("the parser crashed");
            if (failure == "busy")
                return new PanGlossOutcome.Unavailable("The slots stayed busy.") { SlotsBusy = true };
            if (failure == "mismatch" && request is PanGlossRequest.Batch batch)
                request = batch with { Words = ["other"] };
            var outcome = await inner.RunAsync(request, label, cancellationToken, wallClockCap);
            if (failure == "empty" && outcome is PanGlossOutcome.Completed done)
            {
                File.WriteAllText(done.BatchEvidence!.TsvPath!, string.Empty);
                return done with
                {
                    Output = string.Empty,
                    BatchEvidence = done.BatchEvidence with
                    {
                        TsvSha256 = BatchInvocationEvidence.DigestFile(done.BatchEvidence.TsvPath!),
                    },
                };
            }
            return outcome;
        }
    }

    [Fact]
    public async Task AWordThatHitTheAttemptCapIsNotRetriedBecauseLoadDoesNotChangeIt()
    {
        var parser = FakeParser.CopyRecordingInvocations(Path.Combine(_root, "capped-parser"));
        FakeParser.BehaveBesideExecutable(parser, new { words = new object[] { new { word = "capped", outcome = "capped" } } });
        using var invoker = RealFakeInvoker(parser);
        var assessor = new PanGlossAssessor(_paths, invoker);

        var produced = await assessor.ProduceAsync(
            new AssessmentScope.Words(["capped"], [AssessmentKind.Coverage], TimeSpan.FromMilliseconds(700), 123),
            _candidate, CancellationToken.None);

        Assert.Null(Assert.IsType<BatchInvocationEvidence>(produced.Single().Invocation).StoppedWordRetry);
        Assert.Single(FakeParser.Invocations(parser), command => command == "batch");
    }

    [Fact]
    public async Task RepeatedRunsKeepEarlierArtifactsUnchanged()
    {
        using var invoker = RealFakeInvoker();
        var assessor = new PanGlossAssessor(_paths, invoker);
        var first = await assessor.ProduceAsync(Scope(), _candidate, CancellationToken.None);
        var firstRows = first[0].Invocation!.TsvPath;
        var firstBytes = File.ReadAllBytes(firstRows!);
        var second = await assessor.ProduceAsync(Scope(), _candidate, CancellationToken.None);

        Assert.NotEqual(first[0].Invocation!.InvocationId, second[0].Invocation!.InvocationId);
        Assert.NotEqual(firstRows, second[0].Invocation!.TsvPath);
        Assert.Equal(firstBytes, File.ReadAllBytes(firstRows!));
        Assert.Equal(first[0].Invocation!.TsvSha256, BatchInvocationEvidence.DigestFile(firstRows!));
    }

    [Fact]
    public async Task CorrectnessReleasesRetainedSourceBeforeHashingIt()
    {
        var project = _pristine.CopyProjectFile();
        using var invoker = RealFakeInvoker();
        var assessor = new PanGlossAssessor(_paths, invoker, path =>
        {
            Assert.False(File.Exists(path + ".lock"), "The source cache is still open while its bytes are hashed.");
            return BatchInvocationEvidence.DigestSource(path);
        });

        var produced = await assessor.ProduceAsync(
            Scope(AssessmentKind.Correctness), Path.GetDirectoryName(project)!, CancellationToken.None);

        var correctness = Assert.Single(produced);
        Assert.Equal(AssessmentKind.Correctness, correctness.Kind);
        Assert.Equal(BatchInvocationEvidence.DigestSource(correctness.Invocation!.SourcePath!),
            correctness.GrammarSourceSha256);
    }

    [Fact]
    public async Task CorrectnessRequiresRetainedInvocationEvidence()
    {
        var invoker = new FakeInvoker();
        var assessor = new PanGlossAssessor(_paths, invoker);
        Assert.Contains(AssessmentKind.Correctness, assessor.SupportedKinds);
        var refusal = await Assert.ThrowsAsync<AssessorUnavailableException>(() =>
            assessor.ProduceAsync(Scope(AssessmentKind.Correctness), _candidate, CancellationToken.None));
        Assert.Contains("evidence", refusal.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Single(invoker.Requests);
    }

    [Fact]
    public async Task MalformedMorphologyIsARefusalAndUnpublishedArtifactsAreRemoved()
    {
        using var real = RealFakeInvoker();
        var invoker = new CorruptingInvoker(real);
        var assessor = new PanGlossAssessor(_paths, invoker);
        var refusal = await Assert.ThrowsAsync<AssessorUnavailableException>(() =>
            assessor.ProduceAsync(Scope(AssessmentKind.Coverage), _candidate, CancellationToken.None));
        Assert.Contains("morphology", refusal.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(Directory.Exists(invoker.ArtifactDirectory));
    }

    [Fact]
    public async Task ChangedTsvArtifactIsRefusedAndUnpublishedArtifactsAreRemoved()
    {
        using var real = RealFakeInvoker();
        var invoker = new TsvMutatingInvoker(real);
        var assessor = new PanGlossAssessor(_paths, invoker);

        try
        {
            var refusal = await Assert.ThrowsAsync<AssessorUnavailableException>(() =>
                assessor.ProduceAsync(Scope(), _candidate, CancellationToken.None));

            Assert.Contains("TSV", refusal.Message, StringComparison.OrdinalIgnoreCase);
            Assert.False(Directory.Exists(invoker.ArtifactDirectory));
        }
        finally
        {
            if (Directory.Exists(invoker.ArtifactDirectory))
                Directory.Delete(invoker.ArtifactDirectory, recursive: true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CompletedPayloadMustMatchItsRetainedArtifact(bool mutateTsv)
    {
        using var real = RealFakeInvoker();
        var invoker = new PayloadMutatingInvoker(real, mutateTsv);
        var assessor = new PanGlossAssessor(_paths, invoker);

        try
        {
            var refusal = await Assert.ThrowsAsync<AssessorUnavailableException>(() =>
                assessor.ProduceAsync(Scope(), _candidate, CancellationToken.None));

            Assert.Contains(mutateTsv ? "TSV" : "morphology", refusal.Message, StringComparison.OrdinalIgnoreCase);
            Assert.True(invoker.ArtifactsMatchEvidence);
            Assert.False(Directory.Exists(invoker.ArtifactDirectory));
        }
        finally
        {
            if (Directory.Exists(invoker.ArtifactDirectory))
                Directory.Delete(invoker.ArtifactDirectory, recursive: true);
        }
    }

    private sealed class CorruptingInvoker(IPanGlossInvoker inner) : IPanGlossInvoker
    {
        public string? ArtifactDirectory { get; private set; }
        public async Task<PanGlossOutcome> RunAsync(PanGlossRequest request, string label,
            CancellationToken cancellationToken, TimeSpan? wallClockCap = null)
        {
            var result = Assert.IsType<PanGlossOutcome.Completed>(await inner.RunAsync(request, label, cancellationToken, wallClockCap));
            ArtifactDirectory = Path.GetDirectoryName(result.BatchEvidence!.AnalysesPath);
            const string malformed = "{\"schema\":\"obsolete\"}";
            File.WriteAllText(result.BatchEvidence.AnalysesPath!, malformed);
            return result with
            {
                MorphologyOutput = malformed,
                BatchEvidence = result.BatchEvidence with
                { AnalysesSha256 = BatchInvocationEvidence.DigestFile(result.BatchEvidence.AnalysesPath!) },
            };
        }
    }

    private sealed class TsvMutatingInvoker(IPanGlossInvoker inner) : IPanGlossInvoker
    {
        public string? ArtifactDirectory { get; private set; }

        public async Task<PanGlossOutcome> RunAsync(PanGlossRequest request, string label,
            CancellationToken cancellationToken, TimeSpan? wallClockCap = null)
        {
            var completed = Assert.IsType<PanGlossOutcome.Completed>(
                await inner.RunAsync(request, label, cancellationToken, wallClockCap));
            var evidence = completed.BatchEvidence!;
            ArtifactDirectory = Path.GetDirectoryName(evidence.TsvPath)!;
            File.AppendAllText(evidence.TsvPath!, "mutated after invocation");
            return completed;
        }
    }

    private sealed class PayloadMutatingInvoker(IPanGlossInvoker inner, bool mutateTsv) : IPanGlossInvoker
    {
        public string? ArtifactDirectory { get; private set; }
        public bool ArtifactsMatchEvidence { get; private set; }

        public async Task<PanGlossOutcome> RunAsync(PanGlossRequest request, string label,
            CancellationToken cancellationToken, TimeSpan? wallClockCap = null)
        {
            var completed = Assert.IsType<PanGlossOutcome.Completed>(
                await inner.RunAsync(request, label, cancellationToken, wallClockCap));
            var evidence = completed.BatchEvidence!;
            ArtifactDirectory = Path.GetDirectoryName(evidence.TsvPath)!;
            ArtifactsMatchEvidence = BatchInvocationEvidence.DigestFile(evidence.TsvPath!) == evidence.TsvSha256 &&
                BatchInvocationEvidence.DigestFile(evidence.AnalysesPath!) == evidence.AnalysesSha256;
            if (!mutateTsv)
            {
                var morphology = System.Text.Json.JsonSerializer.Deserialize<SIL.Motif.Contract.Responses.ParseWordEvidence>(
                    File.ReadAllText(evidence.AnalysesPath!), SIL.Motif.Host.Parser.ParseMorphEvidence.JsonOptions)!;
                var changed = morphology with
                {
                    Analyses =
                    [
                        new SIL.Motif.Contract.Responses.ParseAnalysis(
                        [
                            new SIL.Motif.Contract.Responses.ParseMorph(
                                "00000000-0000-0000-0000-000000000001",
                                "00000000-0000-0000-0000-000000000002", null, null),
                        ]),
                    ],
                };
                return completed with
                {
                    MorphologyOutput = System.Text.Json.JsonSerializer.Serialize(changed,
                        SIL.Motif.Host.Parser.ParseMorphEvidence.JsonOptions),
                };
            }
            var tsvText = File.ReadAllText(evidence.TsvPath!);
            var lineEnd = tsvText.IndexOf('\n');
            var cells = tsvText[..lineEnd].Split('\t');
            cells[^1] = "forged-signature";
            return completed with
            {
                Output = string.Join('\t', cells) + tsvText[lineEnd..],
            };
        }
    }

    [Fact]
    public async Task ACompletedBatchWithoutInvocationEvidenceIsRefused()
    {
        var assessor = new PanGlossAssessor(_paths, new FakeInvoker());
        var refusal = await Assert.ThrowsAsync<AssessorUnavailableException>(() =>
            assessor.ProduceAsync(Scope(AssessmentKind.Coverage), _candidate, CancellationToken.None));
        Assert.Contains("evidence", refusal.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CancellationAndUnavailabilityNeverReturnProducedRows()
    {
        var invoker = new FakeInvoker { Respond = _ => new PanGlossOutcome.Cancelled() };
        var assessor = new PanGlossAssessor(_paths, invoker);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            assessor.ProduceAsync(Scope(), _candidate, CancellationToken.None));
        invoker.Respond = _ => new PanGlossOutcome.Unavailable("no parser");
        var refusal = await Assert.ThrowsAsync<AssessorUnavailableException>(() =>
            assessor.ProduceAsync(Scope(), _candidate, CancellationToken.None));
        Assert.Contains("no parser", refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AMemoryLimitOutcomeReachesTheCallerAsATypedKillNotMessageText()
    {
        var kill = new PanGlossMemoryKill(12UL * 1024 * 1024 * 1024, null);
        var assessor = new PanGlossAssessor(_paths,
            new FakeInvoker { Respond = _ => new PanGlossOutcome.MemoryLimit(kill) });

        var refusal = await Assert.ThrowsAsync<AssessorUnavailableException>(() =>
            assessor.ProduceAsync(Scope(), _candidate, CancellationToken.None));

        Assert.Equal(kill, refusal.MemoryKill);
    }

    private static AssessmentScope.Words Scope(params AssessmentKind[] collect) =>
        new(["motifa"], collect.Length == 0 ? [AssessmentKind.Coverage] : collect,
            TimeSpan.FromMilliseconds(700), 123);

    [Fact]
    public async Task OneBatchRetainsPartialCapAndLaterCompletedWordWithoutAFalseCompletedVerdict()
    {
        using var real = RealFakeInvoker();
        var invoker = new RewritingInvoker(real);
        var assessor = new PanGlossAssessor(_paths, invoker);
        var produced = await assessor.ProduceAsync(
            new AssessmentScope.Words(["motifa", "motifb"], [AssessmentKind.Coverage],
                TimeSpan.FromMilliseconds(700), 123), _candidate, CancellationToken.None);

        Assert.Equal(1, invoker.Calls);
        var batch = Assert.IsType<AssessmentRaw.Batch>(produced[0].Raw).Analysis;
        Assert.Equal(1, batch.Incomplete);
        Assert.Equal(1, batch.Adjudicated);
        Assert.Equal(SIL.Motif.Host.Parser.WordOutcome.Capped, batch.Words[0].Outcome);
        Assert.Equal("partial-match", batch.Words[0].Signature);
        Assert.Equal(SIL.Motif.Host.Parser.WordOutcome.Analysed, batch.Words[1].Outcome);
        Assert.Contains("warning: retained diagnostic", batch.Warnings);
        Assert.Null(produced[0].DiagnosticCount);
    }

    [Fact]
    public async Task AWordPastTheWordLimitFailsTheAssessmentAndLeavesNoEvidence()
    {
        var parser = FakeParser.CopyReportingVersion(Path.Combine(_root, "not-parsed-assess"), "0.50.0");
        FakeParser.BehaveBesideExecutable(parser, new
        {
            words = new[] { new { word = "motifb", outcome = "not-parsed" } },
        });
        using var invoker = RealFakeInvoker(parser);
        var assessor = new PanGlossAssessor(_paths, invoker);

        var exception = await Assert.ThrowsAsync<AssessorUnavailableException>(() => assessor.ProduceAsync(
            new AssessmentScope.Words(["motifa", "motifb"], [AssessmentKind.Coverage],
                TimeSpan.FromMilliseconds(700), 123), _candidate, CancellationToken.None));

        Assert.Contains("1 word", exception.Message);
        Assert.Contains("--max-words all", exception.Message);
        Assert.Contains("0.50.0", exception.Message);
        var runsRoot = Path.Combine(_root, "worker", MotifDataPaths.AssessmentRunsFolder);
        Assert.Empty(Directory.Exists(runsRoot) ? Directory.GetDirectories(runsRoot) : []);
    }

    [Fact]
    public async Task ARetryBatchWithNotParsedRowsFailsTheAssessmentInsteadOfRecovering()
    {
        var parser = FakeParser.CopyReportingVersion(Path.Combine(_root, "not-parsed-retry"), "0.50.0");
        FakeParser.BehaveBesideExecutable(parser, new
        {
            words = new[]
            {
                new { word = "slow", outcome = "timed-out", recoversAtTimeoutMs = 1000, recoveredOutcome = "not-parsed" },
            },
        });
        using var invoker = RealFakeInvoker(parser);
        var assessor = new PanGlossAssessor(_paths, invoker);

        var exception = await Assert.ThrowsAsync<AssessorUnavailableException>(() => assessor.ProduceAsync(
            new AssessmentScope.Words(["slow"], [AssessmentKind.Coverage],
                TimeSpan.FromMilliseconds(500), 123) { SecondPass = LongerTime }, _candidate, CancellationToken.None));

        Assert.Contains("1 word", exception.Message);
        Assert.Contains("--max-words all", exception.Message);
        Assert.Contains("0.50.0", exception.Message);
    }

    [Fact]
    public async Task BatchPassesScreenFirstSkipAndPreservesScreenedOutcomeWithZeroWork()
    {
        var parser = FakeParser.CopyRecordingInvocations(Path.Combine(_root, "screened-assess"));
        FakeParser.BehaveBesideExecutable(parser, new
        {
            words = new object[]
            {
                new { word = "kat", outcome = "screened" },
                new { word = "motifa", outcome = "complete", parserWork = 420 },
            },
        });
        using var invoker = RealFakeInvoker(parser);
        var assessor = new PanGlossAssessor(_paths, invoker);

        var produced = await assessor.ProduceAsync(
            new AssessmentScope.Words(["kat", "motifa"], [AssessmentKind.Coverage],
                TimeSpan.FromMilliseconds(700), 123), _candidate, CancellationToken.None);

        var batch = Assert.IsType<AssessmentRaw.Batch>(Assert.Single(produced).Raw).Analysis;
        Assert.Equal(WordOutcome.NoAnalysis, batch.Words[0].Outcome);
        Assert.True(batch.Words[0].Screened);
        Assert.True(batch.Words[0].Morphology!.Screened);
        Assert.Equal(0L, batch.Words[0].ParserWork);
        Assert.Equal(WordOutcome.Analysed, batch.Words[1].Outcome);
        Assert.False(batch.Words[1].Screened);
        Assert.False(batch.Words[1].Morphology!.Screened);
        Assert.Equal(420L, batch.Words[1].ParserWork);
        Assert.Equal(0, batch.Incomplete);
        Assert.Equal(2, batch.Adjudicated);
    }

    [Fact]
    public async Task MismatchedTsvOkAndJsonlScreenedFailsTheAssessment()
    {
        using var inner = RealFakeInvoker();
        var invoker = new ScreenedMismatchInvoker(inner);
        var assessor = new PanGlossAssessor(_paths, invoker);

        await Assert.ThrowsAsync<AssessorUnavailableException>(() => assessor.ProduceAsync(
            new AssessmentScope.Words(["motifa"], [AssessmentKind.Coverage],
                TimeSpan.FromMilliseconds(700), 123), _candidate, CancellationToken.None));
    }

    private sealed class ScreenedMismatchInvoker(IPanGlossInvoker inner) : IPanGlossInvoker
    {
        public async Task<PanGlossOutcome> RunAsync(PanGlossRequest request, string label,
            CancellationToken cancellationToken, TimeSpan? wallClockCap = null)
        {
            var completed = Assert.IsType<PanGlossOutcome.Completed>(
                await inner.RunAsync(request, label, cancellationToken, wallClockCap));
            var evidence = completed.BatchEvidence!;
            const string rows = "0\tmotifa\t0\tok\t-\t0\n";
            const string jsonl =
                "{\"schema\":\"pangloss.parse-analysis\",\"schemaVersion\":1,\"index\":0,\"word\":\"motifa\"," +
                "\"elapsedMs\":0,\"capped\":false,\"timedOut\":false,\"invalidShape\":false," +
                "\"analyses\":[],\"unavailable\":[],\"screened\":true}\n";
            File.WriteAllText(evidence.TsvPath!, rows);
            File.WriteAllText(evidence.AnalysesPath!, jsonl);
            return completed with
            {
                Output = rows,
                MorphologyOutput = jsonl,
                BatchEvidence = evidence with
                {
                    TsvSha256 = BatchInvocationEvidence.DigestFile(evidence.TsvPath!),
                    AnalysesSha256 = BatchInvocationEvidence.DigestFile(evidence.AnalysesPath!),
                },
            };
        }
    }

    private sealed class RewritingInvoker(IPanGlossInvoker inner) : IPanGlossInvoker
    {
        public int Calls { get; private set; }

        public async Task<PanGlossOutcome> RunAsync(PanGlossRequest request, string label,
            CancellationToken cancellationToken, TimeSpan? wallClockCap = null)
        {
            Calls++;
            var completed = Assert.IsType<PanGlossOutcome.Completed>(
                await inner.RunAsync(request, label, cancellationToken, wallClockCap));
            var evidence = completed.BatchEvidence!;
            const string rows = "0\tmotifa\t700\tCAP\tpartial-match\n1\tmotifb\t12\tok\tcomplete-match\n";
            const string warnings = "warning: retained diagnostic";
            File.WriteAllText(evidence.TsvPath!, rows);
            File.WriteAllText(evidence.StandardErrorPath!, warnings);
            var morphology = SIL.Motif.Host.Parser.ParseMorphEvidence.Read(
                File.ReadAllText(evidence.AnalysesPath!), ["motifa", "motifb"])
                .Select((row, index) => row with
                {
                    ElapsedMs = index == 0 ? 700 : 12, Capped = index == 0,
                    Unavailable = ["Fixture partial identity unavailable"],
                });
            var jsonl = string.Join("\n", morphology.Select(row => System.Text.Json.JsonSerializer.Serialize(
                row, SIL.Motif.Host.Parser.ParseMorphEvidence.JsonOptions)));
            File.WriteAllText(evidence.AnalysesPath!, jsonl);
            return completed with
            {
                Output = rows,
                StandardError = warnings,
                MorphologyOutput = jsonl,
                BatchEvidence = evidence with
                {
                    AnalysesSha256 = BatchInvocationEvidence.DigestFile(evidence.AnalysesPath!),
                    TsvSha256 = BatchInvocationEvidence.DigestFile(evidence.TsvPath!),
                    StandardErrorSha256 = BatchInvocationEvidence.DigestFile(evidence.StandardErrorPath!),
                },
            };
        }
    }

    [Fact]
    public async Task RefusedPreExistingArtifactDirectoryIsNeverDeletedByTheAssessor()
    {
        var existing = Directory.CreateDirectory(Path.Combine(_root, "existing")).FullName;
        var sentinel = Path.Combine(existing, "keep.txt");
        File.WriteAllText(sentinel, "saved evidence");
        using var invoker = RealFakeInvoker();
        var assessor = new PanGlossAssessor(new FixedDirectory(existing), invoker);

        await Assert.ThrowsAsync<AssessorUnavailableException>(() =>
            assessor.ProduceAsync(Scope(), _candidate, CancellationToken.None));

        Assert.Equal("saved evidence", File.ReadAllText(sentinel));
    }

    [Fact]
    public async Task CompletedSecondPassWithNoStoppedWordsWritesNoParseResumeFile()
    {
        var storePath = Path.Combine(_root, "no-stopped.motif.db");
        var paths = new AssessmentRunStore(WorkspaceOwnership.Bootstrap(Path.Combine(_root, "worker-no-stopped")), storePath);
        var parser = FakeParser.CopyRecordingInvocations(Path.Combine(_root, "no-stopped-parser"));
        FakeParser.BehaveBesideExecutable(parser, new
        {
            words = new object[] { new { word = "quick", outcome = "complete" } },
        });
        using var invoker = RealFakeInvoker(parser);
        var assessor = new PanGlossAssessor(paths, invoker);

        await assessor.ProduceAsync(
            new AssessmentScope.Words(["quick"], [AssessmentKind.Coverage], TimeSpan.FromMilliseconds(700), 20_000_000)
                { SecondPass = RaisedLimits },
            _candidate, CancellationToken.None);

        Assert.False(Directory.Exists(MotifDataPaths.ParseResume(storePath)));
    }

    [Fact]
    public async Task CancelledSecondPassInRamScratchKeepsFirstPassFinishedWords()
    {
        var storePath = Path.Combine(_root, "ram-second-pass.motif.db");
        var paths = new AssessmentRunStore(WorkspaceOwnership.Bootstrap(Path.Combine(_root, "worker-ram-second")), storePath);
        var parser = FakeParser.CopyRecordingInvocations(Path.Combine(_root, "ram-second-parser"));
        FakeParser.BehaveBesideExecutable(parser, new
        {
            words = new object[]
            {
                new { word = "quick", outcome = "complete" },
                new { word = "slow", outcome = "timed-out", recoversAtTimeoutMs = 99_999_999 },
            },
        });
        using var inner = RealFakeInvoker(parser);
        var invoker = new CancelSecondBatchInvoker(inner);
        var assessor = new PanGlossAssessor(paths, invoker, retainArtifacts: false);

        await Assert.ThrowsAsync<OperationCanceledException>(() => assessor.ProduceAsync(
            new AssessmentScope.Words(["quick", "slow"], [AssessmentKind.Coverage], TimeSpan.FromMilliseconds(700), 20_000_000)
                { SecondPass = RaisedLimits },
            _candidate, CancellationToken.None));

        var folder = MotifDataPaths.ParseResume(storePath);
        var file = Assert.Single(Directory.GetFiles(folder, "*.jsonl.gz"));
        var key = Path.GetFileName(file)[..^ParseResumeStore.Extension.Length];
        Assert.Equal(["quick", "slow"], ParseResumeStore.Read(folder, key).Select(row => row.Word).Order());
    }

    private sealed class CancelSecondBatchInvoker(IPanGlossInvoker inner) : IPanGlossInvoker
    {
        public string? ExecutableSha256 => inner.ExecutableSha256;
        public string? ExecutablePath => inner.ExecutablePath;
        public string? ReadExecutableVersion() => inner.ReadExecutableVersion();

        public Task<PanGlossOutcome> RunAsync(PanGlossRequest request, string label,
            CancellationToken cancellationToken, TimeSpan? wallClockCap = null) =>
            label == "assess:retry-stopped"
                ? Task.FromResult<PanGlossOutcome>(new PanGlossOutcome.Cancelled())
                : inner.RunAsync(request, label, cancellationToken, wallClockCap);
    }

    [Theory]
    [InlineData("parser", "before-the-parse")]
    [InlineData("project", "before-the-parse")]
    [InlineData("parser", "before-a-parse-that-moves")]
    [InlineData("project", "before-a-parse-that-moves")]
    [InlineData("parser", "while-the-rest-waits")]
    [InlineData("project", "while-the-rest-waits")]
    public async Task AChangeAfterTheKeptRowsWereLoadedParsesEveryWordAgain(string changed, string when)
    {
        var storePath = Path.Combine(_root, "stale.motif.db");
        var paths = new AssessmentRunStore(WorkspaceOwnership.Bootstrap(Path.Combine(_root, "worker-stale")), storePath);
        var parser = FakeParser.Copy(Path.Combine(_root, "stale-parser"));
        var log = Path.Combine(_root, "stale-words.log");
        var release = Path.Combine(_root, "stale-release");
        var moves = when != "before-the-parse";
        // The words of the small lane's parse that finish before its time is up.
        var finishedFirst = when == "while-the-rest-waits" ? 1 : 2;
        for (var index = 0; index < (moves ? finishedFirst : 3); index++) File.WriteAllText(release + "." + index, "");
        FakeParser.BehaveBesideExecutable(parser, new
        {
            streamProgress = true, holdEachWordUntil = release,
            batchWordsLogPath = log,
        });
        var grammarPath = Path.Combine(_candidate, "project.fwdata");
        var workLimit = new ParserWorkLimit(500);
        SeedResumeRow(storePath, parser, grammarPath, workLimit, [("alpha", "ok", 4, false, false)]);
        string Key() => ParseResumeStore.Key(BatchInvocationEvidence.DigestSource(grammarPath),
            BatchInvocationEvidence.DigestFile(parser),
            new PanGlossRequest.Batch(grammarPath, ["alpha"], null, workLimit));
        var loadedKey = Key();
        void Change() => File.AppendAllText(changed == "parser" ? parser : grammarPath, " ");

        using var lane = new SteppedLane(DateTimeOffset.UnixEpoch);
        using var installed = TimingLanes.Use(lane);
        using var output = InvocationOutput.Begin(null, NoticeMode.Collect);
        using var admissions = moves ? PanGlossSlotWait.CollectForWords(3) : null;
        var slot = "MotifAssessorStale-" + Guid.NewGuid().ToString("N");
        using var holderQueue = new MachinePanGlossQueue([slot + "-0", slot + "-1"]);
        var free = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var holder = moves ? holderQueue.RunAsync("corpus", (_, _) => free.Task, CancellationToken.None) : Task.CompletedTask;
        using var inner = new PanGlossInvoker(parser, new MachinePanGlossQueue([slot + "-0", slot + "-1"]));
        var assessor = new PanGlossAssessor(paths,
            when == "while-the-rest-waits" ? inner : new ChangingInvoker(inner, Change));
        var enough = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var running = assessor.ProduceAsync(
            new AssessmentScope.Words(["alpha", "beta", "gamma"], [AssessmentKind.Coverage], TimeSpan.FromSeconds(1), workLimit),
            _candidate, progress => { if (progress.Completed >= 2) enough.TrySetResult(); },
            isWaiting => { if (isWaiting) waiting.TrySetResult(); }, CancellationToken.None);
        if (moves)
        {
            await Wait.Bound(enough.Task, "the small lane's parse finished some words");
            lane.Advance(TimeSpan.FromMinutes(10));
            await Wait.Bound(waiting.Task, "the rest waits for the whole-corpus lane");
            if (when == "while-the-rest-waits") Change();
            for (var index = 0; index < 3; index++) File.WriteAllText(release + "." + index, "");
            free.SetResult(0);
        }
        await Wait.UntilAsync(() => running.IsCompleted, "the parse finished",
            between: () => lane.Advance(TimeSpan.FromMilliseconds(100)));
        var produced = await running;
        await Wait.Bound(holder, "the whole-corpus lane was released");

        string[] expected = when switch
        {
            "before-the-parse" => ["alpha,beta,gamma"],
            "before-a-parse-that-moves" => ["alpha,beta,gamma", "gamma"],
            _ => ["beta,gamma", "alpha,beta,gamma"],
        };
        Assert.Equal(expected, File.ReadAllLines(log));
        Assert.Equal(0, Assert.IsType<BatchInvocationEvidence>(produced[0].Invocation).ResumedWords);
        Assert.Contains(output.Notices, notice => notice.Text.Contains("all 3 words are parsed again"));
        Assert.NotEqual(loadedKey, Key());
        Assert.Equal(Key(), produced[0].ParseResumeKey);
        // The old key holds only what was parsed before the change.
        string[] before = when == "while-the-rest-waits" ? ["alpha", "beta"] : ["alpha"];
        Assert.Equal(before,
            ParseResumeStore.Read(MotifDataPaths.ParseResume(storePath), loadedKey).Select(row => row.Word).Order());
    }

    [Fact]
    public async Task AMovedAssessmentUsesAFreshArtifactDirectoryWhenTheFirstCannotBeDeleted()
    {
        var storePath = Path.Combine(_root, "stuck.motif.db");
        var innerPaths = new AssessmentRunStore(WorkspaceOwnership.Bootstrap(Path.Combine(_root, "worker-stuck")), storePath);
        var paths = new RecordingArtifactPaths(innerPaths);
        var parser = FakeParser.Copy(Path.Combine(_root, "stuck-parser"));
        var log = Path.Combine(_root, "stuck-words.log");
        var release = Path.Combine(_root, "stuck-release");
        File.WriteAllText(release + ".0", "");
        File.WriteAllText(release + ".1", "");
        FakeParser.BehaveBesideExecutable(parser, new
        {
            streamProgress = true, holdEachWordUntil = release, batchWordsLogPath = log,
        });
        using var lane = new SteppedLane(DateTimeOffset.UnixEpoch);
        using var installed = TimingLanes.Use(lane);
        using var admissions = PanGlossSlotWait.CollectForWords(3);
        var slot = "MotifAssessorStuck-" + Guid.NewGuid().ToString("N");
        using var invoker = new PanGlossInvoker(parser, new MachinePanGlossQueue([slot + "-0", slot + "-1"]));
        var assessor = new PanGlossAssessor(paths, invoker);
        var twoFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? lockedChild = null;
        FileStream? windowsLock = null;
        try
        {
            var running = assessor.ProduceAsync(
                new AssessmentScope.Words(["alpha", "beta", "gamma"], [AssessmentKind.Coverage],
                    TimeSpan.FromSeconds(1), new ParserWorkLimit(500)),
                _candidate, progress => { if (progress.Completed >= 2) twoFinished.TrySetResult(); },
                null, CancellationToken.None);
            await Wait.Bound(twoFinished.Task, "two words finished");
            var firstDirectory = paths.Directories[0];
            if (HostPlatform.IsWindows)
            {
                windowsLock = new FileStream(Path.Combine(firstDirectory, "held"),
                    FileMode.Create, FileAccess.ReadWrite, FileShare.Read);
            }
            else
            {
                lockedChild = Path.Combine(firstDirectory, "locked");
                Directory.CreateDirectory(lockedChild);
                File.WriteAllText(Path.Combine(lockedChild, "held"), "x");
                File.SetUnixFileMode(lockedChild, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            }
            lane.Advance(TimeSpan.FromMinutes(10));
            var produced = await Wait.Bound(running, "the moved assessment finished");

            var evidence = Assert.IsType<BatchInvocationEvidence>(produced[0].Invocation);
            Assert.Equal(["alpha,beta,gamma", "gamma"], File.ReadAllLines(log));
            Assert.Equal(2, paths.Directories.Count);
            Assert.True(Directory.Exists(paths.Directories[0]));
            Assert.Equal(Path.GetFileName(paths.Directories[1]), evidence.InvocationId);
        }
        finally
        {
            windowsLock?.Dispose();
            if (!HostPlatform.IsWindows && lockedChild is not null && Directory.Exists(lockedChild))
                File.SetUnixFileMode(lockedChild, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private sealed class RecordingArtifactPaths(IAssessorCachePathResolver inner) : IAssessorCachePathResolver
    {
        public List<string> Directories { get; } = [];
        public string? ParseResumeDirectory => inner.ParseResumeDirectory;
        public string? SharedArtifactDirectory => inner.SharedArtifactDirectory;
        public string DirectoryFor(string invocationId)
        {
            var directory = inner.DirectoryFor(invocationId);
            Directories.Add(directory);
            return directory;
        }
        public void ReleaseUnretainedSource(string sourceSha256) => inner.ReleaseUnretainedSource(sourceSha256);
        public void DiscardRunMarker(string directory) => inner.DiscardRunMarker(directory);
        public void RecordSharedSourceOwner(string key) => inner.RecordSharedSourceOwner(key);
    }

    // Changes a file after the assessor has loaded its kept rows and before the parser reads anything.
    private sealed class ChangingInvoker(IPanGlossInvoker inner, Action change) : IPanGlossInvoker
    {
        public string? ExecutableSha256 => inner.ExecutableSha256;
        public string? ExecutablePath => inner.ExecutablePath;
        public string? ReadExecutableVersion() => inner.ReadExecutableVersion();

        public Task<PanGlossOutcome> RunAsync(PanGlossRequest request, string label,
            CancellationToken cancellationToken, TimeSpan? wallClockCap = null)
        {
            change();
            return inner.RunAsync(request, label, cancellationToken, wallClockCap);
        }
    }

    private sealed class RecordingBatchWordsInvoker(IPanGlossInvoker inner) : IPanGlossInvoker
    {
        public List<(string Label, string[] Words, string? KeepStoppedRowsIn)> Batches { get; } = [];
        public string? ExecutableSha256 => inner.ExecutableSha256;
        public string? ExecutablePath => inner.ExecutablePath;
        public string? ReadExecutableVersion() => inner.ReadExecutableVersion();

        public Task<PanGlossOutcome> RunAsync(PanGlossRequest request, string label,
            CancellationToken cancellationToken, TimeSpan? wallClockCap = null)
        {
            if (request is PanGlossRequest.Batch batch)
                Batches.Add((label, batch.Words.ToArray(), batch.KeepStoppedRowsIn));
            return inner.RunAsync(request, label, cancellationToken, wallClockCap);
        }
    }

    private void SeedResumeRow(string storePath, string parserPath, string grammarPath,
        ParserWorkLimit workLimit, IReadOnlyList<(string Word, string Status, int ElapsedMs, bool Capped, bool TimedOut)> rows,
        string? grammarWarnings = null, bool warningsKnown = true, string? executableVersion = "fake-version")
    {
        var runDir = Directory.CreateTempSubdirectory("resume-seed-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(runDir, "out.tsv"), string.Concat(rows.Select((row, i) =>
                $"{i}\t{row.Word}\t{row.ElapsedMs}\t{row.Status}\t-\n")));
            File.WriteAllText(Path.Combine(runDir, "analyses.jsonl"), string.Concat(rows.Select((row, i) =>
                System.Text.Json.JsonSerializer.Serialize(new
                {
                    schema = "pangloss.parse-analysis",
                    schemaVersion = 1,
                    index = i,
                    word = row.Word,
                    elapsedMs = row.ElapsedMs,
                    capped = row.Capped,
                    timedOut = row.TimedOut,
                    invalidShape = false,
                    analyses = Array.Empty<object>(),
                    unavailable = Array.Empty<string>(),
                }) + "\n")));
            var probe = new PanGlossRequest.Batch(grammarPath, rows.Select(r => r.Word).ToArray(), null, workLimit);
            var key = ParseResumeStore.Key(
                BatchInvocationEvidence.DigestSource(grammarPath),
                BatchInvocationEvidence.DigestFile(parserPath),
                probe);
            ParseResumeStore.Keep(MotifDataPaths.ParseResume(storePath), key, runDir, rows.Select(r => r.Word).ToArray(),
                executableVersion: executableVersion, executablePath: MachineScope.FullPath(parserPath),
                grammarWarnings: grammarWarnings, warningsKnown: warningsKnown);
        }
        finally
        {
            Directory.Delete(runDir, recursive: true);
        }
    }

    [Fact]
    public async Task CheckpointedRowsSurviveHardCrashWithoutStopHandlerAndResumeOnlyRemainingWords()
    {
        var storePath = Path.Combine(_root, "crash-resume.motif.db");
        var paths = new AssessmentRunStore(WorkspaceOwnership.Bootstrap(Path.Combine(_root, "worker-crash-resume")), storePath);
        var parser = FakeParser.CopyRecordingInvocations(Path.Combine(_root, "crash-resume-parser"));
        FakeParser.BehaveBesideExecutable(parser, new
        {
            words = new object[]
            {
                new { word = "alpha", outcome = "no-analysis", elapsedMs = 4 },
                new { word = "beta", outcome = "no-analysis", elapsedMs = 9 },
                new { word = "gamma", outcome = "no-analysis", elapsedMs = 6 },
            },
        });
        var grammarPath = Path.Combine(_candidate, "project.fwdata");
        var workLimit = new ParserWorkLimit(500);
        var resumeFolder = MotifDataPaths.ParseResume(storePath);
        var probe = new PanGlossRequest.Batch(grammarPath, ["alpha", "beta", "gamma"], null, workLimit);
        var key = ParseResumeStore.Key(
            BatchInvocationEvidence.DigestSource(grammarPath),
            BatchInvocationEvidence.DigestFile(parser),
            probe);

        // Simulate a crashed live run with "alpha", "gamma", and a truncated "beta" line.
        var crashedRunDir = Path.Combine(_root, "crashed-run");
        Directory.CreateDirectory(crashedRunDir);
        File.WriteAllText(Path.Combine(crashedRunDir, "out.tsv"),
            "0\talpha\t4\tok\t-\n1\tbeta\t9\tok\t-\n2\tgamma\t6\tok\t-\n");
        var betaJson = System.Text.Json.JsonSerializer.Serialize(new
        {
            schema = "pangloss.parse-analysis",
            schemaVersion = 1,
            index = 1,
            word = "beta",
            elapsedMs = 9,
            capped = false,
            timedOut = false,
            invalidShape = false,
            analyses = Array.Empty<object>(),
            unavailable = Array.Empty<string>(),
        });
        File.WriteAllText(Path.Combine(crashedRunDir, "analyses.jsonl"),
            System.Text.Json.JsonSerializer.Serialize(new
            {
                schema = "pangloss.parse-analysis",
                schemaVersion = 1,
                index = 0,
                word = "alpha",
                elapsedMs = 4,
                capped = false,
                timedOut = false,
                invalidShape = false,
                analyses = Array.Empty<object>(),
                unavailable = Array.Empty<string>(),
            }) + "\n" +
            System.Text.Json.JsonSerializer.Serialize(new
            {
                schema = "pangloss.parse-analysis",
                schemaVersion = 1,
                index = 2,
                word = "gamma",
                elapsedMs = 6,
                capped = false,
                timedOut = false,
                invalidShape = false,
                analyses = Array.Empty<object>(),
                unavailable = Array.Empty<string>(),
            }) + "\n" +
            betaJson[..24]);
        var checkpointer = new BatchResumeCheckpointer(
            TimeProvider.System, resumeFolder, key, crashedRunDir, ["alpha", "beta", "gamma"],
            executableVersion: "fake-version", executablePath: MachineScope.FullPath(parser),
            minNewRows: 1, interval: TimeSpan.FromSeconds(30));
        Assert.True(checkpointer.Check());

        using var inner = RealFakeInvoker(parser);
        var invoker = new RecordingBatchWordsInvoker(inner);
        var assessor = new PanGlossAssessor(paths, invoker);
        var produced = await assessor.ProduceAsync(
            new AssessmentScope.Words(["alpha", "beta", "gamma"], [AssessmentKind.Coverage], TimeSpan.FromMilliseconds(700), workLimit),
            _candidate, CancellationToken.None);

        var batchCall = Assert.Single(invoker.Batches);
        Assert.Equal(["beta"], batchCall.Words);
        var evidence = Assert.IsType<BatchInvocationEvidence>(produced[0].Invocation);
        Assert.Equal(2, evidence.ResumedWords);
        var raw = Assert.IsType<AssessmentRaw.Batch>(produced[0].Raw);
        Assert.Equal(["alpha", "beta", "gamma"], raw.Analysis.Words.Select(w => w.Word));
        Assert.Equal([4, 9, 6], raw.Analysis.Words.Select(w => w.ElapsedMs));

        // Normal Assessment commit removes the consumed checkpoint file.
        ParseResumeStore.RemoveConsumed(produced[0].ParseResumeDirectory!, produced[0].ParseResumeKey!, produced[0].ParseResumeWords!);
        Assert.False(File.Exists(ParseResumeStore.PathFor(resumeFolder, key)));
        Assert.False(Directory.Exists(resumeFolder));
    }

    [Fact]
    public async Task PartialResumeParsesOnlyRemainingWordsAndPreservesOrder()
    {
        var storePath = Path.Combine(_root, "partial-resume.motif.db");
        var paths = new AssessmentRunStore(WorkspaceOwnership.Bootstrap(Path.Combine(_root, "worker-partial-resume")), storePath);
        var parser = FakeParser.CopyRecordingInvocations(Path.Combine(_root, "partial-resume-parser"));
        FakeParser.BehaveBesideExecutable(parser, new
        {
            words = new object[]
            {
                new { word = "alpha", outcome = "no-analysis", elapsedMs = 4 },
                new { word = "beta", outcome = "no-analysis", elapsedMs = 9 },
                new { word = "gamma", outcome = "no-analysis", elapsedMs = 6 },
            },
        });
        var grammarPath = Path.Combine(_candidate, "project.fwdata");
        var workLimit = new ParserWorkLimit(500);
        SeedResumeRow(storePath, parser, grammarPath, workLimit, [("alpha", "ok", 4, false, false), ("gamma", "ok", 6, false, false)]);

        using var inner = RealFakeInvoker(parser);
        var invoker = new RecordingBatchWordsInvoker(inner);
        var assessor = new PanGlossAssessor(paths, invoker);

        var produced = await assessor.ProduceAsync(
            new AssessmentScope.Words(["alpha", "beta", "gamma"], [AssessmentKind.Coverage], TimeSpan.FromMilliseconds(700), workLimit),
            _candidate, CancellationToken.None);

        var batchCall = Assert.Single(invoker.Batches);
        Assert.Equal(["beta"], batchCall.Words);
        var evidence = Assert.IsType<BatchInvocationEvidence>(produced[0].Invocation);
        Assert.Equal(2, evidence.ResumedWords);
        var raw = Assert.IsType<AssessmentRaw.Batch>(produced[0].Raw);
        Assert.Equal(["alpha", "beta", "gamma"], raw.Analysis.Words.Select(w => w.Word));
        Assert.Equal([0, 1, 2], raw.Analysis.Words.Select(w => w.Index));
        Assert.Equal([4, 9, 6], raw.Analysis.Words.Select(w => w.ElapsedMs));
        Assert.Equal(["alpha", "beta", "gamma"], BatchTsvParser.ReadFile(evidence.TsvPath!).Select(r => r.Word));
        Assert.Equal(["alpha", "beta", "gamma"], ParseMorphEvidence.ReadFile(evidence.AnalysesPath!, ["alpha", "beta", "gamma"]).Select(r => r.Word));
    }

    [Fact]
    public async Task FullResumeAssemblesAssessmentWithoutStartingPanGloss()
    {
        var storePath = Path.Combine(_root, "full-resume.motif.db");
        var paths = new AssessmentRunStore(WorkspaceOwnership.Bootstrap(Path.Combine(_root, "worker-full-resume")), storePath);
        var parser = FakeParser.CopyRecordingInvocations(Path.Combine(_root, "full-resume-parser"));
        var grammarPath = Path.Combine(_candidate, "project.fwdata");
        var workLimit = new ParserWorkLimit(500);
        SeedResumeRow(storePath, parser, grammarPath, workLimit, [("alpha", "ok", 4, false, false), ("beta", "ok", 8, false, false)]);

        using var inner = RealFakeInvoker(parser);
        var invoker = new RecordingBatchWordsInvoker(inner);
        var assessor = new PanGlossAssessor(paths, invoker);

        var produced = await assessor.ProduceAsync(
            new AssessmentScope.Words(["alpha", "beta"], [AssessmentKind.Coverage], TimeSpan.FromMilliseconds(900), workLimit),
            _candidate, CancellationToken.None);

        Assert.Empty(invoker.Batches);
        using var lease = produced[0].ArtifactLease;
        Assert.NotNull(lease);
        var evidence = Assert.IsType<BatchInvocationEvidence>(produced[0].Invocation);
        Assert.Equal(2, evidence.ResumedWords);
        Assert.Equal(900, evidence.PerWordTimeoutMs);
        Assert.False(string.IsNullOrEmpty(evidence.ExecutableVersion));
        Assert.NotEqual("unavailable", evidence.ExecutableVersion);
        Assert.Equal(MachineScope.FullPath(parser), evidence.ExecutablePath);
        Assert.Equal(GrammarExportFormats.ForPath(evidence.SourcePath!), evidence.GrammarExportFormat);
        var raw = Assert.IsType<AssessmentRaw.Batch>(produced[0].Raw);
        Assert.Equal(["alpha", "beta"], raw.Analysis.Words.Select(w => w.Word));
        Assert.Equal([4, 8], raw.Analysis.Words.Select(w => w.ElapsedMs));
    }

    [Fact]
    public async Task FullResumeRestoresGrammarWarningsAndMarksUnavailable()
    {
        const string Warning = "warning: rule r1 cannot be loaded as an affix rule";
        var storePath = Path.Combine(_root, "warn-resume.motif.db");
        var paths = new AssessmentRunStore(WorkspaceOwnership.Bootstrap(Path.Combine(_root, "worker-warn-resume")), storePath);
        var parser = FakeParser.CopyRecordingInvocations(Path.Combine(_root, "warn-resume-parser"));
        var grammarPath = Path.Combine(_candidate, "project.fwdata");
        var workLimit = new ParserWorkLimit(500);
        SeedResumeRow(storePath, parser, grammarPath, workLimit, [("alpha", "ok", 4, false, false)],
            grammarWarnings: Warning, warningsKnown: true);

        using var inner = RealFakeInvoker(parser);
        var invoker = new RecordingBatchWordsInvoker(inner);
        var assessor = new PanGlossAssessor(paths, invoker);

        var produced = await assessor.ProduceAsync(
            new AssessmentScope.Words(["alpha"], [AssessmentKind.Coverage], TimeSpan.FromMilliseconds(900), workLimit),
            _candidate, CancellationToken.None);

        Assert.Empty(invoker.Batches);
        using var lease = produced[0].ArtifactLease;
        var evidence = Assert.IsType<BatchInvocationEvidence>(produced[0].Invocation);
        Assert.Equal(Warning, evidence.GrammarWarnings);
        Assert.Equal(Warning, File.ReadAllText(evidence.StandardErrorPath!));
        Assert.Equal(BatchInvocationEvidence.DigestText(Warning, includePreamble: false), evidence.StandardErrorSha256);
        var raw = Assert.IsType<AssessmentRaw.Batch>(produced[0].Raw);
        Assert.Contains(Warning, raw.Analysis.Words[0].Morphology!.Unavailable);
    }

    [Fact]
    public async Task FullResumeWithUnavailableVersionFallsBackToRunningPanGloss()
    {
        var storePath = Path.Combine(_root, "unavailable-version-resume.motif.db");
        var paths = new AssessmentRunStore(WorkspaceOwnership.Bootstrap(Path.Combine(_root, "worker-unavailable-version-resume")), storePath);
        var parser = FakeParser.CopyRecordingInvocations(Path.Combine(_root, "unavailable-version-resume-parser"));
        FakeParser.BehaveBesideExecutable(parser, new
        {
            words = new object[] { new { word = "alpha", outcome = "no-analysis", elapsedMs = 7 } },
        });
        var grammarPath = Path.Combine(_candidate, "project.fwdata");
        var workLimit = new ParserWorkLimit(500);
        SeedResumeRow(storePath, parser, grammarPath, workLimit, [("alpha", "ok", 4, false, false)],
            warningsKnown: true, executableVersion: "1.2.3");

        using var inner = RealFakeInvoker(parser);
        var invoker = new UnavailableVersionInvoker(inner);
        var assessor = new PanGlossAssessor(paths, invoker);

        var produced = await assessor.ProduceAsync(
            new AssessmentScope.Words(["alpha"], [AssessmentKind.Coverage], TimeSpan.FromMilliseconds(900), workLimit),
            _candidate, CancellationToken.None);

        Assert.Equal(["alpha"], Assert.Single(invoker.Batches).Words);
        Assert.Equal(0, Assert.IsType<BatchInvocationEvidence>(produced[0].Invocation).ResumedWords);
        Assert.Equal(7, Assert.IsType<AssessmentRaw.Batch>(produced[0].Raw).Analysis.Words[0].ElapsedMs);

        // Also reject when ReadExecutableVersion() returns null and saved metadata says "unavailable".
        SeedResumeRow(storePath, parser, grammarPath, workLimit, [("alpha", "ok", 4, false, false)],
            warningsKnown: true, executableVersion: "unavailable");
        var nullVersionInvoker = new UnavailableVersionInvoker(inner, reportedVersion: null);
        var secondAssessor = new PanGlossAssessor(paths, nullVersionInvoker);

        var second = await secondAssessor.ProduceAsync(
            new AssessmentScope.Words(["alpha"], [AssessmentKind.Coverage], TimeSpan.FromMilliseconds(900), workLimit),
            _candidate, CancellationToken.None);

        Assert.Equal(["alpha"], Assert.Single(nullVersionInvoker.Batches).Words);
        Assert.Equal(0, Assert.IsType<BatchInvocationEvidence>(second[0].Invocation).ResumedWords);
    }

    private sealed class UnavailableVersionInvoker(IPanGlossInvoker inner, string? reportedVersion = "unavailable") : IPanGlossInvoker
    {
        public List<(string Label, string[] Words)> Batches { get; } = [];
        public string? ExecutableSha256 => inner.ExecutableSha256;
        public string? ExecutablePath => inner.ExecutablePath;
        public string? ReadExecutableVersion() => reportedVersion;

        public Task<PanGlossOutcome> RunAsync(PanGlossRequest request, string label,
            CancellationToken cancellationToken, TimeSpan? wallClockCap = null)
        {
            if (request is PanGlossRequest.Batch batch)
                Batches.Add((label, batch.Words.ToArray()));
            return inner.RunAsync(request, label, cancellationToken, wallClockCap);
        }
    }

    [Fact]
    public async Task FullResumeWithUnknownWarningsFallsBackToRunningPanGloss()
    {
        var storePath = Path.Combine(_root, "unknown-warn-resume.motif.db");
        var paths = new AssessmentRunStore(WorkspaceOwnership.Bootstrap(Path.Combine(_root, "worker-unknown-warn-resume")), storePath);
        var parser = FakeParser.CopyRecordingInvocations(Path.Combine(_root, "unknown-warn-resume-parser"));
        FakeParser.BehaveBesideExecutable(parser, new
        {
            words = new object[] { new { word = "alpha", outcome = "no-analysis", elapsedMs = 7 } },
        });
        var grammarPath = Path.Combine(_candidate, "project.fwdata");
        var workLimit = new ParserWorkLimit(500);
        SeedResumeRow(storePath, parser, grammarPath, workLimit, [("alpha", "ok", 4, false, false)],
            warningsKnown: false);

        using var inner = RealFakeInvoker(parser);
        var invoker = new RecordingBatchWordsInvoker(inner);
        var assessor = new PanGlossAssessor(paths, invoker);

        var produced = await assessor.ProduceAsync(
            new AssessmentScope.Words(["alpha"], [AssessmentKind.Coverage], TimeSpan.FromMilliseconds(900), workLimit),
            _candidate, CancellationToken.None);

        Assert.Equal(["alpha"], Assert.Single(invoker.Batches).Words);
        Assert.Equal(0, Assert.IsType<BatchInvocationEvidence>(produced[0].Invocation).ResumedWords);
        Assert.Equal(7, Assert.IsType<AssessmentRaw.Batch>(produced[0].Raw).Analysis.Words[0].ElapsedMs);
    }

    [Fact]
    public async Task DifferentGrammarParserOrWorkLimitDoesNotReuseResumeFile()
    {
        var storePath = Path.Combine(_root, "neg-resume.motif.db");
        var paths = new AssessmentRunStore(WorkspaceOwnership.Bootstrap(Path.Combine(_root, "worker-neg-resume")), storePath);
        var parser = FakeParser.CopyRecordingInvocations(Path.Combine(_root, "neg-resume-parser"));
        FakeParser.BehaveBesideExecutable(parser, new
        {
            words = new object[]
            {
                new { word = "alpha", outcome = "no-analysis", elapsedMs = 3 },
                new { word = "beta", outcome = "no-analysis", elapsedMs = 3 },
            },
        });
        var grammarPath = Path.Combine(_candidate, "project.fwdata");
        var workLimit = new ParserWorkLimit(500);

        // 1. Wrong work limit does NOT reuse
        SeedResumeRow(storePath, parser, grammarPath, new ParserWorkLimit(999), [("alpha", "ok", 4, false, false)]);
        using (var inner = RealFakeInvoker(parser))
        {
            var invoker = new RecordingBatchWordsInvoker(inner);
            var assessor = new PanGlossAssessor(paths, invoker);
            var produced = await assessor.ProduceAsync(
                new AssessmentScope.Words(["alpha", "beta"], [AssessmentKind.Coverage], TimeSpan.FromMilliseconds(700), workLimit),
                _candidate, CancellationToken.None);
            Assert.Equal(["alpha", "beta"], Assert.Single(invoker.Batches).Words);
            Assert.Equal(0, Assert.IsType<BatchInvocationEvidence>(produced[0].Invocation).ResumedWords);
        }

        // 2. Wrong grammar bytes does NOT reuse
        var otherGrammarDir = Path.Combine(_root, "other-candidate");
        Directory.CreateDirectory(otherGrammarDir);
        var otherGrammar = Path.Combine(otherGrammarDir, "project.fwdata");
        File.WriteAllText(otherGrammar, "different grammar bytes");
        SeedResumeRow(storePath, parser, otherGrammar, workLimit, [("alpha", "ok", 4, false, false)]);
        using (var inner = RealFakeInvoker(parser))
        {
            var invoker = new RecordingBatchWordsInvoker(inner);
            var assessor = new PanGlossAssessor(paths, invoker);
            var produced = await assessor.ProduceAsync(
                new AssessmentScope.Words(["alpha", "beta"], [AssessmentKind.Coverage], TimeSpan.FromMilliseconds(700), workLimit),
                _candidate, CancellationToken.None);
            Assert.Equal(["alpha", "beta"], Assert.Single(invoker.Batches).Words);
            Assert.Equal(0, Assert.IsType<BatchInvocationEvidence>(produced[0].Invocation).ResumedWords);
        }

        // 3. Wrong parser executable bytes does NOT reuse (append a harmless comment/byte to a copy)
        var alteredParserDir = Path.Combine(_root, "altered-parser-dir");
        Directory.CreateDirectory(alteredParserDir);
        var alteredParser = Path.Combine(alteredParserDir, "fake.bin");
        File.Copy(parser, alteredParser);
        using (var stream = new FileStream(alteredParser, FileMode.Append, FileAccess.Write))
            stream.WriteByte(0);
        SeedResumeRow(storePath, alteredParser, grammarPath, workLimit, [("alpha", "ok", 4, false, false)]);
        using (var inner = RealFakeInvoker(parser))
        {
            var invoker = new RecordingBatchWordsInvoker(inner);
            var assessor = new PanGlossAssessor(paths, invoker);
            var produced = await assessor.ProduceAsync(
                new AssessmentScope.Words(["alpha", "beta"], [AssessmentKind.Coverage], TimeSpan.FromMilliseconds(700), workLimit),
                _candidate, CancellationToken.None);
            Assert.Equal(["alpha", "beta"], Assert.Single(invoker.Batches).Words);
            Assert.Equal(0, Assert.IsType<BatchInvocationEvidence>(produced[0].Invocation).ResumedWords);
        }
    }

    [Fact]
    public async Task CorruptResumeFileFallsBackToParsingAllWords()
    {
        var storePath = Path.Combine(_root, "corrupt-resume.motif.db");
        var paths = new AssessmentRunStore(WorkspaceOwnership.Bootstrap(Path.Combine(_root, "worker-corrupt-resume")), storePath);
        var parser = FakeParser.CopyRecordingInvocations(Path.Combine(_root, "corrupt-resume-parser"));
        FakeParser.BehaveBesideExecutable(parser, new
        {
            words = new object[]
            {
                new { word = "alpha", outcome = "no-analysis", elapsedMs = 3 },
                new { word = "beta", outcome = "no-analysis", elapsedMs = 3 },
            },
        });
        var grammarPath = Path.Combine(_candidate, "project.fwdata");
        var workLimit = new ParserWorkLimit(500);
        var folder = MotifDataPaths.ParseResume(storePath);
        Directory.CreateDirectory(folder);
        var key = ParseResumeStore.Key(
            BatchInvocationEvidence.DigestSource(grammarPath),
            BatchInvocationEvidence.DigestFile(parser),
            new PanGlossRequest.Batch(grammarPath, ["alpha", "beta"], null, workLimit));
        File.WriteAllBytes(ParseResumeStore.PathFor(folder, key), [0x01, 0x02, 0x03]);

        using var inner = RealFakeInvoker(parser);
        var invoker = new RecordingBatchWordsInvoker(inner);
        var assessor = new PanGlossAssessor(paths, invoker);
        var produced = await assessor.ProduceAsync(
            new AssessmentScope.Words(["alpha", "beta"], [AssessmentKind.Coverage], TimeSpan.FromMilliseconds(700), workLimit),
            _candidate, CancellationToken.None);

        Assert.Equal(["alpha", "beta"], Assert.Single(invoker.Batches).Words);
        Assert.Equal(0, Assert.IsType<BatchInvocationEvidence>(produced[0].Invocation).ResumedWords);
    }

    [Fact]
    public async Task ATimeStoppedWordIsParsedAgainWhileFinishedAndWorkStoppedWordsAreReused()
    {
        var storePath = Path.Combine(_root, "retry-resume.motif.db");
        var paths = new AssessmentRunStore(WorkspaceOwnership.Bootstrap(Path.Combine(_root, "worker-retry-resume")), storePath);
        var parser = FakeParser.CopyRecordingInvocations(Path.Combine(_root, "retry-resume-parser"));
        FakeParser.BehaveBesideExecutable(parser, new
        {
            words = new object[] { new { word = "slow", outcome = "no-analysis", elapsedMs = 900 } },
        });
        var grammarPath = Path.Combine(_candidate, "project.fwdata");
        var workLimit = new ParserWorkLimit(500);
        SeedResumeRow(storePath, parser, grammarPath, workLimit,
            [("slow", "TIMEOUT", 700, false, true), ("capped", "CAP", 5, true, false), ("fast", "ok", 3, false, false)]);

        using var inner = RealFakeInvoker(parser);
        var invoker = new RecordingBatchWordsInvoker(inner);
        var assessor = new PanGlossAssessor(paths, invoker);

        // The seeded rows were kept with no per-word time limit; this run has one.
        var produced = await assessor.ProduceAsync(
            new AssessmentScope.Words(["slow", "capped", "fast"], [AssessmentKind.Coverage], TimeSpan.FromMilliseconds(1200), workLimit),
            _candidate, CancellationToken.None);

        Assert.Equal(["slow"], Assert.Single(invoker.Batches).Words);
        var raw = Assert.IsType<AssessmentRaw.Batch>(produced[0].Raw);
        Assert.Equal([WordOutcome.NoAnalysis, WordOutcome.Capped, WordOutcome.NoAnalysis],
            raw.Analysis.Words.Select(word => word.Outcome));
    }

    [Fact]
    public async Task CompletedBatchKeepsAllRowsUntilCommitAndAttemptTwoSkipsPanGloss()
    {
        const string Warning = "warning: test-rule cannot be loaded as an affix rule";
        var storePath = Path.Combine(_root, "completed-keep.motif.db");
        var paths = new AssessmentRunStore(WorkspaceOwnership.Bootstrap(Path.Combine(_root, "worker-completed-keep")), storePath);
        var parser = FakeParser.CopyRecordingInvocations(Path.Combine(_root, "completed-keep-parser"));
        FakeParser.BehaveBesideExecutable(parser, new
        {
            firstPassStandardError = Warning + "\n",
            words = new object[]
            {
                new { word = "alpha", outcome = "no-analysis", elapsedMs = 4 },
                new { word = "beta", outcome = "no-analysis", elapsedMs = 9 },
                new { word = "gamma", outcome = "no-analysis", elapsedMs = 6 },
            },
        });
        var workLimit = new ParserWorkLimit(500);
        using var inner = RealFakeInvoker(parser);
        var invoker = new RecordingBatchWordsInvoker(inner);
        var assessor = new PanGlossAssessor(paths, invoker, retainArtifacts: false);
        var scope = new AssessmentScope.Words(["alpha", "beta", "gamma"], [AssessmentKind.Coverage],
            TimeSpan.FromMilliseconds(700), workLimit);

        // Attempt 1 parses all 3 words (< DefaultMinNewRows) and simulates dying before commit (no RemoveConsumed).
        var first = await assessor.ProduceAsync(scope, _candidate, CancellationToken.None);
        Assert.Equal(["alpha", "beta", "gamma"], Assert.Single(invoker.Batches).Words);
        Assert.NotNull(first[0].ParseResumeDirectory);
        Assert.NotNull(first[0].ParseResumeKey);
        var resumeFolder = first[0].ParseResumeDirectory!;
        var resumeKey = first[0].ParseResumeKey!;
        var resumePath = ParseResumeStore.PathFor(resumeFolder, resumeKey);
        Assert.True(File.Exists(resumePath));
        var saved = ParseResumeStore.TryLoad(resumeFolder, resumeKey, ["alpha", "beta", "gamma"]);
        Assert.True(saved.WarningsKnown);
        Assert.Equal(Warning, saved.GrammarWarnings);
        Assert.False(string.IsNullOrEmpty(saved.ExecutableVersion));
        Assert.NotEqual("unavailable", saved.ExecutableVersion);
        Assert.Equal(MachineScope.FullPath(parser), saved.ExecutablePath);
        Assert.Equal(["alpha", "beta", "gamma"], saved.Rows.Keys.Order());

        // Attempt 2 hits full resume with 0 fresh PanGloss batch invocations and restores the warning.
        invoker.Batches.Clear();
        var second = await assessor.ProduceAsync(scope, _candidate, CancellationToken.None);
        Assert.Empty(invoker.Batches);
        var evidence = Assert.IsType<BatchInvocationEvidence>(second[0].Invocation);
        Assert.Equal(3, evidence.ResumedWords);
        Assert.Equal(Warning, evidence.GrammarWarnings);
        var raw = Assert.IsType<AssessmentRaw.Batch>(second[0].Raw);
        Assert.Equal(["alpha", "beta", "gamma"], raw.Analysis.Words.Select(w => w.Word));
        Assert.Equal([4, 9, 6], raw.Analysis.Words.Select(w => w.ElapsedMs));

        // Normal Assessment commit removes the resume file and empty folder.
        ParseResumeStore.RemoveConsumed(second[0].ParseResumeDirectory!, second[0].ParseResumeKey!, second[0].ParseResumeWords!);
        Assert.False(File.Exists(resumePath));
        Assert.False(Directory.Exists(resumeFolder));
    }

    [Fact]
    public async Task FullResumeWithRetainArtifactsFalseLeavesNoRunDirectory()
    {
        var workerRoot = Path.Combine(_root, "worker-discarded-resume");
        var storePath = Path.Combine(_root, "discarded-resume.motif.db");
        var paths = new AssessmentRunStore(WorkspaceOwnership.Bootstrap(workerRoot), storePath);
        var parser = FakeParser.CopyRecordingInvocations(Path.Combine(_root, "discarded-resume-parser"));
        var grammarPath = Path.Combine(_candidate, "project.fwdata");
        var workLimit = new ParserWorkLimit(500);
        SeedResumeRow(storePath, parser, grammarPath, workLimit, [("alpha", "ok", 4, false, false)]);

        using var inner = RealFakeInvoker(parser);
        var invoker = new RecordingBatchWordsInvoker(inner);
        var assessor = new PanGlossAssessor(paths, invoker, retainArtifacts: false);

        var produced = await assessor.ProduceAsync(
            new AssessmentScope.Words(["alpha"], [AssessmentKind.Coverage], TimeSpan.FromMilliseconds(700), workLimit),
            _candidate, CancellationToken.None);

        Assert.Empty(invoker.Batches);
        var evidence = Assert.IsType<BatchInvocationEvidence>(produced[0].Invocation);
        Assert.Equal(1, evidence.ResumedWords);
        Assert.Null(evidence.TsvPath);
        Assert.Null(evidence.AnalysesPath);
        var runsDir = Path.Combine(workerRoot, MotifDataPaths.AssessmentRunsFolder);
        Assert.False(Directory.Exists(runsDir) && Directory.EnumerateFileSystemEntries(runsDir).Any());
    }

    private sealed class FixedDirectory(string directory) : IAssessorCachePathResolver
    {
        public string DirectoryFor(string invocationId) => directory;
    }

    private static PanGlossInvoker RealFakeInvoker(string? executable = null) => new(executable ?? FakeParser.ExecutablePath,
        new MachinePanGlossQueue(["Local\\MotifAssessorTests-" + Guid.NewGuid().ToString("N")]));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (DirectoryNotFoundException) { }
        catch (IOException) { }
    }
}
