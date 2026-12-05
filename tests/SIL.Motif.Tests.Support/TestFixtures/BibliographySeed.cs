using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;

namespace SIL.Motif.Tests.TestFixtures;

/// <summary>One extra entry carrying a Bibliography, whose one sense carries a Bibliography and a Source.</summary>
/// <param name="EntryId">The entry.</param>
/// <param name="SenseId">Its sense.</param>
public sealed record BibliographySeed(Guid EntryId, Guid SenseId)
{
    /// <summary>The entry's Bibliography, a provenance tag.</summary>
    public const string EntryBibliography = "kaikki@14277cb7 seeded";

    /// <summary>The sense's Bibliography.</summary>
    public const string SenseBibliography = "sense bibliography seeded";

    /// <summary>The sense's Source.</summary>
    public const string SenseSource = "sense source seeded";

    /// <summary>Adds the entry, inside its own unit of work, leaving the shared seeded entries untouched.</summary>
    public static BibliographySeed Add(LcmCache cache)
    {
        var services = cache.ServiceLocator;
        var analWs = cache.DefaultAnalWs;
        ILexEntry entry = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            entry = services.GetInstance<ILexEntryFactory>().Create();
            var lexemeForm = services.GetInstance<IMoStemAllomorphFactory>().Create();
            entry.LexemeFormOA = lexemeForm;
            lexemeForm.MorphTypeRA = services.GetInstance<IMoMorphTypeRepository>()
                .GetObject(MoMorphTypeTags.kguidMorphStem);
            lexemeForm.Form.set_String(cache.DefaultVernWs, "bibliographed");
            var sense = services.GetInstance<ILexSenseFactory>().Create();
            entry.SensesOS.Add(sense);
            entry.Bibliography.set_String(analWs, EntryBibliography);
            sense.Bibliography.set_String(analWs, SenseBibliography);
            sense.Source = TsStringUtils.MakeString(SenseSource, analWs);
        });
        return new BibliographySeed(entry.Guid, entry.SensesOS[0].Guid);
    }
}
