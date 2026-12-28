using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Output;
using SIL.Motif.Host.Timing;

namespace SIL.Motif.Worker.Jobs;

/// <summary>
/// Claims queued work for one project, runs it, and records what became of it.
/// </summary>
/// <remarks>
/// <para>
/// The loop is the only thing that ever calls <see cref="JobClaims.Claim"/>. It polls because
/// SQLite has no way to be told that a row appeared, and it jitters that poll so two runners started
/// together do not contend on every tick.
/// </para>
/// <para>
/// Every claimed row reaches a terminal state before this returns, including when the loop is being
/// cancelled. A row left running under a lease nobody will renew is unclaimable until that lease expires,
/// which is a delay a user would experience as the product having lost their work.
/// </para>
/// </remarks>
public sealed class JobRunnerLoop
{
    /// <summary>
    /// Runs one claimed job. Throwing fails it; returning a <see cref="JobOutcome"/> finishes it with
    /// that terminal status. Returning <c>null</c> means the handler already left the row exactly where
    /// it belongs — terminal or not — and the loop must not touch it again.
    /// </summary>
    public delegate Task<JobOutcome?> Handler(ClaimedJob job, CancellationToken cancellationToken);

    private static readonly TimeSpan HeartbeatShare = TimeSpan.FromSeconds(1);
    private readonly IJobClaimProtocol _claims;
    private readonly string _projectKey;
    private readonly string _ownerId;
    private readonly TimeSpan _lease;
    private readonly TimeSpan _poll;
    private readonly IReadOnlyDictionary<string, Handler> _handlers;
    private readonly ITimingLane _lane;
    private readonly TimeProvider _timeProvider;
    private readonly Random _jitter = new();

    internal Func<JobRecord, Task>? AfterTerminal { get; set; }
    internal Action<JobRecord>? AfterExit { get; set; }

    /// <summary>Creates a loop bound to one project's queue and the kinds it can run.</summary>
    public JobRunnerLoop(JobClaims claims, string projectKey, string ownerId, TimeSpan lease,
        TimeSpan poll, IReadOnlyDictionary<string, Handler> handlers)
        : this((IJobClaimProtocol)claims, projectKey, ownerId, lease, poll, handlers)
    {
    }

    internal JobRunnerLoop(IJobClaimProtocol claims, string projectKey, string ownerId, TimeSpan lease,
        TimeSpan poll, IReadOnlyDictionary<string, Handler> handlers, ITimingLane? lane = null)
    {
        _claims = claims ?? throw new ArgumentNullException(nameof(claims));
        _projectKey = projectKey ?? throw new ArgumentNullException(nameof(projectKey));
        _ownerId = ownerId ?? throw new ArgumentNullException(nameof(ownerId));
        if (lease <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(lease));
        _lease = lease;
        _poll = poll;
        _handlers = handlers ?? throw new ArgumentNullException(nameof(handlers));
        _lane = lane ?? RealLane.Instance;
        _timeProvider = _lane.Clock;
    }

    /// <summary>Runs every job it can claim, then returns once the queue is empty.</summary>
    public async Task RunUntilIdleAsync(CancellationToken cancellationToken)
    {
        // Once each per pass: a job that cannot reach a terminal state stays claimable forever.
        var attempted = new HashSet<string>(StringComparer.Ordinal);
        while (true)
        {
            var claimed = _claims.Claim(_projectKey, _ownerId, Now(), _lease);
            if (claimed is null) return;
            if (!attempted.Add(claimed.JobId)) return;
            await RunOneAsync(claimed, cancellationToken).ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested) return;
            if (_poll > TimeSpan.Zero)
                await Task.Delay(Jittered(_poll), _timeProvider, CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>Reads this project's next claimable row's identity and position, without claiming it.</summary>
    internal JobQueueHead? PeekHead() => _claims.PeekHead(_projectKey, Now());

    /// <summary>Claims this project's next due row, or returns null when nothing is claimable right now.</summary>
    internal JobRecord? TryClaim() => _claims.Claim(_projectKey, _ownerId, Now(), _lease);

    /// <summary>Runs one already-claimed row to a terminal state, or leaves it exactly where a handler parked it.</summary>
    internal Task RunClaimedAsync(JobRecord claimed, CancellationToken cancellationToken) =>
        RunOneAsync(claimed, cancellationToken);

    /// <summary>As above, for a job whose execution lock the caller already holds and this releases.</summary>
    internal Task RunClaimedAsync(JobRecord claimed, WorkerMutexOwner heldExecution,
        CancellationToken cancellationToken) => RunOneAsync(claimed, cancellationToken, heldExecution);

    private async Task RunOneAsync(JobRecord claimed, CancellationToken cancellationToken,
        WorkerMutexOwner? heldExecution = null)
    {
        if (!_handlers.TryGetValue(claimed.Kind, out var handler))
        {
            FinishWithDetail(claimed, JobStatus.Failed, JobFailureCategory.Unknown,
                "No handler is registered for job kind '" + claimed.Kind + "'.");
            await NotifyTerminal(claimed).ConfigureAwait(false);
            return;
        }

        using var beating = new CancellationTokenSource();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var claimLost = 0;
        var parked = false;
        var cleanup = JobClaims.TracksExecution(claimed.Kind) ? new PanGlossCleanupScope() : null;
        using var cleanupScope = PanGlossCleanupScope.Use(cleanup);
        var heartbeat = HeartbeatAsync(claimed, beating.Token, linked,
            () => Interlocked.Exchange(ref claimLost, 1));
        var execution = heldExecution;
        ClaimedJob? job = null;
        using var memoryCommand = SIL.Motif.Host.MemoryBudget.Command("job " + claimed.Kind);
        try
        {
            job = _claims.Wrap(claimed);
            job.StopHeartbeatAsync = async () =>
            {
                try { beating.Cancel(); }
                catch (ObjectDisposedException) { }
                try { await heartbeat.ConfigureAwait(false); }
                catch (OperationCanceledException) { }
            };
            if (JobClaims.TracksExecution(claimed.Kind))
            {
                execution ??= JobClaims.ExecutionLock(job.Database.FullPath, claimed.JobId);
                while (!execution.TryAcquire())
                    await Task.Delay(TimeSpan.FromMilliseconds(200), linked.Token).ConfigureAwait(false);
                var current = new JobRepository(job.Database).Get(claimed.JobId);
                if (current is null || current.ClaimToken != claimed.ClaimToken || JobStateMachine.IsTerminal(current.Status))
                {
                    Interlocked.Exchange(ref claimLost, 1);
                    return;
                }
                if (current.CancellationRequested)
                {
                    linked.Cancel();
                }
            }
            linked.Token.ThrowIfCancellationRequested();
            JobOutcome? outcome;
            // Every pangloss run this job makes is recorded under its id and goes when the job does.
            using (SIL.Motif.Host.PanGloss.PanGlossInvocationStore.BeginScope(claimed.JobId))
                outcome = await handler(job, linked.Token).ConfigureAwait(false);
            if (!PersistCleanup()) return;
            if (outcome is not null && Volatile.Read(ref claimLost) == 0)
                Finish(claimed, outcome.Status, outcome.Category, outcome.ResultJson);
            else if (outcome is null) parked = true;
        }
        catch (OperationCanceledException)
        {
            if (Volatile.Read(ref claimLost) == 0 && PersistCleanup())
                FinishWithDetail(claimed, JobStatus.Cancelled, JobFailureCategory.Cancellation,
                    heldExecution is null ? "The runner stopped." : "The command was cancelled before the job finished.");
        }
        catch (Exception exception)
        {
            if (Volatile.Read(ref claimLost) == 0 && PersistCleanup())
                Finish(claimed, JobStatus.Failed, JobFailureDetail.Category(exception) ?? JobFailureCategory.Unknown,
                    JobFailureDetail.Serialize(exception, claimed.Kind == TrialJobHandler.TrialKind));
        }
        finally
        {
            beating.Cancel();
            try { await heartbeat.ConfigureAwait(false); } catch (OperationCanceledException) { }
            catch (Exception exception) { ReportHeartbeatFailure(claimed, exception); }
            try
            {
                if (parked && Volatile.Read(ref claimLost) == 0) ReleaseParkedClaim(claimed);
                if (Volatile.Read(ref claimLost) == 0) await NotifyTerminal(claimed).ConfigureAwait(false);
            }
            finally
            {
                execution?.Dispose();
                if (AfterExit is { } afterExit)
                {
                    try { afterExit(claimed); }
                    catch (Exception) { }
                }
            }
        }

        bool PersistCleanup()
        {
            if (cleanup?.Unconfirmed != true || job is null) return true;
            try
            {
                new JobRepository(job.Database).MarkCleanupUnconfirmed(claimed.JobId);
                return true;
            }
            catch (Exception exception)
            {
                ReportHeartbeatFailure(claimed, exception);
                return false;
            }
        }
    }

    private async Task NotifyTerminal(JobRecord claimed)
    {
        if (AfterTerminal is not { } afterTerminal) return;
        try { await afterTerminal(claimed).ConfigureAwait(false); }
        catch (Exception exception)
        {
            try { InvocationOutput.Notice(NoticeKinds.Warning, "warning: follow-on work for job '" + claimed.JobId + "' failed: " + exception.Message); }
            catch (Exception) { }
        }
    }

    private void ReleaseParkedClaim(JobRecord claimed)
    {
        try
        {
            if (!_claims.ReleaseParked(claimed.JobId, claimed.ClaimToken!) && _claims.IsCancellationRequested(claimed.JobId))
                Finish(claimed, JobStatus.Cancelled, JobFailureCategory.Cancellation, null);
        }
        catch (Exception exception) { ReportHeartbeatFailure(claimed, exception); }
    }

    /// Cancels <paramref name="cancelIfRequested"/> the first heartbeat after <c>jobs cancel</c> sets the flag.
    private Task HeartbeatAsync(JobRecord claimed, CancellationToken stopping,
        CancellationTokenSource cancelIfRequested, Action claimLost)
    {
        var interval = _lease < HeartbeatShare * 3 ? _lease / 3 : HeartbeatShare;
        // Its own thread: a lease renewal that waits for a pool thread can lapse the claim under load.
        return _lane.Watch("heartbeat", interval, () =>
        {
            try
            {
                if (!_claims.Renew(claimed.JobId, claimed.ClaimToken!, Now(), _lease))
                {
                    if (stopping.IsCancellationRequested) return false;
                    // A Trial commits completed inside its publication transaction before returning from the handler.
                    if (_claims.IsCompletedByClaim(claimed.JobId, claimed.ClaimToken!)) return false;
                    claimLost();
                    ReportHeartbeatFailure(claimed, new InvalidOperationException("The job lease is no longer held."));
                    cancelIfRequested.Cancel();
                    return false;
                }
                if (_claims.IsCancellationRequested(claimed.JobId))
                {
                    cancelIfRequested.Cancel();
                }
            }
            catch (Exception exception)
            {
                ReportHeartbeatFailure(claimed, exception);
            }
            return true;
        }, stopping, tickFirst: false);
    }

    private static void ReportHeartbeatFailure(JobRecord claimed, Exception exception)
    {
        try { InvocationOutput.Notice(NoticeKinds.Warning, "warning: heartbeat for job '" + claimed.JobId + "' failed: " + exception.Message); }
        catch (Exception) { }
    }

    /// A handler's own <see cref="JobOutcome.ResultJson"/> is already structured JSON; write it as-is.
    private void Finish(JobRecord claimed, JobStatus status, JobFailureCategory category, string? resultJson)
    {
        try
        {
            if (!_claims.Finish(claimed.JobId, claimed.ClaimToken!, status, category, resultJson))
                InvocationOutput.Notice(NoticeKinds.Info, claimed.JobId + " is no longer this runner's to finish.");
        }
        catch (Exception exception)
        {
            // Reported, not thrown: one unfinishable job must not strand every job behind it.
            InvocationOutput.Notice(NoticeKinds.Info, "could not finish " + claimed.JobId + ": " + exception.Message);
        }
    }

    // The loop's own generic failure paths carry a plain message; wrap it the same way every one does.
    private void FinishWithDetail(JobRecord claimed, JobStatus status, JobFailureCategory category, string detail) =>
        Finish(claimed, status, category, JsonSerializer.Serialize(new { detail }));

    private TimeSpan Jittered(TimeSpan interval) =>
        interval + TimeSpan.FromMilliseconds(_jitter.Next(0, (int)interval.TotalMilliseconds + 1));

    private string Now() => JobTimestamp.FormatUtc(_timeProvider.GetUtcNow());
}

/// <summary>The terminal status a <see cref="JobRunnerLoop.Handler"/> asks the loop to finish a job with.</summary>
/// <param name="Status">Must be one <see cref="JobStateMachine.IsTerminal"/> accepts from <c>running</c>.</param>
/// <param name="Category">The failure category the terminal status requires; <c>none</c> for a success.</param>
/// <param name="ResultJson">Already-structured JSON, written verbatim rather than wrapped.</param>
public sealed record JobOutcome(JobStatus Status, JobFailureCategory Category = JobFailureCategory.None,
    string? ResultJson = null)
{
    /// <summary>The ordinary successful outcome: no result payload, no failure category.</summary>
    public static readonly JobOutcome Completed = new(JobStatus.Completed);
}
