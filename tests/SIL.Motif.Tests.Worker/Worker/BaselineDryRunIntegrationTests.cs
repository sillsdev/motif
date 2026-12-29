using System.Security.Cryptography;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Store;
using SIL.Motif.Host;
using SIL.Motif.LiveHost.Baselines;
using SIL.Motif.Model.Effects;
using SIL.Motif.Runner.AppliedLog;
using SIL.Motif.Runner.DryRun;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Scheduling;
using SIL.Motif.Worker.Store;
using Xunit;
using DryRunModel = SIL.Motif.Model.DryRun.DryRun;

namespace SIL.Motif.Tests.Worker;

/// <summary>
/// Proves the plan's Task 4 promise at the job-handler layer: twenty Dry Runs against one published
/// Baseline are honest, independent, and never touch the canonical saved project a second time.
/// </summary>
[Collection(LcmCacheTestCollection.Name)]
public sealed class BaselineDryRunIntegrationTests : IDisposable
{
    private readonly string _root =
        MachineScope.Scratch("SIL.Motif.BaselineDryRunIntegrationTests", Guid.NewGuid().ToString("N"));
    private readonly string _publishedRoot;
    private readonly SeededProject _seed;
    private readonly CountingFwDataProjectLoader _loader = new();
    private readonly ProjectLocator _project;
    private readonly MotifDatabase _database;
    private readonly JobRepository _jobs;
    private readonly BaselineRepository _baselines;
    private readonly BaselineToken _token;
    private readonly string _proposalJson;
    private readonly Guid _langProjectGuid;

    public BaselineDryRunIntegrationTests(PristineProjectFixture pristine)
    {
        Directory.CreateDirectory(_root);

        using var master = pristine.NewScratch();
        _seed = pristine.Seed;
        _loader.Save(master);
        _langProjectGuid = master.LangProject.Guid;

        _publishedRoot = Path.Combine(_root, "published");
        var fwDataPath = PublishedBaselineFixture.PublishAsync(master, _publishedRoot).GetAwaiter().GetResult();
        _project = new ProjectLocator(Path.Combine(_root, "live", NewLangProjFixture.ProjectName + ".fwdata"),
            "live-project-identity");

        _database = MotifDatabase.OpenOwned(Path.Combine(_root, "motif.db"), _project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        _jobs = new JobRepository(_database);
        _baselines = new BaselineRepository(_database);

        _token = new BaselineToken("live-project-identity", "sha256:" + new string('a', 64), "1",
            "2026-08-24T00:00:00Z", "sha256:" + new string('b', 64));
        _baselines.Record(ProjectWorkspaceKey.Compute(_project),
            new BaselinePublication(_publishedRoot, fwDataPath, _token),
            DateTimeOffset.Parse("2026-08-24T00:00:00Z"), DateTimeOffset.Parse("2026-08-24T00:00:00Z"),
            TextWordsProjectionBuilder.Build(master, CancellationToken.None));

        _proposalJson = DryRunTestSupport.BuildSetGlossProposalJson(_seed.FirstSenseId, "same proposal every time");
    }

    public void Dispose()
    {
        _database.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch { /* best-effort: a locked native handle should not fail the test */ }
    }

    [Fact]
    public async Task TwentyDryRunsFromOneCaptureAreIdenticalAndLeaveTheBaselineByteForByteUnchanged()
    {
        var proposals = new ProposalRepository(_database);
        var lanes = new ProjectLaneRegistry(_ => _token);
        var factory = new BaselineScratchFactory(_loader);
        var handler = new DryRunJobHandler(_baselines, proposals, lanes, _ => null,
            (fwDataPath, _) =>
            {
                var scratch = factory.OpenSingleUse(fwDataPath);
                var appliedProposalIds = ProjectAppliedLog.ReadAll(scratch.PeekCache())
                    .Select(entry => entry.ProposalId).ToArray();
                return Task.FromResult<(IReadOnlyCollection<Guid>, DryRunScratch?)>((appliedProposalIds, scratch));
            },
            (scratch, plan, _) => Task.FromResult(ProposalDryRunner.Run(scratch!, plan)));

        var directoriesBefore = DirectoriesUnder(_root);
        var manifestBefore = ManifestOf(_publishedRoot);
        string? firstEffectDigest = null;
        string? firstFootprintDigest = null;

        for (var iteration = 0; iteration < 20; iteration++)
        {
            var job = _jobs.Create(Guid.NewGuid().ToString("N"), ProjectWorkspaceKey.Compute(_project),
                "dry-run", DryRunTestSupport.CreateDryRunInput(_database, _baselines, ProjectWorkspaceKey.Compute(_project), _proposalJson),
                "2026-08-24T00:00:00Z");
            var claim = DryRunJobTestHarness.Claim(_jobs, job.JobId);

            var completed = await DryRunJobTestHarness.RunAndFinishAsync(_jobs, handler, claim, _project);
            Assert.Equal(JobStatus.CompletedDryRunOnly, completed.Status);
            Assert.True(completed.DryRunPublished);
            Assert.NotNull(completed.DryRunJson);

            using var published = JsonDocument.Parse(completed.DryRunJson!);
            var effectDigest = published.RootElement.GetProperty("effectDigest").GetString();
            var footprintDigest = published.RootElement.GetProperty("anchor").GetProperty("FootprintDigest").GetString();

            firstEffectDigest ??= effectDigest;
            firstFootprintDigest ??= footprintDigest;
            Assert.Equal(firstEffectDigest, effectDigest);
            Assert.Equal(firstFootprintDigest, footprintDigest);
        }

        Assert.Equal(manifestBefore, ManifestOf(_publishedRoot));
        Assert.Equal(directoriesBefore, DirectoriesUnder(_root));
        Assert.Equal(1, _loader.SaveCount);
        // One scratch open per job, not two: proves the fix across twenty runs, not just one.
        Assert.Equal(20, _loader.LoadScratchCacheCount);
    }

    [Fact]
    public async Task AFinishedDryRunBindsItsProposalAnchorWithoutWaiting()
    {
        var proposals = new ProposalRepository(_database);
        var proposal = SIL.Motif.Contract.Parsing.ProposalJsonParser.Parse(_proposalJson);
        proposals.SaveRevision(new ProposalRevisionRecord(proposal.ProposalId,
            SIL.Motif.Contract.Canonicalization.IntentDigest.Compute(proposal), _proposalJson,
            "pending", null, null, null), "test");
        Assert.Null(proposals.Get(proposal.ProposalId).AnchorJson);

        var lanes = new ProjectLaneRegistry(_ => _token);
        var factory = new BaselineScratchFactory(_loader);
        var handler = new DryRunJobHandler(_baselines, proposals, lanes, _ => null,
            (fwDataPath, _) =>
            {
                var scratch = factory.OpenSingleUse(fwDataPath);
                var appliedProposalIds = ProjectAppliedLog.ReadAll(scratch.PeekCache())
                    .Select(entry => entry.ProposalId).ToArray();
                return Task.FromResult<(IReadOnlyCollection<Guid>, DryRunScratch?)>((appliedProposalIds, scratch));
            },
            (scratch, plan, _) => Task.FromResult(ProposalDryRunner.Run(scratch!, plan)));

        var job = _jobs.Create(Guid.NewGuid().ToString("N"), ProjectWorkspaceKey.Compute(_project),
            "dry-run", DryRunTestSupport.CreateDryRunInput(_database, _baselines, ProjectWorkspaceKey.Compute(_project), _proposalJson),
            "2026-08-24T00:00:00Z");
        var claim = DryRunJobTestHarness.Claim(_jobs, job.JobId);

        var completed = await DryRunJobTestHarness.RunAndFinishAsync(_jobs, handler, claim, _project);

        Assert.Equal(JobStatus.CompletedDryRunOnly, completed.Status);
        var bound = proposals.Get(proposal.ProposalId).AnchorJson;
        Assert.NotNull(bound);
        using var published = JsonDocument.Parse(completed.DryRunJson!);
        using var anchor = JsonDocument.Parse(bound!);
        Assert.Equal(
            published.RootElement.GetProperty("anchor").GetProperty("FootprintDigest").GetString(),
            anchor.RootElement.GetProperty("FootprintDigest").GetString());
    }

    [Fact]
    public async Task AFinishedDryRunDoesNotBindWhenTheProposalChangedSinceQueuing()
    {
        var proposals = new ProposalRepository(_database);
        var input = DryRunTestSupport.CreateDryRunInput(_database, _baselines, ProjectWorkspaceKey.Compute(_project),
            _proposalJson);
        var proposal = SIL.Motif.Contract.Parsing.ProposalJsonParser.Parse(_proposalJson);
        proposals.SaveRevision(new ProposalRevisionRecord(proposal.ProposalId,
            "sha256:" + new string('9', 64), _proposalJson, "pending", null, null, null), "test");

        var lanes = new ProjectLaneRegistry(_ => _token);
        var factory = new BaselineScratchFactory(_loader);
        var handler = new DryRunJobHandler(_baselines, proposals, lanes, _ => null,
            (fwDataPath, _) =>
            {
                var scratch = factory.OpenSingleUse(fwDataPath);
                var appliedProposalIds = ProjectAppliedLog.ReadAll(scratch.PeekCache())
                    .Select(entry => entry.ProposalId).ToArray();
                return Task.FromResult<(IReadOnlyCollection<Guid>, DryRunScratch?)>((appliedProposalIds, scratch));
            },
            (scratch, plan, _) => Task.FromResult(ProposalDryRunner.Run(scratch!, plan)));

        var job = _jobs.Create(Guid.NewGuid().ToString("N"), ProjectWorkspaceKey.Compute(_project),
            "dry-run", input,
            "2026-08-24T00:00:00Z");
        var claim = DryRunJobTestHarness.Claim(_jobs, job.JobId);

        var completed = await DryRunJobTestHarness.RunAndFinishAsync(_jobs, handler, claim, _project);

        Assert.Equal(JobStatus.CompletedDryRunOnly, completed.Status);
        Assert.Null(proposals.Get(proposal.ProposalId).AnchorJson);
    }

    [Theory]
    [InlineData("applied")]
    [InlineData("rejected")]
    [InlineData("withdrawn")]
    [InlineData("superseded")]
    [InlineData("draft")]
    public async Task AFinishedDryRunDoesNotBindADraftOrClosedProposal(string state)
    {
        var proposals = new ProposalRepository(_database);
        var proposal = SIL.Motif.Contract.Parsing.ProposalJsonParser.Parse(_proposalJson);
        if (state == "draft")
            proposals.CreateDraft("open-draft", proposal.ProposalId, _proposalJson, "test");
        else
            proposals.SaveRevision(new ProposalRevisionRecord(proposal.ProposalId,
                SIL.Motif.Contract.Canonicalization.IntentDigest.Compute(proposal), _proposalJson,
                state, null, null, state == "superseded" ? CanonicalId.Mint().Value : null), "test");

        var lanes = new ProjectLaneRegistry(_ => _token);
        var factory = new BaselineScratchFactory(_loader);
        var handler = new DryRunJobHandler(_baselines, proposals, lanes, _ => null,
            (fwDataPath, _) =>
            {
                var scratch = factory.OpenSingleUse(fwDataPath);
                var appliedProposalIds = ProjectAppliedLog.ReadAll(scratch.PeekCache())
                    .Select(entry => entry.ProposalId).ToArray();
                return Task.FromResult<(IReadOnlyCollection<Guid>, DryRunScratch?)>((appliedProposalIds, scratch));
            },
            (scratch, plan, _) => Task.FromResult(ProposalDryRunner.Run(scratch!, plan)));

        var job = _jobs.Create(Guid.NewGuid().ToString("N"), ProjectWorkspaceKey.Compute(_project),
            "dry-run", DryRunTestSupport.CreateDryRunInput(_database, _baselines, ProjectWorkspaceKey.Compute(_project), _proposalJson),
            "2026-08-24T00:00:00Z");
        var claim = DryRunJobTestHarness.Claim(_jobs, job.JobId);

        var completed = await DryRunJobTestHarness.RunAndFinishAsync(_jobs, handler, claim, _project);

        Assert.Equal(JobStatus.CompletedDryRunOnly, completed.Status);
        Assert.Null(proposals.Get(proposal.ProposalId).AnchorJson);
    }

    [Fact]
    public async Task ADryRunJobOpensThePublishedBaselineExactlyOnce()
    {
        var proposals = new ProposalRepository(_database);
        var lanes = new ProjectLaneRegistry(_ => _token);
        var factory = new BaselineScratchFactory(_loader);
        var handler = new DryRunJobHandler(_baselines, proposals, lanes, _ => null,
            (fwDataPath, _) =>
            {
                var scratch = factory.OpenSingleUse(fwDataPath);
                var appliedProposalIds = ProjectAppliedLog.ReadAll(scratch.PeekCache())
                    .Select(entry => entry.ProposalId).ToArray();
                return Task.FromResult<(IReadOnlyCollection<Guid>, DryRunScratch?)>((appliedProposalIds, scratch));
            },
            (scratch, plan, _) => Task.FromResult(ProposalDryRunner.Run(scratch!, plan)));

        var job = _jobs.Create(Guid.NewGuid().ToString("N"), ProjectWorkspaceKey.Compute(_project),
            "dry-run", DryRunTestSupport.CreateDryRunInput(_database, _baselines, ProjectWorkspaceKey.Compute(_project), _proposalJson),
            "2026-08-24T00:00:00Z");
        var claim = DryRunJobTestHarness.Claim(_jobs, job.JobId);

        var completed = await DryRunJobTestHarness.RunAndFinishAsync(_jobs, handler, claim, _project);

        Assert.Equal(JobStatus.CompletedDryRunOnly, completed.Status);
        Assert.Equal(1, _loader.LoadScratchCacheCount);
    }

    [Fact]
    public async Task ADryRunThatAddsAWritingSystemNeverWritesIntoThePublishedBaseline()
    {
        const string newTag = "ta-Latn";
        Assert.False(File.Exists(Path.Combine(_publishedRoot, "WritingSystemStore", newTag + ".ldml")));
        var proposals = new ProposalRepository(_database);
        var lanes = new ProjectLaneRegistry(_ => _token);
        var factory = new BaselineScratchFactory(_loader);
        var handler = new DryRunJobHandler(_baselines, proposals, lanes, _ => null,
            (fwDataPath, _) =>
            {
                var scratch = factory.OpenSingleUse(fwDataPath);
                var appliedProposalIds = ProjectAppliedLog.ReadAll(scratch.PeekCache())
                    .Select(entry => entry.ProposalId).ToArray();
                return Task.FromResult<(IReadOnlyCollection<Guid>, DryRunScratch?)>((appliedProposalIds, scratch));
            },
            (scratch, plan, _) => Task.FromResult(ProposalDryRunner.Run(scratch!, plan)));
        var workspaceKey = ProjectWorkspaceKey.Compute(_project);
        var proposalJson = $$"""
            {
              "contractVersions": {"writingSystems": "1.0"},
              "proposalId": "{{CanonicalId.Mint().Value}}",
              "operations": [
                {
                  "operationId": "{{CanonicalId.Mint().Value}}",
                  "kind": "writingSystems/langProject/addVernacular",
                  "target": "{{CanonicalId.FromGuid(_langProjectGuid).Value}}",
                  "after": {"ws": "{{newTag}}"}
                }
              ]
            }
            """;
        var input = DryRunTestSupport.CreateDryRunInput(_database, _baselines, workspaceKey, proposalJson);
        var binding = DryRunJobInput.Parse(input).SourceBaseline!;
        var manifestBefore = ManifestOf(_publishedRoot);
        var digestBefore = SIL.Motif.Host.PanGloss.BatchInvocationEvidence.DigestSource(binding.FwDataPath);
        var job = _jobs.Create(Guid.NewGuid().ToString("N"), workspaceKey, "dry-run", input, "2026-08-24T00:00:00Z");
        var claim = DryRunJobTestHarness.Claim(_jobs, job.JobId);

        var completed = await DryRunJobTestHarness.RunAndFinishAsync(_jobs, handler, claim, _project);

        Assert.Equal(JobStatus.CompletedDryRunOnly, completed.Status);
        Assert.Equal(manifestBefore, ManifestOf(_publishedRoot));
        Assert.Equal(digestBefore, SIL.Motif.Host.PanGloss.BatchInvocationEvidence.DigestSource(binding.FwDataPath));
        binding.Validate();
        Assert.False(File.Exists(Path.Combine(_publishedRoot, "WritingSystemStore", newTag + ".ldml")));
    }

    [Fact]
    public void AChangedBaselineFileIsNamedInTheRefusal()
    {
        var published = _baselines.GetCurrent(ProjectWorkspaceKey.Compute(_project))!;
        var binding = DryRunSourceBinding.Capture(published.Token, published.RootDirectory, published.FwDataPath);
        var added = Path.Combine(_publishedRoot, "WritingSystemStore", "ta-Latn.ldml");
        File.WriteAllText(added, "<ldml/>");
        try
        {
            var refusal = Assert.Throws<InvalidDataException>(binding.Validate);
            Assert.Contains("WritingSystemStore/ta-Latn.ldml was added", refusal.Message, StringComparison.Ordinal);
        }
        finally { File.Delete(added); }
    }

    private static string[] DirectoriesUnder(string root) =>
        Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
            .OrderBy(name => name, StringComparer.Ordinal).ToArray();

    private static string ManifestOf(string root) =>
        string.Join(
            "\n",
            Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                .OrderBy(path => path, StringComparer.Ordinal)
                .Select(path => $"{Path.GetRelativePath(root, path).Replace('\\', '/')}:{Sha256Of(path)}"));

    private static string Sha256Of(string path)
    {
        using var sha = SHA256.Create();
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(sha.ComputeHash(stream));
    }

    // Counts real saves and scratch opens so a test can prove how many of each a run actually did.
    private sealed class CountingFwDataProjectLoader : FwDataProjectLoader
    {
        public int SaveCount { get; private set; }
        public int LoadScratchCacheCount { get; private set; }

        public override void Save(LcmCache cache)
        {
            SaveCount++;
            base.Save(cache);
        }

        public override LcmCache LoadScratchCache(PrivateProjectCopy copy, string? templatesFolder = null)
        {
            LoadScratchCacheCount++;
            return base.LoadScratchCache(copy, templatesFolder);
        }
    }
}

/// <summary>
/// Stands in for <see cref="JobRunnerLoop"/> around a directly-constructed <see cref="DryRunJobHandler"/>:
/// claims a job the way the loop's own claim does, then applies any <see cref="JobOutcome"/> the handler
/// returns the way the loop's own <c>Finish</c> does. Every test in this file drives the handler directly
/// rather than through a real loop, so this is what keeps their claim/finish halves honest.
/// </summary>
internal static class DryRunJobTestHarness
{
    public static ClaimedJob Claim(JobRepository jobs, string jobId) =>
        new(jobs, jobs.Transition(jobs.Get(jobId)!, JobStatus.Running));

    public static async Task<JobRecord> RunAndFinishAsync(JobRepository jobs, DryRunJobHandler handler,
        ClaimedJob claim, ProjectLocator project, CancellationToken cancellationToken = default)
    {
        try
        {
            var outcome = await handler.RunAsync(claim, project, cancellationToken).ConfigureAwait(false);
            if (outcome is not null) claim.Transition(outcome.Status, outcome.Category, outcome.ResultJson);
        }
        catch (OperationCanceledException)
        {
            if (!JobStateMachine.IsTerminal(jobs.Get(claim.JobId)!.Status))
                claim.Transition(JobStatus.Cancelled, JobFailureCategory.Cancellation);
        }
        catch (Exception exception)
        {
            if (!JobStateMachine.IsTerminal(jobs.Get(claim.JobId)!.Status))
            {
                // A plain message is not structured JSON; wrap it the way JobRunnerLoop's own detail does.
                claim.Transition(JobStatus.Failed, JobFailureCategory.Unknown,
                    JsonSerializer.Serialize(new { detail = exception.Message }));
            }
        }
        return jobs.Get(claim.JobId)!;
    }
}

/// <summary>
/// Deterministic, no-real-cache tests for scheduling, freshness reporting, and cancellation: everything
/// <see cref="DryRunJobHandler"/> owns that does not require a live <c>LcmCache</c> to prove.
/// </summary>
public sealed class BaselineDryRunSchedulingTests : IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("motif-dryrun-job-");

    public BaselineDryRunSchedulingTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public async Task ConcurrentDryRunJobsForTheSameProjectOpenOnlyOneScratchAtATime()
    {
        using var context = Context("serial");
        using var lanes = new ProjectLaneRegistry(_ => context.Token);
        var lane = lanes.GetOrCreate(context.WorkspaceKey);
        var firstStarted = Signal();
        var releaseFirst = Signal();
        var secondStarted = false;
        var callCount = 0;

        var proposals = new ProposalRepository(context.Database);
        var handler = new DryRunJobHandler(context.Baselines, proposals, lanes, _ => null,
            (_, _) => Task.FromResult<(IReadOnlyCollection<Guid>, DryRunScratch?)>((Array.Empty<Guid>(), null)),
            async (_, _, cancellationToken) =>
            {
                if (Interlocked.Increment(ref callCount) == 1)
                {
                    firstStarted.SetResult();
                    await releaseFirst.Task.WaitAsync(cancellationToken);
                }
                else
                {
                    secondStarted = true;
                }
                return DryRunTestSupport.FakeDryRun();
            });

        var firstJob = context.CreateJob("first");
        var secondJob = context.CreateJob("second");
        var firstClaim = DryRunJobTestHarness.Claim(context.Jobs, firstJob.JobId);
        var secondClaim = DryRunJobTestHarness.Claim(context.Jobs, secondJob.JobId);

        var firstRun = DryRunJobTestHarness.RunAndFinishAsync(context.Jobs, handler, firstClaim, context.Project);
        await Wait.Bound(firstStarted.Task, "the first dry-run job started", TimeSpan.FromSeconds(10));

        var secondRun = DryRunJobTestHarness.RunAndFinishAsync(context.Jobs, handler, secondClaim, context.Project);
        Assert.Equal(1, lane.PendingWorkCount);
        Assert.Equal(JobStatus.WaitingForBaseline, context.Jobs.Get(secondJob.JobId)!.Status);
        Assert.False(secondStarted);

        releaseFirst.SetResult();
        await Wait.Bound(Task.WhenAll(firstRun, secondRun), "both dry-run jobs finished", TimeSpan.FromSeconds(10));

        Assert.True(secondStarted);
        Assert.Equal(JobStatus.CompletedDryRunOnly, context.Jobs.Get(firstJob.JobId)!.Status);
        Assert.Equal(JobStatus.CompletedDryRunOnly, context.Jobs.Get(secondJob.JobId)!.Status);
    }

    [Fact]
    public async Task CurrentWhenTheLiveObservationMatchesTheTokensSessionAndGeneration()
    {
        using var context = Context("current");
        var tracker = new ProjectFreshnessTracker();
        tracker.Register(new LiveProjectObservation("session-a", 5, false, context.Token.SemanticSnapshotDigest));
        var completed = await RunOnce(context, tracker);
        AssertPublishedAndReported(completed, context.Token, "current");
    }

    [Fact]
    public async Task KnownOldAfterAHigherLiveEditGenerationInTheSameHostSession()
    {
        using var context = Context("known-old-generation");
        var tracker = new ProjectFreshnessTracker();
        tracker.Register(new LiveProjectObservation("session-a", 6, false, context.Token.SemanticSnapshotDigest));
        var completed = await RunOnce(context, tracker);
        AssertPublishedAndReported(completed, context.Token, "known-old");
    }

    [Fact]
    public async Task KnownOldWhenANewHostEpochReportsADifferentSavedSemanticDigest()
    {
        using var context = Context("known-old-epoch");
        var tracker = new ProjectFreshnessTracker();
        tracker.Register(new LiveProjectObservation("session-b", 1, false, "sha256:" + new string('f', 64)));
        var completed = await RunOnce(context, tracker);
        AssertPublishedAndReported(completed, context.Token, "known-old");
    }

    [Fact]
    public async Task CurrentnessNotCheckedWhenNoLiveObservationIsRegistered()
    {
        using var context = Context("not-checked");
        var completed = await RunOnce(context, tracker: null);
        AssertPublishedAndReported(completed, context.Token, "currentness-not-checked");
    }

    [Fact]
    public async Task CancellationAfterTheRunButBeforePublicationLeavesNoPartialDryRunRecord()
    {
        using var context = Context("cancel");
        using var lanes = new ProjectLaneRegistry(_ => context.Token);
        using var cts = new CancellationTokenSource();
        var proposals = new ProposalRepository(context.Database);
        var handler = new DryRunJobHandler(context.Baselines, proposals, lanes, _ => null,
            (_, _) => Task.FromResult<(IReadOnlyCollection<Guid>, DryRunScratch?)>((Array.Empty<Guid>(), null)),
            (_, _, _) =>
            {
                var result = DryRunTestSupport.FakeDryRun();
                cts.Cancel();
                return Task.FromResult(result);
            });
        var job = context.CreateJob("cancel");
        var claim = DryRunJobTestHarness.Claim(context.Jobs, job.JobId);

        var completed = await DryRunJobTestHarness.RunAndFinishAsync(
            context.Jobs, handler, claim, context.Project, cts.Token);

        Assert.Equal(JobStatus.Cancelled, completed.Status);
        Assert.False(completed.DryRunPublished);
        Assert.Null(completed.DryRunJson);
    }

    [Fact]
    public async Task DryRunParkedBehindAClosedBarrierReportsWaitingForBaselineAndDoesNotRun()
    {
        using var context = Context("closed-barrier");
        var lanes = new ProjectLaneRegistry(_ => context.Token);
        var lane = lanes.GetOrCreate(context.WorkspaceKey);
        var proposals = new ProposalRepository(context.Database);
        var handler = new DryRunJobHandler(context.Baselines, proposals, lanes, _ => null,
            (_, _) => throw new Xunit.Sdk.XunitException("A parked Dry Run must never read applied ids."),
            (_, _, _) => throw new Xunit.Sdk.XunitException("A parked Dry Run must never run."));

        // Close the barrier exactly as ProjectLaneTests does: a refresh whose capture fails.
        await Wait.Bound(Assert.ThrowsAsync<IOException>(() => lane.EnqueueAsync(ProjectWorkItem.Refresh(
            _ => Task.FromException<BaselineToken>(new IOException("capture failed"))),
            CancellationToken.None)), "the failed refresh closed the barrier");

        var job = context.CreateJob("parked");
        var claim = DryRunJobTestHarness.Claim(context.Jobs, job.JobId);
        var runTask = DryRunJobTestHarness.RunAndFinishAsync(context.Jobs, handler, claim, context.Project);

        Assert.Equal(JobStatus.WaitingForBaseline, context.Jobs.Get(job.JobId)!.Status);
        Assert.Equal(1, lane.PendingWorkCount);
        Assert.False(runTask.IsCompleted);

        // Drain deterministically instead of leaving the parked task to a bare using-dispose race.
        lanes.Dispose();
        await Wait.Bound(runTask, "the parked Dry Run finished");
    }

    [Fact]
    public async Task DryRunReleasedByASuccessfulRefreshProceedsToCompletedDryRunOnly()
    {
        using var context = Context("released-barrier");
        using var lanes = new ProjectLaneRegistry(_ => context.Token);
        var lane = lanes.GetOrCreate(context.WorkspaceKey);
        var proposals = new ProposalRepository(context.Database);
        var handler = new DryRunJobHandler(context.Baselines, proposals, lanes, _ => null,
            (_, _) => Task.FromResult<(IReadOnlyCollection<Guid>, DryRunScratch?)>((Array.Empty<Guid>(), null)),
            (_, _, _) => Task.FromResult(DryRunTestSupport.FakeDryRun()));

        await Wait.Bound(Assert.ThrowsAsync<IOException>(() => lane.EnqueueAsync(ProjectWorkItem.Refresh(
            _ => Task.FromException<BaselineToken>(new IOException("capture failed"))),
            CancellationToken.None)), "the failed refresh closed the barrier");

        var job = context.CreateJob("parked");
        var claim = DryRunJobTestHarness.Claim(context.Jobs, job.JobId);
        var runTask = DryRunJobTestHarness.RunAndFinishAsync(context.Jobs, handler, claim, context.Project);
        Assert.Equal(JobStatus.WaitingForBaseline, context.Jobs.Get(job.JobId)!.Status);

        // Only a successful replacement opens the barrier; this releases the parked Dry Run above.
        await Wait.Bound(lane.EnqueueAsync(ProjectWorkItem.Refresh(_ => Task.FromResult(context.Token)),
            CancellationToken.None), "the successful refresh opened the barrier");

        await Wait.Bound(runTask, "the parked Dry Run finished");

        var completed = context.Jobs.Get(job.JobId)!;
        Assert.Equal(JobStatus.CompletedDryRunOnly, completed.Status);
        Assert.True(completed.DryRunPublished);
        Assert.NotNull(completed.DryRunJson);
    }

    [Fact]
    public async Task RefusesAJobThatIsNotClaimedOrIsTheWrongKindForThisProjectsDryRun()
    {
        using var context = Context("wrong-identity");
        using var lanes = new ProjectLaneRegistry(_ => context.Token);
        var proposals = new ProposalRepository(context.Database);
        var handler = new DryRunJobHandler(context.Baselines, proposals, lanes, _ => null,
            (_, _) => throw new Xunit.Sdk.XunitException("Applied ids must never be read."),
            (_, _, _) => throw new Xunit.Sdk.XunitException("The scratch must never open."));
        var wrongKind = context.Jobs.Create(Guid.NewGuid().ToString("N"), context.WorkspaceKey,
            "baseline-refresh", "{}", "2026-08-24T00:00:00Z");

        // Unclaimed: the loop's own claim is what moves a job to Running before it ever reaches a handler.
        var unclaimed = ClaimedJob.Of(context.Jobs, wrongKind.JobId);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => handler.RunAsync(unclaimed, context.Project, CancellationToken.None));
        Assert.Equal(JobStatus.Queued, context.Jobs.Get(wrongKind.JobId)!.Status);

        // Claimed, but the wrong kind: refused for the reason the name says, not a status mismatch.
        var claimed = DryRunJobTestHarness.Claim(context.Jobs, wrongKind.JobId);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => handler.RunAsync(claimed, context.Project, CancellationToken.None));
        Assert.Equal(JobStatus.Running, context.Jobs.Get(wrongKind.JobId)!.Status);
    }

    [Fact]
    public async Task ParksAtWaitingForBaselineRatherThanFailingWhenNoBaselineHasBeenPublishedForTheProject()
    {
        var project = new ProjectLocator(Path.Combine(_root, "no-baseline.fwdata"), "no-baseline");
        var database = MotifDatabase.OpenOwned(Path.Combine(_root, "no-baseline.motif.db"), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        using var _ = database;
        var jobs = new JobRepository(database);
        var baselines = new BaselineRepository(database);
        using var lanes = new ProjectLaneRegistry(_ => throw new Xunit.Sdk.XunitException("No lane should be created."));
        var proposals = new ProposalRepository(database);
        var handler = new DryRunJobHandler(baselines, proposals, lanes, _ => null,
            (_, _) => throw new Xunit.Sdk.XunitException("Applied ids must never be read."),
            (_, _, _) => throw new Xunit.Sdk.XunitException("The scratch must never open."));
        var job = jobs.Create(Guid.NewGuid().ToString("N"), ProjectWorkspaceKey.Compute(project),
            "dry-run", DryRunTestSupport.CreateDryRunInput(database, null, string.Empty,
                DryRunTestSupport.BuildSetGlossProposalJson(Guid.NewGuid(), "text")),
            "2026-08-24T00:00:00Z");
        var claim = DryRunJobTestHarness.Claim(jobs, job.JobId);

        var outcome = await handler.RunAsync(claim, project, CancellationToken.None);

        // Nothing here ever requeues a parked job, so this is where it actually stays: not failed.
        Assert.Null(outcome);
        Assert.Equal(JobStatus.WaitingForBaseline, jobs.Get(job.JobId)!.Status);
    }

    [Fact]
    public async Task ADryRunOfAProposalTheStoreNoLongerHoldsFailsWithQueueItAgain()
    {
        using var context = Context("gone");
        var job = context.CreateJob("gone");
        var named = DryRunJobInput.Parse(job.InputJson).Proposal;
        var absent = named with { IntentDigest = "sha256:" + new string('0', 64) };
        var missing = context.Jobs.Create(Guid.NewGuid().ToString("N"), context.WorkspaceKey, "dry-run",
            job.InputJson.Replace(named.IntentDigest, absent.IntentDigest, StringComparison.Ordinal),
            "2026-08-23T00:00:00Z");
        using var lanes = new ProjectLaneRegistry(_ => throw new Xunit.Sdk.XunitException("No lane should be created."));
        var handler = new DryRunJobHandler(context.Baselines, new ProposalRepository(context.Database), lanes,
            _ => null,
            (_, _) => throw new Xunit.Sdk.XunitException("Applied ids must never be read."),
            (_, _, _) => throw new Xunit.Sdk.XunitException("The scratch must never open."));
        var claim = DryRunJobTestHarness.Claim(context.Jobs, missing.JobId);

        var outcome = await handler.RunAsync(claim, context.Project, CancellationToken.None);

        Assert.Equal(JobStatus.Failed, outcome!.Status);
        using var result = JsonDocument.Parse(outcome.ResultJson!);
        Assert.Equal("draft.revision-conflict", result.RootElement.GetProperty("code").GetString());
        Assert.Contains("Queue it again", result.RootElement.GetProperty("message").GetString(),
            StringComparison.Ordinal);
    }

    private static async Task<JobRecord> RunOnce(TestContext context, ProjectFreshnessTracker? tracker)
    {
        using var lanes = new ProjectLaneRegistry(_ => context.Token);
        var proposals = new ProposalRepository(context.Database);
        var handler = new DryRunJobHandler(context.Baselines, proposals, lanes,
            key => key == context.WorkspaceKey ? tracker : null,
            (_, _) => Task.FromResult<(IReadOnlyCollection<Guid>, DryRunScratch?)>((Array.Empty<Guid>(), null)),
            (_, _, _) => Task.FromResult(DryRunTestSupport.FakeDryRun()));
        var job = context.CreateJob("run");
        var claim = DryRunJobTestHarness.Claim(context.Jobs, job.JobId);

        return await DryRunJobTestHarness.RunAndFinishAsync(context.Jobs, handler, claim, context.Project);
    }

    private static void AssertPublishedAndReported(JobRecord completed, BaselineToken token, string expectedFreshness)
    {
        Assert.Equal(JobStatus.CompletedDryRunOnly, completed.Status);
        Assert.True(completed.DryRunPublished);
        Assert.NotNull(completed.DryRunJson);
        Assert.NotNull(completed.ResultJson);
        JsonAssert.HasMember(completed.ResultJson!, "freshness", expectedFreshness);
        JsonAssert.HasMember(completed.ResultJson!, "capturedUtc", token.CapturedUtc.ToString());
        Assert.Contains(token.BundleDigest, completed.ResultJson!, StringComparison.Ordinal);
    }

    private TestContext Context(string name)
    {
        var project = new ProjectLocator(Path.Combine(_root, name + ".fwdata"), name);
        var database = MotifDatabase.OpenOwned(Path.Combine(_root, name + ".motif.db"), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        var jobs = new JobRepository(database);
        var baselines = new BaselineRepository(database);
        var workspaceKey = ProjectWorkspaceKey.Compute(project);
        var token = new BaselineToken(name, "sha256:" + new string('a', 64), "1",
            "2026-08-24T00:00:00Z", "sha256:" + new string('b', 64), "session-a", 5);
        var publishedRoot = Path.Combine(_root, name + "-published");
        Directory.CreateDirectory(publishedRoot);
        var baselinePath = Path.Combine(publishedRoot, "project.fwdata");
        File.WriteAllText(baselinePath, "baseline fixture bytes");
        baselines.Record(workspaceKey,
            new BaselinePublication(publishedRoot, baselinePath, token),
            DateTimeOffset.Parse("2026-08-24T00:00:00Z"), DateTimeOffset.Parse("2026-08-24T00:00:00Z"), TestTextWords.Empty);
        return new TestContext(project, database, jobs, baselines, token, workspaceKey);
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed record TestContext(ProjectLocator Project, MotifDatabase Database, JobRepository Jobs,
        BaselineRepository Baselines, BaselineToken Token, string WorkspaceKey) : IDisposable
    {
        public JobRecord CreateJob(string label) => Jobs.Create(Guid.NewGuid().ToString("N"), WorkspaceKey,
            "dry-run", DryRunTestSupport.CreateDryRunInput(Database, null, WorkspaceKey,
                DryRunTestSupport.BuildSetGlossProposalJson(Guid.NewGuid(), label)), "2026-08-24T00:00:00Z");

        public void Dispose() => Database.Dispose();
    }
}

internal static class DryRunTestSupport
{
    public static string CreateDryRunInput(MotifDatabase database, BaselineRepository? baselines, string workspaceKey, string proposalJson)
    {
        DryRunSourceBinding? source = null;
        var current = baselines?.GetCurrent(workspaceKey);
        if (current is not null && File.Exists(current.FwDataPath))
            source = DryRunSourceBinding.Capture(current.Token, current.RootDirectory, current.FwDataPath);
        return JsonSerializer.Serialize(new DryRunJobInput(DryRunJobInput.CurrentSchemaVersion,
            StoredProposalRevision.Save(database, proposalJson), [], source),
            SIL.Motif.Contract.MotifJson.CreateOptions());
    }

    public static string BuildSetGlossProposalJson(Guid targetId, string text)
    {
        var afterJson = JsonSerializer.Serialize(new { ws = "en", text });
        var proposalId = CanonicalId.Mint().Value;
        var operationId = CanonicalId.Mint().Value;
        var target = CanonicalId.FromGuid(targetId).Value;
        return $$"""
            {
              "contractVersions": {"lexical": "1.0"},
              "proposalId": "{{proposalId}}",
              "operations": [
                {
                  "operationId": "{{operationId}}",
                  "kind": "lexical/lexSense/setGloss",
                  "target": "{{target}}",
                  "after": {{afterJson}}
                }
              ]
            }
            """;
    }

    public static DryRunModel FakeDryRun()
    {
        var effectDigest = "sha256:" + new string('c', 64);
        var intentDigest = "sha256:" + new string('d', 64);
        var footprintDigest = "sha256:" + new string('e', 64);
        return new DryRunModel(intentDigest, "fake baseline note", Array.Empty<ExpectedEffect>(), effectDigest,
            new SIL.Motif.Model.DryRun.BoundDryRunAnchor(intentDigest, footprintDigest, effectDigest,
                "1.0.0.0", "1.0.0.0", "1", "20260824T000000Z"));
    }
}
