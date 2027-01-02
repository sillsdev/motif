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
    public static TrialLimits Resolve(SelectionParsingLimits limits, ParserAttemptRate rate) =>
        ResolveWithDetail(limits, rate).Limits;

    /// <summary>
    /// Resolves a Selection's limits and reports when the worked-out safety-net ceiling capped an estimated limit.
    /// An explicit time chosen by a person is kept as typed and never capped.
    /// </summary>
    internal static (TrialLimits Limits, string? CeilingDetail) ResolveWithDetail(SelectionParsingLimits limits, ParserAttemptRate rate)
    {
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentNullException.ThrowIfNull(rate);
        if (limits.TimeMode == SelectionTimeLimitMode.Explicit && limits.ExplicitPerWordLimitMs is { } explicitMs)
            return (new TrialLimits(TimeSpan.FromMilliseconds(explicitMs), limits.PerWordParserWorkLimit), null);
        var (time, ceilingDetail) = SafetyNetWithDetail(limits.PerWordParserWorkLimit, rate);
        return (new TrialLimits(time, limits.PerWordParserWorkLimit), ceilingDetail);
    }

    /// <summary>
    /// The limits a parse run measures under: <see cref="Resolve"/> at the project's latest parse rate, and for an
    /// estimated time limit the longer of that and the net an earlier measurement of this Baseline used (see
    /// <see cref="Assess.BeforeAssessmentReuse.AdoptEarlierSafetyNet"/>). Assess and Trial both call this, so for one
    /// Baseline, parser and work limit the time limit only grows and a later run lands on the earlier one's limit.
    /// </summary>
    /// <param name="database">The project's store, for earlier measurements.</param>
    /// <param name="rate">The project's parser rate, from <see cref="ReadRate"/>.</param>
    /// <param name="baseline">The Baseline the run measures, or null when there is none to match earlier measurements to.</param>
    /// <param name="policy">The limit policy the run is held to.</param>
    /// <param name="parserPath">The parser the run measures with; only a measurement by the same bytes is followed.</param>
    /// <param name="assessmentKind">The primary stored Assessment kind whose earlier safety net is consulted.</param>
    /// <param name="collect">When supplied, only earlier measurements with the exact same collect set qualify.</param>
    internal static Assess.BeforeAssessmentReuse.AdoptedSafetyNet ForRun(MotifDatabase database, ParserAttemptRate rate,
        BaselineToken? baseline, SelectionParsingLimits policy, string? parserPath, string? assessmentKind = null,
        IReadOnlyList<AssessmentKind>? collect = null)
    {
        var (limits, ceilingDetail) = ResolveWithDetail(policy, rate);
        if (policy.TimeMode == SelectionTimeLimitMode.Explicit)
            return new Assess.BeforeAssessmentReuse.AdoptedSafetyNet(limits, null);
        var adopted = baseline is not null
            ? Assess.BeforeAssessmentReuse.AdoptEarlierSafetyNet(database, baseline, limits, parserPath, assessmentKind, collect)
            : new Assess.BeforeAssessmentReuse.AdoptedSafetyNet(limits, null);
        return adopted.Detail is null && ceilingDetail is not null
            ? adopted with { Detail = ceilingDetail }
            : adopted;
    }

    /// <summary>
    /// <paramref name="first"/> with the second pass a Trial and an Assess give the words it leaves unfinished, sized by
    /// <see cref="SecondPass"/>.
    /// </summary>
    /// <param name="first">The first pass's limits.</param>
    /// <param name="rate">The parser rate the second pass's time net is estimated from.</param>
    /// <param name="declared">The project's second-pass work limit, or null.</param>
    /// <param name="explicitTime">Whether the user set the first pass's time limit; the second pass then keeps it.</param>
    internal static TrialLimits WithSecondPass(TrialLimits first, ParserAttemptRate rate, ParserWorkLimit? declared,
        bool explicitTime) =>
        WithSecondPassAndDetail(first, rate, declared, explicitTime).Limits;

    internal static (TrialLimits Limits, string? CeilingDetail) WithSecondPassAndDetail(TrialLimits first,
        ParserAttemptRate rate, ParserWorkLimit? declared, bool explicitTime)
    {
        // With the user's time limit and no work limit, a second pass would have nothing more to give.
        if (explicitTime && first.PerWordParserWorkLimit.IsUnbounded) return (first, null);
        if (NoSecondPassReason(first, declared, explicitTime) is not null) return (first, null);
        var (second, ceilingDetail) = SecondPassWithDetail(rate, declared, first.PerWordParserWorkLimit, first.PerWordLimit);
        return explicitTime
            ? (first with { SecondPass = second with { PerWordLimit = first.PerWordLimit } }, null)
            : (first with { SecondPass = second }, ceilingDetail is null ? null : $"second pass: {ceilingDetail}");
    }

    /// <summary>
    /// The sentence that says the project's second-pass work limit runs no second pass because it is not higher than the
    /// first pass's, or null when it does not stop one.
    /// </summary>
    internal static string? NoSecondPassReason(TrialLimits first, ParserWorkLimit? declared, bool explicitTime)
    {
        if (declared is not { } second || explicitTime && first.PerWordParserWorkLimit.IsUnbounded) return null;
        var higher = first.PerWordParserWorkLimit.Work is { } firstWork && (second.Work is not { } work || work > firstWork);
        return higher ? null :
            $"No second pass: second-pass-work-limit ({second.ToArgument()}) is not higher than the first pass's work limit ({first.PerWordParserWorkLimit.ToArgument()}).";
    }

    /// <summary>
    /// The limits the second pass of a Trial or an Assess measures its unfinished words under: the project's
    /// <c>[parser] second-pass-work-limit</c>, or <see cref="SecondPassFactor"/> times the first pass's work limit, with
    /// the estimated time safety net. It always has a time net, so a word that never ends cannot hold a run.
    /// </summary>
    internal static TrialLimits SecondPass(ParserAttemptRate rate, ParserWorkLimit? declared, ParserWorkLimit firstPass,
        TimeSpan? firstPassNet) =>
        SecondPassWithDetail(rate, declared, firstPass, firstPassNet).Limits;

    internal static (TrialLimits Limits, string? CeilingDetail) SecondPassWithDetail(ParserAttemptRate rate,
        ParserWorkLimit? declared, ParserWorkLimit firstPass, TimeSpan? firstPassNet)
    {
        var raised = declared ?? (firstPass.Work is { } work
            ? new ParserWorkLimit(work > long.MaxValue / SecondPassFactor ? long.MaxValue : work * SecondPassFactor)
            : ParserWorkLimit.Unbounded);
        var (resolved, ceilingDetail) = ResolveWithDetail(
            new SelectionParsingLimits(raised, SelectionTimeLimitMode.Estimated, null), rate);
        if (resolved.PerWordLimit is not null) return (resolved, ceilingDetail);
        var net = firstPassNet is { } first && first.TotalMilliseconds < int.MaxValue / SecondPassFactor
            ? first * SecondPassFactor : SecondPassFallbackNet;
        return (resolved with { PerWordLimit = net }, null);
    }

    /// <summary>The second pass's per-word time net when no estimate sizes one: one hour.</summary>
    public static readonly TimeSpan SecondPassFallbackNet = TimeSpan.FromHours(1);

    /// <summary>
    /// The upper bound on a worked-out per-word time safety net: one hour, matching <see cref="SecondPassFallbackNet"/>.
    /// Covers the default second pass (800 s at typical speed) with 4.5x headroom while capping pathological rates.
    /// </summary>
    public static readonly TimeSpan SafetyNetCeiling = SecondPassFallbackNet;

    internal const string CeilingNotePrefix = "worked-out time limit capped at ";

    /// <summary>The least silence that stops a <c>pangloss batch</c> as hung: grammar load, a stalled disk or a starved machine can pause output this long.</summary>
    public static readonly TimeSpan BatchStallFloor = TimeSpan.FromMinutes(10);

    /// <summary>
    /// How long a <c>pangloss batch</c> may write nothing before it is stopped as hung. PanGloss writes (and flushes) each result row as soon as every
    /// earlier row is written, so silence lasts at most as long as the slowest word in flight, and a word cannot run past its own wall-clock net
    /// (<c>--word-timeout-ms</c>; <see cref="SecondPassFallbackNet"/> when none is set, the one a word without an estimate is given). Twice that net,
    /// at least <see cref="BatchStallFloor"/>, leaves room for a word that ends at its net on a loaded machine. The batch's total time is never limited.
    /// </summary>
    public static TimeSpan BatchStallWindow(int? wordTimeoutMs)
    {
        var net = wordTimeoutMs is { } ms and > 0 ? TimeSpan.FromMilliseconds(ms) : SecondPassFallbackNet;
        var window = net * 2;
        return window < BatchStallFloor ? BatchStallFloor : window;
    }

    /// <summary>How many times the first pass's work limit the second pass allows when the project declares none.</summary>
    public const long SecondPassFactor = 10;

    /// <summary>The estimated-mode safety net for a parser work limit, capped at <see cref="SafetyNetCeiling"/>, or null when unbounded.</summary>
    public static TimeSpan? SafetyNetTime(ParserWorkLimit parserWorkLimit, ParserAttemptRate rate) =>
        SafetyNetWithDetail(parserWorkLimit, rate).Time;

    internal static (TimeSpan? Time, string? CeilingDetail) SafetyNetWithDetail(ParserWorkLimit parserWorkLimit, ParserAttemptRate rate)
    {
        var estimate = ParserWorkLimitEstimator.Calculate(parserWorkLimit, rate);
        if (estimate is null) return (null, null);
        if (estimate.CeilingApplied)
        {
            var estimateText = estimate.UnclampedPerWordTimeLimitMs is { } rawMs
                ? $"{Math.Round((decimal)rawMs * SafetyNetFactor / 1000m, 0)} s"
                : "above range";
            var ceilingSeconds = (long)SafetyNetCeiling.TotalSeconds;
            return (SafetyNetCeiling, $"{CeilingNotePrefix}{ceilingSeconds} s ceiling (estimate was {estimateText})");
        }
        if (estimate.PerWordTimeLimitMs is not { } milliseconds) return (null, null);
        try
        {
            var net = TimeSpan.FromMilliseconds(checked((double)milliseconds * SafetyNetFactor));
            if (net > SafetyNetCeiling)
            {
                var ceilingSeconds = (long)SafetyNetCeiling.TotalSeconds;
                return (SafetyNetCeiling, $"{CeilingNotePrefix}{ceilingSeconds} s ceiling (estimate was {(long)Math.Round(net.TotalSeconds)} s)");
            }
            return (net, null);
        }
        catch (OverflowException)
        {
            var ceilingSeconds = (long)SafetyNetCeiling.TotalSeconds;
            return (SafetyNetCeiling, $"{CeilingNotePrefix}{ceilingSeconds} s ceiling (estimate was above range)");
        }
    }

    internal static string? ExtractCeilingNote(string? detail)
    {
        if (string.IsNullOrEmpty(detail)) return null;
        var start = detail.IndexOf(CeilingNotePrefix, StringComparison.Ordinal);
        if (start < 0) return null;
        const string secondPassPrefix = "second pass: ";
        if (start >= secondPassPrefix.Length &&
            string.Equals(detail.Substring(start - secondPassPrefix.Length, secondPassPrefix.Length),
                secondPassPrefix, StringComparison.Ordinal))
            start -= secondPassPrefix.Length;
        var end = detail.IndexOf(';', start);
        var noSecond = detail.IndexOf(" No second pass:", start, StringComparison.Ordinal);
        if (noSecond >= 0 && (end < 0 || noSecond < end)) end = noSecond;
        return (end < 0 ? detail[start..] : detail[start..end]).Trim();
    }

    /// <summary>The parser rate the project's latest Coverage Assessment measured, or the typical rate.</summary>
    internal static ParserAttemptRate ReadRate(AssessmentRepository assessments)
    {
        var (parserWork, elapsedMs) = assessments.ReadNewestParserTotals(AssessmentKind.Coverage.ToStoredKind());
        return ParserWorkLimitEstimator.FromTotals(parserWork, elapsedMs);
    }
}
