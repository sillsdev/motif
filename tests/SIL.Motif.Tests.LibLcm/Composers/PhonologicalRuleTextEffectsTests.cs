using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Runner.Snapshotting;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using static SIL.Motif.Tests.Composers.AffixTestSupport;

namespace SIL.Motif.Tests.Composers;

/// <summary>A Dry Run of a rule edit names the rule and gives its before and after text.</summary>
[Collection(LcmCacheParallelCollections.Group1)]
public sealed class PhonologicalRuleTextEffectsTests(PristineProjectFixture pristine)
{
    private LcmCache Project()
    {
        var cache = pristine.NewScratch();
        RealParserProject.PrepareForParsing(cache, "n", "m", "t", "a", "u");
        return cache;
    }

    private static PhonologicalRuleItem Seg(LcmCache cache, string text) => new(Phoneme: RealParserReadings.Phonemes(cache)[text]);

    private static CanonicalId AddRule(LcmCache cache, string name, PhonologicalRuleItem[] input, PhonologicalRuleItem[]? output,
        EnvironmentContext[] left, EnvironmentContext[] right, IReadOnlyList<PhonologicalRuleOutcome>? outcomes = null) =>
        Created(ApplyOps(cache, AuthorPhonologicalRuleComposer.Build(cache, new(name, PhonologicalRuleDirection.Simultaneous,
            input, output ?? [], left, right, null, outcomes))), PhPhonDataPhonRulesOperationKinds.Create);

    [Fact]
    public void ARuleEditGivesTheRuleIdNameAndBeforeAndAfterText()
    {
        using var cache = Project();
        var a = new EnvironmentContext(Phoneme: Seg(cache, "a").Phoneme);
        var u = new EnvironmentContext(Phoneme: Seg(cache, "u").Phoneme);
        var rule = AddRule(cache, "nasal", [Seg(cache, "n")], [Seg(cache, "m")], [a], [u]);
        var edit = EditPhonologicalRuleComposer.Build(cache, new(rule, new PhonologicalRuleParts(Output: [Seg(cache, "t")], Right: [])));

        var dryRun = ScratchDryRun.Of(cache, Proposal(edit.ToArray()));

        var effect = Assert.Single(dryRun.ExpectedEffects, item => item.Field == PhonologicalRuleTextEffects.Field);
        Assert.Equal(rule, effect.CanonicalId);
        Assert.Equal("n → m / a _ u", effect.Before["notation"]);
        Assert.Equal("n → t / a _", effect.After["notation"]);
        Assert.Equal("nasal", effect.After["name"]);
        JsonAssert.HasMember(effect.Preview!.Value.GetRawText(), "name", "nasal");
    }

    [Fact]
    public void ARuleWithSeveralRightHandSidesWritesEveryOutput()
    {
        using var cache = Project();
        var a = new EnvironmentContext(Phoneme: Seg(cache, "a").Phoneme);
        var rule = AddRule(cache, "cases", [Seg(cache, "n")], null, [], [], [
            new([Seg(cache, "m")], [a], []),
            new([Seg(cache, "t"), Seg(cache, "u")], [], [a]),
            new([], [], [])]);

        var text = PhonologicalRuleNotation.Render(Get<IPhSegmentRule>(cache, rule));

        Assert.Equal("n → m / a _; n → t u / _ a; n → ∅", text);
    }

    [Fact]
    public void ADeletedRuleHasOnlyABeforeSide()
    {
        using var cache = Project();
        var rule = AddRule(cache, "gone", [Seg(cache, "n")], [Seg(cache, "m")], [], []);
        var before = PhonologicalRuleTextEffects.Read(cache);
        ApplyOps(cache, DeletePhonologicalRuleComposer.Build(cache, new(rule, "gone")));
        var effects = new List<SIL.Motif.Model.Effects.ExpectedEffect>();

        PhonologicalRuleTextEffects.Append(before, cache, effects);

        var effect = Assert.Single(effects);
        Assert.Equal("n → m", effect.Before["notation"]);
        Assert.Empty(effect.After);
    }

    [Fact]
    public void ADryRunAndItsApplyGiveTheSameRuleEffectsAndTheSameEffectDigest()
    {
        using var cache = Project();
        var a = new EnvironmentContext(Phoneme: Seg(cache, "a").Phoneme);
        var u = new EnvironmentContext(Phoneme: Seg(cache, "u").Phoneme);
        var rule = AddRule(cache, "nasal", [Seg(cache, "n")], [Seg(cache, "m")], [a], [u]);
        var proposal = Proposal(EditPhonologicalRuleComposer.Build(cache,
            new(rule, new PhonologicalRuleParts(Output: [Seg(cache, "t")], Right: []))).ToArray());
        var dryRun = ScratchDryRun.Of(cache, proposal);

        var receipt = SIL.Motif.Runner.Apply.ProposalApplier.Apply(cache, proposal, dryRun.Anchor, "rule-effect-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person);

        var planned = dryRun.ExpectedEffects.Where(item => item.Field == PhonologicalRuleTextEffects.Field).ToArray();
        var applied = receipt.ActualEffects.Where(item => item.Field == PhonologicalRuleTextEffects.Field).ToArray();
        Assert.Single(planned);
        Assert.Equal(planned.Select(item => (item.CanonicalId, item.Before["notation"], item.After["notation"])),
            applied.Select(item => (item.CanonicalId, item.Before["notation"], item.After["notation"])));
        Assert.Equal(SIL.Motif.Model.Effects.ExpectedEffectSetDigest.Compute(dryRun.ExpectedEffects), dryRun.EffectDigest);
        Assert.Equal(dryRun.EffectDigest, receipt.EffectDigest);
    }
}
