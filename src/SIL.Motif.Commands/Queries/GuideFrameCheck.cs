using SIL.LCModel;
using SIL.Motif.Contract.Gdr;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Gdr;

namespace SIL.Motif.Commands.Queries;

/// <summary>
/// Compares the Frame a Guide names with the grammar's own objects (<see cref="GrammarInventory.FrameObjects"/>): grammar
/// objects the Frame does not name, and Frame entries that name no object. Each kind gives one finding of at most ten names,
/// so the report stays small however large the grammar is.
/// </summary>
internal static class GuideFrameCheck
{
    private const int SubjectCap = 10;

    /// <summary>The findings and one coverage line per kind. A Guide with no Frame, over a grammar with objects, gives one finding.</summary>
    internal static (IReadOnlyList<GdrSyncFinding> Findings, IReadOnlyList<GdrCoverageKind> Coverage) Check(LcmCache cache)
    {
        ArgumentNullException.ThrowIfNull(cache);
        var frame = GdrSyncChecker.ReadFrame(cache);
        var (findings, coverage) = Compare(frame, GrammarInventory.FrameObjects(cache));
        return ([.. findings, .. SlotOrder(frame, GrammarInventory.FrameTemplates(cache))], coverage);
    }

    /// <summary>
    /// Per template whose slots the Frame lists in another order, one finding naming the template, the order the template has
    /// and the order the Frame gives, and the first Frame bullet out of place. Slots the Frame does not name are left out of
    /// the comparison (the unnamed finding covers them), and so are templates the Frame names fewer than two slots of.
    /// </summary>
    internal static IReadOnlyList<GdrSyncFinding> SlotOrder(GuideFrame? frame, IReadOnlyList<GuideFrameTemplate> templates)
    {
        if (frame is null) return [];
        var framed = frame.Entries.Where(item => item.Kind == "slot").Select(item => item.Name).ToList();
        var findings = new List<GdrSyncFinding>();
        var conflicts = Conflicts(templates, out var contested);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var template in templates)
        {
            var expected = template.Slots.Where(item => framed.Contains(item) && !contested.Contains(item)).ToArray();
            if (expected.Length < 2) continue;
            var actual = framed.Where(expected.Contains).ToArray();
            if (expected.SequenceEqual(actual) || !seen.Add($"{template.Name}|{string.Join("|", expected)}")) continue;
            var at = Enumerable.Range(0, expected.Length).First(index => expected[index] != actual[index]);
            findings.Add(new GdrSyncFinding(GdrSyncCodes.FrameSlotOrder,
                $"The Frame lists the slots of template '{template.Name}' ({template.Category}) as {Order(actual)}, but the template has them as {Order(expected)} " +
                $"(prefix slots outermost first, then suffix slots). The first bullet out of place is '- {actual[at]} (slot)': the template has '{expected[at]}' there. Reorder the slot bullets to match.",
                null, GdrTemplate.FramePartTitle, "slot", 1, [template.Name, .. expected.Take(SubjectCap)]));
        }
        if (findings.Count <= SubjectCap) return [.. findings, .. conflicts.Take(SubjectCap)];
        var extra = findings.Count - SubjectCap;
        return [.. conflicts.Take(SubjectCap), .. findings.Take(SubjectCap - 1), new GdrSyncFinding(GdrSyncCodes.FrameSlotOrder,
            $"{extra + 1} more templates list their slots in a different order in the Frame than the template has them: {string.Join(", ", findings.Skip(SubjectCap - 1).Take(SubjectCap).Select(item => item.Subjects[0]))}.",
            null, GdrTemplate.FramePartTitle, "slot", extra + 1, findings.Skip(SubjectCap - 1).Take(SubjectCap).Select(item => item.Subjects[0]).ToArray())];
    }

    // Slots two templates order oppositely are left out of the Frame comparison: no Frame can satisfy both.
    private static List<GdrSyncFinding> Conflicts(IReadOnlyList<GuideFrameTemplate> templates, out HashSet<string> contested)
    {
        contested = new HashSet<string>(StringComparer.Ordinal);
        var found = new List<GdrSyncFinding>();
        for (var i = 0; i < templates.Count; i++)
            for (var j = i + 1; j < templates.Count; j++)
            {
                var first = templates[i];
                var second = templates[j];
                var order = second.Slots.ToList();
                var shared = first.Slots.Where(second.Slots.Contains).ToArray();
                for (var a = 0; a < shared.Length; a++)
                    for (var b = a + 1; b < shared.Length; b++)
                    {
                        if (order.IndexOf(shared[a]) < order.IndexOf(shared[b])) continue;
                        contested.Add(shared[a]);
                        contested.Add(shared[b]);
                        if (found.Count(item => item.Subjects[0] == first.Name && item.Subjects[1] == second.Name) > 0) continue;
                        found.Add(new GdrSyncFinding(GdrSyncCodes.FrameSlotConflict,
                            $"Templates '{first.Name}' and '{second.Name}' order slots '{shared[a]}' and '{shared[b]}' differently, so no Frame can match both; the Frame's order of those slots is not compared. " +
                            "Make the templates agree, or accept the difference.",
                            null, GdrTemplate.FramePartTitle, "slot", 1, [first.Name, second.Name, shared[a], shared[b]]));
                    }
            }
        return found;
    }

    private static string Order(IReadOnlyList<string> names) =>
        string.Join(" > ", names.Take(SubjectCap)) + (names.Count > SubjectCap ? $" > ... ({names.Count} slots)" : "");

    internal static (IReadOnlyList<GdrSyncFinding> Findings, IReadOnlyList<GdrCoverageKind> Coverage) Compare(
        GuideFrame? frame, IReadOnlyList<GuideFrameObject> objects)
    {
        if (frame is null)
            return objects.Count == 0 ? ([], []) :
            ([new GdrSyncFinding(GdrSyncCodes.FrameMissing,
                $"The Guide has no part titled '{GdrTemplate.FramePartTitle}', so none of the grammar's {objects.Count} word classes, slots, classes, phonemes and glosses is named. " +
                $"Add a part titled '{GdrTemplate.FramePartTitle}' with one bullet per name, such as '- Noun (word class)'. The kinds are {string.Join(", ", GuideFrame.Kinds)}.",
                null, null, null, objects.Count, [])], []);
        var findings = new List<GdrSyncFinding>();
        var coverage = new List<GdrCoverageKind>();
        var named = frame.Entries.ToHashSet();
        var present = objects.SelectMany(item => item.Spellings.Select(name => new GuideFrameEntry(item.Kind, name))).ToHashSet();
        foreach (var kind in GuideFrame.Kinds)
        {
            var ofKind = objects.Where(item => item.Kind == kind).ToArray();
            var unnamed = ofKind.Where(item => !item.Spellings.Any(name => named.Contains(new GuideFrameEntry(item.Kind, name)))).ToArray();
            var orphans = frame.Entries.Where(item => item.Kind == kind && !present.Contains(item)).ToArray();
            coverage.Add(new GdrCoverageKind($"Frame {kind}", ofKind.Length, ofKind.Length - unnamed.Length));
            if (unnamed.Length > 0)
                findings.Add(new GdrSyncFinding(GdrSyncCodes.FrameObjectUnnamed,
                    $"{unnamed.Length} of {ofKind.Length} {kind}(s) are not named in the Frame. Add a bullet '- <name> ({kind})' for each, or remove the object from the grammar.",
                    null, GdrTemplate.FramePartTitle, kind, unnamed.Length, unnamed.Take(SubjectCap).Select(item => item.Name).ToArray()));
            if (orphans.Length > 0)
                findings.Add(new GdrSyncFinding(GdrSyncCodes.FrameEntryNoObject,
                    $"{orphans.Length} {kind} entr{(orphans.Length == 1 ? "y" : "ies")} in the Frame name no object in the grammar. Correct the spelling or remove the bullet.",
                    null, GdrTemplate.FramePartTitle, kind, orphans.Length, orphans.Take(SubjectCap).Select(item => item.Name).ToArray()));
        }
        return (findings, coverage);
    }
}

/// <summary>An affix template and its slot names in word order.</summary>
internal sealed record GuideFrameTemplate(string Name, string Category, IReadOnlyList<string> Slots);

/// <summary>A grammar object the Frame has to name: its shown name, and other spellings the Frame may use for it.</summary>
/// <param name="Kind">One of <see cref="GuideFrame.Kinds"/>.</param>
/// <param name="Name">The name reported when the Frame lacks the object.</param>
/// <param name="Aliases">Other spellings that name the same object, such as a phoneme's codes.</param>
internal sealed record GuideFrameObject(string Kind, string Name, IReadOnlyList<string>? Aliases = null)
{
    internal IEnumerable<string> Spellings => new[] { Name }.Concat(Aliases ?? []);
}
