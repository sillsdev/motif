using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Parser;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands.Affected;

/// <summary>How a word's last Baseline parse ended against the limits a Trial runs under: stopped, or how much of a limit it used.</summary>
/// <param name="Stopped">The fallback that applies because the parse stopped or reached a limit (<c>budget:baseline-cap</c>, <c>-timeout</c> or <c>-oom</c>); null when it finished inside them.</param>
/// <param name="UsedFraction">The largest share of a Trial limit (parser work or time) the parse used; null when no limit or no measure was stored.</param>
internal sealed record BaselineWordBudget(string? Stopped, double? UsedFraction)
{
    /// <summary>The reason the word is in the set because of its budget, or null when it is not.</summary>
    public string? Reason => Stopped ?? (UsedFraction >= BaselineBudget.Margin ? AffectedFallbacks.BudgetMargin : null);

    /// <summary>The more conservative of two parses of one word: a stopped one wins, then the larger fraction.</summary>
    public static BaselineWordBudget? MostConservative(BaselineWordBudget? left, BaselineWordBudget? right) =>
        left is null ? right : right is null ? left
        : new BaselineWordBudget(left.Stopped ?? right.Stopped,
            left.UsedFraction is null ? right.UsedFraction : right.UsedFraction is null ? left.UsedFraction : Math.Max(left.UsedFraction.Value, right.UsedFraction.Value));
}

/// <summary>The per-word limits a Trial runs under; a null member is unbounded or unknown.</summary>
internal sealed record TrialBudget(long? Work, double? TimeoutMs);

/// <summary>Reads the per-word budget evidence of the saved Baseline parses.</summary>
internal static class BaselineBudget
{
    /// <summary>
    /// A word whose last Baseline parse used at least this share of any limit a Trial runs under (parser work or time) is in the set
    /// whatever the screen says, because a rule edit that only adds rejected tries can push it over the limit. Memory has no margin:
    /// only a parse that ran out of memory counts. Measured on swh and tam: no word used 10% of a limit, so 75% adds none; the ADR dates the snapshot.
    /// </summary>
    public const double Margin = 0.75;

    /// <summary>One saved Baseline parse: when it was saved, its rows, the limits it ran under, and the words its retry replaced.</summary>
    /// <param name="SavedUtc">When it was saved.</param>
    /// <param name="Words">Its word rows.</param>
    /// <param name="WorkLimit">The parser work limit it ran under; null when unbounded.</param>
    /// <param name="TimeoutMs">The per-word time limit it ran under; null when none.</param>
    /// <param name="Current">Whether it was saved against the current Baseline; those answer before older ones.</param>
    /// <param name="RetryStopped">The words a stopped-word retry replaced or failed on, by form, with the fallback each stood for.</param>
    internal sealed record Saved(string SavedUtc, IReadOnlyList<AssessedWord> Words, long? WorkLimit, int? TimeoutMs,
        bool Current = true, IReadOnlyDictionary<string, string>? RetryStopped = null);

    /// <summary>The budget of each word by its saved Baseline parses, read directly from narrow SQL projections.</summary>
    internal static IReadOnlyDictionary<string, BaselineWordBudget> Read(AssessmentRepository repository,
        IReadOnlyList<string> kinds, TrialBudget? trial, string? currentToken = null)
    {
        var meta = new Dictionary<string, (bool Current, string SavedUtc, IReadOnlyDictionary<string, string>? RetryStopped)>(StringComparer.Ordinal);
        var latest = new Dictionary<string, (bool Current, string SavedUtc, BaselineWordBudget Budget)>(StringComparer.Ordinal);
        repository.ForEachBaselineBudget(kinds, headers =>
        {
            if (headers.Count == 0) return false;
            trial ??= new TrialBudget(
                headers.Select(h => h.Invocation?.PerWordParserWorkLimit.Work).Where(limit => limit > 0).Min(),
                headers.Select(h => (double?)h.Invocation?.PerWordTimeoutMs).Where(limit => limit > 0).Min());
            foreach (var header in headers)
                meta[header.AssessmentId] = (
                    currentToken is null || header.BaselineToken == currentToken,
                    header.SavedUtc,
                    RetryStoppedOf(header.Invocation));
            return true;
        }, (header, word) =>
        {
            var key = AffectedSet.Normalize(word.Word);
            if (key.Length == 0) return;
            var (current, savedUtc, retryStopped) = meta[header.AssessmentId];
            string? retry = null;
            retryStopped?.TryGetValue(key, out retry);
            var budget = Of(word.Outcome, word.ParserWork, word.ElapsedMs, word.MorphologyTimedOut, word.MorphologyCapped, trial!, retry);
            Merge(latest, key, current, savedUtc, budget);
        });
        return latest.ToDictionary(pair => pair.Key, pair => pair.Value.Budget, StringComparer.Ordinal);
    }

    private static IReadOnlyDictionary<string, string>? RetryStoppedOf(SIL.Motif.Host.PanGloss.BatchInvocationEvidence? invocation)
    {
        var retry = invocation?.StoppedWordRetry;
        var screen = invocation?.SecondPassScreen;
        if (retry is null && screen is null) return null;
        return (retry?.ReplacedWords().Concat(retry.FailedWords()) ?? []).Concat(screen?.SettledForms() ?? [])
            .Select(AffectedSet.Normalize).Distinct(StringComparer.Ordinal).ToDictionary(form => form,
                _ => invocation!.SecondPassWorkLimit is not null ? AffectedFallbacks.BaselineCap : AffectedFallbacks.BaselineTimeout,
                StringComparer.Ordinal);
    }

    private static void Merge(
        Dictionary<string, (bool Current, string SavedUtc, BaselineWordBudget Budget)> latest,
        string key, bool current, string savedUtc, BaselineWordBudget budget)
    {
        if (!latest.TryGetValue(key, out var held)) { latest[key] = (current, savedUtc, budget); return; }
        var order = current != held.Current ? current.CompareTo(held.Current) : string.CompareOrdinal(savedUtc, held.SavedUtc);
        if (order > 0) latest[key] = (current, savedUtc, budget);
        else if (order == 0) latest[key] = (held.Current, held.SavedUtc, BaselineWordBudget.MostConservative(held.Budget, budget)!);
    }

    /// <summary>The budget of each word by its saved Baseline parses; see <see cref="Read(IEnumerable{Saved}, TrialBudget?)"/>.</summary>
    /// <param name="baselineAssessments">The saved Baseline Assessments.</param>
    /// <param name="trial">The limits a Trial runs under; null when unknown.</param>
    /// <param name="currentToken">The serialised current Baseline token; null ranks every save alike.</param>
    public static IReadOnlyDictionary<string, BaselineWordBudget> Read(IEnumerable<AssessmentRecord> baselineAssessments,
        TrialBudget? trial, string? currentToken = null) =>
        Read(baselineAssessments.Where(item => item.Subject is AssessmentSubject.Words && item.Words is not null).Select(item =>
            new Saved(item.SavedUtc, item.Words!, item.Invocation?.PerWordParserWorkLimit.Work, item.Invocation?.PerWordTimeoutMs,
                currentToken is null || item.BaselineToken == currentToken, RetryStoppedOf(item.Invocation))), trial);

    /// <summary>
    /// The budget of each word by its saved Baseline parses, measured against the limits a Trial runs under, not those the save ran under:
    /// a later save under a higher or no limit must not hide a word that stops at the Trial's limit. A save of the current Baseline answers
    /// before an older one, and a later save before an earlier one; two of the same moment (Coverage and Correctness) merge, the stopped
    /// one and the larger fraction winning. With no <paramref name="trial"/> the smallest bounded limit among the saves stands for it.
    /// </summary>
    public static IReadOnlyDictionary<string, BaselineWordBudget> Read(IEnumerable<Saved> saves, TrialBudget? trial)
    {
        var all = saves.ToArray();
        trial ??= new TrialBudget(
            all.Select(save => save.WorkLimit).Where(limit => limit > 0).Min(),
            all.Select(save => (double?)save.TimeoutMs).Where(limit => limit > 0).Min());
        var latest = new Dictionary<string, (bool Current, string SavedUtc, BaselineWordBudget Budget)>(StringComparer.Ordinal);
        foreach (var save in all)
            foreach (var word in save.Words)
            {
                var key = AffectedSet.Normalize(word.Word);
                if (key.Length == 0) continue;
                string? retry = null;
                save.RetryStopped?.TryGetValue(key, out retry);
                Merge(latest, key, save.Current, save.SavedUtc, Of(word, trial, retry));
            }
        return latest.ToDictionary(pair => pair.Key, pair => pair.Value.Budget, StringComparer.Ordinal);
    }

    /// <summary>
    /// One word's budget from its stored row against the limits a Trial runs under. A stop under any limit is a stop, since it only bounds
    /// the word's work from below; a finished parse is measured by its own work and time, and at or over a Trial limit it counts as stopped.
    /// </summary>
    /// <param name="word">The stored row.</param>
    /// <param name="trial">The limits a Trial runs under.</param>
    /// <param name="retryStopped">The fallback when a stopped-word retry replaced this word's row; null otherwise.</param>
    public static BaselineWordBudget Of(AssessedWord word, TrialBudget trial, string? retryStopped = null) =>
        Of(word.Outcome, word.ParserWork, word.ElapsedMs, word.Morphology?.TimedOut == true,
            word.Morphology?.Capped == true, trial, retryStopped);

    private static BaselineWordBudget Of(string storedOutcome, long? parserWork, int? elapsedMs,
        bool morphologyTimedOut, bool morphologyCapped, TrialBudget trial, string? retryStopped)
    {
        var parsed = storedOutcome.TryParseStoredOutcome(out var outcome);
        var stopped = parsed && outcome == WordOutcome.MemoryCapped ? AffectedFallbacks.BaselineOom
            : parsed && outcome == WordOutcome.TimedOut || morphologyTimedOut ? AffectedFallbacks.BaselineTimeout
            : parsed && outcome == WordOutcome.Capped || morphologyCapped ? AffectedFallbacks.BaselineCap
            : retryStopped;
        double? work = parserWork is { } used && trial.Work is > 0 ? (double)used / trial.Work.Value : null;
        double? time = elapsedMs is { } ms && trial.TimeoutMs is > 0 ? ms / trial.TimeoutMs.Value : null;
        stopped ??= work >= 1 ? AffectedFallbacks.BaselineCap : time >= 1 ? AffectedFallbacks.BaselineTimeout : null;
        return new BaselineWordBudget(stopped, Larger(work, time));
    }

    private static double? Larger(double? left, double? right) =>
        left is null ? right : right is null ? left : Math.Max(left.Value, right.Value);
}
