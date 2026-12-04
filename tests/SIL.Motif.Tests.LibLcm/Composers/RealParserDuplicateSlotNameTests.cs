using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.Parser;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using static SIL.Motif.Tests.Composers.AffixTestSupport;

namespace SIL.Motif.Tests.Composers;

/// <summary>A second slot named like the first is dropped from the template; the forms are synthetic.</summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class RealParserDuplicateSlotNameTests(PristineProjectFixture pristine)
{
    [RealParserFact]
    public async Task ASecondSlotWithTheSameNameIsDroppedFromTheTemplateAndOneWithAnotherNameIsNot()
    {
        using var cache = pristine.NewScratch();
        RealParserProject.PrepareForParsing(cache, "k", "a", "t", "u", "b", "n", "m");
        var ws = Anal(cache);
        var verb = Created(ApplyOps(cache, AuthorPartOfSpeechComposer.Build(cache,
            new AuthorPartOfSpeechIntent("Verb", ws, "V"))), CmPossibilityListPossibilitiesOperationKinds.Create);
        var first = Created(ApplyOps(cache, AuthorAffixSlotComposer.Build(cache,
            new AuthorAffixSlotIntent(verb, "NUMBER", ws, Optional: true))), PartOfSpeechAffixSlotsOperationKinds.Create);
        var sameName = AddSlotDirectly(cache, verb, "NUMBER");
        var otherName = Created(ApplyOps(cache, AuthorAffixSlotComposer.Build(cache,
            new AuthorAffixSlotIntent(verb, "NUMBER TWIN", ws, Optional: true))), PartOfSpeechAffixSlotsOperationKinds.Create);
        ApplyOps(cache, AuthorAffixTemplateComposer.Build(cache,
            new AuthorAffixTemplateIntent(verb, "Verb template", ws, [first, sameName, otherName], [], true)));
        var stem = AddStem(cache, "tub", verb);
        var ka = Prefix(cache, "ka", verb, first);
        var nan = Prefix(cache, "nan", verb, sameName);
        var mu = Prefix(cache, "mu", verb, otherName);
        new FwDataProjectLoader().Save(cache);
        var path = cache.ProjectId.Path;
        using var invoker = new PanGlossInvoker();
        var tracer = new PanGlossTracer(invoker);

        Assert.Equal([[ka.Form, stem.Form]], await Readings(tracer, path, "katub"));
        Assert.Empty(await Readings(tracer, path, "nantub"));
        Assert.Equal([[mu.Form, stem.Form]], await Readings(tracer, path, "mutub"));
    }

    private static CanonicalId AddSlotDirectly(LcmCache cache, CanonicalId category, string name)
    {
        IMoInflAffixSlot slot = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            slot = cache.ServiceLocator.GetInstance<IMoInflAffixSlotFactory>().Create();
            Get<IPartOfSpeech>(cache, category).AffixSlotsOC.Add(slot);
            slot.Name.set_String(cache.DefaultAnalWs, name);
            slot.Optional = true;
        });
        return Id(slot);
    }

    private static (CanonicalId Entry, CanonicalId Msa, CanonicalId Form) Prefix(
        LcmCache cache, string form, CanonicalId category, CanonicalId slot)
    {
        var proposal = ApplyOps(cache, AuthorLexicalEntryComposer.Build(cache, new AuthorLexicalEntryIntent(form,
            Vern(cache), MorphType(MoMorphTypeTags.kguidMorphPrefix), form, Anal(cache),
            new LexicalEntryMsa(LexicalEntryMsaKind.Inflectional, category, Slots: [slot]))));
        return (Created(proposal, LexDbEntriesOperationKinds.Create),
            Created(proposal, LexEntryMorphoSyntaxAnalysesOperationKinds.Create),
            Created(proposal, LexEntryLexemeFormOperationKinds.CreateLexemeForm));
    }

    private static async Task<List<CanonicalId[]>> Readings(PanGlossTracer tracer, string path, string word)
    {
        var outcome = Assert.IsType<PanGlossTraceOutcome.Completed>(
            await tracer.TraceAsync(path, word, CancellationToken.None));
        Assert.True(outcome.Details!.SearchCompleted, word);
        return outcome.Document!.Analyses.Select(analysis => analysis.Morphs
            .Select(morph => CanonicalId.FromGuid(Guid.Parse(morph.FormId!))).ToArray()).ToList();
    }
}
