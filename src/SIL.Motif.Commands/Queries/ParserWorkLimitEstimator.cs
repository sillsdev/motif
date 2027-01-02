using SIL.Motif.Contract.Assess;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Parser;

namespace SIL.Motif.Commands.Queries;

/// <summary>The measured or fallback parser time for one analysis attempt.</summary>
public sealed record ParserAttemptRate(decimal MillisecondsPerAttempt, bool IsTypicalMachine);

/// <summary>The estimated word duration and saved time cap for one finite analysis-parser work limit.</summary>
public sealed record ParserWorkLimitEstimate(
    decimal EstimatedMilliseconds,
    long? PerWordTimeLimitMs,
    bool IsTypicalMachine)
{
    /// <summary>Whether the worked-out <see cref="PerWordTimeLimitMs"/> was capped at <see cref="ParserWorkLimitEstimator.MaxPerWordTimeLimitMs"/>.</summary>
    public bool CeilingApplied { get; init; }

    /// <summary>The uncapped rounded-up time limit in milliseconds when <see cref="CeilingApplied"/> is true and it fits in <see cref="long"/>.</summary>
    public long? UnclampedPerWordTimeLimitMs { get; init; }
}

/// <summary>Derives setup estimates from stored parser timing or a documented typical-machine rate.</summary>
public static class ParserWorkLimitEstimator
{
    /// <summary>The fallback rate estimates 250,000 analysis attempts per second.</summary>
    public const decimal TypicalMachineMillisecondsPerAttempt = 0.004m;

    /// <summary>
    /// The upper bound on a worked-out per-word time limit in milliseconds (6 minutes), so multiplying by
    /// <see cref="ParseRunLimits.SafetyNetFactor"/> yields the one-hour <see cref="ParseRunLimits.SafetyNetCeiling"/>.
    /// </summary>
    public const long MaxPerWordTimeLimitMs = 360_000;

    /// <summary>The fallback rate used before an Assessment has usable parser statistics.</summary>
    public static ParserAttemptRate TypicalMachineRate { get; } =
        new(TypicalMachineMillisecondsPerAttempt, IsTypicalMachine: true);

    /// <summary>The rate measured by summed parser work and elapsed time, or the typical rate without both.</summary>
    /// <param name="parserWork">The parser work of the words that have both a time and work.</param>
    /// <param name="elapsedMs">The elapsed milliseconds of those words.</param>
    public static ParserAttemptRate FromTotals(decimal parserWork, decimal elapsedMs) =>
        // An attempt is a fixed number of parser work units, so the rate per attempt follows from the rate per work.
        parserWork > 0 && elapsedMs > 0
            ? new ParserAttemptRate(elapsedMs * ParserWorkLimit.WorkPerAttempt / parserWork, IsTypicalMachine: false)
            : TypicalMachineRate;

    /// <summary>Calculates the estimate and ten-times time cap, rounded up to a whole second and capped at <see cref="MaxPerWordTimeLimitMs"/>.</summary>
    /// <param name="parserWorkLimit">The finite per-word parser work limit.</param>
    /// <param name="rate">The measured parser rate or the fallback rate.</param>
    /// <returns><see langword="null"/> when the parser work limit is unbounded.</returns>
    public static ParserWorkLimitEstimate? Calculate(ParserWorkLimit parserWorkLimit, ParserAttemptRate rate)
    {
        ArgumentNullException.ThrowIfNull(parserWorkLimit);
        ArgumentNullException.ThrowIfNull(rate);
        if (parserWorkLimit.IsUnbounded) return null;
        if (rate.MillisecondsPerAttempt <= 0)
            throw new ArgumentOutOfRangeException(nameof(rate), "The parser attempt rate must be positive.");

        decimal estimatedMilliseconds;
        try
        {
            // The rate is measured per analysis attempt, and a limit of 100 units of parser work allows one attempt.
            estimatedMilliseconds = parserWorkLimit.Work!.Value * rate.MillisecondsPerAttempt / ParserWorkLimit.WorkPerAttempt;
            var timeLimitSeconds = decimal.Ceiling(estimatedMilliseconds * 10m / 1000m);
            var timeLimitMs = timeLimitSeconds * 1000m;
            if (timeLimitMs > MaxPerWordTimeLimitMs)
            {
                return new ParserWorkLimitEstimate(estimatedMilliseconds, MaxPerWordTimeLimitMs, rate.IsTypicalMachine)
                {
                    CeilingApplied = true,
                    UnclampedPerWordTimeLimitMs = timeLimitMs <= long.MaxValue ? (long)timeLimitMs : null,
                };
            }
            return new ParserWorkLimitEstimate(estimatedMilliseconds, (long)timeLimitMs, rate.IsTypicalMachine);
        }
        catch (OverflowException)
        {
            return new ParserWorkLimitEstimate(decimal.MaxValue, MaxPerWordTimeLimitMs, rate.IsTypicalMachine)
            {
                CeilingApplied = true,
            };
        }
    }
}
