using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Gdr;

namespace SIL.Motif.Tests.TestFixtures;

/// <summary>Writes an evidence sub-item (#1274) straight into a run-time project, as FieldWorks would hold one.</summary>
public static class SeededEvidence
{
    /// <summary>Adds <paramref name="block"/> as a sub-item of the Guide section whose abbreviation is <paramref name="section"/>; returns the item.</summary>
    public static ICmPossibility Add(LcmCache cache, string section, GuideEvidenceBlock block)
    {
        ICmPossibility? item = null;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var services = cache.ServiceLocator;
            var analysis = cache.DefaultAnalWs;
            var owner = services.GetInstance<ICmPossibilityRepository>().AllInstances()
                .Single(candidate => candidate.Abbreviation.get_String(analysis).Text == section);
            item = services.GetInstance<ICmPossibilityFactory>().Create(Guid.NewGuid(), owner);
            item.Name.set_String(analysis, TsStringUtils.MakeString($"{GuideEvidenceBlock.NamePrefix}{block.Role}, {block.Rows.Count} word(s)", analysis));
            var text = services.GetInstance<IStTextFactory>().Create();
            item.DiscussionOA = text;
            foreach (var line in block.Lines())
            {
                var paragraph = services.GetInstance<IStTxtParaFactory>().Create();
                text.ParagraphsOS.Add(paragraph);
                paragraph.Contents = TsStringUtils.MakeString(line, analysis);
            }
        });
        return item!;
    }
}
