using System.Globalization;
using SIL.Motif.Host.Config;

namespace SIL.Motif.Commands.Affected;

/// <summary>
/// The one time budget of an Affected Set computation (<c>query affected</c> and a Trial's freeze alike): the wait for the
/// machine's parser slots, both screen sides and the read of their rows all spend it. Past it the computation ends in a labelled
/// whole-corpus fallback, never in an unbounded wait.
/// </summary>
/// <remarks>
/// <see cref="Token"/> fires at the deadline whatever the parser is doing, so a side that is still waiting for a slot or still
/// running is stopped and its process killed. The slot wait takes at most a third of the total, counted over both sides.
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
    internal static readonly string SlotsReason = $"{AffectedFallbacks.ScreenUnavailable}:budget-slots";

    /// <summary>The whole-corpus reason when the total ran out during a side or the read of its rows.</summary>
    internal static readonly string TotalReason = $"{AffectedFallbacks.ScreenUnavailable}:budget";

    private readonly TimeProvider _clock;
    private readonly long _started;
    private readonly CancellationTokenSource _deadline;
    private TimeSpan _slotWait;

    /// <summary>Starts the clock now.</summary>
    /// <param name="total">The whole budget; must be positive.</param>
    /// <param name="clock">The time source; tests pass a manual one.</param>
    internal AffectedBudget(TimeSpan total, TimeProvider? clock = null)
    {
        if (total <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(total), "A budget must be positive.");
        Total = total;
        _clock = clock ?? TimeProvider.System;
        _started = _clock.GetTimestamp();
        _deadline = new CancellationTokenSource(total, _clock);
    }

    /// <summary>The caller's budget in milliseconds, else the project's, else <see cref="DefaultTotal"/>; there is no unbounded value.</summary>
    internal static AffectedBudget Resolve(long? requestedMs, long? projectMs, TimeProvider? clock = null) =>
        new(TimeSpan.FromMilliseconds(requestedMs ?? projectMs ?? DefaultTotal.TotalMilliseconds), clock);

    /// <summary>The time source every wait and estimate of the computation reads.</summary>
    internal TimeProvider Clock => _clock;

    /// <summary>The whole budget.</summary>
    internal TimeSpan Total { get; }

    /// <summary>The time spent since the budget started.</summary>
    internal TimeSpan Elapsed => _clock.GetElapsedTime(_started);

    /// <summary>The time left; zero once spent.</summary>
    internal TimeSpan Remaining => Total > Elapsed ? Total - Elapsed : TimeSpan.Zero;

    /// <summary>Whether the total is spent.</summary>
    internal bool Exhausted => Remaining == TimeSpan.Zero;

    /// <summary>Cancelled at the deadline.</summary>
    internal CancellationToken Token => _deadline.Token;

    /// <summary>How long the slot waits of the sides took so far.</summary>
    internal TimeSpan SlotWait => _slotWait;

    /// <summary>The longest the next slot wait may take: what is left of a third of the total, and never more than what is left.</summary>
    internal TimeSpan SlotWaitAllowance
    {
        get
        {
            var share = Total / SlotWaitDivisor - _slotWait;
            var allowance = share < Remaining ? share : Remaining;
            return allowance > TimeSpan.Zero ? allowance : TimeSpan.Zero;
        }
    }

    /// <summary>Records one side's slot wait against the share.</summary>
    internal void AddSlotWait(TimeSpan waited) => _slotWait += waited;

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
        $"total {(long)Total.TotalMilliseconds} ms, used {(long)Elapsed.TotalMilliseconds} ms, slot wait {(long)_slotWait.TotalMilliseconds} ms");

    public void Dispose() => _deadline.Dispose();
}
