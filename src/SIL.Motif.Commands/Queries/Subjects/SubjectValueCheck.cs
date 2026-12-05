using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SIL.LCModel;
using SIL.LCModel.DomainServices;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Projection;

namespace SIL.Motif.Commands.Queries.Subjects;

/// <summary>
/// Says when a <c>--where</c> value names no object of the kind its column holds, so a zero-row answer is never silent. A valid
/// value with no rows is not warned about; only a value that names nothing in the project is.
/// </summary>
internal static class SubjectValueCheck
{
    private const int Suggestions = 3;
    private const int MaxWarnings = 10;

    // Column to the noun the warning uses; the names come from the project, not from the rows read.
    private static readonly Dictionary<string, string> Nouns = new(StringComparer.Ordinal)
    {
        ["class"] = "class", ["to-class"] = "class", ["category"] = "category", ["to-category"] = "category", ["morph-type"] = "morph type", ["headword"] = "headword",
    };

    /// <summary>One warning for each value of <paramref name="where"/> that names no object; empty when every value does.</summary>
    internal static IReadOnlyList<string> Warnings(LcmCache cache, string subject, string? where, bool foldCase)
    {
        if (string.IsNullOrWhiteSpace(where) || !QueryExprText.TryParse(where, out var expr, out _)) return [];
        // On objects, class and on uses, target-kind are the fixed grammar-object kind, not a project name list.
        var fixedKinds = subject == ReadSubjects.Objects.Name ? "class" : subject == ReadSubjects.Uses.Name ? "target-kind" : null;
        var onObjects = fixedKinds is not null;
        var leaves = QueryExprTools.Leaves(expr).Where(leaf => onObjects ? leaf.Field == fixedKinds : Nouns.ContainsKey(leaf.Field)).ToList();
        if (leaves.Count == 0) return [];
        var normalize = (string text) => foldCase ? text.Normalize(System.Text.NormalizationForm.FormD).ToLowerInvariant() : text.Normalize(System.Text.NormalizationForm.FormD);
        var catalogs = new Dictionary<string, (List<string> Names, HashSet<string> Known)>(StringComparer.Ordinal);
        var warnings = new List<string>();
        foreach (var leaf in leaves)
        {
            var noun = onObjects ? leaf.Field : Nouns[leaf.Field];
            if (!catalogs.TryGetValue(leaf.Field, out var catalog))
            {
                var all = onObjects ? [.. ReadSubjects.ObjectClasses] : Catalog(cache, leaf.Field);
                catalogs[leaf.Field] = catalog = (all, all.Select(normalize).ToHashSet(StringComparer.Ordinal));
            }
            var (names, known) = catalog;
            switch (leaf.Op)
            {
                case QueryOps.Contains or QueryOps.Regex when leaf.Value is string pattern:
                    if (!AnyMatch(names, pattern, leaf.Op == QueryOps.Regex, foldCase))
                        warnings.Add(Message(noun, pattern, names, leaf.Field, "matching", onObjects));
                    break;
                case QueryOps.Eq or QueryOps.Ne when leaf.Value is string value:
                    if (!(leaf.Field == "headword" ? SubjectFilterRules.HeadwordVariants(value) : [value]).Any(variant => known.Contains(normalize(variant.Trim()))))
                        warnings.Add(Message(noun, value, names, leaf.Field, "named", onObjects));
                    break;
                case QueryOps.In or QueryOps.Nin or QueryOps.Has when leaf.Value is IReadOnlyList<string> list:
                    foreach (var value in list.Where(value => !known.Contains(normalize(value.Trim()))))
                        warnings.Add(Message(noun, value, names, leaf.Field, "named", onObjects));
                    break;
            }
        }
        var distinct = warnings.Distinct(StringComparer.Ordinal).ToList();
        if (distinct.Count <= MaxWarnings) return distinct;
        var rest = distinct.Count - MaxWarnings;
        return [.. distinct.Take(MaxWarnings), $"... and {rest} more unknown values"];
    }

    private static bool AnyMatch(List<string> names, string pattern, bool whole, bool foldCase)
    {
        try
        {
            var regex = new Regex(whole ? "^(?:" + pattern + ")$" : pattern, (foldCase ? RegexOptions.IgnoreCase : RegexOptions.None) | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
            return names.Any(name => regex.IsMatch(name));
        }
        catch (ArgumentException) { return true; }
        catch (RegexMatchTimeoutException) { return true; }
    }

    private static string Message(string noun, string value, List<string> names, string column, string verb, bool listAll)
    {
        var text = column == "headword"
            ? $"no entry has headword '{value}'"
            : $"no {noun} {(verb == "matching" ? "matching" : "named")} '{value}'";
        var near = Nearest(value, names);
        if (near.Count > 0) text += "; did you mean " + string.Join(" or ", near.Select(name => $"'{name}'")) + "?";
        if (listAll) text += (near.Count > 0 ? " " : "; ") + $"The kinds are: {string.Join(", ", names)}.";
        if (column == "headword")
            text += " An affix headword keeps its FieldWorks morph-type markers (-wa for a suffix, wa- for a prefix, =wa for an enclitic), so a marked value matches only that spelling; a bare value finds every marked spelling.";
        return text;
    }

    // Nearest first: equal apart from case or markers, then containing, then a small edit distance.
    private static List<string> Nearest(string value, List<string> names)
    {
        var target = SubjectFilterRules.Fold(SubjectFilterRules.StripMarkers(value));
        if (target.Length == 0) return [];
        return [.. names.Distinct(StringComparer.Ordinal).Select(name =>
            {
                var folded = SubjectFilterRules.Fold(SubjectFilterRules.StripMarkers(name));
                var rank = folded == target ? 0 : folded.Contains(target, StringComparison.Ordinal) || target.Contains(folded, StringComparison.Ordinal) && folded.Length > 1 ? 1
                    : Distance(folded, target) <= Math.Max(1, target.Length / 4) ? 2 : 3;
                return (Name: name, Rank: rank);
            })
            .Where(item => item.Rank < 3).OrderBy(item => item.Rank).ThenBy(item => item.Name.Length).ThenBy(item => item.Name, StringComparer.Ordinal)
            .Take(Suggestions).Select(item => item.Name)];
    }

    private static int Distance(string a, string b)
    {
        var row = Enumerable.Range(0, b.Length + 1).ToArray();
        for (var i = 1; i <= a.Length; i++)
        {
            var diagonal = row[0];
            row[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var above = row[j];
                row[j] = Math.Min(Math.Min(row[j] + 1, row[j - 1] + 1), diagonal + (a[i - 1] == b[j - 1] ? 0 : 1));
                diagonal = above;
            }
        }
        return row[b.Length];
    }

    private static List<string> Catalog(LcmCache cache, string column)
    {
        var services = cache.ServiceLocator;
        var names = new List<string>();
        void Add(ICmObject item, params IMultiAccessorBase?[] texts)
        {
            foreach (var text in texts)
                if (text is not null && LexiconReader.Text(cache, text) is { Length: > 0 } value) names.Add(value);
            names.Add(CanonicalId.FromGuid(item.Guid).Value);
        }
        switch (column)
        {
            case "class" or "to-class":
                foreach (var item in services.GetInstance<IMoInflClassRepository>().AllInstances()) Add(item, item.Name, item.Abbreviation);
                break;
            case "category" or "to-category":
                foreach (var item in services.GetInstance<IPartOfSpeechRepository>().AllInstances()) Add(item, item.Name, item.Abbreviation);
                break;
            case "morph-type":
                foreach (var item in services.GetInstance<IMoMorphTypeRepository>().AllInstances()) Add(item, item.Name, item.Abbreviation);
                break;
            default:
                foreach (var entry in services.GetInstance<ILexEntryRepository>().AllInstances())
                    if (entry.HeadWord?.Text is { Length: > 0 } headword) names.Add(headword);
                break;
        }
        return names;
    }
}
