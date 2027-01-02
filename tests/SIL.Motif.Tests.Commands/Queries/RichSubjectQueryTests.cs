using SIL.Motif.Host.LcmUtils;
using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Projection.Grammar;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands.Queries;

/// <summary>The subjects over a project with slots, classes, a derivation, a variant and alternate forms.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class RichSubjectQueryTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly string _file = pristine.CopyProjectFile();
    private RichGrammar? _rich;

    public void Dispose() { }

    private RichGrammar Rich => _rich ??= RichGrammarFixture.Add(_file);

    private JsonObject Read(string subject, string? where = null, string? select = null, string? group = null, bool foldCase = false)
    {
        _ = Rich;
        var outcome = SubjectQueryCommand.Run(new SubjectQueryRequest(null, subject, "file:" + _file, where, select, group, Limit: 200, FoldCase: foldCase), TestActors.Person);
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        return outcome.Value!;
    }

    private static string Id(Guid guid) => CanonicalId.FromGuid(guid).Value;

    private static string[] Ids(JsonObject answer) => [.. answer["rows"]!.AsArray().Select(row => row!["id"]!.GetValue<string>())];

    [Fact]
    public void ExactIsAHeadwordIsAndABareFormFindsItsMarkedAffix()
    {
        var bare = Read("entries", "headword is motifsa");
        Assert.Equal([Id(Rich.SuffixEntry)], Ids(bare));
        Assert.Equal([Id(Rich.SuffixEntry)], Ids(Read("entries", "headword is -motifsa")));
        Assert.Empty(Ids(Read("entries", "headword is --motifsa")));
        Assert.Empty(Ids(Read("entries", "headword is MOTIFSA")));
        Assert.Equal([Id(Rich.SuffixEntry)], Ids(Read("entries", "headword is MOTIFSA", foldCase: true)));
    }

    private static string[] Warnings(JsonObject answer) =>
        answer["warnings"] is JsonArray warnings ? [.. warnings.Select(warning => warning!.GetValue<string>())] : [];

    [Fact]
    public void AClassThatNamesNothingWarnsWithASuggestionAndAValidOneWithNoRowsDoesNot()
    {
        var wrong = Read("entries", "class is \"SeededClas/2\"");
        Assert.Empty(Ids(wrong));
        var warning = Assert.Single(Warnings(wrong));
        Assert.Contains("no class named 'SeededClas/2'", warning, StringComparison.Ordinal);
        Assert.Contains("did you mean 'SeededClass'", warning, StringComparison.Ordinal);
        Assert.Empty(Warnings(Read("entries", "class is \"SeededClass\" and morph-type is prefix")));
        Assert.Empty(Warnings(Read("entries", "class ~ \"Seeded\"")));
        Assert.Single(Warnings(Read("entries", "class ~ \"G1/2\"")));
    }

    [Theory]
    [InlineData("environment")]
    [InlineData("phonological_rule")]
    [InlineData("inflection_class")]
    public void AnObjectsClassThatIsAGrammarObjectKindDoesNotWarnWhateverItMatches(string kind)
    {
        _ = Rich;
        Assert.Empty(Warnings(Read("objects", "class = \"" + kind + "\" and uses = 0")));
        Assert.Empty(Warnings(Read("objects", "class in " + kind + ",natural_class")));
        Assert.Empty(Warnings(Read("objects", "class ~ \"" + kind[..4] + "\"")));
    }

    [Fact]
    public void AnObjectsClassThatNamesNoKindWarnsAndListsTheValidKinds()
    {
        var wrong = Read("objects", "class = \"enviroment\"");
        Assert.Empty(Ids(wrong));
        var warning = Assert.Single(Warnings(wrong));
        Assert.Contains("no class named 'enviroment'", warning, StringComparison.Ordinal);
        Assert.Contains("did you mean 'environment'", warning, StringComparison.Ordinal);
        Assert.Contains("The kinds are: phoneme, natural_class, environment,", warning, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("environment")]
    [InlineData("part_of_speech")]
    public void AUsesTargetKindThatIsAGrammarObjectKindDoesNotWarnWhateverItMatches(string kind)
    {
        Assert.Empty(Warnings(Read("uses", "target-kind is \"" + kind + "\"")));
        Assert.Empty(Warnings(Read("uses", "target-kind in " + kind + ",natural_class")));
        Assert.Empty(Warnings(Read("uses", "target-kind ~ \"" + kind[..4] + "\"")));
    }

    [Fact]
    public void AUsesTargetKindThatNamesNoKindWarnsWithASuggestionAndTheValidKinds()
    {
        var wrong = Read("uses", "target-kind is \"enviroment\"");
        Assert.Empty(wrong["rows"]!.AsArray());
        var warning = Assert.Single(Warnings(wrong));
        Assert.Contains("no target-kind named 'enviroment'", warning, StringComparison.Ordinal);
        Assert.Contains("did you mean 'environment'", warning, StringComparison.Ordinal);
        Assert.Contains("The kinds are: phoneme, natural_class, environment,", warning, StringComparison.Ordinal);
        Assert.Single(Warnings(Read("uses", "target-kind ~ \"zzz\"")));
        Assert.Single(Warnings(Read("uses", "target-kind in environment,zzz")));
    }

    [Fact]
    public void ManyUnknownValuesAreCappedAndTheRestCounted()
    {
        var warnings = Warnings(Read("entries", "class in " + string.Join(",", Enumerable.Range(1, 13).Select(n => "zz" + n))));
        Assert.Equal(11, warnings.Length);
        Assert.Equal("... and 3 more unknown values", warnings[^1]);
    }

    [Fact]
    public void ADashMarkedHeadwordThatNamesNoEntryExplainsTheMarkers()
    {
        var wrong = Read("entries", "headword is \"motifsa-\"");
        Assert.Empty(Ids(wrong));
        var warning = Assert.Single(Warnings(wrong));
        Assert.Contains("no entry has headword 'motifsa-'", warning, StringComparison.Ordinal);
        Assert.Contains("did you mean '-motifsa'", warning, StringComparison.Ordinal);
        Assert.Contains("markers", warning, StringComparison.Ordinal);
        Assert.Empty(Warnings(Read("entries", "headword is \"-motifsa\"")));
        Assert.Empty(Warnings(Read("entries", "headword is motifsa")));
    }

    [Fact]
    public void FormIsFindsAnAlternateFormThatHeadwordIsDoesNot()
    {
        Assert.Empty(Ids(Read("entries", "headword is " + RichGrammarFixture.AlternateSuffixForm)));
        Assert.Equal([Id(Rich.SuffixEntry)], Ids(Read("entries", "form is " + RichGrammarFixture.AlternateSuffixForm)));
    }

    [Theory]
    [InlineData("motifsa", false)]
    [InlineData("-motifsa", false)]
    [InlineData("motifa", false)]
    [InlineData("MOTIFSTEM", true)]
    [InlineData("motifstemx", false)]
    public void ExactMatchesWhatTheOldLexiconFindExactMatchedByHeadword(string exact, bool foldCase)
    {
        var expected = Read("entries", select: "id,headword")["rows"]!.AsArray().Where(row => FormMatch.Same(exact, row!["headword"]!.GetValue<string>()))
            .Select(row => row!["id"]!.GetValue<string>()).Order().ToArray();
        var actual = Ids(Read("entries", "headword is " + exact, foldCase: foldCase)).Order().ToArray();
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void SearchFoldsCaseAndDiacriticsOverHeadwordGlossesAndAlternateForms()
    {
        Assert.Contains(Id(Rich.StemEntry), Ids(Read("entries", "search ~ \"STEM\"")));
        Assert.Contains(Id(Rich.StemEntry), Ids(Read("entries", "search ~ \"stem\"")));
        Assert.Contains(Id(Rich.StemEntry), Ids(Read("entries", "search ~ \"seeded stem\"")));
        Assert.Contains(Id(Rich.SuffixEntry), Ids(Read("entries", "search ~ \"motifta\"")));
        Assert.DoesNotContain(Id(Rich.SuffixEntry), Ids(Read("entries", "search ~ \"zzzz\"")));
        Assert.Contains(Read("senses", "search ~ \"seeded stem\"")["rows"]!.AsArray(), row => row!["entry"]!.GetValue<string>() == Id(Rich.StemEntry));
    }

    [Fact]
    public void AnIdFilterTakesAGuidOrACanonicalId()
    {
        Assert.Equal([Id(Rich.StemEntry)], Ids(Read("entries", "id is " + Rich.StemEntry)));
        Assert.Equal([Id(Rich.StemEntry)], Ids(Read("entries", "id is " + Id(Rich.StemEntry))));
        Assert.Equal([Id(Rich.StemEntry)], Ids(Read("entries", "id in " + Rich.StemEntry)));
    }

    [Fact]
    public void GuidIsAddedToNestedItemsToo()
    {
        var row = Read("entries", "id is " + Rich.SuffixEntry, "id,+senses,+forms,+msas,+guid")["rows"]![0]!.AsObject();
        Assert.Equal(Rich.SuffixEntry.ToString(), row["guid"]!.GetValue<string>());
        foreach (var name in new[] { "senses", "forms", "msas" })
            Assert.All(row[name]!.AsArray(), item => Assert.True(Guid.TryParse(item!["guid"]!.GetValue<string>(), out _)));
        var without = Read("entries", "id is " + Rich.SuffixEntry, "id,+senses")["rows"]![0]!["senses"]![0]!.AsObject();
        Assert.False(without.ContainsKey("guid"));
    }

    [Fact]
    public void FormsCarryEnvironmentsClassesStemNamesAndVariantKind()
    {
        var suffix = Read("entries", "id is " + Rich.SuffixEntry, "id,+forms,+msas")["rows"]![0]!.AsObject();
        var lexeme = suffix["forms"]![0]!.AsObject();
        Assert.Equal("lexeme", lexeme["kind"]!.GetValue<string>());
        Assert.Equal(RichGrammarFixture.EnvironmentText, lexeme["environments"]![0]!["name"]!.GetValue<string>());
        Assert.Equal("SeededClass", lexeme["classes"]![0]!["name"]!.GetValue<string>());
        Assert.Equal("alternate", suffix["forms"]![1]!["kind"]!.GetValue<string>());
        var inflectional = suffix["msas"]![0]!.AsObject();
        Assert.Equal("inflectional", inflectional["kind"]!.GetValue<string>());
        Assert.Equal("SeededSlot", inflectional["slots"]![0]!["name"]!.GetValue<string>());
        var stem = Read("entries", "id is " + Rich.StemEntry, "id,+forms")["rows"]![0]!["forms"]!.AsArray();
        Assert.Equal("SeededStemName", stem[1]!["stemName"]!.GetValue<string>());
        Assert.Equal("variant", Read("entries", "id is " + Rich.VariantEntry, "id,+forms")["rows"]![0]!["forms"]![0]!["kind"]!.GetValue<string>());
    }

    [Fact]
    public void ADerivationNamesItsSourceAndTarget()
    {
        var msa = Read("msas", "id is " + Rich.DerivationMsa, "id,kind,category,class,to-category,to-class")["rows"]![0]!.AsObject();
        Assert.Equal("derivational", msa["kind"]!.GetValue<string>());
        Assert.Equal("SeededNoun", msa["category"]!.GetValue<string>());
        Assert.Equal("SeededClass", msa["class"]!.GetValue<string>());
        Assert.Equal("SeededVerb", msa["toCategory"]!.GetValue<string>());
        var categories = Read("entries", "id is " + Rich.DerivationEntry, "id,category")["rows"]![0]!["category"]!.GetValue<string>();
        Assert.Contains("SeededVerb", categories);
    }

    [Fact]
    public void AnAnalysisNamesItsFeatureStructuresByCanonicalId()
    {
        _ = Rich;
        var (stemFeatures, derivationTo) = RichGrammarFixture.AddFeatureStructures(_file, Rich);
        var stem = Read("msas", "entry is " + Id(Rich.StemEntry), "id,features-id,to-features-id")["rows"]![0]!.AsObject();
        Assert.Equal(Id(stemFeatures), stem["featuresId"]!.GetValue<string>());
        Assert.Null(stem["toFeaturesId"]);
        var derivation = Read("msas", "id is " + Rich.DerivationMsa, "id,features-id,to-features-id,to-features")["rows"]![0]!.AsObject();
        Assert.Equal(Id(derivationTo), derivation["toFeaturesId"]!.GetValue<string>());
        Assert.Null(derivation["featuresId"]);
        var inflectional = Read("msas", "entry is " + Id(Rich.SuffixEntry), "id,features-id")["rows"]![0]!.AsObject();
        Assert.Null(inflectional["featuresId"]);
    }

    [Fact]
    public void PartOfSpeechExposesDefaultInflectionClassAndDetail()
    {
        _ = Rich;
        var loader = new FwDataProjectLoader();
        using (var lease = ProjectApplyLease.TryAcquire(_file)!)
        using (var cache = loader.LoadCacheForWrite(_file, lease))
        {
            var services = cache.ServiceLocator;
            var anal = cache.DefaultAnalWs;
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var noun = services.GetInstance<IPartOfSpeechRepository>().AllInstances()
                    .Single(pos => pos.Name.get_String(anal).Text == "SeededNoun");
                noun.DefaultInflectionClassRA = services.GetInstance<IMoInflClassRepository>().GetObject(Rich.InflectionClass);
            });
            loader.Save(cache);
        }

        var rows = Read("objects", "class is part_of_speech", "id,label,default-inflection-class,+detail")["rows"]!.AsArray()
            .Select(item => item!.AsObject()).ToArray();
        var nounRow = rows.Single(row => row["label"]?.GetValue<string>() == "SeededNoun");
        Assert.Equal("SeededClass", nounRow["defaultInflectionClass"]!.GetValue<string>());
        var nounDetailDefault = nounRow["detail"]!["defaultInflectionClass"]!.AsObject();
        Assert.Equal(Id(Rich.InflectionClass), nounDetailDefault["id"]!.GetValue<string>());
        Assert.Equal("SeededClass", nounDetailDefault["name"]!.GetValue<string>());

        var verbRow = rows.Single(row => row["label"]?.GetValue<string>() == "SeededVerb");
        Assert.Null(verbRow["defaultInflectionClass"]);
        Assert.False(verbRow["detail"]!.AsObject().ContainsKey("defaultInflectionClass"));

        var classRow = Read("objects", "id is " + Id(Rich.InflectionClass), "id,default-inflection-class")["rows"]!.AsArray()
            .Single()!.AsObject();
        Assert.Null(classRow["defaultInflectionClass"]);

        var matched = Read("objects", "class is part_of_speech and default-inflection-class is SeededClass", "id,label");
        Assert.Equal(["SeededNoun"], matched["rows"]!.AsArray().Select(row => row!["label"]!.GetValue<string>()));
    }

    [Fact]
    public void DerivationalAndStepAnalysesExposeClassesExceptionsFeaturesAndAffixProcessClasses()
    {
        _ = Rich;
        Guid fromFeat = default, toFeat = default, stepEntryId = default, stepMsaId = default, stepFeat = default;
        Guid procEntryId = default, verbClassId = default, alphaClassId = default, fromExId = default, toExId = default;
        var loader = new FwDataProjectLoader();
        using (var lease = ProjectApplyLease.TryAcquire(_file)!)
        using (var cache = loader.LoadCacheForWrite(_file, lease))
        {
            var services = cache.ServiceLocator;
            var anal = cache.DefaultAnalWs;
            var vern = cache.DefaultVernWs;
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var ms = cache.LangProject.MsFeatureSystemOA ??= services.GetInstance<IFsFeatureSystemFactory>().Create();
                var feature = services.GetInstance<IFsClosedFeatureFactory>().Create();
                ms.FeaturesOC.Add(feature);
                feature.Name.set_String(anal, "Num");
                var sg = services.GetInstance<IFsSymFeatValFactory>().Create();
                feature.ValuesOC.Add(sg);
                sg.Name.set_String(anal, "SG");
                var pl = services.GetInstance<IFsSymFeatValFactory>().Create();
                feature.ValuesOC.Add(pl);
                pl.Name.set_String(anal, "PL");

                void AddClosed(IFsFeatStruc structure, IFsSymFeatVal value)
                {
                    var spec = services.GetInstance<IFsClosedValueFactory>().Create();
                    structure.FeatureSpecsOC.Add(spec);
                    spec.FeatureRA = feature;
                    spec.ValueRA = value;
                }

                var exceptions = cache.LangProject.MorphologicalDataOA.ProdRestrictOA
                    ??= services.GetInstance<ICmPossibilityListFactory>().Create();
                ICmPossibility Exception(string name)
                {
                    var item = services.GetInstance<ICmPossibilityFactory>().Create();
                    exceptions.PossibilitiesOS.Add(item);
                    item.Name.set_String(anal, name);
                    return item;
                }

                var fromEx = Exception("FromEx");
                var toEx = Exception("ToEx");
                fromExId = fromEx.Guid;
                toExId = toEx.Guid;

                var verb = services.GetInstance<IPartOfSpeechRepository>().GetObject(Rich.Verb);
                var verbClass = services.GetInstance<IMoInflClassFactory>().Create();
                verb.InflectionClassesOC.Add(verbClass);
                verbClass.Name.set_String(anal, "VerbClass");
                verbClassId = verbClass.Guid;

                var noun = services.GetInstance<IPartOfSpeechRepository>().AllInstances()
                    .Single(pos => pos.Name.get_String(anal).Text == "SeededNoun");
                var alphaClass = services.GetInstance<IMoInflClassFactory>().Create();
                noun.InflectionClassesOC.Add(alphaClass);
                alphaClass.Name.set_String(anal, "AlphaClass");
                alphaClassId = alphaClass.Guid;

                var derivational = (IMoDerivAffMsa)services.GetInstance<IMoMorphSynAnalysisRepository>().GetObject(Rich.DerivationMsa);
                derivational.FromMsFeaturesOA = services.GetInstance<IFsFeatStrucFactory>().Create();
                AddClosed(derivational.FromMsFeaturesOA, sg);
                derivational.ToMsFeaturesOA = services.GetInstance<IFsFeatStrucFactory>().Create();
                AddClosed(derivational.ToMsFeaturesOA, pl);
                derivational.ToInflectionClassRA = verbClass;
                derivational.FromProdRestrictRC.Add(fromEx);
                derivational.ToProdRestrictRC.Add(toEx);
                fromFeat = derivational.FromMsFeaturesOA.Guid;
                toFeat = derivational.ToMsFeaturesOA.Guid;

                var stepEntry = services.GetInstance<ILexEntryFactory>().Create();
                var stepLexeme = services.GetInstance<IMoStemAllomorphFactory>().Create();
                stepEntry.LexemeFormOA = stepLexeme;
                stepLexeme.MorphTypeRA = services.GetInstance<IMoMorphTypeRepository>().GetObject(MoMorphTypeTags.kguidMorphStem);
                stepLexeme.Form.set_String(vern, "motifstep");
                var stepMsa = services.GetInstance<IMoDerivStepMsaFactory>().Create();
                stepEntry.MorphoSyntaxAnalysesOC.Add(stepMsa);
                stepMsa.PartOfSpeechRA = verb;
                stepMsa.MsFeaturesOA = services.GetInstance<IFsFeatStrucFactory>().Create();
                AddClosed(stepMsa.MsFeaturesOA, pl);
                stepEntryId = stepEntry.Guid;
                stepMsaId = stepMsa.Guid;
                stepFeat = stepMsa.MsFeaturesOA.Guid;

                var procEntry = services.GetInstance<ILexEntryFactory>().Create();
                var procForm = services.GetInstance<IMoAffixProcessFactory>().Create();
                procEntry.LexemeFormOA = procForm;
                procForm.MorphTypeRA = services.GetInstance<IMoMorphTypeRepository>().GetObject(MoMorphTypeTags.kguidMorphSuffix);
                procForm.Form.set_String(vern, "motifproc");
                procForm.InflectionClassesRC.Add(services.GetInstance<IMoInflClassRepository>().GetObject(Rich.InflectionClass));
                procForm.InflectionClassesRC.Add(alphaClass);
                var procMsa = services.GetInstance<IMoInflAffMsaFactory>().Create();
                procEntry.MorphoSyntaxAnalysesOC.Add(procMsa);
                procMsa.PartOfSpeechRA = noun;
                procEntryId = procEntry.Guid;
            });
            loader.Save(cache);
        }

        var derivEntryMsa = Read("entries", "id is " + Id(Rich.DerivationEntry), "id,+msas")["rows"]![0]!["msas"]![0]!.AsObject();
        Assert.Equal("[Num:SG]", derivEntryMsa["features"]!.GetValue<string>());
        Assert.Equal("[Num:PL]", derivEntryMsa["toFeatures"]!.GetValue<string>());
        Assert.Equal("SeededVerb", derivEntryMsa["toCategory"]!.GetValue<string>());
        Assert.Equal("VerbClass", derivEntryMsa["toClass"]!.GetValue<string>());

        var stepEntryMsa = Read("entries", "id is " + Id(stepEntryId), "id,+msas")["rows"]![0]!["msas"]![0]!.AsObject();
        Assert.Equal("MoDerivStepMsa", stepEntryMsa["kind"]!.GetValue<string>());
        Assert.Equal("[Num:PL]", stepEntryMsa["features"]!.GetValue<string>());
        Assert.False(stepEntryMsa.ContainsKey("toFeatures"));

        var stepRow = Read("msas", "id is " + Id(stepMsaId), "id,kind,features,features-id")["rows"]![0]!.AsObject();
        Assert.Equal("[Num:PL]", stepRow["features"]!.GetValue<string>());
        Assert.Equal(Id(stepFeat), stepRow["featuresId"]!.GetValue<string>());

        var derivRow = Read("msas", "id is " + Id(Rich.DerivationMsa), "id,features,features-id,to-features,to-features-id")["rows"]![0]!.AsObject();
        Assert.Equal("[Num:SG]", derivRow["features"]!.GetValue<string>());
        Assert.Equal(Id(fromFeat), derivRow["featuresId"]!.GetValue<string>());
        Assert.Equal("[Num:PL]", derivRow["toFeatures"]!.GetValue<string>());
        Assert.Equal(Id(toFeat), derivRow["toFeaturesId"]!.GetValue<string>());

        var procClasses = Read("entries", "id is " + Id(procEntryId), "id,+forms")["rows"]![0]!["forms"]![0]!["classes"]!.AsArray()
            .Select(item => item!["name"]!.GetValue<string>()).ToArray();
        Assert.Equal(["AlphaClass", "SeededClass"], procClasses);

        using var readCache = SIL.Motif.Host.Baselines.BaselineReadCache.Open(_file);
        var derivDetail = (JsonObject)SIL.Motif.Contract.Responses.ProjectionJson.ToNode(
            GrammarReadProjectionBuilder.Build(readCache.Cache,
                new GrammarReadRequest("project", GrammarReadKind.lexical_entry, Id: Id(Rich.DerivationEntry), Limit: 10)))!;
        var detailMsa = derivDetail["items"]![0]!["msas"]![0]!.AsObject();
        Assert.Equal("SeededClass", detailMsa["inflectionClass"]!["name"]!.GetValue<string>());
        Assert.Equal(Id(verbClassId), detailMsa["resultInflectionClass"]!["id"]!.GetValue<string>());
        Assert.Equal(Id(fromExId), detailMsa["exceptionFeatures"]![0]!["id"]!.GetValue<string>());
        Assert.Equal(Id(toExId), detailMsa["resultExceptionFeatures"]![0]!["id"]!.GetValue<string>());
        Assert.Equal("SG", detailMsa["inflectionFeatures"]![0]!["value"]!["name"]!.GetValue<string>());
        Assert.Equal("PL", detailMsa["resultInflectionFeatures"]![0]!["value"]!["name"]!.GetValue<string>());

        var stepDetail = (JsonObject)SIL.Motif.Contract.Responses.ProjectionJson.ToNode(
            GrammarReadProjectionBuilder.Build(readCache.Cache,
                new GrammarReadRequest("project", GrammarReadKind.lexical_entry, Id: Id(stepEntryId), Limit: 10)))!;
        var stepDetailMsa = stepDetail["items"]![0]!["msas"]![0]!.AsObject();
        Assert.Equal("PL", stepDetailMsa["inflectionFeatures"]![0]!["value"]!["name"]!.GetValue<string>());
        Assert.False(stepDetailMsa.ContainsKey("resultInflectionClass"));
        Assert.False(stepDetailMsa.ContainsKey("resultExceptionFeatures"));
        Assert.False(stepDetailMsa.ContainsKey("resultInflectionFeatures"));

        var procDetail = (JsonObject)SIL.Motif.Contract.Responses.ProjectionJson.ToNode(
            GrammarReadProjectionBuilder.Build(readCache.Cache,
                new GrammarReadRequest("project", GrammarReadKind.lexical_entry, Id: Id(procEntryId), Limit: 10)))!;
        var procDetailClasses = procDetail["items"]![0]!["lexemeForm"]!["inflectionClasses"]!.AsArray();
        Assert.Equal([Id(alphaClassId), Id(Rich.InflectionClass)],
            procDetailClasses.Select(item => item!["id"]!.GetValue<string>()));
    }

    [Theory]
    [InlineData("affix_template", "SeededTemplate")]
    [InlineData("inflection_class", "SeededClass")]
    [InlineData("part_of_speech", "SeededNoun")]
    [InlineData("environment", null)]
    public void DetailCarriesTheItemOfEachKind(string kind, string? label)
    {
        var rows = Read("objects", "class is " + kind, "id,label,notation,+detail")["rows"]!.AsArray().Select(item => item!.AsObject());
        var row = label is null ? rows.Single(item => item["notation"]?.GetValue<string>() == RichGrammarFixture.EnvironmentText) : rows.Single(item => item["label"]?.GetValue<string>() == label);
        var detail = row["detail"]!.AsObject();
        Assert.Equal(row["id"]!.GetValue<string>(), detail["id"]!.GetValue<string>());
        Assert.True(detail.Count > 1);
    }

    [Fact]
    public void ATemplateRowShowsItsSlotsInWordOrderWithoutDetail()
    {
        var template = Read("objects", "class is affix_template")["rows"]!.AsArray().Single()!.AsObject();
        var slots = template["slots"]!.AsArray().Select(slot => slot!.GetValue<string>()).ToArray();
        Assert.Contains("[stem]", slots);
        Assert.Contains("SeededSlot", slots);
        Assert.Null(template["detail"]);
        Assert.Null(Read("objects", "class is affix_slot")["rows"]!.AsArray().Single()!["slots"]);
        Assert.Single(Read("objects", "slots has SeededSlot")["rows"]!.AsArray());
    }

    [Fact]
    public void ATemplateWithSeveralSlotsListsThemOutermostPrefixFirstThenTheStemThenTheSuffixes()
    {
        _ = Rich;
        using (var lease = ProjectApplyLease.TryAcquire(_file)!)
        {
            var loader = new FwDataProjectLoader();
            using var cache = loader.LoadCacheForWrite(_file, lease);
            var services = cache.ServiceLocator;
            var anal = cache.DefaultAnalWs;
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var noun = services.GetInstance<IPartOfSpeechRepository>().AllInstances().Single(pos => pos.Name.get_String(anal).Text == "SeededNoun");
                IMoInflAffixSlot Slot(string name)
                {
                    var slot = services.GetInstance<IMoInflAffixSlotFactory>().Create();
                    noun.AffixSlotsOC.Add(slot);
                    slot.Name.set_String(anal, name);
                    return slot;
                }
                var template = services.GetInstance<IMoInflAffixTemplateFactory>().Create();
                noun.AffixTemplatesOS.Add(template);
                template.Name.set_String(anal, "OrderedTemplate");
                // FieldWorks stores prefix slots innermost first.
                template.PrefixSlotsRS.Add(Slot("PrefixInner"));
                template.PrefixSlotsRS.Add(Slot("PrefixOuter"));
                template.SuffixSlotsRS.Add(Slot("SuffixFirst"));
                template.SuffixSlotsRS.Add(Slot("SuffixSecond"));
            });
            loader.Save(cache);
        }

        var rows = Read("objects", "label is OrderedTemplate")["rows"]!.AsArray();
        var slots = rows.Single()!["slots"]!.AsArray().Select(slot => slot!.GetValue<string>()).ToArray();
        Assert.Equal(["PrefixOuter", "PrefixInner", "[stem]", "SuffixFirst", "SuffixSecond"], slots);
        Assert.Equal(["OrderedTemplate"], Read("objects", "slots has PrefixInner")["rows"]!.AsArray()
            .Select(row => row!["label"]!.GetValue<string>()).ToArray());
    }

    [Theory]
    [InlineData("affix_slot")]
    [InlineData("stem_name")]
    public void AKindWithoutAGrammarItemHasNoDetail(string kind) =>
        Assert.All(Read("objects", "class is " + kind, "id,+detail")["rows"]!.AsArray(), row => Assert.Null(row!["detail"]));

    [Fact]
    public void TheInventoryCountsObjectsByClass()
    {
        var groups = Read("objects", group: "class")["groups"]!.AsArray();
        int Count(string name) => groups.Single(group => group!["class"]!.GetValue<string>() == name)!["count"]!.GetValue<int>();
        Assert.Equal(1, Count("affix_slot"));
        Assert.Equal(1, Count("affix_template"));
        Assert.Equal(1, Count("inflection_class"));
        Assert.Equal(1, Count("stem_name"));
        Assert.True(Count("part_of_speech") >= 2);
        Assert.True(Count("morph_type") > 5);
    }

    [Fact]
    public void NoColumnIsAlwaysNull()
    {
        var outcome = SubjectQueryCommand.Run(new SubjectQueryRequest(null, "entries", "file:" + _file, Select: "id,+attested"), TestActors.Person);
        Assert.False(outcome.Succeeded);
        Assert.False(Read("entries")!.ContainsKey("notMeasured"));
    }

    [Fact]
    public void ALimitAboveTheBudgetPointsAtOut()
    {
        var outcome = SubjectQueryCommand.Run(new SubjectQueryRequest(null, "entries", "file:" + _file, Limit: 500), TestActors.Person);
        Assert.False(outcome.Succeeded);
        Assert.Contains("--out", outcome.Refusal!.Message);
    }

    // After the phonemic switch an allomorph keeps its Tamil-script alternative (ta) beside the new ta-Latn form.
    private const string DependentSign = "\u0BBE";
    private const string IndependentVowel = "\u0B86";

    private void AddTamilAlternatives()
    {
        _ = Rich;
        var loader = new SIL.Motif.Host.LcmUtils.FwDataProjectLoader();
        using var cacheLease = ProjectApplyLease.TryAcquire(_file)!;
        using var cache = loader.LoadCacheForWrite(_file, cacheLease);
        var manager = cache.ServiceLocator.WritingSystemManager;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            foreach (var id in new[] { "ta", "ta-Latn" })
            {
                manager.GetOrSet(id, out var ws);
                cache.ServiceLocator.WritingSystems.AddToCurrentVernacularWritingSystems(ws);
            }
            var suffix = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(Rich.SuffixEntry);
            var lexeme = suffix.LexemeFormOA;
            lexeme.Form.set_String(manager.GetWsFromStr("ta"), "ப" + DependentSign);
            lexeme.Form.set_String(manager.GetWsFromStr("ta-Latn"), "pa");
            var alternate = suffix.AlternateFormsOS.Single();
            alternate.Form.set_String(manager.GetWsFromStr("ta"), IndependentVowel + "ம்");
            alternate.Form.set_String(manager.GetWsFromStr("ta-Latn"), "am");
        });
        loader.Save(cache);
    }

    [Fact]
    public void AFormInANamedWritingSystemIsSelectedAndFilteredOnToTellDependentSignsFromIndependentVowels()
    {
        AddTamilAlternatives();
        var dependent = Read("entries", "morph-type is suffix and form@ta ~ \"[\\u0B95-\\u0BB9][\\u0BBE-\\u0BCD]\"", "id,form@ta,+forms@ta");
        Assert.Equal([Id(Rich.SuffixEntry)], Ids(dependent));
        var row = dependent["rows"]![0]!.AsObject();
        Assert.Equal(["ப" + DependentSign, IndependentVowel + "ம்"], row["form@ta"]!.AsArray().Select(text => text!.GetValue<string>()));
        var forms = row["forms@ta"]!.AsArray();
        Assert.Equal(["lexeme", "alternate"], forms.Select(form => form!["kind"]!.GetValue<string>()));
        Assert.Equal([IndependentVowel + "ம்"], forms.Where(form => form!["form"]!.GetValue<string>().StartsWith(IndependentVowel, StringComparison.Ordinal))
            .Select(form => form!["form"]!.GetValue<string>()));
        Assert.Equal(["pa"], Read("entries", "id is " + Id(Rich.SuffixEntry), "form@ta-Latn")["rows"]![0]!["form@ta-Latn"]!.AsArray()
            .Select(text => text!.GetValue<string>()).Take(1));
        Assert.Empty(Ids(Read("entries", "form@ta ~ \"^[\\u0B85-\\u0B94]\" and form@ta ~ \"^ழ\"")));
        Assert.Equal([Id(Rich.SuffixEntry)], Ids(Read("entries", "morph-type is suffix and form@ta ~ \"^[\\u0B85-\\u0B94]\"")));
    }

    private void AddPronunciations()
    {
        AddTamilAlternatives();
        var loader = new SIL.Motif.Host.LcmUtils.FwDataProjectLoader();
        using var cacheLease = ProjectApplyLease.TryAcquire(_file)!;
        using var cache = loader.LoadCacheForWrite(_file, cacheLease);
        var manager = cache.ServiceLocator.WritingSystemManager;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var suffix = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(Rich.SuffixEntry);
            foreach (var text in new[] { "pa:", "ba" })
            {
                var pronunciation = cache.ServiceLocator.GetInstance<ILexPronunciationFactory>().Create();
                suffix.PronunciationsOS.Add(pronunciation);
                pronunciation.Form.set_String(manager.GetWsFromStr("ta-Latn"), text);
            }
            suffix.PronunciationsOS.Add(cache.ServiceLocator.GetInstance<ILexPronunciationFactory>().Create());
        });
        loader.Save(cache);
    }

    [Fact]
    public void PronunciationInAWritingSystemIsAListColumnToSelectFilterAndGroupOn()
    {
        AddPronunciations();
        var answer = Read("entries", "id is " + Id(Rich.SuffixEntry), "id,pronunciation@TA-LATN");
        var row = answer["rows"]![0]!.AsObject();
        Assert.Equal(["pa:", "ba"], row["pronunciation@ta-Latn"]!.AsArray().Select(text => text!.GetValue<string>()));
        Assert.Equal([Id(Rich.SuffixEntry)], Ids(Read("entries", "pronunciation@ta-Latn has ba")));
        Assert.Equal([Id(Rich.SuffixEntry)], Ids(Read("entries", "pronunciation@ta-Latn ~ \":$\"")));
        Assert.Equal([Id(Rich.SuffixEntry)], Ids(Read("entries", "pronunciation@ta-Latn exists")));
        var groups = Read("entries", "id is " + Id(Rich.SuffixEntry), null, "pronunciation@ta-Latn")["groups"]!.AsArray();
        Assert.Equal(["ba", "pa:"], groups.Select(group => group!["pronunciation@ta-Latn"]!.GetValue<string>()).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void PronunciationInSeveralWritingSystemsAndAnEntryWithNoneReadAsLists()
    {
        AddPronunciations();
        var loader = new SIL.Motif.Host.LcmUtils.FwDataProjectLoader();
        using (var cacheLease = ProjectApplyLease.TryAcquire(_file)!)
        using (var cache = loader.LoadCacheForWrite(_file, cacheLease))
        {
            var manager = cache.ServiceLocator.WritingSystemManager;
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(Rich.SuffixEntry).PronunciationsOS[0].Form.set_String(manager.GetWsFromStr("ta"), "பா"));
            loader.Save(cache);
        }
        var rows = Read("entries", null, "id,pronunciation@ta,pronunciation@ta-Latn")["rows"]!.AsArray();
        var suffix = rows.Single(row => row!["id"]!.GetValue<string>() == Id(Rich.SuffixEntry))!;
        Assert.Equal(["பா"], suffix["pronunciation@ta"]!.AsArray().Select(text => text!.GetValue<string>()));
        Assert.Equal(["pa:", "ba"], suffix["pronunciation@ta-Latn"]!.AsArray().Select(text => text!.GetValue<string>()));
        var stem = rows.Single(row => row!["id"]!.GetValue<string>() == Id(Rich.StemEntry))!;
        Assert.Empty(stem["pronunciation@ta"]!.AsArray());
        Assert.Empty(stem["pronunciation@ta-Latn"]!.AsArray());
    }

    private Guid AddEntry(string form, string ws)
    {
        _ = Rich;
        var loader = new SIL.Motif.Host.LcmUtils.FwDataProjectLoader();
        using var cacheLease = ProjectApplyLease.TryAcquire(_file)!;
        using var cache = loader.LoadCacheForWrite(_file, cacheLease);
        var id = Guid.Empty;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var services = cache.ServiceLocator;
            id = services.GetInstance<ILexEntryFactory>().Create(services.GetInstance<IMoMorphTypeRepository>().GetObject(MoMorphTypeTags.kguidMorphStem),
                SIL.LCModel.Core.Text.TsStringUtils.MakeString(form, services.WritingSystemManager.GetWsFromStr(ws)), "g", new SandboxGenericMSA { MsaType = MsaType.kStem }).Guid;
        });
        loader.Save(cache);
        return id;
    }

    private void AddPhonemes(string ws, params string[] codes)
    {
        var loader = new SIL.Motif.Host.LcmUtils.FwDataProjectLoader();
        using var cacheLease = ProjectApplyLease.TryAcquire(_file)!;
        using var cache = loader.LoadCacheForWrite(_file, cacheLease);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var services = cache.ServiceLocator;
            var set = services.GetInstance<IPhPhonemeSetFactory>().Create();
            cache.LangProject.PhonologicalDataOA.PhonemeSetsOS.Add(set);
            foreach (var text in codes)
            {
                var phoneme = services.GetInstance<IPhPhonemeFactory>().Create();
                set.PhonemesOC.Add(phoneme);
                var code = services.GetInstance<IPhCodeFactory>().Create();
                phoneme.CodesOS.Add(code);
                code.Representation.set_String(services.WritingSystemManager.GetWsFromStr(ws), text);
            }
        });
        loader.Save(cache);
    }

    [Fact]
    public void ShapeSegmentsWithTheGraphemesOfTheWritingSystemTheFormIsWrittenIn()
    {
        AddTamilAlternatives();
        var entry = AddEntry("chapa", "ta-Latn");
        var before = Read("entries", "id is " + Id(entry), "id,shape,syllables");
        Assert.Equal("CCVCV", before["rows"]![0]!["shape"]!.GetValue<string>());
        Assert.Contains(Warnings(before), warning => warning.Contains("single code points", StringComparison.Ordinal) && warning.Contains("ta-Latn", StringComparison.Ordinal));
        AddPhonemes("ta-Latn", "ch", "p", "a");
        var after = Read("entries", "id is " + Id(entry), "id,shape,syllables");
        Assert.Equal("CVCV", after["rows"]![0]!["shape"]!.GetValue<string>());
        Assert.Equal(2, after["rows"]![0]!["syllables"]!.GetValue<long>());
        Assert.DoesNotContain(Warnings(after), warning => warning.Contains("ta-Latn", StringComparison.Ordinal));
        Assert.Equal([Id(entry)], Ids(Read("entries", "shape is CVCV and lexeme-form@ta-Latn is chapa")));
    }

    [Fact]
    public void PronunciationInAWritingSystemTheProjectDoesNotHaveIsRefused()
    {
        _ = Rich;
        var outcome = SubjectQueryCommand.Run(new SubjectQueryRequest(null, "entries", "file:" + _file, "pronunciation@zz exists"), TestActors.Person);
        Assert.False(outcome.Succeeded);
        Assert.Contains("zz is not a vernacular or pronunciation writing system", outcome.Refusal!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ShapeAndSyllablesReadTheLexemeFormAndFilterAndGroup()
    {
        AddTamilAlternatives();
        var answer = Read("entries", "lexeme-form@ta-Latn is pa", "id,lexeme-form@ta-Latn,shape,syllables");
        Assert.Equal([Id(Rich.SuffixEntry)], Ids(answer));
        var rows = Read("entries", null, "id,lexeme-form,shape,syllables")["rows"]!.AsArray();
        Assert.All(rows.Where(row => row!["lexemeForm"] is not null), row =>
        {
            var form = row!["lexemeForm"]!.GetValue<string>();
            var shape = row["shape"]!.GetValue<string>();
            Assert.True(shape.Length > 0 && shape.Length <= form.Length * 2);
            Assert.Equal(shape.Count(c => c == 'V'), row["syllables"]!.GetValue<long>());
        });
        var suffixShape = Read("entries", "id is " + Id(Rich.SuffixEntry), "shape")["rows"]![0]!["shape"]!.GetValue<string>();
        Assert.Contains(Id(Rich.SuffixEntry), Ids(Read("entries", $"shape is {suffixShape}")));
        var grouped = Read("entries", null, null, "shape")["groups"]!.AsArray();
        Assert.Contains(grouped, group => group!["shape"]!.GetValue<string>() == suffixShape);
        Assert.True(grouped.Sum(group => group!["count"]!.GetValue<int>()) <= rows.Count);
        Assert.Contains(Id(Rich.SuffixEntry), Ids(Read("entries", "syllables >= 1 and shape ~ \"V\"")));
    }

    private Guid AddHomographAndCitationForms()
    {
        AddTamilAlternatives();
        var loader = new SIL.Motif.Host.LcmUtils.FwDataProjectLoader();
        using var cacheLease = ProjectApplyLease.TryAcquire(_file)!;
        using var cache = loader.LoadCacheForWrite(_file, cacheLease);
        var manager = cache.ServiceLocator.WritingSystemManager;
        var homograph = Guid.Empty;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var entries = cache.ServiceLocator.GetInstance<ILexEntryRepository>();
            var stem = entries.GetObject(Rich.StemEntry);
            var suffix = entries.GetObject(Rich.SuffixEntry);
            suffix.CitationForm.set_String(manager.GetWsFromStr("ta"), "cit-ta");
            suffix.CitationForm.set_String(manager.GetWsFromStr("ta-Latn"), "cit-latn");
            var twin = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
            var lexeme = cache.ServiceLocator.GetInstance<IMoStemAllomorphFactory>().Create();
            twin.LexemeFormOA = lexeme;
            foreach (var id in stem.LexemeFormOA.Form.AvailableWritingSystemIds)
                lexeme.Form.set_String(id, stem.LexemeFormOA.Form.get_String(id).Text);
            lexeme.MorphTypeRA = stem.LexemeFormOA.MorphTypeRA;
            stem.HomographNumber = 1;
            twin.HomographNumber = 2;
            homograph = twin.Guid;
        });
        loader.Save(cache);
        return homograph;
    }

    [Fact]
    public void LexemeFormMatchesEveryHomographWhereHeadwordCarriesTheNumber()
    {
        var twin = AddHomographAndCitationForms();
        var stem = Read("entries", "id is " + Id(Rich.StemEntry), "id,headword,lexeme-form,citation-form")["rows"]![0]!.AsObject();
        var form = stem["lexemeForm"]!.GetValue<string>();
        Assert.EndsWith("1", stem["headword"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.NotEqual(form, stem["headword"]!.GetValue<string>());
        Assert.Null(stem["citationForm"]);
        Assert.Empty(Ids(Read("entries", "headword is " + form)));
        Assert.Equal(new[] { Id(Rich.StemEntry), Id(twin) }.Order(StringComparer.Ordinal), Ids(Read("entries", "lexeme-form is " + form)).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void CitationFormAndLexemeFormReadTheFirstWritingSystemOrANamedOne()
    {
        AddHomographAndCitationForms();
        var row = Read("entries", "id is " + Id(Rich.SuffixEntry), "id,lexeme-form,lexeme-form@ta-Latn,citation-form,citation-form@ta-Latn,citation-form@TA,morph-type,category")["rows"]![0]!.AsObject();
        Assert.Equal(["id", "lexeme-form", "lexeme-form@ta-Latn", "citation-form", "citation-form@ta-Latn", "citation-form@ta", "morph-type", "category"], row.Select(pair => pair.Key).Select(key => key == "lexemeForm" ? "lexeme-form" : key == "citationForm" ? "citation-form" : key == "morphType" ? "morph-type" : key));
        Assert.Equal("pa", row["lexeme-form@ta-Latn"]!.GetValue<string>());
        Assert.Equal("cit-latn", row["citation-form@ta-Latn"]!.GetValue<string>());
        Assert.Equal("cit-ta", row["citation-form@ta"]!.GetValue<string>());
        Assert.Contains(row["citationForm"]!.GetValue<string>(), new[] { "cit-ta", "cit-latn" });
        Assert.Equal("suffix", row["morphType"]!.GetValue<string>());
        Assert.Equal([Id(Rich.SuffixEntry)], Ids(Read("entries", "citation-form@ta-Latn is cit-latn and morph-type is suffix")));
        Assert.Equal([Id(Rich.SuffixEntry)], Ids(Read("entries", "lexeme-form@ta-Latn is pa")));
        Assert.Empty(Ids(Read("entries", "lexeme-form@ta-Latn is cit-latn")));
    }

    [Fact]
    public void LexemeFormInAWritingSystemTheProjectDoesNotHaveIsRefused()
    {
        _ = Rich;
        var outcome = SubjectQueryCommand.Run(new SubjectQueryRequest(null, "entries", "file:" + _file, "citation-form@zz is x"), TestActors.Person);
        Assert.False(outcome.Succeeded);
        Assert.Contains("zz is not a vernacular writing system", outcome.Refusal!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AWritingSystemTheProjectDoesNotHaveIsRefusedWithTheOnesItHas()
    {
        _ = Rich;
        var outcome = SubjectQueryCommand.Run(new SubjectQueryRequest(null, "entries", "file:" + _file, "form@zz ~ x"), TestActors.Person);
        Assert.False(outcome.Succeeded);
        Assert.Equal("query.invalid", outcome.Refusal!.Code);
        Assert.Contains("zz is not a vernacular writing system", outcome.Refusal.Message, StringComparison.Ordinal);
        Assert.False(SubjectQueryCommand.Run(new SubjectQueryRequest(null, "senses", "file:" + _file, "form@ta ~ x"), TestActors.Person).Succeeded);
    }

    [Fact]
    public void AWritingSystemIdIsReadAsTheProjectSpellsItAndTheKeyUsesIt()
    {
        AddTamilAlternatives();
        var row = Read("entries", "id is " + Id(Rich.SuffixEntry), "id,form@TA,form@ta-latn")["rows"]![0]!.AsObject();
        Assert.Equal(["id", "form@ta", "form@ta-Latn"], row.Select(pair => pair.Key));
        Assert.Equal(["ப" + DependentSign, IndependentVowel + "ம்"], row["form@ta"]!.AsArray().Select(text => text!.GetValue<string>()));
        Assert.Equal([Id(Rich.SuffixEntry)], Ids(Read("entries", "form@TA ~ \"^[\\u0B85-\\u0B94]\"")));
    }

    [Fact]
    public void FormInAWritingSystemGroupsSortsAndLeavesAtSignsInValuesAlone()
    {
        AddTamilAlternatives();
        var groups = Read("entries", "morph-type is suffix", group: "form@ta")["groups"]!.AsArray();
        Assert.Contains(groups, group => group!["form@ta"]!.GetValue<string>() == IndependentVowel + "ம்");
        var bySort = SubjectQueryCommand.Run(new SubjectQueryRequest(null, "entries", "file:" + _file, "form@ta exists", "id", Sort: "form@ta:desc", Limit: 200), TestActors.Person);
        Assert.True(bySort.Succeeded, bySort.Refusal?.Message);
        Assert.Equal([Id(Rich.SuffixEntry)], Ids(bySort.Value!));
        Assert.Empty(Ids(Read("entries", "form@ta ~ \"a@b\" or headword is \"form@TA\"")));
    }

    [Theory]
    [InlineData("forms@ta ~ x", "where")]
    [InlineData("form@ ~ x", "where")]
    public void ANearMissColumnRefusalPointsAtTheWritingSystemColumns(string where, string argument)
    {
        _ = Rich;
        var outcome = SubjectQueryCommand.Run(new SubjectQueryRequest(null, "entries", "file:" + _file, where), TestActors.Person);
        Assert.False(outcome.Succeeded);
        Assert.Contains("form@<ws>", outcome.Refusal!.Message, StringComparison.Ordinal);
        Assert.Contains("+forms@<ws>", outcome.Refusal.Message, StringComparison.Ordinal);
        Assert.Equal(argument, outcome.Refusal.Facts!["argument"]);
        var group = SubjectQueryCommand.Run(new SubjectQueryRequest(null, "entries", "file:" + _file, Group: "form@"), TestActors.Person);
        Assert.Contains("form@<ws>", group.Refusal!.Message, StringComparison.Ordinal);
    }
}
