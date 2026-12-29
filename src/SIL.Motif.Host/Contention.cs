using System.Collections.Immutable;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Store;
using SIL.Motif.Host.Timing;

namespace SIL.Motif.Host;

/// <summary>The shared resource guarded by a <see cref="Contention"/> wait budget.</summary>
internal enum ContentionResource
{
    StoreWrite,
    ProjectParse,
    ApplyLock,
}

/// <summary>A named wait budget for a contended resource or store retry loop.</summary>
internal sealed record ContentionBudget
{
    private ContentionBudget(string name, IReadOnlyList<TimeSpan>? backoff, TimeSpan timeout, TimeSpan pollInterval)
    {
        Name = name;
        Backoff = backoff;
        Timeout = timeout;
        PollInterval = pollInterval;
    }

    internal static ContentionBudget WithBackoff(string name, params TimeSpan[] pauses) =>
        new(name, pauses, TimeSpan.Zero, TimeSpan.Zero);

    internal static ContentionBudget WithDeadline(string name, TimeSpan timeout, TimeSpan pollInterval)
    {
        if (pollInterval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(pollInterval), "Poll interval must be positive.");
        return new(name, null, timeout, pollInterval);
    }

    internal string Name { get; }
    internal IReadOnlyList<TimeSpan>? Backoff { get; }
    internal TimeSpan Timeout { get; }
    internal TimeSpan PollInterval { get; }
}

/// <summary>The outcome of awaiting a contended resource through <see cref="Contention"/>.</summary>
internal abstract record ContentionWait<T> where T : class
{
    private ContentionWait() { }
    internal sealed record Held(T Lease, long WaitedMs) : ContentionWait<T>;
    internal sealed record Refused(Refusal Refusal, long WaitedMs) : ContentionWait<T>;
}

/// <summary>The outcome of a boolean-probe <see cref="Contention.Await(ContentionResource, ContentionBudget, Func{bool}, string, CancellationToken, Action?, TimeProvider?)"/> wait.</summary>
internal abstract record ContentionResult
{
    private ContentionResult() { }
    internal sealed record Held(long WaitedMs) : ContentionResult;
    internal sealed record Refused(string Code, long WaitedMs) : ContentionResult;
}

/// <summary>
/// One wait-and-retry coordinator for contended stores and project locks, using <see cref="TimingLanes.Current"/>'s
/// clock and named budgets per caller class.
/// </summary>
internal static class Contention
{
    internal static class Budgets
    {
        internal const string StoreRetryName = "store-retry";
        internal const string TrialBeforeAssessName = "trial-before-assess";
        internal const string JobWaitName = "job-wait";
        internal const string ApplyLockName = "apply-lock";
        internal const string ProjectParseImmediateName = "project-parse-immediate";
        internal const string ProjectParseQueuedName = "project-parse-queued";
        internal const string ProjectParseHandoverName = "project-parse-handover";

        internal static TimeSpan JobWaitDefaultTimeout => PanGloss.PanGlossSlotWait.Patience;
        internal static readonly TimeSpan JobWaitPollInterval = TimeSpan.FromMilliseconds(200);
        internal static readonly TimeSpan ApplyLockPollInterval = TimeSpan.FromMilliseconds(100);
        internal static readonly TimeSpan ProjectParsePollInterval = TimeSpan.FromMilliseconds(50);
        internal static TimeSpan ProjectParseQueuedDefaultTimeout =>
            PanGloss.PanGlossSlotWait.Current?.Allowance is { } allowance
                ? allowance.Left
                : PanGloss.PanGlossSlotWait.Waiter == PanGloss.PanGlossWaiter.McpCall
                    ? PanGloss.PanGlossSlotWait.McpPatience
                    : PanGloss.PanGlossSlotWait.CommandPatience;
        internal static readonly TimeSpan ProjectParseHandoverDefaultTimeout = TimeSpan.FromSeconds(5);

        /// <summary>Short bounded backoff for quick store writes and status reads (200, 600, 1800 ms).</summary>
        internal static readonly ContentionBudget StoreRetry = ContentionBudget.WithBackoff(StoreRetryName,
            TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(600), TimeSpan.FromMilliseconds(1800));

        /// <summary>Longer bounded backoff for Trial before-side assessments (~60 s total across 4 retries).</summary>
        internal static readonly ContentionBudget TrialBeforeAssess = ContentionBudget.WithBackoff(TrialBeforeAssessName,
            TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(25));

        /// <summary>Time-bounded poll for a waiting job's store reads.</summary>
        internal static ContentionBudget JobWait(TimeSpan? timeout = null) =>
            ContentionBudget.WithDeadline(JobWaitName, timeout ?? JobWaitDefaultTimeout, JobWaitPollInterval);

        /// <summary>Time-bounded poll for <c>apply --lock-wait-timeout-ms</c> (no wait when null).</summary>
        internal static ContentionBudget ApplyLock(TimeSpan? lockWait = null) =>
            ContentionBudget.WithDeadline(ApplyLockName, lockWait ?? TimeSpan.Zero, ApplyLockPollInterval);

        /// <summary>Non-waiting probe for a project parse lease.</summary>
        internal static readonly ContentionBudget ProjectParseImmediate =
            ContentionBudget.WithDeadline(ProjectParseImmediateName, TimeSpan.Zero, ProjectParsePollInterval);

        /// <summary>Time-bounded poll for commands and queries that queue behind an active parse.</summary>
        internal static ContentionBudget ProjectParseQueued(TimeSpan? timeout = null) =>
            ContentionBudget.WithDeadline(ProjectParseQueuedName, timeout ?? ProjectParseQueuedDefaultTimeout, ProjectParsePollInterval);

        /// <summary>Short bounded poll for a worker claiming a Trial whose enqueuer is handing off the parse lease.</summary>
        internal static ContentionBudget ProjectParseHandover(TimeSpan? timeout = null) =>
            ContentionBudget.WithDeadline(ProjectParseHandoverName, timeout ?? ProjectParseHandoverDefaultTimeout, ProjectParsePollInterval);
    }

    private static readonly TestHook<ImmutableDictionary<string, ContentionBudget>> BudgetOverrides = new();
    private static readonly TestHook<Action> BusyObserver = new();

    /// <summary>Overrides one named budget for the current async flow until the returned scope is disposed.</summary>
    internal static IDisposable OverrideBudget(ContentionBudget budget)
    {
        ArgumentNullException.ThrowIfNull(budget);
        var current = BudgetOverrides.Value ?? ImmutableDictionary<string, ContentionBudget>.Empty;
        return BudgetOverrides.Set(current.SetItem(budget.Name, budget));
    }

    /// <summary>Overrides a named backoff budget's pause sequence for the current async flow.</summary>
    internal static IDisposable OverrideBackoff(string budgetName, params TimeSpan[] pauses) =>
        OverrideBudget(ContentionBudget.WithBackoff(budgetName, pauses));

    /// <summary>Notifies <paramref name="observer"/> each time a contended wait or store retry observes a busy lock in this async flow.</summary>
    internal static IDisposable ObserveStoreBusy(Action observer)
    {
        ArgumentNullException.ThrowIfNull(observer);
        return BusyObserver.Set(observer);
    }

    internal static Action? CurrentBusyObserver() => BusyObserver.Value;

    /// <summary>Takes the project's parse lease immediately without waiting, or returns <see langword="null"/> when busy.</summary>
    internal static ProjectParseLease? TryAcquireParseLease(MotifDatabase database) =>
        Await(
            ContentionResource.ProjectParse,
            Budgets.ProjectParseImmediate,
            () => ProjectParseLease.TryAcquire(database),
            _ => ProjectParseLease.BusyRefusal(),
            CancellationToken.None) is ContentionWait<ProjectParseLease>.Held held
            ? held.Lease
            : null;

    /// <summary>
    /// Waits up to <paramref name="budget"/> for <paramref name="database"/>'s parse lease, turning both timeout and
    /// cancellation into <see cref="ContentionWait{T}"/> so callers choose their own refusal.
    /// </summary>
    internal static ContentionWait<ProjectParseLease> AwaitParseLease(
        MotifDatabase database,
        ContentionBudget budget,
        CancellationToken cancellationToken,
        Action? onFirstWait = null,
        Func<TimeSpan, Refusal>? onBusy = null,
        Func<Refusal>? onCancelled = null)
    {
        try
        {
            return Await(
                ContentionResource.ProjectParse,
                budget,
                () => ProjectParseLease.TryAcquire(database),
                elapsed => onBusy is not null ? onBusy(elapsed) : ProjectParseLease.BusyRefusal(),
                cancellationToken,
                onFirstWait);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new ContentionWait<ProjectParseLease>.Refused(
                onCancelled is not null ? onCancelled() : ProjectParseLease.BusyRefusal(),
                0);
        }
    }

    /// <summary>
    /// Waits up to <see cref="Budgets.ProjectParseQueued"/> for <paramref name="database"/>'s parse lease, invoking
    /// <paramref name="onWait"/> once if contended and returning <see langword="null"/> for <c>WaitedMs</c> when admitted immediately.
    /// </summary>
    internal static (ProjectParseLease? Lease, long? WaitedMs, Refusal? Refusal) AwaitQueuedParseLease(
        MotifDatabase database,
        Action onWait,
        Func<Refusal> onCancelled,
        CancellationToken cancellationToken,
        Func<TimeSpan, Refusal>? onBusy = null)
    {
        var waited = false;
        var wait = AwaitParseLease(
            database,
            Budgets.ProjectParseQueued(),
            cancellationToken,
            onFirstWait: () =>
            {
                waited = true;
                onWait();
            },
            onBusy: onBusy ?? (elapsed => ProjectParseLease.BusyRefusal(elapsed)),
            onCancelled: onCancelled);
        return wait switch
        {
            ContentionWait<ProjectParseLease>.Held held => (held.Lease, waited ? held.WaitedMs : null, null),
            ContentionWait<ProjectParseLease>.Refused refused => (null, null, refused.Refusal),
            _ => throw new InvalidOperationException("Unexpected contention outcome."),
        };
    }

    /// <summary>Awaits a resource using a named budget on <see cref="TimingLanes.Current"/>'s clock.</summary>
    internal static ContentionWait<T> Await<T>(
        ContentionResource resource,
        ContentionBudget budget,
        Func<T?> tryAcquire,
        Func<TimeSpan, Refusal> onBusy,
        CancellationToken cancellationToken,
        Action? onFirstWait = null,
        TimeProvider? clock = null) where T : class
    {
        _ = resource;
        var resolved = Resolve(budget);
        if (resolved.Backoff is not null)
            throw new ArgumentException($"Budget '{budget.Name}' has no deadline.", nameof(budget));
        var lane = TimingLanes.Current;
        clock ??= lane.Clock;
        var started = clock.GetTimestamp();
        var waited = false;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (tryAcquire() is { } held)
            {
                var elapsedMs = waited ? Math.Max(0L, (long)clock.GetElapsedTime(started).TotalMilliseconds) : 0L;
                return new ContentionWait<T>.Held(held, elapsedMs);
            }
            BusyObserver.Value?.Invoke();
            var elapsed = clock.GetElapsedTime(started);
            if (elapsed >= resolved.Timeout)
                return new ContentionWait<T>.Refused(onBusy(elapsed), Math.Max(0L, (long)elapsed.TotalMilliseconds));
            if (!waited)
            {
                waited = true;
                onFirstWait?.Invoke();
            }
            var remaining = resolved.Timeout - elapsed;
            var delay = remaining < resolved.PollInterval ? remaining : resolved.PollInterval;
            WaitSync(lane, delay, cancellationToken);
        }
    }

    /// <summary>Awaits a boolean probe using a named budget on <see cref="TimingLanes.Current"/>'s clock.</summary>
    internal static ContentionResult Await(
        ContentionResource resource,
        ContentionBudget budget,
        Func<bool> tryAcquire,
        string refusalCode,
        CancellationToken cancellationToken,
        Action? onFirstWait = null,
        TimeProvider? clock = null)
    {
        var marker = new object();
        var outcome = Await(resource, budget, () => tryAcquire() ? marker : null,
            _ => new Refusal(refusalCode, FailureReason.Busy, "Resource is busy."),
            cancellationToken, onFirstWait, clock);
        return outcome switch
        {
            ContentionWait<object>.Held held => new ContentionResult.Held(held.WaitedMs),
            ContentionWait<object>.Refused refused => new ContentionResult.Refused(refused.Refusal.Code, refused.WaitedMs),
            _ => throw new InvalidOperationException("Unexpected contention outcome."),
        };
    }

    /// <summary>Runs <paramref name="work"/>, retrying only when SQLite BUSY/LOCKED is in the exception chain.</summary>
    internal static void RunStore(ContentionBudget budget, Action work, CancellationToken cancellationToken = default) =>
        RunStore<object?>(budget, () => { work(); return null; }, cancellationToken: cancellationToken);

    /// <summary>Runs <paramref name="work"/>, retrying only when SQLite BUSY/LOCKED is in the exception chain.</summary>
    internal static T RunStore<T>(
        ContentionBudget budget,
        Func<T> work,
        Action<Exception, TimeSpan, int, int>? onBusyRetry = null,
        Action? beforeRetry = null,
        CancellationToken cancellationToken = default)
    {
        var backoff = Resolve(budget).Backoff
            ?? throw new ArgumentException($"Budget '{budget.Name}' has no backoff sequence.", nameof(budget));
        var lane = TimingLanes.Current;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return work();
            }
            catch (Exception exception) when (attempt < backoff.Count && SqliteConnections.IsBusyInChain(exception))
            {
                BusyObserver.Value?.Invoke();
                var pause = backoff[attempt];
                onBusyRetry?.Invoke(exception, pause, attempt + 1, backoff.Count);
                WaitSync(lane, pause, cancellationToken);
                beforeRetry?.Invoke();
            }
        }
    }

    /// <summary>Runs <paramref name="operation"/>, retrying on SQLite BUSY/LOCKED (and optionally on <see cref="FailureReason.Busy"/> outcomes).</summary>
    internal static CommandOutcome<T> RunStoreOutcome<T>(
        ContentionBudget budget,
        Func<CommandOutcome<T>> operation,
        bool retryBusyOutcome = true,
        Action<Exception, TimeSpan, int, int>? onBusyRetry = null,
        Action? beforeRetry = null,
        CancellationToken cancellationToken = default) where T : class?
    {
        var backoff = Resolve(budget).Backoff
            ?? throw new ArgumentException($"Budget '{budget.Name}' has no backoff sequence.", nameof(budget));
        var lane = TimingLanes.Current;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var outcome = operation();
                if (retryBusyOutcome && attempt < backoff.Count && outcome.Refusal?.Reason == FailureReason.Busy)
                {
                    BusyObserver.Value?.Invoke();
                    WaitSync(lane, backoff[attempt], cancellationToken);
                    beforeRetry?.Invoke();
                    continue;
                }
                return outcome;
            }
            catch (Exception exception) when (attempt < backoff.Count && SqliteConnections.IsBusyInChain(exception))
            {
                BusyObserver.Value?.Invoke();
                var pause = backoff[attempt];
                onBusyRetry?.Invoke(exception, pause, attempt + 1, backoff.Count);
                WaitSync(lane, pause, cancellationToken);
                beforeRetry?.Invoke();
            }
        }
    }

    /// <summary>Runs one store operation on a worker task, turning SQLite BUSY/LOCKED into <see cref="FailureReason.Busy"/>.</summary>
    internal static async Task<CommandOutcome<T>> TryRunStoreAsync<T>(
        Func<CommandOutcome<T>> operation, CancellationToken deadline) where T : class?
    {
        try { return await Task.Run(operation, deadline).WaitAsync(deadline).ConfigureAwait(false); }
        catch (Exception exception) when (SqliteConnections.IsBusyInChain(exception))
        {
            return CommandOutcome<T>.Refused(new Refusal(
                RefusalCodes.ProjectBusy, FailureReason.Busy, "The project store is busy."));
        }
    }

    /// <summary>Runs one store operation, retrying while the store is busy until <paramref name="budget"/> expires or cancellation is requested.</summary>
    internal static async Task<CommandOutcome<T>> RunStoreWithinAsync<T>(
        Func<CommandOutcome<T>> operation,
        ContentionBudget budget,
        Func<CommandOutcome<T>> onCancelled,
        Func<TimeSpan, CommandOutcome<T>> onTimeout,
        CancellationToken cancellationToken,
        TimeProvider? clock = null) where T : class?
    {
        var resolved = Resolve(budget);
        if (resolved.Backoff is not null)
            throw new ArgumentException($"Budget '{budget.Name}' has no deadline.", nameof(budget));
        var lane = TimingLanes.Current;
        clock ??= lane.Clock;
        var started = clock.GetTimestamp();
        while (true)
        {
            var outcome = await TryRunStoreAsync(operation, CancellationToken.None).ConfigureAwait(false);
            if (outcome.Succeeded || outcome.Refusal?.Reason != FailureReason.Busy) return outcome;
            BusyObserver.Value?.Invoke();
            if (cancellationToken.IsCancellationRequested)
                return onCancelled();
            var elapsed = clock.GetElapsedTime(started);
            if (elapsed >= resolved.Timeout)
                return onTimeout(resolved.Timeout);
            var remaining = resolved.Timeout - elapsed;
            var delay = remaining < resolved.PollInterval ? remaining : resolved.PollInterval;
            try { await DelayAsync(lane, delay, cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
    }

    private static ContentionBudget Resolve(ContentionBudget budget) =>
        BudgetOverrides.Value is { } map && map.TryGetValue(budget.Name, out var overridden) ? overridden : budget;

    private static void WaitSync(ITimingLane lane, TimeSpan delay, CancellationToken cancellationToken)
    {
        if (delay <= TimeSpan.Zero)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return;
        }
        if (ReferenceEquals(lane, RealLane.Instance))
        {
            if (cancellationToken.WaitHandle.WaitOne(delay))
                cancellationToken.ThrowIfCancellationRequested();
            return;
        }
        DelayAsync(lane, delay, cancellationToken).GetAwaiter().GetResult();
    }

    private static Task DelayAsync(ITimingLane lane, TimeSpan delay, CancellationToken cancellationToken)
    {
        if (delay <= TimeSpan.Zero)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled(cancellationToken);
        if (ReferenceEquals(lane, RealLane.Instance))
            return Task.Delay(delay, cancellationToken);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationTokenRegistration registration = default;
        var timer = lane.After(delay, () =>
        {
            done.TrySetResult();
            registration.Dispose();
        });
        if (cancellationToken.CanBeCanceled)
        {
            registration = cancellationToken.Register(() =>
            {
                timer.Dispose();
                done.TrySetCanceled(cancellationToken);
            });
            if (done.Task.IsCompleted) registration.Dispose();
        }
        return done.Task;
    }
}
