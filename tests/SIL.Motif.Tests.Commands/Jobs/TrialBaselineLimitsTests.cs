using SIL.Motif.Commands;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Worker.Assess;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Store;
using SIL.Motif.Host.Timing;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Jobs;

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class TrialBaselineLimitsTests : IClassFixture<TrialBaselineLimitsTests.WalkthroughTemplate>, IDisposable
{
    private const string ProductVersion = "1.0";
    private readonly WalkthroughTemplate _template;
    private readonly string _projectRoot;
    private readonly string _fwDataPath;
    private readonly string _managedRoot;
    private readonly string _parser;

    public sealed class WalkthroughTemplate(PristineProjectFixture pristine) : IDisposable
    {
        private readonly WalkthroughProject _project = new(pristine);
        public string SourceDir => Path.GetDirectoryName(_project.FwDataPath)!;
        public string FwDataFileName => Path.GetFileName(_project.FwDataPath);
        public SeededProject Seed => _project.Seed;
        public void Dispose() => _project.Dispose();
    }

    public TrialBaselineLimitsTests(WalkthroughTemplate template)
    {
        _template = template;
        _managedRoot = MachineScope.UniqueScratch("motif-baseline-limits-");
        _projectRoot = Path.Combine(_managedRoot, "project");
        PristineProjectFixture.CopyFieldWorksProjectFiles(template.SourceDir, _projectRoot);
        _fwDataPath = Path.Combine(_projectRoot, template.FwDataFileName);
        _parser = FakeParser.CopyRecordingInvocations(Path.Combine(_managedRoot, "parser"));
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_managedRoot)) Directory.Delete(_managedRoot, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Theory]
    [InlineData(false, 5000, null, 10_000)]
    [InlineData(true, 5000, 2500, 2500)]
    public void ParseRunLimitsResolvesEstimatedAndExplicitPolicies(bool explicitTime, int work, int? explicitMs, int expectedMs)
    {
        var policy = explicitTime
            ? SelectionLimitPolicy.Explicit(new ParserWorkLimit(work), explicitMs!.Value)
            : SelectionLimitPolicy.Estimated(new ParserWorkLimit(work));

        var resolved = ParseRunLimits.Resolve(policy, ParserWorkLimitEstimator.TypicalMachineRate);

        Assert.Equal(new ParserWorkLimit(work), resolved.PerWordParserWorkLimit);
        Assert.Equal(TimeSpan.FromMilliseconds(expectedMs), resolved.PerWordLimit);
    }

    [Fact]
    public void ParseRunLimitsKeepsUnboundedSelectionsUnbounded()
    {
        var resolved = ParseRunLimits.Resolve(SelectionLimitPolicy.Estimated(ParserWorkLimit.Unbounded), ParserWorkLimitEstimator.TypicalMachineRate);

        Assert.Equal(ParserWorkLimit.Unbounded, resolved.PerWordParserWorkLimit);
        Assert.Null(resolved.PerWordLimit);
    }

    [Fact]
    public void SelectionLimitPolicyFollowingProjectTreatsDefaultAsUnsetAndPreservesCustomLimits()
    {
        var customProjectLimit = new ParserWorkLimit(75_000);
        var defaultSaved = new SelectionParsingLimits(ParserWorkLimit.Default, SelectionTimeLimitMode.Explicit, 3000, AssessBudgetSeconds: 90);
        var explicitSaved = new SelectionParsingLimits(new ParserWorkLimit(5000), SelectionTimeLimitMode.Explicit, 2500);

        Assert.Equal(SelectionLimitPolicy.Estimated(customProjectLimit), SelectionLimitPolicy.FollowingProject(null, customProjectLimit));
        var followed = SelectionLimitPolicy.FollowingProject(defaultSaved, customProjectLimit);
        Assert.Equal(customProjectLimit, followed.PerWordParserWorkLimit);
        Assert.Equal(3000, followed.ExplicitPerWordLimitMs);
        Assert.Equal(90, followed.AssessBudgetSeconds);
        Assert.Equal(explicitSaved, SelectionLimitPolicy.FollowingProject(explicitSaved, customProjectLimit));
        Assert.Equal(SelectionTimeLimitMode.Estimated, SelectionLimitPolicy.WithWorkLimit(defaultSaved, ParserWorkLimit.Unbounded).TimeMode);
    }

    [Fact]
    public void SecondPassFallsBackToATimeNetForFiniteWorkAndDropsItForUnbounded()
    {
        var finite = ParseRunLimits.SecondPass(ParserWorkLimitEstimator.TypicalMachineRate, new ParserWorkLimit(long.MaxValue),
            ParserWorkLimit.Default, TimeSpan.FromMinutes(2));
        var unbounded = ParseRunLimits.SecondPass(ParserWorkLimitEstimator.TypicalMachineRate, ParserWorkLimit.Unbounded,
            ParserWorkLimit.Default, TimeSpan.FromMinutes(2));
        var derived = ParseRunLimits.SecondPass(ParserWorkLimitEstimator.TypicalMachineRate, null, new ParserWorkLimit(5000), TimeSpan.FromSeconds(1));

        Assert.NotNull(finite.PerWordLimit);
        Assert.True(unbounded.PerWordParserWorkLimit.IsUnbounded);
        Assert.Null(unbounded.PerWordLimit);
        Assert.Equal(new ParserWorkLimit(50_000), derived.PerWordParserWorkLimit);
    }

    [Fact]
    public void AutomaticBaselineAndTrialUseTheSavedSelectionLimitsForNamedWords()
    {
        SaveDefault(SelectionLimitPolicy.Explicit(new ParserWorkLimit(5000), 2500));

        var (before, trial) = RunPair(NewRequest());

        AssertLimits(before, trial, new ParserWorkLimit(5000), 2500);
    }

    [Fact]
    public void AssessingNamedWordsUsesTheSameSavedLimitsAsATrial()
    {
        SaveDefault(SelectionLimitPolicy.Explicit(new ParserWorkLimit(5000), 2500));
        var assess = TrialBaselines.Assess(_fwDataPath, [SeededProject.FirstForm],
            _managedRoot, _parser, CancellationToken.None);
        Assert.True(assess.Succeeded, assess.Refusal?.Message);
        var (_, trial) = RunPair(NewRequest());
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        var before = new AssessmentRepository(database).Get(assess.Value!.Measurements
            .First(item => item.Kind == "Coverage").AssessmentId);
        AssertLimits(before, trial, new ParserWorkLimit(5000), 2500);
    }

    [Fact]
    public void AutomaticBaselineAndTrialPreserveExplicitRequestLimitsOverTheSavedSelection()
    {
        SaveDefault(SelectionLimitPolicy.Explicit(new ParserWorkLimit(5000), 2500));
        var supplied = new TrialLimits(TimeSpan.FromMilliseconds(700), new ParserWorkLimit(123));

        var (before, trial) = RunPair(NewRequest() with { Limits = supplied });

        AssertLimits(before, trial, new ParserWorkLimit(123), 700);
        Assert.Equal(supplied, trial.Limits);
    }

    [Fact]
    public void AnExplicitFiniteCapWithoutATimeOverrideKeepsTheTrialTimeUnbounded()
    {
        SaveDefault(SelectionLimitPolicy.Explicit(new ParserWorkLimit(5000), 2500));
        var supplied = new TrialLimits(null, new ParserWorkLimit(123));

        var (before, trial) = RunPair(NewRequest() with { Limits = supplied });

        AssertLimits(before, trial, new ParserWorkLimit(123), null);
    }

    [Fact]
    public void AnExplicitUnboundedRequestOverridesTheFiniteSavedSelectionForBothSearches()
    {
        SaveDefault(SelectionLimitPolicy.Explicit(new ParserWorkLimit(5000), 2500));

        var (before, trial) = RunPair(NewRequest() with { Limits = new TrialLimits(null, ParserWorkLimit.Unbounded) });

        AssertLimits(before, trial, ParserWorkLimit.Unbounded, null);
    }

    [Fact]
    public void NamedWordsWithoutASavedSelectionUseTheSameConfiguredLimitsOnBothSides()
    {
        var (before, trial) = RunPair(NewRequest());

        AssertLimits(before, trial, ParserWorkLimit.Default, 80_000);
    }

    [Theory]
    [InlineData(BaselineMode.BestEffort)]
    [InlineData(BaselineMode.Required)]
    public async Task ATrialWaitsPastThePatienceForARunningParseThenRefusesBusyNamingJobsList(BaselineMode mode)
    {
        var request = NewRequest();
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        using var held = ProjectParseLease.TryAcquire(database)!;
        using var _hook1 = Contention.OverrideBudget(Contention.Budgets.ProjectParseQueued(TimeSpan.FromMilliseconds(300)));
        var lines = new List<string>();
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var clock = new SteppedClock(DateTimeOffset.UtcNow);
        using var lane = new SteppedLane(clock);
        using var installed = TimingLanes.Use(lane);
        var run = Task.Factory.StartNew(() => TrialWorkflow.Enqueue(request, _managedRoot, _parser, mode,
            CancellationToken.None, onProgress: line =>
            {
                lock (lines) lines.Add(line);
                if (line.Contains("waiting for it to finish")) waiting.TrySetResult();
            }), TaskCreationOptions.LongRunning);
        await Wait.Bound(waiting.Task, "Trial said it is waiting for the running parse");
        await Wait.Bound(clock.WaitForTimersAsync(1), "Trial armed the first parse-lease poll timer");
        for (var step = 1; step <= 5; step++)
        {
            lane.Advance(Contention.Budgets.ProjectParsePollInterval);
            await Wait.Bound(clock.WaitForTimersAsync(step + 1), $"Trial armed poll timer {step + 1}");
        }
        lane.Advance(Contention.Budgets.ProjectParsePollInterval);

        var result = await Wait.Bound(run, "Trial refused busy after the parse-lease patience expired");

        Assert.False(result.Succeeded);
        Assert.Equal(RefusalCodes.ParseAlreadyRunning, result.Refusal!.Code);
        Assert.Equal(FailureReason.Busy, result.Refusal.Reason);
        Assert.Contains("jobs list", result.Refusal.Message);
        lock (lines) Assert.Contains(lines, line => line.Contains("waiting for it to finish"));
    }

    [Fact]
    public async Task ATrialWaitsForARunningParseThenQueuesAndReportsWaitedMs()
    {
        var request = NewRequest();
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        using var held = ProjectParseLease.TryAcquire(database)!;
        var lines = new List<string>();
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var clock = new SteppedClock(DateTimeOffset.UtcNow);
        using var lane = new SteppedLane(clock);
        using var installed = TimingLanes.Use(lane);
        // A dedicated thread, so a saturated thread pool cannot delay the Trial past the moment the hold is released.
        var run = Task.Factory.StartNew(() => TrialWorkflow.Enqueue(request, _managedRoot, _parser, BaselineMode.Required,
            CancellationToken.None, onProgress: line =>
            {
                lock (lines) lines.Add(line);
                if (line.Contains("waiting for it to finish")) waiting.TrySetResult();
            }), TaskCreationOptions.LongRunning);
        // Release once it has said it is waiting, after stepping the clock past the measurable wait threshold.
        await Wait.Bound(waiting.Task, "Trial said it is waiting for the running parse");
        await Wait.Bound(clock.WaitForTimersAsync(1), "Trial armed the first parse-lease poll timer");
        for (var step = 1; step <= 8; step++)
        {
            lane.Advance(Contention.Budgets.ProjectParsePollInterval);
            await Wait.Bound(clock.WaitForTimersAsync(step + 1), $"Trial armed poll timer {step + 1}");
        }
        Assert.False(run.IsCompleted);
        held.Dispose();
        lane.Advance(Contention.Budgets.ProjectParsePollInterval);
        await Wait.UntilAsync(() =>
        {
            if (!run.IsCompleted) lane.Advance(TimeSpan.FromMilliseconds(10));
            return run.IsCompleted;
        }, "Trial finished enqueueing after the running parse released");

        var queued = await run;

        Assert.True(queued.Succeeded, queued.Refusal?.Message);
        Assert.Null(queued.Value!.BaselineWarning);
        Assert.True(queued.Value.Job.WaitedMs >= 300);
        lock (lines) Assert.Contains(lines, line => line.Contains("waiting for it to finish"));
    }

    [Fact]
    public void ACancelledTrialStopsWaitingForTheParseAtOnceAndRefusesAsCancelled()
    {
        var request = NewRequest();
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        using var held = ProjectParseLease.TryAcquire(database)!;
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        var clock = System.Diagnostics.Stopwatch.StartNew();

        var result = TrialWorkflow.Enqueue(request, _managedRoot, _parser, BaselineMode.Required, cancel.Token);

        Assert.False(result.Succeeded);
        Assert.Equal(FailureReason.Cancelled, result.Refusal!.Reason);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20));
    }

    [Fact]
    public void TheRunnerStartsOnlyAfterTheBeforeSideAssessmentsAreWritten()
    {
        var request = NewRequest("ordering");
        var parsedWhenStarted = new List<bool>();
        var queuedWhenStarted = new List<bool>();

        var queued = TrialWorkflow.Enqueue(request, _managedRoot, _parser, BaselineMode.BestEffort,
            CancellationToken.None, onAdmitted: () =>
            {
                parsedWhenStarted.Add(FakeParser.Invocations(_parser).Contains("batch"));
                using var database = ProjectMotifDatabase.Open(_fwDataPath);
                queuedWhenStarted.Add(new JobRepository(database).ListActive().Count > 0);
            });

        Assert.True(queued.Succeeded, queued.Refusal?.Message);
        Assert.Equal([true], parsedWhenStarted);
        Assert.Equal([true], queuedWhenStarted);
    }

    [Fact]
    public void ARefusedTrialNeverStartsTheRunner()
    {
        var started = false;
        var refused = TrialWorkflow.Enqueue(NewRequest("refused") with { ProposalId = "missing" }, _managedRoot, _parser,
            BaselineMode.BestEffort, CancellationToken.None, onAdmitted: () => started = true);

        Assert.False(refused.Succeeded);
        Assert.False(started);
    }

    [Fact]
    public void AFailedBeforeSideRefusesATrialWhoseGateNeedsItInsteadOfQueuingTheAfterSide()
    {
        var request = WithReview(NewRequest("lost"));

        var refused = TrialWorkflow.Enqueue(request, _ => throw new InvalidOperationException("SQLite Error 5: 'database is locked'."),
            BaselineMode.BestEffort, _parser);

        Assert.False(refused.Succeeded);
        Assert.Equal(RefusalCodes.TrialBaselineUnavailable, refused.Refusal!.Code);
        Assert.Contains("database is locked", refused.Refusal.Message);
        Assert.Contains("rerun", refused.Refusal.Message, StringComparison.OrdinalIgnoreCase);
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        Assert.Empty(new JobRepository(database).ListActive());
    }

    [Fact]
    public void ABeforeSideBlockedByAnotherWriterIsRetriedUntilTheLockIsReleased()
    {
        using var backoff = Contention.OverrideBackoff(Contention.Budgets.TrialBeforeAssessName,
            TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10));
        var attempts = 0;
        MotifDatabase? database = null;
        Microsoft.Data.Sqlite.SqliteConnection? holder = null;
        Microsoft.Data.Sqlite.SqliteTransaction? held = null;

        try
        {
            var result = TrialWorkflow.Enqueue(WithReview(NewRequest("busy-then-free")), _ =>
            {
                database ??= ProjectMotifDatabase.Open(_fwDataPath);
                if (++attempts == 1)
                {
                    holder = database.OpenConnection();
                    held = holder.BeginTransaction();
                }
                else
                {
                    held?.Rollback();
                    held?.Dispose();
                    held = null;
                    holder?.Dispose();
                    holder = null;
                }
                using var connection = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
                { DataSource = database.FullPath, Pooling = false, DefaultTimeout = 1 }.ToString());
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "BEGIN IMMEDIATE; ROLLBACK;";
                command.ExecuteNonQuery();
                return CommandOutcome<AssessCommandResponse>.Success(new AssessCommandResponse(null!, null!, ["before"], ""));
            }, BaselineMode.BestEffort, _parser);

            Assert.True(attempts > 1, "the busy attempt was not retried: " + result.Refusal?.Message + result.Value?.BaselineWarning);
            Assert.NotEqual(RefusalCodes.TrialBaselineUnavailable, result.Refusal?.Code);
        }
        finally
        {
            held?.Dispose();
            holder?.Dispose();
            database?.Dispose();
        }
    }

    [Fact]
    public void ARetriedBeforeSideParsesAgainBecauseTheFailedAttemptsFilesAreGone()
    {
        using var backoff = Contention.OverrideBackoff(Contention.Budgets.TrialBeforeAssessName,
            TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10));
        var candidate = Path.Combine(_managedRoot, "retried-candidate");
        Directory.CreateDirectory(candidate);
        File.WriteAllText(Path.Combine(candidate, "project.fwdata"), "fake grammar bytes");
        var parser = FakeParser.CopyRecordingInvocations(Path.Combine(_managedRoot, "retried-parser"));
        using var invoker = new PanGlossInvoker(parser,
            new MachinePanGlossQueue(["Local\\MotifRetriedBefore-" + Guid.NewGuid().ToString("N")]));
        var assessor = new PanGlossAssessor(new AssessmentRunStore(
                WorkspaceOwnership.Bootstrap(Path.Combine(_managedRoot, "retried-worker"))), invoker,
            BatchInvocationEvidence.DigestFile,
            (_, _) => LowercasePass.For(new SIL.LCModel.Core.WritingSystems.CoreWritingSystemDefinition("ceb")));
        var attempts = 0;
        BatchInvocationEvidence? kept = null;

        TrialWorkflow.Enqueue(WithReview(NewRequest("busy-after-parse")), _ =>
        {
            var produced = assessor.ProduceAsync(new AssessmentScope.Words(["balay"], [AssessmentKind.Coverage],
                TimeSpan.FromMilliseconds(700), 123), candidate, CancellationToken.None).GetAwaiter().GetResult();
            var lease = produced[0].ArtifactLease!;
            if (++attempts == 1)
            {
                // What a refused record does with the attempt's run files.
                lease.Dispose();
                throw new Microsoft.Data.Sqlite.SqliteException("database is locked", 5);
            }
            lease.Retain();
            kept = produced[0].Invocation;
            return CommandOutcome<AssessCommandResponse>.Success(new AssessCommandResponse(null!, null!, ["before"], ""));
        }, BaselineMode.BestEffort, _parser);

        Assert.Equal(2, attempts);
        Assert.Equal(2, FakeParser.Invocations(parser).Count(command => command == "batch"));
        Assert.True(File.Exists(kept!.TsvPath), "the retried attempt stands on files that are gone");
        Assert.True(File.Exists(kept.WordsPath));
    }

    [Fact]
    public void ABeforeSideThatStaysBusyRefusesAfterTheBoundedRetries()
    {
        using var backoff = Contention.OverrideBackoff(Contention.Budgets.TrialBeforeAssessName,
            TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10));
        var attempts = 0;

        var refused = TrialWorkflow.Enqueue(WithReview(NewRequest("always-busy")), _ =>
        {
            attempts++;
            throw new Microsoft.Data.Sqlite.SqliteException("database is locked", 5);
        }, BaselineMode.BestEffort, _parser);

        Assert.Equal(3, attempts);
        Assert.Equal(RefusalCodes.TrialBaselineUnavailable, refused.Refusal?.Code);
    }

    [Fact]
    public void CancellingDuringTheBusyBackoffEndsTheWaitAtOnce()
    {
        using var backoff = Contention.OverrideBackoff(Contention.Budgets.TrialBeforeAssessName, TimeSpan.FromSeconds(60));
        using var cancel = new CancellationTokenSource();
        var attempts = 0;
        var watch = System.Diagnostics.Stopwatch.StartNew();

        Assert.ThrowsAny<OperationCanceledException>(() => TrialWorkflow.Enqueue(WithReview(NewRequest("cancelled")), _ =>
        {
            if (++attempts == 1) cancel.CancelAfter(200);
            throw new Microsoft.Data.Sqlite.SqliteException("database is locked", 5);
        }, BaselineMode.BestEffort, _parser, cancellationToken: cancel.Token));

        Assert.Equal(1, attempts);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), "the backoff ignored the cancellation");
    }

    [Fact]
    public void ABeforeSideThatFailsForAnotherReasonIsNotRetried()
    {
        using var backoff = Contention.OverrideBackoff(Contention.Budgets.TrialBeforeAssessName,
            TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10));
        var attempts = 0;

        var refused = TrialWorkflow.Enqueue(WithReview(NewRequest("not-busy")), _ =>
        {
            attempts++;
            throw new Microsoft.Data.Sqlite.SqliteException("disk I/O error", 10);
        }, BaselineMode.BestEffort, _parser);

        Assert.Equal(1, attempts);
        Assert.Equal(RefusalCodes.TrialBaselineUnavailable, refused.Refusal?.Code);
    }

    [Fact]
    public void ARefusedBeforeSideAlsoRefusesATrialWhoseGateNeedsIt()
    {
        var refused = TrialWorkflow.Enqueue(WithReview(NewRequest("lost-refused")), _ => CommandOutcome<AssessCommandResponse>.Refused(
            new Refusal(RefusalCodes.AssessUnavailable, FailureReason.Refused, "no before")), BaselineMode.BestEffort, _parser);

        Assert.Equal(RefusalCodes.TrialBaselineUnavailable, refused.Refusal?.Code);
    }

    [Fact]
    public void AFailedBeforeSideStillQueuesATrialWhoseGateDoesNotNeedIt()
    {
        var queued = TrialWorkflow.Enqueue(NewRequest("unaffected"), _ => throw new InvalidOperationException("SQLite Error 5: 'database is locked'."),
            BaselineMode.BestEffort, _parser);

        Assert.True(queued.Succeeded, queued.Refusal?.Message);
        Assert.Contains("database is locked", queued.Value!.BaselineWarning);
    }

    [Fact]
    public void ACapturedReviewWithNoRequiredCasesDoesNotNeedTheBeforeSide()
    {
        var empty = NewRequest("no-cases") with
        {
            ReviewSnapshot = new SIL.Motif.Contract.Review.FrozenReviewInputs("project", "p", "scope", "manifest", null, [], [], []),
        };

        Assert.Null(TrialBaselines.BeforeSideRequired(empty, "database is locked"));
        Assert.Null(TrialBaselines.BeforeSideRequired(NewRequest("no-review"), "database is locked"));
        Assert.Equal(RefusalCodes.TrialBaselineUnavailable,
            TrialBaselines.BeforeSideRequired(WithReview(NewRequest("cases")), "database is locked")?.Code);
    }

    private static EnqueueTrialRequest WithReview(EnqueueTrialRequest request) => request with
    {
        ReviewInputs = new ReviewInputReference("digest"),
        ReviewSnapshot = new SIL.Motif.Contract.Review.FrozenReviewInputs("project", request.ProposalId, "scope", "manifest", null, [], [],
            [new SIL.Motif.Contract.Review.ReviewPlannedCase("case", "word", SeededProject.FirstForm, null, null, [], [])]),
    };

    private void CapFirstFormUntil(long? workCap) => FakeParser.BehaveBesideExecutable(_parser, new
    {
        words = new object[] { new { word = SeededProject.FirstForm, outcome = "capped", recoversAtWorkCap = workCap } },
    });

    private int BatchCount() => FakeParser.Invocations(_parser).Count(command => command == "batch");

    [Fact]
    public void ATrialFreezesTheSecondPassLimitAndTheBeforeSideMeasuresACappedWordUnderIt()
    {
        CapFirstFormUntil(50_000_000);

        var (before, trial) = RunPair(NewRequest());

        Assert.NotNull(trial.Limits!.SecondPass);
        Assert.Equal(new ParserWorkLimit(200_000_000), trial.Limits.SecondPass.PerWordParserWorkLimit);
        Assert.NotNull(trial.Limits.SecondPass.PerWordLimit);
        Assert.Equal(ParserWorkLimit.Default, before.Invocation!.PerWordParserWorkLimit);
        Assert.Equal(new ParserWorkLimit(200_000_000), before.Invocation.StoppedWordRetry!.SecondPassWorkLimit);
        Assert.False(Assert.Single(before.Words!).IsIncomplete);
    }

    [Fact]
    public void TheDefaultSecondPassLimitCoversTheLargestSmeFormThatNeeded33MillionAgainstTheTwentyMillionCap()
    {
        const long largestSmeForm = 33_300_000;
        CapFirstFormUntil(largestSmeForm);

        var (before, trial) = RunPair(NewRequest());

        Assert.Equal(20_000_000, ParserWorkLimit.Default.Work);
        Assert.True(largestSmeForm < trial.Limits!.SecondPass!.PerWordParserWorkLimit!.Work);
        Assert.False(Assert.Single(before.Words!).IsIncomplete);
    }

    [Fact]
    public void ACappedStoredBeforeIsNotReusedAndIsMeasuredAgainUnderTheRaisedLimit()
    {
        CapFirstFormUntil(50_000_000);
        var firstPassOnly = new TrialLimits(TimeSpan.FromMilliseconds(80_000), ParserWorkLimit.Default);
        var (cappedBefore, _) = RunPair(NewRequest() with { Limits = firstPassOnly });
        Assert.True(Assert.Single(cappedBefore.Words!).IsIncomplete);
        Assert.Null(cappedBefore.Invocation!.StoppedWordRetry);
        var batches = BatchCount();

        var (before, _) = RunPair(NewRequest("raised"));

        Assert.NotEqual(cappedBefore.AssessmentId, before.AssessmentId);
        Assert.True(BatchCount() > batches);
        Assert.False(Assert.Single(before.Words!).IsIncomplete);
        Assert.NotNull(before.Invocation!.StoppedWordRetry!.SecondPassWorkLimit);
    }

    [Fact]
    public void ABeforeThatTheSecondPassSettledIsReusedByTheNextTrialWithoutParsing()
    {
        CapFirstFormUntil(50_000_000);
        var (settled, _) = RunPair(NewRequest());
        var batches = BatchCount();

        var (again, _) = RunPair(NewRequest("again"));

        Assert.Equal(settled.AssessmentId, again.AssessmentId);
        Assert.Equal(batches, BatchCount());
    }

    [Fact]
    public void APlainAssessDoesNotReuseABeforeTheSecondPassSettled()
    {
        CapFirstFormUntil(50_000_000);
        var (settled, _) = RunPair(NewRequest());
        Assert.False(Assert.Single(settled.Words!).IsIncomplete);
        var batches = BatchCount();

        var assess = TrialBaselines.Assess(_fwDataPath, [SeededProject.FirstForm],
            _managedRoot, _parser, CancellationToken.None);

        Assert.True(assess.Succeeded, assess.Refusal?.Message);
        Assert.True(BatchCount() > batches);
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        var measured = new AssessmentRepository(database).Get(assess.Value!.Measurements
            .First(item => item.Kind == "Coverage").AssessmentId);
        Assert.NotEqual(settled.AssessmentId, measured.AssessmentId);
        Assert.True(Assert.Single(measured.Words!).IsIncomplete);
    }

    [Fact]
    public void ATrialWithADifferentSecondPassLimitDoesNotReuseTheEarlierBefore()
    {
        CapFirstFormUntil(50_000_000);
        var (settled, _) = RunPair(NewRequest());
        File.WriteAllText(Path.ChangeExtension(_fwDataPath, ".motif.toml"), "[parser]\nsecond-pass-work-limit = 90000000\n");
        var batches = BatchCount();

        var (again, trial) = RunPair(NewRequest("different"));

        Assert.NotEqual(settled.AssessmentId, again.AssessmentId);
        Assert.True(BatchCount() > batches);
        Assert.Equal(new ParserWorkLimit(90_000_000), again.Invocation!.StoppedWordRetry!.SecondPassWorkLimit);
    }

    [Fact]
    public void AFiniteSecondPassLimitKeepsATimeNetEvenWhenNoEstimateSizesOne()
    {
        using var database = ProjectMotifDatabase.Open(_fwDataPath);

        var limits = ParseRunLimits.SecondPass(ParseRunLimits.ReadRate(new AssessmentRepository(database)), new ParserWorkLimit(long.MaxValue), ParserWorkLimit.Default,
            TimeSpan.FromMinutes(2));

        Assert.NotNull(limits.PerWordLimit);
    }

    [Fact]
    public void AWordStillCappedAfterTheSecondPassStaysUnfinishedOnTheBeforeSide()
    {
        CapFirstFormUntil(null);

        var (before, _) = RunPair(NewRequest());

        Assert.True(Assert.Single(before.Words!).IsIncomplete);
        Assert.Equal(1, before.Invocation!.StoppedWordRetry!.StillStopped);
    }

    [Fact]
    public void AnExplicitUnboundedSecondPassLimitHasNoTimeNet()
    {
        File.WriteAllText(Path.ChangeExtension(_fwDataPath, ".motif.toml"), "[parser]\nsecond-pass-work-limit = unbounded\n");

        var (_, trial) = RunPair(NewRequest());

        Assert.True(trial.Limits!.SecondPass!.PerWordParserWorkLimit.IsUnbounded);
        Assert.Null(trial.Limits.SecondPass.PerWordLimit);
    }

    [Fact]
    public void ASecondPassWorkLimitInTheProjectFileIsFrozenIntoTheTrial()
    {
        File.WriteAllText(Path.ChangeExtension(_fwDataPath, ".motif.toml"), "[parser]\nsecond-pass-work-limit = 90000000\n");

        var (_, trial) = RunPair(NewRequest());

        Assert.Equal(new ParserWorkLimit(90_000_000), trial.Limits!.SecondPass!.PerWordParserWorkLimit);
        Assert.NotNull(trial.Limits.SecondPass.PerWordLimit);
    }

    [Fact]
    public void AReadOfTheProposalTakesTheLimitsTheTrialFroze()
    {
        SaveDefault(SelectionLimitPolicy.Explicit(new ParserWorkLimit(5000), 2500));
        var request = NewRequest();
        var supplied = new TrialLimits(TimeSpan.FromMilliseconds(700), new ParserWorkLimit(123));
        var queued = TrialWorkflow.Enqueue(request with { Limits = supplied }, _managedRoot, _parser, BaselineMode.Required, CancellationToken.None);
        Assert.True(queued.Succeeded, queued.Refusal?.Message);
        var jobId = queued.Value!.Job.JobId;

        var atProposal = ParseReadLimits.For(_fwDataPath, request.ProposalId, _parser);
        var atTrial = ParseReadLimits.For(_fwDataPath, "trial:" + jobId, _parser);
        var current = ParseReadLimits.For(_fwDataPath, null, _parser);

        Assert.Equal(new ParserWorkLimit(123), atProposal.Work);
        Assert.Equal(700, atProposal.TimeoutMs);
        Assert.Contains("frozen by Trial job " + jobId, atProposal.Source);
        Assert.Equal(atProposal, atTrial);
        Assert.Equal(new ParserWorkLimit(5000), current.Work);
        Assert.DoesNotContain("frozen", current.Source);
    }

    [Fact]
    public void AReadOfTheProposalFollowsTheTrialsTwoPassPolicyAndPrintsBothPasses()
    {
        var request = NewRequest();
        var (_, trial) = RunPair(request);

        var read = ParseReadLimits.For(_fwDataPath, request.ProposalId, _parser);

        Assert.Equal(trial.Limits!.PerWordParserWorkLimit, read.Work);
        Assert.NotNull(trial.Limits.SecondPass);
        Assert.Equal(trial.Limits.SecondPass.PerWordParserWorkLimit, read.SecondPass!.Work);
        Assert.Equal((int)trial.Limits.SecondPass.PerWordLimit!.Value.TotalMilliseconds, read.SecondPass.TimeoutMs);
        Assert.Equal(ParserWorkLimit.Default.Work * 10, read.SecondPass.Work.Work);
    }

    [Fact]
    public void ACurrentLimitsReadAlsoHasASecondPassAndTheBaselineAndGrammarProgressReadsShareIt()
    {
        var current = ParseReadLimits.For(_fwDataPath, null, _parser);

        Assert.Equal(current.Work.Work * 10, current.SecondPass!.Work.Work);
        // Progress reads the live grammar at null; a Baseline read gets the same limits, so one index serves both.
        Assert.Equal(current, ParseReadLimits.For(_fwDataPath, "baseline", _parser));
    }

    [Fact]
    public void AProposalWithNoTrialReadsUnderTheCurrentLimitsAndSaysSo()
    {
        var request = NewRequest("untried");

        var read = ParseReadLimits.For(_fwDataPath, request.ProposalId, _parser);

        Assert.Contains("current", read.Source);
        Assert.DoesNotContain("frozen", read.Source);
    }

    [Fact]
    public void ATrialJobThatDoesNotExistIsRefusedWithACodeAndANextStepInsteadOfReadUnderOtherLimits()
    {
        var thrown = Assert.Throws<SIL.Motif.Contract.Query.QueryRefusalException>(() =>
            ParseReadLimits.For(_fwDataPath, "trial:no-such-job", _parser));

        Assert.Equal(RefusalCodes.QueryTrialNotFound, thrown.Refusal.Code);
        Assert.Contains("Next:", thrown.Refusal.Message);
        Assert.Equal("no-such-job", thrown.Refusal.Facts["job"]);
        Assert.Throws<SIL.Motif.Contract.Query.QueryRefusalException>(() =>
            ParseReadLimits.For(Path.Combine(_managedRoot, "no-store.fwdata"), "trial:no-such-job", _parser));
    }

    private void SaveDefault(SelectionParsingLimits limits)
    {
        var saved = SelectionCommands.ReadDefault(new ReadDefaultSelectionRequest(_fwDataPath));
        Assert.True(saved.Succeeded, saved.Refusal?.Message);
        var result = SelectionCommands.SetDefault(new SetDefaultSelectionRequest(
            _fwDataPath, "Default", [], [SeededProject.FirstForm], limits,
            saved.Value!.Selection?.Revision));
        Assert.True(result.Succeeded, result.Refusal?.Message);
    }

    private EnqueueTrialRequest NewRequest(string name = "limits")
    {
        var created = ProposalCommands.New(new NewDraftRequest(_fwDataPath, ProductVersion, name, null), TestActors.Person);
        Assert.True(created.Succeeded, created.Refusal?.Message);
        var edited = ProposalCommands.AddSetGloss(new AddSetGlossRequest(_fwDataPath, ProductVersion, name,
            SIL.Motif.Contract.Ids.CanonicalId.FromGuid(_template.Seed.FirstSenseId).Value, "en", "changed gloss"), TestActors.Person);
        Assert.True(edited.Succeeded, edited.Refusal?.Message);
        return new EnqueueTrialRequest(_fwDataPath, ProductVersion, created.Value!.ProposalId,
            Words: [SeededProject.FirstForm]);
    }

    private (AssessmentRecord Before, TrialJobInput Trial) RunPair(EnqueueTrialRequest request)
    {
        var queued = TrialWorkflow.Enqueue(request, _managedRoot, _parser, BaselineMode.Required,
            CancellationToken.None);
        Assert.True(queued.Succeeded, queued.Refusal?.Message);
        Assert.Null(queued.Value!.BaselineWarning);
        Assert.Contains("batch", FakeParser.Invocations(_parser));
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        var trial = TrialJobInput.Parse(new JobRepository(database).Get(queued.Value.Job.JobId)!.InputJson);
        Assert.NotNull(trial.BaselineAssessmentIds);
        var repository = new AssessmentRepository(database);
        var before = Assert.Single(trial.BaselineAssessmentIds.Select(repository.Get),
            assessment => assessment.Kind == "Coverage");
        Assert.Contains(SeededProject.FirstForm, before.Selection.Words);
        Assert.NotNull(before.Invocation);
        return (before, trial);
    }

    private static void AssertLimits(AssessmentRecord before, TrialJobInput trial, ParserWorkLimit cap, int? milliseconds)
    {
        Assert.Equal(cap, before.Invocation!.PerWordParserWorkLimit);
        Assert.Equal(milliseconds, before.Invocation.PerWordTimeoutMs);
        Assert.NotNull(trial.Limits);
        Assert.Equal(cap, trial.Limits.PerWordParserWorkLimit);
        Assert.Equal(milliseconds is { } value ? TimeSpan.FromMilliseconds(value) : (TimeSpan?)null,
            trial.Limits.PerWordLimit);
    }
}
