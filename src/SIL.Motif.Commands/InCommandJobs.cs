using SIL.Motif.Host;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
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
            : Run<TrialEnqueued>(request.FwDataPath, request.ProductVersion, run,
                claim => TrialWorkflow.Enqueue(request with { Claim = claim, NoBackground = true }, run.Root,
                    run.ParserPath, mode, cancellationToken, onProgress: onProgress),
                onQueued, cancellationToken);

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
        CancellationToken cancellationToken)
    {
        // A Dry Run without a Baseline would park, and nothing would come back for it.
        var baseline = ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, project) =>
        {
            var baselines = new BaselineRepository(database);
            var key = ProjectWorkspaceKey.Compute(project);
            return baselines.GetCurrentPublished(key) is null
                ? Assess.AssessCommand.EnsureBaseline(request.FwDataPath, run.Root, project, key, baselines,
                    noBackground: true)
                : CommandOutcome<BaselineCaptureResponse>.Success(null!);
        });
        return !baseline.Succeeded
            ? CommandOutcome<JobEnqueuedResponse>.Refused(baseline.Refusal!)
            : Run<JobEnqueuedResponse>(request.FwDataPath, request.ProductVersion, run,
                claim => JobCommands.EnqueueDryRun(request with { Claim = claim, NoBackground = true }),
                null, cancellationToken);
    }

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
        var created = create(claim);
        if (!created.Succeeded) return created;
        onCreated?.Invoke(created.Value!);
        if (claim.Claimed is not { } claimed) return created;
        var ran = ProjectStoreCommand.Run(fwDataPath, productVersion, (database, located) =>
        {
            Execute(database, located, run, claim, claimed, execution, cancellationToken);
            return created;
        });
        return ran.Succeeded ? created : ran;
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
