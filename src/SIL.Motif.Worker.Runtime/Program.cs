using SIL.Motif.Host;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Installation;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Runner.AppliedLog;
using SIL.Motif.Runner.DryRun;
using SIL.Motif.Worker.Assess;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Parsimony;
using SIL.Motif.Worker.Store;
using SIL.Motif.Host.Output;

namespace SIL.Motif.Worker;

internal static class WorkerRuntime
{
    private const string BaselineRefreshKind = ProjectJobHandlers.BaselineRefreshKind;
    private const string DryRunKind = ProjectJobHandlers.DryRunKind;
    private const string TrialKind = TrialJobHandler.TrialKind;

    /// Matches the bound <see cref="JobRepository.RetryInfrastructure"/> itself applies to any lineage.
    private const int MaxAutomaticBaselineRefreshAttempts = 3;

    private static readonly TimeSpan IdlePollInterval = TimeSpan.FromMilliseconds(200);

    // Short against the idle poll: retirement waits out a sweep in progress, and must land between two.
    private static readonly TimeSpan RetireRetryInterval = TimeSpan.FromMilliseconds(20);

    // Only needs to outlast an exiting owner's own teardown (sub-second); the idle timeout is minutes.
    private static readonly TimeSpan OwnershipRetryWindow = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan OwnershipRetryPoll = TimeSpan.FromMilliseconds(50);

    private static void Warn(string line) => InvocationOutput.Notice(NoticeKinds.Warning, line);

    internal static async Task<int> RunAsync(string[] args)
    {
        // The daemon has no envelope, so its notices stay lines on its own standard error.
        using var notices = InvocationOutput.Begin(Console.Error, NoticeMode.Text);
        RunnerStartLog? log = null;
        try
        {
            var options = RunnerOptions.Read(args);
            log = RunnerStartLog.Open(options.Root);
            log?.Append("start pid " + Environment.ProcessId.ToString() + " root " + options.Root);
            return await RunWorkerAsync(options, log).ConfigureAwait(false);
        }
        catch (OutOfMemoryException exception)
        {
            // Shortage of memory is a refusal, never a sign the store is inconsistent.
            if (log is not null) log.AppendError(exception);
            InvocationOutput.Notice(NoticeKinds.Error, "error: " + exception.Message);
            return FailureEnvelope.ExitCodeFor(FailureReason.Refused);
        }
        catch (Exception exception)
        {
            // Escaped everything: reported and exited, the way the CLI treats an escaped exception.
            log?.AppendError(exception);
            InvocationOutput.Notice(NoticeKinds.Error, "error: " + exception.Message);
            return FailureEnvelope.ExitCodeFor(FailureReason.StoreInconsistent);
        }
    }

    private static async Task<int> RunWorkerAsync(RunnerOptions options, RunnerStartLog? log)
    {
        using var host = JobRunnerHost.ForRoot(options.Root, options.OwnerNamespace);
        var ownership = WorkspaceOwnership.Bootstrap(options.Root);
        var ownerId = "runner-" + Environment.ProcessId.ToString();
        var catalog = new ProjectDatabaseCatalog(MotifSchema.CurrentSchema, MotifProductVersion.Current, options.Root);
        var runtimes = host.CreateRuntimeRegistry(catalog,
            (jobs, _) => new WorkerRecoveryCoordinator(new WorkerRecovery(jobs, ownerId: ownerId),
                new WorkspaceCleaner(ownership)));
        log?.Append("owner " + host.OwnerName + " wake project " + (options.WakeProjectPath ?? "none"));
        if (!await TryAcquireOwnershipWithRetryAsync(host, wakeProjectPath: options.WakeProjectPath,
            extraWaitLimit: options.Lease, reportWarning: line => { log?.Append(line); Warn(line); })
            .ConfigureAwait(false))
        {
            log?.Append("existing runner: " + host.OwnerName);
            Console.WriteLine("existing runner: " + host.OwnerName);
            return 0;
        }
        log?.Append("ownership acquired");

        using var shutdown = new CancellationTokenSource();
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            shutdown.Cancel();
        };
        Console.WriteLine(host.OwnerName);
        RunnerIdentity.Publish(options.Root);
        host.Start();

        using var machine = MachineDatabase.Open(options.Root);
        // One parser queue for the runner's life: every sweep tick reuses it rather than starting another.
        using var invoker = new PanGlossInvoker(options.ParserPath);
        var knownProjects = new KnownProjectRegistry(machine);
        var activity = new SweepActivity();
        var userData = Task.Run(() => MaintainStoresDailyAsync(options.Root, knownProjects, runtimes, shutdown.Token));
        var sweeping = SweepUntilCancelledAsync(knownProjects, runtimes, host.ProjectLanes, options, invoker,
            ownerId, activity, shutdown.Token);

        var lifetime = RunUntilRetiredAsync(new WorkerLifetime(), options.IdleTimeout, activity, shutdown.Token,
            () => MotifUpdateGate.IsWorkerRetirementRequested() || activity.YieldRequested);
        // A sweep that fails, e.g. because the machine database went away, ends the runner now, not at idle.
        await Task.WhenAny(lifetime, sweeping).ConfigureAwait(false);
        shutdown.Cancel();
        await lifetime.ConfigureAwait(false);
        await sweeping.ConfigureAwait(false);
        // A sweep or rewrite that is part way through is not waited for beyond a few seconds.
        await Task.WhenAny(userData, Task.Delay(TimeSpan.FromSeconds(5))).ConfigureAwait(false);
        // Retiring to yield: start the runner for the parser the leftover work is pinned to, then exit.
        if (activity.YieldRequested && activity.Handover is { } handover)
            ParserHandoverLauncher.Start(options, handover, Warn);
        return 0;
    }

    /// <summary>The least time between two store compactions.</summary>
    internal static readonly TimeSpan CompactionInterval = TimeSpan.FromHours(24);

    // A minute: the loop then only checks whether compaction is due.
    private static readonly TimeSpan MaintenancePoll = TimeSpan.FromMinutes(1);

    // Housekeeping off the job path: a sweep when one is due, checked hourly so a long-lived runner sweeps daily.
    private static async Task MaintainStoresDailyAsync(string root, KnownProjectRegistry knownProjects,
        Projects.ProjectRuntimeRegistry runtimes, CancellationToken cancellationToken)
    {
        SweepOrphansAtStart(root, knownProjects, cancellationToken, Warn);
        FinishPendingBaselineReleases(root, knownProjects, runtimes, cancellationToken, Warn);
        while (!cancellationToken.IsCancellationRequested)
        {
            CompactHeldStoresWhenDue(root, knownProjects,
                known => OpenForCompaction(runtimes, known, cancellationToken), cancellationToken,
                Warn);
            try { await Task.Delay(MaintenancePoll, cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>
    /// Removes what a crashed Assess or Trial left in the per-user data folder, once when a runner starts; true when
    /// the sweep ran. Anything a live process holds, and anything a live store names, stays.
    /// </summary>
    internal static bool SweepOrphansAtStart(string root, KnownProjectRegistry knownProjects,
        CancellationToken cancellationToken, Action<string>? report = null)
    {
        try
        {
            var result = new UserDataSweep(root, knownProjects).SweepOrphans(cancellationToken);
            if (result.Trash + result.Staging + result.Sources + result.Runs > 0 || result.Failures.Count > 0)
                report?.Invoke($"orphan sweep: removed {result.Trash} trash, {result.Staging} staging, " +
                    $"{result.Sources} sources, {result.Runs} runs; {result.Failures.Count} failed.");
            return true;
        }
        catch (OperationCanceledException) { return false; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            Microsoft.Data.Sqlite.SqliteException)
        {
            report?.Invoke("orphan sweep failed: " + exception.Message);
            return false;
        }
    }

    /// <summary>
    /// Finishes the Baseline releases that a capture left pending because the project's parse lease was busy, once when
    /// a runner starts. The Trial-evidence rows half of a marker waits for the project's next Assess, Trial or Apply.
    /// </summary>
    internal static void FinishPendingBaselineReleases(string root, KnownProjectRegistry knownProjects,
        Projects.ProjectRuntimeRegistry runtimes, CancellationToken cancellationToken, Action<string>? report = null)
    {
        foreach (var known in knownProjects.List())
        {
            if (cancellationToken.IsCancellationRequested) return;
            try
            {
                var work = PendingRelease.Read(root, known.WorkspaceKey, out _);
                if (work is null || work.BaselineDigests.Count == 0) continue;
                using var hold = OpenForCompaction(runtimes, known, cancellationToken);
                if (hold is null) continue;
                using var lease = Contention.TryAcquireParseLease(hold.Database);
                if (lease is null) continue;
                var result = BaselineSupersede.Release(hold.Database, root, known.WorkspaceKey, work.BaselineDigests,
                    lease, cancellationToken);
                if (result.Pending.Count > 0) continue;
                foreach (var digest in work.BaselineDigests) PendingRelease.Unmark(root, known.WorkspaceKey, digest);
                report?.Invoke($"pending release: removed {result.Baselines} baselines for {known.FullFwDataPath}.");
            }
            catch (OperationCanceledException) { return; }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                Microsoft.Data.Sqlite.SqliteException)
            {
                report?.Invoke("pending release failed for " + known.FullFwDataPath + ": " + exception.Message);
            }
        }
    }

    /// <summary>A store held for compaction: while the lease lives, no sweep can release the store under it.</summary>
    internal sealed record CompactionHold(MotifDatabase Database, IDisposable Lease) : IDisposable
    {
        public void Dispose() => Lease.Dispose();
    }

    // Opens a Known project's store under an operation lease, so release cannot dispose it while it is in use.
    internal static CompactionHold? OpenForCompaction(Projects.ProjectRuntimeRegistry runtimes,
        KnownProjectRecord known, CancellationToken cancellationToken)
    {
        if (!File.Exists(known.FullFwDataPath)) return null;
        var project = new ProjectLocator(known.FullFwDataPath, Path.GetFileNameWithoutExtension(known.FullFwDataPath));
        var runtime = runtimes.GetOrOpenHeld(project, cancellationToken, out var operation);
        return new CompactionHold(runtime.Database, new ActionDisposable(() =>
        {
            operation.Dispose();
            runtimes.TryReleaseIfIdle(runtime.WorkspaceKey);
        }));
    }

    private sealed class ActionDisposable(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }

    internal static void CompactOpenStoresWhenDue(string root, KnownProjectRegistry knownProjects,
        Func<string, MotifDatabase?> openStore, CancellationToken cancellationToken, Action<string>? report = null) =>
        CompactHeldStoresWhenDue(root, knownProjects,
            known => openStore(known.WorkspaceKey) is { } database ? new CompactionHold(database, NoLease.Instance) : null,
            cancellationToken, report);

    private sealed class NoLease : IDisposable
    {
        public static readonly NoLease Instance = new();
        public void Dispose() { }
    }

    // Compaction has its own daily stamp, so a failed or slow sweep does not hold it back.
    internal static void CompactHeldStoresWhenDue(string root, KnownProjectRegistry knownProjects,
        Func<KnownProjectRecord, CompactionHold?> openStore, CancellationToken cancellationToken,
        Action<string>? report = null)
    {
        try
        {
            var stamp = Path.Combine(root, "store-compaction-stamp");
            if (File.Exists(stamp) && DateTime.UtcNow - File.GetLastWriteTimeUtc(stamp) < CompactionInterval) return;
            var visited = CompactOpenStores(knownProjects, openStore, cancellationToken, report);
            if (visited == 0 || cancellationToken.IsCancellationRequested) return;
            File.WriteAllText(stamp, DateTime.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            report?.Invoke("store compaction failed: " + exception.Message);
        }
    }

    // Rewrites stores no parse holds; counts the stores it visited, and a failing store is skipped alone.
    internal static int CompactOpenStores(KnownProjectRegistry knownProjects,
        Func<KnownProjectRecord, CompactionHold?> openStore, CancellationToken cancellationToken,
        Action<string>? report = null)
    {
        var visited = 0;
        foreach (var project in knownProjects.List())
        {
            if (cancellationToken.IsCancellationRequested) break;
            try
            {
                using var hold = openStore(project);
                if (hold is null) continue;
                visited++;
                using var lease = Contention.TryAcquireParseLease(hold.Database);
                if (lease is null) continue;
                if (StoreCompaction.CompactWhenWorthwhile(hold.Database, lease))
                    report?.Invoke("store compaction: rewrote " + hold.Database.FullPath);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                report?.Invoke("store compaction failed for " + project.FullFwDataPath + ": " + exception.Message);
            }
        }
        return visited;
    }

    /// <summary>
    /// Retries the initial handover window, then admits one bounded waiter while the wake project has queued work.
    /// The queue stays in the database; the waiter mutex only limits competing successors to one.
    /// </summary>
    internal static async Task<bool> TryAcquireOwnershipWithRetryAsync(
        JobRunnerHost host, TimeProvider? timeProvider = null, string? wakeProjectPath = null,
        TimeSpan? extraWaitLimit = null, Action<string>? reportWarning = null,
        Func<string, bool>? queuedWorkProbe = null)
    {
        timeProvider ??= TimeProvider.System;
        var extraLimit = extraWaitLimit ?? TimeSpan.FromMinutes(5);
        if (extraLimit <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(extraWaitLimit));
        var started = timeProvider.GetTimestamp();
        WorkerMutexOwner? waiter = null;
        try
        {
            while (true)
            {
                if (host.TryAcquireOwnership()) return true;
                if (timeProvider.GetElapsedTime(started) >= OwnershipRetryWindow)
                {
                    if (wakeProjectPath is null) return false;
                    if (waiter is null)
                    {
                        waiter = new WorkerMutexOwner(MachineScope.WorkerWakeWaiter(host.OwnerName));
                        if (!waiter.TryAcquire()) return false;
                    }
                    if (timeProvider.GetElapsedTime(started) >= OwnershipRetryWindow + extraLimit)
                    {
                        reportWarning?.Invoke("warning: runner wake gave up waiting for ownership while queued work " +
                            "remained for '" + wakeProjectPath + "' after " + extraLimit + ".");
                        return false;
                    }
                    if (!HasQueuedWakeWork(wakeProjectPath, queuedWorkProbe)) return false;
                }
                await Task.Delay(OwnershipRetryPoll, timeProvider).ConfigureAwait(false);
            }
        }
        finally { waiter?.Dispose(); }
    }

    private static bool HasQueuedWakeWork(string wakeProjectPath, Func<string, bool>? queuedWorkProbe)
    {
        try
        {
            if (queuedWorkProbe is not null) return queuedWorkProbe(wakeProjectPath);
            if (!File.Exists(wakeProjectPath)) return false;
            var project = new ProjectLocator(wakeProjectPath, Path.GetFileNameWithoutExtension(wakeProjectPath));
            var catalog = new ProjectDatabaseCatalog(MotifSchema.CurrentSchema, MotifProductVersion.Current);
            using var database = catalog.OpenOwned(project, TimeSpan.FromMilliseconds(100));
            return new JobRepository(database).ListActive().Any(job => job.Status == JobStatus.Queued);
        }
        // A store only `motif open` may upgrade holds no work this worker can run.
        catch (MotifStoreVersionException)
        {
            return false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            MotifStoreLockException)
        {
            return true;
        }
    }

    /// <summary>
    /// Waits out the idle timeout, or an update's request to exit, then retires, unless a sweep found work in the
    /// meantime.
    /// </summary>
    internal static async Task RunUntilRetiredAsync(WorkerLifetime lifetime, TimeSpan idleTimeout,
        SweepActivity activity, CancellationToken shutdown, Func<bool>? retirementRequested = null)
    {
        do
        {
            using var idleWait = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
            var watching = WatchForRetirementRequestAsync(retirementRequested, idleWait, lifetime.Clock);
            await lifetime.RunUntilIdleAsync(idleTimeout, () => activity.HasActiveWork, idleWait.Token)
                .ConfigureAwait(false);
            idleWait.Cancel();
            await watching.ConfigureAwait(false);
            if (shutdown.IsCancellationRequested || await RetireAsync(activity, shutdown, lifetime.Clock).ConfigureAwait(false))
                return;
            // Give an in-progress sweep time to finish before retrying retirement.
            if (retirementRequested?.Invoke() == true)
            {
                try { await Task.Delay(IdlePollInterval, lifetime.Clock, shutdown).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }
        }
        while (true);
    }

    private static async Task WatchForRetirementRequestAsync(Func<bool>? retirementRequested,
        CancellationTokenSource idleWait, TimeProvider clock)
    {
        if (retirementRequested is null) return;
        while (!idleWait.IsCancellationRequested)
        {
            if (retirementRequested())
            {
                idleWait.Cancel();
                return;
            }
            try { await Task.Delay(IdlePollInterval, clock, idleWait.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
    }

    // False when a sweep found work, which restarts the idle timer; a sweep still scanning is only waited out.
    private static async Task<bool> RetireAsync(SweepActivity activity, CancellationToken shutdown, TimeProvider clock)
    {
        while (!activity.TryRetire())
        {
            if (activity.HasActiveWork) return false;
            try { await Task.Delay(RetireRetryInterval, clock, shutdown).ConfigureAwait(false); }
            catch (OperationCanceledException) { return true; }
        }
        return true;
    }

    /// Ticks the sweep back-to-back while jobs keep being found; idles for <see cref="IdlePollInterval"/> when not.
    private static async Task SweepUntilCancelledAsync(KnownProjectRegistry knownProjects,
        Projects.ProjectRuntimeRegistry runtimes, Scheduling.ProjectLaneRegistry lanes, RunnerOptions options,
        IPanGlossInvoker invoker, string ownerId, SweepActivity activity, CancellationToken cancellationToken)
    {
        var running = new RunningJobs();
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                SweepOutcome outcome;
                try
                {
                    outcome = await SweepOnceAsync(knownProjects, runtimes, lanes, options, invoker, ownerId,
                        cancellationToken, running, activity).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                if (outcome.JobId is not null) continue;
                try { await Task.Delay(IdlePollInterval, cancellationToken).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }
        }
        finally
        {
            // A stopping runner lets each running job reach a terminal state before it lets go of its stores.
            await running.WhenAllAsync().ConfigureAwait(false);
        }
    }

    /// <summary>The jobs this runner has claimed and is running now, one per project.</summary>
    /// <remarks>
    /// A project's jobs run one at a time in its lane, but one project's long job must not hold another
    /// project's jobs back, so a sweep starts a claimed job here and goes on to the next project instead of
    /// waiting for it. Pinned by `AProjectsJobIsClaimedWhileAnotherProjectsLongJobRuns`.
    /// </remarks>
    internal sealed class RunningJobs
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, Task> _byProject = new(StringComparer.Ordinal);

        public int Count
        {
            get { lock (_gate) return _byProject.Count; }
        }

        public bool Contains(string workspaceKey)
        {
            lock (_gate) return _byProject.ContainsKey(workspaceKey);
        }

        /// <summary>Runs <paramref name="run"/> as <paramref name="workspaceKey"/>'s job, then frees its slot.</summary>
        public void Start(string workspaceKey, Func<Task> run, Action<string> reportWarning)
        {
            lock (_gate)
            {
                _byProject[workspaceKey] = Task.Run(async () =>
                {
                    try { await run().ConfigureAwait(false); }
                    catch (OperationCanceledException) { }
                    catch (Exception exception)
                    {
                        // Only a failure the job loop could not handle lands here; it no longer ends the runner.
                        reportWarning("warning: a job in project '" + workspaceKey + "' stopped the runner's " +
                            "worker (" + exception.Message + ").");
                    }
                    finally
                    {
                        lock (_gate) _byProject.Remove(workspaceKey);
                    }
                });
            }
        }

        public Task WhenAllAsync()
        {
            Task[] tasks;
            lock (_gate) tasks = _byProject.Values.ToArray();
            return Task.WhenAll(tasks);
        }
    }

    /// <summary>The sweep's own record of whether anything, anywhere, is keeping the runner alive.</summary>
    /// <remarks>
    /// Retiring and sweeping are decided under one lock, so exactly one of them wins, and a runner retires
    /// only between sweeps. Retiring mid-sweep would stop the runner under a job it had just taken, pinned by
    /// `ARunnerThatHasRetiredClaimsNothingSoItsSuccessorCan`; or it would decline a claim after a slow scan,
    /// when the successor its enqueue kicked has already given up on the mutex, pinned by
    /// `ARunnerCannotRetireWhileASweepIsStillScanning`.
    /// </remarks>
    internal sealed class SweepActivity
    {
        private readonly object _gate = new();

        /// Set once this runner's Trial scratch cleanup has read every Known project.
        public bool TrialScratchSwept { get; set; }

        private readonly HashSet<string> _otherVersion = new(StringComparer.Ordinal);

        /// <summary>Records that a project's store is of a version this runner does not read.</summary>
        public void MarkOtherVersion(string projectPath)
        {
            lock (_gate) _otherVersion.Add(projectPath);
        }

        /// <summary>True when the project last failed because its store is of another version.</summary>
        public bool IsOtherVersion(string projectPath)
        {
            lock (_gate) return _otherVersion.Contains(projectPath);
        }

        // Busy until the first sweep says otherwise: a slow first sweep must not let the idle timer expire unseen.
        private bool _hasActiveWork = true;
        private bool _sweeping;
        private bool _retired;
        private bool _yieldToOtherParser;
        private readonly Dictionary<string, int> _consecutiveFailures = new(StringComparer.Ordinal);

        /// A project that has failed this many sweeps running is reported but no longer keeps the runner alive.
        internal const int FailuresBeforeIdle = 3;

        /// Starting delay before retrying a project after a transient sweep failure; doubles up to the cap.
        internal static readonly TimeSpan BaseTransientBackoff = TimeSpan.FromSeconds(2);
        internal static readonly TimeSpan MaxTransientBackoff = TimeSpan.FromMinutes(1);

        private readonly Dictionary<string, string> _permanentFailures = new(StringComparer.Ordinal);
        private readonly Dictionary<string, (int Count, DateTimeOffset NextRetryUtc)> _transientBackoff =
            new(StringComparer.Ordinal);
        private readonly Dictionary<(string Path, string Step, string Message), int> _reportedWarnings = new();

        /// <summary>Records that a project failed this sweep; true while it should still keep the runner alive.</summary>
        public bool PinsRunner(string projectPath, HashSet<string> failedThisSweep)
        {
            lock (_gate)
            {
                if (failedThisSweep.Add(projectPath))
                    _consecutiveFailures[projectPath] = _consecutiveFailures.GetValueOrDefault(projectPath) + 1;
                return _consecutiveFailures[projectPath] < FailuresBeforeIdle;
            }
        }

        /// <summary>True when a project failed permanently with unchanged files or is backing off from a failure.</summary>
        public bool ShouldSkipFailure(string projectPath, string storePath)
        {
            lock (_gate)
            {
                if (_permanentFailures.TryGetValue(projectPath, out var stamp))
                {
                    if (ProjectAndStoreStamp(projectPath, storePath) == stamp) return true;
                    _permanentFailures.Remove(projectPath);
                }
                return _transientBackoff.TryGetValue(projectPath, out var backoff) &&
                    _clock.GetUtcNow() < backoff.NextRetryUtc;
            }
        }

        /// <summary>Records a project sweep failure, applies permanent skip or backoff, and deduplicates warnings.</summary>
        public bool RecordProjectFailure(string projectPath, string step, string storePath, Exception exception,
            HashSet<string> failedThisSweep, Action<string> reportWarning)
        {
            if (StoreProjectMismatch.TryRead(exception, out _, out var registered))
            {
                var stamp = ProjectAndStoreStamp(projectPath, storePath);
                var message = exception.Message;
                bool first;
                lock (_gate)
                {
                    failedThisSweep.Add(projectPath);
                    _transientBackoff.Remove(projectPath);
                    _permanentFailures[projectPath] = stamp;
                    first = RecordWarningLocked(projectPath, step, message);
                }
                if (first)
                    reportWarning("warning: Known project '" + projectPath + "' could not " + step +
                        " (" + message + ", registered to '" + registered +
                        "'). It will not be retried until the project or store file changes.");
                return false;
            }

            TimeSpan delay;
            bool logWarning;
            var text = exception.Message;
            lock (_gate)
            {
                _permanentFailures.Remove(projectPath);
                var count = _transientBackoff.TryGetValue(projectPath, out var existing) ? existing.Count + 1 : 1;
                delay = TransientBackoffDelay(count);
                _transientBackoff[projectPath] = (count, _clock.GetUtcNow() + delay);
                logWarning = RecordWarningLocked(projectPath, step, text);
            }
            if (logWarning)
                reportWarning("warning: Known project '" + projectPath + "' could not " + step +
                    " for this sweep (" + text + "). It will be retried in " +
                    Math.Round(delay.TotalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture) + " s.");
            return PinsRunner(projectPath, failedThisSweep);
        }

        private bool RecordWarningLocked(string path, string step, string message)
        {
            var key = (path, step, message);
            if (_reportedWarnings.TryGetValue(key, out var suppressed))
            {
                _reportedWarnings[key] = suppressed + 1;
                return false;
            }
            _reportedWarnings[key] = 0;
            return true;
        }

        private static TimeSpan TransientBackoffDelay(int failureCount)
        {
            var shift = Math.Clamp(failureCount - 1, 0, 10);
            var seconds = BaseTransientBackoff.TotalSeconds * (1 << shift);
            return TimeSpan.FromSeconds(Math.Min(seconds, MaxTransientBackoff.TotalSeconds));
        }

        private readonly Dictionary<string, (string Stamp, long Tick)> _idleStores = new(StringComparer.Ordinal);
        private readonly TimeSpan _idleRevisit;

        private readonly TimeProvider _clock;

        public SweepActivity(TimeSpan? idleRevisit = null, TimeProvider? clock = null)
        {
            _idleRevisit = idleRevisit ?? TimeSpan.FromSeconds(5);
            _clock = clock ?? TimeProvider.System;
        }

        /// <summary>Notes a store that was just released idle, with the state of its files.</summary>
        public void RememberIdleStore(string storePath)
        {
            var stamp = StoreStamp(storePath);
            lock (_gate) _idleStores[storePath] = (stamp, Environment.TickCount64);
        }

        /// <summary>True while a released store's files are unchanged and it was last visited recently.</summary>
        public bool CanSkipIdleStore(string storePath)
        {
            lock (_gate)
            {
                if (!_idleStores.TryGetValue(storePath, out var seen)) return false;
                if (Environment.TickCount64 - seen.Tick < _idleRevisit.TotalMilliseconds &&
                    StoreStamp(storePath) == seen.Stamp) return true;
                _idleStores.Remove(storePath);
                return false;
            }
        }

        // A file system may not move a stamp for every write, so the list is read again in any case.
        private static readonly TimeSpan KnownProjectsRevisit = TimeSpan.FromSeconds(30);
        private (string Stamp, DateTimeOffset Read, IReadOnlyList<KnownProjectRecord> Projects)? _known;

        // Opening the machine store at every sweep cost an idle runner more than anything else it did.
        public IReadOnlyList<KnownProjectRecord> KnownProjects(string storePath,
            Func<IReadOnlyList<KnownProjectRecord>> list)
        {
            var stamp = StoreStamp(storePath);
            var now = _clock.GetUtcNow();
            if (_known is { } seen && seen.Stamp == stamp && now - seen.Read < KnownProjectsRevisit) return seen.Projects;
            var projects = list();
            _known = (stamp, now, projects);
            return projects;
        }

        // A write to an idle store lands in its file or its write-ahead log, so a change shows in one of the two.
        private static string StoreStamp(string storePath)
        {
            var parts = new List<string>();
            foreach (var path in new[] { storePath, storePath + "-wal" })
            {
                var info = new FileInfo(path);
                parts.Add(info.Exists ? info.Length + "@" + info.LastWriteTimeUtc.Ticks : "-");
            }
            return string.Join("|", parts);
        }

        // Captures project file (including symlink target) and store/WAL so fixed mismatches retry automatically.
        private static string ProjectAndStoreStamp(string projectPath, string storePath)
        {
            var project = new FileInfo(projectPath);
            var link = project.LinkTarget ?? "";
            var self = project.Exists ? project.Length + "@" + project.LastWriteTimeUtc.Ticks + "->" + link : "-";
            return self + "||" + StoreStamp(storePath);
        }

        /// <summary>Starts the count over for every project that did not fail or stay skipped this sweep.</summary>
        public void ForgetRecoveredProjects(HashSet<string> failedThisSweep, HashSet<string>? skippedThisSweep = null,
            Action<string>? reportWarning = null)
        {
            List<string>? summaries = null;
            lock (_gate)
            {
                bool StillFailing(string path) =>
                    failedThisSweep.Contains(path) || (skippedThisSweep?.Contains(path) ?? false);
                foreach (var path in _consecutiveFailures.Keys.Where(path => !StillFailing(path)).ToList())
                    _consecutiveFailures.Remove(path);
                foreach (var path in _permanentFailures.Keys.Where(path => !StillFailing(path)).ToList())
                    _permanentFailures.Remove(path);
                foreach (var path in _transientBackoff.Keys.Where(path => !StillFailing(path)).ToList())
                    _transientBackoff.Remove(path);
                foreach (var entry in _reportedWarnings.Where(pair => !StillFailing(pair.Key.Path)).ToList())
                {
                    _reportedWarnings.Remove(entry.Key);
                    if (entry.Value > 0 && reportWarning is not null)
                    {
                        summaries ??= [];
                        summaries.Add("warning: Known project '" + entry.Key.Path + "' recovered after " +
                            entry.Value + " suppressed duplicate warning(s) (" + entry.Key.Message + ").");
                    }
                }
            }
            if (summaries is not null)
                foreach (var line in summaries) reportWarning!(line);
        }

        public bool HasActiveWork
        {
            get { lock (_gate) return _hasActiveWork; }
        }

        public void Set(bool hasActiveWork)
        {
            lock (_gate) _hasActiveWork = hasActiveWork;
        }

        /// <summary>Commits the runner to exiting, unless a sweep is running or has found work.</summary>
        public bool TryRetire()
        {
            lock (_gate)
            {
                if (_hasActiveWork || _sweeping) return false;
                _retired = true;
                return true;
            }
        }

        /// <summary>Starts a sweep; <see langword="false"/> once the runner has retired.</summary>
        public bool TryBeginSweep()
        {
            lock (_gate)
            {
                if (_retired) return false;
                _sweeping = true;
                return true;
            }
        }

        /// <summary>Ends a sweep with what it found, which is what the idle timer then reads.</summary>
        public void EndSweep(bool hasActiveWork, bool yieldToOtherParser = false, ParserHandover? handover = null)
        {
            lock (_gate)
            {
                _handover = handover;
                _sweeping = false;
                _hasActiveWork = hasActiveWork;
                _yieldToOtherParser = yieldToOtherParser;
            }
        }

        /// <summary>The runner to start when this one yields: the oldest foreign job's startable parser.</summary>
        public ParserHandover? Handover
        {
            get { lock (_gate) return _handover; }
        }

        private ParserHandover? _handover;

        /// <summary>
        /// Whether the last sweep found queued work only for a runner with another parser, and none of its own.
        /// </summary>
        /// <remarks>
        /// The runner then retires at once instead of idling out and starts a runner for that parser, pinned by
        /// `ARunnerWithNoWorkOfItsOwnYieldsToAJobPinnedToAnotherParser`.
        /// </remarks>
        public bool YieldRequested
        {
            get { lock (_gate) return _yieldToOtherParser; }
        }
    }

    /// <summary>
    /// Opens every reachable Known project, reconciles its parked jobs, then claims the globally first
    /// claimable job by <c>QueueOrder</c> then <c>JobId</c> among projects with no job running, and starts it
    /// in <c>running</c>. Order holds within a project; across projects jobs run side by side, up to the
    /// runner's slot count.
    /// </summary>
    /// <returns>
    /// The claimed job's id (or <c>null</c> when nothing across every Known project was claimable), paired
    /// with whether any Known project had queued, running, or waiting work at any point during this tick.
    /// </returns>
    /// <param name="activity">The shared activity state observed by the runner lifetime monitor.</param>
    /// <param name="runClaimedAsync">Runs a claimed job; the default dispatches through its project loop.</param>
    /// <param name="scannedAsync">Runs once every project is open and before any claim; a test holds it.</param>
    /// <param name="running">
    /// Where a claimed job is started, so the sweep returns at once and the next one can claim another
    /// project's job beside it; a project with a job in it is not claimed again until that job ends.
    /// </param>
    internal static async Task<SweepOutcome> SweepOnceAsync(KnownProjectRegistry knownProjects,
        Projects.ProjectRuntimeRegistry runtimes, Scheduling.ProjectLaneRegistry lanes, RunnerOptions options,
        IPanGlossInvoker invoker, string ownerId, CancellationToken cancellationToken,
        RunningJobs running, SweepActivity? activity = null,
        Func<JobRecord, CancellationToken, Task>? runClaimedAsync = null,
        Func<Task>? scannedAsync = null,
        Func<Projects.ProjectRuntime, IReadOnlyList<JobRecord>>? listActive = null,
        Action<string>? reportWarning = null,
        Func<string, bool>? releaseStore = null)
    {
        // A job started here is waited for by nobody in a call, so it gets a background job's parser patience.
        using var background = SIL.Motif.Host.PanGloss.PanGlossSlotWait.WaitAsJob();
        activity ??= new SweepActivity();
        // A retired runner starts nothing: the row stays queued for the runner its enqueue kicked.
        if (!activity.TryBeginSweep()) return new SweepOutcome(null, false);
        var outcome = new SweepOutcome(null, true);
        var warn = reportWarning ?? Warn;
        var touched = new List<SweptStore>();
        var failedPaths = new HashSet<string>(StringComparer.Ordinal);
        var skippedPaths = new HashSet<string>(StringComparer.Ordinal);
        var inner = releaseStore ?? runtimes.TryReleaseIfIdle;
        // A job's follow-on work writes to its store after the row is terminal, so a running project stays open.
        Func<string, bool> release = key => !running.Contains(key) && inner(key);
        try
        {
            outcome = await SweepCoreAsync(knownProjects, runtimes, lanes, options, invoker, ownerId,
                cancellationToken, activity, runClaimedAsync, scannedAsync, listActive, warn, touched,
                failedPaths, skippedPaths, release, running).ConfigureAwait(false);
            return outcome;
        }
        finally
        {
            try
            {
                activity.ForgetRecoveredProjects(failedPaths, skippedPaths, warn);
                ReleaseIdleStores(release, touched, failedPaths, activity, warn);
            }
            finally
            {
                // A job running beside this sweep is work too: the runner must not idle out under it.
                activity.EndSweep(outcome.HasActiveWork || running.Count > 0, outcome.YieldToOtherParser,
                    outcome.Handover);
            }
        }
    }

    private static async Task<SweepOutcome> SweepCoreAsync(KnownProjectRegistry knownProjects,
        Projects.ProjectRuntimeRegistry runtimes, Scheduling.ProjectLaneRegistry lanes, RunnerOptions options,
        IPanGlossInvoker invoker, string ownerId, CancellationToken cancellationToken, SweepActivity activity,
        Func<JobRecord, CancellationToken, Task>? runClaimedAsync, Func<Task>? scannedAsync,
        Func<Projects.ProjectRuntime, IReadOnlyList<JobRecord>>? listActive, Action<string> reportWarning,
        List<SweptStore> touched, HashSet<string> failedPaths, HashSet<string> skippedPaths,
        Func<string, bool> releaseStore, RunningJobs running)
    {
        var opened = new List<(Projects.ProjectRuntime Runtime, JobRunnerLoop Loop)>();
        var hasActiveWork = false;
        var yieldToOtherParser = false;
        ParserHandover? handover = null;
        var handoverCreated = "";
        var workerParserKey = ParserIdentity.KeyOf(options.ParserPath);
        var allKnownProjectsOpened = true;
        var knownProjectList = activity.KnownProjects(knownProjects.StorePath,
            () => FromMachineDatabase(() => knownProjects.List()));
        foreach (var known in knownProjectList)
        {
            if (!File.Exists(known.FullFwDataPath))
            {
                FromMachineDatabase(() => { knownProjects.Forget(known.WorkspaceKey); return true; });
                continue;
            }

            try
            {
                var project = new ProjectLocator(known.FullFwDataPath,
                    Path.GetFileNameWithoutExtension(known.FullFwDataPath));
                var storePath = ProjectDatabaseCatalog.DatabasePathFor(project);
                // Its job is running here, so none of its other work is claimed or reconciled until that ends.
                if (running.Contains(Projects.ProjectWorkspaceKey.Compute(project)))
                {
                    hasActiveWork = true;
                    allKnownProjectsOpened = false;
                    continue;
                }
                // A project that failed permanently (unchanged) or is backing off is skipped without reopening.
                if (activity.ShouldSkipFailure(known.FullFwDataPath, storePath))
                {
                    skippedPaths.Add(known.FullFwDataPath);
                    allKnownProjectsOpened &= activity.IsOtherVersion(known.FullFwDataPath);
                    continue;
                }
                // A store seen idle is left closed until its files change, or the revisit interval passes.
                if (activity.CanSkipIdleStore(storePath)) continue;
                var runtime = runtimes.GetOrOpen(project);
                touched.Add(new SweptStore(runtime.WorkspaceKey, storePath, known.FullFwDataPath));
                ReconcileParkedJobs(runtime, DateTimeOffset.UtcNow, listActive);
                var active = listActive?.Invoke(runtime) ?? runtime.Jobs.ListActive(runtime.WorkspaceKey);
                // Work pinned to another parser neither keeps this runner alive nor can it run; hand it over.
                var foreignJobs = active.Where(job => IsPinnedToAnotherParser(job, workerParserKey))
                    .OrderBy(job => job.CreatedUtc, StringComparer.Ordinal).ToList();
                var startable = 0;
                var unresolved = false;
                foreach (var job in foreignJobs)
                {
                    var pin = JobParserPin.Read(job.InputJson);
                    if (pin is not null && JobParserPin.IsStartable(pin))
                    {
                        startable++;
                        if (handover is null || string.CompareOrdinal(job.CreatedUtc, handoverCreated) < 0)
                        {
                            handover = new ParserHandover(pin.Path, known.FullFwDataPath);
                            handoverCreated = job.CreatedUtc;
                        }
                    }
                    else if (!(pin is not null && TryFailUnavailable(runtime, job, pin)))
                        unresolved = true;
                }
                var runnable = active.Count - foreignJobs.Count != 0;
                if (runnable || unresolved)
                    hasActiveWork = true;
                else if (startable != 0)
                    yieldToOtherParser = true;
                else
                    runtime.Jobs.PurgeArchived(ArchivePolicy.Default);
                // Only a store with active jobs is certain to stay open past the registry's cap.
                if (runnable)
                    opened.Add((runtime, ProjectJobHandlers.CreateLoop(runtime.Database, runtime.Baselines,
                        runtime.WorkspaceKey, project, options, invoker, ownerId, lanes)));
            }
            catch (Exception exception)
            {
                // A store of another version holds back only its own scratch, never every project's cleanup.
                if (exception is MotifStoreVersionException) activity.MarkOtherVersion(known.FullFwDataPath);
                else allKnownProjectsOpened = false;
                var project = new ProjectLocator(known.FullFwDataPath,
                    Path.GetFileNameWithoutExtension(known.FullFwDataPath));
                hasActiveWork |= activity.RecordProjectFailure(known.FullFwDataPath, "be swept",
                    ProjectDatabaseCatalog.DatabasePathFor(project), exception, failedPaths, reportWarning);
            }
        }

        if (allKnownProjectsOpened && !activity.TrialScratchSwept && !cancellationToken.IsCancellationRequested)
        {
            try
            {
                var unread = new HashSet<string>(StringComparer.Ordinal);
                TrialScratchRetention.Sweep(OpenEachInTurn(runtimes, knownProjectList, touched, unread), unread);
                activity.TrialScratchSwept = true;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                reportWarning("warning: Trial scratch cleanup could not read every known project (" +
                    exception.Message + "). It will be retried later.");
            }
        }

        if (scannedAsync is not null) await scannedAsync().ConfigureAwait(false);
        if (opened.Count == 0) return new SweepOutcome(null, hasActiveWork, yieldToOtherParser && !hasActiveWork, handover);

        var candidates = new List<(Projects.ProjectRuntime Runtime, JobRunnerLoop Loop, JobQueueHead Head)>();
        foreach (var candidate in opened)
        {
            try
            {
                if (candidate.Loop.PeekHead() is { } head)
                    candidates.Add((candidate.Runtime, candidate.Loop, head));
            }
            catch (Exception exception)
            {
                var path = candidate.Runtime.Project.FullFwDataPath;
                hasActiveWork |= activity.RecordProjectFailure(path, "read its next job",
                    ProjectDatabaseCatalog.DatabasePathFor(candidate.Runtime.Project), exception, failedPaths, reportWarning);
            }
        }
        candidates.Sort((left, right) => IsEarlier(left.Head, right.Head) ? -1 :
            IsEarlier(right.Head, left.Head) ? 1 : 0);
        if (candidates.Count == 0) return new SweepOutcome(null, hasActiveWork, yieldToOtherParser && !hasActiveWork, handover);

        // A stopping runner leaves the row queued for the runner its enqueue kicked.
        if (cancellationToken.IsCancellationRequested) return new SweepOutcome(null, hasActiveWork, yieldToOtherParser && !hasActiveWork, handover);
        // Every slot taken: the oldest queued job across projects takes the next one that frees.
        if (running.Count >= options.MaxConcurrentJobs)
            return new SweepOutcome(null, true, false, handover);
        var activityLease = MotifUpdateGate.TryAcquire();
        if (activityLease is null) return new SweepOutcome(null, hasActiveWork, yieldToOtherParser && !hasActiveWork, handover);
        var leaseHandedToJob = false;
        try
        {

        foreach (var candidate in candidates)
        {
            JobRecord? claimed;
            try { claimed = candidate.Loop.TryClaim(); }
            catch (Exception exception)
            {
                var path = candidate.Runtime.Project.FullFwDataPath;
                hasActiveWork |= activity.RecordProjectFailure(path, "claim its next job",
                    ProjectDatabaseCatalog.DatabasePathFor(candidate.Runtime.Project), exception, failedPaths, reportWarning);
                continue;
            }
            if (claimed is null) continue;
            activity.Set(true);
            // A long job must not keep every other project's store leased for its whole run.
            ReleaseIdleStores(releaseStore, touched.Where(store => store.Key != candidate.Runtime.WorkspaceKey),
                failedPaths, activity, reportWarning);
            Task Run() => runClaimedAsync is null
                ? candidate.Loop.RunClaimedAsync(claimed, cancellationToken)
                : runClaimedAsync(claimed, cancellationToken);
            // The job keeps the update lease for as long as it runs, then lets go of it and its slot.
            leaseHandedToJob = true;
            running.Start(candidate.Runtime.WorkspaceKey, async () =>
            {
                try { await Run().ConfigureAwait(false); }
                finally { activityLease.Dispose(); }
            }, reportWarning);
            return new SweepOutcome(claimed.JobId, true);
        }
        return new SweepOutcome(null, hasActiveWork, yieldToOtherParser && !hasActiveWork, handover);
        }
        finally
        {
            if (!leaseHandedToJob) activityLease.Dispose();
        }
    }

    /// Holds one Known project at a time, so reading them all never needs more than the registry keeps open.
    private static IEnumerable<(MotifDatabase Database, string WorkspaceKey)> OpenEachInTurn(
        Projects.ProjectRuntimeRegistry runtimes, IReadOnlyList<KnownProjectRecord> knownProjects,
        List<SweptStore> touched, HashSet<string> otherVersion)
    {
        foreach (var known in knownProjects)
        {
            if (!File.Exists(known.FullFwDataPath)) continue;
            var project = new ProjectLocator(known.FullFwDataPath,
                Path.GetFileNameWithoutExtension(known.FullFwDataPath));
            Projects.ProjectRuntime runtime;
            IDisposable operation;
            try { runtime = runtimes.GetOrOpenHeld(project, CancellationToken.None, out operation); }
            catch (MotifStoreVersionException)
            {
                otherVersion.Add(Projects.ProjectWorkspaceKey.Compute(project));
                continue;
            }
            touched.Add(new SweptStore(runtime.WorkspaceKey, ProjectDatabaseCatalog.DatabasePathFor(project),
                known.FullFwDataPath));
            using (operation) yield return (runtime.Database, runtime.WorkspaceKey);
        }
    }

    /// A store that no job needs is closed at the end of the sweep, so it holds no use lease between sweeps.
    private static void ReleaseIdleStores(Func<string, bool> releaseStore, IEnumerable<SweptStore> stores,
        HashSet<string> failedPaths, SweepActivity activity, Action<string> reportWarning)
    {
        foreach (var store in stores.DistinctBy(store => store.Key, StringComparer.Ordinal).ToList())
        {
            try
            {
                if (releaseStore(store.Key) && !failedPaths.Contains(store.ProjectPath))
                    activity.RememberIdleStore(store.StorePath);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                reportWarning("warning: Project store '" + store.StorePath + "' could not be released (" +
                    exception.Message + "). It will be retried next sweep.");
            }
        }
    }

    /// <summary>A project store a sweep opened: its runtime key, its file and the project it belongs to.</summary>
    internal readonly record struct SweptStore(string Key, string StorePath, string ProjectPath);

    /// <summary>
    /// Runs one read or write against the machine database, reporting any failure of it as the loss of that
    /// database, whatever SQLite said.
    /// </summary>
    /// <remarks>
    /// A root deleted under a live runner fails in more than one way: a missing directory, a missing file
    /// that the next connection recreates empty so the query finds no table, or a lock left behind. Each
    /// escapes the runner, which exits with the store failure code; this makes the report say which store
    /// was lost, pinned by `AMachineDatabaseFileDeletedBetweenSweepsFailsTheSweepAsAMachineDatabaseLoss`.
    /// </remarks>
    internal static T FromMachineDatabase<T>(Func<T> operation)
    {
        try
        {
            return operation();
        }
        catch (Exception exception) when (exception is Microsoft.Data.Sqlite.SqliteException or IOException or
            InvalidDataException)
        {
            throw new IOException("The Motif machine database was lost or became unusable (" +
                exception.Message + ").", exception);
        }
    }

    /// <summary>One sweep tick's result: the job it ran, if any, and whether any project had active work.</summary>
    internal readonly record struct SweepOutcome(string? JobId, bool HasActiveWork, bool YieldToOtherParser = false,
        ParserHandover? Handover = null);

    /// <summary>Fails a queued or lease-expired job whose pinned parser cannot be started.</summary>
    private static bool TryFailUnavailable(Projects.ProjectRuntime runtime, JobRecord job, PinnedParser pin)
    {
        try
        {
            runtime.Jobs.Transition(job.JobId, JobStatus.Failed, job.Version, JobFailureCategory.Infrastructure,
                JobParserPin.UnavailableResult(pin));
            return true;
        }
        catch (Exception exception) when (exception is InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        {
            return false;
        }
    }

    private static bool IsPinnedToAnotherParser(JobRecord job, string? workerParserKey) =>
        job.Status is JobStatus.Queued or JobStatus.Running &&
        !(job.Status == JobStatus.Running && job.IsHeldAt(JobTimestamp.FormatUtc(DateTimeOffset.UtcNow))) &&
        !JobParserPin.Matches(job.InputJson, workerParserKey);

    /// QueueOrder ties are real, so JobId is what makes the order stable.
    private static bool IsEarlier(JobQueueHead candidate, JobQueueHead current) =>
        candidate.QueueOrder != current.QueueOrder
            ? candidate.QueueOrder < current.QueueOrder
            : string.CompareOrdinal(candidate.JobId, current.JobId) < 0;

    /// <summary>
    /// Closes the two ways a parked Dry Run or Trial could otherwise wait forever: once a Baseline exists every
    /// parked row for this project is made claimable again directly; until then, at most one
    /// <c>baseline-refresh</c> is kept in flight, and once that lineage exhausts its bounded attempts
    /// every row still waiting on it fails rather than staying parked with nothing left to wait for.
    /// </summary>
    /// <remarks>
    /// A sweep reconciles only between claims, so no parked row it sees is still in flight in this runner:
    /// one is either waiting for a Baseline or was left parked by a runner that stopped. Either way it is
    /// active, and an active row nothing moves keeps every later runner from idling out. That is also why a
    /// row parked at <c>waiting-for-project-host</c> is queued again outright, pinned by
    /// `AProjectHostWaitLeftByAStoppedRunnerIsQueuedAgain`.
    /// </remarks>
    internal static void ReconcileParkedJobs(Projects.ProjectRuntime runtime, DateTimeOffset now,
        Func<Projects.ProjectRuntime, IReadOnlyList<JobRecord>>? listActive = null) =>
        ReconcileParkedJobs(runtime.WorkspaceKey, runtime.Jobs, runtime.Baselines, now,
            listActive is null ? null : () => listActive(runtime));

    internal static void ReconcileParkedJobs(string workspaceKey, JobRepository jobs, BaselineRepository baselines,
        DateTimeOffset now, Func<IReadOnlyList<JobRecord>>? listActive = null)
    {
        var nowStamp = JobTimestamp.FormatUtc(now);
        // A row still held by a live claim is in flight, here or in another runner of this project; leave it be.
        var active = (listActive?.Invoke() ?? jobs.ListActive(workspaceKey))
            .Where(job => !job.IsHeldAt(nowStamp)).ToList();
        foreach (var job in active.Where(job => job.Status == JobStatus.WaitingForProjectHost))
            jobs.Transition(job.JobId, JobStatus.Queued, job.Version);
        var parked = active
            .Where(job => job.Status == JobStatus.WaitingForBaseline && job.Kind is DryRunKind or TrialKind)
            .ToArray();
        if (parked.Length == 0) return;

        if (baselines.GetCurrentPublished(workspaceKey) is not null)
        {
            foreach (var job in parked)
                jobs.Transition(job.JobId, JobStatus.Queued, job.Version);
            return;
        }

        var refreshes = jobs.ListByProjectAndKind(workspaceKey, BaselineRefreshKind);
        if (refreshes.Any(job => !JobStateMachine.IsTerminal(job.Status)))
            return;

        var latest = refreshes.Count == 0
            ? null
            : refreshes.Aggregate((left, right) =>
                string.CompareOrdinal(left.CreatedUtc, right.CreatedUtc) >= 0 ? left : right);
        if (latest is null || latest.Status == JobStatus.Completed)
        {
            EnqueueBaselineRefresh(workspaceKey, jobs, now);
            return;
        }

        if (latest.FailureCategory == JobFailureCategory.Infrastructure &&
            latest.Attempt < MaxAutomaticBaselineRefreshAttempts)
        {
            try
            {
                jobs.RetryInfrastructure(latest.JobId, latest.Version, now);
                return;
            }
            catch (InvalidOperationException)
            {
                // The lineage stopped being eligible between the check above and this attempt; fail below.
            }
        }

        var reason = RefreshFailureReason(latest.ResultJson);
        var detail = JsonSerializer.Serialize(new
        {
            detail = "The Baseline this job needs could not be produced after repeated attempts: " + reason
        });
        foreach (var job in parked)
            jobs.Transition(job.JobId, JobStatus.Failed, job.Version, JobFailureCategory.Infrastructure,
                detail);
    }

    // Retries that keep seeing a changed or incomplete file end saying the file may be damaged.
    internal static string RefreshFailureReason(string? resultJson)
    {
        var reason = FailureDetailOf(resultJson) ?? "the Baseline refresh did not succeed.";
        return resultJson?.Contains("\"source-changed\"", StringComparison.Ordinal) == true
            ? reason + " The project file may be damaged; open it in FieldWorks and save it again."
            : reason;
    }

    // Only the user-facing detail; the exception type and stack stay in the job's own ResultJson.
    private static string? FailureDetailOf(string? resultJson)
    {
        if (resultJson is null) return null;
        try
        {
            using var document = JsonDocument.Parse(resultJson);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("detail", out var detail) &&
                detail.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(detail.GetString()))
                return detail.GetString();
        }
        catch (JsonException) { }
        return resultJson;
    }

    private static void EnqueueBaselineRefresh(string workspaceKey, JobRepository jobs, DateTimeOffset now) =>
        jobs.Create(CanonicalId.Mint("job/").Value, workspaceKey, BaselineRefreshKind, "{}",
            JobTimestamp.FormatUtc(now));
}
