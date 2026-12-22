namespace SIL.Motif.Commands.Affected;

/// <summary>What a marked screen is asked: the Proposal's marks, the two grammars and the words to answer for.</summary>
/// <param name="BaselinePath">The Baseline project file the before queries screen.</param>
/// <param name="AfterPath">The after-grammar project file the after queries screen.</param>
/// <param name="Marks">The marks whose queries are sent.</param>
/// <param name="Words">The words to answer for, NFC, in ordinal order.</param>
/// <param name="Project">The project, named in the notices a waiting query hears.</param>
internal sealed record MarkedScreenInput(string BaselinePath, string AfterPath, AffectedMarks Marks, IReadOnlyList<string> Words, string? Project)
{
    /// <summary>The time the whole computation has; null gives the screen a default budget of its own.</summary>
    public AffectedBudget? Budget { get; init; }

    /// <summary>The most parser time both sides may take together, apart from slot waits; null bounds them by the budget alone.</summary>
    public TimeSpan? CostCap { get; init; }
}

/// <summary>The answer for one word: <c>maybe</c> (some marked query reaches it), <c>no</c> (none does) or <c>undecided</c>.</summary>
/// <param name="Form">The word, NFC.</param>
/// <param name="Verdict">maybe, no or undecided.</param>
/// <param name="Objects">The names of the queries that reach the word.</param>
/// <param name="Reason">Why the word is undecided; null otherwise.</param>
internal sealed record MarkedWord(string Form, string Verdict, IReadOnlyList<string> Objects, string? Reason);

/// <summary>A query a screen refused on one side, which makes the whole corpus the set.</summary>
/// <param name="Query">The query's name.</param>
/// <param name="Side">before or after.</param>
/// <param name="Code">The screen's refusal code.</param>
internal sealed record MarkedFallback(string Query, string Side, string Code);

/// <summary>How the environment gate answered one environment query on one side.</summary>
/// <param name="Query">The query's name.</param>
/// <param name="Side">before or after.</param>
/// <param name="Status">applied, wide or unavailable, as the screen summary reported it.</param>
/// <param name="Reason">Why the gate was wide or unavailable; null when it applied.</param>
internal sealed record MarkedEnvGate(string Query, string Side, string Status, string? Reason);

/// <summary>What the screens made of the words.</summary>
/// <param name="Words">One answer per word the screen decided about; a word it did not answer is undecided.</param>
/// <param name="Fallbacks">Every query a screen refused, by side.</param>
/// <param name="WholeCorpusReason">Why the whole corpus is the set whatever the rows say, or null.</param>
/// <param name="Backend">The name shown beside the result.</param>
/// <param name="Seconds">The seconds the screens took.</param>
internal sealed record MarkedScreenRun(IReadOnlyList<MarkedWord> Words, IReadOnlyList<MarkedFallback> Fallbacks, string? WholeCorpusReason,
    string Backend, double Seconds)
{
    /// <summary>The environment gate's answer for each environment query, by side.</summary>
    public IReadOnlyList<MarkedEnvGate> EnvGates { get; init; } = [];

    /// <summary>What the parser said when a side's run ended without an answer; null otherwise.</summary>
    public string? FailureDetail { get; init; }

    /// <summary>What the cost check decided; null when no check ran.</summary>
    public SIL.Motif.Contract.Responses.TrialScreenCost? Cost { get; init; }
}

/// <summary>The one seam of an Affected Set: marks and two grammars in, an answer per word out.</summary>
internal interface IMarkedScreenSource
{
    /// <summary>Screens the words; the caller's token ends a long run.</summary>
    MarkedScreenRun Screen(MarkedScreenInput input, Action<string> notice, CancellationToken cancellationToken);
}

/// <summary>One short screen of a few words on the Baseline grammar.</summary>
/// <param name="Answered">Whether every word was answered within the time it was given.</param>
/// <param name="Elapsed">The parser's time, process start and load included, slot waits left out.</param>
/// <param name="RunSeconds">The seconds the parser reported for answering, query builds included.</param>
/// <param name="BuildSeconds">The query builds' share of those, summed over the queries; 0 means none was measured, not that it was free.</param>
/// <param name="Failed">The screen's answer when it failed for a reason other than time, which the full screen would repeat.</param>
internal sealed record ScreenProbe(bool Answered, TimeSpan Elapsed, double RunSeconds, double BuildSeconds, MarkedScreenRun? Failed = null);

/// <summary>A sample parse cut off after a set time of parsing.</summary>
/// <param name="Words">The words finished.</param>
/// <param name="Parsing">The time from the first word started to the cut.</param>
internal sealed record ParseSample(int Words, TimeSpan Parsing);

/// <summary>A screen whose cost can be measured before it is paid.</summary>
internal interface IProbedScreenSource : IMarkedScreenSource
{
    /// <summary>The hash of the parser executable, which stored parse times must match; null when unknown.</summary>
    string? ParserSha256 { get; }

    /// <summary>Screens <paramref name="input"/>'s words on the Baseline grammar for at most <paramref name="limit"/>.</summary>
    ScreenProbe Probe(MarkedScreenInput input, TimeSpan limit, CancellationToken cancellationToken);

    /// <summary>
    /// Parses <paramref name="input"/>'s words, in order, on the Baseline grammar until <paramref name="window"/> of parsing
    /// has passed; null when the parse gave nothing to scale.
    /// </summary>
    ParseSample? SampleParse(MarkedScreenInput input, SIL.Motif.Contract.Assess.TrialLimits? limits, TimeSpan window,
        CancellationToken cancellationToken);
}

/// <summary>The codes a whole-corpus fallback carries.</summary>
internal static class AffectedFallbacks
{
    /// <summary>The screen would cost half as much as parsing the words or more, so none ran.</summary>
    public const string ScreenSkippedCost = "screen-skipped:cost";

    /// <summary>The screen ran for half as long as parsing the words takes and was stopped.</summary>
    public const string ScreenStoppedCost = "screen-stopped:cost";

    /// <summary>No marked screen backend answered, so every word is in the set.</summary>
    public const string ScreenUnavailable = "screen-unavailable";

    /// <summary>An operation's kind cannot be marked, so every word is in the set.</summary>
    public const string Unmarkable = "unmarkable";

    /// <summary>A screen refused a query, so every word is in the set.</summary>
    public const string QueryRefused = "query-refused";

    /// <summary>The screen's refusal for a feature a compound rule's non-head requirement names; the operation cannot be marked.</summary>
    public const string NonHeadRestriction = "mark.unfollowable." + "non-head-restriction";

    /// <summary>A word the screen could not decide is in the set.</summary>
    public const string Undecided = "undecided";

    /// <summary>The word's last Baseline parse stopped at the parser's work limit, so a screen no cannot vouch for it.</summary>
    public const string BaselineCap = "budget:baseline-cap";

    /// <summary>The word's last Baseline parse stopped at the per-word timeout.</summary>
    public const string BaselineTimeout = "budget:baseline-timeout";

    /// <summary>The word's last Baseline parse ran out of memory.</summary>
    public const string BaselineOom = "budget:baseline-oom";

    /// <summary>The word's last Baseline parse used at least <see cref="BaselineBudget.Margin"/> of a per-word limit.</summary>
    public const string BudgetMargin = "budget:margin";
}

/// <summary>A backend that answers nothing, so the set is the whole universe with <c>reason</c> on every row.</summary>
internal sealed class NoMarkedScreenSource(string reason = AffectedFallbacks.ScreenUnavailable) : IMarkedScreenSource
{
    /// <summary>The name this backend gives its results.</summary>
    public const string Name = "none";

    public MarkedScreenRun Screen(MarkedScreenInput input, Action<string> notice, CancellationToken cancellationToken) =>
        new([], [], reason, Name, 0);
}
