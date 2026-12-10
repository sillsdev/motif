using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Composers;

/// <summary>
/// A feature class lists the phonemes that carry every feature value of its own (Machine synthesis matches by subsumption), so editing a phoneme's or a class's features changes who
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
        Assert.Matches(@"^uses class 'voiced': before \[b\], after \[(b p|p b)\]; underspecified after \[a \(voice\)\] \(not a member: the parser drops", line);
        var warning = Assert.Single(related, item => item.Kind == NaturalClassMembershipChanges.ClassGrowsKind);
        Assert.Equal(f.VoicedClass.Value, warning.Id);
        Assert.Contains("1 rule(s) use it", warning.Name);
        Assert.Equal(["p is also in 'stops'"], warning.Where);
    }

    [Fact]
    public void ChangingTheClassValueToTheOtherOneSwapsMembersAndWarnsWhenTheGainedPhonemeIsInAnotherClass()
    {
        var f = Project();

        var related = NaturalClassMembershipChanges.ReportFeatureEdit(f.Cache, new(f.VoicedClass, [f.Voice[1]], []), targetIsClass: true);

        var user = Assert.Single(related, item => item.Kind == NaturalClassMembershipChanges.ClassUserRuleKind);
        Assert.StartsWith("uses class 'voiced': before [b], after [p]; underspecified after [a (voice)]", Assert.Single(user.Where!));
        var warning = Assert.Single(related, item => item.Kind == NaturalClassMembershipChanges.ClassGrowsKind);
        Assert.Equal(["p is also in 'stops'"], warning.Where);
    }

    [Fact]
    public void APhonemeFeatureEditThatChangesNoClassReportsNothing()
    {
        var f = Project();
        var ops = AuthorPhonologicalFeatureComposer.Build(f.Cache, new("nasal", [new("plus", "+"), new("minus", "-")]));
        SoundSystemComposerTests.Execute(f.Cache, ops);
        var nasalFeature = ops[0].EntityId!.Value;
        var nasalPlus = ops.First(o => o.Kind == FsClosedFeatureValuesOperationKinds.Create).EntityId!.Value;

        var related = NaturalClassMembershipChanges.ReportFeatureEdit(f.Cache, new(f.A, [new(nasalFeature, nasalPlus)], []), targetIsClass: false);

        Assert.Empty(related);
    }

    [Fact]
    public void AFeaturelessPhonemeIsNotInTheClassUntilItIsGivenTheValue()
    {
        var f = Project();

        var related = NaturalClassMembershipChanges.ReportFeatureEdit(f.Cache, new(f.A, [f.Voice[0]], []), targetIsClass: false);

        var user = Assert.Single(related, item => item.Kind == NaturalClassMembershipChanges.ClassUserRuleKind);
        Assert.Matches(@"before \[b\], after \[(a b|b a)\](?!; underspecified after \[a )", Assert.Single(user.Where!));
    }

    [Fact]
    public void ClearingTheValueTakesThePhonemeOutOfTheClassWithoutAGrowthWarning()
    {
        var f = Project();

        var related = NaturalClassMembershipChanges.ReportFeatureEdit(f.Cache, new(f.B, [], [f.Voice[0].Feature]), targetIsClass: false);

        Assert.StartsWith("uses class 'voiced': before [b], after []; underspecified after [", Assert.Single(Assert.Single(related).Where!));
        Assert.Contains("b (voice)", Assert.Single(related).Where![0]);
        Assert.DoesNotContain(related, item => item.Kind == NaturalClassMembershipChanges.ClassGrowsKind);
    }

    [Fact]
    public void AReportOverManyPhonemesAndRulesStaysBoundedAndSaysHowManyRulesWereLeftOut()
    {
        var f = Project();
        var all = new List<OperationEnvelope>();
        for (var i = 0; i < 12; i++)
            SoundSystemComposerTests.Compose(f.Cache, all, () => AuthorPhonemeComposer.Build(f.Cache, new($"v{i}", [$"v{i}"], [f.Voice[0]])));
        for (var i = 0; i < 20; i++)
            SoundSystemComposerTests.Execute(f.Cache, AuthorPhonologicalRuleComposer.Build(f.Cache, new AuthorPhonologicalRuleIntent($"rule {i}",
                PhonologicalRuleDirection.Simultaneous, [new(Phoneme: f.B)], [new(Phoneme: f.P)], [new EnvironmentContext(NaturalClass: f.VoicedClass)], [], new Placement(f.Rule, null))));

        var related = NaturalClassMembershipChanges.ReportFeatureEdit(f.Cache, new(f.VoicedClass, [f.Voice[1]], []), targetIsClass: true);

        var text = string.Concat(related.Select(item => item.Id + item.Name + string.Concat(item.Where ?? [])));
        Assert.True(text.Length < 7000, text.Length.ToString());
        Assert.Contains("+7 more]", string.Concat(related.SelectMany(item => item.Where ?? [])));
        var cut = Assert.Single(related, item => item.Kind == NaturalClassMembershipChanges.TruncatedKind);
        Assert.Contains("more rule(s) use the changed classes", cut.Name);
        Assert.Contains("motif query objects", cut.Name);
    }
}
