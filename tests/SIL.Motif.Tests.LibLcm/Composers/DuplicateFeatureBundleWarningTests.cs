using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Model.Effects;
using SIL.Motif.Projection;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using static SIL.Motif.Tests.Composers.AffixTestSupport;

namespace SIL.Motif.Tests.Composers;

/// <summary>
/// Dry Run (and Apply, via the shared execution pass) warns when a Draft creates or edits phonemes
/// into identical non-empty phonological feature bundles (<c>hc-duplicate-feature-bundle</c>).
/// </summary>
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class DuplicateFeatureBundleWarningTests(PristineProjectFixture pristine)
{
    private static PhonologicalFeatureValue[] DefineBinary(LcmCache cache, string name)
    {
        var operations = AuthorPhonologicalFeatureComposer.Build(cache, new(name, [new("plus", "+"), new("minus", "-")]));
        SoundSystemComposerTests.Execute(cache, operations);
        var feature = operations[0].EntityId!.Value;
        return operations.Where(o => o.Kind == FsClosedFeatureValuesOperationKinds.Create)
            .Select(o => new PhonologicalFeatureValue(feature, o.EntityId!.Value)).ToArray();
    }

    private static CanonicalId AddPhoneme(LcmCache cache, string name, params PhonologicalFeatureValue[] features)
    {
        var operations = AuthorPhonemeComposer.Build(cache, new(name, [name], features));
        SoundSystemComposerTests.Execute(cache, operations);
        return operations.First(o => o.Kind == PhPhonemeSetPhonemesOperationKinds.Create).EntityId!.Value;
    }

    private static string[] BundleWarnings(IReadOnlyList<ExpectedEffect> effects) =>
        effects.Where(effect => effect.Field == ExpectedEffect.WarningField)
            .Select(effect => effect.After["warning"])
            .Where(text => text.Contains(DuplicateFeatureBundleWarnings.Code, StringComparison.Ordinal))
            .ToArray();

    [Fact]
    public void CreatingPhonemeWithDuplicateFeatureBundleWarnsAndMatchesApply()
    {
        using var cache = pristine.NewScratch();
        var voice = DefineBinary(cache, "voice");
        var nasal = DefineBinary(cache, "nasal");
        AddPhoneme(cache, "b", voice[0], nasal[1]);

        var proposal = Proposal(AuthorPhonemeComposer.Build(cache, new("d", ["d"], [voice[0], nasal[1]])));
        var dryRun = ScratchDryRun.Of(cache, proposal);
        var warning = Assert.Single(BundleWarnings(dryRun.ExpectedEffects));
        Assert.Contains("/b/", warning, StringComparison.Ordinal);
        Assert.Contains("/d/", warning, StringComparison.Ordinal);
        Assert.Contains("voice=+", warning, StringComparison.Ordinal);
        Assert.Contains("nasal=-", warning, StringComparison.Ordinal);

        var projection = DryRunProjectionBuilder.Build("proposal/test", dryRun, proposal);
        Assert.Contains(projection.Warnings, w => w == warning);

        var receipt = ProposalApplier.Apply(cache, proposal, dryRun.Anchor, "tester", "", ApplyModes.Person, dryRunEffects: dryRun.ExpectedEffects);
        Assert.Equal(BundleWarnings(dryRun.ExpectedEffects), BundleWarnings(receipt.ActualEffects));
    }

    [Fact]
    public void CreatingAndEditingTwoPhonemesIntoIdenticalBundlesInOneDraftWarns()
    {
        using var cache = pristine.NewScratch();
        var voice = DefineBinary(cache, "voice");
        var g = AddPhoneme(cache, "g");
        var edit = EditPhonemeFeaturesComposer.Build(cache, new(g, [voice[0]], []));
        var create = AuthorPhonemeComposer.Build(cache, new("z", ["z"], [voice[0]]));

        var dryRun = ScratchDryRun.Of(cache, Proposal(edit.Concat(create).ToArray()));
        var warning = Assert.Single(BundleWarnings(dryRun.ExpectedEffects));
        Assert.Contains("/g/", warning, StringComparison.Ordinal);
        Assert.Contains("/z/", warning, StringComparison.Ordinal);
    }

    [Fact]
    public void EditingPhonemeFeaturesIntoDuplicateBundleWarns()
    {
        using var cache = pristine.NewScratch();
        var voice = DefineBinary(cache, "voice");
        AddPhoneme(cache, "p", voice[1]);
        var b = AddPhoneme(cache, "b", voice[0]);

        var proposal = Proposal(EditPhonemeFeaturesComposer.Build(cache, new(b, [voice[1]], [])));
        var dryRun = ScratchDryRun.Of(cache, proposal);
        var warning = Assert.Single(BundleWarnings(dryRun.ExpectedEffects));
        Assert.Contains("/b/", warning, StringComparison.Ordinal);
        Assert.Contains("/p/", warning, StringComparison.Ordinal);
    }

    [Fact]
    public void DeletingFeatureSpecIntoDuplicateNonEmptyBundleWarns()
    {
        using var cache = pristine.NewScratch();
        var voice = DefineBinary(cache, "voice");
        var nasal = DefineBinary(cache, "nasal");
        AddPhoneme(cache, "b", voice[0]);
        var m = AddPhoneme(cache, "m", voice[0], nasal[0]);

        var proposal = Proposal(EditPhonemeFeaturesComposer.Build(cache, new(m, [], [nasal[0].Feature])));
        var dryRun = ScratchDryRun.Of(cache, proposal);
        var warning = Assert.Single(BundleWarnings(dryRun.ExpectedEffects));
        Assert.Contains("/b/", warning, StringComparison.Ordinal);
        Assert.Contains("/m/", warning, StringComparison.Ordinal);
    }

    [Fact]
    public void DistinctFeatureBundlesEmitNoDuplicateWarning()
    {
        using var cache = pristine.NewScratch();
        var voice = DefineBinary(cache, "voice");
        AddPhoneme(cache, "p", voice[1]);

        var dryRun = ScratchDryRun.Of(cache, Proposal(AuthorPhonemeComposer.Build(cache, new("b", ["b"], [voice[0]]))));
        Assert.Empty(BundleWarnings(dryRun.ExpectedEffects));
    }

    [Fact]
    public void BarePhonemesWithoutFeaturesEmitNoDuplicateWarning()
    {
        using var cache = pristine.NewScratch();
        AddPhoneme(cache, "p");

        var dryRun = ScratchDryRun.Of(cache, Proposal(AuthorPhonemeComposer.Build(cache, new("t", ["t"]))));
        Assert.Empty(BundleWarnings(dryRun.ExpectedEffects));
    }

    [Fact]
    public void UntouchedPreExistingDuplicateBundleIsNotReported()
    {
        using var cache = pristine.NewScratch();
        var voice = DefineBinary(cache, "voice");
        AddPhoneme(cache, "x", voice[0]);
        AddPhoneme(cache, "y", voice[0]);

        // Authoring a distinct phoneme /p/ does not touch /x/ or /y/.
        var dryRun = ScratchDryRun.Of(cache, Proposal(AuthorPhonemeComposer.Build(cache, new("p", ["p"], [voice[1]]))));
        Assert.Empty(BundleWarnings(dryRun.ExpectedEffects));
    }
}
