using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using SIL.Motif.Contract.Query.Readings;

namespace SIL.Motif.Contract.Responses;

// A reading record that carries occurrences and knows whether they are worth writing.
internal interface IShownReading
{
    bool WritesOccurrences { get; }
}

/// <summary>Which morph lists a reading is shown as.</summary>
/// <remarks>
/// A reading's <c>morphs</c> names a repeated ending once, as FieldWorks does, and is what readings are counted and compared by.
/// Its occurrences are every list the parser gave for it with each repeat kept, and are null when the parse did not record them.
/// </remarks>
public static class ShownMorphs
{
    /// <summary>The lists a person is shown: every recorded one, else the reading's morphs.</summary>
    public static IReadOnlyList<IReadOnlyList<T>> Of<T>(IReadOnlyList<T> morphs,
        IReadOnlyList<IReadOnlyList<T>>? occurrences) => occurrences is { Count: > 0 } ? occurrences : [morphs];

    /// <summary>
    /// The analyses some list applies more often than the morphs name them: the one test of whether anything repeats. A
    /// circumfix is two morphs of one analysis, so one application of it repeats nothing.
    /// </summary>
    public static IReadOnlySet<string> Repeated(IEnumerable<string?> morphs, IEnumerable<IEnumerable<string?>>? occurrences)
    {
        var named = morphs.GroupBy(msa => msa ?? "", StringComparer.Ordinal)
            .ToDictionary(same => same.Key, same => same.Count(), StringComparer.Ordinal);
        return (occurrences ?? [])
            .SelectMany(list => list.GroupBy(msa => msa ?? "", StringComparer.Ordinal)
                .Where(applications => applications.Count() > named.GetValueOrDefault(applications.Key))
                .Select(applications => applications.Key))
            .ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>Whether a reading's lists say more than its morphs do: a repeat, or a guessed root. An answer writes them only then.</summary>
    public static bool Adds<T>(IReadOnlyList<T> morphs, IReadOnlyList<IReadOnlyList<T>>? occurrences, Func<T, string?> msa,
        bool guessed) =>
        occurrences is { Count: > 0 } && (guessed || occurrences.Count > 1 ||
            Repeated(morphs.Select(msa), occurrences.Select(list => list.Select(msa))).Count > 0);

    /// <summary>Whether <paramref name="reading"/>'s lists are written in an answer.</summary>
    public static bool Adds(WordReading reading) => reading.Occurrences is { Count: > 0 } lists &&
        (lists.Count > 1 || reading.Morphs.Any(morph => morph.GuessedString is not null) ||
            Repeated(reading.Morphs.Select(morph => morph.Msa), lists.Select(list => list.Select(shown => shown.Msa))).Count > 0);

    /// <summary>Leaves <c>occurrences</c> out of the JSON of a reading whose lists add nothing.</summary>
    internal static void OmitPlain(JsonTypeInfo info)
    {
        if (!typeof(IShownReading).IsAssignableFrom(info.Type)) return;
        foreach (var property in info.Properties)
            if (string.Equals(property.Name, "occurrences", StringComparison.OrdinalIgnoreCase))
                property.ShouldSerialize = static (owner, _) => ((IShownReading)owner).WritesOccurrences;
    }

    /// <summary>The distinct lists of readings held as one; null when none recorded any.</summary>
    internal static IReadOnlyList<IReadOnlyList<T>>? Union<T>(IEnumerable<IReadOnlyList<IReadOnlyList<T>>?> all)
    {
        List<IReadOnlyList<T>>? union = null;
        foreach (var lists in all)
        {
            if (lists is null) continue;
            union ??= [];
            foreach (var list in lists)
                if (!union.Any(held => held.SequenceEqual(list))) union.Add(list);
        }
        return union;
    }
}
