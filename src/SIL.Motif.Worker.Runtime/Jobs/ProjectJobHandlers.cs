using SIL.Motif.Host;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Preferences;
using SIL.Motif.Host.Store;
using SIL.Motif.Runner.AppliedLog;
using SIL.Motif.Runner.DryRun;
using SIL.Motif.Worker.Assess;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Scheduling;
using SIL.Motif.Worker.Store;
using SIL.Motif.Worker.Parsimony;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Runtime.Review;

namespace SIL.Motif.Worker.Jobs;

/// <summary>
/// The handlers one project's claimed jobs are dispatched to, including Baseline, Dry Run, Trial, and Parsimony work.
/// </summary>
public static class ProjectJobHandlers
{
    /// <summary>The job kind that republishes a project's Baseline.</summary>
    public const string BaselineRefreshKind = "baseline-refresh";

    /// <summary>The job kind that evaluates a finalized Proposal against the Baseline.</summary>
    public const string DryRunKind = "dry-run";

    /// <summary>The job kind that measures a Parsimony Report from the current Baseline.</summary>
    public const string ParsimonyKind = ParsimonyJobHandler.JobKind;

    /// <summary>
    /// Queues the Baseline-side prebuild the automatic Parsimony job will reuse when a Dry Run starts (the fallback
    /// for a Baseline captured before the prebuild existed), then runs the Dry Run. The queueing is advisory: a store or file error never fails the Dry Run, and the
    /// automatic job builds its own Baseline side when none is stored.
    /// </summary>
    internal static JobRunnerLoop.Handler WithBaselineBundlePrebuild(JobRunnerLoop.Handler dryRun, Action enqueue,
        Func<ClaimedJob, bool>? foregroundOnly = null) =>
        (job, token) =>
        {
            try { if (foregroundOnly?.Invoke(job) != true) enqueue(); }
            catch (Exception exception) when (exception is Microsoft.Data.Sqlite.SqliteException or IOException or
                                                  InvalidOperationException) { }
            return dryRun(job, token);
        };

    /// <summary>
    /// Queues the Baseline-side prebuild as soon as a Capture (Baseline refresh) completes, so it runs while the owner
    /// composes and reads, not ahead of the Trial. Advisory in the same way as <see cref="WithBaselineBundlePrebuild"/>.
    /// </summary>
    internal static JobRunnerLoop.Handler WithBaselineBundlePrebuildAfter(JobRunnerLoop.Handler capture, Action enqueue) =>
        async (job, token) =>
        {
            var outcome = await capture(job, token).ConfigureAwait(false);
            if (outcome is null || outcome.Status == JobStatus.Completed)
            {
                try { enqueue(); }
                catch (Exception exception) when (exception is Microsoft.Data.Sqlite.SqliteException or IOException or
                                                      InvalidOperationException) { }
            }
            return outcome;
        };

    /// <summary>Builds the loop that claims and runs one project's queued jobs.</summary>
    /// <param name="database">The project's opened Motif store.</param>
    /// <param name="baselines">The store's Baseline repository.</param>
    /// <param name="workspaceKey">The project's workspace key.</param>
    /// <param name="project">The FieldWorks project the jobs belong to.</param>
    /// <param name="options">
    /// The runner's root, which receives refreshed Baselines and the statistics cache, its parser, which
    /// decides whether Trials run at all, and its lease.
    /// </param>
    /// <param name="invoker">The parser invoker a Trial's Assessment runs through.</param>
    /// <param name="ownerId">The owner recorded on every claim.</param>
    /// <param name="lanes">The per-project lanes that order work against the current Baseline.</param>
    /// <param name="defaultChecks">
    /// The per-user Default proposal checks a Trial's grammar check follows, or null for the installed user's.
    /// </param>
    public static JobRunnerLoop CreateLoop(MotifDatabase database, BaselineRepository baselines,
        string workspaceKey, ProjectLocator project, RunnerOptions options, IPanGlossInvoker invoker,
        string ownerId, ProjectLaneRegistry lanes, IDefaultProposalChecksStore? defaultChecks = null)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(baselines);
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(invoker);
        ArgumentNullException.ThrowIfNull(lanes);
        // A foreground Dry Run or Trial is waiting: reconciling now would commit jobs after it returns.
        var foreground = HasActiveForegroundJob(database, workspaceKey);
        if (!foreground) _ = SIL.Motif.Worker.Sources.SourceIndexRefresh.Reconcile(database);
        var publish = new BaselineRefresh(baselines, options.Root);
        var refresh = new BaselineRefreshJobHandler(
            new BaselineRefreshBarrier(publish.LoadProject, publish.Release),
            (cache, token) => publish.RefreshAsync(cache, project, token));
        var proposals = new ProposalRepository(database);
        DryRunJobHandler? running = null;
        var dryRun = new DryRunJobHandler(baselines, proposals, lanes, _ => null,
            (fwDataPath, _) =>
            {
                // One open of the published Baseline: peeked here for the applied log, consumed later to run.
                var scratch = new BaselineScratchFactory().OpenSingleUse(fwDataPath);
                var appliedProposalIds = ProjectAppliedLog.ReadAll(scratch.PeekCache())
                    .Select(entry => entry.ProposalId).ToArray();
                return Task.FromResult<(IReadOnlyCollection<Guid>, DryRunScratch?)>((appliedProposalIds, scratch));
            },
            (scratch, plan, _) => Task.FromResult(ProposalDryRunner.Run(scratch!, plan,
                plan.Requested.Operations.Any(op => op.Kind == SIL.Motif.Runner.Operations.LexEntryMergeOperationKinds.Merge)
                    ? BaselineParseUseReader.Read(database, baselines, workspaceKey, running!.MeasuredToken!) : null)));
        running = dryRun;

        void enqueuePrebuild()
        {
            if (baselines.GetCurrentPublished(workspaceKey)?.Token is { } current)
                _ = ParsimonyAutoRun.EnqueueBaselineBundle(database, workspaceKey, current, options.ParserPath);
        }

        var handlers = new Dictionary<string, JobRunnerLoop.Handler>(StringComparer.Ordinal)
        {
            [SIL.Motif.Worker.Sources.SourceIndexRefresh.JobKind] = (_, token) =>
                Task.FromResult<JobOutcome?>(SIL.Motif.Worker.Sources.SourceIndexRefresh.Run(database, token)),
            [BaselineRefreshKind] = WithBaselineBundlePrebuildAfter((_, token) => refresh.RunAsync(project, token),
                enqueuePrebuild),
            [DryRunKind] = WithBaselineBundlePrebuild((job, token) => dryRun.RunAsync(job, project, token),
                enqueuePrebuild, job => IsForeground(job.Job.InputJson)),
            [ParsimonyKind] = (job, token) => new ParsimonyJobHandler(database, baselines, workspaceKey,
                project, options, invoker).RunAsync(job, token),
            [PhonologyCheckJobHandler.JobKind] = (job, token) =>
                new PhonologyCheckJobHandler(database, baselines, workspaceKey, invoker).RunAsync(job, token),
            [ParsimonyCandidateEvidenceBuilder.JobKind] = (job, token) =>
                new ParsimonyCandidateEvidenceBuilder(database, workspaceKey, project, options, invoker, lanes)
                    .RunAsync(job, token),
        };

        var interruptedLedgers = new System.Collections.Concurrent.ConcurrentDictionary<string, TrialReviewLedger>(StringComparer.Ordinal);
        var publishOomJobs = new System.Collections.Concurrent.ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        if (TryBuildTrialHandler(database, baselines, proposals, lanes, project, options, invoker,
                defaultChecks ?? FileDefaultProposalChecksStore.ForInstallation()) is { } trial)
        {
            trial.AfterCommit = (claim, baseline) =>
            {
                if (IsForeground(claim.Job.InputJson)) return;
                _ = ParsimonyAutoRun.Enqueue(database, claim.Job, baseline, retryFailed: true);
            };
            trial.AfterInterrupted = ledger => interruptedLedgers[ledger.JobId] = ledger;
            trial.AfterPublishFailed = (jobId, exception) =>
            {
                if (exception is OutOfMemoryException) publishOomJobs[jobId] = 0;
            };
            handlers[TrialJobHandler.TrialKind] = (job, token) => trial.RunAsync(job, project, token);
            if (!foreground && Reconciled.TryAdd(workspaceKey, 0)) _ = TryReconcile(database, baselines, workspaceKey);
        }

        var loop = new JobRunnerLoop(new JobClaims(database, parserKey: ParserIdentity.KeyOf(options.ParserPath)), workspaceKey, ownerId: ownerId,
            lease: options.Lease, poll: TimeSpan.Zero, handlers: handlers);
        loop.AfterTerminal = async claimed =>
        {
            if (claimed.Kind != TrialJobHandler.TrialKind) return;
            interruptedLedgers.TryRemove(claimed.JobId, out var interruptedLedger);
            if (publishOomJobs.TryRemove(claimed.JobId, out _)) return;
            var job = new JobRepository(database).Get(claimed.JobId);
            if (job is null || !JobStateMachine.IsTerminal(job.Status) || TrialJobInput.Parse(job.InputJson).ReviewInputs is null) return;
            if (new ReviewReportRepository(database).HasReportForJob(job.JobId)) return;
            await new TrialReviewPublisher(database).PublishAsync(new ReviewPublishRequest(job.JobId), interruptedLedger, CancellationToken.None).ConfigureAwait(false);
        };
        loop.AfterExit = claimed =>
        {
            interruptedLedgers.TryRemove(claimed.JobId, out _);
            publishOomJobs.TryRemove(claimed.JobId, out _);
        };
        return loop;
    }

    private static bool HasActiveForegroundJob(MotifDatabase database, string workspaceKey) =>
        new JobRepository(database).ListActive(workspaceKey).Any(job => IsForeground(job.InputJson));

    /// <summary>Whether a queued Dry Run or Trial carries the foreground-only marker, which keeps it from queuing child jobs.</summary>
    internal static bool IsForeground(string inputJson)
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(inputJson);
            return document.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object &&
                document.RootElement.TryGetProperty("noBackground", out var marker) &&
                marker.ValueKind == System.Text.Json.JsonValueKind.True;
        }
        catch (System.Text.Json.JsonException) { return false; }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> Reconciled = new();

    // A runner that stopped between a Trial's commit and its enqueue catches up once per process.
    private static bool TryReconcile(MotifDatabase database, BaselineRepository baselines, string workspaceKey)
    {
        try
        {
            _ = ParsimonyAutoRun.Reconcile(database, workspaceKey, baselines.GetCurrentPublished(workspaceKey)?.Token,
                DateTimeOffset.UtcNow);
            return true;
        }
        catch (Exception exception) when (exception is Microsoft.Data.Sqlite.SqliteException or IOException or
                                              InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>Builds a Trial handler, or null when the parser or root is not usable.</summary>
    private static TrialJobHandler? TryBuildTrialHandler(MotifDatabase database, BaselineRepository baselines,
        ProposalRepository proposals, ProjectLaneRegistry lanes, ProjectLocator project, RunnerOptions options,
        IPanGlossInvoker invoker, IDefaultProposalChecksStore defaultChecks)
    {
        // No executable, no Trial handler: a Trial job would otherwise fail on every attempt.
        if (options.ParserPath is null) return null;
        IAssessorCatalog catalog;
        try
        {
            var ownership = WorkspaceOwnership.Bootstrap(options.Root);
            var cleanupStore = new AssessmentRunStore(ownership, database.FullPath);
            catalog = new AssessorCatalog(new IAssessor[]
            {
                new PanGlossAssessor(cleanupStore, invoker, cleanupStore.ReportCleanup, retainArtifacts: false),
            });
        }
        catch (ArgumentException)
        {
            return null;
        }

        var loader = new FwDataProjectLoader();
        return new TrialJobHandler(baselines, proposals, lanes,
            new ProjectConfigurationReader(), catalog, new AssessmentRepository(database),
            (fwDataPath, scratchRoot, _) =>
            {
                var factory = new ScratchCacheFactory(loader);
                var cache = factory.CreateFromFileCopy(fwDataPath, scratchRoot);
                var scratch = DryRunScratch.Adopt(cache, $"file copy under {scratchRoot}");
                var appliedProposalIds = ProjectAppliedLog.ReadAll(scratch.PeekCache())
                    .Select(entry => entry.ProposalId).ToArray();
                return Task.FromResult<(IReadOnlyCollection<Guid>, DryRunScratch?)>((appliedProposalIds, scratch));
            },
            (scratch, plan, _) => Task.FromResult(ProposalDryRunner.Run(scratch!, plan)),
            (cache, _) =>
            {
                if (cache is null)
                {
                    throw new InvalidOperationException(
                        "A Trial requires a real scratch to prepare a candidate for Assessment.");
                }
                loader.Save(cache);
                var directory = Path.GetDirectoryName(MachineScope.FullPath(cache.ProjectId.Path))!;
                return Task.FromResult(directory);
            }, options.Root, options.ParserPath, (grammarPath, projectName, onAdmissionWait, cancellationToken) =>
                TrialGrammarCheck.RunAsync(invoker, "trial-grammar:" + ProjectWorkspaceKey.Compute(project),
                    defaultChecks.StoredAnalyses, grammarPath, projectName, cancellationToken, onAdmissionWait),
            grammarHealthWithSnapshot: (grammarPath, projectName, snapshotPath, onAdmissionWait, cancellationToken) =>
                TrialGrammarCheck.RunAsync(invoker, "trial-grammar:" + ProjectWorkspaceKey.Compute(project),
                    defaultChecks.StoredAnalyses, grammarPath, projectName, cancellationToken, onAdmissionWait, snapshotPath),
            baselineCheckIdentity: () => BaselineCheckIdentity(options.ParserPath, defaultChecks.StoredAnalyses));
    }

    /// <summary>The parser's bytes (SHA-256) and reported version, plus the stored-analysis setting, a Baseline grammar check was made with.</summary>
    /// <param name="parserPath">The parser executable; the bytes are hashed afresh, so a file replaced in place gets a new identity.</param>
    /// <param name="storedAnalyses">The stored-analysis comparison the check ran with.</param>
    /// <param name="readVersion">Reads the version the executable reports; tests substitute one.</param>
    /// <returns>The identity, or a null identity with the reason when the parser or its version is unavailable, so nothing is reused and the Trial says so.</returns>
    internal static BaselineCheckIdentityResult BaselineCheckIdentity(string? parserPath, StoredAnalysisComparison storedAnalyses,
        Func<string, ParserVersionCheck>? readVersion = null)
    {
        if (parserPath is not { } exe) return new(null, null);
        if (!File.Exists(exe))
            return new(null, ParserExecutableIdentity.ReuseOff("the parser executable was not found", "baseline-check"));
        try
        {
            var check = (readVersion ?? (path => ParserExecutableIdentity.CheckVersion(path, fresh: true)))(exe);
            if (check.Version == "unavailable")
                return new(null, ParserExecutableIdentity.ReuseOff(
                    check.Reason ?? "the parser version is unavailable", "baseline-check"));
            return new($"trial-health|{BatchInvocationEvidence.DigestFile(exe)}|{check.Version}|{storedAnalyses}", null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            SIL.Motif.Host.Assess.AssessorUnavailableException)
        {
            return new(null, ParserExecutableIdentity.ReuseOff(
                "the parser could not be identified: " + exception.Message, "baseline-check"));
        }
    }
}

/// <summary>A Baseline grammar check's identity, or why none could be made (so reuse is off and the Trial says so).</summary>
internal sealed record BaselineCheckIdentityResult(string? Identity, string? ReuseOffReason);
