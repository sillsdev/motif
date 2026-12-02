using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Model.Effects;
using SIL.Motif.Runner.DryRun;

namespace SIL.Motif.Runner.Operations;

/// <summary>
/// Warns when an entry merge makes forms of two entries disjunctive allomorphs of one entry while one stem of the Baseline's
/// parse uses both (ADR 0037). Hermit Crab tries the allomorphs of one entry in order and uses only the first that fits, unless
/// neighbours carry identical environments and classes, which free-fluctuate (Black, "Parsing Conceptual Introduction",
/// section 3.1.4 and 4.1.2: docs/parser-help/workflow/sources/black-flex-conceptual-intro-fulltext.txt lines 3191 and 4082).
/// FieldWorks' Merge Entry says nothing about this. A stem that took both forms as separate entries loses the later reading.
/// </summary>
internal static class MergeDisjunctiveWarnings
{
    private const int Examples = 5;

    /// <summary>The owning entry of every form of the entries the merges name, read before any merge runs.</summary>
    internal static Dictionary<Guid, (Guid Entry, string Name)> OwnersBefore(LcmCache cache, IReadOnlyList<OperationEnvelope> operations)
    {
        var owners = new Dictionary<Guid, (Guid Entry, string Name)>();
        var repository = cache.ServiceLocator.GetInstance<ICmObjectRepository>();
        foreach (var guid in MergedEntryGuids(operations))
        {
            if (!repository.TryGetObject(guid, out var found) || found is not ILexEntry entry) continue;
            foreach (var form in Forms(entry)) owners[form.Guid] = (entry.Guid, entry.HeadWord?.Text ?? entry.Guid.ToString("D"));
        }
        return owners;
    }

    internal static void Append(LcmCache cache, IReadOnlyList<OperationEnvelope> operations, BaselineParseUse? parse,
        IReadOnlyDictionary<Guid, (Guid Entry, string Name)> ownersBefore, List<ExpectedEffect> effects)
    {
        if (parse is null) return;
        var repository = cache.ServiceLocator.GetInstance<ICmObjectRepository>();
        var survivors = operations.Where(op => op.Kind == LexEntryMergeOperationKinds.Merge)
            .Select(op => LexEntryMergePayload.Parse(op.After!.Value).Into.ToGuid()).Distinct()
            .Select(guid => repository.TryGetObject(guid, out var found) ? found as ILexEntry : null).OfType<ILexEntry>().ToArray();
        if (survivors.Length == 0) return;
        if (parse.Skipped > 0)
            Add(effects, survivors[0], $"The merge check read the Baseline parse of the measured words only, and {parse.Skipped} of them have no stored readings and were not checked.");
        if (parse.Words is null)
        {
            Add(effects, survivors[0], "The merge was not checked for disjunctive allomorphs: " + parse.Unavailable +
                " Once merged, Hermit Crab uses only the first form of an entry that fits, so a stem that takes two of the merged " +
                "forms loses the later reading; run a Trial to count the words that lose a parse.");
            return;
        }
        var recognizer = AllomorphBlockWarnings.Recognizer(cache);
        foreach (var entry in survivors)
        {
            if (AllomorphBlockWarnings.Model(entry, recognizer) is not { } allomorphs) continue;
            var forms = allomorphs.Select(hc => hc.Form).DistinctBy(form => form.Guid).ToArray();
            var pairs = new List<(IMoForm A, IMoForm B)>();
            for (var i = 0; i < forms.Length; i++)
                for (var j = i + 1; j < forms.Length; j++)
                    if (Disjunctive(allomorphs, forms[i], forms[j], ownersBefore)) pairs.Add((forms[i], forms[j]));
            if (pairs.Count == 0) continue;
            var used = StemsUsing(cache, parse, pairs, ownersBefore);
            foreach (var pair in pairs)
                if (used.TryGetValue((pair.A.Guid, pair.B.Guid), out var stems) && stems.Count > 0)
                    Add(effects, entry, Warning(entry, pair.A, pair.B, stems));
        }
    }

    private static bool Disjunctive(List<AllomorphBlockWarnings.Hc> all, IMoForm a, IMoForm b, IReadOnlyDictionary<Guid, (Guid Entry, string Name)> owners)
    {
        // Forms already sharing an entry were disjunctive before the merge.
        if (!owners.TryGetValue(a.Guid, out var ownerA) || !owners.TryGetValue(b.Guid, out var ownerB) || ownerA.Entry == ownerB.Entry) return false;
        if (AllomorphBlockWarnings.Text(a) == AllomorphBlockWarnings.Text(b)) return false;
        for (var i = 0; i < all.Count; i++)
            for (var j = i + 1; j < all.Count; j++)
                if (all[i].Form.Guid == a.Guid && all[j].Form.Guid == b.Guid || all[i].Form.Guid == b.Guid && all[j].Form.Guid == a.Guid)
                    if (!AllomorphBlockWarnings.FreeFluctuates(all, i, j)) return true;
        return false;
    }

    private sealed record Stem(string Name, string[] Words);

    private static Dictionary<(Guid, Guid), List<Stem>> StemsUsing(LcmCache cache, BaselineParseUse parse, List<(IMoForm A, IMoForm B)> pairs,
        IReadOnlyDictionary<Guid, (Guid Entry, string Name)> ownersBefore)
    {
        var repository = cache.ServiceLocator.GetInstance<ICmObjectRepository>();
        var wanted = pairs.SelectMany(pair => new[] { pair.A.Guid, pair.B.Guid }).ToHashSet();
        // Per stem entry: the wanted forms it was read with, and a word for each.
        var byStem = new Dictionary<Guid, (string Name, Dictionary<Guid, SortedSet<string>> Forms)>();
        foreach (var word in parse.Words!)
            foreach (var reading in word.Readings)
            {
                var ids = reading.Forms.Select(id => id.ToGuid()).ToArray();
                if (!ids.Any(wanted.Contains)) continue;
                foreach (var id in ids)
                {
                    if (!repository.TryGetObject(id, out var found) || found is not IMoStemAllomorph { Owner: ILexEntry owner }) continue;
                    // A merged stem form belongs to the entry it came from, not to the survivor it joined.
                    var (stemGuid, stemName) = ownersBefore.TryGetValue(id, out var before)
                        ? before : (owner.Guid, owner.HeadWord?.Text ?? owner.Guid.ToString("D"));
                    if (!byStem.TryGetValue(stemGuid, out var entry)) byStem[stemGuid] = entry = (stemName, []);
                    foreach (var used in ids.Where(wanted.Contains))
                    {
                        if (!entry.Forms.TryGetValue(used, out var words)) entry.Forms[used] = words = new(StringComparer.Ordinal);
                        words.Add(word.Word);
                    }
                }
            }
        var result = new Dictionary<(Guid, Guid), List<Stem>>();
        foreach (var (name, forms) in byStem.Values)
            foreach (var pair in pairs)
                if (forms.TryGetValue(pair.A.Guid, out var withA) && forms.TryGetValue(pair.B.Guid, out var withB))
                {
                    if (!result.TryGetValue((pair.A.Guid, pair.B.Guid), out var list)) result[(pair.A.Guid, pair.B.Guid)] = list = [];
                    list.Add(new Stem(name, [withA.Min!, withB.Min!]));
                }
        return result;
    }

    private static string Warning(ILexEntry entry, IMoForm a, IMoForm b, List<Stem> stems)
    {
        var examples = string.Join(", ", stems.OrderBy(stem => stem.Name, StringComparer.Ordinal).Take(Examples)
            .Select(stem => $"'{stem.Name}' ({string.Join(" and ", stem.Words.Select(word => $"'{word}'"))})"));
        var more = stems.Count > Examples ? $" and {stems.Count - Examples} more" : "";
        return $"Entry '{entry.HeadWord?.Text}': merging makes '{AllomorphBlockWarnings.Text(a)}' and '{AllomorphBlockWarnings.Text(b)}' " +
            "allomorphs of one entry that do not free-fluctuate, so Hermit Crab uses only the first of them that fits a stem, " +
            $"and {stems.Count} stem(s) in the Baseline parse use both: {examples}{more}. Words that need the later form lose that " +
            "reading. Keep the entries separate, or give the two forms the same environments and inflection classes and list them next to " +
            "each other (allomorphs with identical constraints are free variants; Black, Parsing Conceptual Introduction, 3.1.4 and 4.1.2).";
    }

    private static void Add(List<ExpectedEffect> effects, ILexEntry entry, string warning) =>
        effects.Add(new(CanonicalId.FromGuid(entry.Guid), ExpectedEffect.WarningField, new Dictionary<string, string>(),
            new Dictionary<string, string> { ["warning"] = warning },
            System.Text.Json.JsonSerializer.SerializeToElement(new { warning })));

    private static IEnumerable<IMoForm> Forms(ILexEntry entry) =>
        entry.AlternateFormsOS.Concat(entry.LexemeFormOA is { } lexeme ? [lexeme] : []);

    private static IEnumerable<Guid> MergedEntryGuids(IReadOnlyList<OperationEnvelope> operations) =>
        operations.Where(op => op.Kind == LexEntryMergeOperationKinds.Merge && op.After is not null && op.Target is not null)
            .SelectMany(op => new[] { op.Target!.Value.ToGuid(), LexEntryMergePayload.Parse(op.After!.Value).Into.ToGuid() }).Distinct();
}
