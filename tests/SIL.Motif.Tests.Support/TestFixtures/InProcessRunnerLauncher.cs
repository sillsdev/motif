using SIL.Motif.Commands;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host.Output;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Worker;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Scheduling;

namespace SIL.Motif.Tests.TestFixtures;

/// <summary>
/// Drains one project's queue inside the test process, through the handlers the runner process builds
/// (<see cref="ProjectJobHandlers"/>): Dry Runs, Baseline refreshes, and Trials with
/// <see cref="JobRunnerLaunchOptions.ParserPath"/>. By default it never records a Baseline of its own; a Dry Run
/// queued before one exists parks, as it does between runner sweeps. Pass <c>reconcileParkedJobs: true</c> to
/// run <see cref="WorkerRuntime.ReconcileParkedJobs(string, JobRepository, BaselineRepository, DateTimeOffset, Func{IReadOnlyList{Contract.Jobs.JobRecord}}?)"/>
/// between drain passes so parked Dry Runs and Trials trigger automatic Baseline refresh as the daemon does.
/// Deferred <c>RetryInfrastructure</c> retries (whose <c>NotBeforeUtc</c> is in the future) are not waited for;
/// the drain exits once no due job remains.
/// </summary>
/// <remarks>
/// <see cref="Start"/> returns at once and drains in the background, as starting a runner process does, so
/// the caller reaches its own wait and can cancel it or time out. A cancellation request reaches a running
/// job through the loop's heartbeat, every third of <see cref="JobRunnerLaunchOptions.Lease"/>. Drains run
/// one at a time. The owner awaits <see cref="WhenIdleAsync"/> or disposes the launcher before deleting the
/// project, which also surfaces any exception a drain threw.
/// </remarks>
public sealed class InProcessRunnerLauncher : IJobRunnerLauncher, IAsyncDisposable
{
    private readonly CancellationTokenSource _stopping = new();
    private readonly SemaphoreSlim _oneDrainAtATime = new(1, 1);
    private readonly List<Task> _drains = [];
    private readonly object _drainsLock = new();
    private readonly bool _reconcileParkedJobs;

    public InProcessRunnerLauncher(JobRunnerLaunchOptions options, bool reconcileParkedJobs = false)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Root);
        Options = options;
        _reconcileParkedJobs = reconcileParkedJobs;
    }

    public JobRunnerLaunchOptions Options { get; }

    public void Start(string projectPath, Action<string>? reportWarning = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectPath);
        var full = Path.GetFullPath(projectPath);
        var drain = Task.Run(() => DrainAsync(full, _stopping.Token));
        lock (_drainsLock) _drains.Add(drain);
    }

    /// <summary>Completes when every drain started so far has finished, rethrowing what any of them threw.</summary>
    public Task WhenIdleAsync()
    {
        Task[] drains;
        lock (_drainsLock) drains = [.. _drains];
        return Task.WhenAll(drains);
    }

    /// <summary>Cancels the running job, if any, and waits for every drain to finish.</summary>
    public async ValueTask DisposeAsync()
    {
        _stopping.Cancel();
        try
        {
            await WhenIdleAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task DrainAsync(string projectPath, CancellationToken stopping)
    {
        await _oneDrainAtATime.WaitAsync(stopping).ConfigureAwait(false);
        try
        {
            // The command that started this drain may close its notice scope while the drain still runs.
            using var notices = InvocationOutput.Begin(TextWriter.Null, NoticeMode.Text);
            var project = new ProjectLocator(projectPath, Path.GetFileNameWithoutExtension(projectPath));
            var workspaceKey = ProjectWorkspaceKey.Compute(project);
            var runner = new RunnerOptions
            {
                Root = Options.Root,
                ParserPath = Options.ParserPath,
                Lease = Options.Lease ?? TimeSpan.FromMinutes(1),
            };

            using var database = ProjectMotifDatabase.Open(projectPath);
            var baselines = new BaselineRepository(database);
            using var lanes = new ProjectLaneRegistry(key => baselines.GetCurrent(key)?.Token ??
                throw new InvalidOperationException("The project has no Baseline to order work against."));
            using var invoker = new PanGlossInvoker(Options.ParserPath);
            var loop = ProjectJobHandlers.CreateLoop(database, baselines, workspaceKey, project, runner, invoker,
                "in-process-runner", lanes);
            if (!_reconcileParkedJobs)
            {
                await loop.RunUntilIdleAsync(stopping).ConfigureAwait(false);
                return;
            }
            var jobs = new JobRepository(database);
            const int maxReconcilePasses = 16;
            var pass = 0;
            for (; pass < maxReconcilePasses && !stopping.IsCancellationRequested; pass++)
            {
                WorkerRuntime.ReconcileParkedJobs(workspaceKey, jobs, baselines, DateTimeOffset.UtcNow);
                if (loop.PeekHead() is null) break;
                await loop.RunUntilIdleAsync(stopping).ConfigureAwait(false);
            }
            if (pass == maxReconcilePasses && !stopping.IsCancellationRequested && loop.PeekHead() is not null)
                throw new InvalidOperationException(
                    $"In-process runner did not settle parked jobs within {maxReconcilePasses} reconcile passes for '{projectPath}'.");
        }
        finally
        {
            _oneDrainAtATime.Release();
        }
    }
}
