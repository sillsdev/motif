using SIL.Motif.Projection.Store;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Commands.Grammar;

/// <summary>The change of each recorded number between the first and last Apply that hold it.</summary>
internal static class GrammarProgressDeltaRead
{
    private sealed record Number(string Name, Func<ProgressEvent, double?> Read, string Field, bool OfWordList = false);

    private static Number Inventory(string name, Func<ProgressGrammarCounts, int?> read) =>
        new("inventory." + name, row => row.Inventory is { } counts ? read(counts) : null, "inventory");

    private static Number Debt(string name, Func<StructureDebt, double> read) =>
        new("structureDebt." + name, row => row.StructureDebt is { } debt ? read(debt) : null, "structureDebt");

    private static readonly Number[] Numbers =
    [
        new("typeCoverage", row => row.TypeCoverage, "typeCoverage", OfWordList: true),
        new("tokenCoverage", row => row.TokenCoverage, "tokenCoverage", OfWordList: true),
        new("doubledStock", row => row.DoubledStock, "doubledStock", OfWordList: true),
        new("lexicalEntries", row => row.LexicalEntries, "lexicalEntries"),
        new("phonologicalRules", row => row.PhonologicalRules, "phonologicalRules"),
        new("morphologicalRules", row => row.MorphologicalRules, "morphologicalRules"),
        Inventory("allomorphs", counts => counts.Allomorphs),
        Inventory("adHocRules", counts => counts.AdHocRules),
        Inventory("templates", counts => counts.Templates),
        Inventory("slots", counts => counts.Slots),
        Inventory("naturalClasses", counts => counts.NaturalClasses),
        Inventory("environments", counts => counts.Environments),
        Inventory("phonemes", counts => counts.Phonemes),
        Inventory("inflectionClasses", counts => counts.InflectionClasses),
        Inventory("stemNames", counts => counts.StemNames),
        Inventory("inflectionFeatures", counts => counts.InflectionFeatures),
        Inventory("phonologicalFeatures", counts => counts.PhonologicalFeatures),
        Debt("adhocProhibitions", debt => debt.AdhocProhibitions),
        Debt("disabledAdhocProhibitions", debt => debt.DisabledAdhocProhibitions),
        Debt("lexemes", debt => debt.Lexemes),
        Debt("duplicateMsas", debt => debt.DuplicateMsas),
        Debt("entriesWithDuplicateMsas", debt => debt.EntriesWithDuplicateMsas),
        Debt("listedAlternates", debt => debt.ListedAlternates),
        Debt("lexemesWithAlternates", debt => debt.LexemesWithAlternates),
        Debt("maxAlternatesPerLexeme", debt => debt.MaxAlternatesPerLexeme),
        Debt("meanAlternatesPerLexeme", debt => debt.MeanAlternatesPerLexeme),
        Debt("classlessEntries", debt => debt.ClasslessEntries),
    ];

    internal static GrammarProgressDelta Over(IReadOnlyList<ProgressEvent> events)
    {
        // Only an Apply records what the grammar was; a discard or an undo lacks nothing.
        var applies = events.Where(row => row.Outcome == ManifestStatus.Applied).ToArray();
        return new GrammarProgressDelta(applies.Length, events.Count(row => row.Outcome == ProgressOutcome.Reverted),
            [.. Numbers.Select(number => Of(number, applies))]);
    }

    private static GrammarProgressChange Of(Number number, IReadOnlyList<ProgressEvent> applies)
    {
        var held = applies.Where(row => number.Read(row) is not null).ToArray();
        var missing = applies.Where(row => number.Read(row) is null).GroupBy(row => Why(row, number), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        var change = new GrammarProgressChange(number.Name, held.Length) { Missing = missing.Count == 0 ? null : missing };
        if (held.Length == 0) return change;
        double first = number.Read(held[0])!.Value, last = number.Read(held[^1])!.Value;
        change = change with { First = first, Last = last };
        if (held.Length < 2) return change;
        var (comparability, reason) = number.OfWordList ? Compare(held[0].Coverage, held[^1].Coverage) : (null, null);
        return change with
        {
            Change = comparability == ProgressComparability.NotComparable ? null : last - first,
            Comparability = comparability,
            Reason = reason,
        };
    }

    private static string Why(ProgressEvent row, Number number) =>
        row.Unavailable?.FirstOrDefault(pair => pair.Value.Contains(number.Field, StringComparer.Ordinal)).Key
            ?? ProgressUnavailable.NotRecorded;

    private static (string? Comparability, string? Reason) Compare(ProgressCoverageFacts? first, ProgressCoverageFacts? last)
    {
        if (first is null || last is null) return (ProgressComparability.Unverified, "a row records no word counts");
        if (first.Words != last.Words) return (ProgressComparability.NotComparable, "the word list differs");
        if (first.ListHash is null || last.ListHash is null)
            return (ProgressComparability.Unverified, "a row records no word list, parser or limits");
        var differs = first.ListHash != last.ListHash ? "the word list or its counts differ"
            : first.Parser != last.Parser ? "the parser build differs"
            : first.WorkLimit != last.WorkLimit ? "the parser work limit differs"
            // A time limit changes a share only through the words that stopped.
            : first.TimeLimitMs != last.TimeLimitMs && first.StoppedAtLimit + last.StoppedAtLimit > 0
                ? "the time limit differs and words stopped at a limit"
            : null;
        return differs is null ? (null, null) : (ProgressComparability.NotComparable, differs);
    }
}
