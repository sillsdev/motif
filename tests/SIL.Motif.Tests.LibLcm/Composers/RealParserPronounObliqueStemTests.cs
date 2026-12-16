using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.Parser;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using Xunit.Abstractions;
using static SIL.Motif.Tests.Composers.AffixTestSupport;

namespace SIL.Motif.Tests.Composers;

/// <summary>
/// A pronoun's suppletive oblique stem. The oblique allomorph carries a stem name whose regions are case values,
/// and each case suffix carries its own case value, so the oblique stem parses only with a case suffix.
/// </summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class RealParserPronounObliqueStemTests(PristineProjectFixture pristine, ITestOutputHelper output)
{
    private static readonly string[] Words = ["he", "hen", "obn", "obku", "ob", "oben"];

    [RealParserFact]
    public async Task ACaseSuffixParsesOnlyOnTheObliqueStemAllomorph()
    {
        using var cache = pristine.NewScratch();
        RealParserProject.PrepareForParsing(cache, "h", "e", "o", "b", "n", "k", "u");
        var pronoun = AddCategory(cache, "Pronoun");
        var slot = AddCaseSlot(cache, pronoun);

        var feature = ApplyOps(cache, AuthorInflectionFeatureComposer.Build(cache, new("Case", Anal(cache),
            [new("NOM"), new("GEN"), new("DAT")], null, [pronoun])));
        var caseFeature = Created(feature, FsFeatureSystemFeaturesOperationKinds.Create);
        var values = feature.Operations.Where(op => op.Kind == FsClosedFeatureValuesOperationKinds.Create)
            .Select(op => op.EntityId!.Value).ToArray();
        var oblique = Created(ApplyOps(cache, AuthorStemNameComposer.Build(cache, new(pronoun, "OBL", Anal(cache),
            [[new(caseFeature, values[1])], [new(caseFeature, values[2])]]))), PartOfSpeechStemNamesOperationKinds.Create);

        var names = new Dictionary<Guid, string>();
        var stem = ApplyOps(cache, AuthorLexicalEntryComposer.Build(cache, new AuthorLexicalEntryIntent("he", Vern(cache),
            MorphType(MoMorphTypeTags.kguidMorphStem), "he", Anal(cache),
            new LexicalEntryMsa(LexicalEntryMsaKind.Stem, pronoun))));
        names[Created(stem, LexEntryLexemeFormOperationKinds.CreateLexemeForm).ToGuid()] = "he";
        var alternate = ApplyOps(cache, AuthorAlternateFormComposer.Build(cache, new AuthorAlternateFormIntent(
            Created(stem, LexDbEntriesOperationKinds.Create), "ob", Vern(cache), MorphType(MoMorphTypeTags.kguidMorphStem),
            StemName: oblique)));
        names[Created(alternate, LexEntryAlternateFormsCreateOperationKinds.CreateAlternateForms).ToGuid()] = "ob";
        foreach (var (form, value) in new[] { ("n", values[1]), ("ku", values[2]) })
        {
            var suffix = ApplyOps(cache, AuthorLexicalEntryComposer.Build(cache, new AuthorLexicalEntryIntent(form,
                Vern(cache), MorphType(MoMorphTypeTags.kguidMorphSuffix), form, Anal(cache),
                new LexicalEntryMsa(LexicalEntryMsaKind.Inflectional, pronoun, Slots: [slot],
                    InflFeats: [new(caseFeature, value)]))));
            names[Created(suffix, LexEntryLexemeFormOperationKinds.CreateLexemeForm).ToGuid()] = form;
        }
        var path = cache.ProjectId.Path;
        new FwDataProjectLoader().SavePrivate(cache);

        using var invoker = new PanGlossInvoker();
        var tracer = new PanGlossTracer(invoker);
        var observed = new Dictionary<string, string[]>();
        foreach (var word in Words)
        {
            var outcome = Assert.IsType<PanGlossTraceOutcome.Completed>(
                await tracer.TraceAsync(path, word, CancellationToken.None));
            Assert.True(outcome.Details!.SearchCompleted, word);
            observed[word] = outcome.Document!.Analyses.Select(analysis => string.Join("+", analysis.Morphs.Select(
                morph => Guid.TryParse(morph.FormId, out var id) && names.TryGetValue(id, out var name)
                    ? name : "?" + morph.Form))).ToArray();
            output.WriteLine($"{word}: {string.Join(" | ", observed[word])}");
        }

        Assert.Equal(["he"], observed["he"]);
        Assert.Empty(observed["hen"]);
        Assert.Equal(["ob+n"], observed["obn"]);
        Assert.Equal(["ob+ku"], observed["obku"]);
        Assert.Empty(observed["ob"]);
        Assert.Empty(observed["oben"]);
    }

    private static CanonicalId AddCaseSlot(LcmCache cache, CanonicalId category)
    {
        IMoInflAffixSlot slot = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var owner = Get<IPartOfSpeech>(cache, category);
            slot = cache.ServiceLocator.GetInstance<IMoInflAffixSlotFactory>().Create();
            owner.AffixSlotsOC.Add(slot);
            slot.Name.set_String(cache.DefaultAnalWs, "S-CASE");
            slot.Optional = true;
            var template = cache.ServiceLocator.GetInstance<IMoInflAffixTemplateFactory>().Create();
            owner.AffixTemplatesOS.Add(template);
            template.Name.set_String(cache.DefaultAnalWs, "T-PRON");
            template.Final = true;
            template.SuffixSlotsRS.Add(slot);
        });
        return Id(slot);
    }
}
