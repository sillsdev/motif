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
        return Compare(GdrSyncChecker.ReadFrame(cache), GrammarInventory.FrameObjects(cache));
    }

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

/// <summary>A grammar object the Frame has to name: its shown name, and other spellings the Frame may use for it.</summary>
/// <param name="Kind">One of <see cref="GuideFrame.Kinds"/>.</param>
/// <param name="Name">The name reported when the Frame lacks the object.</param>
/// <param name="Aliases">Other spellings that name the same object, such as a phoneme's codes.</param>
internal sealed record GuideFrameObject(string Kind, string Name, IReadOnlyList<string>? Aliases = null)
{
    internal IEnumerable<string> Spellings => new[] { Name }.Concat(Aliases ?? []);
}
