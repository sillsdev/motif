using System;
using System.Collections.Generic;
using System.Linq;

namespace SIL.Motif.Contract.Requests;

/// <summary>
/// Resolves which Texts a Selection measures from the Texts it names and the Texts it excludes. One rule serves every
/// reader of a saved Selection, so no path can miss an exclusion.
/// </summary>
public static class SelectionTexts
{
    /// <summary>
    /// The Texts a Selection measures, in ordinal order of their GUID text. A Selection that names Texts measures those
    /// Texts; one that names none but excludes some measures every Text the project has, so a Text added later is in.
    /// A Text that is both named and excluded is out: exclusion wins. A Selection that names none and excludes none
    /// measures no Text.
    /// </summary>
    /// <param name="included">The Texts the Selection names; empty for none.</param>
    /// <param name="excluded">The Texts the Selection keeps out; empty for none.</param>
    /// <param name="allTextIds">Every Text the project has, read lazily and only when the rule needs it.</param>
    public static IReadOnlyList<Guid> Effective(
        IReadOnlyList<Guid> included, IReadOnlyList<Guid> excluded, Func<IEnumerable<Guid>> allTextIds)
    {
        ArgumentNullException.ThrowIfNull(included);
        ArgumentNullException.ThrowIfNull(excluded);
        ArgumentNullException.ThrowIfNull(allTextIds);
        var source = included.Count > 0 ? included : excluded.Count > 0 ? allTextIds() : [];
        var skip = excluded.Count == 0 ? null : excluded.ToHashSet();
        return source.Where(id => skip is null || !skip.Contains(id)).Distinct()
            .OrderBy(id => id.ToString("D"), StringComparer.Ordinal).ToArray();
    }
}
