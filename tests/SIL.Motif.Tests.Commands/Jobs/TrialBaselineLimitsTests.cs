using System.Text.Json.Nodes;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Queries.Subjects;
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
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Jobs;

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class TrialBaselineLimitsTests : IClassFixture<TrialBaselineLimitsTests.WalkthroughTemplate>, IDisposable
{
    private const string ProductVersion = "1.0";
    private readonly WalkthroughTemplate _template;
    private readonly string _parser;
    private string? _managedRoot;
    private string? _fwDataPath;

    public sealed class WalkthroughTemplate : IDisposable
    {
        private static readonly string[] ParserSidecars =
        [
            "_fake-pangloss.json",
            "_pangloss-invocations.log",
            "_pangloss-serve-trace-requests.log",
            "_pangloss-stored-analyses.log",
            "_pangloss-argv.json",
            "_pangloss-environment.json",
        ];

        private readonly WalkthroughProject _project;
        private readonly string _root;
        private readonly List<string> _workDirs = [];
        private SettledSnapshot? _settled50M;
        private RunSnapshot? _defaultRun;
        private ProjectSnapshot? _saved5000;
        private RunSnapshot? _saved5000DefaultRun;
        private FrozenRunSnapshot? _saved5000ExplicitRun;

        public WalkthroughTemplate(PristineProjectFixture pristine)
        {
            _project = new WalkthroughProject(pristine);
            _root = MachineScope.UniqueScratch("motif-baseline-limits-shared-");
            Directory.CreateDirectory(_root);
            ParserPath = FakeParser.CopyRecordingInvocations(Path.Combine(_root, "parser"));
        }

        internal sealed record ProjectSnapshot(string WorkDir, string SnapshotDir, string FwDataPath);

        internal sealed record SettledSnapshot(
            string WorkDir, string SnapshotDir, string FwDataPath, string? InvocationsLog,
            AssessmentRecord Before, TrialJobInput Trial);

        internal sealed record RunSnapshot(
            string WorkDir, string SnapshotDir, string FwDataPath, string? InvocationsLog,
            EnqueueTrialRequest Request, AssessmentRecord Before, TrialJobInput Trial);

        internal sealed record FrozenRunSnapshot(
            string WorkDir, string SnapshotDir, string FwDataPath, string? InvocationsLog,
            EnqueueTrialRequest Request, string JobId, AssessmentRecord Before, TrialJobInput Trial);

        public string SourceDir => Path.GetDirectoryName(_project.FwDataPath)!;
        public string FwDataFileName => Path.GetFileName(_project.FwDataPath);
        public SeededProject Seed => _project.Seed;
        public string ParserPath { get; }

        internal void ResetParser(string? invocationsLog = null)
        {
            var dir = Path.GetDirectoryName(ParserPath)!;
            foreach (var name in ParserSidecars)
            {
                var path = Path.Combine(dir, name);
                if (File.Exists(path)) File.Delete(path);
            }
            if (invocationsLog is not null)
                File.WriteAllText(Path.Combine(dir, "_pangloss-invocations.log"), invocationsLog);
        }

        private string? ReadInvocationsLog()
        {
            var path = Path.Combine(Path.GetDirectoryName(ParserPath)!, "_pangloss-invocations.log");
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }

        internal (string ManagedRoot, string FwDataPath) PrepareFreshWork()
        {
            var workDir = TrackWorkDir(Path.Combine(_root, "fresh-work"));
            QuiesceAndTryDeleteWorkDir(workDir);
            var projectDir = Path.Combine(workDir, "project");
            PristineProjectFixture.CopyFieldWorksProjectFiles(SourceDir, projectDir);
            return (workDir, Path.Combine(projectDir, FwDataFileName));
        }

        internal SettledSnapshot RestoreSettled50M(Func<string, string, (AssessmentRecord Before, TrialJobInput Trial)> build)
        {
            if (_settled50M is null)
            {
                var workDir = TrackWorkDir(Path.Combine(_root, "settled-50m-work"));
                var snapshotDir = Path.Combine(_root, "settled-50m-snapshot");
                try
                {
                    ResetParser();
                    var fwDataPath = InitWorkDir(workDir);
                    var (before, trial) = build(workDir, fwDataPath);
                    var log = ReadInvocationsLog();
                    SnapshotDirectoryAtomic(workDir, fwDataPath, snapshotDir);
                    _settled50M = new SettledSnapshot(workDir, snapshotDir, fwDataPath, log, before, trial);
                }
                catch
                {
                    QuiesceAndTryDeleteWorkDir(workDir);
                    TryDeleteDirectory(snapshotDir);
                    throw;
                }
            }
            var entry = _settled50M;
            RestoreDirectory(entry.SnapshotDir, entry.WorkDir, entry.FwDataPath);
            ResetParser(entry.InvocationsLog);
            return entry;
        }

        internal SettledSnapshot GetSettled50M(Func<string, string, (AssessmentRecord Before, TrialJobInput Trial)> build)
        {
            if (_settled50M is not null) return _settled50M;
            return RestoreSettled50M(build);
        }

        internal RunSnapshot RestoreDefaultRun(Func<string, string, (EnqueueTrialRequest Request, AssessmentRecord Before, TrialJobInput Trial)> build)
        {
            if (_defaultRun is null)
            {
                var workDir = TrackWorkDir(Path.Combine(_root, "default-run-work"));
                var snapshotDir = Path.Combine(_root, "default-run-snapshot");
                try
                {
                    ResetParser();
                    var fwDataPath = InitWorkDir(workDir);
                    var (request, before, trial) = build(workDir, fwDataPath);
                    var log = ReadInvocationsLog();
                    SnapshotDirectoryAtomic(workDir, fwDataPath, snapshotDir);
                    _defaultRun = new RunSnapshot(workDir, snapshotDir, fwDataPath, log, request, before, trial);
                }
                catch
                {
                    QuiesceAndTryDeleteWorkDir(workDir);
                    TryDeleteDirectory(snapshotDir);
                    throw;
                }
            }
            var entry = _defaultRun;
            RestoreDirectory(entry.SnapshotDir, entry.WorkDir, entry.FwDataPath);
            ResetParser(entry.InvocationsLog);
            return entry;
        }

        internal RunSnapshot GetDefaultRun(Func<string, string, (EnqueueTrialRequest Request, AssessmentRecord Before, TrialJobInput Trial)> build)
        {
            if (_defaultRun is not null) return _defaultRun;
            return RestoreDefaultRun(build);
        }

        internal ProjectSnapshot RestoreSaved5000(Action<string> saveDefault)
        {
            if (_saved5000 is null)
            {
                var workDir = TrackWorkDir(Path.Combine(_root, "saved-5000-work"));
                var snapshotDir = Path.Combine(_root, "saved-5000-snapshot");
                try
                {
                    ResetParser();
                    var fwDataPath = InitWorkDir(workDir);
                    saveDefault(fwDataPath);
                    SnapshotDirectoryAtomic(workDir, fwDataPath, snapshotDir);
                    _saved5000 = new ProjectSnapshot(workDir, snapshotDir, fwDataPath);
                }
                catch
                {
                    QuiesceAndTryDeleteWorkDir(workDir);
                    TryDeleteDirectory(snapshotDir);
                    throw;
                }
            }
            var entry = _saved5000;
            RestoreDirectory(entry.SnapshotDir, entry.WorkDir, entry.FwDataPath);
            ResetParser();
            return entry;
        }

        internal RunSnapshot GetSaved5000DefaultRun(Func<string, string, (EnqueueTrialRequest Request, AssessmentRecord Before, TrialJobInput Trial)> build)
        {
            if (_saved5000DefaultRun is null)
            {
                var workDir = TrackWorkDir(Path.Combine(_root, "saved-5000-default-run-work"));
                var snapshotDir = Path.Combine(_root, "saved-5000-default-run-snapshot");
                try
                {
                    ResetParser();
                    var fwDataPath = InitWorkDir(workDir);
                    var (request, before, trial) = build(workDir, fwDataPath);
                    var log = ReadInvocationsLog();
                    SnapshotDirectoryAtomic(workDir, fwDataPath, snapshotDir);
                    _saved5000DefaultRun = new RunSnapshot(workDir, snapshotDir, fwDataPath, log, request, before, trial);
                }
                catch
                {
                    QuiesceAndTryDeleteWorkDir(workDir);
                    TryDeleteDirectory(snapshotDir);
                    throw;
                }
            }
            return _saved5000DefaultRun;
        }

        internal FrozenRunSnapshot RestoreSaved5000ExplicitRun(
            Func<string, string, (EnqueueTrialRequest Request, string JobId, AssessmentRecord Before, TrialJobInput Trial)> build)
        {
            if (_saved5000ExplicitRun is null)
            {
                var workDir = TrackWorkDir(Path.Combine(_root, "saved-5000-explicit-run-work"));
                var snapshotDir = Path.Combine(_root, "saved-5000-explicit-run-snapshot");
                try
                {
                    ResetParser();
                    var fwDataPath = InitWorkDir(workDir);
                    var (request, jobId, before, trial) = build(workDir, fwDataPath);
                    var log = ReadInvocationsLog();
                    SnapshotDirectoryAtomic(workDir, fwDataPath, snapshotDir);
                    _saved5000ExplicitRun = new FrozenRunSnapshot(workDir, snapshotDir, fwDataPath, log, request, jobId, before, trial);
                }
                catch
                {
                    QuiesceAndTryDeleteWorkDir(workDir);
                    TryDeleteDirectory(snapshotDir);
                    throw;
                }
            }
            var entry = _saved5000ExplicitRun;
            RestoreDirectory(entry.SnapshotDir, entry.WorkDir, entry.FwDataPath);
            ResetParser(entry.InvocationsLog);
            return entry;
        }

        internal FrozenRunSnapshot GetSaved5000ExplicitRun(
            Func<string, string, (EnqueueTrialRequest Request, string JobId, AssessmentRecord Before, TrialJobInput Trial)> build)
        {
            if (_saved5000ExplicitRun is not null) return _saved5000ExplicitRun;
            return RestoreSaved5000ExplicitRun(build);
        }

        private string TrackWorkDir(string workDir)
        {
            if (!_workDirs.Contains(workDir, StringComparer.OrdinalIgnoreCase))
                _workDirs.Add(workDir);
            return workDir;
        }

        private string InitWorkDir(string workDir)
        {
            QuiesceAndTryDeleteWorkDir(workDir);
            var projectDir = Path.Combine(workDir, "project");
            PristineProjectFixture.CopyFieldWorksProjectFiles(SourceDir, projectDir);
            return Path.Combine(projectDir, FwDataFileName);
        }

        private static string StorePathFor(string fwDataPath)
        {
            var full = Path.GetFullPath(fwDataPath);
            var project = new SIL.Motif.Contract.Projects.ProjectLocator(full, Path.GetFileNameWithoutExtension(full));
            return ProjectDatabaseCatalog.DatabasePathFor(project);
        }

        private static void SnapshotDirectoryAtomic(string sourceDir, string fwDataPath, string targetDir)
        {
            var storePath = StorePathFor(fwDataPath);
            StoreFiles.Quiesce(storePath);
            if (File.Exists(storePath))
                MotifDatabase.CheckpointHeldExclusively(storePath);
            foreach (var db in Directory.EnumerateFiles(sourceDir, "*.motif.db", SearchOption.AllDirectories))
            {
                if (string.Equals(db, storePath, StringComparison.OrdinalIgnoreCase)) continue;
                StoreFiles.Quiesce(db);
                MotifDatabase.CheckpointHeldExclusively(db);
            }
            var stagingDir = targetDir + ".staging";
            TryDeleteDirectory(stagingDir);
            try
            {
                CopyDirectory(sourceDir, stagingDir);
                TryDeleteDirectory(targetDir);
                Directory.Move(stagingDir, targetDir);
            }
            catch
            {
                TryDeleteDirectory(stagingDir);
                throw;
            }
        }

        private static void RestoreDirectory(string snapshotDir, string workDir, string workFwDataPath)
        {
            var workStorePath = StorePathFor(workFwDataPath);
            TryQuiesce(workStorePath);
            if (Directory.Exists(workDir))
            {
                QuiesceAllDatabases(workDir);
                Directory.Delete(workDir, recursive: true);
            }
            TryDeleteOrphanSidecars(workStorePath);
            CopyDirectory(snapshotDir, workDir);
        }

        private static void CopyDirectory(string sourceDir, string destDir)
        {
            Directory.CreateDirectory(destDir);
            foreach (var directory in Directory.GetDirectories(sourceDir, "*", SearchOption.AllDirectories))
                Directory.CreateDirectory(Path.Combine(destDir, Path.GetRelativePath(sourceDir, directory)));
            foreach (var file in Directory.GetFiles(sourceDir, "*", SearchOption.AllDirectories))
            {
                if (file.EndsWith(".fwdata.lock", StringComparison.OrdinalIgnoreCase)) continue;
                var destination = Path.Combine(destDir, Path.GetRelativePath(sourceDir, file));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(file, destination, overwrite: true);
            }
        }

        internal static void QuiesceAllDatabases(string directory)
        {
            try
            {
                foreach (var fwData in Directory.EnumerateFiles(directory, "*.fwdata", SearchOption.AllDirectories))
                    TryQuiesce(StorePathFor(fwData));
                foreach (var db in Directory.EnumerateFiles(directory, "*.motif.db", SearchOption.AllDirectories))
                    TryQuiesce(db);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        internal static void TryQuiesce(string storePath)
        {
            try { StoreFiles.Quiesce(storePath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        private static void TryDeleteOrphanSidecars(string storePath)
        {
            try { StoreFiles.DeleteOrphanSidecars(storePath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        internal static void QuiesceAndTryDeleteWorkDir(string workDir)
        {
            if (!Directory.Exists(workDir)) return;
            QuiesceAllDatabases(workDir);
            TryDeleteDirectory(workDir);
        }

        private static void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path))
                    Directory.Delete(path, recursive: true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        public void Dispose()
        {
            foreach (var workDir in _workDirs)
                QuiesceAndTryDeleteWorkDir(workDir);
            QuiesceAndTryDeleteWorkDir(_root);
            _project.Dispose();
        }
    }

    public TrialBaselineLimitsTests(WalkthroughTemplate template)
    {
        _template = template;
        _parser = template.ParserPath;
        _template.ResetParser();
    }

    private string ManagedRoot
    {
        get
        {
            if (_managedRoot is null) EnsureFresh();
            return _managedRoot!;
        }
    }

    private string FwDataPath
    {
        get
        {
            if (_fwDataPath is null) EnsureFresh();
            return _fwDataPath!;
        }
    }

    private void EnsureFresh()
    {
        (_managedRoot, _fwDataPath) = _template.PrepareFreshWork();
    }

    private void UseWorkspace(string managedRoot, string fwDataPath)
    {
        _managedRoot = managedRoot;
        _fwDataPath = fwDataPath;
    }

    public void Dispose()
    {
        if (_managedRoot is not null && Directory.Exists(_managedRoot))
            WalkthroughTemplate.QuiesceAllDatabases(_managedRoot);
        if (_fwDataPath is not null)
        {
            var full = Path.GetFullPath(_fwDataPath);
            var project = new SIL.Motif.Contract.Projects.ProjectLocator(full, Path.GetFileNameWithoutExtension(full));
            WalkthroughTemplate.TryQuiesce(ProjectDatabaseCatalog.DatabasePathFor(project));
        }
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
        Assert.Equal(SelectionTimeLimitMode.Explicit, SelectionLimitPolicy.WithWorkLimit(defaultSaved, ParserWorkLimit.Unbounded).TimeMode);
    }

    [Fact]
    public void SecondPassHasATimeNetForFiniteAndForUnboundedWork()
    {
        var finite = ParseRunLimits.SecondPass(ParserWorkLimitEstimator.TypicalMachineRate, new ParserWorkLimit(long.MaxValue),
            ParserWorkLimit.Default, TimeSpan.FromMinutes(2));
        var unbounded = ParseRunLimits.SecondPass(ParserWorkLimitEstimator.TypicalMachineRate, ParserWorkLimit.Unbounded,
            ParserWorkLimit.Default, TimeSpan.FromMinutes(2));
        var derived = ParseRunLimits.SecondPass(ParserWorkLimitEstimator.TypicalMachineRate, null, new ParserWorkLimit(5000), TimeSpan.FromSeconds(1));

        Assert.NotNull(finite.PerWordLimit);
        Assert.True(unbounded.PerWordParserWorkLimit.IsUnbounded);
        Assert.Equal(TimeSpan.FromMinutes(20), unbounded.PerWordLimit);
        Assert.Equal(new ParserWorkLimit(50_000), derived.PerWordParserWorkLimit);
    }

    [Fact]
    public void AutomaticBaselineAndTrialUseTheSavedSelectionLimitsForNamedWords()
    {
        var entry = _template.GetSaved5000DefaultRun(BuildSaved5000DefaultRun);

        AssertLimits(entry.Before, entry.Trial, new ParserWorkLimit(5000), 2500);
    }

    [Fact]
    public void AssessingNamedWordsUsesTheSameSavedLimitsAsATrial()
    {
        var saved = _template.RestoreSaved5000(SaveDefaultSelection5000);
        UseWorkspace(saved.WorkDir, saved.FwDataPath);
        var assess = TrialBaselines.Assess(FwDataPath, [SeededProject.FirstForm],
            ManagedRoot, _parser, CancellationToken.None);
        Assert.True(assess.Succeeded, assess.Refusal?.Message);
        var trial = _template.GetSaved5000DefaultRun(BuildSaved5000DefaultRun).Trial;
        using var database = ProjectMotifDatabase.Open(saved.FwDataPath);
        var before = new AssessmentRepository(database).Get(assess.Value!.Measurements
            .First(item => item.Kind == "Coverage").AssessmentId);
        AssertLimits(before, trial, new ParserWorkLimit(5000), 2500);
    }

    [Fact]
    public void AutomaticBaselineAndTrialPreserveExplicitRequestLimitsOverTheSavedSelection()
    {
        var supplied = new TrialLimits(TimeSpan.FromMilliseconds(700), new ParserWorkLimit(123));

        var entry = _template.GetSaved5000ExplicitRun(BuildSaved5000ExplicitRun);

        AssertLimits(entry.Before, entry.Trial, new ParserWorkLimit(123), 700);
        Assert.Equal(supplied, entry.Trial.Limits);
    }

    [Fact]
    public void AnExplicitFiniteCapWithoutATimeOverrideKeepsTheTrialTimeUnbounded()
    {
        var saved = _template.RestoreSaved5000(SaveDefaultSelection5000);
        UseWorkspace(saved.WorkDir, saved.FwDataPath);
        var supplied = new TrialLimits(null, new ParserWorkLimit(123));

        var (before, trial) = RunPair(NewRequest() with { Limits = supplied });

        AssertLimits(before, trial, new ParserWorkLimit(123), null);
    }

    [Fact]
    public void AnExplicitUnboundedRequestOverridesTheFiniteSavedSelectionForBothSearches()
    {
        var saved = _template.RestoreSaved5000(SaveDefaultSelection5000);
        UseWorkspace(saved.WorkDir, saved.FwDataPath);

        var (before, trial) = RunPair(NewRequest() with { Limits = new TrialLimits(null, ParserWorkLimit.Unbounded) });

        AssertLimits(before, trial, ParserWorkLimit.Unbounded, null);
    }

    [Fact]
    public void NamedWordsWithoutASavedSelectionUseTheSameConfiguredLimitsOnBothSides()
    {
        var entry = _template.GetDefaultRun(BuildDefaultRun);

        AssertLimits(entry.Before, entry.Trial, ParserWorkLimit.Default, 80_000);
    }

    [Theory]
    [InlineData(BaselineMode.BestEffort)]
    [InlineData(BaselineMode.Required)]
    public async Task ATrialWaitsPastThePatienceForARunningParseThenRefusesBusySayingToRunAgain(BaselineMode mode)
    {
        var request = NewRequest();
        using var database = ProjectMotifDatabase.Open(FwDataPath);
        using var held = ProjectParseLease.TryAcquire(database)!;
        using var _hook1 = Contention.OverrideBudget(Contention.Budgets.ProjectParseQueued(TimeSpan.FromMilliseconds(300)));
        var lines = new List<string>();
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var clock = new SteppedClock(DateTimeOffset.UtcNow);
        using var lane = new SteppedLane(clock);
        using var installed = TimingLanes.Use(lane);
        var run = Task.Factory.StartNew(() => TrialWorkflow.Enqueue(request, ManagedRoot, _parser, mode,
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
        Assert.Contains("Run the Trial again when that one ends.", result.Refusal.Message);
        lock (lines) Assert.Contains(lines, line => line.Contains("waiting for it to finish"));
    }

    [Fact]
    public async Task ATrialWaitsForARunningParseThenQueuesAndReportsWaitedMs()
    {
        var request = NewRequest();
        using var database = ProjectMotifDatabase.Open(FwDataPath);
        using var held = ProjectParseLease.TryAcquire(database)!;
        var lines = new List<string>();
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var clock = new SteppedClock(DateTimeOffset.UtcNow);
        using var lane = new SteppedLane(clock);
        using var installed = TimingLanes.Use(lane);
        // A dedicated thread, so a saturated thread pool cannot delay the Trial past the moment the hold is released.
        var run = Task.Factory.StartNew(() => TrialWorkflow.Enqueue(request, ManagedRoot, _parser, BaselineMode.Required,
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
        using var database = ProjectMotifDatabase.Open(FwDataPath);
        using var held = ProjectParseLease.TryAcquire(database)!;
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        var clock = System.Diagnostics.Stopwatch.StartNew();

        var result = TrialWorkflow.Enqueue(request, ManagedRoot, _parser, BaselineMode.Required, cancel.Token);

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

        var queued = TrialWorkflow.Enqueue(request, ManagedRoot, _parser, BaselineMode.BestEffort,
            CancellationToken.None, onAdmitted: () =>
            {
                parsedWhenStarted.Add(FakeParser.Invocations(_parser).Contains("batch"));
                using var database = ProjectMotifDatabase.Open(FwDataPath);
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
        var refused = TrialWorkflow.Enqueue(NewRequest("refused") with { ProposalId = "missing" }, ManagedRoot, _parser,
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
        using var database = ProjectMotifDatabase.Open(FwDataPath);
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
                database ??= ProjectMotifDatabase.Open(FwDataPath);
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
        var candidate = Path.Combine(ManagedRoot, "retried-candidate");
        Directory.CreateDirectory(candidate);
        File.WriteAllText(Path.Combine(candidate, "project.fwdata"), "fake grammar bytes");
        var parser = _parser;
        using var invoker = new PanGlossInvoker(parser,
            new MachinePanGlossQueue(["Local\\MotifRetriedBefore-" + Guid.NewGuid().ToString("N")]));
        var assessor = new PanGlossAssessor(new AssessmentRunStore(
                WorkspaceOwnership.Bootstrap(Path.Combine(ManagedRoot, "retried-worker"))), invoker,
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
        var entry = _template.GetSettled50M(BuildSettled50M);
        var (before, trial) = (entry.Before, entry.Trial);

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
        var entry = _template.RestoreSettled50M(BuildSettled50M);
        UseWorkspace(entry.WorkDir, entry.FwDataPath);
        CapFirstFormUntil(50_000_000);
        var settled = entry.Before;
        var batches = BatchCount();

        var (again, _) = RunPair(NewRequest("again"));

        Assert.Equal(settled.AssessmentId, again.AssessmentId);
        Assert.Equal(batches, BatchCount());
    }

    [Fact]
    public void APlainAssessUnderTheSameLimitsReusesABeforeTheSecondPassSettled()
    {
        var entry = _template.RestoreSettled50M(BuildSettled50M);
        UseWorkspace(entry.WorkDir, entry.FwDataPath);
        CapFirstFormUntil(50_000_000);
        var batches = BatchCount();

        var assess = TrialBaselines.Assess(FwDataPath, [SeededProject.FirstForm],
            ManagedRoot, _parser, CancellationToken.None);

        Assert.True(assess.Succeeded, assess.Refusal?.Message);
        Assert.Equal(batches, BatchCount());
        Assert.Contains(entry.Before.AssessmentId, assess.Value!.AssessmentIds);
    }

    [Theory]
    [InlineData(50_000_000L, false)]
    [InlineData(null, true)]
    public void AssessAWordQueryAndATrialGiveAWordPastTheFirstLimitTheSameOutcome(long? needs, bool stopped)
    {
        CapFirstFormUntil(needs);
        var (before, _) = RunPair(NewRequest());

        var assess = AssessFirstForm();
        var word = Assert.Single(assess.Words!);
        var row = QueryFirstForm();

        Assert.Equal(stopped, Assert.Single(before.Words!).IsIncomplete);
        Assert.Equal(stopped, word.IsIncomplete);
        Assert.Equal(stopped ? "work-limit" : null, word.StoppedBy);
        Assert.Equal(stopped, (string?)row["parseState"] == "capped");
    }

    [Fact]
    public void ATrialTakesOverAnAssessRecordWhoseWordTheSecondPassSettled()
    {
        CapFirstFormUntil(50_000_000);
        var assess = AssessFirstForm();
        var batches = BatchCount();

        var (before, _) = RunPair(NewRequest());

        Assert.Contains(before.AssessmentId, assess.AssessmentIds);
        Assert.Equal(batches, BatchCount());
    }

    // What an assess of an older build left: no second pass, so the word past the first limit is stored as stopped.
    [Fact]
    public void TheFirstTrialAfterARecordWithNoSecondPassParsesOnlyTheStoppedWords()
    {
        var parsedLog = Path.Combine(MachineScope.UniqueScratch("motif-limits-parsed-"), "words.log");
        Directory.CreateDirectory(Path.GetDirectoryName(parsedLog)!);
        FakeParser.BehaveBesideExecutable(_parser, new
        {
            batchWordsLogPath = parsedLog,
            words = new object[]
            {
                new { word = SeededProject.FirstForm, outcome = "capped", recoversAtWorkCap = 50_000_000L },
                new { word = SeededProject.SecondForm, outcome = "complete" },
            },
        });
        string[] both = [SeededProject.FirstForm, SeededProject.SecondForm];
        var old = AssessCommand.AssessWithLimits(
            new AssessRequest(FwDataPath, new SelectionRequest(false, [], both, false, null)), ManagedRoot, _parser, null,
            CancellationToken.None, new TrialLimits(TimeSpan.FromMilliseconds(80_000), ParserWorkLimit.Default));
        Assert.True(old.Succeeded, old.Refusal?.Message);
        Assert.Equal([true, false], old.Value!.Words!.Select(word => word.IsIncomplete));
        File.Delete(parsedLog);

        var queued = TrialWorkflow.Enqueue(NewRequest() with { Words = both }, ManagedRoot, _parser,
            BaselineMode.Required, CancellationToken.None);

        Assert.True(queued.Succeeded, queued.Refusal?.Message);
        Assert.Equal([SeededProject.FirstForm, SeededProject.FirstForm], File.ReadAllLines(parsedLog));
        using var database = ProjectMotifDatabase.Open(FwDataPath);
        var trial = TrialJobInput.Parse(new JobRepository(database).Get(queued.Value!.Job.JobId)!.InputJson);
        Assert.Contains(old.Value.AssessmentIds[0], trial.BaselineAssessmentIds!);
    }

    [Fact]
    public void ATrialWithADifferentSecondPassLimitDoesNotReuseTheEarlierBefore()
    {
        var entry = _template.RestoreSettled50M(BuildSettled50M);
        UseWorkspace(entry.WorkDir, entry.FwDataPath);
        CapFirstFormUntil(50_000_000);
        var settled = entry.Before;
        File.WriteAllText(Path.ChangeExtension(FwDataPath, ".motif.toml"), "[parser]\nsecond-pass-work-limit = 90000000\n");
        var batches = BatchCount();

        var (again, trial) = RunPair(NewRequest("different"));

        Assert.NotEqual(settled.AssessmentId, again.AssessmentId);
        Assert.True(BatchCount() > batches);
        Assert.Equal(new ParserWorkLimit(90_000_000), again.Invocation!.StoppedWordRetry!.SecondPassWorkLimit);
    }

    [Fact]
    public void AFiniteSecondPassLimitKeepsATimeNetEvenWhenNoEstimateSizesOne()
    {
        using var database = ProjectMotifDatabase.Open(FwDataPath);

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
    public void AnUnboundedSecondPassLimitStillHasATimeNet()
    {
        File.WriteAllText(Path.ChangeExtension(FwDataPath, ".motif.toml"), "[parser]\nsecond-pass-work-limit = unbounded\n");

        var (_, trial) = RunPair(NewRequest());

        Assert.True(trial.Limits!.SecondPass!.PerWordParserWorkLimit.IsUnbounded);
        Assert.NotNull(trial.Limits.SecondPass.PerWordLimit);
    }

    [Fact]
    public void ASavedTimeLimitHoldsInBothPassesOfATrial()
    {
        SaveDefault(SelectionLimitPolicy.Explicit(new ParserWorkLimit(5000), 2500));

        var (_, trial) = RunPair(NewRequest());

        Assert.Equal(TimeSpan.FromMilliseconds(2500), trial.Limits!.SecondPass!.PerWordLimit);
    }

    [Fact]
    public void ASavedTimeLimitHoldsForATrialWhenTheProjectHasNoWorkLimit()
    {
        File.WriteAllText(Path.ChangeExtension(FwDataPath, ".motif.toml"), "[parser]\nwork-limit = unbounded\n");
        SaveDefault(SelectionLimitPolicy.Explicit(ParserWorkLimit.Default, 2500));

        var (_, trial) = RunPair(NewRequest());

        Assert.True(trial.Limits!.PerWordParserWorkLimit.IsUnbounded);
        Assert.Equal(TimeSpan.FromMilliseconds(2500), trial.Limits.PerWordLimit);
        Assert.Null(trial.Limits.SecondPass);
    }

    [Theory]
    [InlineData(500L, 100L, null)]
    [InlineData(500L, 500L, null)]
    [InlineData(500L, 5000L, 5000L)]
    [InlineData(null, 5000L, null)]
    public void ADeclaredSecondPassLimitRunsOnlyWhenItIsHigherThanTheFirst(long? first, long declared, long? second)
    {
        var limits = new TrialLimits(TimeSpan.FromSeconds(10),
            first is { } work ? new ParserWorkLimit(work) : ParserWorkLimit.Unbounded);

        var planned = ParseRunLimits.WithSecondPass(limits, ParserWorkLimitEstimator.TypicalMachineRate,
            new ParserWorkLimit(declared), explicitTime: false);

        Assert.Equal(second, planned.SecondPass?.PerWordParserWorkLimit.Work);
    }

    [Fact]
    public void ATrialSaysWhyItRunsNoSecondPass()
    {
        File.WriteAllText(Path.ChangeExtension(FwDataPath, ".motif.toml"), "[parser]\nsecond-pass-work-limit = 100\n");
        SaveDefault(SelectionLimitPolicy.Estimated(new ParserWorkLimit(5000)));

        using var database = ProjectMotifDatabase.Open(FwDataPath);
        var resolved = JobCommands.ResolveTrialLimits(database, new SIL.Motif.Contract.Projects.ProjectLocator(FwDataPath, "project"), null, _parser)!;

        Assert.Null(resolved.Limits.SecondPass);
        Assert.Contains("second-pass-work-limit", resolved.Detail);
    }

    [Fact]
    public void ASecondPassWorkLimitInTheProjectFileIsFrozenIntoTheTrial()
    {
        File.WriteAllText(Path.ChangeExtension(FwDataPath, ".motif.toml"), "[parser]\nsecond-pass-work-limit = 90000000\n");

        var (_, trial) = RunPair(NewRequest());

        Assert.Equal(new ParserWorkLimit(90_000_000), trial.Limits!.SecondPass!.PerWordParserWorkLimit);
        Assert.NotNull(trial.Limits.SecondPass.PerWordLimit);
    }

    [Fact]
    public void AReadOfTheProposalTakesTheLimitsTheTrialFroze()
    {
        var entry = _template.RestoreSaved5000ExplicitRun(BuildSaved5000ExplicitRun);
        UseWorkspace(entry.WorkDir, entry.FwDataPath);
        var request = entry.Request;
        var jobId = entry.JobId;

        var atProposal = ParseReadLimits.For(FwDataPath, request.ProposalId, _parser);
        var atTrial = ParseReadLimits.For(FwDataPath, "trial:" + jobId, _parser);
        var current = ParseReadLimits.For(FwDataPath, null, _parser);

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
        var entry = _template.RestoreDefaultRun(BuildDefaultRun);
        UseWorkspace(entry.WorkDir, entry.FwDataPath);
        var request = entry.Request;
        var trial = entry.Trial;

        var read = ParseReadLimits.For(FwDataPath, request.ProposalId, _parser);

        Assert.Equal(trial.Limits!.PerWordParserWorkLimit, read.Work);
        Assert.NotNull(trial.Limits.SecondPass);
        Assert.Equal(trial.Limits.SecondPass.PerWordParserWorkLimit, read.SecondPass!.Work);
        Assert.Equal((int)trial.Limits.SecondPass.PerWordLimit!.Value.TotalMilliseconds, read.SecondPass.TimeoutMs);
        Assert.Equal(ParserWorkLimit.Default.Work * 10, read.SecondPass.Work.Work);
    }

    [Fact]
    public void ACurrentLimitsReadAlsoHasASecondPassAndTheBaselineAndGrammarProgressReadsShareIt()
    {
        var current = ParseReadLimits.For(FwDataPath, null, _parser);

        Assert.Equal(current.Work.Work * 10, current.SecondPass!.Work.Work);
        // Progress reads the live grammar at null; a Baseline read gets the same limits, so one index serves both.
        Assert.Equal(current, ParseReadLimits.For(FwDataPath, "baseline", _parser));
    }

    [Fact]
    public void AProposalWithNoTrialReadsUnderTheCurrentLimitsAndSaysSo()
    {
        var request = NewRequest("untried");

        var read = ParseReadLimits.For(FwDataPath, request.ProposalId, _parser);

        Assert.Contains("current", read.Source);
        Assert.DoesNotContain("frozen", read.Source);
    }

    [Fact]
    public void ATrialJobThatDoesNotExistIsRefusedWithACodeAndANextStepInsteadOfReadUnderOtherLimits()
    {
        var thrown = Assert.Throws<SIL.Motif.Contract.Query.QueryRefusalException>(() =>
            ParseReadLimits.For(FwDataPath, "trial:no-such-job", _parser));

        Assert.Equal(RefusalCodes.QueryTrialNotFound, thrown.Refusal.Code);
        Assert.Contains("Next:", thrown.Refusal.Message);
        Assert.Equal("no-such-job", thrown.Refusal.Facts["job"]);
        Assert.Throws<SIL.Motif.Contract.Query.QueryRefusalException>(() =>
            ParseReadLimits.For(Path.Combine(ManagedRoot, "no-store.fwdata"), "trial:no-such-job", _parser));
    }

    private void SaveDefaultSelection5000(string fwDataPath) =>
        SaveDefault(SelectionLimitPolicy.Explicit(new ParserWorkLimit(5000), 2500), fwDataPath);

    private void SaveDefault(SelectionParsingLimits limits, string? fwDataPath = null)
    {
        var target = fwDataPath ?? FwDataPath;
        var saved = SelectionCommands.ReadDefault(new ReadDefaultSelectionRequest(target));
        Assert.True(saved.Succeeded, saved.Refusal?.Message);
        var result = SelectionCommands.SetDefault(new SetDefaultSelectionRequest(
            target, "Default", [], [SeededProject.FirstForm], limits,
            saved.Value!.Selection?.Revision));
        Assert.True(result.Succeeded, result.Refusal?.Message);
    }

    private EnqueueTrialRequest NewRequest(string name = "limits", string? fwDataPath = null)
    {
        var target = fwDataPath ?? FwDataPath;
        var created = ProposalCommands.New(new NewDraftRequest(target, ProductVersion, name, null), TestActors.Person);
        Assert.True(created.Succeeded, created.Refusal?.Message);
        var edited = ProposalCommands.AddSetGloss(new AddSetGlossRequest(target, ProductVersion, name,
            SIL.Motif.Contract.Ids.CanonicalId.FromGuid(_template.Seed.FirstSenseId).Value, "en", "changed gloss"), TestActors.Person);
        Assert.True(edited.Succeeded, edited.Refusal?.Message);
        return new EnqueueTrialRequest(target, ProductVersion, created.Value!.ProposalId,
            Words: [SeededProject.FirstForm]);
    }

    private (AssessmentRecord Before, TrialJobInput Trial) BuildSettled50M(string managedRoot, string fwDataPath)
    {
        CapFirstFormUntil(50_000_000);
        var (_, before, trial) = RunPairCore(NewRequest(fwDataPath: fwDataPath), managedRoot, fwDataPath);
        return (before, trial);
    }

    private (EnqueueTrialRequest Request, AssessmentRecord Before, TrialJobInput Trial) BuildDefaultRun(string managedRoot, string fwDataPath)
    {
        var request = NewRequest(fwDataPath: fwDataPath);
        var (_, before, trial) = RunPairCore(request, managedRoot, fwDataPath);
        return (request, before, trial);
    }

    private (EnqueueTrialRequest Request, AssessmentRecord Before, TrialJobInput Trial) BuildSaved5000DefaultRun(string managedRoot, string fwDataPath)
    {
        SaveDefaultSelection5000(fwDataPath);
        var request = NewRequest(fwDataPath: fwDataPath);
        var (_, before, trial) = RunPairCore(request, managedRoot, fwDataPath);
        return (request, before, trial);
    }

    private (EnqueueTrialRequest Request, string JobId, AssessmentRecord Before, TrialJobInput Trial) BuildSaved5000ExplicitRun(string managedRoot, string fwDataPath)
    {
        SaveDefaultSelection5000(fwDataPath);
        var request = NewRequest(fwDataPath: fwDataPath);
        var supplied = new TrialLimits(TimeSpan.FromMilliseconds(700), new ParserWorkLimit(123));
        var (jobId, before, trial) = RunPairCore(request with { Limits = supplied }, managedRoot, fwDataPath);
        return (request, jobId, before, trial);
    }

    private (AssessmentRecord Before, TrialJobInput Trial) RunPair(EnqueueTrialRequest request)
    {
        var (_, before, trial) = RunPairCore(request, ManagedRoot, FwDataPath);
        return (before, trial);
    }

    private (string JobId, AssessmentRecord Before, TrialJobInput Trial) RunPairCore(
        EnqueueTrialRequest request, string managedRoot, string fwDataPath)
    {
        var queued = TrialWorkflow.Enqueue(request, managedRoot, _parser, BaselineMode.Required,
            CancellationToken.None);
        Assert.True(queued.Succeeded, queued.Refusal?.Message);
        Assert.Null(queued.Value!.BaselineWarning);
        Assert.Contains("batch", FakeParser.Invocations(_parser));
        using var database = ProjectMotifDatabase.Open(fwDataPath);
        var trial = TrialJobInput.Parse(new JobRepository(database).Get(queued.Value.Job.JobId)!.InputJson);
        Assert.NotNull(trial.BaselineAssessmentIds);
        var repository = new AssessmentRepository(database);
        var before = Assert.Single(trial.BaselineAssessmentIds.Select(repository.Get),
            assessment => assessment.Kind == "Coverage");
        Assert.Contains(SeededProject.FirstForm, before.Selection.Words);
        Assert.NotNull(before.Invocation);
        return (queued.Value.Job.JobId, before, trial);
    }

    private AssessCommandResponse AssessFirstForm()
    {
        var assess = AssessCommand.Assess(
            new AssessRequest(FwDataPath, new SelectionRequest(false, [], [SeededProject.FirstForm], false, null)),
            ManagedRoot, _parser, null, CancellationToken.None);
        Assert.True(assess.Succeeded, assess.Refusal?.Message);
        return assess.Value!;
    }

    private JsonNode QueryFirstForm()
    {
        var folder = MachineScope.UniqueScratch("motif-limits-query-");
        Directory.CreateDirectory(folder);
        var list = Path.Combine(folder, "words.tsv");
        File.WriteAllText(list, SeededProject.FirstForm + "\t1\n");
        var builder = RealizesQuery.BatchBuilder(_parser, ParseReadLimits.For(FwDataPath, "baseline", _parser));
        var outcome = WordsSubject.Run(
            new SubjectQueryRequest(FwDataPath, "words", At: "baseline", Select: "form,parse.state", In: "file:" + list),
            null, TestActors.Person, default,
            forms => CorpusQueryCommand.Forms(forms, TestActors.Person, null, default, builder, Path.Combine(folder, "cache")));
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        return Assert.Single(outcome.Value!["rows"]!.AsArray())!;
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
