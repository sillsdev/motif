using SIL.Motif.Host;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.Installation;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Worker;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Scheduling;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands;

/// <summary>Where a command runs the job it creates: the managed root and the parser its Trial uses.</summary>
public sealed record InCommandRun(string Root, string? ParserPath);

/// <summary>
/// Runs a Trial or Dry Run inside the command that asked for it. The job is created already claimed, so no
/// runner takes it, and it has ended by the time the call returns. The caller reads its result as it would any
/// finished job.
/// </summary>
public static class InCommandJobs
{
    /// <summary>Queues and runs a Trial of <paramref name="request"/> as <see cref="TrialWorkflow"/> queues it.</summary>
    /// <param name="request">What to try.</param>
    /// <param name="run">Where the Trial runs.</param>
    /// <param name="mode">What a missing Baseline does.</param>
    /// <param name="cancellationToken">Stops the parse; words the parser had written are kept.</param>
    /// <param name="onQueued">Told what the Trial froze, before it starts to parse.</param>
    /// <param name="onProgress">Told what queuing is doing.</param>
    public static CommandOutcome<TrialEnqueued> Trial(EnqueueTrialRequest request, InCommandRun run,
        BaselineMode mode, CancellationToken cancellationToken, Action<TrialEnqueued>? onQueued = null,
        Action<string>? onProgress = null) =>
        // A request that could never run says so before the missing parser does.
        TrialAffectedFreeze.ScopeOf(request) is { Succeeded: false } unknownScope
            ? CommandOutcome<TrialEnqueued>.Refused(unknownScope.Refusal!)
            : run.ParserPath is null
            ? CommandOutcome<TrialEnqueued>.Refused(new Refusal(RefusalCodes.JobParserUnavailable,
                FailureReason.Refused, PanGlossExecutable.NotFoundMessage))
            : RunTrial(request, run, mode, cancellationToken, onQueued, onProgress);

    private static CommandOutcome<TrialEnqueued> RunTrial(EnqueueTrialRequest request, InCommandRun run,
        BaselineMode mode, CancellationToken cancellationToken, Action<TrialEnqueued>? onQueued,
        Action<string>? onProgress)
    {
        // Held until the job ends: both sides run the installed parser an update replaces.
        using var update = MotifUpdateGate.TryAcquire();
        if (update is null) return UpdateInProgress<TrialEnqueued>("Trial");
        // Both sides of a command's own Trial wait for the parser as long as a job does.
        using var patience = PanGlossSlotWait.Waiter == PanGlossWaiter.Command ? PanGlossSlotWait.WaitAsJob() : null;
        return Run<TrialEnqueued>(request.FwDataPath, request.ProductVersion, run,
            claim => TrialWorkflow.Enqueue(request with { Claim = claim, NoBackground = true }, run.Root,
                run.ParserPath!, mode, cancellationToken, onProgress: onProgress),
            onQueued, cancellationToken);
    }

    /// <summary>
    /// Shares one Baseline load between a job's report and the answer its command gives, until disposed. Only the load
    /// is shared: whether the saved project is still that Baseline is decided by the answer's own read, after the job.
    /// </summary>
    public static IDisposable ShareBaselineLoad() => BaselineReadScope.Begin();

    /// <summary>
    /// Starts counting the finished words kept for a rerun. The answer it returns is how many words have been
    /// added since, which is 0 when the parser was stopped before it wrote any.
    /// </summary>
    public static Func<int> CountWordsKeptFrom(string fwDataPath)
    {
        var full = MachineScope.FullPath(fwDataPath);
        var folder = MotifDataPaths.ParseResume(ProjectDatabaseCatalog.DatabasePathFor(
            new ProjectLocator(full, Path.GetFileNameWithoutExtension(full))));
        var before = ParseResumeStore.KeptWords(folder);
        return () => ParseResumeStore.KeptWords(folder).Except(before).Select(kept => kept.Word)
            .Distinct(StringComparer.Ordinal).Count();
    }

    /// <summary>Queues and runs a Dry Run of <paramref name="request"/>, first capturing a Baseline if there is none.</summary>
    public static CommandOutcome<JobEnqueuedResponse> DryRun(EnqueueDryRunRequest request, InCommandRun run,
        CancellationToken cancellationToken, Action<JobEnqueuedResponse>? onQueued = null)
    {
        using var update = MotifUpdateGate.TryAcquire();
        if (update is null) return UpdateInProgress<JobEnqueuedResponse>("Dry Run");
        // A Dry Run without a Baseline would park, and nothing would come back for it.
        CommandOutcome<BaselineCaptureResponse> baseline;
        try
        {
            baseline = ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, project) =>
            {
                var baselines = new BaselineRepository(database);
                var key = ProjectWorkspaceKey.Compute(project);
                return baselines.GetCurrentPublished(key) is null
                    ? Assess.AssessCommand.EnsureBaseline(request.FwDataPath, run.Root, project, key, baselines,
                        noBackground: true, cancellationToken: cancellationToken)
                    : CommandOutcome<BaselineCaptureResponse>.Success(null!);
            });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return CommandOutcome<JobEnqueuedResponse>.Refused(new Refusal(RefusalCodes.AssessmentCancelled,
                FailureReason.Cancelled, "The Dry Run was cancelled while it captured a Baseline. Run it again."));
        }
        return !baseline.Succeeded
            ? CommandOutcome<JobEnqueuedResponse>.Refused(baseline.Refusal!)
            : Run<JobEnqueuedResponse>(request.FwDataPath, request.ProductVersion, run,
                claim => JobCommands.EnqueueDryRun(request with { Claim = claim, NoBackground = true }),
                onQueued, cancellationToken);
    }

    /// <summary>
    /// Whether a cancelled command is to report a cancellation rather than the job's result: the job was never
    /// queued, or its stored status is not a finished one. A status that cannot be read is left to the wait.
    /// </summary>
    public static bool StoppedBeforeFinishing(string fwDataPath, string productVersion, string? jobId,
        CancellationToken cancellationToken)
    {
        if (!cancellationToken.IsCancellationRequested) return false;
        if (jobId is null) return true;
        return JobCommands.Show(new ShowJobRequest(fwDataPath, jobId, productVersion)).Value?.Status is { } status &&
            (status is JobStatus.Cancelled or JobStatus.Interrupted || !JobStateMachine.IsTerminal(status));
    }

    private static CommandOutcome<T> UpdateInProgress<T>(string what) where T : class =>
        CommandOutcome<T>.Refused(new Refusal(RefusalCodes.TrialUpdateInProgress, FailureReason.Busy,
            "Motif is installing an update. Try the " + what + " again in a moment."));

    /// <summary>
    /// Runs one job here: <paramref name="create"/> records it with the claim it is given, and the job's handler
    /// then runs in this process. A job <paramref name="create"/> records as already ended is left as it is.
    /// </summary>
    internal static CommandOutcome<T> Run<T>(string fwDataPath, string productVersion, InCommandRun run,
        Func<InCommandClaim, CommandOutcome<T>> create, Action<T>? onCreated,
        CancellationToken cancellationToken) where T : class
    {
        using var claim = new InCommandClaim(CanonicalId.Mint("job/").Value);
        var full = MachineScope.FullPath(fwDataPath);
        var project = new ProjectLocator(full, Path.GetFileNameWithoutExtension(full));
        // Held before the row exists, so no reader sees it unowned; disposal covers a job the loop never ran.
        using var execution = JobClaims.ExecutionLock(
            MachineScope.FullPath(ProjectDatabaseCatalog.DatabasePathFor(project)), claim.JobId);
        if (!execution.TryAcquire())
            throw new InvalidOperationException("The new job's execution lock is already held.");
        var finished = false;
        try
        {
            var created = create(claim);
            if (!created.Succeeded) return created;
            onCreated?.Invoke(created.Value!);
            if (claim.Claimed is not { } claimed) return created;
            // Nothing loaded while queuing is held through the parse.
            BaselineReadScope.ReleaseActiveCache();
            var ran = ProjectStoreCommand.Run(fwDataPath, productVersion, (database, located) =>
            {
                Execute(database, located, run, claim, claimed, execution, cancellationToken);
                return created;
            });
            finished = ran.Succeeded;
            return ran.Succeeded ? created : ran;
        }
        finally
        {
            if (!finished && claim.Claimed is not null) EndUnfinished(fwDataPath, productVersion, claim.JobId);
        }
    }

    // Best effort: a failure to write this must not replace the failure that brought us here.
    private static void EndUnfinished(string fwDataPath, string productVersion, string jobId)
    {
        try
        {
            ProjectStoreCommand.Run(fwDataPath, productVersion, (database, _) =>
            {
                var jobs = new JobRepository(database);
                if (jobs.Get(jobId) is { } left && !JobStateMachine.IsTerminal(left.Status))
                    jobs.Transition(left.JobId,
                        left.CancellationRequested ? JobStatus.Cancelled : JobStatus.Failed, left.Version,
                        left.CancellationRequested ? JobFailureCategory.Cancellation : JobFailureCategory.Unknown,
                        "{\"detail\":\"The command that queued this job failed before it finished it.\"}");
                return CommandOutcome<JobEnqueuedResponse>.Success(null!);
            });
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException
            or Microsoft.Data.Sqlite.SqliteException)
        {
            System.Diagnostics.Trace.TraceWarning("Job {0} not ended: {1}", jobId, exception.Message);
        }
    }

    private static void Execute(SIL.Motif.Host.Store.MotifDatabase database, ProjectLocator project,
        InCommandRun run, InCommandClaim claim, JobRecord claimed, SIL.Motif.Host.PanGloss.WorkerMutexOwner execution,
        CancellationToken cancellationToken)
    {
        var workspaceKey = ProjectWorkspaceKey.Compute(project);
        var baselines = new BaselineRepository(database);
        var options = new RunnerOptions
        {
            Root = run.Root,
            ParserPath = run.ParserPath,
            Lease = InCommandClaim.Lease,
        };
        using var lanes = new ProjectLaneRegistry(key => baselines.GetCurrent(key)?.Token ??
            throw new InvalidOperationException("The project has no Baseline to order work against."));
        using var invoker = new PanGlossInvoker(run.ParserPath);
        var loop = ProjectJobHandlers.CreateLoop(database, baselines, workspaceKey, project, options, invoker,
            claim.OwnerId, lanes, defaultChecks: null, claim);
        loop.RunClaimedAsync(claimed, execution, cancellationToken).GetAwaiter().GetResult();

        // Nothing comes back for a job its handler parked, so it ends here.
        var jobs = new JobRepository(database);
        if (jobs.Get(claim.JobId) is { } left && !JobStateMachine.IsTerminal(left.Status))
            jobs.Transition(left.JobId, JobStatus.Failed, left.Version, JobFailureCategory.Unknown,
                "{\"detail\":\"The job could not run: the project has no Baseline. Run `baseline capture`, then try again.\"}");
    }
}
