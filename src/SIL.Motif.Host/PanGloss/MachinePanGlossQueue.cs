using System.Collections.Concurrent;
using SIL.Motif.Host.Output;
using SIL.Motif.Host.Timing;
using SIL.Motif.Contract.Settings;
using SIL.Motif.Host.LcmUtils;

namespace SIL.Motif.Host.PanGloss;

/// <summary>Which machine lane a PanGloss job queues in.</summary>
public enum PanGlossJobClass
{
    /// <summary>Whole-corpus and large word-set work. Takes every capacity slot, one job at a time.</summary>
    Batch,

    /// <summary>
    /// A small word set (a Trial or Apply over an Affected Set), a grammar health check or a warm-pool read. Takes
    /// only the small lane, so it never waits for a running <see cref="Batch"/> job.
    /// </summary>
    Small,

    /// <summary>
    /// A single-word diagnostic (<c>trace</c>, <c>rejection-trace</c>, <c>why-not</c>). Takes its own lane so it
    /// never blocks or waits behind multi-word small-lane checks or Trials.
    /// </summary>
    Diagnostic,
}

/// <summary>
/// Admits PanGloss jobs against capacity locks shared across worker processes, one at a time per lane in each queue.
/// </summary>
/// <remarks>
/// The slots are machine-wide by default. Test processes can set
/// <c>MOTIF_MACHINE_SCOPE</c> to isolate their slots; child processes inherit that scope.
/// A <see cref="PanGlossJobClass.Batch"/> job is admitted in its queue's submission order and holds every capacity
/// lock for its full run, or any one of them when <see cref="PanGlossMemoryLimit.ParallelBatches"/> is 2, so two run
/// at once; a job that takes every lock still excludes those.
/// A <see cref="PanGlossJobClass.Small"/> job queues apart from it and holds only the one
/// small-lane lock, so one small job runs beside a batch and the others wait only for each other.
/// Unless two batches are allowed, independent queues using the same lock names cannot run batches together; acquiring
/// every name also coordinates with workers that lease one name per job (pinned by
/// `RunAsync_AcrossTwoQueuesNeverExceedsOneAdmittedJob` and
/// `RunAsync_AcrossProcessesWaitsUntilEveryMachineSlotIsReleased`).
/// <para>
/// Lock order: every lock is only tried, never blocked on. A waiter keeps a slot between looks only while it holds the
/// reservation lock, so no two runs each hold a slot the other waits for, whatever the line of waiters says. The line's
/// own lock covers its file and its place locks, and the order in the line is advice only (pinned by
/// `TwoRunsThatNeedBothSlotsFinishWhenTheTicketFileIsDeletedBetweenThem`).
/// </para>
/// </remarks>
public sealed class MachinePanGlossQueue : IDisposable
{

    // Locks raise no events. Older builds look this often; only a waiter shown behind another looks less often.
    private static readonly TimeSpan SlotPollInterval = TimeSpan.FromMilliseconds(10);
    private const int QueuedPollSteps = 25;

    // One or two missed looks are another waiter's probe; this many in a row are a holder.
    private const int MissesThatMeanHeld = 5;

    private static readonly AsyncLocal<HeldBatchLease?> AmbientBatchLease = new();

    private readonly IReadOnlyList<string> _batchHolderPaths;
    private readonly ConcurrentDictionary<int, string> _slotOwnership = new();
    private readonly object _gate = new();
    private readonly Lane _batchLane;
    private readonly Lane _smallLane;
    private readonly Lane _diagnosticLane;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly TaskCompletionSource _heldJobsDrained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _activeHeldJobs;
    private bool _disposed;

    /// <summary>Creates a queue for the machine-wide slots, or an isolated test-process scope when configured.</summary>
    public MachinePanGlossQueue() : this(GetDefaultSlotNames(MachineScope.SlotScope))
    {
    }

    /// <summary>Creates a queue against explicit slot names, so callers can isolate their own leases.</summary>
    internal MachinePanGlossQueue(IReadOnlyList<string> slotNames)
    {
        if (slotNames is null || slotNames.Count == 0)
            throw new ArgumentException("At least one machine slot name is required.", nameof(slotNames));
        if (slotNames.Distinct(StringComparer.Ordinal).Count() != slotNames.Count)
            throw new ArgumentException("Machine slot names must be unique.", nameof(slotNames));
        _batchHolderPaths = PanGlossSlotHolder.PathsFor(slotNames);
        _batchLane = new Lane(slotNames, PanGlossJobClass.Batch, _batchHolderPaths)
            { Line = new PanGlossSlotLine(slotNames) };
        IReadOnlyList<string> small = [MachineScope.PanGlossSmallLane(slotNames)];
        _smallLane = new Lane(small, PanGlossJobClass.Small, PanGlossSlotHolder.PathsFor(small));
        IReadOnlyList<string> diagnostic = [MachineScope.PanGlossDiagnosticLane(slotNames)];
        _diagnosticLane = new Lane(diagnostic, PanGlossJobClass.Diagnostic, PanGlossSlotHolder.PathsFor(diagnostic));
        _batchLane.Runner = RunLaneAsync(_batchLane);
        _smallLane.Runner = RunLaneAsync(_smallLane);
        _diagnosticLane.Runner = RunLaneAsync(_diagnosticLane);
    }

    internal static IReadOnlyList<string> GetDefaultSlotNames(string? testProcessNamespace) =>
        MachineScope.PanGlossSlots(testProcessNamespace);

    /// <summary>The job id currently recorded against each held slot, for diagnosing contention.</summary>
    internal IReadOnlyDictionary<int, string> SlotOwnership => _slotOwnership;

    /// <summary>Observes each job object the moment a job is admitted into it. Set only by tests.</summary>
    internal Action<PanGlossContainmentJob>? JobAdmitted { get; set; }

    /// <summary>Creates each admitted job's containment object. Set only by tests; defaults to the platform job.</summary>
    internal Func<PanGlossContainmentJob>? JobFactory { get; set; }

    /// <summary>Receives the line a long wait prints. Defaults to the invocation's notices.</summary>
    internal Action<string> WaitNotice { get; set; } = line => InvocationOutput.Notice(NoticeKinds.Wait, line);

    /// <summary>How long a wait runs before it names the holder.</summary>
    internal TimeSpan NoticeDelay { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>The least time between two notices.</summary>
    internal TimeSpan NoticeRepeat { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// The longest one batch holds the small lane after admission; its unfinished words then queue as whole-corpus work.
    /// </summary>
    internal TimeSpan SmallLaneBound { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>Observes the first failed slot acquisition for each job.</summary>
    internal Action<string>? SlotWaitStarted { get; set; }

    /// <summary>
    /// Holds the batch capacity slots acquired by the first batch job in this async flow until disposed,
    /// so tail phases of the same assessment do not release and re-wait for the slots.
    /// </summary>
    internal IAsyncDisposable BeginBatchLeaseScope()
    {
        var previous = AmbientBatchLease.Value;
        if (previous is not null && ReferenceEquals(previous.Queue, this) && !previous.IsDisposed)
            return NoopAsyncDisposable.Instance;
        var held = new HeldBatchLease(this, previous);
        AmbientBatchLease.Value = held;
        return held;
    }

    /// <summary>Runs when a look at the line finds another process holding it. Set only by tests.</summary>
    internal Action? LineFoundBusy { get; set; }

    /// <summary>Whether a run is in the line for a whole-corpus slot now; no while another process has the line.</summary>
    internal bool AnotherRunWaits() => _batchLane.Line?.Ahead(null, out _) > 0;

    /// <summary><see cref="AnotherRunWaits"/>, looking again for a short while when another process has the line.</summary>
    internal async Task<bool> AnotherRunWaitsSoonAsync()
    {
        if (_batchLane.Line is not { } line) return false;
        var lane = TimingLanes.Current;
        var began = lane.Clock.GetTimestamp();
        var waits = false;
        await lane.Watch("slotline", LineBusyRetry, () =>
        {
            if (line.Ahead(null, out var failed) is { } ahead)
            {
                waits = ahead > 0;
                return false;
            }
            if (failed || lane.Clock.GetElapsedTime(began) >= LineBusyBound) return false;
            LineFoundBusy?.Invoke();
            return true;
        }, CancellationToken.None).ConfigureAwait(false);
        return waits;
    }

    // A waiter has the line for a moment at each poll, so the look is repeated well inside its poll interval.
    private static readonly TimeSpan LineBusyRetry = TimeSpan.FromMilliseconds(5);
    private static readonly TimeSpan LineBusyBound = TimeSpan.FromMilliseconds(750);

    /// <summary>
    /// How long the parser runs counted with <see cref="CountTurn"/> have parsed on the slots this async flow's lease
    /// scope holds, and the last grammar load measured in them; null when it holds none.
    /// </summary>
    internal (TimeSpan Parsed, TimeSpan Load)? HeldTurn() =>
        AmbientBatchLease.Value is { } held && ReferenceEquals(held.Queue, this) ? held.Turn : null;

    /// <summary>Adds one parser run to the turn of the slots this async flow's lease scope holds.</summary>
    internal void CountTurn(TimeSpan parsed, TimeSpan? load)
    {
        if (AmbientBatchLease.Value is { } held && ReferenceEquals(held.Queue, this)) held.Count(parsed, load);
    }

    /// <summary>
    /// Frees the slots held by this async flow's lease scope, which stays open: its next batch job queues for them again.
    /// </summary>
    internal ValueTask YieldHeldBatchLeaseAsync() =>
        AmbientBatchLease.Value is { } held && ReferenceEquals(held.Queue, this) ? held.YieldAsync() : default;

    /// <summary>
    /// Queues <paramref name="work"/> under <paramref name="jobId"/> and returns its result once the
    /// job has been admitted to a machine slot and has run to completion.
    /// </summary>
    /// <param name="jobId">The diagnostic label for this queued invocation.</param>
    /// <param name="work">The invocation to run after acquiring every configured machine slot.</param>
    /// <param name="cancellationToken">Cancels the queued or admitted invocation.</param>
    /// <param name="onAdmissionWait">Receives one balanced pair after an actual failed slot acquisition.</param>
    /// <param name="jobClass">The lane to queue in; defaults to the batch lane.</param>
    /// <param name="words">The words the invocation names, for the admission log.</param>
    /// <param name="onSmallLane">Runs when the job is admitted to the small lane, and not under held batch slots.</param>
    /// <returns>The invocation result, or its cancellation or failure.</returns>
    public Task<T> RunAsync<T>(string jobId, Func<PanGlossContainmentJob, CancellationToken, Task<T>> work,
        CancellationToken cancellationToken, Action<bool>? onAdmissionWait = null,
        PanGlossJobClass jobClass = PanGlossJobClass.Batch, int words = 0, Action? onSmallLane = null)
    {
        if (string.IsNullOrWhiteSpace(jobId))
            throw new ArgumentException("Required.", nameof(jobId));
        ArgumentNullException.ThrowIfNull(work);
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var job = new QueuedJob<T>(jobId, work, cancellationToken, onAdmissionWait, completion)
        {
            Scope = PanGlossSlotWait.Current,
            WaitObserver = PanGlossSlotWait.CurrentWaitObserver,
            Waiter = PanGlossSlotWait.Waiter,
            Lane = jobClass switch
            {
                PanGlossJobClass.Small => _smallLane,
                PanGlossJobClass.Diagnostic => _diagnosticLane,
                _ => _batchLane,
            },
            Words = words,
            OnSmallLane = onSmallLane,
            Log = PanGlossSlotWait.CurrentLog,
            Status = ParseRunStatus.Current,
            Watched = OpenProjects.WatchedForTests.Value,
            Rejoining = PanGlossSlotWait.IsRejoining,
            Output = InvocationOutput.Capture(),
            // Read here: the lane's own flow began before the caller set anything.
            OneSlot = jobClass == PanGlossJobClass.Batch && PanGlossMemoryLimit.ParallelBatches() > 1,
        };
        if (AmbientBatchLease.Value is { } held && ReferenceEquals(held.Queue, this))
        {
            if (jobClass == PanGlossJobClass.Batch)
                return RunWithHeldLeaseAsync(job, held, completion, acquireIfMissing: true);
            if (jobClass == PanGlossJobClass.Small && held.HasActiveLease)
                return RunWithHeldLeaseAsync(job, held, completion, acquireIfMissing: false);
        }
        lock (_gate)
        {
            ThrowIfDisposed();
            job.Node = job.Lane.Queue.AddLast(job);
            RegisterCancellation(job);
        }
        job.Lane.Signal.Release();
        return completion.Task;
    }

    private async Task<T> RunWithHeldLeaseAsync<T>(QueuedJob<T> job, HeldBatchLease held,
        TaskCompletionSource<T> completion, bool acquireIfMissing)
    {
        var entered = false;
        try
        {
            await held.SerialGate.WaitAsync(job.CancellationToken).ConfigureAwait(false);
            entered = true;
            MachineSlotLease? existing;
            bool disposed;
            lock (held.Gate)
            {
                existing = held.Lease;
                disposed = held.Disposed;
            }
            if (existing is not null && !disposed)
            {
                CancellationTokenSource linked;
                lock (_gate)
                {
                    ThrowIfDisposed();
                    linked = CancellationTokenSource.CreateLinkedTokenSource(job.CancellationToken, _shutdown.Token);
                    _activeHeldJobs++;
                }
                try
                {
                    if (linked.Token.IsCancellationRequested)
                    {
                        job.Cancel(linked.Token);
                        linked.Dispose();
                        return await completion.Task.ConfigureAwait(false);
                    }
                    await RunAdmittedJobAsync(job, existing, linked, _batchLane,
                        releasesLease: false, waitedOverride: TimeSpan.Zero).ConfigureAwait(false);
                    return await completion.Task.ConfigureAwait(false);
                }
                finally
                {
                    ReleaseHeldJob();
                }
            }
            if (acquireIfMissing && !disposed) job.HeldLease = held;
            lock (_gate)
            {
                ThrowIfDisposed();
                job.Node = job.Lane.Queue.AddLast(job);
                RegisterCancellation(job);
            }
            job.Lane.Signal.Release();
            return await completion.Task.ConfigureAwait(false);
        }
        finally
        {
            if (entered) held.SerialGate.Release();
        }
    }

    private void ReleaseHeldJob()
    {
        TaskCompletionSource? drain = null;
        lock (_gate)
        {
            if (--_activeHeldJobs == 0 && _disposed) drain = _heldJobsDrained;
        }
        drain?.TrySetResult();
    }

    public void Dispose()
    {
        QueuedJob[] queued;
        Task? drain = null;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            queued = _batchLane.Queue.Concat(_smallLane.Queue).Concat(_diagnosticLane.Queue).ToArray();
            _batchLane.Queue.Clear();
            _smallLane.Queue.Clear();
            _diagnosticLane.Queue.Clear();
            if (_activeHeldJobs > 0) drain = _heldJobsDrained.Task;
        }
        _shutdown.Cancel();
        _batchLane.Signal.Release();
        _smallLane.Signal.Release();
        _diagnosticLane.Signal.Release();
        foreach (var job in queued)
        {
            job.Registration.Dispose();
            job.Cancel(CancellationToken.None);
        }
        foreach (var lane in new[] { _batchLane, _smallLane, _diagnosticLane })
        {
            try { lane.Runner!.GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { }
        }
        drain?.GetAwaiter().GetResult();
        _shutdown.Dispose();
        _batchLane.Signal.Dispose();
        _smallLane.Signal.Dispose();
        _diagnosticLane.Signal.Dispose();
    }

    private async Task RunLaneAsync(Lane lane)
    {
        while (true)
        {
            await lane.Signal.WaitAsync(_shutdown.Token).ConfigureAwait(false);
            QueuedJob? job;
            lock (_gate)
            {
                if (_disposed) return;
                var node = lane.Queue.First;
                job = node?.Value;
                if (node is not null) lane.Queue.Remove(node);
            }
            if (job is null) continue;
            job.Registration.Dispose();
            var linked = CancellationTokenSource.CreateLinkedTokenSource(job.CancellationToken, _shutdown.Token);
            if (linked.Token.IsCancellationRequested)
            {
                job.Cancel(linked.Token);
                linked.Dispose();
                continue;
            }
            MachineSlotLease lease;
            try
            {
                lease = await AcquireMachineCapacityAsync(lane, job.JobId, linked.Token, job.OnAdmissionWait,
                    job.WaitObserver, job.Scope, job.Waiter, job.OneSlot, job.Output, job.Status, job.Watched)
                    .ConfigureAwait(false);
            }
            catch (PanGlossSlotsBusyException exception)
            {
                linked.Dispose();
                job.Fail(exception);
                continue;
            }
            catch (OperationCanceledException)
            {
                job.Cancel(linked.Token);
                linked.Dispose();
                continue;
            }
            catch (IOException exception)
            {
                linked.Dispose();
                job.Fail(exception);
                continue;
            }
            var releasesLease = !(job.HeldLease is { } held && held.TryAttach(lease, job.Output));
            _ = RunAdmittedJobAsync(job, lease, linked, lane, releasesLease: releasesLease);
        }
    }

    private async Task RunAdmittedJobAsync(QueuedJob job, MachineSlotLease lease,
        CancellationTokenSource linked, Lane lane, bool releasesLease = true, TimeSpan? waitedOverride = null)
    {
        try
        {
            var jobClass = lane.JobClass;
            using var cpuJob = JobFactory is not null
                ? JobFactory()
                : PanGlossContainment.CreateJob(PanGlossMemoryLimit.FromEnvironment(jobClass));
            JobAdmitted?.Invoke(cpuJob);
            var overlap = jobClass == PanGlossJobClass.Small ? new OverlapSampler(_batchHolderPaths) : null;
            var recorded = 0;
            // The entry is logged before the caller's task completes, so a caller reading the log sees its own run.
            void Record()
            {
                if (Interlocked.Exchange(ref recorded, 1) == 1) return;
                var overlapped = overlap?.Stop() ?? TimeSpan.Zero;
                job.Log?.Add(new PanGlossAdmission(job.JobId, jobClass, job.Words,
                    // A wait to get a slot back is time stood aside, which the caller counts for itself.
                    waitedOverride ?? (job.Rejoining ? TimeSpan.Zero : lease.Waited), overlapped));
            }
            if (jobClass == PanGlossJobClass.Small) job.OnSmallLane?.Invoke();
            using var outputScope = InvocationOutput.Reinstate(job.Output);
            try { await job.ExecuteAsync(cpuJob, linked.Token, Record).ConfigureAwait(false); }
            finally { Record(); }
        }
        catch (OperationCanceledException) when (linked.Token.IsCancellationRequested)
        {
            job.Settlement = () => job.Cancel(linked.Token);
        }
        catch (Exception exception)
        {
            // The caller still awaits this job, so any failure after admission must reach it.
            job.Settlement = () => job.Fail(exception);
        }
        finally
        {
            if (!releasesLease)
            {
                try { linked.Dispose(); }
                finally { job.Settlement?.Invoke(); }
            }
            else
            {
                // Releasing waits on each slot's owner thread, so run it off the pool.
                _ = TimingLanes.Current.Block("slot-release", () =>
                {
                    try
                    {
                        // Delete the record before releasing slots so a successor keeps its record.
                        PanGlossSlotHolder.Delete(lease.HolderPath, Environment.ProcessId, line => NotifyWarning(line, job.Output));
                        try { lease.Dispose(); }
                        catch (Exception exception)
                        {
                            NotifyWarning("PanGloss slots not released cleanly: " + exception.Message, job.Output);
                        }
                        finally { linked.Dispose(); }
                    }
                    finally
                    {
                        // The caller's task settles last, so a settled job has released its record and slots.
                        job.Settlement?.Invoke();
                    }
                });
            }
        }
    }

    private async Task<MachineSlotLease> AcquireMachineCapacityAsync(Lane lane, string jobId, CancellationToken cancellationToken,
        Action<bool>? onAdmissionWait, Action<bool>? waitObserver, PanGlossSlotWait.Scope? scope, PanGlossWaiter waiter,
        bool oneSlot, object? output, ParseRunStatus? status = null, OpenProjects? watched = null)
    {
        // One owner per slot per wait: ownership is per-thread, and per-poll owners would churn threads.
        var slotNames = lane.SlotNames;
        var owners = new List<WorkerMutexOwner>(slotNames.Count);
        var transferred = false;
        var waitReported = false;
        var reporter = new SlotWaitReporter(NoticeDelay, NoticeRepeat);
        var clock = TimingLanes.Current.Clock;
        var waitStart = clock.GetTimestamp();
        TimeSpan Waited() => clock.GetElapsedTime(waitStart);
        var nextHolderCheck = TimeSpan.Zero;
        var line = lane.Line;
        PanGlossSlotLine.Place? place = null;
        WorkerMutexOwner? reservation = null;
        var reserved = false;
        // The slot whose holder record names this waiter while it keeps one of two.
        int? recorded = null;
        TimeSpan? freeSince = null;
        var waitedForASlot = false;
        var misses = 0;
        var needed = oneSlot ? 1 : slotNames.Count;
        var acquired = new List<int>(needed);
        IReadOnlyList<string> OtherHolderPaths() =>
            lane.HolderPaths.Where((_, index) => index != recorded).ToArray();
        void GiveUpPlace()
        {
            try { place?.Dispose(); }
            catch (InvalidOperationException exception)
            {
                NotifyWarning("PanGloss slot line place not released cleanly: " + exception.Message, output);
            }
            place = null;
        }
        // An unusable line is left alone for the rest of the wait, and its place given up, or others would defer.
        void LeaveLine()
        {
            line = null;
            GiveUpPlace();
        }
        void ReleaseAcquired()
        {
            if (recorded is { } slot)
            {
                PanGlossSlotHolder.Delete(lane.HolderPaths[slot], Environment.ProcessId, text => NotifyWarning(text, output));
                recorded = null;
            }
            foreach (var index in acquired) owners[index].Release();
            acquired.Clear();
        }
        try
        {
            foreach (var slotName in slotNames)
                owners.Add(new WorkerMutexOwner(slotName, machineWide: true));

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var given = scope?.Allowance;
                var expired = Waited() >= (given?.Left ?? PanGlossSlotWait.PatienceOf(waiter));
                for (var i = 0; i < owners.Count && acquired.Count < needed; i++)
                    if (!acquired.Contains(i) && owners[i].TryAcquire()) acquired.Add(i);
                // A watched run takes the wait's path once, so a test sees it without holding a slot.
                var free = acquired.Count == needed && (waitReported || watched is not { FindsSlotsBusy: true });
                int? ahead = null;
                if (line is not null && (free || place is not null))
                {
                    ahead = line.Ahead(place, out var failed);
                    if (failed) LeaveLine();
                }
                var deferred = false;
                if (free)
                {
                    misses = 0;
                    // A line another process has at this moment counts as one place ahead, so a stuck one delays only.
                    var before = line is null ? 0 : ahead ?? 1;
                    // A wait that is over takes a free slot rather than refusing while one is there.
                    deferred = !expired && before > 0 &&
                        Waited() - (freeSince ??= Waited()) < before * PanGlossSlotLine.TurnPatience;
                }
                else if (++misses >= MissesThatMeanHeld)
                {
                    freeSince = null;
                }
                if (free && !deferred)
                {
                    var taken = acquired.Select(index => owners[index]).ToArray();
                    foreach (var unused in owners.Except(taken)) unused.Dispose();
                    // A both-slot run always records on slot 0, where readers look for it, even if slot 1 opened first.
                    var leaseSlot = acquired.Min();
                    var lease = new MachineSlotLease(taken, acquired, jobId,
                        lane.JobClass == PanGlossJobClass.Batch ? released => _slotOwnership.TryRemove(released, out _) : null)
                        { HolderPath = lane.HolderPaths[leaseSlot] };
                    if (lane.JobClass == PanGlossJobClass.Batch)
                        foreach (var index in acquired) _slotOwnership[index] = jobId;
                    PanGlossSlotHolder.Record(lease.HolderPath, scope?.Purpose ?? jobId, scope?.ProjectPath ?? "");
                    if (recorded is { } previous && previous != leaseSlot)
                        PanGlossSlotHolder.Delete(lane.HolderPaths[previous], Environment.ProcessId, text => NotifyWarning(text, output));
                    recorded = null;
                    transferred = true;
                    if (waitReported)
                    {
                        waitedForASlot = true;
                        waitReported = false;
                        lease.Waited = Waited();
                        NotifyAdmissionWait(onAdmissionWait, waiting: false, output);
                        NotifyAdmissionWait(waitObserver, waiting: false, output);
                        status?.Admitted();
                    }
                    return lease;
                }
                if (line is not null && place is null)
                {
                    place = line.Join(out var failed);
                    if (failed) LeaveLine();
                    if (line is not null && place is not null)
                    {
                        ahead = line.Ahead(place, out failed);
                        if (failed) LeaveLine();
                    }
                }
                // Only a line that was read and shows nobody ahead makes a waiter first; an unread one never does.
                var head = line is not null && place is not null && ahead == 0;
                if (reserved && ahead > 0)
                {
                    reservation!.Release();
                    reserved = false;
                }
                if (needed > 1 && head && !reserved && acquired.Count > 0 && !expired)
                {
                    reservation ??= new WorkerMutexOwner(slotNames[0] + ".reserve", machineWide: true);
                    reserved = reservation.TryAcquire();
                }
                if (reserved && acquired.Count > 0)
                {
                    if (recorded is null)
                    {
                        recorded = acquired[0];
                        PanGlossSlotHolder.Record(lane.HolderPaths[acquired[0]],
                            (scope?.Purpose ?? jobId) + " (waits for the second slot)", scope?.ProjectPath ?? "");
                    }
                }
                else ReleaseAcquired();
                if (!waitReported)
                {
                    waitReported = true;
                    NotifyAdmissionWait(onAdmissionWait, waiting: true, output);
                    NotifyAdmissionWait(waitObserver, waiting: true, output);
                    SlotWaitStarted?.Invoke(jobId);
                    watched?.AtParserWait(scope?.Purpose ?? jobId);
                    // No known end: hand back what the work before the wait left behind, which .NET otherwise keeps.
                    GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                }
                status?.Waiting(line is null ? null : ahead);
                // The notice goes first: a wait whose deadline passed before its first look still names the holder.
                if (!deferred && Waited() >= nextHolderCheck && Waited() >= NoticeDelay)
                {
                    nextHolderCheck = Waited() + TimeSpan.FromMilliseconds(500);
                    var holder = PanGlossSlotHolder.ReadAny(OtherHolderPaths());
                    if (reporter.Observe(Waited(), holder, DateTime.UtcNow, lane.JobClass) is { } notice)
                        NotifyNotice(notice, output);
                }
                if (expired)
                    throw new PanGlossSlotsBusyException(PanGlossSlotsBusyException.MessageFor(
                        Waited(), PanGlossSlotHolder.ReadAny(OtherHolderPaths()), DateTime.UtcNow,
                        callerSetTheWait: given is not null, waiter));
                var furtherBack = line is not null && ahead > 0;
                await Task.Delay(SlotPollInterval * (furtherBack ? QueuedPollSteps : 1), clock, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        finally
        {
            // Only time spent waiting counts against a caller's limit, never the parsing between waits.
            if (waitReported || waitedForASlot) scope?.Allowance?.Spend(Waited());
            GiveUpPlace();
            if (waitReported)
            {
                NotifyAdmissionWait(onAdmissionWait, waiting: false, output);
                NotifyAdmissionWait(waitObserver, waiting: false, output);
            }
            if (!transferred)
            {
                ReleaseAcquired();
                foreach (var owner in owners) owner.Dispose();
            }
            reservation?.Dispose();
        }
    }

    private static void NotifyWarning(string line, object? output)
    {
        // With no invocation scope the notice would go to bare standard error, so the trace takes it instead.
        if (output is null)
        {
            System.Diagnostics.Trace.TraceWarning(line);
            return;
        }
        using var scope = InvocationOutput.Reinstate(output);
        try
        {
            InvocationOutput.Notice(NoticeKinds.Warning, line);
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException)
        {
            System.Diagnostics.Trace.TraceWarning("{0} ({1})", line, exception.Message);
        }
    }

    private void NotifyNotice(string notice, object? output)
    {
        // The lane runs on a flow that began before any invocation, so the job's own scope is put back for the line.
        using var scope = InvocationOutput.Reinstate(output);
        try
        {
            WaitNotice(notice);
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            System.Diagnostics.Trace.TraceWarning("Parser slot wait notice failed: {0}", exception.Message);
        }
    }

    private static void NotifyAdmissionWait(Action<bool>? observer, bool waiting, object? output)
    {
        if (observer is null) return;
        using var scope = InvocationOutput.Reinstate(output);
        try
        {
            observer(waiting);
        }
        catch (Exception exception)
        {
            System.Diagnostics.Trace.TraceWarning("Parser capacity observer failed: {0}", exception.Message);
        }
    }

    private void RegisterCancellation(QueuedJob job)
    {
        if (!job.CancellationToken.CanBeCanceled) return;
        job.Registration = job.CancellationToken.Register(() =>
        {
            lock (_gate)
            {
                if (job.Node is { List: not null } node) node.List.Remove(node);
            }
            job.Cancel(job.CancellationToken);
        });
    }

    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(MachinePanGlossQueue));
    }

    /// <summary>Adds up the time a small run spends while the batch holder record names a live process.</summary>
    private sealed class OverlapSampler
    {
        private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(100);
        private readonly IReadOnlyList<string> _holderPaths;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;
        private readonly TimeProvider _clock = TimingLanes.Current.Clock;
        private long _last;
        private TimeSpan _overlapped;

        internal OverlapSampler(IReadOnlyList<string> holderPaths)
        {
            _holderPaths = holderPaths;
            _last = _clock.GetTimestamp();
            // The watch samples once more when stopped, so the tail of the run is counted.
            _loop = TimingLanes.Current.Watch("overlap", Interval, () => { Sample(); return true; }, _stop.Token,
                tickFirst: false, last: Sample);
        }

        internal TimeSpan Stop()
        {
            _stop.Cancel();
            _loop.GetAwaiter().GetResult();
            _stop.Dispose();
            return _overlapped;
        }

        private void Sample()
        {
            var now = _clock.GetTimestamp();
            if (PanGlossSlotHolder.ReadAny(_holderPaths) is not null)
                _overlapped += _clock.GetElapsedTime(_last, now);
            _last = now;
        }
    }

    private sealed class Lane(IReadOnlyList<string> slotNames, PanGlossJobClass jobClass, IReadOnlyList<string> holderPaths)
    {
        public IReadOnlyList<string> SlotNames { get; } = slotNames;
        public PanGlossJobClass JobClass { get; } = jobClass;
        public IReadOnlyList<string> HolderPaths { get; } = holderPaths;

        /// <summary>Who waits for these slots, in order; null for the small lane, whose turns are short.</summary>
        public PanGlossSlotLine? Line { get; init; }
        public LinkedList<QueuedJob> Queue { get; } = new();
        public SemaphoreSlim Signal { get; } = new(0);
        public Task? Runner { get; set; }
    }

    private abstract class QueuedJob
    {
        protected QueuedJob(string jobId, CancellationToken cancellationToken, Action<bool>? onAdmissionWait)
        {
            JobId = jobId;
            CancellationToken = cancellationToken;
            OnAdmissionWait = onAdmissionWait;
        }

        public string JobId { get; }
        public CancellationToken CancellationToken { get; }
        public Action<bool>? OnAdmissionWait { get; }
        public Action<bool>? WaitObserver { get; init; }
        public HeldBatchLease? HeldLease { get; set; }
        public PanGlossSlotWait.Scope? Scope { get; init; }
        public PanGlossWaiter Waiter { get; init; }
        public LinkedListNode<QueuedJob>? Node { get; set; }
        public Lane Lane { get; init; } = null!;
        public int Words { get; init; }
        public Action? OnSmallLane { get; init; }
        public bool Rejoining { get; init; }
        public PanGlossAdmissionLog? Log { get; init; }
        public ParseRunStatus? Status { get; init; }
        public object? Output { get; init; }
        public OpenProjects? Watched { get; init; }
        public bool OneSlot { get; init; }
        public CancellationTokenRegistration Registration { get; set; }

        /// <summary>How the caller's task settles, run once the admitted job's record and slots are released.</summary>
        public Action? Settlement { get; set; }

        public abstract Task ExecuteAsync(PanGlossContainmentJob cpuJob, CancellationToken linkedToken, Action finishing);
        public abstract void Cancel(CancellationToken token);
        public abstract void Fail(Exception exception);
    }

    private sealed class NoopAsyncDisposable : IAsyncDisposable
    {
        public static readonly NoopAsyncDisposable Instance = new();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class HeldBatchLease(MachinePanGlossQueue queue, HeldBatchLease? previous) : IAsyncDisposable
    {
        public MachinePanGlossQueue Queue { get; } = queue;
        public object Gate { get; } = new();
        public SemaphoreSlim SerialGate { get; } = new(1, 1);
        public MachineSlotLease? Lease { get; private set; }
        public bool Disposed { get; private set; }
        public bool IsDisposed { get { lock (Gate) return Disposed; } }
        public bool HasActiveLease { get { lock (Gate) return !Disposed && Lease is not null; } }
        private object? _output;
        private TimeSpan _parsed;
        private TimeSpan _load;

        public (TimeSpan Parsed, TimeSpan Load)? Turn
        {
            get { lock (Gate) return Disposed || Lease is null ? null : (_parsed, _load); }
        }

        public void Count(TimeSpan parsed, TimeSpan? load)
        {
            lock (Gate)
            {
                _parsed += parsed;
                _load = load ?? _load;
            }
        }

        public bool TryAttach(MachineSlotLease lease, object? output)
        {
            lock (Gate)
            {
                if (Disposed || Lease is not null) return false;
                Lease = lease;
                _output = output;
                return true;
            }
        }

        public ValueTask DisposeAsync()
        {
            // Restore synchronously so the caller's ExecutionContext drops this scope immediately.
            AmbientBatchLease.Value = previous;
            return ReleaseAsync(close: true);
        }

        public ValueTask YieldAsync() => ReleaseAsync(close: false);

        private async ValueTask ReleaseAsync(bool close)
        {
            await SerialGate.WaitAsync().ConfigureAwait(false);
            MachineSlotLease? lease;
            object? output;
            try
            {
                lock (Gate)
                {
                    if (Disposed) return;
                    Disposed = close;
                    lease = Lease;
                    output = _output;
                    Lease = null;
                    _parsed = TimeSpan.Zero;
                }
            }
            finally
            {
                SerialGate.Release();
            }
            if (lease is null) return;
            await TimingLanes.Current.Block("slot-release", () =>
            {
                try
                {
                    PanGlossSlotHolder.Delete(lease.HolderPath, Environment.ProcessId, line => NotifyWarning(line, output));
                }
                finally
                {
                    try { lease.Dispose(); }
                    catch (Exception exception)
                    {
                        NotifyWarning("PanGloss slots not released cleanly: " + exception.Message, output);
                    }
                }
            }).ConfigureAwait(false);
        }
    }

    private sealed class QueuedJob<T> : QueuedJob
    {
        private readonly Func<PanGlossContainmentJob, CancellationToken, Task<T>> _work;
        private readonly TaskCompletionSource<T> _completion;

        public QueuedJob(string jobId, Func<PanGlossContainmentJob, CancellationToken, Task<T>> work,
            CancellationToken cancellationToken, Action<bool>? onAdmissionWait, TaskCompletionSource<T> completion)
            : base(jobId, cancellationToken, onAdmissionWait)
        {
            _work = work;
            _completion = completion;
        }

        public override async Task ExecuteAsync(PanGlossContainmentJob cpuJob, CancellationToken linkedToken, Action finishing)
        {
            Action<TaskCompletionSource<T>> settle;
            try
            {
                var result = await _work(cpuJob, linkedToken).ConfigureAwait(false);
                settle = completion => completion.TrySetResult(result);
            }
            catch (OperationCanceledException) when (linkedToken.IsCancellationRequested)
            {
                settle = completion => completion.TrySetCanceled(linkedToken);
            }
            catch (Exception exception)
            {
                settle = completion => completion.TrySetException(exception);
            }
            // The caller learns the outcome only once no parser process of this job is left running.
            try { await cpuJob.ConfirmNoneRunningAsync().ConfigureAwait(false); }
            catch (ParserTerminationUnconfirmedException unconfirmed)
            {
                finishing();
                Settlement = () => _completion.TrySetException(unconfirmed);
                return;
            }
            finishing();
            Settlement = () => settle(_completion);
        }

        public override void Cancel(CancellationToken token) => _completion.TrySetCanceled(token);

        public override void Fail(Exception exception) => _completion.TrySetException(exception);
    }
}
