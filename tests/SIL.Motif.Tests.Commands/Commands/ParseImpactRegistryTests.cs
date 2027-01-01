using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Affected;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group2)]
public sealed class ParseImpactRegistryTests(PristineProjectFixture pristine)
{
    private static OperationEnvelope Op(string kind, Guid target, Guid? entity = null, object? after = null) =>
        new(CanonicalId.Mint(), kind,
            entity is { } e ? CanonicalId.FromGuid(e) : null,
            CanonicalId.FromGuid(target),
            after is null ? null : JsonSerializer.SerializeToElement(after));

    private static void Edit(LcmCache cache, Action body) =>
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, body);

    [Fact]
    public void EveryRegisteredOperationKindHasRegistryEntryAndMatchesMarkRules()
    {
        OperationRegistryBootstrap.Initialize();
        var kinds = OperationHandlerRegistry.RegisteredKinds.Order(StringComparer.Ordinal).ToArray();
        Assert.True(kinds.Length > 100);

        foreach (var kind in kinds)
        {
            var impact = ParseImpactRegistry.ForKindOrNull(kind);
            Assert.NotNull(impact);
            var markRule = MarkRules.For(kind);
            Assert.NotNull(markRule);
            Assert.Equal(impact!.MarkAction.ToString(), markRule!.Family.ToString());
            if (markRule.Family is MarkFamily.Inert or MarkFamily.Unmarkable)
                Assert.False(string.IsNullOrWhiteSpace(markRule.Reason), kind);
        }

        Assert.All(OperationParseImpact.AlwaysNeutralKinds, kind =>
            Assert.Equal(TrialExemption.BothTrialAndReadiness, ParseImpactRegistry.ForKind(kind).Exemption));
        Assert.All(ParseImpactRegistry.ReadinessOnlyGuidePatternKinds, kind =>
            Assert.Equal(TrialExemption.ReadinessOnly, ParseImpactRegistry.ForKind(kind).Exemption));
    }

    [Fact]
    public void MarkRulesOnlyInertKindsStayTrialGated()
    {
        string[] trialGatedInert =
        [
            LexEntryCitationFormOperationKinds.SetCitationForm,
            LexEntryCitationFormOperationKinds.ClearCitationForm,
            "grammar/moInflAffixTemplate/setName",
            "grammar/phSegmentRule/setName",
            "writingSystems/langProject/setHomographWs",
            "lexical/lexEtymology/setComment",
            "lexical/lexPronunciation/setLocation",
            "grammar/partOfSpeech/moveAffixTemplates",
            TextOccurrenceAnalysisOperationKinds.Set,
            WfiMorphBundleSenseOperationKinds.Set,
        ];
        foreach (var kind in trialGatedInert)
        {
            var impact = ParseImpactRegistry.ForKind(kind);
            Assert.Equal(TrialExemption.None, impact.Exemption);
            Assert.Equal(GrammarMarkAction.Inert, impact.MarkAction);
        }
    }

    [Fact]
    public void WordDecisionGateMembershipOpsStayGated()
    {
        string[] gated =
        [
            WfiWordformSpellingStatusOperationKinds.SetSpellingStatus,
            WfiAnalysisOperationKinds.AddRefEvaluations,
            WfiAnalysisOperationKinds.RemoveRefEvaluations,
        ];
        foreach (var kind in gated)
        {
            var impact = ParseImpactRegistry.ForKind(kind);
            Assert.Equal(ParseImpactKind.AffectsGrammar, impact.Kind);
            Assert.Equal(TrialExemption.None, impact.Exemption);
        }
    }

    [Fact]
    public void CitationFormIsInertOnlyWhenStrataCannotMoveAndStaysTrialGated()
    {
        using var cache = pristine.NewScratch();
        var entryId = pristine.Seed.FirstEntryId;
        var op = Op(LexEntryCitationFormOperationKinds.SetCitationForm, entryId, after: new { ws = "en", text = "alt" });

        Edit(cache, () => cache.LangProject.MorphologicalDataOA.ParserParameters = "<ParserParameters><HC><Strata></Strata></HC></ParserParameters>");
        var noStrata = ParseImpactRegistry.ClassifyBatch([op], cache);
        Assert.True(noStrata.AllParseNeutral);
        Assert.True(noStrata.Impacts[0].IsInert);
        Assert.Equal(TrialExemption.None, noStrata.Impacts[0].Exemption);

        Edit(cache, () => cache.LangProject.MorphologicalDataOA.ParserParameters = "<ParserParameters><HC><Strata>foo</Strata></HC></ParserParameters>");
        var withStrata = ParseImpactRegistry.ClassifyBatch([op], cache);
        Assert.False(withStrata.AllParseNeutral);
        Assert.False(withStrata.Impacts[0].IsInert);

        Edit(cache, () => cache.LangProject.MorphologicalDataOA.ParserParameters = "<not-xml");
        var badXml = ParseImpactRegistry.ClassifyBatch([op], cache);
        Assert.False(badXml.AllParseNeutral);
        Assert.False(badXml.Impacts[0].IsInert);
    }

    [Fact]
    public void SenseCreateAndMsaReuseCheckVariantInheritanceAndMergeMsasPreApply()
    {
        using var cache = pristine.NewScratch();
        IPartOfSpeech noun = null!;
        ILexEntry senselessVariant = null!;
        ILexEntry safeEntry = null!;
        IMoStemMsa usedMsa = null!;
        IMoStemMsa unusedEqualMsa = null!;
        IMoStemMsa foreignMsa = null!;

        Edit(cache, () =>
        {
            noun = cache.ServiceLocator.GetInstance<IPartOfSpeechFactory>().Create();
            cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(noun);

            var main = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
            foreignMsa = cache.ServiceLocator.GetInstance<IMoStemMsaFactory>().Create();
            main.MorphoSyntaxAnalysesOC.Add(foreignMsa);
            foreignMsa.PartOfSpeechRA = noun;

            senselessVariant = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
            var entryRef = cache.ServiceLocator.GetInstance<ILexEntryRefFactory>().Create();
            senselessVariant.EntryRefsOS.Add(entryRef);
            entryRef.RefType = LexEntryRefTags.krtVariant;
            entryRef.ComponentLexemesRS.Add(main);

            safeEntry = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
            usedMsa = cache.ServiceLocator.GetInstance<IMoStemMsaFactory>().Create();
            safeEntry.MorphoSyntaxAnalysesOC.Add(usedMsa);
            usedMsa.PartOfSpeechRA = noun;
            unusedEqualMsa = cache.ServiceLocator.GetInstance<IMoStemMsaFactory>().Create();
            safeEntry.MorphoSyntaxAnalysesOC.Add(unusedEqualMsa);
            unusedEqualMsa.PartOfSpeechRA = noun;
            var existingSense = cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create();
            safeEntry.SensesOS.Add(existingSense);
            existingSense.MorphoSyntaxAnalysisRA = usedMsa;
        });

        // Senseless entry with EntryRefsOS is NOT safe.
        var unsafeCreate = Op(LexEntrySensesOperationKinds.Create, senselessVariant.Guid, Guid.NewGuid(), new { });
        Assert.False(ParseImpactRegistry.Classify(unsafeCreate, cache).IsInert);

        // Existing sense entry IS safe to add a sense reusing its used MSA.
        var newSenseId = Guid.NewGuid();
        var safeCreate = Op(LexEntrySensesOperationKinds.Create, safeEntry.Guid, newSenseId, new { });
        var safeMsa = Op(LexSenseMorphoSyntaxAnalysisOperationKinds.SetMorphoSyntaxAnalysis, newSenseId,
            after: new { @ref = CanonicalId.FromGuid(usedMsa.Guid).Value });
        var safeBatch = ParseImpactRegistry.ClassifyBatch([safeCreate, safeMsa], cache);
        Assert.True(safeBatch.AllParseNeutral);

        // Malformed ParserParameters fails closed to MergeMSAs = true, so equal unused sibling is UNSAFE.
        Edit(cache, () => cache.LangProject.MorphologicalDataOA.ParserParameters = "<broken");
        var badParamsMsa = Op(LexSenseMorphoSyntaxAnalysisOperationKinds.SetMorphoSyntaxAnalysis, newSenseId,
            after: new { @ref = CanonicalId.FromGuid(unusedEqualMsa.Guid).Value });
        Assert.False(ParseImpactRegistry.ClassifyBatch([safeCreate, badParamsMsa], cache).AllParseNeutral);

        // Explicit MergeMSAs = true also blocks unused equal sibling.
        Edit(cache, () => cache.LangProject.MorphologicalDataOA.ParserParameters = "<ParserParameters><HC><MergeMSAs>true</MergeMSAs></HC></ParserParameters>");
        Assert.False(ParseImpactRegistry.ClassifyBatch([safeCreate, badParamsMsa], cache).AllParseNeutral);

        // Explicit MergeMSAs = false allows unused equal sibling.
        Edit(cache, () => cache.LangProject.MorphologicalDataOA.ParserParameters = "<ParserParameters><HC><MergeMSAs>false</MergeMSAs></HC></ParserParameters>");
        Assert.True(ParseImpactRegistry.ClassifyBatch([safeCreate, badParamsMsa], cache).AllParseNeutral);

        // Cross-entry MSA is always unsafe.
        var crossEntryMsa = Op(LexSenseMorphoSyntaxAnalysisOperationKinds.SetMorphoSyntaxAnalysis, newSenseId,
            after: new { @ref = CanonicalId.FromGuid(foreignMsa.Guid).Value });
        Assert.False(ParseImpactRegistry.ClassifyBatch([safeCreate, crossEntryMsa], cache).AllParseNeutral);

        // New MSA created in same batch does not exist in beforeCache -> unsafe!
        var brandNewMsaId = Guid.NewGuid();
        var createMsa = Op("lexical/lexEntry/createMorphoSyntaxAnalyses", safeEntry.Guid, brandNewMsaId, new { @class = "MoStemMsa" });
        var newMsaAssign = Op(LexSenseMorphoSyntaxAnalysisOperationKinds.SetMorphoSyntaxAnalysis, newSenseId,
            after: new { @ref = CanonicalId.FromGuid(brandNewMsaId).Value });
        Assert.False(ParseImpactRegistry.ClassifyBatch([createMsa, safeCreate, newMsaAssign], cache).AllParseNeutral);
    }

    [Fact]
    public void UnambiguousScreenClassExcludesOpsThatCanEmitGrammarMarksAndFlagsWalkTimeInert()
    {
        using var cache = pristine.NewScratch();
        var id = pristine.Seed.FirstEntryId;

        // Ops that can emit Environment / Slot / Template marks must NOT classify as unambiguously lexical.
        Assert.Null(ParseImpactRegistry.ClassifyBatch(
            [Op("grammar/moAffixAllomorph/addRefPhoneEnv", id, after: new { member = CanonicalId.FromGuid(id).Value })], cache)
            .UnambiguousScreenClass);
        Assert.Null(ParseImpactRegistry.ClassifyBatch(
            [Op("grammar/moInflAffMsa/addRefSlots", id, after: new { member = CanonicalId.FromGuid(id).Value })], cache)
            .UnambiguousScreenClass);
        Assert.Null(ParseImpactRegistry.ClassifyBatch(
            [Op("lexical/lexEntry/deleteLexemeForm", id)], cache)
            .UnambiguousScreenClass);

        // Strictly stem/derivational MSA edits stay unambiguously lexical.
        Assert.Equal("lexical", ParseImpactRegistry.ClassifyBatch(
            [Op("grammar/moStemMsa/setPartOfSpeech", id)], cache)
            .UnambiguousScreenClass);

        // Walk-time inert ops must NOT be preempted by ListedStemGuessesRefused / cost pre-skip.
        Assert.True(ParseImpactRegistry.ClassifyBatch(
            [Op("grammar/moInflAffixTemplate/addRefPrefixSlots", id)], cache)
            .MayHaveWalkTimeInert);
        Assert.True(ParseImpactRegistry.ClassifyBatch(
            [Op("grammar/phPhonData/createContexts", id, Guid.NewGuid(), new { })], cache)
            .MayHaveWalkTimeInert);
        Assert.True(ParseImpactRegistry.ClassifyBatch(
            [Op(LexSenseMorphoSyntaxAnalysisOperationKinds.SetMorphoSyntaxAnalysis, pristine.Seed.FirstSenseId,
                after: new { @ref = CanonicalId.FromGuid(id).Value })], cache)
            .MayHaveWalkTimeInert);
        Assert.False(ParseImpactRegistry.ClassifyBatch(
            [Op("lexical/lexEntry/deleteLexemeForm", id)], cache)
            .MayHaveWalkTimeInert);
    }
}
