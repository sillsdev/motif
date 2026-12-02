using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Composers;

[Collection(LcmCacheParallelCollections.Group1)]
public sealed class MergePhonemeComposerTests(PristineProjectFixture pristine)
{
    private static CanonicalId Phoneme(LcmCache cache, string name, params string[] representations) =>
        SoundSystemComposerTests.Compose(cache, [],
            () => AuthorPhonemeComposer.Build(cache, new(name, representations)));

    private static CanonicalId Class(LcmCache cache, string name, string abbreviation, params CanonicalId[] members) =>
        SoundSystemComposerTests.Compose(cache, [],
            () => AuthorNaturalClassComposer.Build(cache, new(name, abbreviation, members)));

    private static IPhPhoneme Find(LcmCache cache, CanonicalId id) =>
        (IPhPhoneme)cache.ServiceLocator.GetInstance<ICmObjectRepository>().GetObject(id.ToGuid());

    private static bool Exists(LcmCache cache, CanonicalId id) =>
        cache.ServiceLocator.GetInstance<ICmObjectRepository>().TryGetObject(id.ToGuid(), out _);

    private static string[] Codes(LcmCache cache, CanonicalId id) =>
        Find(cache, id).CodesOS.Select(c => c.Representation.get_String(cache.DefaultVernWs).Text).ToArray();

    private static CanonicalId[] Members(LcmCache cache, CanonicalId id) =>
        ((IPhNCSegments)cache.ServiceLocator.GetInstance<ICmObjectRepository>().GetObject(id.ToGuid()))
            .SegmentsRC.Select(m => CanonicalId.FromGuid(m.Guid)).ToArray();

    private static string Refusal(Action act) => Assert.Throws<InvalidOperationException>(act).Message;

    private static int PhonemeCount(LcmCache cache) =>
        cache.LangProject.PhonologicalDataOA.PhonemeSetsOS[0].PhonemesOC.Count;

    private static void StoreCode(LcmCache cache, CanonicalId id, string text) =>
        SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            Find(cache, id).CodesOS[0].Representation.set_String(cache.DefaultVernWs,
                TsStringUtils.MakeString(text, cache.DefaultVernWs)));

    [Fact]
    public void MovesEverySpellingToTheTargetAndRemovesTheSource()
    {
        using var cache = pristine.NewScratch();
        var u = Phoneme(cache, "u", "u");
        var o = Phoneme(cache, "o", "o", "oh");
        var before = PhonemeCount(cache);

        var operations = MergePhonemeComposer.Build(cache, new(o, u));
        SoundSystemComposerTests.Execute(cache, operations);

        Assert.Equal(["u", "o", "oh"], Codes(cache, u));
        Assert.False(Exists(cache, o));
        Assert.Equal(before - 1, PhonemeCount(cache));
        Assert.Single(operations, item => item.Kind == PhonemeDeleteOperationKinds.DeletePhonemes);
    }

    [Fact]
    public void RepointsEveryNaturalClassWithoutListingTheTargetTwice()
    {
        using var cache = pristine.NewScratch();
        var u = Phoneme(cache, "u", "u");
        var o = Phoneme(cache, "o", "o");
        var a = Phoneme(cache, "a", "a");
        var both = Class(cache, "Vowels", "V", a, u, o);
        var onlySource = Class(cache, "Mid vowels", "M", a, o);
        var alone = Class(cache, "Only o", "O", o);

        SoundSystemComposerTests.Execute(cache, MergePhonemeComposer.Build(cache, new(o, u)));

        Assert.Equal([a, u], Members(cache, both).OrderBy(id => id.Value == a.Value ? 0 : 1));
        Assert.Equal([a, u], Members(cache, onlySource).OrderBy(id => id.Value == a.Value ? 0 : 1));
        Assert.Equal([u], Members(cache, alone));
    }

    [Fact]
    public void DryRunReportsTheUsersItRepointsAndTheCodesItMoves()
    {
        using var cache = pristine.NewScratch();
        var u = Phoneme(cache, "u", "u");
        var o = Phoneme(cache, "o", "o");
        var a = Phoneme(cache, "a", "a");
        var vowels = Class(cache, "Vowels", "V", a, o);

        var users = MergePhonemeComposer.ReadAffectedUsers(cache, new(o, u));

        var user = Assert.Single(users, item => item.Kind == "natural-class");
        Assert.Equal(vowels.Value, user.Id);
        Assert.Contains("Vowels", user.Name);
        Assert.Contains("now names the merged phoneme", user.Name);
        Assert.Equal(["o"], Assert.Single(users, item => item.Kind == MergePhonemeComposer.CodesMovedKind).Where!.Select(code => code[(code.IndexOf(':') + 2)..]));
    }

    private static void StoreEnvironment(LcmCache cache, string text) =>
        SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var environment = cache.ServiceLocator.GetInstance<IPhEnvironmentFactory>().Create();
            cache.LangProject.PhonologicalDataOA.EnvironmentsOS.Add(environment);
            environment.Name.set_String(cache.DefaultAnalWs, "unspaced");
            environment.StringRepresentation = TsStringUtils.MakeString(text, cache.DefaultVernWs);
        });

    [Fact]
    public void AnEnvironmentThatWritesASourceSpellingStaysValidBecauseTheTargetNowOwnsTheSpelling()
    {
        using var cache = pristine.NewScratch();
        var u = Phoneme(cache, "u", "u");
        var o = Phoneme(cache, "o", "o");
        Phoneme(cache, "m", "m");
        Phoneme(cache, "t", "t");
        StoreEnvironment(cache, "/ m o _ t");

        SoundSystemComposerTests.Execute(cache, MergePhonemeComposer.Build(cache, new(o, u)));

        var environment = cache.LangProject.PhonologicalDataOA.EnvironmentsOS.Single();
        Assert.Equal("/ m o _ t", environment.StringRepresentation.Text);
        var index = PhonemeEnvironmentSegmenter.Index(cache, cache.DefaultVernWs, cache.DefaultVernWs);
        var pieces = PhonemeEnvironmentSegmenter.Segment(cache, environment.StringRepresentation.Text, index);
        Assert.Equal(Find(cache, u), pieces.Left.Single(piece => piece.Text == "o").Phoneme);
    }

    [Fact]
    public void ASpellingTheTargetAlreadyHasIsDroppedNotRefused()
    {
        using var cache = pristine.NewScratch();
        var u = Phoneme(cache, "u", "u");
        var o = Phoneme(cache, "o", "o", "oh");
        StoreCode(cache, o, "u");

        var users = MergePhonemeComposer.ReadAffectedUsers(cache, new(o, u));
        SoundSystemComposerTests.Execute(cache, MergePhonemeComposer.Build(cache, new(o, u)));

        Assert.Equal(["u", "oh"], Codes(cache, u));
        Assert.Contains(users, item => item.Kind == MergePhonemeComposer.CodesDroppedKind);
    }

    [Fact]
    public void RefusesASpellingAThirdPhonemeHas()
    {
        using var cache = pristine.NewScratch();
        var u = Phoneme(cache, "u", "u");
        var o = Phoneme(cache, "o", "o");
        var e = Phoneme(cache, "e", "e");
        StoreCode(cache, o, "e");

        var message = Refusal(() => MergePhonemeComposer.Build(cache, new(o, u)));

        Assert.StartsWith(MergePhonemeComposer.CodeConflict, message);
        Assert.Contains(e.Value, message);
    }

    [Fact]
    public void RefusesWithStableNames()
    {
        using var cache = pristine.NewScratch();
        var u = Phoneme(cache, "u", "u");
        var o = Phoneme(cache, "o", "o");

        Assert.StartsWith(MergePhonemeComposer.Same, Refusal(() => MergePhonemeComposer.Build(cache, new(u, u))));
        Assert.ThrowsAny<Exception>(() => MergePhonemeComposer.Build(cache, new(CanonicalId.Mint(), u)));
        Assert.ThrowsAny<Exception>(() => MergePhonemeComposer.Build(cache, new(o, CanonicalId.Mint())));
    }

    [Fact]
    public void SplitRestoresASeparatePhonemeWithTheSpellingAndLeavesTheRestBehind()
    {
        using var cache = pristine.NewScratch();
        var u = Phoneme(cache, "u", "u");
        var o = Phoneme(cache, "o", "o");
        var before = PhonemeCount(cache);
        SoundSystemComposerTests.Execute(cache, MergePhonemeComposer.Build(cache, new(o, u)));
        Assert.Equal(["u", "o"], Codes(cache, u));

        var operations = SplitPhonemeComposer.Build(cache, new(u, "o", "o"));
        SoundSystemComposerTests.Execute(cache, operations);

        Assert.Equal(["u"], Codes(cache, u));
        Assert.Equal(before, PhonemeCount(cache));
        var created = Find(cache, operations.First(item => item.Kind == PhPhonemeSetPhonemesOperationKinds.Create).EntityId!.Value);
        Assert.Equal(["o"], Codes(cache, CanonicalId.FromGuid(created.Guid)));
        Assert.Equal("o", created.Name.get_String(cache.DefaultVernWs).Text);
    }

    [Fact]
    public void SplitRefusesWithStableNames()
    {
        using var cache = pristine.NewScratch();
        var u = Phoneme(cache, "u", "u", "o");
        var t = Phoneme(cache, "t", "t");
        SoundSystemComposerTests.Execute(cache, AuthorEnvironmentComposer.Build(cache,
            new("after o", [new(Phoneme: u)], [new(Phoneme: t)])));

        Assert.StartsWith(EditPhonemeComposer.NotFound, Refusal(() => SplitPhonemeComposer.Build(cache, new(u, "x", "x"))));
        Assert.StartsWith(SplitPhonemeComposer.LastRepresentation, Refusal(() => SplitPhonemeComposer.Build(cache, new(t, "t", "t2"))));
        Assert.StartsWith(SplitPhonemeComposer.NameMissing, Refusal(() => SplitPhonemeComposer.Build(cache, new(u, "o", " "))));
        Assert.StartsWith(EditPhonemeComposer.Referenced, Refusal(() => SplitPhonemeComposer.Build(cache, new(u, "u", "x"))));
    }

    [Fact]
    public void ParsersAreClosedAndReadTheIntents()
    {
        var source = CanonicalId.Mint();
        var target = CanonicalId.Mint();
        var merge = MergePhonemeIntentParser.Parse(JsonDocument.Parse(
            $$"""{"source":"{{source.Value}}","target":"{{target.Value}}"}""").RootElement);
        Assert.Equal(new MergePhonemeIntent(source, target), merge);
        Assert.Throws<ContractParseException>(() => MergePhonemeIntentParser.Parse(JsonDocument.Parse(
            $$"""{"source":"{{source.Value}}","target":"{{target.Value}}","force":true}""").RootElement));
        Assert.Throws<ContractParseException>(() => MergePhonemeIntentParser.Parse(JsonDocument.Parse(
            $$"""{"source":"{{source.Value}}"}""").RootElement));
        var split = SplitPhonemeIntentParser.Parse(JsonDocument.Parse(
            $$"""{"source":"{{source.Value}}","representation":"o","name":"o"}""").RootElement);
        Assert.Equal(new SplitPhonemeIntent(source, "o", "o"), split);
        Assert.Throws<ContractParseException>(() => SplitPhonemeIntentParser.Parse(JsonDocument.Parse(
            $$"""{"source":"{{source.Value}}","representation":"o"}""").RootElement));
    }
}
