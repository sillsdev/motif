using System;
using System.Collections.Generic;
using System.Linq;

namespace SIL.Motif.Contract.Responses;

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
