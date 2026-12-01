using SIL.Motif.Contract.Baselines;
using SIL.Motif.Host.Store;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host.Assess;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands.Queries;

/// <summary>
/// The one rule for how a parse run is stopped, shared by Assess and Trial: the Selection's deterministic
/// parser work limit decides, and a wall-clock limit exists only as a generous safety net against a hung parser.
/// </summary>
public static class ParseRunLimits
{
    /// <summary>
    /// How much longer the safety net is than the time the parser work limit is estimated to need on this computer, on top
    /// of the allowance <see cref="ParserWorkLimitEstimator"/> already makes, so a slow or busy computer reaches the
    /// parser work limit first and the stop does not depend on its speed.
    /// </summary>
    public const int SafetyNetFactor = 10;

    /// <summary>Resolves a Selection's limits into the parser work limit and the time safety net a run is given.</summary>
    /// <param name="limits">The Selection's saved limits; an explicit time the user chose is kept as typed.</param>
    /// <param name="rate">The measured or typical parser rate used to size an estimated safety net.</param>
    public static TrialLimits Resolve(SelectionParsingLimits limits, ParserAttemptRate rate)
    {
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentNullException.ThrowIfNull(rate);
        if (limits.PerWordParserWorkLimit.IsUnbounded) return new TrialLimits(null, limits.PerWordParserWorkLimit);
        var time = limits.TimeMode == SelectionTimeLimitMode.Explicit && limits.ExplicitPerWordLimitMs is { } explicitMs
            ? TimeSpan.FromMilliseconds(explicitMs)
            : SafetyNetTime(limits.PerWordParserWorkLimit, rate);
        return new TrialLimits(time, limits.PerWordParserWorkLimit);
    }

    /// <summary>
    /// The limits a parse run measures under: <see cref="Resolve"/> at the project's latest parse rate, and for an
    /// estimated time limit the longer of that and the net an earlier measurement of this Baseline used (see
    /// <see cref="Assess.BeforeAssessmentReuse.AdoptEarlierSafetyNet"/>). Assess and Trial both call this, so for one
    /// Baseline, parser and work limit the time limit only grows and a later run lands on the earlier one's limit.
    /// </summary>
    /// <param name="database">The project's store, for its measured rate and earlier measurements.</param>
    /// <param name="baseline">The Baseline the run measures, or null when there is none to match earlier measurements to.</param>
    /// <param name="policy">The limit policy the run is held to.</param>
    /// <param name="parserPath">The parser the run measures with; only a measurement by the same bytes is followed.</param>
    internal static Assess.BeforeAssessmentReuse.AdoptedSafetyNet ForRun(MotifDatabase database, BaselineToken? baseline,
        SelectionParsingLimits policy, string? parserPath)
    {
        var limits = Resolve(policy, ReadRate(new AssessmentRepository(database)));
        return policy.TimeMode != SelectionTimeLimitMode.Explicit && baseline is not null
            ? Assess.BeforeAssessmentReuse.AdoptEarlierSafetyNet(database, baseline, limits, parserPath)
            : new Assess.BeforeAssessmentReuse.AdoptedSafetyNet(limits, null);
    }

    /// <summary>The estimated-mode safety net for a parser work limit, or null when the cap is unbounded or too large to size.</summary>
    public static TimeSpan? SafetyNetTime(ParserWorkLimit parserWorkLimit, ParserAttemptRate rate)
    {
        var estimate = ParserWorkLimitEstimator.Calculate(parserWorkLimit, rate);
        if (estimate?.PerWordTimeLimitMs is not { } milliseconds) return null;
        try { return TimeSpan.FromMilliseconds(checked((double)milliseconds * SafetyNetFactor)); }
        catch (OverflowException) { return null; }
    }

    /// <summary>The parser rate the project's latest parse-time Assessment measured, or the typical rate.</summary>
    internal static ParserAttemptRate ReadRate(AssessmentRepository assessments)
    {
        var latest = assessments.ListByKind(AssessmentKind.ParseTime.ToStoredKind()).LastOrDefault();
        return ParserWorkLimitEstimator.FromAssessment(latest is null ? null : assessments.Get(latest.AssessmentId));
    }
}
