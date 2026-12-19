using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Composers;

/// <summary>Matches PanGloss's <c>focus_may_self_overlap</c> predicate for simultaneous rewrite rules.</summary>
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class SimultaneousFocusOverlapTests(PristineProjectFixture pristine)
{
    private static CanonicalId CreatedId(IReadOnlyList<OperationEnvelope> operations, string kind) =>
        operations.Single(operation => operation.Kind == kind).EntityId!.Value;

    [Fact]
    public void FeaturelessIdenticalGeminateOverlapsWhileDistinctSpellingsDoNot()
    {
        using var cache = pristine.NewScratch();
        var aOps = AuthorPhonemeComposer.Build(cache, new("a", ["a"]));
        SoundSystemComposerTests.Execute(cache, aOps);
        var a = CreatedId(aOps, PhPhonemeSetPhonemesOperationKinds.Create);
        var bOps = AuthorPhonemeComposer.Build(cache, new("b", ["b"]));
        SoundSystemComposerTests.Execute(cache, bOps);
        var b = CreatedId(bOps, PhPhonemeSetPhonemesOperationKinds.Create);

        var geminate = new AuthorPhonologicalRuleIntent("geminate", PhonologicalRuleDirection.Simultaneous,
            [new(Phoneme: a), new(Phoneme: a)], [new(Phoneme: b), new(Phoneme: b)], [], []);
        var distinct = new AuthorPhonologicalRuleIntent("ab to bb", PhonologicalRuleDirection.Simultaneous,
            [new(Phoneme: a), new(Phoneme: b)], [new(Phoneme: b), new(Phoneme: b)], [], []);
        var single = new AuthorPhonologicalRuleIntent("single a", PhonologicalRuleDirection.Simultaneous,
            [new(Phoneme: a)], [new(Phoneme: b)], [], []);
        var iterative = geminate with { Direction = PhonologicalRuleDirection.LeftToRightIterative };

        Assert.True(SimultaneousFocusOverlap.FocusMaySelfOverlap(cache, geminate));
        Assert.False(SimultaneousFocusOverlap.FocusMaySelfOverlap(cache, distinct));
        Assert.False(SimultaneousFocusOverlap.FocusMaySelfOverlap(cache, single));
        Assert.False(SimultaneousFocusOverlap.FocusMaySelfOverlap(cache, iterative));
    }

    [Fact]
    public void ThreeTokenFocusDetectsSkipOverlapAtShiftTwo()
    {
        using var cache = pristine.NewScratch();
        var aOps = AuthorPhonemeComposer.Build(cache, new("a", ["a"]));
        SoundSystemComposerTests.Execute(cache, aOps);
        var a = CreatedId(aOps, PhPhonemeSetPhonemesOperationKinds.Create);
        var bOps = AuthorPhonemeComposer.Build(cache, new("b", ["b"]));
        SoundSystemComposerTests.Execute(cache, bOps);
        var b = CreatedId(bOps, PhPhonemeSetPhonemesOperationKinds.Create);
        var cOps = AuthorPhonemeComposer.Build(cache, new("c", ["c"]));
        SoundSystemComposerTests.Execute(cache, cOps);
        var c = CreatedId(cOps, PhPhonemeSetPhonemesOperationKinds.Create);

        // [a, b, a]: shift 1 fails (a != b), shift 2 overlaps (a == a).
        var aba = new AuthorPhonologicalRuleIntent("aba", PhonologicalRuleDirection.Simultaneous,
            [new(Phoneme: a), new(Phoneme: b), new(Phoneme: a)],
            [new(Phoneme: c), new(Phoneme: b), new(Phoneme: c)], [], []);
        // [a, b, c]: shifts 1 and 2 both fail.
        var abc = new AuthorPhonologicalRuleIntent("abc", PhonologicalRuleDirection.Simultaneous,
            [new(Phoneme: a), new(Phoneme: b), new(Phoneme: c)],
            [new(Phoneme: c), new(Phoneme: b), new(Phoneme: a)], [], []);

        Assert.True(SimultaneousFocusOverlap.FocusMaySelfOverlap(cache, aba));
        Assert.False(SimultaneousFocusOverlap.FocusMaySelfOverlap(cache, abc));
    }

    [Fact]
    public void DisjointFeaturedClassesDoNotOverlapUnlessAnUnspecifiedSegmentExistsOrAlphaBindsTheFeature()
    {
        using var cache = pristine.NewScratch();
        var placeOps = AuthorPhonologicalFeatureComposer.Build(cache, new("place",
            [new("front", "fr"), new("back", "bk")]));
        SoundSystemComposerTests.Execute(cache, placeOps);
        var placeId = CreatedId(placeOps, FsFeatureSystemFeaturesOperationKinds.Create);
        var place = cache.ServiceLocator.GetInstance<IFsClosedFeatureRepository>().GetObject(placeId.ToGuid());
        var frontId = CanonicalId.FromGuid(place.ValuesOC.First(v => v.Name.BestAnalysisAlternative.Text == "front").Guid);
        var backId = CanonicalId.FromGuid(place.ValuesOC.First(v => v.Name.BestAnalysisAlternative.Text == "back").Guid);

        var voiceOps = AuthorPhonologicalFeatureComposer.Build(cache, new("voice",
            [new("on", "on"), new("off", "off")]));
        SoundSystemComposerTests.Execute(cache, voiceOps);
        var voiceId = CreatedId(voiceOps, FsFeatureSystemFeaturesOperationKinds.Create);
        var voice = cache.ServiceLocator.GetInstance<IFsClosedFeatureRepository>().GetObject(voiceId.ToGuid());
        var onId = CanonicalId.FromGuid(voice.ValuesOC.First(v => v.Name.BestAnalysisAlternative.Text == "on").Guid);
        var offId = CanonicalId.FromGuid(voice.ValuesOC.First(v => v.Name.BestAnalysisAlternative.Text == "off").Guid);

        var iOps = AuthorPhonemeComposer.Build(cache, new("i", ["i"],
            [new(placeId, frontId), new(voiceId, onId)]));
        SoundSystemComposerTests.Execute(cache, iOps);
        var uOps = AuthorPhonemeComposer.Build(cache, new("u", ["u"],
            [new(placeId, backId), new(voiceId, onId)]));
        SoundSystemComposerTests.Execute(cache, uOps);

        var ncFrontOps = AuthorNaturalClassComposer.Build(cache, new("Front", "FR",
            Features: [new(placeId, frontId)]));
        SoundSystemComposerTests.Execute(cache, ncFrontOps);
        var ncFront = CreatedId(ncFrontOps, PhPhonDataNaturalClassesOperationKinds.Create);

        var ncBackOps = AuthorNaturalClassComposer.Build(cache, new("Back", "BK",
            Features: [new(placeId, backId)]));
        SoundSystemComposerTests.Execute(cache, ncBackOps);
        var ncBack = CreatedId(ncBackOps, PhPhonDataNaturalClassesOperationKinds.Create);

        var ncVoicedOps = AuthorNaturalClassComposer.Build(cache, new("Voiced", "VCD",
            Features: [new(voiceId, onId)]));
        SoundSystemComposerTests.Execute(cache, ncVoicedOps);
        var ncVoiced = CreatedId(ncVoicedOps, PhPhonDataNaturalClassesOperationKinds.Create);

        var disjoint = new AuthorPhonologicalRuleIntent("front-back", PhonologicalRuleDirection.Simultaneous,
            [new(NaturalClass: ncFront), new(NaturalClass: ncBack)],
            [new(NaturalClass: ncBack), new(NaturalClass: ncFront)], [], []);
        Assert.False(SimultaneousFocusOverlap.FocusMaySelfOverlap(cache, disjoint));

        // Alpha variable on place lets the Voiced class match any place, so [Front, Voiced(alpha place)] overlaps.
        var alphaOverlap = new AuthorPhonologicalRuleIntent("front-voiced", PhonologicalRuleDirection.Simultaneous,
            [new(NaturalClass: ncFront), new(NaturalClass: ncVoiced, Variables: [new("a", placeId, "+")])],
            [new(NaturalClass: ncBack), new(NaturalClass: ncFront)], [], []);
        Assert.True(SimultaneousFocusOverlap.FocusMaySelfOverlap(cache, alphaOverlap));

        // Adding a phoneme that leaves 'place' unset lets [Front, Back] overlap via unification.
        var qOps = AuthorPhonemeComposer.Build(cache, new("q", ["q"], [new(voiceId, offId)]));
        SoundSystemComposerTests.Execute(cache, qOps);
        Assert.True(SimultaneousFocusOverlap.FocusMaySelfOverlap(cache, disjoint));
    }

    [Fact]
    public void AnotherRuleInsertingAClassWithoutAFeatureMakesDisjointFocusOverlap()
    {
        using var cache = pristine.NewScratch();
        var placeOps = AuthorPhonologicalFeatureComposer.Build(cache, new("place",
            [new("front", "fr"), new("back", "bk")]));
        SoundSystemComposerTests.Execute(cache, placeOps);
        var placeId = CreatedId(placeOps, FsFeatureSystemFeaturesOperationKinds.Create);
        var place = cache.ServiceLocator.GetInstance<IFsClosedFeatureRepository>().GetObject(placeId.ToGuid());
        var frontId = CanonicalId.FromGuid(place.ValuesOC.First(v => v.Name.BestAnalysisAlternative.Text == "front").Guid);
        var backId = CanonicalId.FromGuid(place.ValuesOC.First(v => v.Name.BestAnalysisAlternative.Text == "back").Guid);

        var voiceOps = AuthorPhonologicalFeatureComposer.Build(cache, new("voice",
            [new("on", "on"), new("off", "off")]));
        SoundSystemComposerTests.Execute(cache, voiceOps);
        var voiceId = CreatedId(voiceOps, FsFeatureSystemFeaturesOperationKinds.Create);
        var voice = cache.ServiceLocator.GetInstance<IFsClosedFeatureRepository>().GetObject(voiceId.ToGuid());
        var onId = CanonicalId.FromGuid(voice.ValuesOC.First(v => v.Name.BestAnalysisAlternative.Text == "on").Guid);

        var iOps = AuthorPhonemeComposer.Build(cache, new("i", ["i"],
            [new(placeId, frontId), new(voiceId, onId)]));
        SoundSystemComposerTests.Execute(cache, iOps);
        var uOps = AuthorPhonemeComposer.Build(cache, new("u", ["u"],
            [new(placeId, backId), new(voiceId, onId)]));
        SoundSystemComposerTests.Execute(cache, uOps);

        var ncFrontOps = AuthorNaturalClassComposer.Build(cache, new("Front", "FR",
            Features: [new(placeId, frontId)]));
        SoundSystemComposerTests.Execute(cache, ncFrontOps);
        var ncFront = CreatedId(ncFrontOps, PhPhonDataNaturalClassesOperationKinds.Create);

        var ncBackOps = AuthorNaturalClassComposer.Build(cache, new("Back", "BK",
            Features: [new(placeId, backId)]));
        SoundSystemComposerTests.Execute(cache, ncBackOps);
        var ncBack = CreatedId(ncBackOps, PhPhonDataNaturalClassesOperationKinds.Create);

        var ncVoicedOps = AuthorNaturalClassComposer.Build(cache, new("Voiced", "VCD",
            Features: [new(voiceId, onId)]));
        SoundSystemComposerTests.Execute(cache, ncVoicedOps);
        var ncVoiced = CreatedId(ncVoicedOps, PhPhonDataNaturalClassesOperationKinds.Create);

        var disjoint = new AuthorPhonologicalRuleIntent("front-back", PhonologicalRuleDirection.Simultaneous,
            [new(NaturalClass: ncFront), new(NaturalClass: ncBack)],
            [new(NaturalClass: ncBack), new(NaturalClass: ncFront)], [], []);
        Assert.False(SimultaneousFocusOverlap.FocusMaySelfOverlap(cache, disjoint));

        // An epenthesis rule inserting Voiced (which leaves 'place' unset) makes 'place' unconstrained.
        var insertOps = AuthorPhonologicalRuleComposer.Build(cache,
            new("insert voiced", PhonologicalRuleDirection.LeftToRightIterative,
                [], [new(NaturalClass: ncVoiced)], [], []));
        SoundSystemComposerTests.Execute(cache, insertOps);
        Assert.True(SimultaneousFocusOverlap.FocusMaySelfOverlap(cache, disjoint));
    }

    [Fact]
    public void ExistingRegularRuleRespectsDisabledFlag()
    {
        using var cache = pristine.NewScratch();
        var aOps = AuthorPhonemeComposer.Build(cache, new("a", ["a"]));
        SoundSystemComposerTests.Execute(cache, aOps);
        var a = CreatedId(aOps, PhPhonemeSetPhonemesOperationKinds.Create);
        var bOps = AuthorPhonemeComposer.Build(cache, new("b", ["b"]));
        SoundSystemComposerTests.Execute(cache, bOps);
        var b = CreatedId(bOps, PhPhonemeSetPhonemesOperationKinds.Create);

        var ruleOps = AuthorPhonologicalRuleComposer.Build(cache,
            new("geminate", PhonologicalRuleDirection.Simultaneous,
                [new(Phoneme: a), new(Phoneme: a)], [new(Phoneme: b), new(Phoneme: b)], [], []));
        SoundSystemComposerTests.Execute(cache, ruleOps);
        var rule = Assert.IsAssignableFrom<IPhRegularRule>(Assert.Single(cache.LangProject.PhonologicalDataOA.PhonRulesOS));

        Assert.True(SimultaneousFocusOverlap.FocusMaySelfOverlap(cache, rule));
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () => rule.Disabled = true);
        Assert.False(SimultaneousFocusOverlap.FocusMaySelfOverlap(cache, rule));
    }

    [Fact]
    public void ScreenRefusesOnlyLengthChangingOrBoundaryCreatingOverlappingSimultaneousRules()
    {
        using var cache = pristine.NewScratch();
        var aOps = AuthorPhonemeComposer.Build(cache, new("a", ["a"]));
        SoundSystemComposerTests.Execute(cache, aOps);
        var a = CreatedId(aOps, PhPhonemeSetPhonemesOperationKinds.Create);
        var bOps = AuthorPhonemeComposer.Build(cache, new("b", ["b"]));
        SoundSystemComposerTests.Execute(cache, bOps);
        var b = CreatedId(bOps, PhPhonemeSetPhonemesOperationKinds.Create);

        var sameLength = new AuthorPhonologicalRuleIntent("same-len", PhonologicalRuleDirection.Simultaneous,
            [new(Phoneme: a), new(Phoneme: a)], [new(Phoneme: b), new(Phoneme: b)], [], []);
        var shorter = sameLength with { Name = "shorter", Output = [new(Phoneme: b)] };
        var longer = sameLength with { Name = "longer", Output = [new(Phoneme: b), new(Phoneme: b), new(Phoneme: b)] };
        var deletion = sameLength with { Name = "deletion", Output = [] };

        Assert.True(SimultaneousFocusOverlap.FocusMaySelfOverlap(cache, sameLength));
        Assert.False(SimultaneousFocusOverlap.ScreenRefuses(cache, sameLength));
        Assert.Null(SimultaneousFocusOverlap.WarningFor(cache, sameLength));
        Assert.True(SimultaneousFocusOverlap.ScreenRefuses(cache, shorter));
        Assert.NotNull(SimultaneousFocusOverlap.WarningFor(cache, shorter));
        Assert.True(SimultaneousFocusOverlap.ScreenRefuses(cache, longer));
        Assert.True(SimultaneousFocusOverlap.ScreenRefuses(cache, deletion));

        // Direct IPhRegularRule: same-length admitted, boundary-creating refused, boundary-in-focus admitted.
        var ruleOps = AuthorPhonologicalRuleComposer.Build(cache, sameLength);
        SoundSystemComposerTests.Execute(cache, ruleOps);
        var rule = Assert.IsAssignableFrom<IPhRegularRule>(Assert.Single(cache.LangProject.PhonologicalDataOA.PhonRulesOS));
        Assert.False(SimultaneousFocusOverlap.ScreenRefuses(cache, rule));

        var phonemeSet = cache.LangProject.PhonologicalDataOA.PhonemeSetsOS[0];
        OwnedBoundaryMarkerFixture.EnsureReservedMarkers(cache, phonemeSet);
        var wordBdry = phonemeSet.BoundaryMarkersOC.First(p => p.Guid == LangProjectTags.kguidPhRuleWordBdry);
        var phonemeB = cache.ServiceLocator.GetInstance<IPhPhonemeRepository>().GetObject(b.ToGuid());
        var bdryCtx = cache.ServiceLocator.GetInstance<IPhSimpleContextBdryFactory>().Create();
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var rhs = rule.RightHandSidesOS[0];
            rhs.StrucChangeOS.RemoveAt(1);
            rhs.StrucChangeOS.Add(bdryCtx);
            bdryCtx.FeatureStructureRA = wordBdry;
        });
        Assert.True(SimultaneousFocusOverlap.ScreenRefuses(cache, rule));

        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var lhsBdry = cache.ServiceLocator.GetInstance<IPhSimpleContextBdryFactory>().Create();
            rule.StrucDescOS.Add(lhsBdry);
            lhsBdry.FeatureStructureRA = wordBdry;
            var rhsSeg = cache.ServiceLocator.GetInstance<IPhSimpleContextSegFactory>().Create();
            rule.RightHandSidesOS[0].StrucChangeOS.Add(rhsSeg);
            rhsSeg.FeatureStructureRA = phonemeB;
        });
        Assert.False(SimultaneousFocusOverlap.ScreenRefuses(cache, rule));
    }
}
