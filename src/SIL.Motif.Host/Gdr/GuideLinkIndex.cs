using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.Motif.Contract.Dispositions;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Runner.Operations;
using SIL.TextEditing;
using SIL.TextEditing.LCModel;
using SIL.TextEditing.Markdown;

namespace SIL.Motif.Host.Gdr;

/// <summary>One word a Guide section's evidence batches name.</summary>
/// <param name="Form">The word as written, in NFC.</param>
/// <param name="WordId">The FieldWorks wordform the batch names, or null.</param>
/// <param name="Readings">The Reading signature ids the batches name for it, distinct, in the order written.</param>
public sealed record GuideSectionWord(string Form, Guid? WordId, IReadOnlyList<string> Readings);

/// <summary>One Guide section as the link index holds it.</summary>
/// <param name="Id">The section's guid.</param>
/// <param name="Number">The section's <c>GDR-n</c>, or empty when it has none.</param>
/// <param name="Title">The section's name.</param>
/// <param name="Parent">The guid of the section that owns it, or null for a top-level section.</param>
/// <param name="Links">The objects its Discussion links to, distinct, in the order first linked; a picture is not a link.</param>
/// <param name="Words">The words its evidence batches name, in the order first written.</param>
/// <param name="Patterns">The ambiguity patterns it owns, with the state each read as.</param>
public sealed record GuideSection(Guid Id, string Number, string Title, Guid? Parent, IReadOnlyList<Guid> Links, IReadOnlyList<GuideSectionWord> Words,
    IReadOnlyList<GdrPattern> Patterns)
{
    /// <summary>The section's canonical id.</summary>
    public string CanonicalIdText => CanonicalId.FromGuid(Id).Value;
}

/// <summary>
/// The two-way index between Guide sections and the objects, words and Readings they cite (#1279), built by one scan of the Guide:
/// the hyperlink runs of each section's Discussion and the <c>motif-evidence</c> blocks under it. FieldWorks is the source of truth,
/// so nothing is stored: dropping the index and building it again from the same project gives the same answer. A link to an owner
/// covers what it owns, exactly as the Guide check counts coverage.
/// </summary>
public sealed class GuideLinkIndex
{
    private readonly Dictionary<Guid, List<GuideSection>> byLink = [];
    private readonly Dictionary<string, List<GuideSection>> byWord = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, GuideSection> byId = [];

    private GuideLinkIndex(IReadOnlyList<GuideSection> sections)
    {
        Sections = sections;
        foreach (var section in sections)
        {
            byId[section.Id] = section;
            foreach (var link in section.Links) Add(byLink, link, section);
            foreach (var word in section.Words) Add(byWord, WordTypeKey.Of(word.Form), section);
        }
    }

    /// <summary>Every section in outline order across the Guide lists; empty when the project has no Guide.</summary>
    public IReadOnlyList<GuideSection> Sections { get; }

    /// <summary>The section with the guid <paramref name="id"/>, or null.</summary>
    public GuideSection? ById(Guid id) => byId.GetValueOrDefault(id);

    /// <summary>
    /// The sections named by <paramref name="idOrNumber"/>: the canonical id of one section, or a <c>GDR-n</c> number (any case), which two Guide
    /// lists can both hold. Empty when none matches.
    /// </summary>
    public IReadOnlyList<GuideSection> Find(string idOrNumber)
    {
        ArgumentNullException.ThrowIfNull(idOrNumber);
        var wanted = idOrNumber.Trim();
        if (CanonicalId.TryParse(wanted, out var id) && byId.TryGetValue(id.ToGuid(), out var found)) return [found];
        var folded = wanted.Normalize(System.Text.NormalizationForm.FormD);
        return [.. Sections.Where(section => section.Number.Length > 0 &&
            string.Equals(section.Number.Normalize(System.Text.NormalizationForm.FormD), folded, StringComparison.OrdinalIgnoreCase))];
    }

    /// <summary>
    /// The sections whose Discussion links <paramref name="item"/> or an object that owns it, in outline order. The walk up stops at the
    /// list or project that owns the item, after testing it.
    /// </summary>
    public IReadOnlyList<GuideSection> SectionsFor(ICmObject item)
    {
        ArgumentNullException.ThrowIfNull(item);
        var found = new HashSet<GuideSection>();
        for (var at = item; at is not null; at = at.Owner)
        {
            if (byLink.TryGetValue(at.Guid, out var sections)) found.UnionWith(sections);
            if (at is ICmPossibilityList or ILangProject) break;
        }
        return InOrder(found);
    }

    /// <summary>The sections that link <paramref name="guid"/> or an owner of it in <paramref name="cache"/>, or just the object's own sections when the cache no longer holds it.</summary>
    public IReadOnlyList<GuideSection> SectionsFor(LcmCache cache, Guid guid) =>
        cache.ServiceLocator.ObjectRepository.TryGetObject(guid, out var item) ? SectionsFor(item)
            : byLink.TryGetValue(guid, out var direct) ? InOrder(direct) : [];

    /// <summary>The sections that link a wordform spelled <paramref name="form"/> (or one of its analyses) or whose evidence names the word.</summary>
    public IReadOnlyList<GuideSection> SectionsForWord(string form)
    {
        ArgumentNullException.ThrowIfNull(form);
        return byWord.TryGetValue(WordTypeKey.Of(form), out var sections) ? InOrder(sections) : [];
    }

    private IReadOnlyList<GuideSection> InOrder(IEnumerable<GuideSection> sections)
    {
        var wanted = sections.ToHashSet();
        return wanted.Count == 0 ? [] : [.. Sections.Where(wanted.Contains)];
    }

    private static void Add<TKey>(Dictionary<TKey, List<GuideSection>> map, TKey key, GuideSection section) where TKey : notnull
    {
        if (!map.TryGetValue(key, out var list)) map[key] = list = [];
        if (!list.Contains(section)) list.Add(section);
    }

    /// <summary>Reads the Guide of <paramref name="cache"/> once; it never opens a unit of work.</summary>
    public static GuideLinkIndex Build(LcmCache cache)
    {
        ArgumentNullException.ThrowIfNull(cache);
        var batches = GdrEvidenceReader.Scan(cache).Where(batch => batch.Block is not null).ToArray();
        var patterns = GdrPatternReader.Scan(cache);
        var sections = new List<GuideSection>();
        var seen = new HashSet<Guid>();
        foreach (var list in GdrSectionSupport.AllGuideLists(cache))
            foreach (var item in list.ReallyReallyAllPossibilities)
            {
                if (GdrSectionSupport.IsGuideData(item) || !seen.Add(item.Guid)) continue;
                var links = new List<Guid>();
                foreach (var paragraph in item.DiscussionOA?.ParagraphsOS.OfType<IStTxtPara>() ?? [])
                    if (paragraph.Contents is { } contents)
                        foreach (var guid in LinkGuids(contents))
                            if (!links.Contains(guid)) links.Add(guid);
                sections.Add(new GuideSection(item.Guid, GdrSectionSupport.NumberOf(cache, item),
                    GdrReader.Texts(item.Name).FirstOrDefault(text => text.Length > 0) ?? "", (item.Owner as ICmPossibility)?.Guid, links,
                    Words(batches, item.Guid), [.. patterns.Where(pattern => pattern.Section == item.Guid)]));
            }
        return new GuideLinkIndex(WithWordformLinks(cache, sections));
    }

    private static IReadOnlyList<GuideSectionWord> Words(GdrEvidenceBatch[] batches, Guid section)
    {
        var words = new List<(string Form, Guid? Id, List<string> Readings)>();
        foreach (var batch in batches.Where(batch => batch.Block!.Guides.Contains(section)))
            foreach (var row in batch.Block!.Rows)
            {
                var at = words.FindIndex(word => WordTypeKey.Of(word.Form) == row.Key);
                if (at < 0) words.Add((row.Form, row.WordId, [.. row.Readings]));
                else foreach (var reading in row.Readings) if (!words[at].Readings.Contains(reading)) words[at].Readings.Add(reading);
            }
        return [.. words.Select(word => new GuideSectionWord(word.Form, word.Id, word.Readings))];
    }

    // A section that links a wordform, or one of its analyses, is also about the word that wordform spells.
    private static List<GuideSection> WithWordformLinks(LcmCache cache, List<GuideSection> sections)
    {
        var repository = cache.ServiceLocator.ObjectRepository;
        var result = new List<GuideSection>(sections.Count);
        foreach (var section in sections)
        {
            var words = section.Words.ToList();
            foreach (var link in section.Links)
            {
                if (!repository.TryGetObject(link, out var target)) continue;
                var at = target;
                while (at is not null and not IWfiWordform) at = at.Owner;
                if (at is not IWfiWordform wordform) continue;
                foreach (var ws in wordform.Form.AvailableWritingSystemIds)
                    if (wordform.Form.get_String(ws).Text is { Length: > 0 } text &&
                        !words.Any(word => WordTypeKey.Of(word.Form) == WordTypeKey.Of(text)))
                        words.Add(new GuideSectionWord(text.Normalize(System.Text.NormalizationForm.FormC), wordform.Guid, []));
            }
            result.Add(section with { Words = words });
        }
        return result;
    }

    /// <summary>The guid each non-picture hyperlink run of <paramref name="contents"/> names, in run order.</summary>
    internal static IEnumerable<Guid> LinkGuids(ITsString contents)
    {
        for (var run = 0; run < contents.RunCount; run++)
        {
            var data = contents.get_Properties(run).GetStrPropValue((int)FwTextPropType.ktptObjData);
            if (!string.IsNullOrEmpty(data) && DefaultObjectMapper.Instance.Describe(data) is { Guid: { } guid } link &&
                link.Kind != MarkdownObjectKind.Picture)
                yield return guid;
        }
    }
}
