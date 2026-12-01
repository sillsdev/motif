using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host.Store;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Worker;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Scheduling;

namespace SIL.Motif.Tests.Worker;

/// <summary>Runs one sweep the way the runner does, then waits for the job it started to end.</summary>
internal static class SweepRun
{
    public static async Task<WorkerRuntime.SweepOutcome> ToEndAsync(KnownProjectRegistry knownProjects,
        ProjectRuntimeRegistry runtimes, ProjectLaneRegistry lanes, RunnerOptions options, IPanGlossInvoker invoker,
        string ownerId, CancellationToken cancellationToken, WorkerRuntime.SweepActivity? activity = null,
        Func<JobRecord, CancellationToken, Task>? runClaimedAsync = null, Func<Task>? scannedAsync = null,
        Func<ProjectRuntime, IReadOnlyList<JobRecord>>? listActive = null, Action<string>? reportWarning = null,
        Func<string, bool>? releaseStore = null)
    {
        var running = new WorkerRuntime.RunningJobs();
        var outcome = await WorkerRuntime.SweepOnceAsync(knownProjects, runtimes, lanes, options, invoker, ownerId,
            cancellationToken, running, activity, runClaimedAsync, scannedAsync, listActive, reportWarning,
            releaseStore).ConfigureAwait(false);
        await running.WhenAllAsync().ConfigureAwait(false);
        return outcome;
    }
}
