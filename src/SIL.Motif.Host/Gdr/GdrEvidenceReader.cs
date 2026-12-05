using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.Motif.Contract.Gdr;
using SIL.Motif.Runner.Operations;
using SIL.TextEditing;
using SIL.TextEditing.LCModel;
using SIL.TextEditing.Markdown;

namespace SIL.Motif.Host.Gdr;

/// <summary>One evidence sub-item found in the Guide: where it sits and what its block says, or why it could not be read.</summary>
/// <param name="Item">The sub-item's id.</param>
/// <param name="Section">The id of the Guide section that owns it.</param>
/// <param name="Block">The block, or null when the item could not be read.</param>
/// <param name="Problem">Why the block could not be read; null when it was.</param>
public sealed record GdrEvidenceBatch(Guid Item, Guid Section, GuideEvidenceBlock? Block, string? Problem);

/// <summary>
/// Reads the evidence sub-items of the Grammar Guide (#1274). The derived index is this scan: nothing is stored in Motif's
/// store, so a rebuilt Baseline holds the same rows because FieldWorks does.
/// </summary>
public static class GdrEvidenceReader
{
    /// <summary>The name of the possibility list whose items are a Guide section's typed sources.</summary>
    public const string SourcesListName = GuideSourceBlock.ListName;

    /// <summary>Every evidence sub-item under the Guide, in outline order; empty when the project has no Guide.</summary>
    public static IReadOnlyList<GdrEvidenceBatch> Scan(LcmCache cache)
    {
        ArgumentNullException.ThrowIfNull(cache);
        var found = new List<GdrEvidenceBatch>();
        if (GdrReader.FindList(cache, out _) is { } list) Walk(list.PossibilitiesOS, found);
        return found;
    }

    private static void Walk(IEnumerable<ICmPossibility> items, List<GdrEvidenceBatch> found)
    {
        foreach (var item in items)
        {
            if (GdrSectionSupport.IsEvidenceItem(item))
            {
                var paragraphs = item.DiscussionOA!.ParagraphsOS.OfType<IStTxtPara>().Select(p => p.Contents?.Text ?? "").ToArray();
                var block = GuideEvidenceBlock.TryParse(paragraphs, out var problem);
                found.Add(new GdrEvidenceBatch(item.Guid, (item.Owner as ICmPossibility)?.Guid ?? Guid.Empty, block, problem));
                continue;
            }
            Walk(item.SubPossibilitiesOS, found);
        }
    }

    /// <summary>The Guide section <paramref name="id"/> (a GDR number or a canonical id) names, or null; an evidence item is never one.</summary>
    public static ICmPossibility? FindSection(LcmCache cache, string id)
    {
        ArgumentNullException.ThrowIfNull(cache);
        return GdrReader.FindList(cache, out _) is { } list ? GdrSectionSupport.Find(cache, list, id.Trim()) : null;
    }

    /// <summary>
    /// True when <paramref name="section"/> has a typed source: a link in its Discussion to an item of the
    /// <see cref="SourcesListName"/> list, which is how a Guide section cites what it rests on.
    /// </summary>
    public static bool HasTypedSource(LcmCache cache, ICmPossibility section)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(section);
        var repository = cache.ServiceLocator.ObjectRepository;
        foreach (var paragraph in section.DiscussionOA?.ParagraphsOS.OfType<IStTxtPara>() ?? [])
        {
            if (paragraph.Contents is not { } contents) continue;
            for (var run = 0; run < contents.RunCount; run++)
            {
                var data = contents.get_Properties(run).GetStrPropValue((int)FwTextPropType.ktptObjData);
                if (string.IsNullOrEmpty(data) || DefaultObjectMapper.Instance.Describe(data) is not { Guid: { } guid }) continue;
                if (repository.TryGetObject(guid, out var target) && target is ICmPossibility possibility)
                {
                    ICmObject owner = possibility;
                    while (owner is ICmPossibility) owner = owner.Owner;
                    if (owner is ICmPossibilityList sources && GdrReader.Texts(sources.Name).Any(name => name == SourcesListName))
                        return true;
                }
            }
        }
        return false;
    }
}
