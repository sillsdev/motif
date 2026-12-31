using System.Text.RegularExpressions;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.Motif.Contract.Gdr;
using SIL.Motif.Runner.Operations;
using SIL.TextEditing;
using SIL.TextEditing.LCModel;
using SIL.TextEditing.Markdown;

namespace SIL.Motif.Host.Gdr;

/// <summary>One typed source found in the "Guide Sources" list: where it sits and what its block says, or why it could not be read.</summary>
/// <param name="Id">The source item's id.</param>
/// <param name="Kind">The kind, or null when its parent item is not one Motif names.</param>
/// <param name="KindLabel">The name of the kind's item in the list.</param>
/// <param name="Title">The source's name.</param>
/// <param name="Block">The block, or null when the item has none or it could not be read.</param>
/// <param name="Problem">Why the block could not be read; null when it was.</param>
public sealed record GdrSource(Guid Id, GuideSourceKind? Kind, string KindLabel, string Title, GuideSourceBlock? Block, string? Problem);

/// <summary>One Guide section's citation of a source: the section, the source and the citation line that links them.</summary>
/// <param name="Section">The Guide section that cites.</param>
/// <param name="Source">The source item it links to.</param>
/// <param name="Line">The text of the paragraph that holds the link.</param>
/// <param name="At">The locator after <c>at:</c> on that line, or null.</param>
public sealed record GdrSourceCitation(Guid Section, Guid Source, string Line, string? At);

/// <summary>
/// Reads the typed sources of a project and the Guide sections that cite them (#1280). The index is this scan: Motif's store
/// holds nothing, so a rebuilt Baseline lists the same sources and citations because FieldWorks does.
/// </summary>
public static class GdrSourceReader
{
    /// <summary>Told each section whose citations are read, so a test can count the reads.</summary>
    internal static readonly AsyncLocal<Action<Guid>?> CitationsReadForTests = new();

    private static readonly Regex Locator = new(@"\bat:\s*(?<at>.+?)\s*$", RegexOptions.CultureInvariant | RegexOptions.Singleline);

    /// <summary>The sources under the kind items of the list, in list order; empty when the project has no such list.</summary>
    public static IReadOnlyList<GdrSource> Scan(LcmCache cache)
    {
        ArgumentNullException.ThrowIfNull(cache);
        var found = new List<GdrSource>();
        foreach (var kind in GdrSectionSupport.SourceLists(cache).SelectMany(list => list.PossibilitiesOS))
        {
            var label = GdrReader.Texts(kind.Name).FirstOrDefault(name => name.Length > 0) ?? "";
            foreach (var item in kind.SubPossibilitiesOS)
            {
                var paragraphs = item.DiscussionOA?.ParagraphsOS.OfType<IStTxtPara>().Select(p => p.Contents?.Text ?? "").ToArray() ?? [];
                var block = GuideSourceBlock.TryParse(paragraphs, out var problem);
                found.Add(new GdrSource(item.Guid, GuideSourceKind.FindByLabel(label), label,
                    GdrReader.Texts(item.Name).FirstOrDefault(name => name.Length > 0) ?? "", block,
                    block is null ? problem ?? "The source has no motif-source block." : null));
            }
        }
        return found;
    }

    /// <summary>The source whose id, or whose title (any case, when only one matches), is <paramref name="idOrTitle"/>; ambiguous when several share the title.</summary>
    public static GdrSource? Find(IReadOnlyList<GdrSource> sources, string idOrTitle, out bool ambiguous)
    {
        ambiguous = false;
        var wanted = idOrTitle.Trim();
        if (SIL.Motif.Contract.Ids.CanonicalId.TryParse(wanted, out var id) &&
            sources.FirstOrDefault(source => source.Id == id.ToGuid()) is { } byId) return byId;
        var titled = sources.Where(source => string.Equals(source.Title, wanted, StringComparison.OrdinalIgnoreCase)).ToArray();
        ambiguous = titled.Length > 1;
        return titled.Length == 1 ? titled[0] : null;
    }

    /// <summary>Every link from a Guide section's Discussion to a source item, in outline order.</summary>
    public static IReadOnlyList<GdrSourceCitation> Citations(LcmCache cache)
    {
        ArgumentNullException.ThrowIfNull(cache);
        var found = new List<GdrSourceCitation>();
        if (GdrSectionSupport.SourceLists(cache).Length == 0) return found;
        foreach (var section in GdrSectionSupport.AllGuideLists(cache).SelectMany(guide => guide.ReallyReallyAllPossibilities).Where(item => !GdrSectionSupport.IsGuideData(item)))
            found.AddRange(CitationsIn(cache, section.Guid,
                section.DiscussionOA?.ParagraphsOS.OfType<IStTxtPara>().Select(paragraph => Line(paragraph.Contents)) ?? []));
        return found;
    }

    /// <summary>A paragraph as its text and the object data of its runs, which <see cref="CitationsIn"/> reads.</summary>
    public static (string Text, IReadOnlyList<string?> ObjData) Line(ITsString? contents) => contents is null ? ("", []) :
        (contents.Text ?? "", Enumerable.Range(0, contents.RunCount)
            .Select(run => (string?)contents.get_Properties(run).GetStrPropValue((int)FwTextPropType.ktptObjData)).ToArray());

    /// <summary>The links to source items in one section's paragraphs, stored or still only in a Draft.</summary>
    public static IReadOnlyList<GdrSourceCitation> CitationsIn(LcmCache cache, Guid section,
        IEnumerable<(string Text, IReadOnlyList<string?> ObjData)> paragraphs)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(paragraphs);
        CitationsReadForTests.Value?.Invoke(section);
        var found = new List<GdrSourceCitation>();
        var repository = cache.ServiceLocator.ObjectRepository;
        foreach (var (line, objData) in paragraphs)
        {
            var cited = new HashSet<Guid>();
            foreach (var data in objData)
            {
                if (string.IsNullOrEmpty(data) || DefaultObjectMapper.Instance.Describe(data) is not { Guid: { } guid }) continue;
                if (!cited.Add(guid) || !repository.TryGetObject(guid, out var target) || !IsSource(cache, target)) continue;
                found.Add(new GdrSourceCitation(section, guid, line, Locator.Match(line) is { Success: true } match ? match.Groups["at"].Value : null));
            }
        }
        return found;
    }

    private static bool IsSource(LcmCache cache, ICmObject target)
    {
        if (target is not ICmPossibility) return false;
        var owner = target;
        while (owner is ICmPossibility) owner = owner.Owner;
        return owner is ICmPossibilityList list && GdrSectionSupport.SourceLists(cache).Contains(list);
    }
}
