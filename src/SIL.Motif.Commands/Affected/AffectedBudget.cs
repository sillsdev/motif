using System.Globalization;
using SIL.Motif.Host.Config;
using SIL.Motif.Worker.Jobs;

namespace SIL.Motif.Commands.Affected;

/// <summary>
/// The one time budget of an Affected Set computation (<c>query affected</c> and a Trial's freeze alike): both screen sides and
/// the read of their rows spend it. Past it the computation ends in a labelled whole-corpus fallback, never in an unbounded wait.
/// </summary>
/// <remarks>
/// <see cref="Token"/> fires at the deadline once active budget time runs out, so a side that is still running is stopped and its
/// process killed. For interactive <c>query affected</c> (<see cref="BoundSlotWait"/> true), waiting for the machine's parser slots
/// also spends the budget and takes at most a third of the total over both sides. For a Trial (<see cref="BoundSlotWait"/> false),
/// slot waiting pauses the budget and waits until a slot is granted or the Trial is cancelled.
/// </remarks>
internal sealed class AffectedBudget : IDisposable
{
    /// <summary>The total a computation gets when nothing else is set.</summary>
    internal static readonly TimeSpan DefaultTotal = TimeSpan.FromMinutes(30);

    /// <summary>The share of the total the machine-wide slot wait may take, over both sides.</summary>
    internal const int SlotWaitDivisor = 3;

    /// <summary>The longest budget in milliseconds (24 hours); a larger one is refused.</summary>
    internal const long MaximumMs = ProjectConfiguration.AffectedBudgetMaximumMs;

    /// <summary>The whole-corpus reason when the slot wait spent its share.</summary>
    internal const string SlotsReason = ScreenRecords.Slots;

    /// <summary>The whole-corpus reason when the total ran out during a side or the read of its rows.</summary>
    internal static readonly string TotalReason = $"{AffectedFallbacks.ScreenUnavailable}:budget";

    private readonly object _gate = new();
    private readonly TimeProvider _clock;
    private readonly long _started;
    private readonly CancellationTokenSource _deadline;
    private readonly ITimer _deadlineTimer;
    private long _activeStarted;
    private TimeSpan _activeSpent;
    private long _slotWaitStarted;
    private bool _waitingForSlot;
    private bool _disposed;
    private TimeSpan _slotWait;

    /// <summary>Starts the clock now.</summary>
    /// <param name="total">The whole budget; must be positive.</param>
    /// <param name="clock">The time source; tests pass a manual one.</param>
    /// <param name="boundSlotWait">True to bound slot waits at a third of the total and charge them to the budget; false to pause the budget while waiting for a slot.</param>
    internal AffectedBudget(TimeSpan total, TimeProvider? clock = null, bool boundSlotWait = true)
    {
        if (total <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(total), "A budget must be positive.");
        Total = total;
        BoundSlotWait = boundSlotWait;
        _clock = clock ?? TimeProvider.System;
        _started = _clock.GetTimestamp();
        _activeStarted = _started;
        _deadline = new CancellationTokenSource();
        _deadlineTimer = _clock.CreateTimer(OnDeadline, null, total, Timeout.InfiniteTimeSpan);
    }

    /// <summary>The caller's budget in milliseconds, else the project's, else <see cref="DefaultTotal"/>; there is no unbounded value.</summary>
    internal static AffectedBudget Resolve(long? requestedMs, long? projectMs, TimeProvider? clock = null, bool boundSlotWait = true) =>
        new(TimeSpan.FromMilliseconds(requestedMs ?? projectMs ?? DefaultTotal.TotalMilliseconds), clock, boundSlotWait);

    /// <summary>Whether waiting for the machine's parser slots is bounded by a third of <see cref="Total"/> and charged to the budget.</summary>
    internal bool BoundSlotWait { get; }

    /// <summary>The whole budget.</summary>
    internal TimeSpan Total { get; }

    /// <summary>The time spent against the budget since it started (excluding slot waits when <see cref="BoundSlotWait"/> is false).</summary>
    internal TimeSpan Elapsed
    {
        get
        {
            if (BoundSlotWait) return _clock.GetElapsedTime(_started);
            lock (_gate) return ActiveElapsedLocked();
        }
    }

    /// <summary>The active non-wait time spent so far, in both modes.</summary>
    internal TimeSpan ActiveElapsed
    {
        get
        {
            if (!BoundSlotWait) return Elapsed;
            var active = Elapsed - SlotWait;
            return active > TimeSpan.Zero ? active : TimeSpan.Zero;
        }
    }

    /// <summary>The time left; zero once spent.</summary>
    internal TimeSpan Remaining
    {
        get
        {
            var elapsed = Elapsed;
            return Total > elapsed ? Total - elapsed : TimeSpan.Zero;
        }
    }

    /// <summary>Whether the total is spent.</summary>
    internal bool Exhausted => Remaining == TimeSpan.Zero;

    /// <summary>Cancelled at the deadline.</summary>
    internal CancellationToken Token => _deadline.Token;

    /// <summary>How long the slot waits of the sides took so far.</summary>
    internal TimeSpan SlotWait
    {
        get
        {
            lock (_gate)
                return _slotWait + (_waitingForSlot ? _clock.GetElapsedTime(_slotWaitStarted) : TimeSpan.Zero);
        }
    }

    /// <summary>
    /// The longest the next slot wait may take: what is left of a third of the total (never more than what is left)
    /// when <see cref="BoundSlotWait"/> is true, or <see langword="null"/> to wait until a slot is granted or cancelled.
    /// </summary>
    internal TimeSpan? SlotWaitAllowance
    {
        get
        {
            if (!BoundSlotWait) return null;
            var share = Total / SlotWaitDivisor - SlotWait;
            var remaining = Remaining;
            var allowance = share < remaining ? share : remaining;
            return allowance > TimeSpan.Zero ? allowance : TimeSpan.Zero;
        }
    }

    /// <summary>Records one side's slot wait against the share when <see cref="BoundSlotWait"/> is true.</summary>
    internal void AddSlotWait(TimeSpan waited)
    {
        if (!BoundSlotWait) return;
        lock (_gate) _slotWait += waited;
    }

    /// <summary>Pauses the budget clock while waiting for a machine parser slot (no-op when <see cref="BoundSlotWait"/> is true).</summary>
    internal void BeginSlotWait()
    {
        if (BoundSlotWait) return;
        lock (_gate)
        {
            if (_disposed || _waitingForSlot) return;
            var now = _clock.GetTimestamp();
            _activeSpent += _clock.GetElapsedTime(_activeStarted, now);
            _slotWaitStarted = now;
            _waitingForSlot = true;
            _deadlineTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>Resumes the budget clock after a machine parser slot wait ends (no-op when <see cref="BoundSlotWait"/> is true or not waiting).</summary>
    internal void EndSlotWait()
    {
        if (BoundSlotWait) return;
        lock (_gate)
        {
            if (_disposed || !_waitingForSlot) return;
            var now = _clock.GetTimestamp();
            _slotWait += _clock.GetElapsedTime(_slotWaitStarted, now);
            _waitingForSlot = false;
            _activeStarted = now;
            _deadlineTimer.Change(RemainingLocked(), Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>The side that was running when the budget ran out, or null.</summary>
    internal string? ExceededDuring { get; private set; }

    /// <summary>Whether the budget ended the computation.</summary>
    internal bool Exceeded => ExceededDuring is not null;

    /// <summary>Marks the budget as what ended the computation during <paramref name="phase"/> (before, after, rows or slots).</summary>
    internal void MarkExceeded(string phase) => ExceededDuring ??= phase;

    /// <summary>The phase most recently started, for the diagnostics.</summary>
    internal string? Phase { get; set; }

    /// <summary>The cap of one side: the parser's own formula, held to what is left.</summary>
    internal TimeSpan Cap(TimeSpan formula, out bool boundByBudget)
    {
        var remaining = Remaining;
        boundByBudget = formula == Timeout.InfiniteTimeSpan || remaining <= formula;
        return boundByBudget ? (remaining > TimeSpan.Zero ? remaining : TimeSpan.FromMilliseconds(1)) : formula;
    }

    /// <summary>One line naming the budget and what it spent, for a notice or a diagnostic.</summary>
    public override string ToString() => string.Create(CultureInfo.InvariantCulture,
        $"total {(long)Total.TotalMilliseconds} ms, used {(long)Elapsed.TotalMilliseconds} ms, slot wait {(long)SlotWait.TotalMilliseconds} ms");

    private TimeSpan ActiveElapsedLocked() =>
        _activeSpent + (_waitingForSlot ? TimeSpan.Zero : _clock.GetElapsedTime(_activeStarted));

    private TimeSpan RemainingLocked()
    {
        var elapsed = ActiveElapsedLocked();
        return Total > elapsed ? Total - elapsed : TimeSpan.Zero;
    }

    private void OnDeadline(object? _)
    {
        lock (_gate)
        {
            if (_disposed || _waitingForSlot) return;
            var remaining = RemainingLocked();
            if (remaining > TimeSpan.Zero)
            {
                _deadlineTimer.Change(remaining, Timeout.InfiniteTimeSpan);
                return;
            }
        }
        try { _deadline.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        _deadlineTimer.Dispose();
        _deadline.Dispose();
    }
}
