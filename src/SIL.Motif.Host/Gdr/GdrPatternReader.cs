using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.Motif.Contract.Gdr;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Host.Gdr;

/// <summary>One concurrent form of a pattern as the Guide holds it.</summary>
/// <param name="Id">The form item's guid.</param>
/// <param name="Name">The form item's name, the display text it was staged with.</param>
/// <param name="Morphemes">The analyses its line links, in surface order; empty when the line could not be read.</param>
/// <param name="Problem">Why the line could not be read, or null.</param>
/// <param name="Dangling">The linked objects that do not resolve to a morphological analysis, as <c>id (reason)</c>.</param>
public sealed record GdrPatternForm(Guid Id, string Name, IReadOnlyList<Guid> Morphemes, string? Problem, IReadOnlyList<string> Dangling);

/// <summary>One ambiguity pattern found in the Guide: its section, its block, its forms and what validation found.</summary>
/// <param name="Id">The pattern item's guid.</param>
/// <param name="Section">The guid of the Guide section that owns it.</param>
/// <param name="Name">The pattern item's name.</param>
/// <param name="Block">The block, or null when it could not be read.</param>
/// <param name="Forms">The concurrent forms, in the order the Guide holds them.</param>
/// <param name="State"><c>ok</c>, <c>stale</c>, <c>dangling</c>, <c>retired</c> or <c>unreadable</c>.</param>
/// <param name="Problems">Why the pattern is not <c>ok</c>; empty when it is.</param>
public sealed record GdrPattern(Guid Id, Guid Section, string Name, GuidePatternBlock? Block, IReadOnlyList<GdrPatternForm> Forms, string State,
    IReadOnlyList<string> Problems)
{
    /// <summary>The state of a pattern that reads and whose links all resolve.</summary>
    public const string Ok = "ok";

    /// <summary>
    /// The state of a pattern whose links all resolve but whose stamp no longer matches. ADR 0044 gives the precedence of the states. It keeps its loss protection and loses its waiver and coverage credit. A block with no stamp line is
    /// <see cref="Unreadable"/>: there is no unstamped state to read.
    /// </summary>
    public const string Stale = "stale";

    /// <summary>The state of a pattern with a link that does not resolve or resolves to the wrong class.</summary>
    public const string DanglingState = "dangling";

    /// <summary>The state of a pattern whose block or a form line is malformed, whose name lost its prefix, or that holds too few forms.</summary>
    public const string Unreadable = "unreadable";

    /// <summary>The state of a readable pattern that was retired: it counts for nothing and nothing was deleted.</summary>
    public const string Retired = "retired";
}

/// <summary>
/// Reads and checks the ambiguity patterns of the Grammar Guide (#1455). Nothing is stored in Motif: a rebuilt Baseline holds the same
/// patterns because FieldWorks does. Every read checks every link.
/// </summary>
public static class GdrPatternReader
{
    /// <summary>Every pattern under the Guide in outline order; empty when the project has no Guide.</summary>
    public static IReadOnlyList<GdrPattern> Scan(LcmCache cache)
    {
        ArgumentNullException.ThrowIfNull(cache);
        var found = new List<GdrPattern>();
        foreach (var list in GdrSectionSupport.AllGuideLists(cache)) Walk(cache, list.PossibilitiesOS, found);
        return found;
    }

    private static void Walk(LcmCache cache, IEnumerable<ICmPossibility> items, List<GdrPattern> found)
    {
        foreach (var item in items)
        {
            if (GdrSectionSupport.IsPatternItem(item)) { found.Add(Read(cache, item)); continue; }
            if (GdrSectionSupport.IsEvidenceItem(item)) continue;
            Walk(cache, item.SubPossibilitiesOS, found);
        }
    }

    private static GdrPattern Read(LcmCache cache, ICmPossibility item)
    {
        var problems = new List<string>();
        var block = GuidePatternBlock.TryParse(Lines(item), out var problem);
        if (block is null) problems.Add(problem ?? "The block could not be read.");
        var forms = new List<GdrPatternForm>();
        var unreadable = block is null;
        if (!GdrSectionSupport.HasPatternName(item))
        {
            unreadable = true;
            problems.Add($"name-prefix-lost: the item's name does not start '{GuidePatternBlock.NamePrefix}'; rename it so it does, or retire it.");
        }
        var dangling = false;
        foreach (var child in item.SubPossibilitiesOS)
        {
            var parsed = GuidePatternBlock.TryParseForm(Lines(child), out var formProblem);
            var morphemes = parsed ?? [];
            var bad = new List<string>();
            foreach (var morpheme in morphemes) if (Check<IMoMorphSynAnalysis>(cache, morpheme, "a morphological analysis") is { } reason) bad.Add(reason);
            forms.Add(new GdrPatternForm(child.Guid, NameOf(child), morphemes, formProblem, bad));
            if (formProblem is not null) { unreadable = true; problems.Add($"Form {Id(child.Guid)}: {formProblem}"); }
            foreach (var reason in bad) { dangling = true; problems.Add($"Form {Id(child.Guid)} links {reason}."); }
        }
        if (forms.Count(form => form.Problem is null && form.Morphemes.Count == 0) > 1)
        {
            unreadable = true;
            problems.Add($"More than one form is {GuidePatternBlock.NoneForm}; a pattern has at most one.");
        }
        if (forms.Count < GuidePatternBlock.MinForms)
        {
            unreadable = true;
            problems.Add($"The pattern holds {forms.Count} form(s); a pattern needs at least {GuidePatternBlock.MinForms}.");
        }
        if (block is not null)
        {
            foreach (var reason in new[] { Check<IPartOfSpeech>(cache, block.Pos, "a category", PosKey), Check<IMoInflClass>(cache, block.InflClass, "an inflection class", InflKey),
                Check<IMoInflAffixSlot>(cache, block.Slot, "an affix slot", SlotKey) })
                if (reason is not null) { dangling = true; problems.Add(reason + "."); }
        }
        var stale = false;
        if (block is not null && !unreadable && !dangling && block.Retirement is null)
        {
            if (item.Owner is ICmPossibility section && Changed(GuideClaimStamp.Of(section), block.Stamp))
            {
                stale = true;
                problems.Add($"stale-claim: the claim parts of section {Id(section.Guid)} changed since the pattern was stated; if it still holds, reaffirm it with a reason (guide reaffirm --section {Id(section.Guid)} --reason \"<why>\"); if what it covers changed, retire it and stage a new one (guide pattern retire, guide pattern add).");
            }
            var analyses = forms.SelectMany(form => form.Morphemes).Distinct()
                .Select(guid => cache.ServiceLocator.ObjectRepository.GetObject(guid)).OfType<IMoMorphSynAnalysis>().ToList();
            if (Changed(GuideMorphemeStamp.Of(analyses, block.GlossWs), block.Morphemes))
            {
                stale = true;
                problems.Add($"stale-morphemes: a linked analysis changed its category, class, slots, features or gloss since the pattern was stated; if it still holds, reaffirm it with a reason (guide reaffirm --section {Id((item.Owner as ICmPossibility)?.Guid ?? Guid.Empty)} --reason \"<why>\"); if what it covers changed, retire it and stage a new one (guide pattern retire, guide pattern add).");
            }
        }
        return new GdrPattern(item.Guid, (item.Owner as ICmPossibility)?.Guid ?? Guid.Empty, NameOf(item), block, forms,
            unreadable ? GdrPattern.Unreadable : block?.Retirement is not null ? GdrPattern.Retired : dangling ? GdrPattern.DanglingState : stale ? GdrPattern.Stale : GdrPattern.Ok, problems);
    }

    // A stamp made by another algorithm (another tag) is told apart, never read as a change.
    private static bool Changed(string current, string stored) =>
        current.Split(':')[0] == stored.Split(':')[0] && current != stored;

    private const string PosKey = "pos";
    private const string InflKey = "inflclass";
    private const string SlotKey = "slot";

    private static string Id(Guid guid) => SIL.Motif.Contract.Ids.CanonicalId.FromGuid(guid).Value;

    private static string NameOf(ICmPossibility item) =>
        GdrReader.Texts(item.Name).FirstOrDefault(text => text.Length > 0) ?? "";

    private static string? Check<T>(LcmCache cache, Guid? guid, string what, string key) where T : class =>
        guid is { } link ? Check<T>(cache, link, what) is { } reason ? $"The {key} narrowing {reason}" : null : null;

    private static string? Check<T>(LcmCache cache, Guid guid, string what) where T : class
    {
        if (!cache.ServiceLocator.ObjectRepository.TryGetObject(guid, out var target)) return $"{Id(guid)} (no such object)";
        return target is T ? null : $"{Id(guid)} (a {target.ClassName}, not {what})";
    }

    private static IReadOnlyList<GuidePatternLine> Lines(ICmPossibility item) => GuidePatternReading.Lines(item);
}
