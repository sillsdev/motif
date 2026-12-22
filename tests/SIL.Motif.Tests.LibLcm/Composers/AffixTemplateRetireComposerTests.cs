using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using static SIL.Motif.Tests.Composers.AffixTestSupport;

namespace SIL.Motif.Tests.Composers;

/// <summary>Template retirement: what goes, what stays and what the composer refuses, without the parser.</summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class AffixTemplateRetireComposerTests(PristineProjectFixture pristine)
{
    [Fact]
    public void RetiringATemplateKeepsItsSlotsWhetherItStillListsThemOrWasEmptiedFirst()
    {
        using var cache = pristine.NewScratch();
        var (verb, slot) = VerbAndSlot(cache);
        var kept = TemplateId(cache, verb, "KEPT", slot);
        var emptied = TemplateId(cache, verb, "EMPTIED", slot);
        ApplyOps(cache, EditAffixTemplateComposer.Build(cache,
            new EditAffixTemplateIntent(emptied, [], [], [slot], [])));

        ApplyOps(cache, RetireAffixTemplateComposer.Build(cache, new RetireAffixTemplateIntent(emptied)));
        Assert.False(Exists(cache, emptied));
        Assert.Equal([slot.ToGuid()], Get<IMoInflAffixTemplate>(cache, kept).SuffixSlotsRS.Select(value => value.Guid));

        ApplyOps(cache, RetireAffixTemplateComposer.Build(cache, new RetireAffixTemplateIntent(kept)));
        Assert.False(Exists(cache, kept));
        Assert.True(Exists(cache, slot));
        Assert.Empty(Get<IPartOfSpeech>(cache, verb).AffixTemplatesOS);
    }

    [Fact]
    public void ATemplateAStoredAnalysisRefersToIsRefusedAndLeftInPlace()
    {
        using var cache = pristine.NewScratch();
        var (verb, slot) = VerbAndSlot(cache);
        var template = TemplateId(cache, verb, "USED", slot);
        var staged = RetireAffixTemplateComposer.Build(cache, new RetireAffixTemplateIntent(template));
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var wordform = cache.ServiceLocator.GetInstance<IWfiWordformFactory>().Create();
            var analysis = cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>().Create();
            wordform.AnalysesOC.Add(analysis);
            analysis.InflTemplateAppsRS.Add(Get<IMoInflAffixTemplate>(cache, template));
        });

        var composed = Assert.Throws<InvalidOperationException>(() =>
            RetireAffixTemplateComposer.Build(cache, new RetireAffixTemplateIntent(template)));
        Assert.Contains("WfiAnalysis", composed.Message);
        var applied = Assert.ThrowsAny<Exception>(() => ApplyOps(cache, staged));
        Assert.Contains("WfiAnalysis", applied.ToString());
        Assert.True(Exists(cache, template));
    }

    [Fact]
    public void TheIntentIsClosedAndNamesATemplate()
    {
        using var cache = pristine.NewScratch();
        var (_, slot) = VerbAndSlot(cache);
        Assert.ThrowsAny<Exception>(() => RetireAffixTemplateIntentParser.Parse(Json("{}")));
        Assert.ThrowsAny<Exception>(() => RetireAffixTemplateIntentParser.Parse(Json("""{"slot":"x-1"}""")));
        Assert.ThrowsAny<Exception>(() => RetireAffixTemplateComposer.Build(cache, new RetireAffixTemplateIntent(slot)));
    }

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement;

    private static (CanonicalId Verb, CanonicalId Slot) VerbAndSlot(LcmCache cache)
    {
        var verb = Created(ApplyOps(cache, AuthorPartOfSpeechComposer.Build(cache,
            new AuthorPartOfSpeechIntent("Verb", Anal(cache), "V"))), CmPossibilityListPossibilitiesOperationKinds.Create);
        var slot = Created(ApplyOps(cache, AuthorAffixSlotComposer.Build(cache,
            new AuthorAffixSlotIntent(verb, "ONLY", Anal(cache), false))), PartOfSpeechAffixSlotsOperationKinds.Create);
        return (verb, slot);
    }

    private static CanonicalId TemplateId(LcmCache cache, CanonicalId verb, string name, CanonicalId suffixSlot) =>
        Created(ApplyOps(cache, AuthorAffixTemplateComposer.Build(cache,
            new AuthorAffixTemplateIntent(verb, name, Anal(cache), [], [suffixSlot], true))),
            PartOfSpeechAffixTemplatesOperationKinds.Create);
}
