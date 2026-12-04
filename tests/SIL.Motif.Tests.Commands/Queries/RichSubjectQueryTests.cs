using System.Text.Json.Nodes;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Projection.Grammar;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands.Queries;

/// <summary>The subjects over a project with slots, classes, a derivation, a variant and alternate forms.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group2)]
public sealed class RichSubjectQueryTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly string _file = pristine.CopyProjectFile();
    private RichGrammar? _rich;

    public void Dispose() { }

    private RichGrammar Rich => _rich ??= RichGrammarFixture.Add(_file);

    private JsonObject Read(string subject, string? where = null, string? select = null, string? group = null, bool foldCase = false)
    {
        _ = Rich;
        var outcome = SubjectQueryCommand.Run(new SubjectQueryRequest(null, subject, "file:" + _file, where, select, group, Limit: 200, FoldCase: foldCase));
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
        Assert.Contains("The classes are: phoneme, natural_class, environment,", warning, StringComparison.Ordinal);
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
        var outcome = SubjectQueryCommand.Run(new SubjectQueryRequest(null, "entries", "file:" + _file, Select: "id,+attested"));
        Assert.False(outcome.Succeeded);
        Assert.False(Read("entries")!.ContainsKey("notMeasured"));
    }

    [Fact]
    public void ALimitAboveTheBudgetPointsAtOut()
    {
        var outcome = SubjectQueryCommand.Run(new SubjectQueryRequest(null, "entries", "file:" + _file, Limit: 500));
        Assert.False(outcome.Succeeded);
        Assert.Contains("--out", outcome.Refusal!.Message);
    }
}
