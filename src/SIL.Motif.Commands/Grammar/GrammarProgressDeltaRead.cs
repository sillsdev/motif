using SIL.Motif.Host.PanGloss;
using SIL.Motif.Projection.Store;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Commands.Grammar;

/// <summary>The change of each recorded number from the first Apply that holds it to the newest Apply still standing.</summary>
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

    // An Apply that still stands, and the Proposal numbers of the since-undone Applies its grammar held.
    private sealed record Standing(ProgressEvent Row, int At)
    {
        public List<long?> Undone { get; } = [];
    }

    internal static GrammarProgressDelta Over(IReadOnlyList<ProgressEvent> events)
    {
        // Only an Apply records what the grammar was, and an undone one no longer counts.
        var applies = new List<Standing>();
        for (var at = 0; at < events.Count; at++)
        {
            var row = events[at];
            if (row.Outcome == ManifestStatus.Applied) applies.Add(new Standing(row, at));
            if (row.Outcome != ProgressOutcome.Reverted) continue;
            var taken = applies.FindLastIndex(apply => apply.Row.ProposalId == row.ProposalId);
            if (taken < 0) continue;
            var undone = applies[taken].Row.ProposalNumber;
            applies.RemoveAt(taken);
            foreach (var later in applies.Skip(taken)) later.Undone.Add(undone);
        }
        return new GrammarProgressDelta(applies.Count, events.Count(row => row.Outcome == ProgressOutcome.Reverted),
            [.. Numbers.Select(number => Of(number, applies))]);
    }

    private static GrammarProgressChange Of(Number number, IReadOnlyList<Standing> applies)
    {
        var held = applies.Where(apply => number.Read(apply.Row) is not null).ToArray();
        var missing = applies.Where(apply => number.Read(apply.Row) is null)
            .GroupBy(apply => Why(apply.Row, number), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        var change = new GrammarProgressChange(number.Name, held.Length) { Missing = missing.Count == 0 ? null : missing };
        if (held.Length == 0) return change;
        var newest = applies[^1];
        var first = number.Read(held[0].Row)!.Value;
        var last = number.Read(newest.Row);
        var firstCov = number.OfWordList ? held[0].Row.Coverage : null;
        var lastCov = number.OfWordList ? newest.Row.Coverage : null;
        var firstStopped = firstCov is { StoppedAtLimit: > 0 } ? firstCov.StoppedAtLimit : (int?)null;
        var lastStopped = lastCov is { StoppedAtLimit: > 0 } ? lastCov.StoppedAtLimit : (int?)null;
        var legacy = (firstCov is { IncludesStoppedInTotal: not true } ||
            (last is not null && lastCov is { IncludesStoppedInTotal: not true })) ? true : (bool?)null;
        change = change with
        {
            First = first,
            Last = last,
            FirstStoppedAtLimit = firstStopped,
            LastStoppedAtLimit = lastStopped,
            LegacyShareExcludesStopped = legacy,
        };
        if (last is null) return change with { Reason = "the latest Apply does not record it" };
        if (held.Length < 2) return change;
        var (comparability, reason) = held[0].Undone.Concat(newest.Undone).ToArray() is [var undone, ..]
            ? (ProgressComparability.NotComparable, $"a row was measured with Apply #{undone} in place, since undone")
            : number.OfWordList ? Compare(held[0].Row.Coverage, newest.Row.Coverage) : (null, null);
        return change with
        {
            Change = comparability is null ? last - first : null,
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
        if (first.WordSplitting != last.WordSplitting)
            return (ProgressComparability.NotComparable, "folder Sources split into words differently, or only one row read one");
        if (first.Words != last.Words) return (ProgressComparability.NotComparable, "the word list differs");
        if (first.ListHash is null || last.ListHash is null)
            return (ProgressComparability.Unverified, "a row records no word list, parser or limits");
        var differs = first.ListHash != last.ListHash ? "the word list or its counts differ"
            : ListedStemGuesses.OnlySettingDiffers(first.Parser, last.Parser)
                ? "the [parser] refuse-listed-stem-guesses setting differs"
            : first.Parser != last.Parser ? "the parser build differs"
            : first.WorkLimit != last.WorkLimit ? "the parser work limit differs"
            : first.StoppedAtLimit + last.StoppedAtLimit > 0
                ? first.TimeLimitMs != last.TimeLimitMs
                    ? "the time limit differs and words stopped at a limit"
                    : "words stopped at a limit"
            : null;
        if (differs is not null) return (ProgressComparability.NotComparable, differs);
        if (first.IncludesStoppedInTotal != true || last.IncludesStoppedInTotal != true)
            return (ProgressComparability.Unverified, "an older row did not record whether stopped words were counted in the total");
        return (null, null);
    }
}
