using System.Globalization;

namespace SIL.Motif.Worker.Store;

/// <summary>One Active word suggested for setting aside, with why it ranks where it does.</summary>
/// <param name="Word">The word, in NFD.</param>
/// <param name="Redundant">Whether every grammar object its last analyses used is also used by another Active word.</param>
/// <param name="ResultChangedUtc">When its result last changed; null when no Baseline parse has measured it.</param>
public sealed record RegressionSuggestion(string Word, bool Redundant, string? ResultChangedUtc);

/// <summary>
/// Ranks Active Regression Selection words for setting aside. Redundant words come first: a measured word whose analyses
/// used at least one object and every object it used is also used by another Active word. Then come the other words, and
/// within each group the word whose result has gone longest without changing, a word never measured last, then word order.
/// Redundancy is judged one word at a time against the other Active words, so setting several aside together can leave an
/// object unused. The ranking only lists words; it sets none aside.
/// </summary>
public static class RegressionSetAsideSuggestions
{
    /// <summary>Ranks <paramref name="active"/>, which must all be Active, most suitable to set aside first.</summary>
    public static IReadOnlyList<RegressionSuggestion> Rank(IReadOnlyList<RegressionWordRecord> active)
    {
        ArgumentNullException.ThrowIfNull(active);
        var objectsOf = active.ToDictionary(word => word.Word, ObjectsUsed, StringComparer.Ordinal);
        var users = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var objects in objectsOf.Values)
            foreach (var used in objects) users[used] = users.GetValueOrDefault(used) + 1;
        return active
            .Select(word => new RegressionSuggestion(word.Word,
                word.ParseState == RegressionParseStates.Parsed && objectsOf[word.Word].Count > 0 &&
                objectsOf[word.Word].All(used => users[used] > 1),
                word.ResultChangedUtc))
            .OrderBy(suggestion => suggestion.Redundant ? 0 : 1)
            .ThenBy(suggestion => suggestion.ResultChangedUtc is null ? 1 : 0)
            .ThenBy(suggestion => suggestion.ResultChangedUtc is { } utc ? Instant(utc) : DateTimeOffset.MinValue)
            .ThenBy(suggestion => suggestion.Word, StringComparer.Ordinal)
            .ToArray();
    }

    private static HashSet<string> ObjectsUsed(RegressionWordRecord word)
    {
        var used = new HashSet<string>(word.GrammarObjects, StringComparer.Ordinal);
        foreach (var source in word.DerivedObjects ?? []) used.UnionWith(source.Items);
        return used;
    }

    private static DateTimeOffset Instant(string utc) =>
        DateTimeOffset.TryParse(utc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed) ? parsed : DateTimeOffset.MinValue;
}
