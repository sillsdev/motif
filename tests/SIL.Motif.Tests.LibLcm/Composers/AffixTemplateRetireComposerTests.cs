using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Execution;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using static SIL.Motif.Tests.Composers.AffixTestSupport;

namespace SIL.Motif.Tests.Composers;

/// <summary>Template retirement: what goes, what stays and when it is refused, without the parser.</summary>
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

    [Theory]
    [InlineData("name")]
    [InlineData("description")]
    [InlineData("slot added")]
    [InlineData("slot order")]
    [InlineData("final")]
    [InlineData("disabled")]
    public void ATemplateChangedAfterTheDryRunIsDriftAndStaysAsChanged(string change)
    {
        using var cache = pristine.NewScratch();
        var (verb, slot) = VerbAndSlot(cache);
        var other = Created(ApplyOps(cache, AuthorAffixSlotComposer.Build(cache,
            new AuthorAffixSlotIntent(verb, "OTHER", Anal(cache), false))), PartOfSpeechAffixSlotsOperationKinds.Create);
        var template = TemplateId(cache, verb, "CHANGED", slot);
        if (change == "slot order")
            ApplyOps(cache, EditAffixTemplateComposer.Build(cache,
                new EditAffixTemplateIntent(template, [], [], [slot], [slot, other])));
        var proposal = Proposal(RetireAffixTemplateComposer.Build(cache, new RetireAffixTemplateIntent(template)));
        var anchor = ScratchDryRun.Of(cache, proposal).Anchor;

        var live = Get<IMoInflAffixTemplate>(cache, template);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            switch (change)
            {
                case "name": live.Name.SetAnalysisDefaultWritingSystem("renamed"); break;
                case "description": live.Description.SetAnalysisDefaultWritingSystem("described"); break;
                case "slot added": live.PrefixSlotsRS.Add(Get<IMoInflAffixSlot>(cache, other)); break;
                case "slot order":
                    var first = live.SuffixSlotsRS[0];
                    live.SuffixSlotsRS.RemoveAt(0);
                    live.SuffixSlotsRS.Add(first);
                    break;
                case "final": live.Final = !live.Final; break;
                case "disabled": live.Disabled = !live.Disabled; break;
                default: throw new ArgumentOutOfRangeException(nameof(change));
            }
        });

        var refusal = Assert.Throws<PreconditionRefusal>(() => ProposalApplier.Apply(
            cache, proposal, anchor, "affix-tests", "", ApplyModes.Person));
        Assert.Equal(PreconditionKind.FootprintDrift, refusal.Kind);
        Assert.True(Exists(cache, template));
    }

    [Fact]
    public void ATemplateEditedAndRetiredInOneProposalApplies()
    {
        using var cache = pristine.NewScratch();
        var (verb, slot) = VerbAndSlot(cache);
        var template = TemplateId(cache, verb, "MERGED", slot);

        ApplyOps(cache, [.. EditAffixTemplateComposer.Build(cache, new EditAffixTemplateIntent(template, [], [], [slot], [])),
            .. RetireAffixTemplateComposer.Build(cache, new RetireAffixTemplateIntent(template))]);

        Assert.False(Exists(cache, template));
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
