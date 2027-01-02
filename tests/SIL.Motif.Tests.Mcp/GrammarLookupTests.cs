using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Mcp;

/// <summary>The grammar read fetches one object by id or exact name and says where the next page starts.</summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class GrammarLookupTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly LcmCache _cache = pristine.NewScratch();

    public void Dispose() => _cache.Dispose();

    private Guid[] AddCategories(params string[] names)
    {
        var ids = new List<Guid>();
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            foreach (var name in names)
            {
                var category = _cache.ServiceLocator.GetInstance<IPartOfSpeechFactory>().Create();
                _cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(category);
                category.Name.set_String(_cache.DefaultAnalWs, name);
                category.Abbreviation.set_String(_cache.DefaultAnalWs, name[..1].ToLowerInvariant());
                ids.Add(category.Guid);
            }
        });
        return ids.ToArray();
    }

    private static string[] Names(JsonObject result, bool keepOrder = false)
    {
        var names = result["items"]!.AsArray().Select(item => item!["name"]!.GetValue<string>());
        return (keepOrder ? names : names.Order(StringComparer.Ordinal)).ToArray();
    }

    [Fact]
    public void ExactEqualsTheNameOrAbbreviationWhereAQueryOnlyContainsIt()
    {
        AddCategories("Noun", "Nounish", "Verb");

        Assert.Equal(["Noun", "Nounish"], Names(GrammarReadSupport.Read(_cache, GrammarReadKind.part_of_speech, query: "noun"))
            .Where(name => name.StartsWith("Noun", StringComparison.Ordinal)));
        Assert.Equal(["Noun"], Names(GrammarReadSupport.Read(_cache, GrammarReadKind.part_of_speech, exact: "noun")));
        Assert.Equal(["Verb"], Names(GrammarReadSupport.Read(_cache, GrammarReadKind.part_of_speech, exact: "v")));
    }

    [Fact]
    public void AnIdFetchesTheOneObjectAndAnUnknownIdFindsNone()
    {
        var ids = AddCategories("Noun", "Verb");
        var id = GrammarReadSupport.Id(_cache.ServiceLocator.GetInstance<IPartOfSpeechRepository>().GetObject(ids[1]));

        var one = GrammarReadSupport.Read(_cache, GrammarReadKind.part_of_speech, id: id);
        Assert.Equal(1, one["total"]!.GetValue<int>());
        Assert.Equal(["Verb"], Names(one));
        Assert.Equal(0, GrammarReadSupport.Read(_cache, GrammarReadKind.part_of_speech, id: "AaHnUob1K5UlJwJZtEhh_w")["total"]!.GetValue<int>());
    }

    [Fact]
    public void PagesCarryTheTotalAndANextCursorUntilTheLastPage()
    {
        AddCategories("A1", "B1", "C1");

        var first = GrammarReadSupport.Read(_cache, GrammarReadKind.part_of_speech, limit: 2);
        Assert.Equal(2, first["returned"]!.GetValue<int>());
        Assert.Equal(ResultPaging.Cursor(2), first["nextCursor"]!.GetValue<string>());
        Assert.True(first["total"]!.GetValue<int>() >= 3);
        var last = GrammarReadSupport.Read(_cache, GrammarReadKind.part_of_speech, offset: first["total"]!.GetValue<int>() - 1, limit: 2);
        Assert.Equal(1, last["returned"]!.GetValue<int>());
        Assert.False(last.ContainsKey("nextCursor"));
    }

    [Fact]
    public void PagesConcatenatedAreTheUnpagedListInOrderWithNoGapOrRepeat()
    {
        AddCategories("Noun", "Verb", "Adjective", "Adverb", "Particle");
        var expected = Names(GrammarReadSupport.Read(_cache, GrammarReadKind.part_of_speech, limit: 100), keepOrder: true);

        var paged = new List<string>();
        var offset = 0;
        while (true)
        {
            var page = GrammarReadSupport.Read(_cache, GrammarReadKind.part_of_speech, offset: offset, limit: 2);
            paged.AddRange(Names(page, keepOrder: true));
            if (page["nextCursor"] is not { } next) break;
            Assert.True(ResultPaging.TryOffset(next.GetValue<string>(), out offset));
        }

        Assert.Equal(expected, paged);
    }

    [Fact]
    public void PhonologicalRulesKeepApplicationOrderAndCarryTheirPosition()
    {
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            foreach (var name in new[] { "Zeta", "Alpha" })
            {
                var rule = _cache.ServiceLocator.GetInstance<IPhRegularRuleFactory>().Create();
                _cache.LangProject.PhonologicalDataOA.PhonRulesOS.Add(rule);
                rule.Name.set_String(_cache.DefaultAnalWs, name);
            }
        });

        var items = GrammarReadSupport.Read(_cache, GrammarReadKind.phonological_rule)["items"]!.AsArray();
        Assert.Equal(["Zeta", "Alpha"], items.Select(item => item!["name"]!.GetValue<string>()).ToArray());
        Assert.Equal([1, 2], items.Select(item => item!["position"]!.GetValue<int>()).ToArray());
    }

    [Fact]
    public void PartOfSpeechIncludesDefaultInflectionClassOnlyWhenSet()
    {
        var ids = AddCategories("ClassedPos", "PlainPos");
        var classId = Guid.Empty;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var category = _cache.ServiceLocator.GetInstance<IPartOfSpeechRepository>().GetObject(ids[0]);
            var inflectionClass = _cache.ServiceLocator.GetInstance<IMoInflClassFactory>().Create();
            category.InflectionClassesOC.Add(inflectionClass);
            inflectionClass.Name.set_String(_cache.DefaultAnalWs, "DefaultClass");
            category.DefaultInflectionClassRA = inflectionClass;
            classId = inflectionClass.Guid;
        });

        var classed = GrammarReadSupport.Read(_cache, GrammarReadKind.part_of_speech, id: GrammarReadSupport.Id(
            _cache.ServiceLocator.GetInstance<IPartOfSpeechRepository>().GetObject(ids[0])))["items"]![0]!.AsObject();
        var expectedClassId = GrammarReadSupport.Id(_cache.ServiceLocator.GetInstance<IMoInflClassRepository>().GetObject(classId));
        Assert.Equal(expectedClassId, classed["defaultInflectionClass"]!["id"]!.GetValue<string>());
        Assert.Equal("DefaultClass", classed["defaultInflectionClass"]!["name"]!.GetValue<string>());

        var plain = GrammarReadSupport.Read(_cache, GrammarReadKind.part_of_speech, id: GrammarReadSupport.Id(
            _cache.ServiceLocator.GetInstance<IPartOfSpeechRepository>().GetObject(ids[1])))["items"]![0]!.AsObject();
        Assert.False(plain.ContainsKey("defaultInflectionClass"));
    }
}
