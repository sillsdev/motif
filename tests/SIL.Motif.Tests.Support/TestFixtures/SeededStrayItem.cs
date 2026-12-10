using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;

namespace SIL.Motif.Tests.TestFixtures;

/// <summary>Writes a Guide sub-item with the given name and Discussion lines straight into a run-time project, as FieldWorks would hold one.</summary>
public static class SeededStrayItem
{
    /// <summary>The old per-word evidence format, kept only so a test can plant one as a person's leftover.</summary>
    public static readonly string[] OldEvidenceLines =
    [
        "```motif-evidence", "version: 1", "role: expected", "by: cli:person", "class: person", "at: 2026-01-01T00:00:00Z",
        "guide: x", "word: kitabu", "```",
    ];

    /// <summary>Adds the item under the Guide section whose abbreviation is <paramref name="section"/>; returns it.</summary>
    public static ICmPossibility Add(LcmCache cache, string section, string name, params string[] lines)
    {
        ICmPossibility? item = null;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var services = cache.ServiceLocator;
            var analysis = cache.DefaultAnalWs;
            var owner = services.GetInstance<ICmPossibilityRepository>().AllInstances()
                .Single(candidate => candidate.Abbreviation.get_String(analysis).Text == section);
            item = services.GetInstance<ICmPossibilityFactory>().Create(Guid.NewGuid(), owner);
            item.Name.set_String(analysis, TsStringUtils.MakeString(name, analysis));
            var text = services.GetInstance<IStTextFactory>().Create();
            item.DiscussionOA = text;
            foreach (var line in lines)
            {
                var paragraph = services.GetInstance<IStTxtParaFactory>().Create();
                text.ParagraphsOS.Add(paragraph);
                paragraph.Contents = TsStringUtils.MakeString(line, analysis);
            }
        });
        return item!;
    }
}
