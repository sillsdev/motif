using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Composers;

/// <summary>
/// A feature class lists the phonemes whose features unify with its own, so editing a phoneme's or a class's features changes who
/// is in the class. The report names each rule using such a class with the members before and after and warns on growth into
/// another class, the same entries a phoneme merge produces.
/// </summary>
[Collection(LcmCacheParallelCollections.Group1)]
public sealed class FeatureClassMembershipChangesTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly List<LcmCache> _caches = [];

    public void Dispose()
    {
        foreach (var cache in _caches.Where(cache => !cache.IsDisposed)) cache.Dispose();
    }

    private sealed record Fixture(LcmCache Cache, PhonologicalFeatureValue[] Voice, CanonicalId B, CanonicalId P, CanonicalId A,
        CanonicalId VoicedClass, CanonicalId StopsClass, CanonicalId Rule);

    private Fixture Project()
    {
        var cache = pristine.NewScratch();
        _caches.Add(cache);
        var operations = AuthorPhonologicalFeatureComposer.Build(cache, new("voice", [new("plus", "+"), new("minus", "-")]));
        SoundSystemComposerTests.Execute(cache, operations);
        var feature = operations[0].EntityId!.Value;
        var voice = operations.Where(o => o.Kind == FsClosedFeatureValuesOperationKinds.Create)
            .Select(o => new PhonologicalFeatureValue(feature, o.EntityId!.Value)).ToArray();
        var all = new List<OperationEnvelope>();
        var b = SoundSystemComposerTests.Compose(cache, all, () => AuthorPhonemeComposer.Build(cache, new("b", ["b"], [voice[0]])));
        var p = SoundSystemComposerTests.Compose(cache, all, () => AuthorPhonemeComposer.Build(cache, new("p", ["p"], [voice[1]])));
        var a = SoundSystemComposerTests.Compose(cache, all, () => AuthorPhonemeComposer.Build(cache, new("a", ["a"])));
        var voiced = SoundSystemComposerTests.Compose(cache, all,
            () => AuthorNaturalClassComposer.Build(cache, new("voiced", "VCD", Features: [voice[0]])));
        var stops = SoundSystemComposerTests.Compose(cache, all,
            () => AuthorNaturalClassComposer.Build(cache, new("stops", "STP", Members: [p])));
        SoundSystemComposerTests.Execute(cache, AuthorPhonologicalRuleComposer.Build(cache, new AuthorPhonologicalRuleIntent("after voiced",
            PhonologicalRuleDirection.Simultaneous, [new(Phoneme: b)], [new(Phoneme: p)], [new EnvironmentContext(NaturalClass: voiced)], [])));
        var rule = cache.LangProject.PhonologicalDataOA.PhonRulesOS.Single(r => r.Name.BestAnalysisAlternative.Text == "after voiced");
        return new(cache, voice, b, p, a, voiced, stops, CanonicalId.FromGuid(rule.Guid));
    }

    [Fact]
    public void ADevoicedPhonemeGivenTheClassValueJoinsItAndTheRuleListingNamesTheBeforeAndAfterMembers()
    {
        var f = Project();

        var related = NaturalClassMembershipChanges.ReportFeatureEdit(f.Cache, new(f.P, [f.Voice[0]], []), targetIsClass: false);

        var user = Assert.Single(related, item => item.Kind == NaturalClassMembershipChanges.ClassUserRuleKind);
        Assert.Equal(f.Rule.Value, user.Id);
        var line = Assert.Single(user.Where!);
        Assert.Matches(@"^uses class 'voiced': before \[(a b|b a)\], after \[(?:(?!\]).)*\bp\b", line);
        Assert.Matches(@"before \[[^\]]*\]", line);
        Assert.DoesNotMatch(@"before \[[^\]]*\bp\b", line);
        var warning = Assert.Single(related, item => item.Kind == NaturalClassMembershipChanges.ClassGrowsKind);
        Assert.Equal(f.VoicedClass.Value, warning.Id);
        Assert.Contains("1 rule(s) use it", warning.Name);
        Assert.Equal(["p is also in 'stops'"], warning.Where);
    }

    [Fact]
    public void ChangingTheClassValueToTheOtherOneSwapsMembersWithoutGrowthIntoAnotherClassWhenNoneOverlaps()
    {
        var f = Project();

        var related = NaturalClassMembershipChanges.ReportFeatureEdit(f.Cache, new(f.VoicedClass, [f.Voice[1]], []), targetIsClass: true);

        var user = Assert.Single(related, item => item.Kind == NaturalClassMembershipChanges.ClassUserRuleKind);
        Assert.Contains("after [", Assert.Single(user.Where!));
        var warning = Assert.Single(related, item => item.Kind == NaturalClassMembershipChanges.ClassGrowsKind);
        Assert.Equal(["p is also in 'stops'"], warning.Where);
    }

    [Fact]
    public void APhonemeFeatureEditThatChangesNoClassReportsNothing()
    {
        var f = Project();
        var system = f.Cache.LangProject.PhFeatureSystemOA;
        var ops = AuthorPhonologicalFeatureComposer.Build(f.Cache, new("nasal", [new("plus", "+"), new("minus", "-")]));
        SoundSystemComposerTests.Execute(f.Cache, ops);
        var nasalFeature = ops[0].EntityId!.Value;
        var nasalPlus = ops.First(o => o.Kind == FsClosedFeatureValuesOperationKinds.Create).EntityId!.Value;

        var related = NaturalClassMembershipChanges.ReportFeatureEdit(f.Cache, new(f.A, [new(nasalFeature, nasalPlus)], []), targetIsClass: false);

        Assert.NotNull(system);
        Assert.Empty(related);
    }
}
