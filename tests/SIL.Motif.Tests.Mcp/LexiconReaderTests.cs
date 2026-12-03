using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Mcp;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Mcp;

/// <summary>The lexicon read filters by morph type, affix-ness, category, headword and gloss, and counts facets.</summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class LexiconReaderTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly LcmCache _cache = pristine.NewScratch();
    private readonly Dictionary<string, Guid> _categories = new();

    public void Dispose() => _cache.Dispose();

    [Fact]
    public void DetailedReadsExposeEveryGuardableTextAlternativeWithoutExpandingConciseReads()
    {
        var entry = _cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.FirstEntryId);
        var sense = entry.SensesOS[0];
        var ws = _cache.WritingSystemFactory.GetStrFromWs(_cache.DefaultAnalWs);
        var other = _cache.WritingSystemFactory.GetStrFromWs(_cache.DefaultVernWs);
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            entry.Comment.set_String(_cache.DefaultAnalWs, "entry example");
            sense.Definition.set_String(_cache.DefaultAnalWs, "full meaning");
            sense.Definition.set_String(_cache.DefaultVernWs, "other meaning");
            sense.AnthroNote.set_String(_cache.DefaultAnalWs, "anthropology");
            sense.DiscourseNote.set_String(_cache.DefaultAnalWs, "discourse");
            sense.GeneralNote.set_String(_cache.DefaultAnalWs, "general");
            sense.GrammarNote.set_String(_cache.DefaultAnalWs, "grammar");
            sense.PhonologyNote.set_String(_cache.DefaultAnalWs, "phonology");
            sense.SemanticsNote.set_String(_cache.DefaultAnalWs, "semantics");
            sense.SocioLinguisticsNote.set_String(_cache.DefaultAnalWs, "sociolinguistics");
        });
        var detailed = LexiconReader.Read(_cache, new(), 100, 0, detailed: true)["entries"]!.AsArray()
            .Single(item => item!["id"]!.GetValue<string>() == GrammarReadSupport.Id(entry))!;
        Assert.Equal("entry example", detailed["note"]![ws]!.GetValue<string>());
        var readSense = detailed["senses"]![0]!;
        Assert.Equal("full meaning", readSense["definition"]![ws]!.GetValue<string>());
        Assert.Equal("other meaning", readSense["definition"]![other]!.GetValue<string>());
        Assert.Equal(SeededProject.FirstGloss, readSense["glossAlternatives"]![ws]!.GetValue<string>());
        foreach (var field in SIL.Motif.Runner.Composers.EditLexicalTextComposer.NoteFields.Where(field => field != "note"))
            Assert.False(string.IsNullOrEmpty(readSense["notes"]![field]![ws]!.GetValue<string>()));
        var concise = LexiconReader.Read(_cache, new(), 100, 0, detailed: false)["entries"]!.AsArray()
            .Single(item => item!["id"]!.GetValue<string>() == GrammarReadSupport.Id(entry))!;
        Assert.Null(concise["note"]);
        Assert.Null(concise["senses"]![0]!["definition"]);
    }

    [Fact]
    public void AnAffixAnalysisShowsItsRepeatCountOnlyWhenTheProjectSetsOne()
    {
        Fill();
        var services = _cache.ServiceLocator;
        ILexEntry entry = null!;
        IMoInflAffMsa msa = null!;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            entry = services.GetInstance<ILexEntryFactory>().Create();
            msa = services.GetInstance<IMoInflAffMsaFactory>().Create();
            entry.MorphoSyntaxAnalysesOC.Add(msa);
            var sense = services.GetInstance<ILexSenseFactory>().Create();
            entry.SensesOS.Add(sense);
            sense.MorphoSyntaxAnalysisRA = msa;
        });
        JsonNode? Info() => LexiconReader.Read(_cache, new(), 100, 0, detailed: true)["entries"]!.AsArray()
            .Single(item => item!["id"]!.GetValue<string>() == GrammarReadSupport.Id(entry))!["senses"]![0]!["grammaticalInfo"];

        Assert.Null(Info()!["maxApps"]);

        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () => _cache.LangProject.MorphologicalDataOA.ParserParameters =
            SIL.Motif.Runner.Operations.AffixMaxAppsParserParameters.Write(null, msa.Guid, 2));
        Assert.Equal(2, Info()!["maxApps"]!.GetValue<int>());
        Assert.Equal(GrammarReadSupport.Id(msa), Info()!["id"]!.GetValue<string>());
    }

    [Fact]
    public void AnAffixEntryWithTwoFormsInDifferentClassesShowsBothClassesInFindDetailAndTheDetailedRead()
    {
        var (entry, first, second) = SeedAffixWithTwoClassedForms();
        var id = GrammarReadSupport.Id(entry);
        string[] ClassIds(JsonNode form) => form["inflectionClasses"]!.AsArray().Select(item => item!["id"]!.GetValue<string>()).ToArray();

        var found = LexiconReader.Read(_cache, new(), 100, 0, detailed: false, withForms: true, withAllomorphs: true)["entries"]!.AsArray()
            .Single(item => item!["id"]!.GetValue<string>() == id)!["allomorphs"]!.AsArray();
        Assert.Equal([[GrammarReadSupport.Id(first)], [GrammarReadSupport.Id(second)]], found.Select(form => ClassIds(form!)));
        Assert.Equal("ClassOne", found[0]!["inflectionClasses"]![0]!["name"]!.GetValue<string>());

        var read = LexiconReader.Read(_cache, new(), 100, 0, detailed: true)["entries"]!.AsArray()
            .Single(item => item!["id"]!.GetValue<string>() == id)!;
        Assert.Equal([GrammarReadSupport.Id(first)], ClassIds(read["lexemeForm"]!));
        Assert.Equal([GrammarReadSupport.Id(second)], ClassIds(read["alternateForms"]![0]!));
    }

    [Fact]
    public void ClassRestrictedKeepsEntriesByWhetherAnAffixFormIsRestrictedAndTheEntryClassListIsLabelledAsStemClasses()
    {
        var (entry, _, _) = SeedAffixWithTwoClassedForms();
        var id = GrammarReadSupport.Id(entry);
        string[] Ids(bool restricted) => LexiconReader.Read(_cache, new LexiconFilter(ClassRestricted: restricted), 100, 0, detailed: false)["entries"]!
            .AsArray().Select(item => item!["id"]!.GetValue<string>()).ToArray();

        Assert.Equal([id], Ids(true));
        Assert.DoesNotContain(id, Ids(false));
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
            ((IMoAffixAllomorph)entry.AlternateFormsOS[0]).InflectionClassesRC.Clear());
        Assert.Contains(id, Ids(false));

        var line = LexiconReader.Read(_cache, new(), 100, 0, detailed: false, withForms: true)["entries"]!.AsArray()
            .Single(item => item!["id"]!.GetValue<string>() == id)!;
        Assert.Null(line["inflectionClasses"]);
        Assert.Empty(line["stemInflectionClasses"]!.AsArray());
    }

    private (ILexEntry Entry, IMoInflClass First, IMoInflClass Second) SeedAffixWithTwoClassedForms()
    {
        ILexEntry entry = null!;
        IMoInflClass first = null!, second = null!;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var services = _cache.ServiceLocator;
            var verb = services.GetInstance<IPartOfSpeechFactory>().Create();
            _cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(verb);
            verb.Name.set_String(_cache.DefaultAnalWs, "Verb");
            IMoInflClass Class(string name)
            {
                var cls = services.GetInstance<IMoInflClassFactory>().Create();
                verb.InflectionClassesOC.Add(cls);
                cls.Name.set_String(_cache.DefaultAnalWs, name);
                return cls;
            }
            first = Class("ClassOne");
            second = Class("ClassTwo");
            entry = services.GetInstance<ILexEntryFactory>().Create();
            var lexeme = services.GetInstance<IMoAffixAllomorphFactory>().Create();
            entry.LexemeFormOA = lexeme;
            lexeme.MorphTypeRA = services.GetInstance<IMoMorphTypeRepository>().GetObject(MoMorphTypeTags.kguidMorphSuffix);
            lexeme.Form.set_String(_cache.DefaultVernWs, "ka");
            lexeme.InflectionClassesRC.Add(first);
            var alternate = services.GetInstance<IMoAffixAllomorphFactory>().Create();
            entry.AlternateFormsOS.Add(alternate);
            alternate.MorphTypeRA = lexeme.MorphTypeRA;
            alternate.Form.set_String(_cache.DefaultVernWs, "ga");
            alternate.InflectionClassesRC.Add(second);
            var msa = services.GetInstance<IMoInflAffMsaFactory>().Create();
            entry.MorphoSyntaxAnalysesOC.Add(msa);
            msa.PartOfSpeechRA = verb;
        });
        return (entry, first, second);
    }

    private JsonObject Read(LexiconFilter filter, int limit = 25, int offset = 0, bool detailed = false)
    {
        Fill();
        return LexiconReader.Read(_cache, filter, limit, offset, detailed);
    }

    private bool _filled;

    private void Fill()
    {
        if (_filled) return;
        _filled = true;
        var services = _cache.ServiceLocator;
        var vern = _cache.DefaultVernWs;
        var anal = _cache.DefaultAnalWs;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            IPartOfSpeech Pos(string name)
            {
                var pos = services.GetInstance<IPartOfSpeechFactory>().Create();
                _cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(pos);
                pos.Name.set_String(anal, name);
                _categories[name] = pos.Guid;
                return pos;
            }
            var noun = Pos("Noun");
            var verb = Pos("Verb");
            IMoMorphType Type(Guid guid) => services.GetInstance<IMoMorphTypeRepository>().GetObject(guid);

            void Stem(string form, Guid type, IPartOfSpeech pos, string? gloss)
            {
                var entry = services.GetInstance<ILexEntryFactory>().Create();
                var lexeme = services.GetInstance<IMoStemAllomorphFactory>().Create();
                entry.LexemeFormOA = lexeme;
                lexeme.MorphTypeRA = Type(type);
                lexeme.Form.set_String(vern, form);
                var msa = services.GetInstance<IMoStemMsaFactory>().Create();
                entry.MorphoSyntaxAnalysesOC.Add(msa);
                msa.PartOfSpeechRA = pos;
                Sense(entry, msa, gloss);
            }

            void Affix(string form, Guid type, IPartOfSpeech pos, string? gloss)
            {
                var entry = services.GetInstance<ILexEntryFactory>().Create();
                var lexeme = services.GetInstance<IMoAffixAllomorphFactory>().Create();
                entry.LexemeFormOA = lexeme;
                lexeme.MorphTypeRA = Type(type);
                lexeme.Form.set_String(vern, form);
                var msa = services.GetInstance<IMoInflAffMsaFactory>().Create();
                entry.MorphoSyntaxAnalysesOC.Add(msa);
                msa.PartOfSpeechRA = pos;
                Sense(entry, msa, gloss);
            }

            void Sense(ILexEntry entry, IMoMorphSynAnalysis msa, string? gloss)
            {
                var sense = services.GetInstance<ILexSenseFactory>().Create();
                entry.SensesOS.Add(sense);
                sense.MorphoSyntaxAnalysisRA = msa;
                if (gloss is not null) sense.Gloss.set_String(anal, gloss);
            }

            Stem("balay", MoMorphTypeTags.kguidMorphStem, noun, "house");
            Stem("mása", MoMorphTypeTags.kguidMorphStem, noun, "table");
            Stem("kaon", MoMorphTypeTags.kguidMorphRoot, verb, "eat");
            Affix("mag", MoMorphTypeTags.kguidMorphPrefix, verb, "actor");
            Affix("an", MoMorphTypeTags.kguidMorphSuffix, noun, "locative");
            Affix("um", MoMorphTypeTags.kguidMorphInfix, verb, null);
        });
    }

    private static string[] Headwords(JsonObject result) => result["entries"]!.AsArray()
        .Select(entry => entry!["headword"]!.GetValue<string>().Trim('-')).Order(StringComparer.Ordinal).ToArray();

    private static Dictionary<string, int> Facet(JsonObject result, string name) => result["facets"]![name]!.AsObject()
        .ToDictionary(pair => pair.Key, pair => pair.Value!.GetValue<int>());

    [Fact]
    public void UnfilteredReadCountsEntriesByMorphTypeAndMsasByCategoryBeforeAnyEntry()
    {
        var result = Read(new LexiconFilter());

        Assert.Equal(["matched", "entriesInProject", "facets"], result.Select(pair => pair.Key).Take(3));
        Assert.Equal(8, result["matched"]!.GetValue<int>());
        Assert.Equal(8, result["entriesInProject"]!.GetValue<int>());
        Assert.Equal(new Dictionary<string, int>
            { ["stem"] = 4, ["root"] = 1, ["prefix"] = 1, ["suffix"] = 1, ["infix"] = 1 }, Facet(result, "morphTypes"));
        Assert.Equal(new Dictionary<string, int> { ["SeededNoun"] = 2, ["Noun"] = 3, ["Verb"] = 3 }, Facet(result, "categories"));
    }

    [Fact]
    public void MorphTypeAcceptsSeveralNamesIgnoringCase()
    {
        var result = Read(new LexiconFilter(MorphTypesOrNull: ["Suffix", "infix"]));

        Assert.Equal(["an", "um"], Headwords(result));
        Assert.Equal(new Dictionary<string, int> { ["suffix"] = 1, ["infix"] = 1 }, Facet(result, "morphTypes"));
    }

    [Fact]
    public void AffixSelectsAnyAffixMorphTypeAndFalseSelectsTheRest()
    {
        Assert.Equal(["an", "mag", "um"], Headwords(Read(new LexiconFilter(Affix: true))));
        Assert.Equal(5, Read(new LexiconFilter(Affix: false))["matched"]!.GetValue<int>());
    }

    [Fact]
    public void CategoryMatchesExactNameOrIdOfAnyMsa()
    {
        Assert.Equal(["an", "balay", "mása".Normalize(System.Text.NormalizationForm.FormD)],
            Headwords(Read(new LexiconFilter(Category: "noun"))));
        var byId = Read(new LexiconFilter(Category: CanonicalIdOf("Verb")));
        Assert.Equal(["kaon", "mag", "um"], Headwords(byId));
        Assert.Equal(0, Read(new LexiconFilter(Category: "Nou"))["matched"]!.GetValue<int>());
    }

    [Fact]
    public void HeadwordMatchesByPrefixOrSubstringAndIgnoresNormalizationForm()
    {
        Assert.Equal(["balay"], Headwords(Read(new LexiconFilter(Headword: "ba"))));
        Assert.Equal(["balay"], Headwords(Read(new LexiconFilter(HeadwordContains: "ala"))));
        Assert.Single(Headwords(Read(new LexiconFilter(Headword: "má"))));
        Assert.Single(Headwords(Read(new LexiconFilter(HeadwordContains: "ás"))));
        Assert.Empty(Headwords(Read(new LexiconFilter(Headword: "ala"))));
    }

    [Fact]
    public void HasGlossSplitsEntriesWithAndWithoutAGloss()
    {
        Assert.Equal(["um"], Headwords(Read(new LexiconFilter(HasGloss: false))));
        Assert.Equal(7, Read(new LexiconFilter(HasGloss: true))["matched"]!.GetValue<int>());
    }

    [Fact]
    public void FiltersCombineAndFacetsDescribeOnlyTheFilteredSet()
    {
        var result = Read(new LexiconFilter(Affix: true, Category: "Verb"));

        Assert.Equal(["mag", "um"], Headwords(result));
        Assert.Equal(2, result["matched"]!.GetValue<int>());
        Assert.Equal(8, result["entriesInProject"]!.GetValue<int>());
        Assert.Equal(new Dictionary<string, int> { ["prefix"] = 1, ["infix"] = 1 }, Facet(result, "morphTypes"));
        Assert.Equal(new Dictionary<string, int> { ["Verb"] = 2 }, Facet(result, "categories"));
    }

    [Fact]
    public void ConciseEntriesAreOneSmallLineObjectAndDetailedKeepsTheFullEntry()
    {
        var page = Read(new LexiconFilter(Headword: "balay"));
        var concise = page["entries"]![0]!.AsObject();
        Assert.Equal("en", page["glossWs"]!.GetValue<string>());
        var detailed = Read(new LexiconFilter(Headword: "balay"), detailed: true)["entries"]![0]!.AsObject();

        Assert.Equal(["id", "headword", "morphType", "categories", "senses"],
            concise.Select(pair => pair.Key));
        Assert.Equal("house", concise["senses"]![0]!["gloss"]!.GetValue<string>());
        Assert.NotNull(concise["senses"]![0]!["id"]);
        Assert.Null(concise["senses"]![0]!["glossWs"]);
        Assert.Equal("Noun", concise["categories"]![0]!.GetValue<string>());
        Assert.True(concise.ToJsonString().Length < 400, concise.ToJsonString());
        Assert.NotNull(detailed["senses"]);
        Assert.NotNull(detailed["lexemeForm"]);
        Assert.NotNull(detailed["alternateForms"]);
    }

    [Fact]
    public void ConciseAndDetailedPagesPreservePerSenseIdsGlossesAndWritingSystems()
    {
        Fill();
        var services = _cache.ServiceLocator;
        services.WritingSystemManager.GetOrSet("es", out var secondAnalysisWs);
        var entry = services.GetInstance<ILexEntryRepository>().AllInstances()
            .Single(candidate => candidate.HeadWord?.Text == "balay");
        var firstSense = entry.SensesOS.Single();
        ILexSense secondSense = null!;

        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            services.WritingSystems.AnalysisWritingSystems.Add(secondAnalysisWs);
            services.WritingSystems.CurrentAnalysisWritingSystems.Add(secondAnalysisWs);
            firstSense.Gloss.set_String(_cache.DefaultAnalWs, "house");
            secondSense = services.GetInstance<ILexSenseFactory>().Create();
            entry.SensesOS.Add(secondSense);
            secondSense.MorphoSyntaxAnalysisRA = firstSense.MorphoSyntaxAnalysisRA;
            secondSense.Gloss.set_String(secondAnalysisWs.Handle, "casa");
        });

        var expectedIds = new[] { GrammarReadSupport.Id(firstSense), GrammarReadSupport.Id(secondSense) };
        var concisePage = Read(new LexiconFilter(Headword: "balay"), limit: 1);
        var concise = concisePage["entries"]![0]!["senses"]!.AsArray();

        Assert.False(concisePage.ContainsKey("glossWs"));
        Assert.Equal(expectedIds, concise.Select(sense => sense!["id"]!.GetValue<string>()));
        Assert.Equal(["house", "casa"], concise.Select(sense => sense!["gloss"]!.GetValue<string>()));
        Assert.Equal(["en", "es"], concise.Select(sense => sense!["glossWs"]!.GetValue<string>()));

        var detailedPage = Read(new LexiconFilter(Headword: "balay"), limit: 1, detailed: true);
        Assert.False(detailedPage.ContainsKey("glossWs"));
        var detailed = detailedPage["entries"]![0]!["senses"]!.AsArray();
        Assert.Equal(expectedIds, detailed.Select(sense => sense!["id"]!.GetValue<string>()));
        Assert.Equal(["house", "casa"], detailed.Select(sense => sense!["gloss"]!.GetValue<string>()));
        Assert.Equal(["en", "es"], detailed.Select(sense => sense!["glossWs"]!.GetValue<string>()));
    }

    [Fact]
    public void ConciseLineKeepsAtMostFiveSensesAndCountsTheRest()
    {
        Fill();
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var entry = _cache.ServiceLocator.GetInstance<ILexEntryRepository>().AllInstances()
                .Single(candidate => candidate.HeadWord?.Text == "balay");
            for (var i = 0; i < 6; i++)
            {
                var sense = _cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create();
                entry.SensesOS.Add(sense);
                sense.Gloss.set_String(_cache.DefaultAnalWs, "extra" + i);
            }
        });

        var line = Read(new LexiconFilter(Headword: "balay"))["entries"]![0]!.AsObject();

        Assert.Equal(5, line["senses"]!.AsArray().Count);
        Assert.Equal(2, line["moreSenses"]!.GetValue<int>());
    }

    [Fact]
    public void PagingSaysShowingXOfNAndSkipsWhatItWasToldTo()
    {
        var result = Read(new LexiconFilter(), limit: 3, offset: 6);

        Assert.Equal(2, result["returned"]!.GetValue<int>());
        Assert.Contains("showing 2 of 8", result["showing"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AnOffsetPastTheEndIsAnEmptyPageThatStillCountsAndANegativeOneStartsAtZero()
    {
        var past = Read(new LexiconFilter(), offset: 100);

        Assert.Equal(8, past["matched"]!.GetValue<int>());
        Assert.Equal(0, past["returned"]!.GetValue<int>());
        Assert.Empty(past["entries"]!.AsArray());
        Assert.Contains("Showing 0 of 8 entries from offset 100", past["showing"]!.GetValue<string>());
        var negative = Read(new LexiconFilter(), limit: 2, offset: -5);
        Assert.Equal(0, negative["offset"]!.GetValue<int>());
        Assert.Equal(2, negative["returned"]!.GetValue<int>());
    }

    [Fact]
    public void ExactEqualsTheHeadwordOrAFormNotJustContainsItAndABareFormFindsTheMarkedAffix()
    {
        Assert.Equal(["an"], Headwords(Read(new LexiconFilter(Exact: "AN"))));
        Assert.Equal(["mag"], Headwords(Read(new LexiconFilter(Exact: "mag-"))));
        Assert.Equal(["mag"], Headwords(Read(new LexiconFilter(Exact: "mag"))));
        Assert.Empty(Headwords(Read(new LexiconFilter(Exact: "ma"))));
        Assert.Empty(Headwords(Read(new LexiconFilter(Exact: "-mag"))));
        Assert.Equal(["kaon"], Headwords(Read(new LexiconFilter(Exact: "kaon", MorphTypesOrNull: ["root"]))));
        Assert.Empty(Headwords(Read(new LexiconFilter(Exact: "kaon", MorphTypesOrNull: ["prefix"]))));
    }

    [Fact]
    public void ANextCursorNamesTheNextPageUntilTheLastOneWhichOmitsIt()
    {
        Assert.Equal(SIL.Motif.Contract.Responses.ResultPaging.Cursor(3), Read(new LexiconFilter(), limit: 3)["nextCursor"]!.GetValue<string>());
        Assert.Equal(SIL.Motif.Contract.Responses.ResultPaging.Cursor(6), Read(new LexiconFilter(), limit: 3, offset: 3)["nextCursor"]!.GetValue<string>());
        Assert.False(Read(new LexiconFilter(), limit: 3, offset: 6).ContainsKey("nextCursor"));
        Assert.False(Read(new LexiconFilter(), offset: 100).ContainsKey("nextCursor"));
    }

    [Fact]
    public void FormRegexAndSuffixMatchAnyFormAndInflectionClassMatchesThroughItsParent()
    {
        Fill();
        Assert.Equal(["balay", "kaon"], Headwords(Read(new LexiconFilter(FormRegex: "^(ba|ka)[a-z]+$"))));
        Assert.Equal(["mása"], Headwords(Read(new LexiconFilter(FormRegex: "^m\\u00e1sa$"))));
        Assert.Equal(["mása"], Headwords(Read(new LexiconFilter(FormRegex: "^ma\u0301sa$"))));
        Assert.Equal(["an", "kaon"], Headwords(Read(new LexiconFilter(Suffix: "N"))));
        var services = _cache.ServiceLocator;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var pos = services.GetInstance<IPartOfSpeechRepository>().GetObject(_categories["Noun"]);
            var parent = services.GetInstance<IMoInflClassFactory>().Create();
            pos.InflectionClassesOC.Add(parent);
            parent.Name.set_String(_cache.DefaultAnalWs, "Class A");
            var child = services.GetInstance<IMoInflClassFactory>().Create();
            parent.SubclassesOC.Add(child);
            child.Name.set_String(_cache.DefaultAnalWs, "Class A1");
            foreach (var entry in services.GetInstance<ILexEntryRepository>().AllInstances()
                         .Where(entry => entry.HeadWord.Text == "balay"))
                ((IMoStemMsa)entry.MorphoSyntaxAnalysesOC.Single()).InflectionClassRA = child;
        });
        Assert.Equal(["balay"], Headwords(Read(new LexiconFilter(InflectionClass: "class a"))));
        Assert.Equal(["balay"], Headwords(Read(new LexiconFilter(InflectionClass: "Class A1"))));
        Assert.Empty(Headwords(Read(new LexiconFilter(InflectionClass: "Class B"))));
        var page = SIL.Motif.Commands.Queries.LexiconFindCommand.ReadPage(_cache, new LexiconFilter(Exact: "balay"), 10, 0,
            detailed: false, withForms: true, SIL.Motif.Contract.Requests.LexiconIdFormat.Guid).Value!;
        var line = page["entries"]!.AsArray().Single()!;
        Assert.True(Guid.TryParse(line["id"]!.GetValue<string>(), out _));
        Assert.Equal("Class A1", line["stemInflectionClasses"]![0]!["name"]!.GetValue<string>());
    }

    [Fact]
    public void APatternThatBacktracksPastTheTimeoutIsRefusedNotHung()
    {
        Fill();
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var entry = _cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
            var lexeme = _cache.ServiceLocator.GetInstance<IMoStemAllomorphFactory>().Create();
            entry.LexemeFormOA = lexeme;
            lexeme.Form.set_String(_cache.DefaultVernWs, new string('a', 40) + "b");
        });
        var outcome = SIL.Motif.Commands.Queries.LexiconFindCommand.ReadPage(_cache,
            new LexiconFilter(FormRegex: "^(a+)+$"), 10, 0, detailed: false);
        Assert.False(outcome.Succeeded);
        Assert.Equal("lexicon-find.invalid-request", outcome.Refusal!.Code);
        Assert.Contains("seconds", outcome.Refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void EnvironmentStemNameAndUsedByFilterAndDetailListsAllomorphsAndTemplates()
    {
        Fill();
        var services = _cache.ServiceLocator;
        var anal = _cache.DefaultAnalWs;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var noun = services.GetInstance<IPartOfSpeechRepository>().GetObject(_categories["Noun"]);
            var stemName = services.GetInstance<IMoStemNameFactory>().Create();
            noun.StemNamesOC.Add(stemName);
            stemName.Name.set_String(anal, "plural stem");
            var environment = services.GetInstance<IPhEnvironmentFactory>().Create();
            _cache.LangProject.PhonologicalDataOA.EnvironmentsOS.Add(environment);
            environment.StringRepresentation = TsStringUtils.MakeString("/ _ a", _cache.DefaultVernWs);
            var slot = services.GetInstance<IMoInflAffixSlotFactory>().Create();
            noun.AffixSlotsOC.Add(slot);
            slot.Name.set_String(anal, "Case");
            var template = services.GetInstance<IMoInflAffixTemplateFactory>().Create();
            noun.AffixTemplatesOS.Add(template);
            template.Name.set_String(anal, "Noun template");
            template.SuffixSlotsRS.Add(slot);
            foreach (var entry in services.GetInstance<ILexEntryRepository>().AllInstances())
            {
                if (entry.HeadWord.Text == "balay")
                {
                    var alternate = services.GetInstance<IMoStemAllomorphFactory>().Create();
                    entry.AlternateFormsOS.Add(alternate);
                    alternate.Form.set_String(_cache.DefaultVernWs, "balaw");
                    alternate.StemNameRA = stemName;
                    alternate.PhoneEnvRC.Add(environment);
                }
                if (entry.HeadWord.Text.Trim('-') == "an") ((IMoInflAffMsa)entry.MorphoSyntaxAnalysesOC.Single()).SlotsRC.Add(slot);
            }
        });
        Assert.Equal(["balay"], Headwords(Read(new LexiconFilter(Environment: "_ A"))));
        Assert.Equal(["balay"], Headwords(Read(new LexiconFilter(StemName: "Plural Stem"))));
        Assert.Empty(Headwords(Read(new LexiconFilter(StemName: "other"))));
        Assert.Equal(["an"], Headwords(Read(new LexiconFilter(UsedBy: "noun template"))));
        Assert.Equal(["an"], Headwords(Read(new LexiconFilter(UsedBy: "Case"))));
        Assert.Empty(Headwords(Read(new LexiconFilter(UsedBy: "Tense"))));

        var page = LexiconReader.Read(_cache, new LexiconFilter(Exact: "balay"), 10, 0, detailed: false, withForms: true, withAllomorphs: true);
        var alternateLine = page["entries"]![0]!["allomorphs"]!.AsArray()[1]!;
        Assert.Equal("plural stem", alternateLine["stemName"]!.GetValue<string>());
        Assert.Equal("/ _ a", alternateLine["environments"]![0]!.GetValue<string>());
        Assert.Equal("balaw", alternateLine["forms"]![_cache.WritingSystemFactory.GetStrFromWs(_cache.DefaultVernWs)]!.GetValue<string>());
        var affix = LexiconReader.Read(_cache, new LexiconFilter(UsedBy: "Case"), 10, 0, detailed: false, withForms: true, withAllomorphs: true)["entries"]![0]!["usedBy"]!;
        Assert.Equal("Case", affix["slots"]![0]!["name"]!.GetValue<string>());
        Assert.Equal("Noun template", affix["templates"]![0]!["name"]!.GetValue<string>());
    }

    private (IMoInflAffixSlot Prefix, IMoInflAffixSlot Middle, IMoInflAffixTemplate Template) FillSlots(string prefixName = "Pre", string middleName = "Mid")
    {
        Fill();
        var services = _cache.ServiceLocator;
        var anal = _cache.DefaultAnalWs;
        IMoInflAffixSlot prefix = null!, middle = null!;
        IMoInflAffixTemplate template = null!;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var noun = services.GetInstance<IPartOfSpeechRepository>().GetObject(_categories["Noun"]);
            var verb = services.GetInstance<IPartOfSpeechRepository>().GetObject(_categories["Verb"]);
            prefix = services.GetInstance<IMoInflAffixSlotFactory>().Create();
            noun.AffixSlotsOC.Add(prefix);
            prefix.Name.set_String(anal, prefixName);
            middle = services.GetInstance<IMoInflAffixSlotFactory>().Create();
            verb.AffixSlotsOC.Add(middle);
            middle.Name.set_String(anal, middleName);
            template = services.GetInstance<IMoInflAffixTemplateFactory>().Create();
            noun.AffixTemplatesOS.Add(template);
            template.Name.set_String(anal, "Tpl");
            template.PrefixSlotsRS.Add(prefix);
            template.SlotsRS.Add(middle);
            foreach (var entry in services.GetInstance<ILexEntryRepository>().AllInstances())
            {
                var head = entry.HeadWord.Text.Trim('-');
                if (head == "mag") ((IMoInflAffMsa)entry.MorphoSyntaxAnalysesOC.Single()).SlotsRC.Add(prefix);
                if (head == "um") ((IMoInflAffMsa)entry.MorphoSyntaxAnalysesOC.Single()).SlotsRC.Add(middle);
                if (head == "balay") entry.MorphoSyntaxAnalysesOC.Add(services.GetInstance<IMoDerivAffMsaFactory>().Create());
            }
        });
        return (prefix, middle, template);
    }

    [Fact]
    public void UsedByReachesPrefixAndSlotsRsTemplatesAndIgnoresDerivationalAnalyses()
    {
        FillSlots();
        Assert.Equal(["mag", "um"], Headwords(Read(new LexiconFilter(UsedBy: "tpl"))));
        Assert.Equal(["mag"], Headwords(Read(new LexiconFilter(UsedBy: "Pre"))));
        Assert.Equal(["um"], Headwords(Read(new LexiconFilter(UsedBy: "Mid"))));
        var all = LexiconReader.Read(_cache, new LexiconFilter(Exact: "um"), 10, 0, detailed: false, withForms: true, withAllomorphs: true);
        Assert.Equal("Tpl", all["entries"]![0]!["usedBy"]!["templates"]![0]!["name"]!.GetValue<string>());
        var derived = LexiconReader.Read(_cache, new LexiconFilter(Exact: "balay"), 10, 0, detailed: false, withForms: true, withAllomorphs: true);
        Assert.Empty(derived["entries"]![0]!["usedBy"]!["slots"]!.AsArray());
        Assert.Empty(derived["entries"]![0]!["usedBy"]!["templates"]!.AsArray());
    }

    [Fact]
    public void UsedByMatchesACanonicalIdOrAGuidAndGuidFormatOutputRoundTrips()
    {
        var (prefix, _, template) = FillSlots();
        Assert.Equal(["mag"], Headwords(Read(new LexiconFilter(UsedBy: GrammarReadSupport.Id(prefix)))));
        Assert.Equal(["mag"], Headwords(Read(new LexiconFilter(UsedBy: prefix.Guid.ToString("D")))));
        Assert.Equal(["mag", "um"], Headwords(Read(new LexiconFilter(UsedBy: template.Guid.ToString("D")))));
        var outcome = LexiconFindCommand.ReadPage(_cache, new LexiconFilter(UsedBy: "Pre"), 10, 0, detailed: false, withForms: true,
            LexiconIdFormat.Guid, withAllomorphs: true);
        var slotId = outcome.Value!["entries"]![0]!["usedBy"]!["slots"]![0]!["id"]!.GetValue<string>();
        Assert.Equal(prefix.Guid.ToString("D"), slotId);
        Assert.Equal(["mag"], Headwords(Read(new LexiconFilter(UsedBy: slotId))));
    }

    [Fact]
    public void UsedByWithANameSharedByMoreThanOneSlotIsRefusedListingTheIdsAndAnIdStillWorks()
    {
        var (prefix, middle, _) = FillSlots(prefixName: "Case", middleName: "Case");
        var outcome = LexiconFindCommand.ReadPage(_cache, new LexiconFilter(UsedBy: "case"), 10, 0, detailed: false);
        Assert.False(outcome.Succeeded);
        Assert.Equal("lexicon.used-by-ambiguous", outcome.Refusal!.Code);
        Assert.Contains(GrammarReadSupport.Id(prefix), outcome.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains(GrammarReadSupport.Id(middle), outcome.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains("slot", outcome.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains("'Tpl'", outcome.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains("Pass the id", outcome.Refusal.Message, StringComparison.Ordinal);
        Assert.True(LexiconFindCommand.ReadPage(_cache, new LexiconFilter(UsedBy: GrammarReadSupport.Id(prefix)), 10, 0, detailed: false).Succeeded);
    }

    [Fact]
    public void AMalformedPatternIsRefusedBeforeAnyReadHappens()
    {
        Assert.NotNull(LexiconFilter.RegexProblem("("));
        Assert.Null(LexiconFilter.RegexProblem("^a+$"));
    }

    private string CanonicalIdOf(string name)
    {
        Fill();
        return GrammarReadSupport.Id(
            _cache.ServiceLocator.GetInstance<IPartOfSpeechRepository>().GetObject(_categories[name]));
    }
}
