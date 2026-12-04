using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands.Affected;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands.Affected;

/// <summary>Pins the universe of words, the set a marked screen makes of it and the digest of its rows.</summary>
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class AffectedSetTests(PristineProjectFixture pristine)
{
    private static OperationEnvelope Op(string kind, Guid target) => new(CanonicalId.Mint("op/"), kind,
        target: CanonicalId.FromGuid(target), after: JsonSerializer.SerializeToElement(new { ws = "x", text = "y" }));

    private AffectedMarks Marked(out string name)
    {
        using var cache = pristine.NewScratch();
        var marks = AffectedMarks.Compute([Op("grammar/moForm/setForm", pristine.Seed.FirstLexemeFormId)], cache, cache);
        name = marks.Queries.Single().Name;
        return marks;
    }

    private AffectedMarks Unmarkable()
    {
        using var cache = pristine.NewScratch();
        return AffectedMarks.Compute([Op("newgroup/newClass/setSomething", pristine.Seed.FirstEntryId)], cache, cache);
    }

    private static MarkedScreenRun Run(string? whole = null, MarkedFallback[]? fallbacks = null, params MarkedWord[] words) =>
        new(words, fallbacks ?? [], whole, "canned", 0);

    private static IReadOnlyList<UniverseWord> Words(params string[] forms) => AffectedSet.Universe(forms, []);

    [Fact]
    public void TheUniverseJoinsTextsAndCorpusAndMergesFormsEqualAfterNfd()
    {
        var universe = AffectedSet.Universe(["café", "ka", " "], ["café", "zi"]);
        Assert.Equal(["café", "ka", "zi"], universe.Select(word => word.Form));
        Assert.Equal(["texts", "corpus"], universe[0].Sources);
        Assert.Equal(["texts"], universe[1].Sources);
        Assert.Equal(["corpus"], universe[2].Sources);
    }

    [Fact]
    public void AllWordformsIncludeAWordformNoTextHolds()
    {
        using var cache = pristine.NewScratch();
        var ws = cache.DefaultVernWs;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            cache.ServiceLocator.GetInstance<IWfiWordformFactory>().Create(TsStringUtils.MakeString("orphanword", ws)));
        Assert.Empty(cache.ServiceLocator.GetInstance<ITextRepository>().AllInstances());

        var forms = LcmWordformCorpus.ExtractForms(cache).ToArray();
        var universe = AffectedSet.Universe(forms, []);

        Assert.Contains("orphanword", forms);
        Assert.Equal(["texts"], universe.Single(word => word.Form == "orphanword").Sources);
    }

    [Fact]
    public void WithNoScreenBackendTheSetIsTheWholeUniverseWithNoCapAndEveryRowSaysWhy()
    {
        var universe = Words(Enumerable.Range(0, 500).Select(index => $"w{index:D4}").ToArray());
        var set = AffectedSet.Compute(universe, Marked(out _), new NoMarkedScreenSource().Screen(null!, _ => { }, default));
        Assert.Equal(500, set.Rows.Count);
        Assert.Equal("screen-unavailable", set.WholeCorpusReason);
        Assert.All(set.Rows, row => Assert.Equal("screen-unavailable", row.Fallback));
    }

    [Fact]
    public void AMaybeIsInTheSetWithItsQueryANoIsNotAndAnUndecidedOrMissingWordIsInAloneWithItsReason()
    {
        var marks = Marked(out var name);
        var universe = Words("maybe", "missing", "no", "unsure");
        var screen = Run(words:
        [
            new MarkedWord("maybe", "maybe", [name], null), new MarkedWord("no", "no", [], null),
            new MarkedWord("unsure", "undecided", [], "parse.timeout"),
        ]);

        var set = AffectedSet.Compute(universe, marks, screen);

        Assert.Null(set.WholeCorpusReason);
        Assert.Equal(["maybe", "missing", "unsure"], set.Rows.Select(row => row.Form));
        Assert.Equal([name], set.Rows[0].Objects);
        Assert.Null(set.Rows[0].Fallback);
        Assert.Equal("undecided:no-row", set.Rows[1].Fallback);
        Assert.Equal("undecided:parse.timeout", set.Rows[2].Fallback);
        Assert.Equal(1, set.Operations.Single().Words);
    }

    [Fact]
    public void EachOperationOfAMergedEnvironmentQueryCountsTheWordsOfTheMergedQuery()
    {
        using var cache = pristine.NewScratch();
        var environments = new List<IPhEnvironment>();
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var allomorph = (IMoStemAllomorph)cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.FirstEntryId).LexemeFormOA;
            for (var index = 0; index < 2; index++)
            {
                var environment = cache.ServiceLocator.GetInstance<IPhEnvironmentFactory>().Create();
                cache.LangProject.PhonologicalDataOA.EnvironmentsOS.Add(environment);
                allomorph.PhoneEnvRC.Add(environment);
                environments.Add(environment);
            }
        });
        var marks = AffectedMarks.Compute([.. environments.Select(environment => new OperationEnvelope(CanonicalId.Mint("op/"),
            "grammar/phEnvironment/setStringRepresentation", target: CanonicalId.FromGuid(environment.Guid),
            after: JsonSerializer.SerializeToElement(new { ws = "x", text = "/ a _" })))], cache, cache);
        var name = marks.Queries.Single().Name;
        Assert.EndsWith("/environments", name, StringComparison.Ordinal);
        var screen = Run(words: [new MarkedWord("a", "maybe", [name], null), new MarkedWord("b", "maybe", [name], null), new MarkedWord("c", "no", [], null)]);

        var set = AffectedSet.Compute(Words("a", "b", "c"), marks, screen);

        Assert.Equal(2, set.Operations.Count);
        Assert.All(set.Operations, operation => Assert.Equal(2, operation.Words));
    }

    [Fact]
    public void ARefusedQueryOnEitherSideMakesTheWholeCorpusTheSetAndNamesTheQuery()
    {
        var marks = Marked(out var name);
        var screen = Run(fallbacks: [new MarkedFallback(name, "after", "mark.unfollowable.phon-rule")],
            words: [new MarkedWord("a", "no", [], null)]);

        var set = AffectedSet.Compute(Words("a", "b"), marks, screen);

        Assert.Equal("query-refused", set.WholeCorpusReason);
        Assert.Equal(["a", "b"], set.Rows.Select(row => row.Form));
        Assert.Equal(name, Assert.Single(set.Fallbacks).Query);
    }

    [Fact]
    public void ARefusedBuildMakesTheWholeCorpusTheSetWithTheBuildsReason()
    {
        var set = AffectedSet.Compute(Words("a", "b"), Marked(out _), Run(whole: "build-refused:construct.unsupported"));
        Assert.Equal("build-refused:construct.unsupported", set.WholeCorpusReason);
        Assert.All(set.Rows, row => Assert.Equal("build-refused:construct.unsupported", row.Fallback));
    }

    [Fact]
    public void AnUnmarkableOperationMakesTheWholeCorpusTheSetWhateverTheScreenSaid()
    {
        var set = AffectedSet.Compute(Words("a", "b"), Unmarkable(), Run(words: [new MarkedWord("a", "no", [], null)]));
        Assert.Equal("unmarkable:newgroup/newClass/setSomething", set.WholeCorpusReason);
        Assert.Equal(2, set.Rows.Count);
    }

    [Fact]
    public void FlippingTheNoDefaultCompoundingSettingMakesTheWholeCorpusTheSetWithAnUnmarkableCode()
    {
        using var cache = pristine.NewScratch();
        var marks = AffectedMarks.Compute([new OperationEnvelope(CanonicalId.Mint("op/"), "grammar/moMorphData/setNoDefaultCompounding",
            target: CanonicalId.FromGuid(cache.LangProject.MorphologicalDataOA.Guid), after: JsonSerializer.SerializeToElement(new { value = true }))], cache, cache);

        var set = AffectedSet.Compute(Words("a", "b"), marks, Run(words: [new MarkedWord("a", "no", [], null)]));

        Assert.Equal("unmarkable:grammar/moMorphData/setNoDefaultCompounding", set.WholeCorpusReason);
        Assert.All(set.Rows, row => Assert.Equal("unmarkable:grammar/moMorphData/setNoDefaultCompounding", row.Fallback));
        Assert.Equal(2, set.Rows.Count);
    }

    [Fact]
    public void TheDigestIsTheStatedHashOfTheRowsFormsSoTheRowsOfAnOutFileCanBeRehashed()
    {
        var set = AffectedSet.Compute(Words("zi", "ka"), Marked(out _), Run(whole: "screen-unavailable"));
        var expected = "sha256:" + Convert.ToHexString(SHA256.HashData(new UTF8Encoding(false).GetBytes("ka\nzi\n"))).ToLowerInvariant();
        Assert.Equal(expected, AffectedSet.Digest(set.Rows.Select(row => row.Form)));
        Assert.Equal(expected, AffectedSet.Digest(["zi", "ka"]));
    }
}
