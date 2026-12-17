using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.DomainServices;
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

namespace SIL.Motif.Tests.Composers;

/// <summary>With default compounding off, a word of two noun stems has no analysis until a compound rule joins
/// the two categories, as FieldWorks' HermitCrab loader reads MoEndoCompound and MoExoCompound.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group2)]
public sealed class AuthorCompoundRuleParserTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly LcmCache _cache = pristine.NewScratch();

    public void Dispose()
    {
        if (!_cache.IsDisposed) _cache.Dispose();
    }

    [RealParserFact]
    public async Task AnEndocentricRuleMakesTwoNounStemsOneAnalysableWord()
    {
        var noun = Noun();
        using var invoker = new PanGlossInvoker();
        Assert.Equal(WordOutcome.NoAnalysis, (await ParseAsync(invoker, "bagobago"))["bagobago"]);
        SoundSystemComposerTests.Execute(_cache, AuthorCompoundRuleComposer.Build(_cache,
            new(CompoundRulePayload.Endocentric, null, noun, noun, true, null)));
        new FwDataProjectLoader().SavePrivate(_cache);
        var after = await ParseAsync(invoker, "bagobago", "bago");
        Assert.Equal(WordOutcome.Analysed, after["bagobago"]);
        Assert.Equal(WordOutcome.Analysed, after["bago"]);
    }

    [RealParserFact]
    public async Task AnExocentricRuleMakesTwoNounStemsOneAnalysableWord()
    {
        var noun = Noun();
        using var invoker = new PanGlossInvoker();
        Assert.Equal(WordOutcome.NoAnalysis, (await ParseAsync(invoker, "bagobago"))["bagobago"]);
        SoundSystemComposerTests.Execute(_cache, AuthorCompoundRuleComposer.Build(_cache,
            new(CompoundRulePayload.Exocentric, null, noun, noun, true, noun)));
        new FwDataProjectLoader().SavePrivate(_cache);
        Assert.Equal(WordOutcome.Analysed, (await ParseAsync(invoker, "bagobago"))["bagobago"]);
    }

    [RealParserFact]
    public async Task AMemberExceptionFeatureLetsOnlyTaggedStemsStandAsThatMember()
    {
        var noun = Noun();
        var feature = SeedFeatureAndStems(out var tagged, out var plain);
        SoundSystemComposerTests.Execute(_cache, AuthorCompoundRuleComposer.Build(_cache,
            new(CompoundRulePayload.Endocentric, null, noun, noun, true, null, [feature], null, null)));
        new FwDataProjectLoader().SavePrivate(_cache);
        using var invoker = new PanGlossInvoker();
        var outcomes = await ParseAsync(invoker, tagged + plain, plain + tagged, plain + plain, tagged + tagged, tagged, plain);
        Assert.Equal(WordOutcome.Analysed, outcomes[tagged + plain]);
        Assert.Equal(WordOutcome.Analysed, outcomes[tagged + tagged]);
        Assert.Equal(WordOutcome.NoAnalysis, outcomes[plain + tagged]);
        Assert.Equal(WordOutcome.NoAnalysis, outcomes[plain + plain]);
        Assert.Equal(WordOutcome.Analysed, outcomes[tagged]);
        Assert.Equal(WordOutcome.Analysed, outcomes[plain]);
    }

    [RealParserFact]
    public async Task EditingARuleToAddARestrictionStopsTheUntaggedStemCompounding()
    {
        var noun = Noun();
        var feature = SeedFeatureAndStems(out var tagged, out var plain);
        SoundSystemComposerTests.Execute(_cache, AuthorCompoundRuleComposer.Build(_cache,
            new(CompoundRulePayload.Endocentric, null, noun, noun, true, null)));
        new FwDataProjectLoader().SavePrivate(_cache);
        using var invoker = new PanGlossInvoker();
        var before = await ParseAsync(invoker, tagged + plain, plain + tagged);
        Assert.Equal(WordOutcome.Analysed, before[tagged + plain]);
        Assert.Equal(WordOutcome.Analysed, before[plain + tagged]);

        var rule = _cache.LangProject.MorphologicalDataOA.CompoundRulesOS.Single();
        SoundSystemComposerTests.Execute(_cache, EditCompoundRuleComposer.Build(_cache,
            new EditCompoundRuleIntent(CanonicalId.FromGuid(rule.Guid), null, null, [feature])));
        new FwDataProjectLoader().SavePrivate(_cache);
        var after = await ParseAsync(invoker, tagged + plain, plain + tagged);
        Assert.Equal(WordOutcome.Analysed, after[tagged + plain]);
        Assert.Equal(WordOutcome.NoAnalysis, after[plain + tagged]);

        SoundSystemComposerTests.Execute(_cache, EditCompoundRuleComposer.Build(_cache,
            new EditCompoundRuleIntent(CanonicalId.FromGuid(rule.Guid), null, null, [])));
        new FwDataProjectLoader().SavePrivate(_cache);
        Assert.Equal(WordOutcome.Analysed, (await ParseAsync(invoker, plain + tagged))[plain + tagged]);
    }

    private CanonicalId SeedFeatureAndStems(out string tagged, out string plain)
    {
        tagged = "bago";
        plain = "gab";
        CanonicalId feature = default;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var services = _cache.ServiceLocator;
            var morphology = _cache.LangProject.MorphologicalDataOA;
            morphology.ProdRestrictOA ??= services.GetInstance<ICmPossibilityListFactory>().Create();
            var tag = services.GetInstance<ICmPossibilityFactory>().Create();
            morphology.ProdRestrictOA.PossibilitiesOS.Add(tag);
            tag.Name.set_String(_cache.DefaultAnalWs, "Compoundable");
            feature = CanonicalId.FromGuid(tag.Guid);
            var nounPos = ((IMoStemMsa)services.GetInstance<ILexEntryRepository>().AllInstances()
                .Single(entry => entry.LexemeFormOA.Form.VernacularDefaultWritingSystem.Text == "bago")
                .MorphoSyntaxAnalysesOC.Single()).PartOfSpeechRA;
            ((IMoStemMsa)services.GetInstance<ILexEntryRepository>().AllInstances()
                .Single(entry => entry.LexemeFormOA.Form.VernacularDefaultWritingSystem.Text == "bago")
                .MorphoSyntaxAnalysesOC.Single()).ProdRestrictRC.Add(tag);
            services.GetInstance<ILexEntryFactory>().Create(
                services.GetInstance<IMoMorphTypeRepository>().GetObject(MoMorphTypeTags.kguidMorphStem),
                TsStringUtils.MakeString("gab", _cache.DefaultVernWs), "plain", SandboxGenericMSA.Create(MsaType.kStem, nounPos));
        });
        return feature;
    }

    private CanonicalId Noun()
    {
        var (_, stem) = ProhibitionParserProject.Seed(_cache);
        return CanonicalId.FromGuid(((IMoStemMsa)stem.MorphoSyntaxAnalysesOC.Single()).PartOfSpeechRA.Guid);
    }

    private async Task<Dictionary<string, WordOutcome>> ParseAsync(PanGlossInvoker invoker, params string[] words)
    {
        var outcome = await invoker.RunAsync(new PanGlossRequest.Batch(_cache.ProjectId.Path, words, null),
            "author compound rule", CancellationToken.None);
        var completed = Assert.IsType<PanGlossOutcome.Completed>(outcome);
        return BatchTsvParser.Parse(completed.Output).ToDictionary(row => row.Word, row => row.Outcome);
    }
}
