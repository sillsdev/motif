using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Review;

namespace SIL.Motif.Commands.Review;

/// <summary>
/// Joins the deltas of one spelling judged in several writing systems. Manifests, Alerts and Answers name a word only,
/// so the joined delta keeps every change any of them has. It is for listing and counting; the gate judges each
/// writing system's own delta.
/// </summary>
internal static class SharedSpelling
{
    /// <summary>One delta per spelling, ordered by spelling.</summary>
    /// <param name="forms">The deltas, one per writing system and spelling.</param>
    internal static IReadOnlyList<ReadingDeltaForm> Join(IReadOnlyList<ReadingDeltaForm> forms) =>
        [.. forms.GroupBy(form => form.Word, StringComparer.Ordinal).OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => group.Count() == 1 ? group.First() : JoinOne([.. group]))];

    internal static ReadingDeltaForm JoinOne(ReadingDeltaForm[] all)
    {
        // A known non-word that stopped parsing is the intended result, so it gives way to any change elsewhere.
        var others = all.Where(form => !form.Classes.Contains(ReadingDeltaClasses.Rejected)).ToArray();
        var forms = others.Length == 0 || others.All(Unchanged) ? all : others;
        // One writing system's counts, ranked: lost the word, retired a Reading, changed, parsed.
        var worst = forms.OrderByDescending(form => form.Classes.Contains(ReadingDeltaClasses.Lost))
            .ThenByDescending(form => form.BeforeCount > 0 && form.AfterCount > 0 && form.Retired.Count > 0)
            .ThenByDescending(form => form.Classes.Count > 0).ThenByDescending(form => form.BeforeCount > 0).First();
        var retiring = forms.Where(form => form.Retired.Count > 0 || form.SenseChanges is { Count: > 0 }).ToArray();
        var pairs = Most(forms.SelectMany(form => form.EntryMergedPairs), pair => pair.Retired.Id + pair.Added.Id, pair => pair.Count);
        var doubled = forms.Where(form => form.Classes.Contains(ReadingDeltaClasses.Doubled)).ToArray();
        return worst with
        {
            Retired = Most(forms.SelectMany(form => form.Retired), item => item.Signature.Id, item => item.Count),
            Added = Most(forms.SelectMany(form => form.Added), item => item.Signature.Id, item => item.Count),
            SenseChanges = Most(forms.SelectMany(form => form.SenseChanges ?? []), item => item.Before.Id + item.After.Id,
                item => item.Count),
            Classes = forms.SelectMany(form => form.Classes).ToHashSet(StringComparer.Ordinal),
            Negative = all.Any(form => form.Negative),
            EntryMergedPairs = pairs,
            EntryMerged = pairs.Sum(pair => pair.Count),
            BeforeReadings = [.. forms.SelectMany(form => form.BeforeReadings).Distinct()],
            // Where a Reading was retired, only what every such writing system still parses counts as kept.
            AfterReadings = retiring.Length == 0
                ? [.. forms.SelectMany(form => form.AfterReadings).Distinct()]
                : [.. retiring.Select(form => (IEnumerable<ReadingSignature>)form.AfterReadings)
                    .Aggregate((kept, next) => kept.Intersect(next))],
            // A pattern excuses the word only where it excuses every doubling.
            Pattern = doubled.Length == 0 ? worst.Pattern
                : (doubled.FirstOrDefault(form => form.Pattern is not { Accepts: true }) ?? doubled[0]).Pattern,
        };
    }

    private static bool Unchanged(ReadingDeltaForm form) => form.Classes.Count == 0 && form.Retired.Count == 0 &&
        form.Added.Count == 0 && form.SenseChanges is not { Count: > 0 };

    // Writing systems that agree on a Reading count it once, so a manifest reads as it does for one of them.
    private static T[] Most<T>(IEnumerable<T> items, Func<T, string> key, Func<T, long> count) =>
        [.. items.GroupBy(key, StringComparer.Ordinal).OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => group.MaxBy(count)!)];
}
